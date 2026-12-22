using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Solvers.Common;
using PicoGK;

namespace FluidForge.Projects.OrganicHeatSink
{
    /// <summary>
    /// Geometry generator for the <c>OrganicHeatSink</c> showcase built on
    /// <see cref="HeatExchangerPartAssembler"/>:
    /// <list type="bullet">
    /// <item><c>FinFamily &lt; 0.5</c>: unbranched <see cref="TechnicalFinKind.StraightPlate"/> baseline.</item>
    /// <item><c>FinFamily &gt;= 0.5</c>: branching <see cref="OrganicFinKind.GrowingLamellae"/> organic fins.</item>
    /// </list>
    /// Both families share the same envelope, baseplate, fin height, primary fin count, and root thickness
    /// so the comparison isolates the effect of branching and tapering. Exports watertight
    /// <c>geometry.solid.stl</c>, <c>geometry.fluid.stl</c>, named patch STLs
    /// (<c>inlet</c>, <c>outlet</c>, <c>heated_walls</c>, <c>adiabatic_walls</c>), OpenFOAM sidecars
    /// (<c>.patches.json</c>, <c>.seed.json</c>), <c>zones_manifest.json</c>, and <see cref="BoundaryZoneSpec"/>s.
    /// </summary>
    public sealed class OrganicHeatSinkGeometryGenerator : IGeometryGenerator
    {
        public const float DefaultEnvelopeXMm = 50.0f;
        public const float DefaultEnvelopeYMm = 32.0f;
        public const float DefaultEnvelopeZMm = 16.0f;
        public const float DefaultBaseplateThicknessMm = 2.0f;
        public const float DefaultFinHeightMm = 12.0f;
        public const int DefaultBranchCount = 2;
        public const float DefaultBranchGapMm = 1.4f;
        public const float DefaultMinWallThicknessMm = 0.8f;
        public const float DefaultMinChannelGapMm = 1.2f;
        public const float DefaultMaxOverhangDeg = 45.0f;

        /// <summary>Reference density of AlSi10Mg (g/mm^3) from <see cref="ThermalMaterials.AlSi10Mg"/> (kg/m^3 / 1e6).</summary>
        public static float AlSi10MgDensityGPerMm3 => (float)(ThermalMaterials.AlSi10Mg.DensityKgM3 / 1.0e6);

        private readonly float _envX;
        private readonly float _envY;
        private readonly float _envZ;
        private readonly float _baseplateMm;
        private readonly float _finHeightMm;
        private readonly int _branchCount;
        private readonly float _branchGapMm;
        private readonly float _minWallMm;
        private readonly float _minGapMm;
        private readonly float _maxOverhangDeg;

        public OrganicHeatSinkGeometryGenerator(ProjectConfig? project = null)
        {
            Dictionary<string, float>? t = project?.OptimizationTargets;
            _envX = ReadPositive(t, "EnvelopeXMm", DefaultEnvelopeXMm);
            _envY = ReadPositive(t, "EnvelopeYMm", DefaultEnvelopeYMm);
            _envZ = ReadPositive(t, "EnvelopeZMm", DefaultEnvelopeZMm);
            _baseplateMm = ReadPositive(t, "BaseplateThicknessMm", DefaultBaseplateThicknessMm);
            _finHeightMm = ReadPositive(t, "FinHeightMm", DefaultFinHeightMm);
            _branchCount = Math.Max(1, (int)MathF.Round(ReadPositive(t, "BranchCount", DefaultBranchCount)));
            _branchGapMm = ReadPositive(t, "BranchGapMm", DefaultBranchGapMm);
            _minWallMm = ReadPositive(t, "MinWallThicknessMm", DefaultMinWallThicknessMm);
            _minGapMm = ReadPositive(t, "MinChannelGapMm", DefaultMinChannelGapMm);
            _maxOverhangDeg = ReadPositive(t, "MaxOverhangDeg", DefaultMaxOverhangDeg);

            if (_baseplateMm >= _envZ)
                throw new InvalidOperationException($"{OutputConventions.ConfigTag} OrganicHeatSink BaseplateThicknessMm ({_baseplateMm}) must be < EnvelopeZMm ({_envZ}).");
            if (_finHeightMm > _envZ - _baseplateMm + 1e-4f)
                throw new InvalidOperationException($"{OutputConventions.ConfigTag} OrganicHeatSink FinHeightMm ({_finHeightMm}) exceeds free height ({_envZ - _baseplateMm}).");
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

            float finFamily = Read(parameters, "FinFamily");
            bool isOrganic = finFamily >= 0.5f;
            float finCount = Math.Clamp(Read(parameters, "FinCount"), 2.0f, 8.0f);
            float rootThicknessMm = Read(parameters, "RootThicknessMm");
            float tipTaper = Math.Clamp(Read(parameters, "TipTaper"), 0.1f, 1.0f);
            float splitHeightFraction = Math.Clamp(Read(parameters, "SplitHeightFraction"), 0.1f, 0.85f);

            // Continuous pitch relaxation: exact `n` primary fins at integer values (3.0 -> 3, 4.0 -> 4)
            // across EnvelopeYMm for both StraightPlate and GrowingLamellae.
            float rootPitchMm = (_envY + rootThicknessMm) / (finCount + 1.0f) - 0.05f;
            float splitHeightMm = splitHeightFraction * _finHeightMm;

            var envelope = FinEnvelopeSpec.Rectangular(
                Vector3.Zero,
                new Vector3(_envX, _envY, _envZ),
                _baseplateMm);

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

            // Keep assembly filenames clean ("geometry.solid.stl", "geometry.fluid.stl", patch STLs, sidecars)
            // inside the variant's outputDirectory.
            var options = new HeatExchangerAssemblyOptions(outputDirectory, BaseName: "geometry")
            {
                WriteZonesManifest = true
            };

            HeatExchangerBuildResult built;
            if (isOrganic)
            {
                var organicSpec = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, envelope, _finHeightMm)
                {
                    RootPitchMm = rootPitchMm,
                    RootThicknessMm = rootThicknessMm,
                    SplitHeightMm = splitHeightMm,
                    ThicknessTaper = tipTaper,
                    BranchCount = _branchCount,
                    BranchGapMm = _branchGapMm,
                    FlowAlignmentDeg = 0f
                };
                built = HeatExchangerPartAssembler.Build(organicSpec, printability, options);
            }
            else
            {
                var baselineSpec = new TechnicalFinSpec(
                    TechnicalFinKind.StraightPlate,
                    envelope,
                    _finHeightMm,
                    ThicknessMm: rootThicknessMm,
                    PitchMm: rootPitchMm);
                built = HeatExchangerPartAssembler.Build(baselineSpec, printability, options);
            }

