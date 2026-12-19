using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace FluidForge.Mcp;

/// <summary>Result of one FluidForge CLI invocation.</summary>
public sealed record CliResult(int ExitCode, string Output, bool TimedOut, string CommandLine);

/// <summary>
/// Runs the FluidForge CLI as a subprocess. Locates the repository (FLUIDFORGE_REPO, else upwards from the working
/// directory and from this tool's own location) and prefers the built <c>src/FluidForge/bin/Debug/net9.0/FluidForge.dll</c>
/// over <c>dotnet run</c> so a tool call never triggers a rebuild of the core.
/// </summary>
public sealed class FluidForgeCli
{
    private static readonly Regex ProjectName = new("^[A-Za-z][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Longest output returned to the agent (the tail is kept: verdicts are printed last).</summary>
    public const int MaxOutputChars = 60_000;

    public string RepoRoot { get; }
    public string Dotnet { get; }
    public TimeSpan Timeout { get; }

    public FluidForgeCli(string? repoRoot = null, string? dotnet = null, TimeSpan? timeout = null)
    {
        RepoRoot = repoRoot ?? ResolveRepoRoot() ?? throw new InvalidOperationException(
            "FluidForge repository not found: set FLUIDFORGE_REPO or start the MCP server inside the repository.");
        Dotnet = dotnet ?? Environment.GetEnvironmentVariable("FLUIDFORGE_DOTNET") ?? "dotnet";
        Timeout = timeout ?? TimeSpan.FromMinutes(30);
    }

    public static string? ResolveRepoRoot()
    {
        string? env = Environment.GetEnvironmentVariable("FLUIDFORGE_REPO");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "FluidForge.sln"))) return Path.GetFullPath(env);
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? d = new(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "FluidForge.sln"))) return d.FullName;
        }
        return null;
    }

    public static void ValidateProject(string project)
    {
        if (string.IsNullOrWhiteSpace(project) || !ProjectName.IsMatch(project))
            throw new ArgumentException($"Invalid project name '{project}': use the folder name under src/projects/.");
    }

    public string AppDll => Path.Combine(RepoRoot, "src", "FluidForge", "bin", "Debug", "net9.0", "FluidForge.dll");

    public async Task<CliResult> RunAsync(string project, IReadOnlyList<string> flags, CancellationToken ct = default)
    {
        ValidateProject(project);
        var psi = new ProcessStartInfo(Dotnet)
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (File.Exists(AppDll))
        {
            psi.ArgumentList.Add(AppDll);
        }
        else
        {
            foreach (string a in new[] { "run", "--project", Path.Combine("src", "FluidForge"), "--" }) psi.ArgumentList.Add(a);
        }
        psi.ArgumentList.Add(project);
        foreach (string f in flags) psi.ArgumentList.Add(f);
        string commandLine = $"{Dotnet} {string.Join(' ', psi.ArgumentList)}";

        var output = new StringBuilder();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return new CliResult(-1, Tail(output.ToString()), TimedOut: true, commandLine);
        }
        process.WaitForExit();
        return new CliResult(process.ExitCode, Tail(output.ToString()), TimedOut: false, commandLine);
    }

    public static string Tail(string text)
        => text.Length <= MaxOutputChars ? text : "[... output truncated ...]\n" + text[^MaxOutputChars..];

    /// <summary>Result directories of a project: results/&lt;Project&gt;/ and results/&lt;Project&gt;/workflow/&lt;step&gt;/.</summary>
    public IEnumerable<(string Label, string Path)> ResultDirectories(string project)
    {
        ValidateProject(project);
        string root = System.IO.Path.Combine(RepoRoot, "results", project);
        if (Directory.Exists(root)) yield return ("(single loop)", root);
        string workflow = System.IO.Path.Combine(root, "workflow");
        if (Directory.Exists(workflow))
            foreach (string step in Directory.GetDirectories(workflow).OrderBy(s => s, StringComparer.Ordinal))
                yield return ($"workflow/{System.IO.Path.GetFileName(step)}", step);
    }
}
