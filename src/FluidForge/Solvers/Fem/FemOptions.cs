using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemAnalysisType
    {
        StaticLinear,
        Buckling,
        Frequency,
        Thermal,
        ThermoMechanical
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemMaterialModel
    {
        /// <summary>Automatically activates <see cref="OrthotropicFdm"/> for FDM materials with build-direction layer properties and <see cref="IsotropicLinear"/> otherwise.</summary>
        Auto,
        IsotropicLinear,
        OrthotropicFdm,
        Plasticity
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemLoadSource
    {
        Fixed,
        CfdSurfacePressureField
    }

    /// <summary>Linear equation solver of CalculiX (<c>*STATIC, SOLVER=...</c>).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemEquationSolver
    {
        /// <summary>SPOOLES up to <see cref="FemOptions.IterativeSolverMinEquations"/> equations, iterative Cholesky above (falls back to SPOOLES if it does not converge).</summary>
        Auto,
        /// <summary>Direct sparse SPOOLES (single solver thread; memory and time grow strongly with model size).</summary>
        Spooles,
        /// <summary>Preconditioned conjugate gradients with incomplete Cholesky (low memory; ccx-internal tolerance).</summary>
        IterativeCholesky,
        /// <summary>Parallel direct PaStiX solver (requires a PaStiX-linked ccx, e.g. <c>ccx_pastix</c>; fails fast if unavailable).</summary>
        Pastix,
        /// <summary>Parallel direct PARDISO solver (requires a PARDISO/MKL-linked ccx, e.g. <c>ccx_pardiso</c>; fails fast if unavailable).</summary>
        Pardiso
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemBoundaryConditionType
    {
        Fixed,
        Pinned,
        Sliding,
        TotalForce,
        Pressure,
        /// <summary>Free moment <see cref="FemBoundaryConditionSpec.MomentNm"/> on the zone faces via a CalculiX distributing coupling.</summary>
        Moment,
        /// <summary>Force <see cref="FemBoundaryConditionSpec.ForceN"/> acting at <see cref="FemBoundaryConditionSpec.ReferencePointMm"/>, distributed to the zone faces (distributing coupling).</summary>
        RemoteForce
    }

    /// <summary>What the FEM mesher does when a mesh would exceed <see cref="FemOptions.MaxElements"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ElementBudgetPolicy
    {
        /// <summary>Reject the variant with <c>FemTooManyElements</c>.</summary>
        Fail,
        /// <summary>
        /// Coarsen to the finest element size that fits the budget, but never below one element through the minimum wall
        /// thickness (<c>FemTooManyElements</c> then). Marked with <c>Fem_BudgetCapped = 1</c>.
        /// </summary>
        ScaleToFit
    }

    /// <summary>
    /// Effective resolved linear-elastic material properties in SI-mm units
    /// (MPa, kg/m³), supporting both isotropic (<see cref="FemMaterialModel.IsotropicLinear"/>) and
    /// transversely isotropic FDM orthotropic (<see cref="FemMaterialModel.OrthotropicFdm"/>) models,
    /// with the provenance of the values.
    /// </summary>
    public sealed record ResolvedFemMaterial(
        string Name,
        FemMaterialModel Model,
        double YoungsModulusMPa,
        double PoissonsRatio,
        double DensityKgM3,
        double YieldStrengthMPa)
    {
        /// <summary>Density in CalculiX SI-mm unit system (tonne/mm³ = kg/m³ × 1e-12).</summary>
        public double DensityTonnePerMm3 => DensityKgM3 * 1e-12;

        /// <summary>Material condition of the library entry (e.g. "LPBF as-built", "FDM Z"); "Custom" for user values.</summary>
        public string Condition { get; init; } = "Custom";

        /// <summary>Datasheet/standard the values come from; "user-defined" for custom values.</summary>
        public string Source { get; init; } = "user-defined";

        /// <summary>Build-direction (local 3-axis) Young's modulus E_z in MPa (required for <see cref="FemMaterialModel.OrthotropicFdm"/>).</summary>
        public double? YoungsModulusZMPa { get; init; }

        /// <summary>Out-of-plane interlayer shear modulus G_xz = G_yz in MPa (required for <see cref="FemMaterialModel.OrthotropicFdm"/>).</summary>
        public double? ShearModulusXZMPa { get; init; }

        /// <summary>Out-of-plane Poisson's ratio ν_xz = ν_yz (required for <see cref="FemMaterialModel.OrthotropicFdm"/>).</summary>
        public double? PoissonsRatioXZ { get; init; }

        /// <summary>In-plane shear modulus G_12 = E_1 / (2 (1 + ν_12)) in MPa (populated for <see cref="FemMaterialModel.OrthotropicFdm"/>).</summary>
        public double? ShearModulusXYMPa { get; init; }

        /// <summary>Normalized unit build direction vector (local 3-axis); defaults to [0, 0, 1].</summary>
        public double[] BuildDirection { get; init; } = new[] { 0.0, 0.0, 1.0 };

        /// <summary>Optional build-direction (interlayer) tensile design strength in MPa for <c>Fem_MinInterlayerSafetyFactor</c>.</summary>
        public double? YieldStrengthZMPa { get; init; }
    }

    /// <summary>
    /// Configurable material specification supporting curated <see cref="MaterialLibrary"/> presets
    /// with optional per-property overrides.
    /// </summary>
    public sealed class FemMaterialOptions
    {
        /// <summary>Library entry (e.g. <c>AlSi10Mg_LPBF_StressRelieved</c>, <c>PLA_FDM_Z</c>). Null = fully custom material.</summary>
        public string? Preset { get; set; }

        /// <summary>Optional display name for decks and reports. Effective name = <c>Name ?? Preset ?? "CustomMaterial"</c>.</summary>
        public string? Name { get; set; }

        public FemMaterialModel Model { get; set; } = FemMaterialModel.Auto;
        public double? YoungsModulusMPa { get; set; }
        public double? PoissonsRatio { get; set; }
        public double? DensityKgM3 { get; set; }

        /// <summary>
        /// Design strength in MPa used for the safety factor (0.2 % proof stress for metals; for polymers a design
        /// tensile strength — see <see cref="YieldStrengthZMPa"/> and <see cref="FemMaterialModel.OrthotropicFdm"/> for FDM anisotropy).
        /// </summary>
        public double? YieldStrengthMPa { get; set; }

        /// <summary>Optional build-direction (Z / local 3-axis) Young's modulus E_z in MPa (required when <see cref="Model"/> is <see cref="FemMaterialModel.OrthotropicFdm"/> and not provided by the preset).</summary>
        public double? YoungsModulusZMPa { get; set; }

        /// <summary>Optional out-of-plane interlayer shear modulus G_xz = G_yz in MPa (required when <see cref="Model"/> is <see cref="FemMaterialModel.OrthotropicFdm"/> and not provided by the preset).</summary>
        public double? ShearModulusXZMPa { get; set; }

        /// <summary>Optional out-of-plane Poisson's ratio ν_xz = ν_yz (required when <see cref="Model"/> is <see cref="FemMaterialModel.OrthotropicFdm"/> and not provided by the preset).</summary>
        public double? PoissonsRatioXZ { get; set; }

        /// <summary>Optional build direction vector [bx, by, bz] (normalized internally; defaults to [0, 0, 1]). Defines local 3-axis for <see cref="FemMaterialModel.OrthotropicFdm"/> and normal direction for <c>Fem_MaxBuildDirStressMPa</c>.</summary>
        public double[]? BuildDirection { get; set; }

        /// <summary>Optional build-direction (interlayer) tensile design strength in MPa used for <c>Fem_MinInterlayerSafetyFactor</c>.</summary>
        public double? YieldStrengthZMPa { get; set; }

        /// <summary>
        /// Resolves effective material properties by starting from <see cref="Preset"/> and applying any explicit
        /// numeric overrides. Without a preset all four base properties must be given; a missing property is a
        /// <c>[CONFIG]</c> error (it is never silently completed with another material's value).
        /// For <see cref="FemMaterialModel.OrthotropicFdm"/>, enforces thermodynamic positive-definiteness of the
        /// transversely isotropic stiffness tensor.
        /// </summary>
        public ResolvedFemMaterial ResolveEffective()
        {
            MaterialSpec? baseSpec = null;

            if (!string.IsNullOrWhiteSpace(Preset))
            {
                if (!MaterialLibrary.TryGet(Preset, out baseSpec))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] Unknown FEM material preset '{Preset}'. Available presets: {string.Join(", ", MaterialLibrary.Names)}.");
                }
            }
            else
            {
                var missing = new List<string>();
                if (YoungsModulusMPa == null) missing.Add(nameof(YoungsModulusMPa));
                if (PoissonsRatio == null) missing.Add(nameof(PoissonsRatio));
                if (DensityKgM3 == null) missing.Add(nameof(DensityKgM3));
                if (YieldStrengthMPa == null) missing.Add(nameof(YieldStrengthMPa));
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM material '{Name ?? "CustomMaterial"}' has no 'Preset' and is missing {string.Join(", ", missing)}. "
                        + $"Either set 'Material.Preset' to a library entry ({string.Join(", ", MaterialLibrary.Names)}) "
                        + "or give all four properties (YoungsModulusMPa, PoissonsRatio, DensityKgM3, YieldStrengthMPa).");
                }
            }

            string effectiveName = !string.IsNullOrWhiteSpace(Name)
                ? Name.Trim()
                : (baseSpec?.Name ?? "CustomMaterial");

            double e = YoungsModulusMPa ?? baseSpec!.YoungsModulusMPa;
            double nu = PoissonsRatio ?? baseSpec!.PoissonsRatio;
            double rho = DensityKgM3 ?? baseSpec!.DensityKgM3;
            double yield = YieldStrengthMPa ?? baseSpec!.YieldStrengthMPa;

            if (!double.IsFinite(e) || e <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Material YoungsModulusMPa must be > 0 (got {e}).");
            if (!double.IsFinite(rho) || rho <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Material DensityKgM3 must be > 0 (got {rho}).");
            if (!double.IsFinite(yield) || yield <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Material YieldStrengthMPa must be > 0 (got {yield}).");

            double[] unitBuildDir;
            if (BuildDirection != null)
            {
                if (!FemOptions.IsFiniteVector3(BuildDirection))
                    throw new InvalidOperationException($"[CONFIG] Material '{effectiveName}': BuildDirection must be a finite vector [bx, by, bz].");
                double norm = FemOptions.Norm(BuildDirection);
                if (norm < 1e-12)
                    throw new InvalidOperationException($"[CONFIG] Material '{effectiveName}': BuildDirection must be non-zero.");
                unitBuildDir = new[] { BuildDirection[0] / norm, BuildDirection[1] / norm, BuildDirection[2] / norm };
            }
            else
            {
                unitBuildDir = new[] { 0.0, 0.0, 1.0 };
            }

            double? yieldZ = YieldStrengthZMPa ?? baseSpec?.YieldStrengthZMPa;
            if (yieldZ.HasValue && (!double.IsFinite(yieldZ.Value) || yieldZ.Value <= 0.0))
                throw new InvalidOperationException($"[CONFIG] Material YieldStrengthZMPa must be finite and > 0 (got {yieldZ.Value}).");

            double? ez = YoungsModulusZMPa ?? baseSpec?.YoungsModulusZMPa;
            double? gxz = ShearModulusXZMPa ?? baseSpec?.ShearModulusXZMPa;
            double? nuxz = PoissonsRatioXZ ?? baseSpec?.PoissonsRatioXZ;
            double? g12 = null;

            FemMaterialModel effectiveModel = Model;
            if (effectiveModel == FemMaterialModel.Auto)
            {
                bool hasFdmLayerData = (yieldZ.HasValue
                        || (baseSpec != null && baseSpec.Condition.StartsWith("FDM", StringComparison.OrdinalIgnoreCase)))
                    && ez.HasValue && gxz.HasValue && nuxz.HasValue;
                effectiveModel = hasFdmLayerData ? FemMaterialModel.OrthotropicFdm : FemMaterialModel.IsotropicLinear;
            }

            if (effectiveModel == FemMaterialModel.OrthotropicFdm)
            {
                var missingOrtho = new List<string>();
                if (!ez.HasValue) missingOrtho.Add(nameof(YoungsModulusZMPa));
                if (!gxz.HasValue) missingOrtho.Add(nameof(ShearModulusXZMPa));
                if (!nuxz.HasValue) missingOrtho.Add(nameof(PoissonsRatioXZ));
                if (missingOrtho.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] OrthotropicFdm material '{effectiveName}' is missing required orthotropic properties: {string.Join(", ", missingOrtho)}.");
                }

                double e3 = ez!.Value;
                double g13 = gxz!.Value;
                double nu13 = nuxz!.Value;

                if (!double.IsFinite(e3) || e3 <= 0.0)
                    throw new InvalidOperationException($"[CONFIG] Material YoungsModulusZMPa must be finite and > 0 (got {e3}).");
                if (!double.IsFinite(g13) || g13 <= 0.0)
                    throw new InvalidOperationException($"[CONFIG] Material ShearModulusXZMPa must be finite and > 0 (got {g13}).");
                if (!double.IsFinite(nu) || Math.Abs(nu) >= 1.0)
                    throw new InvalidOperationException($"[CONFIG] OrthotropicFdm Material PoissonsRatio (nu12) must satisfy |nu12| < 1 (got {nu}).");
                if (!double.IsFinite(nu13))
                    throw new InvalidOperationException($"[CONFIG] Material PoissonsRatioXZ must be finite (got {nu13}).");

                double g12Val = e / (2.0 * (1.0 + nu));
                if (!double.IsFinite(g12Val) || g12Val <= 0.0)
                    throw new InvalidOperationException($"[CONFIG] OrthotropicFdm Material in-plane shear modulus G12 must be > 0 (got {g12Val}).");
                g12 = g12Val;

                // Exact thermodynamic positive-definiteness condition for a transversely isotropic stiffness tensor:
                // E1 > 0, E3 > 0, G12 > 0, G13 > 0, |nu12| < 1, and 1 - nu12 - 2 * nu13 * nu31 > 0 with nu31 = nu13 * (E3 / E1).
                double nu31 = nu13 * (e3 / e);
                double detFactor = 1.0 - nu - 2.0 * nu13 * nu31;
                if (!double.IsFinite(detFactor) || detFactor <= 0.0)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] OrthotropicFdm material '{effectiveName}' violates thermodynamic positive-definiteness: "
                        + FormattableString.Invariant($"1 - nu12 - 2*nu13*nu31 = {detFactor:G6} <= 0 ")
                        + FormattableString.Invariant($"(E1={e:G6}, E3={e3:G6}, nu12={nu:G6}, nu13={nu13:G6}, nu31={nu31:G6})."));
                }
            }
            else
            {
                if (!double.IsFinite(nu) || nu < 0.0 || nu >= 0.5)
                    throw new InvalidOperationException($"[CONFIG] Material PoissonsRatio must be in [0, 0.5) (got {nu}).");
            }

            bool anyOverride = YoungsModulusMPa != null || PoissonsRatio != null || DensityKgM3 != null || YieldStrengthMPa != null
                || YoungsModulusZMPa != null || ShearModulusXZMPa != null || PoissonsRatioXZ != null || YieldStrengthZMPa != null || BuildDirection != null;
            string condition = baseSpec == null ? "Custom" : (anyOverride ? baseSpec.Condition + " (with user overrides)" : baseSpec.Condition);
            string source = baseSpec == null ? "user-defined" : (anyOverride ? baseSpec.Source + "; overridden by user values" : baseSpec.Source);

            return new ResolvedFemMaterial(effectiveName, effectiveModel, e, nu, rho, yield)
            {
                Condition = condition,
                Source = source,
                YoungsModulusZMPa = ez,
                ShearModulusXZMPa = gxz,
                PoissonsRatioXZ = nuxz,
                ShearModulusXYMPa = g12,
                BuildDirection = unitBuildDir,
                YieldStrengthZMPa = yieldZ
            };
        }
    }

    /// <summary>
    /// Declarative structural boundary condition bound to a named <c>BoundaryZoneSpec</c>.
    /// </summary>
    public sealed class FemBoundaryConditionSpec
    {
        public string Zone { get; set; } = "";
        public FemBoundaryConditionType Type { get; set; } = FemBoundaryConditionType.Fixed;
        public FemLoadSource LoadSource { get; set; } = FemLoadSource.Fixed;
        public double[]? ForceN { get; set; }
        public double PressureMPa { get; set; } = 0.0;
        public double[]? SlideNormal { get; set; }

        /// <summary>Moment vector [Mx, My, Mz] in N·m for <see cref="FemBoundaryConditionType.Moment"/> (written as N·mm to the deck).</summary>
        public double[]? MomentNm { get; set; }

        /// <summary>
        /// Reference point [x, y, z] in mm of a <see cref="FemBoundaryConditionType.RemoteForce"/> (point of application) or
        /// <see cref="FemBoundaryConditionType.Moment"/>. Null = area centroid of the zone faces.
        /// </summary>
        public double[]? ReferencePointMm { get; set; }

        /// <summary>
        /// Load from upstream metrics of the same candidate (Phase 5.1 WP8, e.g. a CFD drag coefficient or pressure drop).
        /// TotalForce: ForceN = <see cref="ForceDirection"/> (normalized) × <see cref="LoadMetricScale"/> × Π metrics.
        /// Pressure: PressureMPa (constant part) + <see cref="LoadMetricScale"/> × Π metrics.
        /// A missing or non-finite metric is an error (the stage that produces it must run first).
        /// </summary>
        public string[]? LoadFromMetrics { get; set; }

        /// <summary>Constant factor of <see cref="LoadFromMetrics"/> (documented physics and unit conversion).</summary>
        public double LoadMetricScale { get; set; } = 1.0;

        /// <summary>Direction of a metric-derived TotalForce (normalized internally).</summary>
        public double[]? ForceDirection { get; set; }

        /// <summary>
        /// Explicit path to a <c>SurfacePressureField</c> CSV file when <see cref="LoadSource"/> is
        /// <see cref="FemLoadSource.CfdSurfacePressureField"/>. When null/empty, the path is resolved from
        /// <see cref="PressureFieldArtifactKey"/> in <c>ModelRecord.Artifacts</c>.
        /// </summary>
        public string? PressureFieldPath { get; set; }

        /// <summary>
        /// Artifact key in <c>ModelRecord.Artifacts</c> used to locate the CFD surface pressure CSV when
        /// <see cref="LoadSource"/> is <see cref="FemLoadSource.CfdSurfacePressureField"/> and
        /// <see cref="PressureFieldPath"/> is not set (default <c>"field.cfd.wall_pressure"</c>).
        /// </summary>
        public string PressureFieldArtifactKey { get; set; } = "field.cfd.wall_pressure";

        /// <summary>
        /// Dimensionless multiplier applied to the mapped CFD gauge pressure field (default <c>1.0</c>, e.g. for load factors).
        /// </summary>
        public double PressureFieldScale { get; set; } = 1.0;

        /// <summary>
        /// Maximum allowed relative resultant force and moment conservation error for CFD → FEM pressure mapping
        /// (<c>&gt; 0</c> and <c>&lt;= 0.1</c>; default <c>0.01</c> = 1%). Exceeding this fails with <c>FemPressureMappingMismatch</c>.
        /// </summary>
        public double PressureFieldMaxForceError { get; set; } = 0.01;

        /// <summary>True for displacement supports (<c>Fixed</c>, <c>Pinned</c>, <c>Sliding</c>).</summary>
        internal bool IsSupport
            => Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned or FemBoundaryConditionType.Sliding;

        /// <summary>True for loads applied through a distributing coupling (<c>Moment</c>, <c>RemoteForce</c>).</summary>
        internal bool IsCoupling
            => Type is FemBoundaryConditionType.Moment or FemBoundaryConditionType.RemoteForce;
    }

    /// <summary>
    /// Centrifugal body load b(x) = ρ ω² r⊥(x) of a part rotating at constant speed about a fixed axis
    /// (CalculiX <c>*DLOAD, CENTRIF</c>).
    /// </summary>
    public sealed class FemCentrifugalSpec
    {
        /// <summary>Rotational speed in revolutions per minute (≥ 0; 0 disables the load).</summary>
        public double Rpm { get; set; }

        /// <summary>A point on the rotation axis in mm.</summary>
        public double[] AxisOriginMm { get; set; } = new[] { 0.0, 0.0, 0.0 };

        /// <summary>Direction of the rotation axis (normalized internally).</summary>
        public double[] AxisDirection { get; set; } = new[] { 0.0, 0.0, 1.0 };

        /// <summary>ω² in (rad/s)² with ω = 2π · Rpm / 60.</summary>
        public double ComputeOmegaSquared()
        {
            double omega = 2.0 * Math.PI * Rpm / 60.0;
            return omega * omega;
        }

        /// <summary>Unit vector of <see cref="AxisDirection"/>.</summary>
        public double[] GetUnitAxis()
        {
            double n = FemOptions.Norm(AxisDirection);
            return new[] { AxisDirection[0] / n, AxisDirection[1] / n, AxisDirection[2] / n };
        }

        /// <summary>Throws a <c>[CONFIG]</c> error for an invalid speed or axis.</summary>
        public void Validate(string context)
        {
            if (!double.IsFinite(Rpm) || Rpm < 0.0)
                throw new InvalidOperationException($"[CONFIG] {context}: Centrifugal.Rpm must be finite and >= 0 (got {Rpm}).");
            if (!FemOptions.IsFiniteVector3(AxisOriginMm))
                throw new InvalidOperationException($"[CONFIG] {context}: Centrifugal.AxisOriginMm must be a finite vector [x, y, z] in mm.");
            if (!FemOptions.IsFiniteVector3(AxisDirection) || FemOptions.Norm(AxisDirection) < 1e-12)
                throw new InvalidOperationException($"[CONFIG] {context}: Centrifugal.AxisDirection must be a finite, non-zero vector [x, y, z].");
        }
    }

    /// <summary>
    /// One load case of <see cref="FemOptions.LoadCases"/>: a complete set of supports and loads. All load cases are
    /// solved on the same mesh (one CalculiX <c>*STEP</c> each) and are independent of each other (not superposed).
    /// </summary>
    public sealed class FemLoadCaseSpec
    {
        /// <summary>Unique name; also used in the metric names <c>Fem_LC_&lt;Name&gt;_*</c> (non-alphanumeric characters become <c>_</c>).</summary>
        public string Name { get; set; } = "Default";

        /// <summary>Weight of the compliance in the multi-load SIMP objective Σ w·c (&gt; 0). No effect in CalculiX.</summary>
        public double Weight { get; set; } = 1.0;

        public List<FemBoundaryConditionSpec> BoundaryConditions { get; set; } = new();

        /// <summary>Optional gravity vector of this load case in mm/s².</summary>
        public double[]? GravityMmS2 { get; set; }

        /// <summary>Optional centrifugal body load of this load case.</summary>
        public FemCentrifugalSpec? Centrifugal { get; set; }

        /// <summary>Metric-safe form of a load-case name: every character except ASCII letters, digits and <c>_</c> becomes <c>_</c>.</summary>
        public static string SafeName(string name)
        {
            var chars = (name ?? string.Empty).Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] != '_')
                    chars[i] = '_';
            }
            return new string(chars);
        }
    }

    /// <summary>
    /// WP 7.5-FEM.4 (Stage A): error-driven FEM adaptive mesh refinement (<c>solvers/fem.json</c> → <c>Adaptation</c>).
    /// Pass 1 solves a cheap coarse mesh (<see cref="CoarseScaleFactor"/> × h), <see cref="FemErrorEstimator"/> computes the
    /// Zienkiewicz–Zhu energy-norm error, and Gmsh remeshes with the adapted size field (<c>adapt_size_field.pos</c> +
    /// <c>adapt_size_grid.dat</c>, intersected with the preset geometry field at h). The adapted mesh replaces the uniform
    /// h/1.5 mesh of the mesh-convergence check. Opt-in; off by default.
    /// </summary>
    public sealed class FemAdaptationOptions
    {
        /// <summary>The only implemented remeshing backend (Stage A): Gmsh background field from <c>.pos</c> views.</summary>
        public const string GmshPosBackend = "GmshPos";

        /// <summary>Lowest and highest allowed <see cref="MaxPasses"/>.</summary>
        public const int MinPasses = 1, MaxAllowedPasses = 3;

        /// <summary>Opt-in switch (default <c>false</c>).</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>Adaptation cycles (estimate + remesh + solve) after the coarse Pass 1, 1..3 (default 1).</summary>
        public int MaxPasses { get; set; } = 1;

        /// <summary>Target relative energy-norm error η (default 0.02 = 2 %).</summary>
        public double TargetRelativeError { get; set; } = 0.02;

        /// <summary>
        /// Hard lower bound h_min of the adapted size field in mm. Null = derived: min(h_min of the preset, h_coarse / 8),
        /// where h_coarse = <see cref="CoarseScaleFactor"/> × h is the Pass 1 target size.
        /// </summary>
        public double? MinElementSizeMm { get; set; }

        /// <summary>Largest refinement h_K / h_new of one element per pass (1.2..4.0, default 2.5).</summary>
        public double MaxRefinementRatioPerPass { get; set; } = 2.5;

        /// <summary>Remeshing backend: only <c>"GmshPos"</c> (Stage A) is implemented.</summary>
        public string Backend { get; set; } = GmshPosBackend;

        /// <summary>Pass 1 target size h_coarse = CoarseScaleFactor × h (1.0..3.0, default 1.5).</summary>
        public double CoarseScaleFactor { get; set; } = 1.5;

        /// <summary>Throws a <c>[CONFIG]</c> error for invalid adaptation settings (only checked when <see cref="Enabled"/>).</summary>
        public void Validate(FemOptions owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (!Enabled) return;

            if (!string.Equals(Backend?.Trim(), GmshPosBackend, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM Adaptation.Backend = '{Backend}' is not implemented. Only Stage A \"{GmshPosBackend}\" (Gmsh .pos background field) "
                    + "is available; the Mmg3d backend (Stage B) is not part of WP 7.5-FEM.4 Stage A. Set Adaptation.Backend to \"GmshPos\".");
            }
            if (MaxPasses < MinPasses || MaxPasses > MaxAllowedPasses)
                throw new InvalidOperationException($"[CONFIG] FEM Adaptation.MaxPasses must be in [{MinPasses}, {MaxAllowedPasses}] (got {MaxPasses}).");
            if (!double.IsFinite(TargetRelativeError) || TargetRelativeError <= 0.0 || TargetRelativeError >= 1.0)
                throw new InvalidOperationException(FormattableString.Invariant($"[CONFIG] FEM Adaptation.TargetRelativeError must be in (0, 1) (got {TargetRelativeError})."));
            if (MinElementSizeMm is double hMin && (!double.IsFinite(hMin) || hMin <= 0.0))
                throw new InvalidOperationException(FormattableString.Invariant($"[CONFIG] FEM Adaptation.MinElementSizeMm must be finite and > 0 mm when set (got {hMin})."));
            if (!double.IsFinite(MaxRefinementRatioPerPass) || MaxRefinementRatioPerPass < 1.2 || MaxRefinementRatioPerPass > 4.0)
                throw new InvalidOperationException(FormattableString.Invariant($"[CONFIG] FEM Adaptation.MaxRefinementRatioPerPass must be in [1.2, 4.0] (got {MaxRefinementRatioPerPass})."));
            if (!double.IsFinite(CoarseScaleFactor) || CoarseScaleFactor < 1.0 || CoarseScaleFactor > 3.0)
                throw new InvalidOperationException(FormattableString.Invariant($"[CONFIG] FEM Adaptation.CoarseScaleFactor must be in [1.0, 3.0] (got {CoarseScaleFactor})."));
            if (owner.AnalysisType == FemAnalysisType.Frequency)
            {
                throw new InvalidOperationException(
                    "[CONFIG] FEM Adaptation needs a static stress field (AnalysisType StaticLinear or Buckling); "
                    + "a standalone Frequency analysis has no stresses to estimate the error from. Disable Adaptation.");
            }
            if (owner.ElementOrder != 2)
                throw new InvalidOperationException("[CONFIG] FEM Adaptation requires quadratic C3D10 elements (ElementOrder = 2).");
        }
    }

    /// <summary>
    /// Configuration options for the CalculiX + Gmsh structural FEM solver (<c>solvers/fem.json</c>).
    /// Uses consistent SI-mm units: length in mm, force in N, stress/pressure in MPa (N/mm²),
    /// density in tonne/mm³ (converted internally from <see cref="FemMaterialOptions.DensityKgM3"/>).
    /// </summary>
    [NativeTool("CalculiX + Gmsh")]
    public sealed class FemOptions
    {
        [JsonPropertyName("$schema")]
        public string? Schema { get; set; }

        [Setting(SettingKind.Native, "StaticLinear -> *STATIC, Frequency -> *FREQUENCY, Buckling -> *STATIC + *BUCKLE.")]
        [NativeKey("job.inp (CalculiX)", "*STATIC | *FREQUENCY | *BUCKLE")]
        public FemAnalysisType AnalysisType { get; set; } = FemAnalysisType.StaticLinear;

        /// <summary>
        /// Number of eigenmodes requested for standalone <see cref="FemAnalysisType.Buckling"/> or
        /// <see cref="FemAnalysisType.Frequency"/> analyses (1..50; default 6).
        /// </summary>
        [Setting(SettingKind.Native, "Clamped to 1..50.")]
        [NativeKey("job.inp (CalculiX)", "*FREQUENCY / *BUCKLE first data line (number of modes)")]
        public int EigenModesCount { get; set; } = 6;

        /// <summary>
        /// Companion linear buckling modes computed on the same mesh after each <c>*STATIC</c> step when
        /// <see cref="AnalysisType"/> is <see cref="FemAnalysisType.StaticLinear"/> (0 = disabled, 1..50).
        /// </summary>
        [Setting(SettingKind.Derived, "Adds a *BUCKLE step after each static step (0 = off).")]
        [NativeKey("job.inp (CalculiX)", "*BUCKLE")]
        public int ComputeBucklingModes { get; set; } = 0;

        /// <summary>
        /// Companion natural frequency modes computed on the same mesh after static steps when
        /// <see cref="AnalysisType"/> is <see cref="FemAnalysisType.StaticLinear"/> (0 = disabled, 1..50).
        /// </summary>
        [Setting(SettingKind.Derived, "Adds a *FREQUENCY step after the static steps (0 = off).")]
        [NativeKey("job.inp (CalculiX)", "*FREQUENCY")]
        public int ComputeModalModes { get; set; } = 0;

        [Setting(SettingKind.Machine, "ccx executable.")]
        public string CalculixPath { get; set; } = "ccx";
        [Setting(SettingKind.Machine, "gmsh executable.")]
        public string GmshPath { get; set; } = "gmsh";

        /// <summary>
        /// 2 = quadratic tetrahedra (C3D10, default in every preset). 1 = linear C3D4 is an expert option only:
        /// C3D4 locks in bending (measured -33 % deflection on a stocky, -69 % on a thin cantilever).
        /// </summary>
        [Setting(SettingKind.Native, "2 = C3D10 (quadratic tetrahedra), 1 = C3D4.")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.ElementOrder")]
        [NativeKey("job.inp (CalculiX)", "*ELEMENT, TYPE=C3D10 | C3D4")]
        public int ElementOrder { get; set; } = 2;

        // --- Relative, thickness-aware sizing (Phase 5.1 WP1) -------------------------------------------------
        // h_target = min(L_ref / ElementsPerCharacteristicLength, t_min / ElementsThroughThickness)
        // h_min    = h_target / 4 (lower bound for curvature refinement)
        // L_ref    = CharacteristicLengthMm ?? bounding-box diagonal of the FEM input geometry
        // t_min    = MinWallThicknessMm ?? area-weighted 5th percentile of inward ray-cast wall thickness

        /// <summary>N_L: elements along the characteristic length (bounding-box diagonal).</summary>
        [Setting(SettingKind.Derived, "Relative sizing h = min(L_ref / N_L, t_min / n_t); h is written as CharacteristicLengthMax, h/4 as CharacteristicLengthMin.")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMax")]
        public double ElementsPerCharacteristicLength { get; set; } = 25.0;

        /// <summary>n_t: quadratic elements through the minimum wall thickness.</summary>
        [Setting(SettingKind.Derived, "Relative sizing h = min(L_ref / N_L, t_min / n_t); h is written as CharacteristicLengthMax, h/4 as CharacteristicLengthMin.")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMax")]
        public double ElementsThroughThickness { get; set; } = 2.0;

        /// <summary>Optional explicit characteristic length L_ref in mm (default: bounding-box diagonal).</summary>
        [Setting(SettingKind.Derived, "L_ref of the relative sizing (default: bounding-box diagonal).")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMax")]
        public double? CharacteristicLengthMm { get; set; }

        /// <summary>Optional explicit minimum wall thickness t_min in mm (default: ray-cast estimate from the STL).</summary>
        [Setting(SettingKind.Derived, "t_min of the relative sizing (default: ray-cast estimate).")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMax")]
        public double? MinWallThicknessMm { get; set; }

        /// <summary>
        /// Expert override: absolute target element size in mm. Replaces the relative sizing; the result grade is
        /// <c>Exploration</c> unless the run also passes the mesh-convergence check.
        /// </summary>
        [Setting(SettingKind.Derived, "Expert override of h (mm, scaled with the geometry).")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMax")]
        public double? TargetElementSizeMm { get; set; }

        /// <summary>Expert override: absolute minimum element size in mm for curvature refinement (default h_target / 4).</summary>
        [Setting(SettingKind.Derived, "Expert override of h_min (mm, scaled with the geometry; default h/4).")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.CharacteristicLengthMin")]
        public double? MinElementSizeMm { get; set; }

        /// <summary>
        /// WP 7.5-FEM.3B: local thickness-aware sizing. When t_min / n_t is finer than L_ref / N_L, the thin size is applied
        /// only where the wall is locally thin (per-vertex wall thickness t(x), graded with <see cref="SizeFieldGradation"/>),
        /// and massive regions stay at h_global = L_ref / N_L. Off: the legacy uniform h = min(L_ref / N_L, t_min / n_t).
        /// Ignored with <see cref="TargetElementSizeMm"/> or an explicit <see cref="MinWallThicknessMm"/> (both uniform).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Local wall-thickness size field h(x) = clamp(min(L_ref/N_L, t(x)/n_t, 2πr(x)/N_c), h_min, L_ref/N_L) written as Gmsh background field (.pos surface view + Structured volume grid); false = legacy uniform h = min(L_ref/N_L, t_min/n_t).")]
        public bool LocalThicknessSizing { get; set; } = true;

        /// <summary>WP 7.5-FEM.3B: Lipschitz gradation g of the local size field (h grows by at most g mm per mm).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gradation g of the local size field: h_v <= h_u + g |p_v - p_u| (default 0.35).")]
        public double SizeFieldGradation { get; set; } = CurvatureSizeField.DefaultGradation;

        /// <summary>
        /// Deprecated and ignored: the target size is already the largest element size Gmsh produces
        /// (<c>Mesh.CharacteristicLengthMax</c>), so a separate maximum never had an effect. Setting it prints a warning.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Deprecated and ignored.")]
        public double? MaxElementSizeMm { get; set; }

        /// <summary>
        /// Curvature refinement by FluidForge's own size field (<c>CurvatureSizeField</c>): elements per full circle; 0 disables it.
        /// Not Gmsh's <c>Mesh.MeshSizeFromCurvature</c>, which FluidForge always sets to 0 (unreliable on STL input).
        /// </summary>
        [FormerName("MeshSizeFromCurvature")]
        [Setting(SettingKind.FluidForgeOnly, "FluidForge's own curvature size field (elements per full circle, 0 = off). Gmsh's Mesh.MeshSizeFromCurvature is always written as 0 because it is unreliable on STL input; former name 'MeshSizeFromCurvature'.")]
        public int CurvatureElementsPerCircle { get; set; } = 16;

        /// <summary>
        /// WP 7.5-FEM.3A: deprecated legacy/expert override of the element-count guard. The guard is a hardware limit, not a
        /// physics setting, so no preset sets it any more: when unset, the limit is derived from <c>simulation.json</c>
        /// <c>MaxRamGb</c> (see <see cref="ResolveMaxElements"/>). An explicit value is still honoured and prints a
        /// deprecation warning. The mesher estimates the element count from volume and h_target before calling Gmsh and
        /// checks the real mesh again; <see cref="ElementBudgetPolicy"/> decides what happens above the budget.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Deprecated expert override of the element budget; by default derived from simulation.json MaxRamGb (125,000 C3D10 elements per GB, at least 100,000; 2,000,000 without MaxRamGb).")]
        public int? MaxElements { get; set; }

        /// <summary>Conservative C3D10 (PARDISO/SPOOLES) element count per GB of <c>MaxRamGb</c>.</summary>
        public const int ElementsPerRamGb = 125_000;

        /// <summary>Lower clamp of the RAM-derived element budget.</summary>
        public const int MinDerivedMaxElements = 100_000;

        /// <summary>Upper clamp of the RAM-derived element budget.</summary>
        public const int MaxDerivedMaxElements = 20_000_000;

        /// <summary>Deterministic element budget when neither <see cref="MaxElements"/> nor <c>MaxRamGb</c> is set.</summary>
        public const int DefaultMaxElements = 2_000_000;

        /// <summary>
        /// WP 7.5-FEM.3A: effective element budget and its origin. An explicit <paramref name="explicitMaxElements"/> (legacy
        /// override) wins; otherwise <c>clamp(125,000 · MaxRamGb, 100,000, 20,000,000)</c>; without <c>MaxRamGb</c> the
        /// deterministic default <see cref="DefaultMaxElements"/> (never the machine's RAM, so runs stay reproducible).
        /// </summary>
        public static (int MaxElements, string Source) ResolveMaxElements(int? explicitMaxElements, double? maxRamGb)
        {
            if (explicitMaxElements is int explicitLimit && explicitLimit > 0)
                return (explicitLimit, "MaxElements (deprecated explicit override)");
            if (maxRamGb is double ram && double.IsFinite(ram) && ram > 0)
            {
                double derived = Math.Round(ram * ElementsPerRamGb);
                int limit = (int)Math.Clamp(derived, MinDerivedMaxElements, MaxDerivedMaxElements);
                return (limit, FormattableString.Invariant($"MaxRamGb = {ram:G4} GB x {ElementsPerRamGb} elements/GB"));
            }
            return (DefaultMaxElements, "default (no MaxRamGb configured)");
        }

        /// <summary>
        /// <c>ScaleToFit</c> (default) coarsens h to the finest size that fits <see cref="MaxElements"/>; the result is graded
        /// <c>Exploration</c> unless the mesh-convergence check passes. <c>Fail</c> rejects the variant with
        /// <c>FemTooManyElements</c>. Both reject meshes with less than one element through the minimum wall thickness.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Above the budget: ScaleToFit (coarsen) or Fail.")]
        public ElementBudgetPolicy ElementBudgetPolicy { get; set; } = ElementBudgetPolicy.ScaleToFit;

        [Setting(SettingKind.Native)]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.OptimizeNetgen")]
        public bool OptimizeNetgen { get; set; } = true;

        /// <summary>
        /// Keeps C3D10 mid-edge nodes at straight edge midpoints (<c>Mesh.SecondOrderLinear = 1</c>). Default true:
        /// STL input is planar-faceted, so curving mid-nodes adds no geometric accuracy but can invert Gauss-point
        /// Jacobians. When false, Gmsh's high-order optimizer (<c>Mesh.HighOrderOptimize = 2</c>) is enabled.
        /// </summary>
        [Setting(SettingKind.Native, "false enables Mesh.HighOrderOptimize = 2 instead.")]
        [NativeKey("mesh.geo (Gmsh)", "Mesh.SecondOrderLinear")]
        public bool SecondOrderLinear { get; set; } = true;

        /// <summary>
        /// WP2.5: solve a second mesh at h / 1.5 and report the relative change of compliance, displacement and peak
        /// stress (<c>Fem_MeshConverged</c>); also enables stress-singularity detection. On in <c>StandardFine</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Solves a second mesh at h/1.5 and compares compliance, displacement and peak stress.")]
        public bool MeshConvergenceCheck { get; set; } = false;

        /// <summary>Maximum relative change of compliance / max displacement between h and h/1.5 for <c>Fem_MeshConverged = 1</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate of the mesh-convergence check.")]
        public double MeshConvergenceTolerance { get; set; } = 0.02;

        /// <summary>
        /// Relative growth of the local von Mises stress between h and h/1.5 above which a node is flagged as a stress
        /// singularity (only when compliance and displacement are converged). A re-entrant 90° corner grows by
        /// ~1.5^0.46 - 1 = 20 %, a clamped free edge (nu = 0.3) by ~1.5^0.29 - 1 = 12 %; resolved concentrations change by a few percent.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Stress growth between h and h/1.5 above which a node is flagged as a singularity.")]
        public double SingularityGrowthThreshold { get; set; } = 0.10;

        /// <summary>
        /// WP 7.5-FEM.4 (Stage A): error-driven adaptive mesh refinement (Zienkiewicz–Zhu estimator, Gmsh .pos background
        /// field). Off by default; see <see cref="FemAdaptationOptions"/>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Error-driven FEM-AMR (opt-in): coarse Pass 1 at CoarseScaleFactor x h, Zienkiewicz-Zhu energy-norm estimate, Gmsh remesh with adapt_size_field.pos and adapt_size_grid.dat (never coarser than the preset field at h); the adapted mesh replaces the uniform h/1.5 convergence mesh.")]
        public FemAdaptationOptions Adaptation { get; set; } = new();

        /// <summary>Exponent p of the volume-normalized p-mean stress aggregate <c>Fem_VonMisesPNormMPa</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Exponent of the p-mean stress metric Fem_VonMisesPNormMPa.")]
        public double StressPNormExponent { get; set; } = 8.0;

        [Setting(SettingKind.Native, "Preset or custom; density converted from kg/m^3 to t/mm^3.")]
        [NativeKey("job.inp (CalculiX)", "*MATERIAL, *ELASTIC, *DENSITY (*ORIENTATION for orthotropic)")]
        public FemMaterialOptions Material { get; set; } = new();
        [Setting(SettingKind.Native, "Supports and loads on named zones (node sets).")]
        [NativeKey("job.inp (CalculiX)", "*BOUNDARY, *CLOAD, *DSLOAD, *DISTRIBUTING")]
        public List<FemBoundaryConditionSpec> BoundaryConditions { get; set; } = new();

        /// <summary>Optional gravity vector in mm/s² (e.g. [0, 0, -9810]). Null disables gravity.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("job.inp (CalculiX)", "*DLOAD, EALL, GRAV")]
        public double[]? GravityMmS2 { get; set; }

        /// <summary>Optional centrifugal body load (rotating part). Null disables it.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("job.inp (CalculiX)", "*DLOAD, EALL, CENTRIF")]
        public FemCentrifugalSpec? Centrifugal { get; set; }

        /// <summary>
        /// Optional load cases solved on one mesh. When set (non-empty), they replace the top-level
        /// <see cref="BoundaryConditions"/>, <see cref="GravityMmS2"/> and <see cref="Centrifugal"/>: every load case is
        /// complete on its own (supports and loads). Reported peaks are the worst case over all load cases.
        /// </summary>
        [Setting(SettingKind.Native, "One *STEP per load case on one mesh; peaks are the worst case.")]
        [NativeKey("job.inp (CalculiX)", "*STEP ... *END STEP")]
        public List<FemLoadCaseSpec>? LoadCases { get; set; }

        /// <summary>
        /// Optional explicit radius in mm around Fixed/Pinned support nodes excluded from <c>Fem_MaxVonMisesEvalMPa</c>
        /// (e.g. a bolt seat modelled as rigid). 0 = no exclusion (default). Never affects the conservative
        /// <c>Fem_MaxVonMisesMPa</c> used by gates and the safety factor.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Excludes nodes near supports from Fem_MaxVonMisesEvalMPa only (never from the gate value).")]
        public double ClampExclusionRadiusMm { get; set; } = 0.0;

        /// <summary>Deprecated and ignored: the stress exclusion is no longer scaled with the element size (Phase 5.1 WP3).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Deprecated and ignored.")]
        public double? ClampExclusionMultiplier { get; set; }

        /// <summary>
        /// Element validity bound on the corner scaled Jacobian. Elements below it are invalid and trigger the mesher
        /// retry ladder; they are never accepted. 0.01 corresponds to dihedral angles below ~1°, where the element
        /// stiffness matrix becomes ill-conditioned (Shewchuk 2002) and curved C3D10 Gauss-point Jacobians can turn
        /// negative. Projects may not lower it (a [CONFIG] error); raising it only makes meshing stricter.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: elements below this scaled Jacobian are invalid (mesher retry).")]
        public double MinJacobianThreshold { get; set; } = DefaultMinJacobianThreshold;

        /// <summary>Default and lowest allowed <see cref="MinJacobianThreshold"/>.</summary>
        public const double DefaultMinJacobianThreshold = 0.01;

        /// <summary>
        /// Last-resort sanity bound only: max displacement above this multiple of the bounding-box diagonal fails with
        /// <c>FemRigidBody</c>. Mechanisms are primarily caught by the equilibrium/energy gates.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: displacement above this multiple of the bounding-box diagonal fails (FemRigidBody).")]
        public double RigidBodyDisplacementMultiplier { get; set; } = 10.0;

        /// <summary>
        /// Validates the load case and options before any meshing or solving. Throws <c>[CONFIG]</c> errors for
        /// settings that would silently produce a wrong load case; returns warnings for settings that are valid but
        /// deserve attention (printed by the caller).
        /// </summary>
        public IReadOnlyList<string> Validate()
        {
            var warnings = new List<string>();

            // Material: unknown preset or incomplete custom material is an error (never silently completed).
            Material.ResolveEffective();

            if (AnalysisType is not (FemAnalysisType.StaticLinear or FemAnalysisType.Buckling or FemAnalysisType.Frequency))
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM AnalysisType '{AnalysisType}' is not supported yet (supported: StaticLinear, Buckling, Frequency).");
            }

            if (EigenModesCount < 1 || EigenModesCount > 50)
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM EigenModesCount must be in [1, 50] (got {EigenModesCount}).");
            }

            if (ComputeBucklingModes < 0 || ComputeBucklingModes > 50)
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM ComputeBucklingModes must be in [0, 50] (got {ComputeBucklingModes}).");
            }

            if (ComputeModalModes < 0 || ComputeModalModes > 50)
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM ComputeModalModes must be in [0, 50] (got {ComputeModalModes}).");
            }

            if (HasExplicitLoadCases)
                ValidateLoadCaseList(warnings);

            foreach (FemLoadCaseSpec loadCase in GetEffectiveLoadCases())
            {
                ValidateLoads(loadCase, warnings);
                ValidateAnalysisTypeRequirements(loadCase, warnings);
            }

            if (MinJacobianThreshold < DefaultMinJacobianThreshold)
            {
                throw new InvalidOperationException(
                    $"[CONFIG] FEM MinJacobianThreshold = {MinJacobianThreshold} is below the validity bound {DefaultMinJacobianThreshold}. "
                    + "Gates may not be lowered to get a run through (Phase 5.1 §0.2); the mesher repairs/retries instead. Remove the key.");
            }

            if (MaxElements != null)
            {
                warnings.Add($"[CONFIG] [WARNING] FEM MaxElements = {MaxElements} is deprecated (WP 7.5-FEM.3A): the element budget is a hardware limit "
                    + "derived from simulation.json MaxRamGb. The explicit value is still honoured; prefer MaxRamGb and remove the key.");
            }

            if (MaxElementSizeMm != null)
            {
                warnings.Add("[CONFIG] [WARNING] FEM MaxElementSizeMm is deprecated and ignored (the target size is the maximum element size). Remove the key.");
            }

            if (ClampExclusionMultiplier != null)
            {
                warnings.Add("[CONFIG] [WARNING] FEM ClampExclusionMultiplier is deprecated and ignored: stresses are no longer excluded in proportion to the element size. "
                    + "Use an explicit ClampExclusionRadiusMm (mm, affects Fem_MaxVonMisesEvalMPa only) or ExcludeFromStressEval zones.");
            }

            if (TargetElementSizeMm != null)
            {
                warnings.Add($"[CONFIG] [WARNING] FEM TargetElementSizeMm = {TargetElementSizeMm} mm overrides the preset's relative sizing (expert option). "
                    + "Results are graded 'Exploration' unless the mesh-convergence check passes.");
            }

            if (ElementsPerCharacteristicLength <= 0.0 || ElementsThroughThickness <= 0.0)
            {
                throw new InvalidOperationException("[CONFIG] FEM ElementsPerCharacteristicLength and ElementsThroughThickness must be > 0.");
            }

            if (!double.IsFinite(SizeFieldGradation) || SizeFieldGradation <= 0.0 || SizeFieldGradation > 2.0)
            {
                throw new InvalidOperationException(
                    FormattableString.Invariant($"[CONFIG] FEM SizeFieldGradation must be in (0, 2] (got {SizeFieldGradation})."));
            }

            Adaptation ??= new FemAdaptationOptions();
            Adaptation.Validate(this);

            if (ElementOrder == 1)
            {
                warnings.Add(
                    "[CONFIG] [WARNING] FEM ElementOrder = 1 (linear C3D4 tetrahedra) is an expert option: C3D4 locks in bending "
                    + "and is far too stiff (measured -33 % deflection on a stocky and -69 % on a thin cantilever). Results are exploration only.");
            }

            return warnings;
        }

        private bool HasExplicitLoadCases => LoadCases is { Count: > 0 };

        /// <summary>
        /// The load cases to solve: <see cref="LoadCases"/> when set, otherwise one implicit load case built from the
        /// top-level <see cref="BoundaryConditions"/>, <see cref="GravityMmS2"/> and <see cref="Centrifugal"/>.
        /// </summary>
        public IReadOnlyList<FemLoadCaseSpec> GetEffectiveLoadCases()
            => HasExplicitLoadCases
                ? LoadCases!
                : new[]
                {
                    new FemLoadCaseSpec { BoundaryConditions = BoundaryConditions, GravityMmS2 = GravityMmS2, Centrifugal = Centrifugal }
                };

        /// <summary>All boundary conditions of all effective load cases.</summary>
        internal IEnumerable<FemBoundaryConditionSpec> AllBoundaryConditions()
            => GetEffectiveLoadCases().SelectMany(c => c.BoundaryConditions);

        internal static bool IsFiniteVector3(double[]? v)
            => v is { Length: 3 } && double.IsFinite(v[0]) && double.IsFinite(v[1]) && double.IsFinite(v[2]);

        internal static double Norm(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

        private void ValidateLoadCaseList(List<string> warnings)
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (FemLoadCaseSpec loadCase in LoadCases!)
            {
                if (string.IsNullOrWhiteSpace(loadCase.Name))
                    throw new InvalidOperationException("[CONFIG] Every entry of FEM LoadCases needs a non-empty Name.");
                // Metric names use the sanitized form, so two names that only differ in special characters would overwrite each other.
                if (!names.TryAdd(FemLoadCaseSpec.SafeName(loadCase.Name), loadCase.Name))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM LoadCases names must be unique (also after replacing special characters by '_', case-insensitive): "
                        + $"'{names[FemLoadCaseSpec.SafeName(loadCase.Name)]}' and '{loadCase.Name}'.");
                }
                if (!double.IsFinite(loadCase.Weight) || loadCase.Weight <= 0.0)
                    throw new InvalidOperationException($"[CONFIG] FEM load case '{loadCase.Name}': Weight must be finite and > 0 (got {loadCase.Weight}).");
                if (!loadCase.BoundaryConditions.Exists(bc => bc.IsSupport))
                {
                    warnings.Add(
                        $"[CONFIG] [WARNING] FEM load case '{loadCase.Name}' has no displacement support (Fixed/Pinned/Sliding): every load case is "
                        + "complete on its own, supports are not shared. The solve will be rejected as a mechanism.");
                }
            }

            if (BoundaryConditions.Count > 0 || GravityMmS2 != null || Centrifugal != null)
            {
                warnings.Add(
                    "[CONFIG] [WARNING] FEM LoadCases is set: the top-level BoundaryConditions, GravityMmS2 and Centrifugal are ignored. "
                    + "Move supports and loads into every load case that needs them.");
            }
        }

        private void ValidateLoads(FemLoadCaseSpec loadCase, List<string> warnings)
        {
            string inCase = HasExplicitLoadCases ? $" (load case '{loadCase.Name}')" : "";

            if (loadCase.GravityMmS2 != null && !IsFiniteVector3(loadCase.GravityMmS2))
                throw new InvalidOperationException($"[CONFIG] FEM GravityMmS2{inCase} must be a finite vector [gx, gy, gz] in mm/s².");
            loadCase.Centrifugal?.Validate("FEM" + inCase);

            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
            {
                if (bc.LoadSource == FemLoadSource.CfdSurfacePressureField)
                {
                    if (bc.Type != FemBoundaryConditionType.Pressure)
                    {
                        throw new InvalidOperationException(
                            $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase} uses LoadSource 'CfdSurfacePressureField', which requires Type 'Pressure' (got '{bc.Type}').");
                    }
                    if (bc.LoadFromMetrics is { Length: > 0 })
                    {
                        throw new InvalidOperationException(
                            $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase} cannot combine LoadSource 'CfdSurfacePressureField' with LoadFromMetrics.");
                    }
                    if (!double.IsFinite(bc.PressureFieldScale))
                    {
                        throw new InvalidOperationException(
                            $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase}: PressureFieldScale must be finite (got {bc.PressureFieldScale}).");
                    }
                    if (!double.IsFinite(bc.PressureFieldMaxForceError) || bc.PressureFieldMaxForceError <= 0.0 || bc.PressureFieldMaxForceError > 0.1)
                    {
                        throw new InvalidOperationException(
                            $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase}: PressureFieldMaxForceError must be in (0, 0.1] (got {bc.PressureFieldMaxForceError}).");
                    }
                    if (string.IsNullOrWhiteSpace(bc.PressureFieldPath) && string.IsNullOrWhiteSpace(bc.PressureFieldArtifactKey))
                    {
                        throw new InvalidOperationException(
                            $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase} with LoadSource 'CfdSurfacePressureField' requires PressureFieldPath or PressureFieldArtifactKey.");
                    }
                }
                else if (bc.LoadSource != FemLoadSource.Fixed)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM boundary condition on zone '{bc.Zone}'{inCase} uses unsupported LoadSource '{bc.LoadSource}'.");
                }

                if (bc.Type == FemBoundaryConditionType.Pinned)
                {
                    warnings.Add(
                        $"[CONFIG] [WARNING] FEM boundary condition on zone '{bc.Zone}' is 'Pinned': solid elements (C3D4/C3D10) have only "
                        + "translational DOFs, so 'Pinned' is identical to 'Fixed' (all three translations = 0). Use 'Fixed' or 'Sliding'.");
                }

                if (bc.LoadFromMetrics is { Length: > 0 })
                {
                    if (bc.Type is not (FemBoundaryConditionType.TotalForce or FemBoundaryConditionType.Pressure))
                        throw new InvalidOperationException($"[CONFIG] FEM BC on zone '{bc.Zone}': LoadFromMetrics is only valid for TotalForce or Pressure.");
                    if (!double.IsFinite(bc.LoadMetricScale))
                        throw new InvalidOperationException($"[CONFIG] FEM BC on zone '{bc.Zone}': LoadMetricScale must be finite.");
                    if (bc.Type == FemBoundaryConditionType.TotalForce)
                    {
                        if (bc.ForceN != null)
                            throw new InvalidOperationException($"[CONFIG] FEM TotalForce BC on zone '{bc.Zone}' sets both ForceN and LoadFromMetrics; use one.");
                        if (bc.ForceDirection is not { Length: 3 } dir || Math.Sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]) < 1e-12)
                            throw new InvalidOperationException($"[CONFIG] FEM TotalForce BC on zone '{bc.Zone}': LoadFromMetrics needs a non-zero ForceDirection [x, y, z].");
                    }
                }
                else if (bc.Type == FemBoundaryConditionType.TotalForce && (bc.ForceN == null || bc.ForceN.Length != 3))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM TotalForce BC on zone '{bc.Zone}' requires ForceN = [Fx, Fy, Fz] in N.");
                }

                if (bc.Type == FemBoundaryConditionType.Pressure && !double.IsFinite(bc.PressureMPa))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM Pressure BC on zone '{bc.Zone}' has a non-finite PressureMPa.");
                }

                if (bc.Type == FemBoundaryConditionType.Moment && (!IsFiniteVector3(bc.MomentNm) || Norm(bc.MomentNm!) <= 0.0))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM Moment BC on zone '{bc.Zone}'{inCase} requires a finite, non-zero MomentNm = [Mx, My, Mz] in N·m.");
                }

                if (bc.Type == FemBoundaryConditionType.RemoteForce && (!IsFiniteVector3(bc.ForceN) || Norm(bc.ForceN!) <= 0.0))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM RemoteForce BC on zone '{bc.Zone}'{inCase} requires a finite, non-zero ForceN = [Fx, Fy, Fz] in N.");
                }

                if (bc.ReferencePointMm != null && !IsFiniteVector3(bc.ReferencePointMm))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM {bc.Type} BC on zone '{bc.Zone}'{inCase}: ReferencePointMm must be a finite point [x, y, z] in mm.");
                }

                WarnAboutIgnoredCouplingFields(bc, inCase, warnings);
            }
        }

        internal static bool HasAnyAppliedLoad(FemLoadCaseSpec loadCase)
        {
            if (loadCase.BoundaryConditions.Exists(bc => !bc.IsSupport))
                return true;
            if (loadCase.GravityMmS2 is { Length: 3 } g && Norm(g) > 1e-12)
                return true;
            if (loadCase.Centrifugal is { Rpm: > 0.0 })
                return true;
            return false;
        }

        private void ValidateAnalysisTypeRequirements(FemLoadCaseSpec loadCase, List<string> warnings)
        {
            string inCase = HasExplicitLoadCases ? $" (load case '{loadCase.Name}')" : "";
            bool hasSupport = loadCase.BoundaryConditions.Exists(bc => bc.IsSupport);
            bool hasLoad = HasAnyAppliedLoad(loadCase);

            if (AnalysisType == FemAnalysisType.Frequency)
            {
                if (!hasSupport)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM AnalysisType 'Frequency'{inCase} requires at least one displacement support (Fixed, Pinned, or Sliding).");
                }
                if (hasLoad)
                {
                    warnings.Add(
                        $"[CONFIG] [WARNING] FEM AnalysisType 'Frequency'{inCase} ignores applied loads (modal analysis computes free vibration modes from stiffness and mass only).");
                }
            }
            else if (AnalysisType == FemAnalysisType.Buckling)
            {
                if (!hasSupport)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM AnalysisType 'Buckling'{inCase} requires at least one displacement support (Fixed, Pinned, or Sliding).");
                }
                if (!hasLoad)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM AnalysisType 'Buckling'{inCase} requires at least one applied load (TotalForce, Pressure, Moment, RemoteForce, GravityMmS2, or Centrifugal).");
                }
            }
        }

        private static void WarnAboutIgnoredCouplingFields(FemBoundaryConditionSpec bc, string inCase, List<string> warnings)
        {
            var ignored = new List<string>();
            if (bc.MomentNm != null && bc.Type != FemBoundaryConditionType.Moment) ignored.Add(nameof(bc.MomentNm));
            if (bc.ForceN != null && bc.Type == FemBoundaryConditionType.Moment) ignored.Add(nameof(bc.ForceN));
            if (bc.ReferencePointMm != null && !bc.IsCoupling) ignored.Add(nameof(bc.ReferencePointMm));
            if (ignored.Count == 0) return;

            warnings.Add(
                $"[CONFIG] [WARNING] FEM {bc.Type} BC on zone '{bc.Zone}'{inCase} ignores {string.Join(", ", ignored)}. "
                + "Use Type 'Moment' for MomentNm and 'RemoteForce' for a ForceN at ReferencePointMm (one boundary condition each).");
        }

        /// <summary>
        /// Returns a copy in which every metric-driven load (<see cref="FemBoundaryConditionSpec.LoadFromMetrics"/>) is
        /// resolved from <paramref name="metrics"/> (in every effective load case); returns this instance when there is none.
        /// </summary>
        public FemOptions ResolveMetricLoads(IReadOnlyDictionary<string, float> metrics, Action<string>? log = null)
        {
            if (!AllBoundaryConditions().Any(b => b.LoadFromMetrics is { Length: > 0 }))
                return this;
            FemOptions copy = System.Text.Json.JsonSerializer.Deserialize<FemOptions>(System.Text.Json.JsonSerializer.Serialize(this))!;
            foreach (FemBoundaryConditionSpec bc in copy.AllBoundaryConditions())
            {
                if (bc.LoadFromMetrics is not { Length: > 0 }) continue;
                double value = bc.LoadMetricScale;
                foreach (string name in bc.LoadFromMetrics)
                {
                    if (!metrics.TryGetValue(name, out float v) || !float.IsFinite(v))
                    {
                        throw new FemSolveException(
                            $"FEM {bc.Type} on zone '{bc.Zone}' needs metric '{name}' (LoadFromMetrics), which this candidate does not have. "
                            + "Run the stage that produces it before the FEM stage.", "FemLoadMetricMissing");
                    }
                    value *= v;
                }
                string from = $"{string.Join(" x ", bc.LoadFromMetrics)} x {bc.LoadMetricScale:G6}";
                if (bc.Type == FemBoundaryConditionType.TotalForce)
                {
                    double[] d = bc.ForceDirection!;
                    double n = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
                    bc.ForceN = new[] { value * d[0] / n, value * d[1] / n, value * d[2] / n };
                    log?.Invoke($"[FEM] TotalForce on '{bc.Zone}' = {from} = {value:G6} N along ({d[0] / n:G3}, {d[1] / n:G3}, {d[2] / n:G3}).");
                }
                else
                {
                    double baseP = bc.PressureMPa;
                    bc.PressureMPa = baseP + value;
                    log?.Invoke($"[FEM] Pressure on '{bc.Zone}' = {baseP:G6} MPa + {from} = {bc.PressureMPa:G6} MPa.");
                }
                bc.LoadFromMetrics = null;
            }
            return copy;
        }

        [Setting(SettingKind.FluidForgeOnly, "Writes job.vtu for ParaView.")]
        public bool ExportVtu { get; set; } = true;
        [Setting(SettingKind.Machine, "OMP_NUM_THREADS for ccx.")]
        public int Threads { get; set; } = 4;
        [Setting(SettingKind.FluidForgeOnly, "Run time limit for one ccx call.")]
        public int TimeoutSeconds { get; set; } = 600;

        /// <summary>
        /// CalculiX linear equation solver. <c>Auto</c> (default) uses direct SPOOLES for models up to
        /// <see cref="IterativeSolverMinEquations"/> equations and the iterative Cholesky solver above. Measured on the
        /// Lame thick cylinder (Phase 5.1): 258k equations SPOOLES 76 s / ~5 GB vs. iterative 12 s / 0.3 GB, strain energy
        /// equal to 6e-7, nodal von Mises within 0.16 %; 803k equations SPOOLES &gt; 600 s / &gt; 12 GB vs. iterative 59 s / 1 GB.
        /// The energy and equilibrium gates reject an unconverged iterative solution; <c>Auto</c> then retries with SPOOLES.
        /// </summary>
        [Setting(SettingKind.Native, "Auto: SPOOLES up to IterativeSolverMinEquations, ITERATIVE CHOLESKY above.")]
        [NativeKey("job.inp (CalculiX)", "*STATIC, SOLVER=")]
        public FemEquationSolver EquationSolver { get; set; } = FemEquationSolver.Auto;

        /// <summary>Number of equations (3 x nodes) above which <see cref="FemEquationSolver.Auto"/> selects the iterative solver.</summary>
        [Setting(SettingKind.Derived, "Equation count above which Auto selects ITERATIVE CHOLESKY.")]
        [NativeKey("job.inp (CalculiX)", "*STATIC, SOLVER=")]
        public int IterativeSolverMinEquations { get; set; } = 300_000;
        [Setting(SettingKind.FluidForgeOnly, "Keeps job.frd after VTU export.")]
        public bool KeepRawFrd { get; set; } = false;

        /// <summary>
        /// Debug flag (WP 7.5-FEM.1). When <c>false</c> (default), a <b>successful</b> solve (results parsed and
        /// <c>fem_summary.json</c> written) deletes the mesh/solver intermediates <c>mesh.msh</c>, <c>size_field_*.pos</c>,
        /// the Gmsh <c>*.geo</c> scripts and the raw CalculiX files (<c>.cvg</c>, <c>.sta</c>, <c>.12d</c>; <c>.frd</c> per <see cref="KeepRawFrd"/>) in the
        /// case directory and its <c>refined/</c> convergence sub-folder. <c>fem_summary.json</c>, <c>mesh_meta.json</c>,
        /// <c>mesh.inp</c>, <c>job.inp</c>, <c>input_mm.stl</c> and <c>job.vtu</c> are always kept. A failed solve never cleans up.
        /// When <c>true</c>, every intermediate except <c>job.frd</c> is kept (<see cref="KeepRawFrd"/> governs <c>job.frd</c> in both modes).
        /// Excluded from the config fingerprint, so toggling it does not break <c>--resume</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Debug: keeps mesh.msh, size_field_*.pos, .geo and raw ccx files after a successful solve.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool KeepMeshIntermediates { get; set; } = false;

        /// <summary>
        /// Opt-in: emits <c>*EL PRINT, ELSET=EALL</c> (<c>S</c>) to CalculiX <c>job.dat</c> and parses unextrapolated
        /// Gauss integration-point stresses as <c>Fem_MaxVonMisesIpMPa</c>. Disabled by default because printing all
        /// integration points on large meshes produces large <c>.dat</c> files. <c>Fem_MaxVonMisesMPa</c> (nodal)
        /// remains the conservative default for safety factors and gates.
        /// </summary>
        [Setting(SettingKind.Native, "Also parses Fem_MaxVonMisesIpMPa.")]
        [NativeKey("job.inp (CalculiX)", "*EL PRINT, ELSET=EALL (S)")]
        public bool OutputIntegrationPointStress { get; set; } = false;
    }
}
