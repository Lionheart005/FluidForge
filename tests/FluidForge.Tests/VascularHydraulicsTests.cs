using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.Vascular;
using Xunit;

namespace FluidForge.Tests
{
    public class VascularHydraulicsTests
    {
        private static VascularProblemSpec CreateDummyProblem(
            CrossSectionSpec? crossSection = null,
            VascularHardLimits? limits = null)
        {
            return new VascularProblemSpec(
                Name: "HydraulicUnitTest",
                Inlets: new[] { new VascularPort("In0", Vector3.Zero, Vector3.UnitX, 4.0f) },
                Outlets: new[]
                {
                    new VascularPort("Out0", new Vector3(100f, 30f, 0f), -Vector3.UnitX, 2.5f),
                    new VascularPort("Out1", new Vector3(100f, -30f, 0f), -Vector3.UnitX, 2.5f)
                },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-50f, -200f, -50f), new Vector3(300f, 200f, 50f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: crossSection ?? CrossSectionSpec.Circular(Vector3.UnitZ),
                WallThicknessEvaluator: _ => 1.0f,
                Limits: limits ?? VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);
        }

        private static VascularGraphEdge BuildStraightEdge(
            int id, int startNode, int endNode,
            Vector3 p0, Vector3 p1,
            float rStart, float rEnd,
            int samples = 21,
            float targetLengthMm = 0f,
            float flowWeight = 1.0f)
        {
            var pts = new Vector3[samples];
            var radii = new float[samples];
            var fades = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                float u = (float)i / (samples - 1);
                pts[i] = Vector3.Lerp(p0, p1, u);
                radii[i] = rStart + (rEnd - rStart) * CrossSectionSpec.SmoothStep(u);
                fades[i] = CrossSectionSpec.EvaluateEndCircularFade(u);
            }
            float len = Vector3.Distance(p0, p1);
            return new VascularGraphEdge(
                id, startNode, endNode, flowWeight, rStart, rEnd,
                targetLengthMm > 0f ? targetLengthMm : len,
                pts, radii, fades);
        }

