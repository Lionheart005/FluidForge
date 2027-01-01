using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// WP 7.5-FEM.2B: CalculiX → grower feedback loop for one candidate,
    /// <c>grow → reconstruct → evaluate (CalculiX) → diagnose → adjust → continue growing from the last x</c>.
    /// <para>
    /// Works through Core interfaces only (<see cref="ITopologyOptimizer"/>, <see cref="IVariantTransformer"/> and an evaluator
    /// callback <c>(candidate, requireFullConvergenceCheck) → evaluated candidate</c>); it never references solvers or kernels.
    /// Loop evaluations use the single production mesh (WP 7.5-FEM.3A); the full h vs. h/1.5 check (with the stress
    /// singularity detector) runs before a local hot spot is reinforced and for every design that is accepted.
    /// </para>
    /// <para>
    /// Diagnosis and reaction (plan §WP 7.5-FEM.2B): a singularity at a sharp corner is reported and never chased; a local hot
    /// spot is reinforced with a solid sphere of radius d_min at its world position; a design that is too weak overall gets
    /// damped tighter limits (factor clamp(S_meas / S_req, 0.5, 1.5), displacement calibrated with the grower / CalculiX
    /// ratio); a clearly oversized design gets damped relaxed limits until the minimum thickness governs, the material stops
    /// falling (&lt; 1 %) or the target corridor is reached. Every correction warm-starts from the last x (p = 3, β = 2).
    /// At most <see cref="TopologyFeedbackConfig.MaxCorrections"/> corrections per form; then the form is discarded and a
    /// clearly different form is grown with repulsion (μ = 3, cold start). The best verified design is always kept.
    /// </para>
    /// </summary>
    public sealed class TopologyFeedbackOrchestrator
    {
        public const string JournalFileName = "topology_feedback_journal.json";
        public const string DensityFieldArtifactKey = VoxelDensityField.ArtifactKey;

        /// <summary>Metadata keys set on every design before it is evaluated (evaluators use them for unique run tags).</summary>
        public const string FormMetadataKey = "TopologyFeedbackForm";
        public const string CycleMetadataKey = "TopologyFeedbackCycle";

        /// <summary>Relative material improvement below which relaxing stops (1 %).</summary>
        public const double MinRelativeMaterialImprovement = 0.01;

        /// <summary>Damping bounds of every limit update.</summary>
        public const double MinScaleStep = 0.5, MaxScaleStep = 1.5;

        private static readonly JsonSerializerOptions JournalJsonOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly TopologyFeedbackConfig _config;
        private readonly ITopologyOptimizer _optimizer;
        private readonly WorkflowStepConfig _topologyStep;
        private readonly IVariantTransformer? _reconstructor;
        private readonly WorkflowStepConfig? _reconstructStep;
        private readonly ProjectContext _projectContext;
        private readonly Func<CandidateRecord, bool, CandidateRecord> _evaluate;
        private readonly string _workingDirectory;

        public TopologyFeedbackOrchestrator(
            TopologyFeedbackConfig config,
            ITopologyOptimizer optimizer,
            WorkflowStepConfig topologyStep,
            IVariantTransformer? reconstructor,
            WorkflowStepConfig? reconstructStep,
            ProjectContext projectContext,
            Func<CandidateRecord, bool, CandidateRecord> evaluate,
            string workingDirectory)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _optimizer = optimizer ?? throw new ArgumentNullException(nameof(optimizer));
            _topologyStep = topologyStep ?? throw new ArgumentNullException(nameof(topologyStep));
            _reconstructor = reconstructor;
            _reconstructStep = reconstructStep;
            if (reconstructor != null && reconstructStep == null)
                throw new ArgumentException("A reconstruction transformer needs its workflow step.", nameof(reconstructStep));
            _projectContext = projectContext ?? throw new ArgumentNullException(nameof(projectContext));
            _evaluate = evaluate ?? throw new ArgumentNullException(nameof(evaluate));
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
            _workingDirectory = workingDirectory;
        }

        /// <summary>Elapsed seconds of the loop (injectable for tests); default: a stopwatch started by <see cref="Run"/>.</summary>
        public Func<double>? Clock { get; init; }

        /// <summary>Run-wide wall-time guard (<c>MaxWallTimeHours</c>); default: the ambient <see cref="ResourceGuardScope.Current"/>.</summary>
        public ResourceGuardMonitor? Guard { get; init; }

        /// <summary>Optional log sink (default: <see cref="SimulationLog.Detail"/>).</summary>
        public Action<string>? Log { get; init; }

        // ------------------------------------------------------------------------------------------------------------
        // Step resolution (shared with WorkflowValidator)
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Resolves the topology and reconstruction steps of <paramref name="evaluateStep"/>'s feedback loop: explicit ids win;
        /// otherwise the nearest upstream <c>TopologyOptimize</c> step along the (single) input chain, and the first
        /// <c>Transform</c> step between the two. The topology step must lie upstream of the Evaluate step.
        /// </summary>
        public static bool TryResolveSteps(
            WorkflowStepConfig evaluateStep,
            IReadOnlyDictionary<string, WorkflowStepConfig> stepById,
            out WorkflowStepConfig? topologyStep,
            out WorkflowStepConfig? reconstructStep,
            out string? problem)
        {
            ArgumentNullException.ThrowIfNull(evaluateStep);
            ArgumentNullException.ThrowIfNull(stepById);
            topologyStep = null;
            reconstructStep = null;
            problem = null;
            TopologyFeedbackConfig fb = evaluateStep.FeedbackLoop ?? new TopologyFeedbackConfig();

            // upstream chain (first input of each step), nearest first
            var chain = new List<WorkflowStepConfig>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WorkflowStepConfig current = evaluateStep;
            while (true)
            {
                IReadOnlyList<string> inputs = WorkflowValidator.GetInputStepIds(current);
                if (inputs.Count == 0 || !stepById.TryGetValue(inputs[0], out WorkflowStepConfig? up) || !seen.Add(inputs[0])) break;
                chain.Add(up);
                current = up;
            }

            if (!string.IsNullOrWhiteSpace(fb.TopologyStepId))
            {
                string id = fb.TopologyStepId.Trim();
                if (!stepById.TryGetValue(id, out topologyStep))
                {
                    problem = $"TopologyStepId '{id}' does not exist.";
                    return false;
                }
                if (topologyStep.Type != WorkflowStepType.TopologyOptimize)
                {
                    problem = $"TopologyStepId '{id}' is a {topologyStep.Type} step, not a TopologyOptimize step.";
                    return false;
                }
                if (!chain.Contains(topologyStep))
                {
                    problem = $"TopologyStepId '{id}' is not upstream of step '{evaluateStep.Id}' (along its InputStep chain).";
                    return false;
                }
            }
            else
            {
                topologyStep = chain.FirstOrDefault(s => s.Type == WorkflowStepType.TopologyOptimize);
                if (topologyStep == null)
                {
                    problem = $"no TopologyOptimize step upstream of step '{evaluateStep.Id}'; set TopologyStepId.";
                    return false;
                }
            }

            int topoIndex = chain.IndexOf(topologyStep);
            List<WorkflowStepConfig> between = chain.Take(topoIndex).ToList();
            if (!string.IsNullOrWhiteSpace(fb.ReconstructStepId))
            {
                string id = fb.ReconstructStepId.Trim();
                if (!stepById.TryGetValue(id, out reconstructStep))
                {
                    problem = $"ReconstructStepId '{id}' does not exist.";
                    return false;
                }
                if (reconstructStep.Type != WorkflowStepType.Transform)
                {
                    problem = $"ReconstructStepId '{id}' is a {reconstructStep.Type} step, not a Transform step.";
                    return false;
                }
                if (!between.Contains(reconstructStep))
                {
                    problem = $"ReconstructStepId '{id}' does not lie between TopologyOptimize step '{topologyStep.Id}' and step '{evaluateStep.Id}'.";
                    return false;
                }
            }
            else
            {
                // nearest to the topology step (the reconstruction directly follows the grower)
                reconstructStep = between.LastOrDefault(s => s.Type == WorkflowStepType.Transform);
            }
            return true;
        }

        // ------------------------------------------------------------------------------------------------------------
        // The loop
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Runs the loop for one candidate. <paramref name="topologySource"/> is the candidate as it entered the topology step
        /// (design envelope, zones, upstream metrics); <paramref name="initialDesign"/> optionally is its already grown and
        /// reconstructed first design (cycle 0 of form 0), which is then evaluated without growing it again.
        /// </summary>
        public TopologyFeedbackResult Run(CandidateRecord topologySource, CandidateRecord? initialDesign = null)
        {
            ArgumentNullException.ThrowIfNull(topologySource);
            Directory.CreateDirectory(_workingDirectory);
            Stopwatch? stopwatch = Clock == null ? Stopwatch.StartNew() : null;
            Func<double> elapsed = Clock ?? (() => stopwatch!.Elapsed.TotalSeconds);
            ResourceGuardMonitor? guard = Guard ?? ResourceGuardScope.Current;

            var result = new TopologyFeedbackResult
            {
                CandidateId = topologySource.CandidateId,
                RequiredSafetyFactor = _config.RequiredSafetyFactor,
                AllowedDisplacementMm = _config.AllowedDisplacementMm
            };

            Evaluated? bestVerified = null;   // feasible after the full h vs. h/1.5 check, least material
            Evaluated? bestAttempt = null;    // closest to feasible (reporting fallback)
            string? stopReason = null;
            bool accepted = false;
            double lastCycleSeconds = 0.0;
            string? previousFormField = null;
            int formCount = 1 + Math.Max(0, _config.MaxRepulsionForms);

            for (int form = 0; form < formCount && !accepted && stopReason == null; form++)
            {
                result.FormsTried = form + 1;
                double cScale = 1.0, uScale = 1.0;
                var regions = new List<TopologyReinforcementRegion>();
                string? warmField = null;
                string? repulsionField = form > 0 ? previousFormField : null;
                if (form > 0)
                    Info(repulsionField != null
                        ? $"form {form}: previous form discarded; growing a clearly different form with repulsion (mu = 3) from '{repulsionField}', cold start without the old reinforcement."
                        : $"form {form}: previous form discarded; no density field of it is available, so the new form grows without repulsion.");
                int corrections = 0;
                double? previousFeasibleMaterial = null;
                TopologyFeedbackAction? previousAction = null;
                string? formField = null;

                for (int cycle = 0; ; cycle++)
                {
                    bool providedDesign = form == 0 && cycle == 0 && initialDesign != null;
                    if (!providedDesign && (stopReason = TimeBudgetExceeded(elapsed(), lastCycleSeconds, guard)) != null)
                        break;

                    double cycleStart = elapsed();
                    var record = new TopologyFeedbackCycleRecord
                    {
                        FormIndex = form,
                        CycleIndex = cycle,
                        ComplianceLimitScale = cScale,
                        DisplacementLimitScale = uScale,
                        ReinforcementCount = regions.Count
                    };
                    result.Journal.Add(record);
                    result.Cycles++;

                    // 1. grow + reconstruct (or take the provided first design)
                    CandidateRecord design;
                    try
                    {
                        if (providedDesign)
                        {
                            design = initialDesign!.Clone();
                        }
                        else
                        {
                            var feedback = new TopologyFeedback
                            {
                                ComplianceLimitScale = cScale,
                                DisplacementLimitScale = uScale,
                                ReinforcementRegions = regions.ToArray(),
                                WarmStartFieldPath = warmField,
                                RepulsionFieldPath = repulsionField,
                                WarmStartBeta = 2.0,
                                CycleIndex = cycle,
                                FormIndex = form
                            };
                            design = GrowAndReconstruct(topologySource, feedback);
                        }
                    }
                    catch (Exception ex) when (ex is not ResourceLimitException)
                    {
                        record.Diagnosis = TopologyFeedbackDiagnosis.EvaluationFailed;
                        record.Action = TopologyFeedbackAction.DiscardForm;
                        record.Message = $"growing / reconstructing form {form} cycle {cycle} failed: {ex.Message}";
                        record.ElapsedSeconds = elapsed() - cycleStart;
                        Info(record.Message);
                        break;
                    }

                    design.Metadata[FormMetadataKey] = form.ToString(CultureInfo.InvariantCulture);
                    design.Metadata[CycleMetadataKey] = cycle.ToString(CultureInfo.InvariantCulture);
                    if (design.Artifacts.TryGetValue(DensityFieldArtifactKey, out string? fieldPath) && !string.IsNullOrWhiteSpace(fieldPath))
                        formField = fieldPath;
                    record.MaterialPercent = Metric(design, "TopoOpt_MaterialPercent", takeMin: true);

                    // 2. CalculiX on the single production mesh; full h vs. h/1.5 check before reinforcing / accepting
                    Evaluated ev = Assess(SafeEvaluate(design, fullCheck: false), design, fullCheck: false);
                    if (!ev.Failed && (ev.Feasible || ev.HotSpot))
                        ev = Assess(SafeEvaluate(design, fullCheck: true), design, fullCheck: true);
                    FillRecord(record, ev);
                    bestAttempt = Better(bestAttempt, ev);
                    if (ev.Feasible && ev.FullCheck)
                        bestVerified = LessMaterial(bestVerified, ev);

                    // 3. diagnose and react
                    Decide(record, ev, ref cScale, ref uScale, regions, corrections, previousFeasibleMaterial, previousAction);
                    record.ElapsedSeconds = elapsed() - cycleStart;
                    lastCycleSeconds = record.ElapsedSeconds;
                    Info(FormattableString.Invariant(
                        $"form {form} cycle {cycle}: {record.Diagnosis} -> {record.Action}; material {Fmt(record.MaterialPercent)} %, S = {Fmt(record.MinSafetyFactor)} (required {_config.RequiredSafetyFactor:G4}), u = {Fmt(record.MaxDisplacementMm)} mm{(record.SingularityDetected ? ", stress singularity reported" : "")}. {record.Message}"));

                    if (ev.Feasible) previousFeasibleMaterial = ev.Material;
                    previousAction = record.Action;

                    if (record.Action is TopologyFeedbackAction.Accept or TopologyFeedbackAction.Stop)
                    {
                        accepted = bestVerified != null;
                        if (!accepted && record.Action == TopologyFeedbackAction.Stop) stopReason = record.Message;
                        break;
                    }
                    if (record.Action == TopologyFeedbackAction.DiscardForm)
                        break;

                    // a correction: continue from the last x
                    corrections++;
                    warmField = formField;
                }

                previousFormField = formField ?? previousFormField;
            }

            // 4. result: the best verified design, else the closest attempt
            result.Feasible = bestVerified != null;
            Evaluated? best = bestVerified ?? bestAttempt;
            result.BestCandidate = best?.Candidate;
            result.BestMaterialPercent = best?.Material;
            result.BestFormIndex = best?.Form;
            result.BestCycleIndex = best?.Cycle;
            if (result.Feasible)
            {
                result.Status = stopReason == null ? "feasible" : $"feasible (stopped early: {stopReason}; best verified design kept)";
            }
            else if (stopReason != null)
            {
                result.BlockingRequirement = best != null ? BlockingRequirement(best) : null;
                result.Status = $"stopped ({stopReason}); no verified feasible design yet"
                    + (result.BlockingRequirement != null ? $", blocking requirement: {result.BlockingRequirement}" : "");
            }
            else
            {
                result.BlockingRequirement = best != null ? BlockingRequirement(best) : "Evaluation";
                result.Status = $"{TopologyFeedbackResult.NotFeasibleStatus}: {result.BlockingRequirement} blocks "
                    + $"(best: {DescribeBest(best)} after {result.Cycles} cycle(s) on {result.FormsTried} form(s))";
            }

            if (result.BestCandidate != null)
                AnnotateCandidate(result.BestCandidate, result);

            WriteJournal(Path.Combine(_workingDirectory, JournalFileName), new[] { result });
            Info($"candidate '{result.CandidateId}': {result.Status}.");
            return result;
        }

        /// <summary>Writes the journal of one or several candidates as JSON.</summary>
        public static void WriteJournal(string path, IReadOnlyList<TopologyFeedbackResult> results)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            object payload = results.Count == 1 ? results[0] : results;
            File.WriteAllText(path, JsonSerializer.Serialize(payload, JournalJsonOptions));
        }

        /// <summary>Sets the <c>TopoOpt_Feedback*</c> metrics and the status metadata on the result candidate.</summary>
        public static void AnnotateCandidate(CandidateRecord candidate, TopologyFeedbackResult result)
        {
            candidate.Metrics["TopoOpt_FeedbackCycles"] = result.Cycles;
            candidate.Metrics["TopoOpt_FeedbackFormsTried"] = result.FormsTried;
            candidate.Metrics["TopoOpt_FeedbackFeasible"] = result.Feasible ? 1f : 0f;
            if (result.BestMaterialPercent is double m)
                candidate.Metrics["TopoOpt_FeedbackBestMaterialPercent"] = (float)m;
            candidate.Metadata["TopologyFeedbackStatus"] = result.Status;
            if (result.BlockingRequirement != null)
                candidate.Metadata["TopologyFeedbackBlockingRequirement"] = result.BlockingRequirement;
            if (!result.Feasible) candidate.Feasible = false;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Diagnosis
        // ------------------------------------------------------------------------------------------------------------

        private void Decide(
            TopologyFeedbackCycleRecord record, Evaluated ev, ref double cScale, ref double uScale,
            List<TopologyReinforcementRegion> regions, int corrections, double? previousFeasibleMaterial, TopologyFeedbackAction? previousAction)
        {
            double sReq = _config.RequiredSafetyFactor;
            string singularityNote = ev.Singularity
                ? FormattableString.Invariant($"Stress singularity at a sharp corner detected by the h vs. h/1.5 check{Location(ev)}: reported, not chased; the singularity-cleaned safety factor is S = {Fmt(ev.S)}. ")
                : "";

            if (ev.Failed)
            {
                record.Diagnosis = TopologyFeedbackDiagnosis.EvaluationFailed;
                record.Action = TopologyFeedbackAction.DiscardForm;
                record.Message = "the structural evaluation failed; the form is discarded.";
                return;
            }

            if (ev.Feasible)
            {
                record.Diagnosis = ev.Singularity ? TopologyFeedbackDiagnosis.StressSingularity : TopologyFeedbackDiagnosis.Feasible;
                bool improvedEnough = previousFeasibleMaterial is not double prev || ev.Material is not double cur
                    || prev - cur >= MinRelativeMaterialImprovement * prev;
                if (!ev.Oversized)
                {
                    record.Action = TopologyFeedbackAction.Accept;
                    record.Message = singularityNote + "all requirements met within the target corridor; design accepted (verified with h vs. h/1.5).";
                }
                else if (ev.MinimumThicknessGoverns)
                {
                    record.Diagnosis = TopologyFeedbackDiagnosis.MinimumThicknessGoverns;
                    record.Action = TopologyFeedbackAction.Accept;
                    record.Message = singularityNote + "oversized, but the minimum member size d_min decides the shape (TopoOpt_MinimumThicknessGoverns); no further relaxation.";
                }
                else if (!improvedEnough)
                {
                    record.Action = TopologyFeedbackAction.Accept;
                    record.Message = singularityNote + "oversized, but the material fell by less than 1 % in the last relaxation; stopping.";
                }
                else if (corrections >= _config.MaxCorrections)
                {
                    record.Action = TopologyFeedbackAction.Accept;
                    record.Message = singularityNote + "oversized, correction budget used up; the verified design is accepted.";
                }
                else
                {
                    record.Diagnosis = TopologyFeedbackDiagnosis.Oversized;
                    record.Action = TopologyFeedbackAction.RelaxLimits;
                    double f = Clamp(ev.S!.Value / sReq);
                    cScale *= f;
                    if (_config.AllowedDisplacementMm is double uReq && ev.U is double u && u > 0.0)
                        uScale *= Clamp(uReq / u);
                    record.Message = singularityNote + FormattableString.Invariant(
                        $"oversized (S = {ev.S:G4} > {_config.OversizedSafetyFactorMultiplier:G3} x {sReq:G4}): limits relaxed by x{f:G4} to save material; warm start from the last x (p = 3, beta = 2).");
                }
                return;
            }

            // not feasible
            if (previousAction == TopologyFeedbackAction.RelaxLimits && previousFeasibleMaterial.HasValue)
            {
                record.Diagnosis = ev.Singularity ? TopologyFeedbackDiagnosis.StressSingularity : TopologyFeedbackDiagnosis.TooWeak;
                record.Action = TopologyFeedbackAction.Stop;
                record.Message = singularityNote + "the relaxed design no longer meets the requirements; the best verified design is kept.";
                return;
            }
            if (corrections >= _config.MaxCorrections)
            {
                record.Diagnosis = ev.Singularity ? TopologyFeedbackDiagnosis.StressSingularity
                    : ev.HotSpot ? TopologyFeedbackDiagnosis.LocalHotSpot : TopologyFeedbackDiagnosis.TooWeak;
                record.Action = TopologyFeedbackAction.DiscardForm;
                record.Message = singularityNote + FormattableString.Invariant(
                    $"still not feasible after {corrections} correction(s) (budget {_config.MaxCorrections}); the form is discarded.");
                return;
            }

            bool strengthDeficit = !ev.StrengthOk;
            double? radius = _config.ReinforcementRadiusMm ?? ev.MinMemberSizeMm;
            if (ev.HotSpot && !ev.Singularity && ev.Peak != null && radius is double rr && rr > 0.0)
            {
                record.Diagnosis = TopologyFeedbackDiagnosis.LocalHotSpot;
                record.Action = TopologyFeedbackAction.Reinforce;
                var region = new TopologyReinforcementRegion(ev.Peak[0], ev.Peak[1], ev.Peak[2], rr);
                regions.Add(region);
                record.Message = FormattableString.Invariant(
                    $"local hot spot (peak / P99 = {ev.Concentration:G4} >= {_config.HotSpotConcentrationRatio:G3}, no singularity in the h vs. h/1.5 check) at ({region.XMm:G5}, {region.YMm:G5}, {region.ZMm:G5}) mm: voxels within d_min = {rr:G4} mm fixed to solid; warm start from the last x (p = 3, beta = 2).");
                return;
            }

            record.Diagnosis = ev.Singularity ? TopologyFeedbackDiagnosis.StressSingularity : TopologyFeedbackDiagnosis.TooWeak;
            record.Action = TopologyFeedbackAction.TightenLimits;
            double strengthFactor = strengthDeficit ? Clamp(ev.S!.Value / sReq) : 1.0;
            double dispFactor = 1.0;
            if (!ev.DisplacementOk && _config.AllowedDisplacementMm is double uLimit && ev.U is double uCcx && uCcx > 0.0)
            {
                // model-error calibration (grower / CalculiX); never relaxes on a deficit
                double toLimit = Clamp(uLimit / uCcx);
                dispFactor = ev.GrowerDisplacementMm is double uGrower && uGrower > 0.0 ? Math.Min(Clamp(uGrower / uCcx), toLimit) : toLimit;
                uScale *= dispFactor;
            }
            cScale *= Math.Min(strengthFactor, dispFactor);
            record.Message = singularityNote + FormattableString.Invariant(
                $"too weak overall ({(strengthDeficit ? $"S = {ev.S:G4} < {sReq:G4}" : "")}{(strengthDeficit && !ev.DisplacementOk ? ", " : "")}{(!ev.DisplacementOk ? $"u = {ev.U:G4} mm > {_config.AllowedDisplacementMm:G4} mm" : "")}): limits tightened (compliance x{Math.Min(strengthFactor, dispFactor):G4}, displacement x{dispFactor:G4}); warm start from the last x (p = 3, beta = 2).");
        }

        private sealed class Evaluated
        {
            public CandidateRecord Candidate = null!;
            public int Form, Cycle;
            public bool FullCheck, Failed, Feasible, StrengthOk, DisplacementOk, Oversized, HotSpot, Singularity, MinimumThicknessGoverns;
            public double? S, U, Material, Concentration, MinMemberSizeMm, GrowerDisplacementMm;
            public bool? MeshConverged;
            public double[]? Peak;

            /// <summary>min(S / S_req, u_req / u): ≥ 1 when feasible.</summary>
            public double Score;
        }

        private Evaluated Assess(CandidateRecord evaluated, CandidateRecord design, bool fullCheck)
        {
            var ev = new Evaluated
            {
                Candidate = evaluated,
                FullCheck = fullCheck,
                Form = int.TryParse(design.Metadata.GetValueOrDefault(FormMetadataKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int f) ? f : 0,
                Cycle = int.TryParse(design.Metadata.GetValueOrDefault(CycleMetadataKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) ? c : 0,
                Material = Metric(evaluated, "TopoOpt_MaterialPercent", takeMin: true) ?? Metric(design, "TopoOpt_MaterialPercent", takeMin: true),
                MinMemberSizeMm = Metric(evaluated, "TopoOpt_MinMemberSizeMm", takeMin: true) ?? Metric(design, "TopoOpt_MinMemberSizeMm", takeMin: true),
                GrowerDisplacementMm = Metric(evaluated, "TopoOpt_MaxDisplacementMm", takeMin: false) ?? Metric(design, "TopoOpt_MaxDisplacementMm", takeMin: false),
                MinimumThicknessGoverns = (Metric(evaluated, "TopoOpt_MinimumThicknessGoverns", takeMin: false) ?? Metric(design, "TopoOpt_MinimumThicknessGoverns", takeMin: false) ?? 0.0) >= 0.5
            };

            double? sv = Metric(evaluated, "Fem_MinSafetyFactor", takeMin: true);
            double? si = Metric(evaluated, "Fem_MinInterlayerSafetyFactor", takeMin: true);
            ev.S = sv.HasValue && si.HasValue ? Math.Min(sv.Value, si.Value) : sv ?? si;
            ev.U = Metric(evaluated, "Fem_MaxDisplacementMm", takeMin: false);
            ev.Failed = evaluated.SimulationFailed || ev.S is null;
            ev.Singularity = fullCheck && (Metric(evaluated, "Fem_StressSingularityDetected", takeMin: false) ?? 0.0) >= 0.5;
            double? converged = Metric(evaluated, "Fem_MeshConverged", takeMin: true);
            ev.MeshConverged = fullCheck && converged.HasValue ? converged.Value >= 0.5 : null;

            double? vm = Metric(evaluated, "Fem_MaxVonMisesMPa", takeMin: false);
            double? p99 = Metric(evaluated, "Fem_VonMisesP99MPa", takeMin: false);
            ev.Concentration = vm is double a && p99 is double b && b > 0.0 ? a / b : null;
            double? px = Metric(evaluated, "Fem_PeakStressX", takeMin: false);
            double? py = Metric(evaluated, "Fem_PeakStressY", takeMin: false);
            double? pz = Metric(evaluated, "Fem_PeakStressZ", takeMin: false);
            ev.Peak = px.HasValue && py.HasValue && pz.HasValue ? new[] { px.Value, py.Value, pz.Value } : null;
            if (ev.Singularity)
            {
                double? sx = Metric(evaluated, "Fem_StressSingularityX", takeMin: false);
                double? sy = Metric(evaluated, "Fem_StressSingularityY", takeMin: false);
                double? sz = Metric(evaluated, "Fem_StressSingularityZ", takeMin: false);
                if (sx.HasValue && sy.HasValue && sz.HasValue) ev.Peak = new[] { sx.Value, sy.Value, sz.Value };
            }

            if (ev.Failed) { ev.Score = double.NegativeInfinity; return ev; }
            double sReq = _config.RequiredSafetyFactor;
            ev.StrengthOk = ev.S >= sReq;
            ev.DisplacementOk = _config.AllowedDisplacementMm is not double uReq || (ev.U is double u && u <= uReq);
            ev.Feasible = ev.StrengthOk && ev.DisplacementOk;
            double mult = _config.OversizedSafetyFactorMultiplier;
            ev.Oversized = ev.Feasible && ev.S > mult * sReq
                && (_config.AllowedDisplacementMm is not double uMax || (ev.U is double u2 && u2 * mult <= uMax));
            ev.HotSpot = !ev.StrengthOk && ev.Concentration >= _config.HotSpotConcentrationRatio && ev.Peak != null;
            double sRatio = ev.S!.Value / sReq;
            double uRatio = _config.AllowedDisplacementMm is double ul && ev.U is double uu && uu > 0.0 ? ul / uu : double.PositiveInfinity;
            ev.Score = Math.Min(sRatio, uRatio);
            return ev;
        }

        private static void FillRecord(TopologyFeedbackCycleRecord record, Evaluated ev)
        {
            record.MaterialPercent = ev.Material ?? record.MaterialPercent;
            record.MinSafetyFactor = ev.S;
            record.MaxDisplacementMm = ev.U;
            record.SingularityDetected = ev.Singularity;
            record.MeshConverged = ev.MeshConverged;
            record.FullConvergenceCheck = ev.FullCheck;
            record.Feasible = ev.Feasible;
            record.PeakStressLocationMm = ev.Peak;
        }

        private static Evaluated? Better(Evaluated? best, Evaluated ev)
        {
            if (ev.Failed) return best;
            if (best == null) return ev;
            if (ev.Score > best.Score) return ev;
            if (ev.Score == best.Score && (ev.Material ?? double.MaxValue) < (best.Material ?? double.MaxValue)) return ev;
            return best;
        }

        private static Evaluated LessMaterial(Evaluated? best, Evaluated ev)
            => best == null || (ev.Material ?? double.MaxValue) < (best.Material ?? double.MaxValue) ? ev : best;

        private string BlockingRequirement(Evaluated best)
        {
            if (best.Failed) return "Evaluation";
            double sRatio = best.S!.Value / _config.RequiredSafetyFactor;
            double uRatio = _config.AllowedDisplacementMm is double ul && best.U is double uu && uu > 0.0 ? ul / uu : double.PositiveInfinity;
            if (!best.StrengthOk && !best.DisplacementOk)
                return sRatio <= uRatio ? "MinSafetyFactor, MaxDisplacementMm" : "MaxDisplacementMm, MinSafetyFactor";
            if (!best.StrengthOk) return "MinSafetyFactor";
            if (!best.DisplacementOk) return "MaxDisplacementMm";
            return "MeshConvergenceVerification";
        }

        private string DescribeBest(Evaluated? best)
        {
            if (best == null) return "no evaluated design";
            string u = _config.AllowedDisplacementMm is double ul ? FormattableString.Invariant($", u = {Fmt(best.U)} mm (allowed {ul:G4} mm)") : "";
            return FormattableString.Invariant($"form {best.Form} cycle {best.Cycle}: S = {Fmt(best.S)} (required {_config.RequiredSafetyFactor:G4}){u}, material {Fmt(best.Material)} %");
        }

        // ------------------------------------------------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------------------------------------------------

        private CandidateRecord GrowAndReconstruct(CandidateRecord source, TopologyFeedback feedback)
        {
            string cycleDir = Path.Combine(_workingDirectory, FormattableString.Invariant($"form{feedback.FormIndex}_cycle{feedback.CycleIndex}"));
            string topoDir = Path.Combine(cycleDir, "topology");
            Directory.CreateDirectory(topoDir);
            var request = new TopologyOptimizationRequest(source.Clone(), _topologyStep, topoDir, _projectContext, feedback);
            CandidateRecord grown = _optimizer.Optimize(request);
            grown.SourceStepId = _topologyStep.Id.Trim();
            if (_reconstructor == null) return grown;

            string reconDir = Path.Combine(cycleDir, "reconstruct");
            Directory.CreateDirectory(reconDir);
            var context = new TransformContext(_projectContext, _reconstructStep!, reconDir, _reconstructStep!.Options);
            CandidateRecord reconstructed = _reconstructor.Transform(grown.Clone(), context);
            reconstructed.SourceStepId = _reconstructStep.Id.Trim();
            return reconstructed;
        }

        private CandidateRecord SafeEvaluate(CandidateRecord design, bool fullCheck)
        {
            try
            {
                return _evaluate(design.Clone(), fullCheck);
            }
            catch (Exception ex) when (ex is not ResourceLimitException)
            {
                CandidateRecord failed = design.Clone();
                failed.SimulationFailed = true;
                failed.Metadata["TopologyFeedbackEvaluationError"] = ex.Message;
                Info($"evaluation failed ({(fullCheck ? "h vs. h/1.5" : "single mesh")}): {ex.Message}");
                return failed;
            }
        }

        private string? TimeBudgetExceeded(double elapsedSeconds, double lastCycleSeconds, ResourceGuardMonitor? guard)
        {
            if (_config.TimeoutSeconds is double timeout && elapsedSeconds + lastCycleSeconds > timeout)
                return FormattableString.Invariant(
                    $"feedback TimeoutSeconds = {timeout:G4} s: {elapsedSeconds:F1} s used, another cycle needs about {lastCycleSeconds:F1} s");
            if (guard?.RemainingWallTimeSeconds is double remaining && remaining < Math.Max(lastCycleSeconds, 1e-9))
                return FormattableString.Invariant(
                    $"MaxWallTimeHours: {remaining:F0} s left, another cycle needs about {lastCycleSeconds:F1} s");
            return null;
        }

        /// <summary>
        /// Metric lookup that tolerates stage prefixes (<c>FemStatic_Fem_MinSafetyFactor</c>): the exact key, else every
        /// key ending in <c>_&lt;name&gt;</c> (ordinal order), aggregated with min or max.
        /// </summary>
        internal static double? Metric(CandidateRecord c, string name, bool takeMin)
        {
            if (c.Metrics.TryGetValue(name, out float exact) && float.IsFinite(exact)) return exact;
            double? agg = null;
            string suffix = "_" + name;
            foreach (KeyValuePair<string, float> kv in c.Metrics.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (!kv.Key.EndsWith(suffix, StringComparison.Ordinal) || !float.IsFinite(kv.Value)) continue;
                agg = agg is double a ? (takeMin ? Math.Min(a, kv.Value) : Math.Max(a, kv.Value)) : kv.Value;
            }
            return agg;
        }

        private static double Clamp(double ratio)
            => double.IsFinite(ratio) ? Math.Clamp(ratio, MinScaleStep, MaxScaleStep) : (ratio > 0 ? MaxScaleStep : MinScaleStep);

        private static string Location(Evaluated ev)
            => ev.Peak is { Length: 3 } p ? FormattableString.Invariant($" at ({p[0]:G5}, {p[1]:G5}, {p[2]:G5}) mm") : "";

        private static string Fmt(double? v) => v is double d ? d.ToString("G4", CultureInfo.InvariantCulture) : "n/a";

        private void Info(string message) => (Log ?? (m => SimulationLog.Detail(m)))("[FEEDBACK] " + message);
    }
}
