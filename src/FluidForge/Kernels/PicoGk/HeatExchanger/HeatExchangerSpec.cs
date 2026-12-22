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
    //  Conventions (all lengths in mm, build direction = +Z, print bed at Envelope.Origin.Z):
    //    Rectangular : flow along +X, heated baseplate occupies Z in [Oz, Oz + BaseplateThickness], fins grow +Z,
    //                  Origin = minimum corner, SizeMm = (flow length X, width Y, total height Z incl. baseplate).
    //    Cylindrical : axis +Z (= flow direction), Origin = centre of the bottom face, solid heated core of radius
    //                  InnerRadiusMm, fins grow radially outwards up to OuterRadiusMm.
    //    Annular     : like Cylindrical, but the core is a tube wall (InnerRadiusMm = bore radius, wall thickness
    //                  BaseplateThicknessMm) with an empty bore; fins grow radially outwards.
    // =====================================================================================================

    /// <summary>Overall shape of the fin envelope (the channel volume that is filled with fins / fluid).</summary>
    public enum EnvelopeKind { Rectangular, Cylindrical, Annular }

    /// <summary>End face of the envelope along the flow axis (rectangular: X faces, cylindrical/annular: Z faces).</summary>
    public enum EnvelopeFace { XMin, XMax, ZMin, ZMax }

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
        /// <summary>Pitch / thickness vary linearly along the flow direction X (inlet = Start, outlet = End).</summary>
        Linear,
        /// <summary>Pitch / thickness vary with the lateral distance from the channel centreline (centre = Start, edge = End).</summary>
        CenterRadial,
        /// <summary>Pitch / thickness are taken from the delegates <see cref="OrganicFinSpec.PitchField"/> / <see cref="OrganicFinSpec.ThicknessField"/>.</summary>
        Field
    }

    /// <summary>Layout of the separated hot / cold fluid domains of a dual-fluid core.</summary>
    public enum DualFluidLayout
    {
        /// <summary>Rectangular envelope: vertical layers stacked along Y, alternating hot (even) / cold (odd), roofs with 45° pointed arch.</summary>
        AlternatingLayers,
        /// <summary>Cylindrical envelope: hot bore inside, cold annulus outside, separated by a solid tube wall (counter-current capable).</summary>
        Coaxial
    }

    /// <summary>
    /// Fin envelope = flow channel volume (see conventions above). Use the factory methods for the three kinds.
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
        public static FinEnvelopeSpec Rectangular(Vector3 origin, Vector3 sizeMm, float baseplateThicknessMm = 1.5f)
            => new(EnvelopeKind.Rectangular, origin, sizeMm, BaseplateThicknessMm: baseplateThicknessMm);

        public static FinEnvelopeSpec Cylindrical(Vector3 origin, float coreRadiusMm, float outerRadiusMm, float lengthMm)
            => new(EnvelopeKind.Cylindrical, origin, OuterRadiusMm: outerRadiusMm, InnerRadiusMm: coreRadiusMm, LengthMm: lengthMm, BaseplateThicknessMm: 0f);

        public static FinEnvelopeSpec Annular(Vector3 origin, float boreRadiusMm, float wallThicknessMm, float outerRadiusMm, float lengthMm)
            => new(EnvelopeKind.Annular, origin, OuterRadiusMm: outerRadiusMm, InnerRadiusMm: boreRadiusMm, LengthMm: lengthMm, BaseplateThicknessMm: wallThicknessMm);

        public bool IsRectangular => Kind == EnvelopeKind.Rectangular;

        /// <summary>Length of the envelope along the flow direction.</summary>
        public float FlowLengthMm => IsRectangular ? SizeMm.X : LengthMm;

        /// <summary>Unit flow direction (+X for rectangular, +Z for cylindrical/annular).</summary>
        public Vector3 FlowDirection => IsRectangular ? Vector3.UnitX : Vector3.UnitZ;

        /// <summary>Rectangular: top of the baseplate (Z). Cylindrical/annular: outer radius of the heated wall.</summary>
        public float WallSurfaceMm => IsRectangular
            ? Origin.Z + BaseplateThicknessMm
            : (Kind == EnvelopeKind.Cylindrical ? InnerRadiusMm : InnerRadiusMm + BaseplateThicknessMm);

        /// <summary>Free fin height available between heated wall and envelope boundary (lid / outer radius).</summary>
        public float FreeHeightMm => IsRectangular ? SizeMm.Z - BaseplateThicknessMm : OuterRadiusMm - WallSurfaceMm;

        /// <summary>Volume of the flow region (envelope above the heated wall) before fins are subtracted.</summary>
        public float FlowRegionVolumeMm3 => IsRectangular
            ? SizeMm.X * SizeMm.Y * FreeHeightMm
            : MathF.PI * (OuterRadiusMm * OuterRadiusMm - WallSurfaceMm * WallSurfaceMm) * LengthMm;

        public Vector3 Center => IsRectangular
            ? Origin + SizeMm * 0.5f
            : new Vector3(Origin.X, Origin.Y, Origin.Z + 0.5f * LengthMm);

        /// <summary>Bounding box (min, max) of the whole envelope including the heated wall.</summary>
        public (Vector3 Min, Vector3 Max) Bounds => IsRectangular
            ? (Origin, Origin + SizeMm)
            : (new Vector3(Origin.X - OuterRadiusMm, Origin.Y - OuterRadiusMm, Origin.Z),
               new Vector3(Origin.X + OuterRadiusMm, Origin.Y + OuterRadiusMm, Origin.Z + LengthMm));

        /// <summary>Validates geometric consistency; throws <see cref="ArgumentException"/> with a clear message.</summary>
        public void Validate()
        {
            if (IsRectangular)
            {
                if (SizeMm.X <= 0f || SizeMm.Y <= 0f || SizeMm.Z <= 0f)
                    throw new ArgumentException("Rectangular envelope needs a positive SizeMm (X, Y, Z).", nameof(SizeMm));
                if (BaseplateThicknessMm <= 0f || BaseplateThicknessMm >= SizeMm.Z)
                    throw new ArgumentException("BaseplateThicknessMm must be in (0, SizeMm.Z).", nameof(BaseplateThicknessMm));
            }
            else
            {
                if (LengthMm <= 0f) throw new ArgumentException("Cylindrical/annular envelope needs LengthMm > 0.", nameof(LengthMm));
                if (InnerRadiusMm <= 0f) throw new ArgumentException("InnerRadiusMm (core / bore radius) must be > 0.", nameof(InnerRadiusMm));
                if (Kind == EnvelopeKind.Annular && BaseplateThicknessMm <= 0f)
                    throw new ArgumentException("Annular envelope needs a wall thickness (BaseplateThicknessMm) > 0.", nameof(BaseplateThicknessMm));
                if (OuterRadiusMm <= WallSurfaceMm)
                    throw new ArgumentException("OuterRadiusMm must exceed the heated wall radius.", nameof(OuterRadiusMm));
            }
        }
    }

    /// <summary>
    /// Technical fin specification. <see cref="ThicknessMm"/> is the lamella/plate thickness (pins: diameter / width across the
    /// flow). <see cref="PitchMm"/> is the lateral pitch (pins: pitch across the flow, radial/helical: unused → <see cref="FinCount"/>).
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

        /// <summary>Distance between fin tips and the lid / outer radius is kept free (≥ 0).</summary>
        public float TipClearanceMm => MathF.Max(0f, Envelope.FreeHeightMm - FinHeightMm);
    }

    /// <summary>
    /// Organic fin specification: growing/branching lamellae, spatially graded lamella field or implicit TPMS core.
    /// </summary>
    public sealed record OrganicFinSpec(
        OrganicFinKind Kind,
        FinEnvelopeSpec Envelope,
        float FinHeightMm)
    {
        // ---- GrowingLamellae (flow-aligned, thick root, branching into finer secondary lamellae) ----
        public float RootPitchMm { get; init; } = 6.0f;
        public float RootThicknessMm { get; init; } = 2.4f;
        /// <summary>Height above the baseplate at which each lamella splits (0 → 40 % of the fin height).</summary>
        public float SplitHeightMm { get; init; } = 0f;
        /// <summary>
        /// Tip / root thickness ratio τ (0 &lt; τ ≤ 1), applied as √τ below and √τ above the split; child thickness at the split =
        /// (RootThickness·√τ − (B−1)·BranchGap) / B.
        /// </summary>
        public float ThicknessTaper { get; init; } = 0.75f;
        public int BranchCount { get; init; } = 2;
        /// <summary>Initial gap between the child lamellae at the split (a defined crotch instead of a zero-width crevice).</summary>
        public float BranchGapMm { get; init; } = 1.5f;
        /// <summary>Yaw of the lamellae against the +X flow direction [deg]; lateral trimming at the envelope sides may create slivers.</summary>
        public float FlowAlignmentDeg { get; init; } = 0f;

        // ---- SpatiallyGradedField (rectangular envelopes) ----
        public GradientMode GradientMode { get; init; } = GradientMode.Linear;
        public float PitchStartMm { get; init; } = 6.0f;
        public float PitchEndMm { get; init; } = 3.0f;
        public float ThicknessStartMm { get; init; } = 1.0f;
        public float ThicknessEndMm { get; init; } = 1.6f;
        /// <summary>Local pitch [mm] at an (x, y, z) point (only <see cref="GradientMode.Field"/>; z = heated-wall height).</summary>
        public Func<Vector3, float>? PitchField { get; init; }
        /// <summary>Local wall thickness [mm] at an (x, y, z) point (only <see cref="GradientMode.Field"/>).</summary>
        public Func<Vector3, float>? ThicknessField { get; init; }

        // ---- TpmsHybrid ----
        public TpmsKind TpmsKind { get; init; } = TpmsKind.Gyroid;
        /// <summary>Unit-cell size at the inlet (X = 0).</summary>
        public float CellSizeMm { get; init; } = 8.0f;
        /// <summary>Unit-cell size at the outlet (0 → same as <see cref="CellSizeMm"/>).</summary>
        public float CellSizeEndMm { get; init; } = 0f;
        /// <summary>Sheet wall thickness at the heated baseplate.</summary>
        public float WallThicknessMm { get; init; } = 1.2f;
        /// <summary>Sheet wall thickness at the fin tips (0 → same as <see cref="WallThicknessMm"/>).</summary>
        public float WallThicknessTipMm { get; init; } = 0f;
        /// <summary>Smooth-union radius that blends the TPMS sheet into the baseplate (fillet).</summary>
        public float RootBlendMm { get; init; } = 1.5f;
        /// <summary>Open plenum length (no TPMS) at inlet and outlet end of the envelope.</summary>
        public float HeaderLengthMm { get; init; } = 0f;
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
        /// <summary>Cold fluid flows against the hot fluid direction.</summary>
        public bool Counterflow { get; init; } = true;
        /// <summary>Coaxial: radial support ribs at the bottom (print-bed) end of the cold annulus that hold the separator tube (no overhanging bridge).</summary>
        public int SupportRibCount { get; init; } = 3;
        public float SupportRibLengthMm { get; init; } = 2.5f;
        public float SupportRibThicknessMm { get; init; } = 1.2f;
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
        /// <summary>Maximum tolerated number of floating starts (downward-facing local Z minima above the bed).</summary>
        public int MaxFloatingStarts { get; init; } = 0;
        /// <summary>Maximum tolerated violating overhang area / total solid area (1 = check disabled, only documented).</summary>
        public float MaxOverhangAreaFraction { get; init; } = 1f;
        /// <summary>Tolerated share of solid (wall check) / fluid (gap check) volume that may vanish in the morphological opening.</summary>
        public float ThinFeatureVolumeFraction { get; init; } = 0.02f;
        /// <summary>Safety shave of the hot→cold dilation radius to absorb sub-voxel surface noise.</summary>
        public float LeakToleranceMm { get; init; } = 0.15f;
        /// <summary>Enables the voxel-based morphological wall/gap verification (the analytic gate always runs).</summary>
        public bool VerifyVoxelWallAndGap { get; init; } = true;
    }

    /// <summary>Optional export options of <see cref="HeatExchangerPartAssembler"/>.</summary>
    public sealed record HeatExchangerAssemblyOptions(string OutputDirectory, string BaseName = "geometry")
    {
        /// <summary>Rectangular only: width of a mounting flange on both lateral sides of the baseplate (0 = none).</summary>
        public float MountFlangeWidthMm { get; init; } = 0f;
        public float MountHoleRadiusMm { get; init; } = 1.5f;
        /// <summary>Writes <c>zones_manifest.json</c> for <c>render_inspection_sheet.py</c>.</summary>
        public bool WriteZonesManifest { get; init; } = true;
    }

    /// <summary>Analytic nominal minimum wall / channel gap of a parameter set (no voxels needed).</summary>
    public sealed record FinNominalMetrics(float MinWallMm, float MinGapMm, string Description);

    /// <summary>A separate fluid domain of a heat-exchanger geometry (single fluid: "fluid"; dual: "hot" / "cold").</summary>
    public sealed record FluidDomain(string Name, Voxels Fluid, EnvelopeFace InletFace, EnvelopeFace OutletFace);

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
        bool Watertight);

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
    }
}
