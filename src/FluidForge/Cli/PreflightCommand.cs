using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Cli
{
    /// <summary>
    /// WP 7.5.2: <c>&lt;Project&gt; --preflight</c> — the single hand-over verification for agents. Runs
    /// <c>--check</c>, writes <c>results/&lt;Project&gt;/workflow-graph.json</c>, runs the smoke test with the
    /// inspection extremes and design-space variation metrics (rendered when pyvista is available, C# summary
    /// otherwise) and checks that <c>design_summary.md</c> and <c>logbook/status.md</c> are filled in.
    ///
    /// <para>Exit 1 only for a failed <c>--check</c> or a failed smoke test; everything else is a <c>[WARN]</c>.</para>
    /// </summary>
    internal static class PreflightCommand
    {
        public enum Outcome { Pass, Warn, Fail }

        public sealed record Item(Outcome Outcome, string Step, string Detail);

        /// <summary>Placeholders of the two templates; a file still containing one is not filled in.</summary>
        internal static readonly string[] TemplatePlaceholders =
        {
            "<ProjectName>", "<One or two sentences", "<3–8 sentences", "<ParameterName>", "<The current hypothesis",
            "<The last finished run", "<What you will do next", "<Open questions", "<Inlets, outlets", "<Physics simplifications",
            "<What the model cannot represent"
        };

        public static int Run(IProjectDefinition definition, ProjectContext context, CliArguments cli)
        {
            var items = new List<Item>();
            var simContext = new SimulationContext(context.Simulation, context.Project);

            Console.WriteLine("[PREFLIGHT] 1/4 --check");
            if (!WorkflowCommand.CheckProject(definition, context, cli.WorkflowFile))
            {
                items.Add(new Item(Outcome.Fail, "check", "--check failed (see above)"));
                return Finish(items);
            }
            items.Add(new Item(Outcome.Pass, "check", "configuration, workflow, presets and schemas valid"));

            Console.WriteLine("[PREFLIGHT] 2/4 --explain-workflow --format json");
            string graph = Path.Combine(simContext.WorkingDirectory, "workflow-graph.json");
            Directory.CreateDirectory(simContext.WorkingDirectory);
            WorkflowCommand.ExplainWorkflow(definition, context, cli.WorkflowFile, "json", graph);
            items.Add(File.Exists(graph)
                ? new Item(Outcome.Pass, "workflow-graph", JsonConfigLoader.Label(graph))
                : new Item(Outcome.Warn, "workflow-graph", "workflow-graph.json was not written"));

            string projectDir = ProjectDirectory(context);
            int? designFreedom = TryReadDesignFreedom(projectDir);

            Console.WriteLine("[PREFLIGHT] 3/4 --smoke-test + inspection + design-space variation");
            InspectionCommand.PreflightInspection inspection = InspectionCommand.RunPreflight(definition, context);
            if (!inspection.SmokePassed)
            {
                items.Add(new Item(Outcome.Fail, "smoke-test", "smoke test failed (see above)"));
                return Finish(items);
            }
            items.Add(new Item(Outcome.Pass, "smoke-test", "nominal geometry and probes passed"));
            items.Add(inspection.Rendered
                ? new Item(Outcome.Pass, "inspection", "inspection sheet rendered")
                : new Item(Outcome.Warn, "inspection", inspection.RenderProblem ?? "inspection sheet not rendered"));
            items.Add(VariationItem(inspection.Variation, designFreedom));

            Console.WriteLine("[PREFLIGHT] 4/4 hand-over documents");
            items.Add(CheckDocument("design_summary.md", Path.Combine(projectDir, "design_summary.md")));
            items.Add(CheckDocument("logbook/status.md", Path.Combine(projectDir, ".control-room", "logbook", "status.md")));
            return Finish(items);
        }

        private static int? TryReadDesignFreedom(string projectDir)
        {
            try { return ControlRoomFiles.TryReadBrief(projectDir)?.DesignFreedom; }
            catch (InvalidOperationException) { return null; }
        }

        private static string ProjectDirectory(ProjectContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.ProjectDirectory)) return context.ProjectDirectory!;
            return ProjectPaths.ResolveProjectDirectory(context.Name)
                   ?? Path.Combine(ProjectPaths.ResolveRepositoryRoot() ?? Directory.GetCurrentDirectory(), "src", "projects", context.Name);
        }

        internal static Item VariationItem(DesignVariation? v, int? designFreedom = null)
        {
            if (v == null) return new Item(Outcome.Warn, "variation", "no design-space variation measured");
            string detail = string.Create(CultureInfo.InvariantCulture,
                $"effective spread {v.EffectiveSpreadPct:0.##} % over {v.SampleCount} samples, {v.ExtremeWatertightCount}/{v.ExtremeTotalCount} extremes watertight");
            if (v.ExtremeWatertightCount < v.ExtremeTotalCount)
            {
                if (designFreedom == 5 && v.ExtremeWatertightCount > 0)
                    return new Item(Outcome.Pass, "variation", detail + " (non-watertight extremes acceptable at freedom level 5)");
                return new Item(Outcome.Warn, "variation", detail);
            }
            return new Item(Outcome.Pass, "variation", detail);
        }

        /// <summary>Exists, not empty and no template placeholder left.</summary>
        internal static Item CheckDocument(string label, string path)
        {
            if (!File.Exists(path)) return new Item(Outcome.Warn, label, "missing");
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new Item(Outcome.Warn, label, "empty");
            string? placeholder = TemplatePlaceholders.FirstOrDefault(p => text.Contains(p, StringComparison.Ordinal));
            return placeholder != null
                ? new Item(Outcome.Warn, label, $"still contains the template placeholder \"{placeholder}\"")
                : new Item(Outcome.Pass, label, "present and filled in");
        }

        /// <summary>Prints the checklist; exit 1 when any item failed.</summary>
        internal static int Finish(IReadOnlyList<Item> items, TextWriter? output = null)
        {
            TextWriter o = output ?? Console.Out;
            o.WriteLine();
            o.WriteLine("[PREFLIGHT] Checklist");
            foreach (Item i in items)
            {
                string tag = i.Outcome switch { Outcome.Pass => "PASS", Outcome.Warn => "WARN", _ => "FAIL" };
                o.WriteLine($"  [{tag}] {i.Step,-18} {i.Detail}");
            }
            bool failed = items.Any(i => i.Outcome == Outcome.Fail);
            int warnings = items.Count(i => i.Outcome == Outcome.Warn);
            o.WriteLine(failed ? "[PREFLIGHT] FAIL" : warnings > 0 ? $"[PREFLIGHT] PASS with {warnings} warning(s)" : "[PREFLIGHT] PASS");
            return failed ? 1 : 0;
        }
    }
}
