using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace FluidForge.Solvers.Fem
{
    /// <summary>Equation solvers a CalculiX binary is linked against.</summary>
    public sealed record CalculixCapabilities(
        string ExecutablePath,
        string? Version,
        bool HasSpooles,
        bool HasPastix,
        bool HasPardiso,
        bool HasArpack);

    /// <summary>
    /// Capability probe and binary discovery for CalculiX. Capabilities are derived from the shared-library
    /// dependencies (<c>ldd</c>), never from <c>strings</c>: Ubuntu <c>ccx 2.21</c> contains the message
    /// "the PASTIX library is not linked" without linking PaStiX.
    /// </summary>
    public static class CalculixSolverCapabilities
    {
        private static readonly ConcurrentDictionary<string, CalculixCapabilities> Cache = new(StringComparer.Ordinal);
        private static readonly Regex VersionRegex = new(@"[Vv]ersion\s+(\d+(?:\.\d+)*)", RegexOptions.Compiled);

        /// <summary>Safe defaults when nothing can be probed: plain CalculiX with its default SPOOLES solver.</summary>
        internal static CalculixCapabilities Defaults(string path, string? version = null)
            => new(path, version, HasSpooles: true, HasPastix: false, HasPardiso: false, HasArpack: false);

        internal static CalculixCapabilities ParseLddOutput(string lddOutput, string executablePath = "ccx", string? version = null)
        {
            string[] resolvedLines = (lddOutput ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !l.Contains("not found", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            bool Has(string token) => resolvedLines.Any(l => l.Contains(token, StringComparison.OrdinalIgnoreCase));
            return new CalculixCapabilities(
                executablePath,
                version,
                HasSpooles: Has("libspooles"),
                HasPastix: Has("libpastix"),
                HasPardiso: Has("libpardiso") || Has("libmkl_rt") || Has("libmkl_intel") || Has("libmkl_core") || Has("libmkl_gf"),
                HasArpack: Has("libarpack"));
        }

        private static readonly Regex PardisoSymbolRegex = new(@"\bU\s+pardiso_?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// True if <c>nm -D --undefined-only</c> output imports the PARDISO entry point (<c>pardiso_</c> or
        /// <c>pardiso</c>); checked line by line, so e.g. <c>pardiso_main</c> or <c>dgemm_</c> never match.
        /// </summary>
        internal static bool HasPardisoSymbol(string nmUndefinedOutput)
            => !string.IsNullOrEmpty(nmUndefinedOutput)
               && nmUndefinedOutput.Split('\n').Any(l => PardisoSymbolRegex.IsMatch(l.TrimEnd('\r')));

        /// <summary>Parses e.g. <c>Version 2.21</c>; null if absent.</summary>
        internal static string? ParseVersion(string ccxVersionOutput)
        {
            if (string.IsNullOrWhiteSpace(ccxVersionOutput))
                return null;
            Match m = VersionRegex.Match(ccxVersionOutput);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Probes (and caches per path) the CalculiX binary via <c>ldd</c> and <c>-v</c>.</summary>
        public static CalculixCapabilities Probe(string calculixPath)
        {
            string key = string.IsNullOrWhiteSpace(calculixPath) ? "ccx" : calculixPath;
            return Cache.GetOrAdd(key, ProbeUncached);
        }

        private static CalculixCapabilities ProbeUncached(string path)
        {
            try
            {
                string? full = FindExecutable(path);
                if (full == null)
                    return Defaults(path);

                string? version = null;
                (int vrc, string vout) = RunCapture(full, "-v", 10);
                if (vrc != -1)
                    version = ParseVersion(vout);

                if (OperatingSystem.IsWindows())
                    return Defaults(full, version);

                (int rc, string ldd) = RunCapture("ldd", "\"" + full + "\"", 10);
                if (rc != 0 || string.IsNullOrWhiteSpace(ldd))
                    return Defaults(full, version);

                CalculixCapabilities parsed = ParseLddOutput(ldd, full, version);
                // MKL may be linked only for BLAS (no -DPARDISO): confirm the PARDISO entry point is imported.
                // If nm is unavailable, the ldd result stands.
                if (parsed.HasPardiso && !ldd.Contains("libpardiso", StringComparison.OrdinalIgnoreCase))
                {
                    (int nmRc, string nmOut) = RunCapture("nm", "-D --undefined-only \"" + full + "\"", 10);
                    if (nmRc == 0 && !string.IsNullOrWhiteSpace(nmOut) && !HasPardisoSymbol(nmOut))
                        parsed = parsed with { HasPardiso = false };
                }
                // ccx binaries with a statically linked SPOOLES do not list it; SPOOLES is the CalculiX default.
                return parsed with { HasSpooles = true };
            }
            catch (Exception)
            {
                return Defaults(path);
            }
        }

        /// <summary>
        /// Resolves the executable and its capabilities. Only for the bare default name <c>ccx</c> (no explicit user
        /// path) a <c>ccx_pastix</c> / <c>ccx_pardiso</c> in PATH is considered, and only if it really supports the
        /// capability; there is never a silent switch to a binary that cannot do it. With
        /// <paramref name="requireArpack"/> (eigenvalue steps *BUCKLE / *FREQUENCY) a replacement binary is only
        /// chosen if it also links ARPACK.
        /// </summary>
        public static CalculixCapabilities ResolveExecutableAndCapabilities(
            string configuredPath,
            FemEquationSolver requested,
            Func<string, CalculixCapabilities>? probe = null,
            Func<string, string?>? findOnPath = null,
            bool requireArpack = false)
        {
            string path = string.IsNullOrWhiteSpace(configuredPath) ? "ccx" : configuredPath;
            probe ??= Probe;
            findOnPath ??= FindExecutable;

            CalculixCapabilities baseCaps = probe(path);
            if (!string.Equals(path, "ccx", StringComparison.Ordinal))
                return baseCaps;

            bool wantPastix = requested is FemEquationSolver.Auto or FemEquationSolver.Pastix;
            bool wantPardiso = requested is FemEquationSolver.Auto or FemEquationSolver.Pardiso;

            if (wantPastix && !baseCaps.HasPastix && findOnPath("ccx_pastix") is { } pastixExe)
            {
                CalculixCapabilities c = probe(pastixExe);
                if (c.HasPastix && (!requireArpack || c.HasArpack))
                    return c;
            }

            if (wantPardiso && !baseCaps.HasPardiso && !(requested == FemEquationSolver.Auto && baseCaps.HasPastix)
                && findOnPath("ccx_pardiso") is { } pardisoExe)
            {
                CalculixCapabilities c = probe(pardisoExe);
                if (c.HasPardiso && (!requireArpack || c.HasArpack))
                    return c;
            }

            return baseCaps;
        }

        /// <summary>Finds an executable by explicit path or in PATH; null if not found.</summary>
        internal static string? FindExecutable(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath))
                return null;
            if (nameOrPath.Contains(Path.DirectorySeparatorChar) || nameOrPath.Contains(Path.AltDirectorySeparatorChar))
                return File.Exists(nameOrPath) ? Path.GetFullPath(nameOrPath) : null;

            string? pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathVar))
                return null;
            string[] exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
            foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string ext in exts)
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), nameOrPath + ext);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }

            return null;
        }

        /// <summary>Runs a short command; returns (-1, "") if it cannot start or times out.</summary>
        private static (int ExitCode, string Output) RunCapture(string exe, string args, int timeoutSeconds)
        {
            try
            {
                using var p = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = args,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                p.Start();
                p.StandardInput.Close();
                var errTask = p.StandardError.ReadToEndAsync();
                var outTask = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(timeoutSeconds * 1000))
                {
                    try { p.Kill(true); } catch (InvalidOperationException) { }
                    return (-1, string.Empty);
                }

                return (p.ExitCode, outTask.Result + "\n" + errTask.Result);
            }
            catch (Exception)
            {
                return (-1, string.Empty);
            }
        }
    }
}
