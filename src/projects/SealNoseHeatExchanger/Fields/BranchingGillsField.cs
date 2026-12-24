using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// V2 form source <c>branching_gills</c> (seal-nose turbinate look): a closed solid core rod (r &lt; 5 mm, φ faded to 0
    /// up to <c>HubRadiusMm</c>; no open hot hub → no hydraulic short-circuit) from which alternating hot / cold gills radiate outwards. To keep the gap nearly constant over all radii the gill
    /// count grows in four soft bands by ~1.5× per stage: N0, N1 = round(1.5·N0), N2 = round(2.3·N0), N3 = round(3.3·N0).
    /// A band switches where the arc spacing π·r/N of the lower band reaches <see cref="BandSwitchSpacingMm"/>
    /// (r_b = 5.85·N_b/π; ≈ 19 / 28 / 43 mm for N0 = 10) with a logistic transition over Δr ≈ 5 mm — the overlapping
    /// harmonics form smooth Y-forks (branching). Every harmonic is scaled by r/N_b so |∇φ| ≈ 1 at all radii:
    /// <c>φ = Σ_b w_b(r)·(r/N_b)·sin(N_b·θ′)</c>, θ′ = θ − sway(z) − twist·z − ripple(r, z), hub merged by a smooth max.
    /// Deterministic in (parameters, seed); immutable → thread-safe.
    /// </summary>
    public sealed class BranchingGillsField : ITwoFluidFormSource
    {
        public const string Name = "BranchingGills";
        public const float BandSwitchSpacingMm = 5.85f;
        public const float BandTransitionMm = 5f;
        private static readonly float[] BandFactors = { 1f, 1.5f, 2.3f, 3.3f };

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("HubRadiusMm", 6.5, 5.5, 8.0, "Radius up to which the gills fade into the closed solid core rod (r < 5 mm solid) [mm]."),
            new("N0", 10, 7, 10, "Gill pairs of the innermost band (N1 = 1.5·N0, N2 = 2.3·N0, N3 = 3.3·N0)."),
            new("SwayDeg", 8, 0, 18, "Organic azimuthal sway of the gills along z [deg]."),
            new("RippleAmp", 0.15, 0, 0.35, "Radial waviness of the gills (fraction of the local half pitch)."),
            new("TwistDegPerMm", 0.2, -0.45, 0.45, "Helical twist [deg/mm].")
        };

        private readonly int[] _n = new int[4];
        private readonly float[] _rSwitch = new float[3];
        private readonly float _hub, _sway, _ripple, _twist, _theta0, _ps1, _ps2, _pr;

        public BranchingGillsField(int seed, float hubRadiusMm, int n0, float swayDeg, float rippleAmp, float twistDegPerMm)
        {
            foreach (float f in new[] { hubRadiusMm, swayDeg, rippleAmp, twistDegPerMm })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            _hub = Math.Clamp(hubRadiusMm, 2f, 20f);
            int baseN = Math.Clamp(n0, 3, 24);
            for (int b = 0; b < 4; b++) _n[b] = Math.Max(baseN, (int)MathF.Round(BandFactors[b] * baseN, MidpointRounding.AwayFromZero));
            for (int b = 0; b < 3; b++) _rSwitch[b] = MathF.Max(_hub + 4f + 4f * b, BandSwitchSpacingMm * _n[b] / MathF.PI);
            _sway = Math.Clamp(swayDeg, 0f, 45f) * MathF.PI / 180f;
            _ripple = Math.Clamp(rippleAmp, 0f, 0.6f);
            _twist = twistDegPerMm * MathF.PI / 180f;
            var rng = new SealNoseRandom(seed, 0x47494C4C53UL);
            _theta0 = 2f * MathF.PI * rng.NextFloat();
            _ps1 = 2f * MathF.PI * rng.NextFloat(); _ps2 = 2f * MathF.PI * rng.NextFloat(); _pr = 2f * MathF.PI * rng.NextFloat();
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static BranchingGillsField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new BranchingGillsField(seed, (float)v["HubRadiusMm"], (int)Math.Round(v["N0"]), (float)v["SwayDeg"],
                (float)v["RippleAmp"], (float)v["TwistDegPerMm"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        /// <summary>Gill pairs per band (N0..N3).</summary>
        public IReadOnlyList<int> BandCounts => Array.AsReadOnly(_n);
        /// <summary>Band switch radii [mm].</summary>
        public IReadOnlyList<float> BandSwitchRadii => Array.AsReadOnly(_rSwitch);

        public float Evaluate(Vector3 p)
        {
            float r = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
            float theta = MathF.Atan2(p.Y, p.X);
            float sway = _sway * (0.7f * MathF.Sin(2f * MathF.PI * p.Z / 85f + _ps1) + 0.3f * MathF.Sin(2f * MathF.PI * p.Z / 37f + _ps2));
            float tau = BandTransitionMm / 4f;
            float s0 = Logistic((r - _rSwitch[0]) / tau), s1 = Logistic((r - _rSwitch[1]) / tau), s2 = Logistic((r - _rSwitch[2]) / tau);
            Span<float> w = stackalloc float[4];
            w[0] = 1f - s0; w[1] = MathF.Max(0f, s0 - s1); w[2] = MathF.Max(0f, s1 - s2); w[3] = s2;
            float nLocal = 0f;
            for (int b = 0; b < 4; b++) nLocal += w[b] * _n[b];
            float ripple = _ripple * (MathF.PI / MathF.Max(nLocal, 1f)) * MathF.Sin(2f * MathF.PI * r / 9f + 2f * MathF.PI * p.Z / 60f + _pr);
            float th = theta - _theta0 - sway - _twist * p.Z - ripple;
            float phi = 0f;
            for (int b = 0; b < 4; b++)
                if (w[b] > 1e-5f) phi += w[b] * (r / _n[b]) * MathF.Sin(_n[b] * th);
            // closed solid PA12 core (no open hot hub → no axial hot short-circuit): φ = 0 (separator/solid) for
            // r < SolidCoreRadiusMm, gills fade in smoothly up to HubRadiusMm with alternating hot/cold tips
            float span = MathF.Max(_hub - SolidCoreRadiusMm, 0.5f);
            return phi * PortManifold.SmoothStep((r - SolidCoreRadiusMm) / span);
        }

        /// <summary>Radius of the always-solid central rod [mm] (d = 0 inside).</summary>
        public const float SolidCoreRadiusMm = 5f;

        private static float Logistic(float x) => 1f / (1f + MathF.Exp(-x));
    }
}
