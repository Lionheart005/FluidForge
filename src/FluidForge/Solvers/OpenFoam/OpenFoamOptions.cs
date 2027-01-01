using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Configuration options for OpenFOAM meshing (<c>snappyHexMesh</c> / <c>cfMesh</c>)
    /// and steady-state CFD (<c>simpleFoam</c>), loaded from
    /// <c>src/projects/&lt;Name&gt;/solvers/openfoam.json</c>.
    /// </summary>
    [NativeTool("OpenFOAM")]
    public class OpenFoamOptions : ICalibrationSolverOptions
    {
        // --- Domain & backend ---

        /// <summary>Flow domain mode: <c>"Internal3D"</c> (default) or <c>"External3D"</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Selects the case setup: Internal3D (duct with inlet/outlet patches) or External3D (wind tunnel built by blockMesh).")]
        public string DomainMode { get; set; } = "Internal3D";

        /// <summary>Meshing backend: <c>"SnappyHexMesh"</c> (default) or <c>"CfMesh"</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Selects the meshing application: snappyHexMesh or cfMesh cartesianMesh.")]
        public string MesherBackend { get; set; } = "SnappyHexMesh";

        /// <summary>When true, falls back to <c>cfMesh</c> (<c>cartesianMesh</c>) if <c>snappyHexMesh</c> fails.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Runs cfMesh cartesianMesh when snappyHexMesh fails.")]
        public bool FallbackToCfMesh { get; set; } = false;

        /// <summary>OpenFOAM solver application (default <c>"simpleFoam"</c>).</summary>
        [FormerName("Solver")]
        [Setting(SettingKind.Native, "Former name 'Solver' (renamed to the OpenFOAM keyword; not to be confused with Stages[].Solver).")]
        [NativeKey("system/controlDict", "application")]
        public string Application { get; set; } = "simpleFoam";

        /// <summary>
        /// Turbulence model: <c>"kOmegaSST"</c> (default), <c>"kOmegaSSTLM"</c>,
        /// <c>"kEpsilon"</c>, <c>"SpalartAllmaras"</c>, or <c>"laminar"</c>.
        /// </summary>
        [Setting(SettingKind.Native, "'laminar' writes simulationType laminar instead.")]
        [NativeKey("constant/turbulenceProperties", "RAS.RASModel")]
        public string TurbulenceModel { get; set; } = "kOmegaSST";

        /// <summary>Inlet turbulence intensity as a fraction (default 0.05 = 5%); <c>Internal3D</c> only (duct inflow, length scale <c>0.07 * D_h</c>).</summary>
        [Setting(SettingKind.Derived, "Internal3D inlet: k and omega inlet values from I and the mixing length 0.07 * D_h.")]
        [NativeKey("0/k", "boundaryField.<inlet>")]
        [NativeKey("0/omega", "boundaryField.<inlet>")]
        public float TurbulenceIntensity { get; set; } = 0.05f;

        /// <summary>
        /// Freestream turbulence intensity as a fraction for <c>External3D</c> (default 0.002 = 0.2%, typical of towing
        /// tanks, low-turbulence wind tunnels and free flight). Set it to the turbulence level of the modelled inflow.
        /// </summary>
        [Setting(SettingKind.Derived, "External3D freestream k from Tu and the inflow speed.")]
        [NativeKey("0/k", "internalField / inlet")]
        public float FreestreamTurbulenceIntensity { get; set; } = 0.002f;

        /// <summary>
        /// Freestream eddy-to-laminar viscosity ratio <c>nu_t/nu</c> for <c>External3D</c> (default 1.0). The internal-flow
        /// length scale must not be used here: it gives ratios above 10^4 at high Reynolds numbers and contaminates
        /// skin friction and pressure drag.
        /// </summary>
        [Setting(SettingKind.Derived, "External3D freestream omega from nu_t/nu.")]
        [NativeKey("0/omega", "internalField / inlet")]
        [NativeKey("0/nut", "internalField / inlet")]
        public float FreestreamViscosityRatio { get; set; } = 1.0f;

        /// <summary>Hydraulic diameter in meters (0 = auto-derived from inlet patch area).</summary>
        [Setting(SettingKind.Derived, "Mixing length of the inlet turbulence (0 = from the inlet patch area).")]
        [NativeKey("0/omega", "boundaryField.<inlet>")]
        public float HydraulicDiameter { get; set; } = 0.0f;

        // --- Fluid & boundary conditions ---

        /// <summary>Fluid density in kg/m^3 (default 998.2 = water at 20 C).</summary>
        [Setting(SettingKind.Derived, "Kinematic viscosity nu = mu / rho; rhoInlet for mass flow inlets; rhoInf for forces.")]
        [NativeKey("constant/transportProperties", "nu")]
        [NativeKey("0/U", "boundaryField.<inlet>.rhoInlet")]
        public float Density { get; set; } = 998.2f;

        /// <summary>Dynamic viscosity in Pa*s (default 1.002e-3 = water at 20 C).</summary>
        [Setting(SettingKind.Derived, "Written as kinematic viscosity nu = mu / rho.")]
        [NativeKey("constant/transportProperties", "nu")]
        public float DynamicViscosity { get; set; } = 1.002e-3f;

        /// <summary>
        /// Inlet boundary condition type: <c>"Velocity"</c> (default),
        /// <c>"VolumetricFlowRate"</c>, or <c>"MassFlowRate"</c>.
        /// </summary>
        [Setting(SettingKind.Derived, "Velocity -> fixedValue; VolumetricFlowRate / MassFlowRate -> flowRateInletVelocity.")]
        [NativeKey("0/U", "boundaryField.<inlet>.type")]
        public string InletCondition { get; set; } = "Velocity";

        /// <summary>Inlet flow speed in m/s when <see cref="InletCondition"/> is <c>"Velocity"</c>.</summary>
        [Setting(SettingKind.Derived, "Inlet speed times the inlet direction; External3D also forceCoeffs magUInf.")]
        [NativeKey("0/U", "boundaryField.<inlet>.value")]
        [NativeKey("system/controlDict", "functions.forceCoeffs.magUInf")]
        public float InletVelocity { get; set; } = 1.0f;

        /// <summary>Inlet volumetric flow rate in m^3/s when <see cref="InletCondition"/> is <c>"VolumetricFlowRate"</c>.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("0/U", "boundaryField.<inlet>.volumetricFlowRate")]
        public float InletVolumetricFlowRate { get; set; } = 0.0f;

        /// <summary>Inlet mass flow rate in kg/s when <see cref="InletCondition"/> is <c>"MassFlowRate"</c>.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("0/U", "boundaryField.<inlet>.massFlowRate")]
        public float InletMassFlowRate { get; set; } = 0.0f;

        /// <summary>
        /// Optional explicit unit/non-zero inlet velocity direction <c>[dx, dy, dz]</c>.
        /// Empty = auto-derived from negated area-weighted inlet STL normal (or AoA for External3D).
        /// </summary>
        [Setting(SettingKind.Derived, "Empty = negated area-weighted inlet normal (External3D: from AngleOfAttackDeg).")]
        [NativeKey("0/U", "boundaryField.<inlet>.value")]
        public float[] InletDirection { get; set; } = Array.Empty<float>();

        /// <summary>Fixed kinematic outlet pressure <c>p/rho</c> in m^2/s^2 (default 0.0).</summary>
        [Setting(SettingKind.Native, "Kinematic pressure p/rho.")]
        [NativeKey("0/p", "boundaryField.<outlet*>.value")]
        public float OutletPressure { get; set; } = 0.0f;

        /// <summary>Angle of attack in degrees for <c>External3D</c> runs (rotated in the XZ plane).</summary>
        [Setting(SettingKind.Derived, "Rotates the inflow and the force directions in the XZ plane.")]
        [NativeKey("0/U", "internalField / inlet")]
        [NativeKey("system/controlDict", "functions.forceCoeffs.liftDir / dragDir")]
        public float AngleOfAttackDeg { get; set; } = 0.0f;

        /// <summary>
        /// Symmetry plane for <c>External3D</c>: <c>"None"</c> (default), <c>"Y0"</c>, or <c>"Z0"</c>.
        /// </summary>
        [Setting(SettingKind.Derived, "Builds the half model with a symmetryPlane patch at Y=0 or Z=0.")]
        [NativeKey("system/blockMeshDict", "boundary (symmetryPlane)")]
        public string SymmetryPlane { get; set; } = "None";

        // --- Reference quantities ---

        /// <summary>Reference length in meters for Reynolds number and <c>forceCoeffs</c>.</summary>
        [Setting(SettingKind.Native, "Also used by FluidForge for the Reynolds number.")]
        [NativeKey("system/controlDict", "functions.forceCoeffs.lRef")]
        public float ReferenceLength { get; set; } = 0.1f;

        /// <summary>Explicit reference area in m^2 for <c>forceCoeffs</c> (0 = read from <see cref="ReferenceAreaMetric"/>).</summary>
        [Setting(SettingKind.Native, "0 = from ReferenceAreaMetric.")]
        [NativeKey("system/controlDict", "functions.forceCoeffs.Aref")]
        public float ReferenceArea { get; set; } = 0.0f;

        /// <summary>Geometry metric name (in mm^2) used as fallback <c>Aref</c> for <c>External3D</c>.</summary>
        [Setting(SettingKind.Derived, "Geometry metric (mm^2) used as Aref when ReferenceArea is 0.")]
        [NativeKey("system/controlDict", "functions.forceCoeffs.Aref")]
        public string ReferenceAreaMetric { get; set; } = "FrontalArea";

        // --- External3D domain clearances ---

        /// <summary>Upstream wind-tunnel clearance as a multiple of body length L (External3D).</summary>
        [Setting(SettingKind.Derived, "Domain extent upstream in body lengths.")]
        [NativeKey("system/blockMeshDict", "vertices")]
        public float TunnelUpstreamFactor { get; set; } = 5.0f;

        /// <summary>Downstream wind-tunnel clearance as a multiple of body length L (External3D).</summary>
        [Setting(SettingKind.Derived, "Domain extent downstream in body lengths.")]
        [NativeKey("system/blockMeshDict", "vertices")]
        public float TunnelDownstreamFactor { get; set; } = 15.0f;

        /// <summary>Lateral wind-tunnel clearance as a multiple of body width/height (External3D).</summary>
        [Setting(SettingKind.Derived, "Lateral domain extent in body widths/heights.")]
        [NativeKey("system/blockMeshDict", "vertices")]
        public float TunnelLateralFactor { get; set; } = 5.0f;

        // --- Patch names ---

        /// <summary>Inlet patch name in multi-solid STL and OpenFOAM dictionaries.</summary>
        [Setting(SettingKind.Native, "Patch name in the multi-solid STL and every dictionary.")]
        [NativeKey("constant/triSurface + 0/*", "patch name")]
        public string InletPatchName { get; set; } = "inlet";

        /// <summary>Prefix matching outlet patches (e.g. <c>outlet</c>, <c>outlet1</c>, <c>outlet2</c>).</summary>
        [Setting(SettingKind.Native, "Patches whose name starts with this prefix are outlets.")]
        [NativeKey("constant/triSurface + 0/*", "patch name prefix")]
        public string OutletPatchPrefix { get; set; } = "outlet";

        /// <summary>Wall patch name in multi-solid STL and OpenFOAM dictionaries.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("constant/triSurface + 0/*", "patch name")]
        public string WallPatchName { get; set; } = "wall";

        // --- Meshing parameters ---

        /// <summary>Base background cell size in mm at refinement factor 1.0 (default 2.0 mm; 0 = auto-sized from characteristic geometry length).</summary>
        [Setting(SettingKind.Derived, "Background cell size (mm; 0 = auto from CellsPerCharacteristicLength).")]
        [NativeKey("system/blockMeshDict", "blocks (cell counts)")]
        public float BaseCellSizeMm { get; set; } = 2.0f;

        /// <summary>
        /// Target surface cell count per characteristic length (<c>D_h</c> for Internal3D, <c>L</c> for External3D)
        /// when <see cref="BaseCellSizeMm"/> &lt;= 0 (0 = domain default: 20 for Internal3D, 120 for External3D).
        /// </summary>
        [Setting(SettingKind.Derived, "Auto sizing: surface cells per D_h (Internal3D) or L (External3D).")]
        [NativeKey("system/blockMeshDict", "blocks (cell counts)")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.refinementSurfaces.<wall>.level")]
        public float CellsPerCharacteristicLength { get; set; } = 0.0f;

        /// <summary>
        /// Internal3D with automatic sizing: at least this many surface cells across the smallest port (inlet or outlet),
        /// so the mesh of a branched part follows its smallest channel instead of only the inlet. The finer of this and
        /// <see cref="CellsPerCharacteristicLength"/> applies; 0 = off.
        /// </summary>
        [Setting(SettingKind.Derived, "Auto sizing: minimum surface cells across the smallest port.")]
        [NativeKey("system/blockMeshDict", "blocks (cell counts)")]
        public float CellsPerSmallestPort { get; set; } = 0.0f;

        /// <summary>Minimum surface refinement level in <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Derived, "Written as the first number of level (min max); auto sizing adjusts it.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.refinementSurfaces.<wall>.level")]
        public int SurfaceRefinementLevelMin { get; set; } = 1;

        /// <summary>Maximum surface refinement level in <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Derived, "Written as the second number of level (min max); auto sizing adjusts it.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.refinementSurfaces.<wall>.level")]
        public int SurfaceRefinementLevelMax { get; set; } = 2;

        /// <summary>Feature edge angle threshold in degrees for <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Derived, "One value, two keywords: resolveFeatureAngle = x and surfaceFeatureExtract includedAngle = 180 - x.")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.resolveFeatureAngle")]
        [NativeKey("system/surfaceFeatureExtractDict", "extractFromSurfaceCoeffs.includedAngle")]
        public float FeatureAngleDeg { get; set; } = 30.0f;

        /// <summary>Enable boundary-layer prism extrusion (<c>addLayers</c> / <c>cfMesh</c> boundaryLayers).</summary>
        [Setting(SettingKind.Native, "Also enables FluidForge's layer-coverage gate.")]
        [NativeKey("system/snappyHexMeshDict", "addLayers")]
        public bool AddLayers { get; set; } = true;

        /// <summary>Use relative layer sizing in <c>snappyHexMesh</c> (true = <see cref="FinalLayerThickness"/>, false = <see cref="FirstLayerThickness"/>).</summary>
        [Setting(SettingKind.Derived, "Written 1:1 in manual layer mode; with TargetYPlus > 0 and (BaseCellSizeMm <= 0 or BoundaryLayerLayers <= 0) FluidForge's layer planner computes the written value from y+.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.relativeSizes")]
        public bool RelativeLayerSizes { get; set; } = true;

        /// <summary>Number of wall boundary layers (0 = auto-sized from <see cref="TargetYPlus"/> and surface cell size).</summary>
        [Setting(SettingKind.Derived, "Written 1:1 in manual layer mode; with TargetYPlus > 0 and (BaseCellSizeMm <= 0 or BoundaryLayerLayers <= 0) FluidForge's layer planner computes the written value from y+. 0 = auto.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.layers.<wall>.nSurfaceLayers")]
        public int BoundaryLayerLayers { get; set; } = 5;

        /// <summary>Layer-to-layer expansion ratio.</summary>
        [Setting(SettingKind.Derived, "Written 1:1 in manual layer mode; with TargetYPlus > 0 and (BaseCellSizeMm <= 0 or BoundaryLayerLayers <= 0) FluidForge's layer planner computes the written value from y+.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.expansionRatio")]
        public float BoundaryLayerExpansionRatio { get; set; } = 1.2f;

        /// <summary>First layer thickness (meters when <see cref="RelativeLayerSizes"/> is false).</summary>
        [Setting(SettingKind.Derived, "Written 1:1 in manual layer mode; with TargetYPlus > 0 and (BaseCellSizeMm <= 0 or BoundaryLayerLayers <= 0) FluidForge's layer planner computes the written value from y+. Written only when relativeSizes is false.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.firstLayerThickness")]
        public float FirstLayerThickness { get; set; } = 0.05f;

        /// <summary>Final layer thickness ratio (when <see cref="RelativeLayerSizes"/> is true).</summary>
        [Setting(SettingKind.Native, "Written only when relativeSizes is true.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.finalLayerThickness")]
        public float FinalLayerThickness { get; set; } = 0.5f;

        /// <summary>Minimum allowed layer thickness (relative or meters).</summary>
        [Setting(SettingKind.Derived, "Written 1:1 in manual layer mode; with TargetYPlus > 0 and (BaseCellSizeMm <= 0 or BoundaryLayerLayers <= 0) FluidForge's layer planner computes the written value from y+.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.minThickness")]
        public float MinLayerThickness { get; set; } = 0.1f;

        /// <summary>Maximum cells per MPI rank during <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Native, "Serial meshing writes max(maxLocalCells, maxGlobalCells).")]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.maxLocalCells")]
        public int MaxLocalCells { get; set; } = 4_000_000;

        /// <summary>Maximum global cells during <c>snappyHexMesh</c>.</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("system/snappyHexMeshDict", "castellatedMeshControls.maxGlobalCells")]
        public int MaxGlobalCells { get; set; } = 15_000_000;

        /// <summary>Hard <c>checkMesh</c> quality gate on maximum non-orthogonality in degrees.</summary>
        [Setting(SettingKind.Native, "Also FluidForge's checkMesh gate: a mesh above this value fails the mesh stage.")]
        [NativeKey("system/snappyHexMeshDict", "meshQualityControls.maxNonOrtho")]
        public float MaxNonOrthogonality { get; set; } = 65.0f;

        /// <summary>Hard <c>checkMesh</c> quality gate on maximum skewness.</summary>
        [Setting(SettingKind.Native, "One value for both keywords; also FluidForge's checkMesh gate.")]
        [NativeKey("system/snappyHexMeshDict", "meshQualityControls.maxBoundarySkewness")]
        [NativeKey("system/snappyHexMeshDict", "meshQualityControls.maxInternalSkewness")]
        public float MaxSkewness { get; set; } = 4.0f;

        /// <summary>Hard gate on minimum wall boundary-layer coverage percentage when <see cref="AddLayers"/> is true.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: wall layer coverage parsed from the snappyHexMesh log below this fails the mesh stage.")]
        public float MinLayerCoveragePercent { get; set; } = 50.0f;

        /// <summary>
        /// Smallest allowed ratio <c>firstLayerThickness / surfaceCellSize</c> for physics-sized layers
        /// (<see cref="TargetYPlus"/>, auto-sized). snappyHexMesh cannot extrude a very thin first layer from a much
        /// larger surface cell (layers collapse over large areas), so a smaller ratio raises the effective y+ until it
        /// is met (the wall function covers the whole y+ range) and re-plans layer count and expansion. Default 1/30;
        /// <c>0</c> disables the limit.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Layer planner robustness limit: raises the effective y+ when the first layer is too thin for the surface cell.")]
        public float MinFirstLayerToSurfaceCellRatio { get; set; } = 1f / 30f;

        /// <summary>
        /// Gate on the wall layer coverage reported by snappyHexMesh when <see cref="AddLayers"/> is true:
        /// <c>Off</c> (only <see cref="MinLayerCoveragePercent"/>), <c>Warn</c> (warn below 95 %), or <c>Fail</c>
        /// (default; coverage below 85 % fails the mesh stage with reason code <c>LayerCoverage</c>, below 95 % warns).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate switch for the layer coverage (Off / Warn / Fail at 85 %).")]
        public string LayerCoverageGate { get; set; } = "Fail";

        /// <summary>Feature angle in degrees for <c>addLayersControls.featureAngle</c> (default 60).</summary>
        [Setting(SettingKind.Native, "Named with 'Layer' because castellatedMeshControls has a different feature angle (FeatureAngleDeg).")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.featureAngle")]
        public float LayerFeatureAngleDeg { get; set; } = 60f;

        /// <summary>Optional <c>addLayersControls.slipFeatureAngle</c> in degrees; <c>&lt;= 0</c> omits the keyword.</summary>
        [FormerName("SlipFeatureAngleDeg")]
        [Setting(SettingKind.Native, "<= 0 omits the keyword.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.slipFeatureAngle")]
        public float SlipFeatureAngle { get; set; } = 0f;

        /// <summary>Minimum medial-axis angle in degrees for <c>addLayersControls.minMedialAxisAngle</c> (default 90).</summary>
        [FormerName("MinMedialAxisAngleDeg")]
        [Setting(SettingKind.Native)]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.minMedialAxisAngle")]
        public float MinMedialAxisAngle { get; set; } = 90f;

        /// <summary>Maximum thickness-to-medial-axis ratio for <c>addLayersControls.maxThicknessToMedialRatio</c> (default 0.3).</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.maxThicknessToMedialRatio")]
        public float MaxThicknessToMedialRatio { get; set; } = 0.3f;

        /// <summary>Number of relaxation iterations for <c>addLayersControls.nRelaxIter</c> (default 5).</summary>
        [FormerName("LayerRelaxIterations")]
        [Setting(SettingKind.Native, "addLayersControls only (snapControls.nRelaxIter is fixed at 5); at least 1.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.nRelaxIter")]
        public int NRelaxIter { get; set; } = 5;

        /// <summary>Optional relaxed iterations for <c>addLayersControls.nRelaxedIter</c>; <c>&lt;= 0</c> omits the keyword.</summary>
        [FormerName("LayerRelaxedIterations")]
        [Setting(SettingKind.Native, "<= 0 omits the keyword.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.nRelaxedIter")]
        public int NRelaxedIter { get; set; } = 0;

        /// <summary>Optional medial-axis smoothing iterations for <c>addLayersControls.nMedialAxisIter</c>; <c>&lt;= 0</c> omits the keyword.</summary>
        [FormerName("LayerMedialAxisIterations")]
        [Setting(SettingKind.Native, "<= 0 omits the keyword.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.nMedialAxisIter")]
        public int NMedialAxisIter { get; set; } = 0;

        /// <summary>
        /// Domain decomposition method written to <c>system/decomposeParDict</c>:
        /// <c>"scotch"</c> (default), <c>"hierarchical"</c>, <c>"simple"</c>, or <c>"kahip"</c>.
        /// </summary>
        [Setting(SettingKind.Native)]
        [NativeKey("system/decomposeParDict", "method")]
        public string DecompositionMethod { get; set; } = "scotch";

        /// <summary>
        /// When true, runs <c>snappyHexMesh</c> serially on 1 core for deterministic meshing while
        /// keeping <c>simpleFoam</c> parallel across <c>MpiCores</c> (default false).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Runs snappyHexMesh on one core (deterministic mesh) while the solver stays parallel.")]
        public bool SerialSnappyMeshing { get; set; } = false;

        // --- Solver & convergence controls ---

        /// <summary>Maximum steady-state iterations (<c>endTime</c> in <c>controlDict</c>).</summary>
        [Setting(SettingKind.Native, "With ConvergenceCheckInterval > 0 FluidForge advances in blocks up to this value.")]
        [NativeKey("system/controlDict", "endTime")]
        public int EndTime { get; set; } = 1000;

        /// <summary>Field write interval (<c>writeInterval</c> in <c>controlDict</c>).</summary>
        [Setting(SettingKind.Native, "Clamped to [1, endTime].")]
        [NativeKey("system/controlDict", "writeInterval")]
        public int WriteInterval { get; set; } = 200;

        /// <summary>
        /// Optional iteration block size for periodic convergence checks before <see cref="EndTime"/>.
        /// When &gt; 0 and &lt; <see cref="EndTime"/>, <c>simpleFoam</c> advances in blocks of this size,
        /// stopping as soon as convergence is reached and continuing via <c>latestTime</c> otherwise up to <see cref="EndTime"/>.
        /// Default 0 = disabled (single run up to <see cref="EndTime"/>).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Iteration block size for FluidForge's convergence checks (0 = one run up to endTime).")]
        public int ConvergenceCheckInterval { get; set; } = 0;

        /// <summary>SIMPLE residual control target for pressure and velocity/turbulence fields.</summary>
        [Setting(SettingKind.Derived, "Same value for p, U and the turbulence fields; also FluidForge's convergence judge.")]
        [NativeKey("system/fvSolution", "SIMPLE.residualControl.{p, U, (k|omega|epsilon|nuTilda)}")]
        public float ResidualTarget { get; set; } = 1e-4f;

        /// <summary>Use second-order bounded linearUpwind schemes for turbulence transport (<c>k</c>, <c>omega</c>, <c>epsilon</c>, <c>nuTilda</c>).</summary>
        [Setting(SettingKind.Derived, "true: bounded Gauss linearUpwind for k/omega/epsilon/nuTilda instead of upwind.")]
        [NativeKey("system/fvSchemes", "divSchemes.div(phi,k|omega|epsilon|nuTilda)")]
        public bool SecondOrderTurbulence { get; set; } = false;

        /// <summary>Automatically restart <c>simpleFoam</c> from <c>latestTime</c> with tightened <c>residualControl</c> when trailing-window drift exceeds tolerance.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Restarts from latestTime with tighter residualControl when the trailing window drifts.")]
        public bool AutoRestartOnDrift { get; set; } = true;

        /// <summary>Maximum number of automatic convergence restarts when <see cref="AutoRestartOnDrift"/> is true.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Maximum automatic restarts (AutoRestartOnDrift).")]
        public int MaxConvergenceRestarts { get; set; } = 3;

        /// <summary>Lower floor for automatic <c>residualControl</c> tightening during drift restarts.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Lowest residualControl value automatic restarts may set.")]
        public float ResidualTargetFloor { get; set; } = 1e-7f;

        /// <summary>Run <c>potentialFoam</c> prior to <c>simpleFoam</c> for velocity initialization.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Runs potentialFoam before the solver to initialise U.")]
        public bool UsePotentialFoamInit { get; set; } = false;

        /// <summary>Hard verification gate: maximum allowed mass-balance error in percent (default 1.0%).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: mass-balance error of the converged solution above this fails the run.")]
        public float MaxMassBalanceErrorPercent { get; set; } = 1.0f;

        /// <summary>Trailing window length (iterations/samples) for drift and metric averaging.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: trailing window for drift and metric averaging.")]
        public int TrailingWindowIterations { get; set; } = 100;

        /// <summary>
        /// Optional relative trailing window length as a fraction of the total sample count (clamped to [0.01, 0.33],
        /// minimum 50 samples when enabled, capped by the final third). Default 0.0 = disabled (uses fixed <see cref="TrailingWindowIterations"/>).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: trailing window as a fraction of the samples (0 = TrailingWindowIterations).")]
        public float TrailingWindowFraction { get; set; } = 0.0f;

        /// <summary>Maximum allowed relative drift across the trailing window.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: allowed relative drift across the trailing window.")]
        public float RelativeDriftTolerance { get; set; } = 0.005f;

        /// <summary>
        /// Minimum solver iterations required before an <c>UnsteadyStationary</c> oscillation verdict
        /// is accepted as converged (unless <see cref="EndTime"/> is reached). <c>0</c> disables this guard.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: minimum iterations before an UnsteadyStationary verdict is accepted.")]
        public int MinUnsteadyIterations { get; set; } = 2000;

        /// <summary>
        /// Minimum number of complete dominant oscillation periods required inside the trailing averaging
        /// window before an <c>UnsteadyStationary</c> verdict is accepted (unless <see cref="EndTime"/> is reached).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: minimum oscillation periods inside the averaging window.")]
        public float MinUnsteadyPeriods { get; set; } = 2.5f;

        /// <summary>
        /// Optional per-metric absolute drift floor overrides (see <see cref="MetricTolerance"/>).
        /// Empty = use <see cref="MetricTolerance.DefaultAbsolute"/>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Convergence judge: per-metric absolute drift floors.")]
        public Dictionary<string, float> AbsoluteTolerances { get; set; } = new();

        /// <summary>Mark unconverged runs as failed (<see cref="ModelRecord.SimulationFailed"/> = true).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: unconverged runs count as failed.")]
        public bool TreatUnconvergedAsFailed { get; set; } = true;

        /// <summary>Target wall y+ for calibration and post-solve warnings.</summary>
        [Setting(SettingKind.Derived, "Layer planner input (first layer height from y+) and FluidForge's y+ warning.")]
        [NativeKey("system/snappyHexMeshDict", "addLayersControls.firstLayerThickness / nSurfaceLayers")]
        public float TargetYPlus { get; set; } = 5.0f;

        /// <summary>Warning multiplier on <see cref="TargetYPlus"/>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Warns when the achieved y+ exceeds TargetYPlus times this factor.")]
        public float YPlusWarnFactor { get; set; } = 3.0f;

        /// <summary>Run <c>foamToVTK</c> after solving to export VTK post-processing files.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Runs foamToVTK after the solver.")]
        public bool ExportVtk { get; set; } = false;

        // --- Execution & customization ---

        /// <summary>
        /// Explicit path to OpenFOAM's <c>etc/bashrc</c> (empty = auto-detect
        /// <c>/usr/lib/openfoam/openfoam2506/etc/bashrc</c> or fallback paths).
        /// </summary>
        [Setting(SettingKind.Machine, "Path of etc/bashrc.")]
        public string OpenFoamBashrcPath { get; set; } = "";

        /// <summary>
        /// Use OpenFOAM mixed precision (<c>SPDP</c>) when an SPDP build is installed; otherwise the run falls back to <c>DP</c>.
        /// Only affects flow-solver execution (<c>simpleFoam</c>/<c>buoyantSimpleFoam</c>/<c>potentialFoam</c>/
        /// <c>chtMultiRegionSimpleFoam</c>/<c>foamRun</c>); meshing, <c>checkMesh</c>, decomposition and other
        /// utilities always run in <c>DP</c>. The precision actually used is recorded as metric
        /// <c>OpenFoam_UsedSpdp</c> (<c>1</c> = SPDP, <c>0</c> = DP). <c>StandardFine</c> fingerprints are unchanged.
        /// Omitted from serialized configs when <c>false</c> so existing fingerprints stay unchanged.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Use OpenFOAM mixed precision (SPDP: single-precision fields, double-precision linear-solver sums) when an SPDP OpenFOAM build is installed; falls back cleanly to double precision (DP) otherwise.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool MixedPrecision { get; set; } = false;

        /// <summary>Optional path to an SPDP-compiled OpenFOAM <c>etc/bashrc</c> (empty = auto-detect).</summary>
        [Setting(SettingKind.Machine, "Optional path to an SPDP-compiled OpenFOAM etc/bashrc (used when MixedPrecision is true; empty = auto-detect SPDP platform under OpenFoamBashrcPath or ~/software/openfoam-spdp).")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string OpenFoamSpdpBashrcPath { get; set; } = "";

        /// <summary>
        /// MPI launcher used for OpenFOAM parallel runs (default <c>/usr/bin/mpirun</c>,
        /// isolated from Conda/MPICH).
        /// </summary>
        [Setting(SettingKind.Machine, "MPI launcher.")]
        public string MpiRunPath { get; set; } = "/usr/bin/mpirun";

        /// <summary>
        /// WP 7.5.5: run time limit in seconds for one OpenFOAM command (mesher, utility or solver call); <c>0</c> (default) =
        /// no timeout. A timed-out call is terminated with its whole process tree (including MPI ranks) and fails the variant.
        /// Omitted from serialized configs when <c>0</c> and excluded from the config fingerprint, so raising it never blocks
        /// <c>--resume</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Run time limit in seconds for one OpenFOAM command; 0 = no timeout. Excluded from the config fingerprint.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int TimeoutSeconds { get; set; } = 0;

        /// <summary>Optional directory of custom OpenFOAM template files overriding generated dictionaries.</summary>
        [Setting(SettingKind.Native, "Directory of complete dictionaries that replace the generated ones.")]
        [NativeKey("system/* | constant/* | 0/*", "whole file")]
        public string CustomTemplateDirectory { get; set; } = "";

        /// <summary>
        /// Per-dictionary key overrides, e.g. <c>{ "system/fvSolution": { "nNonOrthogonalCorrectors": "2" } }</c>.
        /// </summary>
        [Setting(SettingKind.Native, "Pass-through: any keyword of any generated dictionary, e.g. { \"system/fvSolution\": { \"nNonOrthogonalCorrectors\": \"2\" } }.")]
        [NativeKey("<dictionary>", "<keyword>")]
        public Dictionary<string, Dictionary<string, string>> CustomDictionaryOverrides { get; set; } = new();

        /// <summary>
        /// Maps output metric names in <see cref="ModelRecord.PassiveParameters"/> to post-processed keys
        /// (e.g. <c>{ "PressureDrop": "PressureDrop" }</c> or <c>{ "Drag": "Drag", "Lift": "Lift" }</c>).
        /// A layer that sets <c>ResultMetrics</c> replaces the default entirely (no key-wise merge).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Maps FluidForge metric names to post-processed values (forces, pressure drop).")]
        public Dictionary<string, string> ResultMetrics { get; set; } = new() { ["PressureDrop"] = "PressureDrop" };

        // --- Convective heat transfer (Phase 7B) ---

        /// <summary>
        /// Optional single-region convective heat transfer (<c>buoyantSimpleFoam</c>). <c>null</c> (default) or
        /// <c>Enabled = false</c> keeps the isothermal <c>simpleFoam</c> setup unchanged.
        /// </summary>
        [Setting(SettingKind.Derived, "Sub-object (see the solvers/openfoam.json (Thermal) section); Enabled switches the case to buoyantSimpleFoam with an energy equation.")]
        [NativeKey("system/controlDict", "application")]
        [NativeKey("constant/thermophysicalProperties", "thermoType / mixture")]
        public OpenFoamThermalOptions? Thermal { get; set; }

        // --- Multi-region conjugate heat transfer (Phase 7C) ---

        /// <summary>
        /// Optional multi-region conjugate heat transfer (<c>chtMultiRegionSimpleFoam</c>). <c>null</c> (default) or
        /// <c>Enabled = false</c> keeps single-region cases completely unchanged.
        /// </summary>
        [Setting(SettingKind.Derived, "Sub-object (see the solvers/openfoam.json (Cht) section); Enabled switches the case to chtMultiRegionSimpleFoam with conformal splitMeshRegions interfaces.")]
        [NativeKey("system/controlDict", "application")]
        [NativeKey("constant/regionProperties", "regions")]
        public OpenFoamChtOptions? Cht { get; set; }

        // --- ICalibrationSolverOptions ---

        /// <inheritdoc />
        int ICalibrationSolverOptions.Dimensions => 3;

        /// <inheritdoc />
        IReadOnlyCollection<string> ICalibrationSolverOptions.MonitoredMetricNames
            => (IReadOnlyCollection<string>?)ResultMetrics?.Keys ?? Array.Empty<string>();

        /// <summary>Creates a deep copy of this <see cref="OpenFoamOptions"/> instance.</summary>
        public OpenFoamOptions Clone()
        {
            var copy = (OpenFoamOptions)MemberwiseClone();
            copy.Thermal = Thermal?.Clone();
            copy.Cht = Cht?.Clone();
            copy.InletDirection = InletDirection != null ? (float[])InletDirection.Clone() : Array.Empty<float>();
            copy.ResultMetrics = ResultMetrics != null
                ? new Dictionary<string, string>(ResultMetrics, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            copy.AbsoluteTolerances = AbsoluteTolerances != null
                ? new Dictionary<string, float>(AbsoluteTolerances, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            copy.CustomDictionaryOverrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (CustomDictionaryOverrides != null)
            {
                foreach (var kvp in CustomDictionaryOverrides)
                {
                    copy.CustomDictionaryOverrides[kvp.Key] = kvp.Value != null
                        ? new Dictionary<string, string>(kvp.Value, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
            }
            return copy;
        }
    }
}
