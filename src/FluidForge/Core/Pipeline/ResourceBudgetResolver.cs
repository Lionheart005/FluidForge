using System;
using System.Globalization;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Core
{
    /// <summary>Where a resolved resource limit came from.</summary>
    public static class ResourceBudgetSources
    {
        public const string Simulation = "simulation.json";
        public const string Brief = ".control-room/project_brief.json";
        public const string None = "unlimited";
    }

    /// <summary>
    /// WP 7.5.5: effective hard resource limits of one run. Every limit is <c>null</c> (= unlimited) or finite and
    /// <c>&gt; 0</c>.
    /// </summary>
    public sealed record ResourceBudget(
        double? MaxWallTimeHours,
        double? MaxRamGb,
        double? MaxDiskUsageGb,
        double? MinFreeDiskSpaceGb,
        string WallTimeSource = ResourceBudgetSources.None,
        string RamSource = ResourceBudgetSources.None,
        string DiskSource = ResourceBudgetSources.None,
        string FreeSpaceSource = ResourceBudgetSources.None)
    {
        public static ResourceBudget Unlimited { get; } = new(null, null, null, null);

        /// <summary>True when at least one limit is set.</summary>
        public bool HasAnyLimit => MaxWallTimeHours.HasValue || MaxRamGb.HasValue || MaxDiskUsageGb.HasValue || MinFreeDiskSpaceGb.HasValue;

        /// <summary>One-line summary for the run log, e.g. <c>wall time 12 h (simulation.json), RAM unlimited, ...</c>.</summary>
        public string Describe()
        {
            static string Part(string label, double? value, string unit, string source)
                => value.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0} {1:0.###} {2} ({3})", label, value.Value, unit, source)
                    : $"{label} unlimited";
            return string.Join(", ",
                Part("wall time", MaxWallTimeHours, "h", WallTimeSource),
                Part("RAM", MaxRamGb, "GB", RamSource),
                Part("disk", MaxDiskUsageGb, "GB", DiskSource),
                Part("min free disk", MinFreeDiskSpaceGb, "GB", FreeSpaceSource));
        }
    }

    /// <summary>
    /// WP 7.5.5: resolves the hard resource limits of a run. Precedence per field:
    /// <list type="number">
    /// <item><c>simulation.json</c> (<c>MaxWallTimeHours</c>, <c>MaxRamGb</c>, <c>Storage.MaxDiskUsageGb</c>,
    /// <c>Storage.MinFreeDiskSpaceGb</c>) wins when set (<c>&gt; 0</c>).</item>
    /// <item>Otherwise <c>.control-room/project_brief.json</c> → <c>Budget</c> (<c>MaxWallTimeHours</c>, <c>MaxRamGb</c>,
    /// <c>MaxDiskUsageGb</c>) when present.</item>
    /// <item>Otherwise <c>null</c> = unlimited.</item>
    /// </list>
    /// Non-positive or non-finite values count as unset. The brief has no free-space field.
    /// </summary>
    public static class ResourceBudgetResolver
    {
        /// <summary>Resolves from the configuration and the brief of <paramref name="projectDirectory"/> (may be <c>null</c>).</summary>
        public static ResourceBudget Resolve(SimulationConfig config, string? projectDirectory)
        {
            BriefBudget? briefBudget = null;
            try
            {
                briefBudget = ControlRoomFiles.TryReadBrief(projectDirectory)?.Budget;
            }
            catch (InvalidOperationException ex)
            {
                // A malformed brief must never stop a run here; the Control Room reports it separately.
                Console.WriteLine($"{OutputConventions.WarningTag} {OutputConventions.ResourceTag} Brief budget ignored: {ex.Message}");
            }
            return Resolve(config, briefBudget);
        }

        /// <summary>Pure resolution (no I/O) for tests and callers that already read the brief.</summary>
        public static ResourceBudget Resolve(SimulationConfig? config, BriefBudget? brief)
        {
            (double? wall, string wallSrc) = Pick(config?.MaxWallTimeHours, brief?.MaxWallTimeHours);
            (double? ram, string ramSrc) = Pick(config?.MaxRamGb, brief?.MaxRamGb);
            (double? disk, string diskSrc) = Pick(config?.Storage?.MaxDiskUsageGb, brief?.MaxDiskUsageGb);
            (double? free, string freeSrc) = Pick(config?.Storage?.MinFreeDiskSpaceGb, null);
            return new ResourceBudget(wall, ram, disk, free, wallSrc, ramSrc, diskSrc, freeSrc);
        }

        /// <summary>True when <paramref name="value"/> is a usable limit (finite and <c>&gt; 0</c>).</summary>
        public static bool IsSet(float? value) => value is float v && float.IsFinite(v) && v > 0f;

        private static (double? Value, string Source) Pick(float? fromConfig, float? fromBrief)
        {
            if (IsSet(fromConfig)) return (fromConfig!.Value, ResourceBudgetSources.Simulation);
            if (IsSet(fromBrief)) return (fromBrief!.Value, ResourceBudgetSources.Brief);
            return (null, ResourceBudgetSources.None);
        }
    }
}
