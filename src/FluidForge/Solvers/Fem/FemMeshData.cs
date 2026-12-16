using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    public sealed record FemNode(int Id, double X, double Y, double Z)
    {
        public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    }

    public sealed class FemTetElement
    {
        public int Id { get; init; }
        /// <summary>1 = C3D4 (4 nodes), 2 = C3D10 (10 nodes in CalculiX order).</summary>
        public int Order { get; init; }
        public int[] Nodes { get; init; } = Array.Empty<int>();
    }

    public sealed record FemSurfaceFace(
        int ElementId,
        string FaceLabel,
        int C0,
        int C1,
        int C2,
        int[] MidEdgeNodes,
        double AreaMm2);

    /// <summary>
    /// Persisted metadata alongside <c>mesh.inp</c> (<c>mesh_meta.json</c>) used by
    /// <see cref="CalculixDeckGenerator"/> and <see cref="CalculixResultParser"/>.
    /// </summary>
    public sealed class FemMeshMeta
    {
        public int ElementOrder { get; set; } = 2;
        public int NodeCount { get; set; }
        public int ElementCount { get; set; }
        public double MinJacobian { get; set; }
        public double TotalVolumeMm3 { get; set; }
        public double BBoxDiagonalMm { get; set; }
        public double EffectiveTargetElementSizeMm { get; set; }
        public Dictionary<string, List<int>> ZoneNodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<int, double>> ZoneForceWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> ZoneAreasMm2 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ZoneFaceCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<int> ExcludeFromStressEvalNodes { get; set; } = new();
    }

    /// <summary>
    /// Geometry matching helper for all <see cref="BoundaryZoneShape"/> primitives.
    /// </summary>
    public static class FemZoneMatcher
    {
        private const float Eps = 1e-3f;

        public static bool ContainsPoint(
            BoundaryZoneSpec zone,
            Vector3 point,
            IReadOnlyList<StlTriangle>? patchTriangles = null)
        {
            ArgumentNullException.ThrowIfNull(zone);

            return zone.Shape switch
            {
                BoundaryZoneShape.Box => MatchBox(zone, point),
                BoundaryZoneShape.Cylinder => MatchCylinder(zone, point),
                BoundaryZoneShape.Ring => MatchRing(zone, point),
                BoundaryZoneShape.HalfSpace => MatchHalfSpace(zone, point),
                BoundaryZoneShape.Plane => MatchPlane(zone, point),
                BoundaryZoneShape.PatchStl => MatchPatchStl(zone, point, patchTriangles),
                _ => false
            };
        }

        private static bool MatchBox(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 rel = p - zone.Origin;
            float hx = MathF.Max(0f, zone.SizeMm.X * 0.5f) + Eps;
            float hy = MathF.Max(0f, zone.SizeMm.Y * 0.5f) + Eps;
            float hz = MathF.Max(0f, zone.SizeMm.Z * 0.5f) + Eps;

            if (zone.Axis.LengthSquared() > 1e-8f && zone.SecondaryAxis.LengthSquared() > 1e-8f)
            {
                Vector3 e1 = Vector3.Normalize(zone.Axis);
                Vector3 e2Raw = zone.SecondaryAxis - Vector3.Dot(zone.SecondaryAxis, e1) * e1;
                if (e2Raw.LengthSquared() > 1e-8f)
                {
                    Vector3 e2 = Vector3.Normalize(e2Raw);
                    Vector3 e3 = Vector3.Cross(e1, e2);
                    float lx = MathF.Abs(Vector3.Dot(rel, e1));
                    float ly = MathF.Abs(Vector3.Dot(rel, e2));
                    float lz = MathF.Abs(Vector3.Dot(rel, e3));
                    return lx <= hx && ly <= hy && lz <= hz;
                }
            }

            return MathF.Abs(rel.X) <= hx && MathF.Abs(rel.Y) <= hy && MathF.Abs(rel.Z) <= hz;
        }

        private static bool MatchCylinder(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 axis = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float axial = Vector3.Dot(rel, axis);

            if (zone.LengthMm > 0f && (axial < -Eps || axial > zone.LengthMm + Eps))
                return false;

            Vector3 radialVec = rel - axial * axis;
            float r = radialVec.Length();

            if (zone.RadiusMm > 0f && r > zone.RadiusMm + Eps)
                return false;
            if (zone.InnerRadiusMm > 0f && r < zone.InnerRadiusMm - Eps)
                return false;

            return true;
        }

        private static bool MatchRing(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 axis = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float axial = Vector3.Dot(rel, axis);

            if (zone.LengthMm > 0f && MathF.Abs(axial) > zone.LengthMm * 0.5f + Eps)
                return false;

            Vector3 radialVec = rel - axial * axis;
            float r = radialVec.Length();

            if (zone.RadiusMm > 0f && r > zone.RadiusMm + Eps)
                return false;
            if (zone.InnerRadiusMm > 0f && r < zone.InnerRadiusMm - Eps)
                return false;

            return true;
        }

        private static bool MatchHalfSpace(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 normal = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            return Vector3.Dot(p - zone.Origin, normal) >= -Eps;
        }

        private static bool MatchPlane(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 normal = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float dist = Vector3.Dot(rel, normal);
            float tol = zone.LengthMm > 0f ? zone.LengthMm : 0.05f;

            if (MathF.Abs(dist) > tol + 1e-6f)
                return false;

            if (zone.RadiusMm > 0f)
            {
                Vector3 inPlane = rel - dist * normal;
                if (inPlane.Length() > zone.RadiusMm + Eps)
                    return false;
            }

            return true;
        }

        private static bool MatchPatchStl(BoundaryZoneSpec zone, Vector3 p, IReadOnlyList<StlTriangle>? triangles)
        {
            if (triangles == null || triangles.Count == 0)
                return false;

            float tol = zone.LengthMm > 0f ? zone.LengthMm : 0.25f;
            float tolSq = tol * tol;

            for (int i = 0; i < triangles.Count; i++)
            {
                StlTriangle tri = triangles[i];
                if (PointTriangleDistanceSquared(p, tri.A, tri.B, tri.C) <= tolSq)
                    return true;
            }

            return false;
        }

        private static float PointTriangleDistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 ap = p - a;

            float d1 = Vector3.Dot(ab, ap);
            float d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return Vector3.DistanceSquared(p, a);

            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp);
            float d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return Vector3.DistanceSquared(p, b);

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float v = d1 / (d1 - d3);
                return Vector3.DistanceSquared(p, a + v * ab);
            }

            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp);
            float d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return Vector3.DistanceSquared(p, c);

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float w = d2 / (d2 - d6);
                return Vector3.DistanceSquared(p, a + w * ac);
            }

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return Vector3.DistanceSquared(p, b + w * (c - b));
            }

            float denom = 1f / (va + vb + vc);
            float v2 = vb * denom;
            float w2 = vc * denom;
            Vector3 closest = a + ab * v2 + ac * w2;
            return Vector3.DistanceSquared(p, closest);
        }
    }
}
