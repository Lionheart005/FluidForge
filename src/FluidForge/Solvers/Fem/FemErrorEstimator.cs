using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// WP 7.5-FEM.4: remeshing side of the adaptive loop (implemented by <see cref="GmshFemMesher"/>), used by
    /// <see cref="CalculixSolver"/> between the solves of the adaptation passes.
    /// </summary>
    public interface IFemAdaptiveRemesher
    {
        /// <summary>Preset geometry size field at h (thickness + curvature) of the case whose Pass 1 mesh is in <paramref name="primaryCaseDir"/>.</summary>
        /// <param name="globalScale">Factor on the upper bound h_global only (flat far field); curvature and thickness sizes stay at the preset.</param>
        Func<Vector3, double> GeometrySizeAt(string primaryCaseDir, double globalScale = 1.0);

        /// <summary>h_min of the preset sizing at h.</summary>
        double ReferenceMinSizeMm(string primaryCaseDir);

        /// <summary>h_global of the preset sizing at h (upper bound of the adapted field).</summary>
        double ReferenceGlobalSizeMm(string primaryCaseDir);

        /// <summary>Meshes the adapted field into <c>&lt;case&gt;/amr&lt;pass&gt;/mesh.inp</c> (+ <c>mesh_meta.json</c>) and returns its path.</summary>
        string GenerateAdaptedMesh(string primaryCaseDir, int pass, AdaptedSizeField field);
    }

    /// <summary>Inputs of <see cref="FemErrorEstimator.Estimate"/> (WP 7.5-FEM.4).</summary>
    public sealed record FemErrorEstimatorOptions
    {
        /// <summary>Target relative energy-norm error η_target.</summary>
        public double TargetRelativeError { get; init; } = 0.02;

        /// <summary>Hard lower bound h_min (mm).</summary>
        public double MinSizeMm { get; init; }

        /// <summary>Hard upper bound h_max (mm).</summary>
        public double MaxSizeMm { get; init; } = double.PositiveInfinity;

        /// <summary>Largest refinement h_K / h_adapt per pass.</summary>
        public double MaxRefinementRatioPerPass { get; init; } = 2.5;

        /// <summary>Largest coarsening h_adapt / h_K per pass.</summary>
        public double MaxCoarseningRatio { get; init; } = 1.5;

        /// <summary>Target size of the mesh the estimate runs on (h_coarse), for the singularity floor max(h_min, h_coarse / 2).</summary>
        public double CoarseSizeMm { get; init; }

        /// <summary>Lipschitz gradation g of the adapted field (mm per mm).</summary>
        public double Gradation { get; init; } = FemErrorEstimator.DefaultGradation;

        /// <summary>Geometry size field h_geom(x); the adapted field is min(h_geom, h_adapt). Null = no geometry bound.</summary>
        public Func<Vector3, double>? GeometrySizeAt { get; init; }

        /// <summary>Known singular nodes (<see cref="FemSingularityReport.ExcludedNodes"/>), capped at the singularity floor.</summary>
        public IReadOnlySet<int>? SingularNodes { get; init; }

        /// <summary>Re-entrant edges whose void-side angle is below this value (deg) are treated as Williams singularities.</summary>
        public double ConcaveEdgeAngleDeg { get; init; } = 135.0;

        /// <summary>Obsolete (kept for compatibility): the outlier heuristic at convex feature edges was removed; it flagged real hole-rim concentrations.</summary>
        public double OutlierFactor { get; init; } = 5.0;
    }

    /// <summary>Result of the Zienkiewicz–Zhu estimate on one solved mesh.</summary>
    public sealed class FemErrorEstimate
    {
        internal FemErrorEstimate(double eta, int[] ids, Vector3[] centroids, double[] currentSize, double[] errorNorm, double[] target,
            int capped, double minTarget, double maxTarget, long estimatedElements)
        {
            EstimatedRelativeError = eta;
            ElementIds = ids;
            Centroids = centroids;
            CurrentSizeMm = currentSize;
            ElementErrorNorm = errorNorm;
            TargetSizeMm = target;
            SingularityCappedElements = capped;
            MinTargetSizeMm = minTarget;
            MaxTargetSizeMm = maxTarget;
            EstimatedElements = estimatedElements;
        }

        /// <summary>Global relative energy-norm error η = sqrt(Σ‖e‖² / Σ(‖u‖² + ‖e‖²)).</summary>
        public double EstimatedRelativeError { get; }

        /// <summary>Corner positions of the estimated mesh (index space of <see cref="TetCorners"/>).</summary>
        internal Vector3[] CornerPositions { get; init; } = Array.Empty<Vector3>();

        /// <summary>Per element the 4 corner indices into <see cref="CornerPositions"/>.</summary>
        internal int[][] TetCorners { get; init; } = Array.Empty<int[]>();

        /// <summary>Element indices flagged by the Williams guard.</summary>
        internal int[] FlaggedElements { get; init; } = Array.Empty<int>();

        /// <summary>Singularity floor max(h_min, h_coarse / 2) (mm).</summary>
        internal double SingularityFloorMm { get; init; }

        /// <summary>Lipschitz gradation used for the nodal field.</summary>
        internal double Gradation { get; init; } = FemErrorEstimator.DefaultGradation;

        /// <summary>ZZ relative error over the peak region (elements with ≥ 50 % of the peak von Mises stress).</summary>
        public double PeakRegionRelativeError { get; init; }

        public IReadOnlyList<int> ElementIds { get; }
        public IReadOnlyList<Vector3> Centroids { get; }

        /// <summary>Mean corner edge length h_K (mm).</summary>
        public IReadOnlyList<double> CurrentSizeMm { get; }

        /// <summary>Element error energy norm ‖e‖_{E,K} (sqrt of N·mm).</summary>
        public IReadOnlyList<double> ElementErrorNorm { get; }

        /// <summary>Clamped, singularity-guarded, geometry-intersected and graded target size h_adapt,K (mm).</summary>
        public IReadOnlyList<double> TargetSizeMm { get; }

        /// <summary>Elements whose target was raised to the singularity floor max(h_min, h_coarse / 2).</summary>
        public int SingularityCappedElements { get; }

        public double MinTargetSizeMm { get; }
        public double MaxTargetSizeMm { get; }

        /// <summary>Element estimate of the adapted mesh Σ_K C · V_K / h_adapt,K³.</summary>
        public long EstimatedElements { get; }

        /// <summary>True when the adapted field refines some element below its current size.</summary>
        public bool RequestsRefinement => TargetSizeMm.Select((t, i) => t < 0.999 * CurrentSizeMm[i]).Any(b => b);
    }

    /// <summary>
    /// Adapted isotropic size field of WP 7.5-FEM.4 Stage A (<c>GmshPos</c>): element target sizes on the centroids of the
    /// estimated mesh, written as the surface view <c>adapt_size_field*.pos</c> and the volume grid <c>adapt_size_grid*.dat</c>.
    /// </summary>
    public sealed class AdaptedSizeField
    {
        private readonly PointLocator _locator;
        private readonly Vector3[] _centroids;
        private readonly double[] _size;

        public AdaptedSizeField(FemErrorEstimate estimate, double minMm, double maxMm, Func<Vector3, double>? geometrySizeAt = null, double scale = 1.0)
        {
            ArgumentNullException.ThrowIfNull(estimate);
            _centroids = estimate.Centroids.ToArray();
            _size = estimate.TargetSizeMm.Select(h => h * scale).ToArray();
            _locator = new PointLocator(_centroids);
            MinMm = minMm * scale;
            MaxMm = maxMm * scale;
            GeometrySizeAt = geometrySizeAt;
            Scale = scale;
            Estimate = estimate;
        }

        public FemErrorEstimate Estimate { get; }
        public double MinMm { get; }
        public double MaxMm { get; }
        public double Scale { get; }
        public Func<Vector3, double>? GeometrySizeAt { get; }

        /// <summary>Same field multiplied by <paramref name="factor"/> (retry ladder, element budget).</summary>
        public AdaptedSizeField Scaled(double factor) => new(Estimate, MinMm / Scale, MaxMm / Scale, GeometrySizeAt, Scale * factor);

        /// <summary>min(h_geom, h_adapt) at <paramref name="p"/>, clamped to [h_min, h_max].</summary>
        public double SizeAt(Vector3 p)
        {
            double h = _centroids.Length == 0 ? MaxMm : _size[_locator.Nearest(p)];
            if (GeometrySizeAt != null) h = Math.Min(h, GeometrySizeAt(p) * Scale);
            return Math.Clamp(h, MinMm, MaxMm);
        }

        /// <summary>
        /// Nodal sizes on the corners of the estimated mesh: min of the incident element targets, ∩ h_geom, clamped,
        /// Lipschitz-graded along the tet edges, singularity floor restored on the corners of guarded elements.
        /// </summary>
        internal double[] NodeSizes()
        {
            FemErrorEstimate est = Estimate;
            int nv = est.CornerPositions.Length;
            var h = new double[nv];
            Array.Fill(h, double.PositiveInfinity);
            for (int k = 0; k < est.TetCorners.Length; k++)
                foreach (int v in est.TetCorners[k]) h[v] = Math.Min(h[v], _size[k]);
            for (int v = 0; v < nv; v++)
            {
                double x = double.IsFinite(h[v]) ? h[v] : MaxMm;
                if (GeometrySizeAt != null) x = Math.Min(x, GeometrySizeAt(est.CornerPositions[v]) * Scale);
                h[v] = Math.Clamp(x, MinMm, MaxMm);
            }
            var adj = new SortedSet<int>[nv];
            for (int v = 0; v < nv; v++) adj[v] = new SortedSet<int>();
            foreach (int[] t in est.TetCorners)
                for (int a = 0; a < 4; a++)
                    for (int b = a + 1; b < 4; b++) { adj[t[a]].Add(t[b]); adj[t[b]].Add(t[a]); }
            var queue = new PriorityQueue<int, (double, int)>();
            for (int v = 0; v < nv; v++) queue.Enqueue(v, (h[v], v));
            while (queue.TryDequeue(out int v, out var pr))
            {
                if (pr.Item1 > h[v]) continue;
                foreach (int w in adj[v])
                {
                    double bound = h[v] + est.Gradation * Vector3.Distance(est.CornerPositions[v], est.CornerPositions[w]);
                    if (bound < h[w] - 1e-12) { h[w] = bound; queue.Enqueue(w, (bound, w)); }
                }
            }
            double floor = Math.Clamp(est.SingularityFloorMm * Scale, MinMm, MaxMm);
            foreach (int k in est.FlaggedElements)
                foreach (int v in est.TetCorners[k]) h[v] = Math.Max(h[v], floor);
            return h;
        }

        /// <summary>
        /// Writes the 3D background view <c>SS(x0..z3){h0..h3};</c> over the tetrahedra of the estimated mesh (exact in the
        /// volume and on the surface, no grid smearing) and, when <paramref name="gridPath"/> is given, a structured grid.
        /// </summary>
        public void Write(string posPath, string? gridPath, IReadOnlyList<StlTriangle> surface, int gridCells = CurvatureSizeField.DefaultVolumeGridCells)
        {
            ArgumentNullException.ThrowIfNull(surface);
            double[] hn = NodeSizes();
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            using (var sw = new System.IO.StreamWriter(posPath, false, new System.Text.UTF8Encoding(false)))
            {
                sw.WriteLine("View \"fem_adapt_size\" {");
                var sb = new System.Text.StringBuilder(256);
                foreach (int[] t in Estimate.TetCorners)
                {
                    sb.Clear().Append("SS(");
                    for (int a = 0; a < 4; a++)
                    {
                        Vector3 p = Estimate.CornerPositions[t[a]];
                        if (a > 0) sb.Append(',');
                        sb.Append(p.X.ToString("G9", inv)).Append(',').Append(p.Y.ToString("G9", inv)).Append(',').Append(p.Z.ToString("G9", inv));
                    }
                    sb.Append("){");
                    for (int a = 0; a < 4; a++)
                    {
                        if (a > 0) sb.Append(',');
                        sb.Append(hn[t[a]].ToString("G6", inv));
                    }
                    sb.Append("};");
                    sw.WriteLine(sb.ToString());
                }
                sw.WriteLine("};");
            }
            if (gridPath == null) return;

            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach (StlTriangle t in surface)
            {
                lo = Vector3.Min(lo, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                hi = Vector3.Max(hi, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            if (surface.Count == 0) { lo = hi = Vector3.Zero; }
            VolumeSizeGrid.FromFunction(lo, hi, gridCells, MinMm, MaxMm, SizeAt).WriteStructured(gridPath);
        }

        /// <summary>Element estimate C · Σ V_K / h³ of the field on the estimated mesh.</summary>
        public long EstimatedElements => (long)Math.Ceiling(Estimate.EstimatedElements / Math.Pow(Scale, 3));
    }

    /// <summary>
    /// WP 7.5-FEM.4: deterministic Zienkiewicz–Zhu (ZZ) energy-norm error estimator for quadratic C3D10 meshes.
    /// <para>
    /// σ_h = D B u_e at the 4 Gauss points of every element; σ* = volume-weighted nodal average of the element-linear
    /// Gauss-point fit (corner values; mid-edge nodes from the edge midpoint), interpolated with the quadratic shape
    /// functions. A constant stress state is reproduced exactly (σ* ≡ σ_h). Element error ‖e‖²_K = ∫(σ*−σ_h)ᵀ D⁻¹ (σ*−σ_h) dV;
    /// target size h_adapt,K = h_K / clamp((‖e‖_K / ē)^(1/p), 1/1.5, r_max) with p = 2, ē = η_target · sqrt(Σ(‖u‖²+‖e‖²) / N).
    /// Williams singularities (known singular nodes, sharp re-entrant edges, 1-element outliers at feature edges) are
    /// floored at max(h_min, h_coarse / 2) so that the adaptation never runs away into a singular corner.
    /// </para>
    /// <para>Orthotropic materials are evaluated in the material frame (e3 = build direction); the energy is frame-invariant.</para>
    /// </summary>
    public static class FemErrorEstimator
    {
        /// <summary>Lipschitz gradation of the adapted field.</summary>
        public const double DefaultGradation = 0.35;

        public const double GaussAlpha = 0.5854101966249685, GaussBeta = 0.1381966011250105;

        // Corner pairs of the C3D10 mid-edge nodes 5..10 (0-based 4..9): (1-2), (2-3), (3-1), (1-4), (2-4), (3-4).
        private static readonly int[,] MidEdges = { { 0, 1 }, { 1, 2 }, { 2, 0 }, { 0, 3 }, { 1, 3 }, { 2, 3 } };

        public static FemErrorEstimate Estimate(FemCaseResult result, FemErrorEstimatorOptions options)
        {
            ArgumentNullException.ThrowIfNull(result);
            ArgumentNullException.ThrowIfNull(options);
            var elements = result.Elements.Where(e => e.Order == 2 && e.Nodes.Length >= 10).ToList();
            if (elements.Count == 0)
                throw new FemSolveException("FEM adaptation requires quadratic C3D10 elements; the mesh has none.", "FemAdaptationUnsupported");

            (double[,] d, double[,] s, double[,] rot) = MaterialMatrices(result.Material);
            var disp = result.Parsed.DisplacementsMm;
            int ne = elements.Count;

            // --- pass 1: element Gauss-point stresses σ_h (material frame), weights, linear-fit corner values ---
            var sigmaGp = new double[ne][][];
            var weights = new double[ne][];
            var volume = new double[ne];
            var centroid = new Vector3[ne];
            var hK = new double[ne];
            var cornerSum = new Dictionary<int, (double[] S, double W)>();
            var midSum = new Dictionary<int, (double[] S, double W)>();

            for (int k = 0; k < ne; k++)
            {
                int[] n = elements[k].Nodes;
                var x = new double[10, 3];
                var u = new double[10, 3];
                for (int a = 0; a < 10; a++)
                {
                    FemNode node = result.Nodes[n[a]];
                    x[a, 0] = node.X; x[a, 1] = node.Y; x[a, 2] = node.Z;
                    if (disp.TryGetValue(n[a], out var ua)) { u[a, 0] = ua.Ux; u[a, 1] = ua.Uy; u[a, 2] = ua.Uz; }
                }
                sigmaGp[k] = new double[4][];
                weights[k] = new double[4];
                for (int g = 0; g < 4; g++)
                {
                    double[] l = GaussBary(g);
                    (double[,] dNdx, double detJ) = ShapeDerivatives(l, x);
                    weights[k][g] = Math.Abs(detJ) / 24.0;
                    volume[k] += weights[k][g];
                    sigmaGp[k][g] = Mul(d, StrainVoigt(dNdx, u, rot));
                }
                Vector3 c = Vector3.Zero;
                for (int a = 0; a < 4; a++) c += new Vector3((float)x[a, 0], (float)x[a, 1], (float)x[a, 2]);
                centroid[k] = c / 4f;
                double edges = 0;
                for (int a = 0; a < 4; a++)
                    for (int b = a + 1; b < 4; b++)
                        edges += Math.Sqrt(Sq(x[a, 0] - x[b, 0]) + Sq(x[a, 1] - x[b, 1]) + Sq(x[a, 2] - x[b, 2]));
                hK[k] = edges / 6.0;

                double[][] corner = LinearFitCorners(sigmaGp[k]);
                for (int a = 0; a < 4; a++) Accumulate(cornerSum, n[a], corner[a], volume[k]);
                for (int m = 0; m < 6; m++)
                {
                    var mid = new double[6];
                    for (int q = 0; q < 6; q++) mid[q] = 0.5 * (corner[MidEdges[m, 0]][q] + corner[MidEdges[m, 1]][q]);
                    Accumulate(midSum, n[4 + m], mid, volume[k]);
                }
            }

            double[] NodalStar(int id)
            {
                if (!cornerSum.TryGetValue(id, out var v) && !midSum.TryGetValue(id, out v)) return new double[6];
                var r = new double[6];
                for (int q = 0; q < 6; q++) r[q] = v.S[q] / v.W;
                return r;
            }

            // --- pass 2: element error and energy norms ---
            var errSq = new double[ne];
            var uSq = new double[ne];
            var vmK = new double[ne];
            double sumErr = 0, sumTotal = 0;
            for (int k = 0; k < ne; k++)
            {
                int[] n = elements[k].Nodes;
                var star = new double[10][];
                for (int a = 0; a < 10; a++) star[a] = NodalStar(n[a]);
                double ek = 0, uk = 0;
                for (int g = 0; g < 4; g++)
                {
                    double[] nShape = ShapeValues(GaussBary(g));
                    var sStar = new double[6];
                    for (int a = 0; a < 10; a++)
                        for (int q = 0; q < 6; q++) sStar[q] += nShape[a] * star[a][q];
                    var diff = new double[6];
                    for (int q = 0; q < 6; q++) diff[q] = sStar[q] - sigmaGp[k][g][q];
                    ek += weights[k][g] * Quad(s, diff);
                    uk += weights[k][g] * Quad(s, sStar);
                    vmK[k] = Math.Max(vmK[k], VonMises(sigmaGp[k][g]));
                }
                errSq[k] = Math.Max(0, ek);
                uSq[k] = Math.Max(0, uk);
                sumErr += errSq[k];
                sumTotal += Math.Max(0, uk) + errSq[k];
            }
            var errNorm = errSq.Select(Math.Sqrt).ToArray();
            double hMin = options.MinSizeMm > 0 ? options.MinSizeMm : 0;
            double hMax = double.IsFinite(options.MaxSizeMm) && options.MaxSizeMm > 0 ? options.MaxSizeMm : hK.Max() * options.MaxCoarseningRatio;

            // --- Williams singularity guard (before every error metric: a capped corner must not dominate them) ---
            var nodeElems = new Dictionary<int, List<int>>();
            for (int k = 0; k < ne; k++)
                for (int a = 0; a < 4; a++)
                {
                    int id = elements[k].Nodes[a];
                    if (!nodeElems.TryGetValue(id, out var list)) nodeElems[id] = list = new List<int>(24);
                    list.Add(k);
                }
            // Singular = confirmed by FemSingularityDetector (SingularNodes, also BC singularities) OR touching a sharp
            // re-entrant edge. Convex feature edges (hole/plate rims) carry real stress concentrations and are never
            // flagged by an outlier heuristic (OutlierFactor is kept for compatibility but no longer used).
            (HashSet<int> concaveNodes, _) = FeatureEdgeNodes(result.Nodes, elements, options.ConcaveEdgeAngleDeg);
            var isSingular = new bool[ne];
            var flagged = new List<int>();
            for (int k = 0; k < ne; k++)
            {
                int[] n = elements[k].Nodes;
                bool singular = false;
                for (int a = 0; a < 10 && !singular; a++)
                    singular = options.SingularNodes?.Contains(n[a]) == true || (a < 4 && concaveNodes.Contains(n[a]));
                isSingular[k] = singular;
                if (singular) flagged.Add(k);
            }

            // --- global / peak-region error over the non-singular elements ---
            double nsErr = 0, nsTotal = 0, nsVolume = 0, peakVm = 0;
            for (int k = 0; k < ne; k++)
            {
                if (isSingular[k]) continue;
                nsErr += errSq[k];
                nsTotal += uSq[k] + errSq[k];
                nsVolume += volume[k];
                peakVm = Math.Max(peakVm, vmK[k]);
            }
            bool anyRegular = flagged.Count < ne;
            double eBar = anyRegular
                ? options.TargetRelativeError * Math.Sqrt(nsTotal / (ne - flagged.Count))
                : options.TargetRelativeError * Math.Sqrt(sumTotal / ne);
            double eta = anyRegular
                ? Math.Sqrt(nsErr / Math.Max(nsTotal, 1e-30))
                : Math.Sqrt(sumErr / Math.Max(sumTotal, 1e-30));

            // Loaded / peak regions: a globally small η can hide an under-resolved notch (uniform far field with e ≈ 0).
            double meanDensity = nsTotal / Math.Max(nsVolume, 1e-300);
            var loaded = new bool[ne];
            double peakErr = 0, peakTotal = 0;
            for (int k = 0; k < ne; k++)
            {
                if (isSingular[k]) continue;
                double density = (uSq[k] + errSq[k]) / Math.Max(volume[k], 1e-300);
                loaded[k] = peakVm > 0 && (density >= 0.05 * meanDensity || vmK[k] >= 0.25 * peakVm);
                if (peakVm > 0 && vmK[k] >= 0.5 * peakVm)
                {
                    peakErr += errSq[k];
                    peakTotal += uSq[k] + errSq[k];
                }
            }
            double peakEta = Math.Sqrt(peakErr / Math.Max(peakTotal, 1e-30));

            // --- target sizes ---
            double floor = Math.Max(hMin, options.CoarseSizeMm > 0 ? options.CoarseSizeMm / 2.0 : hMin);
            int capped = 0;
            var target = new double[ne];
            for (int k = 0; k < ne; k++)
            {
                double r = errNorm[k] / Math.Max(eBar, 1e-30); // global equidistribution
                if (loaded[k])
                {
                    // local relative error; pointwise peak stresses converge slower than the global energy norm ->
                    // half the target in the >= 50 % peak zone (Williams-guarded elements are floored again below)
                    double localTarget = vmK[k] >= 0.5 * peakVm ? 0.5 * options.TargetRelativeError : options.TargetRelativeError;
                    r = Math.Max(r, errNorm[k] / Math.Max(Math.Sqrt(uSq[k]), 1e-30) / localTarget);
                }
                double ratio = Math.Sqrt(r); // (r_K)^(1/p), p = 2
                ratio = Math.Clamp(double.IsFinite(ratio) ? ratio : options.MaxRefinementRatioPerPass, 1.0 / options.MaxCoarseningRatio, options.MaxRefinementRatioPerPass);
                double h = hK[k] / ratio;
                if (options.GeometrySizeAt != null) h = Math.Min(h, options.GeometrySizeAt(centroid[k]));
                target[k] = Math.Clamp(h, hMin, Math.Max(hMin, hMax));
                if (isSingular[k] && target[k] < floor)
                {
                    target[k] = Math.Min(floor, Math.Max(hMin, hMax));
                    capped++;
                }
            }

            // --- Lipschitz gradation h_K <= h_J + g |c_K - c_J| over elements sharing a corner node ---
            Grade(target, centroid, elements, nodeElems, options.Gradation);
            // the singularity floor wins over the gradation (no refinement cascade into a Williams corner)
            foreach (int k in flagged) target[k] = Math.Max(target[k], Math.Min(floor, Math.Max(hMin, hMax)));

            // corner topology for the 3D SS(...) background view
            var cornerIndex = new Dictionary<int, int>();
            var cornerPos = new List<Vector3>();
            var tetCorners = new int[ne][];
            for (int k = 0; k < ne; k++)
            {
                tetCorners[k] = new int[4];
                for (int a = 0; a < 4; a++)
                {
                    int id = elements[k].Nodes[a];
                    if (!cornerIndex.TryGetValue(id, out int ci))
                    {
                        ci = cornerPos.Count;
                        cornerIndex[id] = ci;
                        cornerPos.Add(result.Nodes[id].ToVector3());
                    }
                    tetCorners[k][a] = ci;
                }
            }

            double estimate = 0;
            for (int k = 0; k < ne; k++) estimate += GmshFemMesher.ElementCountConstant * volume[k] / Math.Pow(target[k], 3);
            return new FemErrorEstimate(eta, elements.Select(e => e.Id).ToArray(), centroid, hK, errNorm, target, capped,
                target.Min(), target.Max(), (long)Math.Ceiling(Math.Min(estimate, long.MaxValue / 2.0)))
            {
                PeakRegionRelativeError = peakEta,
                CornerPositions = cornerPos.ToArray(),
                TetCorners = tetCorners,
                FlaggedElements = flagged.ToArray(),
                SingularityFloorMm = Math.Min(floor, Math.Max(hMin, hMax)),
                Gradation = options.Gradation
            };
        }

        private static void Grade(double[] h, Vector3[] c, List<FemTetElement> elements, Dictionary<int, List<int>> nodeElems, double g)
        {
            if (!(g > 0)) return;
            var adj = new int[h.Length][];
            for (int k = 0; k < h.Length; k++)
            {
                var set = new SortedSet<int>();
                for (int a = 0; a < 4; a++) foreach (int j in nodeElems[elements[k].Nodes[a]]) if (j != k) set.Add(j);
                adj[k] = set.ToArray();
            }
            // Dijkstra-like relaxation from the smallest sizes (deterministic: ties by index)
            var queue = new PriorityQueue<int, (double, int)>();
            for (int k = 0; k < h.Length; k++) queue.Enqueue(k, (h[k], k));
            while (queue.TryDequeue(out int k, out var pr))
            {
                if (pr.Item1 > h[k]) continue;
                foreach (int j in adj[k])
                {
                    double bound = h[k] + g * Vector3.Distance(c[k], c[j]);
                    if (bound < h[j] - 1e-12)
                    {
                        h[j] = bound;
                        queue.Enqueue(j, (bound, j));
                    }
                }
            }
        }

        /// <summary>Nodes on sharp re-entrant boundary edges (void angle below the limit) and on all feature edges (normal turn > 20°).</summary>
        internal static (HashSet<int> Concave, HashSet<int> Feature) FeatureEdgeNodes(IReadOnlyDictionary<int, FemNode> nodes, IReadOnlyList<FemTetElement> elements, double concaveVoidAngleDeg)
        {
            List<FemSurfaceFace> faces = GmshFemMesher.ExtractBoundaryFaces(nodes, elements);
            var edgeFaces = new Dictionary<(int, int), List<int>>();
            for (int f = 0; f < faces.Count; f++)
            {
                int[] c = { faces[f].C0, faces[f].C1, faces[f].C2 };
                for (int e = 0; e < 3; e++)
                {
                    int a = c[e], b = c[(e + 1) % 3];
                    var key = a < b ? (a, b) : (b, a);
                    if (!edgeFaces.TryGetValue(key, out var list)) edgeFaces[key] = list = new List<int>(2);
                    list.Add(f);
                }
            }
            var concave = new HashSet<int>();
            var feature = new HashSet<int>();
            double minTurn = 180.0 - concaveVoidAngleDeg; // void angle = 180° − turn of the outward normals
            foreach (var ((a, b), list) in edgeFaces.OrderBy(kv => kv.Key))
            {
                if (list.Count != 2) continue;
                FemSurfaceFace f1 = faces[list[0]], f2 = faces[list[1]];
                if (f1.OutwardNormal.Length < 3 || f2.OutwardNormal.Length < 3) continue;
                Vector3 n1 = V(f1.OutwardNormal), n2 = V(f2.OutwardNormal);
                double turn = Math.Acos(Math.Clamp(Vector3.Dot(n1, n2), -1f, 1f)) * 180.0 / Math.PI;
                if (turn <= 20.0) continue;
                feature.Add(a); feature.Add(b);
                int other = new[] { f2.C0, f2.C1, f2.C2 }.First(v => v != a && v != b);
                Vector3 pa = nodes[a].ToVector3(), po = nodes[other].ToVector3();
                bool reEntrant = Vector3.Dot(n1, po - pa) > 1e-6f * Vector3.Distance(po, pa);
                if (reEntrant && turn > minTurn) { concave.Add(a); concave.Add(b); }
            }
            return (concave, feature);
        }

        private static Vector3 V(double[] n) => Vector3.Normalize(new Vector3((float)n[0], (float)n[1], (float)n[2]));

        private static void Accumulate(Dictionary<int, (double[] S, double W)> sum, int id, double[] v, double w)
        {
            if (!sum.TryGetValue(id, out var cur)) cur = (new double[6], 0.0);
            for (int q = 0; q < 6; q++) cur.S[q] += w * v[q];
            sum[id] = (cur.S, cur.W + w);
        }

        /// <summary>Corner values c_a of the linear field through the 4 Gauss-point values: c_g = (σ_g − β Σσ) / (α − β).</summary>
        internal static double[][] LinearFitCorners(double[][] gp)
        {
            var sum = new double[6];
            for (int g = 0; g < 4; g++) for (int q = 0; q < 6; q++) sum[q] += gp[g][q];
            var c = new double[4][];
            for (int g = 0; g < 4; g++)
            {
                c[g] = new double[6];
                for (int q = 0; q < 6; q++) c[g][q] = (gp[g][q] - GaussBeta * sum[q]) / (GaussAlpha - GaussBeta);
            }
            return c;
        }

        /// <summary>Barycentric coordinates (L1..L4) of Gauss point g: L_g = α, the others β.</summary>
        internal static double[] GaussBary(int g)
        {
            var l = new[] { GaussBeta, GaussBeta, GaussBeta, GaussBeta };
            l[g] = GaussAlpha;
            return l;
        }

        /// <summary>Quadratic C3D10 shape functions (CalculiX node order).</summary>
        internal static double[] ShapeValues(double[] l)
        {
            var n = new double[10];
            for (int a = 0; a < 4; a++) n[a] = l[a] * (2 * l[a] - 1);
            for (int m = 0; m < 6; m++) n[4 + m] = 4 * l[MidEdges[m, 0]] * l[MidEdges[m, 1]];
            return n;
        }

        /// <summary>Cartesian shape-function derivatives dN/dx (10×3) and det J at barycentric point <paramref name="l"/>.</summary>
        internal static (double[,] dNdx, double DetJ) ShapeDerivatives(double[] l, double[,] x)
        {
            // dN/dL_a, then dN/dξ_k = dN/dL_{k+1} − dN/dL_1 (ξ,η,ζ = L2, L3, L4)
            var dNdL = new double[10, 4];
            for (int a = 0; a < 4; a++) dNdL[a, a] = 4 * l[a] - 1;
            for (int m = 0; m < 6; m++)
            {
                int i = MidEdges[m, 0], j = MidEdges[m, 1];
                dNdL[4 + m, i] += 4 * l[j];
                dNdL[4 + m, j] += 4 * l[i];
            }
            var dNdXi = new double[10, 3];
            for (int a = 0; a < 10; a++)
                for (int k = 0; k < 3; k++) dNdXi[a, k] = dNdL[a, k + 1] - dNdL[a, 0];

            var jac = new double[3, 3];
            for (int k = 0; k < 3; k++)
                for (int c = 0; c < 3; c++)
                    for (int a = 0; a < 10; a++) jac[k, c] += dNdXi[a, k] * x[a, c];
            double det = jac[0, 0] * (jac[1, 1] * jac[2, 2] - jac[1, 2] * jac[2, 1])
                       - jac[0, 1] * (jac[1, 0] * jac[2, 2] - jac[1, 2] * jac[2, 0])
                       + jac[0, 2] * (jac[1, 0] * jac[2, 1] - jac[1, 1] * jac[2, 0]);
            if (Math.Abs(det) < 1e-300)
                return (new double[10, 3], 0.0);
            var inv = new double[3, 3];
            inv[0, 0] = (jac[1, 1] * jac[2, 2] - jac[1, 2] * jac[2, 1]) / det;
            inv[0, 1] = (jac[0, 2] * jac[2, 1] - jac[0, 1] * jac[2, 2]) / det;
            inv[0, 2] = (jac[0, 1] * jac[1, 2] - jac[0, 2] * jac[1, 1]) / det;
            inv[1, 0] = (jac[1, 2] * jac[2, 0] - jac[1, 0] * jac[2, 2]) / det;
            inv[1, 1] = (jac[0, 0] * jac[2, 2] - jac[0, 2] * jac[2, 0]) / det;
            inv[1, 2] = (jac[0, 2] * jac[1, 0] - jac[0, 0] * jac[1, 2]) / det;
            inv[2, 0] = (jac[1, 0] * jac[2, 1] - jac[1, 1] * jac[2, 0]) / det;
            inv[2, 1] = (jac[0, 1] * jac[2, 0] - jac[0, 0] * jac[2, 1]) / det;
            inv[2, 2] = (jac[0, 0] * jac[1, 1] - jac[0, 1] * jac[1, 0]) / det;
            // dN/dx_c = Σ_k (J⁻¹)_{c k} dN/dξ_k
            var dNdx = new double[10, 3];
            for (int a = 0; a < 10; a++)
                for (int c = 0; c < 3; c++)
                    for (int k = 0; k < 3; k++) dNdx[a, c] += inv[c, k] * dNdXi[a, k];
            return (dNdx, det);
        }

        /// <summary>Voigt strain (ε11, ε22, ε33, γ12, γ23, γ31) in the material frame: ε_loc = R ε Rᵀ.</summary>
        private static double[] StrainVoigt(double[,] dNdx, double[,] u, double[,] r)
        {
            var grad = new double[3, 3]; // ∂u_i/∂x_j
            for (int a = 0; a < 10; a++)
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++) grad[i, j] += u[a, i] * dNdx[a, j];
            var eps = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) eps[i, j] = 0.5 * (grad[i, j] + grad[j, i]);
            var loc = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    for (int p = 0; p < 3; p++)
                        for (int q = 0; q < 3; q++) loc[i, j] += r[i, p] * eps[p, q] * r[j, q];
            return new[] { loc[0, 0], loc[1, 1], loc[2, 2], 2 * loc[0, 1], 2 * loc[1, 2], 2 * loc[2, 0] };
        }

        /// <summary>Stiffness D, compliance S = D⁻¹ (material frame) and rotation R (rows = material axes, e3 = build direction).</summary>
        internal static (double[,] D, double[,] S, double[,] R) MaterialMatrices(ResolvedFemMaterial m)
        {
            ArgumentNullException.ThrowIfNull(m);
            double e = m.YoungsModulusMPa, nu = m.PoissonsRatio;
            double ez = e, nuz = nu, gz = e / (2 * (1 + nu)), g12 = e / (2 * (1 + nu));
            var r = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            if (m.Model == FemMaterialModel.OrthotropicFdm)
            {
                ez = m.YoungsModulusZMPa ?? e;
                nuz = m.PoissonsRatioXZ ?? nu;
                gz = m.ShearModulusXZMPa ?? gz;
                g12 = m.ShearModulusXYMPa ?? g12;
                Vector3 b = m.BuildDirection is { Length: 3 } bd ? Vector3.Normalize(new Vector3((float)bd[0], (float)bd[1], (float)bd[2])) : Vector3.UnitZ;
                if (!float.IsFinite(b.X)) b = Vector3.UnitZ;
                Vector3 pick = Math.Abs(b.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
                Vector3 e1 = Vector3.Normalize(Vector3.Cross(b, pick)), e2 = Vector3.Cross(b, e1);
                r = new double[3, 3] { { e1.X, e1.Y, e1.Z }, { e2.X, e2.Y, e2.Z }, { b.X, b.Y, b.Z } };
            }
            var s = new double[6, 6];
            s[0, 0] = s[1, 1] = 1.0 / e;
            s[2, 2] = 1.0 / ez;
            s[0, 1] = s[1, 0] = -nu / e;
            s[0, 2] = s[2, 0] = s[1, 2] = s[2, 1] = -nuz / e;
            s[3, 3] = 1.0 / g12;
            s[4, 4] = s[5, 5] = 1.0 / gz;
            return (Invert6(s), s, r);
        }

        private static double[,] Invert6(double[,] a)
        {
            const int n = 6;
            var m = new double[n, 2 * n];
            for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] = a[i, j]; m[i, n + i] = 1; }
            for (int c = 0; c < n; c++)
            {
                int p = c;
                for (int i = c + 1; i < n; i++) if (Math.Abs(m[i, c]) > Math.Abs(m[p, c])) p = i;
                if (Math.Abs(m[p, c]) < 1e-300) throw new InvalidOperationException("[CONFIG] FEM material compliance matrix is singular.");
                if (p != c) for (int j = 0; j < 2 * n; j++) (m[c, j], m[p, j]) = (m[p, j], m[c, j]);
                double inv = 1.0 / m[c, c];
                for (int j = 0; j < 2 * n; j++) m[c, j] *= inv;
                for (int i = 0; i < n; i++)
                {
                    if (i == c || m[i, c] == 0) continue;
                    double f = m[i, c];
                    for (int j = 0; j < 2 * n; j++) m[i, j] -= f * m[c, j];
                }
            }
            var r = new double[n, n];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) r[i, j] = m[i, n + j];
            return r;
        }

        private static double[] Mul(double[,] a, double[] v)
        {
            var r = new double[6];
            for (int i = 0; i < 6; i++) for (int j = 0; j < 6; j++) r[i] += a[i, j] * v[j];
            return r;
        }

        private static double Quad(double[,] a, double[] v)
        {
            double s = 0;
            for (int i = 0; i < 6; i++) for (int j = 0; j < 6; j++) s += v[i] * a[i, j] * v[j];
            return s;
        }

        private static double Sq(double v) => v * v;

        /// <summary>Von Mises stress of a Voigt stress vector (σ11, σ22, σ33, τ12, τ23, τ31); frame-invariant.</summary>
        private static double VonMises(double[] v)
            => Math.Sqrt(0.5 * (Sq(v[0] - v[1]) + Sq(v[1] - v[2]) + Sq(v[2] - v[0])) + 3.0 * (Sq(v[3]) + Sq(v[4]) + Sq(v[5])));
    }
}
