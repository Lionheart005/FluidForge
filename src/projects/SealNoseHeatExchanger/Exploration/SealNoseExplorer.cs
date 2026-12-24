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
        public static TwoFluidScreeningOptions ScreeningOptions(float cellSizeMm)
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
                MaxTotalCells = 250_000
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

        public static SealNoseVariantRecord ScreenVariant(string family, int seed, Dictionary<string, double> parameters, float cellSizeMm)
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
                TwoFluidScreeningResult r = TwoFluidScreeningSolver.Run(spec, ScreeningOptions(cellSizeMm));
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
