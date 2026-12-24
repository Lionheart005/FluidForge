using System;
using System.Numerics;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // O2: nestable, deterministic, stateless field operators over ITwoFluidField.
    // Every operator is immutable after construction and therefore thread-safe as long as the
    // supplied delegates/child fields are. No project-specific names, dimensions or shapes.

    /// <summary>
    /// Linear blend <c>(1 - t)·a + t·b</c> with <c>t = clamp(weight(p), 0, 1)</c>. In normalised mode
    /// (<see cref="TwoFluidOperators.BlendNormalized(ITwoFluidField, ITwoFluidField, float, float, float)"/>) both
    /// fields are divided by <c>sqrt(|∇φ|² + minGradient²)</c> (central differences, shared
    /// <see cref="TwoFluidFieldNormalization"/>; already normalised inputs are used as is) before mixing.
    /// </summary>
    public sealed class BlendField : ITwoFluidField
    {
        private readonly ITwoFluidField _a, _b;
        private readonly Func<Vector3, float> _weight;
        private readonly bool _normalize, _aNorm, _bNorm;
        private readonly float _step, _minGradient;

        public BlendField(ITwoFluidField a, ITwoFluidField b, Func<Vector3, float> weight)
            : this(a, b, weight, false, 0.25f, 0.05f) { }

        public BlendField(ITwoFluidField a, ITwoFluidField b, Func<Vector3, float> weight, bool normalize, float probeStepMm, float minGradient)
        {
            _a = a ?? throw new ArgumentNullException(nameof(a));
            _b = b ?? throw new ArgumentNullException(nameof(b));
            _weight = weight ?? throw new ArgumentNullException(nameof(weight));
            if (!(probeStepMm > 0f) || !float.IsFinite(probeStepMm)) throw new ArgumentOutOfRangeException(nameof(probeStepMm), "must be finite and > 0");
            if (!(minGradient > 0f) || !float.IsFinite(minGradient)) throw new ArgumentOutOfRangeException(nameof(minGradient), "must be finite and > 0");
            _normalize = normalize;
            _step = probeStepMm;
            _minGradient = minGradient;
            // normalisation state cached once (no operator-tree walk per sample)
            _aNorm = TwoFluidFieldNormalization.IsNormalized(a);
            _bNorm = TwoFluidFieldNormalization.IsNormalized(b);
        }

        public float Evaluate(Vector3 p)
        {
            float w = _weight(p);
            float t = float.IsNaN(w) ? 0f : Math.Clamp(w, 0f, 1f);
            if (t == 0f) return _normalize ? Normalized(_a, _aNorm, p) : _a.Evaluate(p);
            if (t == 1f) return _normalize ? Normalized(_b, _bNorm, p) : _b.Evaluate(p);
            if (!_normalize) return (1f - t) * _a.Evaluate(p) + t * _b.Evaluate(p);
            return (1f - t) * Normalized(_a, _aNorm, p) + t * Normalized(_b, _bNorm, p);
        }

        /// <summary>True if the inputs are distance-normalised before mixing (output is in mm).</summary>
        public bool IsNormalizing => _normalize;
        public ITwoFluidField A => _a;
        public ITwoFluidField B => _b;

        // shared single-pass normalisation (already normalised children are used as is → never divided twice)
        private float Normalized(ITwoFluidField f, bool alreadyNormalized, Vector3 p)
        {
            if (!alreadyNormalized) return TwoFluidFieldNormalization.DivideByGradient(f, p, _step, _minGradient);
            float phi = f.Evaluate(p);
            return float.IsFinite(phi) ? phi : 0f;
        }
    }

    /// <summary>
    /// Distance-normalised view of a sign field: <c>s·tanh(d/s)</c> with <c>d = φ / sqrt(|∇φ|² + g_min²)</c>
    /// (see <see cref="TwoFluidFieldNormalization"/>). Values are approximate signed distances in mm, bounded by ±s.
    /// </summary>
    public sealed class NormalizedTwoFluidField : INormalizedTwoFluidField
    {
        private readonly ITwoFluidField _field;
        private readonly float _step, _minGradient, _saturation;
        private readonly bool _innerNorm;

        public NormalizedTwoFluidField(ITwoFluidField field, float probeStepMm = 0.25f, float minGradient = 0.05f, float saturationMm = 0f)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
            if (!(probeStepMm > 0f) || !float.IsFinite(probeStepMm)) throw new ArgumentOutOfRangeException(nameof(probeStepMm), "must be finite and > 0");
            if (!(minGradient > 0f) || !float.IsFinite(minGradient)) throw new ArgumentOutOfRangeException(nameof(minGradient), "must be finite and > 0");
            if (!(saturationMm >= 0f) || !float.IsFinite(saturationMm)) throw new ArgumentOutOfRangeException(nameof(saturationMm), "must be finite and >= 0");
            _step = probeStepMm; _minGradient = minGradient; _saturation = saturationMm;
            _innerNorm = TwoFluidFieldNormalization.IsNormalized(field); // cached once, never per sample
        }

        public ITwoFluidField Inner => _field;
        public float SaturationMm => _saturation;

        public float Evaluate(Vector3 p)
        {
            float d;
            if (_innerNorm)
            {
                float phi = _field.Evaluate(p);
                d = float.IsFinite(phi) ? phi : 0f;
            }
            else d = TwoFluidFieldNormalization.DivideByGradient(_field, p, _step, _minGradient);
            return TwoFluidFieldNormalization.Saturate(d, _saturation);
        }
    }

    /// <summary>Domain warp: <c>field(warp(p))</c>.</summary>
    public sealed class WarpField : ITwoFluidField
    {
        private readonly ITwoFluidField _field;
        private readonly Func<Vector3, Vector3> _warp;

        public WarpField(ITwoFluidField field, Func<Vector3, Vector3> warp)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
            _warp = warp ?? throw new ArgumentNullException(nameof(warp));
        }

        public float Evaluate(Vector3 p) => _field.Evaluate(_warp(p));
    }

    /// <summary>
    /// Local refinement/coarsening: <c>q = pivot + (p - pivot)·max(factor(p), 1e-4)</c>; factor &gt; 1 = finer.
    /// With a position-dependent <c>f(p)</c> the effective local frequency is
    /// <c>≈ f + |p - pivot|·|∇f|</c>, i.e. it grows with the distance from <c>pivot</c>. For gentle local scaling
    /// choose <c>pivot</c> close to the transition zone or keep <c>f</c> constant.
    /// </summary>
    public sealed class ScaleField : ITwoFluidField
    {
        private readonly ITwoFluidField _field;
        private readonly Func<Vector3, float> _factor;
        private readonly Vector3 _pivot;

        public ScaleField(ITwoFluidField field, Func<Vector3, float> factor, Vector3 pivot = default)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
            _factor = factor ?? throw new ArgumentNullException(nameof(factor));
            TwoFluidOperators.RequireFinite(pivot, nameof(pivot));
            _pivot = pivot;
        }

        public float Evaluate(Vector3 p)
        {
            float f = _factor(p);
            if (!float.IsFinite(f)) f = 1f; // NaN/Inf guard: fall back to neutral
            if (f == 1f) return _field.Evaluate(p);
            f = MathF.Max(f, 1e-4f);
            return _field.Evaluate(_pivot + (p - _pivot) * f);
        }
    }

    /// <summary>Iso-level shift: <c>field(p) + offset(p)</c>; &gt; 0 favours hot, &lt; 0 favours cold.</summary>
    public sealed class BiasField : ITwoFluidField
    {
        private readonly ITwoFluidField _field;
        private readonly Func<Vector3, float> _offset;

        public BiasField(ITwoFluidField field, Func<Vector3, float> offset)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
            _offset = offset ?? throw new ArgumentNullException(nameof(offset));
        }

        /// <summary>Biased field; normalised (mm) iff this is (see <see cref="TwoFluidFieldNormalization.IsNormalized"/>).</summary>
        public ITwoFluidField Inner => _field;

        public float Evaluate(Vector3 p) => _field.Evaluate(p) + _offset(p);
    }

    /// <summary>General combiner: <c>combiner(primary(p), modulator(p))</c>.</summary>
    public sealed class ModulateField : ITwoFluidField
    {
        private readonly ITwoFluidField _primary, _modulator;
        private readonly Func<float, float, float> _combiner;

        public ModulateField(ITwoFluidField primary, ITwoFluidField modulator, Func<float, float, float> combiner)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _modulator = modulator ?? throw new ArgumentNullException(nameof(modulator));
            _combiner = combiner ?? throw new ArgumentNullException(nameof(combiner));
        }

        public float Evaluate(Vector3 p) => _combiner(_primary.Evaluate(p), _modulator.Evaluate(p));
    }

    /// <summary>Optional symmetry (never a default): folds <c>p</c> into a fundamental region before evaluating.</summary>
    public sealed class SymmetryField : ITwoFluidField
    {
        private readonly ITwoFluidField _field;
        private readonly Func<Vector3, Vector3> _fold;

        public SymmetryField(ITwoFluidField field, Func<Vector3, Vector3> fold)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
            _fold = fold ?? throw new ArgumentNullException(nameof(fold));
        }

        public float Evaluate(Vector3 p) => _field.Evaluate(_fold(p));
    }

    /// <summary>Convenience factories for the O2 field operators.</summary>
    public static class TwoFluidOperators
    {
        /// <summary>Neutral warp.</summary>
        public static readonly Func<Vector3, Vector3> Identity = p => p;

        // ---------------------------------------------------------------- Blend
        /// <summary>
        /// Raw linear blend of the field values. Note: if <paramref name="a"/> and <paramref name="b"/> have very
        /// different gradient magnitudes, the zero surface shifts towards the steeper field — use
        /// <see cref="BlendNormalized(ITwoFluidField, ITwoFluidField, float, float, float)"/> in that case.
        /// </summary>
        public static BlendField Blend(ITwoFluidField a, ITwoFluidField b, float weight)
        {
            RequireFinite(weight, nameof(weight));
            return new BlendField(a, b, _ => weight);
        }

        /// <inheritdoc cref="Blend(ITwoFluidField, ITwoFluidField, float)"/>
        public static BlendField Blend(ITwoFluidField a, ITwoFluidField b, Func<Vector3, float> weightField) => new(a, b, weightField);

        /// <summary>
        /// Gradient-normalised blend: for <c>0 &lt; t &lt; 1</c> each field is divided by <c>max(|∇φ|, minGradient)</c>
        /// (central differences with <paramref name="probeStepMm"/>) before mixing, so the zero surface lies between
        /// both inputs regardless of their slopes. <c>t = 0</c> / <c>t = 1</c> return <c>a</c> / <c>b</c> unchanged.
        /// </summary>
        public static BlendField BlendNormalized(ITwoFluidField a, ITwoFluidField b, float weight, float probeStepMm = 0.25f, float minGradient = 0.05f)
        {
            RequireFinite(weight, nameof(weight));
            return new BlendField(a, b, _ => weight, true, probeStepMm, minGradient);
        }

        /// <inheritdoc cref="BlendNormalized(ITwoFluidField, ITwoFluidField, float, float, float)"/>
        public static BlendField BlendNormalized(ITwoFluidField a, ITwoFluidField b, Func<Vector3, float> weightField, float probeStepMm = 0.25f, float minGradient = 0.05f)
            => new(a, b, weightField, true, probeStepMm, minGradient);

        // ---------------------------------------------------------------- Normalise
        /// <summary>
        /// Converts <paramref name="field"/> once into approximate signed distances [mm] (smoothly saturated at
        /// ±<paramref name="saturationMm"/>; default 0 = no saturation, opt-in). An already normalised field is returned unchanged when
        /// no saturation is requested, otherwise only saturated — never divided by |∇ψ| a second time.
        /// </summary>
        public static ITwoFluidField NormalizeDistance(ITwoFluidField field, float probeStepMm = 0.25f, float minGradient = 0.05f, float saturationMm = 0f)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (saturationMm <= 0f && TwoFluidFieldNormalization.IsNormalized(field)) return field;
            return new NormalizedTwoFluidField(field, probeStepMm, minGradient, MathF.Max(0f, saturationMm));
        }

        // ---------------------------------------------------------------- Warp
        public static WarpField Warp(ITwoFluidField field, Func<Vector3, Vector3> warp) => new(field, warp);

        /// <summary>Rotates the pattern by +<paramref name="angleRad"/> about <paramref name="axis"/> through <paramref name="pivot"/> (samples with the inverse rotation).</summary>
        public static WarpField Rotate(ITwoFluidField field, Vector3 axis, float angleRad, Vector3 pivot = default)
        {
            Vector3 a = Unit(axis, nameof(axis));
            RequireFinite(angleRad, nameof(angleRad));
            RequireFinite(pivot, nameof(pivot));
            if (angleRad == 0f) return new WarpField(field, Identity);
            return new WarpField(field, p => pivot + RotateAbout(p - pivot, a, -angleRad));
        }

        /// <summary>Helical twist: rotation angle grows by <paramref name="radPerMm"/> per mm along <paramref name="axis"/>.</summary>
        public static WarpField Twist(ITwoFluidField field, Vector3 axis, float radPerMm, Vector3 pivot = default)
        {
            Vector3 a = Unit(axis, nameof(axis));
            RequireFinite(radPerMm, nameof(radPerMm));
            RequireFinite(pivot, nameof(pivot));
            if (radPerMm == 0f) return new WarpField(field, Identity);
            return new WarpField(field, p =>
            {
                Vector3 d = p - pivot;
                return pivot + RotateAbout(d, a, -radPerMm * Vector3.Dot(d, a));
            });
        }

        /// <summary>
        /// Smooth bend in the plane (axis, bendDir): the local frame rotates by <c>curvature·s</c>, where
        /// <c>s</c> is the distance along <paramref name="axis"/> from <paramref name="pivot"/>.
        /// This is a "cheap bend" (Quilez) and is only valid for <c>|curvaturePerMm · s_max| &lt; π/2</c>, where
        /// <c>s_max</c> is the largest |s| inside the domain; beyond that the mapping folds over.
        /// </summary>
        public static WarpField Bend(ITwoFluidField field, Vector3 axis, Vector3 bendDir, float curvaturePerMm, Vector3 pivot = default)
        {
            Vector3 a = Unit(axis, nameof(axis));
            Vector3 b = bendDir - Vector3.Dot(bendDir, a) * a; // orthogonalise
            b = Unit(b, nameof(bendDir));
            RequireFinite(curvaturePerMm, nameof(curvaturePerMm));
            RequireFinite(pivot, nameof(pivot));
            if (curvaturePerMm == 0f) return new WarpField(field, Identity);
            return new WarpField(field, p =>
            {
                Vector3 d = p - pivot;
                float s = Vector3.Dot(d, a), u = Vector3.Dot(d, b);
                Vector3 rest = d - s * a - u * b;
                float th = -curvaturePerMm * s;
                float c = MathF.Cos(th), sn = MathF.Sin(th);
                float s2 = c * s - sn * u, u2 = sn * s + c * u;
                return pivot + rest + s2 * a + u2 * b;
            });
        }

        /// <summary>
        /// Per-axis stretch of the pattern about <paramref name="pivot"/>. Neutral (1,1,1).
        /// Convention is the inverse of <see cref="Scale(ITwoFluidField, float, Vector3)"/>:
        /// <c>Stretch(scale &gt; 1)</c> = pattern larger/stretched (lower frequency), whereas
        /// <c>Scale(factor &gt; 1)</c> = pattern finer (higher frequency).
        /// </summary>
        public static WarpField Stretch(ITwoFluidField field, Vector3 scale, Vector3 pivot = default)
        {
            RequireFinite(scale, nameof(scale));
            RequireFinite(pivot, nameof(pivot));
            if (scale == Vector3.One) return new WarpField(field, Identity);
            Vector3 inv = Vector3.One / Vector3.Max(Vector3.Abs(scale), new Vector3(1e-4f));
            Vector3 sign = new(MathF.Sign(scale.X) < 0 ? -1f : 1f, MathF.Sign(scale.Y) < 0 ? -1f : 1f, MathF.Sign(scale.Z) < 0 ? -1f : 1f);
            Vector3 k = inv * sign;
            return new WarpField(field, p => pivot + (p - pivot) * k);
        }

        /// <summary>Deterministic value-noise displacement (each component in ±<paramref name="amplitudeMm"/>). Neutral amplitude 0.</summary>
        public static WarpField NoiseWarp(ITwoFluidField field, float amplitudeMm, float frequencyPerMm, int seed)
        {
            RequireFinite(amplitudeMm, nameof(amplitudeMm));
            RequireFinite(frequencyPerMm, nameof(frequencyPerMm));
            if (amplitudeMm == 0f) return new WarpField(field, Identity);
            if (frequencyPerMm <= 0f) throw new ArgumentOutOfRangeException(nameof(frequencyPerMm), "must be > 0");
            uint s0 = (uint)seed, s1 = unchecked((uint)seed * 0x9E3779B9u + 0x7F4A7C15u), s2 = unchecked((uint)seed * 0x85EBCA6Bu + 0xC2B2AE35u);
            return new WarpField(field, p =>
            {
                Vector3 q = p * frequencyPerMm;
                return p + amplitudeMm * new Vector3(ValueNoise(q, s0), ValueNoise(q, s1), ValueNoise(q, s2));
            });
        }

        // ---------------------------------------------------------------- Scale / Bias / Modulate
        public static ScaleField Scale(ITwoFluidField field, float factor, Vector3 pivot = default)
        {
            RequireFinite(factor, nameof(factor));
            return new ScaleField(field, _ => factor, pivot);
        }

        public static ScaleField Scale(ITwoFluidField field, Func<Vector3, float> factorField, Vector3 pivot = default) => new(field, factorField, pivot);

        public static BiasField Bias(ITwoFluidField field, float offset)
        {
            RequireFinite(offset, nameof(offset));
            return new BiasField(field, _ => offset);
        }

        public static BiasField Bias(ITwoFluidField field, Func<Vector3, float> offsetField) => new(field, offsetField);

        public static ModulateField Modulate(ITwoFluidField primary, ITwoFluidField modulator, Func<float, float, float> combiner) => new(primary, modulator, combiner);

        /// <summary><c>primary·(bias + gain·tanh(modulator))</c>; neutral gain 0, bias 1.</summary>
        public static ModulateField ModulateScale(ITwoFluidField primary, ITwoFluidField modulator, float gain = 1f, float bias = 1f)
        {
            RequireFinite(gain, nameof(gain));
            RequireFinite(bias, nameof(bias));
            if (gain == 0f && bias == 1f) return new ModulateField(primary, modulator, (x, _) => x);
            return new ModulateField(primary, modulator, (x, m) => x * (bias + gain * MathF.Tanh(m)));
        }

        // ---------------------------------------------------------------- Symmetry (opt-in only)
        /// <summary>Folds <c>p</c> onto the positive side of the plane, giving exact mirror symmetry.</summary>
        public static SymmetryField Mirror(ITwoFluidField field, Vector3 planePoint, Vector3 planeNormal)
        {
            RequireFinite(planePoint, nameof(planePoint));
            Vector3 n = Unit(planeNormal, nameof(planeNormal));
            return new SymmetryField(field, p =>
            {
                float d = Vector3.Dot(p - planePoint, n);
                return d < 0f ? p - 2f * d * n : p;
            });
        }

        /// <summary>
        /// <paramref name="fold"/>-fold rotational symmetry about <paramref name="axis"/>. With
        /// <paramref name="mirrorSector"/> (default) each sector is mirrored so the field is continuous across
        /// sector borders; without it sectors are repeated discretely (may jump at borders).
        /// </summary>
        public static SymmetryField RotationalSymmetry(ITwoFluidField field, int fold, Vector3 axis = default, Vector3 pivot = default, bool mirrorSector = true)
        {
            if (fold < 1) throw new ArgumentOutOfRangeException(nameof(fold), "must be >= 1");
            Vector3 a = Unit(axis == default ? Vector3.UnitZ : axis, nameof(axis));
            RequireFinite(pivot, nameof(pivot));
            if (fold == 1 && !mirrorSector) return new SymmetryField(field, Identity);
            (Vector3 e1, Vector3 e2) = Perpendicular(a);
            float sector = 2f * MathF.PI / fold;
            return new SymmetryField(field, p =>
            {
                Vector3 d = p - pivot;
                float h = Vector3.Dot(d, a), x = Vector3.Dot(d, e1), y = Vector3.Dot(d, e2);
                float r = MathF.Sqrt(x * x + y * y);
                if (r == 0f) return p;
                float phi = MathF.Atan2(y, x);
                if (phi < 0f) phi += 2f * MathF.PI;
                float local = phi - sector * MathF.Floor(phi / sector);
                if (local >= sector) local -= sector;
                if (local < 0f) local = 0f;
                if (mirrorSector && local > 0.5f * sector) local = sector - local;
                return pivot + h * a + r * (MathF.Cos(local) * e1 + MathF.Sin(local) * e2);
            });
        }

        /// <summary>Axisymmetric: evaluates only (r, axial) in the half-plane spanned by a fixed radial direction and <paramref name="axis"/>.</summary>
        public static SymmetryField RadialSymmetry(ITwoFluidField field, Vector3 axis = default, Vector3 pivot = default)
        {
            Vector3 a = Unit(axis == default ? Vector3.UnitZ : axis, nameof(axis));
            RequireFinite(pivot, nameof(pivot));
            (Vector3 e1, _) = Perpendicular(a);
            return new SymmetryField(field, p =>
            {
                Vector3 d = p - pivot;
                float h = Vector3.Dot(d, a);
                float r = (d - h * a).Length();
                return pivot + r * e1 + h * a;
            });
        }

        // ---------------------------------------------------------------- helpers
        internal static void RequireFinite(float v, string name)
        {
            if (!float.IsFinite(v)) throw new ArgumentException("must be finite", name);
        }

        internal static void RequireFinite(Vector3 v, string name)
        {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) throw new ArgumentException("must be finite", name);
        }

        private static Vector3 Unit(Vector3 v, string name)
        {
            RequireFinite(v, name);
            float len = v.Length();
            if (!(len > 1e-9f)) throw new ArgumentException("must be a non-zero vector", name);
            return v / len;
        }

        /// <summary>Rodrigues rotation of <paramref name="v"/> about unit axis <paramref name="k"/>.</summary>
        private static Vector3 RotateAbout(Vector3 v, Vector3 k, float angle)
        {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            return v * c + Vector3.Cross(k, v) * s + k * (Vector3.Dot(k, v) * (1f - c));
        }

        private static (Vector3, Vector3) Perpendicular(Vector3 a)
        {
            Vector3 helper = MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 e1 = Vector3.Normalize(helper - Vector3.Dot(helper, a) * a);
            return (e1, Vector3.Cross(a, e1));
        }

        private static uint Hash(int x, int y, int z, uint seed)
        {
            unchecked
            {
                uint h = seed ^ 0x27D4EB2Du;
                h ^= (uint)x * 0x8DA6B343u; h = (h << 13) | (h >> 19);
                h ^= (uint)y * 0xD8163841u; h = (h << 13) | (h >> 19);
                h ^= (uint)z * 0xCB1AB31Fu;
                h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
                return h;
            }
        }

        private static float Lattice(int x, int y, int z, uint seed) => (Hash(x, y, z, seed) & 0xFFFFFF) / (float)0x7FFFFF - 1f; // [-1, 1]

        private static float Smooth(float t) => t * t * (3f - 2f * t);

        /// <summary>Trilinear value noise with smoothstep interpolation, range [-1, 1].</summary>
        private static float ValueNoise(Vector3 q, uint seed)
        {
            float fx = MathF.Floor(q.X), fy = MathF.Floor(q.Y), fz = MathF.Floor(q.Z);
            int x = (int)fx, y = (int)fy, z = (int)fz;
            float tx = Smooth(q.X - fx), ty = Smooth(q.Y - fy), tz = Smooth(q.Z - fz);
            float L(int dx, int dy, int dz) => Lattice(x + dx, y + dy, z + dz, seed);
            float x00 = L(0, 0, 0) + tx * (L(1, 0, 0) - L(0, 0, 0));
            float x10 = L(0, 1, 0) + tx * (L(1, 1, 0) - L(0, 1, 0));
            float x01 = L(0, 0, 1) + tx * (L(1, 0, 1) - L(0, 0, 1));
            float x11 = L(0, 1, 1) + tx * (L(1, 1, 1) - L(0, 1, 1));
            float y0 = x00 + ty * (x10 - x00), y1 = x01 + ty * (x11 - x01);
            return y0 + tz * (y1 - y0);
        }
    }
}
