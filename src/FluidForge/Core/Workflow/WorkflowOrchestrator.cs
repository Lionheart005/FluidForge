using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Outcome returned by <see cref="WorkflowOrchestrator.Run"/>.
    /// </summary>
    public sealed class WorkflowExecutionResult
    {
        public WorkflowState State { get; init; } = new();
        public WorkflowGraphManifest Graph { get; init; } = new();
        public Dictionary<string, CandidateCollection> StepOutputs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool PausedForApproval { get; set; }
        public string? PausedStepId { get; set; }
        public string? StateFilePath { get; init; }
        public string? GraphFilePath { get; init; }
    }

    /// <summary>
    /// Pure-Core Level-2 DAG workflow orchestrator executing <c>Optimize</c>, <c>Select</c>,
    /// <c>Transform</c>, <c>TopologyOptimize</c>, and <c>Evaluate</c> steps with persistent
    /// <c>workflow-state.json</c>, <c>workflow-graph.json</c>, <c>--resume</c>, HITL approval pauses,
    /// and janitor artifact pin propagation.
    /// </summary>
    public sealed class WorkflowOrchestrator
    {
        public const string CandidatesFileName = "candidates.json";
        public const string SelectedCandidatesFileName = "selected_candidates.json";
        public const string ApprovedCandidatesFileName = "approved_candidates.json";

        private static readonly JsonSerializerOptions HashJsonOptions = new()
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly IWorkflowControllerFactory _controllerFactory;
        private readonly ISolverStageFactory? _solverStageFactory;
        private readonly IVariantTransformerRegistry _transformerRegistry;
        private readonly ITopologyOptimizerRegistry _topologyOptimizerRegistry;

        public WorkflowOrchestrator(
            IWorkflowControllerFactory controllerFactory,
            ISolverStageFactory? solverStageFactory = null,
            IVariantTransformerRegistry? transformerRegistry = null,
            ITopologyOptimizerRegistry? topologyOptimizerRegistry = null)
        {
            _controllerFactory = controllerFactory ?? throw new ArgumentNullException(nameof(controllerFactory));
            _solverStageFactory = solverStageFactory;
            _transformerRegistry = transformerRegistry ?? new VariantTransformerRegistry();
            _topologyOptimizerRegistry = topologyOptimizerRegistry ?? new TopologyOptimizerRegistry();
        }

        /// <summary>
        /// Validates and executes <paramref name="workflow"/> under <paramref name="resultsRoot"/>.
        /// </summary>
        public WorkflowExecutionResult Run(
            WorkflowConfig workflow,
            IProjectDefinition project,
            ProjectContext baseContext,
            string resultsRoot,
            bool resume = false,
            IArtifactPinRegistry? pinRegistry = null)
        {
            ArgumentNullException.ThrowIfNull(workflow);
            ArgumentNullException.ThrowIfNull(project);
            ArgumentNullException.ThrowIfNull(baseContext);
            ArgumentException.ThrowIfNullOrWhiteSpace(resultsRoot);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow,
                baseContext,
                project,
                _solverStageFactory,
                _transformerRegistry,
                _topologyOptimizerRegistry);

            foreach (WorkflowDiagnostic warning in validation.Warnings)
                SimulationLog.Warning($"[WORKFLOW] ({warning.Code}) {warning.Message}");

            if (!validation.IsValid)
            {
                string summary = string.Join(
                    Environment.NewLine,
                    validation.Errors.Select(e => $"  - [{e.Code}] {e.Message}"));
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} Workflow validation failed with {validation.Errors.Count()} error(s):{Environment.NewLine}{summary}");
            }

            Directory.CreateDirectory(resultsRoot);
            string workflowDir = Path.Combine(resultsRoot, "workflow");
            Directory.CreateDirectory(workflowDir);

            string statePath = Path.Combine(resultsRoot, WorkflowState.DefaultFileName);
            string graphPath = Path.Combine(resultsRoot, WorkflowGraphManifest.DefaultFileName);

            WorkflowGraphManifest manifest = WorkflowGraphExporter.BuildManifest(workflow, baseContext, validation);
            WorkflowGraphExporter.WriteGraphFile(graphPath, manifest);

            WorkflowState state = LoadOrCreateState(statePath, workflow, baseContext, validation.TopologicalOrder, resume);
            state.OverallStatus = WorkflowStepStatus.Running;
            state.StopReason = null;  // WP 7.5.5: a resumed workflow is no longer stopped
            state.StopMessage = null;
            state.Save(statePath);

            // WP 7.5.5: one hard wall-time / disk / RAM guard for the whole workflow (ambient for every step and solver).
            ResourceGuardMonitor guard = ResourceGuard ?? CreateGuard(baseContext, resultsRoot, workflowDir, state, resume);
            guard.PersistElapsed ??= seconds =>
            {
                state.ElapsedWallTimeSeconds = Math.Round(seconds, 1);
                state.Save(statePath);
            };
            using IDisposable guardScope = ResourceGuardScope.Activate(guard);
            try
            {
                guard.EnsureWallTimeAvailableAtStart();
            }
            catch (ResourceLimitException stop)
            {
                RecordWorkflowStop(state, statePath, guard, stop, stepState: null);
                throw;
            }

            IArtifactPinRegistry activePins = pinRegistry ?? new ArtifactPinRegistry();

            var result = new WorkflowExecutionResult
            {
                State = state,
                Graph = manifest,
                StateFilePath = statePath,
                GraphFilePath = graphPath
            };

            foreach (WorkflowStepConfig step in validation.TopologicalOrder)
            {
                string stepId = step.Id.Trim();
                string stepDir = Path.Combine(workflowDir, stepId);
                Directory.CreateDirectory(stepDir);
                string candidatesPath = Path.Combine(stepDir, CandidatesFileName);
                string configHash = ComputeStepConfigHash(step, baseContext);

                WorkflowStepState stepState = EnsureStepState(state, step, baseContext);

                if (resume
                    && stepState.Status == WorkflowStepStatus.Completed
                    && StepHashMatches(stepState.ConfigHash, step, baseContext)
                    && File.Exists(candidatesPath))
                {
                    CandidateCollection cached = CandidateCollection.Load(candidatesPath);
                    result.StepOutputs[stepId] = cached;

                    if (step.Type == WorkflowStepType.Select)
                        PinCandidates(activePins, cached.Candidates, $"Resumed selection from step '{stepId}'");

                    Console.WriteLine(
                        $"{OutputConventions.ResumeTag} Workflow step '{stepId}' ({step.Type}) already completed "
                        + $"({cached.Candidates.Count} candidate(s)) — skipping.");
                    continue;
                }

                stepState.ConfigHash = configHash;
                stepState.Status = WorkflowStepStatus.Running;
                stepState.StartedUtc ??= DateTime.UtcNow;
                stepState.ErrorMessage = null;
                state.Save(statePath);

                Console.WriteLine($"{OutputConventions.SystemTag} Workflow step '{stepId}' ({step.Type}) starting...");

                try
                {
                    guard.ThrowIfAnyExceeded(); // WP 7.5.5: wall time, disk, RAM before every step

                    CandidateCollection output;
                    switch (step.Type)
                    {
                        case WorkflowStepType.Optimize:
                            output = ExecuteOptimizeStep(
                                step, project, ResolveStepContext(step, baseContext), stepDir, manifest, result.StepOutputs, activePins, resume);
                            break;

                        case WorkflowStepType.Select:
                        {
                            bool paused = ExecuteSelectStep(
                                step, stepDir, result.StepOutputs, activePins, resume, out output);
                            if (paused)
                            {
                                stepState.Status = WorkflowStepStatus.PausedForApproval;
                                stepState.InputCandidateCount = GetInputCandidates(step, result.StepOutputs).Count;
                                stepState.OutputCandidateCount = output.Candidates.Count;
                                stepState.CandidatesFile = candidatesPath;
                                state.OverallStatus = WorkflowStepStatus.PausedForApproval;
                                state.ElapsedWallTimeSeconds = Math.Round(guard.ElapsedSeconds, 1);
                                state.Save(statePath);

                                result.StepOutputs[stepId] = output;
                                result.PausedForApproval = true;
                                result.PausedStepId = stepId;

                                Console.WriteLine(
                                    $"{OutputConventions.SystemTag} Workflow paused at Select step '{stepId}' for human approval. "
                                    + $"Review '{JsonConfigLoader.Label(Path.Combine(stepDir, SelectedCandidatesFileName))}', "
                                    + $"save '{ApprovedCandidatesFileName}' (or set Approved=true), and re-run with --resume.");
                                return result;
                            }
                            break;
                        }

                        case WorkflowStepType.Transform:
                            output = ExecuteTransformStep(step, project, baseContext, stepDir, result.StepOutputs);
                            break;

                        case WorkflowStepType.TopologyOptimize:
                            output = ExecuteTopologyOptimizeStep(step, baseContext, stepDir, result.StepOutputs);
                            break;

                        case WorkflowStepType.Evaluate:
                            output = step.FeedbackLoop?.Enabled == true
                                ? ExecuteFeedbackEvaluateStep(step, project, baseContext, ResolveStepContext(step, baseContext), stepDir,
                                    validation.TopologicalOrder, result.StepOutputs, activePins, resume)
                                : ExecuteEvaluateStep(step, project, ResolveStepContext(step, baseContext), stepDir, result.StepOutputs, activePins, resume);
                            break;

                        default:
                            throw new InvalidOperationException($"Unsupported workflow step type: {step.Type}");
                    }

                    AnnotateResultGrades(step, baseContext, output);
                    output.Save(candidatesPath);
                    result.StepOutputs[stepId] = output;

                    stepState.Status = WorkflowStepStatus.Completed;
                    stepState.FinishedUtc = DateTime.UtcNow;
                    stepState.InputCandidateCount = WorkflowValidator.GetInputStepIds(step).Count == 0
                        ? 0
                        : GetInputCandidates(step, result.StepOutputs).Count;
                    stepState.OutputCandidateCount = output.Candidates.Count;
                    stepState.CandidatesFile = candidatesPath;
                    state.ElapsedWallTimeSeconds = Math.Round(guard.ElapsedSeconds, 1);
                    state.Save(statePath);

                    Console.WriteLine(
                        $"{OutputConventions.SystemTag} Workflow step '{stepId}' ({step.Type}) completed "
                        + $"with {output.Candidates.Count} candidate(s).");
                }
                catch (ResourceLimitException stop)
                {
                    RecordWorkflowStop(state, statePath, guard, stop, stepState);
                    throw;
                }
                catch (Exception ex)
                {
                    stepState.Status = WorkflowStepStatus.Failed;
                    stepState.FinishedUtc = DateTime.UtcNow;
                    stepState.ErrorMessage = ex.Message;
                    state.OverallStatus = WorkflowStepStatus.Failed;
                    state.ElapsedWallTimeSeconds = Math.Round(guard.ElapsedSeconds, 1);
                    state.Save(statePath);
                    throw;
                }
            }

            state.OverallStatus = WorkflowStepStatus.Completed;
            state.ElapsedWallTimeSeconds = Math.Round(guard.ElapsedSeconds, 1);
            state.Save(statePath);
            return result;
        }

        /// <summary>
        /// WP 7.5.5: optional externally supplied guard (tests, embedding hosts). <c>null</c> = resolved from
        /// <c>simulation.json</c> and <c>.control-room/project_brief.json</c> (<see cref="ResourceBudgetResolver"/>).
        /// </summary>
        public ResourceGuardMonitor? ResourceGuard { get; set; }

        private static ResourceGuardMonitor CreateGuard(
            ProjectContext baseContext, string resultsRoot, string workflowDir, WorkflowState state, bool resume)
        {
            ResourceBudget budget = ResourceBudgetResolver.Resolve(baseContext.Simulation, baseContext.ProjectDirectory);
            double prior = 0;
            if (resume)
            {
                IEnumerable<string> stepDirs = Directory.Exists(workflowDir)
                    ? Directory.EnumerateDirectories(workflowDir).OrderBy(d => d, StringComparer.Ordinal)
                    : Enumerable.Empty<string>();
                prior = ResourceGuardMonitor.LoadPriorElapsedSeconds(state.ElapsedWallTimeSeconds, stepDirs);
            }
            if (budget.HasAnyLimit)
            {
                Console.WriteLine($"{OutputConventions.ResourceTag} Hard limits: {budget.Describe()}.");
                if (prior > 0)
                    Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0} Wall time of earlier sessions: {1:0.##} h (cumulative across --resume).", OutputConventions.ResourceTag, prior / 3600.0));
            }
            return new ResourceGuardMonitor(budget, resultsRoot, prior);
        }

        /// <summary>
        /// WP 7.5.5: records a resource stop in <c>workflow-state.json</c>: the running step becomes <c>Failed</c> (so
        /// <c>--resume</c> re-enters it; its journal is not completed), <c>StopReason</c> / <c>StopMessage</c> and the
        /// cumulative <c>ElapsedWallTimeSeconds</c> are stored. Completed steps and their candidates are untouched.
        /// </summary>
        private static void RecordWorkflowStop(
            WorkflowState state, string statePath, ResourceGuardMonitor guard, ResourceLimitException stop, WorkflowStepState? stepState)
        {
            if (stepState != null)
            {
                stepState.Status = WorkflowStepStatus.Failed;
                stepState.FinishedUtc = DateTime.UtcNow;
                stepState.ErrorMessage = stop.Message;
            }
            state.OverallStatus = WorkflowStepStatus.Failed;
            state.StopReason = stop.StopReason;
            state.StopMessage = stop.Message;
            state.ElapsedWallTimeSeconds = Math.Round(guard.ElapsedSeconds, 1);
            state.Save(statePath);
            Console.WriteLine($"{OutputConventions.ResourceTag} Workflow stopped ({stop.StopReason}); state saved to {JsonConfigLoader.Label(statePath)}. Continue with --resume.");
        }

        /// <summary>Metadata key carrying each candidate's result grade (Phase 5.1 WP10).</summary>
        public const string ResultGradeMetadataKey = "ResultGrade";

        /// <summary>
        /// Phase 5.1 WP10: grades every candidate. Solver steps grade their own result (presets, overrides, gates,
        /// FEM convergence); Select / Transform steps keep the upstream grade; topology-optimization output is
        /// Exploration until it has been validated by a StandardFine FEM evaluation. Every geometry artifact gets a
        /// <c>&lt;file&gt;.resultgrade.json</c> sidecar so an exported part always carries its grade.
        /// </summary>
        internal static void AnnotateResultGrades(WorkflowStepConfig step, ProjectContext baseContext, CandidateCollection output)
        {
            ResultGradeReport? stepGrade = step.Type switch
            {
                WorkflowStepType.Optimize or WorkflowStepType.Evaluate => ResultGrading.ForConfiguration(
                    baseContext.Simulation, step.Stages ?? baseContext.Simulation.Stages, WorkflowValidator.CollectPresetOverrides(baseContext)),
                WorkflowStepType.TopologyOptimize => new ResultGradeReport(ResultGrading.Exploration,
                    new[] { $"topology-optimization output of step '{step.Id}' is not yet validated by a StandardFine FEM evaluation" }),
                _ => null
            };

            foreach (CandidateRecord c in output.Candidates)
            {
                ResultGradeReport grade;
                if (stepGrade != null && step.Type is WorkflowStepType.Optimize or WorkflowStepType.Evaluate)
                    grade = ResultGrading.ForResult(stepGrade, c.Metrics, !c.SimulationFailed, c.Feasible, c.FidelityLevel);
                else if (stepGrade != null)
                    grade = stepGrade;
                else
                    grade = c.Metadata.TryGetValue(ResultGradeMetadataKey, out string? upstream) && upstream == ResultGrading.Final
                        ? new ResultGradeReport(ResultGrading.Final, Array.Empty<string>())
                        : new ResultGradeReport(ResultGrading.Exploration,
                            c.Metadata.TryGetValue(ResultGradeMetadataKey + "Reasons", out string? r) && !string.IsNullOrEmpty(r)
                                ? r.Split(" | ") : new[] { "upstream result is not graded Final" });

                c.Metadata[ResultGradeMetadataKey] = grade.Grade;
                c.Metadata[ResultGradeMetadataKey + "Reasons"] = string.Join(" | ", grade.Reasons);
                c.Metrics[ResultGrading.MetricName] = grade.IsFinal ? 1f : 0f;

                foreach (var art in c.Artifacts)
                {
                    if (!art.Key.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(art.Value) || !File.Exists(art.Value)) continue;
                    try
                    {
                        var sidecar = new System.Text.Json.Nodes.JsonObject
                        {
                            ["ResultGrade"] = grade.Grade,
                            ["Reasons"] = new System.Text.Json.Nodes.JsonArray(grade.Reasons.Select(x => (System.Text.Json.Nodes.JsonNode?)x).ToArray()),
                            ["Candidate"] = c.CandidateId,
                            ["Step"] = step.Id,
                            ["Artifact"] = art.Key,
                            ["Note"] = grade.IsFinal
                                ? "Computed at StandardFine with all gates passed."
                                : "EXPLORATION ONLY: not a final design. Recompute at *:StandardFine."
                        };
                        File.WriteAllText(art.Value + ".resultgrade.json", sidecar.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    }
                    catch (IOException)
                    {
                        // Sidecar is informational; never fail the workflow on it.
                    }
                }
            }
        }

        private CandidateCollection ExecuteOptimizeStep(
            WorkflowStepConfig step,
            IProjectDefinition project,
            ProjectContext baseContext,
            string stepDir,
            WorkflowGraphManifest manifest,
            Dictionary<string, CandidateCollection> stepOutputs,
            IArtifactPinRegistry pinRegistry,
            bool resume)
        {
            string stepId = step.Id.Trim();

            // Pre-run janitor pin propagation: protect enough top-K / Pareto variants for all downstream consumers.
            int requiredTopK = ComputeRequiredTopKForOptimizeStep(stepId, manifest.JanitorPinBoundaries);
            pinRegistry.DownstreamRequiredTopK = requiredTopK;

            WorkflowControllerSession session = _controllerFactory.CreateForStep(
                project, baseContext, step, stepDir, pinRegistry, resume);
            session.Controller.PinRegistry = pinRegistry;

            // Optional warm-start from an earlier step's top candidate.
            if (!string.IsNullOrWhiteSpace(step.SeedFromStep)
                && stepOutputs.TryGetValue(step.SeedFromStep.Trim(), out CandidateCollection? seedCollection)
                && seedCollection.Candidates.Count > 0)
            {
                var seedCandidates = seedCollection.Candidates
                    .Where(c => c.Feasible && !c.SimulationFailed)
                    .OrderByDescending(c => float.IsFinite(c.Fitness) ? c.Fitness : float.NegativeInfinity)
                    .ThenBy(c => c.CandidateId, StringComparer.Ordinal)
                    .Take(step.WarmStartTopK > 0 ? step.WarmStartTopK : 1)
                    .ToList();

                if (seedCandidates.Count > 0)
                {
                    CandidateRecord bestSeed = seedCandidates[0];
                    foreach (var kvp in bestSeed.Parameters)
                    {
                        if (session.SimulationContext.CurrentBaseParameters.ContainsKey(kvp.Key))
                            session.SimulationContext.CurrentBaseParameters[kvp.Key] = kvp.Value;
                    }
                }
            }

            session.Controller.RunOptimization();
            session.Journal?.MarkCompleted();
            session.OnCompleted?.Invoke();

            return CandidateCollection.FromModelRecords(stepId, WorkflowStepType.Optimize.ToString(), session.SimulationContext.History);
        }

        private bool ExecuteSelectStep(
            WorkflowStepConfig step,
            string stepDir,
            Dictionary<string, CandidateCollection> stepOutputs,
            IArtifactPinRegistry pinRegistry,
            bool resume,
            out CandidateCollection output)
        {
            string stepId = step.Id.Trim();
            string selectedPath = Path.Combine(stepDir, SelectedCandidatesFileName);
            string approvedPath = Path.Combine(stepDir, ApprovedCandidatesFileName);
            string candidatesPath = Path.Combine(stepDir, CandidatesFileName);

            if (step.PauseForApproval)
            {
                if (File.Exists(approvedPath))
                {
                    CandidateCollection approved = CandidateCollection.Load(approvedPath);
                    approved.StepId = stepId;
                    approved.StepType = WorkflowStepType.Select.ToString();
                    approved.Approved = true;
                    PinCandidates(pinRegistry, approved.Candidates, $"Approved selection in step '{stepId}'");
                    output = approved;
                    return false;
                }

                if (resume && File.Exists(selectedPath))
                {
                    CandidateCollection existing = CandidateCollection.Load(selectedPath);
                    if (existing.Approved)
                    {
                        existing.StepId = stepId;
                        existing.StepType = WorkflowStepType.Select.ToString();
                        PinCandidates(pinRegistry, existing.Candidates, $"Approved selection in step '{stepId}'");
                        output = existing;
                        return false;
                    }
                }
            }

            List<CandidateRecord> incoming = GetInputCandidates(step, stepOutputs);
            List<CandidateRecord> selected = CandidateSelector.Select(incoming, step)
                .Select(c =>
                {
                    CandidateRecord clone = c.Clone();
                    clone.SourceStepId = stepId;
                    return clone;
                })
                .ToList();

            output = new CandidateCollection
            {
                StepId = stepId,
                StepType = WorkflowStepType.Select.ToString(),
                GeneratedUtc = DateTime.UtcNow,
                Approved = !step.PauseForApproval,
                Candidates = selected
            };

            PinCandidates(pinRegistry, selected, $"Selected by step '{stepId}'");

            if (step.PauseForApproval)
            {
                output.Save(selectedPath);
                output.Save(candidatesPath);
                return true;
            }

            return false;
        }

        private CandidateCollection ExecuteTransformStep(
            WorkflowStepConfig step,
            IProjectDefinition project,
            ProjectContext baseContext,
            string stepDir,
            Dictionary<string, CandidateCollection> stepOutputs)
        {
            string stepId = step.Id.Trim();
            string transformerName = (step.Transformer ?? string.Empty).Trim();

            IVariantTransformer? transformer = _transformerRegistry.Resolve(transformerName, baseContext);
            if (transformer == null && project is IWorkflowProjectDefinition wfProject)
                transformer = wfProject.CreateTransformer(transformerName, baseContext);

            if (transformer == null)
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} Transform step '{stepId}' could not resolve transformer '{transformerName}'.");

            List<CandidateRecord> incoming = GetInputCandidates(step, stepOutputs);
            var transformContext = new TransformContext(baseContext, step, stepDir, step.Options);
            var results = new List<CandidateRecord>(incoming.Count);

            foreach (CandidateRecord candidate in incoming)
            {
                CandidateRecord transformed = transformer.Transform(candidate.Clone(), transformContext);
                transformed.SourceStepId = stepId;
                results.Add(transformed);
            }

            return new CandidateCollection
            {
                StepId = stepId,
                StepType = WorkflowStepType.Transform.ToString(),
                GeneratedUtc = DateTime.UtcNow,
                Candidates = results
            };
        }

        private CandidateCollection ExecuteTopologyOptimizeStep(
            WorkflowStepConfig step,
            ProjectContext baseContext,
            string stepDir,
            Dictionary<string, CandidateCollection> stepOutputs)
        {
            string stepId = step.Id.Trim();
            string backend = (step.Backend ?? string.Empty).Trim();

            ITopologyOptimizer? optimizer = _topologyOptimizerRegistry.Resolve(backend, baseContext);
            if (optimizer == null)
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} TopologyOptimize step '{stepId}' could not resolve backend '{backend}'.");

            List<CandidateRecord> incoming = GetInputCandidates(step, stepOutputs);
            var results = new List<CandidateRecord>(incoming.Count);

            foreach (CandidateRecord candidate in incoming)
            {
                var request = new TopologyOptimizationRequest(candidate.Clone(), step, stepDir, baseContext);
                CandidateRecord optimized = optimizer.Optimize(request);
                optimized.SourceStepId = stepId;
                results.Add(optimized);
            }

            return new CandidateCollection
            {
                StepId = stepId,
                StepType = WorkflowStepType.TopologyOptimize.ToString(),
                GeneratedUtc = DateTime.UtcNow,
                Candidates = results
            };
        }

        private CandidateCollection ExecuteEvaluateStep(
            WorkflowStepConfig step,
            IProjectDefinition project,
            ProjectContext baseContext,
            string stepDir,
            Dictionary<string, CandidateCollection> stepOutputs,
            IArtifactPinRegistry pinRegistry,
            bool resume)
        {
            string stepId = step.Id.Trim();
            List<CandidateRecord> incoming = GetInputCandidates(step, stepOutputs);

            WorkflowControllerSession session = _controllerFactory.CreateForStep(
                project, baseContext, step, stepDir, pinRegistry, resume);
            session.Controller.PinRegistry = pinRegistry;

            var evaluated = new List<CandidateRecord>(incoming.Count);
            int failedCount = 0;
            var failureDetails = new List<string>();

            for (int i = 0; i < incoming.Count; i++)
            {
                CandidateRecord source = incoming[i];
                var parameters = new Dictionary<string, float>(baseContext.Project.BaseParameters, StringComparer.Ordinal);
                foreach (var kvp in source.Parameters)
                    parameters[kvp.Key] = kvp.Value;

                int iter = source.Iteration > 0 ? source.Iteration : 1;
                int varIdx = source.Variant > 0 ? source.Variant : i + 1;

                ModelRecord modelRecord = session.Controller.EvaluateVariant(
                    parameters,
                    iter,
                    varIdx,
                    evaluateFitness: true,
                    seedArtifacts: source.Artifacts,
                    seedMetrics: source.Metrics);

                CandidateRecord updated = CandidateRecord.FromModelRecord(modelRecord, stepId);
                if (modelRecord.SimulationFailed)
                {
                    failedCount++;
                    string reason = string.IsNullOrWhiteSpace(modelRecord.FailureReason) ? "simulation aborted" : modelRecord.FailureReason;
                    failureDetails.Add($"{updated.CandidateId} ({reason})");
                }
                if (!string.IsNullOrWhiteSpace(source.CandidateId))
                    updated.CandidateId = source.CandidateId;
                updated.OriginStepId = source.OriginStepId;

                if (step.PreserveArtifacts)
                {
                    foreach (var kvp in source.Artifacts)
                    {
                        if (!updated.Artifacts.ContainsKey(kvp.Key))
                            updated.Artifacts[kvp.Key] = kvp.Value;
                    }
                }

                foreach (var kvp in source.Metrics)
                {
                    if (!updated.Metrics.ContainsKey(kvp.Key))
                        updated.Metrics[kvp.Key] = kvp.Value;
                }

                foreach (var kvp in source.Metadata)
                    updated.Metadata[kvp.Key] = kvp.Value;

                evaluated.Add(updated);
            }

            // Every evaluated candidate aborted: the step has no usable result, so it must not report Completed
            // (the journal is deliberately not marked completed so --resume retries the evaluations).
            if (evaluated.Count > 0 && failedCount == evaluated.Count)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} Evaluate step '{stepId}' failed: all {evaluated.Count} candidate evaluation(s) aborted "
                    + $"({string.Join("; ", failureDetails)}). See the [ERROR] lines above for the cause.");
            }

            if (failedCount > 0)
            {
                SimulationLog.Warning(
                    $"[WORKFLOW] Evaluate step '{stepId}': {failedCount}/{evaluated.Count} candidate evaluation(s) aborted "
                    + $"({string.Join("; ", failureDetails)}); continuing with the remaining candidates.");
            }

            session.Journal?.MarkCompleted();
            session.OnCompleted?.Invoke();

            if (step.ComputeFinalRanking && evaluated.Count > 0)
            {
                var frontIds = CandidateSelector.ComputeNonDominatedFront(evaluated)
                    .Select(c => c.CandidateId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (CandidateRecord c in evaluated)
                    c.ParetoOptimal = frontIds.Contains(c.CandidateId);

                evaluated.Sort((a, b) =>
                {
                    bool aFin = float.IsFinite(a.Fitness);
                    bool bFin = float.IsFinite(b.Fitness);
                    if (aFin && !bFin) return -1;
                    if (!aFin && bFin) return 1;
                    int cmp = b.Fitness.CompareTo(a.Fitness);
                    return cmp != 0 ? cmp : string.Compare(a.CandidateId, b.CandidateId, StringComparison.Ordinal);
                });
            }

            return new CandidateCollection
            {
                StepId = stepId,
                StepType = WorkflowStepType.Evaluate.ToString(),
                GeneratedUtc = DateTime.UtcNow,
                Candidates = evaluated
            };
        }

        /// <summary>
        /// WP 7.5-FEM.2B: Evaluate step with <see cref="WorkflowStepConfig.FeedbackLoop"/>. Every incoming (grown and
        /// reconstructed) candidate is checked by CalculiX; <see cref="TopologyFeedbackOrchestrator"/> then re-runs the topology
        /// and reconstruction steps with the CalculiX feedback until the requirements hold, and the best verified design is
        /// returned. Loop evaluations use the single production mesh; reinforcement decisions and accepted designs run the
        /// full h vs. h/1.5 check. Writes <c>topology_feedback_journal.json</c> into the step directory.
        /// </summary>
        private CandidateCollection ExecuteFeedbackEvaluateStep(
            WorkflowStepConfig step,
            IProjectDefinition project,
            ProjectContext baseContext,
            ProjectContext stepContext,
            string stepDir,
            IReadOnlyList<WorkflowStepConfig> allSteps,
            Dictionary<string, CandidateCollection> stepOutputs,
            IArtifactPinRegistry pinRegistry,
            bool resume)
        {
            string stepId = step.Id.Trim();
            TopologyFeedbackConfig fb = step.FeedbackLoop!;
            var stepById = new Dictionary<string, WorkflowStepConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (WorkflowStepConfig s in allSteps) stepById[s.Id.Trim()] = s;
            if (!TopologyFeedbackOrchestrator.TryResolveSteps(step, stepById, out WorkflowStepConfig? topoStep, out WorkflowStepConfig? reconStep, out string? problem))
                throw new InvalidOperationException($"{OutputConventions.ConfigTag} FeedbackLoop of step '{stepId}': {problem}");

            ITopologyOptimizer optimizer = _topologyOptimizerRegistry.Resolve((topoStep!.Backend ?? string.Empty).Trim(), baseContext)
                ?? throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} FeedbackLoop of step '{stepId}' could not resolve topology backend '{topoStep.Backend}'.");
            IVariantTransformer? reconstructor = null;
            if (reconStep != null)
            {
                string name = (reconStep.Transformer ?? string.Empty).Trim();
                reconstructor = _transformerRegistry.Resolve(name, baseContext)
                    ?? (project as IWorkflowProjectDefinition)?.CreateTransformer(name, baseContext)
                    ?? throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} FeedbackLoop of step '{stepId}' could not resolve reconstruction transformer '{name}'.");
            }

            List<CandidateRecord> topologyInputs = GetInputCandidates(topoStep, stepOutputs);
            List<CandidateRecord> incoming = GetInputCandidates(step, stepOutputs);

            WorkflowControllerSession session = _controllerFactory.CreateForStep(project, stepContext, step, stepDir, pinRegistry, resume);
            session.Controller.PinRegistry = pinRegistry;

            var outputs = new List<CandidateRecord>(incoming.Count);
            var journals = new List<TopologyFeedbackResult>(incoming.Count);
            for (int i = 0; i < incoming.Count; i++)
            {
                CandidateRecord designed = incoming[i];
                CandidateRecord? source = topologyInputs.FirstOrDefault(c => string.Equals(c.CandidateId, designed.CandidateId, StringComparison.Ordinal));
                if (source == null)
                    throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} FeedbackLoop of step '{stepId}': candidate '{designed.CandidateId}' has no input in topology step '{topoStep.Id}'.");

                int iter = designed.Iteration > 0 ? designed.Iteration : 1;
                int varIdx = designed.Variant > 0 ? designed.Variant : i + 1;
                CandidateRecord Evaluate(CandidateRecord candidate, bool requireFullConvergenceCheck)
                    => EvaluateFeedbackCandidate(session, stepContext, step, candidate, iter, varIdx, requireFullConvergenceCheck);

                string candidateDir = Path.Combine(stepDir, "feedback", SanitizeSegment(designed.CandidateId));
                var loop = new TopologyFeedbackOrchestrator(fb, optimizer, topoStep, reconstructor, reconStep, baseContext, Evaluate, candidateDir);
                TopologyFeedbackResult feedback = loop.Run(source, designed);
                journals.Add(feedback);

                CandidateRecord best = feedback.BestCandidate ?? designed.Clone();
                if (feedback.BestCandidate == null)
                {
                    best.SimulationFailed = true;
                    TopologyFeedbackOrchestrator.AnnotateCandidate(best, feedback);
                }
                best.SourceStepId = stepId;
                if (!string.IsNullOrWhiteSpace(designed.CandidateId)) best.CandidateId = designed.CandidateId;
                best.OriginStepId = designed.OriginStepId;
                outputs.Add(best);
            }

            TopologyFeedbackOrchestrator.WriteJournal(Path.Combine(stepDir, TopologyFeedbackOrchestrator.JournalFileName), journals);

            if (outputs.Count > 0 && outputs.All(c => c.SimulationFailed))
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} Evaluate step '{stepId}' failed: no candidate produced an evaluated design in the topology feedback loop. "
                    + $"See '{JsonConfigLoader.Label(Path.Combine(stepDir, TopologyFeedbackOrchestrator.JournalFileName))}'.");

            session.Journal?.MarkCompleted();
            session.OnCompleted?.Invoke();

            return new CandidateCollection
            {
                StepId = stepId,
                StepType = WorkflowStepType.Evaluate.ToString(),
                GeneratedUtc = DateTime.UtcNow,
                Candidates = outputs
            };
        }

        /// <summary>
        /// Evaluator callback of the feedback loop: one CalculiX evaluation of <paramref name="candidate"/> through the step's
        /// controller. <paramref name="requireFullConvergenceCheck"/> = false runs the single production mesh (WP 7.5-FEM.3A loop
        /// mode), true the full h vs. h/1.5 check with singularity detection. Every call gets its own run tag (form, cycle,
        /// mesh mode), so evaluations never share meshes, case directories or journal entries.
        /// </summary>
        private static CandidateRecord EvaluateFeedbackCandidate(
            WorkflowControllerSession session, ProjectContext stepContext, WorkflowStepConfig step, CandidateRecord candidate,
            int iteration, int variant, bool requireFullConvergenceCheck)
        {
            var parameters = new Dictionary<string, float>(stepContext.Project.BaseParameters, StringComparer.Ordinal);
            foreach (var kvp in candidate.Parameters) parameters[kvp.Key] = kvp.Value;
            string form = candidate.Metadata.GetValueOrDefault(TopologyFeedbackOrchestrator.FormMetadataKey) ?? "0";
            string cycle = candidate.Metadata.GetValueOrDefault(TopologyFeedbackOrchestrator.CycleMetadataKey) ?? "0";
            string tag = $"FbF{form}C{cycle}{(requireFullConvergenceCheck ? "Full" : "")}";

            SimulationContext sim = session.SimulationContext;
            bool previous = sim.DeferFemConvergenceToVerification;
            sim.DeferFemConvergenceToVerification = !requireFullConvergenceCheck;
            ModelRecord record;
            try
            {
                record = session.Controller.EvaluateVariant(
                    parameters, iteration, variant, evaluateFitness: true,
                    seedArtifacts: candidate.Artifacts, seedMetrics: candidate.Metrics, customTag: tag);
            }
            finally
            {
                sim.DeferFemConvergenceToVerification = previous;
            }

            CandidateRecord updated = CandidateRecord.FromModelRecord(record, step.Id.Trim());
            updated.CandidateId = candidate.CandidateId;
            updated.OriginStepId = candidate.OriginStepId;
            if (step.PreserveArtifacts)
                foreach (var kvp in candidate.Artifacts)
                    updated.Artifacts.TryAdd(kvp.Key, kvp.Value);
            foreach (var kvp in candidate.Metrics)
                updated.Metrics.TryAdd(kvp.Key, kvp.Value);
            foreach (var kvp in candidate.Metadata)
                updated.Metadata[kvp.Key] = kvp.Value;
            updated.Metadata["TopologyFeedbackMeshCheck"] = requireFullConvergenceCheck ? "h vs. h/1.5" : "single production mesh";
            return updated;
        }

        private static string SanitizeSegment(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "candidate";
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw.Trim()) sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' || c == ':' ? '_' : c);
            return sb.ToString();
        }

        internal static List<CandidateRecord> GetInputCandidates(
            WorkflowStepConfig step,
            Dictionary<string, CandidateCollection> stepOutputs)
        {
            if (step.InputSteps is { Count: > 0 })
                return MergeInputCandidates(step, WorkflowValidator.GetInputStepIds(step), stepOutputs);

            if (string.IsNullOrWhiteSpace(step.InputStep))
                return new List<CandidateRecord>();

            string inputId = step.InputStep.Trim();
            if (!stepOutputs.TryGetValue(inputId, out CandidateCollection? upstream))
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} Step '{step.Id}' expected candidates from upstream step '{inputId}', which has no output.");

            return upstream.Candidates;
        }

        /// <summary>
        /// O9: merges the candidates of several upstream steps in the listed order. Every candidate is cloned and tagged
        /// with <see cref="CandidateRecord.OriginStepId"/> (an origin already set further upstream is kept); a
        /// <c>CandidateId</c> that occurs in more than one upstream step is made unique as <c>"{stepId}:{candidateId}"</c>.
        /// </summary>
        internal static List<CandidateRecord> MergeInputCandidates(
            WorkflowStepConfig step,
            IReadOnlyList<string> inputIds,
            IReadOnlyDictionary<string, CandidateCollection> stepOutputs)
        {
            var collections = new List<(string StepId, List<CandidateRecord> Candidates)>(inputIds.Count);
            foreach (string inputId in inputIds)
            {
                if (!stepOutputs.TryGetValue(inputId, out CandidateCollection? upstream))
                    throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} Step '{step.Id}' expected candidates from upstream step '{inputId}', which has no output.");
                collections.Add((inputId, upstream.Candidates));
            }

            // IDs produced by more than one upstream step collide (e.g. Gen1_Var1 from two Optimize families).
            var stepsPerId = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (stepId, candidates) in collections)
            {
                foreach (CandidateRecord c in candidates)
                {
                    string id = c.CandidateId ?? string.Empty;
                    if (!stepsPerId.TryGetValue(id, out HashSet<string>? owners))
                        stepsPerId[id] = owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    owners.Add(stepId);
                }
            }

            var merged = new List<CandidateRecord>();
            foreach (var (stepId, candidates) in collections)
            {
                foreach (CandidateRecord c in candidates)
                {
                    CandidateRecord clone = c.Clone();
                    clone.OriginStepId ??= stepId;
                    string id = clone.CandidateId ?? string.Empty;
                    if (stepsPerId.TryGetValue(id, out HashSet<string>? owners) && owners.Count > 1)
                        clone.CandidateId = $"{stepId}:{id}";
                    merged.Add(clone);
                }
            }

            return merged;
        }

        /// <summary>
        /// O9: project context for an <c>Optimize</c>/<c>Evaluate</c> step with its own <see cref="WorkflowStepConfig.ParameterBounds"/>
        /// / <see cref="WorkflowStepConfig.BaseParameters"/>. Returns <paramref name="baseContext"/> unchanged when the step
        /// declares neither; otherwise a copy (the global project is never mutated): step bounds replace the project bounds,
        /// step base parameters overlay the project base parameters, and <c>MaxDeviations</c> are re-derived for the step
        /// bounds exactly like <see cref="ProjectConfigDto.ToProjectConfig"/> (explicit project deviations are kept).
        /// </summary>
        internal static ProjectContext ResolveStepContext(WorkflowStepConfig step, ProjectContext baseContext)
        {
            bool hasBounds = step.ParameterBounds is { Count: > 0 };
            bool hasBase = step.BaseParameters is { Count: > 0 };
            if (!hasBounds && !hasBase)
                return baseContext;

            ProjectConfig global = baseContext.Project;
            var dto = ProjectConfigDto.FromProjectConfig(global);

            if (hasBounds)
            {
                dto.ParameterBounds = step.ParameterBounds!.ToDictionary(
                    kv => kv.Key,
                    kv => new ParameterBoundsDto { Min = kv.Value.Min, Max = kv.Value.Max });

                // Keep only project deviations of parameters this step still optimizes; derive the rest from the step bounds.
                dto.MaxDeviations = global.MaxDeviations
                    .Where(kv => dto.ParameterBounds.ContainsKey(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
            }

            if (hasBase)
            {
                foreach (var kv in step.BaseParameters!)
                    dto.BaseParameters[kv.Key] = kv.Value;
            }

            ProjectConfig stepProject = dto.ToProjectConfig();
            var context = new ProjectContext(
                baseContext.Name,
                baseContext.ProjectDirectory,
                baseContext.ConfigDirectory,
                baseContext.Simulation,
                stepProject);
            context.Loaded.AddRange(baseContext.Loaded);
            return context;
        }

        private static int ComputeRequiredTopKForOptimizeStep(string optimizeStepId, IReadOnlyList<JanitorPinBoundary> boundaries)
        {
            int maxRequired = 0;
            foreach (JanitorPinBoundary boundary in boundaries)
            {
                if (!string.Equals(boundary.OptimizeStepId, optimizeStepId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (boundary.RequiredTopK == int.MaxValue)
                    return int.MaxValue;
                if (boundary.RequiredTopK > maxRequired)
                    maxRequired = boundary.RequiredTopK;
            }
            return maxRequired;
        }

        private static void PinCandidates(IArtifactPinRegistry pinRegistry, IEnumerable<CandidateRecord> candidates, string reason)
        {
            foreach (CandidateRecord candidate in candidates)
            {
                if (candidate.Iteration > 0 || candidate.Variant > 0)
                    pinRegistry.Pin(candidate.Iteration, candidate.Variant, reason);
            }
        }

        private static WorkflowState LoadOrCreateState(
            string statePath,
            WorkflowConfig workflow,
            ProjectContext baseContext,
            IReadOnlyList<WorkflowStepConfig> orderedSteps,
            bool resume)
        {
            if (resume && File.Exists(statePath))
            {
                WorkflowState loaded = WorkflowState.Load(statePath);
                foreach (WorkflowStepConfig step in orderedSteps)
                    EnsureStepState(loaded, step, baseContext);
                return loaded;
            }

            var fresh = new WorkflowState
            {
                WorkflowName = string.IsNullOrWhiteSpace(workflow.WorkflowName) ? baseContext.Name : workflow.WorkflowName,
                ProjectName = baseContext.Name,
                StartedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                OverallStatus = WorkflowStepStatus.Pending
            };

            foreach (WorkflowStepConfig step in orderedSteps)
                EnsureStepState(fresh, step, baseContext);

            return fresh;
        }

        private static WorkflowStepState EnsureStepState(WorkflowState state, WorkflowStepConfig step, ProjectContext? context = null)
        {
            string stepId = step.Id.Trim();
            WorkflowStepState? existing = state.FindStep(stepId);
            if (existing != null)
                return existing;

            var created = new WorkflowStepState
            {
                StepId = stepId,
                StepType = step.Type,
                Status = WorkflowStepStatus.Pending,
                ConfigHash = ComputeStepConfigHash(step, context)
            };
            state.Steps.Add(created);
            return created;
        }

        public static string ComputeStepConfigHash(WorkflowStepConfig step)
            => ComputeStepConfigHash(step, null);

        /// <summary>
        /// Hash of everything that decides whether a completed step may be skipped by <c>--resume</c>: the step
        /// definition plus (when <paramref name="context"/> is given) the stage list the step runs with (steps that do
        /// not declare their own <c>Stages</c> inherit <c>simulation.json</c>) and the committed
        /// <c>solvers/*.json</c> files. Machine-specific <c>*.local.json</c> files are excluded and the file content is
        /// canonicalized (comments/whitespace/line endings/key order) so Windows/WSL checkouts hash identically.
        /// Without such inputs the result equals the plain step hash (existing <c>workflow-state.json</c> files stay valid).
        /// </summary>
        public static string ComputeStepConfigHash(WorkflowStepConfig step, ProjectContext? context)
            => ComputeStepConfigHash(step, context, legacy: false);

        /// <summary>
        /// WP 7.5.5: the step hash as computed before run budgets were excluded. A completed step whose stored hash matches
        /// this legacy form is still skipped by <c>--resume</c>, so upgrading never re-runs finished steps.
        /// </summary>
        public static string ComputeLegacyStepConfigHash(WorkflowStepConfig step, ProjectContext? context)
            => ComputeStepConfigHash(step, context, legacy: true);

        /// <summary>True when <paramref name="storedHash"/> matches the current or the pre-WP 7.5.5 step hash.</summary>
        public static bool StepHashMatches(string? storedHash, WorkflowStepConfig step, ProjectContext? context)
            => !string.IsNullOrEmpty(storedHash)
               && (string.Equals(storedHash, ComputeStepConfigHash(step, context), StringComparison.Ordinal)
                   || string.Equals(storedHash, ComputeLegacyStepConfigHash(step, context), StringComparison.Ordinal));

        /// <summary>
        /// WP 7.5.5: run budgets (<c>MaxWallTimeHours</c>, <c>MaxRamGb</c>, <c>Storage.MaxDiskUsageGb</c>,
        /// <c>Storage.MinFreeDiskSpaceGb</c>) and solver <c>TimeoutSeconds</c> never decide whether a step must re-run.
        /// Keys are only removed when present, so hashes without them are unchanged.
        /// </summary>
        private static void StripBudgetKeys(JsonNode? node, bool isSimulation)
        {
            if (node is not JsonObject obj) return;
            if (isSimulation)
            {
                obj.Remove(nameof(SimulationConfig.MaxWallTimeHours));
                obj.Remove(nameof(SimulationConfig.MaxRamGb));
                if (obj[nameof(SimulationConfig.Storage)] is JsonObject storage)
                {
                    storage.Remove(nameof(StorageConfig.MaxDiskUsageGb));
                    storage.Remove(nameof(StorageConfig.MinFreeDiskSpaceGb));
                }
                if (obj[nameof(SimulationConfig.Stages)] is JsonArray nestedStages) StripStageTimeouts(nestedStages);
            }
            else
            {
                foreach (string key in ConfigFingerprint.ExcludedSolverKeys) obj.Remove(key);
            }
        }

        private static void StripStageTimeouts(JsonArray stages)
        {
            foreach (JsonNode? stage in stages)
            {
                if (stage is not JsonObject stageObj) continue;
                foreach (string key in ConfigFingerprint.ExcludedSolverKeys) stageObj.Remove(key);
                if (stageObj[nameof(StageConfigDto.SolverOverrides)] is JsonObject overrides)
                    foreach (string key in ConfigFingerprint.ExcludedSolverKeys) overrides.Remove(key);
            }
        }

        private static string ComputeStepConfigHash(WorkflowStepConfig step, ProjectContext? context, bool legacy)
        {
            string serialized = SerializeStepForHash(step, legacy);

            if (context != null)
            {
                var extra = new StringBuilder();

                if (step.Stages == null && context.Simulation.Stages is { Count: > 0 } inheritedStages)
                {
                    string stagesJson = JsonSerializer.Serialize(inheritedStages, HashJsonOptions);
                    if (!legacy && JsonSerializer.SerializeToNode(inheritedStages, HashJsonOptions) is JsonArray stagesNode)
                    {
                        StripStageTimeouts(stagesNode);
                        stagesJson = stagesNode.ToJsonString(HashJsonOptions);
                    }
                    extra.Append("\n#stages:").Append(stagesJson);
                }

                string? solversDir = string.IsNullOrWhiteSpace(context.ProjectDirectory)
                    ? null
                    : Path.Combine(context.ProjectDirectory, "solvers");
                if (solversDir != null && Directory.Exists(solversDir))
                {
                    foreach (string file in Directory.EnumerateFiles(solversDir, "*.json")
                                 .Where(f => !f.EndsWith(JsonConfigLoader.MachineSpecificSuffix, StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                    {
                        extra.Append("\n#solvers/").Append(Path.GetFileName(file).ToLowerInvariant())
                            .Append(':').Append(CanonicalizeJsonFile(file, stripBudgets: !legacy));
                    }
                }

                if (extra.Length > 0)
                    serialized += extra.ToString();
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(serialized));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Serializes the step for <see cref="ComputeStepConfigHash(WorkflowStepConfig, ProjectContext?)"/>. The O9 fields
        /// (<c>InputSteps</c>, <c>ParameterBounds</c>, <c>BaseParameters</c>, <c>DiversityWeight</c>, <c>DiversityFeaturePrefix</c>)
        /// are omitted while they hold their defaults, so hashes in existing <c>workflow-state.json</c> files stay valid.
        /// </summary>
        private static string SerializeStepForHash(WorkflowStepConfig step, bool legacy)
        {
            JsonNode? node = JsonSerializer.SerializeToNode(step, HashJsonOptions);
            if (node is not JsonObject obj)
                return JsonSerializer.Serialize(step, HashJsonOptions);

            var defaults = new WorkflowStepConfig();
            if (step.InputSteps is not { Count: > 0 }) obj.Remove(nameof(WorkflowStepConfig.InputSteps));
            if (step.ParameterBounds is not { Count: > 0 }) obj.Remove(nameof(WorkflowStepConfig.ParameterBounds));
            if (step.BaseParameters is not { Count: > 0 }) obj.Remove(nameof(WorkflowStepConfig.BaseParameters));
            if (step.DiversityWeight.Equals(defaults.DiversityWeight)) obj.Remove(nameof(WorkflowStepConfig.DiversityWeight));
            if (string.Equals(step.DiversityFeaturePrefix, defaults.DiversityFeaturePrefix, StringComparison.Ordinal))
                obj.Remove(nameof(WorkflowStepConfig.DiversityFeaturePrefix));
            // WP 7.5-FEM.2B: omitted while unset, so hashes in existing workflow-state.json files stay valid
            if (step.FeedbackLoop == null) obj.Remove(nameof(WorkflowStepConfig.FeedbackLoop));

            if (!legacy)
            {
                if (obj[nameof(WorkflowStepConfig.Stages)] is JsonArray stepStages) StripStageTimeouts(stepStages);
                StripBudgetKeys(obj[nameof(WorkflowStepConfig.SimulationOverrides)], isSimulation: true);
            }

            return obj.ToJsonString(HashJsonOptions);
        }

        private static string CanonicalizeJsonFile(string path, bool stripBudgets)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (IOException) { return "(unreadable)"; }

            try
            {
                JsonNode? node = JsonNode.Parse(
                    text,
                    documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (stripBudgets) StripBudgetKeys(node, isSimulation: false);
                return CanonicalJson(node);
            }
            catch (JsonException)
            {
                return text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            }
        }

        private static string CanonicalJson(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    return "{" + string.Join(",", obj
                        .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
                        .Select(kvp => JsonSerializer.Serialize(kvp.Key) + ":" + CanonicalJson(kvp.Value))) + "}";
                case JsonArray arr:
                    return "[" + string.Join(",", arr.Select(CanonicalJson)) + "]";
                case null:
                    return "null";
                default:
                    return node.ToJsonString();
            }
        }
    }
}
