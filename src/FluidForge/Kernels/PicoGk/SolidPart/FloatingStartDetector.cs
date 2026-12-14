using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Detects downward-facing local Z-minima (both single-vertex tips and flat multi-vertex plateaus)
    /// on the surface of a voxelized solid above the print bed (unsupported material that would start
    /// in mid-air during LPBF/AM printing).
    /// </summary>
    public static class FloatingStartDetector
    {
        private const float ZTol = 1e-4f;

        public static List<Vector3> FindFloatingStarts(Voxels solid, FloatingStartOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(solid);
            FloatingStartOptions opt = options ?? FloatingStartOptions.Default;

            float minZ = opt.PrintBedZ + opt.MinHeightAboveBedMm;
            float clusterRadiusSq = MathF.Max(0f, opt.ClusterRadiusMm) * MathF.Max(0f, opt.ClusterRadiusMm);

            using Mesh mesh = new(solid);
            var index = new Dictionary<(int, int, int), int>();
            var pos = new List<Vector3>();
            var minNeighbour = new List<float>();
            var down = new List<float>();
            var equalZAdj = new List<List<int>?>();

            int Id(Vector3 p)
            {
                var key = ((int)MathF.Round(p.X * 200f), (int)MathF.Round(p.Y * 200f), (int)MathF.Round(p.Z * 200f));
                if (index.TryGetValue(key, out int i)) return i;
                index[key] = pos.Count;
                pos.Add(p);
                minNeighbour.Add(float.PositiveInfinity);
                down.Add(0f);
                equalZAdj.Add(null);
                return pos.Count - 1;
            }

            void LinkIfEqualZ(int u, int v)
            {
                if (MathF.Abs(pos[u].Z - pos[v].Z) > ZTol) return;
                (equalZAdj[u] ??= new List<int>(4)).Add(v);
                (equalZAdj[v] ??= new List<int>(4)).Add(u);
            }

            foreach (StlTriangle t in PicoGkMeshMetrics.ToTriangles(mesh))
            {
                int a = Id(t.A), b = Id(t.B), c = Id(t.C);
                if (a == b || b == c || a == c) continue;
                float nz = Vector3.Cross(t.B - t.A, t.C - t.A).Z;
                down[a] += nz;
                down[b] += nz;
                down[c] += nz;

                float za = pos[a].Z, zb = pos[b].Z, zc = pos[c].Z;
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
                if (visited[i] || pos[i].Z <= minZ || minNeighbour[i] < pos[i].Z - ZTol)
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
                    Vector3 pu = pos[u];
                    sumPos += pu;
                    sumDown += down[u];
                    if (pu.Z < compMinZ) compMinZ = pu.Z;
                    count++;

                    if (minNeighbour[u] < pu.Z - ZTol)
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
                centroid.Z = compMinZ;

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
