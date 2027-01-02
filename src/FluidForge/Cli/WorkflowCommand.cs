using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;

namespace FluidForge.Cli
{
    /// <summary>
    /// CLI entry points for Level-2 workflow inspection (<c>--explain-workflow</c>),
    /// dry-run validation (<c>--check</c>), and execution (<c>--workflow</c> / auto-detected <c>workflow.json</c>).
    /// </summary>
    internal static class WorkflowCommand
    {
        public const string DefaultWorkflowFileName = "workflow.json";

        private static readonly JsonSerializerOptions WorkflowJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>Returns true when the project directory contains a default <c>workflow.json</c>.</summary>
        public static bool HasProjectWorkflowFile(ProjectContext context)
        {
            if (string.IsNullOrWhiteSpace(context.ProjectDirectory))
                return false;

            return File.Exists(Path.Combine(context.ProjectDirectory, DefaultWorkflowFileName));
        }

        /// <summary>
        /// Attempts to load a <see cref="WorkflowConfig"/> from <paramref name="explicitWorkflowPath"/>
        /// or from <c>&lt;ProjectDirectory&gt;/workflow.json</c>.
        /// </summary>
        public static bool TryLoadWorkflow(
            ProjectContext context,
            string? explicitWorkflowPath,
            out WorkflowConfig? workflow,
            out string? resolvedPath)
        {
            workflow = null;
            resolvedPath = null;

            string? candidatePath = null;
            if (!string.IsNullOrWhiteSpace(explicitWorkflowPath))
            {
                string trimmed = explicitWorkflowPath.Trim();
                if (File.Exists(trimmed))
                {
                    candidatePath = Path.GetFullPath(trimmed);
                }
                else if (!Path.IsPathRooted(trimmed) && !string.IsNullOrWhiteSpace(context.ProjectDirectory))
                {
                    string projectRelative = Path.Combine(context.ProjectDirectory, trimmed);
                    if (File.Exists(projectRelative))
                        candidatePath = Path.GetFullPath(projectRelative);
                }

                if (candidatePath == null)
                    throw new FileNotFoundException(
                        $"{OutputConventions.ConfigTag} Workflow file not found: '{explicitWorkflowPath}'.",
                        explicitWorkflowPath);
            }
            else if (!string.IsNullOrWhiteSpace(context.ProjectDirectory))
            {
                string defaultPath = Path.Combine(context.ProjectDirectory, DefaultWorkflowFileName);
                if (File.Exists(defaultPath))
                    candidatePath = Path.GetFullPath(defaultPath);
            }

            if (candidatePath == null)
                return false;

            string json = File.ReadAllText(candidatePath);
            try
            {
                JsonNode? rootNode = JsonNode.Parse(
                    json,
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });

                if (rootNode is not JsonObject rootObj)
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} '{candidatePath}' must contain a JSON object.");

                ConfigSchema.Validate(typeof(WorkflowConfig), rootObj, candidatePath);

