using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Single time sample of patch area-averaged pressure and velocity.
    /// </summary>
    public sealed record PatchPressureVelocitySample(float Time, float KinematicPressure, Vector3 Velocity);

    /// <summary>
    /// Single time sample of the mass-flux (<c>phi</c>) weighted patch averages of kinematic pressure and
    /// <c>|U|^2</c> (function object <c>totalPressure_&lt;patch&gt;</c>).
    /// </summary>
    public sealed record PatchTotalPressureSample(float Time, float KinematicPressure, float MagSqrVelocity);

    /// <summary>
    /// Single time sample of patch volumetric flux <c>phi</c>.
    /// </summary>
    public sealed record PatchFluxSample(float Time, float Flux);

    /// <summary>
    /// Aggregated OpenFOAM post-processing metrics extracted from <c>postProcessing/</c>.
    /// </summary>
    public sealed record OpenFoamPostProcessResult(
        IReadOnlyDictionary<string, float> Metrics,
        IReadOnlyDictionary<string, IReadOnlyList<float>> MonitoredSeries,
        float? YPlusMed,
        float? YPlusP95,
        float? YPlusMax,
        float? MassBalanceErrorPercent,
        float? FlowImbalancePercent,
        float? InletSpeedMs,
        bool HasNonFiniteValues,
        float? FlowDistributionCvPercent = null);

    /// <summary>
    /// Reads OpenFOAM ESI <c>v2506</c> <c>postProcessing/</c> <c>.dat</c> files
    /// (<c>surfaceFieldValue</c>, <c>yPlus</c>, <c>forceCoeffs</c>) and computes
    /// internal pressure-drop, mass-balance, flow-imbalance, y+, and aerodynamic metrics.
    /// </summary>
    public static class OpenFoamPostProcessor
    {
        private static readonly Regex VectorLiteralRegex = new(
            @"\(\s*([0-9eE+\-.naninfNANINF]+)\s+([0-9eE+\-.naninfNANINF]+)\s+([0-9eE+\-.naninfNANINF]+)\s*\)",
            RegexOptions.Compiled);

        /// <summary>
        /// Evaluates <c>postProcessing/</c> inside <paramref name="caseDirectory"/> according to <paramref name="options"/>.
        /// </summary>
        public static OpenFoamPostProcessResult Evaluate(string caseDirectory, OpenFoamOptions options)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentNullException.ThrowIfNull(options);

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var series = new Dictionary<string, IReadOnlyList<float>>(StringComparer.OrdinalIgnoreCase);
            bool hasNonFinite = false;

            string postDir = Path.Combine(caseDirectory, "postProcessing");
            string inletName = string.IsNullOrWhiteSpace(options.InletPatchName) ? "inlet" : options.InletPatchName.Trim();
            string outletPrefix = string.IsNullOrWhiteSpace(options.OutletPatchPrefix) ? "outlet" : options.OutletPatchPrefix.Trim();

            float? massBalanceErr = null;
            float? flowImbalance = null;
            float? flowDistributionCv = null;
            float? inletSpeed = null;

            if (Directory.Exists(postDir))
            {
                EvaluateInternalFlow(
                    postDir, options, inletName, outletPrefix,
                    metrics, series, ref massBalanceErr, ref flowImbalance, ref flowDistributionCv, ref inletSpeed, ref hasNonFinite);

                EvaluateForceCoeffs(postDir, options, metrics, series, ref hasNonFinite);

                // Phase 7B: heat transfer metrics (bulk temperatures, wall heat flux, energy balance, h, Nu, j, PEC).
                if (OpenFoamThermalCaseWriter.IsEnabled(options))
                    OpenFoamThermalPostProcessor.Evaluate(caseDirectory, options, metrics, series, ref hasNonFinite);

                // Phase 7C: multi-region CHT metrics and coupled solid-fluid energy balance.
                if (OpenFoamChtCaseWriter.IsEnabled(options))
                    OpenFoamChtPostProcessor.Evaluate(caseDirectory, options, metrics, ref hasNonFinite);
            }

            (float? ypMed, float? ypP95, float? ypMax) = EvaluateYPlus(postDir);
            if (ypMed.HasValue) metrics["YPlus_Med"] = ypMed.Value;
            if (ypP95.HasValue) metrics["YPlus_P95"] = ypP95.Value;
            if (ypMax.HasValue) metrics["YPlus_Max"] = ypMax.Value;

            return new OpenFoamPostProcessResult(
                metrics,
                series,
                ypMed,
                ypP95,
                ypMax,
                massBalanceErr,
                flowImbalance,
                inletSpeed,
                hasNonFinite,
                flowDistributionCv);
        }

        /// <summary>
        /// Formats a non-blocking warning listing any outlet patches with negative flow share (backflow),
        /// or <c>null</c> when all outlets have non-negative flow share.
        /// </summary>
        public static string? FormatOutletBackflowWarning(IReadOnlyDictionary<string, float> metrics)
        {
            if (metrics == null || metrics.Count == 0) return null;

            var backflow = new List<string>();
            foreach (KeyValuePair<string, float> kvp in metrics.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Key.StartsWith("FlowShare_", StringComparison.OrdinalIgnoreCase)
                    && float.IsFinite(kvp.Value)
                    && kvp.Value < 0f)
                {
                    string outletName = kvp.Key.Substring("FlowShare_".Length);
                    backflow.Add($"{outletName} ({kvp.Value.ToString("0.00", CultureInfo.InvariantCulture)}%)");
                }
            }

            if (backflow.Count == 0) return null;

            return $"[Backflow] Outlet backflow detected (negative FlowShare): {string.Join(", ", backflow)}. "
                + "Variant is not automatically disqualified (add a PostCfdConstraints rule FlowShare_<outlet> >= 0 to enforce a hard gate).";
        }

        private static void EvaluateInternalFlow(
            string postDir,
            OpenFoamOptions options,
            string inletName,
            string outletPrefix,
            Dictionary<string, float> metrics,
            Dictionary<string, IReadOnlyList<float>> series,
            ref float? massBalanceErr,
            ref float? flowImbalance,
            ref float? flowDistributionCv,
            ref float? inletSpeed,
            ref bool hasNonFinite)
        {
            var pressureSamplesByPatch = new Dictionary<string, IReadOnlyList<PatchPressureVelocitySample>>(StringComparer.OrdinalIgnoreCase);
            var fluxSamplesByPatch = new Dictionary<string, IReadOnlyList<PatchFluxSample>>(StringComparer.OrdinalIgnoreCase);
            var totalPressureByPatch = new Dictionary<string, IReadOnlyList<PatchTotalPressureSample>>(StringComparer.OrdinalIgnoreCase);

            foreach (string funcDir in Directory.EnumerateDirectories(postDir))
            {
                string dirName = Path.GetFileName(funcDir);
                if (dirName.StartsWith("totalPressure_", StringComparison.OrdinalIgnoreCase))
                {
                    string patch = dirName.Substring("totalPressure_".Length);
                    var merged = new List<PatchTotalPressureSample>();
                    foreach (string datFile in FindAllDatFilesChronological(funcDir, "surfaceFieldValue.dat"))
                    {
                        IReadOnlyList<PatchTotalPressureSample> parsed = ParseTotalPressureDat(datFile, out bool nonFinite);
                        if (nonFinite) hasNonFinite = true;
                        MergeTimeSeries(merged, parsed, static s => s.Time);
                    }
                    if (merged.Count > 0)
                        totalPressureByPatch[patch] = merged;
                }
                else if (dirName.StartsWith("pressure_", StringComparison.OrdinalIgnoreCase))
                {
                    string patch = dirName.Substring("pressure_".Length);
                    IReadOnlyList<string> datFiles = FindAllDatFilesChronological(funcDir, "surfaceFieldValue.dat");
                    if (datFiles.Count > 0)
                    {
                        var merged = new List<PatchPressureVelocitySample>();
                        foreach (string datFile in datFiles)
                        {
                            IReadOnlyList<PatchPressureVelocitySample> parsed = ParsePressureVelocityDat(datFile, out bool nonFinite);
                            if (nonFinite) hasNonFinite = true;
                            MergeTimeSeries(merged, parsed, static s => s.Time);
                        }
                        if (merged.Count > 0)
                            pressureSamplesByPatch[patch] = merged;
                    }
                }
                else if (dirName.StartsWith("flow_", StringComparison.OrdinalIgnoreCase))
                {
                    string patch = dirName.Substring("flow_".Length);
                    IReadOnlyList<string> datFiles = FindAllDatFilesChronological(funcDir, "surfaceFieldValue.dat");
                    if (datFiles.Count > 0)
                    {
                        var merged = new List<PatchFluxSample>();
                        foreach (string datFile in datFiles)
                        {
                            IReadOnlyList<PatchFluxSample> parsed = ParseFluxDat(datFile, out bool nonFinite);
                            if (nonFinite) hasNonFinite = true;
                            MergeTimeSeries(merged, parsed, static s => s.Time);
                        }
                        if (merged.Count > 0)
                            fluxSamplesByPatch[patch] = merged;
                    }
                }
            }

            if (!pressureSamplesByPatch.TryGetValue(inletName, out IReadOnlyList<PatchPressureVelocitySample>? inletPSeries) ||
                inletPSeries.Count == 0)
            {
                return;
            }

            var outletPatches = pressureSamplesByPatch.Keys
                .Where(k => k.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (outletPatches.Count == 0)
                return;

            double rho = Math.Max(options.Density, 1e-6);
            // Phase 7B: buoyantSimpleFoam monitors p_rgh in Pa; converted to kinematic so every formula below stays the
            // same. Exactly 1.0 (no change) for simpleFoam's kinematic p.
            double pScale = PressureToKinematicScale(options, rho);

            // Average over trailing window for each patch
            PatchPressureVelocitySample inMean = TailMeanPressureVelocity(inletPSeries, options);
            inletSpeed = inMean.Velocity.Length();

            double pInStat = inMean.KinematicPressure * pScale * rho;
            double pInTot = rho * (inMean.KinematicPressure * pScale + 0.5 * inMean.Velocity.LengthSquared());

            double phiIn = fluxSamplesByPatch.TryGetValue(inletName, out IReadOnlyList<PatchFluxSample>? inFluxSeries)
                ? TailMeanFlux(inFluxSeries, options)
                : 0.0;

            double weightSum = 0.0;
            double weightedOutStat = 0.0;
            double weightedOutTot = 0.0;
            var outletFluxes = new List<double>(outletPatches.Count);

            foreach (string outPatch in outletPatches)
            {
                PatchPressureVelocitySample outMean = TailMeanPressureVelocity(pressureSamplesByPatch[outPatch], options);
                double pOutStat = outMean.KinematicPressure * pScale * rho;
                double pOutTot = rho * (outMean.KinematicPressure * pScale + 0.5 * outMean.Velocity.LengthSquared());

                double phiOut = fluxSamplesByPatch.TryGetValue(outPatch, out IReadOnlyList<PatchFluxSample>? outFluxSeries)
                    ? TailMeanFlux(outFluxSeries, options)
                    : 0.0;

                outletFluxes.Add(phiOut);
                double w = Math.Abs(phiOut);
                if (w > 1e-15)
                {
                    weightSum += w;
                    weightedOutStat += w * pOutStat;
                    weightedOutTot += w * pOutTot;
                }
            }

            if (weightSum <= 0.0)
            {
                // Fallback to equal weighting if flux files were omitted or zero.
                foreach (string outPatch in outletPatches)
                {
                    PatchPressureVelocitySample outMean = TailMeanPressureVelocity(pressureSamplesByPatch[outPatch], options);
                    weightedOutStat += outMean.KinematicPressure * pScale * rho;
                    weightedOutTot += rho * (outMean.KinematicPressure * pScale + 0.5 * outMean.Velocity.LengthSquared());
                    weightSum += 1.0;
                }
            }

            double avgOutStat = weightedOutStat / weightSum;
            double avgOutTot = weightedOutTot / weightSum;

            float dpTot = (float)(pInTot - avgOutTot);
            float dpStat = (float)(pInStat - avgOutStat);

            // PressureDrop = mass-flux weighted total pressure (what a pump has to supply, independent of the velocity
            // profile). The older area-mean definition is kept as PressureDropAreaMean for comparison.
            bool hasMassFluxDrop = TryComputeMassFluxPressureDrop(
                totalPressureByPatch, fluxSamplesByPatch, inletName, outletPatches, options, rho,
                out float dpMassFlux, out IReadOnlyList<float>? dpMassFluxSeries, pScale);

            if (!float.IsFinite(dpTot) || !float.IsFinite(dpStat) || (hasMassFluxDrop && !float.IsFinite(dpMassFlux)))
            {
                hasNonFinite = true;
            }
            else
            {
                metrics["PressureDropStatic"] = dpStat;
                if (hasMassFluxDrop)
                {
                    metrics["PressureDrop"] = dpMassFlux;
                    metrics["PressureDropAreaMean"] = dpTot;
                }
                else
                {
                    metrics["PressureDrop"] = dpTot;
                    SimulationLog.Warning(
                        "[OpenFOAM] Mass-flux weighted total pressure (postProcessing/totalPressure_*) is unavailable -- "
                        + "PressureDrop falls back to the area-mean definition (|<U>|^2 kinetic term).");
                }
            }

            // Build time series for PressureDrop convergence drift evaluation
            int minCount = inletPSeries.Count;
            foreach (string outPatch in outletPatches)
                minCount = Math.Min(minCount, pressureSamplesByPatch[outPatch].Count);

            if (minCount >= 2)
            {
                var dpSeries = new List<float>(minCount);
                for (int idx = 0; idx < minCount; idx++)
                {
                    PatchPressureVelocitySample sIn = inletPSeries[inletPSeries.Count - minCount + idx];
                    double totIn = rho * (sIn.KinematicPressure * pScale + 0.5 * sIn.Velocity.LengthSquared());

                    double totOutSum = 0.0;
                    double wOutSum = 0.0;
                    foreach (string outPatch in outletPatches)
                    {
                        IReadOnlyList<PatchPressureVelocitySample> os = pressureSamplesByPatch[outPatch];
                        PatchPressureVelocitySample sOut = os[os.Count - minCount + idx];
                        double totOut = rho * (sOut.KinematicPressure * pScale + 0.5 * sOut.Velocity.LengthSquared());

                        double w = 1.0;
                        if (fluxSamplesByPatch.TryGetValue(outPatch, out IReadOnlyList<PatchFluxSample>? ofs) &&
                            ofs.Count >= minCount)
                        {
                            double fw = Math.Abs(ofs[ofs.Count - minCount + idx].Flux);
                            if (fw > 1e-15) w = fw;
                        }

                        totOutSum += w * totOut;
                        wOutSum += w;
                    }

                    double dpSample = totIn - (totOutSum / Math.Max(wOutSum, 1e-15));
                    if (double.IsFinite(dpSample))
                        dpSeries.Add((float)dpSample);
                }

                if (dpSeries.Count > 0)
                    series["PressureDrop"] = dpSeries;
            }

            if (hasMassFluxDrop && dpMassFluxSeries is { Count: > 0 })
                series["PressureDrop"] = dpMassFluxSeries;

            // Mass balance and flow imbalance
            if (fluxSamplesByPatch.ContainsKey(inletName) && outletPatches.All(fluxSamplesByPatch.ContainsKey))
            {
                double sumOut = outletFluxes.Sum();
                double denom = Math.Max(Math.Abs(phiIn), 1e-12);
                double mbErr = 100.0 * Math.Abs(phiIn + sumOut) / denom;
                if (double.IsFinite(mbErr))
                {
                    float mbFloat = (float)mbErr;
                    metrics["MassBalanceError"] = mbFloat;
                    massBalanceErr = mbFloat;
                }
                else
                {
                    hasNonFinite = true;
                }

                if (outletFluxes.Count >= 2)
                {
                    // Flow share of every outlet in percent of the total outflow.
                    for (int k = 0; k < outletPatches.Count; k++)
                        metrics[$"FlowShare_{outletPatches[k]}"] = (float)(100.0 * outletFluxes[k] / (Math.Abs(sumOut) > 1e-15 ? sumOut : 1.0));

                    double maxOut = outletFluxes.Max();
                    double minOut = outletFluxes.Min();
                    double meanMag = outletFluxes.Select(Math.Abs).Average();
                    double imb = 100.0 * (maxOut - minOut) / Math.Max(meanMag, 1e-12);
                    float imbFloat = double.IsFinite(imb) ? (float)imb : 0f;
                    metrics["FlowImbalance"] = imbFloat;
                    flowImbalance = imbFloat;

                    double meanOut = outletFluxes.Average();
                    double varOut = 0.0;
                    foreach (double f in outletFluxes)
                    {
                        double d = f - meanOut;
                        varOut += d * d;
                    }
                    double cv = 100.0 * Math.Sqrt(varOut / outletFluxes.Count) / Math.Max(Math.Abs(meanOut), 1e-12);
                    float cvFloat = double.IsFinite(cv) ? (float)cv : 0f;
                    metrics["FlowDistributionCv"] = cvFloat;
                    flowDistributionCv = cvFloat;

                    // Build chronological FlowDistributionCv time series over common outlet flux samples
                    int minFluxCount = int.MaxValue;
                    foreach (string outPatch in outletPatches)
                        minFluxCount = Math.Min(minFluxCount, fluxSamplesByPatch[outPatch].Count);

                    if (minFluxCount >= 2 && minFluxCount < int.MaxValue)
                    {
                        var cvSeries = new List<float>(minFluxCount);
                        var sampleFluxes = new double[outletPatches.Count];
                        for (int idx = 0; idx < minFluxCount; idx++)
                        {
                            double sumF = 0.0;
                            for (int p = 0; p < outletPatches.Count; p++)
                            {
                                IReadOnlyList<PatchFluxSample> fs = fluxSamplesByPatch[outletPatches[p]];
                                double val = fs[fs.Count - minFluxCount + idx].Flux;
                                sampleFluxes[p] = val;
                                sumF += val;
                            }
                            double mF = sumF / outletPatches.Count;
                            double vF = 0.0;
                            for (int p = 0; p < outletPatches.Count; p++)
                            {
                                double d = sampleFluxes[p] - mF;
                                vF += d * d;
                            }
                            double cvSample = 100.0 * Math.Sqrt(vF / outletPatches.Count) / Math.Max(Math.Abs(mF), 1e-12);
                            if (double.IsFinite(cvSample))
                                cvSeries.Add((float)cvSample);
                        }
                        if (cvSeries.Count > 0)
                            series["FlowDistributionCv"] = cvSeries;
                    }
                }
                else
                {
                    metrics["FlowImbalance"] = 0f;
                    flowImbalance = 0f;
                    metrics["FlowDistributionCv"] = 0f;
                    flowDistributionCv = 0f;
                }
            }
        }

        private readonly record struct ForceCoeffSample(float Time, float? Cd, float? Cl);

        private static void EvaluateForceCoeffs(
            string postDir,
            OpenFoamOptions options,
            Dictionary<string, float> metrics,
            Dictionary<string, IReadOnlyList<float>> series,
            ref bool hasNonFinite)
        {
            string forceDir = Path.Combine(postDir, "forceCoeffs");
            if (!Directory.Exists(forceDir)) return;

            IReadOnlyList<string> datFiles = FindAllDatFilesChronological(forceDir, "coefficient.dat");
            if (datFiles.Count == 0)
                datFiles = FindAllDatFilesChronological(forceDir, "forceCoeffs.dat");
            if (datFiles.Count == 0) return;

            var merged = new List<ForceCoeffSample>();
            foreach (string datFile in datFiles)
            {
                var fileSamples = new List<ForceCoeffSample>();
                int cdCol = -1;
                int clCol = -1;

                foreach (string rawLine in File.ReadLines(datFile))
                {
                    string trimmed = rawLine.Trim();
                    if (trimmed.Length == 0) continue;

                    if (trimmed.StartsWith('#'))
                    {
                        string headerContent = trimmed.TrimStart('#').Trim();
                        string[] headerCols = headerContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 0; i < headerCols.Length; i++)
                        {
                            if (headerCols[i].Equals("Cd", StringComparison.OrdinalIgnoreCase)) cdCol = i;
                            else if (headerCols[i].Equals("Cl", StringComparison.OrdinalIgnoreCase)) clCol = i;
                        }
                        continue;
                    }

                    string[] cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (cols.Length == 0 || !TryParseFloat(cols[0], out float time))
                    {
                        if (cols.Length > 0) hasNonFinite = true;
                        continue;
                    }

                    int effectiveCdCol = cdCol >= 0 ? cdCol : 1;
                    int effectiveClCol = clCol >= 0 ? clCol : 2;

                    float? cdVal = null;
                    if (effectiveCdCol < cols.Length)
                    {
                        if (TryParseFloat(cols[effectiveCdCol], out float cd))
                            cdVal = cd;
                        else
                            hasNonFinite = true;
                    }

                    float? clVal = null;
                    if (effectiveClCol < cols.Length)
                    {
                        if (TryParseFloat(cols[effectiveClCol], out float cl))
                            clVal = cl;
                        else
                            hasNonFinite = true;
                    }

                    fileSamples.Add(new ForceCoeffSample(time, cdVal, clVal));
                }

                MergeTimeSeries(merged, fileSamples, static s => s.Time);
            }

            var cdList = new List<float>(merged.Count);
            var clList = new List<float>(merged.Count);
            foreach (ForceCoeffSample sample in merged)
            {
                if (sample.Cd.HasValue) cdList.Add(sample.Cd.Value);
                if (sample.Cl.HasValue) clList.Add(sample.Cl.Value);
            }

            if (cdList.Count > 0)
            {
                metrics["Drag"] = TailMean(cdList, options);
                series["Drag"] = cdList;
            }
            if (clList.Count > 0)
            {
                metrics["Lift"] = TailMean(clList, options);
                series["Lift"] = clList;
            }
        }

        private static (float? Med, float? P95, float? Max) EvaluateYPlus(string postDir)
        {
            string yPlusDir = Path.Combine(postDir, "yPlus");
            if (!Directory.Exists(yPlusDir))
                return (null, null, null);

            IReadOnlyList<string> datFiles = FindAllDatFilesChronological(yPlusDir, "yPlus.dat");
            if (datFiles.Count == 0)
                return (null, null, null);

            float? bestTime = null;
            var bestAvgs = new List<float>();
            var bestMaxes = new List<float>();

            foreach (string datFile in datFiles)
            {
                float? fileLastTime = null;
                var fileAvgs = new List<float>();
                var fileMaxes = new List<float>();

                foreach (string rawLine in File.ReadLines(datFile))
                {
                    string trimmed = rawLine.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

                    string[] cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    // Format: Time patch min max average
                    if (cols.Length >= 5 &&
                        TryParseFloat(cols[0], out float time) &&
                        TryParseFloat(cols[3], out float maxVal) &&
                        TryParseFloat(cols[4], out float avgVal))
                    {
                        if (!fileLastTime.HasValue || time > fileLastTime.Value + 1e-6f)
                        {
                            fileLastTime = time;
                            fileAvgs.Clear();
                            fileMaxes.Clear();
                        }

                        if (MathF.Abs(time - fileLastTime.Value) <= 1e-6f)
                        {
                            fileAvgs.Add(avgVal);
                            fileMaxes.Add(maxVal);
                        }
                    }
                }

                // Ignore empty restart files without valid rows; newer files at >= bestTime win.
                if (fileLastTime.HasValue && fileAvgs.Count > 0 &&
                    (!bestTime.HasValue || fileLastTime.Value >= bestTime.Value - 1e-6f))
                {
                    bestTime = fileLastTime.Value;
                    bestAvgs = fileAvgs;
                    bestMaxes = fileMaxes;
                }
            }

            if (bestAvgs.Count == 0 || bestMaxes.Count == 0)
                return (null, null, null);

            float ypMed = bestAvgs.Average();
            float ypMax = bestMaxes.Max();
            // Conservative P95 estimate from average and maximum when full surface distribution is absent.
            float ypP95 = MathF.Min(ypMax, ypMed + 0.65f * MathF.Max(0f, ypMax - ypMed));
            return (ypMed, ypP95, ypMax);
        }

        /// <summary>
        /// Parses an OpenFOAM <c>surfaceFieldValue.dat</c> file containing <c>Time areaAverage(p) areaAverage(U)</c>.
        /// </summary>
        public static IReadOnlyList<PatchPressureVelocitySample> ParsePressureVelocityDat(string datPath, out bool hasNonFinite)
        {
            hasNonFinite = false;
            var samples = new List<PatchPressureVelocitySample>();

            foreach (string rawLine in File.ReadLines(datPath))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

                Match vecMatch = VectorLiteralRegex.Match(trimmed);
                if (!vecMatch.Success) continue;

                string scalarPrefix = trimmed.Substring(0, vecMatch.Index).Trim();
                string[] scalarTokens = scalarPrefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (scalarTokens.Length < 2) continue;

                if (!TryParseFloat(scalarTokens[0], out float time) ||
                    !TryParseFloat(scalarTokens[1], out float pKin) ||
                    !TryParseFloat(vecMatch.Groups[1].Value, out float ux) ||
                    !TryParseFloat(vecMatch.Groups[2].Value, out float uy) ||
                    !TryParseFloat(vecMatch.Groups[3].Value, out float uz))
                {
                    hasNonFinite = true;
                    continue;
                }

                samples.Add(new PatchPressureVelocitySample(time, pKin, new Vector3(ux, uy, uz)));
            }

            return samples;
        }

        /// <summary>
        /// Parses an OpenFOAM <c>surfaceFieldValue.dat</c> file containing
        /// <c>Time weightedAverage(p) weightedAverage(magSqrU)</c> (weights: <c>phi</c>).
        /// </summary>
        public static IReadOnlyList<PatchTotalPressureSample> ParseTotalPressureDat(string datPath, out bool hasNonFinite)
        {
            hasNonFinite = false;
            var samples = new List<PatchTotalPressureSample>();

            foreach (string rawLine in File.ReadLines(datPath))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

                string[] cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 3) continue;

                if (!TryParseFloat(cols[0], out float time) ||
                    !TryParseFloat(cols[1], out float pKin) ||
                    !TryParseFloat(cols[2], out float magSqrU))
                {
                    hasNonFinite = true;
                    continue;
                }

                samples.Add(new PatchTotalPressureSample(time, pKin, magSqrU));
            }

            return samples;
        }

        /// <summary>
        /// Total pressure drop <c>p0_in - sum(w_i * p0_out_i) / sum(w_i)</c> in Pa from the mass-flux weighted patch
        /// averages <c>p0 = rho * (p + |U|^2 / 2)</c> (kinematic <c>p</c>); outlets are weighted by their mean |flux|
        /// (equal weights if no flux is available). Returns <c>false</c> if inlet or any outlet lacks data.
        /// </summary>
        internal static bool TryComputeMassFluxPressureDrop(
            IReadOnlyDictionary<string, IReadOnlyList<PatchTotalPressureSample>> totalPressureByPatch,
            IReadOnlyDictionary<string, IReadOnlyList<PatchFluxSample>> fluxSamplesByPatch,
            string inletName,
            IReadOnlyList<string> outletPatches,
            OpenFoamOptions options,
            double rho,
            out float drop,
            out IReadOnlyList<float>? dropSeries,
            double pressureScale = 1.0)
        {
            drop = float.NaN;
            dropSeries = null;
            double pScale = pressureScale;

            if (!totalPressureByPatch.TryGetValue(inletName, out IReadOnlyList<PatchTotalPressureSample>? inSeries) || inSeries.Count == 0)
                return false;

            var outSeries = new List<IReadOnlyList<PatchTotalPressureSample>>(outletPatches.Count);
            foreach (string outPatch in outletPatches)
            {
                if (!totalPressureByPatch.TryGetValue(outPatch, out IReadOnlyList<PatchTotalPressureSample>? s) || s.Count == 0)
                    return false;
                outSeries.Add(s);
            }

            if (outSeries.Count == 0)
                return false;

            double TotalKinematic(PatchTotalPressureSample s) => s.KinematicPressure * pScale + 0.5 * s.MagSqrVelocity;

            double TailMeanTotal(IReadOnlyList<PatchTotalPressureSample> s, OpenFoamOptions options)
            {
                int count = ResolveEffectiveTailCount(s.Count, options);
                double sum = 0.0;
                for (int i = s.Count - count; i < s.Count; i++) sum += TotalKinematic(s[i]);
                return sum / count;
            }

            var weights = new double[outletPatches.Count];
            double weightSum = 0.0;
            for (int o = 0; o < outletPatches.Count; o++)
            {
                if (fluxSamplesByPatch.TryGetValue(outletPatches[o], out IReadOnlyList<PatchFluxSample>? fs))
                    weights[o] = Math.Abs(TailMeanFlux(fs, options));
                weightSum += weights[o] > 1e-15 ? weights[o] : 0.0;
                if (weights[o] <= 1e-15) weights[o] = 0.0;
            }

            if (weightSum <= 0.0)
            {
                Array.Fill(weights, 1.0);
                weightSum = weights.Length;
            }

            double totalOut = 0.0;
            for (int o = 0; o < outSeries.Count; o++)
                totalOut += weights[o] * TailMeanTotal(outSeries[o], options);
            drop = (float)(rho * (TailMeanTotal(inSeries, options) - totalOut / weightSum));

            int minCount = inSeries.Count;
            foreach (IReadOnlyList<PatchTotalPressureSample> s in outSeries)
                minCount = Math.Min(minCount, s.Count);

            if (minCount >= 2)
            {
                var values = new List<float>(minCount);
                for (int idx = 0; idx < minCount; idx++)
                {
                    double totIn = TotalKinematic(inSeries[inSeries.Count - minCount + idx]);
                    double outSum = 0.0, wSum = 0.0;
                    for (int o = 0; o < outSeries.Count; o++)
                    {
                        double w = weights[o];
                        if (fluxSamplesByPatch.TryGetValue(outletPatches[o], out IReadOnlyList<PatchFluxSample>? fs) &&
                            fs.Count >= minCount)
                        {
                            double fw = Math.Abs(fs[fs.Count - minCount + idx].Flux);
                            if (fw > 1e-15) w = fw;
                        }

                        outSum += w * TotalKinematic(outSeries[o][outSeries[o].Count - minCount + idx]);
                        wSum += w;
                    }

                    double sample = rho * (totIn - outSum / Math.Max(wSum, 1e-15));
                    if (double.IsFinite(sample))
                        values.Add((float)sample);
                }

                if (values.Count > 0)
                    dropSeries = values;
            }

            return true;
        }

        /// <summary>
        /// Parses an OpenFOAM <c>surfaceFieldValue.dat</c> file containing <c>Time sum(phi)</c>.
        /// </summary>
        public static IReadOnlyList<PatchFluxSample> ParseFluxDat(string datPath, out bool hasNonFinite)
        {
            hasNonFinite = false;
            var samples = new List<PatchFluxSample>();

            foreach (string rawLine in File.ReadLines(datPath))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

                string[] cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 2) continue;

                if (!TryParseFloat(cols[0], out float time) ||
                    !TryParseFloat(cols[1], out float phi))
                {
                    hasNonFinite = true;
                    continue;
                }

                samples.Add(new PatchFluxSample(time, phi));
            }

            return samples;
        }

        /// <summary>
        /// Factor that converts the monitored patch pressure to kinematic pressure: <c>1</c> for <c>simpleFoam</c>'s
        /// kinematic <c>p</c>; <c>1/rho</c> for the thermal setup (<c>buoyantSimpleFoam</c> monitors <c>p_rgh</c> in Pa).
        /// </summary>
        internal static double PressureToKinematicScale(OpenFoamOptions options, double rho)
            => OpenFoamThermalCaseWriter.IsEnabled(options) ? 1.0 / Math.Max(rho, 1e-6) : 1.0;

        internal static IReadOnlyList<string> FindAllDatFilesChronological(string functionDirectory, string fileName)
        {
            if (!Directory.Exists(functionDirectory))
                return Array.Empty<string>();

            var numeric = new List<(double Time, string Path)>();
            var nonNumeric = new List<string>();

            foreach (string timeDir in Directory.EnumerateDirectories(functionDirectory))
            {
                string candidate = Path.Combine(timeDir, fileName);
                if (!File.Exists(candidate)) continue;

                string folderName = Path.GetFileName(timeDir);
                if (double.TryParse(folderName, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) &&
                    double.IsFinite(t))
                {
                    numeric.Add((t, candidate));
                }
                else
                {
                    nonNumeric.Add(candidate);
                }
            }

            if (numeric.Count > 0)
            {
                numeric.Sort(static (a, b) =>
                {
                    int cmp = a.Time.CompareTo(b.Time);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Path, b.Path);
                });
                return numeric.Select(static x => x.Path).ToList();
            }

            if (nonNumeric.Count > 0)
            {
                nonNumeric.Sort(StringComparer.Ordinal);
                return nonNumeric;
            }

            string direct = Path.Combine(functionDirectory, fileName);
            return File.Exists(direct) ? new[] { direct } : Array.Empty<string>();
        }

        internal static void MergeTimeSeries<TSample>(
            List<TSample> merged,
            IReadOnlyList<TSample> incoming,
            Func<TSample, float> getTime)
        {
            if (incoming.Count == 0) return;

            float firstNewTime = getTime(incoming[0]);
            if (merged.Count > 0 && firstNewTime <= getTime(merged[^1]))
            {
                int keepCount = merged.Count;
                while (keepCount > 0 && getTime(merged[keepCount - 1]) >= firstNewTime)
                    keepCount--;
                if (keepCount < merged.Count)
                    merged.RemoveRange(keepCount, merged.Count - keepCount);
            }

            foreach (TSample sample in incoming)
            {
                float t = getTime(sample);
                while (merged.Count > 0 && getTime(merged[^1]) >= t)
                    merged.RemoveAt(merged.Count - 1);
                merged.Add(sample);
            }
        }

        internal static int ResolveEffectiveTailCount(int sampleCount, int configuredWindow)
            => ResolveEffectiveTailCount(sampleCount, configuredWindow, windowFraction: 0f);

        internal static int ResolveEffectiveTailCount(int sampleCount, OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return ResolveEffectiveTailCount(sampleCount, options.TrailingWindowIterations, options.TrailingWindowFraction);
        }

        internal static int ResolveEffectiveTailCount(int sampleCount, int configuredWindow, float windowFraction)
        {
            if (sampleCount <= 0) return 0;
            int maxTail = sampleCount <= 8 ? sampleCount : Math.Max(4, sampleCount / 3);
            if (windowFraction > 0f && float.IsFinite(windowFraction))
            {
                float clamped = Math.Clamp(windowFraction, 0.01f, 0.33f);
                int desired = Math.Max(50, (int)MathF.Round(sampleCount * clamped));
                return Math.Min(desired, maxTail);
            }

            int boundedWindow = Math.Max(1, configuredWindow);
            return Math.Min(boundedWindow, maxTail);
        }

        private static PatchPressureVelocitySample TailMeanPressureVelocity(
            IReadOnlyList<PatchPressureVelocitySample> samples,
            OpenFoamOptions options)
        {
            int count = ResolveEffectiveTailCount(samples.Count, options);
            int start = samples.Count - count;
            double pSum = 0.0, uxSum = 0.0, uySum = 0.0, uzSum = 0.0;
            for (int i = start; i < samples.Count; i++)
            {
                pSum += samples[i].KinematicPressure;
                uxSum += samples[i].Velocity.X;
                uySum += samples[i].Velocity.Y;
                uzSum += samples[i].Velocity.Z;
            }
            return new PatchPressureVelocitySample(
                samples[^1].Time,
                (float)(pSum / count),
                new Vector3((float)(uxSum / count), (float)(uySum / count), (float)(uzSum / count)));
        }

        private static double TailMeanFlux(IReadOnlyList<PatchFluxSample> samples, OpenFoamOptions options)
        {
            int count = ResolveEffectiveTailCount(samples.Count, options);
            int start = samples.Count - count;
            double sum = 0.0;
            for (int i = start; i < samples.Count; i++)
                sum += samples[i].Flux;
            return sum / count;
        }

        private static float TailMean(IReadOnlyList<float> values, OpenFoamOptions options)
        {
            int count = ResolveEffectiveTailCount(values.Count, options);
            int start = values.Count - count;
            double sum = 0.0;
            for (int i = start; i < values.Count; i++)
                sum += values[i];
            return (float)(sum / count);
        }

        private static bool TryParseFloat(string token, out float value)
        {
            if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value))
                return true;
            value = float.NaN;
            return false;
        }
    }
}
