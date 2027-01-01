using System;
using System.Collections.Generic;
using System.Linq;

using FluidForge.Core;

namespace FluidForge.Solvers.Su2
{
    /// <summary>
    /// Configuration options for the SU2 solver: fluid properties, reference values, CFL control,
    /// and result metric mapping.
    /// Loaded from <c>src/projects/&lt;Name&gt;/solvers/su2.json</c> and injected via constructor.
    /// </summary>
    [NativeTool("SU2")]
    public class Su2SolverOptions : ICalibrationSolverOptions
    {
        // --- Fluid properties ---
        /// <summary>Fluid density in kg/m³ (1025 = seawater).</summary>
        [Setting(SettingKind.Native, "An operating point may override it.")]
        [NativeKey("current_config.cfg (SU2)", "FREESTREAM_DENSITY")]
        [NativeKey("current_config.cfg (SU2)", "INC_DENSITY_INIT")]
        public float Density { get; set; } = 1025.0f;
        /// <summary>Dynamic viscosity in Pa·s.</summary>
        [Setting(SettingKind.Native, "An operating point may override it.")]
        [NativeKey("current_config.cfg (SU2)", "MU_CONSTANT")]
        public float DynamicViscosity { get; set; } = 1.001e-3f;
        /// <summary>Turbulence model, e.g. SA or SST.</summary>
        [Setting(SettingKind.Derived, "Validated alias (e.g. SA, SST) written as the SU2 model name.")]
        [NativeKey("current_config.cfg (SU2)", "KIND_TURB_MODEL")]
        public string TurbulenceModel { get; set; } = "SA";
        /// <summary>
        /// Optional Spalart-Allmaras freestream viscosity ratio (<c>FREESTREAM_NU_FACTOR</c>,
        /// $\tilde{\nu}_\infty / \nu_\infty$). <c>null</c> (default) omits the key so SU2's built-in
        /// default applies; ignored when <see cref="TurbulenceModel"/> is not <c>"SA"</c>.
        /// </summary>
        [Setting(SettingKind.Native, "Only for SA; null omits the key.")]
        [NativeKey("current_config.cfg (SU2)", "FREESTREAM_NU_FACTOR")]
        public float? FreestreamNuFactor { get; set; } = null;
        /// <summary>Speed of sound in m/s — converts Mach number into a freestream velocity.</summary>
        [Setting(SettingKind.Derived, "Converts MachNumber into the inflow speed.")]
        [NativeKey("current_config.cfg (SU2)", "INC_VELOCITY_INIT")]
        public float SpeedOfSound { get; set; } = 343.2f;

        /// <summary>
        /// Freestream velocity in m/s. The solver is incompressible — Mach number has no physical
        /// meaning here and only served as an indirect way to specify velocity.
        /// <para>
        /// Default: <c>2.0</c> m/s, matching standard seawater (typical AUV cruise speed).
        /// When &gt; 0, this value is used directly and <c>MachNumber</c>/<c>SpeedOfSound</c> are ignored
        /// for freestream velocity. <c>0</c> = legacy path <c>MachNumber * SpeedOfSound</c>.
        /// </para>
        /// <para>
        /// Caution with the legacy path in water: <c>SpeedOfSound</c> defaults to the speed of sound
        /// in <b>air</b>; Mach 0.1 yields 34.3 m/s, which is unrealistic for an underwater vehicle.
        /// </para>
        /// </summary>
        [Setting(SettingKind.Derived, "Inflow speed, written as the velocity vector (with the angle of attack).")]
        [NativeKey("current_config.cfg (SU2)", "INC_VELOCITY_INIT")]
        public float FreestreamVelocity { get; set; } = 2.0f;

        // --- Dimensions & Angle of Attack ---
        /// <summary>
        /// Spatial dimension of the simulation: 3 (default, 3D volume mesh) or 2 (2D planar mesh).
        /// In 2D lift is along the y-axis; in 3D lift is along the z-axis.
        /// </summary>
        [Setting(SettingKind.Derived, "2 or 3: number of velocity components and 2D handling.")]
        [NativeKey("current_config.cfg (SU2)", "INC_VELOCITY_INIT")]
        public int Dimensions { get; set; } = 3;

