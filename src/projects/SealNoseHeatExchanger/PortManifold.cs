using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>Analytic stub hydraulics (one fluid, one Ø40 mm stub, Air_5C).</summary>
    public sealed record StubHydraulics(float VelocityMs, float Reynolds, float DynamicHeadPa, float EstimatedMinorLossPa, float MinorLossCoefficient);

    /// <summary>
    /// Common, fair port manifold for ALL form families: Ø110 × 200 mm core (z ∈ [−100, 100]) plus 45 mm transition zones that
    /// loft smoothly from the Ø110 core into two Ø40 mm hose stubs per end (stub centres x = ±25 mm, 10 mm web between them).
    /// Bottom (z = −145): hot inlet (x = −25), cold outlet (x = +25). Top (z = +145): hot outlet (x = −25), cold inlet (x = +25).
    /// Every SDF here is pure (no shared state) and therefore thread-safe.
    /// </summary>
    public static class PortManifold
    {
        public const float CoreRadiusMm = 55f;
        public const float CoreHalfLengthMm = 100f;
        public const float TotalHalfLengthMm = 145f;
        public const float TransitionLengthMm = TotalHalfLengthMm - CoreHalfLengthMm;
        public const float StubRadiusMm = 20f;
        public const float StubOffsetXMm = 25f;
        public const float VolumeFlowM3S = 15f / 3600f;
        public const float HotInletTempK = 293.15f;
        public const float ColdInletTempK = 268.15f;
        public const float MinWallMm = 0.8f;
        public const float MinGapMm = 1.0f;

        // Air_5C (ThermalMaterials)
        public const float AirDensityKgM3 = 1.269f;
        public const float AirViscosityPaS = 1.745e-5f;

        // O3 port bias (identical for all families; applied via ApplyNormalized so Strength is in mm!)
        public const float PortBiasRangeMm = 25f;
        public const float PortBiasStrength = 25f;
        public const float PortBiasEdgeBlendMm = 6f;

        // Slice specs use full-face pure counterflow with zero bias (100% raw family field across the entire slice!).
        public const float SlicePortBiasRangeMm = 0f;
        public const float SlicePortBiasStrength = 0f;
        public const float SlicePortBiasEdgeBlendMm = 0f;

        public const float DefaultShellMm = 1.6f;
        private const float PortRegionHalfLengthMm = 2f;
        private const float BoundsPadMm = 2f;

        public static Vector3 HotInletCentre => new(-StubOffsetXMm, 0f, -TotalHalfLengthMm);
        public static Vector3 ColdOutletCentre => new(StubOffsetXMm, 0f, -TotalHalfLengthMm);
        public static Vector3 HotOutletCentre => new(-StubOffsetXMm, 0f, TotalHalfLengthMm);
        public static Vector3 ColdInletCentre => new(StubOffsetXMm, 0f, TotalHalfLengthMm);

        public static TwoFluidPortBiasOptions PortBias => new(RangeMm: PortBiasRangeMm, Strength: PortBiasStrength, EdgeBlendMm: PortBiasEdgeBlendMm, NormalizeBaseField: true);

        /// <summary>Full-face counterflow ports on z = ±halfLen (whole disc open to whichever fluid occupies each channel; zero bias needed).</summary>
        public static IReadOnlyList<TwoFluidPort> FullFacePorts(float halfLenMm)
        {
            PortRegionSpec Disc(float z) => PortRegionSpec.Cylinder(new Vector3(0f, 0f, z), Vector3.UnitZ, CoreRadiusMm + 1f, PortRegionHalfLengthMm);
            return new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, Disc(-halfLenMm)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitZ, Disc(-halfLenMm)),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, Disc(halfLenMm)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitZ, Disc(halfLenMm))
            };
        }

        public static Vector3 FullBoundsMin => new(-CoreRadiusMm - BoundsPadMm, -CoreRadiusMm - BoundsPadMm, -TotalHalfLengthMm - BoundsPadMm);
        public static Vector3 FullBoundsMax => new(CoreRadiusMm + BoundsPadMm, CoreRadiusMm + BoundsPadMm, TotalHalfLengthMm + BoundsPadMm);

        // -------------------------------------------------------------------------------------------------------------
        // Domains
        // -------------------------------------------------------------------------------------------------------------

        /// <summary>Full part: core cylinder + smooth loft into 2 × Ø40 stubs per end (&lt; 0 inside).</summary>
        public static float FullDomainSdf(Vector3 p)
        {
            float az = MathF.Abs(p.Z);
            float rCore = MathF.Sqrt(p.X * p.X + p.Y * p.Y) - CoreRadiusMm;
            float cross;
            if (az <= CoreHalfLengthMm)
            {
                cross = rCore;
            }
            else
            {
                float t = Math.Clamp((az - CoreHalfLengthMm) / TransitionLengthMm, 0f, 1f);
                // smoothstep with zero slope at both ends → tangent-continuous at the core and at the stub
                float s = t * t * (3f - 2f * t);
                float dA = Disc(p.X + StubOffsetXMm, p.Y, StubRadiusMm);
                float dB = Disc(p.X - StubOffsetXMm, p.Y, StubRadiusMm);
                // the web between the stubs closes smoothly: strong blend near the core, plain union at the stub end
                float k = 12f * (1f - s);
                float stubs = k > 1e-3f ? SmoothMin(dA, dB, k) : MathF.Min(dA, dB);
                cross = (1f - s) * rCore + s * stubs;
            }
            return MathF.Max(cross, az - TotalHalfLengthMm);
        }

        /// <summary>Pure core cylinder Ø110 × 200 mm.</summary>
        public static float CoreDomainSdf(Vector3 p)
            => MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - CoreRadiusMm, MathF.Abs(p.Z) - CoreHalfLengthMm);

        /// <summary>Fair axial slice Ø110 × (2·halfLenMm) mm, centred at z = 0.</summary>
        public static float SliceDomainSdf(Vector3 p, float halfLenMm = 20f)
            => MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - CoreRadiusMm, MathF.Abs(p.Z) - halfLenMm);

        // -------------------------------------------------------------------------------------------------------------
        // Specs
        // -------------------------------------------------------------------------------------------------------------

        /// <summary>Four Ø40 stub ports (cylinder regions at the stub end faces).</summary>
        public static IReadOnlyList<TwoFluidPort> FullPorts()
        {
            PortRegionSpec Stub(Vector3 c) => PortRegionSpec.Cylinder(c, Vector3.UnitZ, StubRadiusMm + 0.5f, PortRegionHalfLengthMm);
            return new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, Stub(HotInletCentre)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitZ, Stub(ColdOutletCentre)),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, Stub(HotOutletCentre)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitZ, Stub(ColdInletCentre))
            };
        }

        /// <summary>Half-face ports on z = ±halfLen: x &lt; 0 hot, x &gt; 0 cold (counter-flow: hot up, cold down).</summary>
        public static IReadOnlyList<TwoFluidPort> HalfFacePorts(float halfLenMm)
        {
            float r = CoreRadiusMm + 1f;
            PortRegionSpec Half(float z, bool hot) => hot
                ? PortRegionSpec.Box(new Vector3(-r, -r, z - PortRegionHalfLengthMm), new Vector3(0f, r, z + PortRegionHalfLengthMm))
                : PortRegionSpec.Box(new Vector3(0f, -r, z - PortRegionHalfLengthMm), new Vector3(r, r, z + PortRegionHalfLengthMm));
            return new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, Half(-halfLenMm, true)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitZ, Half(-halfLenMm, false)),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, Half(halfLenMm, true)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitZ, Half(halfLenMm, false))
            };
        }

        /// <summary>
        /// Full part spec: Ø110 core + loft + 4 stub ports. The O3 bias is applied via
        /// <see cref="TwoFluidPortBias.ApplyNormalized"/> so Strength acts in mm fairly across all families
        /// regardless of raw |φ| scale. Note: the inner 25 mm of the 45 mm loft transition stay raw family field.
        /// </summary>
        public static TwoFluidFieldSpec BuildFullSpec(ITwoFluidField coreField, float wallMm, float shellMm = DefaultShellMm)
            => Build(coreField, FullDomainSdf, FullBoundsMin, FullBoundsMax, FullPorts(), wallMm, shellMm, PortBias);

        /// <summary>Core-only spec (Ø110 × 200), half-face ports at z = ±100.</summary>
        public static TwoFluidFieldSpec BuildCoreSpec(ITwoFluidField coreField, float wallMm, float shellMm = DefaultShellMm)
        {
            Vector3 pad = new(BoundsPadMm);
            Vector3 half = new(CoreRadiusMm, CoreRadiusMm, CoreHalfLengthMm);
            return Build(coreField, CoreDomainSdf, -half - pad, half + pad, HalfFacePorts(CoreHalfLengthMm), wallMm, shellMm, PortBias);
        }

        /// <summary>
        /// Fair axial slice spec (Ø110 × 2·halfLen) with full-face pure counterflow ports and NO port bias,
        /// so 100% of the slice measures the raw family field with zero artificial x = 0 split or dead-end channels.
        /// </summary>
        public static TwoFluidFieldSpec BuildSliceSpec(ITwoFluidField coreField, float wallMm, float halfLenMm = 20f, float shellMm = DefaultShellMm)
        {
            if (!(halfLenMm > 0f) || !float.IsFinite(halfLenMm)) throw new ArgumentOutOfRangeException(nameof(halfLenMm));
            Vector3 pad = new(BoundsPadMm);
            Vector3 half = new(CoreRadiusMm, CoreRadiusMm, halfLenMm);
            float h = halfLenMm;
            return Build(coreField, p => SliceDomainSdf(p, h), -half - pad, half + pad, FullFacePorts(halfLenMm), wallMm, shellMm, bias: null);
        }

        /// <summary>Alias of <see cref="BuildSliceSpec"/> (name used in the pre-decision notes).</summary>
        public static TwoFluidFieldSpec CreateSliceSpec(ITwoFluidField field, float wallThicknessMm, float sliceHalfLenMm = 20f)
            => BuildSliceSpec(field, wallThicknessMm, sliceHalfLenMm);

        private static TwoFluidFieldSpec Build(ITwoFluidField coreField, Func<Vector3, float> domain, Vector3 bmin, Vector3 bmax,
            IReadOnlyList<TwoFluidPort> ports, float wallMm, float shellMm, TwoFluidPortBiasOptions? bias)
        {
            ArgumentNullException.ThrowIfNull(coreField);
            float wall = float.IsFinite(wallMm) ? MathF.Max(MinWallMm, wallMm) : MinWallMm;
            float shell = float.IsFinite(shellMm) ? MathF.Max(MinWallMm, shellMm) : DefaultShellMm;
            ITwoFluidField effectiveField = bias != null
                ? TwoFluidPortBias.ApplyNormalized(coreField, ports, domain, bias)
                : coreField;
            return new TwoFluidFieldSpec(domain, bmin, bmax, effectiveField, _ => wall, ports)
            {
                OuterShellThicknessMm = shell,
                MinWallFloorMm = MinWallMm,
                BuildDirection = Vector3.UnitZ
            };
        }

        // -------------------------------------------------------------------------------------------------------------
        // Analytic stub hydraulics
        // -------------------------------------------------------------------------------------------------------------

        public static float StubVelocityMs => VolumeFlowM3S / (MathF.PI * Sq(StubRadiusMm * 1e-3f));
        public static float StubReynolds => AirDensityKgM3 * StubVelocityMs * (2f * StubRadiusMm * 1e-3f) / AirViscosityPaS;
        public static float StubDynamicHeadPa => 0.5f * AirDensityKgM3 * Sq(StubVelocityMs);

        /// <summary>
        /// v = Q / A_stub, Re = ρ v D / μ, q = ½ρv². Minor loss per fluid path (estimate, not a gate): sudden expansion from the
        /// stub into half the core cross-section (Borda–Carnot, K = (1 − A₁/A₂)²) + contraction back (K ≈ 0.5·(1 − A₁/A₂)).
        /// </summary>
        public static StubHydraulics StubHydraulicStats()
        {
            float a1 = MathF.PI * Sq(StubRadiusMm);
            float a2 = 0.5f * MathF.PI * Sq(CoreRadiusMm);
            float ratio = a1 / a2;
            float k = Sq(1f - ratio) + 0.5f * (1f - ratio);
            float q = StubDynamicHeadPa;
            return new StubHydraulics(StubVelocityMs, StubReynolds, q, k * q, k);
        }

        // -------------------------------------------------------------------------------------------------------------
        private static float Sq(float x) => x * x;
        private static float Disc(float x, float y, float r) => MathF.Sqrt(x * x + y * y) - r;

        /// <summary>Polynomial smooth minimum (blend width k).</summary>
        public static float SmoothMin(float a, float b, float k)
        {
            float h = Math.Clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
            return b + (a - b) * h - k * h * (1f - h);
        }
    }
}
