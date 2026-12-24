using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>One named cut-away. Convention (as <see cref="HiresExportOptions.CutOutSdf"/>): <c>CutOutSdf(p) &lt; 0</c> is REMOVED.</summary>
    public sealed record SealNoseCutVariant(string Name, string Title, string Description, Func<Vector3, float> CutOutSdf);

    /// <summary>
    /// Flagship cut-away explorer + Blender export of the Phase-3 winner (default <c>tpms_hybrid_deep_08</c>) combined with
    /// the FEM-winning outer shell <c>helical_diagrid</c> (Ø134 flange, 8 × Ø5.5 bolt holes, 8 counter-rotating ribs 5 mm × 4 mm).
    /// Performance: <see cref="PortManifold.BuildFullSpec"/> normalises the core field exactly once (port bias via
    /// ApplyNormalized); <see cref="SealNoseSdfs.From"/> then only adds its cheap central-difference <c>D()</c>. No further
    /// BlendNormalized is applied here (a nested normalisation would cost ~7× per evaluation).
    /// </summary>
    public static class SealNoseFinalExporter
    {
        public const string DefaultVariantId = "tpms_hybrid_deep_08";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        // =============================================================================================================
        // Cut variants
        // =============================================================================================================
        public static IReadOnlyList<SealNoseCutVariant> CutVariants { get; } = BuildCutVariants();

        private static IReadOnlyList<SealNoseCutVariant> BuildCutVariants()
        {
            float zr = PortManifold.CoreHalfLengthMm;
            float k = MathF.PI / (2f * zr); // same helix pitch as the helical_diagrid ribs (half a turn over the core)

            return new[]
            {
                new SealNoseCutVariant("v1_half_plane", "Half-plane longitudinal section",
                    "Classic clean section: y < 0 removed. Shows the full stub-to-stub architecture (4 × Ø40 stubs, transition lofts, " +
                    "twisted TPMS core, hot/cold separation) and the diagrid ribs in profile.",
                    p => p.Y),

                new SealNoseCutVariant("v2_helical_window", "Sculptural helical window",
                    "A 150° sector whose centre rotates around z with the diagrid helix pitch (k = π/200 mm⁻¹); only over the core " +
                    "(|z| ≤ 110 mm), so stubs and flange stay intact. Keeps ~58 % of the shell — museum look along the ribs.",
                    p =>
                    {
                        float th = MathF.Atan2(p.Y, p.X);
                        float centre = -0.5f * MathF.PI + k * p.Z;
                        float ang = MathF.Abs(Wrap(th - centre)) - 75f * MathF.PI / 180f;
                        float r = MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y), 1f);
                        return MathF.Max(ang * r, MathF.Abs(p.Z) - (zr + 10f));
                    }),

                new SealNoseCutVariant("v3_stepped_quarter_plus_core", "Stepped museum section",
                    "Middle (|z| ≤ 60 mm) opened by 180° (y < 0), free end (z > 60) only a 90° quarter (x < 0 ∧ y < 0), flange end " +
                    "(z < −60) fully closed. The diagrid shell acts as a bridge framing the exposed TPMS core.",
                    p => MathF.Min(
                        MathF.Max(p.Y, MathF.Abs(p.Z) - 60f),
                        MathF.Max(MathF.Max(p.X, p.Y), 60f - p.Z))),

                new SealNoseCutVariant("v4_curved_scoop", "Curved scoop / organ cut",
                    "A soft ellipsoidal scoop (centre (0, −58, +10), radii 46/58/78 mm) from the side through shell and core; flange " +
                    "and stubs stay complete, the interior bulges out like a dissected organ.",
                    p =>
                    {
                        Vector3 c = new(0f, -58f, 10f), r = new(46f, 58f, 78f);
                        Vector3 q = (p - c) / r;
                        return (q.Length() - 1f) * MathF.Min(r.X, MathF.Min(r.Y, r.Z));
                    }),

                new SealNoseCutVariant("v5_triple_slice_stair", "Diagonal oblique section",
                    "Oblique plane 0.85·y + 0.35·z < 0 removed: exposes cross-section and longitudinal run plus the stubs at once.",
                    p => (0.85f * p.Y + 0.35f * p.Z) / MathF.Sqrt(0.85f * 0.85f + 0.35f * 0.35f)),
            };
        }

        public static SealNoseCutVariant GetCut(string name) =>
            CutVariants.FirstOrDefault(c => c.Name == name)
            ?? throw new ArgumentException($"Unknown cut '{name}'. Known: {string.Join(", ", CutVariants.Select(c => c.Name))}.", nameof(name));

        // =============================================================================================================
        // Variant loading (with standalone fallback)
        // =============================================================================================================
        public static SealNosePhase3Variant LoadVariant(string repoRoot, string variantId)
        {
            string json = Path.Combine(SealNosePhase3.Phase3Dir(repoRoot), "phase3_results.json");
            if (File.Exists(json))
            {
                try
                {
                    SealNosePhase3Variant? v = SealNosePhase3.LoadVariant(json, variantId);
                    if (v != null) return v;
                    Console.WriteLine($"[final] variant '{variantId}' not found in {json} — using fallback.");
                }
                catch (Exception ex) { Console.WriteLine($"[final] cannot read {json}: {ex.GetType().Name}: {ex.Message} — using fallback."); }
            }
            else Console.WriteLine($"[final] {json} missing — using fallback.");

            if (variantId != DefaultVariantId)
                throw new InvalidOperationException($"No fallback parameters for '{variantId}' (only {DefaultVariantId}).");
            return FallbackWinner();
        }

        /// <summary>Resolved parameters of tpms_hybrid_deep_08 as stored in phase3_results.json.</summary>
        public static SealNosePhase3Variant FallbackWinner()
        {
            var prm = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["KindWeightGyroid"] = 0.659540132776711,
                ["KindWeightSchwarzD"] = 0.5542394153043358,
                ["KindWeightSplitP"] = 0.06027259009841507,
                ["CellSizeMm"] = 6.617826209361159,
                ["StretchZ"] = 2.868498442591239,
                ["TwistDegPerMm"] = -0.7508400561376057,
                ["WallMm"] = 0.9125015663194407
            };
            return new SealNosePhase3Variant
            {
                Id = DefaultVariantId,
                Stage = "deep",
                Family = SealNoseFamilyGenerators.TpmsHybrid,
                Parameters = prm,
                Seed = 109,
                WallMm = 0.9125016f
            };
        }

        /// <summary>Full part SDFs. BuildFullSpec normalises once; SealNoseSdfs.From adds only D() — no double normalisation.</summary>
        public static SealNoseSdfs BuildSdfs(SealNosePhase3Variant v, string ribMode)
        {
            TwoFluidFieldSpec spec = SealNosePhase3.BuildFullSpec(v);
            return SealNoseSdfs.From(spec, ribMode);
        }

        // =============================================================================================================
        // Cut renders
        // =============================================================================================================
        public static void RenderCutVariants(string repoRoot, string variantId = DefaultVariantId, string ribMode = SealNoseShellRibs.HelicalDiagrid)
        {
            SealNosePhase3Variant v = LoadVariant(repoRoot, variantId);
            SealNoseSdfs s = BuildSdfs(v, ribMode);
            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            var opt = new RenderOptions { Width = 1200, Height = 760, SdfResolutionScale = 0.5f, SdfMaxSteps = 180 };

            var md = new StringBuilder();
            md.AppendLine($"# Cut variants — {v.Id} + {ribMode}");
            md.AppendLine();
            md.AppendLine("Convention: `cutOutSdf(p) < 0` is removed; every layer is rendered as `max(layerSdf, -cutOutSdf)`. " +
                          "Layers: hot (amber), cold (ice blue), core solid + shell/ribs/flange (titanium grey).");
            md.AppendLine();

            foreach (SealNoseCutVariant c in CutVariants)
            {
                var sw = Stopwatch.StartNew();
                string png = Path.Combine(media, $"cut_variant_{c.Name}.png");
                try
                {
                    SealNoseStlRenderer.RenderSdf(Layers(s, c.CutOutSdf), SealNoseShellRibs.BoundsMin, SealNoseShellRibs.BoundsMax, png, opt);
                    Console.WriteLine(Inv($"[final/cut] {c.Name}: {sw.Elapsed.TotalSeconds:F1} s → {png}"));
                }
                catch (Exception ex) { Console.WriteLine($"[final/cut] {c.Name}: {ex.GetType().Name}: {ex.Message}"); }

                md.AppendLine($"## `{c.Name}` — {c.Title}");
                md.AppendLine();
                md.AppendLine(c.Description);
                md.AppendLine();
                md.AppendLine($"![{c.Name}](media/cut_variant_{c.Name}.png)");
                md.AppendLine();
            }
            md.AppendLine("Export: `SealNoseFinalExporter.ExportFinalBundle(repoRoot, variantId, ribMode, cutName, voxelSizeMm)`.");
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "cut_variants.md"), md.ToString());
        }

        private static RenderSdfLayer[] Layers(SealNoseSdfs s, Func<Vector3, float>? cut)
        {
            Func<Vector3, float> hot = s.Hot, cold = s.Cold, solid = p => MathF.Min(s.CoreSolid(p), s.ShellAndRibs(p));
            if (cut != null)
            {
                Func<Vector3, float> h0 = hot, c0 = cold, s0 = solid;
                hot = p => MathF.Max(h0(p), -cut(p));
                cold = p => MathF.Max(c0(p), -cut(p));
                solid = p => MathF.Max(s0(p), -cut(p));
            }
            return new[]
            {
                new RenderSdfLayer(hot, SealNoseStlRenderer.HotColor),
                new RenderSdfLayer(cold, SealNoseStlRenderer.ColdColor),
                new RenderSdfLayer(solid, SealNoseStlRenderer.SolidColor)
            };
        }

        // =============================================================================================================
        // Final export bundle
        // =============================================================================================================
        public sealed class FinalFileInfo
        {
            public string Name { get; init; } = "";
            public string RelativePath { get; init; } = "";
            public ulong TriangleCount { get; init; }
            public double VolumeMm3 { get; init; }
            public double SizeMb { get; init; }
            public float[] BoundsMin { get; init; } = Array.Empty<float>();
            public float[] BoundsMax { get; init; } = Array.Empty<float>();
            public string Sha256 { get; init; } = "";
        }

        public sealed class FinalManifest
        {
            public string Project { get; init; } = "SealNoseHeatExchanger";
            public string Variant { get; init; } = "";
            public string Family { get; init; } = "";
            public int Seed { get; init; }
            public Dictionary<string, double> Parameters { get; init; } = new();
            public float WallMm { get; init; }
            public string RibMode { get; init; } = "";
            public string RibSpec { get; init; } = "";
            public string CutName { get; init; } = "";
            public string CutDescription { get; init; } = "";
            public string CutConvention { get; init; } = "keepSdf = max(solidSdf, -cutOutSdf); cutOutSdf < 0 is removed";
            public float VoxelSizeMm { get; init; }
            public float SlabHeightMm { get; init; }
            public float MaxSimplificationErrorMm { get; init; }
            public bool ProjectToSdf { get; init; }
            public string DeviationNote { get; init; } = "";
            public string BlenderImport { get; init; } = "";
            public float[] BoundsMin { get; init; } = Array.Empty<float>();
            public float[] BoundsMax { get; init; } = Array.Empty<float>();
            public ulong TotalTriangles { get; init; }
            public double TotalSizeMb { get; init; }
            public double ExportSeconds { get; init; }
            public string CreatedUtc { get; init; } = "";
            public List<FinalFileInfo> Files { get; init; } = new();
        }

        public static FinalManifest ExportFinalBundle(string repoRoot, string variantId = DefaultVariantId, string ribMode = SealNoseShellRibs.HelicalDiagrid,
            string cutName = "v2_helical_window", float voxelSizeMm = 0.35f)
        {
            if (!(voxelSizeMm > 0f) || !float.IsFinite(voxelSizeMm)) throw new ArgumentOutOfRangeException(nameof(voxelSizeMm));
            SealNoseCutVariant cut = GetCut(cutName);
            SealNosePhase3Variant v = LoadVariant(repoRoot, variantId);
            SealNoseSdfs s = BuildSdfs(v, ribMode);
            Vector3 bmin = SealNoseShellRibs.BoundsMin, bmax = SealNoseShellRibs.BoundsMax;
            string outDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "final");
            Directory.CreateDirectory(outDir);

            // ---- disk / RAM sanity ------------------------------------------------------------------------------------
            Vector3 ext = bmax - bmin;
            long nx = (long)MathF.Ceiling(ext.X / voxelSizeMm) + 5, ny = (long)MathF.Ceiling(ext.Y / voxelSizeMm) + 5, nz = (long)MathF.Ceiling(ext.Z / voxelSizeMm) + 5;
            double layerMb = 2.0 * nx * ny * sizeof(float) / 1e6;
            // rough: surface area ~ 1.5e5 mm² (TPMS dense) → ~2 tris per voxel² of surface, 50 B per tri, 8 files
            double estTris = 2.0 * 1.5e5 / (voxelSizeMm * voxelSizeMm);
            double estGb = 8 * estTris * 50 / 1e9;
            Console.WriteLine(Inv($"[final] grid {nx}×{ny}×{nz} @ {voxelSizeMm:F2} mm, layer buffers ≈ {layerMb:F1} MB, est. ≤ {estTris / 1e6:F1} M tris/file, ≤ {estGb:F1} GB total"));
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outDir))!);
                double freeGb = drive.AvailableFreeSpace / 1e9;
                Console.WriteLine(Inv($"[final] free disk {freeGb:F1} GB"));
                if (freeGb < estGb * 1.2) Console.WriteLine("[final] WARNING: free disk space may be insufficient for the estimate.");
            }
            catch (Exception ex) { Console.WriteLine($"[final] disk check skipped: {ex.Message}"); }

            var opt = new HiresExportOptions
            {
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = 12f,
                SimplifyFlatRegions = true,
                MaxSimplificationErrorMm = MathF.Max(0.04f, 0.12f * voxelSizeMm),
                ProjectToSdf = true,
                ProjectionIterations = 3,
                CutOutSdf = cut.CutOutSdf
            };
            var asm = new HiresAssembly
            {
                ProjectName = "SealNoseHeatExchanger",
                VariantId = $"{v.Id}+{ribMode}",
                Full = s.Full,
                BoundsMin = bmin,
                BoundsMax = bmax,
                Core = s.CoreSolid,
                Shell = s.ShellAndRibs,
                FluidHot = s.Hot,
                FluidCold = s.Cold
            };

            var sw = Stopwatch.StartNew();
            HiresExportManifest baseManifest = TwoFluidHiresExporter.ExportAssembly(asm, outDir, opt);
            double secs = sw.Elapsed.TotalSeconds;

            var files = new List<FinalFileInfo>();
            foreach (HiresPartManifest f in baseManifest.Files)
            {
                double mb = new FileInfo(Path.Combine(outDir, f.RelativePath)).Length / 1e6;
                files.Add(new FinalFileInfo
                {
                    Name = f.Name, RelativePath = f.RelativePath, TriangleCount = f.TriangleCount, VolumeMm3 = f.VolumeMm3,
                    SizeMb = Math.Round(mb, 3), BoundsMin = f.BoundsMin, BoundsMax = f.BoundsMax, Sha256 = f.Sha256
                });
                Console.WriteLine(Inv($"[final] {f.RelativePath,-24} {f.TriangleCount,12:N0} tris  {mb,9:F1} MB  {f.VolumeMm3 / 1000.0,10:F1} cm³"));
            }
            ulong total = (ulong)files.Sum(f => (double)f.TriangleCount);
            double totalMb = files.Sum(f => f.SizeMb);
            Console.WriteLine(Inv($"[final] total {total:N0} tris, {totalMb:F1} MB, {secs:F1} s → {outDir}"));

            var manifest = new FinalManifest
            {
                Variant = v.Id,
                Family = v.Family,
                Seed = v.Seed,
                Parameters = new Dictionary<string, double>(v.Parameters, StringComparer.Ordinal),
                WallMm = v.WallMm,
                RibMode = ribMode,
                RibSpec = "8 counter-rotating helical ribs, 5 mm high, 4 mm wide; flange Ø134 × 8 mm at z = −100, 8 × Ø5.5 bolt holes on Ø122",
                CutName = cut.Name,
                CutDescription = cut.Description,
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = opt.SlabHeightMm,
                MaxSimplificationErrorMm = opt.MaxSimplificationErrorMm,
                ProjectToSdf = opt.ProjectToSdf,
                DeviationNote = string.Format(CultureInfo.InvariantCulture,
                    "Target spec was 0.2 mm voxel / 10–25 M triangles for full.stl; exported at {0:F2} mm " +
                    "(full.stl = {1:N0} tris) for disk/RAM/runtime. " +
                    "Re-run ExportFinalBundle with voxelSizeMm = 0.2 for the full-resolution deliverable.",
                    voxelSizeMm, files.FirstOrDefault(f => f.Name == "full")?.TriangleCount ?? 0),
                BlenderImport = "File > Import > STL: scale = 0.001 (mm → m), Forward −Y / Up Z; then Mesh > Clean Up > Merge by Distance (≈ 0.0001 m) " +
                                "and Object > Shade Smooth (or Shade Auto Smooth 30°). All files share one coordinate system — import together.",
                BoundsMin = new[] { bmin.X, bmin.Y, bmin.Z },
                BoundsMax = new[] { bmax.X, bmax.Y, bmax.Z },
                TotalTriangles = total,
                TotalSizeMb = Math.Round(totalMb, 3),
                ExportSeconds = Math.Round(secs, 1),
                CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Files = files
            };
            // overwrites the generic manifest of ExportAssembly with the extended one (same file name)
            File.WriteAllText(Path.Combine(outDir, "export-manifest.json"), JsonSerializer.Serialize(manifest, Json));

            // ---- hero renders -------------------------------------------------------------------------------------
            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            var hero = new RenderOptions { Width = 1600, Height = 1000, SdfResolutionScale = 0.65f, SdfMaxSteps = 200 };
            try
            {
                SealNoseStlRenderer.RenderSdf(Layers(s, null), bmin, bmax, Path.Combine(media, "final_hero_full.png"), hero);
                SealNoseStlRenderer.RenderSdf(Layers(s, cut.CutOutSdf), bmin, bmax, Path.Combine(media, "final_hero_cut.png"), hero);
                Console.WriteLine("[final] hero renders written (final_hero_full.png, final_hero_cut.png)");
            }
            catch (Exception ex) { Console.WriteLine($"[final] hero render failed: {ex.GetType().Name}: {ex.Message}"); }

            return manifest;
        }

        // =============================================================================================================
        private static float Wrap(float a) => a - 2f * MathF.PI * MathF.Round(a / (2f * MathF.PI));
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
