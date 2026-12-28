using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// V3 objectives — maximise <c>RecoveredHeatW</c> and <c>Cht_HeatRecovery</c> (fan operating point, whole part) — plus
    /// the hard gates from <c>project.json</c> (leaks, min wall, printer envelope, core overhang / floating starts, flow
    /// balance, joint mechanics). Objectives and constraints are data: evaluation is delegated to
    /// <see cref="DeclarativeObjectiveEvaluator"/>; this class only adds the required-metric check so a run without the
    /// macro / CHT metrics aborts early instead of ranking garbage.
    /// </summary>
    public sealed class SealNoseHeatExchangerFitnessCalculator : ObjectiveEvaluatorBase
    {
        public static readonly string[] Required = { "RecoveredHeatW", "Cht_HeatRecovery" };
        private readonly DeclarativeObjectiveEvaluator _inner;

        public SealNoseHeatExchangerFitnessCalculator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
            if (project.Objectives is not { Count: > 0 })
                throw new InvalidOperationException("[CONFIG] SealNoseHeatExchanger: project.json must declare the objectives RecoveredHeat (RecoveredHeatW) and HeatRecovery (Cht_HeatRecovery).");
            _inner = new DeclarativeObjectiveEvaluator(project);
        }

        public override IReadOnlyCollection<string> RequiredMetrics => Required;

        public override IReadOnlyCollection<string> RawComparisonMetrics => _inner.RawComparisonMetrics;

        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);
            foreach (string m in Required)
                if (!record.PassiveParameters.TryGetValue(m, out float v) || !float.IsFinite(v))
                    return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };
            return _inner.EvaluateObjectives(record, config);
        }
    }
}
