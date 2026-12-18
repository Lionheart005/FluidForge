using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Projects.TwoTierRing;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Offline validation tests for Phase 5c.1 Scenario A (<c>TwoTierRing</c> 6-step Level-2 workflow).
    /// </summary>
    public sealed class ScenarioATwoTierRingTests : TempDirectoryTest
    {
        private static (TwoTierRingProject Project, ProjectContext Context) LoadTwoTierRingProject()
        {
            string? projectsRoot = ProjectPaths.ResolveProjectsRoot();
            Assert.NotNull(projectsRoot);
            string projectDir = Path.Combine(projectsRoot!, "TwoTierRing");
            Assert.True(Directory.Exists(projectDir), $"TwoTierRing project directory not found: {projectDir}");

            var project = new TwoTierRingProject();
            var context = OptimizeCommand.LoadConfiguration(project, projectsRoot!);
            return (project, context);
        }

        [Fact]
        public void TwoTierRing_WorkflowJson_Is_Valid_6Step_DAG_And_CheckProject_Passes()
        {
            var (project, context) = LoadTwoTierRingProject();

            Assert.True(WorkflowCommand.HasProjectWorkflowFile(context));
            Assert.True(WorkflowCommand.TryLoadWorkflow(context, null, out WorkflowConfig? workflow, out string? resolvedPath));
            Assert.NotNull(workflow);
            Assert.True(File.Exists(resolvedPath));

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow!,
                context,
                project,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());

            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.Empty(validation.Errors);
            Assert.Equal(
                new[] { "cfd_opt", "select_top3", "prep_solid", "topopt_am", "reconstruct", "fem_validate" },
                validation.TopologicalOrder.Select(s => s.Id).ToArray());

            Assert.True(WorkflowCommand.CheckProject(project, context, null));
        }

        [Fact]
        public void TwoTierRing_ExplainWorkflow_Exports_All_6_Steps_As_Json()
        {
            var (project, context) = LoadTwoTierRingProject();
            string graphOut = Path.Combine(Sub("explain"), "workflow-graph.json");

            WorkflowCommand.ExplainWorkflow(project, context, null, "json", graphOut);

            Assert.True(File.Exists(graphOut));
            string json = File.ReadAllText(graphOut);
            Assert.Contains("cfd_opt", json);
            Assert.Contains("select_top3", json);
            Assert.Contains("prep_solid", json);
            Assert.Contains("topopt_am", json);
            Assert.Contains("reconstruct", json);
            Assert.Contains("fem_validate", json);
        }
    }

    /// <summary>
    /// Phase 5c.1 Scenario A Live End-to-End 6-Step Multi-Physics Benchmark in WSL
    /// (OpenFOAM v2506 Forward+Reverse -> ParetoSpread Select -> TwoTierRingTopoOptPrep ->
    /// VoxelSimpLangelaar 45 deg -> PicoGkSimpReconstruct -> CalculiX C3D10).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    [Trait("Category", "FemIntegration")]
    [Trait("Category", "Integration")]
    public sealed class ScenarioATwoTierRingLiveTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public ScenarioATwoTierRingLiveTests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <remarks>
        /// Known issue (K8, 2026-12-18): steps 1-5 pass; step 6 (fem_validate) fails because Gmsh/HXT produces no volume
        /// mesh for the reconstructed solid ("No elements in volume 1", surface not watertight). The test shortens the
        /// run with VoxelSizeMm = 5 mm, which FluidForge itself flags as unable to resolve the 1.8 mm walls; the real
        /// Scenario A run (workflow.json, 2 mm) completes all six steps. Documented in docs/known-issues.md.
        /// </remarks>
        [Fact]
        [Trait("Category", "KnownIssue")]
        public void TwoTierRing_ScenarioA_Full_6Step_MultiPhysics_Pipeline_Live_EndToEnd()
        {
            string? projectsRoot = ProjectPaths.ResolveProjectsRoot();
            Assert.NotNull(projectsRoot);

            var project = new TwoTierRingProject();
            ProjectContext baseContext = OptimizeCommand.LoadConfiguration(project, projectsRoot!);

            Assert.True(WorkflowCommand.TryLoadWorkflow(baseContext, null, out WorkflowConfig? diskWorkflow, out _));
            Assert.NotNull(diskWorkflow);

            // Deep-clone workflow and apply compact live-test budget overrides without modifying disk workflow.json
            string serialized = JsonSerializer.Serialize(diskWorkflow);
            WorkflowConfig workflow = JsonSerializer.Deserialize<WorkflowConfig>(serialized)!;

            WorkflowStepConfig cfdOptStep = workflow.Steps.Single(s => s.Id == "cfd_opt");
            cfdOptStep.SimulationOverrides = new JsonObject
            {
                ["Preset"] = "Internal3D:Turbulent:FastAndDirty",
                ["OptimizationAlgorithm"] = "Bayes",
                ["MaxIterations"] = 1,
                ["VariantsPerIteration"] = 1,
                ["MpiCores"] = 4,
                ["BaseVoxelResolution"] = 1.0,
                ["AutoVoxelResolution"] = false,
                ["MeshCalibration"] = new JsonObject { ["Mode"] = "Manual" },
                ["AutoStop"] = new JsonObject { ["Mode"] = "Off" },
                ["ChampionVerification"] = new JsonObject { ["Mode"] = "Off" },
                ["Storage"] = new JsonObject
                {
                    ["KeepHeavyArtifacts"] = "ParetoAndTopK",
                    ["KeepTopK"] = 3,
                    ["KeepAllStls"] = true
                }
            };

            StageConfigDto fwdStage = cfdOptStep.Stages!.Single(s => s.Id == "CfdForward");
            fwdStage.Calibrate = false;
            fwdStage.SolverOverrides = new JsonObject
            {
                ["AddLayers"] = false,
                ["BaseCellSizeMm"] = 3.0,
                ["SurfaceRefinementLevelMin"] = 1,
                ["SurfaceRefinementLevelMax"] = 2,
                ["EndTime"] = 120,
                ["TreatUnconvergedAsFailed"] = false,
                ["ExportVtk"] = false
            };

            Assert.DoesNotContain(cfdOptStep.Stages!, s => s.Id == "CfdReverse"); // removed in Phase 5.1 WP8

            WorkflowStepConfig selectStep = workflow.Steps.Single(s => s.Id == "select_top3");
            selectStep.Count = 1;
            selectStep.FeasibleOnly = true;

            WorkflowStepConfig topOptStep = workflow.Steps.Single(s => s.Id == "topopt_am");
            topOptStep.Options = new JsonObject
            {
                ["VoxelSizeMm"] = 5.0,
                ["VoxelSizeGuard"] = "Warn",
                ["PenaltyExponent"] = 3.0,
                ["FilterRadiusMm"] = 7.5,
                ["EnableOverhangFilter"] = true,
                ["SupportNonDesignOverhangs"] = true,
                ["MaxIterations"] = 25,
                ["ConvergenceTol"] = 0.01
            };

            WorkflowStepConfig reconstructStep = workflow.Steps.Single(s => s.Id == "reconstruct");
            reconstructStep.Options = new JsonObject
            {
                ["SmoothMm"] = 0.4,
                ["PrintBedZ"] = 0.0,
                ["CutMinZMm"] = 0.0,
                ["DetectFloatingStarts"] = true,
                ["RepairFloatingStarts"] = true,
                ["FloatingStartMinHeightMm"] = 1.5
            };

            WorkflowStepConfig femStep = workflow.Steps.Single(s => s.Id == "fem_validate");
            femStep.Stages!.Single(s => s.Id == "FemValidate").SolverOverrides = new JsonObject
            {
                // Plumbing test (not an accuracy test): coarse relative sizing for speed. The mesh-quality gate is
                // never lowered (Phase 5.1 §0.2); the mesher repairs/retries instead.
                ["ElementsPerCharacteristicLength"] = 12.0,
                ["ElementsThroughThickness"] = 1.0,
                ["CurvatureElementsPerCircle"] = 0,
                ["MeshConvergenceCheck"] = false,
                ["OptimizeNetgen"] = false,
                ["ExportVtu"] = false
            };

            string resultsRoot = Sub("scenario_a_results");
            var controllerFactory = new WorkflowCommand.CliWorkflowControllerFactory(SolverStageFactory.Default);
            var orchestrator = new WorkflowOrchestrator(
                controllerFactory,
                SolverStageFactory.Default,
                WorkflowRegistryFactory.CreateDefaultTransformers(),
                WorkflowRegistryFactory.CreateDefaultTopologyOptimizers());

            WorkflowExecutionResult? execResult = null;
            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 1.0f, () =>
            {
                execResult = orchestrator.Run(workflow, project, baseContext, resultsRoot, resume: false);
            });

            Assert.NotNull(execResult);
            Assert.NotNull(execResult!.StateFilePath);
            Assert.True(File.Exists(execResult.StateFilePath));
            Assert.Equal(WorkflowStepStatus.Completed, execResult.State.OverallStatus);
            Assert.Equal(6, execResult.State.Steps.Count);
            Assert.All(execResult.State.Steps, s => Assert.Equal(WorkflowStepStatus.Completed, s.Status));

            // 1. cfd_opt: real OpenFOAM forward metrics
            CandidateRecord cfdCand = Assert.Single(execResult.StepOutputs["cfd_opt"].Candidates);
            Assert.True(cfdCand.Metrics.TryGetValue("CfdForward_PressureDrop", out float fwdDp) && float.IsFinite(fwdDp));
            _output.WriteLine($"[Step 1 cfd_opt] CfdForward_PressureDrop={fwdDp:F2} Pa");

            // 2. select_top3
            CandidateRecord selCand = Assert.Single(execResult.StepOutputs["select_top3"].Candidates);
            _output.WriteLine($"[Step 2 select_top3] Selected={selCand.CandidateId}, Fitness={selCand.Fitness:F4}");

            // 3. prep_solid
            CandidateRecord prepCand = Assert.Single(execResult.StepOutputs["prep_solid"].Candidates);
            Assert.True(File.Exists(prepCand.Artifacts["geometry.non_design"]));
            Assert.True(File.Exists(prepCand.Artifacts["geometry.design_envelope"]));
            Assert.True(File.Exists(prepCand.Artifacts["geometry.fluid_void"]));
            Assert.True(File.Exists(prepCand.Artifacts[OutputConventions.ZonesManifestArtifactKey]));
            _output.WriteLine($"[Step 3 prep_solid] NonDesignVol={prepCand.Metrics["Prep_NonDesignVolumeMm3"]:F1} mm3, Zones={prepCand.Metrics["Prep_BoundaryZoneCount"]}");

            // 4. topopt_am
            CandidateRecord topCand = Assert.Single(execResult.StepOutputs["topopt_am"].Candidates);
            Assert.True(File.Exists(topCand.Artifacts["geometry.topopt"]));
            float ovPct = topCand.Metrics["TopoOpt_OverhangViolationPercent"];
            float vf = topCand.Metrics["TopoOpt_VolumeFraction"];
            _output.WriteLine($"[Step 4 topopt_am] VolFrac={vf:F4}, Compliance={topCand.Metrics["TopoOpt_ComplianceNmm"]:F4} N mm, OverhangViol={ovPct:F2}%");
            Assert.True(ovPct < 2.0f, $"Expected TopoOpt_OverhangViolationPercent < 2%, got {ovPct:F2}%.");

            // 5. reconstruct
            CandidateRecord recCand = Assert.Single(execResult.StepOutputs["reconstruct"].Candidates);
            Assert.True(File.Exists(recCand.Artifacts["geometry.solid"]));
            float floatingStarts = recCand.Metrics["Reconstructed_FloatingStarts"];
            float reconVol = recCand.Metrics["Reconstructed_VolumeMm3"];
            _output.WriteLine($"[Step 5 reconstruct] Vol={reconVol:F1} mm3, FloatingStarts={floatingStarts}");
            Assert.Equal(0f, floatingStarts);
            _output.WriteLine($"[Step 5 printability] FloatingStartsBeforeRepair={recCand.Metrics["Reconstructed_FloatingStartsBeforeRepair"]}, "
                + $"OverhangAreaViolation={recCand.Metrics["Reconstructed_OverhangAreaViolationPercent"]:F2}% of the surface");

            // 6. fem_validate (CalculiX C3D10)
            CandidateRecord femCand = Assert.Single(execResult.StepOutputs["fem_validate"].Candidates);
            Assert.False(femCand.SimulationFailed);
            float maxVm = femCand.Metrics["FemValidate_MaxVonMisesMPa"];
            float maxDisp = femCand.Metrics["FemValidate_MaxDisplacementMm"];
            float massKg = femCand.Metrics["FemValidate_MassKg"];
            _output.WriteLine($"[Step 6 fem_validate] MaxVonMises={maxVm:F3} MPa, MaxDisp={maxDisp:F5} mm, Mass={massKg:F4} kg");

            Assert.True(float.IsFinite(maxVm) && maxVm > 0f);
            Assert.True(float.IsFinite(maxDisp) && maxDisp > 0f);
            Assert.True(float.IsFinite(massKg) && massKg > 0f);

            // Hard mass-conservation gate: FEM mesh mass must stay within ±6% of reconstructed PicoGK solid mass (AlSi10Mg = 2.67e-6 kg/mm³)
            float expectedMassKg = reconVol * 2.67e-6f;
            float massRelErr = MathF.Abs(massKg - expectedMassKg) / expectedMassKg;
            _output.WriteLine($"[Step 6 mass check] FEM={massKg:F4} kg vs Reconstructed={expectedMassKg:F4} kg (err={massRelErr * 100f:F2}%)");
            Assert.True(massRelErr <= 0.06f,
                $"FemValidate_MassKg ({massKg:F4} kg) deviates by {massRelErr * 100f:F2}% from reconstructed mass ({expectedMassKg:F4} kg, vol={reconVol:F1} mm³); limit is ±6%.");

            Assert.True(femCand.Metrics.ContainsKey("CfdForward_PressureDrop"));
        }
    }
}
