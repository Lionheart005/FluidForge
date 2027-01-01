using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.MyFemProject
{
    /// <summary>
    /// Structural template evaluator: minimizes the part mass (<c>Fem_MassKg</c>) subject to the peak von Mises
    /// stress staying below <c>OptimizationTargets.AllowableStressMPa</c> (<c>Fem_MaxVonMisesMPa</c>). The metric
    /// names come from the CalculiX stage with id <c>Fem</c> (prefix <c>Fem_</c>).
    /// </summary>
    public sealed class MyFemProjectFitnessCalculator : ObjectiveEvaluatorBase
    {
        public const string MassMetric = "Fem_MassKg";
        public const string StressMetric = "Fem_MaxVonMisesMPa";
        public const float DefaultAllowableStressMPa = 150.0f;

        private static readonly string[] RequiredMetricNames = { MassMetric, StressMetric };
        private readonly float _allowableStressMPa;

        /// <summary>Reads <c>OptimizationTargets.AllowableStressMPa</c> (defaults to 150 MPa when omitted).</summary>
        public MyFemProjectFitnessCalculator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
            _allowableStressMPa = DefaultAllowableStressMPa;
            if (project.OptimizationTargets != null &&
                project.OptimizationTargets.TryGetValue("AllowableStressMPa", out float allowable))
            {
                if (!float.IsFinite(allowable) || allowable <= 0f)
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} MyFemProject OptimizationTargets.AllowableStressMPa must be finite and > 0 (got {allowable}).");
                }
                _allowableStressMPa = allowable;
            }
        }

        /// <summary>Allowable peak von Mises stress in MPa (the hard constraint).</summary>
        public float AllowableStressMPa => _allowableStressMPa;

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => RequiredMetricNames;

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => RequiredMetricNames;

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            if (!record.PassiveParameters.TryGetValue(MassMetric, out float massKg) || !float.IsFinite(massKg) ||
                !record.PassiveParameters.TryGetValue(StressMetric, out float stressMPa) || !float.IsFinite(stressMPa))
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            return new EvaluationOutcome
            {
                Objectives = { new ObjectiveValue("MassKg", massKg, OptimizationDirection.Minimize) },
                Constraints = { ConstraintEvaluation.AtMost("MaxVonMisesMPa", stressMPa, _allowableStressMPa) }
            };
        }
    }
}
