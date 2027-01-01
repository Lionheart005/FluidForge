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
    /// <summary>
    /// Phase 6 (6A.2): machine-readable run diagnostics (<c>diagnose.json</c>). Written at the end of every iteration
    /// and run, and on demand via <c>--diagnose &lt;Project&gt;</c>. Serves the Control Room's diagnostic cards and the
    /// "Copy Refinement / Debug Prompt" for external agents.
    ///
    /// <para>
    /// Deterministic summary of stored data only — it computes nothing physical and never changes a record:
    /// failure breakdown by <see cref="EvaluationFailureStage"/> and reason, tightest constraints, parameters pinned at
    /// their bounds, ARD relevance (dead parameters) from <c>analysis/Bayes_History.csv</c>, champion, Pareto summary and
    /// hypervolume delta from <c>pareto_front.json</c>, and a per-iteration progress table.
    /// </para>
    /// </summary>
    public static class DiagnoseWriter
    {
        public const string FileName = "diagnose.json";

        /// <summary>Relative distance to a bound (fraction of the range) that counts as "pinned at the bound".</summary>
        public const double BoundaryFraction = 0.02;

        /// <summary>ARD relevance below which a parameter is reported as (almost) dead.</summary>
        public const double DeadRelevance = 0.05;

        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        /// <summary>Input of <see cref="Build"/>.</summary>
        public sealed class DiagnoseInput
        {
            public string Project { get; init; } = "";
            public string Source { get; init; } = "live";
            public string WorkingDirectory { get; init; } = "";
            public IReadOnlyList<ModelRecord> Records { get; init; } = Array.Empty<ModelRecord>();
            public IReadOnlyDictionary<string, (float Min, float Max)> ParameterBounds { get; init; } = new Dictionary<string, (float Min, float Max)>();

            /// <summary>Optional per-record result grade (same order as <see cref="Records"/>).</summary>
            public IReadOnlyList<string?>? ResultGrades { get; init; }

            /// <summary>Optional per-record specification version (same order as <see cref="Records"/>).</summary>
            public IReadOnlyList<string?>? SpecVersions { get; init; }

            /// <summary>
            /// The specification version the run currently uses. Only records of this version can be the champion
            /// (SI-6: champion status is valid only under the current specification). Null: the latest version found in
            /// <see cref="SpecVersions"/>; no versions at all (runs before Phase 6): every record competes.
            /// </summary>
            public string? CurrentSpecVersion { get; init; }

            /// <summary>Optional extra JSON (e.g. the 6A.5 outcome) merged in under <c>Outcome</c>.</summary>
            public JsonObject? Outcome { get; init; }

            /// <summary>WP 7.5.5: resource guard that stopped the run (<c>WallTimeLimitExceeded</c>, ...), or <c>null</c>.</summary>
            public string? StopReason { get; init; }

            /// <summary>WP 7.5.5: detail of <see cref="StopReason"/>.</summary>
            public string? StopMessage { get; init; }

            /// <summary>WP 7.5.5: cumulative wall time of the run in seconds at the stop.</summary>
            public double? ElapsedWallTimeSeconds { get; init; }
        }

        /// <summary>Writes <c>diagnose.json</c> for a live run; never throws on I/O problems.</summary>
        public static string? TryWrite(SimulationContext context, JsonObject? outcome = null, string? currentSpecVersion = null)
            => TryWrite(context, outcome, currentSpecVersion, stop: null, elapsedWallTimeSeconds: null);

        /// <summary>
        /// WP 7.5.5: writes <c>diagnose.json</c> including the resource guard stop (<c>StopReason</c> / <c>StopMessage</c>).
        /// Never throws on I/O problems.
        /// </summary>
        public static string? TryWrite(
            SimulationContext context, JsonObject? outcome, string? currentSpecVersion, ResourceLimitException? stop, double? elapsedWallTimeSeconds)
        {
            try
            {
                var input = new DiagnoseInput
                {
                    Project = context.Project.ProjectName ?? "",
                    Source = "live",
                    WorkingDirectory = context.WorkingDirectory,
                    Records = context.History,
                    ParameterBounds = context.Project.ParameterBounds,
                    ResultGrades = context.History.Select(r =>
                        (string?)ResultGrading.ForResult(context.ConfigResultGrade, r.PassiveParameters, !r.SimulationFailed, r.Feasible, r.FidelityLevel).Grade).ToList(),
                    SpecVersions = context.History.Select(r => r.SpecVersion).ToList(),
                    CurrentSpecVersion = currentSpecVersion,
                    Outcome = outcome,
                    StopReason = stop?.StopReason,
                    StopMessage = stop?.Message,
                    ElapsedWallTimeSeconds = stop != null ? elapsedWallTimeSeconds : null
                };
                return Write(context.WorkingDirectory, input);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                SimulationLog.Warning($"Could not write {FileName}: {ex.Message}");
                return null;
            }
        }

        public static string Write(string workingDirectory, DiagnoseInput input)
        {
            Directory.CreateDirectory(workingDirectory);
            string path = Path.Combine(workingDirectory, FileName);
            File.WriteAllText(path, Build(input).ToJsonString(Options), new UTF8Encoding(false)); // no BOM: plain JSON for every reader
            return path;
        }

        public static JsonObject Build(DiagnoseInput input)
        {
            IReadOnlyList<ModelRecord> records = input.Records;
            CultureInfo inv = CultureInfo.InvariantCulture;

            int total = records.Count;
            int failed = records.Count(r => r.SimulationFailed);
            int disqualified = records.Count(r => r.Disqualified);
            int valid = records.Count(IsValid);
            int infeasible = records.Count(r => !r.SimulationFailed && !r.Feasible);

            var stages = new JsonObject();
            foreach (EvaluationFailureStage stage in Enum.GetValues<EvaluationFailureStage>())
            {
                if (stage == EvaluationFailureStage.None) continue;
                stages[stage.ToString()] = records.Count(r => r.FailedStage == stage);
            }

            var reasons = new JsonObject();
            foreach (var g in records.Where(r => !string.IsNullOrWhiteSpace(r.FailureReason))
                                     .GroupBy(r => r.FailureReason.Trim()).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
                reasons[g.Key] = g.Count();

            // SI-6: the champion is chosen among the records of the current specification version only; the best valid
            // record of an earlier version is reported separately and is not a champion until re-evaluated.
            string? currentSpec = input.CurrentSpecVersion ?? LatestSpecVersion(input.SpecVersions);
            string? SpecOf(int i) => input.SpecVersions != null && i < input.SpecVersions.Count ? input.SpecVersions[i] : null;
            List<int> currentIdx = Enumerable.Range(0, records.Count).Where(i => currentSpec == null || SpecOf(i) == currentSpec).ToList();
            ModelRecord? champion = WorkflowController.SelectBestRecord(currentIdx.Select(i => records[i]));
            int championIndex = champion == null ? -1 : IndexOf(records, champion);
            ModelRecord? former = currentSpec == null ? null
                : WorkflowController.SelectBestRecord(Enumerable.Range(0, records.Count)
                    .Where(i => SpecOf(i) != currentSpec && IsValid(records[i]) && !Specification.OutcomeClassifier.IsBaseline(records[i])).Select(i => records[i]));
            int formerIndex = former == null ? -1 : IndexOf(records, former);
            JsonObject? formerJson = null;
            if (former != null)
            {
                formerJson = BuildChampion(former, formerIndex < (input.ResultGrades?.Count ?? 0) ? input.ResultGrades![formerIndex] : null, SpecOf(formerIndex));
                formerJson["NotReEvaluatedUnder"] = currentSpec;
                formerJson["Note"] = $"Best valid variant of {SpecOf(formerIndex) ?? "an earlier specification"}; not a champion under {currentSpec} until it is re-evaluated with the current specification.";
            }

            var result = new JsonObject
            {
                ["SchemaVersion"] = 1,
                ["Project"] = input.Project,
                ["GeneratedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", inv),
                ["Source"] = input.Source,
                ["Counts"] = new JsonObject
                {
                    ["Total"] = total,
                    ["Valid"] = valid,
                    ["ValidPct"] = Pct(valid, total),
                    ["Infeasible"] = infeasible,
                    ["Failed"] = failed,
                    ["FailedPct"] = Pct(failed, total),
                    ["Disqualified"] = disqualified,
                    ["PreConstraintRejected"] = records.Count(r => r.FailedStage == EvaluationFailureStage.PreConstraint),
                    ["MeshingFailed"] = records.Count(r => r.FailedStage == EvaluationFailureStage.Mesh),
                    ["GateAborted"] = records.Count(r => r.FailedStage == EvaluationFailureStage.StageGate),
                    ["SolverFailed"] = records.Count(r => r.FailedStage == EvaluationFailureStage.Solver)
                },
                ["FailureStages"] = stages,
                ["FailureReasons"] = reasons,
                ["Constraints"] = BuildConstraints(records, champion),
                ["BoundaryHits"] = BuildBoundaryHits(records, champion, input.ParameterBounds),
                ["ParameterImportance"] = BuildImportance(input.WorkingDirectory),
                ["CurrentSpecVersion"] = currentSpec,
                ["Champion"] = champion == null ? null : BuildChampion(champion,
                    championIndex >= 0 && input.ResultGrades != null && championIndex < input.ResultGrades.Count ? input.ResultGrades[championIndex] : null,
                    championIndex >= 0 && input.SpecVersions != null && championIndex < input.SpecVersions.Count ? input.SpecVersions[championIndex] : null),
                ["FormerChampion"] = formerJson,
                ["Pareto"] = BuildPareto(input.WorkingDirectory),
                ["Iterations"] = BuildIterations(records),
                ["SpecVersions"] = BuildSpecVersionCounts(input.SpecVersions),
                ["Outcome"] = input.Outcome?.DeepClone()
            };

            // WP 7.5.5: only present when a resource guard stopped the run, so existing files stay byte-identical.
            if (!string.IsNullOrWhiteSpace(input.StopReason))
            {
                result["StopReason"] = input.StopReason;
                result["StopMessage"] = input.StopMessage;
                if (input.ElapsedWallTimeSeconds is double elapsed && double.IsFinite(elapsed))
                    result["ElapsedWallTimeSeconds"] = Math.Round(elapsed, 1);
            }
            return result;
        }

        /// <summary>Latest <c>vN</c> among the stamped versions (by number), or null when none is stamped.</summary>
        public static string? LatestSpecVersion(IReadOnlyList<string?>? versions)
        {
            if (versions == null) return null;
            string? best = null;
            int bestN = -1;
            foreach (string? v in versions)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                int n = v.Length > 1 && (v[0] == 'v' || v[0] == 'V') && int.TryParse(v.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
                if (n > bestN || best == null) { best = v; bestN = n; }
            }
            return best;
        }

        /// <summary>Valid = solver chain succeeded, not disqualified and all constraints satisfied.</summary>
        public static bool IsValid(ModelRecord r) => !r.SimulationFailed && !r.Disqualified && r.Feasible;

        private static double Pct(int part, int total) => total == 0 ? 0.0 : Math.Round(100.0 * part / total, 1);

        private static int IndexOf(IReadOnlyList<ModelRecord> records, ModelRecord target)
        {
            for (int i = 0; i < records.Count; i++)
                if (ReferenceEquals(records[i], target)) return i;
            return -1;
        }

        private static JsonArray BuildConstraints(IReadOnlyList<ModelRecord> records, ModelRecord? champion)
        {
            var rows = new List<(string Name, int Evaluated, int Violated, double MinMargin, double Median, double? Champion, bool Gate)>();
            foreach (var g in records.SelectMany(r => r.Constraints).Where(c => float.IsFinite(c.Margin)).GroupBy(c => c.Name, StringComparer.Ordinal))
            {
                var margins = g.Select(c => (double)c.Margin).OrderBy(m => m).ToList();
                double median = margins.Count % 2 == 1
                    ? margins[margins.Count / 2]
                    : 0.5 * (margins[margins.Count / 2 - 1] + margins[margins.Count / 2]);
                ConstraintEvaluation? cc = champion?.Constraints.FirstOrDefault(c => c.Name == g.Key);
                rows.Add((g.Key, margins.Count, g.Count(c => !c.IsSatisfied), margins[0], median,
                    cc != null && float.IsFinite(cc.Margin) ? cc.Margin : null, g.Any(c => c.IsGate)));
            }

            var array = new JsonArray();
            foreach (var r in rows.OrderByDescending(r => r.Violated).ThenBy(r => r.Champion ?? r.MinMargin).ThenBy(r => r.Name, StringComparer.Ordinal))
            {
                array.Add(new JsonObject
                {
                    ["Name"] = r.Name,
                    ["Evaluated"] = r.Evaluated,
                    ["Violated"] = r.Violated,
                    ["MinMargin"] = Round(r.MinMargin),
                    ["MedianMargin"] = Round(r.Median),
                    ["ChampionMargin"] = r.Champion.HasValue ? Round(r.Champion.Value) : null,
                    ["IsGate"] = r.Gate
                });
            }
            return array;
        }

        private static JsonArray BuildBoundaryHits(
            IReadOnlyList<ModelRecord> records, ModelRecord? champion, IReadOnlyDictionary<string, (float Min, float Max)> bounds)
        {
            var array = new JsonArray();
            List<ModelRecord> validRecords = records.Where(IsValid).OrderByDescending(r => r.Fitness).ToList();
            List<ModelRecord> top = validRecords.Take(Math.Max(1, (int)Math.Ceiling(validRecords.Count * 0.2))).ToList();

            foreach (var (name, (min, max)) in bounds.OrderBy(b => b.Key, StringComparer.Ordinal))
            {
                double range = max - min;
                if (!(range > 0)) continue;
                string? side = null;
                double? champValue = null;
                if (champion != null && champion.ActiveParameters.TryGetValue(name, out float cv))
                {
                    champValue = cv;
                    side = Side(cv, min, max, range);
                }
                int topAtBound = top.Count(r => r.ActiveParameters.TryGetValue(name, out float v) && Side(v, min, max, range) != null);
                if (side == null && topAtBound == 0) continue;
                array.Add(new JsonObject
                {
                    ["Parameter"] = name,
                    ["Min"] = min,
                    ["Max"] = max,
                    ["ChampionValue"] = champValue,
                    ["ChampionSide"] = side,
                    ["TopVariantsAtBound"] = topAtBound,
                    ["TopVariants"] = top.Count
                });
            }
            return array;
        }

        private static string? Side(double v, double min, double max, double range)
        {
            if (v - min <= BoundaryFraction * range) return "Min";
            if (max - v <= BoundaryFraction * range) return "Max";
            return null;
        }

        /// <summary>Last row of <c>analysis/Bayes_History.csv</c>: <c>Relevance_&lt;Parameter&gt;</c> columns.</summary>
        private static JsonObject BuildImportance(string workingDirectory)
        {
            var result = new JsonObject { ["Source"] = null, ["Parameters"] = new JsonArray(), ["DeadParameters"] = new JsonArray() };
            if (string.IsNullOrWhiteSpace(workingDirectory)) return result;
            string path = Path.Combine(workingDirectory, OutputConventions.AnalysisDirectory, OutputConventions.BayesHistoryCsvFileName);
            if (!File.Exists(path)) return result;

            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                if (lines.Length < 2) return result;
                string[] header = lines[0].TrimStart('﻿').Split(';');
                string[] last = lines[^1].Split(';');
                var parameters = new JsonArray();
                var dead = new JsonArray();
                for (int i = 0; i < header.Length && i < last.Length; i++)
                {
                    if (!header[i].StartsWith("Relevance_", StringComparison.Ordinal)) continue;
                    if (!double.TryParse(last[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double rel)) continue;
                    string name = header[i].Substring("Relevance_".Length);
                    parameters.Add(new JsonObject { ["Parameter"] = name, ["Relevance"] = Round(rel) });
                    if (rel < DeadRelevance) dead.Add(name);
                }
                result["Source"] = $"{OutputConventions.AnalysisDirectory}/{OutputConventions.BayesHistoryCsvFileName}";
                result["Parameters"] = parameters;
                result["DeadParameters"] = dead;
            }
            catch (IOException) { /* best effort */ }
            return result;
        }

        private static JsonObject BuildChampion(ModelRecord champion, string? grade, string? spec)
        {
            var objectives = new JsonObject();
            foreach (ObjectiveValue o in champion.Objectives)
                objectives[o.Name] = float.IsFinite(o.Value) ? Round(o.Value) : null;
            var parameters = new JsonObject();
            foreach (var kv in champion.ActiveParameters.OrderBy(k => k.Key, StringComparer.Ordinal))
                parameters[kv.Key] = float.IsFinite(kv.Value) ? Round(kv.Value) : null;

            return new JsonObject
            {
                ["Id"] = $"Gen{champion.Iteration}_Var{champion.Variant}",
                ["Iteration"] = champion.Iteration,
                ["Variant"] = champion.Variant,
                ["Fitness"] = float.IsFinite(champion.Fitness) ? Round(champion.Fitness) : null,
                ["Valid"] = IsValid(champion),
                ["FidelityLevel"] = champion.FidelityLevel,
                ["ResultGrade"] = grade,
                ["SpecVersion"] = spec,
                ["Objectives"] = objectives,
                ["Parameters"] = parameters
            };
        }

        private static JsonObject? BuildPareto(string workingDirectory)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
            string path = Path.Combine(workingDirectory, "pareto_front.json");
            if (!File.Exists(path)) return null;
            try
            {
                JsonNode? node = JsonNode.Parse(File.ReadAllText(path));
                if (node is not JsonObject pareto) return null;
                double? delta = null;
                if (pareto["HypervolumeHistory"] is JsonArray history && history.Count >= 2)
                {
                    double? a = history[^2]?["Hypervolume"]?.GetValue<double>();
                    double? b = history[^1]?["Hypervolume"]?.GetValue<double>();
                    if (a.HasValue && b.HasValue) delta = Round(b.Value - a.Value);
                }
                return new JsonObject
                {
                    ["Source"] = "pareto_front.json",
                    ["ParetoCount"] = pareto["ParetoCount"]?.DeepClone(),
                    ["FeasibleCount"] = pareto["FeasibleCount"]?.DeepClone(),
                    ["Hypervolume"] = pareto["Hypervolume"]?.DeepClone(),
                    ["HypervolumeDelta"] = delta,
                    ["Objectives"] = pareto["Objectives"]?.DeepClone()
                };
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is InvalidOperationException || ex is FormatException)
            {
                return null;
            }
        }

        private static JsonArray BuildIterations(IReadOnlyList<ModelRecord> records)
        {
            var array = new JsonArray();
            double? bestSoFar = null;
            foreach (var g in records.GroupBy(r => r.Iteration).OrderBy(g => g.Key))
            {
                List<ModelRecord> v = g.Where(IsValid).ToList();
                double? best = v.Count == 0 ? null : v.Max(r => (double)r.Fitness);
                if (best.HasValue && (!bestSoFar.HasValue || best.Value > bestSoFar.Value)) bestSoFar = best;
                array.Add(new JsonObject
                {
                    ["Iteration"] = g.Key,
                    ["Evaluated"] = g.Count(),
                    ["Valid"] = v.Count,
                    ["BestFitness"] = best.HasValue ? Round(best.Value) : null,
                    ["BestSoFar"] = bestSoFar.HasValue ? Round(bestSoFar.Value) : null
                });
            }
            return array;
        }

        private static JsonObject BuildSpecVersionCounts(IReadOnlyList<string?>? specVersions)
        {
            var obj = new JsonObject();
            if (specVersions == null) return obj;
            foreach (var g in specVersions.Where(s => !string.IsNullOrWhiteSpace(s)).GroupBy(s => s!).OrderBy(g => g.Key, StringComparer.Ordinal))
                obj[g.Key] = g.Count();
            return obj;
        }

        private static double Round(double v) => Math.Round(v, 6);
    }
}
