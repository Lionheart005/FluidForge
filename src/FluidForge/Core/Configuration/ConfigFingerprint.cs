using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace FluidForge.Core
{
    /// <summary>
    /// Fingerprint of the loaded configuration: one SHA-256 hash per file over
    /// its <b>values</b>, as built by <see cref="EffectiveConfigWriter.Build(ProjectContext)"/> —
    /// excluding timestamps, origins, and runtime state.
    ///
    /// <para>
    /// <c>RandomSeed</c> is intentionally excluded: on resume the seed comes from the
    /// journal, and filling in an explicit seed afterward should not mark the config as "changed".
    /// </para>
    ///
    /// <para>
    /// WP 7.5.5: resource budgets are excluded as well (<see cref="ExcludedSimulationKeys"/>,
    /// <see cref="ExcludedStorageKeys"/>, <see cref="ExcludedSolverKeys"/>): they never change the physics, and after a
    /// guard stop (<c>WallTimeLimitExceeded</c>, <c>DiskLimitExceeded</c>, <c>RamLimitExceeded</c>) or a solver timeout the
    /// user must be able to raise or set them and continue with <c>--resume</c>.
    /// </para>
    /// </summary>
    public static class ConfigFingerprint
    {
        private const string Prefix = "sha256:";

        /// <summary>Top-level <c>simulation.json</c> keys that never enter the fingerprint.</summary>
        public static readonly IReadOnlyList<string> ExcludedSimulationKeys = new[]
        {
            nameof(SimulationConfig.RandomSeed),
            nameof(SimulationConfig.MaxWallTimeHours),
            nameof(SimulationConfig.MaxRamGb)
        };

        /// <summary><c>simulation.json</c> → <c>Storage</c> keys that never enter the fingerprint.</summary>
        public static readonly IReadOnlyList<string> ExcludedStorageKeys = new[]
        {
            nameof(StorageConfig.MaxDiskUsageGb),
            nameof(StorageConfig.MinFreeDiskSpaceGb)
        };

        /// <summary>
        /// Keys removed from every solver section (<c>solvers/*.json</c>, also per-stage <c>stages/&lt;Id&gt;/solvers/*.json</c>)
        /// and from <c>simulation.json</c> → <c>Stages[*]</c> / <c>Stages[*].SolverOverrides</c>.
        /// </summary>
        // WP 7.5-FEM.3A: the legacy FEM MaxElements is a hardware limit like MaxRamGb and is excluded as well.
        public static readonly IReadOnlyList<string> ExcludedSolverKeys = new[] { "TimeoutSeconds", "KeepMeshIntermediates", "MaxElements" };

        /// <summary>One hash per section (<c>simulation.json</c>, <c>project.json</c>, <c>solvers/su2.json</c>, ...).</summary>
        /// <param name="context">Loaded project configuration.</param>
        /// <param name="workflowFile">
        /// Optional explicit workflow file (<c>--workflow &lt;path&gt;</c>, absolute or relative to the project directory);
        /// <c>null</c> = <c>&lt;ProjectDirectory&gt;/workflow.json</c> (same convention as <c>SpecificationFingerprinter</c>).
        /// </param>
        public static SortedDictionary<string, string> Sections(ProjectContext context, string? workflowFile = null)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);

            JsonObject built = EffectiveConfigWriter.Build(context);
            if (built["Sections"] is not JsonObject sections) return result;

            foreach (var section in sections)
            {
                JsonNode? values = (section.Value as JsonObject)?["Values"]?.DeepClone();
                StripRunBudgets(section.Key, values);
                result[section.Key] = Hash(values?.ToJsonString() ?? "null");
            }

            AddNativeGrowerSalt(context, result, workflowFile);
            return result;
        }

        /// <summary>Synthetic section carrying the native grower formulation salt (only when a topology step exists).</summary>
        public const string NativeGrowerSection = "NativeGrowerFormulationVersion";

        /// <summary>Salt for the least-material native grower (default, no <c>TargetVolumeFraction</c>).</summary>
        public const string NativeGrowerLeastMaterialSalt = "v2-native-least-material";

        /// <summary>Salt for the native grower in legacy fixed-volume mode (<c>TargetVolumeFraction</c> set).</summary>
        public const string NativeGrowerFixedVolumeSalt = "v2-native-fixed-volume";

        private static readonly string[] NativeGrowerBackends = { "VoxelSimpLangelaar", "NativeAmGrower" };

        /// <summary>
        /// Formulation salt of the native C# grower (WP 7.5-FEM.2b/2c) for the project's <c>workflow.json</c>, or
        /// <c>null</c> without a <c>TopologyOptimize</c> step on a native grower backend. Distinguishes least material from
        /// fixed volume per step, so <c>--resume</c> never mixes old Python fixed-volume results with native grower results.
        /// <paramref name="workflowFile"/> is the explicit <c>--workflow</c> path (absolute, or relative to the working
        /// directory or the project directory); <c>null</c> = <c>&lt;ProjectDirectory&gt;/workflow.json</c>. A workflow file that
        /// exists but cannot be parsed logs a clear warning (the salt is then omitted) instead of being skipped silently.
        /// </summary>
        public static string? NativeGrowerSalt(ProjectContext context, string? workflowFile = null)
        {
            string? path = ResolveWorkflowPath(context.ProjectDirectory, workflowFile);
            if (path == null || !System.IO.File.Exists(path)) return null;

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(System.IO.File.ReadAllText(path), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.IO.IOException or UnauthorizedAccessException)
            {
                SimulationLog.Warning(
                    $"{OutputConventions.ConfigTag} Workflow file '{path}' could not be read for the native grower formulation fingerprint ({ex.Message}); "
                    + $"the '{NativeGrowerSection}' salt is omitted, so --resume cannot tell native least-material from fixed-volume grower results.");
                return null;
            }
            if (root?["Steps"] is not JsonArray steps)
            {
                if (root is not JsonObject)
                    SimulationLog.Warning(
                        $"{OutputConventions.ConfigTag} Workflow file '{path}' is not a JSON object; the '{NativeGrowerSection}' fingerprint salt is omitted.");
                return null;
            }

            var salts = new List<string>();
            foreach (JsonNode? step in steps)
            {
                if (step is not JsonObject s) continue;
                if (!string.Equals(s["Type"]?.ToString(), "TopologyOptimize", StringComparison.OrdinalIgnoreCase)) continue;
                string? backend = s["Backend"]?.ToString();
                if (backend != null && !NativeGrowerBackends.Contains(backend, StringComparer.OrdinalIgnoreCase)) continue;
                bool fixedVolume = s["TargetVolumeFraction"] is JsonValue || (s["Options"] as JsonObject)?["TargetVolumeFraction"] is JsonValue;
                salts.Add($"{s["Id"]}={(fixedVolume ? NativeGrowerFixedVolumeSalt : NativeGrowerLeastMaterialSalt)}");
            }
            return salts.Count == 0 ? null : string.Join(";", salts);
        }

        private static void AddNativeGrowerSalt(ProjectContext context, IDictionary<string, string> sections, string? workflowFile)
        {
            string? salt = NativeGrowerSalt(context, workflowFile);
            if (salt != null) sections[NativeGrowerSection] = Hash(salt);
        }

        /// <summary>
        /// Workflow file of the fingerprint: an explicit path as given (when it exists) or relative to the project directory;
        /// otherwise <c>&lt;ProjectDirectory&gt;/workflow.json</c>.
        /// </summary>
        internal static string? ResolveWorkflowPath(string? projectDirectory, string? workflowFile)
        {
            if (!string.IsNullOrWhiteSpace(workflowFile))
            {
                string trimmed = workflowFile.Trim();
                if (System.IO.File.Exists(trimmed) || System.IO.Path.IsPathRooted(trimmed) || string.IsNullOrEmpty(projectDirectory))
                    return trimmed;
                string projectRelative = System.IO.Path.Combine(projectDirectory, trimmed);
                return System.IO.File.Exists(projectRelative) ? projectRelative : trimmed;
            }
            return string.IsNullOrEmpty(projectDirectory) ? null : System.IO.Path.Combine(projectDirectory, "workflow.json");
        }

        /// <summary>
        /// Hash of the <c>simulation.json</c> section excluding both <c>RandomSeed</c> and
        /// <c>MaxIterations</c>, used by <see cref="RunResume"/> to allow strictly increasing
        /// <c>MaxIterations</c> on <c>--resume</c> while rejecting any other configuration change.
        /// </summary>
        public static string SimulationHashWithoutMaxIterations(ProjectContext context)
        {
            JsonObject built = EffectiveConfigWriter.Build(context);
            if (built["Sections"] is not JsonObject sections) return Hash("null");
            if (sections["simulation.json"] is not JsonObject simSection) return Hash("null");

            JsonNode? values = simSection["Values"]?.DeepClone();
            StripRunBudgets("simulation.json", values);
            if (values is JsonObject simulation)
                simulation.Remove(nameof(SimulationConfig.MaxIterations));

            return Hash(values?.ToJsonString() ?? "null");
        }

        /// <summary>
        /// Fingerprint as computed before WP 7.5.5 (only <c>RandomSeed</c> excluded). Used by <see cref="RunResume"/> to keep
        /// journals written by older versions resumable (e.g. FEM sections, whose <c>TimeoutSeconds</c> was always hashed).
        /// </summary>
        public static SortedDictionary<string, string> LegacySections(ProjectContext context, string? workflowFile = null)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            JsonObject built = EffectiveConfigWriter.Build(context);
            if (built["Sections"] is not JsonObject sections) return result;

            foreach (var section in sections)
            {
                JsonNode? values = (section.Value as JsonObject)?["Values"]?.DeepClone();
                if (section.Key == "simulation.json" && values is JsonObject simulation)
                {
                    simulation.Remove(nameof(SimulationConfig.RandomSeed));
                    NormalizePresetNames(simulation);
                }
                result[section.Key] = Hash(values?.ToJsonString() ?? "null");
            }
            // the salt applies to the legacy fallback too, so an old journal can never match via this path
            AddNativeGrowerSalt(context, result, workflowFile);
            return result;
        }

        /// <summary>True for solver sections: <c>solvers/su2.json</c>, <c>stages/CfdForward/solvers/openfoam.json</c>, ...</summary>
        public static bool IsSolverSection(string sectionName)
        {
            string normalized = sectionName.Replace('\\', '/');
            return (normalized.StartsWith("solvers/", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("/solvers/", StringComparison.OrdinalIgnoreCase))
                && normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Removes <c>RandomSeed</c> and every WP 7.5.5 run budget / timeout from one section's values (in place).</summary>
        internal static void StripRunBudgets(string sectionName, JsonNode? values)
        {
            if (values is not JsonObject obj) return;

            if (string.Equals(sectionName, "simulation.json", StringComparison.Ordinal))
            {
                foreach (string key in ExcludedSimulationKeys) obj.Remove(key);
                NormalizePresetNames(obj);

                if (obj[nameof(SimulationConfig.Storage)] is JsonObject storage)
                    foreach (string key in ExcludedStorageKeys) storage.Remove(key);

                if (obj[nameof(SimulationConfig.Stages)] is JsonArray stages)
                {
                    foreach (JsonNode? stage in stages)
                    {
                        if (stage is not JsonObject stageObj) continue;
                        foreach (string key in ExcludedSolverKeys) stageObj.Remove(key);
                        if (stageObj[nameof(StageConfigDto.SolverOverrides)] is JsonObject overrides)
                            foreach (string key in ExcludedSolverKeys) overrides.Remove(key);
                    }
                }
                return;
            }

            if (IsSolverSection(sectionName))
                foreach (string key in ExcludedSolverKeys) obj.Remove(key);
        }

        /// <summary>
        /// WP 7.5-FEM.3C: replaces <c>Preset</c> and <c>Stages[*].Preset</c> by <see cref="SimulationPresets.FingerprintName"/>
        /// (in place), so a renamed preset (<c>Fem:Structural:*</c>) hashes exactly like its former name (<c>Fem:StaticLinear:*</c>)
        /// and existing journals stay resumable.
        /// </summary>
        internal static void NormalizePresetNames(JsonObject simulation)
        {
            NormalizePreset(simulation);
            if (simulation[nameof(SimulationConfig.Stages)] is JsonArray stages)
                foreach (JsonNode? stage in stages)
                    if (stage is JsonObject stageObj) NormalizePreset(stageObj);

            static void NormalizePreset(JsonObject obj)
            {
                if (obj[nameof(SimulationConfig.Preset)] is JsonValue value && value.TryGetValue(out string? name))
                {
                    string? stable = SimulationPresets.FingerprintName(name);
                    if (!string.Equals(stable, name, StringComparison.Ordinal)) obj[nameof(SimulationConfig.Preset)] = stable;
                }
            }
        }

        /// <summary>Combined hash over all sections.</summary>
        public static string Combine(IReadOnlyDictionary<string, string> sections)
            => Hash(string.Join("\n", sections.OrderBy(s => s.Key, StringComparer.Ordinal)
                                              .Select(s => $"{s.Key}={s.Value}")));

        /// <summary>
        /// Sections that differ: changed values, newly added, or removed. Sorted alphabetically.
        /// </summary>
        public static IReadOnlyList<string> Differences(
            IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> now)
        {
            return before.Keys.Union(now.Keys)
                .Where(key => !before.TryGetValue(key, out string? a)
                              || !now.TryGetValue(key, out string? b)
                              || a != b)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToList();
        }

        private static string Hash(string text)
            => Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
