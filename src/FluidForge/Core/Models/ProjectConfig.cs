using System.Collections.Generic;

namespace FluidForge.Core
{
    /// <summary>
    /// Project-specific configuration: initial parameters, bounds, targets, and dimensional keys.
    /// Populated by each project in code and overlaid by <c>project.json</c>.
    /// </summary>
    public class ProjectConfig
    {
        public string ProjectName { get; set; } = "";

        // OptimizationAlgorithm lives in SimulationConfig (simulation.json), not here —
        // it is a framework setting rather than a project property.

        public Dictionary<string, float> BaseParameters { get; set; } = new();
        public Dictionary<string, float> MaxDeviations { get; set; } = new();
        public Dictionary<string, (float Min, float Max)> ParameterBounds { get; set; } = new();
        public Dictionary<string, float> OptimizationTargets { get; set; } = new();

        /// <summary>
        /// Parameters that carry physical length units (mm) and are scaled by the rubber-band scaler.
        /// Dimensionless parameters (e.g., TailTaper) are NOT scaled.
        /// </summary>
        public HashSet<string> DimensionalParameters { get; set; } = new();

        /// <summary>
        /// Phase 6 (6A.5): objectives declared as data in <c>project.json</c> (empty = defined in evaluator code).
        /// Used by <see cref="DeclarativeObjectiveEvaluator"/> and by specification versioning.
        /// </summary>
        public List<ObjectiveDeclaration> Objectives { get; set; } = new();

        /// <summary>Phase 6 (6A.5): hard constraints declared as data in <c>project.json</c>.</summary>
        public List<ConstraintDeclaration> Constraints { get; set; } = new();
    }

    /// <summary>Objective declared as data: <c>{ "Name": "Drag", "Metric": "CfdWind_Drag", "Direction": "Minimize" }</c>.</summary>
    public sealed class ObjectiveDeclaration
    {
        /// <summary>Objective name (reported as <c>Obj_&lt;Name&gt;</c>).</summary>
        public string Name { get; set; } = "";

        /// <summary>Metric key in the evaluation record; defaults to <see cref="Name"/>.</summary>
        public string? Metric { get; set; }

        /// <summary>Further metric keys tried in order when <see cref="Metric"/> is absent (e.g. un-prefixed variants).</summary>
        public List<string> FallbackMetrics { get; set; } = new();

        /// <summary><c>Minimize</c> or <c>Maximize</c>.</summary>
        public string Direction { get; set; } = "Minimize";

        public float Weight { get; set; } = 1.0f;

        /// <summary><c>None</c> (default) or <c>Abs</c> (absolute value, e.g. a signed drag force).</summary>
        public string Transform { get; set; } = "None";

        /// <summary>Display unit, informational only.</summary>
        public string? Unit { get; set; }
    }

    /// <summary>Hard constraint declared as data: <c>{ "Name": "MaxVonMisesMPa", "Metric": "FemStatic_MaxVonMisesMPa", "AtMost": 160 }</c>.</summary>
    public sealed class ConstraintDeclaration
    {
        /// <summary>Constraint name (reported as <c>Con_&lt;Name&gt;_Margin</c>).</summary>
        public string Name { get; set; } = "";

        /// <summary>Metric key in the evaluation record; defaults to <see cref="Name"/>.</summary>
        public string? Metric { get; set; }

        public List<string> FallbackMetrics { get; set; } = new();

        /// <summary>Upper limit (value &lt;= AtMost). Exactly one of <see cref="AtMost"/> / <see cref="AtLeast"/> must be set.</summary>
        public float? AtMost { get; set; }

        /// <summary>Lower limit (value &gt;= AtLeast).</summary>
        public float? AtLeast { get; set; }

        public string? Unit { get; set; }
    }
}
