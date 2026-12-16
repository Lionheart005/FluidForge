using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Selects a subset of <see cref="CandidateRecord"/> items according to a <see cref="WorkflowStepConfig"/>
    /// (<c>TopK</c>, <c>ParetoFront</c>, <c>ParetoKnee</c>, <c>ParetoSpread</c>, or <c>ExplicitIds</c>),
    /// applying feasibility and metric filter constraints first.
    /// </summary>
    public static class CandidateSelector
    {
        public static readonly IReadOnlyCollection<string> SupportedStrategies = new[]
        {
            "TopK",
            "ParetoFront",
            "ParetoKnee",
            "ParetoSpread",
            "ExplicitIds"
        };

        /// <summary>
        /// Filters and selects candidates according to <paramref name="step"/>.
        /// </summary>
        public static List<CandidateRecord> Select(IReadOnlyList<CandidateRecord> candidates, WorkflowStepConfig step)
        {
            ArgumentNullException.ThrowIfNull(candidates);
            ArgumentNullException.ThrowIfNull(step);

            List<CandidateRecord> pool = ApplyFilters(candidates, step);
            if (pool.Count == 0)
                return new List<CandidateRecord>();

            string strategy = string.IsNullOrWhiteSpace(step.Strategy) ? "TopK" : step.Strategy.Trim();
            int count = Math.Max(1, step.Count);

            if (strategy.Equals("TopK", StringComparison.OrdinalIgnoreCase))
                return SelectTopK(pool, count);

            if (strategy.Equals("ParetoFront", StringComparison.OrdinalIgnoreCase))
                return SelectParetoFront(pool);

            if (strategy.Equals("ParetoKnee", StringComparison.OrdinalIgnoreCase))
                return SelectParetoKnee(pool, count);

            if (strategy.Equals("ParetoSpread", StringComparison.OrdinalIgnoreCase))
                return SelectParetoSpread(pool, count);

            if (strategy.Equals("ExplicitIds", StringComparison.OrdinalIgnoreCase))
                return SelectExplicitIds(pool, step.ExplicitIds);

            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} Unknown selection strategy '{step.Strategy}' in step '{step.Id}'. "
                + $"Supported: {string.Join(", ", SupportedStrategies)}.");
        }

        /// <summary>
        /// Applies <see cref="WorkflowStepConfig.FeasibleOnly"/> and <see cref="WorkflowStepConfig.Filter"/> constraints.
        /// </summary>
        public static List<CandidateRecord> ApplyFilters(IReadOnlyList<CandidateRecord> candidates, WorkflowStepConfig step)
        {
            var filtered = new List<CandidateRecord>(candidates.Count);
            foreach (CandidateRecord candidate in candidates)
            {
                if (step.FeasibleOnly && (!candidate.Feasible || candidate.SimulationFailed))
                    continue;

                if (step.Filter != null && step.Filter.Count > 0 && !PassesMetricFilters(candidate, step.Filter))
                    continue;

                filtered.Add(candidate);
            }
            return filtered;
        }

        /// <summary>
        /// Computes the non-dominated Pareto front from <paramref name="candidates"/> using their
        /// <see cref="CandidateRecord.Objectives"/> (respecting <see cref="OptimizationDirection"/>).
        /// Falls back to <see cref="CandidateRecord.ParetoOptimal"/> or descending <see cref="CandidateRecord.Fitness"/>
        /// when no objectives are present.
        /// </summary>
        public static List<CandidateRecord> ComputeNonDominatedFront(IReadOnlyList<CandidateRecord> candidates)
        {
            if (candidates.Count == 0)
                return new List<CandidateRecord>();

            var withVectors = ExtractMinimizedVectors(candidates);
            if (withVectors.Count == 0)
            {
                var flagged = candidates.Where(c => c.ParetoOptimal).ToList();
                if (flagged.Count > 0)
                    return SortByFitness(flagged);

                return SortByFitness(candidates);
            }

            var front = new List<(CandidateRecord Candidate, double[] Vec)>();
            for (int i = 0; i < withVectors.Count; i++)
            {
                bool dominated = false;
                double[] vecI = withVectors[i].Vec;
                for (int j = 0; j < withVectors.Count; j++)
                {
                    if (i == j) continue;
                    if (Dominates(withVectors[j].Vec, vecI))
                    {
                        dominated = true;
                        break;
                    }
                }

                if (!dominated)
                    front.Add(withVectors[i]);
            }

            front.Sort((a, b) =>
            {
                int cmp = a.Vec[0].CompareTo(b.Vec[0]);
                return cmp != 0 ? cmp : string.Compare(a.Candidate.CandidateId, b.Candidate.CandidateId, StringComparison.Ordinal);
            });

            return front.Select(f => f.Candidate).ToList();
        }

        private static List<CandidateRecord> SelectTopK(List<CandidateRecord> pool, int count)
            => SortByFitness(pool).Take(count).ToList();

        private static List<CandidateRecord> SelectParetoFront(List<CandidateRecord> pool)
            => ComputeNonDominatedFront(pool);

        private static List<CandidateRecord> SelectParetoKnee(List<CandidateRecord> pool, int count)
        {
            List<CandidateRecord> front = ComputeNonDominatedFront(pool);
            if (front.Count <= count)
                return front;

            var vectors = ExtractMinimizedVectors(front);
            if (vectors.Count == 0)
                return SortByFitness(front).Take(count).ToList();

            double[][] normalized = NormalizeVectors(vectors.Select(v => v.Vec).ToList());

            var ranked = new List<(CandidateRecord Candidate, double Distance)>(vectors.Count);
            for (int i = 0; i < vectors.Count; i++)
            {
                double sumSq = 0.0;
                for (int d = 0; d < normalized[i].Length; d++)
                    sumSq += normalized[i][d] * normalized[i][d];
                ranked.Add((vectors[i].Candidate, Math.Sqrt(sumSq)));
            }

            ranked.Sort((a, b) =>
            {
                int cmp = a.Distance.CompareTo(b.Distance);
                if (cmp != 0) return cmp;
                int fitCmp = CompareFitnessDescending(a.Candidate.Fitness, b.Candidate.Fitness);
                return fitCmp != 0 ? fitCmp : string.Compare(a.Candidate.CandidateId, b.Candidate.CandidateId, StringComparison.Ordinal);
            });

            return ranked.Take(count).Select(r => r.Candidate).ToList();
        }

        private static List<CandidateRecord> SelectParetoSpread(List<CandidateRecord> pool, int count)
        {
            List<CandidateRecord> front = ComputeNonDominatedFront(pool);
            if (front.Count <= count)
                return front;

            var vectors = ExtractMinimizedVectors(front);
            if (vectors.Count == 0)
                return SortByFitness(front).Take(count).ToList();

            double[][] normalized = NormalizeVectors(vectors.Select(v => v.Vec).ToList());
            int dim = normalized[0].Length;

            var selectedIndices = new List<int>(count);
            var selectedSet = new HashSet<int>();

            // Step 1: pick extreme points (minimum along each objective dimension).
            for (int d = 0; d < dim && selectedIndices.Count < count; d++)
            {
                int bestIdx = -1;
                double bestVal = double.PositiveInfinity;
                for (int i = 0; i < normalized.Length; i++)
                {
                    if (selectedSet.Contains(i)) continue;
                    double v = normalized[i][d];
                    if (v < bestVal
                        || (Math.Abs(v - bestVal) <= 1e-12 && bestIdx >= 0
                            && string.Compare(vectors[i].Candidate.CandidateId, vectors[bestIdx].Candidate.CandidateId, StringComparison.Ordinal) < 0))
                    {
                        bestVal = v;
                        bestIdx = i;
                    }
                }

                if (bestIdx >= 0 && selectedSet.Add(bestIdx))
                    selectedIndices.Add(bestIdx);
            }

            // Step 2: iteratively add the point with maximum minimum-distance to already selected points (farthest-point sampling).
            while (selectedIndices.Count < count && selectedIndices.Count < normalized.Length)
            {
                int bestIdx = -1;
                double bestMinDist = -1.0;

                for (int i = 0; i < normalized.Length; i++)
                {
                    if (selectedSet.Contains(i)) continue;

                    double minDist = double.PositiveInfinity;
                    foreach (int s in selectedIndices)
                    {
                        double dist = EuclideanDistance(normalized[i], normalized[s]);
                        if (dist < minDist) minDist = dist;
                    }

                    if (minDist > bestMinDist + 1e-12
                        || (Math.Abs(minDist - bestMinDist) <= 1e-12 && bestIdx >= 0
                            && string.Compare(vectors[i].Candidate.CandidateId, vectors[bestIdx].Candidate.CandidateId, StringComparison.Ordinal) < 0))
                    {
                        bestMinDist = minDist;
                        bestIdx = i;
                    }
                }

                if (bestIdx < 0) break;
                selectedSet.Add(bestIdx);
                selectedIndices.Add(bestIdx);
            }

            return selectedIndices.Select(idx => vectors[idx].Candidate).ToList();
        }

        private static List<CandidateRecord> SelectExplicitIds(List<CandidateRecord> pool, List<string>? explicitIds)
        {
            if (explicitIds == null || explicitIds.Count == 0)
                return new List<CandidateRecord>();

            var lookup = new Dictionary<string, CandidateRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (CandidateRecord candidate in pool)
            {
                if (!string.IsNullOrWhiteSpace(candidate.CandidateId) && !lookup.ContainsKey(candidate.CandidateId))
                    lookup[candidate.CandidateId] = candidate;
            }

            var result = new List<CandidateRecord>();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in explicitIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string id = rawId.Trim();
                if (added.Add(id) && lookup.TryGetValue(id, out CandidateRecord? match))
                    result.Add(match);
            }
            return result;
        }

        private static bool PassesMetricFilters(CandidateRecord candidate, IReadOnlyList<StageGateConstraintDto> filters)
        {
            foreach (StageGateConstraintDto filter in filters)
            {
                if (string.IsNullOrWhiteSpace(filter.Metric)) continue;

                float value;
                if (candidate.Metrics.TryGetValue(filter.Metric, out float metricVal))
                {
                    value = metricVal;
                }
                else if (string.Equals(filter.Metric, "Fitness", StringComparison.OrdinalIgnoreCase))
                {
                    value = candidate.Fitness;
                }
                else
                {
                    return false;
                }

                if (!float.IsFinite(value))
                    return false;

                string op = (filter.Op ?? "<=").Trim();
                bool ok = op switch
                {
                    "<=" => value <= filter.Limit,
                    "<" => value < filter.Limit,
                    ">=" => value >= filter.Limit,
                    ">" => value > filter.Limit,
                    "==" => MathF.Abs(value - filter.Limit) <= 1e-6f,
                    _ => throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Unsupported filter operator '{filter.Op}' for metric '{filter.Metric}'.")
                };

                if (!ok) return false;
            }
            return true;
        }

        private static List<CandidateRecord> SortByFitness(IEnumerable<CandidateRecord> items)
        {
            var list = items.ToList();
            list.Sort((a, b) =>
            {
                int cmp = CompareFitnessDescending(a.Fitness, b.Fitness);
                return cmp != 0 ? cmp : string.Compare(a.CandidateId, b.CandidateId, StringComparison.Ordinal);
            });
            return list;
        }

        private static int CompareFitnessDescending(float a, float b)
        {
            bool aFinite = float.IsFinite(a);
            bool bFinite = float.IsFinite(b);
            if (aFinite && !bFinite) return -1;
            if (!aFinite && bFinite) return 1;
            if (!aFinite && !bFinite) return 0;
            return b.CompareTo(a);
        }

        private static List<(CandidateRecord Candidate, double[] Vec)> ExtractMinimizedVectors(IReadOnlyList<CandidateRecord> candidates)
        {
            CandidateRecord? reference = candidates.FirstOrDefault(c => c.Objectives != null && c.Objectives.Count > 0);
            if (reference == null)
                return new List<(CandidateRecord, double[])>();

            var specs = reference.Objectives.Select(o => (o.Name, o.Direction)).ToList();
            var result = new List<(CandidateRecord, double[])>(candidates.Count);

            foreach (CandidateRecord c in candidates)
            {
                if (c.Objectives == null || c.Objectives.Count < specs.Count)
                    continue;

                var vec = new double[specs.Count];
                bool valid = true;
                for (int i = 0; i < specs.Count; i++)
                {
                    ObjectiveValue? match = c.Objectives.FirstOrDefault(
                        o => string.Equals(o.Name, specs[i].Name, StringComparison.OrdinalIgnoreCase));
                    if (match == null || !float.IsFinite(match.Value))
                    {
                        valid = false;
                        break;
                    }

                    vec[i] = specs[i].Direction == OptimizationDirection.Maximize ? -match.Value : match.Value;
                }

                if (valid)
                    result.Add((c, vec));
            }

            return result;
        }

        private static bool Dominates(double[] a, double[] b)
        {
            bool strictlyBetter = false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] > b[i] + 1e-12) return false;
                if (a[i] < b[i] - 1e-12) strictlyBetter = true;
            }
            return strictlyBetter;
        }

        private static double[][] NormalizeVectors(IReadOnlyList<double[]> vectors)
        {
            int n = vectors.Count;
            int dim = vectors[0].Length;
            double[] mins = new double[dim];
            double[] maxs = new double[dim];

            for (int d = 0; d < dim; d++)
            {
                mins[d] = double.PositiveInfinity;
                maxs[d] = double.NegativeInfinity;
            }

            for (int i = 0; i < n; i++)
            {
                for (int d = 0; d < dim; d++)
                {
                    double v = vectors[i][d];
                    if (v < mins[d]) mins[d] = v;
                    if (v > maxs[d]) maxs[d] = v;
                }
            }

            var normalized = new double[n][];
            for (int i = 0; i < n; i++)
            {
                normalized[i] = new double[dim];
                for (int d = 0; d < dim; d++)
                {
                    double span = maxs[d] - mins[d];
                    normalized[i][d] = span > 1e-12 ? (vectors[i][d] - mins[d]) / span : 0.0;
                }
            }

            return normalized;
        }

        private static double EuclideanDistance(double[] a, double[] b)
        {
            double sum = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                double diff = a[i] - b[i];
                sum += diff * diff;
            }
            return Math.Sqrt(sum);
        }
    }
}
