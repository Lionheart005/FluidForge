using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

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

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FemBoundaryConditionType
    {
        Fixed,
        Pinned,
        Sliding,
        TotalForce,
        Pressure
    }

    /// <summary>
    /// Effective resolved isotropic linear-elastic material properties in SI-mm units
    /// (MPa, kg/m³), with the provenance of the values.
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

        public FemMaterialModel Model { get; set; } = FemMaterialModel.IsotropicLinear;
        public double? YoungsModulusMPa { get; set; }
        public double? PoissonsRatio { get; set; }
        public double? DensityKgM3 { get; set; }

        /// <summary>
        /// Design strength in MPa used for the safety factor (0.2 % proof stress for metals; for polymers a design
        /// tensile strength — FDM anisotropy is not modelled by the isotropic solid, see docs/fem-guide.md).
        /// </summary>
        public double? YieldStrengthMPa { get; set; }

        /// <summary>
        /// Resolves effective material properties by starting from <see cref="Preset"/> and applying any explicit
        /// numeric overrides. Without a preset all four properties must be given; a missing property is a
        /// <c>[CONFIG]</c> error (it is never silently completed with another material's value).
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
            if (!double.IsFinite(nu) || nu < 0.0 || nu >= 0.5)
                throw new InvalidOperationException($"[CONFIG] Material PoissonsRatio must be in [0, 0.5) (got {nu}).");
            if (!double.IsFinite(rho) || rho <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Material DensityKgM3 must be > 0 (got {rho}).");
            if (!double.IsFinite(yield) || yield <= 0.0)
                throw new InvalidOperationException($"[CONFIG] Material YieldStrengthMPa must be > 0 (got {yield}).");

            bool anyOverride = YoungsModulusMPa != null || PoissonsRatio != null || DensityKgM3 != null || YieldStrengthMPa != null;
            string condition = baseSpec == null ? "Custom" : (anyOverride ? baseSpec.Condition + " (with user overrides)" : baseSpec.Condition);
            string source = baseSpec == null ? "user-defined" : (anyOverride ? baseSpec.Source + "; overridden by user values" : baseSpec.Source);

            return new ResolvedFemMaterial(effectiveName, Model, e, nu, rho, yield)
            {
                Condition = condition,
                Source = source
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
    }

    /// <summary>
    /// Configuration options for the CalculiX + Gmsh structural FEM solver (<c>solvers/fem.json</c>).
    /// Uses consistent SI-mm units: length in mm, force in N, stress/pressure in MPa (N/mm²),
    /// density in tonne/mm³ (converted internally from <see cref="FemMaterialOptions.DensityKgM3"/>).
    /// </summary>
    public sealed class FemOptions
    {
        [JsonPropertyName("$schema")]
        public string? Schema { get; set; }

        public FemAnalysisType AnalysisType { get; set; } = FemAnalysisType.StaticLinear;
        public string CalculixPath { get; set; } = "ccx";
        public string GmshPath { get; set; } = "gmsh";

        /// <summary>1 = linear tetrahedra (C3D4), 2 = quadratic tetrahedra (C3D10).</summary>
        public int ElementOrder { get; set; } = 2;

        public double TargetElementSizeMm { get; set; } = 2.5;
        public double MinElementSizeMm { get; set; } = 0.8;
        public double MaxElementSizeMm { get; set; } = 10.0;
        public int MeshSizeFromCurvature { get; set; } = 12;
        public bool OptimizeNetgen { get; set; } = true;

        /// <summary>
        /// When true, keeps C3D10 mid-edge nodes at linear edge midpoints (<c>Mesh.SecondOrderLinear = 1</c>),
        /// preventing curved mid-edge nodes from inverting Gauss-point Jacobians on voxel/marching-cubes STLs.
        /// </summary>
        public bool SecondOrderLinear { get; set; } = false;

        public FemMaterialOptions Material { get; set; } = new();
        public List<FemBoundaryConditionSpec> BoundaryConditions { get; set; } = new();

        /// <summary>Optional gravity vector in mm/s² (e.g. [0, 0, -9810]). Null disables gravity.</summary>
        public double[]? GravityMmS2 { get; set; }

        /// <summary>
        /// Explicit radius (mm) around Fixed/Pinned support nodes excluded from peak von Mises evaluation.
        /// 0 = auto (<see cref="ClampExclusionMultiplier"/> × effective target element size).
        /// </summary>
        public double ClampExclusionRadiusMm { get; set; } = 0.0;

        /// <summary>Multiplier applied to effective target element size when <see cref="ClampExclusionRadiusMm"/> is 0.</summary>
        public double ClampExclusionMultiplier { get; set; } = 2.0;

        /// <summary>Minimum acceptable scaled Jacobian for tetrahedral elements after orientation repair.</summary>
        public double MinJacobianThreshold { get; set; } = 0.05;

        /// <summary>
        /// Rigid-body motion gate: if max displacement exceeds this multiple of the mesh bounding-box diagonal,
        /// the solve fails with reason <c>FemRigidBody</c>.
        /// </summary>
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

            foreach (FemBoundaryConditionSpec bc in BoundaryConditions)
            {
                if (bc.LoadSource != FemLoadSource.Fixed)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM boundary condition on zone '{bc.Zone}' uses LoadSource '{bc.LoadSource}', which is not implemented yet: "
                        + "the CFD surface-pressure -> FEM load mapping does not exist, so the load would silently stay zero. "
                        + "Use LoadSource 'Fixed' with an explicit PressureMPa / ForceN (derived from the CFD result and documented in the project).");
                }

                if (bc.Type == FemBoundaryConditionType.Pinned)
                {
                    warnings.Add(
                        $"[CONFIG] [WARNING] FEM boundary condition on zone '{bc.Zone}' is 'Pinned': solid elements (C3D4/C3D10) have only "
                        + "translational DOFs, so 'Pinned' is identical to 'Fixed' (all three translations = 0). Use 'Fixed' or 'Sliding'.");
                }

                if (bc.Type == FemBoundaryConditionType.TotalForce && (bc.ForceN == null || bc.ForceN.Length != 3))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM TotalForce BC on zone '{bc.Zone}' requires ForceN = [Fx, Fy, Fz] in N.");
                }

                if (bc.Type == FemBoundaryConditionType.Pressure && !double.IsFinite(bc.PressureMPa))
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM Pressure BC on zone '{bc.Zone}' has a non-finite PressureMPa.");
                }
            }

            if (ElementOrder == 1)
            {
                warnings.Add(
                    "[CONFIG] [WARNING] FEM ElementOrder = 1 (linear C3D4 tetrahedra) is an expert option: C3D4 locks in bending "
                    + "and is far too stiff (measured -33 % deflection on a stocky and -69 % on a thin cantilever). Results are exploration only.");
            }

            return warnings;
        }

        public bool ExportVtu { get; set; } = true;
        public int Threads { get; set; } = 4;
        public int TimeoutSeconds { get; set; } = 600;
        public bool KeepRawFrd { get; set; } = false;
    }
}
