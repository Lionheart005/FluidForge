using FluidForge.Core;

namespace FluidForge.Tests.Fixtures.SpecFixture
{
    /// <summary>Evaluator of the fixture: its source is the "evaluator code" part of the specification fingerprint.</summary>
    public sealed class SpecFixtureFitnessCalculator : IFitnessCalculator
    {
        public const float MaxPressureDropLimitPa = 500.0f;
        public const float MaxDisplacementLimitMm = 2.0f;

        public void CalculateFitness(ModelRecord record, SimulationConfig config)
        {
            float drop = record.PassiveParameters.TryGetValue("PressureDrop", out float p) ? p : float.MaxValue;
            record.Fitness = drop > MaxPressureDropLimitPa ? 0.0001f : 1f / (1f + drop);
        }
    }
}
