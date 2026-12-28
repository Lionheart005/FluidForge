using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>
    /// V3 Phase 2B review fixes + Phase 3/4 optimisation pipeline (fast; the heavy runs live behind SEALNOSE_PHASE).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SealNoseV3Phase3Tests
    {
        private readonly ITestOutputHelper _out;
        public SealNoseV3Phase3Tests(ITestOutputHelper output) => _out = output;

        private static string RepoRoot() => SealNoseV3Phase2Tests.RepoRoot();

        /// <summary>
        /// Cheap deterministic stand-in for the macro stage (same metric keys): a smooth Q/HR trade-off in the large form +
        /// family parameters, all gates satisfied. Keeps the optimiser plumbing tests &lt; 20 s.
        /// </summary>
        private static Dictionary<string, float> Synthetic(string gen, IReadOnlyDictionary<string, double> p, int seed)
        {
            double G(string k, double fb) => p.TryGetValue(k, out double v) ? v : fb;
            double h = (G("CoreHeightMm", 170) - 150) / 40, w = (G("WaistWidthMm", 135) - 100) / 80, d = (G("DepthMidMm", 148) - 120) / 60;
            double gap = G(SealNoseV3Families.GapParameter, 3.2), wall = G("WallMm", 1.2);
            double size = 0.4 * h + 0.35 * w + 0.25 * d;
            double fine = Math.Exp(-Math.Pow((gap - 3.0) / 2.0, 2)) - 0.3 * (wall - 1.2);
            double hr = Math.Clamp(0.30 + 0.35 * size + 0.15 * fine, 0, 0.95);
            double q = 30 + 40 * size + 10 * fine - 8 * hr;
            var m = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["RecoveredHeatW"] = (float)q, ["Cht_HeatRecovery"] = (float)hr, ["PressureDrop"] = (float)(5 + 10 / gap),
                ["HotColdLeakVoxels"] = 0, ["MeasuredMinWallMm"] = (float)wall, ["FitsPrinterEnvelope"] = 1, ["CoreOverhangViolations"] = 0,
                ["CoreFloatingStarts"] = 0, ["FlowImbalancePct"] = 2, ["MechanicsSafetyFactor"] = 6, ["MechanicsDeflectionOk"] = 1, ["JointHasLamellae"] = 0,
                ["Shape_CoreHeightNorm"] = (float)h, ["Shape_WaistNorm"] = (float)w, ["Shape_DepthNorm"] = (float)d,
                ["Shape_DhMm"] = (float)(2 * gap), ["Shape_FamilyIndex"] = SealNoseV3Families.IndexOf(gen) / 4f
            };
            return m;
        }

        // ------------------------------------------------------------------------------------------------------------- 1
        [Fact]
        public void ResolveSpec_MissingFile_ThrowsInsteadOfSilentFallback()
        {
            string missing = Path.Combine(Path.GetTempPath(), "sealnose_missing_" + Guid.NewGuid().ToString("N"), "Model_Gen1_Var1." + SealNoseVariantSpec.FileSuffix);
            var rec = new FluidForge.Core.ModelRecord { Iteration = 1, Variant = 1, StlPath = missing };
            rec.ActiveParameters["GapMm"] = 3.2f;
            var ex = Assert.Throws<InvalidOperationException>(() => SealNoseMacroSolver.ResolveSpec(missing, rec));
            Assert.Contains("variant_spec.json missing", ex.Message);
            Assert.Contains("no silent plates_y fallback", ex.Message);

            // an out-of-range family index is rejected as well
            rec.PassiveParameters["SealNose_FamilyIndex"] = 9f;
            Assert.Throws<InvalidOperationException>(() => SealNoseMacroSolver.ResolveSpec(null, rec));

            // through the stage: the variant fails loudly (no silent plates_y result)
            var rec2 = new FluidForge.Core.ModelRecord { Iteration = 2, Variant = 1 };
            new SealNoseMacroSolver().Solve(missing, rec2, FluidForge.Core.SimulationConfig.CreateDefault(), Path.GetTempPath());
            Assert.True(rec2.SimulationFailed);
            Assert.Equal("SealNoseMacro:InvalidOperationException", rec2.FailureReason);
            Assert.False(rec2.PassiveParameters.ContainsKey("RecoveredHeatW"));

            // an explicit family index stays a valid (non-silent) fallback
            rec.PassiveParameters["SealNose_FamilyIndex"] = 1f;
            Assert.Equal(SealNoseV3Families.ChevronLamella, SealNoseMacroSolver.ResolveSpec(null, rec).Family);
        }

        // ------------------------------------------------------------------------------------------------------------- 2
        [Fact]
        public void GapMm_NoClampedPlateau_AndMinGapEnforced()
        {
            foreach (string fam in new[] { SealNoseV3Families.PlatesY, SealNoseV3Families.ChevronLamella })
            {
                TwoFluidParameterSpec g = SealNoseV3Families.DescribeFamilyParameters(fam).Single(s => s.Name == SealNoseV3Families.GapParameter);
                Assert.Equal((2.4, 7.5, 3.2), (g.Min, g.Max, g.Default));
                Assert.DoesNotContain(SealNoseV3Families.DescribeFamilyParameters(fam), s => s.Name == "PitchMm");

                // no dead plateau: at the thickest wall every gap step changes the pitch and the field
                float prev = float.NaN;
                for (double gap = 2.4; gap <= 7.5 + 1e-9; gap += 0.3)
                {
                    float pitch = SealNoseV3Families.EffectivePitchMm(new Dictionary<string, double> { ["GapMm"] = gap, ["WallMm"] = 1.6 }, 1.6f);
                    Assert.Equal(1.6 + gap, pitch, 4);
                    Assert.True(float.IsNaN(prev) || pitch > prev + 0.29f);
                    prev = pitch;
                }
                ITwoFluidField a = SealNoseV3Families.CreateCoreField(fam, new Dictionary<string, double> { ["GapMm"] = 2.4, ["WallMm"] = 1.6 }, 0);
                ITwoFluidField b = SealNoseV3Families.CreateCoreField(fam, new Dictionary<string, double> { ["GapMm"] = 2.7, ["WallMm"] = 1.6 }, 0);
                var rng = new Random(5);
                int differ = 0;
                for (int i = 0; i < 200; i++)
                {
                    var q = new Vector3(rng.NextSingle() * 60 - 30, rng.NextSingle() * 60 - 30, rng.NextSingle() * 60 - 30);
                    if (MathF.Abs(a.Evaluate(q) - b.Evaluate(q)) > 1e-3f) differ++;
                }
                Assert.True(differ > 150, $"{fam}: gap 2.4 vs 2.7 identical at {200 - differ}/200 points (plateau)");
            }
            // min gap is hard: GapMm < 2.4 is clamped, legacy PitchMm still honoured with the gap clamp
            Assert.Equal(1.6f + 2.4f, SealNoseV3Families.EffectivePitchMm(new Dictionary<string, double> { ["GapMm"] = 1.0 }, 1.6f), 4);
            Assert.Equal(4.0f, SealNoseV3Families.EffectivePitchMm(new Dictionary<string, double> { ["PitchMm"] = 3.6 }, 1.6f), 4);
            Assert.Equal(1.2f + 3.2f, SealNoseV3Families.EffectivePitchMm(null, 1.2f), 4);

            // workflow.json / project.json carry GapMm (no PitchMm), the joint constraint, lattice reduction and the start values
            string dir = SealNoseV3OptimizerRunner.ProjectDir(RepoRoot());
            List<V3FamilySetup> setups = SealNoseV3OptimizerRunner.LoadRoundASetups(RepoRoot());
            foreach (V3FamilySetup s in setups)
            {
                Assert.DoesNotContain("PitchMm", s.Bounds.Keys);
                Assert.Equal(185f, s.BaseParameters["CoreHeightMm"]);
                Assert.Equal(175f, s.BaseParameters["WaistWidthMm"]);
                Assert.Equal(165f, s.BaseParameters["DepthMidMm"]);
            }
            V3FamilySetup lat = setups.Single(s => s.Family == SealNoseV3Families.FreeLattice);
            for (int m = 0; m < 12; m++) Assert.Equal(m < 6 ? (-1f, 1f) : (0f, 0f), lat.Bounds[$"L{m:00}"]);
            V3FamilySetup latB = SealNoseV3OptimizerRunner.RoundBSetup(lat, null);
            for (int m = 0; m < 12; m++) Assert.Equal((-1f, 1f), latB.Bounds[$"L{m:00}"]);
            Assert.Equal((0f, 0f), latB.Bounds["SymmetricDucts"]);
            Assert.Contains("Warp_Z3", latB.Bounds.Keys);
            Assert.Contains("Bias_23", latB.Bounds.Keys);
            (FluidForge.Core.ProjectConfig pc, _) = SealNoseV3OptimizerRunner.LoadConfigs(RepoRoot());
            Assert.Contains(pc.Constraints, c => c.Metric == "JointHasLamellae" && c.AtMost == 0f);
            Assert.DoesNotContain(pc.Constraints, c => c.Metric == "InFanStallZone");
            Assert.True(File.Exists(Path.Combine(dir, "workflow.json")));
        }

        // ------------------------------------------------------------------------------------------------------------- 3
        [Fact]
        public void PymooOptimizer_ConnectsToOptPy_AndSuggestsCandidates()
        {
            if (!File.Exists(SealNoseV3OptimizerRunner.OptPyPython)) { _out.WriteLine($"skipped: {SealNoseV3OptimizerRunner.OptPyPython} not found"); return; }
            string tmp = Path.Combine(Path.GetTempPath(), "sealnose_pymoo_" + Guid.NewGuid().ToString("N"));
            string cwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(RepoRoot()); // worker script resolution (scripts/optimizers/pymoo_worker.py)
                (FluidForge.Core.ProjectConfig pc, FluidForge.Core.SimulationConfig sim) = SealNoseV3OptimizerRunner.LoadConfigs(RepoRoot());
                V3FamilySetup s = SealNoseV3OptimizerRunner.LoadRoundASetups(RepoRoot()).Single(x => x.Family == SealNoseV3Families.PlatesY);
                var sw = Stopwatch.StartNew();
                V3OptimizationRun run = SealNoseV3OptimizerRunner.RunFamilyOptimization(pc, sim, s, "Pymoo", 8, 4, 3,
                    Path.Combine(tmp, "pymoo.json"), Path.Combine(tmp, "work"), Synthetic, _out.WriteLine, source: "nsga2");
                _out.WriteLine($"pymoo roundtrip {sw.Elapsed.TotalSeconds:F1} s, algorithm '{run.Algorithm}', fallback {run.FallbackUsed} ({run.FallbackReason})");
                Assert.False(run.FallbackUsed, "Pymoo fell back to Bayes: " + run.FallbackReason);
                Assert.Equal(8, run.Rows.Count);
                Assert.True(run.Completed);
                // real suggestions: all points in bounds, second batch differs from the first
                foreach (V3EvalRow r in run.Rows)
                    foreach ((string k, (float lo, float hi)) in s.Bounds)
                        Assert.InRange(r.Parameters[k], lo - 1e-4, hi + 1e-4);
                // distinct full parameter vectors (fixed dimensions such as StrandOffsetYMm = 0 excluded by construction;
                // single columns may repeat because SBX copies parent values per variable with ~50 % probability)
                string Key(V3EvalRow r) => string.Join("|", s.Bounds.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => Math.Round(r.Parameters[k], 4).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                foreach (V3EvalRow r in run.Rows) _out.WriteLine("candidate " + Key(r));
                Assert.Equal(run.Rows.Count, run.Rows.Select(Key).Distinct().Count());
                Assert.True(run.Rows.Select(r => Math.Round(r.Parameters["GapMm"], 4)).Distinct().Count() >= 4);
                Assert.True(File.Exists(Path.Combine(tmp, "pymoo.json")));
            }
            finally
            {
                Directory.SetCurrentDirectory(cwd);
                try { Directory.Delete(tmp, true); } catch { /* best effort */ }
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 4
        [Fact]
        public void RoundA_MiniSmoke_BeatsOrMatchesRandom_AndExportsSummary()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "sealnose_roundA_" + Guid.NewGuid().ToString("N"));
            try
            {
                var o = new V3OptimizerOptions
                {
                    EvaluationsPerFamily = 6, BatchSize = 3, RandomSeed = 2, OutputDirectory = tmp, Evaluator = Synthetic,
                    Families = new[] { SealNoseV3Families.PlatesY, SealNoseV3Families.ChevronLamella },
                    RunExactGates = false, RenderSketches = false, SelectTopK = 3, Outsiders = 2
                };
                var sw = Stopwatch.StartNew();
                Dictionary<string, object?> sum = SealNoseV3OptimizerRunner.RunRoundA(RepoRoot(), o, _out.WriteLine);
                _out.WriteLine($"mini round A {sw.Elapsed.TotalSeconds:F1} s");
                foreach (string f in o.Families!)
                {
                    V3OptimizationRun? r = SealNoseV3OptimizerRunner.LoadRun(Path.Combine(tmp, $"round_a_{f}.json"));
                    Assert.NotNull(r);
                    Assert.Equal(6, r!.Rows.Count);
                    Assert.True(r.Completed);
                    Assert.Contains("Bayes", r.Algorithm);
                    Assert.False(r.FallbackUsed);
                }
                foreach (string file in new[] { "random_baseline.json", "optimizer_vs_random.json", "round_a_selection.json", "round_a_summary.json" })
                    Assert.True(File.Exists(Path.Combine(tmp, file)), file);

                using JsonDocument cmp = JsonDocument.Parse(File.ReadAllText(Path.Combine(tmp, "optimizer_vs_random.json")));
                _out.WriteLine(cmp.RootElement.GetProperty("Verdict").GetString());
                Assert.True(cmp.RootElement.GetProperty("OptimizerBetterOrEqualOverall").GetBoolean());
                Assert.True(cmp.RootElement.GetProperty("BestFitnessOptimizerAll").GetDouble() >= cmp.RootElement.GetProperty("BestFitnessRandomAll").GetDouble() - 1e-6);

                using JsonDocument sel = JsonDocument.Parse(File.ReadAllText(Path.Combine(tmp, "round_a_selection.json")));
                JsonElement[] c = sel.RootElement.GetProperty("Candidates").EnumerateArray().ToArray();
                Assert.Equal(5, c.Length);
                Assert.Equal(2, c.Count(e => e.GetProperty("Role").GetString() == "Outsider"));
                Assert.Equal(c.Length, c.Select(e => e.GetProperty("Id").GetString()).Distinct().Count());

                // resumable: a second call skips all completed work and returns the same top families
                var sw2 = Stopwatch.StartNew();
                Dictionary<string, object?> again = SealNoseV3OptimizerRunner.RunRoundA(RepoRoot(), o, _ => { });
                Assert.Equal((List<string>)sum["TopFamiliesForRoundB"]!, (List<string>)again["TopFamiliesForRoundB"]!);
                Assert.True(sw2.Elapsed.TotalSeconds < sw.Elapsed.TotalSeconds + 1.0);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { /* best effort */ }
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 4b
        [Fact]
        public void RoundA_ExactGateFailure_RejectsAndReplacesWithNextCandidate()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "sealnose_roundA_gate_" + Guid.NewGuid().ToString("N"));
            try
            {
                int calls = 0;
                var failedSpecs = new List<SealNoseVariantSpec>();
                XCrossFastGateReport Gate(SealNoseVariantSpec spec)
                {
                    // the first two checked candidates (TopK ranks 1 and 2) violate the 0.5 mm wall gate
                    bool fail = calls++ < 2;
                    if (fail) failedSpecs.Add(spec);
                    return new XCrossFastGateReport { VoxelMm = 0.5f, HullName = "test", FitsPrinterEnvelope = true, MeasuredMinWallMm = fail ? 0.6f : 1.6f };
                }
                var o = new V3OptimizerOptions
                {
                    EvaluationsPerFamily = 8, BatchSize = 4, RandomSeed = 3, OutputDirectory = tmp, Evaluator = Synthetic,
                    Families = new[] { SealNoseV3Families.PlatesY, SealNoseV3Families.ChevronLamella },
                    RunExactGates = true, ExactGateEvaluator = Gate, RenderSketches = false, SelectTopK = 3, Outsiders = 2
                };
                Dictionary<string, object?> sum = SealNoseV3OptimizerRunner.RunRoundA(RepoRoot(), o, _out.WriteLine);

                using JsonDocument sel = JsonDocument.Parse(File.ReadAllText(Path.Combine(tmp, "round_a_selection.json")));
                JsonElement[] c = sel.RootElement.GetProperty("Candidates").EnumerateArray().ToArray();
                JsonElement[] rej = sel.RootElement.GetProperty("RejectedByExactGate").EnumerateArray().ToArray();
                Assert.Equal(2, failedSpecs.Count);
                Assert.Equal(2, rej.Length);
                Assert.All(rej, r => Assert.Equal("TopK", r.GetProperty("Role").GetString()));
                // all slots filled, every selected candidate was checked at 0.5 mm and passed
                Assert.Equal(3, c.Count(e => e.GetProperty("Role").GetString() == "TopK"));
                Assert.Equal(2, c.Count(e => e.GetProperty("Role").GetString() == "Outsider"));
                Assert.All(c, e => Assert.True(e.GetProperty("ExactGate").GetProperty("PassesHardGates").GetBoolean()));
                var rejectedIds = rej.Select(r => r.GetProperty("Id").GetString()).ToHashSet();
                Assert.DoesNotContain(c, e => rejectedIds.Contains(e.GetProperty("Id").GetString()));
                Assert.Equal(5 + 2, calls);

                // summary: rejections, stall-zone share and replay counters
                using JsonDocument s = JsonDocument.Parse(File.ReadAllText(Path.Combine(tmp, "round_a_summary.json")));
                Assert.Equal(2, s.RootElement.GetProperty("RejectedByExactGate").GetArrayLength());
                double stall = s.RootElement.GetProperty("StallZoneFraction").GetDouble();
                Assert.InRange(stall, 0.0, 1.0);
                Assert.Equal(0, s.RootElement.GetProperty("ReplayHitCount").GetInt32());
                Assert.Equal(0, s.RootElement.GetProperty("ReplayMissCount").GetInt32());

                // direct helper: replacement continues down the ordered list until the slots are full
                var rows = Enumerable.Range(1, 6).Select(i => new V3EvalRow { Id = $"r{i}", Family = "x", Fitness = 10 - i }).ToList();
                SealNoseV3OptimizerRunner.ExactGateFill f = SealNoseV3OptimizerRunner.FillWithExactGate(rows, 3,
                    r => new XCrossFastGateReport { FitsPrinterEnvelope = true, MeasuredMinWallMm = r.Id is "r1" or "r3" ? 0.5f : 1.5f }, _out.WriteLine);
                Assert.Equal(new[] { "r2", "r4", "r5" }, f.Accepted.Select(r => r.Id).ToArray());
                Assert.Equal(new[] { "r1", "r3" }, f.Rejected.Select(r => (string)r["Id"]!).ToArray());
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { /* best effort */ }
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 5
        // ------------------------------------------------------------------------------------------------------------- round B fixes

        private static V3EvalRow Row(string id, string fam, bool feas, double q, double hr, float fit, Dictionary<string, double>? par = null) => new()
        {
            Id = id, Family = fam, Feasible = feas, RecoveredHeatW = q, HeatRecovery = hr, Fitness = fit, PressureDropPa = 10,
            Parameters = par ?? new Dictionary<string, double>(StringComparer.Ordinal)
        };

        [Fact]
        public void RoundBSetup_TightBounds_PrintableAndBalanced()
        {
            foreach (V3FamilySetup a in SealNoseV3OptimizerRunner.LoadRoundASetups(RepoRoot()))
            {
                V3FamilySetup b = SealNoseV3OptimizerRunner.RoundBSetup(a, new Dictionary<string, double> { ["CrossShapeHotTop"] = 20, ["WaistWidthMm"] = 200, ["DepthMidMm"] = 200 });
                foreach (string k in new[] { "CrossShapeHotTop", "CrossShapeHotBot", "CrossShapeColdBot", "CrossShapeColdTop" })
                {
                    Assert.Equal((-8f, 8f), b.Bounds[k]);
                    Assert.InRange(b.BaseParameters[k], -8f, 8f);
                }
                foreach ((string k, (float lo, float hi)) in b.Bounds)
                {
                    if (k.StartsWith("Warp_", StringComparison.Ordinal)) Assert.Equal((0.75f, 1.35f), (lo, hi));
                    if (k.StartsWith("Bias_", StringComparison.Ordinal)) Assert.Equal((-0.35f, 0.35f), (lo, hi));
                }
                Assert.Equal(9, b.Bounds.Keys.Count(k => k.StartsWith("Warp_", StringComparison.Ordinal)));
                Assert.Equal(24, b.Bounds.Keys.Count(k => k.StartsWith("Bias_", StringComparison.Ordinal)));
                Assert.True(b.Bounds["WaistWidthMm"].Max <= 180f && b.BaseParameters["WaistWidthMm"] <= 180f);
                Assert.True(b.Bounds["DepthMidMm"].Max <= 172f && b.BaseParameters["DepthMidMm"] <= 172f);
                Assert.Equal((0f, 0f), b.Bounds["SymmetricDucts"]);
            }
        }

        [Fact]
        public void RoundBAnchors_CompleteClampedVectors_ForAllActiveKeys()
        {
            V3FamilySetup a = SealNoseV3OptimizerRunner.LoadRoundASetups(RepoRoot()).Single(s => s.Family == SealNoseV3Families.HybridMorph);
            V3FamilySetup b = SealNoseV3OptimizerRunner.RoundBSetup(a, null);
            var rows = new List<V3EvalRow>();
            for (int i = 0; i < 9; i++)
            {
                var par = a.BaseParameters.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal);
                par["ScaleFactor"] = 0.8 + 0.08 * i;
                par["WaistWidthMm"] = 190;          // outside the round-B cap → clamped
                par["CrossShapeHotTop"] = -30;      // outside ±8 → clamped
                rows.Add(Row($"hm_{i}", SealNoseV3Families.HybridMorph, i % 3 != 0, 50 + i, 0.60 - 0.01 * i, i));
                rows[^1].Parameters = par;
            }
            rows.Add(new V3EvalRow { Id = "broken", Family = SealNoseV3Families.HybridMorph, Failed = true, RecoveredHeatW = 99, HeatRecovery = 0.9 });
            List<Dictionary<string, float>> anchors = SealNoseV3OptimizerRunner.RoundBAnchors(b, rows, 6);
            Assert.InRange(anchors.Count, 6, 8);
            var active = b.Bounds.Where(kv => kv.Value.Max > kv.Value.Min).Select(kv => kv.Key).ToList();
            Assert.Contains(active, k => k.StartsWith("Bias_", StringComparison.Ordinal));
            Assert.Contains(active, k => k.StartsWith("Warp_", StringComparison.Ordinal));
            foreach (Dictionary<string, float> d in anchors)
            {
                Assert.Equal(active.OrderBy(x => x), d.Keys.OrderBy(x => x));
                foreach (string k in active) Assert.InRange(d[k], b.Bounds[k].Min, b.Bounds[k].Max);
            }
            Assert.All(anchors.Take(6), d => Assert.All(d.Where(kv => kv.Key.StartsWith("Bias_", StringComparison.Ordinal)), kv => Assert.Equal(0f, kv.Value)));
            Assert.All(anchors.Take(6), d => Assert.Equal(1f, d["Warp_X1"]));
            Assert.Equal(-8f, anchors[0]["CrossShapeHotTop"]);
            Assert.Equal(b.Bounds["WaistWidthMm"].Max, anchors[0]["WaistWidthMm"]);
            Assert.Empty(SealNoseV3OptimizerRunner.RoundBAnchors(b, null));
        }

        [Fact]
        public void SelectTop6_FeasibleChampionsBeatInfeasible_AndKeepFamilyDiversity()
        {
            string hm = SealNoseV3Families.HybridMorph, tp = SealNoseV3Families.MacroTpmsHybrid, ch = SealNoseV3Families.ChevronLamella, pl = SealNoseV3Families.PlatesY;
            var all = new List<V3EvalRow>
            {
                // infeasible 25 % HR chevrons with the HIGHEST fitness and a perfect (0 saddle voxel) exact gate
                Row("ch1", ch, false, 70, 0.25, 9f), Row("ch2", ch, false, 69, 0.25, 8.9f), Row("ch3", ch, false, 68, 0.24, 8.8f),
                Row("hm1", hm, true, 63.9, 0.504, 5f), Row("hm2", hm, true, 60.5, 0.549, 4.9f), Row("hm3", hm, true, 58, 0.52, 4.8f), Row("hm4", hm, true, 57, 0.51, 4.7f),
                Row("tp1", tp, true, 60.3, 0.511, 4.95f), Row("tp2", tp, true, 50, 0.654, 4.85f), Row("tp3", tp, true, 49, 0.60, 4.6f),
                Row("pl1", pl, true, 30, 0.50, 2f), Row("pl2", pl, false, 35, 0.40, 1f)
            };
            XCrossFastGateReport Gate(V3EvalRow r) => r.Family is "hybrid_morph" or "macro_tpms_hybrid"
                ? new XCrossFastGateReport { VoxelMm = 0.5f, FitsPrinterEnvelope = true, MeasuredMinWallMm = 1.2f, CoreOverhangVoxels = 300, CoreFloatingStarts = 30, CoreMaxOverhangDeg = 60f }
                : new XCrossFastGateReport { VoxelMm = 0.5f, FitsPrinterEnvelope = true, MeasuredMinWallMm = 1.6f };
            var rejected = new List<Dictionary<string, object?>>();
            var gates = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            List<V3EvalRow> top = SealNoseV3OptimizerRunner.SelectTop6WithExactGate(all, Path.GetTempPath(), Gate, _out.WriteLine, rejected, gates);
            _out.WriteLine(string.Join(", ", top.Select(r => r.Id)));

            Assert.Equal(6, top.Count);
            Assert.Equal(top.Count, top.Select(r => r.Id).Distinct().Count());
            Assert.Single(top, r => r.Family == pl);
            Assert.Equal(2, top.Count(r => r.Family == hm));
            Assert.Equal(2, top.Count(r => r.Family == tp));
            Assert.Single(top, r => r.Family == ch);  // one family representative only, AFTER all feasible champions
            Assert.Contains(top, r => r.Id == "hm1"); // max-Q hybrid champion
            Assert.Contains(top, r => r.Id == "tp2"); // max-HR TPMS champion
            Assert.All(top.Where(r => r.Family is "hybrid_morph" or "macro_tpms_hybrid"),
                r => Assert.False(Convert.ToBoolean(gates[r.Id]["PassesHardGates"]))); // honest: best-effort, not passed

            // finalists: feasible first, ≤ 2 per family, the infeasible chevron never displaces a feasible champion
            List<V3EvalRow> fin = SealNoseV3OptimizerRunner.PickDiverseFinalists(top.Where(r => r.Family != pl), 3);
            Assert.Equal(3, fin.Count);
            Assert.All(fin, r => Assert.True(r.Feasible));
            Assert.True(fin.GroupBy(r => r.Family).All(g => g.Count() <= 2));
            Assert.Equal(2, fin.Select(r => r.Family).Distinct().Count());
            Assert.DoesNotContain(fin, r => r.Family == ch);
        }

        [Fact]
        public void FieldFeedbackO8_AbortsWhenPressureDropRises()
        {
            var xp = XCrossParams.Default;
            ITwoFluidField core = SealNoseV3Families.Plates(4.4f, 0f);
            Vector3 min = new(-20f), max = new(20f);
            GridFeedbackMeasurement proxy = SealNoseV3OptimizerRunner.ProxyMeasurement(new XCrossManifoldField(core, xp), min, max, 6);
            Assert.NotNull(proxy);
            // inhomogeneous measurement: short circuit (fast, little heat) in x < 0 → the rule produces real updates
            const int n = 6;
            var lab = new sbyte[n * n * n]; var sp = new float[n * n * n]; var fl = new float[n * n * n];
            for (int k = 0; k < n; k++) for (int j = 0; j < n; j++) for (int i = 0; i < n; i++)
            {
                int id = i + n * (j + n * k);
                lab[id] = (sbyte)((i + j + k) % 2 == 0 ? 1 : -1);
                sp[id] = i < n / 2 ? 3f : 0.5f;
                fl[id] = i < n / 2 ? 0.2f : 2f;
            }
            GridFeedbackMeasurement meas = GridFeedbackMeasurement.FromArrays(min, max, n, n, n, lab, sp, fl);

            // step sizes above 0.08 are refused (V2 lesson B10)
            Assert.Throws<ArgumentOutOfRangeException>(() => SealNoseV3OptimizerRunner.RunO8FieldFeedback(core, min, max, f => (meas, 1, 1), 0.1f));

            // score improves but Δp rises on the first update → hard abort, baseline field kept, no further steps
            int calls = 0;
            V3O8Result r = SealNoseV3OptimizerRunner.RunO8FieldFeedback(core, min, max, f =>
            {
                calls++;
                return (meas, 10.0 + calls, calls == 1 ? 5.0 : 5.5);
            }, 0.06f, maxSteps: 5, lattice: 3);
            Assert.True(r.AbortedOnPressureRise);
            Assert.Equal("AbortedPressureDropRose", r.StopReason);
            Assert.Equal(2, calls);
            Assert.Equal(11.0, r.BestScore, 6);
            Assert.Equal(5.0, r.BestDeltaPPa, 6);
            Assert.Equal(11.0, r.BaselineScore, 6); // the returned field is the (mm-normalised) baseline, never the Δp-raising update
            Assert.NotNull(r.BestField);

            // Δp constant / falling → no abort, the runner continues and keeps the best field
            calls = 0;
            V3O8Result ok = SealNoseV3OptimizerRunner.RunO8FieldFeedback(core, min, max, f =>
            {
                calls++;
                return (meas, 10.0 + calls, 5.0 - 0.1 * calls);
            }, 0.06f, maxSteps: 3, lattice: 3);
            Assert.False(ok.AbortedOnPressureRise);
            Assert.Equal(3, calls);
            Assert.True(ok.BestScore >= 13.0 - 1e-9);
            Assert.True(ok.BestDeltaPPa <= 5.0);
        }
    }
}
