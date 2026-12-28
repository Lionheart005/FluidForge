using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>One V3 calibration slice case (Ø110 × 40 mm, axial counterflow; the geometry may be tilted against the flow).</summary>
    public sealed record SealNoseV3CalibrationCase(string Id, string Family, Dictionary<string, double> Parameters, int Seed, float FlowM3h, string Note);

    /// <summary>Persisted result of one V3 calibration slice (OpenFOAM CHT).</summary>
    public sealed class SealNoseV3CalibrationSlice
    {
        public string Id { get; set; } = "";
        public string Family { get; set; } = "";
        public int Seed { get; set; }
        public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
        public float FlowM3h { get; set; }
        public double MassFlowKgS { get; set; }
        public string Note { get; set; } = "";
        public float CfdPressureDropPa { get; set; } = float.NaN;
        public float CfdHeatRecovery { get; set; } = float.NaN;
        public float CfdHeatRecoveryHot { get; set; } = float.NaN;
        public float CfdEnergyBalanceErrorPct { get; set; } = float.NaN;
        public int CellCount { get; set; }
        public double RuntimeSec { get; set; }
        public int Attempts { get; set; }
        public string? Error { get; set; }
        public string FinishedUtc { get; set; } = "";
        public Dictionary<string, float> Metrics { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonIgnore] public bool HasCfd => Error == null && float.IsFinite(CfdPressureDropPa) && CfdPressureDropPa > 0f && float.IsFinite(CfdHeatRecovery);
    }

    /// <summary>
    /// Phase 2B V3 calibration: 11 targeted OpenFOAM CHT slices (all five V3 families, a second flow rate for the
    /// Forchheimer term, a 35° tilted TPMS for the direction anisotropy) with the proven K2b + GAMG slice setup of
    /// <see cref="SealNoseCfdRunner"/> (1.2 mm base, levels [1, 1], 600 iterations, 8 MPI, heavy files cleaned). Every
    /// finished slice is written immediately to <c>results/SealNoseHeatExchanger/phase2/v3_calibration_slices.json</c>;
    /// finished ids are skipped (resumable). <see cref="FitCalibrationAndReport"/> fits <see cref="MacroCalibration"/> on
    /// the 8 V2 slices + all V3 slices and checks the trust gate (Spearman Δp ≥ 0.7 and HR ≥ 0.7).
    /// </summary>
    public static class SealNoseV3CalibrationRunner
    {
        public const double TrustGateSpearman = 0.7;
        public const float SliceLengthMm = 40f;
        public const float SliceRadiusMm = 55f;

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static string Phase2Dir(string repoRoot) => Path.Combine(SealNoseCfdRunner.ResultsRoot(repoRoot), "phase2");
        public static string SlicesJson(string repoRoot) => Path.Combine(Phase2Dir(repoRoot), "v3_calibration_slices.json");
        public static string ReportJson(string repoRoot) => Path.Combine(Phase2Dir(repoRoot), "calibration_report.json");
        public static string V2SliceResultsJson(string repoRoot) => Path.Combine(repoRoot, ".old", "results", "SealNoseHeatExchanger_v2", "phase3", "slice_cfd_results.json");
        public static string V2CandidatesDir(string repoRoot) => Path.Combine(repoRoot, ".old", "results", "SealNoseHeatExchanger_v2", "phase3", "candidates");

        /// <summary>Proven K2b + GAMG slice setup (Phase 3.3 V2).</summary>
        public static SealNoseCfdSettings Settings()
        {
            SealNoseCfdSettings s = SealNoseCfdSettings.SlicePreset();
            s.BaseCellSizeMm = 1.2f; s.SurfaceLevelMin = 1; s.SurfaceLevelMax = 1;
            s.MaxIterations = 600; s.MpiCores = 8; s.CleanupHeavyFiles = true;
            return s;
        }

        // ============================================================================================================= cases

        public static IReadOnlyList<SealNoseV3CalibrationCase> Cases { get; } = BuildCases();

        private static IReadOnlyList<SealNoseV3CalibrationCase> BuildCases()
        {
            static Dictionary<string, double> P(params (string K, double V)[] kv) => kv.ToDictionary(x => x.K, x => x.V, StringComparer.Ordinal);
            Dictionary<string, double> chevFine = P(("PitchMm", 4.2), ("WaveAmplitudeMm", 1.2), ("WaveLengthMm", 20), ("WaveAngleDeg", 25), ("WallMm", 1.2));
            return new[]
            {
                new SealNoseV3CalibrationCase("v3_plates_y_fine", SealNoseV3Families.PlatesY, P(("PitchMm", 3.8), ("WallMm", 1.2)), 0, 15f, "plates_y fine pitch, axial"),
                new SealNoseV3CalibrationCase("v3_plates_y_coarse", SealNoseV3Families.PlatesY, P(("PitchMm", 6.4), ("WallMm", 1.2)), 0, 15f, "plates_y coarse pitch, axial"),
                new SealNoseV3CalibrationCase("v3_chevron_fine", SealNoseV3Families.ChevronLamella, chevFine, 0, 15f, "chevron fine"),
                new SealNoseV3CalibrationCase("v3_chevron_coarse", SealNoseV3Families.ChevronLamella,
                    P(("PitchMm", 6.0), ("WaveAmplitudeMm", 2.2), ("WaveLengthMm", 24), ("WaveAngleDeg", 40), ("WallMm", 1.25)), 0, 15f, "chevron coarse"),
                new SealNoseV3CalibrationCase("v3_chevron_fine_q25", SealNoseV3Families.ChevronLamella, new Dictionary<string, double>(chevFine, StringComparer.Ordinal), 0, 25f,
                    "second flow rate 25 m³/h (Forchheimer C)"),
                new SealNoseV3CalibrationCase("v3_tpms_large", SealNoseV3Families.MacroTpmsHybrid, P(("CellSizeMm", 13.5), ("StretchZ", 2.8), ("WallMm", 1.25)), 0, 15f, "large TPMS cells"),
                new SealNoseV3CalibrationCase("v3_tpms_oblique35", SealNoseV3Families.MacroTpmsHybrid,
                    P(("TiltXZDeg", 35), ("CellSizeMm", 11.0), ("StretchZ", 2.6), ("WallMm", 1.25)), 0, 15f, "35° tilted cells vs. axial flow (direction anisotropy)"),
                new SealNoseV3CalibrationCase("v3_hybrid_m0", SealNoseV3Families.HybridMorph, P(("MorphMode", 0), ("BlendSplit", 0.5), ("ScaleFactor", 1.0), ("WallMm", 1.25)), 0, 15f, "morph mode 0"),
                new SealNoseV3CalibrationCase("v3_hybrid_m2", SealNoseV3Families.HybridMorph, P(("MorphMode", 2), ("BlendSplit", 0.5), ("ScaleFactor", 1.15), ("WallMm", 1.25)), 0, 15f, "morph mode 2"),
                new SealNoseV3CalibrationCase("v3_lattice_s1", SealNoseV3Families.FreeLattice, LatticeParameters(1, 14.0, 1.25), 1, 15f, "free lattice seed 1"),
                new SealNoseV3CalibrationCase("v3_lattice_s2", SealNoseV3Families.FreeLattice, LatticeParameters(2, 18.0, 1.25), 2, 15f, "free lattice seed 2")
            };
        }

        /// <summary>Deterministic free-lattice mode coefficients L00..L11 ∈ [−0.6, 0.6] from the seed (+ cell scale, wall).</summary>
        public static Dictionary<string, double> LatticeParameters(int seed, double cellScaleMm, double wallMm)
        {
            var rng = new Random(9173 * seed + 17);
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int m = 0; m < SealNoseV3Families.FreeLatticeModes; m++) d[$"L{m:00}"] = Math.Round(1.2 * rng.NextDouble() - 0.6, 4);
            d["CellScaleMm"] = cellScaleMm;
            d["WallMm"] = wallMm;
            return d;
        }

        // ============================================================================================================= CFD

        /// <summary>
        /// Runs all (or the <paramref name="candidate"/>) V3 calibration slices; saves after every slice; skips ids that
        /// already have a valid CFD result unless they are explicitly requested via <paramref name="candidate"/>.
        /// </summary>
        public static List<SealNoseV3CalibrationSlice> RunCalibrationSlices(string repoRoot, string? candidate = null, Action<string>? log = null, float voxelSizeMm = SealNoseExplorer.CfdExportVoxelMm)
        {
            log ??= Console.WriteLine;
            string json = SlicesJson(repoRoot);
            List<SealNoseV3CalibrationSlice> done = LoadSlices(json);
            IEnumerable<SealNoseV3CalibrationCase> todo = Cases;
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                todo = todo.Where(c => string.Equals(c.Id, candidate.Trim(), StringComparison.Ordinal)).ToArray();
                if (!todo.Any()) throw new ArgumentException($"Unknown V3 calibration id '{candidate}'. Known: {string.Join(", ", Cases.Select(c => c.Id))}.");
            }
            foreach (SealNoseV3CalibrationCase c in todo)
            {
                bool forced = !string.IsNullOrWhiteSpace(candidate);
                if (!forced && done.Any(s => s.Id == c.Id && s.HasCfd)) { log($"[v3-cal] {c.Id}: done, skipped."); continue; }
                log($"[v3-cal] {c.Id}: {c.Family} {SealNoseV3Families.Format(c.Parameters)} @ {c.FlowM3h} m³/h ...");
                SealNoseV3CalibrationSlice r = RunOne(repoRoot, c, voxelSizeMm);
                done.RemoveAll(s => s.Id == c.Id);
                done.Add(r);
                SaveSlices(json, done);
                log(r.HasCfd
                    ? Inv($"[v3-cal] {c.Id}: Δp {r.CfdPressureDropPa:F3} Pa, HR {r.CfdHeatRecovery:P1}, EB {r.CfdEnergyBalanceErrorPct:F2} %, {r.CellCount:N0} cells, {r.RuntimeSec:F0} s")
                    : $"[v3-cal] {c.Id}: FAILED {r.Error}");
            }
            return done;
        }

        private static SealNoseV3CalibrationSlice RunOne(string repoRoot, SealNoseV3CalibrationCase c, float voxelSizeMm)
        {
            var r = new SealNoseV3CalibrationSlice
            {
                Id = c.Id, Family = c.Family, Seed = c.Seed, Parameters = new Dictionary<string, double>(c.Parameters, StringComparer.Ordinal),
                FlowM3h = c.FlowM3h, MassFlowKgS = c.FlowM3h / 3600.0 * MacroAir.RhoHot, Note = c.Note
            };
            try
            {
                string sliceDir = Path.Combine(Phase2Dir(repoRoot), "v3_slices", c.Id);
                string caseDir = Path.Combine(Phase2Dir(repoRoot), "v3_cases", c.Id);
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(c.Family, c.Parameters, c.Seed);
                float wall = (float)SealNoseV3Families.ResolveFamilyParameters(c.Family, c.Parameters)[SealNoseV3Families.WallParameter];
                float? gap = c.Parameters.TryGetValue("PitchMm", out double pitch) ? SealNoseV3Families.ClampPitch((float)pitch, wall) - wall : null;
                SealNoseExplorer.ExportFieldSliceStlsForCfd(core, wall, c.Id, c.Family, c.Seed, r.Parameters, sliceDir, voxelSizeMm, gap);

                SealNoseCfdSettings s = Settings();
                s.VolumeFlowM3S = c.FlowM3h / 3600f;
                SealNoseCfdRecord rec = SealNoseCfdRunner.RunChtCase(repoRoot, sliceDir, caseDir, s,
                    new SealNoseVariantRecord { Id = c.Id, Family = c.Family, Seed = c.Seed, Parameters = r.Parameters });
                if (s.CleanupHeavyFiles) SealNoseCfdRunner.CleanupHeavyFiles(repoRoot, caseDir, s.KeepFinalTimeStep);
                r.CfdPressureDropPa = rec.CfdPressureDropPa;
                r.CfdHeatRecovery = rec.CfdHeatRecovery;
                r.CfdHeatRecoveryHot = rec.CfdHeatRecoveryHot;
                r.CfdEnergyBalanceErrorPct = rec.CfdEnergyBalanceErrorPct;
                r.CellCount = rec.CellCount;
                r.RuntimeSec = rec.RuntimeSec;
                r.Attempts = rec.Attempts;
                r.Error = rec.Error;
                r.Metrics = rec.Metrics;
            }
            catch (Exception ex)
            {
                r.Error = ex.GetType().Name + ": " + ex.Message;
            }
            r.FinishedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            return r;
        }

        public static List<SealNoseV3CalibrationSlice> LoadSlices(string json)
        {
            if (!File.Exists(json)) return new List<SealNoseV3CalibrationSlice>();
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(json), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            JsonElement arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("Slices");
            return JsonSerializer.Deserialize<List<SealNoseV3CalibrationSlice>>(arr.GetRawText(), Json) ?? new List<SealNoseV3CalibrationSlice>();
        }

        private static void SaveSlices(string json, List<SealNoseV3CalibrationSlice> slices)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(json)!);
            var payload = new
            {
                GeneratedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Settings = Settings(),
                Slices = slices.OrderBy(s => Cases.Select(c => c.Id).ToList().IndexOf(s.Id)).ToList()
            };
            string tmp = json + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, Json));
            File.Move(tmp, json, overwrite: true);
        }

        // ============================================================================================================= fit

        /// <summary>The 8 converged V2 slices (parameters from the V2 candidate files) + all valid V3 slices.</summary>
        public static List<CalibrationReference> BuildReferences(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            var refs = new List<CalibrationReference>();
            string v2 = V2SliceResultsJson(repoRoot);
            if (File.Exists(v2))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(v2));
                foreach (JsonElement r in doc.RootElement.GetProperty("Records").EnumerateArray())
                {
                    if (r.TryGetProperty("Error", out JsonElement e) && e.ValueKind == JsonValueKind.String) continue;
                    if (r.GetProperty("CfdHeatRecovery").ValueKind != JsonValueKind.Number || r.GetProperty("CfdPressureDropPa").ValueKind != JsonValueKind.Number) continue;
                    string id = r.GetProperty("Id").GetString() ?? "";
                    string cand = Path.Combine(V2CandidatesDir(repoRoot), id + ".json");
                    if (!File.Exists(cand)) { log($"[v3-cal] V2 slice {id}: candidate file missing, skipped."); continue; }
                    SealNoseVariantRecord v = SealNoseExplorer.LoadVariantRecord(cand);
                    var pars = new Dictionary<string, double>(v.Parameters, StringComparer.Ordinal) { ["Seed"] = v.Seed, ["FlowM3h"] = 15.0, ["IsV2"] = 1.0 };
                    refs.Add(new CalibrationReference
                    {
                        Id = id, Family = v.Family, CfdDeltaPPa = r.GetProperty("CfdPressureDropPa").GetDouble(),
                        CfdHeatRecovery = r.GetProperty("CfdHeatRecovery").GetDouble(),
                        MassFlowKgS = 15.0 / 3600.0 * MacroAir.RhoHot, Note = "V2 slice", Parameters = pars
                    });
                }
            }
            else log($"[v3-cal] V2 slice results not found: {v2}");

            foreach (SealNoseV3CalibrationSlice s in LoadSlices(SlicesJson(repoRoot)).Where(s => s.HasCfd))
            {
                var pars = new Dictionary<string, double>(s.Parameters, StringComparer.Ordinal) { ["Seed"] = s.Seed, ["FlowM3h"] = s.FlowM3h, ["IsV2"] = 0.0 };
                refs.Add(new CalibrationReference
                {
                    Id = s.Id, Family = s.Family, CfdDeltaPPa = s.CfdPressureDropPa, CfdHeatRecovery = s.CfdHeatRecovery,
                    MassFlowKgS = s.MassFlowKgS, Note = "V3 slice: " + s.Note, Parameters = pars
                });
            }
            return refs;
        }

        private static readonly ConcurrentDictionary<string, ClosureCell> ClosureCache = new(StringComparer.Ordinal);

        /// <summary>
        /// CFD-equivalent, distance-normalised field of a reference slice: the core field (V2 families via the legacy
        /// generators, V3 via the V3 families) is turned into exactly the hot / cold SDFs the slice STLs were exported from
        /// (<see cref="PortManifold.BuildSliceSpec"/> → <see cref="PortManifold.BuildFluidSdfs"/>), each re-normalised
        /// locally (f/|∇f|), and recombined to <c>D = (cold − hot)/2</c> (so <c>hot = w/2 − D</c>, <c>cold = w/2 + D</c>).
        /// Using the raw field instead (<c>DivideByGradient</c> of a sine-type V2 field) misplaces the walls and
        /// underestimates the wetted area by ~30 % (Phase 2B anchor finding).
        /// </summary>
        public static (Func<Vector3, (float Hot, float Cold)> Fluids, float WallMm) ReferenceField(CalibrationReference r)
        {
            Dictionary<string, double> p = r.Parameters ?? new Dictionary<string, double>(StringComparer.Ordinal);
            int seed = p.TryGetValue("Seed", out double sd) ? (int)Math.Round(sd) : 0;
            bool v2 = p.TryGetValue("IsV2", out double isV2) ? isV2 > 0.5 : !SealNoseV3Families.IsFamily(r.Family);
            var clean = p.Where(kv => kv.Key is not ("Seed" or "FlowM3h" or "IsV2")).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            ITwoFluidField raw;
            float wall;
            if (v2)
            {
                raw = SealNoseFamilyGenerators.CreateField(r.Family, clean, seed);
                wall = SealNoseFamilyGenerators.WallMm(r.Family, clean);
            }
            else
            {
                raw = SealNoseV3Families.CreateCoreField(r.Family, clean, seed);
                wall = (float)SealNoseV3Families.ResolveFamilyParameters(r.Family, clean)[SealNoseV3Families.WallParameter];
            }
            TwoFluidFieldSpec spec = PortManifold.BuildSliceSpec(raw, wall, SealNoseExplorer.V2SliceHalfLenMm);
            (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> _) = PortManifold.BuildFluidSdfs(spec);
            return (q => (hot(q), cold(q)), wall);
        }

        /// <summary>Mean closure of the slice (inscribed ±36 mm square × 40 mm, 4.5 mm macro cells × 3³ sub-samples; cached per reference id).</summary>
        public static ClosureCell SliceClosure(CalibrationReference r)
            => ClosureCache.GetOrAdd(r.Id + "|" + SealNoseV3Families.Format(r.Parameters ?? new()), _ =>
            {
                (Func<Vector3, (float Hot, float Cold)> fl, float wall) = ReferenceField(r);
                (float, float) Fluids(Vector3 q) => fl(q);
                const float half = 36f, cell = 4.5f;
                int nxy = (int)MathF.Round(2f * half / cell), nz = (int)MathF.Round(SliceLengthMm / cell);
                var size = new Vector3(2f * half / nxy, 2f * half / nxy, SliceLengthMm / nz);
                var parts = new ClosureSums[nxy * nxy * nz];
                System.Threading.Tasks.Parallel.For(0, parts.Length, id =>
                {
                    int i = id % nxy, j = id / nxy % nxy, k = id / (nxy * nxy);
                    parts[id] = MacroClosure.SampleCell(Fluids, new Vector3(-half + i * size.X, -half + j * size.Y, -0.5f * SliceLengthMm + k * size.Z), size, wall, 3, MacroClosure.CellLatticeShift(i, j, k));
                });
                var all = new ClosureSums();
                foreach (ClosureSums s in parts) all.Add(s);
                return MacroClosure.Finalize(all, wall);
            });

        /// <summary>
        /// Fast slice predictor consistent with the homogeneous macro closure: axial Darcy–Forchheimer
        /// <c>Δp = L·(μ/K_z·u + ρ·C_z·u²)</c> (superficial u = Q/A over the Ø110 disc) for both fluids (max reported) and the
        /// counterflow ε–NTU of the equal mass flows (<c>NTU = U·a·V/(ṁ·c_p)</c>).
        /// </summary>
        public static (double DeltaPPa, double HeatRecovery) PredictSlice(CalibrationReference r, FamilyClosureParams f)
        {
            ClosureCell c = SliceClosure(r);
            double area = Math.PI * Math.Pow(SliceRadiusMm * 1e-3, 2), len = SliceLengthMm * 1e-3;
            double m = r.MassFlowKgS > 0 ? r.MassFlowKgS : 15.0 / 3600.0 * MacroAir.RhoHot;
            double Dp(bool hot)
            {
                double rho = hot ? MacroAir.RhoHot : MacroAir.RhoCold;
                double kz = MacroClosure.Permeability(c, hot, f).Z, cz = MacroClosure.Forchheimer(c, hot, f).Z;
                if (!(kz > 0)) return double.NaN;
                double u = m / (rho * area);
                return len * (MacroAir.Mu / kz * u + rho * cz * u * u);
            }
            double ua = MacroClosure.OverallU(c, f) * c.ExchangeAreaPerM * area * len;
            double ntu = ua / (m * MacroAir.Cp);
            return (Math.Max(Dp(true), Dp(false)), TwoFluidMacroSolver.CounterflowEffectiveness(ntu, 1.0));
        }

        /// <summary>
        /// Fits <see cref="MacroCalibration"/> on the V2 + V3 slices, writes <c>macro_calibration.json</c> (V3 families only;
        /// V2-only families such as branching_gills are reported but not stored) and <c>phase2/calibration_report.json</c>
        /// (overall / LOO / family-internal Spearman, rows, trust gate).
        /// </summary>
        public static MacroCalibrationReport FitCalibrationAndReport(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            List<CalibrationReference> refs = BuildReferences(repoRoot, log);
            int nV2 = refs.Count(r => r.Note == "V2 slice"), nV3 = refs.Count - nV2;
            log($"[v3-cal] fitting on {refs.Count} slices ({nV2} V2 + {nV3} V3) ...");
            string calPath = MacroCalibration.ProjectPath(repoRoot);
            MacroCalibration start = MacroCalibration.Load(calPath);
            MacroCalibrationReport rep = MacroCalibrator.Calibrate(refs, PredictSlice, start);

            var cal = new MacroCalibration
            {
                Version = start.Version + 1,
                Source = Inv($"MacroCalibrator fit on {nV2} V2 + {nV3} V3 OpenFOAM CHT slices (Ø110 × 40 mm, K2b + GAMG, 1.2 mm / [1,1] / 600 it), {DateTime.UtcNow:yyyy-MM-dd}."),
                Notes = Inv($"Spearman Δp {rep.SpearmanDeltaP:F3} / HR {rep.SpearmanHeatRecovery:F3}; LOO Δp {rep.LooSpearmanDeltaP:F3} / HR {rep.LooSpearmanHeatRecovery:F3}; trust gate (≥ {TrustGateSpearman}) {(PassesTrustGate(rep) ? "PASSED" : "FAILED")}."),
                Default = start.Default,
                Families = new Dictionary<string, FamilyClosureParams>(start.Families, StringComparer.Ordinal),
                References = refs
            };
            foreach (KeyValuePair<string, FamilyClosureParams> kv in rep.Fitted.Where(kv => SealNoseV3Families.IsFamily(kv.Key)))
                cal.Families[kv.Key] = kv.Value;
            cal.Save(calPath);
            SealNoseMacroSolver.ClearCaches();

            var report = new
            {
                GeneratedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                V2Slices = nV2,
                V3Slices = nV3,
                rep.SpearmanDeltaP,
                rep.SpearmanHeatRecovery,
                rep.LooSpearmanDeltaP,
                rep.LooSpearmanHeatRecovery,
                rep.FamilyInternalSpearman,
                TrustGate = new
                {
                    Threshold = TrustGateSpearman,
                    Passed = PassesTrustGate(rep),
                    LooPassed = rep.LooSpearmanDeltaP >= TrustGateSpearman && rep.LooSpearmanHeatRecovery >= TrustGateSpearman
                },
                FamilyMap = MacroCalibrator.FamilyMap,
                rep.Fitted,
                rep.Rows,
                rep.Evaluations,
                CalibrationFile = calPath
            };
            Directory.CreateDirectory(Phase2Dir(repoRoot));
            File.WriteAllText(ReportJson(repoRoot), JsonSerializer.Serialize(report, Json));
            log(Inv($"[v3-cal] Spearman Δp {rep.SpearmanDeltaP:F3}, HR {rep.SpearmanHeatRecovery:F3} | LOO Δp {rep.LooSpearmanDeltaP:F3}, HR {rep.LooSpearmanHeatRecovery:F3} | trust gate {(PassesTrustGate(rep) ? "PASSED" : "FAILED")}"));
            foreach (CalibrationRow row in rep.Rows)
                log(Inv($"  {row.Id,-26} {row.Family,-18} CFD Δp {row.CfdDeltaPPa,7:F3} fit {row.FitDeltaPPa,7:F3} LOO {row.LooDeltaPPa,7:F3} | HR {row.CfdHeatRecovery:F3} fit {row.FitHeatRecovery:F3} LOO {row.LooHeatRecovery:F3}"));
            return rep;
        }

        /// <summary>Hard trust gate: overall Spearman ρ(Δp) ≥ 0.7 AND ρ(HR) ≥ 0.7.</summary>
        public static bool PassesTrustGate(MacroCalibrationReport rep)
            => rep != null && rep.SpearmanDeltaP >= TrustGateSpearman && rep.SpearmanHeatRecovery >= TrustGateSpearman;

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
