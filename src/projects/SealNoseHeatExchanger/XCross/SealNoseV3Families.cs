using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger.XCross
{
    /// <summary>
    /// The five equal-rank V3 core families of the X-cross manifold (no default winner — the defaults are start values only):
    /// <c>plates_y</c>, <c>chevron_lamella</c>, <c>macro_tpms_hybrid</c> (start = V2 winner), <c>hybrid_morph</c>,
    /// <c>free_lattice</c>. All core fields are RAW (never normalised here) and deterministic in (parameters, seed);
    /// <see cref="XCrossManifoldField"/> normalises them exactly once. Every family carries <c>WallMm</c> (→
    /// <see cref="XCrossParams.SeparatorWallMm"/>), the shared X-cross large-form parameters and optional round-B local
    /// freedom (<c>Warp_*</c> → <see cref="MonotoneAxisWarp"/>, <c>Bias_*</c> → <see cref="LocalBiasField"/>).
    /// </summary>
    public static class SealNoseV3Families
    {
        public const string PlatesY = "plates_y";
        public const string ChevronLamella = "chevron_lamella";
        public const string MacroTpmsHybrid = "macro_tpms_hybrid";
        public const string HybridMorph = "hybrid_morph";
        public const string FreeLattice = "free_lattice";

        public const string WallParameter = "WallMm";
        public const string WarpPrefix = "Warp_";
        public const string BiasPrefix = "Bias_";
        /// <summary>
        /// Upper limit of the strand y offset in V3: pinned to 0 — any offset &gt; 0 creates floating plate edges (Runde A);
        /// the intertwined look comes from the hull only (<c>IntertwinedHullStyle.StrandReliefMm</c> = 6 mm).
        /// </summary>
        public const float MaxStrandOffsetYMm = 0f;
        public const int FreeLatticeModes = 12;
        /// <summary>Spatial-freedom alias suffix: <c>&lt;family&gt;_spatial</c> = family + Warp_/Bias_ round-B parameters.</summary>
        public const string SpatialSuffix = "_spatial";
        /// <summary>Hard minimum open gap between plates / lamellae [mm]: PitchMm is always clamped to ≥ WallMm + 2.4.</summary>
        public const float MinGapMm = 2.4f;
        public const double MinPitchMm = 3.6, MaxPitchMm = 9.5, DefaultPitchMm = 4.4;
        /// <summary>
        /// Phase-2B review: plates_y / chevron_lamella are parameterised by the open gap (<c>PitchMm = WallMm + GapMm</c>), so
        /// the optimiser never sees a dead clamp plateau (e.g. Pitch 3.6 / Wall 1.6). A legacy <c>PitchMm</c> input (no
        /// <c>GapMm</c> key) is still honoured via <see cref="ClampPitch"/>.
        /// </summary>
        public const string GapParameter = "GapMm";
        public const double MinGapSpecMm = 2.4, MaxGapMm = 7.5, DefaultGapMm = 3.2;

        public static IReadOnlyList<string> AllFamilies { get; } = new[] { PlatesY, ChevronLamella, MacroTpmsHybrid, HybridMorph, FreeLattice };

        private static readonly TwoFluidParameterSpec Wall = new(WallParameter, 1.2, 1.2, 1.6, "Separator wall thickness [mm] (→ SeparatorWallMm).");

        /// <summary>Lattice modes (a, b, c) of the free_lattice phase field: node value = Σ L_m·cos(π a i/3)·cos(π b j/3)·cos(π c k/3).</summary>
        private static readonly (int A, int B, int C)[] Modes =
        {
            (1, 0, 0), (0, 1, 0), (0, 0, 1), (1, 1, 0), (1, 0, 1), (0, 1, 1),
            (2, 0, 0), (0, 2, 0), (0, 0, 2), (1, 1, 1), (2, 0, 1), (1, 0, 2)
        };

        private static readonly Dictionary<string, TwoFluidParameterSpec[]> Specs = new(StringComparer.Ordinal)
        {
            [PlatesY] = new TwoFluidParameterSpec[]
            {
                new(GapParameter, DefaultGapMm, MinGapSpecMm, MaxGapMm, "Open gap between plates [mm] (PitchMm = WallMm + GapMm, hard ≥ 2.4 mm)."),
                new("TiltDeg", 0.0, -15.0, 15.0, "Rotation of the plates about z [deg] (plates stay vertical → always printable)."),
                Wall
            },
            [ChevronLamella] = ChevronLamellaField.Describe()
                .Select(s => s.Name == "PitchMm"
                    ? new TwoFluidParameterSpec(GapParameter, DefaultGapMm, MinGapSpecMm, MaxGapMm, "Open gap between lamellae [mm] (PitchMm = WallMm + GapMm, hard ≥ 2.4 mm).")
                    : s)
                .Append(Wall).ToArray(),
            [MacroTpmsHybrid] = new TwoFluidParameterSpec[]
            {
                new("KindWeightGyroid", 0.235, 0, 1, "Gyroid weight."),
                new("KindWeightSchwarzD", 0.981, 0, 1, "Schwarz-D weight."),
                new("KindWeightSplitP", 0.135, 0, 0.40, "Split-P weight (capped, median-shifted to 50:50)."),
                new("CellSizeMm", 8.98, 8.5, 18.0, "Unit cell edge length [mm]."),
                new("StretchZ", 3.37, 1.5, 4.5, "Cell stretch along z."),
                new("StretchX", 1.0, 0.7, 2.0, "Cell stretch along x."),
                new("TiltXZDeg", 0.0, -45.0, 45.0, "Rotation of the stretched cells in the xz plane (about y) [deg]."),
                new("OrganicWarpMm", 0.53, 0.0, 2.5, "Gentle low-frequency noise warp [mm] (0.025 /mm)."),
                new("TwistDegPerMm", 0.34, -0.45, 0.45, "Helical twist about z [deg/mm]."),
                Wall
            },
            [HybridMorph] = new TwoFluidParameterSpec[]
            {
                new("MorphMode", 0, 0, 2, "0: outside chevron / inside TPMS, 1: outside TPMS / inside chevron, 2: ends chevron / middle TPMS."),
                new("BlendSplit", 0.5, 0.25, 0.75, "Normalised transition position (radial in xz: ·R̄, axial: ·H/2)."),
                new("TransitionWidthMm", 20.0, 10.0, 35.0, "Width of the O2 blend zone [mm]."),
                new("ScaleFactor", 1.0, 0.75, 1.6, "Feature-size multiplier of both parents."),
                Wall
            },
            [FreeLattice] = Enumerable.Range(0, FreeLatticeModes)
                .Select(m => new TwoFluidParameterSpec($"L{m:00}", 0.0, -1.0, 1.0, $"Free lattice mode {Modes[m]} (phase displacement in cells)."))
                .Concat(new TwoFluidParameterSpec[]
                {
                    new("CellScaleMm", 14.0, 10.0, 24.0, "Carrier cell size [mm] (sheet spacing = CellScaleMm/2)."),
                    new("CarrierTiltDeg", 0.0, -45.0, 45.0, "Rotation of the carrier sheets about z [deg]."),
                    new("GyroidMix", 0.15, 0.0, 0.6, "Share of the gyroid carrier (0 = pure free-form sheets)."),
                    Wall
                }).ToArray()
        };

        public static bool IsFamily(string? family) => family != null && Specs.ContainsKey(BaseFamily(family));

        /// <summary>Base family of a (possibly <c>_spatial</c>-aliased) name.</summary>
        public static string BaseFamily(string family)
            => family != null && family.EndsWith(SpatialSuffix, StringComparison.Ordinal) ? family[..^SpatialSuffix.Length] : family!;

        /// <summary>True for a <c>&lt;family&gt;_spatial</c> alias.</summary>
        public static bool IsSpatialAlias(string? family)
            => family != null && family.EndsWith(SpatialSuffix, StringComparison.Ordinal) && Specs.ContainsKey(BaseFamily(family));

        /// <summary>The five families plus their <c>_spatial</c> aliases (generator names).</summary>
        public static IReadOnlyList<string> AllGeneratorNames => AllFamilies.Concat(AllFamilies.Select(f => f + SpatialSuffix)).ToArray();

        /// <summary>Index of the base family in <see cref="AllFamilies"/> (−1 if unknown).</summary>
        public static int IndexOf(string? family)
        {
            if (family == null) return -1;
            string b = BaseFamily(family);
            for (int i = 0; i < AllFamilies.Count; i++) if (AllFamilies[i] == b) return i;
            return -1;
        }

        /// <summary>Effective pitch with the hard gap rule <c>PitchMm = max(PitchMm, WallMm + 2.4)</c>.</summary>
        public static float ClampPitch(float pitchMm, float wallMm) => MathF.Max(pitchMm, wallMm + MinGapMm);

        /// <summary>
        /// Effective plate / lamella pitch of plates_y / chevron_lamella: <c>WallMm + GapMm</c> (gap clamped to [2.4, 7.5]) when
        /// <c>GapMm</c> is given, else the legacy <c>PitchMm</c> (clamped to ≥ WallMm + 2.4), else the default gap.
        /// </summary>
        public static float EffectivePitchMm(IReadOnlyDictionary<string, double>? parameters, float wallMm)
        {
            if (parameters != null && parameters.TryGetValue(GapParameter, out double g) && double.IsFinite(g))
                return wallMm + (float)Math.Clamp(g, MinGapSpecMm, MaxGapMm);
            if (parameters != null && parameters.TryGetValue("PitchMm", out double pitch) && double.IsFinite(pitch))
                return ClampPitch((float)Math.Clamp(pitch, MinPitchMm, MaxPitchMm), wallMm);
            return wallMm + (float)DefaultGapMm;
        }

        /// <summary>Family-specific parameter specs (incl. WallMm).</summary>
        public static IReadOnlyList<TwoFluidParameterSpec> DescribeFamilyParameters(string family) => Array.AsReadOnly(GetSpecs(family));

        /// <summary>Shared X-cross large-form parameters (SeparatorWallMm is carried by the family's WallMm; StrandOffsetYMm ∈ [0, 3]).</summary>
        public static IReadOnlyList<TwoFluidParameterSpec> DescribeSharedParameters()
            => XCrossParams.DescribeParameters()
                .Where(i => i.Name != nameof(XCrossParams.SeparatorWallMm))
                .Select(i => i.Name == nameof(XCrossParams.StrandOffsetYMm)
                    ? new TwoFluidParameterSpec(i.Name, 0.0, 0.0, MaxStrandOffsetYMm, i.Description + " (V3: fixed 0 — > 0 floats plate edges; hull relief gives the intertwined look)")
                    : new TwoFluidParameterSpec(i.Name, DefaultOf(i.Name, i.Default), i.Min, i.Max, i.Description + $" [{i.Unit}]"))
                .ToArray();

        /// <summary>Optional round-B local freedom: Warp_X0..2, Warp_Y0..1, Warp_Z0..3 (density 0.6–1.8) and Bias_00..23 (±1.5 mm).</summary>
        public static IReadOnlyList<TwoFluidParameterSpec> DescribeSpatialFreedomParameters()
        {
            var l = new List<TwoFluidParameterSpec>();
            for (int i = 0; i < 3; i++) l.Add(new($"{WarpPrefix}X{i}", 1.0, MonotoneAxisWarp.MinDensity, MonotoneAxisWarp.MaxDensity, $"Cell density along x at knot {i} (> 1 = finer)."));
            for (int i = 0; i < 2; i++) l.Add(new($"{WarpPrefix}Y{i}", 1.0, MonotoneAxisWarp.MinDensity, MonotoneAxisWarp.MaxDensity, $"Cell density along y at knot {i}."));
            for (int i = 0; i < 4; i++) l.Add(new($"{WarpPrefix}Z{i}", 1.0, MonotoneAxisWarp.MinDensity, MonotoneAxisWarp.MaxDensity, $"Cell density along z at knot {i}."));
            for (int i = 0; i < LocalBiasField.Nx * LocalBiasField.Ny * LocalBiasField.Nz; i++)
                l.Add(new($"{BiasPrefix}{i:00}", 0.0, -LocalBiasField.LimitMm, LocalBiasField.LimitMm, $"Local warm/cold bias at node {i} (3×2×4, x fastest) [mm]."));
            return l;
        }

        /// <summary>Family + shared X-cross parameters (+ optional spatial freedom).</summary>
        public static IReadOnlyList<TwoFluidParameterSpec> DescribeAllParameters(string family, bool includeSpatialFreedom = false)
        {
            includeSpatialFreedom |= IsSpatialAlias(family);
            IEnumerable<TwoFluidParameterSpec> all = GetSpecs(family).Concat(DescribeSharedParameters());
            if (includeSpatialFreedom) all = all.Concat(DescribeSpatialFreedomParameters());
            return all.ToArray();
        }

        /// <summary>Defaults of the family + shared X-cross parameters (no spatial freedom = identity).</summary>
        public static Dictionary<string, double> DefaultParameters(string family)
            => DescribeAllParameters(family).ToDictionary(s => s.Name, s => s.Default, StringComparer.Ordinal);

        /// <summary>Family parameters only, clamped; unknown keys (shared / spatial / other families) are ignored.</summary>
        public static Dictionary<string, double> ResolveFamilyParameters(string family, IReadOnlyDictionary<string, double>? parameters)
        {
            TwoFluidParameterSpec[] specs = GetSpecs(family);
            Dictionary<string, double>? known = parameters?
                .Where(kv => specs.Any(s => s.Name == kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            return TwoFluidParameters.Resolve(specs, known);
        }

        /// <summary>
        /// Shared large-form parameters from a flat parameter set: <c>WallMm</c> → <see cref="XCrossParams.SeparatorWallMm"/>,
        /// <c>StrandOffsetYMm</c> limited to [0, 3] mm, everything clamped by <see cref="XCrossParams.FromDictionary"/>.
        /// </summary>
        public static XCrossParams ExtractXCrossParams(IReadOnlyDictionary<string, double>? parameters)
        {
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            if (parameters != null)
                foreach (var kv in parameters)
                    if (!kv.Key.StartsWith(WarpPrefix, StringComparison.Ordinal) && !kv.Key.StartsWith(BiasPrefix, StringComparison.Ordinal))
                        d[kv.Key] = kv.Value;
            if (d.TryGetValue(WallParameter, out double w)) d[nameof(XCrossParams.SeparatorWallMm)] = w;
            d[nameof(XCrossParams.StrandOffsetYMm)] = Math.Clamp(d.TryGetValue(nameof(XCrossParams.StrandOffsetYMm), out double so) && double.IsFinite(so) ? so : 0.0, 0.0, MaxStrandOffsetYMm);
            return XCrossParams.FromDictionary(d);
        }

        /// <summary>Core bounds of part B (the box the warp / bias / free lattice live in).</summary>
        public static (Vector3 Min, Vector3 Max) CoreBounds(XCrossParams p)
        {
            var h = new Vector3(0.5f * p.WaistWidthMm + 10f, 0.5f * p.DepthMidMm + p.StrandOffsetYMm + 5f, p.HalfCoreMm);
            return (-h, h);
        }

        /// <summary>Raw core field of a family incl. optional spatial freedom (normalised later, exactly once, by the manifold).</summary>
        public static ITwoFluidField CreateCoreField(string family, IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = ResolveFamilyParameters(family, parameters);
            XCrossParams xp = ExtractXCrossParams(parameters);
            float F(string n) => (float)v[n];
            float wall = F(WallParameter);
            ITwoFluidField f = BaseFamily(family) switch
            {
                PlatesY => Plates(EffectivePitchMm(parameters, wall), F("TiltDeg")),
                // direct construction: ChevronLamellaField.FromParameters would re-clamp PitchMm to its own (V2) range
                ChevronLamella => new ChevronLamellaField(EffectivePitchMm(parameters, wall), F("WaveAmplitudeMm"), F("WaveLengthMm"),
                    F("WaveAngleDeg"), F("WaveSharpness"), F("AltPhaseShift")),
                MacroTpmsHybrid => MacroTpms(v, seed, 1f),
                HybridMorph => Morph(v, xp, seed),
                FreeLattice => Lattice(v, xp),
                _ => throw new ArgumentException($"Unknown family '{family}'.", nameof(family))
            };
            return ApplySpatialFreedom(f, parameters, xp);
        }

        /// <summary>Wraps the raw field with <see cref="MonotoneAxisWarp"/> / <see cref="LocalBiasField"/> when such keys are present.</summary>
        public static ITwoFluidField ApplySpatialFreedom(ITwoFluidField f, IReadOnlyDictionary<string, double>? parameters, XCrossParams xp)
        {
            if (parameters == null) return f;
            (Vector3 bMin, Vector3 bMax) = CoreBounds(xp);
            float G(string k, float fb) => parameters.TryGetValue(k, out double d) && double.IsFinite(d) ? (float)d : fb;
            float[] sx = Enumerable.Range(0, 3).Select(i => G($"{WarpPrefix}X{i}", 1f)).ToArray();
            float[] sy = Enumerable.Range(0, 2).Select(i => G($"{WarpPrefix}Y{i}", 1f)).ToArray();
            float[] sz = Enumerable.Range(0, 4).Select(i => G($"{WarpPrefix}Z{i}", 1f)).ToArray();
            var warp = new MonotoneAxisWarp(f, sx, sy, sz, bMin, bMax);
            if (!warp.IsIdentity) f = warp;
            float[] b = Enumerable.Range(0, LocalBiasField.Nx * LocalBiasField.Ny * LocalBiasField.Nz).Select(i => G($"{BiasPrefix}{i:00}", 0f)).ToArray();
            return new LocalBiasField(b, bMin, bMax).Apply(f);
        }

        // ------------------------------------------------------------------------------------------------------------- families

        /// <summary>Plane plates stacked in y: exact triangle-wave distance (|∇φ| = 1, walls every PitchMm), tilted about z.</summary>
        public static ITwoFluidField Plates(float pitchMm, float tiltDeg)
        {
            float pitch = MathF.Max(1f, pitchMm), t = tiltDeg * MathF.PI / 180f;
            float nx = -MathF.Sin(t), ny = MathF.Cos(t);
            float k = MathF.PI / pitch, amp = pitch / MathF.PI;
            return new DelegateTwoFluidField(p => amp * MathF.Asin(Math.Clamp(MathF.Sin(k * (nx * p.X + ny * p.Y)), -1f, 1f)));
        }

        /// <summary>V3 macro TPMS (V2 winner as start): stretched / tilted / warped / twisted Gyroid–D–SplitP mix, scaled to ≈ mm.</summary>
        public static ITwoFluidField MacroTpms(IReadOnlyDictionary<string, double> v, int seed, float scale)
        {
            float wg = (float)v["KindWeightGyroid"], wd = (float)v["KindWeightSchwarzD"], wp = (float)v["KindWeightSplitP"];
            if (wg + wd + wp < 1e-3f) wg = 1f;
            float cell = (float)v["CellSizeMm"] * scale, stretch = (float)v["StretchZ"], sx = (float)v["StretchX"];
            var tpms = new TpmsField(wg, wd, wp, cell, stretch);
            float median = wp > 0f ? PeriodMedian(tpms, cell, stretch) : 0f;
            float toMm = cell / (2f * MathF.PI); // raw TPMS gradient ≈ 2π/cell → value ≈ mm (constant factor, not a normalisation)
            ITwoFluidField f = new DelegateTwoFluidField(p => toMm * (tpms.Evaluate(p) - median));
            if (MathF.Abs(sx - 1f) > 1e-4f) f = TwoFluidOperators.Stretch(f, new Vector3(sx, 1f, 1f));
            float warp = (float)v["OrganicWarpMm"] * scale;
            if (warp > 0f) f = TwoFluidOperators.NoiseWarp(f, warp, SealNoseFamilyGenerators.TpmsNoiseFreqPerMm / scale, seed);
            float tilt = (float)v["TiltXZDeg"];
            if (tilt != 0f) f = TwoFluidOperators.Rotate(f, Vector3.UnitY, tilt * MathF.PI / 180f);
            float twist = (float)v["TwistDegPerMm"];
            if (twist != 0f) f = TwoFluidOperators.Twist(f, Vector3.UnitZ, twist * MathF.PI / 180f);
            return f;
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

        /// <summary>
        /// Local O2 cross-fade (raw <see cref="TwoFluidOperators.Blend(ITwoFluidField, ITwoFluidField, Func{Vector3, float})"/>,
        /// NOT normalised here — both parents are raw ≈ mm fields, the manifold normalises the blend once) between the chevron
        /// lamellae and the V3 macro TPMS.
        /// </summary>
        private static ITwoFluidField Morph(Dictionary<string, double> v, XCrossParams xp, int seed)
        {
            int mode = (int)Math.Round(v["MorphMode"]);
            float split = (float)v["BlendSplit"], width = MathF.Max(1f, (float)v["TransitionWidthMm"]);
            float s = (float)v["ScaleFactor"];
            Dictionary<string, double> cv = TwoFluidParameters.Defaults(ChevronLamellaField.Describe());
            cv["PitchMm"] = Math.Clamp(cv["PitchMm"] * s, 4.2, 9.5);
            cv["WaveLengthMm"] = Math.Clamp(cv["WaveLengthMm"] * s, 12.0, 40.0);
            ITwoFluidField chevron = ChevronLamellaField.FromParameters(cv);
            Dictionary<string, double> tv = ResolveFamilyParameters(MacroTpmsHybrid, null);
            ITwoFluidField tpms = MacroTpms(tv, seed, s);

            float ax = 0.5f * xp.WaistWidthMm, az = xp.HalfCoreMm, rBar = 0.5f * (ax + az);
            Func<Vector3, float> coord = mode == 2
                ? p => MathF.Abs(p.Z) - split * az
                : p => rBar * MathF.Sqrt(XMath.Sq(p.X / ax) + XMath.Sq(p.Z / az)) - split * rBar;
            Func<Vector3, float> t = p => XMath.SmoothStep(coord(p) / width + 0.5f); // 0 inside / middle, 1 outside / ends
            return mode == 1
                ? TwoFluidOperators.Blend(chevron, tpms, t)   // inside chevron, outside TPMS
                : TwoFluidOperators.Blend(tpms, chevron, t);  // inside / middle TPMS, outside / ends chevron
        }

        /// <summary>
        /// Free lattice: a 4×4×4 <see cref="ControlLatticeField"/> phase field Ψ (12 compact mode coefficients) displaces
        /// free-form carrier sheets <c>(c/π)·sin(π(y'/c·2 + Ψ))</c> (sheet spacing c/2), mixed with a gyroid of cell c.
        /// The optimiser shapes the field freely; no template.
        /// </summary>
        private static ITwoFluidField Lattice(Dictionary<string, double> v, XCrossParams xp)
        {
            const int n = 4;
            var vals = new float[n * n * n];
            for (int m = 0; m < FreeLatticeModes; m++)
            {
                float c = (float)v[$"L{m:00}"];
                if (c == 0f) continue;
                (int a, int b, int cc) = Modes[m];
                for (int k = 0; k < n; k++)
                    for (int j = 0; j < n; j++)
                        for (int i = 0; i < n; i++)
                            vals[(k * n + j) * n + i] += 0.5f * c * MathF.Cos(MathF.PI * a * i / 3f) * MathF.Cos(MathF.PI * b * j / 3f) * MathF.Cos(MathF.PI * cc * k / 3f);
            }
            (Vector3 bMin, Vector3 bMax) = CoreBounds(xp);
            var psi = new ControlLatticeField(vals, n, n, n, bMin, bMax);
            float cell = (float)v["CellScaleMm"], half = 0.5f * cell;
            float t = (float)v["CarrierTiltDeg"] * MathF.PI / 180f, nx = -MathF.Sin(t), ny = MathF.Cos(t);
            float mix = (float)v["GyroidMix"];
            var gyroid = new TpmsField(1f, 0f, 0f, cell);
            float toMm = cell / (2f * MathF.PI);
            return new DelegateTwoFluidField(p =>
            {
                float sheets = half / MathF.PI * MathF.Sin(MathF.PI * ((nx * p.X + ny * p.Y) / half + psi.Evaluate(p)));
                return mix > 0f ? (1f - mix) * sheets + mix * toMm * gyroid.Evaluate(p) : sheets;
            });
        }

        private static double DefaultOf(string name, double fallback) => name switch
        {
            nameof(XCrossParams.StrandOffsetYMm) => 0.0,
            _ => fallback
        };

        private static TwoFluidParameterSpec[] GetSpecs(string family)
        {
            ArgumentNullException.ThrowIfNull(family);
            return Specs.TryGetValue(BaseFamily(family), out TwoFluidParameterSpec[]? s)
                ? s
                : throw new ArgumentException($"Unknown V3 family '{family}'. Known: {string.Join(", ", AllFamilies)}.", nameof(family));
        }

        /// <summary>Compact text of a parameter set (diagnostics).</summary>
        public static string Format(IReadOnlyDictionary<string, double> v)
            => string.Join(", ", v.Select(kv => kv.Key + "=" + kv.Value.ToString("G4", CultureInfo.InvariantCulture)));
    }
}
