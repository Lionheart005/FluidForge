using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.Vascular;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Regression tests for Wave 1 — Item 1.1 (Thick-Branch Junction Seam Defect):
    /// tapered hemispherical junction caps with exact normal-offset shell caps.
    /// Uses a single PicoGK Library.Go session so the native OpenGL/GLFW runtime is never initialized twice.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularJunctionSeamTests
    {
        private readonly ITestOutputHelper _output;

        public VascularJunctionSeamTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [RequiresPicoGkFact]
        public void ThickBranchAcuteY_TaperedJunctionCaps_Watertight_SmootherSeam_And_WallContainment()
        {
            const float voxelSizeMm = 0.45f;
            const float rParent = 9.0f;
            const float rBranch2 = 5.5f;
            float probeRadius = 1.8f * rParent;
            float[] anglesDeg = { 30f, 45f, 60f };
            CrossSectionSpec[] profiles =
            {
                CrossSectionSpec.Circular(Vector3.UnitZ),
                CrossSectionSpec.Create(CrossSectionProfile.SmoothTeardrop45, Vector3.UnitZ, 1.0f)
            };

            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm, () =>
            {
                int totalCases = 0;
                int improvedRawCases = 0;

                foreach (CrossSectionSpec section in profiles)
                {
                    foreach (float angleDeg in anglesDeg)
                    {
                        totalCases++;
                        (VascularTopologyGraph graph, VascularProblemSpec problem, Vector3 juncPos, Vector3 inletPos) =
                            BuildThickBranchAcuteYJunction(angleDeg, section);

                        var fullFlatFluidOpt = VascularVoxelBuildOptions.FluidDefault with { EnableTaperedJunctionCaps = false };
                        var fullTaperedFluidOpt = VascularVoxelBuildOptions.FluidDefault with { EnableTaperedJunctionCaps = true };
                        var fullTaperedShellOpt = VascularVoxelBuildOptions.ShellDefault with { EnableTaperedJunctionCaps = true };

                        using Voxels fluidFlat = VascularVoxelBuilder.BuildFluidVoxels(graph, problem, fullFlatFluidOpt);
                        using Voxels fluidTapered = VascularVoxelBuilder.BuildFluidVoxels(graph, problem, fullTaperedFluidOpt);
                        using Voxels shellTapered = VascularVoxelBuilder.BuildShellVoxels(graph, problem, fullTaperedShellOpt);

                        List<StlTriangle> fluidTris = VascularVoxelBuilderTests.ExtractCleanTriangles(fluidTapered);
                        List<StlTriangle> flatTris = VascularVoxelBuilderTests.ExtractCleanTriangles(fluidFlat);
                        List<StlTriangle> shellTris = VascularVoxelBuilderTests.ExtractCleanTriangles(shellTapered);

                        // 1. Watertightness & single connected component
                        Assert.True(fluidTris.Count > 200);
                        Assert.True(shellTris.Count > 200);
                        Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(fluidTris));
                        Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(shellTris));
                        Assert.Equal(1, VascularVoxelBuilderTests.CountConnectedComponents(fluidTris));
                        Assert.Equal(1, VascularVoxelBuilderTests.CountConnectedComponents(shellTris));

                        // 2. Port planes remain 100% planar and identical to flat mode
                        float expectedPortX = inletPos.X - fullTaperedFluidOpt.PortOverhangMm;
                        float minXTapered = fluidTris.Min(t => MathF.Min(t.A.X, MathF.Min(t.B.X, t.C.X)));
                        float minXFlat = flatTris.Min(t => MathF.Min(t.A.X, MathF.Min(t.B.X, t.C.X)));
                        Assert.InRange(MathF.Abs(minXTapered - minXFlat), 0f, 0.05f);
                        Assert.InRange(MathF.Abs(minXTapered - expectedPortX), 0f, voxelSizeMm);

                        // Inner disk of the inlet port cap (r < 0.7 * rParent, away from FinalSmooth rim) must be strictly planar
                        var innerPortVertsX = fluidTris
                            .Where(t =>
                            {
                                Vector3 c = (t.A + t.B + t.C) * (1f / 3f);
                                float radial = MathF.Sqrt(c.Y * c.Y + c.Z * c.Z);
                                return radial <= 0.7f * rParent && MathF.Abs(c.X - minXTapered) < 0.5f * voxelSizeMm;
                            })
                            .SelectMany(t => new[] { t.A.X, t.B.X, t.C.X })
                            .ToList();
                        Assert.True(innerPortVertsX.Count >= 12,
                            $"[{section.Profile} {angleDeg}deg] Expected planar inlet port cap disk near X={minXTapered:F2}.");
                        float portPlaneSpread = innerPortVertsX.Max() - innerPortVertsX.Min();
                        Assert.True(portPlaneSpread <= 0.05f,
                            $"[{section.Profile} {angleDeg}deg] Inlet port cap disk is not planar: X spread = {portPlaneSpread:F4} mm.");

                        // Voxel symmetric difference at inlet port region must be exactly zero
                        var portRegionLat = new Lattice();
                        portRegionLat.AddBeam(
                            new Vector3(expectedPortX - 2f, 0f, 0f),
                            new Vector3(inletPos.X + 4f, 0f, 0f),
                            rParent + 4f,
                            rParent + 4f,
                            bRoundCap: false);
                        using Voxels portMask = new(portRegionLat);
                        using Voxels portDiffA = fluidTapered.voxBoolSubtract(fluidFlat);
                        portDiffA.BoolIntersect(portMask);
                        using Voxels portDiffB = fluidFlat.voxBoolSubtract(fluidTapered);
                        portDiffB.BoolIntersect(portMask);
                        float portDiffVol =
                            MeasureVolume(portDiffA) + MeasureVolume(portDiffB);
                        Assert.True(portDiffVol <= 1e-4f,
                            $"[{section.Profile} {angleDeg}deg] Inlet port geometry changed by {portDiffVol:F4} mm3.");

                        // 3. A/B surface dihedral comparison near junction (raw seam + full pipeline)
                        var rawFlatOpt = VascularVoxelBuildOptions.FluidDefault with
                        {
                            EnableSmoothJunctionBlends = false,
                            FinalSmoothMm = 0f,
                            EnableTaperedJunctionCaps = false
                        };
                        var rawTaperedOpt = rawFlatOpt with { EnableTaperedJunctionCaps = true };

                        using Voxels rawFlatVox = VascularVoxelBuilder.BuildFluidVoxels(graph, problem, rawFlatOpt);
                        using Voxels rawTaperedVox = VascularVoxelBuilder.BuildFluidVoxels(graph, problem, rawTaperedOpt);

                        DihedralStats rawFlatStats = MeasureLocalDihedrals(
                            VascularVoxelBuilderTests.ExtractCleanTriangles(rawFlatVox), juncPos, probeRadius);
                        DihedralStats rawTaperedStats = MeasureLocalDihedrals(
                            VascularVoxelBuilderTests.ExtractCleanTriangles(rawTaperedVox), juncPos, probeRadius);

                        DihedralStats fullFlatStats = MeasureLocalDihedrals(flatTris, juncPos, probeRadius);
                        DihedralStats fullTaperedStats = MeasureLocalDihedrals(fluidTris, juncPos, probeRadius);

                        if (rawTaperedStats.SharpFraction35 < rawFlatStats.SharpFraction35 ||
                            rawTaperedStats.P95Deg < rawFlatStats.P95Deg)
                        {
                            improvedRawCases++;
                        }

                        Assert.True(
                            fullTaperedStats.SharpFraction35 <= fullFlatStats.SharpFraction35 + 0.015f,
                            $"[{section.Profile} {angleDeg}deg] Full-pipeline sharp-edge fraction regressed: " +
                            $"flat={fullFlatStats.SharpFraction35:P2} vs tapered={fullTaperedStats.SharpFraction35:P2}.");
                        Assert.True(
                            fullTaperedStats.P95Deg <= fullFlatStats.P95Deg + 2.0f,
                            $"[{section.Profile} {angleDeg}deg] Full-pipeline P95 dihedral regressed: " +
                            $"flat={fullFlatStats.P95Deg:F1}deg vs tapered={fullTaperedStats.P95Deg:F1}deg.");

                        // 4. Wall thickness containment: zero fluid outside shell + minWall * 0.9f around junction
                        using Voxels leakedFluid = fluidTapered.voxBoolSubtract(shellTapered);
                        float leakedVol = MeasureVolume(leakedFluid);

                        float minWallMm = problem.EvaluateWallThickness(rBranch2);
                        float checkOffsetMm = minWallMm * 0.9f;
                        float junctionCheckRadiusMm = 2.0f * rParent;

                        using Voxels inflatedFluid = fluidTapered.voxOffset(checkOffsetMm);
                        var sphereLat = new Lattice();
                        sphereLat.AddSphere(juncPos, junctionCheckRadiusMm);
                        using Voxels checkMask = new(sphereLat);
                        inflatedFluid.BoolIntersect(checkMask);

                        using Voxels wallBreach = inflatedFluid.voxBoolSubtract(shellTapered);
                        float breachVol = MeasureVolume(wallBreach);

                        _output.WriteLine(
                            $"[{section.Profile} {angleDeg:F0}deg] " +
                            $"portSpread={portPlaneSpread:F4}mm portDiff={portDiffVol:F4}mm3 | " +
                            $"RAW sharp>35: {rawFlatStats.SharpFraction35:P2} (P95={rawFlatStats.P95Deg:F1}) -> {rawTaperedStats.SharpFraction35:P2} (P95={rawTaperedStats.P95Deg:F1}) | " +
                            $"FULL sharp>35: {fullFlatStats.SharpFraction35:P2} (P95={fullFlatStats.P95Deg:F1}) -> {fullTaperedStats.SharpFraction35:P2} (P95={fullTaperedStats.P95Deg:F1}) | " +
                            $"leak={leakedVol:F4}mm3 minWallBreach({checkOffsetMm:F2}mm)={breachVol:F4}mm3");

                        Assert.True(leakedVol <= 0.05f,
                            $"[{section.Profile} {angleDeg}deg] Fluid protruded outside shell: {leakedVol:F4} mm3.");
                        Assert.True(breachVol <= 0.15f,
                            $"[{section.Profile} {angleDeg}deg] Wall thickness below 90% of minWall ({checkOffsetMm:F2} mm) around junction: breach={breachVol:F4} mm3.");
                    }
                }

                Assert.True(improvedRawCases >= totalCases - 1,
                    $"Expected tapered junction caps to improve raw junction seam smoothness in at least {totalCases - 1}/{totalCases} cases, improved={improvedRawCases}.");
            });
        }

        private static float MeasureVolume(Voxels vox)
        {
            List<StlTriangle> tris = VascularVoxelBuilderTests.ExtractCleanTriangles(vox);
            return tris.Count > 0 ? MeshMetrics.Measure(tris).Volume : 0f;
        }

        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem, Vector3 JunctionPos, Vector3 InletPos)
            BuildThickBranchAcuteYJunction(float totalAngleDeg, CrossSectionSpec section)
        {
            const float rParent = 9.0f;
            const float rBranch1 = 7.5f;
            const float rBranch2 = 5.5f;
            const float trunkLen = 40.0f;
            const float branchLen = 42.0f;

            float halfRad = (totalAngleDeg * 0.5f) * (MathF.PI / 180f);
            Vector3 pInlet = new(0f, 0f, 0f);
            Vector3 pJunc = new(trunkLen, 0f, 0f);

            Vector3 dir1 = Vector3.Normalize(new Vector3(MathF.Cos(halfRad), MathF.Sin(halfRad), 0f));
            Vector3 dir2 = Vector3.Normalize(new Vector3(MathF.Cos(halfRad), -MathF.Sin(halfRad), 0f));
            Vector3 pOut1 = pJunc + branchLen * dir1;
            Vector3 pOut2 = pJunc + branchLen * dir2;

            BuildStraightEdgeSamples(pInlet, pJunc, rParent, 65, fadeAtStart: true, fadeAtEnd: false,
                out List<Vector3> ptsTrunk, out List<float> rTrunk, out List<float> fTrunk);
            BuildStraightEdgeSamples(pJunc, pOut1, rBranch1, 65, fadeAtStart: false, fadeAtEnd: true,
                out List<Vector3> pts1, out List<float> r1, out List<float> f1);
            BuildStraightEdgeSamples(pJunc, pOut2, rBranch2, 65, fadeAtStart: false, fadeAtEnd: true,
                out List<Vector3> pts2, out List<float> r2, out List<float> f2);

            var nodes = new VascularGraphNode[]
            {
                new(0, VascularNodeKind.Inlet, pInlet, Vector3.UnitX, 0, 1.0f, new[] { 0 }),
                new(1, VascularNodeKind.Junction, pJunc, Vector3.UnitX, -1, 1.0f, new[] { 0, 1, 2 }),
                new(2, VascularNodeKind.Outlet, pOut1, dir1, 0, 0.65f, new[] { 1 }),
                new(3, VascularNodeKind.Outlet, pOut2, dir2, 1, 0.35f, new[] { 2 })
            };

            var edges = new VascularGraphEdge[]
            {
                new(0, 0, 1, 1.0f, rParent, rParent, trunkLen, ptsTrunk, rTrunk, fTrunk),
                new(1, 1, 2, 0.65f, rBranch1, rBranch1, branchLen, pts1, r1, f1),
                new(2, 1, 3, 0.35f, rBranch2, rBranch2, branchLen, pts2, r2, f2)
            };

            var graph = new VascularTopologyGraph(nodes, edges, IsTree: true);

            var problem = new VascularProblemSpec(
                Name: $"ThickAcuteY_{totalAngleDeg:F0}deg",
                Inlets: new[]
                {
                    new VascularPort("inlet", pInlet, Vector3.UnitX, rParent, 1.0f)
                },
                Outlets: new[]
                {
                    new VascularPort("outlet_1", pOut1, -dir1, rBranch1, 0.65f),
                    new VascularPort("outlet_2", pOut2, -dir2, rBranch2, 0.35f)
                },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-20f, -60f, -30f), new Vector3(110f, 60f, 30f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: section,
                WallThicknessEvaluator: r => MathF.Max(2.0f, 0.35f * r),
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            return (graph, problem, pJunc, pInlet);
        }

        private static void BuildStraightEdgeSamples(
            Vector3 p0,
            Vector3 p1,
            float radiusMm,
            int samples,
            bool fadeAtStart,
            bool fadeAtEnd,
            out List<Vector3> points,
            out List<float> radii,
            out List<float> fades)
        {
            points = new List<Vector3>(samples);
            radii = new List<float>(samples);
            fades = new List<float>(samples);

            for (int i = 0; i < samples; i++)
            {
                float u = i / (float)(samples - 1);
                points.Add(Vector3.Lerp(p0, p1, u));
                radii.Add(radiusMm);

                float fade = 1.0f;
                if (fadeAtStart)
                    fade = MathF.Min(fade, CrossSectionSpec.SmoothStep(u / 0.15f));
                if (fadeAtEnd)
                    fade = MathF.Min(fade, CrossSectionSpec.SmoothStep((1f - u) / 0.15f));
                fades.Add(fade);
            }
        }

        private readonly record struct DihedralStats(
            int EdgeCount,
            float SharpFraction35,
            float P95Deg,
            float MaxDeg);

        private static DihedralStats MeasureLocalDihedrals(
            IReadOnlyList<StlTriangle> triangles,
            Vector3 center,
            float radiusMm)
        {
            float rSq = radiusMm * radiusMm;
            var edgeNormals = new Dictionary<((int, int, int), (int, int, int)), Vector3>(triangles.Count);
            var anglesDeg = new List<float>(triangles.Count);

            static (int, int, int) Key(Vector3 v) => (
                BitConverter.SingleToInt32Bits(v.X == 0f ? 0f : v.X),
                BitConverter.SingleToInt32Bits(v.Y == 0f ? 0f : v.Y),
                BitConverter.SingleToInt32Bits(v.Z == 0f ? 0f : v.Z));

            static ((int, int, int), (int, int, int)) CanonicalEdge((int, int, int) a, (int, int, int) b)
                => a.CompareTo(b) <= 0 ? (a, b) : (b, a);

            foreach (StlTriangle tri in triangles)
            {
                Vector3 centroid = (tri.A + tri.B + tri.C) * (1f / 3f);
                if (Vector3.DistanceSquared(centroid, center) > rSq)
                    continue;

                Vector3 n = Vector3.Cross(tri.B - tri.A, tri.C - tri.A);
                float nLen = n.Length();
                if (nLen < 1e-10f)
                    continue;
                n /= nLen;

                var ka = Key(tri.A);
                var kb = Key(tri.B);
                var kc = Key(tri.C);

                var edges = new[]
                {
                    CanonicalEdge(ka, kb),
                    CanonicalEdge(kb, kc),
                    CanonicalEdge(kc, ka)
                };

                foreach (var e in edges)
                {
                    if (edgeNormals.TryGetValue(e, out Vector3 otherN))
                    {
                        float dot = Math.Clamp(Vector3.Dot(n, otherN), -1f, 1f);
                        float deg = MathF.Acos(dot) * (180f / MathF.PI);
                        anglesDeg.Add(deg);
                    }
                    else
                    {
                        edgeNormals[e] = n;
                    }
                }
            }

            if (anglesDeg.Count == 0)
                return new DihedralStats(0, 0f, 0f, 0f);

            anglesDeg.Sort();
            int sharp35 = anglesDeg.Count(a => a > 35f);
            float p95 = anglesDeg[Math.Min(anglesDeg.Count - 1, (int)(0.95f * anglesDeg.Count))];
            float max = anglesDeg[^1];

            return new DihedralStats(
                anglesDeg.Count,
                sharp35 / (float)anglesDeg.Count,
                p95,
                max);
        }
    }
}
