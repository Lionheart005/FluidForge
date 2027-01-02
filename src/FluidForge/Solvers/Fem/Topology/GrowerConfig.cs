using System;
using System.Collections.Generic;
using System.Globalization;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>Kind of a grower requirement (WP 7.5-FEM.2 C.1).</summary>
    public enum GrowerRequirementKind
    {
        /// <summary>Compliance c_l = f_lᵀ u_l of one load case (N·mm).</summary>
        Compliance,

        /// <summary>Force-weighted displacement of the loaded zone in load direction (mm).</summary>
        Displacement
    }

    /// <summary>
    /// One explicit requirement r_j ≤ r̄_j. <see cref="LoadCase"/> = null applies it to every load case.
    /// <see cref="Limit"/> = null for a compliance requirement means the internal limit
    /// <see cref="GrowerConfig.ComplianceLimitFactor"/> · c_l(solid design space).
    /// </summary>
    public sealed record GrowerRequirementSpec(GrowerRequirementKind Kind, double? Limit = null, string? LoadCase = null);

    /// <summary>
    /// Settings of the native grower (WP 7.5-FEM.2). The user only sets design space, loads, material / printer, safety factor,
    /// allowed displacement and build direction; everything else is derived (§E, <see cref="GrowerDerivedDefaults"/>) and
    /// explicit values always win.
    /// </summary>
    public sealed record GrowerConfig
    {
        /// <summary>Repulsion weight μ used with <see cref="PreviousPrintedDensity"/> (C.8).</summary>
        public const double DefaultRepulsionMu = 3.0;

        /// <summary>Default self-weight acceleration (mm/s²), acting against the build direction.</summary>
        public const double DefaultGravityMmS2 = -9810.0;

        /// <summary>Printing process (<see cref="PrinterProcesses.Fdm"/>, <see cref="PrinterProcesses.MetalLpbf"/>) or null (printer-independent).</summary>
        public string? PrinterProcess { get; init; }

        /// <summary>FDM extrusion line width in mm (default 0.42 mm).</summary>
        public double LineWidthMm { get; init; } = 0.42;

        /// <summary>Explicit minimum member size d_min in mm (wins over every derived value).</summary>
        public double? MinMemberSizeMm { get; init; }

        /// <summary>Explicit filter radius in mm (default d_min).</summary>
        public double? FilterRadiusMm { get; init; }

        /// <summary>Explicit grower voxel size in mm (default: proposal min(d_min/n, t_min,NonDesign/2), n = <see cref="VoxelsPerMinMember"/>).</summary>
        public double? VoxelSizeMm { get; init; }

        /// <summary>
        /// WP 7.5-FEM.3C: voxels across the minimum member size d_min for the derived voxel size h = d_min / n (default 3, the
        /// plan standard; <c>TopoOpt:FastAndDirty</c> uses 2). Ignored when <see cref="VoxelSizeMm"/> is set.
        /// </summary>
        public double VoxelsPerMinMember { get; init; } = DefaultVoxelsPerMinMember;

        /// <summary>Default voxels per minimum member size (h = d_min / 3).</summary>
        public const double DefaultVoxelsPerMinMember = 3.0;

        /// <summary>Explicit bridge length in mm (default FDM 5 mm, LPBF / no printer 0).</summary>
        public double? BridgeLengthMm { get; init; }

        /// <summary>Build direction (world). The grower never searches over orientations.</summary>
        public double[]? BuildDirection { get; init; }

        public bool EnableOverhangFilter { get; init; } = true;

        public bool SupportNonDesignOverhangs { get; init; } = true;

        /// <summary>Legacy mode: minimum compliance at this fixed volume fraction. Null (default): least material.</summary>
        public double? TargetVolumeFraction { get; init; }

        /// <summary>Allowed displacement of every loaded zone in load direction (mm); null = only the safety factor is given.</summary>
        public double? AllowedDisplacementMm { get; init; }

        /// <summary>Explicit requirements (added to those derived from <see cref="AllowedDisplacementMm"/>).</summary>
        public IReadOnlyList<GrowerRequirementSpec>? Requirements { get; init; }

        /// <summary>Internal compliance limit c̄_l = factor · c_l(solid design space) when no displacement limit is given.</summary>
        public double ComplianceLimitFactor { get; init; } = 2.5;

        /// <summary>Self-weight is always on; load cases without GravityMmS2 get <see cref="DefaultGravityMmS2"/> against the build direction.</summary>
        public bool SelfWeight { get; init; } = true;

        /// <summary>Robust minimum-thickness formulation (eroded design for the mechanics once β is on).</summary>
        public bool RobustMinimumThickness { get; init; } = true;

        /// <summary>Threshold η_E of the eroded design.</summary>
        public double ErodedEta { get; init; } = 0.75;

        /// <summary>Final SIMP penalty (continuation 1 → p in steps of 0.5).</summary>
        public double Penalty { get; init; } = 3.0;

        /// <summary>β continuation after the penalty (off → 2 → 4 → 8).</summary>
        public IReadOnlyList<double> BetaSchedule { get; init; } = new[] { 2.0, 4.0, 8.0 };

        /// <summary>Iterations per continuation stage before the next step is forced.</summary>
        public int StageIterations { get; init; } = 8;

        /// <summary>Iteration cap (hitting it = "not converged").</summary>
        public int MaxIterations { get; init; } = 150;

        /// <summary>
        /// Largest design change for convergence, measured on x or on the printed density ξ (whichever is smaller: with β on,
        /// x drifts inside saturated projection regions without changing the printed design).
        /// </summary>
        public double ConvergenceTolerance { get; init; } = 0.02;

        /// <summary>Allowed requirement violation (0.5 %).</summary>
        public double RequirementTolerance { get; init; } = 0.005;

        /// <summary>κ update interval of the robust formulation (iterations).</summary>
        public int KappaUpdateInterval { get; init; } = 4;

        /// <summary>Damping of the κ update: κ_new = (1 − d) κ_old + d · ratio.</summary>
        public double KappaDamping { get; init; } = 0.5;

        /// <summary>Spike check: largest share of solid voxels in one-voxel-thin features (%).</summary>
        public double MaxThinFeaturePercent { get; init; } = 5.0;

        /// <summary>Earlier printed design ξ^prev (active voxel order) for a clearly different alternative (C.8).</summary>
        public double[]? PreviousPrintedDensity { get; init; }

        public double RepulsionMu { get; init; } = DefaultRepulsionMu;

        // --- WP 7.5-FEM.2B: CalculiX → grower feedback ---

        /// <summary>Default β at which a warm start re-enters the continuation (plan §WP 7.5-FEM.2B: keep p = 3, set β back to 2).</summary>
        public const double DefaultWarmStartBeta = 2.0;

        /// <summary>
        /// Warm start (WP 7.5-FEM.2B): design variables x of an earlier run (active voxel order of the same grid, e.g. from
        /// <c>VoxelDensityField.DesignVariableX</c>). The early penalty stages are skipped (p = <see cref="Penalty"/>), the β
        /// continuation restarts at <see cref="WarmStartBeta"/> and the run uses a fresh MMA optimizer (no asymptote history).
        /// </summary>
        public double[]? InitialDesignX { get; init; }

        /// <summary>β at which a warm start re-enters the continuation (default 2 → 4 → 8).</summary>
        public double WarmStartBeta { get; init; } = DefaultWarmStartBeta;

        /// <summary>
        /// Feedback scale of every compliance limit c̄_l (internal and explicit). Below 1 tightens, above 1 relaxes. When a
        /// load case has no compliance requirement (only a displacement limit) and the scale is below 1, the internal limit
        /// <see cref="ComplianceLimitFactor"/> · scale · c_l(solid) is added so a CalculiX strength deficit still tightens the design.
        /// </summary>
        public double ComplianceLimitScale { get; init; } = 1.0;

        /// <summary>Feedback scale of every displacement limit (calibrated by the grower / CalculiX model-error ratio).</summary>
        public double DisplacementLimitScale { get; init; } = 1.0;

        /// <summary>
        /// Local reinforcement spheres (world mm). Every free design voxel whose centre lies within the radius is fixed to solid
        /// (NonDesign, x = 1) for this run; voxels outside the design space (FluidVoid, KeepOut) are never touched.
        /// </summary>
        public IReadOnlyList<(double X, double Y, double Z, double RadiusMm)>? ReinforcementRegions { get; init; }

        /// <summary>Relative FCG tolerance inside the loop (final evaluation: 10⁻⁶).</summary>
        public double SolverTolerance { get; init; } = MultigridSolverOptions.LoopTolerance;

        /// <summary>Relative FCG tolerance of the final 0/1 evaluation.</summary>
        public double FinalSolverTolerance { get; init; } = MultigridSolverOptions.FinalTolerance;

        /// <summary>RAM budget (GB) for the memory forecast of the derived voxel size.</summary>
        public double? MaxRamGb { get; init; }

        /// <summary>Thread count (≤ 0: all logical processors).</summary>
        public int MaxDegreeOfParallelism { get; init; } = -1;

        /// <summary>Optional progress log.</summary>
        public Action<string>? Log { get; init; }

        internal bool HasPrinter => !string.IsNullOrWhiteSpace(PrinterProcess);
    }

    /// <summary>Derived grower settings (WP 7.5-FEM.2 §E) with the reasons, for the log and the print sheet.</summary>
    public sealed record GrowerDerivedSettings(
        double MinMemberSizeMm,
        string MinMemberSizeSource,
        double FilterRadiusMm,
        double VoxelSizeMm,
        double ProposedVoxelSizeMm,
        string VoxelSizeSource,
        double BridgeLengthMm,
        double PredictedMemoryGb,
        IReadOnlyList<string> Notes);

    /// <summary>
    /// Derived defaults of WP 7.5-FEM.2 §E:
    /// <list type="bullet">
    /// <item>d_min: FDM 5 line widths (0.42 mm → 2.1 mm), metal LPBF 1 mm, printer-independent 1 % of the largest design-space
    /// dimension; an explicit value always wins;</item>
    /// <item>R = d_min; proposed h = min(d_min / 3, t_min,NonDesign / 2);</item>
    /// <item>memory forecast against MaxRamGb: with a printer or explicit values stop and state the memory needed;
    /// printer-independent increase d_min until it fits and report it;</item>
    /// <item>L_br: FDM 5 mm, LPBF / no printer 0.</item>
    /// </list>
    /// </summary>
    public static class GrowerDerivedDefaults
    {
        /// <summary>Peak memory per voxel of the bounding box (from the C.10 prototype: 358 k voxels ≈ 0.8 GB).</summary>
        public const double BytesPerVoxel = 2500.0;

        /// <summary>Fixed memory offset in GB (runtime, element matrices, coarse levels).</summary>
        public const double BaseMemoryGb = 0.15;

        public const double FdmLineWidthsPerMember = 5.0;
        public const double LpbfMinMemberMm = 1.0;
        public const double PrinterIndependentFraction = 0.01;
        public const double FdmBridgeLengthMm = 5.0;

        /// <summary>Memory forecast (GB) for a bounding box of <paramref name="boxSizeMm"/> at voxel size <paramref name="h"/>.</summary>
        public static double PredictMemoryGb(IReadOnlyList<double> boxSizeMm, double h)
        {
            double voxels = 1.0;
            for (int d = 0; d < 3; d++) voxels *= Math.Max(1.0, Math.Ceiling(boxSizeMm[d] / h - 1e-9));
            return BaseMemoryGb + voxels * BytesPerVoxel / 1e9;
        }

        /// <summary>
        /// Derives d_min, R, h, L_br for a design space with build-frame bounding box <paramref name="boxSizeMm"/> (mm) and the
        /// thinnest NonDesign wall <paramref name="minNonDesignWallMm"/> (null = none).
        /// </summary>
        public static GrowerDerivedSettings Derive(GrowerConfig config, IReadOnlyList<double> boxSizeMm, double? minNonDesignWallMm = null)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(boxSizeMm);
            if (boxSizeMm.Count != 3) throw new ArgumentException("Box size must have 3 entries.", nameof(boxSizeMm));
            var notes = new List<string>();
            string? process = config.PrinterProcess?.Trim();
            bool fdm = string.Equals(process, PrinterProcesses.Fdm, StringComparison.OrdinalIgnoreCase);
            bool lpbf = string.Equals(process, PrinterProcesses.MetalLpbf, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(process) && !fdm && !lpbf)
                throw new InvalidOperationException($"[CONFIG] Unknown PrinterProcess '{process}' (expected '{PrinterProcesses.Fdm}' or '{PrinterProcesses.MetalLpbf}').");

            double largest = Math.Max(boxSizeMm[0], Math.Max(boxSizeMm[1], boxSizeMm[2]));
            double dMin;
            string dSource;
            bool dMinExplicit = config.MinMemberSizeMm.HasValue;
            if (dMinExplicit)
            {
                dMin = Positive(config.MinMemberSizeMm!.Value, "MinMemberSizeMm");
                dSource = "explicit MinMemberSizeMm";
            }
            else if (fdm)
            {
                double lw = Positive(config.LineWidthMm, "LineWidthMm");
                dMin = FdmLineWidthsPerMember * lw;
                dSource = Inv($"FDM: {FdmLineWidthsPerMember:G} line widths x {lw:G4} mm");
            }
            else if (lpbf)
            {
                dMin = LpbfMinMemberMm;
                dSource = "metal LPBF";
            }
            else
            {
                dMin = PrinterIndependentFraction * largest;
                dSource = Inv($"printer-independent: 1 % of the largest design-space dimension ({largest:G4} mm); check it against the actual printer");
            }

            double bridge = config.BridgeLengthMm ?? (fdm ? FdmBridgeLengthMm : 0.0);
            if (!double.IsFinite(bridge) || bridge < 0.0) throw new InvalidOperationException("[CONFIG] BridgeLengthMm must be finite and >= 0.");

            double n = Positive(config.VoxelsPerMinMember, "VoxelsPerMinMember");
            double proposed = Propose(dMin, minNonDesignWallMm, n);
            double h = config.VoxelSizeMm.HasValue ? Positive(config.VoxelSizeMm.Value, "VoxelSizeMm") : proposed;
            string hSource = config.VoxelSizeMm.HasValue ? "explicit VoxelSizeMm" : Inv($"proposal min(d_min/{n:G4}, t_min,NonDesign/2)");
            double mem = PredictMemoryGb(boxSizeMm, h);

            if (config.MaxRamGb is double budget && mem > budget)
            {
                bool fixedChoice = config.HasPrinter || dMinExplicit || config.VoxelSizeMm.HasValue;
                if (fixedChoice)
                    throw new InvalidOperationException(Inv(
                        $"[CONFIG] The grower needs about {mem:F1} GB at VoxelSizeMm = {h:G4} mm (d_min = {dMin:G4} mm, {dSource}), more than MaxRamGb = {budget:G4} GB. ")
                        + "Raise MaxRamGb, choose a coarser VoxelSizeMm or a larger minimum member size.");
                // printer-independent: grow d_min until the proposal fits
                double ndCap = minNonDesignWallMm is double t && t > 0.0 ? t / 2.0 : double.PositiveInfinity;
                double d = dMin;
                for (int i = 0; i < 200 && mem > budget; i++)
                {
                    d *= 1.05;
                    double hp = d / n;
                    if (hp > ndCap)
                        throw new InvalidOperationException(Inv(
                            $"[CONFIG] The thinnest NonDesign wall (t_min = {minNonDesignWallMm:G4} mm) needs VoxelSizeMm <= {ndCap:G4} mm, which needs about {PredictMemoryGb(boxSizeMm, ndCap):F1} GB (> MaxRamGb = {budget:G4} GB). Raise MaxRamGb."));
                    h = hp;
                    mem = PredictMemoryGb(boxSizeMm, h);
                }
                notes.Add(Inv($"d_min increased from {dMin:G4} mm to {d:G4} mm so the grower fits into MaxRamGb = {budget:G4} GB ({mem:F2} GB predicted)."));
                dMin = d;
                proposed = h;
                dSource += " (increased to fit MaxRamGb)";
            }

            double r = config.FilterRadiusMm.HasValue ? Positive(config.FilterRadiusMm.Value, "FilterRadiusMm") : dMin;
            if (h > dMin / 2.0)
                notes.Add(Inv($"VoxelSizeMm = {h:G4} mm resolves the minimum member size d_min = {dMin:G4} mm with fewer than 2 voxels (proposal {proposed:G4} mm)."));
            notes.Insert(0, Inv($"Derived grower settings: d_min = {dMin:G4} mm ({dSource}), R = {r:G4} mm, h = {h:G4} mm ({hSource}), L_br = {bridge:G4} mm, memory ~ {mem:F2} GB."));
            return new GrowerDerivedSettings(dMin, dSource, r, h, proposed, hSource, bridge, mem, notes);
        }

        /// <summary>Proposed voxel size min(d_min / n, t_min / 2) with n = <paramref name="voxelsPerMinMember"/> (default 3).</summary>
        public static double Propose(double minMemberSizeMm, double? minNonDesignWallMm, double voxelsPerMinMember = GrowerConfig.DefaultVoxelsPerMinMember)
        {
            double h = minMemberSizeMm / voxelsPerMinMember;
            if (minNonDesignWallMm is double t && t > 0.0 && double.IsFinite(t)) h = Math.Min(h, t / 2.0);
            return h;
        }

        private static double Positive(double v, string name)
        {
            if (!double.IsFinite(v) || v <= 0.0) throw new InvalidOperationException($"[CONFIG] {name} must be finite and > 0 (got {v.ToString(CultureInfo.InvariantCulture)}).");
            return v;
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
