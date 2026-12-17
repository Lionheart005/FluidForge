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
            var sizes = new float[tris.Count][];
            for (int i = 0; i < tris.Count; i++)
                sizes[i] = new[] { (float)hTarget, (float)hTarget, (float)hTarget };
            if (elementsPerCircle <= 0 || tris.Count == 0)
                return new Result(sizes, 0, hTarget);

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

            for (int v = 0; v < nv; v++)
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

            int refined = 0;
            double minSize = hTarget;
            foreach (double s in vertexSize)
            {
                if (s < 0.999 * hTarget) refined++;
                if (s < minSize) minSize = s;
            }
            for (int i = 0; i < tris.Count; i++)
                for (int k = 0; k < 3; k++)
                    sizes[i][k] = (float)vertexSize[triVerts[i][k]];

            return new Result(sizes, refined, minSize);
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
}
