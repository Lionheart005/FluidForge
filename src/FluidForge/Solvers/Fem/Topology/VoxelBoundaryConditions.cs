using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>
    /// Outer faces of the active voxel domain: faces between an active voxel and an inactive voxel (or the grid border).
    /// Every face has the area h²; <see cref="Wetted"/> marks faces whose neighbour is a FluidVoid / KeepOut voxel.
    /// </summary>
    public sealed class VoxelBoundaryFaces
    {
        private VoxelBoundaryFaces(int[] nodes, sbyte[] normalAxis, bool[] wetted, bool[] onBoundary)
        {
            FaceNodes = nodes;
            NormalAxisSigned = normalAxis;
            Wetted = wetted;
            NodeOnBoundary = onBoundary;
        }

        /// <summary>4 node ids per face.</summary>
        public int[] FaceNodes { get; }

        /// <summary>Outward normal per face in the build frame, encoded as ±(axis + 1).</summary>
        public sbyte[] NormalAxisSigned { get; }

        /// <summary>True when the neighbour voxel is FluidVoid or KeepOut.</summary>
        public bool[] Wetted { get; }

        /// <summary>Node id → lies on at least one boundary face.</summary>
        public bool[] NodeOnBoundary { get; }

        public int Count => Wetted.Length;

        /// <summary>Collects all boundary faces in deterministic order (active elements ascending, then −x, +x, −y, +y, −z, +z).</summary>
        public static VoxelBoundaryFaces Compute(VoxelGrid grid)
        {
            ArgumentNullException.ThrowIfNull(grid);
            var nodes = new List<int>();
            var normals = new List<sbyte>();
            var wetted = new List<bool>();
            var onBoundary = new bool[grid.NodeCount];
            int nx = grid.Nx, ny = grid.Ny, nz = grid.Nz;
            Span<int> quad = stackalloc int[4];

            for (int a = 0; a < grid.ActiveElements.Length; a++)
            {
                int e = grid.ActiveElements[a];
                int i = e % nx, j = e / nx % ny, k = e / (nx * ny);
                for (int axis = 0; axis < 3; axis++)
                {
                    for (int s = 0; s < 2; s++)
                    {
                        int sign = s == 0 ? -1 : 1;
                        int ni = i + (axis == 0 ? sign : 0), nj = j + (axis == 1 ? sign : 0), nk = k + (axis == 2 ? sign : 0);
                        bool inside = ni >= 0 && ni < nx && nj >= 0 && nj < ny && nk >= 0 && nk < nz;
                        int neighbour = inside ? grid.ElementDense(ni, nj, nk) : -1;
                        if (inside && grid.IsActive(neighbour)) continue;

                        int q = 0;
                        for (int c = 0; c < 8; c++)
                        {
                            int off = axis == 0 ? (c & 1) : axis == 1 ? ((c >> 1) & 1) : ((c >> 2) & 1);
                            if (off == s) quad[q++] = grid.ElementNodes[8 * a + c];
                        }
                        for (int c = 0; c < 4; c++)
                        {
                            nodes.Add(quad[c]);
                            onBoundary[quad[c]] = true;
                        }
                        normals.Add((sbyte)(sign * (axis + 1)));
                        wetted.Add(inside && grid.IsExcluded(neighbour));
                    }
                }
            }
            return new VoxelBoundaryFaces(nodes.ToArray(), normals.ToArray(), wetted.ToArray(), onBoundary);
        }
    }

    /// <summary>
    /// One load case on the voxel grid (build frame): design-independent surface loads, supported DOFs and the
    /// self-weight acceleration. The design-dependent self-weight ρ g h³ ξ_e / 8 per corner node is added by
    /// <see cref="AssembleLoad"/>.
    /// </summary>
    public sealed class VoxelLoadCase
    {
        internal VoxelLoadCase(
            string name, double weight, double[] surfaceLoad, bool[] fixedDofs, double[] gravityBuild,
            double densityTonnePerMm3, IReadOnlyList<string> warnings)
        {
            Name = name;
            Weight = weight;
            SurfaceLoad = surfaceLoad;
            FixedDofs = fixedDofs;
            GravityBuildMmS2 = gravityBuild;
            DensityTonnePerMm3 = densityTonnePerMm3;
            Warnings = warnings;
            FixedDofCount = fixedDofs.Count(f => f);
        }

        public string Name { get; }

        /// <summary>Weight of the load case in multi-load objectives (&gt; 0).</summary>
        public double Weight { get; }

        /// <summary>TotalForce and Pressure nodal forces (N, build frame, 3 per node).</summary>
        public double[] SurfaceLoad { get; }

        /// <summary>Supported DOFs (Fixed, Pinned: all three; Sliding: the axis along the slide normal).</summary>
        public bool[] FixedDofs { get; }

        public int FixedDofCount { get; }

        /// <summary>Gravity in the build frame (mm/s²); zero when the load case has no self-weight.</summary>
        public double[] GravityBuildMmS2 { get; }

        /// <summary>Material density in tonne/mm³ (N = t · mm/s²).</summary>
        public double DensityTonnePerMm3 { get; }

        public bool HasSelfWeight => GravityBuildMmS2.Any(g => g != 0.0);

        public IReadOnlyList<string> Warnings { get; }

        /// <summary>
        /// Full load vector f = f_surface + f_gravity(ξ) with f_gravity = ρ g h³ ξ_e / 8 at each of the 8 corner nodes
        /// (exact for the 8-node element under a uniform body force). <paramref name="elementDensity"/> holds ξ per
        /// active element (<c>null</c> = solid).
        /// </summary>
        public double[] AssembleLoad(VoxelGrid grid, ReadOnlySpan<double> elementDensity = default)
        {
            ArgumentNullException.ThrowIfNull(grid);
            var f = (double[])SurfaceLoad.Clone();
            AddSelfWeight(grid, elementDensity, f);
            return f;
        }

        /// <summary>Adds the design-dependent self-weight to <paramref name="f"/> (sequential, deterministic order).</summary>
        public void AddSelfWeight(VoxelGrid grid, ReadOnlySpan<double> elementDensity, double[] f)
        {
            if (!HasSelfWeight) return;
            if (!elementDensity.IsEmpty && elementDensity.Length != grid.ActiveElementCount)
                throw new ArgumentException("Element density length must equal the number of active voxels.", nameof(elementDensity));
            double h = grid.VoxelSizeMm;
            double m8 = DensityTonnePerMm3 * h * h * h / 8.0;
            double gx = GravityBuildMmS2[0] * m8, gy = GravityBuildMmS2[1] * m8, gz = GravityBuildMmS2[2] * m8;
            int[] en = grid.ElementNodes;
            for (int a = 0; a < grid.ActiveElementCount; a++)
            {
                double xi = elementDensity.IsEmpty ? 1.0 : elementDensity[a];
                for (int c = 0; c < 8; c++)
                {
                    int n = en[8 * a + c];
                    f[3 * n] += xi * gx;
                    f[3 * n + 1] += xi * gy;
                    f[3 * n + 2] += xi * gz;
                }
            }
        }
    }

    /// <summary>
    /// Supports and loads of the native grower, with the same semantics as the CalculiX deck and the legacy grower:
    /// <list type="bullet">
    /// <item>zones are matched at the voxel nodes with a tolerance of 0.6 h (voxel nodes never lie exactly on the STL surface);</item>
    /// <item>a boundary face belongs to a zone when all 4 corner nodes match;</item>
    /// <item><c>Fixed</c> / <c>Pinned</c>: all translations of the matched boundary nodes; <c>Sliding</c>: the DOF along the
    /// slide normal, which must be aligned with a voxel axis in the build frame (oblique normals are rejected, not rounded);</item>
    /// <item><c>TotalForce</c>: area-weighted over the zone faces (uniform over matched boundary nodes if no complete face);</item>
    /// <item><c>Pressure</c> p: force p h² per zone face along −n_out (into the solid), ¼ per corner node; if the zone touches
    /// FluidVoid / KeepOut voxels, only those wetted faces are loaded;</item>
    /// <item><c>GravityMmS2</c>: design-dependent self-weight (<see cref="VoxelLoadCase.AssembleLoad"/>).</item>
    /// </list>
    /// <c>Moment</c>, <c>RemoteForce</c> and <c>Centrifugal</c> are rejected with replacement instructions
    /// (<see cref="RejectUnsupportedLoads"/>).
    /// </summary>
    public static class VoxelBoundaryConditions
    {
        /// <summary>Zone tolerance in voxels.</summary>
        public const double ZoneToleranceVoxels = 0.6;

        /// <summary>
        /// Rejects loads the voxel model cannot represent (<c>Moment</c>, <c>RemoteForce</c>, <c>Centrifugal</c>, CFD pressure
        /// fields) with actionable replacement instructions instead of silently dropping them.
        /// </summary>
        public static void RejectUnsupportedLoads(FemOptions femOptions)
        {
            ArgumentNullException.ThrowIfNull(femOptions);
            VoxelSimpTopologyOptimizer.RejectUnsupportedLoads(femOptions);
            foreach (FemLoadCaseSpec loadCase in femOptions.GetEffectiveLoadCases())
            {
                FemBoundaryConditionSpec? field = loadCase.BoundaryConditions.Find(bc => bc.Type == FemBoundaryConditionType.Pressure && bc.LoadSource == FemLoadSource.CfdSurfacePressureField);
                if (field != null)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] The native voxel grower cannot map the CFD surface pressure field on zone '{field.Zone}' (load case '{loadCase.Name}'). "
                        + "Give the topology step its own FEM options file via \"LoadCaseRef\" and replace the field by a constant PressureMPa "
                        + "(e.g. the area-weighted mean wall pressure, or \"LoadFromMetrics\" with the CFD pressure metric); keep the field in the CalculiX check step.");
                }
            }
        }

        /// <summary>Builds every effective load case of <paramref name="femOptions"/> (metric loads must already be resolved).</summary>
        public static IReadOnlyList<VoxelLoadCase> Build(
            VoxelGrid grid,
            FemOptions femOptions,
            IReadOnlyList<BoundaryZoneSpec> zones,
            VoxelBoundaryFaces? faces = null)
        {
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(femOptions);
            RejectUnsupportedLoads(femOptions);
            ResolvedFemMaterial material = femOptions.Material.ResolveEffective();
            faces ??= VoxelBoundaryFaces.Compute(grid);
            var cache = new ZoneNodeCache(grid, zones);
            return femOptions.GetEffectiveLoadCases()
                .Select(lc => BuildLoadCase(grid, lc, zones, material.DensityTonnePerMm3, faces, cache))
                .ToList();
        }

        /// <summary>Builds one load case (supports, surface loads, self-weight acceleration) in the build frame.</summary>
        public static VoxelLoadCase BuildLoadCase(
            VoxelGrid grid,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<BoundaryZoneSpec> zones,
            double densityTonnePerMm3,
            VoxelBoundaryFaces? faces = null)
            => BuildLoadCase(grid, loadCase, zones, densityTonnePerMm3, faces ?? VoxelBoundaryFaces.Compute(grid), new ZoneNodeCache(grid, zones));

        private static VoxelLoadCase BuildLoadCase(
            VoxelGrid grid,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<BoundaryZoneSpec> zones,
            double densityTonnePerMm3,
            VoxelBoundaryFaces faces,
            ZoneNodeCache cache)
        {
            ArgumentNullException.ThrowIfNull(loadCase);
            string caseName = string.IsNullOrWhiteSpace(loadCase.Name) ? "Default" : loadCase.Name;
            if (loadCase.Centrifugal is { Rpm: > 0.0 } || loadCase.BoundaryConditions.Any(bc => bc.IsCoupling))
                throw new InvalidOperationException(VoxelSimpTopologyOptimizer.BuildUnsupportedLoadMessage(
                    caseName, loadCase.BoundaryConditions.FirstOrDefault(bc => bc.IsCoupling), centrifugal: loadCase.Centrifugal is { Rpm: > 0.0 }));
            if (!double.IsFinite(loadCase.Weight) || loadCase.Weight <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Load case '{caseName}': Weight must be finite and > 0 (got {loadCase.Weight}).");

            double[,] r = grid.BuildRotation;
            var f = new double[grid.DofCount];
            var fixedDofs = new bool[grid.DofCount];
            var warnings = new List<string>();
            int nFaces = faces.Count;
            Span<double> v = stackalloc double[3];

            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
            {
                if (string.IsNullOrWhiteSpace(bc.Zone))
                    throw new InvalidOperationException($"[CONFIG] Load case '{caseName}': a {bc.Type} boundary condition has no Zone.");
                bool[] matched = cache.Match(bc.Zone);
                var surfNodes = new List<int>();
                for (int n = 0; n < grid.NodeCount; n++)
                    if (matched[n] && faces.NodeOnBoundary[n]) surfNodes.Add(n);
                if (surfNodes.Count == 0)
                    throw new InvalidOperationException(
                        $"[CONFIG] Boundary zone '{bc.Zone}' (load case '{caseName}', {bc.Type}) matched 0 boundary nodes of the active voxel domain. Check the zone position or widen it.");

                var zoneFaces = new List<int>();
                for (int fi = 0; fi < nFaces; fi++)
                {
                    int b = 4 * fi;
                    if (matched[faces.FaceNodes[b]] && matched[faces.FaceNodes[b + 1]] && matched[faces.FaceNodes[b + 2]] && matched[faces.FaceNodes[b + 3]])
                        zoneFaces.Add(fi);
                }

                switch (bc.Type)
                {
                    case FemBoundaryConditionType.Fixed:
                    case FemBoundaryConditionType.Pinned:
                        foreach (int n in surfNodes)
                        {
                            fixedDofs[3 * n] = true;
                            fixedDofs[3 * n + 1] = true;
                            fixedDofs[3 * n + 2] = true;
                        }
                        break;

                    case FemBoundaryConditionType.Sliding:
                    {
                        double[] nw = bc.SlideNormal ?? new[] { 0.0, 0.0, 1.0 };
                        if (!FemOptions.IsFiniteVector3(nw) || FemOptions.Norm(nw) < 1e-12)
                            throw new InvalidOperationException($"[CONFIG] Sliding zone '{bc.Zone}' (load case '{caseName}') needs a finite, non-zero SlideNormal.");
                        BuildFrame.ToBuild(r, nw[0], nw[1], nw[2], v);
                        double norm = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
                        int axis = 0;
                        for (int d = 1; d < 3; d++)
                            if (Math.Abs(v[d]) > Math.Abs(v[axis])) axis = d;
                        double offAxis = Math.Sqrt(Math.Max(0.0, 1.0 - (v[axis] / norm) * (v[axis] / norm)));
                        if (offAxis > 1e-6)
                            throw new InvalidOperationException(
                                FormattableString.Invariant($"[CONFIG] Sliding zone '{bc.Zone}' (load case '{caseName}'): SlideNormal is not aligned with a voxel axis in the build frame (off-axis component {offAxis:G3}). ")
                                + "The voxel model cannot represent oblique sliding supports; use Fixed/Pinned for the topology step or align the build direction.");
                        foreach (int n in surfNodes)
                            fixedDofs[3 * n + axis] = true;
                        break;
                    }

                    case FemBoundaryConditionType.TotalForce:
                    {
                        if (!FemOptions.IsFiniteVector3(bc.ForceN))
                            throw new InvalidOperationException(
                                $"[CONFIG] TotalForce zone '{bc.Zone}' (load case '{caseName}') has no finite ForceN (resolve LoadFromMetrics before building the voxel loads).");
                        BuildFrame.ToBuild(r, bc.ForceN![0], bc.ForceN[1], bc.ForceN[2], v);
                        if (zoneFaces.Count > 0)
                        {
                            double s = 1.0 / (4.0 * zoneFaces.Count);
                            foreach (int fi in zoneFaces)
                                for (int c = 0; c < 4; c++)
                                {
                                    int n = faces.FaceNodes[4 * fi + c];
                                    for (int d = 0; d < 3; d++) f[3 * n + d] += v[d] * s;
                                }
                        }
                        else
                        {
                            warnings.Add($"TotalForce zone '{bc.Zone}' (load case '{caseName}') matched no complete boundary face: the force is spread uniformly over {surfNodes.Count} boundary nodes. Widen the zone.");
                            double s = 1.0 / surfNodes.Count;
                            foreach (int n in surfNodes)
                                for (int d = 0; d < 3; d++) f[3 * n + d] += v[d] * s;
                        }
                        break;
                    }

                    case FemBoundaryConditionType.Pressure:
                    {
                        if (!double.IsFinite(bc.PressureMPa))
                            throw new InvalidOperationException($"[CONFIG] Pressure zone '{bc.Zone}' (load case '{caseName}') has a non-finite PressureMPa.");
                        List<int> loaded = zoneFaces;
                        List<int> wet = zoneFaces.Where(fi => faces.Wetted[fi]).ToList();
                        if (wet.Count > 0) loaded = wet;
                        if (loaded.Count == 0)
                            throw new InvalidOperationException($"[CONFIG] Pressure zone '{bc.Zone}' (load case '{caseName}') matched 0 boundary faces of the active voxel domain.");
                        double h = grid.VoxelSizeMm;
                        double perCorner = bc.PressureMPa * h * h / 4.0;
                        foreach (int fi in loaded)
                        {
                            int code = faces.NormalAxisSigned[fi];
                            int axis = Math.Abs(code) - 1;
                            double sign = code > 0 ? 1.0 : -1.0;
                            for (int c = 0; c < 4; c++)
                            {
                                int n = faces.FaceNodes[4 * fi + c];
                                f[3 * n + axis] -= sign * perCorner; // along −n_out, into the solid
                            }
                        }
                        break;
                    }

                    default:
                        throw new InvalidOperationException(VoxelSimpTopologyOptimizer.BuildUnsupportedLoadMessage(caseName, bc, centrifugal: false));
                }
            }

            for (int d = 0; d < 3; d++)
            {
                bool any = false;
                for (int i = d; i < fixedDofs.Length && !any; i += 3) any = fixedDofs[i];
                if (!any)
                    throw new InvalidOperationException(
                        $"[CONFIG] Load case '{caseName}' is under-constrained: no support acts along the build-frame {"XYZ"[d]} axis, so the voxel model has a rigid-body motion. Add Fixed/Pinned/Sliding supports.");
            }

            var gravity = new double[3];
            if (loadCase.GravityMmS2 != null)
            {
                if (!FemOptions.IsFiniteVector3(loadCase.GravityMmS2))
                    throw new InvalidOperationException($"[CONFIG] Load case '{caseName}': GravityMmS2 must be a finite vector [gx, gy, gz] in mm/s².");
                BuildFrame.ToBuild(r, loadCase.GravityMmS2[0], loadCase.GravityMmS2[1], loadCase.GravityMmS2[2], v);
                v.CopyTo(gravity);
                if (gravity.Any(g => g != 0.0) && !(densityTonnePerMm3 > 0.0))
                    throw new InvalidOperationException($"[CONFIG] Load case '{caseName}' has GravityMmS2 but the material density is not > 0.");
            }

            return new VoxelLoadCase(caseName, loadCase.Weight, f, fixedDofs, gravity, densityTonnePerMm3, warnings);
        }

        /// <summary>World-frame resultant of a build-frame nodal force vector.</summary>
        public static double[] ResultantWorld(VoxelGrid grid, ReadOnlySpan<double> forceBuild)
        {
            double fx = 0, fy = 0, fz = 0;
            for (int n = 0; n < forceBuild.Length / 3; n++)
            {
                fx += forceBuild[3 * n];
                fy += forceBuild[3 * n + 1];
                fz += forceBuild[3 * n + 2];
            }
            var w = new double[3];
            BuildFrame.ToWorld(grid.BuildRotation, fx, fy, fz, w);
            return w;
        }

        /// <summary>
        /// Zone matching at the voxel nodes in world coordinates with tolerance <see cref="ZoneToleranceVoxels"/> · h, following
        /// the <see cref="FemZoneMatcher"/> semantics of the CalculiX deck (HalfSpace: dot(p − origin, axis) ≥ −tol).
        /// </summary>
        internal sealed class ZoneNodeCache
        {
            private readonly VoxelGrid _grid;
            private readonly Dictionary<string, BoundaryZoneSpec> _zones;
            private readonly Dictionary<string, bool[]> _cache = new(StringComparer.Ordinal);

            public ZoneNodeCache(VoxelGrid grid, IReadOnlyList<BoundaryZoneSpec> zones)
            {
                _grid = grid;
                _zones = new Dictionary<string, BoundaryZoneSpec>(StringComparer.Ordinal);
                foreach (BoundaryZoneSpec z in zones ?? Array.Empty<BoundaryZoneSpec>())
                    _zones[z.Name] = z;
            }

            public bool[] Match(string zoneName)
            {
                if (_cache.TryGetValue(zoneName, out bool[]? hit))
                    return hit;
                if (!_zones.TryGetValue(zoneName, out BoundaryZoneSpec? zone))
                    throw new InvalidOperationException(
                        $"[CONFIG] Boundary condition references unknown zone '{zoneName}'. Known zones: {string.Join(", ", _zones.Keys.OrderBy(k => k, StringComparer.Ordinal))}.");

                double tol = ZoneToleranceVoxels * _grid.VoxelSizeMm;
                FemZoneMatcher.PatchStlIndex? patch = null;
                if (zone.Shape == BoundaryZoneShape.PatchStl)
                {
                    if (string.IsNullOrWhiteSpace(zone.PatchStlPath) || !File.Exists(zone.PatchStlPath))
                        throw new InvalidOperationException($"[CONFIG] PatchStl zone '{zone.Name}' has no readable PatchStlPath ('{zone.PatchStlPath}').");
                    IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(zone.PatchStlPath);
                    float patchTol = (float)Math.Max(zone.LengthMm > 0f ? zone.LengthMm : 0.25, _grid.VoxelSizeMm);
                    patch = new FemZoneMatcher.PatchStlIndex(tris, patchTol);
                }

                var matched = new bool[_grid.NodeCount];
                Span<double> p = stackalloc double[3];
                for (int n = 0; n < _grid.NodeCount; n++)
                {
                    _grid.NodePositionWorld(n, p);
                    var pt = new Vector3((float)p[0], (float)p[1], (float)p[2]);
                    matched[n] = patch != null ? patch.ContainsPoint(pt) : Contains(zone, p, tol);
                }
                _cache[zoneName] = matched;
                return matched;
            }

            private static bool Contains(BoundaryZoneSpec zone, ReadOnlySpan<double> p, double tol)
            {
                double rx = p[0] - zone.Origin.X, ry = p[1] - zone.Origin.Y, rz = p[2] - zone.Origin.Z;
                switch (zone.Shape)
                {
                    case BoundaryZoneShape.Box:
                    {
                        double hx = Math.Max(0.0, zone.SizeMm.X * 0.5) + tol;
                        double hy = Math.Max(0.0, zone.SizeMm.Y * 0.5) + tol;
                        double hz = Math.Max(0.0, zone.SizeMm.Z * 0.5) + tol;
                        if (zone.Axis.LengthSquared() > 1e-8f && zone.SecondaryAxis.LengthSquared() > 1e-8f)
                        {
                            Vector3 e1 = Vector3.Normalize(zone.Axis);
                            Vector3 e2Raw = zone.SecondaryAxis - Vector3.Dot(zone.SecondaryAxis, e1) * e1;
                            if (e2Raw.LengthSquared() > 1e-8f)
                            {
                                Vector3 e2 = Vector3.Normalize(e2Raw);
                                Vector3 e3 = Vector3.Cross(e1, e2);
                                return Math.Abs(rx * e1.X + ry * e1.Y + rz * e1.Z) <= hx
                                    && Math.Abs(rx * e2.X + ry * e2.Y + rz * e2.Z) <= hy
                                    && Math.Abs(rx * e3.X + ry * e3.Y + rz * e3.Z) <= hz;
                            }
                        }
                        return Math.Abs(rx) <= hx && Math.Abs(ry) <= hy && Math.Abs(rz) <= hz;
                    }
                    case BoundaryZoneShape.Cylinder:
                    case BoundaryZoneShape.Ring:
                    {
                        Vector3 ax = zone.Axis.LengthSquared() > 1e-8f ? Vector3.Normalize(zone.Axis) : Vector3.UnitZ;
                        double t = rx * ax.X + ry * ax.Y + rz * ax.Z;
                        if (zone.LengthMm > 0f)
                        {
                            bool inLength = zone.Shape == BoundaryZoneShape.Cylinder
                                ? t >= -tol && t <= zone.LengthMm + tol
                                : Math.Abs(t) <= zone.LengthMm * 0.5 + tol;
                            if (!inLength) return false;
                        }
                        double px = rx - t * ax.X, py = ry - t * ax.Y, pz = rz - t * ax.Z;
                        double rad = Math.Sqrt(px * px + py * py + pz * pz);
                        if (zone.RadiusMm > 0f && rad > zone.RadiusMm + tol) return false;
                        if (zone.InnerRadiusMm > 0f && rad < zone.InnerRadiusMm - tol) return false;
                        return true;
                    }
                    case BoundaryZoneShape.HalfSpace:
                    {
                        Vector3 nrm = zone.Axis.LengthSquared() > 1e-8f ? Vector3.Normalize(zone.Axis) : Vector3.UnitZ;
                        return rx * nrm.X + ry * nrm.Y + rz * nrm.Z >= -tol;
                    }
                    case BoundaryZoneShape.Plane:
                    {
                        Vector3 nrm = zone.Axis.LengthSquared() > 1e-8f ? Vector3.Normalize(zone.Axis) : Vector3.UnitZ;
                        double dist = rx * nrm.X + ry * nrm.Y + rz * nrm.Z;
                        double planeTol = Math.Max(zone.LengthMm > 0f ? zone.LengthMm : 0.05, tol);
                        if (Math.Abs(dist) > planeTol) return false;
                        if (zone.RadiusMm > 0f)
                        {
                            double px = rx - dist * nrm.X, py = ry - dist * nrm.Y, pz = rz - dist * nrm.Z;
                            if (Math.Sqrt(px * px + py * py + pz * pz) > zone.RadiusMm + tol) return false;
                        }
                        return true;
                    }
                    default:
                        throw new InvalidOperationException($"[CONFIG] Unsupported boundary zone shape '{zone.Shape}' for zone '{zone.Name}'.");
                }
            }
        }
    }
}
