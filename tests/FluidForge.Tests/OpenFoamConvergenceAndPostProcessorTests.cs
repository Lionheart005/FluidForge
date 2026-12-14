using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluidForge.Solvers.OpenFoam;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class OpenFoamConvergenceAndPostProcessorTests : TempDirectoryTest
    {
        [Fact]
        public void ConvergenceJudge_Filters_By_ResultMetrics_In_External3D_And_Internal3D()
        {
            // External3D: ResultMetrics = Drag only -> PressureDrop drift & MassBalanceError must NOT fail
            var extSeries = new Dictionary<string, IReadOnlyList<float>>
            {
                ["Drag"] = Enumerable.Repeat(0.25f, 30).ToArray(),
                ["PressureDrop"] = Enumerable.Range(1, 30).Select(i => (float)i * 10f).ToArray()
            };
            var extPost = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["Drag"] = 0.25f, ["PressureDrop"] = 300f, ["MassBalanceError"] = 5.0f },
                MonitoredSeries: extSeries,
                YPlusMed: 4f,
                YPlusP95: 5f,
                YPlusMax: 6f,
                MassBalanceErrorPercent: 5.0f,
                FlowImbalancePercent: null,
                InletSpeedMs: 1.5f,
                HasNonFiniteValues: false);

            var extOpts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                ResultMetrics = new Dictionary<string, string> { ["Drag"] = "Drag" }
            };

            OpenFoamConvergenceVerdict extVerdict = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", extPost, extOpts);
            Assert.True(extVerdict.MassBalanceOk);
            Assert.True(extVerdict.Converged, extVerdict.Summary);

            // Internal3D: ResultMetrics = PressureDrop only -> Lift drift does NOT fail, MassBalanceError > 1% DOES fail
            var intSeries = new Dictionary<string, IReadOnlyList<float>>
            {
                ["PressureDrop"] = Enumerable.Repeat(150f, 30).ToArray(),
                ["Lift"] = Enumerable.Range(1, 30).Select(i => (float)i * 0.5f).ToArray()
            };
            var intPostOk = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["PressureDrop"] = 150f, ["Lift"] = 15f, ["MassBalanceError"] = 0.2f },
                MonitoredSeries: intSeries,
                YPlusMed: 4f,
                YPlusP95: 5f,
                YPlusMax: 6f,
                MassBalanceErrorPercent: 0.2f,
                FlowImbalancePercent: 0f,
                InletSpeedMs: 2.0f,
                HasNonFiniteValues: false);

            var intOpts = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                MaxMassBalanceErrorPercent = 1.0f,
                ResultMetrics = new Dictionary<string, string> { ["PressureDrop"] = "PressureDrop" }
            };

            OpenFoamConvergenceVerdict intVerdictOk = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", intPostOk, intOpts);
            Assert.True(intVerdictOk.MassBalanceOk);
            Assert.True(intVerdictOk.Converged, intVerdictOk.Summary);

            var intPostBadMb = intPostOk with { MassBalanceErrorPercent = 2.5f };
            OpenFoamConvergenceVerdict intVerdictBad = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", intPostBadMb, intOpts);
            Assert.False(intVerdictBad.MassBalanceOk);
            Assert.False(intVerdictBad.Converged);
        }

        private static OpenFoamPostProcessResult ExternalPostWithDriftingPressureDrop() => new(
            Metrics: new Dictionary<string, float> { ["Drag"] = 0.25f, ["Lift"] = 0.1f, ["PressureDrop"] = 300f },
            MonitoredSeries: new Dictionary<string, IReadOnlyList<float>>
            {
                ["Drag"] = Enumerable.Repeat(0.25f, 30).ToArray(),
                ["Lift"] = Enumerable.Repeat(0.1f, 30).ToArray(),
                ["PressureDrop"] = Enumerable.Range(1, 30).Select(i => (float)i * 10f).ToArray()
            },
            YPlusMed: 4f,
            YPlusP95: 5f,
            YPlusMax: 6f,
            MassBalanceErrorPercent: null,
            FlowImbalancePercent: null,
            InletSpeedMs: 1.5f,
            HasNonFiniteValues: false);

        [Fact]
        public void ConvergenceJudge_Ignores_PressureDrop_In_External3D_Even_When_Listed_In_ResultMetrics()
        {
            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                ResultMetrics = new Dictionary<string, string>
                {
                    ["Drag"] = "Drag",
                    ["Lift"] = "Lift",
                    ["PressureDrop"] = "PressureDrop" // leftover default merged into a project's {Drag, Lift}
                }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", ExternalPostWithDriftingPressureDrop(), opts);

            Assert.True(verdict.Converged, verdict.Summary);
            Assert.False(verdict.HasMonotonicDrift);
            Assert.DoesNotContain("PressureDrop", verdict.DriftingMetrics ?? Array.Empty<string>());
        }

        [Fact]
        public void ConvergenceJudge_PressureDrop_Only_ResultMetrics_In_External3D_Falls_Back_Without_PressureDrop()
        {
            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                ResultMetrics = new Dictionary<string, string> { ["PressureDrop"] = "PressureDrop" }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", ExternalPostWithDriftingPressureDrop(), opts);

            Assert.True(verdict.Converged, verdict.Summary);
            Assert.False(verdict.HasMonotonicDrift);
        }

        [Fact]
        public void ConvergenceJudge_Still_Judges_PressureDrop_Drift_In_Internal3D()
        {
            var opts = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                ResultMetrics = new Dictionary<string, string> { ["PressureDrop"] = "PressureDrop" }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(
                "Time = 300\nSIMPLE solution converged in 300 iterations\n", ExternalPostWithDriftingPressureDrop(), opts);

            Assert.False(verdict.Converged);
            Assert.Contains("PressureDrop", verdict.DriftingMetrics ?? Array.Empty<string>());
        }

        [Fact]
        public void ConvergenceJudge_Fails_When_Configured_ResultMetrics_Series_Is_Missing()
        {
            var post = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["PressureDrop"] = 100f },
                MonitoredSeries: new Dictionary<string, IReadOnlyList<float>>
                {
                    ["PressureDrop"] = Enumerable.Repeat(100f, 20).ToArray()
                },
                YPlusMed: null,
                YPlusP95: null,
                YPlusMax: null,
                MassBalanceErrorPercent: 0.1f,
                FlowImbalancePercent: 0f,
                InletSpeedMs: 1.0f,
                HasNonFiniteValues: false);

            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                ResultMetrics = new Dictionary<string, string> { ["Drag"] = "Drag" }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge("Time = 200\n", post, opts);
            Assert.False(verdict.Converged);
            Assert.Contains("None of the configured ResultMetrics", verdict.Summary, StringComparison.Ordinal);
        }

        [Fact]
        public void ConvergenceJudge_Applies_MetricTolerance_Atol_For_Symmetric_Body_Near_Zero_Lift()
        {
            // Cl oscillates around ~1e-6 with small numerical noise; relative drift would be huge without atol = 5e-3.
            var liftSeries = Enumerable.Range(0, 40)
                .Select(i => i < 20 ? 1e-6f : -2e-6f)
                .ToArray();

            var post = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["Lift"] = -2e-6f },
                MonitoredSeries: new Dictionary<string, IReadOnlyList<float>> { ["Lift"] = liftSeries },
                YPlusMed: null,
                YPlusP95: null,
                YPlusMax: null,
                MassBalanceErrorPercent: null,
                FlowImbalancePercent: null,
                InletSpeedMs: null,
                HasNonFiniteValues: false);

            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                ResultMetrics = new Dictionary<string, string> { ["Lift"] = "Lift" }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge("Time = 200\n", post, opts);
            Assert.True(verdict.Converged, verdict.Summary);
            Assert.False(verdict.HasMonotonicDrift);
        }

        [Fact]
        public void ConvergenceJudge_Detects_Stationary_Oscillation_And_Allows_Slightly_Elevated_Residuals()
        {
            // 60 samples with TrailingWindowIterations=60 -> ResolveEffectiveTailCount = 20 >= 16.
            // Pure sine around 0.25 with amplitude 0.05 -> mean1 != mean2 slightly, but no monotonic trend.
            var dragSeries = Enumerable.Range(0, 60)
                .Select(i => 0.25f + 0.05f * MathF.Sin(2f * MathF.PI * i / 7f))
                .ToArray();

            var post = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["Drag"] = 0.25f },
                MonitoredSeries: new Dictionary<string, IReadOnlyList<float>> { ["Drag"] = dragSeries },
                YPlusMed: null,
                YPlusP95: null,
                YPlusMax: null,
                MassBalanceErrorPercent: null,
                FlowImbalancePercent: null,
                InletSpeedMs: null,
                HasNonFiniteValues: false);

            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                TrailingWindowIterations = 60,
                ResidualTarget = 1e-4f,
                MinUnsteadyIterations = 0,
                ResultMetrics = new Dictionary<string, string> { ["Drag"] = "Drag" }
            };

            // Slightly elevated residuals (5e-4 > 1e-4, but <= 1e-3 and <= max(100*1e-4, 0.1))
            string log = "Time = 600\nSolving for p, Initial residual = 0.01, Final residual = 5e-4\n";
            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(log, post, opts);

            Assert.True(verdict.Converged, verdict.Summary);
            Assert.True(verdict.IsUnsteadyStationary);
            Assert.False(verdict.HasMonotonicDrift);
            Assert.NotNull(verdict.MetricUncertainties);
            Assert.True(verdict.MetricUncertainties!.ContainsKey("Drag"));
            Assert.True(verdict.MetricUncertainties["Drag"] > 0f);
        }

        [Fact]
        public void ConvergenceJudge_Detects_Monotonic_Drift_Ramp_And_Populates_DriftingMetrics()
        {
            var ramp = Enumerable.Range(0, 60)
                .Select(i => 0.20f + 0.005f * i)
                .ToArray();

            var post = new OpenFoamPostProcessResult(
                Metrics: new Dictionary<string, float> { ["Drag"] = ramp[^1] },
                MonitoredSeries: new Dictionary<string, IReadOnlyList<float>> { ["Drag"] = ramp },
                YPlusMed: null,
                YPlusP95: null,
                YPlusMax: null,
                MassBalanceErrorPercent: null,
                FlowImbalancePercent: null,
                InletSpeedMs: null,
                HasNonFiniteValues: false);

            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                TrailingWindowIterations = 60,
                ResultMetrics = new Dictionary<string, string> { ["Drag"] = "Drag" }
            };

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge("Time = 600\n", post, opts);
            Assert.False(verdict.Converged);
            Assert.True(verdict.HasMonotonicDrift);
            Assert.False(verdict.IsUnsteadyStationary);
            Assert.NotNull(verdict.DriftingMetrics);
            Assert.Contains("Drag", verdict.DriftingMetrics!);
        }

        [Fact]
        public void PostProcessor_Merges_Restart_Folders_Chronologically_With_Overlap_And_Empty_YPlus_Guard()
        {
            string caseDir = Sub("post_restart_merge");

            // forceCoeffs across 0/, 178/, 350/ with overlapping timestamps (later folder wins)
            WriteFile(Path.Combine(caseDir, "postProcessing", "forceCoeffs", "0", "coefficient.dat"),
                "# Time Cd Cl\n100 0.90 0.01\n178 0.80 0.02\n200 0.77 0.03\n");
            WriteFile(Path.Combine(caseDir, "postProcessing", "forceCoeffs", "178", "coefficient.dat"),
                "# Time Cd Cl\n178 0.50 0.04\n300 0.40 0.05\n350 0.35 0.06\n");
            WriteFile(Path.Combine(caseDir, "postProcessing", "forceCoeffs", "350", "coefficient.dat"),
                "# Time Cd Cl\n350 0.30 0.07\n400 0.25 0.08\n");

            // yPlus: 0/ has valid data, 178/ has empty/header-only file -> must NOT erase 0/ values
            WriteFile(Path.Combine(caseDir, "postProcessing", "yPlus", "0", "yPlus.dat"),
                "# Time patch min max average\n178 wall 0.5 8.0 4.0\n");
            WriteFile(Path.Combine(caseDir, "postProcessing", "yPlus", "178", "yPlus.dat"),
                "# Time patch min max average\n");

            var opts = new OpenFoamOptions { DomainMode = "External3D", TrailingWindowIterations = 100 };
            OpenFoamPostProcessResult res = OpenFoamPostProcessor.Evaluate(caseDir, opts);

            Assert.True(res.MonitoredSeries.TryGetValue("Drag", out IReadOnlyList<float>? cdSeries));
            // Expected merged points at times: 100 (0.90), 178 (0.50 from 178/), 300 (0.40), 350 (0.30 from 350/), 400 (0.25)
            Assert.Equal(5, cdSeries!.Count);
            Assert.Equal(0.90f, cdSeries[0], 3);
            Assert.Equal(0.50f, cdSeries[1], 3);
            Assert.Equal(0.40f, cdSeries[2], 3);
            Assert.Equal(0.30f, cdSeries[3], 3);
            Assert.Equal(0.25f, cdSeries[4], 3);

            Assert.Equal(4.0f, res.YPlusMed!.Value, 3);
            Assert.Equal(8.0f, res.YPlusMax!.Value, 3);
        }

        [Theory]
        [InlineData(50, 100, 0f, 16)]       // disabled -> fixed window capped by final third (50/3 = 16)
        [InlineData(1000, 100, 0f, 100)]    // disabled -> fixed window 100
        [InlineData(50, 100, 0.20f, 16)]    // 0.20 -> desired 50, capped by maxTail=16
        [InlineData(200, 100, 0.20f, 50)]   // 0.20 -> Round(40)=40 -> min 50, maxTail=66 -> 50
        [InlineData(500, 100, 0.20f, 100)]  // 0.20 -> 100
        [InlineData(1000, 100, 0.20f, 200)] // 0.20 -> 200
        [InlineData(2000, 100, 0.20f, 400)] // 0.20 -> 400
        [InlineData(10000, 100, 0.20f, 2000)] // 0.20 -> 2000
        [InlineData(1000, 100, 0.50f, 330)] // clamped to 0.33 -> 330 (<= maxTail 333)
        [InlineData(10000, 100, 0.001f, 100)] // clamped to 0.01 -> 100
        public void ResolveEffectiveTailCount_Handles_TrailingWindowFraction_And_Clamps(
            int sampleCount, int configuredWindow, float fraction, int expected)
        {
            int actual = OpenFoamPostProcessor.ResolveEffectiveTailCount(sampleCount, configuredWindow, fraction);
            Assert.Equal(expected, actual);

            var opts = new OpenFoamOptions
            {
                TrailingWindowIterations = configuredWindow,
                TrailingWindowFraction = fraction
            };
            Assert.Equal(expected, OpenFoamPostProcessor.ResolveEffectiveTailCount(sampleCount, opts));
        }

        [Fact]
        public void PostProcessor_Merges_Three_Internal_Chunk_Folders_And_Applies_TrailingWindowFraction()
        {
            string caseDir = Sub("post_internal_three_chunks");

            // 3 chunks: 0/ (t=1..1000), 1000/ (t=1001..2000), 2000/ (t=2001..3000)
            // Use 15 samples per chunk (total 45 samples; with fraction=0.20 -> desired=50, maxTail=15 -> tail is chunk 3!)
            void WriteChunk(string timeFolder, int startT, float pIn, float pOut)
            {
                var pInLines = new List<string> { "# Time areaAverage(p) areaAverage(U)" };
                var pOutLines = new List<string> { "# Time areaAverage(p) areaAverage(U)" };
                var tpInLines = new List<string> { "# Time weightedAverage(p) weightedAverage(magSqrU)" };
                var tpOutLines = new List<string> { "# Time weightedAverage(p) weightedAverage(magSqrU)" };
                var fInLines = new List<string> { "# Time sum(phi)" };
                var fOutLines = new List<string> { "# Time sum(phi)" };

                for (int i = 1; i <= 15; i++)
                {
                    int t = startT + i * 50;
                    pInLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} {pIn} (1 0 0)"));
                    pOutLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} {pOut} (1 0 0)"));
                    tpInLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} {pIn} 1.0"));
                    tpOutLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} {pOut} 1.0"));
                    fInLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} -0.01"));
                    fOutLines.Add(string.Create(CultureInfo.InvariantCulture, $"{t} 0.01"));
                }

                WriteFile(Path.Combine(caseDir, "postProcessing", "pressure_inlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", pInLines));
                WriteFile(Path.Combine(caseDir, "postProcessing", "pressure_outlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", pOutLines));
                WriteFile(Path.Combine(caseDir, "postProcessing", "totalPressure_inlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", tpInLines));
                WriteFile(Path.Combine(caseDir, "postProcessing", "totalPressure_outlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", tpOutLines));
                WriteFile(Path.Combine(caseDir, "postProcessing", "flow_inlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", fInLines));
                WriteFile(Path.Combine(caseDir, "postProcessing", "flow_outlet", timeFolder, "surfaceFieldValue.dat"), string.Join("\n", fOutLines));
            }

            WriteChunk("0", 0, pIn: 5.0f, pOut: 0.0f);
            WriteChunk("1000", 1000, pIn: 3.0f, pOut: 0.0f);
            WriteChunk("2000", 2000, pIn: 2.0f, pOut: 0.0f);

            var opts = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                Density = 1000f,
                TrailingWindowIterations = 5,
                TrailingWindowFraction = 0.20f
            };

            OpenFoamPostProcessResult res = OpenFoamPostProcessor.Evaluate(caseDir, opts);

            Assert.True(res.MonitoredSeries.TryGetValue("PressureDrop", out IReadOnlyList<float>? dpSeries));
            Assert.Equal(45, dpSeries!.Count);
            // Tail is the last 15 samples (all in chunk 2000/ where pIn=2.0, pOut=0.0, rho=1000 -> 2000 Pa)
            Assert.Equal(2000f, res.Metrics["PressureDrop"], 1);
            Assert.Equal(0f, res.MassBalanceErrorPercent!.Value, 3);
        }

        [Fact]
        public void FormatOutletBackflowWarning_Flags_Negative_FlowShare_Without_Blocking()
        {
            var metricsWithBackflow = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["FlowShare_outlet_1"] = 105.25f,
                ["FlowShare_outlet_2"] = -5.25f
            };

            string? warning = OpenFoamPostProcessor.FormatOutletBackflowWarning(metricsWithBackflow);
            Assert.NotNull(warning);
            Assert.Contains("outlet_2", warning!);
            Assert.Contains("-5.25%", warning!);
            Assert.DoesNotContain("outlet_1", warning!);

            var healthyMetrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["FlowShare_outlet_1"] = 50.0f,
                ["FlowShare_outlet_2"] = 50.0f
            };
            Assert.Null(OpenFoamPostProcessor.FormatOutletBackflowWarning(healthyMetrics));
        }

        private static void WriteFile(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
