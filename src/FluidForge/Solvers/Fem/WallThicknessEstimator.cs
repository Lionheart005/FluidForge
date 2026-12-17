using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Geometry statistics of a closed surface STL used for relative, thickness-aware FEM sizing (Phase 5.1 WP1).
    /// </summary>
    public sealed record SurfaceGeometryStats(
        double BBoxDiagonalMm,
        double VolumeMm3,
        double SurfaceAreaMm2,
        double MinWallThicknessMm,
        int ThicknessSamples);

    /// <summary>
    /// Estimates the minimum wall thickness of a closed triangulated solid without external tools:
    /// rays are cast from sampled facet centroids along the inverted (inward) facet normal; the distance to the
    /// first opposite surface is the local thickness. The <b>area-weighted 5th percentile</b> of these distances is
    /// returned, which ignores isolated noise (tiny slivers at fillets, rays grazing an edge) but still detects any
    /// thin wall that covers more than ~5 % of the surface.
    /// </summary>
    public static class WallThicknessEstimator
    {
        /// <summary>Maximum number of facets sampled (deterministic stride sampling).</summary>
        public const int MaxSamples = 6000;

        /// <summary>Area-weighted percentile of the hit distances used as t_min.</summary>
        public const double Percentile = 0.05;

        public static SurfaceGeometryStats Analyze(IReadOnlyList<StlTriangle> triangles)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            if (triangles.Count == 0)
                return new SurfaceGeometryStats(0, 0, 0, 0, 0);

            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            double signedVolume = 0.0, area = 0.0;
            foreach (StlTriangle t in triangles)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                signedVolume += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C)) / 6.0;
                area += 0.5 * Vector3.Cross(t.B - t.A, t.C - t.A).Length();
            }

            double diag = Vector3.Distance(min, max);
            // Outward orientation: positive signed volume. If the STL is wound inside-out, invert all normals.
            float orientation = signedVolume >= 0.0 ? 1f : -1f;

            var grid = new TriangleGrid(triangles, min, max);
            int stride = Math.Max(1, triangles.Count / MaxSamples);
            var samples = new List<(double Distance, double Weight)>();
            float eps = (float)Math.Max(1e-6 * diag, 1e-7);

            for (int i = 0; i < triangles.Count; i += stride)
            {
                StlTriangle t = triangles[i];
                Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
                float len = n.Length();
                if (len <= 1e-20f) continue;
                Vector3 inward = -orientation * n / len;
                Vector3 origin = (t.A + t.B + t.C) / 3f;
                if (grid.TryRaycast(origin + inward * eps, inward, i, out float distance))
                    samples.Add((distance + eps, 0.5 * len));
            }

            double tMin = samples.Count == 0 ? 0.0 : WeightedPercentile(samples, Percentile);
            return new SurfaceGeometryStats(diag, Math.Abs(signedVolume), area, tMin, samples.Count);
        }

        internal static double WeightedPercentile(List<(double Value, double Weight)> samples, double p)
        {
            samples.Sort((a, b) => a.Value.CompareTo(b.Value));
            double total = samples.Sum(s => s.Weight);
            if (total <= 0.0) return samples[0].Value;
            double target = p * total, acc = 0.0;
            foreach (var s in samples)
            {
                acc += s.Weight;
                if (acc >= target) return s.Value;
            }
            return samples[^1].Value;
        }

        /// <summary>Uniform grid acceleration structure with 3D-DDA ray traversal.</summary>
        private sealed class TriangleGrid
        {
            private readonly IReadOnlyList<StlTriangle> _tris;
            private readonly Vector3 _min;
            private readonly Vector3 _cell;
            private readonly int _nx, _ny, _nz;
            private readonly List<int>?[] _cells;

            public TriangleGrid(IReadOnlyList<StlTriangle> tris, Vector3 min, Vector3 max)
            {
                _tris = tris;
                Vector3 size = Vector3.Max(max - min, new Vector3(1e-6f));
                _min = min - size * 1e-4f;
                size *= 1.0002f;
                double target = Math.Clamp(Math.Cbrt(tris.Count) * 2.0, 4.0, 128.0);
                float h = MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / (float)target;
                _nx = Math.Max(1, (int)MathF.Ceiling(size.X / h));
                _ny = Math.Max(1, (int)MathF.Ceiling(size.Y / h));
                _nz = Math.Max(1, (int)MathF.Ceiling(size.Z / h));
                _cell = new Vector3(size.X / _nx, size.Y / _ny, size.Z / _nz);
                _cells = new List<int>?[_nx * _ny * _nz];

                for (int i = 0; i < tris.Count; i++)
                {
                    StlTriangle t = tris[i];
                    Vector3 lo = Vector3.Min(t.A, Vector3.Min(t.B, t.C));
                    Vector3 hi = Vector3.Max(t.A, Vector3.Max(t.B, t.C));
                    (int x0, int y0, int z0) = CellOf(lo);
                    (int x1, int y1, int z1) = CellOf(hi);
                    for (int z = z0; z <= z1; z++)
                        for (int y = y0; y <= y1; y++)
                            for (int x = x0; x <= x1; x++)
                                (_cells[Index(x, y, z)] ??= new List<int>()).Add(i);
                }
            }

            private int Index(int x, int y, int z) => (z * _ny + y) * _nx + x;

            private (int, int, int) CellOf(Vector3 p)
            {
                Vector3 r = (p - _min) / _cell;
                return (Math.Clamp((int)MathF.Floor(r.X), 0, _nx - 1),
                        Math.Clamp((int)MathF.Floor(r.Y), 0, _ny - 1),
                        Math.Clamp((int)MathF.Floor(r.Z), 0, _nz - 1));
            }

            public bool TryRaycast(Vector3 origin, Vector3 dir, int skipTriangle, out float distance)
            {
                distance = float.MaxValue;
                (int x, int y, int z) = CellOf(origin);
                int stepX = dir.X >= 0 ? 1 : -1, stepY = dir.Y >= 0 ? 1 : -1, stepZ = dir.Z >= 0 ? 1 : -1;

                float NextBoundary(float o, float d, float cmin, float c, int idx, int step)
                {
                    if (MathF.Abs(d) < 1e-20f) return float.MaxValue;
                    float boundary = cmin + (idx + (step > 0 ? 1 : 0)) * c;
                    return (boundary - o) / d;
                }

                float tMaxX = NextBoundary(origin.X, dir.X, _min.X, _cell.X, x, stepX);
                float tMaxY = NextBoundary(origin.Y, dir.Y, _min.Y, _cell.Y, y, stepY);
                float tMaxZ = NextBoundary(origin.Z, dir.Z, _min.Z, _cell.Z, z, stepZ);
                float tDeltaX = MathF.Abs(dir.X) < 1e-20f ? float.MaxValue : _cell.X / MathF.Abs(dir.X);
                float tDeltaY = MathF.Abs(dir.Y) < 1e-20f ? float.MaxValue : _cell.Y / MathF.Abs(dir.Y);
                float tDeltaZ = MathF.Abs(dir.Z) < 1e-20f ? float.MaxValue : _cell.Z / MathF.Abs(dir.Z);

                while (x >= 0 && x < _nx && y >= 0 && y < _ny && z >= 0 && z < _nz)
                {
                    List<int>? list = _cells[Index(x, y, z)];
                    if (list != null)
                    {
                        foreach (int ti in list)
                        {
                            if (ti == skipTriangle) continue;
                            StlTriangle t = _tris[ti];
                            if (RayTriangle(origin, dir, t.A, t.B, t.C, out float tHit) && tHit > 0f && tHit < distance)
                                distance = tHit;
                        }
                    }

                    float cellExit = MathF.Min(tMaxX, MathF.Min(tMaxY, tMaxZ));
                    if (distance <= cellExit) return true;

                    if (tMaxX <= tMaxY && tMaxX <= tMaxZ) { x += stepX; tMaxX += tDeltaX; }
                    else if (tMaxY <= tMaxZ) { y += stepY; tMaxY += tDeltaY; }
                    else { z += stepZ; tMaxZ += tDeltaZ; }
                }

                return distance < float.MaxValue;
            }

            /// <summary>Möller–Trumbore ray/triangle intersection (two-sided).</summary>
            private static bool RayTriangle(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
            {
                t = 0f;
                Vector3 e1 = b - a, e2 = c - a;
                Vector3 p = Vector3.Cross(d, e2);
                float det = Vector3.Dot(e1, p);
                if (MathF.Abs(det) < 1e-20f) return false;
                float inv = 1f / det;
                Vector3 s = o - a;
                float u = Vector3.Dot(s, p) * inv;
                if (u < -1e-6f || u > 1f + 1e-6f) return false;
                Vector3 q = Vector3.Cross(s, e1);
                float v = Vector3.Dot(d, q) * inv;
                if (v < -1e-6f || u + v > 1f + 1e-6f) return false;
                t = Vector3.Dot(e2, q) * inv;
                return t > 0f;
            }
        }
    }
}