        /// <summary>
        /// Angle of attack in degrees (alpha).
        /// Default: 0.0°. For alpha != 0, the velocity vector in FREESTREAM_VELOCITY and
        /// INC_VELOCITY_INIT is rotated (in the xy-plane for 2D, xz-plane for 3D).
        /// </summary>
        [Setting(SettingKind.Derived, "Rotates the inflow vector; AOA is written for rotated or 2D cases.")]
        [NativeKey("current_config.cfg (SU2)", "AOA")]
        [NativeKey("current_config.cfg (SU2)", "INC_VELOCITY_INIT")]
        public float AngleOfAttackDeg { get; set; } = 0.0f;

        /// <summary>
        /// Symmetry plane for 3D half-model simulations: <c>"None"</c> (default), <c>"Y0"</c>, or <c>"Z0"</c>.
        /// Emits <c>MARKER_SYM= ( Symmetry )</c> and halves <c>REF_AREA</c> when clipped from a full body.
        /// </summary>
        [Setting(SettingKind.Derived, "Half model: clips the geometry and adds the symmetry marker.")]
        [NativeKey("current_config.cfg (SU2)", "MARKER_SYM")]
        public string SymmetryPlane { get; set; } = "None";

        /// <summary>
        /// Optional multi-point operating conditions evaluated sequentially on the same mesh.
        /// When empty, the single-point <see cref="FreestreamVelocity"/> / <see cref="AngleOfAttackDeg"/> path runs.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Runs one SU2 case per operating point and combines the metrics.")]
        public List<OperatingPointOptions> OperatingPoints { get; set; } = new();

        // --- Reference values ---
        /// <summary>SU2 REF_LENGTH.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("current_config.cfg (SU2)", "REF_LENGTH")]
        public float ReferenceLength { get; set; } = 0.01f;

        /// <summary>
        /// Metric name in <c>ModelRecord.PassiveParameters</c> used to compute SU2 REF_AREA.
        /// The value is read in mm² and converted to m² (the entire framework uses mm).
        /// Projects using a different reference area name configure it here; if missing at runtime,
        /// <see cref="Su2Solver"/> logs a warning.
        /// </summary>
        [Setting(SettingKind.Derived, "Geometry metric used as reference area.")]
        [NativeKey("current_config.cfg (SU2)", "REF_AREA")]
        public string ReferenceAreaMetric { get; set; } = "FrontalArea";

        // --- Result metrics ---

        /// <summary>Code default for <see cref="ConvergenceField"/>.</summary>
        public const string DefaultConvergenceField = "DRAG";

        /// <summary>Code default for <see cref="HistoryOutput"/>.</summary>
        public static readonly string[] DefaultHistoryOutput = { "ITER", "RMS_RES", "AERO_COEFF" };

        /// <summary>
        /// Maps columns from SU2's <c>history.csv</c> into <see cref="ModelRecord"/>.
        /// <para>
        /// Keys are the names visible to the fitness function in <c>PassiveParameters</c>; values are
        /// column names in history.csv (<c>CD</c>, <c>CL</c>, <c>CSF</c>, <c>CMx</c>, <c>CMy</c>, <c>CMz</c>
        /// from <c>AERO_COEFF</c>). Adding lift is a single line in the project's su2.json.
        /// </para>
        /// <para>
        /// Default <c>{ "Drag" = "CD" }</c>. A layer that sets <c>ResultMetrics</c> <b>replaces</b> the
        /// default entirely: a project specifying only <c>{"Lift":"CL"}</c> gets exactly <c>Lift</c>.
        /// </para>
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Maps FluidForge metric names to SU2 history columns (e.g. Drag = CD).")]
        public Dictionary<string, string> ResultMetrics { get; set; } = new() { ["Drag"] = "CD" };

        /// <inheritdoc />
        IReadOnlyCollection<string> ICalibrationSolverOptions.MonitoredMetricNames
            => (IReadOnlyCollection<string>?)ResultMetrics?.Keys ?? Array.Empty<string>();

        /// <summary>
        /// SU2 <c>CONV_FIELD</c> — the quantities SU2 monitors for Cauchy convergence: one or more history fields
        /// separated by comma or space (e.g. <c>DRAG</c> or <c>DRAG, LIFT</c>; SU2 stops only when <b>all</b> have
        /// converged). <c>Auto</c> (default) or empty derives the list from <see cref="ResultMetrics"/>:
        /// <c>DRAG</c> for column <c>CD</c> and <c>LIFT</c> for column <c>CL</c>, otherwise
        /// <see cref="DefaultConvergenceField"/>.
        /// </summary>
        [Setting(SettingKind.Native, "Auto derives the fields from ResultMetrics (CD -> DRAG, CL -> LIFT).")]
        [NativeKey("current_config.cfg (SU2)", "CONV_FIELD")]
        public string ConvergenceField { get; set; } = AutoConvergenceField;

