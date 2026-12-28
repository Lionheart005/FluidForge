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
        /// <summary>Keep the final (latest) reconstructed time step during cleanup (winner VTK / inspection).</summary>
        public bool KeepFinalTimeStep { get; set; } = false;

        // ---- stabilised K2 CHT numerics (Phase 2B defaults) ---------------------------------------------------------
        public bool UseCellLimitedGrad { get; set; } = true;
        public float LaplacianLimiter { get; set; } = 0.333f;
        public int NonOrthogonalCorrectors { get; set; } = 2;
        public bool UseFirstOrderConvection { get; set; } = false;
        public float RelaxationP { get; set; } = 0.2f;
        public float RelaxationU { get; set; } = 0.5f;
        public float RelaxationH { get; set; } = 0.7f;
        public int SnappyMaxNonOrtho { get; set; } = 60;
        public float SnappyMaxInternalSkewness { get; set; } = 3f;
        public int SnappyNSmoothPatch { get; set; } = 5;

        /// <summary>Full part: cold enters at xmax and leaves at xmin (side stubs); false = slice (cold zmax → zmin).</summary>
        public bool FullPart { get; set; } = false;
        /// <summary>
        /// Legacy 4-region setup (solid.stl + <c>ambient</c> background, k = 1e-4). Default false since OpenFOAM Pilot #1:
        /// a coincident solid.stl (identical inner-wall triangles to hot/cold) hung snappyHexMesh 11.4 h in
        /// detectNearSurfacesSnap with hot = solid = 0 cells. Default: only hot.stl + cold.stl are snapped, PA12 solid is the background.
        /// </summary>
        public bool AmbientRegion { get; set; } = false;
        /// <summary>Automatic 1× conservative retry on failure (divergence / SIGFPE) or EB &gt; <see cref="RetryEnergyBalancePct"/>.</summary>
        public bool AutoRetry { get; set; } = true;
        public float RetryEnergyBalancePct { get; set; } = 2.5f;
        /// <summary>Optional volume flow per fluid [m³/s] (null = <see cref="PortManifold.VolumeFlowM3S"/>, 15 m³/h); V3 calibration second flow point.</summary>
        public float? VolumeFlowM3S { get; set; }

        public const float AmbientConductivityWmK = 1e-4f;

        /// <summary>Phase 3.3: 40 mm slices, 1.2 mm base, levels [1, 1] → 0.60 mm at the walls (~1.84 M cells), 8 MPI, 600 iterations.</summary>
        public static SealNoseCfdSettings SlicePreset() => new()
        {
            BaseCellSizeMm = 1.2f, SurfaceLevelMin = 1, SurfaceLevelMax = 1, MpiCores = 8, MaxIterations = 600, FullPart = false
        };

        /// <summary>Phase 3.4: full part, 1.4 mm base, levels [1, 1] → 0.70 mm surface, 8 MPI, 1200 iterations, 4 regions.</summary>
        public static SealNoseCfdSettings FullPartPreset() => new()
        {
            BaseCellSizeMm = 1.4f, SurfaceLevelMin = 1, SurfaceLevelMax = 1, MpiCores = 8, MaxIterations = 1200, FullPart = true
        };

        public const string EnvBaseCellMm = "SEALNOSE_BASE_CELL_MM";
        public const string EnvSurfMin = "SEALNOSE_SURF_MIN";
        public const string EnvSurfMax = "SEALNOSE_SURF_MAX";
        public const string EnvMaxIter = "SEALNOSE_MAX_ITER";
        public const string EnvMpiCores = "SEALNOSE_MPI_CORES";

        /// <summary>Applies optional mesh-study overrides from environment variables (invalid / non-positive values are ignored).</summary>
        public SealNoseCfdSettings ApplyEnvOverrides(Func<string, string?>? getEnv = null)
        {
            getEnv ??= Environment.GetEnvironmentVariable;
            if (float.TryParse(getEnv(EnvBaseCellMm)?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float b) && b > 0f && float.IsFinite(b))
                BaseCellSizeMm = b;
            static int? Int(string? v) => int.TryParse(v?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? i : null;
            if (Int(getEnv(EnvSurfMin)) is int smin && smin >= 0) SurfaceLevelMin = smin;
            if (Int(getEnv(EnvSurfMax)) is int smax && smax >= 0) SurfaceLevelMax = smax;
            if (SurfaceLevelMax < SurfaceLevelMin) SurfaceLevelMax = SurfaceLevelMin;
            if (Int(getEnv(EnvMaxIter)) is int it && it > 0) MaxIterations = it;
            if (Int(getEnv(EnvMpiCores)) is int mpi && mpi > 0) MpiCores = mpi;
            return this;
        }

        /// <summary>Conservative retry numerics (first-order convection, 3 non-orth correctors, lower relaxation, 1200 iterations).</summary>
        public SealNoseCfdSettings ConservativeRetry()
        {
            var s = (SealNoseCfdSettings)MemberwiseClone();
            s.UseFirstOrderConvection = true;
            s.NonOrthogonalCorrectors = 3;
            s.RelaxationP = 0.15f;
            s.RelaxationU = 0.4f;
            s.RelaxationH = 0.6f;
            s.MaxIterations = 1200;
            s.AutoRetry = false;
            return s;
        }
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
        /// <summary>Number of solver attempts (2 = conservative retry was run).</summary>
        public int Attempts { get; set; } = 1;
        public string? RetryReason { get; set; }
        public float TrappedFluidFraction { get; set; } = float.NaN;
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
        public static float[] FullPartAmbientInsidePointM => new[] { 0.095f, 0.068f, 0.150f };
        public static float[] SliceAmbientInsidePointM => new[] { 0.052f, 0.052f, 0.0f };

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

        // ------------------------------------------------------------------ Phase 2B: 3.3 slice CFD / 3.4 full-part CFD

        public const string CandidateEnvVar = "SEALNOSE_CANDIDATE";

        public static string Phase3Dir(string repoRoot) => Path.Combine(ResultsRoot(repoRoot), "phase3");

        /// <summary>Candidate filter from <c>SEALNOSE_CANDIDATE</c> (null/empty = all).</summary>
        public static string? CandidateFromEnv()
        {
            string? c = Environment.GetEnvironmentVariable(CandidateEnvVar)?.Trim();
            return string.IsNullOrEmpty(c) ? null : c;
        }

        /// <summary>
        /// Phase 3.3: CHT on every <c>phase3/slices/&lt;id&gt;</c> (or only <paramref name="candidate"/>), O6 values from
        /// <c>phase3/candidates/&lt;id&gt;.json</c>. Results are merged by id into <c>phase3/slice_cfd_results.json</c>
        /// (single-candidate runs keep the other records) incl. Spearman ρ O6 vs. 3D CFD.
        /// </summary>
        public static List<SealNoseCfdRecord> RunSliceCfdBatch(string repoRoot, SealNoseCfdSettings? settings = null, string? candidate = null, Action<string>? log = null)
        {
            SealNoseCfdSettings s = settings ?? SealNoseCfdSettings.SlicePreset().ApplyEnvOverrides();
            s.FullPart = false;
            string root = Path.Combine(Phase3Dir(repoRoot), "slices");
            string results = Path.Combine(Phase3Dir(repoRoot), "slice_cfd_results.json");
            return RunBatch(repoRoot, root, Path.Combine(Phase3Dir(repoRoot), "cfd_slice"), results, s, candidate, "3.3", log, keepWinnerVtk: false);
        }

        /// <summary>
        /// Phase 3.4: 4-region full-part CHT (hot zmin→zmax, cold xmax→xmin, PA12 solid, ambient k = 1e-4) on every
        /// <c>phase3/full/&lt;id&gt;</c> (Top-3 finalists exported by <see cref="SealNoseExplorer.ExportFullPartStlsForCfd"/>)
        /// or only <paramref name="candidate"/>. Heavy files are removed right after each metric extraction; with
        /// <paramref name="keepWinnerVtk"/> only the best case keeps its final time step.
        /// </summary>
        public static List<SealNoseCfdRecord> RunFullPartCfd(string repoRoot, SealNoseCfdSettings? settings = null, string? candidate = null,
            bool keepWinnerVtk = false, Action<string>? log = null)
        {
            SealNoseCfdSettings s = settings ?? SealNoseCfdSettings.FullPartPreset().ApplyEnvOverrides();
            s.FullPart = true;
            string root = Path.Combine(Phase3Dir(repoRoot), "full");
            string results = Path.Combine(Phase3Dir(repoRoot), "full_cfd_results.json");
            return RunBatch(repoRoot, root, Path.Combine(Phase3Dir(repoRoot), "cfd_full"), results, s, candidate, "3.4", log, keepWinnerVtk);
        }

        private static List<SealNoseCfdRecord> RunBatch(string repoRoot, string inputRoot, string caseRoot, string resultsJson,
            SealNoseCfdSettings settings, string? candidate, string tag, Action<string>? log, bool keepWinnerVtk)
        {
            if (!Directory.Exists(inputRoot)) throw new DirectoryNotFoundException($"No CFD inputs at '{inputRoot}'.");
            string candDir = Path.Combine(Phase3Dir(repoRoot), "candidates");
            List<SealNoseCfdRecord> records = LoadRecords(resultsJson);
            settings.KeepFinalTimeStep = keepWinnerVtk;

            IEnumerable<string> dirs = Directory.GetDirectories(inputRoot).OrderBy(d => d, StringComparer.Ordinal);
            if (candidate != null) dirs = dirs.Where(d => string.Equals(Path.GetFileName(d), candidate, StringComparison.Ordinal));
            List<string> todo = dirs.ToList();
            if (candidate != null && todo.Count == 0) throw new DirectoryNotFoundException($"Candidate '{candidate}' not found under '{inputRoot}'.");

            foreach (string dir in todo)
            {
                string id = Path.GetFileName(dir);
                SealNoseVariantRecord? o6 = null;
                string o6Path = Path.Combine(candDir, id + ".json");
                if (File.Exists(o6Path))
                {
                    try { o6 = JsonSerializer.Deserialize<SealNoseVariantRecord>(File.ReadAllText(o6Path), Json); }
                    catch (Exception ex) { log?.Invoke($"[{tag}] {id}: O6 record unreadable ({ex.Message})."); }
                }
                SealNoseCfdRecord rec = RunChtCase(repoRoot, dir, Path.Combine(caseRoot, id), settings, o6);
                records.RemoveAll(r => r.Id == rec.Id);
                records.Add(rec);
                log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"[{tag}] {id}: HR={rec.CfdHeatRecovery:F4} (O6 {rec.O6RecoveryCold:F4}) dp={rec.CfdPressureDropPa:F1} Pa EB={rec.CfdEnergyBalanceErrorPct:F2}% cells={rec.CellCount} attempts={rec.Attempts} t={rec.RuntimeSec:F0}s {rec.Error ?? "OK"}"));
                WriteBatchResults(resultsJson, records, settings);
            }

            if (keepWinnerVtk)
            {
                // only the winner keeps its final time step
                SealNoseCfdRecord? best = records.Where(r => r.HasCfd).OrderByDescending(r => r.CfdHeatRecovery).FirstOrDefault();
                foreach (SealNoseCfdRecord r in records.Where(r => r != best))
                {
                    string cd = Path.Combine(caseRoot, r.Id);
                    try { if (Directory.Exists(cd)) CleanupHeavyFiles(repoRoot, cd, keepLatestTime: false); }
                    catch (Exception ex) { log?.Invoke($"[{tag}] {r.Id}: cleanup failed ({ex.Message})."); }
                }
            }
            WriteBatchResults(resultsJson, records, settings);
            return records;
        }

        private static List<SealNoseCfdRecord> LoadRecords(string json)
        {
            if (!File.Exists(json)) return new List<SealNoseCfdRecord>();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(json));
                return doc.RootElement.TryGetProperty("Records", out JsonElement recs)
                    ? JsonSerializer.Deserialize<List<SealNoseCfdRecord>>(recs.GetRawText(), Json) ?? new List<SealNoseCfdRecord>()
                    : new List<SealNoseCfdRecord>();
            }
            catch (JsonException) { return new List<SealNoseCfdRecord>(); }
        }

        private static void WriteBatchResults(string json, IReadOnlyList<SealNoseCfdRecord> records, SealNoseCfdSettings settings)
        {
            var ok = records.Where(r => r.HasCfd).ToList();
            var hr = ok.Select(r => ((double)r.O6RecoveryCold, (double)r.CfdHeatRecovery)).ToList();
            var dp = ok.Select(r => ((double)r.O6PressureDropPa, (double)r.CfdPressureDropPa)).ToList();
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["GeneratedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["Settings"] = settings,
                ["SpearmanHeatRecovery"] = Spearman(hr),
                ["SpearmanHeatRecoveryN"] = hr.Count(p => double.IsFinite(p.Item1) && double.IsFinite(p.Item2)),
                ["SpearmanPressureDrop"] = Spearman(dp),
                ["SpearmanPressureDropN"] = dp.Count(p => double.IsFinite(p.Item1) && double.IsFinite(p.Item2)),
                ["Records"] = records
            };
            Directory.CreateDirectory(Path.GetDirectoryName(json)!);
            File.WriteAllText(json, JsonSerializer.Serialize(payload, Json));
        }

        // ------------------------------------------------------------------ single CHT case (Phase 2 slice / Phase 4 full)

        /// <summary>
        /// Runs one hot/cold/solid CHT case. <paramref name="sliceDir"/> must contain <c>hot.stl</c>, <c>cold.stl</c>,
        /// <c>solid.stl</c> (mm) and optionally <c>descriptor.json</c>; <paramref name="caseDir"/> is (re)created.
        /// </summary>
        public static SealNoseCfdRecord RunChtCase(
            string repoRoot, string sliceDir, string caseDir, SealNoseCfdSettings settings, SealNoseVariantRecord? o6 = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            SealNoseCfdRecord first = RunChtCaseOnce(repoRoot, sliceDir, caseDir, settings, o6);
            string? reason = NeedsRetry(first, settings);
            if (reason == null) return first;

            // Mesh reuse: meshing succeeded (cells, 0 orphans) → only the solver is repeated on the existing polyMesh.
            bool meshOk = first.CellCount > 0 && first.CfdOrphanInterfaceFaces == 0
                          && File.Exists(Path.Combine(caseDir, "constant", "hot", "polyMesh", "boundary"));
            SealNoseCfdRecord retry = RunChtCaseOnce(repoRoot, sliceDir, caseDir, settings.ConservativeRetry(), o6, reuseMesh: meshOk);
            if (meshOk) retry.CellCount = first.CellCount;
            retry.Attempts = 2;
            retry.RetryReason = reason;
            retry.RuntimeSec += first.RuntimeSec;
            // keep the retry unless it is worse (no metrics while the first run had some)
            if (!retry.HasCfd && first.HasCfd)
            {
                first.Attempts = 2;
                first.RetryReason = reason + " | retry failed: " + retry.Error;
                return first;
            }
            return retry;
        }

        /// <summary>Retry trigger: solver/mesh failure (divergence, SIGFPE, …) or |EB| above the threshold. Null = no retry.</summary>
        public static string? NeedsRetry(SealNoseCfdRecord r, SealNoseCfdSettings s)
        {
            if (!s.AutoRetry) return null;
            if (r.Error != null && r.Error.Contains("meshing failed", StringComparison.OrdinalIgnoreCase)) return null; // numerics cannot fix the mesh
            if (r.Error != null || !r.HasCfd) return "run 1 failed: " + (r.Error ?? "no metrics");
            if (!float.IsFinite(r.CfdEnergyBalanceErrorPct) || MathF.Abs(r.CfdEnergyBalanceErrorPct) > s.RetryEnergyBalancePct)
                return string.Create(CultureInfo.InvariantCulture, $"EB {r.CfdEnergyBalanceErrorPct:F2}% > {s.RetryEnergyBalancePct:F1}%");
            return null;
        }

        private static SealNoseCfdRecord RunChtCaseOnce(
            string repoRoot, string sliceDir, string caseDir, SealNoseCfdSettings settings, SealNoseVariantRecord? o6, bool reuseMesh = false)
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
                Attempts = 1,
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

                (float dhMm, float porosityRaw, float trapped) = ReadDescriptor(Path.Combine(sliceDir, "descriptor.json"), rec);
                rec.TrappedFluidFraction = trapped;
                float dhM = dhMm > 0f && float.IsFinite(dhMm) ? dhMm * 0.001f : FallbackHydraulicDiameterM;
                float porosity = float.IsFinite(porosityRaw) ? Math.Clamp(porosityRaw, 0.1f, 0.9f) : 0.5f;
                float rCore = PortManifold.CoreRadiusMm * 0.001f; // 0.055 m
                float aRefM2 = 0.5f * MathF.PI * rCore * rCore * porosity;

                rec.DeviationNote = BuildDeviationNote(settings, dhMm, porosityRaw, porosity);

                OpenFoamOptions options = BuildOptions(settings, hot, cold, solid, dhM, aRefM2);
                SimulationConfig config = SimulationConfig.CreateDefault();
                config.MpiCores = Math.Max(1, settings.MpiCores);
                var runner = new OpenFoamProcessRunner();
                OpenFoamOptions effective;

                if (reuseMesh)
                {
                    // Solver-only retry: drop processor* and time dirs != 0, keep constant/<region>/polyMesh, rewrite 0/ and
                    // system/ with the conservative numerics, then solve again (skips 20–40 min of full-part meshing).
                    CleanupHeavyFiles(repoRoot, caseDir, keepLatestTime: false);
                    effective = options;
                    OpenFoamChtCaseWriter.WriteCase(caseDir, effective, maxSolverIterations: Math.Max(1, settings.MaxIterations));
                    rec.DeviationNote += " | retry on reused mesh (solver only)";
                    rec.CfdOrphanInterfaceFaces = 0; // verified by run 1
                }
                else
                {
                    if (Directory.Exists(caseDir)) Directory.Delete(caseDir, recursive: true);
                    Directory.CreateDirectory(caseDir);
                    var request = new MeshRequest(hot, 1, 1, config, 1f, caseDir, MaxSolverIterations: Math.Max(1, settings.MaxIterations));

                    // 1. Case generation (CHT branch: region STLs mm -> m, blockMesh zmin/zmax, snappy, decomposePar, 0/ constant/ system/).
                    OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);
                    effective = info.EffectiveOptions ?? options;

                    // 2. Conformal CHT meshing (blockMesh -> snappyHexMesh -> topoSet -> splitMeshRegions -> checkMesh -allRegions -> interface gate).
                    ChtMeshResult mesh = OpenFoamChtMesher.Run(caseDir, effective, runner, config.MpiCores);
                    rec.CellCount = mesh.TotalCells;
                    rec.CfdOrphanInterfaceFaces = mesh.InterfaceAudit?.OrphanFaces ?? -1;
                    if (!mesh.Success)
                        throw new InvalidOperationException($"CHT meshing failed: {mesh.FailureReason}");
                    // (K2: OpenFoamChtMesher.Run refreshes 0/<region>/* from the split polyMesh boundaries itself — no second WriteCase.)
                }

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
                    try { CleanupHeavyFiles(repoRoot, caseDir, settings.KeepFinalTimeStep); }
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

            ChtRegionSpec Fluid(string name, string stl, float tIn, string inlet, string outlet, float[] dir) => new()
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
                VolumetricFlowRate = settings.VolumeFlowM3S is float q && q > 0f ? q : PortManifold.VolumeFlowM3S, // no InletVelocityMs
                InletDirection = dir,
                HydraulicDiameterM = hydraulicDiameterM,
                ReynoldsReferenceAreaM2 = reynoldsRefAreaM2
            };

            var regions = new List<ChtRegionSpec>
            {
                // hot always axial: zmin → zmax
                Fluid("hot", hotStl, PortManifold.HotInletTempK, "zmin", "zmax", new[] { 0f, 0f, 1f }),
                settings.FullPart
                    ? Fluid("cold", coldStl, PortManifold.ColdInletTempK, "xmax", "xmin", new[] { -1f, 0f, 0f }) // side stubs
                    : Fluid("cold", coldStl, PortManifold.ColdInletTempK, "zmax", "zmin", new[] { 0f, 0f, -1f }), // slice counterflow
                settings.AmbientRegion
                    ? new()
                    {
                        // legacy 4-region: explicit (coincident) solid.stl — breaks snappyHexMesh (Pilot #1)
                        Name = "solid",
                        Kind = "Solid",
                        MaterialPreset = SolidMaterial,
                        SurfaceFile = solidStl,
                        RefinementLevelMin = lMin,
                        RefinementLevelMax = lMax
                    }
                    : new()
                    {
                        // default: PA12 solid = background region (no SurfaceFile); only the disjoint hot/cold STLs are snapped.
                        // Seed lies in the connected background mesh outside hot/cold (box corner).
                        Name = "solid",
                        Kind = "Solid",
                        MaterialPreset = SolidMaterial,
                        SurfaceFile = "",
                        InsidePoint = settings.FullPart ? FullPartAmbientInsidePointM : SliceAmbientInsidePointM,
                        RefinementLevelMin = 0,
                        RefinementLevelMax = 0
                    }
            };
            if (settings.AmbientRegion)
                regions.Add(new ChtRegionSpec
                {
                    // background region (no SurfaceFile): near-adiabatic "air" around the part, blocks the corner bridge
                    Name = "ambient",
                    Kind = "Solid",
                    // explicit seed [m], guaranteed outside solid/hot/cold: full part → box corner beside the top bell
                    // (r = 0.118 m ≫ r_bell ≤ 0.055, z = 0.150 above the plenum z ≤ 0.094); slice → r = 0.0735 m > 0.055 m
                    InsidePoint = settings.FullPart ? FullPartAmbientInsidePointM : SliceAmbientInsidePointM,
                    MaterialPreset = "Custom",
                    SurfaceFile = "",
                    CustomThermalConductivityWmK = SealNoseCfdSettings.AmbientConductivityWmK,
                    CustomDensityKgM3 = 1.2f,
                    CustomSpecificHeatJkgK = 1005f,
                    RefinementLevelMin = 0,
                    RefinementLevelMax = 0
                });

            return new OpenFoamOptions
            {
                TurbulenceModel = "laminar",
                BaseCellSizeMm = settings.BaseCellSizeMm,
                AddLayers = settings.AddLayers,
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "SnappyHexMesh",
                    PruneDisconnectedFluidPockets = true,
                    UseGamgPressureSolver = true,
                    InitialTemperatureK = 0.5f * (PortManifold.HotInletTempK + PortManifold.ColdInletTempK),
                    MaxInterfaceOrphanFaces = 0,
                    MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                    CoupledEnergyBalanceGate = "Warn",
                    OuterIterations = iters,
                    WriteInterval = Math.Max(1, iters / 4),
                    // stabilised K2 numerics
                    UseCellLimitedGrad = settings.UseCellLimitedGrad,
                    LaplacianLimiter = settings.LaplacianLimiter,
                    NonOrthogonalCorrectors = settings.NonOrthogonalCorrectors,
                    UseFirstOrderConvection = settings.UseFirstOrderConvection,
                    RelaxationP = settings.RelaxationP,
                    RelaxationU = settings.RelaxationU,
                    RelaxationH = settings.RelaxationH,
                    SnappyMaxNonOrtho = settings.SnappyMaxNonOrtho,
                    SnappyMaxInternalSkewness = settings.SnappyMaxInternalSkewness,
                    SnappyNSmoothPatch = settings.SnappyNSmoothPatch,
                    Regions = regions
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

        private static (float DhMm, float Porosity, float Trapped) ReadDescriptor(string path, SealNoseCfdRecord rec)
        {
            if (!File.Exists(path)) return (0f, float.NaN, float.NaN);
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

            return (F("HydraulicDiameterMm"), F("Porosity"), F("TrappedFluidFraction"));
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
            parts.Add(s.AmbientRegion
                ? "4-region legacy (solid.stl + ambient k=1e-4): coincident solid.stl is known to break snappyHexMesh (Pilot #1)"
                : "3 regions (hot.stl + cold.stl snapped, PA12 solid = background): box corners are PA12 (k=0.23 W/mK) instead of ambient " +
                  "(est. <1% parasitic conduction at ~95 W total); coincident solid.stl breaks snappyHexMesh");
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
        public static int CleanupHeavyFiles(string repoRoot, string caseDir, bool keepLatestTime = false)
        {
            string root = ResultsRoot(repoRoot);
            if (!IsUnder(caseDir, root))
                throw new InvalidOperationException($"Refusing cleanup: '{caseDir}' is not under '{root}'.");
            if (!Directory.Exists(caseDir)) return 0;

            static double TimeOf(string name) => name != "0"
                && double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) && double.IsFinite(t) ? t : double.NaN;
            string? latest = keepLatestTime
                ? Directory.GetDirectories(caseDir).Select(Path.GetFileName).Where(n => n != null && double.IsFinite(TimeOf(n)))
                    .OrderByDescending(n => TimeOf(n!)).FirstOrDefault()
                : null;

            int deleted = 0;
            foreach (string dir in Directory.GetDirectories(caseDir))
            {
                string name = Path.GetFileName(dir);
                bool processor = name.StartsWith("processor", StringComparison.Ordinal);
                bool timeDir = double.IsFinite(TimeOf(name)) && name != latest;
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
