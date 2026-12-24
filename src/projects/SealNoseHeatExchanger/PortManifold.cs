using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>Analytic stub hydraulics (one fluid, one Ø40 mm stub, Air_5C).</summary>
    public sealed record StubHydraulics(float VelocityMs, float Reynolds, float DynamicHeadPa, float EstimatedMinorLossPa, float MinorLossCoefficient);

    /// <summary>
    /// V2 flow-matched 4-port manifold, identical for all form families:
    /// <list type="bullet">
    /// <item>Core Ø110 × 200 mm (z ∈ [−100, 100]), 2.0 mm skin → channels at r ≤ 53 mm.</item>
    /// <item>HOT (axial): 55 mm S-curve bells per end from r = 55 down to the Ø40 stub, flat open ends at z = ±155
    /// (inlet z = −155 = OpenFOAM <c>zmin</c>, outlet z = +155 = <c>zmax</c>).</item>
    /// <item>COLD (side): integrated ring plena r ∈ [55, 69] mm, |z| ∈ [52, 94] mm (outer skin r = 71), each fed by a horizontal
    /// Ø40 side stub (inlet top at z = +73 towards +x, flat at x = +100 = <c>xmax</c>; outlet bottom at z = −73 towards −x,
    /// flat at x = −100 = <c>xmin</c>), smooth-blended (SmoothMin k = 10 mm) into the plenum.</item>
    /// </list>
    /// HARD geometric hot/cold separation (never only a port bias): hot ⊂ {r ≤ 53 in the core} ∪ bells; cold ⊂ {|z| ≤ 95};
    /// pure cold plenum ⊂ {r ≥ 55} (≥ 2.0 mm radial PA12 wall to every hot channel); bell header bias only for |z| ≥ 97,
    /// cold header bias only for |z| ∈ [54, 93] (non-overlapping). The family field is distance-normalised exactly once (K1).
    /// Every SDF here is pure (no shared state) and therefore thread-safe.
    /// </summary>
    public static class PortManifold
    {
        // ---- core / bells ----
        public const float CoreRadiusMm = 55f;
        public const float CoreHalfLengthMm = 100f;
        public const float TotalHalfLengthMm = 155f;
        public const float TransitionLengthMm = TotalHalfLengthMm - CoreHalfLengthMm; // 55 mm S-curve bell
        public const float StubRadiusMm = 20f;
        public const float DefaultShellMm = 2.0f;
        public const float MinWallMm = 1.0f;
        public const float MinGapMm = 2.0f;
        public const float HotCoreRadiusMm = CoreRadiusMm - DefaultShellMm; // 53

        // ---- cold ring plena + side stubs ----
        public const float ColdPlenumZMinMm = 52f;
        public const float ColdPlenumZMaxMm = 94f;
        public const float ColdPlenumZCentreMm = 0.5f * (ColdPlenumZMinMm + ColdPlenumZMaxMm); // 73
        public const float ColdPlenumInnerRadiusMm = CoreRadiusMm;                               // pure cold from r = 55
        public const float ColdPlenumFluidOuterRadiusMm = 69f;
        public const float ColdPlenumOuterRadiusMm = ColdPlenumFluidOuterRadiusMm + DefaultShellMm; // 71
        public const float ColdStubEndXMm = 100f;
        public const float ColdStubBlendMm = 10f;
        public const float ColdMaxAbsZMm = 95f;       // hard axial barrier: cold never beyond |z| = 95
        public const float PlenumCornerRadiusMm = 5f;
        /// <summary>SmoothMin blend width of the outer skin between body (core + bells) and plena/stubs [mm].</summary>
        public const float OuterFilletMm = 11f;

        // ---- header biases (non-overlapping) ----
        public const float HotHeaderStartAbsZMm = 97f;
        public const float HotHeaderRampMm = 4f;
        public const float HotHeaderStrengthMm = 30f;
        public const float ColdHeaderZMinMm = 54f;
        public const float ColdHeaderZMaxMm = 93f;
        public const float ColdHeaderRampZMm = 10f;
        public const float ColdHeaderRMinMm = 42f;
        public const float ColdHeaderStrengthMm = 0.6f;
        /// <summary>Smooth saturation S of D in the full-part field zone (S·tanh(D/S), slope ≤ 1; walls compared against S·tanh(w/2S)).</summary>
        public const float HeaderSaturationMm = 1.5f;

        // ---- operating point ----
        public const float VolumeFlowM3S = 15f / 3600f;
        public const float HotInletTempK = 293.15f;
        public const float ColdInletTempK = 268.15f;

        // Air_5C (ThermalMaterials)
        public const float AirDensityKgM3 = 1.269f;
        public const float AirViscosityPaS = 1.745e-5f;

        public const float BoundsPadMm = 2f;
        private const float PortRegionHalfLengthMm = 2f;
        private const float GradientProbeMm = 0.1f;

        public static Vector3 HotInletCentre => new(0f, 0f, -TotalHalfLengthMm);
        public static Vector3 HotOutletCentre => new(0f, 0f, TotalHalfLengthMm);
        public static Vector3 ColdInletCentre => new(ColdStubEndXMm, 0f, ColdPlenumZCentreMm);
        public static Vector3 ColdOutletCentre => new(-ColdStubEndXMm, 0f, -ColdPlenumZCentreMm);

        /// <summary>Exact part extents (port faces lie exactly on x = ±100 and z = ±155).</summary>
        public static Vector3 FullBoundsMin => new(-ColdStubEndXMm, -ColdPlenumOuterRadiusMm, -TotalHalfLengthMm);
        public static Vector3 FullBoundsMax => new(ColdStubEndXMm, ColdPlenumOuterRadiusMm, TotalHalfLengthMm);
        /// <summary>Padded extents for voxel builds / O12 export.</summary>
        public static Vector3 PaddedBoundsMin => FullBoundsMin - new Vector3(BoundsPadMm);
        public static Vector3 PaddedBoundsMax => FullBoundsMax + new Vector3(BoundsPadMm);

        // =============================================================================================================
        // Domains
        // =============================================================================================================

        /// <summary>Outer radius of the core + bell surface of revolution (55 in the core, S-curve to 20 at |z| = 155).</summary>
        public static float BodyRadius(float z, out float slope)
        {
            float az = MathF.Abs(z);
            if (az <= CoreHalfLengthMm) { slope = 0f; return CoreRadiusMm; }
            float t = MathF.Min((az - CoreHalfLengthMm) / TransitionLengthMm, 1f);
            float drop = CoreRadiusMm - StubRadiusMm;
            slope = az >= TotalHalfLengthMm ? 0f : drop * 6f * t * (1f - t) / TransitionLengthMm;
            return CoreRadiusMm - drop * t * t * (3f - 2f * t);
        }

        /// <summary>Hot fluid zone: core r ≤ 53 plus the bell interior (inner bell wall = body − 2 mm), open at z = ±155.</summary>
        public static float HotZoneSdf(Vector3 p)
        {
            float r = R(p);
            float rb = BodyRadius(p.Z, out float slope) - DefaultShellMm;
            return MathF.Max((r - rb) / MathF.Sqrt(1f + slope * slope), MathF.Abs(p.Z) - TotalHalfLengthMm);
        }

        /// <summary>Bell interior only (|z| ≥ 100), &lt; 0 inside.</summary>
        public static float BellFluidSdf(Vector3 p) => MathF.Max(HotZoneSdf(p), CoreHalfLengthMm - MathF.Abs(p.Z));

        /// <summary>Pure cold zone: rounded ring plenum r ∈ [55, 69], |z| ∈ [52, 94] + horizontal Ø40 side stub (SmoothMin k = 10).
        /// Unclipped (used for the outer skin); see <see cref="ColdPlenumAndStubsFluidSdf"/> for the clipped fluid.</summary>
        public static float PlenumAndStubRawSdf(Vector3 p)
        {
            bool top = p.Z >= 0f;
            float r = R(p);
            float zc = MathF.Abs(p.Z) - ColdPlenumZCentreMm;
            // rounded rectangle in (r, z)
            float hr = 0.5f * (ColdPlenumFluidOuterRadiusMm - ColdPlenumInnerRadiusMm), hz = 0.5f * (ColdPlenumZMaxMm - ColdPlenumZMinMm);
            float qx = MathF.Abs(r - (ColdPlenumInnerRadiusMm + hr)) - (hr - PlenumCornerRadiusMm);
            float qz = MathF.Abs(zc) - (hz - PlenumCornerRadiusMm);
            float plenum = MathF.Sqrt(Sq(MathF.Max(qx, 0f)) + Sq(MathF.Max(qz, 0f))) + MathF.Min(MathF.Max(qx, qz), 0f) - PlenumCornerRadiusMm;
            // side stub: top → +x at z = +73, bottom → −x at z = −73
            float xs = top ? p.X : -p.X;
            float stub = MathF.Max(MathF.Sqrt(p.Y * p.Y + zc * zc) - StubRadiusMm, (ColdPlenumInnerRadiusMm + 3f) - xs);
            return SmoothMin(plenum, stub, ColdStubBlendMm);
        }

        /// <summary>Pure cold fluid (plenum + stub), clipped to r ≥ 55, |z| ≤ 95 and |x| ≤ 100 (open flat at x = ±100).</summary>
        public static float ColdPlenumAndStubsFluidSdf(Vector3 p)
            => MathF.Max(MathF.Max(PlenumAndStubRawSdf(p), ColdPlenumInnerRadiusMm - R(p)),
                MathF.Max(MathF.Abs(p.Z) - ColdMaxAbsZMm, MathF.Abs(p.X) - ColdStubEndXMm));

        /// <summary>Field-controlled cold zone: core r ≤ 53 (|z| ≤ 95) plus the transition ring r ≤ 55 inside the plenum band.</summary>
        public static float ColdCoreZoneSdf(Vector3 p)
        {
            float r = R(p), az = MathF.Abs(p.Z);
            float core = MathF.Max(r - HotCoreRadiusMm, az - ColdMaxAbsZMm);
            float ring = MathF.Max(r - ColdPlenumInnerRadiusMm, MathF.Abs(az - ColdPlenumZCentreMm) - 0.5f * (ColdPlenumZMaxMm - ColdPlenumZMinMm));
            return MathF.Min(core, ring);
        }

        /// <summary>Full part: core + bells + cold plena/stubs with 2 mm skin, flat at z = ±155 and x = ±100 (&lt; 0 inside).</summary>
        public static float FullDomainSdf(Vector3 p)
        {
            float r = R(p);
            float rb = BodyRadius(p.Z, out float slope);
            float body = MathF.Max((r - rb) / MathF.Sqrt(1f + slope * slope), MathF.Abs(p.Z) - TotalHalfLengthMm);
            float cold = PlenumAndStubRawSdf(p) - DefaultShellMm; // exact 2 mm offset of the smooth union
            // organic outer fillet between core cylinder / bells and ring plena + stubs (adds solid only in the concave
            // junctions, ≤ k/4 = 2.75 mm, never beyond r = 71 or the x = ±100 / z = ±155 faces)
            return MathF.Max(SmoothMin(body, cold, OuterFilletMm), MathF.Abs(p.X) - ColdStubEndXMm);
        }

        /// <summary>Pure core cylinder Ø110 × 200 mm.</summary>
        public static float CoreDomainSdf(Vector3 p)
            => MathF.Max(R(p) - CoreRadiusMm, MathF.Abs(p.Z) - CoreHalfLengthMm);

        /// <summary>Fair axial slice Ø110 × (2·halfLenMm) mm, centred at z = 0.</summary>
        public static float SliceDomainSdf(Vector3 p, float halfLenMm = 20f)
            => MathF.Max(R(p) - CoreRadiusMm, MathF.Abs(p.Z) - halfLenMm);

        // =============================================================================================================
        // Ports
        // =============================================================================================================

        /// <summary>Four Ø40 stub ports: hot axial (z = ∓155), cold horizontal (x = ±100 at z = ±73).</summary>
        public static IReadOnlyList<TwoFluidPort> FullPorts()
        {
            PortRegionSpec Stub(Vector3 c, Vector3 axis) => PortRegionSpec.Cylinder(c, axis, StubRadiusMm + 0.5f, PortRegionHalfLengthMm);
            return new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, Stub(HotInletCentre, Vector3.UnitZ)),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, Stub(HotOutletCentre, Vector3.UnitZ)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, Stub(ColdInletCentre, Vector3.UnitX)),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, Stub(ColdOutletCentre, Vector3.UnitX))
            };
        }

        /// <summary>Full-face counterflow ports on z = ±halfLen (slices: hot zmin→zmax, cold zmax→zmin).</summary>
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

        // =============================================================================================================
        // Specs
        // =============================================================================================================

        /// <summary>
        /// Full part spec. The field is a <see cref="SealNoseManifoldField"/> that encodes the hard hot/cold separation
        /// (bells, plena, stubs, header biases); it is marked normalised so no consumer divides by |∇| again (K1).
        /// </summary>
        public static TwoFluidFieldSpec BuildFullSpec(ITwoFluidField coreField, float wallMm, float shellMm = DefaultShellMm)
        {
            var mf = new SealNoseManifoldField(coreField, ClampWall(wallMm), openAxialEnds: false, halfLenMm: TotalHalfLengthMm);
            return Spec(mf, FullDomainSdf, PaddedBoundsMin, PaddedBoundsMax, FullPorts(), shellMm);
        }

        /// <summary>
        /// Fair axial slice spec (Ø110 × 2·halfLen, raw unbiased family field, 2 mm radial skin, flat open ends at z = ±halfLen
        /// with full-face counterflow ports).
        /// </summary>
        public static TwoFluidFieldSpec BuildSliceSpec(ITwoFluidField coreField, float wallMm, float halfLenMm = 20f, float shellMm = DefaultShellMm)
        {
            if (!(halfLenMm > 0f) || !float.IsFinite(halfLenMm)) throw new ArgumentOutOfRangeException(nameof(halfLenMm));
            var mf = new SealNoseManifoldField(coreField, ClampWall(wallMm), openAxialEnds: true, halfLenMm: halfLenMm);
            Vector3 pad = new(BoundsPadMm);
            Vector3 half = new(CoreRadiusMm, CoreRadiusMm, halfLenMm);
            float h = halfLenMm;
            return Spec(mf, p => SliceDomainSdf(p, h), -half - pad, half + pad, FullFacePorts(halfLenMm), shellMm);
        }

        /// <summary>Alias of <see cref="BuildSliceSpec"/> (name used in the pre-decision notes).</summary>
        public static TwoFluidFieldSpec CreateSliceSpec(ITwoFluidField field, float wallThicknessMm, float sliceHalfLenMm = 20f)
            => BuildSliceSpec(field, wallThicknessMm, sliceHalfLenMm);

        /// <summary>
        /// Single source of truth for the fluid SDFs of a spec built here (hot, cold, exact watertight core-solid complement).
        /// Specs not built by <see cref="PortManifold"/> are wrapped on the fly (raw field, normalised once).
        /// </summary>
        public static (Func<Vector3, float> Hot, Func<Vector3, float> Cold, Func<Vector3, float> CoreSolid) BuildFluidSdfs(TwoFluidFieldSpec spec, bool openAxialEnds = false)
        {
            ArgumentNullException.ThrowIfNull(spec);
            SealNoseManifoldField mf = spec.Field as SealNoseManifoldField
                ?? new SealNoseManifoldField(spec.Field, ClampWall(spec.WallThicknessMm(Vector3.Zero)), openAxialEnds, TotalHalfLengthMm,
                    spec.IsFieldNormalized, spec.MinGradientMagnitude);
            Func<Vector3, float> dom = spec.DomainSdf;
            Func<Vector3, float> hot = mf.Hot, cold = mf.Cold;
            Func<Vector3, float> core = p => MathF.Max(dom(p), -MathF.Min(hot(p), cold(p)));
            return (hot, cold, core);
        }

        private static TwoFluidFieldSpec Spec(SealNoseManifoldField field, Func<Vector3, float> domain, Vector3 bmin, Vector3 bmax,
            IReadOnlyList<TwoFluidPort> ports, float shellMm)
        {
            float wall = field.WallMm;
            float shell = float.IsFinite(shellMm) ? MathF.Max(MinWallMm, shellMm) : DefaultShellMm;
            return new TwoFluidFieldSpec(domain, bmin, bmax, field, _ => wall, ports)
            {
                OuterShellThicknessMm = shell,
                MinWallFloorMm = MinWallMm,
                BuildDirection = Vector3.UnitZ,
                FieldIsDistanceNormalized = true
            };
        }

        private static float ClampWall(float wallMm) => float.IsFinite(wallMm) ? MathF.Max(MinWallMm, wallMm) : 1.2f;

        // =============================================================================================================
        // Header biases (non-overlapping: cold |z| ∈ [54, 93], hot |z| ≥ 97)
        // =============================================================================================================

        /// <summary>Cold header bias (≤ 0, mm): gently widens the peripheral cold channels into the ring plenum.</summary>
        public static float ColdHeaderBias(Vector3 p) => ColdHeaderBias(p, out _);

        /// <summary>Cold header bias and its exact local gradient magnitude |∇b| (analytic).</summary>
        public static float ColdHeaderBias(Vector3 p, out float gradMagnitude)
        {
            gradMagnitude = 0f;
            float az = MathF.Abs(p.Z);
            if (az <= ColdHeaderZMinMm || az >= ColdHeaderZMaxMm) return 0f;
            float r = R(p);
            if (r <= ColdHeaderRMinMm) return 0f;
            float ra = (az - ColdHeaderZMinMm) / ColdHeaderRampZMm, rb = (ColdHeaderZMaxMm - az) / ColdHeaderRampZMm;
            float rr = (r - ColdHeaderRMinMm) / (CoreRadiusMm - ColdHeaderRMinMm);
            float sa = SmoothStep(ra), sb = SmoothStep(rb), sr = SmoothStep(rr);
            float dsz = (SmoothStepDerivative(ra) * sb - sa * SmoothStepDerivative(rb)) / ColdHeaderRampZMm;
            float dsr = SmoothStepDerivative(rr) / (CoreRadiusMm - ColdHeaderRMinMm);
            gradMagnitude = ColdHeaderStrengthMm * MathF.Sqrt(Sq(dsz * sr) + Sq(sa * sb * dsr));
            return -ColdHeaderStrengthMm * sa * sb * sr;
        }

        private static float SmoothStepDerivative(float t) => t <= 0f || t >= 1f ? 0f : 6f * t * (1f - t);

        /// <summary>Upper bound of |∇ ColdHeaderBias| (smoothstep max slope 1.5) → Lipschitz correction of the cold field term.</summary>
        public static float ColdHeaderLipschitz => 1f + 1.5f * ColdHeaderStrengthMm
            * MathF.Sqrt(1f / Sq(ColdHeaderRampZMm) + 1f / Sq(CoreRadiusMm - ColdHeaderRMinMm));

        /// <summary>Hot header bias (≥ 0, mm): turns the whole bell into hot fluid from |z| = 97 on.</summary>
        public static float HotHeaderBias(Vector3 p) => HotHeaderBias(p, out _);

        /// <summary>Hot header bias and its exact local gradient magnitude |∇b| = |db/dz| (analytic, axial only).</summary>
        public static float HotHeaderBias(Vector3 p, out float gradMagnitude)
        {
            gradMagnitude = 0f;
            float az = MathF.Abs(p.Z);
            if (az <= HotHeaderStartAbsZMm) return 0f;
            float t = (az - HotHeaderStartAbsZMm) / HotHeaderRampMm;
            gradMagnitude = HotHeaderStrengthMm * SmoothStepDerivative(t) / HotHeaderRampMm;
            return HotHeaderStrengthMm * SmoothStep(t);
        }

        // =============================================================================================================
        // Analytic stub hydraulics
        // =============================================================================================================

        public static float StubVelocityMs => VolumeFlowM3S / (MathF.PI * Sq(StubRadiusMm * 1e-3f));
        public static float StubReynolds => AirDensityKgM3 * StubVelocityMs * (2f * StubRadiusMm * 1e-3f) / AirViscosityPaS;
        public static float StubDynamicHeadPa => 0.5f * AirDensityKgM3 * Sq(StubVelocityMs);

        /// <summary>Cold plenum flow cross-section per half ring [mm²] (14 × 42 = 588 mm²).</summary>
        public static float ColdPlenumHalfRingAreaMm2 => (ColdPlenumFluidOuterRadiusMm - CoreRadiusMm) * (ColdPlenumZMaxMm - ColdPlenumZMinMm);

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
        internal static float Sq(float x) => x * x;
        internal static float R(Vector3 p) => MathF.Sqrt(p.X * p.X + p.Y * p.Y);
        internal static float SmoothStep(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3f - 2f * t); }

        /// <summary>Polynomial smooth minimum (blend width k); smin(a − c, b − c) = smin(a, b) − c.</summary>
        public static float SmoothMin(float a, float b, float k)
        {
            float h = Math.Clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
            return b + (a - b) * h - k * h * (1f - h);
        }
    }

    /// <summary>
    /// Manifold-aware two-fluid field. Holds the raw family field and evaluates the central normalised distance
    /// <c>D(p)</c> exactly once (K1: normalised inputs are used as is, otherwise one <see cref="TwoFluidFieldNormalization.DivideByGradient"/>).
    /// <see cref="Hot"/> / <see cref="Cold"/> are the fluid SDFs incl. all hard zone cuts; <see cref="Evaluate"/> is a
    /// classification value V with V &gt; w/2 ⇔ hot, V &lt; −w/2 ⇔ cold (marked normalised → consumed as is by O1/O6).
    /// Immutable → thread-safe.
    /// </summary>
    public sealed class SealNoseManifoldField : INormalizedTwoFluidField
    {
        private readonly ITwoFluidField _core;
        private readonly bool _coreNormalized;
        private readonly float _minGradient, _halfWall, _halfWallSaturated, _coldLip;

        public SealNoseManifoldField(ITwoFluidField coreField, float wallMm, bool openAxialEnds, float halfLenMm,
            bool? coreNormalized = null, float minGradient = 0.05f)
        {
            _core = coreField ?? throw new ArgumentNullException(nameof(coreField));
            if (!(wallMm > 0f) || !float.IsFinite(wallMm)) throw new ArgumentOutOfRangeException(nameof(wallMm));
            if (!(halfLenMm > 0f) || !float.IsFinite(halfLenMm)) throw new ArgumentOutOfRangeException(nameof(halfLenMm));
            WallMm = wallMm;
            OpenAxialEnds = openAxialEnds;
            HalfLengthMm = halfLenMm;
            _halfWall = 0.5f * wallMm;
            _halfWallSaturated = TwoFluidFieldNormalization.Saturate(_halfWall, PortManifold.HeaderSaturationMm);
            _coreNormalized = coreNormalized ?? TwoFluidFieldNormalization.IsNormalized(coreField); // cached once
            _minGradient = minGradient > 0f ? minGradient : 0.05f;
            _coldLip = PortManifold.ColdHeaderLipschitz;
        }

        public ITwoFluidField CoreField => _core;
        public float WallMm { get; }
        public bool OpenAxialEnds { get; }
        public float HalfLengthMm { get; }

        /// <summary>Central normalised distance of the family field [mm] (single pass).</summary>
        public float Distance(Vector3 p)
        {
            if (_coreNormalized)
            {
                float phi = _core.Evaluate(p);
                return float.IsFinite(phi) ? phi : 0f;
            }
            return TwoFluidFieldNormalization.DivideByGradient(_core, p, 0.1f, _minGradient);
        }

        /// <summary>Hot and cold SDF in one pass (one D evaluation).</summary>
        public (float Hot, float Cold) EvaluateFluids(Vector3 p)
        {
            float hw = _halfWall;
            if (OpenAxialEnds)
            {
                float zone = MathF.Max(PortManifold.R(p) - PortManifold.HotCoreRadiusMm, MathF.Abs(p.Z) - HalfLengthMm);
                if (zone > 4f) return (zone, zone); // far outside: skip the field
                float d = Distance(p);
                return (MathF.Max(zone, hw - d), MathF.Max(zone, d + hw));
            }

            float hotZone = PortManifold.HotZoneSdf(p);
            float coldCoreZone = PortManifold.ColdCoreZoneSdf(p);
            float pure = PortManifold.ColdPlenumAndStubsFluidSdf(p);
            float az = MathF.Abs(p.Z);
            float hot, coldField;
            if (hotZone > 4f && coldCoreZone > 4f)
            {
                hot = hotZone; coldField = coldCoreZone; // far from any field-controlled zone
            }
            else if (az >= PortManifold.HotHeaderStartAbsZMm + PortManifold.HotHeaderRampMm)
            {
                hot = hotZone; coldField = coldCoreZone; // bell: pure hot; cold is cut at |z| = 95 below
            }
            else
            {
                // Header zone: the bias shifts the separator off D = 0; on the steep flank of the single-pass D (tan-like towards
                // channel centres) that would thin the wall. So the bias acts on the smoothly saturated D_s = S·tanh(D/S)
                // (dD_s/dD ≤ 1), compared against hw_s = S·tanh(hw/S) → identical geometry wherever the bias is 0, and divided
                // by its own analytic Lipschitz bound (1 + |∇b|).
                float d = TwoFluidFieldNormalization.Saturate(Distance(p), PortManifold.HeaderSaturationMm);
                float hws = _halfWallSaturated;
                float bc = PortManifold.ColdHeaderBias(p, out float gb);
                float bh = PortManifold.HotHeaderBias(p, out float gh);
                float e = (d + bc) / (1f + gb) + bh;
                // Phase 2B polish: the hot ramp (|z| ∈ [97, 101], slope up to ~11 mm/mm) is normalised like the cold header
                // by its own analytic gradient (1 + |∇b_h|): sign (= zero set) preserved → leak gate and box-face exclusivity
                // unchanged, but the hot SDF stays Lipschitz-bounded so O12 projection throws no steps in the ramp.
                hot = MathF.Max(hotZone, (hws - e) / (1f + gh));
                coldField = MathF.Max(coldCoreZone, (e + hws) / _coldLip);
            }
            float cold = MathF.Max(MathF.Min(coldField, pure), az - PortManifold.ColdMaxAbsZMm);
            return (hot, cold);
        }

        public float Hot(Vector3 p) => EvaluateFluids(p).Hot;
        public float Cold(Vector3 p) => EvaluateFluids(p).Cold;

        /// <summary>Classification value: V &gt; w/2 ⇔ hot, V &lt; −w/2 ⇔ cold, |V| ≤ w/2 ⇔ solid (continuous).</summary>
        public float Evaluate(Vector3 p)
        {
            (float h, float c) = EvaluateFluids(p);
            float a = -h, b = -c, hw = _halfWall;
            if (a > 0f) return hw + a;
            if (b > 0f) return -hw - b;
            float s = -(a + b);
            return s > 1e-12f ? hw * (a - b) / s : 0f;
        }
    }
}
