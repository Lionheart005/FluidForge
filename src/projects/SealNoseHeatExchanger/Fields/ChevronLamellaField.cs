using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// V3 chevron / wavy lamellae stacked in <c>y</c> (sheet normal ≈ y, so both streams cross freely in the <c>xz</c> plane).
    /// Wall k lies at <c>y_k(x, z) = k·Pitch + A_eff·W(t + 2π·AltPhaseShift·(k mod 2))</c> with the wave phase
    /// <c>t = 2π·(x·sin θ + z·cos θ)/λ</c> (θ = <see cref="WaveAngleDeg"/>, 0° = waves along z) and the profile
    /// <c>W(t) = asin(q·sin t)/asin(q)</c>, <c>q = 0.95·Sharpness</c> (0 → sine, 1 → rounded zig-zag / chevron).
    /// Between two walls the raw value is <c>±(b − a)/π · sin(π(y − a)/(b − a))</c> (alternating sign → alternating hot/cold
    /// layers, |∂φ/∂y| ≈ 1 at the walls). <b>Raw</b>, never pre-normalised: <c>XCrossManifoldField</c> normalises it exactly once.
    /// <para>Printability guard: the effective amplitude is reduced so that the vertical slope <c>|∂y_wave/∂z|</c> stays softly
    /// below <see cref="MaxVerticalSlope"/> = 0.95 (≤ 43.5° from vertical → self-supporting lamellae in the core), and for
    /// <c>AltPhaseShift &gt; 0</c> so that neighbouring walls never come closer than <see cref="MinPinchGapMm"/> + 1.6 mm.</para>
    /// Immutable → thread-safe.
    /// </summary>
    public sealed class ChevronLamellaField : ITwoFluidField
    {
        public const float MaxVerticalSlope = 0.95f;
        /// <summary>Knee of the soft slope clamp (slopes below are untouched).</summary>
        public const float SlopeKnee = 0.80f;
        /// <summary>Minimum open gap between alternating (phase-shifted) lamellae at the pinch [mm] (with a 1.6 mm wall).</summary>
        public const float MinPinchGapMm = 1.0f;

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("PitchMm", 6.0, 4.2, 9.5, "Lamella spacing in y [mm] (gap = PitchMm − WallMm)."),
            new("WaveAmplitudeMm", 1.6, 0.0, 3.5, "Wave amplitude in y [mm] (soft-limited for printability)."),
            new("WaveLengthMm", 22.0, 12.0, 40.0, "Wave length in the xz plane [mm]."),
            new("WaveAngleDeg", 25.0, -55.0, 55.0, "Direction of the wave vector in the xz plane [deg] (0 = waves along z, ±35 ≈ along one stream)."),
            new("WaveSharpness", 0.35, 0.0, 1.0, "0 = smooth sine, 1 = rounded zig-zag / chevron."),
            new("AltPhaseShift", 0.0, 0.0, 0.5, "Phase shift of every second lamella [periods] (0 = parallel, 0.25–0.5 = gentle pinch-expand).")
        };

        private readonly float _pitch, _k, _sinT, _cosT, _q, _asinQ, _alt;

        public ChevronLamellaField(float pitchMm, float waveAmplitudeMm, float waveLengthMm, float waveAngleDeg, float waveSharpness, float altPhaseShift)
        {
            PitchMm = Math.Clamp(Finite(pitchMm, 6f), 2f, 40f);
            WaveLengthMm = Math.Clamp(Finite(waveLengthMm, 22f), 2f, 400f);
            WaveAngleDeg = Math.Clamp(Finite(waveAngleDeg, 0f), -89f, 89f);
            WaveSharpness = Math.Clamp(Finite(waveSharpness, 0f), 0f, 1f);
            AltPhaseShift = Math.Clamp(Finite(altPhaseShift, 0f), 0f, 0.5f);
            RequestedAmplitudeMm = MathF.Max(0f, Finite(waveAmplitudeMm, 0f));
            _pitch = PitchMm;
            _k = 2f * MathF.PI / WaveLengthMm;
            float th = WaveAngleDeg * MathF.PI / 180f;
            _sinT = MathF.Sin(th);
            _cosT = MathF.Cos(th);
            _q = 0.95f * WaveSharpness;
            _asinQ = _q > 1e-3f ? MathF.Asin(_q) : 0f;
            _alt = 2f * MathF.PI * AltPhaseShift;

            // soft printability clamp of the vertical slope |∂y/∂z| = A·k·|cos θ|·max|W'|
            float maxWp = _q > 1e-3f ? _q / _asinQ : 1f;
            float raw = RequestedAmplitudeMm * _k * MathF.Abs(_cosT) * maxWp;
            float amp = RequestedAmplitudeMm;
            if (raw > SlopeKnee) amp *= SoftSlope(raw) / raw;
            // pinch guard for alternating phase shifts: |W(t + δ) − W(t)| ≤ 2·sin(π·AltPhaseShift)
            if (AltPhaseShift > 1e-4f)
            {
                float maxDiff = 2f * MathF.Sin(MathF.PI * AltPhaseShift);
                float aMax = MathF.Max(0f, (PitchMm - 1.6f - MinPinchGapMm) / maxDiff);
                amp = MathF.Min(amp, aMax);
            }
            EffectiveAmplitudeMm = amp;
            MaxVerticalSlopeEffective = amp * _k * MathF.Abs(_cosT) * maxWp;
        }

        public float PitchMm { get; }
        public float RequestedAmplitudeMm { get; }
        public float EffectiveAmplitudeMm { get; }
        public float WaveLengthMm { get; }
        public float WaveAngleDeg { get; }
        public float WaveSharpness { get; }
        public float AltPhaseShift { get; }
        /// <summary>Largest |∂y_wave/∂z| after the soft clamp (&lt; 0.95).</summary>
        public float MaxVerticalSlopeEffective { get; }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static ChevronLamellaField FromParameters(IReadOnlyDictionary<string, double>? parameters)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, Known(parameters));
            return new ChevronLamellaField((float)v["PitchMm"], (float)v["WaveAmplitudeMm"], (float)v["WaveLengthMm"],
                (float)v["WaveAngleDeg"], (float)v["WaveSharpness"], (float)v["AltPhaseShift"]);
        }

        /// <summary>Soft clamp: identity up to the knee, then 0.80 + 0.15·tanh((s − 0.80)/0.15) &lt; 0.95.</summary>
        public static float SoftSlope(float s)
            => s <= SlopeKnee ? s : SlopeKnee + (MaxVerticalSlope - SlopeKnee) * MathF.Tanh((s - SlopeKnee) / (MaxVerticalSlope - SlopeKnee));

        /// <summary>Normalised wave profile W(t) ∈ [−1, 1].</summary>
        public float Profile(float t) => _q > 1e-3f ? MathF.Asin(_q * MathF.Sin(t)) / _asinQ : MathF.Sin(t);

        /// <summary>Wall-centre position of lamella k at (x, z) [mm].</summary>
        public float WallY(int k, float x, float z)
        {
            float t = _k * (x * _sinT + z * _cosT);
            if ((k & 1) != 0) t += _alt;
            return k * _pitch + EffectiveAmplitudeMm * Profile(t);
        }

        public float Evaluate(Vector3 p)
        {
            int k = (int)MathF.Floor(p.Y / _pitch);
            float a = WallY(k, p.X, p.Z);
            int guard = 0;
            while (a > p.Y && guard++ < 8) { k--; a = WallY(k, p.X, p.Z); }
            float b = WallY(k + 1, p.X, p.Z);
            while (b <= p.Y && guard++ < 16) { k++; a = b; b = WallY(k + 1, p.X, p.Z); }
            float span = MathF.Max(1e-3f, b - a);
            float s = Math.Clamp((p.Y - a) / span, 0f, 1f);
            float v = span / MathF.PI * MathF.Sin(MathF.PI * s);
            return (k & 1) == 0 ? v : -v;
        }

        private static float Finite(float v, float fb) => float.IsFinite(v) ? v : fb;

        private static Dictionary<string, double>? Known(IReadOnlyDictionary<string, double>? values)
        {
            if (values == null) return null;
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (TwoFluidParameterSpec s in Specs)
                if (values.TryGetValue(s.Name, out double v)) d[s.Name] = v;
            return d;
        }
    }
}
