using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using FluidForge.Composition;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// Loads project configuration, runs the optimization loop, and formats error reports.
    /// </summary>
    internal static class OptimizeCommand
    {
        /// <summary>Loads framework and project configuration and builds the <see cref="ProjectContext"/>.</summary>
        public static ProjectContext LoadConfiguration(
            IProjectDefinition definition, string? projectDirectoryArgument, string? presetOverride = null)
        {
            string name = definition.Name;
            string? projectDirectory = ProjectPaths.ResolveProjectDirectory(name, projectDirectoryArgument);

            if (projectDirectory == null)
                throw new InvalidOperationException(
                    $"[PROJECT] No folder {ProjectPaths.SourceDirectoryName}/{ProjectPaths.ProjectsDirectoryName}/{name}/ "
                    + $"was found for project '{name}'. That folder holds project.json, simulation.json, and solvers/*.json. "
                    + $"Searched upwards from {JsonConfigLoader.Label(Environment.CurrentDirectory)}; another location "
                    + $"can be specified via the {ProjectPaths.ProjectsDirectoryVariable} environment variable "
                    + "or as the second positional argument.");

            Console.WriteLine($"{OutputConventions.ConfigTag} Project directory: {JsonConfigLoader.Label(projectDirectory)}");

            string? requestedPreset = presetOverride ?? JsonConfigLoader.PeekProjectStringKey("Preset", "simulation.json", projectDirectory);
            PresetDefinition? preset = SimulationPresets.ResolveSimulationPreset(requestedPreset);
            if (preset != null)
            {
                Console.WriteLine($"{OutputConventions.ConfigTag} Active preset (Layer 1.5): {preset.Name}");
                if (preset.IsPlaceholder)
                {
                    Console.WriteLine(
                        $"{OutputConventions.ConfigTag} Notice: '{preset.Name}' is a Phase 3 placeholder (OpenFOAM); "
                        + "only budget/convergence defaults apply.");
                }
            }

            var simulation = JsonConfigLoader.LoadForProjectWithPreset(
                SimulationConfig.CreateDefault(),
                "simulation.json",
                projectDirectory,
                preset?.Name,
                preset?.SimulationOverrides);
            simulation.Report.PrintMachineOverrideWarning(name);
            if (preset != null)
                simulation.Value.Preset = preset.Name; // canonical name: aliases and overrides resolve to the same configuration

            var project = JsonConfigLoader.LoadForProject(
                ProjectConfigDto.FromProjectConfig(definition.CreateDefaults()), ProjectPaths.ManifestFileName, projectDirectory);
            project.Report.PrintMachineOverrideWarning(name);

            ProjectConfig projectConfig = project.Value.ToProjectConfig();
            projectConfig.ProjectName = name;

            var context = new ProjectContext(name, projectDirectory, null, simulation.Value, projectConfig);
            context.Record("simulation.json", simulation);
            context.Record(ProjectPaths.ManifestFileName, project);
            return context;
        }

        /// <summary>
        /// Phase 5.1 WP10 startup banner: printed whenever the configuration is not production grade, so an exploration run
        /// can never be mistaken for a design result.
        /// </summary>
        public static void PrintGradeBanner(ResultGradeReport grade)
        {
            if (grade.IsFinal)
            {
                Console.WriteLine($"{OutputConventions.ConfigTag} ResultGrade: Final (all stages at StandardFine, no preset-owned overrides).");
                return;
            }
            Console.WriteLine(ResultGrading.Banner);
            Console.WriteLine($"{OutputConventions.ConfigTag} ResultGrade: Exploration because:");
            foreach (string r in grade.Reasons)
                Console.WriteLine($"  - {r}");
        }

        /// <summary>Wires the project components and launches the run inside the geometry kernel.</summary>
        public static void RunOptimization(IProjectDefinition definition, ProjectContext context, string[] args, bool resume)
        {
            Console.WriteLine(resume
                ? $"{OutputConventions.SystemTag} Resuming aborted run: {context.Name}"
                : $"{OutputConventions.SystemTag} Starting project: {context.Name}");

            IGeometryGenerator geometry = definition.CreateGeometry(context);
            IFitnessCalculator fitness = definition.CreateFitness(context);
            IGeometryKernel kernel = definition.CreateKernel();
            SolverStage[] stages = definition.CreateStages(context);

            var simulationContext = new SimulationContext(context.Simulation, context.Project);
            simulationContext.EnsureDirectories();
            ResultProtection.Release(simulationContext.WorkingDirectory); // K5: sealed results of an earlier run
            simulationContext.ConfigResultGrade = ResultGrading.ForConfiguration(
                context.Simulation, context.Simulation.Stages, Core.Workflow.WorkflowValidator.CollectPresetOverrides(context));
            PrintGradeBanner(simulationContext.ConfigResultGrade);

            var simulationReport = context.Loaded.FirstOrDefault(l => l.Name == "simulation.json")?.Report;
            MeshCalibration.ValidateConfig(context.Simulation, simulationReport, context.Name);
            MeshCalibration.ValidatePrecalibrationSupport(context.Simulation, definition);
            MeshCalibration.ValidateYPlusConsistency(
                context, calibrationActive: context.Simulation.MeshCalibration.Mode.Equals("Auto", StringComparison.OrdinalIgnoreCase));

            string workingDirectory = simulationContext.WorkingDirectory;
            if (!TryPrepareJournal(context, args, workingDirectory, resume, out int seed, out RunJournal? journal, out string effectiveConfigHash) || journal == null)
            {
                Console.WriteLine($"{OutputConventions.ResumeTag} Run is already completed; nothing to do.");
                return;
            }
            simulationContext.EffectiveConfigHash = effectiveConfigHash;

            IModelValidator validator = new ChampionValidator(fitness, RunSeed.ForValidator(seed), context.Project.ParameterBounds);
            IOptimizationAlgorithm optimizer = OptimizationAlgorithmFactory.Create(
                context.Simulation.OptimizationAlgorithm, fitness, RunSeed.ForOptimizer(seed));
            (optimizer as IOptimizationPreflight)?.Preflight(simulationContext);

            IGeometryConstraintEvaluator? geometryConstraints = definition.CreateGeometryConstraints(context);
            var activeStageIds = stages.Select(s => s.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
            var requiredMetrics = fitness.GetRequiredMetrics(activeStageIds);
            var controller = new WorkflowController(
                geometry, stages, validator, optimizer, simulationContext, requiredMetrics, journal, geometryConstraints)
            {
                MeshDimensions = CalibrationCommand.ResolveMeshDimensions(context)
            };
            controller.FineVerification = CreateFineVerification(
                definition, context, simulationContext, fitness, validator, optimizer, journal);
            AttachSpecification(controller, context, workingDirectory);

            float effectiveVoxelResolution = VoxelResolutionAdvisor.Resolve(context.Simulation, context.Project, stages);

            // WP 7.5.5: hard wall-time / disk / RAM guard (simulation.json wins, fallback: brief Budget). Wall time is
            // cumulative across --resume (run-info.json ElapsedWallTimeSeconds, fallback: journal durations).
            ResourceGuardMonitor guard = CreateResourceGuard(context, workingDirectory, resume);
            controller.ResourceGuard = guard;

            kernel.RunHosted(effectiveVoxelResolution, () =>
            {
                using IDisposable guardScope = ResourceGuardScope.Activate(guard); // covers calibration and verification too
                try
                {
                    guard.EnsureWallTimeAvailableAtStart();
                    WorkflowController calibrationController = controller;
                    if (stages.Length > 1)
                    {
                        SolverStage[] calStages = CalibrationCommand.SelectCalibrationStages(stages);
                        var calStageIds = calStages.Select(s => s.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
                        calibrationController = new WorkflowController(
                            geometry, calStages, validator, optimizer, simulationContext, fitness.GetRequiredMetrics(calStageIds), journal, geometryConstraints)
                        {
                            MeshDimensions = controller.MeshDimensions,
                            ResourceGuard = guard
                        };
                    }

                    ApplyMeshCalibration(definition, context, simulationContext, calibrationController, fitness, validator, optimizer, journal);

                    string effectiveConfig = EffectiveConfigWriter.Write(simulationContext.WorkingDirectory, context, simulationContext);
                    Console.WriteLine("==================================================");
                    Console.WriteLine("  FLUIDFORGE CFD OPTIMIZATION FRAMEWORK");
                    Console.WriteLine($"  Project:         {context.Name}");
                    Console.WriteLine($"  Geometry Kernel: {kernel.Name}");
                    Console.WriteLine($"  Results:         {JsonConfigLoader.Label(simulationContext.WorkingDirectory)}");
                    Console.WriteLine($"  Configuration:   {JsonConfigLoader.Label(effectiveConfig)}");
                    Console.WriteLine("==================================================");

                    // WP 7.5-FEM.3A: after calibration, loop candidates of a StandardFine FEM run use the single production
                    // mesh; ChampionVerification (FidelityLevels.Verification) runs the full h vs. h/1.5 check.
                    EnableLoopVerificationStrategy(simulationContext, context.Simulation, context.Simulation.Stages);

                    controller.RunOptimization();
                    journal.MarkCompleted();
                    RunInfoWriter.Finish(workingDirectory, RunInfo.StatusCompleted, null, null, guard.ElapsedSeconds);
                }
                catch (ResourceLimitException stop)
                {
                    // WP 7.5.5: clean, resumable stop. The journal stays open (not completed) so --resume continues.
                    RunInfoWriter.Finish(workingDirectory, RunInfo.StatusAborted, stop.StopReason, stop.Message, guard.ElapsedSeconds);
                    controller.RecordResourceStop(stop); // no-op when the loop already recorded it (e.g. stop during calibration)
                    throw;
                }
                catch (Exception)
                {
                    RunInfoWriter.Finish(workingDirectory, RunInfo.StatusAborted, null, null, guard.ElapsedSeconds);
                    throw;
                }
            });
        }

        /// <summary>
        /// WP 7.5.5: builds the run's <see cref="ResourceGuardMonitor"/> from <see cref="ResourceBudgetResolver"/> and, on
        /// <c>--resume</c>, the wall time already spent (<c>run-info.json</c> <c>ElapsedWallTimeSeconds</c>, fallback: sum of
        /// the journal durations). Elapsed time is persisted to <c>run-info.json</c> after every evaluation.
        /// </summary>
        internal static ResourceGuardMonitor CreateResourceGuard(ProjectContext context, string workingDirectory, bool resume)
        {
            ResourceBudget budget = ResourceBudgetResolver.Resolve(context.Simulation, context.ProjectDirectory);
            double prior = resume
                ? ResourceGuardMonitor.LoadPriorElapsedSeconds(RunInfoWriter.Read(workingDirectory)?.ElapsedWallTimeSeconds, new[] { workingDirectory })
                : 0;
            if (budget.HasAnyLimit)
            {
                Console.WriteLine($"{OutputConventions.ResourceTag} Hard limits: {budget.Describe()}.");
                if (prior > 0)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{0} Wall time of earlier sessions: {1:0.##} h (cumulative across --resume).", OutputConventions.ResourceTag, prior / 3600.0));
            }
            return new ResourceGuardMonitor(budget, workingDirectory, prior)
            {
                PersistElapsed = seconds => RunInfoWriter.UpdateElapsed(workingDirectory, seconds)
            };
        }

        private static bool TryPrepareJournal(
            ProjectContext context, string[] args, string workingDirectory, bool resume, out int seed, out RunJournal? journal, out string effectiveConfigHash)
        {
            SortedDictionary<string, string> configurationSections = ConfigFingerprint.Sections(context);
            effectiveConfigHash = ConfigFingerprint.Combine(configurationSections);
            string simHashNoMaxIter = ConfigFingerprint.SimulationHashWithoutMaxIterations(context);
            RunInfoSource source = RunInfoWriter.ReadSourceState(RepositoryRootOf(context));

            if (resume)
            {
                ResumePlan plan = RunResume.Prepare(
                    workingDirectory,
                    context.Name,
                    configurationSections,
                    context.Simulation.RandomSeed,
                    source,
                    context.Simulation.MaxIterations,
                    simHashNoMaxIter,
                    ConfigFingerprint.LegacySections(context));
                if (plan.AlreadyCompleted || plan.Journal == null) { seed = 0; journal = null; return false; }

                seed = plan.Seed;
                journal = plan.Journal;
                Console.WriteLine($"{OutputConventions.ResumeTag} {plan.StoredSimulations} evaluation(s) restored, random seed {seed} from journal.");
                RunInfoWriter.AddResume(workingDirectory, plan.StoredSimulations);
                return true;
            }

            seed = RunSeed.Resolve(context.Simulation.RandomSeed);
            Console.WriteLine(RunSeed.Describe(seed, context.Simulation.RandomSeed));

            journal = RunJournal.StartNew(
                workingDirectory,
                RunResume.CreateHeader(
                    context.Name,
                    seed,
                    configurationSections,
                    source,
                    context.Simulation.MaxIterations,
                    simHashNoMaxIter),
                out string? archived);
            if (archived != null) Console.WriteLine($"{OutputConventions.SystemTag} Previous journal archived: {JsonConfigLoader.Label(archived)}");

            int copied = RunInfoWriter.CopyProjectSources(context.ProjectDirectory, workingDirectory);
            Console.WriteLine($"{OutputConventions.SystemTag} Source snapshot saved: {copied} file(s) to {RunInfoWriter.SourceSnapshotDirectoryName}/");

            Dictionary<string, string> toolVersions = ToolVersionProbe.Probe(context.Simulation);
            string? mpiWarning = ToolVersionProbe.MpiWarning(toolVersions, context.Simulation.MpiRunPath);
            if (mpiWarning != null) SimulationLog.Warning("[MPI] " + mpiWarning);

            RunInfo info = RunInfoWriter.Create(context.Name, seed, args, source, toolVersions, effectiveConfigHash);
            RunInfoWriter.Write(workingDirectory, info);
            return true;
        }

        /// <summary>
        /// Phase 6 (6A.5): specification versioning, <c>SpecChangePolicy</c>, baseline run 0 and honest outcome for one
        /// optimization loop (one working directory).
        /// </summary>
        internal static Core.Specification.SpecTracker AttachSpecification(
            WorkflowController controller, ProjectContext context, string workingDirectory, string? workflowFile = null)
        {
            var tracker = Core.Specification.SpecTracker.Start(context, workingDirectory, workflowFile);
            controller.SpecVersion = tracker.Version;
            controller.BeforeEvaluation = tracker.BeforeEvaluation;
            controller.BaselineParameters = tracker.ResolveBaseline(context.Project);
            controller.OutcomeProvider = tracker.Update;
            return tracker;
        }

        /// <summary>
        /// WP 7.5-FEM.3A: sets <see cref="SimulationContext.DeferFemConvergenceToVerification"/> for an optimization loop
        /// when <see cref="FemVerificationPolicy.DefersMeshConvergence"/> allows it, and says so once.
        /// </summary>
        internal static void EnableLoopVerificationStrategy(
            SimulationContext simulationContext, SimulationConfig simulation, IReadOnlyList<StageConfigDto>? stages)
        {
            simulationContext.DeferFemConvergenceToVerification = FemVerificationPolicy.DefersMeshConvergence(simulation, stages);
            if (simulationContext.DeferFemConvergenceToVerification)
            {
                Console.WriteLine(
                    $"{OutputConventions.VerificationTag} FEM verification strategy: loop candidates run the single calibrated production mesh h; "
                    + $"the h vs. h/1.5 convergence + singularity check runs on the ChampionVerification champions "
                    + $"(Mode {simulation.ChampionVerification.Mode}), which alone can reach ResultGrade Final.");
            }
        }

        /// <summary>Verification of the best designs with the finest preset; <c>null</c> keeps the mesh refinement steps.</summary>
        private static FineVerification? CreateFineVerification(
            IProjectDefinition definition, ProjectContext context, SimulationContext simulationContext, IFitnessCalculator fitness,
            IModelValidator validator, IOptimizationAlgorithm optimizer, RunJournal journal)
        {
            ChampionVerificationConfig config = context.Simulation.ChampionVerification;
            if ((config.Mode ?? "Off").Trim().Equals("Off", StringComparison.OrdinalIgnoreCase)) return null;
            if (!(config.Reference ?? "Auto").Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase)) return null;

            FineReference? reference = FineReference.TryCreate(
                definition, context, simulationContext, fitness, validator, optimizer, journal);
            if (reference == null || string.Equals(reference.PresetName, context.Simulation.Preset, StringComparison.OrdinalIgnoreCase))
                return null;

            return new FineVerification(
                reference.PresetName,
                reference.MeshFactor,
                (parameters, iteration, variant, tag) => reference.Run(parameters, iteration, variant, tag, FidelityLevels.Verification));
        }

        private static void ApplyMeshCalibration(
            IProjectDefinition definition, ProjectContext context, SimulationContext simulationContext,
            WorkflowController controller, IFitnessCalculator fitness, IModelValidator validator,
            IOptimizationAlgorithm optimizer, RunJournal journal)
        {
            if (!context.Simulation.MeshCalibration.Mode.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                MeshCalibration.CheckManualCalibrationHints(context, simulationContext.WorkingDirectory);
                Console.WriteLine($"Mesh factor: {context.Simulation.MeshRefinementFactor.ToString("0.00", CultureInfo.InvariantCulture)} ({OutputConventions.ManualMeshSource})");
                return;
            }

            var (decision, reportRelPath) = CalibrationCommand.ExecuteCalibration(
                definition, context, simulationContext, controller, fitness, validator, optimizer, journal);

            if (decision.Success && decision.SelectedStage != null)
            {
                simulationContext.EffectiveMeshRefinementFactor = decision.SelectedStage.Factor;
                if (string.IsNullOrEmpty(simulationContext.MeshRefinementSource)
                    || simulationContext.MeshRefinementSource.StartsWith("MANUAL", StringComparison.OrdinalIgnoreCase))
                {
                    simulationContext.MeshRefinementSource = $"CALIBRATED at run start, {DescribeLimits(context.Simulation.MeshCalibration)}, level {decision.SelectedStage.LevelIndex} of {decision.AllStages.Count}, report: {reportRelPath}";
                }
                simulationContext.CalibrationReportPath = reportRelPath;
                Console.WriteLine($"Mesh factor: {decision.SelectedStage.Factor.ToString("0.00", CultureInfo.InvariantCulture)} ({simulationContext.MeshRefinementSource})");
            }
            else if (decision.FallbackStage != null)
            {
                var effectiveStage = decision.FallbackStage;
                Console.WriteLine($"{OutputConventions.WarningTag} Automatic mesh calibration: {decision.SummaryMessage}");
                Console.WriteLine($"{OutputConventions.WarningTag} Using finest validated fallback level {effectiveStage.LevelIndex} (factor {effectiveStage.Factor.ToString("0.00", CultureInfo.InvariantCulture)}) for the optimization run.");
                simulationContext.EffectiveMeshRefinementFactor = effectiveStage.Factor;
                simulationContext.MeshRefinementSource = $"CALIBRATED (fallback to level {effectiveStage.LevelIndex}, factor {effectiveStage.Factor.ToString("0.00", CultureInfo.InvariantCulture)}, {DescribeLimits(context.Simulation.MeshCalibration)} not quite reached at stage/cell limit), report: {reportRelPath}";
                simulationContext.CalibrationReportPath = reportRelPath;
                Console.WriteLine($"Mesh factor: {effectiveStage.Factor.ToString("0.00", CultureInfo.InvariantCulture)} ({simulationContext.MeshRefinementSource})");
            }
            else
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.CalibrationTag} Automatic mesh calibration failed: {decision.SummaryMessage}");
            }
        }

        private static string DescribeLimits(MeshCalibrationConfig config)
            => RankingCalibration.IsRanking(config) && !config.Use2DPrecalibration
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"limits {config.MaxAbsoluteDeviation * 100:0.0} % absolute / {config.MaxRankingDeviation * 100:0.0} % ranking")
                : $"tolerance {config.Tolerance * 100:0.0} %";

        /// <summary>Repository root for the project folder (contains .git or deploy-info.json).</summary>
        private static string? RepositoryRootOf(ProjectContext context)
        {
            string? projectsRoot = string.IsNullOrEmpty(context.ProjectDirectory)
                ? null
                : Path.GetDirectoryName(context.ProjectDirectory);
            return ProjectPaths.ResolveRepositoryRoot(projectsRoot);
        }

        /// <summary>Distinguishes user configuration/CLI errors from unexpected crashes.</summary>
        public static void Report(Exception exception)
        {
            if (exception == null) return;

            Console.WriteLine();

            // WP 7.5.5: a hard resource stop is an expected, resumable outcome, not a crash.
            if (TryFindException<ResourceLimitException>(exception, out var resourceStop) && resourceStop != null)
            {
                Console.WriteLine(resourceStop.Message);
                return;
            }

            if (exception is InvalidOperationException
                && exception.Message.StartsWith("[", StringComparison.Ordinal))
            {
                Console.WriteLine(exception.Message);
                return;
            }

            if (TryFindException<DllNotFoundException>(exception, out var dllNotFound) && dllNotFound != null)
            {
                bool isPicoGk = dllNotFound.Message.Contains("picogk", StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"{OutputConventions.ErrorTag} Native library could not be loaded: {dllNotFound.Message}");
                Console.WriteLine(isPicoGk
                    ? $"{OutputConventions.ErrorTag} Fix: Ensure libpicogk.so (or libpicogk.26.2.so / PicoGK runtime) is present in '{AppContext.BaseDirectory}' or on LD_LIBRARY_PATH. "
                      + "Run './scripts/sim.ps1 doctor' (or 'src/FluidForge/setup_server.sh' on Ubuntu) to verify native dependencies."
                    : $"{OutputConventions.ErrorTag} Fix: Ensure the required native shared library is present in '{AppContext.BaseDirectory}' or your library path. "
                      + "Run './scripts/sim.ps1 doctor' (or 'src/FluidForge/setup_server.sh' on Ubuntu) to check environment dependencies.");
                return;
            }

            if (exception.Message.Contains("Failed to load PicoGK library", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} Native PicoGK library could not be loaded: {exception.Message}");
                Console.WriteLine(
                    $"{OutputConventions.ErrorTag} Fix: Ensure libpicogk.so and libpicogk.26.2.so exist in '{AppContext.BaseDirectory}' and that runtime dependencies "
                    + "(e.g. libboost_iostreams from '$HOME/miniconda/lib') are on LD_LIBRARY_PATH (or embedded via RPATH from setup_server.sh). "
                    + "Run './scripts/sim.ps1 doctor' to check native library dependencies.");
                return;
            }

            if (TryFindException<Win32Exception>(exception, out var win32Ex) && win32Ex != null)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} External executable failed to start: {win32Ex.Message}");
                Console.WriteLine(
                    $"{OutputConventions.ErrorTag} Fix: Check that external solver/mesher tools (e.g. gmsh, SU2_CFD, mpirun, simpleFoam) are installed and on PATH, "
                    + "or configure explicit paths (GmshPath, Su2Path, MpiRunPath, OpenFoamPath) in 'config/simulation.local.json'. "
                    + "Run './scripts/sim.ps1 doctor' to diagnose missing binaries.");
                return;
            }

            if (TryFindException<FileNotFoundException>(exception, out var fileNotFound) && fileNotFound != null)
            {
                string target = string.IsNullOrWhiteSpace(fileNotFound.FileName) ? string.Empty : $" ({fileNotFound.FileName})";
                Console.WriteLine($"{OutputConventions.ErrorTag} Required file not found{target}: {fileNotFound.Message}");
                Console.WriteLine(
                    $"{OutputConventions.ErrorTag} Fix: Verify that the project folder, input geometry/config paths, and tool paths in 'simulation.json' or 'config/simulation.local.json' exist.");
                return;
            }

            if (TryFindException<DirectoryNotFoundException>(exception, out var dirNotFound) && dirNotFound != null)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} Required directory not found: {dirNotFound.Message}");
                Console.WriteLine(
                    $"{OutputConventions.ErrorTag} Fix: Verify that the repository root, project directory, and configured working/tool directories exist.");
                return;
            }

            Console.WriteLine($"{OutputConventions.ErrorTag} [CRITICAL] Program aborted:\n{exception}");
        }

        private static bool TryFindException<T>(Exception root, out T? match) where T : Exception
        {
            if (root is T direct)
            {
                match = direct;
                return true;
            }

            if (root is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    if (TryFindException(inner, out match))
                        return true;
                }
            }

            if (root.InnerException != null && TryFindException(root.InnerException, out match))
            {
                return true;
            }

            match = null;
            return false;
        }
    }
}
