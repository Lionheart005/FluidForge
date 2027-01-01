using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FluidForge.Core
{
    /// <summary>
    /// Outcome of compacting a single variant's solver artifacts.
    /// </summary>
    public sealed record CompactionResult(
        bool Succeeded,
        string ArtifactKey,
        long BytesFreed,
        string Message,
        string? ArchivePath = null);

    /// <summary>
    /// Solver-specific lossless artifact compactor (implemented in solver layers, invoked by Core via interface).
    /// </summary>
    public interface ISolverArtifactCompactor
    {
        string ArtifactKey { get; }
        CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false);
    }

    /// <summary>
    /// Tracks variants pinned against pruning by downstream stages (e.g. FineVerification, FEA, post-processing).
    /// </summary>
    public interface IArtifactPinRegistry
    {
        int DownstreamRequiredTopK { get; set; }
        void Pin(int iteration, int variant, string reason);
        void Unpin(int iteration, int variant);
        bool IsPinned(ModelRecord record);
        bool IsPinned(int iteration, int variant);
    }

    /// <summary>
    /// Default in-memory implementation of <see cref="IArtifactPinRegistry"/>.
    /// </summary>
    public sealed class ArtifactPinRegistry : IArtifactPinRegistry
    {
        private readonly Dictionary<(int Iteration, int Variant), string> _pins = new();

        public int DownstreamRequiredTopK { get; set; }

        public void Pin(int iteration, int variant, string reason)
            => _pins[(iteration, variant)] = reason ?? string.Empty;

        public void Unpin(int iteration, int variant)
            => _pins.Remove((iteration, variant));

        public bool IsPinned(ModelRecord record)
            => record != null && _pins.ContainsKey((record.Iteration, record.Variant));

        public bool IsPinned(int iteration, int variant)
            => _pins.ContainsKey((iteration, variant));
    }

    /// <summary>
    /// Summary returned by <see cref="ArtifactJanitor.Prune"/> or <see cref="ArtifactJanitor.PruneDirectory"/>.
    /// </summary>
    public sealed record JanitorReport(
        int VariantsScanned,
        int VariantsProtected,
        int VariantsPruned,
        int VariantsCompacted,
        long BytesFreed,
        bool DryRun,
        IReadOnlyList<string> PlannedOrDeletedPaths,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// Solver-agnostic lifecycle janitor protecting Pareto fronts, Top-K champions, control runs, pinned records,
    /// and all lightweight metadata/STLs while pruning dominated heavy solver directories.
    /// </summary>
    public static class ArtifactJanitor
    {
        private static readonly string[] HeavyDirPrefixes =
        {
            "OpenFoamCase_",
            "GmshMesh_",
            "Su2_",
            "Su2Case_",
            "FemCase_"
        };

        private static readonly HashSet<string> ProtectedTopLevelNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "results.csv",
            "run-journal.jsonl",
            "effective-config.json",
            "run-info.json",
            OutputConventions.DatasetManifestFileName,
            "source_snapshot",
            "analysis",
            "error_logs",
            "pareto"
        };

        private static readonly string[] LightweightDatasetExtensions =
        {
            ".vdb",
            ".npz",
            ".vtu",
            ".vtp"
        };

        private static readonly Regex GenVarRegex = new(
            @"Gen(?<iter>\d+)_Var(?<var>\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static HashSet<(int Iteration, int Variant)> ComputeProtectedSet(
            IReadOnlyList<ModelRecord> history,
            StorageConfig storage,
            IArtifactPinRegistry? pinRegistry = null)
        {
            var protectedSet = new HashSet<(int, int)>();
            if (history == null || history.Count == 0)
                return protectedSet;

            string policy = (storage?.KeepHeavyArtifacts ?? "All").Trim();

            // Always protect control runs and pinned records regardless of policy
            foreach (ModelRecord r in history)
            {
                if (r.Variant == SurrogateTrainingSet.ControlRunVariant || (pinRegistry?.IsPinned(r) ?? false))
                    protectedSet.Add((r.Iteration, r.Variant));
            }

            if (string.Equals(policy, "All", StringComparison.OrdinalIgnoreCase))
            {
                foreach (ModelRecord r in history)
                    protectedSet.Add((r.Iteration, r.Variant));
                return protectedSet;
            }

            if (string.Equals(policy, "None", StringComparison.OrdinalIgnoreCase))
                return protectedSet;

            if (string.Equals(policy, "ChampionOnly", StringComparison.OrdinalIgnoreCase))
            {
                ModelRecord? best = WorkflowController.SelectBestRecord(history);
                if (best != null)
                    protectedSet.Add((best.Iteration, best.Variant));
                return protectedSet;
            }

            // Default structured policy: "ParetoAndTopK"
            if (history.Any(r => r.Objectives.Count >= 2))
            {
                bool[] paretoMask = ParetoFrontCalculator.ComputeParetoMask(history);
                for (int i = 0; i < history.Count; i++)
                {
                    if (paretoMask[i])
                        protectedSet.Add((history[i].Iteration, history[i].Variant));
                }
            }

            int topK = Math.Max(Math.Max(0, storage?.KeepTopK ?? 5), pinRegistry?.DownstreamRequiredTopK ?? 0);
            if (topK > 0)
            {
                var ranked = history
                    .Where(r => !r.SimulationFailed && !r.Disqualified && float.IsFinite(r.Fitness))
                    .OrderByDescending(r => r.Feasible)
                    .ThenByDescending(r => r.Fitness)
                    .Take(topK);
                foreach (ModelRecord r in ranked)
                    protectedSet.Add((r.Iteration, r.Variant));
            }

            return protectedSet;
        }

        public static List<CompactionResult> CompactVariant(
            ModelRecord record,
            StorageConfig storage,
            IEnumerable<ISolverArtifactCompactor> compactors,
            bool dryRun = false)
        {
            var results = new List<CompactionResult>();
            if (record == null || storage == null || compactors == null)
                return results;

            string mode = (storage.CompactionMode ?? "Off").Trim();
            if (string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                return results;

            var compactedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ISolverArtifactCompactor compactor in compactors)
            {
                bool ranPrimary = false;
                if (record.Artifacts.TryGetValue(compactor.ArtifactKey, out string? primaryDir)
                    && !string.IsNullOrWhiteSpace(primaryDir))
                {
                    string normalizedPrimary = Path.GetFullPath(primaryDir);
                    if (compactedDirs.Add(normalizedPrimary))
                    {
                        ranPrimary = true;
                        try
                        {
                            results.Add(compactor.Compact(record, storage, dryRun));
                        }
                        catch (Exception ex)
                        {
                            results.Add(new CompactionResult(false, compactor.ArtifactKey, 0, $"Compaction error: {ex.Message}"));
                        }
                    }
                }

                var stageCaseArtifacts = record.Artifacts
                    .Where(kvp => kvp.Key.StartsWith(OutputConventions.CaseArtifactPrefix, StringComparison.OrdinalIgnoreCase)
                                  && !string.IsNullOrWhiteSpace(kvp.Value))
                    .ToList();

                if (!ranPrimary && stageCaseArtifacts.Count == 0)
                {
                    try
                    {
                        results.Add(compactor.Compact(record, storage, dryRun));
                    }
                    catch (Exception ex)
                    {
                        results.Add(new CompactionResult(false, compactor.ArtifactKey, 0, $"Compaction error: {ex.Message}"));
                    }
                }

                foreach (KeyValuePair<string, string> stageCase in stageCaseArtifacts)
                {
                    string normalizedStageDir = Path.GetFullPath(stageCase.Value);
                    if (!compactedDirs.Add(normalizedStageDir))
                        continue;

                    var stageCopy = new ModelRecord
                    {
                        Iteration = record.Iteration,
                        Variant = record.Variant,
                        MeshPath = stageCase.Value,
                        Artifacts = new Dictionary<string, string>(record.Artifacts, StringComparer.OrdinalIgnoreCase)
                    };
                    stageCopy.Artifacts[compactor.ArtifactKey] = stageCase.Value;

                    try
                    {
                        results.Add(compactor.Compact(stageCopy, storage, dryRun));
                    }
                    catch (Exception ex)
                    {
                        results.Add(new CompactionResult(false, stageCase.Key, 0, $"Compaction error: {ex.Message}"));
                    }
                }
            }

            return results;
        }

        public static JanitorReport Prune(
            string workingDirectory,
            IReadOnlyList<ModelRecord> history,
            StorageConfig storage,
            IArtifactPinRegistry? pinRegistry = null,
            bool dryRun = false)
        {
            var deleted = new List<string>();
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory) || history == null || history.Count == 0)
            {
                return new JanitorReport(0, 0, 0, 0, 0, dryRun, deleted, warnings);
            }

            HashSet<(int Iteration, int Variant)> protectedSet = ComputeProtectedSet(history, storage, pinRegistry);
            long totalBytes = 0;
            int prunedVariants = 0;

            string fullWorkDir = Path.GetFullPath(workingDirectory);
            bool protectStls = storage.KeepAllStls || storage.ExportDatasetManifest;

            foreach (ModelRecord record in history)
            {
                if (protectedSet.Contains((record.Iteration, record.Variant)))
                    continue;

                var candidatePaths = CollectHeavyPathsForRecord(fullWorkDir, record, protectStls);
                bool variantHadPruned = false;

                foreach (string path in candidatePaths)
                {
                    if (!IsSafeToPrune(fullWorkDir, path, protectStls))
                        continue;

                    if (Directory.Exists(path) && IsFemCaseDirectory(path))
                    {
                        // WP 7.5-FEM.1: FEM case folders keep their lightweight metadata (fem_summary.json, mesh_meta.json),
                        // STLs (KeepAllStls / dataset) and job.vtu (ExportDatasetManifest); heavy mesh.inp/job.vtu/raw files go.
                        foreach (string file in CollectFemCaseHeavyFiles(path, protectStls, storage.ExportDatasetManifest))
                        {
                            long fileBytes = new FileInfo(file).Length;
                            deleted.Add(file);
                            totalBytes += fileBytes;
                            variantHadPruned = true;
                            if (!dryRun)
                            {
                                try { File.Delete(file); }
                                catch (Exception ex) { warnings.Add($"Failed to delete file '{file}': {ex.Message}"); }
                            }
                        }
                    }
                    else if (Directory.Exists(path))
                    {
                        long dirBytes = MeasureDirectoryBytes(path);
                        deleted.Add(path);
                        totalBytes += dirBytes;
                        variantHadPruned = true;
                        if (!dryRun)
                        {
                            try { Directory.Delete(path, recursive: true); }
                            catch (Exception ex) { warnings.Add($"Failed to delete directory '{path}': {ex.Message}"); }
                        }
                    }
                    else if (File.Exists(path))
                    {
                        long fileBytes = new FileInfo(path).Length;
                        deleted.Add(path);
                        totalBytes += fileBytes;
                        variantHadPruned = true;
                        if (!dryRun)
                        {
                            try { File.Delete(path); }
                            catch (Exception ex) { warnings.Add($"Failed to delete file '{path}': {ex.Message}"); }
                        }
                    }
                }

                if (variantHadPruned)
                    prunedVariants++;
            }

            return new JanitorReport(
                VariantsScanned: history.Count,
                VariantsProtected: protectedSet.Count,
                VariantsPruned: prunedVariants,
                VariantsCompacted: 0,
                BytesFreed: totalBytes,
                DryRun: dryRun,
                PlannedOrDeletedPaths: deleted,
                Warnings: warnings);
        }

        /// <summary>
        /// Standalone directory compaction and/or pruning for CLI <c>--compact</c> / <c>--prune [--dry-run]</c>.
        /// </summary>
        public static JanitorReport PruneDirectory(
            string resultsDir,
            StorageConfig storage,
            IEnumerable<ISolverArtifactCompactor>? compactors = null,
            bool compactOnly = false,
            bool dryRun = false)
        {
            var deleted = new List<string>();
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(resultsDir) || !Directory.Exists(resultsDir))
            {
                warnings.Add($"Results directory not found: '{resultsDir}'.");
                return new JanitorReport(0, 0, 0, 0, 0, dryRun, deleted, warnings);
            }

            List<ModelRecord> history = LoadRecordsFromResultsDir(resultsDir);
            long totalBytes = 0;
            int compactedCount = 0;

            if (compactors != null && !string.Equals((storage.CompactionMode ?? "Off").Trim(), "Off", StringComparison.OrdinalIgnoreCase))
            {
                var compactorList = compactors.ToList();
                foreach (ModelRecord record in history)
                {
                    foreach (CompactionResult cr in CompactVariant(record, storage, compactorList, dryRun))
                    {
                        if (cr.Succeeded && cr.BytesFreed > 0)
                        {
                            compactedCount++;
                            totalBytes += cr.BytesFreed;
                            if (!string.IsNullOrWhiteSpace(cr.ArchivePath))
                                deleted.Add(cr.ArchivePath);
                        }
                        else if (!cr.Succeeded && !string.IsNullOrWhiteSpace(cr.Message))
                        {
                            warnings.Add($"Gen{record.Iteration}_Var{record.Variant} ({cr.ArtifactKey}): {cr.Message}");
                        }
                    }
                }
            }

            if (compactOnly)
            {
                return new JanitorReport(history.Count, history.Count, 0, compactedCount, totalBytes, dryRun, deleted, warnings);
            }

            JanitorReport pruneReport = Prune(resultsDir, history, storage, pinRegistry: null, dryRun: dryRun);
            deleted.AddRange(pruneReport.PlannedOrDeletedPaths);
            warnings.AddRange(pruneReport.Warnings);

            return new JanitorReport(
                VariantsScanned: Math.Max(history.Count, pruneReport.VariantsScanned),
                VariantsProtected: pruneReport.VariantsProtected,
                VariantsPruned: pruneReport.VariantsPruned,
                VariantsCompacted: compactedCount,
                BytesFreed: totalBytes + pruneReport.BytesFreed,
                DryRun: dryRun,
                PlannedOrDeletedPaths: deleted,
                Warnings: warnings);
        }

        public static long MeasureDirectoryBytes(string dirPath)
        {
            if (!Directory.Exists(dirPath)) return 0;
            long sum = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    try { sum += new FileInfo(file).Length; } catch { }
                }
            }
            catch { }
            return sum;
        }

        /// <summary>FEM case files that survive pruning of an unprotected variant (lightweight metadata).</summary>
        private static readonly string[] FemCaseMetadataExtensions = { ".json", ".csv", ".jsonl" };

        /// <summary>A <c>FemCase_*</c> directory or any solver folder carrying a <c>fem_summary.json</c>.</summary>
        internal static bool IsFemCaseDirectory(string dir)
            => Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)).StartsWith("FemCase_", StringComparison.OrdinalIgnoreCase)
               || File.Exists(Path.Combine(dir, "fem_summary.json"));

        /// <summary>
        /// Heavy files of an unprotected FEM case folder (recursive, sorted): everything except <c>*.json</c>/<c>*.csv</c>
        /// metadata (<c>fem_summary.json</c>, <c>mesh_meta.json</c>), STLs when <paramref name="protectStls"/>, and
        /// <c>.vtu</c> fields when <paramref name="exportDatasetManifest"/>.
        /// </summary>
        internal static List<string> CollectFemCaseHeavyFiles(string caseDir, bool protectStls, bool exportDatasetManifest)
        {
            var files = new List<string>();
            foreach (string file in Directory.EnumerateFiles(caseDir, "*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (FemCaseMetadataExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase))) continue;
                if (protectStls && string.Equals(ext, ".stl", StringComparison.OrdinalIgnoreCase)) continue;
                if (exportDatasetManifest && LightweightDatasetExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase))) continue;
                files.Add(Path.GetFullPath(file));
            }
            files.Sort(StringComparer.Ordinal);
            return files;
        }

        private static bool IsLightweightDatasetArtifactKey(string key)
            => string.Equals(key, "Geometry", StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.GeometryArtifactPrefix, StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.FieldArtifactPrefix, StringComparison.OrdinalIgnoreCase)
               || key.StartsWith(OutputConventions.ZonesArtifactPrefix, StringComparison.OrdinalIgnoreCase);

        private static bool IsLightweightDatasetFile(string path, bool protectStls)
        {
            if (protectStls && path.EndsWith(".stl", StringComparison.OrdinalIgnoreCase))
                return true;

            return LightweightDatasetExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        }

        private static HashSet<string> CollectHeavyPathsForRecord(string workDir, ModelRecord record, bool protectStls)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string suffix = $"Gen{record.Iteration}_Var{record.Variant}";

            foreach (KeyValuePair<string, string> kvp in record.Artifacts)
            {
                if (string.IsNullOrWhiteSpace(kvp.Value)) continue;
                if (IsLightweightDatasetArtifactKey(kvp.Key)) continue;
                if (IsLightweightDatasetFile(kvp.Value, protectStls)) continue;
                if (Directory.Exists(kvp.Value))
                    paths.Add(Path.GetFullPath(kvp.Value));
            }

            foreach (string dir in Directory.EnumerateDirectories(workDir))
            {
                string name = Path.GetFileName(dir);
                if (!HeavyDirPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (name.Contains(suffix, StringComparison.OrdinalIgnoreCase))
                    paths.Add(Path.GetFullPath(dir));
            }

            return paths;
        }

        private static bool IsSafeToPrune(string fullWorkDir, string candidatePath, bool protectStls)
        {
            string fullCand = Path.GetFullPath(candidatePath);
            if (!fullCand.StartsWith(fullWorkDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullCand.TrimEnd(Path.DirectorySeparatorChar), fullWorkDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return false;

            string rel = Path.GetRelativePath(fullWorkDir, fullCand);
            string topSegment = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (ProtectedTopLevelNames.Contains(topSegment))
                return false;

            if (IsLightweightDatasetFile(fullCand, protectStls))
                return false;

            return true;
        }

        private static List<ModelRecord> LoadRecordsFromResultsDir(string resultsDir)
        {
            var recordsByKey = new Dictionary<(int Iter, int Var), ModelRecord>();

            string csvPath = Path.Combine(resultsDir, "results.csv");
            if (File.Exists(csvPath))
            {
                string[] lines = File.ReadAllLines(csvPath);
                if (lines.Length >= 2)
                {
                    char sep = lines[0].Contains(';') ? ';' : ',';
                    string[] headers = lines[0].Split(sep);
                    int iterCol = Array.FindIndex(headers, h => h.Trim().Equals("Iteration", StringComparison.OrdinalIgnoreCase));
                    int varCol = Array.FindIndex(headers, h => h.Trim().Equals("Variant", StringComparison.OrdinalIgnoreCase));
                    int fitCol = Array.FindIndex(headers, h => h.Trim().Equals("Fitness", StringComparison.OrdinalIgnoreCase));
                    int failCol = Array.FindIndex(headers, h => h.Trim().Equals("SimulationFailed", StringComparison.OrdinalIgnoreCase));

                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(lines[i])) continue;
                        string[] cols = lines[i].Split(sep);
                        if (iterCol < 0 || varCol < 0 || iterCol >= cols.Length || varCol >= cols.Length) continue;
                        if (!int.TryParse(cols[iterCol].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int it)) continue;
                        if (!int.TryParse(cols[varCol].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int vr)) continue;

                        float fit = fitCol >= 0 && fitCol < cols.Length && float.TryParse(cols[fitCol].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)
                            ? fv : float.NaN;
                        bool failed = failCol >= 0 && failCol < cols.Length && bool.TryParse(cols[failCol].Trim(), out bool fl) && fl;

                        recordsByKey[(it, vr)] = new ModelRecord
                        {
                            Iteration = it,
                            Variant = vr,
                            Fitness = fit,
                            SimulationFailed = failed,
                            Feasible = !failed
                        };
                    }
                }
            }

            // Also attach any OpenFoamCase_Gen*_Var* directories discovered on disk
            foreach (string dir in Directory.EnumerateDirectories(resultsDir))
            {
                string name = Path.GetFileName(dir);
                Match m = GenVarRegex.Match(name);
                if (!m.Success) continue;
                int it = int.Parse(m.Groups["iter"].Value, CultureInfo.InvariantCulture);
                int vr = int.Parse(m.Groups["var"].Value, CultureInfo.InvariantCulture);
                if (!recordsByKey.TryGetValue((it, vr), out ModelRecord? rec))
                {
                    rec = new ModelRecord { Iteration = it, Variant = vr, Fitness = 0f, Feasible = true };
                    recordsByKey[(it, vr)] = rec;
                }
                if (name.StartsWith("OpenFoamCase_", StringComparison.OrdinalIgnoreCase))
                {
                    if (!rec.Artifacts.ContainsKey("OpenFoamCase"))
                        rec.Artifacts["OpenFoamCase"] = dir;

                    int afterGenVar = m.Index + m.Length;
                    if (afterGenVar < name.Length && name[afterGenVar] == '_')
                    {
                        string stageSuffix = name.Substring(afterGenVar + 1);
                        if (!string.IsNullOrWhiteSpace(stageSuffix))
                            rec.Artifacts[$"{OutputConventions.CaseArtifactPrefix}{stageSuffix}"] = dir;
                    }
                }
            }

            return recordsByKey.Values.OrderBy(r => r.Iteration).ThenBy(r => r.Variant).ToList();
        }
    }
}
