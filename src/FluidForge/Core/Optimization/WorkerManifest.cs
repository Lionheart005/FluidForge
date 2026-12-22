using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core
{
    /// <summary>
    /// Standardized manifest describing an external FluidForge worker process
    /// (optimizer, topology, solver, or surrogate).
    /// </summary>
    public sealed class WorkerManifest
    {
        public const string CurrentSchemaVersion = "1.0";

        public static readonly IReadOnlyList<string> ValidKinds =
            new[] { "optimizer", "topology", "solver", "surrogate" };

        public static readonly IReadOnlyList<string> ValidCheckResponseStyles =
            new[] { "status_ok", "bool_ok" };

        public static readonly IReadOnlyList<string> ValidExecutionModes =
            new[] { "native", "docker", "apptainer" };

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        [JsonPropertyName("schemaVersion")]
        public string SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("protocolVersion")]
        public string ProtocolVersion { get; set; } = string.Empty;

        [JsonPropertyName("entrypoint")]
        public string Entrypoint { get; set; } = string.Empty;

        [JsonPropertyName("cli")]
        public WorkerCliSpec Cli { get; set; } = new();

        [JsonPropertyName("capabilities")]
        public List<string> Capabilities { get; set; } = new();

        [JsonPropertyName("inputs")]
        public List<string> Inputs { get; set; } = new();

        [JsonPropertyName("outputs")]
        public List<string> Outputs { get; set; } = new();

        [JsonPropertyName("hardware")]
        public WorkerHardwareSpec Hardware { get; set; } = new();

        [JsonPropertyName("dependencies")]
        public WorkerDependenciesSpec Dependencies { get; set; } = new();

        [JsonPropertyName("license")]
        public string License { get; set; } = string.Empty;

        [JsonPropertyName("execution")]
        public WorkerExecutionSpec Execution { get; set; } = new();

        /// <summary>Loads and deserializes a worker manifest JSON file.</summary>
        public static WorkerManifest LoadFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Manifest path must not be null or empty.", nameof(path));
            if (!File.Exists(path))
                throw new FileNotFoundException($"Worker manifest not found: {path}", path);

            string json = File.ReadAllText(path);
            WorkerManifest? manifest = JsonSerializer.Deserialize<WorkerManifest>(json, JsonOptions);
            if (manifest == null)
                throw new InvalidDataException($"Worker manifest deserialized to null: {path}");

            return manifest;
        }

        /// <summary>
        /// Discovers all <c>*.manifest.json</c> files recursively under <c>&lt;repoRoot&gt;/scripts</c>,
        /// ordered deterministically by relative path.
        /// </summary>
        public static IReadOnlyList<WorkerManifest> DiscoverAll(string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new ArgumentException("Repository root must not be null or empty.", nameof(repoRoot));

            string scriptsDir = Path.Combine(repoRoot, "scripts");
            if (!Directory.Exists(scriptsDir))
                return Array.Empty<WorkerManifest>();

            return Directory.EnumerateFiles(scriptsDir, "*.manifest.json", SearchOption.AllDirectories)
                .OrderBy(p => p.Replace('\\', '/'), StringComparer.Ordinal)
                .Select(LoadFromFile)
                .ToList();
        }

        /// <summary>
        /// Validates a worker manifest and returns a list of human-readable validation errors
        /// (empty list when valid). When <paramref name="repoRoot"/> is supplied, also verifies
        /// that <see cref="Entrypoint"/> exists on disk under that root.
        /// </summary>
        public static IReadOnlyList<string> Validate(WorkerManifest manifest, string? repoRoot = null)
        {
            var errors = new List<string>();
            if (manifest == null)
            {
                errors.Add("Manifest must not be null.");
                return errors;
            }

            if (string.IsNullOrWhiteSpace(manifest.SchemaVersion))
                errors.Add("schemaVersion is required.");
            else if (!string.Equals(manifest.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
                errors.Add($"schemaVersion '{manifest.SchemaVersion}' is unsupported; expected '{CurrentSchemaVersion}'.");

            if (string.IsNullOrWhiteSpace(manifest.Name))
                errors.Add("name is required.");

            if (string.IsNullOrWhiteSpace(manifest.Kind))
                errors.Add("kind is required.");
            else if (!ContainsOrdinal(ValidKinds, manifest.Kind))
                errors.Add($"kind '{manifest.Kind}' is invalid; expected one of: {string.Join(", ", ValidKinds)}.");

            if (string.IsNullOrWhiteSpace(manifest.ProtocolVersion))
                errors.Add("protocolVersion is required.");

            ValidateEntrypoint(manifest.Entrypoint, repoRoot, errors);

            if (manifest.Cli == null)
            {
                errors.Add("cli is required.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(manifest.Cli.CheckFlag))
                    errors.Add("cli.checkFlag is required.");
                if (string.IsNullOrWhiteSpace(manifest.Cli.RequestFlag))
                    errors.Add("cli.requestFlag is required.");
                if (string.IsNullOrWhiteSpace(manifest.Cli.ResponseFlag))
                    errors.Add("cli.responseFlag is required.");
                if (string.IsNullOrWhiteSpace(manifest.Cli.CheckResponseStyle))
                    errors.Add("cli.checkResponseStyle is required.");
                else if (!ContainsOrdinal(ValidCheckResponseStyles, manifest.Cli.CheckResponseStyle))
                    errors.Add($"cli.checkResponseStyle '{manifest.Cli.CheckResponseStyle}' is invalid; expected one of: {string.Join(", ", ValidCheckResponseStyles)}.");
            }

            ValidateNonEmptyStringList(manifest.Capabilities, "capabilities", errors);
            ValidateNonEmptyStringList(manifest.Inputs, "inputs", errors);
            ValidateNonEmptyStringList(manifest.Outputs, "outputs", errors);

            if (manifest.Hardware == null)
            {
                errors.Add("hardware is required.");
            }
            else
            {
                if (double.IsNaN(manifest.Hardware.MinRamGb) || double.IsInfinity(manifest.Hardware.MinRamGb) || manifest.Hardware.MinRamGb <= 0.0)
                    errors.Add($"hardware.minRamGb must be finite and > 0 (got {manifest.Hardware.MinRamGb}).");
            }

            if (manifest.Dependencies == null)
            {
                errors.Add("dependencies is required.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(manifest.Dependencies.CondaEnv))
                    errors.Add("dependencies.condaEnv is required.");
                ValidateNonEmptyStringList(manifest.Dependencies.Packages, "dependencies.packages", errors);
            }

            if (string.IsNullOrWhiteSpace(manifest.License))
                errors.Add("license is required.");

            if (manifest.Execution == null)
            {
                errors.Add("execution is required.");
            }
            else
            {
                if (manifest.Execution.Supported == null || manifest.Execution.Supported.Count == 0)
                {
                    errors.Add("execution.supported must contain at least one entry.");
                }
                else
                {
                    for (int i = 0; i < manifest.Execution.Supported.Count; i++)
                    {
                        string mode = manifest.Execution.Supported[i];
                        if (string.IsNullOrWhiteSpace(mode) || !ContainsOrdinal(ValidExecutionModes, mode))
                            errors.Add($"execution.supported[{i}] '{mode}' is invalid; expected one of: {string.Join(", ", ValidExecutionModes)}.");
                    }
                }

                if (string.IsNullOrWhiteSpace(manifest.Execution.Default))
                {
                    errors.Add("execution.default is required.");
                }
                else if (!ContainsOrdinal(ValidExecutionModes, manifest.Execution.Default))
                {
                    errors.Add($"execution.default '{manifest.Execution.Default}' is invalid; expected one of: {string.Join(", ", ValidExecutionModes)}.");
                }
                else if (manifest.Execution.Supported != null && !ContainsOrdinal(manifest.Execution.Supported, manifest.Execution.Default))
                {
                    errors.Add($"execution.default '{manifest.Execution.Default}' must be listed in execution.supported.");
                }
            }

            return errors;
        }

        private static void ValidateEntrypoint(string? entrypoint, string? repoRoot, List<string> errors)
        {
            if (string.IsNullOrWhiteSpace(entrypoint))
            {
                errors.Add("entrypoint is required.");
                return;
            }

            if (entrypoint.Contains('\\'))
                errors.Add("entrypoint must use forward slashes ('/').");

            if (entrypoint.StartsWith('/') || Path.IsPathRooted(entrypoint))
                errors.Add("entrypoint must be a repository-relative path.");

            string[] segments = entrypoint.Split('/');
            if (segments.Any(s => s == ".."))
                errors.Add("entrypoint must not contain parent directory traversal ('..').");

            if (repoRoot != null)
            {
                string fullRoot = Path.GetFullPath(repoRoot);
                string candidate = Path.GetFullPath(Path.Combine(fullRoot, entrypoint.Replace('/', Path.DirectorySeparatorChar)));
                string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;

                if (!candidate.StartsWith(rootWithSep, StringComparison.Ordinal))
                    errors.Add($"entrypoint '{entrypoint}' resolves outside repoRoot.");
                else if (!File.Exists(candidate))
                    errors.Add($"entrypoint '{entrypoint}' does not exist under '{repoRoot}'.");
            }
        }

        private static void ValidateNonEmptyStringList(List<string>? values, string fieldName, List<string> errors)
        {
            if (values == null || values.Count == 0)
            {
                errors.Add($"{fieldName} must contain at least one entry.");
                return;
            }

            for (int i = 0; i < values.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(values[i]))
                    errors.Add($"{fieldName}[{i}] must not be empty or whitespace.");
            }
        }

        private static bool ContainsOrdinal(IEnumerable<string> items, string target)
            => items.Any(item => string.Equals(item, target, StringComparison.Ordinal));
    }

    /// <summary>CLI invocation flags and health-check contract for an external worker.</summary>
    public sealed class WorkerCliSpec
    {
        [JsonPropertyName("checkFlag")]
        public string CheckFlag { get; set; } = string.Empty;

        [JsonPropertyName("requestFlag")]
        public string RequestFlag { get; set; } = string.Empty;

        [JsonPropertyName("responseFlag")]
        public string ResponseFlag { get; set; } = string.Empty;

        [JsonPropertyName("supportsStdinStdout")]
        public bool SupportsStdinStdout { get; set; }

        [JsonPropertyName("checkResponseStyle")]
        public string CheckResponseStyle { get; set; } = string.Empty;
    }

    /// <summary>Hardware requirements for running an external worker.</summary>
    public sealed class WorkerHardwareSpec
    {
        [JsonPropertyName("requiresGpu")]
        public bool RequiresGpu { get; set; }

        [JsonPropertyName("cpuOnly")]
        public bool CpuOnly { get; set; }

        [JsonPropertyName("minRamGb")]
        public double MinRamGb { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }
    }

    /// <summary>Environment and package dependencies for an external worker.</summary>
    public sealed class WorkerDependenciesSpec
    {
        [JsonPropertyName("condaEnv")]
        public string CondaEnv { get; set; } = string.Empty;

        [JsonPropertyName("packages")]
        public List<string> Packages { get; set; } = new();
    }

    /// <summary>Supported and default execution backends for an external worker.</summary>
    public sealed class WorkerExecutionSpec
    {
        [JsonPropertyName("default")]
        public string Default { get; set; } = string.Empty;

        [JsonPropertyName("supported")]
        public List<string> Supported { get; set; } = new();
    }
}
