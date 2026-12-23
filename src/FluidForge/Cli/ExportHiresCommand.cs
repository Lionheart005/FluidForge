using System;
using System.IO;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Cli
{
    /// <summary>
    /// Optionally implemented by an <see cref="IProjectDefinition"/> that can rebuild a computed variant from its stored
    /// parameters as analytic fields for the high-resolution export (O12, <c>--export-hires</c>).
    /// <para><b>Thread safety:</b> every SDF delegate in the returned <see cref="HiresAssembly"/> (and a cut body in
    /// <see cref="HiresExportOptions.CutOutSdf"/>) MUST be thread-safe and side-effect free — the exporter evaluates
    /// each Z-layer with <c>Parallel.For</c>. Do not share mutable caches, PicoGK voxel objects or <c>Random</c>
    /// instances between calls without synchronisation.</para>
    /// </summary>
    public interface IHiresExportProvider
    {
        /// <summary>
        /// Returns the fields of <paramref name="variantId"/> (full part, optional core/shell/fluids, bounds, reference volume).
        /// A cut body may be supplied via <see cref="HiresExportOptions.CutOutSdf"/> by returning modified options in
        /// <see cref="ConfigureOptions"/>.
        /// </summary>
        HiresAssembly CreateHiresAssembly(ProjectContext context, string variantId, HiresExportOptions options);

        /// <summary>Lets the project adjust the export options (e.g. set a cut body). Default: unchanged.</summary>
        HiresExportOptions ConfigureOptions(ProjectContext context, string variantId, HiresExportOptions options) => options;
    }

    /// <summary>
    /// <c>--export-hires &lt;Project&gt; --variant &lt;Id&gt; --voxel 0.2 [--out &lt;dir&gt;]</c>: streams full.stl, cut.stl,
    /// parts/ and export-manifest.json via <see cref="TwoFluidHiresExporter.ExportAssembly"/>.
    /// Default output: <c>results/&lt;project&gt;/final/</c>.
    /// </summary>
    internal static class ExportHiresCommand
    {
        public static int Run(IProjectDefinition definition, ProjectContext context, CliArguments cli)
        {
            string projectName = context.Project.ProjectName ?? string.Empty;
            if (definition is not IHiresExportProvider provider)
            {
                Console.Error.WriteLine($"Project '{projectName}' does not implement IHiresExportProvider.");
                return 2;
            }

            if (string.IsNullOrWhiteSpace(cli.Variant))
            {
                Console.Error.WriteLine($"{CliArguments.ExportHiresFlag} requires {CliArguments.VariantFlag} <id>.");
                return 2;
            }

            if (!(cli.VoxelSizeMm > 0f) || float.IsInfinity(cli.VoxelSizeMm))
            {
                Console.Error.WriteLine($"{CliArguments.VoxelFlag} must be a positive number in mm (got {cli.VoxelSizeMm}).");
                return 2;
            }

            string outputDirectory = !string.IsNullOrWhiteSpace(cli.OutDirectory)
                ? cli.OutDirectory!
                : Path.Combine(SimulationContext.DefaultWorkingDirectory(context.Project), "final");

            try
            {
                var options = new HiresExportOptions { VoxelSizeMm = cli.VoxelSizeMm };
                options = provider.ConfigureOptions(context, cli.Variant!, options);
                HiresAssembly assembly = provider.CreateHiresAssembly(context, cli.Variant!, options);

                Console.WriteLine($"{OutputConventions.SystemTag} Hires export of '{projectName}' variant '{cli.Variant}' " +
                                  $"at {options.VoxelSizeMm} mm -> {outputDirectory}");
                var watch = System.Diagnostics.Stopwatch.StartNew();
                HiresExportManifest manifest = TwoFluidHiresExporter.ExportAssembly(assembly, outputDirectory, options);

                foreach (HiresPartManifest file in manifest.Files)
                    Console.WriteLine($"  {file.RelativePath,-24} {file.TriangleCount,12:N0} tris  {file.VolumeMm3,14:F1} mm³");
                if (manifest.VolumeDeviationPercent is double deviation)
                {
                    Console.WriteLine($"  volume vs. reference: {deviation:+0.00;-0.00} %");
                    if (Math.Abs(deviation) > TwoFluidHiresExporter.VolumeTolerance * 100.0)
                    {
                        manifest.WithinTolerance = false;
                        Console.WriteLine($"[WARNING] Hires volume {manifest.FullVolumeMm3:F1} mm³ deviates {deviation:+0.00;-0.00} % " +
                                          $"from the reference {manifest.ReferenceVolumeMm3:F1} mm³ (tolerance ±1 %). " +
                                          "Check the variant parameters or use a finer --voxel.");
                    }
                }
                if (!manifest.WithinTolerance)
                    Console.WriteLine("[WARNING] export-manifest.json: WithinTolerance = false.");
                Console.WriteLine($"  done in {watch.Elapsed.TotalSeconds:F1} s, manifest: export-manifest.json");
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Hires export failed for project '{projectName}', variant '{cli.Variant}': {e.Message}");
                return 1;
            }
        }
    }
}
