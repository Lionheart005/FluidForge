using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// Parsed CLI arguments for <see cref="Program"/>.
    /// </summary>
    internal sealed class CliArguments
    {
        /// <summary>Environment variable set by <c>scripts/sim-runner.sh</c>.</summary>
        private const string ProjectVariable = "SIM_PROJECT";

        public const string ListProjectsFlag = "--list-projects";
        public const string PrintConfigFlag = "--print-config";
        public const string OriginsFlag = "--origins";
        public const string DumpPresetFlag = "--dump-preset";
        public const string ExportSchemasFlag = "--export-schemas";
        public const string OutFlag = "--out";
        public const string CalibrateFlag = "--calibrate";
        public const string RecheckFlag = "--recheck";
        public const string UnsteadyFlag = "--unsteady";
        public const string ResumeFlag = "--resume";
        public const string SmokeTestFlag = "--smoke-test";
        public const string CompactFlag = "--compact";
        public const string PruneFlag = "--prune";
        public const string DryRunFlag = "--dry-run";
        public const string WorkflowFlag = "--workflow";
        public const string ExplainWorkflowFlag = "--explain-workflow";
        public const string FormatFlag = "--format";
        public const string CheckFlag = "--check";
        public const string DiagnoseFlag = "--diagnose";
        public const string RenderFlag = "--render";
        public const string InspectFlag = "--inspect";
        public const string ThumbnailsFlag = "--thumbnails";
        public const string ExportHiresFlag = "--export-hires";
        public const string VariantFlag = "--variant";
        public const string VoxelFlag = "--voxel";
        public const string PreflightFlag = "--preflight";

        public bool ListProjects { get; init; }
        public bool PrintConfig { get; init; }
        public bool Origins { get; init; }
        public bool DumpPreset { get; init; }
        public string? DumpPresetName { get; init; }
        public bool ExportSchemas { get; init; }
        public string ExportSchemasDirectory { get; init; } = "schemas";
        public string? OutDirectory { get; init; }
        public bool Calibrate { get; init; }
        public bool Recheck { get; init; }
        public bool Unsteady { get; init; }
        public bool Resume { get; init; }
        public bool SmokeTest { get; init; }
        public bool Compact { get; init; }
        public bool Prune { get; init; }
        public bool DryRun { get; init; }
        public string? WorkflowFile { get; init; }
        public bool ExplainWorkflow { get; init; }
        public string Format { get; init; } = "ascii";
        public bool Check { get; init; }
        public bool Diagnose { get; init; }
        public bool Render { get; init; }
        public bool Inspect { get; init; }
        public bool Thumbnails { get; init; }
        public bool ExportHires { get; init; }
        public bool Preflight { get; init; }
        public string? Variant { get; init; }
        public float VoxelSizeMm { get; init; } = 0.2f;
        public string? StorageTargetDirectory { get; init; }
        public string? RecheckVariant { get; init; }
        public int RecheckFiner { get; init; } = 1;
        public string[] Positional { get; init; } = Array.Empty<string>();
        public string? ProjectDirectoryArgument => Positional.Length > 1 ? Positional[1] : null;

        public static CliArguments Parse(string[] args)
        {
            // Separate flags from positional arguments so argument order does not matter.
            var flags = args.Where(argument => argument.StartsWith("--", StringComparison.Ordinal))
                            .Select(argument => argument.Trim().ToLowerInvariant())
                            .ToHashSet();

            bool isCalibrate = false;
            bool isRecheck = false;
            bool isDumpPreset = false;
            string? dumpPresetName = null;
            bool isExportSchemas = false;
            string exportSchemasDir = "schemas";
            bool isCompact = false;
            bool isPrune = false;
            string? storageTargetDir = null;
            string? outDirectory = null;
            string? recheckVariant = null;
            int recheckFiner = 1;
            string? workflowFile = null;
            string format = "ascii";
            string? variant = null;
            float voxel = 0.2f;
            var positionalList = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].Trim();
                if (a.Equals(CalibrateFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isCalibrate = true;
                }
                else if (a.Equals(DumpPresetFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isDumpPreset = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        dumpPresetName = args[++i].Trim();
                    }
                }
                else if (a.StartsWith(DumpPresetFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    isDumpPreset = true;
                    dumpPresetName = a.Substring((DumpPresetFlag + "=").Length).Trim();
                }
                else if (a.Equals(ExportSchemasFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isExportSchemas = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        exportSchemasDir = args[++i].Trim();
                    }
                }
                else if (a.StartsWith(ExportSchemasFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    isExportSchemas = true;
                    string dirVal = a.Substring((ExportSchemasFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(dirVal)) exportSchemasDir = dirVal;
                }
                else if (a.Equals(OutFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        outDirectory = args[++i].Trim();
                    }
                }
                else if (a.StartsWith(OutFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    outDirectory = a.Substring((OutFlag + "=").Length).Trim();
                }
                else if (a.Equals(RecheckFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isRecheck = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        recheckVariant = args[++i].Trim();
                    }
                }
                else if (a.StartsWith(RecheckFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    isRecheck = true;
                    recheckVariant = a.Substring((RecheckFlag + "=").Length).Trim();
                }
                else if (a.Equals("--finer", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && int.TryParse(args[i + 1].Trim(), out int fVal))
                    {
                        recheckFiner = fVal;
                        i++;
                    }
                }
                else if (a.StartsWith("--finer=", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(a.Substring("--finer=".Length).Trim(), out recheckFiner);
                }
                else if (a.Equals(CompactFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isCompact = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        storageTargetDir = args[++i].Trim();
                }
                else if (a.StartsWith(CompactFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    isCompact = true;
                    string dirVal = a.Substring((CompactFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(dirVal)) storageTargetDir = dirVal;
                }
                else if (a.Equals(PruneFlag, StringComparison.OrdinalIgnoreCase))
                {
                    isPrune = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        storageTargetDir = args[++i].Trim();
                }
                else if (a.StartsWith(PruneFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    isPrune = true;
                    string dirVal = a.Substring((PruneFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(dirVal)) storageTargetDir = dirVal;
                }
                else if (a.Equals(WorkflowFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        workflowFile = args[++i].Trim();
                }
                else if (a.StartsWith(WorkflowFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    string val = a.Substring((WorkflowFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(val)) workflowFile = val;
                }
                else if (a.Equals(FormatFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        format = args[++i].Trim();
                }
                else if (a.StartsWith(FormatFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    string val = a.Substring((FormatFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(val)) format = val;
                }
                else if (a.Equals(VariantFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        variant = args[++i].Trim();
                }
                else if (a.StartsWith(VariantFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    string val = a.Substring((VariantFlag + "=").Length).Trim();
                    if (!string.IsNullOrEmpty(val)) variant = val;
                }
                else if (a.Equals(VoxelFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && float.TryParse(args[i + 1].Trim(), System.Globalization.NumberStyles.Float,
                                                              System.Globalization.CultureInfo.InvariantCulture, out float voxelValue))
                    {
                        voxel = voxelValue;
                        i++;
                    }
                }
                else if (a.StartsWith(VoxelFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    if (float.TryParse(a.Substring((VoxelFlag + "=").Length).Trim(), System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out float voxelValue))
                        voxel = voxelValue;
                }
                else if (!a.StartsWith("--", StringComparison.Ordinal))
                {
                    positionalList.Add(a);
                }
            }

            return new CliArguments
            {
                ListProjects = flags.Contains(ListProjectsFlag),
                PrintConfig = flags.Contains(PrintConfigFlag),
                Origins = flags.Contains(OriginsFlag),
                DumpPreset = isDumpPreset,
                DumpPresetName = dumpPresetName,
                ExportSchemas = isExportSchemas,
                ExportSchemasDirectory = exportSchemasDir,
                OutDirectory = outDirectory,
                Calibrate = isCalibrate,
                Recheck = isRecheck,
                Unsteady = flags.Contains(UnsteadyFlag),
                Resume = flags.Contains(ResumeFlag),
                SmokeTest = flags.Contains(SmokeTestFlag),
                Compact = isCompact,
                Prune = isPrune,
                DryRun = flags.Contains(DryRunFlag),
                WorkflowFile = workflowFile,
                ExplainWorkflow = flags.Contains(ExplainWorkflowFlag),
                Format = format,
                Check = flags.Contains(CheckFlag),
                Diagnose = flags.Contains(DiagnoseFlag),
                Render = flags.Contains(RenderFlag),
                Inspect = flags.Contains(InspectFlag),
                Thumbnails = flags.Contains(ThumbnailsFlag),
                ExportHires = flags.Contains(ExportHiresFlag),
                Preflight = flags.Contains(PreflightFlag),
                Variant = variant,
                VoxelSizeMm = voxel,
                StorageTargetDirectory = storageTargetDir,
                RecheckVariant = recheckVariant,
                RecheckFiner = recheckFiner,
                Positional = positionalList.ToArray()
            };
        }

        /// <summary>
        /// Resolves the project name from the first positional argument or environment variable.
        /// <b>No silent default:</b> a typo in the launch script would otherwise silently run the
        /// wrong project for hours with plausible-looking results.
        /// </summary>
        public string ResolveProjectName(ProjectRegistry registry)
        {
            if (Positional.Length > 0 && !string.IsNullOrWhiteSpace(Positional[0]))
                return Positional[0].Trim();

            string? fromEnvironment = Environment.GetEnvironmentVariable(ProjectVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                Console.WriteLine($"{OutputConventions.SystemTag} Project name from {ProjectVariable}.");
                return fromEnvironment.Trim();
            }

            throw new InvalidOperationException(
                $"[PROJECT] No project specified (neither as an argument nor via {ProjectVariable}). "
                + registry.AvailableProjects()
                + " Usage:  .\\scripts\\sim.ps1 run -Project <ProjectName>");
        }
    }
}
