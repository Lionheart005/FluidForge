using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public sealed class BayesMultiObjectiveTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public BayesMultiObjectiveTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class Zdt1Evaluator : ObjectiveEvaluatorBase
        {
            private readonly int _d;
            public Zdt1Evaluator(int d = 4) => _d = d;

            public override IReadOnlyCollection<string> RequiredMetrics => new[] { "F1", "F2" };

            public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
            {
                double x1 = record.ActiveParameters["X1"];
                double sumTail = 0.0;
                for (int i = 2; i <= _d; i++) sumTail += record.ActiveParameters[$"X{i}"];
                double g = 1.0 + 9.0 * sumTail / (_d - 1);
                double f1 = x1;
                double f2 = g * (1.0 - Math.Sqrt(Math.Max(0.0, x1 / g)));

                record.PassiveParameters["F1"] = (float)f1;
                record.PassiveParameters["F2"] = (float)f2;

                return new EvaluationOutcome
                {
                    Objectives =
                    {
                        new ObjectiveValue("F1", (float)f1, OptimizationDirection.Minimize, Weight: 1.0f),
                        new ObjectiveValue("F2", (float)f2, OptimizationDirection.Minimize, Weight: 1.0f)
                    }
                };
            }
        }

        private sealed class ThreeObjectiveEvaluator : ObjectiveEvaluatorBase
        {
            public override IReadOnlyCollection<string> RequiredMetrics => new[] { "F1", "F2", "F3" };

            public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
            {
                double x1 = record.ActiveParameters["X1"];
                double x2 = record.ActiveParameters["X2"];
                double x3 = record.ActiveParameters["X3"];
                double g = (x3 - 0.5) * (x3 - 0.5);
                double f1 = (1.0 + g) * Math.Cos(0.5 * Math.PI * x1) * Math.Cos(0.5 * Math.PI * x2);
                double f2 = (1.0 + g) * Math.Cos(0.5 * Math.PI * x1) * Math.Sin(0.5 * Math.PI * x2);
                double f3 = (1.0 + g) * Math.Sin(0.5 * Math.PI * x1);

                record.PassiveParameters["F1"] = (float)f1;
                record.PassiveParameters["F2"] = (float)f2;
                record.PassiveParameters["F3"] = (float)f3;

                return new EvaluationOutcome
                {
                    Objectives =
                    {
                        new ObjectiveValue("F1", (float)f1, OptimizationDirection.Minimize, Weight: 1.0f),
                        new ObjectiveValue("F2", (float)f2, OptimizationDirection.Minimize, Weight: 1.0f),
                        new ObjectiveValue("F3", (float)f3, OptimizationDirection.Minimize, Weight: 1.0f)
                    }
                };
            }
        }

        private sealed class ConstrainedBiObjectiveEvaluator : ObjectiveEvaluatorBase
        {
            public override IReadOnlyCollection<string> RequiredMetrics => new[] { "F1", "F2" };

            public override EvaluationOutcome EvaluateObjectives(ModelRecord record, SimulationConfig config)
            {
                double x1 = record.ActiveParameters["X1"];
                double x2 = record.ActiveParameters["X2"];
                double f1 = x1;
                double f2 = (1.0 - x1) * (1.0 - x1) + 0.5 * (x2 - 0.5) * (x2 - 0.5);
                // Feasible disk: (x1 - 0.5)^2 + (x2 - 0.5)^2 <= 0.16 (radius 0.4)
                double distSq = (x1 - 0.5) * (x1 - 0.5) + (x2 - 0.5) * (x2 - 0.5);

                record.PassiveParameters["F1"] = (float)f1;
                record.PassiveParameters["F2"] = (float)f2;

                return new EvaluationOutcome
                {
                    Objectives =
                    {
                        new ObjectiveValue("F1", (float)f1, OptimizationDirection.Minimize, Weight: 1.0f),
                        new ObjectiveValue("F2", (float)f2, OptimizationDirection.Minimize, Weight: 1.0f)
                    },
                    Constraints =
                    {
                        ConstraintEvaluation.AtMost("DiskLimit", (float)distSq, 0.16f)
                    }
                };
            }
        }

        private sealed class UnavailableTransport : IExternalOptimizerTransport
        {
            public bool CheckAvailable(SimulationContext context, out string details)
            {
                details = "unavailable in test";
                return false;
            }

            public ExternalOptimizerResponse Ask(
                ExternalOptimizerRequest request, SimulationContext context, string requestFilePath, string responseFilePath)
                => throw new InvalidOperationException("Should not be called.");
        }

        private SimulationContext CreateContext(int dimensions, int iterations, int variants, string moMode = "Auto", int initSamples = 8)
        {
            var baseParams = new Dictionary<string, float>();
            var bounds = new Dictionary<string, (float Min, float Max)>();
            for (int i = 1; i <= dimensions; i++)
            {
                baseParams[$"X{i}"] = 0.5f;
                bounds[$"X{i}"] = (0f, 1f);
            }

            var project = new ProjectConfig
            {
                ProjectName = $"MO_{moMode}_{dimensions}D",
                BaseParameters = baseParams,
                ParameterBounds = bounds
            };

            var config = new SimulationConfig
            {
                MaxIterations = iterations,
                VariantsPerIteration = variants,
                OptimizationAlgorithm = "Bayes",
                UseRubberBandScaler = false,
                Bayes = new BayesConfig
                {
                    InitialSamples = initSamples,
                    MultiObjectiveAcquisition = moMode
                }
            };

            return new SimulationContext(config, project, Sub($"mo_{Guid.NewGuid():N}"));
        }

        private static void RunLoop(IOptimizationAlgorithm optimizer, SimulationContext ctx, int iterations, int variants)
        {
            for (int iter = 1; iter <= iterations; iter++)
            {
                var round = new List<ModelRecord>(variants);
                for (int v = 1; v <= variants; v++)
                {
                    var p = optimizer.GenerateParameters(ctx, iter, v, variants);
                    round.Add(new ModelRecord { Iteration = iter, Variant = v, ActiveParameters = p });
                }

                ModelRecord best = optimizer.EvaluateAndSelectBest(round, ctx);
                ctx.History.AddRange(round);
                if (iter < iterations)
                    optimizer.PrepareNextIteration(ctx, round, best);
            }
        }

        [Fact]
        public void Zdt1_4D_ParEGO_Outperforms_Scalar_In_Hypervolume_And_FrontSpread()
        {
            var eval = new Zdt1Evaluator(d: 4);
            var tuning = new BayesTuning { CandidatePool = 1000 };

            var ctxParEgo = CreateContext(4, iterations: 10, variants: 4, moMode: "ParEGO", initSamples: 8);
            var optParEgo = new BayesOptimizationAlgorithm(eval, ctxParEgo.Config.Bayes, new Random(123), tuning: tuning);
            RunLoop(optParEgo, ctxParEgo, iterations: 10, variants: 4);

            var ctxScalar = CreateContext(4, iterations: 10, variants: 4, moMode: "Scalar", initSamples: 8);
            var optScalar = new BayesOptimizationAlgorithm(eval, ctxScalar.Config.Bayes, new Random(123), tuning: tuning);
            RunLoop(optScalar, ctxScalar, iterations: 10, variants: 4);

            Assert.True(optParEgo.IsMultiObjectiveActive);
            Assert.False(optScalar.IsMultiObjectiveActive);

            // Evaluate 2D hypervolume against standard ZDT1 reference point (1.1, 1.5) and wide reference (1.1, 6.0)
            var ptsParEgo = ctxParEgo.History.Select(r => ((double)r.Objectives[0].Value, (double)r.Objectives[1].Value)).ToList();
            var ptsScalar = ctxScalar.History.Select(r => ((double)r.Objectives[0].Value, (double)r.Objectives[1].Value)).ToList();
            double hvTightParEgo = ParetoFrontCalculator.ComputeHypervolume2D(ptsParEgo, (1.1, 1.5));
            double hvTightScalar = ParetoFrontCalculator.ComputeHypervolume2D(ptsScalar, (1.1, 1.5));
            double hvParEgo = ParetoFrontCalculator.ComputeHypervolume2D(ptsParEgo, (1.1, 6.0));
            double hvScalar = ParetoFrontCalculator.ComputeHypervolume2D(ptsScalar, (1.1, 6.0));

            bool[] maskParEgo = ParetoFrontCalculator.ComputeParetoMask(ctxParEgo.History);
            bool[] maskScalar = ParetoFrontCalculator.ComputeParetoMask(ctxScalar.History);
            var pfParEgo = ctxParEgo.History.Where((_, i) => maskParEgo[i]).ToList();
            var pfScalar = ctxScalar.History.Where((_, i) => maskScalar[i]).ToList();

            var convParEgo = pfParEgo.Where(r => r.Objectives[1].Value <= 1.5f).ToList();
            var convScalar = pfScalar.Where(r => r.Objectives[1].Value <= 1.5f).ToList();
            double spreadParEgo = convParEgo.Count >= 2 ? convParEgo.Max(r => r.Objectives[0].Value) - convParEgo.Min(r => r.Objectives[0].Value) : 0.0;
            double spreadScalar = convScalar.Count >= 2 ? convScalar.Max(r => r.Objectives[0].Value) - convScalar.Min(r => r.Objectives[0].Value) : 0.0;

            _output.WriteLine(
                $"[ZDT1 4D, 40 evals] ParEGO: HV(1.1,1.5)={hvTightParEgo:F4}, HV(1.1,6)={hvParEgo:F4}, front={pfParEgo.Count} (conv={convParEgo.Count}), conv-spread={spreadParEgo:F3} | " +
                $"Scalar: HV(1.1,1.5)={hvTightScalar:F4}, HV(1.1,6)={hvScalar:F4}, front={pfScalar.Count} (conv={convScalar.Count}), conv-spread={spreadScalar:F3}");

            Assert.True(hvTightParEgo > hvTightScalar, $"Expected ParEGO tight HV ({hvTightParEgo:F4}) > Scalar ({hvTightScalar:F4}).");
            Assert.True(hvParEgo > hvScalar, $"Expected ParEGO HV ({hvParEgo:F4}) > Scalar HV ({hvScalar:F4}).");
            Assert.True(spreadParEgo > spreadScalar, $"Expected ParEGO converged F1 spread ({spreadParEgo:F3}) > Scalar ({spreadScalar:F3}).");
            Assert.True(pfParEgo.Count >= 5, $"Expected >= 5 Pareto points with ParEGO, got {pfParEgo.Count}.");
        }

        [Fact]
        public void ThreeObjective_3D_Produces_Genuine_3D_ParetoFront()
        {
            var eval = new ThreeObjectiveEvaluator();
            var tuning = new BayesTuning { CandidatePool = 800 };
            var ctx = CreateContext(3, iterations: 7, variants: 4, moMode: "Auto", initSamples: 8);
            var opt = new BayesOptimizationAlgorithm(eval, ctx.Config.Bayes, new Random(77), tuning: tuning);

            RunLoop(opt, ctx, iterations: 7, variants: 4);

            Assert.True(opt.IsMultiObjectiveActive);
            bool[] mask = ParetoFrontCalculator.ComputeParetoMask(ctx.History);
            int paretoCount = mask.Count(m => m);
            _output.WriteLine($"[3-Obj 3D, 28 evals] Pareto front count = {paretoCount}");
            Assert.True(paretoCount >= 4, $"Expected >= 4 non-dominated 3D Pareto points, got {paretoCount}.");
        }

        [Fact]
        public void Constrained_2Objective_Respects_Constraints_Via_PoF()
        {
            var eval = new ConstrainedBiObjectiveEvaluator();
            var tuning = new BayesTuning { CandidatePool = 800 };
            var ctx = CreateContext(2, iterations: 7, variants: 4, moMode: "Auto", initSamples: 6);
            var opt = new BayesOptimizationAlgorithm(eval, ctx.Config.Bayes, new Random(19), tuning: tuning);

            RunLoop(opt, ctx, iterations: 7, variants: 4);

            Assert.True(opt.IsMultiObjectiveActive);
            var feasible = ctx.History.Where(r => r.Feasible).ToList();
            bool[] mask = ParetoFrontCalculator.ComputeParetoMask(ctx.History);
            var pareto = ctx.History.Where((_, i) => mask[i]).ToList();

            _output.WriteLine($"[Constrained 2-Obj] feasible={feasible.Count}/{ctx.History.Count}, pareto={pareto.Count}");
            Assert.True(feasible.Count >= 10, $"Expected >= 10 feasible points, got {feasible.Count}.");
            Assert.True(pareto.Count >= 3 && pareto.All(r => r.Feasible), $"Expected >= 3 feasible Pareto points, got {pareto.Count}.");
        }

        [Fact]
        public void ParEGO_Is_BitDeterministic_With_Same_Seed()
        {
            var eval = new Zdt1Evaluator(d: 3);
            var tuning = new BayesTuning { CandidatePool = 400 };

            var ctxA = CreateContext(3, iterations: 4, variants: 3, moMode: "ParEGO", initSamples: 6);
            var optA = new BayesOptimizationAlgorithm(eval, ctxA.Config.Bayes, new Random(2026), tuning: tuning);
            RunLoop(optA, ctxA, iterations: 4, variants: 3);

            var ctxB = CreateContext(3, iterations: 4, variants: 3, moMode: "ParEGO", initSamples: 6);
            var optB = new BayesOptimizationAlgorithm(eval, ctxB.Config.Bayes, new Random(2026), tuning: tuning);
            RunLoop(optB, ctxB, iterations: 4, variants: 3);

            Assert.Equal(ctxA.History.Count, ctxB.History.Count);
            for (int i = 0; i < ctxA.History.Count; i++)
            {
                foreach (string key in ctxA.History[i].ActiveParameters.Keys)
                {
                    Assert.Equal(ctxA.History[i].ActiveParameters[key], ctxB.History[i].ActiveParameters[key]);
                }
            }
        }

        [Fact]
        public void ExternalProcessOptimizer_Fallback_Inherits_ParEGO_On_MultiObjective_Problem()
        {
            var eval = new Zdt1Evaluator(d: 3);
            var ctx = CreateContext(3, iterations: 6, variants: 4, moMode: "Auto", initSamples: 6);
            ctx.Config.OptimizationAlgorithm = "BoTorch";
            ctx.Config.ExternalOptimizer = new ExternalOptimizerConfig { FallbackToBuiltInBayes = true };

            var extOpt = new ExternalProcessOptimizer(eval, "BoTorch", new UnavailableTransport(), new Random(55));
            RunLoop(extOpt, ctx, iterations: 6, variants: 4);

            Assert.True(extOpt.IsUsingFallback);
            bool[] mask = ParetoFrontCalculator.ComputeParetoMask(ctx.History);
            int paretoCount = mask.Count(m => m);
            _output.WriteLine($"[External Fallback -> ParEGO] Pareto count = {paretoCount} / {ctx.History.Count}");
            Assert.True(paretoCount >= 4, $"Expected >= 4 Pareto points under ExternalProcessOptimizer fallback, got {paretoCount}.");
        }
    }
}
