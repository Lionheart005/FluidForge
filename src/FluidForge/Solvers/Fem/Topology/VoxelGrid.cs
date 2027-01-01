using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>What happens when the voxel size cannot resolve a critical <c>NonDesign</c> wall.</summary>
    public enum ThinWallPolicy
    {
        /// <summary>Stop with a clear error (default; thin walls are never dropped silently).</summary>
        Error,
        /// <summary>Continue with a warning (exploration runs only).</summary>
        Warn
    }

    /// <summary>
    /// Orthogonal rotation from world coordinates into the build frame, in which the build direction is local +Z
    /// and the print layers are XY planes.
    /// </summary>
    public static class BuildFrame
    {
        /// <summary>
        /// Proper rotation R (row-major 3 × 3) with R · b̂ = [0, 0, 1]: identity for b̂ = +Z, 180° about X for b̂ = −Z,
        /// otherwise the minimal (Rodrigues) rotation about b̂ × Z — identical to the legacy grower.
        /// </summary>
        public static double[,] ComputeRotation(IReadOnlyList<double>? buildDirection)
        {
            var r = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            if (buildDirection == null || buildDirection.Count < 3)
                return r;
            double bx = buildDirection[0], by = buildDirection[1], bz = buildDirection[2];
            if (!double.IsFinite(bx) || !double.IsFinite(by) || !double.IsFinite(bz))
                throw new ArgumentException("[CONFIG] BuildDirection must be a finite vector [bx, by, bz].", nameof(buildDirection));
            double norm = Math.Sqrt(bx * bx + by * by + bz * bz);
            if (norm < 1e-12)
                throw new ArgumentException("[CONFIG] BuildDirection must be non-zero.", nameof(buildDirection));
            bx /= norm; by /= norm; bz /= norm;

            double dot = bz;
            if (dot > 1.0 - 1e-12)
                return r;
            if (dot < -1.0 + 1e-12)
                return new double[3, 3] { { 1, 0, 0 }, { 0, -1, 0 }, { 0, 0, -1 } };

            // axis = b × z = (by, −bx, 0)
            double ax = by, ay = -bx;
            double sin = Math.Sqrt(ax * ax + ay * ay);
            double kx = ax / sin, ky = ay / sin, kz = 0.0;
            var k = new double[3, 3] { { 0, -kz, ky }, { kz, 0, -kx }, { -ky, kx, 0 } };
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    double kk = 0.0;
                    for (int m = 0; m < 3; m++) kk += k[i, m] * k[m, j];
                    r[i, j] = (i == j ? 1.0 : 0.0) + sin * k[i, j] + (1.0 - dot) * kk;
                }
            return r;
        }

        /// <summary>p_build = R · p_world.</summary>
        public static void ToBuild(double[,] r, double x, double y, double z, Span<double> result)
        {
            result[0] = r[0, 0] * x + r[0, 1] * y + r[0, 2] * z;
            result[1] = r[1, 0] * x + r[1, 1] * y + r[1, 2] * z;
            result[2] = r[2, 0] * x + r[2, 1] * y + r[2, 2] * z;
        }

        /// <summary>p_world = Rᵀ · p_build.</summary>
        public static void ToWorld(double[,] r, double x, double y, double z, Span<double> result)
        {
            result[0] = r[0, 0] * x + r[1, 0] * y + r[2, 0] * z;
            result[1] = r[0, 1] * x + r[1, 1] * y + r[2, 1] * z;
            result[2] = r[0, 2] * x + r[1, 2] * y + r[2, 2] * z;
        }
    }

    /// <summary>Compact bit set over the dense voxels of a grid (1 bit per voxel).</summary>
    public sealed class VoxelMask
    {
        private readonly ulong[] _bits;

        public VoxelMask(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            Length = length;
            _bits = new ulong[(length + 63) >> 6];
        }

        public int Length { get; }

        public bool this[int index]
        {
            get => (_bits[index >> 6] & (1UL << (index & 63))) != 0;
            set
            {
                if (value) _bits[index >> 6] |= 1UL << (index & 63);
                else _bits[index >> 6] &= ~(1UL << (index & 63));
            }
        }

        public int Count()
        {
            int c = 0;
            foreach (ulong w in _bits) c += BitOperations.PopCount(w);
            return c;
        }

        public void Or(VoxelMask other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.Length != Length) throw new ArgumentException("Mask lengths differ.", nameof(other));
            for (int i = 0; i < _bits.Length; i++) _bits[i] |= other._bits[i];
        }

        public static VoxelMask FromBools(bool[] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            var m = new VoxelMask(values.Length);
            for (int i = 0; i < values.Length; i++)
                if (values[i]) m[i] = true;
            return m;
        }
    }

    /// <summary>
    /// Node numbering of a sparse regular hexahedral grid without a dense node map: node ids follow the dense node index
    /// i + (Nx+1)(j + (Ny+1) k); <see cref="Find"/> locates a node by binary search within its (j, k) row.
    /// </summary>
    internal sealed class NodeLookup
    {
        private NodeLookup(int nx, int ny, int nz, int[] nodeDense, int[] rowStart)
        {
            Nx = nx; Ny = ny; Nz = nz;
            NodeDense = nodeDense;
            RowStart = rowStart;
        }

        public int Nx { get; }
        public int Ny { get; }
        public int Nz { get; }

        /// <summary>Node id → dense node index (ascending).</summary>
        public int[] NodeDense { get; }

        /// <summary>First node id of every (j, k) node row; length (Ny+1)(Nz+1) + 1.</summary>
        public int[] RowStart { get; }

        public int Count => NodeDense.Length;

        /// <summary>Node id at grid node (i, j, k), or −1.</summary>
        public int Find(int i, int j, int k)
        {
            if (i < 0 || j < 0 || k < 0 || i > Nx || j > Ny || k > Nz) return -1;
            int row = j + (Ny + 1) * k;
            int target = i + (Nx + 1) * row;
            int lo = RowStart[row], hi = RowStart[row + 1] - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int v = NodeDense[mid];
                if (v == target) return mid;
                if (v < target) lo = mid + 1; else hi = mid - 1;
            }
            return -1;
        }

        /// <summary>
        /// Numbers the nodes of the elements <paramref name="sortedDenseElements"/> (dense element indices, ascending) and
        /// returns the 8 node ids per element (local node a + 2b + 4c at corner offset (a, b, c)).
        /// </summary>
        public static NodeLookup Build(int nx, int ny, int nz, int[] sortedDenseElements, out int[] elementNodes)
        {
            int elemRows = checked(ny * nz);
            var elemRowStart = new int[elemRows + 1];
            foreach (int e in sortedDenseElements) elemRowStart[e / nx + 1]++;
            for (int r = 0; r < elemRows; r++) elemRowStart[r + 1] += elemRowStart[r];

            int nodeRows = checked((ny + 1) * (nz + 1));
            var rowStart = new int[nodeRows + 1];
            var nodes = new List<int>(sortedDenseElements.Length * 2);
            var mark = new bool[nx + 1];
            for (int k = 0; k <= nz; k++)
            {
                for (int j = 0; j <= ny; j++)
                {
                    int row = j + (ny + 1) * k;
                    rowStart[row] = nodes.Count;
                    int iMin = int.MaxValue, iMax = -1;
                    for (int kk = k - 1; kk <= k; kk++)
                    {
                        if (kk < 0 || kk >= nz) continue;
                        for (int jj = j - 1; jj <= j; jj++)
                        {
                            if (jj < 0 || jj >= ny) continue;
                            int er = jj + ny * kk;
                            for (int a = elemRowStart[er]; a < elemRowStart[er + 1]; a++)
                            {
                                int i = sortedDenseElements[a] - nx * er;
                                mark[i] = true;
                                mark[i + 1] = true;
                                if (i < iMin) iMin = i;
                                if (i + 1 > iMax) iMax = i + 1;
                            }
                        }
                    }
                    for (int i = iMin; i <= iMax; i++)
                    {
                        if (!mark[i]) continue;
                        mark[i] = false;
                        nodes.Add(i + (nx + 1) * row);
                    }
                }
            }
            rowStart[nodeRows] = nodes.Count;
            var lookup = new NodeLookup(nx, ny, nz, nodes.ToArray(), rowStart);

            elementNodes = new int[8 * sortedDenseElements.Length];
            for (int a = 0; a < sortedDenseElements.Length; a++)
            {
                int e = sortedDenseElements[a];
                int i = e % nx, j = e / nx % ny, k = e / (nx * ny);
                for (int c = 0; c < 8; c++)
                    elementNodes[8 * a + c] = lookup.Find(i + (c & 1), j + ((c >> 1) & 1), k + ((c >> 2) & 1));
            }
            return lookup;
        }
    }

    /// <summary>
    /// Regular 3D voxel grid of the grower in the build frame: <see cref="Nx"/> × <see cref="Ny"/> × <see cref="Nz"/>
    /// cubes of edge <see cref="VoxelSizeMm"/> starting at <see cref="Origin"/> (build-frame mm).
    /// <para>
    /// Dense element index e = i + Nx (j + Ny k); dense node index n = i + (Nx+1)(j + (Ny+1) k). Masks are bit sets; only
    /// nodes of active voxels get an id (compressed, no dense node map), and ids increase with the dense index, i.e. layer
    /// by layer along the build direction. Active elements are listed in dense order (<see cref="ActiveElements"/>), so
    /// consecutive z-slabs are contiguous ranges (<see cref="SlabStart"/>).
    /// </para>
    /// </summary>
    public sealed class VoxelGrid
    {
        private readonly VoxelMask _active;
        private readonly VoxelMask _nonDesign;
        private readonly VoxelMask? _excluded;
        private readonly NodeLookup _nodes;

        private VoxelGrid(
            int nx, int ny, int nz, double[] origin, double h, double[,] rotation,
            VoxelMask active, VoxelMask nonDesign, VoxelMask? excluded, IReadOnlyList<string> warnings)
        {
            Nx = nx; Ny = ny; Nz = nz;
            Origin = origin;
            VoxelSizeMm = h;
            BuildRotation = rotation;
            _active = active;
            _nonDesign = nonDesign;
            _excluded = excluded;
            Warnings = warnings;

            long nodeDense = (long)(nx + 1) * (ny + 1) * (nz + 1);
            if (nodeDense > int.MaxValue / 2)
                throw new InvalidOperationException($"[CONFIG] Voxel grid {nx} x {ny} x {nz} is too large; increase VoxelSizeMm.");

            int count = active.Count();
            if (count == 0)
                throw new InvalidOperationException("[CONFIG] The voxel design domain is empty (no active voxel). Check the design envelope and the voxel size.");
            var list = new int[count];
            var slabStart = new int[nz + 1];
            int idx = 0;
            for (int k = 0; k < nz; k++)
            {
                slabStart[k] = idx;
                int baseK = nx * ny * k;
                for (int e = baseK; e < baseK + nx * ny; e++)
                    if (active[e]) list[idx++] = e;
            }
            slabStart[nz] = idx;
            ActiveElements = list;
            SlabStart = slabStart;
            ActiveNonDesign = new bool[count];
            for (int a = 0; a < count; a++) ActiveNonDesign[a] = nonDesign[list[a]];

            _nodes = NodeLookup.Build(nx, ny, nz, list, out int[] elementNodes);
            ElementNodes = elementNodes;
        }

        public int Nx { get; }
        public int Ny { get; }
        public int Nz { get; }

        /// <summary>Build-frame position (mm) of grid node (0, 0, 0).</summary>
        public double[] Origin { get; }

        /// <summary>Voxel edge length h in mm.</summary>
        public double VoxelSizeMm { get; }

        /// <summary>World → build rotation R (row-major 3 × 3, orthogonal, det = +1); build direction = local +Z.</summary>
        public double[,] BuildRotation { get; }

        /// <summary>Dense element indices of the active voxels (design envelope ∪ NonDesign minus FluidVoid / KeepOut), ascending.</summary>
        public int[] ActiveElements { get; }

        /// <summary>Per active element: NonDesign voxel (fixed to density 1).</summary>
        public bool[] ActiveNonDesign { get; }

        /// <summary>Range [SlabStart[k], SlabStart[k+1]) of <see cref="ActiveElements"/> in voxel layer k.</summary>
        public int[] SlabStart { get; }

        /// <summary>8 node ids per active element (local node a + 2b + 4c at corner offset (a, b, c)).</summary>
        public int[] ElementNodes { get; }

        /// <summary>Node id → dense node index (ascending).</summary>
        public int[] NodeDenseIndex => _nodes.NodeDense;

        /// <summary>Number of nodes of active voxels (3 DOFs each).</summary>
        public int NodeCount => _nodes.Count;

        public int DofCount => 3 * NodeCount;

        public int ActiveElementCount => ActiveElements.Length;

        /// <summary>Number of active voxels that are free design voxels (not NonDesign).</summary>
        public int FreeDesignElementCount => ActiveNonDesign.Count(nd => !nd);

        /// <summary>Resolution and voxelization notices (thin walls, empty inputs).</summary>
        public IReadOnlyList<string> Warnings { get; }

        internal NodeLookup Nodes => _nodes;

        public int ElementDense(int i, int j, int k) => i + Nx * (j + Ny * k);

        /// <summary>Active voxel (dense element index).</summary>
        public bool IsActive(int denseElement) => _active[denseElement];

        /// <summary>NonDesign voxel (dense element index).</summary>
        public bool IsNonDesign(int denseElement) => _nonDesign[denseElement];

        /// <summary>FluidVoid / KeepOut voxel inside the grid (its faces are "wetted" for pressure loads).</summary>
        public bool IsExcluded(int denseElement) => _excluded != null && _excluded[denseElement];

        /// <summary>Node id at grid node (i, j, k), or −1 when no active voxel touches it.</summary>
        public int NodeId(int i, int j, int k) => _nodes.Find(i, j, k);

        /// <summary>Grid indices (i, j, k) of a node id.</summary>
        public (int I, int J, int K) NodeIndices(int node)
        {
            int d = _nodes.NodeDense[node];
            int nnx = Nx + 1, nny = Ny + 1;
            return (d % nnx, d / nnx % nny, d / (nnx * nny));
        }

        /// <summary>Build-frame position (mm) of a node id.</summary>
        public void NodePositionBuild(int node, Span<double> p)
        {
            (int i, int j, int k) = NodeIndices(node);
            p[0] = Origin[0] + i * VoxelSizeMm;
            p[1] = Origin[1] + j * VoxelSizeMm;
            p[2] = Origin[2] + k * VoxelSizeMm;
        }

        /// <summary>World position (mm) of a node id.</summary>
        public void NodePositionWorld(int node, Span<double> p)
        {
            Span<double> b = stackalloc double[3];
            NodePositionBuild(node, b);
            BuildFrame.ToWorld(BuildRotation, b[0], b[1], b[2], p);
        }

        /// <summary>World position (mm) of the centre of the active voxel <paramref name="activeIndex"/>.</summary>
        public void VoxelCenterWorld(int activeIndex, Span<double> p)
        {
            int e = ActiveElements[activeIndex];
            int i = e % Nx, j = e / Nx % Ny, k = e / (Nx * Ny);
            BuildFrame.ToWorld(BuildRotation,
                Origin[0] + (i + 0.5) * VoxelSizeMm,
                Origin[1] + (j + 0.5) * VoxelSizeMm,
                Origin[2] + (k + 0.5) * VoxelSizeMm, p);
        }

        /// <summary>
        /// WP 7.5-FEM.2B: the same grid (same active voxels, node numbering and exclusions) with the free design voxels whose
        /// centre lies inside one of the world spheres <paramref name="regions"/> additionally fixed as NonDesign (solid).
        /// Only free design voxels are affected: FluidVoid / KeepOut voxels are not active and can never be reinforced.
        /// Returns this grid unchanged when no voxel is hit.
        /// </summary>
        public VoxelGrid WithReinforcement(IReadOnlyList<(double X, double Y, double Z, double RadiusMm)> regions, out int reinforcedVoxels)
        {
            ArgumentNullException.ThrowIfNull(regions);
            reinforcedVoxels = 0;
            if (regions.Count == 0) return this;
            foreach (var r in regions)
                if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Z) || !double.IsFinite(r.RadiusMm) || r.RadiusMm <= 0.0)
                    throw new InvalidOperationException("[CONFIG] Reinforcement regions need finite world coordinates and a radius > 0 mm.");

            int n = Nx * Ny * Nz;
            var nd = new VoxelMask(n);
            nd.Or(_nonDesign);
            Span<double> c = stackalloc double[3];
            for (int a = 0; a < ActiveElements.Length; a++)
            {
                if (ActiveNonDesign[a]) continue;
                VoxelCenterWorld(a, c);
                foreach (var r in regions)
                {
                    double dx = c[0] - r.X, dy = c[1] - r.Y, dz = c[2] - r.Z;
                    if (dx * dx + dy * dy + dz * dz <= r.RadiusMm * r.RadiusMm)
                    {
                        nd[ActiveElements[a]] = true;
                        reinforcedVoxels++;
                        break;
                    }
                }
            }
            if (reinforcedVoxels == 0) return this;
            var active = new VoxelMask(n);
            active.Or(_active);
            return new VoxelGrid(Nx, Ny, Nz, (double[])Origin.Clone(), VoxelSizeMm, BuildRotation, active, nd, _excluded, Warnings);
        }

        /// <summary>
        /// Grid from explicit voxel masks (dense element order). <paramref name="active"/> is intersected with
        /// ¬<paramref name="excluded"/>; <paramref name="nonDesign"/> voxels are forced active.
        /// </summary>
        public static VoxelGrid FromMasks(
            int nx, int ny, int nz,
            double[] originBuild,
            double voxelSizeMm,
            double[,]? buildRotation,
            bool[] active,
            bool[]? nonDesign = null,
            bool[]? excluded = null,
            IReadOnlyList<string>? warnings = null)
        {
            ArgumentNullException.ThrowIfNull(active);
            return FromMasks(nx, ny, nz, originBuild, voxelSizeMm, buildRotation,
                VoxelMask.FromBools(active),
                nonDesign != null ? VoxelMask.FromBools(nonDesign) : null,
                excluded != null ? VoxelMask.FromBools(excluded) : null,
                warnings);
        }

        /// <summary>Grid from bit-set voxel masks (dense element order); the masks are taken over (not copied).</summary>
        public static VoxelGrid FromMasks(
            int nx, int ny, int nz,
            double[] originBuild,
            double voxelSizeMm,
            double[,]? buildRotation,
            VoxelMask active,
            VoxelMask? nonDesign,
            VoxelMask? excluded,
            IReadOnlyList<string>? warnings = null)
        {
            if (nx < 1 || ny < 1 || nz < 1)
                throw new ArgumentOutOfRangeException(nameof(nx), "Voxel grid dimensions must be >= 1.");
            if (!double.IsFinite(voxelSizeMm) || voxelSizeMm <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), $"[CONFIG] VoxelSizeMm must be finite and > 0 (got {voxelSizeMm}).");
            ArgumentNullException.ThrowIfNull(originBuild);
            ArgumentNullException.ThrowIfNull(active);
            int n = checked(nx * ny * nz);
            if (active.Length != n) throw new ArgumentException("Active mask length must be Nx*Ny*Nz.", nameof(active));
            if (nonDesign != null && nonDesign.Length != n) throw new ArgumentException("NonDesign mask length must be Nx*Ny*Nz.", nameof(nonDesign));
            if (excluded != null && excluded.Length != n) throw new ArgumentException("Excluded mask length must be Nx*Ny*Nz.", nameof(excluded));

            var nd = nonDesign ?? new VoxelMask(n);
            if (nonDesign != null || excluded != null)
            {
                for (int e = 0; e < n; e++)
                {
                    bool ex = excluded != null && excluded[e];
                    bool isNd = nd[e] && !ex;
                    nd[e] = isNd;
                    active[e] = (active[e] || isNd) && !ex;
                }
            }

            double[,] r = buildRotation ?? BuildFrame.ComputeRotation(null);
            return new VoxelGrid(nx, ny, nz, (double[])originBuild.Clone(), voxelSizeMm, r, active, nd, excluded, warnings ?? Array.Empty<string>());
        }

        /// <summary>
        /// Voxelizes the design domain from watertight STLs (world mm) at voxel centres in the build frame of
        /// <paramref name="buildDirection"/> with the deterministic winding-number voxelizer (<see cref="StlVoxelizer"/>).
        /// The grid box is the build-frame bounding box of envelope ∪ NonDesign. A NonDesign wall thinner than one voxel
        /// is an error (or a warning with <see cref="ThinWallPolicy.Warn"/>); thinner than two voxels gives a warning.
        /// </summary>
        public static VoxelGrid FromStl(
            IReadOnlyList<StlTriangle> designEnvelope,
            double voxelSizeMm,
            IReadOnlyList<double>? buildDirection = null,
            IReadOnlyList<StlTriangle>? nonDesign = null,
            IReadOnlyList<StlTriangle>? fluidVoid = null,
            IReadOnlyList<StlTriangle>? keepOut = null,
            ThinWallPolicy thinWallPolicy = ThinWallPolicy.Error)
        {
            ArgumentNullException.ThrowIfNull(designEnvelope);
            if (designEnvelope.Count == 0)
                throw new InvalidOperationException("[CONFIG] The design envelope STL has no triangles.");
            if (!double.IsFinite(voxelSizeMm) || voxelSizeMm <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), $"[CONFIG] VoxelSizeMm must be finite and > 0 (got {voxelSizeMm}).");

            var warnings = new List<string>();
            double[,] r = BuildFrame.ComputeRotation(buildDirection);
            double h = voxelSizeMm;

            var min = new double[] { double.MaxValue, double.MaxValue, double.MaxValue };
            var max = new double[] { double.MinValue, double.MinValue, double.MinValue };
            ExtendBounds(designEnvelope, r, min, max);
            if (nonDesign is { Count: > 0 }) ExtendBounds(nonDesign, r, min, max);

            int nx = Math.Max(1, (int)Math.Ceiling((max[0] - min[0]) / h - 1e-9));
            int ny = Math.Max(1, (int)Math.Ceiling((max[1] - min[1]) / h - 1e-9));
            int nz = Math.Max(1, (int)Math.Ceiling((max[2] - min[2]) / h - 1e-9));
            long total = (long)nx * ny * nz;
            if (total > 1_000_000_000L)
                throw new InvalidOperationException(
                    FormattableString.Invariant($"[CONFIG] Voxel grid {nx} x {ny} x {nz} ({total:N0} voxels) at VoxelSizeMm = {h:G4} mm is too large; increase VoxelSizeMm."));

            double[] origin = { min[0], min[1], min[2] };
            VoxelMask env = StlVoxelizer.VoxelizeMask(designEnvelope, r, origin, h, nx, ny, nz);
            VoxelMask? nd = null;
            if (nonDesign is { Count: > 0 })
            {
                nd = StlVoxelizer.VoxelizeMask(nonDesign, r, origin, h, nx, ny, nz);
                if (nd.Count() == 0)
                {
                    string msg = FormattableString.Invariant(
                        $"VoxelSizeMm = {h:G4} mm resolves no voxel of the NonDesign geometry ({nonDesign.Count} triangles): every NonDesign wall is thinner than the voxel grid.");
                    if (thinWallPolicy == ThinWallPolicy.Error)
                        throw new InvalidOperationException($"[CONFIG] {msg} Reduce VoxelSizeMm.");
                    warnings.Add(msg);
                }
                CheckThinWalls(nonDesign, h, thinWallPolicy, warnings);
            }

            VoxelMask? excluded = null;
            if (fluidVoid is { Count: > 0 })
                excluded = StlVoxelizer.VoxelizeMask(fluidVoid, r, origin, h, nx, ny, nz);
            if (keepOut is { Count: > 0 })
            {
                VoxelMask ko = StlVoxelizer.VoxelizeMask(keepOut, r, origin, h, nx, ny, nz);
                if (excluded == null) excluded = ko;
                else excluded.Or(ko);
            }

            return FromMasks(nx, ny, nz, origin, h, r, env, nd, excluded, warnings);
        }

        /// <summary>
        /// Thin-wall resolution check of the NonDesign geometry (inward ray casting, 5th percentile wall thickness):
        /// t_min &lt; h cannot be represented (error, or warning with <see cref="ThinWallPolicy.Warn"/>); t_min &lt; 2h is
        /// resolved by a single voxel layer only (warning).
        /// </summary>
        public static double? CheckThinWalls(IReadOnlyList<StlTriangle> nonDesign, double voxelSizeMm, ThinWallPolicy policy, List<string> warnings)
        {
            ArgumentNullException.ThrowIfNull(nonDesign);
            ArgumentNullException.ThrowIfNull(warnings);
            if (nonDesign.Count == 0) return null;
            double tMin = WallThicknessEstimator.Analyze(nonDesign).MinWallThicknessMm;
            if (!(tMin > 0.0) || !double.IsFinite(tMin)) return null;

            if (tMin < voxelSizeMm)
            {
                string msg = FormattableString.Invariant(
                    $"VoxelSizeMm = {voxelSizeMm:G4} mm cannot resolve the thinnest NonDesign wall (t_min = {tMin:G4} mm < one voxel).");
                if (policy == ThinWallPolicy.Error)
                    throw new InvalidOperationException($"[CONFIG] {msg} Reduce VoxelSizeMm to <= {tMin / 2.0:G4} mm (two voxels through the wall).");
                warnings.Add(msg + " [EXPLORATION]");
            }
            else if (tMin < 2.0 * voxelSizeMm)
            {
                warnings.Add(FormattableString.Invariant(
                    $"The thinnest NonDesign wall (t_min = {tMin:G4} mm) is resolved by fewer than two voxels at VoxelSizeMm = {voxelSizeMm:G4} mm."));
            }
            return tMin;
        }

        private static void ExtendBounds(IReadOnlyList<StlTriangle> tris, double[,] r, double[] min, double[] max)
        {
            Span<double> p = stackalloc double[3];
            foreach (StlTriangle t in tris)
            {
                for (int v = 0; v < 3; v++)
                {
                    Vector3 q = v == 0 ? t.A : v == 1 ? t.B : t.C;
                    BuildFrame.ToBuild(r, q.X, q.Y, q.Z, p);
                    for (int d = 0; d < 3; d++)
                    {
                        if (p[d] < min[d]) min[d] = p[d];
                        if (p[d] > max[d]) max[d] = p[d];
                    }
                }
            }
        }
    }

    /// <summary>
    /// Deterministic pure C# voxelizer: inside test of a closed triangle surface at the voxel centres by the
    /// winding number along +Z rays (signed crossings). Unions of overlapping closed shells (winding ≥ 1), inverted
    /// shells (winding −1) and cavities (winding 0) are handled without any external dependency. Ray columns are
    /// shifted by a tiny irrational fraction of h for the crossing test only, so a ray never hits a shared edge or vertex.
    /// The grid is processed in bands of Y rows, so the temporary crossing counters stay small.
    /// </summary>
    public static class StlVoxelizer
    {
        private const int MaxCounterEntries = 8_000_000;

        /// <summary>Inside mask at the voxel centres (dense element order), as <c>bool[]</c>.</summary>
        public static bool[] Voxelize(IReadOnlyList<StlTriangle> triangles, double[,] rotation, double[] origin, double h, int nx, int ny, int nz)
        {
            VoxelMask m = VoxelizeMask(triangles, rotation, origin, h, nx, ny, nz);
            var inside = new bool[m.Length];
            for (int i = 0; i < inside.Length; i++) inside[i] = m[i];
            return inside;
        }

        /// <summary>Inside mask at the voxel centres (dense element order) as a bit set.</summary>
        public static VoxelMask VoxelizeMask(IReadOnlyList<StlTriangle> triangles, double[,] rotation, double[] origin, double h, int nx, int ny, int nz)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            ArgumentNullException.ThrowIfNull(rotation);
            ArgumentNullException.ThrowIfNull(origin);
            var inside = new VoxelMask(checked(nx * ny * nz));
            double ox = origin[0] + h * 1e-6 * (Math.Sqrt(2.0) - 1.0);
            double oy = origin[1] + h * 1e-6 * (Math.Sqrt(3.0) - 1.0);

            // triangles in the build frame (x, y, z per vertex), ray-parallel ones dropped
            var tri = new List<double>(triangles.Count * 9);
            Span<double> p = stackalloc double[3];
            foreach (StlTriangle t in triangles)
            {
                int start = tri.Count;
                for (int v = 0; v < 3; v++)
                {
                    Vector3 q = v == 0 ? t.A : v == 1 ? t.B : t.C;
                    BuildFrame.ToBuild(rotation, q.X, q.Y, q.Z, p);
                    tri.Add(p[0]); tri.Add(p[1]); tri.Add(p[2]);
                }
                double area2 = (tri[start + 3] - tri[start]) * (tri[start + 7] - tri[start + 1]) - (tri[start + 4] - tri[start + 1]) * (tri[start + 6] - tri[start]);
                if (Math.Abs(area2) <= 1e-14 * h * h) tri.RemoveRange(start, 9);
            }
            double[] tv = tri.ToArray();
            int nt = tv.Length / 9;

            int bandRows = Math.Max(1, Math.Min(ny, MaxCounterEntries / Math.Max(1, nx * (nz + 1))));
            var winding = new short[checked(nx * bandRows * (nz + 1))];
            for (int jBand = 0; jBand < ny; jBand += bandRows)
            {
                int jEnd = Math.Min(ny, jBand + bandRows);
                Array.Clear(winding);
                for (int t = 0; t < nt; t++)
                {
                    int o = 9 * t;
                    double ax = tv[o], ay = tv[o + 1], az = tv[o + 2];
                    double bx = tv[o + 3], by = tv[o + 4], bz = tv[o + 5];
                    double cx = tv[o + 6], cy = tv[o + 7], cz = tv[o + 8];
                    double ymin = Math.Min(ay, Math.Min(by, cy)), ymax = Math.Max(ay, Math.Max(by, cy));
                    int j0 = Math.Max(jBand, (int)Math.Ceiling((ymin - oy) / h - 0.5));
                    int j1 = Math.Min(jEnd - 1, (int)Math.Floor((ymax - oy) / h - 0.5));
                    if (j0 > j1) continue;
                    double area2 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                    short sign = (short)(area2 > 0 ? 1 : -1); // +1: outward normal points up (ray leaves the solid)
                    double xmin = Math.Min(ax, Math.Min(bx, cx)), xmax = Math.Max(ax, Math.Max(bx, cx));
                    int i0 = Math.Max(0, (int)Math.Ceiling((xmin - ox) / h - 0.5));
                    int i1 = Math.Min(nx - 1, (int)Math.Floor((xmax - ox) / h - 0.5));
                    for (int j = j0; j <= j1; j++)
                    {
                        double py = oy + (j + 0.5) * h;
                        for (int i = i0; i <= i1; i++)
                        {
                            double px = ox + (i + 0.5) * h;
                            double w0 = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area2;
                            double w1 = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area2;
                            double w2 = 1.0 - w0 - w1;
                            if (w0 < 0.0 || w1 < 0.0 || w2 < 0.0) continue;
                            double z = w0 * az + w1 * bz + w2 * cz;
                            // first voxel centre strictly above the crossing
                            double kf = (z - origin[2]) / h - 0.5;
                            int k = kf < 0 ? 0 : (int)Math.Floor(kf) + 1;
                            if (k > nz) k = nz;
                            // an upward-facing surface (sign +1) is left by the ray: winding −1 above it
                            winding[(i + nx * (j - jBand)) * (nz + 1) + k] -= sign;
                        }
                    }
                }

                for (int j = jBand; j < jEnd; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int col = (i + nx * (j - jBand)) * (nz + 1);
                        int w = 0;
                        for (int k = 0; k < nz; k++)
                        {
                            w += winding[col + k];
                            if (w != 0) inside[i + nx * (j + ny * k)] = true;
                        }
                    }
            }
            return inside;
        }
    }
}
