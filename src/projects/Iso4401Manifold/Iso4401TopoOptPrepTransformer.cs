using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;
using PicoGK;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// Level-2 transformer preparing an Iso4401Manifold candidate for the structural steps.
    /// <list type="bullet">
    /// <item><c>Iso4401TopoOptPrep</c> (bionic): exports <c>geometry.fluid_void</c> (all six channels),
    /// <c>geometry.non_design</c> (WallThicknessMm pressure shells, ISO 4401 valve plate, G-port bosses, M8 collars),
    /// <c>geometry.design_envelope</c> (build space minus fluid and keep-outs) and <c>zones.manifest</c>.</item>
    /// <item><c>Iso4401BaselineSolidPrep</c> (90° drilled reference): the same artifacts plus <c>geometry.solid</c> =
    /// the full compact block 130 × 82 × 68 mm minus bores and keep-outs, validated without topology optimization.</item>
    /// </list>
    /// All upstream CFD artifacts and metrics (P_*, T_*) are preserved.
    /// </summary>
    public sealed class Iso4401TopoOptPrepTransformer : IVariantTransformer
    {
        public const string BionicName = "Iso4401TopoOptPrep";
        public const string BaselineName = "Iso4401BaselineSolidPrep";
        public const string NonDesignArtifactKey = "geometry.non_design";
        public const string DesignEnvelopeArtifactKey = "geometry.design_envelope";
        public const string FluidVoidArtifactKey = "geometry.fluid_void";
        public const string SolidArtifactKey = "geometry.solid";

        private static readonly JsonSerializerOptions ZonesJsonOptions = new()
        {
            WriteIndented = true,
            IncludeFields = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly bool _drilled;

        public Iso4401TopoOptPrepTransformer(bool drilled)
        {
            _drilled = drilled;
        }

        public string Name => _drilled ? BaselineName : BionicName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => Array.Empty<string>();

        public IReadOnlyCollection<string> ProducedArtifacts => _drilled
            ? new[] { NonDesignArtifactKey, DesignEnvelopeArtifactKey, FluidVoidArtifactKey, SolidArtifactKey, OutputConventions.ZonesManifestArtifactKey }
            : new[] { NonDesignArtifactKey, DesignEnvelopeArtifactKey, FluidVoidArtifactKey, OutputConventions.ZonesManifestArtifactKey };

        public CandidateRecord Transform(CandidateRecord input, TransformContext context)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(context);

            ProjectConfig project = context.ProjectContext.Project;
            var parameters = new Dictionary<string, float>(project.BaseParameters, StringComparer.Ordinal);
            foreach (var kvp in input.Parameters)
                parameters[kvp.Key] = kvp.Value;

            List<ChannelNetwork> networks = _drilled
                ? Iso4401Layout.BuildDrilled()
                : Iso4401Layout.BuildBionic(Iso4401Design.From(parameters, project));
            ClearanceReport clearance = Iso4401Layout.Evaluate(networks);
            float wall = Iso4401Targets.WallThicknessMm(project);

            string candDir = Path.Combine(context.StepWorkingDirectory, Sanitize(input.CandidateId));
            Directory.CreateDirectory(candDir);
            string fluidVoidPath = Path.Combine(candDir, "fluid_void.stl");
            string hpPath = Path.Combine(candDir, "fluid_wetted_hp.stl");
            string lpPath = Path.Combine(candDir, "fluid_wetted_lp.stl");
            string nonDesignPath = Path.Combine(candDir, "non_design.stl");
            string envelopePath = Path.Combine(candDir, "design_envelope.stl");
            string solidPath = Path.Combine(candDir, "solid_drilled_block.stl");
            string zonesPath = Path.Combine(candDir, "zones_manifest.json");

            float fluidVolume, nonDesignVolume, envelopeVolume;
            using (Voxels fluid = Iso4401VoxelBuilder.BuildFluid(networks))
            {
                using (Voxels trimmed = Iso4401VoxelBuilder.TrimToBuildSpace(fluid))
                    fluidVolume = Iso4401VoxelBuilder.ExportStl(trimmed, fluidVoidPath);

                ExportWetted(networks.Where(n => n.HighPressure), hpPath);
                ExportWetted(networks.Where(n => !n.HighPressure), lpPath);

                using (Voxels nonDesign = Iso4401VoxelBuilder.BuildNonDesign(fluid, wall))
                    nonDesignVolume = Iso4401VoxelBuilder.ExportStl(nonDesign, nonDesignPath);
                using (Voxels envelope = Iso4401VoxelBuilder.BuildDesignEnvelope(fluid))
                    envelopeVolume = Iso4401VoxelBuilder.ExportStl(envelope, envelopePath);
            }

            foreach (string path in new[] { fluidVoidPath, hpPath, lpPath, nonDesignPath, envelopePath })
            {
                if (!File.Exists(path))
                    throw new InvalidOperationException($"{OutputConventions.ErrorTag} {Name} failed to export '{Path.GetFileName(path)}' for '{input.CandidateId}'.");
            }

            List<BoundaryZoneSpec> zones = Iso4401VoxelBuilder.StructuralZones(hpPath, lpPath);
            File.WriteAllText(zonesPath, JsonSerializer.Serialize(zones, ZonesJsonOptions));

            double nonDesignWallP5 = WallThicknessEstimator.Analyze(StlWriter.ReadTriangles(nonDesignPath)).MinWallThicknessMm;

            CandidateRecord output = input.Clone();
            output.Artifacts[NonDesignArtifactKey] = nonDesignPath;
            output.Artifacts[DesignEnvelopeArtifactKey] = envelopePath;
            output.Artifacts[FluidVoidArtifactKey] = fluidVoidPath;
            output.Artifacts[OutputConventions.ZonesManifestArtifactKey] = zonesPath;
            if (_drilled)
            {
                // The drilled reference block is the full compact block (= design envelope), validated as is.
                File.Copy(envelopePath, solidPath, overwrite: true);
                output.Artifacts[SolidArtifactKey] = solidPath;
            }

            output.Metrics["Prep_NonDesignVolumeMm3"] = nonDesignVolume;
            output.Metrics["Prep_DesignEnvelopeVolumeMm3"] = envelopeVolume;
            output.Metrics["Prep_FluidVoidVolumeMm3"] = fluidVolume;
            output.Metrics["Prep_NonDesignWallP5Mm"] = (float)nonDesignWallP5;
            output.Metrics["Prep_MinChannelWallMm"] = clearance.MinChannelWallMm;
            output.Metrics["Prep_MinKeepOutClearanceMm"] = clearance.MinKeepOutClearanceMm;
            output.Metrics["Prep_BoundaryZoneCount"] = zones.Count;
            output.Metrics["Prep_UseDrilledBaseline"] = _drilled ? 1f : 0f;
            Console.WriteLine(
                $"[PREP] {Name} '{input.CandidateId}': non-design {nonDesignVolume:F0} mm³ (wall P5 {nonDesignWallP5:F2} mm), "
                + $"envelope {envelopeVolume:F0} mm³, fluid {fluidVolume:F0} mm³, {zones.Count} zones.");
            return output;
        }

        private static void ExportWetted(IEnumerable<ChannelNetwork> networks, string path)
        {
            using Voxels fluid = Iso4401VoxelBuilder.BuildFluid(networks);
            using Voxels trimmed = Iso4401VoxelBuilder.TrimToBuildSpace(fluid);
            Iso4401VoxelBuilder.ExportStl(trimmed, path);
        }

        private static string Sanitize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "candidate";
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            string cleaned = sb.ToString().Trim();
            return string.IsNullOrEmpty(cleaned) ? "candidate" : cleaned;
        }
    }
}
