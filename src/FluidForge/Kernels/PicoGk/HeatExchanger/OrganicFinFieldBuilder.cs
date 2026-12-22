using System;
using System.Numerics;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>
    /// Organic, growing and spatially graded fin structures (branching flow-aligned lamellae, graded lamella field,
    /// implicit TPMS core blended into the baseplate) plus the dual-fluid (hot / cold) core with a guaranteed solid
    /// separator wall. All structures are signed-distance implicits rendered via PicoGK <see cref="IImplicit"/>.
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

        // ------------------------------------------------------------------------------------------------
        // Pure analytic metrics
        // ------------------------------------------------------------------------------------------------
        public static FinNominalMetrics Analyze(OrganicFinSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            spec.Envelope.Validate();
            if (!spec.Envelope.IsRectangular)
                throw new ArgumentException($"{spec.Kind} needs a Rectangular envelope.", nameof(spec));
            if (spec.FinHeightMm <= 0f) throw new ArgumentException("FinHeightMm must be > 0.", nameof(spec));
            if (spec.FinHeightMm > spec.Envelope.FreeHeightMm + 1e-4f)
                throw new ArgumentException($"FinHeightMm ({spec.FinHeightMm}) exceeds the free envelope height ({spec.Envelope.FreeHeightMm}).", nameof(spec));

            FinEnvelopeSpec env = spec.Envelope;
            float wall, gap;
            string desc;

            switch (spec.Kind)
            {
                case OrganicFinKind.GrowingLamellae:
                {
                    Lamellae l = Lamellae.From(spec);
                    wall = l.ChildTipThickness;
                    float parentGap = spec.RootPitchMm - spec.RootThicknessMm;
                    float tipGap = l.SEnd - l.ChildTipThickness;
                    gap = MathF.Min(MathF.Min(parentGap, tipGap), l.Layout.EdgeGap);
                    if (l.Branches > 1) gap = MathF.Min(gap, l.G0);
                    desc = $"GrowingLamellae n={l.Layout.Count} branches={l.Branches}";
                    break;
                }
                case OrganicFinKind.SpatiallyGradedField:
                {
                    GradedField g = GradedField.Create(spec, buildTable: false);
                    wall = float.PositiveInfinity;
                    gap = float.PositiveInfinity;
                    const int N = 21;
                    for (int i = 0; i < N; i++)
                    for (int j = 0; j < N; j++)
                    for (int kz = 0; kz < 2; kz++)
                    {
                        Vector3 p = new(
                            env.Origin.X + env.SizeMm.X * i / (N - 1),
                            env.Origin.Y + env.SizeMm.Y * j / (N - 1),
                            env.WallSurfaceMm + (kz == 0 ? 0f : spec.FinHeightMm));
                        float t = g.Thickness(p), pitch = g.Pitch(p);
                        wall = MathF.Min(wall, t);
                        gap = MathF.Min(gap, pitch - t);
                    }
                    desc = $"SpatiallyGradedField {spec.GradientMode}";
                    break;
                }
                case OrganicFinKind.TpmsHybrid:
                {
                    if (spec.CellSizeMm <= 0f) throw new ArgumentException("CellSizeMm must be > 0.", nameof(spec));
                    float s1 = spec.CellSizeEndMm > 0f ? spec.CellSizeEndMm : spec.CellSizeMm;
                    float w1 = spec.WallThicknessTipMm > 0f ? spec.WallThicknessTipMm : spec.WallThicknessMm;
                    wall = MathF.Min(spec.WallThicknessMm, w1);
                    gap = MathF.Min(spec.CellSizeMm, s1) / AreaDensity(spec.TpmsKind) - MathF.Max(spec.WallThicknessMm, w1);
                    desc = $"TpmsHybrid {spec.TpmsKind} (gap = analytic sheet-spacing estimate)";
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown OrganicFinKind.");
            }

            float clearance = MathF.Max(0f, env.FreeHeightMm - spec.FinHeightMm);
            if (clearance > 1e-4f) gap = MathF.Min(gap, clearance);
            return new FinNominalMetrics(wall, gap, desc);
        }

        public static FinNominalMetrics Analyze(DualFluidSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            spec.Envelope.Validate();
            FinEnvelopeSpec env = spec.Envelope;

            switch (spec.Layout)
            {
                case DualFluidLayout.AlternatingLayers:
                {
                    if (!env.IsRectangular) throw new ArgumentException("AlternatingLayers needs a Rectangular envelope.", nameof(spec));
                    LayerGeometry g = LayerGeometry.From(spec);
                    return new FinNominalMetrics(MathF.Min(spec.SeparatorThicknessMm, spec.OuterWallThicknessMm), g.ChannelWidth,
                        $"AlternatingLayers n={spec.LayerCount} channel={g.ChannelWidth:0.###}mm");
                }
                case DualFluidLayout.Coaxial:
                {
                    if (env.IsRectangular) throw new ArgumentException("Coaxial needs a Cylindrical envelope.", nameof(spec));
                    CoaxGeometry c = CoaxGeometry.From(spec);
                    float wall = MathF.Min(spec.SeparatorThicknessMm, spec.OuterWallThicknessMm);
                    if (spec.SupportRibCount > 0) wall = MathF.Min(wall, spec.SupportRibThicknessMm);
                    float gap = MathF.Min(2f * spec.HotRadiusMm, c.ColdOuter - c.ColdInner);
                    return new FinNominalMetrics(wall, gap, $"Coaxial hotR={spec.HotRadiusMm:0.###} coldWidth={c.ColdOuter - c.ColdInner:0.###}");
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Layout, "Unknown DualFluidLayout.");
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Single-fluid organic structures
        // ------------------------------------------------------------------------------------------------
        public static HeatExchangerGeometry Build(OrganicFinSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            Func<Vector3, float> shape = spec.Kind switch
            {
                OrganicFinKind.GrowingLamellae => BuildGrowingLamellae(spec),
                OrganicFinKind.SpatiallyGradedField => BuildGradedField(spec),
                OrganicFinKind.TpmsHybrid => BuildTpms(spec),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown OrganicFinKind.")
            };

            Voxels fins = HeatExchangerGeometryOps.RenderFins(spec.Envelope, spec.FinHeightMm, shape);
            return HeatExchangerGeometryOps.AssembleSingleFluid(spec.Envelope, fins, nominal);
        }

        // ---- GrowingLamellae --------------------------------------------------------------------------
        private readonly struct Lamellae
        {
            public int Branches { get; init; }
            public LateralLayout Layout { get; init; }
            public float Shear { get; init; }          // tan(alignment)
            public float CosA { get; init; }
            public float Drift { get; init; }          // |shear| · flow length
            public float SplitHeight { get; init; }
            public float RootT { get; init; }
            public float SqrtTaper { get; init; }
            public float TC0 { get; init; }            // child thickness at the split
            public float G0 { get; init; }             // initial gap between the children at the split
            public float SEnd { get; init; }           // child spacing at the fin tip (= root pitch / branches)
            public float ChildTipThickness { get; init; }

            public static Lamellae From(OrganicFinSpec s)
            {
                if (s.RootPitchMm <= 0f || s.RootThicknessMm <= 0f)
                    throw new ArgumentException("RootPitchMm and RootThicknessMm must be > 0.", nameof(s));
                if (s.ThicknessTaper <= 0f || s.ThicknessTaper > 1f)
                    throw new ArgumentException("ThicknessTaper must be in (0, 1].", nameof(s));
                int b = Math.Max(1, s.BranchCount);
                float tau = MathF.Sqrt(s.ThicknessTaper);
                float tPs = s.RootThicknessMm * tau;
                float g0 = b > 1 ? MathF.Max(0f, s.BranchGapMm) : 0f;
                float tc0 = (tPs - (b - 1) * g0) / b;
                if (tc0 <= 0f)
                    throw new ArgumentException("BranchGapMm is too large for the root thickness / branch count (children would have no material).", nameof(s));
                float sEnd = s.RootPitchMm / b;
                if (b > 1 && tc0 + g0 > sEnd + 1e-4f)
                    throw new ArgumentException("RootPitchMm is too small: the children at the split would already overlap the neighbouring lamella.", nameof(s));
                float tipChild = tc0 * tau;
                float extent = b > 1 ? (b - 1) * sEnd + tipChild : s.RootThicknessMm;
                extent = MathF.Max(extent, s.RootThicknessMm);
                float a = s.FlowAlignmentDeg * MathF.PI / 180f;
                float shear = MathF.Tan(a);
                float drift = MathF.Abs(shear) * s.Envelope.SizeMm.X;
                LateralLayout lay = HeatExchangerGeometryOps.Lateral(s.Envelope.SizeMm.Y, extent, s.RootPitchMm, drift);
                float split = s.SplitHeightMm > 0f ? s.SplitHeightMm : 0.4f * s.FinHeightMm;
                split = Math.Clamp(split, 0.05f * s.FinHeightMm, 0.95f * s.FinHeightMm);
                return new Lamellae
                {
                    Branches = b, Layout = lay, Shear = shear, CosA = MathF.Cos(a), Drift = drift,
                    SplitHeight = split, RootT = s.RootThicknessMm, SqrtTaper = tau,
                    TC0 = tc0, G0 = g0, SEnd = sEnd, ChildTipThickness = tipChild
                };
            }
        }

        private static Func<Vector3, float> BuildGrowingLamellae(OrganicFinSpec s)
        {
            Lamellae l = Lamellae.From(s);
            FinEnvelopeSpec e = s.Envelope;
            float baseTop = e.WallSurfaceMm;
            float pitch = s.RootPitchMm;
            float h = s.FinHeightMm, hs = l.SplitHeight;
            int n = l.Layout.Count, b = l.Branches;
            // Lateral() reserved `Drift` of swing in total: negative shear starts at the far side so the pattern stays inside.
            float y0 = e.Origin.Y + l.Layout.FirstCentreOffset + (l.Shear < 0f ? l.Drift : 0f);
            float tC0 = l.TC0, sStart = l.TC0 + l.G0, sEnd = l.SEnd;

            return p =>
            {
                float z = Math.Clamp(p.Z - baseTop, 0f, h);
                float u = p.Y - (y0 + l.Shear * (p.X - e.Origin.X));
                int k = Math.Clamp((int)MathF.Round(u / pitch), 0, n - 1);
                float v = u - k * pitch;
                if (z <= hs)
                {
                    float t = l.RootT * (1f + (l.SqrtTaper - 1f) * (z / hs));
                    return MathF.Abs(v) * l.CosA - 0.5f * t;
                }

                float xi = (z - hs) / MathF.Max(1e-4f, h - hs);
                float tc = tC0 * (1f + (l.SqrtTaper - 1f) * xi);
                float sp = sStart + (sEnd - sStart) * xi;
                float best = float.PositiveInfinity;
                for (int c = 0; c < b; c++)
                {
                    float off = (c - 0.5f * (b - 1)) * sp;
                    float d = MathF.Abs(v - off) * l.CosA - 0.5f * tc;
                    if (d < best) best = d;
                }
                return best;
            };
        }

        // ---- SpatiallyGradedField ---------------------------------------------------------------------
        private sealed class GradedField
        {
            private readonly OrganicFinSpec _s;
            private readonly FinEnvelopeSpec _e;
            private readonly float _zRef;

            private int _nx, _ny;
            private float _dx, _dy;
            private float[] _phi = Array.Empty<float>();
            private float[] _lo = Array.Empty<float>();
            private float[] _hi = Array.Empty<float>();

            private GradedField(OrganicFinSpec s)
            {
                _s = s;
                _e = s.Envelope;
                _zRef = _e.WallSurfaceMm;
            }

            public static GradedField Create(OrganicFinSpec s, bool buildTable)
            {
                if (s.GradientMode == GradientMode.Field && (s.PitchField == null || s.ThicknessField == null))
                    throw new ArgumentException("GradientMode.Field needs PitchField and ThicknessField delegates.", nameof(s));
                var g = new GradedField(s);
                if (buildTable) g.BuildTable();
                return g;
            }

            public float Pitch(Vector3 p)
            {
                float pitch = _s.GradientMode switch
                {
                    GradientMode.Linear => Lerp(_s.PitchStartMm, _s.PitchEndMm, (p.X - _e.Origin.X) / _e.SizeMm.X),
                    GradientMode.CenterRadial => Lerp(_s.PitchStartMm, _s.PitchEndMm, MathF.Abs(p.Y - (_e.Origin.Y + 0.5f * _e.SizeMm.Y)) / (0.5f * _e.SizeMm.Y)),
                    _ => _s.PitchField!(new Vector3(p.X, p.Y, _zRef))
                };
                if (!(pitch > 1e-3f)) throw new InvalidOperationException($"Pitch field returned a non-positive value ({pitch}) at {p}.");
                return pitch;
            }

            public float Thickness(Vector3 p)
            {
                float t = _s.GradientMode switch
                {
                    GradientMode.Linear => Lerp(_s.ThicknessStartMm, _s.ThicknessEndMm, (p.X - _e.Origin.X) / _e.SizeMm.X),
                    GradientMode.CenterRadial => Lerp(_s.ThicknessStartMm, _s.ThicknessEndMm, MathF.Abs(p.Y - (_e.Origin.Y + 0.5f * _e.SizeMm.Y)) / (0.5f * _e.SizeMm.Y)),
                    _ => _s.ThicknessField!(p)
                };
                if (!(t > 1e-3f)) throw new InvalidOperationException($"Thickness field returned a non-positive value ({t}) at {p}.");
                return t;
            }

            private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

            private void BuildTable()
            {
                float h = MathF.Max(HeatExchangerGeometryOps.VoxelSizeMm, 0.25f);
                _nx = Math.Max(2, (int)MathF.Ceiling(_e.SizeMm.X / h) + 1);
                _ny = Math.Max(2, (int)MathF.Ceiling(_e.SizeMm.Y / h) + 1);
                _dx = _e.SizeMm.X / (_nx - 1);
                _dy = _e.SizeMm.Y / (_ny - 1);
                _phi = new float[_nx * _ny];
                _lo = new float[_nx];
                _hi = new float[_nx];
                float yc = _e.Origin.Y + 0.5f * _e.SizeMm.Y;

                for (int i = 0; i < _nx; i++)
                {
                    float x = _e.Origin.X + i * _dx;
                    // cumulative integral of 1/pitch along y (trapezoid), referenced to the centreline
                    double acc = 0.0;
                    double prevInv = 1.0 / Pitch(new Vector3(x, _e.Origin.Y, _zRef));
                    _phi[i * _ny] = 0f;
                    for (int j = 1; j < _ny; j++)
                    {
                        double inv = 1.0 / Pitch(new Vector3(x, _e.Origin.Y + j * _dy, _zRef));
                        acc += 0.5 * (inv + prevInv) * _dy;
                        _phi[i * _ny + j] = (float)acc;
                        prevInv = inv;
                    }

                    float phiC = SampleY(i, yc);
                    for (int j = 0; j < _ny; j++) _phi[i * _ny + j] -= phiC;

                    // fin centrelines must keep a full wall + gap distance from the side walls
                    float tLo = Thickness(new Vector3(x, _e.Origin.Y, _zRef));
                    float pLo = Pitch(new Vector3(x, _e.Origin.Y, _zRef));
                    float tHi = Thickness(new Vector3(x, _e.Origin.Y + _e.SizeMm.Y, _zRef));
                    float pHi = Pitch(new Vector3(x, _e.Origin.Y + _e.SizeMm.Y, _zRef));
                    float yLo = _e.Origin.Y + 0.5f * tLo + MathF.Max(0f, pLo - tLo);
                    float yHi = _e.Origin.Y + _e.SizeMm.Y - 0.5f * tHi - MathF.Max(0f, pHi - tHi);
                    _lo[i] = SampleY(i, yLo);
                    _hi[i] = SampleY(i, yHi);
                }
            }

            private float SampleY(int i, float y)
            {
                float fy = Math.Clamp((y - _e.Origin.Y) / _dy, 0f, _ny - 1.0001f);
                int j = (int)fy;
                float t = fy - j;
                return _phi[i * _ny + j] * (1f - t) + _phi[i * _ny + j + 1] * t;
            }

            /// <summary>Phase φ(x,y) (fins at integers) and its gradient magnitude.</summary>
            public (float Phi, float Grad) Phase(float x, float y)
            {
                float fx = Math.Clamp((x - _e.Origin.X) / _dx, 0f, _nx - 1.0001f);
                float fy = Math.Clamp((y - _e.Origin.Y) / _dy, 0f, _ny - 1.0001f);
                int i = (int)fx, j = (int)fy;
                float tx = fx - i, ty = fy - j;
                float p00 = _phi[i * _ny + j], p01 = _phi[i * _ny + j + 1];
                float p10 = _phi[(i + 1) * _ny + j], p11 = _phi[(i + 1) * _ny + j + 1];
                float phi = p00 * (1f - tx) * (1f - ty) + p01 * (1f - tx) * ty + p10 * tx * (1f - ty) + p11 * tx * ty;
                float gx = ((p10 - p00) * (1f - ty) + (p11 - p01) * ty) / _dx;
                float gy = ((p01 - p00) * (1f - tx) + (p11 - p10) * tx) / _dy;
                return (phi, MathF.Max(1e-4f, MathF.Sqrt(gx * gx + gy * gy)));
            }

            public (float Lo, float Hi) Range(float x)
            {
                float fx = Math.Clamp((x - _e.Origin.X) / _dx, 0f, _nx - 1.0001f);
                int i = (int)fx;
                float t = fx - i;
                return (_lo[i] * (1f - t) + _lo[i + 1] * t, _hi[i] * (1f - t) + _hi[i + 1] * t);
            }
        }

        private static Func<Vector3, float> BuildGradedField(OrganicFinSpec s)
        {
            GradedField g = GradedField.Create(s, buildTable: true);
            return p =>
            {
                (float phi, float grad) = g.Phase(p.X, p.Y);
                (float lo, float hi) = g.Range(p.X);
                int kLo = (int)MathF.Ceiling(lo - 1e-3f), kHi = (int)MathF.Floor(hi + 1e-3f);
                if (kHi < kLo) return 1e3f;
                int k = Math.Clamp((int)MathF.Round(phi), kLo, kHi);
                return MathF.Abs(phi - k) / grad - 0.5f * g.Thickness(p);
            };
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

        private static Func<Vector3, float> BuildTpms(OrganicFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            float s0 = s.CellSizeMm;
            float s1 = s.CellSizeEndMm > 0f ? s.CellSizeEndMm : s0;
            float w0 = s.WallThicknessMm;
            float w1 = s.WallThicknessTipMm > 0f ? s.WallThicknessTipMm : w0;
            float baseTop = e.WallSurfaceMm;
            float len = e.SizeMm.X;
            float cy0 = e.Origin.Y + 0.5f * e.SizeMm.Y;
            float h = s.FinHeightMm;
            float eps = MathF.Max(0.05f, 0.25f * HeatExchangerGeometryOps.VoxelSizeMm);
            float hdr = MathF.Max(0f, s.HeaderLengthMm);
            float blend = MathF.Max(0f, s.RootBlendMm);
            float twoPi = 2f * MathF.PI;
            bool graded = MathF.Abs(s1 - s0) > 1e-5f;
            float slope = (s1 - s0) / len;
            (Vector3 bmin, Vector3 bmax) = e.Bounds;
            Vector3 baseMax = new(bmax.X, bmax.Y, baseTop);

            float Field(float x, float y, float z)
            {
                float lx = Math.Clamp(x - e.Origin.X, 0f, len);
                float cell = MathF.Max(1e-3f, graded ? s0 + slope * lx : s0);
                float fx = graded ? MathF.Log(cell / MathF.Max(1e-3f, s0)) / slope : lx / cell;   // ∫ dx / s(x)
                return TpmsField(s.TpmsKind, twoPi * fx, twoPi * (y - cy0) / cell, twoPi * (z - baseTop) / cell);
            }

            return p =>
            {
                float f = Field(p.X, p.Y, p.Z);
                float gx = (Field(p.X + eps, p.Y, p.Z) - Field(p.X - eps, p.Y, p.Z)) / (2f * eps);
                float gy = (Field(p.X, p.Y + eps, p.Z) - Field(p.X, p.Y - eps, p.Z)) / (2f * eps);
                float gz = (Field(p.X, p.Y, p.Z + eps) - Field(p.X, p.Y, p.Z - eps)) / (2f * eps);
                float grad = MathF.Max(1e-3f, MathF.Sqrt(gx * gx + gy * gy + gz * gz));
                float zr = Math.Clamp((p.Z - baseTop) / h, 0f, 1f);
                float w = w0 + (w1 - w0) * zr;
                float sheet = MathF.Abs(f) / grad - 0.5f * w;
                if (hdr > 0f)
                {
                    // Sub-voxel tie-breaker avoids exact SDF midpoint ties on voxel faces when BoolSubtracting the TPMS sheet from the flow region.
                    float tieBreak = 1e-2f * HeatExchangerGeometryOps.VoxelSizeMm;
                    sheet = MathF.Max(sheet, MathF.Max(e.Origin.X + hdr + tieBreak - p.X, p.X - (e.Origin.X + len - hdr - tieBreak)));
                }
                float baseSdf = HeatExchangerGeometryOps.BoxSdf(p, bmin, baseMax);
                return HeatExchangerGeometryOps.SmoothMin(sheet, baseSdf, blend);
            };
        }

        // ------------------------------------------------------------------------------------------------
        // Dual-fluid core
        // ------------------------------------------------------------------------------------------------
        private readonly struct LayerGeometry
        {
            public float ChannelWidth { get; init; }
            public float ZFloor { get; init; }
            public float ZEave { get; init; }

            public static LayerGeometry From(DualFluidSpec s)
            {
                FinEnvelopeSpec e = s.Envelope;
                if (s.LayerCount < 2) throw new ArgumentException("LayerCount must be >= 2.", nameof(s));
                float w = (e.SizeMm.Y - 2f * s.OuterWallThicknessMm - (s.LayerCount - 1) * s.SeparatorThicknessMm) / s.LayerCount;
                if (w <= 0f) throw new ArgumentException("Envelope is too narrow for the requested layers / walls.", nameof(s));
                float zFloor = e.Origin.Z + e.BaseplateThicknessMm;
                float zApex = e.Origin.Z + e.SizeMm.Z - s.OuterWallThicknessMm;
                float zEave = zApex - 0.5f * w;
                if (zEave < zFloor + 0.25f * w)
                    throw new ArgumentException("Envelope height is too small for pointed-arch layers (increase SizeMm.Z or reduce the layer width).", nameof(s));
                return new LayerGeometry { ChannelWidth = w, ZFloor = zFloor, ZEave = zEave };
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
            return spec.Layout == DualFluidLayout.AlternatingLayers ? BuildLayers(spec, nominal) : BuildCoaxial(spec, nominal);
        }

        private static HeatExchangerGeometry BuildLayers(DualFluidSpec s, FinNominalMetrics nominal)
        {
            FinEnvelopeSpec e = s.Envelope;
            LayerGeometry g = LayerGeometry.From(s);
            float vox = HeatExchangerGeometryOps.VoxelSizeMm;
            float ext = 4f * vox;
            (Vector3 bmin, Vector3 bmax) = e.Bounds;
            float hw = 0.5f * g.ChannelWidth;
            float inv = 1f / MathF.Sqrt(2f);

            Voxels solid = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
            using Voxels slab = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);

            Voxels hot = new();
            Voxels cold = new();
            for (int k = 0; k < s.LayerCount; k++)
            {
                float yc = e.Origin.Y + s.OuterWallThicknessMm + hw + k * (g.ChannelWidth + s.SeparatorThicknessMm);
                Vector3 smin = new(bmin.X - ext, yc - hw - vox, g.ZFloor - vox);
                Vector3 smax = new(bmax.X + ext, yc + hw + vox, g.ZEave + hw + vox);
                using Voxels slot = HeatExchangerGeometryOps.RenderSdf(p =>
                {
                    float dy = MathF.Abs(p.Y - yc);
                    return MathF.Max(MathF.Max(g.ZFloor - p.Z, dy - hw), (p.Z - g.ZEave - hw + dy) * inv);
                }, smin, smax);
                solid.BoolSubtract(slot);
                (k % 2 == 0 ? hot : cold).BoolAdd(slot);
            }

            hot.BoolIntersect(slab);
            cold.BoolIntersect(slab);

            bool counter = s.Counterflow;
            return new HeatExchangerGeometry(e, solid, new[]
            {
                new FluidDomain("hot", hot, EnvelopeFace.XMin, EnvelopeFace.XMax),
                new FluidDomain("cold", cold, counter ? EnvelopeFace.XMax : EnvelopeFace.XMin, counter ? EnvelopeFace.XMin : EnvelopeFace.XMax)
            }, nominal, hasHeatedBase: false);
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

            // trim both fluids to the exact (planar) end faces of the envelope
            using Voxels slabExact = HeatExchangerGeometryOps.RenderSdf(
                p => MathF.Max(z0 - p.Z, p.Z - z1), new Vector3(bmin.X, bmin.Y, z0), new Vector3(bmax.X, bmax.Y, z1));
            hot.BoolIntersect(slabExact);
            cold.BoolIntersect(slabExact);

            bool counter = s.Counterflow;
            return new HeatExchangerGeometry(e, solid, new[]
            {
                new FluidDomain("hot", hot, EnvelopeFace.ZMin, EnvelopeFace.ZMax),
                new FluidDomain("cold", cold, counter ? EnvelopeFace.ZMax : EnvelopeFace.ZMin, counter ? EnvelopeFace.ZMin : EnvelopeFace.ZMax)
            }, nominal, hasHeatedBase: false);
        }
    }
}
