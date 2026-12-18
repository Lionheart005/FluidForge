using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core.ControlRoom;
using FluidForge.Core.Workflow;

namespace FluidForge.Core
{
    /// <summary>
    /// Phase 6 (6A.2): writes <c>preset-diff.json</c> next to <c>effective-config.json</c> — for every key a curated
    /// preset sets (and every preset-owned key a project overrides), the preset value next to the effective value.
    ///
    /// <para>
    /// The file is purely descriptive: it never changes a setting. The Control Room renders it as the
    /// <i>Preset &amp; Overrides</i> table; quality-gate overrides are flagged separately. When the project has a
    /// <c>.control-room/constraints_lock.json</c>, each override is additionally marked as allowed by the brief
    /// (<c>AllowedByBrief</c>) or not. The Control Room recomputes that flag independently.
    /// </para>
    /// </summary>
    public static class PresetDiffWriter
    {
        public const string FileName = "preset-diff.json";

        public const string StatusPreset = "Preset";
        public const string StatusOverridden = "Overridden";

        /// <summary>
        /// The project file sets a preset-owned or gate key to the value the preset (or code default) already has.
        /// Physically identical; shown separately so a repeated value is visible but not alarming. If the loader
        /// reports it as an override, <see cref="ResultGrading"/> may still grade the run Exploration.
        /// </summary>
        public const string StatusRepeatsPreset = "RepeatsPreset";

        /// <summary>
        /// Keys highlighted by the Control Room as gate-like in addition to <see cref="WorkflowValidator.IsQualityGateKey"/>.
        /// Display classification only: it changes no gate and no grade. (The real gate option names, e.g.
        /// <c>MaxMassBalanceErrorPercent</c>, are in the core list since 2026-12-18.)
        /// </summary>
        private static readonly HashSet<string> AdditionalGateLeaves = new(StringComparer.OrdinalIgnoreCase)
        {
            "EndTime"
        };

        /// <summary>
        /// Every gate leaf name (core list plus <see cref="AdditionalGateLeaves"/>), sorted. Exported as
        /// <c>schemas/gate-keys.json</c> so the Control Room can flag machine overrides of gates without reading C# (K4).
        /// </summary>
        public static IReadOnlyList<string> GateLeafNames =>
            WorkflowValidator.QualityGateKeyNames.Concat(AdditionalGateLeaves).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.Ordinal).ToList();

        /// <summary>Quality gate for Control Room display (plan §2 Layer 2): core list plus <see cref="AdditionalGateLeaves"/>.</summary>
        public static bool IsGateKey(string keyPath)
        {
            if (WorkflowValidator.IsQualityGateKey(keyPath)) return true;
            string leaf = keyPath.Contains('.') ? keyPath.Substring(keyPath.LastIndexOf('.') + 1) : keyPath;
            return AdditionalGateLeaves.Contains(leaf);
        }

        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        /// <summary>Writes the file into <paramref name="workingDirectory"/> and returns its path.</summary>
        public static string Write(string workingDirectory, ProjectContext context)
        {
            Directory.CreateDirectory(workingDirectory);
            string path = Path.Combine(workingDirectory, FileName);
            File.WriteAllText(path, Build(context).ToJsonString(Options));
            return path;
        }

