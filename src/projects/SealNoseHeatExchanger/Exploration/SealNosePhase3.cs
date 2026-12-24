using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>One O8 feedback stage that can be replayed exactly (lattice of the best accumulated Δ).</summary>
    public sealed class SealNoseFeedbackStage
    {
        public string Rule { get; set; } = "";
        /// <summary>True when the stage gradient-normalised its base field first (FieldFeedbackOptions.NormalizeBaseField).</summary>
        public bool NormalizedBase { get; set; }
        public int Nx { get; set; }
        public int Ny { get; set; }
        public int Nz { get; set; }
        public float[] BoundsMin { get; set; } = Array.Empty<float>();
        public float[] BoundsMax { get; set; } = Array.Empty<float>();
        public float[] LatticeValues { get; set; } = Array.Empty<float>();
        public int BestStep { get; set; }
        public double BestScore { get; set; }
        public string StopReason { get; set; } = "";
    }

    /// <summary>
    /// Phase-3 variant: a plain family variant (deepening), a crossover hybrid (FamilyB != null) or an O8 feedback refinement
    /// (FeedbackStages non-empty). Contains everything needed to rebuild the exact core field.
    /// </summary>
    public sealed class SealNosePhase3Variant
    {
        public string Id { get; set; } = "";
        public string Stage { get; set; } = "";          // deep | crossover | feedback | reference
        public string Family { get; set; } = "";         // = FamilyA for crossovers
        public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal); // = ParamsA
        public int Seed { get; set; }                    // = SeedA
        public string? FamilyB { get; set; }
        public Dictionary<string, double>? ParametersB { get; set; }
        public int SeedB { get; set; }
        public float? Weight { get; set; }
        public float WallMm { get; set; }
        public string? SourceId { get; set; }
        public List<SealNoseFeedbackStage> FeedbackStages { get; set; } = new();

        public bool HotConnected { get; set; }
        public bool ColdConnected { get; set; }
        public float HeatRecoveryCold { get; set; }
        public float HeatRecoveryHot { get; set; }
        public float MaxPressureDropPa { get; set; }
        public float TotalHeatTransferW { get; set; }
        public float EnergyBalanceErrorPct { get; set; }
        public double RuntimeMs { get; set; }
        public int Cells { get; set; }
        public float CellSizeMm { get; set; }
        public Dictionary<string, float> Descriptors { get; set; } = new(StringComparer.Ordinal);
        public string? Error { get; set; }

        [JsonIgnore] public bool IsCrossover => !string.IsNullOrEmpty(FamilyB);

        /// <summary>Validity gate of Phase 2/3: connected, rec ∈ [0,1], bal ≤ 5 %, dP ≤ 60 Pa.</summary>
        [JsonIgnore]
        public bool Valid => Error == null && HotConnected && ColdConnected
                             && float.IsFinite(HeatRecoveryCold) && HeatRecoveryCold >= 0f && HeatRecoveryCold <= 1f
                             && float.IsFinite(EnergyBalanceErrorPct) && EnergyBalanceErrorPct <= 5f
                             && float.IsFinite(MaxPressureDropPa) && MaxPressureDropPa >= 0f && MaxPressureDropPa <= 60f;
    }

    public sealed class SealNoseFeedbackLog
    {
        public string SourceId { get; set; } = "";
        public string ResultId { get; set; } = "";
        public List<string> Rules { get; set; } = new();
        public float RecoveryBefore { get; set; }
        public float RecoveryAfter { get; set; }
        public float MaxPressureDropPaBefore { get; set; }
        public float MaxPressureDropPaAfter { get; set; }
        public float EnergyBalanceErrorPctBefore { get; set; }
        public float EnergyBalanceErrorPctAfter { get; set; }
        public bool ValidAfter { get; set; }
        public bool Accepted { get; set; }
        public int Evaluations { get; set; }
        public List<string> StopReasons { get; set; } = new();
        public string? Error { get; set; }
    }

    public sealed class SealNosePhase3Results
    {
        public float CellSizeMm { get; set; }
        public string Notes { get; set; } = "";
        public List<SealNosePhase3Variant> Deepening { get; set; } = new();
        public List<SealNosePhase3Variant> Crossovers { get; set; } = new();
        public SealNosePhase3Variant? PlatesReference { get; set; }
        public List<SealNosePhase3Variant> FeedbackVariants { get; set; } = new();
        public List<SealNoseFeedbackLog> Feedback { get; set; } = new();
        public List<string> TopIds { get; set; } = new();
        public double TotalRuntimeSec { get; set; }
    }

    /// <summary>
    /// Phase 3: deepening around the best Phase-1 families (16 deterministic variants each on refined limits), ~20 crossover
    /// hybrids (single-level <see cref="SealNoseFamilyGenerators.CreateCrossoverField"/>, no nested normalisation) and an O8
    /// <see cref="FieldFeedbackRunner"/> loop (ShortCircuitNarrowing → ChokeRelief) on the top-2 valid non-plate designs.
    /// Slice Ø110×40 mm, Air_5C / PA12, <see cref="TwoFluidScreeningSolver"/>. Exploration grade (ranking only).
    /// </summary>
    public static class SealNosePhase3
    {
        public const int DeepVariantsPerFamily = 16;
        public static readonly float[] CrossoverWeights = { 0.25f, 0.4f, 0.55f, 0.7f };
        public static readonly (int A, int B)[] CrossoverSeeds = { (11, 23), (23, 37), (37, 11), (11, 37) };

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string Phase3Dir(string repoRoot) => Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase3");

        // =============================================================================================================
        // Refined search limits (deepening)
        // =============================================================================================================
        private sealed record DeepRange(string Name, double Min, double Max, bool Integer = false);

        private static readonly (string Name, string Family, DeepRange[] Ranges)[] DeepFamilies =
        {
            // V2 deepening ranges (optional helper around the Phase 3.2 champions). Only V2 families are used; every
            // value is clamped by ResolveParameters to the generator limits. The main V2 pipeline is SealNoseExplorer
            // RunVisualSurvey (3.1) → RunO6Screening (3.2) → SealNoseCfdRunner (3.3 / 3.4); FromRecord bridges its records.
            ("macro_tpms_hybrid_deep", SealNoseFamilyGenerators.MacroTpmsHybrid, new[]
            {
                new DeepRange("CellSizeMm", 8.5, 13.0), new DeepRange("StretchZ", 1.8, 3.4), new DeepRange("TwistDegPerMm", -0.45, 0.45),
                new DeepRange("KindWeightGyroid", 0.3, 1.0), new DeepRange("KindWeightSchwarzD", 0.0, 0.7), new DeepRange("KindWeightSplitP", 0.0, 0.3),
                new DeepRange("WallMm", 1.1, 1.4)
            }),
            ("flow_sponge_deep", SealNoseFamilyGenerators.FlowSponge, new[]
            {
                new DeepRange("DomainSizeMm", 18, 28), new DeepRange("GridSize", 26, 34, true), new DeepRange("Steps", 45, 95, true),
                new DeepRange("DiffA", 0.09, 0.15), new DeepRange("TwistDegPerMm", -0.45, 0.45), new DeepRange("IsoLevel", -0.15, 0.15),
                new DeepRange("WallMm", 1.1, 1.4)
            }),
            ("bio_lamella_ribbon_deep", SealNoseFamilyGenerators.BioLamellaRibbon, new[]
            {
                new DeepRange("PitchMm", 3.5, 4.8), new DeepRange("WaveAmpMm", 2.0, 8.0), new DeepRange("WavePeriodMm", 28, 65),
                new DeepRange("OrganicNoiseMm", 0.5, 3.5), new DeepRange("BreathAmp", 0.0, 0.25), new DeepRange("TwistDegPerMm", -0.45, 0.45),
                new DeepRange("WallMm", 1.1, 1.4)
            }),
            ("branching_gills_deep", SealNoseFamilyGenerators.BranchingGills, new[]
            {
                new DeepRange("HubRadiusMm", 5.5, 8.0), new DeepRange("N0", 7, 10, true), new DeepRange("SwayDeg", 0, 18),
                new DeepRange("RippleAmp", 0, 0.35), new DeepRange("TwistDegPerMm", -0.45, 0.45), new DeepRange("WallMm", 1.1, 1.4)
            })
        };

        private static Dictionary<string, double> P(params (string K, double V)[] kv)
        {
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach ((string k, double v) in kv) d[k] = v;
            return d;
        }

        private static Dictionary<string, double> TpmsParent() => P(("CellSizeMm", 10.5), ("StretchZ", 2.5), ("KindWeightGyroid", 1),
            ("KindWeightSchwarzD", 0.3), ("KindWeightSplitP", 0), ("TwistDegPerMm", 0), ("WallMm", 1.2));

        private static (string FamA, Dictionary<string, double> PA, string FamB, Dictionary<string, double> PB)[] CrossoverPairs() => new[]
        {
            (SealNoseFamilyGenerators.MacroTpmsHybrid, TpmsParent(), SealNoseFamilyGenerators.PlatesBaseline, P(("PitchMm", 4.0), ("WallMm", 1.2))),
            (SealNoseFamilyGenerators.MacroTpmsHybrid, TpmsParent(), SealNoseFamilyGenerators.BranchingGills, P(("N0", 10), ("WallMm", 1.2))),
            (SealNoseFamilyGenerators.MacroTpmsHybrid, TpmsParent(), SealNoseFamilyGenerators.FlowSponge, P(("DomainSizeMm", 22), ("WallMm", 1.2))),
            (SealNoseFamilyGenerators.MacroTpmsHybrid, TpmsParent(), SealNoseFamilyGenerators.BioLamellaRibbon, P(("PitchMm", 4.1), ("WallMm", 1.2))),
            (SealNoseFamilyGenerators.FlowSponge, P(("DomainSizeMm", 22), ("WallMm", 1.2)), SealNoseFamilyGenerators.BioLamellaRibbon, P(("PitchMm", 4.1), ("WallMm", 1.2)))
        };

        // =============================================================================================================
        // Entry point
        // =============================================================================================================
        public static SealNosePhase3Results RunPhase3(string repoRoot, float cellSizeMm = 1.4f)
        {
            var clock = Stopwatch.StartNew();
            var res = new SealNosePhase3Results
            {
                CellSizeMm = cellSizeMm,
                Notes = "Slice Ø110×40 mm, Air_5C/PA12, 15 m³/h per fluid, TwoFluidScreeningSolver (exploration grade, ranking only). " +
                        "Deepening limits outside the generator search limits are clamped by ResolveParameters (stored Parameters are the resolved values)."
            };

            // ---- 1) deepening -------------------------------------------------------------------------------------
            for (int f = 0; f < DeepFamilies.Length; f++)
            {
                (string name, string family, DeepRange[] ranges) = DeepFamilies[f];
                for (int i = 0; i < DeepVariantsPerFamily; i++)
                {
                    var rng = new SplitMix((ulong)(f + 1) * 0x9E3779B97F4A7C15UL ^ (ulong)(i + 1) * 0xD1B54A32D192ED03UL);
                    var prm = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (DeepRange r in ranges)
                    {
                        double v = r.Min + (r.Max - r.Min) * rng.NextDouble();
                        prm[r.Name] = r.Integer ? Math.Round(v) : v;
                    }
                    int seed = 101 + i;
                    var v3 = NewVariant(Inv($"{name}_{i:00}"), "deep", family, prm, seed);
                    Screen(v3, cellSizeMm, out _);
                    res.Deepening.Add(v3);
                    Console.WriteLine($"[phase3/deep] {Row(v3)}");
                }
            }

            // ---- 2) crossovers ------------------------------------------------------------------------------------
            var pairs = CrossoverPairs();
            for (int p = 0; p < pairs.Length; p++)
            {
                (string fa, Dictionary<string, double> pa, string fb, Dictionary<string, double> pb) = pairs[p];
                for (int w = 0; w < CrossoverWeights.Length; w++)
                {
                    (int sa, int sb) = CrossoverSeeds[w];
                    var v3 = NewVariant(Inv($"xo_{fa}_x_{fb}_w{CrossoverWeights[w]:F2}_s{sa}-{sb}"), "crossover", fa, pa, sa);
                    v3.FamilyB = fb;
                    v3.ParametersB = new Dictionary<string, double>(SealNoseFamilyGenerators.ResolveParameters(fb, pb), StringComparer.Ordinal);
                    v3.SeedB = sb;
                    v3.Weight = CrossoverWeights[w];
                    v3.WallMm = MathF.Max(SealNoseFamilyGenerators.WallMm(fa, pa), SealNoseFamilyGenerators.WallMm(fb, pb));
                    Screen(v3, cellSizeMm, out _);
                    res.Crossovers.Add(v3);
                    Console.WriteLine($"[phase3/xo] {Row(v3)}");
                }
            }

            // optional plates reference (V2 default: Pitch 4.0, wall 1.2)
            res.PlatesReference = NewVariant("plates_baseline_ref_p4.0", "reference", SealNoseFamilyGenerators.PlatesBaseline, P(("PitchMm", 4.0), ("WallMm", 1.2)), 0);
            Screen(res.PlatesReference, cellSizeMm, out _);
            Console.WriteLine($"[phase3/ref] {Row(res.PlatesReference)}");

            // ---- 3) O8 field feedback on the top-2 valid non-plate designs ----------------------------------------
            List<SealNosePhase3Variant> top2 = res.Deepening.Concat(res.Crossovers)
                .Where(v => v.Valid && v.Family != SealNoseFamilyGenerators.PlatesBaseline)
                .OrderByDescending(v => v.HeatRecoveryCold).ThenBy(v => v.MaxPressureDropPa).ThenBy(v => v.Id, StringComparer.Ordinal)
                .Take(2).ToList();
            foreach (SealNosePhase3Variant src in top2)
            {
                (SealNosePhase3Variant? refined, SealNoseFeedbackLog log) = RunFeedback(src, cellSizeMm);
                res.Feedback.Add(log);
                if (refined != null) res.FeedbackVariants.Add(refined);
                Console.WriteLine(Inv($"[phase3/o8] {log.SourceId}: rec {log.RecoveryBefore:F4} → {log.RecoveryAfter:F4}, dP {log.MaxPressureDropPaBefore:F2} → {log.MaxPressureDropPaAfter:F2} Pa, bal {log.EnergyBalanceErrorPctBefore:F2} → {log.EnergyBalanceErrorPctAfter:F2} %, accepted {log.Accepted}"));
            }

            // ---- 4) top-4 unique (incl. best crossover) + images ---------------------------------------------------
            List<SealNosePhase3Variant> all = res.Deepening.Concat(res.Crossovers).Concat(res.FeedbackVariants).ToList();
            List<SealNosePhase3Variant> ranked = all.Where(v => v.Valid)
                .OrderByDescending(v => v.HeatRecoveryCold).ThenBy(v => v.MaxPressureDropPa).ThenBy(v => v.Id, StringComparer.Ordinal).ToList();
            var top = new List<SealNosePhase3Variant>();
            foreach (SealNosePhase3Variant v in ranked)
                if (top.Count < 4 && top.All(t => t.Id != v.Id)) top.Add(v);
            SealNosePhase3Variant? bestXo = ranked.FirstOrDefault(v => v.IsCrossover);
            if (bestXo != null && top.All(t => t.Id != bestXo.Id))
            {
                if (top.Count >= 4) top[^1] = bestXo; else top.Add(bestXo);
            }
            res.TopIds = top.Select(t => t.Id).ToList();

            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            foreach (SealNosePhase3Variant v in top)
            {
                try { RenderVariant(v, media); }
                catch (Exception ex) { Console.WriteLine($"[phase3/render] {v.Id}: {ex.GetType().Name}: {ex.Message}"); }
            }

            res.TotalRuntimeSec = clock.Elapsed.TotalSeconds;
            string dir = Phase3Dir(repoRoot);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "phase3_results.json"), JsonSerializer.Serialize(res, Json));
            WriteSummary(repoRoot, res, top);
            return res;
        }

        // =============================================================================================================
        // Field / spec construction
        // =============================================================================================================
        /// <summary>
        /// V2 bridge: converts a Phase 3.2 O6 record (<see cref="SealNoseVariantRecord"/>, one of the six V2 families) into a
        /// Phase-3 variant so slice/full CFD, FEM and the final exporter share one variant type (deepening helper input).
        /// </summary>
        public static SealNosePhase3Variant FromRecord(SealNoseVariantRecord r)
        {
            ArgumentNullException.ThrowIfNull(r);
            if (!SealNoseFamilyGenerators.IsFamily(r.Family)) throw new ArgumentException($"Unknown V2 family '{r.Family}'.", nameof(r));
            var v = NewVariant(r.Id, "o6", r.Family, r.Parameters, r.Seed);
            v.HotConnected = r.HotConnected;
            v.ColdConnected = r.ColdConnected;
            v.HeatRecoveryCold = r.HeatRecoveryCold;
            v.HeatRecoveryHot = r.HeatRecoveryHot;
            v.MaxPressureDropPa = r.MaxPressureDropPa;
            v.TotalHeatTransferW = r.TotalHeatTransferW;
            v.EnergyBalanceErrorPct = r.EnergyBalanceErrorPct;
            v.RuntimeMs = r.RuntimeMs;
            v.Cells = r.Cells;
            v.CellSizeMm = r.CellSizeMm;
            v.Descriptors = new Dictionary<string, float>(r.Descriptors, StringComparer.Ordinal);
            v.Error = r.Error;
            return v;
        }

        private static SealNosePhase3Variant NewVariant(string id, string stage, string family, Dictionary<string, double> prm, int seed) => new()
        {
            Id = id,
            Stage = stage,
            Family = family,
            Seed = seed,
            Parameters = new Dictionary<string, double>(SealNoseFamilyGenerators.ResolveParameters(family, prm), StringComparer.Ordinal),
            WallMm = SealNoseFamilyGenerators.WallMm(family, prm)
        };

        /// <summary>Rebuilds the exact core field of a variant (family / crossover, then replayed feedback stages).</summary>
        public static ITwoFluidField BuildCoreField(SealNosePhase3Variant v)
        {
            ITwoFluidField f = v.IsCrossover
                ? SealNoseFamilyGenerators.CreateCrossoverField(v.Family, v.Parameters, v.Seed, v.FamilyB!, v.ParametersB, v.SeedB, v.Weight ?? 0.5f)
                : SealNoseFamilyGenerators.CreateField(v.Family, v.Parameters, v.Seed);
            foreach (SealNoseFeedbackStage s in v.FeedbackStages)
            {
                if (s.NormalizedBase) f = TwoFluidOperators.BlendNormalized(f, f, 0f);
                var lattice = new ControlLatticeField(s.LatticeValues, s.Nx, s.Ny, s.Nz, V(s.BoundsMin), V(s.BoundsMax));
                f = TwoFluidOperators.Bias(f, lattice.Evaluate);
            }
            return f;
        }

        public static TwoFluidFieldSpec BuildSliceSpec(SealNosePhase3Variant v) => PortManifold.BuildSliceSpec(BuildCoreField(v), v.WallMm);
        public static TwoFluidFieldSpec BuildFullSpec(SealNosePhase3Variant v) => PortManifold.BuildFullSpec(BuildCoreField(v), v.WallMm);

        private static TwoFluidFieldSpec WithField(TwoFluidFieldSpec s, ITwoFluidField field)
            => new(s.DomainSdf, s.BoundsMin, s.BoundsMax, field, s.WallThicknessMm, s.Ports)
            {
                OuterShellThicknessMm = s.OuterShellThicknessMm,
                MinWallFloorMm = s.MinWallFloorMm,
                BuildDirection = s.BuildDirection
            };

        // =============================================================================================================
        // Screening
        // =============================================================================================================
        private static void Screen(SealNosePhase3Variant v, float cellSizeMm, out TwoFluidScreeningResult? result)
            => ScreenField(v, BuildCoreField(v), cellSizeMm, out result);

        private static void ScreenField(SealNosePhase3Variant v, ITwoFluidField coreField, float cellSizeMm, out TwoFluidScreeningResult? result)
        {
            result = null;
            try
            {
                TwoFluidFieldSpec spec = PortManifold.BuildSliceSpec(coreField, v.WallMm);
                TwoFluidScreeningResult r = TwoFluidScreeningSolver.Run(spec, SealNoseExplorer.ScreeningOptions(cellSizeMm));
                v.HotConnected = r.HotConnected;
                v.ColdConnected = r.ColdConnected;
                v.HeatRecoveryCold = r.HeatRecoveryCold;
                v.HeatRecoveryHot = r.HeatRecoveryHot;
                v.MaxPressureDropPa = r.MaxPressureDropPa;
                v.TotalHeatTransferW = r.TotalHeatTransferW;
                v.EnergyBalanceErrorPct = r.EnergyBalanceErrorPct;
                v.RuntimeMs = r.RuntimeMs;
                v.Cells = r.Nx * r.Ny * r.Nz;
                v.CellSizeMm = r.CellSizeMm;
                v.Descriptors = SealNoseExplorer.ComputeLabelDescriptors(r, spec.DomainSdf);
                v.Error = null;
                result = r;
            }
            catch (Exception ex)
            {
                v.Error = ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>Score for O8 (larger = better): recovery, heavily penalised when the validity gate is violated.</summary>
        private static double Score(SealNosePhase3Variant v)
        {
            if (v.Error != null || !float.IsFinite(v.HeatRecoveryCold)) return -10.0;
            double s = v.HeatRecoveryCold;
            if (!(v.HotConnected && v.ColdConnected)) s -= 2.0;
            if (v.HeatRecoveryCold > 1f) s -= 2.0 * (v.HeatRecoveryCold - 1f) + 1.0;
            if (v.HeatRecoveryCold < 0f) s -= 1.0;
            if (float.IsFinite(v.EnergyBalanceErrorPct)) s -= 0.02 * Math.Max(0, v.EnergyBalanceErrorPct - 5f); else s -= 1.0;
            if (float.IsFinite(v.MaxPressureDropPa)) s -= 0.01 * Math.Max(0, v.MaxPressureDropPa - 60f); else s -= 1.0;
            return s;
        }

        private static IFeedbackMeasurement Measurement(TwoFluidScreeningResult r)
        {
            int nx = r.Nx, ny = r.Ny, nz = r.Nz, n = nx * ny * nz;
            var labels = new sbyte[n];
            var speeds = new float[n];
            var flux = new float[n];
            bool hasLabels = r.CellLabel.Length == n, hasHot = r.CellSpeedHotMs.Length == n, hasCold = r.CellSpeedColdMs.Length == n, hasFlux = r.CellHeatFluxWm2.Length == n;
            for (int q = 0; q < n; q++)
            {
                sbyte l = hasLabels ? r.CellLabel[q] : (sbyte)0;
                labels[q] = l is >= -1 and <= 1 ? l : (sbyte)0;
                float s = labels[q] == 1 && hasHot ? r.CellSpeedHotMs[q] : labels[q] == -1 && hasCold ? r.CellSpeedColdMs[q] : 0f;
                speeds[q] = float.IsFinite(s) && s > 0f ? s : 0f;
                float h = hasFlux ? r.CellHeatFluxWm2[q] : 0f;
                flux[q] = float.IsFinite(h) && h > 0f ? h : 0f;
            }
            return new GridFeedbackMeasurement(r.CellCenter(0, 0, 0), r.CellCenter(nx - 1, ny - 1, nz - 1), nx, ny, nz, labels, speeds, flux);
        }

        // =============================================================================================================
        // O8 feedback
        // =============================================================================================================
        private static (SealNosePhase3Variant? Refined, SealNoseFeedbackLog Log) RunFeedback(SealNosePhase3Variant src, float cellSizeMm)
        {
            var log = new SealNoseFeedbackLog
            {
                SourceId = src.Id,
                RecoveryBefore = src.HeatRecoveryCold,
                MaxPressureDropPaBefore = src.MaxPressureDropPa,
                EnergyBalanceErrorPctBefore = src.EnergyBalanceErrorPct
            };
            try
            {
                TwoFluidFieldSpec slice = BuildSliceSpec(src);
                var stages = new List<SealNoseFeedbackStage>();
                ITwoFluidField field = BuildCoreField(src);
                IFieldFeedbackRule[] rules = { new ShortCircuitNarrowingRule(), new ChokeReliefRule() };
                int evals = 0;
                for (int ri = 0; ri < rules.Length; ri++)
                {
                    IFieldFeedbackRule rule = rules[ri];
                    // Normalise only once (first stage, non-crossover): crossovers are already gradient-normalised and a
                    // second stage on a normalised field would nest BlendNormalized (performance).
                    bool normalize = ri == 0 && !src.IsCrossover;
                    var opt = new FieldFeedbackOptions
                    {
                        MaxSteps = 3,
                        StepSize = 0.25f,
                        MaxDeltaPerStep = 0.5f,
                        LatticeNx = 12,
                        LatticeNy = 12,
                        LatticeNz = 6,
                        SubSamplesPerAxis = 2,
                        NormalizeBaseField = normalize,
                        KeepHistory = true
                    };
                    FieldFeedbackResult fr = FieldFeedbackRunner.Run(field, slice.BoundsMin, slice.BoundsMax, rule, f =>
                    {
                        evals++;
                        var probe = new SealNosePhase3Variant { Id = src.Id + "_probe", WallMm = src.WallMm };
                        ScreenField(probe, f, cellSizeMm, out TwoFluidScreeningResult? r);
                        if (r == null)
                        {
                            var empty = new GridFeedbackMeasurement(slice.BoundsMin, slice.BoundsMax, 2, 2, 2, new sbyte[8], new float[8], new float[8]);
                            return (empty, -10.0);
                        }
                        double sc = Score(probe);
                        Console.WriteLine(Inv($"[phase3/o8]   {src.Id} {rule.RuleName} eval {evals}: rec {probe.HeatRecoveryCold:F4}, dP {probe.MaxPressureDropPa:F2}, bal {probe.EnergyBalanceErrorPct:F2}, score {sc:F4}"));
                        return (Measurement(r), sc);
                    }, opt);

                    log.Rules.Add(rule.RuleName);
                    log.StopReasons.Add(fr.StopReason);
                    stages.Add(new SealNoseFeedbackStage
                    {
                        Rule = rule.RuleName,
                        NormalizedBase = normalize,
                        Nx = opt.LatticeNx, Ny = opt.LatticeNy, Nz = opt.LatticeNz,
                        BoundsMin = A(slice.BoundsMin), BoundsMax = A(slice.BoundsMax),
                        LatticeValues = fr.BestAccumulatedLatticeValues,
                        BestStep = fr.BestStep,
                        BestScore = fr.BestScore,
                        StopReason = fr.StopReason
                    });
                    field = fr.FinalField;
                }
                log.Evaluations = evals;

                var refined = new SealNosePhase3Variant
                {
                    Id = src.Id + "_o8",
                    Stage = "feedback",
                    Family = src.Family,
                    Parameters = new Dictionary<string, double>(src.Parameters, StringComparer.Ordinal),
                    Seed = src.Seed,
                    FamilyB = src.FamilyB,
                    ParametersB = src.ParametersB == null ? null : new Dictionary<string, double>(src.ParametersB, StringComparer.Ordinal),
                    SeedB = src.SeedB,
                    Weight = src.Weight,
                    WallMm = src.WallMm,
                    SourceId = src.Id,
                    FeedbackStages = stages
                };
                Screen(refined, cellSizeMm, out _); // replay from the stored lattices (verifies reproducibility)
                log.ResultId = refined.Id;
                log.RecoveryAfter = refined.HeatRecoveryCold;
                log.MaxPressureDropPaAfter = refined.MaxPressureDropPa;
                log.EnergyBalanceErrorPctAfter = refined.EnergyBalanceErrorPct;
                log.ValidAfter = refined.Valid;
                log.Accepted = refined.Valid && refined.HeatRecoveryCold >= src.HeatRecoveryCold + 1e-3f;
                return (refined, log);
            }
            catch (Exception ex)
            {
                log.Error = ex.GetType().Name + ": " + ex.Message;
                return (null, log);
            }
        }

        // =============================================================================================================
        // Images + export
        // =============================================================================================================
        private static void RenderVariant(SealNosePhase3Variant v, string media)
        {
            // Slice spec (no port bias → no nested normalisation): cheap and fair 3D cut + axial section.
            TwoFluidFieldSpec slice = BuildSliceSpec(v);
            (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> solid) =
                SealNoseExplorer.FluidSdfs(slice, v.WallMm, openAxialEnds: true, halfLenMm: 20f);
            string id = SafeId(v.Id);
            SealNoseStlRenderer.RenderSdf(
                new[]
                {
                    new RenderSdfLayer(hot, SealNoseStlRenderer.HotColor),
                    new RenderSdfLayer(cold, SealNoseStlRenderer.ColdColor),
                    new RenderSdfLayer(solid, SealNoseStlRenderer.SolidColor)
                },
                slice.BoundsMin, slice.BoundsMax, Path.Combine(media, $"phase3_top_{id}_cut.png"),
                new RenderOptions { Width = 1000, Height = 640, SdfResolutionScale = 0.45f, SdfMaxSteps = 160, SectionZ = 0f, IsoCutY = 0f });
            SealNoseExplorer.WriteAxialSeedSheet(new[] { slice }, Path.Combine(media, $"phase3_top_{id}_cross.png"), 420, 420);
        }

        /// <summary>
        /// Exports hot.stl / cold.stl / solid.stl (+ variant.json) of a Phase-3 variant via O12
        /// <see cref="TwoFluidHiresExporter.ExportSdfSlabbed"/>. <paramref name="openAxialEnds"/> = true → Ø110×40 slice with
        /// flush z = ±20 inlet/outlet planes (OpenFOAM); false → full part (core + loft + stubs, port-biased).
        /// <paramref name="outDir"/> null/empty → results/SealNoseHeatExchanger/phase3/export/&lt;id&gt;.
        /// </summary>
        public static Dictionary<string, HiresStlStats> ExportWinnerSliceOrFull(string repoRoot, SealNosePhase3Variant variantSpec, string? outDir,
            float voxelSizeMm = 0.5f, bool openAxialEnds = true)
        {
            ArgumentNullException.ThrowIfNull(variantSpec);
            string dir = string.IsNullOrWhiteSpace(outDir) ? Path.Combine(Phase3Dir(repoRoot), "export", SafeId(variantSpec.Id)) : outDir;
            Directory.CreateDirectory(dir);

            ITwoFluidField core = BuildCoreField(variantSpec);
            TwoFluidFieldSpec spec = openAxialEnds
                ? PortManifold.BuildSliceSpec(core, variantSpec.WallMm)
                : PortManifold.BuildFullSpec(core, variantSpec.WallMm);
            // Normalise once (mm-like distances for MT + projection) unless the field is already normalised (crossover,
            // feedback stage) or the full spec's port bias already normalised it.
            bool alreadyNormalised = variantSpec.IsCrossover || variantSpec.FeedbackStages.Any(s => s.NormalizedBase) || !openAxialEnds;
            TwoFluidFieldSpec use = alreadyNormalised
                ? spec
                : WithField(spec, TwoFluidOperators.BlendNormalized(spec.Field, spec.Field, 0f, 0.25f, spec.MinGradientMagnitude));
            (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> solid) =
                SealNoseExplorer.FluidSdfs(use, variantSpec.WallMm, openAxialEnds, 20f);

            var opt = new HiresExportOptions
            {
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = 10f,
                SimplifyFlatRegions = true,
                MaxSimplificationErrorMm = MathF.Max(0.01f, 0.05f * voxelSizeMm),
                ProjectToSdf = true,
                ProjectionIterations = 3
            };
            var stats = new Dictionary<string, HiresStlStats>(StringComparer.Ordinal);
            var sw = Stopwatch.StartNew();
            stats["hot"] = TwoFluidHiresExporter.ExportSdfSlabbed(hot, spec.BoundsMin, spec.BoundsMax, Path.Combine(dir, "hot.stl"), opt);
            stats["cold"] = TwoFluidHiresExporter.ExportSdfSlabbed(cold, spec.BoundsMin, spec.BoundsMax, Path.Combine(dir, "cold.stl"), opt);
            stats["solid"] = TwoFluidHiresExporter.ExportSdfSlabbed(solid, spec.BoundsMin, spec.BoundsMax, Path.Combine(dir, "solid.stl"), opt);
            File.WriteAllText(Path.Combine(dir, "variant.json"), JsonSerializer.Serialize(variantSpec, Json));
            Console.WriteLine(Inv($"[phase3/export] {variantSpec.Id} ({(openAxialEnds ? "slice" : "full")}, {voxelSizeMm:F2} mm): {sw.Elapsed.TotalSeconds:F1} s, tris H={stats["hot"].TriangleCount} C={stats["cold"].TriangleCount} S={stats["solid"].TriangleCount}"));
            return stats;
        }

        public static SealNosePhase3Variant? LoadVariant(string phase3JsonPath, string id)
        {
            SealNosePhase3Results? r = JsonSerializer.Deserialize<SealNosePhase3Results>(File.ReadAllText(phase3JsonPath), Json);
            if (r == null) return null;
            return r.Deepening.Concat(r.Crossovers).Concat(r.FeedbackVariants)
                .Concat(r.PlatesReference != null ? new[] { r.PlatesReference } : Array.Empty<SealNosePhase3Variant>())
                .FirstOrDefault(v => v.Id == id);
        }

        // =============================================================================================================
        // Summary
        // =============================================================================================================
        private static void WriteSummary(string repoRoot, SealNosePhase3Results res, List<SealNosePhase3Variant> top)
        {
            var md = new StringBuilder();
            md.AppendLine("# Phase 3 — Deepening, crossover hybrids and O8 field feedback");
            md.AppendLine();
            md.AppendLine(Inv($"Slice Ø110×40 mm, Air_5C / PA12, 15 m³/h per fluid, cell {res.CellSizeMm:F2} mm, `TwoFluidScreeningSolver` (exploration grade, ranking only). Validity gate: connected, rec ∈ [0,1], bal ≤ 5 %, dP ≤ 60 Pa. Total runtime {res.TotalRuntimeSec / 60.0:F1} min. Raw data: `results/SealNoseHeatExchanger/phase3/phase3_results.json`."));
            md.AppendLine();
            md.AppendLine("Note: deepening limits that exceed the generator search limits (e.g. `LobeCount` > 40, `FoldDepth` > 24) are clamped by `ResolveParameters`; the JSON stores the resolved values.");
            md.AppendLine();

            md.AppendLine("## Deepening (16 variants per family)");
            md.AppendLine();
            md.AppendLine("| Group | Valid | Best id | Recovery | dP [Pa] | Bal [%] |");
            md.AppendLine("|---|---:|---|---:|---:|---:|");
            foreach ((string name, _, _) in DeepFamilies)
            {
                List<SealNosePhase3Variant> g = res.Deepening.Where(v => v.Id.StartsWith(name, StringComparison.Ordinal)).ToList();
                SealNosePhase3Variant? b = g.Where(v => v.Valid).OrderByDescending(v => v.HeatRecoveryCold).FirstOrDefault();
                md.AppendLine(b == null
                    ? Inv($"| {name} | 0/{g.Count} | – | – | – | – |")
                    : Inv($"| {name} | {g.Count(v => v.Valid)}/{g.Count} | {b.Id} | {b.HeatRecoveryCold:F4} | {b.MaxPressureDropPa:F2} | {b.EnergyBalanceErrorPct:F2} |"));
            }
            md.AppendLine();

            md.AppendLine("## Crossover hybrids (`CreateCrossoverField`, single-level BlendNormalized, weight 0 = A, 1 = B)");
            md.AppendLine();
            md.AppendLine("| Id | A | B | Weight | Seeds | Valid | Recovery | dP [Pa] | Bal [%] |");
            md.AppendLine("|---|---|---|---:|---|---|---:|---:|---:|");
            foreach (SealNosePhase3Variant v in res.Crossovers)
                md.AppendLine(Inv($"| {v.Id} | {v.Family} | {v.FamilyB} | {v.Weight:F2} | {v.Seed}/{v.SeedB} | {Yn(v.Valid)} | {v.HeatRecoveryCold:F4} | {v.MaxPressureDropPa:F2} | {v.EnergyBalanceErrorPct:F2} |"));
            if (res.PlatesReference is { } pr)
                md.AppendLine(Inv($"| {pr.Id} (reference) | {pr.Family} | – | – | – | {Yn(pr.Valid)} | {pr.HeatRecoveryCold:F4} | {pr.MaxPressureDropPa:F2} | {pr.EnergyBalanceErrorPct:F2} |"));
            md.AppendLine();

            md.AppendLine("## O8 field feedback (ShortCircuitNarrowing → ChokeRelief, max 3 steps each)");
            md.AppendLine();
            md.AppendLine("| Source | Evals | Recovery before → after | dP before → after [Pa] | Bal before → after [%] | Valid after | Accepted | Stop |");
            md.AppendLine("|---|---:|---|---|---|---|---|---|");
            foreach (SealNoseFeedbackLog l in res.Feedback)
                md.AppendLine(l.Error != null
                    ? $"| {l.SourceId} | – | ERROR {l.Error} | | | | N | |"
                    : Inv($"| {l.SourceId} | {l.Evaluations} | {l.RecoveryBefore:F4} → {l.RecoveryAfter:F4} | {l.MaxPressureDropPaBefore:F2} → {l.MaxPressureDropPaAfter:F2} | {l.EnergyBalanceErrorPctBefore:F2} → {l.EnergyBalanceErrorPctAfter:F2} | {Yn(l.ValidAfter)} | {Yn(l.Accepted)} | {string.Join(", ", l.StopReasons)} |"));
            if (res.Feedback.Count == 0) md.AppendLine("| – (no valid non-plate design) | | | | | | | |");
            md.AppendLine();

            md.AppendLine("## Top-4 unique candidates (incl. best crossover)");
            md.AppendLine();
            md.AppendLine("| # | Id | Stage | Recovery | dP [Pa] | Bal [%] | Images |");
            md.AppendLine("|---:|---|---|---:|---:|---:|---|");
            for (int i = 0; i < top.Count; i++)
            {
                SealNosePhase3Variant v = top[i];
                string id = SafeId(v.Id);
                md.AppendLine(Inv($"| {i + 1} | {v.Id} | {v.Stage} | {v.HeatRecoveryCold:F4} | {v.MaxPressureDropPa:F2} | {v.EnergyBalanceErrorPct:F2} | media/phase3_top_{id}_cut.png, media/phase3_top_{id}_cross.png |"));
            }
            md.AppendLine();
            md.AppendLine("Export of a winner: `SealNosePhase3.ExportWinnerSliceOrFull(repoRoot, SealNosePhase3.LoadVariant(json, id)!, outDir, voxelSizeMm, openAxialEnds)`.");
            Directory.CreateDirectory(SealNoseExplorer.LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "phase3_summary.md"), md.ToString());
        }

        // =============================================================================================================
        private static string Row(SealNosePhase3Variant v) => v.Error != null
            ? $"{v.Id}: ERROR {v.Error}"
            : Inv($"{v.Id}: {v.RuntimeMs,7:F0} ms, conn {Yn(v.HotConnected)}/{Yn(v.ColdConnected)}, rec {v.HeatRecoveryCold:F4}, dP {v.MaxPressureDropPa:F2} Pa, bal {v.EnergyBalanceErrorPct:F2} %, valid {Yn(v.Valid)}");

        private static string SafeId(string id)
        {
            var sb = new StringBuilder(id.Length);
            foreach (char c in id) sb.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : c == '.' ? 'p' : '_');
            return sb.ToString();
        }

        private static float[] A(Vector3 v) => new[] { v.X, v.Y, v.Z };
        private static Vector3 V(float[] a) => new(a[0], a[1], a[2]);
        private static string Yn(bool b) => b ? "Y" : "N";
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

        /// <summary>Deterministic SplitMix64 RNG (platform-independent sampling).</summary>
        private sealed class SplitMix
        {
            private ulong _s;
            public SplitMix(ulong seed) => _s = seed;
            public double NextDouble()
            {
                ulong z = _s += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                return (z >> 11) * (1.0 / (1UL << 53));
            }
        }
    }
}
