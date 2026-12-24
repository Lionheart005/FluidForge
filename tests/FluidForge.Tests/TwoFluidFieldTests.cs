using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>O1: open two-fluid field interface (ITwoFluidField / TwoFluidPort / TwoFluidFieldSpec / TwoFluidFieldBuilder).</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoFluidFieldTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private const float Wall = 1.5f;
        private const float Shell = 1.5f;
        private readonly ITestOutputHelper _output;

        public TwoFluidFieldTests(ITestOutputHelper output) => _output = output;

        private static void Run(Action body) => VascularVoxelBuilderTests.RunPicoGk(Vox, body);

        private static HeatExchangerPrintabilitySpec Lenient() => new(1.0f, 1.0f, 45f, Vox)
        {
            MaxOverhangAreaFraction = 1f,
            MaxFloatingStarts = int.MaxValue
        };

        private static float Volume(Voxels v)
        {
            if (v.bIsEmpty()) return 0f;
            v.CalculateProperties(out float vol, out _);
            return vol;
        }

        private static float BoxSdf(Vector3 p, Vector3 mn, Vector3 mx) => HeatExchangerGeometryOps.BoxSdf(p, mn, mx);

        /// <summary>Deterministic sum of plane waves (fixed seed): random directions, wavelengths and phases.</summary>
        private static ITwoFluidField RandomField(int seed)
        {
            var rng = new Random(seed);
            var waves = new List<(Vector3 K, float Phase, float Amp)>();
            for (int i = 0; i < 5; i++)
            {
                var d = Vector3.Normalize(new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) + new Vector3(1e-3f));
                float lambda = 8f + 10f * (float)rng.NextDouble();
                waves.Add((d * (2f * MathF.PI / lambda), 2f * MathF.PI * (float)rng.NextDouble(), 0.5f + (float)rng.NextDouble()));
            }
            return new DelegateTwoFluidField(p => waves.Sum(w => w.Amp * MathF.Sin(Vector3.Dot(w.K, p) + w.Phase)));
        }

        private static List<TwoFluidPort> AllFacePorts() => new()
        {
            new(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.All()),
            new(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.All()),
            new(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, PortRegionSpec.All()),
            new(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, PortRegionSpec.All())
        };

        // ------------------------------------------------------------------------------------------------
        // pure tests
        // ------------------------------------------------------------------------------------------------
        [Fact]
        public void PortRegionSpec_Json_Roundtrip_Preserves_Shape_And_Containment()
        {
            PortRegionSpec[] specs =
            {
                PortRegionSpec.All(),
                PortRegionSpec.Box(new Vector3(0, 1, 2), new Vector3(3, 4, 5)),
                PortRegionSpec.Cylinder(new Vector3(1, 2, 3), new Vector3(0, 0, 2), 1.5f, 2f),
                PortRegionSpec.PlaneDisc(new Vector3(1, 1, 1), new Vector3(1, 1, 0), 4f, 2f),
                PortRegionSpec.HalfSpace(new Vector3(0, 0, 1), -Vector3.UnitZ)
            };
            var probes = new[] { new Vector3(1, 2, 3), new Vector3(0, 0, 0), new Vector3(2, 2, 1), new Vector3(1, 2, 4.9f), new Vector3(-5, 3, 0.5f) };
            foreach (PortRegionSpec s in specs)
            {
                string json = JsonSerializer.Serialize(s);
                PortRegionSpec back = JsonSerializer.Deserialize<PortRegionSpec>(json)!;
                Assert.Equal(s, back);
                foreach (Vector3 p in probes) Assert.Equal(s.Contains(p), back.Contains(p));
            }
            Assert.DoesNotContain("CustomRegion", JsonSerializer.Serialize(specs[0] with { CustomRegion = _ => false }));
        }

        [Fact]
        public void TwoFluidPort_Json_Roundtrip_Keeps_Outward_And_Ignores_CustomRegion()
        {
            var port = new TwoFluidPort("cold", "outlet", new Vector3(0, 3, 4),
                PortRegionSpec.PlaneDisc(new Vector3(1, 2, 3), Vector3.UnitY, 2f, 1f), CustomRegion: _ => true);
            string json = JsonSerializer.Serialize(port);
            Assert.DoesNotContain("CustomRegion", json);
            TwoFluidPort back = JsonSerializer.Deserialize<TwoFluidPort>(json)!;
            Assert.Equal("cold", back.Fluid);
            Assert.Equal("outlet", back.Role);
            Assert.True(Vector3.Distance(port.Outward, back.Outward) < 1e-6f);
            Assert.NotEqual(Vector3.Zero, back.Outward);
            Assert.Null(back.CustomRegion);
            Assert.Equal(port.RegionSpec, back.RegionSpec);
        }

        [Fact]
        public void PortRegionSpec_Validate_Rejects_Invalid_Regions()
        {
            Assert.Throws<ArgumentException>(() => (PortRegionSpec.Cylinder(Vector3.Zero, Vector3.UnitZ, 1f, 1f) with { RadiusMm = 0f }).Validate());
            Assert.Throws<ArgumentException>(() => (PortRegionSpec.PlaneDisc(Vector3.Zero, Vector3.UnitZ, 1f, 1f) with { RadiusMm = 0f }).Validate());
            Assert.Throws<ArgumentException>(() => (PortRegionSpec.HalfSpace(Vector3.Zero, Vector3.UnitZ) with { Axis = Vector3.Zero }).Validate());
            Assert.Throws<ArgumentException>(() => (PortRegionSpec.All() with { Origin = new Vector3(float.NaN, 0, 0) }).Validate());
            Assert.Throws<ArgumentException>(() => (PortRegionSpec.All() with { Kind = (PortRegionKind)99 }).Validate());
            PortRegionSpec.Box(Vector3.Zero, Vector3.One).Validate();

            Vector3 mn = Vector3.Zero, mx = new(10, 10, 10);
            List<TwoFluidPort> ports = AllFacePorts();
            ports[0] = ports[0] with { RegionSpec = PortRegionSpec.All() with { Kind = PortRegionKind.Cylinder, Axis = Vector3.UnitZ, RadiusMm = 0f, HalfLengthMm = 1f } };
            var spec = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, new DelegateTwoFluidField(p => p.Z - 5f), _ => 1f, ports);
            Assert.Throws<ArgumentException>(() => spec.Validate());
        }

        [Fact]
        public void PortRegionSpec_Shapes_And_Port_Convenience_Constructor()
        {
            Assert.True(PortRegionSpec.Cylinder(Vector3.Zero, Vector3.UnitZ, 1f, 1f).Contains(new Vector3(0.5f, 0, 0.9f)));
            Assert.False(PortRegionSpec.Cylinder(Vector3.Zero, Vector3.UnitZ, 1f, 1f).Contains(new Vector3(1.1f, 0, 0)));
            Assert.True(PortRegionSpec.PlaneDisc(Vector3.Zero, Vector3.UnitX, 2f, 1f).Contains(new Vector3(0.4f, 1.9f, 0)));
            Assert.False(PortRegionSpec.PlaneDisc(Vector3.Zero, Vector3.UnitX, 2f, 1f).Contains(new Vector3(0.6f, 0, 0)));
            Assert.True(PortRegionSpec.HalfSpace(Vector3.Zero, Vector3.UnitY).Contains(new Vector3(0, 0.1f, 0)));
            Assert.False(PortRegionSpec.HalfSpace(Vector3.Zero, Vector3.UnitY).Contains(new Vector3(0, -0.1f, 0)));

            var port = new TwoFluidPort("hot", "inlet", p => p.X < 0f, new Vector3(-2, 0, 0));
            Assert.Equal(-Vector3.UnitX, port.Outward);
            Assert.True(port.Contains(new Vector3(-1, 0, 0)));
            Assert.False(port.Contains(new Vector3(1, 0, 0)));

            // oblique boundary: plane x + y = 10, normal (1,1,0)/√2
            Vector3 n = Vector3.Normalize(new Vector3(1, 1, 0));
            Func<Vector3, float> dom = p => Vector3.Dot(p, n) - 10f / MathF.Sqrt(2f);
            var oblique = new TwoFluidPort("cold", "outlet", n, PortRegionSpec.All());
            var onPlane = new StlTriangle(new Vector3(5, 5, 0), new Vector3(6, 4, 0), new Vector3(5, 5, 1));
            var onPlaneFlipped = new StlTriangle(new Vector3(5, 5, 0), new Vector3(5, 5, 1), new Vector3(6, 4, 0));
            var inside = new StlTriangle(new Vector3(3, 3, 0), new Vector3(4, 2, 0), new Vector3(3, 3, 1));
            Assert.Equal(oblique.MatchesTriangle(onPlane, dom, Vox) , Vector3.Dot(onPlane.Normal, n) > 0.55f);
            Assert.True(oblique.MatchesTriangle(onPlane, dom, Vox) ^ oblique.MatchesTriangle(onPlaneFlipped, dom, Vox));
            Assert.False(oblique.MatchesTriangle(inside, dom, Vox));
        }

        [Fact]
        public void Spec_Validate_Requires_Inlet_And_Outlet_Per_Fluid()
        {
            Vector3 mn = Vector3.Zero, mx = new(10, 10, 10);
            var ok = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, new DelegateTwoFluidField(p => p.Z - 5f), _ => 1f, AllFacePorts());
            ok.Validate();
            Assert.Throws<ArgumentException>(() => (ok with { Ports = AllFacePorts().Take(3).ToList() }).Validate());
            Assert.Throws<ArgumentException>(() => (ok with { BoundsMax = mn }).Validate());
            Assert.Throws<ArgumentException>(() => (ok with { MinGradientMagnitude = 0f }).Validate());
            var bad = AllFacePorts();
            bad[0] = bad[0] with { Fluid = "warm" };
            Assert.Throws<ArgumentException>(() => (ok with { Ports = bad }).Validate());
        }

        // ------------------------------------------------------------------------------------------------
        // PicoGK tests
        // ------------------------------------------------------------------------------------------------
        [RequiresPicoGkFact]
        public void Random_Fields_Always_Separate_Hot_And_Cold_By_The_Wall()
        {
            Run(() =>
            {
                Vector3 mn = Vector3.Zero, mx = new(24, 20, 16);
                foreach (int seed in new[] { 11, 2024, 777 })
                {
                    var spec = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, RandomField(seed), _ => Wall, AllFacePorts())
                    {
                        OuterShellThicknessMm = Shell
                    };
                    using HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(spec);
                    Voxels hot = geo.Domains[0].Fluid, cold = geo.Domains[1].Fluid;
                    Assert.False(hot.bIsEmpty());
                    Assert.False(cold.bIsEmpty());

                    using Voxels dilated = hot.voxOffset(Wall - 0.15f - 0.5f * Vox);
                    using Voxels overlap = dilated.voxBoolIntersect(cold);
                    float leak = Volume(overlap);
                    TwoFluidBuildDiagnostics d = geo.FieldDiagnostics!;
                    _output.WriteLine($"seed {seed}: leak {leak:0.###} mm³, lowGrad {d.LowGradientSampleFraction:0.####}, trapped hot {d.HotTrappedSolidifiedMm3:0.#} cold {d.ColdTrappedSolidifiedMm3:0.#}");
                    Assert.Equal(0f, leak);
                    Assert.True(d.HotTrappedSolidifiedMm3 >= 0f && d.ColdTrappedSolidifiedMm3 >= 0f);
                    Assert.InRange(d.LowGradientSampleFraction, 0f, 1f);
                    Assert.Equal(Wall, geo.Nominal.MinWallMm, 3);
                    Assert.True(float.IsNaN(geo.Nominal.MinGapMm));
                    Assert.Equal(d.DomainVolumeMm3, geo.FlowRegionVolumeMm3!.Value, 1);
                }
            });
        }

        [RequiresPicoGkFact]
        public void Box_With_Oblique_45Deg_Port_Face_Exports_Watertight_With_Inlet_And_Outlet()
        {
            Run(() =>
            {
                Vector3 mn = Vector3.Zero, mx = new(30, 20, 12);
                Vector3 n45 = Vector3.Normalize(new Vector3(1, 1, 0));
                Vector3 c45 = new(25, 10, 6);
                Func<Vector3, float> dom = p => MathF.Max(BoxSdf(p, mn, mx), Vector3.Dot(p - c45, n45));
                var field = new DelegateTwoFluidField(p => p.Z - 6f + 1.2f * MathF.Sin(2f * MathF.PI * p.X / 12f));
                PortRegionSpec xmin = PortRegionSpec.PlaneDisc(new Vector3(0, 10, 6), -Vector3.UnitX, 40f, 4f * Shell);
                PortRegionSpec oblique = PortRegionSpec.PlaneDisc(c45, n45, 40f, 4f * Shell);
                var ports = new List<TwoFluidPort>
                {
                    new("hot", "inlet", -Vector3.UnitX, xmin),
                    new("hot", "outlet", n45, oblique),
                    new("cold", "inlet", n45, oblique),
                    new("cold", "outlet", -Vector3.UnitX, xmin)
                };
                var spec = new TwoFluidFieldSpec(dom, mn, mx, field, _ => Wall, ports) { OuterShellThicknessMm = Shell };
                AssertAssembled(spec, "oblique_box");
            });
        }

        [RequiresPicoGkFact]
        public void Thin_PlaneDisc_Port_Still_Opens_The_Outer_Shell()
        {
            Run(() =>
            {
                Vector3 mn = Vector3.Zero, mx = new(30, 20, 12);
                const float thin = 1.0f; // < 2 × OuterShellThicknessMm
                Assert.True(thin < 2f * Shell);
                var field = new DelegateTwoFluidField(p => p.Z - 6f + 1.2f * MathF.Sin(2f * MathF.PI * p.X / 12f));
                var ports = new List<TwoFluidPort>
                {
                    new("hot", "inlet", -Vector3.UnitX, PortRegionSpec.PlaneDisc(new Vector3(0, 10, 6), -Vector3.UnitX, 40f, thin)),
                    new("hot", "outlet", Vector3.UnitX, PortRegionSpec.PlaneDisc(new Vector3(30, 10, 6), Vector3.UnitX, 40f, thin)),
                    new("cold", "inlet", -Vector3.UnitY, PortRegionSpec.PlaneDisc(new Vector3(15, 0, 6), -Vector3.UnitY, 40f, thin)),
                    new("cold", "outlet", Vector3.UnitY, PortRegionSpec.PlaneDisc(new Vector3(15, 20, 6), Vector3.UnitY, 40f, thin))
                };
                var spec = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, field, _ => Wall, ports) { OuterShellThicknessMm = Shell };
                using (HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(spec))
                {
                    // inside the skin depth (0.75 mm < 1.5 mm) but outside the thin disc slab (|t| ≤ 0.5 mm): open for hot …
                    Assert.True(geo.Domains[0].Fluid.bIsInside(new Vector3(0.9f, 10f, 9.5f)), "hot port sealed by the outer shell");
                    // … while the cold fluid stays sealed there (no cold port on XMin)
                    Assert.False(geo.Domains[1].Fluid.bIsInside(new Vector3(0.9f, 10f, 2.5f)), "cold fluid not sealed at the hot port face");
                }
                AssertAssembled(spec, "thin_planedisc");
            });
        }

        [RequiresPicoGkFact]
        public void Cylinder_With_Lateral_Mantle_Ports_Classifies_Inlet_And_Outlet()
        {
            Run(() =>
            {
                const float r = 8f, len = 32f;
                Vector3 mn = new(0, -r, -r), mx = new(len, r, r);
                Func<Vector3, float> dom = p => MathF.Max(MathF.Sqrt(p.Y * p.Y + p.Z * p.Z) - r, MathF.Max(-p.X, p.X - len));
                var field = new DelegateTwoFluidField(p => p.Z + 0.8f * MathF.Sin(2f * MathF.PI * p.X / 10f));
                var ports = new List<TwoFluidPort>
                {
                    // hot: axial end caps
                    new("hot", "inlet", -Vector3.UnitX, PortRegionSpec.PlaneDisc(new Vector3(0, 0, 0), -Vector3.UnitX, r + 1f, 4f * Shell)),
                    new("hot", "outlet", Vector3.UnitX, PortRegionSpec.PlaneDisc(new Vector3(len, 0, 0), Vector3.UnitX, r + 1f, 4f * Shell)),
                    // cold: lateral ports on the cylinder mantle (bottom, outward −Z)
                    new("cold", "inlet", -Vector3.UnitZ, PortRegionSpec.Cylinder(new Vector3(len - 6f, 0, -r), Vector3.UnitZ, 3f, 2f * Shell + 1f)),
                    new("cold", "outlet", -Vector3.UnitZ, PortRegionSpec.Cylinder(new Vector3(6f, 0, -r), Vector3.UnitZ, 3f, 2f * Shell + 1f))
                };
                var spec = new TwoFluidFieldSpec(dom, mn, mx, field, _ => Wall, ports) { OuterShellThicknessMm = Shell };
                AssertAssembled(spec, "cylinder_lateral");
            });
        }

        [RequiresPicoGkFact]
        public void Curved_Quarter_Torus_Domain_Builds_And_Exports()
        {
            Run(() =>
            {
                const float rr = 16f, r = 5.5f;
                Vector3 mn = new(0, 0, -r), mx = new(rr + r, rr + r, r);
                Func<Vector3, float> dom = p =>
                {
                    float q = MathF.Sqrt(p.X * p.X + p.Y * p.Y) - rr;
                    return MathF.Max(MathF.Sqrt(q * q + p.Z * p.Z) - r, MathF.Max(-p.X, -p.Y));
                };
                var field = new DelegateTwoFluidField(p => p.Z + 0.6f * MathF.Sin(MathF.Atan2(p.Y, p.X) * 6f));
                PortRegionSpec capY = PortRegionSpec.Box(new Vector3(rr - r - 1f, -1f, -r - 1f), new Vector3(rr + r + 1f, 2f * Shell, r + 1f));
                PortRegionSpec capX = PortRegionSpec.Box(new Vector3(-1f, rr - r - 1f, -r - 1f), new Vector3(2f * Shell, rr + r + 1f, r + 1f));
                var ports = new List<TwoFluidPort>
                {
                    new("hot", "inlet", -Vector3.UnitY, capY),
                    new("hot", "outlet", -Vector3.UnitX, capX),
                    new("cold", "inlet", -Vector3.UnitX, capX),
                    new("cold", "outlet", -Vector3.UnitY, capY)
                };
                var spec = new TwoFluidFieldSpec(dom, mn, mx, field, _ => Wall, ports) { OuterShellThicknessMm = Shell };
                AssertAssembled(spec, "curved_torus");
            });
        }

        [RequiresPicoGkFact]
        public void Trapped_Fluid_Is_Solidified_And_Reported()
        {
            Run(() =>
            {
                Vector3 mn = Vector3.Zero, mx = new(30, 20, 12);
                Vector3 bubble = new(15, 5, 6);
                var field = new DelegateTwoFluidField(p => MathF.Max(p.Y - 13f, 3f - Vector3.Distance(p, bubble)));
                var spec = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, field, _ => Wall, AllFacePorts()) { OuterShellThicknessMm = Shell };
                using HeatExchangerGeometry geo = TwoFluidFieldBuilder.BuildFromField(spec);
                TwoFluidBuildDiagnostics d = geo.FieldDiagnostics!;
                _output.WriteLine($"hot trapped {d.HotTrappedSolidifiedMm3:0.##} mm³, cold trapped {d.ColdTrappedSolidifiedMm3:0.##} mm³");
                Assert.True(d.HotTrappedSolidifiedMm3 > 5f, $"hot trapped {d.HotTrappedSolidifiedMm3}");
                Assert.False(geo.Domains[0].Fluid.bIsInside(bubble));
                Assert.True(geo.Solid.bIsInside(bubble));

                var off = spec with { FillTrappedFluid = false };
                using HeatExchangerGeometry raw = TwoFluidFieldBuilder.BuildFromField(off);
                Assert.Equal(0f, raw.FieldDiagnostics!.HotTrappedSolidifiedMm3);
                Assert.True(raw.Domains[0].Fluid.bIsInside(bubble));
            });
        }

        /// <summary>
        /// Gyroid passed as a field reproduces the legacy <see cref="DualFluidLayout.TpmsGyroid"/> fluid volume (±2 %). Fair
        /// comparison: same field, same separator, same gradient step / clamp, measured in the core region that excludes the
        /// legacy-only header seals (outer wall + header blend), floor and roof zone, which the generic builder does not add.
        /// </summary>
        [RequiresPicoGkFact]
        public void Gyroid_As_Field_Matches_Legacy_TpmsGyroid_Volume_Within_2_Percent()
        {
            Run(() =>
            {
                const float cell = 10f, sep = 1.2f, wo = 1.5f, hb = 1.5f, stretch = 1.8f;
                FinEnvelopeSpec env = FinEnvelopeSpec.Rectangular(Vector3.Zero, new Vector3(40, 40, 26), baseplateThicknessMm: 1.5f);
                var legacy = new DualFluidSpec(DualFluidLayout.TpmsGyroid, env)
                {
                    TpmsCellSizeMm = cell, SeparatorThicknessMm = sep, OuterWallThicknessMm = wo, TpmsHeaderBlendMm = hb,
                    TpmsFlowMode = DualFluidTpmsFlowMode.CrossFlow
                };
                float zFloor = wo, twoPi = 2f * MathF.PI;
                var gyroid = new DelegateTwoFluidField(p =>
                {
                    float x = twoPi * Math.Clamp(p.X, 0f, 40f) / cell, y = twoPi * (p.Y - 20f) / cell, z = twoPi * (p.Z - zFloor) / (cell * stretch);
                    return MathF.Sin(x) * MathF.Cos(y) + MathF.Sin(y) * MathF.Cos(z) + MathF.Sin(z) * MathF.Cos(x);
                });
                Vector3 mn = Vector3.Zero, mx = new(40, 40, 26);
                var ports = new List<TwoFluidPort>
                {
                    new("hot", "inlet", -Vector3.UnitX, PortRegionSpec.All()),
                    new("hot", "outlet", Vector3.UnitX, PortRegionSpec.All()),
                    new("cold", "inlet", -Vector3.UnitY, PortRegionSpec.All()),
                    new("cold", "outlet", Vector3.UnitY, PortRegionSpec.All())
                };
                var spec = new TwoFluidFieldSpec(p => BoxSdf(p, mn, mx), mn, mx, gyroid, _ => sep, ports)
                {
                    GradientProbeStepMm = MathF.Max(0.05f, 0.25f * Vox),
                    MinGradientMagnitude = 1e-3f
                };

                Vector3 cmin = new(wo + hb + 1f, wo + hb + 1f, zFloor + 1f), cmax = new(40f - wo - hb - 1f, 40f - wo - hb - 1f, 12f);
                using Voxels core = HeatExchangerGeometryOps.RenderSdf(p => BoxSdf(p, cmin, cmax), cmin, cmax);
                float CoreVolume(Voxels fluid)
                {
                    using Voxels v = fluid.voxBoolIntersect(core);
                    return Volume(v);
                }

                using HeatExchangerGeometry old = OrganicFinFieldBuilder.BuildDualFluidCore(legacy);
                using HeatExchangerGeometry neu = TwoFluidFieldBuilder.BuildFromField(spec);
                float oldHot = CoreVolume(old.Domains[0].Fluid), oldCold = CoreVolume(old.Domains[1].Fluid);
                float newHot = CoreVolume(neu.Domains[0].Fluid), newCold = CoreVolume(neu.Domains[1].Fluid);
                _output.WriteLine($"core hot {oldHot:0.#} vs {newHot:0.#}, cold {oldCold:0.#} vs {newCold:0.#} mm³");
                Assert.True(oldHot > 100f && oldCold > 100f);
                Assert.InRange(newHot / oldHot, 0.98f, 1.02f);
                Assert.InRange(newCold / oldCold, 0.98f, 1.02f);
                Assert.InRange((newHot + newCold) / (oldHot + oldCold), 0.98f, 1.02f);
            });
        }

        private void AssertAssembled(TwoFluidFieldSpec spec, string name)
        {
            string dir = Sub(name);
            HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Lenient(), new HeatExchangerAssemblyOptions(dir));
            Assert.Equal(0, r.HotColdLeakVoxels);
            Assert.True(r.SolidWatertight);
            Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(r.SolidStlPath)));
            Assert.Equal(2, r.FluidDomains.Count);
            foreach (FluidDomainResult d in r.FluidDomains)
            {
                Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(d.StlPath)));
                Assert.True(d.Connectivity!.InletOutletConnected, $"{name}/{d.Name}");
                foreach (string patch in new[] { "inlet", "outlet" })
                {
                    Assert.True(d.PatchStlPaths.TryGetValue(patch, out string? path), $"{name}/{d.Name}: {patch} missing");
                    Assert.NotEmpty(StlWriter.ReadTriangles(path!));
                }
                _output.WriteLine($"{name}/{d.Name}: V={d.VolumeMm3:0.#} mm³, porosity {d.Porosity:0.###}");
            }
            Assert.True(r.FluidVolumeMm3 > 0f);
            Assert.True(r.Porosity > 0f && r.Porosity < 1f);
            Assert.True(r.MinChannelGapOk);
            foreach (string zoneName in new[] { "fluid_hot_inlet", "fluid_hot_outlet", "fluid_cold_inlet", "fluid_cold_outlet" })
            {
                BoundaryZoneSpec zone = r.BoundaryZones.Single(z => z.Name == zoneName);
                Assert.Equal(BoundaryZoneShape.PatchStl, zone.Shape);
                Assert.Equal(BoundaryZoneRole.FluidWall, zone.Role);
                Assert.True(File.Exists(zone.PatchStlPath), $"{name}: {zoneName} patch missing");
            }
            Assert.True(File.Exists(Path.Combine(dir, HeatExchangerPartAssembler.ZonesManifestFileName)));
        }

        /// <summary>
        /// B1 regression: a port-biased field from <see cref="TwoFluidPortBias.ApplyNormalized"/> is already in mm and must
        /// not be divided by |∇ψ| a second time. Far from the ports (bias = 0) the solid fraction must match the raw field.
        /// </summary>
        [Fact]
        public void ApplyNormalized_DoesNotDoubleNormalize_SolidFractionMatchesRaw()
        {
            const float r = 40f, zHalf = 15f, wall = 0.91f, slab = 4f;
            ITwoFluidField raw = TwoFluidOperators.Stretch(new TpmsField(1f, 1f, 0f, 6.6f), new Vector3(1f, 1f, 2.87f));
            Func<Vector3, float> cyl = p => MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - r, MathF.Abs(p.Z) - zHalf);
            var top = PortRegionSpec.HalfSpace(new Vector3(0, 0, zHalf - 2f), Vector3.UnitZ);
            var bottom = PortRegionSpec.HalfSpace(new Vector3(0, 0, -zHalf + 2f), -Vector3.UnitZ);
            var ports = new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, Vector3.UnitZ, top),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, -Vector3.UnitZ, bottom),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, -Vector3.UnitZ, bottom),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, Vector3.UnitZ, top)
            };
            ITwoFluidField biased = TwoFluidPortBias.ApplyNormalized(raw, ports, cyl, new TwoFluidPortBiasOptions(RangeMm: 8f, Strength: 4f));
            var opt = new TwoFluidScreeningOptions
            {
                TargetCellSizeMm = 0.5f, MinCellSizeMm = 0.5f, MaxCellsPerAxis = 200, MaxTotalCells = 600_000,
                MaxPressureIterations = 1, MaxThermalIterations = 1
            };

            float SolidFraction(ITwoFluidField f)
            {
                var spec = new TwoFluidFieldSpec(cyl, new Vector3(-r - 1f, -r - 1f, -slab), new Vector3(r + 1f, r + 1f, slab), f, _ => wall, ports);
                TwoFluidScreeningResult res = TwoFluidScreeningSolver.Run(spec, opt);
                long inside = 0, solid = 0;
                foreach (sbyte l in res.CellLabel)
                {
                    if (l == 2) continue; // outside
                    inside++;
                    if (l == 0) solid++;
                }
                return (float)solid / inside;
            }

            float fRaw = SolidFraction(raw), fBiased = SolidFraction(biased);
            _output.WriteLine($"solid fraction raw={fRaw:P2} biased(ApplyNormalized)={fBiased:P2}");
            Assert.InRange(fBiased, fRaw - 0.02f, fRaw + 0.02f);
        }
    }
}
