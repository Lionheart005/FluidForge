using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluidForge.Solvers.Common;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>Hard gate evaluation result for a CHT run.</summary>
    public sealed record ChtGateVerdict(
        bool Passed,
        bool InterfaceOk,
        bool EnergyBalanceOk,
        bool EnergyBalanceWithinLimit,
        int? OrphanInterfaceFaces,
        float? EnergyBalanceErrorPercent,
        string EnergyBalanceGate,
        IReadOnlyList<string> Problems);

    /// <summary>Result of the CHT solver-log divergence check.</summary>
    public sealed record ChtDivergenceCheck(bool DivergedOrNaN, string? Reason);

    /// <summary>Result of the CHT end-residual check against <see cref="OpenFoamChtOptions.ResidualTarget"/>.</summary>
    /// <param name="WithinTarget">True when every region/field's last initial residual is at or below the target.</param>
    /// <param name="StronglyExceeded">
    /// True when a last initial residual exceeds both <see cref="OpenFoamChtPostProcessor.StrongResidualExceedFactor"/> x target
    /// and <see cref="OpenFoamChtPostProcessor.StrongResidualAbsoluteFloor"/> (clearly not converged).
    /// </param>
    /// <param name="WorstResidual">Largest last initial residual over all regions and fields (NaN when none parsed).</param>
    /// <param name="WorstField"><c>region/field</c> of <paramref name="WorstResidual"/>.</param>
    public sealed record ChtResidualCheck(bool WithinTarget, bool StronglyExceeded, double WorstResidual, string? WorstField);

    /// <summary>
    /// Phase 7C: post-processing and gate evaluation for multi-region <c>chtMultiRegionSimpleFoam</c> cases.
    /// Extracts per-fluid bulk temperatures, heat transfer <c>Q</c>, pressure drop, mass balance and y+, per-solid
    /// min/max temperatures, interface/base heat flux and volumetric heat source, computes the coupled solid–fluid energy
    /// balance error, checks the strict orphan-face gate, and parses per-region residuals from solver logs.
    /// Every time series is averaged over a trailing window (last 20 % of the samples, at least one).
    /// </summary>
    public static class OpenFoamChtPostProcessor
    {
        public const string TotalFluidQKey = "Cht_TotalFluidQ_W";
        public const string TotalInterfaceQKey = "Cht_TotalInterfaceQ_W";
        public const string EnergyBalanceErrorKey = "Cht_EnergyBalanceErrorPct";
        public const string OrphanFacesKey = "Cht_OrphanInterfaceFaces";

        /// <summary>Heat recovery of the cold side: <c>(T_cold,out - T_cold,in) / (T_hot,in - T_cold,in)</c>.</summary>
        public const string HeatRecoveryKey = "Cht_HeatRecovery";

        /// <summary>Heat recovery of the hot side: <c>(T_hot,in - T_hot,out) / (T_hot,in - T_cold,in)</c>.</summary>
        public const string HeatRecoveryHotKey = "Cht_HeatRecovery_Hot";

        /// <summary>Primary hydraulic metric: bottleneck pressure drop <c>max(Δp_region)</c> in Pa (never the sum).</summary>
        public const string PressureDropKey = "PressureDrop";

        /// <summary>Primary mass balance metric: <c>max(MassBalanceError_region)</c> in %.</summary>
        public const string MassBalanceErrorKey = "MassBalanceError";

        /// <summary>Primary y+ metric: <c>max(YPlus_P95_region)</c>.</summary>
        public const string YPlusP95Key = "YPlus_P95";

        /// <summary>Fraction of the samples (from the end) averaged by the trailing window.</summary>
        public const double TrailingWindowFraction = 0.20;

        /// <summary>A residual above this multiple of <see cref="OpenFoamChtOptions.ResidualTarget"/> counts as strongly exceeded ...</summary>
        public const double StrongResidualExceedFactor = 1000.0;

        /// <summary>... but only when it is also above this absolute value (stalled at order 0.1 or worse).</summary>
        public const double StrongResidualAbsoluteFloor = 1e-1;

        /// <summary>O7: upper Reynolds limit of the laminar CHT presets (<c>Thermal:CHTLaminar:*</c>).</summary>
        public const double LaminarReynoldsLimit = 2000.0;

        /// <summary>O7: maximum estimated channel Reynolds number over all fluid regions.</summary>
        public const string MaxReynoldsKey = "Cht_MaxRe_Est";

        /// <summary>O7: 1 when a laminar fluid region exceeds <see cref="LaminarReynoldsLimit"/> (grade → Exploration, design kept).</summary>
        public const string LaminarRegimeExceededKey = FluidForge.Core.ResultGrading.LaminarRegimeExceededMetric;

        /// <summary>O7: 1 when a laminar fluid region has no Re estimate (missing <c>InletVelocityMs</c>/<c>D_h</c>); grade → Exploration.</summary>
        public const string ReynoldsUnknownKey = FluidForge.Core.ResultGrading.ReynoldsUnknownMetric;

        public static string RegionReynoldsKey(string region) => $"Cht_{region}_Re_Est";
        public static string FluidQKey(string region) => $"Cht_{region}_Q_W";
        public static string FluidQSignedKey(string region) => $"Cht_{region}_Q_Signed_W";
        public static string FluidInletBulkTempKey(string region) => $"Cht_{region}_InletBulkTempK";
        public static string FluidOutletBulkTempKey(string region) => $"Cht_{region}_OutletBulkTempK";
        public static string FluidMassFlowKey(string region) => $"Cht_{region}_MassFlowKgS";
        public static string FluidPressureDropKey(string region) => $"Cht_{region}_PressureDrop";
        public static string FluidMassBalanceErrorKey(string region) => $"Cht_{region}_MassBalanceError";
        public static string FluidYPlusP95Key(string region) => $"Cht_{region}_YPlus_P95";
        public static string FluidYPlusMeanKey(string region) => $"Cht_{region}_YPlus_Mean";
        public static string InterfaceQKey(string region) => $"Cht_{region}_InterfaceQ_W";
        public static string SolidMaxTempKey(string region) => $"Cht_{region}_MaxTempK";
        public static string SolidMinTempKey(string region) => $"Cht_{region}_MinTempK";
        public static string SolidBaseQKey(string region) => $"Cht_{region}_BaseQ_W";
        public static string SolidVolumetricQKey(string region) => $"Cht_{region}_VolumetricQ_W";

        private static readonly Regex RegionHeaderRegex = new(
            @"^Solving for (?:fluid|solid) region\s+(\S+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex ResidualLineRegex = new(
            @"Solving for\s+(\S+),\s*Initial residual\s*=\s*([+\-]?(?:\d+(?:\.\d*)?(?:[eE][+\-]?\d+)?|nan|inf))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // "= nan", "= -nan", "= inf" anywhere in a solver line (residuals, continuity errors, min/max reports).
        private static readonly Regex NonFiniteAssignmentRegex = new(
            @"=\s*[+\-]?(?:nan|inf(?:inity)?)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>Normalizes <see cref="OpenFoamChtOptions.CoupledEnergyBalanceGate"/> to <c>Off</c>, <c>Warn</c> or <c>Fail</c>.</summary>
        public static string ResolveEnergyBalanceGate(OpenFoamChtOptions cht)
        {
            string gate = (cht?.CoupledEnergyBalanceGate ?? "Fail").Trim();
            if (gate.Equals("Off", StringComparison.OrdinalIgnoreCase)) return "Off";
            if (gate.Equals("Warn", StringComparison.OrdinalIgnoreCase)) return "Warn";
            return "Fail";
        }

        /// <summary>Number of trailing samples averaged: <c>max(1, ceil(0.2 * n))</c>.</summary>
        public static int ResolveTrailingCount(int sampleCount)
            => sampleCount <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(sampleCount * TrailingWindowFraction));

        /// <summary>Mean of the trailing window of <paramref name="values"/> (null when empty).</summary>
        public static double? TrailingMean(IReadOnlyList<double> values)
        {
            if (values == null || values.Count == 0) return null;
            int count = ResolveTrailingCount(values.Count);
            double sum = 0.0;
            for (int i = values.Count - count; i < values.Count; i++) sum += values[i];
            return sum / count;
        }

        /// <summary>Evaluates CHT function object outputs and interface integrity into <paramref name="metrics"/>.</summary>
        public static void Evaluate(
            string caseDirectory,
            OpenFoamOptions options,
            Dictionary<string, float> metrics,
            ref bool hasNonFinite)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentNullException.ThrowIfNull(options);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            ChtCaseMetadata? meta = OpenFoamChtCaseWriter.ReadMetadata(caseDirectory);
            var regionNames = cht.Regions.Select(r => r.Name).ToList();

            // Interface orphan face check (if polyMesh/boundary files exist).
            if (cht.Regions.Count > 0 && cht.Regions.All(r =>
                    File.Exists(Path.Combine(caseDirectory, "constant", r.Name, "polyMesh", "boundary"))))
            {
                ChtInterfaceAudit audit = OpenFoamChtMesher.VerifyInterfaces(caseDirectory, options, requireAtLeastOneInterface: false);
                SetMetric(metrics, OrphanFacesKey, audit.OrphanFaces, ref hasNonFinite);
            }

            EvaluateReynoldsEstimates(options, metrics, ref hasNonFinite);

            string postDir = Path.Combine(caseDirectory, "postProcessing");
            if (!Directory.Exists(postDir)) return;

            var regionSpecs = cht.Regions.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            var regionMetas = (meta?.Regions ?? new List<ChtRegionMetadata>())
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

            var fluidRegions = regionMetas.Count > 0
                ? regionMetas.Values.Where(r => !r.IsSolid).Select(r => r.Name).ToList()
                : cht.Regions.Where(r => !r.IsSolid).Select(r => r.Name).ToList();

            var solidRegions = regionMetas.Count > 0
                ? regionMetas.Values.Where(r => r.IsSolid).Select(r => r.Name).ToList()
                : cht.Regions.Where(r => r.IsSolid).Select(r => r.Name).ToList();

            var fluidQsAbs = new List<double>();
            var fluidInterfaceQs = new List<double>();
            var solidInterfaceQs = new List<double>();
            var solidExternalQs = new List<double>();
            var perFluidPairs = new List<(double FluidQ, double InterfaceQ)>();
            var solidNetErrors = new List<double>();
            var pressureDrops = new List<double>();
            var massBalanceErrors = new List<double>();
            var yPlusP95s = new List<double>();
            bool allSolidsAdiabatic = true;
            var recoveryStreams = new List<(string Region, double TIn, double TOut, double MassFlow, double Cp)>();

            foreach (string region in fluidRegions)
            {
                double cp = ResolveFluidCp(region, regionMetas, regionSpecs, options);
                double? tIn = ReadTrailingScalar(postDir, region, $"cht_{region}_inletBulkT", "surfaceFieldValue.dat", "(T)", ref hasNonFinite);
                double? tOut = ReadTrailingScalar(postDir, region, $"cht_{region}_outletBulkT", "surfaceFieldValue.dat", "(T)", ref hasNonFinite);
                double? mIn = ReadTrailingScalar(postDir, region, $"cht_{region}_massFlowIn", "surfaceFieldValue.dat", "(phi)", ref hasNonFinite);
                double? mOut = ReadTrailingScalar(postDir, region, $"cht_{region}_massFlowOut", "surfaceFieldValue.dat", "(phi)", ref hasNonFinite);

                double? massFlow = mIn.HasValue ? Math.Abs(mIn.Value) : (mOut.HasValue ? Math.Abs(mOut.Value) : null);

                if (tIn.HasValue) SetMetric(metrics, FluidInletBulkTempKey(region), tIn.Value, ref hasNonFinite);
                if (tOut.HasValue) SetMetric(metrics, FluidOutletBulkTempKey(region), tOut.Value, ref hasNonFinite);
                if (massFlow.HasValue) SetMetric(metrics, FluidMassFlowKey(region), massFlow.Value, ref hasNonFinite);

                double? regionFluidQAbs = null;
                if (tIn.HasValue && tOut.HasValue && massFlow.HasValue)
                {
                    double qSigned = massFlow.Value * cp * (tOut.Value - tIn.Value);
                    double qAbs = Math.Abs(qSigned);
                    SetMetric(metrics, FluidQSignedKey(region), qSigned, ref hasNonFinite);
                    SetMetric(metrics, FluidQKey(region), qAbs, ref hasNonFinite);
                    fluidQsAbs.Add(qAbs);
                    regionFluidQAbs = qAbs;
                    if (double.IsFinite(tIn.Value) && double.IsFinite(tOut.Value) && double.IsFinite(massFlow.Value))
                        recoveryStreams.Add((region, tIn.Value, tOut.Value, massFlow.Value, cp));
                }

                // Hydraulics: area-mean p_rgh at inlet/outlet, mass flux (phi = kg/s) in/out, y+.
                double? pIn = ReadTrailingScalar(postDir, region, OpenFoamChtCaseWriter.PressureInletFunction(region), "surfaceFieldValue.dat", "(p_rgh)", ref hasNonFinite);
                double? pOut = ReadTrailingScalar(postDir, region, OpenFoamChtCaseWriter.PressureOutletFunction(region), "surfaceFieldValue.dat", "(p_rgh)", ref hasNonFinite);
                if (pIn.HasValue && pOut.HasValue)
                {
                    double dp = Math.Abs(pIn.Value - pOut.Value);
                    SetMetric(metrics, FluidPressureDropKey(region), dp, ref hasNonFinite);
                    if (double.IsFinite(dp)) pressureDrops.Add(dp);
                }

                double? flowIn = ReadTrailingScalar(postDir, region, OpenFoamChtCaseWriter.FlowInletFunction(region), "surfaceFieldValue.dat", "(phi)", ref hasNonFinite) ?? mIn;
                double? flowOut = ReadTrailingScalar(postDir, region, OpenFoamChtCaseWriter.FlowOutletFunction(region), "surfaceFieldValue.dat", "(phi)", ref hasNonFinite) ?? mOut;
                if (flowIn.HasValue && flowOut.HasValue)
                {
                    double scale = Math.Max(Math.Abs(flowIn.Value), Math.Abs(flowOut.Value));
                    if (scale > 1e-30)
                    {
                        double mbe = Math.Abs(flowIn.Value + flowOut.Value) / scale * 100.0;
                        SetMetric(metrics, FluidMassBalanceErrorKey(region), mbe, ref hasNonFinite);
                        if (double.IsFinite(mbe)) massBalanceErrors.Add(mbe);
                    }
                }

                (double? ypMean, double? ypP95) = ReadTrailingYPlus(postDir, region, OpenFoamChtCaseWriter.YPlusFunction(region), ref hasNonFinite);
                if (ypMean.HasValue) SetMetric(metrics, FluidYPlusMeanKey(region), ypMean.Value, ref hasNonFinite);
                if (ypP95.HasValue)
                {
                    SetMetric(metrics, FluidYPlusP95Key(region), ypP95.Value, ref hasNonFinite);
                    yPlusP95s.Add(ypP95.Value);
                }

                Dictionary<string, double>? whf = ReadTrailingWallHeatFlux(postDir, region, $"cht_{region}_wallHeatFlux", ref hasNonFinite);
                if (whf != null && whf.Count > 0)
                {
                    double sumIf = 0.0;
                    var coupledSet = regionMetas.TryGetValue(region, out var rm) && rm.CoupledPatches.Count > 0
                        ? new HashSet<string>(rm.CoupledPatches, StringComparer.OrdinalIgnoreCase)
                        : null;
                    foreach (var kvp in whf)
                    {
                        if (coupledSet == null || coupledSet.Contains(kvp.Key))
                            sumIf += kvp.Value;
                    }
                    double qIfAbs = Math.Abs(sumIf);
                    SetMetric(metrics, InterfaceQKey(region), qIfAbs, ref hasNonFinite);
                    fluidInterfaceQs.Add(qIfAbs);
                    if (regionFluidQAbs.HasValue)
                        perFluidPairs.Add((regionFluidQAbs.Value, qIfAbs));
                }
            }

            EvaluateHeatRecovery(recoveryStreams, metrics, ref hasNonFinite);

            foreach (string region in solidRegions)
            {
                double? tMax = ReadTrailingScalar(postDir, region, $"cht_{region}_tempMax", "volFieldValue.dat", "(T)", ref hasNonFinite);
                double? tMin = ReadTrailingScalar(postDir, region, $"cht_{region}_tempMin", "volFieldValue.dat", "(T)", ref hasNonFinite);
                if (tMax.HasValue) SetMetric(metrics, SolidMaxTempKey(region), tMax.Value, ref hasNonFinite);
                if (tMin.HasValue) SetMetric(metrics, SolidMinTempKey(region), tMin.Value, ref hasNonFinite);

                // Volumetric heat source Q_vol = q''' * V (W, positive = generated inside the solid).
                regionMetas.TryGetValue(region, out ChtRegionMetadata? solidMeta);
                double qVolDensity = solidMeta != null && solidMeta.VolumetricHeatSourceWm3 != 0.0
                    ? solidMeta.VolumetricHeatSourceWm3
                    : (regionSpecs.TryGetValue(region, out ChtRegionSpec? spec) && float.IsFinite(spec.VolumetricHeatSourceWm3) ? spec.VolumetricHeatSourceWm3 : 0.0);
                double solidVolume = solidMeta?.VolumeM3 ?? 0.0;
                bool hasHeatSource = Math.Abs(qVolDensity) > 0.0;
                bool qVolKnown = !hasHeatSource || (solidVolume > 0.0 && double.IsFinite(solidVolume));
                double qVol = hasHeatSource && qVolKnown ? qVolDensity * solidVolume : 0.0;
                if (hasHeatSource && qVolKnown)
                    SetMetric(metrics, SolidVolumetricQKey(region), qVol, ref hasNonFinite);

                Dictionary<string, double>? whf = ReadTrailingWallHeatFlux(postDir, region, $"cht_{region}_wallHeatFlux", ref hasNonFinite);
                double sumBase = 0.0;
                if (whf != null && whf.Count > 0)
                {
                    var coupledSet = solidMeta != null
                        ? new HashSet<string>(solidMeta.CoupledPatches, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var baseSet = solidMeta != null
                        ? new HashSet<string>(solidMeta.BasePatches, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    double sumSignedCoupled = 0.0;
                    double sumAbsCoupled = 0.0;
                    bool hasCoupled = false;
                    bool hasBase = false;
                    foreach (var kvp in whf)
                    {
                        if (coupledSet.Contains(kvp.Key) || OpenFoamChtMesher.IsSplitInterfaceName(region, kvp.Key, regionNames))
                        {
                            sumSignedCoupled += kvp.Value;
                            sumAbsCoupled += Math.Abs(kvp.Value);
                            hasCoupled = true;
                        }
                        else if (baseSet.Contains(kvp.Key) || baseSet.Count == 0)
                        {
                            sumBase += kvp.Value;
                            hasBase = true;
                        }
                    }

                    if (hasCoupled)
                    {
                        // Use magnitude sum for pair comparison against fluid |Q_if| (2-fluid counterflow has +Q and -Q cancelling in signed sum).
                        SetMetric(metrics, InterfaceQKey(region), sumAbsCoupled, ref hasNonFinite);
                        solidInterfaceQs.Add(sumAbsCoupled);
                        // Solid net conservation: sumSignedCoupled + sumBase + Q_vol ≈ 0 (only when Q_vol is known).
                        if (qVolKnown)
                        {
                            double netScale = Math.Max(Math.Max(0.5 * sumAbsCoupled, Math.Abs(sumBase)), Math.Max(Math.Abs(qVol), 1e-12));
                            if (sumAbsCoupled > 1e-12 || Math.Abs(sumBase) > 1e-12 || Math.Abs(qVol) > 1e-12)
                                solidNetErrors.Add(Math.Abs(sumSignedCoupled + sumBase + qVol) / netScale * 100.0);
                        }
                    }
                    if (hasBase)
                        SetMetric(metrics, SolidBaseQKey(region), Math.Abs(sumBase), ref hasNonFinite);
                }

                double external = sumBase + qVol;
                if (Math.Abs(sumBase) > 1e-6 || Math.Abs(qVol) > 1e-6 || !qVolKnown)
                    allSolidsAdiabatic = false;
                if (Math.Abs(external) > 1e-12 && qVolKnown)
                    solidExternalQs.Add(Math.Abs(external));
            }

            // Aggregate coupled heat transfer and compute worst-case balance error (%).
            double? totalFluidQ = fluidQsAbs.Count > 0
                ? (fluidQsAbs.Count == 1 ? fluidQsAbs[0] : fluidQsAbs.Sum() / 2.0)
                : null;
            double? totalFluidInterfaceQ = fluidInterfaceQs.Count > 0 ? fluidInterfaceQs.Sum() : null;
            double? totalSolidInterfaceQ = solidInterfaceQs.Count > 0 ? solidInterfaceQs.Sum() : null;
            double? totalSolidExternalQ = solidExternalQs.Count > 0 ? solidExternalQs.Sum() : null;

            if (totalFluidQ.HasValue) SetMetric(metrics, TotalFluidQKey, totalFluidQ.Value, ref hasNonFinite);
            double? reportedInterfaceQ = totalFluidInterfaceQ ?? totalSolidInterfaceQ;
            if (reportedInterfaceQ.HasValue) SetMetric(metrics, TotalInterfaceQKey, reportedInterfaceQ.Value, ref hasNonFinite);

            // Primary hydraulic metrics: bottleneck (max) over all fluid regions, never the sum.
            if (pressureDrops.Count > 0) SetMetric(metrics, PressureDropKey, pressureDrops.Max(), ref hasNonFinite);
            if (massBalanceErrors.Count > 0) SetMetric(metrics, MassBalanceErrorKey, massBalanceErrors.Max(), ref hasNonFinite);
            if (yPlusP95s.Count > 0) SetMetric(metrics, YPlusP95Key, yPlusP95s.Max(), ref hasNonFinite);

            var errors = new List<double>();
            static double RelErrPct(double a, double b)
            {
                double denom = Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), 1e-12);
                return Math.Abs(a - b) / denom * 100.0;
            }

            // 1. Coupled fluid interface vs solid interface flux (|sum| on both sides)
            if (totalFluidInterfaceQ.HasValue && totalSolidInterfaceQ.HasValue)
            {
                errors.Add(RelErrPct(totalFluidInterfaceQ.Value, totalSolidInterfaceQ.Value));
            }
            // 2. Per-fluid enthalpy change vs fluid interface flux
            foreach ((double qFluid, double qIf) in perFluidPairs)
            {
                errors.Add(RelErrPct(qFluid, qIf));
            }
            // 2b. Per-solid net conservation (sum signed coupled + base + Q_vol ≈ 0)
            errors.AddRange(solidNetErrors);
            // 3. Solid external heat input (base + Q_vol) vs fluid enthalpy change (single fluid)
            if (fluidQsAbs.Count == 1 && totalSolidExternalQ.HasValue && totalSolidExternalQ.Value > 0)
            {
                errors.Add(RelErrPct(fluidQsAbs[0], totalSolidExternalQ.Value));
            }
            // 4. Two-fluid heat exchanger: hot side enthalpy drop vs cold side enthalpy rise — only valid when the
            //    solid exchanges no heat with the outside (adiabatic: no base flux and no volumetric source).
            if (fluidQsAbs.Count == 2 && allSolidsAdiabatic)
            {
                errors.Add(RelErrPct(fluidQsAbs[0], fluidQsAbs[1]));
            }
            // 5. Fallback: solid external input vs solid interface
            if (errors.Count == 0 && totalSolidExternalQ.HasValue && totalSolidInterfaceQ.HasValue && totalSolidExternalQ.Value > 0)
            {
                errors.Add(RelErrPct(totalSolidExternalQ.Value, totalSolidInterfaceQ.Value));
            }

            if (errors.Count > 0)
            {
                double maxErr = errors.Max();
                // Guard: if all heat transfers are effectively 0, report 0% only when consistent; otherwise NaN guard avoids fake pass.
                if (double.IsFinite(maxErr))
                    SetMetric(metrics, EnergyBalanceErrorKey, maxErr, ref hasNonFinite);
                else
                    hasNonFinite = true;
            }
        }

        /// <summary>
        /// Heat recovery from fluid-region bulk temperatures. Regions are split by inlet temperature at the midpoint into a
        /// cold and a warm side (independent of region names and flow arrangement); each side is heat-capacity-rate
        /// (m·cp) weighted. Requires at least two streams and distinct inlet temperatures.
        /// </summary>
        private static void EvaluateHeatRecovery(
            IReadOnlyList<(string Region, double TIn, double TOut, double MassFlow, double Cp)> streams,
            Dictionary<string, float> metrics,
            ref bool hasNonFinite)
        {
            if (streams.Count < 2) return;
            double minTIn = streams.Min(s => s.TIn);
            double maxTIn = streams.Max(s => s.TIn);
            if (maxTIn - minTIn <= 1e-6) return;

            double tMid = 0.5 * (minTIn + maxTIn);
            if (!TryWeightedMean(streams.Where(s => s.TIn < tMid), out double tColdIn, out double tColdOut)) return;
            if (!TryWeightedMean(streams.Where(s => s.TIn >= tMid), out double tHotIn, out double tHotOut)) return;

            double denom = tHotIn - tColdIn;
            if (denom <= 1e-6) return;

            SetMetric(metrics, HeatRecoveryKey, (tColdOut - tColdIn) / denom, ref hasNonFinite);
            SetMetric(metrics, HeatRecoveryHotKey, (tHotIn - tHotOut) / denom, ref hasNonFinite);
        }

        private static bool TryWeightedMean(
            IEnumerable<(string Region, double TIn, double TOut, double MassFlow, double Cp)> side,
            out double tIn,
            out double tOut)
        {
            double sumC = 0.0, sumIn = 0.0, sumOut = 0.0;
            foreach (var s in side)
            {
                double c = s.MassFlow * s.Cp;
                sumC += c;
                sumIn += c * s.TIn;
                sumOut += c * s.TOut;
            }
            if (sumC > 1e-30)
            {
                tIn = sumIn / sumC;
                tOut = sumOut / sumC;
                return true;
            }
            tIn = tOut = double.NaN;
            return false;
        }

        /// <summary>Evaluates the hard CHT interface and coupled energy-balance gates.</summary>
        public static ChtGateVerdict EvaluateGates(
            OpenFoamOptions options,
            IReadOnlyDictionary<string, float> metrics,
            int? orphanFacesOverride = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(metrics);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            var problems = new List<string>();

            // Orphan face gate
            int? orphanFaces = orphanFacesOverride;
            if (!orphanFaces.HasValue && metrics.TryGetValue(OrphanFacesKey, out float ofVal) && float.IsFinite(ofVal))
                orphanFaces = (int)Math.Round(ofVal);

            int maxOrphans = Math.Max(0, cht.MaxInterfaceOrphanFaces);
            bool interfaceOk = true;
            if (orphanFaces.HasValue && orphanFaces.Value > maxOrphans)
            {
                interfaceOk = false;
                problems.Add($"Orphan interface faces {orphanFaces.Value} exceeds MaxInterfaceOrphanFaces ({maxOrphans}).");
            }

            // Coupled energy balance gate
            string gate = ResolveEnergyBalanceGate(cht);
            float maxErr = cht.MaxCoupledEnergyBalanceErrorPercent > 0f ? cht.MaxCoupledEnergyBalanceErrorPercent : 2.0f;
            float? errPct = null;
            bool withinLimit = false;

            if (metrics.TryGetValue(EnergyBalanceErrorKey, out float eb))
            {
                errPct = eb;
                if (!float.IsFinite(eb))
                {
                    problems.Add("Coupled energy balance error is non-finite.");
                    withinLimit = false;
                }
                else
                {
                    withinLimit = eb <= maxErr;
                    if (!withinLimit)
                        problems.Add($"Coupled energy balance error {eb:0.00}% exceeds MaxCoupledEnergyBalanceErrorPercent ({maxErr:0.00}%).");
                }
            }
            else
            {
                problems.Add("Coupled energy balance error metric is missing.");
                withinLimit = false;
            }

            // Guard against non-positive / zero heat transfer when Q is expected in strict gate mode
            if (metrics.TryGetValue(TotalFluidQKey, out float totalQ) && (!float.IsFinite(totalQ) || totalQ < 0f))
            {
                withinLimit = false;
                problems.Add($"Total fluid heat transfer Q = {totalQ} W is invalid.");
            }

            bool energyOk = gate != "Fail" || withinLimit;
            bool passed = interfaceOk && energyOk;

            return new ChtGateVerdict(passed, interfaceOk, energyOk, withinLimit, orphanFaces, errPct, gate, problems);
        }

        /// <summary>
        /// Scans a <c>chtMultiRegionSimpleFoam</c> log for divergence: <c>FOAM FATAL ERROR</c>, floating point exceptions
        /// (the startup banner lines <c>trapFpe:</c> / <c>sigFpe :</c> are ignored) and non-finite values (<c>= nan</c>,
        /// <c>= inf</c>).
        /// </summary>
        public static ChtDivergenceCheck DetectDivergence(string? logText)
        {
            if (string.IsNullOrEmpty(logText)) return new ChtDivergenceCheck(false, null);

            foreach (string rawLine in logText.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("trapFpe", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("sigFpe", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("setNaN", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (line.Contains("FOAM FATAL", StringComparison.OrdinalIgnoreCase))
                    return new ChtDivergenceCheck(true, $"Solver log reports '{line}'.");
                if (line.Contains("Floating point exception", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("SIGFPE", StringComparison.OrdinalIgnoreCase))
                    return new ChtDivergenceCheck(true, $"Solver log reports a floating point exception ('{line}').");
                if (NonFiniteAssignmentRegex.IsMatch(line))
                    return new ChtDivergenceCheck(true, $"Solver log contains a non-finite value ('{line}').");
            }

            return new ChtDivergenceCheck(false, null);
        }

        /// <summary>
        /// Compares the last initial residual of every region/field with <paramref name="residualTarget"/>.
        /// </summary>
        public static ChtResidualCheck EvaluateResiduals(
            IReadOnlyDictionary<string, Dictionary<string, List<double>>> perRegionResiduals,
            double residualTarget)
        {
            double target = residualTarget > 0 && double.IsFinite(residualTarget) ? residualTarget : 1e-5;
            double worst = double.NaN;
            string? worstField = null;
            foreach (var region in perRegionResiduals)
            {
                foreach (var field in region.Value)
                {
                    if (field.Value.Count == 0) continue;
                    double last = field.Value[^1];
                    if (!double.IsFinite(last)) last = double.PositiveInfinity;
                    if (double.IsNaN(worst) || last > worst)
                    {
                        worst = last;
                        worstField = $"{region.Key}/{field.Key}";
                    }
                }
            }

            if (double.IsNaN(worst))
                return new ChtResidualCheck(true, false, double.NaN, null);

            bool within = worst <= target;
            bool strong = worst > StrongResidualExceedFactor * target && worst > StrongResidualAbsoluteFloor;
            return new ChtResidualCheck(within, strong, worst, worstField);
        }

        /// <summary>
        /// Parses per-region initial residuals from <c>chtMultiRegionSimpleFoam</c> solver log text.
        /// Returns <c>region -> field -> list of initial residuals</c> (non-finite residuals are kept as NaN/Inf).
        /// </summary>
        public static Dictionary<string, Dictionary<string, List<double>>> ParseMultiRegionResiduals(string logText)
        {
            var result = new Dictionary<string, Dictionary<string, List<double>>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(logText)) return result;

            string? currentRegion = null;
            using var reader = new StringReader(logText);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                Match rm = RegionHeaderRegex.Match(trimmed);
                if (rm.Success)
                {
                    currentRegion = rm.Groups[1].Value;
                    if (!result.ContainsKey(currentRegion))
                        result[currentRegion] = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }

                if (trimmed.StartsWith("Time =", StringComparison.Ordinal))
                {
                    currentRegion = null;
                    continue;
                }

                if (currentRegion == null) continue;

                Match fm = ResidualLineRegex.Match(trimmed);
                if (fm.Success && TryParseResidual(fm.Groups[2].Value, out double val))
                {
                    var fieldMap = result[currentRegion];
                    string field = fm.Groups[1].Value;
                    if (!fieldMap.TryGetValue(field, out List<double>? list))
                    {
                        list = new List<double>();
                        fieldMap[field] = list;
                    }
                    list.Add(val);
                }
            }

            return result;
        }

        private static bool TryParseResidual(string text, out double value)
        {
            string t = text.Trim();
            if (t.EndsWith("nan", StringComparison.OrdinalIgnoreCase)) { value = double.NaN; return true; }
            if (t.EndsWith("inf", StringComparison.OrdinalIgnoreCase)) { value = double.PositiveInfinity; return true; }
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// O7: channel Reynolds estimate <c>Re = rho * U_in * D_h / mu</c> of a fluid region, or null when it cannot be
        /// computed honestly (solid region, no <see cref="ChtRegionSpec.InletVelocityMs"/> &gt; 0, no explicitly configured
        /// <c>D_h</c> — the <see cref="OpenFoamChtCaseWriter.DefaultHydraulicDiameterM"/> fallback is not used —, or
        /// unresolvable fluid properties). Nothing is guessed from the mass flow.
        /// </summary>
        public static double? EstimateRegionReynolds(ChtRegionSpec region, OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(region);
            ArgumentNullException.ThrowIfNull(options);
            if (region.IsSolid) return null;
            double u;
            if (region.InletVelocityMs > 0f)
                u = region.InletVelocityMs;
            else if (region.VolumetricFlowRate > 0f && region.ReynoldsReferenceAreaM2 > 0f)
                u = (double)region.VolumetricFlowRate / region.ReynoldsReferenceAreaM2;
            else
                return null;
            if (!(u > 0.0) || !double.IsFinite(u)) return null;

            double dh = region.HydraulicDiameterM > 0f && float.IsFinite(region.HydraulicDiameterM)
                ? region.HydraulicDiameterM
                : (options.HydraulicDiameter > 0f && float.IsFinite(options.HydraulicDiameter) ? options.HydraulicDiameter : 0.0);
            if (!(dh > 0.0)) return null;

            FluidThermalProperties fluid;
            try { fluid = OpenFoamChtCaseWriter.ResolveFluidMaterial(region, options); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException) { return null; }

            double rho = fluid.DensityKgM3, mu = fluid.DynamicViscosityPaS;
            if (!(rho > 0.0) || !(mu > 0.0) || !double.IsFinite(rho) || !double.IsFinite(mu)) return null;
            double re = rho * u * dh / mu;
            return double.IsFinite(re) ? re : null;
        }

        /// <summary>
        /// Writes <c>Cht_{region}_Re_Est</c>, <see cref="MaxReynoldsKey"/> and, when exceeded, <see cref="LaminarRegimeExceededKey"/>.
        /// A laminar fluid region whose Re cannot be estimated (no <c>InletVelocityMs</c> or <c>D_h</c>) sets
        /// <see cref="ReynoldsUnknownKey"/> = 1. Without fluid regions, a global <c>laminar</c> model counts as unverified too.
        /// </summary>
        public static void EvaluateReynoldsEstimates(OpenFoamOptions options, Dictionary<string, float> metrics, ref bool hasNonFinite)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(metrics);
            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            double? maxRe = null;
            bool unknownLaminar = false;
            var fluids = cht.Regions.Where(r => r != null && !r.IsSolid).ToList();
            foreach (ChtRegionSpec region in fluids)
            {
                double? re = EstimateRegionReynolds(region, options);
                if (!re.HasValue)
                {
                    if (IsLaminarModel(OpenFoamChtCaseWriter.ResolveTurbulenceModel(region, options))) unknownLaminar = true;
                    continue;
                }
                SetMetric(metrics, RegionReynoldsKey(region.Name), re.Value, ref hasNonFinite);
                maxRe = maxRe.HasValue ? Math.Max(maxRe.Value, re.Value) : re.Value;
            }
            if (fluids.Count == 0 && IsLaminarModel(options.TurbulenceModel)) unknownLaminar = true;

            if (unknownLaminar)
            {
                SetMetric(metrics, ReynoldsUnknownKey, 1.0, ref hasNonFinite);
                Console.WriteLine(
                    $"{FluidForge.Core.OutputConventions.WarningTag} CHT laminar regime unverified because InletVelocityMs or HydraulicDiameter is not configured; "
                    + "the result is graded Exploration.");
            }
            if (!maxRe.HasValue) return;
            SetMetric(metrics, MaxReynoldsKey, maxRe.Value, ref hasNonFinite);

            if (IsLaminarRegimeExceeded(options, metrics))
            {
                metrics[LaminarRegimeExceededKey] = 1f;
                Console.WriteLine(
                    $"{FluidForge.Core.OutputConventions.WarningTag} CHT laminar regime exceeded: {MaxReynoldsKey} = {maxRe.Value:F0} > {LaminarReynoldsLimit:F0} "
                    + "with TurbulenceModel 'laminar'. The design is kept, but the result is graded Exploration (use Thermal:CHT:* for turbulent flow).");
            }
        }

        private static bool IsLaminarModel(string? model)
            => string.Equals(model?.Trim(), "laminar", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// O7: true when a fluid region that runs <c>laminar</c> has an estimated Reynolds number above
        /// <see cref="LaminarReynoldsLimit"/>. Uses the per-region <c>Cht_{region}_Re_Est</c> metrics with the region's resolved
        /// turbulence model; without per-region estimates it falls back to <see cref="MaxReynoldsKey"/> and the global
        /// <see cref="OpenFoamOptions.TurbulenceModel"/>. Never rejects a design — it only downgrades the grade to Exploration:
        /// <c>ResultGrading.ForResult</c> downgrades both <see cref="LaminarRegimeExceededKey"/> = 1 and
        /// <see cref="ReynoldsUnknownKey"/> = 1 (laminar run whose Re could not be estimated) to <c>Exploration</c>.
        /// </summary>
        public static bool IsLaminarRegimeExceeded(OpenFoamOptions options, IReadOnlyDictionary<string, float> metrics)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(metrics);

            bool anyRegionEstimate = false;
            foreach (ChtRegionSpec region in (options.Cht?.Regions ?? new List<ChtRegionSpec>()).Where(r => r != null && !r.IsSolid))
            {
                if (!metrics.TryGetValue(RegionReynoldsKey(region.Name), out float re) || !float.IsFinite(re)) continue;
                anyRegionEstimate = true;
                if (IsLaminarModel(OpenFoamChtCaseWriter.ResolveTurbulenceModel(region, options)) && re > LaminarReynoldsLimit)
                    return true;
            }
            if (anyRegionEstimate) return false;

            return IsLaminarModel(options.TurbulenceModel)
                   && metrics.TryGetValue(MaxReynoldsKey, out float maxRe)
                   && float.IsFinite(maxRe)
                   && maxRe > LaminarReynoldsLimit;
        }

        private static double ResolveFluidCp(
            string regionName,
            IReadOnlyDictionary<string, ChtRegionMetadata> regionMetas,
            IReadOnlyDictionary<string, ChtRegionSpec> regionSpecs,
            OpenFoamOptions options)
        {
            if (regionMetas.TryGetValue(regionName, out ChtRegionMetadata? rm) && rm.SpecificHeatJkgK > 0)
                return rm.SpecificHeatJkgK;
            if (regionSpecs.TryGetValue(regionName, out ChtRegionSpec? rs))
                return OpenFoamChtCaseWriter.ResolveFluidMaterial(rs, options).SpecificHeatJkgK;
            return ThermalMaterials.Water20C.SpecificHeatJkgK;
        }

        private static IReadOnlyList<string> FindFunctionDatFiles(string postDir, string region, string funcName, string fileName)
        {
            // OpenFOAM v2506 writes region function objects under postProcessing/<region>/<funcName>/<time>/<file>
            // (and occasionally postProcessing/<funcName>/<time>/<file> if region is default).
            var candidates = new[]
            {
                Path.Combine(postDir, region, funcName),
                Path.Combine(postDir, funcName)
            };

            foreach (string dir in candidates)
            {
                if (!Directory.Exists(dir)) continue;
                var files = OpenFoamPostProcessor.FindAllDatFilesChronological(dir, fileName);
                if (files.Count > 0) return files;
            }
            return Array.Empty<string>();
        }

        /// <summary>
        /// Reads a scalar time series from a function-object <c>.dat</c> file. The value column is the one whose
        /// <c># Time ...</c> header contains <paramref name="preferHeaderContains"/>; otherwise the last column.
        /// Rows are ordered by time, later restart files override earlier rows at equal or later times.
        /// </summary>
        private static List<double> ReadScalarSeries(
            string postDir, string region, string funcName, string fileName, string? preferHeaderContains, ref bool hasNonFinite)
        {
            IReadOnlyList<string> files = FindFunctionDatFiles(postDir, region, funcName, fileName);
            var byTime = new SortedDictionary<double, double>();
            foreach (string file in files)
            {
                int column = -1;
                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line[0] == '#')
                    {
                        string[] header = line.TrimStart('#').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (header.Length > 1 && header[0].Equals("Time", StringComparison.OrdinalIgnoreCase) && preferHeaderContains != null)
                        {
                            column = Array.FindIndex(header, h => h.Contains(preferHeaderContains, StringComparison.OrdinalIgnoreCase));
                        }
                        continue;
                    }

                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double time)) continue;
                    int col = column > 0 && column < parts.Length ? column : parts.Length - 1;
                    if (!TryParseResidual(parts[col], out double v)) continue;
                    if (!double.IsFinite(v))
                    {
                        hasNonFinite = true;
                        continue;
                    }
                    byTime[time] = v;
                }
            }
            return byTime.Values.ToList();
        }

        private static double? ReadTrailingScalar(
            string postDir, string region, string funcName, string fileName, string? preferHeaderContains, ref bool hasNonFinite)
            => TrailingMean(ReadScalarSeries(postDir, region, funcName, fileName, preferHeaderContains, ref hasNonFinite));

        /// <summary>Trailing-window mean of the per-patch <c>integral</c> column of <c>wallHeatFlux.dat</c> (W).</summary>
        private static Dictionary<string, double>? ReadTrailingWallHeatFlux(
            string postDir, string region, string funcName, ref bool hasNonFinite)
        {
            IReadOnlyList<string> files = FindFunctionDatFiles(postDir, region, funcName, "wallHeatFlux.dat");
            if (files.Count == 0) return null;

            var series = new Dictionary<string, SortedDictionary<double, double>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    // OpenFOAM wallHeatFlux.dat format: Time patch min max integral
                    if (parts.Length < 5) continue;
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double time)) continue;
                    string patch = parts[1];
                    if (!TryParseResidual(parts[4], out double integral)) continue;
                    if (!double.IsFinite(integral))
                    {
                        hasNonFinite = true;
                        continue;
                    }
                    if (!series.TryGetValue(patch, out var s))
                        series[patch] = s = new SortedDictionary<double, double>();
                    s[time] = integral;
                }
            }

            if (series.Count == 0) return null;
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in series)
            {
                double? mean = TrailingMean(kvp.Value.Values.ToList());
                if (mean.HasValue) result[kvp.Key] = mean.Value;
            }
            return result;
        }

        /// <summary>
        /// Trailing-window y+ of a fluid region from <c>yPlus.dat</c> (<c>Time patch min max average</c>): per sample time the
        /// mean of the patch averages and the max of the patch maxima; P95 is the conservative estimate
        /// <c>min(max, mean + 0.65 (max - mean))</c> used by the single-region post-processor.
        /// </summary>
        private static (double? Mean, double? P95) ReadTrailingYPlus(string postDir, string region, string funcName, ref bool hasNonFinite)
        {
            IReadOnlyList<string> files = FindFunctionDatFiles(postDir, region, funcName, "yPlus.dat");
            if (files.Count == 0) return (null, null);

            var perTime = new SortedDictionary<double, (List<double> Avgs, List<double> Maxes)>();
            foreach (string file in files)
            {
                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5) continue;
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double time)) continue;
                    if (!TryParseResidual(parts[3], out double max) || !TryParseResidual(parts[4], out double avg)) continue;
                    if (!double.IsFinite(max) || !double.IsFinite(avg))
                    {
                        hasNonFinite = true;
                        continue;
                    }
                    if (!perTime.TryGetValue(time, out var bucket))
                        perTime[time] = bucket = (new List<double>(), new List<double>());
                    bucket.Avgs.Add(avg);
                    bucket.Maxes.Add(max);
                }
            }

            if (perTime.Count == 0) return (null, null);
            var means = perTime.Values.Select(b => b.Avgs.Average()).ToList();
            var maxes = perTime.Values.Select(b => b.Maxes.Max()).ToList();
            double? mean = TrailingMean(means);
            double? maxTail = TrailingMean(maxes);
            if (!mean.HasValue || !maxTail.HasValue) return (mean, null);
            double p95 = Math.Min(maxTail.Value, mean.Value + 0.65 * Math.Max(0.0, maxTail.Value - mean.Value));
            return (mean, p95);
        }

        private static void SetMetric(Dictionary<string, float> metrics, string key, double value, ref bool hasNonFinite)
        {
            if (!double.IsFinite(value))
            {
                hasNonFinite = true;
                return;
            }
            metrics[key] = (float)value;
        }
    }
}
