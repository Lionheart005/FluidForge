using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>Settings of <see cref="MatrixFreeMultigridSolver"/> (defaults per WP 7.5-FEM.2 C.4).</summary>
    public sealed class MultigridSolverOptions
    {
        /// <summary>Tolerance in the optimization loop (warm-started solves).</summary>
        public const double LoopTolerance = 1e-4;

        /// <summary>Tolerance of the final evaluation.</summary>
        public const double FinalTolerance = 1e-6;

        /// <summary>Relative residual ‖b − K u‖ / ‖b‖ at which the FCG iteration stops.</summary>
        public double Tolerance { get; init; } = FinalTolerance;

        /// <summary>Iteration cap; reaching it is an error (no silent fallback).</summary>
        public int MaxCgIterations { get; init; } = 500;

        /// <summary>Thread count (≤ 0: all logical processors). Results are bit-identical for every value.</summary>
        public int MaxDegreeOfParallelism { get; init; } = -1;

        /// <summary>Degree of the 4th-kind Chebyshev smoother.</summary>
        public int ChebyshevDegree { get; init; } = 3;

        /// <summary>Power iterations for λ_max(D⁻¹A) per level.</summary>
        public int PowerIterations { get; init; } = 15;

        /// <summary>Safety factor on the λ_max estimate.</summary>
        public double LambdaSafetyFactor { get; init; } = 1.15;

        /// <summary>The coarsest level has at most this many nodes (dense Cholesky there).</summary>
        public int CoarsestMaxNodes { get; init; } = 500;

        /// <summary>Pivots below this value (after diagonal scaling) are dropped in the coarse Cholesky factorization.</summary>
        public double PivotDropTolerance { get; init; } = 1e-5;

        /// <summary>Equilibrium gate ‖ΣF + ΣR‖ / scale.</summary>
        public double EquilibriumTolerance { get; init; } = 1e-3;

        /// <summary>Cancels the iteration (checked every FCG step).</summary>
        public CancellationToken CancellationToken { get; init; }

        /// <summary>Resource guard; <c>null</c> = <see cref="ResourceGuardScope.Current"/>.</summary>
        public ResourceGuardMonitor? ResourceGuard { get; init; }

        /// <summary>Optional progress log (iterations, residuals, timings).</summary>
        public Action<string>? Log { get; init; }

        internal int EffectiveThreads => MaxDegreeOfParallelism > 0 ? MaxDegreeOfParallelism : Environment.ProcessorCount;
    }

    /// <summary>Result of one static solve on the voxel grid (build frame; forces in N, lengths in mm).</summary>
    public sealed record VoxelSolveResult(
        double[] Displacement,
        int Iterations,
        double RelativeResidual,
        int Restarts,
        double ComplianceNmm,
        double[] AppliedForceBuild,
        double[] ReactionForceBuild,
        double EquilibriumError,
        double SolveSeconds,
        int DroppedPivots = 0)
    {
        /// <summary>Strain energy ½ fᵀu in N·mm.</summary>
        public double StrainEnergyNmm => 0.5 * ComplianceNmm;

        /// <summary>Largest nodal displacement magnitude in mm.</summary>
        public double MaxDisplacementMm
        {
            get
            {
                double m = 0.0;
                for (int n = 0; n < Displacement.Length / 3; n++)
                {
                    double ux = Displacement[3 * n], uy = Displacement[3 * n + 1], uz = Displacement[3 * n + 2];
                    m = Math.Max(m, ux * ux + uy * uy + uz * uz);
                }
                return Math.Sqrt(m);
            }
        }
    }

    /// <summary>Raised when the voxel solver does not converge, breaks down or fails the equilibrium gate.</summary>
    public sealed class VoxelSolverException : InvalidOperationException
    {
        public VoxelSolverException(string message, int iterations, double relativeResidual, int droppedPivots = 0)
            : base(message)
        {
            Iterations = iterations;
            RelativeResidual = relativeResidual;
            DroppedPivots = droppedPivots;
        }

        public int Iterations { get; }

        public double RelativeResidual { get; }

        public int DroppedPivots { get; }
    }

    /// <summary>
    /// Linear static solver of the voxel grower (WP 7.5-FEM.2 C.4): flexible conjugate gradients in <c>float64</c>,
    /// preconditioned by one geometric multigrid V-cycle in <c>float32</c>.
    /// <list type="bullet">
    /// <item>Finest level matrix-free: K = E₀ Σ_e (E_e/E₀) K₀ — no global sparse matrix.</item>
    /// <item>Coarse levels (factor 2, at least 2 levels, down to ≤ <see cref="MultigridSolverOptions.CoarsestMaxNodes"/> nodes):
    /// exact Galerkin element matrices K_c = Σᵢ Pᵢᵀ Kᵢ Pᵢ; on level 1 Σᵢ Eᵢ Mᵢ with 8 precomputed Mᵢ = Pᵢᵀ K₀ Pᵢ. Supported DOFs
    /// are masked in the fine element matrices before coarsening.</item>
    /// <item>Smoother: 4th-kind Chebyshev (degree 3) with 3 × 3 block Jacobi; λ_max by power iteration × 1.15.</item>
    /// <item>Coarsest level: dense Cholesky after diagonal scaling with pivot drop (&lt; 10⁻⁵).</item>
    /// <item>Determinism: element products in load-balanced chunks, assembled by the two-colour z-slab scatter (even, then odd
    /// voxel layers; one layer per task, so no two threads write the same node), and fixed-block reductions (1024 entries,
    /// blocks summed sequentially) — bit-identical results for every thread count.</item>
    /// </list>
    /// FCG restarts safely when pᵀq ≤ 0 or rᵀz ≤ 0 (float32 V-cycle and pivot drop make the preconditioner slightly
    /// non-symmetric). Non-convergence, NaN and equilibrium violations are errors; there is no silent fallback.
    /// </summary>
    public sealed class MatrixFreeMultigridSolver
    {
        private const int ReductionBlock = 1024;
        private const int VectorBlock = 4096;
        private const int ElementBlock = 256;
        private const int BatchElements = 65536;

        private readonly VoxelGrid _grid;
        private readonly IncompatibleVoxelElement _element;
        private readonly MultigridSolverOptions _options;
        private readonly ParallelOptions _parallel;
        private readonly List<MgLevel> _levels = new();
        private readonly double[][] _childMatrices = new double[8][]; // M_c = P_cᵀ K₀ P_c
        private readonly double[] _elementScale;
        private CoarseCholesky? _coarse;

        // FCG work vectors (double)
        private readonly double[] _r, _z, _p, _q, _tmp;
        private readonly double[] _fineElementOut; // element forces of one batch (double operator)
        private double[] _partials = Array.Empty<double>();

        public MatrixFreeMultigridSolver(
            VoxelGrid grid,
            IncompatibleVoxelElement element,
            bool[] fixedDofs,
            double[]? relativeStiffness = null,
            MultigridSolverOptions? options = null)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _element = element ?? throw new ArgumentNullException(nameof(element));
            ArgumentNullException.ThrowIfNull(fixedDofs);
            if (fixedDofs.Length != grid.DofCount)
                throw new ArgumentException("Fixed DOF mask length must equal 3 × node count.", nameof(fixedDofs));
            if (Math.Abs(element.VoxelSizeMm - grid.VoxelSizeMm) > 1e-9 * grid.VoxelSizeMm)
                throw new ArgumentException("Element and grid voxel sizes differ.", nameof(element));
            _options = options ?? new MultigridSolverOptions();
            if (_options.MaxCgIterations < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxCgIterations must be >= 1.");
            if (_options.ChebyshevDegree < 1) throw new ArgumentOutOfRangeException(nameof(options), "ChebyshevDegree must be >= 1.");
            _parallel = new ParallelOptions { MaxDegreeOfParallelism = _options.EffectiveThreads, CancellationToken = _options.CancellationToken };

            var sw = Stopwatch.StartNew();
            for (int c = 0; c < 8; c++)
                _childMatrices[c] = GalerkinChild(element.K0, c);

            MgLevel fine = MgLevel.FromGrid(grid, fixedDofs);
            _levels.Add(fine);
            while (true)
            {
                MgLevel last = _levels[^1];
                bool enough = _levels.Count >= 2 && last.NodeCount <= _options.CoarsestMaxNodes;
                if (enough || (_levels.Count >= 2 && last.Nx == 1 && last.Ny == 1 && last.Nz == 1))
                    break;
                _levels.Add(MgLevel.Coarsen(last, _parallel));
            }

            int n = grid.DofCount;
            _r = new double[n]; _z = new double[n]; _p = new double[n]; _q = new double[n]; _tmp = new double[n];
            _fineElementOut = new double[24 * fine.MaxBatch];
            _elementScale = new double[grid.ActiveElementCount];
            GeometrySeconds = sw.Elapsed.TotalSeconds;
            if (relativeStiffness != null) SetElementStiffness(relativeStiffness);
            else
            {
                Array.Fill(_elementScale, 1.0);
                Setup();
            }
        }

        /// <summary>Node count per level (finest first).</summary>
        public IReadOnlyList<int> LevelNodeCounts => _levels.Select(l => l.NodeCount).ToArray();

        /// <summary>Element count per level (finest first).</summary>
        public IReadOnlyList<int> LevelElementCounts => _levels.Select(l => l.ElemCount).ToArray();

        public int LevelCount => _levels.Count;

        /// <summary>Wall time of the last numeric setup (Galerkin matrices, smoothers, Cholesky).</summary>
        public double SetupSeconds { get; private set; }

        /// <summary>Wall time of the geometric hierarchy construction (levels, numbering, transfer lists).</summary>
        public double GeometrySeconds { get; }

        /// <summary>Pivots dropped in the last coarse factorization.</summary>
        public int DroppedPivots => _coarse?.Dropped ?? 0;

        /// <summary>Fixed DOF mask of the finest level.</summary>
        public bool[] FixedDofs => _levels[0].Fixed;

        /// <summary>E₀ in MPa.</summary>
        public double ReferenceModulusMPa => _element.ReferenceModulusMPa;

        /// <summary>
        /// Sets E_e/E₀ per active element (after SIMP) and rebuilds the Galerkin hierarchy, smoothers and coarse factorization.
        /// </summary>
        public void SetElementStiffness(ReadOnlySpan<double> relativeStiffness)
        {
            if (relativeStiffness.Length != _grid.ActiveElementCount)
                throw new ArgumentException("Relative stiffness length must equal the number of active voxels.", nameof(relativeStiffness));
            for (int e = 0; e < relativeStiffness.Length; e++)
            {
                double s = relativeStiffness[e];
                if (!double.IsFinite(s) || s <= 0.0)
                    throw new ArgumentOutOfRangeException(nameof(relativeStiffness), $"Relative stiffness of voxel {e} must be finite and > 0 (got {s}).");
                _elementScale[e] = s;
            }
            Setup();
        }

        /// <summary>
        /// Solves K u = f (f in N, build frame, 3 per node; u in mm). Supported DOFs are zero; loads on them go straight into
        /// the reactions. <paramref name="initialGuess"/> warm-starts the iteration.
        /// </summary>
        public VoxelSolveResult Solve(double[] force, double[]? initialGuess = null, double? tolerance = null)
        {
            ArgumentNullException.ThrowIfNull(force);
            int n = _grid.DofCount;
            if (force.Length != n) throw new ArgumentException("Force vector length must equal 3 × node count.", nameof(force));
            if (initialGuess != null && initialGuess.Length != n) throw new ArgumentException("Initial guess length must equal 3 × node count.", nameof(initialGuess));
            double tol = tolerance ?? _options.Tolerance;
            if (!(tol > 0.0) || !double.IsFinite(tol)) throw new ArgumentOutOfRangeException(nameof(tolerance), "Tolerance must be finite and > 0.");
            for (int i = 0; i < n; i++)
                if (!double.IsFinite(force[i])) throw new ArgumentException($"Force vector entry {i} is not finite.", nameof(force));
            if (initialGuess != null)
                for (int i = 0; i < n; i++)
                    if (!double.IsFinite(initialGuess[i])) throw new ArgumentException($"Initial guess entry {i} is not finite.", nameof(initialGuess));

            var sw = Stopwatch.StartNew();
            bool[] fixedDofs = _levels[0].Fixed;
            double invE0 = 1.0 / _element.ReferenceModulusMPa;
            var b = new double[n];
            var x = new double[n];
            ForRange(n, (lo, hi) =>
            {
                for (int i = lo; i < hi; i++)
                {
                    b[i] = fixedDofs[i] ? 0.0 : force[i] * invE0;
                    x[i] = fixedDofs[i] || initialGuess == null ? 0.0 : initialGuess[i];
                }
            });

            double bNorm = Math.Sqrt(Dot(b, b));
            int iterations = 0, restarts = 0;
            double relRes = 0.0;
            if (bNorm > 0.0)
            {
                (int totalIslands, int loadedIslands, int islandVoxels) = DetectFloatingIslands(_grid, fixedDofs, force);
                if (loadedIslands > 0)
                {
                    string islandMsg = Inv(
                        $"[SOLVER] Floating unsupported island detected: {loadedIslands} loaded disconnected voxel component(s) ")
                        + Inv($"({totalIslands} unsupported component(s) total, {islandVoxels:N0} voxel(s)) have no displacement support ")
                        + Inv($"(coarse Cholesky dropped {DroppedPivots} singular pivot(s)). ")
                        + "Attach every loaded/active component to a Fixed/Pinned/Sliding support.";
                    _options.Log?.Invoke("[TOPOPT] " + islandMsg);
                    throw new VoxelSolverException(islandMsg, 0, 1.0, DroppedPivots);
                }
                (iterations, restarts, relRes) = Fcg(b, x, bNorm, tol);
            }
            else
                Array.Clear(x);

            // Reactions R = K u − f on supported DOFs (unmasked operator), equilibrium ‖ΣF + ΣR‖ / scale.
            ApplyFine(x, _tmp, masked: false);
            double e0 = _element.ReferenceModulusMPa;
            var applied = new double[3];
            var absApplied = new double[3];
            var reaction = new double[3];
            double compliance = 0.0;
            for (int i = 0; i < n; i++)
            {
                int d = i % 3;
                applied[d] += force[i];
                absApplied[d] += Math.Abs(force[i]);
                if (fixedDofs[i]) reaction[d] += e0 * _tmp[i] - force[i];
                compliance += force[i] * x[i];
            }
            double absNorm = Norm3(absApplied);
            double scale = Math.Max(Norm3(applied), Math.Max(absNorm * 1e-3, 1e-300));
            double eqErr = absNorm == 0.0 ? 0.0
                : Norm3(new[] { applied[0] + reaction[0], applied[1] + reaction[1], applied[2] + reaction[2] }) / scale;
            if (!double.IsFinite(eqErr) || !double.IsFinite(compliance))
                throw new VoxelSolverException("[SOLVER] Voxel solve produced non-finite displacements (NaN/Inf).", iterations, relRes, DroppedPivots);
            if (eqErr > _options.EquilibriumTolerance)
            {
                (int totalIslands, _, int islandVoxels) = DetectFloatingIslands(_grid, fixedDofs, force);
                string islandHint = totalIslands > 0
                    ? Inv($" Detected {totalIslands} floating unsupported island(s) ({islandVoxels:N0} voxel(s)) and {DroppedPivots} dropped coarse pivot(s).")
                    : (DroppedPivots > 0 ? Inv($" Coarse Cholesky dropped {DroppedPivots} singular pivot(s) (possible under-constrained rigid-body mode).") : "");
                throw new VoxelSolverException(
                    Inv($"[SOLVER] Voxel solve fails the equilibrium gate: |ΣF + ΣR| / scale = {eqErr:G3} > {_options.EquilibriumTolerance:G3} (relative residual {relRes:G3} after {iterations} iterations).{islandHint}"),
                    iterations, relRes, DroppedPivots);
            }

            sw.Stop();
            _options.Log?.Invoke(Inv($"[TOPOPT] Voxel FCG+MG: {iterations} iterations, rel. residual {relRes:G3}, restarts {restarts}, dropped pivots {DroppedPivots}, {sw.Elapsed.TotalSeconds:F2} s, equilibrium {eqErr:G2}."));
            return new VoxelSolveResult(x, iterations, relRes, restarts, compliance, applied, reaction, eqErr, sw.Elapsed.TotalSeconds, DroppedPivots);
        }

        /// <summary>y = K u (N, unmasked; includes the reaction rows of supported DOFs).</summary>
        public void ApplyStiffness(double[] u, double[] y)
        {
            ArgumentNullException.ThrowIfNull(u);
            ArgumentNullException.ThrowIfNull(y);
            if (u.Length != _grid.DofCount || y.Length != _grid.DofCount)
                throw new ArgumentException("Vector lengths must equal 3 × node count.");
            ApplyFine(u, y, masked: false);
            double e0 = _element.ReferenceModulusMPa;
            for (int i = 0; i < y.Length; i++) y[i] *= e0;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Flexible CG (Notay FCG(1)) in double precision
        // ------------------------------------------------------------------------------------------------------------

        private (int Iterations, int Restarts, double RelRes) Fcg(double[] b, double[] x, double bNorm, double tol)
        {
            int n = b.Length;
            double[] r = _r, z = _z, p = _p, q = _q;
            ResourceGuardMonitor? guard = _options.ResourceGuard ?? ResourceGuardScope.Current;

            ApplyFine(x, q, masked: true);
            ForRange(n, (lo, hi) => { for (int i = lo; i < hi; i++) r[i] = b[i] - q[i]; });
            double relRes = Math.Sqrt(Dot(r, r)) / bNorm;
            if (relRes <= tol) return (0, 0, relRes);

            int restarts = 0;
            double pqPrev = 0.0;
            bool restart = true;
            for (int it = 1; it <= _options.MaxCgIterations; it++)
            {
                _options.CancellationToken.ThrowIfCancellationRequested();
                guard?.ThrowIfTripped();
                if (guard != null && it % 20 == 0)
                {
                    guard.ThrowIfWallTimeExceeded();
                    guard.ThrowIfRamExceeded();
                }

                Precondition(r, z);
                double rz = Dot(r, z);
                if (!(rz > 0.0))
                {
                    // The float32 V-cycle lost positivity on this residual: take a block-Jacobi step and restart.
                    BlockJacobiFine(r, z);
                    restart = true;
                    restarts++;
                }

                if (restart)
                {
                    Array.Copy(z, p, n);
                }
                else
                {
                    double beta = -Dot(z, q) / pqPrev;
                    ForRange(n, (lo, hi) => { for (int i = lo; i < hi; i++) p[i] = z[i] + beta * p[i]; });
                }

                ApplyFine(p, q, masked: true);
                double pq = Dot(p, q);
                if (!(pq > 0.0) && !restart)
                {
                    restarts++;
                    Array.Copy(z, p, n);
                    ApplyFine(p, q, masked: true);
                    pq = Dot(p, q);
                }
                if (!(pq > 0.0))
                {
                    (int totalIslands, _, int islandVoxels) = DetectFloatingIslands(_grid, _levels[0].Fixed, null);
                    string detail = totalIslands > 0
                        ? Inv($" Floating unsupported island detected: {totalIslands} disconnected component(s) ({islandVoxels:N0} voxel(s)) have no displacement support (dropped pivots: {DroppedPivots}).")
                        : Inv($" Coarse Cholesky dropped {DroppedPivots} singular pivot(s).");
                    throw new VoxelSolverException(
                        Inv($"[SOLVER] Voxel FCG breakdown at iteration {it}: pᵀKp = {pq:G3} <= 0. The stiffness matrix is not positive definite on the free DOFs (under-constrained part, disconnected voxels or NaN densities).{detail}"),
                        it, relRes, DroppedPivots);
                }

                double alpha = Dot(p, r) / pq;
                ForRange(n, (lo, hi) =>
                {
                    for (int i = lo; i < hi; i++)
                    {
                        x[i] += alpha * p[i];
                        r[i] -= alpha * q[i];
                    }
                });
                pqPrev = pq;
                restart = false;

                relRes = Math.Sqrt(Dot(r, r)) / bNorm;
                if (!double.IsFinite(relRes))
                    throw new VoxelSolverException(Inv($"[SOLVER] Voxel FCG produced a non-finite residual at iteration {it}."), it, relRes);
                if (it % 25 == 0)
                    _options.Log?.Invoke(Inv($"[TOPOPT] FCG iteration {it}: relative residual {relRes:G3}"));

                if (relRes <= tol)
                {
                    // Confirm with the true residual (recurrence drift); otherwise continue from it with a restart.
                    ApplyFine(x, _tmp, masked: true);
                    ForRange(n, (lo, hi) => { for (int i = lo; i < hi; i++) r[i] = b[i] - _tmp[i]; });
                    double trueRes = Math.Sqrt(Dot(r, r)) / bNorm;
                    if (trueRes <= tol * 1.5)
                        return (it, restarts, trueRes);
                    restart = true;
                    restarts++;
                    relRes = trueRes;
                }
            }

            (int islands, _, int islandVox) = DetectFloatingIslands(_grid, _levels[0].Fixed, null);
            string extraDiag = islands > 0
                ? Inv($" Floating unsupported island detected: {islands} disconnected component(s) ({islandVox:N0} voxel(s)) have no support; coarse Cholesky dropped {DroppedPivots} singular pivot(s).")
                : (DroppedPivots > 0 ? Inv($" Coarse Cholesky dropped {DroppedPivots} singular pivot(s) (check for under-constrained rigid-body modes or loose voxels).") : "");
            throw new VoxelSolverException(
                Inv($"[SOLVER] Voxel multigrid FCG did not converge: relative residual {relRes:G3} > tolerance {tol:G3} after {_options.MaxCgIterations} iterations ")
                + Inv($"({_grid.ActiveElementCount:N0} voxels, {_levels.Count} levels).{extraDiag} No fallback solver is used; check supports and loose voxels, or raise MaxCgIterations."),
                _options.MaxCgIterations, relRes, DroppedPivots);
        }

        private static (int TotalIslands, int LoadedIslands, int IslandVoxels) DetectFloatingIslands(VoxelGrid grid, bool[] fixedDofs, double[]? force)
        {
            int nNodes = grid.NodeCount;
            if (nNodes == 0) return (0, 0, 0);
            var parent = new int[nNodes];
            for (int i = 0; i < nNodes; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            int[] en = grid.ElementNodes;
            int nElem = grid.ActiveElementCount;
            for (int e = 0; e < nElem; e++)
            {
                int r0 = Find(en[8 * e]);
                for (int c = 1; c < 8; c++)
                {
                    int rc = Find(en[8 * e + c]);
                    if (rc != r0) parent[rc] = r0;
                }
            }

            var hasSupport = new bool[nNodes];
            var hasLoad = new bool[nNodes];
            for (int nd = 0; nd < nNodes; nd++)
            {
                int root = Find(nd);
                if (fixedDofs[3 * nd] || fixedDofs[3 * nd + 1] || fixedDofs[3 * nd + 2])
                    hasSupport[root] = true;
                if (force != null && (force[3 * nd] != 0.0 || force[3 * nd + 1] != 0.0 || force[3 * nd + 2] != 0.0))
                    hasLoad[root] = true;
            }

            var voxelCount = new Dictionary<int, int>();
            for (int e = 0; e < nElem; e++)
            {
                int root = Find(en[8 * e]);
                if (!hasSupport[root])
                    voxelCount[root] = voxelCount.GetValueOrDefault(root) + 1;
            }

            int totalIslands = voxelCount.Count;
            int loadedIslands = 0;
            int islandVoxels = 0;
            foreach (var kv in voxelCount)
            {
                islandVoxels += kv.Value;
                if (hasLoad[kv.Key]) loadedIslands++;
            }
            return (totalIslands, loadedIslands, islandVoxels);
        }

        /// <summary>z = M⁻¹ r: one float32 V-cycle (input and output masked).</summary>
        private void Precondition(double[] r, double[] z)
        {
            MgLevel fine = _levels[0];
            float[] bf = fine.B;
            ForRange(r.Length, (lo, hi) => { for (int i = lo; i < hi; i++) bf[i] = (float)r[i]; });
            VCycle(0);
            float[] xf = fine.X;
            ForRange(r.Length, (lo, hi) => { for (int i = lo; i < hi; i++) z[i] = xf[i]; });
        }

        private void BlockJacobiFine(double[] r, double[] z)
        {
            MgLevel fine = _levels[0];
            float[] dinv = fine.DiagInv;
            ForRange(fine.NodeCount, (lo, hi) =>
            {
                for (int nd = lo; nd < hi; nd++)
                {
                    int o = 3 * nd, m = 9 * nd;
                    double r0 = r[o], r1 = r[o + 1], r2 = r[o + 2];
                    z[o] = dinv[m] * r0 + dinv[m + 1] * r1 + dinv[m + 2] * r2;
                    z[o + 1] = dinv[m + 3] * r0 + dinv[m + 4] * r1 + dinv[m + 5] * r2;
                    z[o + 2] = dinv[m + 6] * r0 + dinv[m + 7] * r1 + dinv[m + 8] * r2;
                }
            });
        }

        // ------------------------------------------------------------------------------------------------------------
        // V-cycle (float32)
        // ------------------------------------------------------------------------------------------------------------

        private void VCycle(int l)
        {
            MgLevel lv = _levels[l];
            if (l == _levels.Count - 1)
            {
                _coarse!.Solve(lv.B, lv.X);
                return;
            }

            Array.Clear(lv.X);
            Chebyshev(lv, xIsZero: true);

            // r = b − A x, restrict to the coarse right-hand side
            ApplyLevel(lv, lv.X, lv.T);
            float[] b = lv.B, t = lv.T, res = lv.R;
            ForRange(lv.Dofs, (lo, hi) => { for (int i = lo; i < hi; i++) res[i] = b[i] - t[i]; });
            MgLevel coarse = _levels[l + 1];
            Restrict(coarse, res, coarse.B);

            VCycle(l + 1);

            Prolongate(lv, coarse.X, lv.X);
            Chebyshev(lv, xIsZero: false);
        }

        /// <summary>4th-kind Chebyshev smoother (Lottes) with 3 × 3 block Jacobi on level <paramref name="lv"/>: X ← S(X, B).</summary>
        private void Chebyshev(MgLevel lv, bool xIsZero)
        {
            int n = lv.Dofs;
            float[] x = lv.X, b = lv.B, r = lv.R, d = lv.D, t = lv.T;
            float rho = lv.Rho;
            if (xIsZero)
            {
                Array.Copy(b, r, n);
            }
            else
            {
                ApplyLevel(lv, x, t);
                ForRange(n, (lo, hi) => { for (int i = lo; i < hi; i++) r[i] = b[i] - t[i]; });
            }

            float c0 = 4f / (3f * rho);
            BlockJacobi(lv, r, d, c0, 0f);
            int k = _options.ChebyshevDegree;
            for (int i = 1; i < k; i++)
            {
                ForRange(n, (lo, hi) => { for (int j = lo; j < hi; j++) x[j] += d[j]; });
                ApplyLevel(lv, d, t);
                ForRange(n, (lo, hi) => { for (int j = lo; j < hi; j++) r[j] -= t[j]; });
                float a = (2f * i - 1f) / (2f * i + 3f);
                float c = (8f * i + 4f) / ((2f * i + 3f) * rho);
                BlockJacobi(lv, r, d, c, a);
            }
            ForRange(n, (lo, hi) => { for (int j = lo; j < hi; j++) x[j] += d[j]; });
        }

        /// <summary>d ← a·d + c·D⁻¹ r (block Jacobi; supported DOFs stay zero).</summary>
        private void BlockJacobi(MgLevel lv, float[] r, float[] d, float c, float a)
        {
            float[] dinv = lv.DiagInv;
            ForRange(lv.NodeCount, (lo, hi) => Kernels.BlockJacobi(dinv, r, d, c, a, lo, hi));
        }

        /// <summary>Restriction b_c = Pᵀ r_f (gather over the 3 × 3 × 3 fine neighbourhood of every coarse node).</summary>
        private void Restrict(MgLevel coarse, float[] rf, float[] bc)
        {
            int[] children = coarse.FineChildren;
            bool[] cfixed = coarse.Fixed;
            ForRange(coarse.NodeCount, (lo, hi) => Kernels.Restrict(children, cfixed, rf, bc, lo, hi));
        }

        /// <summary>x_f += P x_c (trilinear; supported fine DOFs are not changed).</summary>
        private void Prolongate(MgLevel fine, float[] xc, float[] xf)
        {
            int[] parents = fine.CoarseParents;
            int[] dense = fine.Nodes.NodeDense;
            int fnx = fine.Nx + 1, fny = fine.Ny + 1;
            bool[] ffixed = fine.Fixed;
            ForRange(fine.NodeCount, (lo, hi) => Kernels.Prolongate(parents, dense, fnx, fny, ffixed, xc, xf, lo, hi));
        }

        // ------------------------------------------------------------------------------------------------------------
        // Operators (load-balanced element products + two-colour z-slab scatter)
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Fine-level double operator y = Σ s_e K₀ x (normalized, E₀ = 1). Masked: supported DOFs read and write 0.</summary>
        private void ApplyFine(double[] x, double[] y, bool masked)
        {
            MgLevel lv = _levels[0];
            double[] k0 = _element.K0;
            double[] scale = _elementScale;
            bool[]? fixedDofs = masked ? lv.Fixed : null;
            int[] en = lv.ElemNodes;
            bool[] hasFixed = lv.ElemHasFixed;
            double[] ye = _fineElementOut;
            Array.Clear(y);
            RunBatches(lv,
                (lo, hi, off) => Kernels.ElementProducts(k0, scale, fixedDofs, en, hasFixed, x, ye, lo, hi, off),
                (from, to, off) => Kernels.Scatter(en, ye, y, from, to, off));
            if (masked)
                ForRange(y.Length, (lo, hi) => Kernels.ZeroFixed(lv.Fixed, y, lo, hi));
        }

        /// <summary>Single-precision level operator y = A x (masked).</summary>
        private void ApplyLevel(MgLevel lv, float[] x, float[] y)
        {
            int[] en = lv.ElemNodes;
            float[] ye = lv.ElementOut;
            Array.Clear(y);
            if (lv.Scale != null)
            {
                float[] k0 = _element.K0Single, scale = lv.Scale;
                bool[] fixedDofs = lv.Fixed, hasFixed = lv.ElemHasFixed;
                RunBatches(lv,
                    (lo, hi, off) => Kernels.ElementProducts(k0, scale, fixedDofs, en, hasFixed, x, ye, lo, hi, off),
                    (from, to, off) => Kernels.Scatter(en, ye, y, from, to, off));
            }
            else
            {
                float[] elemK = lv.ElemK!;
                RunBatches(lv,
                    (lo, hi, off) => Kernels.ElementProducts(elemK, en, x, ye, lo, hi, off),
                    (from, to, off) => Kernels.Scatter(en, ye, y, from, to, off));
            }
            ForRange(y.Length, (lo, hi) => Kernels.ZeroFixed(lv.Fixed, y, lo, hi));
        }

        /// <summary>
        /// Batches of same-colour z-slabs: (1) element products of the batch in load-balanced chunks into the batch buffer,
        /// (2) scatter of the batch's slabs, one slab per task. Slabs of one colour share no node, colours run even → odd,
        /// so every node receives its contributions in the same order for every thread count.
        /// </summary>
        private void RunBatches(MgLevel lv, Action<int, int, int> product, Action<int, int, int> scatter)
        {
            foreach (OpBatch batch in lv.Batches)
            {
                int nc = batch.ChunkLo.Length;
                if (nc == 1 || _parallel.MaxDegreeOfParallelism == 1)
                    for (int c = 0; c < nc; c++) product(batch.ChunkLo[c], batch.ChunkHi[c], batch.ChunkOff[c]);
                else
                    Parallel.For(0, nc, _parallel, c => product(batch.ChunkLo[c], batch.ChunkHi[c], batch.ChunkOff[c]));

                int ns = batch.SlabLo.Length;
                if (ns == 1 || _parallel.MaxDegreeOfParallelism == 1 || batch.Elements < 4 * ElementBlock)
                    for (int s = 0; s < ns; s++) scatter(batch.SlabLo[s], batch.SlabHi[s], batch.SlabOff[s]);
                else
                    Parallel.For(0, ns, _parallel, s => scatter(batch.SlabLo[s], batch.SlabHi[s], batch.SlabOff[s]));
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Numeric setup
        // ------------------------------------------------------------------------------------------------------------

        private void Setup()
        {
            var sw = Stopwatch.StartNew();
            MgLevel fine = _levels[0];
            fine.Scale ??= new float[fine.ElemCount];
            for (int e = 0; e < fine.ElemCount; e++) fine.Scale[e] = (float)_elementScale[e];

            for (int l = 1; l < _levels.Count; l++)
                BuildGalerkin(_levels[l - 1], _levels[l], l == 1);

            for (int l = 0; l < _levels.Count - 1; l++)
            {
                BuildBlockDiagonal(_levels[l]);
                _levels[l].Rho = (float)(EstimateLambdaMax(_levels[l]) * _options.LambdaSafetyFactor);
            }

            _coarse = CoarseCholesky.Factor(_levels[^1], _options.PivotDropTolerance, _parallel);
            SetupSeconds = sw.Elapsed.TotalSeconds;
            _options.Log?.Invoke(Inv($"[TOPOPT] Multigrid setup: {_levels.Count} levels, nodes {string.Join(" > ", _levels.Select(l => l.NodeCount))}, ")
                + Inv($"{_coarse.Dropped} coarse pivots dropped, {SetupSeconds:F2} s."));
        }

        /// <summary>Exact Galerkin coarse element matrices K_c = Σᵢ Pᵢᵀ Kᵢ Pᵢ (level 1: Σᵢ Eᵢ Mᵢ for unmasked children).</summary>
        private void BuildGalerkin(MgLevel fine, MgLevel coarse, bool fromFinest)
        {
            coarse.ElemK ??= new float[576 * coarse.ElemCount];
            float[] ck = coarse.ElemK;
            double[] k0 = _element.K0;
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, coarse.ElemCount, 256), _parallel, range =>
            {
                var acc = new double[576];
                var child = new double[576];
                var t = new double[576];
                for (int ce = range.Item1; ce < range.Item2; ce++)
                {
                    Array.Clear(acc);
                    for (int c = 0; c < 8; c++)
                    {
                        int fe = coarse.Children[8 * ce + c];
                        if (fe < 0) continue;
                        if (fromFinest)
                        {
                            double s = _elementScale[fe];
                            if (!fine.ElemHasFixed[fe])
                            {
                                double[] m = _childMatrices[c];
                                for (int i = 0; i < 576; i++) acc[i] += s * m[i];
                                continue;
                            }
                            for (int i = 0; i < 576; i++) child[i] = s * k0[i];
                            MaskElement(child, fine, fe);
                        }
                        else
                        {
                            float[] fk = fine.ElemK!;
                            int o = 576 * fe;
                            for (int i = 0; i < 576; i++) child[i] = fk[o + i];
                        }
                        AddGalerkinChild(child, c, acc, t);
                    }
                    int co = 576 * ce;
                    for (int i = 0; i < 24; i++)
                        for (int j = 0; j < 24; j++)
                            ck[co + 24 * i + j] = (float)(0.5 * (acc[24 * i + j] + acc[24 * j + i]));
                }
            });

            // DOFs without stiffness on this level (all fine DOFs below them supported) are treated as supported.
            var diag = new double[coarse.Dofs];
            for (int e = 0; e < coarse.ElemCount; e++)
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * coarse.ElemNodes[8 * e + c];
                    for (int d = 0; d < 3; d++)
                        diag[g + d] += ck[576 * e + 25 * (3 * c + d)];
                }
            for (int i = 0; i < coarse.Dofs; i++)
                coarse.Fixed[i] = !(diag[i] > 0.0);
        }

        private static void MaskElement(double[] k, MgLevel lv, int e)
        {
            for (int c = 0; c < 8; c++)
            {
                int g = 3 * lv.ElemNodes[8 * e + c];
                for (int d = 0; d < 3; d++)
                {
                    if (!lv.Fixed[g + d]) continue;
                    int a = 3 * c + d;
                    for (int j = 0; j < 24; j++)
                    {
                        k[24 * a + j] = 0.0;
                        k[24 * j + a] = 0.0;
                    }
                }
            }
        }

        private void BuildBlockDiagonal(MgLevel lv)
        {
            var diag = new double[9 * lv.NodeCount];
            bool fine = lv.Scale != null;
            double[] k0 = _element.K0;
            for (int color = 0; color < 2; color++)
            {
                int slabs = (lv.Nz - color + 1) / 2;
                int col = color;
                Parallel.For(0, slabs, _parallel, s =>
                {
                    int k = 2 * s + col;
                    for (int e = lv.SlabStart[k]; e < lv.SlabStart[k + 1]; e++)
                    {
                        double se = fine ? _elementScale[e] : 1.0;
                        for (int c = 0; c < 8; c++)
                        {
                            int nd = lv.ElemNodes[8 * e + c];
                            for (int a = 0; a < 3; a++)
                                for (int b = 0; b < 3; b++)
                                {
                                    int idx = 24 * (3 * c + a) + 3 * c + b;
                                    double v = fine ? se * k0[idx] : lv.ElemK![576 * e + idx];
                                    diag[9 * nd + 3 * a + b] += v;
                                }
                        }
                    }
                });
            }

            ForRange(lv.NodeCount, (lo, hi) =>
            {
                Span<double> m = stackalloc double[9];
                for (int nd = lo; nd < hi; nd++)
                {
                    for (int i = 0; i < 9; i++) m[i] = diag[9 * nd + i];
                    for (int a = 0; a < 3; a++)
                    {
                        if (!lv.Fixed[3 * nd + a]) continue;
                        for (int b = 0; b < 3; b++) { m[3 * a + b] = 0.0; m[3 * b + a] = 0.0; }
                        m[4 * a] = 1.0;
                    }
                    double det = m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
                    int o = 9 * nd;
                    if (!(Math.Abs(det) > 1e-300) || !double.IsFinite(det))
                    {
                        // Degenerate block (should not happen for SPD element matrices): point Jacobi.
                        for (int i = 0; i < 9; i++) lv.DiagInv[o + i] = 0f;
                        for (int a = 0; a < 3; a++)
                            lv.DiagInv[o + 4 * a] = m[4 * a] > 0.0 ? (float)(1.0 / m[4 * a]) : 0f;
                    }
                    else
                    {
                        double id = 1.0 / det;
                        lv.DiagInv[o] = (float)((m[4] * m[8] - m[5] * m[7]) * id);
                        lv.DiagInv[o + 1] = (float)((m[2] * m[7] - m[1] * m[8]) * id);
                        lv.DiagInv[o + 2] = (float)((m[1] * m[5] - m[2] * m[4]) * id);
                        lv.DiagInv[o + 3] = (float)((m[5] * m[6] - m[3] * m[8]) * id);
                        lv.DiagInv[o + 4] = (float)((m[0] * m[8] - m[2] * m[6]) * id);
                        lv.DiagInv[o + 5] = (float)((m[2] * m[3] - m[0] * m[5]) * id);
                        lv.DiagInv[o + 6] = (float)((m[3] * m[7] - m[4] * m[6]) * id);
                        lv.DiagInv[o + 7] = (float)((m[1] * m[6] - m[0] * m[7]) * id);
                        lv.DiagInv[o + 8] = (float)((m[0] * m[4] - m[1] * m[3]) * id);
                    }
                    for (int a = 0; a < 3; a++)
                    {
                        if (!lv.Fixed[3 * nd + a]) continue;
                        for (int b = 0; b < 3; b++) { lv.DiagInv[o + 3 * a + b] = 0f; lv.DiagInv[o + 3 * b + a] = 0f; }
                    }
                }
            });
        }

        /// <summary>λ_max(D⁻¹A) by power iteration from a deterministic start vector.</summary>
        private double EstimateLambdaMax(MgLevel lv)
        {
            int n = lv.Dofs;
            float[] v = lv.X, w = lv.T, tmp = lv.D;
            for (int i = 0; i < n; i++)
            {
                uint hsh = (uint)i * 2654435761u;
                hsh ^= hsh >> 15;
                v[i] = lv.Fixed[i] ? 0f : 0.5f + (hsh >> 8) / 16777216f;
            }
            double vNorm = Math.Sqrt(Dot(v, v));
            if (vNorm == 0.0) return 1.0;
            double lambda = 1.0;
            for (int it = 0; it < Math.Max(1, _options.PowerIterations); it++)
            {
                ApplyLevel(lv, v, w);
                BlockJacobi(lv, w, tmp, 1f, 0f);
                double wNorm = Math.Sqrt(Dot(tmp, tmp));
                if (!(wNorm > 0.0) || !double.IsFinite(wNorm)) break;
                lambda = wNorm / vNorm;
                float inv = (float)(1.0 / wNorm);
                ForRange(n, (lo, hi) => { for (int i = lo; i < hi; i++) v[i] = tmp[i] * inv; });
                vNorm = 1.0;
            }
            if (!double.IsFinite(lambda) || lambda <= 0.0)
                throw new VoxelSolverException("[SOLVER] Multigrid smoother setup failed: non-finite spectral radius estimate.", 0, double.NaN);
            return lambda;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Galerkin child transfer (trilinear P_c per child position c)
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Weights W_c[n, m] of parent node m at the n-th node of child c.</summary>
        private static readonly double[][] ChildWeights = BuildChildWeights();

        private static double[][] BuildChildWeights()
        {
            var w = new double[8][];
            for (int c = 0; c < 8; c++)
            {
                w[c] = new double[64];
                int ca = c & 1, cb = (c >> 1) & 1, cc = (c >> 2) & 1;
                for (int n = 0; n < 8; n++)
                {
                    double tx = (ca + (n & 1)) * 0.5, ty = (cb + ((n >> 1) & 1)) * 0.5, tz = (cc + ((n >> 2) & 1)) * 0.5;
                    for (int m = 0; m < 8; m++)
                    {
                        double wx = (m & 1) == 1 ? tx : 1.0 - tx;
                        double wy = ((m >> 1) & 1) == 1 ? ty : 1.0 - ty;
                        double wz = ((m >> 2) & 1) == 1 ? tz : 1.0 - tz;
                        w[c][8 * n + m] = wx * wy * wz;
                    }
                }
            }
            return w;
        }

        private static double[] GalerkinChild(double[] k, int c)
        {
            var acc = new double[576];
            AddGalerkinChild(k, c, acc, new double[576]);
            return acc;
        }

        /// <summary>acc += P_cᵀ K P_c using the sparsity of the trilinear weights (27 non-zeros of 64).</summary>
        private static void AddGalerkinChild(double[] k, int c, double[] acc, double[] t)
        {
            double[] w = ChildWeights[c];
            Array.Clear(t);
            // t = P_cᵀ K (rows: coarse DOFs, columns: fine DOFs)
            for (int n = 0; n < 8; n++)
                for (int m = 0; m < 8; m++)
                {
                    double wt = w[8 * n + m];
                    if (wt == 0.0) continue;
                    for (int d = 0; d < 3; d++)
                    {
                        int tr = 24 * (3 * m + d), kr = 24 * (3 * n + d);
                        for (int j = 0; j < 24; j++) t[tr + j] += wt * k[kr + j];
                    }
                }
            // acc += t P_c
            for (int n = 0; n < 8; n++)
                for (int m = 0; m < 8; m++)
                {
                    double wt = w[8 * n + m];
                    if (wt == 0.0) continue;
                    for (int i = 0; i < 24; i++)
                    {
                        int row = 24 * i;
                        for (int d = 0; d < 3; d++)
                            acc[row + 3 * m + d] += wt * t[row + 3 * n + d];
                    }
                }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Deterministic parallel helpers
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Element-wise independent work in fixed chunks (results do not depend on the partitioning).</summary>
        private void ForRange(int n, Action<int, int> body)
        {
            if (n <= VectorBlock || _parallel.MaxDegreeOfParallelism == 1)
            {
                body(0, n);
                return;
            }
            int chunks = (n + VectorBlock - 1) / VectorBlock;
            Parallel.For(0, chunks, _parallel, ch =>
            {
                int lo = ch * VectorBlock;
                body(lo, Math.Min(n, lo + VectorBlock));
            });
        }

        /// <summary>Fixed-block dot product: blocks of 1024 entries summed in index order, blocks summed sequentially.</summary>
        private double Dot(double[] a, double[] b)
        {
            int n = a.Length;
            int blocks = (n + ReductionBlock - 1) / ReductionBlock;
            if (_partials.Length < blocks) _partials = new double[blocks];
            double[] part = _partials;
            if (blocks <= 8 || _parallel.MaxDegreeOfParallelism == 1)
                for (int blk = 0; blk < blocks; blk++) part[blk] = Kernels.BlockDot(a, b, blk * ReductionBlock, Math.Min(n, (blk + 1) * ReductionBlock));
            else
                Parallel.For(0, blocks, _parallel, blk => part[blk] = Kernels.BlockDot(a, b, blk * ReductionBlock, Math.Min(n, (blk + 1) * ReductionBlock)));
            double sum = 0.0;
            for (int blk = 0; blk < blocks; blk++) sum += part[blk];
            return sum;
        }

        private double Dot(float[] a, float[] b)
        {
            int n = a.Length;
            int blocks = (n + ReductionBlock - 1) / ReductionBlock;
            if (_partials.Length < blocks) _partials = new double[blocks];
            double[] part = _partials;
            if (blocks <= 8 || _parallel.MaxDegreeOfParallelism == 1)
                for (int blk = 0; blk < blocks; blk++) part[blk] = Kernels.BlockDot(a, b, blk * ReductionBlock, Math.Min(n, (blk + 1) * ReductionBlock));
            else
                Parallel.For(0, blocks, _parallel, blk => part[blk] = Kernels.BlockDot(a, b, blk * ReductionBlock, Math.Min(n, (blk + 1) * ReductionBlock)));
            double sum = 0.0;
            for (int blk = 0; blk < blocks; blk++) sum += part[blk];
            return sum;
        }

        private static double Norm3(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------------------------------------------------
        // Level data
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>Same-colour z-slabs processed together: product chunks (lo, hi, buffer offset) and slabs (lo, hi, offset).</summary>
        private sealed class OpBatch
        {
            public int[] ChunkLo = Array.Empty<int>(), ChunkHi = Array.Empty<int>(), ChunkOff = Array.Empty<int>();
            public int[] SlabLo = Array.Empty<int>(), SlabHi = Array.Empty<int>(), SlabOff = Array.Empty<int>();
            public int Elements;
        }

        private sealed class MgLevel
        {
            public int Nx, Ny, Nz;
            public NodeLookup Nodes = null!;
            public int[] ElemNodes = Array.Empty<int>();
            public int[] SlabStart = Array.Empty<int>();
            public int[] Children = Array.Empty<int>();      // coarse levels: 8 fine elements per element (−1 = none)
            public int[] CoarseParents = Array.Empty<int>(); // levels with a coarser level: 8 coarse nodes per node (−1 = unused)
            public int[] FineChildren = Array.Empty<int>();  // coarse levels: 27 fine nodes per node (−1 = none)
            public bool[] ElemHasFixed = Array.Empty<bool>();
            public float[]? Scale;
            public float[]? ElemK;
            public bool[] Fixed = Array.Empty<bool>();
            public float[] DiagInv = Array.Empty<float>();
            public float Rho = 1f;
            public float[] B = Array.Empty<float>(), X = Array.Empty<float>(), R = Array.Empty<float>(), D = Array.Empty<float>(), T = Array.Empty<float>();
            public float[] ElementOut = Array.Empty<float>();
            public List<OpBatch> Batches = new();
            public int MaxBatch;
            public int ElemCount;

            public int NodeCount => Nodes.Count;

            public int Dofs => 3 * NodeCount;

            public static MgLevel FromGrid(VoxelGrid grid, bool[] fixedDofs)
            {
                var lv = new MgLevel
                {
                    Nx = grid.Nx, Ny = grid.Ny, Nz = grid.Nz,
                    Nodes = grid.Nodes,
                    ElemNodes = grid.ElementNodes,
                    SlabStart = grid.SlabStart,
                    ElemCount = grid.ActiveElementCount,
                    Fixed = (bool[])fixedDofs.Clone()
                };
                lv.ElemHasFixed = new bool[lv.ElemCount];
                for (int e = 0; e < lv.ElemCount; e++)
                    for (int c = 0; c < 8 && !lv.ElemHasFixed[e]; c++)
                    {
                        int g = 3 * lv.ElemNodes[8 * e + c];
                        lv.ElemHasFixed[e] = lv.Fixed[g] || lv.Fixed[g + 1] || lv.Fixed[g + 2];
                    }
                lv.Finish();
                return lv;
            }

            /// <summary>Geometric coarsening by 2: a coarse voxel exists when any of its 8 children exists.</summary>
            public static MgLevel Coarsen(MgLevel fine, ParallelOptions parallel)
            {
                int cnx = (fine.Nx + 1) / 2, cny = (fine.Ny + 1) / 2, cnz = (fine.Nz + 1) / 2;
                int fnx = fine.Nx, fny = fine.Ny;
                int fnnx = fine.Nx + 1, fnny = fine.Ny + 1;
                var denseToCoarse = new int[checked(cnx * cny * cnz)];
                Array.Fill(denseToCoarse, -1);
                var fineDense = new int[fine.ElemCount];
                int[] fNodeDense = fine.Nodes.NodeDense;
                for (int e = 0; e < fine.ElemCount; e++)
                {
                    int n0 = fNodeDense[fine.ElemNodes[8 * e]]; // corner (0,0,0)
                    int i = n0 % fnnx, j = n0 / fnnx % fnny, k = n0 / (fnnx * fnny);
                    fineDense[e] = i + fnx * (j + fny * k);
                    denseToCoarse[(i >> 1) + cnx * ((j >> 1) + cny * (k >> 1))] = 0;
                }
                var coarseList = new List<int>();
                for (int p = 0; p < denseToCoarse.Length; p++)
                {
                    if (denseToCoarse[p] < 0) continue;
                    denseToCoarse[p] = coarseList.Count;
                    coarseList.Add(p);
                }
                int[] coarseDense = coarseList.ToArray();
                int ne = coarseDense.Length;
                var lv = new MgLevel { Nx = cnx, Ny = cny, Nz = cnz, ElemCount = ne };
                lv.Children = new int[8 * ne];
                Array.Fill(lv.Children, -1);
                for (int e = 0; e < fine.ElemCount; e++)
                {
                    int fd = fineDense[e];
                    int i = fd % fnx, j = fd / fnx % fny, k = fd / (fnx * fny);
                    int ce = denseToCoarse[(i >> 1) + cnx * ((j >> 1) + cny * (k >> 1))];
                    lv.Children[8 * ce + (i & 1) + 2 * (j & 1) + 4 * (k & 1)] = e;
                }

                lv.SlabStart = new int[cnz + 1];
                int idx = 0;
                for (int k = 0; k < cnz; k++)
                {
                    lv.SlabStart[k] = idx;
                    while (idx < ne && coarseDense[idx] / (cnx * cny) == k) idx++;
                }
                lv.SlabStart[cnz] = ne;

                lv.Nodes = NodeLookup.Build(cnx, cny, cnz, coarseDense, out int[] elemNodes);
                lv.ElemNodes = elemNodes;
                lv.Fixed = new bool[3 * lv.NodeCount];

                // Transfer lists. Prolongation: fine node (i, j, k) interpolates from coarse nodes (i>>1 + a, ...) with
                // a ∈ {0} (even i) or {0, 1} (odd i); slot a + 2b + 4c. Restriction: the 27 fine nodes (2I + di, ...).
                NodeLookup cn = lv.Nodes, fnodes = fine.Nodes;
                var parents = new int[8 * fine.NodeCount];
                Parallel.For(0, (fine.NodeCount + 4095) / 4096, parallel, ch =>
                {
                    int lo = ch * 4096, hi = Math.Min(fine.NodeCount, lo + 4096);
                    for (int fnode = lo; fnode < hi; fnode++)
                    {
                        int d = fNodeDense[fnode];
                        int fi = d % fnnx, fj = d / fnnx % fnny, fk = d / (fnnx * fnny);
                        for (int slot = 0; slot < 8; slot++)
                        {
                            int a = slot & 1, b = (slot >> 1) & 1, c = (slot >> 2) & 1;
                            bool used = (a == 0 || (fi & 1) == 1) && (b == 0 || (fj & 1) == 1) && (c == 0 || (fk & 1) == 1);
                            parents[8 * fnode + slot] = used ? cn.Find((fi >> 1) + a, (fj >> 1) + b, (fk >> 1) + c) : -1;
                        }
                    }
                });
                fine.CoarseParents = parents;

                var children = new int[27 * lv.NodeCount];
                int cnnx = cnx + 1, cnny = cny + 1;
                Parallel.For(0, (lv.NodeCount + 4095) / 4096, parallel, ch =>
                {
                    int lo = ch * 4096, hi = Math.Min(lv.NodeCount, lo + 4096);
                    for (int c = lo; c < hi; c++)
                    {
                        int d = cn.NodeDense[c];
                        int ci = d % cnnx, cj = d / cnnx % cnny, ck = d / (cnnx * cnny);
                        int slot = 0;
                        for (int dk = -1; dk <= 1; dk++)
                            for (int dj = -1; dj <= 1; dj++)
                                for (int di = -1; di <= 1; di++)
                                    children[27 * c + slot++] = fnodes.Find(2 * ci + di, 2 * cj + dj, 2 * ck + dk);
                    }
                });
                lv.FineChildren = children;

                lv.Finish();
                return lv;
            }

            private void Finish()
            {
                int n = Dofs;
                DiagInv = new float[9 * NodeCount];
                B = new float[n]; X = new float[n]; R = new float[n]; D = new float[n]; T = new float[n];
                BuildBatches();
                ElementOut = new float[24 * MaxBatch];
            }

            private void BuildBatches()
            {
                Batches.Clear();
                MaxBatch = 0;
                for (int color = 0; color < 2; color++)
                {
                    var cLo = new List<int>(); var cHi = new List<int>(); var cOff = new List<int>();
                    var sLo = new List<int>(); var sHi = new List<int>(); var sOff = new List<int>();
                    int count = 0;
                    void Flush()
                    {
                        if (count == 0) return;
                        Batches.Add(new OpBatch
                        {
                            ChunkLo = cLo.ToArray(), ChunkHi = cHi.ToArray(), ChunkOff = cOff.ToArray(),
                            SlabLo = sLo.ToArray(), SlabHi = sHi.ToArray(), SlabOff = sOff.ToArray(),
                            Elements = count
                        });
                        MaxBatch = Math.Max(MaxBatch, count);
                        cLo.Clear(); cHi.Clear(); cOff.Clear(); sLo.Clear(); sHi.Clear(); sOff.Clear();
                        count = 0;
                    }
                    for (int k = color; k < Nz; k += 2)
                    {
                        int lo = SlabStart[k], hi = SlabStart[k + 1], n = hi - lo;
                        if (n == 0) continue;
                        if (count > 0 && count + n > BatchElements) Flush();
                        sLo.Add(lo); sHi.Add(hi); sOff.Add(count);
                        for (int c = lo; c < hi; c += ElementBlock)
                        {
                            cLo.Add(c); cHi.Add(Math.Min(hi, c + ElementBlock)); cOff.Add(count + (c - lo));
                        }
                        count += n;
                    }
                    Flush();
                }
            }
        }

        /// <summary>Dense Cholesky of the coarsest level after diagonal scaling, with pivot drop.</summary>
        private sealed class CoarseCholesky
        {
            private readonly int _n;
            private readonly double[] _l;
            private readonly double[] _scale;
            private readonly bool[] _dropped;
            private readonly double[] _y;

            private CoarseCholesky(int n, double[] l, double[] scale, bool[] dropped, int singularDropped)
            {
                _n = n; _l = l; _scale = scale; _dropped = dropped;
                _y = new double[n];
                Dropped = singularDropped;
            }

            /// <summary>Number of non-fixed coarse DOFs whose Cholesky pivot was dropped (&lt; pivotDrop or non-positive/non-finite).</summary>
            public int Dropped { get; }

            public static CoarseCholesky Factor(MgLevel lv, double pivotDrop, ParallelOptions parallel)
            {
                int n = lv.Dofs;
                var a = new double[(long)n * n];
                for (int e = 0; e < lv.ElemCount; e++)
                    for (int ci = 0; ci < 8; ci++)
                    {
                        int gi = 3 * lv.ElemNodes[8 * e + ci];
                        for (int cj = 0; cj < 8; cj++)
                        {
                            int gj = 3 * lv.ElemNodes[8 * e + cj];
                            for (int di = 0; di < 3; di++)
                                for (int dj = 0; dj < 3; dj++)
                                    a[(long)(gi + di) * n + gj + dj] += lv.ElemK![576 * e + 24 * (3 * ci + di) + 3 * cj + dj];
                        }
                    }

                var scale = new double[n];
                var dropped = new bool[n];
                int singularDropped = 0;
                for (int i = 0; i < n; i++)
                {
                    double d = a[(long)i * n + i];
                    if (lv.Fixed[i])
                    {
                        scale[i] = 0.0;
                        dropped[i] = true;
                    }
                    else if (!(d > 0.0) || !double.IsFinite(d))
                    {
                        scale[i] = 0.0;
                        dropped[i] = true;
                        singularDropped++;
                    }
                    else
                    {
                        scale[i] = 1.0 / Math.Sqrt(d);
                    }
                }
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                        a[(long)i * n + j] *= scale[i] * scale[j];

                // Left-looking Cholesky (row-major lower triangle); rows below the pivot in parallel (deterministic).
                double[] l = a;
                for (int j = 0; j < n; j++)
                {
                    long rj = (long)j * n;
                    double d = l[rj + j];
                    if (!dropped[j])
                        for (int k = 0; k < j; k++) d -= l[rj + k] * l[rj + k];
                    if (dropped[j] || !(d >= pivotDrop) || !double.IsFinite(d))
                    {
                        if (!dropped[j] && !lv.Fixed[j]) singularDropped++;
                        dropped[j] = true;
                        for (int k = 0; k <= j; k++) l[rj + k] = 0.0;
                        for (int i = j + 1; i < n; i++) l[(long)i * n + j] = 0.0;
                        continue;
                    }
                    double ljj = Math.Sqrt(d);
                    l[rj + j] = ljj;
                    int jj = j;
                    void Row(int i)
                    {
                        long ri = (long)i * n;
                        double s = l[ri + jj];
                        for (int k = 0; k < jj; k++) s -= l[ri + k] * l[rj + k];
                        l[ri + jj] = s / ljj;
                    }
                    if ((long)(n - j - 1) * j < 200_000 || parallel.MaxDegreeOfParallelism == 1)
                        for (int i = j + 1; i < n; i++) Row(i);
                    else
                        Parallel.For(j + 1, n, parallel, Row);
                }
                return new CoarseCholesky(n, l, scale, dropped, singularDropped);
            }

            public void Solve(float[] b, float[] x)
            {
                int n = _n;
                double[] y = _y;
                // L y = S b (row-oriented)
                for (int i = 0; i < n; i++)
                {
                    if (_dropped[i]) { y[i] = 0.0; continue; }
                    long ri = (long)i * n;
                    double s = b[i] * _scale[i];
                    for (int k = 0; k < i; k++) s -= _l[ri + k] * y[k];
                    y[i] = s / _l[ri + i];
                }
                // Lᵀ x = y (column-oriented, so L is read row by row)
                for (int i = n - 1; i >= 0; i--)
                {
                    if (_dropped[i]) { y[i] = 0.0; continue; }
                    long ri = (long)i * n;
                    double xi = y[i] / _l[ri + i];
                    y[i] = xi;
                    for (int k = 0; k < i; k++) y[k] -= _l[ri + k] * xi;
                }
                for (int i = 0; i < n; i++) x[i] = (float)(y[i] * _scale[i]);
            }
        }
    }

    /// <summary>
    /// Hot loops of the voxel solver. Vector lanes are independent (column-wise y += K[:, j] x_j, no FMA contraction), so
    /// the result is identical for every SIMD width and thread count.
    /// </summary>
    internal static class Kernels
    {
        /// <summary>Fine-level element forces ye = s_e K₀ x_e (double) for elements [lo, hi) at buffer offset <paramref name="off"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void ElementProducts(double[] k0, double[] scale, bool[]? fixedDofs, int[] en, bool[] hasFixedArr, double[] x, double[] ye, int lo, int hi, int off)
        {
            Span<double> xe = stackalloc double[24];
            ReadOnlySpan<Vector256<double>> kv = MemoryMarshal.Cast<double, Vector256<double>>(k0);
            Span<Vector256<double>> yv = MemoryMarshal.Cast<double, Vector256<double>>(ye.AsSpan());
            for (int e = lo; e < hi; e++)
            {
                int nb = 8 * e;
                double se = scale[e];
                bool hasFixed = fixedDofs != null && hasFixedArr[e];
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * en[nb + c];
                    if (hasFixed)
                    {
                        for (int d = 0; d < 3; d++)
                            xe[3 * c + d] = fixedDofs![g + d] ? 0.0 : x[g + d] * se;
                    }
                    else
                    {
                        xe[3 * c] = x[g] * se;
                        xe[3 * c + 1] = x[g + 1] * se;
                        xe[3 * c + 2] = x[g + 2] * se;
                    }
                }
                Vector256<double> y0 = Vector256<double>.Zero, y1 = y0, y2 = y0, y3 = y0, y4 = y0, y5 = y0;
                for (int j = 0; j < 24; j++)
                {
                    Vector256<double> xj = Vector256.Create(xe[j]);
                    int o = 6 * j;
                    y0 += kv[o] * xj; y1 += kv[o + 1] * xj; y2 += kv[o + 2] * xj;
                    y3 += kv[o + 3] * xj; y4 += kv[o + 4] * xj; y5 += kv[o + 5] * xj;
                }
                int v = 6 * (off + e - lo);
                yv[v] = y0; yv[v + 1] = y1; yv[v + 2] = y2; yv[v + 3] = y3; yv[v + 4] = y4; yv[v + 5] = y5;
            }
        }

        /// <summary>Fine-level element forces (float) with masked supported DOFs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void ElementProducts(float[] k0, float[] scale, bool[] fixedDofs, int[] en, bool[] hasFixedArr, float[] x, float[] ye, int lo, int hi, int off)
        {
            Span<float> xe = stackalloc float[24];
            ReadOnlySpan<Vector256<float>> kv = MemoryMarshal.Cast<float, Vector256<float>>(k0);
            Span<Vector256<float>> yv = MemoryMarshal.Cast<float, Vector256<float>>(ye.AsSpan());
            for (int e = lo; e < hi; e++)
            {
                int nb = 8 * e;
                float se = scale[e];
                bool hasFixed = hasFixedArr[e];
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * en[nb + c];
                    if (hasFixed)
                    {
                        for (int d = 0; d < 3; d++)
                            xe[3 * c + d] = fixedDofs[g + d] ? 0f : x[g + d] * se;
                    }
                    else
                    {
                        xe[3 * c] = x[g] * se;
                        xe[3 * c + 1] = x[g + 1] * se;
                        xe[3 * c + 2] = x[g + 2] * se;
                    }
                }
                Vector256<float> y0 = Vector256<float>.Zero, y1 = y0, y2 = y0;
                for (int j = 0; j < 24; j++)
                {
                    Vector256<float> xj = Vector256.Create(xe[j]);
                    int o = 3 * j;
                    y0 += kv[o] * xj; y1 += kv[o + 1] * xj; y2 += kv[o + 2] * xj;
                }
                int v = 3 * (off + e - lo);
                yv[v] = y0; yv[v + 1] = y1; yv[v + 2] = y2;
            }
        }

        /// <summary>Coarse-level element forces (float) with one stored Galerkin matrix per element.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void ElementProducts(float[] elemK, int[] en, float[] x, float[] ye, int lo, int hi, int off)
        {
            Span<float> xe = stackalloc float[24];
            Span<Vector256<float>> yv = MemoryMarshal.Cast<float, Vector256<float>>(ye.AsSpan());
            ReadOnlySpan<Vector256<float>> all = MemoryMarshal.Cast<float, Vector256<float>>(elemK.AsSpan());
            for (int e = lo; e < hi; e++)
            {
                int nb = 8 * e;
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * en[nb + c];
                    xe[3 * c] = x[g];
                    xe[3 * c + 1] = x[g + 1];
                    xe[3 * c + 2] = x[g + 2];
                }
                ReadOnlySpan<Vector256<float>> kv = all.Slice(72 * e, 72);
                Vector256<float> y0 = Vector256<float>.Zero, y1 = y0, y2 = y0;
                for (int j = 0; j < 24; j++)
                {
                    Vector256<float> xj = Vector256.Create(xe[j]);
                    int o = 3 * j;
                    y0 += kv[o] * xj; y1 += kv[o + 1] * xj; y2 += kv[o + 2] * xj;
                }
                int v = 3 * (off + e - lo);
                yv[v] = y0; yv[v + 1] = y1; yv[v + 2] = y2;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void Scatter(int[] en, double[] ye, double[] y, int from, int to, int off)
        {
            for (int e = from; e < to; e++)
            {
                int nb = 8 * e, o = 24 * (off + e - from);
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * en[nb + c];
                    y[g] += ye[o + 3 * c];
                    y[g + 1] += ye[o + 3 * c + 1];
                    y[g + 2] += ye[o + 3 * c + 2];
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void Scatter(int[] en, float[] ye, float[] y, int from, int to, int off)
        {
            for (int e = from; e < to; e++)
            {
                int nb = 8 * e, o = 24 * (off + e - from);
                for (int c = 0; c < 8; c++)
                {
                    int g = 3 * en[nb + c];
                    y[g] += ye[o + 3 * c];
                    y[g + 1] += ye[o + 3 * c + 1];
                    y[g + 2] += ye[o + 3 * c + 2];
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void ZeroFixed(bool[] fixedDofs, double[] y, int lo, int hi)
        {
            for (int i = lo; i < hi; i++) if (fixedDofs[i]) y[i] = 0.0;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void ZeroFixed(bool[] fixedDofs, float[] y, int lo, int hi)
        {
            for (int i = lo; i < hi; i++) if (fixedDofs[i]) y[i] = 0f;
        }

        /// <summary>d ← a·d + c·D⁻¹ r for nodes [lo, hi).</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void BlockJacobi(float[] dinv, float[] r, float[] d, float c, float a, int lo, int hi)
        {
            for (int nd = lo; nd < hi; nd++)
            {
                int o = 3 * nd, m = 9 * nd;
                float r0 = r[o], r1 = r[o + 1], r2 = r[o + 2];
                float z0 = dinv[m] * r0 + dinv[m + 1] * r1 + dinv[m + 2] * r2;
                float z1 = dinv[m + 3] * r0 + dinv[m + 4] * r1 + dinv[m + 5] * r2;
                float z2 = dinv[m + 6] * r0 + dinv[m + 7] * r1 + dinv[m + 8] * r2;
                d[o] = a * d[o] + c * z0;
                d[o + 1] = a * d[o + 1] + c * z1;
                d[o + 2] = a * d[o + 2] + c * z2;
            }
        }

        /// <summary>b_c = Pᵀ r_f for coarse nodes [lo, hi) from the 27 fine neighbours (weights Π (d = 0 ? 1 : ½)).</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void Restrict(int[] children, bool[] cfixed, float[] rf, float[] bc, int lo, int hi)
        {
            for (int cn = lo; cn < hi; cn++)
            {
                float s0 = 0f, s1 = 0f, s2 = 0f;
                int slot = 27 * cn;
                for (int dk = 0; dk < 3; dk++)
                {
                    float wk = dk == 1 ? 1f : 0.5f;
                    for (int dj = 0; dj < 3; dj++)
                    {
                        float wj = wk * (dj == 1 ? 1f : 0.5f);
                        for (int di = 0; di < 3; di++, slot++)
                        {
                            int f = children[slot];
                            if (f < 0) continue;
                            float w = wj * (di == 1 ? 1f : 0.5f);
                            s0 += w * rf[3 * f];
                            s1 += w * rf[3 * f + 1];
                            s2 += w * rf[3 * f + 2];
                        }
                    }
                }
                bc[3 * cn] = cfixed[3 * cn] ? 0f : s0;
                bc[3 * cn + 1] = cfixed[3 * cn + 1] ? 0f : s1;
                bc[3 * cn + 2] = cfixed[3 * cn + 2] ? 0f : s2;
            }
        }

        /// <summary>x_f += P x_c for fine nodes [lo, hi) (weight ½ per odd index direction).</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void Prolongate(int[] parents, int[] fineDense, int fnnx, int fnny, bool[] ffixed, float[] xc, float[] xf, int lo, int hi)
        {
            for (int fnode = lo; fnode < hi; fnode++)
            {
                int d = fineDense[fnode];
                int fi = d % fnnx, fj = d / fnnx % fnny, fk = d / (fnnx * fnny);
                float w = ((fi & 1) == 1 ? 0.5f : 1f) * ((fj & 1) == 1 ? 0.5f : 1f) * ((fk & 1) == 1 ? 0.5f : 1f);
                float s0 = 0f, s1 = 0f, s2 = 0f;
                int p = 8 * fnode;
                for (int slot = 0; slot < 8; slot++)
                {
                    int c = parents[p + slot];
                    if (c < 0) continue;
                    s0 += xc[3 * c];
                    s1 += xc[3 * c + 1];
                    s2 += xc[3 * c + 2];
                }
                int o = 3 * fnode;
                if (!ffixed[o]) xf[o] += w * s0;
                if (!ffixed[o + 1]) xf[o + 1] += w * s1;
                if (!ffixed[o + 2]) xf[o + 2] += w * s2;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static double BlockDot(double[] a, double[] b, int lo, int hi)
        {
            double s = 0.0;
            for (int i = lo; i < hi; i++) s += a[i] * b[i];
            return s;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static double BlockDot(float[] a, float[] b, int lo, int hi)
        {
            double s = 0.0;
            for (int i = lo; i < hi; i++) s += (double)a[i] * b[i];
            return s;
        }
    }

    /// <summary>
    /// Static analysis of all load cases on one voxel design: SIMP stiffness per voxel, one multigrid hierarchy per distinct
    /// support set, design-dependent self-weight.
    /// </summary>
    public static class VoxelStaticAnalysis
    {
        /// <summary>Relative stiffness E(ξ)/E₀ per active voxel (NonDesign voxels are solid).</summary>
        public static double[] RelativeStiffness(VoxelGrid grid, ReadOnlySpan<double> density, SimpMaterialLaw law)
        {
            ArgumentNullException.ThrowIfNull(grid);
            if (!density.IsEmpty && density.Length != grid.ActiveElementCount)
                throw new ArgumentException("Density length must equal the number of active voxels.", nameof(density));
            var s = new double[grid.ActiveElementCount];
            for (int a = 0; a < s.Length; a++)
            {
                double xi = density.IsEmpty || grid.ActiveNonDesign[a] ? 1.0 : density[a];
                s[a] = law.RelativeStiffness(xi);
            }
            return s;
        }

        /// <summary>Solves every load case for the density field <paramref name="density"/> (<c>empty</c> = solid).</summary>
        public static IReadOnlyList<VoxelSolveResult> Solve(
            VoxelGrid grid,
            IncompatibleVoxelElement element,
            IReadOnlyList<VoxelLoadCase> loadCases,
            ReadOnlySpan<double> density,
            SimpMaterialLaw law,
            MultigridSolverOptions? options = null,
            IReadOnlyList<double[]?>? initialGuesses = null)
        {
            ArgumentNullException.ThrowIfNull(loadCases);
            double[] s = RelativeStiffness(grid, density, law);
            double[]? xi = null;
            if (!density.IsEmpty)
            {
                xi = density.ToArray();
                for (int a = 0; a < xi.Length; a++)
                    if (grid.ActiveNonDesign[a]) xi[a] = 1.0;
            }
            var results = new VoxelSolveResult[loadCases.Count];
            var solvers = new List<(bool[] Fixed, MatrixFreeMultigridSolver Solver)>();
            for (int k = 0; k < loadCases.Count; k++)
            {
                VoxelLoadCase lc = loadCases[k];
                MatrixFreeMultigridSolver? solver = solvers.FirstOrDefault(p => p.Fixed.AsSpan().SequenceEqual(lc.FixedDofs)).Solver;
                if (solver == null)
                {
                    solver = new MatrixFreeMultigridSolver(grid, element, lc.FixedDofs, s, options);
                    solvers.Add((lc.FixedDofs, solver));
                }
                double[] f = lc.AssembleLoad(grid, xi);
                results[k] = solver.Solve(f, initialGuesses != null && k < initialGuesses.Count ? initialGuesses[k] : null);
            }
            return results;
        }
    }
}
