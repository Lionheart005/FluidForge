using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.WindTower
{
    /// <summary>
    /// Multi-physics structural + aerodynamic evaluator for <c>WindTower</c>.
    /// Supports both single-loop coupled evaluation (<c>FemStatic</c> + <c>CfdWind</c>) and
    /// two-loop FEM-first optimization (<c>fem_opt</c> with <c>FemStatic</c> only, followed by
    /// <c>cfd_eval</c> adding <c>CfdWind_Drag</c>).
    /// </summary>
    public sealed class WindTowerEvaluator : ObjectiveEvaluatorBase
    {
        public const string DragMetric = "CfdWind_Drag";
        public const string MassMetric = "FemStatic_MassKg";
        public const string StressMetric = "FemStatic_MaxVonMisesMPa";
        public const string DisplacementMetric = "FemStatic_MaxDisplacementMm";

        private readonly float _maxStressMPa;
        private readonly float _maxDisplacementMm;
        private readonly bool _requireCfd;

        public WindTowerEvaluator(ProjectConfig project, bool requireCfd = false)
        {
            ArgumentNullException.ThrowIfNull(project);
            _maxStressMPa = project.OptimizationTargets.TryGetValue("MaxVonMisesMPa", out float s) ? s : 160.0f;
            _maxDisplacementMm = project.OptimizationTargets.TryGetValue("MaxDisplacementMm", out float d) ? d : 5.0f;
            _requireCfd = requireCfd;
        }

        public override IReadOnlyCollection<string> RequiredMetrics => _requireCfd
            ? new[] { MassMetric, StressMetric, DisplacementMetric, DragMetric }
            : new[] { MassMetric, StressMetric, DisplacementMetric };

        public override IReadOnlyCollection<string> RawComparisonMetrics => _requireCfd
            ? new[] { DragMetric, MassMetric, StressMetric }
            : new[] { MassMetric, StressMetric, DisplacementMetric };

        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            if (!TryGetMetric(record, MassMetric, "FemStatic_Fem_MassKg", out float massKg) ||
                !TryGetMetric(record, StressMetric, "FemStatic_Fem_MaxVonMisesMPa", out float stressMPa) ||
                !TryGetMetric(record, DisplacementMetric, "FemStatic_Fem_MaxDisplacementMm", out float dispMm))
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            bool hasDrag = record.PassiveParameters.TryGetValue(DragMetric, out float drag) && float.IsFinite(drag);
            if (_requireCfd && !hasDrag)
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            var outcome = new EvaluationOutcome();

            if (hasDrag)
            {
                outcome.Objectives.Add(new ObjectiveValue("Drag", MathF.Abs(drag), OptimizationDirection.Minimize));
            }
            outcome.Objectives.Add(new ObjectiveValue("MassKg", massKg, OptimizationDirection.Minimize));

            outcome.Constraints.Add(ConstraintEvaluation.AtMost("MaxVonMisesMPa", stressMPa, _maxStressMPa));
            outcome.Constraints.Add(ConstraintEvaluation.AtMost("MaxDisplacementMm", dispMm, _maxDisplacementMm));

            return outcome;
        }

        private static bool TryGetMetric(ModelRecord record, string primary, string fallback, out float value)
        {
            if (record.PassiveParameters.TryGetValue(primary, out value) && float.IsFinite(value))
                return true;
            if (record.PassiveParameters.TryGetValue(fallback, out value) && float.IsFinite(value))
                return true;
            value = 0f;
            return false;
        }
    }
}
