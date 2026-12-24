using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using Xunit;

namespace FluidForge.Tests.SealNose
{
    public sealed class SealNoseExplorationTests
    {
        private static readonly Vector3[] Probes = BuildProbes();

        private static Vector3[] BuildProbes()
        {
            var list = new List<Vector3>();
            var rng = new SealNoseRandom(42, 7);
            while (list.Count < 64)
            {
                var p = new Vector3(55f * rng.NextSigned(), 55f * rng.NextSigned(), 100f * rng.NextSigned());
                if (p.X * p.X + p.Y * p.Y < 53f * 53f) list.Add(p);
            }
            return list.ToArray();
        }

        [Fact]
        public void All_Seven_Families_Describe_Themselves_And_Are_Deterministic()
        {
            Assert.Equal(7, SealNoseFamilyGenerators.AllFamilies.Count);
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                IReadOnlyList<TwoFluidParameterSpec> specs = SealNoseFamilyGenerators.DescribeParameters(family);
                Assert.InRange(specs.Count, 3, 11);
                Assert.Contains(specs, s => s.Name == SealNoseFamilyGenerators.WallParameter && s.Min >= PortManifold.MinWallMm);
                foreach (TwoFluidParameterSpec s in specs) Assert.True(s.Min <= s.Default && s.Default <= s.Max, $"{family}.{s.Name}");

                Dictionary<string, double> sample = SealNoseFamilyGenerators.SampleRandomParameters(family, 5);
                Assert.Equal(sample, SealNoseFamilyGenerators.SampleRandomParameters(family, 5));
                foreach (TwoFluidParameterSpec s in specs) Assert.InRange(sample[s.Name], s.Min, s.Max);

                ITwoFluidField a = SealNoseFamilyGenerators.CreateField(family, sample, 11);
                ITwoFluidField b = SealNoseFamilyGenerators.CreateField(family, sample, 11);
                int pos = 0, neg = 0;
                foreach (Vector3 p in Probes)
                {
                    float va = a.Evaluate(p);
                    Assert.True(float.IsFinite(va), $"{family}: non-finite field at {p}");
                    Assert.Equal(va, b.Evaluate(p));
                    if (va > 0f) pos++; else if (va < 0f) neg++;
                }
                Assert.True(pos > 0 && neg > 0, $"{family}: both fluids must be present (pos {pos}, neg {neg}).");

                TwoFluidFieldSpec spec = PortManifold.BuildFullSpec(a, SealNoseFamilyGenerators.WallMm(family, sample));
                spec.Validate();
                Assert.Equal(4, spec.Ports.Count);
            }
        }

        [Fact]
        public void Crossover_Blends_Two_Families()
        {
            ITwoFluidField x = SealNoseFamilyGenerators.CreateCrossoverField(
                SealNoseFamilyGenerators.VascularCoral, null, 1, SealNoseFamilyGenerators.TpmsHybrid, null, 2, 0.5f);
            foreach (Vector3 p in Probes) Assert.True(float.IsFinite(x.Evaluate(p)));
        }

        [Fact]
        public void Full_Domain_Has_Core_Loft_And_Separate_Stubs()
        {
            Assert.True(PortManifold.FullDomainSdf(Vector3.Zero) < 0f);
            Assert.True(PortManifold.FullDomainSdf(new Vector3(54f, 0f, 0f)) < 0f);
            Assert.True(PortManifold.FullDomainSdf(new Vector3(56f, 0f, 0f)) > 0f);
            foreach (float z in new[] { -144f, 144f })
            {
                Assert.True(PortManifold.FullDomainSdf(new Vector3(-25f, 0f, z)) < 0f);
                Assert.True(PortManifold.FullDomainSdf(new Vector3(25f, 0f, z)) < 0f);
                Assert.True(PortManifold.FullDomainSdf(new Vector3(0f, 0f, z)) > 0f, "10 mm web between the stubs");
                Assert.True(PortManifold.FullDomainSdf(new Vector3(-25f, 21f, z)) > 0f);
            }
            Assert.True(PortManifold.FullDomainSdf(new Vector3(0f, 0f, 146f)) > 0f);
            Assert.True(PortManifold.FullDomainSdf(new Vector3(0f, 0f, 101f)) < 0f, "loft starts smoothly from the full core");
            Assert.True(PortManifold.CoreDomainSdf(new Vector3(0f, 0f, 120f)) > 0f);
            Assert.True(PortManifold.SliceDomainSdf(new Vector3(0f, 0f, 19f)) < 0f);
            Assert.True(PortManifold.SliceDomainSdf(new Vector3(0f, 0f, 21f)) > 0f);
            PortManifold.BuildCoreSpec(new DelegateTwoFluidField(p => -p.X), 1f).Validate();
            PortManifold.BuildSliceSpec(new DelegateTwoFluidField(p => -p.X), 1f).Validate();
        }

        [Fact]
        public void Stub_Hydraulics_Match_The_Hand_Calculation()
        {
            StubHydraulics s = PortManifold.StubHydraulicStats();
            Assert.InRange(s.VelocityMs, 3.30f, 3.33f);
            Assert.InRange(s.Reynolds, 9400f, 9800f);
            Assert.InRange(s.DynamicHeadPa, 6.9f, 7.05f);
            Assert.True(s.EstimatedMinorLossPa > 0f && s.EstimatedMinorLossPa < 2f * s.DynamicHeadPa);
        }

