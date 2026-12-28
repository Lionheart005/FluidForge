using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>One evaluated V3 variant (macro stage metrics + declarative objectives / feasibility).</summary>
    public sealed class V3EvalRow
    {
        public string Id { get; set; } = "";
        public string Family { get; set; } = "";
        public string Source { get; set; } = "";
        public int Iteration { get; set; }
        public int Variant { get; set; }
        public int Seed { get; set; }
        public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, float> Metrics { get; set; } = new(StringComparer.Ordinal);
        public bool Failed { get; set; }
        public string? Error { get; set; }
        public bool Feasible { get; set; }
        public float Fitness { get; set; }
        public double RecoveredHeatW { get; set; }
        public double HeatRecovery { get; set; }
        public double PressureDropPa { get; set; }
        public double EvalSec { get; set; }

        [JsonIgnore] public bool Usable => !Failed && double.IsFinite(RecoveredHeatW) && double.IsFinite(HeatRecovery);
    }

    /// <summary>Persisted (resumable) optimisation or random-baseline run of one family.</summary>
    public sealed class V3OptimizationRun
    {
        public string Family { get; set; } = "";
        public string Generator { get; set; } = "";
        public string RequestedAlgorithm { get; set; } = "";
        public string Algorithm { get; set; } = "";
        public bool FallbackUsed { get; set; }
        public string? FallbackReason { get; set; }
        public int Budget { get; set; }
        public int BatchSize { get; set; }
        public int RandomSeed { get; set; }
        public bool Completed { get; set; }
        public string StopReason { get; set; } = "";
        public Dictionary<string, double[]> Bounds { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, double> StartParameters { get; set; } = new(StringComparer.Ordinal);
        public List<V3EvalRow> Rows { get; set; } = new();
        /// <summary>Rows reused from the checkpoint (same (iteration, variant) and same parameters).</summary>
        public int ReplayHitCount { get; set; }
        /// <summary>Checkpoint rows found for (iteration, variant) whose parameters differed → re-evaluated.</summary>
        public int ReplayMissCount { get; set; }
        /// <summary>Targeted high-NTU start points injected into iteration 1.</summary>
        public int HighNtuAnchors { get; set; }
        /// <summary>Temporary acquisition HR threshold (null = official project.json gate used throughout).</summary>
        public double? SoftHrThresholdUsed { get; set; }
        /// <summary>SHA-256 prefix of macro_calibration.json used during this run (prevents stale cross-round pooling).</summary>
        public string? CalibrationFingerprint { get; set; }
        public string UpdatedUtc { get; set; } = "";

        /// <summary>Share of usable rows with <c>InFanStallZone == 1</c>.</summary>
        [JsonIgnore] public double StallZoneFraction => SealNoseV3OptimizerRunner.StallZoneFraction(Rows);
    }

    /// <summary>Search space of one family run (generator name may be a <c>_spatial</c> alias).</summary>
    public sealed record V3FamilySetup(string Family, string Generator, Dictionary<string, float> BaseParameters, Dictionary<string, (float Min, float Max)> Bounds);

    /// <summary>Options of the round-A / round-B runners (defaults = the plan; tests shrink them).</summary>
    public sealed class V3OptimizerOptions
    {
        public int EvaluationsPerFamily { get; init; } = 100;
        public int BatchSize { get; init; } = 10;
        public int RandomSeed { get; init; } = 1;
        public IReadOnlyList<string>? Families { get; init; }
        /// <summary>Optional evaluator override (family/generator, parameters, seed) → stage metrics. Default: the real SealNoseMacro stage.</summary>
        public Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>>? Evaluator { get; init; }
        public float GateVoxelMm { get; init; } = SealNoseMacroSolver.FastGateVoxelMm;
        public bool RunExactGates { get; init; } = true;
        public float ExactGateVoxelMm { get; init; } = SealNoseMacroSolver.ExactGateVoxelMm;
        /// <summary>Exact-gate override (tests); default = <see cref="SealNoseMacroSolver.EvaluateExactGates"/> with the intertwined default hull.</summary>
        public Func<SealNoseVariantSpec, XCrossFastGateReport>? ExactGateEvaluator { get; init; }
        /// <summary>Round A: inject 3 targeted high-NTU start points into iteration 1 of every family.</summary>
        public bool HighNtuStarts { get; init; } = true;
        /// <summary>Round A: temporary acquisition HR threshold when &lt; 2 points reach the official gate after iteration 1 (null = off).</summary>
        public double? SoftHrThreshold { get; init; } = 0.25;
        public bool RenderSketches { get; init; } = true;
        public int SelectTopK { get; init; } = 10;
        public int Outsiders { get; init; } = 2;
        public int SketchCount { get; init; } = 6;
        /// <summary>Overrides <c>results/SealNoseHeatExchanger/phase3|phase4</c> (tests).</summary>
        public string? OutputDirectory { get; init; }
    }

    /// <summary>Result of the O8 field-feedback polish with the V2-B10 pressure guard.</summary>
    public sealed record V3O8Result(
        ITwoFluidField BestField,
        bool AbortedOnPressureRise,
        string StopReason,
        int Evaluations,
        double BaselineScore,
        double BestScore,
        double BaselineDeltaPPa,
        double BestDeltaPPa,
        IReadOnlyList<double[]> Trace);

    /// <summary>
    /// V3 Phase 3 (round A) and Phase 4 (round B) optimisation / verification runner (plan_seal_nose_v3_x_crossflow.md
    /// §7, §8, §10). Drives FluidForge's real optimisers (<see cref="OptimizationAlgorithmFactory"/>: <c>Bayes</c> ParEGO in
    /// round A, <c>Pymoo</c> NSGA-II via <c>opt-py</c> in round B) directly against the <c>SealNoseMacro</c> stage
    /// (<see cref="SealNoseMacroSolver.Evaluate"/>) with the declarative objectives / constraints of <c>project.json</c>.
    /// Every run is checkpointed to JSON and resumable (replay: the seeded optimiser re-proposes the same points, stored
    /// metrics are reused instead of re-evaluated).
    /// </summary>
    /// <summary>
    /// Objective evaluator whose inner calculator can be swapped mid-run (round A soft HR acquisition threshold);
    /// stays an <see cref="IObjectiveEvaluator"/> so multi-objective optimisers keep working.
    /// </summary>
    public sealed class SwitchableObjectiveEvaluator : ObjectiveEvaluatorBase
    {
        public SwitchableObjectiveEvaluator(ObjectiveEvaluatorBase inner) => Inner = inner;
        public ObjectiveEvaluatorBase Inner { get; set; }
        /// <summary>True while a temporary soft threshold drives the acquisition.</summary>
        public bool IsSoft { get; set; }
        public override IReadOnlyCollection<string> RequiredMetrics => Inner.RequiredMetrics;
        public override IReadOnlyCollection<string> RawComparisonMetrics => Inner.RawComparisonMetrics;
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config) => Inner.EvaluateObjectives(record, config);
    }

    public static class SealNoseV3OptimizerRunner
    {
        public const int RoundBEvaluationsPerFamily = 200;
        public const int RoundBCheckpointEvery = 20;
        public const int RoundBMinEvaluations = 200;
        public const int RoundBStopWindow = 100;
        public const double RoundBStopRelImprovement = 0.01;
        public const int BoundExpansionEvaluations = 100;
        public const double BoundProximity = 0.02;
        public const int PostRecalEvaluations = 120;
        public const float O8StepSize = 0.06f;
        public const float O8MaxStepSize = 0.08f;

        /// <summary>Parameters whose bounds are gates (wall, gap, strand offset, envelope / large form) — never auto-expanded.</summary>
        public static readonly IReadOnlySet<string> GateParameters = new HashSet<string>(StringComparer.Ordinal)
        {
            SealNoseV3Families.WallParameter, SealNoseV3Families.GapParameter, nameof(XCrossParams.StrandOffsetYMm),
            nameof(XCrossParams.CoreHeightMm), nameof(XCrossParams.WaistWidthMm), nameof(XCrossParams.DepthMidMm), nameof(XCrossParams.SymmetricDucts)
        };

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        // ============================================================================================================= paths

        public static string ProjectDir(string repoRoot) => Path.Combine(repoRoot, "src", "projects", SealNoseHeatExchangerProject.ProjectName);
        public static string CalibrationFingerprint(string repoRoot)
        {
            string p = Path.Combine(ProjectDir(repoRoot), "macro_calibration.json");
            return File.Exists(p) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))[..16] : "missing";
        }
        public static string Phase3Dir(string repoRoot) => Path.Combine(SealNoseCfdRunner.ResultsRoot(repoRoot), "phase3");
        public static string Phase4Dir(string repoRoot) => Path.Combine(SealNoseCfdRunner.ResultsRoot(repoRoot), "phase4");
        public static string OptPyPython => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "miniconda", "envs", "opt-py", "bin", "python");

        // ============================================================================================================= config

        /// <summary>project.json + simulation.json of the SealNose project (fresh instances).</summary>
        public static (ProjectConfig Project, SimulationConfig Simulation) LoadConfigs(string repoRoot)
        {
            string dir = ProjectDir(repoRoot);
            ProjectConfig pc = JsonConfigLoader.LoadForProject(new ProjectConfig(), "project.json", dir).Value;
            SimulationConfig sim = JsonConfigLoader.LoadForProject(SimulationConfig.CreateDefault(), "simulation.json", dir).Value;
            if (string.IsNullOrWhiteSpace(pc.ProjectName)) pc.ProjectName = SealNoseHeatExchangerProject.ProjectName;
            return (pc, sim);
        }

        /// <summary>Round-A search spaces from the Optimize steps of <c>workflow.json</c> (one per family).</summary>
        public static List<V3FamilySetup> LoadRoundASetups(string repoRoot)
        {
            string path = Path.Combine(ProjectDir(repoRoot), "workflow.json");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var list = new List<V3FamilySetup>();
            foreach (JsonElement s in doc.RootElement.GetProperty("Steps").EnumerateArray())
            {
                if (s.GetProperty("Type").GetString() != "Optimize") continue;
                string gen = s.GetProperty("GeneratorName").GetString()!;
                var b = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (JsonProperty p in s.GetProperty("BaseParameters").EnumerateObject()) b[p.Name] = (float)p.Value.GetDouble();
                var bounds = new Dictionary<string, (float, float)>(StringComparer.Ordinal);
                foreach (JsonProperty p in s.GetProperty("ParameterBounds").EnumerateObject())
                    bounds[p.Name] = ((float)p.Value.GetProperty("Min").GetDouble(), (float)p.Value.GetProperty("Max").GetDouble());
                list.Add(new V3FamilySetup(SealNoseV3Families.BaseFamily(gen), gen, b, bounds));
            }
            return list;
        }

        private static ProjectConfig FamilyProject(ProjectConfig basePc, V3FamilySetup setup)
        {
            var activeBounds = setup.Bounds.Where(kv => kv.Value.Max > kv.Value.Min).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            return new()
            {
                ProjectName = basePc.ProjectName,
                BaseParameters = setup.BaseParameters.Where(kv => activeBounds.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                ParameterBounds = activeBounds,
                OptimizationTargets = new Dictionary<string, float>(basePc.OptimizationTargets),
                DimensionalParameters = new HashSet<string>(basePc.DimensionalParameters),
                Objectives = basePc.Objectives,
                Constraints = basePc.Constraints
            };
        }

        /// <summary>Default evaluator: the real SealNoseMacro stage (fan curve + calibration from the project folder).</summary>
        public static Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> MacroEvaluator(string repoRoot, float gateVoxelMm = SealNoseMacroSolver.FastGateVoxelMm)
        {
            string dir = ProjectDir(repoRoot);
            return (gen, par, seed) =>
            {
                var spec = new SealNoseVariantSpec { Family = gen, Seed = seed, Parameters = new Dictionary<string, double>(par, StringComparer.Ordinal) };
                return SealNoseMacroSolver.Evaluate(spec, SealNoseMacroSolver.LoadFan(dir), SealNoseMacroSolver.LoadCalibration(dir), gateVoxelMm);
            };
        }

        // ============================================================================================================= core loop

        /// <summary>
        /// Runs one family with a real FluidForge optimiser (ask → evaluate → tell, like <c>WorkflowController</c>), saving
        /// <paramref name="checkpointJson"/> every <paramref name="checkpointEvery"/> evaluations. Resumable by replay.
        /// For external optimisers (<c>Pymoo</c>/<c>BoTorch</c>) a failure of the bridge falls back to <c>Bayes</c> and is
        /// documented in <see cref="V3OptimizationRun.FallbackReason"/>.
        /// </summary>
        public static V3OptimizationRun RunFamilyOptimization(
            ProjectConfig basePc, SimulationConfig sim, V3FamilySetup setup, string algorithm, int budget, int batch, int seed,
            string checkpointJson, string workDir, Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> evaluator,
            Action<string> log, int checkpointEvery = 0, Func<List<V3EvalRow>, bool>? stopCriterion = null, string source = "opt",
            IReadOnlyList<Dictionary<string, float>>? iterationOneAnchors = null, double? softHrThreshold = null)
        {
            V3OptimizationRun? prior = LoadRun(checkpointJson);
            if (prior != null && prior.Completed && prior.Rows.Count >= Math.Min(budget, prior.Budget) && prior.Budget == budget)
            {
                log($"[v3-opt] {setup.Generator}: complete ({prior.Rows.Count} evals, {prior.Algorithm}) — skipped.");
                return prior;
            }
            var replay = (prior?.Rows ?? new List<V3EvalRow>()).ToDictionary(r => (r.Iteration, r.Variant));

            ProjectConfig pc = FamilyProject(basePc, setup);
            sim.OptimizationAlgorithm = algorithm;
            sim.VariantsPerIteration = Math.Max(1, batch);
            sim.MaxIterations = (budget + batch - 1) / Math.Max(1, batch);
            sim.RandomSeed = seed;
            sim.ExternalOptimizer ??= new ExternalOptimizerConfig();
            if (string.IsNullOrWhiteSpace(sim.ExternalOptimizer.PythonExecutable) && File.Exists(OptPyPython)) sim.ExternalOptimizer.PythonExecutable = OptPyPython;
            sim.ExternalOptimizer.FallbackToBuiltInBayes = true;
            Directory.CreateDirectory(workDir);

            var run = new V3OptimizationRun
            {
                Family = setup.Family, Generator = setup.Generator, RequestedAlgorithm = algorithm, Algorithm = algorithm, Budget = budget,
                BatchSize = batch, RandomSeed = seed,
                CalibrationFingerprint = CalibrationFingerprint(Path.GetFullPath(Path.Combine(workDir, "..", "..", "..", ".."))),
                Bounds = setup.Bounds.ToDictionary(kv => kv.Key, kv => new double[] { kv.Value.Min, kv.Value.Max }, StringComparer.Ordinal),
                StartParameters = setup.BaseParameters.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal)
            };

            var official = new SealNoseHeatExchangerFitnessCalculator(pc);
            var fitness = new SwitchableObjectiveEvaluator(official);
            double officialHr = OfficialHrGate(pc);
            var ctx = new SimulationContext(sim, pc, workDir);
            IOptimizationAlgorithm alg;
            try { alg = OptimizationAlgorithmFactory.Create(algorithm, fitness, new Random(seed)); }
            catch (Exception ex)
            {
                run.FallbackUsed = true; run.FallbackReason = $"create '{algorithm}' failed: {ex.Message}";
                alg = OptimizationAlgorithmFactory.Create("Bayes", fitness, new Random(seed));
            }
            SealNoseHeatExchangerGeometryGenerator gen = SealNoseHeatExchangerGeometryGenerator.ForV3(setup.Generator, pc);
            int every = checkpointEvery > 0 ? checkpointEvery : batch;
            int sinceSave = 0, reused = 0;

            for (int iter = 1; run.Rows.Count < budget; iter++)
            {
                var records = new List<ModelRecord>();
                int n = Math.Min(batch, budget - run.Rows.Count);
                for (int v = 1; v <= n; v++)
                {
                    Dictionary<string, float> par;
                    try { par = alg.GenerateParameters(ctx, iter, v, batch); }
                    catch (Exception ex) when (!(alg is BayesOptimizationAlgorithm))
                    {
                        // external bridge down without its own fallback: switch to the built-in Bayes, keep the history
                        run.FallbackUsed = true;
                        run.FallbackReason = $"{alg.Name}: {ex.GetType().Name}: {ex.Message}";
                        log($"[v3-opt] {setup.Generator}: {algorithm} failed ({ex.Message}) → fallback Bayes (documented).");
                        alg = OptimizationAlgorithmFactory.Create("Bayes", fitness, new Random(seed + 17));
                        par = alg.GenerateParameters(ctx, iter, v, batch);
                    }
                    if (iter == 1 && iterationOneAnchors != null && v >= 2 && v - 2 < iterationOneAnchors.Count)
                    {
                        par = new Dictionary<string, float>(par, StringComparer.Ordinal);
                        foreach (KeyValuePair<string, float> kv in iterationOneAnchors[v - 2])
                            par[kv.Key] = setup.Bounds.TryGetValue(kv.Key, out var bb) ? Math.Clamp(kv.Value, bb.Min, bb.Max) : kv.Value;
                        run.HighNtuAnchors = Math.Max(run.HighNtuAnchors, v - 1);
                    }
                    var parFull = new Dictionary<string, float>(par, StringComparer.Ordinal);
                    foreach (KeyValuePair<string, (float Min, float Max)> kv in setup.Bounds)
                        if (kv.Value.Max <= kv.Value.Min) parFull[kv.Key] = kv.Value.Min;
                    SealNoseVariantSpec spec = gen.BuildSpec(iter, v, parFull);
                    var rec = new ModelRecord { Iteration = iter, Variant = v, StlPath = "" };
                    foreach (KeyValuePair<string, float> kv in par) rec.ActiveParameters[kv.Key] = kv.Value;

                    V3EvalRow row;
                    bool hasOld = replay.TryGetValue((iter, v), out V3EvalRow? old);
                    if (hasOld && SameParameters(old!.Parameters, spec.Parameters))
                    {
                        row = old; reused++;
                    }
                    else
                    {
                        if (hasOld) run.ReplayMissCount++;
                        row = new V3EvalRow { Id = $"{setup.Generator}_{source}_g{iter:00}v{v:00}", Family = setup.Family, Source = source, Iteration = iter, Variant = v, Seed = spec.Seed, Parameters = spec.Parameters };
                        var sw = Stopwatch.StartNew();
                        try { row.Metrics = evaluator(setup.Generator, spec.Parameters, spec.Seed); }
                        catch (Exception ex) { row.Failed = true; row.Error = ex.GetType().Name + ": " + ex.Message; }
                        row.EvalSec = sw.Elapsed.TotalSeconds;
                    }
                    Score(rec, row, fitness, sim);
                    if (fitness.IsSoft) ApplyOfficial(row, official, sim);
                    run.ReplayHitCount = reused;
                    ctx.History.Add(rec);
                    records.Add(rec);
                    run.Rows.Add(row);
                    sinceSave++;
                    if (sinceSave >= every) { Save(run, checkpointJson); sinceSave = 0; }
                }
                ModelRecord best = alg.EvaluateAndSelectBest(records, ctx);
                for (int i = 0; i < records.Count; i++)
                {
                    V3EvalRow rr = run.Rows[run.Rows.Count - records.Count + i];
                    SyncScore(records[i], rr);
                    if (fitness.IsSoft) ApplyOfficial(rr, official, sim);
                }
                if (iter == 1 && softHrThreshold is { } soft && soft < officialHr && !fitness.IsSoft)
                {
                    int reach = run.Rows.Count(r => r.Usable && r.HeatRecovery >= officialHr);
                    if (reach < 2)
                    {
                        log(Inv($"[v3-opt] {setup.Generator}: only {reach} point(s) reach HR ≥ {officialHr:F2} after iteration 1 → round A acquisition uses a TEMPORARY soft HR threshold {soft:F2}; final feasibility stays at the official project.json gate {officialHr:F2}."));
                        fitness.Inner = new SealNoseHeatExchangerFitnessCalculator(WithHrGate(pc, soft));
                        fitness.IsSoft = true;
                        run.SoftHrThresholdUsed = soft;
                        foreach (ModelRecord h in ctx.History) fitness.CalculateFitness(h, sim);
                        best = WorkflowController.SelectBestRecord(records) ?? best;
                    }
                }
                if (alg is ExternalProcessOptimizer ext && ext.IsUsingFallback && !run.FallbackUsed)
                {
                    run.FallbackUsed = true;
                    run.FallbackReason ??= $"{algorithm} bridge switched to its built-in Bayes fallback (see EXTERNAL-OPT warnings).";
                }
                run.Algorithm = run.FallbackUsed ? $"{algorithm}→Bayes(fallback)" : alg.Name;
                V3EvalRow? b = BestRow(run.Rows);
                log(Inv($"[v3-opt] {setup.Generator} it {iter}: {run.Rows.Count}/{budget} evals, best fit {b?.Fitness:F4} (Q {b?.RecoveredHeatW:F1} W, HR {b?.HeatRecovery:F3}, feas {run.Rows.Count(r => r.Feasible)}){(reused > 0 ? $", {reused} replayed" : "")}"));
                if (stopCriterion != null && stopCriterion(run.Rows)) { run.StopReason = "ImprovementBelowThreshold"; break; }
                if (run.Rows.Count < budget) alg.PrepareNextIteration(ctx, records, best);
            }
            if (string.IsNullOrEmpty(run.StopReason)) run.StopReason = "Budget";
            run.Completed = true;
            run.Budget = budget;
            Save(run, checkpointJson);
            return run;
        }

        /// <summary>Equal-size random baseline (uniform in the same bounds, same evaluator), resumable per row.</summary>
        public static V3OptimizationRun RunRandomBaseline(ProjectConfig basePc, SimulationConfig sim, V3FamilySetup setup, int budget, int seed,
            V3OptimizationRun? prior, Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> evaluator, Action<string> log, Action<V3OptimizationRun>? checkpoint = null)
        {
            if (prior != null && prior.Completed && prior.Rows.Count >= budget) { log($"[v3-rand] {setup.Generator}: complete — skipped."); return prior; }
            ProjectConfig pc = FamilyProject(basePc, setup);
            var fitness = new SealNoseHeatExchangerFitnessCalculator(pc);
            SealNoseHeatExchangerGeometryGenerator gen = SealNoseHeatExchangerGeometryGenerator.ForV3(setup.Generator, pc);
            var rng = new Random(unchecked(seed * 7919 + 104729 * (SealNoseV3Families.IndexOf(setup.Family) + 1)));
            var run = new V3OptimizationRun
            {
                Family = setup.Family, Generator = setup.Generator, RequestedAlgorithm = "Random", Algorithm = "Random (uniform, same bounds)",
                Budget = budget, BatchSize = 1, RandomSeed = seed,
                Bounds = setup.Bounds.ToDictionary(kv => kv.Key, kv => new double[] { kv.Value.Min, kv.Value.Max }, StringComparer.Ordinal)
            };
            var done = (prior?.Rows ?? new List<V3EvalRow>()).ToDictionary(r => r.Variant);
            for (int i = 1; i <= budget; i++)
            {
                var par = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, float> kv in setup.BaseParameters)
                {
                    (float lo, float hi) = setup.Bounds.TryGetValue(kv.Key, out var bb) ? bb : (kv.Value, kv.Value);
                    par[kv.Key] = hi > lo ? lo + (float)rng.NextDouble() * (hi - lo) : lo;
                }
                SealNoseVariantSpec spec = gen.BuildSpec(1, i, par);
                V3EvalRow row;
                if (done.TryGetValue(i, out V3EvalRow? old) && SameParameters(old.Parameters, spec.Parameters)) row = old;
                else
                {
                    row = new V3EvalRow { Id = $"{setup.Generator}_rand_{i:000}", Family = setup.Family, Source = "random", Iteration = 1, Variant = i, Seed = spec.Seed, Parameters = spec.Parameters };
                    var sw = Stopwatch.StartNew();
                    try { row.Metrics = evaluator(setup.Generator, spec.Parameters, spec.Seed); }
                    catch (Exception ex) { row.Failed = true; row.Error = ex.GetType().Name + ": " + ex.Message; }
                    row.EvalSec = sw.Elapsed.TotalSeconds;
                }
                var rec = new ModelRecord { Iteration = 1, Variant = i };
                foreach (KeyValuePair<string, float> kv in par) rec.ActiveParameters[kv.Key] = kv.Value;
                Score(rec, row, fitness, sim);
                run.Rows.Add(row);
                if (i % 10 == 0) checkpoint?.Invoke(run);
            }
            run.Completed = true;
            run.StopReason = "Budget";
            checkpoint?.Invoke(run);
            V3EvalRow? b = BestRow(run.Rows);
            log(Inv($"[v3-rand] {setup.Generator}: {budget} random evals, best fit {b?.Fitness:F4} (Q {b?.RecoveredHeatW:F1} W, HR {b?.HeatRecovery:F3}), feasible {run.Rows.Count(r => r.Feasible)}"));
            return run;
        }

        private static void Score(ModelRecord rec, V3EvalRow row, IFitnessCalculator fitness, SimulationConfig sim)
        {
            if (row.Failed)
            {
                rec.SimulationFailed = true; rec.Feasible = false; rec.FailedStage = EvaluationFailureStage.Solver; rec.FailureReason = row.Error ?? "failed";
            }
            else foreach (KeyValuePair<string, float> kv in row.Metrics) rec.PassiveParameters[kv.Key] = kv.Value;
            try { fitness.CalculateFitness(rec, sim); }
            catch (Exception ex) { rec.Feasible = false; rec.Fitness = float.MinValue; row.Error ??= "fitness: " + ex.Message; }
            SyncScore(rec, row);
        }

        private static void SyncScore(ModelRecord rec, V3EvalRow row)
        {
            row.Feasible = !row.Failed && rec.Feasible && !rec.SimulationFailed;
            row.Fitness = float.IsFinite(rec.Fitness) ? rec.Fitness : float.MinValue;
            row.RecoveredHeatW = row.Metrics.TryGetValue("RecoveredHeatW", out float q) ? q : double.NaN;
            row.HeatRecovery = row.Metrics.TryGetValue("Cht_HeatRecovery", out float hr) ? hr : double.NaN;
            row.PressureDropPa = row.Metrics.TryGetValue("PressureDrop", out float dp) ? dp : double.NaN;
        }

        /// <summary>Official HR gate (<c>AtLeast</c> of the Cht_HeatRecovery constraint in project.json, default 0.50).</summary>
        public static double OfficialHrGate(ProjectConfig pc)
            => pc.Constraints.FirstOrDefault(c => (c.Metric ?? c.Name) == "Cht_HeatRecovery" && c.AtLeast.HasValue)?.AtLeast ?? 0.50;

        /// <summary>Copy of <paramref name="pc"/> with the Cht_HeatRecovery <c>AtLeast</c> gate replaced (acquisition only).</summary>
        public static ProjectConfig WithHrGate(ProjectConfig pc, double atLeast) => new()
        {
            ProjectName = pc.ProjectName,
            BaseParameters = new Dictionary<string, float>(pc.BaseParameters, StringComparer.Ordinal),
            ParameterBounds = new Dictionary<string, (float Min, float Max)>(pc.ParameterBounds, StringComparer.Ordinal),
            OptimizationTargets = new Dictionary<string, float>(pc.OptimizationTargets),
            DimensionalParameters = new HashSet<string>(pc.DimensionalParameters),
            Objectives = pc.Objectives,
            Constraints = pc.Constraints.Select(c =>
            {
                ConstraintDeclaration copy = JsonSerializer.Deserialize<ConstraintDeclaration>(JsonSerializer.Serialize(c))!;
                if ((c.Metric ?? c.Name) == "Cht_HeatRecovery" && c.AtLeast.HasValue) copy.AtLeast = (float)atLeast;
                return copy;
            }).ToList()
        };

        /// <summary>Row feasibility/fitness from the official calculator (the acquisition may run on a soft threshold).</summary>
        private static void ApplyOfficial(V3EvalRow row, IFitnessCalculator official, SimulationConfig sim)
        {
            var rec = new ModelRecord { Iteration = row.Iteration, Variant = row.Variant };
            foreach (KeyValuePair<string, double> kv in row.Parameters) rec.ActiveParameters[kv.Key] = (float)kv.Value;
            if (row.Failed) { rec.SimulationFailed = true; rec.FailureReason = row.Error ?? "failed"; }
            else foreach (KeyValuePair<string, float> kv in row.Metrics) rec.PassiveParameters[kv.Key] = kv.Value;
            try { official.CalculateFitness(rec, sim); } catch { rec.Feasible = false; rec.Fitness = float.MinValue; }
            row.Feasible = !row.Failed && rec.Feasible && !rec.SimulationFailed;
            row.Fitness = float.IsFinite(rec.Fitness) ? rec.Fitness : float.MinValue;
        }

        /// <summary>Share of usable rows in the fan stall zone (<c>InFanStallZone == 1</c>).</summary>
        public static double StallZoneFraction(IEnumerable<V3EvalRow> rows)
        {
            List<V3EvalRow> u = rows.Where(r => r.Usable).ToList();
            return u.Count == 0 ? 0.0 : u.Count(r => r.Metrics.TryGetValue("InFanStallZone", out float s) && s >= 0.5f) / (double)u.Count;
        }

        /// <summary>
        /// Three targeted high-NTU start points (CoreHeight 195, Waist 195–210, DepthMid 175–185, Gap 2.5–3.2 resp.
        /// CellSize 9.5–12.0); only parameters the family actually has are set, values are clamped to the bounds.
        /// </summary>
        public static List<Dictionary<string, float>> HighNtuAnchors(V3FamilySetup setup)
        {
            (float waist, float depth, float gap, float cell)[] pts = { (172f, 160f, 2.4f, 9.5f), (176f, 164f, 2.7f, 10.5f), (180f, 168f, 3.0f, 11.5f) };
            var list = new List<Dictionary<string, float>>();
            foreach (var p in pts)
            {
                var d = new Dictionary<string, float>(StringComparer.Ordinal);
                void Set(string k, float v)
                {
                    if (!setup.BaseParameters.ContainsKey(k) && !setup.Bounds.ContainsKey(k)) return;
                    d[k] = setup.Bounds.TryGetValue(k, out var b) ? Math.Clamp(v, b.Min, b.Max) : v;
                }
                Set("CoreHeightMm", 196f); Set("WaistWidthMm", p.waist); Set("DepthMidMm", p.depth); Set("GapMm", p.gap); Set("CellSizeMm", p.cell);
                if (d.Count > 0) list.Add(d);
            }
            return list;
        }

        /// <summary>Cap of exact 0.5 mm gate checks per backfill call (= per round), so the backfill never hangs silently for hours.</summary>
        public const int MaxExactGateChecksPerRound = 36;

        /// <summary>Result of filling slots with exact-gate-checked candidates.</summary>
        public sealed record ExactGateFill(List<V3EvalRow> Accepted, List<Dictionary<string, object?>> Rejected,
            Dictionary<string, Dictionary<string, object?>> Gates, HashSet<string> Checked);

        /// <summary>
        /// Walks <paramref name="ordered"/> (best first) and runs the exact 0.5 mm gate on every not yet checked candidate
        /// until <paramref name="slots"/> candidates passed. Failing candidates are discarded (logged, listed as
        /// <c>RejectedByExactGate</c>) and replaced by the next unchecked one.
        /// </summary>
        public static ExactGateFill FillWithExactGate(IEnumerable<V3EvalRow> ordered, int slots, Func<V3EvalRow, XCrossFastGateReport> gate,
            Action<string> log, ISet<string>? alreadyChecked = null, string tag = "v3", int maxChecks = MaxExactGateChecksPerRound)
        {
            var acc = new List<V3EvalRow>();
            var rej = new List<Dictionary<string, object?>>();
            var gates = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            var seen = new HashSet<string>(alreadyChecked ?? new HashSet<string>(), StringComparer.Ordinal);
            int checks = 0, cap = Math.Max(1, maxChecks);
            foreach (V3EvalRow r in ordered)
            {
                if (acc.Count >= slots) break;
                if (seen.Contains(r.Id)) continue;
                if (checks >= cap)
                {
                    log($"[{tag}] exact gate: check cap {cap} reached ({acc.Count}/{slots} accepted) — backfill stopped.");
                    break;
                }
                seen.Add(r.Id);
                checks++;
                log(Inv($"[{tag}] [exact {checks}/{cap}] checking {r.Id} ({r.Family}, accepted {acc.Count}/{slots}) …"));
                var gsw = Stopwatch.StartNew();
                XCrossFastGateReport? g = null;
                string? err = null;
                try { g = gate(r); } catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
                Dictionary<string, object?> gs = g != null ? GateSummary(g, gsw.Elapsed.TotalSeconds) : new() { ["Error"] = err };
                gates[r.Id] = gs;
                if (g is { PassesHardGates: true })
                {
                    acc.Add(r);
                    log(Inv($"[{tag}] exact gate {r.Id}: PASS (wall {g.MeasuredMinWallMm:F2} mm, overhang {g.CoreMaxOverhangDeg:F1}°, {gsw.Elapsed.TotalSeconds:F0} s)"));
                }
                else
                {
                    string why = g == null ? err ?? "error" : Inv($"leaks {g.HotColdLeakVoxels}, wall {g.MeasuredMinWallMm:F2} mm, lamellae-in-joint {g.JointHasLamellae}, floating {g.CoreFloatingStarts}, overhang {g.CoreMaxOverhangDeg:F1}°, envelope {g.FitsPrinterEnvelope}");
                    log($"[{tag}] exact gate {r.Id}: FAIL → rejected and replaced by the next unchecked candidate ({why})");
                    rej.Add(new Dictionary<string, object?> { ["Id"] = r.Id, ["Family"] = r.Family, ["Fitness"] = r.Fitness, ["Reason"] = why, ["ExactGate"] = gs });
                }
            }
            if (acc.Count < slots) log($"[{tag}] exact gate: only {acc.Count}/{slots} slots could be filled with printable candidates.");
            return new ExactGateFill(acc, rej, gates, seen);
        }

        private static bool SameParameters(IReadOnlyDictionary<string, double> a, IReadOnlyDictionary<string, double> b)
            => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out double v) && Math.Abs(v - kv.Value) <= 1e-4 * Math.Max(1.0, Math.Abs(v)));

        // ============================================================================================================= metrics

        /// <summary>Best row: feasible first, then fitness.</summary>
        public static V3EvalRow? BestRow(IEnumerable<V3EvalRow> rows)
            => rows.Where(r => r.Usable).OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).FirstOrDefault();

        /// <summary>Non-dominated rows (maximise RecoveredHeatW and HR); feasible rows only when any exist.</summary>
        public static List<V3EvalRow> ParetoFront(IEnumerable<V3EvalRow> rows, out bool feasibleOnly)
        {
            List<V3EvalRow> pool = rows.Where(r => r.Usable).ToList();
            feasibleOnly = pool.Any(r => r.Feasible);
            if (feasibleOnly) pool = pool.Where(r => r.Feasible).ToList();
            return pool.Where(a => !pool.Any(b => !ReferenceEquals(a, b) && b.RecoveredHeatW >= a.RecoveredHeatW && b.HeatRecovery >= a.HeatRecovery
                                                  && (b.RecoveredHeatW > a.RecoveredHeatW || b.HeatRecovery > a.HeatRecovery)))
                .OrderByDescending(r => r.RecoveredHeatW).ToList();
        }

        /// <summary>2D hypervolume (maximise Q [W] and HR [−], reference (0, 0)) of the FEASIBLE rows [W].</summary>
        public static double Hypervolume(IEnumerable<V3EvalRow> rows)
        {
            List<(double Q, double H)> pts = rows.Where(r => r.Usable && r.Feasible && r.RecoveredHeatW > 0 && r.HeatRecovery > 0)
                .Select(r => (r.RecoveredHeatW, r.HeatRecovery)).OrderByDescending(p => p.RecoveredHeatW).ToList();
            double hv = 0, hMax = 0;
            foreach ((double q, double h) in pts)
                if (h > hMax) { hv += q * (h - hMax); hMax = h; }
            return hv;
        }

        /// <summary>Best-so-far fitness after every evaluation.</summary>
        public static double[] BestSoFar(IReadOnlyList<V3EvalRow> rows)
        {
            var o = new double[rows.Count];
            double b = double.NegativeInfinity;
            for (int i = 0; i < rows.Count; i++) { if (rows[i].Usable) b = Math.Max(b, rows[i].Fitness); o[i] = double.IsFinite(b) ? b : double.NaN; }
            return o;
        }

        /// <summary>Plan §8 stop: after ≥ <paramref name="minEvals"/>, stop when HV (or best fitness) improved by &lt; 1 % over the last <paramref name="window"/> evaluations.</summary>
        public static bool ImprovementBelowThreshold(IReadOnlyList<V3EvalRow> rows, int minEvals = RoundBMinEvaluations, int window = RoundBStopWindow, double rel = RoundBStopRelImprovement)
        {
            if (rows.Count < Math.Max(minEvals, window + 1)) return false;
            List<V3EvalRow> before = rows.Take(rows.Count - window).ToList();
            double hvNow = Hypervolume(rows), hvBefore = Hypervolume(before);
            if (hvNow > 0) return (hvNow - hvBefore) / Math.Max(hvBefore, 1e-9) < rel;
            double fNow = rows.Where(r => r.Usable).Select(r => (double)r.Fitness).DefaultIfEmpty(double.NaN).Max();
            double fBefore = before.Where(r => r.Usable).Select(r => (double)r.Fitness).DefaultIfEmpty(double.NaN).Max();
            return double.IsFinite(fNow) && double.IsFinite(fBefore) && (fNow - fBefore) / Math.Max(Math.Abs(fBefore), 1e-9) < rel;
        }

        // ============================================================================================================= round A

        public static void RunRoundA(string repoRoot, Action<string>? log = null) => RunRoundA(repoRoot, new V3OptimizerOptions(), log);

        /// <summary>
        /// Phase 3 / round A: Bayes (ParEGO) per family (seed 0 = start form / V2 winner), equal-size random baseline,
        /// optimiser-vs-random proof, DiverseTopK selection (top 10 + 2 outsiders), exact 0.5 mm gates on the 12,
        /// sketch-check pack (top 6) and <c>round_a_summary.json</c>.
        /// </summary>
        public static Dictionary<string, object?> RunRoundA(string repoRoot, V3OptimizerOptions o, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            string outDir = o.OutputDirectory ?? Phase3Dir(repoRoot);
            Directory.CreateDirectory(outDir);
            Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> eval = o.Evaluator ?? MacroEvaluator(repoRoot, o.GateVoxelMm);
            List<V3FamilySetup> setups = LoadRoundASetups(repoRoot).Where(s => o.Families == null || o.Families.Contains(s.Family)).ToList();
            var sw = Stopwatch.StartNew();

            // 1) Bayes per family (resumable; saved after every family / batch)
            var opt = new Dictionary<string, V3OptimizationRun>(StringComparer.Ordinal);
            foreach (V3FamilySetup s in setups)
            {
                (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
                opt[s.Family] = RunFamilyOptimization(pc, sim, s, "Bayes", o.EvaluationsPerFamily, o.BatchSize, o.RandomSeed,
                    Path.Combine(outDir, $"round_a_{s.Family}.json"), Path.Combine(outDir, "work", s.Family), eval, log,
                    iterationOneAnchors: o.HighNtuStarts ? HighNtuAnchors(s) : null, softHrThreshold: o.SoftHrThreshold);
            }

            // 2) random baseline of equal size (same space, same solver)
            string randJson = Path.Combine(outDir, "random_baseline.json");
            Dictionary<string, V3OptimizationRun> rand = LoadRunMap(randJson);
            foreach (V3FamilySetup s in setups)
            {
                (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
                rand.TryGetValue(s.Family, out V3OptimizationRun? prior);
                rand[s.Family] = RunRandomBaseline(pc, sim, s, o.EvaluationsPerFamily, o.RandomSeed, prior, eval, log,
                    r => { rand[s.Family] = r; SaveJson(randJson, rand); });
                SaveJson(randJson, rand);
            }

            // 3) optimiser vs. random
            var cmp = CompareToRandom(opt, rand);
            SaveJson(Path.Combine(outDir, "optimizer_vs_random.json"), cmp);
            log($"[v3-A] optimizer vs random: {cmp["Verdict"]}");

            // 4) selection: DiverseTopK (top 10) + 2 outsiders over all families
            List<V3EvalRow> all = opt.Values.SelectMany(r => r.Rows).Where(r => r.Usable).ToList();
            (List<V3EvalRow> top, List<V3EvalRow> outsiders, List<Dictionary<string, object?>> rejected, Dictionary<string, Dictionary<string, object?>> gates)
                = SelectWithExactGate(all, o, ExactGateOf(o), log);
            var selection = new List<Dictionary<string, object?>>();
            int rank = 0;
            foreach (V3EvalRow r in top.Concat(outsiders))
            {
                rank++;
                var entry = new Dictionary<string, object?>
                {
                    ["Rank"] = rank, ["Role"] = rank <= top.Count ? "TopK" : "Outsider", ["Id"] = r.Id, ["Family"] = r.Family, ["Fitness"] = r.Fitness,
                    ["Feasible"] = r.Feasible, ["RecoveredHeatW"] = r.RecoveredHeatW, ["Cht_HeatRecovery"] = r.HeatRecovery, ["PressureDropPa"] = r.PressureDropPa,
                    ["Seed"] = r.Seed, ["Parameters"] = r.Parameters,
                    ["Shape"] = r.Metrics.Where(kv => kv.Key.StartsWith("Shape_", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value)
                };
                if (gates.TryGetValue(r.Id, out var gs)) entry["ExactGate"] = gs;
                selection.Add(entry);
            }
            SaveJson(Path.Combine(outDir, "round_a_selection.json"), new { GeneratedUtc = Now(), Strategy = "DiverseTopK(Shape_, w=0.5) + max-min-distance outsiders; exact 0.5 mm gate failures replaced by the next unchecked candidate", Candidates = selection, RejectedByExactGate = rejected });

            // 5) sketch-check pack (top 6; if fewer than SketchCount passed strict exact gate, also render top Pareto/diverse designs for visual review)
            var sketches = new List<string>();
            if (o.RenderSketches)
            {
                string skDir = Path.Combine(outDir, "sketch_check");
                Directory.CreateDirectory(skDir);
                var sketchPool = new List<V3EvalRow>(top.Take(o.SketchCount));
                if (sketchPool.Count < o.SketchCount)
                {
                    var seenSk = new HashSet<string>(sketchPool.Select(r => r.Id), StringComparer.Ordinal);
                    // pick top Pareto feasible + best per remaining family so every competing topology is visually inspected
                    IEnumerable<V3EvalRow> extra = ParetoFront(all, out _).Take(3)
                        .Concat(setups.Select(s => BestRow(opt[s.Family].Rows)).Where(r => r != null).Cast<V3EvalRow>())
                        .Concat(SelectDiverse(all, o.SketchCount * 2, 0).Top);
                    foreach (V3EvalRow r in extra)
                    {
                        if (sketchPool.Count >= o.SketchCount) break;
                        if (seenSk.Add(r.Id)) sketchPool.Add(r);
                    }
                }
                foreach (V3EvalRow r in sketchPool)
                {
                    try { sketches.AddRange(RenderSketch(r, skDir)); log($"[v3-A] sketch {r.Id} rendered."); }
                    catch (Exception ex) { log($"[v3-A] sketch {r.Id} failed: {ex.Message}"); }
                }
            }

            // 6) summary
            List<V3EvalRow> front = ParetoFront(all, out bool feasFront);
            List<Dictionary<string, object?>> famRank = setups.Select(s => FamilyStats(s.Family, opt[s.Family])).ToList();
            List<string> top3 = famRank
                .OrderByDescending(f => (double)f["Hypervolume"]!)
                .ThenByDescending(f => (double)f["BestFeasibleRecoveredHeatW"]!)
                .ThenByDescending(f => (double)f["BestFitness"]!)
                .Take(3).Select(f => (string)f["Family"]!).ToList();
            var summary = new Dictionary<string, object?>
            {
                ["GeneratedUtc"] = Now(),
                ["Phase"] = "v3_phase3_round_a",
                ["EvaluationsPerFamily"] = o.EvaluationsPerFamily,
                ["Algorithm"] = opt.Values.Select(r => r.Algorithm).Distinct().ToList(),
                ["Families"] = famRank,
                ["ParetoFront"] = front.Select(Brief).ToList(),
                ["ParetoFeasibleOnly"] = feasFront,
                ["Convergence"] = opt.ToDictionary(kv => kv.Key, kv => new { Optimizer = BestSoFar(kv.Value.Rows), Random = rand.TryGetValue(kv.Key, out var rr) ? BestSoFar(rr.Rows) : Array.Empty<double>() }),
                ["OptimizerVsRandom"] = cmp,
                ["Selection"] = selection.Select(e => new { Id = e["Id"], Role = e["Role"], Family = e["Family"] }).ToList(),
                ["RejectedByExactGate"] = rejected,
                ["StallZoneFraction"] = StallZoneFraction(opt.Values.SelectMany(r => r.Rows)),
                ["StallZoneFractionByFamily"] = opt.ToDictionary(kv => kv.Key, kv => kv.Value.StallZoneFraction),
                ["ReplayHitCount"] = opt.Values.Sum(r => r.ReplayHitCount),
                ["ReplayMissCount"] = opt.Values.Sum(r => r.ReplayMissCount),
                ["HighNtuAnchors"] = opt.ToDictionary(kv => kv.Key, kv => kv.Value.HighNtuAnchors),
                ["SoftHrThresholdUsed"] = opt.Where(kv => kv.Value.SoftHrThresholdUsed.HasValue).ToDictionary(kv => kv.Key, kv => kv.Value.SoftHrThresholdUsed),
                ["OfficialHrGate"] = OfficialHrGate(LoadConfigs(repoRoot).Project),
                ["SketchCheck"] = sketches.Select(Path.GetFileName).ToList(),
                ["TopFamiliesForRoundB"] = top3,
                ["RuntimeSec"] = sw.Elapsed.TotalSeconds
            };
            SaveJson(Path.Combine(outDir, "round_a_summary.json"), summary);
            log($"[v3-A] summary written; top-3 families for round B: {string.Join(", ", top3)} ({sw.Elapsed.TotalMinutes:F1} min).");
            return summary;
        }

        /// <summary>Optimiser vs. equal-size random baseline per family: hypervolume, best fitness, feasible count.</summary>
        public static Dictionary<string, object?> CompareToRandom(IReadOnlyDictionary<string, V3OptimizationRun> opt, IReadOnlyDictionary<string, V3OptimizationRun> rand)
        {
            var fams = new List<Dictionary<string, object?>>();
            int better = 0, n = 0;
            foreach ((string fam, V3OptimizationRun o) in opt)
            {
                if (!rand.TryGetValue(fam, out V3OptimizationRun? r)) continue;
                n++;
                double hvO = Hypervolume(o.Rows), hvR = Hypervolume(r.Rows);
                double fO = BestRow(o.Rows)?.Fitness ?? double.NaN, fR = BestRow(r.Rows)?.Fitness ?? double.NaN;
                int feasO = o.Rows.Count(x => x.Feasible), feasR = r.Rows.Count(x => x.Feasible);
                bool b = (hvO > hvR + 1e-9) || (Math.Abs(hvO - hvR) <= 1e-9 && fO >= fR - 1e-6);
                if (b) better++;
                fams.Add(new Dictionary<string, object?>
                {
                    ["Family"] = fam, ["Evaluations"] = o.Rows.Count, ["RandomEvaluations"] = r.Rows.Count,
                    ["HypervolumeOptimizer"] = hvO, ["HypervolumeRandom"] = hvR,
                    ["BestFitnessOptimizer"] = fO, ["BestFitnessRandom"] = fR,
                    ["FeasibleOptimizer"] = feasO, ["FeasibleRandom"] = feasR,
                    ["OptimizerBetterOrEqual"] = b
                });
            }
            double hvAllO = Hypervolume(opt.Values.SelectMany(x => x.Rows)), hvAllR = Hypervolume(rand.Values.SelectMany(x => x.Rows));
            double bestO = BestRow(opt.Values.SelectMany(x => x.Rows))?.Fitness ?? double.NaN, bestR = BestRow(rand.Values.SelectMany(x => x.Rows))?.Fitness ?? double.NaN;
            bool overall = hvAllO > hvAllR + 1e-9 || (Math.Abs(hvAllO - hvAllR) <= 1e-9 && bestO >= bestR - 1e-6);
            return new Dictionary<string, object?>
            {
                ["Families"] = fams,
                ["FamiliesOptimizerBetterOrEqual"] = better,
                ["FamilyCount"] = n,
                ["HypervolumeOptimizerAll"] = hvAllO,
                ["HypervolumeRandomAll"] = hvAllR,
                ["BestFitnessOptimizerAll"] = bestO,
                ["BestFitnessRandomAll"] = bestR,
                ["OptimizerBetterOrEqualOverall"] = overall,
                ["Verdict"] = overall ? $"PASS: optimiser ≥ random (HV {hvAllO:G4} vs {hvAllR:G4}; {better}/{n} families)" : $"FAIL: random beats optimiser (HV {hvAllO:G4} vs {hvAllR:G4}; {better}/{n} families)"
            };
        }

        /// <summary>FluidForge <c>DiverseTopK</c> on <c>Shape_*</c> + max-min-distance outsiders from the rest (fitness ≥ median).</summary>
        public static (List<V3EvalRow> Top, List<V3EvalRow> Outsiders) SelectDiverse(IReadOnlyList<V3EvalRow> rows, int k, int outsiders)
        {
            Dictionary<string, V3EvalRow> byId = rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            List<CandidateRecord> pool = byId.Values.Select(r => new CandidateRecord
            {
                CandidateId = r.Id, SourceStepId = "rA_" + r.Family, Iteration = r.Iteration, Variant = r.Variant, Fitness = r.Fitness, Feasible = r.Feasible,
                Parameters = r.Parameters.ToDictionary(kv => kv.Key, kv => (float)kv.Value, StringComparer.Ordinal),
                Metrics = new Dictionary<string, float>(r.Metrics, StringComparer.Ordinal)
            }).ToList();
            var step = new WorkflowStepConfig { Id = "rA_select_diverse", Type = WorkflowStepType.Select, Strategy = "DiverseTopK", Count = k, DiversityWeight = 0.5f, DiversityFeaturePrefix = "Shape_", FeasibleOnly = false };
            List<V3EvalRow> top = CandidateSelector.Select(pool, step).Select(c => byId[c.CandidateId]).ToList();
            return (top, PickOutsiders(rows, top, outsiders, null));
        }

        /// <summary>Max-min-distance (Shape_) outsiders from the rows not in <paramref name="top"/> with fitness ≥ median.</summary>
        public static List<V3EvalRow> PickOutsiders(IReadOnlyList<V3EvalRow> rows, IReadOnlyList<V3EvalRow> top, int outsiders, ISet<string>? exclude)
        {
            Dictionary<string, V3EvalRow> byId = rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            string[] keys = rows.SelectMany(r => r.Metrics.Keys).Where(x => x.StartsWith("Shape_", StringComparison.Ordinal)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            double[] Vec(V3EvalRow r) => keys.Select(x => r.Metrics.TryGetValue(x, out float v) && float.IsFinite(v) ? v : 0.0).ToArray();
            double[] lo = keys.Select((_, i) => byId.Values.Min(r => Vec(r)[i])).ToArray(), hi = keys.Select((_, i) => byId.Values.Max(r => Vec(r)[i])).ToArray();
            double[] Norm(V3EvalRow r) { double[] v = Vec(r); for (int i = 0; i < v.Length; i++) v[i] = hi[i] > lo[i] ? (v[i] - lo[i]) / (hi[i] - lo[i]) : 0; return v; }
            static double Dist(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += (a[i] - b[i]) * (a[i] - b[i]); return Math.Sqrt(s); }

            double median = byId.Values.Select(r => (double)r.Fitness).OrderBy(x => x).ElementAtOrDefault(byId.Count / 2);
            var chosen = top.Select(Norm).ToList();
            var outs = new List<V3EvalRow>();
            var topIds = new HashSet<string>(top.Select(r => r.Id), StringComparer.Ordinal);
            var rest = byId.Values.Where(r => !topIds.Contains(r.Id) && !(exclude?.Contains(r.Id) ?? false) && r.Fitness >= median).ToList();
            for (int i = 0; i < outsiders && rest.Count > 0; i++)
            {
                V3EvalRow pick = rest.OrderByDescending(r => chosen.Count == 0 ? 0 : chosen.Min(c => Dist(c, Norm(r)))).ThenByDescending(r => r.Fitness).First();
                outs.Add(pick); chosen.Add(Norm(pick)); rest.Remove(pick);
            }
            return outs;
        }

        /// <summary>Exact 0.5 mm gate of a row (option override or the real gate with the intertwined default hull).</summary>
        public static Func<V3EvalRow, XCrossFastGateReport> ExactGateOf(V3OptimizerOptions o)
        {
            Func<SealNoseVariantSpec, XCrossFastGateReport> g = o.ExactGateEvaluator
                ?? (spec => SealNoseMacroSolver.EvaluateExactGates(spec, SealNoseMacroSolver.DefaultHull(), o.ExactGateVoxelMm));
            return r => g(ToSpec(r));
        }

        /// <summary>
        /// Round-A selection: DiverseTopK (k) + outsiders; with <see cref="V3OptimizerOptions.RunExactGates"/> every slot is
        /// filled only with candidates that passed the exact 0.5 mm gate — failures are rejected and replaced by the next
        /// unchecked candidate of the DiverseTopK order (resp. the next outsider).
        /// </summary>
        public static (List<V3EvalRow> Top, List<V3EvalRow> Outsiders, List<Dictionary<string, object?>> Rejected, Dictionary<string, Dictionary<string, object?>> Gates)
            SelectWithExactGate(IReadOnlyList<V3EvalRow> all, V3OptimizerOptions o, Func<V3EvalRow, XCrossFastGateReport> gate, Action<string> log)
        {
            if (!o.RunExactGates)
            {
                (List<V3EvalRow> t, List<V3EvalRow> ou) = SelectDiverse(all, o.SelectTopK, o.Outsiders);
                return (t, ou, new(), new(StringComparer.Ordinal));
            }
            List<V3EvalRow> feasPool = all.Where(r => r.Feasible).ToList();
            List<V3EvalRow> infeasPool = all.Where(r => !r.Feasible).ToList();
            List<V3EvalRow> ordered = (feasPool.Count > 0 ? SelectDiverse(feasPool, feasPool.Count, 0).Top : new List<V3EvalRow>())
                .Concat(infeasPool.Count > 0 ? SelectDiverse(infeasPool, infeasPool.Count, 0).Top : Enumerable.Empty<V3EvalRow>())
                .ToList();
            ExactGateFill topFill = FillWithExactGate(ordered, o.SelectTopK, gate, log, null, "v3-A");
            var rejected = new List<Dictionary<string, object?>>(topFill.Rejected);
            var gates = new Dictionary<string, Dictionary<string, object?>>(topFill.Gates, StringComparer.Ordinal);
            var checkedIds = new HashSet<string>(topFill.Checked, StringComparer.Ordinal);
            var outs = new List<V3EvalRow>();
            while (outs.Count < o.Outsiders)
            {
                List<V3EvalRow> cand = PickOutsiders(all, topFill.Accepted.Concat(outs).ToList(), o.Outsiders - outs.Count, checkedIds);
                int budget = MaxExactGateChecksPerRound - gates.Count; // one cap for the whole round (Top-K + outsiders)
                if (cand.Count == 0 || budget <= 0) break;
                ExactGateFill f = FillWithExactGate(cand, o.Outsiders - outs.Count, gate, log, checkedIds, "v3-A", budget);
                if (f.Gates.Count == 0) break;
                outs.AddRange(f.Accepted);
                rejected.AddRange(f.Rejected);
                foreach (var kv in f.Gates) gates[kv.Key] = kv.Value;
                checkedIds.UnionWith(f.Checked);
            }
            foreach (var rj in rejected) rj["Role"] = topFill.Rejected.Contains(rj) ? "TopK" : "Outsider";
            return (topFill.Accepted, outs, rejected, gates);
        }

        private static Dictionary<string, object?> FamilyStats(string fam, V3OptimizationRun run)
        {
            V3EvalRow? b = BestRow(run.Rows);
            V3EvalRow? bf = run.Rows.Where(r => r.Feasible && r.Usable).OrderByDescending(r => r.RecoveredHeatW).FirstOrDefault();
            return new Dictionary<string, object?>
            {
                ["Family"] = fam, ["Algorithm"] = run.Algorithm, ["FallbackUsed"] = run.FallbackUsed, ["Evaluations"] = run.Rows.Count,
                ["Feasible"] = run.Rows.Count(r => r.Feasible), ["Failed"] = run.Rows.Count(r => r.Failed),
                ["Hypervolume"] = Hypervolume(run.Rows), ["BestFitness"] = (double)(b?.Fitness ?? float.MinValue),
                ["BestFeasibleRecoveredHeatW"] = bf?.RecoveredHeatW ?? 0.0, ["Best"] = b == null ? null : Brief(b)
            };
        }

        private static object Brief(V3EvalRow r) => new
        {
            r.Id, r.Family, r.Source, r.Feasible, r.Fitness, r.RecoveredHeatW, Cht_HeatRecovery = r.HeatRecovery, r.PressureDropPa
        };

        private static Dictionary<string, object?> GateSummary(XCrossFastGateReport g, double sec) => new()
        {
            ["VoxelMm"] = g.VoxelMm, ["Hull"] = g.HullName, ["PassesHardGates"] = g.PassesHardGates, ["HotColdLeakVoxels"] = g.HotColdLeakVoxels,
            ["MeasuredMinWallMm"] = g.MeasuredMinWallMm, ["JointHasLamellae"] = g.JointHasLamellae, ["CoreFloatingStarts"] = g.CoreFloatingStarts,
            ["CoreMaxOverhangDeg"] = g.CoreMaxOverhangDeg, ["CoreOverhangVoxels"] = g.CoreOverhangVoxels, ["FitsPrinterEnvelope"] = g.FitsPrinterEnvelope,
            ["WarmPocketVolumeMm3"] = g.WarmPocketVolumeMm3, ["RuntimeSec"] = sec
        };

        private static SealNoseVariantSpec ToSpec(V3EvalRow r)
        {
            string gen = r.Parameters.Keys.Any(k => k.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal) || k.StartsWith(SealNoseV3Families.BiasPrefix, StringComparison.Ordinal))
                ? r.Family + SealNoseV3Families.SpatialSuffix : r.Family;
            return new SealNoseVariantSpec { Family = gen, Seed = r.Seed, Parameters = new Dictionary<string, double>(r.Parameters, StringComparer.Ordinal), Iteration = r.Iteration, Variant = r.Variant };
        }

        // ============================================================================================================= sketches

        /// <summary><c>&lt;id&gt;_section_y0.png</c> (y = 0 longitudinal | z = 0 cross-section) and <c>&lt;id&gt;_iso.png</c> (intertwined hull).</summary>
        public static List<string> RenderSketch(V3EvalRow r, string dir, float mmPerPx = 0.4f)
        {
            SealNoseVariantSpec spec = ToSpec(r);
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(spec.Parameters).Clamped();
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(spec.Family, spec.Parameters, spec.Seed);
            XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, core, SealNoseMacroSolver.DefaultHull());
            string sec = Path.Combine(dir, $"{r.Id}_section_y0.png"), iso = Path.Combine(dir, $"{r.Id}_iso.png");
            RenderSectionPanels(a, sec, mmPerPx);
            SealNoseStlRenderer.RenderSdf(a.FullSolid, a.BoundsMin, a.BoundsMax, iso, SealNoseStlRenderer.SolidColor,
                new RenderOptions { Width = 1400, Height = 900, SdfResolutionScale = 0.35f, SdfMaxSteps = 150 });
            return new List<string> { sec, iso };
        }

        private static readonly Vector3 CHot = new(0.95f, 0.55f, 0.28f), CCold = new(0.55f, 0.80f, 0.97f), CSolid = new(0.30f, 0.32f, 0.36f), CBack = new(0.97f, 0.97f, 0.98f), CLine = new(0.6f, 0.2f, 0.2f);

        /// <summary>y = 0 longitudinal section | z = 0 cross-section (warm orange, cold cyan, solid grey, joint planes dashed).</summary>
        public static void RenderSectionPanels(XCrossAssemblySdfs a, string png, float mmPerPx)
        {
            Vector3 bmin = a.BoundsMin - new Vector3(6f), bmax = a.BoundsMax + new Vector3(6f);
            int w1 = (int)((bmax.X - bmin.X) / mmPerPx), h = (int)((bmax.Z - bmin.Z) / mmPerPx);
            int w2 = w1, h2 = Math.Min(h, (int)((bmax.Y - bmin.Y) / mmPerPx));
            int gap = 40, w = w1 + gap + w2;
            var px = new Vector3[w * h];
            Array.Fill(px, CBack);
            float hc = a.Params.HalfCoreMm;
            int y0 = (h - h2) / 2;
            Parallel.For(0, h, j =>
            {
                float z = bmax.Z - (j + 0.5f) * mmPerPx;
                for (int i = 0; i < w1; i++)
                {
                    var q = new Vector3(bmin.X + (i + 0.5f) * mmPerPx, 0f, z);
                    XCrossSample s = a.Field.EvaluateAll(q);
                    Vector3 c = s.Hot < 0f ? CHot : s.Cold < 0f ? CCold : a.FullSolid(q) < 0f ? CSolid : CBack;
                    if (c == CBack && MathF.Abs(MathF.Abs(z) - hc) < 0.6f * mmPerPx + 0.2f && ((int)(q.X / 4f) & 1) == 0) c = CLine;
                    px[j * w + i] = c;
                }
                int jj = j - y0;
                if (jj < 0 || jj >= h2) return;
                float y = bmax.Y - (jj + 0.5f) * mmPerPx;
                for (int i = 0; i < w2; i++)
                {
                    var q = new Vector3(bmin.X + (i + 0.5f) * mmPerPx, y, 0f);
                    XCrossSample s = a.Field.EvaluateAll(q);
                    px[j * w + w1 + gap + i] = s.Hot < 0f ? CHot : s.Cold < 0f ? CCold : a.FullSolid(q) < 0f ? CSolid : CBack;
                }
            });
            SealNoseStlRenderer.WritePng(png, px, w, h);
        }

        // ============================================================================================================= round B

        public static void RunRoundB(string repoRoot, Action<string>? log = null) => RunRoundB(repoRoot, new V3OptimizerOptions { EvaluationsPerFamily = RoundBEvaluationsPerFamily, BatchSize = RoundBCheckpointEvery }, log);

        /// <summary>Top-3 families of round A (summary, else best HV of the round-A files, else the first three).</summary>
        public static List<string> TopFamiliesFromRoundA(string phase3Dir)
        {
            string sum = Path.Combine(phase3Dir, "round_a_summary.json");
            if (File.Exists(sum))
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(sum));
                if (d.RootElement.TryGetProperty("TopFamiliesForRoundB", out JsonElement t))
                {
                    List<string> l = t.EnumerateArray().Select(e => e.GetString()!).Where(SealNoseV3Families.IsFamily).ToList();
                    if (l.Count > 0) return l;
                }
            }
            var runs = SealNoseV3Families.AllFamilies.Select(f => (f, LoadRun(Path.Combine(phase3Dir, $"round_a_{f}.json")))).Where(x => x.Item2 != null).ToList();
            if (runs.Count > 0)
                return runs.OrderByDescending(x => Hypervolume(x.Item2!.Rows)).ThenByDescending(x => BestRow(x.Item2!.Rows)?.Fitness ?? float.MinValue).Take(3).Select(x => x.f).ToList();
            return SealNoseV3Families.AllFamilies.Take(3).ToList();
        }

        /// <summary>
        /// Round-B search space of a family: round-A bounds (free_lattice: all 12 modes ±1), the best round-A point as
        /// start, free non-symmetric ducts (<c>SymmetricDucts = 0</c>, four free CrossShape offsets) and the local
        /// freedom (<c>Warp_*</c> 3×2×4 cell density, <c>Bias_*</c> local warm/cold ratio) of the <c>_spatial</c> alias.
        /// </summary>
        public static V3FamilySetup RoundBSetup(V3FamilySetup a, IReadOnlyDictionary<string, double>? bestRoundA)
        {
            var b = new Dictionary<string, float>(a.BaseParameters, StringComparer.Ordinal);
            var bounds = new Dictionary<string, (float, float)>(a.Bounds, StringComparer.Ordinal);
            if (bestRoundA != null) foreach (var kv in bestRoundA) if (b.ContainsKey(kv.Key)) b[kv.Key] = (float)kv.Value;
            if (a.Family == SealNoseV3Families.FreeLattice)
                for (int m = 0; m < SealNoseV3Families.FreeLatticeModes; m++) bounds[$"L{m:00}"] = (-1f, 1f);
            // physically printable / balanced large form: cap waist and depth (overhang, bed, deflection)
            void CapMax(string k, float cap)
            {
                if (!bounds.TryGetValue(k, out var bb)) return;
                float hi = Math.Min(bb.Item2, cap), lo = Math.Min(bb.Item1, hi);
                bounds[k] = (lo, hi);
                if (b.TryGetValue(k, out float v)) b[k] = Math.Clamp(v, lo, hi);
            }
            CapMax(nameof(XCrossParams.WaistWidthMm), RoundBMaxWaistMm);
            CapMax(nameof(XCrossParams.DepthMidMm), RoundBMaxDepthMm);
            XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(b.ToDictionary(kv => kv.Key, kv => (double)kv.Value));
            foreach (XCrossParamInfo i in XCrossParams.DescribeParameters().Where(i => i.Name.StartsWith("CrossShape", StringComparison.Ordinal)))
            {
                bounds[i.Name] = (-RoundBCrossShapeMm, RoundBCrossShapeMm);
                float start = i.Name switch
                {
                    nameof(XCrossParams.CrossShapeColdBot) => xp.EffColdBot, // start continuous with the symmetric ducts
                    nameof(XCrossParams.CrossShapeColdTop) => xp.EffColdTop,
                    nameof(XCrossParams.CrossShapeHotTop) => xp.CrossShapeHotTop,
                    _ => xp.CrossShapeHotBot
                };
                b[i.Name] = Math.Clamp(start, -RoundBCrossShapeMm, RoundBCrossShapeMm);
            }
            b[nameof(XCrossParams.SymmetricDucts)] = 0f;
            bounds[nameof(XCrossParams.SymmetricDucts)] = (0f, 0f);
            foreach (TwoFluidParameterSpec s in SealNoseV3Families.DescribeSpatialFreedomParameters())
            {
                (float lo, float hi) = s.Name.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal) ? (RoundBWarpMin, RoundBWarpMax)
                    : s.Name.StartsWith(SealNoseV3Families.BiasPrefix, StringComparison.Ordinal) ? (-RoundBBiasMm, RoundBBiasMm)
                    : ((float)s.Min, (float)s.Max);
                b[s.Name] = Math.Clamp((float)s.Default, lo, hi);
                bounds[s.Name] = (lo, hi);
            }
            return new V3FamilySetup(a.Family, a.Family + SealNoseV3Families.SpatialSuffix, b, bounds);
        }

        /// <summary>Round-B limits (Phase-4a lesson: ±25 mm CrossShape / ±1.5 mm Bias / 0.5–2.0 Warp gave 0/600 feasible).</summary>
        public const float RoundBCrossShapeMm = 8f, RoundBMaxWaistMm = 180f, RoundBMaxDepthMm = 172f;
        public const float RoundBWarpMin = 0.75f, RoundBWarpMax = 1.35f, RoundBBiasMm = 0.35f;

        /// <summary>
        /// Up to <paramref name="maxAnchors"/> diverse iteration-1 seeds for round B from <paramref name="roundARows"/>: Pareto
        /// front spread (max Q, max HR, evenly spaced in between), then feasible-first by fitness (dedup by Id), plus up to two
        /// gentle spatial variants of the top-1 champion. Every seed is a COMPLETE, clamped vector over all active round-B
        /// keys (Max &gt; Min) so no random Warp_/Bias_/CrossShape value from the optimiser's LHS spoils it.
        /// </summary>
        public static List<Dictionary<string, float>> RoundBAnchors(V3FamilySetup roundBSetup, IEnumerable<V3EvalRow>? roundARows, int maxAnchors = 6)
        {
            ArgumentNullException.ThrowIfNull(roundBSetup);
            var list = new List<Dictionary<string, float>>();
            if (roundARows == null || maxAnchors <= 0) return list;
            List<V3EvalRow> usable = roundARows.Where(r => r != null && r.Usable).GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
            if (usable.Count == 0) return list;

            var picked = new List<V3EvalRow>();
            void Add(V3EvalRow r) { if (picked.Count < maxAnchors && !picked.Any(x => x.Id == r.Id)) picked.Add(r); }
            List<V3EvalRow> front = ParetoFront(usable, out _); // sorted by Q desc
            if (front.Count > 0)
            {
                Add(front[0]);                                               // max Q
                Add(front.OrderByDescending(r => r.HeatRecovery).First());  // max HR
                int inner = Math.Min(maxAnchors - picked.Count, front.Count - 2);
                for (int i = 1; i <= inner; i++) Add(front[(int)Math.Round(i * (front.Count - 1) / (double)(inner + 1))]);
            }
            foreach (V3EvalRow r in usable.OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness)) Add(r);

            var active = roundBSetup.Bounds.Where(kv => kv.Value.Max > kv.Value.Min).Select(kv => kv.Key).ToList();
            Dictionary<string, float> Build(V3EvalRow r)
            {
                var d = new Dictionary<string, float>(StringComparer.Ordinal);
                XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(r.Parameters);
                foreach (string k in active)
                {
                    float v = roundBSetup.BaseParameters.TryGetValue(k, out float bv) ? bv
                        : k.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal) ? 1f : 0f;
                    if (k.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal)) v = 1f;       // neutral local freedom
                    else if (k.StartsWith(SealNoseV3Families.BiasPrefix, StringComparison.Ordinal)) v = 0f;
                    else if (k.StartsWith("CrossShape", StringComparison.Ordinal)) v = 0f;
                    if (r.Parameters.TryGetValue(k, out double pv) && double.IsFinite(pv)) v = (float)pv;
                    if (k == nameof(XCrossParams.CrossShapeColdBot) && !r.Parameters.ContainsKey(k)) v = xp.EffColdBot;
                    if (k == nameof(XCrossParams.CrossShapeColdTop) && !r.Parameters.ContainsKey(k)) v = xp.EffColdTop;
                    if (k == nameof(XCrossParams.CrossShapeHotTop) && !r.Parameters.ContainsKey(k)) v = xp.CrossShapeHotTop;
                    if (k == nameof(XCrossParams.CrossShapeHotBot) && !r.Parameters.ContainsKey(k)) v = xp.CrossShapeHotBot;
                    (float lo, float hi) = roundBSetup.Bounds[k];
                    d[k] = Math.Clamp(float.IsFinite(v) ? v : lo, lo, hi);
                }
                return d;
            }
            foreach (V3EvalRow r in picked) list.Add(Build(r));

            if (maxAnchors >= 2)
            {
                void AddVariant(params (string K, float V)[] kv)
                {
                    var d = new Dictionary<string, float>(list[0], StringComparer.Ordinal);
                    bool changed = false;
                    foreach ((string k, float v) in kv)
                        if (roundBSetup.Bounds.TryGetValue(k, out var bb) && bb.Max > bb.Min)
                        {
                            float c = Math.Clamp(v, bb.Min, bb.Max);
                            if (MathF.Abs(c - d.GetValueOrDefault(k)) > 1e-5f) { d[k] = c; changed = true; }
                        }
                    if (changed) list.Add(d);
                }
                AddVariant((nameof(XCrossParams.CrossShapeHotTop), 3f), (nameof(XCrossParams.CrossShapeColdBot), -3f));
                AddVariant(($"{SealNoseV3Families.WarpPrefix}Z0", 0.90f), ($"{SealNoseV3Families.WarpPrefix}Z3", 1.10f));
            }
            return list;
        }

        /// <summary>Usable round-A rows of a family (empty when the file is missing).</summary>
        private static List<V3EvalRow> RoundARows(string phase3Dir, string fam)
            => (LoadRun(Path.Combine(phase3Dir, $"round_a_{fam}.json"))?.Rows ?? new List<V3EvalRow>()).Where(r => r.Usable).ToList();

        /// <summary>Loads round-A rows for pooling; if macro_calibration.json changed since round A ran, re-evaluates top candidates under the current calibration.</summary>
        private static List<V3EvalRow> LoadCalibratedRoundARows(string repoRoot, string phase3Dir, string fam, V3FamilySetup aSetup,
            Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> eval, Action<string> log)
        {
            string path = Path.Combine(phase3Dir, $"round_a_{fam}.json");
            V3OptimizationRun? run = LoadRun(path);
            if (run == null) return new List<V3EvalRow>();
            List<V3EvalRow> usable = run.Rows.Where(r => r.Usable).ToList();
            string calPath = Path.Combine(ProjectDir(repoRoot), "macro_calibration.json");
            string curFp = CalibrationFingerprint(repoRoot);
            bool matches = !string.IsNullOrWhiteSpace(run.CalibrationFingerprint)
                ? string.Equals(run.CalibrationFingerprint, curFp, StringComparison.OrdinalIgnoreCase)
                : !File.Exists(calPath) || File.GetLastWriteTimeUtc(calPath) <= File.GetLastWriteTimeUtc(path);
            if (matches) return usable;

            log($"[v3-B] calibration changed since round_a_{fam}.json (stored={run.CalibrationFingerprint ?? "legacy"}, current={curFp}) → re-evaluating top round-A candidates before pooling.");
            (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
            var fit = new SealNoseHeatExchangerFitnessCalculator(FamilyProject(pc, aSetup));
            var reeval = new List<V3EvalRow>();
            foreach (V3EvalRow r in DiverseOrder(usable).Take(16))
            {
                var copy = new V3EvalRow { Id = r.Id, Family = r.Family, Source = r.Source + "+recalA", Iteration = r.Iteration, Variant = r.Variant, Seed = r.Seed, Parameters = new Dictionary<string, double>(r.Parameters, StringComparer.Ordinal) };
                try { copy.Metrics = eval(ToSpec(r).Family, r.Parameters, r.Seed); } catch (Exception ex) { copy.Failed = true; copy.Error = ex.Message; }
                Score(new ModelRecord(), copy, fit, sim);
                if (copy.Usable) reeval.Add(copy);
            }
            return reeval;
        }

        /// <summary>
        /// Diversity-aware order of candidates: per family a round-robin of (max Q, max HR, best fitness, then the rest by
        /// fitness), interleaved across families, so no family floods the head of the list with near-identical points.
        /// </summary>
        public static List<V3EvalRow> DiverseOrder(IEnumerable<V3EvalRow> rows)
        {
            var queues = rows.GroupBy(r => r.Family, StringComparer.Ordinal).Select(g =>
            {
                var l = g.ToList();
                var q = new List<V3EvalRow>();
                void Add(V3EvalRow? r) { if (r != null && !q.Contains(r)) q.Add(r); }
                Add(l.OrderByDescending(r => r.RecoveredHeatW).FirstOrDefault());
                Add(l.OrderByDescending(r => r.HeatRecovery).FirstOrDefault());
                foreach (V3EvalRow r in l.OrderByDescending(r => r.Fitness)) Add(r);
                return q;
            }).OrderByDescending(q => q.Count > 0 ? q.Max(r => r.Fitness) : float.MinValue).ToList();
            var res = new List<V3EvalRow>();
            for (int i = 0; queues.Any(q => i < q.Count); i++)
                foreach (var q in queues) if (i < q.Count) res.Add(q[i]);
            return res;
        }

        /// <summary>
        /// Up to <paramref name="n"/> finalists: feasible first (an infeasible one never displaces a feasible one), and when
        /// ≥ 2 families have feasible candidates at most 2 from the same family (top family: max Q + best HR/balanced).
        /// </summary>
        public static List<V3EvalRow> PickDiverseFinalists(IEnumerable<V3EvalRow> candidates, int n = 3)
        {
            List<V3EvalRow> ranked = candidates.Where(r => r.Usable).GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First())
                .OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).ToList();
            List<V3EvalRow> feas = ranked.Where(r => r.Feasible).ToList();
            bool diverse = feas.Select(r => r.Family).Distinct().Count() >= 2;
            var fin = new List<V3EvalRow>();
            var perFam = new Dictionary<string, int>(StringComparer.Ordinal);
            void Take(V3EvalRow r) { fin.Add(r); perFam[r.Family] = perFam.GetValueOrDefault(r.Family) + 1; }
            if (diverse)
            {
                string topFam = feas[0].Family;
                Take(feas.Where(r => r.Family == topFam).OrderByDescending(r => r.RecoveredHeatW).First());
                V3EvalRow? hr = feas.Where(r => r.Family == topFam && !fin.Contains(r)).OrderByDescending(r => r.HeatRecovery).ThenByDescending(r => r.Fitness).FirstOrDefault();
                V3EvalRow? second = feas.FirstOrDefault(r => r.Family != topFam);
                if (second != null) Take(second);
                if (hr != null && fin.Count < n) Take(hr);
            }
            foreach (V3EvalRow r in feas)
            {
                if (fin.Count >= n) break;
                if (fin.Contains(r) || (diverse && perFam.GetValueOrDefault(r.Family) >= 2)) continue;
                Take(r);
            }
            foreach (V3EvalRow r in ranked.Where(r => !r.Feasible))
            {
                if (fin.Count >= n) break;
                Take(r);
            }
            return fin.OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).Take(n).ToList();
        }

        /// <summary>
        /// Phase 4 / round B: Pymoo NSGA-II (opt-py) on the top-3 families with local freedom, 200 evals each (checkpoint
        /// every 20, plan §8 stop), boundary check + controlled expansion (plan §7.6), top 6 (incl. best plates_y) with the
        /// exact 0.5 mm gate + geometry export, <c>round_b_summary.json</c> and a preliminary <c>finalists.json</c>.
        /// </summary>
        public static Dictionary<string, object?> RunRoundB(string repoRoot, V3OptimizerOptions o, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            string outDir = o.OutputDirectory ?? Phase4Dir(repoRoot);
            string p3 = Phase3Dir(repoRoot);
            Directory.CreateDirectory(outDir);
            var eval = o.Evaluator ?? MacroEvaluator(repoRoot, o.GateVoxelMm);
            List<string> fams = (o.Families ?? TopFamiliesFromRoundA(p3)).ToList();
            Dictionary<string, V3FamilySetup> aSetups = LoadRoundASetups(repoRoot).ToDictionary(s => s.Family, StringComparer.Ordinal);
            log($"[v3-B] families: {string.Join(", ", fams)}");
            var runs = new Dictionary<string, V3OptimizationRun>(StringComparer.Ordinal);
            var setups = new Dictionary<string, V3FamilySetup>(StringComparer.Ordinal);

            // round-A rows of the round-B families (+ plates_y when present) — seeds and calibration-verified pooled selection
            var roundA = new List<V3EvalRow>();
            foreach (string fam in fams.Append(SealNoseV3Families.PlatesY).Distinct())
                if (aSetups.TryGetValue(fam, out V3FamilySetup? aS))
                    roundA.AddRange(LoadCalibratedRoundARows(repoRoot, p3, fam, aS, eval, log));

            foreach (string fam in fams)
            {
                List<V3EvalRow> famA = roundA.Where(r => r.Family == fam).ToList();
                V3EvalRow? bestA = BestRow(famA);
                V3FamilySetup s = RoundBSetup(aSetups[fam], bestA?.Parameters);
                setups[fam] = s;
                (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
                runs[fam] = RunFamilyOptimization(pc, sim, s, "Pymoo", o.EvaluationsPerFamily, o.BatchSize, o.RandomSeed,
                    Path.Combine(outDir, $"round_b_{fam}.json"), Path.Combine(outDir, "work", fam), eval, log,
                    checkpointEvery: RoundBCheckpointEvery, stopCriterion: rows => ImprovementBelowThreshold(rows), source: "nsga2",
                    iterationOneAnchors: RoundBAnchors(s, famA));
            }

            // boundary check (plan §7.6) + controlled expansion
            Dictionary<string, object?> expansion = BoundaryCheckAndExpand(repoRoot, runs, setups, o, eval, outDir, log);
            List<V3EvalRow> roundB = runs.Values.SelectMany(r => r.Rows)
                .Concat(LoadRunMap(Path.Combine(outDir, "round_b_bound_expansion_runs.json")).Values.SelectMany(r => r.Rows))
                .Where(r => r.Usable).ToList();
            // pooled A + B (dedup by Id, round B first = precedence)
            List<V3EvalRow> all = roundB.Concat(roundA).GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();

            // top 6 incl. best plates_y reference
            var rejected = new List<Dictionary<string, object?>>();
            var gates = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            List<V3EvalRow> top6 = o.RunExactGates ? SelectTop6WithExactGate(all, p3, ExactGateOf(o), log, rejected, gates) : SelectTop6(all, p3);
            string topDir = Path.Combine(outDir, "top6");
            Directory.CreateDirectory(topDir);
            var topEntries = new List<Dictionary<string, object?>>();
            foreach (V3EvalRow r in top6)
            {
                var e = new Dictionary<string, object?> { ["Id"] = r.Id, ["Family"] = r.Family, ["Source"] = r.Source, ["Fitness"] = r.Fitness, ["Feasible"] = r.Feasible,
                    ["RecoveredHeatW"] = r.RecoveredHeatW, ["Cht_HeatRecovery"] = r.HeatRecovery, ["PressureDropPa"] = r.PressureDropPa, ["IsPlatesReference"] = r.Family == SealNoseV3Families.PlatesY };
                SealNoseVariantSpec spec = ToSpec(r);
                string specPath = Path.Combine(topDir, $"{r.Id}.{SealNoseVariantSpec.FileSuffix}");
                spec.Save(specPath);
                e["Spec"] = specPath;
                if (o.RunExactGates)
                {
                    if (gates.TryGetValue(r.Id, out var gs)) e["ExactGate"] = gs;
                    try
                    {
                        GeometryResult g = SealNoseHeatExchangerGeometryGenerator.ExportV3Stls(spec, Path.Combine(topDir, r.Id), r.Id, null, SealNoseMacroSolver.DefaultHull());
                        e["Geometry"] = g.NamedGeometries.ToDictionary(kv => kv.Key, kv => kv.Value);
                    }
                    catch (Exception ex) { e["GeometryError"] = ex.Message; }
                }
                topEntries.Add(e);
                SaveJson(Path.Combine(topDir, "top6.json"), new { GeneratedUtc = Now(), Candidates = topEntries, RejectedByExactGate = rejected });
                log(Inv($"[v3-B] top6 {r.Id}: Q {r.RecoveredHeatW:F1} W, HR {r.HeatRecovery:F3}, Δp {r.PressureDropPa:F1} Pa"));
            }

            List<V3EvalRow> front = ParetoFront(all, out bool feasFront);
            var summary = new Dictionary<string, object?>
            {
                ["GeneratedUtc"] = Now(), ["Phase"] = "v3_phase4_round_b", ["Families"] = fams,
                ["Runs"] = runs.ToDictionary(kv => kv.Key, kv => FamilyStats(kv.Key, kv.Value)),
                ["StopRule"] = $"≥ {RoundBMinEvaluations} evals and < {RoundBStopRelImprovement:P0} HV/fitness improvement over {RoundBStopWindow}",
                ["ParetoFront"] = front.Select(Brief).ToList(), ["ParetoFeasibleOnly"] = feasFront, ["ParetoPool"] = "round A + round B (+ bound expansion)",
                ["RoundAHypervolume"] = Hypervolume(roundA), ["RoundBHypervolume"] = Hypervolume(roundB), ["PooledHypervolume"] = Hypervolume(all),
                ["Convergence"] = runs.ToDictionary(kv => kv.Key, kv => BestSoFar(kv.Value.Rows)),
                ["BoundExpansion"] = expansion, ["Top6"] = topEntries,
                ["RejectedByExactGate"] = rejected,
                ["StallZoneFraction"] = StallZoneFraction(runs.Values.SelectMany(r => r.Rows)),
                ["StallZoneFractionByFamily"] = runs.ToDictionary(kv => kv.Key, kv => kv.Value.StallZoneFraction),
                ["ReplayHitCount"] = runs.Values.Sum(r => r.ReplayHitCount),
                ["ReplayMissCount"] = runs.Values.Sum(r => r.ReplayMissCount)
            };
            SaveJson(Path.Combine(outDir, "round_b_summary.json"), summary);
            WriteFinalists(outDir, top6, "pre-recalibration (round B)", null);
            return summary;
        }

        /// <summary>
        /// Top 6 (5 best non-plates + best plates_y reference) where every slot holds a candidate that passed the exact
        /// 0.5 mm gate; failures are rejected (<paramref name="rejected"/>) and replaced by the next unchecked one.
        /// </summary>
        public static List<V3EvalRow> SelectTop6WithExactGate(List<V3EvalRow> all, string phase3Dir, Func<V3EvalRow, XCrossFastGateReport> gate,
            Action<string> log, List<Dictionary<string, object?>> rejected, Dictionary<string, Dictionary<string, object?>> gates)
        {
            List<V3EvalRow> ranked = all.OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).ToList();
            List<V3EvalRow> plates = ranked.Where(r => r.Family == SealNoseV3Families.PlatesY).ToList();
            if (plates.Count == 0)
                plates = (LoadRun(Path.Combine(phase3Dir, $"round_a_{SealNoseV3Families.PlatesY}.json"))?.Rows ?? new List<V3EvalRow>())
                    .Where(r => r.Usable).OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).ToList();
            ExactGateFill p = FillWithExactGate(plates, 1, gate, log, null, "v3-B", maxChecks: 8);
            foreach (var kv in p.Gates) gates[kv.Key] = kv.Value;
            rejected.AddRange(p.Rejected);

            // non-plates: feasible first — an infeasible design is never gate-checked while feasible champions exist
            List<V3EvalRow> nonPlates = ranked.Where(r => r.Family != SealNoseV3Families.PlatesY).ToList();
            List<V3EvalRow> feasNonPlates = DiverseOrder(nonPlates.Where(r => r.Feasible));
            List<V3EvalRow> infeasNonPlates = nonPlates.Where(r => !r.Feasible).ToList();
            const int nonPlateSlots = 5;
            if (feasNonPlates.Count > 0)
                return SelectFeasibleNonPlates(feasNonPlates, nonPlates, plates, p, nonPlateSlots, gate, log, rejected, gates);

            ExactGateFill n = FillWithExactGate(infeasNonPlates, 6 - p.Accepted.Count, gate, log, p.Checked, "v3-B",
                Math.Max(1, MaxExactGateChecksPerRound - p.Gates.Count));
            rejected.AddRange(n.Rejected);
            foreach (var kv in n.Gates) gates[kv.Key] = kv.Value;
            var res = n.Accepted.Concat(p.Accepted).ToList();
            if (res.Count < 6)
            {
                // Honest best-effort backfill if < 6 passed strict 0-floating exact gate: pick lowest-violation leak-free/wall-safe
                // candidates (explicitly marked ExactGate.PassesHardGates = false in JSON) so Phase 4b/5 never stall on an empty list.
                var used = new HashSet<string>(res.Select(r => r.Id), StringComparer.Ordinal);
                var byId = ranked.Concat(plates).GroupBy(r => r.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                bool LeakWallSafe(string id) => gates.TryGetValue(id, out var g)
                    && g.TryGetValue("HotColdLeakVoxels", out var lk) && Convert.ToInt64(lk) == 0
                    && g.TryGetValue("MeasuredMinWallMm", out var mw) && Convert.ToDouble(mw) >= 1.1
                    && g.TryGetValue("JointHasLamellae", out var jl) && !Convert.ToBoolean(jl)
                    && g.TryGetValue("FitsPrinterEnvelope", out var env) && Convert.ToBoolean(env);
                long Violations(string id) => gates.TryGetValue(id, out var g)
                    ? (g.TryGetValue("CoreOverhangVoxels", out var ov) ? Convert.ToInt64(ov) : 999999L)
                      + (g.TryGetValue("CoreFloatingStarts", out var fl) ? Convert.ToInt64(fl) : 999999L)
                    : 999999L;
                // Ensure 1 plates_y reference if missing
                if (!res.Any(r => r.Family == SealNoseV3Families.PlatesY))
                {
                    V3EvalRow? pf = plates.Where(r => !used.Contains(r.Id) && LeakWallSafe(r.Id))
                        .OrderBy(r => Violations(r.Id)).ThenByDescending(r => r.Fitness).FirstOrDefault()
                        ?? plates.FirstOrDefault(r => !used.Contains(r.Id));
                    if (pf != null) { res.Add(pf); used.Add(pf.Id); log($"[v3-B] exact gate best-effort fallback (plates_y ref): {pf.Id} (ExactGatePassed=false, viol={Violations(pf.Id)})"); }
                }
                // Fill remaining non-plates slots prioritizing feasible Pareto diversity + lowest printability violations
                var fallbackPool = ranked.Where(r => !used.Contains(r.Id) && LeakWallSafe(r.Id))
                    .OrderByDescending(r => r.Feasible).ThenBy(r => Violations(r.Id) / 100).ThenByDescending(r => r.RecoveredHeatW).ToList();
                var perFamCount = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (V3EvalRow r in res) perFamCount[r.Family] = perFamCount.GetValueOrDefault(r.Family) + 1;
                foreach (V3EvalRow r in fallbackPool)
                {
                    if (res.Count >= 6) break;
                    if (perFamCount.GetValueOrDefault(r.Family) >= 3 && fallbackPool.Any(x => !used.Contains(x.Id) && perFamCount.GetValueOrDefault(x.Family) < 2)) continue;
                    res.Add(r); used.Add(r.Id); perFamCount[r.Family] = perFamCount.GetValueOrDefault(r.Family) + 1;
                    log($"[v3-B] exact gate best-effort fallback: {r.Id} ({r.Family}, feas={r.Feasible}, Q={r.RecoveredHeatW:F1}W, HR={r.HeatRecovery:P1}, ExactGatePassed=false, viol={Violations(r.Id)})");
                }
            }
            return res;
        }

        /// <summary>Leak-free, wall ≥ 1.1 mm, lamella-free joints and bed fit at the checked exact gate (saddle / overhang voxels allowed).</summary>
        private static bool LeakWallSafe(Dictionary<string, Dictionary<string, object?>> gates, string id) => gates.TryGetValue(id, out var g)
            && g.TryGetValue("HotColdLeakVoxels", out var lk) && lk != null && Convert.ToInt64(lk) == 0
            && g.TryGetValue("MeasuredMinWallMm", out var mw) && mw != null && Convert.ToDouble(mw) >= 1.1
            && g.TryGetValue("JointHasLamellae", out var jl) && jl != null && !Convert.ToBoolean(jl)
            && g.TryGetValue("FitsPrinterEnvelope", out var env) && env != null && Convert.ToBoolean(env);

        private static long GateViolations(Dictionary<string, Dictionary<string, object?>> gates, string id) => gates.TryGetValue(id, out var g)
            ? (g.TryGetValue("CoreOverhangVoxels", out var ov) && ov != null ? Convert.ToInt64(ov) : 999999L)
              + (g.TryGetValue("CoreFloatingStarts", out var fl) && fl != null ? Convert.ToInt64(fl) : 999999L)
            : 999999L;

        /// <summary>
        /// Non-plates slots when feasible candidates exist: strict exact gate on the FEASIBLE pool only (diversity-ordered),
        /// then an honest best-effort backfill from feasible leak/wall/joint/bed-safe checked candidates (≤ 2 per family,
        /// ≤ 4 slots unless all pool families are represented), then one representative of a still missing family.
        /// </summary>
        private static List<V3EvalRow> SelectFeasibleNonPlates(List<V3EvalRow> feas, List<V3EvalRow> nonPlates, List<V3EvalRow> plates, ExactGateFill p, int slots,
            Func<V3EvalRow, XCrossFastGateReport> gate, Action<string> log, List<Dictionary<string, object?>> rejected, Dictionary<string, Dictionary<string, object?>> gates)
        {
            var checkedIds = new HashSet<string>(p.Checked, StringComparer.Ordinal);
            void Merge(ExactGateFill f) { rejected.AddRange(f.Rejected); foreach (var kv in f.Gates) gates[kv.Key] = kv.Value; checkedIds.UnionWith(f.Checked); }
            ExactGateFill strict = FillWithExactGate(feas, slots, gate, log, checkedIds, "v3-B", Math.Max(1, Math.Min(24, MaxExactGateChecksPerRound - p.Gates.Count)));
            Merge(strict);
            var acc = strict.Accepted.ToList();
            var poolFams = nonPlates.Select(r => r.Family).Distinct(StringComparer.Ordinal).ToList();
            int feasFams = feas.Select(r => r.Family).Distinct(StringComparer.Ordinal).Count();
            int Count(string f) => acc.Count(r => r.Family == f);

            if (acc.Count < slots)
            {
                List<V3EvalRow> safe = DiverseOrder(feas.Where(r => !acc.Contains(r) && LeakWallSafe(gates, r.Id))
                    .OrderBy(r => GateViolations(gates, r.Id)));
                foreach (V3EvalRow r in safe)
                {
                    int limit = poolFams.All(f => Count(f) > 0) ? slots : slots - 1;
                    if (acc.Count >= Math.Min(slots, limit)) break;
                    if (feasFams >= 2 && Count(r.Family) >= 2) continue;
                    acc.Add(r);
                    log($"[v3-B] exact gate best-effort (feasible): {r.Id} ({r.Family}, Q={r.RecoveredHeatW:F1}W, HR={r.HeatRecovery:P1}, ExactGatePassed=false, viol={GateViolations(gates, r.Id)})");
                }
            }
            if (acc.Count < slots)
            {
                string? missing = poolFams.FirstOrDefault(f => Count(f) == 0);
                if (missing != null)
                {
                    List<V3EvalRow> cands = nonPlates.Where(r => r.Family == missing && !checkedIds.Contains(r.Id))
                        .OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).Take(4).ToList();
                    ExactGateFill m = FillWithExactGate(cands, 1, gate, log, checkedIds, "v3-B", 4);
                    Merge(m);
                    V3EvalRow? rep = m.Accepted.FirstOrDefault()
                        ?? cands.Concat(nonPlates.Where(r => r.Family == missing)).Where(r => LeakWallSafe(gates, r.Id))
                            .OrderByDescending(r => r.Feasible).ThenBy(r => GateViolations(gates, r.Id)).ThenByDescending(r => r.Fitness).FirstOrDefault();
                    if (rep != null)
                    {
                        acc.Add(rep);
                        log($"[v3-B] family representative ({missing}): {rep.Id} (feas={rep.Feasible}, ExactGatePassed={(m.Accepted.Count > 0).ToString().ToLowerInvariant()})");
                    }
                }
            }

            var res = acc.ToList();
            V3EvalRow? pr = p.Accepted.FirstOrDefault()
                ?? plates.Where(r => LeakWallSafe(gates, r.Id)).OrderBy(r => GateViolations(gates, r.Id)).ThenByDescending(r => r.Fitness).FirstOrDefault()
                ?? plates.FirstOrDefault();
            if (pr != null)
            {
                res.Add(pr);
                if (p.Accepted.Count == 0) log($"[v3-B] exact gate best-effort fallback (plates_y ref): {pr.Id} (ExactGatePassed=false, viol={GateViolations(gates, pr.Id)})");
            }
            return res;
        }

        private static List<V3EvalRow> SelectTop6(List<V3EvalRow> all, string phase3Dir)
        {
            List<V3EvalRow> ranked = all.OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).ToList();
            V3EvalRow? plates = ranked.FirstOrDefault(r => r.Family == SealNoseV3Families.PlatesY)
                                ?? BestRow(LoadRun(Path.Combine(phase3Dir, $"round_a_{SealNoseV3Families.PlatesY}.json"))?.Rows ?? new List<V3EvalRow>());
            var top = new List<V3EvalRow>();
            foreach (V3EvalRow r in ranked)
            {
                if (top.Count >= (plates != null && !top.Contains(plates) ? 5 : 6)) break;
                if (r != plates) top.Add(r);
            }
            if (plates != null && !top.Contains(plates)) top.Add(plates);
            return top.Take(6).ToList();
        }

        /// <summary>
        /// Plan §7.6: Pareto winners within 2 % of a non-gate parameter bound → that bound is widened by 25 % of the range
        /// (limited by the family's hard spec range) and 100 extra Pymoo evaluations are run (<c>round_b_bound_expansion.json</c>).
        /// </summary>
        public static Dictionary<string, object?> BoundaryCheckAndExpand(string repoRoot, Dictionary<string, V3OptimizationRun> runs, Dictionary<string, V3FamilySetup> setups,
            V3OptimizerOptions o, Func<string, IReadOnlyDictionary<string, double>, int, Dictionary<string, float>> eval, string outDir, Action<string> log, int extraEvals = BoundExpansionEvaluations)
        {
            var report = new Dictionary<string, object?> { ["GeneratedUtc"] = Now(), ["Proximity"] = BoundProximity };
            var hits = new List<object>();
            string runsJson = Path.Combine(outDir, "round_b_bound_expansion_runs.json");
            Dictionary<string, V3OptimizationRun> extra = LoadRunMap(runsJson);
            foreach ((string fam, V3OptimizationRun run) in runs)
            {
                V3FamilySetup s = setups[fam];
                List<V3EvalRow> front = ParetoFront(run.Rows, out _);
                var hard = SealNoseV3Families.DescribeAllParameters(s.Generator).ToDictionary(x => x.Name, x => x, StringComparer.Ordinal);
                var newBounds = new Dictionary<string, (float Min, float Max)>(s.Bounds, StringComparer.Ordinal);
                bool expanded = false;
                foreach (V3EvalRow r in front)
                    foreach ((string name, (float lo, float hi)) in s.Bounds)
                    {
                        if (GateParameters.Contains(name) || hi <= lo || !r.Parameters.TryGetValue(name, out double v)) continue;
                        double span = hi - lo;
                        bool atLo = v <= lo + BoundProximity * span, atHi = v >= hi - BoundProximity * span;
                        if (!atLo && !atHi) continue;
                        (double hLo, double hHi) = hard.TryGetValue(name, out TwoFluidParameterSpec? hs) ? (hs.Min, hs.Max) : (lo - 0.25 * span, hi + 0.25 * span);
                        (float nLo, float nHi) = newBounds[name];
                        if (atLo) nLo = (float)Math.Max(hLo, lo - 0.25 * span);
                        if (atHi) nHi = (float)Math.Min(hHi, hi + 0.25 * span);
                        bool grew = nLo < newBounds[name].Min - 1e-6f || nHi > newBounds[name].Max + 1e-6f;
                        newBounds[name] = (nLo, nHi);
                        expanded |= grew;
                        hits.Add(new { Family = fam, Candidate = r.Id, Parameter = name, Value = v, Bound = atLo ? "Min" : "Max", OldBounds = new[] { lo, hi }, NewBounds = new[] { nLo, nHi }, Expanded = grew, AtHardLimit = !grew });
                    }
                if (!expanded) continue;
                V3EvalRow? best = BestRow(run.Rows);
                var es = new V3FamilySetup(fam, s.Generator, best?.Parameters.ToDictionary(kv => kv.Key, kv => (float)kv.Value, StringComparer.Ordinal) ?? s.BaseParameters, newBounds);
                foreach (var kv in s.BaseParameters) es.BaseParameters.TryAdd(kv.Key, kv.Value);
                (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
                log($"[v3-B] {fam}: bounds expanded → {extraEvals} extra evaluations.");
                extra[fam] = RunFamilyOptimization(pc, sim, es, "Pymoo", extraEvals, Math.Min(o.BatchSize, extraEvals), o.RandomSeed + 101,
                    Path.Combine(outDir, $"round_b_bound_expansion_{fam}.json"), Path.Combine(outDir, "work", fam + "_expand"), eval, log, RoundBCheckpointEvery, source: "expand",
                    iterationOneAnchors: RoundBAnchors(es, run.Rows));
                SaveJson(runsJson, extra);
            }
            report["Hits"] = hits;
            report["ExpandedFamilies"] = extra.Keys.ToList();
            report["ExtraRuns"] = extra.ToDictionary(kv => kv.Key, kv => FamilyStats(kv.Key, kv.Value));
            SaveJson(Path.Combine(outDir, "round_b_bound_expansion.json"), report);
            return report;
        }

        private static void WriteFinalists(string outDir, List<V3EvalRow> ranked, string status, Dictionary<string, object?>? o8)
        {
            V3EvalRow? plates = ranked.Where(r => r.Family == SealNoseV3Families.PlatesY).OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).FirstOrDefault();
            List<V3EvalRow> fin = PickDiverseFinalists(ranked.Where(r => r.Family != SealNoseV3Families.PlatesY), 3);
            SaveJson(Path.Combine(outDir, "finalists.json"), new
            {
                GeneratedUtc = Now(), Status = status,
                Finalists = fin.Select(r => new { r.Id, r.Family, r.Source, r.Fitness, r.Feasible, r.RecoveredHeatW, Cht_HeatRecovery = r.HeatRecovery, r.PressureDropPa, r.Seed, r.Parameters }).ToList(),
                PlatesReference = plates == null ? null : new { plates.Id, plates.Family, plates.Fitness, plates.RecoveredHeatW, Cht_HeatRecovery = plates.HeatRecovery, plates.PressureDropPa, plates.Seed, plates.Parameters },
                O8 = o8
            });
        }

        // ============================================================================================================= recal + polish

        /// <summary>
        /// Phase 4 recalibration + polish: top-6 as 40 mm core samples in OpenFOAM (resumable, merged into the phase-2
        /// slice set), MacroClosure refit (+ <see cref="SealNoseMacroSolver.ClearCaches"/>), a short 120-eval round-B
        /// re-run and the gentle O8 field feedback (step 0.06 ≤ 0.08, hard abort when Δp rises) on the top-3 finalists.
        /// </summary>
        public static void RunRoundBRecalibrationAndPolish(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            string p4 = Phase4Dir(repoRoot);
            string topJson = Path.Combine(p4, "top6", "top6.json");
            if (!File.Exists(topJson)) throw new FileNotFoundException("Run v3_phase4_round_b first.", topJson);
            List<V3EvalRow> top6 = LoadTop6Rows(topJson, p4);

            // 1) OpenFOAM 40 mm core samples (resumable)
            List<SealNoseV3CalibrationSlice> slices = SealNoseV3CalibrationRunner.LoadSlices(SealNoseV3CalibrationRunner.SlicesJson(repoRoot));
            foreach (V3EvalRow r in top6)
            {
                string id = "v3_rB_" + r.Id;
                if (slices.Any(s => s.Id == id && s.HasCfd)) { log($"[v3-recal] {id}: done, skipped."); continue; }
                log($"[v3-recal] {id}: OpenFOAM 40 mm core sample ...");
                SealNoseV3CalibrationSlice sl = RunCoreSample(repoRoot, id, ToSpec(r));
                slices.RemoveAll(s => s.Id == id);
                slices.Add(sl);
                SaveSlicesMerged(repoRoot, slices);
                log(sl.HasCfd ? Inv($"[v3-recal] {id}: Δp {sl.CfdPressureDropPa:F3} Pa, HR {sl.CfdHeatRecovery:P1}") : $"[v3-recal] {id}: FAILED {sl.Error}");
            }

            // 2) refit + cache clear (FitCalibrationAndReport clears the caches itself; explicit for clarity)
            MacroCalibrationReport rep = SealNoseV3CalibrationRunner.FitCalibrationAndReport(repoRoot, log);
            SealNoseMacroSolver.ClearCaches();

            // 3) short round-B re-run (120 evals over the round-B families, starting from their current best)
            List<string> fams = top6.Select(r => r.Family).Distinct().Where(f => File.Exists(Path.Combine(p4, $"round_b_{f}.json"))).ToList();
            if (fams.Count == 0) fams = top6.Select(r => r.Family).Distinct().ToList();
            Dictionary<string, V3FamilySetup> aSetups = LoadRoundASetups(repoRoot).ToDictionary(s => s.Family, StringComparer.Ordinal);
            var eval = MacroEvaluator(repoRoot);
            int per = Math.Max(RoundBCheckpointEvery, PostRecalEvaluations / Math.Max(1, fams.Count));
            var post = new List<V3EvalRow>();
            foreach (string fam in fams)
            {
                V3OptimizationRun? prev = LoadRun(Path.Combine(p4, $"round_b_{fam}.json"));
                V3EvalRow? best = BestRow(prev?.Rows ?? new List<V3EvalRow>());
                V3FamilySetup s = RoundBSetup(aSetups[fam], null);
                if (best != null) foreach (var kv in best.Parameters) if (s.BaseParameters.ContainsKey(kv.Key)) s.BaseParameters[kv.Key] = (float)kv.Value;
                (ProjectConfig pc, SimulationConfig sim) = LoadConfigs(repoRoot);
                IEnumerable<V3EvalRow> seedRows = top6.Where(r => r.Family == fam)
                    .Concat(prev?.Rows ?? new List<V3EvalRow>())
                    .Concat(RoundARows(Phase3Dir(repoRoot), fam));
                V3OptimizationRun run = RunFamilyOptimization(pc, sim, s, "Pymoo", per, RoundBCheckpointEvery, 7,
                    Path.Combine(p4, $"round_b_post_recal_{fam}.json"), Path.Combine(p4, "work", fam + "_post"), eval, log, RoundBCheckpointEvery, source: "postrecal",
                    iterationOneAnchors: RoundBAnchors(s, seedRows));
                post.AddRange(run.Rows.Where(r => r.Usable));
            }

            // 4) re-rank (re-evaluate the top-6 with the new calibration) and O8 polish of the top-3
            var rescored = new List<V3EvalRow>();
            (ProjectConfig pc0, SimulationConfig sim0) = LoadConfigs(repoRoot);
            foreach (V3EvalRow r in top6)
            {
                var s = new V3FamilySetup(r.Family, ToSpec(r).Family, r.Parameters.ToDictionary(kv => kv.Key, kv => (float)kv.Value), new Dictionary<string, (float, float)>());
                var fit = new SealNoseHeatExchangerFitnessCalculator(FamilyProject(pc0, s));
                var row = new V3EvalRow { Id = r.Id, Family = r.Family, Source = r.Source + "+recal", Seed = r.Seed, Parameters = r.Parameters };
                try { row.Metrics = eval(s.Generator, r.Parameters, r.Seed); } catch (Exception ex) { row.Failed = true; row.Error = ex.Message; }
                Score(new ModelRecord(), row, fit, sim0);
                rescored.Add(row);
            }
            List<V3EvalRow> ranked = rescored.Concat(post).Where(r => r.Usable).OrderByDescending(r => r.Feasible).ThenByDescending(r => r.Fitness).ToList();
            V3EvalRow? platesRef = ranked.FirstOrDefault(r => r.Family == SealNoseV3Families.PlatesY) ?? rescored.FirstOrDefault(r => r.Family == SealNoseV3Families.PlatesY);
            List<V3EvalRow> finalists = PickDiverseFinalists(ranked.Where(r => r.Family != SealNoseV3Families.PlatesY), 3);

            var o8 = new Dictionary<string, object?>();
            string dir = SealNoseMacroSolver_ProjectDir(repoRoot);
            FanCurve fan = SealNoseMacroSolver.LoadFan(dir);
            MacroCalibration cal = SealNoseMacroSolver.LoadCalibration(dir);
            foreach (V3EvalRow r in finalists)
            {
                string o8Json = Path.Combine(p4, $"o8_{r.Id}.json");
                if (File.Exists(o8Json)) { o8[r.Id] = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(o8Json)); log($"[v3-O8] {r.Id}: done, skipped."); continue; }
                SealNoseVariantSpec spec = ToSpec(r);
                XCrossParams p = SealNoseV3Families.ExtractXCrossParams(spec.Parameters).Clamped();
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(spec.Family, spec.Parameters, spec.Seed);
                (Vector3 bMin, Vector3 bMax) = SealNoseV3Families.CoreBounds(p);
                string baseFam = SealNoseV3Families.BaseFamily(spec.Family);
                V3O8Result res = RunO8FieldFeedback(core, bMin, bMax, f =>
                {
                    MacroSolveResult m = TwoFluidMacroSolver.SolveFullPart(p, f, baseFam, fan, cal);
                    return (ProxyMeasurement(new XCrossManifoldField(f, p), bMin, bMax), m.RecoveredHeatW, Math.Max(m.DeltaPHotPa, m.DeltaPColdPa));
                }, O8StepSize);
                var entry = new Dictionary<string, object?>
                {
                    ["Id"] = r.Id, ["StepSize"] = O8StepSize, ["AbortedOnPressureRise"] = res.AbortedOnPressureRise, ["StopReason"] = res.StopReason,
                    ["Evaluations"] = res.Evaluations, ["BaselineRecoveredHeatW"] = res.BaselineScore, ["BestRecoveredHeatW"] = res.BestScore,
                    ["BaselineDeltaPPa"] = res.BaselineDeltaPPa, ["BestDeltaPPa"] = res.BestDeltaPPa, ["Trace"] = res.Trace
                };
                SaveJson(o8Json, entry);
                o8[r.Id] = entry;
                log(Inv($"[v3-O8] {r.Id}: Q {res.BaselineScore:F1} → {res.BestScore:F1} W, Δp {res.BaselineDeltaPPa:F2} → {res.BestDeltaPPa:F2} Pa ({res.StopReason})"));
            }

            var finalRank = finalists.ToList();
            if (platesRef != null) finalRank.Add(platesRef);
            WriteFinalists(p4, finalRank, "final (recalibrated + O8 polish) → Phase 5 CFD", o8);
            SaveJson(Path.Combine(p4, "recal_polish_summary.json"), new
            {
                GeneratedUtc = Now(), Calibration = new { rep.SpearmanDeltaP, rep.SpearmanHeatRecovery, rep.LooSpearmanDeltaP, rep.LooSpearmanHeatRecovery, TrustGate = SealNoseV3CalibrationRunner.PassesTrustGate(rep) },
                CoreSamples = slices.Where(s => s.Id.StartsWith("v3_rB_", StringComparison.Ordinal)).Select(s => new { s.Id, s.Family, s.CfdPressureDropPa, s.CfdHeatRecovery, s.Error }).ToList(),
                PostRecalEvaluations = post.Count, Rescored = rescored.Select(Brief).ToList(), O8 = o8
            });
        }

        private static string SealNoseMacroSolver_ProjectDir(string repoRoot) => ProjectDir(repoRoot);

        private static List<V3EvalRow> LoadTop6Rows(string topJson, string p4)
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(topJson));
            var ids = d.RootElement.GetProperty("Candidates").EnumerateArray().Select(e => e.GetProperty("Id").GetString()!).ToList();
            var pool = Directory.GetFiles(p4, "round_b_*.json").SelectMany(f => LoadRun(f)?.Rows ?? new List<V3EvalRow>())
                .Concat(LoadRunMap(Path.Combine(p4, "round_b_bound_expansion_runs.json")).Values.SelectMany(r => r.Rows))
                .Concat(Directory.Exists(Path.Combine(p4, "..", "phase3"))
                    ? Directory.GetFiles(Path.Combine(p4, "..", "phase3"), "round_a_*.json").SelectMany(f => LoadRun(f)?.Rows ?? new List<V3EvalRow>())
                    : Enumerable.Empty<V3EvalRow>());
            var byId = pool.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
            var rows = ids.Where(byId.ContainsKey).Select(i => byId[i]).ToList();
            foreach (string id in ids.Where(i => !byId.ContainsKey(i)))
            {
                string spec = Path.Combine(p4, "top6", $"{id}.{SealNoseVariantSpec.FileSuffix}");
                if (!File.Exists(spec)) continue;
                SealNoseVariantSpec s = SealNoseVariantSpec.Load(spec);
                rows.Add(new V3EvalRow { Id = id, Family = SealNoseV3Families.BaseFamily(s.Family), Seed = s.Seed, Parameters = s.Parameters, Source = "top6" });
            }
            return rows;
        }

        private static SealNoseV3CalibrationSlice RunCoreSample(string repoRoot, string id, SealNoseVariantSpec spec)
        {
            var r = new SealNoseV3CalibrationSlice
            {
                Id = id, Family = spec.Family, Seed = spec.Seed, Parameters = new Dictionary<string, double>(spec.Parameters, StringComparer.Ordinal),
                FlowM3h = 15f, MassFlowKgS = 15.0 / 3600.0 * MacroAir.RhoHot, Note = "round-B top-6 40 mm core sample"
            };
            try
            {
                string sliceDir = Path.Combine(Phase4Dir(repoRoot), "core_samples", id), caseDir = Path.Combine(Phase4Dir(repoRoot), "core_cases", id);
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(spec.Family, spec.Parameters, spec.Seed);
                float wall = (float)SealNoseV3Families.ResolveFamilyParameters(spec.Family, spec.Parameters)[SealNoseV3Families.WallParameter];
                string bf = SealNoseV3Families.BaseFamily(spec.Family);
                float? gap = bf == SealNoseV3Families.PlatesY || bf == SealNoseV3Families.ChevronLamella ? SealNoseV3Families.EffectivePitchMm(spec.Parameters, wall) - wall : null;
                SealNoseExplorer.ExportFieldSliceStlsForCfd(core, wall, id, spec.Family, spec.Seed, r.Parameters, sliceDir, SealNoseExplorer.CfdExportVoxelMm, gap);
                SealNoseCfdSettings s = SealNoseV3CalibrationRunner.Settings();
                s.VolumeFlowM3S = r.FlowM3h / 3600f;
                SealNoseCfdRecord rec = SealNoseCfdRunner.RunChtCase(repoRoot, sliceDir, caseDir, s, new SealNoseVariantRecord { Id = id, Family = spec.Family, Seed = spec.Seed, Parameters = r.Parameters });
                if (s.CleanupHeavyFiles) SealNoseCfdRunner.CleanupHeavyFiles(repoRoot, caseDir, s.KeepFinalTimeStep);
                r.CfdPressureDropPa = rec.CfdPressureDropPa; r.CfdHeatRecovery = rec.CfdHeatRecovery; r.CfdHeatRecoveryHot = rec.CfdHeatRecoveryHot;
                r.CfdEnergyBalanceErrorPct = rec.CfdEnergyBalanceErrorPct; r.CellCount = rec.CellCount; r.RuntimeSec = rec.RuntimeSec; r.Attempts = rec.Attempts;
                r.Error = rec.Error; r.Metrics = rec.Metrics;
            }
            catch (Exception ex) { r.Error = ex.GetType().Name + ": " + ex.Message; }
            r.FinishedUtc = Now();
            return r;
        }

        private static void SaveSlicesMerged(string repoRoot, List<SealNoseV3CalibrationSlice> slices)
        {
            string json = SealNoseV3CalibrationRunner.SlicesJson(repoRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(json)!);
            string tmp = json + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { GeneratedUtc = Now(), Settings = SealNoseV3CalibrationRunner.Settings(), Slices = slices }, Json));
            File.Move(tmp, json, overwrite: true);
        }

        // ============================================================================================================= O8

        private sealed class PressureRiseAbort : Exception { }

        /// <summary>
        /// Gentle O8 field feedback (<see cref="FieldFeedbackRunner"/>, <see cref="ShortCircuitNarrowingRule"/>, mm-normalised
        /// base field) with the V2 lesson B10 as a HARD guard: as soon as an update raises Δp above the baseline, the run is
        /// aborted and the best field evaluated so far (never a worse one) is returned. <paramref name="stepSize"/> must be ≤ 0.08.
        /// <paramref name="evaluate"/> returns (measurement, score = larger better, Δp [Pa]).
        /// </summary>
        public static V3O8Result RunO8FieldFeedback(ITwoFluidField core, Vector3 boundsMin, Vector3 boundsMax,
            Func<ITwoFluidField, (IFeedbackMeasurement Measurement, double Score, double DeltaPPa)> evaluate,
            float stepSize = O8StepSize, int maxSteps = 5, IFieldFeedbackRule? rule = null, int lattice = 6, double pressureTolerance = 1e-3)
        {
            ArgumentNullException.ThrowIfNull(core);
            ArgumentNullException.ThrowIfNull(evaluate);
            if (!(stepSize > 0f) || stepSize > O8MaxStepSize)
                throw new ArgumentOutOfRangeException(nameof(stepSize), $"O8 step size must be in (0, {O8MaxStepSize}] (V2 lesson B10), got {stepSize}.");
            var trace = new List<double[]>();
            ITwoFluidField bestField = core;
            double baseScore = double.NaN, baseDp = double.NaN, bestScore = double.NegativeInfinity, bestDp = double.NaN;
            bool aborted = false;
            int calls = 0;
            string stop;
            try
            {
                FieldFeedbackResult res = FieldFeedbackRunner.Run(core, boundsMin, boundsMax, rule ?? new ShortCircuitNarrowingRule(), f =>
                {
                    (IFeedbackMeasurement m, double score, double dp) = evaluate(f);
                    trace.Add(new[] { calls, score, dp });
                    if (calls++ == 0) { baseScore = score; baseDp = dp; }
                    else if (!(dp <= baseDp * (1 + pressureTolerance) + 1e-9)) { aborted = true; throw new PressureRiseAbort(); }
                    if (score > bestScore) { bestScore = score; bestDp = dp; bestField = f; }
                    return (m, score);
                }, new FieldFeedbackOptions
                {
                    MaxSteps = maxSteps, StepSize = stepSize, MaxDeltaPerStep = 2f * stepSize, LatticeNx = lattice, LatticeNy = lattice, LatticeNz = lattice,
                    NormalizeBaseField = true, SubSamplesPerAxis = 2, KeepHistory = false
                });
                stop = res.StopReason;
                if (res.BestScore >= bestScore) { bestScore = res.BestScore; bestField = res.FinalField; }
            }
            catch (PressureRiseAbort) { stop = "AbortedPressureDropRose"; }
            if (!double.IsFinite(bestScore)) { bestScore = baseScore; bestDp = baseDp; bestField = core; }
            return new V3O8Result(bestField, aborted, stop, calls, baseScore, bestScore, baseDp, bestDp, trace);
        }

        /// <summary>
        /// Macro-proxy measurement for O8 (the macro model has no local velocity field): labels from the manifold, local
        /// speed ∝ (half gap)² (Poiseuille), wall heat flux ∝ 1/(half gap + 0.5 mm).
        /// </summary>
        public static GridFeedbackMeasurement ProxyMeasurement(XCrossManifoldField f, Vector3 min, Vector3 max, int n = 14)
        {
            int c = n * n * n;
            var lab = new sbyte[c]; var sp = new float[c]; var fl = new float[c];
            Vector3 d = (max - min) / (n - 1);
            Parallel.For(0, n, k =>
            {
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        int id = i + n * (j + n * k);
                        Vector3 q = min + d * new Vector3(i, j, k);
                        (float h, float co) = f.EvaluateFluids(q);
                        float half = MathF.Abs(f.Distance(q));
                        lab[id] = (sbyte)(h < 0f ? 1 : co < 0f ? -1 : 0);
                        sp[id] = lab[id] == 0 ? 0f : half * half;
                        fl[id] = lab[id] == 0 ? 0f : 1f / (half + 0.5f);
                    }
            });
            return GridFeedbackMeasurement.FromArrays(min, max, n, n, n, lab, sp, fl);
        }

        // ============================================================================================================= io

        public static V3OptimizationRun? LoadRun(string path)
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<V3OptimizationRun>(File.ReadAllText(path), Json); }
            catch { return null; }
        }

        public static Dictionary<string, V3OptimizationRun> LoadRunMap(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, V3OptimizationRun>(StringComparer.Ordinal);
            try { return JsonSerializer.Deserialize<Dictionary<string, V3OptimizationRun>>(File.ReadAllText(path), Json) ?? new(StringComparer.Ordinal); }
            catch { return new Dictionary<string, V3OptimizationRun>(StringComparer.Ordinal); }
        }

        private static void Save(V3OptimizationRun run, string path) { run.UpdatedUtc = Now(); SaveJson(path, run); }

        public static void SaveJson(string path, object payload)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, Json));
            File.Move(tmp, path, overwrite: true);
        }

        private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
