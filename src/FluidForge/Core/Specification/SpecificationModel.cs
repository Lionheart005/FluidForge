using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Specification
{
    /// <summary>Display classes of a specification change (plan §2a.1). Labels, never write bans.</summary>
    public static class SpecDisplayClasses
    {
        /// <summary>Constraint moved in the permissive direction, constraint removed, load case / BC / material changed, preset tier lowered, gate threshold changed.</summary>
        public const string RequirementRelaxed = "RequirementRelaxed";

        /// <summary>Weights, objective set, direction, evaluator code, workflow structure, optimization targets, preset overrides, constraint added or tightened.</summary>
        public const string ObjectiveChanged = "ObjectiveChanged";

        /// <summary>Design space only (geometry code, parameters, bounds) or preset tier raised: logged, not flagged.</summary>
        public const string LoggedOnly = "LoggedOnly";

        public const string None = "None";

        public static int Rank(string? displayClass) => displayClass switch
        {
            RequirementRelaxed => 3,
            ObjectiveChanged => 2,
            LoggedOnly => 1,
            _ => 0
        };

        public static string Max(IEnumerable<string> classes)
            => classes.OrderByDescending(Rank).FirstOrDefault() ?? None;
    }

    /// <summary>Objective as it is part of the specification.</summary>
    public sealed class SpecObjective
    {
        public string Name { get; set; } = "";
        public string? Metric { get; set; }
        public string Direction { get; set; } = "Minimize";
        public float Weight { get; set; } = 1f;
        public string? Transform { get; set; }
    }

    /// <summary>Constraint as it is part of the specification.</summary>
    public sealed class SpecConstraint
    {
        public string Name { get; set; } = "";
        public string? Metric { get; set; }

        /// <summary><c>AtMost</c> or <c>AtLeast</c>.</summary>
        public string Kind { get; set; } = "AtMost";
        public float Limit { get; set; }
        public bool IsGate { get; set; }
    }

    /// <summary>
    /// Phase 6 (6A.5): the specification of a run — everything that defines <i>what is measured and what counts as
    /// good</i>. Built deterministically by <see cref="SpecificationFingerprinter"/> from the loaded configuration and
    /// the project files; the agent cannot influence it except by changing those files.
    /// </summary>
    public sealed class SpecificationSnapshot
    {
        /// <summary><c>Declared</c> (project.json <c>Objectives</c>), <c>Observed</c> (taken from evaluated records) or <c>None</c>.</summary>
        public string ObjectivesSource { get; set; } = "None";
        public List<SpecObjective> Objectives { get; set; } = new();

        public string ConstraintsSource { get; set; } = "None";
        public List<SpecConstraint> Constraints { get; set; } = new();

        /// <summary>Stage id (or <c>(single stage)</c>) → preset name (<c>Custom</c> when none).</summary>
        public SortedDictionary<string, string> Presets { get; set; } = new(StringComparer.Ordinal);

        /// <summary><c>section|key</c> → effective value of every quality-gate key and every stage gate.</summary>
        public SortedDictionary<string, string> GateThresholds { get; set; } = new(StringComparer.Ordinal);

        /// <summary><c>section|key</c> → effective value of every preset-owned key that differs from its preset.</summary>
        public SortedDictionary<string, string> PresetOverrides { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Solver section → hash of its values without preset-owned keys (load cases, BCs, material, fluid).</summary>
        public SortedDictionary<string, string> SetupHashes { get; set; } = new(StringComparer.Ordinal);

        /// <summary><c>project.json</c> <c>OptimizationTargets</c> (often used as evaluator limits).</summary>
        public SortedDictionary<string, float> OptimizationTargets { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Hash of the parsed <c>workflow.json</c> (comment-insensitive), or <c>null</c> without a workflow.</summary>
        public string? WorkflowHash { get; set; }

        /// <summary>Hash of the project's evaluator source files (<see cref="EvaluatorFiles"/>).</summary>
        public string? EvaluatorCodeHash { get; set; }
        public List<string> EvaluatorFiles { get; set; } = new();

        /// <summary>Design space (not part of the fingerprint): parameters, bounds and geometry code.</summary>
        public string? DesignSpaceHash { get; set; }

        /// <summary>SHA-256 over every field above except the observed objectives/constraints and the design space.</summary>
        public string Fingerprint { get; set; } = "";

        private static readonly JsonSerializerOptions CanonicalOptions = new()
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        /// <summary>Computes <see cref="Fingerprint"/> from the current content.</summary>
        public string ComputeFingerprint()
        {
            var canonical = new
            {
                Objectives = ObjectivesSource == "Declared" ? Objectives.OrderBy(o => o.Name, StringComparer.Ordinal).ToList() : null,
                Constraints = ConstraintsSource == "Declared" ? Constraints.OrderBy(c => c.Name, StringComparer.Ordinal).ToList() : null,
                Presets,
                GateThresholds,
                PresetOverrides,
                SetupHashes,
                OptimizationTargets,
                WorkflowHash,
                EvaluatorCodeHash
            };
            return Sha256(JsonSerializer.Serialize(canonical, CanonicalOptions));
        }

        public static string Sha256(string text)
            => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>One line of a deterministic specification diff.</summary>
    public sealed class SpecChange
    {
        /// <summary><c>Objective</c>, <c>Constraint</c>, <c>Setup</c>, <c>Preset</c>, <c>GateThreshold</c>, <c>PresetOverride</c>, <c>OptimizationTarget</c>, <c>Workflow</c>, <c>EvaluatorCode</c>, <c>DesignSpace</c>.</summary>
        public string Category { get; set; } = "";
        public string Item { get; set; } = "";
        public string? Before { get; set; }
        public string? After { get; set; }
        public string DisplayClass { get; set; } = SpecDisplayClasses.None;

        /// <summary>Plain-language description, e.g. <c>Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)</c>.</summary>
        public string Text { get; set; } = "";
    }
}
