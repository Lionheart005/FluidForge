using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Tests.Fixtures.SpecFixture
{
    /// <summary>Design space of the fixture (hashed as geometry code, never executed by the tests).</summary>
    public sealed class SpecFixtureGeometryGenerator : IGeometryGenerator
    {
        public GeometryResult GenerateAndExport(int iteration, int variant, Dictionary<string, float> parameters,
            string outputDirectory, SimulationConfig config)
            => throw new NotSupportedException("SpecFixture is a test fixture without geometry.");
    }
}
