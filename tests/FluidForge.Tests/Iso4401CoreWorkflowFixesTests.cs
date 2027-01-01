using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Specification;
using FluidForge.Core.Workflow;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Regression tests for the ISO 4401 run findings in the core workflow (Pkg 1A):
    /// #2 LoadFromMetrics in Evaluate steps, #4 OpenFoamProjectDefinition.CreateFitness, #8 InputGeometry seeding,
    /// #11 silent Completed on aborted Evaluate steps, #12 duplicate baseline run, #13 "(null) -> (null)" spec diff,
    /// #16 ConfigHash vs solvers/*.json, restriction #6 (Calibrate with MeshCalibration.Mode Manual).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class Iso4401CoreWorkflowFixesTests : IDisposable
    {
        private readonly string _tempRoot;

        public Iso4401CoreWorkflowFixesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fluidforge_iso4401_core_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        // ===================================================================
        // Bug #2: seed metrics reach the solver stages (FEM LoadFromMetrics)
        // ===================================================================

        [Fact]
        public void EvaluateVariant_SeedMetrics_Are_Visible_To_Solver_Without_Overwriting_Pipeline_Keys()
        {
            string workDir = SubDir("seed_metrics");
            var solver = new CapturingSolver();
            var stages = new[] { new SolverStage(new StubMesher("m.msh"), solver) { Id = "Fem" } };
            WorkflowController controller = CreateController(workDir, new StubGeometryGenerator(workDir), stages);

            var seedMetrics = new Dictionary<string, float>
            {
                ["Cfd_PressureDrop"] = 25f,
                ["MeshRefinementFactor"] = 99f // the pipeline's own value must win
            };

            ModelRecord record = controller.EvaluateVariant(
                new Dictionary<string, float> { ["X"] = 1f }, 1, 1, seedMetrics: seedMetrics);

            Assert.False(record.SimulationFailed);
            Assert.NotNull(solver.Snapshot);
            Assert.Equal(25f, solver.Snapshot!["Cfd_PressureDrop"]);
            Assert.NotEqual(99f, solver.Snapshot["MeshRefinementFactor"]);
        }

        [Fact]
        public void EvaluateVariant_Without_SeedMetrics_Is_Unchanged()
        {
            string workDir = SubDir("seed_metrics_none");
            var solver = new CapturingSolver();
            var stages = new[] { new SolverStage(new StubMesher("m.msh"), solver) { Id = "Fem" } };
            WorkflowController controller = CreateController(workDir, new StubGeometryGenerator(workDir), stages);

            controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1f }, 1, 1);

            Assert.NotNull(solver.Snapshot);
            Assert.False(solver.Snapshot!.ContainsKey("Cfd_PressureDrop"));
        }

        [Fact]
        public void Orchestrator_EvaluateStep_Passes_Upstream_Metrics_To_Stage_Solver()
        {
            string resultsRoot = SubDir("orch_seed_metrics");
            var evalSolver = new CapturingSolver();
            var factory = new FakeWorkflowControllerFactory((step, dir) => step.Id == "opt"
                ? new[] { new SolverStage(new StubMesher("c.msh"), new StubSolver(new() { ["PressureDrop"] = 25f })) { Id = "Cfd" } }
                : new[] { new SolverStage(new StubMesher("f.msh"), evalSolver) { Id = "Fem" } });

            var workflow = new WorkflowConfig
            {
                WorkflowName = "MetricsToEvaluate",
                Steps =
                {
                    new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize },
                    new WorkflowStepConfig { Id = "pick", Type = WorkflowStepType.Select, InputStep = "opt", Count = 1 },
                    new WorkflowStepConfig { Id = "eval", Type = WorkflowStepType.Evaluate, InputStep = "pick" }
                }
            };

            WorkflowExecutionResult exec = new WorkflowOrchestrator(factory)
                .Run(workflow, new FakeWorkflowProject("MetricsToEvaluate"), CreateContext("MetricsToEvaluate", 1, 2), resultsRoot);

            Assert.Equal(WorkflowStepStatus.Completed, exec.State.OverallStatus);
            Assert.NotNull(evalSolver.Snapshot);
            Assert.Equal(25f, evalSolver.Snapshot!["Cfd_PressureDrop"]);
        }

        // ===================================================================
        // Bug #8: explicit InputGeometry key is never replaced by the upstream primary geometry
        // ===================================================================

        [Fact]
        public void ExplicitInputGeometryKey_Missing_In_Seed_Is_Not_Fed_The_Upstream_Primary_Geometry()
        {
            string workDir = SubDir("input_geometry");
            string seededPrimary = Path.Combine(workDir, "upstream_primary.stl");
            File.WriteAllText(seededPrimary, "solid up\nendsolid up\n");
            string generatedFem = Path.Combine(workDir, "generated_fem.stl");
            File.WriteAllText(generatedFem, "solid fem\nendsolid fem\n");

            var generator = new StubGeometryGenerator(workDir, new Dictionary<string, string> { ["geometry.fem"] = generatedFem });
            var mesher = new StubMesher("fem.msh");
            var stages = new[]
            {
                new SolverStage(mesher, new StubSolver(new() { ["MaxVonMisesMPa"] = 90f })) { Id = "Fem", InputGeometryArtifactKey = "geometry.fem" }
            };
            WorkflowController controller = CreateController(workDir, generator, stages);

            string output = CaptureConsole(() => controller.EvaluateVariant(
                new Dictionary<string, float> { ["X"] = 1f }, 1, 1,
                seedArtifacts: new Dictionary<string, string> { [OutputConventions.PrimaryGeometryArtifactKey] = seededPrimary }));

            Assert.Equal(1, generator.CallCount); // not treated as seeded: geometry is regenerated
            Assert.NotNull(mesher.LastRequest);
            Assert.Equal(generatedFem, mesher.LastRequest!.GeometryPath);
            Assert.NotEqual(seededPrimary, mesher.LastRequest.GeometryPath);
            Assert.Contains("geometry.fem", output);
            Assert.Contains("NOT substituted", output);
        }

        [Fact]
        public void Stage_Without_InputGeometryKey_Still_Uses_Seeded_Primary_Geometry()
        {
            string workDir = SubDir("input_geometry_default");
            string seededPrimary = Path.Combine(workDir, "upstream_primary.stl");
            File.WriteAllText(seededPrimary, "solid up\nendsolid up\n");

            var generator = new StubGeometryGenerator(workDir);
            var mesher = new StubMesher("fem.msh");
            var stages = new[] { new SolverStage(mesher, new StubSolver(new() { ["MaxVonMisesMPa"] = 90f })) { Id = "Fem" } };
            WorkflowController controller = CreateController(workDir, generator, stages);

            controller.EvaluateVariant(
                new Dictionary<string, float> { ["X"] = 1f }, 1, 1,
                seedArtifacts: new Dictionary<string, string> { [OutputConventions.PrimaryGeometryArtifactKey] = seededPrimary });

            Assert.Equal(0, generator.CallCount);
            Assert.Equal(seededPrimary, mesher.LastRequest!.GeometryPath);
        }

        // ===================================================================
        // Bug #11: Evaluate step with only aborted evaluations must fail
        // ===================================================================

        [Fact]
        public void EvaluateStep_AllEvaluationsAborted_Fails_Step_And_Workflow()
        {
            string resultsRoot = SubDir("eval_all_failed");
            var factory = new FakeWorkflowControllerFactory((step, dir) => step.Id == "opt"
                ? new[] { new SolverStage(new StubMesher("c.msh"), new StubSolver(new() { ["PressureDrop"] = 25f })) { Id = "Cfd" } }
                : new[] { new SolverStage(new StubMesher("f.msh"), new ThrowingSolver(failuresBeforeSuccess: int.MaxValue)) { Id = "Fem" } });

            WorkflowConfig workflow = OptSelectEvalWorkflow(selectCount: 2);
            var orchestrator = new WorkflowOrchestrator(factory);

            var ex = Assert.Throws<InvalidOperationException>(() => CaptureConsole(() =>
                orchestrator.Run(workflow, new FakeWorkflowProject("EvalAllFailed"), CreateContext("EvalAllFailed", 1, 3), resultsRoot)));
            Assert.Contains("eval", ex.Message);
            Assert.Contains("aborted", ex.Message);

            WorkflowState state = WorkflowState.Load(Path.Combine(resultsRoot, WorkflowState.DefaultFileName));
            Assert.Equal(WorkflowStepStatus.Failed, state.OverallStatus);
            WorkflowStepState evalState = state.FindStep("eval")!;
            Assert.Equal(WorkflowStepStatus.Failed, evalState.Status);
            Assert.False(string.IsNullOrWhiteSpace(evalState.ErrorMessage));
        }

        [Fact]
        public void EvaluateStep_PartialFailure_Warns_But_Completes()
        {
            string resultsRoot = SubDir("eval_partial_failed");
            // First evaluation aborts, the second succeeds.
            var factory = new FakeWorkflowControllerFactory((step, dir) => step.Id == "opt"
                ? new[] { new SolverStage(new StubMesher("c.msh"), new StubSolver(new() { ["PressureDrop"] = 25f })) { Id = "Cfd" } }
                : new[] { new SolverStage(new StubMesher("f.msh"), new ThrowingSolver(failuresBeforeSuccess: 1)) { Id = "Fem" } });

            WorkflowConfig workflow = OptSelectEvalWorkflow(selectCount: 2);
            var orchestrator = new WorkflowOrchestrator(factory);

            WorkflowExecutionResult exec = null!;
            string output = CaptureConsole(() => exec = orchestrator.Run(
                workflow, new FakeWorkflowProject("EvalPartial"), CreateContext("EvalPartial", 1, 3), resultsRoot));

            Assert.Equal(WorkflowStepStatus.Completed, exec.State.OverallStatus);
            List<CandidateRecord> evaluated = exec.StepOutputs["eval"].Candidates;
            Assert.Equal(2, evaluated.Count);
            Assert.Equal(1, evaluated.Count(c => c.SimulationFailed));
            Assert.Contains("1/2", output);
        }

        // ===================================================================
        // Bug #12: fixed baseline is not evaluated twice
        // ===================================================================

        [Fact]
        public void SingleVariantSingleIteration_AllParametersFixed_Runs_Baseline_Only()
        {
            var solver = new CapturingSolver();
            WorkflowController controller = CreateBaselineController(SubDir("baseline_fixed"), solver, bounds: (1f, 1f));

            CaptureConsole(controller.RunOptimization);

            Assert.Equal(1, solver.CallCount);
        }

        [Fact]
        public void SingleVariantSingleIteration_FreeParameter_Keeps_Baseline_And_Gen1Var1()
        {
            var solver = new CapturingSolver();
            WorkflowController controller = CreateBaselineController(SubDir("baseline_free"), solver, bounds: (0.1f, 5f));

            CaptureConsole(controller.RunOptimization);

            Assert.Equal(2, solver.CallCount);
        }

        // ===================================================================
        // Bug #13: "(null) -> (null)" is no specification change
        // ===================================================================

        [Fact]
        public void SpecificationDiff_NullToNull_Gate_Value_Is_No_Change()
        {
            const string key = "solvers/fem.json|ClampExclusionMultiplier";
            var before = new SpecificationSnapshot();
            var after = new SpecificationSnapshot();
            before.GateThresholds[key] = "(null)";
            after.GateThresholds[key] = "(null)";
            before.PresetOverrides[key] = "(null)";
            after.PresetOverrides[key] = "(null)";

            Assert.Empty(SpecificationDiff.Compare(before, after));
        }

        [Fact]
        public void SpecificationDiff_NullToAbsent_Is_No_Change_But_NullToValue_Is()
        {
            const string key = "solvers/fem.json|ClampExclusionMultiplier";
            var before = new SpecificationSnapshot();
            var after = new SpecificationSnapshot();
            before.GateThresholds[key] = "(null)";
            Assert.Empty(SpecificationDiff.Compare(before, after));

            after.GateThresholds[key] = "2";
            SpecChange change = Assert.Single(SpecificationDiff.Compare(before, after));
            Assert.Equal("GateThreshold", change.Category);
            Assert.Equal(SpecDisplayClasses.RequirementRelaxed, change.DisplayClass);
        }

        [Fact]
        public void JsonLeafValuesEqual_NullLeaf_Equals_NullLeaf()
        {
            Assert.True(WorkflowValidator.JsonLeafValuesEqual("(null)", "(null)"));
            Assert.False(WorkflowValidator.JsonLeafValuesEqual("(null)", "1"));
        }

        // ===================================================================
        // Bug #16: ConfigHash covers solvers/*.json (but not *.local.json)
        // ===================================================================

        [Fact]
        public void ConfigHash_Without_Context_Equals_Hash_Of_Step_Only()
        {
            var step = new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize };
            ProjectContext noDir = CreateContext("NoDir", 1, 1);

            Assert.Equal(WorkflowOrchestrator.ComputeStepConfigHash(step), WorkflowOrchestrator.ComputeStepConfigHash(step, noDir));
        }

        [Fact]
        public void ConfigHash_Changes_With_Solver_File_Content()
        {
            (ProjectContext ctx, string solversDir) = CreateProjectWithSolvers("hash_content");
            var step = new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize };
            File.WriteAllText(Path.Combine(solversDir, "fem.json"), "{ \"ElementOrder\": 1 }");
            string before = WorkflowOrchestrator.ComputeStepConfigHash(step, ctx);

            File.WriteAllText(Path.Combine(solversDir, "fem.json"), "{ \"ElementOrder\": 2 }");
            string after = WorkflowOrchestrator.ComputeStepConfigHash(step, ctx);

            Assert.NotEqual(before, after);
            Assert.NotEqual(WorkflowOrchestrator.ComputeStepConfigHash(step), after);
        }

        [Fact]
        public void ConfigHash_Ignores_LineEndings_Whitespace_And_KeyOrder()
        {
            (ProjectContext ctx, string solversDir) = CreateProjectWithSolvers("hash_canonical");
            var step = new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize };
            string path = Path.Combine(solversDir, "fem.json");

            File.WriteAllText(path, "{\n  \"A\": 1,\n  \"B\": { \"C\": 2, \"D\": [1, 2] }\n}\n");
            string lf = WorkflowOrchestrator.ComputeStepConfigHash(step, ctx);

            File.WriteAllText(path, "{\r\n  \"A\": 1,\r\n  \"B\": { \"C\": 2, \"D\": [1, 2] }\r\n}\r\n");
            Assert.Equal(lf, WorkflowOrchestrator.ComputeStepConfigHash(step, ctx));

            File.WriteAllText(path, "{ \"B\": {\"D\":[1,2], \"C\":2}, \"A\":1 }");
            Assert.Equal(lf, WorkflowOrchestrator.ComputeStepConfigHash(step, ctx));
        }

        [Fact]
        public void ConfigHash_Ignores_Local_Machine_Overrides()
        {
            (ProjectContext ctx, string solversDir) = CreateProjectWithSolvers("hash_local");
            var step = new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize };
            File.WriteAllText(Path.Combine(solversDir, "fem.json"), "{ \"ElementOrder\": 1 }");
            string before = WorkflowOrchestrator.ComputeStepConfigHash(step, ctx);

            File.WriteAllText(Path.Combine(solversDir, "fem.local.json"), "{ \"CalculixPath\": \"/opt/ccx\" }");

            Assert.Equal(before, WorkflowOrchestrator.ComputeStepConfigHash(step, ctx));
        }

        [Fact]
        public void Resume_Reruns_Completed_Step_After_Solver_File_Change_But_Not_After_Local_Change()
        {
            (ProjectContext ctx, string solversDir) = CreateProjectWithSolvers("resume_solvers");
            string femJson = Path.Combine(solversDir, "fem.json");
            File.WriteAllText(femJson, "{ \"ElementOrder\": 1 }");

            string resultsRoot = SubDir("resume_solvers_results");
            int stepRuns = 0;
            var factory = new FakeWorkflowControllerFactory((step, dir) =>
            {
                stepRuns++;
                return new[] { new SolverStage(new StubMesher("c.msh"), new StubSolver(new() { ["PressureDrop"] = 25f })) { Id = "Cfd" } };
            });
            var workflow = new WorkflowConfig
            {
                WorkflowName = "ResumeSolvers",
                Steps = { new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize } }
            };
            var orchestrator = new WorkflowOrchestrator(factory);
            var project = new FakeWorkflowProject("ResumeSolvers");

            CaptureConsole(() => orchestrator.Run(workflow, project, ctx, resultsRoot, resume: false));
            Assert.Equal(1, stepRuns);

            CaptureConsole(() => orchestrator.Run(workflow, project, ctx, resultsRoot, resume: true));
            Assert.Equal(1, stepRuns); // unchanged configuration: skipped

            File.WriteAllText(Path.Combine(solversDir, "fem.local.json"), "{ \"CalculixPath\": \"/opt/ccx\" }");
            CaptureConsole(() => orchestrator.Run(workflow, project, ctx, resultsRoot, resume: true));
            Assert.Equal(1, stepRuns); // machine override: still skipped

            File.WriteAllText(femJson, "{ \"ElementOrder\": 2 }");
            CaptureConsole(() => orchestrator.Run(workflow, project, ctx, resultsRoot, resume: true));
            Assert.Equal(2, stepRuns); // solver file changed: stale step is re-executed
        }

        // ===================================================================
        // Bug #4: OpenFoamProjectDefinition.CreateFitness default
        // ===================================================================

        [Fact]
        public void OpenFoamProjectDefinition_CreateFitness_Uses_Declarative_Objectives_By_Default()
        {
            var project = new ProjectConfig
            {
                ProjectName = "Declared",
                Objectives = { new ObjectiveDeclaration { Name = "Drag", Metric = "Drag", Direction = "Minimize" } }
            };
            var context = new ProjectContext("Declared", null, null, SimulationConfig.CreateDefault(), project);

            IFitnessCalculator fitness = new DefaultFitnessOpenFoamProject().CreateFitness(context);

            Assert.IsType<DeclarativeObjectiveEvaluator>(fitness);
        }

        [Fact]
        public void OpenFoamProjectDefinition_CreateFitness_Without_Declarations_Gives_Clear_Error()
        {
            var context = new ProjectContext("Empty", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "Empty" });

            var ex = Assert.Throws<InvalidOperationException>(() => new DefaultFitnessOpenFoamProject().CreateFitness(context));

            Assert.Contains("Objectives", ex.Message);
            Assert.Contains("CreateFitness", ex.Message);
        }

        [Fact]
        public void OpenFoamProjectDefinition_CreateFitness_Override_Keeps_Working()
        {
            var context = new ProjectContext("Custom", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "Custom" });

            IFitnessCalculator fitness = new OverridingOpenFoamProject().CreateFitness(context);

            Assert.IsType<PassthroughFitnessCalculator>(fitness);
        }

        // ===================================================================
        // Restriction #6: Calibrate: true with MeshCalibration.Mode "Manual"
        // ===================================================================

        [Fact]
        public void ValidateConfig_Warns_When_Stage_Calibrate_Meets_Manual_Mode()
        {
            SimulationConfig config = SimulationConfig.CreateDefault();
            config.MeshCalibration.Mode = "Manual";
            config.Stages = new List<StageConfigDto> { new() { Id = "Cfd", Solver = "OpenFoam", Calibrate = true } };

            string output = CaptureConsole(() => MeshCalibration.ValidateConfig(config, null, "Test"));

            Assert.Contains("'Cfd'", output);
            Assert.Contains("Calibrate", output);
            Assert.Contains("Manual", output);
        }

        [Fact]
        public void ValidateConfig_Does_Not_Warn_Without_Calibrate_Flag_Or_In_Auto_Mode()
        {
            SimulationConfig manual = SimulationConfig.CreateDefault();
            manual.MeshCalibration.Mode = "Manual";
            manual.Stages = new List<StageConfigDto> { new() { Id = "Cfd", Solver = "OpenFoam", Calibrate = false } };
            Assert.DoesNotContain("'Calibrate': true", CaptureConsole(() => MeshCalibration.ValidateConfig(manual, null, "Test")));

            SimulationConfig auto = SimulationConfig.CreateDefault();
            auto.MeshCalibration.Mode = "Auto";
            auto.Stages = new List<StageConfigDto> { new() { Id = "Cfd", Solver = "OpenFoam", Calibrate = true } };
            Assert.DoesNotContain("'Calibrate': true", CaptureConsole(() => MeshCalibration.ValidateConfig(auto, null, "Test")));
        }

        // ===================================================================
        // Helpers
        // ===================================================================

        private string SubDir(string name)
        {
            string path = Path.Combine(_tempRoot, name);
            Directory.CreateDirectory(path);
            return path;
        }

        private (ProjectContext Context, string SolversDir) CreateProjectWithSolvers(string name)
        {
            string projectDir = SubDir(name);
            string solversDir = Path.Combine(projectDir, "solvers");
            Directory.CreateDirectory(solversDir);
            ProjectContext ctx = CreateContext(name, 1, 2, projectDir);
            return (ctx, solversDir);
        }

        private static WorkflowConfig OptSelectEvalWorkflow(int selectCount) => new()
        {
            WorkflowName = "OptSelectEval",
            Steps =
            {
                new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize },
                new WorkflowStepConfig { Id = "pick", Type = WorkflowStepType.Select, InputStep = "opt", Count = selectCount },
                new WorkflowStepConfig { Id = "eval", Type = WorkflowStepType.Evaluate, InputStep = "pick" }
            }
        };

        private static ProjectContext CreateContext(string name, int maxIterations, int variantsPerIteration, string? projectDirectory = null)
        {
            SimulationConfig simConfig = SimulationConfig.CreateDefault();
            simConfig.MaxIterations = maxIterations;
            simConfig.VariantsPerIteration = variantsPerIteration;
            simConfig.OptimizationAlgorithm = "Evolutionary";
            simConfig.UseRubberBandScaler = false;
            simConfig.UseStlSmoothing = false;
            simConfig.MeshCalibration.Mode = "Manual";
            simConfig.ChampionVerification.Mode = "Off";
            simConfig.AutoStop.Mode = "Off";

            var project = new ProjectConfig
            {
                ProjectName = name,
                BaseParameters = new Dictionary<string, float> { ["X"] = 1.0f },
                MaxDeviations = new Dictionary<string, float> { ["X"] = 0.5f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["X"] = (0.1f, 5.0f) }
            };
            return new ProjectContext(name, projectDirectory, null, simConfig, project);
        }

        private static WorkflowController CreateController(
            string workDir, IGeometryGenerator geometry, SolverStage[] stages, (float Min, float Max)? bounds = null)
        {
            SimulationConfig simConfig = SimulationConfig.CreateDefault();
            simConfig.MaxIterations = 1;
            simConfig.VariantsPerIteration = 1;
            simConfig.UseRubberBandScaler = false;
            simConfig.UseStlSmoothing = false;
            simConfig.MeshCalibration.Mode = "Manual";
            simConfig.ChampionVerification.Mode = "Off";
            simConfig.AutoStop.Mode = "Off";

            var project = new ProjectConfig
            {
                ProjectName = "Test",
                BaseParameters = new Dictionary<string, float> { ["X"] = 1.0f },
                MaxDeviations = new Dictionary<string, float> { ["X"] = 0.5f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["X"] = bounds ?? (0.1f, 5.0f) }
            };

            var simContext = new SimulationContext(simConfig, project, workDir);
            simContext.EnsureDirectories();
            var fitness = new PassthroughFitnessCalculator();
            return new WorkflowController(geometry, stages, new NoOpValidator(), new SimpleTestOptimizer(fitness), simContext);
        }

        private WorkflowController CreateBaselineController(string workDir, ISimulationSolver solver, (float Min, float Max) bounds)
        {
            var stages = new[] { new SolverStage(new StubMesher("m.msh"), solver) { Id = "Cfd" } };
            WorkflowController controller = CreateController(workDir, new StubGeometryGenerator(workDir), stages, bounds);
            controller.BaselineParameters = new Dictionary<string, float> { ["X"] = 1f };
            return controller;
        }

        private static string CaptureConsole(Action action)
        {
            TextWriter original = Console.Out;
            using var writer = new StringWriter();
            Console.SetOut(writer);
            try { action(); }
            finally { Console.SetOut(original); }
            return writer.ToString();
        }

        private sealed class StubGeometryGenerator : IGeometryGenerator
        {
            private readonly string _workDir;
            private readonly Dictionary<string, string>? _namedGeometries;

            public StubGeometryGenerator(string workDir, Dictionary<string, string>? namedGeometries = null)
            {
                _workDir = workDir;
                _namedGeometries = namedGeometries;
            }

            public int CallCount { get; private set; }

            public GeometryResult GenerateAndExport(
                int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
            {
                CallCount++;
                Directory.CreateDirectory(outputDirectory);
                string stlPath = Path.Combine(outputDirectory, $"Model_Gen{iteration}_Var{variant}.stl");
                File.WriteAllText(stlPath, "solid stub\nendsolid stub\n");

                var result = new GeometryResult { StlPath = stlPath };
                result.AddMetric("Volume", 1000f, MetricScaling.Volume);
                if (_namedGeometries != null)
                {
                    foreach (var kvp in _namedGeometries)
                        result.NamedGeometries[kvp.Key] = kvp.Value;
                }
                return result;
            }
        }

        private sealed class StubMesher : IMeshGenerator
        {
            private readonly string _meshFileName;
            public StubMesher(string meshFileName) => _meshFileName = meshFileName;
            public MeshRequest? LastRequest { get; private set; }

            public string GenerateMesh(MeshRequest request)
            {
                LastRequest = request;
                Directory.CreateDirectory(request.WorkingDirectory);
                string path = Path.Combine(request.WorkingDirectory, _meshFileName);
                File.WriteAllText(path, "mesh");
                return path;
            }
        }

        private sealed class StubSolver : ISimulationSolver
        {
            private readonly Dictionary<string, float> _metrics;
            public StubSolver(Dictionary<string, float> metrics) => _metrics = metrics;
            public string Name => "StubSolver";

            public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory)
            {
                foreach (var kvp in _metrics)
                    record.PassiveParameters[kvp.Key] = kvp.Value;
            }
        }

        /// <summary>Records the record's passive parameters as the solver sees them (like FEM LoadFromMetrics would).</summary>
        private sealed class CapturingSolver : ISimulationSolver
        {
            public string Name => "CapturingSolver";
            public int CallCount { get; private set; }
            public Dictionary<string, float>? Snapshot { get; private set; }

            public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory)
            {
                CallCount++;
                Snapshot = new Dictionary<string, float>(record.PassiveParameters, StringComparer.Ordinal);
                record.PassiveParameters["Result"] = 1f;
            }
        }

        private sealed class ThrowingSolver : ISimulationSolver
        {
            private int _remainingFailures;
            public ThrowingSolver(int failuresBeforeSuccess) => _remainingFailures = failuresBeforeSuccess;
            public string Name => "ThrowingSolver";

            public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory)
            {
                if (_remainingFailures > 0)
                {
                    _remainingFailures--;
                    throw new InvalidOperationException("simulated solver abort");
                }
                record.PassiveParameters["MaxVonMisesMPa"] = 90f;
            }
        }

        private sealed class PassthroughFitnessCalculator : IFitnessCalculator
        {
            public void CalculateFitness(ModelRecord record, SimulationConfig config)
            {
                if (!record.Feasible || record.SimulationFailed)
                {
                    record.Fitness = -99999f;
                    return;
                }
                float x = record.ActiveParameters.TryGetValue("X", out float val) ? val : 1.0f;
                record.Fitness = 100f - MathF.Abs(x - 1.5f) * 10f + record.Variant * 0.1f;
            }
        }

        private sealed class NoOpValidator : IModelValidator
        {
            public ModelRecord ValidateChampion(
                List<ModelRecord> candidates,
                SimulationConfig config,
                Func<Dictionary<string, float>, ModelRecord> resimulate)
                => candidates.OrderByDescending(c => c.Fitness).First();
        }

        private sealed class SimpleTestOptimizer : IOptimizationAlgorithm
        {
            private readonly IFitnessCalculator _fitness;
            public SimpleTestOptimizer(IFitnessCalculator fitness) => _fitness = fitness;
            public string Name => "SimpleTestOptimizer";

            public Dictionary<string, float> GenerateParameters(SimulationContext context, int iteration, int variant, int maxVariants)
            {
                var p = new Dictionary<string, float>(context.Project.BaseParameters);
                p["X"] = 0.5f + (variant - 1) * 0.4f;
                return p;
            }

            public ModelRecord EvaluateAndSelectBest(List<ModelRecord> records, SimulationContext context)
            {
                foreach (ModelRecord r in records)
                    _fitness.CalculateFitness(r, context.Config);
                return records.OrderByDescending(r => r.Fitness).First();
            }

            public void PrepareNextIteration(SimulationContext context, List<ModelRecord> currentRecords, ModelRecord bestRecord) { }
        }

        private sealed class FakeWorkflowProject : IProjectDefinition
        {
            public FakeWorkflowProject(string name) => Name = name;
            public string Name { get; }
            public ProjectConfig CreateDefaults() => new ProjectConfig { ProjectName = Name };
            public IGeometryKernel CreateKernel() => new DirectGeometryKernel();
            public IGeometryGenerator CreateGeometry(ProjectContext context) => throw new NotSupportedException();
            public IFitnessCalculator CreateFitness(ProjectContext context) => new PassthroughFitnessCalculator();
            public SolverStage[] CreateStages(ProjectContext context) => Array.Empty<SolverStage>();
        }

        private sealed class FakeWorkflowControllerFactory : IWorkflowControllerFactory
        {
            private readonly Func<WorkflowStepConfig, string, SolverStage[]> _stepStagesProvider;
            public FakeWorkflowControllerFactory(Func<WorkflowStepConfig, string, SolverStage[]> stepStagesProvider)
                => _stepStagesProvider = stepStagesProvider;

            public WorkflowControllerSession CreateForStep(
                IProjectDefinition project,
                ProjectContext baseContext,
                WorkflowStepConfig step,
                string stepWorkingDirectory,
                IArtifactPinRegistry pinRegistry,
                bool resume)
            {
                Directory.CreateDirectory(stepWorkingDirectory);
                var geo = new StubGeometryGenerator(stepWorkingDirectory);
                SolverStage[] stages = _stepStagesProvider(step, stepWorkingDirectory);
                var simContext = new SimulationContext(baseContext.Simulation, baseContext.Project, stepWorkingDirectory);
                simContext.EnsureDirectories();
                var controller = new WorkflowController(
                    geo, stages, new NoOpValidator(), new SimpleTestOptimizer(new PassthroughFitnessCalculator()), simContext)
                {
                    PinRegistry = pinRegistry
                };
                return new WorkflowControllerSession(controller, simContext, baseContext);
            }
        }

        /// <summary>Does not override <c>CreateFitness</c>: exercises the declarative default.</summary>
        private sealed class DefaultFitnessOpenFoamProject : OpenFoamProjectDefinition
        {
            public override string Name => "DefaultFitness";
            public override IGeometryGenerator CreateGeometry(ProjectContext context) => throw new NotSupportedException();
        }

        private sealed class OverridingOpenFoamProject : OpenFoamProjectDefinition
        {
            public override string Name => "Overriding";
            public override IGeometryGenerator CreateGeometry(ProjectContext context) => throw new NotSupportedException();
            public override IFitnessCalculator CreateFitness(ProjectContext context) => new PassthroughFitnessCalculator();
        }
    }
}
