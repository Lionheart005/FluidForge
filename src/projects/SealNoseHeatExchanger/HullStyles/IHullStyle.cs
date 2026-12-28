using System;
using System.Numerics;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger.HullStyles
{
    /// <summary>
    /// Per-sample context handed to a hull style: the parameters, the duct-zone distances at the sample (hot / cold, &lt; 0 in
    /// the duct zone), the duct SDF delegates (for styles that need neighbourhood probes) and the functional solid value
    /// (skins + flanges + plates + spigots, no hull) at the sample.
    /// </summary>
    public readonly struct HullContext
    {
        public HullContext(XCrossParams @params, float hotDuctD, float coldDuctD, Func<Vector3, float> hotDuctSdf, Func<Vector3, float> coldDuctSdf, float functionalOuterSdf)
        {
            Params = @params;
            HotDuctD = hotDuctD;
            ColdDuctD = coldDuctD;
            HotDuctSdf = hotDuctSdf;
            ColdDuctSdf = coldDuctSdf;
            FunctionalOuterSdf = functionalOuterSdf;
        }

        public XCrossParams Params { get; }
        public float HotDuctD { get; }
        public float ColdDuctD { get; }
        public Func<Vector3, float> HotDuctSdf { get; }
        public Func<Vector3, float> ColdDuctSdf { get; }
        public float FunctionalOuterSdf { get; }
    }

    /// <summary>
    /// Exchangeable outer skin. Returns the SDF (&lt; 0 inside) of the desired outer hull. The assembly only ever ADDS it to
    /// the functional solid (union) and then strictly subtracts hot, cold and the keep-out SDF, so a style can never change a
    /// fluid, close a port or cover a bore / pocket / groove / vent. Implementations must be pure (thread-safe).
    /// </summary>
    public interface IHullStyle
    {
        string Name { get; }
        float EvaluateAddedOuterSdf(Vector3 p, in HullContext ctx);
    }
}
