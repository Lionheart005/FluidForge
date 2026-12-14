using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Core
{
    internal sealed class SurrogateSlot
    {
        public string Name = "";
        public ISurrogateModel Model = null!;
        public bool Log;
        public double OutputVariance = 1.0;

        public double Forward(double value) => Log ? Math.Log(value) : value;
        public double Back(double value) => Log ? Math.Exp(value) : value;
    }

    internal sealed class ConstraintSlot
    {
        public string Name = "";
        public ISurrogateModel Model = null!;
        public bool IsPreSolve;
    }

    internal sealed class ObjectiveSlot
    {
        public string Name = "";
        public OptimizationDirection Direction;
        public ISurrogateModel Model = null!;
        public double MinObserved;
        public double MaxObserved;
        public double Span;

        public double Orient(double rawValue) => Direction == OptimizationDirection.Minimize ? -rawValue : rawValue;
        public double Normalize(double orientedValue) => Span < 1e-12 ? 0.5 : (orientedValue - MinObserved) / Span;
    }

    internal sealed class FittedEnsemble
    {
        public List<SurrogateSlot> Slots = new();
        public List<ObjectiveSlot> ObjectiveSlots = new();
        public List<ConstraintSlot> ConstraintSlots = new();
        public bool IsMultiObjective => ObjectiveSlots.Count >= 2;
        public double[][] FeasibleNormalizedObjectives = Array.Empty<double[]>();
        public double[][] ParetoPoints = Array.Empty<double[]>();
        public double[][] ParetoNormalizedObjectives = Array.Empty<double[]>();
        public double[] ParetoMin = Array.Empty<double>();
        public double[] ParetoSpan = Array.Empty<double>();
        public bool HasFeasibleIncumbent = true;
        public bool FitnessLog;
        public double BestTransformed;
        public double InitialBestTransformed;

        /// <summary>
        /// How far below the current best (in transformed units) a point is still considered "plausibly good":
        /// half the fitness when log-transformed, otherwise half the spread of observed values.
        /// </summary>
        public double PlausibleGap;

        /// <summary>Smaller expected improvement (transformed units) counts as "none": 0.2% when log-transformed.</summary>
        public double MeaningfulImprovement;
        public double Offset;
        public double[][] Z = Array.Empty<double[]>();
        public IReadOnlyList<double[]> Excluded = Array.Empty<double[]>();

        /// <summary>Proposals already chosen in the current round: repelled from one another to avoid near-duplicates.</summary>
        public List<double[]> Chosen = new();

        /// <summary>Learns "evaluation succeeds" (1) vs. "crashes" (0); <c>null</c> when there are no failures.</summary>
        public ISurrogateModel? SuccessModel;
        public double RepulsionRadius;
        public double[] Relevance = Array.Empty<double>();

        public double T(double fitness) => FitnessLog ? Math.Log(fitness) : fitness;
    }

    /// <summary>
    /// Manages surrogate models (fitness or per-metric, plus success model) and training set selection.
    /// </summary>
    internal sealed class SurrogateModelEnsemble
    {
        internal const int FullSamples = 128;
        private const double ImprovementOffset = 0.01;

        private readonly IFitnessCalculator _fitness;
        private readonly BayesTuning _tuning;
        private readonly Func<ISurrogateModel> _modelFactory;
        private readonly Dictionary<string, ISurrogateModel> _models = new();
        private readonly HashSet<ModelRecord> _checkedRecords = new();
        private readonly ModelRecord _scratch = new();

        private SimulationConfig _simulationConfig = new();
        private double[]? _lastRelevance;

        public SurrogateModelEnsemble(
            IFitnessCalculator fitness,
            BayesTuning tuning,
            Func<ISurrogateModel> modelFactory)
        {
            _fitness = fitness;
            _tuning = tuning;
            _modelFactory = modelFactory;
        }

        /// <summary>Effective mode after resolving "Auto" and any fallback.</summary>
        public SurrogateTargetMode ActiveMode { get; private set; } = SurrogateTargetMode.Fitness;

        public void Initialize(SurrogateTargetMode mode, SimulationConfig simulationConfig)
        {
            ActiveMode = mode;
            _simulationConfig = simulationConfig;
        }

        /// <summary>
        /// When more usable evaluations exist than <c>MaxTrainingPoints</c>, keeps the top 10%
        /// by fitness (or current Pareto-front points in multi-objective mode) and those closest to the center.
        /// </summary>
        public List<int> SelectTrainingIndices(SurrogateTrainingSet training, double[] center, bool protectPareto = false)
        {
            int n = training.Records.Count;
            int cap = _tuning.MaxTrainingPoints;
            if (n <= cap) return Enumerable.Range(0, n).ToList();

            int keepBest = Math.Max(1, (int)Math.Ceiling(0.1 * cap));
            var chosen = new HashSet<int>();

            if (protectPareto)
            {
                bool[] paretoMask = ParetoFrontCalculator.ComputeParetoMask(training.Records);
                int maxPareto = Math.Max(keepBest, cap / 2);
                for (int i = 0; i < n && chosen.Count < maxPareto; i++)
                {
                    if (paretoMask[i]) chosen.Add(i);
                }
            }

            if (chosen.Count < keepBest)
            {
                var byFitness = Enumerable.Range(0, n)
                    .OrderByDescending(i => training.Records[i].Fitness)
                    .ThenBy(i => i);
                foreach (int i in byFitness)
                {
                    chosen.Add(i);
                    if (chosen.Count >= keepBest) break;
                }
            }

            double[] weights = _lastRelevance != null && _lastRelevance.Length == center.Length
                ? _lastRelevance
                : Enumerable.Repeat(1.0, center.Length).ToArray();

            var byDistance = Enumerable.Range(0, n)
                .Where(i => !chosen.Contains(i))
                .OrderBy(i => WeightedDistance(training.Inputs[i], center, weights))
                .ThenBy(i => i)
                .Take(cap - chosen.Count);
            foreach (int i in byDistance) chosen.Add(i);

            return chosen.OrderBy(i => i).ToList();
        }

        public bool CanUseMultiObjective(SurrogateTrainingSet training, string? multiObjectiveAcquisition)
        {
            if (string.Equals((multiObjectiveAcquisition ?? "Auto").Trim(), "Scalar", StringComparison.OrdinalIgnoreCase))
                return false;
            if (_fitness is not IObjectiveEvaluator)
                return false;
            if (training.Records.Count < 3)
                return false;

            List<(string Name, OptimizationDirection Direction)> specs = ExtractObjectiveSpecs(training.Records);
            if (specs.Count < 2)
                return false;

            int completeRows = 0;
            foreach (ModelRecord record in training.Records)
            {
                if (TryExtractOrientedObjectives(record, specs, out _))
                    completeRows++;
            }

            return completeRows >= 3;
        }

        public FittedEnsemble FitMultiObjectiveModels(SurrogateTrainingSet training, List<int> selected, int dimension)
        {
            var fit = new FittedEnsemble();
            bool hasConstraints = training.AllConstraintRecords.Count > 0;
            List<(string Name, OptimizationDirection Direction)> specs = ExtractObjectiveSpecs(training.Records);
            if (specs.Count < 2)
                throw new SurrogateFitException("Multi-objective ParEGO requires at least 2 consistent objectives.");

            int objCount = specs.Count;
            foreach (var (name, direction) in specs)
            {
                var rows = new List<int>(selected.Count);
                var rawValues = new List<double>(selected.Count);
                var orientedValues = new List<double>(selected.Count);

                foreach (int idx in selected)
                {
                    ModelRecord r = training.Records[idx];
                    ObjectiveValue? match = FindObjective(r, name);
                    if (match != null && float.IsFinite(match.Value))
                    {
                        double raw = match.Value;
                        double oriented = direction == OptimizationDirection.Minimize ? -raw : raw;
                        rows.Add(idx);
                        rawValues.Add(raw);
                        orientedValues.Add(oriented);
                    }
                }

                if (rows.Count < 3)
                    throw new SurrogateFitException($"Objective '{name}' has only {rows.Count} valid value(s) (at least 3 required).");

                double minObs = orientedValues.Min();
                double maxObs = orientedValues.Max();
                double span = maxObs - minObs;

                var slot = new ObjectiveSlot
                {
                    Name = name,
                    Direction = direction,
                    Model = ModelFor($"__Obj_{name}"),
                    MinObserved = minObs,
                    MaxObserved = maxObs,
                    Span = span
                };

                var normOutputs = orientedValues.Select(slot.Normalize).ToList();
                var noise = new List<double>(rows.Count);
                for (int i = 0; i < rows.Count; i++)
                {
                    ModelRecord r = training.Records[rows[i]];
                    if (span >= 1e-12 && MetricUncertainty.TryGet(r, name, out double u))
                        noise.Add(Math.Pow(u * Math.Abs(rawValues[i]) / span, 2));
                    else
                        noise.Add(0.0);
                }

                slot.Model.Fit(rows.Select(i => training.Inputs[i]).ToList(), normOutputs, noise.Any(v => v > 0) ? noise : null);
                fit.ObjectiveSlots.Add(slot);
            }

            IReadOnlyList<ModelRecord> feasRecords = hasConstraints ? training.FeasibleRecords : training.Records;
            IReadOnlyList<double[]> feasInputs = hasConstraints ? training.FeasibleInputs : training.Inputs;
            var feasNormList = new List<double[]>(feasRecords.Count);
            var feasValidRecords = new List<ModelRecord>(feasRecords.Count);
            var feasValidInputs = new List<double[]>(feasRecords.Count);

            for (int i = 0; i < feasRecords.Count; i++)
            {
                if (TryExtractOrientedObjectives(feasRecords[i], specs, out double[] oriented))
                {
                    var norm = new double[objCount];
                    for (int m = 0; m < objCount; m++)
                        norm[m] = fit.ObjectiveSlots[m].Normalize(oriented[m]);
                    feasNormList.Add(norm);
                    feasValidRecords.Add(feasRecords[i]);
                    feasValidInputs.Add(feasInputs[i]);
                }
            }

            fit.FeasibleNormalizedObjectives = feasNormList.ToArray();
            fit.HasFeasibleIncumbent = !hasConstraints || fit.FeasibleNormalizedObjectives.Length > 0;
            fit.PlausibleGap = 0.5;
            fit.MeaningfulImprovement = fit.HasFeasibleIncumbent ? 1e-4 : 0.0;

            if (feasValidRecords.Count > 0)
            {
                bool[] pMask = ParetoFrontCalculator.ComputeParetoMask(feasValidRecords);
                var pPts = new List<double[]>();
                var pNorms = new List<double[]>();
                for (int i = 0; i < feasValidRecords.Count; i++)
                {
                    if (pMask[i])
                    {
                        pPts.Add(feasValidInputs[i]);
                        pNorms.Add(feasNormList[i]);
                    }
                }
                fit.ParetoPoints = pPts.ToArray();
                fit.ParetoNormalizedObjectives = pNorms.ToArray();
            }

            // Compute Nadir-Utopia box on the Pareto front so Chebyshev weights are invariant to bad DoE outliers.
            fit.ParetoMin = new double[objCount];
            fit.ParetoSpan = Enumerable.Repeat(1.0, objCount).ToArray();
            if (fit.ParetoNormalizedObjectives.Length >= 2)
            {
                for (int m = 0; m < objCount; m++)
                {
                    double lo = fit.ParetoNormalizedObjectives.Min(p => p[m]);
                    double hi = fit.ParetoNormalizedObjectives.Max(p => p[m]);
                    if (hi - lo > 1e-6)
                    {
                        fit.ParetoMin[m] = lo;
                        fit.ParetoSpan[m] = hi - lo;
                    }
                }
            }

            if (hasConstraints)
                FitConstraintModels(training, fit);

            fit.Relevance = CombineMultiObjectiveRelevance(fit, dimension);
            _lastRelevance = fit.Relevance;
            return fit;
        }

        private static List<(string Name, OptimizationDirection Direction)> ExtractObjectiveSpecs(IReadOnlyList<ModelRecord> records)
        {
            var specs = new List<(string, OptimizationDirection)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModelRecord r in records)
            {
                if (r.Objectives.Count < 2) continue;
                foreach (ObjectiveValue o in r.Objectives)
                {
                    if (!string.IsNullOrWhiteSpace(o.Name) && seen.Add(o.Name))
                        specs.Add((o.Name, o.Direction));
                }
                if (specs.Count >= 2) break;
            }
            return specs;
        }

        private static ObjectiveValue? FindObjective(ModelRecord record, string name)
        {
            foreach (ObjectiveValue o in record.Objectives)
                if (string.Equals(o.Name, name, StringComparison.Ordinal)) return o;
            return null;
        }

        private static bool TryExtractOrientedObjectives(
            ModelRecord record,
            List<(string Name, OptimizationDirection Direction)> specs,
            out double[] oriented)
        {
            oriented = new double[specs.Count];
            for (int m = 0; m < specs.Count; m++)
            {
                ObjectiveValue? o = FindObjective(record, specs[m].Name);
                if (o == null || !float.IsFinite(o.Value)) return false;
                oriented[m] = specs[m].Direction == OptimizationDirection.Minimize ? -o.Value : o.Value;
            }
            return true;
        }

        private static double[] CombineMultiObjectiveRelevance(FittedEnsemble fit, int dimension)
        {
            var sums = new double[dimension];
            int models = 0;
            foreach (ObjectiveSlot slot in fit.ObjectiveSlots)
            {
                IReadOnlyList<double>? rel = slot.Model.ParameterRelevance;
                for (int i = 0; i < dimension; i++)
                    sums[i] += rel != null && rel.Count == dimension ? rel[i] : 1.0;
                models++;
            }
            foreach (ConstraintSlot slot in fit.ConstraintSlots)
            {
                IReadOnlyList<double>? rel = slot.Model.ParameterRelevance;
                for (int i = 0; i < dimension; i++)
                    sums[i] += rel != null && rel.Count == dimension ? rel[i] : 1.0;
                models++;
            }
            if (models == 0) return Enumerable.Repeat(1.0, dimension).ToArray();
            for (int i = 0; i < dimension; i++) sums[i] /= models;
            return sums;
        }

        private static double WeightedDistance(double[] a, double[] b, double[] weights)
        {
            double sum = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                double diff = (a[i] - b[i]) * weights[i];
                sum += diff * diff;
            }
            return sum;
        }

        private ISurrogateModel ModelFor(string name)
        {
            if (!_models.TryGetValue(name, out ISurrogateModel? model))
            {
                model = _modelFactory();
                _models[name] = model;
            }
            return model;
        }

        public FittedEnsemble FitModels(SurrogateTrainingSet training, List<int> selected, int dimension)
        {
            var fit = new FittedEnsemble();
            bool hasConstraints = training.AllConstraintRecords.Count > 0;
            fit.HasFeasibleIncumbent = !hasConstraints || training.FeasibleRecords.Count > 0;

            double bestFitness = hasConstraints && fit.HasFeasibleIncumbent
                ? training.FeasibleRecords.Max(r => r.Fitness)
                : training.Records.Max(r => r.Fitness);
            bool allPositive = training.Records.All(r => r.Fitness > 0);
            fit.FitnessLog = allPositive;
            fit.BestTransformed = fit.T(bestFitness);
            fit.InitialBestTransformed = fit.BestTransformed;
            double fitnessSpread = Math.Sqrt(Variance(training.Records.Select(r => (double)r.Fitness).ToList()));
            fit.PlausibleGap = allPositive ? Math.Log(2.0) : 0.5 * fitnessSpread;
            fit.MeaningfulImprovement = fit.HasFeasibleIncumbent
                ? (allPositive ? 0.002 : 0.002 * fitnessSpread)
                : 0.0;

            if (ActiveMode == SurrogateTargetMode.Fitness)
            {
                var inputs = selected.Select(i => training.Inputs[i]).ToList();
                var slot = new SurrogateSlot { Name = "Fitness", Log = allPositive };
                var outputs = selected.Select(i => slot.Forward(training.Records[i].Fitness)).ToList();

                slot.Model = ModelFor(slot.Name);
                slot.OutputVariance = Variance(outputs);

                // Known per-evaluation uncertainty (e.g., vortex shedding) as per-point observation noise.
                var noise = selected.Select(i =>
                {
                    ModelRecord r = training.Records[i];
                    if (!MetricUncertainty.TryGetFitness(r, _fitness.RequiredMetrics, out double u)) return 0.0;
                    return slot.Log ? u * u : Math.Pow(u * r.Fitness, 2);
                }).ToList();

                slot.Model.Fit(inputs, outputs, noise.Any(v => v > 0) ? noise : null);
                fit.Slots.Add(slot);

                fit.Offset = ImprovementOffset * Math.Sqrt(slot.OutputVariance);
            }
            else
            {
                foreach (string metric in _fitness.RequiredMetrics)
                {
                    var rows = selected
                        .Where(i => training.Records[i].PassiveParameters.TryGetValue(metric, out float v) && float.IsFinite(v))
                        .ToList();

                    if (rows.Count < 3)
                    {
                        throw new SurrogateFitException(
                            $"Metric '{metric}' has only {rows.Count} valid value(s) (at least 3 required).");
                    }

                    var values = rows.Select(i => (double)training.Records[i].PassiveParameters[metric]).ToList();
                    var slot = new SurrogateSlot { Name = metric, Log = values.All(v => v > 0) };
                    var outputs = values.Select(slot.Forward).ToList();

                    slot.Model = ModelFor(metric);
                    slot.OutputVariance = Variance(outputs);

                    var noise = rows.Select(i =>
                    {
                        ModelRecord r = training.Records[i];
                        if (!MetricUncertainty.TryGet(r, metric, out double u)) return 0.0;
                        return slot.Log ? u * u : Math.Pow(u * r.PassiveParameters[metric], 2);
                    }).ToList();

                    slot.Model.Fit(rows.Select(i => training.Inputs[i]).ToList(), outputs, noise.Any(v => v > 0) ? noise : null);
                    fit.Slots.Add(slot);
                }

                fit.Offset = 0.0;
            }

            if (hasConstraints)
            {
                FitConstraintModels(training, fit);
            }

            fit.Relevance = CombineRelevance(fit, dimension);
            _lastRelevance = fit.Relevance;
            return fit;
        }

        /// <summary>
        /// Fits only the constraint surrogate models when too few CFD evaluations succeeded
        /// (e.g., many initial DoE points violated a PreConstraint), allowing Bayes to steer
        /// immediately toward the feasible region via P(feasible).
        /// </summary>
        public FittedEnsemble FitConstraintOnly(SurrogateTrainingSet training, int dimension)
        {
            var fit = new FittedEnsemble
            {
                HasFeasibleIncumbent = false,
                PlausibleGap = 1.0,
                MeaningfulImprovement = 0.0
            };

            FitConstraintModels(training, fit);
            if (fit.ConstraintSlots.Count == 0)
            {
                throw new SurrogateFitException("No constraint has at least 3 valid margin observations.");
            }

            fit.Relevance = CombineConstraintRelevance(fit, dimension);
            _lastRelevance = fit.Relevance;
            return fit;
        }

        private void FitConstraintModels(SurrogateTrainingSet training, FittedEnsemble fit)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModelRecord record in training.AllConstraintRecords)
            {
                foreach (ConstraintEvaluation c in record.Constraints)
                {
                    if (seen.Add(c.Name)) names.Add(c.Name);
                }
            }

            foreach (string name in names)
            {
                var inputs = new List<double[]>();
                var margins = new List<double>();
                bool isPreSolve = false;

                for (int i = 0; i < training.AllConstraintRecords.Count; i++)
                {
                    ModelRecord record = training.AllConstraintRecords[i];
                    ConstraintEvaluation? match = null;
                    foreach (ConstraintEvaluation c in record.Constraints)
                    {
                        if (string.Equals(c.Name, name, StringComparison.Ordinal))
                        {
                            match = c;
                            break;
                        }
                    }

                    if (match != null && float.IsFinite(match.Margin))
                    {
                        inputs.Add(training.AllConstraintInputs[i]);
                        margins.Add(match.Margin);
                        if (match.IsPreSolve) isPreSolve = true;
                    }
                }

                if (inputs.Count < 3) continue;

                ISurrogateModel model = ModelFor($"__Constraint_{name}");
                model.Fit(inputs, margins);
                fit.ConstraintSlots.Add(new ConstraintSlot
                {
                    Name = name,
                    Model = model,
                    IsPreSolve = isPreSolve
                });
            }
        }

        private static double[] CombineConstraintRelevance(FittedEnsemble fit, int dimension)
        {
            var sums = new double[dimension];
            int models = 0;
            foreach (ConstraintSlot slot in fit.ConstraintSlots)
            {
                IReadOnlyList<double>? relevance = slot.Model.ParameterRelevance;
                for (int i = 0; i < dimension; i++)
                    sums[i] += relevance != null && relevance.Count == dimension ? relevance[i] : 1.0;
                models++;
            }

            if (models == 0) return Enumerable.Repeat(1.0, dimension).ToArray();
            for (int i = 0; i < dimension; i++) sums[i] /= models;
            return sums;
        }

        public void FitSuccessModel(SurrogateTrainingSet training, FittedEnsemble fit)
        {
            if (training.FailedPoints.Count <= 0) return;

            var inputs = training.Inputs.Concat(training.FailedPoints).ToList();
            var labels = training.Inputs.Select(_ => 1.0).Concat(training.FailedPoints.Select(_ => 0.0)).ToList();
            fit.SuccessModel = ModelFor("__Success");
            fit.SuccessModel.Fit(inputs, labels);
        }

        private static double Variance(IReadOnlyList<double> values)
        {
            double mean = values.Average();
            double variance = values.Sum(v => (v - mean) * (v - mean)) / values.Count;
            return variance > 1e-18 ? variance : 1.0;
        }

        private static double[] CombineRelevance(FittedEnsemble fit, int dimension)
        {
            var sums = new double[dimension];
            int models = 0;

            foreach (SurrogateSlot slot in fit.Slots)
            {
                IReadOnlyList<double>? relevance = slot.Model.ParameterRelevance;
                for (int i = 0; i < dimension; i++) sums[i] += relevance != null && relevance.Count == dimension ? relevance[i] : 1.0;
                models++;
            }

            if (models == 0) return Enumerable.Repeat(1.0, dimension).ToArray();
            for (int i = 0; i < dimension; i++) sums[i] /= models;
            return sums;
        }

        /// <summary>
        /// Checks for each new evaluation whether fitness depends solely on declared metrics and
        /// active parameters. If not, the formula reads additional metrics and the run falls back
        /// to "Fitness" mode for robustness.
        /// </summary>
        public void VerifyMetricsMode(SurrogateTrainingSet training)
        {
            foreach (ModelRecord record in training.Records)
            {
                if (!_checkedRecords.Add(record)) continue;

                var passive = new Dictionary<string, float>();
                bool complete = true;
                foreach (string metric in _fitness.RequiredMetrics)
                {
                    if (record.PassiveParameters.TryGetValue(metric, out float value) && float.IsFinite(value))
                        passive[metric] = value;
                    else
                        complete = false;
                }
                if (!complete) continue;

                double probe = FitnessOf(new Dictionary<string, float>(record.ActiveParameters), passive);
                double reference = record.Fitness;
                if (!(Math.Abs(probe - reference) <= 1e-5 * Math.Max(1.0, Math.Abs(reference))))
                {
                    SimulationLog.Warning(
                        $"{OutputConventions.BayesTag} Fitness formula reads more than the declared metrics ({string.Join(", ", _fitness.RequiredMetrics)}): "
                        + $"cross-check {probe:G6} vs. {reference:G6} at iteration {record.Iteration}, variant {record.Variant}. "
                        + "Mode 'Metrics' is not possible; continuing with 'Fitness'.");
                    ActiveMode = SurrogateTargetMode.Fitness;
                    _models.Clear();
                    return;
                }
            }
        }

        /// <summary>Computes fitness on a scratch record using the project's formula. Never enters History.</summary>
        public double FitnessOf(Dictionary<string, float> active, Dictionary<string, float> passive)
        {
            _scratch.ActiveParameters = active;
            _scratch.PassiveParameters.Clear();
            foreach (var (key, value) in passive) _scratch.PassiveParameters[key] = value;
            _scratch.Fitness = 0f;
            _scratch.SimulationFailed = false;
            _scratch.Disqualified = false;

            _fitness.CalculateFitness(_scratch, _simulationConfig);
            return _scratch.Fitness;
        }
    }
}
