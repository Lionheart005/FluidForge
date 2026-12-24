using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// V2 form source <c>bio_lamella_ribbon</c>: evenly spaced lamella ribbons (alternating hot / cold every <c>PitchMm</c>)
    /// whose mid-surfaces follow a smooth multi-harmonic organic wave <c>w(y′, z)</c>. The wave depends only on the in-plane
    /// coordinates (y′ along the lamella, z along the flow), so every lamella is a translated copy of its neighbour →
    /// nearly constant gap, no divergence of the channel spacing with radius. The wave slope is capped
    /// (|∇w| ≤ <see cref="MaxWaveSlope"/>) so the perpendicular gap never shrinks below pitch/√(1+0.36) ≈ 0.86·pitch.
    /// The wave amplitude "breathes" axially (<c>BreathAmp</c>). Twist and the 3D noise warp are applied by the family
    /// generator through the O2 kernel operators. Field: φ = (P/π)·sin(π·u/P), u = x′ + w(y′, z) (|∇φ| ≈ 1 on the walls).
    /// Deterministic in (parameters, seed); immutable → thread-safe.
    /// </summary>
    public sealed class BioLamellaRibbonField : ITwoFluidFormSource
    {
        public const string Name = "BioLamellaRibbon";
        public const float MaxWaveSlope = 0.6f;
        private const float BreathPeriodMm = 70f;

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("PitchMm", 4.1, 3.5, 4.8, "Distance between neighbouring separator lamellae [mm] (gap ≈ pitch − wall)."),
            new("WaveAmpMm", 4.0, 2.0, 8.0, "Amplitude of the organic lamella wave [mm] (slope-capped)."),
            new("WavePeriodMm", 45, 28, 65, "Main period of the organic lamella wave [mm]."),
            new("OrganicNoiseMm", 1.5, 0.5, 3.5, "Amplitude of the gentle 3D noise warp [mm] (frequency 0.028 /mm)."),
            new("BreathAmp", 0.1, 0.0, 0.25, "Relative axial breathing of the wave amplitude."),
            new("TwistDegPerMm", 0.15, -0.45, 0.45, "Helical twist [deg/mm].")
        };

        private readonly float _pitch, _amp, _period, _breath, _cosA, _sinA, _phase0, _p1, _p2, _p3, _p4;

        public BioLamellaRibbonField(int seed, float pitchMm, float waveAmpMm, float wavePeriodMm, float breathAmp)
        {
            foreach (float f in new[] { pitchMm, waveAmpMm, wavePeriodMm, breathAmp })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            _pitch = Math.Clamp(pitchMm, 2.0f, 12f);
            _period = Math.Clamp(wavePeriodMm, 10f, 200f);
            float slopeFactor = 2f * MathF.PI / _period * 0.95f * (1f + Math.Clamp(breathAmp, 0f, 0.5f));
            _amp = MathF.Min(Math.Clamp(waveAmpMm, 0f, 20f), MaxWaveSlope / slopeFactor);
            _breath = Math.Clamp(breathAmp, 0f, 0.5f);
            var rng = new SealNoseRandom(seed, 0x4C414D454C4CUL);
            float a = MathF.PI * rng.NextFloat();
            _cosA = MathF.Cos(a); _sinA = MathF.Sin(a);
            _phase0 = _pitch * rng.NextFloat();
            _p1 = 2f * MathF.PI * rng.NextFloat(); _p2 = 2f * MathF.PI * rng.NextFloat();
            _p3 = 2f * MathF.PI * rng.NextFloat(); _p4 = 2f * MathF.PI * rng.NextFloat();
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static BioLamellaRibbonField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new BioLamellaRibbonField(seed, (float)v["PitchMm"], (float)v["WaveAmpMm"], (float)v["WavePeriodMm"], (float)v["BreathAmp"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        /// <summary>Effective (slope-capped) wave amplitude [mm].</summary>
        public float EffectiveWaveAmpMm => _amp;

        public float Evaluate(Vector3 p)
        {
            float xp = _cosA * p.X + _sinA * p.Y;
            float yp = -_sinA * p.X + _cosA * p.Y;
            float k = 2f * MathF.PI / _period;
            float amp = _amp * (1f + _breath * MathF.Sin(2f * MathF.PI * p.Z / BreathPeriodMm + _p4));
            float w = amp * (0.62f * MathF.Sin(k * yp + _p1 + 0.8f * MathF.Sin(k * p.Z / 1.9f + _p2))
                           + 0.38f * MathF.Sin(k * p.Z / 1.35f + k * yp / 2.3f + _p3));
            float u = xp + w + _phase0;
            return _pitch / MathF.PI * MathF.Sin(MathF.PI * u / _pitch);
        }
    }
}
