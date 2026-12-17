using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Su2;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 5.1 (WP8 finding): the FEM curvature size field must follow the geometric curvature of the surface,
    /// not the facet-normal noise of marching-cubes (PicoGK) triangulations.
    /// </summary>
    public class CurvatureSizeFieldTests
    {
        private static List<StlTriangle> Cylinder(float r, float length, int nCirc, int nAx)
        {
            var tris = new List<StlTriangle>();
            Vector3 P(int i, int j) => new(r * MathF.Cos(2f * MathF.PI * i / nCirc), r * MathF.Sin(2f * MathF.PI * i / nCirc), length * j / nAx);
            for (int i = 0; i < nCirc; i++)
                for (int j = 0; j < nAx; j++)
                {
                    tris.Add(new StlTriangle(P(i, j), P(i + 1, j), P(i + 1, j + 1)));
                    tris.Add(new StlTriangle(P(i, j), P(i + 1, j + 1), P(i, j + 1)));
                }
            var c0 = new Vector3(0, 0, 0);
            var c1 = new Vector3(0, 0, length);
            for (int i = 0; i < nCirc; i++)
            {
                tris.Add(new StlTriangle(c0, P(i + 1, 0), P(i, 0)));
                tris.Add(new StlTriangle(c1, P(i, nAx), P(i + 1, nAx)));
            }
            return tris;
        }

        /// <summary>Icosphere whose every facet is split around a point next to one edge: one sliver per facet, all vertices on the sphere.</summary>
        private static List<StlTriangle> SliverSphere(float radius, int subdivisions)
        {
            float t = (1f + MathF.Sqrt(5f)) / 2f;
            var v = new List<Vector3>
            {
                new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0),
                new(0, -1, t), new(0, 1, t), new(0, -1, -t), new(0, 1, -t),
                new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1)
            };
            for (int i = 0; i < v.Count; i++) v[i] = Vector3.Normalize(v[i]);
            var f = new List<(int, int, int)>
            {
                (0, 11, 5), (0, 5, 1), (0, 1, 7), (0, 7, 10), (0, 10, 11), (1, 5, 9), (5, 11, 4), (11, 10, 2), (10, 7, 6), (7, 1, 8),
                (3, 9, 4), (3, 4, 2), (3, 2, 6), (3, 6, 8), (3, 8, 9), (4, 9, 5), (2, 4, 11), (6, 2, 10), (8, 6, 7), (9, 8, 1)
            };
            for (int s = 0; s < subdivisions; s++)
            {
                var mid = new Dictionary<(int, int), int>();
                int Mid(int a, int b)
                {
                    var k = a < b ? (a, b) : (b, a);
                    if (!mid.TryGetValue(k, out int id)) { id = v.Count; v.Add(Vector3.Normalize(v[a] + v[b])); mid[k] = id; }
                    return id;
                }
                var nf = new List<(int, int, int)>();
                foreach (var (a, b, c) in f)
                {
                    int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                    nf.Add((a, ab, ca)); nf.Add((b, bc, ab)); nf.Add((c, ca, bc)); nf.Add((ab, bc, ca));
                }
                f = nf;
            }
            var tris = new List<StlTriangle>();
            foreach (var (a, b, c) in f)
            {
                Vector3 A = v[a] * radius, B = v[b] * radius, C = v[c] * radius;
                // interior point very close to edge AB, projected onto the sphere -> (A, B, P) is a sliver
                Vector3 p = Vector3.Normalize(0.49f * A + 0.49f * B + 0.02f * C) * radius;
                tris.Add(new StlTriangle(A, B, p));
                tris.Add(new StlTriangle(B, C, p));
                tris.Add(new StlTriangle(C, A, p));
            }
            return tris;
        }

        [Fact]
        public void Cylinder_Side_Gets_Two_Pi_R_Over_N_And_Flat_Caps_Stay_At_The_Target_Size()
        {
            const float r = 5f;
            List<StlTriangle> tris = Cylinder(r, 20f, nCirc: 48, nAx: 10);
            CurvatureSizeField.Result field = CurvatureSizeField.Compute(tris, hTarget: 2.0, hMin: 0.25, elementsPerCircle: 48);

            double expected = 2.0 * Math.PI * r / 48; // 0.654 mm
            // vertices strictly inside the side (not on the cap rims): all three sizes of side facets in the middle third
            var mid = tris.Select((t, i) => (t, i))
                .Where(x => MathF.Abs(x.t.A.Z - 10f) < 3f && MathF.Abs(x.t.B.Z - 10f) < 3f && MathF.Abs(x.t.C.Z - 10f) < 3f
                            && MathF.Abs(new Vector2(x.t.A.X, x.t.A.Y).Length() - r) < 1e-3f)
                .SelectMany(x => field.VertexSizes[x.i]).ToList();
            Assert.NotEmpty(mid);
            Assert.All(mid, s => Assert.InRange(s, 0.97 * expected, 1.05 * expected));

            // cap centres are flat
            int capCentreTri = tris.FindIndex(t => t.A == new Vector3(0, 0, 0));
            Assert.Equal(2.0, field.VertexSizes[capCentreTri][0], 6);
        }

        [Fact]
        public void Sliver_Triangulation_Of_A_Sphere_Is_Sized_By_Its_Radius_Not_By_Facet_Noise()
        {
            const float radius = 10f;
            List<StlTriangle> tris = SliverSphere(radius, subdivisions: 4); // 5120 facets -> 15360 incl. slivers
            CurvatureSizeField.Result field = CurvatureSizeField.Compute(tris, hTarget: 5.0, hMin: 0.5, elementsPerCircle: 24);

            double expected = 2.0 * Math.PI * radius / 24; // 2.618 mm
            Assert.InRange(field.MinSizeMm, 0.93 * expected, 1.0 * expected);
            foreach (float[] s in field.VertexSizes)
                foreach (float x in s)
                    Assert.InRange(x, 0.93 * expected, 1.01 * expected);
        }

        [Fact]
        public void Flat_Thin_Plate_And_Sharp_Box_Edges_Are_Not_Curvature()
        {
            // 20 x 20 x 1 mm plate: the opposite face is 1 mm away but has the opposite normal.
            IReadOnlyList<StlTriangle> plate = TunnelGeometry.CreateBox(new Vector3(20f, 20f, 1f), Vector3.Zero);
            CurvatureSizeField.Result p = CurvatureSizeField.Compute(plate, hTarget: 2.0, hMin: 0.5, elementsPerCircle: 48);
            Assert.Equal(0, p.RefinedVertexCount);

            IReadOnlyList<StlTriangle> box = TunnelGeometry.CreateBox(new Vector3(10f, 6f, 4f), Vector3.Zero);
            CurvatureSizeField.Result b = CurvatureSizeField.Compute(box, hTarget: 1.0, hMin: 0.25, elementsPerCircle: 48);
            Assert.Equal(0, b.RefinedVertexCount);
        }
    }
}
