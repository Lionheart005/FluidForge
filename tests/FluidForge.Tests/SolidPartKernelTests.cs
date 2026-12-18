using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Kernels.Vascular;
using FluidForge.Projects.TwoTierRing;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// End-to-end verification of the general <c>Kernels/PicoGk/SolidPart</c> kernel in a single PicoGK session:
    /// (a) <see cref="FloatingStartDetector"/> detection and repair,
    /// (b) <see cref="FunctionalFeatureOps"/> and <see cref="BoundaryZoneSpec"/> emission,
    /// (c) <see cref="SolidPartBuildMode.TopologyOptPrep"/> with open fluid channels and design envelope,
    /// (d) refactored <see cref="TwoTierRingSolidBuilder"/> watertight printable solid with 0 floating starts.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SolidPartKernelTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public SolidPartKernelTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [RequiresPicoGkFact]
        public void SolidPartKernel_FloatingStarts_BoundaryZones_TopoOptPrep_And_TwoTierRing_AllPass()
        {
            const float voxelSizeMm = 0.8f;

            // Prepare real TwoTierRing vascular network before entering PicoGK scope
            VascularProblemSpec ringSpec = TwoTierRingProblem.BuildSpec(null);
            VascularNetwork ringNet = VascularEngine.Build(
                ringSpec,
                VascularSynthesisOptions.Default with { MurrayExponent = 2.7f },
                null,
                TwoTierRingProblem.Fluid);
            Assert.True(ringNet.Quality.IsFeasible);

            // Prepare compact synthetic straight-pipe network for TopologyOptPrep verification
            (VascularTopologyGraph pipeGraph, VascularProblemSpec pipeProblem) = BuildSimplePipeNetwork();

            string nonDesignStl = Path.Combine(Sub("topo"), "nondesign.stl");
            string envelopeStl = Path.Combine(Sub("topo"), "envelope.stl");
            string ringStl = Path.Combine(Sub("ring"), "twotier_part.stl");

            int floatingBefore = 0;
            int floatingAfter = -1;
            SolidPartBuildResult? topoResult = null;
            SolidPartBuildResult? ringResult = null;
            float fluidCoreOverlapMm3 = float.NaN;

            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm, () =>
            {
                // (a) FloatingStartDetector: horizontal floating beam (flat bottom plateau) above print bed -> detected (>= 1); after pillar -> 0
                using (Voxels floatingPart = FunctionalFeatureOps.CreateRod(new Vector3(0f, 0f, 12f), new Vector3(10f, 0f, 12f), 3.2f, 3.2f, roundCap: true))
                {
                    List<Vector3> startsBefore = FloatingStartDetector.FindFloatingStarts(floatingPart, FloatingStartOptions.Default);
                    floatingBefore = startsBefore.Count;

                    var sup = new Lattice();
                    foreach (Vector3 s in startsBefore)
                        SelfSupportingStructureGenerator.AddStraightPillar(sup, s + new Vector3(0f, 0f, 1.5f), SupportGenerationOptions.Default with { FootBaseZ = 0f });
                    using (Voxels supVox = new(sup))
                        floatingPart.BoolAdd(supVox);
                    FunctionalFeatureOps.CutHalfSpace(floatingPart, Vector3.Zero, -Vector3.UnitZ, 80f);

                    List<Vector3> startsAfter = FloatingStartDetector.FindFloatingStarts(floatingPart, FloatingStartOptions.Default);
                    floatingAfter = startsAfter.Count;
                }

                // (b) & (c) FunctionalFeatureOps + BoundaryZoneSpec + TopologyOptPrep mode with open fluid channels
                var pipeFeatures = new PartFeatureSpec[]
                {
                    new RingFlangeFeature("base_flange", Vector3.Zero, Vector3.UnitZ, 5f, 6f, 22f),
                    new BoltHoleFeature("mount_bolt_0", new Vector3(16f, 0f, -2f), new Vector3(16f, 0f, 10f), 2.5f),
                    new BoltHoleFeature("mount_bolt_1", new Vector3(-16f, 0f, -2f), new Vector3(-16f, 0f, 10f), 2.5f),
                    new PlanarCutFeature("bed_trim", Vector3.Zero, -Vector3.UnitZ, 120f)
                };

                topoResult = VascularPartPreset.BuildTopologyOptPrep(
                    pipeGraph,
                    pipeProblem,
                    nonDesignStl,
                    envelopeStl,
                    pipeFeatures);

                // Verify fluid channel interior is completely open in Non-Design STL
                using (Voxels fluidCore = VascularVoxelBuilder.BuildFluidVoxels(
                    pipeGraph, pipeProblem, VascularVoxelBuildOptions.FluidDefault with { PortOverhangMm = 0f }))
                {
                    fluidCore.Offset(-0.8f); // eroded inner core strictly inside fluid channel
                    using Voxels nonDesignVox = LoadVoxelsFromStl(nonDesignStl);
                    using Voxels overlap = fluidCore.voxBoolIntersect(nonDesignVox);
                    List<StlTriangle> overlapTris = VascularVoxelBuilderTests.ExtractCleanTriangles(overlap);
                    fluidCoreOverlapMm3 = overlapTris.Count > 0 ? MeshMetrics.Measure(overlapTris).Volume : 0f;
                }

                // (d) Refactored TwoTierRingSolidBuilder on real TwoTierRing graph
                SolidPartSpec ringPartSpec = TwoTierRingSolidBuilder.CreatePartSpec(ringSpec, TwoTierRingLayout.Default);
                ringResult = PrintableSolidBuilder.BuildAndExport(ringNet.Graph, ringSpec, ringPartSpec, ringStl);
            });

            // Assertions (a)
            _output.WriteLine($"[FloatingStart] before={floatingBefore}, after={floatingAfter}");
            Assert.True(floatingBefore >= 1, $"Expected >= 1 floating start on unsupported beam, got {floatingBefore}.");
            Assert.Equal(0, floatingAfter);

            // Assertions (b) & (c)
            Assert.NotNull(topoResult);
            Assert.True(File.Exists(nonDesignStl));
            Assert.True(File.Exists(envelopeStl));
            Assert.True(topoResult!.SolidVolumeMm3 > 100f);
            Assert.True(fluidCoreOverlapMm3 <= 0.1f, $"Fluid channel core in TopologyOptPrep NonDesign is blocked: overlap={fluidCoreOverlapMm3:F3} mm3.");
            Assert.Contains(topoResult.BoundaryZones, z => z.Role == BoundaryZoneRole.Mount);
            Assert.Contains(topoResult.BoundaryZones, z => z.Role == BoundaryZoneRole.CompressionSupport);
            Assert.Contains(topoResult.BoundaryZones, z => z.Role == BoundaryZoneRole.FluidWall);
            Assert.Contains(topoResult.BoundaryZones, z => z.Role == BoundaryZoneRole.NonDesign);
            _output.WriteLine(
                $"[TopologyOptPrep] nonDesignVol={topoResult.SolidVolumeMm3:F1} mm3, fluidCoreOverlap={fluidCoreOverlapMm3:F4} mm3, zones={topoResult.BoundaryZones.Count}");

            // Assertions (d)
            Assert.NotNull(ringResult);
            Assert.True(File.Exists(ringStl));
            IReadOnlyList<StlTriangle> ringTris = StlWriter.ReadTriangles(ringStl);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(ringTris);
            Assert.Equal(0, open);
            Assert.Equal(0, nonManifold);
            StlComponentFilter.RemoveDust(ringTris, float.MaxValue, out int components);
            Assert.Equal(1, components);
            Assert.InRange(ringResult!.SolidVolumeMm3, 120_000f, 300_000f);
            Assert.Equal(0, ringResult.UnanchoredFloatingStarts);
            _output.WriteLine(
                $"[TwoTierRing] vol={ringResult.SolidVolumeMm3:F1} mm3, tris={ringTris.Count}, fixedFloating={ringResult.FloatingStartCountFixed}, unanchored={ringResult.UnanchoredFloatingStarts}");
        }

        private static Voxels LoadVoxelsFromStl(string stlPath)
        {
            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(stlPath);
            using Mesh mesh = new();
            foreach (StlTriangle t in tris)
                mesh.nAddTriangle(t.A, t.B, t.C);
            return new Voxels(mesh);
        }

        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem) BuildSimplePipeNetwork()
        {
            Vector3 p0 = new(0f, 0f, 15f);
            Vector3 p1 = new(40f, 0f, 15f);
            const float r = 4.0f;
            const int n = 21;
            var pts = new Vector3[n];
            var rads = new float[n];
            var fades = new float[n];
            for (int i = 0; i < n; i++)
            {
                pts[i] = Vector3.Lerp(p0, p1, i / (float)(n - 1));
                rads[i] = r;
                fades[i] = 1f;
            }

            var nodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, p0, Vector3.UnitX, 0, 1f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Outlet, p1, -Vector3.UnitX, 0, 1f, new[] { 0 })
            };
            var edges = new[]
            {
                new VascularGraphEdge(0, 0, 1, 1f, r, r, 40f, pts, rads, fades)
            };
            var problem = new VascularProblemSpec(
                Name: "SimplePipeSolidTest",
                Inlets: new[] { new VascularPort("in", p0, Vector3.UnitX, r, 1f) },
                Outlets: new[] { new VascularPort("out", p1, -Vector3.UnitX, r, 1f) },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-30f, -30f, 0f), new Vector3(60f, 30f, 40f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(Vector3.UnitZ),
                WallThicknessEvaluator: _ => 2.5f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            return (new VascularTopologyGraph(nodes, edges, IsTree: true), problem);
        }
    }
}
