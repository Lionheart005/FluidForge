using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core.Workflow;

namespace FluidForge.Core.Specification
{
    /// <summary>
    /// Phase 6 (6A.5): builds the <see cref="SpecificationSnapshot"/> of a project deterministically from the loaded
    /// configuration (<see cref="ProjectContext.Loaded"/>) and the project folder. Never asks the project or the agent.
    /// </summary>
    public static class SpecificationFingerprinter
    {
        /// <summary>Source markers that identify a project file as evaluator code (objectives / constraints / fitness).</summary>
        private static readonly string[] EvaluatorMarkers = { "ObjectiveEvaluatorBase", "IObjectiveEvaluator", "IFitnessCalculator" };

        /// <summary>
        /// Leaf names that describe the machine, not the problem (executables, paths, parallelism). Excluded from the
        /// setup hash so moving a run to a server is not reported as a load-case change.
        /// </summary>
        private static readonly string[] MachineLeafSuffixes = { "Path", "Executable", "Cores", "Threads", "Processes", "Ranks" };

        public static SpecificationSnapshot Build(ProjectContext context, string? workflowFile = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            var snapshot = new SpecificationSnapshot();

            // Declared objectives / constraints
            if (context.Project.Objectives.Count > 0)
            {
                snapshot.ObjectivesSource = "Declared";
                snapshot.Objectives = context.Project.Objectives.Select(o => new SpecObjective
                {
                    Name = o.Name.Trim(),
                    Metric = o.Metric,
                    Direction = DeclarativeObjectiveEvaluator.TryParseDirection(o.Direction, out var d) ? d.ToString() : o.Direction,
                    Weight = o.Weight,
                    Transform = string.IsNullOrWhiteSpace(o.Transform) || o.Transform.Trim().Equals("None", StringComparison.OrdinalIgnoreCase) ? null : o.Transform.Trim()
                }).ToList();
            }
            if (context.Project.Constraints.Count > 0)
            {
                snapshot.ConstraintsSource = "Declared";
                snapshot.Constraints = context.Project.Constraints.Select(c => new SpecConstraint
                {
                    Name = c.Name.Trim(),
                    Metric = c.Metric,
                    Kind = c.AtMost.HasValue ? "AtMost" : "AtLeast",
                    Limit = c.AtMost ?? c.AtLeast ?? 0f
                }).ToList();
            }

            foreach (var (stageId, preset) in ResultGrading.ActivePresets(context.Simulation, context.Simulation.Stages))
                snapshot.Presets[stageId] = preset ?? "Custom";

            // Preset-owned keys per section (from the preset overlay) are not part of the setup hash: they are covered by
            // preset tier, gate thresholds and preset overrides.
            List<PresetDiffWriter.PresetDiffEntry> presetEntries = PresetDiffWriter.Collect(context);
            foreach (PresetDiffWriter.PresetDiffEntry e in presetEntries.Where(e => e.Status == PresetDiffWriter.StatusOverridden && !e.QualityGate))
                snapshot.PresetOverrides[$"{e.Section}|{e.Key}"] = e.EffectiveValue;

            foreach (LoadedConfiguration loaded in context.Loaded)
            {
                JsonNode? values;
                try { values = JsonSerializer.SerializeToNode(loaded.Value, loaded.Value.GetType()); }
                catch (Exception ex) when (ex is NotSupportedException || ex is JsonException) { continue; }
                if (values is not JsonObject obj) continue;

                List<(string Key, string Value)> leaves = WorkflowValidator.FlattenLeafKeys(obj, string.Empty).ToList();
                foreach (var (key, value) in leaves)
                    if (PresetDiffWriter.IsGateKey(key))
                        snapshot.GateThresholds[$"{loaded.Name}|{key}"] = value;

                bool isSolverSection = loaded.Name.Replace('\\', '/').Contains("solvers/", StringComparison.OrdinalIgnoreCase);
                if (!isSolverSection) continue;

                var presetKeys = new HashSet<string>(presetEntries.Where(e => e.Section == loaded.Name).Select(e => e.Key), StringComparer.OrdinalIgnoreCase);
                var setupLines = leaves
                    .Where(l => !presetKeys.Contains(l.Key)
                                && !WorkflowValidator.IsPresetOwnedKey(loaded.Name, l.Key)
                                && !PresetDiffWriter.IsGateKey(l.Key)
                                && !IsMachineKey(l.Key))
                    .Select(l => $"{l.Key}={l.Value}")
                    .OrderBy(l => l, StringComparer.Ordinal);
                snapshot.SetupHashes[loaded.Name] = SpecificationSnapshot.Sha256(string.Join("\n", setupLines));
            }

            // Stage gates of simulation.json (Stages[].Gate) are gate thresholds as well.
            foreach (StageConfigDto stage in context.Simulation.Stages ?? new List<StageConfigDto>())
            {
                if (stage?.Gate == null) continue;
                snapshot.GateThresholds[$"simulation.json|Stages[{stage.Id}].Gate"] =
                    JsonSerializer.SerializeToNode(stage.Gate, stage.Gate.GetType())?.ToJsonString() ?? "null";
            }

            foreach (var kv in context.Project.OptimizationTargets)
                snapshot.OptimizationTargets[kv.Key] = kv.Value;

            string? projectDirectory = context.ProjectDirectory;
            string? workflowPath = workflowFile ?? (projectDirectory == null ? null : Path.Combine(projectDirectory, "workflow.json"));
            if (workflowPath != null && File.Exists(workflowPath))
                snapshot.WorkflowHash = HashJsonFile(workflowPath);

            if (projectDirectory != null && Directory.Exists(projectDirectory))
            {
                var (evaluatorFiles, evaluatorHash, geometryHash) = HashSources(projectDirectory);
                snapshot.EvaluatorFiles = evaluatorFiles;
                snapshot.EvaluatorCodeHash = evaluatorFiles.Count == 0 ? null : evaluatorHash;
                snapshot.DesignSpaceHash = HashDesignSpace(context.Project, geometryHash);
            }
            else
            {
                snapshot.DesignSpaceHash = HashDesignSpace(context.Project, null);
            }

            snapshot.Fingerprint = snapshot.ComputeFingerprint();
            return snapshot;
        }

