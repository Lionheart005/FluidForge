using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using PicoGK;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Geometry generator of ONE form family: family field → <see cref="PortManifold.BuildFullSpec"/> (common fair manifold,
    /// O3 bias) → <see cref="HeatExchangerPartAssembler"/> (all gates, multi-patch export, O5 shape descriptor).
    /// The seed is taken from the parameter <c>Seed</c> when present, else from <c>OptimizationTargets.Seed</c>, else derived
    /// deterministically from (iteration, variant); it is always written back as metric <c>SealNose_Seed</c>.
    /// Must run inside the PicoGK session of the kernel.
    /// </summary>
    public sealed class SealNoseHeatExchangerGeometryGenerator : IGeometryGenerator
    {
        private readonly int? _fixedSeed;

        public SealNoseHeatExchangerGeometryGenerator(string family, ProjectConfig? project = null)
        {
            if (!SealNoseFamilyGenerators.IsFamily(family))
                throw new ArgumentException($"Unknown family '{family}'. Known: {string.Join(", ", SealNoseFamilyGenerators.AllFamilies)}.", nameof(family));
            Family = family;
            if (project?.OptimizationTargets != null && project.OptimizationTargets.TryGetValue(SealNoseFamilyGenerators.SeedParameter, out float s) && float.IsFinite(s))
                _fixedSeed = (int)MathF.Round(s);
        }

        public string Family { get; }

        public GeometryResult GenerateAndExport(int iteration, int variant, Dictionary<string, float> parameters, string outputDirectory, SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(parameters);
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
            result.AddMetric("SealNose_FamilyIndex", IndexOf(Family));
            if (built.ShapeDescriptor != null)
                foreach (KeyValuePair<string, float> kv in built.ShapeDescriptor.ToMetrics())
                    result.AddMetric(kv.Key, kv.Value);
            return result;
        }

        private int ResolveSeed(Dictionary<string, float> parameters, int iteration, int variant)
        {
            if (parameters.TryGetValue(SealNoseFamilyGenerators.SeedParameter, out float s) && float.IsFinite(s)) return (int)MathF.Round(s);
            if (_fixedSeed.HasValue) return unchecked(_fixedSeed.Value + 7919 * iteration + variant);
            return unchecked(1_000_003 * (IndexOf(Family) + 1) + 7919 * iteration + variant);
        }

        private static int IndexOf(string family)
        {
            IReadOnlyList<string> all = SealNoseFamilyGenerators.AllFamilies;
            for (int i = 0; i < all.Count; i++) if (all[i] == family) return i;
            return -1;
        }
    }
}
