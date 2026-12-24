using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// The six equal-rank V2 form families (large-cell, organic, flow-friendly): wall 1.1–1.4 mm, target gap 2.4–4.5 mm,
    /// target solid fraction 25–48 %. No family is a default or a recommendation; the parameter ranges are search limits, the
    /// defaults only start values. Every family additionally carries <c>WallMm</c> (separator thickness, consumed by
    /// <see cref="PortManifold"/>, not by the field). All fields are raw (never pre-normalised, except the explicit O2 blend of
    /// <c>hybrid_morph</c>), deterministic in (parameters, seed) and thread-safe.
    /// </summary>
    public static class SealNoseFamilyGenerators
    {
        public const string PlatesBaseline = "plates_baseline";
        public const string BioLamellaRibbon = "bio_lamella_ribbon";
        public const string MacroTpmsHybrid = "macro_tpms_hybrid";
        public const string BranchingGills = "branching_gills";
        public const string FlowSponge = "flow_sponge";
        public const string HybridMorph = "hybrid_morph";

        public const string WallParameter = "WallMm";
        public const string SeedParameter = "Seed";

        public const float LamellaNoiseFreqPerMm = 0.028f;
        public const float TpmsNoiseFreqPerMm = 0.025f;

        public static IReadOnlyList<string> AllFamilies { get; } = new[]
        {
            PlatesBaseline, BioLamellaRibbon, MacroTpmsHybrid, BranchingGills, FlowSponge, HybridMorph
        };

        private static readonly TwoFluidParameterSpec Wall = new(WallParameter, 1.2, 1.1, 1.4, "Separator wall thickness [mm].");

        private static readonly Dictionary<string, TwoFluidParameterSpec[]> Specs = new(StringComparer.Ordinal)
        {
            [PlatesBaseline] = new TwoFluidParameterSpec[]
            {
                new("PitchMm", 4.0, 3.4, 4.8, "Distance between neighbouring separator plates [mm] (gap = pitch − wall)."),
                new("RotationDeg", 0, 0, 180, "Plate orientation about the axis [deg]."),
                Wall
            },
            [BioLamellaRibbon] = BioLamellaRibbonField.Describe().Append(Wall).ToArray(),
            [MacroTpmsHybrid] = new TwoFluidParameterSpec[]
            {
                new("KindWeightGyroid", 1, 0, 1, "Gyroid weight."),
                new("KindWeightSchwarzD", 0.3, 0, 1, "Schwarz-D weight."),
                new("KindWeightSplitP", 0.10, 0, 0.40, "Split-P weight (capped: Split-P has a negative mean → hot/cold imbalance)."),
                new("CellSizeMm", 10.5, 8.5, 13.0, "Unit cell edge length [mm]."),
                new("StretchZ", 2.5, 1.8, 3.4, "Cell stretch along the flow axis."),
                new("OrganicWarpMm", 1.0, 0.0, 2.2, "Gentle low-frequency noise warp [mm] (0.025 /mm)."),
                new("TwistDegPerMm", 0.2, -0.45, 0.45, "Helical twist [deg/mm]."),
                Wall
            },
            [BranchingGills] = BranchingGillsField.Describe().Append(Wall).ToArray(),
            [FlowSponge] = new TwoFluidParameterSpec[]
            {
                new("DomainSizeMm", 22, 18, 28, "Periodic tile of the spinodal simulation [mm]."),
                new("GridSize", 30, 26, 34, "Grid cells per tile edge."),
                new("Steps", 70, 45, 95, "Phase-separation time steps."),
                new("DiffA", 0.12, 0.09, 0.15, "Interface diffusion (coarser labyrinth when larger)."),
                new("IsoLevel", 0, -0.15, 0.15, "Iso shift (> 0 favours cold)."),
                new("StretchZ", 2.8, 2.0, 3.6, "Axial stretch of the sponge (flow friendliness)."),
                new("TwistDegPerMm", 0.15, -0.45, 0.45, "Helical twist [deg/mm]."),
                Wall
            },
            [HybridMorph] = new TwoFluidParameterSpec[]
            {
                new("MorphMode", 0, 0, 3, "0: tpms→lamella (radial), 1: tpms→gills (radial), 2: gills ends / tpms middle (axial), 3: sponge→lamella (radial)."),
                new("BlendSplit", 0.5, 0.35, 0.65, "Normalised transition position (radial: ·53 mm, axial: ·90 mm)."),
                new("TransitionWidthMm", 14, 8, 22, "Width of the O2 blend zone [mm]."),
                new("ScaleFactor", 1.0, 0.85, 1.15, "Feature size multiplier of both parents."),
                new("TwistDegPerMm", 0.15, -0.40, 0.40, "Helical twist of both parents [deg/mm]."),
                Wall
            }
        };

        public static bool IsFamily(string family) => family != null && Specs.ContainsKey(family);

        public static IReadOnlyList<TwoFluidParameterSpec> DescribeParameters(string family) => Array.AsReadOnly(GetSpecs(family));

        public static Dictionary<string, double> DefaultParameters(string family) => TwoFluidParameters.Defaults(GetSpecs(family));

        /// <summary>Resolves (clamps, fills defaults) the given values; unknown names (e.g. other families' keys, "Seed") are ignored.</summary>
        public static Dictionary<string, double> ResolveParameters(string family, IReadOnlyDictionary<string, double>? parameters)
        {
            TwoFluidParameterSpec[] specs = GetSpecs(family);
            Dictionary<string, double>? known = parameters?
                .Where(kv => specs.Any(s => string.Equals(s.Name, kv.Key, StringComparison.Ordinal)))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            return TwoFluidParameters.Resolve(specs, known);
        }

        /// <summary>Wall thickness of a parameter set (clamped to ≥ <see cref="PortManifold.MinWallMm"/>).</summary>
        public static float WallMm(string family, IReadOnlyDictionary<string, double>? parameters)
            => (float)Math.Max(PortManifold.MinWallMm, ResolveParameters(family, parameters)[WallParameter]);

        /// <summary>Deterministic uniform sample inside the family's search limits (integer-valued specs are rounded).</summary>
        public static Dictionary<string, double> SampleRandomParameters(string family, int seed)
        {
            TwoFluidParameterSpec[] specs = GetSpecs(family);
            var rng = new SealNoseRandom(seed, (ulong)(Array.IndexOf(AllFamilies.ToArray(), family) + 1) * 0x51ED27UL);
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (TwoFluidParameterSpec s in specs)
            {
                double v = s.Min + (s.Max - s.Min) * rng.NextDouble();
                if (IsIntegerSpec(s)) v = Math.Round(v);
                result[s.Name] = Math.Clamp(v, s.Min, s.Max);
            }
            if (family == MacroTpmsHybrid && result["KindWeightGyroid"] + result["KindWeightSchwarzD"] + result["KindWeightSplitP"] < 0.05)
                result["KindWeightGyroid"] = 1.0;
            return result;
        }

        /// <summary>Builds the raw core field of a family (hard zones / header biases are added by <see cref="PortManifold"/>).</summary>
        public static ITwoFluidField CreateField(string family, IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = ResolveParameters(family, parameters);
            float F(string n) => (float)v[n];
            int I(string n) => (int)Math.Round(v[n]);
            switch (family)
            {
                case PlatesBaseline:
                {
                    float pitch = MathF.Max(F("PitchMm"), PortManifold.MinGapMm + F(WallParameter));
                    float rot = F("RotationDeg") * MathF.PI / 180f;
                    Vector3 n = new(MathF.Cos(rot), MathF.Sin(rot), 0f);
                    float k = MathF.PI / pitch, amp = pitch / MathF.PI;
                    // zero crossings every `pitch`, alternating hot / cold layers, |∇φ| = 1 on the separators
                    return new DelegateTwoFluidField(p => amp * MathF.Sin(k * Vector3.Dot(p, n)));
                }
                case BioLamellaRibbon:
                {
                    ITwoFluidField f = BioLamellaRibbonField.FromParameters(Strip(v), seed);
                    float noise = F("OrganicNoiseMm");
                    if (noise > 0f) f = TwoFluidOperators.NoiseWarp(f, noise, LamellaNoiseFreqPerMm, seed);
                    return Twist(f, F("TwistDegPerMm"));
                }
                case MacroTpmsHybrid:
                    return MacroTpms(v, seed, 1f, F("TwistDegPerMm"));
                case BranchingGills:
                    return BranchingGillsField.FromParameters(Strip(v), seed); // twist is built in (θ′ = θ − twist·z)
                case FlowSponge:
                    return Sponge(v, seed, 1f, F("TwistDegPerMm"));
                case HybridMorph:
                    return Morph(I("MorphMode"), F("BlendSplit"), F("TransitionWidthMm"), F("ScaleFactor"), F("TwistDegPerMm"), seed);
                default:
                    throw new ArgumentException($"Unknown family '{family}'.", nameof(family));
            }
        }

        /// <summary>
        /// Crossover: both parents are gradient-normalised and blended with a constant weight (0 = pure A, 1 = pure B) via
        /// <see cref="TwoFluidOperators.BlendNormalized(ITwoFluidField, ITwoFluidField, float, float, float)"/>.
        /// </summary>
        public static ITwoFluidField CreateCrossoverField(string familyA, IReadOnlyDictionary<string, double>? parametersA, int seedA,
            string familyB, IReadOnlyDictionary<string, double>? parametersB, int seedB, float weight)
        {
            if (!float.IsFinite(weight)) throw new ArgumentException("weight must be finite.", nameof(weight));
            ITwoFluidField a = CreateField(familyA, parametersA, seedA);
            ITwoFluidField b = CreateField(familyB, parametersB, seedB);
            return TwoFluidOperators.BlendNormalized(a, b, Math.Clamp(weight, 0f, 1f));
        }

        // -------------------------------------------------------------------------------------------------------------
        private static ITwoFluidField MacroTpms(IReadOnlyDictionary<string, double> v, int seed, float scale, float twistDegPerMm)
        {
            float wg = (float)v["KindWeightGyroid"], wd = (float)v["KindWeightSchwarzD"], wp = (float)v["KindWeightSplitP"];
            if (wg + wd + wp < 1e-3f) wg = 1f;
            float cell = (float)v["CellSizeMm"] * scale, stretch = (float)v["StretchZ"];
            var tpms = new TpmsField(wg, wd, wp, cell, stretch);
            ITwoFluidField f = tpms;
            if (wp > 0f)
            {
                // Split-P is skewed (its zero level set does not halve the volume) → shift by the median over one unit cell
                // so every gyroid / D / split-P mix splits hot : cold 50 : 50.
                float median = PeriodMedian(tpms, cell, stretch);
                f = new DelegateTwoFluidField(p => tpms.Evaluate(p) - median);
            }
            float warp = (float)v["OrganicWarpMm"] * scale;
            if (warp > 0f) f = TwoFluidOperators.NoiseWarp(f, warp, TpmsNoiseFreqPerMm / scale, seed);
            return Twist(f, twistDegPerMm);
        }

        private static float PeriodMedian(TpmsField tpms, float cellMm, float stretchZ)
        {
            const int n = 24;
            var samples = new float[n * n * n];
            float h = cellMm / n;
            for (int k = 0, idx = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                        samples[idx++] = tpms.Evaluate(new Vector3((i + 0.5f) * h, (j + 0.5f) * h, (k + 0.5f) * h * stretchZ));
            Array.Sort(samples);
            return 0.5f * (samples[samples.Length / 2 - 1] + samples[samples.Length / 2]);
        }

        private static ITwoFluidField Sponge(IReadOnlyDictionary<string, double> v, int seed, float scale, float twistDegPerMm)
        {
            var pv = new Dictionary<string, double>
            {
                ["DomainSizeMm"] = v["DomainSizeMm"] * scale, ["GridSize"] = v["GridSize"], ["Steps"] = v["Steps"],
                ["DiffA"] = v["DiffA"], ["IsoLevel"] = v["IsoLevel"]
            };
            ITwoFluidField f = PatternFormationField.FromParameters(pv, seed);
            // soften the trilinear facet kinks (steadier |∇φ| → walls keep their thickness after the single normalisation)
            f = new BoxSmoothedField(f, (float)(v["DomainSizeMm"] * scale / Math.Round(v["GridSize"])));
            f = TwoFluidOperators.Stretch(f, new Vector3(1f, 1f, (float)v["StretchZ"]));
            f = Twist(f, twistDegPerMm);
            // The interpolated spinodal field is curvature-rich: its single-pass distance D reaches |∇D| ≈ 1.15–1.2 on curved
            // walls (thin spots under the 1.0 mm EDT gate). Normalise exactly once here and divide by the constant bound so the
            // true separator is ≥ WallMm everywhere (marked normalised → no consumer divides by |∇| again, K1).
            return new LipschitzCorrectedField(TwoFluidOperators.NormalizeDistance(f, 0.1f, 0.05f), _ => SpongeLipschitzBound);
        }

        /// <summary>Constant Lipschitz bound of the normalised flow_sponge distance (measured, see the 0.5 mm EDT gate).</summary>
        public const float SpongeLipschitzBound = 1.4f; // finer 22 mm tile (Phase 3.1 re-tune) → more curvature than the 32 mm tile

        private static ITwoFluidField Gills(int seed, float scale, float twistDegPerMm)
        {
            Dictionary<string, double> g = DefaultParameters(BranchingGills);
            g["TwistDegPerMm"] = twistDegPerMm;
            ITwoFluidField f = BranchingGillsField.FromParameters(Strip(g), seed);
            return scale == 1f ? f : TwoFluidOperators.Scale(f, 1f / scale);
        }

        private static ITwoFluidField Lamella(int seed, float scale, float twistDegPerMm)
        {
            Dictionary<string, double> l = DefaultParameters(BioLamellaRibbon);
            l["PitchMm"] = Math.Clamp(l["PitchMm"] * scale, 3.5, 4.8);
            ITwoFluidField f = BioLamellaRibbonField.FromParameters(Strip(l), seed);
            f = TwoFluidOperators.NoiseWarp(f, (float)l["OrganicNoiseMm"], LamellaNoiseFreqPerMm, seed);
            return Twist(f, twistDegPerMm);
        }

        /// <summary>
        /// O2 showcase: position-dependent <see cref="TwoFluidOperators.BlendNormalized(ITwoFluidField, ITwoFluidField, Func{Vector3, float}, float, float)"/>
        /// (weight 0 = inner/first parent, 1 = outer/second parent). Both parents are normalised exactly once and saturated
        /// (±<see cref="MorphSaturationMm"/>) by <see cref="TwoFluidOperators.NormalizeDistance"/>; the blend then uses them as is (K1).
        /// The blend adds the gradient term (d_B − d_A)·∇t, so the result is divided by its analytic Lipschitz bound
        /// 1 + 2·S·|∇t(p)| (= 1 outside the transition zone) — a closed-form bound, never a second |∇φ| division.
        /// </summary>
        private static ITwoFluidField Morph(int mode, float split, float widthMm, float scale, float twistDegPerMm, int seed)
        {
            float s = Math.Clamp(scale, 0.5f, 2f);
            float width = MathF.Max(1f, widthMm);
            float rs = Math.Clamp(split, 0.1f, 0.9f) * PortManifold.HotCoreRadiusMm;
            float zs = Math.Clamp(split, 0.1f, 0.9f) * 90f; // axial: 0.5 → |z| < 45 mm is TPMS
            bool axialMode = Math.Clamp(mode, 0, 3) == 2;
            // weight t = smoothstep(u), u = (coord − split)/width + ½ → |∇t| = 6u(1−u)/width
            float Coord(Vector3 p) => axialMode ? MathF.Abs(p.Z) - zs : MathF.Sqrt(p.X * p.X + p.Y * p.Y) - rs;
            Func<Vector3, float> weight = p => PortManifold.SmoothStep(Coord(p) / width + 0.5f);
            Func<Vector3, float> lipschitz = p =>
            {
                float u = Math.Clamp(Coord(p) / width + 0.5f, 0f, 1f);
                return 1f + 2f * MorphSaturationMm * 6f * u * (1f - u) / width;
            };
            Dictionary<string, double> tpms = DefaultParameters(MacroTpmsHybrid);
            Dictionary<string, double> sponge = DefaultParameters(FlowSponge);
            (ITwoFluidField a, ITwoFluidField b) = Math.Clamp(mode, 0, 3) switch
            {
                0 => (MacroTpms(tpms, seed, s, twistDegPerMm), Lamella(seed, s, twistDegPerMm)),
                1 => (MacroTpms(tpms, seed, s, twistDegPerMm), Gills(seed, s, twistDegPerMm)),
                2 => (MacroTpms(tpms, seed, s, twistDegPerMm), Gills(seed, s, twistDegPerMm)),
                _ => (Sponge(sponge, seed, s, twistDegPerMm), Lamella(seed, s, twistDegPerMm))
            };
            BlendField blend = TwoFluidOperators.BlendNormalized(
                TwoFluidOperators.NormalizeDistance(a, 0.1f, 0.05f, MorphSaturationMm),
                TwoFluidOperators.NormalizeDistance(b, 0.1f, 0.05f, MorphSaturationMm), weight);
            return new LipschitzCorrectedField(blend, lipschitz);
        }

        /// <summary>Saturation of the hybrid_morph parents [mm] (≫ half wall, bounds |d_B − d_A| ≤ 2·S in the blend zone).</summary>
        public const float MorphSaturationMm = 2.5f;

        private static TwoFluidParameterSpec[] GetSpecs(string family)
        {
            ArgumentNullException.ThrowIfNull(family);
            return Specs.TryGetValue(family, out TwoFluidParameterSpec[]? s)
                ? s
                : throw new ArgumentException($"Unknown family '{family}'. Known: {string.Join(", ", AllFamilies)}.", nameof(family));
        }

        private static Dictionary<string, double> Strip(Dictionary<string, double> v)
            => v.Where(kv => kv.Key != WallParameter).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        private static ITwoFluidField Twist(ITwoFluidField f, float degPerMm)
            => degPerMm == 0f ? f : TwoFluidOperators.Twist(f, Vector3.UnitZ, degPerMm * MathF.PI / 180f);

        private static bool IsIntegerSpec(TwoFluidParameterSpec s) => s.Name is "GridSize" or "Steps" or "N0" or "MorphMode";
    }

    /// <summary>
    /// Distance-normalised field divided by an analytic, position-dependent Lipschitz bound L(p) ≥ 1 (sign-preserving; walls
    /// keep their true thickness where an operator raised |∇d| above 1). Marked normalised. Immutable → thread-safe.
    /// </summary>
    public sealed class LipschitzCorrectedField : INormalizedTwoFluidField
    {
        private readonly ITwoFluidField _inner;
        private readonly Func<Vector3, float> _lipschitz;

        public LipschitzCorrectedField(ITwoFluidField normalizedInner, Func<Vector3, float> lipschitzBound)
        {
            _inner = normalizedInner ?? throw new ArgumentNullException(nameof(normalizedInner));
            _lipschitz = lipschitzBound ?? throw new ArgumentNullException(nameof(lipschitzBound));
            if (!TwoFluidFieldNormalization.IsNormalized(normalizedInner))
                throw new ArgumentException("Inner field must already be distance-normalised.", nameof(normalizedInner));
        }

        public ITwoFluidField Inner => _inner;

        public float Evaluate(Vector3 p)
        {
            float d = _inner.Evaluate(p);
            if (!float.IsFinite(d)) return 0f;
            float l = _lipschitz(p);
            return float.IsFinite(l) && l > 1f ? d / l : d;
        }
    }

    /// <summary>
    /// Discrete separable tent filter [¼, ½, ¼] at ±½ cell (27 samples): splits every gradient kink of a piecewise-trilinear
    /// grid field into three softened kinks (smoother facets, steadier |∇φ| for the single normalisation → walls keep their
    /// thickness). Symmetric, so features do not move. Raw (not normalised). Immutable → thread-safe.
    /// </summary>
    public sealed class BoxSmoothedField : ITwoFluidField
    {
        private static readonly float[] W = { 0.25f, 0.5f, 0.25f };
        private readonly ITwoFluidField _inner;
        private readonly float _q;

        public BoxSmoothedField(ITwoFluidField inner, float cellMm)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (!(cellMm > 0f) || !float.IsFinite(cellMm)) throw new ArgumentOutOfRangeException(nameof(cellMm));
            _q = 0.5f * cellMm;
        }

        public float Evaluate(Vector3 p)
        {
            float q = _q, acc = 0f;
            for (int k = -1; k <= 1; k++)
                for (int j = -1; j <= 1; j++)
                    for (int i = -1; i <= 1; i++)
                        acc += W[i + 1] * W[j + 1] * W[k + 1] * _inner.Evaluate(p + q * new Vector3(i, j, k));
            return acc;
        }
    }
}
