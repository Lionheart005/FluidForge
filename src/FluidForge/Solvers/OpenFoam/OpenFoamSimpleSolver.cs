using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Runs steady-state OpenFOAM (<c>simpleFoam</c>) in serial or parallel MPI mode,
    /// parses <c>postProcessing/</c> metrics, evaluates convergence and mass-balance gates,
    /// and writes all quantities into <see cref="ModelRecord.PassiveParameters"/>.
    /// </summary>
    public sealed class OpenFoamSimpleSolver : ISimulationSolver, ISolverArtifactCompactor
    {
        private readonly OpenFoamOptions _options;
        private readonly IOpenFoamCommandRunner _runner;
        private readonly OpenFoamArtifactCompactor _compactor = new();

        /// <param name="options">OpenFOAM options loaded from <c>solvers/openfoam.json</c>; defaults apply if null.</param>
        /// <param name="runner">Command runner (injectable for unit tests).</param>
        public OpenFoamSimpleSolver(OpenFoamOptions? options = null, IOpenFoamCommandRunner? runner = null)
        {
            // Phase 7B: Thermal.Enabled -> buoyantSimpleFoam and the fluid preset's rho/mu (same instance when off).
            _options = OpenFoamThermalCaseWriter.ResolveEffectiveOptions(options ?? new OpenFoamOptions());
            _runner = runner ?? new OpenFoamProcessRunner();
        }

        /// <inheritdoc />
        public string Name => "OpenFOAM simpleFoam Solver";

        /// <inheritdoc />
        public string ArtifactKey => _compactor.ArtifactKey;

        /// <inheritdoc />
        public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
            => _compactor.Compact(record, storage, dryRun);

        public OpenFoamOptions Options => _options;

        /// <summary>
        /// Length for the Reynolds number: the configured <c>HydraulicDiameter</c>; otherwise, for internal flows, the
        /// hydraulic diameter the auto-mesher derived from the inlet (published as
        /// <see cref="OpenFoamSnappyMesher.HydraulicDiameterKey"/>); otherwise <c>ReferenceLength</c>.
        /// </summary>
        internal static float ResolveReynoldsLength(OpenFoamOptions options, ModelRecord record)
        {
            if (options.HydraulicDiameter > 0f) return options.HydraulicDiameter;

            bool isExternal = string.Equals(options.DomainMode?.Trim(), "External3D", StringComparison.OrdinalIgnoreCase);
            if (!isExternal
                && record.PassiveParameters.TryGetValue(OpenFoamSnappyMesher.HydraulicDiameterKey, out float meshDh)
                && float.IsFinite(meshDh) && meshDh > 0f)
                return meshDh;

            return options.ReferenceLength;
        }

        /// <inheritdoc />
        public void Solve(
            string meshPath,
            ModelRecord record,
            SimulationConfig config,
            string workingDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(meshPath);
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(config);
            OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(_options);

            string caseDir = Directory.Exists(meshPath)
                ? meshPath
                : Path.GetDirectoryName(meshPath) ?? workingDirectory;
            record.Artifacts[OpenFoamArtifactCompactor.OpenFoamCaseArtifactKey] = caseDir;

            record.Artifacts["OpenFoamCase"] = caseDir;
            Directory.CreateDirectory(caseDir);
            File.WriteAllText(Path.Combine(caseDir, "case.foam"), string.Empty);

            // Phase 7C: multi-region CHT dispatch (chtMultiRegionSimpleFoam).
            if (OpenFoamChtCaseWriter.IsEnabled(_options))
            {
                SolveCht(caseDir, record, config);
                return;
            }

            int mpiCores = Math.Max(1, config.MpiCores);
            string solverName = string.IsNullOrWhiteSpace(_options.Application) ? "simpleFoam" : _options.Application.Trim();
            int maxEndTime = ReadEndTimeBudget(caseDir, _options.EndTime);

            if (mpiCores > 1)
            {
                OpenFoamCommandResult decomp = _runner.Run(caseDir, "decomposePar -force", _options, mpiCores: 1);
                if (decomp.ExitCode != 0)
                {
                    MarkFailed(record, $"decomposePar failed (ExitCode {decomp.ExitCode})");
                    return;
                }

                if (_options.UsePotentialFoamInit)
                {
                    string potCmd = OpenFoamProcessRunner.BuildParallelToolCommand("potentialFoam", "-noFunctionObjects", _options, mpiCores);
                    OpenFoamCommandResult potRes = _runner.Run(caseDir, potCmd, _options, mpiCores);
                    if (potRes.ExitCode != 0)
                        SimulationLog.Warning($"potentialFoam -parallel exited with code {potRes.ExitCode}; continuing with simpleFoam.");
                }
            }
            else if (_options.UsePotentialFoamInit)
            {
                OpenFoamCommandResult potRes = _runner.Run(caseDir, "potentialFoam -noFunctionObjects", _options, mpiCores: 1);
                if (potRes.ExitCode != 0)
                    SimulationLog.Warning($"potentialFoam exited with code {potRes.ExitCode}; continuing with simpleFoam.");
            }

            string solverCmd = mpiCores > 1
                ? OpenFoamProcessRunner.BuildParallelToolCommand(solverName, null, _options, mpiCores)
                : solverName;

            int maxRestarts = Math.Max(0, _options.MaxConvergenceRestarts);
            float floor = MathF.Max(_options.ResidualTargetFloor, 1e-10f);
            float currentResidualTarget = _options.ResidualTarget > 0f ? _options.ResidualTarget : 1e-4f;
            int restartsUsed = 0;
            float lastRestartTime = 0f;
            float lastBlockTime = 0f;

            int checkInterval = _options.ConvergenceCheckInterval;
            bool chunkedMode = checkInterval > 0 && checkInterval < maxEndTime;
            int currentEndTime = chunkedMode ? Math.Min(checkInterval, maxEndTime) : maxEndTime;

            if (chunkedMode)
            {
                EnsureWriteIntervalCompatibleWithChunks(caseDir, currentEndTime, checkInterval);
                PatchControlDictEndTime(caseDir, currentEndTime);
            }

            int maxIterationsLoop = (chunkedMode ? (maxEndTime / checkInterval) + 2 : 1) + maxRestarts;

            OpenFoamCommandResult solverResult = new(1, string.Empty, string.Empty);
            OpenFoamPostProcessResult? post = null;
            OpenFoamConvergenceVerdict? verdict = null;

            for (int loopStep = 0; loopStep < maxIterationsLoop; loopStep++)
            {
                solverResult = _runner.Run(caseDir, solverCmd, _options, mpiCores);
                if (solverResult.ExitCode != 0)
                {
                    MarkFailed(record, $"{solverName} exited with code {solverResult.ExitCode}");
                    return;
                }

                post = OpenFoamPostProcessor.Evaluate(caseDir, _options);
                verdict = OpenFoamConvergenceJudge.Judge(solverResult.CombinedOutput, post, _options);

                if (verdict.Converged || verdict.DivergedOrNaN)
                    break;

                if (verdict.SolverStoppedEarly)
                {
                    float latestTime = 0f;
                    bool canRestart = _options.AutoRestartOnDrift &&
                                      restartsUsed < maxRestarts &&
                                      currentResidualTarget > floor &&
                                      !verdict.IsUnsteadyStationary &&
                                      (verdict.HasMonotonicDrift || !verdict.MassBalanceOk) &&
                                      TryGetLatestTimeDirectory(caseDir, mpiCores, out latestTime) &&
                                      latestTime > lastRestartTime &&
                                      latestTime < maxEndTime;

                    if (!canRestart)
                        break;

                    currentResidualTarget = MathF.Max(currentResidualTarget * 0.1f, floor);
                    PatchControlDictStartFromLatestTime(caseDir);
                    PatchFvSolutionResidualControl(caseDir, currentResidualTarget);
                    if (chunkedMode && latestTime >= currentEndTime)
                    {
                        currentEndTime = Math.Min(currentEndTime + checkInterval, maxEndTime);
                        PatchControlDictEndTime(caseDir, currentEndTime);
                        lastBlockTime = latestTime;
                    }
                    restartsUsed++;
                    lastRestartTime = latestTime;

                    string driftList = verdict.DriftingMetrics is { Count: > 0 }
                        ? string.Join(", ", verdict.DriftingMetrics)
                        : !verdict.MassBalanceOk
                            ? $"mass balance {verdict.MassBalanceErrorPercent.ToString("0.00", CultureInfo.InvariantCulture)}%"
                            : "monitored metrics";
                    SimulationLog.Detail(
                        $"OpenFOAM drift after {verdict.Iterations} iters ({driftList}) " +
                        $"-> auto-restart #{restartsUsed}/{maxRestarts} from t={latestTime.ToString("G6", CultureInfo.InvariantCulture)}, " +
                        $"residualControl={currentResidualTarget.ToString("G3", CultureInfo.InvariantCulture)}.");
                    continue;
                }

                if (chunkedMode &&
                    currentEndTime < maxEndTime &&
                    TryGetLatestTimeDirectory(caseDir, mpiCores, out float latestTime2) &&
                    latestTime2 > lastBlockTime)
                {
                    currentEndTime = Math.Min(currentEndTime + checkInterval, maxEndTime);
                    PatchControlDictStartFromLatestTime(caseDir);
                    PatchControlDictEndTime(caseDir, currentEndTime);
                    lastBlockTime = latestTime2;

                    string reason = !verdict.MassBalanceOk
                        ? $"mass balance {verdict.MassBalanceErrorPercent.ToString("0.00", CultureInfo.InvariantCulture)}%"
                        : verdict.IsUnsteadyStationary && !verdict.Converged
                            ? "extending unsteady averaging window"
                            : verdict.HasMonotonicDrift
                                ? $"drift {(verdict.WorstRelativeDrift * 100f).ToString("0.00", CultureInfo.InvariantCulture)}%"
                                : "unconverged";
                    SimulationLog.Detail(
                        $"OpenFOAM chunk check at t={latestTime2.ToString("G6", CultureInfo.InvariantCulture)} ({reason}) " +
                        $"-> continuing to endTime={currentEndTime.ToString(CultureInfo.InvariantCulture)}.");
                    continue;
                }

                break;
            }

            if (mpiCores > 1)
            {
                OpenFoamCommandResult recon = _runner.Run(caseDir, "reconstructPar -latestTime", _options, mpiCores: 1);
                if (recon.ExitCode != 0)
                {
                    SimulationLog.Warning($"reconstructPar exited with code {recon.ExitCode}; postProcessing values may still be valid.");
                }
            }

            if (_options.ExportVtk)
            {
                OpenFoamCommandResult vtkRes = _runner.Run(caseDir, "foamToVTK -latestTime", _options, mpiCores: 1);
                if (vtkRes.ExitCode != 0)
                    SimulationLog.Warning($"foamToVTK exited with code {vtkRes.ExitCode}.");
            }

            post ??= OpenFoamPostProcessor.Evaluate(caseDir, _options);
            verdict ??= OpenFoamConvergenceJudge.Judge(solverResult.CombinedOutput, post, _options);

            foreach (KeyValuePair<string, float> kvp in post.Metrics)
            {
                if (float.IsFinite(kvp.Value))
                    record.PassiveParameters[kvp.Key] = kvp.Value;
            }

            string? backflowWarning = OpenFoamPostProcessor.FormatOutletBackflowWarning(post.Metrics);
            if (backflowWarning != null)
            {
                SimulationLog.Warning(backflowWarning);
            }

            if (_options.ResultMetrics != null)
            {
                foreach (KeyValuePair<string, string> mapping in _options.ResultMetrics)
                {
                    string targetKey = (mapping.Key ?? string.Empty).Trim();
                    string sourceKey = (mapping.Value ?? string.Empty).Trim();
                    if (targetKey.Length > 0 && sourceKey.Length > 0 &&
                        !record.PassiveParameters.ContainsKey(targetKey) &&
                        post.Metrics.TryGetValue(sourceKey, out float mappedVal) &&
                        float.IsFinite(mappedVal))
                    {
                        record.PassiveParameters[targetKey] = mappedVal;
                    }
                }
            }

            float uRef = post.InletSpeedMs ?? _options.InletVelocity;
            float lRef = ResolveReynoldsLength(_options, record);
            if (uRef > 0f && lRef > 0f && _options.Density > 0f && _options.DynamicViscosity > 0f)
            {
                record.PassiveParameters["ReynoldsNumber"] = _options.Density * uRef * lRef / _options.DynamicViscosity;
            }

            record.PassiveParameters["OpenFoam_Iterations"] = verdict.Iterations;
            record.PassiveParameters["OpenFoam_Converged"] = verdict.Converged ? 1.0f : 0.0f;
            OpenFoamEnvironmentSelection env = OpenFoamProcessRunner.ResolveEffectiveEnvironment(_options);
            record.PassiveParameters["OpenFoam_UsedSpdp"] =
                string.Equals(env.PrecisionOption, "SPDP", StringComparison.OrdinalIgnoreCase) ? 1.0f : 0.0f;
            record.PassiveParameters["OpenFoam_Unsteady"] = verdict.IsUnsteadyStationary ? 1.0f : 0.0f;
            record.PassiveParameters["OpenFoam_Restarts"] = restartsUsed;

            if (verdict.MetricUncertainties != null)
            {
                foreach (KeyValuePair<string, float> kvp in verdict.MetricUncertainties)
                {
                    if (float.IsFinite(kvp.Value))
                        record.PassiveParameters[MetricUncertainty.KeyFor(kvp.Key)] = kvp.Value;
                }
            }

            if (verdict.IsUnsteadyStationary)
            {
                bool usedPeriodAligned = false;
                if (verdict.Converged && verdict.PeriodAlignedMetrics is { Count: > 0 })
                {
                    foreach (KeyValuePair<string, float> kvp in verdict.PeriodAlignedMetrics)
                    {
                        if (float.IsFinite(kvp.Value))
                        {
                            record.PassiveParameters[kvp.Key] = kvp.Value;
                            usedPeriodAligned = true;
                        }
                    }
                }

                string uncSummary = verdict.MetricUncertainties is { Count: > 0 }
                    ? string.Join(", ", verdict.MetricUncertainties.Select(
                        kvp => $"{kvp.Key}: ±{(kvp.Value * 100f).ToString("0.00", CultureInfo.InvariantCulture)}%"))
                    : "n/a";
                string avgMode = usedPeriodAligned ? "integer-period-aligned mean" : "TailMean over trailing window";
                SimulationLog.Detail(
                    $"OpenFOAM detected stationary oscillation (vortex shedding); using {avgMode} (relative uncertainty: {uncSummary}).");
            }

            if (post.YPlusP95.HasValue)
            {
                // Judge against the y+ the mesh was planned for (may have been raised above TargetYPlus for robustness).
                float effectiveTarget = record.PassiveParameters.TryGetValue(OpenFoamSnappyMesher.EffectiveTargetYPlusKey, out float planned)
                    && float.IsFinite(planned) && planned > 0f
                    ? planned
                    : _options.TargetYPlus;
                float warnLimit = effectiveTarget * _options.YPlusWarnFactor;
                if (post.YPlusP95.Value > warnLimit)
                {
                    record.PassiveParameters["YPlusP95Warning"] = 1f;
                    SimulationLog.Warning(
                        $"[YPlusP95] y+ (P95 = {post.YPlusP95.Value.ToString("0.00", CultureInfo.InvariantCulture)}, "
                        + $"Max = {(post.YPlusMax ?? post.YPlusP95.Value).ToString("0.00", CultureInfo.InvariantCulture)}) "
                        + $"exceeds {_options.YPlusWarnFactor.ToString("0.##", CultureInfo.InvariantCulture)} x effective TargetYPlus "
                        + $"({effectiveTarget.ToString("0.00", CultureInfo.InvariantCulture)}) = {warnLimit.ToString("0.00", CultureInfo.InvariantCulture)}.");
                }
            }

            if (verdict.EnergyBalanceErrorPercent.HasValue && !verdict.EnergyBalanceWithinLimit)
            {
                record.PassiveParameters["Thermal_EnergyBalanceWarning"] = 1f;
                SimulationLog.Warning(
                    $"[EnergyBalance] Energy balance error {verdict.EnergyBalanceErrorPercent.Value.ToString("0.00", CultureInfo.InvariantCulture)}% "
                    + $"exceeds Thermal.MaxEnergyBalanceErrorPercent ({(_options.Thermal?.MaxEnergyBalanceErrorPercent ?? 0f).ToString("0.00", CultureInfo.InvariantCulture)}%)"
                    + (verdict.EnergyBalanceOk ? " (gate Warn/Off: run not failed)." : "."));
            }

            // Hard mass-balance gate + divergence/convergence check (+ energy balance gate for Thermal.Enabled)
            if (!verdict.MassBalanceOk || !verdict.EnergyBalanceOk || verdict.DivergedOrNaN || (_options.TreatUnconvergedAsFailed && !verdict.Converged))
            {
                string reasonCode = verdict.DivergedOrNaN
                    ? "Diverged"
                    : !verdict.MassBalanceOk
                        ? "MassBalance"
                        : !verdict.EnergyBalanceOk
                            ? "EnergyBalance"
                            : "Unconverged";
                MarkFailed(record, verdict.Summary, reasonCode);
                return;
            }

            // Best-effort export of wall gauge pressure field for downstream 1-way FEM coupling
            OpenFoamWallPressureExporter.TryExportToCase(caseDir, _options, record);

            SimulationLog.Detail(
                $"OpenFOAM solved ({verdict.Iterations} iters"
                + (record.PassiveParameters.TryGetValue("PressureDrop", out float dp)
                    ? $", PressureDrop = {dp.ToString("0.##", CultureInfo.InvariantCulture)} Pa"
                    : string.Empty)
                + (post.MassBalanceErrorPercent.HasValue
                    ? $", MassErr = {post.MassBalanceErrorPercent.Value.ToString("0.000", CultureInfo.InvariantCulture)}%"
                    : string.Empty)
                + (post.Metrics.TryGetValue(OpenFoamThermalPostProcessor.HeatTransferKey, out float qW)
                    ? $", Q = {qW.ToString("G4", CultureInfo.InvariantCulture)} W"
                      + (verdict.EnergyBalanceErrorPercent.HasValue
                          ? $", EnergyErr = {verdict.EnergyBalanceErrorPercent.Value.ToString("0.00", CultureInfo.InvariantCulture)}%"
                          : string.Empty)
                    : string.Empty)
                + ").");
        }

        private static int ReadEndTimeBudget(string caseDir, int configuredEndTime)
        {
            int fallback = Math.Max(1, configuredEndTime);
            string controlDictPath = Path.Combine(caseDir, "system", "controlDict");
            if (!File.Exists(controlDictPath)) return fallback;

            string content = File.ReadAllText(controlDictPath);
            Match m = Regex.Match(content, @"^\s*endTime\s+(\d+)\s*;", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
                return parsed;

            return fallback;
        }

        private static bool TryGetLatestTimeDirectory(string caseDir, int mpiCores, out float latestTime)
        {
            latestTime = 0f;
            string searchRoot = mpiCores > 1 ? Path.Combine(caseDir, "processor0") : caseDir;
            if (!Directory.Exists(searchRoot)) return false;

            bool found = false;
            foreach (string dir in Directory.EnumerateDirectories(searchRoot))
            {
                string name = Path.GetFileName(dir);
                if (float.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out float t) &&
                    float.IsFinite(t) && t > 0f)
                {
                    if (!found || t > latestTime)
                    {
                        latestTime = t;
                        found = true;
                    }
                }
            }

            return found;
        }

        private static void PatchControlDictStartFromLatestTime(string caseDir)
        {
            string controlDictPath = Path.Combine(caseDir, "system", "controlDict");
            if (!File.Exists(controlDictPath)) return;

            string content = File.ReadAllText(controlDictPath);
            string updated = new Regex(
                @"(?m)^([ \t]*startFrom[ \t]+)[^;\r\n]*;",
                RegexOptions.CultureInvariant).Replace(content, "$1latestTime;", count: 1);
            File.WriteAllText(controlDictPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private static void PatchControlDictEndTime(string caseDir, int newEndTime)
        {
            string controlDictPath = Path.Combine(caseDir, "system", "controlDict");
            if (!File.Exists(controlDictPath)) return;

            string content = File.ReadAllText(controlDictPath);
            string valueStr = newEndTime.ToString(CultureInfo.InvariantCulture);
            string updated = new Regex(
                @"(?m)^([ \t]*endTime[ \t]+)[^;\r\n]*;",
                RegexOptions.CultureInvariant).Replace(content, m => m.Groups[1].Value + valueStr + ";", count: 1);
            File.WriteAllText(controlDictPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private static void EnsureWriteIntervalCompatibleWithChunks(string caseDir, int currentEndTime, int checkInterval)
        {
            string controlDictPath = Path.Combine(caseDir, "system", "controlDict");
            if (!File.Exists(controlDictPath)) return;

            string content = File.ReadAllText(controlDictPath);
            var topLevelWriteIntervalRegex = new Regex(
                @"(?m)^([ \t]*writeInterval[ \t]+)(\d+)[ \t]*;",
                RegexOptions.CultureInvariant);
            Match m = topLevelWriteIntervalRegex.Match(content);
            if (!m.Success) return;

            if (!int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int writeInterval))
                return;

            if (writeInterval > 0 && currentEndTime % writeInterval == 0 && checkInterval % writeInterval == 0)
                return;

            int adjusted = checkInterval;
            if (writeInterval > 0 && writeInterval < checkInterval)
            {
                int gcd = Gcd(writeInterval, checkInterval);
                if (gcd >= Math.Min(50, checkInterval))
                    adjusted = gcd;
            }

            string adjustedStr = adjusted.ToString(CultureInfo.InvariantCulture);
            string updated = topLevelWriteIntervalRegex.Replace(
                content,
                match => match.Groups[1].Value + adjustedStr + ";",
                count: 1);
            File.WriteAllText(controlDictPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private static int Gcd(int a, int b)
        {
            a = Math.Abs(a);
            b = Math.Abs(b);
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a == 0 ? 1 : a;
        }

        private static void PatchFvSolutionResidualControl(string caseDir, float newTarget)
        {
            string fvSolutionPath = Path.Combine(caseDir, "system", "fvSolution");
            if (!File.Exists(fvSolutionPath)) return;

            string content = File.ReadAllText(fvSolutionPath);
            string targetStr = newTarget.ToString("G6", CultureInfo.InvariantCulture);

            string updated = Regex.Replace(
                content,
                @"(residualControl\s*\{)([^}]*)(\})",
                match =>
                {
                    string body = Regex.Replace(
                        match.Groups[2].Value,
                        @"(?m)^([ \t]*(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_.*|()]*)[ \t]+)[^;\r\n]*(;)",
                        inner => inner.Groups[1].Value + targetStr + inner.Groups[2].Value,
                        RegexOptions.CultureInvariant);
                    return match.Groups[1].Value + body + match.Groups[3].Value;
                },
                RegexOptions.CultureInvariant);

            File.WriteAllText(fvSolutionPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private void SolveCht(string caseDir, ModelRecord record, SimulationConfig config)
        {
            // Enforce strict conformal interface integrity before running chtMultiRegionSimpleFoam.
            ChtInterfaceAudit audit = OpenFoamChtMesher.VerifyInterfaces(caseDir, _options, requireAtLeastOneInterface: true);
            record.PassiveParameters[OpenFoamChtPostProcessor.OrphanFacesKey] = audit.OrphanFaces;
            if (!audit.Passed)
            {
                string detail = audit.Problems.Count > 0 ? string.Join("; ", audit.Problems) : $"OrphanFaces={audit.OrphanFaces}";
                MarkFailed(record, $"CHT interface integrity gate failed: {detail}", "ChtInterface");
                return;
            }

            int mpiCores = Math.Max(1, config.MpiCores);
            string solverCmd = mpiCores > 1
                ? OpenFoamProcessRunner.BuildParallelToolCommand(OpenFoamChtCaseWriter.SolverApplication, null, _options, mpiCores)
                : OpenFoamChtCaseWriter.SolverApplication;

            if (mpiCores > 1)
            {
                // decomposePar -allRegions reads system/<region>/decomposeParDict per region (no fallback to system/);
                // replicate the case-level dictionary into every region directory.
                string systemDir = Path.Combine(caseDir, "system");
                string topDict = Path.Combine(systemDir, "decomposeParDict");
                if (File.Exists(topDict) && Directory.Exists(systemDir))
                {
                    foreach (string regionDir in Directory.GetDirectories(systemDir))
                    {
                        if (File.Exists(Path.Combine(regionDir, "fvSolution")))
                            File.Copy(topDict, Path.Combine(regionDir, "decomposeParDict"), overwrite: true);
                    }
                }

                OpenFoamCommandResult decomp = _runner.Run(caseDir, "decomposePar -allRegions -force", _options, mpiCores: 1);
                if (decomp.ExitCode != 0)
                {
                    MarkFailed(record, $"decomposePar -allRegions failed (ExitCode {decomp.ExitCode})");
                    return;
                }
            }

            OpenFoamCommandResult run = _runner.Run(caseDir, solverCmd, _options, mpiCores);
            string logText = (run.StdOut ?? string.Empty) + "\n" + (run.StdErr ?? string.Empty);

            // Divergence gate: FOAM FATAL ERROR / floating point exception / NaN in the solver log -> hard fail "Diverged".
            ChtDivergenceCheck divergence = OpenFoamChtPostProcessor.DetectDivergence(logText);
            if (divergence.DivergedOrNaN)
            {
                MarkFailed(record, $"chtMultiRegionSimpleFoam diverged (ExitCode {run.ExitCode}): {divergence.Reason}", "Diverged");
                return;
            }

            if (run.ExitCode != 0)
            {
                MarkFailed(record, $"chtMultiRegionSimpleFoam failed (ExitCode {run.ExitCode})");
                return;
            }

            if (mpiCores > 1)
            {
                _runner.Run(caseDir, "reconstructPar -allRegions -latestTime", _options, mpiCores: 1);
            }

            // Parse per-region residuals from solver output for diagnostics.
            var perRegionResiduals = OpenFoamChtPostProcessor.ParseMultiRegionResiduals(logText);
            foreach (var regionEntry in perRegionResiduals)
            {
                foreach (var fieldEntry in regionEntry.Value)
                {
                    if (fieldEntry.Value.Count > 0 && double.IsFinite(fieldEntry.Value[^1]))
                        record.PassiveParameters[$"Cht_Res_{regionEntry.Key}_{fieldEntry.Key}"] = (float)fieldEntry.Value[^1];
                }
            }

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool hasNonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(caseDir, _options, metrics, ref hasNonFinite);
            foreach (var kvp in metrics)
                record.PassiveParameters[kvp.Key] = kvp.Value;

            // Map ResultMetrics (e.g. TotalHeatTransfer -> Cht_TotalFluidQ_W, PressureDrop -> PressureDrop).
            if (_options.ResultMetrics != null)
            {
                foreach (KeyValuePair<string, string> mapping in _options.ResultMetrics)
                {
                    string targetKey = (mapping.Key ?? string.Empty).Trim();
                    string sourceKey = (mapping.Value ?? string.Empty).Trim();
                    if (targetKey.Length > 0 && sourceKey.Length > 0 &&
                        metrics.TryGetValue(sourceKey, out float mappedVal) && float.IsFinite(mappedVal))
                    {
                        record.PassiveParameters[targetKey] = mappedVal;
                    }
                }
            }

            if (hasNonFinite)
            {
                MarkFailed(record, "CHT post-processing encountered non-finite (NaN/Inf) values.", "Diverged");
                return;
            }

            // Residual check against Cht.ResidualTarget. chtMultiRegionSimpleFoam stops by itself once every region meets
            // its residualControl, so converged cases are unaffected. Residuals above the target only warn; a residual that
            // is still above 1000 x target AND above 0.1 at endTime is clearly unconverged and fails the run
            // (FailureReason "Unconverged") when TreatUnconvergedAsFailed is set (default).
            ChtResidualCheck residuals = OpenFoamChtPostProcessor.EvaluateResiduals(
                perRegionResiduals, _options.Cht?.ResidualTarget ?? 1e-5f);
            record.PassiveParameters["OpenFoam_Converged"] = residuals.WithinTarget ? 1f : 0f;
            OpenFoamEnvironmentSelection chtEnv = OpenFoamProcessRunner.ResolveEffectiveEnvironment(_options);
            record.PassiveParameters["OpenFoam_UsedSpdp"] =
                string.Equals(chtEnv.PrecisionOption, "SPDP", StringComparison.OrdinalIgnoreCase) ? 1f : 0f;
            if (double.IsFinite(residuals.WorstResidual))
                record.PassiveParameters["Cht_WorstFinalResidual"] = (float)residuals.WorstResidual;
            if (!residuals.WithinTarget)
            {
                string worst = $"{residuals.WorstField} = {residuals.WorstResidual.ToString("G3", CultureInfo.InvariantCulture)}";
                string target = (_options.Cht?.ResidualTarget ?? 1e-5f).ToString("G3", CultureInfo.InvariantCulture);
                if (residuals.StronglyExceeded && _options.TreatUnconvergedAsFailed)
                {
                    MarkFailed(record, $"CHT residuals strongly exceed Cht.ResidualTarget {target} at endTime (worst {worst}).", "Unconverged");
                    return;
                }
                SimulationLog.Warning($"[CHT Residuals] Final residual {worst} is above Cht.ResidualTarget {target}.");
            }

            ChtGateVerdict verdict = OpenFoamChtPostProcessor.EvaluateGates(_options, metrics, audit.OrphanFaces);
            if (!verdict.EnergyBalanceWithinLimit && verdict.EnergyBalanceErrorPercent.HasValue)
            {
                SimulationLog.Warning(
                    $"[CHT EnergyBalance] Error {verdict.EnergyBalanceErrorPercent.Value.ToString("0.00", CultureInfo.InvariantCulture)}% "
                    + $"exceeds Cht.MaxCoupledEnergyBalanceErrorPercent ({(_options.Cht?.MaxCoupledEnergyBalanceErrorPercent ?? 2.0f).ToString("0.00", CultureInfo.InvariantCulture)}%)"
                    + (verdict.EnergyBalanceOk ? " (gate Warn/Off)." : "."));
            }

            if (!verdict.Passed)
            {
                string reason = verdict.Problems.Count > 0 ? string.Join("; ", verdict.Problems) : "CHT gate failed.";
                string code = !verdict.InterfaceOk ? "ChtInterface" : "EnergyBalance";
                MarkFailed(record, reason, code);
            }
        }

        private static void MarkFailed(ModelRecord record, string reason, string? reasonCode = null)
        {
            SimulationLog.Error($"OpenFOAM solver failed: {reason}");
            record.SimulationFailed = true;
            record.Feasible = false;
            record.FailedStage = EvaluationFailureStage.Solver;
            if (string.IsNullOrWhiteSpace(record.FailureReason))
            {
                record.FailureReason = !string.IsNullOrWhiteSpace(reasonCode)
                    ? reasonCode
                    : InferFailureReasonCode(reason);
            }
        }

        private static string InferFailureReasonCode(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return "SolverExit";
            if (reason.Contains("diver", StringComparison.OrdinalIgnoreCase) || reason.Contains("nan", StringComparison.OrdinalIgnoreCase))
                return "Diverged";
            if (reason.Contains("mass", StringComparison.OrdinalIgnoreCase))
                return "MassBalance";
            if (reason.Contains("converg", StringComparison.OrdinalIgnoreCase) || reason.Contains("drift", StringComparison.OrdinalIgnoreCase))
                return "Unconverged";
            return "SolverExit";
        }
    }
}
