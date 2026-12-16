using System;
using System.IO;
using Xunit;
using FluidForge.Core;

namespace FluidForge.Tests
{
    public class ExecutableResolverTests
    {
        [Fact]
        public void ExpandHome_Expands_Tilde()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            Assert.Equal(home, ExecutableResolver.ExpandHome("~"));
            Assert.Equal(Path.Combine(home, "software", "bin", "tool"), ExecutableResolver.ExpandHome("~/software/bin/tool"));
            Assert.Equal(Path.Combine(home, "software", "bin", "tool"), ExecutableResolver.ExpandHome("~\\software\\bin\\tool"));
            Assert.Equal("/absolute/path", ExecutableResolver.ExpandHome("/absolute/path"));
            Assert.Equal("relative/path", ExecutableResolver.ExpandHome("relative/path"));
            Assert.Equal("", ExecutableResolver.ExpandHome(""));
        }

        [Fact]
        public void Resolve_Returns_Existing_File_Directly()
        {
            string tempFile = Path.GetTempFileName();
            try
            {
                string resolved = ExecutableResolver.Resolve(tempFile);
                Assert.Equal(tempFile, resolved);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [Fact]
        public void FindInPath_Finds_Standard_System_Command()
        {
            // On Windows 'cmd' or 'powershell' is available, on Linux 'sh' or 'ls'
            string cmdName = OperatingSystem.IsWindows() ? "cmd" : "sh";
            string? found = ExecutableResolver.FindInPath(cmdName);

            Assert.NotNull(found);
            Assert.True(File.Exists(found));
        }

        [Fact]
        public void Resolve_Returns_Command_When_Found_In_Path()
        {
            string cmdName = OperatingSystem.IsWindows() ? "cmd" : "sh";
            string resolved = ExecutableResolver.Resolve(cmdName);

            Assert.Equal(cmdName, resolved);
        }

        /// <summary>
        /// Fake home directory containing fallback candidates for every tool kind, so the tests behave identically
        /// on a laptop without solvers and on the solver server (where real fallbacks exist under the real home).
        /// </summary>
        private static string CreateFakeHomeWithFallbacks()
        {
            string home = Path.Combine(Path.GetTempPath(), "resolver_home_" + Guid.NewGuid().ToString("N"));
            FakeExecutable.CreatePlaceholder(Path.Combine(home, "software", "bin", "SU2_CFD"));
            FakeExecutable.CreatePlaceholder(Path.Combine(home, "software", "gmsh-4.11.1-Linux64", "bin", "gmsh"));
            FakeExecutable.CreatePlaceholder(Path.Combine(home, "miniconda", "bin", "mpirun"));
            return home;
        }

        [Theory]
        [InlineData("completely_unknown_executable_xyz_9999", "su2")]
        [InlineData("non_existent_gmsh_binary_12345", "gmsh")]
        [InlineData("custom_mpirun_nonexistent", "mpi")]
        [InlineData("/opt/custom/build/SU2_CFD", "su2")]
        public void Resolve_Never_Substitutes_An_Explicitly_Configured_Missing_Tool(string configured, string kind)
        {
            string home = CreateFakeHomeWithFallbacks();
            try
            {
                using var sw = new StringWriter();
                string resolved = ExecutableResolver.Resolve(configured, kind, sw, homeOverride: home);

                // The configured value is returned unchanged (execution then fails with "[CONFIG] Tool not found"),
                // although a fallback candidate of the same tool kind exists under the (fake) home directory.
                Assert.Equal(configured, resolved);
                Assert.DoesNotContain("fallback", sw.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(home, recursive: true);
            }
        }

        [Theory]
        [InlineData("SU2_CFD", "su2", "software/bin/SU2_CFD")]
        [InlineData("gmsh", "gmsh", "software/gmsh-4.11.1-Linux64/bin/gmsh")]
        public void Resolve_Uses_Fallback_Only_For_The_Default_Bare_Name(string configured, string kind, string relativeCandidate)
        {
            if (ExecutableResolver.FindInPath(configured) != null)
            {
                // The default name is on PATH: PATH wins and no fallback is consulted. Assert that branch instead,
                // so the test is meaningful (and green) on machines with and without the tool installed.
                Assert.Equal(configured, ExecutableResolver.Resolve(configured, kind, TextWriter.Null, Path.GetTempPath()));
                return;
            }

            string home = CreateFakeHomeWithFallbacks();
            try
            {
                using var sw = new StringWriter();
                string resolved = ExecutableResolver.Resolve(configured, kind, sw, homeOverride: home);

                string expected = Path.Combine(home, relativeCandidate.Replace('/', Path.DirectorySeparatorChar));
                Assert.Equal(expected, resolved);
                Assert.Contains("fallback", sw.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(home, recursive: true);
            }
        }

        [Theory]
        [InlineData("gmsh", "gmsh", true)]
        [InlineData("SU2_CFD", "su2", true)]
        [InlineData("mpirun", "mpi", true)]
        [InlineData("mpiexec", "mpi", true)]
        [InlineData("ccx", "ccx", true)]
        [InlineData("gmsh_custom", "gmsh", false)]
        [InlineData("/usr/local/bin/gmsh", "gmsh", false)]
        [InlineData("SU2_CFD_typo", "su2", false)]
        public void IsDefaultBareName_Recognizes_Only_Default_Tool_Names(string value, string kind, bool expected)
        {
            Assert.Equal(expected, ExecutableResolver.IsDefaultBareName(kind, value));
        }

        [Fact]
        public void DescribeMissingTool_Reports_Config_Error_For_Missing_Explicit_Tool()
        {
            string missing = "no_such_tool_" + Guid.NewGuid().ToString("N");
            string? message = ExecutableResolver.DescribeMissingTool(missing, "gmsh");
            Assert.Equal($"[CONFIG] Tool not found: {missing}", message);

            string existing = OperatingSystem.IsWindows() ? "cmd" : "sh";
            Assert.Null(ExecutableResolver.DescribeMissingTool(existing));
        }
    }
}
