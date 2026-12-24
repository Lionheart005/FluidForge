using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Two objectives — maximise <c>Cht_HeatRecovery</c>, minimise <c>PressureDrop</c> (whole part) — plus the gates from
    /// <c>project.json</c> (MinRecovery, MaxPressureDropPa, HotColdLeakVoxels, OrphanInterfaceFaces, EnergyBalanceErrorPct).
    /// Objectives and constraints are data: evaluation is delegated to <see cref="DeclarativeObjectiveEvaluator"/>; this class
    /// only adds the required-metric check so a run without CHT metrics aborts early instead of ranking garbage.
    /// </summary>
    public sealed class SealNoseHeatExchangerFitnessCalculator : ObjectiveEvaluatorBase
    {
        private static readonly string[] Required = { "Cht_HeatRecovery", "PressureDrop" };
        private readonly DeclarativeObjectiveEvaluator _inner;

        public SealNoseHeatExchangerFitnessCalculator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
            if (project.Objectives is not { Count: > 0 })
                throw new InvalidOperationException("[CONFIG] SealNoseHeatExchanger: project.json must declare the objectives HeatRecovery and PressureDrop.");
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
