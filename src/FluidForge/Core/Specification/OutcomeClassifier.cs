using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FluidForge.Core.Specification
{
    /// <summary>Outcome labels (plan §2a.5).</summary>
    public static class OutcomeClasses
    {
        public const string Improved = "Improved";
        public const string NoSignificantImprovement = "NoSignificantImprovement";
        public const string Infeasible = "Infeasible";

        /// <summary>No (valid) baseline evaluation: an improvement cannot be claimed or denied.</summary>
        public const string NotClassified = "NotClassified";
    }

    /// <summary>Gain of one objective of the best candidate over the baseline.</summary>
    public sealed class ObjectiveGain
    {
        public string Objective { get; set; } = "";
        public string Direction { get; set; } = "Minimize";
        public double Baseline { get; set; }
        public double Value { get; set; }

        /// <summary>Relative gain, positive = better than the baseline (direction-aware).</summary>
        public double RelativeGain { get; set; }

        /// <summary>Relative uncertainty band the gain must exceed.</summary>
        public double Band { get; set; }
        public bool Significant { get; set; }
        public bool SignificantlyWorse { get; set; }
        public string BandSource { get; set; } = "";
    }

    /// <summary>Deterministic run outcome against the reference specification.</summary>
    public sealed class RunOutcome
    {
        public string Classification { get; set; } = OutcomeClasses.NotClassified;
        public string Reason { get; set; } = "";
        public string? ReferenceSource { get; set; }
        public string? ReferenceSpecVersion { get; set; }
        public string? BaselineId { get; set; }
        public bool BaselineValid { get; set; }
        public int Candidates { get; set; }
        public int FeasibleUnderReference { get; set; }

        /// <summary>Candidates whose reference feasibility cannot be decided from stored data (constraint metric missing).</summary>
        public int UndecidedUnderReference { get; set; }
        public string? BestId { get; set; }
        public List<ObjectiveGain> Gains { get; set; } = new();
        public string BandMethod { get; set; } = "";
        public List<string> Notes { get; set; } = new();
    }

    /// <summary>
    /// Phase 6 (6A.5): classifies a run as <c>Improved</c>, <c>NoSignificantImprovement</c>, <c>Infeasible</c> or
    /// <c>NotClassified</c>, deterministically, against the <b>reference</b> specification:
    /// <list type="number">
    ///   <item>Candidates are all non-baseline records whose solver chain succeeded, that were not disqualified and
    ///   whose own gates passed, and that satisfy the reference constraints (re-checked from the stored constraint
    ///   values against the reference limits).</item>
    ///   <item>For every reference objective the relative gain over the baseline must exceed the uncertainty band
    ///   <c>k·√(u_base² + u_cand²) + u_doc</c> (k = 2): <c>u</c> is the relative iterative uncertainty a solver reports
    ///   (<c>Uncertainty_&lt;Metric&gt;</c>), <c>u_doc</c> the documented discretization accuracy of the preset that
    ///   produced the metric (Phase 5.1 verification), or the brief's <c>MinSignificantImprovement</c> if larger.</item>
    ///   <item><c>Improved</c> needs one candidate with at least one significant gain and no significantly worse
    ///   objective. Anything smaller is noise — this also catches an optimizer exploiting mesh artifacts.</item>
    /// </list>
    /// </summary>
    public static class OutcomeClassifier
    {
        public const double CoverageFactor = 2.0;
        public const int BaselineIteration = 0;

        /// <summary>Documented accuracy of a preset tier, or <c>null</c> when Phase 5.1 documents none.</summary>
        public delegate double? DocumentedAccuracy(string metric);

        public static bool IsBaseline(ModelRecord r) => r.Iteration == BaselineIteration && r.Variant == 0;

        public static RunOutcome Classify(
            IReadOnlyList<ModelRecord> records,
            IReadOnlyList<SpecObjective> referenceObjectives,
            IReadOnlyList<SpecConstraint> referenceConstraints,
            DocumentedAccuracy? documentedAccuracy = null,
            double minSignificantImprovement = 0.0)
        {
            var outcome = new RunOutcome
            {
                BandMethod = $"band = {CoverageFactor.ToString(CultureInfo.InvariantCulture)}·sqrt(u_base² + u_cand²) + max(documented preset accuracy, MinSignificantImprovement {minSignificantImprovement.ToString("0.###", CultureInfo.InvariantCulture)}); u = relative Uncertainty_<metric> reported by the solver (0 when absent)"
            };

            ModelRecord? baseline = records.LastOrDefault(IsBaseline);
            List<ModelRecord> pool = records.Where(r => !IsBaseline(r) && r.Iteration != 99).ToList();
            outcome.Candidates = pool.Count;

            var feasible = new List<ModelRecord>();
            foreach (ModelRecord r in pool)
            {
                if (r.SimulationFailed || r.Disqualified || r.Constraints.Any(c => (c.IsGate || c.IsPreSolve) && !c.IsSatisfied)) continue;
                bool? ok = MeetsReference(r, referenceConstraints);
                if (ok == null) { outcome.UndecidedUnderReference++; continue; }
                if (ok.Value && (referenceConstraints.Count > 0 || r.Feasible)) feasible.Add(r);
            }
            outcome.FeasibleUnderReference = feasible.Count;

            if (baseline != null)
            {
                outcome.BaselineId = $"Gen{baseline.Iteration}_Var{baseline.Variant}";
                outcome.BaselineValid = !baseline.SimulationFailed && !baseline.Disqualified;
            }

            if (feasible.Count == 0)
            {
                if (pool.Count == 0)
                {
                    outcome.Classification = OutcomeClasses.NotClassified;
                    outcome.Reason = "No variant evaluated yet.";
                }
                else if (outcome.UndecidedUnderReference > 0)
                {
                    outcome.Classification = OutcomeClasses.NotClassified;
                    outcome.Reason = $"{outcome.UndecidedUnderReference} candidate(s) cannot be checked against the reference constraints from stored data; none is known to meet them.";
                }
                else
                {
                    outcome.Classification = OutcomeClasses.Infeasible;
                    outcome.Reason = $"No variant of {pool.Count} met the reference requirements.";
                }
                return outcome;
            }

            if (baseline == null || !outcome.BaselineValid)
            {
                outcome.Classification = OutcomeClasses.NotClassified;
                outcome.Reason = baseline == null
                    ? $"{feasible.Count} variant(s) meet the reference requirements, but no baseline (run 0) was evaluated, so no improvement can be claimed."
                    : $"{feasible.Count} variant(s) meet the reference requirements, but the baseline evaluation failed.";
                return outcome;
            }

            if (referenceObjectives.Count == 0)
            {
                outcome.Classification = OutcomeClasses.NotClassified;
                outcome.Reason = "The reference specification declares no objectives.";
                return outcome;
            }

            List<ObjectiveGain>? best = null;
            ModelRecord? bestRecord = null;
            double bestScore = double.NegativeInfinity;
            foreach (ModelRecord candidate in feasible)
            {
                List<ObjectiveGain>? gains = Gains(baseline, candidate, referenceObjectives, documentedAccuracy, minSignificantImprovement, outcome.Notes);
                if (gains == null) continue;
                bool improved = gains.Any(g => g.Significant) && !gains.Any(g => g.SignificantlyWorse);
                // Score: significant candidates first, then the smallest normalized gain (all objectives must hold up).
                double score = (improved ? 1e6 : 0) + gains.Min(g => g.Band > 0 ? g.RelativeGain / g.Band : g.RelativeGain * 1e3);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = gains;
                    bestRecord = candidate;
                }
            }

            if (best == null || bestRecord == null)
            {
                outcome.Classification = OutcomeClasses.NotClassified;
                outcome.Reason = "Reference objective values are missing in the stored records.";
                return outcome;
            }

            outcome.BestId = $"Gen{bestRecord.Iteration}_Var{bestRecord.Variant}";
            outcome.Gains = best;
            bool significant = best.Any(g => g.Significant) && !best.Any(g => g.SignificantlyWorse);
            outcome.Classification = significant ? OutcomeClasses.Improved : OutcomeClasses.NoSignificantImprovement;
            outcome.Reason = significant
                ? $"{outcome.BestId} beats the baseline beyond the uncertainty band ({string.Join(", ", best.Where(g => g.Significant).Select(g => $"{g.Objective} {Pct(g.RelativeGain)} > band {Pct(g.Band)}"))})."
                : $"No variant beats the baseline by more than the uncertainty band (best: {outcome.BestId}, {string.Join(", ", best.Select(g => $"{g.Objective} {Pct(g.RelativeGain)} vs band {Pct(g.Band)}"))}).";
            outcome.Notes = outcome.Notes.Distinct().ToList();
            return outcome;
        }

        /// <summary><c>true</c>/<c>false</c> when decidable from stored constraint values, else <c>null</c>.</summary>
        public static bool? MeetsReference(ModelRecord r, IReadOnlyList<SpecConstraint> referenceConstraints)
        {
            foreach (SpecConstraint rc in referenceConstraints.Where(c => !c.IsGate))
            {
                double? actual = ConstraintActual(r, rc);
                if (actual == null) return null;
                bool ok = rc.Kind == "AtLeast" ? actual.Value >= rc.Limit : actual.Value <= rc.Limit;
                if (!ok) return false;
            }
            return true;
        }

        public static double? ConstraintActual(ModelRecord r, SpecConstraint rc)
        {
            ConstraintEvaluation? c = r.Constraints.FirstOrDefault(x => string.Equals(x.Name, rc.Name, StringComparison.Ordinal));
            if (c != null && float.IsFinite(c.ActualValue)) return c.ActualValue;
            foreach (string key in new[] { rc.Metric, rc.Name }.Where(k => !string.IsNullOrWhiteSpace(k))!)
                if (r.PassiveParameters.TryGetValue(key!, out float v) && float.IsFinite(v)) return v;
            return null;
        }

        public static double? ObjectiveValue(ModelRecord r, SpecObjective ro)
        {
            ObjectiveValue? o = r.Objectives.FirstOrDefault(x => string.Equals(x.Name, ro.Name, StringComparison.Ordinal));
            double? value = o != null && float.IsFinite(o.Value) ? o.Value : null;
            if (value == null)
            {
                foreach (string key in new[] { ro.Metric, ro.Name }.Where(k => !string.IsNullOrWhiteSpace(k))!)
                    if (r.PassiveParameters.TryGetValue(key!, out float v) && float.IsFinite(v)) { value = v; break; }
                if (value != null && string.Equals(ro.Transform, "Abs", StringComparison.OrdinalIgnoreCase)) value = Math.Abs(value.Value);
            }
            return value;
        }

        private static List<ObjectiveGain>? Gains(
            ModelRecord baseline, ModelRecord candidate, IReadOnlyList<SpecObjective> objectives,
            DocumentedAccuracy? documentedAccuracy, double floor, List<string> notes)
        {
            var gains = new List<ObjectiveGain>();
            foreach (SpecObjective ro in objectives)
            {
                double? b = ObjectiveValue(baseline, ro);
                double? c = ObjectiveValue(candidate, ro);
                if (b == null || c == null) return null;
                bool minimize = !string.Equals(ro.Direction, "Maximize", StringComparison.OrdinalIgnoreCase);
                double scale = Math.Max(Math.Abs(b.Value), 1e-12);
                double gain = (minimize ? b.Value - c.Value : c.Value - b.Value) / scale;

                double ub = RelativeUncertainty(baseline, ro), uc = RelativeUncertainty(candidate, ro);
                double? doc = documentedAccuracy?.Invoke(ro.Metric ?? ro.Name);
                double systematic = Math.Max(doc ?? 0.0, floor);
                double band = CoverageFactor * Math.Sqrt(ub * ub + uc * uc) + systematic;
                var sources = new List<string>();
                if (ub > 0 || uc > 0) sources.Add("iterative Uncertainty_*");
                if (doc.HasValue) sources.Add($"documented preset accuracy {Pct(doc.Value)}");
                else notes.Add($"No documented discretization accuracy for {ro.Metric ?? ro.Name}; band uses iterative uncertainty and MinSignificantImprovement only.");
                if (floor > 0 && floor >= (doc ?? 0)) sources.Add($"MinSignificantImprovement {Pct(floor)}");

                gains.Add(new ObjectiveGain
                {
                    Objective = ro.Name,
                    Direction = minimize ? "Minimize" : "Maximize",
                    Baseline = b.Value,
                    Value = c.Value,
                    RelativeGain = Math.Round(gain, 6),
                    Band = Math.Round(band, 6),
                    Significant = gain > band,
                    SignificantlyWorse = gain < -band,
                    BandSource = sources.Count == 0 ? "none (band 0)" : string.Join(" + ", sources)
                });
            }
            return gains;
        }

        /// <summary><c>Uncertainty_&lt;Metric&gt;</c>, or any stage-prefixed <c>&lt;Stage&gt;_Uncertainty_&lt;Name&gt;</c>.</summary>
        public static double RelativeUncertainty(ModelRecord r, SpecObjective ro)
        {
            foreach (string key in new[] { ro.Metric, ro.Name }.Where(k => !string.IsNullOrWhiteSpace(k))!)
                if (MetricUncertainty.TryGet(r, key!, out double u)) return u;
            string suffix = MetricUncertainty.Prefix + ro.Name;
            foreach (var (key, value) in r.PassiveParameters)
                if (key.EndsWith(suffix, StringComparison.Ordinal) && float.IsFinite(value) && value >= 0)
                    return Math.Min(value, MetricUncertainty.MaximumRelative);
            return 0.0;
        }

        private static string Pct(double v) => (v * 100).ToString("0.##", CultureInfo.InvariantCulture) + " %";
    }
}
