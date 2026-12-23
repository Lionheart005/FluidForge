using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Serializable representation of a single design candidate exchanged between Level-2 workflow steps.
    /// </summary>
    public class CandidateRecord
    {
        /// <summary>Canonical candidate identifier (e.g. <c>Gen1_Var3</c>).</summary>
        public string CandidateId { get; set; } = "";

        /// <summary>ID of the workflow step that produced or last updated this candidate.</summary>
        public string SourceStepId { get; set; } = "";

        /// <summary>
        /// O9: ID of the upstream step this candidate was merged from via <see cref="WorkflowStepConfig.InputSteps"/>
        /// (<c>null</c> for single-input flows and older records). Survives downstream Select/Transform/Evaluate steps.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OriginStepId { get; set; }

        /// <summary>Originating optimization iteration (1-based).</summary>
        public int Iteration { get; set; }

        /// <summary>Originating variant index within the iteration (1-based).</summary>
        public int Variant { get; set; }

        /// <summary>Scalarized fitness score.</summary>
        public float Fitness { get; set; }

        /// <summary>True when all evaluated constraints are satisfied.</summary>
        public bool Feasible { get; set; } = true;

        /// <summary>True when this candidate lies on the non-dominated Pareto front.</summary>
        public bool ParetoOptimal { get; set; }

        /// <summary>True when simulation or evaluation failed.</summary>
        public bool SimulationFailed { get; set; }

        /// <summary>Fidelity level at which this candidate was evaluated.</summary>
        public string FidelityLevel { get; set; } = FidelityLevels.High;

        /// <summary>Active design parameters.</summary>
        public Dictionary<string, float> Parameters { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Passive simulation and geometry metrics.</summary>
        public Dictionary<string, float> Metrics { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Raw physical objectives.</summary>
        public List<ObjectiveValue> Objectives { get; set; } = new();

        /// <summary>Evaluated pre-solve and post-solve constraints.</summary>
        public List<ConstraintEvaluation> Constraints { get; set; } = new();

        /// <summary>Named artifact file paths (e.g. <c>geometry.primary</c>, <c>geometry.solid</c>, <c>case.cfd</c>).</summary>
        public Dictionary<string, string> Artifacts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Additional step-specific string metadata.</summary>
        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Converts a <see cref="ModelRecord"/> from a Level-1 <see cref="WorkflowController"/> run into a <see cref="CandidateRecord"/>.
        /// </summary>
        public static CandidateRecord FromModelRecord(ModelRecord record, string sourceStepId, bool paretoOptimal = false)
        {
            ArgumentNullException.ThrowIfNull(record);

            var artifacts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(record.StlPath))
                artifacts[OutputConventions.PrimaryGeometryArtifactKey] = record.StlPath;
            foreach (var kvp in record.Artifacts)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    artifacts[kvp.Key] = kvp.Value;
            }

            return new CandidateRecord
            {
                CandidateId = $"Gen{record.Iteration}_Var{record.Variant}",
                SourceStepId = sourceStepId ?? string.Empty,
                Iteration = record.Iteration,
                Variant = record.Variant,
                Fitness = record.Fitness,
                Feasible = record.Feasible && !record.SimulationFailed && !record.Disqualified,
                ParetoOptimal = paretoOptimal,
                SimulationFailed = record.SimulationFailed,
                FidelityLevel = string.IsNullOrWhiteSpace(record.FidelityLevel) ? FidelityLevels.High : record.FidelityLevel,
                Parameters = new Dictionary<string, float>(record.ActiveParameters, StringComparer.Ordinal),
                Metrics = new Dictionary<string, float>(record.PassiveParameters, StringComparer.Ordinal),
                Objectives = record.Objectives.ToList(),
                Constraints = record.Constraints.ToList(),
                Artifacts = artifacts
            };
        }

        /// <summary>Creates a deep copy so downstream steps can mutate artifacts/metrics without aliasing upstream collections.</summary>
        public CandidateRecord Clone()
        {
            return new CandidateRecord
            {
                CandidateId = CandidateId,
                SourceStepId = SourceStepId,
                OriginStepId = OriginStepId,
                Iteration = Iteration,
                Variant = Variant,
                Fitness = Fitness,
                Feasible = Feasible,
                ParetoOptimal = ParetoOptimal,
                SimulationFailed = SimulationFailed,
                FidelityLevel = FidelityLevel,
                Parameters = new Dictionary<string, float>(Parameters, StringComparer.Ordinal),
                Metrics = new Dictionary<string, float>(Metrics, StringComparer.Ordinal),
                Objectives = Objectives.ToList(),
                Constraints = Constraints.ToList(),
                Artifacts = new Dictionary<string, string>(Artifacts, StringComparer.OrdinalIgnoreCase),
                Metadata = new Dictionary<string, string>(Metadata, StringComparer.OrdinalIgnoreCase)
            };
        }
    }

    /// <summary>
    /// Persisted collection of <see cref="CandidateRecord"/> items produced by a workflow step (<c>candidates.json</c>).
    /// </summary>
    public class CandidateCollection
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>ID of the workflow step that produced this collection.</summary>
        public string StepId { get; set; } = "";

        /// <summary>Step type name (e.g. <c>Optimize</c>, <c>Select</c>, <c>Transform</c>).</summary>
        public string StepType { get; set; } = "";

        /// <summary>UTC timestamp when this collection was written.</summary>
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Optional human-in-the-loop approval flag.</summary>
        public bool Approved { get; set; }

        /// <summary>Ordered list of candidates.</summary>
        public List<CandidateRecord> Candidates { get; set; } = new();

        /// <summary>Creates a <see cref="CandidateCollection"/> from a list of <see cref="ModelRecord"/>s, computing Pareto optimality.</summary>
        public static CandidateCollection FromModelRecords(string stepId, string stepType, IReadOnlyList<ModelRecord> records)
        {
            var collection = new CandidateCollection
            {
                StepId = stepId ?? string.Empty,
                StepType = stepType ?? string.Empty,
                GeneratedUtc = DateTime.UtcNow
            };

            if (records == null || records.Count == 0)
                return collection;

            bool[] paretoMask = ParetoFrontCalculator.ComputeParetoMask(records);
            for (int i = 0; i < records.Count; i++)
            {
                collection.Candidates.Add(CandidateRecord.FromModelRecord(records[i], stepId ?? string.Empty, paretoMask[i]));
            }

            return collection;
        }

        /// <summary>Serializes this collection to disk as indented JSON.</summary>
        public void Save(string filePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(filePath, JsonSerializer.Serialize(this, JsonOptions) + Environment.NewLine);
        }

        /// <summary>Loads a <see cref="CandidateCollection"/> from disk.</summary>
        public static CandidateCollection Load(string filePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"Candidate collection not found: {filePath}", filePath);

            string json = File.ReadAllText(filePath);
            CandidateCollection? loaded = JsonSerializer.Deserialize<CandidateCollection>(json, JsonOptions);
            if (loaded == null)
                throw new InvalidOperationException($"Failed to deserialize CandidateCollection from '{filePath}'.");

            loaded.Candidates ??= new List<CandidateRecord>();
            return loaded;
        }
    }
}
