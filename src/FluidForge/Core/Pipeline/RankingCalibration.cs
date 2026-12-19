using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FluidForge.Core
{
    /// <summary>Everything <see cref="RankingCalibration"/> needs to run the reference and the candidates.</summary>
    /// <param name="RunCandidate">Runs a design with the optimization settings: (parameters, mesh factor, tag).</param>
    /// <param name="RunReference">Runs a design with the fine reference preset: (parameters, multiplier on its mesh factor, tag).</param>
    /// <param name="ReferencePreset">Name of the reference preset (report only).</param>
    /// <param name="ReferenceFactor">Mesh factor of the reference preset (report only).</param>
    /// <param name="ReferenceFingerprint">Identifies reference settings, geometry and code for the result cache.</param>
    /// <param name="CandidateDuration">Duration of the last candidate run in seconds (replayed runs report the recorded one).</param>
    /// <param name="ReferenceDuration">Duration of the last reference run in seconds.</param>
    public sealed record RankingCalibrationSetup(
        Func<Dictionary<string, float>, float, string, ModelRecord> RunCandidate,
        Func<Dictionary<string, float>, float, string, ModelRecord> RunReference,
        string ReferencePreset,
        float ReferenceFactor,
        string ReferenceFingerprint,
        Func<double?>? CandidateDuration = null,
        Func<double?>? ReferenceDuration = null);

    /// <summary>
    /// Ranking calibration: finds the cheapest mesh of the optimization preset that still reproduces the differences between
    /// designs predicted by the fine reference preset (<c>*:StandardFine</c>).
    /// </summary>
    public static class RankingCalibration
    {
        public const string CriterionRanking = "Ranking";
        public const string CriterionAbsolute = "Absolute";
        public const string ProbesThreeVariants = "ThreeVariants";
        public const string ProbesBaseOnly = "BaseOnly";
        public const string ReferenceCacheJson = "reference_cache.json";

        /// <summary>Candidate factors: start, then coarser while accepted; finer only if the start is rejected.</summary>
        public const float StartFactor = 1.0f;
        public static readonly float[] CoarserFactors = { 1.41f, 2.0f, 2.83f };
        public static readonly float[] FinerFactors = { 0.71f, 0.5f };

        /// <summary>A coarser factor must reduce the cell count below this share of the previous level.</summary>
        public const float UnchangedCellRatio = 0.95f;

        /// <summary>Mesh factor multipliers of the extra runs that measure the mesh scatter.</summary>
        public static readonly float[] NoiseFactors = { 0.95f, 1.05f };

        /// <summary>Tags must not start with Cal/Fine/Recheck: those switch SU2 to the stricter control-run profile.</summary>
        public const string ReferenceTagPrefix = "Ref";
        public const string CandidateTagPrefix = "Rank";

        public static bool IsRanking(MeshCalibrationConfig config)
            => (config.Criterion ?? CriterionRanking).Trim().Equals(CriterionRanking, StringComparison.OrdinalIgnoreCase);

        public static (CalibrationDecision Decision, string ReportRelativePath) Run(
            ProjectContext context,
            SimulationContext simulationContext,
            RankingCalibrationSetup setup,
            IReadOnlyList<string> metrics,
            float yPlusLimit,
            long maxCells = 0)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(simulationContext);
            ArgumentNullException.ThrowIfNull(setup);
            MeshCalibrationConfig cal = context.Simulation.MeshCalibration;

            Console.WriteLine("\n==================================================");
            Console.WriteLine(" MESH CALIBRATION STARTED (ranking of designs)");
            Console.WriteLine($" Project:            {context.Name}");
            Console.WriteLine($" Reference:          {setup.ReferencePreset} (mesh factor {F2(setup.ReferenceFactor)})");
            Console.WriteLine($" Candidates:         {context.Simulation.Preset} with coarser meshes");
            Console.WriteLine($" Monitored metrics:  {string.Join(", ", metrics)}");
            Console.WriteLine($" Max. deviation:     {F1(cal.MaxAbsoluteDeviation * 100f)} % absolute, {F1(cal.MaxRankingDeviation * 100f)} % of the design differences");
            Console.WriteLine("==================================================");

            string calibrationDir = Path.Combine(simulationContext.WorkingDirectory, MeshCalibration.CalibrationDirectoryName);
            Directory.CreateDirectory(calibrationDir);

            (List<Dictionary<string, float>> designs, List<CalibrationProbeResult> reference, CalibrationStageData referenceStage) =
                RunReference(context, setup, metrics, cal, calibrationDir);

            double referenceSeconds = reference.Sum(r => r.DurationSeconds);
            var stages = new List<CalibrationStageData>();
            var verdicts = new Dictionary<int, RankingVerdict>();
            var seconds = new Dictionary<int, double>();
            int nextLevel = 1;

            bool TryCandidate(float factor)
            {
                int level = nextLevel++;
                Console.WriteLine($"\n{OutputConventions.CalibrationTag} Candidate {level}: mesh factor {F2(factor)} ...");
                var probes = new List<CalibrationProbeResult>();
                CalibrationStageData? stage = null;
                long oldLimit = simulationContext.CellLimit;
                simulationContext.CellLimit = maxCells;
                try
                {
                    for (int i = 0; i < designs.Count; i++)
                    {
                        ModelRecord record = setup.RunCandidate(
                            new Dictionary<string, float>(designs[i]), factor, $"{CandidateTagPrefix}{level}P{i}");
                        double duration = setup.CandidateDuration?.Invoke() ?? 0.0;
                        probes.Add(ToProbe(record, metrics, duration));
                        stage ??= MeshCalibration.BuildStageData(record, level, factor, duration, metrics.ToList(), yPlusLimit);

                        // A failed design already rejects the candidate: do not spend the remaining runs.
                        if (!probes[^1].Valid)
                        {
                            for (int rest = i + 1; rest < designs.Count; rest++)
                                probes.Add(probes[^1] with { FailReason = "skipped after a failed design", DurationSeconds = 0 });
                            break;
                        }
                    }
                }
                finally
                {
                    simulationContext.CellLimit = oldLimit;
                }

                RankingVerdict verdict = RankingCalibrationEvaluator.Evaluate(
                    reference, probes, metrics, cal.MaxAbsoluteDeviation, cal.MaxRankingDeviation, cal.AbsoluteTolerances);
                stages.Add(stage!);
                verdicts[level] = verdict;
                seconds[level] = probes.Sum(p => p.DurationSeconds);

                Console.WriteLine(
                    $"       -> {(verdict.Accepted ? "ACCEPTED" : "rejected")}, {MeshCalibration.FormatDuration(seconds[level])} for {designs.Count} design(s)"
                    + (float.IsFinite(verdict.MaxAbsoluteDeviation)
                        ? $", max. deviation {F1(verdict.MaxAbsoluteDeviation * 100f)} % absolute"
                          + (verdict.RankingChecked ? $", {F1(verdict.MaxRankingDeviation * 100f)} % of the design differences" : string.Empty)
                        : string.Empty));
                foreach (string reason in verdict.Reasons) Console.WriteLine($"          - {reason}");
                return verdict.Accepted;
            }

            if (TryCandidate(StartFactor))
            {
                // Contiguous: the first rejected coarser mesh ends the search (no coincidental match further down).
                foreach (float factor in CoarserFactors)
                {
                    int previousCells = stages[^1].MeshCells;
                    if (!TryCandidate(factor)) break;

                    // Mesh limits (e.g. at least five background cells per hydraulic diameter) can make the factor ineffective:
                    // the candidate is then the same mesh and must not be selected for its factor.
                    if (previousCells > 0 && stages[^1].MeshCells > UnchangedCellRatio * previousCells)
                    {
                        Console.WriteLine(
                            $"       -> Mesh does not get coarser any more ({stages[^1].MeshCells:N0} cells) - factor {F2(factor)} is discarded, search ends.");
                        int level = stages[^1].LevelIndex;
                        verdicts[level] = verdicts[level] with
                        {
                            Accepted = false,
                            Reasons = new[] { "mesh does not get coarser with this factor" }
                        };
                        break;
                    }
                }
            }
            else
            {
                foreach (float factor in FinerFactors)
                {
                    bool accepted = TryCandidate(factor);
                    if (accepted) break;
                    if (referenceSeconds > 0 && seconds[nextLevel - 1] >= referenceSeconds)
                    {
                        Console.WriteLine("       -> Candidate is already as expensive as the reference - stopping.");
                        break;
                    }
                }
            }

            if (designs.Count >= 2 && verdicts.Count > 0 && verdicts.Values.All(v => !v.RankingChecked && float.IsFinite(v.MaxAbsoluteDeviation)))
            {
                SimulationLog.Warning(
                    "The reference scatters as much as the probe designs differ - the ranking cannot be judged; only the plausibility limit was applied.");
            }

            CalibrationDecision decision = Decide(stages, verdicts, seconds, referenceStage, referenceSeconds, metrics, cal, designs.Count);
            if (decision.SelectedStage != null && cal.MeshNoiseRuns > 0)
                decision = decision with { SummaryMessage = decision.SummaryMessage + DescribeCandidateScatter(setup, decision.SelectedStage, designs[0], metrics) };

            string relative = SaveReports(context, simulationContext, setup, decision, designs, reference, verdicts, seconds, metrics, cal);
            MeshCalibration.PrintSummary(decision);
            return (decision, relative);
        }

        // ------------------------------------------------------------------
        // Reference (with cache)
        // ------------------------------------------------------------------

        private static (List<Dictionary<string, float>>, List<CalibrationProbeResult>, CalibrationStageData) RunReference(
            ProjectContext context,
            RankingCalibrationSetup setup,
            IReadOnlyList<string> metrics,
            MeshCalibrationConfig cal,
            string calibrationDir)
        {
            bool threeVariants = !(cal.Probes ?? ProbesThreeVariants).Trim().Equals(ProbesBaseOnly, StringComparison.OrdinalIgnoreCase);
            string cachePath = Path.Combine(calibrationDir, ReferenceCacheJson);
            string cacheKey = setup.ReferenceFingerprint + "|" + (threeVariants ? ProbesThreeVariants : ProbesBaseOnly)
                + "|" + string.Join(",", metrics) + "|noise" + cal.MeshNoiseRuns.ToString(CultureInfo.InvariantCulture);

            if (TryReadCache(cachePath, cacheKey, out var cachedDesigns, out var cachedResults, out var cachedStage))
            {
                Console.WriteLine($"{OutputConventions.CalibrationTag} Reference results reused from {ReferenceCacheJson} (same settings, geometry and code).");
                return (cachedDesigns, cachedResults, cachedStage);
            }

            var baseDesign = new Dictionary<string, float>(context.Project.BaseParameters);
            Console.WriteLine($"\n{OutputConventions.CalibrationTag} Reference run: base design ...");
            ModelRecord baseRecord = setup.RunReference(new Dictionary<string, float>(baseDesign), 1f, $"{ReferenceTagPrefix}P0");
            double baseSeconds = setup.ReferenceDuration?.Invoke() ?? 0.0;
            CalibrationProbeResult baseResult = ToProbe(baseRecord, metrics, baseSeconds);
            if (!baseResult.Valid)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.CalibrationTag} Reference run ({setup.ReferencePreset}) failed for the base design: {baseResult.FailReason}. "
                    + "Calibration needs a valid reference; fix the case or set MeshCalibration.Mode = \"Manual\".");
            }
            if (baseResult.Regime == WallRegime.Buffer)
            {
                SimulationLog.Warning(
                    $"Reference runs in the buffer layer (median y+ {F1(baseResult.YPlusMedian)}); wall friction is least accurate there. "
                    + "Comparability between designs is still checked.");
            }

            CalibrationStageData stage = MeshCalibration.BuildStageData(
                baseRecord, 0, setup.ReferenceFactor, baseSeconds, metrics.ToList(), float.PositiveInfinity);

            var designs = new List<Dictionary<string, float>> { baseDesign };
            baseResult = AddMeshScatter(setup, baseDesign, baseResult, metrics, cal, $"{ReferenceTagPrefix}P0");
            var results = new List<CalibrationProbeResult> { baseResult };
            if (threeVariants)
            {
                // Try the full move first; a design that cannot be built or solved is replaced by a smaller move.
                var probes = CalibrationProbeDesigns.Build(baseDesign, context.Project.ParameterBounds);
                if (probes.Count < 2)
                    SimulationLog.Warning("No parameter can be varied (ParameterBounds) - ranking is not checked, base design only.");

                for (int i = 1; i < probes.Count; i++)
                {
                    foreach (float step in new[] { CalibrationProbeDesigns.DefaultStep, 0.5f * CalibrationProbeDesigns.DefaultStep })
                    {
                        Dictionary<string, float> design = CalibrationProbeDesigns.Build(baseDesign, context.Project.ParameterBounds, step)[i];
                        Console.WriteLine($"\n{OutputConventions.CalibrationTag} Reference run: probe {i} ({F1(step * 100f)} % towards the bounds) ...");
                        string tag = $"{ReferenceTagPrefix}P{i}S{(int)MathF.Round(step * 100f)}";
                        ModelRecord record = setup.RunReference(new Dictionary<string, float>(design), 1f, tag);
                        CalibrationProbeResult result = ToProbe(record, metrics, setup.ReferenceDuration?.Invoke() ?? 0.0);
                        if (!result.Valid)
                        {
                            SimulationLog.Warning($"Probe {i} failed on the reference ({result.FailReason}).");
                            continue;
                        }
                        designs.Add(design);
                        results.Add(AddMeshScatter(setup, design, result, metrics, cal, tag));
                        break;
                    }
                }
                if (probes.Count >= 2 && designs.Count < 2)
                    SimulationLog.Warning("No probe design could be evaluated - ranking is not checked, base design only.");
            }

            WriteCache(cachePath, cacheKey, designs, results, stage);
            return (designs, results, stage);
        }

        /// <summary>
        /// Repeats a reference run on slightly different meshes and adds the scatter to the uncertainty of the design
        /// (relative standard deviation, combined with the iterative uncertainty). The value itself stays the nominal run.
        /// </summary>
        private static CalibrationProbeResult AddMeshScatter(
            RankingCalibrationSetup setup,
            Dictionary<string, float> design,
            CalibrationProbeResult nominal,
            IReadOnlyList<string> metrics,
            MeshCalibrationConfig cal,
            string tag)
        {
            var runs = new List<IReadOnlyDictionary<string, float>> { nominal.Values };
            for (int k = 0; k < Math.Min(cal.MeshNoiseRuns, NoiseFactors.Length); k++)
            {
                ModelRecord record = setup.RunReference(new Dictionary<string, float>(design), NoiseFactors[k], $"{tag}N{k + 1}");
                CalibrationProbeResult repeat = ToProbe(record, metrics, 0.0);
                if (repeat.Valid && repeat.MeshCells == nominal.MeshCells && nominal.MeshCells > 0)
                    SimulationLog.Warning("Mesh scatter not measured: the mesh does not change with the factor.");
                else if (repeat.Valid) runs.Add(repeat.Values);
                else SimulationLog.Warning($"Mesh scatter run failed ({repeat.FailReason}) - scatter of this design is not measured.");
            }
            if (runs.Count < 2) return nominal;

            var uncertainty = new Dictionary<string, float>(nominal.Uncertainty);
            var parts = new List<string>();
            foreach (string metric in nominal.Values.Keys)
            {
                var values = runs.Where(r => r.TryGetValue(metric, out float v) && float.IsFinite(v)).Select(r => (double)r[metric]).ToList();
                if (values.Count < 2 || Math.Abs(nominal.Values[metric]) < 1e-12f) continue;
                double mean = values.Average();
                double std = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
                float relative = (float)(std / Math.Abs(nominal.Values[metric]));
                nominal.Uncertainty.TryGetValue(metric, out float iterative);
                uncertainty[metric] = MathF.Sqrt(iterative * iterative + relative * relative);
                if (metric != RankingCalibrationEvaluator.FitnessMetric) parts.Add($"{metric} +-{F1(relative * 100f)} %");
            }
            if (parts.Count > 0) Console.WriteLine($"       -> Mesh scatter of the reference: {string.Join(", ", parts)}");
            return nominal with { Uncertainty = uncertainty };
        }

        private sealed class ReferenceCacheDto
        {
            public string Key { get; set; } = string.Empty;
            public List<Dictionary<string, float>> Designs { get; set; } = new();
            public List<ProbeDto> Results { get; set; } = new();
            public float StageFactor { get; set; }
            public int StageCells { get; set; }
            public double StageSeconds { get; set; }
            public float StageYPlusP95 { get; set; }
        }

        private sealed class ProbeDto
        {
            public Dictionary<string, float> Values { get; set; } = new();
            public Dictionary<string, float> Uncertainty { get; set; } = new();
            public float YPlusMedian { get; set; }
            public int MeshCells { get; set; }
            public double DurationSeconds { get; set; }
        }

        private static readonly JsonSerializerOptions CacheOptions = new()
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private static void WriteCache(
            string path, string key, List<Dictionary<string, float>> designs, List<CalibrationProbeResult> results, CalibrationStageData stage)
        {
            var dto = new ReferenceCacheDto
            {
                Key = key,
                Designs = designs,
                Results = results.Select(r => new ProbeDto
                {
                    Values = new Dictionary<string, float>(r.Values),
                    Uncertainty = new Dictionary<string, float>(r.Uncertainty),
                    YPlusMedian = r.YPlusMedian,
                    MeshCells = r.MeshCells,
                    DurationSeconds = r.DurationSeconds
                }).ToList(),
                StageFactor = stage.Factor,
                StageCells = stage.MeshCells,
                StageSeconds = stage.DurationSeconds,
                StageYPlusP95 = stage.YPlusP95
            };
            File.WriteAllText(path, JsonSerializer.Serialize(dto, CacheOptions), Encoding.UTF8);
        }

        private static bool TryReadCache(
            string path,
            string key,
            out List<Dictionary<string, float>> designs,
            out List<CalibrationProbeResult> results,
            out CalibrationStageData stage)
        {
            designs = new();
            results = new();
            stage = null!;
            if (!File.Exists(path)) return false;

            try
            {
                ReferenceCacheDto? dto = JsonSerializer.Deserialize<ReferenceCacheDto>(File.ReadAllText(path), CacheOptions);
                if (dto == null || dto.Key != key || dto.Designs.Count == 0 || dto.Designs.Count != dto.Results.Count) return false;

                designs = dto.Designs;
                results = dto.Results.Select(p => new CalibrationProbeResult(
                    true, null, p.Values, p.Uncertainty, RankingCalibrationEvaluator.ClassifyRegime(p.YPlusMedian),
                    p.YPlusMedian, p.MeshCells, p.DurationSeconds)).ToList();
                stage = new CalibrationStageData(
                    0, dto.StageFactor, dto.StageCells, dto.StageSeconds,
                    results[0].Values.Where(v => v.Key != RankingCalibrationEvaluator.FitnessMetric).ToDictionary(v => v.Key, v => v.Value),
                    results[0].Values.TryGetValue(RankingCalibrationEvaluator.FitnessMetric, out float fitness) ? fitness : 0f,
                    true, dto.StageYPlusP95, true);
                return true;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                SimulationLog.Warning($"Unreadable reference cache ignored ({ex.Message}).");
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Evaluation helpers
        // ------------------------------------------------------------------

        internal static CalibrationProbeResult ToProbe(ModelRecord record, IReadOnlyList<string> metrics, double seconds)
        {
            CalibrationStageData stage = MeshCalibration.BuildStageData(record, 0, 1f, seconds, metrics.ToList(), float.PositiveInfinity);
            var values = new Dictionary<string, float>(stage.Metrics);
            if (float.IsFinite(record.Fitness)) values[RankingCalibrationEvaluator.FitnessMetric] = record.Fitness;

            float yPlus = record.PassiveParameters.TryGetValue("YPlus_Median", out float su2) ? su2
                : record.PassiveParameters.TryGetValue("YPlus_Med", out float openFoam) ? openFoam
                : 0f;

            string? fail = null;
            if (stage.CellLimitExceeded) fail = "cell limit exceeded";
            else if (record.FailedStage != EvaluationFailureStage.None) fail = $"{record.FailedStage} failure";
            else if (record.SimulationFailed) fail = "simulation failed";
            else if (!stage.Converged) fail = "not converged";
            else if (metrics.Any(m => !stage.Metrics.TryGetValue(m, out float v) || !float.IsFinite(v))) fail = "metric missing";

            return new CalibrationProbeResult(
                fail == null, fail, values,
                stage.Uncertainty ?? new Dictionary<string, float>(),
                RankingCalibrationEvaluator.ClassifyRegime(yPlus), yPlus, stage.MeshCells, seconds);
        }

        /// <summary>One extra run of the selected mesh (5 % different): what the optimizer cannot resolve on it.</summary>
        private static string DescribeCandidateScatter(
            RankingCalibrationSetup setup, CalibrationStageData selected, Dictionary<string, float> design, IReadOnlyList<string> metrics)
        {
            Console.WriteLine($"\n{OutputConventions.CalibrationTag} Mesh scatter of the selected mesh ...");
            ModelRecord record = setup.RunCandidate(
                new Dictionary<string, float>(design), selected.Factor * NoiseFactors[0], $"{CandidateTagPrefix}{selected.LevelIndex}N1");
            CalibrationProbeResult repeat = ToProbe(record, metrics, 0.0);
            if (!repeat.Valid) return $" Mesh scatter run failed ({repeat.FailReason}).";
            if (repeat.MeshCells == selected.MeshCells && selected.MeshCells > 0)
                return " Mesh scatter not measured: the mesh does not change with the factor.";

            var parts = metrics
                .Where(m => selected.Metrics.TryGetValue(m, out float v) && MathF.Abs(v) > 1e-12f && repeat.Values.ContainsKey(m))
                .Select(m => $"{m} {F1(100f * MetricTolerance.Relative(repeat.Values[m], selected.Metrics[m]))} %")
                .ToList();
            return parts.Count == 0
                ? string.Empty
                : $" Change by a 5 % different mesh: {string.Join(", ", parts)} - smaller differences between designs are not resolved on this mesh.";
        }

        private static CalibrationDecision Decide(
            List<CalibrationStageData> stages,
            Dictionary<int, RankingVerdict> verdicts,
            Dictionary<int, double> seconds,
            CalibrationStageData referenceStage,
            double referenceSeconds,
            IReadOnlyList<string> metrics,
            MeshCalibrationConfig cal,
            int designCount)
        {
            var all = new List<CalibrationStageData> { referenceStage };
            all.AddRange(stages);
            (var relative, var normalized) = CalibrationEvaluator.ComputeDeviations(
                all, referenceStage, metrics, cal.MaxAbsoluteDeviation, cal.AbsoluteTolerances);

            CalibrationStageData? best = stages
                .Where(s => verdicts[s.LevelIndex].Accepted)
                .OrderBy(s => seconds[s.LevelIndex] > 0 ? seconds[s.LevelIndex] : double.MaxValue)
                .ThenByDescending(s => s.Factor)
                .FirstOrDefault();

            string scope = designCount >= 2 ? $"ranking of {designCount} designs" : "base design only, ranking not checked";
            if (best != null)
            {
                RankingVerdict v = verdicts[best.LevelIndex];
                string saving = referenceSeconds > 0 && seconds[best.LevelIndex] > 0
                    ? $" About {F1((float)(referenceSeconds / seconds[best.LevelIndex]))}x faster than the reference ({MeshCalibration.FormatDuration(seconds[best.LevelIndex] / designCount)} instead of {MeshCalibration.FormatDuration(referenceSeconds / designCount)} per variant)."
                    : string.Empty;
                string message =
                    $"Mesh factor {F2(best.Factor)} reproduces the reference ({scope}): max. {F1(v.MaxAbsoluteDeviation * 100f)} % absolute (allowed {F1(cal.MaxAbsoluteDeviation * 100f)} %)"
                    + (v.RankingChecked ? $", {F1(v.MaxRankingDeviation * 100f)} % of the design differences (allowed {F1(cal.MaxRankingDeviation * 100f)} %)" : string.Empty)
                    + "." + saving;
                return new CalibrationDecision(true, best, referenceStage, all, relative, null, message, normalized);
            }

            CalibrationStageData? fallback = stages
                .Where(s => s.Converged && s.MeshCells > 0)
                .OrderBy(s => s.Factor)
                .FirstOrDefault();
            string failure =
                $"No candidate reproduces the reference ({scope}). "
                + $"Limits: {F1(cal.MaxAbsoluteDeviation * 100f)} % absolute, {F1(cal.MaxRankingDeviation * 100f)} % of the design differences "
                + "(MeshCalibration.MaxAbsoluteDeviation / MaxRankingDeviation).";
            return new CalibrationDecision(false, null, referenceStage, all, relative, null, failure, normalized, fallback);
        }

        private static string SaveReports(
            ProjectContext context,
            SimulationContext simulationContext,
            RankingCalibrationSetup setup,
            CalibrationDecision decision,
            List<Dictionary<string, float>> designs,
            List<CalibrationProbeResult> reference,
            Dictionary<int, RankingVerdict> verdicts,
            Dictionary<int, double> seconds,
            IReadOnlyList<string> metrics,
            MeshCalibrationConfig cal)
        {
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string subdir = Path.Combine(MeshCalibration.CalibrationDirectoryName, timestamp);
            string fullDir = Path.Combine(simulationContext.WorkingDirectory, subdir);
            Directory.CreateDirectory(fullDir);

            MeshCalibrationReporter.SaveReports(
                fullDir, simulationContext.WorkingDirectory, decision, metrics.ToList(), timestamp,
                MeshCalibration.ComputeFingerprint(context), cal.MaxAbsoluteDeviation);

            var root = new JsonObject
            {
                ["Timestamp"] = timestamp,
                ["Criterion"] = CriterionRanking,
                ["ReferencePreset"] = setup.ReferencePreset,
                ["ReferenceFactor"] = setup.ReferenceFactor,
                ["MaxAbsoluteDeviation"] = cal.MaxAbsoluteDeviation,
                ["MaxRankingDeviation"] = cal.MaxRankingDeviation,
                ["Success"] = decision.Success,
                ["SelectedFactor"] = decision.SelectedStage?.Factor,
                ["Summary"] = decision.SummaryMessage
            };
            var designArray = new JsonArray();
            for (int i = 0; i < designs.Count; i++)
            {
                var o = new JsonObject { ["Name"] = RankingCalibrationEvaluator.ProbeName(i) };
                foreach (var p in designs[i]) o[p.Key] = p.Value;
                var v = new JsonObject();
                foreach (var m in reference[i].Values) v[m.Key] = float.IsFinite(m.Value) ? m.Value : null;
                o["Reference"] = v;
                var u = new JsonObject();
                foreach (var m in reference[i].Uncertainty) u[m.Key] = float.IsFinite(m.Value) ? m.Value : null;
                o["ReferenceUncertainty"] = u;
                o["ReferenceSeconds"] = reference[i].DurationSeconds;
                designArray.Add(o);
            }
            root["Designs"] = designArray;
            var candidates = new JsonArray();
            foreach (var entry in verdicts.OrderBy(e => e.Key))
            {
                candidates.Add(new JsonObject
                {
                    ["LevelIndex"] = entry.Key,
                    ["Accepted"] = entry.Value.Accepted,
                    ["Seconds"] = seconds[entry.Key],
                    ["MaxAbsoluteDeviation"] = float.IsFinite(entry.Value.MaxAbsoluteDeviation) ? entry.Value.MaxAbsoluteDeviation : null,
                    ["MaxRankingDeviation"] = float.IsFinite(entry.Value.MaxRankingDeviation) ? entry.Value.MaxRankingDeviation : null,
                    ["RankingChecked"] = entry.Value.RankingChecked,
                    ["Reasons"] = new JsonArray(entry.Value.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray())
                });
            }
            root["Candidates"] = candidates;
            File.WriteAllText(
                Path.Combine(fullDir, "ranking.json"), root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

            return subdir.Replace('\\', '/');
        }

        private static string F1(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string F2(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
