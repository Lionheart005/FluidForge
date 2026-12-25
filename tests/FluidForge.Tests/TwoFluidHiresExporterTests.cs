using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class TwoFluidHiresExporterTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ff-hires-" + Guid.NewGuid().ToString("N"));

        public TwoFluidHiresExporterTests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        }

        private static float BoxSdf(Vector3 p, Vector3 min, Vector3 max)
        {
            Vector3 center = (min + max) * 0.5f, half = (max - min) * 0.5f;
            Vector3 q = Vector3.Abs(p - center) - half;
            float outside = Vector3.Max(q, Vector3.Zero).Length();
            float inside = MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
            return outside + inside;
        }

        private static float CylinderSdf(Vector3 p, float radius, float z0, float z1)
        {
            float dr = new Vector2(p.X, p.Y).Length() - radius;
            float dz = MathF.Abs(p.Z - 0.5f * (z0 + z1)) - 0.5f * (z1 - z0);
            return MathF.Min(MathF.Max(dr, dz), 0f) + new Vector2(MathF.Max(dr, 0f), MathF.Max(dz, 0f)).Length();
        }

        private static (int Open, int NonManifold, double Volume, IReadOnlyList<StlTriangle> Triangles) Check(string path)
        {
            IReadOnlyList<StlTriangle> triangles = StlWriter.ReadTriangles(path);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(triangles);
            return (open, nonManifold, MeshMetrics.SignedVolume(triangles), triangles);
        }

        private string ExportSphere(string name)
        {
            string path = Path.Combine(_directory, name);
            var bound = new Vector3(11f);
            TwoFluidHiresExporter.ExportSdfSlabbed(p => p.Length() - 10f, -bound, bound, path, new HiresExportOptions { VoxelSizeMm = 1.0f });
            return path;
        }

        // smallFileThreshold = 0 forces the real multi-bucket path even on a small test file.
        private static StlWatertightnessReport CheckBuckets(string path, int buckets)
            => TwoFluidHiresExporter.CheckBinaryStlWatertightnessCore(path, 1e-4f, buckets, smallFileThreshold: 0);

        [Fact]
        public void StreamingWatertightnessCheck_ClosedBody_SameResultFor1And8Buckets()
        {
            string path = ExportSphere("wt_sphere.stl");
            var (_, _, volume, triangles) = Check(path);

            StlWatertightnessReport one = CheckBuckets(path, 1);
            StlWatertightnessReport eight = CheckBuckets(path, 8);
            StlWatertightnessReport publicApi = TwoFluidHiresExporter.CheckBinaryStlWatertightness(path, bucketCount: 8);

            foreach (StlWatertightnessReport r in new[] { one, eight, publicApi })
            {
                Assert.True(r.IsWatertight);
                Assert.Equal(0, r.OpenEdges);
                Assert.Equal(0, r.NonManifoldEdges);
                Assert.Equal((ulong)triangles.Count, r.TriangleCount);
                Assert.Equal(volume, r.SignedVolumeMm3, 3);
            }
            Assert.Equal(one, eight);
            Assert.InRange(one.SignedVolumeMm3, 4.0 / 3.0 * Math.PI * 1000.0 * 0.98, 4.0 / 3.0 * Math.PI * 1000.0 * 1.01);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        public void StreamingWatertightnessCheck_RemovedTriangle_ReportsThreeOpenEdges(int buckets)
        {
            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(ExportSphere($"hole_src_{buckets}.stl"));
            string holed = Path.Combine(_directory, $"hole_{buckets}.stl");
            using (var w = new StreamingBinaryStlWriter(holed))
                for (int i = 1; i < tris.Count; i++) w.WriteTriangle(tris[i]);

            StlWatertightnessReport r = CheckBuckets(holed, buckets);
            Assert.False(r.IsWatertight);
            Assert.Equal(3, r.OpenEdges);
            Assert.Equal(0, r.NonManifoldEdges);
            Assert.Equal((ulong)(tris.Count - 1), r.TriangleCount);
        }

        [Fact]
        public void GyroidWithGridAlignedZeros_HasNoPinchEdgesOrDegenerateTriangles()
        {
            // Gyroid solid ∩ sphere ∩ half-space x ≤ 0: the plane x = 0 and the gyroid (zero at the origin) hit grid
            // nodes exactly (f == 0 at corners) → without the edge clamp several edges snap onto one node.
            const float s = 1.3f;
            float Field(Vector3 p)
            {
                float g = MathF.Sin(s * p.X) * MathF.Cos(s * p.Y) + MathF.Sin(s * p.Y) * MathF.Cos(s * p.Z) + MathF.Sin(s * p.Z) * MathF.Cos(s * p.X);
                return MathF.Max(MathF.Max(p.Length() - 6f, g), p.X);
            }
            var bound = new Vector3(7.2f);
            string path = Path.Combine(_directory, "gyroid_pinch.stl");
            TwoFluidHiresExporter.ExportSdfSlabbed(Field, -bound, bound, path, new HiresExportOptions { VoxelSizeMm = 0.45f });

            StlWatertightnessReport r = TwoFluidHiresExporter.CheckBinaryStlWatertightness(path);
            Assert.True(r.TriangleCount > 0);
            Assert.True(r.IsWatertight);
            Assert.Equal(0, r.OpenEdges);
            Assert.Equal(0, r.NonManifoldEdges);
            Assert.Equal(0, r.DegenerateTriangles);
        }

        [Fact]
        public void HalvedCube_IsWatertight_AndHasHalfTheVolume()
        {
            var min = Vector3.Zero;
            var max = new Vector3(20f);
            string path = Path.Combine(_directory, "half_cube.stl");
            var options = new HiresExportOptions
            {
                VoxelSizeMm = 0.5f,
                CutOutSdf = p => 10f - p.X, // < 0 (x > 10) is removed -> keeps x < 10
            };

            HiresStlStats stats = TwoFluidHiresExporter.ExportSdfSlabbed(p => BoxSdf(p, min, max), min, max, path, options);
            var (open, nonManifold, volume, _) = Check(path);

            Assert.Equal(0, open);
            Assert.Equal(0, nonManifold);
            Assert.InRange(volume, 3960.0, 4040.0);
            Assert.InRange(stats.VolumeMm3, 3960.0, 4040.0);
            Assert.True(stats.BoundsMax.X < 10.3f, $"cut face at x={stats.BoundsMax.X}");
        }

        [Fact]
        public void Sphere_IsWatertight_WithoutStairs()
        {
            const float radius = 10f;
            string path = Path.Combine(_directory, "sphere.stl");
            var options = new HiresExportOptions { VoxelSizeMm = 1.0f };
            var bound = new Vector3(radius + 1f);

            TwoFluidHiresExporter.ExportSdfSlabbed(p => p.Length() - radius, -bound, bound, path, options);
            var (open, nonManifold, volume, triangles) = Check(path);

            Assert.Equal(0, open);
            Assert.Equal(0, nonManifold);
            double exact = 4.0 / 3.0 * Math.PI * radius * radius * radius;
            Assert.InRange(volume, exact * 0.99, exact * 1.01);

            float maxDeviation = triangles.SelectMany(t => new[] { t.A, t.B, t.C })
                                          .Max(v => MathF.Abs(v.Length() - radius));
            Assert.True(maxDeviation < 0.05f, $"max vertex deviation {maxDeviation} mm");
        }

        [Fact]
        public void Cylinder_AcrossFiveSlabs_IsWatertight()
        {
            const float radius = 5f, length = 20f;
            string path = Path.Combine(_directory, "cylinder.stl");
            var options = new HiresExportOptions { VoxelSizeMm = 0.5f, SlabHeightMm = 4f };
            var min = new Vector3(-radius, -radius, 0f);
            var max = new Vector3(radius, radius, length);

            HiresStlStats stats = TwoFluidHiresExporter.ExportSdfSlabbed(p => CylinderSdf(p, radius, 0f, length), min, max, path, options);
            var (open, nonManifold, volume, _) = Check(path);

            Assert.True(stats.SlabCount >= 5, $"slabs: {stats.SlabCount}");
            Assert.Equal(0, open);
            Assert.Equal(0, nonManifold);
            double exact = Math.PI * radius * radius * length;
            Assert.InRange(volume, exact * 0.99, exact * 1.01);
        }

        [Fact]
        public void StreamingWriter_PatchesTriangleCount()
        {
            string path = Path.Combine(_directory, "tet.stl");
            using (var writer = new StreamingBinaryStlWriter(path))
            {
                Vector3 a = Vector3.Zero, b = Vector3.UnitX, c = Vector3.UnitY, d = Vector3.UnitZ;
                writer.WriteTriangles(new[]
                {
                    new StlTriangle(a, c, b), new StlTriangle(a, b, d), new StlTriangle(a, d, c), new StlTriangle(b, c, d),
                });
                Assert.Equal(4UL, writer.TriangleCount);
                Assert.Equal(1.0 / 6.0, writer.SignedVolumeMm3, 6);
            }

            Assert.Equal(84 + 4 * 50, new FileInfo(path).Length);
            Assert.Equal(4, StlWriter.ReadTriangles(path).Count);
        }

        [Fact]
        public void ExportAssembly_WritesPartsAndManifest()
        {
            var min = new Vector3(-6f, -6f, 0f);
            var max = new Vector3(6f, 6f, 10f);
            Func<Vector3, float> outer = p => CylinderSdf(p, 6f, 0f, 10f);
            Func<Vector3, float> hot = p => CylinderSdf(p, 2f, 0f, 10f);
            Func<Vector3, float> cold = p => MathF.Max(CylinderSdf(p, 5f, 0f, 10f), -CylinderSdf(p, 3f, -1f, 11f));
            var assembly = new HiresAssembly
            {
                ProjectName = "Test",
                VariantId = "v01",
                Full = p => MathF.Max(outer(p), -MathF.Min(hot(p), cold(p))),
                Shell = p => MathF.Max(outer(p), -CylinderSdf(p, 5f, -1f, 11f)),
                Core = p => MathF.Max(CylinderSdf(p, 3f, 0f, 10f), -hot(p)),
                FluidHot = hot,
                FluidCold = cold,
                BoundsMin = min,
                BoundsMax = max,
                ReferenceVolumeMm3 = (float)(Math.PI * (36 - 25 + 9 - 4) * 10),
            };
            var options = new HiresExportOptions { VoxelSizeMm = 0.5f, SlabHeightMm = 4f, CutOutSdf = p => -p.Y };

            HiresExportManifest manifest = TwoFluidHiresExporter.ExportAssembly(assembly, _directory, options);

            string[] expected = { "full.stl", "cut.stl", "parts/core.stl", "parts/shell.stl", "parts/cut_caps.stl", "parts/fluid_hot.stl", "parts/fluid_cold.stl" };
            foreach (string relative in expected)
            {
                string path = Path.Combine(_directory, relative);
                Assert.True(File.Exists(path), relative);
                HiresPartManifest entry = Assert.Single(manifest.Files, f => f.RelativePath == relative);
                Assert.Equal(TwoFluidHiresExporter.ComputeSha256(path), entry.Sha256);
                Assert.Matches("^[0-9a-f]{64}$", entry.Sha256);
                Assert.True(entry.TriangleCount > 0, relative);
                var (open, nonManifold, _, triangles) = Check(path);
                Assert.Equal((int)entry.TriangleCount, triangles.Count);
                Assert.Equal(0, open);
                Assert.Equal(0, nonManifold);
            }

            // Same coordinate system: the hot fluid sits inside the full part's bounds.
            HiresPartManifest full = manifest.Files.Single(f => f.Name == "full");
            HiresPartManifest fluidHot = manifest.Files.Single(f => f.Name == "fluid_hot");
            Assert.True(fluidHot.BoundsMin[2] >= full.BoundsMin[2] - 0.5f && fluidHot.BoundsMax[2] <= full.BoundsMax[2] + 0.5f);
            Assert.NotNull(manifest.VolumeDeviationPercent);
            Assert.InRange(manifest.VolumeDeviationPercent!.Value, -2.0, 2.0);

            string json = File.ReadAllText(Path.Combine(_directory, "export-manifest.json"));
            HiresExportManifest? roundTrip = JsonSerializer.Deserialize<HiresExportManifest>(json);
            Assert.NotNull(roundTrip);
            Assert.Equal(manifest.Files.Count, roundTrip!.Files.Count);
            Assert.True(roundTrip.CutApplied);
        }

        [Fact]
        public void CliArguments_ParsesExportHiresFlags()
        {
            CliArguments cli = CliArguments.Parse(new[] { "--export-hires", "SealNoseHeatExchanger", "--variant", "v01", "--voxel", "0.25" });

            Assert.True(cli.ExportHires);
            Assert.Equal("v01", cli.Variant);
            Assert.Equal(0.25f, cli.VoxelSizeMm);
            Assert.Equal("SealNoseHeatExchanger", Assert.Single(cli.Positional));

            CliArguments defaults = CliArguments.Parse(new[] { "Project", "--export-hires", "--variant=v02" });
            Assert.Equal(0.2f, defaults.VoxelSizeMm);
            Assert.Equal("v02", defaults.Variant);
        }
    }
}
