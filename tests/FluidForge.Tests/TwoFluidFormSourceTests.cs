using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Test-only form source (proves the kernel is open): a twisted checkerboard of crossed sines.
    /// Exists only in the test project and is bound through <see cref="TwoFluidFormSourceRegistry"/>.
    /// </summary>
    public sealed class CustomSpiralCheckerField : ITwoFluidFormSource
    {
        public const string Name = "Test.CustomSpiralChecker";

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("PeriodMm", 10, 2, 100, "Checker period [mm]."),
            new("TwistRadPerMm", 0.05, -0.5, 0.5, "Twist of the checker along z [rad/mm]."),
            new("Phase", 0, -Math.PI, Math.PI, "Seeded phase offset scale [rad].")
        };

        private readonly float _k, _twist, _phase;

        public CustomSpiralCheckerField(float periodMm, float twistRadPerMm, float phase)
        {
            _k = 2f * MathF.PI / periodMm;
            _twist = twistRadPerMm;
            _phase = phase;
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Specs;

        public static CustomSpiralCheckerField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            float phase = (float)v["Phase"] + 0.001f * (seed % 1000);
            return new CustomSpiralCheckerField((float)v["PeriodMm"], (float)v["TwistRadPerMm"], phase);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Specs;

        public float Evaluate(Vector3 p)
        {
            float a = _twist * p.Z, c = MathF.Cos(a), s = MathF.Sin(a);
            float u = c * p.X + s * p.Y, w = -s * p.X + c * p.Y;
            return MathF.Sin(_k * u + _phase) * MathF.Sin(_k * w) + 0.3f * MathF.Sin(_k * p.Z);
        }
    }

    /// <summary>O3 (port bias) and O4 (form sources).</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoFluidFormSourceTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private const float Wall = 1.5f;
        private const float Shell = 1.5f;
        private readonly ITestOutputHelper _output;

        public TwoFluidFormSourceTests(ITestOutputHelper output) => _output = output;

        private static readonly string[] BuiltIns =
        {
            TpmsField.Name, ControlLatticeField.Name, NetworkPatternField.Name, PatternFormationField.Name, FoldedWallField.Name
        };

        private static readonly string[] SeedDependent = { ControlLatticeField.Name, NetworkPatternField.Name, PatternFormationField.Name };

        private static IEnumerable<Vector3> Grid(Vector3 mn, Vector3 mx, int n)
        {
            for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                yield return mn + (mx - mn) * new Vector3((i + 0.5f) / n, (j + 0.5f) / n, (k + 0.5f) / n);
        }

        private static IEnumerable<Vector3> Probes() => Grid(new Vector3(-12f), new Vector3(24f), 10);

        // ------------------------------------------------------------------------------------------------ O4
        [Fact]
        public void Every_Source_Is_Bit_Deterministic_For_Identical_Input()
        {
            foreach (string name in BuiltIns)
            {
                ITwoFluidFormSource a = TwoFluidFormSourceRegistry.Create(name, null, 1234);
                ITwoFluidFormSource b = TwoFluidFormSourceRegistry.Create(name, null, 1234);
                foreach (Vector3 p in Probes())
                    Assert.Equal(BitConverter.SingleToInt32Bits(a.Evaluate(p)), BitConverter.SingleToInt32Bits(b.Evaluate(p)));
            }
        }

        [Fact]
        public void Seed_Dependent_Sources_Change_With_Seed()
        {
            foreach (string name in SeedDependent)
            {
                ITwoFluidFormSource a = TwoFluidFormSourceRegistry.Create(name, null, 1);
                ITwoFluidFormSource b = TwoFluidFormSourceRegistry.Create(name, null, 2);
                int differing = Probes().Count(p => a.Evaluate(p) != b.Evaluate(p));
                Assert.True(differing > 100, $"{name}: only {differing} probes differ between seeds");
            }
        }

        [Fact]
        public void Every_Source_Describes_Valid_Parameters_And_Defaults_Separate_Two_Fluids()
        {
            foreach (string name in BuiltIns)
            {
                IReadOnlyList<TwoFluidParameterSpec> specs = TwoFluidFormSourceRegistry.Describe(name);
                Assert.NotEmpty(specs);
                Assert.Equal(specs.Count, specs.Select(s => s.Name).Distinct().Count());
                foreach (TwoFluidParameterSpec s in specs)
                {
                    Assert.True(s.Min <= s.Default && s.Default <= s.Max, $"{name}.{s.Name}: {s.Min} <= {s.Default} <= {s.Max}");
                    Assert.False(string.IsNullOrWhiteSpace(s.Description));
                }

                ITwoFluidFormSource src = TwoFluidFormSourceRegistry.Create(name, TwoFluidParameters.Defaults(specs), 7);
                Assert.Equal(name, src.SourceName);
                Assert.Equal(specs.Select(s => s.Name), src.DescribeParameters().Select(s => s.Name));
                int pos = 0, neg = 0;
                foreach (Vector3 p in Probes())
                {
                    float v = src.Evaluate(p);
                    Assert.True(float.IsFinite(v), $"{name}: non-finite at {p}");
                    if (v > 0f) pos++;
                    else if (v < 0f) neg++;
                }
                Assert.True(pos > 0 && neg > 0, $"{name}: pos {pos}, neg {neg}");
            }
        }

        [Fact]
        public void Pattern_Formation_Has_Both_Phases_At_Parameter_Extremes()
        {
            IReadOnlyList<TwoFluidParameterSpec> specs = PatternFormationField.Describe();
            foreach (bool high in new[] { false, true })
            {
                var values = specs.ToDictionary(s => s.Name, s => high ? s.Max : s.Min);
                values["GridSize"] = 16; // keep the test fast
                var f = PatternFormationField.FromParameters(values, 3);
                int pos = Probes().Count(p => f.Evaluate(p) > 0f), neg = Probes().Count(p => f.Evaluate(p) < 0f);
                Assert.True(pos > 0 && neg > 0, $"high={high}: pos {pos}, neg {neg}");
            }
        }

        [Fact]
        public void Unknown_Parameter_Throws()
        {
            Assert.Throws<ArgumentException>(() => TpmsField.FromParameters(new Dictionary<string, double> { ["CellSize"] = 3 }));
            Assert.Throws<KeyNotFoundException>(() => TwoFluidFormSourceRegistry.Create("does-not-exist", null, 0));
        }

        [Fact]
        public void Pure_Gyroid_Matches_Known_Formula()
        {
            const float cell = 7.5f;
            var f = new TpmsField(1f, 0f, 0f, cell);
            float k = 2f * MathF.PI / cell;
            foreach (Vector3 p in Probes())
            {
                float x = k * p.X, y = k * p.Y, z = k * p.Z;
                float expected = MathF.Sin(x) * MathF.Cos(y) + MathF.Sin(y) * MathF.Cos(z) + MathF.Sin(z) * MathF.Cos(x);
                Assert.True(MathF.Abs(expected - f.Evaluate(p)) < 1e-5f);
            }
        }

        private static ControlLatticeField RampLattice(int n, out float spacing)
        {
            // value = x index (linear ramp along x), spacing 1 mm
            var values = new float[n * n * n];
            for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                values[i + n * (j + n * k)] = i;
            spacing = 1f;
            return new ControlLatticeField(values, n, n, n, Vector3.Zero, new Vector3(n - 1));
        }

        [Fact]
        public void Control_Lattice_Reproduces_Constants_And_Interior_Ramps()
        {
            var constant = new ControlLatticeField(Enumerable.Repeat(2.5f, 27).ToArray(), 3, 3, 3, Vector3.Zero, new Vector3(10f));
            foreach (Vector3 p in Probes()) Assert.Equal(2.5f, constant.Evaluate(p), 4);

            ControlLatticeField ramp = RampLattice(7, out _);
            foreach (float x in new[] { 2f, 2.3f, 3f, 3.75f, 4f })
                Assert.Equal(x, ramp.Evaluate(new Vector3(x, 3f, 3f)), 4);
            Assert.Equal(ramp.Evaluate(new Vector3(6f, 3f, 3f)), ramp.Evaluate(new Vector3(50f, 3f, 3f)), 5); // clamped outside
        }

        [Fact]
        public void ControlLatticeField_Has_NonZero_Gradient_At_Interior_Nodes()
        {
            ControlLatticeField ramp = RampLattice(7, out float spacing);
            const float h = 1e-2f;
            for (int i = 2; i <= 4; i++)
            {
                var node = new Vector3(i * spacing, 3f, 3f);
                float g = (ramp.Evaluate(node + new Vector3(h, 0, 0)) - ramp.Evaluate(node - new Vector3(h, 0, 0))) / (2f * h);
                Assert.InRange(g, 0.95f, 1.05f);
            }

            // seeded lattice: gradient magnitude at interior nodes is not systematically zero
            ControlLatticeField seeded = ControlLatticeField.FromParameters(null, 9);
            int nonZero = 0;
            for (int k = 1; k <= 4; k++)
            for (int j = 1; j <= 4; j++)
            for (int i = 1; i <= 4; i++)
            {
                Vector3 n = 4f * new Vector3(i, j, k);
                Vector3 g = new(
                    seeded.Evaluate(n + new Vector3(h, 0, 0)) - seeded.Evaluate(n - new Vector3(h, 0, 0)),
                    seeded.Evaluate(n + new Vector3(0, h, 0)) - seeded.Evaluate(n - new Vector3(0, h, 0)),
                    seeded.Evaluate(n + new Vector3(0, 0, h)) - seeded.Evaluate(n - new Vector3(0, 0, h)));
                if (g.Length() / (2f * h) > 1e-3f) nonZero++;
            }
            Assert.True(nonZero >= 60, $"only {nonZero}/64 interior nodes have a non-zero gradient");
        }

        [Fact]
        public void PatternFormationField_Has_No_Slope_Jump_At_Zero()
        {
            // GridSize 16 over 16 mm → nodes at integer mm. One common max|u| scale: max|v| over the nodes is exactly 1,
            // and the extreme of the other sign stays ≤ 1 (no per-sign rescale).
            var f = PatternFormationField.FromParameters(new Dictionary<string, double> { ["DomainSizeMm"] = 16, ["GridSize"] = 16, ["Steps"] = 60 }, 4);
            float max = float.NegativeInfinity, min = float.PositiveInfinity;
            for (int k = 0; k < 16; k++)
            for (int j = 0; j < 16; j++)
            for (int i = 0; i < 16; i++)
            {
                float v = f.Evaluate(new Vector3(i, j, k));
                max = MathF.Max(max, v); min = MathF.Min(min, v);
            }
            Assert.True(max > 0f && min < 0f);
            Assert.Equal(1f, MathF.Max(max, -min), 4);
            Assert.True(max <= 1f + 1e-5f && min >= -1f - 1e-5f);

            // slope continuity through the separator: along x, the one-sided slopes left/right of every zero crossing
            // inside a cell agree (trilinear on a common scale is linear in x within a cell at node y/z)
            for (int k = 0; k < 16; k++)
            for (int j = 0; j < 16; j++)
            for (int i = 0; i < 16; i++)
            {
                float v0 = f.Evaluate(new Vector3(i, j, k)), v1 = f.Evaluate(new Vector3(i + 1, j, k));
                if (!(v0 < 0f && v1 > 0f) && !(v0 > 0f && v1 < 0f)) continue;
                float x0 = i + v0 / (v0 - v1); // zero crossing
                const float e = 0.02f;
                if (x0 - e <= i || x0 + e >= i + 1) continue;
                float left = (f.Evaluate(new Vector3(x0, j, k)) - f.Evaluate(new Vector3(x0 - e, j, k))) / e;
                float right = (f.Evaluate(new Vector3(x0 + e, j, k)) - f.Evaluate(new Vector3(x0, j, k))) / e;
                Assert.True(MathF.Abs(left - right) <= 1e-2f * MathF.Max(1f, MathF.Abs(left)), $"slope jump {left} vs {right} at x={x0}");
            }
        }

        // ------------------------------------------------------------------------------------------------ O3
        private static readonly Vector3 BoxMin = Vector3.Zero, BoxMax = new(20f);
        private static float BoxSdf(Vector3 p) => HeatExchangerGeometryOps.BoxSdf(p, BoxMin, BoxMax);

        private static TwoFluidPort FacePort(string fluid, string role, Vector3 outward, float x)
            => new(fluid, role, outward, PortRegionSpec.Box(new Vector3(x - 2f, 5f, 5f), new Vector3(x + 2f, 15f, 15f)));

        [Theory]
        [InlineData(PortFalloffKind.Linear)]
        [InlineData(PortFalloffKind.Smoothstep)]
        [InlineData(PortFalloffKind.Gaussian)]
        public void Port_Bias_Pulls_Towards_Port_Fluid_And_Leaves_Far_Field_Unchanged(PortFalloffKind falloff)
        {
            var baseField = new DelegateTwoFluidField(p => 0.1f * MathF.Sin(p.Y));
            var ports = new List<TwoFluidPort>
            {
                FacePort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, 0f),
                FacePort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, 20f)
            };
            var opt = new TwoFluidPortBiasOptions(RangeMm: 6f, Strength: 2f, Falloff: falloff);
            ITwoFluidField biased = TwoFluidPortBias.Apply(baseField, ports, BoxSdf, opt);

            Vector3 nearHot = new(1f, 10f, 10f), nearCold = new(19f, 10f, 10f), far = new(10f, 10f, 10f), outsideRegion = new(1f, 2f, 10f);
            Assert.True(biased.Evaluate(nearHot) - baseField.Evaluate(nearHot) > 0.5f);
            Assert.True(biased.Evaluate(nearCold) - baseField.Evaluate(nearCold) < -0.5f);
            Assert.Equal(baseField.Evaluate(far), biased.Evaluate(far));
            Assert.Equal(baseField.Evaluate(outsideRegion), biased.Evaluate(outsideRegion));
            // monotone decay into the domain
            Assert.True(biased.Evaluate(new Vector3(1f, 10f, 10f)) > biased.Evaluate(new Vector3(4f, 10f, 10f)));
            Assert.Equal(1f, TwoFluidPortBias.FalloffWeight(falloff, 0f));
            Assert.Equal(0f, TwoFluidPortBias.FalloffWeight(falloff, 1f));
        }

        private static float MaxStepJump(ITwoFluidField f, Func<float, Vector3> path, float s0, float s1, int steps)
        {
            float maxJump = 0f, prev = f.Evaluate(path(s0));
            for (int i = 1; i <= steps; i++)
            {
                float v = f.Evaluate(path(s0 + (s1 - s0) * i / steps));
                maxJump = MathF.Max(maxJump, MathF.Abs(v - prev));
                prev = v;
            }
            return maxJump;
        }

        [Fact]
        public void PortBias_Is_Smooth_Across_Port_Rim()
        {
            var zero = new DelegateTwoFluidField(_ => 0f);
            var opt = new TwoFluidPortBiasOptions(RangeMm: 6f, Strength: 2f);

            // Box and PlaneDisc rims: walk along y across the region border, 1 mm inside the domain
            var regions = new[]
            {
                PortRegionSpec.Box(new Vector3(-2f, 5f, 5f), new Vector3(2f, 15f, 15f)),
                PortRegionSpec.PlaneDisc(new Vector3(0f, 10f, 10f), -Vector3.UnitX, 5f, 1f)
            };
            foreach (PortRegionSpec region in regions)
            {
                var port = new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, region);
                ITwoFluidField biased = TwoFluidPortBias.Apply(zero, new[] { port }, BoxSdf, opt);
                Func<float, Vector3> path = y => new Vector3(1f, y, 10f);
                Assert.True(biased.Evaluate(path(10f)) > 1f);     // full bias inside
                Assert.Equal(0f, biased.Evaluate(path(19f)));    // none far outside
                float jump = MaxStepJump(biased, path, 10f, 19f, 900); // 0.01 mm steps
                Assert.True(jump < 0.05f, $"{region.Kind}: jump {jump} across the rim");
            }

            // facing transition at dot ≈ 0.5: walk around a sphere at 1 mm depth while the boundary normal turns away from +X
            const float radius = 10f;
            Func<Vector3, float> sphere = p => p.Length() - radius;
            var all = new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.All());
            ITwoFluidField onSphere = TwoFluidPortBias.Apply(zero, new[] { all }, sphere, opt);
            Func<float, Vector3> arc = a => (radius - 1f) * new Vector3(MathF.Cos(a), MathF.Sin(a), 0f);
            Assert.True(onSphere.Evaluate(arc(0f)) < -1f);
            Assert.Equal(0f, onSphere.Evaluate(arc(1.4f)), 5);
            float arcJump = MaxStepJump(onSphere, arc, 0f, 1.4f, 1400); // 0.001 rad steps
            Assert.True(arcJump < 0.05f, $"facing jump {arcJump}");
        }

        [Fact]
        public void Normalized_Port_Bias_Strength_Is_In_Mm()
        {
            // steep base field: raw Apply shifts by Strength in φ units, ApplyNormalized by Strength in mm
            var steep = new DelegateTwoFluidField(p => 10f * (p.Y - 10f));
            var port = new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.All());
            var opt = new TwoFluidPortBiasOptions(RangeMm: 6f, Strength: 2f, MinBoundaryDistanceMm: 3f);
            ITwoFluidField norm = TwoFluidPortBias.ApplyNormalized(steep, new[] { port }, BoxSdf, opt);
            Assert.Equal(2f, norm.Evaluate(new Vector3(1f, 10f, 10f)), 3); // φ/|∇φ| = 0 at y = 10, + 2 mm
            ITwoFluidField raw = TwoFluidPortBias.Apply(steep, new[] { port }, BoxSdf, opt);
            Assert.Equal(2f, raw.Evaluate(new Vector3(1f, 10f, 10f)), 3);
            Assert.Equal(1.8f, norm.Evaluate(new Vector3(1f, 9.8f, 10f)), 3); // −0.2 mm + 2 mm
            Assert.Equal(0f, raw.Evaluate(new Vector3(1f, 9.8f, 10f)), 3);    // −2 φ + 2 φ
        }

        [Fact]
        public void Overlapping_Hot_And_Cold_Ports_Cancel()
        {
            var baseField = new DelegateTwoFluidField(p => 0.1f * p.Y);
            var ports = new List<TwoFluidPort>
            {
                FacePort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, 0f),
                FacePort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, 0f)
            };
            ITwoFluidField biased = TwoFluidPortBias.Apply(baseField, ports, BoxSdf, new TwoFluidPortBiasOptions());
            foreach (float x in new[] { 0.5f, 2f, 5f })
            {
                var p = new Vector3(x, 10f, 10f);
                Assert.Equal(baseField.Evaluate(p), biased.Evaluate(p), 5);
            }
        }

        [Fact]
        public void Per_Port_Options_Are_Independent()
        {
            var baseField = new DelegateTwoFluidField(_ => 0f);
            ITwoFluidField biased = TwoFluidPortBias.ApplyPerPort(baseField, new List<(TwoFluidPort, TwoFluidPortBiasOptions)>
            {
                (FacePort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, 0f), new TwoFluidPortBiasOptions(RangeMm: 3f, Strength: 1f, Falloff: PortFalloffKind.Linear)),
                (FacePort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, 20f), new TwoFluidPortBiasOptions(RangeMm: 10f, Strength: 4f, Falloff: PortFalloffKind.Gaussian, MinBoundaryDistanceMm: 1f, EdgeBlendMm: 1f))
            }, BoxSdf);
            Assert.Equal(0f, biased.Evaluate(new Vector3(5f, 10f, 10f)));          // beyond the hot range of 3 mm
            Assert.Equal(-4f, biased.Evaluate(new Vector3(19.5f, 10f, 10f)), 4);   // inside the cold plateau
            Assert.True(biased.Evaluate(new Vector3(15f, 10f, 10f)) < -0.5f);      // still within the cold range of 10 mm
        }

        // ------------------------------------------------------------------------------------------------ PicoGK integration
        private static List<TwoFluidPort> AxisPorts() => new()
        {
            new(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.All()),
            new(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.All()),
            new(TwoFluidPort.Cold, TwoFluidPort.Inlet, -Vector3.UnitY, PortRegionSpec.All()),
            new(TwoFluidPort.Cold, TwoFluidPort.Outlet, Vector3.UnitY, PortRegionSpec.All())
        };

        private void BuildAndAssertLeakFree(ITwoFluidField source, string name)
        {
            Vector3 mn = Vector3.Zero, mx = new(24f, 20f, 16f);
            Func<Vector3, float> dom = p => HeatExchangerGeometryOps.BoxSdf(p, mn, mx);
            List<TwoFluidPort> ports = AxisPorts();
            ITwoFluidField field = TwoFluidPortBias.Apply(source, ports, dom, new TwoFluidPortBiasOptions(RangeMm: 4f, Strength: 1.5f));
            var spec = new TwoFluidFieldSpec(dom, mn, mx, field, _ => Wall, ports) { OuterShellThicknessMm = Shell };

            using (HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(spec))
            {
                Assert.False(geo.Domains[0].Fluid.bIsEmpty());
                Assert.False(geo.Domains[1].Fluid.bIsEmpty());
            }

            var printability = new HeatExchangerPrintabilitySpec(1.0f, 1.0f, 45f, Vox)
            {
                MaxOverhangAreaFraction = 1f,
                MaxFloatingStarts = int.MaxValue
            };
            HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, printability, new HeatExchangerAssemblyOptions(Sub(name)));
            _output.WriteLine($"{name}: leak {r.HotColdLeakVoxels}, watertight {r.SolidWatertight}, porosity {r.Porosity:0.###}");
            Assert.Equal(0, r.HotColdLeakVoxels);
            Assert.True(r.SolidWatertight);
        }

        [RequiresPicoGkFact]
        public void External_Test_Source_Registers_And_Builds_Leak_Free()
        {
            TwoFluidFormSourceRegistry.Register(CustomSpiralCheckerField.Name, CustomSpiralCheckerField.Describe,
                (p, s) => CustomSpiralCheckerField.FromParameters(p, s), replace: true);
            Assert.Contains(CustomSpiralCheckerField.Name, TwoFluidFormSourceRegistry.Names);
            ITwoFluidFormSource src = TwoFluidFormSourceRegistry.Create(CustomSpiralCheckerField.Name, null, 11);
            Assert.IsType<CustomSpiralCheckerField>(src);

            VascularVoxelBuilderTests.RunPicoGk(Vox, () => BuildAndAssertLeakFree(src, "external_source"));
        }

        [RequiresPicoGkFact]
        public void Pattern_Formation_With_Port_Bias_Builds_Leak_Free()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            PatternFormationField src = PatternFormationField.FromParameters(new Dictionary<string, double> { ["DomainSizeMm"] = 24, ["GridSize"] = 24, ["Steps"] = 60 }, 5);
            _output.WriteLine($"pattern formation: {sw.ElapsedMilliseconds} ms");
            VascularVoxelBuilderTests.RunPicoGk(Vox, () => BuildAndAssertLeakFree(src, "pattern_formation"));
        }
    }
}
