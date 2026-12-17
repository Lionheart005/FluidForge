using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Verification
{
    /// <summary>
    /// Closed, outward-oriented STL builders for the FEM verification benchmarks (prisms extruded from simple
    /// polygons, triangulated by ear clipping).
    /// </summary>
    public static class BenchmarkGeometry
    {
        public static List<StlTriangle> Box(double x0, double x1, double y0, double y1, double z0, double z1)
            => Extrude(new List<Vector2>
            {
                new((float)x0, (float)y0), new((float)x1, (float)y0), new((float)x1, (float)y1), new((float)x0, (float)y1)
            }, z0, z1);

        /// <summary>Quarter annulus between radii <paramref name="ri"/> and <paramref name="ro"/> in the first quadrant, extruded in z.</summary>
        public static List<StlTriangle> QuarterAnnulus(double ri, double ro, double z0, double z1, int segments)
            => QuarterEllipticAnnulus(ri, ri, ro, ro, z0, z1, segments);

        /// <summary>
        /// First-quadrant region between the ellipses (x/ai)²+(y/bi)²=1 and (x/ao)²+(y/bo)²=1, extruded in z
        /// (NAFEMS LE1 / LE10 geometry).
        /// </summary>
        public static List<StlTriangle> QuarterEllipticAnnulus(double ai, double bi, double ao, double bo, double z0, double z1, int segments)
        {
            var poly = new List<Vector2>();
            // inner ellipse from (ai,0) to (0,bi) is traversed backwards so the outline is counter-clockwise
            for (int i = 0; i <= segments; i++)
            {
                double t = 0.5 * Math.PI * i / segments;
                poly.Add(new Vector2((float)(ao * Math.Cos(t)), (float)(bo * Math.Sin(t))));
            }
            for (int i = segments; i >= 0; i--)
            {
                double t = 0.5 * Math.PI * i / segments;
                poly.Add(new Vector2((float)(ai * Math.Cos(t)), (float)(bi * Math.Sin(t))));
            }
            return Extrude(SnapAxes(poly), z0, z1);
        }

        /// <summary>Quarter of a rectangular plate [0,a]×[0,b] with a central hole of radius r (hole centre at the origin).</summary>
        /// <remarks>
        /// Structured, well-shaped triangulation (a fan or ear-clipped polygon of a small hole in a long plate gives
        /// triangles with aspect ratios > 1000, on which Gmsh cannot build a valid surface parametrization): every hole
        /// point j is mapped to a point on the outer boundary (x = a, then y = b; the corner (a, b) is a node) and the
        /// rays are divided geometrically from the arc chord outward; the walls get as many z layers as needed for
        /// near-square facets on the hole.
        /// </remarks>
        public static List<StlTriangle> QuarterPlateWithHole(double a, double b, double r, double z0, double z1, int holeSegments)
        {
            int n = Math.Max(4, holeSegments);
            double chord = 2 * r * Math.Sin(0.25 * Math.PI / n);
            int jc = Math.Clamp((int)Math.Round(n * b / (a + b)), 1, n - 1);

            var hole = new Vector2[n + 1];
            var outer = new Vector2[n + 1];
            double minRay = double.MaxValue;
            for (int j = 0; j <= n; j++)
            {
                double t = 0.5 * Math.PI * j / n;
                hole[j] = new Vector2((float)(r * Math.Cos(t)), (float)(r * Math.Sin(t)));
                outer[j] = j <= jc
                    ? new Vector2((float)a, (float)(b * j / jc))
                    : new Vector2((float)(a - a * (j - jc) / (n - jc)), (float)b);
                minRay = Math.Min(minRay, Vector2.Distance(hole[j], outer[j]));
            }
            // Geometric radial stations s_0 = 0 .. s_M = 1 with growth q ~ 1 + dtheta (polar-like cells near the hole)
            double q = 1.0 + 0.5 * Math.PI / n;
            int m = Math.Max(2, (int)Math.Ceiling(Math.Log(1.0 + (q - 1.0) * minRay / chord) / Math.Log(q)));
            var sk = new double[m + 1];
            for (int k = 0; k <= m; k++) sk[k] = (Math.Pow(q, k) - 1.0) / (Math.Pow(q, m) - 1.0);

            Vector2 P(int j, int k) => hole[j] + (float)sk[k] * (outer[j] - hole[j]);

            float zb = (float)z0, zt = (float)z1;
            // near-square facets on the hole wall, capped so the long outer/symmetry walls keep aspect ratios <~ 25
            int layers = Math.Clamp((int)Math.Ceiling((z1 - z0) / chord), 1, 16);
            var zs = Enumerable.Range(0, layers + 1).Select(l => (float)(z0 + (z1 - z0) * l / layers)).ToArray();
            var tris = new List<StlTriangle>();

            void Face(Vector2 p0, Vector2 p1, Vector2 p2, float z, bool up)
            {
                float cross = (p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X);
                if ((cross > 0) != up) (p1, p2) = (p2, p1);
                tris.Add(new StlTriangle(new Vector3(p0, z), new Vector3(p1, z), new Vector3(p2, z)));
            }

            for (int j = 0; j < n; j++)
            {
                for (int k = 0; k < m; k++)
                {
                    Vector2 p00 = P(j, k), p10 = P(j + 1, k), p01 = P(j, k + 1), p11 = P(j + 1, k + 1);
                    bool diagA = Vector2.DistanceSquared(p00, p11) <= Vector2.DistanceSquared(p10, p01);
                    foreach (float z in new[] { zb, zt })
                    {
                        bool up = z == zt;
                        if (diagA) { Face(p00, p10, p11, z, up); Face(p00, p11, p01, z, up); }
                        else { Face(p00, p10, p01, z, up); Face(p10, p11, p01, z, up); }
                    }
                }
            }

            // Walls: boundary polylines with an interior reference point per segment for the outward orientation
            void Wall(Vector2 q0, Vector2 q1, Vector2 interior)
            {
                Vector2 mid = 0.5f * (q0 + q1);
                Vector2 seg = q1 - q0;
                var nrm = new Vector2(seg.Y, -seg.X);
                if (Vector2.Dot(nrm, mid - interior) < 0) nrm = -nrm;
                var n3 = new Vector3(nrm, 0f);
                for (int l = 0; l < layers; l++)
                {
                    var a0 = new Vector3(q0, zs[l]); var a1 = new Vector3(q1, zs[l]);
                    var b0 = new Vector3(q0, zs[l + 1]); var b1 = new Vector3(q1, zs[l + 1]);
                    foreach ((Vector3 x, Vector3 y, Vector3 w) in new[] { (a0, a1, b1), (a0, b1, b0) })
                    {
                        bool ok = Vector3.Dot(Vector3.Cross(y - x, w - x), n3) > 0;
                        tris.Add(ok ? new StlTriangle(x, y, w) : new StlTriangle(x, w, y));
                    }
                }
            }

            for (int j = 0; j < n; j++)
            {
                Wall(hole[j], hole[j + 1], P(j, 1));            // hole wall
                Wall(P(j, m), P(j + 1, m), P(j, m - 1));        // outer boundary (x = a, y = b)
            }
            for (int k = 0; k < m; k++)
            {
                Wall(P(0, k), P(0, k + 1), P(1, k));            // symmetry y = 0
                Wall(P(n, k), P(n, k + 1), P(n - 1, k));        // symmetry x = 0
            }
            return tris;
        }

        /// <summary>
        /// L-bracket outline with legs of length <paramref name="leg"/> and width <paramref name="width"/>; the re-entrant
        /// corner at (width, width) is sharp (<paramref name="filletRadius"/> = 0) or filleted.
        /// </summary>
        public static List<StlTriangle> LBracket(double leg, double width, double filletRadius, double z0, double z1, int filletSegments = 16)
        {
            float L = (float)leg, w = (float)width, r = (float)filletRadius;
            var poly = new List<Vector2> { new(0f, 0f), new(L, 0f), new(L, w) };
            if (r <= 0f)
            {
                poly.Add(new Vector2(w, w));
            }
            else
            {
                // arc centred at (w + r, w + r) from (w + r, w) to (w, w + r), concave side facing the corner
                for (int i = 0; i <= filletSegments; i++)
                {
                    double t = -0.5 * Math.PI - 0.5 * Math.PI * i / filletSegments;
                    poly.Add(new Vector2((float)(w + r + r * Math.Cos(t)), (float)(w + r + r * Math.Sin(t))));
                }
            }
            poly.Add(new Vector2(w, L));
            poly.Add(new Vector2(0f, L));
            return Extrude(poly, z0, z1);
        }

        public static List<StlTriangle> Scale(IEnumerable<StlTriangle> tris, float s)
            => tris.Select(t => new StlTriangle(t.A * s, t.B * s, t.C * s)).ToList();

        private static List<Vector2> SnapAxes(List<Vector2> poly)
        {
            // Remove duplicate consecutive points (the two ellipses meet the axes at distinct points, so none expected)
            var outPoly = new List<Vector2>();
            foreach (Vector2 p in poly)
            {
                if (outPoly.Count == 0 || Vector2.DistanceSquared(outPoly[^1], p) > 1e-12f)
                    outPoly.Add(p);
            }
            return outPoly;
        }

        /// <summary>Extrudes a simple counter-clockwise polygon from z0 to z1 into a closed, outward-oriented solid.</summary>
        public static List<StlTriangle> Extrude(IReadOnlyList<Vector2> polygon, double z0, double z1)
        {
            List<Vector2> poly = polygon.ToList();
            if (SignedArea(poly) < 0) poly.Reverse();
            float zb = (float)z0, zt = (float)z1;
            var tris = new List<StlTriangle>();

            foreach ((int a, int b, int c) in EarClip(poly))
            {
                Vector2 pa = poly[a], pb = poly[b], pc = poly[c];
                tris.Add(new StlTriangle(new Vector3(pa, zt), new Vector3(pb, zt), new Vector3(pc, zt)));      // top, +z
                tris.Add(new StlTriangle(new Vector3(pa, zb), new Vector3(pc, zb), new Vector3(pb, zb)));      // bottom, -z
            }

            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 p = poly[i], q = poly[(i + 1) % poly.Count];
                var pb = new Vector3(p, zb); var qb = new Vector3(q, zb);
                var pt = new Vector3(p, zt); var qt = new Vector3(q, zt);
                tris.Add(new StlTriangle(pb, qb, qt));
                tris.Add(new StlTriangle(pb, qt, pt));
            }
            return tris;
        }

        private static double SignedArea(IReadOnlyList<Vector2> p)
        {
            double a = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Vector2 u = p[i], v = p[(i + 1) % p.Count];
                a += (double)u.X * v.Y - (double)v.X * u.Y;
            }
            return 0.5 * a;
        }

        private static IEnumerable<(int, int, int)> EarClip(List<Vector2> poly)
        {
            var idx = Enumerable.Range(0, poly.Count).ToList();
            int guard = 0;
            while (idx.Count > 3 && guard++ < 100000)
            {
                bool clipped = false;
                for (int k = 0; k < idx.Count; k++)
                {
                    int ia = idx[(k + idx.Count - 1) % idx.Count], ib = idx[k], ic = idx[(k + 1) % idx.Count];
                    Vector2 a = poly[ia], b = poly[ib], c = poly[ic];
                    double cross = (double)(b.X - a.X) * (c.Y - a.Y) - (double)(b.Y - a.Y) * (c.X - a.X);
                    if (cross <= 1e-12) continue; // reflex or degenerate
                    bool contains = false;
                    foreach (int j in idx)
                    {
                        if (j == ia || j == ib || j == ic) continue;
                        if (PointInTriangle(poly[j], a, b, c)) { contains = true; break; }
                    }
                    if (contains) continue;
                    yield return (ia, ib, ic);
                    idx.RemoveAt(k);
                    clipped = true;
                    break;
                }
                if (!clipped) throw new InvalidOperationException("Ear clipping failed: polygon is not simple.");
            }
            if (idx.Count == 3) yield return (idx[0], idx[1], idx[2]);
        }

        private static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            double d1 = Sign(p, a, b), d2 = Sign(p, b, c), d3 = Sign(p, c, a);
            bool neg = d1 < -1e-12 || d2 < -1e-12 || d3 < -1e-12;
            bool pos = d1 > 1e-12 || d2 > 1e-12 || d3 > 1e-12;
            return !(neg && pos);
        }

        private static double Sign(Vector2 p1, Vector2 p2, Vector2 p3)
            => (double)(p1.X - p3.X) * (p2.Y - p3.Y) - (double)(p2.X - p3.X) * (p1.Y - p3.Y);
    }
}
