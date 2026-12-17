using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Live Gmsh + CalculiX verification benchmarks (Phase 5.1 WP9). Each test runs one case of
    /// <see cref="FemBenchmarkSuite"/> with the preset's own settings: no per-case numerical overrides
    /// (no clamp exclusion radius, no lowered gates). Reference values and tolerances live in the suite, which is
    /// also exposed as <c>--verify-fem</c>. Requires <c>gmsh</c> and <c>ccx</c> (WSL / Linux); excluded from the
    /// deterministic unit suite by its category.
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class FemAnalyticalVerificationTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemAnalyticalVerificationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_benchmarks_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        public static IEnumerable<object[]> Cases() =>
            from preset in FemBenchmarkSuite.Presets
            from name in FemBenchmarkSuite.CaseNames
            select new object[] { name, preset };

        [Theory]
        [MemberData(nameof(Cases))]
        public void Benchmark_Passes_At_Preset_Without_Overrides(string caseName, string preset)
        {
            string dir = Path.Combine(_tempRoot, preset.Replace(':', '_'), caseName);
            FemBenchmarkOutcome outcome = FemBenchmarkSuite.RunCase(caseName, preset, dir, threads: 4);
            _output.WriteLine(FemBenchmarkSuite.Describe(outcome));
            Assert.True(outcome.Pass, FemBenchmarkSuite.Describe(outcome));
        }
    }
}
