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
    /// Generic PicoGK solid-feature operations (flanges, bosses, nozzles, bolt holes, grooves, planar trims,
    /// conduit clearances, slots, inlet bores, STL export) and automatic <see cref="BoundaryZoneSpec"/> emission.
    /// </summary>
    public static class FunctionalFeatureOps
    {
        public static Voxels CreateRod(Vector3 a, Vector3 b, float r0, float r1 = -1f, bool roundCap = false)
        {
            var lattice = new Lattice();
            lattice.AddBeam(a, b, r0, r1 > 0f ? r1 : r0, roundCap);
            return new Voxels(lattice);
        }

        public static void AddBox(Voxels target, Vector3 baseCenter, Vector3 up, Vector3 side, float height, float width, float depth)
        {
            var box = new BaseBox(new LocalFrame(baseCenter, up, side), height, width, depth);
            using Voxels v = box.voxConstruct();
            target.BoolAdd(v);
        }

        public static void AddRingFlange(Voxels target, RingFlangeFeature f)
        {
            var flange = new BasePipe(new LocalFrame(f.Origin, f.Axis), f.HeightMm, f.InnerRadiusMm, f.OuterRadiusMm);
            flange.SetPolarSteps((uint)Math.Max(16, f.PolarSteps));
            using Voxels v = flange.voxConstruct();
            target.BoolAdd(v);
        }

        public static void AddHexBoss(Voxels target, HexBossFeature f)
        {
            var hex = new BaseCylinder(new LocalFrame(f.Origin, f.Axis, f.SecondaryAxis), f.LengthMm, f.InscribedRadiusMm);
            hex.SetPolarSteps((uint)Math.Max(36, f.PolarSteps));
            hex.SetLengthSteps((uint)Math.Max(2, f.LengthSteps));
            hex.SetRadius(new SurfaceModulation((phi, _) =>
            {
                const float Sector = MathF.PI / 3f;
                float w = (((phi + 0.5f * Sector) % Sector) + Sector) % Sector - 0.5f * Sector;
                return f.InscribedRadiusMm / MathF.Cos(w);
            }));
            using Voxels v = hex.voxConstruct();
            target.BoolAdd(v);
        }

        public static void AddPortNozzle(Voxels target, PortNozzleFeature f)
        {
            Vector3 outward = Vector3.Normalize(f.OutwardDirection);
            using Voxels v = CreateRod(
                f.Position - outward * f.RootInsetMm,
                f.Position + outward * f.LengthMm,
                f.OuterRadiusMm + f.RootRadiusDeltaMm,
                f.OuterRadiusMm);
            target.BoolAdd(v);
        }

        public static void CutBoltWithToolAccess(Voxels target, BoltHoleFeature f)
        {
            using Voxels hole = CreateRod(f.Start, f.End, f.HoleRadiusMm);
            target.BoolSubtract(hole);
            if (f.ToolAccessStart.HasValue && f.ToolAccessEnd.HasValue && f.ToolAccessRadiusMm > 0f)
            {
                using Voxels tool = CreateRod(f.ToolAccessStart.Value, f.ToolAccessEnd.Value, f.ToolAccessRadiusMm);
                target.BoolSubtract(tool);
            }
        }

        public static void CutORingGroove(Voxels target, ORingGrooveFeature f)
        {
            var groove = new BasePipe(
                new LocalFrame(f.Origin, f.Axis),
                f.DepthMm,
                MathF.Max(0.1f, f.CenterRadiusMm - f.HalfWidthMm),
                f.CenterRadiusMm + f.HalfWidthMm);
            groove.SetPolarSteps((uint)Math.Max(36, f.PolarSteps));
            using Voxels gv = groove.voxConstruct();
            target.BoolSubtract(gv);
        }

        public static void CutHalfSpace(Voxels target, Vector3 point, Vector3 outward, float width, float depth = 24f)
        {
            var box = new BaseBox(new LocalFrame(point, outward), depth, width, width);
            using Voxels v = box.voxConstruct();
            target.BoolSubtract(v);
        }

        public static void CutConduitClearance(Voxels target, ConduitClearanceFeature f)
        {
            using Voxels c = CreateRod(f.Start, f.End, f.RadiusMm);
            target.BoolSubtract(c);
        }

        public static void CutSlot(Voxels target, SlotCutFeature f)
        {
            var slot = new BaseBox(new LocalFrame(f.BaseCenter, f.UpAxis, f.SideAxis), f.HeightMm, f.WidthMm, f.DepthMm);
            using Voxels sv = slot.voxConstruct();
            target.BoolSubtract(sv);
        }

        public static void CutInletBore(Voxels target, InletBoreFeature f)
        {
            using Voxels bore = CreateRod(f.BoreStart, f.BoreEnd, f.BoreRadiusMm);
            target.BoolSubtract(bore);
            if (f.ConeStart.HasValue && f.ConeEnd.HasValue && f.ConeEndRadiusMm > 0f)
            {
                using Voxels cone = CreateRod(f.ConeStart.Value, f.ConeEnd.Value, f.BoreRadiusMm, f.ConeEndRadiusMm);
                target.BoolSubtract(cone);
            }
        }

        public static void ApplyPreClosingAdditiveFeatures(Voxels target, IReadOnlyList<PartFeatureSpec> features)
        {
            foreach (PartFeatureSpec feature in features)
            {
                switch (feature)
                {
                    case RingFlangeFeature flange:
                        AddRingFlange(target, flange);
                        break;
                    case BoltDomeFeature dome:
                        using (Voxels d = CreateRod(dome.Start, dome.End, dome.RadiusMm))
                            target.BoolAdd(d);
                        break;
                    case PortNozzleFeature nozzle:
                        AddPortNozzle(target, nozzle);
                        break;
                    case CylindricalBossFeature boss when !boss.ApplyAfterClosing:
                        using (Voxels b = CreateRod(boss.Start, boss.End, boss.StartRadiusMm, boss.EndRadiusMm, boss.RoundCap))
                            target.BoolAdd(b);
                        break;
                    case BoxFeature box when !box.ApplyAfterClosing:
                        AddBox(target, box.BaseCenter, box.UpAxis, box.SideAxis, box.HeightMm, box.WidthMm, box.DepthMm);
                        break;
                }
            }
        }

        public static void ApplyPostClosingAdditiveFeatures(Voxels target, IReadOnlyList<PartFeatureSpec> features)
        {
            foreach (PartFeatureSpec feature in features)
            {
                switch (feature)
                {
                    case HexBossFeature hex:
                        AddHexBoss(target, hex);
                        break;
                    case CylindricalBossFeature boss when boss.ApplyAfterClosing:
                        using (Voxels b = CreateRod(boss.Start, boss.End, boss.StartRadiusMm, boss.EndRadiusMm, boss.RoundCap))
                            target.BoolAdd(b);
                        break;
                    case BoxFeature box when box.ApplyAfterClosing:
                        AddBox(target, box.BaseCenter, box.UpAxis, box.SideAxis, box.HeightMm, box.WidthMm, box.DepthMm);
                        break;
                }
            }
        }

        public static void ApplySubtractiveFeatures(Voxels target, IReadOnlyList<PartFeatureSpec> features)
        {
            foreach (PartFeatureSpec feature in features)
            {
                switch (feature)
                {
                    case ConduitClearanceFeature conduit:
                        CutConduitClearance(target, conduit);
                        break;
                    case BoltHoleFeature bolt:
                        CutBoltWithToolAccess(target, bolt);
                        break;
                    case SlotCutFeature slot:
                        CutSlot(target, slot);
                        break;
                    case ORingGrooveFeature groove:
                        CutORingGroove(target, groove);
                        break;
                    case PlanarCutFeature cut:
                        CutHalfSpace(target, cut.Point, cut.OutwardNormal, cut.WidthMm, cut.DepthMm);
                        break;
                    case PortNozzleFeature nozzle when nozzle.TrimEndFace:
                        Vector3 outward = Vector3.Normalize(nozzle.OutwardDirection);
                        CutHalfSpace(target, nozzle.Position + outward * nozzle.LengthMm, outward, 2f * (nozzle.OuterRadiusMm + 1.8f), 5f);
                        break;
                }
            }
        }

        public static void ApplyPostFluidSubtractiveFeatures(Voxels target, IReadOnlyList<PartFeatureSpec> features)
        {
            foreach (PartFeatureSpec feature in features)
            {
                if (feature is InletBoreFeature bore)
                    CutInletBore(target, bore);
            }
        }

        /// <summary>
        /// Collects solver-agnostic <see cref="BoundaryZoneSpec"/> descriptors from functional features and vascular ports.
        /// </summary>
        public static List<BoundaryZoneSpec> CollectBoundaryZones(
            IReadOnlyList<PartFeatureSpec> features,
            VascularProblemSpec? problem = null,
            string? nonDesignStlPath = null)
        {
            var zones = new List<BoundaryZoneSpec>();

            foreach (PartFeatureSpec feature in features)
            {
                switch (feature)
                {
                    case BoltHoleFeature bolt:
                        Vector3 diff = bolt.End - bolt.Start;
                        float len = diff.Length();
                        Vector3 axis = len > 1e-6f ? diff / len : Vector3.UnitZ;
                        zones.Add(new BoundaryZoneSpec(
                            Name: bolt.Name,
                            Role: BoundaryZoneRole.Mount,
                            Shape: BoundaryZoneShape.Cylinder,
                            Origin: bolt.Start,
                            Axis: axis,
                            RadiusMm: bolt.HoleRadiusMm,
                            LengthMm: len));
                        break;

                    case RingFlangeFeature flange:
                        zones.Add(new BoundaryZoneSpec(
                            Name: flange.Name,
                            Role: BoundaryZoneRole.CompressionSupport,
                            Shape: BoundaryZoneShape.Ring,
                            Origin: flange.Origin,
                            Axis: flange.Axis,
                            RadiusMm: flange.OuterRadiusMm,
                            InnerRadiusMm: flange.InnerRadiusMm,
                            LengthMm: flange.HeightMm));
                        break;

                    case PortNozzleFeature nozzle:
                        zones.Add(new BoundaryZoneSpec(
                            Name: nozzle.Name,
                            Role: BoundaryZoneRole.NonDesign,
                            Shape: BoundaryZoneShape.Cylinder,
                            Origin: nozzle.Position,
                            Axis: Vector3.Normalize(nozzle.OutwardDirection),
                            RadiusMm: nozzle.OuterRadiusMm,
                            LengthMm: nozzle.LengthMm));
                        break;

                    case HexBossFeature hex:
                        zones.Add(new BoundaryZoneSpec(
                            Name: hex.Name,
                            Role: BoundaryZoneRole.NonDesign,
                            Shape: BoundaryZoneShape.Cylinder,
                            Origin: hex.Origin,
                            Axis: hex.Axis,
                            SecondaryAxis: hex.SecondaryAxis,
                            RadiusMm: hex.InscribedRadiusMm,
                            LengthMm: hex.LengthMm));
                        break;
                }
            }

            if (problem != null)
            {
                foreach (VascularPort inlet in problem.Inlets)
                {
                    zones.Add(new BoundaryZoneSpec(
                        Name: $"fluid_inlet_{inlet.Name}",
                        Role: BoundaryZoneRole.FluidWall,
                        Shape: BoundaryZoneShape.Cylinder,
                        Origin: inlet.Position,
                        Axis: Vector3.Normalize(inlet.InwardTangent),
                        RadiusMm: inlet.RadiusMm,
                        LengthMm: 2f * inlet.RadiusMm));
                }

                foreach (VascularPort outlet in problem.Outlets)
                {
                    zones.Add(new BoundaryZoneSpec(
                        Name: $"fluid_outlet_{outlet.Name}",
                        Role: BoundaryZoneRole.FluidWall,
                        Shape: BoundaryZoneShape.Cylinder,
                        Origin: outlet.Position,
                        Axis: Vector3.Normalize(outlet.InwardTangent),
                        RadiusMm: outlet.RadiusMm,
                        LengthMm: 2f * outlet.RadiusMm));
                }

                zones.Add(new BoundaryZoneSpec(
                    Name: "vascular_fluid_shell_nondesign",
                    Role: BoundaryZoneRole.NonDesign,
                    Shape: BoundaryZoneShape.PatchStl,
                    PatchStlPath: nonDesignStlPath));
            }

            return zones;
        }

        public static float ExportBinaryStl(Voxels vox, string stlPath)
        {
            using Mesh mesh = new(vox);
            List<StlTriangle> tris = StlComponentFilter.RemoveDust(
                PicoGkMeshMetrics.ToTriangles(mesh)
                    .Where(t => t.A != t.B && t.B != t.C && t.C != t.A
                        && Vector3.Cross(t.B - t.A, t.C - t.A).LengthSquared() > 1e-10f)
                    .ToList(),
                StlComponentFilter.DefaultMinComponentVolumeMm3,
                out _);
            if (tris.Count == 0)
                return 0f;
            StlWriter.WriteBinary(stlPath, tris);
            return MeshMetrics.Measure(tris).Volume;
        }
    }
}
