using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Nested Level-1 solver stage metadata within a <see cref="WorkflowGraphNode"/>.
    /// </summary>
    public sealed class WorkflowGraphStageNode
    {
        public string Id { get; set; } = "";
        public string Solver { get; set; } = "";
        public string MetricPrefix { get; set; } = "";
        public float? RefinementFactorMultiplier { get; set; }
        public float? RefinementFactorOverride { get; set; }
        public string? ReuseMeshFromStageId { get; set; }
        public string InputGeometry { get; set; } = OutputConventions.PrimaryGeometryArtifactKey;
        public string? InputField { get; set; }
        public bool HasGate { get; set; }
        public int GateConstraintCount { get; set; }
        public bool Calibrate { get; set; }
    }

    /// <summary>
    /// Single node in a <see cref="WorkflowGraphManifest"/> representing a Level-2 step.
    /// </summary>
    public sealed class WorkflowGraphNode
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string Summary { get; set; } = "";
        public bool PauseForApproval { get; set; }
        public List<WorkflowGraphStageNode> Stages { get; set; } = new();
    }

    /// <summary>
    /// Directed edge between nodes or stages in a <see cref="WorkflowGraphManifest"/>.
    /// </summary>
    public sealed class WorkflowGraphEdge
    {
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public string Kind { get; set; } = "candidates";
        public string? Label { get; set; }
    }

    /// <summary>
    /// Describes how a downstream workflow consumer constrains <see cref="IArtifactPinRegistry.DownstreamRequiredTopK"/>
    /// for an upstream <see cref="WorkflowStepType.Optimize"/> step.
    /// </summary>
    public sealed class JanitorPinBoundary
    {
        public string OptimizeStepId { get; set; } = "";
        public string DownstreamStepId { get; set; } = "";
        public int RequiredTopK { get; set; }
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// Machine-readable workflow DAG manifest written to <c>workflow-graph.json</c>.
    /// </summary>
    public sealed class WorkflowGraphManifest
    {
        public const string DefaultFileName = "workflow-graph.json";

        public string WorkflowName { get; set; } = "";
        public string ProjectName { get; set; } = "";
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
        public string PresetName { get; set; } = "";
        public List<PresetOverrideSummary> PresetOverrides { get; set; } = new();
        public List<WorkflowGraphNode> Nodes { get; set; } = new();
        public List<WorkflowGraphEdge> Edges { get; set; } = new();
        public List<JanitorPinBoundary> JanitorPinBoundaries { get; set; } = new();
    }

    /// <summary>
    /// Builds and renders <see cref="WorkflowGraphManifest"/> in ASCII, Mermaid, and JSON formats.
    /// </summary>
    public static class WorkflowGraphExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>
        /// Computes janitor pin boundaries for every <see cref="WorkflowStepType.Optimize"/> step
        /// based on all direct downstream consumers in <paramref name="workflow"/>.
        /// </summary>
        public static List<JanitorPinBoundary> ComputePinBoundaries(WorkflowConfig workflow)
        {
            ArgumentNullException.ThrowIfNull(workflow);
            var boundaries = new List<JanitorPinBoundary>();

            var optimizeIds = workflow.Steps
                .Where(s => s != null && s.Type == WorkflowStepType.Optimize && !string.IsNullOrWhiteSpace(s.Id))
                .Select(s => s.Id.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (WorkflowStepConfig consumer in workflow.Steps)
            {
                if (consumer == null || string.IsNullOrWhiteSpace(consumer.Id)) continue;

                IReadOnlyList<string> inputIds = WorkflowValidator.GetInputStepIds(consumer);
                IReadOnlyList<string> upstreamIds = inputIds.Count > 0
                    ? inputIds
                    : (!string.IsNullOrWhiteSpace(consumer.SeedFromStep) ? new[] { consumer.SeedFromStep.Trim() } : Array.Empty<string>());

                foreach (string upstreamId in upstreamIds)
                {
                if (string.IsNullOrEmpty(upstreamId) || !optimizeIds.Contains(upstreamId))
                    continue;

                int requiredTopK;
                string reason;

                if (consumer.Type == WorkflowStepType.Select)
                {
                    string strategy = string.IsNullOrWhiteSpace(consumer.Strategy) ? "TopK" : consumer.Strategy.Trim();
                    if (consumer.PauseForApproval)
                    {
                        requiredTopK = int.MaxValue;
                        reason = $"Select '{consumer.Id}' has PauseForApproval=true (all candidates preserved until approval)";
                    }
                    else if (strategy.Equals("ParetoFront", StringComparison.OrdinalIgnoreCase)
                             || strategy.Equals("ExplicitIds", StringComparison.OrdinalIgnoreCase)
                             // DiverseTopK may pick candidates below the fitness top-Count (O9).
                             || strategy.Equals("DiverseTopK", StringComparison.OrdinalIgnoreCase))
                    {
                        requiredTopK = int.MaxValue;
                        reason = $"Select '{consumer.Id}' uses {strategy} (pin all eligible candidates)";
                    }
                    else
                    {
                        requiredTopK = Math.Max(1, consumer.Count);
                        reason = $"Select '{consumer.Id}' uses {strategy} (Count={requiredTopK})";
                    }
                }
                else if (consumer.Type == WorkflowStepType.Optimize && !string.IsNullOrWhiteSpace(consumer.SeedFromStep))
                {
                    requiredTopK = consumer.WarmStartTopK > 0 ? consumer.WarmStartTopK : int.MaxValue;
                    reason = $"Optimize '{consumer.Id}' warm-starts from '{upstreamId}' (WarmStartTopK={requiredTopK})";
                }
                else
                {
                    requiredTopK = int.MaxValue;
                    reason = $"Direct downstream {consumer.Type} step '{consumer.Id}' consumes candidates from '{upstreamId}'";
                }

                boundaries.Add(new JanitorPinBoundary
                {
                    OptimizeStepId = upstreamId,
                    DownstreamStepId = consumer.Id.Trim(),
                    RequiredTopK = requiredTopK,
                    Reason = reason
                });
                }
            }

            return boundaries;
        }

        /// <summary>
        /// Builds a <see cref="WorkflowGraphManifest"/> from a <see cref="WorkflowConfig"/> and <see cref="ProjectContext"/>.
        /// </summary>
        public static WorkflowGraphManifest BuildManifest(
            WorkflowConfig workflow,
            ProjectContext context,
            WorkflowValidationResult? validation = null)
        {
            ArgumentNullException.ThrowIfNull(workflow);
            ArgumentNullException.ThrowIfNull(context);

            var manifest = new WorkflowGraphManifest
            {
                WorkflowName = string.IsNullOrWhiteSpace(workflow.WorkflowName) ? context.Name : workflow.WorkflowName,
                ProjectName = context.Name,
                GeneratedUtc = DateTime.UtcNow,
                PresetName = context.Simulation.Preset ?? string.Empty,
                PresetOverrides = validation != null
                    ? validation.PresetOverrides.ToList()
                    : WorkflowValidator.CollectPresetOverrides(context),
                JanitorPinBoundaries = ComputePinBoundaries(workflow)
            };

            IReadOnlyList<WorkflowStepConfig> orderedSteps = validation != null && validation.TopologicalOrder.Count == workflow.Steps.Count
                ? validation.TopologicalOrder
                : workflow.Steps;

            foreach (WorkflowStepConfig step in orderedSteps)
            {
                if (step == null) continue;
                string stepId = (step.Id ?? string.Empty).Trim();

                var node = new WorkflowGraphNode
                {
                    Id = stepId,
                    Type = step.Type.ToString(),
                    Summary = BuildStepSummary(step, context),
                    PauseForApproval = step.PauseForApproval
                };

                List<StageConfigDto>? stages = step.Stages ?? (step.Type == WorkflowStepType.Optimize ? context.Simulation.Stages : null);
                if (stages != null)
                {
                    foreach (StageConfigDto s in stages)
                    {
                        if (s == null) continue;
                        string stageId = (s.Id ?? string.Empty).Trim();
                        string prefix = s.MetricPrefix ?? (string.IsNullOrEmpty(stageId) ? "" : $"{stageId}_");

                        node.Stages.Add(new WorkflowGraphStageNode
                        {
                            Id = stageId,
                            Solver = s.Solver ?? "",
                            MetricPrefix = prefix,
                            RefinementFactorMultiplier = s.RefinementFactorMultiplier,
                            RefinementFactorOverride = s.RefinementFactorOverride,
                            ReuseMeshFromStageId = s.ReuseMeshFromStageId,
                            InputGeometry = string.IsNullOrWhiteSpace(s.InputGeometry)
                                ? OutputConventions.PrimaryGeometryArtifactKey
                                : s.InputGeometry.Trim(),
                            InputField = s.InputField,
                            HasGate = s.Gate != null && (s.Gate.RequireConstraints.Count > 0 || s.Gate.AbortOnStageFailure),
                            GateConstraintCount = s.Gate?.RequireConstraints.Count ?? 0,
                            Calibrate = s.Calibrate
                        });
                    }
                }

                manifest.Nodes.Add(node);

                foreach (string inputId in WorkflowValidator.GetInputStepIds(step))
                {
                    manifest.Edges.Add(new WorkflowGraphEdge
                    {
                        From = inputId,
                        To = stepId,
                        Kind = "candidates",
                        Label = step.Type == WorkflowStepType.Select
                            ? $"{step.Strategy}({step.Count})"
                            : "candidates"
                    });
                }

                if (!string.IsNullOrWhiteSpace(step.SeedFromStep))
                {
                    manifest.Edges.Add(new WorkflowGraphEdge
                    {
                        From = step.SeedFromStep.Trim(),
                        To = stepId,
                        Kind = "warm-start",
                        Label = step.WarmStartTopK > 0 ? $"warm-start top {step.WarmStartTopK}" : "warm-start"
                    });
                }
            }

            return manifest;
        }

        /// <summary>
        /// Renders a human-readable ASCII diagram for terminal inspection (<c>--explain-workflow --format ascii</c>).
        /// </summary>
        public static string RenderAscii(WorkflowGraphManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            var sb = new StringBuilder();

            sb.AppendLine($"Workflow: {manifest.WorkflowName} (Project: {manifest.ProjectName})");
            if (!string.IsNullOrWhiteSpace(manifest.PresetName))
                sb.AppendLine($"Preset:   {manifest.PresetName}");

            if (manifest.PresetOverrides.Count > 0)
            {
                sb.AppendLine($"Preset Overrides ({manifest.PresetOverrides.Count}):");
                foreach (PresetOverrideSummary ov in manifest.PresetOverrides)
                {
                    string gateTag = ov.IsQualityGateOverride ? " [QUALITY GATE OVERRIDE]" : "";
                    sb.AppendLine($"  - [{ov.Section}] {ov.Key}: {ov.PresetValue} -> {ov.EffectiveValue} ({ov.OverriddenBy}){gateTag}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("Steps:");

            for (int i = 0; i < manifest.Nodes.Count; i++)
            {
                WorkflowGraphNode node = manifest.Nodes[i];
                string hitlTag = node.PauseForApproval ? " [PAUSE FOR APPROVAL]" : "";
                sb.AppendLine($"  [{i + 1}] {node.Id} ({node.Type}){hitlTag}");
                if (!string.IsNullOrWhiteSpace(node.Summary))
                    sb.AppendLine($"      {node.Summary}");

                var incomingEdges = manifest.Edges.Where(e => string.Equals(e.To, node.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (WorkflowGraphEdge edge in incomingEdges)
                {
                    string lbl = string.IsNullOrWhiteSpace(edge.Label) ? edge.Kind : edge.Label;
                    sb.AppendLine($"      <- {edge.From} ({lbl})");
                }

                if (node.Stages.Count > 0)
                {
                    sb.AppendLine("      Stages:");
                    foreach (WorkflowGraphStageNode st in node.Stages)
                    {
                        var details = new List<string> { $"solver={st.Solver}" };
                        if (!string.IsNullOrEmpty(st.MetricPrefix))
                            details.Add($"prefix='{st.MetricPrefix}'");
                        if (st.RefinementFactorMultiplier.HasValue)
                            details.Add($"refinement=x{st.RefinementFactorMultiplier.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
                        if (st.RefinementFactorOverride.HasValue)
                            details.Add($"refinement={st.RefinementFactorOverride.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
                        if (!string.IsNullOrWhiteSpace(st.ReuseMeshFromStageId))
                            details.Add($"reuseMesh={st.ReuseMeshFromStageId}");
                        if (!string.Equals(st.InputGeometry, OutputConventions.PrimaryGeometryArtifactKey, StringComparison.OrdinalIgnoreCase))
                            details.Add($"inGeo={st.InputGeometry}");
                        if (!string.IsNullOrWhiteSpace(st.InputField))
                            details.Add($"inField={st.InputField}");
                        if (st.HasGate)
                            details.Add($"gate({st.GateConstraintCount})");
                        if (st.Calibrate)
                            details.Add("calibrate");

                        string stLabel = string.IsNullOrEmpty(st.Id) ? "(default)" : st.Id;
                        sb.AppendLine($"        * {stLabel}: {string.Join(", ", details)}");
                    }
                }

                if (i < manifest.Nodes.Count - 1)
                    sb.AppendLine("      |");
            }

            if (manifest.JanitorPinBoundaries.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Janitor Pin Boundaries:");
                foreach (JanitorPinBoundary pin in manifest.JanitorPinBoundaries)
                {
                    string topKText = pin.RequiredTopK == int.MaxValue ? "ALL" : pin.RequiredTopK.ToString(CultureInfo.InvariantCulture);
                    sb.AppendLine($"  - {pin.OptimizeStepId} -> {pin.DownstreamStepId}: DownstreamRequiredTopK={topKText} ({pin.Reason})");
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Renders a valid Mermaid <c>flowchart LR</c> diagram (<c>--explain-workflow --format mermaid</c>).
        /// </summary>
        public static string RenderMermaid(WorkflowGraphManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            var sb = new StringBuilder();
            sb.AppendLine("flowchart LR");

            foreach (WorkflowGraphNode node in manifest.Nodes)
            {
                string nodeKey = SanitizeMermaidId(node.Id);
                string hitl = node.PauseForApproval ? " [HITL]" : "";

                if (node.Stages.Count > 1)
                {
                    sb.AppendLine($"    subgraph {nodeKey}[\"{EscapeMermaid(node.Id)} ({node.Type}){hitl}\"]");
                    string? prevStageKey = null;
                    for (int i = 0; i < node.Stages.Count; i++)
                    {
                        WorkflowGraphStageNode st = node.Stages[i];
                        string stageId = string.IsNullOrEmpty(st.Id) ? $"stage{i + 1}" : st.Id;
                        string stageKey = SanitizeMermaidId($"{node.Id}_{stageId}");
                        string gateSuffix = st.HasGate ? " [Gate]" : "";
                        sb.AppendLine($"        {stageKey}[\"{EscapeMermaid(stageId)}: {EscapeMermaid(st.Solver)}{gateSuffix}\"]");

                        if (prevStageKey != null)
                        {
                            string edgeLbl = !string.IsNullOrWhiteSpace(st.ReuseMeshFromStageId)
                                ? $"reuse mesh: {st.ReuseMeshFromStageId}"
                                : (!string.IsNullOrWhiteSpace(st.InputField) ? st.InputField : "next");
                            sb.AppendLine($"        {prevStageKey} -->|\"{EscapeMermaid(edgeLbl)}\"| {stageKey}");
                        }
                        prevStageKey = stageKey;
                    }
                    sb.AppendLine("    end");
                }
                else
                {
                    string label = string.IsNullOrWhiteSpace(node.Summary)
                        ? $"{node.Id} ({node.Type}){hitl}"
                        : $"{node.Id} ({node.Type}){hitl} - {node.Summary}";
                    sb.AppendLine($"    {nodeKey}[\"{EscapeMermaid(label)}\"]");
                }
            }

            foreach (WorkflowGraphEdge edge in manifest.Edges)
            {
                string fromKey = SanitizeMermaidId(edge.From);
                string toKey = SanitizeMermaidId(edge.To);
                string label = string.IsNullOrWhiteSpace(edge.Label) ? edge.Kind : edge.Label;
                string arrow = string.Equals(edge.Kind, "warm-start", StringComparison.OrdinalIgnoreCase) ? "-.->" : "-->";
                sb.AppendLine($"    {fromKey} {arrow}|\"{EscapeMermaid(label)}\"| {toKey}");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Renders the manifest as indented JSON (identical to <c>workflow-graph.json</c>).
        /// </summary>
        public static string RenderJson(WorkflowGraphManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            return JsonSerializer.Serialize(manifest, JsonOptions) + Environment.NewLine;
        }

        /// <summary>
        /// Writes <paramref name="manifest"/> to <paramref name="filePath"/> as JSON.
        /// </summary>
        public static void WriteGraphFile(string filePath, WorkflowGraphManifest manifest)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(filePath, RenderJson(manifest));
        }

        private static string BuildStepSummary(WorkflowStepConfig step, ProjectContext context)
        {
            return step.Type switch
            {
                WorkflowStepType.Optimize =>
                    $"Optimizer={context.Simulation.OptimizationAlgorithm}, Budget={context.Simulation.MaxIterations}x{context.Simulation.VariantsPerIteration}"
                    + (string.IsNullOrWhiteSpace(step.SimulationConfig) ? "" : $", Config={step.SimulationConfig}"),
                WorkflowStepType.Select =>
                    $"Strategy={step.Strategy}, Count={step.Count}, FeasibleOnly={step.FeasibleOnly}"
                    + (step.Filter != null && step.Filter.Count > 0 ? $", Filters={step.Filter.Count}" : ""),
                WorkflowStepType.Transform =>
                    $"Transformer={step.Transformer ?? "(none)"}",
                WorkflowStepType.TopologyOptimize =>
                    $"Backend={step.Backend ?? "(none)"}, "
                    + (step.TargetVolumeFraction is float tvf
                        ? $"VolFrac={tvf.ToString("0.##", CultureInfo.InvariantCulture)}"
                        : "Mode=LeastMaterial")
                    + $", MaxOverhang={step.MaxOverhangDeg.ToString("0.#", CultureInfo.InvariantCulture)}deg",
                WorkflowStepType.Evaluate =>
                    $"PreserveArtifacts={step.PreserveArtifacts}, FinalRanking={step.ComputeFinalRanking}",
                _ => string.Empty
            };
        }

        private static string SanitizeMermaidId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "node";
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            }
            if (char.IsDigit(sb[0]))
                sb.Insert(0, 'n');
            return sb.ToString();
        }

        private static string EscapeMermaid(string text)
            => (text ?? string.Empty).Replace("\"", "'");
    }
}
