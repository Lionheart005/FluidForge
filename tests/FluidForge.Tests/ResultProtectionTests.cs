using System;
using System.IO;
using Xunit;

using FluidForge.Core;

namespace FluidForge.Tests
{
    /// <summary>
    /// K5: finished results are read-only between FluidForge commands; running or aborted runs stay writable so that
    /// --resume works. Uses only the file attribute / mode, so it is independent of the user (root could still write).
    /// </summary>
    public sealed class ResultProtectionTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_protect_" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            ResultProtection.Release(_root);
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private string Run(string relative, string status)
        {
            string dir = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.Combine(dir, RunJournal.DirectoryName));
            File.WriteAllText(Path.Combine(dir, RunInfoWriter.FileName), $"{{\"Format\":1,\"Project\":\"P\",\"Status\":\"{status}\"}}");
            File.WriteAllText(Path.Combine(dir, "results.csv"), "Iteration;Variant;Fitness\n0;0;1.0\n");
            File.WriteAllText(Path.Combine(dir, "spec-history.json"), "{}");
            File.WriteAllText(Path.Combine(dir, RunJournal.DirectoryName, RunJournal.FileName), "{}\n");
            File.WriteAllText(Path.Combine(dir, "thumbnail.png"), "png");
            Directory.CreateDirectory(Path.Combine(dir, "OpenFoamCase_Gen0_Var0"));
            File.WriteAllText(Path.Combine(dir, "OpenFoamCase_Gen0_Var0", "case.json"), "{}");
            return dir;
        }

        [Fact]
        public void Completed_Runs_Are_Sealed_Running_And_Aborted_Runs_Stay_Writable()
        {
            string done = Run("workflow/cfd_opt", RunInfo.StatusCompleted);
            string running = Run("workflow/fem", RunInfo.StatusRunning);
            string aborted = Run("single", RunInfo.StatusAborted);

            int sealedFiles = ResultProtection.SealCompleted(_root);

            Assert.Equal(4, sealedFiles); // run-info.json, results.csv, spec-history.json, resume/journal.jsonl
            Assert.True(ResultProtection.IsReadOnly(Path.Combine(done, "results.csv")));
            Assert.True(ResultProtection.IsReadOnly(Path.Combine(done, RunJournal.DirectoryName, RunJournal.FileName)));
            Assert.False(ResultProtection.IsReadOnly(Path.Combine(done, "thumbnail.png")), "images are not evidence");
            Assert.False(ResultProtection.IsReadOnly(Path.Combine(done, "OpenFoamCase_Gen0_Var0", "case.json")), "solver cases are skipped");
            Assert.False(ResultProtection.IsReadOnly(Path.Combine(running, "results.csv")));
            Assert.False(ResultProtection.IsReadOnly(Path.Combine(aborted, "results.csv")));

            Assert.Equal(0, ResultProtection.SealCompleted(_root));
        }

        [Fact]
        public void Release_Makes_Sealed_Results_Writable_For_The_Next_Command()
        {
            string done = Run("", RunInfo.StatusCompleted);
            ResultProtection.SealCompleted(_root);

            Assert.Equal(4, ResultProtection.Release(_root));

            File.AppendAllText(Path.Combine(done, "results.csv"), "1;0;2.0\n");
            Assert.False(ResultProtection.IsReadOnly(Path.Combine(done, "spec-history.json")));
        }

        [Fact]
        public void A_Missing_Results_Folder_Is_Not_An_Error()
        {
            Assert.Equal(0, ResultProtection.Release(Path.Combine(_root, "nothing")));
            Assert.Equal(0, ResultProtection.SealCompleted(Path.Combine(_root, "nothing")));
        }
    }
}
