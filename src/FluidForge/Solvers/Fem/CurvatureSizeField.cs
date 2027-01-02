using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Curvature-based surface size field computed from the STL itself (Phase 5.1 WP1/WP2).
    /// <para>
    /// Gmsh's own <c>Mesh.MeshSizeFromCurvature</c> is unreliable on discrete (STL) geometry: on a faceted quarter
    /// cylinder it refined even the flat end caps to h_min and produced 1.19 M instead of 83 k tetrahedra (review
    /// probe, Gmsh 4.11). This field prescribes h(r) = 2π r / N_circle, clamped to [h_min, h_target], from the local
    /// principal curvature radius r of the surface; away from the surface the size is h_target.
    /// </para>
    /// <para>
    /// The curvature is estimated from vertex <b>positions</b>, not from facet normals. Around every vertex, for each
    /// smooth sheet that meets there (incident facets grouped by normal within the feature angle), the neighbouring
    /// vertices within ρ = max(h_min, 2 × the longest incident edge) are used. Only neighbours whose (area-weighted)
    /// vertex normal lies within the feature angle of the sheet normal take part, so the opposite face of a thin wall and
    /// the other side of a sharp edge never count as curvature. A least-squares quadric z = d x + e y + a x² + b xy + c y²
    /// corrects the tangent plane (d, e). Then each neighbour gives the exact normal curvature of the circle through the
    /// vertex, tangent to that plane, κ_q = 2 z / (x² + y² + z²); this is exact for points on a circle or sphere, whereas
    /// a parabola overestimates κ by up to 13 % over a ±40° arc. Euler's formula κ(u) = A u_x² + 2 B u_x u_y + C u_y²,
    /// fitted by least squares, gives the principal curvatures: κ_max = max |eig([[A, B], [B, C]])| and r = 1/κ_max.
    /// </para>
    /// <para>
    /// The former estimator r = d/θ per STL edge (dihedral angle θ of the two facets, centroid distance d) failed on
    /// marching-cubes surfaces (every PicoGK reconstruction). Their vertices lie on the smooth surface, but sliver
    /// triangles have arbitrary facet normals. θ was large and d tiny, so 32 % of the surface of the TwoTierRing part was
    /// pinned at h_min and the mesh grew about tenfold. Vertex positions carry no such noise.
    /// </para>
    /// </summary>
    public static class CurvatureSizeField
    {
        /// <summary>Incident-facet groups with less than this share of the vertex's facet area are ignored (slivers).</summary>
        public const double MinSheetAreaShare = 0.1;

        public sealed record Result(float[][] VertexSizes, int RefinedVertexCount, double MinSizeMm);

        public static Result Compute(IReadOnlyList<StlTriangle> tris, double hTarget, double hMin, int elementsPerCircle, double featureAngleDeg = 40.0)
        {
            ArgumentNullException.ThrowIfNull(tris);
            var sizes = new float[tris.Count][];
            if (elementsPerCircle <= 0 || tris.Count == 0)
            {
                for (int i = 0; i < tris.Count; i++)
                    sizes[i] = new[] { (float)hTarget, (float)hTarget, (float)hTarget };
                return new Result(sizes, 0, hTarget);
            }

            VertexField core = ComputeVertexField(tris, hTarget, hMin, elementsPerCircle, featureAngleDeg);
            int refined = 0;
            double minSize = hTarget;
            foreach (double s in core.VertexSize)
            {
                if (s < 0.999 * hTarget) refined++;
                if (s < minSize) minSize = s;
            }
            for (int i = 0; i < tris.Count; i++)
                sizes[i] = new[] { (float)core.VertexSize[core.TriVerts[3 * i]], (float)core.VertexSize[core.TriVerts[3 * i + 1]], (float)core.VertexSize[core.TriVerts[3 * i + 2]] };
            return new Result(sizes, refined, minSize);
        }

        /// <summary>Welded surface with the clamped curvature size per vertex (h_target where flat or disabled).</summary>
        internal sealed record VertexField(Vector3[] Positions, int[] TriVerts, double[] VertexSize);

        internal static VertexField ComputeVertexField(IReadOnlyList<StlTriangle> tris, double hTarget, double hMin, int elementsPerCircle, double featureAngleDeg = 40.0)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (StlTriangle t in tris)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            double quant = Math.Max(1e-7 * Vector3.Distance(min, max), 1e-9);
            (long, long, long) Key(Vector3 p) => ((long)Math.Round(p.X / quant), (long)Math.Round(p.Y / quant), (long)Math.Round(p.Z / quant));

            // --- weld vertices, facet normals/areas, incident facets, longest incident edge ---
            var vertexIndex = new Dictionary<(long, long, long), int>();
            var positions = new List<Vector3>();
            var triVerts = new int[tris.Count][];
            var faceNormal = new Vector3[tris.Count];
            var faceArea = new double[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                Vector3[] v = { t.A, t.B, t.C };
                triVerts[i] = new int[3];
                for (int k = 0; k < 3; k++)
                {
                    var key = Key(v[k]);
                    if (!vertexIndex.TryGetValue(key, out int id))
                    {
                        id = positions.Count;
                        vertexIndex[key] = id;
                        positions.Add(v[k]);
                    }
                    triVerts[i][k] = id;
                }
                Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
                float len = n.Length();
                faceNormal[i] = len > 0 ? n / len : Vector3.Zero;
                faceArea[i] = 0.5 * len;
            }

            int nv = positions.Count;
            var incident = new List<int>[nv];
            for (int v = 0; v < nv; v++) incident[v] = new List<int>(6);
            var vertexNormalSum = new Vector3[nv];
            var maxEdge = new double[nv];
            for (int i = 0; i < tris.Count; i++)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = triVerts[i][k], b = triVerts[i][(k + 1) % 3];
                    incident[a].Add(i);
                    vertexNormalSum[a] += faceNormal[i] * (float)faceArea[i];
                    double e = Vector3.Distance(positions[a], positions[b]);
                    if (e > maxEdge[a]) maxEdge[a] = e;
                    if (e > maxEdge[b]) maxEdge[b] = e;
                }
            }
            var vertexNormal = new Vector3[nv];
            for (int v = 0; v < nv; v++)
            {
                float l = vertexNormalSum[v].Length();
                vertexNormal[v] = l > 0 ? vertexNormalSum[v] / l : Vector3.Zero;
            }

            // --- neighbourhood radius and spatial hash ---
            var rho = new double[nv];
            double rhoMax = 0;
            for (int v = 0; v < nv; v++)
            {
                rho[v] = Math.Max(hMin, 2.0 * maxEdge[v]);
                if (rho[v] > rhoMax) rhoMax = rho[v];
            }
            double[] rhoSorted = (double[])rho.Clone();
            Array.Sort(rhoSorted);
            double cell = Math.Max(rhoSorted[rhoSorted.Length / 2], 1e-9);
            var grid = new Dictionary<(long, long, long), List<int>>();
            (long, long, long) Cell(Vector3 p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell), (long)Math.Floor(p.Z / cell));
            for (int v = 0; v < nv; v++)
            {
                var c = Cell(positions[v]);
                if (!grid.TryGetValue(c, out List<int>? list)) grid[c] = list = new List<int>(8);
                list.Add(v);
            }

            double cosFeature = Math.Cos(featureAngleDeg * Math.PI / 180.0);
            var vertexSize = new double[nv];
            Array.Fill(vertexSize, hTarget);
            var neighbours = new List<int>(64);
            var sheets = new List<(Vector3 Sum, double Area)>(4);

            for (int v = 0; v < nv && elementsPerCircle > 0; v++)
            {
                // Group the incident facets into smooth sheets (largest facets first, so slivers join or are dropped).
                sheets.Clear();
                double totalArea = 0;
                List<int> inc = incident[v];
                inc.Sort((f1, f2) => faceArea[f2].CompareTo(faceArea[f1]));
                foreach (int f in inc)
                {
                    totalArea += faceArea[f];
                    if (faceArea[f] <= 0) continue;
                    int found = -1;
                    for (int s = 0; s < sheets.Count; s++)
                    {
                        Vector3 sn = Vector3.Normalize(sheets[s].Sum);
                        if (Vector3.Dot(sn, faceNormal[f]) > cosFeature) { found = s; break; }
                    }
                    if (found < 0) sheets.Add((faceNormal[f] * (float)faceArea[f], faceArea[f]));
                    else sheets[found] = (sheets[found].Sum + faceNormal[f] * (float)faceArea[f], sheets[found].Area + faceArea[f]);
                }
                if (totalArea <= 0) continue;

                // Candidate neighbours within rho.
                neighbours.Clear();
                Vector3 p0 = positions[v];
                double r2 = rho[v] * rho[v];
                int span = (int)Math.Ceiling(rho[v] / cell);
                var c0 = Cell(p0);
                for (long ix = c0.Item1 - span; ix <= c0.Item1 + span; ix++)
                    for (long iy = c0.Item2 - span; iy <= c0.Item2 + span; iy++)
                        for (long iz = c0.Item3 - span; iz <= c0.Item3 + span; iz++)
                        {
                            if (!grid.TryGetValue((ix, iy, iz), out List<int>? list)) continue;
                            foreach (int q in list)
                            {
                                if (q == v) continue;
                                if (Vector3.DistanceSquared(positions[q], p0) <= r2) neighbours.Add(q);
                            }
                        }

                foreach (var sheet in sheets)
                {
                    if (sheet.Area < MinSheetAreaShare * totalArea) continue;
                    Vector3 n = Vector3.Normalize(sheet.Sum);
                    double kappa = FitMaxCurvature(p0, n, neighbours, positions, vertexNormal, cosFeature);
                    if (kappa <= 0) continue;
                    double s = Math.Clamp(2.0 * Math.PI / kappa / elementsPerCircle, hMin, hTarget);
                    if (s < vertexSize[v]) vertexSize[v] = s;
                }
            }

            var flat = new int[3 * tris.Count];
            for (int i = 0; i < tris.Count; i++)
                for (int k = 0; k < 3; k++)
                    flat[3 * i + k] = triVerts[i][k];
            return new VertexField(positions.ToArray(), flat, vertexSize);
        }

        /// <summary>
        /// Least-squares quadric z = d x + e y + a x² + b xy + c y² in the tangent frame of <paramref name="n"/> through
        /// the neighbours on the same sheet; returns the larger absolute principal curvature (0 when under-determined).
        /// </summary>
        private static double FitMaxCurvature(
            Vector3 p0, Vector3 n, List<int> neighbours, List<Vector3> positions, Vector3[] vertexNormal, double cosFeature)
        {
            Vector3 helper = MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 e1 = Vector3.Normalize(Vector3.Cross(n, helper));
            Vector3 e2 = Vector3.Cross(n, e1);

            // Normal equations for the 5 unknowns (d, e, a, b, c).
            var ata = new double[5, 5];
            var atb = new double[5];
            int count = 0;
            double scale2 = 0;
            foreach (int q in neighbours)
            {
                if (Vector3.Dot(vertexNormal[q], n) <= cosFeature) continue;
                Vector3 w = positions[q] - p0;
                double x = Vector3.Dot(w, e1), y = Vector3.Dot(w, e2), z = Vector3.Dot(w, n);
                scale2 += x * x + y * y;
                count++;
            }
            if (count < 5) return 0;
            double L = Math.Sqrt(scale2 / count); // scale the coordinates for conditioning
            Span<double> row = stackalloc double[5];
            foreach (int q in neighbours)
            {
                if (Vector3.Dot(vertexNormal[q], n) <= cosFeature) continue;
                Vector3 w = positions[q] - p0;
                double x = Vector3.Dot(w, e1) / L, y = Vector3.Dot(w, e2) / L, z = Vector3.Dot(w, n) / L;
                row[0] = x; row[1] = y; row[2] = x * x; row[3] = x * y; row[4] = y * y;
                for (int i = 0; i < 5; i++)
                {
                    atb[i] += row[i] * z;
                    for (int j = 0; j < 5; j++) ata[i, j] += row[i] * row[j];
                }
            }
            if (!SolveSymmetric5(ata, atb, out double[] sol)) return 0;

            // Step 2: the quadric's linear terms give the tilt of the true tangent plane; correct the normal.
            Vector3 nc = Vector3.Normalize(n - (float)sol[0] * e1 - (float)sol[1] * e2);
            Vector3 helper2 = MathF.Abs(nc.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 f1 = Vector3.Normalize(Vector3.Cross(nc, helper2));
            Vector3 f2 = Vector3.Cross(nc, f1);

            // Step 3: exact normal curvature of the circle through p0 (tangent to the plane) and each neighbour,
            // kappa_q = 2 z / (x^2 + y^2 + z^2) (exact for points on a circle or sphere, unlike a parabola), then
            // Euler's formula kappa(u) = A ux^2 + 2 B ux uy + C uy^2 by least squares -> principal curvatures.
            double m11 = 0, m12 = 0, m13 = 0, m22 = 0, m23 = 0, m33 = 0, r1 = 0, r2 = 0, r3 = 0;
            int used = 0;
            foreach (int q in neighbours)
            {
                if (Vector3.Dot(vertexNormal[q], n) <= cosFeature) continue;
                Vector3 w = positions[q] - p0;
                double x = Vector3.Dot(w, f1), y = Vector3.Dot(w, f2), z = Vector3.Dot(w, nc);
                double t2 = x * x + y * y;
                if (t2 <= 1e-12 * L * L) continue;
                double kq = 2.0 * z / (t2 + z * z);
                double ux2 = x * x / t2, uxy = 2.0 * x * y / t2, uy2 = y * y / t2;
                m11 += ux2 * ux2; m12 += ux2 * uxy; m13 += ux2 * uy2;
                m22 += uxy * uxy; m23 += uxy * uy2; m33 += uy2 * uy2;
                r1 += ux2 * kq; r2 += uxy * kq; r3 += uy2 * kq;
                used++;
            }
            if (used < 3 || !Solve3(m11, m12, m13, m22, m23, m33, r1, r2, r3, out double A, out double B, out double C))
            {
                // Directions not diverse enough for Euler's formula: fall back to the quadric's Hessian.
                double a = sol[2] / L, b = sol[3] / L, c = sol[4] / L;
                return MaxAbsEigen(2 * a, b, 2 * c);
            }
            return MaxAbsEigen(A, B, C);
        }

        private static double MaxAbsEigen(double h11, double h12, double h22)
        {
            double mean = 0.5 * (h11 + h22);
            double disc = Math.Sqrt(Math.Max(0.25 * (h11 - h22) * (h11 - h22) + h12 * h12, 0));
            return Math.Max(Math.Abs(mean + disc), Math.Abs(mean - disc));
        }

        /// <summary>Solves the symmetric 3x3 system by Cramer's rule; false when (near) singular.</summary>
        private static bool Solve3(double a11, double a12, double a13, double a22, double a23, double a33,
            double b1, double b2, double b3, out double x1, out double x2, out double x3)
        {
            double det = a11 * (a22 * a33 - a23 * a23) - a12 * (a12 * a33 - a23 * a13) + a13 * (a12 * a23 - a22 * a13);
            double scale = Math.Max(Math.Max(Math.Abs(a11), Math.Abs(a22)), Math.Abs(a33));
            x1 = x2 = x3 = 0;
            if (scale <= 0 || Math.Abs(det) < 1e-9 * scale * scale * scale) return false;
            x1 = (b1 * (a22 * a33 - a23 * a23) - a12 * (b2 * a33 - a23 * b3) + a13 * (b2 * a23 - a22 * b3)) / det;
            x2 = (a11 * (b2 * a33 - a23 * b3) - b1 * (a12 * a33 - a23 * a13) + a13 * (a12 * b3 - b2 * a13)) / det;
            x3 = (a11 * (a22 * b3 - b2 * a23) - a12 * (a12 * b3 - b2 * a13) + b1 * (a12 * a23 - a22 * a13)) / det;
            return true;
        }

        /// <summary>Gaussian elimination with partial pivoting; false when the system is (near) singular.</summary>
        private static bool SolveSymmetric5(double[,] m, double[] rhs, out double[] x)
        {
            const int n = 5;
            var a = new double[n, n + 1];
            double maxDiag = 0;
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) a[i, j] = m[i, j];
                a[i, n] = rhs[i];
                maxDiag = Math.Max(maxDiag, Math.Abs(m[i, i]));
            }
            x = new double[n];
            if (maxDiag <= 0) return false;
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col])) piv = r;
                if (Math.Abs(a[piv, col]) < 1e-10 * maxDiag) return false;
                if (piv != col)
                    for (int j = 0; j <= n; j++) (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]);
                for (int r = col + 1; r < n; r++)
                {
                    double f = a[r, col] / a[col, col];
                    for (int j = col; j <= n; j++) a[r, j] -= f * a[col, j];
                }
            }
            for (int i = n - 1; i >= 0; i--)
            {
                double s = a[i, n];
                for (int j = i + 1; j < n; j++) s -= a[i, j] * x[j];
                x[i] = s / a[i, i];
            }
            return true;
        }

        /// <summary>Default Lipschitz gradation g of the combined size field: h may grow by at most g mm per mm.</summary>
        public const double DefaultGradation = 0.35;

        /// <summary>Default number of volume-grid cells along the largest bounding-box dimension.</summary>
        public const int DefaultVolumeGridCells = 64;

        /// <summary>
        /// WP 7.5-FEM.3B: combined, graded local size field
        /// h(x) = clamp(min(h_global, t(x) / n_t · s, 2π r(x) / N_c), h_min, h_global).
        /// <list type="number">
        /// <item>Per welded vertex: curvature size (<see cref="Compute"/>) and local thickness size from <paramref name="thickness"/>.</item>
        /// <item>Surface gradation: exact Lipschitz envelope h_v ≤ h_u + g · |p_v − p_u| over the surface edges (Dijkstra).</item>
        /// <item>Volume extension (optional): a regular grid (Gmsh <c>Structured</c> field) that keeps the thickness size over
        /// the whole wall (plateau of radius t/2 + one grid-cell diagonal around each thickness ray sample, so thin walls get
        /// n_t elements through their thickness and not only on their faces) and grows with g beyond it, so massive blocks
        /// return smoothly to h_global.</item>
        /// <item>Element estimate from the local field (surface-layer integral plus bulk at h_global) instead of the uniform V / h³.</item>
        /// </list>
        /// </summary>
        public static LocalSizeField ComputeLocal(IReadOnlyList<StlTriangle> tris, LocalThicknessField? thickness, LocalSizeFieldOptions options)
        {
            ArgumentNullException.ThrowIfNull(tris);
            ArgumentNullException.ThrowIfNull(options);
            double cap = options.GlobalMm;
            double hMin = Math.Min(options.MinMm, cap);
            double g = Math.Max(0.0, options.Gradation);
            double nT = Math.Max(1e-9, options.ThicknessElements);
            double s = options.ThicknessScale > 0 ? options.ThicknessScale : 1.0;
            if (tris.Count == 0 || !(cap > 0))
                return new LocalSizeField(new Result(Array.Empty<float[]>(), 0, cap), Array.Empty<Vector3>(), Array.Empty<double>(), null, 0, 0, cap, cap, hMin, 0, cap);

            VertexField core = ComputeVertexField(tris, cap, hMin, Math.Max(0, options.ElementsPerCircle));
            Vector3[] pos = core.Positions;
            int nv = pos.Length;
            var h = new double[nv];
            var tv = new double[nv];
            int thicknessRefined = 0, curvatureRefined = 0;
            for (int v = 0; v < nv; v++)
            {
                double hc = core.VertexSize[v];
                double t = thickness?.ThicknessAt(pos[v]) ?? double.NaN;
                tv[v] = t;
                double ht = t > 0 ? t / nT * s : double.PositiveInfinity;
                if (ht < 0.999 * cap) thicknessRefined++;
                if (hc < 0.999 * cap) curvatureRefined++;
                h[v] = Math.Clamp(Math.Min(cap, Math.Min(ht, hc)), hMin, cap);
            }

            // --- surface gradation (Dijkstra over unique edges) ---
            var adjStart = new int[nv + 1];
            var edges = new HashSet<(int, int)>();
            int nt = tris.Count;
            for (int i = 0; i < nt; i++)
                for (int k = 0; k < 3; k++)
                {
                    int a = core.TriVerts[3 * i + k], b = core.TriVerts[3 * i + (k + 1) % 3];
                    if (a == b) continue;
                    edges.Add(a < b ? (a, b) : (b, a));
                }
            foreach ((int a, int b) in edges) { adjStart[a + 1]++; adjStart[b + 1]++; }
            for (int v = 0; v < nv; v++) adjStart[v + 1] += adjStart[v];
            var adj = new int[adjStart[nv]];
            var fill = (int[])adjStart.Clone();
            foreach ((int a, int b) in edges) { adj[fill[a]++] = b; adj[fill[b]++] = a; }
            if (g > 0)
            {
                var pq = new PriorityQueue<int, (double, int)>();
                for (int v = 0; v < nv; v++)
                    if (h[v] < cap) pq.Enqueue(v, (h[v], v));
                while (pq.TryDequeue(out int u, out (double H, int) key))
                {
                    if (key.H > h[u]) continue;
                    for (int j = adjStart[u]; j < adjStart[u + 1]; j++)
                    {
                        int w = adj[j];
                        double cand = h[u] + g * Vector3.Distance(pos[u], pos[w]);
                        if (cand < h[w])
                        {
                            h[w] = Math.Max(cand, hMin);
                            pq.Enqueue(w, (h[w], w));
                        }
                    }
                }
            }

            var sizes = new float[nt][];
            int refined = 0;
            double minSize = cap;
            foreach (double x in h)
            {
                if (x < 0.999 * cap) refined++;
                if (x < minSize) minSize = x;
            }
            for (int i = 0; i < nt; i++)
                sizes[i] = new[] { (float)h[core.TriVerts[3 * i]], (float)h[core.TriVerts[3 * i + 1]], (float)h[core.TriVerts[3 * i + 2]] };

            // --- element estimate from the local field ---
            double volume = options.VolumeMm3;
            if (!(volume > 0))
            {
                double sv = 0;
                foreach (StlTriangle t in tris) sv += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C)) / 6.0;
                volume = Math.Abs(sv);
            }
            double sumE = 0, sumVol = 0, area = 0, areaOverH2 = 0;
            for (int i = 0; i < nt; i++)
            {
                StlTriangle t = tris[i];
                double a = 0.5 * Vector3.Cross(t.B - t.A, t.C - t.A).Length();
                if (!(a > 0)) continue;
                int i0 = core.TriVerts[3 * i], i1 = core.TriVerts[3 * i + 1], i2 = core.TriVerts[3 * i + 2];
                double hf = (h[i0] + h[i1] + h[i2]) / 3.0;
                area += a;
                areaOverH2 += a / (hf * hf);
                if (hf >= 0.999 * cap) continue;
                double tf = (tv[i0] + tv[i1] + tv[i2]) / 3.0;
                double half = tf > 0 ? 0.5 * tf : double.PositiveInfinity;
                double htf = tf > 0 ? tf / nT * s : double.PositiveInfinity;
                double e, d;
                if (htf < 0.999 * cap)
                {
                    d = half; // thin wall: the local size holds through the whole wall
                    e = d / (hf * hf * hf);
                }
                else if (g > 1e-9)
                {
                    d = Math.Min(half, (cap - hf) / g);
                    e = 0.5 / g * (1.0 / (hf * hf) - 1.0 / ((hf + g * d) * (hf + g * d)));
                }
                else
                {
                    d = Math.Min(half, cap);
                    e = d / (hf * hf * hf);
                }
                sumE += a * e;
                sumVol += a * d;
            }
            double layerScale = sumVol > volume && sumVol > 0 ? volume / sumVol : 1.0;
            double estimate = GmshFemMesher.ElementCountConstant * (sumE * layerScale + Math.Max(0.0, volume - sumVol) / (cap * cap * cap));
            long estimated = estimate >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(estimate);
            double effective = areaOverH2 > 0 ? Math.Sqrt(area / areaOverH2) : cap;

            VolumeSizeGrid? grid = null;
            if (options.BuildVolumeGrid && (refined > 0 || thicknessRefined > 0))
                grid = VolumeSizeGrid.Build(pos, h, thickness, cap, hMin, g, nT, s, options.VolumeGridCells);

            return new LocalSizeField(new Result(sizes, refined, minSize), pos, h, grid, thicknessRefined, curvatureRefined,
                minSize, cap, hMin, estimated, effective);
        }

        /// <summary>Writes the field as a Gmsh list-based view of scalar triangles (<c>ST(...){s1,s2,s3};</c>).</summary>
        public static void WritePos(string path, IReadOnlyList<StlTriangle> tris, Result field)
        {
            var inv = CultureInfo.InvariantCulture;
            using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
            sw.WriteLine("View \"fem_size\" {");
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                float[] s = field.VertexSizes[i];
                sw.WriteLine(string.Format(inv,
                    "ST({0:G9},{1:G9},{2:G9},{3:G9},{4:G9},{5:G9},{6:G9},{7:G9},{8:G9}){{{9:G6},{10:G6},{11:G6}}};",
                    t.A.X, t.A.Y, t.A.Z, t.B.X, t.B.Y, t.B.Z, t.C.X, t.C.Y, t.C.Z, s[0], s[1], s[2]));
            }
            sw.WriteLine("};");
        }
    }

    /// <summary>Inputs of <see cref="CurvatureSizeField.ComputeLocal"/> (WP 7.5-FEM.3B).</summary>
    public sealed record LocalSizeFieldOptions
    {
        /// <summary>h_global: upper bound of the field (Gmsh <c>CharacteristicLengthMax</c>).</summary>
        public double GlobalMm { get; init; }

        /// <summary>h_min: lower bound of the field (Gmsh <c>CharacteristicLengthMin</c>).</summary>
        public double MinMm { get; init; }

        /// <summary>N_c: curvature elements per full circle (0 = no curvature refinement).</summary>
        public int ElementsPerCircle { get; init; }

        /// <summary>n_t: elements through the local wall thickness.</summary>
        public double ThicknessElements { get; init; } = 3.0;

        /// <summary>Scale s of the thickness size t(x) / n_t · s (refinement, h/1.5 convergence mesh, budget scaling, retry ladder).</summary>
        public double ThicknessScale { get; init; } = 1.0;

        /// <summary>Lipschitz gradation g (mm per mm).</summary>
        public double Gradation { get; init; } = CurvatureSizeField.DefaultGradation;

        /// <summary>Whether the volumetric grid extension is built (needed for Gmsh; not for estimates and remesh targets).</summary>
        public bool BuildVolumeGrid { get; init; } = true;

        /// <summary>Enclosed volume used by the element estimate (computed from the STL when 0).</summary>
        public double VolumeMm3 { get; init; }

        /// <summary>Grid cells along the largest bounding-box dimension of the volume extension.</summary>
        public int VolumeGridCells { get; init; } = CurvatureSizeField.DefaultVolumeGridCells;
    }

    /// <summary>Result of <see cref="CurvatureSizeField.ComputeLocal"/>: graded surface field, optional volume grid and estimate.</summary>
    public sealed class LocalSizeField
    {
        private PointLocator? _locator;

        internal LocalSizeField(CurvatureSizeField.Result surface, Vector3[] vertices, double[] vertexSize, VolumeSizeGrid? volume,
            int thicknessRefined, int curvatureRefined, double minSize, double globalMm, double minBoundMm, long estimatedElements, double effectiveSurfaceSize)
        {
            Surface = surface;
            Vertices = vertices;
            VertexSizeMm = vertexSize;
            Volume = volume;
            ThicknessRefinedVertexCount = thicknessRefined;
            CurvatureRefinedVertexCount = curvatureRefined;
            MinSizeMm = minSize;
            GlobalMm = globalMm;
            MinBoundMm = minBoundMm;
            EstimatedElements = estimatedElements;
            EffectiveSurfaceSizeMm = effectiveSurfaceSize;
        }

        /// <summary>Per-triangle corner sizes for <see cref="CurvatureSizeField.WritePos"/>.</summary>
        public CurvatureSizeField.Result Surface { get; }

        public IReadOnlyList<Vector3> Vertices { get; }

        /// <summary>Graded size per welded vertex (mm).</summary>
        public IReadOnlyList<double> VertexSizeMm { get; }

        /// <summary>Volumetric extension (Gmsh <c>Structured</c> field), or null.</summary>
        public VolumeSizeGrid? Volume { get; }

        public int RefinedVertexCount => Surface.RefinedVertexCount;
        public int ThicknessRefinedVertexCount { get; }
        public int CurvatureRefinedVertexCount { get; }
        public double MinSizeMm { get; }
        public double GlobalMm { get; }
        public double MinBoundMm { get; }

        /// <summary>Element estimate from the local field (surface-layer integral + bulk at h_global).</summary>
        public long EstimatedElements { get; }

        /// <summary>Area-weighted effective surface size sqrt(A / Σ A_f / h_f²) (mm).</summary>
        public double EffectiveSurfaceSizeMm { get; }

        /// <summary>True when any part of the field is below h_global.</summary>
        public bool IsRefined => RefinedVertexCount > 0 || (Volume?.HasRefinement ?? false);

        /// <summary>Size of the welded vertex nearest to <paramref name="p"/>.</summary>
        public double SizeAt(Vector3 p)
        {
            if (Vertices.Count == 0) return GlobalMm;
            _locator ??= new PointLocator(Vertices);
            return VertexSizeMm[_locator.Nearest(p)];
        }
    }

    /// <summary>
    /// Regular grid of element sizes (WP 7.5-FEM.3B), written for Gmsh's <c>Structured</c> field (text format:
    /// origin, spacing, node counts, then values with z fastest, x slowest; trilinear interpolation in Gmsh).
    /// </summary>
    public sealed class VolumeSizeGrid
    {
        private VolumeSizeGrid(Vector3 origin, double cell, int nx, int ny, int nz, float[] values, double outside)
        {
            Origin = origin;
            CellMm = cell;
            Nx = nx; Ny = ny; Nz = nz;
            Values = values;
            OutsideValueMm = outside;
            foreach (float v in values)
                if (v < 0.999 * outside) RefinedNodeCount++;
        }

        public Vector3 Origin { get; }
        public double CellMm { get; }
        public int Nx { get; }
        public int Ny { get; }
        public int Nz { get; }

        /// <summary>Node values, index (i · Ny + j) · Nz + k.</summary>
        public float[] Values { get; }

        /// <summary>Value outside the grid (h_global).</summary>
        public double OutsideValueMm { get; }

        public int RefinedNodeCount { get; }
        public bool HasRefinement => RefinedNodeCount > 0;

        /// <summary>Trilinear value at <paramref name="p"/> (same interpolation as Gmsh).</summary>
        public double ValueAt(Vector3 p)
        {
            double fx = (p.X - Origin.X) / CellMm, fy = (p.Y - Origin.Y) / CellMm, fz = (p.Z - Origin.Z) / CellMm;
            if (fx < 0 || fy < 0 || fz < 0 || fx > Nx - 1 || fy > Ny - 1 || fz > Nz - 1) return OutsideValueMm;
            int i = Math.Min((int)fx, Nx - 2), j = Math.Min((int)fy, Ny - 2), k = Math.Min((int)fz, Nz - 2);
            double u = fx - i, v = fy - j, w = fz - k;
            double V(int a, int b, int c) => Values[((i + a) * Ny + j + b) * Nz + k + c];
            return (1 - u) * ((1 - v) * ((1 - w) * V(0, 0, 0) + w * V(0, 0, 1)) + v * ((1 - w) * V(0, 1, 0) + w * V(0, 1, 1)))
                 + u * ((1 - v) * ((1 - w) * V(1, 0, 0) + w * V(1, 0, 1)) + v * ((1 - w) * V(1, 1, 0) + w * V(1, 1, 1)));
        }

        /// <summary>Writes the Gmsh <c>Structured</c> field file (TextFormat = 1).</summary>
        public void WriteStructured(string path)
        {
            var inv = CultureInfo.InvariantCulture;
            using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
            sw.WriteLine(string.Format(inv, "{0:G9} {1:G9} {2:G9}", Origin.X, Origin.Y, Origin.Z));
            sw.WriteLine(string.Format(inv, "{0:G9} {0:G9} {0:G9}", CellMm));
            sw.WriteLine(string.Format(inv, "{0} {1} {2}", Nx, Ny, Nz));
            var sb = new StringBuilder(Nz * 10);
            for (int i = 0; i < Nx; i++)
                for (int j = 0; j < Ny; j++)
                {
                    sb.Clear();
                    int o = (i * Ny + j) * Nz;
                    for (int k = 0; k < Nz; k++)
                    {
                        if (k > 0) sb.Append(' ');
                        sb.Append(Values[o + k].ToString("G6", inv));
                    }
                    sw.WriteLine(sb.ToString());
                }
        }

        /// <summary>
        /// WP 7.5-FEM.4: grid over the box [<paramref name="min"/>, <paramref name="max"/>] (one cell margin, same layout as
        /// <see cref="Build"/>) whose node values come from <paramref name="valueAt"/>, clamped to [<paramref name="hMin"/>, <paramref name="outside"/>].
        /// </summary>
        internal static VolumeSizeGrid FromFunction(Vector3 min, Vector3 max, int cells, double hMin, double outside, Func<Vector3, double> valueAt)
        {
            ArgumentNullException.ThrowIfNull(valueAt);
            Vector3 size = Vector3.Max(max - min, new Vector3(1e-6f));
            double longest = Math.Max(size.X, Math.Max(size.Y, size.Z));
            double cell = longest / Math.Max(4, cells);
            Vector3 origin = min - new Vector3((float)cell);
            int nx = (int)Math.Ceiling(size.X / cell) + 3;
            int ny = (int)Math.Ceiling(size.Y / cell) + 3;
            int nz = (int)Math.Ceiling(size.Z / cell) + 3;
            var val = new float[nx * ny * nz];
            double lo = Math.Min(hMin, outside);
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        var p = new Vector3((float)(origin.X + i * cell), (float)(origin.Y + j * cell), (float)(origin.Z + k * cell));
                        double v = valueAt(p);
                        val[(i * ny + j) * nz + k] = (float)Math.Clamp(double.IsFinite(v) ? v : outside, lo, outside);
                    }
            return new VolumeSizeGrid(origin, cell, nx, ny, nz, val, outside);
        }

        internal static VolumeSizeGrid Build(Vector3[] vertices, double[] vertexSize, LocalThicknessField? thickness,
            double cap, double hMin, double g, double nT, double scale, int cells)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (Vector3 p in vertices) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            Vector3 size = Vector3.Max(max - min, new Vector3(1e-6f));
            double longest = Math.Max(size.X, Math.Max(size.Y, size.Z));
            double cell = longest / Math.Max(4, cells);
            Vector3 origin = min - new Vector3((float)cell);
            int nx = (int)Math.Ceiling(size.X / cell) + 3;
            int ny = (int)Math.Ceiling(size.Y / cell) + 3;
            int nz = (int)Math.Ceiling(size.Z / cell) + 3;
            var val = new float[nx * ny * nz];
            Array.Fill(val, (float)cap);
            double diagCell = cell * Math.Sqrt(3.0);

            void Seed(Vector3 p, double radius, double h0, double slope, double plateau)
            {
                int i0 = Math.Max(0, (int)Math.Floor((p.X - radius - origin.X) / cell));
                int i1 = Math.Min(nx - 1, (int)Math.Ceiling((p.X + radius - origin.X) / cell));
                int j0 = Math.Max(0, (int)Math.Floor((p.Y - radius - origin.Y) / cell));
                int j1 = Math.Min(ny - 1, (int)Math.Ceiling((p.Y + radius - origin.Y) / cell));
                int k0 = Math.Max(0, (int)Math.Floor((p.Z - radius - origin.Z) / cell));
                int k1 = Math.Min(nz - 1, (int)Math.Ceiling((p.Z + radius - origin.Z) / cell));
                double r2 = radius * radius;
                for (int i = i0; i <= i1; i++)
                {
                    double dx = origin.X + i * cell - p.X;
                    for (int j = j0; j <= j1; j++)
                    {
                        double dy = origin.Y + j * cell - p.Y;
                        int row = (i * ny + j) * nz;
                        for (int k = k0; k <= k1; k++)
                        {
                            double dz = origin.Z + k * cell - p.Z;
                            double d2 = dx * dx + dy * dy + dz * dz;
                            if (d2 > r2) continue;
                            double hv = h0 + slope * Math.Max(0.0, Math.Sqrt(d2) - plateau);
                            if (hv < val[row + k]) val[row + k] = (float)hv;
                        }
                    }
                }
            }

            // 1) Thickness plateau: the whole wall (t/2 from each face) plus one cell diagonal keeps t/n_t.
            if (thickness != null)
            {
                foreach (ThicknessSample smp in thickness.Samples)
                {
                    double hs = Math.Clamp(smp.ThicknessMm / nT * scale, hMin, cap);
                    if (hs >= 0.999 * cap) continue;
                    double plateau = 0.5 * smp.ThicknessMm + diagCell;
                    Seed(smp.Position, plateau, hs, 0.0, plateau);
                }
            }

            // 2) Graded surface sizes (curvature and gradation) around every refined vertex.
            for (int v = 0; v < vertices.Length; v++)
                if (vertexSize[v] < 0.999 * cap)
                    Seed(vertices[v], diagCell + cell, vertexSize[v], g, 0.0);

            // 3) Lipschitz propagation on the grid (two forward/backward chamfer sweeps over the 26-neighbourhood).
            if (g > 0)
            {
                var offsets = new List<(int Di, int Dj, int Dk, float W)>();
                for (int di = -1; di <= 1; di++)
                    for (int dj = -1; dj <= 1; dj++)
                        for (int dk = -1; dk <= 1; dk++)
                        {
                            if (di == 0 && dj == 0 && dk == 0) continue;
                            bool earlier = di < 0 || (di == 0 && (dj < 0 || (dj == 0 && dk < 0)));
                            if (earlier)
                                offsets.Add((di, dj, dk, (float)(g * cell * Math.Sqrt(di * di + dj * dj + dk * dk))));
                        }
                for (int round = 0; round < 2; round++)
                {
                    for (int i = 0; i < nx; i++)
                        for (int j = 0; j < ny; j++)
                            for (int k = 0; k < nz; k++)
                                Relax(i, j, k, +1);
                    for (int i = nx - 1; i >= 0; i--)
                        for (int j = ny - 1; j >= 0; j--)
                            for (int k = nz - 1; k >= 0; k--)
                                Relax(i, j, k, -1);
                }

                void Relax(int i, int j, int k, int dir)
                {
                    int idx = (i * ny + j) * nz + k;
                    float best = val[idx];
                    foreach ((int di, int dj, int dk, float w) in offsets)
                    {
                        int a = i + dir * di, b = j + dir * dj, c = k + dir * dk;
                        if (a < 0 || b < 0 || c < 0 || a >= nx || b >= ny || c >= nz) continue;
                        float cand = val[(a * ny + b) * nz + c] + w;
                        if (cand < best) best = cand;
                    }
                    val[idx] = best;
                }
            }

            // 4) Smooth outward extrapolation: every node (also just outside a thin part) is bounded by the nearest surface
            //    vertex, min(h_global, h_nearest + g · dist), so no coarse h_global step leaks into thin walls.
            //    Thickness ray samples (spacing <= one cell even on coarse CAD facets) densify the surface point set.
            var points = new List<Vector3>(vertices);
            var pointSize = new List<double>(vertexSize);
            if (thickness != null)
                foreach (ThicknessSample smp in thickness.Samples)
                {
                    points.Add(smp.Position);
                    pointSize.Add(Math.Clamp(smp.ThicknessMm / nT * scale, hMin, cap));
                }
            var locator = new PointLocator(points);
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        var p = new Vector3((float)(origin.X + i * cell), (float)(origin.Y + j * cell), (float)(origin.Z + k * cell));
                        int v = locator.Nearest(p);
                        if (v < 0) continue;
                        double hv = pointSize[v] + g * Vector3.Distance(p, points[v]);
                        int idx = (i * ny + j) * nz + k;
                        if (hv < val[idx]) val[idx] = (float)hv;
                    }

            for (int n = 0; n < val.Length; n++)
                val[n] = (float)Math.Clamp(val[n], hMin, cap);
            return new VolumeSizeGrid(origin, cell, nx, ny, nz, val, cap);
        }
    }
}
