using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// SealNoseHeatExchanger: air-to-air two-fluid heat exchanger, Ø110 × 200 mm core + common V2 4-port manifold
    /// (axial hot bells, cold ring plena with Ø40 side stubs). Registers all six V2 form families as named generators (equal rank). The default generator (no <c>GeneratorName</c>)
    /// is run 0, <c>plates_baseline</c>, unless <c>OptimizationTargets.FamilyIndex</c> selects another family.
    /// </summary>
    public sealed class SealNoseHeatExchangerProject : OpenFoamProjectDefinition, IWorkflowProjectDefinition, IHiresExportProvider
    {
        public const string ProjectName = "SealNoseHeatExchanger";

        /// <summary>Registers the custom <c>"SealNoseMacro"</c> solver stage before any workflow / --check validation.</summary>
        static SealNoseHeatExchangerProject() => SealNoseMacroStage.EnsureRegistered();

        public SealNoseHeatExchangerProject() => SealNoseMacroStage.EnsureRegistered();

        public override string Name => ProjectName;

        /// <summary>Default generator: V3 family <c>OptimizationTargets.FamilyIndex</c> (0 plates_y … 4 free_lattice).</summary>
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string family = SealNoseV3Families.PlatesY;
            if (context.Project.OptimizationTargets.TryGetValue("FamilyIndex", out float fi) && float.IsFinite(fi))
            {
                int i = (int)MathF.Round(fi);
                if (i >= 0 && i < SealNoseV3Families.AllFamilies.Count) family = SealNoseV3Families.AllFamilies[i];
            }
            return SealNoseHeatExchangerGeometryGenerator.ForV3(family, context.Project);
        }

        public override IFitnessCalculator CreateFitness(ProjectContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            return new SealNoseHeatExchangerFitnessCalculator(context.Project);
        }

        // ---- named generators: the five V3 families + <family>_spatial aliases (V3 wins on shared names); V2-only names kept until Phase 7 ----
        public IGeometryGenerator? CreateGenerator(string name, ProjectContext context)
        {
            if (SealNoseV3Families.IsFamily(name)) return SealNoseHeatExchangerGeometryGenerator.ForV3(name, context?.Project);
            return SealNoseFamilyGenerators.IsFamily(name) ? new SealNoseHeatExchangerGeometryGenerator(name, context?.Project) : null;
        }

        public IReadOnlyCollection<string> RegisteredGenerators
            => SealNoseV3Families.AllGeneratorNames.Concat(SealNoseFamilyGenerators.AllFamilies.Where(f => !SealNoseV3Families.IsFamily(f))).ToArray();

        // =============================================================================================================
        // O12 hires export
        // =============================================================================================================

        /// <summary>
        /// <paramref name="variantId"/>: <c>family</c> (defaults), <c>family:seed</c> (seeded random sample), or a path to a JSON
        /// file <c>{ "Family": "...", "Seed": 123, "Parameters": { ... }, "RibMode": "smooth" }</c> (relative paths are resolved
        /// against the project directory).
        /// </summary>
        public HiresAssembly CreateHiresAssembly(ProjectContext context, string variantId, HiresExportOptions options)
        {
            ArgumentNullException.ThrowIfNull(context);
            SealNoseVariantSpec? v3 = TryResolveV3(variantId, context.ProjectDirectory);
            if (v3 != null)
            {
                IHullStyle hull = HullStyleRegistry.Create(HullStyleConfig.Load(Path.Combine(context.ProjectDirectory ?? ".", HullStyleConfig.FileName)));
                return BuildV3Assembly(v3, variantId, hull);
            }
            SealNoseVariant v = SealNoseVariant.Resolve(variantId, context.ProjectDirectory, context.Project);
            return BuildAssembly(v, variantId);
        }

        /// <summary>
        /// V3 variant from <c>family</c>, <c>family:seed</c> or a <c>*.json</c> (<see cref="SealNoseVariantSpec"/>) — null when the
        /// id is not a V3 variant (V2 ids stay on <see cref="BuildAssembly"/>).
        /// </summary>
        public static SealNoseVariantSpec? TryResolveV3(string variantId, string? projectDirectory)
        {
            if (string.IsNullOrWhiteSpace(variantId)) return null;
            string id = variantId.Trim();
            if (id.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                string path = Path.IsPathRooted(id) || projectDirectory == null ? id : Path.Combine(projectDirectory, id);
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                string? fam = doc.RootElement.TryGetProperty("Family", out JsonElement f) ? f.GetString() : null;
                return SealNoseV3Families.IsFamily(fam) ? SealNoseVariantSpec.Load(path) : null;
            }
            string[] parts = id.Split(':');
            if (!SealNoseV3Families.IsFamily(parts[0])) return null;
            int seed = parts.Length > 1 && int.TryParse(parts[1], out int s) ? s : 0;
            return new SealNoseVariantSpec { Family = parts[0], Seed = seed, Parameters = SealNoseV3Families.DefaultParameters(SealNoseV3Families.BaseFamily(parts[0])) };
        }

        /// <summary>V3 X-cross assembly (A + B + C, hull style) as analytic SDFs for the hires export.</summary>
        public static HiresAssembly BuildV3Assembly(SealNoseVariantSpec v, string variantId, IHullStyle? hull)
        {
            ArgumentNullException.ThrowIfNull(v);
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(v.Parameters);
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(v.Family, v.Parameters, v.Seed);
            XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, core, hull);
            return new HiresAssembly
            {
                ProjectName = ProjectName,
                VariantId = variantId,
                Full = a.FullSolid,
                Core = a.PartB_Core,
                Shell = q => MathF.Min(a.PartA_Head(q), a.PartC_Foot(q)),
                FluidHot = a.Hot,
                FluidCold = a.Cold,
                BoundsMin = a.BoundsMin,
                BoundsMax = a.BoundsMax
            };
        }

        public static HiresAssembly BuildAssembly(SealNoseVariant v, string variantId)
        {
            ITwoFluidField field = SealNoseFamilyGenerators.CreateField(v.Family, v.Parameters, v.Seed);
            float wall = SealNoseFamilyGenerators.WallMm(v.Family, v.Parameters);
            TwoFluidFieldSpec spec = PortManifold.BuildFullSpec(field, wall);
            SealNoseSdfs sdfs = SealNoseSdfs.From(spec, v.RibMode);
            return new HiresAssembly
            {
                ProjectName = ProjectName,
                VariantId = variantId,
                Full = sdfs.Full,
                Core = sdfs.CoreSolid,
                Shell = sdfs.ShellAndRibs,
                FluidHot = sdfs.Hot,
                FluidCold = sdfs.Cold,
                BoundsMin = SealNoseShellRibs.BoundsMin,
                BoundsMax = SealNoseShellRibs.BoundsMax
            };
        }
    }

    /// <summary>Reproducible variant description (family, parameters, seed, shell rib mode).</summary>
    public sealed record SealNoseVariant(string Family, IReadOnlyDictionary<string, double> Parameters, int Seed, string RibMode)
    {
        public static SealNoseVariant Resolve(string variantId, string? projectDirectory, ProjectConfig? project = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(variantId);
            string id = variantId.Trim();
            string rib = SealNoseShellRibs.Smooth;
            if (project?.OptimizationTargets != null && project.OptimizationTargets.TryGetValue("RibModeIndex", out float ri)
                && (int)ri >= 0 && (int)ri < SealNoseShellRibs.AllModes.Count)
                rib = SealNoseShellRibs.AllModes[(int)ri];

            string? path = id.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? (Path.IsPathRooted(id) || projectDirectory == null ? id : Path.Combine(projectDirectory, id))
                : null;
            if (path != null)
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
                JsonElement root = doc.RootElement;
                string family = root.GetProperty("Family").GetString() ?? throw new InvalidDataException("Family missing.");
                int seed = root.TryGetProperty("Seed", out JsonElement s) ? s.GetInt32() : 0;
                var pars = new Dictionary<string, double>(StringComparer.Ordinal);
                if (root.TryGetProperty("Parameters", out JsonElement pe))
                    foreach (JsonProperty p in pe.EnumerateObject()) pars[p.Name] = p.Value.GetDouble();
                if (root.TryGetProperty("RibMode", out JsonElement rm) && rm.GetString() is { } r) rib = r;
                return new SealNoseVariant(family, SealNoseFamilyGenerators.ResolveParameters(family, pars), seed, rib);
            }

            string[] parts = id.Split(':');
            string fam = parts[0];
            if (!SealNoseFamilyGenerators.IsFamily(fam))
                throw new ArgumentException($"Unknown variant '{id}'. Use <family>, <family>:<seed> or a variant JSON file. Families: {string.Join(", ", SealNoseFamilyGenerators.AllFamilies)}.");
            if (parts.Length > 1 && int.TryParse(parts[1], out int sd))
                return new SealNoseVariant(fam, SealNoseFamilyGenerators.SampleRandomParameters(fam, sd), sd, rib);
            return new SealNoseVariant(fam, SealNoseFamilyGenerators.DefaultParameters(fam), 0, rib);
        }
    }

    /// <summary>
    /// Analytic (voxel-free, thread-safe) SDFs of a built spec for hires export and rendering: hot / cold fluid, core solid
    /// (separator + skin), shell ribs + flange and the full part. Mirrors <see cref="TwoFluidFieldBuilder"/>: d via TwoFluidFieldNormalization (normalised fields used as is),
    /// hot = max(inner, t/2 − d), cold = max(inner, d + t/2); the skin is opened inside each fluid's own stub ports.
    /// </summary>
    public sealed class SealNoseSdfs
    {
        private SealNoseSdfs() { }

        public Func<Vector3, float> Domain { get; private init; } = null!;
        public Func<Vector3, float> Hot { get; private init; } = null!;
        public Func<Vector3, float> Cold { get; private init; } = null!;
        public Func<Vector3, float> CoreSolid { get; private init; } = null!;
        public Func<Vector3, float> ShellAndRibs { get; private init; } = null!;
        public Func<Vector3, float> Full { get; private init; } = null!;

        public static SealNoseSdfs From(TwoFluidFieldSpec spec, string ribMode, float probeMm = 0.1f)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ITwoFluidField field = spec.Field;
            Func<Vector3, float> dom = spec.DomainSdf;
            float shell = spec.OuterShellThicknessMm;
            float h = probeMm;

            bool alreadyNormalized = spec.IsFieldNormalized;
            float D(Vector3 p)
            {
                if (alreadyNormalized)
                {
                    float phi = field.Evaluate(p); // already in mm: never divide by |∇ψ| a second time (K1/B1)
                    return float.IsFinite(phi) ? phi : 0f;
                }
                return TwoFluidFieldNormalization.DivideByGradient(field, p, h, spec.MinGradientMagnitude);
            }

            TwoFluidPort[] hotPorts = spec.Ports.Where(p => p.Fluid == TwoFluidPort.Hot).ToArray();
            TwoFluidPort[] coldPorts = spec.Ports.Where(p => p.Fluid == TwoFluidPort.Cold).ToArray();
            Func<Vector3, float> Inner(TwoFluidPort[] ports) => p =>
            {
                float d = dom(p);
                if (!(shell > 0f)) return d;
                if (MathF.Abs(d) <= 2f * shell)
                    foreach (TwoFluidPort port in ports)
                    {
                        // open the skin through the full port cylinder depth (axial stub ends)
                        PortRegionSpec r = port.RegionSpec;
                        Vector3 v = p - r.Origin;
                        float t = Vector3.Dot(v, port.Outward);
                        if ((v - t * port.Outward).Length() <= r.RadiusMm && t >= -2f * shell - r.HalfLengthMm) return d;
                    }
                return d + shell;
            };
            Func<Vector3, float> hotInner = Inner(hotPorts), coldInner = Inner(coldPorts);
            float W(Vector3 p) => 0.5f * MathF.Max(spec.MinWallFloorMm, spec.WallThicknessMm(p));

            Func<Vector3, float> hot, cold, core;
            if (spec.Field is SealNoseManifoldField)
            {
                // V2 manifold specs: PortManifold.BuildFluidSdfs is the single source of truth (hard hot/cold zones, D once)
                (hot, cold, core) = PortManifold.BuildFluidSdfs(spec);
            }
            else
            {
                hot = p => MathF.Max(hotInner(p), W(p) - D(p));
                cold = p => MathF.Max(coldInner(p), D(p) + W(p));
                Func<Vector3, float> h0 = hot, c0 = cold;
                core = p => MathF.Max(dom(p), -MathF.Min(h0(p), c0(p)));
            }

            Func<Vector3, float> reinforced = SealNoseShellRibs.OuterBodySdf(ribMode); // ribs + explicit flange
            // ribs + flange only (outside the domain); the skin itself is part of the core solid
            Func<Vector3, float> ribs = p => MathF.Max(reinforced(p), -dom(p));
            // the flange must not plug the stubs: keep the fluids free
            // Note: SealNoseSdfs bypasses FillTrappedFluid (O1); hires export volume is cross-checked against voxel build.
            Func<Vector3, float> full = p => MathF.Max(MathF.Min(core(p), ribs(p)), -MathF.Min(hot(p), cold(p)));

            return new SealNoseSdfs { Domain = dom, Hot = hot, Cold = cold, CoreSolid = core, ShellAndRibs = ribs, Full = full };
        }
    }
}
