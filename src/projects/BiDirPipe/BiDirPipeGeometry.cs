using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using Leap71.ShapeKernel;
using PicoGK;

namespace FluidForge.Projects.BiDirPipe
{
    /// <summary>
    /// Lightweight, watertight asymmetric internal-flow pipe/diffuser generator for <c>BiDirPipe</c>.
    ///
    /// <para>
    /// The channel tapers asymmetrically from <c>inlet</c> (<c>R_in</c>) to <c>outlet</c>
    /// (<c>R_out = R_in * DiffuserRatio</c>) while deflecting laterally by <c>BendOffsetMm</c>
    /// along an asymmetric cubic S-curve, producing distinct forward vs. reverse pressure drops
    /// (<c>CfdForward_PressureDrop</c> vs. <c>CfdReverse_PressureDrop</c>).
    /// </para>
    /// </summary>
    public sealed class BiDirPipeGeometry : IGeometryGenerator
    {
        public const float DefaultInletRadiusMm = 10.0f;
        public const float DefaultLengthMm = 70.0f;
        public const float PortExtensionMm = 4.0f;

        private readonly float _inletRadiusMm;
        private readonly float _lengthMm;

        public BiDirPipeGeometry(ProjectConfig? project = null)
        {
            _inletRadiusMm = ReadTargetOrDefault(project, "InletRadiusMm", DefaultInletRadiusMm);
            _lengthMm = ReadTargetOrDefault(project, "PipeLengthMm", DefaultLengthMm);
        }

        /// <inheritdoc />
        public GeometryResult GenerateAndExport(
            int iteration,
            int variant,
            Dictionary<string, float> parameters,
            string outputDirectory,
            SimulationConfig config)
        {
            float diffuserRatio = Read(parameters, "DiffuserRatio");
            float bendOffsetMm = Read(parameters, "BendOffsetMm");
            float outletRadiusMm = _inletRadiusMm * diffuserRatio;

            BuiltFluidVolume built = BuildAsymmetricChannel(_lengthMm, _inletRadiusMm, outletRadiusMm, bendOffsetMm);
            try
            {
                InternalFlowExportResult exported = MultiPatchFluidExporter.Export(
                    built.FluidVoxels,
                    built.Ports,
                    built.FluidSeedPoint,
                    outputDirectory,
                    $"Model_Gen{iteration}_Var{variant}");

                GeometryResult result = exported.ToGeometryResult();
                result.NamedGeometries["geometry.fluid"] = result.StlPath;

                result.BoundaryZones.Add(new BoundaryZoneSpec(
                    Name: "inlet_mount",
                    Role: BoundaryZoneRole.Mount,
                    Shape: BoundaryZoneShape.Ring,
                    Origin: new Vector3(0f, 0f, 0f),
                    Axis: -Vector3.UnitX,
                    RadiusMm: _inletRadiusMm + 4.0f,
                    InnerRadiusMm: _inletRadiusMm,
                    LengthMm: 6.0f));

                result.BoundaryZones.Add(new BoundaryZoneSpec(
                    Name: "outlet_mount",
                    Role: BoundaryZoneRole.Mount,
                    Shape: BoundaryZoneShape.Ring,
                    Origin: new Vector3(_lengthMm, bendOffsetMm, 0f),
                    Axis: Vector3.UnitX,
                    RadiusMm: outletRadiusMm + 4.0f,
                    InnerRadiusMm: outletRadiusMm,
                    LengthMm: 6.0f));

                result.AddMetric("DiffuserRatio", diffuserRatio, MetricScaling.None);
                result.AddMetric("BendOffsetMm", bendOffsetMm, MetricScaling.Linear);
                result.AddMetric("InletRadiusMm", _inletRadiusMm, MetricScaling.Linear);
                result.AddMetric("OutletRadiusMm", outletRadiusMm, MetricScaling.Linear);
                return result;
            }
            finally
            {
                built.FluidVoxels.Dispose();
            }
        }

        private static BuiltFluidVolume BuildAsymmetricChannel(
            float lengthMm,
            float inletRadiusMm,
            float outletRadiusMm,
            float bendOffsetMm)
        {
            const float SpacingMm = 1.0f;
            float totalLength = lengthMm + 2f * PortExtensionMm;
            int steps = Math.Max(40, (int)MathF.Ceiling(totalLength / SpacingMm));
            var points = new List<Vector3>(steps + 1);

            for (int i = 0; i <= steps; i++)
            {
                float x = -PortExtensionMm + totalLength * (i / (float)steps);
                float u = Math.Clamp(x / lengthMm, 0f, 1f);
                // Asymmetric smooth S-curve (biased toward inlet via u^1.35) with zero slope at both ports
                float w = MathF.Pow(u, 1.35f);
                float smooth = w * w * (3f - 2f * w);
                float y = bendOffsetMm * smooth;
                points.Add(new Vector3(x, y, 0f));
            }

            Frames frames = new Frames(points, Vector3.UnitZ, bEnsureFrameContinuity: true, fReparametrisationSpacing: SpacingMm);
            BaseCylinder channel = new BaseCylinder(frames, inletRadiusMm);
            channel.SetPolarSteps(96);
            channel.SetLengthSteps((uint)Math.Max(60, steps));

            float tInletEnd = PortExtensionMm / totalLength;
            float tOutletStart = (PortExtensionMm + lengthMm) / totalLength;
            float activeSpan = MathF.Max(1e-4f, tOutletStart - tInletEnd);

            var radiusLine = new LineModulation(fRatio =>
            {
                if (fRatio <= tInletEnd) return inletRadiusMm;
                if (fRatio >= tOutletStart) return outletRadiusMm;

                float u = (fRatio - tInletEnd) / activeSpan;
                // Steep upstream expansion/contraction followed by gentler downstream recovery (fluid-diode asymmetry)
                float s = MathF.Pow(u, 0.75f);
                float blend = s * s * (3f - 2f * s);
                return inletRadiusMm + (outletRadiusMm - inletRadiusMm) * blend;
            });
            channel.SetRadius(new SurfaceModulation(radiusLine));

            Voxels fluidVoxels = channel.voxConstruct();

            var ports = new[]
            {
                new FlowPort("inlet", new Vector3(0f, 0f, 0f), -Vector3.UnitX, inletRadiusMm),
                new FlowPort("outlet", new Vector3(lengthMm, bendOffsetMm, 0f), Vector3.UnitX, outletRadiusMm)
            };

            float midU = 0.5f;
            float midW = MathF.Pow(midU, 1.35f);
            float midY = bendOffsetMm * (midW * midW * (3f - 2f * midW));
            Vector3 seedPoint = new Vector3(lengthMm * midU, midY, 0f);

            return new BuiltFluidVolume(fluidVoxels, ports, seedPoint);
        }

        private static float ReadTargetOrDefault(ProjectConfig? project, string key, float fallback)
        {
            if (project?.OptimizationTargets != null &&
                project.OptimizationTargets.TryGetValue(key, out float value))
            {
                if (!float.IsFinite(value) || value <= 0f)
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} BiDirPipe OptimizationTargets.{key} must be finite and > 0 (got {value}).");
                }
                return value;
            }
            return fallback;
        }

        private static float Read(Dictionary<string, float> parameters, string name)
        {
            if (parameters.TryGetValue(name, out float value)) return value;

            throw new InvalidOperationException(
                $"[GEOMETRY] Missing parameter '{name}'. Add it to BaseParameters and ParameterBounds in project.json.");
        }
    }
}
