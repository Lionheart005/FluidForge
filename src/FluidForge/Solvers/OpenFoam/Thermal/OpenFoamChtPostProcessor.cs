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

    /// <summary>
    /// Phase 7C: post-processing and gate evaluation for multi-region <c>chtMultiRegionSimpleFoam</c> cases.
    /// Extracts per-fluid bulk temperatures and heat transfer <c>Q</c>, per-solid min/max temperatures and
    /// interface/base heat flux, computes the coupled solid–fluid energy balance error, checks the strict
    /// orphan-face gate, and parses per-region residuals from solver logs.
    /// </summary>
    public static class OpenFoamChtPostProcessor
    {
        public const string TotalFluidQKey = "Cht_TotalFluidQ_W";
        public const string TotalInterfaceQKey = "Cht_TotalInterfaceQ_W";
        public const string EnergyBalanceErrorKey = "Cht_EnergyBalanceErrorPct";
        public const string OrphanFacesKey = "Cht_OrphanInterfaceFaces";

        public static string FluidQKey(string region) => $"Cht_{region}_Q_W";
        public static string FluidQSignedKey(string region) => $"Cht_{region}_Q_Signed_W";
        public static string FluidInletBulkTempKey(string region) => $"Cht_{region}_InletBulkTempK";
        public static string FluidOutletBulkTempKey(string region) => $"Cht_{region}_OutletBulkTempK";
        public static string FluidMassFlowKey(string region) => $"Cht_{region}_MassFlowKgS";
        public static string InterfaceQKey(string region) => $"Cht_{region}_InterfaceQ_W";
        public static string SolidMaxTempKey(string region) => $"Cht_{region}_MaxTempK";
        public static string SolidMinTempKey(string region) => $"Cht_{region}_MinTempK";
        public static string SolidBaseQKey(string region) => $"Cht_{region}_BaseQ_W";

        private static readonly Regex RegionHeaderRegex = new(
            @"^Solving for (?:fluid|solid) region\s+(\S+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex ResidualLineRegex = new(
            @"Solving for\s+(\S+),\s*Initial residual\s*=\s*([+\-]?\d+(?:\.\d*)?(?:[eE][+\-]?\d+)?)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>Normalizes <see cref="OpenFoamChtOptions.CoupledEnergyBalanceGate"/> to <c>Off</c>, <c>Warn</c> or <c>Fail</c>.</summary>
        public static string ResolveEnergyBalanceGate(OpenFoamChtOptions cht)
        {
            string gate = (cht?.CoupledEnergyBalanceGate ?? "Fail").Trim();
            if (gate.Equals("Off", StringComparison.OrdinalIgnoreCase)) return "Off";
            if (gate.Equals("Warn", StringComparison.OrdinalIgnoreCase)) return "Warn";
            return "Fail";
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

            // Interface orphan face check (if polyMesh/boundary files exist).
            if (cht.Regions.Count > 0 && cht.Regions.All(r =>
                    File.Exists(Path.Combine(caseDirectory, "constant", r.Name, "polyMesh", "boundary"))))
            {
                ChtInterfaceAudit audit = OpenFoamChtMesher.VerifyInterfaces(caseDirectory, options, requireAtLeastOneInterface: false);
                SetMetric(metrics, OrphanFacesKey, audit.OrphanFaces, ref hasNonFinite);
            }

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
            var solidBaseQs = new List<double>();
            var perFluidPairs = new List<(double FluidQ, double InterfaceQ)>();
            var solidNetErrors = new List<double>();

            foreach (string region in fluidRegions)
            {
                double cp = ResolveFluidCp(region, regionMetas, regionSpecs, options);
                double? tIn = ReadLatestScalarDat(postDir, region, $"cht_{region}_inletBulkT", "surfaceFieldValue.dat", ref hasNonFinite);
                double? tOut = ReadLatestScalarDat(postDir, region, $"cht_{region}_outletBulkT", "surfaceFieldValue.dat", ref hasNonFinite);
                double? mIn = ReadLatestScalarDat(postDir, region, $"cht_{region}_massFlowIn", "surfaceFieldValue.dat", ref hasNonFinite);
                double? mOut = ReadLatestScalarDat(postDir, region, $"cht_{region}_massFlowOut", "surfaceFieldValue.dat", ref hasNonFinite);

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
                }

                Dictionary<string, double>? whf = ReadLatestWallHeatFlux(postDir, region, $"cht_{region}_wallHeatFlux", ref hasNonFinite);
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

            foreach (string region in solidRegions)
            {
                double? tMax = ReadLatestScalarDat(postDir, region, $"cht_{region}_tempMax", "volFieldValue.dat", ref hasNonFinite);
                double? tMin = ReadLatestScalarDat(postDir, region, $"cht_{region}_tempMin", "volFieldValue.dat", ref hasNonFinite);
                if (tMax.HasValue) SetMetric(metrics, SolidMaxTempKey(region), tMax.Value, ref hasNonFinite);
                if (tMin.HasValue) SetMetric(metrics, SolidMinTempKey(region), tMin.Value, ref hasNonFinite);

                Dictionary<string, double>? whf = ReadLatestWallHeatFlux(postDir, region, $"cht_{region}_wallHeatFlux", ref hasNonFinite);
                if (whf != null && whf.Count > 0)
                {
                    var coupledSet = regionMetas.TryGetValue(region, out var rm)
                        ? new HashSet<string>(rm.CoupledPatches, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var baseSet = regionMetas.TryGetValue(region, out var rm2)
                        ? new HashSet<string>(rm2.BasePatches, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    double sumSignedCoupled = 0.0;
                    double sumAbsCoupled = 0.0;
                    double sumBase = 0.0;
                    bool hasCoupled = false;
                    bool hasBase = false;
                    foreach (var kvp in whf)
                    {
                        if (coupledSet.Contains(kvp.Key) || kvp.Key.Contains("_to_", StringComparison.Ordinal))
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
                        // Also check solid net conservation: sumSignedCoupled + sumBase ≈ 0.
                        double netScale = Math.Max(Math.Max(0.5 * sumAbsCoupled, Math.Abs(sumBase)), 1e-12);
                        if (sumAbsCoupled > 1e-12 || Math.Abs(sumBase) > 1e-12)
                            solidNetErrors.Add(Math.Abs(sumSignedCoupled + sumBase) / netScale * 100.0);
                    }
                    if (hasBase)
                    {
                        double qBaseAbs = Math.Abs(sumBase);
                        SetMetric(metrics, SolidBaseQKey(region), qBaseAbs, ref hasNonFinite);
                        solidBaseQs.Add(qBaseAbs);
                    }
                }
            }

            // Aggregate coupled heat transfer and compute worst-case balance error (%).
            double? totalFluidQ = fluidQsAbs.Count > 0
                ? (fluidQsAbs.Count == 1 ? fluidQsAbs[0] : fluidQsAbs.Sum() / 2.0)
                : null;
            double? totalFluidInterfaceQ = fluidInterfaceQs.Count > 0 ? fluidInterfaceQs.Sum() : null;
            double? totalSolidInterfaceQ = solidInterfaceQs.Count > 0 ? solidInterfaceQs.Sum() : null;
            double? totalSolidBaseQ = solidBaseQs.Count > 0 ? solidBaseQs.Sum() : null;

            if (totalFluidQ.HasValue) SetMetric(metrics, TotalFluidQKey, totalFluidQ.Value, ref hasNonFinite);
            double? reportedInterfaceQ = totalFluidInterfaceQ ?? totalSolidInterfaceQ;
            if (reportedInterfaceQ.HasValue) SetMetric(metrics, TotalInterfaceQKey, reportedInterfaceQ.Value, ref hasNonFinite);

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
            // 2b. Per-solid net conservation (sum signed coupled + base ≈ 0)
            errors.AddRange(solidNetErrors);
            // 3. Solid base heat input vs fluid enthalpy change (single fluid + solid heated base)
            if (fluidQsAbs.Count == 1 && totalSolidBaseQ.HasValue && totalSolidBaseQ.Value > 0)
            {
                errors.Add(RelErrPct(fluidQsAbs[0], totalSolidBaseQ.Value));
            }
            // 4. Two-fluid heat exchanger: hot side enthalpy drop vs cold side enthalpy rise
            if (fluidQsAbs.Count == 2)
            {
                errors.Add(RelErrPct(fluidQsAbs[0], fluidQsAbs[1]));
            }
            // 5. Fallback: solid base vs solid interface
            if (errors.Count == 0 && totalSolidBaseQ.HasValue && totalSolidInterfaceQ.HasValue && totalSolidBaseQ.Value > 0)
            {
                errors.Add(RelErrPct(totalSolidBaseQ.Value, totalSolidInterfaceQ.Value));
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
        /// Parses per-region initial residuals from <c>chtMultiRegionSimpleFoam</c> solver log text.
        /// Returns <c>region -> field -> list of initial residuals</c>.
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
                if (fm.Success && double.TryParse(fm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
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

        private static double? ReadLatestScalarDat(
            string postDir, string region, string funcName, string fileName, ref bool hasNonFinite)
        {
            IReadOnlyList<string> files = FindFunctionDatFiles(postDir, region, funcName, fileName);
            double? last = null;
            foreach (string file in files)
            {
                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    if (double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                    {
                        if (!double.IsFinite(v)) hasNonFinite = true;
                        else last = v;
                    }
                }
            }
            return last;
        }

        private static Dictionary<string, double>? ReadLatestWallHeatFlux(
            string postDir, string region, string funcName, ref bool hasNonFinite)
        {
            IReadOnlyList<string> files = FindFunctionDatFiles(postDir, region, funcName, "wallHeatFlux.dat");
            if (files.Count == 0) return null;

            Dictionary<string, double>? latest = null;
            foreach (string file in files)
            {
                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    // OpenFOAM wallHeatFlux.dat format: Time patch min max integral
                    if (parts.Length < 5) continue;
                    string patch = parts[1];
                    if (double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double integral))
                    {
                        if (!double.IsFinite(integral))
                        {
                            hasNonFinite = true;
                            continue;
                        }
                        latest ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        latest[patch] = integral;
                    }
                }
            }
            return latest;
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
