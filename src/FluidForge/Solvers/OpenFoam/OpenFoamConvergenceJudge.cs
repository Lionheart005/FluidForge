using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Verdict on OpenFOAM steady-state convergence, residuals, trailing-window drift, and mass balance.
    /// </summary>
    public sealed record OpenFoamConvergenceVerdict(
        bool Converged,
        bool DivergedOrNaN,
        bool MassBalanceOk,
        float MassBalanceErrorPercent,
        float WorstRelativeDrift,
        int Iterations,
        IReadOnlyDictionary<string, float> FinalResiduals,
        string Summary,
        bool IsUnsteadyStationary = false,
        bool HasMonotonicDrift = false,
        bool SolverStoppedEarly = false,
        IReadOnlyDictionary<string, float>? MetricUncertainties = null,
        IReadOnlyList<string>? DriftingMetrics = null,
        IReadOnlyDictionary<string, float>? PeriodAlignedMetrics = null,
        bool EnergyBalanceOk = true,
        bool EnergyBalanceWithinLimit = true,
        float? EnergyBalanceErrorPercent = null);

    /// <summary>
    /// Evaluates solver convergence from OpenFOAM solver logs and <see cref="OpenFoamPostProcessResult"/>
    /// time-series, enforcing residual, divergence/NaN, trailing-window drift, and hard
    /// <c>MassBalanceError &lt; 1%</c> gates.
    /// </summary>
    public static class OpenFoamConvergenceJudge
    {
        private static readonly Regex TimeLineRegex = new(
            @"^\s*Time\s*=\s*([0-9eE+\-.]+)",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex ResidualLineRegex = new(
            @"Solving for\s+([A-Za-z0-9_]+),\s*Initial residual\s*=\s*([0-9eE+\-.naninfNANINF]+),\s*Final residual\s*=\s*([0-9eE+\-.naninfNANINF]+)",
            RegexOptions.Compiled);

        /// <summary>
        /// Evaluates convergence using <paramref name="solverOutput"/> and <paramref name="postResult"/>.
        /// </summary>
        public static OpenFoamConvergenceVerdict Judge(
            string? solverOutput,
            OpenFoamPostProcessResult postResult,
            OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(postResult);
            ArgumentNullException.ThrowIfNull(options);

            string log = solverOutput ?? string.Empty;
            var finalResiduals = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool divergedOrNaN = postResult.HasNonFiniteValues;
            int iterations = 0;

            if (ContainsFatalOrCrashLine(log))
            {
                divergedOrNaN = true;
            }

            foreach (Match tm in TimeLineRegex.Matches(log))
            {
                if (float.TryParse(tm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float t) &&
                    float.IsFinite(t))
                {
                    iterations = Math.Max(iterations, (int)MathF.Round(t));
                }
            }

            foreach (Match rm in ResidualLineRegex.Matches(log))
            {
                string field = rm.Groups[1].Value;
                if (!float.TryParse(rm.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float finalRes) ||
                    !float.IsFinite(finalRes))
                {
                    divergedOrNaN = true;
                    continue;
                }

                if (finalRes > 1e3f)
                    divergedOrNaN = true;

                finalResiduals[field] = finalRes;
            }

            bool solverConvergedEarly = log.Contains("SIMPLE solution converged in", StringComparison.OrdinalIgnoreCase);

            // Mass balance gate (hard gate for Internal3D; non-finite values always fail)
            bool isExternal = string.Equals(options.DomainMode?.Trim(), "External3D", StringComparison.OrdinalIgnoreCase);
            float mbErr = postResult.MassBalanceErrorPercent ?? 0f;
            bool massBalanceOk = isExternal ||
                                 !postResult.MassBalanceErrorPercent.HasValue ||
                                 (float.IsFinite(mbErr) && mbErr <= options.MaxMassBalanceErrorPercent);
            if (postResult.MassBalanceErrorPercent.HasValue && !float.IsFinite(mbErr))
            {
                massBalanceOk = false;
                divergedOrNaN = true;
            }

            // Filter monitored series by options.ResultMetrics (fallback to all series when empty)
            var metricsToJudge = new List<(string TargetKey, string SourceKey)>();
            bool hasConfiguredMetrics = options.ResultMetrics != null && options.ResultMetrics.Count > 0;
            if (hasConfiguredMetrics)
            {
                foreach (KeyValuePair<string, string> kvp in options.ResultMetrics!)
                {
                    string targetKey = (kvp.Key ?? string.Empty).Trim();
                    string sourceKey = string.IsNullOrWhiteSpace(kvp.Value) ? targetKey : kvp.Value.Trim();

                    // PressureDrop is an internal-flow quantity: in an external domain it only measures the
                    // far-field pressure offset, so it must never decide convergence or trigger restarts,
                    // even if it ended up in ResultMetrics (e.g. as a leftover default).
                    if (isExternal && (IsPressureDrop(targetKey) || IsPressureDrop(sourceKey)))
                        continue;

                    if (targetKey.Length > 0)
                        metricsToJudge.Add((targetKey, sourceKey));
                }
                if (metricsToJudge.Count == 0)
                    hasConfiguredMetrics = false;
            }
            if (!hasConfiguredMetrics)
            {
                foreach (string key in postResult.MonitoredSeries.Keys)
                {
                    if (isExternal && string.Equals(key, "PressureDrop", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!isExternal && (string.Equals(key, "Drag", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(key, "Lift", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    metricsToJudge.Add((key, key));
                }
            }

            // Phase 7B: the transported heat must be stationary as well (drift of Q_fluid = m*cp*(T_out - T_in)).
            bool thermal = OpenFoamThermalCaseWriter.IsEnabled(options);
            if (thermal &&
                TryGetSeries(postResult.MonitoredSeries, OpenFoamThermalPostProcessor.HeatTransferKey, out _) &&
                !metricsToJudge.Any(m => string.Equals(m.SourceKey, OpenFoamThermalPostProcessor.HeatTransferKey, StringComparison.OrdinalIgnoreCase)))
            {
                metricsToJudge.Add((OpenFoamThermalPostProcessor.HeatTransferKey, OpenFoamThermalPostProcessor.HeatTransferKey));
            }

            // Trailing-window drift check across monitored series (MetricTolerance + BatchStatistics)
            float rtol = options.RelativeDriftTolerance > 0f ? options.RelativeDriftTolerance : 0.005f;
            float worstDrift = 0f;
            bool driftOk = true;
            bool hasMonotonicDrift = false;
            bool anyUnsteadyStationary = false;
            int matchedSeriesCount = 0;
            int window = Math.Max(4, options.TrailingWindowIterations);
            var metricUncertainties = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var driftingMetrics = new List<string>();
            var judgedSeries = new List<(string TargetKey, IReadOnlyList<float> FullSeries, List<float> Tail, bool WasUnsteady)>();

            foreach ((string targetKey, string sourceKey) in metricsToJudge)
            {
                if (!TryGetSeries(postResult.MonitoredSeries, sourceKey, out IReadOnlyList<float>? values) || values == null)
                    continue;

                matchedSeriesCount++;
                if (values.Count < 4) continue;

                // Use at most the final third of iterations (when N < 3*window) so early
                // startup transients do not trigger false drift on fast-converging runs.
                int count = OpenFoamPostProcessor.ResolveEffectiveTailCount(values.Count, window, options.TrailingWindowFraction);
                if (count < 4) continue;
                int start = values.Count - count;

                var tail = new List<float>(count);
                bool nonFiniteInTail = false;
                for (int i = start; i < values.Count; i++)
                {
                    float v = values[i];
                    if (!float.IsFinite(v))
                    {
                        nonFiniteInTail = true;
                        break;
                    }
                    tail.Add(v);
                }

                if (nonFiniteInTail)
                {
                    divergedOrNaN = true;
                    driftOk = false;
                    continue;
                }

                int half = tail.Count / 2;
                double firstSum = 0.0;
                for (int i = 0; i < half; i++)
                    firstSum += tail[i];

                double secondSum = 0.0;
                for (int i = tail.Count - half; i < tail.Count; i++)
                    secondSum += tail[i];

                double totalSum = 0.0;
                for (int i = 0; i < tail.Count; i++)
                    totalSum += tail[i];

                double mean1 = firstSum / half;
                double mean2 = secondSum / half;
                double tailMean = totalSum / tail.Count;
                double absDrift = Math.Abs(mean2 - mean1);

                float atol = MetricTolerance.AbsoluteFor(targetKey, options.AbsoluteTolerances);
                if (atol == 0f && !string.Equals(sourceKey, targetKey, StringComparison.OrdinalIgnoreCase))
                    atol = MetricTolerance.AbsoluteFor(sourceKey, options.AbsoluteTolerances);

                double denom = Math.Max(rtol * Math.Abs(tailMean) + atol, 1e-12);
                double normalizedDrift = absDrift / denom;
                float effectiveDrift = (float)(normalizedDrift * rtol);

                if (!double.IsFinite(normalizedDrift) || !float.IsFinite(effectiveDrift))
                {
                    divergedOrNaN = true;
                    driftOk = false;
                    continue;
                }

                worstDrift = MathF.Max(worstDrift, effectiveDrift);

                double se = double.NaN;
                bool trendSignificant = false;
                bool hasBatchStats = tail.Count >= 16 &&
                                     ConvergenceStatistics.BatchStatistics(tail, out se, out trendSignificant);
                if (hasBatchStats && double.IsFinite(se))
                {
                    metricUncertainties[targetKey] = (float)(se / Math.Max(Math.Abs(tailMean), 1e-7));
                }

                bool thisUnsteady = false;
                if (normalizedDrift > 1.0)
                {
                    if (hasBatchStats && !trendSignificant)
                    {
                        anyUnsteadyStationary = true;
                        thisUnsteady = true;
                    }
                    else
                    {
                        hasMonotonicDrift = true;
                        driftOk = false;
                        driftingMetrics.Add(targetKey);
                    }
                }

                judgedSeries.Add((targetKey, values, tail, thisUnsteady));
            }

            bool missingConfiguredSeries = hasConfiguredMetrics &&
                                           postResult.MonitoredSeries.Count > 0 &&
                                           matchedSeriesCount == 0;
            if (missingConfiguredSeries)
                driftOk = false;

            bool isUnsteadyStationary = !divergedOrNaN && !hasMonotonicDrift && anyUnsteadyStationary;

            // Multi-period & minimum-iteration safeguard for UnsteadyStationary (Item 3.2)
            bool unsteadyGuardBlocked = false;
            string? unsteadyGuardSummary = null;
            float maxDetectedPeriod = 0f;
            int minUnsteadyTail = int.MaxValue;
            var detectedPeriods = new Dictionary<string, (float Period, int Cycles)>(StringComparer.OrdinalIgnoreCase);

            if (isUnsteadyStationary)
            {
                foreach (var entry in judgedSeries)
                {
                    float period = ConvergenceStatistics.EstimateDominantPeriod(entry.Tail, out int cycles);
                    if (period <= 0f && entry.FullSeries.Count > entry.Tail.Count)
                    {
                        int wideCount = Math.Min(entry.FullSeries.Count, Math.Max(entry.Tail.Count, entry.FullSeries.Count / 2));
                        var wideTail = new List<float>(wideCount);
                        bool allFinite = true;
                        for (int i = entry.FullSeries.Count - wideCount; i < entry.FullSeries.Count; i++)
                        {
                            float v = entry.FullSeries[i];
                            if (!float.IsFinite(v)) { allFinite = false; break; }
                            wideTail.Add(v);
                        }
                        if (allFinite && wideTail.Count >= 16)
                        {
                            period = ConvergenceStatistics.EstimateDominantPeriod(wideTail, out _);
                            cycles = period > 0f ? (int)MathF.Floor(entry.Tail.Count / period) : 0;
                        }
                    }

                    if (period > 0f)
                        detectedPeriods[entry.TargetKey] = (period, cycles);

                    if (entry.WasUnsteady)
                    {
                        if (period > maxDetectedPeriod) maxDetectedPeriod = period;
                        if (entry.Tail.Count < minUnsteadyTail) minUnsteadyTail = entry.Tail.Count;
                    }
                }

                if (minUnsteadyTail == int.MaxValue) minUnsteadyTail = 0;

                // Enforce guard only while total EndTime budget is NOT yet exhausted
                bool budgetExhausted = options.EndTime > 0 && iterations >= options.EndTime;
                if (!budgetExhausted)
                {
                    bool tooFewIters = options.MinUnsteadyIterations > 0 && iterations < options.MinUnsteadyIterations;
                    bool tooFewPeriods = maxDetectedPeriod > 0f
                        && options.MinUnsteadyPeriods > 0f
                        && minUnsteadyTail < options.MinUnsteadyPeriods * maxDetectedPeriod;
                    int minTailFloor = Math.Min(400, Math.Max(16, iterations / 2));
                    bool tooShortWindow = options.MinUnsteadyIterations > 0 && minUnsteadyTail < minTailFloor;

                    if (tooFewIters || tooFewPeriods || tooShortWindow)
                    {
                        unsteadyGuardBlocked = true;
                        string periodInfo = maxDetectedPeriod > 0f
                            ? $", T~{maxDetectedPeriod.ToString("0.#", CultureInfo.InvariantCulture)}, tail={minUnsteadyTail} (< {options.MinUnsteadyPeriods.ToString("0.#", CultureInfo.InvariantCulture)} periods)"
                            : $", tail={minUnsteadyTail}";
                        unsteadyGuardSummary =
                            $"Unsteady oscillation detected at t={iterations} (< MinUnsteadyIterations {options.MinUnsteadyIterations}{periodInfo}); continuing to extend averaging window.";
                    }
                }
            }

            // Residual check: when residuals were logged, allow generous factor if solver stopped via residualControl or drift is stationary.
            bool residualsOk = true;
            if (!solverConvergedEarly && finalResiduals.Count > 0)
            {
                float target = options.ResidualTarget > 0f ? options.ResidualTarget : 1e-4f;
                float maxResidual = finalResiduals.Values.Max();
                if (maxResidual > target * 10f && !driftOk && !isUnsteadyStationary)
                    residualsOk = false;
                else if (maxResidual > MathF.Max(target * 100f, 0.1f))
                    residualsOk = false;
            }

            // Phase 7B energy balance gate: hard (Fail) in Medium/StandardFine, warning only (Warn) in FastAndDirty.
            bool energyBalanceOk = true;
            bool energyBalanceWithinLimit = true;
            float? energyBalanceErr = null;
            string energyGate = "Off";
            if (thermal)
            {
                energyGate = OpenFoamThermalPostProcessor.ResolveEnergyBalanceGate(options.Thermal!);
                float maxErr = options.Thermal!.MaxEnergyBalanceErrorPercent > 0f ? options.Thermal.MaxEnergyBalanceErrorPercent : 2.0f;
                if (postResult.Metrics.TryGetValue(OpenFoamThermalPostProcessor.EnergyBalanceErrorKey, out float eb))
                {
                    energyBalanceErr = eb;
                    if (!float.IsFinite(eb))
                    {
                        divergedOrNaN = true;
                        energyBalanceWithinLimit = false;
                    }
                    else
                    {
                        energyBalanceWithinLimit = eb <= maxErr;
                    }
                }
                else
                {
                    // No thermal post-processing output: the balance cannot be verified.
                    energyBalanceWithinLimit = false;
                }
                energyBalanceOk = energyGate != "Fail" || energyBalanceWithinLimit;
            }

            bool converged = !divergedOrNaN && massBalanceOk && energyBalanceOk && driftOk && residualsOk && !unsteadyGuardBlocked;

            // Integer-period-aligned mean to eliminate phase-truncation bias when UnsteadyStationary is accepted
            Dictionary<string, float>? periodAlignedMetrics = null;
            if (isUnsteadyStationary && converged && detectedPeriods.Count > 0)
            {
                periodAlignedMetrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in judgedSeries)
                {
                    if (!detectedPeriods.TryGetValue(entry.TargetKey, out var pc) || pc.Period <= 0f)
                        continue;

                    int totalCycles = (int)MathF.Floor(entry.Tail.Count / pc.Period);
                    if (totalCycles < 1)
                        continue;

                    int alignedN = Math.Min(entry.Tail.Count, Math.Max(1, (int)MathF.Round(totalCycles * pc.Period)));
                    double sum = 0.0;
                    int validCount = 0;
                    for (int i = entry.FullSeries.Count - alignedN; i < entry.FullSeries.Count; i++)
                    {
                        float v = entry.FullSeries[i];
                        if (float.IsFinite(v)) { sum += v; validCount++; }
                    }
                    if (validCount > 0)
                        periodAlignedMetrics[entry.TargetKey] = (float)(sum / validCount);
                }
                if (periodAlignedMetrics.Count == 0)
                    periodAlignedMetrics = null;
            }

            string summary = divergedOrNaN
                ? "Solver diverged or produced non-finite values."
                : !massBalanceOk
                    ? $"Mass balance error {mbErr.ToString("0.00", CultureInfo.InvariantCulture)}% exceeds limit {options.MaxMassBalanceErrorPercent.ToString("0.00", CultureInfo.InvariantCulture)}%."
                    : !energyBalanceOk
                        ? (energyBalanceErr.HasValue
                            ? $"Energy balance error {energyBalanceErr.Value.ToString("0.00", CultureInfo.InvariantCulture)}% exceeds limit {options.Thermal!.MaxEnergyBalanceErrorPercent.ToString("0.00", CultureInfo.InvariantCulture)}% (h/T, p_rgh)."
                            : "Energy balance unavailable (no wallHeatFlux / bulk temperature output in postProcessing).")
                    : missingConfiguredSeries
                        ? "None of the configured ResultMetrics series were found in postProcessing output."
                        : unsteadyGuardBlocked && unsteadyGuardSummary != null
                            ? unsteadyGuardSummary
                            : !driftOk
                                ? $"Trailing-window drift {(worstDrift * 100f).ToString("0.00", CultureInfo.InvariantCulture)}% exceeds limit {(rtol * 100f).ToString("0.00", CultureInfo.InvariantCulture)}%."
                                : !residualsOk
                                    ? "Residuals did not reach target."
                                    : isUnsteadyStationary
                                        ? (periodAlignedMetrics != null
                                            ? "Converged (stationary oscillation, integer-period-aligned mean used)."
                                            : "Converged (stationary oscillation, tail-window mean used).")
                                        : "Converged.";

            return new OpenFoamConvergenceVerdict(
                converged,
                divergedOrNaN,
                massBalanceOk,
                mbErr,
                worstDrift,
                iterations,
                finalResiduals,
                summary,
                IsUnsteadyStationary: isUnsteadyStationary,
                HasMonotonicDrift: hasMonotonicDrift,
                SolverStoppedEarly: solverConvergedEarly,
                MetricUncertainties: metricUncertainties,
                DriftingMetrics: driftingMetrics,
                PeriodAlignedMetrics: periodAlignedMetrics,
                EnergyBalanceOk: energyBalanceOk,
                EnergyBalanceWithinLimit: energyBalanceWithinLimit,
                EnergyBalanceErrorPercent: energyBalanceErr);
        }

        private static bool IsPressureDrop(string key)
            => string.Equals(key, "PressureDrop", StringComparison.OrdinalIgnoreCase);

        private static bool TryGetSeries(
            IReadOnlyDictionary<string, IReadOnlyList<float>> series,
            string key,
            out IReadOnlyList<float>? values)
        {
            if (series.TryGetValue(key, out values))
                return true;

            foreach (KeyValuePair<string, IReadOnlyList<float>> kvp in series)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    values = kvp.Value;
                    return true;
                }
            }

            values = null;
            return false;
        }

        private static bool ContainsFatalOrCrashLine(string log)
        {
            if (string.IsNullOrEmpty(log))
                return false;

            foreach (string rawLine in log.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                // OpenFOAM startup banner prints:
                // "trapFpe: Floating point exception trapping enabled (FOAM_SIGFPE)."
                if (line.StartsWith("trapFpe:", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (line.Contains("FOAM FATAL", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Floating point exception", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("SIGFPE", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
