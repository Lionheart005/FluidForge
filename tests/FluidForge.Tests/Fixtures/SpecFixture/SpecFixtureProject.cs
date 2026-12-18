using FluidForge.Composition;
using FluidForge.Core;

namespace FluidForge.Tests.Fixtures.SpecFixture
{
    /// <summary>
    /// Test-only project definition for the specification tests (see README.md in this folder). Found by
    /// <see cref="ProjectRegistry.Discover"/> in the test assembly; its geometry is never generated.
    /// </summary>
    public sealed class SpecFixtureProject : OpenFoamProjectDefinition
    {
        public const string ProjectName = "SpecFixture";

        public override string Name => ProjectName;

        public override IGeometryGenerator CreateGeometry(ProjectContext context) => new SpecFixtureGeometryGenerator();

        public override IFitnessCalculator CreateFitness(ProjectContext context) => new SpecFixtureFitnessCalculator();
    }
}
