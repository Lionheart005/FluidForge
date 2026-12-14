using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Projects.TwoTierRing;
using FluidForge.Solvers.OpenFoam;
using Xunit;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>Per-channel Reynolds numbers of the 1D calculation and the advisory check against the CFD settings.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public class ChannelReynoldsTests
    {
        private static KV.VascularProblemSpec Problem() => new(
            "pipe",
            Array.Empty<KV.VascularPort>(), Array.Empty<KV.VascularPort>(),
            new KV.AxisAlignedBoxKeepIn(new Vector3(-500f), new Vector3(500f)),
            Array.Empty<KV.VascularObstacleSpec>(), Array.Empty<KV.ISdfCostModifier>(),
            KV.CrossSectionSpec.Create(KV.CrossSectionProfile.Circular, Vector3.UnitZ, 1f),
            _ => 2f, KV.VascularHardLimits.Default, Vector3.UnitZ);

        private static KV.VascularGraphEdge Edge(int id, int from, int to, Vector3 a, Vector3 b, float r)
            => new(id, from, to, 1f, r, r, 0f, new[] { a, b }, new[] { r, r }, new[] { 0f, 0f });

        /// <summary>Trunk (radius 5 mm) that splits symmetrically into two branches (radius 2.5 mm).</summary>
        private static KV.VascularTopologyGraph Tree()
        {
            Vector3 p0 = Vector3.Zero, p1 = new(50f, 0f, 0f), a = new(100f, 50f, 0f), b = new(100f, -50f, 0f);
            var nodes = new[]
            {
                new KV.VascularGraphNode(0, KV.VascularNodeKind.Inlet, p0, Vector3.UnitX, 0, 1f, new[] { 0 }),
                new KV.VascularGraphNode(1, KV.VascularNodeKind.Junction, p1, Vector3.UnitX, -1, 1f, new[] { 0, 1, 2 }),
                new KV.VascularGraphNode(2, KV.VascularNodeKind.Outlet, a, -Vector3.UnitX, 0, 1f, new[] { 1 }),
                new KV.VascularGraphNode(3, KV.VascularNodeKind.Outlet, b, -Vector3.UnitX, 1, 1f, new[] { 2 })
            };
            return new KV.VascularTopologyGraph(nodes, new[] { Edge(0, 0, 1, p0, p1, 5f), Edge(1, 1, 2, p1, a, 2.5f), Edge(2, 1, 3, p1, b, 2.5f) }, true);
        }

        [Fact]
        public void Edge_Reynolds_Matches_The_Pipe_Formula_And_Scales_With_The_Flow()
        {
            var fluid = new KV.VascularFluidProperties(1000f, 0.001f, 1e-4f);
            KV.VascularHydraulicResult res = KV.VascularHydraulics1D.Evaluate(Tree(), Problem(), fluid);

            // Re = 4 rho Q / (pi mu D): trunk D = 10 mm, branches D = 5 mm with half the flow -> the same Re.
            double expected = 4.0 * 1000.0 * 1e-4 / (Math.PI * 0.001 * 0.010);
            Assert.Equal(3, res.EdgeReynolds.Length);
            foreach (float re in res.EdgeReynolds) Assert.Equal(1.0, re / expected, 3);

            KV.VascularHydraulicResult half = KV.VascularHydraulics1D.Evaluate(Tree(), Problem(), fluid with { TotalVolumeFlowM3s = 5e-5f });
            Assert.Equal(0.5, half.EdgeReynolds[0] / res.EdgeReynolds[0], 3);

            KV.VascularChannelReynolds range = KV.VascularChannelReynolds.From(res, fluid);
            Assert.Equal(res.EdgeReynolds.Min(), range.Min);
            Assert.Equal(res.EdgeReynolds.Max(), range.Max);
            Assert.Equal(100f, range.FlowParameterM, 3);
            Assert.Equal(default, KV.VascularChannelReynolds.From(default, fluid));
        }

        private static Dictionary<string, float> Metrics(float min, float max, float flowParameter) => new()
        {
            [ChannelReynoldsMetrics.MinKey] = min,
            [ChannelReynoldsMetrics.MaxKey] = max,
            [ChannelReynoldsMetrics.FlowParameterKey] = flowParameter
        };

        [Theory]
        [InlineData("kOmegaSST", 30f, 3999f, true, true)]
        [InlineData("kOmegaSST", 30f, 4001f, false, true)]
        [InlineData("kOmegaSST", 30f, 9999f, false, true)]
        [InlineData("kOmegaSST", 30f, 10001f, false, false)]
        [InlineData("kOmegaSST", 1f, 5000f, false, false)]  // wall-resolved
        [InlineData("kOmegaSST", 1f, 3000f, true, false)]
        [InlineData("laminar", 30f, 500f, false, false)]
        [InlineData("kOmegaSST", 30f, 0f, true, true)]      // channel without flow
        public void Warnings_Follow_Model_And_Wall_Treatment(string model, float yPlus, float re, bool regime, bool wall)
        {
            var options = new OpenFoamOptions { TurbulenceModel = model, TargetYPlus = yPlus, Density = 1000f, DynamicViscosity = 0.001f };
            ChannelReynoldsRange range = ChannelReynoldsAdvisor.Resolve(Metrics(re, 50000f, 100f), options, 1e-4f)!.Value;

            IReadOnlyList<string> warnings = ChannelReynoldsAdvisor.Check(range, options);
            Assert.Equal(regime, warnings.Any(w => w.Contains("< 4000")));
            Assert.Equal(wall, warnings.Any(w => w.Contains("< 10000")));
            Assert.DoesNotContain(warnings, w => w.Contains("another fluid"));
        }

        [Fact]
        public void Reynolds_Is_Converted_To_The_Case_Fluid_And_A_Mismatch_Is_Reported()
        {
            var options = new OpenFoamOptions { TurbulenceModel = "kOmegaSST", TargetYPlus = 30f, Density = 1000f, DynamicViscosity = 0.004f };
            ChannelReynoldsRange range = ChannelReynoldsAdvisor.Resolve(Metrics(12000f, 40000f, 100f), options, 1e-4f)!.Value;

            Assert.Equal(3000f, range.Min, 1);
            Assert.Equal(10000f, range.Max, 1);
            Assert.Equal(25f, range.FlowParameterM, 3);
            Assert.Contains(ChannelReynoldsAdvisor.Check(range, options), w => w.Contains("another fluid"));
            Assert.Contains(ChannelReynoldsAdvisor.Check(range, options), w => w.Contains("< 4000"));
        }

        [Fact]
        public void Projects_Without_A_1D_Calculation_Are_Not_Checked()
        {
            var options = new OpenFoamOptions();
            Assert.Null(ChannelReynoldsAdvisor.Resolve(null, options, 1e-4f));
            Assert.Null(ChannelReynoldsAdvisor.Resolve(new Dictionary<string, float> { ["Volume"] = 1f }, options, 1e-4f));
            Assert.Null(ChannelReynoldsAdvisor.Resolve(Metrics(1f, 2f, 0f), options, 1e-4f));
            Assert.Null(ChannelReynoldsAdvisor.Resolve(Metrics(1f, 2f, 100f), options, 0f));
        }

        [Fact]
        public void TwoTierRing_Base_Design_Is_Turbulent_Without_A_Warning()
        {
            IProjectDefinition definition = ProjectRegistry.Discover(typeof(Program).Assembly).Resolve("TwoTierRing");
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, null);
            OpenFoamOptions options = context.LoadSolverOptions<OpenFoamOptions>("openfoam");
            KV.VascularNetwork net = KV.VascularEngine.Build(
                TwoTierRingProblem.BuildSpec(context.Project), TwoTierRingProblem.ToOptions(context.Project.BaseParameters, context.Project), null, TwoTierRingProblem.Fluid);

            var geometry = new GeometryResult();
            geometry.AddChannelReynolds(net.ChannelReynolds);
            ChannelReynoldsRange range = ChannelReynoldsAdvisor.Resolve(geometry.Metrics, options, options.InletVolumetricFlowRate)!.Value;

            // 50 L/min of 40 degC water over 20 outlets of 4 mm is Re 20,000 each; the weakest channel stays above 10,000.
            Assert.InRange(range.Min, 10000f, 20500f);
            Assert.Empty(ChannelReynoldsAdvisor.Check(range, options));
            Assert.Equal(1f, range.FlowRatio, 2);
        }
    }
}
