using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core.Workflow;

namespace FluidForge.Core
{
    /// <summary>Result grade with the reasons that led to it.</summary>
    public sealed record ResultGradeReport(string Grade, IReadOnlyList<string> Reasons)
    {
        public bool IsFinal => string.Equals(Grade, ResultGrading.Final, StringComparison.Ordinal);
    }

    /// <summary>
    /// Phase 5.1 WP10: <c>ResultGrade</c> (<c>"Final"</c> / <c>"Exploration"</c>).
    /// <para>
    /// A result is <b>Final</b> only if (1) every stage that produced the reported metrics ran at
    /// <c>*:StandardFine</c>, (2) no preset-owned numerical key was overridden — unless the FEM mesh-convergence
    /// check passed for that result, and (3) all gates passed (solve succeeded, constraints feasible, FEM mesh
    /// converged). Everything else is <b>Exploration</b>: useful for testing and screening, never a final design.
    /// </para>
    /// </summary>
    public static class ResultGrading
    {
        public const string Final = "Final";
        public const string Exploration = "Exploration";

        /// <summary>Metric name written for every record (1 = Final, 0 = Exploration), e.g. into <c>results.csv</c>.</summary>
        public const string MetricName = "ResultGradeFinal";

        public const string Banner =
            "[PRESET] EXPLORATION ONLY — results of FastAndDirty/Medium presets are for testing and must not be used as a final design. "
            + "Use *:StandardFine for real optimizations.";

        /// <summary>Effective preset per stage: the stage's own preset, else the simulation-level preset.</summary>
        public static IReadOnlyList<(string StageId, string? Preset)> ActivePresets(SimulationConfig simulation, IReadOnlyList<StageConfigDto>? stages)
        {
            ArgumentNullException.ThrowIfNull(simulation);
            string? simPreset = string.IsNullOrWhiteSpace(simulation.Preset) ? null : simulation.Preset.Trim();
            if (stages == null || stages.Count == 0)
                return new[] { ("(single stage)", simPreset) };
            return stages
                .Where(s => s != null)
                .Select(s => ((s.Id ?? "").Trim(), string.IsNullOrWhiteSpace(s.Preset) ? simPreset : s.Preset!.Trim()))
                .ToList();
        }

        /// <summary>Grade of a configuration (before any result exists).</summary>
        public static ResultGradeReport ForConfiguration(
            SimulationConfig simulation,
            IReadOnlyList<StageConfigDto>? stages,
            IReadOnlyList<PresetOverrideSummary>? presetOverrides)
        {
            var reasons = new List<string>();
            foreach (var (stageId, preset) in ActivePresets(simulation, stages))
            {
                if (preset == null)
                    reasons.Add($"stage '{stageId}' has no curated preset (Custom)");
                else if (!SimulationPresets.IsProduction(preset))
                    reasons.Add($"stage '{stageId}' runs '{preset}' (not StandardFine)");
            }

            foreach (PresetOverrideSummary ov in presetOverrides ?? Array.Empty<PresetOverrideSummary>())
                reasons.Add($"preset-owned key overridden: [{ov.Section}] {ov.Key} = {ov.EffectiveValue} (preset {ov.PresetValue})");

            return new ResultGradeReport(reasons.Count == 0 ? Final : Exploration, reasons);
        }

        /// <summary>True when every non-production reason is only a preset-owned FEM override (cured by a passed convergence check).</summary>
        private static bool OnlyFemOverrides(ResultGradeReport config)
            => config.Reasons.Count > 0
               && config.Reasons.All(r => r.StartsWith("preset-owned key overridden:", StringComparison.Ordinal)
                                          && r.Contains("solvers/fem.json", StringComparison.OrdinalIgnoreCase));

