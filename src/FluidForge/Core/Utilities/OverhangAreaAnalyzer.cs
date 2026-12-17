using System;
using System.Collections.Generic;
using System.Numerics;

namespace FluidForge.Core
{
    /// <summary>Result of an independent facet-based overhang check of a triangulated part.</summary>
    public sealed record OverhangAreaReport(
        double TotalAreaMm2,
        double DownwardAreaMm2,
        double ViolatingAreaMm2,
        double BedContactAreaMm2,
        double MaxOverhangDeg)
    {
        /// <summary>Violating downward-facing area as a percentage of the total surface area.</summary>
        public double ViolationPercentOfSurface => TotalAreaMm2 > 0 ? 100.0 * ViolatingAreaMm2 / TotalAreaMm2 : 0.0;
    }

    /// <summary>
    /// Phase 5.1 WP6.2: printability check on the final (reconstructed) STL that is independent of the SIMP overhang
    /// filter and its voxel stencil. A facet with outward normal n is downward-facing when n·b &lt; 0 (b = build
    /// direction). Its overhang angle measured from the build direction is 90° − angle(n, −b); it violates the limit
    /// θ_max when −n·b &gt; sin θ_max (a horizontal ceiling is 90°, a vertical wall 0°). Facets lying on the build
    /// plate (all vertices within <c>bedToleranceMm</c> of the bed height along b) are excluded.
    /// </summary>
    public static class OverhangAreaAnalyzer
    {
        public static OverhangAreaReport Analyze(
            IReadOnlyList<StlTriangle> triangles,
            Vector3 buildDirection,
            double maxOverhangDeg,
            double? bedHeightMm = null,
            double bedToleranceMm = 0.05)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            if (!(maxOverhangDeg > 0 && maxOverhangDeg < 90))
                throw new ArgumentOutOfRangeException(nameof(maxOverhangDeg), "MaxOverhangDeg must be in (0, 90).");
            Vector3 b = buildDirection.LengthSquared() > 0 ? Vector3.Normalize(buildDirection) : Vector3.UnitZ;

            double bed = bedHeightMm ?? double.PositiveInfinity;
            if (bedHeightMm == null)
            {
                foreach (StlTriangle t in triangles)
                    bed = Math.Min(bed, Math.Min(Vector3.Dot(t.A, b), Math.Min(Vector3.Dot(t.B, b), Vector3.Dot(t.C, b))));
            }

            double limit = Math.Sin(maxOverhangDeg * Math.PI / 180.0);
            double total = 0, down = 0, viol = 0, onBed = 0;
            foreach (StlTriangle t in triangles)
            {
                Vector3 cross = Vector3.Cross(t.B - t.A, t.C - t.A);
                double twiceArea = cross.Length();
                if (!(twiceArea > 0) || !double.IsFinite(twiceArea)) continue;
                double area = 0.5 * twiceArea;
                total += area;
                double nb = Vector3.Dot(cross, b) / twiceArea;
                if (nb >= 0) continue;
                down += area;

                bool onPlate = Math.Abs(Vector3.Dot(t.A, b) - bed) <= bedToleranceMm
                               && Math.Abs(Vector3.Dot(t.B, b) - bed) <= bedToleranceMm
                               && Math.Abs(Vector3.Dot(t.C, b) - bed) <= bedToleranceMm;
                if (onPlate)
                {
                    onBed += area;
                    continue;
                }
                if (-nb > limit + 1e-9)
                    viol += area;
            }
            return new OverhangAreaReport(total, down, viol, onBed, maxOverhangDeg);
        }
    }
}
