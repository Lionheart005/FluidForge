using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Outer shell + FEM reinforcement ribs + optional mounting flange, built on <see cref="SurfaceReinforcementBuilder"/> (O10).
    /// Rib heights are analytic surface fields (azimuthal arc distance to the rib centre line), so the nominal rib height is
    /// actually reached (a 3D curve distance would shave the rib crest). Modes:
    /// <list type="bullet">
    /// <item><c>smooth</c>: plain comparison shell (no ribs).</item>
    /// <item><c>helical_diagrid</c>: counter-rotating helical rib families (diagrid).</item>
    /// <item><c>load_path_tapered</c>: axial ribs, tallest / widest at the flange root (z = −100), tapering towards the free end.</item>
    /// <item><c>organic_vein</c>: wavy meridional veins following the same azimuthal breathing as the core families.</item>
    /// </list>
    /// V2: ribs run over the visible core (|z| ≤ 50 mm) and fade out smoothly before the cold ring plena (|z| &gt; 50) and
    /// additionally around both Ø40 side stubs (distance fade at r_nozzle + 6 mm), so no rib reaches into a stub.
    /// Flange: Ø150 mm, 8 mm thick (z = −103 ± 4, below the lower plenum and side stub), 8 × Ø5.5 mm bolt holes on the
    /// Ø134 mm circle. The flange and the load-case
    /// assumptions (100 N transverse / 200 N axial at the free stub, self weight, PA12_SLS, safety ≥ 2) are ASSUMPTIONS.
    /// All delegates are pure → thread-safe.
    /// </summary>
    public static class SealNoseShellRibs
    {
        public const string Smooth = "smooth";
        public const string HelicalDiagrid = "helical_diagrid";
        public const string LoadPathTapered = "load_path_tapered";
        public const string OrganicVein = "organic_vein";
        public static IReadOnlyList<string> AllModes { get; } = new[] { Smooth, HelicalDiagrid, LoadPathTapered, OrganicVein };

        public const float FlangeOuterRadiusMm = 75f;
        public const float FlangeHalfThicknessMm = 4f;
        public const float FlangeZMm = -103f;
        public const int BoltCount = 8;
        public const float BoltHoleRadiusMm = 2.75f;
        public const float BoltCircleRadiusMm = 67f;
        public const float RibFadeStartAbsZMm = 40f;
        public const float RibFadeEndAbsZMm = 50f;
        public const float NozzleClearanceMm = 6f;

        /// <summary>x ∈ [−103, 103], y ∈ [−78, 78], z ∈ [−158, 158].</summary>
        public static Vector3 BoundsMin => new(-PortManifold.ColdStubEndXMm - 3f, -FlangeOuterRadiusMm - 3f, -PortManifold.TotalHalfLengthMm - 3f);
        public static Vector3 BoundsMax => new(PortManifold.ColdStubEndXMm + 3f, FlangeOuterRadiusMm + 3f, PortManifold.TotalHalfLengthMm + 3f);

        /// <summary>
        /// O10 shell spec (ribs only). <paramref name="withFlange"/> is kept for API compatibility: the V2 flange is an explicit
        /// solid unioned by <see cref="OuterBodySdf"/> (see <see cref="FlangeSdf"/>), not an added-height source.
        /// </summary>
        public static SurfaceReinforcementSpec BuildFemShellSpec(string ribMode, float ribHeightMm = 5f, float ribWidthMm = 4f,
            int ribCount = 8, float shellWallMm = 2.6f, bool withFlange = true)
        {
            ArgumentNullException.ThrowIfNull(ribMode);
            if (!(ribHeightMm >= 0f) || !float.IsFinite(ribHeightMm)) throw new ArgumentOutOfRangeException(nameof(ribHeightMm));
            if (!(ribWidthMm > 0f) || !float.IsFinite(ribWidthMm)) throw new ArgumentOutOfRangeException(nameof(ribWidthMm));
            int n = Math.Clamp(ribCount, 1, 64);

            IReinforcementSource source = CreateRibSource(ribMode, ribHeightMm, ribWidthMm, n) ?? EmptyReinforcementSource.Instance;
            return new SurfaceReinforcementSpec(PortManifold.FullDomainSdf, BoundsMin, BoundsMax, MathF.Max(PortManifold.MinWallMm, shellWallMm), source)
            {
                MinWallMm = PortManifold.MinWallMm,
                SmoothUnionMm = 1.5f,
                MaxAddedHeightMm = 25f
            };
        }

        /// <summary>Rib height source of a mode (null for <c>smooth</c>).</summary>
        public static IReinforcementSource? CreateRibSource(string ribMode, float ribHeightMm, float ribWidthMm, int ribCount)
        {
            float R = PortManifold.CoreRadiusMm, zr = PortManifold.CoreHalfLengthMm;
            float H = ribHeightMm, hw = 0.5f * ribWidthMm;
            int n = ribCount;
            float sector = 2f * MathF.PI / n;
            switch (ribMode)
            {
                case Smooth:
                    return null;
                case HelicalDiagrid:
                {
                    float k = MathF.PI / (2f * zr);              // half a turn over the 200 mm core
                    float cosHelix = 1f / MathF.Sqrt(1f + Sq(k * R)); // arc → perpendicular distance on the surface
                    return new FieldReinforcementSource(p =>
                    {
                        float th = MathF.Atan2(p.Y, p.X);
                        float d1 = MathF.Abs(WrapSector(th - k * p.Z, sector)) * R * cosHelix;
                        float d2 = MathF.Abs(WrapSector(th + k * p.Z, sector)) * R * cosHelix;
                        return H * Profile(MathF.Min(d1, d2) / hw) * Fade(p);
                    });
                }
                case LoadPathTapered:
                    return new FieldReinforcementSource(p =>
                    {
                        float t = Math.Clamp((p.Z + RibFadeEndAbsZMm) / (2f * RibFadeEndAbsZMm), 0f, 1f); // 0 flange side, 1 free end
                        float h = H * (1f - 0.75f * t);
                        float w = hw * (1.6f - 0.9f * t);
                        float d = MathF.Abs(WrapSector(MathF.Atan2(p.Y, p.X), sector)) * R;
                        return h * Profile(d / w) * Fade(p);
                    });
                case OrganicVein:
                    return new FieldReinforcementSource(p =>
                    {
                        float th = MathF.Atan2(p.Y, p.X);
                        // same breathing as the core fields (λ = 45 / 60 mm) + gentle twist
                        float sway = 0.35f * sector * MathF.Sin(2f * MathF.PI * p.Z / 60f) + 0.15f * sector * MathF.Sin(2f * MathF.PI * p.Z / 45f + 1.3f);
                        float twist = 0.5f * MathF.PI / 180f * p.Z;
                        float d = MathF.Abs(WrapSector(th - sway - twist, sector)) * R;
                        float swell = 1f + 0.35f * MathF.Sin(2f * MathF.PI * p.Z / 45f);
                        return H * swell * Profile(d / (hw * swell)) * Fade(p);
                    });
                default:
                    throw new ArgumentException($"Unknown rib mode '{ribMode}'. Known: {string.Join(", ", AllModes)}.", nameof(ribMode));
            }
        }

        /// <summary>
        /// Flange as an explicit solid SDF: disc r ≤ 75 within z = −103 ± 4 (below the lower plenum skin at z = −96), minus
        /// 8 × Ø5.5 bolt holes on r = 67. (An added-height source would be sampled on the nearest outer surface — at r &gt; 63
        /// that is the plenum, not the neck — so the flange is unioned explicitly in <see cref="OuterBodySdf"/>.)
        /// </summary>
        public static float FlangeSdf(Vector3 p)
        {
            float r = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
            float disc = MathF.Max(r - FlangeOuterRadiusMm, MathF.Abs(p.Z - FlangeZMm) - FlangeHalfThicknessMm);
            float hole = float.NegativeInfinity;
            for (int i = 0; i < BoltCount; i++)
            {
                float a = (i + 0.5f) * 2f * MathF.PI / BoltCount;
                float dx = p.X - BoltCircleRadiusMm * MathF.Cos(a), dy = p.Y - BoltCircleRadiusMm * MathF.Sin(a);
                hole = MathF.Max(hole, BoltHoleRadiusMm - MathF.Sqrt(dx * dx + dy * dy));
            }
            return MathF.Max(disc, hole);
        }

        /// <summary>Reinforced outer body SDF (&lt; 0 inside) of a mode incl. the optional flange — used for rendering, FEM and export.</summary>
        public static Func<Vector3, float> OuterBodySdf(string ribMode, float ribHeightMm = 5f, float ribWidthMm = 4f, int ribCount = 8, bool withFlange = true)
        {
            Func<Vector3, float> reinforced = SurfaceReinforcementBuilder.BuildReinforcedSdf(BuildFemShellSpec(ribMode, ribHeightMm, ribWidthMm, ribCount, 2.6f, withFlange));
            return withFlange ? p => MathF.Min(reinforced(p), FlangeSdf(p)) : reinforced;
        }

        // -------------------------------------------------------------------------------------------------------------
        private static float Sq(float x) => x * x;

        /// <summary>Rounded rib cross-section: 1 at the centre line, 0 at |x| ≥ 1 (C¹).</summary>
        private static float Profile(float x)
        {
            float a = MathF.Abs(x);
            if (a >= 1f) return 0f;
            float s = 1f - a * a;
            return MathF.Sqrt(s);
        }

        /// <summary>Rib fade: 1 over the visible core |z| ≤ 40, smoothly 0 at |z| = 50 (before the ring plena).</summary>
        private static float EndFade(float z)
        {
            float t = Math.Clamp((MathF.Abs(z) - RibFadeStartAbsZMm) / (RibFadeEndAbsZMm - RibFadeStartAbsZMm), 0f, 1f);
            return 1f - t * t * (3f - 2f * t);
        }

        /// <summary>Additional smooth distance fade around both side stubs (0 within r_nozzle + 6 mm of a stub axis).</summary>
        public static float NozzleFade(Vector3 p)
        {
            float rClear = PortManifold.StubRadiusMm + PortManifold.DefaultShellMm + NozzleClearanceMm;
            float dTop = p.X > 0f ? MathF.Sqrt(p.Y * p.Y + Sq(p.Z - PortManifold.ColdPlenumZCentreMm)) : float.PositiveInfinity;
            float dBot = p.X < 0f ? MathF.Sqrt(p.Y * p.Y + Sq(p.Z + PortManifold.ColdPlenumZCentreMm)) : float.PositiveInfinity;
            float t = Math.Clamp((MathF.Min(dTop, dBot) - rClear) / NozzleClearanceMm, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float Fade(Vector3 p) => EndFade(p.Z) * NozzleFade(p);

        private static float WrapSector(float a, float sector) => a - sector * MathF.Round(a / sector);
    }
}
