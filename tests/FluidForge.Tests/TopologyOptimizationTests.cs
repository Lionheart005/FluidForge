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
    /// Offline unit tests for Phase 5b.2/5b.3: <see cref="VoxelSimpTopologyOptimizer"/>,
    /// <see cref="SimpReconstructionTransformer"/>, <see cref="WorkflowRegistryFactory"/>,
    /// and <see cref="WorkflowValidator"/> integration.
    /// </summary>
    public sealed class TopologyOptimizationTests : TempDirectoryTest
    {
        private sealed class FakeTopologyTransport : ITopologyOptimizerTransport
        {
            private readonly Func<VoxelSimpRequest, string, string, int, VoxelSimpResponse> _handler;

            public FakeTopologyTransport(Func<VoxelSimpRequest, string, string, int, VoxelSimpResponse> handler)
            {
                _handler = handler;
            }

            public VoxelSimpRequest? LastRequest { get; private set; }
            public int LastTimeoutSeconds { get; private set; }

            public bool CheckAvailable(ProjectContext projectContext, out string details)
            {
                details = "fake-ok";
                return true;
            }

            public VoxelSimpResponse Run(
                VoxelSimpRequest request,
                ProjectContext projectContext,
                string requestFilePath,
                string responseFilePath,
                int timeoutSeconds)
            {
                LastRequest = request;
                LastTimeoutSeconds = timeoutSeconds;
                return _handler(request, requestFilePath, responseFilePath, timeoutSeconds);
            }
        }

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
        public void VoxelSimpTopologyOptimizer_Builds_RequestPayload_And_Maps_Response_Preserving_Artifacts()
        {
            string projectDir = Sub("project");
            string solversDir = Path.Combine(projectDir, "solvers");
            Directory.CreateDirectory(solversDir);
            File.WriteAllText(
                Path.Combine(solversDir, "fem_custom.json"),
                """
                {
                  "Material": { "Preset": "AlSi10Mg_LPBF_StressRelieved" },
                  "GravityMmS2": [0.0, 0.0, -9810.0],
                  "BoundaryConditions": [
                    { "Zone": "mount", "Type": "Fixed" },
                    { "Zone": "load", "Type": "TotalForce", "ForceN": [0.0, 0.0, -250.0] }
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
            string nonDesignStl = Path.Combine(workDir, "nondesign.stl");
            string fluidStl = Path.Combine(workDir, "fluid.stl");
            string keepOutStl = Path.Combine(workDir, "keepout.stl");
            string zonesPath = Path.Combine(workDir, "zones.json");

            string outStl = Path.Combine(workDir, "simp_raw.stl");
            string outVti = Path.Combine(workDir, "density_field.vti");
            string outNpz = Path.Combine(workDir, "density_field.npz");

            var transport = new FakeTopologyTransport((req, reqPath, respPath, timeout) =>
            {
                string metricsJson = """
                {
                  "TopoOpt_Iterations": 24,
                  "TopoOpt_FinalCompliance": 12.75,
                  "TopoOpt_VolumeFraction": 0.349,
                  "TopoOpt_GraynessPercent": 4.2,
                  "TopoOpt_OverhangViolationPercent": 0.15,
                  "TopoOpt_Converged": true,
                  "TopoOpt_ActiveVoxels": 4200,
                  "TopoOpt_FreeDesignVoxels": 3800
                }
                """;
                var metrics = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(metricsJson);
                return new VoxelSimpResponse
                {
                    Ok = true,
                    RawIsoSurfaceStlPath = outStl,
                    DensityFieldVtiPath = outVti,
                    DensityFieldNpzPath = outNpz,
                    Metrics = metrics
                };
            });

            var optimizer = new VoxelSimpTopologyOptimizer(transport);
            Assert.Equal("VoxelSimpLangelaar", optimizer.BackendName);
            Assert.Contains("geometry.design_envelope", optimizer.RequiredInputArtifacts);
            Assert.Contains("geometry.topopt", optimizer.ProducedArtifacts);
            Assert.Contains("geometry.solid", optimizer.ProducedArtifacts);
            Assert.Contains("field.topopt.density", optimizer.ProducedArtifacts);

            var candidate = new CandidateRecord
            {
                CandidateId = "Gen1_Var2",
                Metrics = { ["Upstream_PressureDrop"] = 145.5f },
                Artifacts =
                {
                    ["geometry.design_envelope"] = designStl,
                    ["geometry.non_design"] = nonDesignStl,
                    ["geometry.fluid_void"] = fluidStl,
                    ["geometry.keep_out"] = keepOutStl,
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
                TargetVolumeFraction = 0.35f,
                MaxOverhangDeg = 42.0f,
                BuildDirection = new[] { 0f, 1f, 0f },
                NonDesignArtifact = "geometry.non_design",
                FluidVoidArtifact = "geometry.fluid_void",
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 1.5,
                    ["PenaltyExponent"] = 3.2,
                    ["FilterRadiusVoxels"] = 1.8,
                    ["EnableOverhangFilter"] = true,
                    ["SupportNonDesignOverhangs"] = false,
                    ["FdmZStiffnessRatio"] = 0.75,
                    ["MaxIterations"] = 45,
                    ["ConvergenceTol"] = 0.005,
                    ["TimeoutSeconds"] = 180
                }
            };

            CandidateRecord result = optimizer.Optimize(new TopologyOptimizationRequest(candidate, step, workDir, projectContext));

            // Verify request payload forwarded to transport
            Assert.NotNull(transport.LastRequest);
            VoxelSimpRequest sent = transport.LastRequest!;
            Assert.Equal(designStl, sent.DesignEnvelopeStl);
            Assert.Equal(nonDesignStl, sent.NonDesignStl);
            Assert.Equal(fluidStl, sent.FluidVoidStl);
            Assert.Equal(keepOutStl, sent.KeepOutStl);
            Assert.Equal(zonesPath, sent.ZonesManifestPath);
            Assert.Equal(180, transport.LastTimeoutSeconds);

            Assert.Equal(1.5, sent.Config.VoxelSizeMm, 6);
            Assert.Equal(0.35, sent.Config.TargetVolumeFraction, 4);
            Assert.Equal(3.2, sent.Config.PenaltyExponent, 6);
            Assert.Equal(1.8, sent.Config.FilterRadiusVoxels!.Value, 6);
            Assert.Equal("Cross5", sent.Config.OverhangStencil);
            Assert.True(sent.Config.PenaltyContinuation);
            Assert.True(sent.Config.EnableOverhangFilter);
            Assert.Equal(42.0, sent.Config.MaxOverhangDeg, 4);
            Assert.Equal(new[] { 0.0, 1.0, 0.0 }, sent.Config.BuildDirection);
            Assert.False(sent.Config.SupportNonDesignOverhangs);
            Assert.Equal(0.75, sent.Config.FdmZStiffnessRatio, 6);
            Assert.Equal(45, sent.Config.MaxIterations);
            Assert.Equal(0.005, sent.Config.ConvergenceTol, 6);

            ResolvedFemMaterial al = MaterialLibrary.Get("AlSi10Mg_LPBF_StressRelieved") is var spec
                ? new ResolvedFemMaterial(spec.Name, FemMaterialModel.IsotropicLinear, spec.YoungsModulusMPa, spec.PoissonsRatio, spec.DensityKgM3, spec.YieldStrengthMPa)
                : throw new InvalidOperationException();
            Assert.Equal(al.YoungsModulusMPa, sent.Fem.YoungsModulusMPa, 4);
            Assert.Equal(al.PoissonsRatio, sent.Fem.PoissonsRatio, 4);
            Assert.Equal(2, sent.Fem.BoundaryConditions.Count);
            Assert.Equal("mount", sent.Fem.BoundaryConditions[0].Zone);
            Assert.Equal("Fixed", sent.Fem.BoundaryConditions[0].Type);
            Assert.Equal("TotalForce", sent.Fem.BoundaryConditions[1].Type);

            // Verify response mapping & upstream preservation
            Assert.Equal(outStl, result.Artifacts["geometry.topopt"]);
            Assert.Equal(outStl, result.Artifacts["geometry.solid"]);
            Assert.Equal(outVti, result.Artifacts["field.topopt.density"]);
            Assert.Equal(outNpz, result.Artifacts["field.topopt.npz"]);
            Assert.Equal(nonDesignStl, result.Artifacts["geometry.non_design"]);
            Assert.Equal(fluidStl, result.Artifacts["geometry.fluid_void"]);
            Assert.Equal(zonesPath, result.Artifacts[OutputConventions.ZonesManifestArtifactKey]);
            Assert.Equal("/tmp/keep.txt", result.Artifacts["custom.note"]);

            Assert.Equal(145.5f, result.Metrics["Upstream_PressureDrop"], 3);
            Assert.Equal(24f, result.Metrics["TopoOpt_Iterations"], 3);
            Assert.Equal(12.75f, result.Metrics["TopoOpt_FinalCompliance"], 3);
            Assert.Equal(0.349f, result.Metrics["TopoOpt_VolumeFraction"], 4);
            Assert.Equal(0.15f, result.Metrics["TopoOpt_OverhangViolationPercent"], 4);
            Assert.Equal(1f, result.Metrics["TopoOpt_Converged"], 3);
        }

        [Fact]
        public void VoxelSimpTopologyOptimizer_Falls_Back_To_PrimaryGeometry_And_Handles_Errors()
        {
            var projectContext = new ProjectContext(
                "TopOptFallback",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "TopOptFallback" });

            string workDir = Sub("fallback");
            string primaryStl = Path.Combine(workDir, "primary.stl");
            string outStl = Path.Combine(workDir, "out.stl");

            var okTransport = new FakeTopologyTransport((_, _, _, _) => new VoxelSimpResponse
            {
                Ok = true,
                RawIsoSurfaceStlPath = outStl
            });
            var optimizer = new VoxelSimpTopologyOptimizer(
                okTransport,
                new FemOptions { Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" } });

            var step = new WorkflowStepConfig
            {
                Id = "topopt",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = "VoxelSimpLangelaar"
            };

            // Fallback to geometry.primary
            var candPrimary = new CandidateRecord
            {
                CandidateId = "C1",
                Artifacts = { [OutputConventions.PrimaryGeometryArtifactKey] = primaryStl }
            };
            CandidateRecord res = optimizer.Optimize(new TopologyOptimizationRequest(candPrimary, step, workDir, projectContext));
            Assert.Equal(primaryStl, okTransport.LastRequest!.DesignEnvelopeStl);
            Assert.Equal(outStl, res.Artifacts["geometry.topopt"]);

            // Missing geometry -> throws
            var candEmpty = new CandidateRecord { CandidateId = "C2" };
            Assert.Throws<InvalidOperationException>(() =>
                optimizer.Optimize(new TopologyOptimizationRequest(candEmpty, step, workDir, projectContext)));

            // Worker error -> throws
            var errTransport = new FakeTopologyTransport((_, _, _, _) => new VoxelSimpResponse
            {
                Ok = false,
                Error = "No free design voxels"
            });
            var errOptimizer = new VoxelSimpTopologyOptimizer(
                errTransport,
                new FemOptions { Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" } });
            var ex = Assert.Throws<InvalidOperationException>(() =>
                errOptimizer.Optimize(new TopologyOptimizationRequest(candPrimary, step, workDir, projectContext)));
            Assert.Contains("No free design voxels", ex.Message);
        }

        [Fact]
        public void WorkflowRegistryFactory_And_WorkflowValidator_Validate_Full_TopOpt_Pipeline()
        {
            VariantTransformerRegistry transformers = WorkflowRegistryFactory.CreateDefaultTransformers();
            TopologyOptimizerRegistry topOpts = WorkflowRegistryFactory.CreateDefaultTopologyOptimizers();

            Assert.True(transformers.CanResolve("PicoGkSimpReconstruct"));
            Assert.True(topOpts.CanResolve("VoxelSimpLangelaar"));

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
                        TargetVolumeFraction = 0.35f,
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
    }

    /// <summary>
    /// Phase 5B.3 End-to-End Live Benchmark (run in WSL with <c>xvfb-run -a</c>, <c>opt-py</c>, <c>gmsh</c>, and <c>ccx</c>):
    /// 3D Cantilever Bridge with NonDesign load/support pads and internal FluidVoid channel ->
    /// <see cref="VoxelSimpTopologyOptimizer"/> (Overhang Filter OFF vs ON) ->
    /// <see cref="SimpReconstructionTransformer"/> (<c>PicoGkSimpReconstruct</c> + <c>FloatingStartDetector == 0</c>) ->
    /// <see cref="GmshFemMesher"/> + <see cref="CalculixSolver"/> (<c>C3D10</c>).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    [Trait("Category", "PythonOpt")]
    [Trait("Category", "FemIntegration")]
    public sealed class TopologyOptimizationLiveBenchmarkTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public TopologyOptimizationLiveBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <remarks>
        /// Known issue (K8, 2026-12-18): the metric was renamed to TopoOpt_ComplianceNmm in Phase 5.1 (fixed here). SIMP and
        /// reconstruction now pass; the CalculiX step stops at the FEM mesh validity gate (14 elements with scaled
        /// Jacobian &lt; 0.01 at the test's fixed TargetElementSizeMm = 3 mm on thin reconstructed struts). The gate is
        /// correct and stays. Documented in docs/known-issues.md.
        /// </remarks>
        [Fact]
        [Trait("Category", "KnownIssue")]
        public void CantileverBridge_5B3_EndToEnd_SimpOffVsOn_PicoGkReconstruct_And_CalculixC3D10()
        {
            // 1. Setup 3D Cantilever Bridge geometry:
            //    DesignEnvelope: X in [0, 60], Y in [-10, 10], Z in [0, 30]
            //    NonDesign:      Fixed root X in [0, 6], Y in [-10, 10], Z in [0, 30]
            //                    Load pad   X in [54, 60], Y in [-10, 10], Z in [0, 10] (starts on build plate Z=0)
            //    FluidVoid:      Internal horizontal channel along Y (diamond/octagonal cross-section, self-supporting 45 deg)
            //                    centered at (X=28, Z=12), radius 3.5 mm, spanning Y in [-14, 14]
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
                ElementOrder = 2, // C3D10
                TargetElementSizeMm = 3.0, // expert absolute override (exploration); the quality gate is not lowered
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
            Assert.True(optimizer.CheckAvailable(projectContext, out string envDetails), $"opt-py Voxel-SIMP worker unavailable: {envDetails}");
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

            // 2. Run SIMP with Overhang Filter OFF vs ON (45 deg)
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
                    ["FilterRadiusVoxels"] = 1.5,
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
                    ["FilterRadiusVoxels"] = 1.5,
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

            _output.WriteLine($"[5B.3 SIMP OFF] iter={resOff.Metrics["TopoOpt_Iterations"]}, volFrac={vfOff:F4}, compliance={compOff:F4}, overhangViol={ovOff:F2}%, grayness={resOff.Metrics["TopoOpt_GraynessPercent"]:F2}%");
            _output.WriteLine($"[5B.3 SIMP ON ] iter={resOn.Metrics["TopoOpt_Iterations"]}, volFrac={vfOn:F4}, compliance={compOn:F4}, overhangViol={ovOn:F2}%, grayness={resOn.Metrics["TopoOpt_GraynessPercent"]:F2}%");

            Assert.True(File.Exists(resOff.Artifacts["geometry.topopt"]));
            Assert.True(File.Exists(resOn.Artifacts["geometry.topopt"]));
            Assert.True(File.Exists(resOn.Artifacts["field.topopt.density"]));
            Assert.InRange(vfOff, targetVolFrac - 0.02f, targetVolFrac + 0.02f);
            Assert.InRange(vfOn, targetVolFrac - 0.02f, targetVolFrac + 0.02f);
            Assert.True(float.IsFinite(compOff) && compOff > 0f);
            Assert.True(float.IsFinite(compOn) && compOn > 0f);
            Assert.True(ovOn < 1.0f, $"Expected OverhangViolationPercent < 1.0% with Langelaar filter ON, got {ovOn:F2}% (OFF was {ovOff:F2}%).");

            // 3. PicoGK Reconstruction (PicoGkSimpReconstruct) + FloatingStartDetector == 0 + FluidVoid protection
            var reconstructor = new SimpReconstructionTransformer();
            var reconstructStep = new WorkflowStepConfig
            {
                Id = "reconstruct",
                Type = WorkflowStepType.Transform,
                Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject
                {
                    ["SmoothMm"] = 0.4,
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

                // Verify hard FluidVoid protection: eroded inner core of FluidVoid must not overlap reconstructed solid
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

            // 4. CalculiX C3D10 Validation FEM on the reconstructed STL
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
                // -Z
                new(p000, p010, p110), new(p000, p110, p100),
                // +Z
                new(p001, p101, p111), new(p001, p111, p011),
                // -Y
                new(p000, p100, p101), new(p000, p101, p001),
                // +Y
                new(p010, p011, p111), new(p010, p111, p110),
                // -X
                new(p000, p001, p011), new(p000, p011, p010),
                // +X
                new(p100, p110, p111), new(p100, p111, p101)
            };
        }

        /// <summary>
        /// Builds a watertight 45-degree diamond prism along Y (self-supporting roof &amp; floor)
        /// used as an internal FluidVoid channel.
        /// </summary>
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

            var tris = new List<StlTriangle>
            {
                // -Y cap (outward normal -Y)
                new(b0, b1, b2), new(b0, b2, b3),
                // +Y cap (outward normal +Y)
                new(t0, t2, t1), new(t0, t3, t2),
                // Side faces
                new(b0, t0, t1), new(b0, t1, b1),
                new(b1, t1, t2), new(b1, t2, b2),
                new(b2, t2, t3), new(b2, t3, b3),
                new(b3, t3, t0), new(b3, t0, b0)
            };
            return tris;
        }
    }
}
