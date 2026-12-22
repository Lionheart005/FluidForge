using System;
using System.IO;
using System.Linq;
using Xunit;

using FluidForge.Cli;
using FluidForge.Core;

namespace FluidForge.Tests
{
    /// <summary>
    /// SI-10 option (A): the optional second project root <c>src/projects-private/</c> next to <c>src/projects/</c>.
    /// Runs entirely in a temporary <c>src/</c> tree (explicit root paths), so neither the repository nor the
    /// environment is touched.
    /// </summary>
    public class PrivateProjectsRootTests : IDisposable
    {
        private readonly string _src;
        private readonly string _publicRoot;
        private readonly string _privateRoot;

        public PrivateProjectsRootTests()
        {
            _src = Path.Combine(Path.GetTempPath(), "ff-private-" + Guid.NewGuid().ToString("N"), "src");
            _publicRoot = Path.Combine(_src, "projects");
            _privateRoot = Path.Combine(_src, "projects-private");
            Directory.CreateDirectory(_publicRoot);
        }

        public void Dispose()
        {
            string? parent = Path.GetDirectoryName(_src);
            if (parent != null && Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }

        private void Make(string root, params string[] names)
        {
            foreach (string name in names) Directory.CreateDirectory(Path.Combine(root, name));
        }

        [Fact]
        public void A_Missing_Private_Root_Is_Ignored()
        {
            Make(_publicRoot, "Alpha", "Beta", "_Template3D", "bin");

            Assert.False(Directory.Exists(_privateRoot));
            Assert.Null(ProjectPaths.ResolvePrivateProjectsRoot(_publicRoot));
            Assert.Equal(new[] { _publicRoot }, ProjectPaths.ResolveProjectsRoots(_publicRoot));
            Assert.Equal(new[] { "Alpha", "Beta" }, ProjectPaths.ListProjectNames(_publicRoot));
            Assert.Equal(Path.Combine(_publicRoot, "Alpha"), ProjectPaths.ResolveProjectDirectory("Alpha", _publicRoot));
            Assert.Null(ProjectPaths.ResolveProjectDirectory("Gamma", _publicRoot));
        }

        [Fact]
        public void Both_Roots_Are_Listed_And_Resolved_Together()
        {
            Make(_publicRoot, "Alpha", "_Template3D");
            Make(_privateRoot, "Secret", "zeta", "obj", ".hidden");

            Assert.Equal(_privateRoot, ProjectPaths.ResolvePrivateProjectsRoot(_publicRoot));
            Assert.Equal(new[] { _publicRoot, _privateRoot }, ProjectPaths.ResolveProjectsRoots(_publicRoot));
            Assert.Equal(new[] { "Alpha", "Secret", "zeta" }, ProjectPaths.ListProjectNames(_publicRoot));
            Assert.Equal(Path.Combine(_privateRoot, "Secret"), ProjectPaths.ResolveProjectDirectory("secret", _publicRoot));
            Assert.Equal(Path.Combine(_publicRoot, "Alpha"), ProjectPaths.ResolveProjectDirectory("Alpha", _publicRoot));
        }

        [Fact]
        public void A_Name_In_Both_Roots_Fails_Fast_Case_Insensitively()
        {
            Make(_publicRoot, "Alpha", "Shared");
            Make(_privateRoot, "Secret", "shared");

            var list = Assert.Throws<InvalidOperationException>(() => ProjectPaths.ListProjectNames(_publicRoot));
            Assert.Contains("collision", list.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("projects-private", list.Message);

            var resolve = Assert.Throws<InvalidOperationException>(() => ProjectPaths.ResolveProjectDirectory("Shared", _publicRoot));
            Assert.Contains("collision", resolve.Message, StringComparison.OrdinalIgnoreCase);

            // Names without a clash are still resolvable.
            Assert.Equal(Path.Combine(_privateRoot, "Secret"), ProjectPaths.ResolveProjectDirectory("Secret", _publicRoot));
        }

        [Fact]
        public void New_Project_Defaults_To_The_Public_Root_And_Creates_Private_On_Request()
        {
            string realRoot = ProjectPaths.ResolveProjectsRoot() ?? throw new InvalidOperationException("src/projects/ not found");
            string template = NewProjectCommand.Templates.Single(t => t.Key == "3D").Folder;
            CopyDirectory(Path.Combine(realRoot, template), Path.Combine(_publicRoot, template));

            var pub = NewProjectCommand.Create(_publicRoot, "PublicOne", "3D");
            Assert.Equal(Path.Combine(_publicRoot, "PublicOne"), pub.ProjectDirectory);
            Assert.False(Directory.Exists(_privateRoot), "without --private the private root is not created");

            var priv = NewProjectCommand.Create(_publicRoot, "PrivateOne", "3D", isPrivate: true);
            Assert.Equal(Path.Combine(_privateRoot, "PrivateOne"), priv.ProjectDirectory);
            Assert.True(File.Exists(Path.Combine(_privateRoot, "PrivateOne", "PrivateOneProject.cs")));
            Assert.False(Directory.Exists(Path.Combine(_publicRoot, "PrivateOne")));
            Assert.Equal(new[] { "PrivateOne", "PublicOne" }, ProjectPaths.ListProjectNames(_publicRoot));
        }

        [Fact]
        public void New_Project_Refuses_A_Name_That_Exists_In_The_Other_Root()
        {
            string realRoot = ProjectPaths.ResolveProjectsRoot() ?? throw new InvalidOperationException("src/projects/ not found");
            string template = NewProjectCommand.Templates.Single(t => t.Key == "3D").Folder;
            CopyDirectory(Path.Combine(realRoot, template), Path.Combine(_publicRoot, template));
            Make(_publicRoot, "Taken");
            Make(_privateRoot, "Hidden");

            var toPrivate = Assert.Throws<InvalidOperationException>(() => NewProjectCommand.Create(_publicRoot, "taken", "3D", isPrivate: true));
            Assert.Contains("already exists", toPrivate.Message);
            var toPublic = Assert.Throws<InvalidOperationException>(() => NewProjectCommand.Create(_publicRoot, "Hidden", "3D"));
            Assert.Contains("already exists", toPublic.Message);
            Assert.False(Directory.Exists(Path.Combine(_privateRoot, "taken")));
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string dir in Directory.GetDirectories(source))
            {
                string name = Path.GetFileName(dir);
                if (name is "bin" or "obj") continue;
                CopyDirectory(dir, Path.Combine(target, name));
            }
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
    }
}
