using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Projects.BiDirPipe
{
    /// <summary>
    /// Bidirectional internal-flow evaluator for <c>BiDirPipe</c>.
    /// Reads <c>CfdForward_PressureDrop</c> and <c>CfdReverse_PressureDrop</c> and computes
    /// a diode/bidirectional objective: minimize forward pressure drop while maximizing
    /// reverse-to-forward diodicity (<c>CfdReverse_PressureDrop / CfdForward_PressureDrop</c>).
    /// </summary>
    public sealed class BiDirPipeFitness : ObjectiveEvaluatorBase, IFitnessCalculator // re-declared so GetRequiredMetrics overrides the default interface method
    {
        public const string ForwardPressureDropMetric = "CfdForward_PressureDrop";
        public const string ReversePressureDropMetric = "CfdReverse_PressureDrop";

        private static readonly string[] DefaultRequiredMetrics =
        {
            ForwardPressureDropMetric,
            ReversePressureDropMetric
        };

        public BiDirPipeFitness(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => DefaultRequiredMetrics;

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => DefaultRequiredMetrics;

        /// <inheritdoc />
        public IReadOnlyCollection<string> GetRequiredMetrics(IReadOnlyList<string> activeStageIds)
        {
            if (activeStageIds == null || activeStageIds.Count == 0)
                return DefaultRequiredMetrics;

            var nonEmpty = activeStageIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => $"{id.Trim()}_PressureDrop")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return nonEmpty.Length > 0 ? nonEmpty : new[] { "PressureDrop" };
        }

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            if (!record.PassiveParameters.TryGetValue(ForwardPressureDropMetric, out float forwardDp) ||
                !float.IsFinite(forwardDp) ||
                !record.PassiveParameters.TryGetValue(ReversePressureDropMetric, out float reverseDp) ||
                !float.IsFinite(reverseDp))
            {
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            }

            float safeForward = MathF.Max(MathF.Abs(forwardDp), 1e-3f);
            float diodeRatio = MathF.Abs(reverseDp) / safeForward;
            record.PassiveParameters["DiodeRatio"] = diodeRatio;

            return new EvaluationOutcome
            {
                Objectives =
                {
                    new ObjectiveValue("ForwardPressureDrop", forwardDp, OptimizationDirection.Minimize),
                    new ObjectiveValue("DiodeRatio", diodeRatio, OptimizationDirection.Maximize)
                }
            };
        }
    }
}
