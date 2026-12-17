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
    /// probe, Gmsh 4.11). This field instead estimates the local radius at every smooth STL edge from the dihedral angle
    /// θ between the two facets and the distance d of their centroids (r ≈ d / θ), and prescribes
    /// h(r) = 2π r / N_circle, clamped to [h_min, h_target]. Feature edges (θ ≥ the classification angle) are geometric
    /// edges, not curvature, and do not refine. The field is passed to Gmsh as a list-based post-processing view
    /// (<c>Field[1] = PostView</c>); away from the surface the size is h_target.
    /// </para>
    /// </summary>
    public static class CurvatureSizeField
    {
        /// <summary>Dihedral angles below this are numerical noise of a flat surface (float STL coordinates).</summary>
        public const double NoiseAngleRad = 1e-3;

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

            var vertexIndex = new Dictionary<(long, long, long), int>();
            var triVerts = new int[tris.Count][];
            var normals = new Vector3[tris.Count];
            var centroids = new Vector3[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                Vector3[] v = { t.A, t.B, t.C };
                triVerts[i] = new int[3];
                for (int k = 0; k < 3; k++)
                {
                    var key = Key(v[k]);
                    if (!vertexIndex.TryGetValue(key, out int id)) vertexIndex[key] = id = vertexIndex.Count;
                    triVerts[i][k] = id;
                }
                Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
                float len = n.Length();
                normals[i] = len > 0 ? n / len : Vector3.Zero;
                centroids[i] = (t.A + t.B + t.C) / 3f;
            }

            var edges = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < tris.Count; i++)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = triVerts[i][k], b = triVerts[i][(k + 1) % 3];
                    var e = a < b ? (a, b) : (b, a);
                    if (!edges.TryGetValue(e, out List<int>? list)) edges[e] = list = new List<int>(2);
                    list.Add(i);
                }
            }

            var vertexSize = new double[vertexIndex.Count];
            Array.Fill(vertexSize, hTarget);
            double featureRad = featureAngleDeg * Math.PI / 180.0;
            foreach (var kv in edges)
            {
                if (kv.Value.Count != 2) continue;
                int f1 = kv.Value[0], f2 = kv.Value[1];
                double cos = Math.Clamp(Vector3.Dot(normals[f1], normals[f2]), -1f, 1f);
                double theta = Math.Acos(cos);
                if (theta < NoiseAngleRad || theta >= featureRad) continue;
                double d = Vector3.Distance(centroids[f1], centroids[f2]);
                double r = d / theta;
                double s = Math.Clamp(2.0 * Math.PI * r / elementsPerCircle, hMin, hTarget);
                if (s < vertexSize[kv.Key.Item1]) vertexSize[kv.Key.Item1] = s;
                if (s < vertexSize[kv.Key.Item2]) vertexSize[kv.Key.Item2] = s;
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
