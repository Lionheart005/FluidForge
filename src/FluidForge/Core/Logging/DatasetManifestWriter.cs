using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core
{
    /// <summary>
    /// Writes the opt-in <c>dataset_manifest.jsonl</c> index in the run root containing only
    /// gate-passed <c>StandardFine</c> (<c>ResultGrade == Final</c>) variants and their
    /// lightweight geometry/field artifacts.
    /// </summary>
    public static class DatasetManifestWriter
    {
        private const string SchemaVersion = "1.0";
        private const string FineVerifiedKey = "FineVerified";
        private const string LegacyGeometryArtifactKey = "Geometry";

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions LineJsonOptions = new()
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        /// <summary>
        /// Determines whether a record qualifies for the verified ML dataset manifest.
        /// Only non-control, non-failed, non-disqualified, feasible, non-coarse records whose
        /// computed <see cref="ResultGradeReport"/> is <see cref="ResultGrading.Final"/> are eligible.
        /// </summary>
        public static bool IsEligible(
            ModelRecord record,
            ResultGradeReport configGrade,
            out ResultGradeReport resultGrade)
        {
            if (record == null)
            {
                resultGrade = new ResultGradeReport(ResultGrading.Exploration, new[] { "record is null" });
                return false;
            }

            if (record.Variant == SurrogateTrainingSet.ControlRunVariant)
            {
                resultGrade = new ResultGradeReport(ResultGrading.Exploration, new[] { "control run variant" });
                return false;
            }

            if (record.SimulationFailed || record.Disqualified || !record.Feasible)
            {
                resultGrade = new ResultGradeReport(ResultGrading.Exploration, new[] { "record failed, disqualified, or infeasible" });
                return false;
            }

            if (FidelityLevels.IsCoarse(record.FidelityLevel))
            {
                resultGrade = new ResultGradeReport(
                    ResultGrading.Exploration,
                    new[] { $"fidelity level '{record.FidelityLevel}' is Coarse (Exploration only)" });
                return false;
            }

            IReadOnlyDictionary<string, float> metrics = record.PassiveParameters ?? new Dictionary<string, float>();
            resultGrade = ResultGrading.ForResult(
                configGrade,
                metrics,
                solveSucceeded: !record.SimulationFailed && !record.Disqualified,
                feasible: record.Feasible,
                fidelityLevel: record.FidelityLevel);

            return resultGrade.IsFinal;
        }

        /// <summary>
        /// Writes <c>dataset_manifest.jsonl</c> atomically when
        /// <see cref="StorageConfig.ExportDatasetManifest"/> is enabled.
        /// Returns the number of eligible records written.
        /// </summary>
        public static int WriteManifest(
            string workingDirectory,
            SimulationContext context,
            IReadOnlyList<ModelRecord> history)
        {
            if (context?.Config?.Storage?.ExportDatasetManifest != true)
                return 0;

            if (string.IsNullOrWhiteSpace(workingDirectory))
                return 0;

            Directory.CreateDirectory(workingDirectory);

            string fullWorkDir = Path.GetFullPath(workingDirectory);
            string projectName = context.Project?.ProjectName ?? string.Empty;
            string? effectiveConfigHash = ResolveEffectiveConfigHash(fullWorkDir, context);
            ResultGradeReport configGrade = context.ConfigResultGrade
                ?? new ResultGradeReport(ResultGrading.Exploration, new[] { "configuration grade not evaluated" });

            var deduped = new Dictionary<(int Iteration, int Variant), (ModelRecord Record, ResultGradeReport Grade)>();
            if (history != null)
            {
                foreach (ModelRecord record in history)
                {
                    if (IsEligible(record, configGrade, out ResultGradeReport grade))
                    {
                        deduped[(record.Iteration, record.Variant)] = (record, grade);
                    }
                }
            }

            var sb = new StringBuilder();
            int count = 0;

            foreach (var entry in deduped.OrderBy(kv => kv.Key.Iteration).ThenBy(kv => kv.Key.Variant))
            {
                ModelRecord record = entry.Value.Record;
                ResultGradeReport grade = entry.Value.Grade;

                var row = BuildManifestEntry(fullWorkDir, projectName, effectiveConfigHash, record, grade);
                sb.Append(JsonSerializer.Serialize(row, LineJsonOptions));
                sb.Append('\n');
                count++;
            }

            string manifestPath = Path.Combine(fullWorkDir, OutputConventions.DatasetManifestFileName);
            string tempPath = Path.Combine(fullWorkDir, $"{OutputConventions.DatasetManifestFileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                File.WriteAllText(tempPath, sb.ToString(), Utf8NoBom);
                File.Move(tempPath, manifestPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }

            return count;
        }

        private static string? ResolveEffectiveConfigHash(string fullWorkDir, SimulationContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.EffectiveConfigHash))
                return context.EffectiveConfigHash;

            string effectiveConfigPath = Path.Combine(fullWorkDir, OutputConventions.EffectiveConfigFileName);
            if (!File.Exists(effectiveConfigPath))
                return null;

            byte[] bytes = File.ReadAllBytes(effectiveConfigPath);
            return "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }

        private static ManifestEntry BuildManifestEntry(
            string fullWorkDir,
            string projectName,
            string? effectiveConfigHash,
            ModelRecord record,
            ResultGradeReport resultGrade)
        {
            IReadOnlyDictionary<string, float> passive = record.PassiveParameters ?? new Dictionary<string, float>();
            IReadOnlyDictionary<string, float> active = record.ActiveParameters ?? new Dictionary<string, float>();

            bool fineVerified = passive.TryGetValue(FineVerifiedKey, out float fv)
                && float.IsFinite(fv)
                && fv >= 0.5f;

            double? wallTimeSeconds = record.WallTimeSeconds.HasValue
                && double.IsFinite(record.WallTimeSeconds.Value)
                && record.WallTimeSeconds.Value >= 0.0
                    ? record.WallTimeSeconds.Value
                    : null;

            var parameters = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var kv in active)
            {
                if (float.IsFinite(kv.Value))
                    parameters[kv.Key] = kv.Value;
            }

            var metrics = new Dictionary<string, float>(StringComparer.Ordinal);
            var metricUncertainty = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var kv in passive)
            {
                if (!float.IsFinite(kv.Value))
                    continue;

                if (kv.Key.StartsWith(MetricUncertainty.Prefix, StringComparison.Ordinal))
                {
                    string metricName = kv.Key.Substring(MetricUncertainty.Prefix.Length);
                    if (metricName.Length > 0)
                        metricUncertainty[metricName] = kv.Value;
                    continue;
                }

                if (ModelRecord.IsMeshMetadataKey(kv.Key))
                    continue;

                metrics[kv.Key] = kv.Value;
            }

            var objectives = new List<ManifestObjective>();
            if (record.Objectives != null)
            {
                foreach (ObjectiveValue obj in record.Objectives)
                {
                    if (obj == null || !float.IsFinite(obj.Value))
                        continue;

                    objectives.Add(new ManifestObjective(obj.Name, obj.Direction.ToString(), obj.Value));
                }
            }

            var constraints = new List<ManifestConstraint>();
            if (record.Constraints != null)
            {
                foreach (ConstraintEvaluation con in record.Constraints)
                {
                    if (con == null
                        || !float.IsFinite(con.ActualValue)
                        || !float.IsFinite(con.Limit)
                        || !float.IsFinite(con.Margin)
                        || !float.IsFinite(con.Violation))
                    {
                        continue;
                    }

                    constraints.Add(new ManifestConstraint(
                        con.Name,
                        con.IsPreSolve,
                        con.ActualValue,
                        con.Limit,
                        con.Margin,
                        con.Violation,
                        con.IsSatisfied));
                }
            }

            var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(record.StlPath))
            {
                artifacts[OutputConventions.PrimaryGeometryArtifactKey] = NormalizeArtifactPath(fullWorkDir, record.StlPath);
            }

            if (record.Artifacts != null)
            {
                foreach (var kv in record.Artifacts)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;

                    if (!IsLightweightArtifactKey(kv.Key))
                        continue;

                    artifacts[kv.Key] = NormalizeArtifactPath(fullWorkDir, kv.Value);
                }
            }

            return new ManifestEntry(
                SchemaVersion,
                projectName,
                record.Iteration,
                record.Variant,
                record.SpecVersion,
                record.FidelityLevel,
                resultGrade.Grade,
                record.BouncerVerified,
                fineVerified,
                effectiveConfigHash,
                wallTimeSeconds,
                parameters,
                metrics,
                metricUncertainty,
                objectives,
                constraints,
                artifacts);
        }

        private static bool IsLightweightArtifactKey(string key)
            => string.Equals(key, LegacyGeometryArtifactKey, StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.GeometryArtifactPrefix, StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.FieldArtifactPrefix, StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.ZonesArtifactPrefix, StringComparison.OrdinalIgnoreCase);

        private static string NormalizeArtifactPath(string fullWorkDir, string rawPath)
        {
            try
            {
                string fullCandidate = Path.IsPathRooted(rawPath)
                    ? Path.GetFullPath(rawPath)
                    : Path.GetFullPath(Path.Combine(fullWorkDir, rawPath));

                string rootWithSep = fullWorkDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (fullCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetRelativePath(fullWorkDir, fullCandidate).Replace('\\', '/');
                }

                return rawPath.Replace('\\', '/');
            }
            catch
            {
                return rawPath.Replace('\\', '/');
            }
        }

        private sealed record ManifestEntry(
            [property: JsonPropertyName("schemaVersion")] string SchemaVersion,
            [property: JsonPropertyName("projectName")] string ProjectName,
            [property: JsonPropertyName("iteration")] int Iteration,
            [property: JsonPropertyName("variant")] int Variant,
            [property: JsonPropertyName("specVersion")] string? SpecVersion,
            [property: JsonPropertyName("fidelityLevel")] string FidelityLevel,
            [property: JsonPropertyName("resultGrade")] string ResultGrade,
            [property: JsonPropertyName("bouncerVerified")] bool BouncerVerified,
            [property: JsonPropertyName("fineVerified")] bool FineVerified,
            [property: JsonPropertyName("effectiveConfigHash")] string? EffectiveConfigHash,
            [property: JsonPropertyName("wallTimeSeconds")] double? WallTimeSeconds,
            [property: JsonPropertyName("parameters")] Dictionary<string, float> Parameters,
            [property: JsonPropertyName("metrics")] Dictionary<string, float> Metrics,
            [property: JsonPropertyName("metricUncertainty")] Dictionary<string, float> MetricUncertainty,
            [property: JsonPropertyName("objectives")] List<ManifestObjective> Objectives,
            [property: JsonPropertyName("constraints")] List<ManifestConstraint> Constraints,
            [property: JsonPropertyName("artifacts")] Dictionary<string, string> Artifacts);

        private sealed record ManifestObjective(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("direction")] string Direction,
            [property: JsonPropertyName("value")] float Value);

        private sealed record ManifestConstraint(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("isPreSolve")] bool IsPreSolve,
            [property: JsonPropertyName("value")] float Value,
            [property: JsonPropertyName("limit")] float Limit,
            [property: JsonPropertyName("margin")] float Margin,
            [property: JsonPropertyName("violation")] float Violation,
            [property: JsonPropertyName("satisfied")] bool Satisfied);
    }
}
