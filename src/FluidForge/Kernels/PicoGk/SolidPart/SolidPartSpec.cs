using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Target build mode for <see cref="PrintableSolidBuilder"/>.
    /// </summary>
    public enum SolidPartBuildMode
    {
        /// <summary>Complete self-supporting LPBF/AM printable solid with arches, pillars, closing, and floating-start repair.</summary>
        DirectPrintable = 0,

        /// <summary>Protected non-design shell + functional interfaces with open fluid channels and optional design envelope for topology optimization.</summary>
        TopologyOptPrep = 1
    }

    /// <summary>
    /// Cylindrical obstacle (e.g. electrical conduit or shaft) that support pillars must bridge over and clear.
    /// </summary>
    public sealed record ConduitObstacle(Vector3 Start, Vector3 End, float RadiusMm);

    /// <summary>
    /// Configuration for <see cref="FloatingStartDetector"/>.
    /// </summary>
    public sealed record FloatingStartOptions(
        float PrintBedZ = 0f,
        float MinHeightAboveBedMm = 0.8f,
        float ClusterRadiusMm = 2.0f,
        Func<Vector3, bool>? ExcludePredicate = null)
    {
        public static FloatingStartOptions Default { get; } = new();
    }

    /// <summary>
    /// Configuration for self-supporting arch, pillar, and conduit-bridging structure generation.
    /// </summary>
    public sealed record SupportGenerationOptions(
        bool Enabled = true,
        float PillarRadiusMm = 2f,
        float PillarPitchMm = 18f,
        float ConduitBridgeClearanceMm = 1f,
        bool DetectFloatingStarts = true,
        int MaxFloatingStartPasses = 6,
        IReadOnlyList<ConduitObstacle>? Conduits = null,
        Func<Vector3, Vector3?>? FootLeanInTarget = null,
        float FootBaseZ = 3f,
        float FootFlareRadiusMm = 3.4f,
        FloatingStartOptions? FloatingStarts = null)
    {
        public static SupportGenerationOptions Default { get; } = new();
        public static SupportGenerationOptions Disabled { get; } = new(Enabled: false, DetectFloatingStarts: false);
    }

    /// <summary>
    /// Base record for generic additive and subtractive functional part features.
    /// </summary>
    public abstract record PartFeatureSpec(string Name);

    public sealed record RingFlangeFeature(
        string Name,
        Vector3 Origin,
        Vector3 Axis,
        float HeightMm,
        float InnerRadiusMm,
        float OuterRadiusMm,
        int PolarSteps = 180) : PartFeatureSpec(Name);

    public sealed record BoltDomeFeature(
        string Name,
        Vector3 Start,
        Vector3 End,
        float RadiusMm) : PartFeatureSpec(Name);

    public sealed record BoltHoleFeature(
        string Name,
        Vector3 Start,
        Vector3 End,
        float HoleRadiusMm,
        Vector3? ToolAccessStart = null,
        Vector3? ToolAccessEnd = null,
        float ToolAccessRadiusMm = 0f) : PartFeatureSpec(Name);

    public sealed record ORingGrooveFeature(
        string Name,
        Vector3 Origin,
        Vector3 Axis,
        float DepthMm,
        float CenterRadiusMm,
        float HalfWidthMm,
        int PolarSteps = 180) : PartFeatureSpec(Name);

    public sealed record PortNozzleFeature(
        string Name,
        Vector3 Position,
        Vector3 OutwardDirection,
        float LengthMm,
        float OuterRadiusMm,
        float RootInsetMm = 6f,
        float RootRadiusDeltaMm = 0.4f,
        float MaxSupportRadialMm = float.PositiveInfinity,
        float DownSupportMaxRadialMm = float.PositiveInfinity,
        bool TrimEndFace = true) : PartFeatureSpec(Name);

    public sealed record HexBossFeature(
        string Name,
        Vector3 Origin,
        Vector3 Axis,
        Vector3 SecondaryAxis,
        float LengthMm,
        float InscribedRadiusMm,
        int PolarSteps = 180,
        int LengthSteps = 8) : PartFeatureSpec(Name);

    public sealed record CylindricalBossFeature(
        string Name,
        Vector3 Start,
        Vector3 End,
        float StartRadiusMm,
        float EndRadiusMm = -1f,
        bool RoundCap = false,
        bool ApplyAfterClosing = false) : PartFeatureSpec(Name);

    public sealed record BoxFeature(
        string Name,
        Vector3 BaseCenter,
        Vector3 UpAxis,
        Vector3 SideAxis,
        float HeightMm,
        float WidthMm,
        float DepthMm,
        bool ApplyAfterClosing = false) : PartFeatureSpec(Name);

    public sealed record PlanarCutFeature(
        string Name,
        Vector3 Point,
        Vector3 OutwardNormal,
        float WidthMm,
        float DepthMm = 24f) : PartFeatureSpec(Name);

    public sealed record ConduitClearanceFeature(
        string Name,
        Vector3 Start,
        Vector3 End,
        float RadiusMm) : PartFeatureSpec(Name);

    public sealed record SlotCutFeature(
        string Name,
        Vector3 BaseCenter,
        Vector3 UpAxis,
        Vector3 SideAxis,
        float HeightMm,
        float WidthMm,
        float DepthMm) : PartFeatureSpec(Name);

    public sealed record InletBoreFeature(
        string Name,
        Vector3 BoreStart,
        Vector3 BoreEnd,
        float BoreRadiusMm,
        Vector3? ConeStart = null,
        Vector3? ConeEnd = null,
        float ConeEndRadiusMm = 0f) : PartFeatureSpec(Name);

    /// <summary>
    /// Complete specification for building a printable solid or topology-optimization preparation geometry
    /// around a vascular fluid network.
    /// </summary>
    public sealed record SolidPartSpec(
        SolidPartBuildMode BuildMode = SolidPartBuildMode.DirectPrintable,
        float PrintBedZ = 0f,
        float MaxOverhangDeg = 45f,
        float ClosingRadiusMm = 3f,
        float SmoothMm = 0.6f,
        float FluidPortOverhangMm = 10f,
        float ShellPortOverhangMm = 0.5f,
        IReadOnlyList<PartFeatureSpec>? Features = null,
        SupportGenerationOptions? Supports = null,
        string? NonDesignStlPath = null,
        string? DesignEnvelopeStlPath = null,
        Func<Voxels>? CustomDesignEnvelopeFactory = null,
        Action<Voxels>? CustomBeforeClosing = null,
        Action<Voxels>? CustomAfterClosing = null,
        Action<Voxels>? CustomAfterCuts = null,
        Action<Lattice>? CustomSupports = null,
        Action<Voxels>? CustomAfterFluidSubtract = null);

    /// <summary>
    /// Output summary of <see cref="PrintableSolidBuilder.BuildAndExport"/>.
    /// </summary>
    public sealed record SolidPartBuildResult(
        string SolidStlPath,
        float SolidVolumeMm3,
        int FloatingStartCountFixed,
        int UnanchoredFloatingStarts,
        string? NonDesignStlPath,
        string? DesignEnvelopeStlPath,
        IReadOnlyList<BoundaryZoneSpec> BoundaryZones);
}
