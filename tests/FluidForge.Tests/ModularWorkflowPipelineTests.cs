using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Projects.BiDirPipe;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// End-to-end and unit test suite covering the Level-1 multi-stage solver pipeline,
    /// Level-2 DAG workflow orchestration, HITL pause/resume, janitor pinning &amp; compaction,
    /// static validation, graph export, and the <c>BiDirPipe</c> reference project.
    /// </summary>
    public sealed class ModularWorkflowPipelineTests : IDisposable
    {
        private readonly string _tempRoot;

        public ModularWorkflowPipelineTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fluidforge_modular_" + Guid.NewGuid().ToString("N"));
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
        // 1. Level-1 Metric Prefixing (Multi-Stage & Legacy Single-Stage)
        // ===================================================================

        [Fact]
        public void MultiStage_Prefixes_Metrics_Per_Stage_Without_Overwriting()
        {
            string workDir = SubDir("prefix_multi");
            var geo = new StubGeometryGenerator(workDir);
            var forwardMesher = new StubMesher("fwd.msh", meshCells: 12000f);
            var reverseMesher = new StubMesher("rev.msh", meshCells: 7500f);
            var forwardSolver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 42.5f });
            var reverseSolver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 88.0f });

            var stages = new[]
            {
                new SolverStage(forwardMesher, forwardSolver) { Id = "CfdForward" },
                new SolverStage(reverseMesher, reverseSolver) { Id = "CfdReverse" }
            };

            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.False(record.SimulationFailed);
            Assert.Equal(42.5f, record.PassiveParameters["CfdForward_PressureDrop"], 3);
            Assert.Equal(12000f, record.PassiveParameters["CfdForward_MeshCells"], 1);
            Assert.Equal(88.0f, record.PassiveParameters["CfdReverse_PressureDrop"], 3);
            Assert.Equal(7500f, record.PassiveParameters["CfdReverse_MeshCells"], 1);
            Assert.False(record.PassiveParameters.ContainsKey("PressureDrop"));
            Assert.False(record.PassiveParameters.ContainsKey("MeshCells"));
        }

        [Fact]
        public void SingleStage_Without_Id_Keeps_Metrics_Unprefixed()
        {
            string workDir = SubDir("prefix_single");
            var geo = new StubGeometryGenerator(workDir);
            var mesher = new StubMesher("single.msh", meshCells: 5400f);
            var solver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 19.25f });

            var stages = new[] { new SolverStage(mesher, solver) };
            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.False(record.SimulationFailed);
            Assert.Equal(19.25f, record.PassiveParameters["PressureDrop"], 3);
            Assert.Equal(5400f, record.PassiveParameters["MeshCells"], 1);
        }

        // ===================================================================
        // 2. ReuseMeshFromStageId (Direct Reuse & OpenFOAM IMeshReuseAdapter)
        // ===================================================================

        [Fact]
        public void ReuseMeshFromStageId_Skips_Stage2_Mesher_And_Reuses_Stage1_MeshPath()
        {
            string workDir = SubDir("reuse_direct");
            var geo = new StubGeometryGenerator(workDir);
            var mesher1 = new StubMesher("stage1_mesh.su2", meshCells: 9000f);
            var mesher2 = new StubMesher("should_not_be_created.su2", meshCells: 100f);
            var solver1 = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 10f });
            var solver2 = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 20f });

            var stages = new[]
            {
                new SolverStage(mesher1, solver1) { Id = "Stage1" },
                new SolverStage(mesher2, solver2) { Id = "Stage2", ReuseMeshFromStageId = "Stage1" }
            };

            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.False(record.SimulationFailed);
            Assert.Equal(1, mesher1.CallCount);
            Assert.Equal(0, mesher2.CallCount);
            Assert.Equal(solver1.LastMeshPath, solver2.LastMeshPath);
            Assert.EndsWith("stage1_mesh.su2", solver2.LastMeshPath);
        }

        [Fact]
        public void OpenFoamSnappyMesher_PrepareReusedMesh_Copies_PolyMesh_With_Reversed_BCs_Without_Mutating_Stage1()
        {
            string workDir = SubDir("reuse_openfoam");

            // Create minimal valid ASCII patch STLs for inlet, outlet, wall
            string inletStl = WriteMinimalStl(Path.Combine(workDir, "inlet.stl"), "inlet", new Vector3(-1, 0, 0), 0f);
            string outletStl = WriteMinimalStl(Path.Combine(workDir, "outlet.stl"), "outlet", new Vector3(1, 0, 0), 50f);
            string wallStl = WriteMinimalStl(Path.Combine(workDir, "wall.stl"), "wall", new Vector3(0, 1, 0), 25f);
            string combinedStl = WriteMinimalStl(Path.Combine(workDir, "combined.stl"), "solid", new Vector3(0, 0, 1), 25f);

            var geoResult = new GeometryResult
            {
                Kind = GeometryKind.SurfaceStl,
                StlPath = combinedStl,
                FluidSeedPoint = new Vector3(25f, 0f, 0f),
                MeshUnit = "mm"
            };
            geoResult.AddSurfacePatch("inlet", inletStl);
            geoResult.AddSurfacePatch("outlet", outletStl);
            geoResult.AddSurfacePatch("wall", wallStl);

            var simConfig = SimulationConfig.CreateDefault();
            var stage1Options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                InletPatchName = "inlet",
                OutletPatchPrefix = "outlet",
                EndTime = 80
            };

            string stage1CaseDir = Path.Combine(workDir, "OpenFoamCase_Gen1_Var1_CfdForward");
            var stage1Request = new MeshRequest(combinedStl, 1, 1, simConfig, 1.0f, workDir, Tag: "CfdForward", Geometry: geoResult);
            OpenFoamCaseGenerator.Generate(stage1CaseDir, stage1Request, stage1Options);

            // Simulate generated polyMesh from Stage 1
            string stage1PolyMesh = Path.Combine(stage1CaseDir, "constant", "polyMesh");
            Directory.CreateDirectory(stage1PolyMesh);
            string markerContent = "// Stage1 polyMesh marker 42";
            File.WriteAllText(Path.Combine(stage1PolyMesh, "points"), markerContent);

            string stage1UBefore = File.ReadAllText(Path.Combine(stage1CaseDir, "0", "U"));
            string stage1ControlBefore = File.ReadAllText(Path.Combine(stage1CaseDir, "system", "controlDict"));

            // Stage 2 mesher with reversed inlet/outlet and EndTime=60
            var stage2Options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                InletPatchName = "outlet",
                OutletPatchPrefix = "inlet",
                EndTime = 60
            };
            var stage2Mesher = new OpenFoamSnappyMesher(stage2Options);
            var stage2Request = new MeshRequest(combinedStl, 1, 1, simConfig, 1.0f, workDir, Tag: "CfdReverse", Geometry: geoResult);

            string stage2CaseDir = stage2Mesher.PrepareReusedMesh(stage1CaseDir, stage2Request);

            Assert.NotEqual(Path.GetFullPath(stage1CaseDir), Path.GetFullPath(stage2CaseDir));
            Assert.True(Directory.Exists(stage2CaseDir));
            Assert.True(File.Exists(Path.Combine(stage2CaseDir, "case.foam")));
            Assert.Equal(markerContent, File.ReadAllText(Path.Combine(stage2CaseDir, "constant", "polyMesh", "points")));

            string stage2U = File.ReadAllText(Path.Combine(stage2CaseDir, "0", "U"));
            string stage2Control = File.ReadAllText(Path.Combine(stage2CaseDir, "system", "controlDict"));

            Assert.Contains("endTime         60;", stage2Control);
            Assert.NotEqual(stage1UBefore, stage2U);
            // Stage 1 must remain completely untouched
            Assert.Equal(stage1UBefore, File.ReadAllText(Path.Combine(stage1CaseDir, "0", "U")));
            Assert.Equal(stage1ControlBefore, File.ReadAllText(Path.Combine(stage1CaseDir, "system", "controlDict")));
        }

        // ===================================================================
        // 3. Per-Stage RefinementFactorMultiplier, RefinementFactorOverride, MaxSolverIterationsOverride
        // ===================================================================

        [Fact]
        public void PerStage_MeshRefinement_And_MaxSolverIterations_Are_Forwarded_Without_Mutating_Global_Config()
        {
            string workDir = SubDir("stage_overrides");
            var geo = new StubGeometryGenerator(workDir);
            var mesher1 = new StubMesher("m1.msh");
            var mesher2 = new StubMesher("m2.msh");
            var solver1 = new StubSolver(new Dictionary<string, float> { ["Drag"] = 0.1f });
            var solver2 = new StubSolver(new Dictionary<string, float> { ["Drag"] = 0.2f });

            var stages = new[]
            {
                new SolverStage(mesher1, solver1)
                {
                    Id = "Coarse",
                    RefinementFactorMultiplier = 1.6f,
                    MaxSolverIterationsOverride = 250
                },
                new SolverStage(mesher2, solver2)
                {
                    Id = "Fine",
                    RefinementFactorOverride = 0.45f,
                    MaxSolverIterationsOverride = 900
                }
            };

            var simConfig = SimulationConfig.CreateDefault();
            simConfig.MeshRefinementFactor = 1.25f;
            simConfig.Su2MaxIterations = 3000;

            WorkflowController controller = CreateController(workDir, geo, stages, simConfig);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.False(record.SimulationFailed);
            // Stage 1: 1.25 * 1.6 = 2.0
            Assert.NotNull(mesher1.LastRequest);
            Assert.Equal(2.0f, mesher1.LastRequest!.RefinementFactor, 4);
            Assert.Equal(250, solver1.LastConfig!.Su2MaxIterations);

            // Stage 2: absolute override 0.45
            Assert.NotNull(mesher2.LastRequest);
            Assert.Equal(0.45f, mesher2.LastRequest!.RefinementFactor, 4);
            Assert.Equal(900, solver2.LastConfig!.Su2MaxIterations);

            // Global SimulationConfig must remain unchanged
            Assert.Equal(1.25f, simConfig.MeshRefinementFactor, 4);
            Assert.Equal(3000, simConfig.Su2MaxIterations);
        }

        // ===================================================================
        // 4. Fail-Fast StageGate
        // ===================================================================

        [Fact]
        public void StageGate_Violation_Aborts_Remaining_Stages_And_Records_Gate_Constraint_With_Margin()
        {
            string workDir = SubDir("stage_gate");
            var geo = new StubGeometryGenerator(workDir);
            var femMesher = new StubMesher("fem.msh");
            var cfdMesher = new StubMesher("cfd.msh");
            var femSolver = new StubSolver(new Dictionary<string, float> { ["MaxVonMisesMPa"] = 185.0f });
            var cfdSolver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 12.0f });

            var stages = new[]
            {
                new SolverStage(femMesher, femSolver)
                {
                    Id = "FemPre",
                    Gate = new StageGateConfig
                    {
                        AbortOnStageFailure = true,
                        RequireConstraints =
                        {
                            new StageGateConstraintDto { Metric = "MaxVonMisesMPa", Op = "<=", Limit = 150.0f }
                        }
                    }
                },
                new SolverStage(cfdMesher, cfdSolver) { Id = "CfdMain" }
            };

            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.Equal(1, femSolver.CallCount);
            Assert.Equal(0, cfdMesher.CallCount);
            Assert.Equal(0, cfdSolver.CallCount);
            Assert.False(record.Feasible);
            Assert.Equal(EvaluationFailureStage.StageGate, record.FailedStage);

            ConstraintEvaluation gateEval = Assert.Single(record.Constraints, c => c.IsGate);
            Assert.True(gateEval.IsGate);
            Assert.Equal("FemPre", gateEval.StageId);
            Assert.False(gateEval.IsSatisfied);
            Assert.Equal(185.0f, gateEval.ActualValue, 3);
            Assert.Equal(150.0f, gateEval.Limit, 3);
            Assert.Equal(-35.0f, gateEval.Margin, 3);
        }

        // ===================================================================
        // 5. SolverStageFactory & Schema Validation
        // ===================================================================

        [Fact]
        public void SolverStageFactory_Builds_OpenFoam_And_Su2_Stages_Tracks_Loaded_Sections_And_Rejects_Typos()
        {
            string projectDir = SubDir("factory_proj");
            Directory.CreateDirectory(Path.Combine(projectDir, "solvers"));
            File.WriteAllText(Path.Combine(projectDir, "solvers", "openfoam.json"), """
                {
                  "DomainMode": "Internal3D",
                  "Density": 998.2,
                  "DynamicViscosity": 0.001002,
                  "EndTime": 100
                }
                """);
            File.WriteAllText(Path.Combine(projectDir, "solvers", "su2.json"), """
                {
                  "ReferenceAreaMetric": "FrontalArea"
                }
                """);
            File.WriteAllText(Path.Combine(projectDir, "solvers", "gmsh.json"), """
                {
                  "TunnelSizeX": 500.0,
                  "TunnelSizeY": 200.0,
                  "TunnelSizeZ": 200.0
                }
                """);

            var context = new ProjectContext(
                "FactoryTest", projectDir, null, SimulationConfig.CreateDefault(), new ProjectConfig());

            var stageDtos = new List<StageConfigDto>
            {
                new()
                {
                    Id = "CfdForward",
                    Solver = "OpenFoam",
                    RefinementFactorMultiplier = 1.0f,
                    Calibrate = true
                },
                new()
                {
                    Id = "CfdReverse",
                    Solver = "OpenFoam",
                    ReuseMeshFromStageId = "CfdForward",
                    SolverOverrides = new JsonObject
                    {
                        ["InletPatchName"] = "outlet",
                        ["OutletPatchPrefix"] = "inlet",
                        ["EndTime"] = 60
                    }
                },
                new()
                {
                    Id = "AeroSu2",
                    Solver = "Su2",
                    SolverOverrides = new JsonObject { ["Dimensions"] = 3 }
                }
            };

            SolverStage[] built = SolverStageFactory.Default.BuildStages(context, stageDtos);

            Assert.Equal(3, built.Length);
            Assert.IsType<OpenFoamSnappyMesher>(built[0].Mesher);
            Assert.IsType<OpenFoamSimpleSolver>(built[0].Solver);
            Assert.Equal("CfdForward", built[0].Id);
            Assert.True(built[0].Calibrate);

            var reverseMesher = Assert.IsType<OpenFoamSnappyMesher>(built[1].Mesher);
            Assert.Equal("outlet", reverseMesher.Options.InletPatchName);
            Assert.Equal("inlet", reverseMesher.Options.OutletPatchPrefix);
            Assert.Equal(60, reverseMesher.Options.EndTime);
            Assert.Equal("CfdForward", built[1].ReuseMeshFromStageId);

            Assert.IsType<GmshCfdMesher>(built[2].Mesher);
            Assert.IsType<Su2Solver>(built[2].Solver);

            // Distinct sections registered in ProjectContext.Loaded for EffectiveConfigWriter & ConfigFingerprint
            Assert.Contains(context.Loaded, s => s.Name == "stages/CfdForward/solvers/openfoam.json");
            Assert.Contains(context.Loaded, s => s.Name == "stages/CfdReverse/solvers/openfoam.json");
            Assert.Contains(context.Loaded, s => s.Name == "stages/AeroSu2/solvers/su2.json");

            // Typo in SolverOverrides must throw a clear config error
            var badDtos = new List<StageConfigDto>
            {
                new()
                {
                    Id = "TypoStage",
                    Solver = "OpenFoam",
                    SolverOverrides = new JsonObject { ["NonExistentOptionKey"] = 123 }
                }
            };

            var ex = Assert.Throws<InvalidOperationException>(
                () => SolverStageFactory.Default.BuildStages(context, badDtos));
            Assert.Contains("NonExistentOptionKey", ex.Message);
        }

        // ===================================================================
        // 6. GeometryResult.NamedGeometries & BoundaryZones
        // ===================================================================

        [Fact]
        public void NamedGeometries_And_BoundaryZones_Emit_ZonesManifest_And_Route_Stage_InputGeometry()
        {
            string workDir = SubDir("named_geo_zones");
            string solidStl = Path.Combine(workDir, "solid_domain.stl");
            File.WriteAllText(solidStl, "solid s\nendsolid s\n");

            var zones = new List<BoundaryZoneSpec>
            {
                new("inlet_mount", BoundaryZoneRole.Mount, BoundaryZoneShape.Ring,
                    Origin: Vector3.Zero, Axis: -Vector3.UnitX, RadiusMm: 14f, InnerRadiusMm: 10f, LengthMm: 6f),
                new("outlet_mount", BoundaryZoneRole.Mount, BoundaryZoneShape.Ring,
                    Origin: new Vector3(70f, 5f, 0f), Axis: Vector3.UnitX, RadiusMm: 16f, InnerRadiusMm: 12f, LengthMm: 6f)
            };

            var geo = new StubGeometryGenerator(
                workDir,
                namedGeometries: new Dictionary<string, string> { ["geometry.solid"] = solidStl },
                boundaryZones: zones);

            var femMesher = new StubMesher("solid.msh");
            var femSolver = new StubSolver(new Dictionary<string, float> { ["MaxVonMisesMPa"] = 80f });
            var stages = new[]
            {
                new SolverStage(femMesher, femSolver)
                {
                    Id = "Fem",
                    InputGeometryArtifactKey = "geometry.solid"
                }
            };

            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);

            Assert.False(record.SimulationFailed);
            Assert.True(record.Artifacts.TryGetValue(OutputConventions.ZonesManifestArtifactKey, out string? manifestPath));
            Assert.True(File.Exists(manifestPath));
            string manifestJson = File.ReadAllText(manifestPath!);
            Assert.Contains("inlet_mount", manifestJson);
            Assert.Contains("outlet_mount", manifestJson);

            // Stage must receive geometry.solid path instead of primary STL
            Assert.NotNull(femMesher.LastRequest);
            Assert.Equal(solidStl, femMesher.LastRequest!.GeometryPath);
        }

        [Fact]
        public void Seeded_Geometries_Rehydrate_BoundaryZones_From_ZonesManifest()
        {
            string workDir = SubDir("rehydrate_zones_manifest");
            string solidStl = Path.Combine(workDir, "seeded_solid.stl");
            File.WriteAllText(solidStl, "solid s\nendsolid s\n");

            var expectedZones = new List<BoundaryZoneSpec>
            {
                new("root_plane", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                    Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.25f),
                new("tip_load", BoundaryZoneRole.Load, BoundaryZoneShape.Plane,
                    Origin: new Vector3(100f, 0f, 0f), Axis: Vector3.UnitX, LengthMm: 0.25f)
            };

            string manifestPath = Path.Combine(workDir, "zones_seed.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(expectedZones, new JsonSerializerOptions
            {
                WriteIndented = true,
                IncludeFields = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            }));

            var geo = new StubGeometryGenerator(workDir);
            var femMesher = new StubMesher("solid.inp");
            var femSolver = new StubSolver(new Dictionary<string, float> { ["MaxVonMisesMPa"] = 55f });
            var stages = new[]
            {
                new SolverStage(femMesher, femSolver)
                {
                    Id = "Fem",
                    InputGeometryArtifactKey = "geometry.solid"
                }
            };

            var seedArtifacts = new Dictionary<string, string>
            {
                ["geometry.solid"] = solidStl,
                [OutputConventions.ZonesManifestArtifactKey] = manifestPath
            };

            WorkflowController controller = CreateController(workDir, geo, stages);
            ModelRecord record = controller.EvaluateVariant(
                new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1, seedArtifacts: seedArtifacts);

            Assert.False(record.SimulationFailed);
            Assert.NotNull(femMesher.LastRequest);
            Assert.NotNull(femMesher.LastRequest!.Geometry);
            Assert.Equal(2, femMesher.LastRequest.Geometry!.BoundaryZones.Count);
            Assert.Equal("root_plane", femMesher.LastRequest.Geometry.BoundaryZones[0].Name);
            Assert.Equal(BoundaryZoneShape.Plane, femMesher.LastRequest.Geometry.BoundaryZones[0].Shape);
            Assert.Equal("tip_load", femMesher.LastRequest.Geometry.BoundaryZones[1].Name);
        }

        // ===================================================================
        // 7. CandidateSelector (All 5 Strategies, FeasibleOnly, Filter)
        // ===================================================================

        [Fact]
        public void CandidateSelector_Supports_All_Strategies_FeasibleOnly_And_Metric_Filters()
        {
            var candidates = new List<CandidateRecord>
            {
                MakeCandidate("C1", fitness: 10f, feasible: true,  dp: 10f, mass: 50f), // Pareto extreme (low dp)
                MakeCandidate("C2", fitness: 25f, feasible: true,  dp: 15f, mass: 20f), // Pareto knee
                MakeCandidate("C3", fitness: 20f, feasible: true,  dp: 40f, mass: 10f), // Pareto extreme (low mass)
                MakeCandidate("C4", fitness: 5f,  feasible: true,  dp: 30f, mass: 40f), // Dominated by C2
                MakeCandidate("C5", fitness: 99f, feasible: false, dp: 5f,  mass: 5f)   // Infeasible
            };

            // TopK with FeasibleOnly=true excludes C5
            var top2 = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_top", Type = WorkflowStepType.Select, Strategy = "TopK", Count = 2, FeasibleOnly = true
            });
            Assert.Equal(new[] { "C2", "C3" }, top2.Select(c => c.CandidateId));

            // FeasibleOnly=false includes C5
            var top1All = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_all", Type = WorkflowStepType.Select, Strategy = "TopK", Count = 1, FeasibleOnly = false
            });
            Assert.Equal(new[] { "C5" }, top1All.Select(c => c.CandidateId));

            // ParetoFront excludes dominated C4 and infeasible C5
            var front = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_front", Type = WorkflowStepType.Select, Strategy = "ParetoFront", FeasibleOnly = true
            });
            Assert.Equal(new[] { "C1", "C2", "C3" }, front.Select(c => c.CandidateId));

            // ParetoKnee picks C2 (closest to utopia (0,0) in normalized space)
            var knee = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_knee", Type = WorkflowStepType.Select, Strategy = "ParetoKnee", Count = 1, FeasibleOnly = true
            });
            Assert.Equal(new[] { "C2" }, knee.Select(c => c.CandidateId));

            // ParetoSpread(2) picks the two extremes C1 and C3
            var spread = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_spread", Type = WorkflowStepType.Select, Strategy = "ParetoSpread", Count = 2, FeasibleOnly = true
            });
            Assert.Equal(new[] { "C1", "C3" }, spread.Select(c => c.CandidateId));

            // ExplicitIds preserves order and respects FeasibleOnly
            var explicitIds = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_explicit",
                Type = WorkflowStepType.Select,
                Strategy = "ExplicitIds",
                FeasibleOnly = true,
                ExplicitIds = new List<string> { "C3", "C5", "C1" }
            });
            Assert.Equal(new[] { "C3", "C1" }, explicitIds.Select(c => c.CandidateId));

            // Metric Filter (<= and >=)
            var filtered = CandidateSelector.Select(candidates, new WorkflowStepConfig
            {
                Id = "sel_filter",
                Type = WorkflowStepType.Select,
                Strategy = "TopK",
                Count = 5,
                FeasibleOnly = true,
                Filter = new List<StageGateConstraintDto>
                {
                    new() { Metric = "PressureDrop", Op = "<=", Limit = 20f },
                    new() { Metric = "Mass", Op = ">=", Limit = 15f }
                }
            });
            Assert.Equal(new[] { "C2", "C1" }, filtered.Select(c => c.CandidateId));
        }

        // ===================================================================
        // 8. WorkflowValidator (Cycles, Bad Refs, Reuse Order, Unknowns, Budget Warning, Preset Diffs)
        // ===================================================================

        [Fact]
        public void WorkflowValidator_Detects_Cycle_InvalidRefs_BadReuseOrder_Unknowns_BudgetWarning_And_PresetDiffs()
        {
            var simConfig = SimulationConfig.CreateDefault();
            simConfig.Preset = "Internal3D:Turbulent:StandardRans";
            simConfig.OptimizationAlgorithm = "Bayes";
            simConfig.MaxIterations = 1;
            simConfig.VariantsPerIteration = 2; // Budget = 2 <= InitialSamples (6) -> Warning!
            simConfig.Bayes.InitialSamples = 6;

            var context = new ProjectContext("ValTest", null, null, simConfig, new ProjectConfig());

            // Simulate a preset override in ProjectContext.Loaded
            var report = new ConfigLoadReport();
            report.Origins["MaxNonOrthogonality"] = "openfoam.json";
            report.PresetOverrides.Add(new PresetOverride(
                "MaxNonOrthogonality",
                "preset:Internal3D:Turbulent:StandardRans",
                "openfoam.json",
                "65",
                "72"));
            context.Loaded.Add(new LoadedConfiguration("solvers/openfoam.json", new OpenFoamOptions(), report));

            // (a) Cycle detection
            var cyclicWorkflow = new WorkflowConfig
            {
                WorkflowName = "Cyclic",
                Steps =
                {
                    new WorkflowStepConfig { Id = "A", Type = WorkflowStepType.Select, InputStep = "B" },
                    new WorkflowStepConfig { Id = "B", Type = WorkflowStepType.Select, InputStep = "A" }
                }
            };
            WorkflowValidationResult cycleRes = WorkflowValidator.Validate(cyclicWorkflow, context, solverStageFactory: SolverStageFactory.Default);
            Assert.False(cycleRes.IsValid);
            Assert.Contains(cycleRes.Errors, e => e.Code == "WF_CYCLE_DETECTED");

            // (b) Invalid InputStep, bad ReuseMeshFromStageId order, unknown solver, unknown transformer, budget warning, preset override diff
            var badWorkflow = new WorkflowConfig
            {
                WorkflowName = "InvalidCombined",
                Steps =
                {
                    new WorkflowStepConfig
                    {
                        Id = "opt",
                        Type = WorkflowStepType.Optimize,
                        Stages = new List<StageConfigDto>
                        {
                            new() { Id = "S1", Solver = "OpenFoam", ReuseMeshFromStageId = "S2" }, // forward ref!
                            new() { Id = "S2", Solver = "UnknownSolverX" }
                        }
                    },
                    new WorkflowStepConfig
                    {
                        Id = "tr",
                        Type = WorkflowStepType.Transform,
                        InputStep = "nonexistent_step",
                        Transformer = "MissingTransformer"
                    }
                }
            };

            WorkflowValidationResult badRes = WorkflowValidator.Validate(
                badWorkflow,
                context,
                solverStageFactory: SolverStageFactory.Default,
                transformerRegistry: new VariantTransformerRegistry());

            Assert.False(badRes.IsValid);
            Assert.Contains(badRes.Errors, e => e.Message.Contains("ReuseMeshFromStageId", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(badRes.Errors, e => e.Message.Contains("UnknownSolverX", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(badRes.Errors, e => e.Message.Contains("nonexistent_step", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(badRes.Errors, e => e.Message.Contains("MissingTransformer", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(badRes.Warnings, w => w.Message.Contains("budget", StringComparison.OrdinalIgnoreCase)
                                                  || w.Message.Contains("InitialSamples", StringComparison.OrdinalIgnoreCase));
            PresetOverrideSummary ov = Assert.Single(badRes.PresetOverrides);
            Assert.Equal("MaxNonOrthogonality", ov.Key);
            Assert.Equal("65", ov.PresetValue);
            Assert.Equal("72", ov.EffectiveValue);
            Assert.True(ov.IsQualityGateOverride);
        }

        [Fact]
        public void Preset_Override_Detection_Ignores_A_Project_That_Repeats_The_Preset_Value()
        {
            // TwoTierRing case: top-level Internal3D VerificationFine preset, simulation.json repeats
            // UseStlSmoothing / UseRubberBandScaler = false (the preset's values). The merge reports no override,
            // and the fallback must not invent one (it used to flag every key the project sets -> Exploration).
            var simConfig = SimulationConfig.CreateDefault();
            simConfig.Preset = "Internal3D:Turbulent:VerificationFine";
            simConfig.UseStlSmoothing = false;
            simConfig.UseRubberBandScaler = false;
            var context = new ProjectContext("Repeat", null, null, simConfig, new ProjectConfig());
            var report = new ConfigLoadReport();
            report.Origins["UseStlSmoothing"] = "src/projects/Repeat/simulation.json";
            report.Origins["UseRubberBandScaler"] = "src/projects/Repeat/simulation.json";
            context.Loaded.Add(new LoadedConfiguration("simulation.json", simConfig, report));

            Assert.Empty(WorkflowValidator.CollectPresetOverrides(context));

            // A differing value still is an override, with the effective value reported.
            simConfig.UseStlSmoothing = true;
            PresetOverrideSummary ov = Assert.Single(WorkflowValidator.CollectPresetOverrides(context));
            Assert.Equal("UseStlSmoothing", ov.Key);
            Assert.Equal("false", ov.PresetValue);
            Assert.Equal("true", ov.EffectiveValue);
        }

        [Theory]
        [InlineData("0.8", "0.800000011920929", true)]
        [InlineData("false", "false", true)]
        [InlineData("false", "true", false)]
        [InlineData("\"Manual\"", "\"manual\"", true)]
        [InlineData("1.5", "1.0", false)]
        [InlineData("\"1e-5\"", "\"1e-5\"", true)]
        public void Json_Leaf_Values_Compare_Numerically_And_Case_Insensitively(string a, string b, bool equal)
            => Assert.Equal(equal, WorkflowValidator.JsonLeafValuesEqual(a, b));

        // ===================================================================
        // 9. WorkflowOrchestrator — Both Physics Orderings End-to-End
        // ===================================================================

        [Fact]
        public void WorkflowOrchestrator_OrderingA_CfdFirst_Select_Transform_TopologyOptimize_Evaluate()
        {
            string resultsRoot = SubDir("orch_ordering_a");
            var project = new FakeWorkflowProject("OrderingA");
            var baseContext = CreateFastContext("OrderingA", maxIterations: 1, variantsPerIteration: 4);

            var transformerRegistry = new VariantTransformerRegistry();
            transformerRegistry.Register(new StubShellTransformer());

            var topOptRegistry = new TopologyOptimizerRegistry();
            topOptRegistry.Register(new StubTopologyOptimizer());

            var factory = new FakeWorkflowControllerFactory(
                stepStagesProvider: (step, dir) =>
                {
                    if (step.Id == "cfd_opt")
                    {
                        return new[]
                        {
                            new SolverStage(new StubMesher("cfd.msh"), new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 25f }))
                            {
                                Id = "Cfd"
                            }
                        };
                    }
                    return new[]
                    {
                        new SolverStage(new StubMesher("fem.msh"), new StubSolver(new Dictionary<string, float> { ["MaxVonMisesMPa"] = 95f }))
                        {
                            Id = "Fem",
                            InputGeometryArtifactKey = "geometry.topopt"
                        }
                    };
                });

            var orchestrator = new WorkflowOrchestrator(factory, null, transformerRegistry, topOptRegistry);

            var workflow = new WorkflowConfig
            {
                WorkflowName = "CFD_Then_TopOpt_Then_FEM",
                Steps =
                {
                    new WorkflowStepConfig { Id = "cfd_opt", Type = WorkflowStepType.Optimize },
                    new WorkflowStepConfig { Id = "pick_top3", Type = WorkflowStepType.Select, InputStep = "cfd_opt", Strategy = "TopK", Count = 3, FeasibleOnly = true },
                    new WorkflowStepConfig { Id = "build_shell", Type = WorkflowStepType.Transform, InputStep = "pick_top3", Transformer = "ShellWrap" },
                    new WorkflowStepConfig { Id = "topopt", Type = WorkflowStepType.TopologyOptimize, InputStep = "build_shell", Backend = "MockTopOpt", TargetVolumeFraction = 0.35f },
                    new WorkflowStepConfig { Id = "fem_verify", Type = WorkflowStepType.Evaluate, InputStep = "topopt", PreserveArtifacts = true, ComputeFinalRanking = true }
                }
            };

            WorkflowExecutionResult exec = orchestrator.Run(workflow, project, baseContext, resultsRoot);

            Assert.Equal(WorkflowStepStatus.Completed, exec.State.OverallStatus);
            Assert.False(exec.PausedForApproval);
            Assert.Equal(5, exec.StepOutputs.Count);
            Assert.Equal(3, exec.StepOutputs["pick_top3"].Candidates.Count);
            Assert.Equal(3, exec.StepOutputs["build_shell"].Candidates.Count);
            Assert.Equal(3, exec.StepOutputs["topopt"].Candidates.Count);
            Assert.Equal(3, exec.StepOutputs["fem_verify"].Candidates.Count);

            foreach (CandidateRecord cand in exec.StepOutputs["fem_verify"].Candidates)
            {
                Assert.True(cand.Metadata.ContainsKey("ParentCandidateId"));
                Assert.True(cand.Artifacts.ContainsKey("geometry.shell"));
                Assert.True(cand.Artifacts.ContainsKey("geometry.topopt"));
                Assert.True(cand.Metrics.ContainsKey("Cfd_PressureDrop"));
                Assert.True(cand.Metrics.ContainsKey("Fem_MaxVonMisesMPa"));
            }

            Assert.True(File.Exists(Path.Combine(resultsRoot, "workflow", "fem_verify", "candidates.json")));
            Assert.True(File.Exists(exec.GraphFilePath!));
            Assert.True(File.Exists(exec.StateFilePath!));
        }

        [Fact]
        public void WorkflowOrchestrator_OrderingB_FemFirst_Select_CfdSecond_Proves_PhysicsOrder_Independence()
        {
            string resultsRoot = SubDir("orch_ordering_b");
            var project = new FakeWorkflowProject("OrderingB");
            var baseContext = CreateFastContext("OrderingB", maxIterations: 1, variantsPerIteration: 3);

            var executionOrder = new List<string>();
            var factory = new FakeWorkflowControllerFactory(
                stepStagesProvider: (step, dir) =>
                {
                    executionOrder.Add(step.Id);
                    if (step.Id == "fem_opt")
                    {
                        return new[]
                        {
                            new SolverStage(new StubMesher("fem.msh"), new StubSolver(new Dictionary<string, float> { ["Compliance"] = 12.5f }))
                            {
                                Id = "FemStage"
                            }
                        };
                    }
                    return new[]
                    {
                        new SolverStage(new StubMesher("cfd.msh"), new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 31.0f }))
                        {
                            Id = "CfdStage"
                        }
                    };
                });

            var orchestrator = new WorkflowOrchestrator(factory);
            var workflow = new WorkflowConfig
            {
                WorkflowName = "FEM_First_CFD_Second",
                Steps =
                {
                    new WorkflowStepConfig { Id = "fem_opt", Type = WorkflowStepType.Optimize },
                    new WorkflowStepConfig { Id = "pick_best", Type = WorkflowStepType.Select, InputStep = "fem_opt", Strategy = "TopK", Count = 2, FeasibleOnly = true },
                    new WorkflowStepConfig { Id = "cfd_eval", Type = WorkflowStepType.Evaluate, InputStep = "pick_best", PreserveArtifacts = true }
                }
            };

            WorkflowExecutionResult exec = orchestrator.Run(workflow, project, baseContext, resultsRoot);

            Assert.Equal(WorkflowStepStatus.Completed, exec.State.OverallStatus);
            Assert.Equal(new[] { "fem_opt", "cfd_eval" }, executionOrder);
            Assert.Equal(2, exec.StepOutputs["cfd_eval"].Candidates.Count);
            foreach (CandidateRecord cand in exec.StepOutputs["cfd_eval"].Candidates)
            {
                Assert.Equal(12.5f, cand.Metrics["FemStage_Compliance"], 3);
                Assert.Equal(31.0f, cand.Metrics["CfdStage_PressureDrop"], 3);
            }
        }

        // ===================================================================
        // 10. HITL PauseForApproval + --resume
        // ===================================================================

        [Fact]
        public void WorkflowOrchestrator_PauseForApproval_Writes_Files_And_Resume_Skips_Completed_Optimize()
        {
            string resultsRoot = SubDir("orch_hitl");
            var project = new FakeWorkflowProject("HitlProj");
            var baseContext = CreateFastContext("HitlProj", maxIterations: 1, variantsPerIteration: 3);

            int optimizeCalls = 0;
            int evaluateCalls = 0;
            var factory = new FakeWorkflowControllerFactory(
                stepStagesProvider: (step, dir) =>
                {
                    if (step.Id == "opt")
                    {
                        optimizeCalls++;
                        return new[] { new SolverStage(new StubMesher("o.msh"), new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 15f })) { Id = "S1" } };
                    }
                    evaluateCalls++;
                    return new[] { new SolverStage(new StubMesher("e.msh"), new StubSolver(new Dictionary<string, float> { ["Stress"] = 70f })) { Id = "S2" } };
                });

            var orchestrator = new WorkflowOrchestrator(factory);
            var workflow = new WorkflowConfig
            {
                WorkflowName = "HITL_Test",
                Steps =
                {
                    new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize },
                    new WorkflowStepConfig { Id = "gate_select", Type = WorkflowStepType.Select, InputStep = "opt", Strategy = "TopK", Count = 2, PauseForApproval = true },
                    new WorkflowStepConfig { Id = "verify", Type = WorkflowStepType.Evaluate, InputStep = "gate_select" }
                }
            };

            // First run: must pause at gate_select
            WorkflowExecutionResult first = orchestrator.Run(workflow, project, baseContext, resultsRoot, resume: false);

            Assert.True(first.PausedForApproval);
            Assert.Equal("gate_select", first.PausedStepId);
            Assert.Equal(WorkflowStepStatus.PausedForApproval, first.State.OverallStatus);
            Assert.Equal(1, optimizeCalls);
            Assert.Equal(0, evaluateCalls);

            string selectDir = Path.Combine(resultsRoot, "workflow", "gate_select");
            string selectedPath = Path.Combine(selectDir, WorkflowOrchestrator.SelectedCandidatesFileName);
            Assert.True(File.Exists(selectedPath));
            Assert.True(File.Exists(Path.Combine(resultsRoot, WorkflowState.DefaultFileName)));

            // Human approves only the first selected candidate via approved_candidates.json
            CandidateCollection selected = CandidateCollection.Load(selectedPath);
            Assert.Equal(2, selected.Candidates.Count);
            var approved = new CandidateCollection
            {
                StepId = "gate_select",
                StepType = "Select",
                Approved = true,
                Candidates = new List<CandidateRecord> { selected.Candidates[0] }
            };
            approved.Save(Path.Combine(selectDir, WorkflowOrchestrator.ApprovedCandidatesFileName));

            // Second run with resume=true: skips opt, completes gate_select and verify
            WorkflowExecutionResult resumed = orchestrator.Run(workflow, project, baseContext, resultsRoot, resume: true);

            Assert.False(resumed.PausedForApproval);
            Assert.Equal(WorkflowStepStatus.Completed, resumed.State.OverallStatus);
            Assert.Equal(1, optimizeCalls); // Optimize was NOT re-executed!
            Assert.Equal(1, evaluateCalls);
            Assert.Single(resumed.StepOutputs["verify"].Candidates);
            Assert.Equal(selected.Candidates[0].CandidateId, resumed.StepOutputs["verify"].Candidates[0].CandidateId);
        }

        // ===================================================================
        // 11. Cross-Step ArtifactJanitor Pinning & Multi-Stage Compaction
        // ===================================================================

        [Fact]
        public void ArtifactJanitor_Respects_DownstreamRequiredTopK_And_Pins_And_Compacts_All_Stage_Cases()
        {
            string workDir = SubDir("janitor_multi");
            var storage = new StorageConfig
            {
                KeepHeavyArtifacts = "ParetoAndTopK",
                KeepTopK = 1,
                CompactionMode = "DropIntermediateTimes"
            };

            // Create 4 variants with heavy OpenFOAM case directories
            var history = new List<ModelRecord>();
            for (int v = 1; v <= 4; v++)
            {
                string caseDir = Path.Combine(workDir, $"OpenFoamCase_Gen1_Var{v}");
                Directory.CreateDirectory(caseDir);
                File.WriteAllText(Path.Combine(caseDir, "dummy.dat"), new string('A', 256));

                var rec = new ModelRecord
                {
                    Iteration = 1,
                    Variant = v,
                    Fitness = 100f - v * 10f, // Var1=90, Var2=80, Var3=70, Var4=60
                    Feasible = true,
                    MeshPath = caseDir
                };
                rec.Artifacts["case.openfoam"] = caseDir;
                history.Add(rec);
            }

            // PinRegistry: DownstreamRequiredTopK=2 protects Var1 & Var2; explicit pin protects Var4; Var3 is unprotected!
            var pinRegistry = new ArtifactPinRegistry { DownstreamRequiredTopK = 2 };
            pinRegistry.Pin(1, 4, "Post-Select pin");

            JanitorReport report = ArtifactJanitor.Prune(workDir, history, storage, pinRegistry, dryRun: false);

            Assert.Equal(3, report.VariantsProtected);
            Assert.Equal(1, report.VariantsPruned);
            Assert.True(Directory.Exists(history[0].MeshPath));  // Var1 (TopK)
            Assert.True(Directory.Exists(history[1].MeshPath));  // Var2 (DownstreamRequiredTopK=2)
            Assert.False(Directory.Exists(history[2].MeshPath)); // Var3 (pruned!)
            Assert.True(Directory.Exists(history[3].MeshPath));  // Var4 (explicitly pinned)

            // Multi-stage compaction & deduplication
            string stageFwdDir = Path.Combine(workDir, "OpenFoamCase_Gen2_Var1_CfdForward");
            string stageRevDir = Path.Combine(workDir, "OpenFoamCase_Gen2_Var1_CfdReverse");
            Directory.CreateDirectory(stageFwdDir);
            Directory.CreateDirectory(stageRevDir);

            var multiStageRec = new ModelRecord { Iteration = 2, Variant = 1, MeshPath = stageFwdDir };
            multiStageRec.Artifacts["case.openfoam"] = stageFwdDir;          // primary alias of stageFwdDir
            multiStageRec.Artifacts["case.CfdForward"] = stageFwdDir;        // duplicate path -> must be deduplicated!
            multiStageRec.Artifacts["case.CfdReverse"] = stageRevDir;        // second stage -> must be compacted!

            var spyCompactor = new SpyArtifactCompactor("case.openfoam");
            List<CompactionResult> compactionResults = ArtifactJanitor.CompactVariant(
                multiStageRec, storage, new[] { spyCompactor }, dryRun: false);

            Assert.Equal(2, compactionResults.Count);
            Assert.Equal(2, spyCompactor.CompactedPaths.Count);
            Assert.Contains(Path.GetFullPath(stageFwdDir), spyCompactor.CompactedPaths);
            Assert.Contains(Path.GetFullPath(stageRevDir), spyCompactor.CompactedPaths);
        }

        // ===================================================================
        // 12. WorkflowGraphExporter (ascii, mermaid, json + file) & --check
        // ===================================================================

        [Fact]
        public void WorkflowGraphExporter_And_CheckProject_Validate_And_Render_BiDirPipe()
        {
            string? biDirPath = ProjectPaths.ResolveProjectDirectory("BiDirPipe");
            Assert.NotNull(biDirPath);

            var definition = new BiDirPipeDefinition();
            var simConfig = JsonConfigLoader.Load(
                SimulationConfig.CreateDefault(),
                Path.Combine(biDirPath!, "simulation.json"));
            var projectConfig = JsonConfigLoader.Load(
                ProjectConfigDto.FromProjectConfig(definition.CreateDefaults()),
                Path.Combine(biDirPath!, ProjectPaths.ManifestFileName)).ToProjectConfig();

            var context = new ProjectContext("BiDirPipe", biDirPath, null, simConfig, projectConfig);

            // --check must pass (exit code 0 -> true) on BiDirPipe
            bool checkOk = WorkflowCommand.CheckProject(definition, context, explicitWorkflowPath: null);
            Assert.True(checkOk);

            // Load BiDirPipe workflow.json & build graph manifest
            Assert.True(WorkflowCommand.TryLoadWorkflow(context, null, out WorkflowConfig? workflow, out _));
            Assert.NotNull(workflow);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow!, context, definition, SolverStageFactory.Default);
            Assert.True(validation.IsValid);

            WorkflowGraphManifest manifest = WorkflowGraphExporter.BuildManifest(workflow!, context, validation);
            Assert.Equal(2, manifest.Nodes.Count);
            Assert.Single(manifest.Edges);
            Assert.Equal(2, manifest.Nodes[0].Stages.Count); // CfdForward + CfdReverse

            // ASCII rendering
            string ascii = WorkflowGraphExporter.RenderAscii(manifest);
            Assert.Contains("bidir_opt", ascii);
            Assert.Contains("pick_best", ascii);
            Assert.Contains("CfdForward", ascii);
            Assert.Contains("CfdReverse", ascii);

            // Mermaid rendering with stage subgraph
            string mermaid = WorkflowGraphExporter.RenderMermaid(manifest);
            Assert.Contains("flowchart LR", mermaid);
            Assert.Contains("subgraph bidir_opt", mermaid);
            Assert.Contains("CfdForward", mermaid);
            Assert.Contains("CfdReverse", mermaid);
            Assert.Contains("bidir_opt -->", mermaid);

            // JSON rendering & workflow-graph.json file export
            string json = WorkflowGraphExporter.RenderJson(manifest);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                Assert.Equal("BiDirPipe", doc.RootElement.GetProperty("ProjectName").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("Nodes").GetArrayLength());
            }

            string graphFile = Path.Combine(_tempRoot, WorkflowGraphManifest.DefaultFileName);
            WorkflowGraphExporter.WriteGraphFile(graphFile, manifest);
            Assert.True(File.Exists(graphFile));

            // Invalid workflow must fail --check (return false -> exit code 1)
            string invalidWorkflowPath = Path.Combine(_tempRoot, "invalid_workflow.json");
            File.WriteAllText(invalidWorkflowPath, """
                {
                  "WorkflowName": "Broken",
                  "Steps": [
                    { "Id": "a", "Type": "Select", "InputStep": "b" },
                    { "Id": "b", "Type": "Select", "InputStep": "a" }
                  ]
                }
                """);
            bool invalidCheck = WorkflowCommand.CheckProject(definition, context, invalidWorkflowPath);
            Assert.False(invalidCheck);

            // BiDirPipeFitness GetRequiredMetrics stage awareness -- called through the interface, as the CLI does
            // (Phase 5.1: before re-declaring IFitnessCalculator the default interface method silently won)
            IFitnessCalculator fitness = new BiDirPipeFitness(projectConfig);
            Assert.Equal(
                new[] { "CfdForward_PressureDrop", "CfdReverse_PressureDrop" },
                fitness.GetRequiredMetrics(new[] { "CfdForward", "CfdReverse" }));
            Assert.Equal(
                new[] { "CfdForward_PressureDrop" },
                fitness.GetRequiredMetrics(new[] { "CfdForward" }));
        }

        // ===================================================================
        // Test Helpers & Fast Mocks
        // ===================================================================

        private string SubDir(string name)
        {
            string path = Path.Combine(_tempRoot, name);
            Directory.CreateDirectory(path);
            return path;
        }

        private static WorkflowController CreateController(
            string workDir,
            IGeometryGenerator geometry,
            SolverStage[] stages,
            SimulationConfig? simConfig = null,
            IFitnessCalculator? fitness = null)
        {
            simConfig ??= SimulationConfig.CreateDefault();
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
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["X"] = (0.1f, 5.0f) }
            };

            var simContext = new SimulationContext(simConfig, project, workDir);
            simContext.EnsureDirectories();

            fitness ??= new PassthroughFitnessCalculator();
            var validator = new NoOpValidator();
            var optimizer = new SimpleTestOptimizer(fitness);
            return new WorkflowController(geometry, stages, validator, optimizer, simContext);
        }

        private static ProjectContext CreateFastContext(string name, int maxIterations, int variantsPerIteration)
        {
            var simConfig = SimulationConfig.CreateDefault();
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

            return new ProjectContext(name, null, null, simConfig, project);
        }

        private static CandidateRecord MakeCandidate(string id, float fitness, bool feasible, float dp, float mass)
        {
            return new CandidateRecord
            {
                CandidateId = id,
                Iteration = 1,
                Variant = int.Parse(id.Substring(1)),
                Fitness = fitness,
                Feasible = feasible,
                Metrics = new Dictionary<string, float> { ["PressureDrop"] = dp, ["Mass"] = mass },
                Objectives = new List<ObjectiveValue>
                {
                    new("PressureDrop", dp, OptimizationDirection.Minimize),
                    new("Mass", mass, OptimizationDirection.Minimize)
                }
            };
        }

        // ===================================================================
        // 13. Post-Review Regression Tests (Schema Validation, No-Mutation, Seeded SurfacePatches, Intra-Step Resume)
        // ===================================================================

        [Fact]
        public void TryLoadWorkflow_Rejects_Typo_Keys_Via_ConfigSchema()
        {
            string projDir = Path.Combine(_tempRoot, "typo_wf_proj");
            Directory.CreateDirectory(projDir);
            string wfPath = Path.Combine(projDir, "workflow.json");
            File.WriteAllText(wfPath, """
            {
              "WorkflowName": "TypoTest",
              "Steps": [
                {
                  "Id": "pick",
                  "Type": "Select",
                  "InputStep": "opt",
                  "PauseForAproval": true
                }
              ]
            }
            """);

            var context = new ProjectContext("TypoTest", projDir, null, SimulationConfig.CreateDefault(), new ProjectConfig());

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
                () => WorkflowCommand.TryLoadWorkflow(context, wfPath, out _, out _));

            Assert.Contains("PauseForAproval", ex.Message);
            Assert.Contains("PauseForApproval", ex.Message);
        }

        [Fact]
        public void BuildStepProjectContext_Does_Not_Mutate_BaseContext_And_Updates_Loaded_Simulation()
        {
            var baseSim = SimulationConfig.CreateDefault();
            baseSim.Stages = new List<StageConfigDto>
            {
                new() { Id = "BaseStage", Solver = "OpenFoam" }
            };
            var baseContext = new ProjectContext("CloneTest", null, null, baseSim, new ProjectConfig());
            baseContext.Loaded.Add(new LoadedConfiguration("simulation.json", baseSim, new ConfigLoadReport()));

            var step = new WorkflowStepConfig
            {
                Id = "step_custom",
                Type = WorkflowStepType.Evaluate,
                Stages = new List<StageConfigDto>
                {
                    new() { Id = "StepStageA", Solver = "OpenFoam" },
                    new() { Id = "StepStageB", Solver = "OpenFoam" }
                }
            };

            ProjectContext stepContext = WorkflowCommand.CliWorkflowControllerFactory.BuildStepProjectContext(baseContext, step);

            // Base context must remain untouched
            Assert.Single(baseContext.Simulation.Stages!);
            Assert.Equal("BaseStage", baseContext.Simulation.Stages![0].Id);
            Assert.NotSame(baseContext.Simulation, stepContext.Simulation);

            // Step context must reflect step stages both in Simulation and in Loaded["simulation.json"]
            Assert.Equal(2, stepContext.Simulation.Stages!.Count);
            LoadedConfiguration simLoaded = Assert.Single(stepContext.Loaded, l => l.Name == "simulation.json");
            Assert.Same(stepContext.Simulation, simLoaded.Value);
        }

        [Fact]
        public void EvaluateVariant_With_SeededArtifacts_Preserves_SurfacePatches_In_MeshRequest()
        {
            string workDir = Path.Combine(_tempRoot, "seeded_patches");
            Directory.CreateDirectory(workDir);
            string primaryStl = Path.Combine(workDir, "primary.stl");
            string inletStl = Path.Combine(workDir, "inlet.stl");
            string outletStl = Path.Combine(workDir, "outlet.stl");
            string wallStl = Path.Combine(workDir, "wall.stl");
            File.WriteAllText(primaryStl, "solid p\nendsolid p\n");
            File.WriteAllText(inletStl, "solid i\nendsolid i\n");
            File.WriteAllText(outletStl, "solid o\nendsolid o\n");
            File.WriteAllText(wallStl, "solid w\nendsolid w\n");

            var mesher = new StubMesher("seeded.mesh", meshCells: 1000f);
            var solver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 12.5f });
            var stage = new SolverStage(mesher, solver) { Id = "EvalCfd" };

            var simConfig = SimulationConfig.CreateDefault();
            var projConfig = new ProjectConfig { ProjectName = "SeededPatchesTest", BaseParameters = new Dictionary<string, float> { ["X"] = 1.0f } };
            var simContext = new SimulationContext(simConfig, projConfig, workDir);
            simContext.EnsureDirectories();

            // Geometry generator throws if invoked — proving allStageGeometriesSeeded skipped it.
            var throwingGeo = new FakeWorkflowProject("SeededPatchesTest");
            var fitness = new PassthroughFitnessCalculator();
            var controller = new WorkflowController(
                new ThrowingGeometryGenerator(),
                new[] { stage },
                new NoOpValidator(),
                new SimpleTestOptimizer(fitness),
                simContext);

            var seedArtifacts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [OutputConventions.PrimaryGeometryArtifactKey] = primaryStl,
                ["geometry.fluid"] = primaryStl,
                ["Patch_inlet"] = inletStl,
                ["Patch_outlet"] = outletStl,
                ["Patch_wall"] = wallStl
            };

            ModelRecord rec = controller.EvaluateVariant(
                new Dictionary<string, float> { ["X"] = 1.0f },
                iteration: 1,
                variant: 1,
                evaluateFitness: true,
                seedArtifacts: seedArtifacts);

            Assert.False(rec.SimulationFailed);
            Assert.NotNull(mesher.LastRequest);
            Assert.NotNull(mesher.LastRequest!.Geometry);
            Assert.True(mesher.LastRequest.Geometry!.HasSurfacePatches);
            Assert.Equal(inletStl, mesher.LastRequest.Geometry.SurfacePatches["inlet"]);
            Assert.Equal(outletStl, mesher.LastRequest.Geometry.SurfacePatches["outlet"]);
            Assert.Equal(wallStl, mesher.LastRequest.Geometry.SurfacePatches["wall"]);
            Assert.Equal(primaryStl, mesher.LastRequest.Geometry.NamedGeometries["geometry.fluid"]);
        }

        [Fact]
        public void CliWorkflowControllerFactory_Creates_And_Resumes_IntraStep_RunJournal()
        {
            string stepDir = Path.Combine(_tempRoot, "intra_step_resume");
            Directory.CreateDirectory(stepDir);

            var simConfig = SimulationConfig.CreateDefault();
            simConfig.MaxIterations = 1;
            simConfig.VariantsPerIteration = 1;
            simConfig.RandomSeed = 42;
            simConfig.BouncerEnabled = false;
            simConfig.ChampionVerification.Mode = "Off";

            var projConfig = new ProjectConfig
            {
                ProjectName = "ResumeStepTest",
                BaseParameters = new Dictionary<string, float> { ["X"] = 1.0f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["X"] = (0.5f, 2.0f) }
            };
            var baseContext = new ProjectContext("ResumeStepTest", null, null, simConfig, projConfig);
            baseContext.Loaded.Add(new LoadedConfiguration("simulation.json", simConfig, new ConfigLoadReport()));

            var mesher = new StubMesher("resume.mesh", meshCells: 500f);
            var solver = new StubSolver(new Dictionary<string, float> { ["PressureDrop"] = 9.0f });
            var fakeProject = new StubStagesWorkflowProject(stepDir, new[] { new SolverStage(mesher, solver) });
            var step = new WorkflowStepConfig { Id = "opt_step", Type = WorkflowStepType.Optimize };
            var factory = new WorkflowCommand.CliWorkflowControllerFactory(SolverStageFactory.Default);
            var pins = new ArtifactPinRegistry();

            // Run 1 (fresh, simulated mid-step abort: do NOT call journal.MarkCompleted())
            WorkflowControllerSession session1 = factory.CreateForStep(
                fakeProject, baseContext, step, stepDir, pins, resume: false);
            Assert.NotNull(session1.Journal);

            ModelRecord rec1 = session1.Controller.RunPipeline(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);
            Assert.False(session1.Controller.LastCallWasReplayed);
            Assert.Equal(1, solver.CallCount);
            Assert.True(File.Exists(Path.Combine(stepDir, RunJournal.DirectoryName, RunJournal.FileName)));

            // Run 2 (resume: true) must replay the previously recorded variant from the step's RunJournal
            WorkflowControllerSession session2 = factory.CreateForStep(
                fakeProject, baseContext, step, stepDir, pins, resume: true);
            Assert.NotNull(session2.Journal);

            ModelRecord rec2 = session2.Controller.RunPipeline(new Dictionary<string, float> { ["X"] = 1.0f }, 1, 1);
            Assert.True(session2.Controller.LastCallWasReplayed);
            Assert.Equal(1, solver.CallCount); // solver NOT re-executed
            Assert.Equal(rec1.PassiveParameters["PressureDrop"], rec2.PassiveParameters["PressureDrop"]);
        }

        private sealed class ThrowingGeometryGenerator : IGeometryGenerator
        {
            public GeometryResult GenerateAndExport(
                int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
                => throw new InvalidOperationException("GeometryGenerator should not be called when all stage geometries are seeded.");
        }

        private sealed class StubStagesWorkflowProject : IProjectDefinition
        {
            private readonly string _workDir;
            private readonly SolverStage[] _stages;

            public StubStagesWorkflowProject(string workDir, SolverStage[] stages)
            {
                _workDir = workDir;
                _stages = stages;
            }

            public string Name => "ResumeStepTest";
            public IGeometryKernel CreateKernel() => new DirectGeometryKernel();
            public IGeometryGenerator CreateGeometry(ProjectContext context) => new StubGeometryGenerator(_workDir);
            public IFitnessCalculator CreateFitness(ProjectContext context) => new PassthroughFitnessCalculator();
            public SolverStage[] CreateStages(ProjectContext context) => _stages;
        }

        private static string WriteMinimalStl(string path, string solidName, Vector3 normal, float xOffset)
        {
            string content =
                $"solid {solidName}\n" +
                $"  facet normal {normal.X} {normal.Y} {normal.Z}\n" +
                $"    outer loop\n" +
                $"      vertex {xOffset} 0 0\n" +
                $"      vertex {xOffset} 10 0\n" +
                $"      vertex {xOffset} 0 10\n" +
                $"    endloop\n" +
                $"  endfacet\n" +
                $"endsolid {solidName}\n";
            File.WriteAllText(path, content);
            return path;
        }

        private sealed class StubGeometryGenerator : IGeometryGenerator
        {
            private readonly string _workDir;
            private readonly Dictionary<string, string>? _namedGeometries;
            private readonly List<BoundaryZoneSpec>? _boundaryZones;

            public StubGeometryGenerator(
                string workDir,
                Dictionary<string, string>? namedGeometries = null,
                List<BoundaryZoneSpec>? boundaryZones = null)
            {
                _workDir = workDir;
                _namedGeometries = namedGeometries;
                _boundaryZones = boundaryZones;
            }

            public GeometryResult GenerateAndExport(
                int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
            {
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

                if (_boundaryZones != null)
                    result.BoundaryZones.AddRange(_boundaryZones);

                return result;
            }
        }

        private sealed class StubMesher : IMeshGenerator, IMeshMetricsSource
        {
            private readonly string _meshFileName;
            private readonly Dictionary<string, float> _metrics = new();

            public StubMesher(string meshFileName, float? meshCells = null)
            {
                _meshFileName = meshFileName;
                if (meshCells.HasValue)
                    _metrics["MeshCells"] = meshCells.Value;
            }

            public int CallCount { get; private set; }
            public MeshRequest? LastRequest { get; private set; }
            public IReadOnlyDictionary<string, float> LastMeshMetrics => _metrics;

            public string GenerateMesh(MeshRequest request)
            {
                CallCount++;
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

            public StubSolver(Dictionary<string, float> metrics, string name = "StubSolver")
            {
                _metrics = metrics;
                Name = name;
            }

            public string Name { get; }
            public int CallCount { get; private set; }
            public string? LastMeshPath { get; private set; }
            public SimulationConfig? LastConfig { get; private set; }

            public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory)
            {
                CallCount++;
                LastMeshPath = meshPath;
                LastConfig = config;
                foreach (var kvp in _metrics)
                    record.PassiveParameters[kvp.Key] = kvp.Value;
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
                var fitness = new PassthroughFitnessCalculator();
                var simContext = new SimulationContext(baseContext.Simulation, baseContext.Project, stepWorkingDirectory);
                simContext.EnsureDirectories();
                var controller = new WorkflowController(
                    geo, stages, new NoOpValidator(), new SimpleTestOptimizer(fitness), simContext)
                {
                    PinRegistry = pinRegistry
                };
                return new WorkflowControllerSession(controller, simContext, baseContext);
            }
        }

        private sealed class StubShellTransformer : IVariantTransformer
        {
            public string Name => "ShellWrap";
            public IReadOnlyCollection<string> ProducedArtifacts => new[] { "geometry.shell" };

            public CandidateRecord Transform(CandidateRecord input, TransformContext context)
            {
                string shellPath = Path.Combine(context.StepWorkingDirectory, $"{input.CandidateId}_shell.stl");
                File.WriteAllText(shellPath, "solid shell\nendsolid shell\n");
                input.Artifacts["geometry.shell"] = shellPath;
                input.Metadata["ParentCandidateId"] = input.CandidateId;
                return input;
            }
        }

        private sealed class StubTopologyOptimizer : ITopologyOptimizer
        {
            public string BackendName => "MockTopOpt";
            public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { "geometry.shell" };
            public IReadOnlyCollection<string> ProducedArtifacts => new[] { "geometry.topopt" };

            public CandidateRecord Optimize(TopologyOptimizationRequest request)
            {
                string topOptPath = Path.Combine(request.StepWorkingDirectory, $"{request.Candidate.CandidateId}_topopt.stl");
                File.WriteAllText(topOptPath, "solid topopt\nendsolid topopt\n");
                request.Candidate.Artifacts["geometry.topopt"] = topOptPath;
                request.Candidate.Metrics["TopOptMassFraction"] = request.Step.TargetVolumeFraction;
                return request.Candidate;
            }
        }

        private sealed class SpyArtifactCompactor : ISolverArtifactCompactor
        {
            public SpyArtifactCompactor(string artifactKey) => ArtifactKey = artifactKey;
            public string ArtifactKey { get; }
            public List<string> CompactedPaths { get; } = new();

            public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
            {
                string path = record.Artifacts.TryGetValue(ArtifactKey, out string? p) ? p : record.MeshPath;
                CompactedPaths.Add(Path.GetFullPath(path));
                return new CompactionResult(true, ArtifactKey, 128, $"Compacted {Path.GetFileName(path)}");
            }
        }
    }
}
