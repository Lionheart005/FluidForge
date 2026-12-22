using System;
using System.Collections.Generic;
using System.Numerics;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>Wraps a delegate as a PicoGK signed-distance implicit.</summary>
    internal sealed class FuncImplicit : IImplicit
    {
        private readonly Func<Vector3, float> _sdf;
        public FuncImplicit(Func<Vector3, float> sdf) => _sdf = sdf;
        public float fSignedDistance(in Vector3 vecSamplePoint) => _sdf(vecSamplePoint);
    }

    /// <summary>Lateral layout of equally spaced elements inside a channel width (all values in mm).</summary>
    internal readonly record struct LateralLayout(int Count, float FirstCentreOffset, float EdgeGap);

    /// <summary>Shared voxel / SDF helpers of the technical and organic fin builders (must run inside a PicoGK session).</summary>
    internal static class HeatExchangerGeometryOps
    {
        public static float VoxelSizeMm => Library.fVoxelSizeMM;

        public static Voxels RenderSdf(Func<Vector3, float> sdf, Vector3 min, Vector3 max)
        {
            float pad = 2f * VoxelSizeMm;
            var bounds = new BBox3(min - new Vector3(pad), max + new Vector3(pad));
            return new Voxels(new FuncImplicit(sdf), bounds);
        }

        /// <summary>Exact signed distance of an axis-aligned box.</summary>
        public static float BoxSdf(Vector3 p, Vector3 min, Vector3 max)
        {
            Vector3 c = 0.5f * (min + max);
            Vector3 h = 0.5f * (max - min);
            Vector3 q = new(MathF.Abs(p.X - c.X) - h.X, MathF.Abs(p.Y - c.Y) - h.Y, MathF.Abs(p.Z - c.Z) - h.Z);
            float outside = new Vector3(MathF.Max(q.X, 0f), MathF.Max(q.Y, 0f), MathF.Max(q.Z, 0f)).Length();
            return outside + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
        }

        /// <summary>Exact 2D box signed distance given the per-axis slab distances.</summary>
        public static float Box2(float qa, float qb)
            => MathF.Sqrt(MathF.Max(qa, 0f) * MathF.Max(qa, 0f) + MathF.Max(qb, 0f) * MathF.Max(qb, 0f)) + MathF.Min(MathF.Max(qa, qb), 0f);

        public static float Overlap(FinEnvelopeSpec env)
        {
            float wall = env.IsRectangular ? env.BaseplateThicknessMm : (env.Kind == EnvelopeKind.Annular ? env.BaseplateThicknessMm : env.InnerRadiusMm);
            return MathF.Min(0.5f * wall, 2f * VoxelSizeMm);
        }

        /// <summary>Heated wall (baseplate / core / tube wall) as voxels.</summary>
        public static Voxels BuildBase(FinEnvelopeSpec env)
        {
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            if (env.IsRectangular)
            {
                Vector3 max = new(bmax.X, bmax.Y, env.WallSurfaceMm);
                return RenderSdf(p => BoxSdf(p, bmin, max), bmin, max);
            }

            float rIn = env.Kind == EnvelopeKind.Annular ? env.InnerRadiusMm : 0f;
            float rOut = env.WallSurfaceMm;
            float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
            Vector3 c = env.Origin;
            return RenderSdf(p =>
            {
                float r = MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                return Box2(MathF.Max(rIn - r, r - rOut), MathF.Max(z0 - p.Z, p.Z - z1));
            }, bmin, bmax);
        }

        /// <summary>Flow region above the heated wall (envelope volume that is filled by fins and fluid).</summary>
        public static Voxels BuildFlowRegion(FinEnvelopeSpec env)
        {
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            if (env.IsRectangular)
            {
                Vector3 min = new(bmin.X, bmin.Y, env.WallSurfaceMm);
                return RenderSdf(p => BoxSdf(p, min, bmax), min, bmax);
            }

            float rIn = env.WallSurfaceMm, rOut = env.OuterRadiusMm;
            float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
            Vector3 c = env.Origin;
            return RenderSdf(p =>
            {
                float r = MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                return Box2(MathF.Max(rIn - r, r - rOut), MathF.Max(z0 - p.Z, p.Z - z1));
            }, bmin, bmax);
        }

        /// <summary>
        /// Fin zone: signed distance of the region fins may occupy (heated-wall overlap … fin height, inside the
        /// envelope in the lateral/axial directions) plus its bounding box.
        /// </summary>
        public static (Func<Vector3, float> Clip, Vector3 Min, Vector3 Max) FinZone(FinEnvelopeSpec env, float finHeightMm)
        {
            float ov = Overlap(env);
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            if (env.IsRectangular)
            {
                // Sub-voxel tie-breaker avoids exact SDF midpoint ties on voxel faces when BoolSubtracting fins from the flow region.
                float tieBreak = 1e-2f * VoxelSizeMm;
                Vector3 min = new(bmin.X, bmin.Y, env.WallSurfaceMm - ov);
                Vector3 max = new(bmax.X, bmax.Y, env.WallSurfaceMm + finHeightMm - tieBreak);
                return (p => BoxSdf(p, min, max), min, max);
            }

            float rLow = env.WallSurfaceMm - ov, rHigh = env.WallSurfaceMm + finHeightMm;
            float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
            Vector3 c = env.Origin;
            return (p =>
            {
                float r = MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                return Box2(MathF.Max(rLow - r, r - rHigh), MathF.Max(z0 - p.Z, p.Z - z1));
            }, bmin, bmax);
        }

        /// <summary>Renders <paramref name="finShape"/> clipped to the fin zone.</summary>
        public static Voxels RenderFins(FinEnvelopeSpec env, float finHeightMm, Func<Vector3, float> finShape)
        {
            (Func<Vector3, float> clip, Vector3 min, Vector3 max) = FinZone(env, finHeightMm);
            return RenderSdf(p => MathF.Max(finShape(p), clip(p)), min, max);
        }

        /// <summary>Assembles solid = wall + fins and a single fluid domain = flow region − fins.</summary>
        public static HeatExchangerGeometry AssembleSingleFluid(FinEnvelopeSpec env, Voxels fins, FinNominalMetrics nominal)
        {
            Voxels solid = BuildBase(env);
            solid.BoolAdd(fins);
            Voxels fluid = BuildFlowRegion(env);
            fluid.BoolSubtract(fins);
            fins.Dispose();

            EnvelopeFace inlet = env.IsRectangular ? EnvelopeFace.XMin : EnvelopeFace.ZMin;
            EnvelopeFace outlet = env.IsRectangular ? EnvelopeFace.XMax : EnvelopeFace.ZMax;
            return new HeatExchangerGeometry(env, solid, new[] { new FluidDomain("fluid", fluid, inlet, outlet) }, nominal, hasHeatedBase: true);
        }

        /// <summary>
        /// Lays out <c>n</c> elements of lateral extent <paramref name="extent"/> at pitch <paramref name="pitch"/> inside
        /// <paramref name="width"/> such that the gap to both side walls is at least the inter-element gap
        /// (<c>pitch − extent</c>); remaining slack is split evenly to both sides. <paramref name="shift"/> is an additional
        /// lateral swing (stagger / offset) of every second element.
        /// </summary>
        public static LateralLayout Lateral(float width, float extent, float pitch, float shift = 0f)
        {
            float gap = MathF.Max(0f, pitch - extent);
            int n = Math.Max(1, (int)MathF.Floor((width - extent - shift - 2f * gap) / pitch + 1e-4f) + 1);
            float edge = 0.5f * (width - ((n - 1) * pitch + extent + shift));
            return new LateralLayout(n, edge + 0.5f * extent, edge);
        }

        public static float Smoothstep(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Polynomial smooth minimum (blend radius <paramref name="k"/>).</summary>
        public static float SmoothMin(float a, float b, float k)
        {
            if (k <= 1e-6f) return MathF.Min(a, b);
            float h = MathF.Max(k - MathF.Abs(a - b), 0f) / k;
            return MathF.Min(a, b) - h * h * k * 0.25f;
        }
    }

    /// <summary>
    /// Reusable technical fin families (straight plate, wavy/corrugated, pin array, radial/helical, offset strip) as clean
    /// PicoGK implicit voxel fields, clipped to the <see cref="FinEnvelopeSpec"/> and fused into a heated baseplate / core.
    /// Must run inside an active PicoGK <c>Library.Go</c> scope (<see cref="Build"/>); <see cref="Analyze"/> is pure.
    /// </summary>
    public static class TechnicalFinBuilder
    {
        /// <summary>Pure analytic nominal minimum wall / channel gap of the parameter set (no voxels, no PicoGK).</summary>
        public static FinNominalMetrics Analyze(TechnicalFinSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Envelope);
            spec.Envelope.Validate();
            if (spec.FinHeightMm <= 0f) throw new ArgumentException("FinHeightMm must be > 0.", nameof(spec));
            if (spec.FinHeightMm > spec.Envelope.FreeHeightMm + 1e-4f)
                throw new ArgumentException($"FinHeightMm ({spec.FinHeightMm}) exceeds the free envelope height ({spec.Envelope.FreeHeightMm}).", nameof(spec));
            if (spec.ThicknessMm <= 0f) throw new ArgumentException("ThicknessMm must be > 0.", nameof(spec));

            FinEnvelopeSpec env = spec.Envelope;
            float wall, gap;
            string desc;

            switch (spec.Kind)
            {
                case TechnicalFinKind.StraightPlate:
                {
                    RequireRect(spec);
                    LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y, spec.ThicknessMm, spec.PitchMm);
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(spec.PitchMm - spec.ThicknessMm, lay.EdgeGap);
                    desc = $"StraightPlate n={lay.Count}";
                    break;
                }
                case TechnicalFinKind.WavyCorrugated:
                {
                    RequireRect(spec);
                    float a = MathF.Abs(spec.WaveAmplitudeMm);
                    if (spec.WaveLengthMm <= 0f) throw new ArgumentException("WaveLengthMm must be > 0.", nameof(spec));
                    LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y - 2f * a, spec.ThicknessMm, spec.PitchMm);
                    float slopeCos = 1f / MathF.Sqrt(1f + MathF.Pow(2f * MathF.PI * a / spec.WaveLengthMm, 2f));
                    float lateralGap = spec.PitchMm - spec.ThicknessMm - 2f * a * MathF.Abs(MathF.Sin(0.5f * spec.PhaseOffsetRad));
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(lateralGap * slopeCos, lay.EdgeGap);
                    desc = $"WavyCorrugated n={lay.Count}";
                    break;
                }
                case TechnicalFinKind.PinArray:
                {
                    RequireRect(spec);
                    PinGeometry pin = PinGeometry.From(spec);
                    float px = spec.PinPitchXMm > 0f ? spec.PinPitchXMm : spec.PitchMm;
                    float py = spec.PitchMm;
                    LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y, pin.ExtY, py);
                    float gapY = py - pin.ExtY;
                    gap = gapY;
                    if (spec.Staggered)
                    {
                        float diag = MathF.Sqrt(px * px + 0.25f * py * py);
                        gap = MathF.Min(gap, diag - MathF.Max(pin.ExtX, pin.ExtY));
                    }
                    else
                    {
                        gap = MathF.Min(gap, px - pin.ExtX);
                    }
                    gap = MathF.Min(gap, lay.EdgeGap);
                    wall = pin.MinWall;
                    desc = $"PinArray {spec.PinShape} {(spec.Staggered ? "staggered" : "inline")}";
                    break;
                }
                case TechnicalFinKind.RadialHelical:
                {
                    if (env.IsRectangular) throw new ArgumentException("RadialHelical fins need a Cylindrical or Annular envelope.", nameof(spec));
                    if (spec.FinCount < 2) throw new ArgumentException("FinCount must be >= 2.", nameof(spec));
                    wall = spec.ThicknessMm;
                    gap = 2f * env.WallSurfaceMm * MathF.Sin(MathF.PI / spec.FinCount) - spec.ThicknessMm;
                    desc = $"RadialHelical N={spec.FinCount}";
                    break;
                }
                case TechnicalFinKind.OffsetStrip:
                {
                    RequireRect(spec);
                    if (spec.SegmentLengthMm <= 0f) throw new ArgumentException("SegmentLengthMm must be > 0.", nameof(spec));
                    LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y, spec.ThicknessMm, spec.PitchMm, spec.OffsetFraction * spec.PitchMm);
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(MathF.Min(spec.PitchMm - spec.ThicknessMm, spec.SegmentGapMm), lay.EdgeGap);
                    desc = $"OffsetStrip n={lay.Count}";
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown TechnicalFinKind.");
            }

            float clearance = spec.TipClearanceMm;
            if (clearance > 1e-4f) gap = MathF.Min(gap, clearance);

            return new FinNominalMetrics(wall, gap, desc);
        }

        /// <summary>Builds solid (heated wall + fins) and the fluid domain (flow region − fins).</summary>
        public static HeatExchangerGeometry Build(TechnicalFinSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            Func<Vector3, float> shape = spec.Kind switch
            {
                TechnicalFinKind.StraightPlate => BuildStraightPlate(spec),
                TechnicalFinKind.WavyCorrugated => BuildWavy(spec),
                TechnicalFinKind.PinArray => BuildPins(spec),
                TechnicalFinKind.RadialHelical => BuildRadialHelical(spec),
                TechnicalFinKind.OffsetStrip => BuildOffsetStrip(spec),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown TechnicalFinKind.")
            };

            Voxels fins = HeatExchangerGeometryOps.RenderFins(spec.Envelope, spec.FinHeightMm, shape);
            return HeatExchangerGeometryOps.AssembleSingleFluid(spec.Envelope, fins, nominal);
        }

        private static void RequireRect(TechnicalFinSpec spec)
        {
            if (!spec.Envelope.IsRectangular)
                throw new ArgumentException($"{spec.Kind} fins need a Rectangular envelope.", nameof(spec));
        }

        // ------------------------------------------------------------------------------------------------
        // StraightPlate
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildStraightPlate(TechnicalFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            LateralLayout lay = HeatExchangerGeometryOps.Lateral(e.SizeMm.Y, s.ThicknessMm, s.PitchMm);
            float y0 = e.Origin.Y + lay.FirstCentreOffset;
            float pitch = s.PitchMm, half = 0.5f * s.ThicknessMm;
            int n = lay.Count;
            return p =>
            {
                int k = Math.Clamp((int)MathF.Round((p.Y - y0) / pitch), 0, n - 1);
                return MathF.Abs(p.Y - (y0 + k * pitch)) - half;
            };
        }

        // ------------------------------------------------------------------------------------------------
        // WavyCorrugated: sinusoidal lamellae y_c(x) = y_i + A sin(2π x/λ + i Δφ)
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildWavy(TechnicalFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            float amp = MathF.Abs(s.WaveAmplitudeMm);
            LateralLayout lay = HeatExchangerGeometryOps.Lateral(e.SizeMm.Y - 2f * amp, s.ThicknessMm, s.PitchMm);
            float y0 = e.Origin.Y + amp + lay.FirstCentreOffset;
            float pitch = s.PitchMm, half = 0.5f * s.ThicknessMm;
            float kx = 2f * MathF.PI / s.WaveLengthMm;
            float dphi = s.PhaseOffsetRad;
            int n = lay.Count;
            return p =>
            {
                int k0 = (int)MathF.Round((p.Y - y0) / pitch);
                float best = float.PositiveInfinity;
                for (int kk = k0 - 1; kk <= k0 + 1; kk++)
                {
                    int k = Math.Clamp(kk, 0, n - 1);
                    float arg = kx * (p.X - e.Origin.X) + k * dphi;
                    float yc = y0 + k * pitch + amp * MathF.Sin(arg);
                    float slope = amp * kx * MathF.Cos(arg);
                    float d = (MathF.Abs(p.Y - yc) - half) / MathF.Sqrt(1f + slope * slope);
                    if (d < best) best = d;
                }
                return best;
            };
        }

        // ------------------------------------------------------------------------------------------------
        // PinArray
        // ------------------------------------------------------------------------------------------------
        private readonly struct PinGeometry
        {
            public PinShape Shape { get; }
            public float ExtX { get; }
            public float ExtY { get; }
            public float MinWall { get; }
            public float Radius { get; }
            public float TipRadius { get; }

            private PinGeometry(PinShape shape, float extX, float extY, float minWall, float r, float rt)
            {
                Shape = shape; ExtX = extX; ExtY = extY; MinWall = minWall; Radius = r; TipRadius = rt;
            }

            public static PinGeometry From(TechnicalFinSpec s)
            {
                float d = s.ThicknessMm;
                float r = 0.5f * d;
                float len = s.PinLengthMm > 0f ? s.PinLengthMm : 2.2f * d;
                switch (s.PinShape)
                {
                    case PinShape.Circular:
                        return new PinGeometry(PinShape.Circular, d, d, d, r, r);
                    case PinShape.Diamond:
                        // sharp corners are inherent to the shape; the nominal wall is the width across the flow.
                        return new PinGeometry(PinShape.Diamond, len, d, d, r, 0f);
                    case PinShape.Teardrop:
                    {
                        float rt = 0.35f * r;
                        if (len < 2f * r + 1e-3f) len = 2f * r + 1e-3f + 2f * rt;
                        return new PinGeometry(PinShape.Teardrop, len, d, 2f * rt, r, rt);
                    }
                    default:
                        throw new ArgumentOutOfRangeException(nameof(s), s.PinShape, "Unknown PinShape.");
                }
            }

            /// <summary>2D signed distance in the pin's local frame (u along the flow, v lateral; the extents are centred).</summary>
            public float Sdf2D(float u, float v)
            {
                switch (Shape)
                {
                    case PinShape.Circular:
                        return MathF.Sqrt(u * u + v * v) - Radius;
                    case PinShape.Diamond:
                    {
                        float a = 0.5f * ExtX, b = 0.5f * ExtY;
                        float k = MathF.Sqrt(1f / (a * a) + 1f / (b * b));
                        return (MathF.Abs(u) / a + MathF.Abs(v) / b - 1f) / k;
                    }
                    default:
                    {
                        // Teardrop: round nose (radius Radius) upstream, tail tapering to TipRadius downstream (uneven capsule).
                        float uc0 = -0.5f * ExtX + Radius;
                        float h = ExtX - Radius - TipRadius;
                        float px = MathF.Abs(v), py = u - uc0;
                        float bb = (Radius - TipRadius) / h;
                        float a = MathF.Sqrt(MathF.Max(0f, 1f - bb * bb));
                        float kk = px * -bb + py * a;
                        if (kk < 0f) return MathF.Sqrt(px * px + py * py) - Radius;
                        if (kk > a * h) return MathF.Sqrt(px * px + (py - h) * (py - h)) - TipRadius;
                        return px * a + py * bb - Radius;
                    }
                }
            }
        }

        private static Func<Vector3, float> BuildPins(TechnicalFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            PinGeometry pin = PinGeometry.From(s);
            float px = s.PinPitchXMm > 0f ? s.PinPitchXMm : s.PitchMm;
            float py = s.PitchMm;
            bool stag = s.Staggered;
            float shift = stag ? 0.5f * py : 0f;
            LateralLayout lay = HeatExchangerGeometryOps.Lateral(e.SizeMm.Y, pin.ExtY, py);
            int nyEven = lay.Count;
            int nyOdd = stag && nyEven > 1 ? nyEven - 1 : nyEven;
            int nx = Math.Max(1, (int)MathF.Floor((e.SizeMm.X - pin.ExtX) / px + 1e-4f) + 1);
            float spanX = (nx - 1) * px + pin.ExtX;
            float xs = e.Origin.X + 0.5f * (e.SizeMm.X - spanX) + 0.5f * pin.ExtX;
            float ys = e.Origin.Y + lay.FirstCentreOffset;

            return p =>
            {
                int i0 = (int)MathF.Round((p.X - xs) / px);
                float best = float.PositiveInfinity;
                for (int ii = i0 - 1; ii <= i0 + 1; ii++)
                {
                    if (ii < 0 || ii >= nx) continue;
                    float cx = xs + ii * px;
                    bool isOdd = stag && (ii & 1) == 1 && nyOdd < nyEven;
                    float rowShift = isOdd ? shift : 0f;
                    int nyRow = isOdd ? nyOdd : nyEven;
                    int j = Math.Clamp((int)MathF.Round((p.Y - (ys + rowShift)) / py), 0, nyRow - 1);
                    float cy = ys + rowShift + j * py;
                    float d = pin.Sdf2D(p.X - cx, p.Y - cy);
                    if (d < best) best = d;
                }
                return best;
            };
        }

        // ------------------------------------------------------------------------------------------------
        // RadialHelical (cylindrical / annular): N plates through the axis, optional helix twist and spiral sweep
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildRadialHelical(TechnicalFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            int n = s.FinCount;
            float sector = 2f * MathF.PI / n;
            float r0 = e.WallSurfaceMm;
            float span = MathF.Max(1e-3f, s.FinHeightMm);
            float twist = s.TwistDegPerMm * MathF.PI / 180f;
            float sweep = s.SpiralSweepDeg * MathF.PI / 180f;
            float dPhaseDr = sweep / span;
            float half = 0.5f * s.ThicknessMm;
            Vector3 c = e.Origin;
            return p =>
            {
                float dx = p.X - c.X, dy = p.Y - c.Y;
                float r = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));
                float theta = MathF.Atan2(dy, dx);
                float rs = Math.Clamp((r - r0) / span, 0f, 1f);
                float phase = twist * (p.Z - c.Z) + sweep * rs;
                float dth = (theta - phase) % sector;
                if (dth > 0.5f * sector) dth -= sector;
                else if (dth < -0.5f * sector) dth += sector;
                float grad = MathF.Sqrt(1f / (r * r) + dPhaseDr * dPhaseDr + twist * twist);
                return MathF.Abs(dth) / grad - half;
            };
        }

        // ------------------------------------------------------------------------------------------------
        // OffsetStrip: interrupted plate segments, every second segment shifted laterally
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildOffsetStrip(TechnicalFinSpec s)
        {
            FinEnvelopeSpec e = s.Envelope;
            float ls = s.SegmentLengthMm, g = MathF.Max(0f, s.SegmentGapMm);
            float segPitch = ls + g;
            int ns = Math.Max(1, (int)MathF.Floor((e.SizeMm.X + g) / segPitch + 1e-4f));
            float spanX = ns * ls + (ns - 1) * g;
            float xs0 = e.Origin.X + 0.5f * (e.SizeMm.X - spanX);
            float shift = s.OffsetFraction * s.PitchMm;
            LateralLayout lay = HeatExchangerGeometryOps.Lateral(e.SizeMm.Y, s.ThicknessMm, s.PitchMm, shift);
            float ys = e.Origin.Y + lay.FirstCentreOffset;
            int ny = lay.Count;
            float pitch = s.PitchMm, halfT = 0.5f * s.ThicknessMm, halfL = 0.5f * ls;

            return p =>
            {
                int s0 = (int)MathF.Round((p.X - xs0 - halfL) / segPitch);
                float best = float.PositiveInfinity;
                for (int si = s0 - 1; si <= s0 + 1; si++)
                {
                    if (si < 0 || si >= ns) continue;
                    float cx = xs0 + halfL + si * segPitch;
                    float rowShift = (si & 1) == 1 ? shift : 0f;
                    int j = Math.Clamp((int)MathF.Round((p.Y - (ys + rowShift)) / pitch), 0, ny - 1);
                    float cy = ys + rowShift + j * pitch;
                    float d = HeatExchangerGeometryOps.Box2(MathF.Abs(p.X - cx) - halfL, MathF.Abs(p.Y - cy) - halfT);
                    if (d < best) best = d;
                }
                return best;
            };
        }
    }
}
