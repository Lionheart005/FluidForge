using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.TwoTierRing
{
    /// <summary>
    /// Two-objective fitness of <c>TwoTierRing</c>: minimize the CFD pressure drop (<c>PressureDrop</c>, mass-flux
    /// weighted total pressure) and the outlet flow imbalance (<c>FlowImbalance</c>) with BoTorch qNEHVI; supports
    /// both single-stage unprefixed metrics and Level-1 multi-stage (<c>CfdForward_*</c>, <c>CfdReverse_*</c>) prefixes.
    /// </summary>
    public sealed class TwoTierRingFitnessCalculator : ObjectiveEvaluatorBase
    {
        private static readonly string[] RequiredMetricNames = Array.Empty<string>();
        private static readonly string[] ComparisonMetricNames =
        {
            "PressureDrop", "FlowImbalance", "MassBalanceError", "Volume",
            "CfdForward_PressureDrop", "CfdForward_FlowImbalance", "CfdReverse_PressureDrop",
            "PredictedPressureDropPa", "PredictedFlowImbalanceCv"
        };

        public TwoTierRingFitnessCalculator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => RequiredMetricNames;

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => ComparisonMetricNames;

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);

            bool hasDp = TryGetMetric(record, "PressureDrop", "CfdForward_PressureDrop", out float dp);
            bool hasImbalance = TryGetMetric(record, "FlowImbalance", "CfdForward_FlowImbalance", out float imbalance);

            if (!hasDp || !hasImbalance || !float.IsFinite(dp) || !float.IsFinite(imbalance))
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            var outcome = new EvaluationOutcome
            {
                Objectives =
                {
                    new ObjectiveValue("PressureDrop", dp, OptimizationDirection.Minimize, 0.5f),
                    new ObjectiveValue("FlowImbalance", imbalance, OptimizationDirection.Minimize, 0.5f)
                }
            };

            float reversePenalty = 0f;
            if (record.PassiveParameters.TryGetValue("CfdReverse_PressureDrop", out float revDp) && float.IsFinite(revDp))
            {
                outcome.Objectives.Add(new ObjectiveValue("ReversePressureDrop", revDp, OptimizationDirection.Minimize, 0.25f));
                reversePenalty = 0.2f * MathF.Max(0f, revDp);
            }

            outcome.ScalarFitnessOverride = 1000.0f / (MathF.Max(1.0f, dp) + reversePenalty + 100.0f * (1.0f + MathF.Max(0.0f, imbalance)));
            return outcome;
        }

        private static bool TryGetMetric(ModelRecord record, string primaryKey, string fallbackKey, out float value)
        {
            if (record.PassiveParameters.TryGetValue(primaryKey, out value) && float.IsFinite(value))
                return true;
            if (record.PassiveParameters.TryGetValue(fallbackKey, out value) && float.IsFinite(value))
                return true;
            value = float.NaN;
            return false;
        }
    }

    /// <summary>
    /// Structural validation evaluator for Step 6 (<c>fem_validate</c>) of the <c>TwoTierRing</c> Level-2 workflow:
    /// evaluates <c>FemValidate_MaxVonMisesMPa</c>, <c>FemValidate_MaxDisplacementMm</c>, and <c>FemValidate_MassKg</c>
    /// together with any preserved upstream CFD metrics.
    /// </summary>
    public sealed class TwoTierRingFemValidateEvaluator : ObjectiveEvaluatorBase
    {
        public const float MaxVonMisesLimitMPa = 160.0f;
        public const float MaxDisplacementLimitMm = 2.0f;

        private static readonly string[] ComparisonMetricNames =
        {
            "FemValidate_MaxVonMisesMPa", "FemValidate_MaxDisplacementMm", "FemValidate_MassKg",
            "CfdForward_PressureDrop", "CfdForward_FlowImbalance", "CfdReverse_PressureDrop"
        };

        public TwoTierRingFemValidateEvaluator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        public override IReadOnlyCollection<string> RequiredMetrics => Array.Empty<string>();

        public override IReadOnlyCollection<string> RawComparisonMetrics => ComparisonMetricNames;

        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);

            bool hasVm = TryGetMetric(record, "FemValidate_MaxVonMisesMPa", "Fem_MaxVonMisesMPa", out float vm);
            bool hasDisp = TryGetMetric(record, "FemValidate_MaxDisplacementMm", "Fem_MaxDisplacementMm", out float disp);
            bool hasMass = TryGetMetric(record, "FemValidate_MassKg", "Fem_MassKg", out float massKg);

            if (!hasVm || !hasDisp || !hasMass)
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            var outcome = new EvaluationOutcome
            {
                Objectives =
                {
                    new ObjectiveValue("MassKg", massKg, OptimizationDirection.Minimize, 0.5f),
                    new ObjectiveValue("MaxVonMisesMPa", vm, OptimizationDirection.Minimize, 0.5f)
                },
                Constraints =
                {
                    ConstraintEvaluation.AtMost("MaxVonMisesMPa", vm, MaxVonMisesLimitMPa),
                    ConstraintEvaluation.AtMost("MaxDisplacementMm", disp, MaxDisplacementLimitMm)
                }
            };

            if (record.PassiveParameters.TryGetValue("CfdForward_PressureDrop", out float dp) && float.IsFinite(dp))
                outcome.Objectives.Add(new ObjectiveValue("PressureDrop", dp, OptimizationDirection.Minimize, 0.5f));

            outcome.ScalarFitnessOverride = 100.0f / (1.0f + MathF.Max(0f, massKg) * 10.0f + MathF.Max(0f, vm) / 100.0f);
            return outcome;
        }

        private static bool TryGetMetric(ModelRecord record, string primaryKey, string fallbackKey, out float value)
        {
            if (record.PassiveParameters.TryGetValue(primaryKey, out value) && float.IsFinite(value))
                return true;
            if (record.PassiveParameters.TryGetValue(fallbackKey, out value) && float.IsFinite(value))
                return true;
            value = float.NaN;
            return false;
        }
    }
}
