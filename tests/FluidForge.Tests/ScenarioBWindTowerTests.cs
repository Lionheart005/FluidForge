using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Projects.WindTower;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.OpenFoam;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 5c.2 Scenario B (<c>WindTower</c>) test suite:
    /// offline structural/config/workflow validation plus live WSL multi-physics benchmarks
    /// (B.1 single-loop coupled + fail-fast gate; B.2 two-loop FEM-first -> CFD-second).
    /// </summary>
    public sealed class ScenarioBWindTowerTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public ScenarioBWindTowerTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "scenario_b_windtower_" + Guid.NewGuid().ToString("N"));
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
        // 1. Offline Unit Tests
        // ===================================================================

        [Fact]
        public void WindTowerGeometry_Produces_Watertight_Outer_And_Hollow_Stls_With_BoundaryZones()
        {
            string outDir = Path.Combine(_tempRoot, "geo_check");
            var project = LoadWindTowerContext().Project;
            var gen = new WindTowerGeometryGenerator(project);

            GeometryResult geo = gen.GenerateAndExport(1, 1, project.BaseParameters, outDir, SimulationConfig.CreateDefault());

            Assert.True(File.Exists(geo.StlPath));
            Assert.True(geo.NamedGeometries.TryGetValue("geometry.primary", out string? primaryPath));
            Assert.True(geo.NamedGeometries.TryGetValue("geometry.solid", out string? solidPath));
            Assert.True(File.Exists(primaryPath));
            Assert.True(File.Exists(solidPath));

            AssertWatertightClosedMesh(StlWriter.ReadTriangles(primaryPath!), "geometry.primary");
            AssertWatertightClosedMesh(StlWriter.ReadTriangles(solidPath!), "geometry.solid");

            // Outer hull volume must exceed hollow solid volume
            double outerVol = ComputeSignedVolume(StlWriter.ReadTriangles(primaryPath!));
            double solidVol = ComputeSignedVolume(StlWriter.ReadTriangles(solidPath!));
            Assert.True(outerVol > solidVol && solidVol > 0.0,
                $"Expected outerVol ({outerVol:F1}) > solidVol ({solidVol:F1}) > 0.");

            // Required boundary zones
            Assert.Contains(geo.BoundaryZones, z => z.Name == "tower_base" && z.Role == BoundaryZoneRole.Mount && z.Shape == BoundaryZoneShape.Plane);
            Assert.Contains(geo.BoundaryZones, z => z.Name == "tower_top" && z.Role == BoundaryZoneRole.Load && z.Shape == BoundaryZoneShape.Plane);
            Assert.Contains(geo.BoundaryZones, z => z.Name == "tower_root_excl" && z.Role == BoundaryZoneRole.ExcludeFromStressEval && z.Shape == BoundaryZoneShape.Box);
        }

        [Fact]
        public void WindTower_WorkflowJson_Passes_WorkflowValidator_With_Zero_Errors()
        {
            ProjectContext context = LoadWindTowerContext();
            var definition = new WindTowerProject();

            Assert.True(WorkflowCommand.TryLoadWorkflow(context, null, out WorkflowConfig? workflow, out _));
            Assert.NotNull(workflow);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow!,
                context,
                projectDefinition: definition,
                solverStageFactory: SolverStageFactory.Default,
                transformerRegistry: WorkflowRegistryFactory.CreateDefaultTransformers(),
                topologyOptimizerRegistry: WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());

            Assert.True(validation.IsValid,
                "WindTower workflow.json validation failed:\n" + string.Join("\n", validation.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.Empty(validation.Errors);
            Assert.Equal(new[] { "fem_opt", "select_top", "cfd_eval" }, workflow!.Steps.Select(s => s.Id));
        }

        [Fact]
        public void WindTower_SolverStageFactory_Builds_Coupled_FemStatic_To_CfdWind_Pipeline()
        {
            ProjectContext context = LoadWindTowerContext();
            var definition = new WindTowerProject();

            SolverStage[] stages = definition.CreateStages(context);
            Assert.Equal(2, stages.Length);

            Assert.Equal("FemStatic", stages[0].Id);
            Assert.IsType<GmshFemMesher>(stages[0].Mesher);
            Assert.IsType<CalculixSolver>(stages[0].Solver);
            Assert.Equal("geometry.solid", stages[0].InputGeometryArtifactKey);
            Assert.NotNull(stages[0].Gate);
            Assert.True(stages[0].Gate!.AbortOnStageFailure);

            Assert.Equal("CfdWind", stages[1].Id);
            Assert.IsType<OpenFoamSnappyMesher>(stages[1].Mesher);
            Assert.IsType<OpenFoamSimpleSolver>(stages[1].Solver);
            Assert.Equal("geometry.primary", stages[1].InputGeometryArtifactKey);
        }

        // ===================================================================
        // 2. Live WSL Integration Benchmarks (B.1 Single-Loop + Gate, B.2 Two-Loop)
        // ===================================================================

        [Fact]
        [Trait("Category", "FemIntegration")]
        [Trait("Category", "Integration")]
        public void Live_B1_SingleLoop_Coupled_FemStatic_Gate_Pass_And_FailFast_Skip()
        {
            string workDir = Path.Combine(_tempRoot, "live_b1");
            Directory.CreateDirectory(workDir);

            ProjectContext context = LoadWindTowerContext();
            context.Simulation.MpiCores = 2;
            context.Simulation.GmshCores = 4;

            // Keep live OpenFOAM fast and deterministic for CI benchmark
            StageConfigDto cfdStage = context.Simulation.Stages!.First(s => s.Id == "CfdWind");
            cfdStage.SolverOverrides = new JsonObject
            {
                ["CellsPerCharacteristicLength"] = 25.0f,
                ["AddLayers"] = false,
                ["EndTime"] = 400,
                ["WriteInterval"] = 100,
                ["ConvergenceCheckInterval"] = 200,
                ["ResidualTarget"] = 1e-3f,
                ["AutoRestartOnDrift"] = true
            };

            var definition = new WindTowerProject();
            SolverStage[] stages = definition.CreateStages(context);
            var simContext = new SimulationContext(context.Simulation, context.Project, workDir);
            simContext.EnsureDirectories();

            IFitnessCalculator fitness = definition.CreateFitness(context);
            var controller = new WorkflowController(
                definition.CreateGeometry(context),
                stages,
                new ChampionValidator(fitness),
                new IdwBaselineAlgorithm(fitness),
                simContext);

            // (a) Stable thick-walled mast -> passes FemStatic gate AND executes CfdWind
            var stableParams = new Dictionary<string, float>
            {
                ["RootChordMm"] = 70.0f,
                ["ThicknessRatio"] = 0.42f,
                ["TipTaperRatio"] = 0.70f,
                ["WallThicknessMm"] = 5.5f,
                ["MastHeightMm"] = 140.0f
            };

            ModelRecord stableRecord = controller.EvaluateVariant(stableParams, iteration: 1, variant: 1);

            Assert.False(stableRecord.SimulationFailed, $"Stable mast failed unexpectedly: {stableRecord.FailedStage}");
            Assert.True(stableRecord.Feasible);
            Assert.True(stableRecord.PassiveParameters.TryGetValue("FemStatic_MaxVonMisesMPa", out float stableVm));
            Assert.True(stableRecord.PassiveParameters.TryGetValue("FemStatic_MassKg", out float stableMass));
            Assert.True(stableRecord.PassiveParameters.TryGetValue("FemStatic_MaxDisplacementMm", out float stableDisp));
            Assert.True(stableRecord.PassiveParameters.TryGetValue("CfdWind_Drag", out float stableDrag));

            Assert.True(stableVm > 0f && stableVm <= 160.0f, $"Expected 0 < FemStatic_MaxVonMisesMPa <= 160, got {stableVm}");
            Assert.True(stableMass > 0f);
            Assert.True(stableDisp > 0f);
            Assert.True(float.IsFinite(stableDrag) && MathF.Abs(stableDrag) > 0f, $"Expected non-zero finite CfdWind_Drag, got {stableDrag}");

            _output.WriteLine($"[B.1a Stable] FemStatic_MaxVonMisesMPa={stableVm:F2} MPa, FemStatic_MaxDisplacementMm={stableDisp:F4} mm, FemStatic_MassKg={stableMass:F4} kg, CfdWind_Drag={stableDrag:F5} N");

            // (b) Slender thin-walled mast against a strict structural gate (50 MPa) -> fails FemStatic gate -> CfdWind MUST be skipped!
            var weakParams = new Dictionary<string, float>
            {
                ["RootChordMm"] = 40.0f,
                ["ThicknessRatio"] = 0.25f,
                ["TipTaperRatio"] = 0.45f,
                ["WallThicknessMm"] = 2.0f,
                ["MastHeightMm"] = 200.0f
            };

            stages[0] = stages[0] with
            {
                Gate = new StageGateConfig
                {
                    AbortOnStageFailure = true,
                    RequireConstraints =
                    {
                        new StageGateConstraintDto { Metric = "MaxVonMisesMPa", Op = "<=", Limit = 50.0f }
                    }
                }
            };
            var strictGateController = new WorkflowController(
                definition.CreateGeometry(context),
                stages,
                new ChampionValidator(fitness),
                new IdwBaselineAlgorithm(fitness),
                simContext);

            ModelRecord weakRecord = strictGateController.EvaluateVariant(weakParams, iteration: 1, variant: 2);

            Assert.False(weakRecord.Feasible);
            Assert.Equal(EvaluationFailureStage.StageGate, weakRecord.FailedStage);
            Assert.True(weakRecord.PassiveParameters.TryGetValue("FemStatic_MaxVonMisesMPa", out float weakVm));
            Assert.True(weakVm > 50.0f, $"Expected slender mast stress > 50 MPa to trigger gate, got {weakVm:F2} MPa");
            Assert.False(weakRecord.PassiveParameters.ContainsKey("CfdWind_Drag"),
                "CfdWind must be skipped immediately when FemStatic gate fails.");
            Assert.Contains(weakRecord.Constraints, c => c.IsGate && c.StageId == "FemStatic" && !c.IsSatisfied);

            _output.WriteLine($"[B.1b Gate-Skip] FemStatic_MaxVonMisesMPa={weakVm:F2} MPa (> 50 MPa gate) -> StageGate aborted, CfdWind skipped.");
        }

        [Fact]
        [Trait("Category", "FemIntegration")]
        [Trait("Category", "Integration")]
        public void Live_B2_TwoLoop_FemFirst_Select_CfdSecond_Via_WorkflowOrchestrator()
        {
            string resultsRoot = Path.Combine(_tempRoot, "live_b2");
            Directory.CreateDirectory(resultsRoot);

            ProjectContext baseContext = LoadWindTowerContext();
            baseContext.Simulation.MaxIterations = 1;
            baseContext.Simulation.VariantsPerIteration = 3;
            baseContext.Simulation.RandomSeed = 42;
            baseContext.Simulation.MpiCores = 2;
            baseContext.Simulation.GmshCores = 4;

            var definition = new WindTowerProject();
            Assert.True(WorkflowCommand.TryLoadWorkflow(baseContext, null, out WorkflowConfig? workflow, out _));
            Assert.NotNull(workflow);

            // Compact budget for live test: 3 FEM variants -> Top-1 -> 1 live External3D OpenFOAM evaluation
            WorkflowStepConfig femStep = workflow!.Steps.First(s => s.Id == "fem_opt");
            femStep.SimulationOverrides = new JsonObject
            {
                ["MaxIterations"] = 1,
                ["VariantsPerIteration"] = 3,
                ["RandomSeed"] = 42,
                ["MpiCores"] = 2,
                ["GmshCores"] = 4
            };

            WorkflowStepConfig selectStep = workflow.Steps.First(s => s.Id == "select_top");
            selectStep.Count = 1;

            WorkflowStepConfig cfdStep = workflow.Steps.First(s => s.Id == "cfd_eval");
            cfdStep.Stages![0].SolverOverrides = new JsonObject
            {
                ["CellsPerCharacteristicLength"] = 25.0f,
                ["AddLayers"] = false,
                ["EndTime"] = 150,
                ["WriteInterval"] = 50,
                ["ConvergenceCheckInterval"] = 150,
                ["ResidualTarget"] = 1e-2f,
                ["AutoRestartOnDrift"] = false
            };

            var factory = new WorkflowCommand.CliWorkflowControllerFactory(SolverStageFactory.Default);
            var orchestrator = new WorkflowOrchestrator(
                factory,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());

            WorkflowExecutionResult exec = orchestrator.Run(workflow, definition, baseContext, resultsRoot, resume: false);

            Assert.Equal(WorkflowStepStatus.Completed, exec.State.OverallStatus);
            Assert.False(exec.PausedForApproval);
            Assert.True(File.Exists(exec.StateFilePath!));
            Assert.True(File.Exists(exec.GraphFilePath!));

            string finalCandidatesPath = Path.Combine(resultsRoot, "workflow", "cfd_eval", "candidates.json");
            Assert.True(File.Exists(finalCandidatesPath));

            Assert.Equal(3, exec.StepOutputs["fem_opt"].Candidates.Count);
            Assert.Single(exec.StepOutputs["select_top"].Candidates);
            CandidateRecord winner = Assert.Single(exec.StepOutputs["cfd_eval"].Candidates);

            Assert.True(winner.Metrics.TryGetValue("FemStatic_MaxVonMisesMPa", out float vm));
            Assert.True(winner.Metrics.TryGetValue("FemStatic_MassKg", out float mass));
            Assert.True(winner.Metrics.TryGetValue("CfdWind_Drag", out float drag));
            Assert.True(vm > 0f && vm <= 160f);
            Assert.True(mass > 0f);
            Assert.True(float.IsFinite(drag) && MathF.Abs(drag) > 0f);

            _output.WriteLine($"[B.2 Two-Loop] Winner {winner.CandidateId}: FemStatic_MaxVonMisesMPa={vm:F2} MPa, FemStatic_MassKg={mass:F4} kg, CfdWind_Drag={drag:F5} N");
        }

        private static ProjectContext LoadWindTowerContext()
        {
            string? projDir = ProjectPaths.ResolveProjectDirectory("WindTower");
            Assert.True(projDir != null, "src/projects/WindTower/ was not found.");

            var definition = new WindTowerProject();
            return OptimizeCommand.LoadConfiguration(definition, ProjectPaths.ResolveProjectsRoot());
        }

        private static void AssertWatertightClosedMesh(IReadOnlyList<StlTriangle> triangles, string label)
        {
            Assert.True(triangles.Count >= 12, $"{label}: too few triangles ({triangles.Count}).");

            var directedEdgeCounts = new Dictionary<(long, long), int>();
            long Quantize(Vector3 p)
            {
                long ix = (long)Math.Round(p.X * 1000.0);
                long iy = (long)Math.Round(p.Y * 1000.0);
                long iz = (long)Math.Round(p.Z * 1000.0);
                return HashCode.Combine(ix, iy, iz);
            }

            foreach (StlTriangle t in triangles)
            {
                long a = Quantize(t.A);
                long b = Quantize(t.B);
                long c = Quantize(t.C);
                directedEdgeCounts[(a, b)] = directedEdgeCounts.GetValueOrDefault((a, b)) + 1;
                directedEdgeCounts[(b, c)] = directedEdgeCounts.GetValueOrDefault((b, c)) + 1;
                directedEdgeCounts[(c, a)] = directedEdgeCounts.GetValueOrDefault((c, a)) + 1;
            }

            int unpaired = 0;
            foreach (var kvp in directedEdgeCounts)
            {
                var (u, v) = kvp.Key;
                if (kvp.Value != 1 || directedEdgeCounts.GetValueOrDefault((v, u)) != 1)
                    unpaired++;
            }

            Assert.Equal(0, unpaired);
        }

        private static double ComputeSignedVolume(IReadOnlyList<StlTriangle> triangles)
        {
            double vol6 = 0.0;
            foreach (StlTriangle t in triangles)
            {
                vol6 += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C));
            }
            return vol6 / 6.0;
        }
    }
}
