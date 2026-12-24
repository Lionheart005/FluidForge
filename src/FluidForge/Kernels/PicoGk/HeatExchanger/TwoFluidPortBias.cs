using System;
using System.Collections.Generic;
using System.Numerics;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // O3: ports grow out of the field. No fixed manifold shape — near a port the field is only pulled softly towards the
    // port's fluid; whether roots, funnels, slots or sponges emerge is decided by the base field and the parameters.

    /// <summary>Profile of a port bias over the normalised boundary distance <c>t ∈ [0, 1]</c>.</summary>
    public enum PortFalloffKind { Linear, Smoothstep, Gaussian }

    /// <summary>
    /// Optimisable port bias parameters. <paramref name="RangeMm"/>: reach from the boundary into the domain;
    /// <paramref name="Strength"/>: peak |Δφ| at the port — in units of φ for
    /// <see cref="TwoFluidPortBias.Apply"/>, in <b>mm</b> for <see cref="TwoFluidPortBias.ApplyNormalized"/> (or when
    /// <paramref name="NormalizeBaseField"/> is set); <paramref name="Falloff"/>: profile;
    /// <paramref name="MinBoundaryDistanceMm"/>: plateau depth with full strength before the falloff starts;
    /// <paramref name="EdgeBlendMm"/>: half width of the soft transition at the port region rim
    /// (0 = auto: <c>max(1, 0.25·RangeMm)</c>); <paramref name="NormalizeBaseField"/>: divide the base field by
    /// <c>sqrt(|∇φ|² + 0.05²)</c> once (<see cref="TwoFluidOperators.NormalizeDistance"/>, tanh-saturated at ±8 mm) first,
    /// so φ and Strength are approximate distances in mm and the result is marked as normalised (evaluated by
    /// <see cref="TwoFluidPortBias.Apply"/>; <see cref="TwoFluidPortBias.ApplyPerPort"/> takes an explicit flag).
    /// </summary>
    public sealed record TwoFluidPortBiasOptions(
        float RangeMm = 8f,
        float Strength = 2.0f,
        PortFalloffKind Falloff = PortFalloffKind.Smoothstep,
        float MinBoundaryDistanceMm = 0f,
        float EdgeBlendMm = 0f,
        bool NormalizeBaseField = false)
    {
        public float EffectiveEdgeBlendMm => EdgeBlendMm > 0f ? EdgeBlendMm : MathF.Max(1f, 0.25f * RangeMm);

        public void Validate()
        {
            if (!(RangeMm > 0f) || !float.IsFinite(RangeMm)) throw new ArgumentException("RangeMm must be finite and > 0.");
            if (!(Strength >= 0f) || !float.IsFinite(Strength)) throw new ArgumentException("Strength must be finite and >= 0.");
            if (!Enum.IsDefined(Falloff)) throw new ArgumentException($"Invalid PortFalloffKind {(int)Falloff}.");
            if (!(MinBoundaryDistanceMm >= 0f) || !float.IsFinite(MinBoundaryDistanceMm)) throw new ArgumentException("MinBoundaryDistanceMm must be finite and >= 0.");
            if (!(EdgeBlendMm >= 0f) || !float.IsFinite(EdgeBlendMm)) throw new ArgumentException("EdgeBlendMm must be finite and >= 0.");
        }
    }

    /// <summary>
    /// Soft port bias built on <see cref="BiasField"/>: <c>φ'(p) = φ(p) + Σ_i s_i · Strength_i · F_i(d) · R_i · N_i</c> with
    /// <c>s_i = +1</c> for "hot" and <c>−1</c> for "cold". <c>d = |domainSdf(p)|</c>; <c>F</c> = falloff over
    /// <c>(d − MinBoundaryDistanceMm) / RangeMm</c>; <c>R</c> = soft region weight
    /// <c>smoothstep(e, −e, regionSignedDistance)</c> at p or its boundary projection (binary for custom regions);
    /// <c>N = smoothstep(0.35, 0.65, dot(boundaryNormal, outward))</c>. All weights are continuous, so the bias has no
    /// jump at the port rim. Overlapping hot and cold influences are summed with equal rank and cancel cleanly.
    /// <para>Narrow feeds can be flowed through much faster than the core; the narrowest free cross-section per fluid is
    /// reported as a measurement by <c>TwoFluidShapeDescriptor</c> (O5, <c>MinCrossSectionMm2</c>) — not a gate here.</para>
    /// Thread-safe as long as <c>baseField</c>, the port regions and <c>domainSdf</c> are.
    /// </summary>
    public static class TwoFluidPortBias
    {
        public const float FacingLow = 0.35f, FacingHigh = 0.65f;
        private const float ProbeStepMm = 0.1f;
        private const float NormalizeProbeStepMm = 0.25f, NormalizeMinGradient = 0.05f;
        // smooth tanh saturation of the normalised base field: 8·tanh(0.6/8) = 0.5989 mm (< 0.2 % at typical half walls),
        // and |d| ≤ 8 mm in channel centres (no plateau spikes for the port bias to fight against)
        private const float NormalizeSaturationMm = 8f;

        /// <summary>Same <paramref name="options"/> for every port; Strength in units of φ unless <c>options.NormalizeBaseField</c>.</summary>
        public static ITwoFluidField Apply(ITwoFluidField baseField, IReadOnlyList<TwoFluidPort> ports, Func<Vector3, float> domainSdf, TwoFluidPortBiasOptions options)
        {
            ArgumentNullException.ThrowIfNull(ports);
            ArgumentNullException.ThrowIfNull(options);
            var list = new List<(TwoFluidPort, TwoFluidPortBiasOptions)>(ports.Count);
            foreach (TwoFluidPort port in ports) list.Add((port, options));
            return ApplyPerPort(baseField, list, domainSdf, options.NormalizeBaseField);
        }

        /// <summary>
        /// Like <see cref="Apply"/>, but the base field is gradient-normalised first, so <c>Strength</c> acts directly
        /// in <b>mm</b> (approximate shift of the separator) independent of the base field's slope.
        /// </summary>
        public static ITwoFluidField ApplyNormalized(ITwoFluidField baseField, IReadOnlyList<TwoFluidPort> ports, Func<Vector3, float> domainSdf, TwoFluidPortBiasOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return Apply(baseField, ports, domainSdf, options with { NormalizeBaseField = true });
        }

        /// <summary>
        /// Individually optimisable range / strength / falloff / edge per port. <paramref name="normalizeBaseField"/> applies
        /// to the shared base field (the per-port <c>NormalizeBaseField</c> flag is ignored here).
        /// </summary>
        public static ITwoFluidField ApplyPerPort(ITwoFluidField baseField, IReadOnlyList<(TwoFluidPort Port, TwoFluidPortBiasOptions Options)> ports, Func<Vector3, float> domainSdf, bool normalizeBaseField = false)
        {
            ArgumentNullException.ThrowIfNull(baseField);
            ArgumentNullException.ThrowIfNull(ports);
            ArgumentNullException.ThrowIfNull(domainSdf);
            var entries = new Entry[ports.Count];
            for (int i = 0; i < ports.Count; i++)
            {
                (TwoFluidPort port, TwoFluidPortBiasOptions opt) = ports[i];
                if (port == null) throw new ArgumentException("Ports must not contain null.", nameof(ports));
                if (opt == null) throw new ArgumentException("Port options must not be null.", nameof(ports));
                opt.Validate();
                float sign = port.Fluid switch
                {
                    TwoFluidPort.Hot => 1f,
                    TwoFluidPort.Cold => -1f,
                    _ => throw new ArgumentException($"Port fluid '{port.Fluid}' must be \"hot\" or \"cold\".", nameof(ports))
                };
                if (!(port.Outward.LengthSquared() > 1e-12f)) throw new ArgumentException("Port Outward must be non-zero.", nameof(ports));
                entries[i] = new Entry(port, opt, sign, Vector3.Normalize(port.Outward), opt.EffectiveEdgeBlendMm);
            }
            ITwoFluidField field = normalizeBaseField
                ? TwoFluidOperators.NormalizeDistance(baseField, NormalizeProbeStepMm, NormalizeMinGradient, NormalizeSaturationMm)
                : baseField;
            if (entries.Length == 0) return new BiasField(field, _ => 0f);
            return new BiasField(field, p => Offset(p, entries, domainSdf));
        }

        /// <summary>Falloff weight for the normalised distance <paramref name="t"/> (1 at t ≤ 0, 0 at t ≥ 1, continuous).</summary>
        public static float FalloffWeight(PortFalloffKind kind, float t)
        {
            if (!(t > 0f)) return 1f;
            if (t >= 1f) return 0f;
            switch (kind)
            {
                case PortFalloffKind.Linear:
                    return 1f - t;
                case PortFalloffKind.Smoothstep:
                    return 1f - t * t * (3f - 2f * t);
                default:
                {
                    // truncated Gaussian, shifted / rescaled so it reaches exactly 0 at t = 1 (no jump)
                    const float a = 4.5f;
                    float tail = MathF.Exp(-a);
                    return (MathF.Exp(-a * t * t) - tail) / (1f - tail);
                }
            }
        }

        /// <summary>Hermite smoothstep from <paramref name="e0"/> (0) to <paramref name="e1"/> (1); e0 &gt; e1 is allowed.</summary>
        public static float Smoothstep(float e0, float e1, float x)
        {
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            if (float.IsNaN(t)) t = 0f;
            return t * t * (3f - 2f * t);
        }

        private readonly record struct Entry(TwoFluidPort Port, TwoFluidPortBiasOptions Options, float Sign, Vector3 Outward, float Edge);

        private static float Offset(Vector3 p, Entry[] entries, Func<Vector3, float> domainSdf)
        {
            float dDom = domainSdf(p);
            if (!float.IsFinite(dDom)) return 0f;
            float d = MathF.Abs(dDom);

            Vector3 normal = default, proj = default;
            bool haveNormal = false;
            float sum = 0f;
            foreach (Entry e in entries)
            {
                TwoFluidPortBiasOptions o = e.Options;
                if (d >= o.MinBoundaryDistanceMm + o.RangeMm || o.Strength == 0f) continue;
                // Lossless prefilter: |proj - p| <= d, so for a 1-Lipschitz region SDF
                // SignedDistance(proj) >= SignedDistance(p) - d. If that bound exceeds Edge, the
                // smoothstep region weight is exactly 0 — skip before the costly BoundaryNormal.
                if (e.Port.CustomRegion == null && e.Port.RegionSpec.CustomRegion == null
                    && e.Port.RegionSpec.SignedDistance(p) - d > e.Edge) continue;
                if (!haveNormal)
                {
                    normal = BoundaryNormal(p, domainSdf);
                    proj = normal == Vector3.Zero ? p : p - dDom * normal;
                    haveNormal = true;
                }
                float facing = Smoothstep(FacingLow, FacingHigh, Vector3.Dot(normal, e.Outward));
                if (facing == 0f) continue;
                float region = RegionWeight(e, p, proj);
                if (region == 0f) continue;
                float t = (d - o.MinBoundaryDistanceMm) / o.RangeMm;
                sum += e.Sign * o.Strength * FalloffWeight(o.Falloff, t) * facing * region;
            }
            return sum;
        }

        private static float RegionWeight(Entry e, Vector3 p, Vector3 proj)
        {
            TwoFluidPort port = e.Port;
            if (port.CustomRegion != null || port.RegionSpec.CustomRegion != null)
                return port.Contains(p) || port.Contains(proj) ? 1f : 0f;
            float sd = MathF.Min(port.RegionSpec.SignedDistance(p), port.RegionSpec.SignedDistance(proj));
            return Smoothstep(e.Edge, -e.Edge, sd);
        }

        private static Vector3 BoundaryNormal(Vector3 p, Func<Vector3, float> sdf)
        {
            const float h = ProbeStepMm;
            Vector3 g = new(
                sdf(p + new Vector3(h, 0, 0)) - sdf(p - new Vector3(h, 0, 0)),
                sdf(p + new Vector3(0, h, 0)) - sdf(p - new Vector3(0, h, 0)),
                sdf(p + new Vector3(0, 0, h)) - sdf(p - new Vector3(0, 0, h)));
            float len = g.Length();
            return len > 1e-6f && float.IsFinite(len) ? g / len : Vector3.Zero;
        }
    }
}
