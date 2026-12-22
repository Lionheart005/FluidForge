using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Detects downward-facing local minima along the build direction (both single-vertex tips and flat multi-vertex plateaus)
    /// on the surface of a voxelized solid above the print bed (unsupported material that would start
    /// in mid-air during LPBF/AM printing). The default build direction is +Z.
    /// </summary>
    public static class FloatingStartDetector
    {
        private const float ZTol = 1e-4f;

        public static List<Vector3> FindFloatingStarts(Voxels solid, FloatingStartOptions? options = null)
            => FindFloatingStarts(solid, options, Vector3.UnitZ);

        /// <summary>
        /// Floating starts against an arbitrary build direction (normalised internally). <see cref="FloatingStartOptions.PrintBedZ"/>
        /// is interpreted as the bed height along the build direction (<c>dot(p, buildDirection)</c>); for +Z the result is
        /// identical to the Z-only overload.
        /// </summary>
        public static List<Vector3> FindFloatingStarts(Voxels solid, FloatingStartOptions? options, Vector3 buildDirection)
        {
            ArgumentNullException.ThrowIfNull(solid);
            using Mesh mesh = new(solid);
            return FindFloatingStarts(PicoGkMeshMetrics.ToTriangles(mesh), options, buildDirection);
        }

        /// <summary>Floating starts of an already triangulated closed solid surface (see the voxel overload).</summary>
        public static List<Vector3> FindFloatingStarts(IReadOnlyList<StlTriangle> triangles, FloatingStartOptions? options, Vector3 buildDirection)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            FloatingStartOptions opt = options ?? FloatingStartOptions.Default;
            Vector3 bd = buildDirection.LengthSquared() > 1e-12f ? Vector3.Normalize(buildDirection) : Vector3.UnitZ;
            bool isZ = bd == Vector3.UnitZ;

            float minZ = opt.PrintBedZ + opt.MinHeightAboveBedMm;
            float clusterRadiusSq = MathF.Max(0f, opt.ClusterRadiusMm) * MathF.Max(0f, opt.ClusterRadiusMm);

            var index = new Dictionary<(int, int, int), int>();
            var pos = new List<Vector3>();
            var height = new List<float>();
            var minNeighbour = new List<float>();
            var down = new List<float>();
            var equalZAdj = new List<List<int>?>();

            int Id(Vector3 p)
            {
                var key = ((int)MathF.Round(p.X * 200f), (int)MathF.Round(p.Y * 200f), (int)MathF.Round(p.Z * 200f));
                if (index.TryGetValue(key, out int i)) return i;
                index[key] = pos.Count;
                pos.Add(p);
                height.Add(isZ ? p.Z : Vector3.Dot(p, bd));
                minNeighbour.Add(float.PositiveInfinity);
                down.Add(0f);
                equalZAdj.Add(null);
                return pos.Count - 1;
            }

            void LinkIfEqualZ(int u, int v)
            {
                if (MathF.Abs(height[u] - height[v]) > ZTol) return;
                (equalZAdj[u] ??= new List<int>(4)).Add(v);
                (equalZAdj[v] ??= new List<int>(4)).Add(u);
            }

            foreach (StlTriangle t in triangles)
            {
                int a = Id(t.A), b = Id(t.B), c = Id(t.C);
                if (a == b || b == c || a == c) continue;
                Vector3 cr = Vector3.Cross(t.B - t.A, t.C - t.A);
                float nz = isZ ? cr.Z : Vector3.Dot(cr, bd);
                down[a] += nz;
                down[b] += nz;
                down[c] += nz;

                float za = height[a], zb = height[b], zc = height[c];
                minNeighbour[a] = MathF.Min(minNeighbour[a], MathF.Min(zb, zc));
                minNeighbour[b] = MathF.Min(minNeighbour[b], MathF.Min(za, zc));
                minNeighbour[c] = MathF.Min(minNeighbour[c], MathF.Min(za, zb));

                LinkIfEqualZ(a, b);
                LinkIfEqualZ(b, c);
                LinkIfEqualZ(c, a);
            }

            int vertexCount = pos.Count;
            var visited = new bool[vertexCount];
            var queue = new Queue<int>();
            var starts = new List<Vector3>();

            for (int i = 0; i < vertexCount; i++)
            {
                if (visited[i] || height[i] <= minZ || minNeighbour[i] < height[i] - ZTol)
                    continue;

                visited[i] = true;
                queue.Enqueue(i);

                bool isLocalMinPlateau = true;
                Vector3 sumPos = Vector3.Zero;
                float sumDown = 0f;
                float compMinZ = float.PositiveInfinity;
                int count = 0;

                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();
                    float hu = height[u];
                    sumPos += pos[u];
                    sumDown += down[u];
                    if (hu < compMinZ) compMinZ = hu;
                    count++;

                    if (minNeighbour[u] < hu - ZTol)
                        isLocalMinPlateau = false;

                    List<int>? nbs = equalZAdj[u];
                    if (nbs != null)
                    {
                        foreach (int nb in nbs)
                        {
                            if (!visited[nb])
                            {
                                visited[nb] = true;
                                queue.Enqueue(nb);
                            }
                        }
                    }
                }

                if (!isLocalMinPlateau || sumDown >= 0f || compMinZ <= minZ || count == 0)
                    continue;

                Vector3 centroid = sumPos / count;
                if (isZ) centroid.Z = compMinZ;
                else centroid += (compMinZ - Vector3.Dot(centroid, bd)) * bd;

                if (opt.ExcludePredicate != null && opt.ExcludePredicate(centroid))
                    continue;
                if (clusterRadiusSq > 0f && starts.Any(s => Vector3.DistanceSquared(s, centroid) < clusterRadiusSq))
                    continue;

                starts.Add(centroid);
            }

            return starts;
        }
    }
}
