using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FluidForge.Mcp;

/// <summary>
/// MCP tools exposing FluidForge's deterministic verification gates to workspace agents (plan section 5.2). Each tool
/// is a thin wrapper around a CLI flag or a file the CLI wrote; nothing here computes physics or calls an LLM.
/// </summary>
[McpServerToolType]
public sealed class FluidForgeTools
{
    private readonly FluidForgeCli _cli;

    public FluidForgeTools(FluidForgeCli cli) => _cli = cli;

    /// <summary>Invalid input is reported to the agent with its reason (an McpException message reaches the client).</summary>
    private static string Valid(string project)
    {
        try { FluidForgeCli.ValidateProject(project); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }
        return project;
    }

    [McpServerTool(Name = "check_project"), Description(
        "Validates a FluidForge project without running solvers (FluidForge <project> --check): config files, presets, " +
        "preset overrides, workflow DAG, schemas and the agent logbook. Returns the exit code and the full report.")]
    public async Task<string> CheckProject(
        [Description("Project folder name under src/projects/, e.g. TwoTierRing")] string project,
        CancellationToken ct = default)
        => Format(await _cli.RunAsync(Valid(project), new[] { "--check" }, ct));

    [McpServerTool(Name = "smoke_test_and_render"), Description(
        "Generates the geometry at deterministic parameter probes and renders the Engineering Inspection Sheet " +
        "(FluidForge <project> --smoke-test --render). Geometry kernel only, no CFD/FEM. Returns the report and the paths " +
        "of inspection-sheet.png / parameter-strip.png, which the engineer should look at.")]
    public async Task<string> SmokeTestAndRender(
        [Description("Project folder name under src/projects/")] string project,
        CancellationToken ct = default)
        => Format(await _cli.RunAsync(Valid(project), new[] { "--smoke-test", "--render" }, ct));

    [McpServerTool(Name = "explain_workflow"), Description(
        "Resolves the project's Level-1/Level-2 pipeline without running solvers (FluidForge <project> --explain-workflow " +
        "--format json --out results/<project>/workflow-graph.json, where the Control Room reads it) and returns the graph JSON.")]
    public async Task<string> ExplainWorkflow(
        [Description("Project folder name under src/projects/")] string project,
        CancellationToken ct = default)
    {
        string relative = Path.Combine("results", Valid(project), "workflow-graph.json");
        CliResult run = await _cli.RunAsync(project, new[] { "--explain-workflow", "--format", "json", "--out", relative }, ct);
        string file = Path.Combine(_cli.RepoRoot, relative);
        return run.ExitCode == 0 && File.Exists(file) ? $"exit code 0 (passed), written to {relative}\n\n{FluidForgeCli.Tail(File.ReadAllText(file))}" : Format(run);
    }

    [McpServerTool(Name = "get_diagnose_json"), Description(
        "Regenerates and returns diagnose.json for every result directory of the project (FluidForge <project> --diagnose): " +
        "failure breakdown by stage and reason, tightest constraints, parameters pinned at bounds, ARD relevance, champion, " +
        "Pareto/hypervolume and the honest outcome against the reference specification.")]
    public async Task<string> GetDiagnoseJson(
        [Description("Project folder name under src/projects/")] string project,
        CancellationToken ct = default)
    {
        CliResult run = await _cli.RunAsync(Valid(project), new[] { "--diagnose" }, ct);
        var files = CollectFiles(project, "diagnose.json");
        if (files.Count == 0) return Format(run);
        return Compose($"exit code {run.ExitCode}", files);
    }

    [McpServerTool(Name = "get_preset_diff"), Description(
        "Returns preset-diff.json of every result directory: each key the tested preset sets with preset value vs. " +
        "effective value, Overridden / RepeatsPreset status, gate flag and whether the brief allows it. Read-only; the file " +
        "is written with effective-config.json when a run starts.")]
    public Task<string> GetPresetDiff(
        [Description("Project folder name under src/projects/")] string project)
    {
        var files = CollectFiles(Valid(project), "preset-diff.json");
        return Task.FromResult(files.Count == 0
            ? $"No preset-diff.json under results/{project}/ yet. It is written with effective-config.json at the start of a run."
            : Compose("read-only", files));
    }

    internal List<(string Label, JsonNode? Json, string? Error)> CollectFiles(string project, string fileName)
    {
        var list = new List<(string, JsonNode?, string?)>();
        foreach (var (label, dir) in _cli.ResultDirectories(project))
        {
            string path = Path.Combine(dir, fileName);
            if (!File.Exists(path)) continue;
            try { list.Add((label, JsonNode.Parse(File.ReadAllText(path)), null)); }
            catch (JsonException ex) { list.Add((label, null, ex.Message)); }
        }
        return list;
    }

    private static string Compose(string header, List<(string Label, JsonNode? Json, string? Error)> files)
    {
        var result = new JsonObject { ["status"] = header };
        foreach (var (label, json, error) in files)
            result[label] = json?.DeepClone() ?? new JsonObject { ["error"] = error };
        return FluidForgeCli.Tail(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Format(CliResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.TimedOut ? "TIMED OUT (process killed)" : $"exit code {r.ExitCode} ({(r.ExitCode == 0 ? "passed" : "failed")})");
        sb.AppendLine($"command: {r.CommandLine}");
        sb.AppendLine();
        sb.Append(r.Output);
        return sb.ToString();
    }
}
