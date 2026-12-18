using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Core.Specification
{
    /// <summary>
    /// Phase 6 (6A.5): specification versioning for one run (one working directory).
    /// <list type="bullet">
    ///   <item><see cref="Start"/> fingerprints the specification in effect, registers it in <c>spec-history.json</c>
    ///   (new version + deterministic diff and display class, or the existing version), and decides the approval state.</item>
    ///   <item>Every evaluated record is stamped with <see cref="Version"/> (<c>SpecVersion</c> column).</item>
    ///   <item><see cref="BeforeEvaluation"/> enforces <c>SpecChangePolicy</c>.</item>
    ///   <item><see cref="Update"/> (each iteration and at the end) adds observed objectives/constraints, the version's
    ///   champion, the change-card flags and the honest outcome, and returns the outcome for <c>diagnose.json</c>.</item>
    /// </list>
    /// Without a <c>.control-room/</c> folder the behavior is pre-Phase-6 compatible: <c>Autonomous</c>, no baseline,
    /// reference = first version.
    /// </summary>
    public sealed class SpecTracker
    {
        private readonly string _workingDirectory;
        private readonly SpecHistory _history;
        private readonly SpecVersionEntry _entry;
        private readonly SpecApprovalGate _gate;
        private readonly ConstraintsLock? _lock;
        private readonly ProjectBrief? _brief;
        private readonly ProjectContext _context;

        public string Version => _entry.Version;
        public string Fingerprint => _entry.Fingerprint;
        public string Policy => _history.SpecChangePolicy;
        public SpecHistory History => _history;
        public SpecVersionEntry Entry => _entry;
        public SpecApprovalGate Gate => _gate;

        private SpecTracker(ProjectContext context, string workingDirectory, SpecHistory history, SpecVersionEntry entry,
            SpecApprovalGate gate, ConstraintsLock? lockFile, ProjectBrief? brief)
        {
            _context = context;
            _workingDirectory = workingDirectory;
            _history = history;
            _entry = entry;
            _gate = gate;
            _lock = lockFile;
            _brief = brief;
        }

        /// <summary>Registers the specification in effect. <paramref name="sleep"/> is injectable for tests.</summary>
        public static SpecTracker Start(
            ProjectContext context, string workingDirectory, string? workflowFile = null,
            Action<TimeSpan>? sleep = null, TimeSpan? pollInterval = null, DateTime? nowUtc = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            string now = (nowUtc ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            ConstraintsLock? lockFile = ControlRoomFiles.TryReadLock(context.ProjectDirectory);
            ProjectBrief? brief = ControlRoomFiles.TryReadBrief(context.ProjectDirectory);
            string policy = (lockFile?.SpecChangePolicy ?? brief?.SpecChangePolicy ?? SpecChangePolicies.Autonomous).Trim();
            if (!SpecChangePolicies.IsValid(policy))
                throw new InvalidOperationException($"[CONTROL-ROOM] SpecChangePolicy '{policy}' is invalid (expected Autonomous or ApprovalRequired).");
            policy = SpecChangePolicies.IsApprovalRequired(policy) ? SpecChangePolicies.ApprovalRequired : SpecChangePolicies.Autonomous;

            SpecificationSnapshot snapshot = SpecificationFingerprinter.Build(context, workflowFile);
            SpecHistory history = SpecHistory.Load(workingDirectory);
            var evaluatorSources = context.ProjectDirectory != null && System.IO.Directory.Exists(context.ProjectDirectory)
                ? SpecificationFingerprinter.ReadEvaluatorSources(context.ProjectDirectory)
                : new SortedDictionary<string, string>(StringComparer.Ordinal);
            history.Project = context.Name;
            history.SpecChangePolicy = policy;

            SpecVersionEntry? entry = history.FindByFingerprint(snapshot.Fingerprint);
            SpecVersionEntry? previous = history.Find(history.CurrentVersion);
            if (entry == null)
            {
                entry = new SpecVersionEntry
                {
                    Version = history.NextVersionLabel(),
                    Fingerprint = snapshot.Fingerprint,
                    FirstSeenUtc = now,
                    Snapshot = snapshot,
                    PreviousVersion = previous?.Version
                };
                if (previous != null)
                {
                    entry.ChangesFromPrevious = SpecificationDiff.Compare(WithObserved(previous.Snapshot), snapshot);
                    entry.DisplayClass = SpecDisplayClasses.Max(entry.ChangesFromPrevious.Select(c => c.DisplayClass));
                    if (previous.Snapshot.EvaluatorCodeHash != snapshot.EvaluatorCodeHash)
                    {
                        if (history.EvaluatorSources != null && history.EvaluatorSources.Version == previous.Version)
                            entry.EvaluatorDiff = EvaluatorDiff.Compute(history.EvaluatorSources.Files, evaluatorSources);
                        else
                            entry.EvaluatorDiffNote = $"The evaluator sources of {previous.Version} were not recorded (history from an older FluidForge version); no diff available.";
                    }
                }
                history.Versions.Add(entry);
            }
            else
            {
                if (entry.Snapshot.DesignSpaceHash != snapshot.DesignSpaceHash)
                {
                    history.Log.Add(new SpecLogEntry
                    {
                        TimestampUtc = now,
                        Kind = "DesignSpaceChanged",
                        SpecVersion = entry.Version,
                        Text = "Design space changed (parameters, bounds or geometry code); not a specification change."
                    });
                }
                // Keep observed objectives/constraints of earlier runs of this version; refresh the file-based parts.
                snapshot.Objectives = snapshot.ObjectivesSource == "None" ? entry.Snapshot.Objectives : snapshot.Objectives;
                snapshot.ObjectivesSource = snapshot.ObjectivesSource == "None" ? entry.Snapshot.ObjectivesSource : snapshot.ObjectivesSource;
                snapshot.Constraints = snapshot.ConstraintsSource == "None" ? entry.Snapshot.Constraints : snapshot.Constraints;
                snapshot.ConstraintsSource = snapshot.ConstraintsSource == "None" ? entry.Snapshot.ConstraintsSource : snapshot.ConstraintsSource;
                entry.Snapshot = snapshot;
            }
            entry.LastSeenUtc = now;
            entry.RunStarts.Add(now);
            history.CurrentVersion = entry.Version;
            // Only the sources of the version that runs now are kept: the basis of the next version's diff (E4).
            history.EvaluatorSources = new EvaluatorSourceState { Version = entry.Version, Files = evaluatorSources };

            ResolveReference(history, lockFile, context.ProjectDirectory);
            RefreshReferenceDiff(history, entry);

            SpecApprovalState decision = SpecApprovalGate.StateOf(context.ProjectDirectory, entry.Fingerprint);
            bool isReference = history.Reference.Fingerprint == entry.Fingerprint;
            // The signed-off brief approves the agent's first implementation of it, as long as nothing comparable
            // deviates from the brief. Every later version needs an explicit decision under ApprovalRequired.
            bool matchesBrief = history.Reference.Source == "constraints_lock"
                                && history.Versions.Count == 1
                                && entry.ChangesFromReference.All(c => c.DisplayClass == SpecDisplayClasses.LoggedOnly);
            bool firstWithoutLock = lockFile == null && history.Versions.Count == 1;
            entry.ApprovalState = decision == SpecApprovalState.Rejected ? "Rejected"
                : isReference ? "Reference"
                : decision == SpecApprovalState.Approved ? "Approved"
                : matchesBrief ? "MatchesBrief"
                : firstWithoutLock ? "FirstVersion"
                : "Unapproved";
            bool approved = entry.ApprovalState is "Reference" or "Approved" or "MatchesBrief" or "FirstVersion";

            var gate = new SpecApprovalGate(context.ProjectDirectory, workingDirectory, entry.Fingerprint, entry.Version, policy,
                approved, sleep, pollInterval);

            history.Save(workingDirectory);

            var tracker = new SpecTracker(context, workingDirectory, history, entry, gate, lockFile, brief);
            tracker.PrintStartSummary();
            return tracker;
        }

        private void PrintStartSummary()
        {
            string changes = _entry.ChangesFromPrevious.Count == 0
                ? "no change from the previous version"
                : $"{_entry.ChangesFromPrevious.Count} change(s) from {_entry.PreviousVersion}, class {_entry.DisplayClass}";
            Console.WriteLine($"[SPEC] Specification {_entry.Version} ({_entry.Fingerprint.Substring(0, Math.Min(19, _entry.Fingerprint.Length))}): {changes}; "
                              + $"reference {_history.Reference.Source}{(_history.Reference.SpecVersion != null ? " " + _history.Reference.SpecVersion : "")}; "
                              + $"policy {_history.SpecChangePolicy}; approval {_entry.ApprovalState}.");
            foreach (SpecChange c in _entry.ChangesFromPrevious.Where(c => c.DisplayClass != SpecDisplayClasses.LoggedOnly))
                Console.WriteLine($"[SPEC]   {c.DisplayClass}: {c.Text}");
        }

        /// <summary>Reference = last acknowledged known version, else the signed-off lock, else the first version.</summary>
        private static void ResolveReference(SpecHistory history, ConstraintsLock? lockFile, string? projectDirectory)
        {
            var known = history.Versions.ToDictionary(v => v.Fingerprint, StringComparer.Ordinal);
            SpecApproval? ack = ControlRoomFiles.ReadApprovals(projectDirectory).Decisions
                .LastOrDefault(d => string.Equals(d.Decision, ApprovalDecisions.Acknowledge, StringComparison.OrdinalIgnoreCase) && known.ContainsKey(d.Fingerprint));
            if (ack != null)
            {
                SpecVersionEntry v = known[ack.Fingerprint];
                history.Reference = new SpecReference { Source = "acknowledged", SpecVersion = v.Version, Fingerprint = v.Fingerprint, Snapshot = null };
                return;
            }
            if (lockFile != null)
            {
                SpecificationSnapshot s = SpecificationDiff.FromLock(lockFile);
                history.Reference = new SpecReference { Source = "constraints_lock", Fingerprint = s.Fingerprint, Snapshot = s };
                return;
            }
            SpecVersionEntry first = history.Versions[0];
            history.Reference = new SpecReference { Source = "first-version", SpecVersion = first.Version, Fingerprint = first.Fingerprint, Snapshot = null };
        }

        /// <summary>Reference snapshot (lock snapshot, or the referenced version's snapshot incl. observed definitions).</summary>
        private static SpecificationSnapshot ReferenceSnapshot(SpecHistory history)
            => history.Reference.Snapshot
               ?? WithObserved(history.Find(history.Reference.SpecVersion)?.Snapshot ?? new SpecificationSnapshot());

        private static void RefreshReferenceDiff(SpecHistory history, SpecVersionEntry entry)
        {
            SpecificationSnapshot reference = ReferenceSnapshot(history);
            entry.ChangesFromReference = history.Reference.Fingerprint == entry.Fingerprint
                ? new List<SpecChange>()
                : SpecificationDiff.Compare(reference, entry.Snapshot, includeDesignSpace: false);
            entry.ReferenceDisplayClass = SpecDisplayClasses.Max(entry.ChangesFromReference.Select(c => c.DisplayClass));
        }

        private static SpecificationSnapshot WithObserved(SpecificationSnapshot s) => s;

        /// <summary>Called before every evaluation (variant). Pauses under <c>ApprovalRequired</c> until approved.</summary>
        public void BeforeEvaluation() => _gate.WaitIfRequired();

        /// <summary>Baseline parameters (run 0) from the lock/brief, or <c>null</c> when no baseline is configured.</summary>
        public Dictionary<string, float>? ResolveBaseline(ProjectConfig project)
        {
            BaselineSpec? spec = _lock?.Baseline ?? _brief?.Baseline;
            if (spec == null) return null;
            string mode = (spec.Mode ?? BaselineModes.None).Trim();
            if (mode.Equals(BaselineModes.None, StringComparison.OrdinalIgnoreCase)) return null;
            var parameters = new Dictionary<string, float>(project.BaseParameters);
            if (mode.Equals(BaselineModes.Parameters, StringComparison.OrdinalIgnoreCase))
                foreach (var kv in spec.Parameters) parameters[kv.Key] = kv.Value;
            else if (!mode.Equals(BaselineModes.Nominal, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"[CONTROL-ROOM] Baseline.Mode '{spec.Mode}' is invalid (expected None, Nominal or Parameters).");
            return parameters;
        }

        /// <summary>
        /// Updates observed definitions, the version champion, change-card flags and the outcome; saves
        /// <c>spec-history.json</c> and returns the outcome as JSON for <c>diagnose.json</c>. Never throws on I/O.
        /// </summary>
        public JsonObject? Update(SimulationContext simulation)
        {
            try
            {
                List<ModelRecord> mine = simulation.History.Where(r => r.SpecVersion == _entry.Version).ToList();
                ApplyObserved(_entry.Snapshot, mine);

                SpecVersionEntry? previous = _history.Find(_entry.PreviousVersion);
                if (previous != null)
                {
                    _entry.ChangesFromPrevious = SpecificationDiff.Compare(previous.Snapshot, _entry.Snapshot);
                    _entry.DisplayClass = SpecDisplayClasses.Max(_entry.ChangesFromPrevious.Select(c => c.DisplayClass));
                }
                RefreshReferenceDiff(_history, _entry);

                SpecificationSnapshot reference = ReferenceSnapshot(_history);
                List<SpecObjective> refObjectives = reference.Objectives.Count > 0 ? reference.Objectives : _entry.Snapshot.Objectives;
                List<SpecConstraint> refConstraints = reference.ConstraintsSource != "None" ? reference.Constraints : _entry.Snapshot.Constraints;

                // Only a valid evaluation can be a version's champion: a failed or infeasible "best" record would
                // otherwise make the change card claim that it meets the reference requirements.
                ModelRecord? champion = WorkflowController.SelectBestRecord(mine.Where(r => !OutcomeClassifier.IsBaseline(r) && DiagnoseWriter.IsValid(r)));
                _entry.Champion = champion == null ? null : ToChampion(champion, refObjectives, refConstraints);
                _entry.Flags = ComputeFlags(_entry, previous, refObjectives, refConstraints);

                double floor = (_lock?.Baseline ?? _brief?.Baseline)?.MinSignificantImprovement ?? 0f;
                RunOutcome outcome = OutcomeClassifier.Classify(mine, refObjectives, refConstraints, DocumentedAccuracyFor, floor);
                outcome.ReferenceSource = _history.Reference.Source;
                outcome.ReferenceSpecVersion = _history.Reference.SpecVersion;
                _history.Outcome = outcome;

                _history.Save(_workingDirectory);

                JsonObject result = JsonSerializer.SerializeToNode(outcome)!.AsObject();
                result["SpecVersion"] = _entry.Version;
                result["SpecChangePolicy"] = _history.SpecChangePolicy;
                result["ApprovalState"] = _entry.ApprovalState;
                result["ChangeCardVerdict"] = _entry.Flags?.Verdict;
                return result;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                SimulationLog.Warning($"[SPEC] Could not update {SpecHistory.FileName}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Documented discretization accuracy of the preset that produced <paramref name="metric"/>.</summary>
        private double? DocumentedAccuracyFor(string metric)
        {
            string? preset = null;
            foreach (StageConfigDto stage in _context.Simulation.Stages ?? new List<StageConfigDto>())
            {
                string prefix = string.IsNullOrWhiteSpace(stage.MetricPrefix) ? stage.Id : stage.MetricPrefix!;
                if (!string.IsNullOrWhiteSpace(prefix) && metric.StartsWith(prefix.TrimEnd('_') + "_", StringComparison.Ordinal))
                {
                    preset = string.IsNullOrWhiteSpace(stage.Preset) ? _context.Simulation.Preset : stage.Preset;
                    break;
                }
            }
            if (preset == null && (_context.Simulation.Stages == null || _context.Simulation.Stages.Count <= 1))
                preset = _context.Simulation.Stages?.FirstOrDefault()?.Preset ?? _context.Simulation.Preset;
            return PresetAccuracy.DocumentedRelativeAccuracy(preset);
        }

        /// <summary>Objectives / constraints taken from evaluated records when the project declares none as data.</summary>
        public static void ApplyObserved(SpecificationSnapshot snapshot, IEnumerable<ModelRecord> records)
        {
            ModelRecord? withObjectives = records.FirstOrDefault(r => r.Objectives.Count > 0);
            if (snapshot.ObjectivesSource != "Declared" && withObjectives != null)
            {
                snapshot.ObjectivesSource = "Observed";
                snapshot.Objectives = withObjectives.Objectives.Select(o => new SpecObjective
                {
                    Name = o.Name,
                    Direction = o.Direction.ToString(),
                    Weight = o.Weight
                }).OrderBy(o => o.Name, StringComparer.Ordinal).ToList();
            }

            ModelRecord? withConstraints = records.FirstOrDefault(r => r.Constraints.Any(c => !c.IsPreSolve && !c.IsGate));
            if (snapshot.ConstraintsSource != "Declared" && withConstraints != null)
            {
                snapshot.ConstraintsSource = "Observed";
                snapshot.Constraints = withConstraints.Constraints.Where(c => !c.IsPreSolve && !c.IsGate)
                    .Select(c => new SpecConstraint { Name = c.Name, Kind = InferKind(c), Limit = c.Limit })
                    .OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
            }
        }

        /// <summary><c>AtMost</c> when <c>margin = limit − actual</c>, else <c>AtLeast</c> (<see cref="ConstraintEvaluation"/> convention).</summary>
        public static string InferKind(ConstraintEvaluation c)
        {
            if (!float.IsFinite(c.ActualValue) || !float.IsFinite(c.Limit) || !float.IsFinite(c.Margin)) return "AtMost";
            double atMost = Math.Abs(c.Margin - (c.Limit - c.ActualValue));
            double atLeast = Math.Abs(c.Margin - (c.ActualValue - c.Limit));
            return atLeast < atMost ? "AtLeast" : "AtMost";
        }

        private static SpecChampion ToChampion(ModelRecord r, List<SpecObjective> objectives, List<SpecConstraint> constraints)
        {
            var c = new SpecChampion { Id = $"Gen{r.Iteration}_Var{r.Variant}", Fitness = r.Fitness };
            foreach (ObjectiveValue o in r.Objectives.Where(o => float.IsFinite(o.Value))) c.Objectives[o.Name] = o.Value;
            foreach (SpecObjective ro in objectives)
            {
                double? v = OutcomeClassifier.ObjectiveValue(r, ro);
                if (v.HasValue) c.Objectives[ro.Name] = v.Value;
            }
            foreach (ConstraintEvaluation ce in r.Constraints.Where(x => float.IsFinite(x.ActualValue) && !x.IsPreSolve))
                c.ConstraintActuals[ce.Name] = ce.ActualValue;
            foreach (SpecConstraint rc in constraints)
            {
                double? v = OutcomeClassifier.ConstraintActual(r, rc);
                if (v.HasValue) c.ConstraintActuals[rc.Name] = v.Value;
            }
            return c;
        }

        /// <summary>Change-card flags (plan §2a.2).</summary>
        public static ChangeCardFlags ComputeFlags(
            SpecVersionEntry entry, SpecVersionEntry? previous, IReadOnlyList<SpecObjective> refObjectives, IReadOnlyList<SpecConstraint> refConstraints)
        {
            var flags = new ChangeCardFlags();
            SpecChampion? now = entry.Champion;
            if (now == null)
            {
                flags.Notes.Add("No valid evaluation under this specification version yet: nothing to compare.");
                return flags;
            }

            // A reference built from the brief knows no load cases or gates, so setup changes against the previous
            // version count as well (conservative: the champion's metrics were computed under a different setup).
            bool setupDiffers = entry.ChangesFromReference.Concat(entry.ChangesFromPrevious)
                .Any(c => c.Category is "Setup" or "Preset" or "GateThreshold" or "PresetOverride");
            bool? meets = true;
            foreach (SpecConstraint rc in refConstraints.Where(c => !c.IsGate))
            {
                if (!now.ConstraintActuals.TryGetValue(rc.Name, out double actual)) { meets = null; flags.Notes.Add($"Champion has no value for reference constraint {rc.Name}."); break; }
                bool ok = rc.Kind == "AtLeast" ? actual >= rc.Limit : actual <= rc.Limit;
                if (!ok) { meets = false; flags.Notes.Add($"Champion violates reference constraint {rc.Name} ({rc.Kind} {rc.Limit.ToString("0.###", CultureInfo.InvariantCulture)}, actual {actual.ToString("0.###", CultureInfo.InvariantCulture)})."); }
            }
            if (setupDiffers && meets != false)
            {
                meets = null;
                flags.Notes.Add("Setup, preset or gates differ from the reference: whether the champion meets the reference requirements can only be decided by re-evaluating it under the reference setup. FluidForge does not do that automatically yet (known limitation, docs/control-room.md), so this flag stays pending.");
            }
            flags.MeetsReferenceRequirements = meets;

            SpecChampion? before = previous?.Champion;
            if (previous == null)
            {
                flags.DominatedByPreviousChampion = false;
                flags.Notes.Add("First specification version: nothing to compare with.");
            }
            else if (before == null || refObjectives.Count == 0)
            {
                flags.DominatedByPreviousChampion = null;
                flags.Notes.Add($"No champion of {previous.Version} stored: dominance cannot be decided.");
            }
            else
            {
                bool allNoWorse = true, anyBetter = false, decidable = true;
                foreach (SpecObjective ro in refObjectives)
                {
                    if (!before.Objectives.TryGetValue(ro.Name, out double b) || !now.Objectives.TryGetValue(ro.Name, out double n)) { decidable = false; break; }
                    bool minimize = !string.Equals(ro.Direction, "Maximize", StringComparison.OrdinalIgnoreCase);
                    bool beforeBetter = minimize ? b < n : b > n;
                    bool beforeWorse = minimize ? b > n : b < n;
                    if (beforeWorse) allNoWorse = false;
                    if (beforeBetter) anyBetter = true;
                }
                flags.DominatedByPreviousChampion = decidable ? allNoWorse && anyBetter : null;
                if (!decidable) flags.Notes.Add("Reference objectives missing for one of the champions.");
            }

            flags.Verdict = flags.MeetsReferenceRequirements == false || flags.DominatedByPreviousChampion == true ? "Flagged"
                : flags.MeetsReferenceRequirements == true && flags.DominatedByPreviousChampion == false ? "Benign"
                : "Pending";
            return flags;
        }
    }

    /// <summary>
    /// Documented relative accuracy per preset tier from the Phase 5.1 verification. FEM:
    /// <c>FemBenchmarkSuite.ToleranceFor</c> (2 % / 5 % / 15 %), kept identical by a unit test. CFD presets have no
    /// documented single accuracy number in Phase 5.1, so <c>null</c> is returned and the outcome says so.
    /// </summary>
    public static class PresetAccuracy
    {
        public static double? DocumentedRelativeAccuracy(string? preset)
        {
            if (string.IsNullOrWhiteSpace(preset) || !preset.Trim().StartsWith("Fem", StringComparison.OrdinalIgnoreCase)) return null;
            string p = SimulationPresets.CanonicalName(preset.Trim());
            if (p.EndsWith("StandardFine", StringComparison.OrdinalIgnoreCase)) return 0.02;
            if (p.EndsWith("Medium", StringComparison.OrdinalIgnoreCase)) return 0.05;
            return 0.15;
        }
    }
}
