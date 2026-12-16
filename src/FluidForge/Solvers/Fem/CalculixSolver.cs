using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Structural FEM solver executing CalculiX (<c>ccx</c>) on a Gmsh-generated <c>mesh.inp</c>,
    /// parsing results into <c>record.PassiveParameters</c> (<c>Fem_*</c>), exporting <c>.vtu</c>,
    /// and implementing <see cref="ISolverArtifactCompactor"/> to prune raw <c>.frd/.cvg/.sta/.12d</c> files.
    /// </summary>
    public sealed class CalculixSolver : ISimulationSolver, ISolverArtifactCompactor
    {
        public const string FemCaseArtifactKey = "case.fem";
        private static readonly string[] CompactableExtensions = { ".frd", ".cvg", ".sta", ".12d" };

        private readonly FemOptions _options;
        private readonly IFemCommandRunner _runner;

        public CalculixSolver(FemOptions options, IFemCommandRunner? runner = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _runner = runner ?? ProcessFemCommandRunner.Default;
        }

        public FemOptions Options => _options;

        public string Name => "CalculiX";

        public string ArtifactKey => FemCaseArtifactKey;

        public void Solve(
            string meshPath,
            ModelRecord record,
            SimulationConfig config,
            string workingDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(meshPath);
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(config);

            if (!File.Exists(meshPath))
            {
                throw new FemSolveException($"FEM mesh file not found: '{meshPath}'.", "FemMissingMesh");
            }

            string caseDir = Path.GetDirectoryName(Path.GetFullPath(meshPath))
                             ?? throw new InvalidOperationException($"Cannot determine case directory for '{meshPath}'.");
            string metaPath = Path.Combine(caseDir, "mesh_meta.json");
            if (!File.Exists(metaPath))
            {
                throw new FemSolveException($"FEM mesh metadata not found: '{metaPath}'.", "FemMissingMeshMeta");
            }

            FemMeshMeta meta = JsonSerializer.Deserialize<FemMeshMeta>(File.ReadAllText(metaPath))
                               ?? throw new FemSolveException($"Failed to deserialize '{metaPath}'.", "FemInvalidMeshMeta");

            // Load nodes & elements from mesh.inp (needed for clamp-radius distance check and .vtu export)
            (Dictionary<int, FemNode> nodes, List<FemTetElement> elements) = ReadNodesAndElementsFromMeshInp(meshPath);

            // Generate CalculiX job.inp
            CalculixDeckGenerator.Generate(caseDir, Path.GetFileName(meshPath), _options, meta);

            // Run ccx -i job
            int threads = Math.Max(1, _options.Threads);
            var env = new Dictionary<string, string>
            {
                ["OMP_NUM_THREADS"] = threads.ToString(CultureInfo.InvariantCulture),
                ["CCX_NPROC_STIFFNESS"] = threads.ToString(CultureInfo.InvariantCulture),
                ["CCX_NPROC_EQUATION_SOLVER"] = threads.ToString(CultureInfo.InvariantCulture)
            };

            string ccxExe = string.IsNullOrWhiteSpace(_options.CalculixPath) ? "ccx" : _options.CalculixPath;
            FemCommandResult cmd = _runner.Run(ccxExe, "-i job", caseDir, env, _options.TimeoutSeconds);
            File.WriteAllText(Path.Combine(caseDir, "ccx.log"), cmd.StdOut + Environment.NewLine + cmd.StdErr);

            if (cmd.TimedOut)
            {
                throw new FemSolveException(
                    $"CalculiX timed out after {_options.TimeoutSeconds}s in '{caseDir}'.",
                    "FemTimeout");
            }

            if (cmd.ExitCode != 0)
            {
                throw new FemSolveException(
                    $"CalculiX exited with code {cmd.ExitCode}: {TruncateError(cmd.StdErr, cmd.StdOut)}",
                    "FemSolverFailed");
            }

            string frdPath = Path.Combine(caseDir, "job.frd");
            string datPath = Path.Combine(caseDir, "job.dat");
            FemParseResult parsed = CalculixResultParser.Parse(frdPath, datPath, nodes, _options, meta);

            // Optional native VTU export
            string? vtuPath = null;
            if (_options.ExportVtu)
            {
                vtuPath = Path.Combine(caseDir, "job.vtu");
                CalculixVtuWriter.Write(vtuPath, nodes, elements, parsed);
            }

            // Write summary JSON
            var summary = new
            {
                Fem_MaxVonMisesMPa = parsed.MaxVonMisesMPa,
                Fem_MaxVonMisesRawMPa = parsed.MaxVonMisesRawMPa,
                Fem_VonMisesP99MPa = parsed.VonMisesP99MPa,
                Fem_MaxDisplacementMm = parsed.MaxDisplacementMm,
                Fem_ComplianceJ = parsed.ComplianceJ,
                Fem_MassKg = parsed.MassKg,
                Fem_MinSafetyFactor = parsed.MinSafetyFactor,
                Fem_Nodes = meta.NodeCount,
                Fem_Elements = meta.ElementCount,
                Fem_MinJacobian = meta.MinJacobian,
                ExcludedStressNodeCount = parsed.ExcludedStressNodeCount
            };
            File.WriteAllText(
                Path.Combine(caseDir, "fem_summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

            // Populate ModelRecord metrics & artifacts
            record.PassiveParameters["Fem_MaxVonMisesMPa"] = (float)parsed.MaxVonMisesMPa;
            record.PassiveParameters["Fem_MaxVonMisesRawMPa"] = (float)parsed.MaxVonMisesRawMPa;
            record.PassiveParameters["Fem_VonMisesP99MPa"] = (float)parsed.VonMisesP99MPa;
            record.PassiveParameters["Fem_MaxDisplacementMm"] = (float)parsed.MaxDisplacementMm;
            record.PassiveParameters["Fem_ComplianceJ"] = (float)parsed.ComplianceJ;
            record.PassiveParameters["Fem_MassKg"] = (float)parsed.MassKg;
            record.PassiveParameters["Fem_MinSafetyFactor"] = (float)parsed.MinSafetyFactor;

            // Unprefixed short aliases so multi-stage prefixing yields e.g. FemStatic_MaxVonMisesMPa,
            // FemStatic_MassKg, and StageGate constraints can reference "MaxVonMisesMPa" directly.
            record.PassiveParameters["MaxVonMisesMPa"] = (float)parsed.MaxVonMisesMPa;
            record.PassiveParameters["MaxDisplacementMm"] = (float)parsed.MaxDisplacementMm;
            record.PassiveParameters["MassKg"] = (float)parsed.MassKg;
            record.PassiveParameters["ComplianceJ"] = (float)parsed.ComplianceJ;
            record.PassiveParameters["MinSafetyFactor"] = (float)parsed.MinSafetyFactor;

            record.Artifacts[FemCaseArtifactKey] = caseDir;
            if (!string.IsNullOrWhiteSpace(vtuPath))
                record.Artifacts["field.fem.vtu"] = vtuPath;

            // Prune raw .frd if KeepRawFrd is false and VTU was exported
            if (!_options.KeepRawFrd && _options.ExportVtu)
            {
                PruneRawFiles(caseDir, dryRun: false);
            }
        }

        public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(storage);

            string mode = (storage.CompactionMode ?? "Off").Trim();
            if (string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                return new CompactionResult(true, ArtifactKey, 0, "CompactionMode is Off.");

            if (!TryResolveCaseDirectory(record, out string caseDir))
                return new CompactionResult(true, ArtifactKey, 0, "No FEM case directory attached to record.");

            (int count, long bytesFreed) = PruneRawFiles(caseDir, dryRun);
            string verb = dryRun ? "Would free" : "Freed";
            return new CompactionResult(
                true,
                ArtifactKey,
                bytesFreed,
                $"{verb} {bytesFreed / (1024.0 * 1024.0):F2} MB ({count} raw CalculiX file(s) pruned; kept .vtu and summary).");
        }

        private static (int Count, long BytesFreed) PruneRawFiles(string caseDir, bool dryRun)
        {
            int count = 0;
            long bytesFreed = 0;
            foreach (string file in Directory.EnumerateFiles(caseDir))
            {
                string ext = Path.GetExtension(file);
                if (!CompactableExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                var info = new FileInfo(file);
                bytesFreed += info.Length;
                count++;
                if (!dryRun)
                    File.Delete(file);
            }
            return (count, bytesFreed);
        }

        private static bool TryResolveCaseDirectory(ModelRecord record, out string caseDir)
        {
            caseDir = string.Empty;
            if (record.Artifacts.TryGetValue(FemCaseArtifactKey, out string? direct)
                && !string.IsNullOrWhiteSpace(direct)
                && Directory.Exists(direct))
            {
                caseDir = direct;
                return true;
            }

            foreach (var kvp in record.Artifacts)
            {
                if (kvp.Key.StartsWith("case.", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(kvp.Value)
                    && Directory.Exists(kvp.Value)
                    && File.Exists(Path.Combine(kvp.Value, "fem_summary.json")))
                {
                    caseDir = kvp.Value;
                    return true;
                }
            }

            return false;
        }

        internal static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements) ReadNodesAndElementsFromMeshInp(string meshInpPath)
        {
            var nodes = new Dictionary<int, FemNode>();
            var elements = new List<FemTetElement>();
            string section = string.Empty;
            int currentOrder = 2;

            foreach (string rawLine in File.ReadLines(meshInpPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("**", StringComparison.Ordinal))
                    continue;

                if (line.StartsWith("*", StringComparison.Ordinal))
                {
                    if (line.StartsWith("*NODE", StringComparison.OrdinalIgnoreCase))
                    {
                        section = "NODE";
                    }
                    else if (line.StartsWith("*ELEMENT", StringComparison.OrdinalIgnoreCase))
                    {
                        section = "ELEMENT";
                        currentOrder = line.Contains("C3D4", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                    }
                    else
                    {
                        section = string.Empty;
                    }
                    continue;
                }

                string[] parts = line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (section == "NODE" && parts.Length >= 4)
                {
                    int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    double x = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    double y = double.Parse(parts[2], CultureInfo.InvariantCulture);
                    double z = double.Parse(parts[3], CultureInfo.InvariantCulture);
                    nodes[id] = new FemNode(id, x, y, z);
                }
                else if (section == "ELEMENT" && parts.Length >= 5)
                {
                    int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    int nodeCount = currentOrder == 1 ? 4 : 10;
                    if (parts.Length >= 1 + nodeCount)
                    {
                        int[] elemNodes = new int[nodeCount];
                        for (int k = 0; k < nodeCount; k++)
                            elemNodes[k] = int.Parse(parts[1 + k], CultureInfo.InvariantCulture);
                        elements.Add(new FemTetElement { Id = id, Order = currentOrder, Nodes = elemNodes });
                    }
                }
            }

            return (nodes, elements);
        }

        private static string TruncateError(string stderr, string stdout)
        {
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            combined = combined.Trim();
            return combined.Length > 600 ? combined.Substring(combined.Length - 600) : combined;
        }
    }
}
