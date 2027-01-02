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

        /// <summary>Incident-facet percentile used for the per-vertex thickness (robust against single grazing rays).</summary>
        public const double VertexPercentile = 0.25;

        /// <summary>Rays shorter than this fraction of the global t_min are treated as sliver / grazing outliers.</summary>
        public const double SliverRejectFraction = 0.5;

        /// <summary>Largest number of ray samples per edge of one facet (coarse CAD facets are sub-sampled).</summary>
        public const int MaxSubSamplesPerEdge = 64;

        /// <summary>Upper bound of the total number of thickness rays (sub-sampling is coarsened above it).</summary>
        public const int MaxTotalSamples = 2_000_000;

        /// <summary>
        /// WP 7.5-FEM.3B: local per-vertex wall thickness field t(x). Every facet casts rays from its centroid (and, on
        /// coarse facets, from a regular barycentric sub-grid with a spacing of about 1/64 of the largest bounding-box
        /// dimension) along the inward normal. On finely tessellated surfaces (marching cubes) the smooth normal (average of
        /// the three vertex normals) is used, unless it deviates by more than 30° from the facet normal (sharp edges, box
        /// corners). Rays shorter than <see cref="SliverRejectFraction"/> · t_min (slivers, grazing rays) are rejected; the
        /// facet thickness is the smallest accepted sample; the vertex thickness is the lower <see cref="VertexPercentile"/>
        /// of its incident facets. All values are clamped to [max(t_min, 1e-4), bbox diagonal]. Deterministic (facets are
        /// processed independently; parallel evaluation writes to fixed slots).
        /// </summary>
        public static LocalThicknessField ComputeLocalThickness(IReadOnlyList<StlTriangle> triangles, SurfaceGeometryStats stats)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            ArgumentNullException.ThrowIfNull(stats);
            int nt = triangles.Count;
            double diag = stats.BBoxDiagonalMm > 0 ? stats.BBoxDiagonalMm : 1.0;
            double tLow = Math.Max(stats.MinWallThicknessMm, 1e-4);
            double tHigh = Math.Max(diag, tLow);
            double reject = SliverRejectFraction * stats.MinWallThicknessMm;
            if (nt == 0)
                return new LocalThicknessField(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<double>(), Array.Empty<double>(),
                    Array.Empty<ThicknessSample>(), 0, 0);

            // --- weld vertices ---
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            double signedVolume = 0.0;
            foreach (StlTriangle t in triangles)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                signedVolume += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C)) / 6.0;
            }
            float orientation = signedVolume >= 0.0 ? 1f : -1f;
            double quant = Math.Max(1e-7 * Vector3.Distance(min, max), 1e-9);
            var index = new Dictionary<(long, long, long), int>();
            var positions = new List<Vector3>();
            var triVerts = new int[3 * nt];
            var faceNormal = new Vector3[nt];
            for (int i = 0; i < nt; i++)
            {
                StlTriangle t = triangles[i];
                for (int k = 0; k < 3; k++)
                {
                    Vector3 p = k == 0 ? t.A : (k == 1 ? t.B : t.C);
                    var key = ((long)Math.Round(p.X / quant), (long)Math.Round(p.Y / quant), (long)Math.Round(p.Z / quant));
                    if (!index.TryGetValue(key, out int id))
                    {
                        id = positions.Count;
                        index[key] = id;
                        positions.Add(p);
                    }
                    triVerts[3 * i + k] = id;
                }
                faceNormal[i] = Vector3.Cross(t.B - t.A, t.C - t.A); // area-weighted
            }
            int nv = positions.Count;
            var vertexNormal = new Vector3[nv];
            for (int i = 0; i < nt; i++)
                for (int k = 0; k < 3; k++)
                    vertexNormal[triVerts[3 * i + k]] += faceNormal[i];
            for (int v = 0; v < nv; v++)
            {
                float l = vertexNormal[v].Length();
                vertexNormal[v] = l > 0 ? vertexNormal[v] / l : Vector3.Zero;
            }

            // --- sub-sampling density (coarse CAD facets) ---
            Vector3 size = max - min;
            double spacing = Math.Max(MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / 64.0, 1e-9);
            var subPerEdge = new int[nt];
            long total;
            while (true)
            {
                total = 0;
                for (int i = 0; i < nt; i++)
                {
                    StlTriangle t = triangles[i];
                    double longest = Math.Max(Vector3.Distance(t.A, t.B), Math.Max(Vector3.Distance(t.B, t.C), Vector3.Distance(t.C, t.A)));
                    int k = (int)Math.Clamp(Math.Ceiling(longest / spacing), 1, MaxSubSamplesPerEdge);
                    subPerEdge[i] = k;
                    total += (long)k * k;
                }
                if (total <= MaxTotalSamples || spacing > diag) break;
                spacing *= 1.5;
            }
            var offsets = new int[nt + 1];
            for (int i = 0; i < nt; i++) offsets[i + 1] = offsets[i] + subPerEdge[i] * subPerEdge[i];
            var samplePos = new Vector3[offsets[nt]];
            var sampleT = new float[offsets[nt]];

            var grid = new TriangleGrid(triangles, min, max);
            float eps = (float)Math.Max(1e-6 * diag, 1e-7);
            const float cosSmooth = 0.8660254f; // 30°
            var facetT = new double[nt];
            int hits = 0;
            System.Threading.Tasks.Parallel.For(0, nt, () => 0, (i, _, localHits) =>
            {
                StlTriangle t = triangles[i];
                Vector3 n = faceNormal[i];
                float len = n.Length();
                facetT[i] = double.NaN;
                int k = subPerEdge[i];
                int o = offsets[i];
                for (int s = 0; s < k * k; s++) sampleT[o + s] = float.NaN;
                if (len <= 1e-20f) return localHits;
                n /= len;
                Vector3 smooth = vertexNormal[triVerts[3 * i]] + vertexNormal[triVerts[3 * i + 1]] + vertexNormal[triVerts[3 * i + 2]];
                float sl = smooth.Length();
                Vector3 dirN = sl > 0 && Vector3.Dot(smooth / sl, n) >= cosSmooth ? smooth / sl : n;
                Vector3 inward = -orientation * dirN;

                double best = double.PositiveInfinity;
                int s2 = 0;
                for (int a = 0; a < k; a++)
                {
                    for (int b = 0; b < k - a; b++)
                    {
                        // upright sub-triangle centroid
                        AddSample((a + 1f / 3f) / k, (b + 1f / 3f) / k);
                        // inverted sub-triangle centroid
                        if (a + b < k - 1) AddSample((a + 2f / 3f) / k, (b + 2f / 3f) / k);
                    }
                }
                if (!double.IsPositiveInfinity(best)) facetT[i] = best;
                return localHits;

                void AddSample(float u, float v)
                {
                    Vector3 p = t.A + (t.B - t.A) * u + (t.C - t.A) * v;
                    int slot = o + s2++;
                    samplePos[slot] = p;
                    if (!grid.TryRaycast(p + inward * eps, inward, i, out float d)) return;
                    double dist = d + eps;
                    localHits++;
                    if (dist < reject) return;
                    dist = Math.Clamp(dist, tLow, tHigh);
                    sampleT[slot] = (float)dist;
                    if (dist < best) best = dist;
                }
            }, localHits => System.Threading.Interlocked.Add(ref hits, localHits));

            // --- per-vertex lower percentile over incident facets ---
            var incidentStart = new int[nv + 1];
            for (int j = 0; j < 3 * nt; j++) incidentStart[triVerts[j] + 1]++;
            for (int v = 0; v < nv; v++) incidentStart[v + 1] += incidentStart[v];
            var fill = (int[])incidentStart.Clone();
            var incident = new int[3 * nt];
            for (int j = 0; j < 3 * nt; j++) incident[fill[triVerts[j]]++] = j / 3;

            var vertexT = new double[nv];
            var buffer = new List<double>(16);
            for (int v = 0; v < nv; v++)
            {
                buffer.Clear();
                for (int j = incidentStart[v]; j < incidentStart[v + 1]; j++)
                {
                    double tf = facetT[incident[j]];
                    if (!double.IsNaN(tf)) buffer.Add(tf);
                }
                if (buffer.Count == 0) { vertexT[v] = double.NaN; continue; }
                buffer.Sort();
                vertexT[v] = buffer[(int)Math.Floor(VertexPercentile * (buffer.Count - 1))];
            }

            // Vertices without an accepted ray inherit the smallest value of their edge neighbours (deterministic sweeps).
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int v = 0; v < nv; v++)
                {
                    if (!double.IsNaN(vertexT[v])) continue;
                    double m = double.NaN;
                    for (int j = incidentStart[v]; j < incidentStart[v + 1]; j++)
                    {
                        int f = incident[j];
                        for (int k = 0; k < 3; k++)
                        {
                            double tv = vertexT[triVerts[3 * f + k]];
                            if (!double.IsNaN(tv) && (double.IsNaN(m) || tv < m)) m = tv;
                        }
                    }
                    if (!double.IsNaN(m)) { vertexT[v] = m; changed = true; }
                }
            }
            double fallback = stats.MinWallThicknessMm > 0 ? tLow : tHigh;
            for (int v = 0; v < nv; v++)
                if (double.IsNaN(vertexT[v])) vertexT[v] = fallback;
            for (int i = 0; i < nt; i++)
                if (double.IsNaN(facetT[i]))
                    facetT[i] = Math.Min(vertexT[triVerts[3 * i]], Math.Min(vertexT[triVerts[3 * i + 1]], vertexT[triVerts[3 * i + 2]]));

            var samples = new List<ThicknessSample>(samplePos.Length);
            for (int j = 0; j < samplePos.Length; j++)
                if (!float.IsNaN(sampleT[j])) samples.Add(new ThicknessSample(samplePos[j], sampleT[j]));

            // Area-weighted 80th percentile of the facet thickness (uniform-part detection, WP 7.5-FEM.3B:
            // tolerates up to ~17% perimeter-edge area on 10:1 uniform plates while still triggering on multi-thickness parts)
            var weighted = new List<(double Value, double Weight)>(nt);
            for (int i = 0; i < nt; i++)
            {
                double a = 0.5 * faceNormal[i].Length();
                if (a > 0 && !double.IsNaN(facetT[i])) weighted.Add((facetT[i], a));
            }
            double p90 = weighted.Count == 0 ? double.NaN : WeightedPercentile(weighted, 0.80);

            return new LocalThicknessField(positions.ToArray(), triVerts, vertexT, facetT, samples.ToArray(), hits, samplePos.Length)
            {
                P90ThicknessMm = p90
            };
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

    /// <summary>One inward thickness ray sample: surface point and clamped local wall thickness (mm).</summary>
    public readonly record struct ThicknessSample(Vector3 Position, float ThicknessMm);

    /// <summary>
    /// WP 7.5-FEM.3B: per-vertex local wall thickness t(x) of a closed surface (see
    /// <see cref="WallThicknessEstimator.ComputeLocalThickness"/>).
    /// </summary>
    public sealed class LocalThicknessField
    {
        private PointLocator? _locator;

        internal LocalThicknessField(Vector3[] vertices, int[] triangleVertices, double[] vertexThickness, double[] facetThickness,
            ThicknessSample[] samples, int rayHits, int rayCount)
        {
            Vertices = vertices;
            TriangleVertices = triangleVertices;
            VertexThicknessMm = vertexThickness;
            FacetThicknessMm = facetThickness;
            Samples = samples;
            RayHits = rayHits;
            RayCount = rayCount;
            if (vertexThickness.Length > 0)
            {
                MinThicknessMm = vertexThickness.Min();
                MaxThicknessMm = vertexThickness.Max();
            }
        }

        /// <summary>Welded surface vertices.</summary>
        public IReadOnlyList<Vector3> Vertices { get; }

        /// <summary>Welded vertex index of corner k of input triangle i at [3 i + k].</summary>
        public IReadOnlyList<int> TriangleVertices { get; }

        /// <summary>Local wall thickness t_v per welded vertex (mm).</summary>
        public IReadOnlyList<double> VertexThicknessMm { get; }

        /// <summary>Local wall thickness per input facet (smallest accepted ray of the facet, mm).</summary>
        public IReadOnlyList<double> FacetThicknessMm { get; }

        /// <summary>Accepted ray samples (surface point + thickness), used to seed the volumetric size field.</summary>
        public IReadOnlyList<ThicknessSample> Samples { get; }

        /// <summary>Area-weighted 90th percentile t_90 of the facet thickness (mm); NaN when no ray hit.</summary>
        public double P90ThicknessMm { get; init; } = double.NaN;

        public int RayHits { get; }
        public int RayCount { get; }
        public double MinThicknessMm { get; }
        public double MaxThicknessMm { get; }

        /// <summary>Thickness of the welded vertex nearest to <paramref name="p"/> (exact for points of the analysed STL).</summary>
        public double ThicknessAt(Vector3 p)
        {
            if (Vertices.Count == 0) return double.NaN;
            _locator ??= new PointLocator(Vertices);
            return VertexThicknessMm[_locator.Nearest(p)];
        }
    }

    /// <summary>Deterministic nearest-point lookup on a uniform hash grid (ties: lowest index).</summary>
    public sealed class PointLocator
    {
        private readonly IReadOnlyList<Vector3> _points;
        private readonly Vector3 _min;
        private readonly float _cell;
        private readonly int _nx, _ny, _nz;
        private readonly int[] _start;
        private readonly int[] _items;

        public PointLocator(IReadOnlyList<Vector3> points)
        {
            _points = points ?? throw new ArgumentNullException(nameof(points));
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (Vector3 p in points) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            if (points.Count == 0) { min = max = Vector3.Zero; }
            Vector3 size = Vector3.Max(max - min, new Vector3(1e-6f));
            double volume = (double)size.X * size.Y * size.Z;
            double target = Math.Max(1, points.Count / 2.0);
            float cell = (float)Math.Cbrt(volume / target);
            float longest = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
            cell = MathF.Max(cell, longest / 256f);
            _cell = MathF.Max(cell, 1e-6f);
            _min = min;
            _nx = Math.Max(1, (int)(size.X / _cell) + 1);
            _ny = Math.Max(1, (int)(size.Y / _cell) + 1);
            _nz = Math.Max(1, (int)(size.Z / _cell) + 1);
            _start = new int[_nx * _ny * _nz + 1];
            var cellOf = new int[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                cellOf[i] = CellIndex(points[i]);
                _start[cellOf[i] + 1]++;
            }
            for (int c = 0; c < _nx * _ny * _nz; c++) _start[c + 1] += _start[c];
            var fill = (int[])_start.Clone();
            _items = new int[points.Count];
            for (int i = 0; i < points.Count; i++) _items[fill[cellOf[i]]++] = i;
        }

        private (int, int, int) Coords(Vector3 p)
        {
            Vector3 r = (p - _min) / _cell;
            return (Math.Clamp((int)MathF.Floor(r.X), 0, _nx - 1), Math.Clamp((int)MathF.Floor(r.Y), 0, _ny - 1), Math.Clamp((int)MathF.Floor(r.Z), 0, _nz - 1));
        }

        private int CellIndex(Vector3 p)
        {
            (int x, int y, int z) = Coords(p);
            return (z * _ny + y) * _nx + x;
        }

        /// <summary>Index of the nearest point (-1 when empty).</summary>
        public int Nearest(Vector3 p)
        {
            if (_points.Count == 0) return -1;
            (int cx, int cy, int cz) = Coords(p);
            int best = -1;
            float bestD = float.MaxValue;
            int maxRing = Math.Max(_nx, Math.Max(_ny, _nz));
            for (int ring = 0; ring <= maxRing; ring++)
            {
                for (int z = cz - ring; z <= cz + ring; z++)
                {
                    if (z < 0 || z >= _nz) continue;
                    for (int y = cy - ring; y <= cy + ring; y++)
                    {
                        if (y < 0 || y >= _ny) continue;
                        for (int x = cx - ring; x <= cx + ring; x++)
                        {
                            if (x < 0 || x >= _nx) continue;
                            if (Math.Max(Math.Abs(x - cx), Math.Max(Math.Abs(y - cy), Math.Abs(z - cz))) != ring) continue;
                            int c = (z * _ny + y) * _nx + x;
                            for (int j = _start[c]; j < _start[c + 1]; j++)
                            {
                                int i = _items[j];
                                float d = Vector3.DistanceSquared(_points[i], p);
                                if (d < bestD || (d == bestD && i < best)) { bestD = d; best = i; }
                            }
                        }
                    }
                }
                // Every point outside the searched cube is at least ring * cell away (p lies inside the centre cell).
                if (best >= 0 && MathF.Sqrt(bestD) <= ring * _cell) break;
            }
            return best;
        }
    }
}
