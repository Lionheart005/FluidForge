using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// The seven equal-rank form families of the project. No family is a default or a recommendation; the parameter ranges are
    /// search limits, the defaults only start values. Every family additionally carries <c>WallMm</c> (separator thickness,
    /// consumed by <see cref="PortManifold.BuildFullSpec"/>, not by the field). All fields are deterministic in (parameters, seed).
    /// </summary>
    public static class SealNoseFamilyGenerators
    {
        public const string PlatesBaseline = "plates_baseline";
        public const string TpmsHybrid = "tpms_hybrid";
        public const string PatternSponge = "pattern_sponge";
        public const string CppnOrganic = "cppn_organic";
        public const string FoldedWave = "folded_wave";
        public const string VascularCoral = "vascular_coral";
        public const string VoronoiRibbon = "voronoi_ribbon";

        public const string WallParameter = "WallMm";
        public const string SeedParameter = "Seed";

        public static IReadOnlyList<string> AllFamilies { get; } = new[]
        {
            PlatesBaseline, TpmsHybrid, PatternSponge, CppnOrganic, FoldedWave, VascularCoral, VoronoiRibbon
        };

        private static readonly TwoFluidParameterSpec Wall = new(WallParameter, 1.0, PortManifold.MinWallMm, 2.0, "Separator wall thickness [mm] (min 0.8).");

        private static readonly Dictionary<string, TwoFluidParameterSpec[]> Specs = new(StringComparer.Ordinal)
        {
            [PlatesBaseline] = new TwoFluidParameterSpec[]
            {
                new("PitchMm", 3.2, 2.0, 8.0, "Distance between neighbouring separator plates [mm] (gap = pitch − wall)."),
                new("RotationDeg", 0, 0, 180, "Plate orientation about the axis [deg]."),
                Wall
            },
            [TpmsHybrid] = new TwoFluidParameterSpec[]
            {
                new("KindWeightGyroid", 1, 0, 1, "Gyroid weight."),
                new("KindWeightSchwarzD", 0, 0, 1, "Schwarz-D weight."),
                new("KindWeightSplitP", 0, 0, 1, "Split-P weight."),
                new("CellSizeMm", 8, 4, 30, "Unit cell edge length [mm]."),
                new("StretchZ", 1, 0.5, 4, "Cell stretch along the flow axis."),
                new("TwistDegPerMm", 0, -2, 2, "Helical twist [deg/mm]."),
                Wall
            },
            [PatternSponge] = new TwoFluidParameterSpec[]
            {
                new("DomainSizeMm", 32, 16, 120, "Periodic tile of the spinodal simulation [mm]."),
                new("GridSize", 28, 16, 40, "Grid cells per tile edge."),
                new("Steps", 80, 20, 200, "Phase-separation time steps."),
                new("DiffA", 0.12, 0.05, 0.25, "Interface diffusion (coarser labyrinth when larger)."),
                new("TwistDegPerMm", 0, -2, 2, "Helical twist [deg/mm]."),
                new("IsoLevel", 0, -0.4, 0.4, "Iso shift (> 0 favours cold)."),
                Wall
            },
            [CppnOrganic] = new TwoFluidParameterSpec[]
            {
                new("Frequency", 2, 0.5, 6, "Input frequency of the network."),
                new("HiddenWidth", 8, 2, 24, "Neurons per hidden layer."),
                new("Layers", 3, 2, 3, "Hidden layers."),
                new("WeightScale", 1.5, 0.25, 4, "Weight scale (folding)."),
                new("RadialMix", 0.5, 0, 2, "Weight of the radial input."),
                new("SymmetryFold", 1, 1, 12, "Rotational symmetry about the axis (1 = none)."),
                Wall
            },
            [FoldedWave] = new TwoFluidParameterSpec[]
            {
                new("RadiusMm", 28, 10, 48, "Mean radius of the folded wall [mm]."),
                new("LobeCount", 7, 2, 40, "Number of folds (search range, not a target)."),
                new("FoldDepth", 10, 0, 24, "Fold amplitude [mm]."),
                new("Harmonic2", 0, -1, 1, "Relative 2nd harmonic."),
                new("Harmonic3", 0, -1, 1, "Relative 3rd harmonic."),
                new("TwistDegPerMm", 0, -2, 2, "Helical twist [deg/mm]."),
                Wall
            },
            [VascularCoral] = VascularCoralField.Describe().Append(Wall).ToArray(),
            [VoronoiRibbon] = VoronoiRibbonField.Describe().Append(Wall).ToArray()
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

        /// <summary>Wall thickness of a parameter set (clamped to ≥ 0.8 mm).</summary>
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
            if (family == TpmsHybrid && result["KindWeightGyroid"] + result["KindWeightSchwarzD"] + result["KindWeightSplitP"] < 0.05)
                result["KindWeightGyroid"] = 1.0;
            return result;
        }

        /// <summary>Builds the raw core field of a family (port bias and manifold are added by <see cref="PortManifold"/>).</summary>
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
                case TpmsHybrid:
                {
                    float wg = F("KindWeightGyroid"), wd = F("KindWeightSchwarzD"), wp = F("KindWeightSplitP");
                    if (wg + wd + wp < 1e-3f) wg = 1f;
                    ITwoFluidField f = new TpmsField(wg, wd, wp, F("CellSizeMm"), F("StretchZ"));
                    return Twist(f, F("TwistDegPerMm"));
                }
                case PatternSponge:
                {
                    var pv = new Dictionary<string, double>
                    {
                        ["DomainSizeMm"] = v["DomainSizeMm"], ["GridSize"] = v["GridSize"], ["Steps"] = v["Steps"],
                        ["DiffA"] = v["DiffA"], ["IsoLevel"] = v["IsoLevel"]
                    };
                    return Twist(PatternFormationField.FromParameters(pv, seed), F("TwistDegPerMm"));
                }
                case CppnOrganic:
                {
                    var nv = new Dictionary<string, double>
                    {
                        ["Frequency"] = v["Frequency"], ["HiddenWidth"] = v["HiddenWidth"], ["Layers"] = v["Layers"],
                        ["WeightScale"] = v["WeightScale"], ["RadialMix"] = v["RadialMix"], ["ScaleMm"] = PortManifold.CoreRadiusMm
                    };
                    ITwoFluidField f = NetworkPatternField.FromParameters(nv, seed);
                    int fold = I("SymmetryFold");
                    return fold > 1 ? TwoFluidOperators.RotationalSymmetry(f, fold, Vector3.UnitZ) : f;
                }
                case FoldedWave:
                    return new FoldedWallField(F("RadiusMm"), Math.Max(1, I("LobeCount")), F("FoldDepth"), F("Harmonic2"), F("Harmonic3"),
                        F("TwistDegPerMm") * MathF.PI / 180f, 0f, Vector3.Zero, Vector3.UnitZ);
                case VascularCoral:
                    return VascularCoralField.FromParameters(Strip(v), seed);
                case VoronoiRibbon:
                    return VoronoiRibbonField.FromParameters(Strip(v), seed);
                default:
                    throw new ArgumentException($"Unknown family '{family}'.", nameof(family));
            }
        }

        /// <summary>
        /// Phase-3 crossover: both parents are gradient-normalised and blended with a constant weight
        /// (0 = pure A, 1 = pure B) via <see cref="TwoFluidOperators.BlendNormalized(ITwoFluidField, ITwoFluidField, float, float, float)"/>.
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

        private static bool IsIntegerSpec(TwoFluidParameterSpec s) => s.Name is
            "GridSize" or "Steps" or "HiddenWidth" or "Layers" or "SymmetryFold" or "LobeCount" or
            "PrimaryCount" or "BranchDepth" or "CellCount" or "Neighbours";
    }
}
