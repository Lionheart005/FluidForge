using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Core.Specification
{
    /// <summary>
    /// Phase 6 (6A.5): deterministic, plain-language diff between two specification snapshots, with the display class
    /// of every change (plan §2a.1). The rules are fixed in code so the same change is always classified the same way.
    /// </summary>
    public static class SpecificationDiff
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>
        /// Changes from <paramref name="before"/> to <paramref name="after"/>. Objectives and constraints are compared
        /// whenever both sides know them (declared or observed); a side with <c>Source = None</c> is skipped. Hashes of
        /// a side that is <c>null</c> (e.g. a reference built from <c>constraints_lock.json</c>) are not compared.
        /// </summary>
        public static List<SpecChange> Compare(SpecificationSnapshot before, SpecificationSnapshot after, bool includeDesignSpace = true)
        {
            var changes = new List<SpecChange>();
            CompareObjectives(before, after, changes);
            CompareConstraints(before, after, changes);
            ComparePresets(before, after, changes);
            CompareMaps("GateThreshold", before.GateThresholds, after.GateThresholds, SpecDisplayClasses.RequirementRelaxed, "gate threshold", changes, partialBefore: before.GateThresholds.Count == 0 && IsPartial(before));
            CompareMaps("PresetOverride", before.PresetOverrides, after.PresetOverrides, SpecDisplayClasses.ObjectiveChanged, "preset override", changes, partialBefore: IsPartial(before));
            if (!IsPartial(before))
            {
                foreach (string section in before.SetupHashes.Keys.Union(after.SetupHashes.Keys).OrderBy(k => k, StringComparer.Ordinal))
                {
                    before.SetupHashes.TryGetValue(section, out string? a);
                    after.SetupHashes.TryGetValue(section, out string? b);
                    if (a == b) continue;
                    changes.Add(new SpecChange
                    {
                        Category = "Setup",
                        Item = section,
                        Before = Short(a),
                        After = Short(b),
                        DisplayClass = SpecDisplayClasses.RequirementRelaxed,
                        Text = a == null ? $"Setup section {section} added (load cases / boundary conditions / material)"
                             : b == null ? $"Setup section {section} removed (load cases / boundary conditions / material)"
                             : $"Load cases / boundary conditions / material in {section} changed (whether this relaxes the problem is not decidable automatically)"
                    });
                }
                CompareFloatMaps(before.OptimizationTargets, after.OptimizationTargets, changes);
                CompareHash("Workflow", "workflow.json", before.WorkflowHash, after.WorkflowHash, SpecDisplayClasses.ObjectiveChanged, "Workflow structure changed", changes);
                CompareHash("EvaluatorCode", string.Join(", ", after.EvaluatorFiles.Count > 0 ? after.EvaluatorFiles : before.EvaluatorFiles),
                    before.EvaluatorCodeHash, after.EvaluatorCodeHash, SpecDisplayClasses.ObjectiveChanged, "Evaluator code changed (code diff in the change card)", changes);
                if (includeDesignSpace)
                    CompareHash("DesignSpace", "parameters, bounds, geometry code", before.DesignSpaceHash, after.DesignSpaceHash,
                        SpecDisplayClasses.LoggedOnly, "Design space changed (parameters, bounds or geometry code)", changes);
            }
            return changes;
        }

        /// <summary>A snapshot built from <c>constraints_lock.json</c> has no file hashes.</summary>
        public static bool IsPartial(SpecificationSnapshot s) => s.Fingerprint.StartsWith("lock:", StringComparison.Ordinal);

        /// <summary>Reference snapshot from the signed-off brief: objectives, constraints and presets only.</summary>
        public static SpecificationSnapshot FromLock(ConstraintsLock lockFile)
        {
            var s = new SpecificationSnapshot();
            if (lockFile.Objectives.Count > 0)
            {
                s.ObjectivesSource = "Declared";
                s.Objectives = lockFile.Objectives.Select(o => new SpecObjective
                {
                    Name = o.Name.Trim(),
                    Metric = o.Metric,
                    Direction = DeclarativeObjectiveEvaluator.TryParseDirection(o.Direction, out var d) ? d.ToString() : o.Direction,
                    Weight = o.Weight
                }).ToList();
            }
            if (lockFile.Constraints.Count > 0)
            {
                s.ConstraintsSource = "Declared";
                s.Constraints = lockFile.Constraints.Select(c => new SpecConstraint
                {
                    Name = c.Name.Trim(),
                    Metric = c.Metric,
                    Kind = string.Equals(c.Kind?.Trim(), "AtLeast", StringComparison.OrdinalIgnoreCase) ? "AtLeast" : "AtMost",
                    Limit = c.Limit
                }).ToList();
            }
            if (!string.IsNullOrWhiteSpace(lockFile.Presets.Simulation)) s.Presets["(brief) simulation"] = lockFile.Presets.Simulation.Trim();
            if (!string.IsNullOrWhiteSpace(lockFile.Presets.Fem)) s.Presets["(brief) fem"] = lockFile.Presets.Fem.Trim();
            s.Fingerprint = "lock:" + (lockFile.LockSha256 ?? SpecificationSnapshot.Sha256(ControlRoomFiles.Serialize(lockFile)));
            return s;
        }

        private static void CompareObjectives(SpecificationSnapshot before, SpecificationSnapshot after, List<SpecChange> changes)
        {
            if (before.ObjectivesSource == "None" || after.ObjectivesSource == "None") return;
            var a = before.Objectives.ToDictionary(o => o.Name, StringComparer.Ordinal);
            var b = after.Objectives.ToDictionary(o => o.Name, StringComparer.Ordinal);
            foreach (string name in a.Keys.Union(b.Keys).OrderBy(n => n, StringComparer.Ordinal))
            {
                a.TryGetValue(name, out SpecObjective? x);
                b.TryGetValue(name, out SpecObjective? y);
                if (x == null)
                {
                    Add(changes, "Objective", name, null, Describe(y!), SpecDisplayClasses.ObjectiveChanged, $"Objective {name} added ({Describe(y!)})");
                    continue;
                }
                if (y == null)
                {
                    Add(changes, "Objective", name, Describe(x), null, SpecDisplayClasses.ObjectiveChanged, $"Objective {name} removed (was {Describe(x)})");
                    continue;
                }
                if (!string.Equals(x.Direction, y.Direction, StringComparison.OrdinalIgnoreCase))
                    Add(changes, "Objective", name, x.Direction, y.Direction, SpecDisplayClasses.ObjectiveChanged, $"Objective {name}: direction {x.Direction} → {y.Direction}");
                if (!NearlyEqual(x.Weight, y.Weight))
                    Add(changes, "Objective", name, F(x.Weight), F(y.Weight), SpecDisplayClasses.ObjectiveChanged, $"Weight {name} {F(x.Weight)} → {F(y.Weight)}");
                if (x.Metric != null && y.Metric != null && !string.Equals(x.Metric, y.Metric, StringComparison.Ordinal))
                    Add(changes, "Objective", name, x.Metric, y.Metric, SpecDisplayClasses.ObjectiveChanged, $"Objective {name}: metric {x.Metric} → {y.Metric}");
                if (!string.Equals(x.Transform ?? "", y.Transform ?? "", StringComparison.OrdinalIgnoreCase))
                    Add(changes, "Objective", name, x.Transform ?? "None", y.Transform ?? "None", SpecDisplayClasses.ObjectiveChanged, $"Objective {name}: transform {x.Transform ?? "None"} → {y.Transform ?? "None"}");
            }
        }

        private static void CompareConstraints(SpecificationSnapshot before, SpecificationSnapshot after, List<SpecChange> changes)
        {
            if (before.ConstraintsSource == "None" || after.ConstraintsSource == "None") return;
            var a = before.Constraints.Where(c => !c.IsGate).ToDictionary(c => c.Name, StringComparer.Ordinal);
            var b = after.Constraints.Where(c => !c.IsGate).ToDictionary(c => c.Name, StringComparer.Ordinal);
            foreach (string name in a.Keys.Union(b.Keys).OrderBy(n => n, StringComparer.Ordinal))
            {
                a.TryGetValue(name, out SpecConstraint? x);
                b.TryGetValue(name, out SpecConstraint? y);
                if (x == null)
                {
                    Add(changes, "Constraint", name, null, Describe(y!), SpecDisplayClasses.ObjectiveChanged, $"Constraint {name} added ({Describe(y!)})");
                    continue;
                }
                if (y == null)
                {
                    Add(changes, "Constraint", name, Describe(x), null, SpecDisplayClasses.RequirementRelaxed, $"Constraint {name} removed (was {Describe(x)}) (relaxed)");
                    continue;
                }
                if (!string.Equals(x.Kind, y.Kind, StringComparison.OrdinalIgnoreCase))
                {
                    Add(changes, "Constraint", name, Describe(x), Describe(y), SpecDisplayClasses.RequirementRelaxed, $"Constraint {name}: {Describe(x)} → {Describe(y)} (kind changed)");
                    continue;
                }
                if (NearlyEqual(x.Limit, y.Limit)) continue;
                bool relaxed = x.Kind == "AtMost" ? y.Limit > x.Limit : y.Limit < x.Limit;
                Add(changes, "Constraint", name, F(x.Limit), F(y.Limit),
                    relaxed ? SpecDisplayClasses.RequirementRelaxed : SpecDisplayClasses.ObjectiveChanged,
                    $"Constraint {name}: limit {F(x.Limit)} → {F(y.Limit)} ({(relaxed ? "relaxed" : "tightened")})");
            }
        }

        private static void ComparePresets(SpecificationSnapshot before, SpecificationSnapshot after, List<SpecChange> changes)
        {
            if (IsPartial(before))
            {
                // Brief presets are compared by domain (first name segment) with every active preset of the run.
                foreach (string briefPreset in before.Presets.Values)
                {
                    string domain = Domain(briefPreset);
                    foreach (var (stage, preset) in after.Presets.Where(p => string.Equals(Domain(p.Value), domain, StringComparison.OrdinalIgnoreCase)))
                        AddPresetChange(changes, stage, briefPreset, preset);
                    if (!after.Presets.Values.Any(p => string.Equals(Domain(p), domain, StringComparison.OrdinalIgnoreCase)))
                        Add(changes, "Preset", domain, briefPreset, "(not used)", SpecDisplayClasses.RequirementRelaxed,
                            $"Brief preset {briefPreset} is not used by any stage (relaxed)");
                }
                return;
            }

            foreach (string stage in before.Presets.Keys.Union(after.Presets.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                before.Presets.TryGetValue(stage, out string? a);
                after.Presets.TryGetValue(stage, out string? b);
                if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) continue;
                AddPresetChange(changes, stage, a, b);
            }
        }

        private static void AddPresetChange(List<SpecChange> changes, string stage, string? a, string? b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return;
            int ta = Tier(a), tb = Tier(b);
            bool sameDomain = a != null && b != null && string.Equals(Domain(a), Domain(b), StringComparison.OrdinalIgnoreCase);
            string cls = sameDomain && tb > ta ? SpecDisplayClasses.LoggedOnly : SpecDisplayClasses.RequirementRelaxed;
            string verdict = !sameDomain ? "preset changed" : tb < ta ? "tier lowered" : tb > ta ? "tier raised" : "preset changed";
            Add(changes, "Preset", stage, a ?? "(none)", b ?? "(none)", cls, $"Preset of {stage}: {a ?? "(none)"} → {b ?? "(none)"} ({verdict})");
        }

        private static string Domain(string? preset) => (preset ?? "").Split(':')[0].Trim();

        private static int Tier(string? preset)
        {
            // Cheapest to finest; former names (VerificationFine, StandardRans, Standard, FastConcept) rank like the new ones.
            return SimulationPresets.AccuracyRank(preset);
        }

        private static void CompareMaps(string category, SortedDictionary<string, string> a, SortedDictionary<string, string> b,
            string displayClass, string label, List<SpecChange> changes, bool partialBefore)
        {
            if (partialBefore) return;
            foreach (string key in a.Keys.Union(b.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                a.TryGetValue(key, out string? x);
                b.TryGetValue(key, out string? y);
                // A JSON null leaf is flattened to the literal "(null)" (WorkflowValidator.FlattenLeafKeys); null-vs-null,
                // empty-vs-null or absent-vs-null is no specification change.
                if (IsNullOrEmptyValue(x) && IsNullOrEmptyValue(y)) continue;
                if (x != null && y != null && WorkflowValueEquals(x, y)) continue;
                if (x == null && y == null) continue;
                string item = key.Replace("|", ": ");
                Add(changes, category, key, x, y, displayClass,
                    x == null ? $"New {label} {item} = {y}" : y == null ? $"{Capital(label)} {item} removed (was {x})" : $"{Capital(label)} {item}: {x} → {y}");
            }
        }

        private static bool IsNullOrEmptyValue(string? value)
            => string.IsNullOrWhiteSpace(value)
               || string.Equals(value.Trim(), "(null)", StringComparison.Ordinal)
               || string.Equals(value.Trim(), "null", StringComparison.Ordinal);

        private static void CompareFloatMaps(SortedDictionary<string, float> a, SortedDictionary<string, float> b, List<SpecChange> changes)
        {
            foreach (string key in a.Keys.Union(b.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                bool hx = a.TryGetValue(key, out float x);
                bool hy = b.TryGetValue(key, out float y);
                if (hx && hy && NearlyEqual(x, y)) continue;
                Add(changes, "OptimizationTarget", key, hx ? F(x) : null, hy ? F(y) : null, SpecDisplayClasses.ObjectiveChanged,
                    !hx ? $"Optimization target {key} added ({F(y)})" : !hy ? $"Optimization target {key} removed (was {F(x)})" : $"Optimization target {key}: {F(x)} → {F(y)}");
            }
        }

        private static void CompareHash(string category, string item, string? a, string? b, string displayClass, string text, List<SpecChange> changes)
        {
            if (a == b) return;
            Add(changes, category, item, Short(a), Short(b), displayClass,
                a == null ? text.Replace("changed", "added") : b == null ? text.Replace("changed", "removed") : text);
        }

        private static bool WorkflowValueEquals(string a, string b) => Workflow.WorkflowValidator.JsonLeafValuesEqual(a, b);

        private static void Add(List<SpecChange> changes, string category, string item, string? before, string? after, string cls, string text)
            => changes.Add(new SpecChange { Category = category, Item = item, Before = before, After = after, DisplayClass = cls, Text = text });

        private static string Describe(SpecObjective o) => $"{o.Direction} {o.Metric ?? o.Name}, weight {F(o.Weight)}";
        private static string Describe(SpecConstraint c) => $"{c.Kind} {F(c.Limit)}";
        private static string F(float v) => v.ToString("0.######", Inv);
        private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
        private static string? Short(string? hash) => hash == null ? null : hash.Length > 19 ? hash.Substring(0, 19) : hash;

        private static bool NearlyEqual(float a, float b)
            => a == b || Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
    }
}
