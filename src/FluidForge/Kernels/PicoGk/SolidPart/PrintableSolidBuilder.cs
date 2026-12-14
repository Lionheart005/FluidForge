using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.Vascular;
using Leap71.ShapeKernel;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// General PicoGK solid-part builder wrapping vascular fluid networks into either:
    /// <list type="bullet">
    /// <item><see cref="SolidPartBuildMode.DirectPrintable"/>: 7-stage organic AM solid with self-supporting arches, pillars, closing, floating-start repair, and open fluid channels.</item>
    /// <item><see cref="SolidPartBuildMode.TopologyOptPrep"/>: protected non-design shell + functional interfaces with open fluid channels, optional design envelope STL, and FEA/TO boundary zones.</item>
    /// </list>
    /// Must run inside an active PicoGK <c>Library.Go</c> scope.
    /// </summary>
    public static class PrintableSolidBuilder
    {
        public static SolidPartBuildResult BuildAndExport(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            SolidPartSpec spec,
            string stlPath)
        {
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(problem);
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentException.ThrowIfNullOrWhiteSpace(stlPath);

            IReadOnlyList<PartFeatureSpec> features = spec.Features ?? Array.Empty<PartFeatureSpec>();
            SupportGenerationOptions supportsOpt = spec.Supports ?? SupportGenerationOptions.Default;

            using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(
                graph,
                problem,
                VascularVoxelBuildOptions.FluidDefault with { PortOverhangMm = spec.FluidPortOverhangMm });

            Voxels solid = VascularVoxelBuilder.BuildShellVoxels(
                graph,
                problem,
                VascularVoxelBuildOptions.ShellDefault with { PortOverhangMm = spec.ShellPortOverhangMm });

            int fixedFloatingStarts = 0;
            int unanchoredFloatingStarts = 0;

            try
            {
                if (spec.BuildMode == SolidPartBuildMode.TopologyOptPrep)
                {
                    return BuildTopologyOptPrep(solid, fluid, problem, spec, features, stlPath);
                }

                // Stage 1: Pre-closing additive features (flanges, domes, nozzles, bosses)
                FunctionalFeatureOps.ApplyPreClosingAdditiveFeatures(solid, features);
                spec.CustomBeforeClosing?.Invoke(solid);

                // Stage 2: Self-supporting arches, pillars, nozzle supports + 45-degree conduit roofs
                if (supportsOpt.Enabled)
                {
                    var supportLattice = new Lattice();
                    var nozzles = features.OfType<PortNozzleFeature>().ToList();
                    if (nozzles.Count > 0)
                        SelfSupportingStructureGenerator.AddPortNozzleSupports(supportLattice, nozzles, supportsOpt);
                    SelfSupportingStructureGenerator.AddChannelArches(supportLattice, graph, problem, supportsOpt);
                    spec.CustomSupports?.Invoke(supportLattice);
                    SelfSupportingStructureGenerator.MergeSupportsWithConduitRoofs(solid, supportLattice, supportsOpt);
                }

                // Stage 3: Organic morphological closing + smoothing
                if (spec.ClosingRadiusMm > 0f)
                {
                    Voxels closed = solid.voxOverOffset(spec.ClosingRadiusMm, 0f);
                    solid.Dispose();
                    solid = closed;
                }
                if (spec.SmoothMm > 0f)
                {
                    Voxels smoothed = solid.voxSmoothen(spec.SmoothMm);
                    solid.Dispose();
                    solid = smoothed;
                }

                // Stage 4: Sharp post-closing additive features (e.g., hex wrench flats)
                FunctionalFeatureOps.ApplyPostClosingAdditiveFeatures(solid, features);
                spec.CustomAfterClosing?.Invoke(solid);

                // Stage 5: Subtractive functional cuts (conduits, bolt holes, grooves, planar trims, slots)
                FunctionalFeatureOps.ApplySubtractiveFeatures(solid, features);
                spec.CustomAfterCuts?.Invoke(solid);

                // Stage 6: Iterative floating-start detection & pillar repair
                if (supportsOpt.Enabled && supportsOpt.DetectFloatingStarts && supportsOpt.MaxFloatingStartPasses > 0)
                {
                    FloatingStartOptions fsOpt = supportsOpt.FloatingStarts
                        ?? new FloatingStartOptions(PrintBedZ: spec.PrintBedZ);

                    for (int pass = 0; pass < supportsOpt.MaxFloatingStartPasses; pass++)
                    {
                        List<Vector3> starts = FloatingStartDetector.FindFloatingStarts(solid, fsOpt);
                        if (starts.Count == 0) break;

                        fixedFloatingStarts += starts.Count;
                        var extra = new Lattice();
                        foreach (Vector3 s in starts)
                            SelfSupportingStructureGenerator.AddObstacleBridgingPillar(extra, s + new Vector3(0f, 0f, 1.2f), supportsOpt);

                        SelfSupportingStructureGenerator.MergeSupportsWithConduitRoofs(solid, extra, supportsOpt);
                        FunctionalFeatureOps.ApplySubtractiveFeatures(solid, features);
                        spec.CustomAfterCuts?.Invoke(solid);
                    }

                    unanchoredFloatingStarts = FloatingStartDetector.FindFloatingStarts(solid, fsOpt).Count;
                }

                // Stage 7: Fluid channel subtraction LAST + post-fluid bores + dust removal & STL export
                solid.BoolSubtract(fluid);
                FunctionalFeatureOps.ApplyPostFluidSubtractiveFeatures(solid, features);
                spec.CustomAfterFluidSubtract?.Invoke(solid);

                float volumeMm3 = FunctionalFeatureOps.ExportBinaryStl(solid, stlPath);
                List<BoundaryZoneSpec> zones = FunctionalFeatureOps.CollectBoundaryZones(features, problem, stlPath);

                return new SolidPartBuildResult(
                    SolidStlPath: stlPath,
                    SolidVolumeMm3: volumeMm3,
                    FloatingStartCountFixed: fixedFloatingStarts,
                    UnanchoredFloatingStarts: unanchoredFloatingStarts,
                    NonDesignStlPath: null,
                    DesignEnvelopeStlPath: null,
                    BoundaryZones: zones);
            }
            finally
            {
                solid.Dispose();
            }
        }

        private static SolidPartBuildResult BuildTopologyOptPrep(
            Voxels solid,
            Voxels fluid,
            VascularProblemSpec problem,
            SolidPartSpec spec,
            IReadOnlyList<PartFeatureSpec> features,
            string stlPath)
        {
            // Skip manual support pillars; keep shell + all functional interfaces protected as Non-Design.
            FunctionalFeatureOps.ApplyPreClosingAdditiveFeatures(solid, features);
            spec.CustomBeforeClosing?.Invoke(solid);

            FunctionalFeatureOps.ApplyPostClosingAdditiveFeatures(solid, features);
            spec.CustomAfterClosing?.Invoke(solid);

            FunctionalFeatureOps.ApplySubtractiveFeatures(solid, features);
            spec.CustomAfterCuts?.Invoke(solid);

            // Always subtract fluid so internal channels remain strictly open in Non-Design.
            solid.BoolSubtract(fluid);
            FunctionalFeatureOps.ApplyPostFluidSubtractiveFeatures(solid, features);
            spec.CustomAfterFluidSubtract?.Invoke(solid);

            string nonDesignPath = string.IsNullOrWhiteSpace(spec.NonDesignStlPath) ? stlPath : spec.NonDesignStlPath;
            float volumeMm3 = FunctionalFeatureOps.ExportBinaryStl(solid, nonDesignPath);
            if (!string.Equals(nonDesignPath, stlPath, StringComparison.OrdinalIgnoreCase))
            {
                FunctionalFeatureOps.ExportBinaryStl(solid, stlPath);
            }

            string? envelopePath = null;
            if (!string.IsNullOrWhiteSpace(spec.DesignEnvelopeStlPath))
            {
                envelopePath = spec.DesignEnvelopeStlPath;
                using Voxels envelope = spec.CustomDesignEnvelopeFactory != null
                    ? spec.CustomDesignEnvelopeFactory()
                    : BuildDefaultBoundingEnvelope(solid);
                envelope.BoolSubtract(fluid);
                FunctionalFeatureOps.ApplySubtractiveFeatures(envelope, features);
                FunctionalFeatureOps.ApplyPostFluidSubtractiveFeatures(envelope, features);
                FunctionalFeatureOps.ExportBinaryStl(envelope, envelopePath);
            }

            List<BoundaryZoneSpec> zones = FunctionalFeatureOps.CollectBoundaryZones(features, problem, nonDesignPath);

            return new SolidPartBuildResult(
                SolidStlPath: stlPath,
                SolidVolumeMm3: volumeMm3,
                FloatingStartCountFixed: 0,
                UnanchoredFloatingStarts: 0,
                NonDesignStlPath: nonDesignPath,
                DesignEnvelopeStlPath: envelopePath,
                BoundaryZones: zones);
        }

        private static Voxels BuildDefaultBoundingEnvelope(Voxels nonDesign)
        {
            using Mesh m = new(nonDesign);
            List<StlTriangle> tris = PicoGkMeshMetrics.ToTriangles(m).ToList();
            if (tris.Count == 0)
                return new Voxels();

            Vector3 min = new(float.PositiveInfinity);
            Vector3 max = new(float.NegativeInfinity);
            foreach (StlTriangle t in tris)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }

            Vector3 size = max - min;
            Vector3 baseCenter = new(0.5f * (min.X + max.X), 0.5f * (min.Y + max.Y), min.Z);
            var box = new BaseBox(new LocalFrame(baseCenter, Vector3.UnitZ, Vector3.UnitX), size.Z, size.X, size.Y);
            return box.voxConstruct();
        }
    }
}
