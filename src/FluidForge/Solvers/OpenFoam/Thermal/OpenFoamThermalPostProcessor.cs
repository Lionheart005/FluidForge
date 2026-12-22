using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.Common;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>One time sample of a <c>postProcessing/*/*.dat</c> file: time plus the named value columns.</summary>
    internal sealed record ThermalDatSample(float Time, IReadOnlyDictionary<string, double> Values);

    /// <summary>
    /// Phase 7B: heat transfer metrics of a <c>buoyantSimpleFoam</c> case from the function objects written by
    /// <see cref="OpenFoamThermalCaseWriter.AppendControlDictFunctions"/>:
    /// <list type="bullet">
    /// <item><c>Thermal_HeatTransferW</c> = |m·cp·(T_out,bulk − T_in,bulk)| with mass-flux weighted (mixed-cup) bulk temperatures;</item>
    /// <item><c>Thermal_WallHeatTransferW</c> = wall heat flux integral (<c>wallHeatFlux</c>, W/m² → W);</item>
    /// <item><c>Thermal_EnergyBalanceErrorPct</c> = |Q_wall − Q_fluid| / max(|Q_wall|, |Q_fluid|, 1e-12) · 100;</item>
    /// <item><c>Thermal_ResistanceKW</c>, <c>Thermal_HTC_Wm2K</c> (h = Q / (A_heated · ΔT_lm), fallback ΔT_in),
    /// <c>Thermal_NusseltNumber</c>, <c>Thermal_ColburnJ</c>, <c>Thermal_PEC</c> — only emitted for Q &gt; 0 and ΔT &gt; 0
    /// (never ±Inf/NaN).</item>
    /// </list>
    /// </summary>
    public static class OpenFoamThermalPostProcessor
    {
        public const string HeatTransferKey = "Thermal_HeatTransferW";
        public const string WallHeatTransferKey = "Thermal_WallHeatTransferW";
        public const string HeatedWallHeatTransferKey = "Thermal_HeatedWallHeatTransferW";
        public const string EnergyBalanceErrorKey = "Thermal_EnergyBalanceErrorPct";
        public const string InletBulkTempKey = "Thermal_InletBulkTempK";
        public const string OutletBulkTempKey = "Thermal_OutletBulkTempK";
        public const string MaxWallTempKey = "Thermal_MaxWallTempK";
        public const string MeanWallTempKey = "Thermal_MeanWallTempK";
        public const string MassFlowKey = "Thermal_MassFlowKgS";
        public const string HeatedAreaKey = "Thermal_HeatedAreaM2";
        public const string DeltaTKey = "Thermal_DeltaTLmK";
        public const string ResistanceKey = "Thermal_ResistanceKW";
        public const string HtcKey = "Thermal_HTC_Wm2K";
        public const string NusseltKey = "Thermal_NusseltNumber";
        public const string ReynoldsKey = "Thermal_ReynoldsNumber";
        public const string PrandtlKey = "Thermal_PrandtlNumber";
        public const string StantonKey = "Thermal_StantonNumber";
        public const string ColburnKey = "Thermal_ColburnJ";
        public const string FrictionFactorKey = "Thermal_FrictionFactor";
        public const string PecKey = "Thermal_PEC";
        public const string PressureDropStaticKey = "Thermal_PressureDropStaticPa";

        /// <summary>Per-patch prefixes (suffix = patch name).</summary>
        public const string WallHeatPatchPrefix = "Thermal_WallHeatTransferW_";
        public const string WallTempPatchPrefix = "Thermal_WallTempK_";
        public const string WallAreaPatchPrefix = "Thermal_WallAreaM2_";

        private static readonly Regex AreaHeaderRegex = new(@"^#\s*Area\s*:\s*(\S+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>Normalizes <see cref="OpenFoamThermalOptions.EnergyBalanceGate"/> to <c>Off</c>, <c>Warn</c> or <c>Fail</c> (default).</summary>
        public static string ResolveEnergyBalanceGate(OpenFoamThermalOptions thermal)
        {
            string gate = (thermal?.EnergyBalanceGate ?? "Fail").Trim();
            if (gate.Equals("Off", StringComparison.OrdinalIgnoreCase)) return "Off";
            if (gate.Equals("Warn", StringComparison.OrdinalIgnoreCase)) return "Warn";
            return "Fail";
        }

        /// <summary>Reads the thermal function object output of <paramref name="caseDirectory"/> into <paramref name="metrics"/> / <paramref name="series"/>.</summary>
        public static void Evaluate(
            string caseDirectory,
            OpenFoamOptions options,
            Dictionary<string, float> metrics,
            Dictionary<string, IReadOnlyList<float>> series,
            ref bool hasNonFinite)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentNullException.ThrowIfNull(options);
            string postDir = Path.Combine(caseDirectory, "postProcessing");
            if (!Directory.Exists(postDir)) return;

            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            ThermalCaseMetadata? meta = OpenFoamThermalCaseWriter.ReadMetadata(caseDirectory);
            FluidThermalProperties fluid = meta?.Fluid ?? OpenFoamThermalCaseWriter.ResolveFluid(options);
            string mode = meta != null && !string.IsNullOrEmpty(meta.WallThermalMode) ? meta.WallThermalMode : OpenFoamThermalCaseWriter.ResolveWallThermalMode(t);
            double wallTempSetK = meta != null && meta.WallTemperatureK > 0 ? meta.WallTemperatureK : t.WallTemperatureK;
            double lengthM = meta != null && meta.CharacteristicLengthM > 0 ? meta.CharacteristicLengthM : OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(options, 0f);
            double inletAreaM2 = meta?.InletAreaM2 ?? 0.0;
            var heatedPatches = new HashSet<string>(meta?.HeatedPatches ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            List<ThermalDatSample> tin = ReadSurfaceFieldValue(postDir, "inletBulkTemp", ref hasNonFinite);
            List<ThermalDatSample> tout = ReadSurfaceFieldValue(postDir, "outletBulkTemp", ref hasNonFinite);
            List<ThermalDatSample> mIn = ReadSurfaceFieldValue(postDir, "massFlowInlet", ref hasNonFinite);
            List<(float Time, Dictionary<string, double> Patches)> wall = ReadWallHeatFlux(postDir, ref hasNonFinite);

            double? TailMean(IReadOnlyList<double> values)
            {
                if (values.Count == 0) return null;
                int count = OpenFoamPostProcessor.ResolveEffectiveTailCount(values.Count, options);
                double sum = 0.0;
                for (int i = values.Count - count; i < values.Count; i++) sum += values[i];
                return sum / count;
            }

            static List<double> Column(IReadOnlyList<ThermalDatSample> samples, string? preferContains = null)
                => samples.Select(s => PickValue(s.Values, preferContains)).Where(v => v.HasValue).Select(v => v!.Value).ToList();

            List<double> tinVals = Column(tin, "(T)");
            List<double> toutVals = Column(tout, "(T)");
            List<double> mInVals = Column(mIn, "(phi)").Select(Math.Abs).ToList();

            double? tInK = TailMean(tinVals);
            double? tOutK = TailMean(toutVals);
            double? massFlow = TailMean(mInVals);
            if (tInK.HasValue) Set(metrics, InletBulkTempKey, tInK.Value, ref hasNonFinite);
            if (tOutK.HasValue) Set(metrics, OutletBulkTempKey, tOutK.Value, ref hasNonFinite);
            if (massFlow.HasValue) Set(metrics, MassFlowKey, massFlow.Value, ref hasNonFinite);

            double cp = fluid.SpecificHeatJkgK;
            double? qFluidSigned = tInK.HasValue && tOutK.HasValue && massFlow.HasValue
                ? massFlow.Value * cp * (tOutK.Value - tInK.Value)
                : null;
            if (qFluidSigned.HasValue)
            {
                Set(metrics, HeatTransferKey, Math.Abs(qFluidSigned.Value), ref hasNonFinite);
                int n = Math.Min(tinVals.Count, Math.Min(toutVals.Count, mInVals.Count));
                if (n >= 2)
                {
                    var qSeries = new List<float>(n);
                    for (int i = 0; i < n; i++)
                    {
                        double q = Math.Abs(mInVals[mInVals.Count - n + i] * cp * (toutVals[toutVals.Count - n + i] - tinVals[tinVals.Count - n + i]));
                        if (double.IsFinite(q)) qSeries.Add((float)q);
                    }
                    if (qSeries.Count > 0) series[HeatTransferKey] = qSeries;
                }
            }

            // Wall heat flux integral (W, positive = into the fluid).
            double? qWallSigned = null;
            if (wall.Count > 0)
            {
                List<double> totals = wall.Select(w => w.Patches.Values.Sum()).ToList();
                qWallSigned = TailMean(totals);
                Set(metrics, WallHeatTransferKey, qWallSigned!.Value, ref hasNonFinite);
                series[WallHeatTransferKey] = totals.Where(double.IsFinite).Select(v => (float)v).ToList();

                foreach (string patch in wall.SelectMany(w => w.Patches.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    List<double> perPatch = wall.Where(w => w.Patches.ContainsKey(patch)).Select(w => w.Patches[patch]).ToList();
                    double? mean = TailMean(perPatch);
                    if (mean.HasValue) Set(metrics, WallHeatPatchPrefix + patch, mean.Value, ref hasNonFinite);
                }

                if (heatedPatches.Count > 0)
                {
                    double heated = 0.0;
                    foreach (string patch in heatedPatches)
                        if (metrics.TryGetValue(WallHeatPatchPrefix + patch, out float v)) heated += v;
                    Set(metrics, HeatedWallHeatTransferKey, heated, ref hasNonFinite);
                }
            }

            if (qFluidSigned.HasValue && qWallSigned.HasValue)
            {
                double err = EnergyBalanceErrorPercent(qWallSigned.Value, qFluidSigned.Value);
                Set(metrics, EnergyBalanceErrorKey, err, ref hasNonFinite);
            }

            // Heated wall temperature and area.
            List<ThermalDatSample> wallTemp = ReadSurfaceFieldValue(postDir, "heatedWallTemp", ref hasNonFinite, out double? headerArea);
            double? meanWallK = TailMean(Column(wallTemp, "(T)"));
            double? heatedArea = wallTemp.Count > 0 && wallTemp[^1].Values.TryGetValue("Area", out double colArea) ? colArea : headerArea;
            if (meanWallK.HasValue) Set(metrics, MeanWallTempKey, meanWallK.Value, ref hasNonFinite);
            if (heatedArea is > 0) Set(metrics, HeatedAreaKey, heatedArea.Value, ref hasNonFinite);

            double? maxWallK = TailMean(Column(ReadSurfaceFieldValue(postDir, "wallMaxTemp", ref hasNonFinite), "(T)"));
            if (!maxWallK.HasValue && mode == "Isothermal") maxWallK = wallTempSetK;
            if (maxWallK.HasValue) Set(metrics, MaxWallTempKey, maxWallK.Value, ref hasNonFinite);

            foreach (string patch in heatedPatches)
            {
                List<ThermalDatSample> pt = ReadSurfaceFieldValue(postDir, "wallTemp_" + patch, ref hasNonFinite, out double? pArea);
                double? pMean = TailMean(Column(pt, "(T)"));
                if (pMean.HasValue) Set(metrics, WallTempPatchPrefix + patch, pMean.Value, ref hasNonFinite);
                double? area = pt.Count > 0 && pt[^1].Values.TryGetValue("Area", out double a) ? a : pArea;
                if (area is > 0) Set(metrics, WallAreaPatchPrefix + patch, area.Value, ref hasNonFinite);
            }

            List<ThermalDatSample> dpStatic = ReadDat(postDir, "pressureDrop", "multiFieldValue.dat", ref hasNonFinite, out _);
            double? dpStat = TailMean(Column(dpStatic));
            if (dpStat.HasValue) Set(metrics, PressureDropStaticKey, dpStat.Value, ref hasNonFinite);

            // Derived quantities (guarded: Q > 0 and Delta T > 0, never Inf/NaN).
            if (!qFluidSigned.HasValue || !tInK.HasValue || !tOutK.HasValue) return;

            double wallRefK = mode == "Isothermal" ? wallTempSetK : (meanWallK ?? double.NaN);
            ThermalDerived d = ComputeDerived(
                qFluidSigned.Value, tInK.Value, tOutK.Value, wallRefK,
                mode == "Isothermal" ? wallTempSetK : (maxWallK ?? double.NaN),
                heatedArea ?? 0.0, lengthM, fluid, massFlow ?? 0.0, inletAreaM2,
                metrics.TryGetValue("PressureDrop", out float dp) ? dp : double.NaN,
                t.ReferenceNusselt, t.ReferenceFrictionFactor,
                isIsoflux: mode == "ConstantHeatFlux");

            void Emit(string key, double? value)
            {
                if (value.HasValue && double.IsFinite(value.Value)) metrics[key] = (float)value.Value;
            }

            Emit(DeltaTKey, d.DeltaTK);
            Emit(ResistanceKey, d.ResistanceKW);
            Emit(HtcKey, d.HtcWm2K);
            Emit(NusseltKey, d.Nusselt);
            Emit(ReynoldsKey, d.Reynolds);
            Emit(PrandtlKey, fluid.PrandtlNumber);
            Emit(StantonKey, d.Stanton);
            Emit(ColburnKey, d.ColburnJ);
            Emit(FrictionFactorKey, d.FrictionFactor);
            Emit(PecKey, d.Pec);
            if (!d.HtcWm2K.HasValue)
                SimulationLog.Detail("[Thermal] h, Nu, j and PEC not reported: transferred heat or wall-to-bulk temperature difference is not positive (or the heated area is unknown).");
        }

        /// <summary>Energy balance error in percent: |Q_wall − Q_fluid| / max(|Q_wall|, |Q_fluid|, 1e-12) · 100.</summary>
        public static double EnergyBalanceErrorPercent(double qWallW, double qFluidW)
            => Math.Abs(qWallW - qFluidW) / Math.Max(Math.Max(Math.Abs(qWallW), Math.Abs(qFluidW)), 1e-12) * 100.0;

        /// <summary>Derived thermal quantities (<c>null</c> = not defined for the given state).</summary>
        public sealed record ThermalDerived(
            double? DeltaTK,
            double? ResistanceKW,
            double? HtcWm2K,
            double? Nusselt,
            double? Reynolds,
            double? Stanton,
            double? ColburnJ,
            double? FrictionFactor,
            double? Pec);

        /// <summary>
        /// Resistance <c>R = (T_ref,wall − T_in) / Q</c>, <c>h = Q / (A_heated · ΔT_lm)</c> (fallback <c>ΔT_in</c> when the
        /// log-mean is not defined), <c>Nu = h L / k</c>, <c>Re = m L / (A_in μ)</c>, <c>St = Nu / (Re Pr)</c>,
        /// <c>j = St Pr^(2/3)</c>, Darcy <c>f = Δp L / (L_eq ½ ρ U²)</c> with the equivalent duct length
        /// <c>L_eq = A_heated L / (4 A_in)</c>, and <c>PEC = (Nu/Nu0) / (f/f0)^(1/3)</c>. Cooling (wall colder than the
        /// inlet) is handled by flipping signs; every quantity whose heat or temperature difference is not positive is <c>null</c>.
        /// </summary>
        public static ThermalDerived ComputeDerived(
            double qFluidSignedW,
            double tInK,
            double tOutK,
            double wallRefK,
            double wallPeakK,
            double heatedAreaM2,
            double lengthM,
            FluidThermalProperties fluid,
            double massFlowKgS,
            double inletAreaM2,
            double pressureDropPa,
            double referenceNusselt,
            double referenceFrictionFactor,
            bool isIsoflux = false)
        {
            double? dT = null, r = null, h = null, nu = null, re = null, st = null, j = null, f = null, pec = null;

            double dTin = wallRefK - tInK;
            double sign = dTin < 0 ? -1.0 : 1.0;
            double q = sign * qFluidSignedW;
            bool heatOk = double.IsFinite(q) && q > 1e-12;

            double dRef = sign * (wallPeakK - tInK);
            if (heatOk && double.IsFinite(dRef) && dRef > 0) r = dRef / q;

            double? effectiveDt = null;
            if (isIsoflux)
            {
                // Constant heat flux: exact arithmetic mean wall-to-bulk difference (LMTD fails when T_out >= T_w_mean).
                double dMean = sign * (wallRefK - 0.5 * (tInK + tOutK));
                if (double.IsFinite(dMean) && dMean > 0) effectiveDt = dMean;
            }
            else
            {
                double a = sign * dTin, b = sign * (wallRefK - tOutK);
                if (double.IsFinite(a) && a > 0)
                {
                    if (double.IsFinite(b) && b > 0 && Math.Abs(a - b) > 1e-9 * a)
                        effectiveDt = (a - b) / Math.Log(a / b);
                    else
                        effectiveDt = a; // equal ends or log-mean undefined (b <= 0): fall back to Delta T_in
                }
            }
            if (effectiveDt is > 0 && double.IsFinite(effectiveDt.Value)) dT = effectiveDt;

            if (heatOk && dT.HasValue && heatedAreaM2 > 0 && double.IsFinite(heatedAreaM2))
            {
                h = q / (heatedAreaM2 * dT.Value);
                if (lengthM > 0 && fluid.ThermalConductivityWmK > 0) nu = h * lengthM / fluid.ThermalConductivityWmK;
            }

            if (massFlowKgS > 0 && inletAreaM2 > 0 && lengthM > 0 && fluid.DynamicViscosityPaS > 0)
                re = massFlowKgS * lengthM / (inletAreaM2 * fluid.DynamicViscosityPaS);

            double pr = fluid.PrandtlNumber;
            if (nu.HasValue && re is > 0 && pr > 0)
            {
                st = nu / (re * pr);
                j = st * Math.Pow(pr, 2.0 / 3.0);
            }

            if (double.IsFinite(pressureDropPa) && pressureDropPa > 0 && massFlowKgS > 0 && inletAreaM2 > 0 &&
                heatedAreaM2 > 0 && lengthM > 0 && fluid.DensityKgM3 > 0)
            {
                double u = massFlowKgS / (fluid.DensityKgM3 * inletAreaM2);
                double lEq = heatedAreaM2 * lengthM / (4.0 * inletAreaM2);
                double dyn = 0.5 * fluid.DensityKgM3 * u * u;
                if (lEq > 0 && dyn > 0) f = pressureDropPa * lengthM / (lEq * dyn);
            }

            if (nu.HasValue && f is > 0 && referenceNusselt > 0 && referenceFrictionFactor > 0)
                pec = (nu.Value / referenceNusselt) / Math.Pow(f.Value / referenceFrictionFactor, 1.0 / 3.0);

            static double? Finite(double? v) => v.HasValue && double.IsFinite(v.Value) ? v : null;
            return new ThermalDerived(Finite(dT), Finite(r), Finite(h), Finite(nu), Finite(re), Finite(st), Finite(j), Finite(f), Finite(pec));
        }

        // ------------------------------------------------------------------ parsing

        private static void Set(Dictionary<string, float> metrics, string key, double value, ref bool hasNonFinite)
        {
            if (double.IsFinite(value)) metrics[key] = (float)value;
            else hasNonFinite = true;
        }

        private static double? PickValue(IReadOnlyDictionary<string, double> values, string? preferContains)
        {
            if (preferContains != null)
            {
                foreach (KeyValuePair<string, double> kvp in values)
                    if (kvp.Key.Contains(preferContains, StringComparison.Ordinal)) return kvp.Value;
            }
            // Last non-area column.
            double? last = null;
            foreach (KeyValuePair<string, double> kvp in values)
                if (!kvp.Key.Equals("Area", StringComparison.Ordinal)) last = kvp.Value;
            return last;
        }

        private static List<ThermalDatSample> ReadSurfaceFieldValue(string postDir, string functionName, ref bool hasNonFinite)
            => ReadDat(postDir, functionName, "surfaceFieldValue.dat", ref hasNonFinite, out _);

        private static List<ThermalDatSample> ReadSurfaceFieldValue(string postDir, string functionName, ref bool hasNonFinite, out double? headerArea)
            => ReadDat(postDir, functionName, "surfaceFieldValue.dat", ref hasNonFinite, out headerArea);

        /// <summary>Reads and merges (restarts) <c>postProcessing/&lt;function&gt;/&lt;time&gt;/&lt;file&gt;</c> with header-named columns.</summary>
        internal static List<ThermalDatSample> ReadDat(string postDir, string functionName, string fileName, ref bool hasNonFinite, out double? headerArea)
        {
            headerArea = null;
            var merged = new List<ThermalDatSample>();
            string dir = Path.Combine(postDir, functionName);
            if (!Directory.Exists(dir)) return merged;

            foreach (string file in OpenFoamPostProcessor.FindAllDatFilesChronological(dir, fileName))
            {
                List<ThermalDatSample> parsed = ParseDatFile(file, out bool nonFinite, out double? area);
                if (nonFinite) hasNonFinite = true;
                if (area.HasValue) headerArea = area;
                OpenFoamPostProcessor.MergeTimeSeries(merged, parsed, static s => s.Time);
            }
            return merged;
        }

        /// <summary>Parses one tab-separated <c>.dat</c> file; column names from the last <c># Time ...</c> header line.</summary>
        internal static List<ThermalDatSample> ParseDatFile(string path, out bool hasNonFinite, out double? headerArea)
        {
            hasNonFinite = false;
            headerArea = null;
            var samples = new List<ThermalDatSample>();
            string[]? columns = null;

            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('#'))
                {
                    Match am = AreaHeaderRegex.Match(line);
                    if (am.Success && double.TryParse(am.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ha))
                        headerArea = ha;
                    string body = line.TrimStart('#').Trim();
                    if (body.StartsWith("Time", StringComparison.Ordinal))
                        columns = body.Split('\t', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()).ToArray();
                    continue;
                }

                string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2 || !float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float time))
                    continue;

                var values = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int i = 1; i < tokens.Length; i++)
                {
                    string name = columns != null && i < columns.Length ? columns[i] : $"col{i}";
                    if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                    {
                        hasNonFinite = true;
                        continue;
                    }
                    values[name] = v;
                }
                if (values.Count > 0) samples.Add(new ThermalDatSample(time, values));
            }
            return samples;
        }

        /// <summary>Reads <c>postProcessing/wallHeatFlux/*/wallHeatFlux.dat</c> (<c>Time patch min max integral</c>) grouped by time.</summary>
        internal static List<(float Time, Dictionary<string, double> Patches)> ReadWallHeatFlux(string postDir, ref bool hasNonFinite)
        {
            var merged = new List<(float Time, Dictionary<string, double> Patches)>();
            string dir = Path.Combine(postDir, "wallHeatFlux");
            if (!Directory.Exists(dir)) return merged;

            foreach (string file in OpenFoamPostProcessor.FindAllDatFilesChronological(dir, "wallHeatFlux.dat"))
            {
                var parsed = new List<(float Time, Dictionary<string, double> Patches)>();
                foreach (string raw in File.ReadLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    string[] tok = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (tok.Length < 5 || !float.TryParse(tok[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float time))
                        continue;
                    if (!double.TryParse(tok[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double integral) || !double.IsFinite(integral))
                    {
                        hasNonFinite = true;
                        continue;
                    }
                    if (parsed.Count == 0 || MathF.Abs(parsed[^1].Time - time) > 1e-6f)
                        parsed.Add((time, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)));
                    parsed[^1].Patches[tok[1]] = integral;
                }
                OpenFoamPostProcessor.MergeTimeSeries(merged, parsed, static s => s.Time);
            }
            return merged;
        }
    }
}
