using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.Vascular;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Calibration and physics verification tests for Wave 1 — Item 1.2 (1D Hydraulic Network ΔP Calibration).
    /// </summary>
    public sealed class VascularHydraulicsCalibrationTests
    {
        private readonly ITestOutputHelper _output;

        public VascularHydraulicsCalibrationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void StraightPipe_Laminar_Matches_HagenPoiseuille_Within_HalfPercent()
        {
            const float lengthMm = 100.0f;
            const float radiusMm = 10.0f;
            const double rho = 998.0;
            const double mu = 0.001002;
            const double targetRe = 500.0;

            double d = 2.0 * radiusMm * 1e-3;
            double l = lengthMm * 1e-3;
            double area = Math.PI * (radiusMm * 1e-3) * (radiusMm * 1e-3);
            double v = targetRe * mu / (rho * d);
            double q = v * area;

            double expectedHpPa = 128.0 * mu * l * q / (Math.PI * Math.Pow(d, 4));
            double expectedExitDynPa = 0.5 * rho * v * v;

            (VascularTopologyGraph graph, VascularProblemSpec problem) = BuildSinglePipe(lengthMm, radiusMm, samples: 25);
            var fluid = new VascularFluidProperties((float)rho, (float)mu, (float)q);

            VascularHydraulicResult res = VascularHydraulics1D.Evaluate(graph, problem, fluid);

            Assert.True(res.Converged);
            double relErr = Math.Abs(res.TotalPressureDropPa - expectedHpPa) / expectedHpPa;
            double exitRelErr = Math.Abs(res.LossBreakdown.ExitDynamicPa - expectedExitDynPa) / expectedExitDynPa;
            double balanceErr = Math.Abs(res.StaticToTotalPressureDropPa - (res.TotalPressureDropPa + res.LossBreakdown.ExitDynamicPa))
                / Math.Max(1e-6, res.StaticToTotalPressureDropPa);

            _output.WriteLine(
                $"[Laminar Re={res.EdgeReynolds[0]:F1}] dP={res.TotalPressureDropPa:F4} Pa (HP={expectedHpPa:F4} Pa, err={relErr:P3}), " +
                $"ExitDyn={res.LossBreakdown.ExitDynamicPa:F4} Pa (exact={expectedExitDynPa:F4} Pa), " +
                $"StaticToTotal={res.StaticToTotalPressureDropPa:F4} Pa");

            Assert.True(relErr < 0.005, $"Hagen-Poiseuille relative error {relErr:P3} exceeded 0.5%.");
            Assert.Equal(0f, res.LossBreakdown.BendPa);
            Assert.Equal(0f, res.LossBreakdown.JunctionPa);
            Assert.True(res.LossBreakdown.ExitDynamicPa > 0f);
            Assert.True(exitRelErr < 0.005, $"ExitDynamicPa relative error {exitRelErr:P3} exceeded 0.5%.");
            Assert.True(balanceErr < 0.005, $"StaticToTotal != Total + ExitDynamic (err={balanceErr:P3}).");
        }

        [Fact]
        public void StraightPipe_Turbulent_Matches_ColebrookWhite_And_TransitionIsSmoothAndFinite()
        {
            const float lengthMm = 200.0f;
            const float radiusMm = 6.0f;
            const double rho = 998.0;
            const double mu = 0.001002;
            const double targetRe = 15000.0;

            double d = 2.0 * radiusMm * 1e-3;
            double l = lengthMm * 1e-3;
            double area = Math.PI * (radiusMm * 1e-3) * (radiusMm * 1e-3);
            double v = targetRe * mu / (rho * d);
            double q = v * area;

            double fColebrook = SolveColebrookWhiteSmooth(targetRe);
            double expectedDwPa = fColebrook * (l / d) * 0.5 * rho * v * v;

            (VascularTopologyGraph graph, VascularProblemSpec problem) = BuildSinglePipe(lengthMm, radiusMm, samples: 33);
            var fluid = new VascularFluidProperties((float)rho, (float)mu, (float)q);

            VascularHydraulicResult res = VascularHydraulics1D.Evaluate(graph, problem, fluid);

            Assert.True(res.Converged);
            double relErr = Math.Abs(res.TotalPressureDropPa - expectedDwPa) / expectedDwPa;

            _output.WriteLine(
                $"[Turbulent Re={res.EdgeReynolds[0]:F0}] dP={res.TotalPressureDropPa:F2} Pa (CW={expectedDwPa:F2} Pa, f_CW={fColebrook:F5}, err={relErr:P2})");

            Assert.True(relErr < 0.03, $"Colebrook-White relative error {relErr:P2} exceeded 3%.");

            // Smooth strict monotonicity across laminar-turbulent transition Re in [1000, 5000]
            float prevDp = -1f;
            for (int reInt = 1000; reInt <= 5000; reInt += 200)
            {
                double qRe = (reInt * mu / (rho * d)) * area;
                VascularHydraulicResult r = VascularHydraulics1D.Evaluate(graph, problem, fluid with { TotalVolumeFlowM3s = (float)qRe });
                Assert.True(r.Converged && float.IsFinite(r.TotalPressureDropPa) && r.TotalPressureDropPa > 0f);
                if (prevDp >= 0f)
                {
                    Assert.True(r.TotalPressureDropPa > prevDp,
                        $"Non-monotonic dP across transition at Re={reInt}: {r.TotalPressureDropPa} <= {prevDp}");
                }
                prevDp = r.TotalPressureDropPa;
            }

            // Extreme high Reynolds (Re = 1e8): no NaN/Infinity/overflow
            double qExtreme = (1e8 * mu / (rho * d)) * area;
            VascularHydraulicResult rExtreme = VascularHydraulics1D.Evaluate(graph, problem, fluid with { TotalVolumeFlowM3s = (float)qExtreme });
            Assert.True(rExtreme.Converged && float.IsFinite(rExtreme.TotalPressureDropPa) && rExtreme.TotalPressureDropPa > 0f,
                $"High-Re (1e8) produced invalid dP={rExtreme.TotalPressureDropPa}");
        }

        [Fact]
        public void Smooth90DegBend_Is_DiscretizationInvariant_Across_12_24_48_Points()
        {
            const float radiusMm = 5.0f; // D = 10 mm
            const double rho = 998.0;
            const double mu = 0.001002;
            const float q = 1.6666667e-4f; // ~10 L/min, Re ~ 21k

            double area = Math.PI * (radiusMm * 1e-3) * (radiusMm * 1e-3);
            double qDyn = 0.5 * rho * (q / area) * (q / area);
            var fluid = new VascularFluidProperties((float)rho, (float)mu, q);

            foreach (float rcOverD in new[] { 1.5f, 3.0f })
            {
                float bendRadiusMm = rcOverD * (2f * radiusMm);
                var dps = new List<float>();
                var bendPas = new List<float>();

                foreach (int nPts in new[] { 12, 24, 48 })
                {
                    (VascularTopologyGraph graph, VascularProblemSpec problem) = Build90DegBendPipe(bendRadiusMm, radiusMm, nPts);
                    VascularHydraulicResult res = VascularHydraulics1D.Evaluate(graph, problem, fluid);
                    Assert.True(res.Converged);
                    dps.Add(res.TotalPressureDropPa);
                    bendPas.Add(res.LossBreakdown.BendPa);
                }

                float maxSpread = (dps.Max() - dps.Min()) / dps.Average();
                double effectiveZeta = bendPas[1] / qDyn;
                double expectedZeta = 0.21 / Math.Sqrt(rcOverD);

                _output.WriteLine(
                    $"[90deg Bend Rc/D={rcOverD:F1}] dP(12/24/48)={dps[0]:F1}/{dps[1]:F1}/{dps[2]:F1} Pa (spread={maxSpread:P2}), " +
                    $"BendPa={bendPas[1]:F1} Pa, zeta_eff={effectiveZeta:F4} (Idelchik/Miller~{expectedZeta:F4})");

                Assert.True(maxSpread < 0.03f,
                    $"90deg bend (Rc/D={rcOverD}) discretization spread {maxSpread:P2} exceeded 3%.");
                Assert.InRange(effectiveZeta, expectedZeta * 0.85, expectedZeta * 1.15);
            }
        }

        [Fact]
        public void Asymmetric1To6_PreBalancing_EnergyBalance_And_JunctionScaleRankStability()
        {
            (VascularTopologyGraph graph, VascularProblemSpec problem) = BuildAsymmetric1To6Distributor();
            VascularFluidProperties fluidDefault = VascularFluidProperties.WaterDefault; // JunctionLossScale = 0.5f
            VascularFluidProperties fluidLegacy = fluidDefault with { JunctionLossScale = 1.0f };

            // 1. Pre-balancing reduces FlowImbalanceCv & energy balance holds
            VascularHydraulicResult before = VascularHydraulics1D.Evaluate(graph, problem, fluidDefault);
            Assert.True(before.Converged);
            Assert.True(before.FlowImbalanceCv > 0.05f, $"Expected initial imbalance, got Cv={before.FlowImbalanceCv}");

            VascularTopologyGraph balanced = VascularHydraulics1D.ApplyPreBalancing(
                graph, problem, new VascularSynthesisOptions(HydraulicBalanceGain: 0.70f), fluidDefault);
            VascularHydraulicResult after = VascularHydraulics1D.Evaluate(balanced, problem, fluidDefault);
            Assert.True(after.Converged);
            Assert.True(after.FlowImbalanceCv < before.FlowImbalanceCv * 0.75f,
                $"Pre-balancing should reduce Cv: before={before.FlowImbalanceCv:F4}, after={after.FlowImbalanceCv:F4}");

            // Energy balance: FrictionPa + BendPa + JunctionPa ≈ TotalPressureDropPa (< 1%)
            float sumInternal = after.LossBreakdown.FrictionPa + after.LossBreakdown.BendPa + after.LossBreakdown.JunctionPa;
            float energyErr = MathF.Abs(sumInternal - after.TotalPressureDropPa) / MathF.Max(1e-3f, after.TotalPressureDropPa);
            float staticBalanceErr = MathF.Abs(after.StaticToTotalPressureDropPa - (after.TotalPressureDropPa + after.LossBreakdown.ExitDynamicPa))
                / MathF.Max(1e-3f, after.StaticToTotalPressureDropPa);

            Assert.True(energyErr < 0.01f, $"Energy balance error {energyErr:P3} exceeded 1% (sum={sumInternal:F2} vs dP={after.TotalPressureDropPa:F2}).");
            Assert.True(staticBalanceErr < 0.01f, $"Static-to-total balance error {staticBalanceErr:P3} exceeded 1%.");

            // 2. JunctionLossScale = 0.5f reduces over-prediction vs 1.0f while preserving Spearman rank order >= 0.95
            var dPs05 = new double[10];
            var dPs10 = new double[10];
            for (int i = 0; i < 10; i++)
            {
                float radiusScale = 0.75f + 0.055f * i;
                (VascularTopologyGraph gVar, VascularProblemSpec pVar) = BuildAsymmetric1To6Distributor(radiusScale);
                VascularHydraulicResult r05 = VascularHydraulics1D.Evaluate(gVar, pVar, fluidDefault);
                VascularHydraulicResult r10 = VascularHydraulics1D.Evaluate(gVar, pVar, fluidLegacy);
                Assert.True(r05.Converged && r10.Converged);
                Assert.True(r05.TotalPressureDropPa < r10.TotalPressureDropPa,
                    $"Expected JunctionLossScale=0.5 dP ({r05.TotalPressureDropPa}) < 1.0 dP ({r10.TotalPressureDropPa}).");
                dPs05[i] = r05.TotalPressureDropPa;
                dPs10[i] = r10.TotalPressureDropPa;
            }

            double spearman = ComputeSpearmanRankCorrelation(dPs05, dPs10);
            _output.WriteLine(
                $"[1-to-6 Distributor] Cv: {before.FlowImbalanceCv:F4} -> {after.FlowImbalanceCv:F4} | " +
                $"dP(0.5x)={after.TotalPressureDropPa:F1} Pa (Fric={after.LossBreakdown.FrictionPa:F1}, Bend={after.LossBreakdown.BendPa:F1}, Junc={after.LossBreakdown.JunctionPa:F1}, ExitDyn={after.LossBreakdown.ExitDynamicPa:F1}) | " +
                $"EnergyErr={energyErr:P3} | Spearman(0.5x vs 1.0x)={spearman:F4}");

            Assert.True(spearman >= 0.95, $"Spearman rank correlation {spearman:F4} fell below 0.95.");
        }

        private static double SolveColebrookWhiteSmooth(double re)
        {
            double f = 0.025;
            for (int i = 0; i < 40; i++)
            {
                double invSqrtF = -2.0 * Math.Log10(2.51 / (re * Math.Sqrt(f)));
                f = 1.0 / (invSqrtF * invSqrtF);
            }
            return f;
        }

        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem) BuildSinglePipe(
            float lengthMm, float radiusMm, int samples)
        {
            Vector3 p0 = Vector3.Zero;
            Vector3 p1 = new(lengthMm, 0f, 0f);
            var pts = new Vector3[samples];
            var radii = new float[samples];
            var fades = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                float u = i / (float)(samples - 1);
                pts[i] = Vector3.Lerp(p0, p1, u);
                radii[i] = radiusMm;
                fades[i] = 1f;
            }

            var nodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, p0, Vector3.UnitX, 0, 1f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Outlet, p1, -Vector3.UnitX, 0, 1f, new[] { 0 })
            };
            var edges = new[]
            {
                new VascularGraphEdge(0, 0, 1, 1f, radiusMm, radiusMm, lengthMm, pts, radii, fades)
            };
            var problem = new VascularProblemSpec(
                Name: "SinglePipe",
                Inlets: new[] { new VascularPort("in", p0, Vector3.UnitX, radiusMm, 1f) },
                Outlets: new[] { new VascularPort("out", p1, -Vector3.UnitX, radiusMm, 1f) },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-20f, -50f, -50f), new Vector3(lengthMm + 20f, 50f, 50f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(Vector3.UnitZ),
                WallThicknessEvaluator: _ => 1.5f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            return (new VascularTopologyGraph(nodes, edges, IsTree: true), problem);
        }

        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem) Build90DegBendPipe(
            float bendRadiusMm, float pipeRadiusMm, int samples)
        {
            var pts = new Vector3[samples];
            var radii = new float[samples];
            var fades = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                float theta = (MathF.PI * 0.5f) * (i / (float)(samples - 1));
                pts[i] = new Vector3(bendRadiusMm * MathF.Sin(theta), bendRadiusMm * (1f - MathF.Cos(theta)), 0f);
                radii[i] = pipeRadiusMm;
                fades[i] = 1f;
            }
            float arcLen = 0.5f * MathF.PI * bendRadiusMm;
            var nodes = new[]
            {
                new VascularGraphNode(0, VascularNodeKind.Inlet, pts[0], Vector3.UnitX, 0, 1f, new[] { 0 }),
                new VascularGraphNode(1, VascularNodeKind.Outlet, pts[^1], -Vector3.UnitY, 0, 1f, new[] { 0 })
            };
            var edges = new[]
            {
                new VascularGraphEdge(0, 0, 1, 1f, pipeRadiusMm, pipeRadiusMm, arcLen, pts, radii, fades)
            };
            var problem = new VascularProblemSpec(
                Name: "Bend90",
                Inlets: new[] { new VascularPort("in", pts[0], Vector3.UnitX, pipeRadiusMm, 1f) },
                Outlets: new[] { new VascularPort("out", pts[^1], -Vector3.UnitY, pipeRadiusMm, 1f) },
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-20f, -20f, -20f), new Vector3(bendRadiusMm + 30f, bendRadiusMm + 30f, 20f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(Vector3.UnitZ),
                WallThicknessEvaluator: _ => 1.5f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            return (new VascularTopologyGraph(nodes, edges, IsTree: true), problem);
        }

        private static (VascularTopologyGraph Graph, VascularProblemSpec Problem) BuildAsymmetric1To6Distributor(float radiusScale = 1.0f)
        {
            Vector3 pIn = new(0f, 0f, 0f);
            Vector3 pJ0 = new(35f, 0f, 0f);
            Vector3 pJ1 = new(70f, 28f, 0f);
            Vector3 pJ2 = new(75f, -22f, 0f);

            // 6 outlets with intentionally asymmetric path lengths
            Vector3[] pOuts =
            {
                new(105f, 55f, 0f),
                new(135f, 38f, 0f),
                new(175f, 18f, 0f),
                new(110f, -12f, 0f),
                new(150f, -35f, 0f),
                new(190f, -55f, 0f)
            };

            float rTrunk = 6.0f * radiusScale;
            float rMid = 4.6f * radiusScale;
            float rOut = 2.8f * radiusScale;

            static VascularGraphEdge Straight(int id, int u, int v, Vector3 a, Vector3 b, float r0, float r1, float w)
            {
                const int n = 21;
                var pts = new Vector3[n];
                var rads = new float[n];
                var fds = new float[n];
                for (int i = 0; i < n; i++)
                {
                    float t = i / (float)(n - 1);
                    pts[i] = Vector3.Lerp(a, b, t);
                    rads[i] = r0 + (r1 - r0) * CrossSectionSpec.SmoothStep(t);
                    fds[i] = 1f;
                }
                return new VascularGraphEdge(id, u, v, w, r0, r1, Vector3.Distance(a, b), pts, rads, fds);
            }

            var nodes = new List<VascularGraphNode>
            {
                new(0, VascularNodeKind.Inlet, pIn, Vector3.UnitX, 0, 1f, new[] { 0 }),
                new(1, VascularNodeKind.Junction, pJ0, Vector3.UnitX, -1, 1f, new[] { 0, 1, 2 }),
                new(2, VascularNodeKind.Junction, pJ1, Vector3.Normalize(pJ1 - pJ0), -1, 0.5f, new[] { 1, 3, 4, 5 }),
                new(3, VascularNodeKind.Junction, pJ2, Vector3.Normalize(pJ2 - pJ0), -1, 0.5f, new[] { 2, 6, 7, 8 })
            };
            var edges = new List<VascularGraphEdge>
            {
                Straight(0, 0, 1, pIn, pJ0, rTrunk, rTrunk, 6f),
                Straight(1, 1, 2, pJ0, pJ1, rMid, rMid, 3f),
                Straight(2, 1, 3, pJ0, pJ2, rMid, rMid, 3f)
            };

            var outletPorts = new VascularPort[6];
            for (int k = 0; k < 6; k++)
            {
                int parentId = k < 3 ? 2 : 3;
                Vector3 parentPos = k < 3 ? pJ1 : pJ2;
                int nodeId = 4 + k;
                int edgeId = 3 + k;
                Vector3 dir = Vector3.Normalize(pOuts[k] - parentPos);
                nodes.Add(new VascularGraphNode(nodeId, VascularNodeKind.Outlet, pOuts[k], -dir, k, 1f, new[] { edgeId }));
                edges.Add(Straight(edgeId, parentId, nodeId, parentPos, pOuts[k], rMid * 0.85f, rOut, 1f));
                outletPorts[k] = new VascularPort($"out_{k}", pOuts[k], -dir, rOut, 1f);
            }

            var problem = new VascularProblemSpec(
                Name: "Asymmetric1To6",
                Inlets: new[] { new VascularPort("in", pIn, Vector3.UnitX, rTrunk, 1f) },
                Outlets: outletPorts,
                KeepIn: new AxisAlignedBoxKeepIn(new Vector3(-20f, -100f, -30f), new Vector3(230f, 100f, 30f)),
                Obstacles: Array.Empty<VascularObstacleSpec>(),
                CostModifiers: Array.Empty<ISdfCostModifier>(),
                CrossSection: CrossSectionSpec.Circular(Vector3.UnitZ),
                WallThicknessEvaluator: _ => 1.5f,
                Limits: VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);

            return (new VascularTopologyGraph(nodes, edges, IsTree: true), problem);
        }

        private static double ComputeSpearmanRankCorrelation(double[] a, double[] b)
        {
            static double[] Ranks(double[] x)
            {
                int n = x.Length;
                int[] order = Enumerable.Range(0, n).OrderBy(i => x[i]).ToArray();
                var r = new double[n];
                for (int i = 0; i < n; i++) r[order[i]] = i + 1;
                return r;
            }
            double[] ra = Ranks(a), rb = Ranks(b);
            double meanA = ra.Average(), meanB = rb.Average();
            double cov = 0.0, varA = 0.0, varB = 0.0;
            for (int i = 0; i < ra.Length; i++)
            {
                double da = ra[i] - meanA, db = rb[i] - meanB;
                cov += da * db; varA += da * da; varB += db * db;
            }
            return cov / Math.Sqrt(Math.Max(1e-18, varA * varB));
        }
    }
}
