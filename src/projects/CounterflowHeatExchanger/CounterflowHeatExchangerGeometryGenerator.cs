using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Solvers.Common;
using PicoGK;

namespace FluidForge.Projects.CounterflowHeatExchanger
{
    /// <summary>
    /// Geometry generator for the <c>CounterflowHeatExchanger</c> Phase 7C showcase built on
    /// <see cref="OrganicFinFieldBuilder.BuildDualFluidCore"/> and <see cref="HeatExchangerPartAssembler"/>
    /// with <see cref="DualFluidLayout.AlternatingLayers"/> and counterflow routing (<c>fluid_hot</c>
    /// along <c>+X</c>, <c>fluid_cold</c> along <c>-X</c>, separated by solid <c>AlSi10Mg</c>/<c>CuCrZr</c>
    /// walls verified by the morphological leak gate <c>dilate(hot, t_min) ∩ cold == ∅</c>).
    /// Exports watertight <c>geometry.solid.stl</c>, <c>geometry.fluid_hot.stl</c>,
    /// <c>geometry.fluid_cold.stl</c>, named patch STLs, OpenFOAM sidecars,
    /// <see cref="BoundaryZoneSpec"/>s, and <c>zones_manifest.json</c>.
    /// </summary>
    public sealed class CounterflowHeatExchangerGeometryGenerator : IGeometryGenerator
    {
        public const float DefaultEnvelopeXMm = 48.0f;
        public const float DefaultEnvelopeYMm = 24.0f;
        public const float DefaultEnvelopeZMm = 18.0f;
        public const int DefaultLayerCount = 4;
        public const float DefaultMinWallThicknessMm = 1.2f;
        public const float DefaultMinChannelGapMm = 1.4f;
        public const float DefaultMaxOverhangDeg = 45.0f;

        /// <summary>Reference density of AlSi10Mg (g/mm^3) from <see cref="ThermalMaterials.AlSi10Mg"/> (kg/m^3 / 1e6).</summary>
        public static float AlSi10MgDensityGPerMm3 => (float)(ThermalMaterials.AlSi10Mg.DensityKgM3 / 1.0e6);

        /// <summary>Reference density of CuCrZr (g/mm^3) from <see cref="ThermalMaterials.CuCrZr"/> when SolidMaterialId == 1.</summary>
        public static float CuCrZrDensityGPerMm3 => (float)(ThermalMaterials.CuCrZr.DensityKgM3 / 1.0e6);

        private readonly float _defaultEnvX;
        private readonly float _envY;
        private readonly float _envZ;
        private readonly int _layerCount;
        private readonly float _minWallMm;
        private readonly float _minGapMm;
        private readonly float _maxOverhangDeg;
        private readonly int _solidMaterialId;

        public CounterflowHeatExchangerGeometryGenerator(ProjectConfig? project = null)
        {
            Dictionary<string, float>? t = project?.OptimizationTargets;
            _defaultEnvX = ReadPositive(t, "EnvelopeXMm", DefaultEnvelopeXMm);
            _envY = ReadPositive(t, "EnvelopeYMm", DefaultEnvelopeYMm);
            _envZ = ReadPositive(t, "EnvelopeZMm", DefaultEnvelopeZMm);
            _layerCount = Math.Max(2, (int)MathF.Round(ReadPositive(t, "LayerCount", DefaultLayerCount)));
            _minWallMm = ReadPositive(t, "MinWallThicknessMm", DefaultMinWallThicknessMm);
            _minGapMm = ReadPositive(t, "MinChannelGapMm", DefaultMinChannelGapMm);
            _maxOverhangDeg = ReadPositive(t, "MaxOverhangDeg", DefaultMaxOverhangDeg);
            _solidMaterialId = t != null && t.TryGetValue("SolidMaterialId", out float mat) && mat >= 0.5f ? 1 : 0;

            if (_layerCount < 2)
                throw new InvalidOperationException($"{OutputConventions.ConfigTag} CounterflowHeatExchanger LayerCount ({_layerCount}) must be >= 2.");
        }

        /// <inheritdoc />
        public GeometryResult GenerateAndExport(
            int iteration,
            int variant,
            Dictionary<string, float> parameters,
            string outputDirectory,
            SimulationConfig config)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            Directory.CreateDirectory(outputDirectory);

            float flowLengthMm = ReadOptional(parameters, "FlowLengthMm", _defaultEnvX);
            float separatorThicknessMm = Read(parameters, "SeparatorThicknessMm");
            float outerWallThicknessMm = Read(parameters, "OuterWallThicknessMm");
            float baseplateThicknessMm = Read(parameters, "BaseplateThicknessMm");

            var envelope = FinEnvelopeSpec.Rectangular(
                Vector3.Zero,
                new Vector3(flowLengthMm, _envY, _envZ),
                baseplateThicknessMm);

            var dualSpec = new DualFluidSpec(DualFluidLayout.AlternatingLayers, envelope)
            {
                LayerCount = _layerCount,
                SeparatorThicknessMm = separatorThicknessMm,
                OuterWallThicknessMm = outerWallThicknessMm,
                Counterflow = true
            };