        [Fact]
        public void Helical_Diagrid_Adds_Material_Over_The_Smooth_Shell()
        {
            Func<Vector3, float> smooth = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.Smooth, withFlange: false);
            Func<Vector3, float> ribbed = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.HelicalDiagrid, withFlange: false);
            var onRib = new Vector3(PortManifold.CoreRadiusMm + 2f, 0f, 0f); // helix crossing at θ = 0, z = 0
            Assert.True(smooth(onRib) > 0f);
            Assert.True(ribbed(onRib) < 0f);

            int vs = 0, vr = 0;
            for (float z = -10f; z <= 10f; z += 2f)
            for (float y = -64f; y <= 64f; y += 2f)
            for (float x = -64f; x <= 64f; x += 2f)
            {
                var p = new Vector3(x, y, z);
                if (smooth(p) < 0f) vs++;
                if (ribbed(p) < 0f) vr++;
            }
            Assert.True(vr > vs, $"ribbed {vr} vs smooth {vs}");

            Func<Vector3, float> flanged = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.Smooth, withFlange: true);
            Assert.True(flanged(new Vector3(64f, 0f, -100f)) < 0f);
            foreach (string mode in SealNoseShellRibs.AllModes) SealNoseShellRibs.BuildFemShellSpec(mode).Validate();
        }

        [Fact]
        public void Renderer_Writes_A_Valid_Png_Of_A_Sphere()
        {
            string dir = Path.Combine(Path.GetTempPath(), "sealnose_render_" + Guid.NewGuid().ToString("N"));
            try
            {
                string png = Path.Combine(dir, "sphere.png");
                SealNoseStlRenderer.RenderSdf(p => p.Length() - 10f, new Vector3(-12f), new Vector3(12f), png,
                    SealNoseStlRenderer.HotColor, new RenderOptions { Width = 320, Height = 200, SdfResolutionScale = 1f });
                byte[] bytes = File.ReadAllBytes(png);
                Assert.True(bytes.Length > 1024, $"PNG only {bytes.Length} bytes");
                Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes[..4]);

                // mesh path: octahedron
                Vector3 px = Vector3.UnitX * 10, nx = -px, py = Vector3.UnitY * 10, ny = -py, pz = Vector3.UnitZ * 10, nz = -pz;
                var tris = new List<StlTriangle>
                {
                    new(px, py, pz), new(py, nx, pz), new(nx, ny, pz), new(ny, px, pz),
                    new(py, px, nz), new(nx, py, nz), new(ny, nx, nz), new(px, ny, nz)
                };
                string png2 = Path.Combine(dir, "octa.png");
                SealNoseStlRenderer.RenderMeshes(new[] { new RenderMesh(tris, SealNoseStlRenderer.ColdColor) }, png2,
                    new RenderOptions { Width = 320, Height = 200, Supersample = 1 });
                Assert.True(new FileInfo(png2).Length > 1024);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        /// <summary>K1/B1: SealNoseSdfs.From must not divide an ApplyNormalized field by |∇ψ| a second time (sampled inside |z|<=4, r<=20 where port bias is 0).</summary>
        [Fact]
        public void Sdfs_From_ApplyNormalized_Field_Matches_Raw_Solid_Fraction()
        {
            const float r = 40f, zHalf = 15f, wall = 0.91f;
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

            float SolidFraction(ITwoFluidField f)
            {
                var spec = new TwoFluidFieldSpec(cyl, new Vector3(-r - 1f, -r - 1f, -zHalf - 1f), new Vector3(r + 1f, r + 1f, zHalf + 1f), f, _ => wall, ports);
                SealNoseSdfs s = SealNoseSdfs.From(spec, SealNoseShellRibs.Smooth);
                long inside = 0, solid = 0;
                for (float z = -4f; z <= 4f; z += 0.5f)
                    for (float y = -20f; y <= 20f; y += 0.5f)
                        for (float x = -20f; x <= 20f; x += 0.5f)
                        {
                            var p = new Vector3(x, y, z);
                            inside++;
                            if (s.Hot(p) >= 0f && s.Cold(p) >= 0f) solid++;
                        }
                return (float)solid / inside;
            }

            float fRaw = SolidFraction(raw), fBiased = SolidFraction(biased);
            Assert.InRange(fBiased, fRaw - 0.02f, fRaw + 0.02f);
        }

        [Fact]
        public void Streaming_Stl_Renderers_Write_NonEmpty_Png_From_Binary_Stl()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ff-sealnose-render-" + Guid.NewGuid().ToString("N"));
            try
            {
                string stl = Path.Combine(dir, "sphere.stl");
                var bound = new Vector3(11f);
                TwoFluidHiresExporter.ExportSdfSlabbed(p => p.Length() - 10f, -bound, bound, stl, new HiresExportOptions { VoxelSizeMm = 1.5f });

                string zoom = Path.Combine(dir, "zoom.png");
                int rendered = SealNoseStlRenderer.RenderStlZoom(stl, new Vector3(0f, 0f, 10f), 6f, new Vector3(0f, 0f, -1f), zoom, sizePx: 128);
                Assert.True(rendered > 0);
                Assert.Equal(0, SealNoseStlRenderer.RenderStlZoom(stl, new Vector3(100f), 2f, Vector3.UnitX, Path.Combine(dir, "empty.png"), sizePx: 64));

                string sheet = Path.Combine(dir, "sheet.png");
                SealNoseStlRenderer.RenderStlFilesStreaming(new[] { stl }, sheet, options: new RenderOptions { Width = 320, Height = 200, Supersample = 1 });

                byte[] signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
                foreach (string png in new[] { zoom, sheet })
                {
                    byte[] bytes = File.ReadAllBytes(png);
                    Assert.True(bytes.Length > 1024, png);
                    Assert.Equal(signature, bytes[..8]);
                }
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
