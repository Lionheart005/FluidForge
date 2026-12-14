using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public sealed class OpenFoamMetricsAndUnsteadyTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public OpenFoamMetricsAndUnsteadyTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private string CreateSyntheticPostCase(double[][] outletFluxTimeSeries, double inletPressure = 10.0)
        {
            string caseDir = Sub($"of_cv_{Guid.NewGuid():N}");
            int numOutlets = outletFluxTimeSeries.Length;
            int nSteps = outletFluxTimeSeries[0].Length;

            // Inlet pressure + flux
            WritePressureDat(Path.Combine(caseDir, "postProcessing", "pressure_inlet", "0", "surfaceFieldValue.dat"), nSteps, inletPressure, 1.0);
            var inletFlux = new double[nSteps];
            for (int t = 0; t < nSteps; t++)
            {
                double sumOut = 0.0;
                for (int k = 0; k < numOutlets; k++) sumOut += outletFluxTimeSeries[k][t];
                inletFlux[t] = -sumOut;
            }
            WriteFluxDat(Path.Combine(caseDir, "postProcessing", "flow_inlet", "0", "surfaceFieldValue.dat"), inletFlux);

            for (int k = 0; k < numOutlets; k++)
            {
                string patch = $"outlet_{k + 1}";
                WritePressureDat(Path.Combine(caseDir, "postProcessing", $"pressure_{patch}", "0", "surfaceFieldValue.dat"), nSteps, 0.0, 1.0);
                WriteFluxDat(Path.Combine(caseDir, "postProcessing", $"flow_{patch}", "0", "surfaceFieldValue.dat"), outletFluxTimeSeries[k]);
            }

            return caseDir;
        }

        private static void WritePressureDat(string path, int nSteps, double p, double ux)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lines = new List<string>(nSteps + 2)
            {
                "# Surface field value",
                "# Time\tareaAverage(p)\tareaAverage(U)"
            };
            for (int t = 1; t <= nSteps; t++)
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture, "{0}\t{1:G8}\t({2:G8} 0 0)", t, p, ux));
            }
            File.WriteAllLines(path, lines);
        }

        private static void WriteFluxDat(string path, double[] fluxes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lines = new List<string>(fluxes.Length + 2)
            {
                "# Surface field value",
                "# Time\tsum(phi)"
            };
            for (int t = 0; t < fluxes.Length; t++)
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture, "{0}\t{1:G10}", t + 1, fluxes[t]));
            }
            File.WriteAllLines(path, lines);
        }

        [Fact]
        public void FlowDistributionCv_Computes_Exact_Values_TimeSeries_And_DefaultTolerance()
        {
            Assert.Equal(0.25f, MetricTolerance.AbsoluteFor("FlowDistributionCv"));
            var opts = new OpenFoamOptions { Density = 1000f, TrailingWindowIterations = 10 };

            // 1. Equal split -> 0%
            string equalDir = CreateSyntheticPostCase(new[]
            {
                Enumerable.Repeat(0.005, 10).ToArray(),
                Enumerable.Repeat(0.005, 10).ToArray()
            });
            OpenFoamPostProcessResult resEqual = OpenFoamPostProcessor.Evaluate(equalDir, opts);
            Assert.InRange(resEqual.Metrics["FlowDistributionCv"], 0f, 1e-4f);
            Assert.True(resEqual.FlowDistributionCvPercent.HasValue);
            Assert.InRange(resEqual.FlowDistributionCvPercent!.Value, 0f, 1e-4f);
            Assert.True(resEqual.MonitoredSeries.ContainsKey("FlowDistributionCv"));
            Assert.Equal(10, resEqual.MonitoredSeries["FlowDistributionCv"].Count);

            // 2. 2-outlet 60/40 split -> mean=50, std=10 => Cv = 20.0%
            string splitDir = CreateSyntheticPostCase(new[]
            {
                Enumerable.Repeat(0.006, 10).ToArray(),
                Enumerable.Repeat(0.004, 10).ToArray()
            });
            OpenFoamPostProcessResult resSplit = OpenFoamPostProcessor.Evaluate(splitDir, opts);
            Assert.InRange(resSplit.Metrics["FlowDistributionCv"], 19.95f, 20.05f);
            Assert.InRange(resSplit.Metrics["FlowImbalance"], 39.95f, 40.05f);

            // 3. 20-outlet single outlier vs smooth tilt: Cv is far less sensitive to a single outlier than max-min FlowImbalance
            var singleOutlier = Enumerable.Range(0, 20)
                .Select(i => Enumerable.Repeat(i == 0 ? 0.0014 : 0.0010, 10).ToArray())
                .ToArray();
            var smoothTilt = Enumerable.Range(0, 20)
                .Select(i => Enumerable.Repeat(0.0008 + 0.0004 * (i / 19.0), 10).ToArray())
                .ToArray();

            OpenFoamPostProcessResult resOutlier = OpenFoamPostProcessor.Evaluate(CreateSyntheticPostCase(singleOutlier), opts);
            OpenFoamPostProcessResult resTilt = OpenFoamPostProcessor.Evaluate(CreateSyntheticPostCase(smoothTilt), opts);

            _output.WriteLine(
                $"[20-Outlet] SingleOutlier: Imb={resOutlier.Metrics["FlowImbalance"]:F2}%, Cv={resOutlier.Metrics["FlowDistributionCv"]:F2}% | " +
                $"SmoothTilt: Imb={resTilt.Metrics["FlowImbalance"]:F2}%, Cv={resTilt.Metrics["FlowDistributionCv"]:F2}%");

            // Both have ~39-40% max-min FlowImbalance, but single outlier has much lower RMS Cv than full-manifold tilt
            Assert.True(resOutlier.Metrics["FlowDistributionCv"] < resTilt.Metrics["FlowDistributionCv"] * 0.85f);
            Assert.True(resOutlier.Metrics["FlowDistributionCv"] < resOutlier.Metrics["FlowImbalance"] * 0.35f);

            // 4. 1-outlet -> 0% (consistent with FlowImbalance)
            string singleDir = CreateSyntheticPostCase(new[] { Enumerable.Repeat(0.01, 10).ToArray() });
            OpenFoamPostProcessResult resSingle = OpenFoamPostProcessor.Evaluate(singleDir, opts);
            Assert.Equal(0f, resSingle.Metrics["FlowDistributionCv"]);
            Assert.Equal(0f, resSingle.FlowDistributionCvPercent);
        }

        [Fact]
        public void EstimateDominantPeriod_Detects_Periodic_Signals_And_Rejects_Transients_And_Flat()
        {
            // Pure sine T = 280 (tail = 840 = 3 cycles)
            var sin280 = Enumerable.Range(0, 840)
                .Select(t => (float)(1000.0 + 50.0 * Math.Sin(2.0 * Math.PI * t / 280.0)))
                .ToArray();
            float p280 = ConvergenceStatistics.EstimateDominantPeriod(sin280, out int c280);
            Assert.InRange(p280, 275f, 285f);
            Assert.Equal(3, c280);

            // Pure sine T = 40 (tail = 200 = 5 cycles)
            var sin40 = Enumerable.Range(0, 200)
                .Select(t => (float)(500.0 + 20.0 * Math.Sin(2.0 * Math.PI * t / 40.0)))
                .ToArray();
            float p40 = ConvergenceStatistics.EstimateDominantPeriod(sin40, out int c40);
            Assert.InRange(p40, 38.5f, 41.5f);
            Assert.InRange(c40, 4, 5);

            // Noisy sine T = 60
            var rng = new Random(42);
            var noisy60 = Enumerable.Range(0, 300)
                .Select(t => (float)(200.0 + 30.0 * Math.Sin(2.0 * Math.PI * t / 60.0) + 4.0 * (rng.NextDouble() - 0.5)))
                .ToArray();
            float pNoisy = ConvergenceStatistics.EstimateDominantPeriod(noisy60, out int cNoisy);
            Assert.InRange(pNoisy, 57f, 63f);
            Assert.InRange(cNoisy, 4, 5);

            // Multi-harmonic T = 50
            var multi50 = Enumerable.Range(0, 250)
                .Select(t => (float)(100.0 + 25.0 * Math.Sin(2.0 * Math.PI * t / 50.0) + 10.0 * Math.Sin(4.0 * Math.PI * t / 50.0)))
                .ToArray();
            float pMulti = ConvergenceStatistics.EstimateDominantPeriod(multi50, out int cMulti);
            Assert.InRange(pMulti, 48f, 52f);
            Assert.InRange(cMulti, 4, 5);

            // Monotonic decaying transient -> must NOT trigger false peak on zero-lag descending lobe
            var decaying = Enumerable.Range(0, 300)
                .Select(t => (float)(100.0 + 50.0 * Math.Exp(-t / 40.0)))
                .ToArray();
            float pDecay = ConvergenceStatistics.EstimateDominantPeriod(decaying, out int cDecay);
            Assert.Equal(0f, pDecay);
            Assert.Equal(0, cDecay);

            // Flat series -> 0
            var flat = Enumerable.Repeat(42.0f, 100).ToArray();
            float pFlat = ConvergenceStatistics.EstimateDominantPeriod(flat, out int cFlat);
            Assert.Equal(0f, pFlat);
            Assert.Equal(0, cFlat);

            _output.WriteLine($"[Period] T280={p280:F1}({c280}c), T40={p40:F1}({c40}c), Noisy60={pNoisy:F1}({cNoisy}c), Multi50={pMulti:F1}({cMulti}c), Decay={pDecay}, Flat={pFlat}");
        }

        [Fact]
        public void ConvergenceJudge_Enforces_MinUnsteadyIterations_And_MultiPeriod_And_Computes_PeriodAlignedMean()
        {
            const float trueMean = 5000f;
            const float amplitude = 400f;
            const double period = 280.0;

            static float[] MakeOscillatingSeries(int length)
            {
                var s = new float[length];
                for (int t = 0; t < length; t++)
                    s[t] = (float)(trueMean + amplitude * Math.Sin(2.0 * Math.PI * t / period));
                return s;
            }

            var options = new OpenFoamOptions
            {
                EndTime = 3000,
                TrailingWindowIterations = 200,
                TrailingWindowFraction = 0.33f,
                RelativeDriftTolerance = 0.005f,
                MinUnsteadyIterations = 2000,
                MinUnsteadyPeriods = 2.5f,
                ResultMetrics = new Dictionary<string, string> { ["PressureDrop"] = "PressureDrop" }
            };

            // 1. At t = 1000 (tail ~ 330 < 2.5 * 280 and t < 2000): must refuse early stop
            float[] series1000 = MakeOscillatingSeries(1000);
            var post1000 = new OpenFoamPostProcessResult(
                new Dictionary<string, float> { ["PressureDrop"] = series1000[^1] },
                new Dictionary<string, IReadOnlyList<float>> { ["PressureDrop"] = series1000 },
                null, null, null, 0.05f, 0f, 1.0f, false);
            string log1000 = "Time = 1000\nSolving for Ux, Initial residual = 1e-4, Final residual = 5e-5\n";

            OpenFoamConvergenceVerdict verdict1000 = OpenFoamConvergenceJudge.Judge(log1000, post1000, options);
            Assert.True(verdict1000.IsUnsteadyStationary);
            Assert.False(verdict1000.Converged);
            Assert.Contains("MinUnsteadyIterations", verdict1000.Summary);

            // 2. At t = 2400 (tail = 792 >= 2.5 * 280 = 700, t >= 2000): accepted with integer-period-aligned mean
            float[] series2400 = MakeOscillatingSeries(2400);
            var post2400 = new OpenFoamPostProcessResult(
                new Dictionary<string, float> { ["PressureDrop"] = series2400[^1] },
                new Dictionary<string, IReadOnlyList<float>> { ["PressureDrop"] = series2400 },
                null, null, null, 0.05f, 0f, 1.0f, false);
            string log2400 = "Time = 2400\nSolving for Ux, Initial residual = 1e-4, Final residual = 5e-5\n";

            OpenFoamConvergenceVerdict verdict2400 = OpenFoamConvergenceJudge.Judge(log2400, post2400, options);
            Assert.True(verdict2400.IsUnsteadyStationary);
            Assert.True(verdict2400.Converged, $"Expected converged at t=2400, summary={verdict2400.Summary}");
            Assert.NotNull(verdict2400.PeriodAlignedMetrics);
            Assert.True(verdict2400.PeriodAlignedMetrics!.TryGetValue("PressureDrop", out float alignedDp));

            float relErr = MathF.Abs(alignedDp - trueMean) / trueMean;
            _output.WriteLine($"[Unsteady t=2400] PeriodAlignedDp={alignedDp:F2} Pa (true={trueMean:F2} Pa, relErr={relErr:P3}), summary='{verdict2400.Summary}'");
            Assert.True(relErr < 0.005f, $"Period-aligned mean error {relErr:P3} exceeded 0.5%.");
        }
    }
}
