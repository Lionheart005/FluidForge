using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Step types supported in a Level-2 <see cref="WorkflowConfig"/> DAG.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum WorkflowStepType
    {
        /// <summary>Runs a full optimization loop via <see cref="WorkflowController"/>.</summary>
        Optimize,

        /// <summary>Selects a subset of candidates (TopK, ParetoFront, ParetoKnee, ParetoSpread, ExplicitIds) with optional HITL pause.</summary>
        Select,

        /// <summary>Applies a named <see cref="IVariantTransformer"/> to each incoming candidate.</summary>
        Transform,

        /// <summary>Runs a named <see cref="ITopologyOptimizer"/> backend on each incoming candidate.</summary>
        TopologyOptimize,

        /// <summary>Evaluates each incoming candidate through a solver pipeline via <see cref="WorkflowController.EvaluateVariant"/>.</summary>
        Evaluate
    }

    /// <summary>
    /// Root configuration model for a declarative Level-2 multi-step workflow (<c>workflow.json</c>).
    /// </summary>
    public class WorkflowConfig
    {
        /// <summary>Optional JSON Schema reference for editor validation and autocomplete.</summary>
        [JsonPropertyName("$schema")]
        public string? Schema { get; set; }

        /// <summary>Human-readable workflow name.</summary>
        public string WorkflowName { get; set; } = "";

        /// <summary>Ordered or DAG-linked workflow steps.</summary>
        public List<WorkflowStepConfig> Steps { get; set; } = new();
    }

    /// <summary>
    /// Declarative configuration for a single step inside <see cref="WorkflowConfig"/>.
    /// </summary>
    public class WorkflowStepConfig
    {
        /// <summary>Unique step identifier within the workflow.</summary>
        public string Id { get; set; } = "";

        /// <summary>Type of step to execute.</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WorkflowStepType Type { get; set; } = WorkflowStepType.Optimize;

        /// <summary>Optional ID of the upstream step whose output candidates feed this step.</summary>
        public string? InputStep { get; set; }

        /// <summary>
        /// O9: optional list of upstream steps whose candidates are merged (in the listed order) and fed into this step,
        /// e.g. a <see cref="WorkflowStepType.Select"/> over several form-family <c>Optimize</c> steps. Mutually exclusive
        /// with <see cref="InputStep"/>; <c>null</c>/empty means <see cref="InputStep"/> applies as before.
        /// </summary>
        public List<string>? InputSteps { get; set; }

        // --- Optimize / Evaluate ---

        /// <summary>O9: optional per-step parameter bounds; replace <c>project.json</c> <c>ParameterBounds</c> for this step only.</summary>
        public Dictionary<string, ParameterBoundsDto>? ParameterBounds { get; set; }

        /// <summary>O9: optional per-step base parameters; overlay <c>project.json</c> <c>BaseParameters</c> for this step only.</summary>
        public Dictionary<string, float>? BaseParameters { get; set; }

        /// <summary>Optional relative path to an alternative <c>simulation.json</c> for this step.</summary>
        public string? SimulationConfig { get; set; }

        /// <summary>Optional inline JSON overrides applied on top of <see cref="SimulationConfig"/>.</summary>
        public JsonObject? SimulationOverrides { get; set; }

        /// <summary>Optional Level-1 multi-stage solver pipeline definition overriding <c>SimulationConfig.Stages</c>.</summary>
        public List<StageConfigDto>? Stages { get; set; }

        /// <summary>Optional named evaluator resolved via <see cref="IWorkflowProjectDefinition.CreateEvaluator"/>.</summary>
        public string? EvaluatorName { get; set; }

        /// <summary>Optional named geometry generator resolved via <see cref="IWorkflowProjectDefinition.CreateGenerator"/>.</summary>
        public string? GeneratorName { get; set; }

        /// <summary>Optional upstream step ID whose top candidates seed warm-starting for this <see cref="WorkflowStepType.Optimize"/> step.</summary>
        public string? SeedFromStep { get; set; }

        /// <summary>Number of top candidates from <see cref="SeedFromStep"/> used for warm-starting (0 = disabled).</summary>
        public int WarmStartTopK { get; set; } = 0;

        // --- Select ---

        /// <summary>Selection strategy: <c>TopK</c>, <c>ParetoFront</c>, <c>ParetoKnee</c>, <c>ParetoSpread</c>, <c>ExplicitIds</c>, or <c>DiverseTopK</c>.</summary>
        public string Strategy { get; set; } = "TopK";

        /// <summary>O9 (<c>DiverseTopK</c>): weight (&gt;= 0) of the shape diversity term; 0 = plain <c>TopK</c>.</summary>
        public float DiversityWeight { get; set; } = 0.5f;

        /// <summary>O9 (<c>DiverseTopK</c>): metric prefix of the shape-descriptor features (fallback: normalized <c>Parameters</c>).</summary>
        public string DiversityFeaturePrefix { get; set; } = "Shape_";

        /// <summary>Target number of candidates to select (used by TopK, ParetoKnee, ParetoSpread).</summary>
        public int Count { get; set; } = 3;

        /// <summary>When true, filters out infeasible candidates before applying <see cref="Strategy"/>.</summary>
        public bool FeasibleOnly { get; set; } = true;

        /// <summary>Explicit candidate IDs to select when <see cref="Strategy"/> is <c>ExplicitIds</c>.</summary>
        public List<string>? ExplicitIds { get; set; }

        /// <summary>Optional metric filter constraints evaluated before applying <see cref="Strategy"/>.</summary>
        public List<StageGateConstraintDto>? Filter { get; set; }

        /// <summary>When true, pauses the workflow after selection until human approval (<c>approved_candidates.json</c>) is provided.</summary>
        public bool PauseForApproval { get; set; } = false;

        // --- Transform ---

        /// <summary>Name of the <see cref="IVariantTransformer"/> to invoke for <see cref="WorkflowStepType.Transform"/>.</summary>
        public string? Transformer { get; set; }

        /// <summary>Optional free-form JSON options passed to the transformer or topology optimizer.</summary>
        public JsonObject? Options { get; set; }

        /// <summary>When true, allows parallel execution over incoming candidates when supported.</summary>
        public bool Parallel { get; set; } = false;

        // --- TopologyOptimize ---

        /// <summary>Backend name resolved via <see cref="ITopologyOptimizerRegistry"/>.</summary>
        public string? Backend { get; set; }

        /// <summary>
        /// WP 7.5-FEM.3C: optional native grower accuracy preset of a <see cref="WorkflowStepType.TopologyOptimize"/> step:
        /// <c>TopoOpt:FastAndDirty</c>, <c>TopoOpt:Medium</c> or <c>TopoOpt:StandardFine</c> (canonical <c>TopoOpt:Native:*</c>,
        /// shorthand <c>TopoOpt</c>). Supplies <c>VoxelsPerMinMember</c>, <c>SolverTolerance</c>, <c>FinalSolverTolerance</c> and
        /// <c>MaxIterations</c> as base values; explicit <see cref="Options"/> win. <c>Options.Preset</c> is accepted as well.
        /// </summary>
        public string? Preset { get; set; }

        /// <summary>
        /// Optional legacy target material volume fraction in (0, 1] for fixed-volume compliance minimization.
        /// When omitted (<c>null</c>, default), the native grower minimizes material subject to the structural requirements.
        /// </summary>
        public float? TargetVolumeFraction { get; set; }

        /// <summary>Maximum self-supporting overhang angle in degrees for additive manufacturing constraints.</summary>
        public float MaxOverhangDeg { get; set; } = 45.0f;

        /// <summary>Optional build direction vector [x, y, z] for overhang constraints.</summary>
        public float[]? BuildDirection { get; set; }

        /// <summary>Optional load-case reference identifier or artifact key.</summary>
        public string? LoadCaseRef { get; set; }

        /// <summary>Optional artifact key for the non-design (preserved) solid region.</summary>
        public string? NonDesignArtifact { get; set; }

        /// <summary>Optional artifact key for the fluid void (keep-out) region.</summary>
        public string? FluidVoidArtifact { get; set; }

        // --- Evaluate ---

        /// <summary>When true, preserves upstream artifacts on evaluated candidates.</summary>
        public bool PreserveArtifacts { get; set; } = true;

        /// <summary>When true, computes Pareto optimality and ranks output candidates after evaluation.</summary>
        public bool ComputeFinalRanking { get; set; } = false;

        /// <summary>
        /// WP 7.5-FEM.2B: optional CalculiX → grower feedback loop of an <see cref="WorkflowStepType.Evaluate"/> step that
        /// checks topology-optimized parts. When enabled, the step re-runs the topology and reconstruction steps with adjusted
        /// limits, local reinforcement and warm starts until CalculiX confirms the requirements (max. 3 corrections per form,
        /// then one repulsion form). <c>null</c> = single evaluation (default).
        /// </summary>
        public TopologyFeedbackConfig? FeedbackLoop { get; set; }
    }
}
