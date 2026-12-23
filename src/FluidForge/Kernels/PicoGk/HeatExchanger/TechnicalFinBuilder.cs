using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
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

    /// <summary>
    /// Point in the unified fin frame: S = distance along the flow from the inlet face, T = transverse coordinate
    /// (box: physical; cylinder: arc length at the fin-root radius), H = height above the heated wall (along the fin growth
    /// direction), Scale = physical lateral length per unit T at this point (1 for boxes, r / r_root for cylinders).
    /// </summary>
    internal readonly record struct FinCoord(float S, float T, float H, float Scale);

    /// <summary>
    /// Unified (sFlow, tTransverse, hHeight) mapping of all envelope kinds. Box-like envelopes use the orthonormal frame
    /// (uFlow, vTransverse = wHeight × uFlow, wHeight); cylindrical / annular envelopes use (axis, circumference at the fin
    /// root radius, radial distance from the heated wall) with a periodic transverse coordinate.
    /// </summary>
    internal sealed class FinFrame
    {
        private readonly Vector3 _u, _v, _w;
        private readonly float _s0, _t0, _h0;
        private readonly Vector3 _c;
        private readonly bool _reverse;

        public FinFrame(FinEnvelopeSpec env)
        {
            Env = env;
            if (env.IsCylindrical)
            {
                Periodic = true;
                RefRadius = env.WallSurfaceMm;
                Inward = env.FinsGrowInward;
                Width = 2f * MathF.PI * RefRadius;
                FlowLength = env.LengthMm;
                FreeHeight = env.FreeHeightMm;
                _c = env.Origin;
                _reverse = env.FlowDirection.Z < 0f;
                _u = env.FlowDirection;
                _w = Vector3.UnitZ;
            }
            else
            {
                _w = env.HeightAxis;
                Vector3 uo = env.FlowDirection - Vector3.Dot(env.FlowDirection, _w) * _w;
                _u = Vector3.Normalize(uo);
                _v = Vector3.Cross(_w, _u);
                _s0 = env.BoxMinAlong(_u);
                _t0 = env.BoxMinAlong(_v);
                _h0 = env.WallSurfaceMm;
                FlowLength = env.BoxExtentAlong(_u);
                Width = env.BoxExtentAlong(_v);
                FreeHeight = env.FreeHeightMm;
                RefRadius = 1f;
            }
        }

        public FinEnvelopeSpec Env { get; }
        public bool Periodic { get; }
        public bool Inward { get; }
        public float RefRadius { get; }
        public float Width { get; }
        public float FlowLength { get; }
        public float FreeHeight { get; }
        public Vector3 FlowAxis => _u;

        /// <summary>|uFlow · build|: fins whose flow axis is (nearly) the build axis need leaning (self-supporting) cross features.</summary>
        public bool FlowAlongBuild => MathF.Abs(Vector3.Dot(_u, Env.BuildDirection)) > 0.7f;

        public FinCoord Map(Vector3 p)
        {
            if (!Periodic)
                return new FinCoord(Vector3.Dot(p, _u) - _s0, Vector3.Dot(p, _v) - _t0, Vector3.Dot(p, _w) - _h0, 1f);

            float dx = p.X - _c.X, dy = p.Y - _c.Y;
            float r = MathF.Sqrt(dx * dx + dy * dy);
            float theta = MathF.Atan2(dy, dx) + MathF.PI;
            float s = _reverse ? _c.Z + FlowLength - p.Z : p.Z - _c.Z;
            float h = Inward ? RefRadius - r : r - RefRadius;
            return new FinCoord(s, theta * RefRadius, h, MathF.Max(1e-3f, r) / RefRadius);
        }

        /// <summary>World point of a frame coordinate (box: exact; cylinder: t = arc length at the root radius).</summary>
        public Vector3 World(float s, float t, float h)
        {
            if (!Periodic)
                return (s + _s0) * _u + (t + _t0) * _v + (h + _h0) * _w;
            float r = Inward ? RefRadius - h : RefRadius + h;
            float theta = t / RefRadius - MathF.PI;
            float z = _reverse ? _c.Z + FlowLength - s : _c.Z + s;
            return new Vector3(_c.X + r * MathF.Cos(theta), _c.Y + r * MathF.Sin(theta), z);
        }

        /// <summary>Minimum lateral scale over the fin height (cylinders: the narrowest circumference).</summary>
        public float MinScale(float finHeightMm)
            => !Periodic ? 1f : (Inward ? MathF.Max(1e-3f, RefRadius - finHeightMm) / RefRadius : 1f);

        /// <summary>Wraps a periodic lateral difference into [-W/2, W/2].</summary>
        public float Wrap(float dt)
        {
            if (!Periodic) return dt;
            dt %= Width;
            if (dt > 0.5f * Width) dt -= Width;
            else if (dt < -0.5f * Width) dt += Width;
            return dt;
        }
    }

    /// <summary>Equally spaced lanes across the transverse direction of a <see cref="FinFrame"/> (periodic: integer count around).</summary>
    internal readonly struct LaneLayout
    {
        public int Count { get; init; }
        public float First { get; init; }
        public float Pitch { get; init; }
        public float EdgeGap { get; init; }
        public bool Periodic { get; init; }

        public static LaneLayout Create(FinFrame f, float extent, float pitch, float shift = 0f, float widthReduction = 0f)
        {
            if (!(pitch > 0f)) throw new ArgumentException("Pitch must be > 0.", nameof(pitch));
            if (f.Periodic)
            {
                int n = Math.Max(2, (int)MathF.Floor(f.Width / pitch + 1e-3f));
                float p = f.Width / n;
                return new LaneLayout { Count = n, First = 0.5f * p, Pitch = p, EdgeGap = float.PositiveInfinity, Periodic = true };
            }

            LateralLayout lay = HeatExchangerGeometryOps.Lateral(f.Width - widthReduction, extent, pitch, shift);
            return new LaneLayout { Count = lay.Count, First = lay.FirstCentreOffset + 0.5f * widthReduction, Pitch = pitch, EdgeGap = lay.EdgeGap, Periodic = false };
        }

        /// <summary>Lane index nearest to <paramref name="t"/> (respecting a row shift).</summary>
        public int Nearest(float t, float shift = 0f, int count = -1)
        {
            int n = count > 0 ? count : Count;
            int k = (int)MathF.Round((t - First - shift) / Pitch);
            if (Periodic) return ((k % n) + n) % n;
            return Math.Clamp(k, 0, n - 1);
        }

        public int Index(int k, int count = -1)
        {
            int n = count > 0 ? count : Count;
            return Periodic ? ((k % n) + n) % n : k;
        }

        public bool Valid(int k, int count = -1) => Periodic || (k >= 0 && k < (count > 0 ? count : Count));

        public float Centre(int k, float shift = 0f) => First + shift + k * Pitch;
    }

    /// <summary>Shared voxel / SDF helpers of the technical and organic fin builders (must run inside a PicoGK session).</summary>
    internal static class HeatExchangerGeometryOps
    {
        public static float VoxelSizeMm => Library.fVoxelSizeMM;

        /// <summary>Design overhang angle (deg from build) used by self-supporting leans / roofs (margin to the 45° gate).</summary>
        public const float DesignOverhangDeg = 40f;

        /// <summary>Lean slope (Δs per Δh) for cross features when the flow axis is the build axis (cot of the design angle from the horizontal).</summary>
        public static float SelfSupportingLean => MathF.Tan((90f - DesignOverhangDeg) * MathF.PI / 180f);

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

        /// <summary>Exact 3D box signed distance given the per-axis slab distances.</summary>
        public static float Box3(float qa, float qb, float qc)
        {
            float a = MathF.Max(qa, 0f), b = MathF.Max(qb, 0f), c = MathF.Max(qc, 0f);
            return MathF.Sqrt(a * a + b * b + c * c) + MathF.Min(MathF.Max(qa, MathF.Max(qb, qc)), 0f);
        }

        private static float Radius(Vector3 p, Vector3 c) => MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));

        public static float Overlap(FinEnvelopeSpec env)
        {
            float wall = env.Kind switch
            {
                EnvelopeKind.Rectangular or EnvelopeKind.CustomVoxels or EnvelopeKind.Annular => env.BaseplateThicknessMm,
                _ => env.InnerRadiusMm
            };
            if (env.FinsGrowInward) wall = env.OuterShellThicknessMm;
            return MathF.Min(0.5f * wall, 2f * VoxelSizeMm);
        }

        /// <summary>Custom envelopes: height above the bed along the build direction.</summary>
        private static float BedHeight(FinEnvelopeSpec env, Vector3 p) => Vector3.Dot(p, env.HeightAxis) - env.HeightBaseMm;

        /// <summary>
        /// Custom envelopes: domain SDF with a vertical (build-direction) prism extension below the baseplate top, i.e. the
        /// footprint of the domain carries the baseplate and the fin roots.
        /// </summary>
        public static Func<Vector3, float> DomainLifted(FinEnvelopeSpec env)
        {
            Func<Vector3, float> sdf = env.DomainSdf ?? throw new InvalidOperationException("Custom envelope without DomainSdf.");
            Vector3 w = env.HeightAxis;
            float top = env.BaseplateThicknessMm + 0.5f * VoxelSizeMm;
            return p =>
            {
                float lift = top - BedHeight(env, p);
                return lift > 0f ? sdf(p + lift * w) : sdf(p);
            };
        }

        private static float BoundsSdf(FinEnvelopeSpec env, Vector3 p)
        {
            (Vector3 mn, Vector3 mx) = env.Bounds;
            return BoxSdf(p, mn, mx);
        }

        /// <summary>Heated wall (baseplate / core / tube wall / outer shell / custom footprint + housing) as voxels.</summary>
        public static Voxels BuildBase(FinEnvelopeSpec env)
        {
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            switch (env.Kind)
            {
                case EnvelopeKind.Rectangular:
                {
                    Vector3 max = new(bmax.X, bmax.Y, env.WallSurfaceMm);
                    return RenderSdf(p => BoxSdf(p, bmin, max), bmin, max);
                }
                case EnvelopeKind.CustomVoxels:
                {
                    Func<Vector3, float> lifted = DomainLifted(env);
                    float bp = env.BaseplateThicknessMm;
                    Voxels basePlate = RenderSdf(p =>
                    {
                        float hb = BedHeight(env, p);
                        return MathF.Max(MathF.Max(MathF.Max(-hb, hb - bp), lifted(p)), BoundsSdf(env, p));
                    }, bmin, bmax);
                    if (env.SolidShellSdf != null)
                    {
                        Func<Vector3, float> shell = env.SolidShellSdf;
                        using Voxels housing = RenderSdf(p => MathF.Max(shell(p), BoundsSdf(env, p)), bmin, bmax);
                        basePlate.BoolAdd(housing);
                    }
                    return basePlate;
                }
                default:
                {
                    float rIn = env.Kind == EnvelopeKind.Annular ? env.InnerRadiusMm : 0f;
                    float rCore = env.CoreOuterRadiusMm;
                    float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
                    Vector3 c = env.Origin;
                    Voxels core = RenderSdf(p => Box2(MathF.Max(rIn - Radius(p, c), Radius(p, c) - rCore), MathF.Max(z0 - p.Z, p.Z - z1)), bmin, bmax);
                    if (env.HasOuterShell)
                    {
                        float rs = env.ShellInnerRadiusMm, ro = env.OuterRadiusMm;
                        using Voxels shell = RenderSdf(p => Box2(MathF.Max(rs - Radius(p, c), Radius(p, c) - ro), MathF.Max(z0 - p.Z, p.Z - z1)), bmin, bmax);
                        core.BoolAdd(shell);
                    }
                    return core;
                }
            }
        }

        /// <summary>Flow region above the heated wall (envelope volume that is filled by fins and fluid).</summary>
        public static Voxels BuildFlowRegion(FinEnvelopeSpec env)
        {
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            switch (env.Kind)
            {
                case EnvelopeKind.Rectangular:
                {
                    Vector3 min = new(bmin.X, bmin.Y, env.WallSurfaceMm);
                    return RenderSdf(p => BoxSdf(p, min, bmax), min, bmax);
                }
                case EnvelopeKind.CustomVoxels:
                {
                    Func<Vector3, float> sdf = env.DomainSdf!;
                    float bp = env.BaseplateThicknessMm;
                    Voxels region = RenderSdf(p => MathF.Max(MathF.Max(sdf(p), bp - BedHeight(env, p)), BoundsSdf(env, p)), bmin, bmax);
                    if (env.SolidShellSdf != null)
                    {
                        Func<Vector3, float> shell = env.SolidShellSdf;
                        using Voxels housing = RenderSdf(p => MathF.Max(shell(p), BoundsSdf(env, p)), bmin, bmax);
                        region.BoolSubtract(housing);
                    }
                    return region;
                }
                default:
                {
                    float rIn = env.CoreOuterRadiusMm, rOut = env.ShellInnerRadiusMm;
                    float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
                    Vector3 c = env.Origin;
                    return RenderSdf(p => Box2(MathF.Max(rIn - Radius(p, c), Radius(p, c) - rOut), MathF.Max(z0 - p.Z, p.Z - z1)), bmin, bmax);
                }
            }
        }

        /// <summary>
        /// Fin zone: signed distance of the region fins may occupy (heated-wall overlap … fin height, inside the
        /// envelope in the lateral/axial directions) plus its bounding box.
        /// </summary>
        public static (Func<Vector3, float> Clip, Vector3 Min, Vector3 Max) FinZone(FinEnvelopeSpec env, float finHeightMm)
        {
            float ov = Overlap(env);
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            // Sub-voxel tie-breaker avoids exact SDF midpoint ties on voxel faces when BoolSubtracting fins from the flow region.
            float tieBreak = 1e-2f * VoxelSizeMm;
            switch (env.Kind)
            {
                case EnvelopeKind.Rectangular:
                {
                    Vector3 min = new(bmin.X, bmin.Y, env.WallSurfaceMm - ov);
                    Vector3 max = new(bmax.X, bmax.Y, env.WallSurfaceMm + finHeightMm - tieBreak);
                    return (p => BoxSdf(p, min, max), min, max);
                }
                case EnvelopeKind.CustomVoxels:
                {
                    Func<Vector3, float> lifted = DomainLifted(env);
                    float bp = env.BaseplateThicknessMm;
                    return (p =>
                    {
                        float hb = BedHeight(env, p);
                        float slab = MathF.Max(bp - ov - hb, hb - (bp + finHeightMm - tieBreak));
                        return MathF.Max(MathF.Max(slab, lifted(p)), BoundsSdf(env, p));
                    }, bmin, bmax);
                }
                default:
                {
                    float root = env.WallSurfaceMm;
                    float rLow = env.FinsGrowInward ? root - finHeightMm : root - ov;
                    float rHigh = env.FinsGrowInward ? root + ov : root + finHeightMm;
                    float z0 = env.Origin.Z, z1 = env.Origin.Z + env.LengthMm;
                    Vector3 c = env.Origin;
                    return (p => Box2(MathF.Max(rLow - Radius(p, c), Radius(p, c) - rHigh), MathF.Max(z0 - p.Z, p.Z - z1)), bmin, bmax);
                }
            }
        }

        /// <summary>Renders <paramref name="finShape"/> clipped to the fin zone.</summary>
        public static Voxels RenderFins(FinEnvelopeSpec env, float finHeightMm, Func<Vector3, float> finShape)
        {
            (Func<Vector3, float> clip, Vector3 min, Vector3 max) = FinZone(env, finHeightMm);
            return RenderSdf(p => MathF.Max(finShape(p), clip(p)), min, max);
        }

        /// <summary>Adds a smooth-min (concave, self-supporting) root fillet of radius <paramref name="k"/> towards the heated wall.</summary>
        public static Func<Vector3, float> WithRootFillet(FinFrame frame, Func<Vector3, float> shape, float k)
        {
            if (!(k > 1e-6f)) return shape;
            return p => SmoothMin(shape(p), frame.Map(p).H, k);
        }

        /// <summary>Assembles solid = wall + fins and a single fluid domain = flow region − fins.</summary>
        public static HeatExchangerGeometry AssembleSingleFluid(FinEnvelopeSpec env, Voxels fins, FinNominalMetrics nominal)
        {
            Voxels solid = BuildBase(env);
            solid.BoolAdd(fins);
            Voxels fluid = BuildFlowRegion(env);
            float? regionVolume = null;
            if (env.IsCustom)
            {
                fluid.CalculateProperties(out float v, out _);
                regionVolume = v;
            }
            fluid.BoolSubtract(fins);
            fins.Dispose();

            return new HeatExchangerGeometry(env, solid, new[] { new FluidDomain("fluid", fluid, env.InletFace, env.OutletFace) }, nominal, hasHeatedBase: true)
            {
                FlowRegionVolumeMm3 = regionVolume
            };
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

        /// <summary>Polynomial smooth maximum (blend radius <paramref name="k"/>).</summary>
        public static float SmoothMax(float a, float b, float k) => -SmoothMin(-a, -b, k);

        // ------------------------------------------------------------------------------------------------
        // Port faces & trapped-fluid repair
        // ------------------------------------------------------------------------------------------------
        /// <summary>Coordinate of a bounds face along its axis.</summary>
        public static float FaceCoordinate(FinEnvelopeSpec env, EnvelopeFace face)
        {
            (Vector3 mn, Vector3 mx) = env.Bounds;
            return face switch
            {
                EnvelopeFace.XMin => mn.X,
                EnvelopeFace.XMax => mx.X,
                EnvelopeFace.YMin => mn.Y,
                EnvelopeFace.YMax => mx.Y,
                EnvelopeFace.ZMin => mn.Z,
                _ => mx.Z
            };
        }

        /// <summary>
        /// True when triangle <paramref name="t"/> belongs to the port on <paramref name="face"/>: (a) centroid within 0.65 voxel of
        /// the face plane and outward normal component &gt; 0.55 (captures the marching-cubes rim strip), or (b) all vertices within
        /// max(0.2 mm, 1 voxel) and outward normal component &gt; 0.9 (legacy rule).
        /// </summary>
        public static bool OnPortFace(StlTriangle t, FinEnvelopeSpec env, EnvelopeFace face, float vox, Func<Vector3, bool>? region = null)
        {
            Vector3 n = t.Normal;
            if (n == Vector3.Zero) return false;
            Vector3 outward = FinEnvelopeSpec.FaceNormal(face);
            float nn = Vector3.Dot(n, outward);
            if (nn <= 0.55f) return false;
            float coord = FaceCoordinate(env, face);
            int axis = face is EnvelopeFace.XMin or EnvelopeFace.XMax ? 0 : face is EnvelopeFace.YMin or EnvelopeFace.YMax ? 1 : 2;
            float Get(Vector3 v) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
            Vector3 centroid = (t.A + t.B + t.C) / 3f;
            bool rim = MathF.Abs(Get(centroid) - coord) <= 0.65f * vox;
            float tol = MathF.Max(0.2f, vox);
            bool legacy = nn > 0.9f && MathF.Abs(Get(t.A) - coord) <= tol && MathF.Abs(Get(t.B) - coord) <= tol && MathF.Abs(Get(t.C) - coord) <= tol;
            if (!(rim || legacy)) return false;
            return region == null || region(centroid);
        }

        /// <summary>Domain signed distance used for explicit-port detection: custom DomainSdf, otherwise the bounds box.</summary>
        public static Func<Vector3, float> PortDomainSdf(FinEnvelopeSpec env)
        {
            if (env.DomainSdf != null) return env.DomainSdf;
            (Vector3 mn, Vector3 mx) = env.Bounds;
            return p => BoxSdf(p, mn, mx);
        }

        /// <summary>True when triangle <paramref name="t"/> lies on the explicit <paramref name="port"/> (see <see cref="TwoFluidPort.MatchesTriangle"/>).</summary>
        public static bool OnExplicitPort(StlTriangle t, FinEnvelopeSpec env, TwoFluidPort port, float vox)
            => port.MatchesTriangle(t, PortDomainSdf(env), vox);

        /// <summary>Surface triangles of a voxel field without collapsed needle triangles.</summary>
        public static List<StlTriangle> MeshTriangles(Voxels field)
        {
            using Mesh mesh = new(field);
            return PicoGkMeshMetrics.ToTriangles(mesh).Where(t => t.A != t.B && t.B != t.C && t.C != t.A).ToList();
        }

        /// <summary>
        /// Design-by-construction repair: every closed fluid body of <paramref name="domain"/> that does not connect its inlet AND
        /// outlet port (trapped / dead pocket) is converted into solid. Returns the removed volume [mm³].
        /// </summary>
        public static float FillDisconnectedFluid(FinEnvelopeSpec env, Voxels solid, FluidDomain domain)
        {
            float vox = VoxelSizeMm;
            List<StlTriangle> tris = MeshTriangles(domain.Fluid);
            if (tris.Count == 0) return 0f;
            int[] shellOf = FluidConnectivityAnalyzer.ShellIndices(tris, out int shells);
            var inlet = new bool[shells];
            var outlet = new bool[shells];
            var volume = new double[shells];
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                int s = shellOf[i];
                volume[s] += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C)) / 6.0;
                if (domain.ExplicitPorts is { Count: > 0 } ports)
                {
                    foreach (TwoFluidPort port in ports)
                    {
                        if (!OnExplicitPort(t, env, port, vox)) continue;
                        if (port.IsInlet) inlet[s] = true;
                        else if (port.IsOutlet) outlet[s] = true;
                    }
                    continue;
                }
                if (OnPortFace(t, env, domain.InletFace, vox, domain.InletRegion)) inlet[s] = true;
                if (OnPortFace(t, env, domain.OutletFace, vox, domain.OutletRegion)) outlet[s] = true;
            }

            float removed = 0f;
            for (int s = 0; s < shells; s++)
            {
                if (volume[s] <= 0.0 || (inlet[s] && outlet[s])) continue;
                using Mesh pocket = new();
                for (int i = 0; i < tris.Count; i++)
                    if (shellOf[i] == s) pocket.nAddTriangle(tris[i].A, tris[i].B, tris[i].C);
                using Voxels fill = new(pocket);
                fill.Offset(0.5f * vox);
                domain.Fluid.BoolSubtract(fill);
                solid.BoolAdd(fill);
                removed += (float)volume[s];
            }
            return removed;
        }
    }

    /// <summary>
    /// Reusable technical fin families (straight plate, wavy/corrugated, pin array, radial/helical, offset strip) as clean
    /// PicoGK implicit voxel fields, clipped to the <see cref="FinEnvelopeSpec"/> and fused into a heated baseplate / core / shell.
    /// All families except RadialHelical run in every envelope kind via the unified (sFlow, tTransverse, hHeight) mapping.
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
            if (spec.BaseFilletRadiusMm < 0f) throw new ArgumentException("BaseFilletRadiusMm must be >= 0.", nameof(spec));

            FinEnvelopeSpec env = spec.Envelope;
            var f = new FinFrame(env);
            float scaleMin = f.MinScale(spec.FinHeightMm);
            float wall, gap;
            float overhang = 0f;
            string desc;

            switch (spec.Kind)
            {
                case TechnicalFinKind.StraightPlate:
                {
                    LaneLayout lay = LaneLayout.Create(f, spec.ThicknessMm, spec.PitchMm);
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(lay.Pitch * scaleMin - spec.ThicknessMm, lay.EdgeGap);
                    desc = $"StraightPlate n={lay.Count}";
                    break;
                }
                case TechnicalFinKind.WavyCorrugated:
                {
                    float a = MathF.Abs(spec.WaveAmplitudeMm);
                    if (spec.WaveLengthMm <= 0f) throw new ArgumentException("WaveLengthMm must be > 0.", nameof(spec));
                    LaneLayout lay = LaneLayout.Create(f, spec.ThicknessMm, spec.PitchMm, widthReduction: 2f * a);
                    float slope = 2f * MathF.PI * a / spec.WaveLengthMm;
                    float slopeCos = 1f / MathF.Sqrt(1f + slope * slope);
                    float lateralGap = lay.Pitch * scaleMin - spec.ThicknessMm - 2f * a * MathF.Abs(MathF.Sin(0.5f * spec.PhaseOffsetRad));
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(lateralGap * slopeCos, lay.EdgeGap);
                    if (f.FlowAlongBuild) overhang = MathF.Atan(slope * (f.Periodic ? 1f / scaleMin : 1f)) * 180f / MathF.PI;
                    desc = $"WavyCorrugated n={lay.Count}";
                    break;
                }
                case TechnicalFinKind.PinArray:
                {
                    PinGeometry pin = PinGeometry.From(spec);
                    float px = spec.PinPitchXMm > 0f ? spec.PinPitchXMm : spec.PitchMm;
                    LaneLayout lay = LaneLayout.Create(f, pin.ExtY, spec.PitchMm);
                    float py = lay.Pitch * scaleMin;
                    float lean = f.FlowAlongBuild ? HeatExchangerGeometryOps.SelfSupportingLean : 0f;
                    float pxEff = px / MathF.Sqrt(1f + lean * lean);
                    float gapY = py - pin.ExtY;
                    gap = gapY;
                    if (spec.Staggered)
                    {
                        float diag = MathF.Sqrt(pxEff * pxEff + 0.25f * py * py);
                        gap = MathF.Min(gap, diag - MathF.Max(pin.ExtX, pin.ExtY));
                    }
                    else
                    {
                        gap = MathF.Min(gap, pxEff - pin.ExtX);
                    }
                    gap = MathF.Min(gap, lay.EdgeGap);
                    wall = pin.MinWall;
                    if (lean > 0f) overhang = HeatExchangerGeometryOps.DesignOverhangDeg;
                    desc = $"PinArray {spec.PinShape} {(spec.Staggered ? "staggered" : "inline")}{(lean > 0f ? " leaning" : string.Empty)}";
                    break;
                }
                case TechnicalFinKind.RadialHelical:
                {
                    if (!env.IsCylindrical) throw new ArgumentException("RadialHelical fins need a Cylindrical or Annular envelope.", nameof(spec));
                    if (spec.FinCount < 2) throw new ArgumentException("FinCount must be >= 2.", nameof(spec));
                    (float g, float oh) = RadialHelicalMetrics(spec);
                    wall = spec.ThicknessMm;
                    gap = g;
                    overhang = oh;
                    desc = $"RadialHelical N={spec.FinCount} twist={spec.TwistDegPerMm:0.###}deg/mm sweep={spec.SpiralSweepDeg:0.###}deg";
                    break;
                }
                case TechnicalFinKind.OffsetStrip:
                {
                    if (spec.SegmentLengthMm <= 0f) throw new ArgumentException("SegmentLengthMm must be > 0.", nameof(spec));
                    LaneLayout lay = LaneLayout.Create(f, spec.ThicknessMm, spec.PitchMm, spec.OffsetFraction * spec.PitchMm);
                    float lean = f.FlowAlongBuild ? HeatExchangerGeometryOps.SelfSupportingLean : 0f;
                    wall = spec.ThicknessMm;
                    gap = MathF.Min(MathF.Min(lay.Pitch * scaleMin - spec.ThicknessMm, spec.SegmentGapMm / MathF.Sqrt(1f + lean * lean)), lay.EdgeGap);
                    if (lean > 0f) overhang = HeatExchangerGeometryOps.DesignOverhangDeg;
                    desc = $"OffsetStrip n={lay.Count}{(lean > 0f ? " leaning" : string.Empty)}";
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown TechnicalFinKind.");
            }

            float clearance = spec.TipClearanceMm;
            if (clearance > 1e-4f) gap = MathF.Min(gap, clearance);

            return new FinNominalMetrics(wall, gap, desc) { MaxOverhangDeg = overhang };
        }

        /// <summary>
        /// Analytic perpendicular gap and maximum overhang of radial / helical / spiral fins. A fin is the level set
        /// φ = θ − τ·z − σ·(r − r0)/span with |∇φ| = √(1/r² + τ² + (σ/span)²): the angular pitch 2π/N maps to the perpendicular
        /// spacing (2π/N)/|∇φ| (twist and sweep narrow the channel); the surface normal has the axial component τ/|∇φ|, i.e. the
        /// overhang angle against an axial build direction is asin(τ/|∇φ|), largest at the outermost radius.
        /// </summary>
        internal static (float Gap, float OverhangDeg) RadialHelicalMetrics(TechnicalFinSpec spec)
        {
            FinEnvelopeSpec env = spec.Envelope;
            float span = MathF.Max(1e-3f, spec.FinHeightMm);
            float tau = spec.TwistDegPerMm * MathF.PI / 180f;
            float sig = spec.SpiralSweepDeg * MathF.PI / 180f / span;
            float r0 = env.WallSurfaceMm;
            float pitchAngle = 2f * MathF.PI / spec.FinCount;
            float gap = float.PositiveInfinity, sinMax = 0f;
            const int N = 16;
            for (int i = 0; i <= N; i++)
            {
                float r = env.FinsGrowInward ? r0 - span * i / N : r0 + span * i / N;
                r = MathF.Max(1e-3f, r);
                float grad = MathF.Sqrt(1f / (r * r) + tau * tau + sig * sig);
                // chord spacing of straight radial plates, narrowed by the twist / sweep tilt factor (1/r)/|∇φ| ≤ 1
                float perpendicular = 2f * r * MathF.Sin(0.5f * pitchAngle) / (r * grad);
                gap = MathF.Min(gap, perpendicular - spec.ThicknessMm);
                sinMax = MathF.Max(sinMax, MathF.Abs(tau) / grad);
            }
            bool axialBuild = MathF.Abs(Vector3.Dot(env.BuildDirection, Vector3.UnitZ)) > 0.999f;
            float overhang = axialBuild ? MathF.Asin(Math.Clamp(sinMax, 0f, 1f)) * 180f / MathF.PI : float.NaN;
            return (gap, overhang);
        }

        /// <summary>Builds solid (heated wall + fins) and the fluid domain (flow region − fins).</summary>
        public static HeatExchangerGeometry Build(TechnicalFinSpec spec)
        {
            FinNominalMetrics nominal = Analyze(spec);
            Voxels fins = HeatExchangerGeometryOps.RenderFins(spec.Envelope, spec.FinHeightMm, Shape(spec));
            return HeatExchangerGeometryOps.AssembleSingleFluid(spec.Envelope, fins, nominal);
        }

        /// <summary>Unclipped fin signed-distance field incl. the optional root fillet (used by <see cref="HeatExchangerComposer"/>).</summary>
        internal static Func<Vector3, float> Shape(TechnicalFinSpec spec)
        {
            var f = new FinFrame(spec.Envelope);
            Func<Vector3, float> shape = spec.Kind switch
            {
                TechnicalFinKind.StraightPlate => BuildStraightPlate(spec, f),
                TechnicalFinKind.WavyCorrugated => BuildWavy(spec, f),
                TechnicalFinKind.PinArray => BuildPins(spec, f),
                TechnicalFinKind.RadialHelical => BuildRadialHelical(spec),
                TechnicalFinKind.OffsetStrip => BuildOffsetStrip(spec, f),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown TechnicalFinKind.")
            };
            return HeatExchangerGeometryOps.WithRootFillet(f, shape, spec.BaseFilletRadiusMm);
        }

        // ------------------------------------------------------------------------------------------------
        // StraightPlate
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildStraightPlate(TechnicalFinSpec s, FinFrame f)
        {
            LaneLayout lay = LaneLayout.Create(f, s.ThicknessMm, s.PitchMm);
            float half = 0.5f * s.ThicknessMm;
            return p =>
            {
                FinCoord c = f.Map(p);
                int k = lay.Nearest(c.T);
                return MathF.Abs(f.Wrap(c.T - lay.Centre(k))) * c.Scale - half;
            };
        }

        // ------------------------------------------------------------------------------------------------
        // WavyCorrugated: sinusoidal lamellae t_c(s) = t_i + A sin(2π s/λ + i Δφ)
        // ------------------------------------------------------------------------------------------------
        private static Func<Vector3, float> BuildWavy(TechnicalFinSpec s, FinFrame f)
        {
            float amp = MathF.Abs(s.WaveAmplitudeMm);
            LaneLayout lay = LaneLayout.Create(f, s.ThicknessMm, s.PitchMm, widthReduction: 2f * amp);
            float half = 0.5f * s.ThicknessMm;
            float kx = 2f * MathF.PI / s.WaveLengthMm;
            float dphi = s.PhaseOffsetRad;
            return p =>
            {
                FinCoord c = f.Map(p);
                int k0 = (int)MathF.Round((c.T - lay.First) / lay.Pitch);
                float best = float.PositiveInfinity;
                for (int kk = k0 - 1; kk <= k0 + 1; kk++)
                {
                    int k = lay.Periodic ? kk : Math.Clamp(kk, 0, lay.Count - 1);
                    int ki = lay.Index(k);
                    float arg = kx * c.S + ki * dphi;
                    float tc = lay.Centre(k) + amp * MathF.Sin(arg);
                    float slope = amp * kx * MathF.Cos(arg) * c.Scale;
                    float d = (MathF.Abs(f.Wrap(c.T - tc)) * c.Scale - half) / MathF.Sqrt(1f + slope * slope);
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

        private static Func<Vector3, float> BuildPins(TechnicalFinSpec s, FinFrame f)
        {
            PinGeometry pin = PinGeometry.From(s);
            float px = s.PinPitchXMm > 0f ? s.PinPitchXMm : s.PitchMm;
            bool stag = s.Staggered;
            LaneLayout lay = LaneLayout.Create(f, pin.ExtY, s.PitchMm);
            float shift = stag ? 0.5f * lay.Pitch : 0f;
            int nyEven = lay.Count;
            int nyOdd = stag && nyEven > 1 && !lay.Periodic ? nyEven - 1 : nyEven;
            int nx = Math.Max(1, (int)MathF.Floor((f.FlowLength - pin.ExtX) / px + 1e-4f) + 1);
            float spanX = (nx - 1) * px + pin.ExtX;
            float xs = 0.5f * (f.FlowLength - spanX) + 0.5f * pin.ExtX;
            // flow axis = build axis (e.g. vertical cylinder): radial pins lean along the flow (self-supporting, ≤ design overhang)
            float lean = f.FlowAlongBuild ? HeatExchangerGeometryOps.SelfSupportingLean : 0f;
            float leanNorm = 1f / MathF.Sqrt(1f + lean * lean);

            return p =>
            {
                FinCoord c = f.Map(p);
                float sl = c.S - lean * MathF.Max(0f, c.H);
                int i0 = (int)MathF.Round((sl - xs) / px);
                float best = float.PositiveInfinity;
                for (int ii = i0 - 1; ii <= i0 + 1; ii++)
                {
                    if (ii < 0 || ii >= nx) continue;
                    float cx = xs + ii * px;
                    bool isOdd = stag && (ii & 1) == 1 && (nyOdd < nyEven || lay.Periodic);
                    float rowShift = isOdd ? shift : 0f;
                    int nyRow = isOdd ? nyOdd : nyEven;
                    int j = lay.Nearest(c.T, rowShift, nyRow);
                    float cy = lay.Centre(j, rowShift);
                    float d = pin.Sdf2D((sl - cx) * leanNorm, f.Wrap(c.T - cy) * c.Scale);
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
            bool inward = e.FinsGrowInward;
            Vector3 c = e.Origin;
            return p =>
            {
                float dx = p.X - c.X, dy = p.Y - c.Y;
                float r = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));
                float theta = MathF.Atan2(dy, dx);
                float rs = Math.Clamp((inward ? r0 - r : r - r0) / span, 0f, 1f);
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
        private static Func<Vector3, float> BuildOffsetStrip(TechnicalFinSpec s, FinFrame f)
        {
            float ls = s.SegmentLengthMm, g = MathF.Max(0f, s.SegmentGapMm);
            float segPitch = ls + g;
            int ns = Math.Max(1, (int)MathF.Floor((f.FlowLength + g) / segPitch + 1e-4f));
            float spanX = ns * ls + (ns - 1) * g;
            float xs0 = 0.5f * (f.FlowLength - spanX);
            float shiftReq = s.OffsetFraction * s.PitchMm;
            LaneLayout lay = LaneLayout.Create(f, s.ThicknessMm, s.PitchMm, shiftReq);
            float shift = lay.Periodic ? s.OffsetFraction * lay.Pitch : shiftReq;
            int ny = lay.Count;
            float halfT = 0.5f * s.ThicknessMm, halfL = 0.5f * ls;
            // flow axis = build axis: segments lean along the flow so their upstream end faces are self-supporting
            float lean = f.FlowAlongBuild ? HeatExchangerGeometryOps.SelfSupportingLean : 0f;
            float leanNorm = 1f / MathF.Sqrt(1f + lean * lean);

            return p =>
            {
                FinCoord c = f.Map(p);
                float sl = c.S - lean * MathF.Max(0f, c.H);
                int s0 = (int)MathF.Round((sl - xs0 - halfL) / segPitch);
                float best = float.PositiveInfinity;
                for (int si = s0 - 1; si <= s0 + 1; si++)
                {
                    if (si < 0 || si >= ns) continue;
                    float cx = xs0 + halfL + si * segPitch;
                    float rowShift = (si & 1) == 1 ? shift : 0f;
                    int j = lay.Nearest(c.T, rowShift, ny);
                    float cy = lay.Centre(j, rowShift);
                    float d = HeatExchangerGeometryOps.Box2((MathF.Abs(sl - cx) - halfL) * leanNorm, MathF.Abs(f.Wrap(c.T - cy)) * c.Scale - halfT);
                    if (d < best) best = d;
                }
                return best;
            };
        }
    }
}
