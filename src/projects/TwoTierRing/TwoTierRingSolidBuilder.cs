using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Kernels.Vascular;
using PicoGK;

namespace FluidForge.Projects.TwoTierRing
{
    /// <summary>
    /// Builds the complete printable part around a vascular network by composing the general
    /// <see cref="PrintableSolidBuilder"/> / <see cref="VascularPartPreset"/> kernel with
    /// <see cref="TwoTierRingLayout"/> interfaces (sealing flange, O-ring grooves, four bolt domes,
    /// SW 22 hex inlet boss with G3/8 core bore, outlet nozzles, and conduit-bridging supports).
    /// Must run inside a PicoGK library scope.
    /// </summary>
    public static class TwoTierRingSolidBuilder
    {
        private const float FlangeInner = 33f, FlangeOuter = 75f, FlangeHeight = 6f;
        private const float HexFaceX = -101f, HexLength = 9f, HexInscribed = 11f, BossRadius = 10.4f, InletBoreRadius = 7.5f;
        private const float NozzleLength = 8f, NozzleRadius = 5.2f, PillarRadius = 2f, PillarPitch = 18f;
        private const float BoltHoleRadius = 2.75f, ToolRadius = 5f, BoltSeatZ = 7f, ConduitPlay = 1f;
        private const float PortOverhang = 10f, ClosingMm = 3f, SmoothMm = 0.6f;
        private static readonly float[] GrooveRadii = { 42f, 61f };

        /// <summary>Builds the part and writes it as one binary STL; returns the solid volume in mm³.</summary>
        public static float BuildAndExport(VascularTopologyGraph graph, VascularProblemSpec spec, TwoTierRingLayout layout, string stlPath)
        {
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(layout);
            ArgumentException.ThrowIfNullOrWhiteSpace(stlPath);

            SolidPartSpec partSpec = CreatePartSpec(spec, layout, SolidPartBuildMode.DirectPrintable);
            SolidPartBuildResult result = PrintableSolidBuilder.BuildAndExport(graph, spec, partSpec, stlPath);
            return result.SolidVolumeMm3;
        }

        /// <summary>Exports the conduits (obstacles that cross the ring) for pictures.</summary>
        public static void ExportConduits(TwoTierRingLayout layout, string stlPath)
        {
            ArgumentNullException.ThrowIfNull(layout);
            using Voxels env = new();
            foreach ((Vector3 a, Vector3 b) in layout.Conduits)
            {
                using Voxels v = FunctionalFeatureOps.CreateRod(a, b, layout.ConduitRadius);
                env.BoolAdd(v);
            }
            FunctionalFeatureOps.ExportBinaryStl(env, stlPath);
        }

        /// <summary>Creates the declarative <see cref="SolidPartSpec"/> for <c>TwoTierRing</c>.</summary>
        public static SolidPartSpec CreatePartSpec(
            VascularProblemSpec spec,
            TwoTierRingLayout layout,
            SolidPartBuildMode mode = SolidPartBuildMode.DirectPrintable,
            string? nonDesignStlPath = null,
            string? designEnvelopeStlPath = null)
        {
            var features = new List<PartFeatureSpec>();

            // Sealing flange + bolt domes
            features.Add(new RingFlangeFeature("sealing_flange", Vector3.Zero, Vector3.UnitZ, FlangeHeight, FlangeInner, FlangeOuter));
            for (int i = 0; i < layout.BoltAnglesDeg.Count; i++)
            {
                float deg = layout.BoltAnglesDeg[i];
                features.Add(new BoltDomeFeature(
                    $"bolt_dome_{i}",
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, 0f),
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, 12f),
                    7.8f));
            }

            // Elevated outlet nozzles
            foreach (VascularPort port in spec.Outlets.Where(p => MathF.Abs(p.InwardTangent.Z) < 0.95f))
            {
                features.Add(new PortNozzleFeature(
                    $"nozzle_{port.Name}",
                    port.Position,
                    -Vector3.Normalize(port.InwardTangent),
                    NozzleLength,
                    NozzleRadius,
                    RootInsetMm: 6f,
                    RootRadiusDeltaMm: 0.4f,
                    MaxSupportRadialMm: 70.5f,
                    DownSupportMaxRadialMm: 72.2f,
                    TrimEndFace: true));
            }

