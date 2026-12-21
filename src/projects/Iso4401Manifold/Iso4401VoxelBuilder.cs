using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using Leap71.ShapeKernel;
using PicoGK;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// PicoGK construction of the Iso4401Manifold geometry from <see cref="Iso4401Layout"/>: fluid voxels (tapered
    /// beams along every centreline plus the rounded 45° crest), non-design solid (pressure shells, valve plate, port
    /// bosses, mount collars), design envelope, boundary zones and the multi-patch CFD export.
    /// Must run inside the active PicoGK <c>Library.Go</c> scope.
    /// </summary>
    public static class Iso4401VoxelBuilder
    {
        // ---------------------------------------------------------------------------------------------
        // Fluid
        // ---------------------------------------------------------------------------------------------

        /// <summary>Fluid voxels of the given networks (union).</summary>
        public static Voxels BuildFluid(IEnumerable<ChannelNetwork> networks)
        {
            var lattice = new Lattice();
            foreach (ChannelNetwork net in networks)
            {
                foreach (List<ChannelSample> piece in net.Pieces)
                {
                    for (int i = 0; i < piece.Count; i++)
                    {
                        ChannelSample s = piece[i];
                        if (i + 1 < piece.Count)
                            lattice.AddBeam(s.Center, piece[i + 1].Center, s.RadiusMm, piece[i + 1].RadiusMm, true);

                        // Rounded 45° crest (teardrop): hull of the channel circle and a small crest circle above it.
                        float h = Iso4401Layout.CrestHeight(s);
                        if (h <= 0.05f) continue;
                        float rc = Iso4401Layout.CrestRatio * s.RadiusMm;
                        Vector3 top = s.Center + new Vector3(0f, 0f, h);
                        lattice.AddBeam(s.Center, top, s.RadiusMm, rc, true);
                        if (i + 1 < piece.Count)
                        {
                            float h1 = Iso4401Layout.CrestHeight(piece[i + 1]);
                            if (h1 > 0.05f)
                            {
                                lattice.AddBeam(top, piece[i + 1].Center + new Vector3(0f, 0f, h1),
                                    rc, Iso4401Layout.CrestRatio * piece[i + 1].RadiusMm, true);
                            }
                        }
                    }
                }
            }

            return new Voxels(lattice);
        }

        // ---------------------------------------------------------------------------------------------
        // Solid parts
        // ---------------------------------------------------------------------------------------------

        /// <summary>The full build space box X ∈ [0,130], Y ∈ [0,82], Z ∈ [0,68].</summary>
        public static Voxels BuildSpace()
            => Box(new Vector3(0f, 0f, 0f), new Vector3(Iso4401Layout.BoxX, Iso4401Layout.BoxY, Iso4401Layout.BoxZ));

        /// <summary>All hard keep-outs (F1..F4, G, M8 holes, bolt head / tool access columns) as voxels.</summary>
        public static Voxels BuildKeepOuts()
        {
            var lattice = new Lattice();
            foreach (KeepOut k in Iso4401Layout.KeepOuts())
            {
                float z0 = k.ZMin <= 0.01f ? -1f : k.ZMin;
                float z1 = k.ZMax >= Iso4401Layout.BoxZ - 0.01f ? Iso4401Layout.BoxZ + 1f : k.ZMax;
                lattice.AddBeam(new Vector3(k.Xy.X, k.Xy.Y, z0), new Vector3(k.Xy.X, k.Xy.Y, z1), k.RadiusMm, k.RadiusMm, false);
            }

            return new Voxels(lattice);
        }

        /// <summary>
        /// Non-design solid: WallThicknessMm pressure shell around every channel, the 10 mm ISO 4401 valve plate, the
        /// G3/8 and G1/4 port bosses and the M8 mount collars, minus fluid and keep-outs, clipped to the build space.
        /// </summary>
        public static Voxels BuildNonDesign(Voxels fluid, float wallThicknessMm)
        {
            var nonDesign = new Voxels(fluid);
            nonDesign.Offset(wallThicknessMm);

            using (Voxels plate = BuildValvePlate()) nonDesign.BoolAdd(plate);
            using (Voxels bosses = BuildPortBosses()) nonDesign.BoolAdd(bosses);
            using (Voxels collars = BuildMountCollars()) nonDesign.BoolAdd(collars);

            nonDesign.BoolSubtract(fluid);
            using (Voxels keepOuts = BuildKeepOuts()) nonDesign.BoolSubtract(keepOuts);
            using (Voxels space = BuildSpace()) nonDesign.BoolIntersect(space);
            return nonDesign;
        }

        /// <summary>Design envelope (= compact drilled block): build space minus fluid minus keep-outs.</summary>
        public static Voxels BuildDesignEnvelope(Voxels fluid)
        {
            Voxels envelope = BuildSpace();
            envelope.BoolSubtract(fluid);
            using (Voxels keepOuts = BuildKeepOuts()) envelope.BoolSubtract(keepOuts);
            return envelope;
        }

        /// <summary>Fluid trimmed exactly at the outer faces (every port lies on a face of the build space).</summary>
        public static Voxels TrimToBuildSpace(Voxels fluid)
        {
            var trimmed = new Voxels(fluid);
            using (Voxels space = BuildSpace()) trimmed.BoolIntersect(space);
            return trimmed;
        }

        private static Voxels BuildValvePlate()
        {
            float r = Iso4401Layout.PlateCornerRadiusMm;
            float x0 = Iso4401Layout.PlateXMin, x1 = Iso4401Layout.PlateXMax;
            float y0 = Iso4401Layout.PlateYMin, y1 = Iso4401Layout.PlateYMax;
            float z0 = Iso4401Layout.PlateBottomZ, z1 = Iso4401Layout.PlateTopZ;
            Voxels plate = Box(new Vector3(x0 + r, y0, z0), new Vector3(x1 - r, y1, z1));
            using (Voxels b = Box(new Vector3(x0, y0 + r, z0), new Vector3(x1, y1 - r, z1))) plate.BoolAdd(b);
            var corners = new Lattice();
            foreach (Vector2 c in new[] { new Vector2(x0 + r, y0 + r), new Vector2(x1 - r, y0 + r), new Vector2(x1 - r, y1 - r), new Vector2(x0 + r, y1 - r) })
                corners.AddBeam(new Vector3(c.X, c.Y, z0), new Vector3(c.X, c.Y, z1), r, r, false);
            using (var v = new Voxels(corners)) plate.BoolAdd(v);
            return plate;
        }

        private static Voxels BuildPortBosses()
        {
            var lattice = new Lattice();
            Vector3 pIn = Iso4401Layout.PortPIn;
            Vector3 tOut = Iso4401Layout.PortTOut;
            lattice.AddBeam(pIn, pIn + new Vector3(Iso4401Layout.BossLengthMm, 0f, 0f), Iso4401Layout.G38BossRadiusMm, Iso4401Layout.G38BossRadiusMm, false);
            lattice.AddBeam(tOut - new Vector3(Iso4401Layout.BossLengthMm, 0f, 0f), tOut, Iso4401Layout.G38BossRadiusMm, Iso4401Layout.G38BossRadiusMm, false);
            for (int s = 0; s < 2; s++)
            {
                foreach (Vector3 p in new[] { Iso4401Layout.ExtAPort(s), Iso4401Layout.ExtBPort(s) })
                    lattice.AddBeam(p, p + new Vector3(0f, Iso4401Layout.BossLengthMm, 0f), Iso4401Layout.G14BossRadiusMm, Iso4401Layout.G14BossRadiusMm, false);
            }

            return new Voxels(lattice);
        }

        private static Voxels BuildMountCollars()
        {
            var lattice = new Lattice();
            foreach (Vector2 m in Iso4401Layout.MountXy)
                lattice.AddBeam(new Vector3(m.X, m.Y, 0f), new Vector3(m.X, m.Y, Iso4401Layout.MountBossHeightMm), Iso4401Layout.MountBossRadiusMm, Iso4401Layout.MountBossRadiusMm, false);
            return new Voxels(lattice);
        }

        /// <summary>Axis-aligned box between <paramref name="min"/> and <paramref name="max"/>.</summary>
        public static Voxels Box(Vector3 min, Vector3 max)
        {
            Vector3 size = max - min;
            Vector3 baseCenter = new(0.5f * (min.X + max.X), 0.5f * (min.Y + max.Y), min.Z);
            var box = new BaseBox(new LocalFrame(baseCenter, Vector3.UnitZ, Vector3.UnitX), size.Z, size.X, size.Y);
            return box.voxConstruct();
        }

        // ---------------------------------------------------------------------------------------------
        // Boundary zones
        // ---------------------------------------------------------------------------------------------

        /// <summary>Structural zones of the prepared solid (see solvers/fem.json and solvers/fem_topopt.json).</summary>
        public static List<BoundaryZoneSpec> StructuralZones(string hpPatchStl, string lpPatchStl)
        {
            var zones = new List<BoundaryZoneSpec>();
            for (int m = 0; m < Iso4401Layout.MountXy.Length; m++)
            {
                Vector2 xy = Iso4401Layout.MountXy[m];
                zones.Add(new BoundaryZoneSpec($"mount_bolt_{m}", BoundaryZoneRole.Mount, BoundaryZoneShape.Cylinder,
                    Origin: new Vector3(xy.X, xy.Y, 0f), Axis: Vector3.UnitZ,
                    RadiusMm: Iso4401Layout.MountHoleRadiusMm + 0.6f, LengthMm: Iso4401Layout.MountBossHeightMm));
            }

            zones.Add(new BoundaryZoneSpec("fluid_wetted_hp", BoundaryZoneRole.Load, BoundaryZoneShape.PatchStl, LengthMm: 0.4f, PatchStlPath: hpPatchStl));
            zones.Add(new BoundaryZoneSpec("fluid_wetted_lp", BoundaryZoneRole.Load, BoundaryZoneShape.PatchStl, LengthMm: 0.4f, PatchStlPath: lpPatchStl));

            for (int s = 0; s < 2; s++)
            {
                // ISO 4401 mounting face of the valve: F1..F4 rectangle plus 4 mm margin, nodes on the top face Z = 68
                Vector2 o = Iso4401Layout.StationOrigin(s);
                zones.Add(new BoundaryZoneSpec($"valve_pad_{s + 1}", BoundaryZoneRole.Load, BoundaryZoneShape.Box,
                    Origin: new Vector3(o.X + 20.25f, o.Y + 15.5f, Iso4401Layout.PlateTopZ),
                    Axis: Vector3.UnitX, SecondaryAxis: Vector3.UnitY,
                    SizeMm: new Vector3(48.5f, 40.5f, 1.0f)));
            }

            // Outer face of the G3/8 P_in boss (line connection load): annulus at X ∈ [0, 1]
            zones.Add(new BoundaryZoneSpec("port_p_in", BoundaryZoneRole.Load, BoundaryZoneShape.Cylinder,
                Origin: Iso4401Layout.PortPIn, Axis: Vector3.UnitX,
                RadiusMm: Iso4401Layout.G38BossRadiusMm, InnerRadiusMm: Iso4401Layout.MainRadiusMm + 0.5f, LengthMm: 1.0f));
            return zones;
        }

        /// <summary>Keep-out and mount zones shown on the inspection sheet of the CFD geometry.</summary>
        public static List<BoundaryZoneSpec> InspectionZones()
        {
            var zones = new List<BoundaryZoneSpec>();
            foreach (KeepOut k in Iso4401Layout.KeepOuts())
            {
                bool mount = k.Name.StartsWith("mount_hole_", StringComparison.Ordinal);
                if (k.Name.StartsWith("mount_access_", StringComparison.Ordinal)) continue;
                zones.Add(new BoundaryZoneSpec(
                    mount ? k.Name.Replace("mount_hole_", "mount_bolt_", StringComparison.Ordinal) : $"keepout_{k.Name}",
                    mount ? BoundaryZoneRole.Mount : BoundaryZoneRole.NonDesign,
                    BoundaryZoneShape.Cylinder,
                    Origin: new Vector3(k.Xy.X, k.Xy.Y, k.ZMin), Axis: Vector3.UnitZ,
                    RadiusMm: k.RadiusMm, LengthMm: k.ZMax - k.ZMin));
            }

            return zones;
        }

        // ---------------------------------------------------------------------------------------------
        // CFD export
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// Exports a CFD fluid domain like <see cref="MultiPatchFluidExporter.Export"/>, but merges several port caps into
        /// one patch (<paramref name="patchMerge"/>: port name → patch name), e.g. T1 and T2 → <c>inlet</c>: the OpenFOAM
        /// case generator supports exactly one inlet patch.
        /// </summary>
        public static InternalFlowExportResult ExportMerged(
            Voxels fluid,
            IReadOnlyList<FlowPort> ports,
            IReadOnlyDictionary<string, string> patchMerge,
            Vector3 seed,
            string outputDirectory,
            string baseName)
        {
            Directory.CreateDirectory(outputDirectory);
            using Voxels trimmed = MultiPatchFluidExporter.TrimWithPortPlanes(fluid, ports);
            List<StlTriangle> triangles = MultiPatchFluidExporter.ExtractMesh(trimmed);
            if (triangles.Count == 0)
                throw new InvalidOperationException("Fluid voxel volume produced an empty surface mesh.");

            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(triangles);
            if (open != 0 || nonManifold != 0)
                throw new InvalidOperationException($"Fluid mesh is not watertight: openEdges={open}, nonManifoldEdges={nonManifold}.");
            if (!MultiPatchMeshPartitioner.IsPointInsideClosedMesh(triangles, seed))
                throw new InvalidOperationException($"FluidSeedPoint ({seed.X:G6}, {seed.Y:G6}, {seed.Z:G6}) is not strictly inside the fluid mesh.");

            PartitionResult partition = MultiPatchMeshPartitioner.PartitionClosedMesh(triangles, ports.Select(p => p.ToPlaneSpec()).ToList());

            var merged = new Dictionary<string, List<StlTriangle>>(StringComparer.OrdinalIgnoreCase);
            var areas = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in partition.Patches)
            {
                string target = patchMerge.TryGetValue(kvp.Key, out string? t) ? t : kvp.Key;
                if (!merged.TryGetValue(target, out List<StlTriangle>? list)) merged[target] = list = new List<StlTriangle>();
                list.AddRange(kvp.Value);
                areas[target] = (areas.TryGetValue(target, out float a) ? a : 0f) + partition.PatchAreas[kvp.Key];
            }

            string combinedPath = Path.Combine(outputDirectory, $"{baseName}.stl");
            string multiSolidPath = Path.Combine(outputDirectory, $"{baseName}_multisolid.stl");
            StlWriter.WriteBinary(combinedPath, triangles);

            var patchPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var triCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var readOnly = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in merged)
            {
                string path = Path.Combine(outputDirectory, $"{baseName}_{kvp.Key}.stl");
                StlWriter.WriteBinary(path, kvp.Value);
                patchPaths[kvp.Key] = path;
                triCounts[kvp.Key] = kvp.Value.Count;
                readOnly[kvp.Key] = kvp.Value;
            }

            StlWriter.WriteAsciiMultiSolid(multiSolidPath, readOnly);

            var nominal = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (FlowPort p in ports)
            {
                string target = patchMerge.TryGetValue(p.Name, out string? t) ? t : p.Name;
                nominal[target] = (nominal.TryGetValue(target, out float a) ? a : 0f) + MathF.PI * p.RadiusMm * p.RadiusMm;
            }

            return new InternalFlowExportResult(combinedPath, multiSolidPath, patchPaths, areas, triCounts, seed, MeshMetrics.Measure(triangles))
            {
                PortNominalAreas = nominal
            };
        }

        /// <summary>
        /// Exports voxels as a closed binary STL: only collapsed triangles (A == B) are stripped, which keeps the closed
        /// topology (removing merely thin triangles would open edges), then components below 1 mm³ (voxel dust) are
        /// dropped as a whole. Returns the enclosed volume in mm³ and reports open / non-manifold edges.
        /// </summary>
        public static float ExportStl(Voxels voxels, string path)
        {
            List<StlTriangle> triangles = MultiPatchFluidExporter.ExtractMesh(voxels);
            triangles = StlComponentFilter.RemoveDust(triangles, StlComponentFilter.DefaultMinComponentVolumeMm3, out _);
            if (triangles.Count == 0)
                return 0f;

            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(triangles);
            if (open != 0 || nonManifold != 0)
                Console.WriteLine($"[WARNING] Iso4401Manifold: '{Path.GetFileName(path)}' has {open} open / {nonManifold} non-manifold edges.");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            StlWriter.WriteBinary(path, triangles);
            return MeshMetrics.Measure(triangles).Volume;
        }
    }
}
