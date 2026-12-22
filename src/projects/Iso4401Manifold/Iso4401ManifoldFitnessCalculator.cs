using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// Evaluator of the <c>cfd_return_t</c> step (EvaluatorName <c>ReturnT</c>): return-collector pressure drop
    /// <c>T_PressureDrop</c> (minimize) and the requirement that it stays inside the 0.5 MPa CFD allowance that
    /// <c>solvers/fem.json</c> adds to the tank-line pressure (see <see cref="Iso4401Requirements"/>).
    /// </summary>
    public sealed class Iso4401ReturnTEvaluator : ObjectiveEvaluatorBase
    {
        private static readonly string[] Comparison = { "T_PressureDrop", "T_MassBalanceError" };

        public Iso4401ReturnTEvaluator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => Array.Empty<string>();

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => Comparison;

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (!Iso4401Requirements.TryMetric(record, out float dp, "T_PressureDrop", "PressureDrop"))
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };

            return new EvaluationOutcome
            {
                Objectives = { new ObjectiveValue("T_PressureDrop", dp, OptimizationDirection.Minimize, 1.0f) },
                Constraints = { ConstraintEvaluation.AtMost("T_PressureDropWithinFemAllowance", dp, Iso4401Requirements.LpCfdAllowancePa) }
            };
        }
    }

    /// <summary>
    /// Evaluator of the <c>fem_validate</c> step (EvaluatorName <c>FemValidate</c>, CalculiX C3D10, Ti6Al4V_LPBF):
    /// objectives part mass and peak von Mises stress (minimize); constraints minimum safety factor >= 1.5 against
    /// R_p0.2 = 825 MPa and first natural frequency >= 500 Hz (distance to pump pulsation). Implemented in code because
    /// these metrics do not exist in <c>cfd_opt</c>: declared in project.json they would mark every CFD variant infeasible.
    /// </summary>
    public sealed class Iso4401FemValidateEvaluator : ObjectiveEvaluatorBase
    {
        private static readonly string[] Comparison =
        {
            "FemValidate_Fem_MassKg", "FemValidate_Fem_MaxVonMisesMPa", "FemValidate_Fem_MinSafetyFactor",
            "FemValidate_Fem_FirstNaturalFreqHz", "FemValidate_Fem_MaxDisplacementMm"
        };

        public Iso4401FemValidateEvaluator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => Array.Empty<string>();

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => Comparison;

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);
            bool ok = Iso4401Requirements.TryMetric(record, out float mass, "FemValidate_Fem_MassKg", "Fem_MassKg", "FemValidate_MassKg");
            ok &= Iso4401Requirements.TryMetric(record, out float vm, "FemValidate_Fem_MaxVonMisesMPa", "Fem_MaxVonMisesMPa", "FemValidate_MaxVonMisesMPa");
            ok &= Iso4401Requirements.TryMetric(record, out float sf, "FemValidate_Fem_MinSafetyFactor", "Fem_MinSafetyFactor", "FemValidate_MinSafetyFactor");
            if (!ok)
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };

            var outcome = new EvaluationOutcome
            {
                Objectives =
                {
                    new ObjectiveValue("MassKg", mass, OptimizationDirection.Minimize, 0.5f),
                    new ObjectiveValue("MaxVonMisesMPa", vm, OptimizationDirection.Minimize, 0.5f)
                },
                Constraints =
                {
                    ConstraintEvaluation.AtLeast("Fem_MinSafetyFactor", sf, Iso4401Requirements.MinSafetyFactor)
                }
            };

            if (Iso4401Requirements.TryMetric(record, out float f1, "FemValidate_Fem_FirstNaturalFreqHz", "Fem_FirstNaturalFreqHz", "FemValidate_FirstNaturalFreqHz"))
                outcome.Constraints.Add(ConstraintEvaluation.AtLeast("Fem_FirstNaturalFreqHz", f1, Iso4401Requirements.MinFirstNaturalFreqHz));

            return outcome;
        }
    }

    /// <summary>
    /// Evaluator of the <c>fem_modal</c> step (EvaluatorName <c>FemModal</c>, CalculiX <c>*FREQUENCY</c> with SPOOLES):
    /// maximizes first natural frequency and checks <c>Fem_FirstNaturalFreqHz &gt;= 500 Hz</c>.
    /// </summary>
    public sealed class Iso4401FemModalEvaluator : ObjectiveEvaluatorBase
    {
        private static readonly string[] Comparison =
        {
            "FemModal_Fem_FirstNaturalFreqHz", "FemModal_Fem_ModeFreqHz_2", "FemModal_Fem_ModeFreqHz_3", "FemModal_Fem_MassKg"
        };

        public Iso4401FemModalEvaluator(ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(project);
        }

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RequiredMetrics => Array.Empty<string>();

        /// <inheritdoc />
        public override IReadOnlyCollection<string> RawComparisonMetrics => Comparison;

        /// <inheritdoc />
        public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (!Iso4401Requirements.TryMetric(record, out float f1, "FemModal_Fem_FirstNaturalFreqHz", "Fem_FirstNaturalFreqHz"))
                return new EvaluationOutcome { ScalarFitnessOverride = DefaultFailedFitness };

            return new EvaluationOutcome
            {
                Objectives = { new ObjectiveValue("FirstNaturalFreqHz", f1, OptimizationDirection.Maximize, 1.0f) },
                Constraints = { ConstraintEvaluation.AtLeast("Fem_FirstNaturalFreqHz", f1, Iso4401Requirements.MinFirstNaturalFreqHz) }
            };
        }
    }

    /// <summary>Engineering requirements shared by the evaluators and documented in design_summary.md.</summary>
    public static class Iso4401Requirements
    {
        /// <summary>Fem_MinSafetyFactor >= 1.5 against R_p0.2 of Ti6Al4V_LPBF (825 MPa).</summary>
        public const float MinSafetyFactor = 1.5f;

        /// <summary>First natural frequency >= 500 Hz (clear of axial piston pump pulsation).</summary>
        public const float MinFirstNaturalFreqHz = 500f;

        /// <summary>CFD pressure-drop allowance added to the high-pressure lines in solvers/fem.json (1.0 MPa).</summary>
        public const float HpCfdAllowancePa = 1.0e6f;

        /// <summary>CFD pressure-drop allowance added to the tank line in solvers/fem.json (0.5 MPa).</summary>
        public const float LpCfdAllowancePa = 0.5e6f;

        public static bool TryMetric(ModelRecord record, out float value, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (record.PassiveParameters.TryGetValue(key, out value) && float.IsFinite(value))
                    return true;
            }

            value = float.NaN;
            return false;
        }
    }
}
