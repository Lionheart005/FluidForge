using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Solvers.Fem;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Offline unit tests for <see cref="VoxelSimpTopologyOptimizer"/> (native C# grower, WP 7.5-FEM.2c),
    /// <see cref="SimpReconstructionTransformer"/>, <see cref="WorkflowRegistryFactory"/>,
    /// and <see cref="WorkflowValidator"/> integration.
    /// </summary>
    [Collection("NativeGrower")]
    public sealed class TopologyOptimizationTests : TempDirectoryTest
    {
        private sealed class StubDomainPrepTransformer : IVariantTransformer
        {
            public string Name => "DomainPrepStub";
            public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { OutputConventions.PrimaryGeometryArtifactKey };
            public IReadOnlyCollection<string> ProducedArtifacts => new[]
            {
                VoxelSimpTopologyOptimizer.DesignEnvelopeArtifactKey,
                "geometry.non_design",
                "geometry.fluid_void",
                OutputConventions.ZonesManifestArtifactKey
            };

            public CandidateRecord Transform(CandidateRecord input, TransformContext context) => input;
        }

        [Fact]
        public void VoxelSimpTopologyOptimizer_Runs_Native_Grower_And_Produces_Field_Vti_And_PrintSheet()
        {
            string projectDir = Sub("project");
            string solversDir = Path.Combine(projectDir, "solvers");
            Directory.CreateDirectory(solversDir);
            File.WriteAllText(
                Path.Combine(solversDir, "fem_custom.json"),
                """
                {
                  "Material": { "Preset": "PLA_FDM_XY" },
                  "BoundaryConditions": [
                    { "Zone": "mount", "Type": "Fixed" },
                    { "Zone": "load", "Type": "TotalForce", "ForceN": [0.0, 0.0, -50.0] }
                  ]
                }
                """);

            var projectContext = new ProjectContext(
                "TopOptUnit",
                projectDir,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "TopOptUnit" });

            string workDir = Sub("step_topopt");
            string designStl = Path.Combine(workDir, "design.stl");
            string zonesPath = Path.Combine(workDir, "zones.json");
            StlWriter.WriteBinary(designStl, BuildBoxTriangles(0f, 16f, 0f, 6f, 0f, 8f));
            File.WriteAllText(zonesPath, JsonSerializer.Serialize(new
            {
                boundaryZones = new object[]
                {
                    new { name = "mount", role = "Mount", shape = "Plane", origin = new[] { 0f, 3f, 4f }, axis = new[] { 1f, 0f, 0f }, lengthMm = 0.5f },
                    new { name = "load", role = "Load", shape = "Plane", origin = new[] { 16f, 3f, 4f }, axis = new[] { 1f, 0f, 0f }, lengthMm = 0.5f }
                }
            }));

            var optimizer = new VoxelSimpTopologyOptimizer();
            Assert.Equal("VoxelSimpLangelaar", optimizer.BackendName);
            Assert.True(optimizer.CheckAvailable(projectContext, out string details));
            Assert.Contains("Native", details, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("geometry.design_envelope", optimizer.RequiredInputArtifacts);
            Assert.Contains(VoxelDensityField.ArtifactKey, optimizer.ProducedArtifacts);
            Assert.Contains("field.topopt.density", optimizer.ProducedArtifacts);
            Assert.Contains(PrintSheet.ArtifactKey, optimizer.ProducedArtifacts);

            var candidate = new CandidateRecord
            {
                CandidateId = "Gen1_Var2",
                Metrics = { ["Upstream_PressureDrop"] = 145.5f },
                Artifacts =
                {
                    ["geometry.design_envelope"] = designStl,
                    [OutputConventions.ZonesManifestArtifactKey] = zonesPath,
                    ["custom.note"] = "/tmp/keep.txt"
                }
            };

            var step = new WorkflowStepConfig
            {
                Id = "topopt",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = "VoxelSimpLangelaar",
                LoadCaseRef = "fem_custom",
                MaxOverhangDeg = 45.0f,
                BuildDirection = new[] { 0f, 0f, 1f },
                Options = new JsonObject
                {
                    ["Process"] = "FDM",
                    ["LineWidthMm"] = 0.42,
                    ["MinThicknessMm"] = 2.0,
                    ["VoxelSizeMm"] = 1.0,
                    ["MaxIterations"] = 6,
                    ["MaxDegreeOfParallelism"] = 2
                }
            };

            CandidateRecord result = optimizer.Optimize(new TopologyOptimizationRequest(candidate, step, workDir, projectContext));

            // Artifacts & upstream preservation
            Assert.True(File.Exists(result.Artifacts[VoxelDensityField.ArtifactKey]));
            Assert.True(File.Exists(result.Artifacts["field.topopt.density"]));
            Assert.True(File.Exists(result.Artifacts[PrintSheet.ArtifactKey]));
            Assert.Equal(zonesPath, result.Artifacts[OutputConventions.ZonesManifestArtifactKey]);
            Assert.Equal("/tmp/keep.txt", result.Artifacts["custom.note"]);

            // Metrics & LeastMaterial mode
            Assert.Equal(145.5f, result.Metrics["Upstream_PressureDrop"], 3);
            Assert.True(result.Metrics["TopoOpt_Iterations"] >= 1f);
            Assert.True(result.Metrics["TopoOpt_ComplianceNmm"] > 0f);
            Assert.True(result.Metrics["TopoOpt_StrainEnergyJ"] > 0f);
            Assert.True(result.Metrics["TopoOpt_ActiveVoxels"] > 0f);
            Assert.True(result.Metrics["TopoOpt_FreeDesignVoxels"] > 0f);
            Assert.True(result.Metrics["TopoOpt_EquilibriumError"] <= 1e-3f);
            Assert.True(result.Metrics.ContainsKey("TopoOpt_DroppedPivots"));
            Assert.True(result.Metrics.ContainsKey("TopoOpt_MinimumThicknessGoverns"));
            Assert.Equal(0f, result.Metrics["TopoOpt_FormulationMode"]); // LeastMaterial

            // PrintSheet contents
            PrintSheet sheet = PrintSheet.Read(result.Artifacts[PrintSheet.ArtifactKey]);
            Assert.Equal("PLA_FDM_XY", sheet.Material);
            Assert.Equal(100.0, sheet.InfillPercent);
            Assert.True(sheet.LayerModelActive);
            Assert.Equal("FDM", sheet.Process);
            Assert.Equal(2.0, sheet.MinMemberThicknessMm!.Value, 4);
            Assert.Equal(PrintSheet.ThicknessSourceUserOverride, sheet.MinThicknessSource);
            Assert.Equal(45.0, sheet.OverhangRuleDeg);
            Assert.Equal(5.0, sheet.BridgeLengthMm);
            Assert.Contains("PLA_FDM_XY", sheet.AssumptionsSummary);
            Assert.Contains("100 % infill", sheet.AssumptionsSummary);

            // Density field round-trip matches grid
            VoxelDensityField field = VoxelDensityField.Read(result.Artifacts[VoxelDensityField.ArtifactKey]);
            Assert.Equal(16, field.Nx);
            Assert.Equal(6, field.Ny);
            Assert.Equal(8, field.Nz);
            Assert.Equal(1.0, field.VoxelSizeMm, 6);
        }

        [Fact]
        public void VoxelSimpTopologyOptimizer_Falls_Back_To_PrimaryGeometry_And_Distinguishes_FormulationModes()
        {
            var projectContext = new ProjectContext(
                "TopOptFallback",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "TopOptFallback" });

            string workDir = Sub("fallback");
            string primaryStl = Path.Combine(workDir, "primary.stl");
            string zonesPath = Path.Combine(workDir, "zones.json");
            StlWriter.WriteBinary(primaryStl, BuildBoxTriangles(0f, 12f, 0f, 4f, 0f, 6f));
            File.WriteAllText(zonesPath, JsonSerializer.Serialize(new
            {
                boundaryZones = new object[]
                {
                    new { name = "mount", role = "Mount", shape = "Plane", origin = new[] { 0f, 2f, 3f }, axis = new[] { 1f, 0f, 0f }, lengthMm = 0.5f },
                    new { name = "load", role = "Load", shape = "Plane", origin = new[] { 12f, 2f, 3f }, axis = new[] { 1f, 0f, 0f }, lengthMm = 0.5f }
                }
            }));

            var femOptions = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "mount", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "load", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -50.0 } }
                }
            };
            var optimizer = new VoxelSimpTopologyOptimizer(femOptions);

            var stepFixed = new WorkflowStepConfig
            {
                Id = "topopt",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = "NativeAmGrower",
                TargetVolumeFraction = 0.5f,
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 1.0,
                    ["FilterRadiusMm"] = 1.5,
                    ["MaxIterations"] = 3,
                    ["MaxDegreeOfParallelism"] = 2
                }
            };
            var stepLeast = new WorkflowStepConfig
            {
                Id = "topopt",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = "NativeAmGrower",
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 1.0,
                    ["FilterRadiusMm"] = 1.5,
                    ["MaxIterations"] = 3,
                    ["MaxDegreeOfParallelism"] = 2
                }
            };

            // Step config fingerprints must cleanly distinguish LeastMaterial vs FixedVolume
            Assert.NotEqual(
                WorkflowOrchestrator.ComputeStepConfigHash(stepLeast, projectContext),
                WorkflowOrchestrator.ComputeStepConfigHash(stepFixed, projectContext));

            // Fallback to geometry.primary + FixedVolume mode
            var candPrimary = new CandidateRecord
            {
                CandidateId = "C1",
                Artifacts =
                {
                    [OutputConventions.PrimaryGeometryArtifactKey] = primaryStl,
                    [OutputConventions.ZonesManifestArtifactKey] = zonesPath
                }
            };
            CandidateRecord res = optimizer.Optimize(new TopologyOptimizationRequest(candPrimary, stepFixed, Sub("run_fixed"), projectContext));
            Assert.True(File.Exists(res.Artifacts[VoxelDensityField.ArtifactKey]));
            Assert.Equal(1f, res.Metrics["TopoOpt_FormulationMode"]); // FixedVolume

            // Missing geometry -> throws
            var candEmpty = new CandidateRecord { CandidateId = "C2" };
            Assert.Throws<InvalidOperationException>(() =>
                optimizer.Optimize(new TopologyOptimizationRequest(candEmpty, stepFixed, Sub("run_empty"), projectContext)));
        }

        [Fact]
        public void WorkflowRegistryFactory_And_WorkflowValidator_Validate_Full_TopOpt_Pipeline()
        {
            VariantTransformerRegistry transformers = WorkflowRegistryFactory.CreateDefaultTransformers();
            TopologyOptimizerRegistry topOpts = WorkflowRegistryFactory.CreateDefaultTopologyOptimizers();

            Assert.True(transformers.CanResolve("PicoGkSimpReconstruct"));
            Assert.True(topOpts.CanResolve("VoxelSimpLangelaar"));
            Assert.True(topOpts.CanResolve("NativeAmGrower"));

            transformers.Register(new StubDomainPrepTransformer());

            var projectContext = new ProjectContext(
                "FullTopOptPipeline",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "FullTopOptPipeline" });

            var workflow = new WorkflowConfig
            {
                WorkflowName = "CFD_To_TopOpt_To_FEM",
                Steps = new List<WorkflowStepConfig>
                {
                    new()
                    {
                        Id = "cfd_opt",
                        Type = WorkflowStepType.Optimize,
                        Stages = new List<StageConfigDto>
                        {
                            new() { Id = "cfd", Solver = "OpenFoam" }
                        }
                    },
                    new()
                    {
                        Id = "select_best",
                        Type = WorkflowStepType.Select,
                        InputStep = "cfd_opt",
                        Strategy = "TopK",
                        Count = 2
                    },
                    new()
                    {
                        Id = "prep_domain",
                        Type = WorkflowStepType.Transform,
                        InputStep = "select_best",
                        Transformer = "DomainPrepStub"
                    },
                    new()
                    {
                        Id = "simp_opt",
                        Type = WorkflowStepType.TopologyOptimize,
                        InputStep = "prep_domain",
                        Backend = "VoxelSimpLangelaar",
                        MaxOverhangDeg = 45.0f,
                        NonDesignArtifact = "geometry.non_design",
                        FluidVoidArtifact = "geometry.fluid_void"
                    },
                    new()
                    {
                        Id = "reconstruct",
                        Type = WorkflowStepType.Transform,
                        InputStep = "simp_opt",
                        Transformer = "PicoGkSimpReconstruct"
                    },
                    new()
                    {
                        Id = "fem_validate",
                        Type = WorkflowStepType.Evaluate,
                        InputStep = "reconstruct",
                        Stages = new List<StageConfigDto>
                        {
                            new()
                            {
                                Id = "fem",
                                Solver = "CalculiX",
                                InputGeometry = "geometry.solid"
                            }
                        }
                    }
                }
            };

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow,
                projectContext,
                projectDefinition: null,
                solverStageFactory: SolverStageFactory.Default,
                transformerRegistry: transformers,
                topologyOptimizerRegistry: topOpts);

            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.Empty(validation.Errors);
            Assert.DoesNotContain(validation.Warnings, w => w.Code == "WF_UNPRODUCED_ARTIFACT");
            Assert.Equal(6, validation.TopologicalOrder.Count);
        }

        private static List<StlTriangle> BuildBoxTriangles(float x0, float x1, float y0, float y1, float z0, float z1)
        {
            var p000 = new Vector3(x0, y0, z0);
            var p100 = new Vector3(x1, y0, z0);
            var p110 = new Vector3(x1, y1, z0);
            var p010 = new Vector3(x0, y1, z0);
            var p001 = new Vector3(x0, y0, z1);
            var p101 = new Vector3(x1, y0, z1);
            var p111 = new Vector3(x1, y1, z1);
            var p011 = new Vector3(x0, y1, z1);

            return new List<StlTriangle>
            {
                new(p000, p010, p110), new(p000, p110, p100),
                new(p001, p101, p111), new(p001, p111, p011),
                new(p000, p100, p101), new(p000, p101, p001),
                new(p010, p011, p111), new(p010, p111, p110),
                new(p000, p001, p011), new(p000, p011, p010),
                new(p100, p110, p111), new(p100, p111, p101)
            };
        }
    }

    /// <summary>
    /// End-to-End Live Benchmark (run in WSL with <c>xvfb-run -a</c>, <c>gmsh</c>, and <c>ccx</c>):
    /// 3D Cantilever Bridge with NonDesign load/support pads and internal FluidVoid channel ->
    /// <see cref="VoxelSimpTopologyOptimizer"/> (native C# grower, Overhang Filter OFF vs ON) ->
    /// <see cref="SimpReconstructionTransformer"/> (<c>PicoGkSimpReconstruct</c> via <c>IImplicit</c> + <c>FloatingStartDetector == 0</c>) ->
    /// <see cref="GmshFemMesher"/> + <see cref="CalculixSolver"/> (<c>C3D10</c>).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    [Trait("Category", "FemIntegration")]
    public sealed class TopologyOptimizationLiveBenchmarkTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public TopologyOptimizationLiveBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        [Trait("Category", "KnownIssue")]
        public void CantileverBridge_5B3_EndToEnd_SimpOffVsOn_PicoGkReconstruct_And_CalculixC3D10()
        {
            string geomDir = Sub("geom");
            string designEnvelopeStl = Path.Combine(geomDir, "design_envelope.stl");
            string nonDesignStl = Path.Combine(geomDir, "non_design.stl");
            string fluidVoidStl = Path.Combine(geomDir, "fluid_void.stl");
            string zonesManifestPath = Path.Combine(geomDir, "zones_manifest.json");

            StlWriter.WriteBinary(designEnvelopeStl, BuildBoxTriangles(0f, 60f, -10f, 10f, 0f, 30f));

            var nonDesignTris = new List<StlTriangle>();
            nonDesignTris.AddRange(BuildBoxTriangles(0f, 6f, -10f, 10f, 0f, 30f));
            nonDesignTris.AddRange(BuildBoxTriangles(54f, 60f, -10f, 10f, 0f, 10f));
            StlWriter.WriteBinary(nonDesignStl, nonDesignTris);

            StlWriter.WriteBinary(fluidVoidStl, BuildDiamondChannelYTriangles(centerX: 28f, centerZ: 12f, halfDiagMm: 4.5f, yMin: -14f, yMax: 14f));

            var boundaryZones = new List<BoundaryZoneSpec>
            {
                new("fixed_root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                    Origin: new Vector3(0f, 0f, 15f), Axis: Vector3.UnitX, LengthMm: 1.5f),
                new("load_tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane,
                    Origin: new Vector3(60f, 0f, 5f), Axis: Vector3.UnitX, LengthMm: 1.5f)
            };

            File.WriteAllText(zonesManifestPath, SerializeZonesManifest(boundaryZones));

            var femOptions = new FemOptions
            {
                ElementOrder = 2,
                TargetElementSizeMm = 3.0,
                SecondOrderLinear = true,
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                GravityMmS2 = null,
                ClampExclusionRadiusMm = 6.0,
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "fixed_root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "load_tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -500.0 } }
                }
            };

            var projectContext = new ProjectContext(
                "CantileverBridge5B3",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "CantileverBridge5B3" });

            var optimizer = new VoxelSimpTopologyOptimizer(femOptionsOverride: femOptions);
            Assert.True(optimizer.CheckAvailable(projectContext, out string envDetails), envDetails);
            _output.WriteLine($"[5B.3 Env] {envDetails}");

            var baseCandidate = new CandidateRecord
            {
                CandidateId = "Bridge_01",
                Artifacts =
                {
                    [VoxelSimpTopologyOptimizer.DesignEnvelopeArtifactKey] = designEnvelopeStl,
                    ["geometry.non_design"] = nonDesignStl,
                    ["geometry.fluid_void"] = fluidVoidStl,
                    [OutputConventions.ZonesManifestArtifactKey] = zonesManifestPath
                }
            };

            const float targetVolFrac = 0.35f;

            var stepOff = new WorkflowStepConfig
            {
                Id = "simp_off",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = VoxelSimpTopologyOptimizer.DefaultBackendName,
                TargetVolumeFraction = targetVolFrac,
                MaxOverhangDeg = 45.0f,
                BuildDirection = new[] { 0f, 0f, 1f },
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 2.0,
                    ["PenaltyExponent"] = 3.0,
                    ["FilterRadiusMm"] = 4.0,
                    ["EnableOverhangFilter"] = false,
                    ["SupportNonDesignOverhangs"] = true,
                    ["MaxIterations"] = 45,
                    ["ConvergenceTol"] = 0.01
                }
            };

            var stepOn = new WorkflowStepConfig
            {
                Id = "simp_on",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = VoxelSimpTopologyOptimizer.DefaultBackendName,
                TargetVolumeFraction = targetVolFrac,
                MaxOverhangDeg = 45.0f,
                BuildDirection = new[] { 0f, 0f, 1f },
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 2.0,
                    ["PenaltyExponent"] = 3.0,
                    ["FilterRadiusMm"] = 4.0,
                    ["EnableOverhangFilter"] = true,
                    ["SupportNonDesignOverhangs"] = true,
                    ["MaxIterations"] = 45,
                    ["ConvergenceTol"] = 0.01
                }
            };

            CandidateRecord resOff = optimizer.Optimize(new TopologyOptimizationRequest(baseCandidate.Clone(), stepOff, Sub("simp_off"), projectContext));
            CandidateRecord resOn = optimizer.Optimize(new TopologyOptimizationRequest(baseCandidate.Clone(), stepOn, Sub("simp_on"), projectContext));

            float vfOff = resOff.Metrics["TopoOpt_VolumeFraction"];
            float vfOn = resOn.Metrics["TopoOpt_VolumeFraction"];
            float ovOff = resOff.Metrics["TopoOpt_OverhangViolationPercent"];
            float ovOn = resOn.Metrics["TopoOpt_OverhangViolationPercent"];
            float compOff = resOff.Metrics["TopoOpt_ComplianceNmm"];
            float compOn = resOn.Metrics["TopoOpt_ComplianceNmm"];

            _output.WriteLine($"[5B.3 Grower OFF] iter={resOff.Metrics["TopoOpt_Iterations"]}, volFrac={vfOff:F4}, compliance={compOff:F4}, overhangViol={ovOff:F2}%, grayness={resOff.Metrics["TopoOpt_GraynessPercent"]:F2}%");
            _output.WriteLine($"[5B.3 Grower ON ] iter={resOn.Metrics["TopoOpt_Iterations"]}, volFrac={vfOn:F4}, compliance={compOn:F4}, overhangViol={ovOn:F2}%, grayness={resOn.Metrics["TopoOpt_GraynessPercent"]:F2}%");

            Assert.True(File.Exists(resOff.Artifacts[VoxelDensityField.ArtifactKey]));
            Assert.True(File.Exists(resOn.Artifacts[VoxelDensityField.ArtifactKey]));
            Assert.True(File.Exists(resOn.Artifacts["field.topopt.density"]));
            Assert.True(File.Exists(resOn.Artifacts[PrintSheet.ArtifactKey]));
            Assert.True(float.IsFinite(compOff) && compOff > 0f);
            Assert.True(float.IsFinite(compOn) && compOn > 0f);
            Assert.True(ovOn < 1.0f, $"Expected OverhangViolationPercent < 1.0% with overhang filter ON, got {ovOn:F2}% (OFF was {ovOff:F2}%).");

            var reconstructor = new SimpReconstructionTransformer();
            var reconstructStep = new WorkflowStepConfig
            {
                Id = "reconstruct",
                Type = WorkflowStepType.Transform,
                Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject
                {
                    ["SmoothMm"] = 0.0,
                    ["PrintBedZ"] = 0.0,
                    ["CutMinZMm"] = 0.0,
                    ["DetectFloatingStarts"] = true,
                    ["FloatingStartMinHeightMm"] = 1.0
                }
            };
            var transformCtx = new TransformContext(projectContext, reconstructStep, Sub("reconstruct"), reconstructStep.Options);

            CandidateRecord? reconstructed = null;
            float fluidCoreOverlapMm3 = float.NaN;

            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 1.0f, () =>
            {
                reconstructed = reconstructor.Transform(resOn.Clone(), transformCtx);

                using Mesh fluidMesh = Mesh.mshFromStlFile(fluidVoidStl);
                using Voxels fluidCore = new(fluidMesh);
                fluidCore.Offset(-1.0f);

                using Mesh solidMesh = Mesh.mshFromStlFile(reconstructed.Artifacts["geometry.solid"]);
                using Voxels solidVox = new(solidMesh);
                using Voxels overlap = fluidCore.voxBoolIntersect(solidVox);
                List<StlTriangle> overlapTris = VascularVoxelBuilderTests.ExtractCleanTriangles(overlap);
                fluidCoreOverlapMm3 = overlapTris.Count > 0 ? MeshMetrics.Measure(overlapTris).Volume : 0f;
            });

            Assert.NotNull(reconstructed);
            string reconstructedStl = reconstructed!.Artifacts["geometry.solid"];
            Assert.True(File.Exists(reconstructedStl));
            float reconVol = reconstructed.Metrics["Reconstructed_VolumeMm3"];
            float floatingStarts = reconstructed.Metrics["Reconstructed_FloatingStarts"];

            _output.WriteLine($"[5B.3 Reconstruct] vol={reconVol:F1} mm3, floatingStarts={floatingStarts}, fluidCoreOverlap={fluidCoreOverlapMm3:F4} mm3");

            Assert.True(reconVol > 1000f, $"Unexpectedly small reconstructed volume: {reconVol:F1} mm3.");
            Assert.Equal(0f, floatingStarts);
            Assert.True(fluidCoreOverlapMm3 <= 0.1f, $"FluidVoid channel was blocked after reconstruction: overlap={fluidCoreOverlapMm3:F3} mm3.");
            Assert.Equal(zonesManifestPath, reconstructed.Artifacts[OutputConventions.ZonesManifestArtifactKey]);

            string femDir = Sub("fem_c3d10");
            var geo = new GeometryResult
            {
                StlPath = reconstructedStl,
                MeshUnit = "mm"
            };
            geo.BoundaryZones.AddRange(boundaryZones);

            var simConfig = SimulationConfig.CreateDefault();
            var mesher = new GmshFemMesher(femOptions);
            var solver = new CalculixSolver(femOptions);

            string meshInp = mesher.GenerateMesh(new MeshRequest(reconstructedStl, 1, 1, simConfig, 1.0f, femDir, Geometry: geo));
            var femRecord = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, femRecord, simConfig, femDir);

            Assert.False(femRecord.SimulationFailed, $"CalculiX C3D10 validation failed: {femRecord.FailureReason}");
            float maxDispMm = femRecord.PassiveParameters["Fem_MaxDisplacementMm"];
            float maxVmMPa = femRecord.PassiveParameters["Fem_MaxVonMisesMPa"];
            float femNodes = mesher.LastMeshMetrics["Fem_Nodes"];
            float femElems = mesher.LastMeshMetrics["Fem_Elements"];

            _output.WriteLine($"[5B.3 CalculiX C3D10] Nodes={femNodes}, Elems={femElems}, MaxDisp={maxDispMm:F5} mm, MaxVonMises={maxVmMPa:F3} MPa");

            Assert.True(femNodes > 0f && femElems > 0f);
            Assert.True(float.IsFinite(maxDispMm) && maxDispMm > 0f && maxDispMm < 50f, $"Invalid displacement: {maxDispMm} mm.");
            Assert.True(float.IsFinite(maxVmMPa) && maxVmMPa > 0f && maxVmMPa < 5000f, $"Invalid von Mises stress: {maxVmMPa} MPa.");
        }

        private static string SerializeZonesManifest(IReadOnlyList<BoundaryZoneSpec> zones)
        {
            var payload = new
            {
                boundaryZones = zones.Select(z => new
                {
                    name = z.Name,
                    role = z.Role.ToString(),
                    shape = z.Shape.ToString(),
                    origin = new[] { z.Origin.X, z.Origin.Y, z.Origin.Z },
                    axis = new[] { z.Axis.X, z.Axis.Y, z.Axis.Z },
                    secondaryAxis = new[] { z.SecondaryAxis.X, z.SecondaryAxis.Y, z.SecondaryAxis.Z },
                    radiusMm = z.RadiusMm,
                    innerRadiusMm = z.InnerRadiusMm,
                    lengthMm = z.LengthMm,
                    sizeMm = new[] { z.SizeMm.X, z.SizeMm.Y, z.SizeMm.Z },
                    patchStlPath = z.PatchStlPath
                })
            };
            return JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });
        }

        private static List<StlTriangle> BuildBoxTriangles(float x0, float x1, float y0, float y1, float z0, float z1)
        {
            var p000 = new Vector3(x0, y0, z0);
            var p100 = new Vector3(x1, y0, z0);
            var p110 = new Vector3(x1, y1, z0);
            var p010 = new Vector3(x0, y1, z0);
            var p001 = new Vector3(x0, y0, z1);
            var p101 = new Vector3(x1, y0, z1);
            var p111 = new Vector3(x1, y1, z1);
            var p011 = new Vector3(x0, y1, z1);

            return new List<StlTriangle>
            {
                new(p000, p010, p110), new(p000, p110, p100),
                new(p001, p101, p111), new(p001, p111, p011),
                new(p000, p100, p101), new(p000, p101, p001),
                new(p010, p011, p111), new(p010, p111, p110),
                new(p000, p001, p011), new(p000, p011, p010),
                new(p100, p110, p111), new(p100, p111, p101)
            };
        }

        private static List<StlTriangle> BuildDiamondChannelYTriangles(
            float centerX,
            float centerZ,
            float halfDiagMm,
            float yMin,
            float yMax)
        {
            var b0 = new Vector3(centerX, yMin, centerZ - halfDiagMm);
            var b1 = new Vector3(centerX + halfDiagMm, yMin, centerZ);
            var b2 = new Vector3(centerX, yMin, centerZ + halfDiagMm);
            var b3 = new Vector3(centerX - halfDiagMm, yMin, centerZ);

            var t0 = new Vector3(centerX, yMax, centerZ - halfDiagMm);
            var t1 = new Vector3(centerX + halfDiagMm, yMax, centerZ);
            var t2 = new Vector3(centerX, yMax, centerZ + halfDiagMm);
            var t3 = new Vector3(centerX - halfDiagMm, yMax, centerZ);

            return new List<StlTriangle>
            {
                new(b0, b1, b2), new(b0, b2, b3),
                new(t0, t2, t1), new(t0, t3, t2),
                new(b0, t0, t1), new(b0, t1, b1),
                new(b1, t1, t2), new(b1, t2, b2),
                new(b2, t2, t3), new(b2, t3, b3),
                new(b3, t3, t0), new(b3, t0, b0)
            };
        }
    }
}
