using FluidForge.Core;

namespace FluidForge.Solvers.Su2
{
    /// <summary>
    /// Configuration options for the Gmsh CFD mesher: wind-tunnel dimensions and
    /// boundary-layer field. Loaded from <c>src/projects/&lt;Name&gt;/solvers/gmsh.json</c> and injected
    /// via constructor. Defaults are tuned for accurate simulations
    /// (1000 × 300 × 300 mm tunnel with 14 L wake, prism boundary layer, wake and detail box).
    /// </summary>
    [NativeTool("Gmsh (CFD 3D)")]
    public class GmshMesherOptions : ICalibrationMesherOptions
    {
        // --- Wind tunnel (simulation domain) in mm ---

        /// <summary>
        /// Shape of the simulation domain: <c>"Box"</c> (default) or
        /// <c>"Cylinder"</c>. Case- and whitespace-insensitive; an unknown
        /// name logs a warning and falls back to <c>"Box"</c>.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public string TunnelShape { get; set; } = "Box";

        /// <summary>Edge lengths of the box (only when <see cref="TunnelShape"/> = "Box").</summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelSizeX { get; set; } = 1000.0f;
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelSizeY { get; set; } = 300.0f;
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelSizeZ { get; set; } = 300.0f;

        /// <summary>
        /// Center of the wind tunnel; the model sits at the origin. Default X = 200 mm: for a 50 mm model
        /// in a 1000 mm tunnel this gives 300 mm = 6 L upstream and 700 mm = 14 L downstream.
        /// Recommendation for wake capture: shift the tunnel center downstream (positive X) so at least
        /// 10 body lengths (&gt;= 10 L) remain behind the model.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelCenterX { get; set; } = 200.0f;
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelCenterY { get; set; } = 0.0f;
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelCenterZ { get; set; } = 0.0f;

        // --- Cylindrical wind tunnel (only when TunnelShape = "Cylinder") ---

        /// <summary>Cross-flow diameter; matches the box cross-section.</summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelDiameter { get; set; } = 300.0f;

        /// <summary>Length along X (flow direction).</summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public float TunnelLength { get; set; } = 1000.0f;

        /// <summary>Circumferential segments — controls lateral surface resolution.</summary>
        [Setting(SettingKind.FluidForgeOnly, "FluidForge builds the wind-tunnel surface that Gmsh meshes (no Gmsh option).")]
        public int TunnelSegments { get; set; } = 64;

        // --- Physical domain guarantees (minimum clearances & blockage ratio) ---

        /// <summary>Minimum upstream clearance ahead of the model nose as a multiple of model length L (default 5.0).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Minimum clearance FluidForge enforces when it builds the tunnel.")]
        public float TunnelMinUpstreamFactor { get; set; } = 5.0f;

        /// <summary>Minimum downstream clearance behind the model tail as a multiple of model length L (default 15.0).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Minimum clearance FluidForge enforces when it builds the tunnel.")]
        public float TunnelMinDownstreamFactor { get; set; } = 15.0f;

        /// <summary>Minimum lateral clearance in ±Y and ±Z as a multiple of width B or height H (default 5.0).</summary>
        [Setting(SettingKind.FluidForgeOnly, "Minimum clearance FluidForge enforces when it builds the tunnel.")]
        public float TunnelMinLateralFactor { get; set; } = 5.0f;

        /// <summary>
        /// Maximum allowed blockage ratio A_frontal / A_tunnel in percent (default 0.3%).
        /// Values &lt;= 0 disable automatic blockage expansion.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Enlarges the tunnel until the blockage is below this value.")]
        public float TunnelMaxBlockagePercent { get; set; } = 0.3f;

