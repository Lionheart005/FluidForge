using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>
    /// K5: finished results are made read-only, so an agent (or anyone) cannot change them by accident or in passing --
    /// an edit tool fails instead of silently rewriting <c>results.csv</c>. FluidForge brackets every project command:
    /// <see cref="Release"/> before it writes anything, <see cref="SealCompleted"/> afterwards (only runs whose
    /// <c>run-info.json</c> says <c>completed</c>; a running or aborted run stays writable for <c>--resume</c>).
    ///
    /// <para>
    /// Not a security boundary: a process with the same user rights can clear the flag deliberately. The Control Room
    /// detects changed rows independently (docs/control-room.md, "What is protected -- and what is not").
    /// </para>
    /// </summary>
    public static class ResultProtection
    {
        /// <summary>The evidence of a run: tables, manifests and the journal (not meshes, images or solver cases).</summary>
        private static readonly string[] Extensions = { ".csv", ".json", ".jsonl" };

        /// <summary>Makes the evidence files of every run below <paramref name="resultsRoot"/> writable again.</summary>
        public static int Release(string resultsRoot)
        {
            int n = 0;
            foreach (string runDir in RunDirectories(resultsRoot))
                foreach (string file in EvidenceFiles(runDir))
                    if (SetReadOnly(file, false)) n++;
            return n;
        }

        /// <summary>
        /// Makes the evidence files of every completed run below <paramref name="resultsRoot"/> read-only: the run
        /// directory itself and its <c>resume/</c> journal folder. Returns the number of files changed.
        /// </summary>
        public static int SealCompleted(string resultsRoot)
        {
            int n = 0;
            foreach (string runDir in RunDirectories(resultsRoot).Where(d => RunInfoWriter.Read(d)?.Status == RunInfo.StatusCompleted))
                foreach (string file in EvidenceFiles(runDir))
                    if (SetReadOnly(file, true)) n++;
            return n;
        }

        /// <summary>Whether the file currently carries the read-only flag (Windows) / has no write bit (Unix).</summary>
        public static bool IsReadOnly(string file)
        {
            if (OperatingSystem.IsWindows()) return new FileInfo(file).IsReadOnly;
            UnixFileMode mode = File.GetUnixFileMode(file);
            return (mode & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
        }

        /// <summary>
        /// Directories holding a <c>run-info.json</c>: <c>results/&lt;Project&gt;/</c> and workflow steps below it. Only the
        /// first levels are visited, and solver cases are skipped, so large result trees cost nothing.
        /// </summary>
        private static IEnumerable<string> RunDirectories(string resultsRoot)
        {
            var pending = new Stack<(string Dir, int Depth)>();
            if (Directory.Exists(resultsRoot)) pending.Push((resultsRoot, 0));
            while (pending.Count > 0)
            {
                var (dir, depth) = pending.Pop();
                if (File.Exists(Path.Combine(dir, RunInfoWriter.FileName))) yield return dir;
                if (depth >= MaxDepth) continue;
                IEnumerable<string> children;
                try { children = Directory.EnumerateDirectories(dir).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (string child in children)
                {
                    string name = Path.GetFileName(child);
                    if (name.Contains("Case_", StringComparison.Ordinal) || name.StartsWith("processor", StringComparison.Ordinal)
                        || name is "VTK" or "polyMesh" or "postProcessing" or "geometry" or "thumbnails" || name == RunJournal.DirectoryName
                        || name == RunInfoWriter.SourceSnapshotDirectoryName) continue;
                    pending.Push((child, depth + 1));
                }
            }
        }

        /// <summary>results/&lt;Project&gt;/workflow/&lt;step&gt;/ is depth 2; one more level for nested layouts.</summary>
        private const int MaxDepth = 3;

        /// <summary>Tables, manifests and the journal of one run directory (not meshes, images or solver cases).</summary>
        private static IEnumerable<string> EvidenceFiles(string runDir)
        {
            foreach (string dir in new[] { runDir, Path.Combine(runDir, RunJournal.DirectoryName) })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string f in Directory.EnumerateFiles(dir))
                    if (Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())) yield return f;
            }
        }

        /// <summary>Sets or clears write protection; returns true when the state changed. Never throws.</summary>
        private static bool SetReadOnly(string file, bool readOnly)
        {
            try
            {
                if (IsReadOnly(file) == readOnly) return false;
                if (OperatingSystem.IsWindows())
                {
                    new FileInfo(file).IsReadOnly = readOnly;
                    return true;
                }
                UnixFileMode mode = File.GetUnixFileMode(file);
                const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
                File.SetUnixFileMode(file, readOnly ? mode & ~write : mode | UnixFileMode.UserWrite);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SimulationLog.Warning($"[RESULTS] Could not change write protection of {file}: {ex.Message}");
                return false;
            }
        }
    }
}
