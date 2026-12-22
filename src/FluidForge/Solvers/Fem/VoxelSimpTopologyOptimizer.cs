using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Core.Workflow;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// JSON request payload sent to <c>scripts/topology/voxel_simp_langelaar.py</c>.
    /// </summary>
    public sealed class VoxelSimpRequest
    {
        public string? DesignEnvelopeStl { get; set; }
        public string? NonDesignStl { get; set; }
        public string? FluidVoidStl { get; set; }
        public string? KeepOutStl { get; set; }
        public string? ZonesManifestPath { get; set; }
        public VoxelSimpConfigPayload Config { get; set; } = new();
        public VoxelSimpFemPayload Fem { get; set; } = new();
    }

    /// <summary>
    /// SIMP and Langelaar overhang filter configuration block for the Python worker.
    /// </summary>
    public sealed class VoxelSimpConfigPayload
    {
        public double VoxelSizeMm { get; set; } = 2.0;
        public double TargetVolumeFraction { get; set; } = 0.35;
        public double PenaltyExponent { get; set; } = 3.0;
        /// <summary>Physical density-filter radius in mm (minimum member size ~ 2 x radius). Null: worker default 1.5 x voxel size, with a warning.</summary>
        public double? FilterRadiusMm { get; set; }
        /// <summary>Deprecated: filter radius in voxels (makes the design depend on the voxel size). Converted by the worker with a warning.</summary>
        public double? FilterRadiusVoxels { get; set; }
        public bool EnableOverhangFilter { get; set; } = true;
        /// <summary><c>Cross5</c> (Langelaar 2016 Eq. 1: element below + 4 face neighbours; 45 deg axial, 35.3 deg diagonal) or <c>Moore9</c> (54.7 deg diagonal).</summary>
        public string OverhangStencil { get; set; } = "Cross5";
        /// <summary>SIMP penalty continuation p: 1 -> PenaltyExponent in steps of 0.5.</summary>
        public bool PenaltyContinuation { get; set; } = true;
        public int ContinuationInterval { get; set; } = 10;
        /// <summary><c>None</c> or <c>Heaviside</c> (tanh projection, beta doubled up to <see cref="BetaMax"/>).</summary>
        public string Projection { get; set; } = "None";
        public double BetaMax { get; set; } = 16.0;
        public double MaxOverhangDeg { get; set; } = 45.0;
        public double[] BuildDirection { get; set; } = new[] { 0.0, 0.0, 1.0 };
        public bool SupportNonDesignOverhangs { get; set; } = true;
        public double FdmZStiffnessRatio { get; set; } = 1.0;
        public int MaxIterations { get; set; } = 60;
        public double ConvergenceTol { get; set; } = 0.01;
        public string OutputDir { get; set; } = ".";
    }

    /// <summary>
    /// Structural material and boundary-condition block forwarded from <see cref="FemOptions"/>.
    /// </summary>
    public sealed class VoxelSimpFemPayload
    {
        public double YoungsModulusMPa { get; set; } = 2000.0;
        public double PoissonsRatio { get; set; } = 0.3;
        public double DensityTonMm3 { get; set; } = 1.2e-9;
        public double[]? GravityMmS2 { get; set; }
        public List<VoxelSimpBoundaryConditionPayload> BoundaryConditions { get; set; } = new();

        /// <summary>
        /// Load cases of a multi-load optimization (objective Σ w·c). Null or empty: one load case given by
        /// <see cref="BoundaryConditions"/> and <see cref="GravityMmS2"/>; otherwise these two are ignored by the worker.
        /// </summary>
        public List<VoxelSimpLoadCasePayload>? LoadCases { get; set; }
    }

    /// <summary>
    /// One load case of a multi-load optimization. All load cases must have identical displacement supports.
    /// </summary>
    public sealed class VoxelSimpLoadCasePayload
    {
        public string Name { get; set; } = "Default";
        public double Weight { get; set; } = 1.0;
        public List<VoxelSimpBoundaryConditionPayload> BoundaryConditions { get; set; } = new();
        public double[]? GravityMmS2 { get; set; }
    }

    /// <summary>
    /// Serialized boundary condition entry consumed by the Voxel-SIMP Python worker.
    /// </summary>
    public sealed class VoxelSimpBoundaryConditionPayload
    {
        public string Zone { get; set; } = "";
        public string Type { get; set; } = "Fixed";
        public double[]? ForceN { get; set; }
        public double PressureMPa { get; set; }
        public double[]? SlideNormal { get; set; }
    }

    /// <summary>
    /// JSON response returned by <c>scripts/topology/voxel_simp_langelaar.py</c>.
    /// </summary>
    public sealed class VoxelSimpResponse
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public string? RawIsoSurfaceStlPath { get; set; }
        public string? DensityFieldVtiPath { get; set; }
        public string? DensityFieldNpzPath { get; set; }
        public Dictionary<string, JsonElement>? Metrics { get; set; }

        /// <summary>Objective Σ w·c over all load cases (N·mm); with one load case its compliance fᵀu.</summary>
        public double? Compliance { get; set; }

        /// <summary>Unweighted compliance fᵀu (N·mm) per load-case name.</summary>
        [JsonPropertyName("load_case_compliances")]
        public Dictionary<string, double>? LoadCaseCompliances { get; set; }
        public List<string>? Warnings { get; set; }
        public Dictionary<string, string>? VoxelizationPaths { get; set; }
    }

    /// <summary>
    /// Transport abstraction for executing the Voxel-SIMP topology optimization worker
    /// (subprocess JSON exchange in production, or in-memory test doubles in unit tests).
    /// </summary>
    public interface ITopologyOptimizerTransport
    {
        VoxelSimpResponse Run(
            VoxelSimpRequest request,
            ProjectContext projectContext,
            string requestFilePath,
            string responseFilePath,
            int timeoutSeconds);

        bool CheckAvailable(ProjectContext projectContext, out string details);
    }

    /// <summary>
    /// Default subprocess transport invoking <c>&lt;python&gt; scripts/topology/voxel_simp_langelaar.py --request ... --response ...</c>.
    /// </summary>
    public sealed class ProcessTopologyOptimizerTransport : ITopologyOptimizerTransport
    {
        public const string DefaultWorkerRelativePath = "scripts/topology/voxel_simp_langelaar.py";
        public const string InstallHint = "conda env create -f scripts/optimizers/environment_opt.yml";

        private static readonly JsonSerializerOptions RequestJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly JsonSerializerOptions ResponseJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string? _pythonExecutableOverride;
        private readonly string? _workerScriptOverride;

        public ProcessTopologyOptimizerTransport(
            string? pythonExecutableOverride = null,
            string? workerScriptOverride = null)
        {
            _pythonExecutableOverride = string.IsNullOrWhiteSpace(pythonExecutableOverride) ? null : pythonExecutableOverride.Trim();
            _workerScriptOverride = string.IsNullOrWhiteSpace(workerScriptOverride) ? null : workerScriptOverride.Trim();
        }

        public bool CheckAvailable(ProjectContext projectContext, out string details)
        {
            ArgumentNullException.ThrowIfNull(projectContext);

            string? python = ResolvePythonExecutable(projectContext);
            if (string.IsNullOrWhiteSpace(python))
            {
                details = $"Python executable not found for VoxelSimpLangelaar. Install via: {InstallHint}";
                return false;
            }

            string? worker = ResolveWorkerScript();
            if (string.IsNullOrWhiteSpace(worker) || !File.Exists(worker))
            {
                details = $"Voxel-SIMP worker script not found (expected '{DefaultWorkerRelativePath}').";
                return false;
            }

            try
            {
                var (exitCode, stdout, stderr) = RunProcess(python, $"\"{worker}\" --check", timeoutMs: 30_000);
                if (exitCode == 0)
                {
                    details = string.IsNullOrWhiteSpace(stdout)
                        ? $"{python} ({Path.GetFileName(worker)}) OK"
                        : stdout.Trim();
                    return true;
                }

                string errDetail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                details = $"Voxel-SIMP worker check failed (exit {exitCode}): {errDetail.Trim()}. Install/update via: {InstallHint}";
                return false;
            }
            catch (Exception ex)
            {
                details = $"Failed to execute '{python} {worker} --check': {ex.Message}. Install via: {InstallHint}";
                return false;
            }
        }

        public VoxelSimpResponse Run(
            VoxelSimpRequest request,
            ProjectContext projectContext,
            string requestFilePath,
            string responseFilePath,
            int timeoutSeconds)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(projectContext);

            string? python = ResolvePythonExecutable(projectContext);
            if (string.IsNullOrWhiteSpace(python))
            {
                throw new InvalidOperationException(
                    $"Python executable not found for topology optimizer 'VoxelSimpLangelaar'. Install via: {InstallHint}");
            }

            string? worker = ResolveWorkerScript();
            if (string.IsNullOrWhiteSpace(worker) || !File.Exists(worker))
            {
                throw new FileNotFoundException(
                    "Voxel-SIMP topology optimizer worker script not found.",
                    worker ?? DefaultWorkerRelativePath);
            }

            string? reqDir = Path.GetDirectoryName(requestFilePath);
            if (!string.IsNullOrEmpty(reqDir)) Directory.CreateDirectory(reqDir);
            string? respDir = Path.GetDirectoryName(responseFilePath);
            if (!string.IsNullOrEmpty(respDir)) Directory.CreateDirectory(respDir);

            string reqJson = JsonSerializer.Serialize(request, RequestJsonOptions);
            File.WriteAllText(requestFilePath, reqJson, new UTF8Encoding(false));
            if (File.Exists(responseFilePath)) File.Delete(responseFilePath);

            int timeoutMs = Math.Max(10, timeoutSeconds) * 1000;
            string args = $"\"{worker}\" --request \"{requestFilePath}\" --response \"{responseFilePath}\"";
            var (exitCode, stdout, stderr) = RunProcess(python, args, timeoutMs);

            if (!string.IsNullOrWhiteSpace(stderr))
            {
                foreach (string line in stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed.Contains("FutureWarning", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Contains("UserWarning", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    SimulationLog.Warning($"[TOPOPT] {trimmed}");
                }
            }

            VoxelSimpResponse? response = null;
            if (File.Exists(responseFilePath))
            {
                string respJson = File.ReadAllText(responseFilePath, Encoding.UTF8);
                response = JsonSerializer.Deserialize<VoxelSimpResponse>(respJson, ResponseJsonOptions);
            }
            else if (!string.IsNullOrWhiteSpace(stdout))
            {
                string? jsonLine = ExtractJsonPayload(stdout);
                if (jsonLine != null)
                    response = JsonSerializer.Deserialize<VoxelSimpResponse>(jsonLine, ResponseJsonOptions);
            }

            if (exitCode != 0)
            {
                string workerErr = response?.Error ?? (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                throw new InvalidOperationException(
                    $"Topology optimizer 'VoxelSimpLangelaar' failed (exit code {exitCode}): {workerErr}".Trim());
            }

            if (response == null)
            {
                throw new InvalidOperationException(
                    $"Topology optimizer 'VoxelSimpLangelaar' produced no valid response JSON at '{responseFilePath}'.");
            }

            if (!response.Ok || !string.IsNullOrWhiteSpace(response.Error))
            {
                throw new InvalidOperationException(
                    $"Topology optimizer 'VoxelSimpLangelaar' reported an error: {response.Error ?? "unknown error"}");
            }

            return response;
        }

        public string? ResolvePythonExecutable(ProjectContext projectContext)
        {
            if (!string.IsNullOrWhiteSpace(_pythonExecutableOverride))
            {
                string expanded = ExecutableResolver.ExpandHome(_pythonExecutableOverride);
                if ((expanded.Contains('/') || expanded.Contains('\\')) && File.Exists(expanded))
                    return expanded;
                return ExecutableResolver.FindInPath(expanded) ?? (File.Exists(expanded) ? expanded : null);
            }

            ExternalOptimizerConfig cfg = projectContext.Simulation.ExternalOptimizer ?? new ExternalOptimizerConfig();
            return ProcessExternalOptimizerTransport.ResolvePythonExecutable(cfg);
        }

        public string? ResolveWorkerScript()
        {
            string relOrExplicit = !string.IsNullOrWhiteSpace(_workerScriptOverride)
                ? ExecutableResolver.ExpandHome(_workerScriptOverride)
                : DefaultWorkerRelativePath;

            if (Path.IsPathRooted(relOrExplicit))
                return File.Exists(relOrExplicit) ? relOrExplicit : null;

            string normalized = relOrExplicit
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            string?[] roots =
            {
                Directory.GetCurrentDirectory(),
                ProjectPaths.ResolveRepositoryRoot(),
                AppContext.BaseDirectory
            };

            foreach (string? root in roots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                DirectoryInfo? dir = new DirectoryInfo(root);
                for (int depth = 0; depth <= 6 && dir != null; depth++)
                {
                    string candidate = Path.Combine(dir.FullName, normalized);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                    dir = dir.Parent;
                }
            }

            return null;
        }

        private static string? ExtractJsonPayload(string text)
        {
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
                return text.Substring(start, end - start + 1);
            return null;
        }

        private static (int ExitCode, string Stdout, string Stderr) RunProcess(string executable, string arguments, int timeoutMs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONWARNINGS"] = "ignore";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var process = new Process { StartInfo = psi };
            var stdoutSb = new StringBuilder();
            var stderrSb = new StringBuilder();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) stdoutSb.AppendLine(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) stderrSb.AppendLine(e.Data);
            };

            if (!process.Start())
                throw new InvalidOperationException($"Could not start process '{executable}'.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"Process '{executable} {arguments}' exceeded timeout of {timeoutMs / 1000}s.");
            }

            process.WaitForExit();
            return (process.ExitCode, stdoutSb.ToString(), stderrSb.ToString());
        }
    }

    /// <summary>
    /// Level-2 workflow topology optimization backend bridging to the Python 3D Voxel-SIMP worker
    /// with Langelaar (2016) AM overhang filter (<c>scripts/topology/voxel_simp_langelaar.py</c>).
    /// </summary>
    public sealed class VoxelSimpTopologyOptimizer : ITopologyOptimizer
    {
        public const string DefaultBackendName = "VoxelSimpLangelaar";
        public const string DesignEnvelopeArtifactKey = "geometry.design_envelope";
        public const string TopOptGeometryArtifactKey = "geometry.topopt";
        public const string SolidGeometryArtifactKey = "geometry.solid";
        public const string DensityFieldArtifactKey = "field.topopt.density";
        public const string DensityNpzArtifactKey = "field.topopt.npz";

        private readonly ITopologyOptimizerTransport _transport;
        private readonly FemOptions? _femOptionsOverride;

        public VoxelSimpTopologyOptimizer(
            ITopologyOptimizerTransport? transport = null,
            FemOptions? femOptionsOverride = null)
        {
            _transport = transport ?? new ProcessTopologyOptimizerTransport();
            _femOptionsOverride = femOptionsOverride;
        }

        public string BackendName => DefaultBackendName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { DesignEnvelopeArtifactKey };

        public IReadOnlyCollection<string> ProducedArtifacts => new[]
        {
            TopOptGeometryArtifactKey,
            SolidGeometryArtifactKey,
            DensityFieldArtifactKey
        };

        public bool CheckAvailable(ProjectContext projectContext, out string details)
            => _transport.CheckAvailable(projectContext, out details);

        public CandidateRecord Optimize(TopologyOptimizationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Candidate);
            ArgumentNullException.ThrowIfNull(request.Step);
            ArgumentNullException.ThrowIfNull(request.ProjectContext);

            CandidateRecord candidate = request.Candidate;
            WorkflowStepConfig step = request.Step;
            JsonObject? options = step.Options;

            string candidateDirName = SanitizePathSegment(
                string.IsNullOrWhiteSpace(candidate.CandidateId) ? "candidate" : candidate.CandidateId);
            string workDir = Path.Combine(request.StepWorkingDirectory, candidateDirName);
            Directory.CreateDirectory(workDir);

            // 1. Resolve FEM load case options & effective material
            FemOptions femOptions = LoadFemOptions(request.ProjectContext, step);
            foreach (string warning in femOptions.Validate())
                SimulationLog.Warning(warning);
            RejectUnsupportedLoads(femOptions);
            femOptions = femOptions.ResolveMetricLoads(candidate.Metrics, msg => SimulationLog.Detail(msg));
            bool multiLoad = femOptions.LoadCases is { Count: > 0 };
            ResolvedFemMaterial material = femOptions.Material.ResolveEffective();

            // 2. Resolve geometry & zone artifacts from candidate
            string designEnvelopeKey = GetStringOption(options, "DesignEnvelopeArtifact") ?? DesignEnvelopeArtifactKey;
            string? designEnvelopeStl = TryResolveArtifact(candidate, designEnvelopeKey)
                ?? TryResolveArtifact(candidate, OutputConventions.PrimaryGeometryArtifactKey);

            if (string.IsNullOrWhiteSpace(designEnvelopeStl))
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} VoxelSimpTopologyOptimizer could not find input geometry artifact "
                    + $"'{designEnvelopeKey}' (or fallback '{OutputConventions.PrimaryGeometryArtifactKey}') on candidate '{candidate.CandidateId}'.");
            }

            string nonDesignKey = !string.IsNullOrWhiteSpace(step.NonDesignArtifact)
                ? step.NonDesignArtifact.Trim()
                : (GetStringOption(options, "NonDesignArtifact") ?? "geometry.non_design");
            string? nonDesignStl = TryResolveArtifact(candidate, nonDesignKey);

            string fluidVoidKey = !string.IsNullOrWhiteSpace(step.FluidVoidArtifact)
                ? step.FluidVoidArtifact.Trim()
                : (GetStringOption(options, "FluidVoidArtifact") ?? "geometry.fluid_void");
            string? fluidVoidStl = TryResolveArtifact(candidate, fluidVoidKey);

            string keepOutKey = GetStringOption(options, "KeepOutArtifact") ?? "geometry.keep_out";
            string? keepOutStl = TryResolveArtifact(candidate, keepOutKey);

            string? zonesManifestPath = TryResolveArtifact(candidate, OutputConventions.ZonesManifestArtifactKey);

            // 3. Build request payload
            double[] buildDirection = ResolveBuildDirection(step.BuildDirection, options);
            double targetVolumeFraction = GetDoubleOption(options, "TargetVolumeFraction")
                ?? (step.TargetVolumeFraction > 0f ? step.TargetVolumeFraction : 0.35);
            double maxOverhangDeg = GetDoubleOption(options, "MaxOverhangDeg")
                ?? (step.MaxOverhangDeg > 0f ? step.MaxOverhangDeg : 45.0);
            int timeoutSeconds = GetIntOption(options, "TimeoutSeconds")
                ?? Math.Max(600, femOptions.TimeoutSeconds);

            var payload = new VoxelSimpRequest
            {
                DesignEnvelopeStl = designEnvelopeStl,
                NonDesignStl = nonDesignStl,
                FluidVoidStl = fluidVoidStl,
                KeepOutStl = keepOutStl,
                ZonesManifestPath = zonesManifestPath,
                Config = new VoxelSimpConfigPayload
                {
                    VoxelSizeMm = GetDoubleOption(options, "VoxelSizeMm") ?? 2.0,
                    TargetVolumeFraction = targetVolumeFraction,
                    PenaltyExponent = GetDoubleOption(options, "PenaltyExponent") ?? 3.0,
                    FilterRadiusMm = GetDoubleOption(options, "FilterRadiusMm"),
                    FilterRadiusVoxels = GetDoubleOption(options, "FilterRadiusVoxels"),
                    EnableOverhangFilter = GetBoolOption(options, "EnableOverhangFilter") ?? true,
                    OverhangStencil = GetStringOption(options, "OverhangStencil") ?? "Cross5",
                    PenaltyContinuation = GetBoolOption(options, "PenaltyContinuation") ?? true,
                    ContinuationInterval = GetIntOption(options, "ContinuationInterval") ?? 10,
                    Projection = GetStringOption(options, "Projection") ?? "None",
                    BetaMax = GetDoubleOption(options, "BetaMax") ?? 16.0,
                    MaxOverhangDeg = maxOverhangDeg,
                    BuildDirection = buildDirection,
                    SupportNonDesignOverhangs = GetBoolOption(options, "SupportNonDesignOverhangs") ?? true,
                    FdmZStiffnessRatio = GetDoubleOption(options, "FdmZStiffnessRatio") ?? 1.0,
                    MaxIterations = GetIntOption(options, "MaxIterations") ?? 60,
                    ConvergenceTol = GetDoubleOption(options, "ConvergenceTol") ?? 0.01,
                    OutputDir = workDir
                },
                Fem = new VoxelSimpFemPayload
                {
                    YoungsModulusMPa = material.YoungsModulusMPa,
                    PoissonsRatio = material.PoissonsRatio,
                    DensityTonMm3 = material.DensityTonnePerMm3,
                    GravityMmS2 = multiLoad ? null : femOptions.GravityMmS2,
                    BoundaryConditions = multiLoad ? new() : ToPayload(femOptions.BoundaryConditions),
                    LoadCases = !multiLoad ? null : femOptions.LoadCases!
                        .Select(loadCase => new VoxelSimpLoadCasePayload
                        {
                            Name = loadCase.Name,
                            Weight = loadCase.Weight,
                            BoundaryConditions = ToPayload(loadCase.BoundaryConditions),
                            GravityMmS2 = loadCase.GravityMmS2
                        })
                        .ToList()
                }
            };

            // Voxel-size guard (WP6.4): the voxel grid must resolve the thinnest non-design wall with >= 2 voxels
            double voxelSizeMm = payload.Config.VoxelSizeMm;
            double? nonDesignMinWallMm = null;
            if (!string.IsNullOrWhiteSpace(nonDesignStl) && File.Exists(nonDesignStl))
            {
                IReadOnlyList<StlTriangle> ndTris = StlWriter.ReadTriangles(nonDesignStl);
                if (ndTris.Count > 0)
                {
                    double tMin = WallThicknessEstimator.Analyze(ndTris).MinWallThicknessMm;
                    if (tMin > 0 && double.IsFinite(tMin))
                        nonDesignMinWallMm = tMin;
                }
            }
            bool voxelGuardViolated = nonDesignMinWallMm.HasValue && voxelSizeMm > 0.5 * nonDesignMinWallMm.Value + 1e-9;
            if (voxelGuardViolated)
            {
                string guard = (GetStringOption(options, "VoxelSizeGuard") ?? "Error").Trim();
                string msg = $"VoxelSizeMm = {voxelSizeMm:G4} mm cannot resolve the thinnest non-design wall "
                             + $"(t_min = {nonDesignMinWallMm!.Value:G4} mm, inward ray casting P5): VoxelSizeMm must be <= t_min / 2 = {0.5 * nonDesignMinWallMm.Value:G4} mm.";
                if (!guard.Equals("Warn", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} {msg} Reduce VoxelSizeMm, or set \"VoxelSizeGuard\": \"Warn\" for an exploration run (ResultGrade Exploration).");
                }
                SimulationLog.Warning($"[TOPOPT] [EXPLORATION] {msg}");
            }

            string requestPath = Path.Combine(workDir, "simp_request.json");
            string responsePath = Path.Combine(workDir, "simp_response.json");

            VoxelSimpResponse response = _transport.Run(
                payload,
                request.ProjectContext,
                requestPath,
                responsePath,
                timeoutSeconds);

            if (!response.Ok)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} VoxelSimpTopologyOptimizer failed for candidate '{candidate.CandidateId}': {response.Error ?? "unknown error"}");
            }

            if (string.IsNullOrWhiteSpace(response.RawIsoSurfaceStlPath))
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} VoxelSimpTopologyOptimizer returned no 'rawIsoSurfaceStlPath' for candidate '{candidate.CandidateId}'.");
            }

            // 4. Construct updated CandidateRecord preserving all upstream artifacts & metrics
            CandidateRecord output = candidate.Clone();
            output.Artifacts[TopOptGeometryArtifactKey] = response.RawIsoSurfaceStlPath;
            output.Artifacts[SolidGeometryArtifactKey] = response.RawIsoSurfaceStlPath;
            if (!string.IsNullOrWhiteSpace(response.DensityFieldVtiPath))
                output.Artifacts[DensityFieldArtifactKey] = response.DensityFieldVtiPath;
            if (!string.IsNullOrWhiteSpace(response.DensityFieldNpzPath))
                output.Artifacts[DensityNpzArtifactKey] = response.DensityFieldNpzPath;

            if (response.Metrics != null)
            {
                foreach (var kvp in response.Metrics)
                {
                    if (TryConvertMetricToFloat(kvp.Value, out float metricVal))
                        output.Metrics[kvp.Key] = metricVal;
                }
            }
            foreach (string w in response.Warnings ?? new List<string>())
                SimulationLog.Warning($"[TOPOPT] {w}");
            if (multiLoad && response.LoadCaseCompliances is { Count: > 0 } compliances)
                SimulationLog.Detail($"[TOPOPT] Compliance per load case (N·mm): {string.Join(", ", compliances.Select(kv => FormattableString.Invariant($"{kv.Key}={kv.Value:G5}")))}");
            if (response.VoxelizationPaths != null && response.VoxelizationPaths.Count > 0)
                SimulationLog.Detail($"[TOPOPT] Voxelization: {string.Join(", ", response.VoxelizationPaths.Select(kv => $"{kv.Key}={kv.Value}"))}");
            output.Metrics["TopoOpt_VoxelSizeMm"] = (float)voxelSizeMm;
            if (nonDesignMinWallMm.HasValue)
                output.Metrics["TopoOpt_NonDesignMinWallMm"] = (float)nonDesignMinWallMm.Value;
            output.Metrics["TopoOpt_VoxelSizeGuardViolated"] = voxelGuardViolated ? 1f : 0f;

            return output;
        }

        private static List<VoxelSimpBoundaryConditionPayload> ToPayload(IEnumerable<FemBoundaryConditionSpec> boundaryConditions)
            => boundaryConditions
                .Select(bc => new VoxelSimpBoundaryConditionPayload
                {
                    Zone = bc.Zone,
                    Type = bc.Type.ToString(),
                    ForceN = bc.ForceN,
                    PressureMPa = bc.PressureMPa,
                    SlideNormal = bc.SlideNormal
                })
                .ToList();

        /// <summary>
        /// The voxel model has no distributing coupling and no centrifugal load. Optimizing without them would silently
        /// produce a design for other loads than the CalculiX step checks.
        /// </summary>
        /// <remarks>
        /// Deliberately no ad-hoc RBE3 / nodal redistribution here (ISO4401 limitation #3): the message tells the user how
        /// to build a statically equivalent replacement load in a separate <c>LoadCaseRef</c> instead.
        /// </remarks>
        internal static void RejectUnsupportedLoads(FemOptions femOptions)
        {
            foreach (FemLoadCaseSpec loadCase in femOptions.GetEffectiveLoadCases())
            {
                if (loadCase.Centrifugal is { Rpm: > 0.0 })
                    throw new InvalidOperationException(BuildUnsupportedLoadMessage(loadCase.Name, null, centrifugal: true));

                FemBoundaryConditionSpec? coupling = loadCase.BoundaryConditions.Find(bc => bc.IsCoupling);
                if (coupling != null)
                    throw new InvalidOperationException(BuildUnsupportedLoadMessage(loadCase.Name, coupling, centrifugal: false));
            }
        }

        /// <summary>Actionable rejection message for a load the voxel SIMP model cannot represent.</summary>
        internal static string BuildUnsupportedLoadMessage(string? loadCaseName, FemBoundaryConditionSpec? coupling, bool centrifugal)
        {
            string caseLabel = string.IsNullOrWhiteSpace(loadCaseName) ? "(default)" : loadCaseName;
            const string Prefix = "[CONFIG] VoxelSimpTopologyOptimizer cannot represent ";
            const string RefHint = "Give the topology step its own FEM options file via the workflow step's \"LoadCaseRef\" "
                + "(e.g. \"LoadCaseRef\": \"fem_topology\" -> solvers/fem_topology.json) and keep the original load in the CalculiX check step.";

            if (centrifugal)
            {
                return Prefix + $"the 'Centrifugal' body load (load case '{caseLabel}'); only CalculiX (*DLOAD, CENTRIF) supports it. "
                    + RefHint + " In that file replace Centrifugal with a statically equivalent load: either GravityMmS2 set to the "
                    + "centripetal acceleration ω²·r at the mass centroid (ω = 2π·Rpm/60, r = radial centroid distance in mm, direction radially outward), "
                    + "or a TotalForce F = m·ω²·r on the hub/mounting zone.";
            }

            string zone = coupling?.Zone ?? "?";
            if (coupling?.Type == FemBoundaryConditionType.Moment)
            {
                return Prefix + $"the 'Moment' load on zone '{zone}' (load case '{caseLabel}'): it needs a distributing coupling (RBE3), which only CalculiX provides. "
                    + RefHint + " In that file replace the moment with a statically equivalent TotalForce couple: split the zone into two "
                    + "zones a lever arm d apart (perpendicular to the moment axis) and apply opposite TotalForce loads of magnitude F = M / d "
                    + "(e.g. M = 50 N·m = 50000 N·mm, d = 40 mm -> F = 1250 N on each zone, opposite directions).";
            }

            return Prefix + $"the 'RemoteForce' load on zone '{zone}' (load case '{caseLabel}'): it needs a distributing coupling (RBE3), which only CalculiX provides. "
                + RefHint + " In that file replace it with a TotalForce of the same ForceN directly on the zone; the transfer moment "
                + "M = r x F (r = ReferencePointMm minus zone centroid) must be added as a TotalForce couple F = M / d on two zones a lever arm d apart "
                + "(e.g. F = 1000 N at r = 30 mm -> M = 30000 N·mm; d = 60 mm -> ±500 N), or neglected only if r is small compared to the part size.";
        }

        private FemOptions LoadFemOptions(ProjectContext context, WorkflowStepConfig step)
        {
            if (_femOptionsOverride != null)
                return _femOptionsOverride;

            string rawRef = string.IsNullOrWhiteSpace(step.LoadCaseRef) ? "fem" : step.LoadCaseRef.Trim();
            string normalized = rawRef.Replace('\\', '/');
            if (normalized.StartsWith("solvers/", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring("solvers/".Length);
            if (normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(0, normalized.Length - ".json".Length);
            if (string.IsNullOrWhiteSpace(normalized))
                normalized = "fem";

            return context.LoadSolverOptions<FemOptions>(normalized);
        }

        private static string? TryResolveArtifact(CandidateRecord candidate, string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            return candidate.Artifacts.TryGetValue(key.Trim(), out string? path) && !string.IsNullOrWhiteSpace(path)
                ? path
                : null;
        }

        private static double[] ResolveBuildDirection(float[]? stepBuildDir, JsonObject? options)
        {
            if (stepBuildDir != null && stepBuildDir.Length >= 3)
                return new double[] { stepBuildDir[0], stepBuildDir[1], stepBuildDir[2] };

            if (TryGetPropertyIgnoreCase(options, "BuildDirection", out JsonNode? node) && node is JsonArray arr && arr.Count >= 3)
            {
                var vec = new double[3];
                bool ok = true;
                for (int i = 0; i < 3; i++)
                {
                    if (arr[i] is JsonValue jv && jv.TryGetValue(out double d))
                        vec[i] = d;
                    else
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return vec;
            }

            return new[] { 0.0, 0.0, 1.0 };
        }

        private static bool TryConvertMetricToFloat(JsonElement element, out float value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    if (element.TryGetDouble(out double d) && double.IsFinite(d))
                    {
                        value = (float)d;
                        return true;
                    }
                    break;
                case JsonValueKind.True:
                    value = 1f;
                    return true;
                case JsonValueKind.False:
                    value = 0f;
                    return true;
                case JsonValueKind.String:
                    if (float.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                        && float.IsFinite(parsed))
                    {
                        value = parsed;
                        return true;
                    }
                    break;
            }

            value = 0f;
            return false;
        }

        private static bool TryGetPropertyIgnoreCase(JsonObject? obj, string key, out JsonNode? value)
        {
            value = null;
            if (obj == null) return false;
            foreach (var kvp in obj)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
            return false;
        }

        private static string? GetStringOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv && jv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
            return null;
        }

        private static double? GetDoubleOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return d;
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed))
                    return parsed;
            }
            return null;
        }

        private static int? GetIntOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return (int)Math.Round(d);
                if (jv.TryGetValue(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    return parsed;
            }
            return null;
        }

        private static bool? GetBoolOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out bool b)) return b;
                if (jv.TryGetValue(out string? s) && bool.TryParse(s, out bool parsed)) return parsed;
            }
            return null;
        }

        private static string SanitizePathSegment(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? "candidate" : result;
        }
    }
}
