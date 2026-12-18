using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// Phase 6 (6A.2): <c>--diagnose &lt;Project&gt;</c> regenerates <c>diagnose.json</c> for every result directory of a
    /// project (<c>results/&lt;Project&gt;/</c> and each <c>results/&lt;Project&gt;/workflow/&lt;step&gt;/</c>) from the
    /// stored <c>results.csv</c> (evaluated records) plus failure reasons from <c>resume/journal.jsonl</c>.
    /// Read-only: no solver runs, no record changes.
    /// </summary>
    internal static class DiagnoseCommand
    {
        public static int Run(ProjectContext context, string? resultsRoot = null)
        {
            string root = resultsRoot ?? SimulationContext.DefaultWorkingDirectory(context.Project);
            ResultProtection.Release(root); // K5: diagnose.json is rewritten in sealed run directories
            List<string> directories = ResultDirectories(root);
            if (directories.Count == 0)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} [DIAGNOSE] No results.csv found under {JsonConfigLoader.Label(root)}. Run the project first.");
                return 1;
            }

            var active = context.Project.ParameterBounds.Keys.Concat(context.Project.BaseParameters.Keys).Distinct().ToList();
            foreach (string dir in directories)
            {
                string path = WriteFor(dir, context.Name, active, context.Project.ParameterBounds);
                JsonObject report = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
                JsonNode counts = report["Counts"]!;
                Console.WriteLine(
                    $"[DIAGNOSE] {JsonConfigLoader.Label(path)}: {counts["Total"]} evaluated, {counts["ValidPct"]} % valid, "
                    + $"{counts["MeshingFailed"]} meshing failed, {counts["GateAborted"]} gate aborted, {counts["SolverFailed"]} solver failed; "
                    + $"champion {report["Champion"]?["Id"]?.ToString() ?? "none"}.");
            }
            return 0;
        }

        /// <summary>Directories with a <c>results.csv</c>: the root and its <c>workflow/&lt;step&gt;/</c> subfolders.</summary>
        public static List<string> ResultDirectories(string root)
        {
            var result = new List<string>();
            if (File.Exists(Path.Combine(root, OutputConventions.ResultsCsvFileName))) result.Add(root);
            string workflow = Path.Combine(root, "workflow");
            if (Directory.Exists(workflow))
            {
                foreach (string step in Directory.GetDirectories(workflow).OrderBy(d => d, StringComparer.Ordinal))
                    if (File.Exists(Path.Combine(step, OutputConventions.ResultsCsvFileName))) result.Add(step);
            }
            return result;
        }

        public static string WriteFor(string directory, string project, IReadOnlyCollection<string> activeParameters,
            IReadOnlyDictionary<string, (float Min, float Max)> bounds)
        {
            List<ResultsCsvReader.CsvRecord> rows = ResultsCsvReader.Read(Path.Combine(directory, OutputConventions.ResultsCsvFileName), activeParameters);

            // Failure reasons are not part of results.csv; take them from the journal (same iteration/variant/fidelity).
            var reasons = new Dictionary<(int, int, string), string>();
            foreach (ModelRecord r in RunJournal.ReadRecords(RunJournal.PathFor(directory)))
                if (!string.IsNullOrWhiteSpace(r.FailureReason))
                    reasons[(r.Iteration, r.Variant, r.FidelityLevel ?? FidelityLevels.High)] = r.FailureReason;
            foreach (ResultsCsvReader.CsvRecord row in rows)
                if (reasons.TryGetValue((row.Record.Iteration, row.Record.Variant, row.Record.FidelityLevel ?? FidelityLevels.High), out string? reason))
                    row.Record.FailureReason = reason;

            foreach (ResultsCsvReader.CsvRecord row in rows) row.Record.SpecVersion = row.SpecVersion;

            return DiagnoseWriter.Write(directory, new DiagnoseWriter.DiagnoseInput
            {
                Project = project,
                Source = "results.csv",
                WorkingDirectory = directory,
                Records = rows.Select(r => r.Record).ToList(),
                ParameterBounds = bounds,
                ResultGrades = rows.Select(r => r.ResultGrade).ToList(),
                SpecVersions = rows.Select(r => r.SpecVersion).ToList(),
                // SI-6: the run's current version is the latest one in spec-history.json (it can have no rows yet).
                CurrentSpecVersion = File.Exists(Core.Specification.SpecHistory.PathFor(directory))
                    ? Core.Specification.SpecHistory.Load(directory).Versions.LastOrDefault()?.Version
                    : null
            });
        }
    }
}
