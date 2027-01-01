using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Output from an OpenFOAM command invocation.
    /// </summary>
    public sealed record OpenFoamCommandResult(int ExitCode, string StdOut, string StdErr)
    {
        /// <summary>Combined stdout and stderr output.</summary>
        public string CombinedOutput => string.Concat(
            StdOut ?? string.Empty,
            !string.IsNullOrEmpty(StdOut) && !string.IsNullOrEmpty(StdErr) ? Environment.NewLine : string.Empty,
            StdErr ?? string.Empty);
    }

    /// <summary>
    /// Effective OpenFOAM environment: which <c>etc/bashrc</c> is sourced and with which precision
    /// (<c>"DP"</c> or <c>"SPDP"</c>). <see cref="PassPrecisionArgToBashrc"/> means
    /// <c>source "&lt;bashrc&gt;" WM_PRECISION_OPTION=SPDP</c>.
    /// </summary>
    public sealed record OpenFoamEnvironmentSelection(
        string BashrcPath,
        string PrecisionOption,
        bool PassPrecisionArgToBashrc,
        bool FellBackToDoublePrecision,
        string? FallbackReason);

    /// <summary>
    /// Abstraction over OpenFOAM shell execution for unit testing without an OpenFOAM installation.
    /// </summary>
    public interface IOpenFoamCommandRunner
    {
        OpenFoamCommandResult Run(string workingDirectory, string command, OpenFoamOptions options, int mpiCores = 1);
    }

    /// <summary>
    /// Executes OpenFOAM tools in an isolated bash environment stripped of Conda/MPICH entries
    /// so system OpenMPI links cleanly with ESI OpenFOAM (<c>openfoam2506</c>).
    /// </summary>
    public sealed class OpenFoamProcessRunner : IOpenFoamCommandRunner
    {
        private static readonly string[] ForbiddenPathFragments = { "miniconda", "anaconda", "conda", "mpich" };

        private static readonly Regex VersionRegex = new(
            @"(?:^|\s)(v?\d{4}|\d+\.\d+(?:\.\d+)?)(?:\s|$)",
            RegexOptions.Compiled);

        /// <summary>
        /// Removes any colon-separated PATH/LD_LIBRARY_PATH entries containing Conda or MPICH fragments.
        /// </summary>
        public static string StripCondaMpiFromPath(string? pathValue)
        {
            if (string.IsNullOrWhiteSpace(pathValue))
                return string.Empty;

            IEnumerable<string> kept = pathValue
                .Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => segment.Trim())
                .Where(segment => segment.Length > 0 && !ContainsForbiddenMpiFragment(segment));

            return string.Join(":", kept);
        }

        private static bool ContainsForbiddenMpiFragment(string segment)
        {
            foreach (string fragment in ForbiddenPathFragments)
            {
                if (segment.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Resolves the OpenFOAM <c>etc/bashrc</c> path: explicit option first, then standard
        /// <c>/usr/lib/openfoam/openfoam2506/etc/bashrc</c>, then wildcard <c>openfoam*</c>,
        /// then <c>$HOME/miniconda/envs/openfoam/etc/bashrc</c>.
        /// </summary>
        public static string ResolveEffectiveBashrcPath(
            OpenFoamOptions options,
            string? homeOverride = null,
            Func<string, bool>? fileExists = null,
            Func<string, IEnumerable<string>>? directoryEnumerator = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            Func<string, bool> exists = fileExists ?? File.Exists;
            Func<string, IEnumerable<string>> enumDirs = directoryEnumerator ?? (dir =>
                Directory.Exists(dir) ? Directory.EnumerateDirectories(dir, "openfoam*") : Array.Empty<string>());

            if (!string.IsNullOrWhiteSpace(options.OpenFoamBashrcPath))
            {
                return ExpandUnixHome(options.OpenFoamBashrcPath.Trim(), homeOverride);
            }

            const string primary = "/usr/lib/openfoam/openfoam2506/etc/bashrc";
            if (exists(primary))
                return primary;

            foreach (string dir in enumDirs("/usr/lib/openfoam").OrderByDescending(d => d, StringComparer.Ordinal))
            {
                string candidate = $"{dir.TrimEnd('/')}/etc/bashrc";
                if (exists(candidate))
                    return candidate;
            }

            string home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                string condaOpenFoam = $"{home.TrimEnd('/', '\\').Replace('\\', '/')}/miniconda/envs/openfoam/etc/bashrc";
                if (exists(condaOpenFoam))
                    return condaOpenFoam;
            }

            return primary;
        }

        private static readonly ConcurrentDictionary<string, bool> LoggedPrecisionFallbacks = new(StringComparer.Ordinal);

        private static readonly Regex ProjectVersionRegex = new(
            @"^\s*(?:export\s+)?WM_PROJECT_VERSION=['""]?([^'""\s;#]+)",
            RegexOptions.Compiled | RegexOptions.Multiline);

        /// <summary>
        /// Resolves the OpenFOAM environment (bashrc + precision) for a run. With
        /// <see cref="OpenFoamOptions.MixedPrecision"/> the order is: explicit
        /// <see cref="OpenFoamOptions.OpenFoamSpdpBashrcPath"/>, an SPDP platform under the DP root,
        /// <c>$HOME/software/openfoam-spdp</c>; otherwise a clean fallback to <c>DP</c>.
        /// All file-system access is injectable for deterministic tests.
        /// </summary>
        public static OpenFoamEnvironmentSelection ResolveEffectiveEnvironment(
            OpenFoamOptions options,
            string? homeOverride = null,
            Func<string, bool>? fileExists = null,
            Func<string, IEnumerable<string>>? directoryEnumerator = null,
            Func<string, string?>? readFileText = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            string dpBashrc = ResolveEffectiveBashrcPath(options, homeOverride, fileExists, directoryEnumerator);
            if (!options.MixedPrecision)
                return new OpenFoamEnvironmentSelection(dpBashrc, "DP", false, false, null);

            Func<string, bool> exists = fileExists ?? File.Exists;
            Func<string, IEnumerable<string>> enumDirs = directoryEnumerator ?? (dir =>
                Directory.Exists(dir) ? Directory.EnumerateDirectories(dir) : Array.Empty<string>());
            Func<string, string?> readText = readFileText ?? (path =>
            {
                try { return File.Exists(path) ? File.ReadAllText(path) : null; }
                catch { return null; }
            });

            string? dpVersion = ReadProjectVersion(dpBashrc, readText);

            // Returns null when the candidate is usable, otherwise the reason it is not.
            string? RejectCandidate(string candidate)
            {
                if (!exists(candidate))
                    return $"SPDP bashrc '{candidate}' does not exist";
                if (!HasSpdpPlatform(candidate, enumDirs))
                    return $"no SPDP platform (platforms/*SPDP*/bin) next to '{candidate}'";
                string? spdpVersion = ReadProjectVersion(candidate, readText);
                if ((dpVersion == null || spdpVersion == null)
                    && LoggedPrecisionFallbacks.TryAdd("version-unreadable|" + dpBashrc + "|" + candidate, true))
                {
                    SimulationLog.Warning(
                        $"[OpenFOAM] Could not read WM_PROJECT_VERSION for SPDP/DP version check " +
                        $"(DP '{dpBashrc}': {dpVersion ?? "unreadable"}, SPDP '{candidate}': {spdpVersion ?? "unreadable"}); " +
                        "version compatibility is not verified.");
                }
                if (dpVersion != null && spdpVersion != null && !string.Equals(dpVersion, spdpVersion, StringComparison.Ordinal))
                    return $"SPDP build version {spdpVersion} at '{candidate}' differs from DP version {dpVersion}";
                return null;
            }

            var reasons = new List<string>();

            // 1. Explicit SPDP bashrc.
            if (!string.IsNullOrWhiteSpace(options.OpenFoamSpdpBashrcPath))
            {
                string explicitPath = ExpandUnixHome(options.OpenFoamSpdpBashrcPath.Trim(), homeOverride);
                string? reason = RejectCandidate(explicitPath);
                if (reason == null)
                    return new OpenFoamEnvironmentSelection(explicitPath, "SPDP", true, false, null);
                reasons.Add(reason);
            }
            else
            {
                // 2. SPDP platform compiled in parallel under the DP root.
                if (HasSpdpPlatform(dpBashrc, enumDirs))
                    return new OpenFoamEnvironmentSelection(dpBashrc, "SPDP", true, false, null);

                // 3. Standard user build under $HOME/software/openfoam-spdp.
                string home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    string spdpBase = $"{home.TrimEnd('/', '\\').Replace('\\', '/')}/software/openfoam-spdp";
                    var candidates = new List<string>();
                    foreach (string dir in enumDirs(spdpBase)
                        .Where(d => GetLastSegment(d).StartsWith("OpenFOAM-", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(d => d, StringComparer.Ordinal))
                    {
                        candidates.Add($"{dir.Replace('\\', '/').TrimEnd('/')}/etc/bashrc");
                    }
                    candidates.Add($"{spdpBase}/etc/bashrc");

                    foreach (string candidate in candidates)
                    {
                        if (!exists(candidate))
                            continue;
                        string? reason = RejectCandidate(candidate);
                        if (reason == null)
                            return new OpenFoamEnvironmentSelection(candidate, "SPDP", true, false, null);
                        reasons.Add(reason);
                    }
                }
            }

            string fallbackReason = reasons.Count > 0
                ? string.Join("; ", reasons)
                : "no SPDP OpenFOAM build found (no platforms/*SPDP*/bin under the DP root, none under ~/software/openfoam-spdp)";
            return new OpenFoamEnvironmentSelection(dpBashrc, "DP", false, true, fallbackReason);
        }

        private static bool HasSpdpPlatform(string bashrcPath, Func<string, IEnumerable<string>> enumDirs)
        {
            string? root = GetOpenFoamRoot(bashrcPath);
            if (root == null)
                return false;
            foreach (string platform in enumDirs($"{root}/platforms"))
            {
                if (!GetLastSegment(platform).Contains("SPDP", StringComparison.OrdinalIgnoreCase))
                    continue;
                string platformDir = platform.Replace('\\', '/').TrimEnd('/');
                if (enumDirs(platformDir).Any(d => string.Equals(GetLastSegment(d), "bin", StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        private static string? ReadProjectVersion(string bashrcPath, Func<string, string?> readText)
        {
            string? text;
            try { text = readText(bashrcPath); }
            catch { return null; }
            if (string.IsNullOrEmpty(text))
                return null;
            Match m = ProjectVersionRegex.Match(text);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string? GetOpenFoamRoot(string bashrcPath)
        {
            string normalized = bashrcPath.Replace('\\', '/').TrimEnd('/');
            int etcSlash = normalized.LastIndexOf('/');
            if (etcSlash <= 0)
                return null;
            string etcDir = normalized.Substring(0, etcSlash);
            int rootSlash = etcDir.LastIndexOf('/');
            return rootSlash < 0 ? null : (rootSlash == 0 ? "" : etcDir.Substring(0, rootSlash));
        }

        private static string GetLastSegment(string path)
        {
            string normalized = path.Replace('\\', '/').TrimEnd('/');
            int slash = normalized.LastIndexOf('/');
            return slash < 0 ? normalized : normalized.Substring(slash + 1);
        }

        /// <summary>
        /// Resolves the MPI launcher path for OpenFOAM (always avoiding Conda/MPICH).
        /// </summary>
        public static string ResolveMpiRunPath(OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            string configured = (options.MpiRunPath ?? string.Empty).Trim();
            if (configured.Length == 0 || ContainsForbiddenMpiFragment(configured))
                return "/usr/bin/mpirun";
            return configured;
        }

        /// <summary>
        /// Builds the serial or <c>mpirun -np &lt;cores&gt; ... -parallel</c> invocation string.
        /// </summary>
        public static string BuildParallelToolCommand(
            string tool,
            string? arguments,
            OpenFoamOptions options,
            int mpiCores)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tool);
            ArgumentNullException.ThrowIfNull(options);

            string trimmedTool = tool.Trim();
            string trimmedArgs = string.IsNullOrWhiteSpace(arguments) ? string.Empty : " " + arguments.Trim();

            if (mpiCores <= 1)
                return $"{trimmedTool}{trimmedArgs}";

            string mpiRun = ResolveMpiRunPath(options);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"\"{mpiRun}\" -np {mpiCores} {trimmedTool}{trimmedArgs} -parallel");
        }

        private static readonly Regex MixedPrecisionTargetRegex = new(
            @"(?<![\w.\-/])(?:[^\s""']*/)?(simpleFoam|buoyantSimpleFoam|potentialFoam|chtMultiRegionSimpleFoam|foamRun)(?![\w.\-])",
            RegexOptions.Compiled);

        /// <summary>
        /// True when the OpenFOAM tool in <paramref name="command"/> (also behind
        /// <c>"mpirun" -np N ...</c>) is a flow solver eligible for SPDP
        /// (<c>simpleFoam</c>, <c>buoyantSimpleFoam</c>, <c>potentialFoam</c>,
        /// <c>chtMultiRegionSimpleFoam</c>, <c>foamRun</c>). Meshing, decomposition and check
        /// utilities return <c>false</c> and always run in DP.
        /// </summary>
        public static bool IsMixedPrecisionTargetCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return false;
            return MixedPrecisionTargetRegex.IsMatch(command);
        }

        /// <summary>
        /// Builds a self-contained bash script that strips Conda/MPICH from <c>PATH</c> and
        /// <c>LD_LIBRARY_PATH</c>, ensures standard system paths, sources OpenFOAM's <c>etc/bashrc</c>,
        /// sets OpenMPI/hwloc guards, and executes <paramref name="command"/>.
        /// </summary>
        public static string BuildIsolatedBashScript(
            string command,
            OpenFoamOptions options,
            int mpiCores = 1,
            string? homeOverride = null,
            Func<string, bool>? fileExists = null,
            Func<string, IEnumerable<string>>? directoryEnumerator = null,
            Func<string, string?>? readFileText = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            ArgumentNullException.ThrowIfNull(options);

            // Meshing/decomposition/utility tools always run in DP; only flow solvers may use SPDP.
            OpenFoamEnvironmentSelection env = options.MixedPrecision && IsMixedPrecisionTargetCommand(command)
                ? ResolveEffectiveEnvironment(options, homeOverride, fileExists, directoryEnumerator, readFileText)
                : new OpenFoamEnvironmentSelection(
                    ResolveEffectiveBashrcPath(options, homeOverride, fileExists, directoryEnumerator),
                    "DP", false, false, null);
            string bashrcPath = env.BashrcPath;
            if (env.FellBackToDoublePrecision
                && LoggedPrecisionFallbacks.TryAdd(bashrcPath + "|" + env.FallbackReason, true))
            {
                if (!string.IsNullOrWhiteSpace(options.OpenFoamSpdpBashrcPath))
                {
                    SimulationLog.Warning(
                        $"[OpenFOAM] Explicit OpenFoamSpdpBashrcPath unusable ({env.FallbackReason}); running in DP.");
                }
                else
                {
                    Console.WriteLine(
                        $"[OpenFOAM] MixedPrecision requested but no usable local SPDP build ({env.FallbackReason}); running in DP.");
                }
            }
            string sourceSuffix = env.PassPrecisionArgToBashrc ? " WM_PRECISION_OPTION=SPDP" : string.Empty;
            string sanitizedCommand = command.Trim();

            // Strip Conda/MPICH, restore system paths, source OpenFOAM bashrc with set +u/set -u, and set OpenMPI guards.
            var sb = new StringBuilder();
            sb.AppendLine("export PATH=\"$(printf '%s' \"${PATH:-}\" | tr ':' '\\n' | grep -viE '(miniconda|anaconda|conda|mpich)' | paste -sd: -)\"");
            sb.AppendLine("export LD_LIBRARY_PATH=\"$(printf '%s' \"${LD_LIBRARY_PATH:-}\" | tr ':' '\\n' | grep -viE '(miniconda|anaconda|conda|mpich)' | paste -sd: -)\"");
            sb.AppendLine("export PATH=\"/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:$PATH\"");
            sb.AppendLine("set +u");
            sb.AppendLine($"source \"{EscapeDoubleQuoted(bashrcPath)}\"{sourceSuffix}");
            sb.AppendLine("set -u");
            sb.AppendLine("export HWLOC_HIDE_ERRORS=1");
            sb.AppendLine("export OMPI_MCA_btl_vader_single_copy_mechanism=none");
            sb.Append(sanitizedCommand);
            return sb.ToString();
        }

        /// <summary>
        /// Probes the active OpenFOAM installation's <c>WM_PROJECT_VERSION</c>, returning <c>null</c> on failure.
        /// </summary>
        public static string? DetectOpenFoamVersion(
            IOpenFoamCommandRunner runner,
            OpenFoamOptions options,
            string workingDirectory)
        {
            ArgumentNullException.ThrowIfNull(runner);
            ArgumentNullException.ThrowIfNull(options);

            try
            {
                OpenFoamCommandResult result = runner.Run(
                    workingDirectory,
                    "printf '%s' \"${WM_PROJECT_VERSION:-}\"",
                    options,
                    mpiCores: 1);

                if (result.ExitCode != 0)
                    return null;

                string output = result.StdOut?.Trim() ?? string.Empty;
                if (output.Length == 0)
                    return null;

                Match m = VersionRegex.Match(output);
                return m.Success ? m.Groups[1].Value : output.Split('\n')[0].Trim();
            }
            catch
            {
                return null;
            }
        }

        /// <inheritdoc />
        public OpenFoamCommandResult Run(string workingDirectory, string command, OpenFoamOptions options, int mpiCores = 1)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            ArgumentNullException.ThrowIfNull(options);

            string script = BuildIsolatedBashScript(command, options, mpiCores);

            var startInfo = new ProcessStartInfo
            {
                FileName = "bash",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(script);

            if (startInfo.Environment.TryGetValue("PATH", out string? pathEnv))
                startInfo.Environment["PATH"] = StripCondaMpiFromPath(pathEnv);
            if (startInfo.Environment.TryGetValue("LD_LIBRARY_PATH", out string? ldEnv))
                startInfo.Environment["LD_LIBRARY_PATH"] = StripCondaMpiFromPath(ldEnv);

            using var process = new Process { StartInfo = startInfo };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            object sync = new object();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) lock (sync) { stdout.AppendLine(e.Data); }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) lock (sync) { stderr.AppendLine(e.Data); }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // WP 7.5.5: per-call TimeoutSeconds plus the run's RAM / wall-time watchdog; only the bash/mpirun tree is killed.
            ProcessGuardResult guarded = ProcessExecutionGuard.WaitForExitWithGuards(
                process, options.TimeoutSeconds, ResourceGuardScope.Current, SimulationLog.Warning);
            guarded.ThrowIfBreach();
            if (guarded.TimedOut)
            {
                string note = string.Format(CultureInfo.InvariantCulture,
                    "{0} OpenFOAM command exceeded TimeoutSeconds = {1} s and was terminated: {2}",
                    OutputConventions.ResourceTag, options.TimeoutSeconds, command.Length > 200 ? command.Substring(0, 200) + "..." : command);
                lock (sync) { stderr.AppendLine(note); }
                return new OpenFoamCommandResult(ProcessExecutionGuard.TimeoutExitCode, stdout.ToString(), stderr.ToString());
            }

            return new OpenFoamCommandResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }

        private static string ExpandUnixHome(string path, string? homeOverride)
        {
            if (path.StartsWith("~/", StringComparison.Ordinal))
            {
                string home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                    return $"{home.TrimEnd('/', '\\').Replace('\\', '/')}/{path.Substring(2)}";
            }
            return path;
        }

        private static string EscapeDoubleQuoted(string value)
            => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
