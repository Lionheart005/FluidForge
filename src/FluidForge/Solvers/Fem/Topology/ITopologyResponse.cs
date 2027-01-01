using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>Which printed design a response is evaluated on (WP 7.5-FEM.2 C.2 step 5).</summary>
    public enum TopologyDesignField
    {
        /// <summary>Nominal design ξ (η = 0.5): material, export, acceptance.</summary>
        Nominal,

        /// <summary>
        /// Design used for the mechanics: the eroded design ξ^E (η_E = 0.75) once the projection is active
        /// (robust minimum thickness), otherwise the nominal design.
        /// </summary>
        Mechanics
    }

    /// <summary>
    /// A requirement or objective of the grower (WP 7.5-FEM.2 C.1): it supplies a scalar value r(ξ) and its derivative
    /// dr/dξ with respect to the <b>printed</b> density ξ of every active voxel. The optimizer knows nothing else about it,
    /// so new responses (eigenfrequency, thermal compliance, …) need no optimizer change. Responses that depend on the
    /// displacements use <see cref="TopologyMechanics"/>, which also solves adjoint systems Kλ = −∂r/∂u.
    /// </summary>
    public interface ITopologyResponse
    {
        /// <summary>Unique name (used in metric keys, e.g. <c>TopoOpt_Utilization_&lt;Name&gt;</c>).</summary>
        string Name { get; }

        /// <summary>Design field the response is evaluated on.</summary>
        TopologyDesignField Field { get; }

        /// <summary>True when the response needs the static solution of the load cases.</summary>
        bool NeedsMechanics { get; }

        /// <summary>
        /// Returns r(ξ) and, when <paramref name="sensitivity"/> is not empty, <b>adds</b> dr/dξ_e to it
        /// (length = active voxel count).
        /// </summary>
        double Evaluate(TopologyResponseContext context, Span<double> sensitivity);
    }

    /// <summary>Everything a response may read for one evaluation.</summary>
    public sealed class TopologyResponseContext
    {
        public TopologyResponseContext(VoxelGrid grid, PrintedDensityField density, TopologyMechanics? mechanics, TopologyFilterChain? chain = null)
        {
            Grid = grid ?? throw new ArgumentNullException(nameof(grid));
            Density = density ?? throw new ArgumentNullException(nameof(density));
            Mechanics = mechanics;
            Chain = chain;
        }

        public VoxelGrid Grid { get; }

        /// <summary>The printed density field of <see cref="ITopologyResponse.Field"/>.</summary>
        public PrintedDensityField Density { get; }

        /// <summary>Static solution on <see cref="PrintedDensityField.Physical"/> (null for purely geometric responses).</summary>
        public TopologyMechanics? Mechanics { get; }

        /// <summary>The filter chain that produced <see cref="Density"/> (NonDesign support bookkeeping).</summary>
        public TopologyFilterChain? Chain { get; }

        /// <summary>Voxel volume h³ in mm³.</summary>
        public double VoxelVolumeMm3 => Grid.VoxelSizeMm * Grid.VoxelSizeMm * Grid.VoxelSizeMm;

        public TopologyMechanics RequireMechanics(string response)
            => Mechanics ?? throw new InvalidOperationException($"Response '{response}' needs the static solution, but none was computed.");
    }

    /// <summary>
    /// Static solution of all load cases on one physical density field ξ (SIMP stiffness E(ξ), design-dependent self-weight),
    /// with the building blocks of the adjoint sensitivities (WP 7.5-FEM.2 C.5):
    /// dr/dξ_e = ∂r/∂ξ_e + λᵀ(∂K/∂ξ_e u − ∂f/∂ξ_e), Kλ = −∂r/∂u.
    /// </summary>
    public sealed class TopologyMechanics
    {
        private readonly MatrixFreeMultigridSolver[] _solverPerCase;
        private readonly double[] _stiffnessDerivative;
        private readonly ParallelOptions _parallel;
        private readonly double _tolerance;

        internal TopologyMechanics(
            VoxelGrid grid, IncompatibleVoxelElement element, SimpMaterialLaw law, IReadOnlyList<VoxelLoadCase> loadCases,
            double[] density, double[][] force, VoxelSolveResult[] results, MatrixFreeMultigridSolver[] solverPerCase,
            double tolerance, ParallelOptions parallel)
        {
            Grid = grid;
            Element = element;
            Law = law;
            LoadCases = loadCases;
            Density = density;
            Force = force;
            Results = results;
            _solverPerCase = solverPerCase;
            _tolerance = tolerance;
            _parallel = parallel;
            _stiffnessDerivative = new double[density.Length];
            for (int a = 0; a < density.Length; a++)
                _stiffnessDerivative[a] = grid.ActiveNonDesign[a] ? 0.0 : law.RelativeStiffnessDerivative(density[a]);
        }

        public VoxelGrid Grid { get; }

        public IncompatibleVoxelElement Element { get; }

        public SimpMaterialLaw Law { get; }

        public IReadOnlyList<VoxelLoadCase> LoadCases { get; }

        /// <summary>Physical density ξ per active voxel (NonDesign = 1).</summary>
        public double[] Density { get; }

        /// <summary>Full load vector f_l = f_surface + f_gravity(ξ) per load case (N, build frame).</summary>
        public double[][] Force { get; }

        public VoxelSolveResult[] Results { get; }

        /// <summary>Extra linear solves of this evaluation (adjoints).</summary>
        public int AdjointSolves { get; private set; }

        /// <summary>Solves K λ = <paramref name="rhs"/> with the stiffness of load case <paramref name="loadCase"/>.</summary>
        public double[] Solve(int loadCase, double[] rhs, double[]? initialGuess = null)
        {
            VoxelSolveResult r = _solverPerCase[loadCase].Solve(rhs, initialGuess, _tolerance);
            AdjointSolves++;
            return r.Displacement;
        }

        /// <summary>sens_e += scale · ∂(aᵀK b)/∂ξ_e = scale · E₀ E'(ξ_e) a_eᵀ K₀ b_e (free voxels only).</summary>
        public void AddStiffnessTerm(double[] a, double[] b, double scale, Span<double> sensitivity)
        {
            ArgumentNullException.ThrowIfNull(a);
            ArgumentNullException.ThrowIfNull(b);
            int n = Density.Length;
            if (sensitivity.Length != n) throw new ArgumentException("Sensitivity length must equal the number of active voxels.", nameof(sensitivity));
            var tmp = new double[n];
            double[] k0 = Element.K0;
            int[] en = Grid.ElementNodes;
            double e0 = Element.ReferenceModulusMPa;
            Parallel.For(0, (n + 1023) / 1024, _parallel, blk =>
            {
                Span<double> ua = stackalloc double[24];
                Span<double> ub = stackalloc double[24];
                int lo = blk * 1024, hi = Math.Min(n, lo + 1024);
                for (int e = lo; e < hi; e++)
                {
                    double d = _stiffnessDerivative[e];
                    if (d == 0.0) continue;
                    for (int c = 0; c < 8; c++)
                    {
                        int node = en[8 * e + c];
                        for (int q = 0; q < 3; q++) { ua[3 * c + q] = a[3 * node + q]; ub[3 * c + q] = b[3 * node + q]; }
                    }
                    double s = 0.0;
                    for (int i = 0; i < 24; i++)
                    {
                        double row = 0.0;
                        int off = 24 * i;
                        for (int j = 0; j < 24; j++) row += k0[off + j] * ub[j];
                        s += ua[i] * row;
                    }
                    tmp[e] = scale * e0 * d * s;
                }
            });
            for (int e = 0; e < n; e++) sensitivity[e] += tmp[e];
        }

        /// <summary>sens_e += scale · aᵀ ∂f_l/∂ξ_e (self-weight ρ g h³ / 8 per corner node; free voxels only).</summary>
        public void AddLoadTerm(int loadCase, double[] a, double scale, Span<double> sensitivity)
        {
            ArgumentNullException.ThrowIfNull(a);
            VoxelLoadCase lc = LoadCases[loadCase];
            if (!lc.HasSelfWeight) return;
            double h = Grid.VoxelSizeMm;
            double m8 = lc.DensityTonnePerMm3 * h * h * h / 8.0;
            double gx = lc.GravityBuildMmS2[0] * m8, gy = lc.GravityBuildMmS2[1] * m8, gz = lc.GravityBuildMmS2[2] * m8;
            int[] en = Grid.ElementNodes;
            for (int e = 0; e < Density.Length; e++)
            {
                if (Grid.ActiveNonDesign[e]) continue;
                double s = 0.0;
                for (int c = 0; c < 8; c++)
                {
                    int node = en[8 * e + c];
                    s += a[3 * node] * gx + a[3 * node + 1] * gy + a[3 * node + 2] * gz;
                }
                sensitivity[e] += scale * s;
            }
        }
    }

    /// <summary>
    /// Builds and caches the multigrid solvers of the grower (one per distinct support set) and evaluates
    /// <see cref="TopologyMechanics"/> for a physical density field, warm-starting every load case from the previous
    /// solution of the same field kind.
    /// </summary>
    public sealed class TopologyMechanicsEvaluator
    {
        private readonly VoxelGrid _grid;
        private readonly IncompatibleVoxelElement _element;
        private readonly IReadOnlyList<VoxelLoadCase> _loadCases;
        private readonly MultigridSolverOptions _solverOptions;
        private readonly ParallelOptions _parallel;
        private readonly List<(bool[] Fixed, MatrixFreeMultigridSolver Solver)> _solvers = new();
        private readonly MatrixFreeMultigridSolver[] _perCase;
        private readonly Dictionary<string, double[][]> _warm = new(StringComparer.Ordinal);

        public TopologyMechanicsEvaluator(VoxelGrid grid, IncompatibleVoxelElement element, IReadOnlyList<VoxelLoadCase> loadCases, MultigridSolverOptions? solverOptions = null)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _element = element ?? throw new ArgumentNullException(nameof(element));
            _loadCases = loadCases ?? throw new ArgumentNullException(nameof(loadCases));
            if (loadCases.Count == 0) throw new ArgumentException("At least one load case is required.", nameof(loadCases));
            _solverOptions = solverOptions ?? new MultigridSolverOptions();
            _parallel = new ParallelOptions { MaxDegreeOfParallelism = _solverOptions.EffectiveThreads };
            _perCase = new MatrixFreeMultigridSolver[loadCases.Count];
            var ones = new double[grid.ActiveElementCount];
            Array.Fill(ones, 1.0);
            for (int k = 0; k < loadCases.Count; k++)
            {
                MatrixFreeMultigridSolver? s = _solvers.FirstOrDefault(p => p.Fixed.AsSpan().SequenceEqual(loadCases[k].FixedDofs)).Solver;
                if (s == null)
                {
                    s = new MatrixFreeMultigridSolver(grid, element, loadCases[k].FixedDofs, ones, _solverOptions);
                    _solvers.Add((loadCases[k].FixedDofs, s));
                }
                _perCase[k] = s;
            }
        }

        public IReadOnlyList<VoxelLoadCase> LoadCases => _loadCases;

        /// <summary>Total FCG iterations of all solves so far.</summary>
        public long TotalIterations { get; private set; }

        /// <summary>Number of linear solves so far.</summary>
        public int TotalSolves { get; private set; }

        /// <summary>Maximum number of singular coarse pivots dropped across all setups so far.</summary>
        public int MaxDroppedPivots { get; private set; }

        /// <summary>Number of singular coarse pivots dropped in the most recent setup.</summary>
        public int LastDroppedPivots { get; private set; }

        /// <summary>
        /// Solves every load case for the physical density <paramref name="density"/>. <paramref name="warmKey"/> selects the
        /// warm-start slot (e.g. "nominal", "eroded"); null = cold start.
        /// </summary>
        public TopologyMechanics Evaluate(double[] density, SimpMaterialLaw law, double tolerance, string? warmKey)
        {
            ArgumentNullException.ThrowIfNull(density);
            if (density.Length != _grid.ActiveElementCount) throw new ArgumentException("Density length must equal the number of active voxels.", nameof(density));
            var stiffness = new double[density.Length];
            for (int a = 0; a < density.Length; a++)
                stiffness[a] = law.RelativeStiffness(_grid.ActiveNonDesign[a] ? 1.0 : density[a]);
            int lastDropped = 0;
            foreach ((_, MatrixFreeMultigridSolver solver) in _solvers)
            {
                solver.SetElementStiffness(stiffness);
                lastDropped = Math.Max(lastDropped, solver.DroppedPivots);
            }
            LastDroppedPivots = lastDropped;
            MaxDroppedPivots = Math.Max(MaxDroppedPivots, lastDropped);

            double[][]? warm = null;
            if (warmKey != null && !_warm.TryGetValue(warmKey, out warm))
            {
                warm = new double[_loadCases.Count][];
                _warm[warmKey] = warm;
            }

            var force = new double[_loadCases.Count][];
            var results = new VoxelSolveResult[_loadCases.Count];
            for (int k = 0; k < _loadCases.Count; k++)
            {
                force[k] = _loadCases[k].AssembleLoad(_grid, density);
                results[k] = _perCase[k].Solve(force[k], warm?[k], tolerance);
                if (warm != null) warm[k] = results[k].Displacement;
                TotalIterations += results[k].Iterations;
                TotalSolves++;
            }
            return new TopologyMechanics(_grid, _element, law, _loadCases, density, force, results, _perCase, tolerance, _parallel);
        }
    }
}
