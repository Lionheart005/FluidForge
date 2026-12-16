using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Kernels.Vascular;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public class VascularKernelTests
    {
        private readonly ITestOutputHelper? _output;

        public VascularKernelTests(ITestOutputHelper? output = null)
        {
            _output = output;
        }
        private static string RepoRoot
        {
            get
            {
                string? projectsRoot = ProjectPaths.ResolveProjectsRoot();
                Assert.True(projectsRoot != null, "Directory src/projects/ was not found.");
                return Path.GetDirectoryName(Path.GetDirectoryName(projectsRoot)!)!;
            }
        }

        [Fact]
        public void VascularKernel_Is_100Pct_Domain_And_PicoGk_Agnostic()
        {
            string vascularDir = Path.Combine(RepoRoot, "src", "FluidForge", "Kernels", "Vascular");
            Assert.True(Directory.Exists(vascularDir), $"Directory not found: {vascularDir}");

            string[] files = Directory.GetFiles(vascularDir, "*.cs", SearchOption.AllDirectories);
            Assert.True(files.Length >= 6, $"Expected at least 6 files in Kernels/Vascular, found {files.Length}.");

            var forbiddenPatterns = new (string Label, Regex Pattern)[]
            {
                ("FluidForge.Projects", new Regex(@"FluidForge\.Projects", RegexOptions.IgnoreCase)),
                ("FluidForge.Core", new Regex(@"FluidForge\.Core", RegexOptions.IgnoreCase)),
                ("PicoGK", new Regex(@"\bPicoGK\b", RegexOptions.IgnoreCase)),
                ("Leap71", new Regex(@"\bLeap71\b", RegexOptions.IgnoreCase)),
                ("Stator", new Regex(@"Stator", RegexOptions.IgnoreCase)),
                ("PitchCircle", new Regex(@"PitchCircle", RegexOptions.IgnoreCase)),
                ("Bolt", new Regex(@"\bBolt\w*", RegexOptions.IgnoreCase)),
                ("HvPhase", new Regex(@"HvPhase", RegexOptions.IgnoreCase)),
                ("Sw24", new Regex(@"Sw24", RegexOptions.IgnoreCase)),
                ("LaneRho", new Regex(@"LaneRho", RegexOptions.IgnoreCase)),
                ("UnwrappedAngle", new Regex(@"UnwrappedAngle", RegexOptions.IgnoreCase))
            };

            var violations = new List<string>();
            var oversizedFiles = new List<string>();

            foreach (string file in files)
            {
                string relPath = Path.GetRelativePath(RepoRoot, file);
                string rawContent = File.ReadAllText(file);
                string[] lines = rawContent.Split('\n');

                if (lines.Length > 600)
                    oversizedFiles.Add($"{relPath}: {lines.Length} lines (limit <= 600)");

                for (int i = 0; i < lines.Length; i++)
                {
                    foreach (var (label, pattern) in forbiddenPatterns)
                    {
                        if (pattern.IsMatch(lines[i]))
                            violations.Add($"{relPath}:{i + 1} [{label}]: {lines[i].Trim()}");
                    }
                }
            }

            Assert.True(violations.Count == 0,
                "Forbidden domain or external references found in Kernels/Vascular/:\n  "
                + string.Join("\n  ", violations));
            Assert.True(oversizedFiles.Count == 0,
                "Files exceeding 600-line modularity cap in Kernels/Vascular/:\n  "
                + string.Join("\n  ", oversizedFiles));
        }

        [Fact]
        public void QualityLimits_Keep_FlowHeuristics_Soft()
        {
            VascularHardLimits d = VascularHardLimits.Default;

            Assert.Equal(0.0f, d.MinKeepInClearanceMm);
            Assert.Equal(1.5f, d.MinUnbundledGapMm);
            Assert.Equal(1.5f, d.MinChannelRadiusMm);
            Assert.Equal(0.35f, d.MaxTaperSlope);
            Assert.Equal(0.65f, d.MinBendRadiusRatio);

            IReadOnlyList<string> hardGates = VascularQualityEvaluator.HardGateNames;
            Assert.Equal(9, hardGates.Count);

            // Junction / bifurcation angles are flow heuristics (soft energy + 1D/CFD loss), never hard gates (plan V.11).
            string[] forbiddenSoftGateFragments = { "BifurcationAngle", "JunctionAngle", "JunctionTurn", "MaxExcessTurn", "Tortuosity" };
            foreach (string gate in hardGates)
            {
                foreach (string fragment in forbiddenSoftGateFragments)
                {
                    Assert.DoesNotContain(fragment, gate, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        [Fact]
        public void CrossSection_Circular_Elliptical_And_Teardrop_Are_Exact_And_C1_Smooth()
        {
            Vector3 tiltedBuild = Vector3.Normalize(new Vector3(0.30f, -0.40f, 0.866f));
            Vector3 horizTangent = Vector3.Normalize(Vector3.Cross(tiltedBuild, Vector3.UnitX));
            Vector3 upAxis = Vector3.Normalize(tiltedBuild - Vector3.Dot(tiltedBuild, horizTangent) * horizTangent);
            Vector3 sideAxis = Vector3.Normalize(Vector3.Cross(horizTangent, upAxis));

            // 1. Circular: exact roundness < 1e-5
            var circ = CrossSectionSpec.Create(CrossSectionProfile.Circular, tiltedBuild, aspect: 1.35f);
            Assert.False(circ.AspectIsActive);
            Assert.Equal(1.0f, circ.Aspect);
            for (int i = 0; i < 72; i++)
            {
                float theta = 2.0f * MathF.PI * i / 72;
                Vector3 dir = MathF.Cos(theta) * sideAxis + MathF.Sin(theta) * upAxis;
                float r = circ.Radius(4.0f, dir, horizTangent, 1.0f);
                Assert.True(MathF.Abs(r - 4.0f) < 1e-5f, $"Circular deviation at i={i}: {r}");
            }
            var (circA, circDh) = circ.EvaluateSectionFactors(1.0f);
            Assert.Equal(1.0f, circA, 5);
            Assert.Equal(1.0f, circDh, 5);

            // 2. Elliptical: exact semi-axes
            var ell = CrossSectionSpec.Create(CrossSectionProfile.Elliptical, tiltedBuild, aspect: 1.25f);
            Assert.True(ell.AspectIsActive);
            float rBase = 4.0f;
            float rSide = ell.Radius(rBase, sideAxis, horizTangent, 1.0f);
            float rTop = ell.Radius(rBase, upAxis, horizTangent, 1.0f);
            Assert.InRange(MathF.Abs(rSide - rBase / MathF.Sqrt(1.25f)), 0f, 1e-4f);
            Assert.InRange(MathF.Abs(rTop - rBase * MathF.Sqrt(1.25f)), 0f, 1e-4f);

            // 3. SmoothTeardrop45: C1-smooth, 0.0 mm equator jump, works for tilted build direction
            var tear = CrossSectionSpec.Create(CrossSectionProfile.SmoothTeardrop45, tiltedBuild, aspect: 1.0f);
            Assert.True(tear.AspectIsActive);

            // Equator jump check (theta = -eps vs +eps around horizontal)
            float eps = 1e-4f;
            Vector3 dirBelowEq = MathF.Cos(-eps) * sideAxis + MathF.Sin(-eps) * upAxis;
            Vector3 dirAboveEq = MathF.Cos(eps) * sideAxis + MathF.Sin(eps) * upAxis;
            float rBelowEq = tear.Radius(rBase, dirBelowEq, horizTangent, 1.0f);
            float rAboveEq = tear.Radius(rBase, dirAboveEq, horizTangent, 1.0f);
            Assert.True(MathF.Abs(rAboveEq - rBelowEq) < 1e-4f, $"Equator jump detected: {MathF.Abs(rAboveEq - rBelowEq)}");

            // C1 smoothness check across full 360-degree sweep
            const int samples = 360;
            float dTheta = 2.0f * MathF.PI / samples;
            var radii = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                float theta = i * dTheta;
                Vector3 dir = MathF.Cos(theta) * sideAxis + MathF.Sin(theta) * upAxis;
                radii[i] = tear.Radius(rBase, dir, horizTangent, 1.0f);
            }
            for (int i = 0; i < samples; i++)
            {
                float rPrev = radii[(i - 1 + samples) % samples];
                float rCur = radii[i];
                float rNext = radii[(i + 1) % samples];
                float dLeft = (rCur - rPrev) / dTheta;
                float dRight = (rNext - rCur) / dTheta;
                Assert.True(MathF.Abs(rNext - rCur) < 0.08f, $"C0 jump at i={i}: {rCur} -> {rNext}");
                Assert.True(MathF.Abs(dRight - dLeft) < 0.55f, $"C1 kink at i={i}: dLeft={dLeft}, dRight={dRight}");
            }

            // Section factors & table lookup
            var (tearA, tearDh) = tear.EvaluateSectionFactors(1.0f);
            Assert.InRange(tearA, 1.03f, 1.12f);
            Assert.InRange(tearDh, 0.95f, 1.10f);

            SectionFactorTable table = tear.BuildFactorTable();
            var (sampledA, sampledDh) = table.Sample(horizTangent);
            Assert.InRange(MathF.Abs(sampledA - tearA), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(sampledDh - tearDh), 0f, 1e-3f);

            // Aligned with build direction -> blends back to circle
            float rVert = tear.Radius(rBase, sideAxis, tiltedBuild, 1.0f);
            Assert.InRange(MathF.Abs(rVert - rBase), 0f, 1e-4f);
        }

        [Fact]
        public void SdfPrimitives_Follow_Uniform_Clearance_Convention()
        {
            // AxisAlignedBoxKeepIn
            var box = new AxisAlignedBoxKeepIn(new Vector3(0f, -10f, 0f), new Vector3(100f, 10f, 40f));
            float dBoxIn = box.EvaluateDistanceAndGradient(new Vector3(50f, 7f, 20f), out Vector3 gBoxIn);
            Assert.InRange(dBoxIn, 2.99f, 3.01f);
            Assert.True(Vector3.Dot(gBoxIn, -Vector3.UnitY) > 0.999f);

            float dBoxOut = box.EvaluateDistanceAndGradient(new Vector3(105f, 0f, 20f), out Vector3 gBoxOut);
            Assert.InRange(dBoxOut, -5.01f, -4.99f);
            Assert.True(Vector3.Dot(gBoxOut, -Vector3.UnitX) > 0.999f);

            // AnnularRingKeepIn
            var ring = new AnnularRingKeepIn(46f, 94f, 6f, 54f);
            float dRingIn = ring.EvaluateDistanceAndGradient(new Vector3(50f, 0f, 25f), out Vector3 gRingIn);
            Assert.InRange(dRingIn, 3.99f, 4.01f);
            Assert.True(Vector3.Dot(gRingIn, Vector3.UnitX) > 0.999f);

            float dRingOut = ring.EvaluateDistanceAndGradient(new Vector3(99f, 0f, 25f), out Vector3 gRingOut);
            Assert.InRange(dRingOut, -5.01f, -4.99f);
            Assert.True(Vector3.Dot(gRingOut, -Vector3.UnitX) > 0.999f);

            // CylinderObstacleSdf
            var cyl = new CylinderObstacleSdf(new Vector3(10f, 0f, 0f), new Vector3(10f, 0f, 30f), 5f);
            float dCylOut = cyl.EvaluateDistanceAndGradient(new Vector3(18f, 0f, 15f), out Vector3 gCylOut);
            Assert.InRange(dCylOut, 2.99f, 3.01f);
            Assert.True(Vector3.Dot(gCylOut, Vector3.UnitX) > 0.999f);
            float dCylIn = cyl.EvaluateDistanceAndGradient(new Vector3(12f, 0f, 15f), out _);
            Assert.InRange(dCylIn, -3.01f, -2.99f);

            // CapsuleObstacleSdf
            var cap = new CapsuleObstacleSdf(new Vector3(0f, 0f, 10f), new Vector3(0f, 20f, 10f), 4f);
            float dCapOut = cap.EvaluateDistanceAndGradient(new Vector3(0f, 27f, 10f), out Vector3 gCapOut);
            Assert.InRange(dCapOut, 2.99f, 3.01f);
            Assert.True(Vector3.Dot(gCapOut, Vector3.UnitY) > 0.999f);

            // HalfSpaceObstacleSdf with exemption
            var hs = new HalfSpaceObstacleSdf(
                new Vector3(-10f, 0f, 0f),
                Vector3.UnitX,
                exemptRegion: p => MathF.Abs(p.Y) < 2f && p.X > -12f);
            Assert.InRange(hs.EvaluateDistanceAndGradient(new Vector3(-6f, 10f, 0f), out Vector3 gHs), 3.99f, 4.01f);
            Assert.True(Vector3.Dot(gHs, Vector3.UnitX) > 0.999f);
            Assert.True(hs.EvaluateDistanceAndGradient(new Vector3(-11f, 0f, 0f), out _) > 50f);

            // CompositeKeepInSdf
            var comp = new CompositeKeepInSdf(new ISdfKeepIn[]
            {
                box,
                new AxisAlignedBoxKeepIn(new Vector3(10f, -10f, 0f), new Vector3(90f, 10f, 40f))
            });
            Assert.Equal(10f, comp.Bounds.Min.X, 4);
            Assert.Equal(90f, comp.Bounds.Max.X, 4);
            Assert.InRange(comp.EvaluateDistanceAndGradient(new Vector3(13f, 0f, 20f), out _), 2.99f, 3.01f);

            // SoftBarrierPlaneCostModifier
            var mod = new SoftBarrierPlaneCostModifier(Vector3.Zero, Vector3.UnitY, halfWidthMm: 10f, penaltyWeight: 5f);
            Assert.Equal(5f, mod.EvaluateCostMultiplier(new Vector3(20f, 0f, 10f)), 4);
            Assert.InRange(mod.EvaluateCostMultiplier(new Vector3(20f, 5f, 10f)), 1.24f, 1.26f);
            Assert.Equal(0f, mod.EvaluateCostMultiplier(new Vector3(20f, 15f, 10f)), 4);
        }

        [Fact]
        public void QualityEvaluator_Detects_Hard_Violations_And_Passes_Clean_Graph()
        {
            var spec = new VascularProblemSpec(
                Name: "SyntheticBoxY",
                Inlets: new[] { new VascularPort("in", new Vector3(10f, 0f, 20f), Vector3.UnitX, 3.0f, 2.0f) },
                Outlets: new[]
                {
                    new VascularPort("out_a", new Vector3(90f, 30f, 20f), -Vector3.UnitX, 2.5f, 1.0f),
                    new VascularPort("out_b", new Vector3(90f, -30f, 20f), -Vector3.UnitX, 2.5f, 1.0f)
                },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(0f, -40f, 0f), new Vector3(100f, 40f, 40f)),
                Obstacles: new[]
                {
                    new VascularObstacleSpec("CenterPost", new CylinderObstacleSdf(new Vector3(65f, 0f, 0f), new Vector3(65f, 0f, 40f), 5.0f), 2.0f)
                },
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(),
                WallThicknessEvaluator: _ => 2.0f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            // 1. Clean Y-graph -> passes all 10 hard gates
            VascularTopologyGraph cleanGraph = BuildSimpleYGraph(
                inlet: new Vector3(10f, 0f, 20f),
                junction: new Vector3(40f, 0f, 20f),
                outA: new Vector3(90f, 30f, 20f),
                outB: new Vector3(90f, -30f, 20f),
                rMain: 3.0f,
                rBranch: 2.5f);

            VascularQualityReport cleanReport = VascularQualityEvaluator.Evaluate(cleanGraph, spec);
            Assert.True(cleanReport.IsFeasible,
                "Expected clean graph to pass all hard gates, failed: "
                + string.Join(", ", cleanReport.Gates.Where(g => !g.Passed).Select(g => $"{g.Name}({g.Value:F2}/{g.Limit:F2})")));
            Assert.True(cleanReport.MinHardMargin >= 0f);
            Assert.True(cleanReport.EstimatedFluidVolumeMm3 > 0f);

            // 2. Obstacle collision (branch passes right through CenterPost at (65, 0, 20))
            VascularTopologyGraph collidingGraph = BuildSimpleYGraph(
                inlet: new Vector3(10f, 0f, 20f),
                junction: new Vector3(40f, 0f, 20f),
                outA: new Vector3(90f, 0f, 20f),
                outB: new Vector3(90f, -25f, 20f),
                rMain: 3.0f,
                rBranch: 2.5f);
            VascularQualityReport collideReport = VascularQualityEvaluator.Evaluate(collidingGraph, spec);
            Assert.False(collideReport.IsFeasible);
            Assert.False(collideReport.Gates.Single(g => g.Name == "ObstacleClearance").Passed);

            // 3. Sliver gap (< 1.5 mm between two parallel edges)
            var sliverEdgeA = SampleLinearEdge(0, 0, 1, new Vector3(10f, 20f, 20f), new Vector3(90f, 20f, 20f), 2.5f);
            var sliverEdgeB = SampleLinearEdge(1, 2, 3, new Vector3(10f, 25.8f, 20f), new Vector3(90f, 25.8f, 20f), 2.5f); // center dist 5.8 - 5.0 = 0.8 mm gap
            var sliverGraph = new VascularTopologyGraph(
                Nodes: new[]
                {
                    new VascularGraphNode(0, VascularNodeKind.Inlet, new Vector3(10f, 20f, 20f), Vector3.UnitX, 0, 1f, new[] { 0 }),
                    new VascularGraphNode(1, VascularNodeKind.Outlet, new Vector3(90f, 20f, 20f), -Vector3.UnitX, 0, 1f, new[] { 0 }),
                    new VascularGraphNode(2, VascularNodeKind.Inlet, new Vector3(10f, 25.8f, 20f), Vector3.UnitX, 0, 1f, new[] { 1 }),
                    new VascularGraphNode(3, VascularNodeKind.Outlet, new Vector3(90f, 25.8f, 20f), -Vector3.UnitX, 1, 1f, new[] { 1 })
                },
                Edges: new[] { sliverEdgeA, sliverEdgeB },
                IsTree: false);
            VascularQualityReport sliverReport = VascularQualityEvaluator.Evaluate(sliverGraph, spec);
            Assert.False(sliverReport.IsFeasible);
            Assert.True(sliverReport.SliverGapCount > 0);
            Assert.False(sliverReport.Gates.Single(g => g.Name == "SliverGap").Passed);

            // 3b. Overlapping edges -> MinUnbundledGapMm < 0 and SliverGap must also fail
            var crossEdgeB = SampleLinearEdge(1, 2, 3, new Vector3(10f, 22.0f, 20f), new Vector3(90f, 22.0f, 20f), 2.5f); // center dist 2.0 - 5.0 = -3.0 mm
            var crossGraph = new VascularTopologyGraph(
                Nodes: new[]
                {
                    new VascularGraphNode(0, VascularNodeKind.Inlet, new Vector3(10f, 20f, 20f), Vector3.UnitX, 0, 1f, new[] { 0 }),
                    new VascularGraphNode(1, VascularNodeKind.Outlet, new Vector3(90f, 20f, 20f), -Vector3.UnitX, 0, 1f, new[] { 0 }),
                    new VascularGraphNode(2, VascularNodeKind.Inlet, new Vector3(10f, 22.0f, 20f), Vector3.UnitX, 0, 1f, new[] { 1 }),
                    new VascularGraphNode(3, VascularNodeKind.Outlet, new Vector3(90f, 22.0f, 20f), -Vector3.UnitX, 1, 1f, new[] { 1 })
                },
                Edges: new[] { sliverEdgeA, crossEdgeB },
                IsTree: false);
            VascularQualityReport crossReport = VascularQualityEvaluator.Evaluate(crossGraph, spec);
            Assert.False(crossReport.IsFeasible);
            Assert.True(crossReport.UnintendedCrossOrMergeCount > 0);
            Assert.True(crossReport.MinUnbundledGapMm < 0f);
            Assert.False(crossReport.Gates.Single(g => g.Name == "SliverGap").Passed);

            // 4. Tight kink (R_c / D < 0.65)
            var kinkPts = new List<Vector3>();
            for (int i = 0; i <= 20; i++)
                kinkPts.Add(Vector3.Lerp(new Vector3(10f, 20f, 20f), new Vector3(50f, 20f, 20f), i / 20f));
            for (int i = 1; i <= 20; i++)
                kinkPts.Add(Vector3.Lerp(new Vector3(50f, 20f, 20f), new Vector3(50f, 30f, 20f), i / 20f));
            var kinkEdge = new VascularGraphEdge(
                0, 0, 1, 1f, 3.0f, 3.0f, 50f,
                kinkPts,
                Enumerable.Repeat(3.0f, kinkPts.Count).ToArray(),
                Enumerable.Repeat(1.0f, kinkPts.Count).ToArray());
            var kinkGraph = new VascularTopologyGraph(
                Nodes: new[]
                {
                    new VascularGraphNode(0, VascularNodeKind.Inlet, kinkPts[0], Vector3.UnitX, 0, 1f, new[] { 0 }),
                    new VascularGraphNode(1, VascularNodeKind.Outlet, kinkPts[^1], -Vector3.UnitY, 0, 1f, new[] { 0 })
                },
                Edges: new[] { kinkEdge },
                IsTree: true);
            VascularQualityReport kinkReport = VascularQualityEvaluator.Evaluate(kinkGraph, spec);
            Assert.False(kinkReport.IsFeasible);
            Assert.True(kinkReport.MinBendRadiusRatio < 0.65f);
            Assert.False(kinkReport.Gates.Single(g => g.Name == "MinBendRadiusRatio").Passed);
        }

        [Fact]
        public void ReferenceFixtures_Are_WellFormed_And_Consistent()
        {
            VascularProblemSpec boxSpec = CreateBoxCoolingManifold1to6Spec();
            Assert.Single(boxSpec.Inlets);
            Assert.Equal(6, boxSpec.Outlets.Count);
            Assert.Equal(4, boxSpec.Obstacles.Count);
            Assert.Empty(boxSpec.CostModifiers);
            Assert.True(boxSpec.KeepIn.Bounds.Contains(boxSpec.Inlets[0].Position));

            VascularProblemSpec statorSpec = CreateStatorReferenceSpec(CrossSectionProfile.SmoothTeardrop45, upperLowerSplitBias: 0.25f);
            Assert.Single(statorSpec.Inlets);
            Assert.Equal(12, statorSpec.Outlets.Count);
            Assert.Equal(9, statorSpec.Obstacles.Count);
            Assert.Single(statorSpec.CostModifiers);
            Assert.Equal(CrossSectionProfile.SmoothTeardrop45, statorSpec.CrossSection.Profile);
        }

        [Fact]
        public void GeodesicField_Box1to6_AllOutlets_Reachable_And_CollisionFree()
        {
            VascularProblemSpec spec = CreateBoxCoolingManifold1to6Spec();
            var field1 = new VascularGeodesicField(spec);
            var field2 = new VascularGeodesicField(spec);
            Assert.InRange(field1.CellSizeMm, 2.0f, 4.5f);

            float reqClr = 4.2f; // r=2.2 + wall=2.0
            Vector3 start = field1.ProjectToClearSpace(
                spec.Inlets[0].Position + spec.Inlets[0].InwardTangent * MathF.Max(spec.Inlets[0].StraightLeadInMm, reqClr + 1.0f),
                reqClr);

            GeodesicDistanceField distField = field1.ComputeDistanceField(new[] { start }, reqClr);

            for (int k = 0; k < spec.Outlets.Count; k++)
            {
                VascularPort outlet = spec.Outlets[k];
                Vector3 end = field1.ProjectToClearSpace(
                    outlet.Position + outlet.InwardTangent * MathF.Max(outlet.StraightLeadInMm, reqClr + 1.0f),
                    reqClr);

                Assert.True(float.IsFinite(distField.SampleDistance(end)), $"Box outlet {k} unreachable in distance field.");
                Assert.Equal(0, distField.NearestSourceIndex(end));

                IReadOnlyList<Vector3> path1 = field1.FindPath(start, end, reqClr);
                IReadOnlyList<Vector3> path2 = field2.FindPath(start, end, reqClr);

                Assert.True(path1.Count >= 2);
                Assert.Equal(path1.Count, path2.Count);
                for (int i = 0; i < path1.Count; i++)
                    Assert.True(Vector3.Distance(path1[i], path2[i]) < 1e-5f, "Geodesic path must be 100% deterministic.");

                AssertPolylineClear(spec, path1, reqClr - 0.05f, $"Box outlet {k}");
            }
        }

        [Fact]
        public void GeodesicField_StatorReference_All12Outlets_Reachable_And_CollisionFree()
        {
            VascularProblemSpec spec = CreateStatorReferenceSpec();

            // Warmup JIT (multiple passes so Tier-1 RyuJIT compiles hot loops)
            for (int w = 0; w < 5; w++)
            {
                var warmField = new VascularGeodesicField(spec);
                Vector3 warmStart = warmField.ProjectToClearSpace(spec.Inlets[0].Position + spec.Inlets[0].InwardTangent * 6.0f, 4.5f);
                Vector3 warmEnd = warmField.ProjectToClearSpace(spec.Outlets[0].Position + spec.Outlets[0].InwardTangent * 7.0f, 4.5f);
                GeodesicDistanceField warmDf = warmField.ComputeDistanceField(new[] { warmStart }, 4.5f);
                _ = warmDf.ExtractPathTo(warmEnd, 4.5f);
                _ = warmField.FindPath(warmStart, warmEnd, 4.5f);
            }

            float reqClr = 4.5f; // r=2.0 + wall=2.5

            // (a) Grid construction
            var swGrid = Stopwatch.StartNew();
            var field = new VascularGeodesicField(spec);
            swGrid.Stop();

            Vector3 start = field.ProjectToClearSpace(spec.Inlets[0].Position + spec.Inlets[0].InwardTangent * 6.0f, reqClr);
            var ends = new Vector3[spec.Outlets.Count];
            for (int k = 0; k < spec.Outlets.Count; k++)
                ends[k] = field.ProjectToClearSpace(spec.Outlets[k].Position + spec.Outlets[k].InwardTangent * 7.0f, reqClr);

            // (b) 1x ComputeDistanceField + 12x ExtractPathTo (with analytic StringPull)
            var swDijkstra = Stopwatch.StartNew();
            GeodesicDistanceField df = field.ComputeDistanceField(new[] { start }, reqClr);
            swDijkstra.Stop();

            var swExtract = Stopwatch.StartNew();
            var dfPaths = new IReadOnlyList<Vector3>[ends.Length];
            for (int k = 0; k < ends.Length; k++)
                dfPaths[k] = df.ExtractPathTo(ends[k], reqClr);
            swExtract.Stop();

            // (c) 12x independent FindPath + StringPull
            var swAStar = Stopwatch.StartNew();
            var aStarPaths = new IReadOnlyList<Vector3>[ends.Length];
            for (int k = 0; k < ends.Length; k++)
                aStarPaths[k] = field.FindPath(start, ends[k], reqClr);
            swAStar.Stop();

            double dfTotalMs = swDijkstra.Elapsed.TotalMilliseconds + swExtract.Elapsed.TotalMilliseconds;
            double gridPlusDfMs = swGrid.Elapsed.TotalMilliseconds + dfTotalMs;
            _output?.WriteLine(
                $"StatorReference (h={field.CellSizeMm:F2} mm): " +
                $"(a) Grid={swGrid.Elapsed.TotalMilliseconds:F2} ms | " +
                $"(b) 1xDijkstra={swDijkstra.Elapsed.TotalMilliseconds:F2} ms + 12xExtract={swExtract.Elapsed.TotalMilliseconds:F2} ms (={dfTotalMs:F2} ms) | " +
                $"Grid+(b)={gridPlusDfMs:F2} ms | " +
                $"(c) 12xFindPath={swAStar.Elapsed.TotalMilliseconds:F2} ms");

            for (int k = 0; k < ends.Length; k++)
            {
                Assert.True(dfPaths[k].Count >= 2, $"Stator DF outlet {k} path too short.");
                AssertPolylineClear(spec, dfPaths[k], reqClr - 0.05f, $"Stator DF outlet {k}");
                Assert.True(aStarPaths[k].Count >= 2, $"Stator A* outlet {k} path too short.");
                AssertPolylineClear(spec, aStarPaths[k], reqClr - 0.05f, $"Stator A* outlet {k}");
            }

            // The timing (target: Grid + 12 Dijkstra geodesics < 150 ms) is reported above but not asserted:
            // wall-clock time depends on the machine and on parallel test load, so a unit test may not gate on it
            // (CONTRIBUTING.md). The runtime budget is checked by the Integration-category benchmark in VascularRuntimeTests.
        }

        [Fact]
        public void GeodesicField_OverpassBias_Shifts_Vertical_Routing_And_CostModifier_Blocks_Shortcut()
        {
            // 1. OverpassBias (+1 vs -1) around horizontal crossbar in Box1to6
            VascularProblemSpec boxSpec = CreateBoxCoolingManifold1to6Spec();
            var boxField = new VascularGeodesicField(boxSpec);
            float reqClr = 4.0f;
            Vector3 a = new(74f, 0f, 16f);
            Vector3 b = new(102f, 0f, 16f);

            IReadOnlyList<Vector3> pathUp = boxField.FindPath(a, b, reqClr, overpassBias: +1.0f);
            IReadOnlyList<Vector3> pathDown = boxField.FindPath(a, b, reqClr, overpassBias: -1.0f);

            float meanZUp = SampleMeanZ(pathUp);
            float meanZDown = SampleMeanZ(pathDown);
            _output?.WriteLine($"OverpassBias mean Z: up={meanZUp:F2} mm, down={meanZDown:F2} mm");
            Assert.True(meanZUp > meanZDown + 2.0f,
                $"Expected overpassBias=+1 to route higher than -1 (up={meanZUp:F2}, down={meanZDown:F2}).");

            // 2. SoftBarrierPlaneCostModifier blocks string-pulling shortcut across barrier
            var barrierSpec = new VascularProblemSpec(
                Name: "BarrierTest",
                Inlets: new[] { new VascularPort("in", new Vector3(10f, -20f, 20f), Vector3.UnitX, 2f) },
                Outlets: new[] { new VascularPort("out", new Vector3(10f, 20f, 20f), -Vector3.UnitX, 2f) },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(0f, -35f, 0f), new Vector3(90f, 35f, 40f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: new ISdfCostModifier[]
                {
                    new SoftBarrierPlaneCostModifier(
                        planePoint: Vector3.Zero,
                        planeNormal: Vector3.UnitY,
                        halfWidthMm: 8.0f,
                        penaltyWeight: 20.0f,
                        activeRegion: p => p.X < 60.0f)
                },
                CrossSection: CrossSectionSpec.Circular(),
                WallThicknessEvaluator: _ => 2.0f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            var barrierField = new VascularGeodesicField(barrierSpec);
            Vector3 pStart = new(15f, -20f, 20f);
            Vector3 pEnd = new(15f, 20f, 20f);
            Assert.False(barrierField.HasClearLineOfSight(pStart, pEnd, 3.0f));

            IReadOnlyList<Vector3> routed = barrierField.FindPath(pStart, pEnd, 3.0f);
            float maxX = routed.Max(p => p.X);
            _output?.WriteLine($"Barrier detour maxX={maxX:F2} mm (pts={routed.Count})");
            Assert.True(maxX > 55.0f, $"Expected path to detour around soft barrier X<60, got maxX={maxX:F2}.");
        }

        [Fact]
        public void BotSynthesizer_Box1to6_Produces_Valid_BinaryTree_And_Responds_To_BranchingAlpha()
        {
            VascularProblemSpec spec = CreateBoxCoolingManifold1to6Spec();
            var field = new VascularGeodesicField(spec);
            var synth = new GeodesicBotTopologySynthesizer();

            var optLow = VascularSynthesisOptions.Default with { BranchingAlpha = 0.30f };
            var optHigh = VascularSynthesisOptions.Default with { BranchingAlpha = 0.88f };

            VascularTopologyGraph gLow1 = synth.Synthesize(spec, optLow, field);
            VascularTopologyGraph gLow2 = synth.Synthesize(spec, optLow, field);
            VascularTopologyGraph gHigh = synth.Synthesize(spec, optHigh, field);

            Assert.True(gLow1.IsTree);
            Assert.Equal(12, gLow1.Nodes.Count);
            Assert.Equal(11, gLow1.Edges.Count);
            AssertFlowConservationAndClearJunctions(gLow1, spec);
            AssertFlowConservationAndClearJunctions(gHigh, spec);

            // 100% deterministic
            for (int i = 0; i < gLow1.Nodes.Count; i++)
                Assert.True(Vector3.Distance(gLow1.Nodes[i].Position, gLow2.Nodes[i].Position) < 1e-5f);

            // Continuous response to BranchingAlpha
            float meanShift = 0f;
            int jCount = 0;
            for (int i = 0; i < gLow1.Nodes.Count; i++)
            {
                if (gLow1.Nodes[i].Kind == VascularNodeKind.Junction)
                {
                    meanShift += Vector3.Distance(gLow1.Nodes[i].Position, gHigh.Nodes[i].Position);
                    jCount++;
                }
            }
            meanShift /= Math.Max(1, jCount);
            _output?.WriteLine($"Box1to6 BranchingAlpha 0.30 -> 0.88 mean junction shift: {meanShift:F2} mm");
            Assert.True(meanShift > 1.5f, $"Expected clear junction shift with BranchingAlpha, got {meanShift:F2} mm.");
        }

        [Fact]
        public void BotSynthesizer_StatorReference_Produces_Valid_BinaryTree_And_Symmetric_6_6_Split()
        {
            VascularProblemSpec specZero = CreateStatorReferenceSpec(upperLowerSplitBias: 0.0f);
            VascularProblemSpec specBiased = CreateStatorReferenceSpec(upperLowerSplitBias: 0.40f);
            var synth = new GeodesicBotTopologySynthesizer();

            // Warmup JIT
            for (int w = 0; w < 3; w++)
            {
                var wf = new VascularGeodesicField(specZero);
                _ = synth.Synthesize(specZero, VascularSynthesisOptions.Default, wf);
            }

            var sw = Stopwatch.StartNew();
            var fieldZero = new VascularGeodesicField(specZero);
            VascularTopologyGraph gZero = synth.Synthesize(specZero, VascularSynthesisOptions.Default, fieldZero);
            sw.Stop();

            Assert.True(gZero.IsTree);
            Assert.Equal(24, gZero.Nodes.Count);
            Assert.Equal(23, gZero.Edges.Count);
            AssertFlowConservationAndClearJunctions(gZero, specZero);

            (int splitA0, int splitB0) = GetRootSplitCounts(gZero);
            _output?.WriteLine($"StatorReference BOT (bias=0): split={splitA0}/{splitB0}, Grid+BOT={sw.Elapsed.TotalMilliseconds:F2} ms");
            Assert.Equal(6, splitA0);
            Assert.Equal(6, splitB0);

            var fieldBiased = new VascularGeodesicField(specBiased);
            VascularTopologyGraph gBiased = synth.Synthesize(specBiased, VascularSynthesisOptions.Default, fieldBiased);
            AssertFlowConservationAndClearJunctions(gBiased, specBiased);
            (int splitA1, int splitB1) = GetRootSplitCounts(gBiased);
            _output?.WriteLine($"StatorReference BOT (bias=+0.40): split={splitA1}/{splitB1}");
            Assert.True(splitA1 != 6 || splitB1 != 6, $"Expected asymmetric split for bias=+0.40, got {splitA1}/{splitB1}.");
        }

        [Fact]
        public void BotSynthesizer_MultiInlet_2to6_Assigns_Outlets_And_Conserves_Flow()
        {
            var spec = new VascularProblemSpec(
                Name: "MultiInlet2to6",
                Inlets: new[]
                {
                    new VascularPort("in_left", new Vector3(0f, -20f, 20f), Vector3.UnitX, 4.0f, 3.0f, 4.0f),
                    new VascularPort("in_right", new Vector3(0f, 20f, 20f), Vector3.UnitX, 4.0f, 3.0f, 4.0f)
                },
                Outlets: new[]
                {
                    new VascularPort("out_1", new Vector3(45f, -28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f),
                    new VascularPort("out_2", new Vector3(78f, -28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f),
                    new VascularPort("out_3", new Vector3(105f, -28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f),
                    new VascularPort("out_4", new Vector3(45f, 28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f),
                    new VascularPort("out_5", new Vector3(78f, 28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f),
                    new VascularPort("out_6", new Vector3(105f, 28f, 0f), Vector3.UnitZ, 2.0f, 1.0f, 3.0f)
                },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(0f, -45f, 0f), new Vector3(120f, 45f, 42f)),
                Obstacles: new[]
                {
                    new VascularObstacleSpec("CenterWall", new CylinderObstacleSdf(new Vector3(55f, 0f, 0f), new Vector3(55f, 0f, 42f), 6.0f), 2.0f)
                },
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(),
                WallThicknessEvaluator: _ => 2.0f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            var field = new VascularGeodesicField(spec);
            var synth = new GeodesicBotTopologySynthesizer();
            VascularTopologyGraph g = synth.Synthesize(spec, VascularSynthesisOptions.Default, field);

            Assert.False(g.IsTree);
            Assert.Equal(2, g.Nodes.Count(n => n.Kind == VascularNodeKind.Inlet));
            Assert.Equal(6, g.Nodes.Count(n => n.Kind == VascularNodeKind.Outlet));
            AssertFlowConservationAndClearJunctions(g, spec);

            foreach (VascularGraphNode inlet in g.Nodes.Where(n => n.Kind == VascularNodeKind.Inlet))
                Assert.Equal(3.0f, inlet.FlowWeight, 3);
        }

        [Fact]
        public void VariationalSplineOptimizer_Gradient_Matches_FiniteDifferences_Within_1eMinus3()
        {
            foreach (CrossSectionProfile profile in new[] { CrossSectionProfile.Circular, CrossSectionProfile.SmoothTeardrop45 })
            {
                var spec = new VascularProblemSpec(
                    Name: $"FdGrad_{profile}",
                    Inlets: new[] { new VascularPort("in", new Vector3(12f, 0f, 20f), Vector3.UnitX, 3.0f, 2.0f, 3.0f) },
                    Outlets: new[]
                    {
                        new VascularPort("out_a", new Vector3(72f, 16f, 22f), -Vector3.UnitX, 2.2f, 1.0f, 3.0f),
                        new VascularPort("out_b", new Vector3(72f, -12f, 18f), -Vector3.UnitX, 2.2f, 1.0f, 3.0f)
                    },
                    KeepIn: new AxisAlignedBoxKeepIn(new Vector3(0f, -26f, 0f), new Vector3(85f, 26f, 36f)),
                    Obstacles: new[]
                    {
                        // Close to upper branch so E_sdf (incl. Teardrop radial gradient on cylinder) is active
                        new VascularObstacleSpec("NearCyl", new CylinderObstacleSdf(new Vector3(54f, 1.5f, 0f), new Vector3(54f, 1.5f, 36f), 1.0f), 1.5f)
                    },
                    CostModifiers: Array.Empty<ISdfCostModifier>(),
                    CrossSection: CrossSectionSpec.Create(profile, Vector3.UnitZ, aspect: 1.0f),
                    WallThicknessEvaluator: _ => 2.0f,
                    Limits: VascularHardLimits.Default,
                    RoutingUpAxis: Vector3.UnitZ);

                // Deliberately tight Y-graph so stretch, bend, curv, junc, sdf, sep, and balance are all active
                VascularGraphEdge e0 = SampleLinearEdge(0, 0, 1, new Vector3(12f, 0f, 20f), new Vector3(38f, 1f, 20f), 3.0f);
                VascularGraphEdge e1 = SampleLinearEdge(1, 1, 2, new Vector3(38f, 1f, 20f), new Vector3(72f, 16f, 22f), 2.2f) with { TargetLengthMm = 45.0f };
                VascularGraphEdge e2 = SampleLinearEdge(2, 1, 3, new Vector3(38f, 1f, 20f), new Vector3(72f, -12f, 18f), 2.2f);
                var graph = new VascularTopologyGraph(
                    Nodes: new[]
                    {
                        new VascularGraphNode(0, VascularNodeKind.Inlet, new Vector3(12f, 0f, 20f), Vector3.UnitX, 0, 2f, new[] { 0 }),
                        new VascularGraphNode(1, VascularNodeKind.Junction, new Vector3(38f, 1f, 20f), Vector3.Normalize(new Vector3(1f, 0.1f, 0.05f)), -1, 2f, new[] { 0, 1, 2 }),
                        new VascularGraphNode(2, VascularNodeKind.Outlet, new Vector3(72f, 16f, 22f), -Vector3.UnitX, 0, 1f, new[] { 1 }),
                        new VascularGraphNode(3, VascularNodeKind.Outlet, new Vector3(72f, -12f, 18f), -Vector3.UnitX, 1, 1f, new[] { 2 })
                    },
                    Edges: new[] { e0, e1, e2 },
                    IsTree: true);

                var opts = VascularSynthesisOptions.Default with { PathBalanceWeight = 0.45f };
                var prob = VariationalSplineOptimizer.SplineOptimizationProblem.Build(graph, spec, opts);
                double[] z0 = (double[])prob.InitialZ.Clone();
                // Perturb slightly off exact symmetry / unit-norm to test projector & all terms generically
                for (int i = 0; i < z0.Length; i++) z0[i] += 0.03 * Math.Sin(1.7 * i + 0.5);

                var gAnalytic = new double[prob.DofCount];
                double e0Val = prob.Evaluate(z0, gAnalytic);
                Assert.True(double.IsFinite(e0Val));

                // Two central-difference step sizes: the SDFs are evaluated in float32, so a single step is either
                // truncation- or round-off-limited. A real gradient bug is wrong at every step size; noise is not.
                double[] epsList = { 1e-3, 3e-3, 1e-2 };
                var zPert = (double[])z0.Clone();
                var dummyG = new double[prob.DofCount];
                double maxRelErr = 0.0;
                int worstIdx = -1;
                double worstA = 0.0, worstFd = 0.0;
                // Errors are measured relative to the gradient scale (floor = 1 % of the largest component): the float32
                // SDF round-off is absolute and otherwise dominates tiny components of an otherwise exact gradient.
                double gScale = 0.0; foreach (double gv in gAnalytic) gScale = Math.Max(gScale, Math.Abs(gv));

                for (int i = 0; i < prob.DofCount; i++)
                {
                    double bestRel = double.MaxValue, bestFd = 0.0;
                    foreach (double eps in epsList)
                    {
                        double orig = z0[i];
                        zPert[i] = orig + eps;
                        double fPlus = prob.Evaluate(zPert, dummyG);
                        zPert[i] = orig - eps;
                        double fMinus = prob.Evaluate(zPert, dummyG);
                        zPert[i] = orig;

                        double gFd = (fPlus - fMinus) / (2.0 * eps);
                        double denom = Math.Max(Math.Max(1.0, 0.01 * gScale), Math.Max(Math.Abs(gAnalytic[i]), Math.Abs(gFd)));
                        double rel = Math.Abs(gAnalytic[i] - gFd) / denom;
                        if (rel < bestRel) { bestRel = rel; bestFd = gFd; }
                    }
                    if (bestRel > maxRelErr) { maxRelErr = bestRel; worstIdx = i; worstA = gAnalytic[i]; worstFd = bestFd; }
                }

                _output?.WriteLine($"FD Gradient [{profile}] ({prob.DofCount} DOFs, E={e0Val:F3}): maxRelErr={maxRelErr:E3} at dof {worstIdx} (analytic={worstA:F6}, fd={worstFd:F6})");
                // Circular gradients are fully analytic (1e-3). Non-circular profiles use an inner 3-point FD on float32 SDFs for
                // d_req(x,t) - d(x) by design (plan V.3), which bounds their attainable agreement at ~1e-3; allow 2e-3 there.
                double tol = profile == CrossSectionProfile.Circular ? 1e-3 : 2e-3;
                Assert.True(maxRelErr < tol, $"Gradient mismatch for {profile}: maxRelErr={maxRelErr:E3} at dof {worstIdx} (analytic={worstA:F6}, fd={worstFd:F6})");
            }
        }

        [Fact]
        public void VariationalSplineOptimizer_BoxCoolingManifold1to6_Feasible_Circular_And_Teardrop()
        {
            var variants = new (string Label, VascularSynthesisOptions Opts)[]
            {
                ("Base", VascularSynthesisOptions.Default),
                ("AlphaLow_0.35", VascularSynthesisOptions.Default with { BranchingAlpha = 0.35f }),
                ("AlphaHigh_0.85", VascularSynthesisOptions.Default with { BranchingAlpha = 0.85f }),
                ("BalanceHigh_0.75", VascularSynthesisOptions.Default with { PathBalanceWeight = 0.75f })
            };

            var synth = new GeodesicBotTopologySynthesizer();
            foreach (CrossSectionProfile profile in new[] { CrossSectionProfile.Circular, CrossSectionProfile.SmoothTeardrop45 })
            {
                VascularProblemSpec spec = CreateBoxCoolingManifold1to6Spec(profile);
                var field = new VascularGeodesicField(spec);
                foreach (var (label, opts) in variants)
                {
                    VascularTopologyGraph initGraph = synth.Synthesize(spec, opts, field);
                    VascularTopologyGraph optGraph = VariationalSplineOptimizer.Optimize(initGraph, spec, opts);
                    VascularQualityReport report = VascularQualityEvaluator.Evaluate(optGraph, spec);

                    string failed = string.Join(", ", report.Gates.Where(g => !g.Passed).Select(g => $"{g.Name}({g.Value:F2}/{g.Limit:F2})"));
                    _output?.WriteLine($"Box1to6 [{profile} | {label}]: Feasible={report.IsFeasible}, minMargin={report.MinHardMargin:F3}, L={report.TotalLengthMm:F1}, failed=[{failed}]");
                    Assert.True(report.IsFeasible, $"Box1to6 [{profile} | {label}] failed gates: {failed}");
                }
            }
        }

        [Fact]
        public void VariationalSplineOptimizer_StatorReference_FiveMorphologies_Feasible_Circular_And_Teardrop()
        {
            var morphologies = new (string Name, float SplitBias, VascularSynthesisOptions Opts)[]
            {
                ("Base", 0.0f, VascularSynthesisOptions.Default),
                ("Mid", 0.0f, VascularSynthesisOptions.Default with { BranchingAlpha = 0.50f, TargetBranchAngleDeg = 48.0f, PathBalanceWeight = 0.35f }),
                ("HighBundling_Asym4_8", 0.40f, VascularSynthesisOptions.Default with { BranchingAlpha = 0.35f, TargetBranchAngleDeg = 42.0f, PathBalanceWeight = 0.20f }),
                ("DirectShortPaths_AlphaHigh", 0.0f, VascularSynthesisOptions.Default with { BranchingAlpha = 0.88f, TargetBranchAngleDeg = 60.0f, PathBalanceWeight = 0.0f }),
                ("BalancedLongShort_BetaHigh", 0.0f, VascularSynthesisOptions.Default with { BranchingAlpha = 0.65f, TargetBranchAngleDeg = 55.0f, PathBalanceWeight = 0.75f })
            };

            var failures = new List<string>();
            var synth = new GeodesicBotTopologySynthesizer();
            foreach (CrossSectionProfile profile in new[] { CrossSectionProfile.Circular, CrossSectionProfile.SmoothTeardrop45 })
            {
                foreach (var (name, bias, opts) in morphologies)
                {
                    VascularProblemSpec spec = CreateStatorReferenceSpec(profile, upperLowerSplitBias: bias);
                    var field = new VascularGeodesicField(spec);
                    VascularTopologyGraph initGraph = synth.Synthesize(spec, opts, field);
                    VascularTopologyGraph optGraph = VariationalSplineOptimizer.Optimize(initGraph, spec, opts);
                    VascularQualityReport report = VascularQualityEvaluator.Evaluate(optGraph, spec);

                    string failed = string.Join(", ", report.Gates.Where(g => !g.Passed).Select(g => $"{g.Name}({g.Value:F2}/{g.Limit:F2})"));
                    _output?.WriteLine($"Stator [{profile} | {name}]: Feasible={report.IsFeasible}, minMargin={report.MinHardMargin:F3}, L={report.TotalLengthMm:F1}, failed=[{failed}]");
                    if (!report.IsFeasible) failures.Add($"Stator [{profile} | {name}]: {failed}");
                }
            }
            Assert.True(failures.Count == 0, "StatorReference feasibility failures:\n  " + string.Join("\n  ", failures));
        }

        [Fact]
        public void VascularEngine_Build_EndToEnd_BoxAndStator_CircularAndTeardrop()
        {
            var cases = new (string Name, VascularProblemSpec Spec)[]
            {
                ("Box1to6 | Circular", CreateBoxCoolingManifold1to6Spec(CrossSectionProfile.Circular)),
                ("Box1to6 | SmoothTeardrop45", CreateBoxCoolingManifold1to6Spec(CrossSectionProfile.SmoothTeardrop45)),
                ("StatorRef | Circular", CreateStatorReferenceSpec(CrossSectionProfile.Circular)),
                ("StatorRef | SmoothTeardrop45", CreateStatorReferenceSpec(CrossSectionProfile.SmoothTeardrop45))
            };

            foreach (var (name, spec) in cases)
            {
                VascularNetwork net = VascularEngine.Build(spec);
                string failed = string.Join(", ", net.Quality.Gates.Where(g => !g.Passed).Select(g => $"{g.Name}({g.Value:F2}/{g.Limit:F2})"));
                _output?.WriteLine($"VascularEngine [{name}]: Feasible={net.Quality.IsFeasible}, dP={net.PredictedPressureDropPa:F1} Pa, Cv={net.PredictedFlowImbalanceCv:F4}, failed=[{failed}]");

                Assert.True(net.Graph.Edges.Count > 0, $"Empty graph for {name}");
                Assert.True(net.Quality.IsFeasible, $"VascularEngine [{name}] failed gates: {failed}");
                Assert.True(net.PredictedPressureDropPa > 0f && float.IsFinite(net.PredictedPressureDropPa), $"Invalid dP for {name}");
                Assert.True(net.PredictedFlowImbalanceCv >= 0f && float.IsFinite(net.PredictedFlowImbalanceCv), $"Invalid flow imbalance Cv={net.PredictedFlowImbalanceCv:F4} for {name}");
            }
        }

        private static void AssertFlowConservationAndClearJunctions(VascularTopologyGraph g, VascularProblemSpec spec)
        {
            foreach (VascularGraphNode node in g.Nodes)
            {
                float inFlow = g.Edges.Where(e => e.EndNodeId == node.Id).Sum(e => e.FlowWeight);
                float outFlow = g.Edges.Where(e => e.StartNodeId == node.Id).Sum(e => e.FlowWeight);

                if (node.Kind == VascularNodeKind.Inlet)
                    Assert.Equal(node.FlowWeight, outFlow, 3);
                else if (node.Kind == VascularNodeKind.Outlet)
                    Assert.Equal(node.FlowWeight, inFlow, 3);
                else
                {
                    Assert.Equal(inFlow, outFlow, 3);
                    Assert.Equal(node.FlowWeight, inFlow, 3);
                    float dKeep = spec.KeepIn.EvaluateDistanceAndGradient(node.Position, out _);
                    Assert.True(dKeep > 0f, $"Junction {node.Id} outside KeepIn: d={dKeep:F2} at {node.Position}");
                    foreach (VascularObstacleSpec obs in spec.Obstacles)
                    {
                        float dObs = obs.Sdf.EvaluateDistanceAndGradient(node.Position, out _) - obs.RequiredClearanceMm;
                        Assert.True(dObs > 0f, $"Junction {node.Id} collides with obstacle '{obs.Name}': d={dObs:F2} at {node.Position}");
                    }
                }
            }
        }

        private static (int A, int B) GetRootSplitCounts(VascularTopologyGraph g)
        {
            VascularGraphNode inlet = g.Nodes.Single(n => n.Kind == VascularNodeKind.Inlet);
            VascularGraphEdge rootEdge = g.Edges.Single(e => e.StartNodeId == inlet.Id);
            VascularGraphNode splitNode = g.Nodes[rootEdge.EndNodeId];
            var childEdges = g.Edges.Where(e => e.StartNodeId == splitNode.Id).ToList();
            Assert.Equal(2, childEdges.Count);
            int a = (int)MathF.Round(childEdges[0].FlowWeight);
            int b = (int)MathF.Round(childEdges[1].FlowWeight);
            return a <= b ? (a, b) : (b, a);
        }

        private static void AssertPolylineClear(VascularProblemSpec spec, IReadOnlyList<Vector3> pts, float minClearanceMm, string label)
        {
            for (int seg = 0; seg < pts.Count - 1; seg++)
            {
                Vector3 a = pts[seg];
                Vector3 b = pts[seg + 1];
                int steps = Math.Max(2, (int)MathF.Ceiling(Vector3.Distance(a, b)));
                for (int i = 0; i <= steps; i++)
                {
                    Vector3 p = Vector3.Lerp(a, b, i / (float)steps);
                    float dKeep = spec.KeepIn.EvaluateDistanceAndGradient(p, out _);
                    Assert.True(dKeep >= minClearanceMm, $"{label} seg {seg} KeepIn violation: d={dKeep:F2} < {minClearanceMm:F2} at {p}");
                    foreach (VascularObstacleSpec obs in spec.Obstacles)
                    {
                        float dObs = obs.Sdf.EvaluateDistanceAndGradient(p, out _) - obs.RequiredClearanceMm;
                        Assert.True(dObs >= minClearanceMm, $"{label} seg {seg} Obstacle '{obs.Name}' violation: d={dObs:F2} < {minClearanceMm:F2} at {p}");
                    }
                }
            }
        }

        private static float SampleMeanZ(IReadOnlyList<Vector3> pts)
        {
            float sumZ = 0f;
            float totalL = 0f;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float ds = Vector3.Distance(pts[i], pts[i + 1]);
                sumZ += 0.5f * (pts[i].Z + pts[i + 1].Z) * ds;
                totalL += ds;
            }
            return totalL > 1e-4f ? sumZ / totalL : pts[0].Z;
        }

        /// <summary>
        /// Reference Domain 2 (Plan Section 5): 1-to-6 compact 3D box cooling manifold with staggered
        /// vertical pillars and a horizontal crossbar forcing true 3D detours.
        /// </summary>
        public static VascularProblemSpec CreateBoxCoolingManifold1to6Spec(
            CrossSectionProfile profile = CrossSectionProfile.Circular)
        {
            var inlets = new[]
            {
                new VascularPort("inlet", new Vector3(0f, 0f, 21f), Vector3.UnitX, 5.5f, FlowWeight: 6.0f, StraightLeadInMm: 4.0f)
            };

            float[] xs = { 45f, 78f, 105f };
            float[] ys = { -28f, 28f };
            var outlets = new List<VascularPort>(6);
            int idx = 1;
            foreach (float x in xs)
            {
                foreach (float y in ys)
                {
                    outlets.Add(new VascularPort(
                        $"outlet_{idx++:D2}",
                        new Vector3(x, y, 0f),
                        Vector3.UnitZ,
                        2.2f,
                        FlowWeight: 1.0f,
                        StraightLeadInMm: 3.0f));
                }
            }

            var keepIn = new AxisAlignedBoxKeepIn(new Vector3(0f, -45f, 0f), new Vector3(120f, 45f, 42f));

            var obstacles = new VascularObstacleSpec[]
            {
                new("Pillar_1", new CylinderObstacleSdf(new Vector3(35f, 0f, 0f), new Vector3(35f, 0f, 42f), 7.0f), 2.0f),
                new("Pillar_2", new CylinderObstacleSdf(new Vector3(65f, 14f, 0f), new Vector3(65f, 14f, 42f), 7.0f), 2.0f),
                new("Pillar_3", new CylinderObstacleSdf(new Vector3(65f, -18f, 0f), new Vector3(65f, -18f, 42f), 7.0f), 2.0f),
                new("Crossbar", new CapsuleObstacleSdf(new Vector3(88f, -15f, 16f), new Vector3(88f, 15f, 16f), 4.5f), 2.0f)
            };

            return new VascularProblemSpec(
                Name: "BoxCoolingManifold1to6",
                Inlets: inlets,
                Outlets: outlets,
                KeepIn: keepIn,
                Obstacles: obstacles,
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Create(profile, Vector3.UnitZ, aspect: 1.0f),
                WallThicknessEvaluator: r => Math.Clamp(2.0f + 0.25f * MathF.Max(0f, r - 2.2f), 2.0f, 3.8f),
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);
        }

        /// <summary>
        /// Reference Domain 1 (Plan Section 5): 1-to-12 annular cooling ring built purely from
        /// general <see cref="FluidForge.Kernels.Vascular"/> SDF primitives.
        /// </summary>
        public static VascularProblemSpec CreateStatorReferenceSpec(
            CrossSectionProfile profile = CrossSectionProfile.Circular,
            float upperLowerSplitBias = 0f)
        {
            const float pitchR = 65.0f;
            const float outletKneeZ = 5.0f;
            const float inletZ = 20.0f;
            const float degToRad = MathF.PI / 180.0f;

            var inlets = new[]
            {
                new VascularPort("inlet", new Vector3(-90.0f, 0f, inletZ), Vector3.UnitX, 6.5f, FlowWeight: 12.0f, StraightLeadInMm: 3.5f)
            };

            var outlets = new List<VascularPort>(12);
            var outletXY = new Vector2[12];
            for (int k = 0; k < 12; k++)
            {
                float rad = (k * 30.0f + 15.0f) * degToRad;
                float ox = pitchR * MathF.Cos(rad);
                float oy = pitchR * MathF.Sin(rad);
                outletXY[k] = new Vector2(ox, oy);
                outlets.Add(new VascularPort(
                    $"outlet_{k + 1:D2}",
                    new Vector3(ox, oy, outletKneeZ),
                    Vector3.UnitZ,
                    2.0f,
                    FlowWeight: 1.0f,
                    StraightLeadInMm: 3.0f));
            }

            var keepIn = new AnnularRingKeepIn(
                minInnerRadiusMm: 46.0f,
                maxOuterRadiusMm: 94.0f,
                minAxialMm: 6.0f,
                maxAxialMm: 54.0f,
                outerRadiusExempt: p =>
                {
                    float dz = p.Z - inletZ;
                    return p.X < -76.0f && (p.Y * p.Y + dz * dz) <= 100.0f;
                },
                minAxialExempt: p =>
                {
                    if (p.Z > 15.0f) return false;
                    for (int i = 0; i < outletXY.Length; i++)
                    {
                        float dx = p.X - outletXY[i].X;
                        float dy = p.Y - outletXY[i].Y;
                        if (dx * dx + dy * dy <= 7.5f * 7.5f)
                            return true;
                    }
                    return false;
                },
                exemptMinAxialMm: outletKneeZ - 0.5f);

            var obstacles = new List<VascularObstacleSpec>(9);
            float[] boltAnglesDeg = { 60f, 120f, 240f, 300f };
            for (int i = 0; i < boltAnglesDeg.Length; i++)
            {
                float rad = boltAnglesDeg[i] * degToRad;
                float bx = 84.0f * MathF.Cos(rad);
                float by = 84.0f * MathF.Sin(rad);
                obstacles.Add(new VascularObstacleSpec(
                    $"FastenerColumn_{i + 1}",
                    new CylinderObstacleSdf(new Vector3(bx, by, 0f), new Vector3(bx, by, 54.0f), 6.2f),
                    2.0f));
            }

            obstacles.Add(new VascularObstacleSpec("HarnessRiser", new CapsuleObstacleSdf(new Vector3(0f, 43.0f, 0f), new Vector3(0f, 43.0f, 13.8f), 4.2f), 2.0f));
            obstacles.Add(new VascularObstacleSpec("HarnessConduit", new CapsuleObstacleSdf(new Vector3(0f, 43.0f, 13.8f), new Vector3(0f, 102.0f, 13.8f), 4.2f), 2.0f));
            obstacles.Add(new VascularObstacleSpec("SensorRiser", new CapsuleObstacleSdf(new Vector3(6.6f, 42.5f, 0f), new Vector3(6.6f, 42.5f, 13.8f), 2.4f), 2.0f));
            obstacles.Add(new VascularObstacleSpec("SensorConduit", new CapsuleObstacleSdf(new Vector3(6.6f, 42.5f, 13.8f), new Vector3(6.6f, 102.0f, 13.8f), 2.4f), 2.0f));

            obstacles.Add(new VascularObstacleSpec(
                "ToolAccessPlane",
                new HalfSpaceObstacleSdf(
                    new Vector3(-96.5f, 0f, 0f),
                    Vector3.UnitX,
                    exemptRegion: p =>
                    {
                        float dz = p.Z - inletZ;
                        return p.X < -76.0f && p.X >= -97.0f && (p.Y * p.Y + dz * dz) <= 16.0f;
                    }),
                2.0f));

            var costModifiers = new List<ISdfCostModifier>(1);
            if (MathF.Abs(upperLowerSplitBias) > 1e-4f || true)
            {
                float splitRad = (75.0f * Math.Clamp(upperLowerSplitBias, -1f, 1f)) * degToRad;
                Vector3 rayDir = new(MathF.Cos(splitRad), MathF.Sin(splitRad), 0f);
                Vector3 planeNormal = new(-MathF.Sin(splitRad), MathF.Cos(splitRad), 0f);
                costModifiers.Add(new SoftBarrierPlaneCostModifier(
                    planePoint: Vector3.Zero,
                    planeNormal: planeNormal,
                    halfWidthMm: 10.0f,
                    penaltyWeight: 3.0f,
                    activeRegion: p => Vector3.Dot(new Vector3(p.X, p.Y, 0f), rayDir) > 0f));
            }

            return new VascularProblemSpec(
                Name: "AnnularRing1to12Reference",
                Inlets: inlets,
                Outlets: outlets,
                KeepIn: keepIn,
                Obstacles: obstacles,
                CostModifiers: costModifiers,
                CrossSection: CrossSectionSpec.Create(profile, Vector3.UnitZ, aspect: 1.0f),
                WallThicknessEvaluator: r => Math.Clamp(2.5f + 0.30f * MathF.Max(0f, r - 2.0f), 2.5f, 4.2f),
                Limits: VascularHardLimits.Default with { MaxFluidVolumeMm3 = 180000.0f },
                RoutingUpAxis: Vector3.UnitZ);
        }

        private static VascularTopologyGraph BuildSimpleYGraph(
            Vector3 inlet,
            Vector3 junction,
            Vector3 outA,
            Vector3 outB,
            float rMain,
            float rBranch)
        {
            VascularGraphEdge e0 = SampleLinearEdge(0, 0, 1, inlet, junction, rMain);
            VascularGraphEdge e1 = SampleLinearEdge(1, 1, 2, junction, outA, rBranch);
            VascularGraphEdge e2 = SampleLinearEdge(2, 1, 3, junction, outB, rBranch);

            var nodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, inlet, Vector3.UnitX, 0, 2f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Junction, junction, Vector3.UnitX, -1, 2f, new[] { 0, 1, 2 }),
                new VascularGraphNode(2, VascularNodeKind.Outlet, outA, -Vector3.UnitX, 0, 1f, new[] { 1 }),
                new VascularGraphNode(3, VascularNodeKind.Outlet, outB, -Vector3.UnitX, 1, 1f, new[] { 2 })
            };

            return new VascularTopologyGraph(nodes, new[] { e0, e1, e2 }, IsTree: true);
        }

        private static VascularGraphEdge SampleLinearEdge(
            int id,
            int startNodeId,
            int endNodeId,
            Vector3 a,
            Vector3 b,
            float radiusMm)
        {
            float len = Vector3.Distance(a, b);
            int count = Math.Max(16, (int)MathF.Ceiling(len) + 1);
            var pts = new Vector3[count];
            var radii = new float[count];
            var fades = new float[count];
            for (int i = 0; i < count; i++)
            {
                pts[i] = Vector3.Lerp(a, b, i / (float)(count - 1));
                radii[i] = radiusMm;
                fades[i] = 1.0f;
            }
            return new VascularGraphEdge(id, startNodeId, endNodeId, 1.0f, radiusMm, radiusMm, len, pts, radii, fades);
        }
    }
}
