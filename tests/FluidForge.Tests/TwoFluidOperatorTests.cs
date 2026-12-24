using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;
using Xunit.Abstractions;
using static FluidForge.Kernels.PicoGk.HeatExchanger.TwoFluidOperators;

namespace FluidForge.Tests
{
    /// <summary>O2: nestable two-fluid field operators.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoFluidOperatorTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private const float Wall = 1.5f;
        private const float Shell = 1.5f;
        private readonly ITestOutputHelper _output;

        public TwoFluidOperatorTests(ITestOutputHelper output) => _output = output;

        private static readonly ITwoFluidField A = new DelegateTwoFluidField(p =>
            MathF.Sin(0.7f * p.X + 0.3f) + 0.8f * MathF.Cos(0.5f * p.Y - 0.2f * p.Z) + 0.1f * p.Z);

        private static readonly ITwoFluidField B = new DelegateTwoFluidField(p =>
            MathF.Sin(0.4f * p.X) * MathF.Cos(0.4f * p.Y) + MathF.Sin(0.4f * p.Y) * MathF.Cos(0.4f * p.Z) + MathF.Sin(0.4f * p.Z) * MathF.Cos(0.4f * p.X));

        private static IEnumerable<Vector3> Probes()
        {
            var rng = new Random(42);
            for (int i = 0; i < 200; i++)
                yield return new Vector3((float)rng.NextDouble() * 40f - 20f, (float)rng.NextDouble() * 40f - 20f, (float)rng.NextDouble() * 40f - 20f);
        }

        private static void AssertSame(ITwoFluidField expected, ITwoFluidField actual, float tol = 1e-5f)
        {
            foreach (Vector3 p in Probes())
                Assert.True(MathF.Abs(expected.Evaluate(p) - actual.Evaluate(p)) <= tol, $"mismatch at {p}: {expected.Evaluate(p)} vs {actual.Evaluate(p)}");
        }

        private static IEnumerable<ITwoFluidField> AllOperators() => new ITwoFluidField[]
        {
            Blend(A, B, 0.3f),
            Blend(A, B, p => 0.5f + 0.05f * p.X),
            Warp(A, p => p + new Vector3(1, 2, 3)),
            Rotate(A, new Vector3(1, 1, 0), 0.7f, new Vector3(1, 2, 3)),
            Twist(A, Vector3.UnitZ, 0.05f),
            Bend(A, Vector3.UnitX, Vector3.UnitY, 0.02f),
            Stretch(A, new Vector3(1.5f, 0.8f, 1f)),
            NoiseWarp(A, 1.2f, 0.1f, 7),
            Scale(A, 1.7f, new Vector3(2, 0, 0)),
            Scale(A, p => float.NaN),
            Bias(A, 0.25f),
            Bias(A, p => 0.01f * p.Y),
            Modulate(A, B, (x, m) => x + m),
            ModulateScale(A, B, 0.5f, 1f),
            Mirror(A, new Vector3(1, 0, 0), new Vector3(1, 0.2f, 0)),
            RotationalSymmetry(A, 5),
            RadialSymmetry(A)
        };

        // ------------------------------------------------------------------------------------------------
        // pure tests
        // ------------------------------------------------------------------------------------------------
        [Fact]
        public void Every_Operator_Is_Deterministic()
        {
            foreach (ITwoFluidField f in AllOperators())
                foreach (Vector3 p in Probes())
                {
                    float v1 = f.Evaluate(p), v2 = f.Evaluate(p);
                    Assert.Equal(BitConverter.SingleToInt32Bits(v1), BitConverter.SingleToInt32Bits(v2));
                    Assert.True(float.IsFinite(v1), $"{f.GetType().Name} non-finite at {p}");
                }
        }

        [Fact]
        public void Neutral_Values_Leave_The_Field_Unchanged()
        {
            AssertSame(A, Blend(A, B, 0f), 0f);
            AssertSame(B, Blend(A, B, 1f), 0f);
            AssertSame(A, Warp(A, Identity), 0f);
            AssertSame(A, Rotate(A, Vector3.UnitZ, 0f));
            AssertSame(A, Twist(A, Vector3.UnitY, 0f));
            AssertSame(A, Bend(A, Vector3.UnitX, Vector3.UnitZ, 0f));
            AssertSame(A, Stretch(A, Vector3.One));
            AssertSame(A, NoiseWarp(A, 0f, 0.2f, 3), 0f);
            AssertSame(A, Scale(A, 1f));
            AssertSame(A, Scale(A, 1f, new Vector3(5, -3, 2)));
            AssertSame(A, Bias(A, 0f), 0f);
            AssertSame(A, ModulateScale(A, B, gain: 0f, bias: 1f), 0f);
            AssertSame(A, RotationalSymmetry(A, 1, mirrorSector: false));
        }

