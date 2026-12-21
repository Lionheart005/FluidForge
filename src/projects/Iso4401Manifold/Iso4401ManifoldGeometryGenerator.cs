using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Solvers.Fem;
using PicoGK;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>Which CFD domain a generator exports.</summary>
    public enum Iso4401CfdDomain
    {
        /// <summary>Supply network P_in → P1, P2 (patches inlet, outlet_1, outlet_2, wall).</summary>
        SupplyP,

        /// <summary>Return collector T1 + T2 → T_out (patches inlet = T1 ∪ T2, outlet, wall).</summary>
        ReturnT
    }

    /// <summary>
    /// Geometry generator of the Iso4401Manifold: builds the full six-channel layout (bionic or 90° drilled), checks the
    /// analytic clearances, and exports one single connected, watertight CFD domain (SupplyP or ReturnT) with an explicit
    /// <c>FluidSeedPoint</c> on the axis of the straight external lead-in. The SupplyP generator optionally exports a
    /// structural preview (<c>geometry.solid</c> = non-design solid) for the inspection sheet.
    /// </summary>
    public sealed class Iso4401ManifoldGeometryGenerator : IGeometryGenerator
    {
        public const string SupplyPArtifactKey = "geometry.fluid_supply_p";
        public const string ReturnTArtifactKey = "geometry.fluid_return_t";

        private readonly ProjectConfig? _project;
        private readonly Iso4401CfdDomain _domain;
        private readonly bool _drilled;
        private readonly float _wallThicknessMm;
        private readonly bool _exportSolidPreview;

        /// <param name="project">Project configuration (OptimizationTargets: WallThicknessMm, UseDrilledBaseline, ExportSolidPreview).</param>
        /// <param name="domain">CFD domain to export.</param>
        /// <param name="forceDrilled">True for the BaselineSupplyP / BaselineReturnT generators (independent of UseDrilledBaseline).</param>
        public Iso4401ManifoldGeometryGenerator(ProjectConfig? project, Iso4401CfdDomain domain = Iso4401CfdDomain.SupplyP, bool forceDrilled = false)
        {
            _project = project;
            _domain = domain;
            _drilled = forceDrilled || Iso4401Targets.UseDrilledBaseline(project);
            _wallThicknessMm = Iso4401Targets.WallThicknessMm(project);
            _exportSolidPreview = domain == Iso4401CfdDomain.SupplyP && Iso4401Targets.Flag(project, "ExportSolidPreview", true);
        }

        /// <inheritdoc />
        public GeometryResult GenerateAndExport(
            int iteration,
            int variant,
            Dictionary<string, float> parameters,
            string outputDirectory,
            SimulationConfig config)
        {
            List<ChannelNetwork> networks = _drilled
                ? Iso4401Layout.BuildDrilled()
                : Iso4401Layout.BuildBionic(Iso4401Design.From(parameters, _project));
            ClearanceReport clearance = Iso4401Layout.Evaluate(networks);

            string domainName = _domain == Iso4401CfdDomain.SupplyP ? "P" : "T";
            ChannelNetwork cfdNetwork = Iso4401Layout.SelectNetwork(networks, domainName);
            string baseName = _domain == Iso4401CfdDomain.SupplyP
                ? $"Model_Gen{iteration}_Var{variant}"
                : $"Model_Gen{iteration}_Var{variant}_ReturnT";

            InternalFlowExportResult exported;
            using (Voxels fluid = Iso4401VoxelBuilder.BuildFluid(new[] { cfdNetwork }))
            {
                exported = _domain == Iso4401CfdDomain.SupplyP
                    ? MultiPatchFluidExporter.Export(fluid, SupplyPorts(), SupplySeed, outputDirectory, baseName)
                    : Iso4401VoxelBuilder.ExportMerged(fluid, ReturnPorts(), ReturnMerge, ReturnSeed, outputDirectory, baseName);
            }

            GeometryResult result = exported.ToGeometryResult();
            result.NamedGeometries[_domain == Iso4401CfdDomain.SupplyP ? SupplyPArtifactKey : ReturnTArtifactKey] = exported.CombinedStlPath;
            result.BoundaryZones.AddRange(Iso4401VoxelBuilder.InspectionZones());

            result.AddMetric("Geo_MinChannelWallMm", clearance.MinChannelWallMm, MetricScaling.Linear);
            result.AddMetric("Geo_MinKeepOutClearanceMm", clearance.MinKeepOutClearanceMm, MetricScaling.Linear);
            result.AddMetric("Geo_MinOuterWallMm", clearance.MinOuterWallMm, MetricScaling.Linear);
            result.AddMetric("Geo_MinChannelDiameterMm", clearance.MinChannelDiameterMm, MetricScaling.Linear);
            result.AddMetric("Geo_UseDrilledBaseline", _drilled ? 1f : 0f);

            if (_exportSolidPreview)
            {
                string solidPath = Path.Combine(outputDirectory, $"{baseName}_nondesign_preview.stl");
                using Voxels allFluid = Iso4401VoxelBuilder.BuildFluid(networks);
                using Voxels solid = _drilled ? Iso4401VoxelBuilder.BuildDesignEnvelope(allFluid) : Iso4401VoxelBuilder.BuildNonDesign(allFluid, _wallThicknessMm);
                float volume = Iso4401VoxelBuilder.ExportStl(solid, solidPath);
                if (volume > 0f && File.Exists(solidPath))
                {
                    result.NamedGeometries["geometry.solid"] = solidPath;
                    result.AddMetric("Geo_SolidPreviewVolumeMm3", volume, MetricScaling.Volume);
                    result.AddMetric("Geo_SolidPreviewWallP5Mm", (float)WallThicknessEstimator.Analyze(StlWriter.ReadTriangles(solidPath)).MinWallThicknessMm, MetricScaling.Linear);
                }
            }

            Console.WriteLine(
                $"[GEOMETRY] Iso4401Manifold {(_drilled ? "drilled baseline" : "bionic")} {_domain}: "
                + $"min channel wall {clearance.MinChannelWallMm:F2} mm ({clearance.MinChannelWallPair}), "
                + $"min keep-out clearance {clearance.MinKeepOutClearanceMm:F2} mm ({clearance.MinKeepOutPair}), "
                + $"min outer wall {clearance.MinOuterWallMm:F2} mm ({clearance.MinOuterWallChannel}).");
            return result;
        }

        // ---------------- ports and seed points ----------------

        /// <summary>Seed point on the axis of the straight G3/8 P_in lead-in (6 mm inside the part).</summary>
        public static readonly Vector3 SupplySeed = Iso4401Layout.PortPIn + new Vector3(6f, 0f, 0f);

        /// <summary>Seed point on the axis of the straight G3/8 T_out lead-in (6 mm inside the part).</summary>
        public static readonly Vector3 ReturnSeed = Iso4401Layout.PortTOut - new Vector3(6f, 0f, 0f);

        private static readonly IReadOnlyDictionary<string, string> ReturnMerge =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["inlet_t1"] = "inlet", ["inlet_t2"] = "inlet" };

        public static IReadOnlyList<FlowPort> SupplyPorts() => new[]
        {
            new FlowPort("inlet", Iso4401Layout.PortPIn, -Vector3.UnitX, Iso4401Layout.MainRadiusMm),
            new FlowPort("outlet_1", Iso4401Layout.ValvePortCap(Iso4401Layout.PXy(0)), Vector3.UnitZ, Iso4401Layout.PortRadiusMm),
            new FlowPort("outlet_2", Iso4401Layout.ValvePortCap(Iso4401Layout.PXy(1)), Vector3.UnitZ, Iso4401Layout.PortRadiusMm)
        };

        /// <summary>T1 and T2 caps (outward normal +Z, flow -Z into the part) become one <c>inlet</c> patch.</summary>
        public static IReadOnlyList<FlowPort> ReturnPorts() => new[]
        {
            new FlowPort("inlet_t1", Iso4401Layout.ValvePortCap(Iso4401Layout.TXy(0)), Vector3.UnitZ, Iso4401Layout.PortRadiusMm),
            new FlowPort("inlet_t2", Iso4401Layout.ValvePortCap(Iso4401Layout.TXy(1)), Vector3.UnitZ, Iso4401Layout.PortRadiusMm),
            new FlowPort("outlet", Iso4401Layout.PortTOut, Vector3.UnitX, Iso4401Layout.MainRadiusMm)
        };
    }

    /// <summary>Typed access to <c>OptimizationTargets</c> of project.json.</summary>
    public static class Iso4401Targets
    {
        public const float DefaultWallThicknessMm = 3.5f;

        public static bool UseDrilledBaseline(ProjectConfig? project) => Flag(project, "UseDrilledBaseline", false);

        public static float WallThicknessMm(ProjectConfig? project)
        {
            if (project?.OptimizationTargets != null && project.OptimizationTargets.TryGetValue("WallThicknessMm", out float t))
            {
                if (!float.IsFinite(t) || t < 3.0f)
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Iso4401Manifold OptimizationTargets.WallThicknessMm must be >= 3.0 mm (got {t}): "
                        + "the VoxelSimp step (VoxelSizeMm 1.5, VoxelSizeGuard Error) needs t_min >= 2 voxels.");
                }

                return t;
            }

            return DefaultWallThicknessMm;
        }

        public static bool Flag(ProjectConfig? project, string key, bool fallback)
            => project?.OptimizationTargets != null && project.OptimizationTargets.TryGetValue(key, out float v)
                ? v >= 0.5f
                : fallback;
    }
}