            // Inlet boss (core + transition cone + web) & sharp post-closing SW 22 hex
            float z = layout.InletZ;
            features.Add(new CylindricalBossFeature("inlet_boss_core", new Vector3(HexFaceX, 0f, z), new Vector3(layout.InletX + 4f, 0f, z), BossRadius));
            features.Add(new CylindricalBossFeature("inlet_boss_cone", new Vector3(layout.InletX + 4f, 0f, z), new Vector3(layout.InletX + 14f, 0f, z), BossRadius, layout.InletRadius + 3f));
            features.Add(new BoxFeature("inlet_boss_web", new Vector3(0.5f * (HexFaceX + -66f), 0f, 0f), Vector3.UnitZ, Vector3.UnitX, z, -66f - HexFaceX, 8.5f, ApplyAfterClosing: false));
            features.Add(new HexBossFeature("inlet_hex_sw22", new Vector3(HexFaceX, 0f, z), Vector3.UnitX, Vector3.UnitZ, HexLength, HexInscribed));
            features.Add(new BoxFeature("inlet_hex_support", new Vector3(HexFaceX + 0.5f * HexLength, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, z - 5f, HexLength, 12.6f, ApplyAfterClosing: true));

            // Subtractive functional cuts: conduits, bolt holes + tool access, optional rib slot, O-ring grooves, planar faces
            for (int i = 0; i < layout.Conduits.Count; i++)
            {
                (Vector3 a, Vector3 b) = layout.Conduits[i];
                features.Add(new ConduitClearanceFeature($"conduit_clearance_{i}", a, b, layout.ConduitRadius + ConduitPlay));
            }
            for (int i = 0; i < layout.BoltAnglesDeg.Count; i++)
            {
                float deg = layout.BoltAnglesDeg[i];
                features.Add(new BoltHoleFeature(
                    $"bolt_hole_{i}",
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, -2f),
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, 20f),
                    BoltHoleRadius,
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, BoltSeatZ),
                    TwoTierRingLayout.Cylindrical(layout.BoltCircleRadius, deg, 75f),
                    ToolRadius));
            }
            if (layout.HasRib)
            {
                Vector3 radial = TwoTierRingLayout.Radial(layout.RibAngleDeg);
                features.Add(new SlotCutFeature(
                    "cover_rib_slot",
                    radial * 60f + Vector3.UnitZ * layout.RibMinZ,
                    Vector3.UnitZ,
                    radial,
                    80f,
                    80f,
                    layout.RibThickness + 2f * layout.RibClearance));
            }
            for (int i = 0; i < GrooveRadii.Length; i++)
                features.Add(new ORingGrooveFeature($"oring_groove_{i}", new Vector3(0f, 0f, -1f), Vector3.UnitZ, 3f, GrooveRadii[i], 1.5f));

            features.Add(new PlanarCutFeature("bottom_bed_cut", Vector3.Zero, -Vector3.UnitZ, 260f));
            features.Add(new PlanarCutFeature("hex_end_cut", new Vector3(HexFaceX, 0f, 0f), -Vector3.UnitX, 120f));

            // Post-fluid G3/8 inlet bore + tapered transition cone
            features.Add(new InletBoreFeature(
                "inlet_g38_bore",
                new Vector3(HexFaceX - 3f, 0f, z),
                new Vector3(layout.InletX - 3f, 0f, z),
                InletBoreRadius,
                new Vector3(layout.InletX - 3.1f, 0f, z),
                new Vector3(layout.InletX + 0.5f, 0f, z),
                layout.InletRadius));

            var conduits = layout.Conduits
                .Select(c => new ConduitObstacle(c.Item1, c.Item2, layout.ConduitRadius))
                .ToArray();

            var supports = new SupportGenerationOptions(
                Enabled: mode == SolidPartBuildMode.DirectPrintable,
                PillarRadiusMm: PillarRadius,
                PillarPitchMm: PillarPitch,
                ConduitBridgeClearanceMm: ConduitPlay,
                DetectFloatingStarts: mode == SolidPartBuildMode.DirectPrintable,
                MaxFloatingStartPasses: 6,
                Conduits: conduits,
                FootLeanInTarget: top =>
                {
                    float r = new Vector2(top.X, top.Y).Length();
                    float target = Math.Clamp(r, FlangeInner + 3f, FlangeOuter - 2.5f);
                    if (MathF.Abs(target - r) > 0.05f && top.X > -70f)
                        return new Vector3(top.X, top.Y, 0f) * (target / MathF.Max(r, 1e-3f)) + Vector3.UnitZ * (top.Z - MathF.Abs(target - r) * 1.1f);
                    return null;
                },
                FootBaseZ: 3f,
                FootFlareRadiusMm: 3.4f,
                FloatingStarts: new FloatingStartOptions(
                    PrintBedZ: 0f,
                    MinHeightAboveBedMm: 0.8f,
                    ClusterRadiusMm: 2.0f,
                    ExcludePredicate: p => p.Z < 3f && MathF.Abs(new Vector2(p.X, p.Y).Length() - 51.5f) < 12f));

            return VascularPartPreset.CreateDefault(mode, features, supports, nonDesignStlPath, designEnvelopeStlPath) with
            {
                ClosingRadiusMm = mode == SolidPartBuildMode.DirectPrintable ? ClosingMm : 0f,
                SmoothMm = mode == SolidPartBuildMode.DirectPrintable ? SmoothMm : 0f,
                FluidPortOverhangMm = PortOverhang,
                ShellPortOverhangMm = 0.5f
            };
        }
    }
}
