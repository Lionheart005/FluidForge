using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>Settings of <see cref="TopologyFilterChain"/> (WP 7.5-FEM.2 C.2).</summary>
    public sealed class TopologyFilterOptions
    {
        /// <summary>Radius R (mm) of the minimum-thickness (cone) density filter; R = d_min.</summary>
        public double FilterRadiusMm { get; init; }

        /// <summary>45° Langelaar printability filter along the build direction (grid +Z).</summary>
        public bool EnableOverhangFilter { get; init; } = true;

        /// <summary>
        /// NonDesign voxels pass through the printability filter (their printed density reveals unsupported NonDesign
        /// overhangs). NonDesign voxels whose whole support footprint lies outside the active domain (over FluidVoid /
        /// KeepOut / the grid border) bypass the filter (island-bypass protection). False: every NonDesign voxel bypasses.
        /// </summary>
        public bool SupportNonDesignOverhangs { get; init; } = true;

        /// <summary>Longest unsupported horizontal span (mm) that may be bridged (FDM 5 mm, LPBF / no printer 0 = off).</summary>
        public double BridgeLengthMm { get; init; }

        /// <summary>
        /// Void padding of the minimum-thickness filter: cone weights that fall outside the active domain (grid border,
        /// FluidVoid, KeepOut) count as void instead of being renormalised away. Without it a member lying against the
        /// design-space border only needs half of d_min to survive the filter, and the 0/1 cut leaves one-voxel-thin
        /// plates there. Voxels whose cone reaches a <see cref="PaddingAnchors"/> voxel, a NonDesign voxel, or (when
        /// <see cref="EnableOverhangFilter"/> is true) a build-plate voxel (layer k = 0) keep the renormalised filter,
        /// so supports, load zones, NonDesign faces and the build bed (including rotated build directions) stay attachable.
        /// </summary>
        public bool VoidPadding { get; init; } = true;

        /// <summary>Per active voxel: boundary-condition voxels (supports, load zones) near which the filter is renormalised.</summary>
        public IReadOnlyList<bool>? PaddingAnchors { get; init; }

        /// <summary>Thread count (≤ 0: all logical processors). Results do not depend on it.</summary>
        public int MaxDegreeOfParallelism { get; init; } = -1;
    }

    /// <summary>
    /// One evaluation of the printed-density chain x → ρ̃ → ρ̄ → ξ for one projection threshold η, with everything the
    /// exact adjoint needs. Arrays are indexed by the active element index of the grid.
    /// </summary>
    public sealed class PrintedDensityField
    {
        internal PrintedDensityField(int n, double beta, double eta, double[] rhoTilde)
        {
            Beta = beta;
            Eta = eta;
            RhoTilde = rhoTilde;
            RhoBar = new double[n];
            ProjectionDerivative = new double[n];
            Printed = new double[n];
            Physical = new double[n];
            SupportRaw = new double[n];
            SupportMax = new double[n];
            SupportNorm = new double[n];
            Bridge = new double[n];
            SupportEffective = new double[n];
            Mode = new byte[n];
        }

        public double Beta { get; }

        public double Eta { get; }

        /// <summary>Filtered density ρ̃ (shared between nominal and eroded evaluations).</summary>
        public double[] RhoTilde { get; }

        /// <summary>Projected density ρ̄ (NonDesign = 1).</summary>
        public double[] RhoBar { get; }

        /// <summary>dρ̄/dρ̃ (0 for NonDesign).</summary>
        public double[] ProjectionDerivative { get; }

        /// <summary>Printed density ξ after the printability filter (NonDesign may be &lt; 1 where it is unsupported).</summary>
        public double[] Printed { get; }

        /// <summary>Density that the mechanics and the material see: ξ, with NonDesign fixed to 1.</summary>
        public double[] Physical { get; }

        /// <summary>Support Ξ = (Σ_S max(ξ_k, 10⁻⁵)^P)^(1/Q) from the layer below.</summary>
        internal double[] SupportRaw { get; }

        internal double[] SupportMax { get; }

        internal double[] SupportNorm { get; }

        /// <summary>Bridge support B (0 where no bridge line exists).</summary>
        internal double[] Bridge { get; }

        /// <summary>Ξ' = smax(Ξ, B) (or Ξ without bridge lines).</summary>
        internal double[] SupportEffective { get; }

        /// <summary>0: pass-through (layer 0, bypass, filter off); 1: ξ = smin(ρ̄, Ξ); 2: ξ = smin(ρ̄, smax(Ξ, B)).</summary>
        internal byte[] Mode { get; }
    }

    /// <summary>
    /// Printable-density chain of the native grower (WP 7.5-FEM.2 C.2), all steps with exact adjoints:
    /// <list type="number">
    /// <item>minimum-thickness filter ρ̃_e = Σ w_ei x_i / Σ w_ei, w_ei = max(0, R − ‖x_e − x_i‖) (transposed filter for backprop);</item>
    /// <item>projection ρ̄ = (tanh βη + tanh β(ρ̃ − η)) / (tanh βη + tanh β(1 − η)) (β ≤ 0: off);</item>
    /// <item>Langelaar 45° filter layer by layer from the bed up: ξ_i = smin(ρ̄_i, Ξ_i), Ξ_i = (Σ_{k∈S_i} max(ξ_k, 10⁻⁵)^P)^(1/Q)
    /// over the 5 voxels below (Cross5), P = 40, Q = P + ln 5 / ln 0.5, smin(a,b) = ½(a + b − √((a−b)² + ε) + √ε), ε = 10⁻⁴;</item>
    /// <item>short bridges: Ξ_i ← smax(Ξ_i, B_i), B_i = smax over horizontal X/Y lines through i (i interior, unsupported span
    /// ≤ L_br) of smin(Ξ_start, Ξ_end, ρ̄ along the line); only Ξ of the layer below is read, so the sweep stays explicit.</item>
    /// </list>
    /// The robust (eroded) design is the same chain with η = 0.75 from the same ρ̃.
    /// </summary>
    public sealed class TopologyFilterChain
    {
        /// <summary>Exponent P of the Langelaar support p-norm.</summary>
        public const double OverhangP = 40.0;

        /// <summary>Smoothing ε of smin / smax.</summary>
        public const double SmoothEpsilon = 1e-4;

        /// <summary>Floor of the supporting densities before raising to P (10⁻⁹ underflowed to NaN in the prototype).</summary>
        public const double SupportFloor = 1e-5;

        /// <summary>Q = P + ln 5 / ln 0.5: five supporting voxels at 0.5 give Ξ = 0.5.</summary>
        public static readonly double OverhangQ = OverhangP + Math.Log(5.0) / Math.Log(0.5);

        private static readonly double SqrtEps = Math.Sqrt(SmoothEpsilon);
        private static readonly (int Di, int Dj)[] Cross5 = { (0, 0), (-1, 0), (1, 0), (0, -1), (0, 1) };

        private readonly VoxelGrid _grid;
        private readonly TopologyFilterOptions _options;
        private readonly ParallelOptions _parallel;
        private readonly int[] _denseToActive;
        private readonly int[] _ai, _aj, _ak;
        private readonly (int Di, int Dj, int Dk, double W)[] _stencil;
        private readonly double[] _weightSum;
        private readonly bool[] _bypass;
        private readonly int _bridgeInterior;

        public TopologyFilterChain(VoxelGrid grid, TopologyFilterOptions options)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (!double.IsFinite(options.FilterRadiusMm) || options.FilterRadiusMm < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options), $"[CONFIG] FilterRadiusMm must be finite and >= 0 (got {options.FilterRadiusMm}).");
            if (!double.IsFinite(options.BridgeLengthMm) || options.BridgeLengthMm < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options), $"[CONFIG] BridgeLengthMm must be finite and >= 0 (got {options.BridgeLengthMm}).");
            _parallel = new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount };

            int n = grid.ActiveElementCount;
            int nx = grid.Nx, ny = grid.Ny;
            _denseToActive = new int[checked(nx * ny * grid.Nz)];
            Array.Fill(_denseToActive, -1);
            _ai = new int[n]; _aj = new int[n]; _ak = new int[n];
            for (int a = 0; a < n; a++)
            {
                int e = grid.ActiveElements[a];
                _denseToActive[e] = a;
                _ai[a] = e % nx; _aj[a] = e / nx % ny; _ak[a] = e / (nx * ny);
            }

            // cone filter stencil (symmetric), weights in mm
            double h = grid.VoxelSizeMm, r = options.FilterRadiusMm;
            var stencil = new List<(int, int, int, double)>();
            int reach = (int)Math.Ceiling(r / h);
            for (int dk = -reach; dk <= reach; dk++)
                for (int dj = -reach; dj <= reach; dj++)
                    for (int di = -reach; di <= reach; di++)
                    {
                        double w = r - h * Math.Sqrt(di * di + dj * dj + dk * dk);
                        if (w > 0.0) stencil.Add((di, dj, dk, w));
                    }
            if (stencil.Count == 0) stencil.Add((0, 0, 0, 1.0)); // R = 0: identity
            _stencil = stencil.ToArray();
            if (options.PaddingAnchors != null && options.PaddingAnchors.Count != n)
                throw new ArgumentException("PaddingAnchors must have one entry per active voxel.", nameof(options));
            _weightSum = new double[n];
            Parallel.For(0, n, _parallel, a =>
            {
                double inside = 0.0, all = 0.0;
                bool anchored = false;
                foreach ((int di, int dj, int dk, double w) in _stencil)
                {
                    all += w;
                    int b = Neighbour(a, di, dj, dk);
                    if (b < 0) continue;
                    inside += w;
                    if (grid.ActiveNonDesign[b] || (options.PaddingAnchors != null && options.PaddingAnchors[b]) || (options.EnableOverhangFilter && _ak[b] == 0)) anchored = true;
                }
                // the weights stay fixed per voxel, so H remains linear and DensityFilterTranspose stays exact
                _weightSum[a] = options.VoidPadding && !anchored ? all : inside;
            });

            // NonDesign bypass (island protection / SupportNonDesignOverhangs = false)
            _bypass = new bool[n];
            int nd = 0, ndIsland = 0;
            for (int a = 0; a < n; a++)
            {
                if (!grid.ActiveNonDesign[a]) continue;
                nd++;
                if (_ak[a] == 0) continue;
                if (!options.SupportNonDesignOverhangs) { _bypass[a] = true; continue; }
                bool any = false;
                foreach ((int di, int dj) in Cross5)
                    if (Neighbour(a, di, dj, -1) >= 0) { any = true; break; }
                if (!any) { _bypass[a] = true; ndIsland++; }
            }
            NonDesignIslandBypassCount = ndIsland;
            FilteredNonDesignCount = 0;
            for (int a = 0; a < n; a++)
                if (options.EnableOverhangFilter && grid.ActiveNonDesign[a] && !_bypass[a] && _ak[a] > 0) FilteredNonDesignCount++;

            _bridgeInterior = 0;
            if (options.EnableOverhangFilter && options.BridgeLengthMm > 0.0)
            {
                _bridgeInterior = (int)Math.Floor(options.BridgeLengthMm / h + 1e-9);
                if (_bridgeInterior > 64)
                    throw new InvalidOperationException(
                        string.Create(CultureInfo.InvariantCulture, $"[CONFIG] BridgeLengthMm = {options.BridgeLengthMm:G4} mm spans {_bridgeInterior} voxels at VoxelSizeMm = {h:G4} mm (limit 64). Increase VoxelSizeMm or reduce BridgeLengthMm."));
            }
        }

        public VoxelGrid Grid => _grid;

        public TopologyFilterOptions Options => _options;

        /// <summary>Longest bridgeable unsupported span in voxels (0 = bridges off).</summary>
        public int BridgeSpanVoxels => _bridgeInterior;

        /// <summary>NonDesign voxels that bypass the printability filter because nothing active lies below them.</summary>
        public int NonDesignIslandBypassCount { get; }

        /// <summary>NonDesign voxels above layer 0 that pass through the printability filter (they need support).</summary>
        public int FilteredNonDesignCount { get; }

        /// <summary>True when NonDesign voxel <paramref name="a"/> passes through the printability filter.</summary>
        public bool IsFilteredNonDesign(int a) => _options.EnableOverhangFilter && _grid.ActiveNonDesign[a] && !_bypass[a] && _ak[a] > 0;

        // ------------------------------------------------------------------------------------------------------------
        // 1. Minimum-thickness density filter
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>ρ̃ = H x (x per active element; NonDesign entries should be 1).</summary>
        public double[] DensityFilter(ReadOnlySpan<double> x)
        {
            if (x.Length != _grid.ActiveElementCount) throw new ArgumentException("Length must equal the number of active voxels.", nameof(x));
            var xa = x.ToArray();
            var result = new double[xa.Length];
            Parallel.For(0, xa.Length, _parallel, a =>
            {
                double s = 0.0;
                foreach ((int di, int dj, int dk, double w) in _stencil)
                {
                    int b = Neighbour(a, di, dj, dk);
                    if (b >= 0) s += w * xa[b];
                }
                result[a] = s / _weightSum[a];
            });
            return result;
        }

        /// <summary>Hᵀ g (exact transpose of <see cref="DensityFilter"/>).</summary>
        public double[] DensityFilterTranspose(ReadOnlySpan<double> g)
        {
            if (g.Length != _grid.ActiveElementCount) throw new ArgumentException("Length must equal the number of active voxels.", nameof(g));
            var scaled = new double[g.Length];
            for (int a = 0; a < g.Length; a++) scaled[a] = g[a] / _weightSum[a];
            var result = new double[g.Length];
            Parallel.For(0, g.Length, _parallel, b =>
            {
                double s = 0.0;
                foreach ((int di, int dj, int dk, double w) in _stencil)
                {
                    int a = Neighbour(b, di, dj, dk);
                    if (a >= 0) s += w * scaled[a];
                }
                result[b] = s;
            });
            return result;
        }

        // ------------------------------------------------------------------------------------------------------------
        // 2. Projection
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>tanh projection; β ≤ 0 is the identity.</summary>
        public static double Project(double rhoTilde, double beta, double eta)
        {
            if (!(beta > 0.0)) return rhoTilde;
            double d = Math.Tanh(beta * eta) + Math.Tanh(beta * (1.0 - eta));
            return (Math.Tanh(beta * eta) + Math.Tanh(beta * (rhoTilde - eta))) / d;
        }

        /// <summary>dρ̄/dρ̃ of <see cref="Project"/>.</summary>
        public static double ProjectDerivative(double rhoTilde, double beta, double eta)
        {
            if (!(beta > 0.0)) return 1.0;
            double d = Math.Tanh(beta * eta) + Math.Tanh(beta * (1.0 - eta));
            double t = Math.Tanh(beta * (rhoTilde - eta));
            return beta * (1.0 - t * t) / d;
        }

        /// <summary>smin(a, b) = ½(a + b − √((a − b)² + ε) + √ε).</summary>
        public static double SMin(double a, double b) => 0.5 * (a + b - Math.Sqrt((a - b) * (a - b) + SmoothEpsilon) + SqrtEps);

        /// <summary>smax(a, b) = ½(a + b + √((a − b)² + ε) − √ε).</summary>
        public static double SMax(double a, double b) => 0.5 * (a + b + Math.Sqrt((a - b) * (a - b) + SmoothEpsilon) - SqrtEps);

        private static void SMinGrad(double a, double b, out double da, out double db)
        {
            double d = (a - b) / Math.Sqrt((a - b) * (a - b) + SmoothEpsilon);
            da = 0.5 * (1.0 - d);
            db = 0.5 * (1.0 + d);
        }

        private static void SMaxGrad(double a, double b, out double da, out double db)
        {
            double d = (a - b) / Math.Sqrt((a - b) * (a - b) + SmoothEpsilon);
            da = 0.5 * (1.0 + d);
            db = 0.5 * (1.0 - d);
        }

        // ------------------------------------------------------------------------------------------------------------
        // 3.–4. Forward: projection + printability (+ bridges)
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Full forward chain x → ξ for threshold <paramref name="eta"/>.</summary>
        public PrintedDensityField Forward(ReadOnlySpan<double> x, double beta, double eta)
            => Print(DensityFilter(x), beta, eta);

        /// <summary>Projection and printability filter from a given ρ̃ (the robust formulation evaluates it twice).</summary>
        public PrintedDensityField Print(double[] rhoTilde, double beta, double eta)
        {
            ArgumentNullException.ThrowIfNull(rhoTilde);
            int n = _grid.ActiveElementCount;
            if (rhoTilde.Length != n) throw new ArgumentException("Length must equal the number of active voxels.", nameof(rhoTilde));
            var f = new PrintedDensityField(n, beta, eta, rhoTilde);
            bool[] nd = _grid.ActiveNonDesign;
            Parallel.For(0, n, _parallel, a =>
            {
                if (nd[a]) { f.RhoBar[a] = 1.0; f.ProjectionDerivative[a] = 0.0; }
                else
                {
                    f.RhoBar[a] = Project(rhoTilde[a], beta, eta);
                    f.ProjectionDerivative[a] = ProjectDerivative(rhoTilde[a], beta, eta);
                }
            });

            if (!_options.EnableOverhangFilter)
            {
                Array.Copy(f.RhoBar, f.Printed, n);
            }
            else
            {
                int[] slab = _grid.SlabStart;
                for (int k = 0; k < _grid.Nz; k++)
                {
                    int lo = slab[k], hi = slab[k + 1];
                    if (lo == hi) continue;
                    if (k == 0)
                    {
                        for (int a = lo; a < hi; a++) f.Printed[a] = f.RhoBar[a];
                        continue;
                    }
                    Parallel.For(lo, hi, _parallel, a => ComputeSupport(f, a));
                    if (_bridgeInterior > 0)
                        Parallel.For(lo, hi, _parallel, a => ComputeBridge(f, a));
                    Parallel.For(lo, hi, _parallel, a =>
                    {
                        if (_bypass[a]) { f.Mode[a] = 0; f.Printed[a] = f.RhoBar[a]; return; }
                        double s = f.SupportRaw[a];
                        if (f.Mode[a] == 2) s = SMax(s, f.Bridge[a]);
                        else f.Mode[a] = 1;
                        f.SupportEffective[a] = s;
                        f.Printed[a] = SMin(f.RhoBar[a], s);
                    });
                }
            }

            for (int a = 0; a < n; a++)
                f.Physical[a] = nd[a] ? 1.0 : f.Printed[a];
            return f;
        }

        private void ComputeSupport(PrintedDensityField f, int a)
        {
            Span<double> s = stackalloc double[5];
            double m = 0.0;
            for (int c = 0; c < 5; c++)
            {
                int b = Neighbour(a, Cross5[c].Di, Cross5[c].Dj, -1);
                double v = b >= 0 ? Math.Max(f.Printed[b], SupportFloor) : SupportFloor;
                s[c] = v;
                if (v > m) m = v;
            }
            double sum = 0.0;
            for (int c = 0; c < 5; c++) sum += Math.Pow(s[c] / m, OverhangP);
            f.SupportMax[a] = m;
            f.SupportNorm[a] = sum;
            f.SupportRaw[a] = Math.Pow(m, OverhangP / OverhangQ) * Math.Pow(sum, 1.0 / OverhangQ);
        }

        /// <summary>Bridge support B_a; sets Mode = 2 when at least one admissible line exists.</summary>
        private void ComputeBridge(PrintedDensityField f, int a)
        {
            if (_bypass[a]) return;
            int maxVals = _bridgeInterior + 4;
            Span<double> vals = stackalloc double[maxVals];
            bool found = false;
            double best = 0.0;
            for (int axis = 0; axis < 2; axis++)
            {
                foreach ((int s, int e) in Lines(a, axis))
                {
                    int count = CollectLine(f, a, axis, s, e, vals);
                    double v = vals[0];
                    for (int t = 1; t < count; t++) v = SMin(v, vals[t]);
                    best = found ? SMax(best, v) : v;
                    found = true;
                }
            }
            if (found)
            {
                f.Bridge[a] = best;
                f.Mode[a] = 2;
            }
        }

        /// <summary>
        /// Admissible lines through active voxel a along X (axis 0) or Y (axis 1) in its layer: offsets s &lt; 0 &lt; e relative
        /// to a, all voxels active, unsupported interior span e − s − 1 ≤ L_br / h. Deterministic order (s descending, e ascending).
        /// </summary>
        private IEnumerable<(int S, int E)> Lines(int a, int axis)
        {
            int lv = _bridgeInterior;
            // contiguous active run around a within reach
            int left = 0;
            while (left < lv && Neighbour(a, axis == 0 ? -(left + 1) : 0, axis == 1 ? -(left + 1) : 0, 0) >= 0) left++;
            int right = 0;
            while (right < lv && Neighbour(a, axis == 0 ? right + 1 : 0, axis == 1 ? right + 1 : 0, 0) >= 0) right++;
            for (int s = -1; s >= -left; s--)
                for (int e = 1; e <= right; e++)
                    if (e - s - 1 <= lv)
                        yield return (s, e);
        }

        /// <summary>Values of one line in chain order: Ξ_start, Ξ_end, ρ̄_s … ρ̄_e.</summary>
        private int CollectLine(PrintedDensityField f, int a, int axis, int s, int e, Span<double> vals)
        {
            int bs = LineVoxel(a, axis, s), be = LineVoxel(a, axis, e);
            int c = 0;
            vals[c++] = f.SupportRaw[bs];
            vals[c++] = f.SupportRaw[be];
            for (int t = s; t <= e; t++) vals[c++] = f.RhoBar[LineVoxel(a, axis, t)];
            return c;
        }

        private int LineVoxel(int a, int axis, int offset)
            => Neighbour(a, axis == 0 ? offset : 0, axis == 1 ? offset : 0, 0);

        // ------------------------------------------------------------------------------------------------------------
        // Adjoint
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// d/dρ̃ of a function with gradient <paramref name="dPrinted"/> = ∂F/∂ξ (printed density) — exact top-down adjoint
        /// of the printability filter (incl. bridges) and the projection. NonDesign entries of the result are 0.
        /// </summary>
        public double[] PrintAdjoint(PrintedDensityField f, ReadOnlySpan<double> dPrinted)
        {
            ArgumentNullException.ThrowIfNull(f);
            int n = _grid.ActiveElementCount;
            if (dPrinted.Length != n) throw new ArgumentException("Length must equal the number of active voxels.", nameof(dPrinted));
            var gXi = dPrinted.ToArray();
            var gRhoBar = new double[n];

            if (!_options.EnableOverhangFilter)
            {
                Array.Copy(gXi, gRhoBar, n);
            }
            else
            {
                var gSupport = new double[n];
                var gBridge = _bridgeInterior > 0 ? new double[n] : null;
                int[] slab = _grid.SlabStart;
                for (int k = _grid.Nz - 1; k >= 1; k--)
                {
                    int lo = slab[k], hi = slab[k + 1];
                    if (lo == hi) continue;
                    // ξ = smin(ρ̄, Ξ') and Ξ' = smax(Ξ, B)
                    Parallel.For(lo, hi, _parallel, a =>
                    {
                        if (f.Mode[a] == 0) { gRhoBar[a] += gXi[a]; return; }
                        SMinGrad(f.RhoBar[a], f.SupportEffective[a], out double dA, out double dB);
                        gRhoBar[a] += gXi[a] * dA;
                        double gEff = gXi[a] * dB;
                        if (f.Mode[a] == 2)
                        {
                            SMaxGrad(f.SupportRaw[a], f.Bridge[a], out double dS, out double dBr);
                            gSupport[a] = gEff * dS;
                            gBridge![a] = gEff * dBr;
                        }
                        else gSupport[a] = gEff;
                    });

                    // bridge lines write into Ξ of their end voxels and ρ̄ along the line (same layer): sequential per layer
                    if (gBridge != null)
                    {
                        for (int a = lo; a < hi; a++)
                            if (f.Mode[a] == 2 && gBridge[a] != 0.0)
                                BridgeAdjoint(f, a, gBridge[a], gSupport, gRhoBar);
                    }

                    // Ξ_a = (Σ_S s^P)^(1/Q) → ξ of layer k − 1 (gather per lower voxel: no write conflicts)
                    int plo = slab[k - 1], phi = slab[k];
                    Parallel.For(plo, phi, _parallel, b =>
                    {
                        if (f.Printed[b] < SupportFloor) return;
                        double acc = 0.0;
                        for (int c = 0; c < 5; c++)
                        {
                            // voxel above whose footprint offset c hits b: a = b − offset
                            int a = Neighbour(b, -Cross5[c].Di, -Cross5[c].Dj, 1);
                            if (a < 0) continue;
                            double g = gSupport[a]; // pass-through voxels only carry bridge-endpoint terms here

                            if (g == 0.0) continue;
                            double m = f.SupportMax[a];
                            double dXi = OverhangP / OverhangQ * f.SupportRaw[a] / (m * f.SupportNorm[a]) * Math.Pow(f.Printed[b] / m, OverhangP - 1.0);
                            acc += g * dXi;
                        }
                        gXi[b] += acc;
                    });
                }
                for (int a = slab[0]; a < slab[1]; a++) gRhoBar[a] += gXi[a];
            }

            var result = new double[n];
            for (int a = 0; a < n; a++)
                result[a] = gRhoBar[a] * f.ProjectionDerivative[a];
            return result;
        }

        /// <summary>Backprop of B_a = smax over lines of smin(Ξ_s, Ξ_e, ρ̄ …) (same chain order as the forward pass).</summary>
        private void BridgeAdjoint(PrintedDensityField f, int a, double gB, double[] gSupport, double[] gRhoBar)
        {
            var lines = new List<(int Axis, int S, int E, double V)>();
            int maxVals = _bridgeInterior + 4;
            Span<double> vals = stackalloc double[maxVals];
            Span<double> prefix = stackalloc double[maxVals];
            for (int axis = 0; axis < 2; axis++)
                foreach ((int s, int e) in Lines(a, axis))
                {
                    int count = CollectLine(f, a, axis, s, e, vals);
                    double v = vals[0];
                    for (int t = 1; t < count; t++) v = SMin(v, vals[t]);
                    lines.Add((axis, s, e, v));
                }

            // reverse the smax chain: best_0 = v_0, best_l = smax(best_{l−1}, v_l)
            int nl = lines.Count;
            var best = new double[nl];
            best[0] = lines[0].V;
            for (int l = 1; l < nl; l++) best[l] = SMax(best[l - 1], lines[l].V);
            var gLine = new double[nl];
            double g = gB;
            for (int l = nl - 1; l >= 1; l--)
            {
                SMaxGrad(best[l - 1], lines[l].V, out double dPrev, out double dV);
                gLine[l] = g * dV;
                g *= dPrev;
            }
            gLine[0] = g;

            for (int l = 0; l < nl; l++)
            {
                if (gLine[l] == 0.0) continue;
                (int axis, int s, int e, _) = lines[l];
                int count = CollectLine(f, a, axis, s, e, vals);
                prefix[0] = vals[0];
                for (int t = 1; t < count; t++) prefix[t] = SMin(prefix[t - 1], vals[t]);
                double gv = gLine[l];
                // reverse the smin chain
                for (int t = count - 1; t >= 1; t--)
                {
                    SMinGrad(prefix[t - 1], vals[t], out double dPrev, out double dVal);
                    AccumulateLineValue(a, axis, s, e, t, gv * dVal, gSupport, gRhoBar);
                    gv *= dPrev;
                }
                AccumulateLineValue(a, axis, s, e, 0, gv, gSupport, gRhoBar);
            }
        }

        private void AccumulateLineValue(int a, int axis, int s, int e, int index, double g, double[] gSupport, double[] gRhoBar)
        {
            if (index == 0) gSupport[LineVoxel(a, axis, s)] += g;
            else if (index == 1) gSupport[LineVoxel(a, axis, e)] += g;
            else gRhoBar[LineVoxel(a, axis, s + index - 2)] += g;
        }

        /// <summary>d/dx of a function with gradient ∂F/∂ξ: printability + projection adjoint followed by Hᵀ.</summary>
        public double[] Backward(PrintedDensityField f, ReadOnlySpan<double> dPrinted)
            => DensityFilterTranspose(PrintAdjoint(f, dPrinted));

        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Active index of the voxel at offset (di, dj, dk) from active voxel a, or −1.</summary>
        internal int Neighbour(int a, int di, int dj, int dk)
        {
            int i = _ai[a] + di, j = _aj[a] + dj, k = _ak[a] + dk;
            if (i < 0 || j < 0 || k < 0 || i >= _grid.Nx || j >= _grid.Ny || k >= _grid.Nz) return -1;
            return _denseToActive[i + _grid.Nx * (j + _grid.Ny * k)];
        }
    }
}
