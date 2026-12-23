using System;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>O8: field feedback (shape adapts itself to local measurements).</summary>
    public class TwoFluidFieldFeedbackTests
    {
        private static readonly Vector3 Min = Vector3.Zero, Max = new(10f, 10f, 10f);

        /// <summary>Synthetic slab model: hot fluid further than <c>CoreDepth</c> from the wall is a short circuit (fast, little heat flux).</summary>
        private sealed class SlabMeasurement(ITwoFluidField field, float coreDepth, float hotSpeed, float hotCoreSpeed) : IFeedbackMeasurement
        {
            public int SampleLabel(Vector3 p) { float f = field.Evaluate(p); return f > 0f ? 1 : f < 0f ? -1 : 0; }
            public float SampleSpeed(Vector3 p)
            {
                float f = field.Evaluate(p);
                if (f > coreDepth) return hotCoreSpeed;
                return f > 0f ? hotSpeed : 1f;
            }
            public float SampleHeatFlux(Vector3 p) => field.Evaluate(p) > coreDepth ? 0.1f : 1f;
        }

        private static float Fraction(ITwoFluidField f, Func<float, bool> pred)
        {
            int hits = 0, n = 1000;
            for (int i = 0; i < n; i++)
                if (pred(f.Evaluate(new Vector3((i + 0.5f) * 0.01f, 5f, 5f)))) hits++;
            return hits / (float)n;
        }

        private static float ShortCircuitFraction(ITwoFluidField f) => Fraction(f, v => v > 2f);
        private static float HotFraction(ITwoFluidField f) => Fraction(f, v => v > 0f);

        private static (IFeedbackMeasurement, double) EvalShortCircuit(ITwoFluidField f)
            => (new SlabMeasurement(f, 2f, 1f, 3f), -ShortCircuitFraction(f));

        [Fact]
        public void ShortCircuitNarrowing_WideHotChannel_GetsNarrowerMonotonically()
        {
            ITwoFluidField wide = new DelegateTwoFluidField(p => p.X - 3f); // hot x in (3,10] → 70 % hot
            var opts = new FieldFeedbackOptions { MaxSteps = 5, StepSize = 1f, MaxDeltaPerStep = 1f, MinImprovement = 1e-4f };
            var result = FieldFeedbackRunner.Run(wide, Min, Max, new ShortCircuitNarrowingRule(), EvalShortCircuit, opts);

            Assert.True(result.History.Count >= 3);
            for (int s = 1; s < 3; s++)
                Assert.True(result.History[s].Score > result.History[s - 1].Score, $"score must rise at step {s}");
            Assert.True(ShortCircuitFraction(result.FinalField) < ShortCircuitFraction(wide) - 0.01f);
            Assert.True(HotFraction(result.FinalField) <= HotFraction(wide));
            Assert.True(result.History[0].MaxAbsDelta > 0f);
            Assert.True(result.History[0].DeltaLatticeValues.All(d => d <= 0f), "short circuit is hot → only negative deltas");
        }

        [Fact]
        public void ChokeRelief_UnderflowedHotRegion_Widens()
        {
            ITwoFluidField narrow = new DelegateTwoFluidField(p => p.X - 7f); // hot 30 %
            (IFeedbackMeasurement, double) Eval(ITwoFluidField f) => (new SlabMeasurement(f, 1e9f, 0.1f, 0.1f), HotFraction(f));
            var opts = new FieldFeedbackOptions { MaxSteps = 3, StepSize = 0.5f, MaxDeltaPerStep = 0.5f };
            var result = FieldFeedbackRunner.Run(narrow, Min, Max, new ChokeReliefRule(), Eval, opts);

            Assert.True(HotFraction(result.FinalField) > HotFraction(narrow) + 0.02f);
            Assert.True(result.History[0].DeltaLatticeValues.All(d => d >= 0f));
        }

        private sealed class ConstantPushRule(float push) : IFieldFeedbackRule
        {
            public string RuleName => "TestConstantPush";
            public float ComputeDelta(Vector3 p, IFeedbackMeasurement m, FeedbackContext c)
                => m.SampleLabel(p) == 0 ? 0f : Math.Clamp(push, -c.MaxDeltaPerStep, c.MaxDeltaPerStep);
        }

        [Fact]
        public void CustomRule_RunsThroughRunner()
        {
            ITwoFluidField f0 = new DelegateTwoFluidField(p => p.X - 5f);
            var result = FieldFeedbackRunner.Run(f0, Min, Max, new ConstantPushRule(0.2f),
                f => (new SlabMeasurement(f, 1e9f, 1f, 1f), HotFraction(f)),
                new FieldFeedbackOptions { MaxSteps = 4, LatticeNx = 4, LatticeNy = 4, LatticeNz = 4 });

            Assert.Equal(FieldFeedbackRunner.StopMaxSteps, result.StopReason);
            Assert.Equal(4, result.History.Count);
            Assert.All(result.History, r => Assert.Equal(64, r.DeltaLatticeValues.Length));
            Assert.True(HotFraction(result.FinalField) > HotFraction(f0));
        }

        [Fact]
        public void NoImprovement_KeepsBestField()
        {
            ITwoFluidField f0 = new DelegateTwoFluidField(p => p.X - 5f); // hot 50 %, optimum at 60 %
            static double Score(ITwoFluidField f) { double d = HotFraction(f) - 0.6; return -d * d; }
            var result = FieldFeedbackRunner.Run(f0, Min, Max, new ConstantPushRule(0.3f),
                f => (new SlabMeasurement(f, 1e9f, 1f, 1f), Score(f)),
                new FieldFeedbackOptions { MaxSteps = 20, StepSize = 1f, MaxDeltaPerStep = 1f, MinImprovement = 1e-7f });

            Assert.Equal(FieldFeedbackRunner.StopNoImprovement, result.StopReason);
            Assert.True(result.Converged);
            double best = result.History.Max(r => r.Score);
            Assert.True(result.History[^1].Score < best, "last step was worse");
            Assert.Equal(best, Score(result.FinalField));
            Assert.Equal(best, result.BestScore);
        }

        [Fact]
        public void Run_IsDeterministic()
        {
            ITwoFluidField wide = new DelegateTwoFluidField(p => p.X - 3f + 0.3f * MathF.Sin(p.Y));
            var opts = new FieldFeedbackOptions { MaxSteps = 4, StepSize = 1f, MaxDeltaPerStep = 1f, MinImprovement = 0f };
            var a = FieldFeedbackRunner.Run(wide, Min, Max, new ShortCircuitNarrowingRule(), EvalShortCircuit, opts);
            var b = FieldFeedbackRunner.Run(wide, Min, Max, new ShortCircuitNarrowingRule(), EvalShortCircuit, opts);

            Assert.Equal(a.StopReason, b.StopReason);
            Assert.Equal(a.History.Count, b.History.Count);
            for (int i = 0; i < a.History.Count; i++)
            {
                Assert.Equal(BitConverter.DoubleToInt64Bits(a.History[i].Score), BitConverter.DoubleToInt64Bits(b.History[i].Score));
                Assert.Equal(a.History[i].MaxAbsDelta, b.History[i].MaxAbsDelta);
                Assert.Equal(a.History[i].DeltaLatticeValues, b.History[i].DeltaLatticeValues);
            }
            Assert.Equal(a.BestAccumulatedLatticeValues, b.BestAccumulatedLatticeValues);
        }

        [Fact]
        public void GridFeedbackMeasurement_FromArrays_SamplesNearestNode()
        {
            var m = GridFeedbackMeasurement.FromArrays(Vector3.Zero, new Vector3(1f, 1f, 1f), 2, 1, 1,
                new sbyte[] { 1, -1 }, new[] { 2f, 3f }, new[] { 4f, 5f });
            Assert.Equal(1, m.SampleLabel(new Vector3(0.2f, 0f, 0f)));
            Assert.Equal(-1, m.SampleLabel(new Vector3(0.8f, 0f, 0f)));
            Assert.Equal(3f, m.SampleSpeed(new Vector3(0.9f, 0.5f, 0.5f)));
            Assert.Equal(0, m.SampleLabel(new Vector3(2f, 0f, 0f)));
        }
    }
}
