using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.ExceptionServices;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.Vascular;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularVoxelBuilderTests
    {
        private readonly ITestOutputHelper _output;

        public VascularVoxelBuilderTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [RequiresPicoGkFact]
        public void FluidAndShell_Y_Junction_Are_Watertight_And_Shell_Encloses_Fluid()
        {
            const float voxelSizeMm = 0.4f;
            var profiles = new[]
            {
                CrossSectionSpec.Circular(Vector3.UnitZ),
                CrossSectionSpec.Create(CrossSectionProfile.SmoothTeardrop45, Vector3.UnitZ, 1.0f)
            };

            RunPicoGk(voxelSizeMm, () =>
            {
                foreach (CrossSectionSpec section in profiles)
                {
                    (VascularTopologyGraph graph, VascularProblemSpec problem, _, _) = BuildSynthetic3DYJunction(section);

                    using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(graph, problem);
                    using Voxels shell = VascularVoxelBuilder.BuildShellVoxels(graph, problem);

                    List<StlTriangle> fluidTris = ExtractCleanTriangles(fluid);
                    List<StlTriangle> shellTris = ExtractCleanTriangles(shell);

                    Assert.True(fluidTris.Count > 200, $"{section.Profile}: Fluid mesh has too few triangles ({fluidTris.Count}).");
                    Assert.True(shellTris.Count > 200, $"{section.Profile}: Shell mesh has too few triangles ({shellTris.Count}).");

                    Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(fluidTris));
                    Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(shellTris));

                    int fluidComponents = CountConnectedComponents(fluidTris);
                    int shellComponents = CountConnectedComponents(shellTris);
                    Assert.Equal(1, fluidComponents);
                    Assert.Equal(1, shellComponents);

                    MeshMeasurement fluidMeas = MeshMetrics.Measure(fluidTris);
                    MeshMeasurement shellMeas = MeshMetrics.Measure(shellTris);

                    Assert.True(fluidMeas.SignedVolume > 0f, $"{section.Profile}: Expected positive fluid signed volume.");
                    Assert.True(shellMeas.SignedVolume > fluidMeas.SignedVolume,
                        $"{section.Profile}: Expected shell volume ({shellMeas.SignedVolume:F1}) > fluid volume ({fluidMeas.SignedVolume:F1}).");

                    // Verify Shell completely encloses Fluid: (Fluid - Shell) volume ~ 0
                    using Voxels leakedFluid = fluid.voxBoolSubtract(shell);
                    List<StlTriangle> leakedTris = ExtractCleanTriangles(leakedFluid);
                    float leakedVol = leakedTris.Count > 0 ? MeshMetrics.Measure(leakedTris).Volume : 0f;

                    _output.WriteLine(
                        $"[{section.Profile}] FluidVol={fluidMeas.Volume:F1} mm3 (tris={fluidTris.Count}, comps={fluidComponents}), " +
                        $"ShellVol={shellMeas.Volume:F1} mm3 (tris={shellTris.Count}, comps={shellComponents}), " +
                        $"FluidMinusShellVol={leakedVol:F4} mm3");

                    Assert.True(leakedVol <= 0.05f,
                        $"{section.Profile}: Shell failed to enclose Fluid; (Fluid - Shell) volume = {leakedVol:F4} mm3.");
                }
            });
        }

        [RequiresPicoGkFact]
        public void FluidVoxel_CrossSections_Match_Analytic_Profile()
        {
            const float voxelSizeMm = 0.35f;
            float rmsLimitMm = 0.6f * voxelSizeMm;

            var profiles = new[]
            {
                CrossSectionSpec.Circular(Vector3.UnitZ),
                CrossSectionSpec.Create(CrossSectionProfile.SmoothTeardrop45, Vector3.UnitZ, 1.0f)
            };

            RunPicoGk(voxelSizeMm, () =>
            {
                foreach (CrossSectionSpec section in profiles)
                {
                    (VascularTopologyGraph graph, VascularProblemSpec problem, SliceProbe[] probes, float rMask) =
                        BuildSynthetic3DYJunction(section);

                    using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(graph, problem);
                    List<StlTriangle> fluidTris = ExtractCleanTriangles(fluid);

                    Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(fluidTris));

                    foreach (SliceProbe probe in probes)
                    {
                        float rmsMm = MeasureCrossSectionRmsMm(
                            fluidTris,
                            probe.Center,
                            probe.Tangent,
                            probe.FluidRadiusMm,
                            probe.EndCircularFade,
                            section,
                            out int matchedRays);

                        _output.WriteLine(
                            $"[{section.Profile}] Probe='{probe.Name}' (R_mask={rMask:F2} mm): " +
                            $"RMS={rmsMm:F4} mm ({rmsMm / voxelSizeMm:F3} * voxelSize), limit={rmsLimitMm:F4} mm, rays={matchedRays}/72");

                        Assert.True(matchedRays >= 64,
                            $"[{section.Profile}] Probe '{probe.Name}' matched only {matchedRays}/72 polar rays.");
                        Assert.True(rmsMm <= rmsLimitMm,
                            $"[{section.Profile}] Probe '{probe.Name}' RMS={rmsMm:F4} mm exceeds 0.6*voxelSize ({rmsLimitMm:F4} mm).");
                    }
                }
            });
        }

        private readonly record struct SliceProbe(
            string Name,
            Vector3 Center,
            Vector3 Tangent,
            float FluidRadiusMm,
            float EndCircularFade);

        /// <summary>
        /// Builds a synthetic 3D Y-bifurcation with:
        /// - Straight horizontal trunk along +X (r = 5.0 mm, length 26 mm)
        /// - 40-degree bifurcation at (26, 0, 0)
        /// - Branch A: curved and rising 3D channel (+Y, +Z), r = 3.8 mm
        /// - Branch B: curved channel in (-Y, +Z), r = 3.8 mm
        /// </summary>
        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem, SliceProbe[] Probes, float RMask)
            BuildSynthetic3DYJunction(CrossSectionSpec section)
        {
            const float rTrunk = 5.0f;
            const float rBranch = 3.8f;
            const float trunkLen = 26.0f;
            const float halfAngleRad = 20.0f * MathF.PI / 180.0f; // 40-degree total bifurcation angle

            Vector3 pInlet = new(0f, 0f, 0f);
            Vector3 pJunc = new(trunkLen, 0f, 0f);

            // Edge 0: Straight trunk from (0, 0, 0) to (26, 0, 0)
            const int trunkSamples = 53;
            var trunkPts = new List<Vector3>(trunkSamples);
            var trunkRadii = new List<float>(trunkSamples);
            var trunkFades = new List<float>(trunkSamples);
            for (int i = 0; i < trunkSamples; i++)
            {
                float u = i / (float)(trunkSamples - 1);
                trunkPts.Add(Vector3.Lerp(pInlet, pJunc, u));
                trunkRadii.Add(rTrunk);
                // Smooth circular fade only near inlet port; 1.0 across interior & junction
                float fade = CrossSectionSpec.SmoothStep(u / 0.15f);
                trunkFades.Add(fade);
            }

            // Branch A: exits junction at +20 deg in XY, rises smoothly in +Z and curves gently outward
            Vector3 dirA0 = Vector3.Normalize(new Vector3(MathF.Cos(halfAngleRad), MathF.Sin(halfAngleRad), 0f));
            Vector3 pOutA = pJunc + new Vector3(34f, 18f, 14f);
            Vector3 dirA1 = Vector3.Normalize(new Vector3(0.85f, 0.35f, 0.39f));
            SampleCubicHermite(pJunc, pOutA, dirA0 * 36f, dirA1 * 36f, 65, rBranch, out List<Vector3> ptsA, out List<float> radiiA, out List<float> fadesA);

            // Branch B: exits junction at -20 deg in XY, curves gently in -Y and slightly in -Z
            Vector3 dirB0 = Vector3.Normalize(new Vector3(MathF.Cos(halfAngleRad), -MathF.Sin(halfAngleRad), 0f));
            Vector3 pOutB = pJunc + new Vector3(34f, -18f, -6f);
            Vector3 dirB1 = Vector3.Normalize(new Vector3(0.88f, -0.44f, -0.17f));
            SampleCubicHermite(pJunc, pOutB, dirB0 * 36f, dirB1 * 36f, 65, rBranch, out List<Vector3> ptsB, out List<float> radiiB, out List<float> fadesB);

            var nodes = new VascularGraphNode[]
            {
                new(0, VascularNodeKind.Inlet, pInlet, Vector3.UnitX, 0, 1.0f, new[] { 0 }),
                new(1, VascularNodeKind.Junction, pJunc, Vector3.UnitX, -1, 1.0f, new[] { 0, 1, 2 }),
                new(2, VascularNodeKind.Outlet, pOutA, dirA1, 0, 0.5f, new[] { 1 }),
                new(3, VascularNodeKind.Outlet, pOutB, dirB1, 1, 0.5f, new[] { 2 })
            };

            var edges = new VascularGraphEdge[]
            {
                new(0, 0, 1, 1.0f, rTrunk, rTrunk, trunkLen, trunkPts, trunkRadii, trunkFades),
                new(1, 1, 2, 0.5f, rBranch, rBranch, 40f, ptsA, radiiA, fadesA),
                new(2, 1, 3, 0.5f, rBranch, rBranch, 40f, ptsB, radiiB, fadesB)
            };

            var graph = new VascularTopologyGraph(nodes, edges, IsTree: true);

            var problem = new VascularProblemSpec(
                Name: "Synthetic3DYJunction",
                Inlets: new[]
                {
                    new VascularPort("inlet", pInlet, Vector3.UnitX, rTrunk, 1.0f)
                },
                Outlets: new[]
                {
                    new VascularPort("outlet_a", pOutA, -dirA1, rBranch, 0.5f),
                    new VascularPort("outlet_b", pOutB, -dirB1, rBranch, 0.5f)
                },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-20f, -40f, -30f), new Vector3(80f, 40f, 30f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: section,
                WallThicknessEvaluator: r => MathF.Max(1.6f, 0.35f * r),
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            // Compute expected R_mask at junction for fluid (same formula as VascularVoxelBuilder)
            float rFilletFluid = Math.Clamp(0.35f * rBranch, 0.8f, 2.2f);
            float rMaskFluid = 2.0f * rTrunk + 0.5f * rFilletFluid;

            // Probe 1: Straight trunk midpoint (x = 12 mm, safely outside inlet fade & junction R_mask)
            int straightIdx = 24;
            var probeStraight = new SliceProbe(
                "StraightTrunk",
                trunkPts[straightIdx],
                Vector3.UnitX,
                rTrunk,
                trunkFades[straightIdx]);

            // Probe 2: Curved/rising 3D Branch A midpoint
            int curvedIdx = ptsA.Count / 2;
            Vector3 curvedTan = Vector3.Normalize(ptsA[curvedIdx + 1] - ptsA[curvedIdx - 1]);
            var probeCurved = new SliceProbe(
                "CurvedRisingBranchA",
                ptsA[curvedIdx],
                curvedTan,
                radiiA[curvedIdx],
                fadesA[curvedIdx]);

            // Probe 3: Cut right near R_mask of the junction on the trunk (x = trunkLen - (R_mask + 0.8 mm))
            float nearMaskX = MathF.Max(8.0f, trunkLen - (rMaskFluid + 0.8f));
            int nearMaskIdx = Math.Clamp((int)MathF.Round((nearMaskX / trunkLen) * (trunkSamples - 1)), 1, trunkSamples - 2);
            var probeNearMask = new SliceProbe(
                "NearJunctionRMask",
                trunkPts[nearMaskIdx],
                Vector3.UnitX,
                rTrunk,
                trunkFades[nearMaskIdx]);

            return (graph, problem, new[] { probeStraight, probeCurved, probeNearMask }, rMaskFluid);
        }

        private static void SampleCubicHermite(
            Vector3 p0,
            Vector3 p1,
            Vector3 m0,
            Vector3 m1,
            int samples,
            float radiusMm,
            out List<Vector3> pts,
            out List<float> radii,
            out List<float> fades)
        {
            pts = new List<Vector3>(samples);
            radii = new List<float>(samples);
            fades = new List<float>(samples);

            for (int i = 0; i < samples; i++)
            {
                float t = i / (float)(samples - 1);
                float t2 = t * t;
                float t3 = t2 * t;
                float h00 = 2f * t3 - 3f * t2 + 1f;
                float h10 = t3 - 2f * t2 + t;
                float h01 = -2f * t3 + 3f * t2;
                float h11 = t3 - t2;

                pts.Add(h00 * p0 + h10 * m0 + h01 * p1 + h11 * m1);
                radii.Add(radiusMm);
                // Keep interior fade = 1.0 near junction and middle, fade to 0 only at outlet port
                float outletFade = 1.0f - CrossSectionSpec.SmoothStep((t - 0.85f) / 0.15f);
                fades.Add(outletFade);
            }
        }

        private static float MeasureCrossSectionRmsMm(
            IReadOnlyList<StlTriangle> triangles,
            Vector3 center,
            Vector3 tangent,
            float fluidRadiusMm,
            float endCircularFade,
            CrossSectionSpec section,
            out int matchedRays)
        {
            Vector3 tUnit = Vector3.Normalize(tangent);
            Vector3 refAxis = MathF.Abs(Vector3.Dot(tUnit, Vector3.UnitZ)) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            Vector3 e1 = Vector3.Normalize(refAxis - Vector3.Dot(refAxis, tUnit) * tUnit);
            Vector3 e2 = Vector3.Normalize(Vector3.Cross(tUnit, e1));

            float maxCaptureRadius = 2.2f * fluidRadiusMm * section.MaxRadiusFactor;
            float maxCaptureRadiusSq = maxCaptureRadius * maxCaptureRadius;

            // Collect 2D intersection segments of the mesh with the plane (center, tUnit)
            var segments = new List<(Vector2 A, Vector2 B)>();
            Span<Vector3> hits = stackalloc Vector3[3];

            foreach (StlTriangle tri in triangles)
            {
                float dA = Vector3.Dot(tri.A - center, tUnit);
                float dB = Vector3.Dot(tri.B - center, tUnit);
                float dC = Vector3.Dot(tri.C - center, tUnit);

                if ((dA > 0f && dB > 0f && dC > 0f) || (dA < 0f && dB < 0f && dC < 0f))
                    continue;

                int hitCount = 0;

                TryAddPlaneCrossing(tri.A, tri.B, dA, dB, hits, ref hitCount);
                TryAddPlaneCrossing(tri.B, tri.C, dB, dC, hits, ref hitCount);
                TryAddPlaneCrossing(tri.C, tri.A, dC, dA, hits, ref hitCount);

                if (hitCount < 2)
                    continue;

                Vector3 p0 = hits[0] - center;
                Vector3 p1 = hits[1] - center;
                if (p0.LengthSquared() > maxCaptureRadiusSq && p1.LengthSquared() > maxCaptureRadiusSq)
                    continue;

                Vector2 a2 = new(Vector3.Dot(p0, e1), Vector3.Dot(p0, e2));
                Vector2 b2 = new(Vector3.Dot(p1, e1), Vector3.Dot(p1, e2));
                if (Vector2.DistanceSquared(a2, b2) > 1e-10f)
                    segments.Add((a2, b2));
            }

            const int RayCount = 72;
            double sumSqErr = 0.0;
            matchedRays = 0;

            for (int k = 0; k < RayCount; k++)
            {
                float phi = k * (2.0f * MathF.PI / RayCount);
                float cos = MathF.Cos(phi);
                float sin = MathF.Sin(phi);
                Vector2 rayDir = new(cos, sin);

                float bestDist = float.PositiveInfinity;
                foreach ((Vector2 a, Vector2 b) in segments)
                {
                    if (TryIntersectRaySegment(rayDir, a, b, out float dist) &&
                        dist > 0.1f * fluidRadiusMm &&
                        dist < bestDist)
                    {
                        bestDist = dist;
                    }
                }

                if (!float.IsFinite(bestDist))
                    continue;

                Vector3 dirWorld = cos * e1 + sin * e2;
                float rAnalytic = section.Radius(fluidRadiusMm, dirWorld, tUnit, endCircularFade);
                double err = bestDist - rAnalytic;
                sumSqErr += err * err;
                matchedRays++;
            }

            return matchedRays > 0 ? (float)Math.Sqrt(sumSqErr / matchedRays) : float.PositiveInfinity;
        }

        private static void TryAddPlaneCrossing(
            Vector3 p0,
            Vector3 p1,
            float d0,
            float d1,
            Span<Vector3> hits,
            ref int hitCount)
        {
            if (hitCount >= 2)
                return;

            if (MathF.Abs(d0) < 1e-6f && MathF.Abs(d1) < 1e-6f)
                return;

            if ((d0 >= 0f && d1 < 0f) || (d0 < 0f && d1 >= 0f) ||
                (d0 > 0f && d1 <= 0f) || (d0 <= 0f && d1 > 0f))
            {
                float denom = d0 - d1;
                if (MathF.Abs(denom) < 1e-8f)
                    return;

                float t = Math.Clamp(d0 / denom, 0f, 1f);
                Vector3 hit = p0 + t * (p1 - p0);

                if (hitCount == 1 && Vector3.DistanceSquared(hits[0], hit) < 1e-10f)
                    return;

                hits[hitCount++] = hit;
            }
        }

        private static bool TryIntersectRaySegment(Vector2 rayDir, Vector2 a, Vector2 b, out float tRay)
        {
            // Solve t * rayDir = a + u * (b - a), with t > 0 and u in [0, 1]
            Vector2 s = b - a;
            float denom = rayDir.X * s.Y - rayDir.Y * s.X;
            if (MathF.Abs(denom) < 1e-8f)
            {
                tRay = 0f;
                return false;
            }

            // a x s = a.X * s.Y - a.Y * s.X
            float t = (a.X * s.Y - a.Y * s.X) / denom;
            float u = (a.X * rayDir.Y - a.Y * rayDir.X) / denom;

            if (t > 0f && u >= -1e-4f && u <= 1.0001f)
            {
                tRay = t;
                return true;
            }

            tRay = 0f;
            return false;
        }

        internal static List<StlTriangle> ExtractCleanTriangles(Voxels voxels)
        {
            using Mesh mesh = new(voxels);
            return PicoGkMeshMetrics.ToTriangles(mesh)
                .Where(t => t.A != t.B && t.B != t.C && t.C != t.A)
                .ToList();
        }

        internal static int CountConnectedComponents(IReadOnlyList<StlTriangle> triangles)
        {
            if (triangles.Count == 0)
                return 0;

            var vertexToId = new Dictionary<(int, int, int), int>(triangles.Count);
            var parent = new List<int>(triangles.Count);

            int GetOrAdd(Vector3 v)
            {
                var key = (
                    BitConverter.SingleToInt32Bits(v.X == 0f ? 0f : v.X),
                    BitConverter.SingleToInt32Bits(v.Y == 0f ? 0f : v.Y),
                    BitConverter.SingleToInt32Bits(v.Z == 0f ? 0f : v.Z));
                if (!vertexToId.TryGetValue(key, out int id))
                {
                    id = parent.Count;
                    vertexToId[key] = id;
                    parent.Add(id);
                }
                return id;
            }

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            void Union(int a, int b)
            {
                int ra = Find(a);
                int rb = Find(b);
                if (ra != rb)
                    parent[ra] = rb;
            }

            foreach (StlTriangle tri in triangles)
            {
                int a = GetOrAdd(tri.A);
                int b = GetOrAdd(tri.B);
                int c = GetOrAdd(tri.C);
                Union(a, b);
                Union(b, c);
            }

            var roots = new HashSet<int>();
            for (int i = 0; i < parent.Count; i++)
                roots.Add(Find(i));
            return roots.Count;
        }

        internal static void RunPicoGk(float voxelSizeMm, Action body)
        {
            Exception? captured = null;
            var kernel = new PicoGkKernel();
            kernel.RunHosted(voxelSizeMm, () =>
            {
                try
                {
                    body();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });

            if (captured != null)
                ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }
}
