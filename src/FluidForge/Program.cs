using System;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Solvers.Su2;

namespace FluidForge
{
    /// <summary>
    /// Composition root. Resolves the project name, asks <see cref="ProjectRegistry"/> to locate
    /// the matching definition, loads the configuration, and delegates to the appropriate CLI
    /// handler in <see cref="FluidForge.Cli"/>.
    ///
    /// <para>
    /// Since TODO-23 there is <b>no</b> <c>switch</c> over project names here — a new project is
    /// simply a folder with an <see cref="IProjectDefinition"/>, and this file never needs to be
    /// touched for it again.
    /// </para>
    /// </summary>
    class Program
    {
        /// <summary>
        /// Usage: <c>--new-project &lt;Name&gt; [--template 3D|2D|Internal3D|Vascular3D]</c>, or
        /// <c>&lt;ProjectName&gt; [ProjectDirectory] [--list-projects] [--print-config]
        /// [--smoke-test] [--calibrate] [--recheck[=Variant]] [--resume]</c>
        /// </summary>
        /// <returns>0 on success, 1 on failure.</returns>
        static int Main(string[] args)
        {
            try
            {
                if (VerifyFemCommand.IsRequested(args))
                    return VerifyFemCommand.Run(args);

                if (NewProjectCommand.IsRequested(args))
                    return NewProjectCommand.Run(args);

                CliArguments cli = CliArguments.Parse(args);
                var registry = ProjectRegistry.Discover();

                // Project-independent informational commands.
                if (cli.ListProjects)
                {
                    InfoCommands.PrintProjects(registry, cli.ProjectDirectoryArgument);
                    return 0;
                }

                if (cli.DumpPreset)
                {
                    InfoCommands.DumpPreset(cli.DumpPresetName, cli.OutDirectory);
                    return 0;
                }

                if (cli.ExportSchemas)
                {
                    InfoCommands.ExportSchemas(cli.ExportSchemasDirectory);
                    return 0;
                }

                if (cli.Compact || cli.Prune)
                {
                    InfoCommands.RunStorageMaintenance(
                        cli.StorageTargetDirectory ?? (cli.Positional.Length > 0 ? cli.Positional[0] : null),
                        compactOnly: cli.Compact && !cli.Prune,
                        dryRun: cli.DryRun);
                    return 0;
                }

                string projectName = cli.ResolveProjectName(registry);
                IProjectDefinition definition = registry.Resolve(projectName);

                // Cross-check folders against definitions in both directions so mismatches never
                // fail silently. Skipped when src/projects/ is absent (TODO-24).
                registry.AssertFoldersMatchDefinitions(cli.ProjectDirectoryArgument);

                ProjectContext context = OptimizeCommand.LoadConfiguration(definition, cli.ProjectDirectoryArgument);

                // K5: finished results are read-only between commands. Release them for this command (it may resume,
                // recheck or write diagnose.json) and seal every completed run again when it ends, successful or not.
                string resultsRoot = SimulationContext.DefaultWorkingDirectory(context.Project);
                ResultProtection.Release(resultsRoot);
                try
                {
                    return RunProjectCommand(cli, args, definition, context);
                }
                finally
                {
                    ResultProtection.SealCompleted(resultsRoot);
                }
            }
            catch (Exception e)
            {
                OptimizeCommand.Report(e);
                return 1;
            }
        }

        private static int RunProjectCommand(CliArguments cli, string[] args, IProjectDefinition definition, ProjectContext context)
        {
            {

                // --print-config prints the effective configuration and exits without starting a run.
                if (cli.PrintConfig)
                {
                    try
                    {
                        definition.CreateStages(context);
                    }
                    catch
                    {
                        // Best-effort: surface solver options even if a stage requires external runtime tools.
                    }

                    InfoCommands.PrintConfiguration(context);
                    return 0;
                }

                if (cli.ExplainWorkflow)
                {
                    WorkflowCommand.ExplainWorkflow(definition, context, cli.WorkflowFile, cli.Format, cli.OutDirectory);
                    return 0;
                }

                if (cli.ExportHires)
                {
                    return ExportHiresCommand.Run(definition, context, cli);
                }

                if (cli.Diagnose)
                {
                    return DiagnoseCommand.Run(context);
                }

                if (cli.Preflight)
                {
                    return PreflightCommand.Run(definition, context, cli);
                }

                if (cli.Check)
                {
                    return WorkflowCommand.CheckProject(definition, context, cli.WorkflowFile) ? 0 : 1;
                }

                if (cli.Inspect)
                {
                    return InspectionCommand.Run(definition, context, requireSmokePass: false);
                }

                if (cli.Thumbnails)
                {
                    return InspectionCommand.RunThumbnails(context);
                }

                if (cli.SmokeTest)
                {
                    if (cli.Render)
                        return InspectionCommand.Run(definition, context, requireSmokePass: true);
                    return SmokeTestCommand.Run(definition, context) ? 0 : 1;
                }

                if (cli.Calibrate)
                {
                    CalibrationCommand.RunCalibration(definition, context);
                    return 0;
                }

                if (cli.Recheck)
                {
                    RecheckCommand.RunRecheck(definition, context, cli.RecheckVariant, cli.RecheckFiner, cli.Unsteady);
                    return 0;
                }

                if (!string.IsNullOrWhiteSpace(cli.WorkflowFile) || WorkflowCommand.HasProjectWorkflowFile(context))
                {
                    WorkflowCommand.RunWorkflow(definition, context, cli.WorkflowFile, args, resume: cli.Resume);
                    return 0;
                }

                OptimizeCommand.RunOptimization(definition, context, args, resume: cli.Resume);
                return 0;
            }
        }

        internal static Gmsh2DMesherOptions ResolvePrecalibrationGmsh2DOptions(ProjectContext context)
            => CalibrationCommand.ResolvePrecalibrationGmsh2DOptions(context);

        internal static void PrepareUnsteadyRestart(string workingDirectory)
            => RecheckCommand.PrepareUnsteadyRestart(workingDirectory);

        internal static void CleanUnsteadyRestartFiles(string workingDirectory)
            => RecheckCommand.CleanUnsteadyRestartFiles(workingDirectory);
    }
}
