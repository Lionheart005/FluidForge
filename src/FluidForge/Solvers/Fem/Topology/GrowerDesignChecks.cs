using System;
using System.Collections.Generic;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>Discrete checks of a 0/1 grower design (WP 7.5-FEM.2 C.6 / C.7).</summary>
    public sealed record GrowerDesignCheck(
        int SolidVoxels,
        int ConnectedComponents,
        int FreeTips,
        int ThinFeatureVoxels,
        double ThinFeaturePercent,
        double OverhangViolationPercent)
    {
        /// <summary>Connected (one component), no free tips and at most <paramref name="maxThinPercent"/> % one-voxel-thin features.</summary>
        public bool Passes(double maxThinPercent) => ConnectedComponents == 1 && FreeTips == 0 && ThinFeaturePercent <= maxThinPercent;

        /// <summary>Spike check only (free tips and thin features).</summary>
        public bool PassesSpikeCheck(double maxThinPercent) => FreeTips == 0 && ThinFeaturePercent <= maxThinPercent;
    }

    /// <summary>
    /// Parameter-free checks on dense voxel masks (dense index e = i + Nx (j + Ny k), build frame, layer k along the build direction):
    /// <list type="bullet">
    /// <item><b>Connectivity:</b> flood fill over face neighbours of the solid voxels; more than one component rejects the design.</item>
    /// <item><b>Free tip:</b> solid voxel with at most one solid face neighbour that is neither NonDesign nor touches a support or a load.</item>
    /// <item><b>One-voxel-thin feature:</b> solid (non-NonDesign) voxel whose two face neighbours along at least one axis are both void.</item>
    /// <item><b>Overhang violation:</b> solid voxel above the first layer without a solid voxel in its Cross5 footprint below and not
    /// interior to a solid horizontal line (X or Y) of unsupported span ≤ the bridge span whose two ends are supported.</item>
    /// </list>
    /// </summary>
    public static class GrowerDesignChecks
    {
        private static readonly (int Di, int Dj)[] Cross5 = { (0, 0), (-1, 0), (1, 0), (0, -1), (0, 1) };

        /// <summary>Number of face-connected components of the solid voxels.</summary>
        public static int ConnectedComponents(int nx, int ny, int nz, IReadOnlyList<bool> solid)
        {
            int n = checked(nx * ny * nz);
            if (solid.Count != n) throw new ArgumentException("Mask length must be Nx*Ny*Nz.", nameof(solid));
            var seen = new bool[n];
            var stack = new Stack<int>();
            int components = 0;
            for (int s = 0; s < n; s++)
            {
                if (!solid[s] || seen[s]) continue;
                components++;
                seen[s] = true;
                stack.Push(s);
                while (stack.Count > 0)
                {
                    int e = stack.Pop();
                    int i = e % nx, j = e / nx % ny, k = e / (nx * ny);
                    for (int d = 0; d < 6; d++)
                    {
                        int ni = i + (d == 0 ? -1 : d == 1 ? 1 : 0), nj = j + (d == 2 ? -1 : d == 3 ? 1 : 0), nk = k + (d == 4 ? -1 : d == 5 ? 1 : 0);
                        if (ni < 0 || nj < 0 || nk < 0 || ni >= nx || nj >= ny || nk >= nz) continue;
                        int f = ni + nx * (nj + ny * nk);
                        if (solid[f] && !seen[f]) { seen[f] = true; stack.Push(f); }
                    }
                }
            }
            return components;
        }

        /// <summary>All checks on dense masks. <paramref name="nonDesign"/> and <paramref name="boundary"/> may be null.</summary>
        public static GrowerDesignCheck Evaluate(int nx, int ny, int nz, IReadOnlyList<bool> solid, IReadOnlyList<bool>? nonDesign, IReadOnlyList<bool>? boundary, int bridgeSpanVoxels)
        {
            int n = checked(nx * ny * nz);
            if (solid.Count != n) throw new ArgumentException("Mask length must be Nx*Ny*Nz.", nameof(solid));
            bool S(int i, int j, int k) => i >= 0 && j >= 0 && k >= 0 && i < nx && j < ny && k < nz && solid[i + nx * (j + ny * k)];

            int solidCount = 0, checkedCount = 0, thin = 0, tips = 0;
            for (int k = 0; k < nz; k++)
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int e = i + nx * (j + ny * k);
                        if (!solid[e]) continue;
                        solidCount++;
                        if (nonDesign != null && nonDesign[e]) continue;
                        checkedCount++;
                        bool xm = S(i - 1, j, k), xp = S(i + 1, j, k), ym = S(i, j - 1, k), yp = S(i, j + 1, k), zm = S(i, j, k - 1), zp = S(i, j, k + 1);
                        if ((!xm && !xp) || (!ym && !yp) || (!zm && !zp)) thin++;
                        int neighbours = (xm ? 1 : 0) + (xp ? 1 : 0) + (ym ? 1 : 0) + (yp ? 1 : 0) + (zm ? 1 : 0) + (zp ? 1 : 0);
                        if (neighbours <= 1 && !(boundary != null && boundary[e])) tips++;
                    }

            return new GrowerDesignCheck(
                solidCount,
                ConnectedComponents(nx, ny, nz, solid),
                tips,
                thin,
                checkedCount > 0 ? 100.0 * thin / checkedCount : 0.0,
                OverhangViolationPercent(nx, ny, nz, solid, bridgeSpanVoxels));
        }

        /// <summary>Percentage of solid voxels above the first layer that are neither footprint-supported nor bridged.</summary>
        public static double OverhangViolationPercent(int nx, int ny, int nz, IReadOnlyList<bool> solid, int bridgeSpanVoxels)
        {
            bool S(int i, int j, int k) => i >= 0 && j >= 0 && k >= 0 && i < nx && j < ny && k < nz && solid[i + nx * (j + ny * k)];
            bool Supported(int i, int j, int k)
            {
                foreach ((int di, int dj) in Cross5)
                    if (S(i + di, j + dj, k - 1)) return true;
                return false;
            }
            bool Bridged(int i, int j, int k, int axis)
            {
                int L = bridgeSpanVoxels;
                for (int s = -1; s >= -L; s--)
                {
                    int si = i + (axis == 0 ? s : 0), sj = j + (axis == 1 ? s : 0);
                    if (!S(si, sj, k)) break;
                    if (!Supported(si, sj, k)) continue;
                    for (int e = 1; e - s - 1 <= L; e++)
                    {
                        int ei = i + (axis == 0 ? e : 0), ej = j + (axis == 1 ? e : 0);
                        if (!S(ei, ej, k)) break;
                        if (Supported(ei, ej, k)) return true;
                    }
                }
                return false;
            }

            int upper = 0, violations = 0;
            for (int k = 1; k < nz; k++)
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        if (!S(i, j, k)) continue;
                        upper++;
                        if (Supported(i, j, k)) continue;
                        if (bridgeSpanVoxels > 0 && (Bridged(i, j, k, 0) || Bridged(i, j, k, 1))) continue;
                        violations++;
                    }
            return upper > 0 ? 100.0 * violations / upper : 0.0;
        }

        /// <summary>Dense solid / NonDesign / boundary-condition masks of a grid from a per-active-voxel solid mask.</summary>
        public static GrowerDesignCheck Evaluate(VoxelGrid grid, IReadOnlyList<bool> solidActive, IReadOnlyList<bool>? boundaryActive, int bridgeSpanVoxels)
        {
            ArgumentNullException.ThrowIfNull(grid);
            if (solidActive.Count != grid.ActiveElementCount) throw new ArgumentException("Solid mask length must equal the number of active voxels.", nameof(solidActive));
            int n = grid.Nx * grid.Ny * grid.Nz;
            var solid = new bool[n];
            var nd = new bool[n];
            var bc = new bool[n];
            for (int a = 0; a < grid.ActiveElementCount; a++)
            {
                int e = grid.ActiveElements[a];
                solid[e] = solidActive[a];
                nd[e] = grid.ActiveNonDesign[a];
                bc[e] = boundaryActive != null && boundaryActive[a];
            }
            return Evaluate(grid.Nx, grid.Ny, grid.Nz, solid, nd, bc, bridgeSpanVoxels);
        }

        /// <summary>Active voxels with at least one node that is supported or carries a surface load in any load case.</summary>
        public static bool[] BoundaryConditionVoxels(VoxelGrid grid, IReadOnlyList<VoxelLoadCase> loadCases)
        {
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(loadCases);
            var nodeBc = new bool[grid.NodeCount];
            foreach (VoxelLoadCase lc in loadCases)
                for (int node = 0; node < grid.NodeCount; node++)
                    for (int d = 0; d < 3; d++)
                        if (lc.FixedDofs[3 * node + d] || lc.SurfaceLoad[3 * node + d] != 0.0) nodeBc[node] = true;
            var result = new bool[grid.ActiveElementCount];
            for (int a = 0; a < result.Length; a++)
                for (int c = 0; c < 8; c++)
                    if (nodeBc[grid.ElementNodes[8 * a + c]]) { result[a] = true; break; }
            return result;
        }

        /// <summary>Overlap |A ∩ B| / |B| of two per-active-voxel solid masks (share of <paramref name="b"/> lying inside <paramref name="a"/>).</summary>
        public static double Overlap(IReadOnlyList<bool> a, IReadOnlyList<bool> b, IReadOnlyList<bool>? exclude = null)
        {
            int inter = 0, nb = 0;
            for (int e = 0; e < b.Count; e++)
            {
                if (exclude != null && exclude[e]) continue;
                if (!b[e]) continue;
                nb++;
                if (a[e]) inter++;
            }
            return nb > 0 ? (double)inter / nb : 0.0;
        }
    }
}