            FluidDomainResult domain = built.FluidDomains[0];
            var result = new GeometryResult
            {
                Kind = GeometryKind.SurfaceStl,
                StlPath = domain.StlPath,
                FluidSeedPoint = domain.SeedPoint,
                MeshUnit = "mm"
            };

            result.NamedGeometries["geometry.fluid"] = domain.StlPath;
            result.NamedGeometries["geometry.solid"] = built.SolidStlPath;
            result.BoundaryZones.AddRange(built.BoundaryZones);

            foreach (KeyValuePair<string, string> patch in domain.PatchStlPaths)
                result.AddSurfacePatch(patch.Key, patch.Value);

            float massG = built.SolidVolumeMm3 * AlSi10MgDensityGPerMm3;
            result.AddMetric("Volume", built.SolidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("SolidVolumeMm3", built.SolidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("FluidVolumeMm3", built.FluidVolumeMm3, MetricScaling.Volume);
            result.AddMetric("Mass", massG, MetricScaling.Volume);
            result.AddMetric("WettedSurfaceMm2", built.WettedSurfaceMm2, MetricScaling.Area);
            result.AddMetric("HydraulicDiameterMm", built.HydraulicDiameterMm, MetricScaling.Linear);
            result.AddMetric("Porosity", built.Porosity, MetricScaling.None);
            result.AddMetric("NominalMinWallMm", built.NominalMinWallMm, MetricScaling.Linear);
            result.AddMetric("NominalMinGapMm", built.NominalMinGapMm, MetricScaling.Linear);
            result.AddMetric("FloatingStartCount", built.FloatingStartCount, MetricScaling.None);
            result.AddMetric("OverhangAreaFraction", built.OverhangAreaFraction, MetricScaling.None);
            result.AddMetric("FinFamilyResolved", isOrganic ? 1f : 0f, MetricScaling.None);
            result.AddMetric("RootPitchMm", rootPitchMm, MetricScaling.Linear);

            return result;
        }

        private static float Read(Dictionary<string, float> parameters, string name)
        {
            if (parameters.TryGetValue(name, out float value) && float.IsFinite(value))
                return value;
            throw new InvalidOperationException(
                $"[GEOMETRY] Missing or non-finite parameter '{name}'. Check BaseParameters and ParameterBounds in project.json.");
        }

        private static float ReadPositive(Dictionary<string, float>? targets, string key, float fallback)
        {
            if (targets == null || !targets.TryGetValue(key, out float value))
                return fallback;
            if (!float.IsFinite(value) || value <= 0f)
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} OrganicHeatSink OptimizationTargets.{key} must be finite and > 0 (got {value}).");
            return value;
        }
    }
}
