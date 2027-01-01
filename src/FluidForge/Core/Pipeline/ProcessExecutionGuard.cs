using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>How a guarded child process ended.</summary>
    public enum ProcessGuardOutcome
    {
        /// <summary>The process exited on its own.</summary>
        Exited,

        /// <summary>The per-call <c>TimeoutSeconds</c> elapsed; the process tree was terminated.</summary>
        TimedOut,

        /// <summary><c>MaxRamGb</c> was exceeded; the process tree was terminated and the breach recorded.</summary>
        RamExceeded,

        /// <summary><c>MaxWallTimeHours</c> was used up; the process tree was terminated and the breach recorded.</summary>
        WallTimeExceeded
    }

    /// <summary>Result of <see cref="ProcessExecutionGuard.WaitForExitWithGuards"/>.</summary>
    public sealed record ProcessGuardResult(ProcessGuardOutcome Outcome, ResourceLimitException? Breach = null, double ElapsedSeconds = 0)
    {
        public bool Exited => Outcome == ProcessGuardOutcome.Exited;
        public bool TimedOut => Outcome == ProcessGuardOutcome.TimedOut;

        /// <summary>Throws the recorded breach (RAM / wall time); a timeout or a normal exit returns.</summary>
        public void ThrowIfBreach()
        {
            if (Breach != null) throw Breach;
        }
    }

    /// <summary>
    /// WP 7.5.5: waits for an external solver / mesher process while enforcing the per-call <c>TimeoutSeconds</c> and the
    /// run's <see cref="ResourceGuardMonitor"/> (RAM watchdog and remaining wall time). On a breach only the child process
    /// tree is terminated, never the FluidForge host. On Linux the descendants (including <c>mpirun</c> ranks) are snapshot
    /// from <c>/proc</c> before <see cref="Process.Kill(bool)"/> and any survivor is killed afterwards, so no orphaned MPI
    /// rank keeps running.
    /// </summary>
    public static class ProcessExecutionGuard
    {
        /// <summary>Exit code reported for a process terminated by <c>TimeoutSeconds</c> (as GNU <c>timeout</c>).</summary>
        public const int TimeoutExitCode = 124;

        /// <summary>Exit code reported for a process terminated by a resource guard.</summary>
        public const int GuardKilledExitCode = 137;

        /// <summary>
        /// Waits for <paramref name="process"/> (already started). <paramref name="timeoutSeconds"/> &lt;= 0 means no
        /// timeout; <paramref name="guard"/> <c>null</c> means no RAM / wall-time watchdog.
        /// </summary>
        public static ProcessGuardResult WaitForExitWithGuards(
            Process process, int timeoutSeconds, ResourceGuardMonitor? guard, Action<string>? log = null)
            => WaitForExitWithGuards(process, timeoutSeconds, guard, log, sampler: null);

        /// <summary>Overload with an injectable <see cref="ProcessTreeMemorySampler"/> (tests).</summary>
        public static ProcessGuardResult WaitForExitWithGuards(
            Process process, int timeoutSeconds, ResourceGuardMonitor? guard, Action<string>? log, ProcessTreeMemorySampler? sampler)
        {
            ArgumentNullException.ThrowIfNull(process);
            var stopwatch = Stopwatch.StartNew();
            bool watchRam = guard?.Budget.MaxRamGb != null;
            bool watchWall = guard?.Budget.MaxWallTimeHours != null;

            if (timeoutSeconds <= 0 && !watchRam && !watchWall)
            {
                process.WaitForExit();
                return new ProcessGuardResult(ProcessGuardOutcome.Exited, null, stopwatch.Elapsed.TotalSeconds);
            }

            int pollMs = (int)Math.Clamp((guard?.WatchdogInterval ?? TimeSpan.FromMilliseconds(500)).TotalMilliseconds, 50, 5000);
            while (true)
            {
                int waitMs = pollMs;
                if (timeoutSeconds > 0)
                {
                    double remainingMs = timeoutSeconds * 1000.0 - stopwatch.Elapsed.TotalMilliseconds;
                    waitMs = (int)Math.Clamp(remainingMs, 1, pollMs);
                }

                if (process.WaitForExit(waitMs))
                {
                    process.WaitForExit(); // drain redirected output
                    return new ProcessGuardResult(ProcessGuardOutcome.Exited, null, stopwatch.Elapsed.TotalSeconds);
                }

                if (timeoutSeconds > 0 && stopwatch.Elapsed.TotalSeconds >= timeoutSeconds)
                {
                    log?.Invoke(string.Format(CultureInfo.InvariantCulture,
                        "{0} {1} exceeded TimeoutSeconds = {2} s; terminating its process tree.",
                        OutputConventions.ResourceTag, Describe(process), timeoutSeconds));
                    KillProcessTree(process, log, sampler);
                    return new ProcessGuardResult(ProcessGuardOutcome.TimedOut, null, stopwatch.Elapsed.TotalSeconds);
                }

                if (guard == null) continue;

                ResourceLimitException? wall = watchWall ? guard.CheckWallTime() : null;
                if (wall != null)
                {
                    log?.Invoke($"{OutputConventions.ResourceTag} MaxWallTimeHours reached while {Describe(process)} was running; terminating its process tree.");
                    KillProcessTree(process, log, sampler);
                    return new ProcessGuardResult(ProcessGuardOutcome.WallTimeExceeded, guard.Trip(wall), stopwatch.Elapsed.TotalSeconds);
                }

                ResourceLimitException? ram = watchRam ? guard.CheckRam(SafeId(process)) : null;
                if (ram != null)
                {
                    log?.Invoke($"{OutputConventions.ResourceTag} MaxRamGb exceeded while {Describe(process)} was running; terminating its process tree (FluidForge keeps running).");
                    KillProcessTree(process, log, sampler);
                    return new ProcessGuardResult(ProcessGuardOutcome.RamExceeded, guard.Trip(ram), stopwatch.Elapsed.TotalSeconds);
                }
            }
        }

        /// <summary>
        /// Terminates <paramref name="process"/> and all its descendants. Never targets the FluidForge host. On Linux the
        /// descendant PIDs (with their start times, to rule out PID reuse) are snapshot first; survivors of
        /// <see cref="Process.Kill(bool)"/> (e.g. MPI ranks re-parented to init) are killed individually afterwards.
        /// </summary>
        public static void KillProcessTree(Process process, Action<string>? log = null, ProcessTreeMemorySampler? sampler = null)
        {
            ArgumentNullException.ThrowIfNull(process);
            sampler ??= new ProcessTreeMemorySampler();
            int hostPid = Environment.ProcessId;
            int? rootPid = SafeId(process);
            if (rootPid == hostPid) return; // never the host

            var snapshot = new List<(int Pid, string? StartTime)>();
            if (rootPid is int root)
            {
                try
                {
                    foreach (int pid in sampler.GetDescendants(root))
                        if (pid != hostPid) snapshot.Add((pid, StartTimeOf(sampler.ReadStat(pid))));
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    // best effort: Kill(entireProcessTree) below still runs
                }
            }

            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            catch (System.ComponentModel.Win32Exception ex) { log?.Invoke($"{OutputConventions.WarningTag} Could not kill process tree: {ex.Message}"); }
            catch (NotSupportedException) { /* remote process */ }

            try { process.WaitForExit(10_000); }
            catch (InvalidOperationException) { /* not started / disposed */ }

            int survivors = 0;
            foreach ((int pid, string? startTime) in snapshot)
            {
                string? stat = sampler.ReadStat(pid);
                if (stat == null || IsZombie(stat)) continue;                  // gone
                if (startTime != null && StartTimeOf(stat) != startTime) continue; // PID reused by an unrelated process
                try
                {
                    using Process orphan = Process.GetProcessById(pid);
                    orphan.Kill(entireProcessTree: true); // SIGKILL on Unix
                    survivors++;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
                {
                    // exited in the meantime
                }
            }
            if (survivors > 0)
                log?.Invoke($"{OutputConventions.ResourceTag} Killed {survivors} orphaned descendant process(es) (e.g. MPI ranks).");
        }

        /// <summary>Field 22 (<c>starttime</c>) of a <c>/proc/&lt;pid&gt;/stat</c> line, or <c>null</c>.</summary>
        internal static string? StartTimeOf(string? stat)
        {
            if (string.IsNullOrWhiteSpace(stat)) return null;
            int close = stat.LastIndexOf(')');
            if (close < 0) return null;
            string[] fields = stat.Substring(close + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // fields[0] = state (field 3) ... starttime = field 22 -> index 19
            return fields.Length > 19 ? fields[19] : null;
        }

        private static bool IsZombie(string stat)
        {
            int close = stat.LastIndexOf(')');
            if (close < 0) return false;
            string[] fields = stat.Substring(close + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 0 && (fields[0] == "Z" || fields[0] == "X");
        }

        private static int? SafeId(Process process)
        {
            try { return process.Id; }
            catch (InvalidOperationException) { return null; }
        }

        private static string Describe(Process process)
        {
            string name;
            try { name = System.IO.Path.GetFileName(process.StartInfo.FileName); }
            catch (InvalidOperationException) { name = "process"; }
            int? id = SafeId(process);
            return id is int pid ? $"'{name}' (PID {pid})" : $"'{name}'";
        }
    }
}
