using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem.Topology;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Level-2 workflow topology optimization backend powered by the native multi-core C# (.NET 9) AM topology
    /// grower (<see cref="NativeGrowerEngine"/>, WP 7.5-FEM.2).
    /// <para>
    /// Zero external dependencies (no Python or Conda runtime). Keeps <see cref="DefaultBackendName"/>
    /// (<c>"VoxelSimpLangelaar"</c>) for backward-compatible workflows alongside the alias <c>"NativeAmGrower"</c>.
    /// Produces the neutral compressed density field (<c>field.topopt.field</c>) for smooth <c>IImplicit</c>
    /// hand-over to <c>PicoGkSimpReconstruct</c>, a ZLib-compressed binary VTK <c>.vti</c> (<c>field.topopt.density</c>),
    /// and <c>print_sheet.json</c> (<c>report.print_sheet</c>).
    /// </para>
    /// </summary>
    public sealed class VoxelSimpTopologyOptimizer : ITopologyOptimizer
    {
        public const string DefaultBackendName = "VoxelSimpLangelaar";
        public const string NativeBackendAlias = "NativeAmGrower";
        public const string DesignEnvelopeArtifactKey = "geometry.design_envelope";
        public const string DensityFieldArtifactKey = VoxelDensityField.ArtifactKey;
        public const string DensityVtiArtifactKey = "field.topopt.density";
        public const string PrintSheetArtifactKey = PrintSheet.ArtifactKey;
        public const string TopOptGeometryArtifactKey = "geometry.topopt";
        public const string SolidGeometryArtifactKey = "geometry.solid";

        private static readonly JsonSerializerOptions SummaryJsonOptions = new()
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly FemOptions? _femOptionsOverride;

        public VoxelSimpTopologyOptimizer(FemOptions? femOptionsOverride = null)
        {
            _femOptionsOverride = femOptionsOverride;
        }

        public string BackendName => DefaultBackendName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { DesignEnvelopeArtifactKey };

        public IReadOnlyCollection<string> ProducedArtifacts => new[]
        {
            DensityFieldArtifactKey,
            DensityVtiArtifactKey,
            PrintSheetArtifactKey
        };

        /// <summary>The native C# grower has zero external dependencies and is always available.</summary>
        public bool CheckAvailable(ProjectContext projectContext, out string details)
        {
            ArgumentNullException.ThrowIfNull(projectContext);
            details = $"Native C# AM topology grower (.NET {Environment.Version}, {Environment.ProcessorCount} logical cores, zero external dependencies)";
            return true;
        }

        /// <summary>Grower option keys a <c>TopoOpt:*</c> preset may set (accuracy only, no hardware limits).</summary>
        public static readonly IReadOnlyList<string> PresetOptionKeys = new[] { "VoxelsPerMinMember", "SolverTolerance", "FinalSolverTolerance", "MaxIterations" };

        /// <summary>
        /// WP 7.5-FEM.3C: effective step options. The step preset (<c>Preset</c> or <c>Options.Preset</c>, e.g.
        /// <c>TopoOpt:StandardFine</c>) supplies <see cref="PresetOptionKeys"/> as base values; explicit <c>Options</c> win.
        /// Returns <c>step.Options</c> unchanged when no preset is set.
        /// </summary>
        public static JsonObject? ApplyStepPreset(WorkflowStepConfig step)
        {
            ArgumentNullException.ThrowIfNull(step);
            string? presetName = SimulationPresets.StepPresetName(step.Preset, step.Options);
            PresetDefinition? preset = SimulationPresets.ResolveStepPreset(presetName);
            if (preset == null) return step.Options;

            JsonObject merged = preset.StepOptions!;
            if (step.Options != null)
            {
                foreach (KeyValuePair<string, JsonNode?> entry in step.Options)
                {
                    // options are read case-insensitively: an explicit key replaces the preset key in any spelling
                    foreach (string presetKey in merged.Select(m => m.Key).Where(k => k.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)).ToList())
                        merged.Remove(presetKey);
                    merged[entry.Key] = entry.Value?.DeepClone();
                }
            }
            foreach (string key in merged.Select(m => m.Key).Where(k => k.Equals("Preset", StringComparison.OrdinalIgnoreCase)).ToList())
                merged.Remove(key);
            SimulationLog.Detail(FormattableString.Invariant(
                $"[TOPOPT] Grower preset {preset.Name}: VoxelsPerMinMember = {merged["VoxelsPerMinMember"]}, SolverTolerance = {merged["SolverTolerance"]}, FinalSolverTolerance = {merged["FinalSolverTolerance"]}, MaxIterations = {merged["MaxIterations"]} (explicit Options win)."));
            return merged;
        }

        public CandidateRecord Optimize(TopologyOptimizationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Candidate);
            ArgumentNullException.ThrowIfNull(request.Step);
            ArgumentNullException.ThrowIfNull(request.ProjectContext);

            CandidateRecord candidate = request.Candidate;
            WorkflowStepConfig step = request.Step;
            JsonObject? options = ApplyStepPreset(step);

            string candidateDirName = SanitizePathSegment(
                string.IsNullOrWhiteSpace(candidate.CandidateId) ? "candidate" : candidate.CandidateId);
            string workDir = Path.Combine(request.StepWorkingDirectory, candidateDirName);
            Directory.CreateDirectory(workDir);

            // 1. Resolve FEM load case options & effective material
            FemOptions femOptions = LoadFemOptions(request.ProjectContext, step);
            foreach (string warning in femOptions.Validate())
                SimulationLog.Warning(warning);
            RejectUnsupportedLoads(femOptions);
            femOptions = femOptions.ResolveMetricLoads(candidate.Metrics, msg => SimulationLog.Detail(msg));
            ResolvedFemMaterial material = femOptions.Material.ResolveEffective();

            // 2. Resolve geometry & zone artifacts from candidate
            string designEnvelopeKey = GetStringOption(options, "DesignEnvelopeArtifact") ?? DesignEnvelopeArtifactKey;
            string? designEnvelopeStl = TryResolveArtifact(candidate, designEnvelopeKey)
                ?? TryResolveArtifact(candidate, OutputConventions.PrimaryGeometryArtifactKey);

            if (string.IsNullOrWhiteSpace(designEnvelopeStl) || !File.Exists(designEnvelopeStl))
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} VoxelSimpTopologyOptimizer could not find input geometry artifact "
                    + $"'{designEnvelopeKey}' (or fallback '{OutputConventions.PrimaryGeometryArtifactKey}') on candidate '{candidate.CandidateId}'.");
            }

            string nonDesignKey = !string.IsNullOrWhiteSpace(step.NonDesignArtifact)
                ? step.NonDesignArtifact.Trim()
                : (GetStringOption(options, "NonDesignArtifact") ?? "geometry.non_design");
            string? nonDesignStl = TryResolveExistingArtifact(candidate, nonDesignKey);

            string fluidVoidKey = !string.IsNullOrWhiteSpace(step.FluidVoidArtifact)
                ? step.FluidVoidArtifact.Trim()
                : (GetStringOption(options, "FluidVoidArtifact") ?? "geometry.fluid_void");
            string? fluidVoidStl = TryResolveExistingArtifact(candidate, fluidVoidKey);

            string keepOutKey = GetStringOption(options, "KeepOutArtifact") ?? "geometry.keep_out";
            string? keepOutStl = TryResolveExistingArtifact(candidate, keepOutKey);

            string? zonesManifestPath = TryResolveExistingArtifact(candidate, OutputConventions.ZonesManifestArtifactKey);
            IReadOnlyList<BoundaryZoneSpec> zones = !string.IsNullOrWhiteSpace(zonesManifestPath)
                ? LoadZonesManifest(zonesManifestPath)
                : Array.Empty<BoundaryZoneSpec>();

            // 3. Parse native grower options (including WP 7.5.4 Printer fields & Plan §E derived defaults)
            double[] buildDirection = ResolveBuildDirection(step.BuildDirection, options, material.BuildDirection);
            bool enableOverhang = GetBoolOption(options, "EnableOverhangFilter") ?? true;
            double maxOverhangDeg = GetDoubleOption(options, "MaxOverhangDeg")
                ?? (step.MaxOverhangDeg > 0f ? step.MaxOverhangDeg : 45.0);
            if (enableOverhang && Math.Abs(maxOverhangDeg - 45.0) > 1e-6)
            {
                throw new InvalidOperationException(
                    FormattableString.Invariant(
                        $"[CONFIG] MaxOverhangDeg = {maxOverhangDeg:G4} deg is not supported by the cubic-voxel 45-degree overhang filter (expected 45 deg, or set EnableOverhangFilter = false)."));
            }

            double? targetVolumeFraction = GetDoubleOption(options, "TargetVolumeFraction")
                ?? (step.TargetVolumeFraction is float tvf ? (double)tvf : null);
            double? explicitVoxelSizeMm = GetDoubleOption(options, "VoxelSizeMm");
            double? explicitFilterRadiusMm = GetDoubleOption(options, "FilterRadiusMm");
            double? legacyFilterRadiusVoxels = GetDoubleOption(options, "FilterRadiusVoxels");
            if (!explicitFilterRadiusMm.HasValue && legacyFilterRadiusVoxels.HasValue)
            {
                double refH = explicitVoxelSizeMm ?? 2.0;
                explicitFilterRadiusMm = legacyFilterRadiusVoxels.Value * refH;
                SimulationLog.Warning(FormattableString.Invariant(
                    $"[TOPOPT] FilterRadiusVoxels ({legacyFilterRadiusVoxels.Value:G4}) is deprecated; converted to FilterRadiusMm = {explicitFilterRadiusMm.Value:G4} mm."));
            }

            string? process = GetStringOption(options, "Process") ?? GetStringOption(options, "PrinterProcess");
            double lineWidthMm = GetDoubleOption(options, "LineWidthMm") ?? 0.42;
            double? explicitMinThicknessMm = GetDoubleOption(options, "MinThicknessMm") ?? GetDoubleOption(options, "MinMemberSizeMm");
            double? explicitBridgeLengthMm = GetDoubleOption(options, "BridgeLengthMm");
            double? allowedDisplacementMm = GetDoubleOption(options, "AllowedDisplacementMm");
            double complianceLimitFactor = GetDoubleOption(options, "ComplianceLimitFactor") ?? 2.5;
            double penalty = GetDoubleOption(options, "PenaltyExponent") ?? GetDoubleOption(options, "Penalty") ?? 3.0;
            int maxIterations = GetIntOption(options, "MaxIterations") ?? 150;
            double voxelsPerMinMember = GetDoubleOption(options, "VoxelsPerMinMember") ?? GrowerConfig.DefaultVoxelsPerMinMember;
            double solverTolerance = GetDoubleOption(options, "SolverTolerance") ?? MultigridSolverOptions.LoopTolerance;
            double finalSolverTolerance = GetDoubleOption(options, "FinalSolverTolerance") ?? MultigridSolverOptions.FinalTolerance;
            double convergenceTol = GetDoubleOption(options, "ConvergenceTol") ?? GetDoubleOption(options, "ConvergenceTolerance") ?? 0.02;
            bool supportNonDesignOverhangs = GetBoolOption(options, "SupportNonDesignOverhangs") ?? true;
            bool robustMinThickness = GetBoolOption(options, "RobustMinimumThickness") ?? true;
            bool selfWeight = GetBoolOption(options, "SelfWeight") ?? true;
            int maxDegreeOfParallelism = GetIntOption(options, "MaxDegreeOfParallelism") ?? -1;
            double? maxRamGb = GetDoubleOption(options, "MaxRamGb")
                ?? (request.ProjectContext.Simulation.MaxRamGb is float cfgRam ? (double)cfgRam : null);
            string voxelSizeGuard = (GetStringOption(options, "VoxelSizeGuard") ?? "Error").Trim();
            ThinWallPolicy thinWallPolicy = voxelSizeGuard.Equals("Warn", StringComparison.OrdinalIgnoreCase)
                ? ThinWallPolicy.Warn
                : ThinWallPolicy.Error;

            // WP 7.5-FEM.2B: CalculiX feedback (limit scales, reinforcement spheres in world mm, warm start, repulsion)
            TopologyFeedback? feedback = request.Feedback;
            IReadOnlyList<(double X, double Y, double Z, double RadiusMm)>? reinforcement = feedback?.ReinforcementRegions is { Count: > 0 } fbRegions
                ? fbRegions.Select(r => (r.XMm, r.YMm, r.ZMm, r.RadiusMm)).ToList()
                : null;

            var growerConfig = new GrowerConfig
            {
                ComplianceLimitScale = feedback?.ComplianceLimitScale ?? 1.0,
                DisplacementLimitScale = feedback?.DisplacementLimitScale ?? 1.0,
                WarmStartBeta = feedback?.WarmStartBeta ?? GrowerConfig.DefaultWarmStartBeta,
                ReinforcementRegions = reinforcement,
                PrinterProcess = process,
                LineWidthMm = lineWidthMm,
                MinMemberSizeMm = explicitMinThicknessMm,
                FilterRadiusMm = explicitFilterRadiusMm,
                VoxelSizeMm = explicitVoxelSizeMm,
                VoxelsPerMinMember = voxelsPerMinMember,
                SolverTolerance = solverTolerance,
                FinalSolverTolerance = finalSolverTolerance,
                BridgeLengthMm = explicitBridgeLengthMm,
                BuildDirection = buildDirection,
                EnableOverhangFilter = enableOverhang,
                SupportNonDesignOverhangs = supportNonDesignOverhangs,
                TargetVolumeFraction = targetVolumeFraction,
                AllowedDisplacementMm = allowedDisplacementMm,
                ComplianceLimitFactor = complianceLimitFactor,
                SelfWeight = selfWeight,
                RobustMinimumThickness = robustMinThickness,
                Penalty = penalty,
                MaxIterations = maxIterations,
                ConvergenceTolerance = convergenceTol,
                MaxRamGb = maxRamGb,
                MaxDegreeOfParallelism = maxDegreeOfParallelism,
                Log = msg => SimulationLog.Detail(msg)
            };

            // 4. Load STLs, derive settings, run thin-wall guard and execute NativeGrowerEngine
            IReadOnlyList<StlTriangle> designTriangles = StlWriter.ReadTriangles(designEnvelopeStl);
            IReadOnlyList<StlTriangle>? nonDesignTriangles = !string.IsNullOrWhiteSpace(nonDesignStl)
                ? StlWriter.ReadTriangles(nonDesignStl)
                : null;
            IReadOnlyList<StlTriangle>? fluidVoidTriangles = !string.IsNullOrWhiteSpace(fluidVoidStl)
                ? StlWriter.ReadTriangles(fluidVoidStl)
                : null;
            IReadOnlyList<StlTriangle>? keepOutTriangles = !string.IsNullOrWhiteSpace(keepOutStl)
                ? StlWriter.ReadTriangles(keepOutStl)
                : null;

            double? nonDesignMinWallMm = null;
            if (nonDesignTriangles is { Count: > 0 })
            {
                double tMin = WallThicknessEstimator.Analyze(nonDesignTriangles).MinWallThicknessMm;
                if (tMin > 0.0 && double.IsFinite(tMin))
                    nonDesignMinWallMm = tMin;
            }

            double[,] rot = BuildFrame.ComputeRotation(buildDirection);
            double[] boxSize = ComputeBuildBoxSize(designTriangles, nonDesignTriangles, rot);
            GrowerDerivedSettings derived = GrowerDerivedDefaults.Derive(growerConfig, boxSize, nonDesignMinWallMm);

            double voxelSizeMm = derived.VoxelSizeMm;
            bool voxelGuardViolated = nonDesignMinWallMm.HasValue && voxelSizeMm > 0.5 * nonDesignMinWallMm.Value + 1e-9;
            if (voxelGuardViolated)
            {
                string msg = FormattableString.Invariant(
                    $"VoxelSizeMm = {voxelSizeMm:G4} mm cannot resolve the thinnest non-design wall (t_min = {nonDesignMinWallMm!.Value:G4} mm, inward ray casting P5): VoxelSizeMm must be <= t_min / 2 = {0.5 * nonDesignMinWallMm.Value:G4} mm.");
                if (thinWallPolicy == ThinWallPolicy.Error)
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} {msg} Reduce VoxelSizeMm, or set \"VoxelSizeGuard\": \"Warn\" for an exploration run (ResultGrade Exploration).");
                }
                SimulationLog.Warning($"[TOPOPT] [EXPLORATION] {msg}");
            }

            VoxelGrid grid = VoxelGrid.FromStl(
                designTriangles,
                voxelSizeMm,
                buildDirection,
                nonDesignTriangles,
                fluidVoidTriangles,
                keepOutTriangles,
                thinWallPolicy);

            foreach (string w in grid.Warnings)
                SimulationLog.Warning($"[TOPOPT] {w}");

            IncompatibleVoxelElement element = IncompatibleVoxelElement.ForMaterial(voxelSizeMm, material);
            IReadOnlyList<VoxelLoadCase> loadCases = VoxelBoundaryConditions.Build(grid, femOptions, zones);
            foreach (VoxelLoadCase lc in loadCases)
                foreach (string w in lc.Warnings)
                    SimulationLog.Warning($"[TOPOPT] {w}");

            if (feedback != null)
            {
                double[]? warmX = null, previousXi = null;
                if (!string.IsNullOrWhiteSpace(feedback.WarmStartFieldPath))
                    warmX = LoadActiveField(feedback.WarmStartFieldPath, grid, designVariables: true);
                if (!string.IsNullOrWhiteSpace(feedback.RepulsionFieldPath))
                    previousXi = LoadActiveField(feedback.RepulsionFieldPath, grid, designVariables: false);
                growerConfig = growerConfig with { InitialDesignX = warmX, PreviousPrintedDensity = previousXi };
                string start = warmX != null
                    ? FormattableString.Invariant($"warm start (p = {growerConfig.Penalty:G3}, beta = {feedback.WarmStartBeta:G3})")
                    : "cold start";
                string repulsion = previousXi != null ? FormattableString.Invariant($", repulsion mu = {growerConfig.RepulsionMu:G3}") : "";
                SimulationLog.Detail(FormattableString.Invariant(
                    $"[TOPOPT] Feedback form {feedback.FormIndex} cycle {feedback.CycleIndex}: compliance x {feedback.ComplianceLimitScale:G5}, displacement x {feedback.DisplacementLimitScale:G5}, {feedback.ReinforcementRegions.Count} reinforcement sphere(s), {start}{repulsion}."));
            }

            var engine = new NativeGrowerEngine(grid, element, loadCases, growerConfig, derived);
            if (reinforcement != null)
                SimulationLog.Detail($"[TOPOPT] Feedback reinforcement: {engine.ReinforcedVoxels} design voxel(s) fixed to solid.");
            NativeGrowerResult growerResult = engine.Run();

            // 5. Export neutral binary density field (field.topopt.field), ZLib-compressed .vti (field.topopt.density),
            //    print_sheet.json (report.print_sheet) and topopt_summary.json
            VoxelDensityField densityField = VtiDensityWriter.ToDensityField(growerResult, out byte[] nonDesignMask);

            string densityFieldPath = Path.Combine(workDir, VoxelDensityField.DefaultFileName);
            densityField.Write(densityFieldPath);

            string densityVtiPath = Path.Combine(workDir, "density_field.vti");
            VtiDensityWriter.Write(densityVtiPath, densityField, nonDesignMask);

            string minThicknessSource = explicitMinThicknessMm.HasValue
                ? PrintSheet.ThicknessSourceUserOverride
                : (!string.IsNullOrWhiteSpace(process)
                    ? PrintSheet.ThicknessSourcePrinter
                    : PrintSheet.ThicknessSourcePartScaleFallback);

            string? effectiveProcess = process;
            if (string.IsNullOrWhiteSpace(effectiveProcess))
            {
                if (material.Model == FemMaterialModel.OrthotropicFdm || material.Condition.StartsWith("FDM", StringComparison.OrdinalIgnoreCase))
                    effectiveProcess = PrinterProcesses.Fdm;
                else if (material.Condition.StartsWith("LPBF", StringComparison.OrdinalIgnoreCase))
                    effectiveProcess = PrinterProcesses.MetalLpbf;
            }

            PrintSheet printSheet = PrintSheet.Create(
                source: PrintSheet.SourceTopologyOptimizer,
                material: material.Name,
                buildDirection: buildDirection,
                layerModelActive: material.Model == FemMaterialModel.OrthotropicFdm,
                minMemberThicknessMm: growerResult.Settings.MinMemberSizeMm,
                minThicknessSource: minThicknessSource,
                process: effectiveProcess,
                overhangRuleDeg: maxOverhangDeg,
                bridgeLengthMm: growerResult.Settings.BridgeLengthMm);
            string printSheetPath = Path.Combine(workDir, PrintSheet.FileName);
            printSheet.Write(printSheetPath);

            var summaryPayload = new Dictionary<string, object?>
            {
                ["Backend"] = DefaultBackendName,
                ["FormulationMode"] = growerResult.FormulationMode,
                ["Status"] = growerResult.Status,
                ["Accepted"] = growerResult.Accepted,
                ["Converged"] = growerResult.Converged,
                ["MinimumThicknessGoverns"] = growerResult.MinimumThicknessGoverns,
                ["Material"] = material.Name,
                ["MaterialModel"] = material.Model.ToString(),
                ["VoxelSizeMm"] = voxelSizeMm,
                ["MinMemberSizeMm"] = growerResult.Settings.MinMemberSizeMm,
                ["MinMemberSizeSource"] = growerResult.Settings.MinMemberSizeSource,
                ["FilterRadiusMm"] = growerResult.Settings.FilterRadiusMm,
                ["BridgeLengthMm"] = growerResult.Settings.BridgeLengthMm,
                ["DroppedPivots"] = growerResult.DroppedPivots,
                ["Feedback"] = feedback,
                ["ReinforcedVoxels"] = engine.ReinforcedVoxels,
                ["Metrics"] = growerResult.Metrics,
                ["Messages"] = growerResult.Messages
            };
            File.WriteAllText(
                Path.Combine(workDir, "topopt_summary.json"),
                JsonSerializer.Serialize(summaryPayload, SummaryJsonOptions),
                new UTF8Encoding(false));

            // 6. Construct updated CandidateRecord preserving all upstream artifacts & metrics
            CandidateRecord output = candidate.Clone();
            output.Artifacts[DensityFieldArtifactKey] = densityFieldPath;
            output.Artifacts[DensityVtiArtifactKey] = densityVtiPath;
            output.Artifacts[PrintSheetArtifactKey] = printSheetPath;

            foreach (var kvp in growerResult.Metrics)
            {
                if (double.IsFinite(kvp.Value))
                    output.Metrics[kvp.Key] = (float)kvp.Value;
            }
            output.Metrics["TopoOpt_VoxelSizeMm"] = (float)voxelSizeMm;
            if (nonDesignMinWallMm.HasValue)
                output.Metrics["TopoOpt_NonDesignMinWallMm"] = (float)nonDesignMinWallMm.Value;
            output.Metrics["TopoOpt_VoxelSizeGuardViolated"] = voxelGuardViolated ? 1f : 0f;

            return output;
        }

        /// <summary>
        /// WP 7.5-FEM.2B: reads a density field of an earlier run on the same grid and returns its design variables x
        /// (<paramref name="designVariables"/> = true, warm start) or its printed density ξ (false, repulsion) in active voxel
        /// order. The grid (dimensions, voxel size, origin, build rotation) must match exactly; otherwise a warm start would
        /// silently mix two different designs.
        /// </summary>
        internal static double[] LoadActiveField(string path, VoxelGrid grid, bool designVariables)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(grid);
            string purpose = designVariables ? "warm-start" : "repulsion";
            if (!File.Exists(path))
                throw new FileNotFoundException($"{OutputConventions.ErrorTag} Feedback {purpose} density field '{path}' does not exist.", path);
            VoxelDensityField field = VoxelDensityField.Read(path);

            double h = grid.VoxelSizeMm;
            bool sameDims = field.Nx == grid.Nx && field.Ny == grid.Ny && field.Nz == grid.Nz;
            bool sameSize = Math.Abs(field.VoxelSizeMm - h) <= 1e-9 * Math.Max(1.0, h);
            bool sameOrigin = field.OriginMm.Length == 3 && Enumerable.Range(0, 3).All(d => Math.Abs(field.OriginMm[d] - grid.Origin[d]) <= 1e-6 * Math.Max(1.0, h));
            double[] rotation = VoxelDensityField.FlattenRotation(grid.BuildRotation);
            bool sameRotation = field.BuildRotation.Length == rotation.Length
                && field.BuildRotation.Zip(rotation).All(p => Math.Abs(p.First - p.Second) <= 1e-9);
            if (!(sameDims && sameSize && sameOrigin && sameRotation))
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"[CONFIG] Feedback {purpose} density field '{path}' ({field.Nx} x {field.Ny} x {field.Nz} voxels, h = {field.VoxelSizeMm:G6} mm) does not match the grower grid ")
                    + FormattableString.Invariant($"({grid.Nx} x {grid.Ny} x {grid.Nz} voxels, h = {h:G6} mm) in dimensions, voxel size, origin or build direction."));

            float[]? source = designVariables ? field.DesignVariableX : field.PrintedDensity;
            if (source == null)
                throw new InvalidOperationException($"[CONFIG] Feedback warm-start density field '{path}' carries no design variables x (DesignVariableX).");
            var values = new double[grid.ActiveElementCount];
            int[] active = grid.ActiveElements;
            for (int a = 0; a < active.Length; a++) values[a] = source[active[a]];
            return values;
        }

        /// <summary>
        /// The voxel model has no distributing coupling and no centrifugal load. Optimizing without them would silently
        /// produce a design for other loads than the CalculiX step checks.
        /// </summary>
        internal static void RejectUnsupportedLoads(FemOptions femOptions)
        {
            foreach (FemLoadCaseSpec loadCase in femOptions.GetEffectiveLoadCases())
            {
                if (loadCase.Centrifugal is { Rpm: > 0.0 })
                    throw new InvalidOperationException(BuildUnsupportedLoadMessage(loadCase.Name, null, centrifugal: true));

                FemBoundaryConditionSpec? coupling = loadCase.BoundaryConditions.Find(bc => bc.IsCoupling);
                if (coupling != null)
                    throw new InvalidOperationException(BuildUnsupportedLoadMessage(loadCase.Name, coupling, centrifugal: false));
            }
        }

        /// <summary>Actionable rejection message for a load the voxel model cannot represent.</summary>
        internal static string BuildUnsupportedLoadMessage(string? loadCaseName, FemBoundaryConditionSpec? coupling, bool centrifugal)
        {
            string caseLabel = string.IsNullOrWhiteSpace(loadCaseName) ? "(default)" : loadCaseName;
            const string Prefix = "[CONFIG] VoxelSimpTopologyOptimizer cannot represent ";
            const string RefHint = "Give the topology step its own FEM options file via the workflow step's \"LoadCaseRef\" "
                + "(e.g. \"LoadCaseRef\": \"fem_topology\" -> solvers/fem_topology.json) and keep the original load in the CalculiX check step.";

            if (centrifugal)
            {
                return Prefix + $"the 'Centrifugal' body load (load case '{caseLabel}'); only CalculiX (*DLOAD, CENTRIF) supports it. "
                    + RefHint + " In that file replace Centrifugal with a statically equivalent load: either GravityMmS2 set to the "
                    + "centripetal acceleration ω²·r at the mass centroid (ω = 2π·Rpm/60, r = radial centroid distance in mm, direction radially outward), "
                    + "or a TotalForce F = m·ω²·r on the hub/mounting zone.";
            }

            string zone = coupling?.Zone ?? "?";
            if (coupling?.Type == FemBoundaryConditionType.Moment)
            {
                return Prefix + $"the 'Moment' load on zone '{zone}' (load case '{caseLabel}'): it needs a distributing coupling (RBE3), which only CalculiX provides. "
                    + RefHint + " In that file replace the moment with a statically equivalent TotalForce couple: split the zone into two "
                    + "zones a lever arm d apart (perpendicular to the moment axis) and apply opposite TotalForce loads of magnitude F = M / d "
                    + "(e.g. M = 50 N·m = 50000 N·mm, d = 40 mm -> F = 1250 N on each zone, opposite directions).";
            }

            return Prefix + $"the 'RemoteForce' load on zone '{zone}' (load case '{caseLabel}'): it needs a distributing coupling (RBE3), which only CalculiX provides. "
                + RefHint + " In that file replace it with a TotalForce of the same ForceN directly on the zone; the transfer moment "
                + "M = r x F (r = ReferencePointMm minus zone centroid) must be added as a TotalForce couple F = M / d on two zones a lever arm d apart "
                + "(e.g. F = 1000 N at r = 30 mm -> M = 30000 N·mm; d = 60 mm -> ±500 N), or neglected only if r is small compared to the part size.";
        }

        /// <summary>
        /// Loads a <c>zones.manifest</c> JSON file supporting both the direct array format
        /// (<c>[{ "Name": ..., "Origin": { "X": ... } }]</c>) and the wrapped object format
        /// (<c>{ "boundaryZones": [{ "name": ..., "origin": [x, y, z] }] }</c>).
        /// </summary>
        internal static IReadOnlyList<BoundaryZoneSpec> LoadZonesManifest(string zonesManifestPath)
        {
            string json = File.ReadAllText(zonesManifestPath, Encoding.UTF8);
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            JsonElement root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
            }
            else if (root.ValueKind == JsonValueKind.Object && TryGetJsonPropertyIgnoreCase(root, "boundaryZones", out JsonElement bz) && bz.ValueKind == JsonValueKind.Array)
            {
                array = bz;
            }
            else
            {
                throw new InvalidDataException($"Unsupported zones manifest JSON structure in '{zonesManifestPath}'.");
            }

            var zones = new List<BoundaryZoneSpec>();
            foreach (JsonElement elem in array.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object) continue;
                string name = TryGetJsonString(elem, "name") ?? "";
                BoundaryZoneRole role = ParseEnumOrDefault(elem, "role", BoundaryZoneRole.Mount);
                BoundaryZoneShape shape = ParseEnumOrDefault(elem, "shape", BoundaryZoneShape.Box);
                Vector3 origin = ParseVector3(elem, "origin", Vector3.Zero);
                Vector3 axis = ParseVector3(elem, "axis", Vector3.UnitZ);
                Vector3 secondaryAxis = ParseVector3(elem, "secondaryAxis", Vector3.Zero);
                float radiusMm = TryGetJsonFloat(elem, "radiusMm") ?? 0f;
                float innerRadiusMm = TryGetJsonFloat(elem, "innerRadiusMm") ?? 0f;
                float lengthMm = TryGetJsonFloat(elem, "lengthMm") ?? 0f;
                Vector3 sizeMm = ParseVector3(elem, "sizeMm", Vector3.Zero);
                string? patchStlPath = TryGetJsonString(elem, "patchStlPath");

                zones.Add(new BoundaryZoneSpec(
                    name,
                    role,
                    shape,
                    origin,
                    axis,
                    secondaryAxis,
                    radiusMm,
                    innerRadiusMm,
                    lengthMm,
                    sizeMm,
                    patchStlPath));
            }
            return zones;
        }

        private FemOptions LoadFemOptions(ProjectContext context, WorkflowStepConfig step)
        {
            if (_femOptionsOverride != null)
                return _femOptionsOverride;

            string rawRef = string.IsNullOrWhiteSpace(step.LoadCaseRef) ? "fem" : step.LoadCaseRef.Trim();
            string normalized = rawRef.Replace('\\', '/');
            if (normalized.StartsWith("solvers/", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring("solvers/".Length);
            if (normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(0, normalized.Length - ".json".Length);
            if (string.IsNullOrWhiteSpace(normalized))
                normalized = "fem";

            return context.LoadSolverOptions<FemOptions>(normalized);
        }

        private static double[] ComputeBuildBoxSize(
            IReadOnlyList<StlTriangle> designEnvelope,
            IReadOnlyList<StlTriangle>? nonDesign,
            double[,] r)
        {
            var min = new[] { double.MaxValue, double.MaxValue, double.MaxValue };
            var max = new[] { double.MinValue, double.MinValue, double.MinValue };
            Span<double> p = stackalloc double[3];
            foreach (IReadOnlyList<StlTriangle>? set in new[] { designEnvelope, nonDesign })
            {
                if (set == null) continue;
                foreach (StlTriangle t in set)
                {
                    for (int v = 0; v < 3; v++)
                    {
                        Vector3 q = v == 0 ? t.A : v == 1 ? t.B : t.C;
                        BuildFrame.ToBuild(r, q.X, q.Y, q.Z, p);
                        for (int d = 0; d < 3; d++)
                        {
                            if (p[d] < min[d]) min[d] = p[d];
                            if (p[d] > max[d]) max[d] = p[d];
                        }
                    }
                }
            }
            return new[]
            {
                Math.Max(0.0, max[0] - min[0]),
                Math.Max(0.0, max[1] - min[1]),
                Math.Max(0.0, max[2] - min[2])
            };
        }

        private static string? TryResolveArtifact(CandidateRecord candidate, string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            return candidate.Artifacts.TryGetValue(key.Trim(), out string? path) && !string.IsNullOrWhiteSpace(path)
                ? path
                : null;
        }

        private static string? TryResolveExistingArtifact(CandidateRecord candidate, string key)
        {
            string? path = TryResolveArtifact(candidate, key);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        }

        private static double[] ResolveBuildDirection(float[]? stepBuildDir, JsonObject? options, double[] materialBuildDir)
        {
            if (stepBuildDir != null && stepBuildDir.Length >= 3)
                return new double[] { stepBuildDir[0], stepBuildDir[1], stepBuildDir[2] };

            if (TryGetPropertyIgnoreCase(options, "BuildDirection", out JsonNode? node) && node is JsonArray arr && arr.Count >= 3)
            {
                var vec = new double[3];
                bool ok = true;
                for (int i = 0; i < 3; i++)
                {
                    if (arr[i] is JsonValue jv && jv.TryGetValue(out double d))
                        vec[i] = d;
                    else
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return vec;
            }

            if (materialBuildDir is { Length: >= 3 })
                return new[] { materialBuildDir[0], materialBuildDir[1], materialBuildDir[2] };

            return new[] { 0.0, 0.0, 1.0 };
        }

        private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static string? TryGetJsonString(JsonElement obj, string name)
        {
            if (!TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement el)) return null;
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }

        private static float? TryGetJsonFloat(JsonElement obj, string name)
        {
            if (!TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement el)) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float f) && float.IsFinite(f))
                return f;
            return null;
        }

        private static TEnum ParseEnumOrDefault<TEnum>(JsonElement obj, string name, TEnum fallback) where TEnum : struct, Enum
        {
            if (!TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement el)) return fallback;
            if (el.ValueKind == JsonValueKind.String && Enum.TryParse(el.GetString(), ignoreCase: true, out TEnum parsed))
                return parsed;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num) && Enum.IsDefined(typeof(TEnum), num))
                return (TEnum)Enum.ToObject(typeof(TEnum), num);
            return fallback;
        }

        private static Vector3 ParseVector3(JsonElement obj, string name, Vector3 fallback)
        {
            if (!TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement el)) return fallback;
            if (el.ValueKind == JsonValueKind.Array)
            {
                var vals = new float[3];
                int idx = 0;
                foreach (JsonElement item in el.EnumerateArray())
                {
                    if (idx < 3 && item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float v))
                        vals[idx] = v;
                    idx++;
                }
                return idx >= 3 ? new Vector3(vals[0], vals[1], vals[2]) : fallback;
            }
            if (el.ValueKind == JsonValueKind.Object)
            {
                float x = TryGetJsonFloat(el, "x") ?? fallback.X;
                float y = TryGetJsonFloat(el, "y") ?? fallback.Y;
                float z = TryGetJsonFloat(el, "z") ?? fallback.Z;
                return new Vector3(x, y, z);
            }
            return fallback;
        }

        private static bool TryGetPropertyIgnoreCase(JsonObject? obj, string key, out JsonNode? value)
        {
            value = null;
            if (obj == null) return false;
            foreach (var kvp in obj)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
            return false;
        }

        private static string? GetStringOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv && jv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
            return null;
        }

        private static double? GetDoubleOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return d;
                if (jv.TryGetValue(out float f) && float.IsFinite(f)) return f;
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed))
                    return parsed;
            }
            return null;
        }

        private static int? GetIntOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return (int)Math.Round(d);
                if (jv.TryGetValue(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    return parsed;
            }
            return null;
        }

        private static bool? GetBoolOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out bool b)) return b;
                if (jv.TryGetValue(out string? s) && bool.TryParse(s, out bool parsed)) return parsed;
            }
            return null;
        }

        private static string SanitizePathSegment(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? "candidate" : result;
        }
    }
}
