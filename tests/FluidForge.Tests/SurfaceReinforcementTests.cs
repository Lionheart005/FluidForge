using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using PicoGK;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>O10: SurfaceReinforcement sources and the geometry.shell_fem export.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SurfaceReinforcementTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private const float R = 10f;
        private const float HalfLen = 10f;
        private static readonly Vector3 Min = new(-15f, -15f, -13f);
        private static readonly Vector3 Max = new(15f, 15f, 13f);

        /// <summary>Capped cylinder along z (exact SDF), &lt; 0 inside.</summary>
        private static float Cylinder(Vector3 p, float r, float halfLen)
        {
            float dr = MathF.Sqrt(p.X * p.X + p.Y * p.Y) - r;
            float dz = MathF.Abs(p.Z) - halfLen;
            float outside = new Vector2(MathF.Max(dr, 0f), MathF.Max(dz, 0f)).Length();
            return outside + MathF.Min(MathF.Max(dr, dz), 0f);
        }

        private static float Hull(Vector3 p) => Cylinder(p, R, HalfLen);

        private static SurfaceReinforcementSpec Spec(IReinforcementSource src, float wall = 2f) => new(Hull, Min, Max, wall, src);

        private static IReadOnlyList<IReadOnlyList<Vector3>> HelicalCurves(int count)
        {
            var curves = new List<IReadOnlyList<Vector3>>();
            for (int c = 0; c < count; c++)
            {
                var pts = new List<Vector3>();
                for (int i = 0; i <= 60; i++)
                {
                    float z = -HalfLen + 2f * HalfLen * i / 60f;
                    float a = 2f * MathF.PI * c / count + 0.15f * z;
                    pts.Add(new Vector3(R * MathF.Cos(a), R * MathF.Sin(a), z));
                }
                curves.Add(pts);
            }
            return curves;
        }

        private static float Volume(Voxels v)
        {
            v.CalculateProperties(out float vol, out _);
            return vol;
        }

        private static float ShellVolume(IReinforcementSource src, float wall = 2f)
        {
            using Voxels v = SurfaceReinforcementBuilder.BuildShellForFem(Spec(src, wall));
            return Volume(v);
        }

        private static IEnumerable<Vector3> Probes()
        {
            for (int k = 0; k < 12; k++)
            for (int j = 0; j < 12; j++)
            for (int i = 0; i < 12; i++)
                yield return Min + (Max - Min) * new Vector3((i + 0.5f) / 12f, (j + 0.5f) / 12f, (k + 0.5f) / 12f);
        }

        // -------------------------------------------------------------------------------- pure (no PicoGK)

        [Fact]
        public void Empty_Source_Sdf_Is_Bit_Identical()
        {
            Func<Vector3, float> sdf = SurfaceReinforcementBuilder.BuildReinforcedSdf(Spec(EmptyReinforcementSource.Instance));
            foreach (Vector3 p in Probes())
                Assert.Equal(BitConverter.SingleToInt32Bits(Hull(p)), BitConverter.SingleToInt32Bits(sdf(p)));
        }

        [Fact]
        public void Reinforcement_Only_Raises_Outward_And_Leaves_Deep_Interior()
        {
            var src = new FieldReinforcementSource(_ => 3f);
            Func<Vector3, float> sdf = SurfaceReinforcementBuilder.BuildReinforcedSdf(Spec(src));
            Assert.Equal(Hull(Vector3.Zero), sdf(Vector3.Zero));                       // deep inside: untouched
            Assert.True(sdf(new Vector3(R + 2f, 0f, 0f)) < 0f);                        // 2 mm above the wall: now inside
            Assert.True(sdf(new Vector3(R + 4f, 0f, 0f)) > 0f);                        // beyond the 3 mm rib: outside
        }

        [Fact]
        public void Sources_Produce_Expected_Heights()
        {
            var curve = new CurveReinforcementSource(HelicalCurves(1), 2f, 3f);
            Vector3 onCurve = HelicalCurves(1)[0][30];
            Assert.Equal(3f, curve.EvaluateHeightMm(onCurve), 3);
            Assert.Equal(0f, curve.EvaluateHeightMm(new Vector3(0f, 0f, 50f)));

            var struts = new StrutNetworkReinforcementSource(new[] { (new Vector3(R, 0, -5), new Vector3(R, 0, 5), 3f, 2f) });
            Assert.Equal(2f, struts.EvaluateHeightMm(new Vector3(R, 0, 0)), 3);
            Assert.Equal(0f, struts.EvaluateHeightMm(new Vector3(-R, 0, 0)));

            var grid = DensityGrid();
            Assert.True(grid.EvaluateHeightMm(new Vector3(R, 0, 0)) > 1.5f);
            Assert.Equal(0f, grid.EvaluateHeightMm(new Vector3(-R, 0, 0)));

            var composite = new CompositeReinforcementSource(new IReinforcementSource[] { EmptyReinforcementSource.Instance, EmptyReinforcementSource.Instance });
            Assert.Equal(0f, composite.EvaluateHeightMm(Vector3.Zero));

            Assert.Throws<ArgumentOutOfRangeException>(() => Spec(EmptyReinforcementSource.Instance, -1f).Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => (Spec(EmptyReinforcementSource.Instance, 0.3f) with { EnforceMinWall = false }).Validate());
            Assert.Equal(0.8f, Spec(EmptyReinforcementSource.Instance, 0.3f).EffectiveWallMm);
        }

        /// <summary>SIMP-like 8³ grid: density 1 on the +x half, 0 elsewhere.</summary>
        private static DensityGridReinforcementSource DensityGrid()
        {
            const int n = 8;
            var rho = new float[n * n * n];
            for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                rho[i + n * (j + n * k)] = i >= n / 2 ? 1f : 0f;
            return new DensityGridReinforcementSource(rho, n, n, n, Min, Max, 0.5f, 2f);
        }

        // -------------------------------------------------------------------------------- PicoGK

        [RequiresPicoGkFact]
        public void Empty_Source_Equals_Smooth_Hull_Volume()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                using Voxels pure = new(new FuncImplicit(Hull), new BBox3(Min, Max));
                float vPure = Volume(pure);
                float vEmpty = ShellVolume(EmptyReinforcementSource.Instance, wall: 0f);
                Assert.True(MathF.Abs(vEmpty - vPure) <= 0.001f * vPure, $"empty {vEmpty} vs pure {vPure}");
            });
        }

        [RequiresPicoGkFact]
        public void Curve_Build_Is_Deterministic()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                var spec = Spec(new CurveReinforcementSource(HelicalCurves(6), 2f, 2.5f));
                string dir = Sub("determinism");
                SurfaceReinforcementResult a = SurfaceReinforcementBuilder.ExportShellFemStl(spec, dir);
                byte[] bytesA = File.ReadAllBytes(a.ShellFemStlPath);
                SurfaceReinforcementResult b = SurfaceReinforcementBuilder.ExportShellFemStl(spec, dir);
                Assert.Equal(a.ShellFemStlPath, b.ShellFemStlPath);
                Assert.Equal(a.VolumeMm3, b.VolumeMm3);
                Assert.Equal(bytesA, File.ReadAllBytes(b.ShellFemStlPath));
                Assert.Equal(ShellVolume(spec.Source), ShellVolume(spec.Source));
            });
        }

        [RequiresPicoGkFact]
        public void All_Sources_Increase_Shell_Volume()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                float vSmooth = ShellVolume(EmptyReinforcementSource.Instance);
                var sources = new (string Name, IReinforcementSource Src)[]
                {
                    ("field", new FieldReinforcementSource(p => p.Z > 0f ? 1.5f : 0f)),
                    ("curve", new CurveReinforcementSource(HelicalCurves(4), 2f, 2.5f)),
                    ("struts", new StrutNetworkReinforcementSource(new[]
                    {
                        (new Vector3(R, 0, -8), new Vector3(R, 0, 8), 3f, 2f),
                        (new Vector3(-R, 0, -8), new Vector3(-R, 0, 8), 3f, 2f)                    })),
                    ("simp", DensityGrid())
                };
                foreach ((string name, IReinforcementSource src) in sources)
                {
                    float v = ShellVolume(src);
                    Assert.True(v > vSmooth * 1.01f, $"{name}: {v} <= smooth {vSmooth}");
                }
            });
        }

        [RequiresPicoGkFact]
        public void Shell_Fem_Is_Watertight_With_Min_Wall()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                var spec = Spec(new CurveReinforcementSource(HelicalCurves(3), 2f, 2f), wall: 2f);
                SurfaceReinforcementResult r = SurfaceReinforcementBuilder.ExportShellFemStl(spec, Sub("fem"), "part");
                Assert.Equal(Path.Combine(Root, "fem", "part.shell_fem.stl"), r.ShellFemStlPath);
                Assert.True(File.Exists(r.ShellFemStlPath));
                Assert.True(r.Watertight);
                Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(r.ShellFemStlPath)));
                Assert.True(r.VolumeMm3 > 0f && r.SurfaceAreaMm2 > 0f);
                Assert.True(r.MaxAddedHeightMm > 1f && r.MaxAddedHeightMm <= spec.MaxAddedHeightMm);
                Assert.Equal("geometry.shell_fem", SurfaceReinforcementBuilder.ShellFemArtifactKey);

                using Voxels shell = SurfaceReinforcementBuilder.BuildShellForFem(spec);
                Assert.True(spec.ShellWallThicknessMm >= spec.MinWallMm);
                float midWall = R - 0.5f * spec.ShellWallThicknessMm;
                Assert.True(shell.bIsInside(new Vector3(0f, -midWall, 0f)));   // wall mid-plane is solid
                Assert.False(shell.bIsInside(Vector3.Zero));                    // hollow, no inner walls
            });
        }

        [RequiresPicoGkFact]
        public void ApplyToSolid_Adds_Ribs_Without_Filling_Interior()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                var bounds = new BBox3(Min, Max);
                using Voxels solid = new(new FuncImplicit(p => MathF.Max(Hull(p), -Cylinder(p, R - 2f, HalfLen + 5f))), bounds);
                float before = Volume(solid);

                var spec = Spec(new StrutNetworkReinforcementSource(new[] { (new Vector3(R, 0, -8), new Vector3(R, 0, 8), 3f, 2.5f) }));
                Voxels result = SurfaceReinforcementBuilder.ApplyToSolid(solid, spec);
                Assert.Same(solid, result);
                Assert.True(Volume(solid) > before, "reinforcement must add volume");
                Assert.True(solid.bIsInside(new Vector3(R + 1f, 0f, 0f)));     // rib grows outward (h ≈ 1.8 mm at 1 mm from the strut axis)
                Assert.False(solid.bIsInside(Vector3.Zero));                     // bore untouched
                Assert.False(solid.bIsInside(new Vector3(R - 4f, 0f, 0f)));

                // No global skin: just outside dOuter == 0 where h == 0 (opposite side, no strut) nothing is added.
                Vector3 bare = new(-(R + 0.3f), 0f, 0f);
                Assert.Equal(0f, spec.Source.EvaluateHeightMm(bare));
                Assert.False(solid.bIsInside(bare));
                Assert.False(solid.bIsInside(new Vector3(0f, R + 0.3f, 0f)));
            });
        }

        [RequiresPicoGkFact]
        public void ApplyToSolid_Respects_Port_Exclusion()
        {
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                using Voxels solid = new(new FuncImplicit(p => MathF.Max(Hull(p), -Cylinder(p, R - 2f, HalfLen + 5f))), new BBox3(Min, Max));
                var spec = Spec(new StrutNetworkReinforcementSource(new[] { (new Vector3(R, 0, -8), new Vector3(R, 0, 8), 3f, 2.5f) }));
                SurfaceReinforcementBuilder.ApplyToSolid(solid, spec, p => p.Z > 0f);
                Assert.True(solid.bIsInside(new Vector3(R + 1f, 0f, -4f)));    // rib below the port zone
                Assert.False(solid.bIsInside(new Vector3(R + 1f, 0f, 4f)));    // port zone stays open
            });
        }
    }
}