        private static VascularTopologyGraph BuildOneToTwoTree(
            float branch0Len, float branch1Len,
            float exitAngleDeg,
            float trunkRadius = 4.0f,
            float branchStartR = 3.5f,
            float branchEndR = 2.5f,
            float branch0TargetLen = 0f,
            float branch1TargetLen = 0f)
        {
            Vector3 pIn = new(0f, 0f, 0f);
            Vector3 pJunc = new(40f, 0f, 0f);
            float rad = exitAngleDeg * (MathF.PI / 180f);
            Vector3 dir0 = new(MathF.Cos(rad), MathF.Sin(rad), 0f);
            Vector3 dir1 = new(MathF.Cos(rad), -MathF.Sin(rad), 0f);
            Vector3 pOut0 = pJunc + dir0 * branch0Len;
            Vector3 pOut1 = pJunc + dir1 * branch1Len;

            var nodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, pIn, Vector3.UnitX, 0, 1.0f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Junction, pJunc, Vector3.UnitX, -1, 1.0f, new[] { 0, 1, 2 }),
                new VascularGraphNode(2, VascularNodeKind.Outlet, pOut0, -dir0, 0, 1.0f, new[] { 1 }),
                new VascularGraphNode(3, VascularNodeKind.Outlet, pOut1, -dir1, 1, 1.0f, new[] { 2 })
            };

            var edges = new[]
            {
                BuildStraightEdge(0, 0, 1, pIn, pJunc, trunkRadius, trunkRadius, flowWeight: 2.0f),
                BuildStraightEdge(1, 1, 2, pJunc, pOut0, branchStartR, branchEndR, targetLengthMm: branch0TargetLen),
                BuildStraightEdge(2, 1, 3, pJunc, pOut1, branchStartR, branchEndR, targetLengthMm: branch1TargetLen)
            };

            return new VascularTopologyGraph(nodes, edges, IsTree: true);
        }

        [Fact]
        public void Symmetric_1To2_Tree_Has_Zero_Imbalance_And_Positive_PressureDrop()
        {
            VascularTopologyGraph graph = BuildOneToTwoTree(80f, 80f, exitAngleDeg: 35f);
            VascularProblemSpec problem = CreateDummyProblem();
            VascularFluidProperties fluid = VascularFluidProperties.WaterDefault;

            VascularHydraulicResult res = VascularHydraulics1D.Evaluate(graph, problem, fluid);

            Assert.True(res.Converged);
            Assert.InRange(res.PicardIterations, 1, 15);
            Assert.True(res.TotalPressureDropPa > 0f, $"Expected positive dP, got {res.TotalPressureDropPa}");
            Assert.True(res.FlowImbalanceCv < 1e-4f, $"Expected Cv < 1e-4, got {res.FlowImbalanceCv}");
            Assert.Equal(2, res.OutletFlowsM3s.Length);

            double qSum = res.OutletFlowsM3s.Sum(q => (double)q);
            double massErr = Math.Abs(qSum - fluid.TotalVolumeFlowM3s) / fluid.TotalVolumeFlowM3s;
            Assert.True(massErr < 1e-4, $"Mass conservation error too high: {massErr}");
        }

        [Fact]
        public void Asymmetric_1To2_Tree_ShortBranch_Gets_More_Flow_And_PreBalancing_Reduces_Cv_Within_HardLimits()
        {
            VascularTopologyGraph graph = BuildOneToTwoTree(
                branch0Len: 30f, branch1Len: 140f, exitAngleDeg: 30f,
                trunkRadius: 4.5f, branchStartR: 3.6f, branchEndR: 2.6f);
            VascularProblemSpec problem = CreateDummyProblem();
            VascularFluidProperties fluid = VascularFluidProperties.WaterDefault;

            VascularHydraulicResult before = VascularHydraulics1D.Evaluate(graph, problem, fluid);
            Assert.True(before.Converged);
            Assert.True(before.OutletFlowsM3s[0] > before.OutletFlowsM3s[1],
                $"Short branch should carry more flow: {before.OutletFlowsM3s[0]} vs {before.OutletFlowsM3s[1]}");
            Assert.True(before.FlowImbalanceCv > 0.05f, $"Expected noticeable imbalance, got Cv={before.FlowImbalanceCv}");

            var options = new VascularSynthesisOptions(HydraulicBalanceGain: 0.65f);
            VascularTopologyGraph balanced = VascularHydraulics1D.ApplyPreBalancing(graph, problem, options, fluid);
            VascularHydraulicResult after = VascularHydraulics1D.Evaluate(balanced, problem, fluid);

            Assert.True(after.Converged);
            Assert.True(after.FlowImbalanceCv < before.FlowImbalanceCv * 0.70f,
                $"Pre-balancing should measurably reduce Cv: before={before.FlowImbalanceCv}, after={after.FlowImbalanceCv}");

            VascularHardLimits limits = problem.Limits;
            foreach (VascularGraphEdge e in balanced.Edges)
            {
                for (int k = 0; k < e.RadiiMm.Count; k++)
                    Assert.True(e.RadiiMm[k] >= limits.MinChannelRadiusMm - 1e-5f,
                        $"Edge {e.Id} radius {e.RadiiMm[k]} violated MinChannelRadiusMm={limits.MinChannelRadiusMm}");
                for (int k = 1; k < e.Points.Count; k++)
                {
                    float ds = Vector3.Distance(e.Points[k - 1], e.Points[k]);
                    if (ds > 1e-4f)
                    {
                        float slope = MathF.Abs(e.RadiiMm[k] - e.RadiiMm[k - 1]) / ds;
                        Assert.True(slope <= limits.MaxTaperSlope + 1e-4f,
                            $"Edge {e.Id} taper slope {slope} exceeded {limits.MaxTaperSlope}");
                    }
                }
            }

            VascularQualityReport qReport = VascularQualityEvaluator.Evaluate(balanced, problem);
            Assert.True(qReport.MinBranchRadiusMm >= limits.MinChannelRadiusMm - 1e-5f);
            Assert.True(qReport.MaxTaperSlope <= limits.MaxTaperSlope + 1e-4f);
        }

        [Fact]
        public void Cyclic_WayB_Graph_With_Loop_Converges_Conserves_Mass_And_Reduces_PressureDrop()
        {
            Vector3 pIn = new(0f, 0f, 0f);
            Vector3 pJ0 = new(30f, 0f, 0f);
            Vector3 pJ1 = new(65f, 25f, 0f);
            Vector3 pJ2 = new(65f, -25f, 0f);
            Vector3 pOut0 = new(130f, 35f, 0f);
            Vector3 pOut1 = new(130f, -35f, 0f);

            // Asymmetric upper/lower impedances so cross-link actively carries flow and lowers overall dP.
            var openNodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, pIn, Vector3.UnitX, 0, 1.0f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Junction, pJ0, Vector3.UnitX, -1, 1.0f, new[] { 0, 1, 2 }),
                new VascularGraphNode(2, VascularNodeKind.Junction, pJ1, Vector3.UnitX, -1, 1.0f, new[] { 1, 3 }),
                new VascularGraphNode(3, VascularNodeKind.Junction, pJ2, Vector3.UnitX, -1, 1.0f, new[] { 2, 4 }),
                new VascularGraphNode(4, VascularNodeKind.Outlet, pOut0, -Vector3.UnitX, 0, 1.0f, new[] { 3 }),
                new VascularGraphNode(5, VascularNodeKind.Outlet, pOut1, -Vector3.UnitX, 1, 1.0f, new[] { 4 })
            };
            var openEdges = new[]
            {
                BuildStraightEdge(0, 0, 1, pIn, pJ0, 4.5f, 4.5f),
                BuildStraightEdge(1, 1, 2, pJ0, pJ1, 3.8f, 3.8f), // wide upper feed
                BuildStraightEdge(2, 1, 3, pJ0, pJ2, 2.0f, 2.0f), // narrow lower feed
                BuildStraightEdge(3, 2, 4, pJ1, pOut0, 2.0f, 2.0f), // narrow upper exit
                BuildStraightEdge(4, 3, 5, pJ2, pOut1, 3.8f, 3.8f)  // wide lower exit
            };
            var openGraph = new VascularTopologyGraph(openNodes, openEdges, IsTree: true);

            var loopNodes = new[]
            {
                openNodes[0], openNodes[1],
                openNodes[2] with { IncidentEdgeIds = new[] { 1, 3, 5 } },
                openNodes[3] with { IncidentEdgeIds = new[] { 2, 4, 5 } },
                openNodes[4], openNodes[5]
            };
            var loopEdges = openEdges.Append(BuildStraightEdge(5, 2, 3, pJ1, pJ2, 3.2f, 3.2f)).ToArray();
            var cyclicGraph = new VascularTopologyGraph(loopNodes, loopEdges, IsTree: false);

            VascularProblemSpec problem = CreateDummyProblem();
            VascularFluidProperties fluid = VascularFluidProperties.WaterDefault;

            VascularHydraulicResult resOpen = VascularHydraulics1D.Evaluate(openGraph, problem, fluid);
            VascularHydraulicResult resLoop = VascularHydraulics1D.Evaluate(cyclicGraph, problem, fluid);

            Assert.True(resOpen.Converged);
            Assert.True(resLoop.Converged);
            Assert.False(cyclicGraph.IsTree);

            double qSum = resLoop.OutletFlowsM3s.Sum(q => (double)q);
            double massErr = Math.Abs(qSum - fluid.TotalVolumeFlowM3s) / fluid.TotalVolumeFlowM3s;
            Assert.True(massErr < 1e-4, $"Cyclic graph mass conservation error: {massErr}");
            Assert.True(resLoop.TotalPressureDropPa < resOpen.TotalPressureDropPa,
                $"Loop cross-link should reduce dP: loop={resLoop.TotalPressureDropPa} Pa vs open={resOpen.TotalPressureDropPa} Pa");
        }

        [Fact]
        public void JunctionLoss_Is_Monotonic_With_ExitAngle_And_JunctionLossScale()
        {
            VascularTopologyGraph tree25 = BuildOneToTwoTree(70f, 70f, exitAngleDeg: 25f);
            VascularTopologyGraph tree75 = BuildOneToTwoTree(70f, 70f, exitAngleDeg: 75f);
            VascularProblemSpec problem = CreateDummyProblem();

            VascularHydraulicResult res25 = VascularHydraulics1D.Evaluate(tree25, problem, VascularFluidProperties.WaterDefault);
            VascularHydraulicResult res75 = VascularHydraulics1D.Evaluate(tree75, problem, VascularFluidProperties.WaterDefault);

            Assert.True(res25.Converged && res75.Converged);
            Assert.True(res75.TotalPressureDropPa > res25.TotalPressureDropPa,
                $"75 deg exit should have higher dP than 25 deg: {res75.TotalPressureDropPa} vs {res25.TotalPressureDropPa}");

            VascularHydraulicResult resScale025 = VascularHydraulics1D.Evaluate(
                tree75, problem, VascularFluidProperties.WaterDefault with { JunctionLossScale = 0.25f });
            VascularHydraulicResult resScale20 = VascularHydraulics1D.Evaluate(
                tree75, problem, VascularFluidProperties.WaterDefault with { JunctionLossScale = 2.0f });

            Assert.True(resScale025.Converged && resScale20.Converged);
            Assert.True(resScale20.TotalPressureDropPa > res75.TotalPressureDropPa &&
                        res75.TotalPressureDropPa > resScale025.TotalPressureDropPa,
                $"Expected monotonic dP with JunctionLossScale: 0.25x={resScale025.TotalPressureDropPa}, 0.5x={res75.TotalPressureDropPa}, 2.0x={resScale20.TotalPressureDropPa}");
        }

        [Fact]
        public void CrossSection_SmoothTeardrop45_Differs_Reproducibly_From_Circular()
        {
            // Horizontal tree (in XY plane, perpendicular to BuildDirection=+Z) so SmoothTeardrop45 activates fully.
            VascularTopologyGraph graph = BuildOneToTwoTree(90f, 90f, exitAngleDeg: 30f);
            VascularProblemSpec probCircular = CreateDummyProblem(CrossSectionSpec.Circular(Vector3.UnitZ));
            VascularProblemSpec probTeardrop = CreateDummyProblem(
                CrossSectionSpec.Create(CrossSectionProfile.SmoothTeardrop45, Vector3.UnitZ, 1.0f));
            VascularFluidProperties fluid = VascularFluidProperties.WaterDefault;

            VascularHydraulicResult resCirc1 = VascularHydraulics1D.Evaluate(graph, probCircular, fluid);
            VascularHydraulicResult resTear1 = VascularHydraulics1D.Evaluate(graph, probTeardrop, fluid);
            VascularHydraulicResult resTear2 = VascularHydraulics1D.Evaluate(graph, probTeardrop, fluid);

            Assert.True(resCirc1.Converged && resTear1.Converged);
            Assert.Equal(resTear1.TotalPressureDropPa, resTear2.TotalPressureDropPa);
            float relDiff = MathF.Abs(resTear1.TotalPressureDropPa - resCirc1.TotalPressureDropPa) / resCirc1.TotalPressureDropPa;
            Assert.True(relDiff > 0.01f,
                $"Expected SmoothTeardrop45 to differ measurably from Circular: circ={resCirc1.TotalPressureDropPa}, tear={resTear1.TotalPressureDropPa}");
        }
    }
}
