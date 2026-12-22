using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>One closed shell of a fluid surface mesh.</summary>
    public sealed record FluidShellInfo(int TriangleCount, double SignedVolumeMm3, bool TouchesInlet, bool TouchesOutlet)
    {
        /// <summary>Positive (outward oriented) shell = a separate fluid body; negative shells are solid islands inside fluid.</summary>
        public bool IsFluidBody => SignedVolumeMm3 > 0.0;
        /// <summary>Fluid body that connects inlet and outlet (flow-through shell).</summary>
        public bool IsFlowThrough => IsFluidBody && TouchesInlet && TouchesOutlet;
    }

    /// <summary>Shell decomposition of a fluid domain: inlet→outlet continuity and trapped pockets (powder / dead volumes).</summary>
    public sealed record FluidConnectivityReport(
        IReadOnlyList<FluidShellInfo> Shells,
        double TotalFluidVolumeMm3,
        double ConnectedVolumeMm3,
        double TrappedVolumeMm3,
        bool InletOutletConnected,
        int DisconnectedShellCount)
    {
        /// <summary>Trapped volume / total positive (gross) fluid-body volume.</summary>
        public double TrappedVolumeFraction => TotalFluidVolumeMm3 > 0 ? TrappedVolumeMm3 / TotalFluidVolumeMm3 : 0.0;

        public static FluidConnectivityReport Combine(IEnumerable<FluidConnectivityReport> reports)
        {
            var list = reports.ToList();
            return new FluidConnectivityReport(
                list.SelectMany(r => r.Shells).ToList(),
                list.Sum(r => r.TotalFluidVolumeMm3),
                list.Sum(r => r.ConnectedVolumeMm3),
                list.Sum(r => r.TrappedVolumeMm3),
                list.Count > 0 && list.All(r => r.InletOutletConnected),
                list.Sum(r => r.DisconnectedShellCount));
        }
    }

    /// <summary>
    /// Deterministic, exact connected-component analysis of a closed fluid surface mesh (no voxel scanning):
    /// <list type="number">
    /// <item>triangles are grouped into closed shells via shared-edge adjacency (union-find over exact vertex positions);</item>
    /// <item>each shell's signed volume follows from the divergence theorem V = 1/6 Σ v0·(v1 × v2) (outward normals → V &gt; 0 for a fluid body);</item>
    /// <item>a shell touches the inlet / outlet when it owns triangles of the inlet / outlet patch.</item>
    /// </list>
    /// Flow continuity requires at least one positive shell that touches inlet AND outlet; every other positive shell is a trapped
    /// cavity (powder that cannot be removed, dead fluid that CFD would mesh as a disconnected region).
    /// </summary>
    public static class FluidConnectivityAnalyzer
    {
        /// <summary>Analyses <paramref name="triangles"/> with per-triangle inlet / outlet flags.</summary>
        public static FluidConnectivityReport Analyze(
            IReadOnlyList<StlTriangle> triangles,
            Func<int, bool> isInletTriangle,
            Func<int, bool> isOutletTriangle)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            ArgumentNullException.ThrowIfNull(isInletTriangle);
            ArgumentNullException.ThrowIfNull(isOutletTriangle);

            int[] shellOf = ShellIndices(triangles, out int shellCount);
            var volume = new double[shellCount];
            var count = new int[shellCount];
            var inlet = new bool[shellCount];
            var outlet = new bool[shellCount];
            for (int i = 0; i < triangles.Count; i++)
            {
                int s = shellOf[i];
                StlTriangle t = triangles[i];
                volume[s] += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C)) / 6.0;
                count[s]++;
                if (isInletTriangle(i)) inlet[s] = true;
                if (isOutletTriangle(i)) outlet[s] = true;
            }

            var shells = new List<FluidShellInfo>(shellCount);
            for (int s = 0; s < shellCount; s++)
                shells.Add(new FluidShellInfo(count[s], volume[s], inlet[s], outlet[s]));

            double total = shells.Where(s => s.IsFluidBody).Sum(s => s.SignedVolumeMm3);
            double connected = shells.Where(s => s.IsFlowThrough).Sum(s => s.SignedVolumeMm3);
            double trapped = shells.Where(s => s.IsFluidBody && !s.IsFlowThrough).Sum(s => s.SignedVolumeMm3);
            int disconnected = shells.Count(s => s.IsFluidBody && !s.IsFlowThrough);
            return new FluidConnectivityReport(shells, total, connected, trapped, shells.Any(s => s.IsFlowThrough), disconnected);
        }

        /// <summary>Analyses <paramref name="triangles"/> with per-triangle patch labels.</summary>
        public static FluidConnectivityReport Analyze(
            IReadOnlyList<StlTriangle> triangles, IReadOnlyList<string> patchLabels, string inletPatch, string outletPatch)
        {
            ArgumentNullException.ThrowIfNull(patchLabels);
            if (patchLabels.Count != triangles.Count) throw new ArgumentException("One patch label per triangle is required.", nameof(patchLabels));
            return Analyze(triangles,
                i => string.Equals(patchLabels[i], inletPatch, StringComparison.Ordinal),
                i => string.Equals(patchLabels[i], outletPatch, StringComparison.Ordinal));
        }

        /// <summary>
        /// Shell index per triangle (0..shellCount-1, ordered by first triangle). Triangles are connected when they share an
        /// edge (two exactly equal vertex positions), so shells that only touch in a single vertex stay separate.
        /// </summary>
        public static int[] ShellIndices(IReadOnlyList<StlTriangle> triangles, out int shellCount)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            int n = triangles.Count;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            void Union(int a, int b)
            {
                int ra = Find(a), rb = Find(b);
                if (ra == rb) return;
                if (ra < rb) parent[rb] = ra; else parent[ra] = rb;
            }

            var vertexId = new Dictionary<Vector3, int>(n);
            int Vid(Vector3 v)
            {
                if (!vertexId.TryGetValue(v, out int id))
                {
                    id = vertexId.Count;
                    vertexId[v] = id;
                }
                return id;
            }

            var edgeOwner = new Dictionary<long, int>(3 * n);
            void Edge(int tri, int va, int vb)
            {
                if (va == vb) return;
                long key = va < vb ? ((long)va << 32) | (uint)vb : ((long)vb << 32) | (uint)va;
                if (edgeOwner.TryGetValue(key, out int other)) Union(tri, other);
                else edgeOwner[key] = tri;
            }

            for (int i = 0; i < n; i++)
            {
                StlTriangle t = triangles[i];
                int a = Vid(t.A), b = Vid(t.B), c = Vid(t.C);
                Edge(i, a, b);
                Edge(i, b, c);
                Edge(i, c, a);
            }

            var index = new Dictionary<int, int>();
            var result = new int[n];
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (!index.TryGetValue(r, out int s))
                {
                    s = index.Count;
                    index[r] = s;
                }
                result[i] = s;
            }

            shellCount = index.Count;
            return result;
        }
    }
}
