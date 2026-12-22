using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Lossless post-variant compactor for OpenFOAM case directories (<c>DeleteProcessors</c> and
    /// <c>CompactVtkArchive</c>) with strict reconstructed-time and archive-verification guards.
    /// </summary>
    public sealed class OpenFoamArtifactCompactor : ISolverArtifactCompactor
    {
        public const string OpenFoamCaseArtifactKey = "OpenFoamCase";
        public const string OpenFoamArchiveArtifactKey = "OpenFoamArchive";

        public string ArtifactKey => OpenFoamCaseArtifactKey;

        /// <summary>Optional test hook to simulate failed archive verification.</summary>
        internal Func<string, bool>? ArchiveVerifierOverride { get; set; }

        public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(storage);

            string mode = (storage.CompactionMode ?? "Off").Trim();
            if (string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                return new CompactionResult(true, ArtifactKey, 0, "CompactionMode is Off.");

            if (!TryResolveCaseDirectory(record, out string caseDir))
                return new CompactionResult(true, ArtifactKey, 0, "No OpenFOAM case directory attached to record.");

            if (string.Equals(mode, "DeleteProcessors", StringComparison.OrdinalIgnoreCase))
                return RunDeleteProcessors(caseDir, dryRun);

            if (string.Equals(mode, "CompactVtkArchive", StringComparison.OrdinalIgnoreCase))
                return RunCompactVtkArchive(caseDir, record, storage.VerifyArchiveBeforeDelete, dryRun);

            return new CompactionResult(false, ArtifactKey, 0, $"Unknown CompactionMode '{mode}'.");
        }

        private CompactionResult RunDeleteProcessors(string caseDir, bool dryRun)
        {
            var processorDirs = Directory.EnumerateDirectories(caseDir, "processor*").ToList();
            var topTimeDirs = FindPositiveNumericTimeDirs(caseDir);

            double latestProcessorTime = 0.0;
            foreach (string procDir in processorDirs)
            {
                foreach (var (t, _) in FindPositiveNumericTimeDirs(procDir))
                {
                    if (t > latestProcessorTime) latestProcessorTime = t;
                }
            }

            if (topTimeDirs.Count == 0)
            {
                return new CompactionResult(false, ArtifactKey, 0,
                    "Aborted DeleteProcessors: no reconstructed time directory (> 0) found in case root.");
            }

            var (latestReconTime, latestReconDir) = topTimeDirs[^1];
            if (!HasReconstructedFieldFiles(latestReconDir))
            {
                return new CompactionResult(false, ArtifactKey, 0,
                    $"Aborted DeleteProcessors: reconstructed time directory '{Path.GetFileName(latestReconDir)}' contains no field files.");
            }

            if (latestProcessorTime > 0.0 && latestReconTime + 1e-5 < latestProcessorTime)
            {
                return new CompactionResult(false, ArtifactKey, 0,
                    $"Aborted DeleteProcessors: latestReconstructedTime ({latestReconTime:G6}) < latestProcessorTime ({latestProcessorTime:G6}).");
            }

            long bytesFreed = 0;
            var toDelete = new List<string>();
            toDelete.AddRange(processorDirs);
            foreach (var (t, dir) in topTimeDirs)
            {
                if (t + 1e-5 < latestReconTime)
                    toDelete.Add(dir);
            }

            foreach (string dir in toDelete)
            {
                bytesFreed += ArtifactJanitor.MeasureDirectoryBytes(dir);
                if (!dryRun)
                    Directory.Delete(dir, recursive: true);
            }

            string verb = dryRun ? "Would free" : "Freed";
            return new CompactionResult(true, ArtifactKey, bytesFreed,
                $"{verb} {bytesFreed / (1024.0 * 1024.0):F2} MB ({toDelete.Count} dir(s), kept t={latestReconTime:G6}).");
        }

        private CompactionResult RunCompactVtkArchive(string caseDir, ModelRecord record, bool verifyBeforeDelete, bool dryRun)
        {
            var topTimeDirs = FindPositiveNumericTimeDirs(caseDir);
            string vtkDir = Path.Combine(caseDir, "VTK");
            bool hasVtk = Directory.Exists(vtkDir) && Directory.EnumerateFiles(vtkDir, "*", SearchOption.AllDirectories).Any();

            if (topTimeDirs.Count == 0 && !hasVtk)
            {
                return new CompactionResult(false, ArtifactKey, 0,
                    "Aborted CompactVtkArchive: neither reconstructed time directory nor VTK/ output exists.");
            }

            double latestReconTime = topTimeDirs.Count > 0 ? topTimeDirs[^1].Time : 0.0;
            string? latestReconDir = topTimeDirs.Count > 0 ? topTimeDirs[^1].Path : null;

            string archivePath = caseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".archive.zip";

            var processorDirs = Directory.EnumerateDirectories(caseDir, "processor*").ToList();
            string polyMeshDir = Path.Combine(caseDir, "constant", "polyMesh");
            var dirsToRemoveAfterArchive = new List<string>();
            dirsToRemoveAfterArchive.AddRange(processorDirs);
            foreach (var (_, dir) in topTimeDirs) dirsToRemoveAfterArchive.Add(dir);
            if (hasVtk && Directory.Exists(polyMeshDir))
                dirsToRemoveAfterArchive.Add(polyMeshDir);

            long rawBytes = dirsToRemoveAfterArchive.Sum(ArtifactJanitor.MeasureDirectoryBytes);
            if (dryRun)
            {
                return new CompactionResult(true, ArtifactKey, rawBytes,
                    $"Would archive case to '{Path.GetFileName(archivePath)}' and free ~{rawBytes / (1024.0 * 1024.0):F2} MB.",
                    archivePath);
            }

            if (File.Exists(archivePath)) File.Delete(archivePath);

            try
            {
                using (ZipArchive zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                {
                    AddDirectoryToZipIfExists(zip, Path.Combine(caseDir, "0"), "0");
                    if (latestReconDir != null)
                        AddDirectoryToZipIfExists(zip, latestReconDir, Path.GetFileName(latestReconDir));
                    AddDirectoryToZipIfExists(zip, Path.Combine(caseDir, "system"), "system");
                    AddDirectoryToZipIfExists(zip, Path.Combine(caseDir, "postProcessing"), "postProcessing");
                    if (hasVtk)
                        AddDirectoryToZipIfExists(zip, vtkDir, "VTK");

                    string constantDir = Path.Combine(caseDir, "constant");
                    AddDirectoryToZipIfExists(zip, constantDir, "constant", excludeSubdir: hasVtk ? "polyMesh" : null);

                    string foamFile = Path.Combine(caseDir, "case.foam");
                    if (File.Exists(foamFile))
                        zip.CreateEntryFromFile(foamFile, "case.foam", CompressionLevel.Optimal);
                }
            }
            catch (Exception ex)
            {
                TryDeleteFile(archivePath);
                return new CompactionResult(false, ArtifactKey, 0, $"Archive creation failed: {ex.Message}");
            }

            if (verifyBeforeDelete)
            {
                bool ok = ArchiveVerifierOverride != null
                    ? ArchiveVerifierOverride(archivePath)
                    : VerifyZipArchive(archivePath);

                if (!ok)
                {
                    TryDeleteFile(archivePath);
                    return new CompactionResult(false, ArtifactKey, 0,
                        "Aborted CompactVtkArchive: archive verification failed; raw case files preserved.");
                }
            }

            foreach (string dir in dirsToRemoveAfterArchive)
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }

            long archiveSize = new FileInfo(archivePath).Length;
            long netFreed = Math.Max(0, rawBytes - archiveSize);
            record.Artifacts[OpenFoamArchiveArtifactKey] = archivePath;

            return new CompactionResult(true, ArtifactKey, netFreed,
                $"Archived case (t={latestReconTime:G6}) to '{Path.GetFileName(archivePath)}' ({archiveSize / 1024.0:F1} KB), freed {netFreed / (1024.0 * 1024.0):F2} MB.",
                archivePath);
        }

        private static bool VerifyZipArchive(string archivePath)
        {
            if (!File.Exists(archivePath)) return false;
            if (new FileInfo(archivePath).Length <= 0) return false;

            try
            {
                using ZipArchive zip = ZipFile.OpenRead(archivePath);
                if (zip.Entries.Count == 0) return false;
                byte[] buffer = new byte[4096];
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    using Stream s = entry.Open();
                    while (s.Read(buffer, 0, buffer.Length) > 0) { }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AddDirectoryToZipIfExists(ZipArchive zip, string sourceDir, string entryPrefix, string? excludeSubdir = null)
        {
            if (!Directory.Exists(sourceDir)) return;
            foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                if (excludeSubdir != null &&
                    (rel.StartsWith(excludeSubdir + "/", StringComparison.OrdinalIgnoreCase) ||
                     rel.Equals(excludeSubdir, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                zip.CreateEntryFromFile(file, $"{entryPrefix}/{rel}", CompressionLevel.Optimal);
            }
        }

        private static List<(double Time, string Path)> FindPositiveNumericTimeDirs(string rootDir)
        {
            var result = new List<(double Time, string Path)>();
            if (!Directory.Exists(rootDir)) return result;

            foreach (string dir in Directory.EnumerateDirectories(rootDir))
            {
                string name = System.IO.Path.GetFileName(dir);
                if (double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) &&
                    double.IsFinite(t) && t > 0.0)
                {
                    result.Add((t, dir));
                }
            }

            result.Sort((a, b) => a.Time.CompareTo(b.Time));
            return result;
        }

        /// <summary>
        /// True when <paramref name="timeDir"/> holds at least one non-empty field file, either at the top level
        /// (single-region case) or in an immediate region subdirectory <c>&lt;time&gt;/&lt;region&gt;/*</c>
        /// (multi-region CHT case; <c>polyMesh</c> subdirectories are ignored).
        /// </summary>
        internal static bool HasReconstructedFieldFiles(string timeDir)
        {
            if (!Directory.Exists(timeDir)) return false;
            foreach (string file in Directory.EnumerateFiles(timeDir, "*", SearchOption.TopDirectoryOnly))
            {
                if (new FileInfo(file).Length > 0)
                    return true;
            }

            foreach (string regionDir in Directory.EnumerateDirectories(timeDir))
            {
                string name = Path.GetFileName(regionDir);
                if (string.Equals(name, "polyMesh", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "uniform", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (string file in Directory.EnumerateFiles(regionDir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (new FileInfo(file).Length > 0)
                        return true;
                }
            }
            return false;
        }

        private static bool TryResolveCaseDirectory(ModelRecord record, out string caseDir)
        {
            if (record.Artifacts.TryGetValue(OpenFoamCaseArtifactKey, out string? explicitDir) &&
                !string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
            {
                caseDir = explicitDir;
                return true;
            }

            foreach (string val in record.Artifacts.Values)
            {
                if (!string.IsNullOrWhiteSpace(val) && Directory.Exists(val) &&
                    Path.GetFileName(val).StartsWith("OpenFoamCase_", StringComparison.OrdinalIgnoreCase))
                {
                    caseDir = val;
                    return true;
                }
            }

            caseDir = string.Empty;
            return false;
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
