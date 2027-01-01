using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// <c>FluidForge --new-project &lt;Name&gt; [--template 3D|2D|Internal3D|Vascular3D|Fem]</c>: creates
    /// <c>src/projects/&lt;Name&gt;/</c> from a template and replaces the placeholder name in file names, class names,
    /// namespaces and JSON headers.
    ///
    /// <para>
    /// The single implementation behind every way of creating a project: the CLI, <c>scripts/new-project.ps1</c>
    /// (a thin wrapper), the Control Room's <i>New project</i> dialog and the agent playbook. Cross-platform and
    /// deterministic; it never overwrites anything and leaves the template untouched.
    /// </para>
    /// </summary>
    internal static class NewProjectCommand
    {
        public const string Flag = "--new-project";
        public const string TemplateFlag = "--template";

        /// <summary>SI-10: create the project in the optional <c>src/projects-private/</c> root instead of <c>src/projects/</c>.</summary>
        public const string PrivateFlag = "--private";

        /// <summary>A template folder and the placeholder word its files use.</summary>
        public sealed record Template(string Key, string Folder, string Placeholder, string Description);

        /// <summary>The word every template shares; 2D, internal and vascular templates add their own on top.</summary>
        public const string BasePlaceholder = "MyProject";

        public static readonly IReadOnlyList<Template> Templates = new[]
        {
            new Template("3D", ProjectPaths.TemplateDirectoryName, BasePlaceholder, "external flow 3D (PicoGK -> Gmsh 3D -> SU2)"),
            new Template("2D", ProjectPaths.Template2DDirectoryName, "MyProject2D", "external flow 2D (Planar2D -> Gmsh 2D -> SU2)"),
            new Template("Internal3D", ProjectPaths.TemplateInternal3DDirectoryName, "MyInternalProject", "internal flow 3D (PicoGK + ShapeKernel -> OpenFOAM)"),
            new Template("Vascular3D", "_TemplateVascular3D", "MyVascularProject", "vascular branched channels (Kernels.Vascular -> OpenFOAM)"),
            new Template("Fem", ProjectPaths.TemplateFemDirectoryName, "MyFemProject", "structural FEM (PicoGK solid -> CalculiX, no CFD)")
        };

        /// <summary>Files whose content carries the placeholder; everything else (STL, images) is copied unchanged.</summary>
        private static readonly string[] TextExtensions = { ".cs", ".json" };

        /// <summary>Never copied from a template: engineer/agent state, build output and machine-specific overrides.</summary>
        private static readonly string[] SkippedDirectories = { ".control-room", "bin", "obj" };

        public sealed record Result(string ProjectDirectory, Template Template, IReadOnlyList<string> RenamedFiles, int Replacements);

        public static bool IsRequested(string[] args)
            => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase) || a.StartsWith(Flag + "=", StringComparison.OrdinalIgnoreCase));

        public static int Run(string[] args)
        {
            string? name = Value(args, Flag);
            string templateKey = Value(args, TemplateFlag) ?? "3D";
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Usage: FluidForge {Flag} <Name> [{TemplateFlag} {string.Join("|", Templates.Select(t => t.Key))}] [{PrivateFlag}]");

            string projectsRoot = ProjectPaths.ResolveProjectsRoot()
                ?? throw new DirectoryNotFoundException("src/projects/ was not found (run from the repository).");
            bool isPrivate = args.Any(a => a.Trim().Equals(PrivateFlag, StringComparison.OrdinalIgnoreCase));

            Result result = Create(projectsRoot, name, templateKey, isPrivate);
            string rootName = isPrivate ? ProjectPaths.PrivateProjectsDirectoryName : ProjectPaths.ProjectsDirectoryName;
            Console.WriteLine($"{OutputConventions.SystemTag} Created src/{rootName}/{name}/ from {result.Template.Folder} ({result.Template.Description}).");
            foreach (string file in result.RenamedFiles) Console.WriteLine($"    {file}");
            Console.WriteLine($"    {result.Replacements} occurrence(s) of the placeholder replaced.");
            Console.WriteLine(NextSteps(name, result.Template, rootName));
            return 0;
        }

        /// <summary>
        /// Copies the template and substitutes the name. Throws without touching anything if the name is not usable.
        /// The templates always come from <paramref name="projectsRoot"/> (<c>src/projects/</c>); with
        /// <paramref name="isPrivate"/> the new folder is created in the sibling <c>src/projects-private/</c> (SI-10).
        /// A name that already exists in EITHER root is refused.
        /// </summary>
        public static Result Create(string projectsRoot, string name, string templateKey, bool isPrivate = false)
        {
            Template template = Templates.FirstOrDefault(t => t.Key.Equals(templateKey, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown template '{templateKey}'. Choose one of: {string.Join(", ", Templates.Select(t => t.Key))}.");

            // The name becomes a C# class name and namespace segment: hyphens, spaces or a leading digit would fail
            // in the next build with a less obvious compiler error.
            if (!Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9_]{0,63}$"))
                throw new ArgumentException($"Invalid project name '{name}'. Start with a letter, then letters, digits or underscores -- "
                    + $"it also becomes the class name ({name}Project) and namespace (FluidForge.Projects.{name}).");
            if (name.Contains(BasePlaceholder, StringComparison.OrdinalIgnoreCase) || Templates.Any(t => t.Placeholder.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"'{name}' is or contains a template placeholder ({BasePlaceholder}) and cannot be used as a project name.");

            string source = Path.Combine(projectsRoot, template.Folder);
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Template folder missing: src/projects/{template.Folder}/.");

            // Case-insensitive: Linux is case-sensitive, Windows is not; two folders differing only in case would
            // collide on the other platform.
            // The name must be unique across BOTH roots (SI-10), otherwise ProjectPaths would fail fast later.
            string privateRoot = ProjectPaths.PrivateRootPathFor(projectsRoot);
            foreach ((string root, string label) in new[] { (projectsRoot, ProjectPaths.ProjectsDirectoryName), (privateRoot, ProjectPaths.PrivateProjectsDirectoryName) })
            {
                if (!Directory.Exists(root)) continue;
                string? existing = Directory.GetDirectories(root).Select(Path.GetFileName)
                    .FirstOrDefault(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    throw new InvalidOperationException($"src/{label}/{existing}/ already exists. Nothing is overwritten -- choose another name.");
            }

            string targetRoot = isPrivate ? privateRoot : projectsRoot;
            string target = Path.Combine(targetRoot, name);
            var renamed = new List<string>();
            int replacements = 0;
            try
            {
                CopyTemplate(source, target, source);
                // The template README describes the template itself and would mislead in a new project.
                File.Delete(Path.Combine(target, "README.md"));

                foreach (string file in Directory.GetFiles(target, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                {
                    string fileName = Path.GetFileName(file);
                    string newName = Substitute(fileName, template, name, out _);
                    string current = file;
                    if (newName != fileName)
                    {
                        current = Path.Combine(Path.GetDirectoryName(file)!, newName);
                        File.Move(file, current);
                        renamed.Add($"{fileName} -> {newName}");
                    }
                    if (!TextExtensions.Contains(Path.GetExtension(current).ToLowerInvariant())) continue;
                    string text = File.ReadAllText(current);
                    string replaced = Substitute(text, template, name, out int count);
                    if (count == 0) continue;
                    File.WriteAllText(current, replaced, new UTF8Encoding(false));
                    replacements += count;
                }
            }
            catch
            {
                // Never leave a half-created project behind: the next attempt would find the folder and refuse.
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                throw;
            }
            return new Result(target, template, renamed, replacements);
        }

        /// <summary>
        /// Replaces the template's own placeholder first (e.g. <c>MyProject2D</c>), then the shared base word
        /// <c>MyProject</c> -- the order of the former script, so <c>MyProject2D</c> never becomes <c>&lt;Name&gt;2D</c>.
        /// </summary>
        private static string Substitute(string text, Template template, string name, out int count)
        {
            count = 0;
            foreach (string word in new[] { template.Placeholder, BasePlaceholder }.Distinct())
            {
                count += Regex.Matches(text, Regex.Escape(word)).Count;
                text = text.Replace(word, name);
            }
            return text;
        }

        private static void CopyTemplate(string source, string target, string templateRoot)
        {
            Directory.CreateDirectory(target);
            foreach (string dir in Directory.GetDirectories(source))
            {
                if (SkippedDirectories.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)) continue;
                CopyTemplate(dir, Path.Combine(target, Path.GetFileName(dir)), templateRoot);
            }
            foreach (string file in Directory.GetFiles(source))
            {
                if (file.EndsWith(JsonConfigLoader.MachineSpecificSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
        }

        private static string? Value(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].Trim();
                if (a.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)) return a.Substring(flag.Length + 1).Trim();
                if (a.Equals(flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return args[i + 1].Trim();
            }
            return null;
        }

        private static string NextSteps(string name, Template template, string rootName = ProjectPaths.ProjectsDirectoryName)
        {
            string dir = $"src/{rootName}/{name}";
            string verify =
                "    Verify:\n"
                + "      dotnet build FluidForge.sln\n"
                + $"      dotnet run --project src/FluidForge --no-build -- {name} --check\n"
                + $"      dotnet run --project src/FluidForge --no-build -- {name} --smoke-test --render\n"
                + $"    Run locally:  dotnet run --project src/FluidForge --no-build -- {name}\n"
                + $"    Run on a server (Windows):  .\\scripts\\sim.ps1 run -Project {name}\n"
                + $"    The template stays untouched; results go to results/{name}/. The folder is local (gitignored).";
            if (template.Key == "Vascular3D")
                return "\nNext steps (docs/vascular-routing.md):\n"
                    + $"    1. Problem     {dir}/{name}Problem.cs -- ports, keep-in space, keep-out obstacles\n"
                    + $"    2. Parameters  {dir}/project.json -- DNA bounds, cross-section profile, wall thickness\n"
                    + $"    3. Fluid       {dir}/solvers/openfoam.json -- fluid properties, inlet flow rate\n"
                    + verify;
            if (template.Key == "Fem")
                return "\nNext steps (docs/creating-a-project.md):\n"
                    + $"    1. Geometry    {dir}/{name}GeometryGenerator.cs -- your solid part + named boundary zones\n"
                    + $"    2. Load case   {dir}/solvers/fem.json -- material, supports and loads on those zones\n"
                    + $"    3. Fitness     {dir}/{name}FitnessCalculator.cs -- mass / stress / stiffness objectives\n"
                    + $"    4. Parameters  {dir}/project.json -- start values, bounds, optimization targets\n"
                    + verify;
            return "\nNext steps (docs/creating-a-project.md):\n"
                + $"    1. Geometry    {dir}/{name}GeometryGenerator.cs -- replace the placeholder geometry\n"
                + $"    2. Fitness     {dir}/{name}FitnessCalculator.cs -- FluidForge MAXIMIZES fitness\n"
                + $"    3. Parameters  {dir}/project.json -- start values, bounds, optimization targets\n"
                + $"    4. Presets     {dir}/simulation.json and solvers/*.json -- only what differs from the preset\n"
                + verify;
        }
    }
}
