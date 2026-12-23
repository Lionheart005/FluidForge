using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // =====================================================================================================
    // O10 — Surface reinforcement of an arbitrary outer shell + geometry.shell_fem export.
    // The kernel never decides count, direction or pattern of reinforcements: every source is supplied by the
    // project or an optimizer (curves, strut network, thickness field, SIMP density grid).
    // =====================================================================================================

    /// <summary>Returns the added outward reinforcement height [mm] (>= 0) at point p on/near the outer shell.</summary>
    public interface IReinforcementSource { float EvaluateHeightMm(Vector3 p); }

    /// <summary>No reinforcement: always 0 (smooth, unchanged shell).</summary>
    public sealed class EmptyReinforcementSource : IReinforcementSource
    {
        public static EmptyReinforcementSource Instance { get; } = new();
        private EmptyReinforcementSource() { }
        public float EvaluateHeightMm(Vector3 p) => 0f;
    }

    /// <summary>Arbitrary height/thickness field [mm] (load paths, project logic, density post-processing ...).</summary>
    public sealed class FieldReinforcementSource : IReinforcementSource
    {
        private readonly Func<Vector3, float> _field;
        public FieldReinforcementSource(Func<Vector3, float> heightFieldMm) =>
            _field = heightFieldMm ?? throw new ArgumentNullException(nameof(heightFieldMm));

        public float EvaluateHeightMm(Vector3 p)
        {
            float h = _field(p);
            return float.IsFinite(h) && h > 0f ? h : 0f;
        }
    }

    internal static class ReinforcementMath
    {
        /// <summary>Distance from p to segment [a, b].</summary>
        public static float SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float len2 = ab.LengthSquared();
            float t = len2 > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f) : 0f;
            return Vector3.Distance(p, a + t * ab);
        }

        /// <summary>Smooth maximum that is exactly max(a, b) when either value is 0 (keeps empty composites at 0).</summary>
        public static float SmoothMax(float a, float b, float k)
        {
            if (k <= 0f) return MathF.Max(a, b);
            float h = Math.Clamp(0.5f + 0.5f * (a - b) / k, 0f, 1f);
            float bump = k * h * (1f - h) * MathF.Min(1f, MathF.Min(a, b) / k);
            return MathF.Max(MathF.Max(a, b), b + (a - b) * h + MathF.Max(0f, bump));
        }

        public static float SmoothStep01(float x)
        {
            x = Math.Clamp(x, 0f, 1f);
            return x * x * (3f - 2f * x);
        }
    }

    /// <summary>
    /// Smooth ribs/webs along arbitrary polylines (typically lying on the shell). Gaussian cross-section
    /// h = ribHeight · exp(-(dist / (0.5·width))²); smoothBlendMm widens the support so the rib grows softly out of the shell.
    /// </summary>
    public sealed class CurveReinforcementSource : IReinforcementSource
    {
        private readonly (Vector3 A, Vector3 B)[] _segments;
        private readonly Vector3 _min, _max;
        private readonly float _halfWidth, _height, _cutoff;

        public CurveReinforcementSource(IReadOnlyList<IReadOnlyList<Vector3>> curves, float ribWidthMm, float ribHeightMm, float smoothBlendMm = 1f)
        {
            ArgumentNullException.ThrowIfNull(curves);
            if (!(ribWidthMm > 0f) || !float.IsFinite(ribWidthMm)) throw new ArgumentOutOfRangeException(nameof(ribWidthMm));
            if (!(ribHeightMm >= 0f) || !float.IsFinite(ribHeightMm)) throw new ArgumentOutOfRangeException(nameof(ribHeightMm));
            if (!(smoothBlendMm >= 0f) || !float.IsFinite(smoothBlendMm)) throw new ArgumentOutOfRangeException(nameof(smoothBlendMm));

            var segs = new List<(Vector3, Vector3)>();
            foreach (IReadOnlyList<Vector3> c in curves)
            {
                if (c is null || c.Count == 0) continue;
                if (c.Count == 1) { segs.Add((c[0], c[0])); continue; }
                for (int i = 0; i + 1 < c.Count; i++) segs.Add((c[i], c[i + 1]));
            }
            _segments = segs.ToArray();
            _halfWidth = 0.5f * ribWidthMm;
            _height = ribHeightMm;
            // Gaussian is < 1e-4 of the peak beyond 3·halfWidth; blend extends the soft foot.
            _cutoff = 3f * _halfWidth + smoothBlendMm;
            _min = new Vector3(float.MaxValue); _max = new Vector3(float.MinValue);
            foreach ((Vector3 a, Vector3 b) in _segments)
            {
                _min = Vector3.Min(_min, Vector3.Min(a, b));
                _max = Vector3.Max(_max, Vector3.Max(a, b));
            }
            _min -= new Vector3(_cutoff); _max += new Vector3(_cutoff);
        }

        public float EvaluateHeightMm(Vector3 p)
        {
            if (_segments.Length == 0 || _height <= 0f) return 0f;
            if (p.X < _min.X || p.Y < _min.Y || p.Z < _min.Z || p.X > _max.X || p.Y > _max.Y || p.Z > _max.Z) return 0f;
            float d = float.MaxValue;
            foreach ((Vector3 a, Vector3 b) in _segments)
                d = MathF.Min(d, ReinforcementMath.SegmentDistance(p, a, b));
            if (d >= _cutoff) return 0f;
            float x = d / _halfWidth;
            return _height * MathF.Exp(-x * x);
        }
    }

    /// <summary>
    /// Strut / support network: each strut is a segment with its own width and height, profile (1 - t²)²,
    /// t = dist / (0.5·width + blend). Overlapping struts are combined with a smooth maximum.
    /// </summary>
    public sealed class StrutNetworkReinforcementSource : IReinforcementSource
    {
        private readonly (Vector3 A, Vector3 B, float Radius, float Height)[] _struts;
        private readonly float _blend;

        public StrutNetworkReinforcementSource(IReadOnlyList<(Vector3 A, Vector3 B, float WidthMm, float HeightMm)> struts, float smoothBlendMm = 1f)
        {
            ArgumentNullException.ThrowIfNull(struts);
            if (!(smoothBlendMm >= 0f) || !float.IsFinite(smoothBlendMm)) throw new ArgumentOutOfRangeException(nameof(smoothBlendMm));
            _blend = smoothBlendMm;
            _struts = struts.Select(s =>
            {
                if (!(s.WidthMm > 0f) || !float.IsFinite(s.WidthMm)) throw new ArgumentOutOfRangeException(nameof(struts), "Strut width must be > 0.");
                if (!(s.HeightMm >= 0f) || !float.IsFinite(s.HeightMm)) throw new ArgumentOutOfRangeException(nameof(struts), "Strut height must be >= 0.");
                return (s.A, s.B, 0.5f * s.WidthMm + smoothBlendMm, s.HeightMm);
            }).ToArray();
        }

        public float EvaluateHeightMm(Vector3 p)
        {
            float h = 0f;
            foreach ((Vector3 a, Vector3 b, float r, float height) in _struts)
            {
                if (height <= 0f) continue;
                float t = ReinforcementMath.SegmentDistance(p, a, b) / r;
                if (t >= 1f) continue;
                float u = 1f - t * t;
                h = ReinforcementMath.SmoothMax(h, height * u * u, _blend);
            }
            return h;
        }
    }

    /// <summary>
    /// SIMP density grid (e.g. directly from VoxelSimpTopologyOptimizer), trilinearly interpolated. Densities are stored
    /// x-fastest: index = i + nx·(j + ny·k), samples at cell centres of the [boundsMin, boundsMax] box. Above the threshold
    /// the height ramps smoothly up to maxHeightMm at density 1; outside the box it is 0.
    /// </summary>
    public sealed class DensityGridReinforcementSource : IReinforcementSource
    {
        private readonly float[] _rho;
        private readonly int _nx, _ny, _nz;
        private readonly Vector3 _min, _max, _cell;
        private readonly float _threshold, _maxHeight;

        public DensityGridReinforcementSource(float[] densities, int nx, int ny, int nz, Vector3 boundsMin, Vector3 boundsMax, float threshold, float maxHeightMm)
        {
            ArgumentNullException.ThrowIfNull(densities);
            if (nx < 1 || ny < 1 || nz < 1) throw new ArgumentOutOfRangeException(nameof(nx), "Grid dimensions must be >= 1.");
            if (densities.Length != (long)nx * ny * nz) throw new ArgumentException($"Expected {nx * ny * nz} densities, got {densities.Length}.", nameof(densities));
            if (!(boundsMax.X > boundsMin.X && boundsMax.Y > boundsMin.Y && boundsMax.Z > boundsMin.Z)) throw new ArgumentException("boundsMax must exceed boundsMin.");
            if (!(threshold >= 0f && threshold < 1f)) throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be in [0, 1).");
            if (!(maxHeightMm >= 0f) || !float.IsFinite(maxHeightMm)) throw new ArgumentOutOfRangeException(nameof(maxHeightMm));
            _rho = (float[])densities.Clone();
            _nx = nx; _ny = ny; _nz = nz;
            _min = boundsMin; _max = boundsMax;
            _cell = (boundsMax - boundsMin) / new Vector3(nx, ny, nz);
            _threshold = threshold; _maxHeight = maxHeightMm;
        }

        private float At(int i, int j, int k)
        {
            float v = _rho[i + _nx * (j + _ny * k)];
            return float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;
        }

        public float SampleDensity(Vector3 p)
        {
            if (p.X < _min.X || p.Y < _min.Y || p.Z < _min.Z || p.X > _max.X || p.Y > _max.Y || p.Z > _max.Z) return 0f;
            Vector3 g = (p - _min) / _cell - new Vector3(0.5f);
            static (int, int, float) Axis(float x, int n)
            {
                x = Math.Clamp(x, 0f, n - 1);
                int i0 = Math.Min((int)MathF.Floor(x), n - 1);
                int i1 = Math.Min(i0 + 1, n - 1);
                return (i0, i1, x - i0);
            }
            (int i0, int i1, float fx) = Axis(g.X, _nx);
            (int j0, int j1, float fy) = Axis(g.Y, _ny);
            (int k0, int k1, float fz) = Axis(g.Z, _nz);
            float c00 = At(i0, j0, k0) + (At(i1, j0, k0) - At(i0, j0, k0)) * fx;
            float c10 = At(i0, j1, k0) + (At(i1, j1, k0) - At(i0, j1, k0)) * fx;
            float c01 = At(i0, j0, k1) + (At(i1, j0, k1) - At(i0, j0, k1)) * fx;
            float c11 = At(i0, j1, k1) + (At(i1, j1, k1) - At(i0, j1, k1)) * fx;
            float c0 = c00 + (c10 - c00) * fy;
            float c1 = c01 + (c11 - c01) * fy;
            return c0 + (c1 - c0) * fz;
        }

        public float EvaluateHeightMm(Vector3 p)
        {
            float rho = SampleDensity(p);
            if (rho <= _threshold) return 0f;
            return _maxHeight * ReinforcementMath.SmoothStep01((rho - _threshold) / (1f - _threshold));
        }
    }

    /// <summary>Combines several sources by (smooth) maximum.</summary>
    public sealed class CompositeReinforcementSource : IReinforcementSource
    {
        private readonly IReinforcementSource[] _sources;
        private readonly bool _smooth;
        private readonly float _blend;

        public CompositeReinforcementSource(IReadOnlyList<IReinforcementSource> sources, bool smoothMax = true, float blendMm = 1f)
        {
            ArgumentNullException.ThrowIfNull(sources);
            if (sources.Any(s => s is null)) throw new ArgumentException("Sources must not contain null.", nameof(sources));
            if (!(blendMm >= 0f) || !float.IsFinite(blendMm)) throw new ArgumentOutOfRangeException(nameof(blendMm));
            _sources = sources.ToArray();
            _smooth = smoothMax;
            _blend = blendMm;
        }

        public float EvaluateHeightMm(Vector3 p)
        {
            float h = 0f;
            foreach (IReinforcementSource s in _sources)
            {
                float v = s.EvaluateHeightMm(p);
                if (!float.IsFinite(v) || v <= 0f) continue;
                h = _smooth ? ReinforcementMath.SmoothMax(h, v, _blend) : MathF.Max(h, v);
            }
            return h;
        }
    }

    public sealed record SurfaceReinforcementSpec(
        Func<Vector3, float> OuterSurfaceSdf,   // < 0 inside the unreinforced outer body
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        float ShellWallThicknessMm,             // wall thickness of the hollow FEM shell (>= MinWallMm; 0 = solid body)
        IReinforcementSource Source)
    {
        /// <summary>Soft transition between rib and shell; also the depth of the band below the surface in which reinforcement acts.</summary>
        public float SmoothUnionMm { get; init; } = 1.5f;
        /// <summary>Lower clamp for the shell wall.</summary>
        public float MinWallMm { get; init; } = 0.8f;
        /// <summary>Safety clamp for the added height.</summary>
        public float MaxAddedHeightMm { get; init; } = 25f;
        /// <summary>true: wall thicknesses below MinWallMm are raised to MinWallMm; false: they are rejected.</summary>
        public bool EnforceMinWall { get; init; } = true;

        /// <summary>Wall thickness actually used for the hollow shell (0 = solid body).</summary>
        public float EffectiveWallMm => ShellWallThicknessMm <= 0f ? 0f : MathF.Max(MinWallMm, ShellWallThicknessMm);

        public void Validate()
        {
            if (OuterSurfaceSdf is null) throw new ArgumentNullException(nameof(OuterSurfaceSdf));
            if (Source is null) throw new ArgumentNullException(nameof(Source));
            static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
            if (!Finite(BoundsMin) || !Finite(BoundsMax) || !(BoundsMax.X > BoundsMin.X && BoundsMax.Y > BoundsMin.Y && BoundsMax.Z > BoundsMin.Z))
                throw new ArgumentException("BoundsMax must be finite and strictly greater than BoundsMin.");
            if (!float.IsFinite(ShellWallThicknessMm) || ShellWallThicknessMm < 0f)
                throw new ArgumentOutOfRangeException(nameof(ShellWallThicknessMm), "Must be >= 0 (0 = solid body).");
            if (!float.IsFinite(MinWallMm) || MinWallMm <= 0f) throw new ArgumentOutOfRangeException(nameof(MinWallMm), "Must be > 0.");
            if (!float.IsFinite(SmoothUnionMm) || SmoothUnionMm < 0f) throw new ArgumentOutOfRangeException(nameof(SmoothUnionMm), "Must be >= 0.");
            if (!float.IsFinite(MaxAddedHeightMm) || MaxAddedHeightMm <= 0f) throw new ArgumentOutOfRangeException(nameof(MaxAddedHeightMm), "Must be > 0.");
            if (!EnforceMinWall && ShellWallThicknessMm > 0f && ShellWallThicknessMm < MinWallMm)
                throw new ArgumentOutOfRangeException(nameof(ShellWallThicknessMm),
                    $"ShellWallThicknessMm {ShellWallThicknessMm} < MinWallMm {MinWallMm} and EnforceMinWall is false.");
        }
    }

    public sealed record SurfaceReinforcementResult(string ShellFemStlPath, float VolumeMm3, float SurfaceAreaMm2, bool Watertight, float MaxAddedHeightMm);

    /// <summary>Builds reinforced outer shells and the FEM-ready <c>geometry.shell_fem</c> artifact (no inner walls).</summary>
    public static class SurfaceReinforcementBuilder
    {
        public const string ShellFemArtifactKey = "geometry.shell_fem";

        /// <summary>
        /// dReinforced(p) = dOuter(p) - h(p)·w(dOuter): h is the clamped source height, w is 1 outside the body and fades
        /// smoothly to 0 within SmoothUnionMm below the surface, so points deep inside stay untouched. h == 0 returns dOuter
        /// bit-identically.
        /// </summary>
        public static Func<Vector3, float> BuildReinforcedSdf(SurfaceReinforcementSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            spec.Validate();
            Func<Vector3, float> outer = spec.OuterSurfaceSdf;
            IReinforcementSource source = spec.Source;
            float maxH = spec.MaxAddedHeightMm;
            float band = spec.SmoothUnionMm;
            return p =>
            {
                float dOuter = outer(p);
                // Outside the body, evaluate the source at the point projected onto dOuter == 0 so narrow ribs keep their true height.
                Vector3 sampleP = p;
                if (dOuter > 0f && dOuter <= maxH + 1f)
                {
                    const float eps = 0.05f;
                    var grad = new Vector3(
                        outer(p + new Vector3(eps, 0, 0)) - outer(p - new Vector3(eps, 0, 0)),
                        outer(p + new Vector3(0, eps, 0)) - outer(p - new Vector3(0, eps, 0)),
                        outer(p + new Vector3(0, 0, eps)) - outer(p - new Vector3(0, 0, eps)));
                    float gl = grad.Length();
                    if (gl > 1e-4f && float.IsFinite(gl)) sampleP = p - dOuter * (grad / gl);
                }
                float raw = source.EvaluateHeightMm(sampleP);
                float h = float.IsFinite(raw) ? Math.Clamp(raw, 0f, maxH) : 0f;
                if (h <= 0f) return dOuter;
                float w = dOuter >= 0f ? 1f
                    : band <= 0f ? 0f
                    : ReinforcementMath.SmoothStep01((dOuter + band) / band);
                return w <= 0f ? dOuter : dOuter - h * w;
            };
        }

        private static BBox3 Bounds(SurfaceReinforcementSpec spec) => new(spec.BoundsMin, spec.BoundsMax);

        /// <summary>
        /// Closed outer shell without any inner heat-exchanger walls: outside = dReinforced &lt;= 0, minus the cavity
        /// dOuter &lt; -max(MinWallMm, ShellWallThicknessMm) when ShellWallThicknessMm &gt; 0 (otherwise solid).
        /// BoundsMin/BoundsMax must enclose the body including its reinforcements.
        /// </summary>
        public static Voxels BuildShellForFem(SurfaceReinforcementSpec spec)
        {
            Func<Vector3, float> reinforced = BuildReinforcedSdf(spec);
            Voxels shell = new(new FuncImplicit(reinforced), Bounds(spec));
            float wall = spec.EffectiveWallMm;
            if (wall > 0f)
            {
                Func<Vector3, float> outer = spec.OuterSurfaceSdf;
                using Voxels cavity = new(new FuncImplicit(p => outer(p) + wall), Bounds(spec));
                shell.BoolSubtract(cavity);
            }
            return shell;
        }

        /// <summary>Writes <c>{baseName}.shell_fem.stl</c> (artifact <see cref="ShellFemArtifactKey"/>) and checks watertightness.</summary>
        public static SurfaceReinforcementResult ExportShellFemStl(SurfaceReinforcementSpec spec, string outputDirectory, string baseName = "geometry")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
            Directory.CreateDirectory(outputDirectory);
            string path = Path.Combine(outputDirectory, $"{baseName}.shell_fem.stl");

            using Voxels shell = BuildShellForFem(spec);
            List<StlTriangle> tris = HeatExchangerGeometryOps.MeshTriangles(shell);
            if (tris.Count == 0)
                throw new InvalidOperationException($"{ShellFemArtifactKey}: empty surface mesh (check OuterSurfaceSdf and bounds).");
            StlWriter.WriteBinary(path, tris);

            IReadOnlyList<StlTriangle> written = StlWriter.ReadTriangles(path);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(written);
            MeshMeasurement m = MeshMetrics.Measure(written);

            // Exact outward height of the finished surface above the unreinforced outer body (dOuter == 0).
            float maxAdded = 0f;
            foreach (StlTriangle t in written)
            {
                maxAdded = MathF.Max(maxAdded, MathF.Max(0f, spec.OuterSurfaceSdf(t.A)));
                maxAdded = MathF.Max(maxAdded, MathF.Max(0f, spec.OuterSurfaceSdf(t.B)));
                maxAdded = MathF.Max(maxAdded, MathF.Max(0f, spec.OuterSurfaceSdf(t.C)));
            }

            return new SurfaceReinforcementResult(path, m.Volume, m.SurfaceArea, open == 0 && nonManifold == 0, maxAdded);
        }

        private static float ClampedHeight(SurfaceReinforcementSpec spec, Vector3 p)
        {
            float h = spec.Source.EvaluateHeightMm(p);
            return float.IsFinite(h) ? Math.Clamp(h, 0f, spec.MaxAddedHeightMm) : 0f;
        }

        /// <summary>
        /// Adds only the outer reinforcements to an existing solid (e.g. after the inner heat exchanger is built).
        /// Material is added only where the clamped source height h &gt; 1e-4 mm, essentially outside the original body
        /// (dOuter &gt;= 0); a 0.5-voxel anchor (dOuter &gt;= -0.5·vox) ensures a watertight union, and the operation never
        /// reaches deeper into the interior. Where h == 0 the surface is left untouched (no global skin), and points for which
        /// <paramref name="portExclude"/> returns true are never filled, so ports on the outer surface stay open.
        /// <para>Must run <b>before</b> <c>HeatExchangerPartAssembler.Assemble</c>, so that all gates (watertightness,
        /// fluid connectivity/overlap, port patches) re-check the reinforced solid.</para>
        /// </summary>
        public static Voxels ApplyToSolid(Voxels solid, SurfaceReinforcementSpec spec, Func<Vector3, bool>? portExclude = null)
        {
            ArgumentNullException.ThrowIfNull(solid);
            Func<Vector3, float> reinforced = BuildReinforcedSdf(spec);
            Func<Vector3, float> outer = spec.OuterSurfaceSdf;
            float vox = Library.fVoxelSizeMM;
            float anchor = 0.5f * vox;
            float Ribs(Vector3 p)
            {
                if (ClampedHeight(spec, p) <= 1e-4f) return vox;            // no rib here: never add material
                if (portExclude is not null && portExclude(p)) return vox;  // keep ports open
                return MathF.Max(reinforced(p), -(outer(p) + anchor));      // outside the body + 0.5-voxel anchor only
            }
            using Voxels ribs = new(new FuncImplicit(Ribs), Bounds(spec));
            solid.BoolAdd(ribs);
            return solid;
        }
    }
}
