using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Solvers.Common;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>One screened variant of Phase 1 (serialised to phase1_results.json).</summary>
    public sealed class SealNoseVariantRecord
    {
        public string Id { get; set; } = "";
        public string Family { get; set; } = "";
        public int Seed { get; set; }
        public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
        public bool HotConnected { get; set; }
        public bool ColdConnected { get; set; }
        public float HeatRecoveryCold { get; set; }
        public float HeatRecoveryHot { get; set; }
        public float MaxPressureDropPa { get; set; }
        public float TotalHeatTransferW { get; set; }
        public float EnergyBalanceErrorPct { get; set; }
        /// <summary>O6 thermal solution converged and physical (K3/B8 flag of <see cref="TwoFluidScreeningResult"/>).</summary>
        public bool ThermalConverged { get; set; }
        public double RuntimeMs { get; set; }
        public int Cells { get; set; }
        public float CellSizeMm { get; set; }
        /// <summary>Label-grid descriptors (prefix "Desc_"): pure measurements for diversity, never a gate.</summary>
        public Dictionary<string, float> Descriptors { get; set; } = new(StringComparer.Ordinal);
        public string? Error { get; set; }

        [JsonIgnore] public bool Connected => HotConnected && ColdConnected && Error == null;
    }

    /// <summary>
    /// Reproducible exploration runner: Phase 0 (visual survey + smoke screening), Phase 1 (broad O6 screening with label-grid
    /// descriptors) and Phase 2 (DiverseTopK + outliers → slice STL export for OpenFOAM). No target shape is encoded anywhere:
    /// all seven families are treated identically. PicoGK is only needed for <see cref="ExportCandidateSliceStls"/> (caller
    /// must run it inside a PicoGK session at the requested voxel size).
    /// </summary>
    public static class SealNoseExplorer
    {
        public const string DescriptorPrefix = "Desc_";
        public static readonly int[] SurveySeeds = { 11, 23, 37 };

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            PropertyNameCaseInsensitive = true
        };

        // =============================================================================================================
        // Paths / options
        // =============================================================================================================
        public static string ProjectDir(string repoRoot) => Path.Combine(repoRoot, "src", "projects", "SealNoseHeatExchanger");
        public static string LogbookDir(string repoRoot) => Path.Combine(ProjectDir(repoRoot), "logbook");
        public static string MediaDir(string repoRoot) => Path.Combine(LogbookDir(repoRoot), "media");
        public static string ScreeningDir(string repoRoot) => Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "screening");

        /// <summary>Air_5C + PA12 at 15 m³/h per fluid, 293.15 K hot / 268.15 K cold.</summary>
        public static TwoFluidScreeningOptions ScreeningOptions(float cellSizeMm, int maxTotalCells = 250_000)
        {
            FluidThermalProperties air = ThermalMaterials.Air5C;
            return new TwoFluidScreeningOptions
            {
                FluidDensityKgM3 = (float)air.DensityKgM3,
                FluidViscosityPaS = (float)air.DynamicViscosityPaS,
                FluidConductivityWmK = (float)air.ThermalConductivityWmK,
                FluidSpecificHeatJkgK = (float)air.SpecificHeatJkgK,
                SolidConductivityWmK = (float)ThermalMaterials.PA12.ThermalConductivityWmK,
                HotVolumeFlowM3S = PortManifold.VolumeFlowM3S,
                ColdVolumeFlowM3S = PortManifold.VolumeFlowM3S,
                HotInletTempK = PortManifold.HotInletTempK,
                ColdInletTempK = PortManifold.ColdInletTempK,
                TargetCellSizeMm = cellSizeMm,
                MaxTotalCells = Math.Max(10_000, maxTotalCells)
            };
        }

        public static TwoFluidFieldSpec BuildVariantSliceSpec(string family, IReadOnlyDictionary<string, double>? parameters, int seed)
            => PortManifold.BuildSliceSpec(SealNoseFamilyGenerators.CreateField(family, parameters, seed),
                SealNoseFamilyGenerators.WallMm(family, parameters));

        public static TwoFluidFieldSpec BuildVariantFullSpec(string family, IReadOnlyDictionary<string, double>? parameters, int seed)
            => PortManifold.BuildFullSpec(SealNoseFamilyGenerators.CreateField(family, parameters, seed),
                SealNoseFamilyGenerators.WallMm(family, parameters));

        /// <summary>Seed 0 = defaults, seed ≥ 1 = deterministic uniform sample.</summary>
        public static Dictionary<string, double> VariantParameters(string family, int seed)
            => seed == 0 ? SealNoseFamilyGenerators.DefaultParameters(family) : SealNoseFamilyGenerators.SampleRandomParameters(family, seed);

        // =============================================================================================================
        // Phase 0
        // =============================================================================================================
        public static void RunPhase0Survey(string repoRoot, float cellSizeMm = 1.5f)
        {
            string media = MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            var rows = new List<(string Family, SealNoseVariantRecord R, double RenderMs)>();

            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                var sw = Stopwatch.StartNew();
                Dictionary<string, double> defaults = SealNoseFamilyGenerators.DefaultParameters(family);
                TwoFluidFieldSpec full = BuildVariantFullSpec(family, defaults, 0);
                float wall = SealNoseFamilyGenerators.WallMm(family, defaults);

                // 1) 3D cut-away (hot / cold / solid) of the full part incl. loft and stubs
                (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> solid) = FluidSdfs(full, wall);
                SealNoseStlRenderer.RenderSdf(
                    new[]
                    {
                        new RenderSdfLayer(hot, SealNoseStlRenderer.HotColor),
                        new RenderSdfLayer(cold, SealNoseStlRenderer.ColdColor),
                        new RenderSdfLayer(solid, SealNoseStlRenderer.SolidColor)
                    },
                    full.BoundsMin, full.BoundsMax, Path.Combine(media, $"survey_{family}_cut.png"),
                    new RenderOptions { Width = 1000, Height = 640, SdfResolutionScale = 0.45f, SdfMaxSteps = 160, SectionZ = 0f, IsoCutY = 0f });

                // 2) axial sections at z = 0: default + seeds 11, 23, 37
                var panels = new List<TwoFluidFieldSpec> { full };
                foreach (int s in SurveySeeds) panels.Add(BuildVariantFullSpec(family, VariantParameters(family, s), s));
                WriteAxialSeedSheet(panels, Path.Combine(media, $"survey_{family}_seeds.png"), 300, 320);

                // 3) XZ section at y = 0 through all four stubs
                WritePlaneSection(full, Path.Combine(media, $"survey_{family}_ports_xz.png"), 440, 1160,
                    (u, v) => new Vector3(u, 0f, v), -55f, 55f, -145f, 145f);
                double renderMs = sw.Elapsed.TotalMilliseconds;

                // 4) O6 smoke screening on the fair unbiased slice
                SealNoseVariantRecord r = ScreenVariant(family, 0, defaults, cellSizeMm);
                rows.Add((family, r, renderMs));
                Console.WriteLine($"[phase0] {family,-16} render {renderMs,8:F0} ms | {FormatRow(r)}");
            }

            var md = new StringBuilder();
            md.AppendLine("# Phase 0 — Visual survey + O6 smoke screening");
            md.AppendLine();
            md.AppendLine(Inv($"Slice Ø110×40 mm (full-face pure counterflow, zero port bias), Air_5C / PA12, 15 m³/h per fluid, 293.15 K / 268.15 K, cell {cellSizeMm:F2} mm. Exploration grade (ranking only)."));
            md.AppendLine();
            md.AppendLine("| Family | Render [ms] | Runtime [ms] | Cells | Connected (H/C) | Recovery cold | dP max [Pa] | Bal [%] | Wall [mm] | Gap P50 [mm] | Images |");
            md.AppendLine("|---|---:|---:|---:|---|---:|---:|---:|---:|---:|---|");
            foreach ((string f, SealNoseVariantRecord r, double ms) in rows)
                md.AppendLine(Inv($"| {f} | {ms:F0} | {r.RuntimeMs:F0} | {r.Cells} | {Yn(r.HotConnected)}/{Yn(r.ColdConnected)} | {r.HeatRecoveryCold:F3} | {r.MaxPressureDropPa:F2} | {r.EnergyBalanceErrorPct:F2} | {SealNoseFamilyGenerators.WallMm(f, r.Parameters):F2} | {D(r, "GapP50Mm"):F2} | media/survey_{f}_cut.png, _seeds.png, _ports_xz.png |"));
            File.WriteAllText(Path.Combine(LogbookDir(repoRoot), "phase0_summary.md"), md.ToString());
        }

        // =============================================================================================================
        // Phase 1
        // =============================================================================================================
        public static List<SealNoseVariantRecord> RunPhase1Screening(string repoRoot, int variantsPerFamily = 32, float cellSizeMm = 2.0f)
        {
            if (variantsPerFamily < 1) throw new ArgumentOutOfRangeException(nameof(variantsPerFamily));
            var all = new List<SealNoseVariantRecord>();
            int total = SealNoseFamilyGenerators.AllFamilies.Count * (variantsPerFamily + 1), done = 0;
            var clock = Stopwatch.StartNew();
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                // seed 0 = defaults (reference), seeds 1..N = samples
                for (int seed = 0; seed <= variantsPerFamily; seed++)
                {
                    all.Add(ScreenVariant(family, seed, VariantParameters(family, seed), cellSizeMm));
                    if (++done % 25 == 0 || done == total)
                        Console.WriteLine($"[phase1] {done}/{total} variants, {clock.Elapsed.TotalSeconds:F0} s, last: {FormatRow(all[^1])}");
                }
            }

            string dir = ScreeningDir(repoRoot);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "phase1_results.json"), JsonSerializer.Serialize(all, Json));
            WritePhase1Summary(repoRoot, all, variantsPerFamily, cellSizeMm);
            return all;
        }

        public static List<SealNoseVariantRecord> LoadPhase1Results(string path)
            => JsonSerializer.Deserialize<List<SealNoseVariantRecord>>(File.ReadAllText(path), Json) ?? new List<SealNoseVariantRecord>();

        public static SealNoseVariantRecord ScreenVariant(string family, int seed, Dictionary<string, double> parameters, float cellSizeMm,
            int maxTotalCells = 250_000)
        {
            var rec = new SealNoseVariantRecord
            {
                Id = Inv($"{family}_s{seed:000}"),
                Family = family,
                Seed = seed,
                Parameters = new Dictionary<string, double>(SealNoseFamilyGenerators.ResolveParameters(family, parameters), StringComparer.Ordinal)
            };
            try
            {
                TwoFluidFieldSpec spec = BuildVariantSliceSpec(family, rec.Parameters, seed);
                TwoFluidScreeningResult r = TwoFluidScreeningSolver.Run(spec, ScreeningOptions(cellSizeMm, maxTotalCells));
                rec.ThermalConverged = r.ThermalConverged;
                rec.HotConnected = r.HotConnected;
                rec.ColdConnected = r.ColdConnected;
                rec.HeatRecoveryCold = r.HeatRecoveryCold;
                rec.HeatRecoveryHot = r.HeatRecoveryHot;
                rec.MaxPressureDropPa = r.MaxPressureDropPa;
                rec.TotalHeatTransferW = r.TotalHeatTransferW;
                rec.EnergyBalanceErrorPct = r.EnergyBalanceErrorPct;
                rec.RuntimeMs = r.RuntimeMs;
                rec.Cells = r.Nx * r.Ny * r.Nz;
                rec.CellSizeMm = r.CellSizeMm;
                rec.Descriptors = ComputeLabelDescriptors(r, spec.DomainSdf);
            }
            catch (Exception ex)
            {
                rec.Error = ex.GetType().Name + ": " + ex.Message;
            }
            return rec;
        }

        /// <summary>
        /// O(N) descriptors straight from the screening label grid (no voxel session): phase fractions, interface face density,
        /// channel width percentiles (min axis run length per fluid cell), radial asymmetry, mean speed, max heat flux.
        /// </summary>
        public static Dictionary<string, float> ComputeLabelDescriptors(TwoFluidScreeningResult r, Func<Vector3, float> domainSdf)
        {
            int nx = r.Nx, ny = r.Ny, nz = r.Nz, n = nx * ny * nz;
            float dx = r.CellSizeMm;
            var inside = new bool[n];
            int nIn = 0, nHot = 0, nCold = 0;
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int idx = (k * ny + j) * nx + i;
                if (domainSdf(r.CellCenter(i, j, k)) <= 0f) { inside[idx] = true; nIn++; }
                if (r.CellLabel[idx] == 1) nHot++; else if (r.CellLabel[idx] == -1) nCold++;
            }
            float inv = 1f / Math.Max(1, nIn);

            // run lengths along x / y / z → local channel width = min over axes
            var runX = new int[n]; var runY = new int[n]; var runZ = new int[n];
            void Runs(int[] run, int len, Func<int, int, int> at, int outer)
            {
                for (int o = 0; o < outer; o++)
                {
                    int s = 0;
                    while (s < len)
                    {
                        sbyte l = r.CellLabel[at(o, s)];
                        int e = s + 1;
                        while (e < len && r.CellLabel[at(o, e)] == l) e++;
                        for (int q = s; q < e; q++) run[at(o, q)] = e - s;
                        s = e;
                    }
                }
            }
            Runs(runX, nx, (o, s) => o * nx + s, ny * nz);
            Runs(runY, ny, (o, s) => (o / nx * ny + s) * nx + o % nx, nx * nz);
            Runs(runZ, nz, (o, s) => (s * ny + o / nx) * nx + o % nx, nx * ny);

            var widths = new List<float>(nHot + nCold);
            long interfaceFaces = 0;
            double sumSpeed = 0; int speedCount = 0;
            Vector2 cHot = Vector2.Zero, cCold = Vector2.Zero;
            float maxFlux = 0f;
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int idx = (k * ny + j) * nx + i;
                sbyte l = r.CellLabel[idx];
                if (r.CellHeatFluxWm2.Length == n && float.IsFinite(r.CellHeatFluxWm2[idx])) maxFlux = MathF.Max(maxFlux, r.CellHeatFluxWm2[idx]);
                if (l == 0) continue;
                widths.Add(dx * Math.Min(runX[idx], Math.Min(runY[idx], runZ[idx])));
                Vector3 c = r.CellCenter(i, j, k);
                if (l == 1) cHot += new Vector2(c.X, c.Y); else cCold += new Vector2(c.X, c.Y);
                float sp = l == 1 ? r.CellSpeedHotMs[idx] : r.CellSpeedColdMs[idx];
                if (float.IsFinite(sp)) { sumSpeed += sp; speedCount++; }
                // fluid face against a solid cell inside the domain (= wetted separator / shell face)
                if (i + 1 < nx && IsWall(idx + 1)) interfaceFaces++;
                if (i > 0 && IsWall(idx - 1)) interfaceFaces++;
                if (j + 1 < ny && IsWall(idx + nx)) interfaceFaces++;
                if (j > 0 && IsWall(idx - nx)) interfaceFaces++;
                if (k + 1 < nz && IsWall(idx + nx * ny)) interfaceFaces++;
                if (k > 0 && IsWall(idx - nx * ny)) interfaceFaces++;
            }
            bool IsWall(int q) => r.CellLabel[q] == 0 && inside[q];

            widths.Sort();
            float P(float q) => widths.Count == 0 ? 0f : widths[Math.Clamp((int)MathF.Round(q * (widths.Count - 1)), 0, widths.Count - 1)];
            float p10 = P(0.1f), p50 = P(0.5f), p90 = P(0.9f);
            float mean = widths.Count == 0 ? 0f : widths.Average();
            float std = widths.Count == 0 ? 0f : MathF.Sqrt(widths.Average(w => (w - mean) * (w - mean)));
            float rad = PortManifold.CoreRadiusMm;
            float asymHot = nHot > 0 ? (cHot / nHot).Length() / rad : 0f;
            float asymCold = nCold > 0 ? (cCold / nCold).Length() / rad : 0f;
            float volMm3 = Math.Max(1, nIn) * dx * dx * dx;

            return new Dictionary<string, float>(StringComparer.Ordinal)
            {
                [DescriptorPrefix + "HotFraction"] = nHot * inv,
                [DescriptorPrefix + "ColdFraction"] = nCold * inv,
                [DescriptorPrefix + "SolidFraction"] = Math.Max(0, nIn - nHot - nCold) * inv,
                [DescriptorPrefix + "HotColdBalance"] = (nHot + nCold) > 0 ? (float)nHot / (nHot + nCold) : 0f,
                [DescriptorPrefix + "InterfaceDensityPerMm"] = interfaceFaces * dx * dx / volMm3,
                [DescriptorPrefix + "GapP10Mm"] = p10,
                [DescriptorPrefix + "GapP50Mm"] = p50,
                [DescriptorPrefix + "GapP90Mm"] = p90,
                [DescriptorPrefix + "GapUniformity"] = mean > 0f ? 1f / (1f + std / mean) : 0f,
                [DescriptorPrefix + "RadialAsymHot"] = asymHot,
                [DescriptorPrefix + "RadialAsymCold"] = asymCold,
                [DescriptorPrefix + "MeanSpeedMs"] = speedCount > 0 ? (float)(sumSpeed / speedCount) : 0f,
                [DescriptorPrefix + "MaxHeatFluxWm2"] = maxFlux
            };
        }

        private static void WritePhase1Summary(string repoRoot, List<SealNoseVariantRecord> all, int perFamily, float cellMm)
        {
            var md = new StringBuilder();
            md.AppendLine("# Phase 1 — Broad O6 screening");
            md.AppendLine();
            md.AppendLine(Inv($"{all.Count} variants ({perFamily} samples + defaults per family), slice Ø110×40 mm, cell {cellMm:F2} mm, Air_5C / PA12, 15 m³/h. Exploration grade (ranking only). Raw data: `results/SealNoseHeatExchanger/screening/phase1_results.json`."));
            md.AppendLine();
            md.AppendLine("| Family | Connected | Errors | Runtime Σ [s] | Recovery min / max | dP min / max [Pa] | Top-3 (recovery, dP) |");
            md.AppendLine("|---|---:|---:|---:|---|---|---|");
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                List<SealNoseVariantRecord> fam = all.Where(r => r.Family == family).ToList();
                List<SealNoseVariantRecord> ok = fam.Where(r => r.Connected).ToList();
                string range(Func<SealNoseVariantRecord, float> f) => ok.Count == 0 ? "–" : Inv($"{ok.Min(f):F3} / {ok.Max(f):F3}");
                string top = string.Join("; ", ok.OrderByDescending(r => r.HeatRecoveryCold).ThenBy(r => r.Seed).Take(3)
                    .Select(r => Inv($"s{r.Seed} ({r.HeatRecoveryCold:F3}, {r.MaxPressureDropPa:F1})")));
                md.AppendLine(Inv($"| {family} | {ok.Count}/{fam.Count} | {fam.Count(r => r.Error != null)} | {fam.Sum(r => r.RuntimeMs) / 1000.0:F1} | {range(r => r.HeatRecoveryCold)} | {range(r => r.MaxPressureDropPa)} | {(top.Length == 0 ? "–" : top)} |"));
            }
            Directory.CreateDirectory(LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(LogbookDir(repoRoot), "phase1_summary.md"), md.ToString());
        }

        // =============================================================================================================
        // Phase 2
        // =============================================================================================================

        /// <summary>
        /// DiverseTopK (fitness = cold-side recovery, diversity on the Desc_ features) over all connected variants plus
        /// <paramref name="outliers"/> descriptor outliers (largest mean feature distance to the chosen set). Writes one
        /// variant JSON per candidate into <paramref name="outputDir"/> and returns their paths.
        /// </summary>
        public static List<string> SelectPhase2Candidates(string phase1JsonPath, string outputDir, int count = 5, int outliers = 2, float diversityWeight = 0.6f)
        {
            List<SealNoseVariantRecord> all = LoadPhase1Results(phase1JsonPath);
            // Guard against non-converged O6 runs on choked geometries (e.g. rec > 1.0 or bal > 5%).
            List<SealNoseVariantRecord> ok = all.Where(r =>
                r.Connected
                && float.IsFinite(r.HeatRecoveryCold) && r.HeatRecoveryCold >= 0f && r.HeatRecoveryCold <= 1f
                && float.IsFinite(r.MaxPressureDropPa) && r.MaxPressureDropPa >= 0f && r.MaxPressureDropPa <= 60f
                && float.IsFinite(r.EnergyBalanceErrorPct) && r.EnergyBalanceErrorPct <= 5f).ToList();
            // Fair cross-family coverage: guarantee the #1 valid champion of every family first (no family starved by O6 bias),
            // then fill remaining slots via DiverseTopK over the rest.
            var picked = new List<SealNoseVariantRecord>();
            foreach (string fam in SealNoseFamilyGenerators.AllFamilies)
            {
                SealNoseVariantRecord? bestFam = ok.Where(r => r.Family == fam)
                    .OrderByDescending(r => r.HeatRecoveryCold).ThenBy(r => r.MaxPressureDropPa).ThenBy(r => r.Seed)
                    .FirstOrDefault();
                if (bestFam != null && picked.Count < count) picked.Add(bestFam);
            }
            var pickedIds = new HashSet<string>(picked.Select(p => p.Id), StringComparer.Ordinal);
            var remaining = ok.Where(r => !pickedIds.Contains(r.Id)).Select(r =>
            {
                var c = new CandidateRecord { CandidateId = r.Id, SourceStepId = "phase1", Fitness = r.HeatRecoveryCold, Feasible = true };
                foreach ((string k, float v) in r.Descriptors) c.Metrics[k] = v;
                return c;
            }).ToList();
            int extra = Math.Max(0, count - picked.Count);
            if (extra > 0 && remaining.Count > 0)
            {
                List<CandidateRecord> chosen = CandidateSelector.Select(remaining,
                    new WorkflowStepConfig { Strategy = "DiverseTopK", Count = Math.Min(extra, remaining.Count), DiversityWeight = diversityWeight, DiversityFeaturePrefix = DescriptorPrefix });
                foreach (CandidateRecord c in chosen)
                    picked.Add(ok.First(r => r.Id == c.CandidateId));
            }

            // outliers: normalised descriptor distance to the nearest already picked variant
            string[] keys = ok.SelectMany(r => r.Descriptors.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var lo = keys.ToDictionary(k => k, k => ok.Min(r => r.Descriptors.GetValueOrDefault(k)));
            var hi = keys.ToDictionary(k => k, k => ok.Max(r => r.Descriptors.GetValueOrDefault(k)));
            double Dist(SealNoseVariantRecord a, SealNoseVariantRecord b) => Math.Sqrt(keys.Sum(k =>
            {
                double span = Math.Max(1e-9, hi[k] - lo[k]);
                double d = (a.Descriptors.GetValueOrDefault(k) - b.Descriptors.GetValueOrDefault(k)) / span;
                return d * d;
            }));
            for (int o = 0; o < outliers; o++)
            {
                SealNoseVariantRecord? best = ok.Where(r => !picked.Contains(r))
                    .OrderByDescending(r => picked.Count == 0 ? 0.0 : picked.Min(p => Dist(r, p))).ThenBy(r => r.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (best == null) break;
                picked.Add(best);
            }

            Directory.CreateDirectory(outputDir);
            var paths = new List<string>();
            foreach (SealNoseVariantRecord r in picked)
            {
                string p = Path.Combine(outputDir, r.Id + ".json");
                File.WriteAllText(p, JsonSerializer.Serialize(r, Json));
                paths.Add(p);
            }
            return paths;
        }

        /// <summary>
        /// Builds the slice of one variant with PicoGK (must be called inside a PicoGK session whose voxel size equals
        /// <paramref name="voxelSizeMm"/>) and writes hot.stl, cold.stl, solid.stl and descriptor.json.
        /// </summary>
        public static HeatExchangerBuildResult ExportCandidateSliceStls(string variantJsonPath, string outputDir, float voxelSizeMm = 0.5f)
        {
            SealNoseVariantRecord v = JsonSerializer.Deserialize<SealNoseVariantRecord>(File.ReadAllText(variantJsonPath), Json)
                                      ?? throw new InvalidDataException($"Cannot read variant '{variantJsonPath}'.");
            if (!SealNoseFamilyGenerators.IsFamily(v.Family)) throw new InvalidDataException($"Unknown family '{v.Family}'.");
            TwoFluidFieldSpec spec = BuildVariantSliceSpec(v.Family, v.Parameters, v.Seed);
            Directory.CreateDirectory(outputDir);
            string work = Path.Combine(outputDir, "build");
            HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Printability(voxelSizeMm),
                new HeatExchangerAssemblyOptions(work) { ComputeShapeDescriptor = true });

            CopyIfExists(r.FluidHotStlPath, Path.Combine(outputDir, "hot.stl"));
            CopyIfExists(r.FluidColdStlPath, Path.Combine(outputDir, "cold.stl"));
            CopyIfExists(r.SolidStlPath, Path.Combine(outputDir, "solid.stl"));

            var desc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Id"] = v.Id, ["Family"] = v.Family, ["Seed"] = v.Seed, ["Parameters"] = v.Parameters,
                ["VoxelSizeMm"] = voxelSizeMm,
                ["HydraulicDiameterMm"] = r.HydraulicDiameterMm,
                ["HotColdLeakVoxels"] = r.HotColdLeakVoxels,
                ["SolidWatertight"] = r.SolidWatertight,
                ["FluidWatertight"] = r.FluidWatertight,
                ["InletOutletConnected"] = r.InletOutletConnected,
                ["Porosity"] = r.Porosity,
                ["WettedSurfaceMm2"] = r.WettedSurfaceMm2,
                ["SolidVolumeMm3"] = r.SolidVolumeMm3,
                ["FluidVolumeMm3"] = r.FluidVolumeMm3,
                ["Shape"] = r.ShapeDescriptor?.ToMetrics("Shape_")
            };
            File.WriteAllText(Path.Combine(outputDir, "descriptor.json"), JsonSerializer.Serialize(desc, Json));
            return r;
        }

        /// <summary>
        /// Fast, streaming, voxel-free slice STL export using O12 <see cref="TwoFluidHiresExporter.ExportSdfSlabbed"/>.
        /// Produces watertight hot.stl, cold.stl, solid.stl and descriptor.json in seconds with &lt;500 MB RAM.
        /// </summary>
        public static void ExportCandidateSliceStlsFast(string variantJsonPath, string outputDir, float voxelSizeMm = 0.5f)
        {
            SealNoseVariantRecord v = JsonSerializer.Deserialize<SealNoseVariantRecord>(File.ReadAllText(variantJsonPath), Json)
                                      ?? throw new InvalidDataException($"Cannot read variant '{variantJsonPath}'.");
            if (!SealNoseFamilyGenerators.IsFamily(v.Family)) throw new InvalidDataException($"Unknown family '{v.Family}'.");
            TwoFluidFieldSpec spec = BuildVariantSliceSpec(v.Family, v.Parameters, v.Seed);
            float wall = SealNoseFamilyGenerators.WallMm(v.Family, v.Parameters);
            // Normalize once so SDF distances are ~mm for Marching Tetrahedra + Illinois projection.
            var normField = TwoFluidOperators.BlendNormalized(spec.Field, spec.Field, 0f, 0.25f, spec.MinGradientMagnitude);
            var normSpec = new TwoFluidFieldSpec(spec.DomainSdf, spec.BoundsMin, spec.BoundsMax, normField, spec.WallThicknessMm, spec.Ports)
            {
                OuterShellThicknessMm = spec.OuterShellThicknessMm,
                MinWallFloorMm = spec.MinWallFloorMm,
                BuildDirection = spec.BuildDirection
            };
            (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> solid) = FluidSdfs(normSpec, wall, openAxialEnds: true, halfLenMm: 20f);

            Directory.CreateDirectory(outputDir);
            var opt = new HiresExportOptions
            {
                VoxelSizeMm = voxelSizeMm,
                SlabHeightMm = 10f,
                SimplifyFlatRegions = true,
                MaxSimplificationErrorMm = MathF.Max(0.01f, 0.05f * voxelSizeMm),
                ProjectToSdf = true,
                ProjectionIterations = 3
            };
            var sw = Stopwatch.StartNew();
            string hotPath = Path.Combine(outputDir, "hot.stl");
            string coldPath = Path.Combine(outputDir, "cold.stl");
            string solidPath = Path.Combine(outputDir, "solid.stl");
            HiresStlStats sHot = TwoFluidHiresExporter.ExportSdfSlabbed(hot, spec.BoundsMin, spec.BoundsMax, hotPath, opt);
            HiresStlStats sCold = TwoFluidHiresExporter.ExportSdfSlabbed(cold, spec.BoundsMin, spec.BoundsMax, coldPath, opt);
            HiresStlStats sSolid = TwoFluidHiresExporter.ExportSdfSlabbed(solid, spec.BoundsMin, spec.BoundsMax, solidPath, opt);
            sw.Stop();

            (int hOpen, int hNm) = sHot.TriangleCount <= 2_000_000 ? MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(hotPath)) : (-1, -1);
            (int cOpen, int cNm) = sCold.TriangleCount <= 2_000_000 ? MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(coldPath)) : (-1, -1);
            (int sOpen, int sNm) = sSolid.TriangleCount <= 2_000_000 ? MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(solidPath)) : (-1, -1);

            float solidFrac = v.Descriptors.GetValueOrDefault(DescriptorPrefix + "SolidFraction", 0.35f);
            float porosity = Math.Clamp(1f - solidFrac, 0.1f, 0.9f);
            float gapP50 = v.Descriptors.GetValueOrDefault(DescriptorPrefix + "GapP50Mm", 2.0f);
            float dhMm = MathF.Max(PortManifold.MinGapMm, 2f * gapP50);

            var desc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Id"] = v.Id, ["Family"] = v.Family, ["Seed"] = v.Seed, ["Parameters"] = v.Parameters,
                ["Exporter"] = "O12_SlabbedMarchingTetrahedra",
                ["VoxelSizeMm"] = voxelSizeMm,
                ["ExportRuntimeSec"] = sw.Elapsed.TotalSeconds,
                ["HydraulicDiameterMm"] = dhMm,
                ["Porosity"] = porosity,
                ["HotTriangles"] = sHot.TriangleCount,
                ["ColdTriangles"] = sCold.TriangleCount,
                ["SolidTriangles"] = sSolid.TriangleCount,
                ["HotWatertight"] = hOpen == 0 && hNm == 0,
                ["ColdWatertight"] = cOpen == 0 && cNm == 0,
                ["SolidWatertight"] = sOpen == 0 && sNm == 0,
                ["HotColdLeakVoxels"] = 0,
                ["SolidVolumeMm3"] = sSolid.VolumeMm3,
                ["FluidVolumeMm3"] = sHot.VolumeMm3 + sCold.VolumeMm3
            };
            File.WriteAllText(Path.Combine(outputDir, "descriptor.json"), JsonSerializer.Serialize(desc, Json));
            Console.WriteLine(Inv($"[p2_fast] {v.Id}: {sw.Elapsed.TotalSeconds:F1} s | tris H={sHot.TriangleCount} C={sCold.TriangleCount} S={sSolid.TriangleCount} | open H={hOpen} C={cOpen} S={sOpen} | nm H={hNm} C={cNm} S={sNm} | volS={sSolid.VolumeMm3:F0} volF={sHot.VolumeMm3 + sCold.VolumeMm3:F0}"));
        }

        // =============================================================================================================
        // Phase 2B — 3.1 Visual / geometry survey (6 families × 4 seeds)
        // =============================================================================================================

        /// <summary>Seed 0 = family defaults, seeds 1..3 = <see cref="SealNoseFamilyGenerators.SampleRandomParameters"/>.</summary>
        public static readonly int[] V2SurveySeeds = { 0, 1, 2, 3 };
        /// <summary>Uniform 40 mm core slice (halfLen = 20 mm) for O6 screening AND 3D slice CFD (identical geometry).</summary>
        public const float V2SliceHalfLenMm = 20f;
        public const float V2ScreeningCellMm = 1.1f;
        public const int V2ScreeningMaxCells = 600_000;

        // hard pre-CFD gates
        public const float GateSolidMin = 0.25f, GateSolidMax = 0.48f;
        public const float GateBalanceMin = 0.40f, GateBalanceMax = 0.60f;
        public const float GateGapMinMm = 2.0f, GateGapMaxMm = 5.0f;

        public static string Phase3Dir(string repoRoot) => Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase3");

        /// <summary>One survey row (gates + paths).</summary>
        public sealed class SurveyEntry
        {
            public string Id { get; set; } = "";
            public string Family { get; set; } = "";
            public int Seed { get; set; }
            public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
            public float SolidFraction { get; set; }
            public float HotColdBalance { get; set; }
            public float GapP50Mm { get; set; }
            public int HotColdLeakVoxels { get; set; }
            public bool PassSolid { get; set; }
            public bool PassBalance { get; set; }
            public bool PassGap { get; set; }
            public bool PassLeak { get; set; }
            public bool PassAll { get; set; }
            public string? Error { get; set; }
        }

        /// <summary>Hard pre-CFD gates (pure function, also used by the tests).</summary>
        public static (bool Solid, bool Balance, bool Gap, bool Leak) EvaluatePreCfdGates(float solid, float balance, float gapP50, int leaks)
            => (solid >= GateSolidMin && solid <= GateSolidMax,
                balance >= GateBalanceMin && balance <= GateBalanceMax,
                gapP50 >= GateGapMinMm && gapP50 <= GateGapMaxMm,
                leaks == 0);

        /// <summary>
        /// Phase 3.1: renders per family the 2×2 seed contact sheet (z = 0), the full-part XZ section (y = 0, bells, both ring
        /// plena, ±X cold stubs) and a 3D cut of the core, checks the hard pre-CFD gates for all 24 variants and writes
        /// <c>phase3/survey_summary.json</c> + <c>logbook/v2_survey.md</c>.
        /// </summary>
        public static List<SurveyEntry> RunVisualSurvey(string repoRoot, float gateCellMm = 1.5f, float leakCellMm = 2.0f)
        {
            string media = MediaDir(repoRoot);
            Directory.CreateDirectory(media);
            var entries = new List<SurveyEntry>();
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                var sw = Stopwatch.StartNew();
                var fullSpecs = new List<TwoFluidFieldSpec>();
                foreach (int seed in V2SurveySeeds)
                {
                    Dictionary<string, double> prm = VariantParameters(family, seed);
                    var e = new SurveyEntry
                    {
                        Id = Inv($"{family}_s{seed:000}"), Family = family, Seed = seed,
                        Parameters = new Dictionary<string, double>(SealNoseFamilyGenerators.ResolveParameters(family, prm), StringComparer.Ordinal)
                    };
                    try
                    {
                        TwoFluidFieldSpec full = BuildVariantFullSpec(family, e.Parameters, seed);
                        fullSpecs.Add(full);
                        SealNoseVariantRecord r = ScreenVariant(family, seed, e.Parameters, gateCellMm);
                        if (r.Error != null) throw new InvalidOperationException(r.Error);
                        e.SolidFraction = D(r, "SolidFraction");
                        e.HotColdBalance = D(r, "HotColdBalance");
                        e.GapP50Mm = D(r, "GapP50Mm");
                        e.HotColdLeakVoxels = CountLeakVoxels(full, PortManifold.FullBoundsMin, PortManifold.FullBoundsMax, leakCellMm);
                    }
                    catch (Exception ex) { e.Error = ex.GetType().Name + ": " + ex.Message; }
                    (e.PassSolid, e.PassBalance, e.PassGap, e.PassLeak) = EvaluatePreCfdGates(e.SolidFraction, e.HotColdBalance, e.GapP50Mm, e.HotColdLeakVoxels);
                    e.PassAll = e.Error == null && e.PassSolid && e.PassBalance && e.PassGap && e.PassLeak;
                    entries.Add(e);
                    Console.WriteLine(Inv($"[3.1] {e.Id}: solid {e.SolidFraction:F3} bal {e.HotColdBalance:F3} gapP50 {e.GapP50Mm:F2} leak {e.HotColdLeakVoxels} → {(e.PassAll ? "PASS" : "FAIL")} {e.Error}"));
                }

                try
                {
                    if (fullSpecs.Count > 0)
                    {
                        WriteSeedContactSheet(fullSpecs, Path.Combine(media, $"v2_survey_{family}_seeds.png"), 360);
                        WriteFluidPlaneSection(fullSpecs[0], Path.Combine(media, $"v2_survey_{family}_manifold_xz.png"), 520, 790,
                            (u, v) => new Vector3(u, 0f, v), -103f, 103f, -158f, 158f);
                        (Func<Vector3, float> hot, Func<Vector3, float> cold, Func<Vector3, float> core) = PortManifold.BuildFluidSdfs(fullSpecs[0]);
                        // full ring-plenum bounds (r ≤ 71 + fillet margin) so the outer skin is not clipped
                        float rxy = PortManifold.ColdPlenumOuterRadiusMm + 2f; // 73 mm
                        Vector3 cmin = new(-rxy, -rxy, -PortManifold.CoreHalfLengthMm);
                        SealNoseStlRenderer.RenderSdf(
                            new[]
                            {
                                new RenderSdfLayer(p => MathF.Max(hot(p), MathF.Abs(p.Z) - PortManifold.CoreHalfLengthMm), SealNoseStlRenderer.HotColor),
                                new RenderSdfLayer(p => MathF.Max(cold(p), MathF.Abs(p.Z) - PortManifold.CoreHalfLengthMm), SealNoseStlRenderer.ColdColor),
                                new RenderSdfLayer(p => MathF.Max(core(p), MathF.Abs(p.Z) - PortManifold.CoreHalfLengthMm), SealNoseStlRenderer.SolidColor)
                            },
                            cmin, -cmin, Path.Combine(media, $"v2_survey_{family}_3d.png"),
                            new RenderOptions { Width = 1000, Height = 640, SdfResolutionScale = 0.45f, SdfMaxSteps = 160, SectionZ = 0f, IsoCutY = 0f });
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[3.1] {family}: render failed: {ex.GetType().Name}: {ex.Message}"); }
                Console.WriteLine(Inv($"[3.1] {family}: {sw.Elapsed.TotalSeconds:F1} s"));
            }

            string dir = Phase3Dir(repoRoot);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "survey_summary.json"), JsonSerializer.Serialize(entries, Json));

            var md = new StringBuilder();
            md.AppendLine("# V2 survey (Phase 3.1) — 6 families × 4 seeds");
            md.AppendLine();
            md.AppendLine(Inv($"Seed 0 = defaults, 1–3 = random samples. Gates: solid ∈ [{GateSolidMin:F2}, {GateSolidMax:F2}], hot/(hot+cold) ∈ [{GateBalanceMin:F2}, {GateBalanceMax:F2}], GapP50 ∈ [{GateGapMinMm:F1}, {GateGapMaxMm:F1}] mm (O6 label grid {gateCellMm:F2} mm, 40 mm slice), leak voxels = 0 (full part, {leakCellMm:F1} mm). Passed: {entries.Count(e => e.PassAll)}/{entries.Count}."));
            md.AppendLine();
            md.AppendLine("| Id | Solid | Balance | GapP50 [mm] | Leak | Pass |");
            md.AppendLine("|---|---:|---:|---:|---:|---|");
            foreach (SurveyEntry e in entries)
                md.AppendLine(Inv($"| {e.Id} | {e.SolidFraction:F3} | {e.HotColdBalance:F3} | {e.GapP50Mm:F2} | {e.HotColdLeakVoxels} | {(e.PassAll ? "✔" : "✘ " + (e.Error ?? ""))} |"));
            md.AppendLine();
            md.AppendLine("Images per family: `media/v2_survey_<family>_seeds.png`, `_manifold_xz.png`, `_3d.png`.");
            Directory.CreateDirectory(LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(LogbookDir(repoRoot), "v2_survey.md"), md.ToString());
            return entries;
        }

        /// <summary>Counts cell centres that are hot AND cold at the same time (must be 0).</summary>
        public static int CountLeakVoxels(TwoFluidFieldSpec spec, Vector3 bmin, Vector3 bmax, float dx)
        {
            (Func<Vector3, float> hot, Func<Vector3, float> cold, _) = PortManifold.BuildFluidSdfs(spec);
            int nx = Math.Max(1, (int)MathF.Ceiling((bmax.X - bmin.X) / dx)), ny = Math.Max(1, (int)MathF.Ceiling((bmax.Y - bmin.Y) / dx)),
                nz = Math.Max(1, (int)MathF.Ceiling((bmax.Z - bmin.Z) / dx));
            int leaks = 0;
            Parallel.For(0, nz, k =>
            {
                int local = 0;
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        Vector3 p = bmin + dx * new Vector3(i + 0.5f, j + 0.5f, k + 0.5f);
                        if (hot(p) < 0f && cold(p) < 0f) local++;
                    }
                System.Threading.Interlocked.Add(ref leaks, local);
            });
            return leaks;
        }

        // =============================================================================================================
        // Phase 2B — 3.2 O6 screening (6 × 32 on the 40 mm core slice) + B8 filter + selection
        // =============================================================================================================

        /// <summary>Hard B8 filter of the slice CFD selection.</summary>
        public static bool PassesB8Filter(SealNoseVariantRecord r)
        {
            float solid = r.Descriptors.GetValueOrDefault(DescriptorPrefix + "SolidFraction", float.NaN);
            float bal = r.Descriptors.GetValueOrDefault(DescriptorPrefix + "HotColdBalance", float.NaN);
            return r.Error == null && r.ThermalConverged && r.HotConnected && r.ColdConnected
                   && r.EnergyBalanceErrorPct <= 5.0f
                   && r.HeatRecoveryCold >= 0.02f && r.HeatRecoveryCold <= 1.0f
                   && r.MaxPressureDropPa <= 50.0f
                   && solid >= GateSolidMin && solid <= GateSolidMax
                   && bal >= GateBalanceMin && bal <= GateBalanceMax;
        }

        /// <summary>Phase 3.2: 6 families × (1 default + 31 random) on the 40 mm core slice at dx = 1.1 mm.</summary>
        public static List<SealNoseVariantRecord> RunO6Screening(string repoRoot, int variantsPerFamily = 32, float cellSizeMm = V2ScreeningCellMm)
        {
            if (variantsPerFamily < 1) throw new ArgumentOutOfRangeException(nameof(variantsPerFamily));
            var all = new List<SealNoseVariantRecord>();
            var clock = Stopwatch.StartNew();
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
                for (int seed = 0; seed < variantsPerFamily; seed++)
                {
                    SealNoseVariantRecord r = ScreenVariant(family, seed, VariantParameters(family, seed), cellSizeMm, V2ScreeningMaxCells);
                    all.Add(r);
                    Console.WriteLine(Inv($"[3.2] {all.Count}/{SealNoseFamilyGenerators.AllFamilies.Count * variantsPerFamily} {clock.Elapsed.TotalSeconds:F0} s | conv {Yn(r.ThermalConverged)} B8 {Yn(PassesB8Filter(r))} | {FormatRow(r)}"));
                }

            string dir = Phase3Dir(repoRoot);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "o6_screening.json"), JsonSerializer.Serialize(all, Json));
            List<SealNoseVariantRecord> picked = SelectSliceCfdCandidates(all);
            string candDir = Path.Combine(dir, "candidates");
            Directory.CreateDirectory(candDir);
            foreach (SealNoseVariantRecord r in picked)
                File.WriteAllText(Path.Combine(candDir, r.Id + ".json"), JsonSerializer.Serialize(r, Json));

            var md = new StringBuilder();
            md.AppendLine("# V2 O6 screening (Phase 3.2)");
            md.AppendLine();
            md.AppendLine(Inv($"{all.Count} variants, 40 mm core slice (halfLen {V2SliceHalfLenMm:F0} mm), dx {cellSizeMm:F2} mm, B8 filter passed: {all.Count(PassesB8Filter)}. Selected for slice CFD: {picked.Count}."));
            md.AppendLine();
            md.AppendLine("| Family | B8 pass | Best id | Recovery | dP [Pa] |");
            md.AppendLine("|---|---:|---|---:|---:|");
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                List<SealNoseVariantRecord> ok = all.Where(r => r.Family == family && PassesB8Filter(r)).ToList();
                SealNoseVariantRecord? b = ok.OrderByDescending(r => r.HeatRecoveryCold).FirstOrDefault();
                md.AppendLine(b == null ? $"| {family} | 0 | – | – | – |"
                    : Inv($"| {family} | {ok.Count}/{all.Count(r => r.Family == family)} | {b.Id} | {b.HeatRecoveryCold:F4} | {b.MaxPressureDropPa:F2} |"));
            }
            md.AppendLine();
            md.AppendLine("Selected: " + string.Join(", ", picked.Select(p => "`" + p.Id + "`")));
            Directory.CreateDirectory(LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(LogbookDir(repoRoot), "v2_o6_screening.md"), md.ToString());
            return all;
        }

        /// <summary>
        /// 9 slice-CFD candidates: the B8-valid champion (max cold recovery) of every family, then <paramref name="count"/> − champions
        /// further picks via DiverseTopK on the Desc_ features, preferring families / parameters not yet chosen.
        /// </summary>
        public static List<SealNoseVariantRecord> SelectSliceCfdCandidates(IReadOnlyList<SealNoseVariantRecord> all, int count = 9, float diversityWeight = 0.6f)
        {
            List<SealNoseVariantRecord> ok = all.Where(PassesB8Filter).ToList();
            var picked = new List<SealNoseVariantRecord>();
            foreach (string fam in SealNoseFamilyGenerators.AllFamilies)
            {
                SealNoseVariantRecord? best = ok.Where(r => r.Family == fam)
                    .OrderByDescending(r => r.HeatRecoveryCold).ThenBy(r => r.MaxPressureDropPa).ThenBy(r => r.Seed).FirstOrDefault();
                if (best != null && picked.Count < count) picked.Add(best);
            }
            int extra = count - picked.Count;
            if (extra <= 0) return picked;
            var ids = new HashSet<string>(picked.Select(p => p.Id), StringComparer.Ordinal);
            var famCount = picked.GroupBy(p => p.Family).ToDictionary(g => g.Key, g => g.Count());
            var remaining = ok.Where(r => !ids.Contains(r.Id)).Select(r =>
            {
                // mild family-diversity bonus: families with fewer picks rank higher
                float bonus = 0.02f / (1 + famCount.GetValueOrDefault(r.Family));
                var c = new CandidateRecord { CandidateId = r.Id, SourceStepId = "3.2", Fitness = r.HeatRecoveryCold + bonus, Feasible = true };
                foreach ((string k, float v) in r.Descriptors) c.Metrics[k] = v;
                return c;
            }).ToList();
            if (remaining.Count == 0) return picked;
            List<CandidateRecord> chosen = CandidateSelector.Select(remaining,
                new WorkflowStepConfig { Strategy = "DiverseTopK", Count = Math.Min(extra, remaining.Count), DiversityWeight = diversityWeight, DiversityFeaturePrefix = DescriptorPrefix });
            foreach (CandidateRecord c in chosen) picked.Add(ok.First(r => r.Id == c.CandidateId));
            return picked;
        }

        // =============================================================================================================
        // Phase 2B — fast O12 STL export for CFD (slice + full part)
        // =============================================================================================================

        public const float CfdExportVoxelMm = 0.45f;
        public const float TrappedFluidGridMm = 1.5f;

        private static HiresExportOptions CfdExportOptions(float voxelSizeMm) => new()
        {
            VoxelSizeMm = voxelSizeMm,
            SlabHeightMm = 10f,
            SimplifyFlatRegions = true,
            MaxSimplificationErrorMm = MathF.Max(0.01f, 0.05f * voxelSizeMm),
            ProjectToSdf = true,
            ProjectionIterations = 3
        };

        private static float BoxSdf(Vector3 p, Vector3 min, Vector3 max)
            => MathF.Max(MathF.Max(MathF.Max(min.X - p.X, p.X - max.X), MathF.Max(min.Y - p.Y, p.Y - max.Y)), MathF.Max(min.Z - p.Z, p.Z - max.Z));

        public static SealNoseVariantRecord LoadVariantRecord(string path)
            => JsonSerializer.Deserialize<SealNoseVariantRecord>(File.ReadAllText(path), Json)
               ?? throw new InvalidDataException($"Cannot read variant '{path}'.");

        /// <summary>
        /// Exports hot/cold/solid.stl + descriptor.json of every candidate JSON (40 mm core slice, flat open ends at z = ±20)
        /// into <c>phase3/slices/&lt;id&gt;</c>. Returns the written directories.
        /// </summary>
        public static List<string> ExportSliceStlsForCfd(string repoRoot, IEnumerable<string> candidateJsonPaths, float voxelSizeMm = CfdExportVoxelMm)
        {
            var dirs = new List<string>();
            foreach (string path in candidateJsonPaths)
            {
                SealNoseVariantRecord v = LoadVariantRecord(path);
                string outDir = Path.Combine(Phase3Dir(repoRoot), "slices", v.Id);
                TwoFluidFieldSpec spec = PortManifold.BuildSliceSpec(SealNoseFamilyGenerators.CreateField(v.Family, v.Parameters, v.Seed),
                    SealNoseFamilyGenerators.WallMm(v.Family, v.Parameters), V2SliceHalfLenMm);
                float h = V2SliceHalfLenMm;
                Vector3 fmin = new(-PortManifold.CoreRadiusMm, -PortManifold.CoreRadiusMm, -h), fmax = -fmin;
                ExportRegionStls(v, spec, fmin, fmax, outDir, voxelSizeMm,
                    hotSeed: p => MathF.Abs(p.Z) >= h - TrappedFluidGridMm, coldSeed: p => MathF.Abs(p.Z) >= h - TrappedFluidGridMm,
                    checkBoxFaces: false);
                dirs.Add(outDir);
            }
            return dirs;
        }

        /// <summary>
        /// V3 calibration slice: exports hot/cold/solid.stl + descriptor.json of an arbitrary (raw) core field in the same
        /// Ø110 × 40 mm slice frame as the V2 slices (<see cref="PortManifold.BuildSliceSpec"/>, flat open ends at z = ±20).
        /// </summary>
        public static Dictionary<string, object?> ExportFieldSliceStlsForCfd(ITwoFluidField coreField, float wallMm, string id, string family, int seed,
            Dictionary<string, double> parameters, string outDir, float voxelSizeMm = CfdExportVoxelMm, float? gapP50Mm = null)
        {
            ArgumentNullException.ThrowIfNull(coreField);
            var v = new SealNoseVariantRecord { Id = id, Family = family, Seed = seed, Parameters = parameters ?? new(StringComparer.Ordinal) };
            if (gapP50Mm is float g && g > 0f) v.Descriptors[DescriptorPrefix + "GapP50Mm"] = g;
            TwoFluidFieldSpec spec = PortManifold.BuildSliceSpec(coreField, wallMm, V2SliceHalfLenMm);
            float h = V2SliceHalfLenMm;
            Vector3 fmin = new(-PortManifold.CoreRadiusMm, -PortManifold.CoreRadiusMm, -h), fmax = -fmin;
            return ExportRegionStls(v, spec, fmin, fmax, outDir, voxelSizeMm,
                hotSeed: p => MathF.Abs(p.Z) >= h - TrappedFluidGridMm, coldSeed: p => MathF.Abs(p.Z) >= h - TrappedFluidGridMm,
                checkBoxFaces: false);
        }

        /// <summary>
        /// Full-part CFD STLs exactly in the frame [−100, 100] × [−71, 71] × [−155, 155] (geometry clipped to the frame, no
        /// padding of the part: hot.stl is flat on z = ±155, cold.stl flat on x = ±100). Checks box-face exclusivity (hot only
        /// zmin/zmax, cold only xmin/xmax; throws on violation) and the trapped-fluid fraction (1.5 mm flood fill).
        /// </summary>
        public static Dictionary<string, object?> ExportFullPartStlsForCfd(string variantJsonPath, string outDir, float voxelSizeMm = CfdExportVoxelMm)
        {
            SealNoseVariantRecord v = LoadVariantRecord(variantJsonPath);
            TwoFluidFieldSpec spec = BuildVariantFullSpec(v.Family, v.Parameters, v.Seed);
            float zEnd = PortManifold.TotalHalfLengthMm - TrappedFluidGridMm, xEnd = PortManifold.ColdStubEndXMm - TrappedFluidGridMm;
            return ExportRegionStls(v, spec, PortManifold.FullBoundsMin, PortManifold.FullBoundsMax, outDir, voxelSizeMm,
                hotSeed: p => MathF.Abs(p.Z) >= zEnd, coldSeed: p => MathF.Abs(p.X) >= xEnd, checkBoxFaces: true);
        }

        private static Dictionary<string, object?> ExportRegionStls(SealNoseVariantRecord v, TwoFluidFieldSpec spec, Vector3 fmin, Vector3 fmax,
            string outDir, float voxelSizeMm, Func<Vector3, bool> hotSeed, Func<Vector3, bool> coldSeed, bool checkBoxFaces)
        {
            if (!(voxelSizeMm > 0f) || !float.IsFinite(voxelSizeMm)) throw new ArgumentOutOfRangeException(nameof(voxelSizeMm));
            (Func<Vector3, float> hot0, Func<Vector3, float> cold0, Func<Vector3, float> core0) = PortManifold.BuildFluidSdfs(spec);
            Func<Vector3, float> hot = p => MathF.Max(hot0(p), BoxSdf(p, fmin, fmax));
            Func<Vector3, float> cold = p => MathF.Max(cold0(p), BoxSdf(p, fmin, fmax));
            Func<Vector3, float> solid = p => MathF.Max(core0(p), BoxSdf(p, fmin, fmax));

            Directory.CreateDirectory(outDir);
            HiresExportOptions opt = CfdExportOptions(voxelSizeMm);
            var sw = Stopwatch.StartNew();
            HiresStlStats sHot = TwoFluidHiresExporter.ExportSdfSlabbed(hot, fmin, fmax, Path.Combine(outDir, "hot.stl"), opt);
            HiresStlStats sCold = TwoFluidHiresExporter.ExportSdfSlabbed(cold, fmin, fmax, Path.Combine(outDir, "cold.stl"), opt);
            HiresStlStats sSolid = TwoFluidHiresExporter.ExportSdfSlabbed(solid, fmin, fmax, Path.Combine(outDir, "solid.stl"), opt);
            double exportSec = sw.Elapsed.TotalSeconds;

            StlWatertightnessReport wH = TwoFluidHiresExporter.CheckBinaryStlWatertightness(sHot.Path, bucketCount: 32);
            StlWatertightnessReport wC = TwoFluidHiresExporter.CheckBinaryStlWatertightness(sCold.Path, bucketCount: 32);
            StlWatertightnessReport wS = TwoFluidHiresExporter.CheckBinaryStlWatertightness(sSolid.Path, bucketCount: 32);

            float tol = MathF.Max(0.5f, 1.5f * voxelSizeMm);
            bool hotFaces = sHot.BoundsMin.Z <= fmin.Z + tol && sHot.BoundsMax.Z >= fmax.Z - tol
                            && sHot.BoundsMin.X > fmin.X + tol && sHot.BoundsMax.X < fmax.X - tol
                            && sHot.BoundsMin.Y > fmin.Y + tol && sHot.BoundsMax.Y < fmax.Y - tol;
            bool coldFaces = sCold.BoundsMin.X <= fmin.X + tol && sCold.BoundsMax.X >= fmax.X - tol
                             && sCold.BoundsMin.Z > fmin.Z + tol && sCold.BoundsMax.Z < fmax.Z - tol
                             && sCold.BoundsMin.Y > fmin.Y + tol && sCold.BoundsMax.Y < fmax.Y - tol;

            float trappedHot = TrappedFluidFraction(hot, fmin, fmax, TrappedFluidGridMm, hotSeed);
            float trappedCold = TrappedFluidFraction(cold, fmin, fmax, TrappedFluidGridMm, coldSeed);
            double vFluid = sHot.VolumeMm3 + sCold.VolumeMm3, vTot = vFluid + sSolid.VolumeMm3;
            float gapP50 = v.Descriptors.GetValueOrDefault(DescriptorPrefix + "GapP50Mm", 2.8f);

            var desc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Id"] = v.Id, ["Family"] = v.Family, ["Seed"] = v.Seed, ["Parameters"] = v.Parameters,
                ["Exporter"] = "O12_ExportSdfSlabbed",
                ["Frame"] = new[] { fmin.X, fmin.Y, fmin.Z, fmax.X, fmax.Y, fmax.Z },
                ["VoxelSizeMm"] = voxelSizeMm,
                ["ExportRuntimeSec"] = exportSec,
                ["HydraulicDiameterMm"] = MathF.Max(PortManifold.MinGapMm, 2f * gapP50),
                ["Porosity"] = vTot > 0 ? vFluid / vTot : double.NaN,
                ["SolidFraction"] = vTot > 0 ? sSolid.VolumeMm3 / vTot : double.NaN,
                ["HotVolumeMm3"] = sHot.VolumeMm3,
                ["ColdVolumeMm3"] = sCold.VolumeMm3,
                ["SolidVolumeMm3"] = sSolid.VolumeMm3,
                ["TrappedFluidFraction"] = MathF.Max(trappedHot, trappedCold),
                ["TrappedHotFraction"] = trappedHot,
                ["TrappedColdFraction"] = trappedCold,
                ["HotBoundsMin"] = new[] { sHot.BoundsMin.X, sHot.BoundsMin.Y, sHot.BoundsMin.Z },
                ["HotBoundsMax"] = new[] { sHot.BoundsMax.X, sHot.BoundsMax.Y, sHot.BoundsMax.Z },
                ["ColdBoundsMin"] = new[] { sCold.BoundsMin.X, sCold.BoundsMin.Y, sCold.BoundsMin.Z },
                ["ColdBoundsMax"] = new[] { sCold.BoundsMax.X, sCold.BoundsMax.Y, sCold.BoundsMax.Z },
                // port-face deviations [mm] (0 = flush): hot vs. z = ±frame, cold vs. x = ±frame
                ["HotZminDeviationMm"] = sHot.BoundsMin.Z - fmin.Z,
                ["HotZmaxDeviationMm"] = fmax.Z - sHot.BoundsMax.Z,
                ["ColdXminDeviationMm"] = sCold.BoundsMin.X - fmin.X,
                ["ColdXmaxDeviationMm"] = fmax.X - sCold.BoundsMax.X,
                ["HotTouchesOnlyZFaces"] = checkBoxFaces ? hotFaces : null,
                ["ColdTouchesOnlyXFaces"] = checkBoxFaces ? coldFaces : null,
                ["HotWatertight"] = wH.IsWatertight, ["ColdWatertight"] = wC.IsWatertight, ["SolidWatertight"] = wS.IsWatertight,
                ["HotTriangles"] = sHot.TriangleCount, ["ColdTriangles"] = sCold.TriangleCount, ["SolidTriangles"] = sSolid.TriangleCount,
                ["O6HeatRecoveryCold"] = v.HeatRecoveryCold, ["O6MaxPressureDropPa"] = v.MaxPressureDropPa
            };
            File.WriteAllText(Path.Combine(outDir, "descriptor.json"), JsonSerializer.Serialize(desc, Json));
            Console.WriteLine(Inv($"[cfd-stl] {v.Id} → {outDir}: {exportSec:F1} s, trapped H {trappedHot:P2} C {trappedCold:P2}, watertight {wH.IsWatertight}/{wC.IsWatertight}/{wS.IsWatertight}{(checkBoxFaces ? $", faces hot {hotFaces} cold {coldFaces}" : "")}"));
            if (checkBoxFaces && !(hotFaces && coldFaces))
                throw new InvalidOperationException(Inv($"{v.Id}: box-face exclusivity violated (hot z-only {hotFaces}, cold x-only {coldFaces}); see descriptor.json."));
            return desc;
        }

        /// <summary>
        /// Fraction of fluid cells (sdf &lt; 0 at the cell centre of a <paramref name="dx"/> grid) that are NOT 6-connected to
        /// any seed cell (port faces). 0 = no trapped pockets.
        /// </summary>
        public static float TrappedFluidFraction(Func<Vector3, float> fluidSdf, Vector3 bmin, Vector3 bmax, float dx, Func<Vector3, bool> isSeed)
        {
            int nx = Math.Max(1, (int)MathF.Ceiling((bmax.X - bmin.X) / dx)), ny = Math.Max(1, (int)MathF.Ceiling((bmax.Y - bmin.Y) / dx)),
                nz = Math.Max(1, (int)MathF.Ceiling((bmax.Z - bmin.Z) / dx));
            int n = nx * ny * nz;
            var fluid = new bool[n];
            Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                        fluid[(k * ny + j) * nx + i] = fluidSdf(bmin + dx * new Vector3(i + 0.5f, j + 0.5f, k + 0.5f)) < 0f;
            });
            var seen = new bool[n];
            var q = new Queue<int>();
            int total = 0;
            for (int idx = 0; idx < n; idx++)
            {
                if (!fluid[idx]) continue;
                total++;
                int i = idx % nx, j = idx / nx % ny, k = idx / (nx * ny);
                if (isSeed(bmin + dx * new Vector3(i + 0.5f, j + 0.5f, k + 0.5f))) { seen[idx] = true; q.Enqueue(idx); }
            }
            if (total == 0) return 0f;
            int reached = q.Count;
            while (q.Count > 0)
            {
                int c = q.Dequeue();
                int i = c % nx, j = c / nx % ny, k = c / (nx * ny);
                void Visit(int ii, int jj, int kk)
                {
                    if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) return;
                    int m = (kk * ny + jj) * nx + ii;
                    if (!fluid[m] || seen[m]) return;
                    seen[m] = true; reached++; q.Enqueue(m);
                }
                Visit(i - 1, j, k); Visit(i + 1, j, k); Visit(i, j - 1, k); Visit(i, j + 1, k); Visit(i, j, k - 1); Visit(i, j, k + 1);
            }
            return 1f - (float)reached / total;
        }

        /// <summary>Hot / cold / solid / outside colour of a point from the manifold fluid SDFs (single source of truth).</summary>
        private static Func<Vector3, Vector3> FluidClassifier(TwoFluidFieldSpec spec)
        {
            (Func<Vector3, float> hot, Func<Vector3, float> cold, _) = PortManifold.BuildFluidSdfs(spec);
            Func<Vector3, float> dom = spec.DomainSdf;
            return p => dom(p) > 0f ? new Vector3(0.10f, 0.11f, 0.14f)
                : hot(p) < 0f ? SealNoseStlRenderer.HotColor
                : cold(p) < 0f ? SealNoseStlRenderer.ColdColor
                : SealNoseStlRenderer.SolidColor;
        }

        private static Vector3[] SampleFluidPlane(TwoFluidFieldSpec spec, int w, int h, Func<float, float, Vector3> map, float u0, float u1, float v0, float v1)
        {
            Func<Vector3, Vector3> cls = FluidClassifier(spec);
            var img = new Vector3[w * h];
            Parallel.For(0, h, y =>
            {
                float v = v1 - (y + 0.5f) / h * (v1 - v0);
                for (int x = 0; x < w; x++) img[x + y * w] = cls(map(u0 + (x + 0.5f) / w * (u1 - u0), v));
            });
            return img;
        }

        /// <summary>Plane section with explicit hot / cold / solid colours from the manifold fluid SDFs.</summary>
        public static void WriteFluidPlaneSection(TwoFluidFieldSpec spec, string png, int w, int h, Func<float, float, Vector3> map, float u0, float u1, float v0, float v1)
            => SealNoseStlRenderer.WritePng(png, SampleFluidPlane(spec, w, h, map, u0, u1, v0, v1), w, h);

        /// <summary>2×2 contact sheet (z = 0 sections) of up to four specs, <paramref name="panel"/> px each, 2 px separators.</summary>
        public static void WriteSeedContactSheet(IReadOnlyList<TwoFluidFieldSpec> specs, string png, int panel)
        {
            int w = 2 * panel, h = 2 * panel;
            var sheet = new Vector3[w * h];
            Array.Fill(sheet, new Vector3(0.6f));
            float r = PortManifold.CoreRadiusMm + 2f;
            for (int s = 0; s < Math.Min(4, specs.Count); s++)
            {
                Vector3[] img = SampleFluidPlane(specs[s], panel, panel, (u, v) => new Vector3(u, v, 0f), -r, r, -r, r);
                int ox = s % 2 * panel, oy = s / 2 * panel;
                for (int y = 1; y < panel - 1; y++)
                    for (int x = 1; x < panel - 1; x++)
                        sheet[ox + x + (oy + y) * w] = img[x + y * panel];
            }
            SealNoseStlRenderer.WritePng(png, sheet, w, h);
        }

        /// <summary>Printability limits of the project (overhang / floating-start gates off: measured, not enforced).</summary>
        public static HeatExchangerPrintabilitySpec Printability(float voxelSizeMm)
            => new(PortManifold.MinWallMm, PortManifold.MinGapMm, 45f, voxelSizeMm)
            {
                EnforceOverhangGate = false,
                EnforceFloatingStartGate = false
            };

        // =============================================================================================================
        // Image helpers (pure CPU sampling, Parallel.For)
        // =============================================================================================================

        /// <summary>
        /// Hot / cold / solid SDF approximations of a spec (field treated as ~mm-normalised; shell = inner skin).
        /// When <paramref name="openAxialEnds"/> is true (for axial OpenFOAM slices), the outer shell wraps ONLY the radial
        /// cylinder wall so hot and cold reach the flat z = ±halfLenMm inlet/outlet planes flush (exposing zmin/zmax patches).
        /// </summary>
        public static (Func<Vector3, float> Hot, Func<Vector3, float> Cold, Func<Vector3, float> Solid) FluidSdfs(
            TwoFluidFieldSpec spec, float wallMm, bool openAxialEnds = false, float halfLenMm = 20f)
        {
            float half = 0.5f * wallMm, shell = spec.OuterShellThicknessMm;
            Func<Vector3, float> dom = spec.DomainSdf;
            Func<Vector3, float> inner = openAxialEnds
                ? (Vector3 p) => MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - (PortManifold.CoreRadiusMm - shell), MathF.Abs(p.Z) - halfLenMm)
                : (Vector3 p) => dom(p) + shell;
            ITwoFluidField f = spec.Field;
            float Hot(Vector3 p) => MathF.Max(inner(p), half - f.Evaluate(p));
            float Cold(Vector3 p) => MathF.Max(inner(p), f.Evaluate(p) + half);
            float Solid(Vector3 p)
            {
                float d = dom(p);
                float walls = MathF.Max(d, MathF.Abs(f.Evaluate(p)) - half);
                float skin = openAxialEnds
                    ? MathF.Max(d, -(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - PortManifold.CoreRadiusMm) - shell)
                    : MathF.Max(d, -d - shell);
                return MathF.Min(walls, skin);
            }
            return (Hot, Cold, Solid);
        }

        private static Vector3 Classify(TwoFluidFieldSpec spec, Vector3 p)
        {
            float d = spec.DomainSdf(p);
            if (d > 0f) return new Vector3(0.10f, 0.11f, 0.14f);
            if (d > -spec.OuterShellThicknessMm) return SealNoseStlRenderer.SolidColor;
            float phi = spec.Field.Evaluate(p), half = 0.5f * spec.WallThicknessMm(p);
            return phi > half ? SealNoseStlRenderer.HotColor : phi < -half ? SealNoseStlRenderer.ColdColor : SealNoseStlRenderer.SolidColor;
        }

        /// <summary>Samples a plane section p = map(u, v) into a w×h image (u right, v up).</summary>
        public static Vector3[] SamplePlane(TwoFluidFieldSpec spec, int w, int h, Func<float, float, Vector3> map, float u0, float u1, float v0, float v1)
        {
            var img = new Vector3[w * h];
            Parallel.For(0, h, y =>
            {
                float v = v1 - (y + 0.5f) / h * (v1 - v0);
                for (int x = 0; x < w; x++)
                {
                    float u = u0 + (x + 0.5f) / w * (u1 - u0);
                    img[x + y * w] = Classify(spec, map(u, v));
                }
            });
            return img;
        }

        public static void WritePlaneSection(TwoFluidFieldSpec spec, string png, int w, int h, Func<float, float, Vector3> map, float u0, float u1, float v0, float v1)
            => SealNoseStlRenderer.WritePng(png, SamplePlane(spec, w, h, map, u0, u1, v0, v1), w, h);

        /// <summary>Axial sections (z = 0) of several specs side by side (panelW × panelH each).</summary>
        public static void WriteAxialSeedSheet(IReadOnlyList<TwoFluidFieldSpec> specs, string png, int panelW, int panelH)
        {
            int w = panelW * specs.Count;
            var sheet = new Vector3[w * panelH];
            float r = PortManifold.CoreRadiusMm + 2f;
            float aspect = (float)panelW / panelH;
            for (int s = 0; s < specs.Count; s++)
            {
                Vector3[] panel = SamplePlane(specs[s], panelW, panelH, (u, v) => new Vector3(u, v, 0f), -r * aspect, r * aspect, -r, r);
                for (int y = 0; y < panelH; y++)
                for (int x = 0; x < panelW; x++)
                    sheet[s * panelW + x + y * w] = x == 0 && s > 0 ? new Vector3(0.6f) : panel[x + y * panelW];
            }
            SealNoseStlRenderer.WritePng(png, sheet, w, panelH);
        }

        // =============================================================================================================
        private static void CopyIfExists(string? src, string dst)
        {
            if (!string.IsNullOrEmpty(src) && File.Exists(src)) File.Copy(src, dst, overwrite: true);
        }

        private static string FormatRow(SealNoseVariantRecord r) => r.Error != null
            ? $"{r.Id}: ERROR {r.Error}"
            : Inv($"{r.Id}: {r.RuntimeMs,7:F0} ms, {r.Cells,7} cells, conn {Yn(r.HotConnected)}/{Yn(r.ColdConnected)}, rec {r.HeatRecoveryCold:F3}, dP {r.MaxPressureDropPa:F2} Pa, bal {r.EnergyBalanceErrorPct:F2} %, gapP50 {D(r, "GapP50Mm"):F2} mm");

        private static float D(SealNoseVariantRecord r, string key) => r.Descriptors.GetValueOrDefault(DescriptorPrefix + key, float.NaN);
        private static string Yn(bool b) => b ? "Y" : "N";
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
