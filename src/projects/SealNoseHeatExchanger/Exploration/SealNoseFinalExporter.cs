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
    /// <summary>
    /// One named cut-away. Convention (as <see cref="HiresExportOptions.CutOutSdf"/>): <c>CutOutSdf(p) &lt; 0</c> is REMOVED.
    /// <see cref="EdgeFocus"/> / <see cref="EdgeCamera"/> locate a representative cut edge for the 30 × 30 mm macro render.
    /// </summary>
    public sealed record SealNoseCutVariant(string Name, string Title, string Description, Func<Vector3, float> CutOutSdf,
        Vector3 EdgeFocus, Vector3 EdgeCamera);

    /// <summary>
    /// Phase 5: V2 cut-away study + hi-res (≤ 0.25 mm) STL bundle of the winner with hard post-export gates (core solid
    /// fraction, K4 watertightness of every file) and real streaming STL renders + 30 × 30 mm flat-normal macro zooms.
    /// <see cref="PortManifold.BuildFullSpec"/> normalises the family field exactly once (K1); no further normalisation here.
    /// </summary>
    public static class SealNoseFinalExporter
    {
        public const string DefaultVariantId = "macro_tpms_hybrid_default";
        public const float DefaultVoxelSizeMm = 0.22f;
        /// <summary>B3 guard: coarser exports are rejected outright.</summary>
        public const float MaxVoxelSizeMm = 0.30f;
        public const float CoreSolidFractionMin = 0.25f, CoreSolidFractionMax = 0.48f;
        public const float MacroBoxMm = 30f;
        public const int MacroPx = 1200;

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
            PropertyNameCaseInsensitive = true
        };

        // =============================================================================================================
        // Cut variants (V2)
        // =============================================================================================================
        public static IReadOnlyList<SealNoseCutVariant> CutVariants { get; } = BuildCutVariants();

        private static IReadOnlyList<SealNoseCutVariant> BuildCutVariants()
        {
            const float windowHalfDeg = 77.5f; // 155° window
            float coreZ = PortManifold.ColdMaxAbsZMm; // |z| ≤ 95: ribs, flange and all four stubs stay intact
            float k = MathF.PI / (2f * PortManifold.CoreHalfLengthMm);

            return new[]
            {
                new SealNoseCutVariant("v1_half_plane", "Half-plane longitudinal section (y = 0)",
                    "y < 0 removed: shows both axial hot bells (z = ±155), both cold ring plena, both ±X cold stubs (x = ±100) and the " +
                    "complete organic core with its hard hot/cold separation in one view.",
                    p => p.Y,
                    new Vector3(0f, 0f, 0f), new Vector3(0f, -1f, 0.2f)),

                new SealNoseCutVariant("v2_helical_window", "155° helical window",
                    "A 155° sector whose centre follows the diagrid helix (k = π/200 mm⁻¹), only along the core |z| ≤ 95 mm: ribs, " +
                    "flange and all four stubs stay intact — museum look.",
                    p =>
                    {
                        float th = MathF.Atan2(p.Y, p.X);
                        float centre = -0.5f * MathF.PI + k * p.Z;
                        float ang = MathF.Abs(Wrap(th - centre)) - windowHalfDeg * MathF.PI / 180f;
                        float r = MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y), 1f);
                        return MathF.Max(ang * r, MathF.Abs(p.Z) - coreZ);
                    },
                    new Vector3(0f, -45f, 0f), new Vector3(0f, -1f, 0.25f)),

                new SealNoseCutVariant("v3_stepped_organ", "Stepped organ section",
                    "Upper half (z > 0, y < 0) opened 180°, lower half only a 90° sector (x < 0, y < 0): shows the channel cross-section " +
                    "AND the transition of the top cold stub into its ring plenum.",
                    p => MathF.Min(MathF.Max(p.Y, -p.Z), MathF.Max(MathF.Max(p.X, p.Y), p.Z)),
                    new Vector3(0f, 0f, 40f), new Vector3(0f, -1f, 0.3f)),

                new SealNoseCutVariant("v4_curved_scoop", "Curved scoop",
                    "Organic ellipsoidal scoop from the flank (centre (0, −62, 0), radii 42/44/70 mm): all four stubs and the flange " +
                    "stay complete, the core bulges out like a dissected organ.",
                    p =>
                    {
                        Vector3 c = new(0f, -62f, 0f), r = new(42f, 44f, 70f);
                        Vector3 q = (p - c) / r;
                        return (q.Length() - 1f) * MathF.Min(r.X, MathF.Min(r.Y, r.Z));
                    },
                    new Vector3(0f, -22f, 0f), new Vector3(0f, -1f, 0.2f)),
            };
        }

        public static SealNoseCutVariant GetCut(string name) =>
            CutVariants.FirstOrDefault(c => c.Name == name)
            ?? throw new ArgumentException($"Unknown cut '{name}'. Known: {string.Join(", ", CutVariants.Select(c => c.Name))}.", nameof(name));

        // =============================================================================================================
        // Variant loading: inline JSON | JSON file | id in phase3 results / candidates | default fallback
        // =============================================================================================================
        public static SealNosePhase3Variant LoadVariant(string repoRoot, string variant)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(variant);
            string v = variant.Trim();
            if (v.StartsWith('{')) return ParseVariantJson(v);
            if (File.Exists(v)) return ParseVariantJson(File.ReadAllText(v));

            string p3 = SealNosePhase3.Phase3Dir(repoRoot);
            string resultsJson = Path.Combine(p3, "phase3_results.json");
            if (File.Exists(resultsJson))
            {
                try { if (SealNosePhase3.LoadVariant(resultsJson, v) is { } found) return found; }
                catch (Exception ex) { Console.WriteLine($"[final] cannot read {resultsJson}: {ex.Message}"); }
            }
            string cand = Path.Combine(p3, "candidates", v + ".json");
            if (File.Exists(cand)) return ParseVariantJson(File.ReadAllText(cand));

            if (v != DefaultVariantId)
                throw new InvalidOperationException($"Variant '{v}' not found (inline JSON, file, phase3_results.json, phase3/candidates); only '{DefaultVariantId}' has a fallback.");
            return FallbackWinner();
        }

        /// <summary>Accepts a <see cref="SealNosePhase3Variant"/> JSON or a Phase 3.2 <see cref="SealNoseVariantRecord"/> JSON.</summary>
        public static SealNosePhase3Variant ParseVariantJson(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            bool phase3 = doc.RootElement.TryGetProperty("WallMm", out _) || doc.RootElement.TryGetProperty("Stage", out _);
            if (phase3)
            {
                SealNosePhase3Variant p = JsonSerializer.Deserialize<SealNosePhase3Variant>(json, Json) ?? throw new InvalidDataException("empty variant JSON");
                if (!(p.WallMm > 0f)) p.WallMm = SealNoseFamilyGenerators.WallMm(p.Family, p.Parameters);
                return p;
            }
            SealNoseVariantRecord r = JsonSerializer.Deserialize<SealNoseVariantRecord>(json, Json) ?? throw new InvalidDataException("empty variant JSON");
            return SealNosePhase3.FromRecord(r);
        }

        /// <summary>V2 fallback: macro_tpms_hybrid defaults, seed 0. The real winner comes from Phase 3.</summary>
        public static SealNosePhase3Variant FallbackWinner()
        {
            Dictionary<string, double> prm = SealNoseFamilyGenerators.DefaultParameters(SealNoseFamilyGenerators.MacroTpmsHybrid);
            return new SealNosePhase3Variant
            {
                Id = DefaultVariantId,
                Stage = "default",
                Family = SealNoseFamilyGenerators.MacroTpmsHybrid,
                Parameters = prm,
                Seed = 0,
                WallMm = SealNoseFamilyGenerators.WallMm(SealNoseFamilyGenerators.MacroTpmsHybrid, prm)
            };
        }

        public static SealNoseSdfs BuildSdfs(SealNosePhase3Variant v, string ribMode)
            => SealNoseSdfs.From(SealNosePhase3.BuildFullSpec(v), ribMode);

        // =============================================================================================================
        // Cut study renders
        // =============================================================================================================
        public static void RenderCutawayStudy(string repoRoot, string variant = DefaultVariantId, string ribMode = SealNoseShellRibs.HelicalDiagrid)
        {
            SealNosePhase3Variant v = LoadVariant(repoRoot, variant);
            SealNoseSdfs s = BuildSdfs(v, ribMode);
            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            var opt = new RenderOptions { Width = 1200, Height = 760, SdfResolutionScale = 0.5f, SdfMaxSteps = 180 };

            var md = new StringBuilder();
            md.AppendLine($"# V2 cut-away study — {v.Id} + {ribMode}");
            md.AppendLine();
            md.AppendLine("Convention: `cutOutSdf(p) < 0` is removed; layers: hot (amber), cold (ice blue), core + shell/ribs/flange (titanium).");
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
            md.AppendLine("Export: `SealNoseFinalExporter.ExportFinalBundle(repoRoot, variant, ribMode, cutName, voxelSizeMm ≤ 0.30)`.");
            Directory.CreateDirectory(SealNoseExplorer.LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "cut_variants.md"), md.ToString());
        }

        /// <summary>Legacy name of <see cref="RenderCutawayStudy"/>.</summary>
        public static void RenderCutVariants(string repoRoot, string variantId = DefaultVariantId, string ribMode = SealNoseShellRibs.HelicalDiagrid)
            => RenderCutawayStudy(repoRoot, variantId, ribMode);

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
            public long OpenEdges { get; set; } = -1;
            public long NonManifoldEdges { get; set; } = -1;
            public bool Watertight { get; set; }
        }

        public sealed class FinalGates
        {
            /// <summary>Gated value (= <see cref="CoreZoneSolidFraction"/>).</summary>
            public double CoreSolidFraction { get; set; } = double.NaN;
            /// <summary>solid / (solid + hot + cold) sampled in the pure core zone r ≤ 53, |z| ≤ 95 (1.0 mm grid, uncut).</summary>
            public double CoreZoneSolidFraction { get; set; } = double.NaN;
            /// <summary>Vol(core) / (Vol(core) + Vol(hot) + Vol(cold)) from the exported (cut) part STLs — logged only.</summary>
            public double OverallSolidFraction { get; set; } = double.NaN;
            public bool FractionsPlausible { get; set; }
            public bool VolumeGatePassed { get; set; }
            public bool WatertightGatePassed { get; set; }
            public List<string> Violations { get; set; } = new();
            public List<string> Renders { get; set; } = new();
            public bool Passed => VolumeGatePassed && WatertightGatePassed && FractionsPlausible;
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
            public string CutName { get; init; } = "";
            public string CutDescription { get; init; } = "";
            public string CutConvention { get; init; } = "keepSdf = max(solidSdf, -cutOutSdf); cutOutSdf < 0 is removed";
            public float VoxelSizeMm { get; init; }
            public float SlabHeightMm { get; init; }
            public float MaxSimplificationErrorMm { get; init; }
            public bool ProjectToSdf { get; init; }
            public string BlenderImport { get; init; } = "";
            public float[] BoundsMin { get; init; } = Array.Empty<float>();
            public float[] BoundsMax { get; init; } = Array.Empty<float>();
            public ulong TotalTriangles { get; init; }
            public double TotalSizeMb { get; init; }
            public double ExportSeconds { get; init; }
            public string CreatedUtc { get; init; } = "";
            public List<FinalFileInfo> Files { get; init; } = new();
            public FinalGates Gates { get; init; } = new();
        }

        /// <summary>Throws for voxel sizes above <see cref="MaxVoxelSizeMm"/> (B3 guard) or non-positive / non-finite values.</summary>
        public static void ValidateVoxelSize(float voxelSizeMm)
        {
            if (!(voxelSizeMm > 0f) || !float.IsFinite(voxelSizeMm))
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), voxelSizeMm, "voxel size must be positive and finite");
            if (voxelSizeMm > MaxVoxelSizeMm)
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), voxelSizeMm,
                    Inv($"final export requires voxelSizeMm ≤ {MaxVoxelSizeMm:F2} mm (B3 guard, default {DefaultVoxelSizeMm:F2} mm)"));
        }

        /// <summary>Volume gate: Vol(core) / (Vol(core) + Vol(hot) + Vol(cold)).</summary>
        public static double CoreSolidFraction(double core, double hot, double cold)
        {
            double total = core + hot + cold;
            return total > 0 ? core / total : double.NaN;
        }

        /// <summary>
        /// solid / (solid + hot + cold) on a cell-centred <paramref name="dxMm"/> grid restricted to the pure core zone
        /// r ≤ 53 mm, |z| ≤ 95 mm (no bells, plena or skin). Solid = neither hot nor cold.
        /// </summary>
        public static double CoreZoneSolidFraction(Func<Vector3, float> hot, Func<Vector3, float> cold, float dxMm = 1.0f)
        {
            float rMax = PortManifold.HotCoreRadiusMm, zMax = PortManifold.ColdMaxAbsZMm;
            int nxy = (int)MathF.Ceiling(2f * rMax / dxMm), nz = (int)MathF.Ceiling(2f * zMax / dxMm);
            long solid = 0, fluid = 0;
            System.Threading.Tasks.Parallel.For(0, nz, k =>
            {
                long ls = 0, lf = 0;
                float z = -zMax + (k + 0.5f) * dxMm;
                for (int j = 0; j < nxy; j++)
                    for (int i = 0; i < nxy; i++)
                    {
                        var p = new Vector3(-rMax + (i + 0.5f) * dxMm, -rMax + (j + 0.5f) * dxMm, z);
                        if (p.X * p.X + p.Y * p.Y > rMax * rMax) continue;
                        if (hot(p) < 0f || cold(p) < 0f) lf++; else ls++;
                    }
                System.Threading.Interlocked.Add(ref solid, ls);
                System.Threading.Interlocked.Add(ref fluid, lf);
            });
            long total = solid + fluid;
            return total > 0 ? (double)solid / total : double.NaN;
        }

        public static FinalManifest ExportFinalBundle(string repoRoot, string variantId = DefaultVariantId, string ribMode = SealNoseShellRibs.HelicalDiagrid,
            string cutName = "v2_helical_window", float voxelSizeMm = DefaultVoxelSizeMm)
        {
            ValidateVoxelSize(voxelSizeMm); // before ANY work
            SealNoseCutVariant cut = GetCut(cutName);
            SealNosePhase3Variant v = LoadVariant(repoRoot, variantId);
            SealNoseSdfs s = BuildSdfs(v, ribMode);
            Vector3 bmin = SealNoseShellRibs.BoundsMin, bmax = SealNoseShellRibs.BoundsMax;
            string outDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "final");
            Directory.CreateDirectory(outDir);

            Vector3 ext = bmax - bmin;
            double estTris = 2.0 * 1.5e5 / (voxelSizeMm * voxelSizeMm);
            double estGb = 8 * estTris * 50 / 1e9;
            Console.WriteLine(Inv($"[final] grid ≈ {ext.X / voxelSizeMm:F0}×{ext.Y / voxelSizeMm:F0}×{ext.Z / voxelSizeMm:F0} @ {voxelSizeMm:F2} mm, est. ≤ {estTris / 1e6:F1} M tris/file, ≤ {estGb:F1} GB total"));
            try
            {
                double freeGb = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outDir))!).AvailableFreeSpace / 1e9;
                if (freeGb < estGb * 1.2) Console.WriteLine(Inv($"[final] WARNING: free disk {freeGb:F1} GB may be insufficient."));
            }
            catch (Exception ex) { Console.WriteLine($"[final] disk check skipped: {ex.Message}"); }

            var opt = new HiresExportOptions
            {
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = 12f,
                SimplifyFlatRegions = true,
                MaxSimplificationErrorMm = MathF.Max(0.02f, 0.12f * voxelSizeMm),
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

            // ---- gate 2: K4 watertightness of every file -------------------------------------------------------------
            var gates = new FinalGates();
            var files = new List<FinalFileInfo>();
            foreach (HiresPartManifest f in baseManifest.Files)
            {
                string path = Path.Combine(outDir, f.RelativePath);
                var info = new FinalFileInfo
                {
                    Name = f.Name, RelativePath = f.RelativePath, TriangleCount = f.TriangleCount, VolumeMm3 = f.VolumeMm3,
                    SizeMb = Math.Round(new FileInfo(path).Length / 1e6, 3), BoundsMin = f.BoundsMin, BoundsMax = f.BoundsMax, Sha256 = f.Sha256
                };
                StlWatertightnessReport wt = TwoFluidHiresExporter.CheckBinaryStlWatertightness(path, bucketCount: 32);
                info.OpenEdges = wt.OpenEdges;
                info.NonManifoldEdges = wt.NonManifoldEdges;
                info.Watertight = wt.OpenEdges == 0 && wt.NonManifoldEdges == 0;
                if (!info.Watertight) gates.Violations.Add($"{f.RelativePath}: open edges {wt.OpenEdges}, non-manifold edges {wt.NonManifoldEdges}");
                files.Add(info);
                Console.WriteLine(Inv($"[final] {f.RelativePath,-24} {f.TriangleCount,12:N0} tris  {info.SizeMb,9:F1} MB  {f.VolumeMm3 / 1000.0,10:F1} cm³  open {wt.OpenEdges} nm {wt.NonManifoldEdges}"));
            }
            gates.WatertightGatePassed = files.Count > 0 && files.All(f => f.Watertight);

            // ---- gate 1: core solid fraction ------------------------------------------------------------------------
            double Vol(string name) => files.FirstOrDefault(f => f.Name == name)?.VolumeMm3 ?? double.NaN;
            gates.OverallSolidFraction = CoreSolidFraction(Vol("core"), Vol("fluid_hot"), Vol("fluid_cold"));
            gates.CoreZoneSolidFraction = CoreZoneSolidFraction(s.Hot, s.Cold);
            gates.CoreSolidFraction = gates.CoreZoneSolidFraction;
            gates.VolumeGatePassed = gates.CoreZoneSolidFraction >= CoreSolidFractionMin && gates.CoreZoneSolidFraction <= CoreSolidFractionMax;
            if (!gates.VolumeGatePassed)
                gates.Violations.Add(Inv($"core-zone solid fraction {gates.CoreZoneSolidFraction:F3} ∉ [{CoreSolidFractionMin:F2}, {CoreSolidFractionMax:F2}]"));
            // sanity: both finite in (0, 1); overall (incl. bell/plenum walls + skin, cut parts) must not be far below the core zone
            gates.FractionsPlausible = gates.OverallSolidFraction is > 0 and < 1 && gates.CoreZoneSolidFraction is > 0 and < 1
                                       && gates.OverallSolidFraction >= gates.CoreZoneSolidFraction - 0.10;
            if (!gates.FractionsPlausible)
                gates.Violations.Add(Inv($"implausible solid fractions: core zone {gates.CoreZoneSolidFraction:F3}, overall {gates.OverallSolidFraction:F3}"));

            // ---- gate 3: streaming STL renders + macro zooms ----------------------------------------------------------
            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            void Render(string png, Action a)
            {
                try { a(); gates.Renders.Add(Path.GetRelativePath(repoRoot, png)); }
                catch (Exception ex) { gates.Violations.Add($"render {Path.GetFileName(png)} failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            string fullStl = Path.Combine(outDir, "full.stl"), cutStl = Path.Combine(outDir, "cut.stl"), coreStl = Path.Combine(outDir, "parts", "core.stl");
            var hero = new RenderOptions { Width = 1600, Height = 1000, Supersample = 2 };
            Render(Path.Combine(media, "final_stl_full.png"), () => SealNoseStlRenderer.RenderStlFilesStreaming(new[] { fullStl }, Path.Combine(media, "final_stl_full.png"), options: hero));
            Render(Path.Combine(media, "final_stl_cut.png"), () => SealNoseStlRenderer.RenderStlFilesStreaming(new[] { cutStl }, Path.Combine(media, "final_stl_cut.png"), options: hero));
            Render(Path.Combine(media, "final_stl_macro_lamellae.png"), () =>
            {
                int n = SealNoseStlRenderer.RenderStlZoom(coreStl, Vector3.Zero, MacroBoxMm, new Vector3(0.3f, -1f, 0.4f),
                    Path.Combine(media, "final_stl_macro_lamellae.png"), MacroPx);
                if (n == 0) throw new InvalidOperationException("no core triangles in the 30 mm macro box");
            });
            Render(Path.Combine(media, "final_stl_macro_cut_edge.png"), () =>
            {
                int n = SealNoseStlRenderer.RenderStlZoom(cutStl, cut.EdgeFocus, MacroBoxMm, cut.EdgeCamera,
                    Path.Combine(media, "final_stl_macro_cut_edge.png"), MacroPx);
                if (n == 0) throw new InvalidOperationException("no cut triangles in the 30 mm macro box at the cut edge");
            });

            ulong total = (ulong)files.Sum(f => (double)f.TriangleCount);
            var manifest = new FinalManifest
            {
                Variant = v.Id,
                Family = v.Family,
                Seed = v.Seed,
                Parameters = new Dictionary<string, double>(v.Parameters, StringComparer.Ordinal),
                WallMm = v.WallMm,
                RibMode = ribMode,
                CutName = cut.Name,
                CutDescription = cut.Description,
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = opt.SlabHeightMm,
                MaxSimplificationErrorMm = opt.MaxSimplificationErrorMm,
                ProjectToSdf = opt.ProjectToSdf,
                BlenderImport = "File > Import > STL: scale = 0.001 (mm → m), Forward −Y / Up Z; Merge by Distance (≈ 0.0001 m), Shade Auto Smooth 30°. All files share one coordinate system.",
                BoundsMin = new[] { bmin.X, bmin.Y, bmin.Z },
                BoundsMax = new[] { bmax.X, bmax.Y, bmax.Z },
                TotalTriangles = total,
                TotalSizeMb = Math.Round(files.Sum(f => f.SizeMb), 3),
                ExportSeconds = Math.Round(secs, 1),
                CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Files = files,
                Gates = gates
            };
            // overwrites the generic manifest of ExportAssembly with the extended one (same file name)
            File.WriteAllText(Path.Combine(outDir, "export-manifest.json"), JsonSerializer.Serialize(manifest, Json));
            Console.WriteLine(Inv($"[final] total {total:N0} tris, {secs:F1} s, core solid {gates.CoreSolidFraction:F3}, watertight {gates.WatertightGatePassed}, renders {gates.Renders.Count}/4"));

            if (!gates.Passed || gates.Renders.Count < 4)
                throw new InvalidOperationException("Final export gates failed: " + string.Join("; ", gates.Violations) + " (see export-manifest.json)");
            return manifest;
        }

        // =============================================================================================================
        private static float Wrap(float a) => a - 2f * MathF.PI * MathF.Round(a / (2f * MathF.PI));
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
