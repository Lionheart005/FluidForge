using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core
{
    /// <summary>
    /// Orchestrates the optimization workflow.
    /// Operates strictly against interfaces — no concrete solver or geometry implementations.
    /// </summary>
    public class WorkflowController
    {
        /// <summary>Variant number used for validation re-simulations.</summary>
        /// <summary>
        /// Phase 5.1 WP7: a stage inherits the calibrated refinement factor only from a stage of the same solver family
        /// (the calibrated stage = first stage with <c>Calibrate</c>, else the first stage), or when it sets
        /// <c>InheritCalibration</c>. Other families use their own preset sizing (factor 1.0): a CFD-calibrated factor of
        /// 1.6 must not coarsen the FEM mesh in a mixed pipeline.
        /// </summary>
        internal float ResolveInheritedRefinement(SolverStage stage)
            => InheritsCalibration(_stages, stage) ? _context.EffectiveMeshRefinementFactor : 1f;

        internal static bool InheritsCalibration(IReadOnlyList<SolverStage> stages, SolverStage stage)
        {
            if (stage.InheritCalibration || stages.Count == 0) return true;
            SolverStage calibrated = stages.FirstOrDefault(s => s.Calibrate) ?? stages[0];
            return string.Equals(calibrated.Solver.Name, stage.Solver.Name, StringComparison.OrdinalIgnoreCase);
        }

        private const int ValidationVariantNumber = 99;

        private static readonly JsonSerializerOptions ZonesJsonOptions = new()
        {
            WriteIndented = true,
            IncludeFields = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly SimulationContext _context;
        private readonly IOptimizationAlgorithm _optimizer;
        private readonly IGeometryGenerator _geometry;
        private readonly SolverStage[] _stages;
        private readonly IModelValidator _validator;

        // No IFitnessCalculator field: evaluation runs through the optimization algorithm
        // (EvaluateAndSelectBest) and during validation through ChampionValidator.
        // Required metrics therefore enter solely as a list of names rather than a calculator
        // instance — keeping the decoupling introduced in TODO-13 intact (TODO-26).
        private readonly IReadOnlyCollection<string> _requiredMetrics;

        // Run journal for resuming aborted runs (TODO-51). null = exact pre-TODO-51 behavior.
        private readonly RunJournal? _journal;
        private readonly IGeometryConstraintEvaluator? _geometryConstraints;

        /// <summary>
        /// True if the last call to <see cref="RunPipeline"/> was replayed from the journal without
        /// executing solvers. The run-time estimator skips replayed calls (TODO-51).
        /// </summary>
        public bool LastCallWasReplayed { get; private set; }

        /// <summary>
        /// Measured or replayed duration in seconds of the most recent <see cref="RunPipeline"/> call.
        /// </summary>
        public double? LastCallDurationSeconds { get; private set; }

        /// <summary>Verification of the best designs with the finest preset; <c>null</c> = refine the optimization mesh instead.</summary>
        public FineVerification? FineVerification { get; set; }

        /// <summary>
        /// 2 or 3: determines how cell count scales during fine verification and thus the time forecast.
        /// Set from <c>su2.json</c>; defaults to 3 if omitted.
        /// </summary>
        public int MeshDimensions { get; init; } = 3;

        /// <summary>Optional pin registry protecting specific variants from janitor pruning.</summary>
        public IArtifactPinRegistry? PinRegistry { get; set; }

        /// <summary>
        /// Phase 6 (6A.2/6A.5): optional provider of the run outcome section embedded into <c>diagnose.json</c>
        /// (baseline comparison and honest outcome classification). <c>null</c> omits it.
        /// </summary>
        public Func<SimulationContext, System.Text.Json.Nodes.JsonObject?>? OutcomeProvider { get; set; }

        /// <summary>Phase 6 (6A.5): iteration number of the baseline evaluation (run 0).</summary>
        public const int BaselineIteration = 0;

        /// <summary>Phase 6 (6A.5): specification version stamped on every evaluated record (<c>null</c> = not tracked).</summary>
        public string? SpecVersion { get; set; }

        /// <summary>Phase 6 (6A.5): called before every evaluation; enforces <c>SpecChangePolicy</c> (may block or throw).</summary>
        public Action? BeforeEvaluation { get; set; }

        /// <summary>Phase 6 (6A.5): parameters of the baseline (run 0), or <c>null</c> for no baseline evaluation.</summary>
        public Dictionary<string, float>? BaselineParameters { get; set; }

        /// <param name="requiredMetrics">
        /// Metric names required by the project's <see cref="IFitnessCalculator"/>
        /// (<see cref="IFitnessCalculator.RequiredMetrics"/>). If any is missing after the first
        /// successful variant, the run aborts (TODO-26). <c>null</c> or empty skips the check.
        /// </param>
        /// <param name="journal">
        /// Optional run journal (TODO-51): every result of <see cref="RunPipeline"/> is recorded,
        /// and in replay mode the journal answers instead of running solvers. All controllers in a run
        /// share one instance.
        /// </param>
        /// <param name="geometryConstraints">
        /// Optional pre-CFD geometry constraint evaluator run before meshing and solver execution.
        /// </param>
        public WorkflowController(
            IGeometryGenerator geometry,
            SolverStage[] stages,
            IModelValidator validator,
            IOptimizationAlgorithm optimizer,
            SimulationContext context,
            IReadOnlyCollection<string>? requiredMetrics = null,
            RunJournal? journal = null,
            IGeometryConstraintEvaluator? geometryConstraints = null)
        {
            _journal = journal;
            _geometry = geometry;
            _stages = stages;
            _validator = validator;
            _optimizer = optimizer;
            _context = context;
            _requiredMetrics = requiredMetrics ?? Array.Empty<string>();
            _geometryConstraints = geometryConstraints;
        }

        /// <summary>
        /// WP 7.5.5: hard wall-time / disk / RAM guard of this run. <c>null</c> = use the ambient
        /// <see cref="ResourceGuardScope.Current"/> (e.g. the whole-workflow guard), or no guard at all.
        /// </summary>
        public ResourceGuardMonitor? ResourceGuard { get; set; }

        /// <summary>The guard in effect: <see cref="ResourceGuard"/> or the ambient one.</summary>
        private ResourceGuardMonitor? Guard => ResourceGuard ?? ResourceGuardScope.Current;

        private ResourceLimitException? _recordedStop;

        /// <summary>
        /// Runs the optimization loop. WP 7.5.5: a <see cref="ResourceLimitException"/> (wall time, disk, RAM) stops the loop
        /// cleanly: results CSV and <c>diagnose.json</c> (with <c>StopReason</c>) are written, the journal is left open for
        /// <c>--resume</c>, and the exception propagates to the caller, which records the stop in <c>run-info.json</c> /
        /// <c>workflow-state.json</c>.
        /// </summary>
        public void RunOptimization()
        {
            using IDisposable? scope = ResourceGuard != null && !ReferenceEquals(ResourceGuardScope.Current, ResourceGuard)
                ? ResourceGuardScope.Activate(ResourceGuard)
                : null;
            try
            {
                Guard?.EnsureWallTimeAvailableAtStart();
                RunOptimizationCore();
            }
            catch (ResourceLimitException stop)
            {
                RecordResourceStop(stop);
                throw;
            }
            finally
            {
                Guard?.Checkpoint();
            }
        }

        /// <summary>
        /// WP 7.5.5: saves everything evaluated so far (results CSV, <c>diagnose.json</c> with <c>StopReason</c>) and prints
        /// the stop banner. The journal is deliberately not marked completed, so <c>--resume</c> continues the run.
        /// </summary>
        public void RecordResourceStop(ResourceLimitException stop)
        {
            ArgumentNullException.ThrowIfNull(stop);
            if (ReferenceEquals(_recordedStop, stop)) return; // idempotent: callers up the stack may record it again
            _recordedStop = stop;
            try { _context.ExportToCsv(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                SimulationLog.Warning($"Could not save results after the resource stop: {ex.Message}");
            }
            DiagnoseWriter.TryWrite(_context, OutcomeProvider?.Invoke(_context), SpecVersion, stop, Guard?.ElapsedSeconds);
            SimulationLog.PrintBanner($"RUN STOPPED: {stop.StopReason}", "Hard resource guard (WP 7.5.5); the run can be continued with --resume.");
            Console.WriteLine(stop.Message);
        }

        private void RunOptimizationCore()
        {
            Console.WriteLine($"{OutputConventions.SystemTag} Using optimization algorithm: {_optimizer.Name}");
            Console.WriteLine($"{OutputConventions.SystemTag} Project: {_context.Project.ProjectName}");
            Console.WriteLine($"{OutputConventions.SystemTag} Solver(s): {string.Join(", ", _stages.Select(s => s.Solver.Name))}");

            // Automatic stop (09.11.2026). Invalid settings abort here before the first evaluation.
            AutoStopConfig autoStop = _context.Config.AutoStop ?? new AutoStopConfig();
            bool autoStopEnabled = AutoStop.IsEnabled(autoStop);
            if (autoStopEnabled)
                Console.WriteLine(
                    $"{OutputConventions.SystemTag} Automatic stop: enabled (minimum improvement {autoStop.MinImprovement * 100:0.##} % "
                    + $"over the last {autoStop.WindowVariants} variants; at most "
                    + $"{_context.Config.MaxIterations} x {_context.Config.VariantsPerIteration} variants)");

            MultiFidelityConfig mf = _context.Config.MultiFidelity ?? new MultiFidelityConfig();
            bool twoStageEnabled = MultiFidelitySelector.IsTwoStageEnabled(mf);
            if (twoStageEnabled)
            {
                string iterCapText = mf.CoarseMaxIterations > 0
                    ? $", max solver iterations {mf.CoarseMaxIterations}"
                    : "";
                Console.WriteLine(
                    $"{OutputConventions.SystemTag} Multi-fidelity TwoStageFilter: enabled "
                    + $"(coarse mesh x{mf.CoarseMeshFactor.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}"
                    + $"{iterCapText}, promote top {mf.PromoteTopK} / {mf.PromoteTopFraction * 100:0.##} %)");

                foreach (string warning in MultiFidelitySelector.GetStartupWarnings(
                    _context.Config,
                    _stages.Select(s => s.Solver.Name).ToList(),
                    _optimizer.Name))
                {
                    Console.WriteLine($"{OutputConventions.WarningTag} {warning}");
                }
            }

            // Run-time forecast (time-estimation plan): sliding window, per-iteration validation,
            // and final fine verification are all accounted for.
            var estimator = new RunTimeEstimator(_context.Config, MeshDimensions, autoStopEnabled);

            // Winner of the last completed iteration. Kept only for the closing summary — the
            // OVERALL champion is determined across the entire history (TODO-15), not the last iteration.
            ModelRecord? lastIterationWinner = null;

            // Required metrics are checked once on the first variant that completes without failure
            // (see EnsureRequiredMetrics).
            bool requiredMetricsChecked = false;

            // Phase 6 (6A.5): baseline evaluation (run 0) of the reference design before the optimizer proposes anything,
            // so every later variant can be judged against it (honest outcome classification).
            if (BaselineParameters != null && !_context.History.Any(r => r.Iteration == BaselineIteration && r.Variant == 0))
            {
                SimulationLog.PrintBanner("BASELINE (RUN 0)", "Reference design from the brief, evaluated with the same pipeline as every variant.");
                BeforeEvaluation?.Invoke();
                var baselineParams = new Dictionary<string, float>(BaselineParameters);
                SimulationLog.PrintVariantHeader(BaselineIteration, _context.Config.MaxIterations, 0, _context.Config.VariantsPerIteration);
                SimulationLog.PrintGeneLine(baselineParams);
                ModelRecord baseline = RunPipeline(baselineParams, BaselineIteration, 0);
                EvaluateAndRecordVariant(baseline, new List<ModelRecord>(), ref requiredMetricsChecked);
            }

            // =========================================================
            // OUTER LOOP: ITERATIONS (e.g., generations)
            // =========================================================
            for (int iter = 1; iter <= _context.Config.MaxIterations; iter++)
            {
                if (IsRedundantFixedBaselineRun(iter))
                {
                    Console.WriteLine(
                        $"{OutputConventions.SystemTag} Skipping Gen1/Var1: MaxIterations = 1, VariantsPerIteration = 1 and no free parameter, "
                        + "so it would repeat the baseline (run 0) identically.");
                    break;
                }

                Guard?.ThrowIfAnyExceeded(); // WP 7.5.5: wall time, disk, RAM before every iteration
                SimulationLog.PrintIterationBanner(iter, _context.Config.MaxIterations);

                List<ModelRecord> evaluationPool;
                if (!twoStageEnabled)
                {
                    var currentIterationRecords = new List<ModelRecord>();
                    for (int var = 1; var <= _context.Config.VariantsPerIteration; var++)
                    {
                        Stopwatch timer = Stopwatch.StartNew();

                        // 1. Generate parameters from the optimization algorithm
                        BeforeEvaluation?.Invoke(); // Phase 6 (6A.5): SpecChangePolicy pause
                        var activeParams = _optimizer.GenerateParameters(_context, iter, var, _context.Config.VariantsPerIteration);

                        SimulationLog.PrintVariantHeader(iter, _context.Config.MaxIterations, var, _context.Config.VariantsPerIteration);
                        SimulationLog.PrintGeneLine(activeParams);

                        // 2.-6. Core pipeline (scaling -> geometry -> mesh -> solver)
                        double? proposedFidelity = (_optimizer as IFidelityAwareOptimizer)?.LastProposedFidelity;
                        bool routeCoarse = proposedFidelity.HasValue
                            && double.IsFinite(proposedFidelity.Value)
                            && proposedFidelity.Value < 0.999;

                        ModelRecord record;
                        if (routeCoarse)
                        {
                            float coarseFactor = MultiFidelitySelector.ComputeCoarseFactor(_context.EffectiveMeshRefinementFactor, mf);
                            int? coarseMaxIter = mf.CoarseMaxIterations > 0 ? mf.CoarseMaxIterations : null;
                            record = RunPipeline(
                                activeParams,
                                iter,
                                var,
                                customRefinementFactor: coarseFactor,
                                customTag: "Coarse",
                                customFidelityLevel: FidelityLevels.Coarse,
                                customMaxSolverIterations: coarseMaxIter);
                        }
                        else
                        {
                            record = RunPipeline(activeParams, iter, var);
                        }
                        bool replayed = LastCallWasReplayed;

                        EvaluateAndRecordVariant(record, currentIterationRecords, ref requiredMetricsChecked);
                        UpdateTimer(timer, replayed, record, estimator, iter, var);
                    }

                    evaluationPool = currentIterationRecords;
                }
                else
                {
                    float coarseFactor = MultiFidelitySelector.ComputeCoarseFactor(_context.EffectiveMeshRefinementFactor, mf);
                    int? coarseMaxIter = mf.CoarseMaxIterations > 0 ? mf.CoarseMaxIterations : null;
                    var coarseRecords = new List<ModelRecord>();

                    // Stage 1: Coarse screening across all VariantsPerIteration
                    for (int var = 1; var <= _context.Config.VariantsPerIteration; var++)
                    {
                        Stopwatch timer = Stopwatch.StartNew();

                        BeforeEvaluation?.Invoke(); // Phase 6 (6A.5): SpecChangePolicy pause
                        var activeParams = _optimizer.GenerateParameters(_context, iter, var, _context.Config.VariantsPerIteration);

                        SimulationLog.PrintVariantHeader(iter, _context.Config.MaxIterations, var, _context.Config.VariantsPerIteration);
                        SimulationLog.PrintGeneLine(activeParams);

                        ModelRecord record = RunPipeline(
                            activeParams,
                            iter,
                            var,
                            customRefinementFactor: coarseFactor,
                            customTag: "Coarse",
                            customFidelityLevel: FidelityLevels.Coarse,
                            customMaxSolverIterations: coarseMaxIter);
                        bool replayed = LastCallWasReplayed;

                        EvaluateAndRecordVariant(record, coarseRecords, ref requiredMetricsChecked);
                        UpdateTimer(timer, replayed, record, estimator, iter, var);
                    }

                    // Stage 2: Promote top coarse candidates to full fidelity
                    IReadOnlyList<ModelRecord> promotedSource = MultiFidelitySelector.SelectForPromotion(coarseRecords, mf);
                    var promotedRecords = new List<ModelRecord>();

                    if (promotedSource.Count > 0)
                    {
                        string promotedSummary = string.Join(", ", promotedSource.Select(r => $"Var{r.Variant} (Score={r.Fitness:F4})"));
                        Console.WriteLine($"[MULTI-FIDELITY] Stage 1 -> Stage 2: promoting {promotedSource.Count}/{coarseRecords.Count} candidate(s): {promotedSummary}");
                    }
                    else
                    {
                        Console.WriteLine($"[MULTI-FIDELITY] Stage 1 -> Stage 2: no eligible coarse candidates to promote in iteration {iter}.");
                    }

                    foreach (ModelRecord src in promotedSource)
                    {
                        SimulationLog.Detail($"[MULTI-FIDELITY] Promoting Gen{iter}_Var{src.Variant} to full fidelity (factor {_context.EffectiveMeshRefinementFactor:0.##})...");

                        ModelRecord fineRecord = RunPipeline(
                            new Dictionary<string, float>(src.ActiveParameters),
                            iter,
                            src.Variant,
                            customRefinementFactor: null,
                            customTag: "Stage2",
                            customFidelityLevel: FidelityLevels.High,
                            customMaxSolverIterations: null);

                        EvaluateAndRecordVariant(fineRecord, promotedRecords, ref requiredMetricsChecked);
                    }

                    if (promotedSource.Count > 0 && promotedRecords.Count > 0)
                    {
                        StageComparisonReport comparison = MultiFidelitySelector.CompareStage1AndStage2(promotedSource, promotedRecords);
                        Console.WriteLine(comparison.SummaryLine);
                        if (!string.IsNullOrWhiteSpace(comparison.WarningLine))
                        {
                            Console.WriteLine($"{OutputConventions.WarningTag} {comparison.WarningLine}");
                        }
                    }

                    evaluationPool = promotedRecords.Count > 0 ? promotedRecords : coarseRecords;
                }

                // =========================================================
                // EVALUATION & VALIDATION
                // =========================================================
                // 1. Algorithm scores the iteration's variants and picks the best
                _optimizer.EvaluateAndSelectBest(evaluationPool, _context);

                // 2. Apply stability validator (bouncer) — never bounce Coarse candidates against High re-simulations
                List<ModelRecord> nonCoarsePool = evaluationPool
                    .Where(r => !FidelityLevels.IsCoarse(r.FidelityLevel))
                    .ToList();
                ModelRecord trueWinner;
                if (nonCoarsePool.Count > 0)
                {
                    trueWinner = _validator.ValidateChampion(
                        nonCoarsePool,
                        _context.Config,
                        (testParams) => ResimulateForValidation(testParams, iter));

                    // 2a. Optional per-iteration fine verification (Mode = "EachIteration", TODO-43)
                    ChampionFineVerifier.VerifyIterationWinner(
                        trueWinner,
                        iter,
                        _context,
                        (p, f, t) => FineVerification != null
                            ? FineVerification.Run(p, iter, ValidationVariantNumber, t)
                            : RunPipeline(p, iter, ValidationVariantNumber, f, t, customFidelityLevel: FidelityLevels.Verification),
                        r => _optimizer.EvaluateAndSelectBest(new List<ModelRecord> { r }, _context),
                        _requiredMetrics,
                        FineVerification);
                }
                else
                {
                    trueWinner = SelectBestRecord(evaluationPool) ?? evaluationPool[0];
                }

                lastIterationWinner = trueWinner;

                _context.ExportToCsv();
                if (_context.Config.Storage?.ExportDatasetManifest == true)
                {
                    DatasetManifestWriter.WriteManifest(_context.WorkingDirectory, _context, _context.History);
                }
                DiagnoseWriter.TryWrite(_context, OutcomeProvider?.Invoke(_context), SpecVersion); // Phase 6 (6A.2), SI-6

                RunScheduledJanitor("EachIteration");

                SimulationLog.PrintIterationSummary(iter, _context.Config.MaxIterations, evaluationPool, trueWinner);
                SimulationLog.PrintTimeForecast(estimator.Estimate(iter, _context.Config.VariantsPerIteration, iterationFinished: true), DateTime.Now);

                // Report immediately if the champion sits on a parameter bound rather than waiting until
                // the very end (after fine verification, or never if stopped manually).
                PrintBoundaryHint(trueWinner, iter);

                // Automatic stop: only between iterations, never mid-generation.
                if (autoStopEnabled && iter < _context.Config.MaxIterations)
                {
                    IReadOnlyList<ModelRecord> autoStopHistory = _context.History.Any(r => !FidelityLevels.IsCoarse(r.FidelityLevel))
                        ? _context.History.Where(r => !FidelityLevels.IsCoarse(r.FidelityLevel)).ToList()
                        : _context.History;
                    int minInit = ResolveDefaultMinInitialValidVariants();
                    AutoStopDecision decision = AutoStop.Evaluate(
                        autoStopHistory, autoStop, objectives: null, minInitialValidVariants: minInit);
                    if (decision.Stop)
                    {
                        SimulationLog.PrintBanner(
                            $"AUTOMATIC STOP AFTER ITERATION {iter} OF {_context.Config.MaxIterations}",
                            "Optimization progress is no longer improving sufficiently (AutoStop).");
                        Console.WriteLine($"{OutputConventions.AutoStopTag} {decision.Message}");
                        break;
                    }
                    Console.WriteLine($"{OutputConventions.AutoStopTag} {decision.Message}");
                }

                if (iter < _context.Config.MaxIterations)
                {
                    // 3. Prepare algorithm for the next iteration
                    _optimizer.PrepareNextIteration(_context, evaluationPool, trueWinner);
                }
            }

            // Final verification (Mode = "Final" or "FinalTopN", TODO-43)
            ChampionFineVerifier.VerifyFinal(
                _context,
                (p, f, t) => FineVerification != null
                    ? FineVerification.Run(p, ValidationVariantNumber, ValidationVariantNumber, t)
                    : RunPipeline(p, ValidationVariantNumber, ValidationVariantNumber, f, t, customFidelityLevel: FidelityLevels.Verification),
                r => _optimizer.EvaluateAndSelectBest(new List<ModelRecord> { r }, _context),
                _requiredMetrics,
                FineVerification);

            // Best record across the ENTIRE run, not just the last iteration's winner:
            // with EA they are usually the same, while with RSM/DoE they often differ.
            FinishOptimization(SelectBestRecord(_context.History), lastIterationWinner);

            if (_context.Config.Storage?.ExportDatasetManifest == true)
            {
                DatasetManifestWriter.WriteManifest(_context.WorkingDirectory, _context, _context.History);
            }

            RunScheduledJanitor("PostWorkflow");

            DiagnoseWriter.TryWrite(_context, OutcomeProvider?.Invoke(_context), SpecVersion); // Phase 6 (6A.2): final diagnostics; SI-6
        }

        /// <summary>
        /// True when Gen1/Var1 would evaluate the very same design as the baseline (run 0) a second time:
        /// a baseline record exists, the run is exactly one iteration of one variant, and no parameter is free
        /// (no parameters at all, or every parameter has <c>Min == Max</c> bounds). A parameter without bounds counts as
        /// free (some algorithms derive their own range), so real searches keep their existing behavior.
        /// </summary>
        private bool IsRedundantFixedBaselineRun(int iteration)
        {
            if (iteration != 1 || _context.Config.MaxIterations != 1 || _context.Config.VariantsPerIteration != 1)
                return false;
            if (!_context.History.Any(r => r.Iteration == BaselineIteration && r.Variant == 0 && !r.SimulationFailed))
                return false;

            foreach (string name in _context.CurrentBaseParameters.Keys)
            {
                if (!_context.Project.ParameterBounds.TryGetValue(name, out var bounds) || bounds.Min != bounds.Max)
                    return false;
            }
            return true;
        }

        private void RunScheduledJanitor(string trigger)
        {
            StorageConfig storage = _context.Config.Storage ?? new StorageConfig();
            if (!string.Equals((storage.JanitorSchedule ?? "Off").Trim(), trigger, StringComparison.OrdinalIgnoreCase))
                return;

            JanitorReport report = ArtifactJanitor.Prune(_context.WorkingDirectory, _context.History, storage, PinRegistry, dryRun: false);
            if (report.VariantsPruned > 0 || report.Warnings.Count > 0)
            {
                double freedMb = report.BytesFreed / (1024.0 * 1024.0);
                Console.WriteLine(
                    $"[JANITOR] ({trigger}) Pruned {report.VariantsPruned}/{report.VariantsScanned} variant(s), "
                    + $"protected {report.VariantsProtected}, freed {freedMb:F1} MB.");
                foreach (string w in report.Warnings)
                    SimulationLog.Warning($"[JANITOR] {w}");
            }
        }

        private void EvaluateAndRecordVariant(ModelRecord record, List<ModelRecord> targetList, ref bool requiredMetricsChecked)
        {
            if (!record.SimulationFailed)
            {
                _optimizer.EvaluateAndSelectBest(new List<ModelRecord> { record }, _context);
            }

            if (!requiredMetricsChecked && !record.SimulationFailed && !record.IsPreConstraintInfeasible)
            {
                requiredMetricsChecked = true;
                EnsureRequiredMetrics(record);
            }

            if (SpecVersion != null) record.SpecVersion = SpecVersion; // Phase 6 (6A.5)
            _context.History.Add(record);
            targetList.Add(record);
            _context.ExportToCsv();

            SimulationLog.PrintVariantResult(record);
            SimulationLog.PrintVariantDiagnostics(record);
        }

        /// <summary>
        /// Returns the record with the highest fitness, preferring valid feasible records over
        /// infeasible, disqualified, or failed ones. Ties break in favor of the earlier record for
        /// reproducibility. Returns <c>null</c> if the sequence is empty.
        /// </summary>
        public static ModelRecord? SelectBestRecord(IEnumerable<ModelRecord> records)
        {
            ModelRecord? best = null;
            int bestTier = -1;

            foreach (var record in records)
            {
                int tier = SelectionTier(record);
                if (best == null || tier > bestTier)
                {
                    best = record;
                    bestTier = tier;
                    continue;
                }

                if (tier == bestTier)
                {
                    bool currentFinite = float.IsFinite(record.Fitness);
                    bool bestFinite = float.IsFinite(best.Fitness);
                    if ((currentFinite && !bestFinite) || (record.Fitness > best.Fitness))
                    {
                        best = record;
                    }
                }
            }

            return best;
        }

        private static int SelectionTier(ModelRecord record)
        {
            bool highOrBetter = !FidelityLevels.IsCoarse(record.FidelityLevel);
            if (!record.SimulationFailed && !record.Disqualified && record.Feasible) return highOrBetter ? 6 : 5;
            if (!record.SimulationFailed && !record.Disqualified) return highOrBetter ? 4 : 3;
            if (!record.SimulationFailed) return highOrBetter ? 2 : 1;
            return 0;
        }

        /// <summary>
        /// Verifies that the record contains all metrics required by the project's
        /// <see cref="IFitnessCalculator"/>, aborting otherwise (TODO-26).
        ///
        /// <para>
        /// Deliberately checked only after the first variant: before that, no metrics exist because
        /// they come from geometry and solver. Also checked only on a non-failed record so a single
        /// SU2 crash in variant 1 is not misreported as a configuration error. If every variant fails,
        /// the solver has already reported the underlying issue.
        /// </para>
        /// </summary>
        /// <exception cref="InvalidOperationException">A required metric is missing.</exception>
        private void EnsureRequiredMetrics(ModelRecord record)
        {
            if (_requiredMetrics.Count == 0) return;

            var missing = _requiredMetrics.Where(name => !record.PassiveParameters.ContainsKey(name)).ToList();
            if (missing.Count == 0) return;

            string present = record.PassiveParameters.Count == 0
                ? "(none)"
                : string.Join(", ", record.PassiveParameters.Keys);

            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} After the first evaluated variant, required metric(s) "
                + $"{string.Join(", ", missing)} are missing; fitness cannot be computed without them. "
                + $"Present: {present}. "
                + "Geometry metrics are reported by the project's IGeometryGenerator via AddMetric(...); "
                + "solver quantities come from 'ResultMetrics' in su2.json. "
                + "Aborting here rather than running the entire optimization with a fallback fitness.");
        }

        /// <summary>
        /// Callback for the model validator: executes a full re-simulation with the given parameters
        /// through the same pipeline as a regular variant, using variant number 99 and without adding
        /// to the history.
        /// </summary>
        private ModelRecord ResimulateForValidation(Dictionary<string, float> testParams, int iteration)
        {
            return RunPipeline(testParams, iteration, ValidationVariantNumber);
        }

        /// <summary>
        /// Evaluates a single variant through the full pipeline and optionally computes its fitness/objectives.
        /// Optional <paramref name="seedArtifacts"/> pre-populates <see cref="ModelRecord.Artifacts"/> (for example,
        /// transformed or topology-optimized geometry from an upstream workflow step). Optional
        /// <paramref name="seedMetrics"/> pre-populates <see cref="ModelRecord.PassiveParameters"/> before the solver
        /// stages run (without overwriting keys the pipeline sets itself), so metric-driven inputs such as FEM
        /// <c>LoadFromMetrics</c> can read upstream metrics.
        /// </summary>
        public ModelRecord EvaluateVariant(
            Dictionary<string, float> parameters,
            int iteration,
            int variant,
            bool evaluateFitness = true,
            IReadOnlyDictionary<string, string>? seedArtifacts = null,
            IReadOnlyDictionary<string, float>? seedMetrics = null,
            string? customTag = null)
        {
            // customTag (WP 7.5-FEM.2B): repeated evaluations of the same candidate (feedback cycles) get their own run tag,
            // so meshes, case directories and journal entries of different cycles never collide or replay each other.
            ModelRecord record = RunPipeline(parameters, iteration, variant, customTag: customTag, seedArtifacts: seedArtifacts, seedMetrics: seedMetrics);
            if (evaluateFitness && !record.SimulationFailed)
            {
                _optimizer.EvaluateAndSelectBest(new List<ModelRecord> { record }, _context);
            }

            return record;
        }

        /// <summary>
        /// Core evaluation pipeline for one parameter set:
        /// scaling (rubber-band) -> geometry -> metrics -> meshing -> solver chain.
        /// Optionally supports temporary mesh factor and tag overrides (TODO-42/43).
        /// Returns a populated <see cref="ModelRecord"/>; fitness is intentionally not computed here,
        /// leaving that to the optimization algorithm or validator.
        /// </summary>
        public ModelRecord RunPipeline(
            Dictionary<string, float> parameters,
            int iteration,
            int variant,
            float? customRefinementFactor = null,
            string? customTag = null,
            string? customFidelityLevel = null,
            int? customMaxSolverIterations = null,
            IReadOnlyDictionary<string, string>? seedArtifacts = null,
            IReadOnlyDictionary<string, float>? seedMetrics = null)
        {
            float oldFactor = _context.EffectiveMeshRefinementFactor;
            string oldTag = _context.CurrentRunTag;
            string oldFidelity = _context.CurrentFidelityLevel;
            int? oldMaxIterations = _context.CurrentMaxSolverIterations;

            try
            {
                if (customRefinementFactor.HasValue)
                {
                    _context.EffectiveMeshRefinementFactor = customRefinementFactor.Value;
                }
                if (customTag != null)
                {
                    _context.CurrentRunTag = customTag;
                }
                if (!string.IsNullOrWhiteSpace(customFidelityLevel))
                {
                    _context.CurrentFidelityLevel = customFidelityLevel;
                }
                _context.CurrentMaxSolverIterations = customMaxSolverIterations;

                string fidelityLevel = string.IsNullOrWhiteSpace(_context.CurrentFidelityLevel)
                    ? FidelityLevels.High
                    : _context.CurrentFidelityLevel;

                LastCallWasReplayed = false;
                LastCallDurationSeconds = null;
                if (_journal == null)
                {
                    Guard?.ThrowIfAnyExceeded(); // WP 7.5.5: before every real evaluation
                    var directStopwatch = Stopwatch.StartNew();
                    ModelRecord directRecord = RunPipelineCore(parameters, iteration, variant, seedArtifacts, seedMetrics);
                    directStopwatch.Stop();
                    AfterEvaluationGuards();
                    double directElapsed = directStopwatch.Elapsed.TotalSeconds;
                    LastCallDurationSeconds = directElapsed;
                    directRecord.WallTimeSeconds = double.IsFinite(directElapsed) && directElapsed >= 0.0
                        ? directElapsed
                        : null;
                    return directRecord;
                }

                // Resume (TODO-51): check journal first; otherwise execute and append.
                // Factor and tag here already reflect overrides (after TODO-42/43).
                float factor = _context.EffectiveMeshRefinementFactor;
                string tag = _context.CurrentRunTag ?? "";

                if (_journal.TryReplay(iteration, variant, factor, tag, parameters, out ModelRecord? replayed, fidelityLevel)
                    && replayed != null)
                {
                    LastCallWasReplayed = true;
                    LastCallDurationSeconds = _journal.LastReplayedDurationSeconds;
                    if (!replayed.WallTimeSeconds.HasValue
                        && _journal.LastReplayedDurationSeconds is double replayedSec
                        && double.IsFinite(replayedSec)
                        && replayedSec >= 0.0)
                    {
                        replayed.WallTimeSeconds = replayedSec;
                    }
                    return replayed;
                }

                // WP 7.5.5: guards only before real evaluations; replayed ones cost no time, RAM or disk.
                Guard?.ThrowIfAnyExceeded();
                var sw = Stopwatch.StartNew();
                ModelRecord record = RunPipelineCore(parameters, iteration, variant, seedArtifacts, seedMetrics);
                sw.Stop();
                double elapsedSeconds = sw.Elapsed.TotalSeconds;
                LastCallDurationSeconds = elapsedSeconds;
                record.WallTimeSeconds = double.IsFinite(elapsedSeconds) && elapsedSeconds >= 0.0
                    ? elapsedSeconds
                    : null;

                // WP 7.5.5: an evaluation cut short by a guard (solver killed for RAM / wall time) is not a real result:
                // it is NOT journaled, so --resume evaluates it again.
                Guard?.ThrowIfTripped();

                // Record immediately upon return before callers mutate the record.
                _journal.Append(iteration, variant, factor, tag, parameters, record, elapsedSeconds, fidelityLevel);
                AfterEvaluationGuards();
                return record;
            }
            finally
            {
                _context.EffectiveMeshRefinementFactor = oldFactor;
                _context.CurrentRunTag = oldTag;
                _context.CurrentFidelityLevel = oldFidelity;
                _context.CurrentMaxSolverIterations = oldMaxIterations;
            }
        }

        /// <summary>
        /// WP 7.5.5: after a real (heavy) evaluation: persist the cumulative wall time, re-raise a breach recorded while the
        /// solver ran, and run a forced (unthrottled) disk check before anything else is written.
        /// </summary>
        private void AfterEvaluationGuards()
        {
            ResourceGuardMonitor? guard = Guard;
            if (guard == null) return;
            guard.Checkpoint();
            guard.ThrowIfTripped();
            guard.ThrowIfDiskExceeded(force: true);
        }

        private ModelRecord RunPipelineCore(
            Dictionary<string, float> parameters,
            int iteration,
            int variant,
            IReadOnlyDictionary<string, string>? seedArtifacts = null,
            IReadOnlyDictionary<string, float>? seedMetrics = null)
        {
            // Rubber-band scaling using the project's dimensional parameters.
            // When disabled, Create() returns a neutral identity instance (ShrinkFactor = 1).
            RubberBandScaler scaler = RubberBandScaler.Create(
                _context.Config.UseRubberBandScaler,
                parameters,
                _context.Project.DimensionalParameters,
                _context.Config.TargetPicoGkSize);

            ModelRecord record = new ModelRecord
            {
                Iteration = iteration,
                Variant = variant,
                ActiveParameters = parameters,
                FidelityLevel = string.IsNullOrWhiteSpace(_context.CurrentFidelityLevel)
                    ? FidelityLevels.High
                    : _context.CurrentFidelityLevel
            };
            record.PassiveParameters["MeshRefinementFactor"] = _context.EffectiveMeshRefinementFactor;

            // Upstream metrics (Level-2 Evaluate steps) are visible to the solver stages, e.g. FEM LoadFromMetrics.
            // Keys the pipeline already set (MeshRefinementFactor, later geometry metrics, ScaleFactor) win.
            if (seedMetrics != null)
            {
                foreach (var kvp in seedMetrics)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !record.PassiveParameters.ContainsKey(kvp.Key))
                        record.PassiveParameters[kvp.Key] = kvp.Value;
                }
            }

            if (seedArtifacts != null && seedArtifacts.Count > 0)
            {
                foreach (var kvp in seedArtifacts)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        record.Artifacts[kvp.Key] = kvp.Value;
                    }
                }
            }

            SimulationConfig effectiveConfig = _context.CurrentMaxSolverIterations.HasValue && _context.CurrentMaxSolverIterations.Value > 0
                ? _context.Config.WithMaxIterationsCap(_context.CurrentMaxSolverIterations.Value)
                : _context.Config;

            bool allStageGeometriesSeeded = seedArtifacts != null && seedArtifacts.Count > 0 && _stages.Length > 0
                && _stages.All(s =>
                {
                    string key = string.IsNullOrWhiteSpace(s.InputGeometryArtifactKey)
                        ? OutputConventions.PrimaryGeometryArtifactKey
                        : s.InputGeometryArtifactKey;
                    return record.Artifacts.TryGetValue(key, out string? p) && !string.IsNullOrWhiteSpace(p);
                });

            // A stage that names its own InputGeometry key must never be fed the upstream primary geometry in its
            // place: if the seed lacks that key the geometry is not treated as seeded (it is regenerated) and we say so.
            if (!allStageGeometriesSeeded && seedArtifacts != null && seedArtifacts.Count > 0)
            {
                foreach (SolverStage s in _stages)
                {
                    string? explicitKey = s.InputGeometryArtifactKey;
                    if (string.IsNullOrWhiteSpace(explicitKey)
                        || string.Equals(explicitKey, OutputConventions.PrimaryGeometryArtifactKey, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (record.Artifacts.TryGetValue(explicitKey, out string? seeded) && !string.IsNullOrWhiteSpace(seeded))
                        continue;
                    SimulationLog.Warning(
                        $"Stage '{s.Id}' reads InputGeometry '{explicitKey}', which the upstream step did not produce "
                        + $"(seeded artifacts: {string.Join(", ", seedArtifacts.Keys)}); the upstream primary geometry is NOT substituted.");
                }
            }

            GeometryResult geoResult;
            if (allStageGeometriesSeeded)
            {
                string primaryPath = record.Artifacts.TryGetValue(OutputConventions.PrimaryGeometryArtifactKey, out string? prim)
                    && !string.IsNullOrWhiteSpace(prim)
                    ? prim
                    : record.Artifacts[string.IsNullOrWhiteSpace(_stages[0].InputGeometryArtifactKey)
                        ? OutputConventions.PrimaryGeometryArtifactKey
                        : _stages[0].InputGeometryArtifactKey];
                record.StlPath = primaryPath;
                geoResult = new GeometryResult { StlPath = primaryPath };
                foreach (var kvp in record.Artifacts)
                {
                    if (kvp.Key.StartsWith("Patch_", StringComparison.OrdinalIgnoreCase) && kvp.Key.Length > "Patch_".Length)
                    {
                        string patchName = kvp.Key.Substring("Patch_".Length);
                        geoResult.SurfacePatches[patchName] = kvp.Value;
                    }
                    else if (kvp.Key.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase))
                    {
                        geoResult.NamedGeometries[kvp.Key] = kvp.Value;
                    }
                }

                if (record.Artifacts.TryGetValue(OutputConventions.ZonesManifestArtifactKey, out string? zonesManifestPath)
                    && !string.IsNullOrWhiteSpace(zonesManifestPath)
                    && File.Exists(zonesManifestPath))
                {
                    var rehydratedZones = JsonSerializer.Deserialize<List<BoundaryZoneSpec>>(
                        File.ReadAllText(zonesManifestPath),
                        ZonesJsonOptions);
                    if (rehydratedZones != null && rehydratedZones.Count > 0)
                    {
                        geoResult.BoundaryZones.AddRange(rehydratedZones);
                    }
                }
            }
            else
            {
                // Generate geometry (IGeometryGenerator) -> GeometryResult
                geoResult = _geometry.GenerateAndExport(
                    iteration, variant,
                    scaler.ShrunkParameters,
                    _context.WorkingDirectory,
                    _context.Config);

                record.StlPath = geoResult.StlPath;
                if (!record.Artifacts.ContainsKey(OutputConventions.PrimaryGeometryArtifactKey))
                {
                    record.Artifacts[OutputConventions.PrimaryGeometryArtifactKey] = geoResult.StlPath;
                }

                if (geoResult.NamedGeometries.Count > 0)
                {
                    foreach (var kvp in geoResult.NamedGeometries)
                    {
                        if (!record.Artifacts.ContainsKey(kvp.Key))
                        {
                            record.Artifacts[kvp.Key] = kvp.Value;
                        }
                    }
                }

                if (geoResult.HasSurfacePatches)
                {
                    foreach (var kvp in geoResult.SurfacePatches)
                    {
                        record.Artifacts[$"Patch_{kvp.Key}"] = kvp.Value;
                    }
                }

                if (geoResult.BoundaryZones.Count > 0)
                {
                    Directory.CreateDirectory(_context.WorkingDirectory);
                    string zonesPath = Path.Combine(_context.WorkingDirectory, $"zones_Gen{iteration}_Var{variant}.json");
                    File.WriteAllText(zonesPath, JsonSerializer.Serialize(geoResult.BoundaryZones, ZonesJsonOptions));
                    record.Artifacts[OutputConventions.ZonesManifestArtifactKey] = zonesPath;
                }
            }

            // Transfer metrics from GeometryResult to record and restore physical scale
            ApplyGeometryMetrics(record, geoResult, scaler);
            record.PassiveParameters["ScaleFactor"] = scaler.ShrinkFactor;

            SimulationLog.PrintGeometry(geoResult.StlPath, record.PassiveParameters);

            if (_geometryConstraints != null)
            {
                IReadOnlyList<ConstraintEvaluation> preConstraints = _geometryConstraints.EvaluateGeometryConstraints(record, _context.Project);
                if (preConstraints != null && preConstraints.Count > 0)
                {
                    foreach (ConstraintEvaluation constraint in preConstraints)
                    {
                        record.Constraints.Add(constraint.IsPreSolve ? constraint : constraint with { IsPreSolve = true });
                    }

                    var violated = record.Constraints.Where(c => c.IsPreSolve && !c.IsSatisfied).ToList();
                    if (violated.Count > 0)
                    {
                        record.Feasible = false;
                        record.FailedStage = EvaluationFailureStage.PreConstraint;
                        record.SimulationFailed = false;
                        string violatedNames = string.Join(
                            ", ",
                            violated.Select(c => $"{c.Name} (margin {c.Margin.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)})"));
                        SimulationLog.Warning($"Pre-CFD constraint violated ({violatedNames}) — skipping meshing and solver.");
                        return record;
                    }
                }
            }

            try
            {
                // Snapshot pre-stage geometry/context metrics so each stage's solver can read them
                // (e.g., FrontalArea, Chord, ScaleFactor) without re-prefixing them on merge.
                var basePassiveSnapshot = new Dictionary<string, float>(record.PassiveParameters, StringComparer.Ordinal);

                // Each stage meshes with its own mesher (or reuses an upstream stage mesh) and runs in a scoped buffer.
                var meshCache = new Dictionary<IMeshGenerator, string>(ReferenceEqualityComparer.Instance);
                var meshByStageId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var stageRecordsForCompaction = new List<(SolverStage Stage, ModelRecord StageRecord)>();

                foreach (var stage in _stages)
                {
                    string stageGeoPath = ResolveStageGeometryPath(stage, geoResult, record);

                    float stageRefinement = stage.RefinementFactorOverride
                        ?? (ResolveInheritedRefinement(stage) * (stage.RefinementFactorMultiplier ?? 1f));
                    int? stageMaxIter = stage.MaxSolverIterationsOverride ?? _context.CurrentMaxSolverIterations;
                    SimulationConfig stageConfig = stageMaxIter.HasValue && stageMaxIter.Value > 0
                        ? effectiveConfig.WithMaxIterationsCap(stageMaxIter.Value)
                        : effectiveConfig;
                    string stageTag = BuildStageTag(_context.CurrentRunTag, stage.Id);

                    var meshRequest = new MeshRequest(
                        stageGeoPath, iteration, variant,
                        stageConfig, scaler.ShrinkFactor,
                        _context.WorkingDirectory,
                        stageRefinement,
                        stageTag,
                        Geometry: geoResult,
                        MaxSolverIterations: stageMaxIter,
                        DeferMeshConvergenceCheck: _context.IsOptimizationLoopEvaluation);

                    string meshPath;
                    bool generatedNewMesh = false;

                    if (!string.IsNullOrWhiteSpace(stage.ReuseMeshFromStageId))
                    {
                        if (!meshByStageId.TryGetValue(stage.ReuseMeshFromStageId, out string? sourceMesh))
                        {
                            throw new InvalidOperationException(
                                $"Stage '{stage.Id}' requested mesh reuse from stage '{stage.ReuseMeshFromStageId}', "
                                + "but no mesh has been generated for that stage.");
                        }

                        meshPath = stage.Mesher is IMeshReuseAdapter reuseAdapter
                            ? reuseAdapter.PrepareReusedMesh(sourceMesh, meshRequest)
                            : sourceMesh;
                    }
                    else if (string.IsNullOrEmpty(stage.Id) && meshCache.TryGetValue(stage.Mesher, out string? cachedMesh))
                    {
                        meshPath = cachedMesh;
                    }
                    else
                    {
                        meshPath = stage.Mesher.GenerateMesh(meshRequest);
                        generatedNewMesh = true;
                    }

                    meshCache[stage.Mesher] = meshPath;
                    if (!string.IsNullOrEmpty(stage.Id))
                    {
                        meshByStageId[stage.Id] = meshPath;
                        record.Artifacts[$"{OutputConventions.MeshArtifactPrefix}{stage.Id}"] = meshPath;
                    }

                    // ModelRecord stores one mesh path — the one from the first stage.
                    if (string.IsNullOrEmpty(record.MeshPath)) record.MeshPath = meshPath;

                    // Scoped stage buffer: isolates stage metrics and captures newly written artifacts.
                    var stageRecord = new ModelRecord
                    {
                        Iteration = iteration,
                        Variant = variant,
                        ActiveParameters = record.ActiveParameters,
                        FidelityLevel = record.FidelityLevel,
                        StlPath = stageGeoPath,
                        MeshPath = meshPath,
                        PassiveParameters = new Dictionary<string, float>(basePassiveSnapshot, StringComparer.Ordinal),
                        Artifacts = new Dictionary<string, string>(record.Artifacts, StringComparer.OrdinalIgnoreCase)
                    };

                    var priorArtifacts = new Dictionary<string, string>(record.Artifacts, StringComparer.OrdinalIgnoreCase);
                    var stageEmittedKeys = new HashSet<string>(StringComparer.Ordinal);

                    if (generatedNewMesh)
                    {
                        // Mesh metrics (cell counts, layer count, thickness, fallback stage, ...) for CSV export
                        if (stage.Mesher is IMeshMetricsSource metricsSource)
                        {
                            foreach (var kvp in metricsSource.LastMeshMetrics)
                            {
                                stageRecord.PassiveParameters[kvp.Key] = kvp.Value;
                                stageEmittedKeys.Add(kvp.Key);
                            }
                        }

                        int cellCount = 0;
                        if (stageRecord.PassiveParameters.TryGetValue("MeshCells", out float reportedCells)
                            && float.IsFinite(reportedCells) && reportedCells > 0f)
                        {
                            cellCount = (int)MathF.Round(reportedCells);
                        }

                        // Cell limit (calibration or MaxCells3D safety cap during optimization):
                        // checked against MEASURED cell count before the solver runs.
                        bool isCalibrationLimit = _context.CellLimit > 0;
                        long effectiveCellLimit = isCalibrationLimit
                            ? _context.CellLimit
                            : _context.Config.MeshCalibration.MaxCells3D;
                        if (effectiveCellLimit > 0 && cellCount > effectiveCellLimit)
                        {
                            stageRecord.PassiveParameters[ModelRecord.CellLimitExceededKey] = 1f;
                            stageEmittedKeys.Add(ModelRecord.CellLimitExceededKey);
                            MergeStagePassiveParameters(record, stage, stageRecord, basePassiveSnapshot, stageEmittedKeys);

                            record.SimulationFailed = true;
                            record.FailedStage = EvaluationFailureStage.Mesh;
                            record.FailureReason = "CellLimitExceeded";
                            record.Feasible = false;
                            string limitLabel = isCalibrationLimit
                                ? "Cell limit (calibration)"
                                : "Safety cap (MeshCalibration.MaxCells3D)";
                            SimulationLog.Error(
                                $"{limitLabel} exceeded: {cellCount:N0} cells measured, limit {effectiveCellLimit:N0}. Skipping flow solver.");
                            break;
                        }
                    }

                    stage.Solver.Solve(meshPath, stageRecord, stageConfig, _context.WorkingDirectory);

                    MergeStagePassiveParameters(record, stage, stageRecord, basePassiveSnapshot, stageEmittedKeys);
                    MergeStageArtifacts(record, stage, stageRecord, priorArtifacts);
                    stageRecordsForCompaction.Add((stage, stageRecord));

                    if (stageRecord.SimulationFailed)
                    {
                        record.SimulationFailed = true;
                        record.Feasible = false;
                        if (record.FailedStage == EvaluationFailureStage.None)
                        {
                            record.FailedStage = stageRecord.FailedStage != EvaluationFailureStage.None
                                ? stageRecord.FailedStage
                                : EvaluationFailureStage.Solver;
                        }
                        if (string.IsNullOrWhiteSpace(record.FailureReason))
                        {
                            record.FailureReason = stageRecord.FailureReason;
                        }

                        bool abortOnFail = stage.Gate?.AbortOnStageFailure ?? true;
                        if (abortOnFail)
                            break;
                    }

                    if (stage.Gate != null && stage.Gate.RequireConstraints.Count > 0)
                    {
                        bool gateViolated = EvaluateStageGate(stage, stageRecord, record);
                        if (gateViolated)
                        {
                            record.Feasible = false;
                            record.FailedStage = EvaluationFailureStage.StageGate;
                            string stageLabel = string.IsNullOrEmpty(stage.Id) ? "Stage" : stage.Id;
                            record.FailureReason = $"StageGate:{stageLabel}";
                            SimulationLog.Warning($"StageGate violated in stage '{stageLabel}' — skipping remaining stages.");
                            break;
                        }
                    }
                }

                // Per-stage in-variant compaction barrier: runs strictly AFTER all SolverStage[] of this variant complete.
                StorageConfig storage = _context.Config.Storage ?? new StorageConfig();
                if (!record.SimulationFailed &&
                    !string.Equals((storage.CompactionMode ?? "Off").Trim(), "Off", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (stage, sr) in stageRecordsForCompaction)
                    {
                        if (stage.Solver is ISolverArtifactCompactor compactor)
                        {
                            foreach (CompactionResult cr in ArtifactJanitor.CompactVariant(sr, storage, new[] { compactor }))
                            {
                                if (cr.Succeeded && cr.BytesFreed > 0)
                                    SimulationLog.Detail($"[JANITOR] Compacted Gen{record.Iteration}_Var{record.Variant} ({cr.ArtifactKey}): {cr.Message}");
                                else if (!cr.Succeeded)
                                    SimulationLog.Warning($"[JANITOR] Compaction skipped for Gen{record.Iteration}_Var{record.Variant} ({cr.ArtifactKey}): {cr.Message}");
                            }
                        }
                    }
                }
            }
            catch (ResourceLimitException)
            {
                throw; // WP 7.5.5: a hard resource stop is never a failed variant
            }
            catch (Exception ex)
            {
                SimulationLog.Error($"Simulation aborted: {ex.Message}");
                // Generic failure marker — the FitnessCalculator handles it.
                // Core remains agnostic to project-specific metric names like "Drag".
                record.SimulationFailed = true;
                record.Feasible = false;

                // A meshing failure is not a solver divergence: Bayes should not avoid the entire
                // shape region for it (boundary-layer cell count plan, FZ7).
                if (ex is MeshGenerationException meshEx)
                {
                    record.PassiveParameters[ModelRecord.MeshFailedKey] = 1f;
                    record.FailedStage = EvaluationFailureStage.Mesh;
                    record.FailureReason = string.IsNullOrWhiteSpace(meshEx.ReasonCode) ? "MeshFailed" : meshEx.ReasonCode;
                }
                else
                {
                    record.FailedStage = EvaluationFailureStage.Solver;
                    if (string.IsNullOrWhiteSpace(record.FailureReason))
                        record.FailureReason = "SolverException";
                }
            }

            return record;
        }

        private static string ResolveStageGeometryPath(SolverStage stage, GeometryResult geoResult, ModelRecord record)
        {
            string key = string.IsNullOrWhiteSpace(stage.InputGeometryArtifactKey)
                ? OutputConventions.PrimaryGeometryArtifactKey
                : stage.InputGeometryArtifactKey;

            if (record.Artifacts.TryGetValue(key, out string? artifactPath) && !string.IsNullOrWhiteSpace(artifactPath))
                return artifactPath;

            return geoResult.ResolveGeometryPath(key);
        }

        private static string BuildStageTag(string? runTag, string? stageId)
        {
            bool hasRunTag = !string.IsNullOrWhiteSpace(runTag);
            bool hasStageId = !string.IsNullOrWhiteSpace(stageId);

            if (hasRunTag && hasStageId)
                return $"{runTag!.Trim()}_{stageId!.Trim()}";
            if (hasRunTag)
                return runTag!.Trim();
            if (hasStageId)
                return stageId!.Trim();
            return string.Empty;
        }

        private static void MergeStagePassiveParameters(
            ModelRecord record,
            SolverStage stage,
            ModelRecord stageRecord,
            Dictionary<string, float> basePassiveSnapshot,
            HashSet<string> stageEmittedKeys)
        {
            string prefix = stage.MetricPrefix;
            foreach (var kvp in stageRecord.PassiveParameters)
            {
                bool isNewOrModified = stageEmittedKeys.Contains(kvp.Key)
                    || !basePassiveSnapshot.TryGetValue(kvp.Key, out float baseVal)
                    || !baseVal.Equals(kvp.Value);

                if (isNewOrModified)
                {
                    record.PassiveParameters[$"{prefix}{kvp.Key}"] = kvp.Value;
                }
            }
        }

        private static void MergeStageArtifacts(
            ModelRecord record,
            SolverStage stage,
            ModelRecord stageRecord,
            Dictionary<string, string> priorArtifacts)
        {
            foreach (var kvp in stageRecord.Artifacts)
            {
                bool isNewOrChanged = !priorArtifacts.TryGetValue(kvp.Key, out string? priorValue)
                    || !string.Equals(priorValue, kvp.Value, StringComparison.Ordinal);

                if (!isNewOrChanged) continue;

                bool isCaseArtifact = string.Equals(kvp.Key, "OpenFoamCase", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kvp.Key, "Su2Case", StringComparison.OrdinalIgnoreCase);

                if (isCaseArtifact && !string.IsNullOrEmpty(stage.Id))
                {
                    record.Artifacts[$"{OutputConventions.CaseArtifactPrefix}{stage.Id}"] = kvp.Value;
                    if (!priorArtifacts.ContainsKey(kvp.Key))
                    {
                        record.Artifacts[kvp.Key] = kvp.Value;
                    }
                }
                else
                {
                    record.Artifacts[kvp.Key] = kvp.Value;
                }
            }
        }

        private static bool EvaluateStageGate(SolverStage stage, ModelRecord stageRecord, ModelRecord record)
        {
            bool anyViolated = false;
            string? stageId = string.IsNullOrEmpty(stage.Id) ? null : stage.Id;

            foreach (StageGateConstraintDto c in stage.Gate!.RequireConstraints)
            {
                bool found = stageRecord.PassiveParameters.TryGetValue(c.Metric, out float actual)
                    || record.PassiveParameters.TryGetValue(c.Metric, out actual)
                    || (!string.IsNullOrEmpty(stage.MetricPrefix)
                        && record.PassiveParameters.TryGetValue($"{stage.MetricPrefix}{c.Metric}", out actual));

                bool satisfied;
                float margin;
                if (!found || !float.IsFinite(actual))
                {
                    actual = float.NaN;
                    satisfied = false;
                    margin = float.NaN;
                }
                else
                {
                    string op = (c.Op ?? "<=").Trim();
                    switch (op)
                    {
                        case "<=":
                            satisfied = actual <= c.Limit;
                            margin = c.Limit - actual;
                            break;
                        case "<":
                            satisfied = actual < c.Limit;
                            margin = c.Limit - actual;
                            break;
                        case ">=":
                            satisfied = actual >= c.Limit;
                            margin = actual - c.Limit;
                            break;
                        case ">":
                            satisfied = actual > c.Limit;
                            margin = actual - c.Limit;
                            break;
                        case "==":
                            satisfied = MathF.Abs(actual - c.Limit) <= 1e-6f;
                            margin = -MathF.Abs(actual - c.Limit);
                            break;
                        default:
                            throw new InvalidOperationException(
                                $"Unsupported StageGate operator '{c.Op}' for metric '{c.Metric}'. Supported operators: <=, <, >=, >, ==.");
                    }
                }

                string constraintName = string.IsNullOrEmpty(stage.Id) ? c.Metric : $"{stage.MetricPrefix}{c.Metric}";
                record.Constraints.Add(new ConstraintEvaluation(
                    constraintName,
                    actual,
                    c.Limit,
                    satisfied,
                    margin,
                    IsPreSolve: false,
                    StageId: stageId,
                    IsGate: true));

                if (!satisfied)
                    anyViolated = true;
            }

            return anyViolated;
        }

        /// <summary>
        /// Copies metrics from <see cref="GeometryResult"/> into the record, restoring them from
        /// PicoGK working scale back to physical units. The project declares each metric's scaling
        /// dimension on <see cref="GeometryResult"/> — Core never guesses.
        /// </summary>
        private static void ApplyGeometryMetrics(ModelRecord record, GeometryResult geoResult, RubberBandScaler scaler)
        {
            foreach (var metric in geoResult.Metrics)
            {
                record.PassiveParameters[metric.Key] = geoResult.ScalingFor(metric.Key) switch
                {
                    MetricScaling.Volume => scaler.RestoreVolume(metric.Value),
                    MetricScaling.Area   => scaler.RestoreArea(metric.Value),
                    MetricScaling.Linear => scaler.RestoreLength(metric.Value),
                    _                    => metric.Value
                };
            }
        }

        public static string FormatParameterValue(float value)
        {
            float abs = MathF.Abs(value);
            if (abs > 0f && abs < 1.0f)
                return value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
            return value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }

        private void UpdateTimer(
            Stopwatch timer, bool replayed, ModelRecord record, RunTimeEstimator estimator, int iteration, int variantsDone)
        {
            timer.Stop();

            // Live variants contribute their measured duration. Journal-replayed variants contribute
            // their originally recorded duration (DurationSeconds preserved), not replay milliseconds.
            // Failed and pre-CFD-skipped variants are excluded so quick rejections do not pull the average down.
            if (!record.SimulationFailed && !record.IsPreConstraintInfeasible)
            {
                double? measured = replayed ? LastCallDurationSeconds : timer.Elapsed.TotalSeconds;
                if (measured.HasValue) estimator.AddVariant(measured.Value);
            }

            SimulationLog.PrintVariantFooter(
                timer.Elapsed.TotalSeconds,
                estimator.Estimate(iteration, variantsDone, iterationFinished: false),
                DateTime.Now);
        }

        /// <summary>Reports when an iteration champion lies on a parameter bound.</summary>
        private void PrintBoundaryHint(ModelRecord champion, int iteration)
        {
            var atBounds = BoundaryHint.Find(champion.ActiveParameters, _context.Project.ParameterBounds);
            if (atBounds.Count == 0) return;

            SimulationLog.WriteLineColored(
                $"[BOUND] Champion of iteration {iteration} lies on parameter bound: "
                + string.Join(", ", atBounds.Select(f => f.Describe())),
                ConsoleColor.Yellow);
        }

        private void FinishOptimization(ModelRecord? champion, ModelRecord? lastIterationWinner)
        {
            // An optimization where not a single variant succeeded is not "successful"
            // (server test 06.11.2026: Gmsh failed on every variant yet the banner stayed) (TODO-W9).
            int valid = _context.History.Count(r => !r.SimulationFailed);
            bool anySucceeded = valid > 0;

            if (anySucceeded)
            {
                SimulationLog.PrintBanner("OPTIMIZATION COMPLETED SUCCESSFULLY");
            }
            else
            {
                SimulationLog.PrintBanner("OPTIMIZATION FINISHED - NO VALID VARIANT FOUND");
            }

            foreach (string line in MeshRobustnessReport.Lines(_context.History))
            {
                Console.WriteLine(line);
            }

            if (!anySucceeded)
            {
                SimulationLog.Warning($"All {_context.History.Count} variants failed (meshing or SU2). Error logs are located under {OutputConventions.ErrorLogsDirectory}/.");
                return;
            }

            if (champion != null)
            {
                Console.WriteLine();
                SimulationLog.WriteLineColored($"🏆 {OutputConventions.ChampionBanner}: Iteration {champion.Iteration} | Variant {champion.Variant}", ConsoleColor.Green);
                SimulationLog.WriteLineColored($"   Score: {champion.Fitness:F2}", ConsoleColor.Green);

                // Make it explicit when the overall champion differs from the last iteration's winner
                // so the user is not confused by two different variants in the output.
                if (lastIterationWinner != null && !ReferenceEquals(lastIterationWinner, champion))
                {
                    Console.WriteLine(
                        $"   (Winner of the last iteration was Iteration {lastIterationWinner.Iteration} | " +
                        $"Variant {lastIterationWinner.Variant} with Score {lastIterationWinner.Fitness:F2})");
                }

                // Display passive parameters dynamically
                foreach (var kvp in champion.PassiveParameters)
                {
                    Console.WriteLine($"   {kvp.Key}: {kvp.Value:F4}");
                }

                // If the winner sits at the edge of the allowed space, the bound dictates the result.
                // Report this visibly; bounds themselves are never widened automatically.
                var atBounds = BoundaryHint.Find(champion.ActiveParameters, _context.Project.ParameterBounds);
                if (atBounds.Count > 0)
                {
                    Console.WriteLine();
                    foreach (string line in BoundaryHint.Lines(atBounds))
                        SimulationLog.WriteLineColored(line, ConsoleColor.Yellow);
                }

                // Paths come from context rather than hardcoded strings:
                // since TODO-25 results live under results/<Project>/, so hardcoding would mislead the user.
                string analysis = System.IO.Path.Combine(_context.WorkingDirectory, OutputConventions.AnalysisDirectory);

                Console.WriteLine($"\n📂 ParaView files in {analysis}:");
                Console.WriteLine($"   Surface: Surface_Gen{champion.Iteration}_Var{champion.Variant}.vtu");
                Console.WriteLine($"   Volume:  Volume_Gen{champion.Iteration}_Var{champion.Variant}.vtu\n");
            }
        }

        internal int ResolveDefaultMinInitialValidVariants()
        {
            string optName = _optimizer.Name ?? string.Empty;
            bool isExternal = _optimizer is ExternalProcessOptimizer
                || optName.Contains("BoTorch", StringComparison.OrdinalIgnoreCase);
            bool isBayes = _optimizer is BayesOptimizationAlgorithm
                || optName.Contains("Bayes", StringComparison.OrdinalIgnoreCase);

            if (!isExternal && !isBayes)
                return 0;

            int activeParamCount = _context.Project.ParameterBounds.Count(kv => kv.Value.Max > kv.Value.Min);
            if (activeParamCount == 0)
                activeParamCount = _context.Project.BaseParameters.Count;

            if (isExternal && _context.Config.ExternalOptimizer != null && _context.Config.ExternalOptimizer.InitialSamples > 0)
                return _context.Config.ExternalOptimizer.InitialSamples;

            if (isBayes && _context.Config.Bayes != null && _context.Config.Bayes.InitialSamples > 0)
                return _context.Config.Bayes.InitialSamples;

            return Math.Max(2 * activeParamCount, 4);
        }
    }
}
