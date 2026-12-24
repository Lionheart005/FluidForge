using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.SolidPart;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // =====================================================================================================
    //  O5 — shape descriptor. Everything in here is a pure MEASUREMENT: nothing is ever rejected because of these
    //  values. The hard gates (leak, inlet→outlet connectivity, min wall / min gap, watertightness, trapped volume)
    //  live in HeatExchangerPartAssembler. The descriptor feeds O9 (DiverseTopK) with a fixed-length feature vector.
    // =====================================================================================================

    /// <summary>
    /// Distribution of the local channel width of one fluid [mm].
    /// <para><b>Method (honest description):</b> the fluid bounds are sampled on a deterministic coarse 3D grid (cell centres,
    /// step = min(longest extent / 32, 0.4 · 2V/S) so that ≥ ~2.5 samples fall across a typical channel, but step ≥ voxel size
    /// and at most 96³ cells in total). For every grid point inside the fluid the wall distance d is taken from
    /// <c>Voxels.bClosestPointOnSurface</c>. Medial-axis candidates are inside points whose d is a local maximum (≥ both
    /// neighbours, outside neighbours count as d = 0) along at least one of the three grid axes; their local width is
    /// <c>2·d</c> (diameter of the inscribed sphere). If fewer than 8 medial candidates exist, all inside points are used
    /// (biased low, since off-centre points see a smaller distance). Channels narrower than the grid step may be missed
    /// entirely; then <see cref="SampleCount"/> = 0 and all values are 0.</para>
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public sealed record ChannelWidthDistribution
    {
        public float MinMm { get; init; }
        public float P10Mm { get; init; }
        public float MedianMm { get; init; }
        public float P90Mm { get; init; }
        public float MaxMm { get; init; }
        public float MeanMm { get; init; }
        public float StdDevMm { get; init; }
        public int SampleCount { get; init; }
        /// <summary>True when the medial-axis candidates were used, false for the all-inside-points fallback.</summary>
        public bool FromMedialAxis { get; init; }

        /// <summary>P10 / P90 (1 = perfectly uniform channel widths, → 0 = very uneven).</summary>
        public float UniformityRatio => P90Mm > 1e-6f ? P10Mm / P90Mm : 0f;

        public static ChannelWidthDistribution FromSamples(IReadOnlyList<float> widths, bool fromMedialAxis)
        {
            if (widths.Count == 0) return new ChannelWidthDistribution { FromMedialAxis = fromMedialAxis };
            float[] s = widths.OrderBy(w => w).ToArray();
            double mean = s.Average(w => (double)w);
            double var = s.Sum(w => (w - mean) * (w - mean)) / s.Length;
            return new ChannelWidthDistribution
            {
                MinMm = s[0],
                P10Mm = Percentile(s, 0.10),
                MedianMm = Percentile(s, 0.50),
                P90Mm = Percentile(s, 0.90),
                MaxMm = s[^1],
                MeanMm = (float)mean,
                StdDevMm = (float)Math.Sqrt(var),
                SampleCount = s.Length,
                FromMedialAxis = fromMedialAxis
            };
        }

        private static float Percentile(float[] sorted, double q)
        {
            double pos = q * (sorted.Length - 1);
            int lo = (int)Math.Floor(pos), hi = Math.Min(sorted.Length - 1, lo + 1);
            return (float)(sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]));
        }
    }

    /// <summary>Pure shape measurements of one fluid domain (no gate).</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public sealed record FluidShapeMetrics
    {
        /// <summary>"hot" / "cold" / "fluid".</summary>
        public string Name { get; init; } = "fluid";
        public float VolumeMm3 { get; init; }
        public float WettedSurfaceMm2 { get; init; }
        /// <summary>Wetted surface / volume [1/mm].</summary>
        public float SurfaceToVolumePerMm { get; init; }
        public ChannelWidthDistribution ChannelWidths { get; init; } = new();
        /// <summary>
        /// Smallest free fluid cross-section [mm²] over 20 equidistant planes perpendicular to the STRAIGHT line from the inlet
        /// to the outlet patch centroid (voxel point sampling, all passages cut by a plane are summed). Exact for axial
        /// through-flow; only an approximation for U-turn flow, lateral / oblique ports or strongly curved paths, where the
        /// planes cut the channel obliquely or several times. Falls back to the envelope flow direction when a port is missing.
        /// 0 when not measurable. Measurement only, never a gate.
        /// </summary>
        public float MinCrossSectionMm2 { get; init; }
        /// <summary>
        /// Mean absolute curvature [1/mm] of the fluid surface mesh: Σ(edge length · dihedral angle) / (2 · area) over all
        /// manifold edges (discrete integral of the mean curvature; = 1/R for a sphere). Includes voxel staircase noise —
        /// compare values only at equal voxel size.
        /// </summary>
        public float MeanAbsCurvaturePerMm { get; init; }
        /// <summary>
        /// Detour factor ≥ 1: shortest 26-neighbour path on the coarse inside grid from inlet to outlet centroid / straight
        /// distance. NaN if no inlet/outlet patch or no path on the coarse grid.
        /// </summary>
        public float Tortuosity { get; init; } = float.NaN;
        /// <summary>
        /// Number of independent loops (handles) of the fluid surface: Σ over closed shells of genus = (2·shells − χ) / 2 with
        /// χ = V − E + F (exact for closed 2-manifolds). A straight or branching tree-like channel gives 0; every additional
        /// passage that re-joins (parallel channels between common manifolds, TPMS cells) adds 1.
        /// <b>−1 = non-manifold mesh</b> (an edge shared by more than two triangles): genus not determinable; the feature vector
        /// then carries NaN for this entry.
        /// </summary>
        public int BranchCount { get; init; }
        /// <summary>Area-weighted inlet patch centroid (NaN when no inlet triangles).</summary>
        [JsonIgnore] public Vector3 InletCentroid { get; init; } = new(float.NaN);
        [JsonIgnore] public Vector3 OutletCentroid { get; init; } = new(float.NaN);
    }

    /// <summary>
    /// Shape descriptor of a (single- or two-fluid) heat-exchanger geometry: pure measurements, never a gate.
    /// <see cref="FeatureVector"/> has a fixed length (<see cref="FeatureCount"/>) so that O9 (DiverseTopK) can compare any shapes.
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public sealed record TwoFluidShapeDescriptor
    {
        /// <summary>Per-fluid features × 2 fluid slots + 2 global features.</summary>
        public const int PerFluidFeatureCount = 8;
        public const int FeatureCount = 2 * PerFluidFeatureCount + 2;

        public IReadOnlyList<FluidShapeMetrics> Fluids { get; init; } = Array.Empty<FluidShapeMetrics>();
        /// <summary>Total wetted surface of all fluids / total fluid volume [1/mm].</summary>
        public float TotalSurfaceToVolumePerMm { get; init; }
        /// <summary>Solid volume / (solid + fluid volume).</summary>
        public float SolidVolumeFraction { get; init; }
        /// <summary>Unsupported overhang area / solid surface (measured even when the overhang gate is disabled).</summary>
        public float OverhangAreaFraction { get; init; }
        public int FloatingStartCount { get; init; }

        /// <summary>
        /// Fixed-length, dimensionless feature vector in deterministic order. Slot A = first fluid, slot B = second fluid (single
        /// fluid: slot B repeats slot A). Per fluid: [P10/P90 uniformity, width CV (σ/mean), median width / V^(1/3),
        /// log1p(S/V·mm), log1p(curvature·mm), tortuosity, log1p(branches), min cross-section / V^(2/3)]; then
        /// [solid volume fraction, overhang area fraction]. Unmeasurable entries are NaN.
        /// </summary>
        public double[] FeatureVector()
        {
            var f = new double[FeatureCount];
            for (int slot = 0; slot < 2; slot++)
            {
                FluidShapeMetrics? m = Fluids.Count == 0 ? null : Fluids[Math.Min(slot, Fluids.Count - 1)];
                int o = slot * PerFluidFeatureCount;
                if (m == null)
                {
                    for (int i = 0; i < PerFluidFeatureCount; i++) f[o + i] = double.NaN;
                    continue;
                }
                ChannelWidthDistribution w = m.ChannelWidths;
                double v = m.VolumeMm3;
                double l = v > 0 ? Math.Cbrt(v) : double.NaN;
                bool hasW = w.SampleCount > 0;
                f[o + 0] = hasW ? w.UniformityRatio : double.NaN;
                f[o + 1] = hasW && w.MeanMm > 1e-6f ? w.StdDevMm / w.MeanMm : double.NaN;
                f[o + 2] = hasW && l > 0 ? w.MedianMm / l : double.NaN;
                f[o + 3] = Math.Log(1.0 + Math.Max(0.0, m.SurfaceToVolumePerMm));
                f[o + 4] = Math.Log(1.0 + Math.Max(0.0, m.MeanAbsCurvaturePerMm));
                f[o + 5] = float.IsFinite(m.Tortuosity) ? m.Tortuosity : double.NaN;
                f[o + 6] = m.BranchCount >= 0 ? Math.Log(1.0 + m.BranchCount) : double.NaN;   // −1 = non-manifold
                f[o + 7] = l > 0 && m.MinCrossSectionMm2 > 0f ? m.MinCrossSectionMm2 / (l * l) : double.NaN;
            }
            f[2 * PerFluidFeatureCount] = SolidVolumeFraction;
            f[2 * PerFluidFeatureCount + 1] = OverhangAreaFraction;
            return f;
        }

        /// <summary>Exports FeatureVector() as Shape_F00..Shape_F17 (or custom prefix) for O9 DiverseTopK.</summary>
        public Dictionary<string, float> ToMetrics(string prefix = "Shape_")
        {
            double[] f = FeatureVector();
            var metrics = new Dictionary<string, float>(f.Length, StringComparer.Ordinal);
            for (int i = 0; i < f.Length; i++)
                metrics[$"{prefix}F{i:00}"] = double.IsNaN(f[i]) ? float.NaN : (float)f[i];
            return metrics;
        }

        /// <summary>
        /// Euclidean distance of the feature vectors. Dimensions that are NaN on both sides are skipped (no information);
        /// a dimension that is NaN on exactly one side (measurable vs. unmeasurable, e.g. path found vs. none) contributes a
        /// fixed penalty of 1.0 to the squared sum. The sum is rescaled by (total / used dimensions) so that skipped entries
        /// do not make shapes look more similar. Returns 0 when no dimension is usable, which only happens when every entry is
        /// NaN on both sides (all features identically unmeasurable). Identical shapes → 0.
        /// </summary>
        public double DistanceTo(TwoFluidShapeDescriptor other)
        {
            ArgumentNullException.ThrowIfNull(other);
            double[] a = FeatureVector(), b = other.FeatureVector();
            double sum = 0;
            int used = 0;
            for (int i = 0; i < a.Length; i++)
            {
                bool na = double.IsNaN(a[i]), nb = double.IsNaN(b[i]);
                if (na && nb) continue;                                            // both unmeasurable: no information
                if (na || nb) { sum += 1.0; used++; continue; }                   // one-sided: fixed penalty
                double d = a[i] - b[i];
                sum += d * d;
                used++;
            }
            return used == 0 ? 0.0 : Math.Sqrt(sum * a.Length / used);
        }

        public static JsonSerializerOptions JsonOptions { get; } = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static TwoFluidShapeDescriptor FromJson(string json)
            => JsonSerializer.Deserialize<TwoFluidShapeDescriptor>(json, JsonOptions)
               ?? throw new JsonException("Empty TwoFluidShapeDescriptor JSON.");
    }

    /// <summary>Computes <see cref="TwoFluidShapeDescriptor"/>s. Must run inside an active PicoGK <c>Library.Go</c> scope.</summary>
    public static class TwoFluidShapeAnalyzer
    {
        private const int MaxGridCells = 32;
        private const int MaxTotalCells = 96 * 96 * 96;
        private const int CrossSectionPlanes = 20;
        private const int MaxPlaneSamples = 96;

        /// <summary>
        /// Stand-alone analysis of <paramref name="geometry"/>: meshes every fluid and the solid, classifies inlet/outlet
        /// triangles exactly like the assembler's port rules (explicit ports or axis-aligned faces) and measures overhang and
        /// floating starts against the envelope build direction.
        /// </summary>
        public static TwoFluidShapeDescriptor Analyze(HeatExchangerGeometry geometry, float voxelMm, float maxOverhangDeg = 45f)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            if (!(voxelMm > 0f)) throw new ArgumentException("voxelMm must be > 0.", nameof(voxelMm));
            FinEnvelopeSpec env = geometry.Envelope;

            var fluidTris = new List<List<StlTriangle>>();
            var inlet = new List<bool[]>();
            var outlet = new List<bool[]>();
            foreach (FluidDomain d in geometry.Domains)
            {
                List<StlTriangle> tris = HeatExchangerGeometryOps.MeshTriangles(d.Fluid);
                var isIn = new bool[tris.Count];
                var isOut = new bool[tris.Count];
                for (int i = 0; i < tris.Count; i++)
                    (isIn[i], isOut[i]) = PortRole(tris[i], env, d, voxelMm);
                fluidTris.Add(tris);
                inlet.Add(isIn);
                outlet.Add(isOut);
            }

            List<StlTriangle> solidTris = HeatExchangerGeometryOps.MeshTriangles(geometry.Solid);
            Vector3 build = env.BuildDirection;
            float bed = float.PositiveInfinity;
            foreach (StlTriangle t in solidTris)
                bed = MathF.Min(bed, MathF.Min(Vector3.Dot(t.A, build), MathF.Min(Vector3.Dot(t.B, build), Vector3.Dot(t.C, build))));
            if (!float.IsFinite(bed)) bed = Vector3.Dot(env.Origin, build);
            int floating = solidTris.Count == 0 ? 0 : FloatingStartDetector.FindFloatingStarts(solidTris, new FloatingStartOptions(PrintBedZ: bed), build).Count;
            OverhangAreaReport oh = OverhangAreaAnalyzer.Analyze(solidTris, build, maxOverhangDeg, bed, bedToleranceMm: 1.5f * voxelMm);
            float ohFraction = oh.TotalAreaMm2 > 0 ? (float)(oh.ViolatingAreaMm2 / oh.TotalAreaMm2) : 0f;

            return Analyze(geometry, voxelMm, fluidTris, inlet, outlet, ohFraction, floating);
        }

        /// <summary>Analysis on precomputed meshes / port flags (used by <see cref="HeatExchangerPartAssembler"/> to avoid re-meshing).</summary>
        internal static TwoFluidShapeDescriptor Analyze(
            HeatExchangerGeometry geometry,
            float voxelMm,
            IReadOnlyList<IReadOnlyList<StlTriangle>> fluidTris,
            IReadOnlyList<bool[]> inletFlags,
            IReadOnlyList<bool[]> outletFlags,
            float overhangAreaFraction,
            int floatingStartCount)
        {
            var fluids = new List<FluidShapeMetrics>();
            float totalVol = 0f, totalArea = 0f;
            for (int i = 0; i < geometry.Domains.Count; i++)
            {
                FluidShapeMetrics m = AnalyzeFluid(geometry.Domains[i], geometry.Envelope, fluidTris[i], inletFlags[i], outletFlags[i], voxelMm);
                fluids.Add(m);
                totalVol += m.VolumeMm3;
                totalArea += m.WettedSurfaceMm2;
            }

            geometry.Solid.CalculateProperties(out float solidVol, out _);
            float fluidVoxVol = 0f;
            foreach (FluidDomain d in geometry.Domains)
            {
                d.Fluid.CalculateProperties(out float v, out _);
                fluidVoxVol += v;
            }

            return new TwoFluidShapeDescriptor
            {
                Fluids = fluids,
                TotalSurfaceToVolumePerMm = totalVol > 1e-9f ? totalArea / totalVol : 0f,
                SolidVolumeFraction = solidVol + fluidVoxVol > 1e-9f ? solidVol / (solidVol + fluidVoxVol) : 0f,
                OverhangAreaFraction = overhangAreaFraction,
                FloatingStartCount = floatingStartCount
            };
        }

        private static (bool Inlet, bool Outlet) PortRole(StlTriangle t, FinEnvelopeSpec env, FluidDomain d, float vox)
        {
            if (d.ExplicitPorts is { Count: > 0 } ports)
            {
                foreach (TwoFluidPort p in ports)
                    if (p.IsInlet && HeatExchangerGeometryOps.OnExplicitPort(t, env, p, vox)) return (true, false);
                foreach (TwoFluidPort p in ports)
                    if (p.IsOutlet && HeatExchangerGeometryOps.OnExplicitPort(t, env, p, vox)) return (false, true);
                return (false, false);
            }
            if (HeatExchangerGeometryOps.OnPortFace(t, env, d.InletFace, vox, d.InletRegion)) return (true, false);
            if (HeatExchangerGeometryOps.OnPortFace(t, env, d.OutletFace, vox, d.OutletRegion)) return (false, true);
            return (false, false);
        }

        // ------------------------------------------------------------------------------------------------
        // per fluid
        // ------------------------------------------------------------------------------------------------
        private static FluidShapeMetrics AnalyzeFluid(
            FluidDomain domain, FinEnvelopeSpec env, IReadOnlyList<StlTriangle> tris, bool[] isInlet, bool[] isOutlet, float vox)
        {
            Voxels fluid = domain.Fluid;
            float volume = tris.Count > 0 ? MathF.Abs(MeshMetrics.Volume(tris)) : 0f;
            float area = tris.Count > 0 ? MeshMetrics.SurfaceArea(tris) : 0f;
            if (tris.Count == 0 || volume <= 1e-9f)
                return new FluidShapeMetrics { Name = domain.Name };

            // wetted surface = everything except the open port faces
            float portArea = 0f;
            for (int i = 0; i < tris.Count; i++)
                if (isInlet[i] || isOutlet[i]) portArea += Area(tris[i]);
            float wetted = MathF.Max(0f, area - portArea);

            Vector3 cIn = Centroid(tris, isInlet), cOut = Centroid(tris, isOutlet);

            fluid.CalculateProperties(out _, out BBox3 box);
            CoarseGrid grid = CoarseGrid.Sample(fluid, box.vecMin, box.vecMax, vox, wetted, volume);
            AnalyzeTopologyAndCurvature(tris, out float curvature, out int branches);

            return new FluidShapeMetrics
            {
                Name = domain.Name,
                VolumeMm3 = volume,
                WettedSurfaceMm2 = wetted,
                SurfaceToVolumePerMm = wetted / volume,
                ChannelWidths = grid.ChannelWidths(),
                MinCrossSectionMm2 = MinCrossSection(fluid, box.vecMin, box.vecMax, cIn, cOut, env.FlowDirection, vox),
                MeanAbsCurvaturePerMm = curvature,
                Tortuosity = grid.Tortuosity(cIn, cOut),
                BranchCount = branches,
                InletCentroid = cIn,
                OutletCentroid = cOut
            };
        }

        private static float Area(StlTriangle t) => 0.5f * Vector3.Cross(t.B - t.A, t.C - t.A).Length();

        private static Vector3 Centroid(IReadOnlyList<StlTriangle> tris, bool[] flags)
        {
            double ax = 0, ay = 0, az = 0, w = 0;
            for (int i = 0; i < tris.Count; i++)
            {
                if (!flags[i]) continue;
                float a = Area(tris[i]);
                Vector3 c = (tris[i].A + tris[i].B + tris[i].C) / 3f;
                ax += a * c.X; ay += a * c.Y; az += a * c.Z; w += a;
            }
            return w > 1e-12 ? new Vector3((float)(ax / w), (float)(ay / w), (float)(az / w)) : new Vector3(float.NaN);
        }

        private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        // ---- minimum cross-section: plane point sampling along the inlet→outlet axis ----
        private static float MinCrossSection(Voxels fluid, Vector3 bmin, Vector3 bmax, Vector3 cIn, Vector3 cOut, Vector3 flowDir, float vox)
        {
            Vector3 axis;
            Vector3 start, end;
            if (Finite(cIn) && Finite(cOut) && (cOut - cIn).Length() > 2f * vox)
            {
                axis = Vector3.Normalize(cOut - cIn);
                start = cIn; end = cOut;
            }
            else
            {
                if (flowDir.LengthSquared() < 1e-12f) return 0f;
                axis = Vector3.Normalize(flowDir);
                Vector3 c = 0.5f * (bmin + bmax);
                float half = 0.5f * MathF.Abs(Vector3.Dot(bmax - bmin, axis));
                start = c - half * axis; end = c + half * axis;
            }

            Vector3 helper = MathF.Abs(axis.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper));
            Vector3 v = Vector3.Cross(axis, u);
            float radius = 0.5f * (bmax - bmin).Length();
            float step = MathF.Max(0.5f * vox, 2f * radius / MaxPlaneSamples);
            int n = Math.Max(1, (int)MathF.Ceiling(2f * radius / step));
            float cell = step * step;

            float min = float.PositiveInfinity;
            for (int k = 0; k < CrossSectionPlanes; k++)
            {
                Vector3 o = Vector3.Lerp(start, end, (k + 0.5f) / CrossSectionPlanes);
                int hits = 0;
                for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    Vector3 p = o + (-radius + (i + 0.5f) * step) * u + (-radius + (j + 0.5f) * step) * v;
                    if (p.X < bmin.X || p.Y < bmin.Y || p.Z < bmin.Z || p.X > bmax.X || p.Y > bmax.Y || p.Z > bmax.Z) continue;
                    if (fluid.bIsInside(p)) hits++;
                }
                min = MathF.Min(min, hits * cell);
            }
            return float.IsFinite(min) ? min : 0f;
        }

        // ---- welded mesh topology (exact vertex positions as produced by the voxel mesher) ----
        private static (int[] Tri, Vector3[] Verts) Weld(IReadOnlyList<StlTriangle> tris)
        {
            var index = new Dictionary<Vector3, int>(tris.Count / 2 + 16);
            var verts = new List<Vector3>(tris.Count / 2 + 16);
            var tri = new int[3 * tris.Count];
            int Id(Vector3 p)
            {
                if (!index.TryGetValue(p, out int id)) { id = verts.Count; index[p] = id; verts.Add(p); }
                return id;
            }
            for (int i = 0; i < tris.Count; i++)
            {
                tri[3 * i] = Id(tris[i].A);
                tri[3 * i + 1] = Id(tris[i].B);
                tri[3 * i + 2] = Id(tris[i].C);
            }
            return (tri, verts.ToArray());
        }

        /// <summary>
        /// One weld + one sort pass over all 3·F half-edges (packed <c>ulong</c> keys + parallel triangle array): unique edge
        /// count for χ = V − E + F, Σ(len · dihedral angle) over manifold edges (run length 2) for the mean absolute curvature,
        /// and the summed genus over closed shells. Any edge shared by more than two triangles → <paramref name="branchCount"/>
        /// = −1 (non-manifold: χ would yield a wrong genus); likewise any open boundary edge (run length 1).
        /// </summary>
        internal static void AnalyzeTopologyAndCurvature(IReadOnlyList<StlTriangle> tris, out float meanAbsCurvature, out int branchCount)
        {
            meanAbsCurvature = 0f;
            branchCount = 0;
            int f = tris.Count;
            if (f == 0) return;
            (int[] tri, Vector3[] verts) = Weld(tris);

            var keys = new ulong[3 * f];
            var owner = new int[3 * f];
            for (int t = 0; t < f; t++)
                for (int e = 0; e < 3; e++)
                {
                    uint a = (uint)tri[3 * t + e], b = (uint)tri[3 * t + (e + 1) % 3];
                    keys[3 * t + e] = a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;
                    owner[3 * t + e] = t;
                }
            Array.Sort(keys, owner);

            double sum = 0, area = 0;
            for (int i = 0; i < f; i++) area += Area(tris[i]);
            long edgeCount = 0;
            bool nonManifold = false, openEdges = false;
            for (int i = 0; i < keys.Length;)
            {
                int j = i + 1;
                while (j < keys.Length && keys[j] == keys[i]) j++;
                edgeCount++;
                int run = j - i;
                if (run == 1) openEdges = true;
                else if (run > 2) nonManifold = true;
                else if (run == 2)
                {
                    Vector3 n0 = tris[owner[i]].Normal, n1 = tris[owner[i + 1]].Normal;
                    if (n0 != Vector3.Zero && n1 != Vector3.Zero)
                    {
                        double angle = Math.Acos(Math.Clamp(Vector3.Dot(n0, n1), -1f, 1f));
                        Vector3 va = verts[(int)(keys[i] >> 32)], vb = verts[(int)(keys[i] & 0xffffffffUL)];
                        sum += (va - vb).Length() * angle;
                    }
                }
                i = j;
            }
            meanAbsCurvature = area > 1e-12 ? (float)(sum / (2.0 * area)) : 0f;

            // Open boundary edges (run 1) or non-manifold edges (run > 2): χ-based genus is undefined → −1.
            // PicoGK voxel meshes are closed (port faces are capped), so run 1 only occurs for genuinely open input meshes.
            if (nonManifold || openEdges) { branchCount = -1; return; }
            long chi = (long)verts.Length - edgeCount + f;
            FluidConnectivityAnalyzer.ShellIndices(tris, out int shells);
            branchCount = (int)Math.Max(0L, (2L * shells - chi) / 2);
        }

        // ------------------------------------------------------------------------------------------------
        // coarse inside grid: wall distances, medial candidates, geodesic paths
        // ------------------------------------------------------------------------------------------------
        private sealed class CoarseGrid
        {
            private int _nx, _ny, _nz;
            private float _step;
            private Vector3 _origin;
            private float[] _dist = Array.Empty<float>();   // < 0 = outside

            public static CoarseGrid Sample(Voxels fluid, Vector3 bmin, Vector3 bmax, float vox, float wettedAreaMm2, float volumeMm3)
            {
                Vector3 size = Vector3.Max(bmax - bmin, new Vector3(vox));
                float ext = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
                // characteristic channel width (2·V/S, = slot gap for parallel plates) → ≥ ~2.5 samples across a channel
                float wHyd = wettedAreaMm2 > 1e-6f ? 2f * volumeMm3 / wettedAreaMm2 : 0f;
                float targetStep = wHyd > 1e-3f ? MathF.Min(ext / MaxGridCells, 0.4f * wHyd) : ext / MaxGridCells;
                float step = MathF.Max(vox, targetStep);
                // hard memory / runtime cap on the total cell count (also for large build spaces)
                step = MathF.Max(step, MathF.Cbrt(size.X * size.Y * size.Z / MaxTotalCells));
                static int Cells(float s, float st) => Math.Max(1, (int)MathF.Ceiling(s / st));
                while ((long)Cells(size.X, step) * Cells(size.Y, step) * Cells(size.Z, step) > MaxTotalCells)
                    step *= 1.05f;
                var g = new CoarseGrid
                {
                    _step = step,
                    _nx = Cells(size.X, step),
                    _ny = Cells(size.Y, step),
                    _nz = Cells(size.Z, step)
                };
                // centre the grid in the bounds
                Vector3 span = new(g._nx * step, g._ny * step, g._nz * step);
                g._origin = 0.5f * (bmin + bmax) - 0.5f * span + new Vector3(0.5f * step);
                g._dist = new float[g._nx * g._ny * g._nz];
                var inside = new bool[g._nx * g._ny * g._nz];
                for (int k = 0; k < g._nz; k++)
                for (int j = 0; j < g._ny; j++)
                for (int i = 0; i < g._nx; i++)
                    inside[g.Idx(i, j, k)] = fluid.bIsInside(g.Pos(i, j, k));
                // Exact 3D Euclidean distance transform (Felzenszwalb-Huttenlocher, O(N)): unlike PicoGK's narrow-band
                // bClosestPointOnSurface, this measures the true wall distance across arbitrarily wide channels and is ~10x faster.
                g.ComputeExactEdt(inside);
                return g;
            }

            private void ComputeExactEdt(bool[] inside)
            {
                int nx = _nx, ny = _ny, nz = _nz, n = nx * ny * nz;
                const double Inf = 1e20;
                var f = new double[n];
                // Treat out-of-bounds along the axis as outside only if no voxel touches it (boundary padding = 0 distance outside).
                for (int idx = 0; idx < n; idx++) f[idx] = inside[idx] ? Inf : 0.0;

                int maxDim = Math.Max(nx, Math.Max(ny, nz));
                var line = new double[maxDim];
                var d = new double[maxDim];
                var v = new int[maxDim];
                var z = new double[maxDim + 1];

                static void Edt1D(double[] src, int len, double[] dst, int[] vBuf, double[] zBuf)
                {
                    int k = 0;
                    vBuf[0] = 0;
                    zBuf[0] = double.NegativeInfinity;
                    zBuf[1] = double.PositiveInfinity;
                    for (int q = 1; q < len; q++)
                    {
                        double s;
                        while (true)
                        {
                            int r = vBuf[k];
                            s = ((src[q] + q * (double)q) - (src[r] + r * (double)r)) / (2.0 * q - 2.0 * r);
                            if (s <= zBuf[k]) k--;
                            else break;
                        }
                        k++;
                        vBuf[k] = q;
                        zBuf[k] = s;
                        zBuf[k + 1] = double.PositiveInfinity;
                    }
                    k = 0;
                    for (int q = 0; q < len; q++)
                    {
                        while (zBuf[k + 1] < q) k++;
                        double dq = q - vBuf[k];
                        dst[q] = dq * dq + src[vBuf[k]];
                    }
                }

                // Pass X
                for (int kk = 0; kk < nz; kk++)
                for (int jj = 0; jj < ny; jj++)
                {
                    int baseIdx = (kk * ny + jj) * nx;
                    for (int ii = 0; ii < nx; ii++) line[ii] = f[baseIdx + ii];
                    Edt1D(line, nx, d, v, z);
                    for (int ii = 0; ii < nx; ii++) f[baseIdx + ii] = d[ii];
                }
                // Pass Y
                for (int kk = 0; kk < nz; kk++)
                for (int ii = 0; ii < nx; ii++)
                {
                    for (int jj = 0; jj < ny; jj++) line[jj] = f[(kk * ny + jj) * nx + ii];
                    Edt1D(line, ny, d, v, z);
                    for (int jj = 0; jj < ny; jj++) f[(kk * ny + jj) * nx + ii] = d[jj];
                }
                // Pass Z
                for (int jj = 0; jj < ny; jj++)
                for (int ii = 0; ii < nx; ii++)
                {
                    for (int kk = 0; kk < nz; kk++) line[kk] = f[(kk * ny + jj) * nx + ii];
                    Edt1D(line, nz, d, v, z);
                    for (int kk = 0; kk < nz; kk++)
                    {
                        int idx = (kk * ny + jj) * nx + ii;
                        _dist[idx] = inside[idx] ? (float)(Math.Sqrt(d[kk]) * _step) : -1f;
                    }
                }
            }

            private int Idx(int i, int j, int k) => (k * _ny + j) * _nx + i;
            private Vector3 Pos(int i, int j, int k) => _origin + _step * new Vector3(i, j, k);

            private float D(int i, int j, int k)
                => i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz ? 0f : MathF.Max(0f, _dist[Idx(i, j, k)]);

            public ChannelWidthDistribution ChannelWidths()
            {
                var medial = new List<float>();
                var all = new List<float>();
                for (int k = 0; k < _nz; k++)
                for (int j = 0; j < _ny; j++)
                for (int i = 0; i < _nx; i++)
                {
                    float d = _dist[Idx(i, j, k)];
                    if (d <= 0f) continue;
                    all.Add(2f * d);
                    float dX0 = D(i - 1, j, k), dX1 = D(i + 1, j, k);
                    float dY0 = D(i, j - 1, k), dY1 = D(i, j + 1, k);
                    float dZ0 = D(i, j, k - 1), dZ1 = D(i, j, k + 1);
                    // Require at least one strictly lower neighbour on the peaking axis so flat directions (e.g. along a tube axis) don't mark wall points as medial.
                    bool ridge = (d >= dX0 && d >= dX1 && (d > dX0 || d > dX1))
                                 || (d >= dY0 && d >= dY1 && (d > dY0 || d > dY1))
                                 || (d >= dZ0 && d >= dZ1 && (d > dZ0 || d > dZ1));
                    if (ridge) medial.Add(2f * d);
                }
                return medial.Count >= 8
                    ? ChannelWidthDistribution.FromSamples(medial, true)
                    : ChannelWidthDistribution.FromSamples(all, false);
            }

            private int Nearest(Vector3 p)
            {
                int best = -1;
                float bestD = float.PositiveInfinity;
                for (int k = 0; k < _nz; k++)
                for (int j = 0; j < _ny; j++)
                for (int i = 0; i < _nx; i++)
                {
                    int id = Idx(i, j, k);
                    if (_dist[id] <= 0f) continue;
                    float d = Vector3.DistanceSquared(Pos(i, j, k), p);
                    if (d < bestD) { bestD = d; best = id; }
                }
                return best;
            }

            /// <summary>Dijkstra on the 26-neighbourhood of inside cells; NaN when no path or no ports.</summary>
            public float Tortuosity(Vector3 cIn, Vector3 cOut)
            {
                if (!Finite(cIn) || !Finite(cOut)) return float.NaN;
                int s = Nearest(cIn), t = Nearest(cOut);
                if (s < 0 || t < 0) return float.NaN;
                Vector3 ps = CellPos(s), pt = CellPos(t);
                float straight = Vector3.Distance(ps, pt);
                if (straight < 1e-6f) return float.NaN;

                var dist = new float[_dist.Length];
                Array.Fill(dist, float.PositiveInfinity);
                dist[s] = 0f;
                var pq = new PriorityQueue<int, float>();
                pq.Enqueue(s, 0f);
                while (pq.TryDequeue(out int c, out float dc))
                {
                    if (dc > dist[c]) continue;
                    if (c == t) break;
                    int ci = c % _nx, cj = c / _nx % _ny, ck = c / (_nx * _ny);
                    for (int dk = -1; dk <= 1; dk++)
                    for (int dj = -1; dj <= 1; dj++)
                    for (int di = -1; di <= 1; di++)
                    {
                        if (di == 0 && dj == 0 && dk == 0) continue;
                        int i = ci + di, j = cj + dj, k = ck + dk;
                        if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                        int n = Idx(i, j, k);
                        if (_dist[n] <= 0f) continue;
                        float nd = dc + _step * MathF.Sqrt(di * di + dj * dj + dk * dk);
                        if (nd < dist[n]) { dist[n] = nd; pq.Enqueue(n, nd); }
                    }
                }
                if (!float.IsFinite(dist[t])) return float.NaN;
                // 26-neighbour metric overestimates oblique straight lines by up to ~8 %: clamp to the physical lower bound
                return MathF.Max(1f, dist[t] / straight);
            }

            private Vector3 CellPos(int id) => Pos(id % _nx, id / _nx % _ny, id / (_nx * _ny));
        }
    }
}
