using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>
    /// WP 7.5.5: measures the resident memory of the FluidForge process tree (host + every solver child, including
    /// <c>mpirun</c> ranks) for the RAM guard.
    ///
    /// <para>
    /// Linux: sums <c>VmRSS</c> from <c>/proc/&lt;pid&gt;/status</c> over the host PID and all recursive descendants
    /// (parent links from <c>/proc/*/stat</c>). Other platforms: <see cref="Process.WorkingSet64"/> of the host and of
    /// the given child process. Every OS access is an injectable delegate so tests are deterministic.
    /// </para>
    /// </summary>
    public sealed class ProcessTreeMemorySampler
    {
        private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

        /// <summary>True when the <c>/proc</c> based tree walk is used (default: <see cref="OperatingSystem.IsLinux"/>).</summary>
        public Func<bool> IsLinux { get; init; } = OperatingSystem.IsLinux;

        /// <summary>PID of the FluidForge host process.</summary>
        public int HostPid { get; init; } = Environment.ProcessId;

        /// <summary>All PIDs currently present (Linux: numeric entries of <c>/proc</c>).</summary>
        public Func<IEnumerable<int>> EnumeratePids { get; init; } = DefaultEnumeratePids;

        /// <summary>Content of <c>/proc/&lt;pid&gt;/stat</c>, or <c>null</c> when the process vanished.</summary>
        public Func<int, string?> ReadStat { get; init; } = pid => TryRead($"/proc/{pid}/stat");

        /// <summary>Content of <c>/proc/&lt;pid&gt;/status</c>, or <c>null</c> when the process vanished.</summary>
        public Func<int, string?> ReadStatus { get; init; } = pid => TryRead($"/proc/{pid}/status");

        /// <summary>Working set of one process in bytes (non-Linux fallback), or <c>null</c> when it vanished.</summary>
        public Func<int, long?> WorkingSetOf { get; init; } = DefaultWorkingSet;

        /// <summary>Resident memory in GB of the host and its whole process tree (plus <paramref name="childPid"/> off Linux).</summary>
        public double SampleGb(int? childPid = null) => SampleBytes(childPid) / BytesPerGb;

        /// <summary>Resident memory in bytes of the host and its whole process tree (plus <paramref name="childPid"/> off Linux).</summary>
        public long SampleBytes(int? childPid = null)
        {
            if (IsLinux())
            {
                long total = 0;
                var pids = new List<int> { HostPid };
                pids.AddRange(GetDescendants(HostPid));
                if (childPid is int c && c > 0 && !pids.Contains(c))
                {
                    pids.Add(c);
                    pids.AddRange(GetDescendants(c).Where(p => !pids.Contains(p)));
                }
                // Pss (proportional set size) splits shared pages (MPI shared memory, libraries) across processes, so the
                // tree sum does not double count them; VmRSS is the fallback when smaps_rollup is missing or unreadable.
                foreach (int pid in pids.Distinct())
                    total += ParseKbField(ReadSmapsRollup(pid), "Pss:") ?? ParseVmRssBytes(ReadStatus(pid)) ?? 0;
                return total;
            }

            long sum = WorkingSetOf(HostPid) ?? 0;
            if (childPid is int child && child > 0 && child != HostPid)
                sum += WorkingSetOf(child) ?? 0;
            return sum;
        }

        /// <summary>
        /// All recursive descendants of <paramref name="rootPid"/> (Linux <c>/proc</c> parent links); empty elsewhere.
        /// Breadth-first order, so parents come before their children.
        /// </summary>
        public IReadOnlyList<int> GetDescendants(int rootPid)
        {
            if (!IsLinux()) return Array.Empty<int>();

            var childrenOf = new Dictionary<int, List<int>>();
            foreach (int pid in EnumeratePids())
            {
                int? ppid = ParseParentPid(ReadStat(pid));
                if (ppid is not int parent || parent == pid) continue;
                if (!childrenOf.TryGetValue(parent, out List<int>? list)) childrenOf[parent] = list = new List<int>();
                list.Add(pid);
            }

            var result = new List<int>();
            var seen = new HashSet<int> { rootPid };
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                if (!childrenOf.TryGetValue(current, out List<int>? kids)) continue;
                foreach (int kid in kids.OrderBy(k => k))
                {
                    if (!seen.Add(kid)) continue;
                    result.Add(kid);
                    queue.Enqueue(kid);
                }
            }
            return result;
        }

        /// <summary>
        /// Parent PID from a <c>/proc/&lt;pid&gt;/stat</c> line. The command name (field 2) may contain spaces and
        /// parentheses, so parsing starts after the last <c>')'</c>: <c>") S 1234 ..."</c>.
        /// </summary>
        public static int? ParseParentPid(string? stat)
        {
            if (string.IsNullOrWhiteSpace(stat)) return null;
            int close = stat.LastIndexOf(')');
            if (close < 0 || close + 1 >= stat.Length) return null;
            string[] fields = stat.Substring(close + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 2 && int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ppid)
                ? ppid
                : null;
        }

        /// <summary><c>VmRSS:   123456 kB</c> from <c>/proc/&lt;pid&gt;/status</c> in bytes; <c>null</c> when absent (e.g. zombies).</summary>
        public static long? ParseVmRssBytes(string? status) => ParseKbField(status, "VmRSS:");

        /// <summary>Content of <c>/proc/&lt;pid&gt;/smaps_rollup</c>, or <c>null</c> when missing / unreadable.</summary>
        public Func<int, string?> ReadSmapsRollup { get; init; } = pid => TryRead($"/proc/{pid}/smaps_rollup");

        /// <summary>A <c>Key:   123 kB</c> line of a <c>/proc</c> file in bytes; <c>null</c> when the key is absent.</summary>
        public static long? ParseKbField(string? text, string key)
        {
            if (string.IsNullOrEmpty(text)) return null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                // Real /proc uses "Key:\t  123 kB" (tab + spaces): split on any whitespace.
                string[] parts = line.Substring(key.Length).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                    return null;
                string unit = parts.Length > 1 ? parts[1].ToLowerInvariant() : "kb";
                return unit switch
                {
                    "b" => value,
                    "mb" => value * 1024L * 1024L,
                    "gb" => value * 1024L * 1024L * 1024L,
                    _ => value * 1024L
                };
            }
            return null;
        }

        private static IEnumerable<int> DefaultEnumeratePids()
        {
            string[] dirs;
            try { dirs = Directory.GetDirectories("/proc"); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { yield break; }

            foreach (string dir in dirs)
            {
                if (int.TryParse(Path.GetFileName(dir), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
                    yield return pid;
            }
        }

        private static string? TryRead(string path)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        private static long? DefaultWorkingSet(int pid)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                p.Refresh();
                return p.HasExited ? null : p.WorkingSet64;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is NotSupportedException)
            {
                return null;
            }
        }
    }
}
