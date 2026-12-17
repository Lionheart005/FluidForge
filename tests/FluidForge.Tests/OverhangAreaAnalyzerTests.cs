using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.Fem.Verification;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Phase 5.1 WP6.2: independent facet-based overhang check (no SIMP stencil involved).</summary>
    public sealed class OverhangAreaAnalyzerTests
    {
        /// <summary>A unit square facet whose outward normal points down at <paramref name="overhangDeg"/> from the vertical wall.</summary>
        private static List<StlTriangle> TiltedCeiling(double overhangDeg, float z)
        {
            // Normal n = (cos a, 0, -sin a) with a = overhang angle: a = 0 -> vertical wall, a = 90 -> horizontal ceiling
            double a = overhangDeg * Math.PI / 180.0;
            var n = new Vector3((float)Math.Cos(a), 0f, (float)-Math.Sin(a));
            var u = Vector3.UnitY;
            Vector3 v = Vector3.Cross(n, u); // u x v = n
            var o = new Vector3(0, 0, z);
            return new List<StlTriangle> { new(o, o + u, o + u + v), new(o, o + u + v, o + v) }; // (B-A) x (C-A) = u x v = n
        }

        [Theory]
        [InlineData(30.0, false)]
        [InlineData(44.0, false)]
        [InlineData(46.0, true)]
        [InlineData(90.0, true)]
        public void Facet_Violates_Only_Beyond_The_Limit(double overhangDeg, bool violates)
        {
            OverhangAreaReport r = OverhangAreaAnalyzer.Analyze(TiltedCeiling(overhangDeg, 10f), Vector3.UnitZ, 45.0, bedHeightMm: 0.0);
            Assert.Equal(1.0, r.TotalAreaMm2, 5);
            Assert.Equal(1.0, r.DownwardAreaMm2, 5);
            Assert.Equal(violates ? 1.0 : 0.0, r.ViolatingAreaMm2, 5);
        }

        [Fact]
        public void Box_On_The_Bed_Has_No_Violation_But_A_Floating_Box_Has_Its_Bottom()
        {
            OverhangAreaReport onBed = OverhangAreaAnalyzer.Analyze(BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10), Vector3.UnitZ, 45.0);
            Assert.Equal(600.0, onBed.TotalAreaMm2, 3);
            Assert.Equal(100.0, onBed.BedContactAreaMm2, 3);
            Assert.Equal(0.0, onBed.ViolatingAreaMm2, 6);

            OverhangAreaReport floating = OverhangAreaAnalyzer.Analyze(BenchmarkGeometry.Box(0, 10, 0, 10, 5, 15), Vector3.UnitZ, 45.0, bedHeightMm: 0.0);
            Assert.Equal(100.0, floating.ViolatingAreaMm2, 3);
            Assert.Equal(100.0 / 6.0, floating.ViolationPercentOfSurface, 3);
        }

        [Fact]
        public void Build_Direction_Is_Respected()
        {
            // Same floating box printed along +X: its -X face is now the ceiling, the bottom face is a wall
            OverhangAreaReport r = OverhangAreaAnalyzer.Analyze(BenchmarkGeometry.Box(5, 15, 0, 10, 0, 10), Vector3.UnitX, 45.0, bedHeightMm: 0.0);
            Assert.Equal(100.0, r.ViolatingAreaMm2, 3);
            Assert.Throws<ArgumentOutOfRangeException>(() => OverhangAreaAnalyzer.Analyze(BenchmarkGeometry.Box(0, 1, 0, 1, 0, 1), Vector3.UnitZ, 90.0));
        }
    }
}
