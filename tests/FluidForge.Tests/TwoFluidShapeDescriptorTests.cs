using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using PicoGK;
using Xunit;
using Xunit.Abstractions;
using static FluidForge.Kernels.PicoGk.HeatExchanger.TwoFluidOperators;

namespace FluidForge.Tests
{
    /// <summary>O5: shape descriptor (measurements only) and the split of hard gates vs. measured values.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoFluidShapeDescriptorTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private static readonly Vector3 Mn = Vector3.Zero, Mx = new(40f, 20f, 16f);
        private readonly ITestOutputHelper _output;

        public TwoFluidShapeDescriptorTests(ITestOutputHelper output) => _output = output;

        private static void Run(Action body) => VascularVoxelBuilderTests.RunPicoGk(Vox, body);

        private static HeatExchangerPrintabilitySpec Print() => new(1.0f, 1.0f, 45f, Vox);

        // ------------------------------------------------------------------------------------------------
        // helpers: a single horizontal tube along X inside a solid block (open at x = 0 and x = 40)
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> Tube(Func<float, float> radius, Func<float, float> yCentre)
            => p => MathF.Max(
                new Vector2(p.Y - yCentre(p.X), p.Z - 8f).Length() - radius(p.X),
                HeatExchangerGeometryOps.BoxSdf(p, Mn, Mx));

