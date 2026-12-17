using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Kernels.Vascular;
using PicoGK;

namespace FluidForge.Projects.TwoTierRing
{
    /// <summary>
    /// Level-2 <see cref="IVariantTransformer"/> preparing a CFD-optimized <c>TwoTierRing</c> candidate for
    /// 3D Voxel-SIMP topology optimization and downstream CalculiX validation:
    /// exports <c>geometry.fluid_void</c>, <c>geometry.non_design</c>, <c>geometry.design_envelope</c>,
    /// and <c>zones.manifest</c> (<see cref="OutputConventions.ZonesManifestArtifactKey"/>) inside the active
    /// PicoGK <c>Library.Go</c> scope while preserving all upstream CFD artifacts and metrics.
    /// </summary>
    public sealed class TwoTierRingTopoOptPrepTransformer : IVariantTransformer
    {
        public const string DefaultName = "TwoTierRingTopoOptPrep";
        public const string NonDesignArtifactKey = "geometry.non_design";
        public const string DesignEnvelopeArtifactKey = "geometry.design_envelope";
        public const string FluidVoidArtifactKey = "geometry.fluid_void";

        /// <summary>Zone of the fluid-wetted surfaces (internal design pressure, see solvers/fem.json).</summary>
        public const string FluidWettedZoneName = "fluid_wetted";

        private static readonly JsonSerializerOptions ZonesJsonOptions = new()
        {
            WriteIndented = true,
            IncludeFields = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public string Name => DefaultName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => Array.Empty<string>();

        public IReadOnlyCollection<string> ProducedArtifacts => new[]
        {
            NonDesignArtifactKey,
            DesignEnvelopeArtifactKey,
            FluidVoidArtifactKey,
            OutputConventions.ZonesManifestArtifactKey
        };

        public CandidateRecord Transform(CandidateRecord input, TransformContext context)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(context);

            ProjectConfig project = context.ProjectContext.Project;
            var dna = new Dictionary<string, float>(project.BaseParameters, StringComparer.Ordinal);
            foreach (var kvp in input.Parameters)
                dna[kvp.Key] = kvp.Value;

            VascularProblemSpec spec = TwoTierRingProblem.BuildSpec(project);
            TwoTierRingLayout layout = TwoTierRingProblem.LayoutFor(project);
            VascularNetwork net = VascularEngine.Build(
                spec,
                TwoTierRingProblem.ToOptions(dna, project),
                null,
                TwoTierRingProblem.Fluid);

            string candDir = Path.Combine(
                context.StepWorkingDirectory,
                SanitizePathSegment(string.IsNullOrWhiteSpace(input.CandidateId) ? "candidate" : input.CandidateId));
            Directory.CreateDirectory(candDir);

            string fluidVoidPath = Path.Combine(candDir, "fluid_void.stl");
            string nonDesignPath = Path.Combine(candDir, "non_design.stl");
            string designEnvelopePath = Path.Combine(candDir, "design_envelope.stl");
            string zonesManifestPath = Path.Combine(candDir, "zones_manifest.json");

            // 1. Export watertight PicoGK fluid-void STL matching the exact vascular channel voxels
            float fluidVolumeMm3;
            using (Voxels fluidVoxels = VascularVoxelBuilder.BuildFluidVoxels(
                net.Graph,
                spec,
                VascularVoxelBuildOptions.FluidDefault with { PortOverhangMm = 10f }))
            {
                fluidVolumeMm3 = FunctionalFeatureOps.ExportBinaryStl(fluidVoxels, fluidVoidPath);
            }

            // 2. Build TopologyOptPrep NonDesign + DesignEnvelope + BoundaryZones
            SolidPartSpec partSpec = TwoTierRingSolidBuilder.CreatePartSpec(
                spec,
                layout,
                SolidPartBuildMode.TopologyOptPrep,
                nonDesignStlPath: nonDesignPath,
                designEnvelopeStlPath: designEnvelopePath);

            SolidPartBuildResult prepResult = PrintableSolidBuilder.BuildAndExport(
                net.Graph,
                spec,
                partSpec,
                nonDesignPath);

            if (!File.Exists(nonDesignPath) || !File.Exists(designEnvelopePath))
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} TwoTierRingTopoOptPrep failed to export NonDesign or DesignEnvelope STLs for '{input.CandidateId}'.");
            }

            // 3. Serialize BoundaryZones manifest (JSON array with IncludeFields=true, compatible with WorkflowController & voxel_simp_langelaar.py)
            //    plus the fluid-wetted surface (Phase 5.1 WP8): faces within 0.4 mm (= BaseVoxelResolution) of the exported
            //    fluid void carry the internal design pressure in SIMP and in the CalculiX validation.
            var zones = new List<BoundaryZoneSpec>(prepResult.BoundaryZones)
            {
                new(FluidWettedZoneName, BoundaryZoneRole.Load, BoundaryZoneShape.PatchStl, LengthMm: 0.4f, PatchStlPath: fluidVoidPath)
            };
            File.WriteAllText(zonesManifestPath, JsonSerializer.Serialize(zones, ZonesJsonOptions));

            // 4. Preserve all upstream artifacts & metrics and attach topology-prep artifacts
            CandidateRecord output = input.Clone();
            output.Artifacts[NonDesignArtifactKey] = nonDesignPath;
            output.Artifacts[DesignEnvelopeArtifactKey] = designEnvelopePath;
            output.Artifacts[FluidVoidArtifactKey] = fluidVoidPath;
            output.Artifacts[OutputConventions.ZonesManifestArtifactKey] = zonesManifestPath;
            output.Metrics["Prep_NonDesignVolumeMm3"] = prepResult.SolidVolumeMm3;
            output.Metrics["Prep_FluidVoidVolumeMm3"] = fluidVolumeMm3;
            output.Metrics["Prep_BoundaryZoneCount"] = zones.Count;
            return output;
        }

        private static string SanitizePathSegment(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            string cleaned = sb.ToString().Trim();
            return string.IsNullOrEmpty(cleaned) ? "candidate" : cleaned;
        }
    }
}
