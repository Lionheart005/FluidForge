using System;
using System.IO;
using System.Linq;
using Xunit;

using FluidForge.Cli;
using FluidForge.Core;

namespace FluidForge.Tests
{
    /// <summary>
    /// K3: <c>FluidForge --new-project</c> is the one implementation behind the CLI, <c>scripts/new-project.ps1</c>,
    /// the Control Room's "New project" dialog and the agent playbook. Runs against copies of the real templates in a
    /// temporary <c>projects</c> folder, so the repository is never touched.
    /// </summary>
    public class NewProjectCommandTests : IDisposable
    {
        private readonly string _projectsRoot;

        public NewProjectCommandTests()
        {
            string real = ProjectPaths.ResolveProjectsRoot() ?? throw new InvalidOperationException("src/projects/ not found");
            _projectsRoot = Path.Combine(Path.GetTempPath(), "ff-newproject-" + Guid.NewGuid().ToString("N"));
            foreach (var template in NewProjectCommand.Templates)
                CopyDirectory(Path.Combine(real, template.Folder), Path.Combine(_projectsRoot, template.Folder));
        }

        public void Dispose()
        {
            if (Directory.Exists(_projectsRoot)) Directory.Delete(_projectsRoot, recursive: true);
        }

        [Theory]
        [InlineData("3D")]
        [InlineData("2D")]
        [InlineData("Internal3D")]
        [InlineData("Vascular3D")]
        [InlineData("Fem")]
        public void Creates_A_Project_Without_Any_Placeholder_Left(string templateKey)
        {
            var template = NewProjectCommand.Templates.Single(t => t.Key == templateKey);
            string templateDir = Path.Combine(_projectsRoot, template.Folder);
            string before = Snapshot(templateDir);

            var result = NewProjectCommand.Create(_projectsRoot, "Propeller", templateKey);

            string dir = Path.Combine(_projectsRoot, "Propeller");
            Assert.Equal(dir, result.ProjectDirectory);
            Assert.True(File.Exists(Path.Combine(dir, "PropellerProject.cs")), "the project class file is renamed");
            Assert.False(File.Exists(Path.Combine(dir, "README.md")), "the template README describes the template, not the project");
            Assert.True(result.Replacements > 0);

            string[] files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            Assert.Equal(Directory.GetFiles(templateDir, "*", SearchOption.AllDirectories).Length - 1, files.Length);
            foreach (string file in files)
            {
                Assert.DoesNotContain(NewProjectCommand.BasePlaceholder, Path.GetFileName(file));
                Assert.DoesNotContain(NewProjectCommand.BasePlaceholder, File.ReadAllText(file));
            }
            Assert.Contains("namespace FluidForge.Projects.Propeller", File.ReadAllText(Path.Combine(dir, "PropellerProject.cs")));
            Assert.Equal(before, Snapshot(templateDir));
        }

        [Fact]
        public void Never_Copies_Control_Room_State_Build_Output_Or_Machine_Overrides_From_A_Template()
        {
            string template = Path.Combine(_projectsRoot, "_Template3D");
            Directory.CreateDirectory(Path.Combine(template, ".control-room"));
            File.WriteAllText(Path.Combine(template, ".control-room", "project_brief.json"), "{}");
            Directory.CreateDirectory(Path.Combine(template, "bin"));
            File.WriteAllText(Path.Combine(template, "bin", "x.dll"), "x");
            File.WriteAllText(Path.Combine(template, "simulation.local.json"), "{}");

            NewProjectCommand.Create(_projectsRoot, "Propeller", "3D");

            string dir = Path.Combine(_projectsRoot, "Propeller");
            Assert.False(Directory.Exists(Path.Combine(dir, ".control-room")));
            Assert.False(Directory.Exists(Path.Combine(dir, "bin")));
            Assert.False(File.Exists(Path.Combine(dir, "simulation.local.json")));
        }

        [Theory]
        [InlineData("1Bad")]
        [InlineData("has-hyphen")]
        [InlineData("has space")]
        [InlineData("MyProject")]
        [InlineData("MyProjectile")]
        [InlineData("MyVascularProject")]
        [InlineData("MyFemProject")]
        public void Refuses_Names_That_Would_Not_Compile_Or_Collide_With_A_Placeholder(string name)
        {
            Assert.Throws<ArgumentException>(() => NewProjectCommand.Create(_projectsRoot, name, "3D"));
            Assert.Equal(NewProjectCommand.Templates.Count, Directory.GetDirectories(_projectsRoot).Length);
        }

        [Fact]
        public void Refuses_An_Unknown_Template()
        {
            Assert.Throws<ArgumentException>(() => NewProjectCommand.Create(_projectsRoot, "Propeller", "UnknownTemplate"));
        }

        [Fact]
        public void Never_Overwrites_An_Existing_Project_Even_If_Only_The_Case_Differs()
        {
            NewProjectCommand.Create(_projectsRoot, "Propeller", "3D");
            File.WriteAllText(Path.Combine(_projectsRoot, "Propeller", "marker.txt"), "mine");

            Assert.Throws<InvalidOperationException>(() => NewProjectCommand.Create(_projectsRoot, "Propeller", "2D"));
            Assert.Throws<InvalidOperationException>(() => NewProjectCommand.Create(_projectsRoot, "propeller", "3D"));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(_projectsRoot, "Propeller", "marker.txt")));
        }

        [Fact]
        public void Every_Template_Folder_Of_The_Repository_Has_A_Command_Entry()
        {
            string real = ProjectPaths.ResolveProjectsRoot()!;
            var folders = Directory.GetDirectories(real).Select(Path.GetFileName)
                .Where(n => n!.StartsWith(ProjectPaths.TemplatePrefix, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal);
            Assert.Equal(folders, NewProjectCommand.Templates.Select(t => t.Folder).OrderBy(n => n, StringComparer.Ordinal));
        }

        private static string Snapshot(string dir)
            => string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => Path.GetRelativePath(dir, f) + ":" + File.ReadAllText(f).GetHashCode()));

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string d in Directory.GetDirectories(source)) CopyDirectory(d, Path.Combine(target, Path.GetFileName(d)));
            foreach (string f in Directory.GetFiles(source)) File.Copy(f, Path.Combine(target, Path.GetFileName(f)));
        }
    }
}
