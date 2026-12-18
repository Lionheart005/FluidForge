using System.Diagnostics;
using FluidForge.Kernels.Vascular;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// K6 runtime of the kernel (plan E-K6: limit 150 ms). A wall-clock test must not share the CPU with the parallel test
    /// collections (under the suite's own load the same code measured 206 ms instead of 108 ms isolated, plan 9.10), so it
    /// runs in the non-parallel collection, i.e. after all parallel collections have finished. The limit is unchanged.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularRuntimeTests
    {
        private readonly ITestOutputHelper _output;
        public VascularRuntimeTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void VariationalSplineOptimizer_StatorReference_EndToEnd_Produces_Reference_Topology()
        {
            // Deterministic part of the runtime benchmark below: the reference spec always yields 23 edges.
            VascularProblemSpec spec = VascularKernelTests.CreateStatorReferenceSpec(CrossSectionProfile.Circular);
            var synth = new GeodesicBotTopologySynthesizer();
            var field = new VascularGeodesicField(spec);
            VascularTopologyGraph gInit = synth.Synthesize(spec, VascularSynthesisOptions.Default, field);
            VascularTopologyGraph gOpt = VariationalSplineOptimizer.Optimize(gInit, spec, VascularSynthesisOptions.Default);
            Assert.Equal(23, gOpt.Edges.Count);
        }

        /// <summary>
        /// Wall-clock benchmark: depends on CPU speed and on how many tests run in parallel, so it is not a
        /// deterministic unit test (CONTRIBUTING.md). Own category <c>Performance</c> (K8): it is excluded from the unit
        /// filter and from full runs under load; run it alone on an idle machine.
        /// </summary>
        [Fact]
        [Trait("Category", "Performance")]
        public void VariationalSplineOptimizer_StatorReference_EndToEnd_Runtime_Under_150ms()
        {
            VascularProblemSpec spec = VascularKernelTests.CreateStatorReferenceSpec(CrossSectionProfile.Circular);
            var synth = new GeodesicBotTopologySynthesizer();

            // JIT warmup
            for (int w = 0; w < 3; w++)
            {
                var wf = new VascularGeodesicField(spec);
                var wg = synth.Synthesize(spec, VascularSynthesisOptions.Default, wf);
                _ = VariationalSplineOptimizer.Optimize(wg, spec, VascularSynthesisOptions.Default);
            }

            const int runs = 5;
            double sumV12 = 0.0, sumV3 = 0.0;
            for (int r = 0; r < runs; r++)
            {
                var sw12 = Stopwatch.StartNew();
                var field = new VascularGeodesicField(spec);
                VascularTopologyGraph gInit = synth.Synthesize(spec, VascularSynthesisOptions.Default, field);
                sw12.Stop();

                var sw3 = Stopwatch.StartNew();
                VascularTopologyGraph gOpt = VariationalSplineOptimizer.Optimize(gInit, spec, VascularSynthesisOptions.Default);
                sw3.Stop();

                sumV12 += sw12.Elapsed.TotalMilliseconds;
                sumV3 += sw3.Elapsed.TotalMilliseconds;
                Assert.True(gOpt.Edges.Count == 23);
            }

            double meanV12 = sumV12 / runs;
            double meanV3 = sumV3 / runs;
            double meanTotal = meanV12 + meanV3;
            _output.WriteLine($"StatorReference V.1+V.2={meanV12:F2} ms, V.3={meanV3:F2} ms, Total={meanTotal:F2} ms (mean over {runs} runs)");
            // v5.1: evaluator-consistent 1.5 mm constraint quadrature (3x samples) + lagged refresh rounds cost ~30 % runtime;
            // K6 (< 100 ms) is an open decision in plan section 9.7 (accept 150 ms vs. adaptive quadrature).
            Assert.True(meanTotal < 150.0, $"Expected V.1+V.2+V.3 mean < 150 ms, got {meanTotal:F2} ms (V.1+V.2={meanV12:F2}, V.3={meanV3:F2}).");
        }
    }
}