        /// <summary>Value of <see cref="ConvergenceField"/> that derives <c>CONV_FIELD</c> from <see cref="ResultMetrics"/>.</summary>
        public const string AutoConvergenceField = "Auto";

        /// <summary>
        /// Length in iterations of the long window for the linear-slope drift check
        /// (<c>0</c> disables it). Histories shorter than this window are judged by the short-window check only.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: window for the drift check.")]
        public int DriftWindowIterations { get; set; } = 1000;

        /// <summary>
        /// Allowed linear drift of a result metric per 1000 iterations, relative to the long-window mean
        /// (judged as <c>rtol * |mean| + atol</c>; default 2e-4 = 0.02 % per 1000 iterations).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: allowed relative slope per 1000 iterations.")]
        public float DriftSlopeRtolPer1000 { get; set; } = 2e-4f;

        /// <summary>
        /// Number of consecutive half-overlapping <see cref="DriftWindowIterations"/> windows that must be stationary
        /// before a run counts as plateaued (<see cref="Su2PlateauDetector.ShouldStopOnPlateau"/>).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: windows without progress before a plateau is accepted.")]
        public int PlateauConsecutiveWindows { get; set; } = 3;

        /// <summary>
        /// Plateau stop for steady runs: <c>0</c> (default) = off, SU2 runs in one block up to <c>Su2MaxIterations</c>.
        /// A positive value splits the run into blocks of this many iterations (continued via <c>RESTART_SOL</c>);
        /// after each full block <see cref="Su2PlateauDetector.ShouldStopOnPlateau"/> judges the stitched history and
        /// ends the run early once all result metrics are stationary. A Cauchy stop inside a block still ends the run
        /// as usual. Never shorter than <c>CauchyElements + 100</c> (otherwise Cauchy could not trigger inside a block);
        /// ignored for time-accurate and control runs and when <see cref="DriftWindowIterations"/> is <c>0</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: iterations per restart chunk.")]
        public int PlateauChunkIterations { get; set; } = 0;

        /// <summary>
        /// SU2 <c>HISTORY_OUTPUT</c> — column groups written by SU2 into history.csv.
        /// <c>AERO_COEFF</c> provides all aerodynamic coefficients. Empty list = unconfigured,
        /// falling back to <see cref="DefaultHistoryOutput"/>.
        /// </summary>
        [Setting(SettingKind.Native)]
        [NativeKey("current_config.cfg (SU2)", "HISTORY_OUTPUT")]
        public string[] HistoryOutput { get; set; } = (string[])DefaultHistoryOutput.Clone();

        /// <summary>
        /// Threshold for relative oscillation of a result metric over the Cauchy window
        /// (default: 0.05 = 5%). If (max - min) / |mean| exceeds this limit, the solver warns
        /// about potential unsteady flow.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Warns when the oscillation amplitude exceeds this fraction.")]
        public float OscillationWarnLimit { get; set; } = 0.05f;

        /// <summary>
        /// When <c>true</c> (default), a run whose metrics are still drifting monotonically in the tail
        /// window is marked as failed (<see cref="ModelRecord.SimulationFailed"/> = true). Runs that
        /// only oscillate (unsteady but statistically stationary) are not marked failed.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: unconverged runs count as failed.")]
        public bool TreatUnconvergedAsFailed { get; set; } = true;

        /// <summary>
        /// When <c>true</c> (default), a steady SU2 run that stops via the Cauchy criterion before
        /// <c>Su2MaxIterations</c> while still drifting systematically is automatically continued via
        /// <c>RESTART_SOL= YES</c> with a tighter <c>CONV_CAUCHY_EPS</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Restarts SU2 when the trailing window drifts.")]
        public bool AutoRestartOnDrift { get; set; } = true;

        /// <summary>
        /// Maximum number of automatic steady restart blocks per variant (<c>0</c> = disabled).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Maximum automatic restarts.")]
        public int MaxConvergenceRestarts { get; set; } = 3;

