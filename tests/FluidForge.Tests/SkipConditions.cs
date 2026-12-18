using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Xunit;

using FluidForge.Core;

namespace FluidForge.Tests
{
    /// <summary>
    /// K11 criterion 3 ("skips honestly"): a test that cannot run here must be reported as <b>skipped</b>, not as
    /// passed. An early <c>return</c> inside a <c>[Fact]</c> counts as a pass in xUnit and hides that nothing was checked.
    /// </summary>
    public sealed class OptInFactAttribute : FactAttribute
    {
        /// <param name="variable">Environment variable that must be <c>1</c> for the test to run.</param>
        /// <param name="what">What the test does when it runs (shown in the skip reason).</param>
        public OptInFactAttribute(string variable, string what)
        {
            if (!string.Equals(Environment.GetEnvironmentVariable(variable), "1", StringComparison.Ordinal))
                Skip = $"Opt-in measurement: set {variable}=1 to run {what}.";
        }
    }

    /// <summary>Runs only when every listed repository-relative file exists (e.g. results of an earlier live run).</summary>
    public sealed class RequiresRepositoryFilesFactAttribute : FactAttribute
    {
        public RequiresRepositoryFilesFactAttribute(params string[] relativePaths)
        {
            string? root = ProjectPaths.ResolveRepositoryRoot();
            string[] missing = root == null
                ? relativePaths
                : relativePaths.Where(p => !File.Exists(Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
            if (missing.Length > 0)
                Skip = $"Input files missing (produced by an earlier live run): {string.Join(", ", missing)}.";
        }
    }

    /// <summary>Runs only on Linux when the given absolute executable exists (live probe of an installed tool).</summary>
    public sealed class RequiresLinuxExecutableFactAttribute : FactAttribute
    {
        public RequiresLinuxExecutableFactAttribute(string executable)
        {
            if (!OperatingSystem.IsLinux() || !File.Exists(executable))
                Skip = $"Live probe: needs Linux with {executable} installed.";
        }
    }

    /// <summary>
    /// Runs only where PicoGK's native runtime can be loaded. The NuGet package ships it for Windows; on Linux it is
    /// compiled separately (setup_server.sh, $PICOGK_BUILD_DIR) and copied next to the build output when present.
    /// Without it, voxel tests are skipped with this reason instead of failing on "Failed to load PicoGK library".
    /// </summary>
    public sealed class RequiresPicoGkFactAttribute : FactAttribute
    {
        private static readonly Lazy<bool> Available = new(() =>
        {
            foreach (string name in new[] { "picogk.26.2", "picogk" })
            {
                if (NativeLibrary.TryLoad(name, typeof(PicoGK.Library).Assembly, DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories, out _))
                    return true;
            }
            return false;
        });

        public RequiresPicoGkFactAttribute()
        {
            if (!Available.Value)
                Skip = "PicoGK native runtime not found (Linux: build PicoGK, see src/FluidForge/setup_server.sh; the build copies $PICOGK_BUILD_DIR/lib/picogk.so next to the output).";
        }
    }
}
