using System;
using System.Globalization;

namespace FluidForge.Core
{
    /// <summary>WP 7.5.5: which hard resource guard stopped the run.</summary>
    public enum ResourceLimitKind
    {
        /// <summary>Cumulative wall time (across <c>--resume</c>) reached <c>MaxWallTimeHours</c>.</summary>
        WallTimeLimitExceeded,

        /// <summary>Results directory exceeded <c>Storage.MaxDiskUsageGb</c> or free space fell below <c>Storage.MinFreeDiskSpaceGb</c>.</summary>
        DiskLimitExceeded,

        /// <summary>Resident memory of the FluidForge process tree exceeded <c>MaxRamGb</c>.</summary>
        RamLimitExceeded
    }

    /// <summary>
    /// WP 7.5.5: a hard resource boundary was crossed. The run stops cleanly and resumably: the journal is not marked
    /// completed, results are kept, and <c>run-info.json</c> / <c>diagnose.json</c> / <c>workflow-state.json</c> record
    /// <see cref="StopReason"/> and <see cref="Exception.Message"/>. Never swallowed as a variant failure.
    /// </summary>
    public sealed class ResourceLimitException : Exception
    {
        public ResourceLimitException(ResourceLimitKind kind, string message, double measured, double limit, string unit)
            : base(message)
        {
            Kind = kind;
            Measured = measured;
            Limit = limit;
            Unit = unit;
        }

        public ResourceLimitKind Kind { get; }

        /// <summary>Measured value at the time of the breach (hours, GB, ...).</summary>
        public double Measured { get; }

        /// <summary>Configured limit in the same unit as <see cref="Measured"/>.</summary>
        public double Limit { get; }

        /// <summary>Unit of <see cref="Measured"/> and <see cref="Limit"/>: <c>h</c> or <c>GB</c>.</summary>
        public string Unit { get; }

        /// <summary>Stable identifier written to <c>StopReason</c>, e.g. <c>"WallTimeLimitExceeded"</c>.</summary>
        public string StopReason => Kind.ToString();

        /// <summary>Human readable one-liner with measured value, limit and how to continue.</summary>
        public static string Describe(ResourceLimitKind kind, double measured, double limit, string unit, string? detail = null)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            string setting = kind switch
            {
                ResourceLimitKind.WallTimeLimitExceeded => "MaxWallTimeHours",
                ResourceLimitKind.DiskLimitExceeded => "Storage.MaxDiskUsageGb / Storage.MinFreeDiskSpaceGb",
                _ => "MaxRamGb"
            };
            string core = string.Format(inv, "{0}: {1:0.###} {2} measured, limit {3:0.###} {2}.", kind, measured, unit, limit);
            if (!string.IsNullOrWhiteSpace(detail)) core += " " + detail.Trim();
            return $"{OutputConventions.ResourceTag} {core} The run stopped cleanly and can be continued with --resume after "
                + $"raising {setting} in simulation.json (or Budget in .control-room/project_brief.json) or freeing resources.";
        }
    }
}
