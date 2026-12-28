using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using PicoGK;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Geometry generator of ONE form family.
    /// <para><b>V3</b> (<see cref="ForV3"/>; the five X-cross families + <c>_spatial</c> aliases):
    /// fast path when a stage uses <c>"SealNoseMacro"</c> → only writes <c>Model_Gen{i}_Var{v}.variant_spec.json</c> and
    /// returns it as <see cref="GeometryResult.StlPath"/> (picked up by <c>WorkflowController.ResolveStageGeometryPath</c>,
    /// &lt; 0.1 s, no PicoGK); full path (OpenFOAM / <c>--smoke-test --render</c>) → real watertight V3 STLs
    /// (solid / hot / cold) via <see cref="TwoFluidHiresExporter.ExportSdfSlabbed"/>.</para>
    /// <para><b>V2</b> (legacy until Phase 7): family field → <see cref="PortManifold.BuildFullSpec"/> →
    /// <see cref="HeatExchangerPartAssembler"/> (must run inside the PicoGK session).</para>
    /// The seed is taken from the parameter <c>Seed</c> when present, else from <c>OptimizationTargets.Seed</c>, else derived
    /// deterministically from (iteration, variant); it is always written back as metric <c>SealNose_Seed</c>.
    /// </summary>
    public sealed class SealNoseHeatExchangerGeometryGenerator : IGeometryGenerator
    {
        /// <summary>Voxel size floor of the full-path V3 STL export [mm] (override: <c>SEALNOSE_EXPORT_VOXEL_MM</c>).</summary>
        public const float DefaultV3ExportVoxelMm = 0.6f;

        private readonly int? _fixedSeed;

        /// <summary>V2 generator (legacy). Throws for names that are not V2 families.</summary>
        public SealNoseHeatExchangerGeometryGenerator(string family, ProjectConfig? project = null)
            : this(family, project, v3: false) { }

        private SealNoseHeatExchangerGeometryGenerator(string family, ProjectConfig? project, bool v3)
        {
            bool known = v3 ? SealNoseV3Families.IsFamily(family) : SealNoseFamilyGenerators.IsFamily(family);
            if (!known)
                throw new ArgumentException(v3
                    ? $"Unknown V3 family '{family}'. Known: {string.Join(", ", SealNoseV3Families.AllGeneratorNames)}."
                    : $"Unknown family '{family}'. Known: {string.Join(", ", SealNoseFamilyGenerators.AllFamilies)}.", nameof(family));
            Family = family;
            IsV3 = v3;
            if (project?.OptimizationTargets != null && project.OptimizationTargets.TryGetValue(SealNoseFamilyGenerators.SeedParameter, out float s) && float.IsFinite(s))
                _fixedSeed = (int)MathF.Round(s);
        }

        /// <summary>V3 X-cross generator (family or <c>&lt;family&gt;_spatial</c>).</summary>
        public static SealNoseHeatExchangerGeometryGenerator ForV3(string family, ProjectConfig? project = null) => new(family, project, v3: true);

        public string Family { get; }
        public bool IsV3 { get; }

        public GeometryResult GenerateAndExport(int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            return IsV3 ? GenerateV3(iteration, variant, parameters, outputDirectory, config) : GenerateV2(iteration, variant, parameters, outputDirectory);
        }

        // ============================================================================================================= V3

        /// <summary>The V3 variant spec of one (iteration, variant, parameters) evaluation.</summary>
        public SealNoseVariantSpec BuildSpec(int iteration, int variant, IReadOnlyDictionary<string, float> parameters)
        {
            int seed = ResolveSeed(parameters, iteration, variant);
            var values = parameters.Where(kv => kv.Key != SealNoseFamilyGenerators.SeedParameter && float.IsFinite(kv.Value))
                .ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal);
            return new SealNoseVariantSpec { Family = Family, Seed = seed, Parameters = values, Iteration = iteration, Variant = variant };
        }

        private GeometryResult GenerateV3(int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
        {
            SealNoseVariantSpec spec = BuildSpec(iteration, variant, parameters);
            Directory.CreateDirectory(outputDirectory);
            string specPath = Path.Combine(outputDirectory, $"Model_Gen{iteration}_Var{variant}.{SealNoseVariantSpec.FileSuffix}");
            spec.Save(specPath);

            GeometryResult result;
            if (SealNoseMacroStage.UsesMacroStage(config))
            {
                // fast path: the macro stage reads the spec directly (no voxels, no STL)
                result = new GeometryResult { Kind = GeometryKind.SurfaceStl, StlPath = specPath, MeshUnit = "mm" };
            }
            else
            {
                result = ExportV3Stls(spec, outputDirectory, $"Model_Gen{iteration}_Var{variant}", config);
            }
            result.NamedGeometries["geometry.variant_spec"] = specPath;
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(spec.Parameters);
            result.AddMetric("SeparatorWallMm", p.SeparatorWallMm, MetricScaling.Linear);
            result.AddMetric("SealNose_Seed", spec.Seed);
            result.AddMetric("SealNose_FamilyIndex", SealNoseV3Families.IndexOf(Family));
            result.AddMetric("SealNose_Spatial", SealNoseV3Families.IsSpatialAlias(Family) ? 1f : 0f);
            return result;
        }

        /// <summary>Full path: watertight solid / hot / cold STLs of the complete V3 assembly (streamed, slabbed marching tetrahedra).</summary>
        public static GeometryResult ExportV3Stls(SealNoseVariantSpec spec, string outputDirectory, string baseName, SimulationConfig? config = null, IHullStyle? hull = null)
        {
            ArgumentNullException.ThrowIfNull(spec);
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(spec.Parameters);
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(spec.Family, spec.Parameters, spec.Seed);
            XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, core, hull ?? HullStyleRegistry.Create(HullStyleConfig.Default));
            float vox = ExportVoxelMm(config);
            var opt = new HiresExportOptions
            {
                VoxelSizeMm = vox,
                SlabHeightMm = 10f,
                SimplifyFlatRegions = true,
                MaxSimplificationErrorMm = MathF.Max(0.01f, 0.05f * vox),
                ProjectToSdf = true,
                ProjectionIterations = 3
            };
            Directory.CreateDirectory(outputDirectory);
            string solid = Path.Combine(outputDirectory, baseName + "_solid.stl");
            string hot = Path.Combine(outputDirectory, baseName + "_hot.stl");
            string cold = Path.Combine(outputDirectory, baseName + "_cold.stl");
            HiresStlStats sS = TwoFluidHiresExporter.ExportSdfSlabbed(a.FullSolid, a.BoundsMin, a.BoundsMax, solid, opt);
            HiresStlStats sH = TwoFluidHiresExporter.ExportSdfSlabbed(a.Hot, a.BoundsMin, a.BoundsMax, hot, opt);
            HiresStlStats sC = TwoFluidHiresExporter.ExportSdfSlabbed(a.Cold, a.BoundsMin, a.BoundsMax, cold, opt);
            StlWatertightnessReport wS = TwoFluidHiresExporter.CheckBinaryStlWatertightness(solid, bucketCount: 32);
            StlWatertightnessReport wH = TwoFluidHiresExporter.CheckBinaryStlWatertightness(hot, bucketCount: 32);
            StlWatertightnessReport wC = TwoFluidHiresExporter.CheckBinaryStlWatertightness(cold, bucketCount: 32);

            var result = new GeometryResult { Kind = GeometryKind.SurfaceStl, StlPath = solid, MeshUnit = "mm" };
            result.NamedGeometries["geometry.solid"] = solid;
            result.NamedGeometries["geometry.fluid_hot"] = hot;
            result.NamedGeometries["geometry.fluid_cold"] = cold;
            result.AddMetric("SolidVolume", (float)sS.VolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidVolume", (float)(sH.VolumeMm3 + sC.VolumeMm3), MetricScaling.Volume);
            result.AddMetric("SolidWatertight", wS.IsWatertight ? 1f : 0f);
            result.AddMetric("FluidWatertight", wH.IsWatertight && wC.IsWatertight ? 1f : 0f);
            result.AddMetric("ExportVoxelMm", vox, MetricScaling.Linear);
            return result;
        }

        private static float ExportVoxelMm(SimulationConfig? config)
        {
            if (float.TryParse(Environment.GetEnvironmentVariable("SEALNOSE_EXPORT_VOXEL_MM"), NumberStyles.Float, CultureInfo.InvariantCulture, out float env) && env > 0f)
                return env;
            float baseVox = config != null && config.BaseVoxelResolution > 0f ? config.BaseVoxelResolution : DefaultV3ExportVoxelMm;
            return MathF.Max(DefaultV3ExportVoxelMm, baseVox);
        }

        // ============================================================================================================= V2

        private GeometryResult GenerateV2(int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory)
        {
            var values = parameters.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal);
            int seed = ResolveSeed(parameters, iteration, variant);

            ITwoFluidField field = SealNoseFamilyGenerators.CreateField(Family, values, seed);
            float wall = SealNoseFamilyGenerators.WallMm(Family, values);
            TwoFluidFieldSpec spec = PortManifold.BuildFullSpec(field, wall);

            float vox = Library.fVoxelSizeMM;
            var printability = new HeatExchangerPrintabilitySpec(PortManifold.MinWallMm, PortManifold.MinGapMm, 45f, vox)
            {
                // overhangs / floating starts are measured and reported, never a rejection (no print planned)
                EnforceOverhangGate = false,
                EnforceFloatingStartGate = false
            };
            var options = new HeatExchangerAssemblyOptions(outputDirectory, $"Model_Gen{iteration}_Var{variant}") { ComputeShapeDescriptor = true };
            HeatExchangerBuildResult built = HeatExchangerPartAssembler.Build(spec, printability, options);

            var result = new GeometryResult { Kind = GeometryKind.SurfaceStl, StlPath = built.SolidStlPath, MeshUnit = "mm" };
            result.NamedGeometries["geometry.solid"] = built.SolidStlPath;
            foreach (FluidDomainResult d in built.FluidDomains)
            {
                result.NamedGeometries[$"geometry.fluid_{d.Name}"] = d.StlPath;
                foreach (KeyValuePair<string, string> patch in d.PatchStlPaths)
                    result.AddSurfacePatch($"{d.Name}_{patch.Key}", patch.Value);
            }
            result.BoundaryZones.AddRange(built.BoundaryZones);
            if (built.FluidDomains.Count > 0) result.FluidSeedPoint = built.FluidDomains[0].SeedPoint;

            result.AddMetric("SolidVolume", built.SolidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidVolume", built.FluidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("WettedSurface", built.WettedSurfaceMm2, MetricScaling.Area);
            result.AddMetric("HydraulicDiameterMm", built.HydraulicDiameterMm, MetricScaling.Linear);
            result.AddMetric("Porosity", built.Porosity);
            result.AddMetric("HotColdLeakVoxels", built.HotColdLeakVoxels);
            result.AddMetric("FloatingStartCount", built.FloatingStartCount);
            result.AddMetric("OverhangAreaFraction", built.OverhangAreaFraction);
            result.AddMetric("SolidWatertight", built.SolidWatertight ? 1f : 0f);
            result.AddMetric("FluidWatertight", built.FluidWatertight ? 1f : 0f);
            result.AddMetric("SeparatorWallMm", wall, MetricScaling.Linear);

            StubHydraulics stub = PortManifold.StubHydraulicStats();
            result.AddMetric("StubVelocityMs", stub.VelocityMs);
            result.AddMetric("StubReynolds", stub.Reynolds);
            result.AddMetric("StubDynamicHeadPa", stub.DynamicHeadPa);
            result.AddMetric("StubEstimatedMinorLossPa", stub.EstimatedMinorLossPa);

            result.AddMetric("SealNose_Seed", seed);
            result.AddMetric("SealNose_FamilyIndex", IndexOfV2(Family));
            if (built.ShapeDescriptor != null)
                foreach (KeyValuePair<string, float> kv in built.ShapeDescriptor.ToMetrics())
                    result.AddMetric(kv.Key, kv.Value);
            return result;
        }

        private int ResolveSeed(IReadOnlyDictionary<string, float> parameters, int iteration, int variant)
        {
            if (parameters.TryGetValue(SealNoseFamilyGenerators.SeedParameter, out float s) && float.IsFinite(s)) return (int)MathF.Round(s);
            if (_fixedSeed.HasValue) return unchecked(_fixedSeed.Value + 7919 * iteration + variant);
            int idx = IsV3 ? SealNoseV3Families.IndexOf(Family) : IndexOfV2(Family);
            return unchecked(1_000_003 * (idx + 1) + 7919 * iteration + variant);
        }

        private static int IndexOfV2(string family)
        {
            IReadOnlyList<string> all = SealNoseFamilyGenerators.AllFamilies;
            for (int i = 0; i < all.Count; i++) if (all[i] == family) return i;
            return -1;
        }
    }
}
