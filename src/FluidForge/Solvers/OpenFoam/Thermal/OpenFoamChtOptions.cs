using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>
    /// Definition of one region (fluid or solid) in a multi-region conjugate heat transfer (CHT) case
    /// solved with OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c>.
    /// </summary>
    [NativeTool("OpenFOAM")]
    public sealed class ChtRegionSpec
    {
        /// <summary>Unique OpenFOAM region name (used for <c>cellZone</c>, <c>constant/&lt;name&gt;</c>, <c>0/&lt;name&gt;</c>, <c>system/&lt;name&gt;</c>).</summary>
        [Setting(SettingKind.Native, "OpenFOAM region and cellZone name written to constant/regionProperties.")]
        [NativeKey("constant/regionProperties", "regions")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Region physics type: <c>Fluid</c> or <c>Solid</c>.</summary>
        [Setting(SettingKind.Derived, "Fluid -> heRhoThermo + flow/turbulence fields under fluid(...); Solid -> heSolidThermo + T/p under solid(...).")]
        [NativeKey("constant/regionProperties", "regions")]
        [NativeKey("constant/<region>/thermophysicalProperties", "thermoType.type")]
        public string Kind { get; set; } = "Fluid";

        /// <summary>
        /// Material preset name from <c>ThermalMaterials</c>: for fluids <c>Water_20C</c>, <c>Air_20C</c>,
        /// <c>WaterGlycol_50_50</c>, <c>Oil_ISO32</c>; for solids <c>AlSi10Mg</c>, <c>CuCrZr</c>,
        /// <c>Steel_316L</c>, <c>Ti6Al4V</c>, <c>GraphitePolymer</c>; or <c>Custom</c> using the <c>Custom*</c> properties.
        /// </summary>
        [Setting(SettingKind.Derived, "Resolved via ThermalMaterials (Solvers.Common); Custom reads the Custom* properties of this region.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture")]
        public string MaterialPreset { get; set; } = "Water_20C";

        /// <summary>Optional closed STL/OBJ surface file in <c>constant/triSurface/</c> defining this region's cellZone for <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Native, "triSurfaceMesh file name under constant/triSurface/ used with cellZoneInside inside.")]
        [NativeKey("system/snappyHexMeshDict", "geometry / castellatedMeshControls.refinementSurfaces")]
        public string SurfaceFile { get; set; } = string.Empty;

        /// <summary>Optional seed point inside this region in meters (used in <c>locationsInMesh</c> if provided).</summary>
        [Setting(SettingKind.Native, "Optional (x y z) location inside the region for snappyHexMesh castellatedMeshControls.locationsInMesh.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.locationsInMesh")]
        public float[] InsidePoint { get; set; } = Array.Empty<float>();

        /// <summary>Minimum surface refinement level for this region in <c>snappyHexMeshDict</c>.</summary>
        [Setting(SettingKind.Native, "First value of refinementSurfaces.<region>.level.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.refinementSurfaces.<region>.level")]
        public int RefinementLevelMin { get; set; } = 1;

        /// <summary>Maximum surface refinement level for this region in <c>snappyHexMeshDict</c>.</summary>
        [Setting(SettingKind.Native, "Second value of refinementSurfaces.<region>.level.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.refinementSurfaces.<region>.level")]
        public int RefinementLevelMax { get; set; } = 2;

        /// <summary>Custom thermal conductivity in W/(m·K) (used when <see cref="MaterialPreset"/> is <c>Custom</c>).</summary>
        [Setting(SettingKind.Derived, "Custom solid: written as transport.kappa; custom fluid: written as Pr = mu*cp/k.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture.transport.kappa / Pr")]
        public float CustomThermalConductivityWmK { get; set; } = 0f;

        /// <summary>Custom specific heat capacity in J/(kg·K) (used when <see cref="MaterialPreset"/> is <c>Custom</c>).</summary>
        [Setting(SettingKind.Native, "Custom material only: specific heat capacity Cp.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture.thermodynamics.Cp")]
        public float CustomSpecificHeatJkgK { get; set; } = 0f;

        /// <summary>Custom density in kg/m³ (used when <see cref="MaterialPreset"/> is <c>Custom</c>).</summary>
        [Setting(SettingKind.Native, "Custom material only: rho / rho0.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture.equationOfState.rho")]
        public float CustomDensityKgM3 { get; set; } = 0f;

        /// <summary>Custom dynamic viscosity in Pa·s (fluid <c>Custom</c> only).</summary>
        [Setting(SettingKind.Native, "Custom fluid only: dynamic viscosity mu.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture.transport.mu")]
        public float CustomDynamicViscosityPaS { get; set; } = 0f;

        /// <summary>Custom molar mass in kg/kmol (used when <see cref="MaterialPreset"/> is <c>Custom</c>).</summary>
        [Setting(SettingKind.Native, "Custom material only: specie molWeight.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "mixture.specie.molWeight")]
        public float CustomMolarMassKgKmol { get; set; } = 28.96f;

        /// <summary>Inlet patch names for a fluid region (empty defaults to <c>["inlet"]</c> for single-fluid cases or <c>["&lt;name&gt;_inlet"]</c>).</summary>
        [Setting(SettingKind.Native, "Inlet patches receiving InletTemperatureK and InletVelocityMs / VolumetricFlowRate.")]
        [NativeKey("0/<region>/T", "boundaryField.<inlet>")]
        [NativeKey("0/<region>/U", "boundaryField.<inlet>")]
        public string[] InletPatches { get; set; } = Array.Empty<string>();

        /// <summary>Outlet patch names for a fluid region (empty defaults to <c>["outlet"]</c> or <c>["&lt;name&gt;_outlet"]</c>).</summary>
        [Setting(SettingKind.Native, "Outlet patches with fixedValue p_rgh = ReferencePressurePa and inletOutlet T/U.")]
        [NativeKey("0/<region>/p_rgh", "boundaryField.<outlet>")]
        public string[] OutletPatches { get; set; } = Array.Empty<string>();

        /// <summary>Inlet fluid temperature in K (default 293.15 K).</summary>
        [Setting(SettingKind.Native, "Fixed inlet temperature and outlet backflow value for this fluid region.")]
        [NativeKey("0/<region>/T", "boundaryField.<inlet>.value")]
        public float InletTemperatureK { get; set; } = 293.15f;

        /// <summary>Uniform inlet velocity magnitude in m/s (fluid region; takes precedence over <see cref="VolumetricFlowRate"/> when &gt; 0).</summary>
        [Setting(SettingKind.Derived, "Multiplied by normalized InletDirection for fixedValue U on the inlet patch.")]
        [NativeKey("0/<region>/U", "boundaryField.<inlet>.value")]
        public float InletVelocityMs { get; set; } = 0f;

        /// <summary>Inlet volumetric flow rate in m³/s (fluid region; used with <c>flowRateInletVelocity</c> when <see cref="InletVelocityMs"/> &lt;= 0 and &gt; 0).</summary>
        [Setting(SettingKind.Native, "Used with flowRateInletVelocity when InletVelocityMs <= 0.")]
        [NativeKey("0/<region>/U", "boundaryField.<inlet>.volumetricFlowRate")]
        public float VolumetricFlowRate { get; set; } = 0f;

        /// <summary>Inlet flow direction vector (normalized when written to <c>0/&lt;region&gt;/U</c>).</summary>
        [Setting(SettingKind.Derived, "Normalized direction vector for fixedValue inlet velocity.")]
        [NativeKey("0/<region>/U", "boundaryField.<inlet>.value")]
        public float[] InletDirection { get; set; } = { 1f, 0f, 0f };

        /// <summary>Fluid turbulence model override (empty inherits <see cref="OpenFoamOptions.TurbulenceModel"/>; e.g. <c>laminar</c>, <c>kOmegaSST</c>, <c>kEpsilon</c>).</summary>
        [Setting(SettingKind.Native, "Empty inherits OpenFoamOptions.TurbulenceModel; 'laminar' writes simulationType laminar.")]
        [NativeKey("constant/<region>/turbulenceProperties", "RAS.RASModel")]
        public string TurbulenceModel { get; set; } = string.Empty;

        /// <summary>Fluid equation of state override (<c>Auto</c>, <c>rhoConst</c>, <c>Boussinesq</c>, <c>perfectGas</c>).</summary>
        [Setting(SettingKind.Derived, "Auto uses Boussinesq when EnableBuoyancy is true for liquids, else the preset default.")]
        [NativeKey("constant/<region>/thermophysicalProperties", "thermoType.equationOfState")]
        public string EquationOfState { get; set; } = "Auto";

        /// <summary>External wall patch names of a solid region receiving <see cref="BaseTemperatureK"/> or <see cref="BaseHeatFluxWm2"/> (empty defaults to <c>["base"]</c>).</summary>
        [Setting(SettingKind.Native, "Heated/controlled external boundary patches on this solid region.")]
        [NativeKey("0/<region>/T", "boundaryField.<base>")]
        public string[] BasePatches { get; set; } = Array.Empty<string>();

        /// <summary>Adiabatic external wall patches for this region (<c>zeroGradient</c> temperature).</summary>
        [Setting(SettingKind.Native, "External wall patches with zeroGradient temperature.")]
        [NativeKey("0/<region>/T", "boundaryField.<adiabatic>")]
        public string[] AdiabaticPatches { get; set; } = Array.Empty<string>();

        /// <summary>Solid base heat flux in W/m² (positive = into the solid; used when <see cref="BaseTemperatureK"/> &lt;= 0 and != 0).</summary>
        [Setting(SettingKind.Native, "Written as externalWallHeatFluxTemperature (mode flux, kappaMethod solidThermo) when BaseTemperatureK <= 0.")]
        [NativeKey("0/<region>/T", "boundaryField.<base>.q")]
        public float BaseHeatFluxWm2 { get; set; } = 0f;

        /// <summary>Solid base fixed temperature in K (takes precedence over <see cref="BaseHeatFluxWm2"/> when &gt; 0).</summary>
        [Setting(SettingKind.Native, "Written as fixedValue uniform <T> on BasePatches when > 0.")]
        [NativeKey("0/<region>/T", "boundaryField.<base>.value")]
        public float BaseTemperatureK { get; set; } = 0f;

        /// <summary>Optional uniform volumetric heat source in W/m³ inside a solid region (written to <c>constant/&lt;region&gt;/fvOptions</c> when != 0).</summary>
        [Setting(SettingKind.Derived, "Writes scalarSemiImplicitSource (specific rate = Q_vol) to constant/<region>/fvOptions when != 0.")]
        [NativeKey("constant/<region>/fvOptions", "heatSource.injectionRateSuSp.h")]
        public float VolumetricHeatSourceWm3 { get; set; } = 0f;

        /// <summary>
        /// Hydraulic diameter of this fluid region in meters for the inlet turbulence mixing length <c>lMix = 0.07 * D_h</c>
        /// (<c>0</c> = fall back to <see cref="OpenFoamOptions.HydraulicDiameter"/>, else <c>0.02 m</c>).
        /// </summary>
        [Setting(SettingKind.Derived, "Sets lMix = 0.07 * D_h for the inlet k / omega / epsilon values of this fluid region; 0 falls back to OpenFoamOptions.HydraulicDiameter, else 0.02 m.")]
        [NativeKey("0/<region>/k", "internalField / boundaryField.<inlet>.value")]
        [NativeKey("0/<region>/omega", "internalField / boundaryField.<inlet>.value")]
        [NativeKey("0/<region>/epsilon", "internalField / boundaryField.<inlet>.value")]
        public float HydraulicDiameterM { get; set; } = 0f;

        /// <summary>Reference cross-sectional area [m²] for estimating laminar Re = rho * (Q / A_ref) * D_h / mu when VolumetricFlowRate is used without InletVelocityMs (0 = unset).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Used only by post-processing Re estimate when InletVelocityMs <= 0 and VolumetricFlowRate > 0.")]
        public float ReynoldsReferenceAreaM2 { get; set; } = 0f;

        /// <summary>Returns true if this region is a solid region.</summary>
        public bool IsSolid => string.Equals(Kind?.Trim(), "Solid", StringComparison.OrdinalIgnoreCase);

        /// <summary>Deep copy.</summary>
        public ChtRegionSpec Clone()
        {
            var copy = (ChtRegionSpec)MemberwiseClone();
            copy.InsidePoint = InsidePoint != null ? (float[])InsidePoint.Clone() : Array.Empty<float>();
            copy.InletPatches = InletPatches != null ? (string[])InletPatches.Clone() : Array.Empty<string>();
            copy.OutletPatches = OutletPatches != null ? (string[])OutletPatches.Clone() : Array.Empty<string>();
            copy.InletDirection = InletDirection != null ? (float[])InletDirection.Clone() : new[] { 1f, 0f, 0f };
            copy.BasePatches = BasePatches != null ? (string[])BasePatches.Clone() : Array.Empty<string>();
            copy.AdiabaticPatches = AdiabaticPatches != null ? (string[])AdiabaticPatches.Clone() : Array.Empty<string>();
            return copy;
        }
    }

    /// <summary>
    /// Phase 7C: multi-region conjugate heat transfer (CHT) solved with OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c>.
    /// Uses a single conformal domain split with <c>splitMeshRegions -cellZones -overwrite</c> and coupled
    /// <c>compressible::turbulentTemperatureCoupledBaffleMixed</c> interfaces.
    /// Nested under <see cref="OpenFoamOptions.Cht"/> in <c>solvers/openfoam.json</c>; <c>null</c> or
    /// <see cref="Enabled"/> = <c>false</c> leaves existing single-region cases completely unchanged.
    /// </summary>
    [NativeTool("OpenFOAM")]
    public sealed class OpenFoamChtOptions
    {
        /// <summary>Enables multi-region CHT with <c>chtMultiRegionSimpleFoam</c> (default <c>false</c>).</summary>
        [Setting(SettingKind.Derived, "true: application chtMultiRegionSimpleFoam, writes regionProperties, per-region constant/0/system dicts, and runs splitMeshRegions -cellZones.")]
        [NativeKey("system/controlDict", "application")]
        [NativeKey("constant/regionProperties", "regions")]
        public bool Enabled { get; set; } = false;

        /// <summary>Meshing workflow for the conformal multi-region domain: <c>SnappyHexMesh</c> (default) or <c>BlockMeshTopoSet</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Selects conformal multi-region meshing Dict generation: SnappyHexMesh (cellZoneInside inside) or BlockMeshTopoSet (structured topoSet cellZones).")]
        public string MeshingMode { get; set; } = "SnappyHexMesh";

        /// <summary>
        /// Splits regions strictly by <c>cellZone</c> (<c>splitMeshRegions -cellZonesOnly -overwrite</c>, default <c>true</c>).
        /// The background solid region receives an explicit <c>cellZone</c> via <c>topoSet</c> (all cells minus the
        /// fluid cellZones) so no unzoned cells remain. <c>false</c> keeps <c>splitMeshRegions -cellZones -overwrite</c>.
        /// </summary>
        [Setting(SettingKind.Derived, "true: topoSet assigns all non-fluid cells to the background solid cellZone and splitMeshRegions runs with -cellZonesOnly; false: splitMeshRegions -cellZones.")]
        [NativeKey("system/topoSetDict.background", "actions")]
        public bool SplitCellZonesOnly { get; set; } = true;

        /// <summary>List of fluid and solid regions defining the multi-region domain.</summary>
        [Setting(SettingKind.Derived, "Each entry defines a cellZone/region under fluid(...) or solid(...) in constant/regionProperties.")]
        [NativeKey("constant/regionProperties", "regions")]
        public List<ChtRegionSpec> Regions { get; set; } = new();

        /// <summary>Absolute reference/outlet pressure in Pa (default 101325); <c>p_rgh</c> and <c>p</c> are in Pa.</summary>
        [Setting(SettingKind.Native, "Absolute pressure in Pa for outlet p_rgh and initial p/p_rgh fields across regions.")]
        [NativeKey("0/<region>/p_rgh", "internalField / boundaryField.<outlet>.value")]
        [NativeKey("0/<region>/p", "internalField")]
        public float ReferencePressurePa { get; set; } = 101325f;

        /// <summary>Global initial temperature in K used for internal fields and coupled interface initialization (default 293.15 K).</summary>
        [Setting(SettingKind.Native, "Initial uniform temperature T across solid and fluid regions unless overridden by region InletTemperatureK.")]
        [NativeKey("0/<region>/T", "internalField")]
        public float InitialTemperatureK { get; set; } = 293.15f;

        /// <summary>Enables gravity / buoyancy across fluid regions (<c>false</c> writes <c>g = (0 0 0)</c>).</summary>
        [Setting(SettingKind.Derived, "false writes value (0 0 0) to constant/g; true writes Gravity.")]
        [NativeKey("constant/g", "value")]
        public bool EnableBuoyancy { get; set; } = false;

        /// <summary>Gravity vector in m/s² when <see cref="EnableBuoyancy"/> is <c>true</c> (default <c>[0, 0, -9.81]</c>).</summary>
        [Setting(SettingKind.Derived, "Written to constant/g only when EnableBuoyancy is true.")]
        [NativeKey("constant/g", "value")]
        public float[] Gravity { get; set; } = { 0f, 0f, -9.81f };

        /// <summary>Turbulent Prandtl number <c>Prt</c> for turbulent fluid regions (default 0.85).</summary>
        [Setting(SettingKind.Native, "Written to RAS turbulence coefficients and alphat wall functions of turbulent fluid regions.")]
        [NativeKey("constant/<fluid>/turbulenceProperties", "RAS.<model>Coeffs.Prt")]
        [NativeKey("0/<fluid>/alphat", "boundaryField.<wall>.Prt")]
        public float TurbulentPrandtl { get; set; } = 0.85f;

        /// <summary>Maximum permitted orphan/unmatched coupled interface faces after <c>splitMeshRegions</c> (hard gate, default <c>0</c>).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: fails the run if mismatched or one-sided coupled mappedWall faces exceed this count (0 = strictly conformal).")]
        public int MaxInterfaceOrphanFaces { get; set; } = 0;

        /// <summary>Maximum permitted coupled solid–fluid energy balance error in percent (default <c>2.0</c>).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: coupled solid-fluid energy balance error above this fails (Fail) or warns (Warn).")]
        public float MaxCoupledEnergyBalanceErrorPercent { get; set; } = 2.0f;

        /// <summary>Coupled energy balance gate switch: <c>Fail</c> (default), <c>Warn</c> or <c>Off</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate switch for MaxCoupledEnergyBalanceErrorPercent (Off / Warn / Fail).")]
        public string CoupledEnergyBalanceGate { get; set; } = "Fail";

        /// <summary>Number of outer SIMPLE iterations for <c>chtMultiRegionSimpleFoam</c> (<c>system/controlDict endTime</c>).</summary>
        [Setting(SettingKind.Native, "Written to system/controlDict endTime when Cht.Enabled is true.")]
        [NativeKey("system/controlDict", "endTime")]
        public int OuterIterations { get; set; } = 1500;

        /// <summary>Output write interval in iterations (<c>system/controlDict writeInterval</c>).</summary>
        [Setting(SettingKind.Native, "Written to system/controlDict writeInterval when Cht.Enabled is true.")]
        [NativeKey("system/controlDict", "writeInterval")]
        public int WriteInterval { get; set; } = 100;

        /// <summary>Per-region SIMPLE residual target (default <c>1e-5</c>).</summary>
        [Setting(SettingKind.Native, "Written to SIMPLE.residualControl in system/<region>/fvSolution.")]
        [NativeKey("system/<region>/fvSolution", "SIMPLE.residualControl")]
        public float ResidualTarget { get; set; } = 1e-5f;

        /// <summary>Non-orthogonal corrector count for fluid and solid regions (default <c>1</c>, clamped to &gt;= 0).</summary>
        [Setting(SettingKind.Native, "Written (clamped >= 0) to SIMPLE.nNonOrthogonalCorrectors in system/<region>/fvSolution of fluid and solid regions.")]
        [NativeKey("system/<region>/fvSolution", "SIMPLE.nNonOrthogonalCorrectors")]
        public int NonOrthogonalCorrectors { get; set; } = 1;

        /// <summary>Uses <c>cellLimited Gauss linear 1</c> gradients in fluid and solid regions (default <c>false</c> = <c>Gauss linear</c>).</summary>
        [Setting(SettingKind.Derived, "true writes gradSchemes.default cellLimited Gauss linear 1 in fluid and solid fvSchemes; false keeps Gauss linear.")]
        [NativeKey("system/<region>/fvSchemes", "gradSchemes.default")]
        public bool UseCellLimitedGrad { get; set; } = false;

        /// <summary>Non-orthogonal limiter for laplacian/snGrad schemes in fluid and solid regions (default <c>0.5</c>, clamped to [0, 1]).</summary>
        [Setting(SettingKind.Native, "Written (clamped [0, 1]) as laplacianSchemes 'Gauss linear limited <val>' and snGradSchemes 'limited <val>' in fluid and solid fvSchemes.")]
        [NativeKey("system/<region>/fvSchemes", "laplacianSchemes.default")]
        [NativeKey("system/<region>/fvSchemes", "snGradSchemes.default")]
        public float LaplacianLimiter { get; set; } = 0.5f;

        /// <summary>Uses <c>bounded Gauss upwind</c> for <c>div(phi,U|h|K)</c> in fluid regions (default <c>false</c> = linearUpwind).</summary>
        [Setting(SettingKind.Derived, "true writes bounded Gauss upwind for div(phi,U), div(phi,h), div(phi,K) in fluid fvSchemes; false keeps bounded Gauss linearUpwind.")]
        [NativeKey("system/<fluid>/fvSchemes", "divSchemes.div(phi,U) / div(phi,h) / div(phi,K)")]
        public bool UseFirstOrderConvection { get; set; } = false;

        /// <summary>Fluid <c>p_rgh</c> field relaxation (<c>0</c> = automatic 0.3; &gt; 0 clamped to (0.05, 1]).</summary>
        [Setting(SettingKind.Native, "0 = automatic 0.3; > 0 written (clamped (0.05, 1]) to relaxationFactors.fields.p_rgh in fluid fvSolution.")]
        [NativeKey("system/<fluid>/fvSolution", "relaxationFactors.fields.p_rgh")]
        public float RelaxationP { get; set; } = 0f;

        /// <summary>Fluid <c>U</c> equation relaxation (<c>0</c> = automatic 0.7; &gt; 0 clamped to (0.05, 1]).</summary>
        [Setting(SettingKind.Native, "0 = automatic 0.7; > 0 written (clamped (0.05, 1]) to relaxationFactors.equations.U in fluid fvSolution.")]
        [NativeKey("system/<fluid>/fvSolution", "relaxationFactors.equations.U")]
        public float RelaxationU { get; set; } = 0f;

        /// <summary>
        /// Fluid energy equation relaxation <c>"(h|e)"</c> (<c>0</c> = automatic: 0.9 with buoyancy / non-rhoConst, else 0.95;
        /// &gt; 0 clamped to (0.05, 1]). Solid regions always keep <c>h 1</c> (linear PCG conduction is not slowed down).
        /// </summary>
        [Setting(SettingKind.Native, "Fluid only: 0 = automatic (0.9 when buoyancy/non-rhoConst else 0.95); > 0 written (clamped (0.05, 1]) to relaxationFactors.equations.\"(h|e)\". Solid h relaxation stays 1.")]
        [NativeKey("system/<fluid>/fvSolution", "relaxationFactors.equations.\"(h|e)\"")]
        public float RelaxationH { get; set; } = 0f;

        /// <summary>snappyHexMesh mesh-quality <c>maxNonOrtho</c> (default <c>65</c>).</summary>
        [Setting(SettingKind.Native, "Written to meshQualityControls.maxNonOrtho in the CHT snappyHexMeshDict.")]
        [NativeKey("system/snappyHexMeshDict", "meshQualityControls.maxNonOrtho")]
        public int SnappyMaxNonOrtho { get; set; } = 65;

        /// <summary>snappyHexMesh mesh-quality <c>maxInternalSkewness</c> (default <c>4</c>).</summary>
        [Setting(SettingKind.Native, "Written to meshQualityControls.maxInternalSkewness in the CHT snappyHexMeshDict.")]
        [NativeKey("system/snappyHexMeshDict", "meshQualityControls.maxInternalSkewness")]
        public float SnappyMaxInternalSkewness { get; set; } = 4f;

        /// <summary>snappyHexMesh <c>snapControls.nSmoothPatch</c> (default <c>3</c>).</summary>
        [Setting(SettingKind.Native, "Written to snapControls.nSmoothPatch in the CHT snappyHexMeshDict.")]
        [NativeKey("system/snappyHexMeshDict", "snapControls.nSmoothPatch")]
        public int SnappyNSmoothPatch { get; set; } = 3;

        /// <summary>
        /// K2b: before <c>splitMeshRegions</c>, moves fluid cells not reachable from the region's inlet AND outlet patches
        /// (disconnected snappyHexMesh micro-pockets with <c>D[i] == 0</c> in the pressure matrix → SIGFPE) into the
        /// background solid cellZone (default <c>true</c>; no-op without ASCII <c>constant/polyMesh/cellZones</c>).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "true: BFS-prunes fluid cells not connected to inlet and outlet patches into the background solid cellZone before splitMeshRegions (no-op without ASCII constant/polyMesh/cellZones).")]
        public bool PruneDisconnectedFluidPockets { get; set; } = true;

        /// <summary>Uses <c>GAMG</c> (<c>GaussSeidel</c> smoother) instead of <c>PCG/DIC</c> for fluid <c>p_rgh</c> (default <c>false</c>).</summary>
        [Setting(SettingKind.Derived, "true writes solver GAMG; smoother GaussSeidel; tolerance 1e-7; relTol 0.01; maxIter 100 for p_rgh in fluid fvSolution; false keeps PCG/DIC.")]
        [NativeKey("system/<fluid>/fvSolution", "solvers.p_rgh")]
        public bool UseGamgPressureSolver { get; set; } = false;

        /// <summary>Clamps a relaxation override to (0.05, 1]; returns <paramref name="auto"/> when <paramref name="value"/> &lt;= 0.</summary>
        public static float ResolveRelaxation(float value, float auto)
            => value > 0f && float.IsFinite(value) ? Math.Clamp(value, 0.05f, 1f) : auto;

        /// <summary>Deep copy.</summary>
        public OpenFoamChtOptions Clone()
        {
            var copy = (OpenFoamChtOptions)MemberwiseClone();
            copy.Regions = Regions != null ? Regions.Select(r => r.Clone()).ToList() : new List<ChtRegionSpec>();
            copy.Gravity = Gravity != null ? (float[])Gravity.Clone() : new[] { 0f, 0f, -9.81f };
            return copy;
        }
    }
}