        // --- Boundary-layer field (Gmsh Threshold Field) ---
        /// <summary>Smallest cell size directly at the wall.</summary>
        [Setting(SettingKind.Derived, "Scaled with the mesh refinement factor and the geometry scale before it is written. Threshold field near the wall.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].SizeMin")]
        public float BoundaryLayerSizeMin { get; set; } = 1.2f;
        /// <summary>Largest cell size far from the model.</summary>
        [Setting(SettingKind.Derived, "Scaled with the mesh refinement factor and the geometry scale before it is written.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].SizeMax")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Mesh.MeshSizeMax")]
        public float BoundaryLayerSizeMax { get; set; } = 120.0f;
        /// <summary>Distance up to which <see cref="BoundaryLayerSizeMin"/> applies.</summary>
        [Setting(SettingKind.Derived, "Scaled with the geometry scale.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].DistMin")]
        public float BoundaryLayerDistMin { get; set; } = 3.0f;
        /// <summary>Distance beyond which <see cref="BoundaryLayerSizeMax"/> applies.</summary>
        [Setting(SettingKind.Derived, "Scaled with the geometry scale; VolumeGrowthRate > 0 replaces it.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].DistMax")]
        public float BoundaryLayerDistMax { get; set; } = 40.0f;

        /// <summary>
        /// Growth of the volume cell size per unit wall distance outside the boundary layer (0 = legacy: grow to
        /// <see cref="BoundaryLayerSizeMax"/> within <see cref="BoundaryLayerDistMax"/>). A value &gt; 0 makes the growth distance
        /// follow from the size range, so the off-body pressure field stays resolved independent of model scale
        /// (0.1-0.2 is typical; the fixed 40 mm default can imply growth rates above 2).
        /// </summary>
        [Setting(SettingKind.Derived, "> 0 computes DistMax from the size difference and this growth rate.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].DistMax")]
        public float VolumeGrowthRate { get; set; } = 0.0f;

        // --- Wake refinement (Wake Box) ---
        /// <summary>
        /// Enable/disable wake refinement (default true: wake resolution affects pressure drag).
        /// </summary>
        [Setting(SettingKind.Derived, "Adds the wake Box field.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3] = Box")]
        public bool WakeRefinement { get; set; } = true;

        /// <summary>Downstream wake-box length as a multiple of model length lenX.</summary>
        [Setting(SettingKind.Derived, "Wake box length in body lengths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].XMax")]
        public float WakeLengthFactor { get; set; } = 2.0f;

        /// <summary>Half-width padding of the wake box in Y and Z as a multiple of lenY and lenZ.</summary>
        [Setting(SettingKind.Derived, "Wake box half width in body widths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].YMin/YMax/ZMin/ZMax")]
        public float WakeWidthFactor { get; set; } = 0.5f;

        /// <summary>
        /// Cell size inside the wake box in mm at mesh factor 1.0; 0 = automatic lenX / 6.0 in the .geo script.
        /// </summary>
        [Setting(SettingKind.Derived, "Scaled with the mesh refinement factor and the geometry scale before it is written.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].VIn")]
        public float WakeCellSize { get; set; } = 0.0f;

        // --- Detail box around and behind the model ---
        /// <summary>
        /// Fine box around and behind the model (near-wake and vortices). Default true;
        /// in 3D it adds significant cell count, so projects like MantaAuv may disable it.
        /// Cell size scales with the mesh refinement factor during calibration.
        /// </summary>
        [Setting(SettingKind.Derived, "Adds the detail Box field around the body.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[5] = Box")]
        public bool DetailBox { get; set; } = true;

        /// <summary>Detail-box length behind the model as a multiple of model length lenX (default 1.5).</summary>
        [Setting(SettingKind.Derived, "Detail box extent in body lengths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[5].XMax")]
        public float DetailBoxLengthFactor { get; set; } = 1.5f;

        /// <summary>Padding in Y and Z as a multiple of lenY and lenZ (default 0.25).</summary>
        [Setting(SettingKind.Derived, "Detail box extent in body widths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[5].YMin/YMax")]
        public float DetailBoxWidthFactor { get; set; } = 0.25f;

        /// <summary>
        /// Minimum Z-padding of the detail box as a fraction of model length L (default 0.15) so
        /// slender/flat bodies are not starved by a tiny <c>DetailBoxWidthFactor * lenZ</c>.
        /// Values &lt;= 0 disable the minimum length padding.
        /// </summary>
        [Setting(SettingKind.Derived, "Minimum detail box height in body lengths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[5].ZMin/ZMax")]
        public float DetailBoxMinHeightLengthFactor { get; set; } = 0.15f;

        /// <summary>Cell size inside the detail box in mm at mesh factor 1.0; 0 = automatic 2.5 * surface cell size.</summary>
        [Setting(SettingKind.Derived, "Scaled with the mesh refinement factor and the geometry scale before it is written. 0 = 2.5 x the base size.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[5].VIn")]
        public float DetailBoxCellSize { get; set; } = 0.0f;

        // --- Curvature-based mesh refinement ---
        /// <summary>
        /// Enable Mesh.MeshSizeFromCurvature (default true); refines curved surfaces and edges.
        /// </summary>
        [Setting(SettingKind.Derived, "All modes (Threshold, Prism, Hexa) write CurvatureElements (20 if <= 0).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Mesh.MeshSizeFromCurvature")]
        public bool MeshSizeFromCurvature { get; set; } = true;

        /// <summary>
        /// Lower bound for curvature-based refinement as a factor on <c>surfaceSize</c> (default 0.5,
        /// clamped internally to [0.1, 1.0]) to prevent tiny voxel artifacts/fillets from exploding cell count.
        /// </summary>
        [Setting(SettingKind.Derived, "Mesh.MeshSizeMin = size x this factor (clamped 0.1..1).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Mesh.MeshSizeMin")]
        public float CurvatureMinSizeFactor { get; set; } = 0.5f;

        // --- Structured boundary layer ---
        /// <summary>
        /// Boundary-layer meshing mode:
        /// <list type="bullet">
        ///   <item><c>"Prism"</c> (default): Structured prism boundary layer extruded from surface triangles (y+ ≈ 1).</item>
        ///   <item><c>"Threshold"</c>: Unstructured tetrahedral mesh with Gmsh Threshold distance field (y+ ≈ 30–70, coarse for SA).</item>
        ///   <item><c>"Hexa"</c>: Structured hexahedral boundary layer extruded from recombined quads.</item>
        /// </list>
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Selects the wall treatment: Threshold size field, or extruded Prism/Hexa layers.")]
        public string BoundaryLayerMode { get; set; } = "Prism";

        /// <summary>Target y+ for the first wall-normal cell height (default 1.5).</summary>
        [Setting(SettingKind.Derived, "First layer height of the extruded layers from y+ (Prism/Hexa modes).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Extrude ... Layers{...}")]
        public float TargetYPlus { get; set; } = 1.5f;

        /// <inheritdoc />
        bool ICalibrationMesherOptions.Is3D => true;

        /// <summary>Minimum number of boundary layers (default 4).</summary>
        [Setting(SettingKind.Derived, "Lower bound of the planned layer count.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Extrude ... Layers{...}")]
        public int BoundaryLayerMinLayers { get; set; } = 4;

        /// <summary>Layer-to-layer growth rate in the boundary layer (default 1.28).</summary>
        [Setting(SettingKind.Derived, "Layer heights grow geometrically with this rate.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Extrude ... Layers{...}")]
        public float BoundaryLayerGrowthRate { get; set; } = 1.28f;

        /// <summary>Fixed layer count; 0 = compute automatically from boundary-layer thickness delta.</summary>
        [Setting(SettingKind.Derived, "Explicit layer count (0 = planned from y+).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Extrude ... Layers{...}")]
        public int BoundaryLayerLayers { get; set; } = 0;

        /// <summary>
        /// Multiplier on boundary-layer thickness to cover: wall layer thickness targets <c>factor * δ</c> (default 1.0).
        /// Literature often recommends 1.2–1.5 so the full boundary layer stays inside the structured zone.
        /// Only applies when <see cref="BoundaryLayerLayers"/> = 0 (automatic layer count).
        /// </summary>
        [Setting(SettingKind.Derived, "Total layer thickness relative to the boundary-layer estimate.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Extrude ... Layers{...}")]
        public float BoundaryLayerCoverage { get; set; } = 1.0f;

        /// <summary>Surface cell size in mm at mesh factor 1.0; 0 = uses BoundaryLayerSizeMin.</summary>
        [Setting(SettingKind.Derived, "Scaled with the mesh refinement factor and the geometry scale before it is written. 0 = BoundaryLayerSizeMin.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Mesh.MeshSizeMax (wall step)")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[2].SizeMin")]
        public float SurfaceCellSize { get; set; } = 0.0f;

        /// <summary>
        /// Elements per 2*Pi radians for curvature-based refinement (default 20; values &lt;= 0 fall back to 20).
        /// Written in every boundary-layer mode (Threshold, Prism, Hexa) when <see cref="MeshSizeFromCurvature"/> is on.
        /// </summary>
        [Setting(SettingKind.Derived, "Written in Threshold, Prism and Hexa modes (20 if <= 0).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Mesh.MeshSizeFromCurvature")]
        public int CurvatureElements { get; set; } = 20;

        /// <summary>Angle threshold in degrees for Gmsh ClassifySurfaces when remeshing the part surface (default 40.0).</summary>
        [Setting(SettingKind.Derived, "Written in radians; a retry ladder may lower it.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "ClassifySurfaces{angle, ...}")]
        public float ClassifyAngleDeg { get; set; } = 40.0f;

        /// <summary>
        /// Symmetry plane for half-model 3D meshing: <c>"None"</c> (default), <c>"Y0"</c> (keeps Y &gt;= 0),
        /// or <c>"Z0"</c> (keeps Z &gt;= 0). Case-insensitive; synchronized with <c>solvers/su2.json</c>.
        /// </summary>
        [Setting(SettingKind.Derived, "Half model: clips the body and tunnel at the plane.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "symmetry surface")]
        public string SymmetryPlane { get; set; } = "None";

        /// <summary>
        /// WP 7.5.5: run time limit in seconds for one Gmsh call; <c>0</c> (default) = no timeout. A timed-out call is
        /// terminated with its process tree and fails the mesh. Omitted from serialized configs when <c>0</c> and excluded
        /// from the config fingerprint.
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Run time limit in seconds for one Gmsh call; 0 = no timeout. Excluded from the config fingerprint.")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int TimeoutSeconds { get; set; } = 0;
    }
}
