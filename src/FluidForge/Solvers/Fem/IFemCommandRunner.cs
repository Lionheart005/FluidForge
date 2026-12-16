using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace FluidForge.Solvers.Fem
{
    public sealed record FemCommandResult(
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut,
        TimeSpan Elapsed);

    /// <summary>
    /// Abstraction over external FEM tool execution (<c>gmsh</c>, <c>ccx</c>) so unit tests
    /// can mock process invocations without requiring installed binaries.
    /// </summary>
    public interface IFemCommandRunner
    {
        FemCommandResult Run(
            string executable,
            string arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            int timeoutSeconds = 600);
    }

    public sealed class ProcessFemCommandRunner : IFemCommandRunner
    {
        public static ProcessFemCommandRunner Default { get; } = new();

        public FemCommandResult Run(
            string executable,
            string arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            int timeoutSeconds = 600)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executable);
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

            var sw = Stopwatch.StartNew();
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (environmentVariables != null)
            {
                foreach (var kvp in environmentVariables)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key))
                        startInfo.Environment[kvp.Key] = kvp.Value ?? string.Empty;
                }
            }

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException($"Failed to start process '{executable} {arguments}'.");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new InvalidOperationException(
                    $"[CONFIG] Tool not found: {executable} ({ex.Message}). Check GmshPath / CalculixPath in solvers/fem.json.", ex);
            }

            process.StandardInput.Close();

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            int timeoutMs = timeoutSeconds <= 0 ? int.MaxValue : (int)Math.Min((long)timeoutSeconds * 1000L, int.MaxValue);
            bool exited = process.WaitForExit(timeoutMs);
            bool timedOut = false;

            if (!exited)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(5000); } catch { }
            }

            string stdout = stdoutTask.Wait(TimeSpan.FromSeconds(5)) ? stdoutTask.Result : string.Empty;
            string stderr = stderrTask.Wait(TimeSpan.FromSeconds(5)) ? stderrTask.Result : string.Empty;
            sw.Stop();

            int exitCode = timedOut ? -1 : process.ExitCode;
            return new FemCommandResult(exitCode, stdout, stderr, timedOut, sw.Elapsed);
        }
    }
}
