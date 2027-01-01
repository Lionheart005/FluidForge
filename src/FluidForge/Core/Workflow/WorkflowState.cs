using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Execution status of a workflow step or the overall workflow.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum WorkflowStepStatus
    {
        Pending,
        Running,
        Completed,
        Failed,
        Skipped,
        PausedForApproval
    }

    /// <summary>
    /// Persisted runtime state for a single step in <c>workflow-state.json</c>.
    /// </summary>
    public class WorkflowStepState
    {
        public string StepId { get; set; } = "";

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WorkflowStepType StepType { get; set; } = WorkflowStepType.Optimize;

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WorkflowStepStatus Status { get; set; } = WorkflowStepStatus.Pending;

        /// <summary>SHA-256 fingerprint of the step's configuration used to validate <c>--resume</c> skipping.</summary>
        public string ConfigHash { get; set; } = "";

        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public int InputCandidateCount { get; set; }
        public int OutputCandidateCount { get; set; }
        public string? CandidatesFile { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// Persisted execution state of a Level-2 workflow (<c>workflow-state.json</c>), supporting <c>--resume</c> and HITL pause/approval.
    /// </summary>
    public class WorkflowState
    {
        public const string DefaultFileName = "workflow-state.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public string WorkflowName { get; set; } = "";
        public string ProjectName { get; set; } = "";
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WorkflowStepStatus OverallStatus { get; set; } = WorkflowStepStatus.Pending;

        public List<WorkflowStepState> Steps { get; set; } = new();

        /// <summary>
        /// WP 7.5.5: resource guard that stopped the workflow resumably (<c>WallTimeLimitExceeded</c>,
        /// <c>DiskLimitExceeded</c>, <c>RamLimitExceeded</c>); cleared when the workflow is resumed.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? StopReason { get; set; }

        /// <summary>WP 7.5.5: detail of <see cref="StopReason"/>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? StopMessage { get; set; }

        /// <summary>WP 7.5.5: cumulative wall time of the workflow in seconds across every session (<c>--resume</c>).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public double? ElapsedWallTimeSeconds { get; set; }

        public WorkflowStepState? FindStep(string stepId)
            => Steps.FirstOrDefault(s => string.Equals(s.StepId, stepId, StringComparison.OrdinalIgnoreCase));

        public void Save(string filePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            UpdatedUtc = DateTime.UtcNow;
            File.WriteAllText(filePath, JsonSerializer.Serialize(this, JsonOptions) + Environment.NewLine);
        }

        public static WorkflowState Load(string filePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"Workflow state file not found: {filePath}", filePath);

            string json = File.ReadAllText(filePath);
            WorkflowState? loaded = JsonSerializer.Deserialize<WorkflowState>(json, JsonOptions);
            if (loaded == null)
                throw new InvalidOperationException($"Failed to deserialize WorkflowState from '{filePath}'.");

            loaded.Steps ??= new List<WorkflowStepState>();
            return loaded;
        }
    }
}
