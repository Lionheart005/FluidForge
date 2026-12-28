using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluidForge.Projects.SealNoseHeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>
    /// On-demand runner for the SealNose V2 phases (guarded by <c>SEALNOSE_PHASE</c>, so normal test runs return immediately).
    /// Phases: <c>3_1_survey</c>, <c>3_2_screen</c>, <c>3_2_export</c> (slice STLs of the 3.2 selection),
    /// <c>3_4_export</c> (full-part STLs of the top-3 slice-CFD finalists), <c>3_3_slice_cfd</c> / <c>3_4_full_cfd</c>
    /// (optional <c>SEALNOSE_CANDIDATE=&lt;id&gt;</c>), <c>4_fem</c>, <c>5_cut_study</c>, <c>5_export_final</c>
    /// (<c>SEALNOSE_VARIANT=&lt;json|path|id&gt;</c>, <c>SEALNOSE_RIB_MODE</c>, <c>SEALNOSE_CUT</c>, <c>SEALNOSE_VOXEL_MM</c>).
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
            string? candidate = SealNoseCfdRunner.CandidateFromEnv();
            string variant = Environment.GetEnvironmentVariable("SEALNOSE_VARIANT") ?? SealNoseFinalExporter.DefaultVariantId;
            string rib = Environment.GetEnvironmentVariable("SEALNOSE_RIB_MODE") ?? SealNoseShellRibs.HelicalDiagrid;

            switch (phase.Trim().ToLowerInvariant())
            {
                case "3_1_survey":
                    SealNoseExplorer.RunVisualSurvey(repoRoot);
                    break;

                case "3_2_screen":
                    SealNoseExplorer.RunO6Screening(repoRoot, ParseIntEnv("SEALNOSE_VARIANTS", 32), ParseFloatEnv("SEALNOSE_CELL_MM", SealNoseExplorer.V2ScreeningCellMm));
                    break;

                case "3_2_export":
                {
                    string candDir = Path.Combine(SealNoseExplorer.Phase3Dir(repoRoot), "candidates");
                    IEnumerable<string> paths = Directory.GetFiles(candDir, "*.json").OrderBy(p => p, StringComparer.Ordinal);
                    if (candidate != null) paths = paths.Where(p => Path.GetFileNameWithoutExtension(p) == candidate);
                    List<string> dirs = SealNoseExplorer.ExportSliceStlsForCfd(repoRoot, paths, ParseFloatEnv("SEALNOSE_VOXEL_MM", SealNoseExplorer.CfdExportVoxelMm));
                    _output.WriteLine($"[3.2] exported {dirs.Count} slice STL sets.");
                    break;
                }

                case "3_3_slice_cfd":
                    SealNoseCfdRunner.RunSliceCfdBatch(repoRoot, null, candidate, _output.WriteLine);
                    break;

                case "3_4_export":
                {
                    string p3 = SealNoseExplorer.Phase3Dir(repoRoot);
                    List<string> ids = candidate != null ? new List<string> { candidate } : TopSliceCfdIds(Path.Combine(p3, "slice_cfd_results.json"), 3);
                    float vox = ParseFloatEnv("SEALNOSE_VOXEL_MM", SealNoseExplorer.CfdExportVoxelMm);
                    foreach (string id in ids)
                        SealNoseExplorer.ExportFullPartStlsForCfd(Path.Combine(p3, "candidates", id + ".json"), Path.Combine(p3, "full", id), vox);
                    break;
                }

                case "3_4_full_cfd":
                    SealNoseCfdRunner.RunFullPartCfd(repoRoot, null, candidate, ParseBoolEnv("SEALNOSE_KEEP_WINNER_VTK", false), _output.WriteLine);
                    break;

                case "4_fem":
                    SealNoseFemRunner.RunFemStudy(repoRoot, ParseFloatEnv("SEALNOSE_FEM_MESH_MM", SealNoseFemRunner.VoxelStepMm), ParseFloatEnv("SEALNOSE_FEM_VOX_MM", 1.0f));
                    break;

                case "5_cut_study":
                    SealNoseFinalExporter.RenderCutawayStudy(repoRoot, variant, rib);
                    break;

                case "5_export_final":
                {
                    string cut = Environment.GetEnvironmentVariable("SEALNOSE_CUT") ?? "v2_helical_window";
                    float vox = ParseFloatEnv("SEALNOSE_VOXEL_MM", SealNoseFinalExporter.DefaultVoxelSizeMm);
                    SealNoseFinalExporter.ExportFinalBundle(repoRoot, variant, rib, cut, vox);
                    break;
                }

                case "v3_phase1":
                    SealNoseV3Phase1Runner.RunPhase1(repoRoot, _output.WriteLine);
                    break;

                case "hull_preview":
                    SealNoseV3Phase1Runner.RunHullPreview(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase2_calibrate":
                    // 11 V3 OpenFOAM calibration slices (resumable; SEALNOSE_CANDIDATE=<id> re-runs one), then fit + report
                    SealNoseV3CalibrationRunner.RunCalibrationSlices(repoRoot, candidate, _output.WriteLine);
                    SealNoseV3CalibrationRunner.FitCalibrationAndReport(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase2_fit_only":
                    SealNoseV3CalibrationRunner.FitCalibrationAndReport(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase3_round_a":
                    // Bayes (ParEGO) 100/family + equal random baseline + DiverseTopK 10+2 + exact 0.5 mm gates + sketch pack (resumable)
                    SealNoseV3OptimizerRunner.RunRoundA(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase4_round_b":
                    // Pymoo NSGA-II (opt-py) 200/family on the round-A top 3 with local freedom, boundary expansion, top 6 (resumable)
                    SealNoseV3OptimizerRunner.RunRoundB(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase4_recal_polish":
                    // top-6 OpenFOAM core samples → MacroClosure refit → 120-eval re-run → O8 polish → finalists.json
                    SealNoseV3OptimizerRunner.RunRoundBRecalibrationAndPolish(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase5_mesh_pilot":
                    // mesh-only (no solver) core 3a + full part 3b with RSS sampling and the automatic §6.2 RAM ladder
                    SealNoseV3CfdAndExportRunner.RunMeshPilot(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase5_cfd_3a":
                    // 3 finalists + plates_y at two flows (core 3a, resumable) → Δp fit × fan curve → winner_3a.json
                    SealNoseV3CfdAndExportRunner.RunStage3aCoreCfd(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase5_cfd_3b":
                    // winner as full part (or documented §6.2 split) at Q_op and 15 m³/h (resumable)
                    SealNoseV3CfdAndExportRunner.RunStage3bFullCfd(repoRoot, _output.WriteLine);
                    break;

                case "v3_phase6_export":
                    // render/ print/ coupons/ + direct STL verification, renders, manifest, parts list, winner summary
                    SealNoseV3CfdAndExportRunner.RunPhase6Export(repoRoot, Environment.GetEnvironmentVariable("SEALNOSE_VARIANT"), _output.WriteLine);
                    break;

                default:
                    throw new ArgumentException($"Unknown SEALNOSE_PHASE '{phase}'. Expected: 3_1_survey, 3_2_screen, 3_2_export, 3_3_slice_cfd, 3_4_export, 3_4_full_cfd, 4_fem, 5_cut_study, 5_export_final, v3_phase1, hull_preview, v3_phase2_calibrate, v3_phase2_fit_only, v3_phase3_round_a, v3_phase4_round_b, v3_phase4_recal_polish, v3_phase5_mesh_pilot, v3_phase5_cfd_3a, v3_phase5_cfd_3b, v3_phase6_export.");
            }

            _output.WriteLine($"[SealNose] Phase '{phase}' completed in {sw.Elapsed.TotalSeconds:F1} s.");
        }

        /// <summary>Top-N ids by CFD heat recovery from slice_cfd_results.json.</summary>
        private static List<string> TopSliceCfdIds(string json, int n)
        {
            if (!File.Exists(json)) throw new FileNotFoundException($"Run 3_3_slice_cfd first ({json}).", json);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(json));
            var rows = new List<(string Id, double Hr)>();
            foreach (JsonElement r in doc.RootElement.GetProperty("Records").EnumerateArray())
            {
                if (r.TryGetProperty("Error", out JsonElement e) && e.ValueKind == JsonValueKind.String) continue;
                if (r.GetProperty("CfdHeatRecovery").ValueKind != JsonValueKind.Number) continue;
                rows.Add((r.GetProperty("Id").GetString() ?? "", r.GetProperty("CfdHeatRecovery").GetDouble()));
            }
            return rows.OrderByDescending(r => r.Hr).Take(n).Select(r => r.Id).ToList();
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