        /// <summary>
        /// How result metrics are aggregated from <c>history.csv</c>:
        /// <list type="bullet">
        ///   <item><c>"TailMean"</c> (default): mean of the tail window excluding startup transient.</item>
        ///   <item><c>"Last"</c>: value of the final row.</item>
        ///   <item><c>"CauchyWindowMean"</c>: mean over the last <c>CauchyElements</c> rows.</item>
        /// </list>
        /// An unknown value logs a warning and falls back to <c>"Last"</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "How FluidForge averages the reported metric over the trailing window.")]
        public string ResultAveraging { get; set; } = "TailMean";

        // --- CFL & numerical flux control ---
        /// <summary>
        /// Convective flow slope limiter for MUSCL reconstruction (<c>SLOPE_LIMITER_FLOW</c>).
        /// Default <c>"VENKATAKRISHNAN"</c>; e.g. <c>"NONE"</c>, <c>"VENKATAKRISHNAN"</c>,
        /// <c>"VENKATAKRISHNAN_WANG"</c>, <c>"BARTH_JESPERSEN"</c>, or <c>"VAN_ALBADA_EDGE"</c>.
        /// </summary>
        [Setting(SettingKind.Native, "Validated against the SU2 limiter names.")]
        [NativeKey("current_config.cfg (SU2)", "SLOPE_LIMITER_FLOW")]
        public string SlopeLimiterFlow { get; set; } = "VENKATAKRISHNAN";

        /// <summary>
        /// Venkatakrishnan limiter coefficient (<c>VENKAT_LIMITER_COEFF</c>) when
        /// <see cref="SlopeLimiterFlow"/> starts with <c>"VENKATAKRISHNAN"</c>.
        /// Must be finite and &gt; 0 (default <c>0.05f</c>).
        /// </summary>
        [Setting(SettingKind.Native)]
        [NativeKey("current_config.cfg (SU2)", "VENKAT_LIMITER_COEFF")]
        public float VenkatLimiterCoeff { get; set; } = 0.05f;

        [Setting(SettingKind.Native)]
        [NativeKey("current_config.cfg (SU2)", "CFL_NUMBER")]
        public float CflNumber { get; set; } = 5.0f;
        [Setting(SettingKind.Native)]
        [NativeKey("current_config.cfg (SU2)", "CFL_ADAPT")]
        public bool CflAdapt { get; set; } = true;
        /// <summary>CFL_ADAPT_PARAM: reduction factor.</summary>
        [Setting(SettingKind.Native, "First value of CFL_ADAPT_PARAM.")]
        [NativeKey("current_config.cfg (SU2)", "CFL_ADAPT_PARAM")]
        public float CflAdaptFactorDown { get; set; } = 0.5f;
        /// <summary>CFL_ADAPT_PARAM: growth factor.</summary>
        [Setting(SettingKind.Native, "Second value of CFL_ADAPT_PARAM.")]
        [NativeKey("current_config.cfg (SU2)", "CFL_ADAPT_PARAM")]
        public float CflAdaptFactorUp { get; set; } = 1.2f;
        /// <summary>CFL_ADAPT_PARAM: lower bound.</summary>
        [Setting(SettingKind.Native, "Third value of CFL_ADAPT_PARAM.")]
        [NativeKey("current_config.cfg (SU2)", "CFL_ADAPT_PARAM")]
        public float CflAdaptMin { get; set; } = 1.0f;
        /// <summary>CFL_ADAPT_PARAM: upper bound.</summary>
        [Setting(SettingKind.Native, "Fourth value of CFL_ADAPT_PARAM.")]
        [NativeKey("current_config.cfg (SU2)", "CFL_ADAPT_PARAM")]
        public float CflAdaptMax { get; set; } = 50.0f;

        // --- y+ target and boundary-layer check ---
        /// <summary>
        /// Target y+ for wall boundary-layer resolution (default 1.5 in 3D).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "y+ warning threshold (the wall cell height comes from gmsh.json).")]
        public float TargetYPlus { get; set; } = 1.5f;

        /// <summary>
        /// Warning multiplier for post-simulation y+ check (default 3.0).
        /// If the 95th percentile (P95) exceeds TargetYPlus * YPlusWarnFactor, the solver logs a warning.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Warns when y+ exceeds TargetYPlus times this factor.")]
        public float YPlusWarnFactor { get; set; } = 3.0f;

