using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>
    /// One streamwise zone of a composed heat exchanger: exactly one technical or organic fin family occupies the flow
    /// coordinate range [<see cref="StartMm"/>, <see cref="EndMm"/>] (distance from the inlet face along the flow).
    /// The fin spec must use the same envelope as the composition.
    /// </summary>
    public sealed record HeatExchangerZoneSpec(float StartMm, float EndMm)
    {
        public TechnicalFinSpec? Technical { get; init; }
        public OrganicFinSpec? Organic { get; init; }

        public static HeatExchangerZoneSpec Of(float startMm, float endMm, TechnicalFinSpec spec) => new(startMm, endMm) { Technical = spec };
        public static HeatExchangerZoneSpec Of(float startMm, float endMm, OrganicFinSpec spec) => new(startMm, endMm) { Organic = spec };

        internal FinEnvelopeSpec Envelope => Technical?.Envelope ?? Organic!.Envelope;
        internal float FinHeightMm => Technical?.FinHeightMm ?? MathF.Max(Organic!.FinHeightMm, Organic.FinHeightEndMm);
        internal string Name => Technical != null ? $"Technical.{Technical.Kind}" : $"Organic.{Organic!.Kind}";
    }

    /// <summary>
    /// Composition of several fin families along the flow inside one envelope (e.g. pin-array inlet distributor →
    /// growing-lamellae core → wavy outlet). Zones are smooth-unioned with <see cref="BlendRadiusMm"/>.
    /// </summary>
    public sealed record HeatExchangerCompositionSpec(FinEnvelopeSpec Envelope, IReadOnlyList<HeatExchangerZoneSpec> Zones)
    {
        /// <summary>Smooth-min blend radius between adjacent zones (0 = hard union).</summary>
        public float BlendRadiusMm { get; init; } = 0.5f;
    }

    /// <summary>
    /// Composes technical and organic fin zones into one single-fluid heat-exchanger geometry. <see cref="Analyze"/> is pure
    /// (minimum wall / gap and maximum overhang over all zones); <see cref="Build"/> renders the smooth union and must run inside
    /// a PicoGK session. Gate + export via <see cref="HeatExchangerPartAssembler.Assemble"/> or
    /// <see cref="HeatExchangerPartAssembler.Build(HeatExchangerCompositionSpec, HeatExchangerPrintabilitySpec, HeatExchangerAssemblyOptions)"/>.
    /// </summary>
    public static class HeatExchangerComposer
    {
        public static FinNominalMetrics Analyze(HeatExchangerCompositionSpec spec)
        {
            Validate(spec);
            float wall = float.PositiveInfinity, gap = float.PositiveInfinity, overhang = float.NaN;
            var parts = new List<string>();
            foreach (HeatExchangerZoneSpec z in spec.Zones)
            {
                FinNominalMetrics m = z.Technical != null ? TechnicalFinBuilder.Analyze(z.Technical) : OrganicFinFieldBuilder.Analyze(z.Organic!);
                wall = MathF.Min(wall, m.MinWallMm);
                gap = MathF.Min(gap, m.MinGapMm);
                if (float.IsFinite(m.MaxOverhangDeg))
                    overhang = float.IsFinite(overhang) ? MathF.Max(overhang, m.MaxOverhangDeg) : m.MaxOverhangDeg;
                parts.Add($"[{z.StartMm:0.#}..{z.EndMm:0.#}] {m.Description}");
            }
            return new FinNominalMetrics(wall, gap, "Composition " + string.Join(" + ", parts)) { MaxOverhangDeg = overhang };
        }

        public static HeatExchangerGeometry Build(HeatExchangerCompositionSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            FinEnvelopeSpec env = spec.Envelope;
            var frame = new FinFrame(env);
            float hMax = spec.Zones.Max(z => z.FinHeightMm);
            float k = spec.BlendRadiusMm;

            var shapes = new List<Func<Vector3, float>>();
            foreach (HeatExchangerZoneSpec z in spec.Zones)
            {
                Func<Vector3, float> shape = z.Technical != null ? TechnicalFinBuilder.Shape(z.Technical) : OrganicFinFieldBuilder.Shape(z.Organic!);
                float s0 = z.StartMm, s1 = z.EndMm, h = z.FinHeightMm;
                // flow-range clip (vertical cut planes when the flow is horizontal) + per-zone height
                shapes.Add(p =>
                {
                    FinCoord c = frame.Map(p);
                    float clip = MathF.Max(MathF.Max(s0 - c.S, c.S - s1), c.H - h);
                    return MathF.Max(shape(p), clip);
                });
            }

            Func<Vector3, float> union = p =>
            {
                float d = shapes[0](p);
                for (int i = 1; i < shapes.Count; i++) d = HeatExchangerGeometryOps.SmoothMin(d, shapes[i](p), k);
                return d;
            };

            Voxels fins = HeatExchangerGeometryOps.RenderFins(env, hMax, union);
            HeatExchangerGeometry geo = HeatExchangerGeometryOps.AssembleSingleFluid(env, fins, nominal);
            if (spec.Zones.Any(z => z.Organic?.Kind == OrganicFinKind.TpmsHybrid))
                HeatExchangerGeometryOps.FillDisconnectedFluid(geo.Envelope, geo.Solid, geo.Domains[0]);
            return geo;
        }

        private static void Validate(HeatExchangerCompositionSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            ArgumentNullException.ThrowIfNull(spec.Zones);
            spec.Envelope.Validate();
            if (spec.Zones.Count == 0) throw new ArgumentException("A composition needs at least one zone.", nameof(spec));
            if (!(spec.BlendRadiusMm >= 0f)) throw new ArgumentException("BlendRadiusMm must be >= 0.", nameof(spec));
            float length = new FinFrame(spec.Envelope).FlowLength;
            float prevEnd = float.NegativeInfinity;
            foreach (HeatExchangerZoneSpec z in spec.Zones.OrderBy(z => z.StartMm))
            {
                if ((z.Technical == null) == (z.Organic == null))
                    throw new ArgumentException("Every zone needs exactly one of Technical / Organic.", nameof(spec));
                if (!ReferenceEquals(z.Envelope, spec.Envelope) && z.Envelope != spec.Envelope)
                    throw new ArgumentException($"Zone {z.Name} uses a different envelope than the composition.", nameof(spec));
                if (!(z.EndMm > z.StartMm)) throw new ArgumentException($"Zone {z.Name}: EndMm must be > StartMm.", nameof(spec));
                if (z.StartMm < -1e-4f || z.EndMm > length + 1e-4f)
                    throw new ArgumentException($"Zone {z.Name} [{z.StartMm}, {z.EndMm}] lies outside the flow length [0, {length}].", nameof(spec));
                if (z.StartMm < prevEnd - 1e-4f) throw new ArgumentException($"Zone {z.Name} overlaps the previous zone.", nameof(spec));
                prevEnd = z.EndMm;
            }
        }
    }
}
