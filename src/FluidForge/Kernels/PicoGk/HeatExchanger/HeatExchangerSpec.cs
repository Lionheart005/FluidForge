using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // =====================================================================================================
    //  Problem-independent specs for the reusable fin / heat-exchanger geometry kernel.
    //  Conventions (all lengths in mm; default build direction = +Z, print bed at the envelope minimum along it):
    //    Rectangular : flow along +X (or ±X/±Y via FlowDirection), heated baseplate occupies Z in
    //                  [Oz, Oz + BaseplateThickness], fins grow +Z, Origin = minimum corner,
    //                  SizeMm = (X, Y, total height Z incl. baseplate).
    //    Cylindrical : axis +Z (= flow direction), Origin = centre of the bottom face, solid core of radius
    //                  InnerRadiusMm, fins grow radially outwards up to OuterRadiusMm (HeatedSurface = Inner) or
    //                  inwards from a heated outer shell (HeatedSurface = Outer).
    //    Annular     : like Cylindrical, but the core is a tube wall (InnerRadiusMm = bore radius, wall thickness
    //                  BaseplateThicknessMm) with an empty bore.
    //    CustomVoxels: arbitrary fluid domain given as signed-distance delegate (negative inside) inside the axis-aligned
    //                  bounds [Origin, Origin + SizeMm]; the heated baseplate is the footprint of the domain within
    //                  BaseplateThicknessMm above the bed (minimum along BuildDirection); fins grow along BuildDirection.
    //  Local fin frame (uFlow, vTransverse, wHeight) = (FlowDirection, wHeight × uFlow, heated-wall normal).
    // =====================================================================================================

    /// <summary>Overall shape of the fin envelope (the channel volume that is filled with fins / fluid).</summary>
    public enum EnvelopeKind { Rectangular, Cylindrical, Annular, CustomVoxels }

    /// <summary>Face of the (axis-aligned) envelope bounds through which a fluid domain enters / leaves.</summary>
    public enum EnvelopeFace { XMin, XMax, ZMin, ZMax, YMin, YMax }

    /// <summary>Heated wall of a cylindrical / annular envelope.</summary>
    public enum HeatedSurfaceKind
    {
        /// <summary>Heated core / tube wall inside, fins grow radially outwards (legacy default).</summary>
        Inner,
        /// <summary>Heated outer shell (e.g. a heated nozzle jacket), fins grow radially inwards.</summary>
        Outer,
        /// <summary>Heated core AND heated outer shell; fins grow outwards from the core.</summary>
        Both
    }

    /// <summary>Technical (regular, analytically parameterised) fin / lamella families.</summary>
    public enum TechnicalFinKind { StraightPlate, WavyCorrugated, PinArray, RadialHelical, OffsetStrip }

    /// <summary>Cross-section of a pin in a <see cref="TechnicalFinKind.PinArray"/>.</summary>
    public enum PinShape { Circular, Teardrop, Diamond }

    /// <summary>Organic / spatially graded fin families.</summary>
    public enum OrganicFinKind { GrowingLamellae, SpatiallyGradedField, TpmsHybrid }

    /// <summary>Implicit minimal-surface (TPMS) core types.</summary>
    public enum TpmsKind { Gyroid, SchwarzD, SplitP }

    /// <summary>Gradient source of <see cref="OrganicFinKind.SpatiallyGradedField"/>.</summary>
    public enum GradientMode
    {
        /// <summary>Pitch / thickness vary linearly along the flow direction (inlet = Start, outlet = End).</summary>
        Linear,
        /// <summary>Pitch / thickness vary with the lateral distance from the channel centreline (centre = Start, edge = End).</summary>
        CenterRadial,
        /// <summary>Pitch / thickness are taken from the 3D delegates <see cref="OrganicFinSpec.PitchField"/> / <see cref="OrganicFinSpec.ThicknessField"/>.</summary>
        Field
    }

    /// <summary>Layout of the separated hot / cold fluid domains of a dual-fluid core.</summary>
    public enum DualFluidLayout
    {
        /// <summary>Rectangular envelope: vertical layers stacked along Y, alternating hot (even) / cold (odd), self-supporting pointed-arch roofs.</summary>
        AlternatingLayers,
        /// <summary>Cylindrical envelope: hot bore inside, cold annulus outside, separated by a solid tube wall (counter-current capable).</summary>
        Coaxial,
        /// <summary>Rectangular envelope: hot / cold labyrinths of a gradient-normalised gyroid, separated by a sheet of SeparatorThicknessMm.</summary>
        TpmsGyroid,
        /// <summary>Rectangular envelope: hot / cold labyrinths of a Schwarz-D surface.</summary>
        TpmsSchwarzD,
        /// <summary>Rectangular envelope: hot / cold labyrinths of a split-P surface.</summary>
        TpmsSplitP
    }

    /// <summary>Port arrangement of the TPMS dual-fluid layouts.</summary>
    public enum DualFluidTpmsFlowMode
    {
        /// <summary>Hot XMin→XMax, cold YMin→YMax; each fluid is smoothly sealed at the faces of the other one.</summary>
        CrossFlow,
        /// <summary>Hot and cold along X in opposite directions; hot ports in the upper, cold ports in the lower part of the X faces (inclined port seals).</summary>
        Counterflow
    }

    /// <summary>Internal fin family inside the channels of a dual-fluid core.</summary>
    public enum DualFluidInternalFinKind { None, WavyRibs, PinArray, HelicalRibs }

    /// <summary>Rectangular strip flange or cylindrical bolt-circle flange.</summary>
    public enum MountFlangeKind { RectangularStrips, BoltCircle }

    /// <summary>
    /// Fin envelope = flow channel volume (see conventions above). Use the factory methods for the four kinds.
    /// </summary>
    public sealed record FinEnvelopeSpec(
        EnvelopeKind Kind,
        Vector3 Origin,
        Vector3 SizeMm = default,
        float OuterRadiusMm = 0f,
        float InnerRadiusMm = 0f,
        float LengthMm = 0f,
        float BaseplateThicknessMm = 1.5f)
    {
        private readonly Vector3 _buildDirection = Vector3.UnitZ;
        private readonly Vector3? _flowDirection;

        public static FinEnvelopeSpec Rectangular(Vector3 origin, Vector3 sizeMm, float baseplateThicknessMm = 1.5f)
            => new(EnvelopeKind.Rectangular, origin, sizeMm, BaseplateThicknessMm: baseplateThicknessMm);

        public static FinEnvelopeSpec Cylindrical(Vector3 origin, float coreRadiusMm, float outerRadiusMm, float lengthMm)
            => new(EnvelopeKind.Cylindrical, origin, OuterRadiusMm: outerRadiusMm, InnerRadiusMm: coreRadiusMm, LengthMm: lengthMm, BaseplateThicknessMm: 0f);

        public static FinEnvelopeSpec Annular(Vector3 origin, float boreRadiusMm, float wallThicknessMm, float outerRadiusMm, float lengthMm)
            => new(EnvelopeKind.Annular, origin, OuterRadiusMm: outerRadiusMm, InnerRadiusMm: boreRadiusMm, LengthMm: lengthMm, BaseplateThicknessMm: wallThicknessMm);

        /// <summary>
        /// Arbitrary (curved, tapered, nozzle-like …) fluid domain. <paramref name="fluidDomainSdf"/> is negative inside the channel;
        /// the heated baseplate is the domain footprint within <paramref name="baseplateThicknessMm"/> above the bed (minimum of the
        /// bounds along the build direction). Inlet / outlet are the bounds faces most aligned with ∓<paramref name="flowDirection"/>.
        /// </summary>
        public static FinEnvelopeSpec Custom(
            Func<Vector3, float> fluidDomainSdf,
            Vector3 boundsMin,
            Vector3 boundsMax,
            float baseplateThicknessMm = 1.5f,
            Vector3? buildDirection = null,
            Vector3? flowDirection = null,
            Func<Vector3, Vector3, string?>? patchClassifier = null,
            Func<Vector3, float>? solidShellSdf = null)
        {
            ArgumentNullException.ThrowIfNull(fluidDomainSdf);
            return new FinEnvelopeSpec(EnvelopeKind.CustomVoxels, boundsMin, boundsMax - boundsMin, BaseplateThicknessMm: baseplateThicknessMm)
            {
                DomainSdf = fluidDomainSdf,
                BuildDirection = buildDirection ?? Vector3.UnitZ,
                FlowDirection = flowDirection ?? Vector3.UnitX,
                PatchClassifier = patchClassifier,
                SolidShellSdf = solidShellSdf
            };
        }

        /// <summary>
        /// Custom envelope from finished voxels (e.g. a boolean of PicoGK primitives). The voxels are wrapped as an exact
        /// signed-distance delegate (closest surface point + inside test); must be called inside an active PicoGK scope and the
        /// voxels must outlive the build.
        /// </summary>
        public static FinEnvelopeSpec Custom(
            Voxels fluidDomain,
            float baseplateThicknessMm = 1.5f,
            Vector3? buildDirection = null,
            Vector3? flowDirection = null,
            Func<Vector3, Vector3, string?>? patchClassifier = null,
            Func<Vector3, float>? solidShellSdf = null)
        {
            ArgumentNullException.ThrowIfNull(fluidDomain);
            fluidDomain.CalculateProperties(out _, out BBox3 box);
            return Custom(VoxelsSdf(fluidDomain), box.vecMin, box.vecMax, baseplateThicknessMm, buildDirection, flowDirection, patchClassifier, solidShellSdf);
        }

        /// <summary>Exact signed distance of a voxel field (negative inside).</summary>
        public static Func<Vector3, float> VoxelsSdf(Voxels voxels)
        {
            ArgumentNullException.ThrowIfNull(voxels);
            return p =>
            {
                float d = voxels.bClosestPointOnSurface(p, out Vector3 q) ? Vector3.Distance(p, q) : 1e3f;
                return voxels.bIsInside(p) ? -d : d;
            };
        }

        // ---------------------------------------------------------------------------------------------
        // Axes & options
        // ---------------------------------------------------------------------------------------------
        /// <summary>Print build direction (normalised; default +Z). Used by the overhang / floating-start gates (and as fin height axis of custom envelopes).</summary>
        public Vector3 BuildDirection
        {
            get => _buildDirection;
            init => _buildDirection = value.LengthSquared() > 1e-12f ? Vector3.Normalize(value) : Vector3.Zero;
        }

        /// <summary>Unit flow direction (default +X for rectangular / custom, +Z for cylindrical / annular).</summary>
        public Vector3 FlowDirection
        {
            get => _flowDirection ?? (IsCylindrical ? Vector3.UnitZ : Vector3.UnitX);
            init => _flowDirection = value.LengthSquared() > 1e-12f ? Vector3.Normalize(value) : Vector3.Zero;
        }

        /// <summary>Cylindrical / annular: which wall is heated (default <see cref="HeatedSurfaceKind.Inner"/>).</summary>
        public HeatedSurfaceKind HeatedSurface { get; init; } = HeatedSurfaceKind.Inner;

        /// <summary>Cylindrical / annular with <see cref="HeatedSurfaceKind.Outer"/> / <see cref="HeatedSurfaceKind.Both"/>: thickness of the solid outer shell (inside OuterRadiusMm).</summary>
        public float OuterShellThicknessMm { get; init; } = 1.5f;

        /// <summary>CustomVoxels: fluid domain signed distance (negative inside).</summary>
        public Func<Vector3, float>? DomainSdf { get; init; }

        /// <summary>CustomVoxels: optional solid housing signed distance (negative inside), clipped to the bounds.</summary>
        public Func<Vector3, float>? SolidShellSdf { get; init; }

        /// <summary>CustomVoxels: optional wall-patch classifier (centroid, outward normal) → patch name; null → default classification.</summary>
        public Func<Vector3, Vector3, string?>? PatchClassifier { get; init; }

        public bool IsRectangular => Kind == EnvelopeKind.Rectangular;
        public bool IsCylindrical => Kind is EnvelopeKind.Cylindrical or EnvelopeKind.Annular;
        public bool IsCustom => Kind == EnvelopeKind.CustomVoxels;
        /// <summary>Rectangular or custom: axis-aligned bounds box [Origin, Origin + SizeMm].</summary>
        public bool IsBoxLike => Kind is EnvelopeKind.Rectangular or EnvelopeKind.CustomVoxels;

        /// <summary>Cylindrical/annular: outer radius of the core / tube wall.</summary>
        public float CoreOuterRadiusMm => Kind == EnvelopeKind.Cylindrical ? InnerRadiusMm : InnerRadiusMm + BaseplateThicknessMm;

        /// <summary>Cylindrical/annular: inner radius of the outer shell (= OuterRadiusMm without shell).</summary>
        public float ShellInnerRadiusMm => HasOuterShell ? OuterRadiusMm - OuterShellThicknessMm : OuterRadiusMm;

        public bool HasOuterShell => IsCylindrical && HeatedSurface != HeatedSurfaceKind.Inner;

        /// <summary>Fins grow towards the axis (heated outer shell).</summary>
        public bool FinsGrowInward => IsCylindrical && HeatedSurface == HeatedSurfaceKind.Outer;

        /// <summary>Height-axis (fin growth direction) of box-like envelopes: +Z for rectangular, BuildDirection for custom.</summary>
        public Vector3 HeightAxis => IsCustom ? BuildDirection : Vector3.UnitZ;

        /// <summary>Minimum of the bounds along <see cref="HeightAxis"/> (box-like envelopes).</summary>
        public float HeightBaseMm => BoxMinAlong(HeightAxis);

        /// <summary>Length of the envelope along the flow direction.</summary>
        public float FlowLengthMm => IsCylindrical ? LengthMm : BoxExtentAlong(FlowDirection);

        /// <summary>
        /// Rectangular: top of the baseplate (Z). Custom: baseplate top along the build direction.
        /// Cylindrical/annular: radius of the heated fin root surface.
        /// </summary>
        public float WallSurfaceMm => Kind switch
        {
            EnvelopeKind.Rectangular => Origin.Z + BaseplateThicknessMm,
            EnvelopeKind.CustomVoxels => HeightBaseMm + BaseplateThicknessMm,
            _ => FinsGrowInward ? ShellInnerRadiusMm : CoreOuterRadiusMm
        };

        /// <summary>Free fin height available between heated wall and envelope boundary (lid / outer radius / shell).</summary>
        public float FreeHeightMm => Kind switch
        {
            EnvelopeKind.Rectangular => SizeMm.Z - BaseplateThicknessMm,
            EnvelopeKind.CustomVoxels => BoxExtentAlong(HeightAxis) - BaseplateThicknessMm,
            _ => ShellInnerRadiusMm - CoreOuterRadiusMm
        };

        /// <summary>Volume of the flow region (envelope above the heated wall) before fins are subtracted (custom: bounds estimate).</summary>
        public float FlowRegionVolumeMm3 => Kind switch
        {
            EnvelopeKind.Rectangular => SizeMm.X * SizeMm.Y * FreeHeightMm,
            EnvelopeKind.CustomVoxels => SizeMm.X * SizeMm.Y * SizeMm.Z * FreeHeightMm / MathF.Max(1e-6f, BoxExtentAlong(HeightAxis)),
            _ => MathF.PI * (ShellInnerRadiusMm * ShellInnerRadiusMm - CoreOuterRadiusMm * CoreOuterRadiusMm) * LengthMm
        };

        public Vector3 Center => IsBoxLike
            ? Origin + SizeMm * 0.5f
            : new Vector3(Origin.X, Origin.Y, Origin.Z + 0.5f * LengthMm);

        /// <summary>Bounding box (min, max) of the whole envelope including the heated wall.</summary>
        public (Vector3 Min, Vector3 Max) Bounds => IsBoxLike
            ? (Origin, Origin + SizeMm)
            : (new Vector3(Origin.X - OuterRadiusMm, Origin.Y - OuterRadiusMm, Origin.Z),
               new Vector3(Origin.X + OuterRadiusMm, Origin.Y + OuterRadiusMm, Origin.Z + LengthMm));

        /// <summary>Bounds face through which the (single) fluid enters (face most anti-aligned with the flow direction).</summary>
        public EnvelopeFace InletFace => FaceAlong(-FlowDirection);

        /// <summary>Bounds face through which the (single) fluid leaves.</summary>
        public EnvelopeFace OutletFace => FaceAlong(FlowDirection);

        /// <summary>Axis-aligned bounds face whose outward normal is most aligned with <paramref name="dir"/>.</summary>
        public static EnvelopeFace FaceAlong(Vector3 dir)
        {
            float ax = MathF.Abs(dir.X), ay = MathF.Abs(dir.Y), az = MathF.Abs(dir.Z);
            if (ax >= ay && ax >= az) return dir.X >= 0f ? EnvelopeFace.XMax : EnvelopeFace.XMin;
            if (ay >= az) return dir.Y >= 0f ? EnvelopeFace.YMax : EnvelopeFace.YMin;
            return dir.Z >= 0f ? EnvelopeFace.ZMax : EnvelopeFace.ZMin;
        }

        /// <summary>Outward unit normal of a bounds face.</summary>
        public static Vector3 FaceNormal(EnvelopeFace face) => face switch
        {
            EnvelopeFace.XMin => -Vector3.UnitX,
            EnvelopeFace.XMax => Vector3.UnitX,
            EnvelopeFace.YMin => -Vector3.UnitY,
            EnvelopeFace.YMax => Vector3.UnitY,
            EnvelopeFace.ZMin => -Vector3.UnitZ,
            _ => Vector3.UnitZ
        };

        /// <summary>Minimum of the envelope bounds projected onto <paramref name="dir"/>.</summary>
        public float BoxMinAlong(Vector3 dir)
        {
            (Vector3 mn, Vector3 mx) = Bounds;
            return MathF.Min(mn.X * dir.X, mx.X * dir.X) + MathF.Min(mn.Y * dir.Y, mx.Y * dir.Y) + MathF.Min(mn.Z * dir.Z, mx.Z * dir.Z);
        }

        /// <summary>Extent of the envelope bounds projected onto <paramref name="dir"/>.</summary>
        public float BoxExtentAlong(Vector3 dir)
        {
            (Vector3 mn, Vector3 mx) = Bounds;
            Vector3 s = mx - mn;
            return MathF.Abs(s.X * dir.X) + MathF.Abs(s.Y * dir.Y) + MathF.Abs(s.Z * dir.Z);
        }

        /// <summary>Validates geometric consistency; throws <see cref="ArgumentException"/> with a clear message.</summary>
        public void Validate()
        {
            if (BuildDirection == Vector3.Zero) throw new ArgumentException("BuildDirection must be a non-zero vector.", nameof(BuildDirection));
            if (FlowDirection == Vector3.Zero) throw new ArgumentException("FlowDirection must be a non-zero vector.", nameof(FlowDirection));
            switch (Kind)
            {
                case EnvelopeKind.Rectangular:
                    if (SizeMm.X <= 0f || SizeMm.Y <= 0f || SizeMm.Z <= 0f)
                        throw new ArgumentException("Rectangular envelope needs a positive SizeMm (X, Y, Z).", nameof(SizeMm));
                    if (BaseplateThicknessMm <= 0f || BaseplateThicknessMm >= SizeMm.Z)
                        throw new ArgumentException("BaseplateThicknessMm must be in (0, SizeMm.Z).", nameof(BaseplateThicknessMm));
                    if (MathF.Abs(FlowDirection.Z) > 1e-3f || (MathF.Abs(FlowDirection.X) < 0.999f && MathF.Abs(FlowDirection.Y) < 0.999f))
                        throw new ArgumentException("Rectangular envelopes need an axis-aligned in-plane FlowDirection (±X or ±Y); fins grow +Z from the baseplate.", nameof(FlowDirection));
                    break;
                case EnvelopeKind.CustomVoxels:
                    if (DomainSdf == null) throw new ArgumentException("CustomVoxels envelope needs a DomainSdf (use FinEnvelopeSpec.Custom).", nameof(DomainSdf));
                    if (SizeMm.X <= 0f || SizeMm.Y <= 0f || SizeMm.Z <= 0f)
                        throw new ArgumentException("CustomVoxels envelope needs positive bounds.", nameof(SizeMm));
                    if (BaseplateThicknessMm <= 0f || BaseplateThicknessMm >= BoxExtentAlong(HeightAxis))
                        throw new ArgumentException("CustomVoxels envelope needs BaseplateThicknessMm in (0, bounds extent along the build direction).", nameof(BaseplateThicknessMm));
                    if (MathF.Abs(Vector3.Dot(FlowDirection, BuildDirection)) > 0.95f)
                        throw new ArgumentException("CustomVoxels FlowDirection must not be parallel to the BuildDirection (fins grow along the build direction).", nameof(FlowDirection));
                    break;
                default:
                    if (LengthMm <= 0f) throw new ArgumentException("Cylindrical/annular envelope needs LengthMm > 0.", nameof(LengthMm));
                    if (InnerRadiusMm <= 0f) throw new ArgumentException("InnerRadiusMm (core / bore radius) must be > 0.", nameof(InnerRadiusMm));
                    if (Kind == EnvelopeKind.Annular && BaseplateThicknessMm <= 0f)
                        throw new ArgumentException("Annular envelope needs a wall thickness (BaseplateThicknessMm) > 0.", nameof(BaseplateThicknessMm));
                    if (HasOuterShell && OuterShellThicknessMm <= 0f)
                        throw new ArgumentException("OuterShellThicknessMm must be > 0 for a heated outer shell.", nameof(OuterShellThicknessMm));
                    if (ShellInnerRadiusMm <= CoreOuterRadiusMm)
                        throw new ArgumentException("OuterRadiusMm must exceed the heated wall radius.", nameof(OuterRadiusMm));
                    if (MathF.Abs(MathF.Abs(FlowDirection.Z) - 1f) > 1e-3f)
                        throw new ArgumentException("Cylindrical/annular envelopes need FlowDirection = ±Z (axis).", nameof(FlowDirection));
                    break;
            }
        }
    }

    /// <summary>
    /// Technical fin specification. <see cref="ThicknessMm"/> is the lamella/plate thickness (pins: diameter / width across the
    /// flow). <see cref="PitchMm"/> is the lateral pitch (pins: pitch across the flow, radial/helical: unused → <see cref="FinCount"/>).
    /// In cylindrical / annular envelopes the lateral direction is the circumference at the fin root (integer element count).
    /// </summary>
    public sealed record TechnicalFinSpec(
        TechnicalFinKind Kind,
        FinEnvelopeSpec Envelope,
        float FinHeightMm,
        float ThicknessMm,
        float PitchMm)
    {
        // WavyCorrugated
        public float WaveAmplitudeMm { get; init; } = 1.0f;
        public float WaveLengthMm { get; init; } = 10.0f;
        /// <summary>Phase shift between adjacent lamellae [rad]; 0 = in-phase (constant channel), π = anti-phase.</summary>
        public float PhaseOffsetRad { get; init; } = 0f;

        // PinArray
        public PinShape PinShape { get; init; } = PinShape.Circular;
        /// <summary>Streamwise pin pitch (0 → <see cref="PitchMm"/>).</summary>
        public float PinPitchXMm { get; init; } = 0f;
        public bool Staggered { get; init; } = false;
        /// <summary>Total pin length along the flow for teardrop / diamond (0 → 2.2 × width).</summary>
        public float PinLengthMm { get; init; } = 0f;

        // RadialHelical (cylindrical / annular envelopes)
        public int FinCount { get; init; } = 12;
        /// <summary>Helical twist of each fin around the axis [deg per mm axial length]; 0 = straight axial fins.</summary>
        public float TwistDegPerMm { get; init; } = 0f;
        /// <summary>Spiral sweep: angular offset of the fin tip against its root [deg]; 0 = purely radial plates.</summary>
        public float SpiralSweepDeg { get; init; } = 0f;

        // OffsetStrip
        public float SegmentLengthMm { get; init; } = 6.0f;
        /// <summary>Streamwise interruption between consecutive segments.</summary>
        public float SegmentGapMm { get; init; } = 1.5f;
        /// <summary>Lateral offset of every second segment as a fraction of <see cref="PitchMm"/>.</summary>
        public float OffsetFraction { get; init; } = 0.5f;

        /// <summary>Smooth-min (concave) root fillet between fins and the heated wall (0 = sharp root).</summary>
        public float BaseFilletRadiusMm { get; init; } = 0f;

        /// <summary>Distance between fin tips and the lid / outer radius is kept free (≥ 0).</summary>
        public float TipClearanceMm => MathF.Max(0f, Envelope.FreeHeightMm - FinHeightMm);
    }

    /// <summary>
    /// Organic fin specification: growing/branching lamellae, spatially graded lamella field or implicit TPMS core.
    /// All three families support rectangular, cylindrical, annular and custom envelopes.
    /// </summary>
    public sealed record OrganicFinSpec(
        OrganicFinKind Kind,
        FinEnvelopeSpec Envelope,
        float FinHeightMm)
    {
        // ---- GrowingLamellae (flow-aligned, thick root, self-supporting Y-bifurcation into finer secondary lamellae) ----
        public float RootPitchMm { get; init; } = 6.0f;
        public float RootThicknessMm { get; init; } = 2.4f;
        /// <summary>Height above the heated wall at which each lamella starts to split (0 → 40 % of the fin height).</summary>
        public float SplitHeightMm { get; init; } = 0f;
        /// <summary>
        /// Tip / root thickness ratio τ (0 &lt; τ ≤ 1), applied as √τ below and √τ above the split; child tip thickness =
        /// √τ · (RootThickness·√τ − (B−1)·BranchGap) / B.
        /// </summary>
        public float ThicknessTaper { get; init; } = 0.75f;
        public int BranchCount { get; init; } = 2;
        /// <summary>Material reserve per crotch: defines the child tip thickness (see <see cref="ThicknessTaper"/>); the split itself is a continuous Y.</summary>
        public float BranchGapMm { get; init; } = 1.5f;
        /// <summary>Number of recursive bifurcation levels (1..3; 2 → 1→B→B² lamellae, 45°-self-supporting Y-splits).</summary>
        public int BranchLevels { get; init; } = 1;
        /// <summary>Maximum lateral spread slope of the children (tan of the lean angle, ≤ 1 = 45°; default 0.75 ≈ 37°).</summary>
        public float BranchSpreadSlope { get; init; } = 0.75f;
        /// <summary>Yaw of the lamellae against the flow direction [deg]; lateral trimming at the envelope sides may create slivers.</summary>
        public float FlowAlignmentDeg { get; init; } = 0f;
        /// <summary>Amplitude of a sinusoidal lateral meander of the lamellae along the flow (organic, streamline-like).</summary>
        public float CurvatureAmplitudeMm { get; init; } = 0f;
        public float CurvatureWaveLengthMm { get; init; } = 20f;
        /// <summary>Optional lateral offset field [mm] of the lamella centrelines (e.g. follow the streamlines of a bent channel).</summary>
        public Func<Vector3, float>? StreamlineOffsetField { get; init; }
        /// <summary>Root pitch at the outlet (linear along the flow; 0 → <see cref="RootPitchMm"/>). Lamella count is fixed by the larger pitch.</summary>
        public float RootPitchEndMm { get; init; } = 0f;
        /// <summary>Fin height at the outlet (linear along the flow; 0 → <see cref="OrganicFinSpec.FinHeightMm"/>).</summary>
        public float FinHeightEndMm { get; init; } = 0f;

        // ---- SpatiallyGradedField ----
        public GradientMode GradientMode { get; init; } = GradientMode.Linear;
        public float PitchStartMm { get; init; } = 6.0f;
        public float PitchEndMm { get; init; } = 3.0f;
        public float ThicknessStartMm { get; init; } = 1.0f;
        public float ThicknessEndMm { get; init; } = 1.6f;
        /// <summary>Local pitch [mm] at a full 3D world point (only <see cref="GradientMode.Field"/>).</summary>
        public Func<Vector3, float>? PitchField { get; init; }
        /// <summary>Local wall thickness [mm] at a full 3D world point (only <see cref="GradientMode.Field"/>).</summary>
        public Func<Vector3, float>? ThicknessField { get; init; }

        // ---- TpmsHybrid ----
        public TpmsKind TpmsKind { get; init; } = TpmsKind.Gyroid;
        /// <summary>Unit-cell size at the inlet.</summary>
        public float CellSizeMm { get; init; } = 8.0f;
        /// <summary>Unit-cell size at the outlet (0 → same as <see cref="CellSizeMm"/>).</summary>
        public float CellSizeEndMm { get; init; } = 0f;
        /// <summary>Sheet wall thickness at the heated wall.</summary>
        public float WallThicknessMm { get; init; } = 1.2f;
        /// <summary>Sheet wall thickness at the fin tips (0 → same as <see cref="WallThicknessMm"/>).</summary>
        public float WallThicknessTipMm { get; init; } = 0f;
        /// <summary>Optional 3D cell-size field [mm] (overrides the linear CellSizeMm → CellSizeEndMm grading).</summary>
        public Func<Vector3, float>? CellSizeField { get; init; }
        /// <summary>Optional 3D sheet-thickness field [mm] (overrides WallThicknessMm → WallThicknessTipMm).</summary>
        public Func<Vector3, float>? WallThicknessField { get; init; }
        /// <summary>Smooth-union radius that blends lamellae / TPMS sheets into the heated wall and branch crotches (fillet).</summary>
        public float RootBlendMm { get; init; } = 0.8f;
        /// <summary>Open plenum length (no TPMS) at inlet and outlet end of the envelope.</summary>
        public float HeaderLengthMm { get; init; } = 0f;
        /// <summary>Smooth (rounded, vertically anchored) transition length of the TPMS core into the open headers / side boundaries.</summary>
        public float HeaderBlendMm { get; init; } = 1.0f;
        /// <summary>Cell stretch factor along the build direction (≥ 1 steepens the sheets → less overhang); 0 → automatic (1.8).</summary>
        public float CellStretchAlongBuild { get; init; } = 0f;
    }

    /// <summary>Lightweight internal fin family inside the channels of a dual-fluid core.</summary>
    public sealed record DualFluidInternalFinSpec(DualFluidInternalFinKind Kind, float PitchMm = 4f, float ThicknessMm = 1.2f)
    {
        /// <summary>WavyRibs: lateral wave amplitude of the ribs along the flow.</summary>
        public float AmplitudeMm { get; init; } = 0.6f;
        /// <summary>WavyRibs: wavelength along the flow.</summary>
        public float WaveLengthMm { get; init; } = 10f;
        /// <summary>HelicalRibs: twist around the axis [deg / mm] (AlternatingLayers: rib yaw ramp, kept ≤ 45° overhang by validation).</summary>
        public float TwistDegPerMm { get; init; } = 0f;
        /// <summary>Rib height (0 → full span of the channel / annulus; bore ribs: 0 → 45 % of the bore radius).</summary>
        public float HeightMm { get; init; } = 0f;
        public static DualFluidInternalFinSpec None { get; } = new(DualFluidInternalFinKind.None);
    }

    /// <summary>Dual-fluid (hot / cold) core with a guaranteed solid separator wall.</summary>
    public sealed record DualFluidSpec(DualFluidLayout Layout, FinEnvelopeSpec Envelope)
    {
        /// <summary>AlternatingLayers: number of vertical layers along Y (even = hot, odd = cold). ≥ 2.</summary>
        public int LayerCount { get; init; } = 2;
        /// <summary>Solid separator wall between the hot and cold domain.</summary>
        public float SeparatorThicknessMm { get; init; } = 1.2f;
        /// <summary>Outer housing wall thickness.</summary>
        public float OuterWallThicknessMm { get; init; } = 1.5f;
        /// <summary>Coaxial: radius of the hot bore.</summary>
        public float HotRadiusMm { get; init; } = 4.0f;
        /// <summary>Cold fluid flows against the hot fluid direction (AlternatingLayers / Coaxial).</summary>
        public bool Counterflow { get; init; } = true;
        /// <summary>Coaxial: radial support ribs at the bottom (print-bed) end of the cold annulus that hold the separator tube (no overhanging bridge).</summary>
        public int SupportRibCount { get; init; } = 3;
        public float SupportRibLengthMm { get; init; } = 2.5f;
        public float SupportRibThicknessMm { get; init; } = 1.2f;
        /// <summary>Design overhang angle of roofs / port seals (deg from the build direction; &lt; 45° leaves margin for surface discretisation).</summary>
        public float RoofOverhangDeg { get; init; } = 40f;

        // ---- TPMS layouts ----
        public float TpmsCellSizeMm { get; init; } = 8f;
        /// <summary>Cell size at the hot outlet (linear along X; 0 → same as <see cref="TpmsCellSizeMm"/>).</summary>
        public float TpmsCellSizeEndMm { get; init; } = 0f;
        /// <summary>Smooth seal transition length at the port faces of the other fluid.</summary>
        public float TpmsHeaderBlendMm { get; init; } = 1.5f;
        public DualFluidTpmsFlowMode TpmsFlowMode { get; init; } = DualFluidTpmsFlowMode.CrossFlow;
        /// <summary>Cell stretch factor along the build direction (0 → automatic 1.8).</summary>
        public float TpmsCellStretchAlongBuild { get; init; } = 0f;

        // ---- internal fins (AlternatingLayers / Coaxial) ----
        public DualFluidInternalFinSpec? InternalHotFins { get; init; }
        public DualFluidInternalFinSpec? InternalColdFins { get; init; }

        public bool IsTpms => Layout is DualFluidLayout.TpmsGyroid or DualFluidLayout.TpmsSchwarzD or DualFluidLayout.TpmsSplitP;
    }

    /// <summary>
    /// Manufacturability limits that are verified BEFORE any CFD run (see <see cref="HeatExchangerPartAssembler"/>).
    /// </summary>
    public sealed record HeatExchangerPrintabilitySpec(
        float MinWallThicknessMm = 0.6f,
        float MinChannelGapMm = 0.8f,
        float MaxOverhangDeg = 45f,
        float VoxelSizeMm = 0.5f)
    {
        /// <summary>Maximum tolerated number of floating starts (downward-facing local minima along the build direction above the bed).</summary>
        public int MaxFloatingStarts { get; init; } = 0;
        /// <summary>Maximum tolerated unsupported overhang area (steeper than MaxOverhangDeg, bed contact excluded) / total solid area.</summary>
        public float MaxOverhangAreaFraction { get; init; } = 0.05f;
        /// <summary>Tolerated share of solid (wall check) / fluid (gap check) volume that may vanish in the morphological opening.</summary>
        public float ThinFeatureVolumeFraction { get; init; } = 0.02f;
        /// <summary>Safety shave of the hot→cold dilation radius to absorb sub-voxel surface noise.</summary>
        public float LeakToleranceMm { get; init; } = 0.15f;
        /// <summary>Enables the voxel-based morphological wall/gap verification (the analytic gate always runs).</summary>
        public bool VerifyVoxelWallAndGap { get; init; } = true;
        /// <summary>Maximum fluid volume in shells that do not connect inlet AND outlet (trapped powder / dead pockets) / total fluid volume.</summary>
        public float MaxTrappedFluidVolumeFraction { get; init; } = 0.005f;
        /// <summary>Every fluid domain must contain at least one closed shell that touches its inlet and its outlet.</summary>
        public bool RequireInletOutletConnectivity { get; init; } = true;
        /// <summary>
        /// When false, the unsupported-overhang area is still measured and reported (<see cref="HeatExchangerGateReport.OverhangAreaFraction"/>)
        /// but never added as a violation (project without an overhang limit). Default true = legacy behaviour.
        /// </summary>
        public bool EnforceOverhangGate { get; init; } = true;
        /// <summary>When false, floating starts are still counted and reported but never added as a violation. Default true = legacy behaviour.</summary>
        public bool EnforceFloatingStartGate { get; init; } = true;
    }

    /// <summary>Configurable patch names of the multi-patch fluid export (defaults are the legacy single-fluid names).</summary>
    public sealed record PatchNamingSpec(
        string Inlet = "inlet",
        string Outlet = "outlet",
        string HeatedWalls = "heated_walls",
        string AdiabaticWalls = "adiabatic_walls",
        string InterfaceWalls = "interface_walls")
    {
        public static PatchNamingSpec Default { get; } = new();

        internal void Validate()
        {
            string[] all = { Inlet, Outlet, HeatedWalls, AdiabaticWalls, InterfaceWalls };
            if (all.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Patch names must not be empty.");
            if (all.Distinct(StringComparer.Ordinal).Count() != all.Length) throw new ArgumentException("Patch names must be distinct.");
        }
    }

    /// <summary>
    /// Flexible mounting flange: rectangular strips on selectable sides of a rectangular baseplate (configurable hole count) or a
    /// cylindrical bolt-circle ring flange at the print-bed end of a cylindrical / annular part with a solid outer shell.
    /// </summary>
    public sealed record MountFlangeSpec(MountFlangeKind Kind)
    {
        // RectangularStrips
        public float WidthMm { get; init; } = 8f;
        public bool YMinSide { get; init; } = true;
        public bool YMaxSide { get; init; } = true;
        public bool XMinSide { get; init; } = false;
        public bool XMaxSide { get; init; } = false;
        public int HolesPerSide { get; init; } = 2;

        // BoltCircle
        public float FlangeOuterRadiusMm { get; init; } = 0f;
        public float BoltCircleRadiusMm { get; init; } = 0f;
        public int BoltCount { get; init; } = 4;

        // common
        public float HoleRadiusMm { get; init; } = 1.5f;
        /// <summary>Flange thickness along the build direction (0 → baseplate thickness / 2 mm for bolt circles).</summary>
        public float FlangeThicknessMm { get; init; } = 0f;

        public static MountFlangeSpec Strips(float widthMm, float holeRadiusMm = 1.5f) => new(MountFlangeKind.RectangularStrips) { WidthMm = widthMm, HoleRadiusMm = holeRadiusMm };
    }

    /// <summary>Optional export options of <see cref="HeatExchangerPartAssembler"/>.</summary>
    public sealed record HeatExchangerAssemblyOptions(string OutputDirectory, string BaseName = "geometry")
    {
        /// <summary>Rectangular only: width of a mounting flange on both lateral sides of the baseplate (0 = none). Legacy shortcut of <see cref="MountFlange"/>.</summary>
        public float MountFlangeWidthMm { get; init; } = 0f;
        public float MountHoleRadiusMm { get; init; } = 1.5f;
        /// <summary>Flexible flange (takes precedence over <see cref="MountFlangeWidthMm"/>).</summary>
        public MountFlangeSpec? MountFlange { get; init; }
        /// <summary>Writes <c>zones_manifest.json</c> for <c>render_inspection_sheet.py</c>.</summary>
        public bool WriteZonesManifest { get; init; } = true;
        /// <summary>Patch names (defaults: inlet / outlet / heated_walls / adiabatic_walls / interface_walls).</summary>
        public PatchNamingSpec PatchNaming { get; init; } = PatchNamingSpec.Default;
        /// <summary>
        /// Computes <see cref="HeatExchangerBuildResult.ShapeDescriptor"/> (pure measurements, no gate). null = automatic: only for
        /// field geometries (<see cref="HeatExchangerGeometry.FieldDiagnostics"/> set), so legacy builds pay no extra runtime.
        /// </summary>
        public bool? ComputeShapeDescriptor { get; init; }
    }

    /// <summary>Analytic nominal minimum wall / channel gap of a parameter set (no voxels needed).</summary>
    public sealed record FinNominalMetrics(float MinWallMm, float MinGapMm, string Description)
    {
        /// <summary>Analytic maximum overhang angle of the designed surfaces against the build direction [deg] (NaN = not analysed).</summary>
        public float MaxOverhangDeg { get; init; } = float.NaN;
    }

    /// <summary>A separate fluid domain of a heat-exchanger geometry (single fluid: "fluid"; dual: "hot" / "cold").</summary>
    public sealed record FluidDomain(string Name, Voxels Fluid, EnvelopeFace InletFace, EnvelopeFace OutletFace)
    {
        /// <summary>Optional restriction of the inlet ports on the inlet face (e.g. upper half for counterflow TPMS); null = whole face.</summary>
        public Func<Vector3, bool>? InletRegion { get; init; }
        /// <summary>Optional restriction of the outlet ports on the outlet face.</summary>
        public Func<Vector3, bool>? OutletRegion { get; init; }
        /// <summary>
        /// Optional explicit ports on arbitrary (oblique / lateral / curved) parts of the domain boundary. When set and non-empty,
        /// inlet / outlet classification uses only these ports (inlets first); <see cref="InletFace"/> / <see cref="OutletFace"/>
        /// and the face regions are ignored for port detection. null = legacy axis-aligned face ports.
        /// </summary>
        public IReadOnlyList<TwoFluidPort>? ExplicitPorts { get; init; }
    }

    /// <summary>
    /// Voxel geometry produced by the builders: solid (baseplate + fins [+ flange]) and one or two fluid domains.
    /// Owns all voxel fields; mutable on purpose so callers can post-process before assembling.
    /// </summary>
    public sealed class HeatExchangerGeometry : IDisposable
    {
        public HeatExchangerGeometry(
            FinEnvelopeSpec envelope,
            Voxels solid,
            IReadOnlyList<FluidDomain> domains,
            FinNominalMetrics nominal,
            bool hasHeatedBase)
        {
            Envelope = envelope ?? throw new ArgumentNullException(nameof(envelope));
            Solid = solid ?? throw new ArgumentNullException(nameof(solid));
            Domains = domains ?? throw new ArgumentNullException(nameof(domains));
            Nominal = nominal ?? throw new ArgumentNullException(nameof(nominal));
            HasHeatedBase = hasHeatedBase;
        }

        public FinEnvelopeSpec Envelope { get; }
        public Voxels Solid { get; set; }
        public IReadOnlyList<FluidDomain> Domains { get; }
        public FinNominalMetrics Nominal { get; }
        public bool HasHeatedBase { get; }
        public bool IsDualFluid => Domains.Count > 1;
        /// <summary>Exact flow-region volume when known (custom envelopes); otherwise the envelope estimate is used.</summary>
        public float? FlowRegionVolumeMm3 { get; set; }
        /// <summary>Probe depth used to separate interface walls (towards the other fluid / fins) from the outer housing (dual fluid).</summary>
        public float WallProbeDepthMm { get; set; } = 4f;
        /// <summary>Build diagnostics of field-driven geometries (<see cref="TwoFluidFieldBuilder"/>); null for all other builders.</summary>
        public TwoFluidBuildDiagnostics? FieldDiagnostics { get; set; }

        public void Dispose()
        {
            Solid.Dispose();
            foreach (FluidDomain d in Domains) d.Fluid.Dispose();
        }
    }

    /// <summary>Outcome of the pre-solve manufacturability gates (also attached to <see cref="HeatExchangerGateException"/>).</summary>
    public sealed record HeatExchangerGateReport(
        bool Passed,
        IReadOnlyList<string> Violations,
        IReadOnlyList<string> Warnings,
        float NominalMinWallMm,
        float NominalMinGapMm,
        float ThinWallVolumeMm3,
        float ThinGapVolumeMm3,
        int HotColdLeakVoxels,
        int FloatingStartCount,
        float OverhangAreaFraction)
    {
        /// <summary>The voxel min-wall opening ran (false: disabled or MinWall &lt; 2 voxels → <see cref="ThinWallVolumeMm3"/> = -1).</summary>
        public bool ThinWallCheckExecuted { get; init; }
        /// <summary>The voxel min-gap opening ran for every fluid domain (false → <see cref="ThinGapVolumeMm3"/> = -1).</summary>
        public bool ThinGapCheckExecuted { get; init; }
        /// <summary>Nominal AND (if executed) voxel min-wall check passed.</summary>
        public bool MinWallOk { get; init; } = true;
        /// <summary>Nominal AND (if executed) voxel min-channel-gap check passed.</summary>
        public bool MinChannelGapOk { get; init; } = true;
        /// <summary>Every fluid domain has a closed shell that connects its inlet and outlet.</summary>
        public bool InletOutletConnected { get; init; } = true;
        /// <summary>Fluid volume in shells that do not connect inlet and outlet [mm³].</summary>
        public float TrappedFluidVolumeMm3 { get; init; }
        /// <summary>Trapped / total positive fluid volume.</summary>
        public float TrappedFluidVolumeFraction { get; init; }
        /// <summary>Number of positive fluid shells that do not connect inlet and outlet.</summary>
        public int DisconnectedFluidShellCount { get; init; }
        /// <summary>Unsupported overhang area [mm²].</summary>
        public float OverhangAreaMm2 { get; init; }

        public static HeatExchangerGateReport Analytic(IReadOnlyList<string> violations, IReadOnlyList<string> warnings, FinNominalMetrics nominal)
            => new(violations.Count == 0, violations, warnings, nominal.MinWallMm, nominal.MinGapMm, -1f, -1f, 0, 0, 0f);
    }

    /// <summary>Thrown by <see cref="HeatExchangerPartAssembler"/> when a manufacturability gate rejects the geometry before CFD.</summary>
    public sealed class HeatExchangerGateException : InvalidOperationException
    {
        public HeatExchangerGateException(HeatExchangerGateReport report)
            : base("Heat-exchanger manufacturability gate failed: " + string.Join(" | ", report.Violations))
        {
            Report = report;
        }

        public HeatExchangerGateReport Report { get; }
    }

    /// <summary>Per-domain result of an assembled/exported fluid domain.</summary>
    public sealed record FluidDomainResult(
        string Name,
        string StlPath,
        IReadOnlyDictionary<string, string> PatchStlPaths,
        string PatchesSidecarPath,
        string SeedSidecarPath,
        Vector3 SeedPoint,
        float VolumeMm3,
        float WettedSurfaceMm2,
        float HydraulicDiameterMm,
        float Porosity,
        bool Watertight)
    {
        /// <summary>Shell analysis of this domain (inlet→outlet connectivity, trapped pockets).</summary>
        public FluidConnectivityReport? Connectivity { get; init; }
    }

    /// <summary>Complete result of an assembled and exported heat-exchanger part.</summary>
    public sealed record HeatExchangerBuildResult(
        string SolidStlPath,
        IReadOnlyList<FluidDomainResult> FluidDomains,
        float SolidVolumeMm3,
        float FluidVolumeMm3,
        float WettedSurfaceMm2,
        float HydraulicDiameterMm,
        float Porosity,
        bool MinWallOk,
        bool MinChannelGapOk,
        float NominalMinWallMm,
        float NominalMinGapMm,
        int FloatingStartCount,
        float OverhangAreaFraction,
        int HotColdLeakVoxels,
        bool SolidWatertight,
        IReadOnlyList<BoundaryZoneSpec> BoundaryZones,
        string? ZonesManifestPath,
        HeatExchangerGateReport GateReport)
    {
        public bool FluidWatertight => FluidDomains.Count > 0 && FluidDomains.All(d => d.Watertight);
        public bool IsDualFluid => FluidDomains.Count > 1;
        public string? FluidStlPath => FluidDomains.Count == 1 ? FluidDomains[0].StlPath : null;
        public string? FluidHotStlPath => FluidDomains.FirstOrDefault(d => d.Name == "hot")?.StlPath;
        public string? FluidColdStlPath => FluidDomains.FirstOrDefault(d => d.Name == "cold")?.StlPath;
        public bool InletOutletConnected => GateReport.InletOutletConnected;
        public float TrappedFluidVolumeFraction => GateReport.TrappedFluidVolumeFraction;
        public int DisconnectedFluidShellCount => GateReport.DisconnectedFluidShellCount;
        /// <summary>O5 shape descriptor (measurements only); null unless <see cref="HeatExchangerAssemblyOptions.ComputeShapeDescriptor"/> applies.</summary>
        public TwoFluidShapeDescriptor? ShapeDescriptor { get; init; }
    }
}
