using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>One requirement r_j ≤ r̄_j of the grower with its robust scaling κ_j.</summary>
    public sealed class GrowerRequirement
    {
        internal GrowerRequirement(ITopologyResponse response, GrowerRequirementKind? kind, string loadCase, double limit, bool internalLimit)
        {
            Response = response;
            Kind = kind;
            LoadCase = loadCase;
            Limit = limit;
            IsInternalLimit = internalLimit;
        }

        public ITopologyResponse Response { get; }

        /// <summary>Null for the internal NonDesign support requirement.</summary>
        public GrowerRequirementKind? Kind { get; }

        public string LoadCase { get; }

        /// <summary>Limit r̄_j.</summary>
        public double Limit { get; }

        /// <summary>True when the limit is the internal set screw (2.5 × solid compliance), not a user value.</summary>
        public bool IsInternalLimit { get; }

        /// <summary>κ_j = r_j(ξ^E) / r_j(ξ) (1 while the robust formulation is inactive).</summary>
        public double Kappa { get; internal set; } = 1.0;

        public string Name => Response.Name;
    }

    /// <summary>Requirement values of the final design.</summary>
    public sealed record GrowerRequirementReport(
        string Name, string LoadCase, double Limit, bool InternalLimit, double Kappa, double ValueBeforeCut, double ValueAfterCut)
    {
        /// <summary>r(ξ) / r̄ on the nominal design before the 0/1 cut.</summary>
        public double RatioBeforeCut => ValueBeforeCut / Limit;

        /// <summary>r / r̄ of the 0/1 design.</summary>
        public double RatioAfterCut => ValueAfterCut / Limit;
    }

    /// <summary>One optimization iteration (for logs and tests).</summary>
    public sealed record GrowerIteration(int Iteration, double Penalty, double Beta, bool Robust, double Objective, double MaterialFraction, double MaxConstraint, double MaxChange);

    /// <summary>Result of <see cref="NativeGrowerEngine.Run"/>.</summary>
    public sealed class NativeGrowerResult
    {
        internal NativeGrowerResult() { }

        public VoxelGrid Grid { get; internal init; } = null!;

        /// <summary>Design variables x per active voxel (NonDesign = 1).</summary>
        public double[] DesignVariables { get; internal init; } = Array.Empty<double>();

        /// <summary>Nominal printed density ξ per active voxel (NonDesign = 1): the primary result.</summary>
        public double[] PrintedDensity { get; internal init; } = Array.Empty<double>();

        /// <summary>0/1 design (cut at ξ = 0.5; NonDesign solid) per active voxel.</summary>
        public bool[] Solid { get; internal init; } = Array.Empty<bool>();

        /// <summary>Accepted: requirements hold after the 0/1 cut, one connected component, spike check passed.</summary>
        public bool Accepted { get; internal init; }

        /// <summary>Converged: final p and β reached, change and requirement errors below tolerance, accepted before the cap.</summary>
        public bool Converged { get; internal init; }

        /// <summary>The loads are so small that the minimum member size, not the limits, decides the shape.</summary>
        public bool MinimumThicknessGoverns { get; internal init; }

        /// <summary>Formulation mode used for this run (<c>"LeastMaterial"</c> or <c>"FixedVolume"</c>).</summary>
        public string FormulationMode { get; internal init; } = "LeastMaterial";

        /// <summary>Maximum number of singular coarse Cholesky pivots dropped during the run.</summary>
        public int DroppedPivots { get; internal init; }

        public int Iterations { get; internal init; }

        public GrowerDesignCheck Check { get; internal init; } = null!;

        public IReadOnlyList<GrowerRequirementReport> Requirements { get; internal init; } = Array.Empty<GrowerRequirementReport>();

        public IReadOnlyList<GrowerIteration> History { get; internal init; } = Array.Empty<GrowerIteration>();

        public GrowerDerivedSettings Settings { get; internal init; } = null!;

        /// <summary><c>TopoOpt_*</c> metrics.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; internal init; } = new Dictionary<string, double>();

        /// <summary>Status line (accepted / reason for rejection).</summary>
        public string Status { get; internal init; } = "";

        public IReadOnlyList<string> Messages { get; internal init; } = Array.Empty<string>();
    }

    /// <summary>
    /// The optimization problem of the grower for one continuation state (p, β): design variables x (per active voxel,
    /// NonDesign = 1) → printed densities (<see cref="TopologyFilterChain"/>) → static solves → objective and requirement
    /// values with exact gradients d/dx (WP 7.5-FEM.2 C.1, C.2, C.5).
    /// </summary>
    public sealed class GrowerProblem
    {
        /// <summary>Limit of the mean NonDesign support deficit.</summary>
        public const double NonDesignSupportLimit = 0.01;

        /// <summary>Node limit of the coarsest multigrid level inside the grower loop.</summary>
        public const int CoarsestMaxNodes = 128;

        private readonly GrowerConfig _config;
        private readonly TopologyMechanicsEvaluator _evaluator;
        private readonly MaterialVolumeResponse _volume;
        private readonly List<GrowerRequirement> _requirements = new();
        private readonly ComplianceResponse[] _compliance;
        private double _legacyReference = double.NaN;

        public GrowerProblem(VoxelGrid grid, IncompatibleVoxelElement element, IReadOnlyList<VoxelLoadCase> loadCases, GrowerConfig config, GrowerDerivedSettings settings)
        {
            Grid = grid ?? throw new ArgumentNullException(nameof(grid));
            Element = element ?? throw new ArgumentNullException(nameof(element));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            LoadCases = loadCases ?? throw new ArgumentNullException(nameof(loadCases));
            if (grid.FreeDesignElementCount == 0) throw new InvalidOperationException("[CONFIG] The grower has no free design voxel.");
            if (config.TargetVolumeFraction is double vf && !(vf > 0.0 && vf <= 1.0))
                throw new InvalidOperationException($"[CONFIG] TargetVolumeFraction must lie in (0, 1] (got {vf}).");
            if (!(config.ErodedEta > 0.5 && config.ErodedEta < 1.0))
                throw new InvalidOperationException("[CONFIG] ErodedEta must lie in (0.5, 1).");

            Chain = new TopologyFilterChain(grid, new TopologyFilterOptions
            {
                FilterRadiusMm = settings.FilterRadiusMm,
                EnableOverhangFilter = config.EnableOverhangFilter,
                SupportNonDesignOverhangs = config.SupportNonDesignOverhangs,
                BridgeLengthMm = settings.BridgeLengthMm,
                PaddingAnchors = GrowerDesignChecks.BoundaryConditionVoxels(grid, loadCases),
                MaxDegreeOfParallelism = config.MaxDegreeOfParallelism
            });
            // The hierarchy is re-factored in every iteration: a coarsest level of ≤ 128 nodes (instead of 500) keeps the
            // dense Cholesky factorization cheap (it dominated small grids) while staying within the C.4 bound.
            _evaluator = new TopologyMechanicsEvaluator(grid, element, loadCases, new MultigridSolverOptions
            {
                MaxDegreeOfParallelism = config.MaxDegreeOfParallelism,
                Tolerance = config.SolverTolerance,
                CoarsestMaxNodes = CoarsestMaxNodes
            });
            bool selfWeight = loadCases.Any(l => l.HasSelfWeight);
            Law = SimpMaterialLaw.Create(1.0, selfWeight);
            _volume = new MaterialVolumeResponse(config.RepulsionMu, config.PreviousPrintedDensity);
            _compliance = loadCases.Select((l, k) => new ComplianceResponse(k, "Compliance_" + SafeName(l.Name))).ToArray();
            FreeVolumeMm3 = grid.FreeDesignElementCount * Math.Pow(grid.VoxelSizeMm, 3);

            FreeIndex = Enumerable.Range(0, grid.ActiveElementCount).Where(a => !grid.ActiveNonDesign[a]).ToArray();
        }

        public VoxelGrid Grid { get; }

        public IncompatibleVoxelElement Element { get; }

        public IReadOnlyList<VoxelLoadCase> LoadCases { get; }

        public GrowerDerivedSettings Settings { get; }

        public TopologyFilterChain Chain { get; }

        public TopologyMechanicsEvaluator Mechanics => _evaluator;

        /// <summary>Active indices of the free design voxels (the MMA variables).</summary>
        public int[] FreeIndex { get; }

        public double FreeVolumeMm3 { get; }

        /// <summary>Current SIMP law (penalty p, self-weight linearization below 0.1).</summary>
        public SimpMaterialLaw Law { get; private set; }

        public double Penalty
        {
            get => Law.Penalty;
            set => Law = Law with { Penalty = value };
        }

        /// <summary>Projection sharpness (≤ 0: off).</summary>
        public double Beta { get; set; }

        /// <summary>The mechanics run on the eroded design (robust formulation active).</summary>
        public bool RobustActive => _config.RobustMinimumThickness && Beta > 0.0;

        public bool LegacyMode => _config.TargetVolumeFraction.HasValue;

        public IReadOnlyList<GrowerRequirement> Requirements => _requirements;

        public MaterialVolumeResponse VolumeResponse => _volume;

        public IReadOnlyList<ComplianceResponse> ComplianceResponses => _compliance;

        /// <summary>Solver tolerance of the loop evaluations.</summary>
        public double Tolerance { get; set; } = MultigridSolverOptions.LoopTolerance;

        /// <summary>Adds a requirement r ≤ limit.</summary>
        public GrowerRequirement AddRequirement(ITopologyResponse response, GrowerRequirementKind? kind, string loadCase, double limit, bool internalLimit = false)
        {
            ArgumentNullException.ThrowIfNull(response);
            if (!double.IsFinite(limit) || limit <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Requirement '{response.Name}' needs a finite limit > 0 (got {limit}).");
            if (_requirements.Any(r => r.Name == response.Name))
                throw new InvalidOperationException($"[CONFIG] Duplicate requirement '{response.Name}'.");
            var req = new GrowerRequirement(response, kind, loadCase, limit, internalLimit);
            _requirements.Add(req);
            return req;
        }

        /// <summary>Uniform start x = <paramref name="value"/> on free voxels, 1 on NonDesign.</summary>
        public double[] InitialDesign(double value = 0.5)
        {
            var x = new double[Grid.ActiveElementCount];
            for (int a = 0; a < x.Length; a++) x[a] = Grid.ActiveNonDesign[a] ? 1.0 : value;
            return x;
        }

        /// <summary>Printed fields for x: nominal and (robust) eroded from the same ρ̃.</summary>
        public (PrintedDensityField Nominal, PrintedDensityField MechanicsField) Fields(double[] x)
        {
            double[] rt = Chain.DensityFilter(x);
            PrintedDensityField nominal = Chain.Print(rt, Beta, 0.5);
            PrintedDensityField mech = RobustActive ? Chain.Print(rt, Beta, _config.ErodedEta) : nominal;
            return (nominal, mech);
        }

        /// <summary>Static solution for a physical density field.</summary>
        public TopologyMechanics Solve(double[] physicalDensity, string? warmKey, double? tolerance = null)
            => _evaluator.Evaluate(physicalDensity, Law, tolerance ?? Tolerance, warmKey);

        /// <summary>
        /// Value and exact gradient d r / d x (per active voxel, NonDesign entries 0) of one response through the complete chain
        /// (filter, projection, printability, bridges, self-weight) — the quantity checked against finite differences.
        /// </summary>
        public (double Value, double[] Gradient) EvaluateResponse(ITopologyResponse response, double[] x)
        {
            ArgumentNullException.ThrowIfNull(response);
            (PrintedDensityField nominal, PrintedDensityField mech) = Fields(x);
            PrintedDensityField field = response.Field == TopologyDesignField.Mechanics ? mech : nominal;
            TopologyMechanics? m = response.NeedsMechanics ? Solve(field.Physical, null) : null;
            var s = new double[x.Length];
            double v = response.Evaluate(new TopologyResponseContext(Grid, field, m, Chain), s);
            return (v, Chain.Backward(field, s));
        }

        /// <summary>One evaluation of objective and constraints (gradients w.r.t. the free variables).</summary>
        public sealed class Evaluation
        {
            public double Objective { get; init; }
            public double[] ObjectiveGradient { get; init; } = Array.Empty<double>();
            public double[] Constraints { get; init; } = Array.Empty<double>();
            public double[][] ConstraintGradients { get; init; } = Array.Empty<double[]>();
            /// <summary>Raw requirement values r_j (same order as <see cref="GrowerProblem.Requirements"/>).</summary>
            public double[] Values { get; init; } = Array.Empty<double>();
            /// <summary>r_j / (κ_j r̄_j).</summary>
            public double[] Ratios { get; init; } = Array.Empty<double>();
            public PrintedDensityField Nominal { get; init; } = null!;
            public PrintedDensityField MechanicsField { get; init; } = null!;
            public TopologyMechanics Mechanics { get; init; } = null!;
            public double MaterialFraction { get; init; }
        }

        /// <summary>
        /// Least material (default): f₀ = M(ξ) / V_free, g_j = r_j(ξ^E) / (κ_j r̄_j) − 1 (ln of the ratio when it exceeds 2).
        /// Legacy (TargetVolumeFraction): f₀ = Σ w_l c_l / c_ref, volume constraint V / V* − 1, plus the requirements.
        /// </summary>
        public Evaluation Evaluate(double[] x)
        {
            (PrintedDensityField nominal, PrintedDensityField mech) = Fields(x);
            TopologyMechanics m = Solve(mech.Physical, RobustActive ? "eroded" : "nominal");
            var ctxNominal = new TopologyResponseContext(Grid, nominal, RobustActive ? null : m, Chain);
            var ctxMech = new TopologyResponseContext(Grid, mech, m, Chain);
            int n = x.Length;
            double matFraction = MaterialVolumeResponse.RealVolume(Grid, nominal.Physical) / FreeVolumeMm3;

            // objective
            var sNom = new double[n];
            var sMech = new double[n];
            double f0;
            if (!LegacyMode)
            {
                f0 = _volume.Evaluate(ctxNominal, sNom) / FreeVolumeMm3;
                Scale(sNom, 1.0 / FreeVolumeMm3);
            }
            else
            {
                double c = 0.0;
                var s = new double[n];
                for (int k = 0; k < _compliance.Length; k++)
                {
                    Array.Clear(s);
                    c += LoadCases[k].Weight * _compliance[k].Evaluate(ctxMech, s);
                    for (int e = 0; e < n; e++) sMech[e] += LoadCases[k].Weight * s[e];
                }
                if (double.IsNaN(_legacyReference)) _legacyReference = c;
                f0 = c / _legacyReference;
                Scale(sMech, 1.0 / _legacyReference);
            }
            double[] objGrad = Chain.DensityFilterTranspose(LegacyMode ? Chain.PrintAdjoint(mech, sMech) : Chain.PrintAdjoint(nominal, sNom));

            int mCount = _requirements.Count + (LegacyMode ? 1 : 0);
            var g = new double[mCount];
            var dg = new double[mCount][];
            var values = new double[_requirements.Count];
            var ratios = new double[_requirements.Count];
            for (int j = 0; j < _requirements.Count; j++)
            {
                GrowerRequirement req = _requirements[j];
                bool onMech = req.Response.Field == TopologyDesignField.Mechanics;
                PrintedDensityField field = onMech ? mech : nominal;
                var s = new double[n];
                double r = req.Response.Evaluate(onMech ? ctxMech : ctxNominal, s);
                double kappa = onMech ? req.Kappa : 1.0;
                double ratio = r / (kappa * req.Limit);
                values[j] = r;
                ratios[j] = ratio;
                double scale;
                if (ratio > 2.0) { g[j] = Math.Log(ratio); scale = 1.0 / r; }
                else { g[j] = ratio - 1.0; scale = 1.0 / (kappa * req.Limit); }
                Scale(s, scale);
                dg[j] = Free(Chain.DensityFilterTranspose(Chain.PrintAdjoint(field, s)));
            }
            if (LegacyMode)
            {
                double target = _config.TargetVolumeFraction!.Value;
                var s = new double[n];
                double v = _volume.Evaluate(ctxNominal, s) / FreeVolumeMm3;
                Scale(s, 1.0 / (FreeVolumeMm3 * target));
                g[^1] = v / target - 1.0;
                dg[^1] = Free(Chain.DensityFilterTranspose(Chain.PrintAdjoint(nominal, s)));
            }

            return new Evaluation
            {
                Objective = f0,
                ObjectiveGradient = Free(objGrad),
                Constraints = g,
                ConstraintGradients = dg,
                Values = values,
                Ratios = ratios,
                Nominal = nominal,
                MechanicsField = mech,
                Mechanics = m,
                MaterialFraction = matFraction
            };
        }

        /// <summary>Requirement values on a given physical field (nominal or 0/1), at the final tolerance.</summary>
        public (double[] Values, TopologyMechanics Mechanics) EvaluateRequirements(PrintedDensityField field, string? warmKey, double tolerance)
        {
            TopologyMechanics m = Solve(field.Physical, warmKey, tolerance);
            var ctx = new TopologyResponseContext(Grid, field, m, Chain);
            var values = new double[_requirements.Count];
            for (int j = 0; j < values.Length; j++)
                values[j] = _requirements[j].Response.Evaluate(ctx, Span<double>.Empty);
            return (values, m);
        }

        internal double[] Free(double[] full)
        {
            var r = new double[FreeIndex.Length];
            for (int i = 0; i < r.Length; i++) r[i] = full[FreeIndex[i]];
            return r;
        }

        private static void Scale(double[] v, double s)
        {
            for (int i = 0; i < v.Length; i++) v[i] *= s;
        }

        internal static string SafeName(string name) => Regex.Replace(string.IsNullOrWhiteSpace(name) ? "Default" : name, "[^A-Za-z0-9_]", "_");
    }

    /// <summary>
    /// Native C# AM topology optimizer ("grower", WP 7.5-FEM.2b): least material that meets every requirement in every load
    /// case (or, in legacy mode, minimum compliance at a fixed volume), MMA update, matrix-free multigrid mechanics,
    /// minimum-thickness filter + projection + 45° printability with short bridges, robust minimum thickness, self-weight,
    /// and a 0/1 acceptance (requirements re-solved, flood-fill connectivity, spike check).
    /// <para>
    /// Continuation: start x = 0.5, p = 1 → 3 in steps of 0.5, then β = off → 2 → 4 → 8 (about 50–70 iterations), then iterate at
    /// the final β until the change and the requirement errors are below tolerance and the 0/1 design is accepted, or the cap
    /// is hit ("not converged", reported honestly; the design is never smoothed).
    /// </para>
    /// </summary>
    public sealed class NativeGrowerEngine
    {
        private readonly GrowerConfig _config;
        private readonly GrowerProblem _problem;
        private readonly List<string> _messages = new();

        public NativeGrowerEngine(VoxelGrid grid, IncompatibleVoxelElement element, IReadOnlyList<VoxelLoadCase> loadCases, GrowerConfig config, GrowerDerivedSettings? settings = null)
        {
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(element);
            ArgumentNullException.ThrowIfNull(loadCases);
            _config = config ?? throw new ArgumentNullException(nameof(config));
            if (loadCases.Count == 0) throw new InvalidOperationException("[CONFIG] The grower needs at least one load case.");

            if (settings == null)
            {
                double h = grid.VoxelSizeMm;
                settings = GrowerDerivedDefaults.Derive(config, new[] { grid.Nx * h, grid.Ny * h, grid.Nz * h });
            }
            if (Math.Abs(settings.VoxelSizeMm - grid.VoxelSizeMm) > 1e-9 * grid.VoxelSizeMm)
            {
                _messages.Add(FormattableString.Invariant($"The grid voxel size {grid.VoxelSizeMm:G4} mm is used instead of the derived {settings.VoxelSizeMm:G4} mm."));
                settings = settings with { VoxelSizeMm = grid.VoxelSizeMm };
            }
            _messages.AddRange(settings.Notes);
            if (config.PreviousPrintedDensity != null && config.PreviousPrintedDensity.Length != grid.ActiveElementCount)
                throw new InvalidOperationException("[CONFIG] PreviousPrintedDensity must have one value per active voxel of the same grid.");
            if (config.InitialDesignX != null && config.InitialDesignX.Length != grid.ActiveElementCount)
                throw new InvalidOperationException("[CONFIG] InitialDesignX (warm start) must have one value per active voxel of the same grid.");
            if (!(double.IsFinite(config.ComplianceLimitScale) && config.ComplianceLimitScale > 0.0)
                || !(double.IsFinite(config.DisplacementLimitScale) && config.DisplacementLimitScale > 0.0))
                throw new InvalidOperationException("[CONFIG] ComplianceLimitScale and DisplacementLimitScale must be finite and > 0.");
            if (config.InitialDesignX != null && !(double.IsFinite(config.WarmStartBeta) && config.WarmStartBeta > 0.0))
                throw new InvalidOperationException("[CONFIG] WarmStartBeta must be finite and > 0.");

            // WP 7.5-FEM.2B: local reinforcement — free design voxels within the spheres become NonDesign (solid) for this run.
            // The active voxel set and the node numbering are unchanged, so load cases built on the original grid stay valid.
            if (config.ReinforcementRegions is { Count: > 0 } regions)
            {
                grid = grid.WithReinforcement(regions, out int reinforced);
                ReinforcedVoxels = reinforced;
                _messages.Add(FormattableString.Invariant(
                    $"Feedback reinforcement: {reinforced} free design voxel(s) within {regions.Count} sphere(s) fixed to solid (NonDesign) for this run."));
                if (reinforced == 0)
                    _messages.Add("Feedback reinforcement: no free design voxel lies inside the reinforcement sphere(s) (outside the design space or already NonDesign).");
            }

            // self-weight is always on (default −9810 mm/s² against the build direction)
            var cases = new List<VoxelLoadCase>();
            foreach (VoxelLoadCase lc in loadCases)
            {
                if (config.SelfWeight && !lc.HasSelfWeight)
                {
                    if (!(lc.DensityTonnePerMm3 > 0.0))
                        throw new InvalidOperationException($"[CONFIG] Load case '{lc.Name}': self-weight needs a material density > 0.");
                    cases.Add(new VoxelLoadCase(lc.Name, lc.Weight, lc.SurfaceLoad, lc.FixedDofs, new[] { 0.0, 0.0, GrowerConfig.DefaultGravityMmS2 }, lc.DensityTonnePerMm3, lc.Warnings));
                }
                else cases.Add(lc);
            }

            _problem = new GrowerProblem(grid, element, cases, config, settings) { Tolerance = config.SolverTolerance };
            BuildRequirements();
        }

        /// <summary>
        /// Grower from the candidate contract: design envelope (+ NonDesign, FluidVoid, KeepOut STLs in world mm), FEM options
        /// (material, load cases, supports) and boundary zones. Derives d_min, R, h and L_br (§E) unless set explicitly.
        /// </summary>
        public static NativeGrowerEngine FromFem(
            IReadOnlyList<StlTriangle> designEnvelope,
            IReadOnlyList<StlTriangle>? nonDesign,
            IReadOnlyList<StlTriangle>? fluidVoid,
            IReadOnlyList<StlTriangle>? keepOut,
            FemOptions femOptions,
            IReadOnlyList<BoundaryZoneSpec> zones,
            GrowerConfig config)
        {
            ArgumentNullException.ThrowIfNull(designEnvelope);
            ArgumentNullException.ThrowIfNull(femOptions);
            ArgumentNullException.ThrowIfNull(config);
            VoxelBoundaryConditions.RejectUnsupportedLoads(femOptions);
            double[,] r = BuildFrame.ComputeRotation(config.BuildDirection);
            var min = new[] { double.MaxValue, double.MaxValue, double.MaxValue };
            var max = new[] { double.MinValue, double.MinValue, double.MinValue };
            Span<double> p = stackalloc double[3];
            foreach (IReadOnlyList<StlTriangle>? set in new[] { designEnvelope, nonDesign })
            {
                if (set == null) continue;
                foreach (StlTriangle t in set)
                    foreach (Vector3 v in new[] { t.A, t.B, t.C })
                    {
                        BuildFrame.ToBuild(r, v.X, v.Y, v.Z, p);
                        for (int d = 0; d < 3; d++) { min[d] = Math.Min(min[d], p[d]); max[d] = Math.Max(max[d], p[d]); }
                    }
            }
            double? tMin = null;
            if (nonDesign is { Count: > 0 })
            {
                double t = WallThicknessEstimator.Analyze(nonDesign).MinWallThicknessMm;
                if (t > 0.0 && double.IsFinite(t)) tMin = t;
            }
            GrowerDerivedSettings settings = GrowerDerivedDefaults.Derive(config, new[] { max[0] - min[0], max[1] - min[1], max[2] - min[2] }, tMin);
            VoxelGrid grid = VoxelGrid.FromStl(designEnvelope, settings.VoxelSizeMm, config.BuildDirection, nonDesign, fluidVoid, keepOut);
            ResolvedFemMaterial material = femOptions.Material.ResolveEffective();
            var element = IncompatibleVoxelElement.ForMaterial(settings.VoxelSizeMm, material);
            IReadOnlyList<VoxelLoadCase> cases = VoxelBoundaryConditions.Build(grid, femOptions, zones);
            return new NativeGrowerEngine(grid, element, cases, config, settings);
        }

        public GrowerProblem Problem => _problem;

        /// <summary>
        /// Smallest internal compliance factor c̄_l / c_l(solid) after feedback tightening: the solid design space is the
        /// stiffest design, so a tighter internal limit could never be met.
        /// </summary>
        public const double MinInternalComplianceFactor = 1.05;

        /// <summary>Number of free design voxels fixed to solid by <see cref="GrowerConfig.ReinforcementRegions"/>.</summary>
        public int ReinforcedVoxels { get; }

        private void Log(string message) => _config.Log?.Invoke("[TOPOPT] " + message);

        private void BuildRequirements()
        {
            IReadOnlyList<VoxelLoadCase> cases = _problem.LoadCases;
            var specs = new List<GrowerRequirementSpec>();
            if (_config.AllowedDisplacementMm is double u)
                specs.Add(new GrowerRequirementSpec(GrowerRequirementKind.Displacement, u));
            if (_config.Requirements != null) specs.AddRange(_config.Requirements);
            bool anyCompliance = specs.Any(s => s.Kind == GrowerRequirementKind.Compliance);
            bool anyDisplacement = specs.Any(s => s.Kind == GrowerRequirementKind.Displacement);

            double[]? solidCompliance = null;
            double[] SolidCompliance()
            {
                if (solidCompliance != null) return solidCompliance;
                var ones = new double[_problem.Grid.ActiveElementCount];
                Array.Fill(ones, 1.0);
                TopologyMechanics m = _problem.Solve(ones, null, _config.FinalSolverTolerance);
                solidCompliance = new double[cases.Count];
                for (int k = 0; k < cases.Count; k++)
                {
                    double c = 0.0;
                    for (int i = 0; i < m.Force[k].Length; i++) c += m.Force[k][i] * m.Results[k].Displacement[i];
                    solidCompliance[k] = c;
                }
                return solidCompliance;
            }

            foreach (GrowerRequirementSpec spec in specs)
            {
                for (int k = 0; k < cases.Count; k++)
                {
                    VoxelLoadCase lc = cases[k];
                    if (spec.LoadCase != null && !string.Equals(spec.LoadCase, lc.Name, StringComparison.Ordinal)) continue;
                    string safe = GrowerProblem.SafeName(lc.Name);
                    if (spec.Kind == GrowerRequirementKind.Displacement)
                    {
                        if (spec.Limit is not double lim) throw new InvalidOperationException("[CONFIG] A displacement requirement needs a limit in mm.");
                        DisplacementResponse? resp = DisplacementResponse.AtLoadZone(lc, k, "Displacement_" + safe);
                        if (resp == null)
                        {
                            _messages.Add($"Load case '{lc.Name}' has no surface load; its displacement requirement is replaced by the internal compliance limit.");
                            AddAutoCompliance(k, SolidCompliance()[k]);
                            continue;
                        }
                        _problem.AddRequirement(resp, GrowerRequirementKind.Displacement, lc.Name, lim * _config.DisplacementLimitScale);
                    }
                    else
                    {
                        double lim = (spec.Limit ?? _config.ComplianceLimitFactor * SolidCompliance()[k]) * _config.ComplianceLimitScale;
                        _problem.AddRequirement(_problem.ComplianceResponses[k], GrowerRequirementKind.Compliance, lc.Name, lim, internalLimit: spec.Limit == null);
                    }
                }
            }

            if (!_problem.LegacyMode && !anyCompliance && !anyDisplacement)
            {
                // only a safety factor is given: the compliance limit of every load case is the internal set screw
                double[] cs = SolidCompliance();
                for (int k = 0; k < cases.Count; k++) AddAutoCompliance(k, cs[k]);
            }
            else if (!_problem.LegacyMode && _config.ComplianceLimitScale < 1.0)
            {
                // WP 7.5-FEM.2B: a CalculiX strength deficit tightens the compliance; load cases limited only by a displacement
                // requirement get the scaled internal compliance limit so the tightening takes effect
                double[] cs = SolidCompliance();
                for (int k = 0; k < cases.Count; k++) AddAutoCompliance(k, cs[k]);
            }
            if (_config.ComplianceLimitScale != 1.0 || _config.DisplacementLimitScale != 1.0)
                _messages.Add(FormattableString.Invariant(
                    $"Feedback limit scales: compliance x {_config.ComplianceLimitScale:G5}, displacement x {_config.DisplacementLimitScale:G5}."));

            var support = new NonDesignSupportResponse(_problem.Chain);
            if (support.Count > 0)
                _problem.AddRequirement(support, null, "-", GrowerProblem.NonDesignSupportLimit, internalLimit: true);
            if (_problem.Requirements.Count == 0 && !_problem.LegacyMode)
                throw new InvalidOperationException("[CONFIG] The least-material grower needs at least one requirement.");

            void AddAutoCompliance(int k, double cSolid)
            {
                if (_problem.Requirements.Any(r => r.Response == _problem.ComplianceResponses[k])) return;
                double factor = _config.ComplianceLimitFactor * _config.ComplianceLimitScale;
                if (factor < MinInternalComplianceFactor)
                {
                    _messages.Add(FormattableString.Invariant(
                        $"Internal compliance factor {factor:G4} of load case '{cases[k].Name}' is below the solid design space; clamped to {MinInternalComplianceFactor:G3}."));
                    factor = MinInternalComplianceFactor;
                }
                _problem.AddRequirement(_problem.ComplianceResponses[k], GrowerRequirementKind.Compliance, cases[k].Name, factor * cSolid, internalLimit: true);
                _messages.Add(FormattableString.Invariant($"Internal compliance limit of load case '{cases[k].Name}': {factor:G5} x c(solid) = {factor * cSolid:G6} N·mm."));
            }
        }

        /// <summary>Runs the continuation, the acceptance checks and assembles the metrics.</summary>
        public NativeGrowerResult Run()
        {
            var sw = Stopwatch.StartNew();
            GrowerProblem pb = _problem;
            VoxelGrid grid = pb.Grid;
            foreach (string msg in _messages) Log(msg);

            // continuation stages (p, β)
            bool warmStart = _config.InitialDesignX != null;
            List<(double P, double Beta)> stages = ContinuationStages(_config);
            int stage = 0;
            pb.Penalty = stages[0].P;
            pb.Beta = stages[0].Beta;

            RejectInfeasibleUserRequirements();

            double[] x = pb.InitialDesign();
            if (warmStart)
            {
                // WP 7.5-FEM.2B warm start: continue from the last design variables x (NonDesign and reinforced voxels = 1)
                double[] x0 = _config.InitialDesignX!;
                for (int a = 0; a < x.Length; a++)
                    if (!grid.ActiveNonDesign[a]) x[a] = double.IsFinite(x0[a]) ? Math.Clamp(x0[a], 0.0, 1.0) : 0.5;
                Log(FormattableString.Invariant(
                    $"warm start from the last design x: p = {stages[0].P:G3}, beta = {stages[0].Beta:G3} -> {string.Join(" -> ", stages.Skip(1).Select(s => s.Beta.ToString("G3", CultureInfo.InvariantCulture)))}; fresh MMA optimizer (asymptote history reset)."));
            }
            double[] xFree = pb.Free(x);
            int mCount = pb.Requirements.Count + (pb.LegacyMode ? 1 : 0);
            // a new optimizer per run: a warm start never inherits asymptotes / oscillation history of the earlier run
            var mma = new MmaOptimizer(xFree.Length, mCount, maxDegreeOfParallelism: _config.MaxDegreeOfParallelism);
            InitialPenalty = stages[0].P;
            InitialBeta = stages[0].Beta;
            MmaIterationsAtStart = mma.Iteration;
            bool[] bcVoxels = GrowerDesignChecks.BoundaryConditionVoxels(grid, pb.LoadCases);

            var history = new List<GrowerIteration>();
            int itInStage = 0, itFinal = 0, lastCheck = -1000, iterations = 0;
            bool converged = false;
            double lastKappaChange = double.PositiveInfinity;
            AcceptanceOutcome? acceptance = null;
            GrowerProblem.Evaluation? last = null;

            double betaOfKappa = double.NaN;
            int itRobust = 0;
            for (int it = 1; it <= _config.MaxIterations; it++)
            {
                iterations = it;
                var itWatch = Stopwatch.StartNew();
                if (pb.RobustActive && pb.Beta != betaOfKappa)
                {
                    // robust formulation switches on with β, and every β step changes the eroded design abruptly:
                    // κ_j directly from the current design
                    UpdateKappa(x, damping: 1.0);
                    betaOfKappa = pb.Beta;
                    itRobust = 0;
                    mma.SoftReset();
                }

                GrowerProblem.Evaluation ev = pb.Evaluate(x);
                double xiChange = 0.0;
                if (last != null)
                    foreach (int a in pb.FreeIndex)
                        xiChange = Math.Max(xiChange, Math.Abs(ev.Nominal.Physical[a] - last.Nominal.Physical[a]));
                else xiChange = 1.0;
                last = ev;
                double maxG = ev.Constraints.Length > 0 ? ev.Constraints.Max() : 0.0;
                double maxChange = mma.Update(xFree, ev.ObjectiveGradient, ev.Constraints, ev.ConstraintGradients);
                for (int i = 0; i < xFree.Length; i++) x[pb.FreeIndex[i]] = xFree[i];
                history.Add(new GrowerIteration(it, pb.Penalty, pb.Beta, pb.RobustActive, ev.Objective, ev.MaterialFraction, maxG, maxChange));
                Log(FormattableString.Invariant($"it {it,3}: p = {pb.Penalty:F1}, beta = {pb.Beta:G2}{(pb.RobustActive ? " (robust)" : "")}, f0 = {ev.Objective:G5}, material = {100 * ev.MaterialFraction:F2} %, max g = {maxG:G3}, change = {maxChange:F4}, xi change = {xiChange:F4}, {itWatch.Elapsed.TotalSeconds:F2} s, FCG {ev.Mechanics.Results.Sum(r => r.Iterations)}"));

                // "largest change" is measured on the printed design ξ: once β is on, x drifts inside saturated projection
                // regions without changing the design, so the x change alone never settles
                bool feasible = maxG <= _config.RequirementTolerance;
                bool settled = Math.Min(maxChange, xiChange) <= _config.ConvergenceTolerance && feasible;
                itInStage++;

                // κ_j updated (damped) every KappaUpdateInterval iterations while the robust formulation is active, and in
                // every iteration of the polishing phase before the final acceptance (final β, stage settled in), so the
                // nominal design meets its limits within tolerance. Only noticeable κ changes reset the MMA oscillation history.
                bool finalStage = stage == stages.Count - 1;
                bool polishing = finalStage && itFinal >= _config.StageIterations;
                int interval = polishing ? 1 : Math.Max(1, _config.KappaUpdateInterval);
                if (pb.RobustActive && ++itRobust % interval == 0)
                {
                    lastKappaChange = UpdateKappa(x, _config.KappaDamping);
                    if (lastKappaChange > _config.RequirementTolerance) mma.SoftReset();
                }

                if (!finalStage)
                {
                    if (settled || itInStage >= _config.StageIterations)
                    {
                        stage++;
                        itInStage = 0;
                        pb.Penalty = stages[stage].P;
                        pb.Beta = stages[stage].Beta;
                        mma.SoftReset();
                    }
                    continue;
                }

                itFinal++;

                bool kappaStable = !pb.RobustActive || (polishing && lastKappaChange <= _config.RequirementTolerance);
                if (settled && kappaStable && itFinal >= 3 && it - lastCheck >= 5)
                {
                    lastCheck = it;
                    acceptance = Accept(x, bcVoxels);
                    if (acceptance.Accepted && acceptance.NominalRatiosOk)
                    {
                        converged = true;
                        break;
                    }
                    // If the continuous design is settled and nominally feasible, yet the 0/1 cut breaks a requirement or
                    // connectivity, sub-0.5 gray material (e.g. a Bruyneel-Duysinx self-weight mist) is still carrying load.
                    // Sharpen the projection β (up to 32) so that load-bearing gray regions must become solid or void.
                    bool cutBroken = !acceptance.CutRequirementsOk || acceptance.Check.ConnectedComponents != 1;
                    if (cutBroken && pb.Beta > 0.0 && pb.Beta < 32.0)
                    {
                        pb.Beta = Math.Min(32.0, 2.0 * pb.Beta);
                        itFinal = 0;
                        mma.SoftReset();
                        Log(FormattableString.Invariant($"acceptance failed: {acceptance.Reason} — sharpening projection to beta = {pb.Beta:G3}."));
                    }
                    else
                    {
                        Log("acceptance failed: " + acceptance.Reason + " — continuing at the final beta.");
                    }
                }
            }

            if (!converged)
            {
                if (pb.RobustActive) UpdateKappa(x, _config.KappaDamping);
                acceptance = Accept(x, bcVoxels);
            }
            sw.Stop();
            return BuildResult(x, acceptance!, converged, iterations, history, stage == stages.Count - 1, sw.Elapsed.TotalSeconds, last);
        }

        /// <summary>Penalty p of the first iteration of the last <see cref="Run"/>.</summary>
        public double InitialPenalty { get; private set; } = double.NaN;

        /// <summary>Projection β of the first iteration of the last <see cref="Run"/> (0 = off).</summary>
        public double InitialBeta { get; private set; } = double.NaN;

        /// <summary>MMA iteration counter when the last <see cref="Run"/> started (0 = fresh optimizer, no history).</summary>
        public int MmaIterationsAtStart { get; private set; } = -1;

        /// <summary>
        /// Continuation stages (p, β). Cold start: p = 1 → p_final in steps of 0.5 with β off, then the β schedule.
        /// Warm start (<see cref="GrowerConfig.InitialDesignX"/>): p = p_final at once, β from <see cref="GrowerConfig.WarmStartBeta"/>
        /// through the remaining (larger) schedule values, e.g. 2 → 4 → 8.
        /// </summary>
        internal static List<(double P, double Beta)> ContinuationStages(GrowerConfig config)
        {
            var stages = new List<(double P, double Beta)>();
            double pFinal = Math.Max(1.0, config.Penalty);
            if (config.InitialDesignX != null)
            {
                stages.Add((pFinal, config.WarmStartBeta));
                foreach (double b in config.BetaSchedule)
                    if (b > config.WarmStartBeta + 1e-12) stages.Add((pFinal, b));
                return stages;
            }
            for (double p = Math.Min(1.0, pFinal); p < pFinal - 1e-9; p += 0.5) stages.Add((p, 0.0));
            stages.Add((pFinal, 0.0));
            foreach (double b in config.BetaSchedule) stages.Add((pFinal, b));
            return stages;
        }

        /// <summary>κ_j ← (1 − d) κ_j + d · r_j(ξ^E)/r_j(ξ); returns the largest relative change.</summary>
        private double UpdateKappa(double[] x, double damping)
        {
            GrowerProblem pb = _problem;
            (PrintedDensityField nominal, PrintedDensityField eroded) = pb.Fields(x);
            var mechReqs = pb.Requirements.Where(r => r.Response.Field == TopologyDesignField.Mechanics).ToList();
            if (mechReqs.Count == 0) return 0.0;
            TopologyMechanics mn = pb.Solve(nominal.Physical, "nominal");
            TopologyMechanics me = pb.Solve(eroded.Physical, "eroded");
            var cn = new TopologyResponseContext(pb.Grid, nominal, mn, pb.Chain);
            var ce = new TopologyResponseContext(pb.Grid, eroded, me, pb.Chain);
            double maxRel = 0.0;
            foreach (GrowerRequirement req in mechReqs)
            {
                double rn = req.Response.Evaluate(cn, Span<double>.Empty);
                double re = req.Response.Evaluate(ce, Span<double>.Empty);
                if (!(rn > 0.0) || !(re > 0.0) || !double.IsFinite(re / rn)) continue;
                double ratio = re / rn;
                double k = (1.0 - damping) * req.Kappa + damping * ratio;
                maxRel = Math.Max(maxRel, Math.Abs(k / req.Kappa - 1.0));
                req.Kappa = k;
            }
            Log(FormattableString.Invariant($"kappa update: {string.Join(", ", mechReqs.Select(r => $"{r.Name} = {r.Kappa:G5}"))} (max change {maxRel:P2})"));
            return maxRel;
        }

        private sealed class AcceptanceOutcome
        {
            public bool Accepted;
            public bool NominalRatiosOk;
            public bool CutRequirementsOk;
            public string Reason = "";
            public bool[] Solid = Array.Empty<bool>();
            public GrowerDesignCheck Check = null!;
            public double[] ValuesBefore = Array.Empty<double>();
            public double[] ValuesAfter = Array.Empty<double>();
            public TopologyMechanics CutMechanics = null!;
            public PrintedDensityField Nominal = null!;
        }

        /// <summary>
        /// Fails fast with a <c>[CONFIG]</c> error when a user requirement (displacement / explicit compliance limit) is already
        /// violated by the 100 % solid design space: no design can then be feasible, and the MMA would only drive λ → ∞ until
        /// MaxIterations. Internal limits (2.5 × c_solid, non-design support) are feasible by construction and skipped.
        /// <para>
        /// Self-weight (WP 7.5-FEM.2B carry-over): with gravity on, the 100 % solid design space is not necessarily the stiffest
        /// design (a lighter part carries less of its own weight). The check then uses the external loads only (gravity
        /// removed): every design's external-load response is at least that of the solid design space, so a violation there is
        /// a true infeasibility, while a violation caused by the solid's own weight no longer aborts the run.
        /// </para>
        /// </summary>
        private void RejectInfeasibleUserRequirements()
        {
            GrowerProblem pb = _problem;
            if (!pb.Requirements.Any(r => !r.IsInternalLimit && r.Kind != null)) return;
            var ones = new double[pb.Grid.ActiveElementCount];
            Array.Fill(ones, 1.0);
            (PrintedDensityField nominal, _) = pb.Fields(ones);
            PrintedDensityField solidField = CutField(nominal, ones);
            bool selfWeight = pb.LoadCases.Any(l => l.HasSelfWeight);
            double[] values;
            if (!selfWeight)
            {
                (values, _) = pb.EvaluateRequirements(solidField, null, _config.FinalSolverTolerance);
            }
            else
            {
                values = EvaluateRequirementsExternalLoadsOnly(solidField);
                Log("feasibility pre-check: self-weight is active, so the 100 % solid design space is checked with the external loads only "
                    + "(a lighter design carries less of its own weight).");
            }
            var violations = new List<string>();
            for (int j = 0; j < values.Length; j++)
            {
                GrowerRequirement req = pb.Requirements[j];
                if (req.IsInternalLimit || req.Kind == null) continue;
                if (values[j] > req.Limit * (1.0 + 1e-6))
                    violations.Add(FormattableString.Invariant($"'{req.Name}' (load case '{req.LoadCase}'): solid design space = {values[j]:G6}, limit = {req.Limit:G6}"));
            }
            if (violations.Count > 0)
                throw new InvalidOperationException("[CONFIG] Requirement not feasible in this design space — already violated by the 100 % solid design space"
                    + (selfWeight ? " under the external loads alone" : "") + ": "
                    + string.Join("; ", violations) + ". Relax the limit or enlarge the design space.");
        }

        /// <summary>
        /// Requirement values of <paramref name="field"/> under the external loads only: the load cases are copied without
        /// gravity and solved by a separate evaluator (the responses address load cases by index, which is unchanged).
        /// </summary>
        private double[] EvaluateRequirementsExternalLoadsOnly(PrintedDensityField field)
        {
            GrowerProblem pb = _problem;
            var external = pb.LoadCases
                .Select(l => new VoxelLoadCase(l.Name, l.Weight, l.SurfaceLoad, l.FixedDofs, new double[3], l.DensityTonnePerMm3, l.Warnings))
                .ToList();
            var evaluator = new TopologyMechanicsEvaluator(pb.Grid, pb.Element, external, new MultigridSolverOptions
            {
                MaxDegreeOfParallelism = _config.MaxDegreeOfParallelism,
                Tolerance = _config.FinalSolverTolerance,
                CoarsestMaxNodes = GrowerProblem.CoarsestMaxNodes
            });
            TopologyMechanics m = evaluator.Evaluate(field.Physical, pb.Law, _config.FinalSolverTolerance, null);
            var ctx = new TopologyResponseContext(pb.Grid, field, m, pb.Chain);
            var values = new double[pb.Requirements.Count];
            for (int j = 0; j < values.Length; j++)
            {
                GrowerRequirement req = pb.Requirements[j];
                values[j] = req.IsInternalLimit || req.Kind == null ? 0.0 : req.Response.Evaluate(ctx, Span<double>.Empty);
            }
            return values;
        }

        /// <summary>Cut at ξ = 0.5, re-solve the 0/1 design, check requirements, connectivity and spikes.</summary>
        private AcceptanceOutcome Accept(double[] x, bool[] bcVoxels)
        {
            GrowerProblem pb = _problem;
            VoxelGrid grid = pb.Grid;
            (PrintedDensityField nominal, _) = pb.Fields(x);
            (double[] before, _) = pb.EvaluateRequirements(nominal, "nominal", _config.FinalSolverTolerance);

            var solid = new bool[grid.ActiveElementCount];
            var cutDensity = new double[grid.ActiveElementCount];
            for (int a = 0; a < solid.Length; a++)
            {
                solid[a] = grid.ActiveNonDesign[a] || nominal.Printed[a] >= 0.5;
                cutDensity[a] = solid[a] ? 1.0 : 0.0;
            }
            PrintedDensityField cutField = CutField(nominal, cutDensity);
            (double[] after, TopologyMechanics cutMech) = pb.EvaluateRequirements(cutField, "cut", _config.FinalSolverTolerance);
            GrowerDesignCheck check = GrowerDesignChecks.Evaluate(grid, solid, bcVoxels, pb.Chain.BridgeSpanVoxels);

            var reasons = new List<string>();
            bool nominalOk = true;
            bool cutReqsOk = true;
            for (int j = 0; j < pb.Requirements.Count; j++)
            {
                GrowerRequirement req = pb.Requirements[j];
                if (after[j] / req.Limit > 1.0 + _config.RequirementTolerance)
                {
                    cutReqsOk = false;
                    reasons.Add(FormattableString.Invariant($"{req.Name} after the 0/1 cut at {after[j] / req.Limit:P1} of its limit"));
                }
                if (before[j] / req.Limit > 1.0 + _config.RequirementTolerance) nominalOk = false;
            }
            if (check.ConnectedComponents != 1) reasons.Add($"{check.ConnectedComponents} disconnected solid components (flood fill)");
            if (check.FreeTips > 0) reasons.Add($"{check.FreeTips} free tips");
            if (check.ThinFeaturePercent > _config.MaxThinFeaturePercent)
                reasons.Add(FormattableString.Invariant($"{check.ThinFeaturePercent:F1} % one-voxel-thin features (> {_config.MaxThinFeaturePercent:G3} %)"));
            bool cutOk = reasons.Count == 0;
            if (!nominalOk) reasons.Add("requirements not met within tolerance before the cut");

            return new AcceptanceOutcome
            {
                Accepted = cutOk,
                NominalRatiosOk = nominalOk,
                CutRequirementsOk = cutReqsOk,
                Reason = reasons.Count == 0 ? "accepted" : string.Join("; ", reasons),
                Solid = solid,
                Check = check,
                ValuesBefore = before,
                ValuesAfter = after,
                CutMechanics = cutMech,
                Nominal = nominal
            };
        }

        /// <summary>A printed-density field holding the 0/1 cut (Printed = Physical = cut).</summary>
        private PrintedDensityField CutField(PrintedDensityField nominal, double[] cut)
        {
            var f = new PrintedDensityField(cut.Length, nominal.Beta, nominal.Eta, nominal.RhoTilde);
            Array.Copy(cut, f.Printed, cut.Length);
            Array.Copy(cut, f.Physical, cut.Length);
            Array.Copy(cut, f.RhoBar, cut.Length);
            return f;
        }

        private NativeGrowerResult BuildResult(double[] x, AcceptanceOutcome acc, bool converged, int iterations, List<GrowerIteration> history, bool finalStageReached,
            double seconds, GrowerProblem.Evaluation? last)
        {
            GrowerProblem pb = _problem;
            VoxelGrid grid = pb.Grid;
            double h = grid.VoxelSizeMm, v = h * h * h;
            var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
            var reports = new List<GrowerRequirementReport>();
            double maxUtil = 0.0;
            for (int j = 0; j < pb.Requirements.Count; j++)
            {
                GrowerRequirement req = pb.Requirements[j];
                var rep = new GrowerRequirementReport(req.Name, req.LoadCase, req.Limit, req.IsInternalLimit, req.Kappa, acc.ValuesBefore[j], acc.ValuesAfter[j]);
                reports.Add(rep);
                metrics["TopoOpt_Utilization_" + req.Name] = rep.RatioAfterCut;
                metrics["TopoOpt_UtilizationBeforeCut_" + req.Name] = rep.RatioBeforeCut;
                if (req.Kind != null) maxUtil = Math.Max(maxUtil, rep.RatioBeforeCut);
            }

            bool accepted = acc.Accepted && acc.NominalRatiosOk;
            bool minThicknessGoverns = accepted && !pb.LegacyMode && pb.Requirements.Any(r => r.Kind != null) && maxUtil < 0.95;

            int nSolid = acc.Solid.Count(s => s);
            int nFreeSolid = 0;
            for (int a = 0; a < acc.Solid.Length; a++) if (acc.Solid[a] && !grid.ActiveNonDesign[a]) nFreeSolid++;
            double[] xi = acc.Nominal.Physical;
            double gray = 0.0;
            foreach (int a in pb.FreeIndex) gray += 4.0 * xi[a] * (1.0 - xi[a]);
            gray = 100.0 * gray / pb.FreeIndex.Length;

            double compliance = 0.0, eqErr = 0.0, maxDisp2 = 0.0;
            TopologyMechanics cm = acc.CutMechanics;
            for (int k = 0; k < pb.LoadCases.Count; k++)
            {
                double c = 0.0;
                for (int i = 0; i < cm.Force[k].Length; i++) c += cm.Force[k][i] * cm.Results[k].Displacement[i];
                double[] u = cm.Results[k].Displacement;
                for (int i = 0; i + 2 < u.Length; i += 3)
                    maxDisp2 = Math.Max(maxDisp2, u[i] * u[i] + u[i + 1] * u[i + 1] + u[i + 2] * u[i + 2]);
                compliance += pb.LoadCases[k].Weight * c;
                eqErr = Math.Max(eqErr, cm.Results[k].EquilibriumError);
                string prefix = pb.LoadCases.Count > 1 ? "TopoOpt_LC_" + GrowerProblem.SafeName(pb.LoadCases[k].Name) + "_" : "TopoOpt_";
                if (pb.LoadCases.Count > 1) metrics[prefix + "ComplianceNmm"] = c;
                double[] applied = ToWorld(grid, cm.Results[k].AppliedForceBuild);
                double[] reaction = ToWorld(grid, cm.Results[k].ReactionForceBuild);
                for (int d = 0; d < 3; d++)
                {
                    metrics[prefix + "AppliedForce" + "XYZ"[d] + "N"] = applied[d];
                    metrics[prefix + "Reaction" + "XYZ"[d] + "N"] = reaction[d];
                }
            }
            if (pb.LoadCases.Count > 1) metrics["TopoOpt_LoadCaseCount"] = pb.LoadCases.Count;

            metrics["TopoOpt_Iterations"] = iterations;
            metrics["TopoOpt_ComplianceNmm"] = compliance;
            metrics["TopoOpt_StrainEnergyJ"] = 0.5 * compliance * 1e-3;
            metrics["TopoOpt_VolumeFraction"] = (double)nFreeSolid / pb.FreeIndex.Length;
            metrics["TopoOpt_GraynessPercent"] = gray;
            metrics["TopoOpt_OverhangViolationPercent"] = acc.Check.OverhangViolationPercent;
            metrics["TopoOpt_FilterRadiusMm"] = pb.Settings.FilterRadiusMm;
            metrics["TopoOpt_MinMemberSizeMm"] = pb.Settings.MinMemberSizeMm;
            metrics["TopoOpt_VoxelSizeMm"] = h;
            metrics["TopoOpt_BridgeLengthMm"] = pb.Settings.BridgeLengthMm;
            metrics["TopoOpt_Converged"] = converged ? 1 : 0;
            metrics["TopoOpt_Accepted"] = accepted ? 1 : 0;
            metrics["TopoOpt_ActiveVoxels"] = grid.ActiveElementCount;
            metrics["TopoOpt_FreeDesignVoxels"] = pb.FreeIndex.Length;
            metrics["TopoOpt_EquilibriumError"] = eqErr;
            metrics["TopoOpt_WallTimeSeconds"] = seconds;
            metrics["TopoOpt_MaterialVolumeMm3"] = nSolid * v;
            metrics["TopoOpt_MaterialPercent"] = 100.0 * nFreeSolid / pb.FreeIndex.Length;
            metrics["TopoOpt_ConnectedComponents"] = acc.Check.ConnectedComponents;
            metrics["TopoOpt_DroppedPivots"] = pb.Mechanics.MaxDroppedPivots;
            metrics["TopoOpt_FreeTips"] = acc.Check.FreeTips;
            metrics["TopoOpt_OneVoxelFeaturePercent"] = acc.Check.ThinFeaturePercent;
            metrics["TopoOpt_MinimumThicknessGoverns"] = minThicknessGoverns ? 1 : 0;
            metrics["TopoOpt_FormulationMode"] = pb.LegacyMode ? 1 : 0; // 0 = LeastMaterial, 1 = FixedVolume
            metrics["TopoOpt_FinalPenalty"] = pb.Penalty;
            metrics["TopoOpt_FinalBeta"] = pb.Beta;
            metrics["TopoOpt_RepulsionMu"] = pb.VolumeResponse.RepulsionMu;
            metrics["TopoOpt_LinearSolves"] = pb.Mechanics.TotalSolves;
            metrics["TopoOpt_SolverIterations"] = pb.Mechanics.TotalIterations;
            // grower prediction of the 0/1 design (largest nodal displacement magnitude over all load cases, mm): the feedback
            // loop compares it with CalculiX to learn the grower's model error (WP 7.5-FEM.2B)
            metrics["TopoOpt_MaxDisplacementMm"] = Math.Sqrt(maxDisp2);
            metrics["TopoOpt_WarmStart"] = _config.InitialDesignX != null ? 1 : 0;
            metrics["TopoOpt_InitialPenalty"] = InitialPenalty;
            metrics["TopoOpt_InitialBeta"] = InitialBeta;
            metrics["TopoOpt_ReinforcedVoxels"] = ReinforcedVoxels;
            metrics["TopoOpt_ComplianceLimitScale"] = _config.ComplianceLimitScale;
            metrics["TopoOpt_DisplacementLimitScale"] = _config.DisplacementLimitScale;

            var messages = new List<string>(_messages);
            string status;
            if (accepted)
                status = converged ? "accepted" : "accepted at the iteration cap (not converged)";
            else
                status = "rejected: " + acc.Reason + (converged ? "" : $" (iteration cap {_config.MaxIterations} reached, not converged)");
            if (!finalStageReached) messages.Add("The continuation did not reach the final p and beta before the iteration cap.");
            if (minThicknessGoverns) messages.Add("MinimumThicknessGoverns = true: the loads are small, the minimum member size decides the shape (not a failure).");
            messages.Add("Grower " + status + ".");
            Log("Grower " + status + FormattableString.Invariant($" — {iterations} iterations, {seconds:F1} s, material {metrics["TopoOpt_MaterialPercent"]:F2} %."));

            return new NativeGrowerResult
            {
                Grid = grid,
                DesignVariables = (double[])x.Clone(),
                PrintedDensity = (double[])xi.Clone(),
                Solid = acc.Solid,
                Accepted = accepted,
                Converged = converged && accepted,
                MinimumThicknessGoverns = minThicknessGoverns,
                FormulationMode = pb.LegacyMode ? "FixedVolume" : "LeastMaterial",
                DroppedPivots = pb.Mechanics.MaxDroppedPivots,
                Iterations = iterations,
                Check = acc.Check,
                Requirements = reports,
                History = history,
                Settings = pb.Settings,
                Metrics = metrics,
                Status = status,
                Messages = messages
            };
        }

        private static double[] ToWorld(VoxelGrid grid, double[] build)
        {
            var w = new double[3];
            BuildFrame.ToWorld(grid.BuildRotation, build[0], build[1], build[2], w);
            return w;
        }
    }
}
