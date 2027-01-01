using FluidForge.Core;

namespace FluidForge.Solvers.Su2
{
    /// <summary>
    /// Configuration options for the 2D Gmsh CFD mesher: farfield radius, boundary-layer resolution
    /// (y+, growth rate, minimum layers), contour and field cell sizes, and wake box.
    /// Loaded from <c>solvers/gmsh.json</c> and injected via constructor.
    /// </summary>
    [NativeTool("Gmsh (CFD 2D)")]
    public class Gmsh2DMesherOptions : ICalibrationMesherOptions
    {
        // --- Farfield (simulation domain) ---

        /// <summary>
        /// Circular farfield radius as a multiple of chord length c (default 500, matching NASA TMR grids;
        /// in 2D circulation decays only as 1/r, so too small a farfield distorts lift).
        /// Cells grow outward (<see cref="NearfieldGrowthDistanceFactor"/>), so the large farfield
        /// adds only a few thousand cells.
        /// </summary>
        [Setting(SettingKind.Derived, "Farfield circle radius in chord lengths.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "farfield Circle")]
        public float FarfieldRadiusFactor { get; set; } = 500.0f;

        /// <summary>Number of segments for the farfield circular arcs.</summary>
        [Setting(SettingKind.Derived, "Number of arcs of the farfield circle.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "farfield Circle")]
        public int FarfieldCircleSegments { get; set; } = 64;

        // --- Boundary-layer resolution (BoundaryLayer Field) ---

        /// <summary>Target y+ for the first wall-normal cell height (default 1.0).</summary>
        [Setting(SettingKind.Derived, "First layer height from y+.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].Size")]
        public float TargetYPlus { get; set; } = 1.0f;

        /// <inheritdoc />
        string? ICalibrationMesherOptions.BoundaryLayerMode => "Quad";

        /// <inheritdoc />
        bool ICalibrationMesherOptions.Is3D => false;

        /// <summary>Layer-to-layer growth rate in the boundary layer (default 1.2).</summary>
        [Setting(SettingKind.Native)]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].Ratio")]
        public float BoundaryLayerGrowthRate { get; set; } = 1.2f;

        /// <summary>Minimum number of boundary layers (default 4).</summary>
        [Setting(SettingKind.Derived, "Lower bound of the planned layer count.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].NbLayers")]
        public int BoundaryLayerMinLayers { get; set; } = 4;

        /// <summary>Fixed layer count; 0 = compute automatically from boundary-layer thickness delta.</summary>
        [Setting(SettingKind.Derived, "Explicit layer count (0 = planned from y+).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].NbLayers")]
        public int BoundaryLayerLayers { get; set; } = 0;

        // --- Cell sizes relative to chord length L at mesh factor 1.0 ---

        /// <summary>
        /// Contour cell size as a fraction of reference length/chord L at mesh factor 1.0 (e.g. 0.01 = L/100).
        /// </summary>
        [Setting(SettingKind.Derived, "Surface cell size relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].SizeFar")]
        public float SurfaceCellSizeFactor { get; set; } = 0.01f;

        /// <summary>
        /// Contour cell size in mm at mesh factor 1.0; &gt; 0 overrides SurfaceCellSizeFactor * L.
        /// </summary>
        [Setting(SettingKind.Derived, "Absolute surface cell size (overrides the factor).")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[1].SizeFar")]
        public float SurfaceCellSizeMm { get; set; } = 0.0f;

        /// <summary>Nearfield cell size as a fraction of L at mesh factor 1.0 (e.g. 0.04 = L/25).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].SizeMin")]
        public float NearfieldCellSizeFactor { get; set; } = 0.04f;

        /// <summary>
        /// Farfield cell size as a multiple of L at mesh factor 1.0 (default 25; at radius 500 c this yields
        /// ~1.3k farfield cells). Rule of thumb: radius / 20.
        /// </summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].SizeMax")]
        public float FarfieldCellSizeFactor { get; set; } = 25.0f;

        /// <summary>
        /// Distance from the body (as a multiple of L) over which cell size grows from nearfield to
        /// farfield size. 0 = automatic 0.4 * <see cref="FarfieldRadiusFactor"/>. A long, smooth
        /// transition avoids skewed cells and saves cell count.
        /// </summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "Field[3].DistMax")]
        public float NearfieldGrowthDistanceFactor { get; set; } = 0.0f;

        // --- Wake refinement (Wake Box) ---

        /// <summary>Enable/disable wake refinement box (default true in 2D).</summary>
        [Setting(SettingKind.Derived, "Adds the wake refinement field.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "wake Box field")]
        public bool WakeRefinement { get; set; } = true;

        /// <summary>Downstream wake-box length as a multiple of chord L (default 3.0).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "wake Box field")]
        public float WakeLengthFactor { get; set; } = 3.0f;

        /// <summary>Half-width padding of the wake box in Y as a multiple of chord L (default 0.6).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "wake Box field")]
        public float WakeWidthFactor { get; set; } = 0.6f;

        /// <summary>Cell size inside the wake box as a fraction of L at mesh factor 1.0 (default 0.04).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "wake Box field")]
        public float WakeCellSizeFactor { get; set; } = 0.04f;

        // --- Detail box around and behind the model ---

        /// <summary>
        /// Very fine box around and behind the profile to resolve near-wake and vortices.
        /// Applies to all runs (no special-casing of angle of attack). Scales with the mesh
        /// refinement factor during calibration. Default true.
        /// </summary>
        [Setting(SettingKind.Derived, "Adds the detail box field.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "detail Box field")]
        public bool DetailBox { get; set; } = true;

        /// <summary>Detail-box length behind the trailing edge as a multiple of L (default 1.0).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "detail Box field")]
        public float DetailBoxLengthFactor { get; set; } = 1.0f;

        /// <summary>Detail-box padding above and below the profile as a multiple of L (default 0.25).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "detail Box field")]
        public float DetailBoxWidthFactor { get; set; } = 0.25f;

        /// <summary>Cell size inside the detail box as a fraction of L at mesh factor 1.0 (default 0.01 = L/100).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "detail Box field")]
        public float DetailBoxCellSizeFactor { get; set; } = 0.01f;

        // --- Leading and trailing edges ---

        /// <summary>
        /// Factor on wall cell size at leading and trailing edges (default 0.25 = one quarter of
        /// contour cell size). Leading-edge suction peak and trailing-edge resolution dominate lift
        /// and drag accuracy (per NASA TMR). 1 = no extra edge refinement.
        /// </summary>
        [Setting(SettingKind.Derived, "Leading/trailing edge cell size relative to the surface size.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "edge Distance/Threshold fields")]
        public float EdgeRefinementFactor { get; set; } = 0.25f;

        /// <summary>Distance around leading and trailing edges (as a multiple of L) over which refinement fades out (default 0.1).</summary>
        [Setting(SettingKind.Derived, "Relative to the chord.")]
        [NativeKey("Meshing_*.geo (Gmsh)", "edge Distance/Threshold fields")]
        public float EdgeRefinementDistanceFactor { get; set; } = 0.1f;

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
