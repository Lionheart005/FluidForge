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

        /// <summary>
        /// E7 (2026-12-18), known issue: at <c>StandardFine</c> the nodal von Mises peak of the 2D hole plates lies about
        /// 2.4 % above the Peterson/Howland reference (tolerance 2 %). Documented under Limitations; the tolerance is NOT
        /// raised. These cases run in <see cref="Known_Issue_Hole_Plate_Nodal_Peak_At_StandardFine"/> (category
        /// <c>KnownIssue</c>, red until fixed) instead of the regular benchmark run.
        /// </summary>
        public static readonly (string Case, string Preset)[] KnownIssues =
        {
            ("PlateWithHole", "Fem:StaticLinear:StandardFine"),
            ("KirschSmallHole", "Fem:StaticLinear:StandardFine")
        };

        public static IEnumerable<object[]> Cases() =>
            from preset in FemBenchmarkSuite.Presets
            from name in FemBenchmarkSuite.CaseNames
            where !KnownIssues.Contains((name, preset))
            select new object[] { name, preset };

        public static IEnumerable<object[]> KnownIssueCases() => KnownIssues.Select(k => new object[] { k.Case, k.Preset });

        [Theory]
        [MemberData(nameof(Cases))]
        public void Benchmark_Passes_At_Preset_Without_Overrides(string caseName, string preset) => RunAndAssert(caseName, preset);

        [Theory]
        [Trait("Category", "KnownIssue")]
        [MemberData(nameof(KnownIssueCases))]
        public void Known_Issue_Hole_Plate_Nodal_Peak_At_StandardFine(string caseName, string preset) => RunAndAssert(caseName, preset);

        private void RunAndAssert(string caseName, string preset)
        {
            string dir = Path.Combine(_tempRoot, preset.Replace(':', '_'), caseName);
            FemBenchmarkOutcome outcome = FemBenchmarkSuite.RunCase(caseName, preset, dir, threads: 4);
            _output.WriteLine(FemBenchmarkSuite.Describe(outcome));
            Assert.True(outcome.Pass, FemBenchmarkSuite.Describe(outcome));
        }
    }
}
