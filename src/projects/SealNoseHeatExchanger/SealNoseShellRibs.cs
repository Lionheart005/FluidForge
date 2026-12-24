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
    /// Flange: Ø134 mm, 8 mm thick (z = −100 ± 4), 8 × Ø5.5 mm bolt holes on the Ø122 mm circle. The flange and the load-case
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

        public const float FlangeOuterRadiusMm = 67f;
        public const float FlangeHalfThicknessMm = 4f;
        public const float FlangeZMm = -PortManifold.CoreHalfLengthMm;
        public const int BoltCount = 8;
        public const float BoltHoleRadiusMm = 2.75f;
        public const float BoltCircleRadiusMm = 61f;

        public static Vector3 BoundsMin => new(-FlangeOuterRadiusMm - 3f, -FlangeOuterRadiusMm - 3f, -PortManifold.TotalHalfLengthMm - 2f);
        public static Vector3 BoundsMax => new(FlangeOuterRadiusMm + 3f, FlangeOuterRadiusMm + 3f, PortManifold.TotalHalfLengthMm + 2f);

        public static SurfaceReinforcementSpec BuildFemShellSpec(string ribMode, float ribHeightMm = 5f, float ribWidthMm = 4f,
            int ribCount = 8, float shellWallMm = 2.6f, bool withFlange = true)
        {
            ArgumentNullException.ThrowIfNull(ribMode);
            if (!(ribHeightMm >= 0f) || !float.IsFinite(ribHeightMm)) throw new ArgumentOutOfRangeException(nameof(ribHeightMm));
            if (!(ribWidthMm > 0f) || !float.IsFinite(ribWidthMm)) throw new ArgumentOutOfRangeException(nameof(ribWidthMm));
            int n = Math.Clamp(ribCount, 1, 64);

            var sources = new List<IReinforcementSource>();
            IReinforcementSource? ribs = CreateRibSource(ribMode, ribHeightMm, ribWidthMm, n);
            if (ribs != null) sources.Add(ribs);
            if (withFlange) sources.Add(new FieldReinforcementSource(FlangeHeight));

            IReinforcementSource source = sources.Count switch
            {
                0 => EmptyReinforcementSource.Instance,
                1 => sources[0],
                _ => new CompositeReinforcementSource(sources, smoothMax: false)
            };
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
                        return H * Profile(MathF.Min(d1, d2) / hw) * EndFade(p.Z);
                    });
                }
                case LoadPathTapered:
                    return new FieldReinforcementSource(p =>
                    {
                        float t = Math.Clamp((p.Z + zr) / (2f * zr), 0f, 1f); // 0 at the flange root, 1 at the free end
                        float h = H * (1f - 0.75f * t);
                        float w = hw * (1.6f - 0.9f * t);
                        float d = MathF.Abs(WrapSector(MathF.Atan2(p.Y, p.X), sector)) * R;
                        return h * Profile(d / w) * EndFade(p.Z);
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
                        return H * swell * Profile(d / (hw * swell)) * EndFade(p.Z);
                    });
                default:
                    throw new ArgumentException($"Unknown rib mode '{ribMode}'. Known: {string.Join(", ", AllModes)}.", nameof(ribMode));
            }
        }

        /// <summary>Flange as added height: solid ring out to Ø134 within z = −100 ± 4, bolt holes cut to height 0.</summary>
        public static float FlangeHeight(Vector3 p)
        {
            if (MathF.Abs(p.Z - FlangeZMm) > FlangeHalfThicknessMm) return 0f;
            float r = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
            if (r > FlangeOuterRadiusMm) return 0f;
            for (int i = 0; i < BoltCount; i++)
            {
                float a = (i + 0.5f) * 2f * MathF.PI / BoltCount;
                float dx = p.X - BoltCircleRadiusMm * MathF.Cos(a), dy = p.Y - BoltCircleRadiusMm * MathF.Sin(a);
                if (dx * dx + dy * dy < BoltHoleRadiusMm * BoltHoleRadiusMm) return 0f;
            }
            return FlangeOuterRadiusMm - PortManifold.CoreRadiusMm + 1f;
        }

        /// <summary>Reinforced outer body SDF (&lt; 0 inside) of a mode — convenience for rendering and checks.</summary>
        public static Func<Vector3, float> OuterBodySdf(string ribMode, float ribHeightMm = 5f, float ribWidthMm = 4f, int ribCount = 8, bool withFlange = true)
            => SurfaceReinforcementBuilder.BuildReinforcedSdf(BuildFemShellSpec(ribMode, ribHeightMm, ribWidthMm, ribCount, 2.6f, withFlange));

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

        /// <summary>Ribs run over the core and fade out within the first 10 mm of the transition zones.</summary>
        private static float EndFade(float z)
        {
            float over = MathF.Abs(z) - PortManifold.CoreHalfLengthMm;
            if (over <= 0f) return 1f;
            float t = Math.Clamp(over / 10f, 0f, 1f);
            return 1f - t * t * (3f - 2f * t);
        }

        private static float WrapSector(float a, float sector) => a - sector * MathF.Round(a / sector);
    }
}
