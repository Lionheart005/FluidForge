using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>Mesh / solve settings of one SealNose CHT run (Phase 2 screening defaults).</summary>
    public sealed class SealNoseCfdSettings
    {
        /// <summary>Background blockMesh cell size [mm] (Phase 2 default 1.5 mm for the 40 mm slice).</summary>
        public float BaseCellSizeMm { get; set; } = 1.5f;
        public int SurfaceLevelMin { get; set; } = 1;
        public int SurfaceLevelMax { get; set; } = 1;
        /// <summary>chtMultiRegionSimpleFoam outer iterations (endTime).</summary>
        public int MaxIterations { get; set; } = 800;
        public int MpiCores { get; set; } = 8;
        /// <summary>
        /// Phase 2: false (deviation from StandardFine, documented). NOTE: the native CHT snappyHexMeshDict writer
        /// (<see cref="OpenFoamChtMesher.WriteSnappyHexMeshDict"/>) currently writes <c>addLayers false</c> unconditionally;
        /// the flag is passed through to <see cref="OpenFoamOptions.AddLayers"/> and recorded, but has no meshing effect yet.
        /// </summary>
        public bool AddLayers { get; set; } = false;
        /// <summary>Delete processor* and numeric time directories (except 0) after metric extraction.</summary>
        public bool CleanupHeavyFiles { get; set; } = true;
    }

    /// <summary>One CHT result (O6 screening values vs. real 3D OpenFOAM CHT).</summary>
    public sealed class SealNoseCfdRecord
    {
        public string Id { get; set; } = "";
        public string Family { get; set; } = "";
        public int Seed { get; set; }
        public float O6RecoveryCold { get; set; } = float.NaN;
        public float O6PressureDropPa { get; set; } = float.NaN;
        public float CfdHeatRecovery { get; set; } = float.NaN;
        public float CfdHeatRecoveryHot { get; set; } = float.NaN;
        public float CfdPressureDropPa { get; set; } = float.NaN;
        public float CfdTotalHeatTransferW { get; set; } = float.NaN;
        public float CfdEnergyBalanceErrorPct { get; set; } = float.NaN;
        public int CfdOrphanInterfaceFaces { get; set; } = -1;
        public float CfdMaxReEst { get; set; } = float.NaN;
        public bool CfdReynoldsUnknown { get; set; }
        public bool CfdLaminarRegimeExceeded { get; set; }
        public string ResultGrade { get; set; } = ResultGrading.Exploration;
        public int CellCount { get; set; }
        public double RuntimeSec { get; set; }
        public float BaseCellSizeMm { get; set; }
        public int SurfaceLevelMax { get; set; }
        public bool AddLayers { get; set; }
        public string DeviationNote { get; set; } = "";
        public string? Error { get; set; }
        public Dictionary<string, float> Metrics { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasCfd => Error == null && float.IsFinite(CfdHeatRecovery) && float.IsFinite(CfdPressureDropPa);
    }

    /// <summary>
    /// OpenFOAM v2506 multi-region CHT runner for SealNose slice / full candidates. Reuses the native FluidForge pipeline
    /// exactly as the OpenFOAM CHT tests do: <see cref="OpenFoamCaseGenerator.Generate"/> (CHT branch) →
    /// <see cref="OpenFoamChtMesher.Run"/> → <see cref="OpenFoamSimpleSolver.Solve"/> (CHT dispatch to chtMultiRegionSimpleFoam,
    /// which calls <see cref="OpenFoamChtPostProcessor.Evaluate"/>) → <see cref="OpenFoamChtPostProcessor.EvaluateGates"/>.
    /// </summary>
    public static class SealNoseCfdRunner
    {
        public const string FluidMaterial = "Air_5C";
        public const string SolidMaterial = "PA12";
        public const float FallbackHydraulicDiameterM = 0.0032f;

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static string ResultsRoot(string repoRoot) => Path.Combine(repoRoot, "results", "SealNoseHeatExchanger");
        public static string Phase2Dir(string repoRoot) => Path.Combine(ResultsRoot(repoRoot), "phase2");

        // ------------------------------------------------------------------ Phase 2 calibration

        /// <summary>
        /// Runs CHT on every exported slice under <c>results/SealNoseHeatExchanger/phase2/slices/&lt;id&gt;</c>, then writes
        /// <c>phase2/calibration_results.json</c> and <c>logbook/phase2_calibration.md</c> with Spearman ρ (O6 vs. CFD).
        /// </summary>
        public static List<SealNoseCfdRecord> RunPhase2Calibration(string repoRoot, SealNoseCfdSettings settings, Action<string>? log = null)
        {
            string slicesRoot = Path.Combine(Phase2Dir(repoRoot), "slices");
            string candDir = Path.Combine(Phase2Dir(repoRoot), "candidates");
            string cfdRoot = Path.Combine(Phase2Dir(repoRoot), "cfd");
            var records = new List<SealNoseCfdRecord>();
            if (!Directory.Exists(slicesRoot))
                throw new DirectoryNotFoundException($"No Phase 2 slices at '{slicesRoot}' (run SEALNOSE_PHASE=2_export first).");

            foreach (string sliceDir in Directory.GetDirectories(slicesRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                string id = Path.GetFileName(sliceDir);
                if (!File.Exists(Path.Combine(sliceDir, "descriptor.json")))
                {
                    log?.Invoke($"[p2_cfd] {id}: skipped (no descriptor.json).");
                    continue;
                }

                SealNoseVariantRecord? o6 = null;
                string o6Path = Path.Combine(candDir, id + ".json");
                if (File.Exists(o6Path))
                {
                    try { o6 = JsonSerializer.Deserialize<SealNoseVariantRecord>(File.ReadAllText(o6Path), Json); }
                    catch (Exception ex) { log?.Invoke($"[p2_cfd] {id}: O6 record unreadable ({ex.Message})."); }
                }

                SealNoseCfdRecord rec = RunChtCase(repoRoot, sliceDir, Path.Combine(cfdRoot, id), settings, o6);
                records.Add(rec);
                log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"[p2_cfd] {id}: HR={rec.CfdHeatRecovery:F4} (O6 {rec.O6RecoveryCold:F4}) dp={rec.CfdPressureDropPa:F1} Pa (O6 {rec.O6PressureDropPa:F1}) " +
                    $"EB={rec.CfdEnergyBalanceErrorPct:F2}% cells={rec.CellCount} t={rec.RuntimeSec:F0}s {rec.Error ?? "OK"}"));

                // Persist after every case so a crash keeps the finished results.
                WriteCalibration(repoRoot, records, settings);
            }

            WriteCalibration(repoRoot, records, settings);
            return records;
        }

        // ------------------------------------------------------------------ single CHT case (Phase 2 slice / Phase 4 full)

        /// <summary>
        /// Runs one hot/cold/solid CHT case. <paramref name="sliceDir"/> must contain <c>hot.stl</c>, <c>cold.stl</c>,
        /// <c>solid.stl</c> (mm) and optionally <c>descriptor.json</c>; <paramref name="caseDir"/> is (re)created.
        /// </summary>
        public static SealNoseCfdRecord RunChtCase(
            string repoRoot, string sliceDir, string caseDir, SealNoseCfdSettings settings, SealNoseVariantRecord? o6 = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
            ArgumentException.ThrowIfNullOrWhiteSpace(sliceDir);
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(settings);

            var sw = Stopwatch.StartNew();
            var rec = new SealNoseCfdRecord
            {
                Id = Path.GetFileName(Path.TrimEndingDirectorySeparator(sliceDir)),
                BaseCellSizeMm = settings.BaseCellSizeMm,
                SurfaceLevelMax = settings.SurfaceLevelMax,
                AddLayers = settings.AddLayers,
                O6RecoveryCold = o6?.HeatRecoveryCold ?? float.NaN,
                O6PressureDropPa = o6?.MaxPressureDropPa ?? float.NaN
            };
            if (o6 != null) { rec.Family = o6.Family; rec.Seed = o6.Seed; }

            try
            {
                if (!IsUnder(caseDir, ResultsRoot(repoRoot)))
                    throw new InvalidOperationException($"caseDir '{caseDir}' must lie under '{ResultsRoot(repoRoot)}'.");

                string hot = Path.Combine(sliceDir, "hot.stl");
                string cold = Path.Combine(sliceDir, "cold.stl");
                string solid = Path.Combine(sliceDir, "solid.stl");
                foreach (string f in new[] { hot, cold, solid })
                    if (!File.Exists(f)) throw new FileNotFoundException($"Missing region STL '{f}'.", f);

                (float dhMm, float porosityRaw) = ReadDescriptor(Path.Combine(sliceDir, "descriptor.json"), rec);
                float dhM = dhMm > 0f && float.IsFinite(dhMm) ? dhMm * 0.001f : FallbackHydraulicDiameterM;
                float porosity = float.IsFinite(porosityRaw) ? Math.Clamp(porosityRaw, 0.1f, 0.9f) : 0.5f;
                float rCore = PortManifold.CoreRadiusMm * 0.001f; // 0.055 m
                float aRefM2 = 0.5f * MathF.PI * rCore * rCore * porosity;

                rec.DeviationNote = BuildDeviationNote(settings, dhMm, porosityRaw, porosity);

                if (Directory.Exists(caseDir)) Directory.Delete(caseDir, recursive: true);
                Directory.CreateDirectory(caseDir);

                OpenFoamOptions options = BuildOptions(settings, hot, cold, solid, dhM, aRefM2);
                SimulationConfig config = SimulationConfig.CreateDefault();
                config.MpiCores = Math.Max(1, settings.MpiCores);
                var request = new MeshRequest(hot, 1, 1, config, 1f, caseDir, MaxSolverIterations: Math.Max(1, settings.MaxIterations));

                // 1. Case generation (CHT branch: region STLs mm -> m, blockMesh zmin/zmax, snappy, decomposePar, 0/ constant/ system/).
                OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);
                OpenFoamOptions effective = info.EffectiveOptions ?? options;

                // 2. Conformal CHT meshing (blockMesh -> snappyHexMesh -> topoSet -> splitMeshRegions -> checkMesh -allRegions -> interface gate).
                var runner = new OpenFoamProcessRunner();
                ChtMeshResult mesh = OpenFoamChtMesher.Run(caseDir, effective, runner, config.MpiCores);
                rec.CellCount = mesh.TotalCells;
                rec.CfdOrphanInterfaceFaces = mesh.InterfaceAudit?.OrphanFaces ?? -1;
                if (!mesh.Success)
                    throw new InvalidOperationException($"CHT meshing failed: {mesh.FailureReason}");

                // Refresh 0/<region>/* using the actual patches discovered in constant/<region>/polyMesh/boundary after splitMeshRegions.
                OpenFoamChtCaseWriter.WriteCase(caseDir, effective, maxSolverIterations: request.MaxSolverIterations);

                // 3. Solve + native post-processing (chtMultiRegionSimpleFoam, residuals, OpenFoamChtPostProcessor.Evaluate, gates).
                var model = new ModelRecord();
                var solver = new OpenFoamSimpleSolver(effective, runner);
                solver.Solve(caseDir, model, config, caseDir);

                foreach (var kv in model.PassiveParameters)
                    rec.Metrics[kv.Key] = kv.Value;
                ExtractMetrics(rec, effective);

                // Grade: custom (non-preset) mesh settings => configuration is Exploration by construction.
                var configGrade = new ResultGradeReport(ResultGrading.Exploration,
                    new[] { "SealNoseCfdRunner custom CHT mesh settings (not a *:StandardFine preset)" });
                ResultGradeReport grade = ResultGrading.ForResult(configGrade, rec.Metrics,
                    solveSucceeded: !model.SimulationFailed, feasible: !model.SimulationFailed);
                rec.ResultGrade = grade.Grade;

                if (model.SimulationFailed)
                    rec.Error = $"Solver failed: {model.FailureReason}";
            }
            catch (Exception ex)
            {
                rec.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                // 4. Cleanup only after metric extraction (done above) and only inside results/SealNoseHeatExchanger/.
                if (settings.CleanupHeavyFiles)
                {
                    try { CleanupHeavyFiles(repoRoot, caseDir); }
                    catch (Exception ex) { rec.DeviationNote += $" | cleanup failed: {ex.Message}"; }
                }
                sw.Stop();
                rec.RuntimeSec = sw.Elapsed.TotalSeconds;
            }

            try
            {
                if (Directory.Exists(caseDir))
                    File.WriteAllText(Path.Combine(caseDir, "sealnose_cfd_record.json"), JsonSerializer.Serialize(rec, Json));
            }
            catch (IOException) { /* best effort */ }

            return rec;
        }

        /// <summary>Native CHT options: hot (zmin→zmax), cold (zmax→zmin), PA12 solid; laminar Air_5C at 15 m³/h each.</summary>
        public static OpenFoamOptions BuildOptions(
            SealNoseCfdSettings settings, string hotStl, string coldStl, string solidStl, float hydraulicDiameterM, float reynoldsRefAreaM2)
        {
            int lMin = Math.Max(0, settings.SurfaceLevelMin);
            int lMax = Math.Max(lMin, settings.SurfaceLevelMax);
            int iters = Math.Max(1, settings.MaxIterations);

            ChtRegionSpec Fluid(string name, string stl, float tIn, string inlet, string outlet, float dirZ) => new()
            {
                Name = name,
                Kind = "Fluid",
                MaterialPreset = FluidMaterial,
                TurbulenceModel = "laminar",
                SurfaceFile = stl,
                RefinementLevelMin = lMin,
                RefinementLevelMax = lMax,
                InletPatches = new[] { inlet },
                OutletPatches = new[] { outlet },
                InletTemperatureK = tIn,
                VolumetricFlowRate = PortManifold.VolumeFlowM3S, // no InletVelocityMs
                InletDirection = new[] { 0f, 0f, dirZ },
                HydraulicDiameterM = hydraulicDiameterM,
                ReynoldsReferenceAreaM2 = reynoldsRefAreaM2
            };

            return new OpenFoamOptions
            {
                TurbulenceModel = "laminar",
                BaseCellSizeMm = settings.BaseCellSizeMm,
                AddLayers = settings.AddLayers,
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "SnappyHexMesh",
                    InitialTemperatureK = 0.5f * (PortManifold.HotInletTempK + PortManifold.ColdInletTempK),
                    MaxInterfaceOrphanFaces = 0,
                    MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                    CoupledEnergyBalanceGate = "Warn",
                    OuterIterations = iters,
                    WriteInterval = Math.Max(1, iters / 4),
                    Regions = new List<ChtRegionSpec>
                    {
                        Fluid("hot", hotStl, PortManifold.HotInletTempK, "zmin", "zmax", 1f),
                        Fluid("cold", coldStl, PortManifold.ColdInletTempK, "zmax", "zmin", -1f),
                        new()
                        {
                            Name = "solid",
                            Kind = "Solid",
                            MaterialPreset = SolidMaterial,
                            SurfaceFile = solidStl,
                            RefinementLevelMin = lMin,
                            RefinementLevelMax = lMax
                        }
                    }
                }
            };
        }

        private static void ExtractMetrics(SealNoseCfdRecord rec, OpenFoamOptions options)
        {
            float Get(string key) => rec.Metrics.TryGetValue(key, out float v) ? v : float.NaN;

            rec.CfdHeatRecovery = Get(OpenFoamChtPostProcessor.HeatRecoveryKey);
            rec.CfdHeatRecoveryHot = Get(OpenFoamChtPostProcessor.HeatRecoveryHotKey);
            rec.CfdTotalHeatTransferW = Get(OpenFoamChtPostProcessor.TotalFluidQKey);
            rec.CfdEnergyBalanceErrorPct = Get(OpenFoamChtPostProcessor.EnergyBalanceErrorKey);
            rec.CfdMaxReEst = Get(OpenFoamChtPostProcessor.MaxReynoldsKey);
            rec.CfdReynoldsUnknown = Get(OpenFoamChtPostProcessor.ReynoldsUnknownKey) >= 0.5f;
            rec.CfdLaminarRegimeExceeded = Get(OpenFoamChtPostProcessor.LaminarRegimeExceededKey) >= 0.5f;

            float orphans = Get(OpenFoamChtPostProcessor.OrphanFacesKey);
            if (float.IsFinite(orphans)) rec.CfdOrphanInterfaceFaces = (int)orphans;

            // Max over both fluid regions (consistent with O6 MaxPressureDropPa); fall back to the aggregate key.
            float dpHot = Get(OpenFoamChtPostProcessor.FluidPressureDropKey("hot"));
            float dpCold = Get(OpenFoamChtPostProcessor.FluidPressureDropKey("cold"));
            float dp = new[] { dpHot, dpCold }.Where(float.IsFinite).DefaultIfEmpty(float.NaN).Max();
            rec.CfdPressureDropPa = float.IsFinite(dp) ? dp : Get(OpenFoamChtPostProcessor.PressureDropKey);
            _ = options;
        }

        private static (float DhMm, float Porosity) ReadDescriptor(string path, SealNoseCfdRecord rec)
        {
            if (!File.Exists(path)) return (0f, float.NaN);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;

            float F(string name) => root.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number
                ? e.GetSingle() : float.NaN;

            if (root.TryGetProperty("Id", out JsonElement id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(id.GetString()))
                rec.Id = id.GetString()!;
            if (string.IsNullOrEmpty(rec.Family) && root.TryGetProperty("Family", out JsonElement fam) && fam.ValueKind == JsonValueKind.String)
                rec.Family = fam.GetString() ?? "";
            if (rec.Seed == 0 && root.TryGetProperty("Seed", out JsonElement seed) && seed.ValueKind == JsonValueKind.Number)
                rec.Seed = seed.GetInt32();

            return (F("HydraulicDiameterMm"), F("Porosity"));
        }

        private static string BuildDeviationNote(SealNoseCfdSettings s, float dhMm, float porosityRaw, float porosity)
        {
            var parts = new List<string>();
            if (!s.AddLayers)
                parts.Add("AddLayers=false (deviation from StandardFine: no boundary-layer cells, Phase 2 screening)");
            else
                parts.Add("AddLayers=true requested, but the native CHT snappyHexMeshDict writer emits 'addLayers false' (no layers actually added)");
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"BaseCell={s.BaseCellSizeMm:F2}mm, SurfLevel=[{s.SurfaceLevelMin},{s.SurfaceLevelMax}], Iter={s.MaxIterations}, MPI={s.MpiCores}"));
            if (!(dhMm > 0f) || !float.IsFinite(dhMm))
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"D_h fallback {FallbackHydraulicDiameterM * 1000f:F1} mm (descriptor D_h={dhMm})"));
            string porNote = !float.IsFinite(porosityRaw)
                ? ", default (missing)"
                : porosityRaw != porosity
                    ? ", clamped from " + porosityRaw.ToString("F3", CultureInfo.InvariantCulture)
                    : "";
            parts.Add("Re A_ref = 0.5*pi*0.055^2*porosity(" + porosity.ToString("F3", CultureInfo.InvariantCulture) + porNote
                      + ") for BOTH hot and cold (no per-fluid FlowFraction available)");
            parts.Add("CoupledEnergyBalanceGate=Warn (metrics kept, energy balance reported)");
            return string.Join("; ", parts);
        }

        // ------------------------------------------------------------------ cleanup

        /// <summary>
        /// Deletes <c>processor*</c> directories and every numeric time directory except <c>0</c> in <paramref name="caseDir"/>.
        /// Refuses to touch anything that is not strictly below <c>results/SealNoseHeatExchanger/</c>.
        /// </summary>
        public static int CleanupHeavyFiles(string repoRoot, string caseDir)
        {
            string root = ResultsRoot(repoRoot);
            if (!IsUnder(caseDir, root))
                throw new InvalidOperationException($"Refusing cleanup: '{caseDir}' is not under '{root}'.");
            if (!Directory.Exists(caseDir)) return 0;

            int deleted = 0;
            foreach (string dir in Directory.GetDirectories(caseDir))
            {
                string name = Path.GetFileName(dir);
                bool processor = name.StartsWith("processor", StringComparison.Ordinal);
                bool timeDir = name != "0"
                               && double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out double t)
                               && double.IsFinite(t);
                if (!processor && !timeDir) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue; // never follow symlinks
                Directory.Delete(dir, recursive: true);
                deleted++;
            }
            return deleted;
        }

        private static bool IsUnder(string path, string root)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            return full.StartsWith(r, StringComparison.Ordinal) && full.Length > r.Length;
        }

        // ------------------------------------------------------------------ Spearman

        /// <summary>
        /// Spearman rank correlation with average ranks for ties (Pearson correlation of the rank vectors).
        /// Non-finite pairs are ignored; returns NaN for fewer than 2 pairs or zero rank variance.
        /// </summary>
        public static double Spearman(IReadOnlyList<(double X, double Y)> pairs)
        {
            ArgumentNullException.ThrowIfNull(pairs);
            var valid = pairs.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).ToList();
            int n = valid.Count;
            if (n < 2) return double.NaN;

            double[] rx = AverageRanks(valid.Select(p => p.X).ToArray());
            double[] ry = AverageRanks(valid.Select(p => p.Y).ToArray());
            double mx = rx.Average(), my = ry.Average();
            double sxy = 0, sxx = 0, syy = 0;
            for (int i = 0; i < n; i++)
            {
                double dx = rx[i] - mx, dy = ry[i] - my;
                sxy += dx * dy; sxx += dx * dx; syy += dy * dy;
            }
            return sxx <= 0 || syy <= 0 ? double.NaN : sxy / Math.Sqrt(sxx * syy);
        }

        /// <summary>1-based ranks; tied values receive the mean of the ranks they span.</summary>
        public static double[] AverageRanks(IReadOnlyList<double> values)
        {
            int n = values.Count;
            int[] order = Enumerable.Range(0, n).OrderBy(i => values[i]).ToArray();
            var ranks = new double[n];
            int k = 0;
            while (k < n)
            {
                int j = k;
                while (j + 1 < n && values[order[j + 1]] == values[order[k]]) j++;
                double avg = (k + j) / 2.0 + 1.0;
                for (int m = k; m <= j; m++) ranks[order[m]] = avg;
                k = j + 1;
            }
            return ranks;
        }

        // ------------------------------------------------------------------ reporting

        private static void WriteCalibration(string repoRoot, IReadOnlyList<SealNoseCfdRecord> records, SealNoseCfdSettings settings)
        {
            var ok = records.Where(r => r.HasCfd).ToList();
            var hrPairs = ok.Select(r => ((double)r.O6RecoveryCold, (double)r.CfdHeatRecovery)).ToList();
            var dpPairs = ok.Select(r => ((double)r.O6PressureDropPa, (double)r.CfdPressureDropPa)).ToList();
            double rhoHr = Spearman(hrPairs);
            double rhoDp = Spearman(dpPairs);
            int nHr = hrPairs.Count(p => double.IsFinite(p.Item1) && double.IsFinite(p.Item2));
            int nDp = dpPairs.Count(p => double.IsFinite(p.Item1) && double.IsFinite(p.Item2));

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["GeneratedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["Settings"] = settings,
                ["SpearmanHeatRecovery"] = rhoHr,
                ["SpearmanHeatRecoveryN"] = nHr,
                ["SpearmanPressureDrop"] = rhoDp,
                ["SpearmanPressureDropN"] = nDp,
                ["Records"] = records
            };
            Directory.CreateDirectory(Phase2Dir(repoRoot));
            File.WriteAllText(Path.Combine(Phase2Dir(repoRoot), "calibration_results.json"), JsonSerializer.Serialize(payload, Json));

            static string Fmt(double v, string f) => double.IsFinite(v) ? v.ToString(f, CultureInfo.InvariantCulture) : "n/a";

            var md = new StringBuilder();
            md.AppendLine("# Phase 2 — O6 vs. OpenFOAM CHT Calibration");
            md.AppendLine();
            md.AppendLine("Native FluidForge CHT pipeline (`OpenFoamCaseGenerator.Generate` → `OpenFoamChtMesher.Run` → `OpenFoamSimpleSolver.Solve` / `chtMultiRegionSimpleFoam` → `OpenFoamChtPostProcessor`), "
                          + $"`{FluidMaterial}` / `{SolidMaterial}`, laminar, 15 m³/h per fluid, hot {PortManifold.HotInletTempK:F2} K (zmin→zmax), cold {PortManifold.ColdInletTempK:F2} K (zmax→zmin).");
            md.AppendLine();
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- Settings: BaseCell {settings.BaseCellSizeMm:F2} mm, SurfaceLevel [{settings.SurfaceLevelMin},{settings.SurfaceLevelMax}], MaxIterations {settings.MaxIterations}, MPI {settings.MpiCores}, AddLayers {settings.AddLayers}, Cleanup {settings.CleanupHeavyFiles}"));
            md.AppendLine("- Deviations (honest): AddLayers=false in Phase 2 (not StandardFine → all results `Exploration`); the native CHT snappy writer emits `addLayers false` regardless; "
                          + "Reynolds reference area = 0.5·π·0.055²·porosity (porosity from descriptor.json, clamped [0.1, 0.9]) for BOTH fluids; D_h from descriptor (fallback 3.2 mm); energy-balance gate = Warn.");
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- **Spearman ρ HeatRecovery (O6 cold vs. CFD Cht_HeatRecovery): {Fmt(rhoHr, "F3")}** (n = {nHr})"));
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- **Spearman ρ PressureDrop (O6 max vs. CFD max(hot, cold)): {Fmt(rhoDp, "F3")}** (n = {nDp})"));
            md.AppendLine($"- Cases: {records.Count} total, {ok.Count} with CFD metrics.");
            md.AppendLine();
            md.AppendLine("| Id | Family | O6 HR | CFD HR | CFD HR hot | O6 Δp [Pa] | CFD Δp [Pa] | Q [W] | EB err [%] | Orphans | Re_max | Lam.exceeded | Cells | t [s] | Grade | Error |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (SealNoseCfdRecord r in records)
            {
                md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {r.Id} | {r.Family} | {Fmt(r.O6RecoveryCold, "F4")} | {Fmt(r.CfdHeatRecovery, "F4")} | {Fmt(r.CfdHeatRecoveryHot, "F4")} | " +
                    $"{Fmt(r.O6PressureDropPa, "F1")} | {Fmt(r.CfdPressureDropPa, "F1")} | {Fmt(r.CfdTotalHeatTransferW, "F2")} | {Fmt(r.CfdEnergyBalanceErrorPct, "F2")} | " +
                    $"{r.CfdOrphanInterfaceFaces} | {Fmt(r.CfdMaxReEst, "F0")} | {r.CfdLaminarRegimeExceeded} | {r.CellCount} | {r.RuntimeSec:F0} | {r.ResultGrade} | {(r.Error ?? "").Replace("|", "/")} |"));
            }
            Directory.CreateDirectory(SealNoseExplorer.LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "phase2_calibration.md"), md.ToString());
        }
    }
}
