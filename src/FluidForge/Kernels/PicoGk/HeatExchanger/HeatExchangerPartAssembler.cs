using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.SolidPart;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>
    /// Assembles a <see cref="HeatExchangerGeometry"/> into a CFD/CHT-ready, manufacturability-gated part:
    /// <list type="number">
    /// <item><b>Pre-solve gates</b> (before anything is written): analytic + voxel-morphological min wall / min channel gap,
    /// dual-fluid leak gate (<c>dilate(hot, MinWall)</c> ∩ <c>cold</c> must be empty), <see cref="FloatingStartDetector"/> and overhang
    /// statistics. A violation throws <see cref="HeatExchangerGateException"/> carrying the full report.</item>
    /// <item><b>Multi-patch export</b>: watertight <c>{base}.solid.stl</c> + <c>{base}.fluid.stl</c> (dual: <c>{base}.fluid_hot.stl</c> /
    /// <c>{base}.fluid_cold.stl</c>), named patch STLs (<c>inlet</c>, <c>outlet</c>, <c>heated_walls</c>, <c>adiabatic_walls</c>) and the
    /// OpenFOAM stage-geometry sidecars <c>&lt;fluidStem&gt;.patches.json</c> / <c>&lt;fluidStem&gt;.seed.json</c> (ISO4401 bug #1 format).</item>
    /// <item><see cref="BoundaryZoneSpec"/> emission and an optional <c>zones_manifest.json</c> for <c>render_inspection_sheet.py</c>.</item>
    /// </list>
    /// Must run inside an active PicoGK <c>Library.Go</c> scope.
    /// </summary>
    public static class HeatExchangerPartAssembler
    {
        public const string InletPatch = "inlet";
        public const string OutletPatch = "outlet";
        public const string HeatedWallsPatch = "heated_walls";
        public const string AdiabaticWallsPatch = "adiabatic_walls";
        public const string ZonesManifestFileName = "zones_manifest.json";

        // ------------------------------------------------------------------------------------------------
        // Pre-solve gate (analytic part, pure)
        // ------------------------------------------------------------------------------------------------
        /// <summary>Analytic min-wall / min-gap gate on nominal parameter metrics. Needs no PicoGK.</summary>
        public static HeatExchangerGateReport PreSolveGate(HeatExchangerPrintabilitySpec printability, FinNominalMetrics nominal)
        {
            ArgumentNullException.ThrowIfNull(printability);
            ArgumentNullException.ThrowIfNull(nominal);
            ValidatePrintability(printability);

            var violations = new List<string>();
            var warnings = new List<string>();
            const float tol = 1e-4f;

            if (nominal.MinWallMm < printability.MinWallThicknessMm - tol)
                violations.Add($"Minimum wall thickness {nominal.MinWallMm:0.###} mm is below the limit {printability.MinWallThicknessMm:0.###} mm ({nominal.Description}).");
            if (nominal.MinGapMm < printability.MinChannelGapMm - tol)
                violations.Add($"Minimum channel gap {nominal.MinGapMm:0.###} mm is below the limit {printability.MinChannelGapMm:0.###} mm ({nominal.Description}).");

            if (printability.MinWallThicknessMm < 2f * printability.VoxelSizeMm)
                warnings.Add($"MinWallThicknessMm ({printability.MinWallThicknessMm:0.###}) < 2 voxels ({2f * printability.VoxelSizeMm:0.###} mm): wall check is not resolvable by the voxel verification.");
            if (printability.MinChannelGapMm < 2f * printability.VoxelSizeMm)
                warnings.Add($"MinChannelGapMm ({printability.MinChannelGapMm:0.###}) < 2 voxels ({2f * printability.VoxelSizeMm:0.###} mm): gap check is not resolvable by the voxel verification.");

            return HeatExchangerGateReport.Analytic(violations, warnings, nominal);
        }

        private static void ValidatePrintability(HeatExchangerPrintabilitySpec p)
        {
            if (!(p.MinWallThicknessMm > 0f)) throw new ArgumentException("MinWallThicknessMm must be > 0.", nameof(p));
            if (!(p.MinChannelGapMm > 0f)) throw new ArgumentException("MinChannelGapMm must be > 0.", nameof(p));
            if (!(p.MaxOverhangDeg > 0f && p.MaxOverhangDeg < 90f)) throw new ArgumentException("MaxOverhangDeg must be in (0, 90).", nameof(p));
            if (!(p.VoxelSizeMm > 0f)) throw new ArgumentException("VoxelSizeMm must be > 0.", nameof(p));
        }

        // ------------------------------------------------------------------------------------------------
        // Convenience entry points: analytic gate FIRST (no voxels), then build + assemble
        // ------------------------------------------------------------------------------------------------
        public static HeatExchangerBuildResult Build(TechnicalFinSpec spec, HeatExchangerPrintabilitySpec printability, HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ThrowIfRejected(PreSolveGate(printability, TechnicalFinBuilder.Analyze(spec)));
            using HeatExchangerGeometry geometry = TechnicalFinBuilder.Build(spec);
            return Assemble(geometry, printability, options);
        }

        public static HeatExchangerBuildResult Build(OrganicFinSpec spec, HeatExchangerPrintabilitySpec printability, HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ThrowIfRejected(PreSolveGate(printability, OrganicFinFieldBuilder.Analyze(spec)));
            using HeatExchangerGeometry geometry = OrganicFinFieldBuilder.Build(spec);
            return Assemble(geometry, printability, options);
        }

        public static HeatExchangerBuildResult Build(DualFluidSpec spec, HeatExchangerPrintabilitySpec printability, HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ThrowIfRejected(PreSolveGate(printability, OrganicFinFieldBuilder.Analyze(spec)));
            using HeatExchangerGeometry geometry = OrganicFinFieldBuilder.BuildDualFluidCore(spec);
            return Assemble(geometry, printability, options);
        }

        private static void ThrowIfRejected(HeatExchangerGateReport report)
        {
            if (!report.Passed) throw new HeatExchangerGateException(report);
        }

        // ------------------------------------------------------------------------------------------------
        // Assemble
        // ------------------------------------------------------------------------------------------------
        /// <summary>
        /// Runs all gates on <paramref name="geometry"/> and, only if they pass, exports solid / fluid(s) / patches / sidecars.
        /// The voxel size of the active PicoGK session must equal <see cref="HeatExchangerPrintabilitySpec.VoxelSizeMm"/>.
        /// </summary>
        public static HeatExchangerBuildResult Assemble(
            HeatExchangerGeometry geometry,
            HeatExchangerPrintabilitySpec printability,
            HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            ArgumentNullException.ThrowIfNull(printability);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.BaseName);

            float vox = Library.fVoxelSizeMM;
            if (MathF.Abs(vox - printability.VoxelSizeMm) > 1e-3f)
                throw new ArgumentException(
                    $"HeatExchangerPrintabilitySpec.VoxelSizeMm ({printability.VoxelSizeMm}) must equal the active PicoGK voxel size ({vox}).", nameof(printability));

            FinEnvelopeSpec env = geometry.Envelope;
            HeatExchangerGateReport analytic = PreSolveGate(printability, geometry.Nominal);
            var violations = new List<string>(analytic.Violations);
            var warnings = new List<string>(analytic.Warnings);

            // optional mounting flange (rectangular, heated base) — part of the solid, so it is gated like everything else
            List<BoundaryZoneSpec> mountZones = AddMountFlange(geometry, options, printability);

            // ---- voxel-level gates (nothing is written yet) ----
            float thinWall = -1f, thinGap = -1f;
            if (printability.VerifyVoxelWallAndGap)
            {
                thinWall = ThinVolume(geometry.Solid, printability.MinWallThicknessMm, vox, out float solidVol);
                if (thinWall > printability.ThinFeatureVolumeFraction * solidVol && thinWall >= 0f)
                    violations.Add($"Voxel check: {thinWall:0.##} mm³ ({100f * thinWall / MathF.Max(solidVol, 1e-6f):0.##} % of the solid) is thinner than MinWallThicknessMm={printability.MinWallThicknessMm:0.###}.");

                float gapSum = 0f, gapFluid = 0f;
                foreach (FluidDomain d in geometry.Domains)
                {
                    gapSum += MathF.Max(0f, ThinVolume(d.Fluid, printability.MinChannelGapMm, vox, out float fv));
                    gapFluid += fv;
                }
                thinGap = gapSum;
                if (gapSum > printability.ThinFeatureVolumeFraction * gapFluid)
                    violations.Add($"Voxel check: {gapSum:0.##} mm³ ({100f * gapSum / MathF.Max(gapFluid, 1e-6f):0.##} % of the fluid) lies in channels narrower than MinChannelGapMm={printability.MinChannelGapMm:0.###}.");
            }

            int leakVoxels = 0;
            if (geometry.Domains.Count == 2)
            {
                leakVoxels = CountHotColdLeakVoxels(geometry.Domains[0].Fluid, geometry.Domains[1].Fluid, printability, vox);
                if (leakVoxels > 0)
                    violations.Add($"Dual-fluid leak gate: dilate(hot, MinWallThickness) intersects cold in {leakVoxels} voxel(s) — separator wall too thin or hot/cold domains overlap (hotColdLeakVoxels={leakVoxels}).");
            }

            var fsOpt = new FloatingStartOptions(PrintBedZ: env.Origin.Z);
            int floating = FloatingStartDetector.FindFloatingStarts(geometry.Solid, fsOpt).Count;
            if (floating > printability.MaxFloatingStarts)
                violations.Add($"FloatingStartDetector found {floating} floating start(s) (limit {printability.MaxFloatingStarts}): unsupported fins / overhangs above the print bed.");

            float overhangFraction;
            using (Mesh solidMesh = new(geometry.Solid))
            {
                IReadOnlyList<StlTriangle> tris = PicoGkMeshMetrics.ToTriangles(solidMesh);
                OverhangAreaReport oh = OverhangAreaAnalyzer.Analyze(tris, Vector3.UnitZ, printability.MaxOverhangDeg, env.Origin.Z, bedToleranceMm: MathF.Max(0.05f, 0.5f * vox));
                overhangFraction = oh.TotalAreaMm2 > 0 ? (float)(oh.ViolatingAreaMm2 / oh.TotalAreaMm2) : 0f;
            }
            if (overhangFraction > printability.MaxOverhangAreaFraction)
                violations.Add($"Overhang area fraction {overhangFraction:0.###} exceeds MaxOverhangAreaFraction={printability.MaxOverhangAreaFraction:0.###} (MaxOverhangDeg={printability.MaxOverhangDeg}).");

            var report = new HeatExchangerGateReport(
                violations.Count == 0, violations, warnings,
                geometry.Nominal.MinWallMm, geometry.Nominal.MinGapMm,
                thinWall, thinGap, leakVoxels, floating, overhangFraction);
            if (!report.Passed) throw new HeatExchangerGateException(report);

            // ---- export (gates passed) ----
            Directory.CreateDirectory(options.OutputDirectory);
            string solidPath = Path.Combine(options.OutputDirectory, $"{options.BaseName}.solid.stl");
            float solidVolume = ExportBinaryStl(geometry.Solid, solidPath);
            if (solidVolume <= 0f || !File.Exists(solidPath))
                throw new InvalidOperationException("Solid voxel field produced an empty surface mesh.");
            IReadOnlyList<StlTriangle> solidTris = StlWriter.ReadTriangles(solidPath);
            (int sOpen, int sNm) = MeshMetrics.CountBoundaryAndNonManifoldEdges(solidTris);
            if (sOpen != 0 || sNm != 0)
                throw new InvalidOperationException($"Solid mesh is not watertight: openEdges={sOpen}, nonManifoldEdges={sNm}.");

            bool dual = geometry.Domains.Count > 1;
            var domainResults = new List<FluidDomainResult>();
            var zones = new List<BoundaryZoneSpec>();
            foreach (FluidDomain domain in geometry.Domains)
                domainResults.Add(ExportDomain(geometry, domain, dual, options, vox));

            zones.AddRange(BuildBoundaryZones(geometry, domainResults, dual, solidPath));
            zones.AddRange(mountZones);

            float fluidVolume = domainResults.Sum(d => d.VolumeMm3);
            float wetted = domainResults.Sum(d => d.WettedSurfaceMm2);
            float dh = wetted > 0f ? 4f * fluidVolume / wetted : 0f;
            float porosity = geometry.HasHeatedBase
                ? fluidVolume / MathF.Max(1e-6f, env.FlowRegionVolumeMm3)
                : fluidVolume / MathF.Max(1e-6f, EnvelopeTotalVolume(env));

            string? manifestPath = null;
            var result = new HeatExchangerBuildResult(
                SolidStlPath: solidPath,
                FluidDomains: domainResults,
                SolidVolumeMm3: solidVolume,
                FluidVolumeMm3: fluidVolume,
                WettedSurfaceMm2: wetted,
                HydraulicDiameterMm: dh,
                Porosity: porosity,
                MinWallOk: geometry.Nominal.MinWallMm >= printability.MinWallThicknessMm - 1e-4f && (thinWall < 0f || thinWall <= printability.ThinFeatureVolumeFraction * MathF.Max(solidVolume, 1e-6f)),
                MinChannelGapOk: geometry.Nominal.MinGapMm >= printability.MinChannelGapMm - 1e-4f,
                NominalMinWallMm: geometry.Nominal.MinWallMm,
                NominalMinGapMm: geometry.Nominal.MinGapMm,
                FloatingStartCount: floating,
                OverhangAreaFraction: overhangFraction,
                HotColdLeakVoxels: leakVoxels,
                SolidWatertight: true,
                BoundaryZones: zones,
                ZonesManifestPath: manifestPath,
                GateReport: report);

            if (options.WriteZonesManifest)
            {
                manifestPath = Path.Combine(options.OutputDirectory, ZonesManifestFileName);
                WriteZonesManifest(manifestPath, geometry, result, options);
                result = result with { ZonesManifestPath = manifestPath };
            }

            return result;
        }

        // ------------------------------------------------------------------------------------------------
        // Gates (voxel level)
        // ------------------------------------------------------------------------------------------------
        /// <summary>
        /// Volume [mm³] of <paramref name="field"/> that disappears in a morphological opening with the radius of half the
        /// minimum feature size (shaved by half a voxel; restored with an extra half-voxel dilation so convex corners do not count).
        /// Returns -1 when the feature size is not resolvable by the voxel size.
        /// </summary>
        private static float ThinVolume(Voxels field, float minFeatureMm, float voxelMm, out float fieldVolumeMm3)
        {
            field.CalculateProperties(out fieldVolumeMm3, out _);
            float r = 0.5f * minFeatureMm - 0.5f * voxelMm;
            if (r < 0.5f * voxelMm) return -1f;

            using Voxels eroded = field.voxOffset(-r);
            if (eroded.bIsEmpty())
                return fieldVolumeMm3;
            using Voxels opened = eroded.voxOffset(r + 0.5f * voxelMm);
            using Voxels thin = field.voxBoolSubtract(opened);
            thin.CalculateProperties(out float v, out _);
            return MathF.Max(0f, v);
        }

        private static int CountHotColdLeakVoxels(Voxels hot, Voxels cold, HeatExchangerPrintabilitySpec p, float voxelMm)
        {
            float radius = MathF.Max(0f, p.MinWallThicknessMm - p.LeakToleranceMm);
            using Voxels dilated = hot.voxOffset(radius);
            using Voxels overlap = dilated.voxBoolIntersect(cold);
            if (overlap.bIsEmpty()) return 0;
            overlap.CalculateProperties(out float volume, out _);
            return Math.Max(1, (int)MathF.Round(volume / (voxelMm * voxelMm * voxelMm)));
        }

        // ------------------------------------------------------------------------------------------------
        // Mount flange
        // ------------------------------------------------------------------------------------------------
        private static List<BoundaryZoneSpec> AddMountFlange(
            HeatExchangerGeometry geometry, HeatExchangerAssemblyOptions options, HeatExchangerPrintabilitySpec printability)
        {
            var zones = new List<BoundaryZoneSpec>();
            FinEnvelopeSpec env = geometry.Envelope;
            float fw = options.MountFlangeWidthMm;
            if (fw <= 0f || !env.IsRectangular || !geometry.HasHeatedBase) return zones;

            float hr = options.MountHoleRadiusMm;
            if (fw < 2f * (hr + printability.MinWallThicknessMm))
                throw new ArgumentException(
                    $"MountFlangeWidthMm ({fw}) is too small for holes of radius {hr} with MinWallThicknessMm={printability.MinWallThicknessMm}.", nameof(options));

            Vector3 o = env.Origin, s = env.SizeMm;
            float zTop = env.WallSurfaceMm;
            float overlap = MathF.Min(0.5f * s.Y, 2f * Library.fVoxelSizeMM);
            for (int side = 0; side < 2; side++)
            {
                float y0 = side == 0 ? o.Y - fw : o.Y + s.Y;
                float yMin = side == 0 ? y0 : y0 - overlap;
                float yMax = side == 0 ? y0 + fw + overlap : y0 + fw;
                Vector3 bmin = new(o.X, yMin, o.Z), bmax = new(o.X + s.X, yMax, zTop);
                using Voxels strip = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
                geometry.Solid.BoolAdd(strip);

                for (int h = 0; h < 2; h++)
                {
                    float x = o.X + s.X * (h == 0 ? 0.25f : 0.75f);
                    float y = y0 + 0.5f * fw;
                    Vector3 a = new(x, y, o.Z - 1f), b = new(x, y, zTop + 1f);
                    using Voxels hole = FunctionalFeatureOps.CreateRod(a, b, hr);
                    geometry.Solid.BoolSubtract(hole);
                    zones.Add(new BoundaryZoneSpec(
                        Name: $"mount_hole_{(side == 0 ? "ymin" : "ymax")}_{h}",
                        Role: BoundaryZoneRole.Mount,
                        Shape: BoundaryZoneShape.Cylinder,
                        Origin: new Vector3(x, y, o.Z),
                        Axis: Vector3.UnitZ,
                        RadiusMm: hr,
                        LengthMm: env.BaseplateThicknessMm));
                }
            }

            return zones;
        }

        // ------------------------------------------------------------------------------------------------
        // Fluid domain export (multi-patch)
        // ------------------------------------------------------------------------------------------------
        private static FluidDomainResult ExportDomain(
            HeatExchangerGeometry geometry, FluidDomain domain, bool dual, HeatExchangerAssemblyOptions options, float vox)
        {
            FinEnvelopeSpec env = geometry.Envelope;
            string fluidName = dual ? $"{options.BaseName}.fluid_{domain.Name}" : $"{options.BaseName}.fluid";
            string fluidPath = Path.Combine(options.OutputDirectory, fluidName + ".stl");
            string prefix = dual ? domain.Name + "_" : string.Empty;

            float exported = ExportBinaryStl(domain.Fluid, fluidPath);
            if (exported <= 0f || !File.Exists(fluidPath))
                throw new InvalidOperationException($"Fluid domain '{domain.Name}' produced an empty surface mesh.");

            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(fluidPath);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(tris);
            if (open != 0 || nonManifold != 0)
                throw new InvalidOperationException($"Fluid mesh '{domain.Name}' is not watertight: openEdges={open}, nonManifoldEdges={nonManifold}.");

            float tol = MathF.Max(0.2f, 1.0f * vox);
            var patches = new Dictionary<string, List<StlTriangle>>(StringComparer.Ordinal)
            {
                [InletPatch] = new(), [OutletPatch] = new(), [HeatedWallsPatch] = new(), [AdiabaticWallsPatch] = new()
            };
            foreach (StlTriangle t in tris)
                patches[Classify(t, env, domain, tol)].Add(t);

            if (patches[InletPatch].Count == 0 || patches[OutletPatch].Count == 0)
                throw new InvalidOperationException(
                    $"Fluid domain '{domain.Name}': inlet/outlet patch is empty (inlet {patches[InletPatch].Count}, outlet {patches[OutletPatch].Count} triangles). Check the flow faces of the envelope.");

            var patchPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kvp in patches)
            {
                if (kvp.Value.Count == 0) continue;
                string file = prefix + kvp.Key + ".stl";
                StlWriter.WriteBinary(Path.Combine(options.OutputDirectory, file), kvp.Value);
                patchPaths[kvp.Key] = Path.Combine(options.OutputDirectory, file);
            }

            Vector3 seed = FindSeedPoint(domain.Fluid, tris, env, vox);

            // sidecars exactly as read by OpenFoamCaseGenerator.ResolveStageGeometrySource
            string patchesJson = Path.Combine(options.OutputDirectory, fluidName + ".patches.json");
            string seedJson = Path.Combine(options.OutputDirectory, fluidName + ".seed.json");
            var patchNode = new JsonObject();
            foreach (var kvp in patchPaths) patchNode[kvp.Key] = Path.GetFileName(kvp.Value);
            var rootNode = new JsonObject { ["Patches"] = patchNode, ["FluidSeedPoint"] = SeedArray(seed) };
            File.WriteAllText(patchesJson, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(seedJson, new JsonObject { ["FluidSeedPoint"] = SeedArray(seed) }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            MeshMeasurement m = MeshMetrics.Measure(tris);
            float wetted = (float)(patches[HeatedWallsPatch].Sum(t => (double)TriArea(t)) + patches[AdiabaticWallsPatch].Sum(t => (double)TriArea(t)));
            float dh = wetted > 0f ? 4f * m.Volume / wetted : 0f;
            float regionVolume = geometry.HasHeatedBase ? env.FlowRegionVolumeMm3 : EnvelopeTotalVolume(env);

            return new FluidDomainResult(
                Name: domain.Name,
                StlPath: fluidPath,
                PatchStlPaths: patchPaths,
                PatchesSidecarPath: patchesJson,
                SeedSidecarPath: seedJson,
                SeedPoint: seed,
                VolumeMm3: m.Volume,
                WettedSurfaceMm2: wetted,
                HydraulicDiameterMm: dh,
                Porosity: m.Volume / MathF.Max(1e-6f, regionVolume),
                Watertight: true);
        }

        private static JsonArray SeedArray(Vector3 p) => new(
            JsonValue.Create((double)p.X), JsonValue.Create((double)p.Y), JsonValue.Create((double)p.Z));

        private static float TriArea(StlTriangle t) => 0.5f * Vector3.Cross(t.B - t.A, t.C - t.A).Length();

        private static float EnvelopeTotalVolume(FinEnvelopeSpec env)
            => env.IsRectangular ? env.SizeMm.X * env.SizeMm.Y * env.SizeMm.Z : MathF.PI * env.OuterRadiusMm * env.OuterRadiusMm * env.LengthMm;

        /// <summary>Deterministic plane/normal-zone classification of a fluid-hull triangle.</summary>
        private static string Classify(StlTriangle t, FinEnvelopeSpec env, FluidDomain domain, float tol)
        {
            Vector3 n = t.Normal;
            if (n == Vector3.Zero) return HeatedWallsPatch;
            if (OnFace(t, n, env, domain.InletFace, tol)) return InletPatch;
            if (OnFace(t, n, env, domain.OutletFace, tol)) return OutletPatch;

            if (env.IsRectangular)
            {
                Vector3 o = env.Origin, s = env.SizeMm;
                if (OnPlane(t, n, 1, o.Y, -1f, tol) || OnPlane(t, n, 1, o.Y + s.Y, 1f, tol) || OnPlane(t, n, 2, o.Z + s.Z, 1f, tol))
                    return AdiabaticWallsPatch;
            }
            else
            {
                float rOut = env.OuterRadiusMm;
                Vector3 c = env.Origin;
                float Radius(Vector3 p) => MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                if (Radius(t.A) >= rOut - tol && Radius(t.B) >= rOut - tol && Radius(t.C) >= rOut - tol)
                {
                    Vector3 mid = (t.A + t.B + t.C) / 3f;
                    Vector3 radial = new(mid.X - c.X, mid.Y - c.Y, 0f);
                    if (radial.LengthSquared() > 1e-8f && Vector3.Dot(n, Vector3.Normalize(radial)) > 0.9f)
                        return AdiabaticWallsPatch;
                }
            }

            return HeatedWallsPatch;
        }

        private static bool OnFace(StlTriangle t, Vector3 n, FinEnvelopeSpec env, EnvelopeFace face, float tol)
        {
            Vector3 o = env.Origin;
            switch (face)
            {
                case EnvelopeFace.XMin: return OnPlane(t, n, 0, o.X, -1f, tol);
                case EnvelopeFace.XMax: return OnPlane(t, n, 0, o.X + env.SizeMm.X, 1f, tol);
                case EnvelopeFace.ZMin: return OnPlane(t, n, 2, o.Z, -1f, tol);
                default: return OnPlane(t, n, 2, o.Z + (env.IsRectangular ? env.SizeMm.Z : env.LengthMm), 1f, tol);
            }
        }

        private static bool OnPlane(StlTriangle t, Vector3 n, int axis, float coord, float outwardSign, float tol)
        {
            float Get(Vector3 v) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
            float nn = axis == 0 ? n.X : axis == 1 ? n.Y : n.Z;
            return nn * outwardSign > 0.9f
                && MathF.Abs(Get(t.A) - coord) <= tol && MathF.Abs(Get(t.B) - coord) <= tol && MathF.Abs(Get(t.C) - coord) <= tol;
        }

        /// <summary>Interior point of the fluid (robustly inside, closest to the envelope centre), validated against the closed hull via coarse-to-fine stride.</summary>
        private static Vector3 FindSeedPoint(Voxels fluid, IReadOnlyList<StlTriangle> hull, FinEnvelopeSpec env, float vox)
        {
            (Vector3 bmin, Vector3 bmax) = env.Bounds;
            Vector3 centre = env.Center;
            Vector3 size = bmax - bmin;
            float maxDim = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
            float probe = 1.5f * vox;
            Vector3? fallback = null;
            float fallbackDist = float.PositiveInfinity;

            // Coarse-to-fine search avoids O(N^3) scans on large parts at fine voxel sizes.
            float startStep = MathF.Max(vox, maxDim / 24f);
            for (float step = startStep; ; step = MathF.Max(vox, step * 0.5f))
            {
                var candidates = new List<(float Dist, Vector3 P)>();
                for (float z = bmin.Z + 0.5f * step; z < bmax.Z; z += step)
                for (float y = bmin.Y + 0.5f * step; y < bmax.Y; y += step)
                for (float x = bmin.X + 0.5f * step; x < bmax.X; x += step)
                {
                    var p = new Vector3(x, y, z);
                    if (!fluid.bIsInside(p)) continue;
                    float dist = Vector3.DistanceSquared(p, centre);
                    if (dist < fallbackDist && MultiPatchMeshPartitioner.IsPointInsideClosedMesh(hull, p))
                    {
                        fallbackDist = dist;
                        fallback = p;
                    }
                    bool robust = fluid.bIsInside(p + new Vector3(probe, 0, 0)) && fluid.bIsInside(p - new Vector3(probe, 0, 0))
                               && fluid.bIsInside(p + new Vector3(0, probe, 0)) && fluid.bIsInside(p - new Vector3(0, probe, 0))
                               && fluid.bIsInside(p + new Vector3(0, 0, probe)) && fluid.bIsInside(p - new Vector3(0, 0, probe));
                    if (!robust) continue;
                    if (candidates.Count < 16 || dist < candidates[^1].Dist)
                    {
                        candidates.Add((dist, p));
                        candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                        if (candidates.Count > 16) candidates.RemoveAt(16);
                    }
                }

                foreach ((float _, Vector3 p) in candidates)
                    if (MultiPatchMeshPartitioner.IsPointInsideClosedMesh(hull, p)) return p;

                if (step <= vox * 1.001f) break;
            }

            if (fallback.HasValue) return fallback.Value;
            throw new InvalidOperationException("Could not find a fluid seed point strictly inside the fluid hull.");
        }

        /// <summary>
        /// Exports a PicoGK voxel field to a binary STL, stripping only exact collapsed needle triangles
        /// (unlike <see cref="FunctionalFeatureOps.ExportBinaryStl"/>, which drops small-area slivers and can
        /// punch open-edge holes into an otherwise closed 2-manifold surface).
        /// </summary>
        private static float ExportBinaryStl(Voxels vox, string stlPath)
        {
            using Mesh mesh = new(vox);
            List<StlTriangle> tris = PicoGkMeshMetrics.ToTriangles(mesh)
                .Where(t => t.A != t.B && t.B != t.C && t.C != t.A)
                .ToList();
            if (tris.Count == 0)
                return 0f;
            StlWriter.WriteBinary(stlPath, tris);
            return MeshMetrics.Measure(tris).Volume;
        }

        // ------------------------------------------------------------------------------------------------
        // Boundary zones + manifest
        // ------------------------------------------------------------------------------------------------
        private static List<BoundaryZoneSpec> BuildBoundaryZones(
            HeatExchangerGeometry geometry, IReadOnlyList<FluidDomainResult> domains, bool dual, string solidPath)
        {
            FinEnvelopeSpec env = geometry.Envelope;
            var zones = new List<BoundaryZoneSpec>();

            if (geometry.HasHeatedBase)
            {
                if (env.IsRectangular)
                {
                    zones.Add(new BoundaryZoneSpec(
                        Name: "heated_baseplate",
                        Role: BoundaryZoneRole.Load,
                        Shape: BoundaryZoneShape.Box,
                        Origin: new Vector3(env.Origin.X + 0.5f * env.SizeMm.X, env.Origin.Y + 0.5f * env.SizeMm.Y, env.Origin.Z + 0.5f * env.BaseplateThicknessMm),
                        Axis: Vector3.UnitZ,
                        SizeMm: new Vector3(env.SizeMm.X, env.SizeMm.Y, env.BaseplateThicknessMm)));
                }
                else
                {
                    zones.Add(new BoundaryZoneSpec(
                        Name: "heated_core_wall",
                        Role: BoundaryZoneRole.Load,
                        Shape: BoundaryZoneShape.Cylinder,
                        Origin: env.Origin,
                        Axis: Vector3.UnitZ,
                        RadiusMm: env.WallSurfaceMm,
                        InnerRadiusMm: env.Kind == EnvelopeKind.Annular ? env.InnerRadiusMm : 0f,
                        LengthMm: env.LengthMm));
                }
            }

            foreach (FluidDomain d in geometry.Domains)
            {
                string prefix = dual ? $"fluid_{d.Name}_" : "fluid_";
                zones.Add(FaceZone(prefix + "inlet", env, d.InletFace));
                zones.Add(FaceZone(prefix + "outlet", env, d.OutletFace));
            }

            zones.Add(new BoundaryZoneSpec(
                Name: "fin_pack_nondesign",
                Role: BoundaryZoneRole.NonDesign,
                Shape: BoundaryZoneShape.PatchStl,
                PatchStlPath: solidPath));

            foreach (FluidDomainResult dr in domains)
                if (dr.PatchStlPaths.TryGetValue(HeatedWallsPatch, out string? heated))
                    zones.Add(new BoundaryZoneSpec(
                        Name: dual ? $"fluid_{dr.Name}_heated_walls" : "fluid_heated_walls",
                        Role: BoundaryZoneRole.FluidWall,
                        Shape: BoundaryZoneShape.PatchStl,
                        PatchStlPath: heated));

            return zones;
        }

        private static BoundaryZoneSpec FaceZone(string name, FinEnvelopeSpec env, EnvelopeFace face)
        {
            Vector3 normal = face switch
            {
                EnvelopeFace.XMin => -Vector3.UnitX,
                EnvelopeFace.XMax => Vector3.UnitX,
                EnvelopeFace.ZMin => -Vector3.UnitZ,
                _ => Vector3.UnitZ
            };

            if (env.IsRectangular)
            {
                Vector3 o = env.Origin, s = env.SizeMm;
                float zMid = env.WallSurfaceMm + 0.5f * env.FreeHeightMm;
                Vector3 origin = face switch
                {
                    EnvelopeFace.XMin => new Vector3(o.X, o.Y + 0.5f * s.Y, zMid),
                    EnvelopeFace.XMax => new Vector3(o.X + s.X, o.Y + 0.5f * s.Y, zMid),
                    EnvelopeFace.ZMin => new Vector3(o.X + 0.5f * s.X, o.Y + 0.5f * s.Y, o.Z),
                    _ => new Vector3(o.X + 0.5f * s.X, o.Y + 0.5f * s.Y, o.Z + s.Z)
                };
                Vector3 size = face is EnvelopeFace.XMin or EnvelopeFace.XMax
                    ? new Vector3(0f, s.Y, env.FreeHeightMm)
                    : new Vector3(s.X, s.Y, 0f);
                return new BoundaryZoneSpec(name, BoundaryZoneRole.FluidWall, BoundaryZoneShape.Plane, origin, normal, SizeMm: size);
            }

            float z = face == EnvelopeFace.ZMin ? env.Origin.Z : env.Origin.Z + env.LengthMm;
            return new BoundaryZoneSpec(
                name, BoundaryZoneRole.FluidWall, BoundaryZoneShape.Ring,
                new Vector3(env.Origin.X, env.Origin.Y, z), normal,
                RadiusMm: env.OuterRadiusMm, InnerRadiusMm: env.WallSurfaceMm);
        }

        private static JsonArray Vec(Vector3 v) => new(
            JsonValue.Create((double)v.X), JsonValue.Create((double)v.Y), JsonValue.Create((double)v.Z));

        private static void WriteZonesManifest(string path, HeatExchangerGeometry geometry, HeatExchangerBuildResult r, HeatExchangerAssemblyOptions options)
        {
            string Rel(string p) => Path.GetRelativePath(options.OutputDirectory, p).Replace('\\', '/');
            FinEnvelopeSpec env = geometry.Envelope;

            var envelope = new JsonObject
            {
                ["Kind"] = env.Kind.ToString(),
                ["Origin"] = Vec(env.Origin),
                ["SizeMm"] = Vec(env.SizeMm),
                ["OuterRadiusMm"] = env.OuterRadiusMm,
                ["InnerRadiusMm"] = env.InnerRadiusMm,
                ["LengthMm"] = env.LengthMm,
                ["BaseplateThicknessMm"] = env.BaseplateThicknessMm
            };

            var domains = new JsonArray();
            foreach (FluidDomainResult d in r.FluidDomains)
            {
                var pj = new JsonObject();
                foreach (var kvp in d.PatchStlPaths) pj[kvp.Key] = Rel(kvp.Value);
                domains.Add(new JsonObject
                {
                    ["Name"] = d.Name,
                    ["Stl"] = Rel(d.StlPath),
                    ["PatchesSidecar"] = Rel(d.PatchesSidecarPath),
                    ["SeedSidecar"] = Rel(d.SeedSidecarPath),
                    ["Patches"] = pj,
                    ["FluidSeedPoint"] = Vec(d.SeedPoint),
                    ["VolumeMm3"] = d.VolumeMm3,
                    ["WettedSurfaceMm2"] = d.WettedSurfaceMm2,
                    ["HydraulicDiameterMm"] = d.HydraulicDiameterMm,
                    ["Porosity"] = d.Porosity
                });
            }

            var zones = new JsonArray();
            foreach (BoundaryZoneSpec z in r.BoundaryZones)
            {
                zones.Add(new JsonObject
                {
                    ["Name"] = z.Name,
                    ["Role"] = z.Role.ToString(),
                    ["Shape"] = z.Shape.ToString(),
                    ["Origin"] = Vec(z.Origin),
                    ["Axis"] = Vec(z.Axis),
                    ["SecondaryAxis"] = Vec(z.SecondaryAxis),
                    ["RadiusMm"] = z.RadiusMm,
                    ["InnerRadiusMm"] = z.InnerRadiusMm,
                    ["LengthMm"] = z.LengthMm,
                    ["SizeMm"] = Vec(z.SizeMm),
                    ["PatchStl"] = z.PatchStlPath == null ? null : Rel(z.PatchStlPath)
                });
            }

            var root = new JsonObject
            {
                ["Version"] = 1,
                ["Kernel"] = "FluidForge.Kernels.PicoGk.HeatExchanger",
                ["Units"] = "mm",
                ["Envelope"] = envelope,
                ["SolidStl"] = Rel(r.SolidStlPath),
                ["FluidDomains"] = domains,
                ["Zones"] = zones,
                ["Metrics"] = new JsonObject
                {
                    ["SolidVolumeMm3"] = r.SolidVolumeMm3,
                    ["FluidVolumeMm3"] = r.FluidVolumeMm3,
                    ["WettedSurfaceMm2"] = r.WettedSurfaceMm2,
                    ["HydraulicDiameterMm"] = r.HydraulicDiameterMm,
                    ["Porosity"] = r.Porosity,
                    ["FloatingStartCount"] = r.FloatingStartCount,
                    ["HotColdLeakVoxels"] = r.HotColdLeakVoxels,
                    ["NominalMinWallMm"] = r.NominalMinWallMm,
                    ["NominalMinGapMm"] = r.NominalMinGapMm
                }
            };

            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), System.Text.Encoding.UTF8);
        }
    }
}
