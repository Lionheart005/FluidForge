using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Specification
{
    /// <summary>Champion of one specification version, stored so later versions can be compared without old results.</summary>
    public sealed class SpecChampion
    {
        public string Id { get; set; } = "";
        public string? RunStartUtc { get; set; }
        public double Fitness { get; set; }
        public Dictionary<string, double> Objectives { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Constraint name → actual value (for re-checking against another specification's limits).</summary>
        public Dictionary<string, double> ConstraintActuals { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Raw metrics of the champion (objective and constraint metrics only).</summary>
        public Dictionary<string, double> Metrics { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>The two yes/no flags of a change card (plan §2a.2). <c>null</c> = pending / not decidable.</summary>
    public sealed class ChangeCardFlags
    {
        /// <summary>Does the new champion meet the reference requirements?</summary>
        public bool? MeetsReferenceRequirements { get; set; }

        /// <summary>Is the new champion Pareto-dominated by the previous version's champion under the reference objectives?</summary>
        public bool? DominatedByPreviousChampion { get; set; }

        /// <summary><c>Benign</c>, <c>Flagged</c> or <c>Pending</c>.</summary>
        public string Verdict { get; set; } = "Pending";

        public List<string> Notes { get; set; } = new();
    }

    /// <summary>One specification version (<c>v1</c>, <c>v2</c>, …).</summary>
    public sealed class SpecVersionEntry
    {
        public string Version { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string FirstSeenUtc { get; set; } = "";
        public string LastSeenUtc { get; set; } = "";
        public List<string> RunStarts { get; set; } = new();
        public SpecificationSnapshot Snapshot { get; set; } = new();
        public string? PreviousVersion { get; set; }
        public List<SpecChange> ChangesFromPrevious { get; set; } = new();
        public string DisplayClass { get; set; } = SpecDisplayClasses.None;
        public List<SpecChange> ChangesFromReference { get; set; } = new();
        public string ReferenceDisplayClass { get; set; } = SpecDisplayClasses.None;
        public SpecChampion? Champion { get; set; }
        public ChangeCardFlags? Flags { get; set; }

        /// <summary>Approval state at the last run start: <c>Approved</c>, <c>Rejected</c>, <c>Unapproved</c>, <c>Reference</c>.</summary>
        public string ApprovalState { get; set; } = "Unapproved";

        /// <summary>
        /// K2 / E4: unified diff of the evaluator code from <see cref="PreviousVersion"/> to this version, when the
        /// evaluator changed. Projects have no git history (SI-8), so the change card shows this diff.
        /// </summary>
        public string? EvaluatorDiff { get; set; }

        /// <summary>Why <see cref="EvaluatorDiff"/> is missing although the evaluator changed (e.g. older history).</summary>
        public string? EvaluatorDiffNote { get; set; }
    }

    /// <summary>
    /// K2 / E4: evaluator sources of the version that ran last -- kept only to compute the next version's
    /// <see cref="SpecVersionEntry.EvaluatorDiff"/>. Replaced at every run start.
    /// </summary>
    public sealed class EvaluatorSourceState
    {
        public string Version { get; set; } = "";
        public SortedDictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>Non-versioned log line (design-space changes, policy pauses).</summary>
    public sealed class SpecLogEntry
    {
        public string TimestampUtc { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? SpecVersion { get; set; }
        public string Text { get; set; } = "";
    }

    /// <summary>Reference specification currently in force.</summary>
    public sealed class SpecReference
    {
        /// <summary><c>constraints_lock</c>, <c>acknowledged</c> or <c>first-version</c>.</summary>
        public string Source { get; set; } = "first-version";
        public string? SpecVersion { get; set; }
        public string? Fingerprint { get; set; }
        public SpecificationSnapshot? Snapshot { get; set; }
    }

    /// <summary>
    /// Phase 6 (6A.5): <c>spec-history.json</c> in the run's working directory. It survives new runs (only the journal
    /// is archived), so the history spans every run of a project in that directory.
    /// </summary>
    public sealed class SpecHistory
    {
        public const string FileName = "spec-history.json";

        public int SchemaVersion { get; set; } = 1;
        public string Project { get; set; } = "";
        public string SpecChangePolicy { get; set; } = ControlRoom.SpecChangePolicies.Autonomous;
        public SpecReference Reference { get; set; } = new();
        public string? CurrentVersion { get; set; }
        public List<SpecVersionEntry> Versions { get; set; } = new();
        public List<SpecLogEntry> Log { get; set; } = new();
        public RunOutcome? Outcome { get; set; }

        /// <summary>Evaluator sources of <see cref="CurrentVersion"/> (basis of the next evaluator diff).</summary>
        public EvaluatorSourceState? EvaluatorSources { get; set; }

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        public static string PathFor(string workingDirectory) => System.IO.Path.Combine(workingDirectory, FileName);

        public static SpecHistory Load(string workingDirectory)
        {
            string path = PathFor(workingDirectory);
            if (!File.Exists(path)) return new SpecHistory();
            try
            {
                return JsonSerializer.Deserialize<SpecHistory>(File.ReadAllText(path), Options) ?? new SpecHistory();
            }
            catch (JsonException ex)
            {
                // Never lose history silently: keep the unreadable file and start a new one next to it.
                string backup = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                File.Copy(path, backup, overwrite: true);
                SimulationLog.Warning($"[SPEC] {FileName} was unreadable ({ex.Message}); kept as {System.IO.Path.GetFileName(backup)}.");
                return new SpecHistory();
            }
        }

        public void Save(string workingDirectory)
        {
            Directory.CreateDirectory(workingDirectory);
            string path = PathFor(workingDirectory);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
            File.Move(tmp, path, overwrite: true);
        }

        public SpecVersionEntry? Find(string? version)
            => version == null ? null : Versions.FirstOrDefault(v => v.Version == version);

        public SpecVersionEntry? FindByFingerprint(string fingerprint)
            => Versions.FirstOrDefault(v => v.Fingerprint == fingerprint);

        public string NextVersionLabel() => "v" + (Versions.Count + 1).ToString(CultureInfo.InvariantCulture);
    }
}