        /// <summary>Builds the JSON object (testable without I/O).</summary>
        public static JsonObject Build(ProjectContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            ConstraintsLock? lockFile = null;
            try { lockFile = ControlRoomFiles.TryReadLock(context.ProjectDirectory); }
            catch (InvalidOperationException) { /* malformed lock: reported by the runner, not here */ }

            List<PresetDiffEntry> entries = Collect(context);

            var presets = new JsonArray();
            foreach (var (stageId, preset) in ResultGrading.ActivePresets(context.Simulation, context.Simulation.Stages))
            {
                presets.Add(new JsonObject
                {
                    ["Stage"] = stageId,
                    ["Preset"] = preset ?? "Custom",
                    ["IsProduction"] = SimulationPresets.IsProduction(preset)
                });
            }

            var rows = new JsonArray();
            foreach (PresetDiffEntry e in entries)
            {
                var row = new JsonObject
                {
                    ["Section"] = e.Section,
                    ["Key"] = e.Key,
                    ["Preset"] = e.PresetName,
                    ["PresetValue"] = e.PresetValue,
                    ["EffectiveValue"] = e.EffectiveValue,
                    ["Status"] = e.Status,
                    ["OverriddenBy"] = e.OverriddenBy,
                    ["QualityGate"] = e.QualityGate
                };
                if (lockFile != null && e.Status == StatusOverridden)
                    row["AllowedByBrief"] = IsAllowed(lockFile, e);
                rows.Add(row);
            }

            int overridden = entries.Count(e => e.Status == StatusOverridden);
            return new JsonObject
            {
                ["SchemaVersion"] = 1,
                ["Project"] = context.Name,
                ["GeneratedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["Presets"] = presets,
                ["HasLock"] = lockFile != null,
                ["Summary"] = new JsonObject
                {
                    ["PresetKeys"] = entries.Count,
                    ["Overridden"] = overridden,
                    ["RepeatsPreset"] = entries.Count(e => e.Status == StatusRepeatsPreset),
                    ["QualityGateOverrides"] = entries.Count(e => e.Status == StatusOverridden && e.QualityGate),
                    ["NotAllowedByBrief"] = lockFile == null
                        ? null
                        : entries.Count(e => e.Status == StatusOverridden && !IsAllowed(lockFile, e))
                },
                ["Entries"] = rows
            };
        }

        /// <summary>One row of the diff.</summary>
        public sealed record PresetDiffEntry(
            string Section, string Key, string PresetName, string PresetValue, string EffectiveValue,
            string Status, string? OverriddenBy, bool QualityGate);

        /// <summary>Every key set by the applicable preset, plus every preset-owned override reported by the loader.</summary>
        public static List<PresetDiffEntry> Collect(ProjectContext context)
        {
            var result = new List<PresetDiffEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reported = new HashSet<string>(
                WorkflowValidator.CollectPresetOverrides(context).Select(o => o.Section + "|" + o.Key), StringComparer.OrdinalIgnoreCase);

            foreach (LoadedConfiguration loaded in context.Loaded)
            {
                PresetDefinition? preset = PresetForSection(context, loaded.Name);
                if (preset == null) continue;
                JsonObject? overlay = WorkflowValidator.ResolvePresetOverlayForSection(preset, StripStagePrefix(loaded.Name));
                if (overlay == null) continue;

                foreach (var (key, presetValue) in WorkflowValidator.FlattenLeafKeys(overlay, string.Empty))
                {
                    if (WorkflowValidator.IsProblemDefinitionKey(key)) continue;
                    string effective = WorkflowValidator.ReadValue(loaded.Value, key);
                    loaded.Report.Origins.TryGetValue(key, out string? origin);
                    bool fromPreset = origin == null || origin.StartsWith("preset:", StringComparison.Ordinal);
                    bool same = WorkflowValidator.JsonLeafValuesEqual(presetValue, effective);
                    string status = !same ? StatusOverridden
                        : !fromPreset && reported.Contains(loaded.Name + "|" + key) ? StatusRepeatsPreset
                        : StatusPreset;
                    result.Add(new PresetDiffEntry(
                        loaded.Name, key, preset.Name, presetValue, effective, status,
                        fromPreset ? null : origin, IsGateKey(key)));
                    seen.Add(loaded.Name + "|" + key);
                }
            }

            // Gate keys a project file sets although the preset leaves them at the code default: compared with the
            // code default so every gate change is visible (plan §7 "Preset Override Visibility").
            foreach (LoadedConfiguration loaded in context.Loaded)
            {
                object? defaults = TryCreateDefaults(loaded.Value.GetType());
                foreach (KeyValuePair<string, string> origin in loaded.Report.Origins)
                {
                    if (origin.Value.StartsWith("preset:", StringComparison.Ordinal) || !IsGateKey(origin.Key)) continue;
                    if (seen.Contains(loaded.Name + "|" + origin.Key)) continue;
                    string effective = WorkflowValidator.ReadValue(loaded.Value, origin.Key);
                    string baseline = defaults == null ? "(unknown)" : WorkflowValidator.ReadValue(defaults, origin.Key);
                    bool same = defaults != null && WorkflowValidator.JsonLeafValuesEqual(baseline, effective);
                    result.Add(new PresetDiffEntry(loaded.Name, origin.Key, "(code default)", baseline, effective,
                        same ? StatusRepeatsPreset : StatusOverridden, origin.Value, QualityGate: true));
                    seen.Add(loaded.Name + "|" + origin.Key);
                }
            }

            // Preset-owned keys the preset leaves at the code default but a project layer sets (and any loader-reported
            // override not covered by the overlay walk above).
            foreach (PresetOverrideSummary ov in WorkflowValidator.CollectPresetOverrides(context))
            {
                if (!seen.Add(ov.Section + "|" + ov.Key)) continue;
                LoadedConfiguration? loaded = context.Loaded.FirstOrDefault(l => l.Name == ov.Section);
                string effective = ov.EffectiveValue;
                if (loaded != null && (effective.StartsWith("(", StringComparison.Ordinal) || string.IsNullOrEmpty(effective)))
                    effective = WorkflowValidator.ReadValue(loaded.Value, ov.Key);
                result.Add(new PresetDiffEntry(
                    ov.Section, ov.Key, ov.PresetSource.StartsWith("preset:", StringComparison.Ordinal) ? ov.PresetSource.Substring(7) : ov.PresetSource,
                    ov.PresetValue, effective, StatusOverridden, ov.OverriddenBy, ov.IsQualityGateOverride || IsGateKey(ov.Key)));
            }

            return result
                .OrderBy(e => e.Status == StatusOverridden ? 0 : e.Status == StatusRepeatsPreset ? 1 : 2)
                .ThenBy(e => e.Section, StringComparer.Ordinal)
                .ThenBy(e => e.Key, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// An override is allowed when the lock lists the same section (or any section when the lock's section is
        /// empty) and key, and either approves any value or exactly the effective one.
        /// </summary>
        public static bool IsAllowed(ConstraintsLock lockFile, PresetDiffEntry entry)
        {
            foreach (AllowedDeviation allowed in lockFile.AllowedDeviations)
            {
                if (!string.Equals(allowed.Key?.Trim(), entry.Key, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(allowed.Section)
                    && !string.Equals(allowed.Section.Trim().Replace('\\', '/'), entry.Section, StringComparison.OrdinalIgnoreCase)) continue;
                if (allowed.Value == null || WorkflowValidator.JsonLeafValuesEqual(allowed.Value, entry.EffectiveValue)) return true;
            }
            return false;
        }

        private static object? TryCreateDefaults(Type type)
        {
            try { return type.GetConstructor(Type.EmptyTypes) == null ? null : Activator.CreateInstance(type); }
            catch (Exception ex) when (ex is MissingMethodException || ex is System.Reflection.TargetInvocationException || ex is MemberAccessException) { return null; }
        }

        private static PresetDefinition? PresetForSection(ProjectContext context, string sectionName)
        {
            string? stageId = StageIdOf(sectionName);
            if (stageId != null)
            {
                StageConfigDto? stage = context.Simulation.Stages?.FirstOrDefault(s =>
                    string.Equals((s.Id ?? "").Trim(), stageId, StringComparison.OrdinalIgnoreCase));
                if (stage != null && !string.IsNullOrWhiteSpace(stage.Preset))
                    return SimulationPresets.TryGet(stage.Preset, out PresetDefinition? sp) ? sp : null;
            }
            return SimulationPresets.TryGet(context.Simulation.Preset, out PresetDefinition? p) ? p : null;
        }

        /// <summary><c>stages/CfdForward/solvers/openfoam.json</c> → <c>CfdForward</c>; otherwise <c>null</c>.</summary>
        private static string? StageIdOf(string sectionName)
        {
            string s = sectionName.Replace('\\', '/');
            if (!s.StartsWith("stages/", StringComparison.OrdinalIgnoreCase)) return null;
            int next = s.IndexOf('/', "stages/".Length);
            return next > 0 ? s.Substring("stages/".Length, next - "stages/".Length) : null;
        }

        private static string StripStagePrefix(string sectionName)
        {
            string s = sectionName.Replace('\\', '/');
            int idx = s.IndexOf("solvers/", StringComparison.OrdinalIgnoreCase);
            return idx > 0 ? s.Substring(idx) : s;
        }
    }
}
