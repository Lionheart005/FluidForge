using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FluidForge.Core
{
    /// <summary>
    /// Resolves paths to external executables (SU2, Gmsh, MPI).
    /// Supports tilde expansion (~/), PATH lookup, and fallback to standard installation paths.
    /// </summary>
    public static class ExecutableResolver
    {
        /// <summary>
        /// Resolves a configured executable path or command name.
        /// </summary>
        /// <param name="configuredPath">The path or command name read from configuration.</param>
        /// <param name="toolKind">Optional tool kind ("gmsh", "su2", "mpi"). Derived from the name if null.</param>
        /// <param name="output">Optional writer for fallback log messages (defaults to Console.Out).</param>
        /// <param name="homeOverride">For tests only: overrides the user home directory.</param>
        /// <returns>The resolved executable path or command.</returns>
        public static string Resolve(string configuredPath, string? toolKind = null, TextWriter? output = null, string? homeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
                return configuredPath;

            string expanded = ExpandHome(configuredPath);
            string home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // MPI: The official SU2 binary is built with MPICH; under OpenMPI each rank spawns an
            // independent serial copy. For bare "mpirun" or "mpiexec", prefer the MPICH environment
            // if present before falling back to PATH. Explicit paths are left untouched.
            if (IsBareMpiName(toolKind, expanded))
            {
                string mpich = MpichMpiexec(home);
                if (File.Exists(mpich))
                {
                    (output ?? Console.Out).WriteLine($"[RESOLVER] '{configuredPath}' -> MPICH environment: {mpich}");
                    return mpich;
                }
            }

            // 1. If the path contains directory separators and exists on disk -> return directly
            bool hasPathSeparators = expanded.Contains('/') || expanded.Contains('\\');
            if (hasPathSeparators && File.Exists(expanded))
            {
                return expanded;
            }

            // 2. If the command is found in PATH -> return expanded
            if (FindInPath(expanded) != null)
            {
                return expanded;
            }

            // 3. Fallback locations under ~ are searched ONLY when the configured value is the tool's
            //    default bare name (gmsh, SU2_CFD, mpirun/mpiexec, ccx). An explicit name or path that
            //    does not exist (typo, missing custom build) is returned unchanged so that execution fails
            //    with a clear "[CONFIG] Tool not found" instead of silently running a different binary
            //    (which would also record the wrong tool version in run-info.json).
            string toolIdentifier = toolKind ?? configuredPath;
            string[]? candidates = IsDefaultBareName(toolIdentifier, expanded)
                ? GetToolCandidates(toolIdentifier, home)
                : null;

            if (candidates != null)
            {
                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        var writer = output ?? Console.Out;
                        writer.WriteLine($"[RESOLVER] '{configuredPath}' not found in PATH -> using fallback: {candidate}");
                        return candidate;
                    }
                }
            }

            // 4. If none exists (e.g., on Windows or in unit tests with dummy names), return expanded unchanged
            return expanded;
        }

        /// <summary>
        /// Expands a leading ~/ or ~\ to the user's home directory.
        /// </summary>
        public static string ExpandHome(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;

            if (path == "~")
            {
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            if (path.StartsWith("~/") || path.StartsWith("~\\"))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string rest = path.Substring(2)
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                return Path.Combine(home, rest);
            }

            return path;
        }

        /// <summary>
        /// Checks whether a command exists in any directory of the PATH environment variable.
        /// </summary>
        public static string? FindInPath(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;

            // If a full path was already provided and exists:
            if ((command.Contains('/') || command.Contains('\\')) && File.Exists(command))
            {
                return command;
            }

            string filename = Path.GetFileName(command);
            if (string.IsNullOrEmpty(filename)) return null;

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;

            string[] dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            string[] extensions = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (Environment.GetEnvironmentVariable("PATHEXT")?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? new[] { ".exe", ".cmd", ".bat" })
                : new[] { "" };

            foreach (string dir in dirs)
            {
                string baseCandidate = Path.Combine(dir.Trim(), filename);
                if (File.Exists(baseCandidate)) return baseCandidate;

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !Path.HasExtension(filename))
                {
                    foreach (string ext in extensions)
                    {
                        string extWithDot = ext.StartsWith('.') ? ext : "." + ext;
                        string withExt = baseCandidate + extWithDot;
                        if (File.Exists(withExt)) return withExt;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// True when <paramref name="expanded"/> is the default bare command name of the tool identified by
        /// <paramref name="toolIdentifier"/> (<c>gmsh</c>, <c>SU2_CFD</c>, <c>mpirun</c>/<c>mpiexec</c>, <c>ccx</c>).
        /// Only then may the resolver substitute a fallback installation.
        /// </summary>
        public static bool IsDefaultBareName(string? toolIdentifier, string? expanded)
        {
            if (string.IsNullOrWhiteSpace(expanded)) return false;
            string value = expanded.Trim();
            if (value.Contains('/') || value.Contains('\\')) return false;

            string kind = (toolIdentifier ?? value).Trim().ToLowerInvariant();
            string[] defaults = kind switch
            {
                "gmsh" => new[] { "gmsh" },
                "su2" or "su2_cfd" => new[] { "SU2_CFD" },
                "mpi" or "mpirun" or "mpiexec" => new[] { "mpirun", "mpiexec" },
                "ccx" or "calculix" => new[] { "ccx" },
                _ => Array.Empty<string>()
            };

            foreach (string d in defaults)
            {
                if (string.Equals(value, d, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Returns a <c>[CONFIG] Tool not found</c> message when <paramref name="configuredPath"/> cannot be
        /// resolved to an executable (neither an existing path, nor on PATH, nor a fallback for a default name);
        /// otherwise <c>null</c>.
        /// </summary>
        public static string? DescribeMissingTool(string? configuredPath, string? toolKind = null, string? homeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(configuredPath)) return null;
            string resolved = Resolve(configuredPath, toolKind, TextWriter.Null, homeOverride);
            bool exists = (resolved.Contains('/') || resolved.Contains('\\')) ? File.Exists(resolved) : FindInPath(resolved) != null;
            return exists ? null : $"[CONFIG] Tool not found: {configuredPath}";
        }

        private static string MpichMpiexec(string home) => Path.Combine(home, "miniconda", "envs", "mpich", "bin", "mpiexec");

        private static bool IsBareMpiName(string? toolKind, string expanded)
        {
            if (!string.Equals(toolKind, "mpi", StringComparison.OrdinalIgnoreCase)) return false;
            return string.Equals(expanded, "mpirun", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(expanded, "mpiexec", StringComparison.OrdinalIgnoreCase);
        }

        private static string[]? GetToolCandidates(string identifier, string home)
        {
            string idLower = identifier.ToLowerInvariant();
            if (idLower == "gmsh" || idLower.Contains("gmsh"))
            {
                return new[]
                {
                    Path.Combine(home, "software", "gmsh-4.11.1-Linux64", "bin", "gmsh"),
                    Path.Combine(home, "software", "bin", "gmsh"),
                    Path.Combine(home, "miniconda", "bin", "gmsh")
                };
            }
            if (idLower == "su2" || idLower.Contains("su2"))
            {
                return new[]
                {
                    Path.Combine(home, "software", "bin", "SU2_CFD"),
                    Path.Combine(home, "miniconda", "bin", "SU2_CFD")
                };
            }
            if (idLower == "mpi" || idLower.Contains("mpi"))
            {
                return new[]
                {
                    Path.Combine(home, "miniconda", "envs", "mpich", "bin", "mpiexec"),
                    Path.Combine(home, "miniconda", "bin", "mpirun"),
                    Path.Combine(home, "software", "bin", "mpirun")
                };
            }
            return null;
        }
    }
}
