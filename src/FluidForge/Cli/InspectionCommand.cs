using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// Phase 6 (6A.3): Engineering Inspection Sheet. <c>--smoke-test --render</c> and <c>--inspect</c> generate the
    /// nominal geometry plus Min/Max extremes of the most influential parameters (geometry kernel only, no solver) and
    /// hand them to <c>scripts/visualization/render_inspection_sheet.py</c> (pyvista, headless). <c>--thumbnails</c>
    /// renders small isometric previews for every evaluated variant of a run.
    ///
    /// <para>
    /// Output: <c>results/&lt;Project&gt;/inspection/</c> with <c>inspection-sheet.png</c>, <c>parameter-strip.png</c>,
    /// <c>inspection-summary.json</c> and the <c>inspection-request.json</c> that produced them (reproducible).
    /// Python is resolved like the external optimizer (<c>ExternalOptimizer.PythonExecutable</c>, else <c>opt-py</c>).
    /// </para>
    /// </summary>
    internal static class InspectionCommand
    {
        public const string DirectoryName = "inspection";
        public const string SheetFileName = "inspection-sheet.png";
        public const string StripFileName = "parameter-strip.png";
        public const string SummaryFileName = "inspection-summary.json";
        public const string RequestFileName = "inspection-request.json";
        public const string ThumbnailDirectoryName = "thumbnails";

        /// <summary>Number of parameters shown in the Min / Nominal / Max strip.</summary>
        public const int StripParameters = 3;

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        /// <summary>Smoke test + geometry extremes + render. Returns the process exit code.</summary>
        public static int Run(IProjectDefinition definition, ProjectContext context, bool requireSmokePass)
        {
            if (!Prepare(definition, context, out SmokeTestReport? report, out JsonObject? request, out string inspectionDir, out string requestPath))
                return 1;

            bool rendered = RunRenderer(context, new[] { "--request", requestPath }, out string log);
            Console.WriteLine(log.TrimEnd());
            if (!rendered)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} [RENDER] Inspection sheet could not be rendered (see above). "
                                  + "Install pyvista in the opt-py environment or set ExternalOptimizer.PythonExecutable.");
                return 1;
            }

            EnsureVariation(request!, inspectionDir);
            Console.WriteLine($"[RENDER] Inspection sheet: {JsonConfigLoader.Label(Path.Combine(inspectionDir, SheetFileName))}");
            if (File.Exists(Path.Combine(inspectionDir, StripFileName)))
                Console.WriteLine($"[RENDER] Parameter strip:  {JsonConfigLoader.Label(Path.Combine(inspectionDir, StripFileName))}");
            return !requireSmokePass || report!.Passed ? 0 : 1;
        }

        /// <summary>Outcome of the inspection part of <c>--preflight</c>.</summary>
        internal sealed record PreflightInspection(bool SmokePassed, bool Rendered, string? RenderProblem, string? SummaryPath, DesignVariation? Variation);

        /// <summary>
        /// WP 7.5.2 (<c>--preflight</c>): smoke test + extremes + variation metrics. Renders the sheet when pyvista is
        /// available; otherwise writes <c>inspection-summary.json</c> (nominal measurements + <c>Variation</c>) from C#
        /// and reports the missing renderer as a problem instead of failing.
        /// </summary>
        internal static PreflightInspection RunPreflight(IProjectDefinition definition, ProjectContext context)
        {
            if (!Prepare(definition, context, out SmokeTestReport? report, out JsonObject? request, out string inspectionDir, out string requestPath))
                return new PreflightInspection(report?.Passed ?? false, false, "no geometry to inspect", null, null);

            string summaryPath = Path.Combine(inspectionDir, SummaryFileName);
            bool rendered = RunRenderer(context, new[] { "--request", requestPath }, out string log);
            Console.WriteLine(log.TrimEnd());
            DesignVariation? variation;
            string? problem = null;
            if (rendered)
            {
                variation = EnsureVariation(request!, inspectionDir);
            }
            else
            {
                problem = log.Contains("pyvista", StringComparison.OrdinalIgnoreCase)
                    ? "pyvista not installed: inspection sheet not rendered (C# summary written)"
                    : "inspection sheet could not be rendered (C# summary written)";
                variation = WriteFallbackSummary(request!, summaryPath);
            }
            return new PreflightInspection(report!.Passed, rendered, problem, File.Exists(summaryPath) ? summaryPath : null, variation);
        }

        /// <summary>Runs the smoke test and the extreme probes inside the kernel host and writes the request.</summary>
        private static bool Prepare(IProjectDefinition definition, ProjectContext context, out SmokeTestReport? report,
                                    out JsonObject? request, out string inspectionDir, out string requestPath)
        {
            var simContext = new SimulationContext(context.Simulation, context.Project);
            string smokeDir = Path.Combine(simContext.WorkingDirectory, "smoke-test");
            inspectionDir = Path.Combine(simContext.WorkingDirectory, DirectoryName);
            requestPath = Path.Combine(inspectionDir, RequestFileName);

            SolverStage[] stages;
            try { stages = definition.CreateStages(context); }
            catch { stages = Array.Empty<SolverStage>(); }

            float voxel = VoxelResolutionAdvisor.Resolve(context.Simulation, context.Project, stages);
            SmokeTestReport? r = null;
            JsonObject? q = null;
            string dir = inspectionDir;
            definition.CreateKernel().RunHosted(voxel, () =>
            {
                r = SmokeTestCommand.Execute(definition, context, smokeDir, Console.Out);
                q = BuildRequest(definition, context, r, dir);
            });
            report = r;
            request = q;

            if (report == null || request == null)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} [RENDER] Smoke test did not produce a geometry to inspect.");
                return false;
            }

            Directory.CreateDirectory(inspectionDir);
            File.WriteAllText(requestPath, request.ToJsonString(JsonOptions));
            return true;
        }

        /// <summary>Adds the C# <c>Variation</c> to a rendered summary that lacks one (keeps the schema uniform).</summary>
        internal static DesignVariation? EnsureVariation(JsonObject request, string inspectionDir)
        {
            string path = Path.Combine(inspectionDir, SummaryFileName);
            JsonObject? summary = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
            if (summary?["Variation"] is JsonObject existing)
                return existing.Deserialize<DesignVariation>();
            DesignVariation? variation = DesignVariationAnalyzer.FromRequest(request, out _);
            if (summary != null && variation != null)
            {
                summary["Variation"] = JsonSerializer.SerializeToNode(variation);
                File.WriteAllText(path, summary.ToJsonString(JsonOptions));
            }
            return variation;
        }

        /// <summary>
        /// <c>inspection-summary.json</c> without pyvista: nominal measurements (bounding box, watertightness, volume,
        /// area; no thickness estimate) and the <c>Variation</c> object. Returns the variation (null without geometry).
        /// </summary>
        internal static DesignVariation? WriteFallbackSummary(JsonObject request, string summaryPath)
        {
            DesignVariation? variation = DesignVariationAnalyzer.FromRequest(request, out StlVariationMeasurement? n);
            if (n == null) return null;
            JsonArray bounds = new(R(n.Min.X), R(n.Max.X), R(n.Min.Y), R(n.Max.Y), R(n.Min.Z), R(n.Max.Z));
            var strip = new JsonArray();
            foreach (JsonNode? row in request["strip"]?.AsArray() ?? new JsonArray())
                if (row?["parameter"] is JsonNode name) strip.Add(name.GetValue<string>());
            var summary = new JsonObject
            {
                ["BoundingBoxMm"] = new JsonObject { ["X"] = R(n.Size.X), ["Y"] = R(n.Size.Y), ["Z"] = R(n.Size.Z) },
                ["BoundsMm"] = bounds,
                ["Triangles"] = n.Triangles,
                ["OpenEdges"] = n.OpenEdges,
                ["Watertight"] = n.Watertight,
                ["VolumeMm3"] = n.Watertight ? R(n.VolumeMm3) : null,
                ["SurfaceAreaMm2"] = R(n.SurfaceAreaMm2),
                ["MinThicknessMm"] = null,
                ["ThicknessP01Mm"] = null,
                ["ThicknessOf"] = "not measured (pyvista unavailable)",
                ["Project"] = request["project"]?.GetValue<string>(),
                ["Label"] = request["main"]?["label"]?.GetValue<string>(),
                ["StripParameters"] = strip,
                ["MeasuredBy"] = "FluidForge C# fallback (no pyvista)",
                ["Variation"] = variation == null ? null : JsonSerializer.SerializeToNode(variation),
                ["Parameters"] = NominalParameters(request["main"] as JsonObject),
                ["BoundaryZones"] = BoundaryZones(request["main"] as JsonObject)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(summaryPath)!);
            File.WriteAllText(summaryPath, summary.ToJsonString(JsonOptions));
            return variation;
        }

        private static double R(double v) => Math.Round(v, 3);

        // Okabe-Ito role colours and labels: same table as scripts/visualization/render_inspection_sheet.py.
        private static readonly Dictionary<string, (string Color, string Label)> Roles = new(StringComparer.Ordinal)
        {
            ["Inlet"] = ("#0072B2", "Inlet"),
            ["Outlet"] = ("#009E73", "Outlet"),
            ["KeepOut"] = ("#E69F00", "Keep-out"),
            ["NonDesign"] = ("#E69F00", "Keep-out / non-design"),
            ["Mount"] = ("#D55E00", "Fixed support"),
            ["CompressionSupport"] = ("#D55E00", "Compression support"),
            ["Load"] = ("#CC79A7", "Force / pressure load"),
            ["FluidWall"] = ("#56B4E9", "Fluid wall"),
            ["ExcludeFromStressEval"] = ("#F0E442", "Excluded from stress eval"),
            ["Patch"] = ("#8B949E", "Other patch"),
        };

        /// <summary>Patch role from its name (same rules as <c>classify_patch</c> in the renderer); "" = the geometry itself.</summary>
        internal static string ClassifyPatch(string name)
        {
            string n = name.ToLowerInvariant();
            if (n.StartsWith("inlet", StringComparison.Ordinal)) return "Inlet";
            if (n.StartsWith("outlet", StringComparison.Ordinal)) return "Outlet";
            if (n.Contains("keep") || n.Contains("nondesign") || n.Contains("non_design")) return "KeepOut";
            if (n.Contains("fix") || n.Contains("mount") || n.Contains("support")) return "Mount";
            if (n.Contains("load") || n.Contains("force") || n.Contains("pressure")) return "Load";
            if (n.StartsWith("wall", StringComparison.Ordinal)) return "";
            return "Patch";
        }

        /// <summary><c>Parameters</c>: nominal parameter values of the request's main geometry (name-sorted).</summary>
        internal static JsonObject NominalParameters(JsonObject? main)
        {
            var result = new JsonObject();
            if (main?["parameters"] is JsonObject parameters)
                foreach (var kv in parameters.OrderBy(k => k.Key, StringComparer.Ordinal))
                    result[kv.Key] = kv.Value?.DeepClone();
            return result;
        }

        /// <summary><c>BoundaryZones</c>: patches (classified by name) and zone specs grouped by role, same format as the renderer.</summary>
        internal static JsonArray BoundaryZones(JsonObject? main)
        {
            var grouped = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            void Add(string role, string name)
            {
                if (string.IsNullOrEmpty(role)) return;
                if (!grouped.TryGetValue(role, out var names)) grouped[role] = names = new SortedSet<string>(StringComparer.Ordinal);
                names.Add(name);
            }
            if (main?["patches"] is JsonObject patches)
                foreach (var kv in patches)
                    if (kv.Value?.GetValue<string>() is string p && File.Exists(p)) Add(ClassifyPatch(kv.Key), kv.Key);
            if (main?["zones"] is JsonArray zones)
                foreach (JsonNode? z in zones)
                {
                    string role = z?["Role"]?.GetValue<string>() ?? "Patch";
                    Add(role, z?["Name"]?.GetValue<string>() ?? role);
                }
            var result = new JsonArray();
            foreach (var (role, names) in grouped)
            {
                (string color, string label) = Roles.TryGetValue(role, out var r) ? r : (Roles["Patch"].Color, role);
                var list = new JsonArray();
                foreach (string n in names) list.Add(n);
                result.Add(new JsonObject { ["Role"] = role, ["Label"] = label, ["Color"] = color, ["Names"] = list });
            }
            return result;
        }

        /// <summary>
        /// Request for the renderer: Base probe as main geometry and, for the <see cref="StripParameters"/> most
        /// influential parameters (largest smoke-test sensitivity), the geometry with that parameter at its lower and
        /// upper bound while all others stay nominal. Must run inside the geometry kernel host.
        /// </summary>
        internal static JsonObject? BuildRequest(IProjectDefinition definition, ProjectContext context, SmokeTestReport report, string inspectionDir)
        {
            SmokeTestProbeResult? nominal = report.Probes.FirstOrDefault(p => p.Label == "Base" && p.Passed && File.Exists(p.GeometryPath))
                                            ?? report.Probes.FirstOrDefault(p => p.Passed && File.Exists(p.GeometryPath));
            if (nominal == null || nominal.Kind != GeometryKind.SurfaceStl) return null;

            IGeometryGenerator geometry = definition.CreateGeometry(context);
            var strip = new JsonArray();
            int index = 200;
            foreach (string name in RankParameters(report, context.Project).Take(StripParameters))
            {
                (float min, float max) = context.Project.ParameterBounds[name];
                var row = new JsonObject { ["parameter"] = name, ["unit"] = UnitGuess(name), ["nominal"] = Geometry(nominal) };
                foreach (var (key, value) in new[] { ("min", min), ("max", max) })
                {
                    var parameters = new Dictionary<string, float>(nominal.Parameters) { [name] = value };
                    string dir = Path.Combine(inspectionDir, "extremes", $"{Sanitize(name)}_{key}");
                    SmokeTestProbeResult probe = SmokeTestCommand.EvaluateProbe(index++, $"{name}_{key}", parameters, dir, geometry, null, context);
                    row[key] = probe.Kind == GeometryKind.SurfaceStl && File.Exists(probe.GeometryPath) ? Geometry(probe) : null;
                }
                strip.Add(row);
            }

            return new JsonObject
            {
                ["project"] = context.Name,
                ["title"] = $"{context.Name} - Engineering Inspection Sheet (smoke test {report.Summary})",
                ["main"] = Geometry(nominal),
                ["strip"] = strip,
                ["out"] = new JsonObject
                {
                    ["sheet"] = Path.Combine(inspectionDir, SheetFileName),
                    ["strip"] = Path.Combine(inspectionDir, StripFileName),
                    ["summary"] = Path.Combine(inspectionDir, SummaryFileName)
                }
            };
        }

        /// <summary>Free parameters by smoke-test sensitivity (metric change, then bounding-box change), then name.</summary>
        internal static IEnumerable<string> RankParameters(SmokeTestReport report, ProjectConfig project)
            => report.Sensitivities
                .Where(s => project.ParameterBounds.TryGetValue(s.ParameterName, out var b) && b.Max > b.Min)
                .OrderByDescending(s => double.IsFinite(s.MaxMetricRelativeDelta) ? s.MaxMetricRelativeDelta : 0)
                .ThenByDescending(s => double.IsFinite(s.MaxBBoxDelta) ? s.MaxBBoxDelta : 0)
                .ThenBy(s => s.ParameterName, StringComparer.Ordinal)
                .Select(s => s.ParameterName);

        internal static JsonObject Geometry(SmokeTestProbeResult probe)
        {
            var patches = new JsonObject();
            foreach (var kv in probe.Patches.OrderBy(k => k.Key, StringComparer.Ordinal))
                if (File.Exists(kv.Value)) patches[kv.Key] = Path.GetFullPath(kv.Value);
            var zones = new JsonArray();
            foreach (BoundaryZoneSpec z in probe.Zones) zones.Add(ZoneJson(z, probe.ScaleToMm));
            var parameters = new JsonObject();
            foreach (var kv in probe.Parameters.OrderBy(k => k.Key, StringComparer.Ordinal)) parameters[kv.Key] = kv.Value;
            string? solid = probe.NamedGeometries.TryGetValue("geometry.solid", out string? sp) && File.Exists(sp) ? Path.GetFullPath(sp) : null;
            return new JsonObject
            {
                ["label"] = probe.Label,
                ["stl"] = Path.GetFullPath(probe.GeometryPath),
                ["solid"] = solid,
                ["scale"] = probe.ScaleToMm,
                ["patches"] = patches,
                ["zones"] = zones,
                ["parameters"] = parameters
            };
        }

        /// <summary>Boundary zone as plain JSON (the renderer only needs shape, role and dimensions in mm).</summary>
        internal static JsonObject ZoneJson(BoundaryZoneSpec z, float scale)
        {
            JsonArray V(System.Numerics.Vector3 v) => new JsonArray(v.X * scale, v.Y * scale, v.Z * scale);
            JsonArray D(System.Numerics.Vector3 v) => new JsonArray(v.X, v.Y, v.Z);
            return new JsonObject
            {
                ["Name"] = z.Name,
                ["Role"] = z.Role.ToString(),
                ["Shape"] = z.Shape.ToString(),
                ["Origin"] = V(z.Origin),
                ["Axis"] = D(z.Axis),
                ["SecondaryAxis"] = D(z.SecondaryAxis),
                ["RadiusMm"] = z.RadiusMm * scale,
                ["InnerRadiusMm"] = z.InnerRadiusMm * scale,
                ["LengthMm"] = z.LengthMm * scale,
                ["SizeMm"] = V(z.SizeMm),
                ["PatchStlPath"] = z.PatchStlPath
            };
        }

        /// <summary>Unit shown in the strip title: only the naming conventions used by FluidForge projects.</summary>
        internal static string UnitGuess(string name)
            => name.EndsWith("Mm", StringComparison.Ordinal) ? "mm"
             : name.EndsWith("Deg", StringComparison.Ordinal) ? "deg"
             : "";

        /// <summary>
        /// <c>--thumbnails</c>: renders <c>thumbnails/Gen&lt;i&gt;_Var&lt;v&gt;.png</c> for every evaluated variant
        /// (results.csv rows with an existing STL) of every result directory of the project, skipping existing ones.
        /// One Python process per directory. Never touches results.
        /// </summary>
        public static int RunThumbnails(ProjectContext context, string? resultsRoot = null)
        {
            string root = resultsRoot ?? SimulationContext.DefaultWorkingDirectory(context.Project);
            List<string> directories = DiagnoseCommand.ResultDirectories(root);
            if (directories.Count == 0)
            {
                Console.WriteLine($"{OutputConventions.ErrorTag} [RENDER] No results.csv under {JsonConfigLoader.Label(root)}.");
                return 1;
            }

            int exit = 0;
            foreach (string dir in directories)
            {
                List<(string Stl, string Out)> jobs = ThumbnailJobs(dir);
                if (jobs.Count == 0) { Console.WriteLine($"[RENDER] {JsonConfigLoader.Label(dir)}: thumbnails up to date."); continue; }
                string jobFile = Path.Combine(dir, ThumbnailDirectoryName, "thumbnail-jobs.json");
                Directory.CreateDirectory(Path.GetDirectoryName(jobFile)!);
                var array = new JsonArray();
                foreach (var (stl, output) in jobs) array.Add(new JsonObject { ["stl"] = stl, ["out"] = output });
                File.WriteAllText(jobFile, array.ToJsonString(JsonOptions));
                bool ok = RunRenderer(context, new[] { "--thumbnails", jobFile }, out string log);
                Console.WriteLine(log.TrimEnd());
                if (!ok) exit = 1;
            }
            return exit;
        }

        /// <summary>Thumbnail jobs for one result directory (deterministic order, existing thumbnails skipped).</summary>
        internal static List<(string Stl, string Out)> ThumbnailJobs(string directory)
        {
            var jobs = new List<(string, string)>();
            foreach (ResultsCsvReader.CsvRecord row in ResultsCsvReader.Read(Path.Combine(directory, OutputConventions.ResultsCsvFileName)))
            {
                string stl = row.Record.StlPath;
                if (string.IsNullOrWhiteSpace(stl)) continue;
                if (!Path.IsPathRooted(stl)) stl = Path.Combine(directory, stl);
                if (!File.Exists(stl) || !stl.EndsWith(".stl", StringComparison.OrdinalIgnoreCase)) continue;
                string output = Path.Combine(directory, ThumbnailDirectoryName, ThumbnailName(row.Record));
                if (File.Exists(output) || jobs.Any(j => j.Item2 == output)) continue;
                jobs.Add((stl, output));
            }
            return jobs;
        }

        /// <summary><c>Gen3_Var2.png</c>, with the fidelity tag for coarse / verification evaluations.</summary>
        internal static string ThumbnailName(ModelRecord r)
        {
            string fidelity = string.IsNullOrWhiteSpace(r.FidelityLevel) || r.FidelityLevel == FidelityLevels.High ? "" : "_" + r.FidelityLevel;
            return string.Create(CultureInfo.InvariantCulture, $"Gen{r.Iteration}_Var{r.Variant}{fidelity}.png");
        }

        /// <summary>Runs the renderer script; returns false when Python or the script is unavailable or fails.</summary>
        internal static bool RunRenderer(ProjectContext context, IReadOnlyList<string> args, out string log)
        {
            string? python = ProcessExternalOptimizerTransport.ResolvePythonExecutable(context.Simulation.ExternalOptimizer ?? new ExternalOptimizerConfig());
            string? script = ResolveScript();
            if (python == null || script == null)
            {
                log = $"[RENDER] {(python == null ? "No Python interpreter found" : "scripts/visualization/render_inspection_sheet.py not found")}.";
                return false;
            }

            var psi = new ProcessStartInfo(python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(script);
            foreach (string a in args) psi.ArgumentList.Add(a);

            var output = new StringBuilder();
            try
            {
                using var process = Process.Start(psi)!;
                process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) =>
                {
                    // pyvista prints FutureWarnings on stderr; keep only real problems.
                    if (e.Data != null && !e.Data.Contains("Warning", StringComparison.Ordinal) && !e.Data.TrimStart().StartsWith("`", StringComparison.Ordinal)
                        && !e.Data.Contains("silence this warning", StringComparison.Ordinal) && !e.Data.Contains("will change in the future", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(e.Data))
                        lock (output) output.AppendLine(e.Data);
                };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit((int)TimeSpan.FromMinutes(20).TotalMilliseconds))
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                    log = output + "[RENDER] Renderer timed out after 20 min.";
                    return false;
                }
                process.WaitForExit();
                log = output.ToString();
                return process.ExitCode == 0;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                log = $"[RENDER] Could not start {python}: {ex.Message}";
                return false;
            }
        }

        /// <summary>The renderer script: next to the repository root (searched upward) or the application directory.</summary>
        internal static string? ResolveScript()
        {
            string relative = Path.Combine("scripts", "visualization", "render_inspection_sheet.py");
            string? root = ProjectPaths.ResolveRepositoryRoot();
            if (root != null && File.Exists(Path.Combine(root, relative))) return Path.Combine(root, relative);
            string local = Path.Combine(AppContext.BaseDirectory, relative);
            return File.Exists(local) ? local : null;
        }

        private static string Sanitize(string name) => new string(name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
    }
}