        /// <summary>Grade of one result, given the configuration grade and the result's metrics and gate outcome.</summary>
        public static ResultGradeReport ForResult(
            ResultGradeReport config,
            IReadOnlyDictionary<string, float> metrics,
            bool solveSucceeded,
            bool feasible,
            string? fidelityLevel = null)
        {
            ArgumentNullException.ThrowIfNull(config);
            var reasons = new List<string>();
            bool converged = metrics.Where(kv => kv.Key.EndsWith("Fem_MeshConverged", StringComparison.Ordinal)).All(kv => kv.Value >= 0.5f)
                             && metrics.Any(kv => kv.Key.EndsWith("Fem_MeshConverged", StringComparison.Ordinal));

            if (!config.IsFinal && !(OnlyFemOverrides(config) && converged))
                reasons.AddRange(config.Reasons);

            if (FidelityLevels.IsCoarse(fidelityLevel))
                reasons.Add($"fidelity level '{fidelityLevel!.Trim()}' is Coarse (Exploration only)");

            if (!solveSucceeded) reasons.Add("solve failed or a gate rejected the result");
            if (!feasible) reasons.Add("constraints/gates not satisfied");

            foreach (var kv in metrics)
            {
                if (kv.Key.EndsWith("Fem_MeshConverged", StringComparison.Ordinal) && kv.Value < 0.5f)
                    reasons.Add($"{kv.Key} = 0 (FEM mesh not converged)");
                if (kv.Key.EndsWith("Fem_AbsoluteSizingOverride", StringComparison.Ordinal) && kv.Value >= 0.5f && !converged)
                    reasons.Add($"{kv.Key} = 1 (absolute element size without a passed convergence check)");
                if (kv.Key.EndsWith(MeshConvergenceDeferredMetric, StringComparison.Ordinal) && kv.Value >= 0.5f)
                    reasons.Add($"{kv.Key} = 1 (optimization-loop candidate on the single production mesh; h vs. h/1.5 check deferred to ChampionVerification)");
                if (kv.Key.EndsWith(BudgetCappedKey, StringComparison.Ordinal) && kv.Value >= 0.5f && !StageConverged(metrics, kv.Key))
                    reasons.Add($"{kv.Key} = 1 (FEM mesh coarsened to the element budget without a passed convergence check)");
                if (kv.Key.EndsWith(AmrTargetNotReachedMetric, StringComparison.Ordinal) && kv.Value >= 0.5f)
                    reasons.Add($"{kv.Key} = 1 (FEM-AMR exhausted MaxPasses above the target relative energy-norm error)");
                if (kv.Key.EndsWith(LaminarRegimeExceededMetric, StringComparison.Ordinal) && kv.Value >= 0.5f)
                    reasons.Add($"{kv.Key} = 1 (laminar CHT with estimated Re > 2000; design kept, Exploration only)");
                if (kv.Key.EndsWith(ReynoldsUnknownMetric, StringComparison.Ordinal) && kv.Value >= 0.5f)
                    reasons.Add($"{kv.Key} = 1 (laminar CHT regime unverified: InletVelocityMs or HydraulicDiameter not configured)");
            }

            return new ResultGradeReport(reasons.Count == 0 ? Final : Exploration, reasons.Distinct().ToList());
        }

        private const string BudgetCappedKey = "Fem_BudgetCapped";

        /// <summary>
        /// WP 7.5-FEM.3A: flag metric of an optimization-loop FEM evaluation that ran only the production mesh h (suffix
        /// match). Such a candidate stays Exploration; only a ChampionVerification with a passed h vs. h/1.5 check is Final.
        /// </summary>
        public const string MeshConvergenceDeferredMetric = "Fem_MeshConvergenceDeferred";

        /// <summary>WP 7.5-FEM.4: 1 when FEM-AMR used all <c>MaxPasses</c> and the estimated error is still above the target (Exploration).</summary>
        public const string AmrTargetNotReachedMetric = "Fem_AmrTargetNotReached";

        /// <summary>O7: flag metric written by the CHT post-processor when a laminar fluid region exceeds Re 2000 (suffix match).</summary>
        public const string LaminarRegimeExceededMetric = "Cht_LaminarRegimeExceeded";

        /// <summary>O7: flag metric written when a laminar CHT run has no Reynolds estimate (suffix match).</summary>
        public const string ReynoldsUnknownMetric = "Cht_ReynoldsUnknown";

        /// <summary>
        /// Convergence of the stage that wrote <paramref name="budgetCappedKey"/> (same metric prefix): budget scaling can drop
        /// the convergence check of one stage, which a converged other FEM stage must not hide.
        /// </summary>
        private static bool StageConverged(IReadOnlyDictionary<string, float> metrics, string budgetCappedKey)
            => metrics.TryGetValue(budgetCappedKey[..^BudgetCappedKey.Length] + "Fem_MeshConverged", out float converged) && converged >= 0.5f;

        /// <summary>The weaker of two grades (Exploration wins), with the union of reasons.</summary>
        public static ResultGradeReport Combine(ResultGradeReport a, ResultGradeReport b)
        {
            var reasons = a.Reasons.Concat(b.Reasons).Distinct().ToList();
            return new ResultGradeReport(a.IsFinal && b.IsFinal ? Final : Exploration, reasons);
        }
    }
}
