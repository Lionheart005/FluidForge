using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>
    /// Phase 6 (6A.5): evaluator for objectives and constraints declared as data in <c>project.json</c>
    /// (<see cref="ProjectConfig.Objectives"/>, <see cref="ProjectConfig.Constraints"/>). With data declarations a
    /// specification change reads as a plain-language diff ("Max. von Mises 160 → 220 MPa") instead of
    /// "evaluator code changed".
    ///
    /// <para>
    /// Scalar fitness is the standard weighted sum of <see cref="ObjectiveEvaluatorBase"/> (no override). A record that
    /// lacks a declared metric is evaluated like a failed simulation (<see cref="ObjectiveEvaluatorBase.DefaultFailedFitness"/>),
    /// exactly as the hand-written project evaluators do.
    /// </para>
    /// </summary>
    public sealed class DeclarativeObjectiveEvaluator : ObjectiveEvaluatorBase
    {
        private readonly IReadOnlyList<ObjectiveDeclaration> _objectives;
        private readonly IReadOnlyList<ConstraintDeclaration> _constraints;

        public DeclarativeObjectiveEvaluator(ProjectConfig project)
            : this(project?.Objectives ?? throw new ArgumentNullException(nameof(project)), project.Constraints)
        {
        }

        public DeclarativeObjectiveEvaluator(IReadOnlyList<ObjectiveDeclaration> objectives, IReadOnlyList<ConstraintDeclaration> constraints)
        {
            _objectives = objectives ?? Array.Empty<ObjectiveDeclaration>();
            _constraints = constraints ?? Array.Empty<ConstraintDeclaration>();
            Validate(_objectives, _constraints);
        }

        /// <summary>Throws a <c>[CONFIG]</c> error for incomplete declarations.</summary>
        public static void Validate(IReadOnlyList<ObjectiveDeclaration> objectives, IReadOnlyList<ConstraintDeclaration> constraints)
        {
            if (objectives.Count == 0)
                throw new InvalidOperationException("[CONFIG] project.json: 'Objectives' must declare at least one objective for DeclarativeObjectiveEvaluator.");
            foreach (ObjectiveDeclaration o in objectives)
            {
                if (string.IsNullOrWhiteSpace(o.Name))
                    throw new InvalidOperationException("[CONFIG] project.json: every entry of 'Objectives' needs a 'Name'.");
                if (!TryParseDirection(o.Direction, out _))
                    throw new InvalidOperationException($"[CONFIG] project.json: objective '{o.Name}' has Direction '{o.Direction}' (expected Minimize or Maximize).");
                if (!(o.Weight > 0f) || !float.IsFinite(o.Weight))
                    throw new InvalidOperationException($"[CONFIG] project.json: objective '{o.Name}' needs a positive finite 'Weight'.");
                if (!IsKnownTransform(o.Transform))
                    throw new InvalidOperationException($"[CONFIG] project.json: objective '{o.Name}' has Transform '{o.Transform}' (expected None or Abs).");
            }
            foreach (ConstraintDeclaration c in constraints)
            {
                if (string.IsNullOrWhiteSpace(c.Name))
                    throw new InvalidOperationException("[CONFIG] project.json: every entry of 'Constraints' needs a 'Name'.");
                if (c.AtMost.HasValue == c.AtLeast.HasValue)
                    throw new InvalidOperationException($"[CONFIG] project.json: constraint '{c.Name}' needs exactly one of 'AtMost' or 'AtLeast'.");
            }
        }

        public override IReadOnlyCollection<string> RequiredMetrics => Array.Empty<string>();

        public override IReadOnlyCollection<string> RawComparisonMetrics
            => _objectives.Select(o => o.Metric ?? o.Name).Concat(_constraints.Select(c => c.Metric ?? c.Name)).Distinct().ToArray();

        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);
            var outcome = new EvaluationOutcome();

            foreach (ObjectiveDeclaration o in _objectives)
            {
                if (!TryMetric(record, o.Metric ?? o.Name, o.FallbackMetrics, out float value))
                    return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
                if (string.Equals(o.Transform?.Trim(), "Abs", StringComparison.OrdinalIgnoreCase)) value = MathF.Abs(value);
                TryParseDirection(o.Direction, out OptimizationDirection direction);
                outcome.Objectives.Add(new ObjectiveValue(o.Name.Trim(), value, direction, o.Weight));
            }

            foreach (ConstraintDeclaration c in _constraints)
            {
                if (!TryMetric(record, c.Metric ?? c.Name, c.FallbackMetrics, out float value))
                    return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
                outcome.Constraints.Add(c.AtMost.HasValue
                    ? ConstraintEvaluation.AtMost(c.Name.Trim(), value, c.AtMost.Value)
                    : ConstraintEvaluation.AtLeast(c.Name.Trim(), value, c.AtLeast!.Value));
            }

            return outcome;
        }

        public static bool TryParseDirection(string? text, out OptimizationDirection direction)
            => Enum.TryParse((text ?? "Minimize").Trim(), ignoreCase: true, out direction)
               && Enum.IsDefined(typeof(OptimizationDirection), direction);

        private static bool IsKnownTransform(string? transform)
            => string.IsNullOrWhiteSpace(transform)
               || transform.Trim().Equals("None", StringComparison.OrdinalIgnoreCase)
               || transform.Trim().Equals("Abs", StringComparison.OrdinalIgnoreCase);

        private static bool TryMetric(ModelRecord record, string primary, IEnumerable<string>? fallbacks, out float value)
        {
            foreach (string key in new[] { primary }.Concat(fallbacks ?? Array.Empty<string>()))
            {
                if (!string.IsNullOrWhiteSpace(key) && record.PassiveParameters.TryGetValue(key.Trim(), out value) && float.IsFinite(value))
                    return true;
            }
            value = float.NaN;
            return false;
        }
    }
}
