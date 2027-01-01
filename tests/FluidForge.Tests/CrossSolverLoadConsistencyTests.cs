using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 5.1 WP4 / WP 7.5-FEM.2c acceptance: the same zones and loads give the same applied resultant and the same support
    /// reactions in the native C# voxel grower and in CalculiX (Gmsh C3D10). Needs gmsh and ccx.
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class CrossSolverLoadConsistencyTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public CrossSolverLoadConsistencyTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void Pressure_And_TotalForce_Resultants_And_Reactions_Agree_Between_Simp_And_Calculix()
        {
            // 40 x 10 x 10 mm bar: root fixed, 2 MPa on the top face (400 mm^2), 50 N shear at the tip face.
            List<StlTriangle> bar = BenchmarkGeometry.Box(0, 40, 0, 10, 0, 10);
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: new Vector3(0, 5, 5), Axis: Vector3.UnitX, LengthMm: 0.05f),
                new("top", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(20, 5, 10), Axis: Vector3.UnitZ, LengthMm: 0.05f),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(40, 5, 5), Axis: Vector3.UnitX, LengthMm: 0.05f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "top", Type = FemBoundaryConditionType.Pressure, PressureMPa = 2.0 },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, -50.0, 0.0 } }
            };
            double[] expected = { 0.0, -50.0, -800.0 };

            // CalculiX (production FEM path, Medium preset is enough for resultants)
            FemBenchmarkSuite.CaseRun fem = FemBenchmarkSuite.Solve("Fem:StaticLinear:Medium", Sub("fem"), bar, zones, bcs, threads: 4);
            FemGateReport gates = fem.Result.Gates!;

            // Voxel SIMP worker (h = 1 mm resolves the bar exactly), two iterations are enough for the bookkeeping
            string geom = Sub("geom");
            string envelope = Path.Combine(geom, "bar.stl");
            StlWriter.WriteBinary(envelope, bar);
            string manifest = Path.Combine(geom, "zones.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new
            {
                boundaryZones = zones.Select(z => new
                {
                    name = z.Name, shape = z.Shape.ToString(),
                    origin = new[] { z.Origin.X, z.Origin.Y, z.Origin.Z }, axis = new[] { z.Axis.X, z.Axis.Y, z.Axis.Z },
                    lengthMm = z.LengthMm
                })
            }));
            var femOptions = new FemOptions { Material = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material }, BoundaryConditions = bcs };
            var optimizer = new VoxelSimpTopologyOptimizer(femOptionsOverride: femOptions);
            var ctx = new ProjectContext("CrossSolver", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "CrossSolver" });
            Assert.True(optimizer.CheckAvailable(ctx, out string env), env);
            var candidate = new CandidateRecord
            {
                CandidateId = "bar",
                Artifacts = { [VoxelSimpTopologyOptimizer.DesignEnvelopeArtifactKey] = envelope, [OutputConventions.ZonesManifestArtifactKey] = manifest }
            };
            var step = new WorkflowStepConfig
            {
                Id = "simp", Type = WorkflowStepType.TopologyOptimize, Backend = VoxelSimpTopologyOptimizer.DefaultBackendName,
                TargetVolumeFraction = 0.5f, MaxOverhangDeg = 45f, BuildDirection = new[] { 0f, 0f, 1f },
                Options = new JsonObject
                {
                    ["VoxelSizeMm"] = 1.0,
                    ["FilterRadiusMm"] = 1.5,
                    ["EnableOverhangFilter"] = false,
                    ["SelfWeight"] = false,
                    ["MaxIterations"] = 2
                }
            };
            CandidateRecord simp = optimizer.Optimize(new TopologyOptimizationRequest(candidate, step, Sub("simp"), ctx));

            double[] simpApplied = { simp.Metrics["TopoOpt_AppliedForceXN"], simp.Metrics["TopoOpt_AppliedForceYN"], simp.Metrics["TopoOpt_AppliedForceZN"] };
            double[] simpReaction = { simp.Metrics["TopoOpt_ReactionXN"], simp.Metrics["TopoOpt_ReactionYN"], simp.Metrics["TopoOpt_ReactionZN"] };
            _output.WriteLine($"CalculiX applied ({string.Join(", ", gates.AppliedResultantN.Select(v => v.ToString("G6")))}) reaction ({string.Join(", ", gates.ReactionResultantN.Select(v => v.ToString("G6")))})");
            _output.WriteLine($"SIMP     applied ({string.Join(", ", simpApplied.Select(v => v.ToString("G6")))}) reaction ({string.Join(", ", simpReaction.Select(v => v.ToString("G6")))})");

            for (int d = 0; d < 3; d++)
            {
                Assert.InRange(gates.AppliedResultantN[d], expected[d] - 0.5, expected[d] + 0.5);
                Assert.InRange(simpApplied[d], expected[d] - 0.5, expected[d] + 0.5);
                Assert.InRange(gates.ReactionResultantN[d], -expected[d] - 0.5, -expected[d] + 0.5);
                Assert.InRange(simpReaction[d], -expected[d] - 0.5, -expected[d] + 0.5);
            }
        }
    }
}