        [Fact]
        public void Rotate_Turns_The_Pattern_By_Positive_Angle()
        {
            var spot = new DelegateTwoFluidField(p => -(p - new Vector3(5, 0, 0)).LengthSquared());
            ITwoFluidField r = Rotate(spot, Vector3.UnitZ, MathF.PI / 2f);
            Assert.Equal(0f, r.Evaluate(new Vector3(0, 5, 0)), 4);
        }

        [Fact]
        public void Mirror_Is_Exactly_Symmetric()
        {
            Vector3 c = new(1, -2, 0.5f);
            Vector3 n = Vector3.Normalize(new Vector3(1, 0.3f, -0.2f));
            ITwoFluidField m = Mirror(A, c, n);
            foreach (Vector3 p in Probes())
            {
                float d = Vector3.Dot(p - c, n);
                Vector3 reflected = p - 2f * d * n;
                Assert.InRange(MathF.Abs(m.Evaluate(p) - m.Evaluate(reflected)), 0f, 1e-5f);
                if (d >= 0f) Assert.Equal(A.Evaluate(p), m.Evaluate(p));
            }
        }

        [Fact]
        public void RotationalSymmetry_Is_Fold_Invariant_And_Continuous_At_Sector_Borders()
        {
            const int fold = 6;
            Vector3 pivot = new(1, 2, 0);
            ITwoFluidField s = RotationalSymmetry(A, fold, Vector3.UnitZ, pivot);
            float sector = 2f * MathF.PI / fold;
            foreach (Vector3 p in Probes())
            {
                Vector3 d = p - pivot;
                Vector3 rotated = pivot + Vector3.Transform(d, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, sector));
                Assert.Equal(s.Evaluate(p), s.Evaluate(rotated), 3);
            }
            // continuity across a sector border
            for (int k = 0; k < fold; k++)
                foreach (float r in new[] { 2f, 7f, 13f })
                {
                    float border = k * sector, eps = 1e-3f;
                    Vector3 Pt(float phi) => pivot + new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), 1.5f);
                    Assert.True(MathF.Abs(s.Evaluate(Pt(border - eps)) - s.Evaluate(Pt(border + eps))) < 0.02f, $"jump at sector border {k}, r {r}");
                }
        }

        [Fact]
        public void RadialSymmetry_Depends_Only_On_Radius_And_Height()
        {
            ITwoFluidField s = RadialSymmetry(A);
            foreach (Vector3 p in Probes())
            {
                Vector3 rotated = Vector3.Transform(p, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.234f));
                Assert.Equal(s.Evaluate(p), s.Evaluate(rotated), 3);
            }
        }

        [Fact]
        public void NoiseWarp_Is_Bit_Identical_Per_Seed_And_Differs_Across_Seeds()
        {
            ITwoFluidField n1 = NoiseWarp(A, 2f, 0.15f, 123);
            ITwoFluidField n1b = NoiseWarp(A, 2f, 0.15f, 123);
            ITwoFluidField n2 = NoiseWarp(A, 2f, 0.15f, 124);
            int differing = 0;
            foreach (Vector3 p in Probes())
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(n1.Evaluate(p)), BitConverter.SingleToInt32Bits(n1b.Evaluate(p)));
                if (MathF.Abs(n1.Evaluate(p) - n2.Evaluate(p)) > 1e-4f) differing++;
            }
            Assert.True(differing > 100, $"only {differing} probes differ");
        }

        private static float ZeroCrossingX(ITwoFluidField f, float lo, float hi)
        {
            float flo = f.Evaluate(new Vector3(lo, 0, 0));
            for (int i = 0; i < 60; i++)
            {
                float mid = 0.5f * (lo + hi), fm = f.Evaluate(new Vector3(mid, 0, 0));
                if (MathF.Sign(fm) == MathF.Sign(flo)) { lo = mid; flo = fm; } else hi = mid;
            }
            return 0.5f * (lo + hi);
        }

        [Fact]
        public void Normalization_Marker_Propagates_Only_Through_Normalized_Inner_Fields()
        {
            var steep = new DelegateTwoFluidField(p => 10f * p.X);
            Assert.False(TwoFluidFieldNormalization.IsNormalized(steep));
            Assert.False(TwoFluidFieldNormalization.IsNormalized(new BiasField(steep, _ => 1f)));
            Assert.False(TwoFluidFieldNormalization.IsNormalized(Blend(steep, steep, 0.5f)));
            ITwoFluidField norm = NormalizeDistance(steep, saturationMm: 0f);
            Assert.True(TwoFluidFieldNormalization.IsNormalized(norm));
            Assert.True(TwoFluidFieldNormalization.IsNormalized(new BiasField(norm, _ => 1f)));
            Assert.True(TwoFluidFieldNormalization.IsNormalized(BlendNormalized(steep, steep, 0.5f)));
            Assert.True(TwoFluidFieldNormalization.IsNormalized(Blend(norm, norm, 0.5f)));
            Assert.Same(norm, NormalizeDistance(norm, saturationMm: 0f)); // no re-wrap, no double division
        }

        [Fact]
        public void NormalizeDistance_Is_Single_Pass_And_Smoothly_Saturated()
        {
            var steep = new DelegateTwoFluidField(p => 10f * p.X);
            ITwoFluidField norm = NormalizeDistance(steep, saturationMm: 8f);
            Assert.Equal(8f * MathF.Tanh(0.6f / 8f), norm.Evaluate(new Vector3(0.6f, 0, 0)), 3); // ≈ 0.5989 mm
            Assert.InRange(norm.Evaluate(new Vector3(50f, 0, 0)), 7.9f, 8f);                    // bounded, no spikes
            // biased normalised field: evaluated as is (no second |∇ψ| division)
            var biased = new BiasField(norm, p => 3f * p.X);
            Vector3 q = new(0.5f, 0, 0);
            Assert.Equal(biased.Evaluate(q), TwoFluidFieldNormalization.EvaluateSignedDistance(biased, q, 0.25f, 0.05f), 6);
            // raw path uses the kink-free sqrt(g² + g_min²) regularisation
            Assert.Equal(1f / MathF.Sqrt(100f + 0.0025f), TwoFluidFieldNormalization.EvaluateSignedDistance(steep, new Vector3(0.1f, 0, 0), 0.25f, 0.05f), 5);
        }

        [Fact]
        public void BlendNormalized_Preserves_Midpoint_Between_Unbalanced_Gradients()
        {
            var a = new DelegateTwoFluidField(p => p.X);
            var b = new DelegateTwoFluidField(p => 100f * (p.X - 2f));
            float xNorm = ZeroCrossingX(BlendNormalized(a, b, 0.5f), -5f, 5f);
            float xRaw = ZeroCrossingX(Blend(a, b, 0.5f), -5f, 5f);
            Assert.InRange(xNorm, 0.98f, 1.02f);
            Assert.True(MathF.Abs(xRaw - 1f) > 0.5f, $"raw blend zero at {xRaw}, expected far from 1");
        }

        [Fact]
        public void BlendNormalized_Is_Neutral_At_Weight_0_And_1()
        {
            var a = new DelegateTwoFluidField(p => 5f * (p.X - 0.7f));
            var b = new DelegateTwoFluidField(p => 100f * (p.X - 2.3f));
            Assert.InRange(ZeroCrossingX(BlendNormalized(a, b, 0f), -5f, 5f), 0.69f, 0.71f);
            Assert.InRange(ZeroCrossingX(BlendNormalized(a, b, 1f), -5f, 5f), 2.29f, 2.31f);
            Assert.InRange(ZeroCrossingX(BlendNormalized(a, b, _ => 0f), -5f, 5f), 0.69f, 0.71f);
            Assert.InRange(ZeroCrossingX(BlendNormalized(a, b, _ => 1f), -5f, 5f), 2.29f, 2.31f);

            // Continuity across the t = 0 clamped border (no jump that would spike |∇φ| into a solid seam).
            ITwoFluidField ramp = BlendNormalized(a, b, p => p.Y);
            float vAt0 = ramp.Evaluate(new Vector3(1.5f, 0f, 0f));
            float vAtEps = ramp.Evaluate(new Vector3(1.5f, 1e-3f, 0f));
            Assert.InRange(MathF.Abs(vAtEps - vAt0), 0f, 0.02f);
        }

        [Fact]
        public void Bias_Scale_Blend_Behave_As_Specified()
        {
            Vector3 p = new(3, -1, 2);
            Assert.Equal(A.Evaluate(p) + 0.4f, Bias(A, 0.4f).Evaluate(p), 5);
            Assert.Equal(A.Evaluate(p * 2f), Scale(A, 2f).Evaluate(p), 5);
            Assert.Equal(A.Evaluate(p * 1e-4f), Scale(A, -3f).Evaluate(p), 5);
            Assert.Equal(A.Evaluate(p), Blend(A, B, -2f).Evaluate(p));
            Assert.Equal(B.Evaluate(p), Blend(A, B, _ => float.PositiveInfinity).Evaluate(p));
            Assert.Equal(0.75f * A.Evaluate(p) + 0.25f * B.Evaluate(p), Blend(A, B, 0.25f).Evaluate(p), 5);
            Assert.Equal(A.Evaluate(p) * (1f + 0.5f * MathF.Tanh(B.Evaluate(p))), ModulateScale(A, B, 0.5f).Evaluate(p), 5);
        }

        [Fact]
        public void Invalid_Arguments_Throw()
        {
            Assert.Throws<ArgumentException>(() => Rotate(A, Vector3.Zero, 1f));
            Assert.Throws<ArgumentException>(() => Mirror(A, Vector3.Zero, Vector3.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => RotationalSymmetry(A, 0));
            Assert.Throws<ArgumentException>(() => Bias(A, float.NaN));
            Assert.Throws<ArgumentNullException>(() => Blend(null!, B, 0.5f));
        }

        // ------------------------------------------------------------------------------------------------
        // PicoGK integration
        // ------------------------------------------------------------------------------------------------
        [RequiresPicoGkFact]
        public void Triple_Nested_Chain_Builds_Watertight_Without_Leak()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                Vector3 mn = Vector3.Zero, mx = new(24, 20, 16);
                Vector3 centre = 0.5f * (mn + mx);
                var a = new DelegateTwoFluidField(p => p.Z - 8f + 1.5f * MathF.Sin(2f * MathF.PI * p.X / 12f));
                var b = new DelegateTwoFluidField(p => p.Y - 10f + 1.5f * MathF.Sin(2f * MathF.PI * p.Z / 10f));
                ITwoFluidField chain = Bias(
                    Twist(Blend(a, b, p => p.X / 24f), Vector3.UnitX, 0.03f, centre),
                    0.2f);

                var ports = new List<TwoFluidPort>
                {
                    new(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.All()),
                    new(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.All()),
                    new(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, PortRegionSpec.All()),
                    new(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, PortRegionSpec.All())
                };
                var spec = new TwoFluidFieldSpec(p => HeatExchangerGeometryOps.BoxSdf(p, mn, mx), mn, mx, chain, _ => Wall, ports)
                {
                    OuterShellThicknessMm = Shell
                };

                using (HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(spec))
                {
                    Assert.False(geo.Domains[0].Fluid.bIsEmpty());
                    Assert.False(geo.Domains[1].Fluid.bIsEmpty());
                }

                string dir = Sub("nested_chain");
                var printability = new HeatExchangerPrintabilitySpec(1.0f, 1.0f, 45f, Vox)
                {
                    MaxOverhangAreaFraction = 1f,
                    MaxFloatingStarts = int.MaxValue
                };
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, printability, new HeatExchangerAssemblyOptions(dir));
                _output.WriteLine($"leak {r.HotColdLeakVoxels}, watertight {r.SolidWatertight}, porosity {r.Porosity:0.###}");
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.True(r.SolidWatertight);
                Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(r.SolidStlPath)));
                Assert.Equal(2, r.FluidDomains.Count);
                foreach (FluidDomainResult d in r.FluidDomains)
                    Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(d.StlPath)));
            });
        }
    }
}
