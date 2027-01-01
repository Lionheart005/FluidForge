using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Solvers.Su2
{
    /// <summary>
    /// Launches the SU2 process (either via MPI or directly in serial/OpenMP mode)
    /// and parses the SU2 version from console output.
    /// </summary>
    internal static class Su2ProcessRunner
    {
        private static readonly Regex VersionBanner = new(
            @"Release\s+(\d+\.\d+(?:\.\d+)?)|SU2\s+v(\d+\.\d+(?:\.\d+)?)",
            RegexOptions.Compiled);

        /// <summary>
        /// Determines executable, arguments, and whether MPI is used.
        /// If <see cref="SimulationConfig.MpiRunPath"/> is empty/whitespace/"none" or
        /// <see cref="SimulationConfig.MpiCores"/> &lt;= 1, SU2 is started directly.
        /// </summary>
        internal static (string FileName, string Arguments, bool UsesMpi) BuildExecutionCommand(
            SimulationConfig config,
            string configFileName = "current_config.cfg")
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            string resolvedSu2 = ExecutableResolver.Resolve(config.Su2Path, "su2");
            bool directMode = string.IsNullOrWhiteSpace(config.MpiRunPath)
                || string.Equals(config.MpiRunPath.Trim(), "none", StringComparison.OrdinalIgnoreCase)
                || config.MpiCores <= 1;

            if (directMode)
            {
                return (resolvedSu2, configFileName, false);
            }

            string resolvedMpi = ExecutableResolver.Resolve(config.MpiRunPath, "mpi");
            return (resolvedMpi, $"-n {config.MpiCores} {resolvedSu2} {configFileName}", true);
        }

        /// <summary>
        /// Creates the <see cref="ProcessStartInfo"/> for SU2 and sets <c>OMP_NUM_THREADS</c>
        /// in OpenMP direct mode (<c>UsesMpi == false</c> and <c>MpiCores &gt; 1</c>) if not already set.
        /// </summary>
        internal static ProcessStartInfo CreateStartInfo(
            string workingDirectory,
            SimulationConfig config,
            string configFileName = "current_config.cfg")
        {
            var (fileName, arguments, usesMpi) = BuildExecutionCommand(config, configFileName);

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            if (!usesMpi && config.MpiCores > 1)
            {
                if (!startInfo.Environment.TryGetValue("OMP_NUM_THREADS", out string? existing)
                    || string.IsNullOrWhiteSpace(existing))
                {
                    startInfo.Environment["OMP_NUM_THREADS"] = config.MpiCores.ToString(CultureInfo.InvariantCulture);
                }
            }

            return startInfo;
        }

        /// <summary>
        /// Runs SU2 and waits for it. WP 7.5.5: <paramref name="timeoutSeconds"/> (<see cref="Su2SolverOptions.TimeoutSeconds"/>,
        /// <c>0</c> = none) and the run's <see cref="ResourceGuardScope.Current"/> RAM / wall-time watchdog are enforced; a
        /// timed-out process tree (including MPI ranks) is terminated and reported with exit code
        /// <see cref="ProcessExecutionGuard.TimeoutExitCode"/>; a guard breach throws <see cref="ResourceLimitException"/>.
        /// </summary>
        internal static (int ExitCode, string CombinedOutput) ExecuteSu2Process(
            string workingDirectory,
            SimulationConfig config,
            Func<string, int, (int ExitCode, string StdOut, string StdErr)>? runSu2Override = null,
            int timeoutSeconds = 0)
        {
            if (runSu2Override != null)
            {
                var (exitCode, stdOut, stdErr) = runSu2Override(workingDirectory, config.MpiCores);
                string combined = string.Concat(
                    stdOut ?? string.Empty,
                    !string.IsNullOrEmpty(stdOut) && !string.IsNullOrEmpty(stdErr) ? Environment.NewLine : string.Empty,
                    stdErr ?? string.Empty);
                return (exitCode, combined);
            }

            using Process su2Process = new Process
            {
                StartInfo = CreateStartInfo(workingDirectory, config)
            };

            var su2Output = new StringBuilder();
            object outputLock = new object();

            su2Process.OutputDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) lock (outputLock) { su2Output.AppendLine(e.Data); }
            };
            su2Process.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) lock (outputLock) { su2Output.AppendLine(e.Data); }
            };

            try
            {
                su2Process.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                string? missing = ExecutableResolver.DescribeMissingTool(su2Process.StartInfo.FileName);
                throw new InvalidOperationException(
                    $"{missing ?? "[CONFIG] Failed to start"} ({su2Process.StartInfo.FileName}): {ex.Message}. "
                    + "Check Su2Path / MpiRunPath in simulation.json (or run 'sim.ps1 doctor').", ex);
            }
            su2Process.BeginOutputReadLine();
            su2Process.BeginErrorReadLine();

            ProcessGuardResult guarded = ProcessExecutionGuard.WaitForExitWithGuards(
                su2Process, timeoutSeconds, ResourceGuardScope.Current, SimulationLog.Warning);
            guarded.ThrowIfBreach();
            if (guarded.TimedOut)
            {
                string note = string.Format(CultureInfo.InvariantCulture,
                    "{0} SU2 exceeded TimeoutSeconds = {1} s and was terminated.", OutputConventions.ResourceTag, timeoutSeconds);
                lock (outputLock) { su2Output.AppendLine(note); }
                return (ProcessExecutionGuard.TimeoutExitCode, su2Output.ToString());
            }

            return (su2Process.ExitCode, su2Output.ToString());
        }

        /// <summary>
        /// Reads the SU2 version from the console startup banner
        /// (<c>Release 7.5.1 "Blackbird"</c> or <c>SU2 v7.5.1</c>); returns <c>null</c> if absent.
        /// </summary>
        public static string? TryParseVersion(string? consoleOutput)
        {
            if (string.IsNullOrEmpty(consoleOutput)) return null;
            var match = VersionBanner.Match(consoleOutput);
            if (!match.Success) return null;
            return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        }
    }
}