            float activeVoxelMm = Library.fVoxelSizeMM;
            var printability = new HeatExchangerPrintabilitySpec(
                MinWallThicknessMm: _minWallMm,
                MinChannelGapMm: _minGapMm,
                MaxOverhangDeg: _maxOverhangDeg,
                VoxelSizeMm: activeVoxelMm)
            {
                MaxFloatingStarts = 0,
                VerifyVoxelWallAndGap = true
            };

            var options = new HeatExchangerAssemblyOptions(outputDirectory, BaseName: "geometry")
            {
                WriteZonesManifest = true
            };

            // Calls OrganicFinFieldBuilder.Analyze(dualSpec), OrganicFinFieldBuilder.BuildDualFluidCore(dualSpec),
            // runs wall/gap/leak/floating-start/overhang gates, and exports solid + fluid_hot + fluid_cold + patches + manifest.
            HeatExchangerBuildResult built = HeatExchangerPartAssembler.Build(dualSpec, printability, options);

            FluidDomainResult hotDomain = built.FluidDomains.First(d => d.Name == "hot");
            FluidDomainResult coldDomain = built.FluidDomains.First(d => d.Name == "cold");

            var result = new GeometryResult
            {
                Kind = GeometryKind.SurfaceStl,
                StlPath = hotDomain.StlPath,
                FluidSeedPoint = hotDomain.SeedPoint,
                MeshUnit = "mm"
            };

            result.NamedGeometries["geometry.solid"] = built.SolidStlPath;
            result.NamedGeometries["geometry.fluid_hot"] = hotDomain.StlPath;
            result.NamedGeometries["geometry.fluid_cold"] = coldDomain.StlPath;
            result.BoundaryZones.AddRange(built.BoundaryZones);

            foreach (KeyValuePair<string, string> patch in hotDomain.PatchStlPaths)
                result.AddSurfacePatch($"hot_{patch.Key}", patch.Value);
            foreach (KeyValuePair<string, string> patch in coldDomain.PatchStlPaths)
                result.AddSurfacePatch($"cold_{patch.Key}", patch.Value);

            float densityGPerMm3 = _solidMaterialId == 1 ? CuCrZrDensityGPerMm3 : AlSi10MgDensityGPerMm3;
            float massG = built.SolidVolumeMm3 * densityGPerMm3;
            float channelWidthMm = (_envY - 2f * outerWallThicknessMm - (_layerCount - 1) * separatorThicknessMm) / _layerCount;

            result.AddMetric("Volume", built.SolidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("SolidVolumeMm3", built.SolidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidVolumeMm3", built.FluidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidHotVolumeMm3", hotDomain.VolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidColdVolumeMm3", coldDomain.VolumeMm3, MetricScaling.Volume);
            result.AddMetric("Mass", massG, MetricScaling.Volume);
            result.AddMetric("WettedSurfaceMm2", built.WettedSurfaceMm2, MetricScaling.Area);
            result.AddMetric("HydraulicDiameterMm", built.HydraulicDiameterMm, MetricScaling.Linear);
            result.AddMetric("Porosity", built.Porosity, MetricScaling.None);
            result.AddMetric("NominalMinWallMm", built.NominalMinWallMm, MetricScaling.Linear);
            result.AddMetric("NominalMinGapMm", built.NominalMinGapMm, MetricScaling.Linear);
            result.AddMetric("ChannelWidthMm", channelWidthMm, MetricScaling.Linear);
            result.AddMetric("SeparatorThicknessMm", separatorThicknessMm, MetricScaling.Linear);
            result.AddMetric("OuterWallThicknessMm", outerWallThicknessMm, MetricScaling.Linear);
            result.AddMetric("FlowLengthMm", flowLengthMm, MetricScaling.Linear);
            result.AddMetric("LayerCount", _layerCount, MetricScaling.None);
            result.AddMetric("FloatingStartCount", built.FloatingStartCount, MetricScaling.None);
            result.AddMetric("OverhangAreaFraction", built.OverhangAreaFraction, MetricScaling.None);
            result.AddMetric("HotColdLeakVoxels", built.HotColdLeakVoxels, MetricScaling.None);

            return result;
        }

        private static float Read(Dictionary<string, float> parameters, string name)
        {
            if (parameters.TryGetValue(name, out float value) && float.IsFinite(value))
                return value;
            throw new InvalidOperationException(
                $"[GEOMETRY] Missing or non-finite parameter '{name}'. Check BaseParameters and ParameterBounds in project.json.");
        }

        private static float ReadOptional(Dictionary<string, float> parameters, string name, float fallback)
            => parameters.TryGetValue(name, out float value) && float.IsFinite(value) ? value : fallback;

        private static float ReadPositive(Dictionary<string, float>? targets, string key, float fallback)
        {
            if (targets == null || !targets.TryGetValue(key, out float value))
                return fallback;
            if (!float.IsFinite(value) || value <= 0f)
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} CounterflowHeatExchanger OptimizationTargets.{key} must be finite and > 0 (got {value}).");
            return value;
        }
    }
}