        // --- Time-accurate mode / URANS ---
        /// <summary>
        /// Settings for time-accurate simulations (URANS with dual time-stepping).
        /// </summary>
        [Setting(SettingKind.Derived, "Unsteady run: time step from TimeStep or the Strouhal estimate.")]
        [NativeKey("current_config.cfg (SU2)", "TIME_DOMAIN")]
        [NativeKey("current_config.cfg (SU2)", "TIME_STEP")]
        [NativeKey("current_config.cfg (SU2)", "TIME_ITER")]
        [NativeKey("current_config.cfg (SU2)", "INNER_ITER")]
        public Su2TimeDomainOptions TimeDomain { get; set; } = new();

        /// <summary>
        /// WP 7.5.5: run time limit in seconds for one SU2 process call (one restart block); <c>0</c> (default) = no timeout.
        /// A timed-out call is terminated with its whole process tree (including MPI ranks) and fails the variant. Omitted
        /// from serialized configs when <c>0</c> and excluded from the config fingerprint.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Run time limit in seconds for one SU2 process call; 0 = no timeout. Excluded from the config fingerprint.")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int TimeoutSeconds { get; set; } = 0;

        /// <summary>
        /// Creates a deep copy of the options (especially for temporary overrides such as angle of attack).
        /// </summary>
        public Su2SolverOptions Clone()
        {
            var copy = (Su2SolverOptions)MemberwiseClone();
            copy.ResultMetrics = new Dictionary<string, string>(ResultMetrics);
            copy.HistoryOutput = (string[])HistoryOutput.Clone();
            copy.OperatingPoints = OperatingPoints == null
                ? new List<OperatingPointOptions>()
                : OperatingPoints.Select(op => op == null ? new OperatingPointOptions() : new OperatingPointOptions
                {
                    Name = op.Name,
                    Velocity = op.Velocity,
                    AngleOfAttackDeg = op.AngleOfAttackDeg,
                    Weight = op.Weight
                }).ToList();
            return copy;
        }
    }

    /// <summary>
    /// Single operating point in a multi-point SU2 evaluation (<see cref="Su2SolverOptions.OperatingPoints"/>).
    /// </summary>
    public sealed class OperatingPointOptions
    {
        /// <summary>Optional display label (e.g. <c>"CruiseLow"</c>).</summary>
        public string Name { get; set; } = "";

        /// <summary>Optional freestream velocity in m/s; <c>null</c> inherits <see cref="Su2SolverOptions.FreestreamVelocity"/>.</summary>
        public float? Velocity { get; set; }

        /// <summary>Angle of attack in degrees for this operating point.</summary>
        public float AngleOfAttackDeg { get; set; } = 0.0f;

        /// <summary>Positive aggregation weight for objective/metric averaging (normalized automatically).</summary>
        public float Weight { get; set; } = 1.0f;
    }

    /// <summary>
    /// Options for time-accurate CFD runs with SU2 (URANS, dual time-stepping).
    /// </summary>
    public class Su2TimeDomainOptions
    {
        /// <summary>Enable time-accurate simulation (URANS, dual time-stepping).</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>Physical time step in seconds (0 = automatic from StrouhalEstimate and StepsPerPeriod).</summary>
        public float TimeStep { get; set; } = 0.0f;

        /// <summary>
        /// Time steps per vortex-shedding period when TimeStep = 0 (default 50).
        /// </summary>
        public int StepsPerPeriod { get; set; } = 50;

        /// <summary>Estimated Strouhal number f = St * U / L for automatic time-step sizing.</summary>
        public float StrouhalEstimate { get; set; } = 0.2f;

        /// <summary>
        /// Number of physical time steps to execute (counted in addition to <see cref="RestartIteration"/>
        /// when restarting from a steady solution). Default 1000 = 20 periods at 50 steps per period.
        /// </summary>
        public int TimeIterations { get; set; } = 1000;

        /// <summary>Number of inner pseudo-time iterations per physical time step (INNER_ITER).</summary>
        public int InnerIterations { get; set; } = 30;

        /// <summary>
        /// Fraction of time steps after which time-averaging starts (WINDOW_START_ITER). 0.5 over 20 periods =
        /// average over the final 10 periods.
        /// </summary>
        public float AveragingStartFraction { get; set; } = 0.5f;

        /// <summary>
        /// Restart from a steady solution: 0 = start from freestream, 2 = start from
        /// <c>restart_00000.dat</c> and <c>restart_00001.dat</c> (SU2 requires two time levels for 2nd order).
        /// Recheck prepares these files from the steady run and sets this value automatically.
        /// </summary>
        public int RestartIteration { get; set; } = 0;
    }
}
