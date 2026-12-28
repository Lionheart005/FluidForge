using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace FluidForge.Projects.SealNoseHeatExchanger.XCross
{
    /// <summary>One tunable V3 parameter (name, default, search range, unit, description).</summary>
    public sealed record XCrossParamInfo(string Name, double Default, double Min, double Max, string Unit, string Description);

    /// <summary>
    /// Immutable V3 X-cross parameter set (all lengths in mm).
    /// <para>Coordinates: x = width (fan / DN100 axes fixed at x = ±62), y = depth, z = height (+z = fans / indoor,
    /// −z = DN100 / outdoor), z = 0 = centre of part B. Warm: top right (+62) → joint (+x_j, +H/2) → centre (0, +StrandOffsetY, 0)
    /// → joint (−x_j, −H/2) → bottom left (−62). Cold: bottom right (+62) → (+x_j, −H/2) → (0, −StrandOffsetY, 0) → (−x_j, +H/2)
    /// → top left (−62).</para>
    /// </summary>
    public sealed record XCrossParams
    {
        public Vector3 PrinterEnvelopeMm { get; init; } = new(250f, 210f, 210f);
        public float PortAxisOffsetXMm { get; init; } = 62f;
        public float FanFrameSizeMm { get; init; } = 120f;
        public float FanHoleSpacingMm { get; init; } = 105f;
        public float FanClearDiameterMm { get; init; } = 115f;
        public float PipeOuterDiameterMm { get; init; } = 99.0f;
        public float PipeSpigotLengthMm { get; init; } = 45f;
        public float OuterWallMm { get; init; } = 2.4f;
        public float SeparatorWallMm { get; init; } = 1.2f;
        public float CoreHeightMm { get; init; } = 170f;
        public float WaistWidthMm { get; init; } = 135f;
        public float JointWidthMm { get; init; } = 78f;
        public float CenterBridgeMm { get; init; } = 34f;
        public float DepthMidMm { get; init; } = 148f;
        public float DepthEndMm { get; init; } = 124f;
        public float CrossShapeHotTop { get; init; }
        public float CrossShapeHotBot { get; init; }
        public float CrossShapeColdBot { get; init; }
        public float CrossShapeColdTop { get; init; }
        public float SuperellipseN { get; init; } = 2.8f;
        public float StrandOffsetYMm { get; init; } = 0f;
        public float HeadHeightMm { get; init; } = 100f;
        public float FootHeightMm { get; init; } = 100f;
        public float TransitionMm { get; init; } = 18f;
        public float LamellaNoseMm { get; init; } = 12f;
        public float FlangeThicknessMm { get; init; } = 9.0f;
        public bool SymmetricDucts { get; init; } = true;

        public static XCrossParams Default { get; } = new();

        // ---- derived ----
        public float HalfCoreMm => 0.5f * CoreHeightMm;
        public float JointCentreXMm => 0.5f * CenterBridgeMm + 0.5f * JointWidthMm;
        public float ZTopMm => HalfCoreMm + HeadHeightMm;
        public float ZBotMm => HalfCoreMm + FootHeightMm;
        public float FanPlateThicknessMm => 8.0f;
        public float FanStraightMm => 20f;
        public float PipeInnerRadiusMm => 0.5f * PipeOuterDiameterMm - OuterWallMm;
        /// <summary>Lamella-free zone limit: |z| ≥ this ⇒ both channels open, no lamellae / noses.</summary>
        public float LamellaFreeAbsZMm => HalfCoreMm - FlangeThicknessMm - 3.0f;
        /// <summary>End of the S-curve: centreline and section are constant for |z| ≥ this (inside part B).</summary>
        public float FlatStartAbsZMm => HalfCoreMm - 15f;
        public float FlangeHalfXMm => JointCentreXMm + 0.5f * JointWidthMm + 20f;
        /// <summary>Flange half depth: ≥ 20 mm rim, and wide enough that the y-edge bolts (inset 8 mm) keep a straight Ø9 tool
        /// ray past the widest core section (waist depth + strand offset + skin).</summary>
        public float FlangeHalfYMm => MathF.Max(0.5f * DepthEndMm + 20f, 0.5f * DepthMidMm + StrandOffsetYMm + OuterWallMm + 13.4f);
        /// <summary>Depth of the 45° stiffening keel under the centre bridge in part B (from the joint face) [mm].
        /// 31.5 = smallest depth (0.5 mm steps) with bridge δ ≤ 0.069 mm at the 164 mm span
        /// (<see cref="JointsAndFasteners.MinKeelDepthForDeflection"/>).</summary>
        public float KeelDepthMm { get; init; } = 31.5f;
        /// <summary>Flange corner radius (≥ the 44 mm frustum depth of B → conical 45° corners, no steeper hip edges).</summary>
        public float FlangeCornerRadiusMm => 45f;

        /// <summary>Effective cross shapes (cold coupled to hot by the 180° turn about x when <see cref="SymmetricDucts"/>).</summary>
        public float EffColdBot => SymmetricDucts ? CrossShapeHotTop : CrossShapeColdBot;
        public float EffColdTop => SymmetricDucts ? CrossShapeHotBot : CrossShapeColdTop;

        public static IReadOnlyList<XCrossParamInfo> DescribeParameters() => new[]
        {
            new XCrossParamInfo(nameof(SeparatorWallMm), 1.2, 1.2, 1.6, "mm", "Hot/cold separator wall"),
            new XCrossParamInfo(nameof(CoreHeightMm), 170, 140, 200, "mm", "Part B height (max 200 incl. flanges)"),
            new XCrossParamInfo(nameof(WaistWidthMm), 135, 90, 220, "mm", "Channel width at z = 0"),
            new XCrossParamInfo(nameof(JointWidthMm), 78, 64, 82, "mm", "Channel width at the joint planes"),
            new XCrossParamInfo(nameof(DepthMidMm), 148, 110, 190, "mm", "Channel depth at z = 0"),
            new XCrossParamInfo(nameof(DepthEndMm), 124, 100, 160, "mm", "Channel depth at the joints"),
            new XCrossParamInfo(nameof(CrossShapeHotTop), 0, -25, 25, "mm", "Hot S-curve x offset at z = +H/4"),
            new XCrossParamInfo(nameof(CrossShapeHotBot), 0, -25, 25, "mm", "Hot S-curve x offset at z = −H/4"),
            new XCrossParamInfo(nameof(CrossShapeColdBot), 0, -25, 25, "mm", "Cold S-curve x offset at z = −H/4 (ignored if symmetric)"),
            new XCrossParamInfo(nameof(CrossShapeColdTop), 0, -25, 25, "mm", "Cold S-curve x offset at z = +H/4 (ignored if symmetric)"),
            new XCrossParamInfo(nameof(SuperellipseN), 2.8, 2.0, 5.0, "-", "Superellipse exponent"),
            new XCrossParamInfo(nameof(StrandOffsetYMm), 8, 0, 15, "mm", "±y strand offset at the waist"),
            new XCrossParamInfo(nameof(HeadHeightMm), 100, 60, 160, "mm", "Part A height incl. 8 mm fan plate"),
            new XCrossParamInfo(nameof(FootHeightMm), 100, 60, 160, "mm", "Part C height incl. 45 mm DN100 spigot"),
            new XCrossParamInfo(nameof(TransitionMm), 18, 8, 35, "mm", "Lamella tip transition at the rhombus rim"),
            new XCrossParamInfo(nameof(LamellaNoseMm), 12, 0, 30, "mm", "Guide nose length"),
            new XCrossParamInfo(nameof(FlangeThicknessMm), 9, 8, 12, "mm", "Joint flange thickness")
        };

        private static readonly Dictionary<string, Func<XCrossParams, float>> Getters = new()
        {
            [nameof(PortAxisOffsetXMm)] = p => p.PortAxisOffsetXMm, [nameof(FanFrameSizeMm)] = p => p.FanFrameSizeMm,
            [nameof(FanHoleSpacingMm)] = p => p.FanHoleSpacingMm, [nameof(FanClearDiameterMm)] = p => p.FanClearDiameterMm,
            [nameof(PipeOuterDiameterMm)] = p => p.PipeOuterDiameterMm, [nameof(PipeSpigotLengthMm)] = p => p.PipeSpigotLengthMm,
            [nameof(OuterWallMm)] = p => p.OuterWallMm, [nameof(SeparatorWallMm)] = p => p.SeparatorWallMm,
            [nameof(CoreHeightMm)] = p => p.CoreHeightMm, [nameof(WaistWidthMm)] = p => p.WaistWidthMm,
            [nameof(JointWidthMm)] = p => p.JointWidthMm, [nameof(CenterBridgeMm)] = p => p.CenterBridgeMm,
            [nameof(DepthMidMm)] = p => p.DepthMidMm, [nameof(DepthEndMm)] = p => p.DepthEndMm,
            [nameof(CrossShapeHotTop)] = p => p.CrossShapeHotTop, [nameof(CrossShapeHotBot)] = p => p.CrossShapeHotBot,
            [nameof(CrossShapeColdBot)] = p => p.CrossShapeColdBot, [nameof(CrossShapeColdTop)] = p => p.CrossShapeColdTop,
            [nameof(SuperellipseN)] = p => p.SuperellipseN, [nameof(StrandOffsetYMm)] = p => p.StrandOffsetYMm,
            [nameof(HeadHeightMm)] = p => p.HeadHeightMm, [nameof(FootHeightMm)] = p => p.FootHeightMm,
            [nameof(TransitionMm)] = p => p.TransitionMm, [nameof(LamellaNoseMm)] = p => p.LamellaNoseMm,
            [nameof(FlangeThicknessMm)] = p => p.FlangeThicknessMm, [nameof(KeelDepthMm)] = p => p.KeelDepthMm,
            ["PrinterEnvelopeXMm"] = p => p.PrinterEnvelopeMm.X, ["PrinterEnvelopeYMm"] = p => p.PrinterEnvelopeMm.Y,
            ["PrinterEnvelopeZMm"] = p => p.PrinterEnvelopeMm.Z, [nameof(SymmetricDucts)] = p => p.SymmetricDucts ? 1f : 0f
        };

        public Dictionary<string, double> ToDictionary()
        {
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var kv in Getters) d[kv.Key] = Math.Round(kv.Value(this), 4);
            return d;
        }

        /// <summary>Builds a parameter set from a dictionary (unknown keys ignored, tunables clamped to their ranges,
        /// <see cref="WaistWidthMm"/> soft-limited to the printer envelope, <see cref="LamellaNoseMm"/> hard-limited).</summary>
        public static XCrossParams FromDictionary(IReadOnlyDictionary<string, double>? values)
        {
            XCrossParams p = Default;
            if (values == null) return p;
            float G(string k, float fb) => values.TryGetValue(k, out double v) && double.IsFinite(v) ? (float)v : fb;
            p = p with
            {
                PrinterEnvelopeMm = new Vector3(G("PrinterEnvelopeXMm", p.PrinterEnvelopeMm.X), G("PrinterEnvelopeYMm", p.PrinterEnvelopeMm.Y), G("PrinterEnvelopeZMm", p.PrinterEnvelopeMm.Z)),
                PortAxisOffsetXMm = G(nameof(PortAxisOffsetXMm), p.PortAxisOffsetXMm),
                FanFrameSizeMm = G(nameof(FanFrameSizeMm), p.FanFrameSizeMm),
                FanHoleSpacingMm = G(nameof(FanHoleSpacingMm), p.FanHoleSpacingMm),
                FanClearDiameterMm = G(nameof(FanClearDiameterMm), p.FanClearDiameterMm),
                PipeOuterDiameterMm = G(nameof(PipeOuterDiameterMm), p.PipeOuterDiameterMm),
                PipeSpigotLengthMm = G(nameof(PipeSpigotLengthMm), p.PipeSpigotLengthMm),
                OuterWallMm = G(nameof(OuterWallMm), p.OuterWallMm),
                SeparatorWallMm = G(nameof(SeparatorWallMm), p.SeparatorWallMm),
                CoreHeightMm = G(nameof(CoreHeightMm), p.CoreHeightMm),
                WaistWidthMm = G(nameof(WaistWidthMm), p.WaistWidthMm),
                JointWidthMm = G(nameof(JointWidthMm), p.JointWidthMm),
                CenterBridgeMm = G(nameof(CenterBridgeMm), p.CenterBridgeMm),
                DepthMidMm = G(nameof(DepthMidMm), p.DepthMidMm),
                DepthEndMm = G(nameof(DepthEndMm), p.DepthEndMm),
                CrossShapeHotTop = G(nameof(CrossShapeHotTop), p.CrossShapeHotTop),
                CrossShapeHotBot = G(nameof(CrossShapeHotBot), p.CrossShapeHotBot),
                CrossShapeColdBot = G(nameof(CrossShapeColdBot), p.CrossShapeColdBot),
                CrossShapeColdTop = G(nameof(CrossShapeColdTop), p.CrossShapeColdTop),
                SuperellipseN = G(nameof(SuperellipseN), p.SuperellipseN),
                StrandOffsetYMm = G(nameof(StrandOffsetYMm), p.StrandOffsetYMm),
                HeadHeightMm = G(nameof(HeadHeightMm), p.HeadHeightMm),
                FootHeightMm = G(nameof(FootHeightMm), p.FootHeightMm),
                TransitionMm = G(nameof(TransitionMm), p.TransitionMm),
                LamellaNoseMm = G(nameof(LamellaNoseMm), p.LamellaNoseMm),
                FlangeThicknessMm = G(nameof(FlangeThicknessMm), p.FlangeThicknessMm),
                KeelDepthMm = G(nameof(KeelDepthMm), p.KeelDepthMm),
                SymmetricDucts = G(nameof(SymmetricDucts), 1f) >= 0.5f
            };
            return p.Clamped();
        }

        /// <summary>Clamps all tunables to their documented ranges (incl. the soft envelope limit of the waist).</summary>
        public XCrossParams Clamped()
        {
            XCrossParams p = this;
            foreach (XCrossParamInfo info in DescribeParameters())
            {
                float v = Getters[info.Name](p);
                float c = Math.Clamp(v, (float)info.Min, (float)info.Max);
                if (c != v) p = SetByName(p, info.Name, c);
            }
            // soft limit: part B (waist + skin + hull allowance) stays inside the B limit of the bed
            float maxWaist = p.PrinterEnvelopeMm.X - 10f - 2f * (p.OuterWallMm + XCrossDucts.HullAllowanceMm);
            if (p.WaistWidthMm > maxWaist) p = p with { WaistWidthMm = maxWaist };
            float maxNose = MathF.Max(0f, p.LamellaFreeAbsZMm - 1f);
            if (p.LamellaNoseMm > maxNose) p = p with { LamellaNoseMm = maxNose };
            if (p.FlangeThicknessMm < 8f) p = p with { FlangeThicknessMm = 8f };
            return p;
        }

        private static XCrossParams SetByName(XCrossParams p, string name, float v) => name switch
        {
            nameof(SeparatorWallMm) => p with { SeparatorWallMm = v },
            nameof(CoreHeightMm) => p with { CoreHeightMm = v },
            nameof(WaistWidthMm) => p with { WaistWidthMm = v },
            nameof(JointWidthMm) => p with { JointWidthMm = v },
            nameof(DepthMidMm) => p with { DepthMidMm = v },
            nameof(DepthEndMm) => p with { DepthEndMm = v },
            nameof(CrossShapeHotTop) => p with { CrossShapeHotTop = v },
            nameof(CrossShapeHotBot) => p with { CrossShapeHotBot = v },
            nameof(CrossShapeColdBot) => p with { CrossShapeColdBot = v },
            nameof(CrossShapeColdTop) => p with { CrossShapeColdTop = v },
            nameof(SuperellipseN) => p with { SuperellipseN = v },
            nameof(StrandOffsetYMm) => p with { StrandOffsetYMm = v },
            nameof(HeadHeightMm) => p with { HeadHeightMm = v },
            nameof(FootHeightMm) => p with { FootHeightMm = v },
            nameof(TransitionMm) => p with { TransitionMm = v },
            nameof(LamellaNoseMm) => p with { LamellaNoseMm = v },
            nameof(FlangeThicknessMm) => p with { FlangeThicknessMm = v },
            _ => p
        };

        public override string ToString()
            => string.Join(", ", ToDictionary().Select(kv => kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Cross-section of one duct at height z: superellipse centre (Cx, Cy), half-axes A (x), B (y), exponent N.</summary>
    public readonly record struct DuctSection(float Cx, float Cy, float A, float B, float N);

    /// <summary>Exact part extents of A/B/C (incl. flanges, pins, hull allowance) against the printer bed.</summary>
    public sealed record EnvelopeCheckResult(
        Vector3 PartA, Vector3 PartB, Vector3 PartC,
        Vector3 LimitAC, Vector3 LimitB,
        bool FitsA, bool FitsB, bool FitsC,
        float FlangeWidthMm, float FlangeDepthMm, float CenterBridgeMm, float JointCentreXMm)
    {
        public bool Fits => FitsA && FitsB && FitsC;
    }

    /// <summary>
    /// V3 X-cross duct zones (pure, thread-safe SDFs, &lt; 0 inside the duct zone). Each duct is a swept superellipse
    /// whose section (centre, half-axes, exponent) varies smoothly in z; the distance is gradient-normalised in 3D
    /// (<c>(g − 1)/|∇g|</c> with g the degree-1 homogeneous superellipse norm incl. the z-derivative of the sweep, which
    /// contains the tilt factor <c>1/√(1 + x'² + y'²)</c> and the taper terms) → |∇d| ≈ 1, exact wall offsets.
    /// </summary>
    public static class XCrossDucts
    {
        /// <summary>Extra outer allowance reserved for <c>IHullStyle</c> skins (per side) in the envelope check [mm].</summary>
        public const float HullAllowanceMm = 3.0f;
        /// <summary>Exponent m of the inner-edge profile P(ζ) = (ζ − ζᵐ/m)/(1 − 1/m): max slope m/(m − 1) × mean slope.</summary>
        public const float InnerEdgeExponent = 25f;
        public const float PipeBeadDepthMm = 2.6f;
        public const float PipeGrooveFromEndMm = 16f;
        public const float PipeGrooveWidthMm = 4.2f;
        public const float PipeGrooveDepthMm = 2.0f;

        private const float DerivStep = 0.05f;

        // =============================================================================================================
        // Section profiles
        // =============================================================================================================

        public static DuctSection HotSection(XCrossParams p, float z) => Section(p, z, hot: true);
        public static DuctSection ColdSection(XCrossParams p, float z) => Section(p, z, hot: false);

        /// <summary>Duct section at height z (hot: +x on top, cold: −x on top).</summary>
        public static DuctSection Section(XCrossParams p, float z, bool hot)
        {
            float hc = p.HalfCoreMm, xj = p.JointCentreXMm, x62 = p.PortAxisOffsetXMm;
            float aj = 0.5f * p.JointWidthMm, bj = 0.5f * p.DepthEndMm, n = p.SuperellipseN;
            float sTop = hot ? 1f : -1f; // x side of the top end
            if (z >= hc)
            {
                // Part A: loft joint superellipse → fan circle, then straight run-in (incl. fan plate)
                float rFan = 0.5f * p.FanClearDiameterMm;
                float len = MathF.Max(1f, p.HeadHeightMm - p.FanStraightMm);
                float t = XMath.SmoothStep((z - hc) / len);
                return new DuctSection(sTop * XMath.Lerp(xj, x62, t), 0f, XMath.Lerp(aj, rFan, t), XMath.Lerp(bj, rFan, t), XMath.Lerp(n, 2f, t));
            }
            if (z <= -hc)
            {
                // Part C: loft joint superellipse → DN100 inner circle, then straight spigot channel (with seal bead)
                float rIn = p.PipeInnerRadiusMm;
                float len = MathF.Max(1f, p.FootHeightMm - p.PipeSpigotLengthMm);
                float t = XMath.SmoothStep((-hc - z) / len);
                float r = XMath.Lerp(aj, rIn, t) - (t >= 1f ? PipeBead(p, z) : 0f);
                float rb = XMath.Lerp(bj, rIn, t) - (t >= 1f ? PipeBead(p, z) : 0f);
                return new DuctSection(-sTop * XMath.Lerp(xj, x62, t), 0f, r, rb, XMath.Lerp(n, 2f, t));
            }

            // Part B: the two section edges are prescribed (upper half, hot; the rest by point symmetry):
            //   inner edge  e_in(ζ)  = −a_w + (a_w + x_j − a_j)·P(ζ),  P = (ζ − ζᵐ/m)/(1 − 1/m)   (near-constant slope, P′(1) = 0)
            //   outer edge  e_out(ζ) =  a_w + (x_j + a_j − a_w)·Q(ζ),  Q = 1 − (1 − ζ)ᵏ, k chosen so that e_in′(0) = e_out′(0)
            // ⇒ centreline cx = (e_in + e_out)/2 is odd and C1 through the waist (Hermite-like S-curve), a = (e_out − e_in)/2 is
            // even with a′(0) = 0, both have zero slope at the joint (C1 with the part-A/C lofts). The inner edge travel is spread
            // over the whole half height → max edge slope ≈ 1.04 (≈ 46° from vertical) for lamella leading edges and pure walls.
            float zeta = MathF.Min(MathF.Abs(z) / hc, 1f);
            float sgn = z >= 0f ? 1f : -1f;
            float aw = 0.5f * p.WaistWidthMm;
            float dIn = aw + xj - aj, dOut = xj + aj - aw;
            const float m = InnerEdgeExponent;
            float pz = (zeta - MathF.Pow(zeta, m) / m) / (1f - 1f / m);
            // outer edge: cubic Hermite with start slope σ = e_in′(0) (⇒ a′(0) = 0 exactly, for ANY waist width incl. aw > x_j + a_j)
            // and zero end slope: e_out = aw + σ·(ζ³ − 2ζ² + ζ) + dOut·(3ζ² − 2ζ³)
            float sigma = dIn * m / (m - 1f);
            float z2 = zeta * zeta, z3 = z2 * zeta;
            float eIn = -aw + dIn * pz, eOut = aw + sigma * (z3 - 2f * z2 + zeta) + dOut * (3f * z2 - 2f * z3);
            float baseX = sgn * 0.5f * (eIn + eOut);
            float a = 0.5f * (eOut - eIn);
            float shape = hot ? (z >= 0f ? p.CrossShapeHotTop : p.CrossShapeHotBot) : (z >= 0f ? p.EffColdTop : p.EffColdBot);
            float bump = shape * XMath.Sq(MathF.Sin(MathF.PI * zeta)); // peak at z = ±H/4, zero slope at the waist and the joint
            float cx = (hot ? baseX : -baseX) + bump;
            float b = bj + (0.5f * p.DepthMidMm - bj) * (1f - XMath.SmoothStep(zeta));
            float zf = p.FlatStartAbsZMm;
            float cy = 0f;
            if (MathF.Abs(z) < zf) cy = (hot ? 1f : -1f) * p.StrandOffsetYMm * XMath.Sq(MathF.Cos(0.5f * MathF.PI * MathF.Abs(z) / zf));
            return new DuctSection(cx, cy, a, b, n);
        }

        /// <summary>Inner seal bead of the spigot (keeps ≥ 3.0 mm wall under the 2.0 mm deep outer seal groove).</summary>
        public static float PipeBead(XCrossParams p, float z)
        {
            float zg = -p.ZBotMm + PipeGrooveFromEndMm;
            float half = 0.5f * PipeGrooveWidthMm + 1.0f;
            float dz = MathF.Abs(z - zg);
            return PipeBeadDepthMm * Math.Clamp((half + PipeBeadDepthMm - dz) / PipeBeadDepthMm, 0f, 1f);
        }

        // =============================================================================================================
        // Duct SDFs
        // =============================================================================================================

        /// <summary>Open tube (no end caps) of the hot duct, gradient-normalised distance [mm].</summary>
        public static float HotTubeSdf(XCrossParams p, Vector3 q) => TubeSdf(p, q, hot: true);
        public static float ColdTubeSdf(XCrossParams p, Vector3 q) => TubeSdf(p, q, hot: false);

        /// <summary>Hot duct zone (&lt; 0 in the fluid zone), cut flat at the fan face (z = +Z_top) and the spigot end (z = −Z_bot).</summary>
        public static float HotDuctSdf(XCrossParams p, Vector3 q) => MathF.Max(HotTubeSdf(p, q), EndCut(p, q.Z));
        public static float ColdDuctSdf(XCrossParams p, Vector3 q) => MathF.Max(ColdTubeSdf(p, q), EndCut(p, q.Z));

        public static float EndCut(XCrossParams p, float z) => MathF.Max(z - p.ZTopMm, -p.ZBotMm - z);

        /// <summary>Port overshoot used ONLY for solid subtraction (fluids still end exactly at ±Z) [mm].</summary>
        public const float PortOvershootMm = 4f;

        /// <summary>
        /// Open port bores for solid subtraction: the constant Ø115 fan bore from 1 mm below the fan face to +4 mm above it, and
        /// the DN100 inner bore from 1 mm above the spigot end to −4 mm below it (&lt; 0 inside). Guarantees no zero-thickness skin.
        /// </summary>
        public static float OpenPortsSdf(XCrossParams p, Vector3 q, float tubeMin)
        {
            float top = MathF.Max(tubeMin, MathF.Max(p.ZTopMm - 1f - q.Z, q.Z - p.ZTopMm - PortOvershootMm));
            float bot = MathF.Max(tubeMin, MathF.Max(q.Z - (-p.ZBotMm + 1f), -p.ZBotMm - PortOvershootMm - q.Z));
            return MathF.Min(top, bot);
        }

        /// <summary>
        /// 45° stiffening keel under the centre bridge of part B (both joints): full bridge width (CenterBridgeMm) down to
        /// KeelDepth − bridge/2, then a 45° V to the apex at KeelDepth below the joint face (&lt; 0 inside). Removed from both
        /// fluids (never opens anything → leak-free); printable (vertical + 45° faces).
        /// </summary>
        public static float KeelSdf(XCrossParams p, Vector3 q)
        {
            float az = MathF.Abs(q.Z), hc = p.HalfCoreMm;
            if (az > hc + 1f || az < hc - p.KeelDepthMm - 1f) return 1e3f;
            float ax = MathF.Abs(q.X);
            float rect = ax - 0.5f * p.CenterBridgeMm;
            float vee = (ax - (az - (hc - p.KeelDepthMm))) * 0.70710678f;
            return MathF.Max(MathF.Max(rect, vee), az - hc);
        }

        public static float TubeSdf(XCrossParams p, Vector3 q, bool hot)
        {
            DuctSection s = Section(p, q.Z, hot);
            // straight DN100 spigot (circle, only the seal bead varies with z): exact radial distance. The gradient-
            // normalised form below would shrink the distance on the 45° bead ramp by ~√2 and inflate the outer skin.
            if (q.Z <= -p.HalfCoreMm - MathF.Max(1f, p.FootHeightMm - p.PipeSpigotLengthMm))
                return MathF.Sqrt(XMath.Sq(q.X - s.Cx) + XMath.Sq(q.Y - s.Cy)) - s.A;
            DuctSection s1 = Section(p, q.Z + DerivStep, hot), s0 = Section(p, q.Z - DerivStep, hot);
            float inv = 1f / (2f * DerivStep);
            float dcx = (s1.Cx - s0.Cx) * inv, dcy = (s1.Cy - s0.Cy) * inv, da = (s1.A - s0.A) * inv, db = (s1.B - s0.B) * inv;
            return SuperellipseDistance3(q.X - s.Cx, q.Y - s.Cy, s.A, s.B, s.N, dcx, dcy, da, db);
        }

        /// <summary>2D gradient-normalised superellipse distance [mm] (exact on the axes, |∇d| ≈ 1).</summary>
        public static float SuperellipseDistance2(float x, float y, float a, float b, float n)
            => SuperellipseDistance3(x, y, a, b, n, 0f, 0f, 0f, 0f);

        /// <summary>
        /// g(x, y) = (|x/a|ⁿ + |y/b|ⁿ)^(1/n) (homogeneous, degree 1). d = (g − 1)/|∇₃g| where ∂g/∂z collects the sweep
        /// (centre slope c′) and the taper (a′, b′) → the 3D normalisation contains the tilt factor 1/√(1 + c′²).
        /// </summary>
        public static float SuperellipseDistance3(float x, float y, float a, float b, float n, float dcx, float dcy, float da, float db)
        {
            float qx = MathF.Abs(x) / a, qy = MathF.Abs(y) / b;
            float m = MathF.Max(qx, qy);
            if (m < 1e-6f) return -MathF.Min(a, b);
            // scale-safe evaluation
            float rx = qx / m, ry = qy / m;
            float px = MathF.Pow(rx, n), py = MathF.Pow(ry, n);
            float sum = px + py;
            float g = m * MathF.Pow(sum, 1f / n);
            float k = MathF.Pow(sum, 1f / n - 1f); // S^(1/n − 1) in the scaled frame (degree-0 parts)
            float gxu = k * (rx > 0f ? px / rx : 0f); // ∂g/∂qx
            float gyu = k * (ry > 0f ? py / ry : 0f);
            float gx = gxu / a * MathF.Sign(x), gy = gyu / b * MathF.Sign(y);
            float ga = -gxu * qx / a, gb = -gyu * qy / b; // ∂g/∂a, ∂g/∂b
            float gz = -(gx * dcx + gy * dcy) + ga * da + gb * db;
            float grad = MathF.Sqrt(gx * gx + gy * gy + gz * gz);
            if (!(grad > 1e-9f)) return -MathF.Min(a, b);
            return (g - 1f) / grad;
        }

        // =============================================================================================================
        // Envelope
        // =============================================================================================================

        /// <summary>Analytic part extents (A incl. fan plates, B incl. centring pins + hull allowance, C incl. spigots) vs the bed.</summary>
        public static EnvelopeCheckResult CheckEnvelope(XCrossParams p)
        {
            float fw = 2f * p.FlangeHalfXMm, fd = 2f * p.FlangeHalfYMm;
            float fanW = 2f * (p.PortAxisOffsetXMm + 0.5f * p.FanFrameSizeMm);
            float aX = MathF.Max(fanW, fw), aY = MathF.Max(p.FanFrameSizeMm, fd);
            var a = new Vector3(aX, aY, p.HeadHeightMm);
            float skin = p.OuterWallMm + HullAllowanceMm;
            float bX = MathF.Max(fw, p.WaistWidthMm + 2f * skin);
            float bY = MathF.Max(fd, p.DepthMidMm + 2f * (p.StrandOffsetYMm + skin));
            var b = new Vector3(bX, bY, p.CoreHeightMm + JointsAndFasteners.PinHeightMm);
            float spX = 2f * (p.PortAxisOffsetXMm + 0.5f * p.PipeOuterDiameterMm);
            var c = new Vector3(MathF.Max(fw, spX), MathF.Max(fd, p.PipeOuterDiameterMm), p.FootHeightMm);
            Vector3 env = p.PrinterEnvelopeMm;
            var limAC = new Vector3(env.X - 4f, env.Y - 10f, env.Z - 10f);
            var limB = new Vector3(env.X - 10f, env.Y - 10f, env.Z - 10f);
            static bool Le(Vector3 v, Vector3 l) => v.X <= l.X + 1e-3f && v.Y <= l.Y + 1e-3f && v.Z <= l.Z + 1e-3f;
            float bridge = 2f * (p.JointCentreXMm - 0.5f * p.JointWidthMm);
            return new EnvelopeCheckResult(a, b, c, limAC, limB, Le(a, limAC), Le(b, limB), Le(c, limAC), fw, fd, bridge, p.JointCentreXMm);
        }
    }

    /// <summary>Small pure math helpers shared by the V3 X-cross geometry.</summary>
    public static class XMath
    {
        public static float Sq(float x) => x * x;
        public static float Lerp(float a, float b, float t) => a + (b - a) * t;
        public static float SmoothStep(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3f - 2f * t); }
        public static float SmoothStepDerivative(float t) => t <= 0f || t >= 1f ? 0f : 6f * t * (1f - t);

        /// <summary>Polynomial smooth minimum (blend width k ≥ 0).</summary>
        public static float SmoothMin(float a, float b, float k)
        {
            if (k <= 1e-6f) return MathF.Min(a, b);
            float h = Math.Clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
            return b + (a - b) * h - k * h * (1f - h);
        }

        /// <summary>Exact 2D rounded-rectangle SDF (half extents hx, hy, corner radius r).</summary>
        public static float RoundedBox(float x, float y, float hx, float hy, float r)
        {
            r = MathF.Min(r, MathF.Min(hx, hy));
            float qx = MathF.Abs(x) - hx + r, qy = MathF.Abs(y) - hy + r;
            float ox = MathF.Max(qx, 0f), oy = MathF.Max(qy, 0f);
            return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0f) - r;
        }

        /// <summary>Exact 2D box SDF.</summary>
        public static float Box(float x, float y, float hx, float hy) => RoundedBox(x, y, hx, hy, 0f);

        /// <summary>Exact 2D regular hexagon SDF with inradius ri (= SW/2), flats parallel to x.</summary>
        public static float Hexagon(float x, float y, float ri)
        {
            const float kx = -0.866025404f, ky = 0.5f, kz = 0.577350269f;
            float px = MathF.Abs(x), py = MathF.Abs(y);
            float d = 2f * MathF.Min(kx * px + ky * py, 0f);
            px -= d * kx; py -= d * ky;
            px -= Math.Clamp(px, -kz * ri, kz * ri);
            py -= ri;
            float len = MathF.Sqrt(px * px + py * py);
            return len * MathF.Sign(py);
        }

        /// <summary>Capped cylinder along z (radius r, z ∈ [z0, z1]), exact.</summary>
        public static float CylinderZ(Vector3 q, float cx, float cy, float r, float z0, float z1)
        {
            float dr = MathF.Sqrt(Sq(q.X - cx) + Sq(q.Y - cy)) - r;
            float dz = MathF.Max(z0 - q.Z, q.Z - z1);
            float ox = MathF.Max(dr, 0f), oz = MathF.Max(dz, 0f);
            return MathF.Sqrt(ox * ox + oz * oz) + MathF.Min(MathF.Max(dr, dz), 0f);
        }
    }
}
