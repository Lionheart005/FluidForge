using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.Vascular;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Generates self-supporting 45-degree pointed arches, slender pillars, obstacle-bridging arches,
    /// port nozzle supports, and 45-degree conduit roofs parameterized via <see cref="SupportGenerationOptions"/>.
    /// </summary>
    public static class SelfSupportingStructureGenerator
    {
        /// <summary>45-degree spandrels from every flat channel section to pillars at a regular pitch (pointed arches).</summary>
        public static void AddChannelArches(
            Lattice target,
            VascularTopologyGraph graph,
            VascularProblemSpec spec,
            SupportGenerationOptions options)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(options);

            float pitch = MathF.Max(2f, options.PillarPitchMm);
            float baseZ = options.FootBaseZ;

            foreach (VascularGraphEdge e in graph.Edges)
            {
                int n = e.Points.Count;
                if (n < 2) continue;

                var cum = new float[n];
                for (int k = 1; k < n; k++)
                    cum[k] = cum[k - 1] + Vector3.Distance(e.Points[k], e.Points[k - 1]);

                int arches = Math.Max(1, (int)MathF.Round(cum[^1] / pitch));
                float step = cum[^1] / arches;

                for (int j = 0; j < arches; j++)
                {
                    int kc = Array.FindIndex(cum, c => c >= (j + 0.5f) * step);
                    Vector3 center = e.Points[kc < 0 ? n - 1 : kc];
                    float low = float.PositiveInfinity;

                    for (int k = 1; k < n; k++)
                    {
                        if (cum[k] < j * step - 0.6f || cum[k] > (j + 1) * step + 0.6f) continue;
                        Vector3 t = e.Points[k] - e.Points[k - 1];
                        if (t.LengthSquared() < 1e-8f || MathF.Abs(Vector3.Normalize(t).Z) > 0.75f) continue;

                        Vector3 q = e.Points[k];
                        float rFluid = e.RadiiMm.Count == n ? e.RadiiMm[k] : e.StartRadiusMm;
                        float r = rFluid + spec.EvaluateWallThickness(rFluid);
                        float dh = new Vector2(q.X - center.X, q.Y - center.Y).Length();
                        var foot = new Vector3(center.X, center.Y, MathF.Max(baseZ, q.Z - dh * 1.05f - r * 0.3f));
                        low = MathF.Min(low, foot.Z);
                        target.AddBeam(q - Vector3.UnitZ * (r * 0.3f), foot, 0.66f * r, MathF.Min(0.66f * r, 2.2f), true);
                    }

                    if (float.IsFinite(low))
                        AddObstacleBridgingPillar(target, new Vector3(center.X, center.Y, low), options);
                }
            }
        }

        /// <summary>Vertical pillar from <paramref name="top"/> to the base; splits into a pointed arch above a crossing conduit.</summary>
        public static void AddObstacleBridgingPillar(Lattice target, Vector3 top, SupportGenerationOptions options)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(options);

            if (options.Conduits != null)
            {
                float rPillar = options.PillarRadiusMm;
                float clearance = options.ConduitBridgeClearanceMm;

                foreach (ConduitObstacle conduit in options.Conduits)
                {
                    Vector3 delta = conduit.End - conduit.Start;
                    if (delta.LengthSquared() < 1e-8f) continue;
                    Vector3 ax = Vector3.Normalize(delta);
                    float hl = new Vector2(ax.X, ax.Y).Length();
                    if (hl < 1e-5f) continue;

                    var h = new Vector2(ax.X / hl, ax.Y / hl);
                    var rel = new Vector2(top.X - conduit.Start.X, top.Y - conduit.Start.Y);
                    float along = Vector2.Dot(rel, h);
                    float side = Vector2.Dot(rel, new Vector2(-h.Y, h.X));
                    float zc = conduit.Start.Z + along * ax.Z / hl;
                    float w = conduit.RadiusMm + clearance + rPillar + 0.4f;
                    if (MathF.Abs(side) > w || top.Z < zc) continue;

                    var n = new Vector3(-h.Y, h.X, 0f);
                    var axis = new Vector3(conduit.Start.X + h.X * along, conduit.Start.Y + h.Y * along, zc);
                    var apex = new Vector3(axis.X, axis.Y, zc + w * 1.45f);
                    target.AddBeam(top, apex, rPillar, rPillar + 0.4f, true);
                    foreach (float s in new[] { -1f, 1f })
                    {
                        Vector3 knee = axis + n * (s * w) + Vector3.UnitZ * (w * 0.4f);
                        target.AddBeam(apex, knee, rPillar + 0.4f, rPillar, true);
                        AddStraightPillar(target, knee, options);
                    }
                    return;
                }
            }

            AddStraightPillar(target, top, options);
        }

        /// <summary>Straight pillar down to <see cref="SupportGenerationOptions.FootBaseZ"/> with optional lean-in foot target and flared base.</summary>
        public static void AddStraightPillar(Lattice target, Vector3 top, SupportGenerationOptions options)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(options);

            float rPillar = options.PillarRadiusMm;
            float baseZ = options.FootBaseZ;
            float flareR = options.FootFlareRadiusMm;

            if (options.FootLeanInTarget != null)
            {
                Vector3? lean = options.FootLeanInTarget(top);
                if (lean.HasValue)
                {
                    target.AddBeam(top, lean.Value, rPillar, rPillar, true);
                    top = lean.Value;
                }
            }

            float kneeZ = baseZ + 6f;
            float flareTopZ = baseZ + 7f;
            if (top.Z > kneeZ)
                target.AddBeam(top, new Vector3(top.X, top.Y, kneeZ), rPillar, rPillar, true);

            target.AddBeam(
                new Vector3(top.X, top.Y, MathF.Min(MathF.Max(top.Z, baseZ + 0.1f), flareTopZ)),
                new Vector3(top.X, top.Y, baseZ),
                rPillar,
                flareR,
                true);
        }

        /// <summary>Adds 45-degree gussets and pillars under elevated port nozzles.</summary>
        public static void AddPortNozzleSupports(
            Lattice target,
            IEnumerable<PortNozzleFeature> nozzles,
            SupportGenerationOptions options)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(nozzles);
            ArgumentNullException.ThrowIfNull(options);

            float rPillar = options.PillarRadiusMm;

            foreach (PortNozzleFeature nozzle in nozzles)
            {
                Vector3 pos = nozzle.Position;
                Vector3 outward = Vector3.Normalize(nozzle.OutwardDirection);
                Vector2 xy = new(pos.X, pos.Y);
                float xyLen = xy.Length();
                Vector3 radial = xyLen > 1e-5f
                    ? new Vector3(xy.X / xyLen, xy.Y / xyLen, 0f)
                    : Vector3.Normalize(new Vector3(outward.X, outward.Y, 0f));

                if (MathF.Abs(outward.Z) < 0.2f)
                {
                    Vector3 tip = pos + outward * (nozzle.LengthMm - nozzle.OuterRadiusMm * 0.75f) - Vector3.UnitZ * 1.2f;
                    float tipR = new Vector2(tip.X, tip.Y).Length();
                    float maxR = float.IsFinite(nozzle.MaxSupportRadialMm) ? nozzle.MaxSupportRadialMm : tipR;
                    float back = MathF.Max(0f, tipR - maxR);
                    Vector3 foot = tip - radial * back - Vector3.UnitZ * (back * 1.1f);
                    target.AddBeam(tip, foot, 3.8f, 2.8f, true);
                    AddObstacleBridgingPillar(target, foot, options);
                }
                else if (outward.Z < 0f)
                {
                    Vector3 rim = pos + outward * (nozzle.LengthMm - 0.5f) - Vector3.Normalize(radial + Vector3.UnitZ) * (nozzle.OuterRadiusMm - 0.8f);
                    float maxDownR = float.IsFinite(nozzle.DownSupportMaxRadialMm)
                        ? nozzle.DownSupportMaxRadialMm
                        : float.PositiveInfinity;
                    float rimRadial = Vector3.Dot(rim, radial);
                    rim = radial * MathF.Min(maxDownR, rimRadial) + new Vector3(0f, 0f, rim.Z + 1f);
                    target.AddBeam(rim, rim - Vector3.UnitZ * 6f, 3.6f, rPillar, true);
                    AddObstacleBridgingPillar(target, rim - Vector3.UnitZ * 4f, options);
                }
                else
                {
                    Vector3 root = pos - outward * 5f;
                    float maxR = float.IsFinite(nozzle.MaxSupportRadialMm)
                        ? nozzle.MaxSupportRadialMm
                        : float.PositiveInfinity;
                    float rootRadial = Vector3.Dot(root, radial);
                    root = radial * MathF.Min(maxR, rootRadial) + new Vector3(0f, 0f, root.Z - 2f);
                    target.AddBeam(pos - outward * 2f, root - Vector3.UnitZ * 5f, 3.4f, 2.8f, true);
                    AddObstacleBridgingPillar(target, root - Vector3.UnitZ * 3f, options);
                }
            }
        }

        /// <summary>Voxelizes <paramref name="supports"/>, carves 45-degree self-supporting roofs over crossing conduits, and merges into <paramref name="solid"/>.</summary>
        public static void MergeSupportsWithConduitRoofs(Voxels solid, Lattice supports, SupportGenerationOptions options)
        {
            ArgumentNullException.ThrowIfNull(solid);
            ArgumentNullException.ThrowIfNull(supports);
            ArgumentNullException.ThrowIfNull(options);

            using Voxels v = new(supports);
            if (options.Conduits != null)
            {
                float clearance = options.ConduitBridgeClearanceMm;
                foreach (ConduitObstacle conduit in options.Conduits)
                {
                    float hole = conduit.RadiusMm + clearance;
                    for (float h = 0f; h < hole * 1.414f - 0.8f; h += 1f)
                    {
                        using Voxels cut = FunctionalFeatureOps.CreateRod(
                            conduit.Start + Vector3.UnitZ * h,
                            conduit.End + Vector3.UnitZ * h,
                            hole - h / 1.414f);
                        v.BoolSubtract(cut);
                    }
                }
            }
            solid.BoolAdd(v);
        }
    }
}