        private static HeatExchangerGeometry TubeGeometry(Func<Vector3, float> fluidSdf, Action<Voxels, Voxels>? modify = null)
        {
            Voxels fluid = HeatExchangerGeometryOps.RenderSdf(fluidSdf, Mn, Mx);
            Voxels solid = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, Mn, Mx), Mn, Mx);
            solid.BoolSubtract(fluid);
            modify?.Invoke(solid, fluid);
            FinEnvelopeSpec env = FinEnvelopeSpec.Custom(fluid, baseplateThicknessMm: 1.5f, flowDirection: Vector3.UnitX);
            var domains = new List<FluidDomain> { new("fluid", fluid, EnvelopeFace.XMin, EnvelopeFace.XMax) };
            return new HeatExchangerGeometry(env, solid, domains, new FinNominalMetrics(2f, float.NaN, "O5 test tube"), hasHeatedBase: false);
        }

        private static Func<Vector3, float> Straight() => Tube(_ => 3f, _ => 10f);
        private static Func<Vector3, float> Waisted() => Tube(x => 3f - 1.8f * MathF.Exp(-MathF.Pow((x - 20f) / 3f, 2f)), _ => 10f);
        private static Func<Vector3, float> Winding() => Tube(_ => 3f, x => 10f + 4f * MathF.Sin(2f * MathF.PI * x / 20f));
        /// <summary>Very uneven (waist + meander + swelling), horizontal → large unsupported cavity ceilings.</summary>
        private static Func<Vector3, float> Uneven() => Tube(
            x => 3f - 1.5f * MathF.Exp(-MathF.Pow((x - 12f) / 2.5f, 2f)) + 1.5f * MathF.Exp(-MathF.Pow((x - 28f) / 3f, 2f)),
            x => 10f + 3f * MathF.Sin(2f * MathF.PI * x / 25f));

        private static TwoFluidShapeDescriptor Describe(Func<Vector3, float> sdf)
        {
            using HeatExchangerGeometry geo = TubeGeometry(sdf);
            return TwoFluidShapeAnalyzer.Analyze(geo, Vox);
        }

        private static TwoFluidFieldSpec FieldSpec(ITwoFluidField field)
        {
            Vector3 mn = Vector3.Zero, mx = new(24, 20, 16);
            var ports = new List<TwoFluidPort>
            {
                new(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.All()),
                new(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.All()),
                new(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, PortRegionSpec.All()),
                new(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, PortRegionSpec.All())
            };
            return new TwoFluidFieldSpec(p => HeatExchangerGeometryOps.BoxSdf(p, mn, mx), mn, mx, field, _ => 1.5f, ports) { OuterShellThicknessMm = 1.5f };
        }

        private static void AssertSameVector(double[] a, double[] b)
        {
            Assert.Equal(a.Length, b.Length);
            for (int i = 0; i < a.Length; i++)
                Assert.True(double.IsNaN(a[i]) ? double.IsNaN(b[i]) : Math.Abs(a[i] - b[i]) < 1e-6, $"feature {i}: {a[i]} vs {b[i]}");
        }

        // ------------------------------------------------------------------------------------------------
        // pure tests
        // ------------------------------------------------------------------------------------------------
        [Fact]
        public void Printability_Defaults_Keep_Legacy_Gates_On()
        {
            HeatExchangerPrintabilitySpec p = Print();
            Assert.True(p.EnforceOverhangGate);
            Assert.True(p.EnforceFloatingStartGate);
            Assert.Null(new HeatExchangerAssemblyOptions("x").ComputeShapeDescriptor);
        }

        [Fact]
        public void Width_Distribution_Statistics_And_Uniformity()
        {
            ChannelWidthDistribution d = ChannelWidthDistribution.FromSamples(Enumerable.Range(1, 11).Select(i => (float)i).ToList(), true);
            Assert.Equal(1f, d.MinMm);
            Assert.Equal(11f, d.MaxMm);
            Assert.Equal(6f, d.MedianMm, 4);
            Assert.Equal(2f, d.P10Mm, 4);
            Assert.Equal(10f, d.P90Mm, 4);
            Assert.Equal(0.2f, d.UniformityRatio, 4);
            Assert.Equal(11, d.SampleCount);
            Assert.Equal(0f, ChannelWidthDistribution.FromSamples(Array.Empty<float>(), false).UniformityRatio);
        }

        [Fact]
        public void BranchCount_Is_Minus_One_For_Open_Mesh_And_Zero_For_Closed_Tetrahedron()
        {
            Vector3 a = new(0, 0, 0), b = new(1, 0, 0), c = new(1, 1, 0), d = new(0, 1, 0), e = new(0, 0, 1);
            // open square of two triangles: 4 boundary edges with run length 1
            var square = new List<FluidForge.Core.StlTriangle> { new(a, b, c), new(a, c, d) };
            TwoFluidShapeAnalyzer.AnalyzeTopologyAndCurvature(square, out _, out int open);
            Assert.Equal(-1, open);

            // closed, outward-oriented tetrahedron: genus 0
            var tet = new List<FluidForge.Core.StlTriangle> { new(a, c, b), new(a, b, e), new(b, c, e), new(c, a, e) };
            TwoFluidShapeAnalyzer.AnalyzeTopologyAndCurvature(tet, out _, out int closed);
            Assert.Equal(0, closed);
        }

        [Fact]
        public void Feature_Vector_Has_Fixed_Length_And_Distance_Skips_NaN()
        {
            var a = new TwoFluidShapeDescriptor { Fluids = new[] { new FluidShapeMetrics { Name = "fluid", VolumeMm3 = 1000f, SurfaceToVolumePerMm = 1f } } };
            var b = a with { SolidVolumeFraction = 0.5f };
            Assert.Equal(TwoFluidShapeDescriptor.FeatureCount, a.FeatureVector().Length);
            Assert.Equal(TwoFluidShapeDescriptor.FeatureCount, new TwoFluidShapeDescriptor().FeatureVector().Length);
            Assert.Equal(0.0, a.DistanceTo(a));
            Assert.True(a.DistanceTo(b) > 0.0);
            Assert.False(double.IsNaN(a.DistanceTo(b)));
        }

        [Fact]
        public void Distance_Penalises_One_Sided_NaN_And_Ignores_Two_Sided_NaN()
        {
            var m = new FluidShapeMetrics { Name = "fluid", VolumeMm3 = 1000f, SurfaceToVolumePerMm = 1f, Tortuosity = float.NaN };
            var a = new TwoFluidShapeDescriptor { Fluids = new[] { m } };
            var b = new TwoFluidShapeDescriptor { Fluids = new[] { m with { Tortuosity = 1f } } };   // only the tortuosity becomes measurable
            Assert.Equal(0.0, a.DistanceTo(a));                       // NaN on both sides: skipped
            double d = a.DistanceTo(b);
            Assert.True(d > 0.0 && double.IsFinite(d), $"one-sided NaN must cost a penalty, got {d}");
            Assert.Equal(d, b.DistanceTo(a), 12);
            Assert.Equal(0.0, new TwoFluidShapeDescriptor().DistanceTo(new TwoFluidShapeDescriptor { SolidVolumeFraction = 0f }));
        }

        [Fact]
        public void Json_Roundtrip_Preserves_Descriptor_Including_NaN()
        {
            var d = new TwoFluidShapeDescriptor
            {
                Fluids = new[]
                {
                    new FluidShapeMetrics
                    {
                        Name = "hot", VolumeMm3 = 812f, WettedSurfaceMm2 = 640f, SurfaceToVolumePerMm = 0.79f, MinCrossSectionMm2 = 12.5f,
                        MeanAbsCurvaturePerMm = 0.3f, Tortuosity = float.NaN, BranchCount = 3,
                        ChannelWidths = ChannelWidthDistribution.FromSamples(new[] { 1f, 2f, 3f, 4f }, true)
                    },
                    new FluidShapeMetrics { Name = "cold", VolumeMm3 = 700f, Tortuosity = 1.3f }
                },
                TotalSurfaceToVolumePerMm = 0.9f, SolidVolumeFraction = 0.4f, OverhangAreaFraction = 0.12f, FloatingStartCount = 2
            };
            string json = d.ToJson();
            _output.WriteLine(json);
            TwoFluidShapeDescriptor back = TwoFluidShapeDescriptor.FromJson(json);
            Assert.Equal(2, back.Fluids.Count);
            Assert.Equal("cold", back.Fluids[1].Name);
            Assert.True(float.IsNaN(back.Fluids[0].Tortuosity));
            Assert.Equal(d.Fluids[0].ChannelWidths, back.Fluids[0].ChannelWidths);
            AssertSameVector(d.FeatureVector(), back.FeatureVector());
            Assert.Equal(0.0, d.DistanceTo(back));
        }

        // ------------------------------------------------------------------------------------------------
        // PicoGK: measurements
        // ------------------------------------------------------------------------------------------------
        [RequiresPicoGkFact]
        public void MinCrossSection_Of_Waisted_Channel_Is_Smaller_Than_Uniform_Channel()
        {
            Run(() =>
            {
                FluidShapeMetrics straight = Describe(Straight()).Fluids.Single();
                FluidShapeMetrics waist = Describe(Waisted()).Fluids.Single();
                _output.WriteLine($"min cross-section: straight {straight.MinCrossSectionMm2:0.00} mm2, waist {waist.MinCrossSectionMm2:0.00} mm2");
                Assert.True(straight.MinCrossSectionMm2 > 20f, "π·3² ≈ 28 mm²");
                Assert.True(waist.MinCrossSectionMm2 < 0.5f * straight.MinCrossSectionMm2);
                Assert.True(waist.ChannelWidths.UniformityRatio < straight.ChannelWidths.UniformityRatio + 1e-3f);
            });
        }

        [RequiresPicoGkFact]
        public void Tortuosity_Of_Winding_Channel_Exceeds_Straight_Channel()
        {
            Run(() =>
            {
                FluidShapeMetrics straight = Describe(Straight()).Fluids.Single();
                FluidShapeMetrics winding = Describe(Winding()).Fluids.Single();
                _output.WriteLine($"tortuosity: straight {straight.Tortuosity:0.000}, winding {winding.Tortuosity:0.000}; branches {straight.BranchCount}/{winding.BranchCount}");
                Assert.True(float.IsFinite(straight.Tortuosity) && straight.Tortuosity >= 1f);
                Assert.True(float.IsFinite(winding.Tortuosity) && winding.Tortuosity >= 1f);
                Assert.True(winding.Tortuosity > straight.Tortuosity);
                Assert.Equal(0, straight.BranchCount);
                Assert.True(straight.ChannelWidths.SampleCount > 0);
                Assert.InRange(straight.ChannelWidths.MedianMm, 3f, 7f);    // tube diameter 6 mm, coarse sampling
            });
        }

        [RequiresPicoGkFact]
        public void Different_Field_Shapes_Give_Different_Features_And_Identical_Shapes_Zero_Distance()
        {
            Run(() =>
            {
                ITwoFluidField plates = new DelegateTwoFluidField(p => p.Z - 8f);
                ITwoFluidField gyroid = new DelegateTwoFluidField(p =>
                    MathF.Sin(0.4f * p.X) * MathF.Cos(0.4f * p.Y) + MathF.Sin(0.4f * p.Y) * MathF.Cos(0.4f * p.Z) + MathF.Sin(0.4f * p.Z) * MathF.Cos(0.4f * p.X));
                ITwoFluidField curved = NoiseWarp(gyroid, 1.5f, 0.12f, 7);

                var descriptors = new List<TwoFluidShapeDescriptor>();
                foreach (ITwoFluidField f in new[] { plates, gyroid, curved })
                {
                    using HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(FieldSpec(f));
                    TwoFluidShapeDescriptor d1 = TwoFluidShapeAnalyzer.Analyze(geo, Vox);
                    TwoFluidShapeDescriptor d2 = TwoFluidShapeAnalyzer.Analyze(geo, Vox);
                    Assert.Equal(0.0, d1.DistanceTo(d2));                       // deterministic
                    AssertSameVector(d1.FeatureVector(), d2.FeatureVector());
                    Assert.Equal(2, d1.Fluids.Count);
                    Assert.Equal(TwoFluidShapeDescriptor.FeatureCount, d1.FeatureVector().Length);
                    descriptors.Add(d1);
                    _output.WriteLine(string.Join(", ", d1.FeatureVector().Select(x => x.ToString("0.###"))));
                }

                for (int i = 0; i < descriptors.Count; i++)
                    for (int j = i + 1; j < descriptors.Count; j++)
                    {
                        double dist = descriptors[i].DistanceTo(descriptors[j]);
                        _output.WriteLine($"distance {i}-{j}: {dist:0.0000}");
                        Assert.True(dist > 1e-3, $"shapes {i} and {j} must differ");
                        Assert.Equal(dist, descriptors[j].DistanceTo(descriptors[i]), 9);
                    }
                Assert.True(descriptors[1].Fluids[0].BranchCount > descriptors[0].Fluids[0].BranchCount, "gyroid labyrinth has loops, plate layer has none");
            });
        }

        // ------------------------------------------------------------------------------------------------
        // PicoGK: hard gates vs. measured values
        // ------------------------------------------------------------------------------------------------
        [RequiresPicoGkFact]
        public void Uneven_Overhanging_But_Dense_Shape_Passes_Without_Overhang_Limit()
        {
            Run(() =>
            {
                HeatExchangerPrintabilitySpec strict = Print() with { EnforceFloatingStartGate = false, MaxOverhangAreaFraction = 0.01f };
                using HeatExchangerGeometry geo = TubeGeometry(Uneven());

                // with an overhang limit: rejected, nothing written
                HeatExchangerGateException ex = Assert.Throws<HeatExchangerGateException>(
                    () => HeatExchangerPartAssembler.Assemble(geo, strict, new HeatExchangerAssemblyOptions(Sub("uneven_strict"))));
                Assert.True(ex.Report.OverhangAreaFraction > strict.MaxOverhangAreaFraction, $"fraction {ex.Report.OverhangAreaFraction}");
                Assert.All(ex.Report.Violations, v => Assert.Contains("Overhang", v, StringComparison.OrdinalIgnoreCase));

                // without an overhang limit: passes, overhang still measured and reported
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Assemble(
                    geo, strict with { EnforceOverhangGate = false },
                    new HeatExchangerAssemblyOptions(Sub("uneven_open")) { ComputeShapeDescriptor = true });
                Assert.True(r.GateReport.Passed);
                Assert.Empty(r.GateReport.Violations);
                Assert.Equal(ex.Report.OverhangAreaFraction, r.OverhangAreaFraction, 5);
                Assert.Equal(r.OverhangAreaFraction, r.GateReport.OverhangAreaFraction);
                Assert.True(r.InletOutletConnected);
                Assert.True(r.FluidWatertight && r.SolidWatertight);
                Assert.NotNull(r.ShapeDescriptor);
                Assert.Equal(r.OverhangAreaFraction, r.ShapeDescriptor!.OverhangAreaFraction);
                FluidShapeMetrics m = r.ShapeDescriptor.Fluids.Single();
                _output.WriteLine($"uneven: overhang {r.OverhangAreaFraction:0.000}, uniformity {m.ChannelWidths.UniformityRatio:0.00}, tortuosity {m.Tortuosity:0.000}, minA {m.MinCrossSectionMm2:0.0}");
                Assert.True(m.ChannelWidths.UniformityRatio < 0.9f, "very uneven channel");
            });
        }

        [RequiresPicoGkFact]
        public void Floating_Start_Gate_Is_Hard_By_Default_And_Measured_Only_When_Disabled()
        {
            Run(() =>
            {
                Vector3 c = new(20f, 10f, 8f);
                using HeatExchangerGeometry geo = TubeGeometry(Tube(_ => 4f, _ => 10f), (solid, fluid) =>
                {
                    using Voxels blob = HeatExchangerGeometryOps.RenderSdf(p => (p - c).Length() - 1.2f, c - new Vector3(2f), c + new Vector3(2f));
                    solid.BoolAdd(blob);
                    fluid.BoolSubtract(blob);
                });
                HeatExchangerPrintabilitySpec print = Print() with { EnforceOverhangGate = false };

                HeatExchangerGateException ex = Assert.Throws<HeatExchangerGateException>(
                    () => HeatExchangerPartAssembler.Assemble(geo, print, new HeatExchangerAssemblyOptions(Sub("float_strict"))));
                Assert.True(ex.Report.FloatingStartCount > 0);
                Assert.Contains(ex.Report.Violations, v => v.Contains("floating", StringComparison.OrdinalIgnoreCase));

                // measured only: the floating-start violation disappears, the count stays in the report
                try
                {
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Assemble(
                        geo, print with { EnforceFloatingStartGate = false }, new HeatExchangerAssemblyOptions(Sub("float_open")));
                    Assert.Equal(ex.Report.FloatingStartCount, r.FloatingStartCount);
                }
                catch (HeatExchangerGateException rest)
                {
                    Assert.DoesNotContain(rest.Report.Violations, v => v.Contains("floating", StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(ex.Report.FloatingStartCount, rest.Report.FloatingStartCount);
                }
            });
        }

        [RequiresPicoGkFact]
        public void ComputeShapeDescriptor_Option_Controls_Result_Descriptor()
        {
            Run(() =>
            {
                var spec = new TechnicalFinSpec(TechnicalFinKind.StraightPlate,
                    FinEnvelopeSpec.Rectangular(Vector3.Zero, new Vector3(30f, 24f, 12f), baseplateThicknessMm: 1.5f),
                    FinHeightMm: 8f, ThicknessMm: 1.4f, PitchMm: 4f);

                HeatExchangerBuildResult legacy = HeatExchangerPartAssembler.Build(spec, Print(), new HeatExchangerAssemblyOptions(Sub("sd_off")));
                Assert.Null(legacy.ShapeDescriptor);

                HeatExchangerBuildResult on = HeatExchangerPartAssembler.Build(spec, Print(), new HeatExchangerAssemblyOptions(Sub("sd_on")) { ComputeShapeDescriptor = true });
                Assert.NotNull(on.ShapeDescriptor);
                FluidShapeMetrics m = on.ShapeDescriptor!.Fluids.Single();
                Assert.Equal("fluid", m.Name);
                Assert.True(m.VolumeMm3 > 0f && m.WettedSurfaceMm2 > 0f);
                Assert.True(m.MinCrossSectionMm2 > 0f);
                Assert.True(on.ShapeDescriptor.SolidVolumeFraction is > 0f and < 1f);
                Assert.Equal(on.FloatingStartCount, on.ShapeDescriptor.FloatingStartCount);
            });
        }
    }
}
