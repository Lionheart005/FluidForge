using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Generates 3D OpenFOAM volume meshes using <c>snappyHexMesh</c> (default) or <c>cfMesh</c>
    /// (<c>cartesianMesh</c>), validates quality with <c>checkMesh</c>, and exposes cell and
    /// boundary-layer metrics via <see cref="IMeshMetricsSource"/>.
    /// </summary>
    public sealed class OpenFoamSnappyMesher : IMeshGenerator, IMeshMetricsSource, IMeshResolutionTarget, IMeshReuseAdapter
    {
        private readonly OpenFoamOptions _options;
        private readonly IOpenFoamCommandRunner _runner;
        private Dictionary<string, float> _lastMetrics = new();
        private bool _versionReported;

        /// <param name="options">OpenFOAM options loaded from <c>solvers/openfoam.json</c>; defaults apply if null.</param>
        /// <param name="runner">Command runner (injectable for unit tests).</param>
        public OpenFoamSnappyMesher(OpenFoamOptions? options = null, IOpenFoamCommandRunner? runner = null)
        {
            _options = options ?? new OpenFoamOptions();
            _runner = runner ?? new OpenFoamProcessRunner();
        }

        public OpenFoamOptions Options => _options;

        /// <inheritdoc />
        public IReadOnlyDictionary<string, float> LastMeshMetrics => _lastMetrics;

        /// <inheritdoc />
        public float TargetSurfaceCellSizeMm => _options.BaseCellSizeMm > 0f ? _options.BaseCellSizeMm : 0f;

        /// <inheritdoc />
        public string GenerateMesh(MeshRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            _lastMetrics = new Dictionary<string, float>();

            string caseDir = Path.Combine(request.WorkingDirectory, $"OpenFoamCase_{request.BaseSuffix}");
            CleanPreviousMeshArtifacts(caseDir);

            // Phase 7C: conformal multi-region CHT mesh (blockMesh -> snappyHexMesh -> topoSet -> splitMeshRegions).
            if (OpenFoamChtCaseWriter.IsEnabled(_options))
                return GenerateChtMesh(request, caseDir);

            OpenFoamCaseInfo caseInfo = OpenFoamCaseGenerator.Generate(caseDir, request, _options);
            ReportChannelReynolds(request, caseInfo);

            if (!_versionReported)
            {
                string? version = OpenFoamProcessRunner.DetectOpenFoamVersion(_runner, _options, caseDir);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    _versionReported = true;
                    RunInfoWriter.SetProgramVersion(request.WorkingDirectory, "OpenFOAM", version);
                }
            }

            string backend = (_options.MesherBackend ?? "SnappyHexMesh").Trim();
            bool useCfMesh = backend.Equals("CfMesh", StringComparison.OrdinalIgnoreCase);

            int mpiCores = Math.Max(1, request.Config.MpiCores);
            int snappyCores = _options.SerialSnappyMeshing ? 1 : mpiCores;
            string snappyLog = string.Empty;
            bool usedFallback = false;
            int boundaryLayerStage = 1; // 1 = Stage A (standard layers), 2 = Stage B (thinned/retried layers), 3 = Stage C (fallback mesh)
            int layerRetryStage = 0;

            if (useCfMesh)
            {
                RunCfMesh(caseDir);
            }
            else
            {
                try
                {
                    snappyLog = RunSnappyHexMesh(caseDir, snappyCores);
                }
                catch (MeshGenerationException) when (_options.FallbackToCfMesh)
                {
                    SimulationLog.Warning("snappyHexMesh failed — falling back to cfMesh (cartesianMesh).");
                    CleanPolyMeshOnly(caseDir);
                    RunCfMesh(caseDir);
                    snappyLog = string.Empty;
                    usedFallback = true;
                }
            }

            (OpenFoamMeshQualityReport report, OpenFoamMeshGateResult gate) = RunAndValidateCheckMesh(caseDir, snappyLog, caseInfo.WallPatchNames);

            // Too thin first layers collapse on branched geometry: retry with fewer, thicker layers (higher y+) instead of
            // losing the variant. The coverage gate itself is unchanged.
            if (!useCfMesh && !usedFallback && FailedOnlyOnLayerCoverage(gate) && _options.TargetYPlus > 0f)
            {
                for (int rIdx = 0; rIdx < CoverageRetryRatios.Length; rIdx++)
                {
                    float ratio = CoverageRetryRatios[rIdx];
                    OpenFoamMeshPlan? plan = caseInfo.MeshPlan;
                    if (plan == null || plan.UseRelativeLayerSizes ||
                        plan.FirstLayerThicknessM >= ratio * plan.TargetSurfaceCellSizeM * 0.9995f)
                        continue;

                    SimulationLog.Warning(
                        $"Boundary layer coverage {report.LayerCoveragePercent.ToString("0.0", CultureInfo.InvariantCulture)}% is below the gate; "
                        + $"re-meshing with a first layer of at least 1:{(1f / ratio).ToString("0", CultureInfo.InvariantCulture)} of the surface cell (higher y+).");

                    OpenFoamOptions retryOptions = _options.Clone();
                    retryOptions.MinFirstLayerToSurfaceCellRatio = ratio;
                    CleanPreviousMeshArtifacts(caseDir);
                    caseInfo = OpenFoamCaseGenerator.Generate(caseDir, request, retryOptions);
                    snappyLog = RunSnappyHexMesh(caseDir, snappyCores);
                    (report, gate) = RunAndValidateCheckMesh(caseDir, snappyLog, caseInfo.WallPatchNames);
                    boundaryLayerStage = 2;
                    layerRetryStage = rIdx + 1;
                    if (!FailedOnlyOnLayerCoverage(gate)) break;
                }
            }

            // A single bad cell can exceed the (unchanged) quality gate by chance. A slightly different mesh usually passes.
            if (!gate.Passed && !useCfMesh && !usedFallback && report.Cells > 0 && !FailedOnlyOnLayerCoverage(gate))
            {
                foreach (float scale in QualityRetryFactors)
                {
                    SimulationLog.Warning(
                        $"Mesh quality gate failed ({string.Join("; ", gate.Violations)}) - re-meshing with mesh factor x {scale.ToString("0.00", CultureInfo.InvariantCulture)}.");
                    CleanPreviousMeshArtifacts(caseDir);
                    caseInfo = OpenFoamCaseGenerator.Generate(
                        caseDir, request with { RefinementFactor = request.RefinementFactor * scale }, _options);
                    snappyLog = RunSnappyHexMesh(caseDir, snappyCores);
                    (report, gate) = RunAndValidateCheckMesh(caseDir, snappyLog, caseInfo.WallPatchNames);
                    boundaryLayerStage = 1;
                    if (gate.Passed) break;
                }
            }

            if (!gate.Passed && !useCfMesh && !usedFallback && _options.FallbackToCfMesh)
            {
                SimulationLog.Warning(
                    $"snappyHexMesh quality gate failed ({string.Join("; ", gate.Violations)}) — falling back to cfMesh.");
                CleanPolyMeshOnly(caseDir);
                RunCfMesh(caseDir);
                usedFallback = true;
                (report, gate) = RunAndValidateCheckMesh(caseDir, string.Empty);
            }

            foreach (string warning in gate.Warnings ?? Array.Empty<string>())
                SimulationLog.Warning(warning);

            if (!gate.Passed)
            {
                string? reasonCode = gate.ReasonCodes is { Count: > 0 } ? gate.ReasonCodes[0] : null;
                string failure = $"OpenFOAM mesh failed quality checks: {string.Join(" ", gate.Violations)}";
                throw reasonCode != null ? new MeshGenerationException(failure, reasonCode) : new MeshGenerationException(failure);
            }

            PopulateMetrics(report, usedFallback, caseInfo.MeshPlan, boundaryLayerStage, layerRetryStage);
            File.WriteAllText(Path.Combine(caseDir, "case.foam"), string.Empty);

            SimulationLog.Detail(
                $"[OK] OpenFOAM mesh generated ({report.Cells:N0} cells, max non-ortho "
                + $"{(float.IsFinite(report.MaxNonOrthogonality) ? report.MaxNonOrthogonality.ToString("0.0", CultureInfo.InvariantCulture) : "n/a")} deg"
                + (float.IsFinite(report.LayerCoveragePercent)
                    ? $", layer coverage {report.LayerCoveragePercent.ToString("0.0", CultureInfo.InvariantCulture)}%"
                    : string.Empty)
                + ").");

            return caseDir;
        }

        /// <summary>
        /// CHT branch of <see cref="GenerateMesh"/>: writes the case (<see cref="OpenFoamCaseGenerator.Generate"/>), runs
        /// <see cref="OpenFoamChtMesher.Run"/> (incl. <c>splitMeshRegions</c>, <c>checkMesh -allRegions</c> and the interface gate)
        /// and then rewrites the CHT case so the <c>&lt;r1&gt;_to_&lt;r2&gt;</c> <c>mappedWall</c> patches and the real outer
        /// <c>inlet</c>/<c>outlet</c> patches created by the split appear in <c>0/&lt;region&gt;/*</c> and <c>system/controlDict</c>.
        /// </summary>
        private string GenerateChtMesh(MeshRequest request, string caseDir)
        {
            // Stale region meshes of an earlier run would be discovered by the pre-mesh case writer.
            foreach (Thermal.ChtRegionSpec region in _options.Cht?.Regions ?? new List<Thermal.ChtRegionSpec>())
            {
                if (string.IsNullOrWhiteSpace(region.Name)) continue;
                string regionMesh = Path.Combine(caseDir, "constant", region.Name, "polyMesh");
                if (Directory.Exists(regionMesh))
                {
                    try { Directory.Delete(regionMesh, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }

            OpenFoamCaseInfo caseInfo = OpenFoamCaseGenerator.Generate(caseDir, request, _options);
            OpenFoamOptions effective = caseInfo.EffectiveOptions ?? _options;

            if (!_versionReported)
            {
                string? version = OpenFoamProcessRunner.DetectOpenFoamVersion(_runner, _options, caseDir);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    _versionReported = true;
                    RunInfoWriter.SetProgramVersion(request.WorkingDirectory, "OpenFOAM", version);
                }
            }

            int mpiCores = Math.Max(1, request.Config.MpiCores);
            int meshCores = _options.SerialSnappyMeshing ? 1 : mpiCores;
            Thermal.ChtMeshResult mesh = Thermal.OpenFoamChtMesher.Run(caseDir, effective, _runner, meshCores);
            if (!mesh.Success)
                throw new MeshGenerationException($"OpenFOAM CHT mesh failed: {mesh.FailureReason}", "ChtInterface");

            // Reviewer catch: rewrite AFTER splitMeshRegions so the generated 0/<region>/* and controlDict use the real
            // post-split patches (mappedWall interfaces, outer inlet/outlet).
            OpenFoamChtCaseWriter.WriteCase(caseDir, effective, maxSolverIterations: request.MaxSolverIterations);

            _lastMetrics["MeshCells"] = mesh.TotalCells;
            _lastMetrics["BoundaryLayerStage"] = 1f;
            _lastMetrics["OpenFoam_LayerRetryStage"] = 0f;
            _lastMetrics[ModelRecord.MeshFallbackKey] = 0f;
            if (mesh.InterfaceAudit != null)
            {
                _lastMetrics[Thermal.OpenFoamChtPostProcessor.OrphanFacesKey] = mesh.InterfaceAudit.OrphanFaces;
                _lastMetrics["Cht_InterfacePairs"] = mesh.InterfaceAudit.Pairs.Count;
            }

            File.WriteAllText(Path.Combine(caseDir, "case.foam"), string.Empty);
            SimulationLog.Detail(
                $"[OK] OpenFOAM CHT mesh generated ({mesh.TotalCells:N0} cells over {effective.Cht?.Regions.Count ?? 0} regions, "
                + $"{mesh.InterfaceAudit?.Pairs.Count ?? 0} conformal interface pair(s), 0 orphan faces).");
            return caseDir;
        }

        /// <inheritdoc />
        public string PrepareReusedMesh(string sourceMeshPath, MeshRequest request)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceMeshPath);
            ArgumentNullException.ThrowIfNull(request);

            string sourcePolyMesh = Path.Combine(sourceMeshPath, "constant", "polyMesh");
            if (!Directory.Exists(sourcePolyMesh))
            {
                throw new DirectoryNotFoundException(
                    $"Cannot reuse OpenFOAM mesh: source polyMesh directory not found at '{sourcePolyMesh}'.");
            }

            _lastMetrics = new Dictionary<string, float>();

            string caseDir = Path.Combine(request.WorkingDirectory, $"OpenFoamCase_{request.BaseSuffix}");
            CleanPreviousMeshArtifacts(caseDir);

            OpenFoamCaseInfo caseInfo = OpenFoamCaseGenerator.Generate(caseDir, request, _options);
            ReportChannelReynolds(request, caseInfo);

            string targetPolyMesh = Path.Combine(caseDir, "constant", "polyMesh");
            CopyDirectoryRecursive(sourcePolyMesh, targetPolyMesh);
            File.WriteAllText(Path.Combine(caseDir, "case.foam"), string.Empty);

            SimulationLog.Detail($"[OK] OpenFOAM mesh reused from '{Path.GetFileName(sourceMeshPath)}' into '{Path.GetFileName(caseDir)}'.");
            return caseDir;
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (string filePath in Directory.EnumerateFiles(sourceDir))
            {
                string destFile = Path.Combine(destinationDir, Path.GetFileName(filePath));
                File.Copy(filePath, destFile, overwrite: true);
            }

            foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
            {
                string destSubDir = Path.Combine(destinationDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, destSubDir);
            }
        }

        /// <summary>First-layer : surface-cell limits tried when the wall layer coverage fails the gate.</summary>
        internal static readonly float[] CoverageRetryRatios = { 0.06f, 0.10f, 0.18f, 0.25f };

        /// <summary>Mesh factor multipliers tried when a quality check other than the layer coverage fails.</summary>
        internal static readonly float[] QualityRetryFactors = { 0.97f, 1.03f };

        private static bool FailedOnlyOnLayerCoverage(OpenFoamMeshGateResult gate) =>
            !gate.Passed
            && gate.ReasonCodes is { Count: > 0 }
            && gate.Violations.Count == gate.ReasonCodes.Count
            && gate.ReasonCodes.All(c => c == OpenFoamMeshQualityParser.LayerCoverageReasonCode);

        private string RunSnappyHexMesh(string caseDir, int mpiCores)
        {
            OpenFoamCommandResult blockRes = _runner.Run(caseDir, "blockMesh", _options, mpiCores: 1);
            if (blockRes.ExitCode != 0)
            {
                throw new MeshGenerationException(
                    $"blockMesh failed (ExitCode {blockRes.ExitCode}): {FirstErrorLine(blockRes.CombinedOutput)}");
            }

            string featureDict = Path.Combine(caseDir, "system", "surfaceFeatureExtractDict");
            if (File.Exists(featureDict))
            {
                OpenFoamCommandResult featRes = _runner.Run(caseDir, "surfaceFeatureExtract", _options, mpiCores: 1);
                if (featRes.ExitCode != 0)
                {
                    SimulationLog.Warning(
                        $"surfaceFeatureExtract exited with code {featRes.ExitCode}: {FirstErrorLine(featRes.CombinedOutput)}");
                }
            }

            if (mpiCores > 1)
            {
                string zeroDir = Path.Combine(caseDir, "0");
                string zeroBackup = Path.Combine(caseDir, "_0_meshing_backup");
                bool stashedZero = false;
                if (Directory.Exists(zeroDir))
                {
                    if (Directory.Exists(zeroBackup))
                        Directory.Delete(zeroBackup, recursive: true);
                    Directory.Move(zeroDir, zeroBackup);
                    stashedZero = true;
                }

                try
                {
                    OpenFoamCommandResult decompRes = _runner.Run(caseDir, "decomposePar -force", _options, mpiCores: 1);
                    if (decompRes.ExitCode != 0)
                    {
                        throw new MeshGenerationException(
                            $"decomposePar (meshing) failed (ExitCode {decompRes.ExitCode}): {FirstErrorLine(decompRes.CombinedOutput)}");
                    }

                    string parallelCmd = OpenFoamProcessRunner.BuildParallelToolCommand(
                        "snappyHexMesh", "-overwrite", _options, mpiCores);
                    OpenFoamCommandResult snappyRes = _runner.Run(caseDir, parallelCmd, _options, mpiCores);
                    if (snappyRes.ExitCode != 0)
                    {
                        throw new MeshGenerationException(
                            $"snappyHexMesh -parallel failed (ExitCode {snappyRes.ExitCode}): {FirstErrorLine(snappyRes.CombinedOutput)}");
                    }

                    OpenFoamCommandResult reconRes = _runner.Run(caseDir, "reconstructParMesh -constant", _options, mpiCores: 1);
                    if (reconRes.ExitCode != 0)
                    {
                        throw new MeshGenerationException(
                            $"reconstructParMesh failed (ExitCode {reconRes.ExitCode}): {FirstErrorLine(reconRes.CombinedOutput)}");
                    }

                    DeleteProcessorDirectories(caseDir);
                    return snappyRes.CombinedOutput;
                }
                finally
                {
                    if (stashedZero && Directory.Exists(zeroBackup) && !Directory.Exists(zeroDir))
                    {
                        Directory.Move(zeroBackup, zeroDir);
                    }
                }
            }

            OpenFoamCommandResult serialSnappy = _runner.Run(caseDir, "snappyHexMesh -overwrite", _options, mpiCores: 1);
            if (serialSnappy.ExitCode != 0)
            {
                throw new MeshGenerationException(
                    $"snappyHexMesh failed (ExitCode {serialSnappy.ExitCode}): {FirstErrorLine(serialSnappy.CombinedOutput)}");
            }

            return serialSnappy.CombinedOutput;
        }

        private void RunCfMesh(string caseDir)
        {
            OpenFoamCommandResult cfRes = _runner.Run(caseDir, "cartesianMesh", _options, mpiCores: 1);
            if (cfRes.ExitCode != 0)
            {
                throw new MeshGenerationException(
                    $"cfMesh (cartesianMesh) failed (ExitCode {cfRes.ExitCode}): {FirstErrorLine(cfRes.CombinedOutput)}");
            }
        }

        private (OpenFoamMeshQualityReport Report, OpenFoamMeshGateResult Gate) RunAndValidateCheckMesh(
            string caseDir,
            string snappyLog,
            IReadOnlyCollection<string>? wallPatchNames = null)
        {
            OpenFoamCommandResult checkRes = _runner.Run(caseDir, "checkMesh", _options, mpiCores: 1);
            if (checkRes.ExitCode != 0)
            {
                throw new MeshGenerationException(
                    $"checkMesh failed (ExitCode {checkRes.ExitCode}): {FirstErrorLine(checkRes.CombinedOutput)}");
            }

            string wallName = string.IsNullOrWhiteSpace(_options.WallPatchName) ? "wall" : _options.WallPatchName.Trim();
            IReadOnlyCollection<string> wallPatches = wallPatchNames is { Count: > 0 } ? wallPatchNames : new[] { wallName };
            OpenFoamMeshQualityReport report = OpenFoamMeshQualityParser.Parse(checkRes.CombinedOutput, snappyLog, wallPatches);
            OpenFoamMeshGateResult gate = OpenFoamMeshQualityParser.EvaluateGates(report, _options);
            return (report, gate);
        }

        private void PopulateMetrics(OpenFoamMeshQualityReport report, bool usedFallback, OpenFoamMeshPlan? meshPlan, int boundaryLayerStage, int layerRetryStage = 0)
        {
            _lastMetrics["MeshCells"] = report.Cells;
            _lastMetrics["MeshCells_Hexa"] = report.Hexahedra;
            _lastMetrics["MeshCells_Prism"] = report.Prisms;
            _lastMetrics["MeshCells_Tet"] = report.Tetrahedra;
            _lastMetrics["MeshCells_Poly"] = report.Polyhedra;
            _lastMetrics["BoundaryLayerStage"] = usedFallback ? 3f : (float)boundaryLayerStage;
            _lastMetrics["OpenFoam_LayerRetryStage"] = layerRetryStage;
            _lastMetrics[BudgetCappedKey] = report.HitCellBudgetCap ? 1f : 0f;

            if (float.IsFinite(report.MaxNonOrthogonality))
                _lastMetrics["MeshNonOrthoMax"] = report.MaxNonOrthogonality;
            if (float.IsFinite(report.MaxSkewness))
                _lastMetrics["MeshSkewnessMax"] = report.MaxSkewness;

            // y+ the layer planning actually aims for (raised above TargetYPlus when the first layer would be too thin).
            _lastMetrics[EffectiveTargetYPlusKey] = meshPlan is { EffectiveTargetYPlus: > 0f }
                ? meshPlan.EffectiveTargetYPlus
                : _options.TargetYPlus;

            if (_options.AddLayers)
            {
                _lastMetrics["BoundaryLayerLayers"] = meshPlan?.EffectiveLayers ?? _options.BoundaryLayerLayers;
                if (float.IsFinite(report.LayerCoveragePercent))
                    _lastMetrics["BoundaryLayerCoveragePct"] = report.LayerCoveragePercent;
                if (float.IsFinite(report.AvgLayerThicknessM))
                    _lastMetrics["BoundaryLayerThicknessMm"] = report.AvgLayerThicknessM * 1000f;
            }

            // Hydraulic diameter the auto-mesher derived from the inlet (internal flow): lets the solver compute Re
            // with the same length instead of the ReferenceLength fallback.
            bool isExternal = string.Equals(_options.DomainMode?.Trim(), "External3D", StringComparison.OrdinalIgnoreCase);
            if (!isExternal && meshPlan != null && float.IsFinite(meshPlan.CharacteristicLengthM) && meshPlan.CharacteristicLengthM > 0f)
                _lastMetrics[HydraulicDiameterKey] = meshPlan.CharacteristicLengthM;

            _lastMetrics[ModelRecord.MeshFallbackKey] = usedFallback ? 1f : 0f;
        }

        /// <summary>
        /// Logs the per-channel Reynolds range of the 1D network calculation for the fluid and flow rate of this case, warns when
        /// turbulence model or wall treatment do not fit, and publishes the converted values for the results table.
        /// </summary>
        private void ReportChannelReynolds(MeshRequest request, OpenFoamCaseInfo caseInfo)
        {
            float volumeFlow = OpenFoamCaseGenerator.ResolveEffectiveSpeed(_options, caseInfo.InletAreaM2) * caseInfo.InletAreaM2;
            if (ChannelReynoldsAdvisor.Resolve(request.Geometry?.Metrics, _options, volumeFlow) is not { } range) return;

            _lastMetrics[ChannelReynoldsMetrics.MinKey] = range.Min;
            _lastMetrics[ChannelReynoldsMetrics.MaxKey] = range.Max;
            _lastMetrics[ChannelReynoldsMetrics.FlowParameterKey] = range.FlowParameterM;
            SimulationLog.Detail(string.Create(
                CultureInfo.InvariantCulture, $"Channel Reynolds numbers (1D): {range.Min:0} (smallest) to {range.Max:0} (largest)"));
            foreach (string warning in ChannelReynoldsAdvisor.Check(range, _options))
                SimulationLog.Warning(warning);
        }

        /// <summary>Record key (meters) under which the mesher publishes the hydraulic diameter of internal flows.</summary>
        public const string HydraulicDiameterKey = "HydraulicDiameterM";

        /// <summary>Record key under which the mesher publishes the y+ the layer planning aimed for.</summary>
        public const string EffectiveTargetYPlusKey = "EffectiveTargetYPlus";

        /// <summary>Record key: 1 if snappyHexMesh stopped refining at <c>maxGlobalCells</c> / <c>maxLocalCells</c>, else 0.</summary>
        public const string BudgetCappedKey = "Mesh_BudgetCapped";

        private static void CleanPreviousMeshArtifacts(string caseDir)
        {
            CleanPolyMeshOnly(caseDir);
            DeleteProcessorDirectories(caseDir);
            DeletePreviousSolverResults(caseDir);
        }

        /// <summary>
        /// Removes results of an earlier run in the same case directory. OpenFOAM appends to existing function-object output
        /// (<c>surfaceFieldValue_0.dat</c>), so the post-processor would read the old values without any error.
        /// </summary>
        private static void DeletePreviousSolverResults(string caseDir)
        {
            if (!Directory.Exists(caseDir)) return;

            foreach (string dir in Directory.EnumerateDirectories(caseDir).ToList())
            {
                string name = Path.GetFileName(dir);
                bool isTime = float.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out float time) && time > 0f;
                if (isTime || name is "postProcessing" or "VTK")
                    Directory.Delete(dir, recursive: true);
            }
        }

        private static void CleanPolyMeshOnly(string caseDir)
        {
            string polyMeshDir = Path.Combine(caseDir, "constant", "polyMesh");
            if (Directory.Exists(polyMeshDir))
            {
                try { Directory.Delete(polyMeshDir, recursive: true); } catch { }
            }
        }

        private static void DeleteProcessorDirectories(string caseDir)
        {
            if (!Directory.Exists(caseDir)) return;
            foreach (string dir in Directory.EnumerateDirectories(caseDir, "processor*"))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        private static string FirstErrorLine(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return "(no output)";
            string[] lines = output.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Error", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[i + 1]))
                        return $"{line} {lines[i + 1].Trim()}";
                    return line;
                }
            }
            return output.Trim().Split('\n')[^1].Trim();
        }
    }
}