        private static bool IsMachineKey(string keyPath)
        {
            string leaf = keyPath.Contains('.') ? keyPath.Substring(keyPath.LastIndexOf('.') + 1) : keyPath;
            return MachineLeafSuffixes.Any(s => leaf.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                   || leaf.StartsWith("Mpi", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Hash of a JSON file's parsed content: comments and formatting do not create a new version.</summary>
        public static string HashJsonFile(string path)
        {
            try
            {
                JsonNode? node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                return SpecificationSnapshot.Sha256(node?.ToJsonString() ?? "null");
            }
            catch (JsonException)
            {
                return SpecificationSnapshot.Sha256(NormalizeText(File.ReadAllText(path)));
            }
        }

        /// <summary>
        /// Evaluator files = project <c>*.cs</c> files that implement an evaluator interface; all other sources form the
        /// geometry (design space) hash. Line endings and trailing whitespace are normalized.
        /// </summary>
        public static (List<string> EvaluatorFiles, string EvaluatorHash, string GeometryHash) HashSources(string projectDirectory)
        {
            var evaluator = new StringBuilder();
            var geometry = new StringBuilder();
            var evaluatorFiles = new List<string>();

            foreach (var (file, text, isEvaluator) in ProjectSources(projectDirectory))
            {
                StringBuilder target = isEvaluator ? evaluator : geometry;
                target.Append(file).Append('\n').Append(text).Append('\n');
                if (isEvaluator) evaluatorFiles.Add(file);
            }

            return (evaluatorFiles, SpecificationSnapshot.Sha256(evaluator.ToString()), SpecificationSnapshot.Sha256(geometry.ToString()));
        }

        /// <summary>
        /// K2 / E4: the normalized text of the evaluator files (relative path → text), exactly what
        /// <see cref="HashSources"/> hashes as evaluator code. Used to store a code diff per specification version.
        /// </summary>
        public static SortedDictionary<string, string> ReadEvaluatorSources(string projectDirectory)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (file, text, isEvaluator) in ProjectSources(projectDirectory))
                if (isEvaluator) result[file] = text;
            return result;
        }

        /// <summary>Project <c>*.cs</c> files in ordinal order (without bin/, obj/ and dot folders), normalized.</summary>
        private static IEnumerable<(string File, string Text, bool IsEvaluator)> ProjectSources(string projectDirectory)
        {
            string root = Path.GetFullPath(projectDirectory);
            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                         .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                         .Where(rel => !rel.Split('/').Any(p => p is "bin" or "obj" || p.StartsWith('.')))
                         .OrderBy(rel => rel, StringComparer.Ordinal))
            {
                string text = NormalizeText(File.ReadAllText(Path.Combine(root, file)));
                yield return (file, text, EvaluatorMarkers.Any(m => text.Contains(m, StringComparison.Ordinal)));
            }
        }

        private static string HashDesignSpace(ProjectConfig project, string? geometryHash)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            foreach (var kv in project.BaseParameters.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append("B:").Append(kv.Key).Append('=').Append(kv.Value.ToString("R", inv)).Append('\n');
            foreach (var kv in project.ParameterBounds.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append("R:").Append(kv.Key).Append('=').Append(kv.Value.Min.ToString("R", inv)).Append(',').Append(kv.Value.Max.ToString("R", inv)).Append('\n');
            foreach (var kv in project.MaxDeviations.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append("D:").Append(kv.Key).Append('=').Append(kv.Value.ToString("R", inv)).Append('\n');
            foreach (string d in project.DimensionalParameters.OrderBy(k => k, StringComparer.Ordinal)) sb.Append("L:").Append(d).Append('\n');
            sb.Append("G:").Append(geometryHash ?? "none");
            return SpecificationSnapshot.Sha256(sb.ToString());
        }

        private static string NormalizeText(string text)
            => string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd()));
    }
}
