using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Solvers.Fem.Verification;

namespace FluidForge.Cli
{
    /// <summary>
    /// <c>--verify-fem [--preset P[,P2]] [--case C[,C2]] [--out DIR] [--threads N]</c>: runs the Phase 5.1 WP9 FEM
    /// verification benchmark suite with the real Gmsh + CalculiX toolchain and writes
    /// <c>DIR/verification-report.json</c> (default <c>results/verification</c>). Exit code 1 if any benchmark fails.
    /// </summary>
    public static class VerifyFemCommand
    {
        public const string Flag = "--verify-fem";

        public static bool IsRequested(string[] args) => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

        public static int Run(string[] args)
        {
            string? Value(string name)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
                    if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return args[i].Substring(name.Length + 1);
                }
                return null;
            }

            IEnumerable<string> presets = Value("--preset")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                          ?? FemBenchmarkSuite.Presets;
            IEnumerable<string> cases = Value("--case")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                        ?? FemBenchmarkSuite.CaseNames;
            string outDir = Value("--out") ?? Path.Combine("results", "verification");
            int threads = int.TryParse(Value("--threads"), out int t) && t > 0 ? t : Math.Max(1, Math.Min(8, Environment.ProcessorCount));

            string workDir = Path.Combine(outDir, "cases");
            List<FemBenchmarkOutcome> outcomes = FemBenchmarkSuite.Run(presets, cases, workDir, Console.WriteLine, threads);
            string reportPath = Path.Combine(outDir, "verification-report.json");
            FemBenchmarkSuite.WriteReport(reportPath, outcomes);

            int failed = outcomes.Count(o => !o.Pass);
            Console.WriteLine($"[VERIFY] {outcomes.Count - failed}/{outcomes.Count} benchmark runs passed. Report: {reportPath}");
            return failed == 0 ? 0 : 1;
        }
    }
}
