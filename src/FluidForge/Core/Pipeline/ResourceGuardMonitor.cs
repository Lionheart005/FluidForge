using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace FluidForge.Core
{
    /// <summary>
    /// WP 7.5.5: hard wall-time, disk and RAM guards of one run (Level-1 loop or a whole Level-2 workflow).
    ///
    /// <list type="bullet">
    /// <item><b>Wall time</b> is cumulative across <c>--resume</c>: <see cref="PriorElapsedSeconds"/> (from
    /// <c>run-info.json</c> / <c>workflow-state.json</c>, fallback: journal durations) plus the time of this session.</item>
    /// <item><b>Disk</b>: size of <see cref="RunDirectory"/> against <c>MaxDiskUsageGb</c> and the drive's free space against
    /// <c>MinFreeDiskSpaceGb</c>. The full directory walk is throttled (<see cref="DiskCheckInterval"/>) unless
    /// <c>force</c> is set (after heavy writes, at evaluation boundaries). The guard only measures: it never enables or
    /// changes the janitor or compaction settings.</item>
    /// <item><b>RAM</b>: resident memory of the FluidForge process tree against <c>MaxRamGb</c>. Only child process trees are
    /// ever terminated (<see cref="ProcessExecutionGuard"/>), never the FluidForge host.</item>
    /// </list>
    ///
    /// The first breach is remembered (<see cref="Tripped"/>) so it survives code that swallows exceptions (e.g. a solver
    /// that turns every exception into a failed variant); <see cref="ThrowIfTripped"/> re-raises it at the next boundary.
    /// Every OS access (clock, directory size, free space, RAM sampler) is injectable for deterministic tests.
    /// </summary>
    public sealed class ResourceGuardMonitor
    {
        /// <summary>Default throttle of the full directory walk.</summary>
        public static readonly TimeSpan DefaultDiskCheckInterval = TimeSpan.FromSeconds(30);

        private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

        private readonly Func<DateTime> _clock;
        private readonly DateTime _sessionStart;
        private readonly Func<string, long> _directorySize;
        private readonly Func<string, long?> _freeSpace;
        private readonly Func<int?, double> _ramSampler;
        private readonly object _sync = new();

        private DateTime? _lastDiskWalk;
        private long _lastDiskBytes;
        private ResourceLimitException? _tripped;

        public ResourceGuardMonitor(
            ResourceBudget budget,
            string? runDirectory,
            double priorElapsedSeconds = 0,
            Func<DateTime>? clock = null,
            Func<string, long>? directorySize = null,
            Func<string, long?>? freeSpace = null,
            Func<int?, double>? ramSampler = null,
            TimeSpan? diskCheckInterval = null)
        {
            Budget = budget ?? ResourceBudget.Unlimited;
            RunDirectory = runDirectory;
            PriorElapsedSeconds = double.IsFinite(priorElapsedSeconds) && priorElapsedSeconds > 0 ? priorElapsedSeconds : 0;
            if (clock == null)
            {
                DateTime origin = DateTime.UtcNow;
                var stopwatch = Stopwatch.StartNew(); // monotonic: immune to wall-clock jumps
                clock = () => origin + stopwatch.Elapsed;
            }
            _clock = clock;
            _sessionStart = _clock();
            _directorySize = directorySize ?? DirectorySizeBytes;
            _freeSpace = freeSpace ?? AvailableFreeSpaceBytes;
            var sampler = new ProcessTreeMemorySampler();
            _ramSampler = ramSampler ?? (child => sampler.SampleGb(child));
            DiskCheckInterval = diskCheckInterval ?? DefaultDiskCheckInterval;
        }

        public ResourceBudget Budget { get; }

        /// <summary>Directory whose size counts against <c>MaxDiskUsageGb</c> (the project's results directory).</summary>
        public string? RunDirectory { get; }

        /// <summary>Wall time of earlier sessions of this run (before <c>--resume</c>).</summary>
        public double PriorElapsedSeconds { get; }

        /// <summary>Throttle of the full directory walk (forced checks ignore it).</summary>
        public TimeSpan DiskCheckInterval { get; }

        /// <summary>Poll period of the RAM / wall-time watchdog while a child process runs.</summary>
        public TimeSpan WatchdogInterval { get; init; } = TimeSpan.FromMilliseconds(750);

        /// <summary>Number of full directory walks so far (diagnostics and tests of the throttle).</summary>
        public int DiskWalkCount { get; private set; }

        /// <summary>Optional callback persisting the cumulative elapsed seconds (run-info.json / workflow-state.json).</summary>
        public Action<double>? PersistElapsed { get; set; }

        /// <summary>The first breach of this run, or <c>null</c>.</summary>
        public ResourceLimitException? Tripped { get { lock (_sync) return _tripped; } }

        /// <summary>Cumulative elapsed wall time in seconds (earlier sessions + this session).</summary>
        public double ElapsedSeconds => PriorElapsedSeconds + Math.Max(0, (_clock() - _sessionStart).TotalSeconds);

        /// <summary>Remaining wall time in seconds, <c>null</c> when unlimited (never negative).</summary>
        public double? RemainingWallTimeSeconds
            => Budget.MaxWallTimeHours is double hours ? Math.Max(0, hours * 3600.0 - ElapsedSeconds) : null;

        /// <summary>Records a breach (the first one wins) and returns the recorded exception.</summary>
        public ResourceLimitException Trip(ResourceLimitException breach)
        {
            lock (_sync)
            {
                _tripped ??= breach;
                return _tripped;
            }
        }

        /// <summary>Re-raises a breach recorded earlier (e.g. by the watchdog while a solver ran).</summary>
        public void ThrowIfTripped()
        {
            ResourceLimitException? tripped = Tripped;
            if (tripped != null) throw tripped;
        }

        /// <summary>Wall-time breach or <c>null</c>.</summary>
        public ResourceLimitException? CheckWallTime()
        {
            if (Budget.MaxWallTimeHours is not double hours) return null;
            double elapsedHours = ElapsedSeconds / 3600.0;
            if (elapsedHours < hours) return null;
            return new ResourceLimitException(
                ResourceLimitKind.WallTimeLimitExceeded,
                ResourceLimitException.Describe(ResourceLimitKind.WallTimeLimitExceeded, elapsedHours, hours, "h",
                    "Cumulative wall time includes every earlier session of this run (--resume)."),
                elapsedHours, hours, "h");
        }

        /// <summary>Throws (and records) <see cref="ResourceLimitKind.WallTimeLimitExceeded"/> when the budget is used up.</summary>
        public void ThrowIfWallTimeExceeded()
        {
            ThrowIfTripped();
            ResourceLimitException? breach = CheckWallTime();
            if (breach != null) throw Trip(breach);
        }

        /// <summary>
        /// At run start (and on <c>--resume</c>): throws when earlier sessions already used up the wall-time budget, with a
        /// clear hint that <c>MaxWallTimeHours</c> must be raised to continue.
        /// </summary>
        public void EnsureWallTimeAvailableAtStart()
        {
            ThrowIfTripped();
            ResourceLimitException? breach = CheckWallTime();
            if (breach == null) return;
            string message = breach.Message;
            if (PriorElapsedSeconds > 0)
            {
                message = ResourceLimitException.Describe(ResourceLimitKind.WallTimeLimitExceeded, breach.Measured, breach.Limit, "h",
                    "The wall-time budget was already used up by earlier sessions of this run: raise MaxWallTimeHours "
                    + "(simulation.json or Budget in .control-room/project_brief.json) above the elapsed time to continue with --resume.");
            }
            throw Trip(new ResourceLimitException(ResourceLimitKind.WallTimeLimitExceeded, message, breach.Measured, breach.Limit, "h"));
        }

        /// <summary>
        /// Disk breach or <c>null</c>. The full directory walk runs at most once per <see cref="DiskCheckInterval"/>
        /// unless <paramref name="force"/> is set; the free-space check is cheap and always runs.
        /// </summary>
        public ResourceLimitException? CheckDisk(bool force = false)
        {
            if (string.IsNullOrWhiteSpace(RunDirectory)) return null;

            if (Budget.MaxDiskUsageGb is double maxGb)
            {
                // Throttle state is guarded by _sync; the expensive walk itself runs outside the lock. Claiming the
                // timestamp before walking lets concurrent callers reuse the cached value instead of walking twice.
                DateTime now = _clock();
                bool walk;
                long cachedBytes;
                lock (_sync)
                {
                    walk = force || _lastDiskWalk == null || now - _lastDiskWalk.Value >= DiskCheckInterval;
                    if (walk)
                    {
                        _lastDiskWalk = now;
                        DiskWalkCount++;
                    }
                    cachedBytes = _lastDiskBytes;
                }
                if (walk)
                {
                    cachedBytes = _directorySize(RunDirectory);
                    lock (_sync) _lastDiskBytes = cachedBytes;
                }
                double usedGb = cachedBytes / BytesPerGb;
                if (usedGb > maxGb)
                {
                    return new ResourceLimitException(
                        ResourceLimitKind.DiskLimitExceeded,
                        ResourceLimitException.Describe(ResourceLimitKind.DiskLimitExceeded, usedGb, maxGb, "GB",
                            $"Results directory {JsonConfigLoader.Label(RunDirectory)} is larger than Storage.MaxDiskUsageGb. "
                            + "Janitor and compaction settings were left unchanged."),
                        usedGb, maxGb, "GB");
                }
            }

            if (Budget.MinFreeDiskSpaceGb is double minFreeGb)
            {
                long? free = _freeSpace(RunDirectory);
                if (free is long bytes)
                {
                    double freeGb = bytes / BytesPerGb;
                    if (freeGb < minFreeGb)
                    {
                        return new ResourceLimitException(
                            ResourceLimitKind.DiskLimitExceeded,
                            ResourceLimitException.Describe(ResourceLimitKind.DiskLimitExceeded, freeGb, minFreeGb, "GB",
                                "Free space on the results drive fell below Storage.MinFreeDiskSpaceGb (measured value = free space)."),
                            freeGb, minFreeGb, "GB");
                    }
                }
            }
            return null;
        }

        /// <summary>Throws (and records) <see cref="ResourceLimitKind.DiskLimitExceeded"/> on a disk breach.</summary>
        public void ThrowIfDiskExceeded(bool force = false)
        {
            ThrowIfTripped();
            ResourceLimitException? breach = CheckDisk(force);
            if (breach != null) throw Trip(breach);
        }

        /// <summary>RAM breach or <c>null</c>; <paramref name="childPid"/> is the running solver process (if any).</summary>
        public ResourceLimitException? CheckRam(int? childPid = null)
        {
            if (Budget.MaxRamGb is not double maxGb) return null;
            double usedGb;
            try
            {
                usedGb = _ramSampler(childPid);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                return null; // a sampling hiccup (process vanished) is never a breach
            }
            if (!double.IsFinite(usedGb) || usedGb <= maxGb) return null;
            return new ResourceLimitException(
                ResourceLimitKind.RamLimitExceeded,
                ResourceLimitException.Describe(ResourceLimitKind.RamLimitExceeded, usedGb, maxGb, "GB",
                    "Resident memory of the FluidForge process tree (host + solver processes); only the solver process tree was terminated."),
                usedGb, maxGb, "GB");
        }

        /// <summary>Throws (and records) <see cref="ResourceLimitKind.RamLimitExceeded"/> on a RAM breach.</summary>
        public void ThrowIfRamExceeded(int? childPid = null)
        {
            ThrowIfTripped();
            ResourceLimitException? breach = CheckRam(childPid);
            if (breach != null) throw Trip(breach);
        }

        /// <summary>Checks wall time, disk and RAM in this order (evaluation boundary).</summary>
        public void ThrowIfAnyExceeded(bool forceDisk = false)
        {
            ThrowIfWallTimeExceeded();
            ThrowIfDiskExceeded(forceDisk);
            ThrowIfRamExceeded();
        }

        /// <summary>Persists the cumulative elapsed time via <see cref="PersistElapsed"/>; never throws.</summary>
        public void Checkpoint()
        {
            try { PersistElapsed?.Invoke(ElapsedSeconds); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                Console.WriteLine($"{OutputConventions.WarningTag} {OutputConventions.ResourceTag} Could not persist elapsed wall time: {ex.Message}");
            }
        }

        /// <summary>
        /// Wall time of earlier sessions for <c>--resume</c>: the larger of the persisted value (<c>run-info.json</c> /
        /// <c>workflow-state.json</c>) and the sum of the journal <c>DurationSeconds</c> (fallback after a hard kill that
        /// left no persisted value; it does not contain overhead between evaluations, hence the maximum).
        /// </summary>
        public static double LoadPriorElapsedSeconds(double? persistedSeconds, IEnumerable<string> journalWorkingDirectories)
        {
            double journalSum = 0;
            foreach (string dir in journalWorkingDirectories ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    RunJournalContent? content = RunJournal.Read(RunJournal.PathFor(dir));
                    if (content == null) continue;
                    journalSum += content.Entries
                        .Select(e => e.DurationSeconds ?? 0)
                        .Where(d => double.IsFinite(d) && d > 0)
                        .Sum();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is System.Text.Json.JsonException)
                {
                    // unreadable journal: fall back to the persisted value
                }
            }
            double persisted = persistedSeconds is double p && double.IsFinite(p) && p > 0 ? p : 0;
            return Math.Max(persisted, journalSum);
        }

        /// <summary>Total size of all files below <paramref name="directory"/> in bytes (0 when it does not exist).</summary>
        public static long DirectorySizeBytes(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
            long total = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint // do not follow symlinked solver installs
            };
            try
            {
                foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("*", options))
                {
                    try { total += file.Length; }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* vanished */ }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* concurrent delete */ }
            return total;
        }

        /// <summary>Free space available to the user on the drive holding <paramref name="directory"/>, or <c>null</c>.</summary>
        public static long? AvailableFreeSpaceBytes(string directory)
        {
            try
            {
                string full = Path.GetFullPath(directory);
                while (!Directory.Exists(full))
                {
                    string? parent = Path.GetDirectoryName(full);
                    if (string.IsNullOrEmpty(parent) || parent == full) break;
                    full = parent;
                }
                return new DriveInfo(full).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// WP 7.5.5: ambient <see cref="ResourceGuardMonitor"/> of the current run (flows through <c>async</c> calls and
    /// newly started threads). Solver runners read <see cref="Current"/> without any signature change.
    /// </summary>
    public static class ResourceGuardScope
    {
        private static readonly AsyncLocal<ResourceGuardMonitor?> CurrentMonitor = new();

        /// <summary>Guard of the current run, or <c>null</c> when none is active.</summary>
        public static ResourceGuardMonitor? Current => CurrentMonitor.Value;

        /// <summary>Activates <paramref name="monitor"/> until the returned handle is disposed (restores the previous one).</summary>
        public static IDisposable Activate(ResourceGuardMonitor? monitor)
        {
            ResourceGuardMonitor? previous = CurrentMonitor.Value;
            CurrentMonitor.Value = monitor;
            return new Restore(previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly ResourceGuardMonitor? _previous;
            private bool _disposed;

            public Restore(ResourceGuardMonitor? previous) => _previous = previous;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                CurrentMonitor.Value = _previous;
            }
        }
    }
}
