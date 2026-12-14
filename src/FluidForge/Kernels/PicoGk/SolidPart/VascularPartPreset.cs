using System;
using System.Collections.Generic;
using FluidForge.Kernels.Vascular;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Ergonomic presets composing <see cref="SolidPartSpec"/> for vascular cooling manifolds
    /// in either <see cref="SolidPartBuildMode.DirectPrintable"/> or <see cref="SolidPartBuildMode.TopologyOptPrep"/> mode.
    /// </summary>
    public static class VascularPartPreset
    {
        public static SolidPartSpec CreateDefault(
            SolidPartBuildMode mode = SolidPartBuildMode.DirectPrintable,
            IReadOnlyList<PartFeatureSpec>? features = null,
            SupportGenerationOptions? supports = null,
            string? nonDesignStlPath = null,
            string? designEnvelopeStlPath = null)
        {
            return new SolidPartSpec(
                BuildMode: mode,
                PrintBedZ: 0f,
                MaxOverhangDeg: 45f,
                ClosingRadiusMm: mode == SolidPartBuildMode.DirectPrintable ? 3f : 0f,
                SmoothMm: mode == SolidPartBuildMode.DirectPrintable ? 0.6f : 0f,
                FluidPortOverhangMm: 10f,
                ShellPortOverhangMm: 0.5f,
                Features: features ?? Array.Empty<PartFeatureSpec>(),
                Supports: mode == SolidPartBuildMode.DirectPrintable
                    ? (supports ?? SupportGenerationOptions.Default)
                    : SupportGenerationOptions.Disabled,
                NonDesignStlPath: nonDesignStlPath,
                DesignEnvelopeStlPath: designEnvelopeStlPath);
        }

        public static SolidPartBuildResult BuildDirectPrintable(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            string stlPath,
            IReadOnlyList<PartFeatureSpec>? features = null,
            SupportGenerationOptions? supports = null)
        {
            SolidPartSpec spec = CreateDefault(SolidPartBuildMode.DirectPrintable, features, supports);
            return PrintableSolidBuilder.BuildAndExport(graph, problem, spec, stlPath);
        }

        public static SolidPartBuildResult BuildTopologyOptPrep(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            string nonDesignStlPath,
            string? designEnvelopeStlPath = null,
            IReadOnlyList<PartFeatureSpec>? features = null)
        {
            SolidPartSpec spec = CreateDefault(
                SolidPartBuildMode.TopologyOptPrep,
                features,
                SupportGenerationOptions.Disabled,
                nonDesignStlPath,
                designEnvelopeStlPath);
            return PrintableSolidBuilder.BuildAndExport(graph, problem, spec, nonDesignStlPath);
        }
    }
}
