using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace FluidForge.Projects.SealNoseHeatExchanger.XCross
{
    /// <summary>One M4 bolt of a joint flange (x, y in the joint plane; <c>IsCenter</c> = centre-bridge bolt on x = 0).</summary>
    public readonly record struct JointBolt(Vector2 Xy, bool IsCenter);

    /// <summary>One bill-of-materials line.</summary>
    public sealed record BomLine(string Item, string Standard, int Quantity, string Note);

    /// <summary>Hand calculation of one bolted PETG joint (all forces in N, stresses in MPa).</summary>
    public sealed record JointMechanics(
        float CordLineLoadNPerMm, float SealForcePerJointN, int BoltsPerJoint, float SealForcePerBoltN,
        float RecommendedPreloadN, float TighteningTorqueNm,
        float WasherPressureMPa, float SfWasherPressure,
        float MaxPerimeterSpacingMm, float MaxCenterSpacingMm,
        float FlangeBendingStressMPa, float SfFlangeBending, float FlangeDeflectionMm, float AllowedDeflectionMm,
        float BoltStressMPa, float SfBolt,
        float BridgeSpanMm, float BridgeLineLoadNPerMm, float BridgeHeightMm, float BridgeInertiaMm4,
        float BridgeStressMPa, float SfBridge, float BridgeDeflectionMm, float SideRibInertiaACMm4,
        float SafetyFactor)
    {
        public bool DeflectionOk => FlangeDeflectionMm <= AllowedDeflectionMm && BridgeDeflectionMm <= AllowedDeflectionMm;
    }

    /// <summary>Full bill of materials + mechanics of the 3-part V3 assembly.</summary>
    public sealed record PartsAndMechanics(
        IReadOnlyList<BomLine> Bom,
        int JointBoltCount, int FanBoltCount, string JointBoltSpec, string FanBoltSpec,
        IReadOnlyList<float> JointOringLengthsMm, float Dn100OringLengthMm, float TotalCordLengthMm,
        float OringFillNominal, float OringFillWorstCase, float OringCompressionNominal,
        JointMechanics Mechanics);

    /// <summary>
    /// All mechanical interfaces of the V3 X-cross as pure (thread-safe) analytic SDFs: joint flanges (with 45° print
    /// chamfer frusta on the non-sealing back side), contour-following O-ring grooves, the open vent gap, M4 joint and fan
    /// bolts (holes, hex pockets, washer seats, tool access), asymmetric centring pins, fan plates and DN100 spigots, the
    /// keep-out SDF that no <c>IHullStyle</c> may cover, and the BOM / hand calculation.
    /// <para>Fastening convention: socket head + DIN 125 washer on the part-B side (washer seat counterbore from B's flange back
    /// face), DIN 934 nut in a SW 7.3 hex pocket in the back face of A resp. C. Fan bolts: head on the fan, nut pocket on the
    /// underside of the fan plate. The bottom joint uses a loose Ø5 × 8 dowel (ISO 2338) in Ø5.3 holes in B and C, since B
    /// prints upright on that face (integral pins only on B's top face).</para>
    /// </summary>
    public static class JointsAndFasteners
    {
        // ---- O-ring (Ø3.0 cord) ----
        public const float CordDiameterMm = 3.0f;
        public const float GrooveWidthMm = 4.2f;
        public const float GrooveDepthMm = 2.3f;
        public const float GrooveLandMm = 2.5f;
        public const float GrooveCentreOffsetMm = GrooveLandMm + 0.5f * GrooveWidthMm; // 4.6
        public const float FdmToleranceMm = 0.2f;

        // ---- vent gap ----
        public const float VentWidthMm = 2.2f;
        public const float VentDepthMm = 2.2f;
        public const float VentBypassRadiusMm = 6.3f; // r ∈ [5.2, 7.4]
        public const float VentMaxAbsXMm = 7.8f;
        public const float BoltEyeDiameterMm = 10.0f;

        // ---- M4 ----
        public const float BoltHoleDiameterMm = 4.5f;
        public const float HexPocketSwMm = 7.3f;
        public const float HexPocketDepthMm = 3.5f;
        public const float WasherSeatDiameterMm = 9.5f;
        public const float ToolAccessDiameterMm = 9.0f;
        /// <summary>Straight Ø9 tool ray behind every head (part B side, hex key) and below every fan nut pocket [mm].</summary>
        public const float ToolAccessLengthMm = 30f;
        /// <summary>Straight Ø9 ray behind every joint nut pocket in A / C (insert nut, counter-hold) [mm].</summary>
        public const float NutAccessLengthMm = 10f;
        public const float BoltInsetFromEdgeMm = 8f;
        public const float MaxPerimeterSpacingMm = 75f;
        public const float MaxCenterSpacingMm = 60f;

        // ---- centring pins ----
        public const float PinDiameterMm = 5.0f;
        public const float PinHeightMm = 4.0f;
        public const float PinChamferMm = 0.5f;
        public const float PinHoleDiameterMm = 5.3f;
        public const float PinHoleDepthMm = 4.5f;
        public const float PinSecondYMm = -18f;

        // ---- fan ----
        public const float FanCableNotchWidthMm = 6f;
        public const float FanCableNotchDepthMm = 4f;
        public const float FanCableNotchYMm = 40f;
        public const float ArrowDepthMm = 0.8f;

        // ---- flange frusta (45° print chamfer) ----
        public const float FrustumLengthBMm = 44f;
        public const float FrustumLengthCMm = 40f;
        /// <summary>A's frustum is uncapped (runs to its apex): a capped end would be a flat ceiling when A prints flipped.</summary>
        public const float FrustumLengthAMm = 400f;

        // ---- materials (PETG) ----
        public const float PetgYieldMPa = 45f;
        public const float PetgModulusMPa = 2100f;
        public const float CordLineLoadNPerMm = 1.5f;  // ~23 % squeeze of a Ø3 silicone/EPDM cord
        public const float BoltStressAreaMm2 = 8.78f;  // M4
        public const float BoltYieldMPa = 640f;        // 8.8
        public const float WasherOdMm = 9.0f, WasherIdMm = 4.3f; // DIN 125 M4

        private const float Sqrt2 = 1.41421356f;

        // =============================================================================================================
        // Joint-plane channel contours
        // =============================================================================================================

        /// <summary>2D distance to the hot / cold channel contour in the joint plane z = zSign·H/2 (hot at +x_j on top, −x_j at the bottom).</summary>
        public static (float Hot, float Cold) JointChannelDistance2(XCrossParams p, float x, float y, float zSign)
        {
            float xj = p.JointCentreXMm, a = 0.5f * p.JointWidthMm, b = 0.5f * p.DepthEndMm, n = p.SuperellipseN;
            float hx = zSign >= 0f ? xj : -xj;
            return (XCrossDucts.SuperellipseDistance2(x - hx, y, a, b, n), XCrossDucts.SuperellipseDistance2(x + hx, y, a, b, n));
        }

        /// <summary>Flange outline (rounded rectangle), &lt; 0 inside.</summary>
        public static float FlangeOutline2(XCrossParams p, float x, float y)
            => XMath.RoundedBox(x, y, p.FlangeHalfXMm, p.FlangeHalfYMm, p.FlangeCornerRadiusMm);

        /// <summary>Minimum flange rim (channel contour → flange edge) sampled along both channel contours [mm].</summary>
        public static float MinFlangeRimMm(XCrossParams p)
        {
            float best = float.MaxValue;
            foreach (Vector2 q in SampleContour(p, 0f, 720, +1f).Concat(SampleContour(p, 0f, 720, -1f)))
                best = MathF.Min(best, -FlangeOutline2(p, q.X, q.Y));
            return best;
        }

        // =============================================================================================================
        // Bolt / pin positions
        // =============================================================================================================

        /// <summary>
        /// M4 bolts of one joint (identical at both joints): perimeter bolts on the flange outline inset by 8 mm, evenly spaced
        /// (≤ 75 mm, even count, starting at (0, +y) → point-symmetric), and centre-bridge bolts on x = 0 incl. y = 0 (≤ 60 mm).
        /// </summary>
        public static IReadOnlyList<JointBolt> GetJointBoltPositions(XCrossParams p)
            => BoltCache.GetValue(p ?? throw new ArgumentNullException(nameof(p)), ComputeJointBolts);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<XCrossParams, IReadOnlyList<JointBolt>> BoltCache = new();

        private static IReadOnlyList<JointBolt> ComputeJointBolts(XCrossParams p)
        {
            float hx = p.FlangeHalfXMm - BoltInsetFromEdgeMm, hy = p.FlangeHalfYMm - BoltInsetFromEdgeMm;
            float r = MathF.Max(1f, p.FlangeCornerRadiusMm - BoltInsetFromEdgeMm);
            float len = RoundedRectPerimeter(hx, hy, r);
            int n = (int)MathF.Ceiling(len / MaxPerimeterSpacingMm);
            if (n % 2 == 1) n++;
            // even count starting at (0, +hy) → the two centre-bridge end bolts (0, ±hy) lie on the perimeter, OUTSIDE the
            // channel depth; no bolt inside |y| < DepthEnd/2 (unreachable between the converging channels).
            var list = new List<JointBolt>();
            for (int i = 0; i < n; i++)
            {
                Vector2 v = PointOnRoundedRect(hx, hy, r, i * len / n);
                if (MathF.Abs(v.X) < 1e-3f) v = new Vector2(0f, v.Y);
                list.Add(new JointBolt(v, MathF.Abs(v.X) < 1e-3f));
            }
            return list.ToArray();
        }

        /// <summary>Asymmetric centring pins (same x, y at both joints): (−x_pin, 0) and (+x_pin, −18); a 180° turn about z never maps the set onto itself.</summary>
        public static IReadOnlyList<Vector2> GetPinPositions(XCrossParams p)
        {
            float xp = p.FlangeHalfXMm - BoltInsetFromEdgeMm;
            return new[] { new Vector2(-xp, 0f), new Vector2(xp, PinSecondYMm) };
        }

        /// <summary>8 fan bolts: 105 × 105 mm pattern around each fan axis (x = ±62).</summary>
        public static IReadOnlyList<Vector2> GetFanBoltPositions(XCrossParams p)
        {
            float h = 0.5f * p.FanHoleSpacingMm, x0 = p.PortAxisOffsetXMm;
            var list = new List<Vector2>();
            foreach (float sx in new[] { -1f, 1f })
                foreach (float dx in new[] { -h, h })
                    foreach (float dy in new[] { -h, h })
                        list.Add(new Vector2(sx * x0 + dx, dy));
            return list;
        }

        public static float RoundedRectPerimeter(float hx, float hy, float r) => 4f * (hx - r) + 4f * (hy - r) + 2f * MathF.PI * r;

        /// <summary>Point at arc length s on a rounded rectangle, starting at (0, +hy), clockwise.</summary>
        public static Vector2 PointOnRoundedRect(float hx, float hy, float r, float s)
        {
            float sx = hx - r, sy = hy - r, q = 0.5f * MathF.PI * r;
            float L = RoundedRectPerimeter(hx, hy, r);
            s = ((s % L) + L) % L;
            // segments: top-right half, arc TR, right, arc BR, bottom, arc BL, left, arc TL, top-left half
            float[] lens = { sx, q, 2f * sy, q, 2f * sx, q, 2f * sy, q, sx };
            int k = 0;
            while (k < lens.Length - 1 && s > lens[k]) { s -= lens[k]; k++; }
            Vector2 Arc(Vector2 c, float a0) { float a = a0 - s / r; return c + r * new Vector2(MathF.Cos(a), MathF.Sin(a)); }
            return k switch
            {
                0 => new Vector2(s, hy),
                1 => Arc(new Vector2(sx, sy), 0.5f * MathF.PI),
                2 => new Vector2(hx, sy - s),
                3 => Arc(new Vector2(sx, -sy), 0f),
                4 => new Vector2(sx - s, -hy),
                5 => Arc(new Vector2(-sx, -sy), -0.5f * MathF.PI),
                6 => new Vector2(-hx, -sy + s),
                7 => Arc(new Vector2(-sx, sy), MathF.PI),
                _ => new Vector2(-sx + s, hy)
            };
        }

        // =============================================================================================================
        // Solid features
        // =============================================================================================================

        /// <summary>
        /// One joint flange: plane sealing face at <paramref name="zFace"/>, extending <paramref name="dir"/> (±1) by
        /// FlangeThickness; behind the back face a 45° frustum (inward chamfer) so the back side prints without supports.
        /// </summary>
        public static float FlangeSdf(XCrossParams p, Vector3 q, float zFace, float dir, float frustumLen)
        {
            float s = (q.Z - zFace) * dir, t = p.FlangeThicknessMm;
            float rr = FlangeOutline2(p, q.X, q.Y);
            // 45° frustum = exact inward offset of the outline: conical corners while the offset < corner radius (45 mm);
            // B (44) and C (40) stop before that; A's frustum runs to its apex inside the channel web (no flat end cap)
            float lateral = s <= t ? rr : (rr + (s - t)) / Sqrt2;
            return MathF.Max(lateral, MathF.Max(-s, s - t - frustumLen));
        }

        /// <summary>All four flanges (B top/bottom, A, C).</summary>
        public static float FlangesSdf(XCrossParams p, Vector3 q)
        {
            float hc = p.HalfCoreMm;
            if (q.Z < hc && MathF.Abs(MathF.Abs(q.Z) - hc) > p.FlangeThicknessMm + FrustumLengthBMm + 2f) return 1e3f;
            float bTop = FlangeSdf(p, q, hc, -1f, FrustumLengthBMm);
            float bBot = FlangeSdf(p, q, -hc, +1f, FrustumLengthBMm);
            float a = FlangeSdf(p, q, hc, +1f, FrustumLengthAMm);
            float c = FlangeSdf(p, q, -hc, -1f, FrustumLengthCMm);
            return MathF.Min(MathF.Min(bTop, bBot), MathF.Min(a, c));
        }

        /// <summary>2 × 120 × 120 mm fan plates (8 mm) at x = ±62, top face = z_top.</summary>
        public static float FanPlatesSdf(XCrossParams p, Vector3 q)
        {
            float zt = p.ZTopMm, h = 0.5f * p.FanFrameSizeMm, x0 = p.PortAxisOffsetXMm;
            float slab = MathF.Max(zt - p.FanPlateThicknessMm - q.Z, q.Z - zt);
            float l = XMath.RoundedBox(q.X + x0, q.Y, h, h, 4f), r = XMath.RoundedBox(q.X - x0, q.Y, h, h, 4f);
            return MathF.Max(MathF.Min(l, r), slab);
        }

        /// <summary>2 × DN100 spigots (OD 99.0, 45 mm, 2 × 45° lead-in chamfer at the end) at x = ±62.</summary>
        public static float SpigotsSdf(XCrossParams p, Vector3 q)
        {
            float zb = -p.ZBotMm, zs = -p.HalfCoreMm - (p.FootHeightMm - p.PipeSpigotLengthMm);
            if (q.Z > zs + 10f) return MathF.Max(1f, q.Z - zs - 6f);
            float rOut = 0.5f * p.PipeOuterDiameterMm;
            float best = float.MaxValue;
            foreach (float sx in new[] { -1f, 1f })
            {
                float r = MathF.Sqrt(XMath.Sq(q.X - sx * p.PortAxisOffsetXMm) + q.Y * q.Y);
                float radial = (r - rOut + 2f - (q.Z - zb)) / Sqrt2; // 45° chamfer cone (2 mm at the end face)
                float cyl = MathF.Max(r - rOut, radial);
                best = MathF.Min(best, MathF.Max(cyl, MathF.Max(zb - q.Z, q.Z - (zs + 6f))));
            }
            return best;
        }

        /// <summary>Integral centring pins on B's top face (Ø5 × 4 with 0.5 mm chamfer).</summary>
        public static float PinsSolidSdf(XCrossParams p, Vector3 q)
        {
            float hc = p.HalfCoreMm;
            if (q.Z < hc - 2f || q.Z > hc + PinHeightMm + 1f) return 1e3f;
            float best = float.MaxValue;
            foreach (Vector2 c in GetPinPositions(p))
            {
                float r = MathF.Sqrt(XMath.Sq(q.X - c.X) + XMath.Sq(q.Y - c.Y));
                float rad = r - 0.5f * PinDiameterMm;
                float cham = (r - 0.5f * PinDiameterMm + PinChamferMm + (q.Z - hc - PinHeightMm)) / Sqrt2;
                best = MathF.Min(best, MathF.Max(MathF.Max(rad, cham), MathF.Max(hc - 1f - q.Z, q.Z - hc - PinHeightMm)));
            }
            return best;
        }

        /// <summary>Functional solid without any hull style: duct skins (OuterWall), flanges + frusta, fan plates, spigots.</summary>
        public static float FunctionalSolidSdf(XCrossParams p, Vector3 q)
        {
            float tubes = MathF.Min(XCrossDucts.HotTubeSdf(p, q), XCrossDucts.ColdTubeSdf(p, q));
            return FunctionalSolidSdf(p, q, tubes);
        }

        public static float FunctionalSolidSdf(XCrossParams p, Vector3 q, float tubeMin)
        {
            float skin = MathF.Max(tubeMin - p.OuterWallMm, XCrossDucts.EndCut(p, q.Z));
            // Straight DN100 spigot zone: the seal bead (PipeBead) narrows the bore only. Its 45° ramp inflates the
            // gradient-normalised skin offset (2.4 → ~3.4 mm), so the skin is clipped to the nominal OD cylinder there.
            float zStraight = -p.HalfCoreMm - (p.FootHeightMm - p.PipeSpigotLengthMm);
            if (q.Z < zStraight + 0.5f)
            {
                float rOut = 0.5f * p.PipeOuterDiameterMm;
                float cyl = MathF.Min(MathF.Sqrt(XMath.Sq(q.X - p.PortAxisOffsetXMm) + q.Y * q.Y), MathF.Sqrt(XMath.Sq(q.X + p.PortAxisOffsetXMm) + q.Y * q.Y)) - rOut;
                skin = MathF.Max(skin, cyl);
            }
            float f = MathF.Min(skin, FlangesSdf(p, q));
            if (q.Z > p.ZTopMm - p.FanPlateThicknessMm - 2f) f = MathF.Min(f, FanPlatesSdf(p, q));
            if (q.Z < -p.HalfCoreMm - 10f) f = MathF.Min(f, SpigotsSdf(p, q));
            return f;
        }

        // =============================================================================================================
        // Keep-out
        // =============================================================================================================

        /// <summary>
        /// &lt; 0 in every bore, hex pocket, washer seat, tool access, O-ring groove, vent gap (incl. its ±y exits), pin hole,
        /// fan sealing-face clearance, cable notch, flow arrow, spigot seal groove and joint-plane free zone. Subtracted from
        /// the full solid after the hull, so no <c>IHullStyle</c> can cover any of them. Features are clipped to stay
        /// ≥ OuterWall away from the duct zones (never breaches a channel).
        /// </summary>
        public static float KeepOutSubtractionSdf(Vector3 q, XCrossParams prm)
        {
            float tubes = MathF.Min(XCrossDucts.HotTubeSdf(prm, q), XCrossDucts.ColdTubeSdf(prm, q));
            return KeepOutSubtractionSdf(q, prm, tubes);
        }

        public static float KeepOutSubtractionSdf(Vector3 q, XCrossParams prm, float tubeMin)
        {
            float k = KeepOutRaw(q, prm);
            return MathF.Max(k, prm.OuterWallMm + 0.05f - tubeMin);
        }

        /// <summary>Unclipped keep-out union.</summary>
        public static float KeepOutRaw(Vector3 q, XCrossParams p)
        {
            float hc = p.HalfCoreMm, t = p.FlangeThicknessMm;
            float k = 1e3f;
            float az = MathF.Abs(q.Z);
            float jointReach = t + ToolAccessLengthMm + 0.5f * ToolAccessDiameterMm + 2f;
            if (MathF.Abs(az - hc) <= jointReach)
            {
                float zs = q.Z >= 0f ? 1f : -1f, zf = zs * hc;
                k = MathF.Min(k, JointKeepOut(p, q, zf, zs));
            }
            if (q.Z >= p.ZTopMm - p.FanPlateThicknessMm - ToolAccessLengthMm - 8f) k = MathF.Min(k, FanKeepOut(p, q));
            if (q.Z <= -p.ZBotMm + XCrossDucts.PipeGrooveFromEndMm + 6f) k = MathF.Min(k, SpigotGrooveKeepOut(p, q));
            return k;
        }

        private static float JointKeepOut(XCrossParams p, Vector3 q, float zf, float zs)
        {
            float t = p.FlangeThicknessMm, k = 1e3f;
            float dzB = (zf - q.Z) * zs; // depth into B from the joint face (> 0 inside B)

            // through holes + B washer seat/tool access + A/C hex pocket/tool access
            float rHole = 0.5f * BoltHoleDiameterMm, rSeat = 0.5f * WasherSeatDiameterMm, rTool = 0.5f * ToolAccessDiameterMm;
            foreach (JointBolt b in GetJointBoltPositions(p))
            {
                float dx = q.X - b.Xy.X, dy = q.Y - b.Xy.Y;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                if (r > ToolAccessLengthMm + 10f) continue;
                float hole = MathF.Max(r - rHole, MathF.Abs(dzB) - (t + ToolAccessLengthMm));
                // straight outward slot (same width as the tool path) from the bolt to the flange edge behind the back
                // face: the access is then bounded by plane walls that meet the 45° frustum in 45° lines (no hanging horns)
                Vector2 nrm = OutlineNormal(p, b.Xy);
                float u = dx * nrm.X + dy * nrm.Y, v = MathF.Abs(-dx * nrm.Y + dy * nrm.X);
                float rs = u > 0f ? v : r; // beyond the bolt centre (outward) the cross-section becomes a slot of half-width rc
                float seat = MathF.Min(ToolPath(r, rSeat, dzB - t, ToolAccessLengthMm), ToolPath(rs, rSeat, dzB - t, ToolAccessLengthMm));
                float hex = MathF.Max(XMath.Hexagon(dx, dy, 0.5f * HexPocketSwMm), MathF.Max(-dzB - t, (t - HexPocketDepthMm) - (-dzB)));
                float tool = MathF.Min(ToolPath(r, rTool, -dzB - t, NutAccessLengthMm), ToolPath(rs, rTool, -dzB - t, NutAccessLengthMm));
                k = MathF.Min(k, MathF.Min(MathF.Min(hole, seat), MathF.Min(hex, tool)));
            }

            // O-ring grooves (B faces only, contour-following, 4.2 × 2.3)
            (float dH, float dC) = JointChannelDistance2(p, q.X, q.Y, zs);
            float slabG = MathF.Max(dzB - GrooveDepthMm, -dzB); // B only (ends exactly at the joint face)
            float grooves = MathF.Min(MathF.Abs(dH - GrooveCentreOffsetMm), MathF.Abs(dC - GrooveCentreOffsetMm)) - 0.5f * GrooveWidthMm;
            k = MathF.Min(k, MathF.Max(grooves, slabG));

            // vent gap on x = 0 (B faces), bypassing every bolt eye on x = 0, open at ±y
            float slabV = MathF.Max(dzB - VentDepthMm, -dzB);
            k = MathF.Min(k, MathF.Max(VentGap2(p, q.X, q.Y), slabV));

            // pin holes: top joint → A only (pins on B); bottom joint → B and C (loose dowel)
            foreach (Vector2 c in GetPinPositions(p))
            {
                float r = MathF.Sqrt(XMath.Sq(q.X - c.X) + XMath.Sq(q.Y - c.Y)) - 0.5f * PinHoleDiameterMm;
                float zr = zs > 0f ? MathF.Max(-dzB - PinHoleDepthMm, dzB - 0.05f) : MathF.Abs(dzB) - PinHoleDepthMm;
                k = MathF.Min(k, MathF.Max(r, zr));
            }

            // joint-plane free zone outside the flange outline (keeps hull skins of adjacent parts apart)
            k = MathF.Min(k, MathF.Max(MathF.Abs(dzB) - 0.5f, -FlangeOutline2(p, q.X, q.Y)));
            return k;
        }

        /// <summary>Outward unit normal of the flange outline at <paramref name="xy"/> (finite differences).</summary>
        public static Vector2 OutlineNormal(XCrossParams p, Vector2 xy)
        {
            const float h = 0.05f;
            var g = new Vector2(FlangeOutline2(p, xy.X + h, xy.Y) - FlangeOutline2(p, xy.X - h, xy.Y),
                FlangeOutline2(p, xy.X, xy.Y + h) - FlangeOutline2(p, xy.X, xy.Y - h));
            float l = g.Length();
            return l > 1e-9f ? g / l : Vector2.UnitY;
        }

        /// <summary>Tool path: cylinder radius rc from s = 0 to s = len (s = distance behind a back face), closed by a 45° cone.</summary>
        private static float ToolPath(float r, float rc, float s, float len)
            => MathF.Max(MathF.Max(r - rc, -s), (s - len - rc + r) / Sqrt2);

        /// <summary>2D vent gap (x = 0 line, 2.2 wide) with semicircular bypasses (r = 6.3 ± 1.1, +x side) around bolt eyes on x = 0.</summary>
        public static float VentGap2(XCrossParams p, float x, float y)
        {
            float hw = 0.5f * VentWidthMm;
            float yLim = p.FlangeHalfYMm + 10f;
            float line = MathF.Max(MathF.Abs(x) - hw, MathF.Abs(y) - yLim);
            float arcs = 1e3f, near = 1e3f;
            foreach (JointBolt b in GetJointBoltPositions(p))
            {
                if (MathF.Abs(b.Xy.X) > 1e-3f) continue;
                float r = MathF.Sqrt(x * x + XMath.Sq(y - b.Xy.Y));
                near = MathF.Min(near, r);
                arcs = MathF.Min(arcs, MathF.Max(MathF.Abs(r - VentBypassRadiusMm) - hw, -x));
            }
            line = MathF.Max(line, (VentBypassRadiusMm + hw) - near);
            return MathF.Min(line, arcs);
        }

        private static float FanKeepOut(XCrossParams p, Vector3 q)
        {
            float zt = p.ZTopMm, tp = p.FanPlateThicknessMm, k = 1e3f;
            float rHole = 0.5f * BoltHoleDiameterMm, rTool = 0.5f * ToolAccessDiameterMm;
            float sBelow = (zt - tp) - q.Z; // depth below the plate underside
            foreach (Vector2 c in GetFanBoltPositions(p))
            {
                float dx = q.X - c.X, dy = q.Y - c.Y;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                if (r > 20f) continue;
                float hole = MathF.Max(r - rHole, MathF.Max(q.Z - zt - 1f, sBelow - ToolAccessLengthMm));
                float hex = MathF.Max(XMath.Hexagon(dx, dy, 0.5f * HexPocketSwMm), MathF.Max(sBelow - 0.5f, -sBelow - HexPocketDepthMm));
                float tool = ToolPath(r, rTool, sBelow, ToolAccessLengthMm);
                k = MathF.Min(k, MathF.Min(hole, MathF.Min(hex, tool)));
            }
            float h = 0.5f * p.FanFrameSizeMm, x0 = p.PortAxisOffsetXMm;
            // sealing-face clearance above the plates
            float above = MathF.Max(XMath.Box(q.X, q.Y, x0 + h + 6f, h + 6f), MathF.Max(zt - q.Z, q.Z - zt - 30f));
            k = MathF.Min(k, above);
            foreach (float sx in new[] { -1f, 1f })
            {
                // cable notch at the outer edge (6 × 4, through the plate), at y = +40 where the plate rim is widest
                float nx = sx * (x0 + h) - sx * 0.5f * FanCableNotchDepthMm;
                float notch = MathF.Max(XMath.Box(q.X - nx - sx * 1f, q.Y - FanCableNotchYMm, 0.5f * FanCableNotchDepthMm + 1f, 0.5f * FanCableNotchWidthMm),
                    MathF.Max(zt - tp - 1f - q.Z, q.Z - zt - 1f));
                // flow arrow (0.8 mm engraved): left −62 → +y (outlet), right +62 → −y (into the duct)
                float ax = q.X - sx * (x0 + 44f), ay = (q.Y + 46f) * (sx < 0f ? 1f : -1f);
                float arrow = MathF.Max(Arrow2(ax, ay), MathF.Max(zt - ArrowDepthMm - q.Z, q.Z - zt - 1f));
                k = MathF.Min(k, MathF.Min(notch, arrow));
            }
            return k;
        }

        /// <summary>Arrow along +ly (length 10 mm, shaft 1.2 mm, head 5 mm wide).</summary>
        public static float Arrow2(float lx, float ly)
        {
            float shaft = XMath.Box(lx, ly + 1.5f, 0.6f, 3.5f);
            float head = MathF.Max(-(ly - 1f), (4f * MathF.Abs(lx) + 2.5f * (ly - 5f)) / 4.717f);
            return MathF.Min(shaft, head);
        }

        private static float SpigotGrooveKeepOut(XCrossParams p, Vector3 q)
        {
            float zg = -p.ZBotMm + XCrossDucts.PipeGrooveFromEndMm, rOut = 0.5f * p.PipeOuterDiameterMm;
            float best = 1e3f;
            foreach (float sx in new[] { -1f, 1f })
            {
                float r = MathF.Sqrt(XMath.Sq(q.X - sx * p.PortAxisOffsetXMm) + q.Y * q.Y);
                // 4.2 wide at the OD, 2.0 deep; the flank towards the spigot end is 45° (it is a ceiling when C prints flipped)
                float hw = 0.5f * XCrossDucts.PipeGrooveWidthMm, depth = XCrossDucts.PipeGrooveDepthMm;
                float floorR = rOut - depth + MathF.Max(0f, (zg - hw + depth) - q.Z);
                best = MathF.Min(best, MathF.Max(MathF.Max((floorR - r) * 0.70710678f, r - rOut - 3f),
                    MathF.Abs(q.Z - zg) - hw));
            }
            return best;
        }

        // =============================================================================================================
        // BOM + hand calculation
        // =============================================================================================================

        /// <summary>Samples the joint channel contour (hot: zSign side) offset outward by <paramref name="offset"/>.</summary>
        public static IEnumerable<Vector2> SampleContour(XCrossParams p, float offset, int count, float channelSide)
        {
            float a = 0.5f * p.JointWidthMm, b = 0.5f * p.DepthEndMm, n = p.SuperellipseN, cx = channelSide * p.JointCentreXMm;
            for (int i = 0; i < count; i++)
            {
                float th = 2f * MathF.PI * i / count;
                float c = MathF.Cos(th), s = MathF.Sin(th);
                float x = a * MathF.Sign(c) * MathF.Pow(MathF.Abs(c), 2f / n), y = b * MathF.Sign(s) * MathF.Pow(MathF.Abs(s), 2f / n);
                // outward normal ∝ ∇(|x/a|ⁿ + |y/b|ⁿ)
                float nx = MathF.Sign(x) * MathF.Pow(MathF.Abs(x / a), n - 1f) / a, ny = MathF.Sign(y) * MathF.Pow(MathF.Abs(y / b), n - 1f) / b;
                float nl = MathF.Sqrt(nx * nx + ny * ny);
                if (nl > 1e-9f) { nx /= nl; ny /= nl; }
                yield return new Vector2(cx + x + offset * nx, y + offset * ny);
            }
        }

        public static float ContourLength(IEnumerable<Vector2> pts)
        {
            Vector2[] a = pts.ToArray();
            float len = 0f;
            for (int i = 0; i < a.Length; i++) len += Vector2.Distance(a[i], a[(i + 1) % a.Length]);
            return len;
        }

        /// <summary>O-ring groove fill (cord area / groove area) for a width/depth deviation of <paramref name="tol"/> (negative = smaller groove).</summary>
        public static float GrooveFill(float tol) => MathF.PI * 0.25f * CordDiameterMm * CordDiameterMm / ((GrooveWidthMm + tol) * (GrooveDepthMm + tol));

        /// <summary>
        /// Smallest keel depth in [<paramref name="lo"/>, <paramref name="hi"/>] (step <paramref name="step"/>) whose centre bridge meets
        /// SF ≥ 3 and δ ≤ allowed; NaN if none in the range does.
        /// </summary>
        public static float MinKeelDepthForDeflection(XCrossParams p, float lo, float hi, float step = 0.5f)
        {
            for (float d = lo; d <= hi + 1e-3f; d += step)
            {
                JointMechanics m = ComputePartsAndMechanics(p with { KeelDepthMm = d }).Mechanics;
                if (m.DeflectionOk && m.SfBridge >= 3f) return d;
            }
            return float.NaN;
        }

        public static PartsAndMechanics ComputePartsAndMechanics(XCrossParams p)
        {
            IReadOnlyList<JointBolt> bolts = GetJointBoltPositions(p);
            int perJoint = bolts.Count;
            int jointBolts = 2 * perJoint, fanBolts = GetFanBoltPositions(p).Count;
            float ringHot = ContourLength(SampleContour(p, GrooveCentreOffsetMm, 2048, +1f));
            float ringCold = ContourLength(SampleContour(p, GrooveCentreOffsetMm, 2048, -1f));
            var rings = new List<float> { ringHot, ringCold, ringHot, ringCold };
            float dn = MathF.PI * (p.PipeOuterDiameterMm - 2f * XCrossDucts.PipeGrooveDepthMm + CordDiameterMm);
            float total = rings.Sum() + 2f * dn;

            // ---- mechanics ----
            float sealPerJoint = CordLineLoadNPerMm * (ringHot + ringCold);
            float perBolt = sealPerJoint / perJoint;
            float preload = MathF.Max(2f * perBolt, 150f);
            float torque = 0.2f * preload * 4e-3f;
            float aw = 0.25f * MathF.PI * (WasherOdMm * WasherOdMm - WasherIdMm * WasherIdMm);
            float pw = preload / aw;
            float sfW = PetgYieldMPa / pw;
            Vector2[] per = bolts.Select(b => b.Xy).ToArray(); // all bolts lie on the perimeter path (in order)
            float maxPer = 0f;
            for (int i = 0; i < per.Length; i++) maxPer = MathF.Max(maxPer, Vector2.Distance(per[i], per[(i + 1) % per.Length]));
            float[] cy = bolts.Where(b => MathF.Abs(b.Xy.X) < 1e-3f).Select(b => b.Xy.Y).OrderBy(v => v).ToArray();
            float maxCen = 0f;
            for (int i = 1; i < cy.Length; i++) maxCen = MathF.Max(maxCen, cy[i] - cy[i - 1]);
            // fixed-fixed flange strip between two bolts (rim 20 mm × t), uniform cord line load
            float rim = 20f, t = p.FlangeThicknessMm, L = maxPer;
            float m = CordLineLoadNPerMm * L * L / 12f;
            float wSec = rim * t * t / 6f, iSec = rim * t * t * t / 12f;
            float sigma = m / wSec;
            float sfB = PetgYieldMPa / sigma;
            float defl = CordLineLoadNPerMm * MathF.Pow(L, 4f) / (384f * PetgModulusMPa * iSec);
            float allowed = 0.1f * 0.23f * CordDiameterMm; // ≤ 10 % of the 0.69 mm squeeze
            float sBolt = preload / BoltStressAreaMm2;
            float sfBolt = BoltYieldMPa / sBolt;
            // ---- centre bridge: free span between the end bolts (0, ±y), both O-ring cords on it (2 × q).
            // Part B section at x = 0: bridge width minus grooves/vent in the top 2.3 mm, full bridge width down to
            // KeelDepth − bridge/2, then the 45° keel V to the apex (fixed-fixed beam, the A/C side is a deep rib).
            float span = maxCen, qb = 2f * CordLineLoadNPerMm, hKeel = p.KeelDepthMm, bw = p.CenterBridgeMm;
            float cut = 2f * GrooveWidthMm + VentWidthMm;
            double area = 0, mom = 0;
            const int ns = 2000;
            float dd = hKeel / ns;
            var widths = new float[ns];
            for (int i = 0; i < ns; i++)
            {
                float dep = (i + 0.5f) * dd;
                float wv = MathF.Min(bw, 2f * (hKeel - dep));
                if (dep < GrooveDepthMm) wv = MathF.Max(0f, wv - cut);
                widths[i] = wv;
                area += wv * dd; mom += wv * dd * dep;
            }
            float yBar = (float)(mom / area);
            double inertia = 0;
            for (int i = 0; i < ns; i++)
            {
                float dep = (i + 0.5f) * dd;
                inertia += widths[i] * dd * (dep - yBar) * (dep - yBar) + widths[i] * dd * dd * dd / 12.0;
            }
            float iB = (float)inertia;
            float mB = qb * span * span / 12f;
            float sigB = mB * MathF.Max(yBar, hKeel - yBar) / iB;
            float sfBridge = PetgYieldMPa / sigB;
            float deflB = qb * MathF.Pow(span, 4f) / (384f * PetgModulusMPa * iB);
            // A/C: the web between the two channels spans the whole part height (≥ 9 mm wide × head/foot height)
            float webAc = MathF.Max(1f, 2f * (p.PortAxisOffsetXMm - 0.5f * p.FanClearDiameterMm)); // narrowest web (at the fans)
            float hAc = MathF.Min(p.HeadHeightMm, p.FootHeightMm) - p.FlangeThicknessMm;
            float iAc = webAc * hAc * hAc * hAc / 12f;

            float sf = MathF.Min(MathF.Min(sfW, sfB), MathF.Min(sfBolt, sfBridge));
            var mech = new JointMechanics(CordLineLoadNPerMm, sealPerJoint, perJoint, perBolt, preload, torque, pw, sfW, maxPer, maxCen,
                sigma, sfB, defl, allowed, sBolt, sfBolt, span, qb, hKeel, iB, sigB, sfBridge, deflB, iAc, sf);

            int washers = jointBolts + fanBolts, nuts = jointBolts + fanBolts;
            var bom = new List<BomLine>
            {
                new("Socket head cap screw M4×25", "DIN 912 / ISO 4762, 8.8 A2", jointBolts, $"joint flanges ({perJoint} per joint, head on part B)"),
                new("Socket head cap screw M4×40", "DIN 912 / ISO 4762, 8.8 A2", fanBolts, "2 × 120 mm PC fans, 105 × 105 pattern"),
                new("Washer M4 (4.3 × 9 × 0.8)", "DIN 125-A", washers, "under every head"),
                new("Hex nut M4 (SW 7)", "DIN 934 / ISO 4032", nuts, "in SW 7.3 hex pockets"),
                new("Dowel pin Ø5 × 8", "ISO 2338 m6", 2, "bottom joint B/C (holes Ø5.3 × 4.5 in both)"),
                new("O-ring cord Ø3.0 silicone/EPDM", "70 Shore A", 1, $"total {total:F0} mm: 4 joint rings ({string.Join(" / ", rings.Select(r => r.ToString("F0")))} mm) + 2 DN100 rings ({dn:F0} mm), cut + vulcanise/glue"),
                new("PC fan 120 mm", "120 × 120 × 25", 2, "warm inlet top right (+62), cold outlet top left (−62)"),
                new("Pipe DN100", "EN 1506 Ø99", 2, "push-fit over spigots")
            };
            return new PartsAndMechanics(bom, jointBolts, fanBolts, "M4×25 DIN 912", "M4×40 DIN 912", rings, dn, total,
                GrooveFill(0f), GrooveFill(-FdmToleranceMm), 0.23f, mech);
        }
    }
}
