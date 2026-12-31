using System;
using System.Collections.Generic;
using System.Numerics;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>
    /// Organic, growing and spatially graded fin structures (multi-level, self-supporting Y-branching lamellae, pop-free 3D graded
    /// phase-field lamellae, 3D-graded TPMS core blended into the heated wall) for rectangular, cylindrical, annular and custom
    /// envelopes, plus the dual-fluid (hot / cold) cores (alternating layers, coaxial, gyroid / Schwarz-D / split-P TPMS) with a
    /// guaranteed solid separator wall and optional internal fins.
    /// All structures are signed-distance implicits rendered via PicoGK <see cref="IImplicit"/>.
    /// Must run inside an active PicoGK <c>Library.Go</c> scope (<c>Build*</c>); <c>Analyze</c> is pure.
    /// </summary>
    public static class OrganicFinFieldBuilder
    {
        // Approximate sheet-area density [1/cell-size] of the TPMS families (used for the analytic gap estimate only).
        private static float AreaDensity(TpmsKind k) => k switch
        {
            TpmsKind.Gyroid => 3.09f,
            TpmsKind.SchwarzD => 3.84f,
            _ => 3.0f
        };

        private const float AutoStretch = 1.8f;

        // ------------------------------------------------------------------------------------------------
        // Pure analytic metrics
        // ------------------------------------------------------------------------------------------------
        public static FinNominalMetrics Analyze(OrganicFinSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            spec.Envelope.Validate();
            if (spec.FinHeightMm <= 0f) throw new ArgumentException("FinHeightMm must be > 0.", nameof(spec));
            float hMax = MathF.Max(spec.FinHeightMm, spec.FinHeightEndMm);
            if (hMax > spec.Envelope.FreeHeightMm + 1e-4f)
                throw new ArgumentException($"FinHeightMm ({hMax}) exceeds the free envelope height ({spec.Envelope.FreeHeightMm}).", nameof(spec));
            if (spec.RootBlendMm < 0f) throw new ArgumentException("RootBlendMm must be >= 0.", nameof(spec));

            FinEnvelopeSpec env = spec.Envelope;
            var frame = new FinFrame(env);
            float wall, gap, overhang = float.NaN;
            string desc;

            switch (spec.Kind)
            {
                case OrganicFinKind.GrowingLamellae:
                {
                    Lamellae l = Lamellae.From(spec, frame);
                    wall = l.TipThickness;
                    gap = l.MinGap;
                    overhang = l.OverhangDeg;
                    desc = $"GrowingLamellae n={l.Count} branches={l.B} levels={l.Levels}";
                    break;
                }
                case OrganicFinKind.SpatiallyGradedField:
                {
                    GradedField g = GradedField.Create(spec, frame, 0.5f);
                    (wall, gap) = g.SampleMetrics();
                    overhang = g.OverhangDeg;
                    desc = $"SpatiallyGradedField {spec.GradientMode} fins={g.FinCount}";
                    break;
                }
                case OrganicFinKind.TpmsHybrid:
                {
                    Tpms t = Tpms.From(spec, frame);
                    (wall, gap) = t.SampleMetrics();
                    desc = $"TpmsHybrid {spec.TpmsKind} stretch={t.Stretch:0.##} (gap = analytic sheet-spacing estimate)";
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown OrganicFinKind.");
            }

            float clearance = MathF.Max(0f, env.FreeHeightMm - hMax);
            if (clearance > 1e-4f) gap = MathF.Min(gap, clearance);
            return new FinNominalMetrics(wall, gap, desc) { MaxOverhangDeg = overhang };
        }

        public static FinNominalMetrics Analyze(DualFluidSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            spec.Envelope.Validate();
            FinEnvelopeSpec env = spec.Envelope;
            if (!(spec.RoofOverhangDeg > 5f && spec.RoofOverhangDeg <= 45f))
                throw new ArgumentException("RoofOverhangDeg must be in (5, 45].", nameof(spec));

            float wall, gap;
            string desc;
            switch (spec.Layout)
            {
                case DualFluidLayout.AlternatingLayers:
                {
                    if (!env.IsRectangular) throw new ArgumentException("AlternatingLayers needs a Rectangular envelope.", nameof(spec));
                    LayerGeometry g = LayerGeometry.From(spec);
                    wall = MathF.Min(spec.SeparatorThicknessMm, spec.OuterWallThicknessMm);
                    gap = g.ChannelWidth;
                    foreach (DualFluidInternalFinSpec? fin in new[] { spec.InternalHotFins, spec.InternalColdFins })
                        (wall, gap) = InternalFins.LayerMetrics(fin, g.ChannelWidth, wall, gap);
                    desc = $"AlternatingLayers n={spec.LayerCount} channel={g.ChannelWidth:0.###}mm";
                    break;
                }
                case DualFluidLayout.Coaxial:
                {
                    if (!env.IsCylindrical) throw new ArgumentException("Coaxial needs a Cylindrical envelope.", nameof(spec));
                    CoaxGeometry c = CoaxGeometry.From(spec);
                    wall = MathF.Min(spec.SeparatorThicknessMm, spec.OuterWallThicknessMm);
                    if (spec.SupportRibCount > 0) wall = MathF.Min(wall, spec.SupportRibThicknessMm);
                    gap = MathF.Min(2f * spec.HotRadiusMm, c.ColdOuter - c.ColdInner);
                    (wall, gap) = InternalFins.CoaxMetrics(spec.InternalColdFins, c.ColdInner, c.ColdOuter, false, wall, gap);
                    (wall, gap) = InternalFins.CoaxMetrics(spec.InternalHotFins, 0f, spec.HotRadiusMm, true, wall, gap);
                    desc = $"Coaxial hotR={spec.HotRadiusMm:0.###} coldWidth={c.ColdOuter - c.ColdInner:0.###}";
                    break;
                }
                case DualFluidLayout.TpmsGyroid:
                case DualFluidLayout.TpmsSchwarzD:
                case DualFluidLayout.TpmsSplitP:
                {
                    DualTpms t = DualTpms.From(spec);
                    wall = MathF.Min(spec.SeparatorThicknessMm, spec.OuterWallThicknessMm);
                    gap = t.NominalGap;
                    desc = $"{spec.Layout} {spec.TpmsFlowMode} cell={spec.TpmsCellSizeMm:0.###}mm stretch={t.Stretch:0.##}";
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Layout, "Unknown DualFluidLayout.");
            }

            return new FinNominalMetrics(wall, gap, desc) { MaxOverhangDeg = spec.IsTpms ? float.NaN : spec.RoofOverhangDeg };
        }

        // ------------------------------------------------------------------------------------------------
        // Single-fluid organic structures
        // ------------------------------------------------------------------------------------------------
        public static HeatExchangerGeometry Build(OrganicFinSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            float hMax = MathF.Max(spec.FinHeightMm, spec.FinHeightEndMm);
            Voxels fins = HeatExchangerGeometryOps.RenderFins(spec.Envelope, hMax, Shape(spec));
            HeatExchangerGeometry geo = HeatExchangerGeometryOps.AssembleSingleFluid(spec.Envelope, fins, nominal);
            if (spec.Kind == OrganicFinKind.TpmsHybrid)
            {
                // root fillets and boundary anchoring can enclose tiny fluid bubbles: fill them (no trapped powder by construction)
                HeatExchangerGeometryOps.FillDisconnectedFluid(geo.Envelope, geo.Solid, geo.Domains[0]);
            }
            return geo;
        }

        /// <summary>Unclipped fin signed-distance field (used by <see cref="HeatExchangerComposer"/>).</summary>
        internal static Func<Vector3, float> Shape(OrganicFinSpec spec)
        {
            var frame = new FinFrame(spec.Envelope);
            return spec.Kind switch
            {
                OrganicFinKind.GrowingLamellae => Lamellae.From(spec, frame).Sdf(),
                OrganicFinKind.SpatiallyGradedField => GradedField.Create(spec, frame, MathF.Max(HeatExchangerGeometryOps.VoxelSizeMm, 0.25f)).Sdf(),
                OrganicFinKind.TpmsHybrid => Tpms.From(spec, frame).Sdf(),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown OrganicFinKind.")
            };
        }

        // ---- GrowingLamellae --------------------------------------------------------------------------
        /// <summary>
        /// Flow-aligned lamellae with a tapered trunk that bifurcates (B children per level, up to 3 levels) in a continuous,
        /// self-supporting Y: at a split the children exactly tile the parent cross-section, then their spacing ramps (C¹
        /// smoothstep) to the final lattice spacing with a lateral slope ≤ <see cref="OrganicFinSpec.BranchSpreadSlope"/>;
        /// crotches and roots get smooth-min fillets.
        /// </summary>
        private sealed class Lamellae
        {
            private const int MaxLeaves = 64;
            private FinFrame _f = null!;
            private OrganicFinSpec _s = null!;
            public int B { get; private set; }
            public int Levels { get; private set; }
            public int Count { get; private set; }
            private float _p0, _p1, _pMax, _h0, _h1, _hs, _rootT, _tau, _shear, _amp, _kc, _blend, _slope, _patternCentre, _pitchPeriodic;
            private float[] _levelH = Array.Empty<float>();     // split heights (reference height scale), index 1..L, [L+1] = H0
            private float[] _ts = Array.Empty<float>();         // child thickness at the start of level m (tiling)
            private float[] _te = Array.Empty<float>();         // child thickness at the end of level m
            public float TipThickness { get; private set; }
            public float MinGap { get; private set; }
            public float OverhangDeg { get; private set; }

            public static Lamellae From(OrganicFinSpec s, FinFrame f)
            {
                if (s.RootPitchMm <= 0f || s.RootThicknessMm <= 0f)
                    throw new ArgumentException("RootPitchMm and RootThicknessMm must be > 0.", nameof(s));
                if (s.ThicknessTaper <= 0f || s.ThicknessTaper > 1f)
                    throw new ArgumentException("ThicknessTaper must be in (0, 1].", nameof(s));
                if (s.BranchLevels < 1 || s.BranchLevels > 3)
                    throw new ArgumentException("BranchLevels must be in 1..3.", nameof(s));
                if (!(s.BranchSpreadSlope > 0.05f && s.BranchSpreadSlope <= 1.0f))
                    throw new ArgumentException("BranchSpreadSlope must be in (0.05, 1] (≤ 45° lean).", nameof(s));
                if (s.FinHeightEndMm < 0f || s.RootPitchEndMm < 0f) throw new ArgumentException("FinHeightEndMm / RootPitchEndMm must be >= 0.", nameof(s));

                var l = new Lamellae { _f = f, _s = s };
                int b = Math.Max(1, s.BranchCount);
                int levels = b > 1 ? s.BranchLevels : 1;
                if (Math.Pow(b, levels) > MaxLeaves)
                    throw new ArgumentException($"BranchCount^BranchLevels must not exceed {MaxLeaves}.", nameof(s));
                l.B = b;
                l.Levels = levels;
                l._h0 = s.FinHeightMm;
                l._h1 = s.FinHeightEndMm > 0f ? s.FinHeightEndMm : s.FinHeightMm;
                l._p0 = s.RootPitchMm;
                l._p1 = f.Periodic ? s.RootPitchMm : (s.RootPitchEndMm > 0f ? s.RootPitchEndMm : s.RootPitchMm);
                l._pMax = MathF.Max(l._p0, l._p1);
                l._rootT = s.RootThicknessMm;
                l._tau = MathF.Sqrt(s.ThicknessTaper);
                l._blend = MathF.Max(0f, s.RootBlendMm);
                l._slope = s.BranchSpreadSlope;
                float split = s.SplitHeightMm > 0f ? s.SplitHeightMm : 0.4f * s.FinHeightMm;
                l._hs = Math.Clamp(split, 0.05f * s.FinHeightMm, 0.95f * s.FinHeightMm);

                // thickness cascade: TE_0 = RootT·√τ; TE_m = (TE_{m-1} − (B−1)·gap)/B · τ^(1/(2L))
                float g0 = b > 1 ? MathF.Max(0f, s.BranchGapMm) : 0f;
                float levelTaper = MathF.Pow(s.ThicknessTaper, 0.5f / levels);
                l._ts = new float[levels + 1];
                l._te = new float[levels + 1];
                l._te[0] = s.RootThicknessMm * l._tau;
                l._levelH = new float[levels + 2];
                for (int m = 1; m <= levels; m++)
                {
                    l._levelH[m] = l._hs + (m - 1) * (l._h0 - l._hs) / levels;
                    if (b == 1) { l._ts[m] = l._te[m - 1]; l._te[m] = l._te[m - 1] * levelTaper; continue; }
                    float tc0 = (l._te[m - 1] - (b - 1) * g0) / b;
                    if (tc0 <= 0f)
                        throw new ArgumentException("BranchGapMm is too large for the root thickness / branch count (children would have no material).", nameof(s));
                    float sEnd = l._p0 / MathF.Pow(b, m);
                    if (tc0 + g0 > sEnd + 1e-4f)
                        throw new ArgumentException("RootPitchMm is too small: the children at the split would already overlap the neighbouring lamella.", nameof(s));
                    l._ts[m] = l._te[m - 1] / b;
                    l._te[m] = tc0 * levelTaper;
                }
                l._levelH[levels + 1] = l._h0;
                l.TipThickness = l._te[levels];

                // lateral layout of the root lamellae
                float tipSpacing = l._pMax / MathF.Pow(b, levels);
                float extent = b > 1 ? l._pMax - tipSpacing + l.TipThickness : s.RootThicknessMm;
                extent = MathF.Max(extent, s.RootThicknessMm);
                float a = s.FlowAlignmentDeg * MathF.PI / 180f;
                l._shear = MathF.Tan(a);
                l._amp = MathF.Abs(s.CurvatureAmplitudeMm);
                if (l._amp > 0f && !(s.CurvatureWaveLengthMm > 0f)) throw new ArgumentException("CurvatureWaveLengthMm must be > 0.", nameof(s));
                l._kc = l._amp > 0f ? 2f * MathF.PI / s.CurvatureWaveLengthMm : 0f;
                float drift = MathF.Abs(l._shear) * f.FlowLength;
                if (f.Periodic)
                {
                    LaneLayout lanes = LaneLayout.Create(f, extent, l._p0);
                    l.Count = lanes.Count;
                    l._pitchPeriodic = lanes.Pitch;
                    l._p0 = l._p1 = l._pMax = lanes.Pitch;
                    l._patternCentre = lanes.First;
                }
                else
                {
                    LateralLayout lay = HeatExchangerGeometryOps.Lateral(f.Width, extent, l._pMax, drift + 2f * l._amp);
                    l.Count = lay.Count;
                    // Lateral() reserved `drift` of swing in total: negative shear starts at the far side so the pattern stays inside.
                    l._patternCentre = lay.FirstCentreOffset + l._amp + (l._shear < 0f ? drift : 0f) + 0.5f * (lay.Count - 1) * l._pMax;
                    l.MinGap = lay.EdgeGap;
                }

                // ---- analytic metrics ----
                float scaleMin = f.MinScale(MathF.Max(l._h0, l._h1));
                float pMin = MathF.Min(l._p0, l._p1);
                float meander = l._amp * l._kc + MathF.Abs(l._shear) + (f.Periodic ? 0f : 0.5f * (l.Count - 1) * MathF.Abs(l._p1 - l._p0) / MathF.Max(1e-3f, f.FlowLength));
                float cosMin = l._amp > 0f || s.RootPitchEndMm > 0f ? 1f / MathF.Sqrt(1f + meander * meander) : 1f;
                float gap = (pMin * scaleMin) * cosMin - s.RootThicknessMm;
                for (int m = 1; m <= levels && b > 1; m++)
                    gap = MathF.Min(gap, (pMin / MathF.Pow(b, m)) * scaleMin * cosMin - l._te[m]);
                l.MinGap = f.Periodic ? gap : MathF.Min(l.MinGap, gap);

                float spread = 0f;
                float hRef = MathF.Min(l._h0, l._h1) / l._h0;
                for (int m = 1; m <= levels && b > 1; m++)
                {
                    float sp0 = l._ts[m], sEnd = l._p0 / MathF.Pow(b, m);
                    float levelH = (l._levelH[m + 1] - l._levelH[m]) * hRef;
                    float need = 1.5f * 0.5f * (b - 1) * MathF.Max(0f, sEnd - sp0) / l._slope;
                    float len = MathF.Min(need, levelH);
                    if (len > 1e-6f) spread = MathF.Max(spread, 1.5f * 0.5f * (b - 1) * MathF.Max(0f, MathF.Max(l._p0, l._p1) / MathF.Pow(b, m) - sp0) / len);
                }
                if (f.FlowAlongBuild)
                    l.OverhangDeg = MathF.Atan(meander / scaleMin) * 180f / MathF.PI;
                else if (!f.Periodic && MathF.Abs(Vector3.Dot(f.Env.HeightAxis, f.Env.BuildDirection)) > 0.999f)
                    l.OverhangDeg = MathF.Atan(spread) * 180f / MathF.PI;
                else
                    l.OverhangDeg = float.NaN;
                return l;
            }

            private float Pitch(float s) => _p0 + (_p1 - _p0) * Math.Clamp(s / MathF.Max(1e-3f, _f.FlowLength), 0f, 1f);
            private float Height(float s) => _h0 + (_h1 - _h0) * Math.Clamp(s / MathF.Max(1e-3f, _f.FlowLength), 0f, 1f);

            public Func<Vector3, float> Sdf()
            {
                FinFrame f = _f;
                Func<Vector3, float>? stream = _s.StreamlineOffsetField;
                int n = Count, b = B, levels = Levels;
                bool varH = MathF.Abs(_h1 - _h0) > 1e-5f;
                float eps = MathF.Max(0.05f, 0.25f * HeatExchangerGeometryOps.VoxelSizeMm);
                Vector3 flowAxis = f.Periodic ? (f.Env.FlowDirection.Z >= 0f ? Vector3.UnitZ : -Vector3.UnitZ) : f.FlowAxis;
                float dPds = (_p1 - _p0) / MathF.Max(1e-3f, f.FlowLength);

                return p =>
                {
                    Span<float> offs = stackalloc float[MaxLeaves];
                    FinCoord c = f.Map(p);
                    float hs = Height(c.S);
                    float h0 = Math.Clamp(c.H, 0f, hs) * (_h0 / hs);        // height on the reference (inlet) scale
                    float pitch = Pitch(c.S);
                    float wave = _amp > 0f ? _amp * MathF.Sin(_kc * c.S) : 0f;
                    float slope = _shear + (_amp > 0f ? _amp * _kc * MathF.Cos(_kc * c.S) : 0f);
                    float so = 0f;
                    if (stream != null)
                    {
                        so = stream(p) / c.Scale;
                        slope += (stream(p + eps * flowAxis) - stream(p - eps * flowAxis)) / (2f * eps);
                    }

                    float u = c.T - (_patternCentre + _shear * c.S + wave + so);
                    int k;
                    float v;
                    if (f.Periodic)
                    {
                        k = (int)MathF.Round(u / _pitchPeriodic);
                        v = f.Wrap(u - k * _pitchPeriodic);
                    }
                    else
                    {
                        float kc = u / pitch + 0.5f * (n - 1);
                        k = Math.Clamp((int)MathF.Round(kc), 0, n - 1);
                        v = u - (k - 0.5f * (n - 1)) * pitch;
                        slope += (k - 0.5f * (n - 1)) * dPds;
                    }
                    float cosEff = 1f / MathF.Sqrt(1f + slope * slope * c.Scale * c.Scale);
                    float lat = c.Scale * cosEff;
                    float pitchScale = pitch / _p0;

                    float d;
                    if (h0 <= _hs || b == 1)
                    {
                        float t = h0 <= _hs
                            ? _rootT * (1f + (_tau - 1f) * (h0 / _hs))
                            : Lerp(_ts[1], _te[1], (h0 - _levelH[1]) / MathF.Max(1e-4f, _levelH[2] - _levelH[1]));
                        d = MathF.Abs(v) * lat - 0.5f * t;
                    }
                    else
                    {
                        int lvl = 1;
                        while (lvl < levels && h0 >= _levelH[lvl + 1]) lvl++;
                        float tl = Lerp(_ts[lvl], _te[lvl], (h0 - _levelH[lvl]) / MathF.Max(1e-4f, _levelH[lvl + 1] - _levelH[lvl]));
                        // children offsets of all completed / active levels
                        int count = 1;
                        offs[0] = 0f;
                        for (int m = 1; m <= lvl; m++)
                        {
                            float sp0 = _ts[m], sEnd = pitchScale * _p0 / MathF.Pow(b, m);
                            float levelLen = _levelH[m + 1] - _levelH[m];
                            float len = MathF.Min(levelLen, 1.5f * 0.5f * (b - 1) * MathF.Max(0f, sEnd - sp0) / _slope);
                            float sp = sp0 + (sEnd - sp0) * HeatExchangerGeometryOps.Smoothstep((h0 - _levelH[m]) / MathF.Max(1e-4f, len));
                            for (int i = count - 1; i >= 0; i--)
                                for (int j = b - 1; j >= 0; j--)
                                    offs[i * b + j] = offs[i] + (j - 0.5f * (b - 1)) * sp;
                            count *= b;
                        }
                        d = float.PositiveInfinity;
                        for (int i = 0; i < count; i++)
                        {
                            float di = MathF.Abs(v - offs[i]) * lat - 0.5f * tl;
                            d = float.IsPositiveInfinity(d) ? di : HeatExchangerGeometryOps.SmoothMin(d, di, _blend);
                        }
                    }

                    if (varH) d = MathF.Max(d, c.H - hs);
                    return HeatExchangerGeometryOps.SmoothMin(d, c.H, _blend);
                };
            }
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

        // ---- SpatiallyGradedField ---------------------------------------------------------------------
        /// <summary>
        /// Implicit phase-field lamellae φ(s, t, h): lamella centre surfaces are integer level sets of
        /// φ = ∫ scale·dt / pitch(s, t, h) (3D pitch field). The fin index set is fixed for the whole field (pop-free: no fin
        /// appears or vanishes), the phase is renormalised per (s, h) column so the outermost fins keep the side gap, and the
        /// local wall thickness is exact via the gradient normalisation |φ − k| / |∇φ|. Periodic envelopes use an integer fin count.
        /// </summary>
        private sealed class GradedField
        {
            private readonly OrganicFinSpec _s;
            private readonly FinFrame _f;
            private int _ns, _nt, _nh;
            private float _ds, _dt, _dh, _hMax;
            private float[] _phi = Array.Empty<float>();
            public int FinCount { get; private set; }
            public float OverhangDeg { get; private set; } = float.NaN;

            private GradedField(OrganicFinSpec s, FinFrame f)
            {
                _s = s;
                _f = f;
            }

            public static GradedField Create(OrganicFinSpec s, FinFrame f, float resolution)
            {
                if (s.GradientMode == GradientMode.Field && (s.PitchField == null || s.ThicknessField == null))
                    throw new ArgumentException("GradientMode.Field needs PitchField and ThicknessField delegates.", nameof(s));
                var g = new GradedField(s, f);
                g.BuildTable(resolution);
                return g;
            }

            private float Fraction(FinCoord c) => _s.GradientMode switch
            {
                GradientMode.Linear => c.S / _f.FlowLength,
                GradientMode.CenterRadial => _f.Periodic ? c.S / _f.FlowLength : MathF.Abs(c.T - 0.5f * _f.Width) / (0.5f * _f.Width),
                _ => 0f
            };

            public float Pitch(Vector3 p, FinCoord c)
            {
                float pitch = _s.GradientMode == GradientMode.Field ? _s.PitchField!(p) : Lerp(_s.PitchStartMm, _s.PitchEndMm, Fraction(c));
                if (!(pitch > 1e-3f)) throw new InvalidOperationException($"Pitch field returned a non-positive value ({pitch}) at {p}.");
                return pitch;
            }

            public float Thickness(Vector3 p, FinCoord c)
            {
                float t = _s.GradientMode == GradientMode.Field ? _s.ThicknessField!(p) : Lerp(_s.ThicknessStartMm, _s.ThicknessEndMm, Fraction(c));
                if (!(t > 1e-3f)) throw new InvalidOperationException($"Thickness field returned a non-positive value ({t}) at {p}.");
                return t;
            }

            private int Idx(int i, int j, int k) => (k * _ns + i) * _nt + j;

            private void BuildTable(float res)
            {
                _hMax = MathF.Max(_s.FinHeightMm, 1e-3f);
                _ns = Math.Max(2, (int)MathF.Ceiling(_f.FlowLength / res) + 1);
                _nt = Math.Max(3, (int)MathF.Ceiling(_f.Width / res) + 1);
                _nh = _s.GradientMode == GradientMode.Field ? Math.Max(2, (int)MathF.Ceiling(_hMax / MathF.Max(res, 1f)) + 1) : 2;
                _ds = _f.FlowLength / (_ns - 1);
                _dt = _f.Width / (_nt - 1);
                _dh = _hMax / (_nh - 1);
                _phi = new float[_ns * _nt * _nh];
                var lo = new float[_ns * _nh];
                var hi = new float[_ns * _nh];
                var tot = new float[_ns * _nh];
                int jc = (_nt - 1) / 2;
                float tc = jc * _dt;

                for (int k = 0; k < _nh; k++)
                for (int i = 0; i < _ns; i++)
                {
                    float s = i * _ds, h = k * _dh;
                    double acc = 0.0;
                    Vector3 p0 = _f.World(s, 0f, h);
                    FinCoord c0 = new(s, 0f, h, _f.Periodic ? (_f.Inward ? _f.RefRadius - h : _f.RefRadius + h) / _f.RefRadius : 1f);
                    double prevInv = c0.Scale / Pitch(p0, c0);
                    _phi[Idx(i, 0, k)] = 0f;
                    for (int j = 1; j < _nt; j++)
                    {
                        float t = j * _dt;
                        FinCoord cj = c0 with { T = t };
                        double inv = cj.Scale / Pitch(_f.World(s, t, h), cj);
                        acc += 0.5 * (inv + prevInv) * _dt;
                        _phi[Idx(i, j, k)] = (float)acc;
                        prevInv = inv;
                    }
                    float phiC = _phi[Idx(i, jc, k)];
                    for (int j = 0; j < _nt; j++) _phi[Idx(i, j, k)] -= phiC;
                    tot[k * _ns + i] = (float)acc;

                    if (!_f.Periodic)
                    {
                        // fin centrelines keep a full wall + gap distance from the side walls
                        FinCoord cl = c0, ch = c0 with { T = _f.Width };
                        Vector3 pl = _f.World(s, 0f, h), ph = _f.World(s, _f.Width, h);
                        float tLo = Thickness(pl, cl), pLo = Pitch(pl, cl), tHi = Thickness(ph, ch), pHi = Pitch(ph, ch);
                        float yLo = 0.5f * tLo + MathF.Max(0f, pLo - tLo);
                        float yHi = _f.Width - 0.5f * tHi - MathF.Max(0f, pHi - tHi);
                        lo[k * _ns + i] = SampleT(i, k, yLo);
                        hi[k * _ns + i] = SampleT(i, k, yHi);
                    }
                }

                if (_f.Periodic)
                {
                    float minTot = float.PositiveInfinity;
                    foreach (float v in tot) minTot = MathF.Min(minTot, v);
                    int nFins = Math.Max(2, (int)MathF.Floor(minTot + 1e-3f));
                    FinCount = nFins;
                    for (int k = 0; k < _nh; k++)
                    for (int i = 0; i < _ns; i++)
                    {
                        float scale = nFins / tot[k * _ns + i];
                        float off = _phi[Idx(i, 0, k)];
                        for (int j = 0; j < _nt; j++) _phi[Idx(i, j, k)] = (_phi[Idx(i, j, k)] - off) * scale + 0.5f;
                    }
                }
                else
                {
                    // pop-free: one fixed fin set for the whole field, renormalised per column to span [lo, hi]
                    float minSpan = float.PositiveInfinity;
                    for (int q = 0; q < lo.Length; q++) minSpan = MathF.Min(minSpan, hi[q] - lo[q]);
                    if (minSpan < -1e-3f) throw new ArgumentException("SpatiallyGradedField: the channel is too narrow for a single fin with side gaps.", nameof(_s));
                    int intervals = Math.Max(0, (int)MathF.Floor(minSpan + 1e-3f));
                    FinCount = intervals + 1;
                    for (int k = 0; k < _nh; k++)
                    for (int i = 0; i < _ns; i++)
                    {
                        float l = lo[k * _ns + i], hgh = hi[k * _ns + i];
                        float scale = intervals > 0 ? intervals / MathF.Max(1e-4f, hgh - l) : 1f;
                        float shift = intervals > 0 ? l : 0.5f * (l + hgh);
                        for (int j = 0; j < _nt; j++) _phi[Idx(i, j, k)] = (_phi[Idx(i, j, k)] - shift) * scale;
                    }
                }

                // max lean of the fin surfaces against the build direction (box frames, height = build)
                if (!_f.Periodic && MathF.Abs(Vector3.Dot(_f.Env.HeightAxis, _f.Env.BuildDirection)) > 0.999f)
                {
                    float maxLean = 0f;
                    for (int k = 0; k < _nh; k++)
                    for (int i = 0; i < _ns; i++)
                    for (int j = 0; j < _nt; j++)
                    {
                        (float _, float gs, float gt, float gh) = Phase(i * _ds, j * _dt, k * _dh);
                        float horiz = MathF.Sqrt(gs * gs + gt * gt);
                        if (horiz > 1e-6f) maxLean = MathF.Max(maxLean, MathF.Abs(gh) / horiz);
                    }
                    OverhangDeg = MathF.Atan(maxLean) * 180f / MathF.PI;
                }
            }

            private float SampleT(int i, int k, float t)
            {
                float ft = Math.Clamp(t / _dt, 0f, _nt - 1.0001f);
                int j = (int)ft;
                float w = ft - j;
                return _phi[Idx(i, j, k)] * (1f - w) + _phi[Idx(i, j + 1, k)] * w;
            }

            /// <summary>Trilinear phase and its frame derivatives (∂/∂s, ∂/∂t, ∂/∂h).</summary>
            private (float Phi, float Gs, float Gt, float Gh) Phase(float s, float t, float h)
            {
                float fs = Math.Clamp(s / _ds, 0f, _ns - 1.0001f);
                float ft = Math.Clamp(t / _dt, 0f, _nt - 1.0001f);
                float fh = Math.Clamp(h / _dh, 0f, _nh - 1.0001f);
                int i = (int)fs, j = (int)ft, k = (int)fh;
                float a = fs - i, b = ft - j, c = fh - k;
                float v000 = _phi[Idx(i, j, k)], v010 = _phi[Idx(i, j + 1, k)], v100 = _phi[Idx(i + 1, j, k)], v110 = _phi[Idx(i + 1, j + 1, k)];
                float v001 = _phi[Idx(i, j, k + 1)], v011 = _phi[Idx(i, j + 1, k + 1)], v101 = _phi[Idx(i + 1, j, k + 1)], v111 = _phi[Idx(i + 1, j + 1, k + 1)];
                float b0 = v000 * (1 - a) * (1 - b) + v100 * a * (1 - b) + v010 * (1 - a) * b + v110 * a * b;
                float b1 = v001 * (1 - a) * (1 - b) + v101 * a * (1 - b) + v011 * (1 - a) * b + v111 * a * b;
                float phi = b0 * (1 - c) + b1 * c;
                float gs0 = (v100 - v000) * (1 - b) + (v110 - v010) * b, gs1 = (v101 - v001) * (1 - b) + (v111 - v011) * b;
                float gt0 = (v010 - v000) * (1 - a) + (v110 - v100) * a, gt1 = (v011 - v001) * (1 - a) + (v111 - v101) * a;
                return (phi, (gs0 * (1 - c) + gs1 * c) / _ds, (gt0 * (1 - c) + gt1 * c) / _dt, (b1 - b0) / _dh);
            }

            private float Distance(FinCoord c, out float grad)
            {
                (float phi, float gs, float gt, float gh) = Phase(c.S, c.T, c.H);
                float gtp = gt / c.Scale;
                grad = MathF.Max(1e-4f, MathF.Sqrt(gs * gs + gtp * gtp + gh * gh));
                float k = MathF.Round(phi);
                if (!_f.Periodic) k = Math.Clamp(k, 0f, FinCount - 1);
                return MathF.Abs(phi - k) / grad;
            }

            public (float Wall, float Gap) SampleMetrics()
            {
                float wall = float.PositiveInfinity, gap = float.PositiveInfinity;
                int hs = Math.Max(3, _nh);
                for (int kk = 0; kk < hs; kk++)
                for (int i = 0; i < _ns; i += Math.Max(1, _ns / 24))
                for (int j = 0; j < _nt; j += Math.Max(1, _nt / 24))
                {
                    float s = i * _ds, t = j * _dt, h = _hMax * kk / (hs - 1);
                    Vector3 p = _f.World(s, t, h);
                    FinCoord c = _f.Map(p);
                    float th = Thickness(p, c);
                    Distance(c, out float grad);
                    wall = MathF.Min(wall, th);
                    gap = MathF.Min(gap, 1f / grad - th);
                }
                if (!_f.Periodic)
                {
                    // side gap reserved by construction: min(pitch − t) at the walls
                    for (int i = 0; i < _ns; i += Math.Max(1, _ns / 24))
                    for (int kk = 0; kk < hs; kk++)
                    for (int side = 0; side < 2; side++)
                    {
                        float t = side == 0 ? 0f : _f.Width, h = _hMax * kk / (hs - 1);
                        Vector3 p = _f.World(i * _ds, t, h);
                        FinCoord c = _f.Map(p);
                        gap = MathF.Min(gap, MathF.Max(0f, Pitch(p, c) - Thickness(p, c)));
                    }
                }
                return (wall, gap);
            }

            public Func<Vector3, float> Sdf()
            {
                float blend = MathF.Max(0f, _s.RootBlendMm);
                return p =>
                {
                    FinCoord c = _f.Map(p);
                    float d = Distance(c, out _) - 0.5f * Thickness(p, c);
                    return HeatExchangerGeometryOps.SmoothMin(d, c.H, blend);
                };
            }
        }

        // ---- TpmsHybrid -------------------------------------------------------------------------------
        private static float TpmsField(TpmsKind kind, float x, float y, float z)
        {
            float sx = MathF.Sin(x), cx = MathF.Cos(x), sy = MathF.Sin(y), cy = MathF.Cos(y), sz = MathF.Sin(z), cz = MathF.Cos(z);
            switch (kind)
            {
                case TpmsKind.Gyroid:
                    return sx * cy + sy * cz + sz * cx;
                case TpmsKind.SchwarzD:
                    return sx * sy * sz + sx * cy * cz + cx * sy * cz + cx * cy * sz;
                default:
                {
                    float s2x = MathF.Sin(2f * x), s2y = MathF.Sin(2f * y), s2z = MathF.Sin(2f * z);
                    float c2x = MathF.Cos(2f * x), c2y = MathF.Cos(2f * y), c2z = MathF.Cos(2f * z);
                    return 1.1f * (s2x * cy * sz + s2y * cz * sx + s2z * cx * sy)
                         - 0.2f * (c2x * c2y + c2y * c2z + c2z * c2x)
                         - 0.4f * (c2x + c2y + c2z);
                }
            }
        }

        /// <summary>
        /// Gradient-normalised TPMS sheet core: cell coordinates are graded along the flow (exact ∫ds/c(s)) or by a 3D cell-size
        /// field, stretched along the build axis (steeper sheets → less overhang), vertically anchored (the build-axis cell coordinate
        /// is blended to the wall slice) near every vertical cut (open lateral sides, header planes, cylindrical fin tips) so the
        /// cut bands run straight down to the heated wall (no floating sheet ends), rounded into the headers (smooth max) and
        /// filleted into the heated wall (smooth min).
        /// </summary>
        private sealed class Tpms
        {
            private OrganicFinSpec _s = null!;
            private FinFrame _f = null!;
            private float _s0, _s1, _w0, _w1, _hdrLo, _hdrHi, _anchor, _blendHdr, _cellT;
            private int _vertical;              // frame axis aligned with the build direction: 0 = s, 1 = t, 2 = h, -1 = none
            public float Stretch { get; private set; }

            public static Tpms From(OrganicFinSpec s, FinFrame f)
            {
                if (s.CellSizeMm <= 0f) throw new ArgumentException("CellSizeMm must be > 0.", nameof(s));
                if (s.WallThicknessMm <= 0f) throw new ArgumentException("WallThicknessMm must be > 0.", nameof(s));
                if (s.HeaderLengthMm < 0f || s.HeaderBlendMm < 0f) throw new ArgumentException("HeaderLengthMm / HeaderBlendMm must be >= 0.", nameof(s));
                var t = new Tpms { _s = s, _f = f };
                t._s0 = s.CellSizeMm;
                t._s1 = s.CellSizeEndMm > 0f ? s.CellSizeEndMm : s.CellSizeMm;
                t._w0 = s.WallThicknessMm;
                t._w1 = s.WallThicknessTipMm > 0f ? s.WallThicknessTipMm : s.WallThicknessMm;
                t.Stretch = s.CellStretchAlongBuild > 0f ? s.CellStretchAlongBuild : AutoStretch;
                if (t.Stretch < 1f) throw new ArgumentException("CellStretchAlongBuild must be >= 1 (or 0 = automatic).", nameof(s));

                Vector3 b = f.Env.BuildDirection;
                if (f.Periodic)
                    t._vertical = MathF.Abs(b.Z) > 0.999f ? 0 : -1;
                else
                {
                    Vector3 w = f.Env.HeightAxis, u = f.FlowAxis, v = Vector3.Cross(w, u);
                    float du = MathF.Abs(Vector3.Dot(u, b)), dv = MathF.Abs(Vector3.Dot(v, b)), dw = MathF.Abs(Vector3.Dot(w, b));
                    t._vertical = dw > 0.999f ? 2 : du > 0.999f ? 0 : dv > 0.999f ? 1 : -1;
                }
                if (t._vertical < 0) t.Stretch = 1f;

                float hdr = MathF.Max(0f, s.HeaderLengthMm);
                // flow along the build axis: a header at the bed end would leave the core floating → only the upper header is kept
                bool bedAtInlet = t._vertical == 0 && Vector3.Dot(f.Periodic ? f.Env.FlowDirection : f.FlowAxis, b) > 0f;
                bool bedAtOutlet = t._vertical == 0 && !bedAtInlet;
                t._hdrLo = bedAtInlet ? 0f : hdr;
                t._hdrHi = bedAtOutlet ? 0f : hdr;
                t._blendHdr = s.HeaderBlendMm;
                t._anchor = MathF.Max(s.HeaderBlendMm, 0.5f * MathF.Min(t._s0, t._s1));
                t._cellT = f.Periodic ? f.Width / MathF.Max(1f, MathF.Round(f.Width / t._s0)) : 0f;
                return t;
            }

            public (float Wall, float Gap) SampleMetrics()
            {
                float wall = MathF.Min(_w0, _w1), wallMax = MathF.Max(_w0, _w1);
                float cell = MathF.Min(_s0, _s1);
                float scaleMin = _f.MinScale(_s.FinHeightMm);
                if (_s.CellSizeField != null || _s.WallThicknessField != null)
                {
                    for (int i = 0; i <= 8; i++)
                    for (int j = 0; j <= 8; j++)
                    for (int k = 0; k <= 4; k++)
                    {
                        Vector3 p = _f.World(_f.FlowLength * i / 8f, _f.Width * j / 8f, _s.FinHeightMm * k / 4f);
                        if (_s.CellSizeField != null) cell = MathF.Min(cell, _s.CellSizeField(p));
                        if (_s.WallThicknessField != null)
                        {
                            float w = _s.WallThicknessField(p);
                            wall = MathF.Min(wall, w);
                            wallMax = MathF.Max(wallMax, w);
                        }
                    }
                }
                if (!(cell > 0f) || !(wall > 0f)) throw new ArgumentException("CellSizeField / WallThicknessField must stay > 0.", nameof(_s));
                return (wall, cell * scaleMin / AreaDensity(_s.TpmsKind) - wallMax);
            }

            private float Cell(Vector3 p, float s)
            {
                if (_s.CellSizeField != null) return MathF.Max(1e-2f, _s.CellSizeField(p));
                return MathF.Max(1e-3f, _s0 + (_s1 - _s0) * Math.Clamp(s / _f.FlowLength, 0f, 1f));
            }

            private float Field(Vector3 p)
            {
                FinCoord c = _f.Map(p);
                float twoPi = 2f * MathF.PI;
                float ls = Math.Clamp(c.S, 0f, _f.FlowLength);
                float cell = Cell(p, ls);
                float qs;
                if (_s.CellSizeField == null && MathF.Abs(_s1 - _s0) > 1e-5f)
                {
                    float slope = (_s1 - _s0) / _f.FlowLength;
                    qs = MathF.Log(cell / _s0) / slope;                      // ∫ ds / c(s)
                }
                else qs = ls / cell;
                float qt = _f.Periodic ? c.T / _cellT : (c.T - 0.5f * _f.Width) / cell;
                float qh = c.H / cell;
                // build-axis stretch
                if (_vertical == 0) qs /= Stretch;
                else if (_vertical == 1) qt /= Stretch;
                else if (_vertical == 2) qh /= Stretch;

                // vertical anchoring near vertical cuts: blend the build-axis coordinate towards the wall / bed slice
                float beta = Anchor(c);
                if (beta > 0f)
                {
                    float keep = 1f - beta;
                    if (_vertical == 2) qh *= keep;
                    else if (_vertical == 0) qs *= keep;
                    else if (_vertical == 1) qt *= keep;
                }
                return TpmsField(_s.TpmsKind, twoPi * qs, twoPi * qt, twoPi * qh);
            }

            /// <summary>Anchoring weight (0 inside, → 1 at a vertical cut) of the sheet near cuts whose normal is horizontal.</summary>
            private float Anchor(FinCoord c)
            {
                if (_vertical < 0 || _anchor <= 1e-4f) return 0f;
                float dist = float.PositiveInfinity;
                if (_vertical == 2)
                {
                    if (!_f.Periodic) dist = MathF.Min(dist, MathF.Min(c.T, _f.Width - c.T));       // open lateral sides
                    dist = MathF.Min(dist, MathF.Min(MathF.Abs(c.S - _hdrLo), MathF.Abs(_f.FlowLength - _hdrHi - c.S)));   // header / port planes
                }
                else if (_vertical == 0)
                {
                    dist = MathF.Min(dist, MathF.Abs(_s.FinHeightMm - c.H));                          // fin-tip surface (cylinder) / lid side
                    if (!_f.Periodic) dist = MathF.Min(dist, MathF.Min(c.T, _f.Width - c.T));
                }
                else
                {
                    dist = MathF.Min(dist, MathF.Min(MathF.Abs(c.S - _hdrLo), MathF.Abs(_f.FlowLength - _hdrHi - c.S)));
                    dist = MathF.Min(dist, MathF.Abs(_s.FinHeightMm - c.H));
                }
                return HeatExchangerGeometryOps.Smoothstep(1f - dist / _anchor);
            }

            private float Wall(Vector3 p, FinCoord c)
            {
                if (_s.WallThicknessField != null) return MathF.Max(1e-3f, _s.WallThicknessField(p));
                return _w0 + (_w1 - _w0) * Math.Clamp(c.H / _s.FinHeightMm, 0f, 1f);
            }

            public Func<Vector3, float> Sdf()
            {
                float eps = MathF.Max(0.05f, 0.25f * HeatExchangerGeometryOps.VoxelSizeMm);
                float blend = MathF.Max(0f, _s.RootBlendMm);
                // Sub-voxel tie-breaker avoids exact SDF midpoint ties on voxel faces when BoolSubtracting the TPMS sheet from the flow region.
                float tieBreak = 1e-2f * HeatExchangerGeometryOps.VoxelSizeMm;
                bool headers = _hdrLo > 0f || _hdrHi > 0f;
                return p =>
                {
                    float f = Field(p);
                    float gx = (Field(p + new Vector3(eps, 0, 0)) - Field(p - new Vector3(eps, 0, 0))) / (2f * eps);
                    float gy = (Field(p + new Vector3(0, eps, 0)) - Field(p - new Vector3(0, eps, 0))) / (2f * eps);
                    float gz = (Field(p + new Vector3(0, 0, eps)) - Field(p - new Vector3(0, 0, eps))) / (2f * eps);
                    float grad = MathF.Max(1e-3f, MathF.Sqrt(gx * gx + gy * gy + gz * gz));
                    FinCoord c = _f.Map(p);
                    float sheet = MathF.Abs(f) / grad - 0.5f * Wall(p, c);
                    if (headers)
                    {
                        float cut = MathF.Max(_hdrLo + tieBreak - c.S, c.S - (_f.FlowLength - _hdrHi - tieBreak));
                        sheet = HeatExchangerGeometryOps.SmoothMax(sheet, cut, 0.5f * _blendHdr);
                    }
                    return HeatExchangerGeometryOps.SmoothMin(sheet, c.H, blend);
                };
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Dual-fluid core
        // ------------------------------------------------------------------------------------------------
        private readonly struct LayerGeometry
        {
            public float ChannelWidth { get; init; }
            public float ZFloor { get; init; }
            public float ZEave { get; init; }
            public float RoofSlope { get; init; }

            public static LayerGeometry From(DualFluidSpec s)
            {
                FinEnvelopeSpec e = s.Envelope;
                if (s.LayerCount < 2) throw new ArgumentException("LayerCount must be >= 2.", nameof(s));
                float w = (e.SizeMm.Y - 2f * s.OuterWallThicknessMm - (s.LayerCount - 1) * s.SeparatorThicknessMm) / s.LayerCount;
                if (w <= 0f) throw new ArgumentException("Envelope is too narrow for the requested layers / walls.", nameof(s));
                float k = MathF.Tan((90f - s.RoofOverhangDeg) * MathF.PI / 180f);       // roof rise per lateral mm
                float zFloor = e.Origin.Z + e.BaseplateThicknessMm;
                float zApex = e.Origin.Z + e.SizeMm.Z - s.OuterWallThicknessMm;
                float zEave = zApex - 0.5f * w * k;
                if (zEave < zFloor + 0.25f * w)
                    throw new ArgumentException("Envelope height is too small for pointed-arch layers (increase SizeMm.Z or reduce the layer width).", nameof(s));
                return new LayerGeometry { ChannelWidth = w, ZFloor = zFloor, ZEave = zEave, RoofSlope = k };
            }
        }

        private readonly struct CoaxGeometry
        {
            public float ColdInner { get; init; }
            public float ColdOuter { get; init; }

            public static CoaxGeometry From(DualFluidSpec s)
            {
                FinEnvelopeSpec e = s.Envelope;
                if (s.HotRadiusMm <= 0f) throw new ArgumentException("HotRadiusMm must be > 0.", nameof(s));
                float ci = s.HotRadiusMm + s.SeparatorThicknessMm;
                float co = e.OuterRadiusMm - s.OuterWallThicknessMm;
                if (co <= ci) throw new ArgumentException("Cold annulus has no width: increase OuterRadiusMm or reduce wall/separator/hot radius.", nameof(s));
                if (e.LengthMm <= s.SupportRibLengthMm && s.SupportRibCount > 0)
                    throw new ArgumentException("Envelope length must exceed the support rib length.", nameof(s));
                return new CoaxGeometry { ColdInner = ci, ColdOuter = co };
            }
        }

        /// <summary>
        /// Builds two separated fluid domains (<c>hot</c> / <c>cold</c>) in a solid core. The solid separator wall
        /// (<see cref="DualFluidSpec.SeparatorThicknessMm"/>) is carved out of an intact solid block, i.e. it exists by construction;
        /// the assembler additionally verifies it with the dilation leak gate.
        /// </summary>
        public static HeatExchangerGeometry BuildDualFluidCore(DualFluidSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            return spec.Layout switch
            {
                DualFluidLayout.AlternatingLayers => BuildLayers(spec, nominal),
                DualFluidLayout.Coaxial => BuildCoaxial(spec, nominal),
                _ => DualTpms.From(spec).Build(nominal)
            };
        }

        private static HeatExchangerGeometry BuildLayers(DualFluidSpec s, FinNominalMetrics nominal)
        {
            FinEnvelopeSpec e = s.Envelope;
            LayerGeometry g = LayerGeometry.From(s);
            float vox = HeatExchangerGeometryOps.VoxelSizeMm;
            float ext = 4f * vox;
            (Vector3 bmin, Vector3 bmax) = e.Bounds;
            float hw = 0.5f * g.ChannelWidth;
            float k = g.RoofSlope;
            float inv = 1f / MathF.Sqrt(1f + k * k);

            Voxels solid = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
            using Voxels slab = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);

            Voxels hot = new();
            Voxels cold = new();
            for (int layer = 0; layer < s.LayerCount; layer++)
            {
                float yc = e.Origin.Y + s.OuterWallThicknessMm + hw + layer * (g.ChannelWidth + s.SeparatorThicknessMm);
                Vector3 smin = new(bmin.X - ext, yc - hw - vox, g.ZFloor - vox);
                Vector3 smax = new(bmax.X + ext, yc + hw + vox, g.ZEave + hw * k + vox);
                using Voxels slot = HeatExchangerGeometryOps.RenderSdf(p =>
                {
                    float dy = MathF.Abs(p.Y - yc);
                    // pointed (gable) roof with faces at RoofOverhangDeg from the build direction → self-supporting with margin
                    return MathF.Max(MathF.Max(g.ZFloor - p.Z, dy - hw), (p.Z - g.ZEave - hw * k + dy * k) * inv);
                }, smin, smax);
                solid.BoolSubtract(slot);
                (layer % 2 == 0 ? hot : cold).BoolAdd(slot);

                DualFluidInternalFinSpec? finSpec = layer % 2 == 0 ? s.InternalHotFins : s.InternalColdFins;
                if (finSpec != null && finSpec.Kind != DualFluidInternalFinKind.None)
                {
                    using Voxels fins = InternalFins.RenderLayerFins(finSpec, e, yc, hw, g, vox);
                    solid.BoolAdd(fins);
                    (layer % 2 == 0 ? hot : cold).BoolSubtract(fins);
                }
            }

            hot.BoolIntersect(slab);
            cold.BoolIntersect(slab);

            bool counter = s.Counterflow;
            var geometry = new HeatExchangerGeometry(e, solid, new[]
            {
                new FluidDomain("hot", hot, EnvelopeFace.XMin, EnvelopeFace.XMax),
                new FluidDomain("cold", cold, counter ? EnvelopeFace.XMax : EnvelopeFace.XMin, counter ? EnvelopeFace.XMin : EnvelopeFace.XMax)
            }, nominal, hasHeatedBase: false)
            { WallProbeDepthMm = s.OuterWallThicknessMm + 2f * vox };
            FillInternalFinPockets(s, geometry);
            return geometry;
        }

        /// <summary>
        /// Internal ribs / pins can pinch off sub-voxel fluid fragments against roofs, floors and support ribs; such dead pockets
        /// (trapped powder, spurious extra CFD regions) are converted to solid by construction.
        /// </summary>
        private static void FillInternalFinPockets(DualFluidSpec s, HeatExchangerGeometry geometry)
        {
            bool fins = s.InternalHotFins is { Kind: not DualFluidInternalFinKind.None } || s.InternalColdFins is { Kind: not DualFluidInternalFinKind.None };
            if (!fins) return;
            foreach (FluidDomain d in geometry.Domains)
                HeatExchangerGeometryOps.FillDisconnectedFluid(geometry.Envelope, geometry.Solid, d);
        }

        private static HeatExchangerGeometry BuildCoaxial(DualFluidSpec s, FinNominalMetrics nominal)
        {
            FinEnvelopeSpec e = s.Envelope;
            CoaxGeometry g = CoaxGeometry.From(s);
            float vox = HeatExchangerGeometryOps.VoxelSizeMm;
            float ext = 4f * vox;
            (Vector3 bmin, Vector3 bmax) = e.Bounds;
            Vector3 c = e.Origin;
            float z0 = e.Origin.Z, z1 = e.Origin.Z + e.LengthMm;
            float ro = e.OuterRadiusMm, rh = s.HotRadiusMm;
            float ribLen = s.SupportRibLengthMm, ribHalf = 0.5f * s.SupportRibThicknessMm;
            int nRib = s.SupportRibCount;
            float sector = nRib > 0 ? 2f * MathF.PI / nRib : 0f;

            float Radius(Vector3 p) => MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));

            Voxels solid = HeatExchangerGeometryOps.RenderSdf(
                p => HeatExchangerGeometryOps.Box2(Radius(p) - ro, MathF.Max(z0 - p.Z, p.Z - z1)), bmin, bmax);

            Vector3 emin = new(bmin.X, bmin.Y, z0 - ext), emax = new(bmax.X, bmax.Y, z1 + ext);
            Voxels hot = HeatExchangerGeometryOps.RenderSdf(p => Radius(p) - rh, emin, emax);
            Voxels cold = HeatExchangerGeometryOps.RenderSdf(p =>
            {
                float r = Radius(p);
                float annulus = MathF.Max(g.ColdInner - r, r - g.ColdOuter);
                if (nRib == 0) return annulus;
                float theta = MathF.Atan2(p.Y - c.Y, p.X - c.X);
                float dth = theta % sector;
                if (dth > 0.5f * sector) dth -= sector;
                else if (dth < -0.5f * sector) dth += sector;
                float plate = MathF.Abs(MathF.Sin(MathF.Min(MathF.Abs(dth), 0.5f * MathF.PI))) * r - ribHalf;
                float endZ = (p.Z - z0) - ribLen;     // < 0 inside the rib zone at the bottom (print-bed) end
                float rib = MathF.Max(plate, endZ);
                return MathF.Max(annulus, -rib);
            }, emin, emax);

            solid.BoolSubtract(hot);
            solid.BoolSubtract(cold);

            // internal fins: hot bore ribs grow inwards from the separator, cold ribs span the annulus
            if (s.InternalColdFins is { Kind: not DualFluidInternalFinKind.None } cf)
            {
                using Voxels fins = InternalFins.RenderCoaxFins(cf, e, g.ColdInner, g.ColdOuter, bore: false, MathF.Min(0.45f * s.SeparatorThicknessMm, 2f * vox), MathF.Min(0.45f * s.OuterWallThicknessMm, 2f * vox));
                solid.BoolAdd(fins);
                cold.BoolSubtract(fins);
            }
            if (s.InternalHotFins is { Kind: not DualFluidInternalFinKind.None } hf)
            {
                using Voxels fins = InternalFins.RenderCoaxFins(hf, e, 0f, rh, bore: true, 0f, MathF.Min(0.45f * s.SeparatorThicknessMm, 2f * vox));
                solid.BoolAdd(fins);
                hot.BoolSubtract(fins);
            }

            // trim both fluids to the exact (planar) end faces of the envelope
            using Voxels slabExact = HeatExchangerGeometryOps.RenderSdf(
                p => MathF.Max(z0 - p.Z, p.Z - z1), new Vector3(bmin.X, bmin.Y, z0), new Vector3(bmax.X, bmax.Y, z1));
            hot.BoolIntersect(slabExact);
            cold.BoolIntersect(slabExact);

            bool counter = s.Counterflow;
            var geometry = new HeatExchangerGeometry(e, solid, new[]
            {
                new FluidDomain("hot", hot, EnvelopeFace.ZMin, EnvelopeFace.ZMax),
                new FluidDomain("cold", cold, counter ? EnvelopeFace.ZMax : EnvelopeFace.ZMin, counter ? EnvelopeFace.ZMin : EnvelopeFace.ZMax)
            }, nominal, hasHeatedBase: false)
            { WallProbeDepthMm = s.OuterWallThicknessMm + 2f * vox };
            FillInternalFinPockets(s, geometry);
            return geometry;
        }

        // ---- internal fins of the dual-fluid channels ---------------------------------------------------
        private static class InternalFins
        {
            private static void Validate(DualFluidInternalFinSpec f)
            {
                if (!(f.PitchMm > 0f) || !(f.ThicknessMm > 0f)) throw new ArgumentException("Internal fins need PitchMm > 0 and ThicknessMm > 0.", nameof(f));
                if (f.ThicknessMm >= f.PitchMm) throw new ArgumentException("Internal fin ThicknessMm must be smaller than PitchMm.", nameof(f));
                if (f.WaveLengthMm <= 0f) throw new ArgumentException("Internal fin WaveLengthMm must be > 0.", nameof(f));
            }

            public static (float Wall, float Gap) LayerMetrics(DualFluidInternalFinSpec? f, float channelWidth, float wall, float gap)
            {
                if (f == null || f.Kind == DualFluidInternalFinKind.None) return (wall, gap);
                Validate(f);
                float amp = f.Kind == DualFluidInternalFinKind.PinArray ? 0f : MathF.Abs(f.AmplitudeMm);
                LateralLayout lay = HeatExchangerGeometryOps.Lateral(channelWidth - 2f * amp, f.ThicknessMm, f.PitchMm);
                float slope = 2f * MathF.PI * amp / f.WaveLengthMm;
                float g = MathF.Min(f.PitchMm - f.ThicknessMm, lay.EdgeGap) / MathF.Sqrt(1f + slope * slope);
                return (MathF.Min(wall, f.ThicknessMm), MathF.Min(gap, g));
            }

            public static (float Wall, float Gap) CoaxMetrics(DualFluidInternalFinSpec? f, float rIn, float rOut, bool bore, float wall, float gap)
            {
                if (f == null || f.Kind == DualFluidInternalFinKind.None) return (wall, gap);
                Validate(f);
                float rRoot = bore ? rOut : rIn;
                int n = Math.Max(2, (int)MathF.Floor(2f * MathF.PI * rRoot / f.PitchMm + 1e-3f));
                float depth = Depth(f, rIn, rOut, bore);
                float rNarrow = bore ? rOut - depth : rIn;
                float tau = f.TwistDegPerMm * MathF.PI / 180f;
                float g = 2f * rNarrow * MathF.Sin(MathF.PI / n) / MathF.Sqrt(1f + tau * tau * rNarrow * rNarrow) - f.ThicknessMm;
                if (bore) g = MathF.Min(g, 2f * (rOut - depth));
                return (MathF.Min(wall, f.ThicknessMm), MathF.Min(gap, g));
            }

            private static float Depth(DualFluidInternalFinSpec f, float rIn, float rOut, bool bore)
                => f.HeightMm > 0f ? MathF.Min(f.HeightMm, rOut - rIn) : (bore ? 0.45f * rOut : rOut - rIn);

            /// <summary>Ribs / pins inside one rectangular layer channel (vertical, fused into floor and pointed roof).</summary>
            public static Voxels RenderLayerFins(DualFluidInternalFinSpec f, FinEnvelopeSpec e, float yc, float hw, LayerGeometry g, float vox)
            {
                Validate(f);
                float w = 2f * hw;
                float amp = f.Kind == DualFluidInternalFinKind.PinArray ? 0f : MathF.Abs(f.AmplitudeMm);
                LateralLayout lay = HeatExchangerGeometryOps.Lateral(w - 2f * amp, f.ThicknessMm, f.PitchMm);
                float y0 = yc - hw + amp + lay.FirstCentreOffset;
                int n = lay.Count;
                float half = 0.5f * f.ThicknessMm;
                float kx = 2f * MathF.PI / f.WaveLengthMm;
                float zTop = f.HeightMm > 0f ? g.ZFloor + f.HeightMm : g.ZEave + hw * g.RoofSlope + vox;
                float ov = MathF.Min(0.5f * e.BaseplateThicknessMm, 2f * vox);
                float x0 = e.Origin.X, x1 = e.Origin.X + e.SizeMm.X;
                int nx = Math.Max(1, (int)MathF.Floor((e.SizeMm.X - f.ThicknessMm) / f.PitchMm + 1e-4f) + 1);
                float xs = x0 + 0.5f * (e.SizeMm.X - (nx - 1) * f.PitchMm);
                Vector3 min = new(x0, yc - hw, g.ZFloor - ov), max = new(x1, yc + hw, zTop);
                return HeatExchangerGeometryOps.RenderSdf(p =>
                {
                    float d;
                    int j = Math.Clamp((int)MathF.Round((p.Y - y0) / f.PitchMm), 0, n - 1);
                    if (f.Kind == DualFluidInternalFinKind.PinArray)
                    {
                        int i = Math.Clamp((int)MathF.Round((p.X - xs) / f.PitchMm), 0, nx - 1);
                        float dx = p.X - (xs + i * f.PitchMm), dy = p.Y - (y0 + j * f.PitchMm);
                        d = MathF.Sqrt(dx * dx + dy * dy) - half;
                    }
                    else
                    {
                        // WavyRibs (HelicalRibs map to wavy ribs in a rectangular channel)
                        float arg = kx * (p.X - x0);
                        float slope = amp * kx * MathF.Cos(arg);
                        d = (MathF.Abs(p.Y - (y0 + j * f.PitchMm + amp * MathF.Sin(arg))) - half) / MathF.Sqrt(1f + slope * slope);
                    }
                    // clip to the channel (+ overlap into the floor; the roof fuses the rib tops)
                    float clip = MathF.Max(MathF.Max(g.ZFloor - ov - p.Z, p.Z - zTop), MathF.Abs(p.Y - yc) - hw);
                    return MathF.Max(d, MathF.Max(clip, MathF.Max(x0 - p.X, p.X - x1)));
                }, min, max);
            }

            /// <summary>Radial ribs / pins in the cold annulus (spanning) or the hot bore (growing inwards from the separator).</summary>
            public static Voxels RenderCoaxFins(DualFluidInternalFinSpec f, FinEnvelopeSpec e, float rIn, float rOut, bool bore, float ovIn, float ovOut)
            {
                Validate(f);
                Vector3 c = e.Origin;
                float z0 = e.Origin.Z, z1 = e.Origin.Z + e.LengthMm;
                float rRoot = bore ? rOut : rIn;
                int n = Math.Max(2, (int)MathF.Floor(2f * MathF.PI * rRoot / f.PitchMm + 1e-3f));
                float sector = 2f * MathF.PI / n;
                float depth = Depth(f, rIn, rOut, bore);
                float rLo = bore ? rOut - depth : rIn - ovIn;
                float rHi = bore ? rOut + ovOut : (f.HeightMm > 0f ? rIn + depth : rOut + ovOut);
                float half = 0.5f * f.ThicknessMm;
                float tau = f.TwistDegPerMm * MathF.PI / 180f;
                float kx = 2f * MathF.PI / f.WaveLengthMm;
                float lean = HeatExchangerGeometryOps.SelfSupportingLean;
                float leanNorm = 1f / MathF.Sqrt(1f + lean * lean);
                int nz = Math.Max(1, (int)MathF.Floor((e.LengthMm - f.ThicknessMm) / f.PitchMm + 1e-4f) + 1);
                Vector3 min = new(c.X - rHi, c.Y - rHi, z0), max = new(c.X + rHi, c.Y + rHi, z1);
                return HeatExchangerGeometryOps.RenderSdf(p =>
                {
                    float dx = p.X - c.X, dy = p.Y - c.Y;
                    float r = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));
                    float theta = MathF.Atan2(dy, dx);
                    float d;
                    if (f.Kind == DualFluidInternalFinKind.PinArray)
                    {
                        // radial pins lean upwards along the axis (self-supporting, ≤ design overhang)
                        float hgt = bore ? rOut - r : r - rIn;
                        float zl = p.Z - z0 - lean * MathF.Max(0f, hgt);
                        int iz = Math.Clamp((int)MathF.Round((zl - 0.5f * f.ThicknessMm) / f.PitchMm), 0, nz - 1);
                        float dz = (zl - (0.5f * f.ThicknessMm + iz * f.PitchMm)) * leanNorm;
                        float stag = (iz & 1) == 1 ? 0.5f * sector : 0f;
                        float dth = Wrap(theta - stag, sector);
                        d = MathF.Sqrt(dz * dz + (dth * r) * (dth * r)) - half;
                    }
                    else
                    {
                        float phase = f.Kind == DualFluidInternalFinKind.HelicalRibs
                            ? tau * (p.Z - z0)
                            : MathF.Abs(f.AmplitudeMm) / MathF.Max(1e-3f, rRoot) * MathF.Sin(kx * (p.Z - z0));
                        float dPhase = f.Kind == DualFluidInternalFinKind.HelicalRibs
                            ? tau
                            : MathF.Abs(f.AmplitudeMm) / MathF.Max(1e-3f, rRoot) * kx * MathF.Cos(kx * (p.Z - z0));
                        float dth = Wrap(theta - phase, sector);
                        d = MathF.Abs(dth) / MathF.Sqrt(1f / (r * r) + dPhase * dPhase) - half;
                    }
                    float clip = HeatExchangerGeometryOps.Box2(MathF.Max(rLo - r, r - rHi), MathF.Max(z0 - p.Z, p.Z - z1));
                    return MathF.Max(d, clip);
                }, min, max);
            }

            private static float Wrap(float a, float sector)
            {
                a %= sector;
                if (a > 0.5f * sector) a -= sector;
                else if (a < -0.5f * sector) a += sector;
                return a;
            }
        }

        // ---- TPMS dual-fluid core -------------------------------------------------------------------------
        /// <summary>
        /// Gradient-normalised TPMS dual-fluid core: d(p) = f(p) / |∇f(p)|, hot = {d &gt; +sep/2}, cold = {d &lt; −sep/2}, so the
        /// separator |d| ≤ sep/2 is SeparatorThicknessMm thick everywhere. Port faces of the other fluid are sealed by a smooth
        /// ramp plus a hard housing wall; the floor is a solid plate; the lid is reached through self-supporting gable roofs:
        /// above z_roof every fluid region is the vertical extrusion of its slice, shrinking with the exact 2D distance to the slice
        /// boundary at the design overhang slope (no horizontal ceilings, no floating starts). Disconnected pockets are filled.
        /// </summary>
        private sealed class DualTpms
        {
            private DualFluidSpec _s = null!;
            private TpmsKind _kind;
            private float _c0, _c1, _sep, _wo, _hb, _k, _zFloor, _zLid, _zm;
            public float Stretch { get; private set; }
            public float NominalGap { get; private set; }

            public static DualTpms From(DualFluidSpec s)
            {
                FinEnvelopeSpec e = s.Envelope;
                if (!e.IsRectangular) throw new ArgumentException($"{s.Layout} needs a Rectangular envelope.", nameof(s));
                if (!(s.TpmsCellSizeMm > 0f)) throw new ArgumentException("TpmsCellSizeMm must be > 0.", nameof(s));
                if (s.TpmsCellSizeEndMm < 0f || s.TpmsHeaderBlendMm < 0f) throw new ArgumentException("TpmsCellSizeEndMm / TpmsHeaderBlendMm must be >= 0.", nameof(s));
                if (!(s.SeparatorThicknessMm > 0f) || !(s.OuterWallThicknessMm > 0f)) throw new ArgumentException("Separator / outer wall thickness must be > 0.", nameof(s));
                var t = new DualTpms { _s = s };
                t._kind = s.Layout switch { DualFluidLayout.TpmsSchwarzD => TpmsKind.SchwarzD, DualFluidLayout.TpmsSplitP => TpmsKind.SplitP, _ => TpmsKind.Gyroid };
                t._c0 = s.TpmsCellSizeMm;
                t._c1 = s.TpmsCellSizeEndMm > 0f ? s.TpmsCellSizeEndMm : s.TpmsCellSizeMm;
                t.Stretch = s.TpmsCellStretchAlongBuild > 0f ? s.TpmsCellStretchAlongBuild : AutoStretch;
                if (t.Stretch < 1f) throw new ArgumentException("TpmsCellStretchAlongBuild must be >= 1 (or 0 = automatic).", nameof(s));
                t._sep = s.SeparatorThicknessMm;
                t._wo = s.OuterWallThicknessMm;
                t._hb = MathF.Max(1e-3f, s.TpmsHeaderBlendMm);
                t._k = MathF.Tan((90f - s.RoofOverhangDeg) * MathF.PI / 180f);
                t._zFloor = e.Origin.Z + s.OuterWallThicknessMm;
                t._zLid = e.Origin.Z + e.SizeMm.Z - s.OuterWallThicknessMm;
                t._zm = 0.5f * (t._zFloor + t._zLid);
                float cMin = MathF.Min(t._c0, t._c1);
                if (t._zLid - t._zFloor < 0.75f * cMin * t.Stretch)
                    throw new ArgumentException("Envelope height is too small for the TPMS cell (need ≥ 0.75 stretched cells between floor and lid).", nameof(s));
                if (MathF.Min(e.SizeMm.X, e.SizeMm.Y) < 2f * (s.OuterWallThicknessMm + s.TpmsHeaderBlendMm) + cMin)
                    throw new ArgumentException("Envelope footprint is too small for the TPMS cell plus the port seals.", nameof(s));
                // each labyrinth lies between two consecutive separator mid-surfaces (spacing ≈ c / area density)
                t.NominalGap = cMin / AreaDensity(t._kind) * 1.5f - t._sep;
                return t;
            }

            private float Cell(float x)
            {
                FinEnvelopeSpec e = _s.Envelope;
                return _c0 + (_c1 - _c0) * Math.Clamp((x - e.Origin.X) / e.SizeMm.X, 0f, 1f);
            }

            private float Field(Vector3 p)
            {
                FinEnvelopeSpec e = _s.Envelope;
                float lx = Math.Clamp(p.X - e.Origin.X, 0f, e.SizeMm.X);
                float cell = Cell(p.X);
                float qx = MathF.Abs(_c1 - _c0) > 1e-5f ? MathF.Log(cell / _c0) / ((_c1 - _c0) / e.SizeMm.X) / 1f : lx / cell;
                float qy = (p.Y - (e.Origin.Y + 0.5f * e.SizeMm.Y)) / cell;
                float qz = (p.Z - _zFloor) / (cell * Stretch);
                float twoPi = 2f * MathF.PI;
                return TpmsField(_kind, twoPi * qx, twoPi * qy, twoPi * qz);
            }

            /// <summary>Gradient-normalised TPMS distance d = f/|∇f|.</summary>
            private float D(Vector3 p)
            {
                float eps = MathF.Max(0.05f, 0.25f * HeatExchangerGeometryOps.VoxelSizeMm);
                float f = Field(p);
                float gx = (Field(p + new Vector3(eps, 0, 0)) - Field(p - new Vector3(eps, 0, 0))) / (2f * eps);
                float gy = (Field(p + new Vector3(0, eps, 0)) - Field(p - new Vector3(0, eps, 0))) / (2f * eps);
                float gz = (Field(p + new Vector3(0, 0, eps)) - Field(p - new Vector3(0, 0, eps))) / (2f * eps);
                return f / MathF.Max(1e-3f, MathF.Sqrt(gx * gx + gy * gy + gz * gz));
            }

            /// <summary>
            /// "Inside" margin (&gt; 0 inside) of the hot (sign = +1) / cold (−1) fluid below the roof zone: TPMS side minus seals.
            /// </summary>
            private float Inside(Vector3 p, int sign)
            {
                FinEnvelopeSpec e = _s.Envelope;
                float ex = MathF.Min(p.X - e.Origin.X, e.Origin.X + e.SizeMm.X - p.X);
                float ey = MathF.Min(p.Y - e.Origin.Y, e.Origin.Y + e.SizeMm.Y - p.Y);
                float m = sign * D(p) - 0.5f * _sep;
                bool hot = sign > 0;
                if (_s.TpmsFlowMode == DualFluidTpmsFlowMode.CrossFlow)
                {
                    // hot open at X faces, sealed at Y faces; cold open at Y faces, sealed at X faces
                    float eSeal = hot ? ey : ex;
                    m = MathF.Min(m - MathF.Max(0f, _wo + _hb - eSeal), eSeal - _wo);
                }
                else
                {
                    // both sealed at the Y faces; X faces: hot ports above, cold ports below inclined (self-supporting) port seals
                    m = MathF.Min(m - MathF.Max(0f, _wo + _hb - ey), ey - _wo);
                    float inv = 1f / MathF.Sqrt(1f + _k * _k);
                    float port = hot
                        ? (p.Z - (_zm + 0.5f * _sep - _k * ex)) * inv
                        : ((_zm - 0.5f * _sep + _k * ex) - p.Z) * inv;
                    m = MathF.Min(m, port);
                }
                return MathF.Min(m, p.Z - _zFloor);
            }

            public HeatExchangerGeometry Build(FinNominalMetrics nominal)
            {
                FinEnvelopeSpec e = _s.Envelope;
                float vox = HeatExchangerGeometryOps.VoxelSizeMm;
                (Vector3 bmin, Vector3 bmax) = e.Bounds;
                float ext = 4f * vox;

                // roof zone: find a slice height from which both fluids close below the lid at the design slope
                float zRoof = _zLid - _k * 0.3f * MathF.Max(_c0, _c1) - vox;
                Edt2D hotRoof, coldRoof;
                int iteration = 0;
                while (true)
                {
                    zRoof = MathF.Max(_zFloor + vox, zRoof);
                    float zr = zRoof;
                    hotRoof = Edt2D.Of(e, vox, zr, p => Inside(p, +1) > 0f);
                    coldRoof = Edt2D.Of(e, vox, zr, p => Inside(p, -1) > 0f);
                    float need = zRoof + _k * MathF.Max(hotRoof.Max, coldRoof.Max) + vox;
                    if (need <= _zLid || ++iteration >= 6 || zRoof <= _zFloor + vox) break;
                    zRoof -= need - _zLid;
                }

                float zRoofFinal = zRoof;
                float roofNorm = 1f / MathF.Sqrt(1f + 1f / (_k * _k));
                Func<Vector3, float> FluidSdf(int sign, Edt2D roof) => p =>
                {
                    // below the roof slice: TPMS labyrinth; above: vertical extrusion of the slice shrinking at the design slope.
                    // The extrusion margin is capped by the 3D margin of the slice itself, so the stored signed distance stays
                    // continuous across the slice plane (a 2D in-plane distance can exceed the 3D margin of a near-horizontal sheet
                    // by far more than a voxel, which would corrupt the narrow band that the leak gate dilates).
                    float inside;
                    if (p.Z <= zRoofFinal) inside = Inside(p, sign);
                    else
                    {
                        float extruded = (roof.Sample(p.X, p.Y) - (p.Z - zRoofFinal) / _k) * roofNorm;
                        inside = extruded > 0f ? MathF.Min(extruded, Inside(new Vector3(p.X, p.Y, zRoofFinal), sign)) : extruded;
                    }
                    return -MathF.Min(inside, _zLid - p.Z);
                };

                Vector3 fmin = new(bmin.X - ext, bmin.Y - ext, _zFloor - vox), fmax = new(bmax.X + ext, bmax.Y + ext, _zLid + vox);
                Voxels hot = HeatExchangerGeometryOps.RenderSdf(FluidSdf(+1, hotRoof), fmin, fmax);
                Voxels cold = HeatExchangerGeometryOps.RenderSdf(FluidSdf(-1, coldRoof), fmin, fmax);
                using (Voxels box = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax))
                {
                    hot.BoolIntersect(box);
                    cold.BoolIntersect(box);
                }

                Voxels solid = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
                solid.BoolSubtract(hot);
                solid.BoolSubtract(cold);

                bool cross = _s.TpmsFlowMode == DualFluidTpmsFlowMode.CrossFlow;
                var hotDomain = new FluidDomain("hot", hot, EnvelopeFace.XMin, EnvelopeFace.XMax);
                var coldDomain = cross
                    ? new FluidDomain("cold", cold, EnvelopeFace.YMin, EnvelopeFace.YMax)
                    : new FluidDomain("cold", cold, EnvelopeFace.XMax, EnvelopeFace.XMin);
                HeatExchangerGeometryOps.FillDisconnectedFluid(e, solid, hotDomain);
                HeatExchangerGeometryOps.FillDisconnectedFluid(e, solid, coldDomain);

                return new HeatExchangerGeometry(e, solid, new[] { hotDomain, coldDomain }, nominal, hasHeatedBase: false)
                { WallProbeDepthMm = _wo + _hb + 2f * vox };
            }
        }

        /// <summary>Exact 2D Euclidean distance transform (Felzenszwalb) of a horizontal slice region on a fine grid.</summary>
        private sealed class Edt2D
        {
            private float _x0, _y0, _h;
            private int _nx, _ny;
            private float[] _d = Array.Empty<float>();
            public float Max { get; private set; }

            public static Edt2D Of(FinEnvelopeSpec e, float vox, float z, Func<Vector3, bool> inside)
            {
                var t = new Edt2D { _h = 0.5f * vox, _x0 = e.Origin.X, _y0 = e.Origin.Y };
                t._nx = (int)MathF.Ceiling(e.SizeMm.X / t._h) + 1;
                t._ny = (int)MathF.Ceiling(e.SizeMm.Y / t._h) + 1;
                int nx = t._nx, ny = t._ny;
                var mask = new bool[nx * ny];
                for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    mask[i * ny + j] = inside(new Vector3(t._x0 + i * t._h, t._y0 + j * t._h, z));

                const double Inf = 1e20;
                var f = new double[Math.Max(nx, ny)];
                var dOut = new double[Math.Max(nx, ny)];

                // columns (along y), then rows (along x): squared distances (in samples²) of every sample to the nearest sample
                // whose mask equals `target`
                double[] SquaredDistanceTo(bool target)
                {
                    var g = new double[nx * ny];
                    for (int q = 0; q < g.Length; q++) g[q] = mask[q] == target ? 0.0 : Inf;
                    for (int i = 0; i < nx; i++)
                    {
                        for (int j = 0; j < ny; j++) f[j] = g[i * ny + j];
                        Dt1D(f, ny, dOut);
                        for (int j = 0; j < ny; j++) g[i * ny + j] = dOut[j];
                    }
                    for (int j = 0; j < ny; j++)
                    {
                        for (int i = 0; i < nx; i++) f[i] = g[i * ny + j];
                        Dt1D(f, nx, dOut);
                        for (int i = 0; i < nx; i++) g[i * ny + j] = dOut[i];
                    }
                    return g;
                }

                double[] toOutside = SquaredDistanceTo(false);   // inside samples: distance to the nearest outside sample
                double[] toInside = SquaredDistanceTo(true);     // outside samples: distance to the nearest inside sample
                t._d = new float[nx * ny];
                float max = 0f;
                for (int q = 0; q < toOutside.Length; q++)
                {
                    // signed distance to the slice boundary: > 0 inside, < 0 outside (true outside distance, not a constant, so the
                    // extruded roof field stays a genuine distance field that offsets / dilations of the voxel field can trust)
                    float d = mask[q]
                        ? MathF.Max(0f, (float)Math.Sqrt(Math.Min(toOutside[q], 1e12)) * t._h - 0.5f * t._h)
                        : -MathF.Max(0.5f * t._h, (float)Math.Sqrt(Math.Min(toInside[q], 1e12)) * t._h - 0.5f * t._h);
                    t._d[q] = d;
                    max = MathF.Max(max, d);
                }
                t.Max = max;
                return t;
            }

            /// <summary>Felzenszwalb–Huttenlocher 1D squared distance transform (lower envelope of parabolas).</summary>
            private static void Dt1D(double[] f, int n, double[] d)
            {
                var v = new int[n];
                var zz = new double[n + 1];
                int k = 0;
                v[0] = 0;
                zz[0] = double.NegativeInfinity;
                zz[1] = double.PositiveInfinity;
                for (int q = 1; q < n; q++)
                {
                    double s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                    while (s <= zz[k])
                    {
                        k--;
                        s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                    }
                    k++;
                    v[k] = q;
                    zz[k] = s;
                    zz[k + 1] = double.PositiveInfinity;
                }
                k = 0;
                for (int q = 0; q < n; q++)
                {
                    while (zz[k + 1] < q) k++;
                    double dq = q - v[k];
                    d[q] = dq * dq + f[v[k]];
                }
            }

            /// <summary>Bilinear distance to the region boundary (&lt; 0 outside).</summary>
            public float Sample(float x, float y)
            {
                float fx = Math.Clamp((x - _x0) / _h, 0f, _nx - 1.0001f);
                float fy = Math.Clamp((y - _y0) / _h, 0f, _ny - 1.0001f);
                int i = (int)fx, j = (int)fy;
                float a = fx - i, b = fy - j;
                return _d[i * _ny + j] * (1 - a) * (1 - b) + _d[(i + 1) * _ny + j] * a * (1 - b)
                     + _d[i * _ny + j + 1] * (1 - a) * b + _d[(i + 1) * _ny + j + 1] * a * b;
            }
        }
    }
}
