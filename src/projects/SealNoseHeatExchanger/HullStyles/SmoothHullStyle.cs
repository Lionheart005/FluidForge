using System;
using System.Numerics;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger.HullStyles
{
    /// <summary>Plain smooth skin: both duct skins merged with one large radius (28 mm), no grooves — exchangeability proof.</summary>
    public sealed class SmoothHullStyle : IHullStyle
    {
        private readonly HullStyleConfig _c;

        public SmoothHullStyle(HullStyleConfig? config = null) => _c = config ?? HullStyleConfig.Default;

        public string Name => "smooth";

        public float EvaluateAddedOuterSdf(Vector3 p, in HullContext ctx)
        {
            float w = ctx.Params.OuterWallMm;
            float a = ctx.HotDuctD - w, b = ctx.ColdDuctD - w;
            float s = XMath.SmoothMin(a, b, _c.SmoothBlendRadiusMm);
            // self-supporting: the blend cushion is capped, so a wide radius never bridges a valley (near-horizontal
            // ceiling); beyond the cap the seam is the inflated union whose normals lie between the strand normals
            return MathF.Max(s, MathF.Min(a, b) - _c.SmoothMaxCushionMm);
        }
    }
}
