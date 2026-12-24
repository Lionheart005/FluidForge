using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>
    /// On-demand runner for SealNoseHeatExchanger exploration phases (guarded by SEALNOSE_PHASE env var so normal
    /// dotnet test runs return immediately with zero overhead).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SealNoseExplorationRunnerTests
    {
        private readonly ITestOutputHelper _output;

        public SealNoseExplorationRunnerTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void Run_SealNose_Phase_If_Requested()
        {
            string? phase = Environment.GetEnvironmentVariable("SEALNOSE_PHASE");
            if (string.IsNullOrWhiteSpace(phase)) return;

            string repoRoot = FindRepoRoot();
            _output.WriteLine($"[SealNose] Running phase '{phase}' in {repoRoot}");
            var sw = Stopwatch.StartNew();

            switch (phase.Trim().ToLowerInvariant())
            {
                case "0":
                    SealNoseExplorer.RunPhase0Survey(repoRoot, ParseFloatEnv("SEALNOSE_CELL_MM", 1.5f));
                    break;

                case "0_baseline":
                    RunBaselineBuild(repoRoot);
                    break;

                case "1":
                {
                    int perFamily = ParseIntEnv("SEALNOSE_VARIANTS", 32);
                    float cellMm = ParseFloatEnv("SEALNOSE_CELL_MM", 2.0f);
                    SealNoseExplorer.RunPhase1Screening(repoRoot, perFamily, cellMm);
                    break;
                }

                case "2_export":
                {
                    string phase1Json = Path.Combine(SealNoseExplorer.ScreeningDir(repoRoot), "phase1_results.json");
                    string candDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase2", "candidates");
                    string stlRoot = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase2", "slices");
                    int count = ParseIntEnv("SEALNOSE_P2_COUNT", 8);
                    int outliers = ParseIntEnv("SEALNOSE_P2_OUTLIERS", 2);
                    float vox = ParseFloatEnv("SEALNOSE_VOX_MM", 0.5f);

                    List<string> paths = SealNoseExplorer.SelectPhase2Candidates(phase1Json, candDir, count, outliers);
                    _output.WriteLine($"[SealNose] Selected {paths.Count} candidates (incl. {outliers} outliers).");

                    // Always include plates_baseline default for fair Run 0 calibration comparison.
                    string baselineJson = Path.Combine(candDir, "plates_baseline_s000.json");
                    if (!paths.Exists(p => Path.GetFileName(p) == "plates_baseline_s000.json"))
                    {
                        SealNoseVariantRecord baseRec = SealNoseExplorer.ScreenVariant(
                            SealNoseFamilyGenerators.PlatesBaseline, 0,
                            SealNoseFamilyGenerators.DefaultParameters(SealNoseFamilyGenerators.PlatesBaseline),
                            ParseFloatEnv("SEALNOSE_CELL_MM", 2.0f));
                        File.WriteAllText(baselineJson, System.Text.Json.JsonSerializer.Serialize(baseRec, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                        paths.Add(baselineJson);
                    }

                    VascularVoxelBuilderTests.RunPicoGk(vox, () =>
                    {
                        foreach (string jsonPath in paths)
                        {
                            string id = Path.GetFileNameWithoutExtension(jsonPath);
                            string outDir = Path.Combine(stlRoot, id);
                            try
                            {
                                var r = SealNoseExplorer.ExportCandidateSliceStls(jsonPath, outDir, vox);
                                _output.WriteLine($"[p2_export] {id}: leaks={r.HotColdLeakVoxels} wtS={r.SolidWatertight} wtF={r.FluidWatertight} conn={r.InletOutletConnected} Dh={r.HydraulicDiameterMm:F2}mm");
                            }
                            catch (Exception ex)
                            {
                                _output.WriteLine($"[p2_export] {id}: FAILED {ex.Message}");
                                File.WriteAllText(Path.Combine(outDir, "error.txt"), ex.ToString());
                            }
                        }
                    });
                    break;
                }

                case "2_export_fast":
                {
                    string phase1Json = Path.Combine(SealNoseExplorer.ScreeningDir(repoRoot), "phase1_results.json");
                    string candDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase2", "candidates");
                    string stlRoot = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase2", "slices");
                    int count = ParseIntEnv("SEALNOSE_P2_COUNT", 8);
                    int outliers = ParseIntEnv("SEALNOSE_P2_OUTLIERS", 2);
                    float vox = ParseFloatEnv("SEALNOSE_VOX_MM", 0.5f);

                    List<string> paths = SealNoseExplorer.SelectPhase2Candidates(phase1Json, candDir, count, outliers);
                    string baselineJson = Path.Combine(candDir, "plates_baseline_s000.json");
                    if (!paths.Exists(p => Path.GetFileName(p) == "plates_baseline_s000.json"))
                    {
                        SealNoseVariantRecord baseRec = SealNoseExplorer.ScreenVariant(
                            SealNoseFamilyGenerators.PlatesBaseline, 0,
                            SealNoseFamilyGenerators.DefaultParameters(SealNoseFamilyGenerators.PlatesBaseline),
                            ParseFloatEnv("SEALNOSE_CELL_MM", 1.4f));
                        File.WriteAllText(baselineJson, System.Text.Json.JsonSerializer.Serialize(baseRec, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                        paths.Add(baselineJson);
                    }
                    _output.WriteLine($"[SealNose] Fast-exporting {paths.Count} slices at vox={vox:F2} mm via O12.");
                    foreach (string jsonPath in paths)
                    {
                        string id = Path.GetFileNameWithoutExtension(jsonPath);
                        string outDir = Path.Combine(stlRoot, id);
                        SealNoseExplorer.ExportCandidateSliceStlsFast(jsonPath, outDir, vox);
                    }
                    break;
                }

                case "2_cfd":
                {
                    // Phase 2 screening: 1.5 mm base cell, surface level [1,1], no layers (documented deviation from StandardFine).
                    SealNoseCfdSettings s = CfdSettingsFromEnv(baseCellMm: 1.5f, surfMax: 1, maxIters: 800, addLayers: false);
                    List<SealNoseCfdRecord> recs = SealNoseCfdRunner.RunPhase2Calibration(repoRoot, s, _output.WriteLine);
                    _output.WriteLine($"[p2_cfd] {recs.Count} cases -> results/SealNoseHeatExchanger/phase2/calibration_results.json");
                    break;
                }

                case "4_cfd":
                {
                    // Phase 4 finals: every subdirectory of phase4/candidates/<id> with hot/cold/solid.stl (e.g. winner, plates_baseline).
                    SealNoseCfdSettings s = CfdSettingsFromEnv(baseCellMm: 1.0f, surfMax: 2, maxIters: 1500, addLayers: true);
                    string p4 = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase4");
                    string inRoot = Path.Combine(p4, "candidates");
                    if (!Directory.Exists(inRoot))
                        throw new DirectoryNotFoundException($"No Phase 4 candidates at '{inRoot}'.");
                    foreach (string dir in Directory.GetDirectories(inRoot))
                    {
                        string id = Path.GetFileName(dir);
                        SealNoseCfdRecord r = SealNoseCfdRunner.RunChtCase(repoRoot, dir, Path.Combine(p4, "cfd", id), s);
                        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"[p4_cfd] {id}: HR={r.CfdHeatRecovery:F4} dp={r.CfdPressureDropPa:F1} Pa EB={r.CfdEnergyBalanceErrorPct:F2}% cells={r.CellCount} t={r.RuntimeSec:F0}s grade={r.ResultGrade} {r.Error ?? "OK"}"));
                    }
                    break;
                }

                case "3":
                {
                    float cellMm = ParseFloatEnv("SEALNOSE_CELL_MM", 1.4f);
                    SealNosePhase3.RunPhase3(repoRoot, cellMm);
                    break;
                }

                case "fem":
                {
                    float meshMm = ParseFloatEnv("SEALNOSE_FEM_MESH_MM", 4.5f);
                    float voxMm = ParseFloatEnv("SEALNOSE_FEM_VOX_MM", 1.0f);
                    SealNoseFemRunner.RunFemStudy(repoRoot, meshMm, voxMm);
                    break;
                }

                case "cuts":
                {
                    string vid = Environment.GetEnvironmentVariable("SEALNOSE_VARIANT_ID") ?? "tpms_hybrid_deep_08";
                    string rib = Environment.GetEnvironmentVariable("SEALNOSE_RIB_MODE") ?? SealNoseShellRibs.HelicalDiagrid;
                    SealNoseFinalExporter.RenderCutVariants(repoRoot, vid, rib);
                    break;
                }

                case "4_export_slice":
                {
                    string vid = Environment.GetEnvironmentVariable("SEALNOSE_VARIANT_ID") ?? "tpms_hybrid_deep_08";
                    float vox = ParseFloatEnv("SEALNOSE_VOX_MM", 0.75f);
                    string p3Json = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase3", "phase3_results.json");
                    SealNosePhase3Variant? v = SealNosePhase3.LoadVariant(p3Json, vid)
                        ?? throw new InvalidDataException($"Variant '{vid}' not found in {p3Json}.");
                    string outDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase4", "candidates", vid);
                    SealNosePhase3.ExportWinnerSliceOrFull(repoRoot, v, outDir, vox, openAxialEnds: true);
                    // Write descriptor.json so SealNoseCfdRunner picks up realistic Dh / porosity.
                    float gapP50 = 2.8f; // from Phase 3 descriptor / CellSize=5-7mm TPMS
                    float dhMm = 2f * gapP50;
                    string descJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["Id"] = v.Id, ["Family"] = v.Family, ["Seed"] = v.Seed, ["Parameters"] = v.Parameters,
                        ["HydraulicDiameterMm"] = dhMm, ["Porosity"] = 0.60f, ["VoxelSizeMm"] = vox
                    }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(Path.Combine(outDir, "descriptor.json"), descJson);
                    break;
                }

                case "final":
                {
                    string vid = Environment.GetEnvironmentVariable("SEALNOSE_VARIANT_ID") ?? "tpms_hybrid_deep_08";
                    string rib = Environment.GetEnvironmentVariable("SEALNOSE_RIB_MODE") ?? SealNoseShellRibs.HelicalDiagrid;
                    string cut = Environment.GetEnvironmentVariable("SEALNOSE_CUT_NAME") ?? "v2_helical_window";
                    float vox = ParseFloatEnv("SEALNOSE_FINAL_VOX_MM", 0.55f);
                    SealNoseFinalExporter.ExportFinalBundle(repoRoot, vid, rib, cut, vox);
                    break;
                }

                default:
                    throw new ArgumentException($"Unknown SEALNOSE_PHASE '{phase}'. Expected: 0, 0_baseline, 1, 2_export, 2_export_fast, 2_cfd, 3, 4_cfd, fem, cuts, final.");
            }

            _output.WriteLine($"[SealNose] Phase '{phase}' completed in {sw.Elapsed.TotalSeconds:F1} s.");
        }

        private void RunBaselineBuild(string repoRoot)
        {
            float vox = ParseFloatEnv("SEALNOSE_VOX_MM", 0.5f);
            string outDir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "baseline");
            Directory.CreateDirectory(outDir);

            Dictionary<string, double> defaults = SealNoseFamilyGenerators.DefaultParameters(SealNoseFamilyGenerators.PlatesBaseline);
            TwoFluidFieldSpec spec = SealNoseExplorer.BuildVariantFullSpec(SealNoseFamilyGenerators.PlatesBaseline, defaults, 0);

            HeatExchangerBuildResult r = null!;
            var sw = Stopwatch.StartNew();
            VascularVoxelBuilderTests.RunPicoGk(vox, () =>
            {
                r = HeatExchangerPartAssembler.Build(spec, SealNoseExplorer.Printability(vox),
                    new HeatExchangerAssemblyOptions(outDir, "plates_baseline_full") { ComputeShapeDescriptor = true });
            });
            sw.Stop();

            var md = new StringBuilder();
            md.AppendLine("# Run 0 — `plates_baseline` Full Build");
            md.AppendLine();
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- VoxelSize: {vox:F2} mm | Runtime: {sw.Elapsed.TotalSeconds:F1} s\n" +
                $"- SolidWatertight: {r.SolidWatertight} | FluidWatertight: {r.FluidWatertight}\n" +
                $"- InletOutletConnected: {r.InletOutletConnected} | HotColdLeakVoxels: {r.HotColdLeakVoxels}\n" +
                $"- SolidVolume (voxel): {r.SolidVolumeMm3:F0} mm³ | FluidVolume (voxel): {r.FluidVolumeMm3:F0} mm³\n" +
                $"- WettedSurface: {r.WettedSurfaceMm2:F0} mm² | HydraulicDiameter: {r.HydraulicDiameterMm:F2} mm | Porosity: {r.Porosity:F3}\n" +
                $"- OverhangAreaFraction: {r.OverhangAreaFraction:F3} | FloatingStartCount: {r.FloatingStartCount}"));
            Directory.CreateDirectory(SealNoseExplorer.LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "baseline_build.md"), md.ToString());
            _output.WriteLine(md.ToString());
        }

        private static string FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir, "FluidForge.sln"))) return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not find FluidForge.sln above AppContext.BaseDirectory.");
        }

        private static int ParseIntEnv(string name, int fallback)
            => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0 ? v : fallback;

        private static SealNoseCfdSettings CfdSettingsFromEnv(float baseCellMm, int surfMax, int maxIters, bool addLayers)
        {
            int sMax = ParseIntEnv("SEALNOSE_SURF_MAX", surfMax);
            return new SealNoseCfdSettings
            {
                BaseCellSizeMm = ParseFloatEnv("SEALNOSE_BASE_CELL_MM", baseCellMm),
                SurfaceLevelMin = Math.Min(1, sMax),
                SurfaceLevelMax = sMax,
                MaxIterations = ParseIntEnv("SEALNOSE_MAX_ITERS", maxIters),
                MpiCores = ParseIntEnv("SEALNOSE_MPI_CORES", 8),
                AddLayers = ParseBoolEnv("SEALNOSE_ADD_LAYERS", addLayers),
                CleanupHeavyFiles = ParseBoolEnv("SEALNOSE_CLEANUP", true)
            };
        }

        private static bool ParseBoolEnv(string name, bool fallback)
        {
            string? v = Environment.GetEnvironmentVariable(name)?.Trim();
            if (string.IsNullOrEmpty(v)) return fallback;
            if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        private static float ParseFloatEnv(string name, float fallback)
            => float.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v > 0f ? v : fallback;
    }
}