                workflow = JsonSerializer.Deserialize<WorkflowConfig>(json, WorkflowJsonOptions)
                    ?? throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Failed to deserialize workflow from '{candidatePath}'.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} '{candidatePath}' is not valid workflow JSON: {ex.Message}", ex);
            }

            workflow.Steps ??= new List<WorkflowStepConfig>();
            if (string.IsNullOrWhiteSpace(workflow.WorkflowName))
                workflow.WorkflowName = context.Name;

            resolvedPath = candidatePath;
            return true;
        }

        /// <summary>
        /// Builds a synthetic single-step <see cref="WorkflowConfig"/> for projects without <c>workflow.json</c>
        /// so <c>--explain-workflow</c> and <c>--check</c> work uniformly on all projects.
        /// </summary>
        public static WorkflowConfig BuildSyntheticWorkflow(ProjectContext context)
        {
            return new WorkflowConfig
            {
                WorkflowName = context.Name,
                Steps = new List<WorkflowStepConfig>
                {
                    new WorkflowStepConfig
                    {
                        Id = "optimize",
                        Type = WorkflowStepType.Optimize,
                        Stages = context.Simulation.Stages
                    }
                }
            };
        }

        /// <summary>
        /// Renders the project's workflow graph in ASCII, Mermaid, or JSON format (<c>--explain-workflow</c>).
        /// </summary>
        public static void ExplainWorkflow(
            IProjectDefinition definition,
            ProjectContext context,
            string? explicitWorkflowPath,
            string format,
            string? outFile)
        {
            TryLoadSolverOptionsBestEffort(definition, context, new List<string>());

            WorkflowConfig workflow = TryLoadWorkflow(context, explicitWorkflowPath, out WorkflowConfig? loaded, out _)
                ? loaded!
                : BuildSyntheticWorkflow(context);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow,
                context,
                definition,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());
            WorkflowGraphManifest manifest = WorkflowGraphExporter.BuildManifest(workflow, context, validation);

            string normalizedFormat = string.IsNullOrWhiteSpace(format) ? "ascii" : format.Trim().ToLowerInvariant();
            string rendered = normalizedFormat switch
            {
                "ascii" => WorkflowGraphExporter.RenderAscii(manifest),
                "mermaid" => WorkflowGraphExporter.RenderMermaid(manifest),
                "json" => WorkflowGraphExporter.RenderJson(manifest),
                _ => throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} Unknown --format '{format}'. Supported formats: ascii, mermaid, json.")
            };

            if (!string.IsNullOrWhiteSpace(outFile))
            {
                string fullOut = Path.GetFullPath(outFile);
                string? dir = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(fullOut, rendered);
                Console.WriteLine($"{OutputConventions.ConfigTag} Wrote workflow graph ({normalizedFormat}) to {JsonConfigLoader.Label(fullOut)}");
                return;
            }

            Console.Write(rendered);
        }

        /// <summary>
        /// Runs static dry-run validation (<c>--check</c>) and prints diagnostics &amp; preset override diffs.
        /// Returns <c>true</c> if valid (exit code 0), <c>false</c> if errors exist (exit code 1).
        /// </summary>
        public static bool CheckProject(
            IProjectDefinition definition,
            ProjectContext context,
            string? explicitWorkflowPath)
        {
            var stageConfigErrors = new List<string>();
            TryLoadSolverOptionsBestEffort(definition, context, stageConfigErrors);

            bool hasWorkflowFile = TryLoadWorkflow(context, explicitWorkflowPath, out WorkflowConfig? loaded, out string? resolvedPath);
            WorkflowConfig workflow = hasWorkflowFile ? loaded! : BuildSyntheticWorkflow(context);
            CheckStepStagesBuild(workflow, context, stageConfigErrors);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow,
                context,
                definition,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());

            Console.WriteLine($"[CHECK] Project: {context.Name}");
            Console.WriteLine($"[CHECK] Workflow: {(hasWorkflowFile ? JsonConfigLoader.Label(resolvedPath!) : "(synthetic single-step)")}");
            if (!string.IsNullOrWhiteSpace(context.Simulation.Preset))
                Console.WriteLine($"[CHECK] Preset:   {context.Simulation.Preset}");

            if (validation.PresetOverrides.Count > 0)
            {
                Console.WriteLine($"[CHECK] Preset overrides ({validation.PresetOverrides.Count}):");
                foreach (PresetOverrideSummary ov in validation.PresetOverrides)
                {
                    string gate = ov.IsQualityGateOverride ? " [QUALITY GATE OVERRIDE]" : "";
                    Console.WriteLine($"  - [{ov.Section}] {ov.Key}: {ov.PresetValue} -> {ov.EffectiveValue} ({ov.OverriddenBy}){gate}");
                }
            }

            ResultGradeReport grade = WorkflowResultGrade(workflow, context, validation);
            Console.WriteLine($"[CHECK] ResultGrade: {grade.Grade}");
            if (!grade.IsFinal)
            {
                Console.WriteLine(ResultGrading.Banner);
                foreach (string r in grade.Reasons)
                    Console.WriteLine($"  - {r}");
            }

            var warnings = validation.Warnings.ToList();
            var errors = validation.Errors.ToList();
            foreach (string message in stageConfigErrors.Distinct())
                errors.Add(new WorkflowDiagnostic(WorkflowDiagnosticSeverity.Error, "WF_STAGE_CONFIG", null, message));

            // Phase 6 (6A.6): the agent logbook is checked against its contract; problems are warnings, never errors
            // (the logbook documents the work, it does not gate it).
            foreach (string problem in Core.ControlRoom.LogbookContract.CheckProject(context.ProjectDirectory))
                warnings.Add(new WorkflowDiagnostic(WorkflowDiagnosticSeverity.Warning, "CR_LOGBOOK", null, problem));

            foreach (WorkflowDiagnostic w in warnings)
                Console.WriteLine($"[WARNING] [{w.Code}] {w.Message}");

            foreach (WorkflowDiagnostic e in errors)
                Console.WriteLine($"[ERROR]   [{e.Code}] {e.Message}");

            if (errors.Count == 0)
            {
                Console.WriteLine($"[CHECK] VALID ({workflow.Steps.Count} step(s), {warnings.Count} warning(s), 0 error(s)).");
                return true;
            }

            Console.WriteLine($"[CHECK] INVALID ({errors.Count} error(s), {warnings.Count} warning(s)).");
            return false;
        }

        /// <summary>
        /// Executes a Level-2 workflow DAG inside the project's geometry kernel.
        /// </summary>
        public static WorkflowExecutionResult RunWorkflow(
            IProjectDefinition definition,
            ProjectContext context,
            string? explicitWorkflowPath,
            string[] args,
            bool resume)
        {
            if (!TryLoadWorkflow(context, explicitWorkflowPath, out WorkflowConfig? workflow, out string? resolvedPath)
                || workflow == null)
            {
                throw new FileNotFoundException(
                    $"{OutputConventions.ConfigTag} No workflow.json found for project '{context.Name}'.");
            }

            Console.WriteLine(
                $"{OutputConventions.SystemTag} {(resume ? "Resuming" : "Starting")} workflow '{workflow.WorkflowName}' "
                + $"from {JsonConfigLoader.Label(resolvedPath!)}");

            string resultsRoot = SimulationContext.DefaultWorkingDirectory(context.Project);
            Directory.CreateDirectory(resultsRoot);
            ResultProtection.Release(resultsRoot); // K5: writers must not fail on sealed results of earlier runs

            IGeometryKernel kernel = definition.CreateKernel();
            SolverStage[] baseStages = definition.CreateStages(context);
            float effectiveVoxelResolution = VoxelResolutionAdvisor.Resolve(context.Simulation, context.Project, baseStages);

            // WP 7.5-FEM.2B carry-over: the explicit --workflow path reaches the fingerprint salt and the specification tracker.
            var factory = new CliWorkflowControllerFactory(SolverStageFactory.Default) { WorkflowFile = resolvedPath };
            var orchestrator = new WorkflowOrchestrator(
                factory,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());
            WorkflowExecutionResult? executionResult = null;

            kernel.RunHosted(effectiveVoxelResolution, () =>
            {
                executionResult = orchestrator.Run(
                    workflow,
                    definition,
                    context,
                    resultsRoot,
                    resume: resume);
            });

            return executionResult!;
        }

        /// <summary>
        /// Grade of the workflow's final result: the grade of the last step that runs solver stages (the step that
        /// produces the reported metrics / exported part), plus preset-owned overrides.
        /// </summary>
        internal static ResultGradeReport WorkflowResultGrade(WorkflowConfig workflow, ProjectContext context, WorkflowValidationResult validation)
        {
            WorkflowStepConfig? last = (validation.TopologicalOrder.Count > 0 ? validation.TopologicalOrder : workflow.Steps ?? new List<WorkflowStepConfig>())
                .LastOrDefault(s => s != null && (s.Type == WorkflowStepType.Optimize || s.Type == WorkflowStepType.Evaluate));
            IReadOnlyList<StageConfigDto>? stages = last?.Stages ?? context.Simulation.Stages;
            return ResultGrading.ForConfiguration(context.Simulation, stages, validation.PresetOverrides);
        }

        private static void TryLoadSolverOptionsBestEffort(IProjectDefinition definition, ProjectContext context, List<string> configErrors)
        {
            try
            {
                definition.CreateStages(context);
            }
            catch (Exception ex) when (ex.Message.Contains(OutputConventions.ConfigTag, StringComparison.Ordinal))
            {
                // A [CONFIG] error (e.g. unsupported FEM LoadSource, incomplete material) must fail --check.
                configErrors.Add(ex.Message);
            }
            catch
            {
                // Best-effort: surface solver options for preset diff even if external runtime tools are absent.
            }
        }

        /// <summary>
        /// Builds the solver stages of every workflow step exactly as the run would (solver options + load-case
        /// validation, no tool execution) and records <c>[CONFIG]</c> errors, so <c>--check</c> catches them before a run.
        /// </summary>
        private static void CheckStepStagesBuild(WorkflowConfig workflow, ProjectContext context, List<string> configErrors)
        {
            foreach (WorkflowStepConfig step in workflow.Steps ?? new List<WorkflowStepConfig>())
            {
                if (step?.Stages == null || step.Stages.Count == 0)
                    continue;
                try
                {
                    ProjectContext stepContext = CliWorkflowControllerFactory.BuildStepProjectContext(context, step);
                    SolverStageFactory.Default.BuildStages(stepContext, step.Stages);
                }
                catch (Exception ex) when (ex.Message.Contains(OutputConventions.ConfigTag, StringComparison.Ordinal))
                {
                    configErrors.Add($"Step '{step.Id}': {ex.Message}");
                }
                catch
                {
                    // Non-config failures (e.g. missing runtime tools) are reported by 'doctor', not by --check.
                }
            }
        }

        internal sealed class CliWorkflowControllerFactory : IWorkflowControllerFactory
        {
            private readonly ISolverStageFactory _stageFactory;

            public CliWorkflowControllerFactory(ISolverStageFactory stageFactory)
            {
                _stageFactory = stageFactory;
            }

            /// <summary>Resolved workflow file of this run (explicit <c>--workflow</c> path or <c>workflow.json</c>).</summary>
            public string? WorkflowFile { get; init; }

            public WorkflowControllerSession CreateForStep(
                IProjectDefinition project,
                ProjectContext baseContext,
                WorkflowStepConfig step,
                string stepWorkingDirectory,
                IArtifactPinRegistry pinRegistry,
                bool resume)
            {
                ProjectContext stepContext = BuildStepProjectContext(baseContext, step);
                var simContext = new SimulationContext(stepContext.Simulation, stepContext.Project, stepWorkingDirectory);
                simContext.EnsureDirectories();
                simContext.ConfigResultGrade = ResultGrading.ForConfiguration(
                    stepContext.Simulation,
                    step.Stages ?? stepContext.Simulation.Stages,
                    WorkflowValidator.CollectPresetOverrides(stepContext));
                if (!simContext.ConfigResultGrade.IsFinal)
                {
                    Console.WriteLine($"{OutputConventions.SystemTag} Workflow step '{step.Id}':");
                    OptimizeCommand.PrintGradeBanner(simContext.ConfigResultGrade);
                }

                IWorkflowProjectDefinition? wfProject = project as IWorkflowProjectDefinition;

                IGeometryGenerator geometry = !string.IsNullOrWhiteSpace(step.GeneratorName) && wfProject != null
                    ? wfProject.CreateGenerator(step.GeneratorName.Trim(), stepContext) ?? project.CreateGeometry(stepContext)
                    : project.CreateGeometry(stepContext);

                IFitnessCalculator fitness = !string.IsNullOrWhiteSpace(step.EvaluatorName) && wfProject != null
                    ? wfProject.CreateEvaluator(step.EvaluatorName.Trim(), stepContext) ?? project.CreateFitness(stepContext)
                    : project.CreateFitness(stepContext);

                List<StageConfigDto>? stageDtos = step.Stages ?? stepContext.Simulation.Stages;
                SolverStage[] stages = stageDtos != null && stageDtos.Count > 0
                    ? _stageFactory.BuildStages(stepContext, stageDtos)
                    : project.CreateStages(stepContext);

                (int seed, RunJournal? journal, string effectiveConfigHash) = PrepareStepJournal(stepContext, step, stepWorkingDirectory, resume, WorkflowFile);
                simContext.EffectiveConfigHash = effectiveConfigHash;

                IModelValidator validator = new ChampionValidator(fitness, RunSeed.ForValidator(seed), stepContext.Project.ParameterBounds);
                IOptimizationAlgorithm optimizer = OptimizationAlgorithmFactory.Create(
                    stepContext.Simulation.OptimizationAlgorithm, fitness, RunSeed.ForOptimizer(seed));

                if (step.Type == WorkflowStepType.Optimize)
                    (optimizer as IOptimizationPreflight)?.Preflight(simContext);

                IGeometryConstraintEvaluator? geometryConstraints = step.Type == WorkflowStepType.Evaluate
                    ? null
                    : project.CreateGeometryConstraints(stepContext);
                var activeStageIds = stages.Select(s => s.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
                var requiredMetrics = fitness.GetRequiredMetrics(activeStageIds);

                var controller = new WorkflowController(
                    geometry,
                    stages,
                    validator,
                    optimizer,
                    simContext,
                    requiredMetrics,
                    journal: journal,
                    geometryConstraints: geometryConstraints)
                {
                    MeshDimensions = CalibrationCommand.ResolveMeshDimensions(stepContext),
                    PinRegistry = pinRegistry
                };

                EffectiveConfigWriter.Write(stepWorkingDirectory, stepContext, simContext);

                // Phase 6 (6A.5): specification versioning per step working directory; a baseline (run 0) only for
                // Optimize steps (Evaluate steps re-evaluate given candidates).
                OptimizeCommand.AttachSpecification(controller, stepContext, stepWorkingDirectory, WorkflowFile);
                if (step.Type != WorkflowStepType.Optimize) controller.BaselineParameters = null;

                // WP 7.5-FEM.3A: only multi-candidate Optimize steps defer the FEM double-mesh check to ChampionVerification;
                // Evaluate steps (single workflow evaluations) keep the full h vs. h/1.5 check.
                if (step.Type == WorkflowStepType.Optimize)
                    OptimizeCommand.EnableLoopVerificationStrategy(simContext, stepContext.Simulation, stageDtos);

                return new WorkflowControllerSession(controller, simContext, stepContext, journal);
            }

            private static (int Seed, RunJournal? Journal, string EffectiveConfigHash) PrepareStepJournal(
                ProjectContext stepContext,
                WorkflowStepConfig step,
                string stepWorkingDirectory,
                bool resume,
                string? workflowFile = null)
            {
                SortedDictionary<string, string> configurationSections = ConfigFingerprint.Sections(stepContext, workflowFile);
                string effectiveConfigHash = ConfigFingerprint.Combine(configurationSections);
                string simHashNoMaxIter = ConfigFingerprint.SimulationHashWithoutMaxIterations(stepContext);
                string? projectsRoot = string.IsNullOrEmpty(stepContext.ProjectDirectory)
                    ? null
                    : Path.GetDirectoryName(stepContext.ProjectDirectory);
                RunInfoSource source = RunInfoWriter.ReadSourceState(ProjectPaths.ResolveRepositoryRoot(projectsRoot));

                string journalFilePath = Path.Combine(stepWorkingDirectory, RunJournal.DirectoryName, RunJournal.FileName);
                if (resume && File.Exists(journalFilePath))
                {
                    ResumePlan plan = RunResume.Prepare(
                        stepWorkingDirectory,
                        stepContext.Name,
                        configurationSections,
                        stepContext.Simulation.RandomSeed,
                        source,
                        stepContext.Simulation.MaxIterations,
                        simHashNoMaxIter,
                        ConfigFingerprint.LegacySections(stepContext, workflowFile));
                    if (!plan.AlreadyCompleted && plan.Journal != null)
                    {
                        Console.WriteLine(
                            $"{OutputConventions.ResumeTag} Step '{step.Id}': {plan.StoredSimulations} evaluation(s) restored, "
                            + $"random seed {plan.Seed} from journal.");
                        return (plan.Seed, plan.Journal, effectiveConfigHash);
                    }
                }

                int seed = RunSeed.Resolve(stepContext.Simulation.RandomSeed);
                RunJournal journal = RunJournal.StartNew(
                    stepWorkingDirectory,
                    RunResume.CreateHeader(
                        stepContext.Name,
                        seed,
                        configurationSections,
                        source,
                        stepContext.Simulation.MaxIterations,
                        simHashNoMaxIter),
                    out _);
                return (seed, journal, effectiveConfigHash);
            }

            internal static ProjectContext BuildStepProjectContext(ProjectContext baseContext, WorkflowStepConfig step)
            {
                SimulationConfig sim;
                ConfigLoadReport simReport;

                if (!string.IsNullOrWhiteSpace(step.SimulationConfig) && !string.IsNullOrWhiteSpace(baseContext.ProjectDirectory))
                {
                    string relPath = step.SimulationConfig.Trim();
                    string? presetName = JsonConfigLoader.PeekProjectStringKey("Preset", relPath, baseContext.ProjectDirectory)
                                         ?? baseContext.Simulation.Preset;
                    PresetDefinition? preset = SimulationPresets.ResolveSimulationPreset(presetName);
                    ConfigLoadResult<SimulationConfig> loaded = JsonConfigLoader.LoadForProjectWithOverlay(
                        SimulationConfig.CreateDefault(),
                        relPath,
                        baseContext.ProjectDirectory,
                        preset?.Name,
                        preset?.SimulationOverrides,
                        baseContext.ConfigDirectory,
                        step.SimulationOverrides,
                        inlineOverlaySourceLabel: $"step:{step.Id}");
                    sim = loaded.Value;
                    simReport = loaded.Report;
                    if (preset != null) sim.Preset = preset.Name;
                }
                else if (step.SimulationOverrides != null && step.SimulationOverrides.Count > 0)
                {
                    ConfigLoadResult<SimulationConfig> loaded = JsonConfigLoader.LoadWithPresetCore(
                        baseContext.Simulation,
                        presetName: null,
                        presetOverlay: null,
                        printOrigins: false,
                        inlineOverlay: step.SimulationOverrides,
                        inlineOverlaySourceLabel: $"step:{step.Id}");
                    sim = loaded.Value;
                    simReport = loaded.Report;
                }
                else
                {
                    // Clone SimulationConfig so step-local mutations (e.g. Stages) never mutate baseContext.Simulation.
                    sim = JsonSerializer.Deserialize<SimulationConfig>(
                        JsonSerializer.Serialize(baseContext.Simulation, WorkflowJsonOptions),
                        WorkflowJsonOptions) ?? SimulationConfig.CreateDefault();
                    simReport = new ConfigLoadReport();
                    LoadedConfiguration? existingSim = baseContext.Loaded.FirstOrDefault(
                        l => string.Equals(l.Name, "simulation.json", StringComparison.OrdinalIgnoreCase));
                    if (existingSim != null)
                    {
                        foreach (var kvp in existingSim.Report.Origins)
                            simReport.Origins[kvp.Key] = kvp.Value;
                        simReport.PresetOverrides.AddRange(existingSim.Report.PresetOverrides);
                        simReport.MachineOverrides.AddRange(existingSim.Report.MachineOverrides);
                    }
                }

                if (step.Stages != null && step.Stages.Count > 0)
                {
                    sim.Stages = step.Stages;
                    simReport.Origins["Stages"] = $"step:{step.Id}";
                }

                var stepContext = new ProjectContext(
                    baseContext.Name,
                    baseContext.ProjectDirectory,
                    baseContext.ConfigDirectory,
                    sim,
                    baseContext.Project);

                bool replacedSimulation = false;
                foreach (LoadedConfiguration loaded in baseContext.Loaded)
                {
                    if (string.Equals(loaded.Name, "simulation.json", StringComparison.OrdinalIgnoreCase))
                    {
                        stepContext.Loaded.Add(new LoadedConfiguration("simulation.json", sim, simReport));
                        replacedSimulation = true;
                    }
                    else
                    {
                        stepContext.Loaded.Add(loaded);
                    }
                }

                if (!replacedSimulation)
                    stepContext.Loaded.Add(new LoadedConfiguration("simulation.json", sim, simReport));

                return stepContext;
            }
        }
    }
}
