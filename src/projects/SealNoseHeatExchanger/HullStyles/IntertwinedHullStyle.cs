using System;
using System.Numerics;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger.HullStyles
{
    /// <summary>
    /// Organic "intertwined strands" skin: smooth union of both duct skins (d − wall) with a tight radius (8 mm) at the crossing
    /// for a clear fold (crease), widening to 18 mm towards the flanges, a subtle muscle swell along the core and fine
    /// flow-parallel grooves.
    /// </summary>
    public sealed class IntertwinedHullStyle : IHullStyle
    {
        private readonly HullStyleConfig _c;

        public IntertwinedHullStyle(HullStyleConfig? config = null) => _c = config ?? HullStyleConfig.Default;

        public string Name => "intertwined";

        public float EvaluateAddedOuterSdf(Vector3 p, in HullContext ctx)
        {
            XCrossParams prm = ctx.Params;
            float hc = prm.HalfCoreMm, az = MathF.Abs(p.Z);
            float wH = ctx.HotDuctD - prm.OuterWallMm, wC = ctx.ColdDuctD - prm.OuterWallMm;
            float zf = prm.FlatStartAbsZMm;
            if (_c.StrandReliefMm > 0f && az < zf)
            {
                // strand relief (purely outer): the hot skin is shifted towards +y, the cold skin towards −y (cos² fade to the
                // flat zone) → the two crossed strands visibly stand off each other. The shifted skin is a rigid translate of
                // the (self-supporting) duct skin and is only ever ADDED to the solid → fluids / keep-outs are untouched.
                float r = _c.StrandReliefMm * XMath.Sq(MathF.Cos(0.5f * MathF.PI * az / zf));
                wH = MathF.Min(wH, ctx.HotDuctSdf(p - new Vector3(0f, r, 0f)) - prm.OuterWallMm);
                wC = MathF.Min(wC, ctx.ColdDuctSdf(p + new Vector3(0f, r, 0f)) - prm.OuterWallMm);
            }
            float tk = XMath.SmoothStep((az - 0.3f * hc) / (0.7f * hc));
            float k = XMath.Lerp(_c.BlendRadiusMm, _c.FlangeBlendRadiusMm, tk);
            float hard = MathF.Min(wH, wC);
            float s = XMath.SmoothMin(wH, wC, k);
            if (az < hc)
            {
                // fold at the crossing: removes up to CreaseDepth of the blend cushion, never deeper than the plain union of the
                // two strands → the seam stays a concave fillet whose normals lie between the strand normals (no extra overhang)
                float zc = p.Z / (0.45f * hc);
                float crease = MathF.Min(_c.CreaseDepthMm * MathF.Exp(-zc * zc), hard - s);
                float swell = _c.MuscleSwellMm * XMath.Sq(MathF.Sin(MathF.PI * (p.Z + hc) / (2f * hc)));
                float fade = 1f - XMath.SmoothStep((az - (hc - 25f)) / 15f);
                float grooves = _c.GroovePeriodMm > 0f ? _c.GrooveAmplitudeMm * MathF.Sin(2f * MathF.PI * p.Y / _c.GroovePeriodMm) * fade : 0f;
                s += crease - swell + grooves;
            }
            return s;
        }
    }
}
