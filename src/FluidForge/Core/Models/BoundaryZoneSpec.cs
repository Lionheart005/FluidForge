using System.Numerics;

namespace FluidForge.Core
{
    /// <summary>
    /// Semantic role of a geometric boundary zone exported for downstream FEA or topology optimization.
    /// </summary>
    public enum BoundaryZoneRole
    {
        Mount,
        Load,
        FluidWall,
        NonDesign,
        ExcludeFromStressEval,
        CompressionSupport
    }

    /// <summary>
    /// Geometric primitive type describing a <see cref="BoundaryZoneSpec"/>.
    /// </summary>
    public enum BoundaryZoneShape
    {
        Cylinder,
        Box,
        HalfSpace,
        Ring,
        Plane,
        PatchStl
    }

    /// <summary>
    /// Solver- and kernel-agnostic geometric boundary zone descriptor for structural analysis and topology optimization.
    /// </summary>
    public sealed record BoundaryZoneSpec(
        string Name,
        BoundaryZoneRole Role,
        BoundaryZoneShape Shape,
        Vector3 Origin = default,
        Vector3 Axis = default,
        Vector3 SecondaryAxis = default,
        float RadiusMm = 0f,
        float InnerRadiusMm = 0f,
        float LengthMm = 0f,
        Vector3 SizeMm = default,
        string? PatchStlPath = null);
}
