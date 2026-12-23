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
    /// dual-fluid leak gate (<c>dilate(hot, MinWall)</c> ∩ <c>cold</c> must be empty), <see cref="FloatingStartDetector"/> and the
    /// unsupported-overhang area gate (both against the envelope <see cref="FinEnvelopeSpec.BuildDirection"/>, bed contact excluded),
    /// and the exact <see cref="FluidConnectivityAnalyzer"/> shell gate (inlet→outlet continuity, trapped powder / dead pockets).
    /// A violation throws <see cref="HeatExchangerGateException"/> carrying the full report.</item>
    /// <item><b>Multi-patch export</b>: watertight <c>{base}.solid.stl</c> + <c>{base}.fluid.stl</c> (dual: <c>{base}.fluid_hot.stl</c> /
    /// <c>{base}.fluid_cold.stl</c>), named patch STLs (<c>inlet</c>, <c>outlet</c>, <c>heated_walls</c>, <c>adiabatic_walls</c>; dual:
    /// <c>interface_walls</c> instead of heated walls; names configurable via <see cref="PatchNamingSpec"/>) and the OpenFOAM
    /// stage-geometry sidecars <c>&lt;fluidStem&gt;.patches.json</c> / <c>&lt;fluidStem&gt;.seed.json</c> (ISO4401 bug #1 format).</item>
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
        public const string InterfaceWallsPatch = "interface_walls";
        public const string ZonesManifestFileName = "zones_manifest.json";

        private enum PatchRole { Inlet, Outlet, Heated, Adiabatic, Interface }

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
            bool gapDeferred = float.IsNaN(nominal.MinGapMm);
            if (gapDeferred)
                warnings.Add($"Nominal minimum channel gap is not known analytically ({nominal.Description}); deferred to the voxel gap gate.");
            if (!gapDeferred && nominal.MinGapMm < printability.MinChannelGapMm - tol)
                violations.Add($"Minimum channel gap {nominal.MinGapMm:0.###} mm is below the limit {printability.MinChannelGapMm:0.###} mm ({nominal.Description}).");

            if (printability.MinWallThicknessMm < 2f * printability.VoxelSizeMm)
                warnings.Add($"MinWallThicknessMm ({printability.MinWallThicknessMm:0.###}) < 2 voxels ({2f * printability.VoxelSizeMm:0.###} mm): wall check is not resolvable by the voxel verification.");
            if (printability.MinChannelGapMm < 2f * printability.VoxelSizeMm)
                warnings.Add($"MinChannelGapMm ({printability.MinChannelGapMm:0.###}) < 2 voxels ({2f * printability.VoxelSizeMm:0.###} mm): gap check is not resolvable by the voxel verification.");
            if (float.IsFinite(nominal.MaxOverhangDeg) && nominal.MaxOverhangDeg > printability.MaxOverhangDeg + 0.5f)
                warnings.Add($"Analytic maximum overhang {nominal.MaxOverhangDeg:0.#}° exceeds MaxOverhangDeg={printability.MaxOverhangDeg:0.#}° ({nominal.Description}); the overhang-area gate decides.");

            return HeatExchangerGateReport.Analytic(violations, warnings, nominal) with
            {
                MinWallOk = nominal.MinWallMm >= printability.MinWallThicknessMm - tol,
                MinChannelGapOk = gapDeferred || nominal.MinGapMm >= printability.MinChannelGapMm - tol
            };
        }

        private static void ValidatePrintability(HeatExchangerPrintabilitySpec p)
        {
            if (!(p.MinWallThicknessMm > 0f)) throw new ArgumentException("MinWallThicknessMm must be > 0.", nameof(p));
            if (!(p.MinChannelGapMm > 0f)) throw new ArgumentException("MinChannelGapMm must be > 0.", nameof(p));
            if (!(p.MaxOverhangDeg > 0f && p.MaxOverhangDeg < 90f)) throw new ArgumentException("MaxOverhangDeg must be in (0, 90).", nameof(p));
            if (!(p.VoxelSizeMm > 0f)) throw new ArgumentException("VoxelSizeMm must be > 0.", nameof(p));
            if (!(p.MaxOverhangAreaFraction >= 0f)) throw new ArgumentException("MaxOverhangAreaFraction must be >= 0.", nameof(p));
            if (!(p.MaxTrappedFluidVolumeFraction >= 0f)) throw new ArgumentException("MaxTrappedFluidVolumeFraction must be >= 0.", nameof(p));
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

        public static HeatExchangerBuildResult Build(HeatExchangerCompositionSpec spec, HeatExchangerPrintabilitySpec printability, HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ThrowIfRejected(PreSolveGate(printability, HeatExchangerComposer.Analyze(spec)));
            using HeatExchangerGeometry geometry = HeatExchangerComposer.Build(spec);
            return Assemble(geometry, printability, options);
        }

        /// <summary>Arbitrary two-fluid field (<see cref="TwoFluidFieldBuilder"/>): build, then all gates + export.</summary>
        public static HeatExchangerBuildResult Build(TwoFluidFieldSpec spec, HeatExchangerPrintabilitySpec printability, HeatExchangerAssemblyOptions options)
        {
            ArgumentNullException.ThrowIfNull(spec);
            spec.Validate();
            using HeatExchangerGeometry geometry = TwoFluidFieldBuilder.BuildFromField(spec);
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
            PatchNamingSpec naming = options.PatchNaming ?? PatchNamingSpec.Default;
            naming.Validate();

            float vox = Library.fVoxelSizeMM;
            if (MathF.Abs(vox - printability.VoxelSizeMm) > 1e-3f)
                throw new ArgumentException(
                    $"HeatExchangerPrintabilitySpec.VoxelSizeMm ({printability.VoxelSizeMm}) must equal the active PicoGK voxel size ({vox}).", nameof(printability));

            FinEnvelopeSpec env = geometry.Envelope;
            HeatExchangerGateReport analytic = PreSolveGate(printability, geometry.Nominal);
            var violations = new List<string>(analytic.Violations);
            var warnings = new List<string>(analytic.Warnings);
            const float tolNominal = 1e-4f;

            if (geometry.FieldDiagnostics is { OuterShellThicknessMm: <= 0f })
                warnings.Add("Field geometry without a closed outer skin (OuterShellThicknessMm = 0): both fluids reach the build-space boundary outside the ports.");

            // optional mounting flange — part of the solid, so it is gated like everything else
            List<BoundaryZoneSpec> mountZones = AddMountFlange(geometry, options, printability);

            // ---- voxel-level wall / gap gates (nothing is written yet) ----
            float thinWall = -1f, thinGap = -1f;
            bool wallExecuted = false, gapExecuted = false;
            float solidVoxVolume = 0f, fluidVoxVolume = 0f;
            if (printability.VerifyVoxelWallAndGap)
            {
                thinWall = ThinVolume(geometry.Solid, printability.MinWallThicknessMm, vox, out solidVoxVolume);
                wallExecuted = thinWall >= 0f;
                if (!wallExecuted)
                    warnings.Add($"Voxel wall check NOT executed: VoxelSizeMm ({vox:0.###}) > 0.5 × MinWallThicknessMm ({printability.MinWallThicknessMm:0.###}); ThinWallVolumeMm3 = -1.");
                else if (thinWall > printability.ThinFeatureVolumeFraction * solidVoxVolume)
                    violations.Add($"Voxel check: {thinWall:0.##} mm³ ({100f * thinWall / MathF.Max(solidVoxVolume, 1e-6f):0.##} % of the solid) is thinner than MinWallThicknessMm={printability.MinWallThicknessMm:0.###}.");

                float gapSum = 0f;
                gapExecuted = true;
                foreach (FluidDomain d in geometry.Domains)
                {
                    float g = ThinVolume(d.Fluid, printability.MinChannelGapMm, vox, out float fv);
                    fluidVoxVolume += fv;
                    if (g < 0f) gapExecuted = false;
                    else gapSum += g;
                }
                thinGap = gapExecuted ? gapSum : -1f;
                if (!wallExecuted && geometry.FieldDiagnostics != null)
                    violations.Add($"Minimum wall thickness is unverified for the field geometry ({geometry.Nominal.Description}): the sampled nominal wall does not cover blends / saddles and the voxel wall check is not resolvable (VoxelSizeMm {vox:0.###} > 0.5 × MinWallThicknessMm {printability.MinWallThicknessMm:0.###}).");
                if (!gapExecuted && float.IsNaN(geometry.Nominal.MinGapMm))
                    violations.Add($"Minimum channel gap is unverified: no analytic value ({geometry.Nominal.Description}) and the voxel gap check is not resolvable (VoxelSizeMm {vox:0.###} > 0.5 × MinChannelGapMm {printability.MinChannelGapMm:0.###}).");
                if (!gapExecuted)
                    warnings.Add($"Voxel gap check NOT executed: VoxelSizeMm ({vox:0.###}) > 0.5 × MinChannelGapMm ({printability.MinChannelGapMm:0.###}); ThinGapVolumeMm3 = -1.");
                else if (gapSum > printability.ThinFeatureVolumeFraction * fluidVoxVolume)
                    violations.Add($"Voxel check: {gapSum:0.##} mm³ ({100f * gapSum / MathF.Max(fluidVoxVolume, 1e-6f):0.##} % of the fluid) lies in channels narrower than MinChannelGapMm={printability.MinChannelGapMm:0.###}.");
            }

            bool minWallOk = geometry.Nominal.MinWallMm >= printability.MinWallThicknessMm - tolNominal
                             && !(printability.VerifyVoxelWallAndGap && geometry.FieldDiagnostics != null && !wallExecuted)
                             && (!wallExecuted || thinWall <= printability.ThinFeatureVolumeFraction * MathF.Max(solidVoxVolume, 1e-6f));
            bool minGapOk = (float.IsNaN(geometry.Nominal.MinGapMm) ? gapExecuted : geometry.Nominal.MinGapMm >= printability.MinChannelGapMm - tolNominal)
                            && (!gapExecuted || thinGap <= printability.ThinFeatureVolumeFraction * MathF.Max(fluidVoxVolume, 1e-6f));

            int leakVoxels = 0;
            if (geometry.Domains.Count == 2)
            {
                leakVoxels = CountHotColdLeakVoxels(geometry.Domains[0].Fluid, geometry.Domains[1].Fluid, printability, vox);
                if (leakVoxels > 0)
                    violations.Add($"Dual-fluid leak gate: dilate(hot, MinWallThickness) intersects cold in {leakVoxels} voxel(s) — separator wall too thin or hot/cold domains overlap (hotColdLeakVoxels={leakVoxels}).");
            }

            // ---- printability against the build direction (one solid triangulation for all checks + export) ----
            Vector3 build = env.BuildDirection;
            List<StlTriangle> solidTris = HeatExchangerGeometryOps.MeshTriangles(geometry.Solid);
            float bed = float.PositiveInfinity;
            foreach (StlTriangle t in solidTris)
                bed = MathF.Min(bed, MathF.Min(Vector3.Dot(t.A, build), MathF.Min(Vector3.Dot(t.B, build), Vector3.Dot(t.C, build))));
            if (!float.IsFinite(bed)) bed = Vector3.Dot(env.Origin, build);

            int floating = FloatingStartDetector.FindFloatingStarts(solidTris, new FloatingStartOptions(PrintBedZ: bed), build).Count;
            if (printability.EnforceFloatingStartGate && floating > printability.MaxFloatingStarts)
                violations.Add($"FloatingStartDetector found {floating} floating start(s) (limit {printability.MaxFloatingStarts}): unsupported fins / overhangs above the print bed.");

            // bed contact (dot(p, build) ≤ bed + 1.5 voxels) is never counted as overhang
            OverhangAreaReport oh = OverhangAreaAnalyzer.Analyze(solidTris, build, printability.MaxOverhangDeg, bed, bedToleranceMm: 1.5f * vox);
            float overhangFraction = oh.TotalAreaMm2 > 0 ? (float)(oh.ViolatingAreaMm2 / oh.TotalAreaMm2) : 0f;
            if (printability.EnforceOverhangGate && overhangFraction > printability.MaxOverhangAreaFraction)
                violations.Add($"Overhang area fraction {overhangFraction:0.###} ({oh.ViolatingAreaMm2:0.#} mm²) exceeds MaxOverhangAreaFraction={printability.MaxOverhangAreaFraction:0.###} (MaxOverhangDeg={printability.MaxOverhangDeg}).");

            // ---- fluid shells: classification + exact connectivity / trapped-powder gate ----
            bool dual = geometry.Domains.Count > 1;
            var fluidTris = new List<List<StlTriangle>>();
            var fluidRoles = new List<List<string>>();
            var connectivity = new List<FluidConnectivityReport>();
            foreach (FluidDomain domain in geometry.Domains)
            {
                List<StlTriangle> tris = HeatExchangerGeometryOps.MeshTriangles(domain.Fluid);
                FluidDomain? other = dual ? geometry.Domains.First(d => !ReferenceEquals(d, domain)) : null;
                var labels = new List<string>(tris.Count);
                foreach (StlTriangle t in tris)
                    labels.Add(Classify(t, geometry, domain, other, vox, naming));
                FluidConnectivityReport conn = FluidConnectivityAnalyzer.Analyze(tris, labels, naming.Inlet, naming.Outlet);
                fluidTris.Add(tris);
                fluidRoles.Add(labels);
                connectivity.Add(conn);
                if (printability.RequireInletOutletConnectivity && !conn.InletOutletConnected)
                    violations.Add($"Fluid domain '{domain.Name}': no closed fluid shell connects inlet and outlet (inlet→outlet connectivity broken / channel blocked).");
            }

            FluidConnectivityReport total = FluidConnectivityReport.Combine(connectivity);
            float trappedFraction = (float)total.TrappedVolumeFraction;
            if (trappedFraction > printability.MaxTrappedFluidVolumeFraction)
                violations.Add($"Trapped fluid / powder: {total.TrappedVolumeMm3:0.##} mm³ ({100f * trappedFraction:0.###} % of the fluid) in {total.DisconnectedShellCount} closed shell(s) without inlet→outlet connection exceeds MaxTrappedFluidVolumeFraction={printability.MaxTrappedFluidVolumeFraction:0.####}.");

            var report = new HeatExchangerGateReport(
                violations.Count == 0, violations, warnings,
                geometry.Nominal.MinWallMm, geometry.Nominal.MinGapMm,
                thinWall, thinGap, leakVoxels, floating, overhangFraction)
            {
                ThinWallCheckExecuted = wallExecuted,
                ThinGapCheckExecuted = gapExecuted,
                MinWallOk = minWallOk,
                MinChannelGapOk = minGapOk,
                InletOutletConnected = total.InletOutletConnected,
                TrappedFluidVolumeMm3 = (float)total.TrappedVolumeMm3,
                TrappedFluidVolumeFraction = trappedFraction,
                DisconnectedFluidShellCount = total.DisconnectedShellCount,
                OverhangAreaMm2 = (float)oh.ViolatingAreaMm2
            };
            if (!report.Passed) throw new HeatExchangerGateException(report);

            // ---- O5 shape descriptor (measurements only, never a gate) ----
            TwoFluidShapeDescriptor? shape = null;
            if (options.ComputeShapeDescriptor ?? geometry.FieldDiagnostics != null)
            {
                var inletFlags = fluidRoles.Select(l => l.Select(x => x == naming.Inlet).ToArray()).ToList();
                var outletFlags = fluidRoles.Select(l => l.Select(x => x == naming.Outlet).ToArray()).ToList();
                shape = TwoFluidShapeAnalyzer.Analyze(geometry, vox, fluidTris, inletFlags, outletFlags, overhangFraction, floating);
            }

            // ---- export (gates passed) ----
            Directory.CreateDirectory(options.OutputDirectory);
            string solidPath = Path.Combine(options.OutputDirectory, $"{options.BaseName}.solid.stl");
            if (solidTris.Count == 0)
                throw new InvalidOperationException("Solid voxel field produced an empty surface mesh.");
            StlWriter.WriteBinary(solidPath, solidTris);
            float solidVolume = MeshMetrics.Measure(solidTris).Volume;
            IReadOnlyList<StlTriangle> solidRead = StlWriter.ReadTriangles(solidPath);
            (int sOpen, int sNm) = MeshMetrics.CountBoundaryAndNonManifoldEdges(solidRead);
            if (sOpen != 0 || sNm != 0)
                throw new InvalidOperationException($"Solid mesh is not watertight: openEdges={sOpen}, nonManifoldEdges={sNm}.");

            var domainResults = new List<FluidDomainResult>();
            for (int i = 0; i < geometry.Domains.Count; i++)
                domainResults.Add(ExportDomain(geometry, geometry.Domains[i], fluidTris[i], fluidRoles[i], connectivity[i], dual, options, naming, vox));

            var zones = new List<BoundaryZoneSpec>();
            zones.AddRange(BuildBoundaryZones(geometry, domainResults, dual, solidPath, naming));
            zones.AddRange(mountZones);

            float fluidVolume = domainResults.Sum(d => d.VolumeMm3);
            float wetted = domainResults.Sum(d => d.WettedSurfaceMm2);
            float dh = wetted > 0f ? 4f * fluidVolume / wetted : 0f;
            float porosity = fluidVolume / MathF.Max(1e-6f, RegionVolume(geometry));

            var result = new HeatExchangerBuildResult(
                SolidStlPath: solidPath,
                FluidDomains: domainResults,
                SolidVolumeMm3: solidVolume,
                FluidVolumeMm3: fluidVolume,
                WettedSurfaceMm2: wetted,
                HydraulicDiameterMm: dh,
                Porosity: porosity,
                MinWallOk: minWallOk,
                MinChannelGapOk: minGapOk,
                NominalMinWallMm: geometry.Nominal.MinWallMm,
                NominalMinGapMm: geometry.Nominal.MinGapMm,
                FloatingStartCount: floating,
                OverhangAreaFraction: overhangFraction,
                HotColdLeakVoxels: leakVoxels,
                SolidWatertight: true,
                BoundaryZones: zones,
                ZonesManifestPath: null,
                GateReport: report)
            {
                ShapeDescriptor = shape
            };

            if (options.WriteZonesManifest)
            {
                string manifestPath = Path.Combine(options.OutputDirectory, ZonesManifestFileName);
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
        /// Returns the sentinel -1 when the feature size is not resolvable by the voxel size (minFeature &lt; 2 voxels).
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
            FinEnvelopeSpec env = geometry.Envelope;
            MountFlangeSpec? spec = options.MountFlange;
            if (spec == null)
            {
                if (options.MountFlangeWidthMm <= 0f || !env.IsRectangular || !geometry.HasHeatedBase) return new List<BoundaryZoneSpec>();
                spec = new MountFlangeSpec(MountFlangeKind.RectangularStrips)
                {
                    WidthMm = options.MountFlangeWidthMm, HoleRadiusMm = options.MountHoleRadiusMm, YMinSide = true, YMaxSide = true, HolesPerSide = 2
                };
            }

            return spec.Kind == MountFlangeKind.RectangularStrips
                ? AddStripFlange(geometry, spec, printability)
                : AddBoltCircleFlange(geometry, spec, printability);
        }

        private static List<BoundaryZoneSpec> AddStripFlange(HeatExchangerGeometry geometry, MountFlangeSpec spec, HeatExchangerPrintabilitySpec printability)
        {
            var zones = new List<BoundaryZoneSpec>();
            FinEnvelopeSpec env = geometry.Envelope;
            if (!env.IsRectangular || !geometry.HasHeatedBase)
                throw new ArgumentException("Rectangular strip flanges need a rectangular envelope with a heated baseplate.", nameof(spec));
            float fw = spec.WidthMm, hr = spec.HoleRadiusMm;
            if (fw <= 0f) return zones;
            if (spec.HolesPerSide < 0) throw new ArgumentException("HolesPerSide must be >= 0.", nameof(spec));
            if (spec.HolesPerSide > 0 && fw < 2f * (hr + printability.MinWallThicknessMm))
                throw new ArgumentException(
                    $"MountFlangeWidthMm ({fw}) is too small for holes of radius {hr} with MinWallThicknessMm={printability.MinWallThicknessMm}.", nameof(spec));

            Vector3 o = env.Origin, s = env.SizeMm;
            float zTop = spec.FlangeThicknessMm > 0f ? o.Z + spec.FlangeThicknessMm : env.WallSurfaceMm;
            float overlapY = MathF.Min(0.5f * s.Y, 2f * Library.fVoxelSizeMM);
            float overlapX = MathF.Min(0.5f * s.X, 2f * Library.fVoxelSizeMM);
            float yLo = o.Y - (spec.YMinSide ? fw : 0f), yHi = o.Y + s.Y + (spec.YMaxSide ? fw : 0f);

            void Strip(Vector3 bmin, Vector3 bmax)
            {
                using Voxels strip = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
                geometry.Solid.BoolAdd(strip);
            }

            void Hole(string name, float x, float y)
            {
                Vector3 a = new(x, y, o.Z - 1f), b = new(x, y, zTop + 1f);
                using Voxels hole = FunctionalFeatureOps.CreateRod(a, b, hr);
                geometry.Solid.BoolSubtract(hole);
                zones.Add(new BoundaryZoneSpec(
                    Name: name, Role: BoundaryZoneRole.Mount, Shape: BoundaryZoneShape.Cylinder,
                    Origin: new Vector3(x, y, o.Z), Axis: Vector3.UnitZ, RadiusMm: hr, LengthMm: zTop - o.Z));
            }

            int n = spec.HolesPerSide;
            for (int side = 0; side < 2; side++)
            {
                if (side == 0 ? !spec.YMinSide : !spec.YMaxSide) continue;
                float y0 = side == 0 ? o.Y - fw : o.Y + s.Y;
                float yMin = side == 0 ? y0 : y0 - overlapY;
                float yMax = side == 0 ? y0 + fw + overlapY : y0 + fw;
                Strip(new Vector3(o.X, yMin, o.Z), new Vector3(o.X + s.X, yMax, zTop));
                for (int h = 0; h < n; h++)
                    Hole($"mount_hole_{(side == 0 ? "ymin" : "ymax")}_{h}", o.X + s.X * (h + 0.5f) / n, y0 + 0.5f * fw);
            }

            for (int side = 0; side < 2; side++)
            {
                if (side == 0 ? !spec.XMinSide : !spec.XMaxSide) continue;
                float x0 = side == 0 ? o.X - fw : o.X + s.X;
                float xMin = side == 0 ? x0 : x0 - overlapX;
                float xMax = side == 0 ? x0 + fw + overlapX : x0 + fw;
                Strip(new Vector3(xMin, yLo, o.Z), new Vector3(xMax, yHi, zTop));
                for (int h = 0; h < n; h++)
                    Hole($"mount_hole_{(side == 0 ? "xmin" : "xmax")}_{h}", x0 + 0.5f * fw, o.Y + s.Y * (h + 0.5f) / n);
            }

            return zones;
        }

        private static List<BoundaryZoneSpec> AddBoltCircleFlange(HeatExchangerGeometry geometry, MountFlangeSpec spec, HeatExchangerPrintabilitySpec printability)
        {
            var zones = new List<BoundaryZoneSpec>();
            FinEnvelopeSpec env = geometry.Envelope;
            if (!env.IsCylindrical || !env.HasOuterShell)
                throw new ArgumentException("Bolt-circle flanges need a cylindrical / annular envelope with a solid outer shell (HeatedSurface Outer or Both).", nameof(spec));
            if (spec.BoltCount < 1) throw new ArgumentException("BoltCount must be >= 1.", nameof(spec));
            float hr = spec.HoleRadiusMm, wall = printability.MinWallThicknessMm;
            float rBolt = spec.BoltCircleRadiusMm > 0f ? spec.BoltCircleRadiusMm : env.OuterRadiusMm + hr + 2f * wall;
            float rFlange = spec.FlangeOuterRadiusMm > 0f ? spec.FlangeOuterRadiusMm : rBolt + hr + 2f * wall;
            if (rBolt - hr < env.OuterRadiusMm + wall - 1e-4f || rBolt + hr > rFlange - wall + 1e-4f)
                throw new ArgumentException($"Bolt circle radius {rBolt} with hole radius {hr} does not leave MinWallThicknessMm={wall} to the shell / flange rim.", nameof(spec));
            float t = spec.FlangeThicknessMm > 0f ? spec.FlangeThicknessMm : 2f;
            float z0 = env.Origin.Z, z1 = z0 + t;
            Vector3 c = env.Origin;
            float rIn = env.ShellInnerRadiusMm + 0.5f * env.OuterShellThicknessMm;
            Vector3 bmin = new(c.X - rFlange, c.Y - rFlange, z0), bmax = new(c.X + rFlange, c.Y + rFlange, z1);
            using (Voxels ring = HeatExchangerGeometryOps.RenderSdf(p =>
            {
                float r = MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                return HeatExchangerGeometryOps.Box2(MathF.Max(rIn - r, r - rFlange), MathF.Max(z0 - p.Z, p.Z - z1));
            }, bmin, bmax))
                geometry.Solid.BoolAdd(ring);

            for (int i = 0; i < spec.BoltCount; i++)
            {
                float a = 2f * MathF.PI * i / spec.BoltCount;
                float x = c.X + rBolt * MathF.Cos(a), y = c.Y + rBolt * MathF.Sin(a);
                using Voxels hole = FunctionalFeatureOps.CreateRod(new Vector3(x, y, z0 - 1f), new Vector3(x, y, z1 + 1f), hr);
                geometry.Solid.BoolSubtract(hole);
                zones.Add(new BoundaryZoneSpec(
                    Name: $"mount_hole_bolt_{i}", Role: BoundaryZoneRole.Mount, Shape: BoundaryZoneShape.Cylinder,
                    Origin: new Vector3(x, y, z0), Axis: Vector3.UnitZ, RadiusMm: hr, LengthMm: t));
            }
            return zones;
        }

        // ------------------------------------------------------------------------------------------------
        // Patch classification
        // ------------------------------------------------------------------------------------------------
        /// <summary>
        /// Deterministic classification of a fluid-hull triangle: inlet / outlet first (plane proximity incl. the marching-cubes
        /// rim strip), then walls. Single fluid: heated vs. adiabatic by envelope geometry (custom: optional user classifier).
        /// Dual fluid: interface (towards the other fluid / internal fins) vs. adiabatic (outer housing) by probing into the solid.
        /// </summary>
        private static string Classify(StlTriangle t, HeatExchangerGeometry geometry, FluidDomain domain, FluidDomain? other, float vox, PatchNamingSpec naming)
            => Classify(t, geometry, domain, other, vox) switch
            {
                (PatchRole.Inlet, _) => naming.Inlet,
                (PatchRole.Outlet, _) => naming.Outlet,
                (PatchRole.Heated, _) => naming.HeatedWalls,
                (PatchRole.Adiabatic, _) => naming.AdiabaticWalls,
                (PatchRole.Interface, _) => naming.InterfaceWalls,
                (_, string custom) => custom,
                _ => naming.AdiabaticWalls
            };

        private static (PatchRole? Role, string? Custom) Classify(StlTriangle t, HeatExchangerGeometry geometry, FluidDomain domain, FluidDomain? other, float vox)
        {
            FinEnvelopeSpec env = geometry.Envelope;
            Vector3 n = t.Normal;
            if (domain.ExplicitPorts is { Count: > 0 } ports)
            {
                // explicit (oblique / lateral / curved) ports replace the axis-aligned faces entirely: inlets first, then outlets
                foreach (TwoFluidPort port in ports)
                    if (port.IsInlet && HeatExchangerGeometryOps.OnExplicitPort(t, env, port, vox)) return (PatchRole.Inlet, null);
                foreach (TwoFluidPort port in ports)
                    if (port.IsOutlet && HeatExchangerGeometryOps.OnExplicitPort(t, env, port, vox)) return (PatchRole.Outlet, null);
            }
            else
            {
                if (HeatExchangerGeometryOps.OnPortFace(t, env, domain.InletFace, vox, domain.InletRegion)) return (PatchRole.Inlet, null);
                if (HeatExchangerGeometryOps.OnPortFace(t, env, domain.OutletFace, vox, domain.OutletRegion)) return (PatchRole.Outlet, null);
            }
            if (n == Vector3.Zero) return (other != null ? PatchRole.Interface : PatchRole.Heated, null);

            Vector3 mid = (t.A + t.B + t.C) / 3f;
            if (other != null) return (ProbeDualWall(mid, n, geometry, domain, other, vox), null);

            float tol = MathF.Max(0.2f, 1.0f * vox);
            switch (env.Kind)
            {
                case EnvelopeKind.Rectangular:
                    foreach (EnvelopeFace face in new[] { EnvelopeFace.XMin, EnvelopeFace.XMax, EnvelopeFace.YMin, EnvelopeFace.YMax, EnvelopeFace.ZMax })
                    {
                        if (face == domain.InletFace || face == domain.OutletFace) continue;
                        if (OnPlane(t, n, env, face, tol)) return (PatchRole.Adiabatic, null);
                    }
                    return (PatchRole.Heated, null);

                case EnvelopeKind.CustomVoxels:
                {
                    string? custom = env.PatchClassifier?.Invoke(mid, n);
                    if (!string.IsNullOrWhiteSpace(custom)) return (null, custom);
                    float hb = Vector3.Dot(mid, env.HeightAxis) - env.HeightBaseMm;
                    float dDomain = env.DomainSdf!(mid);
                    if (MathF.Abs(dDomain) <= tol && hb > env.BaseplateThicknessMm + tol) return (PatchRole.Adiabatic, null);
                    if (env.SolidShellSdf != null && env.SolidShellSdf(mid + n * vox) < 0f && hb > env.BaseplateThicknessMm + tol)
                        return (PatchRole.Adiabatic, null);
                    return (PatchRole.Heated, null);
                }

                default:
                {
                    Vector3 c = env.Origin;
                    float Radius(Vector3 p) => MathF.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
                    Vector3 radial = new(mid.X - c.X, mid.Y - c.Y, 0f);
                    float nr = radial.LengthSquared() > 1e-8f ? Vector3.Dot(n, Vector3.Normalize(radial)) : 0f;
                    switch (env.HeatedSurface)
                    {
                        case HeatedSurfaceKind.Inner:
                        {
                            float rOut = env.ShellInnerRadiusMm;
                            if (Radius(t.A) >= rOut - tol && Radius(t.B) >= rOut - tol && Radius(t.C) >= rOut - tol && nr > 0.9f)
                                return (PatchRole.Adiabatic, null);
                            return (PatchRole.Heated, null);
                        }
                        case HeatedSurfaceKind.Outer:
                        {
                            float rIn = env.CoreOuterRadiusMm;
                            if (Radius(t.A) <= rIn + tol && Radius(t.B) <= rIn + tol && Radius(t.C) <= rIn + tol && nr < -0.9f)
                                return (PatchRole.Adiabatic, null);
                            return (PatchRole.Heated, null);
                        }
                        default:
                            return (PatchRole.Heated, null);
                    }
                }
            }
        }

        /// <summary>
        /// Dual fluid: walk from the wall into the solid along the outward fluid normal. Reaching the other fluid (separator) or
        /// the own fluid again (internal fin / rib) → interface; leaving the part or staying in thick solid → adiabatic housing.
        /// </summary>
        private static PatchRole ProbeDualWall(Vector3 mid, Vector3 n, HeatExchangerGeometry geometry, FluidDomain domain, FluidDomain other, float vox)
        {
            (Vector3 bmin, Vector3 bmax) = geometry.Envelope.Bounds;
            // explicit-port (field) geometries: leaving the arbitrary build space also means "outside the part"
            Func<Vector3, float>? domainSdf = domain.ExplicitPorts is { Count: > 0 } ? geometry.Envelope.DomainSdf : null;
            float depth = MathF.Max(2f * vox, geometry.WallProbeDepthMm);
            for (float d = 0.75f * vox; d <= depth; d += 0.5f * vox)
            {
                Vector3 q = mid + n * d;
                if (q.X < bmin.X || q.Y < bmin.Y || q.Z < bmin.Z || q.X > bmax.X || q.Y > bmax.Y || q.Z > bmax.Z) return PatchRole.Adiabatic;
                if (domainSdf != null && domainSdf(q) > 0f) return PatchRole.Adiabatic;
                if (other.Fluid.bIsInside(q)) return PatchRole.Interface;
                if (d > 1.5f * vox && domain.Fluid.bIsInside(q)) return PatchRole.Interface;
                if (!geometry.Solid.bIsInside(q)) return PatchRole.Adiabatic;
            }
            return PatchRole.Adiabatic;
        }

        private static bool OnPlane(StlTriangle t, Vector3 n, FinEnvelopeSpec env, EnvelopeFace face, float tol)
        {
            Vector3 outward = FinEnvelopeSpec.FaceNormal(face);
            float coord = HeatExchangerGeometryOps.FaceCoordinate(env, face);
            int axis = face is EnvelopeFace.XMin or EnvelopeFace.XMax ? 0 : face is EnvelopeFace.YMin or EnvelopeFace.YMax ? 1 : 2;
            float Get(Vector3 v) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
            return Vector3.Dot(n, outward) > 0.9f
                && MathF.Abs(Get(t.A) - coord) <= tol && MathF.Abs(Get(t.B) - coord) <= tol && MathF.Abs(Get(t.C) - coord) <= tol;
        }

        // ------------------------------------------------------------------------------------------------
        // Fluid domain export (multi-patch)
        // ------------------------------------------------------------------------------------------------
        private static FluidDomainResult ExportDomain(
            HeatExchangerGeometry geometry, FluidDomain domain, List<StlTriangle> tris, List<string> labels, FluidConnectivityReport connectivity,
            bool dual, HeatExchangerAssemblyOptions options, PatchNamingSpec naming, float vox)
        {
            string fluidName = dual ? $"{options.BaseName}.fluid_{domain.Name}" : $"{options.BaseName}.fluid";
            string fluidPath = Path.Combine(options.OutputDirectory, fluidName + ".stl");
            string prefix = dual ? domain.Name + "_" : string.Empty;

            if (tris.Count == 0)
                throw new InvalidOperationException($"Fluid domain '{domain.Name}' produced an empty surface mesh.");
            StlWriter.WriteBinary(fluidPath, tris);
            IReadOnlyList<StlTriangle> written = StlWriter.ReadTriangles(fluidPath);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(written);
            if (open != 0 || nonManifold != 0)
                throw new InvalidOperationException($"Fluid mesh '{domain.Name}' is not watertight: openEdges={open}, nonManifoldEdges={nonManifold}.");

            var patches = new Dictionary<string, List<StlTriangle>>(StringComparer.Ordinal)
            {
                [naming.Inlet] = new(), [naming.Outlet] = new(), [naming.HeatedWalls] = new(), [naming.AdiabaticWalls] = new(), [naming.InterfaceWalls] = new()
            };
            for (int i = 0; i < tris.Count; i++)
            {
                if (!patches.TryGetValue(labels[i], out List<StlTriangle>? list))
                    patches[labels[i]] = list = new List<StlTriangle>();
                list.Add(tris[i]);
            }

            if (patches[naming.Inlet].Count == 0 || patches[naming.Outlet].Count == 0)
                throw new InvalidOperationException(
                    $"Fluid domain '{domain.Name}': inlet/outlet patch is empty (inlet {patches[naming.Inlet].Count}, outlet {patches[naming.Outlet].Count} triangles). Check the flow faces of the envelope.");

            var patchPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kvp in patches)
            {
                if (kvp.Value.Count == 0) continue;
                string file = prefix + kvp.Key + ".stl";
                StlWriter.WriteBinary(Path.Combine(options.OutputDirectory, file), kvp.Value);
                patchPaths[kvp.Key] = Path.Combine(options.OutputDirectory, file);
            }

            Vector3 seed = FindSeedPoint(domain.Fluid, written, geometry.Envelope, vox);

            // sidecars exactly as read by OpenFoamCaseGenerator.ResolveStageGeometrySource
            string patchesJson = Path.Combine(options.OutputDirectory, fluidName + ".patches.json");
            string seedJson = Path.Combine(options.OutputDirectory, fluidName + ".seed.json");
            var patchNode = new JsonObject();
            foreach (var kvp in patchPaths) patchNode[kvp.Key] = Path.GetFileName(kvp.Value);
            var rootNode = new JsonObject { ["Patches"] = patchNode, ["FluidSeedPoint"] = SeedArray(seed) };
            File.WriteAllText(patchesJson, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(seedJson, new JsonObject { ["FluidSeedPoint"] = SeedArray(seed) }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            MeshMeasurement m = MeshMetrics.Measure(written);
            float wetted = (float)patches.Where(kv => kv.Key != naming.Inlet && kv.Key != naming.Outlet).Sum(kv => kv.Value.Sum(t => (double)TriArea(t)));
            float dh = wetted > 0f ? 4f * m.Volume / wetted : 0f;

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
                Porosity: m.Volume / MathF.Max(1e-6f, RegionVolume(geometry)),
                Watertight: true)
            { Connectivity = connectivity };
        }

        private static JsonArray SeedArray(Vector3 p) => new(
            JsonValue.Create((double)p.X), JsonValue.Create((double)p.Y), JsonValue.Create((double)p.Z));

        private static float TriArea(StlTriangle t) => 0.5f * Vector3.Cross(t.B - t.A, t.C - t.A).Length();

        private static float RegionVolume(HeatExchangerGeometry geometry)
        {
            FinEnvelopeSpec env = geometry.Envelope;
            if (geometry.FlowRegionVolumeMm3 is float v && v > 0f) return v;
            return geometry.HasHeatedBase ? env.FlowRegionVolumeMm3 : EnvelopeTotalVolume(env);
        }

        private static float EnvelopeTotalVolume(FinEnvelopeSpec env)
            => env.IsBoxLike ? env.SizeMm.X * env.SizeMm.Y * env.SizeMm.Z : MathF.PI * env.OuterRadiusMm * env.OuterRadiusMm * env.LengthMm;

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

        // ------------------------------------------------------------------------------------------------
        // Boundary zones + manifest
        // ------------------------------------------------------------------------------------------------
        private static List<BoundaryZoneSpec> BuildBoundaryZones(
            HeatExchangerGeometry geometry, IReadOnlyList<FluidDomainResult> domains, bool dual, string solidPath, PatchNamingSpec naming)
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
                else if (env.IsCustom)
                {
                    Vector3 w = env.HeightAxis;
                    Vector3 centre = env.Center;
                    Vector3 origin = centre + (env.HeightBaseMm + 0.5f * env.BaseplateThicknessMm - Vector3.Dot(centre, w)) * w;
                    zones.Add(new BoundaryZoneSpec(
                        Name: "heated_baseplate",
                        Role: BoundaryZoneRole.Load,
                        Shape: BoundaryZoneShape.Box,
                        Origin: origin,
                        Axis: w,
                        SecondaryAxis: env.FlowDirection,
                        SizeMm: new Vector3(env.BoxExtentAlong(env.FlowDirection), env.BoxExtentAlong(Vector3.Cross(w, env.FlowDirection)), env.BaseplateThicknessMm)));
                }
                else
                {
                    if (env.HeatedSurface != HeatedSurfaceKind.Outer)
                        zones.Add(new BoundaryZoneSpec(
                            Name: "heated_core_wall",
                            Role: BoundaryZoneRole.Load,
                            Shape: BoundaryZoneShape.Cylinder,
                            Origin: env.Origin,
                            Axis: Vector3.UnitZ,
                            RadiusMm: env.CoreOuterRadiusMm,
                            InnerRadiusMm: env.Kind == EnvelopeKind.Annular ? env.InnerRadiusMm : 0f,
                            LengthMm: env.LengthMm));
                    if (env.HasOuterShell)
                        zones.Add(new BoundaryZoneSpec(
                            Name: "heated_shell_wall",
                            Role: BoundaryZoneRole.Load,
                            Shape: BoundaryZoneShape.Cylinder,
                            Origin: env.Origin,
                            Axis: Vector3.UnitZ,
                            RadiusMm: env.OuterRadiusMm,
                            InnerRadiusMm: env.ShellInnerRadiusMm,
                            LengthMm: env.LengthMm));
                }
            }

            foreach (FluidDomain d in geometry.Domains)
            {
                string prefix = dual ? $"fluid_{d.Name}_" : "fluid_";
                if (d.ExplicitPorts is { Count: > 0 })
                {
                    // explicit ports: the envelope faces are dummies — emit the exported port patches instead
                    FluidDomainResult dr = domains.First(x => x.Name == d.Name);
                    foreach ((string role, string patch) in new[] { ("inlet", naming.Inlet), ("outlet", naming.Outlet) })
                        if (dr.PatchStlPaths.TryGetValue(patch, out string? portPath))
                            zones.Add(new BoundaryZoneSpec(
                                Name: prefix + role,
                                Role: BoundaryZoneRole.FluidWall,
                                Shape: BoundaryZoneShape.PatchStl,
                                PatchStlPath: portPath));
                    continue;
                }
                zones.Add(FaceZone(prefix + "inlet", env, d.InletFace));
                zones.Add(FaceZone(prefix + "outlet", env, d.OutletFace));
            }

            zones.Add(new BoundaryZoneSpec(
                Name: "fin_pack_nondesign",
                Role: BoundaryZoneRole.NonDesign,
                Shape: BoundaryZoneShape.PatchStl,
                PatchStlPath: solidPath));

            foreach (FluidDomainResult dr in domains)
            {
                string wallPatch = dual ? naming.InterfaceWalls : naming.HeatedWalls;
                if (dr.PatchStlPaths.TryGetValue(wallPatch, out string? path))
                    zones.Add(new BoundaryZoneSpec(
                        Name: dual ? $"fluid_{dr.Name}_{wallPatch}" : $"fluid_{wallPatch}",
                        Role: BoundaryZoneRole.FluidWall,
                        Shape: BoundaryZoneShape.PatchStl,
                        PatchStlPath: path));
            }

            return zones;
        }

        private static BoundaryZoneSpec FaceZone(string name, FinEnvelopeSpec env, EnvelopeFace face)
        {
            Vector3 normal = FinEnvelopeSpec.FaceNormal(face);
            if (env.IsBoxLike)
            {
                Vector3 o = env.Origin, s = env.SizeMm;
                bool rect = env.IsRectangular;
                float zLo = rect ? env.WallSurfaceMm : o.Z;
                float zSpan = rect ? env.FreeHeightMm : s.Z;
                float zMid = zLo + 0.5f * zSpan;
                Vector3 origin = face switch
                {
                    EnvelopeFace.XMin => new Vector3(o.X, o.Y + 0.5f * s.Y, zMid),
                    EnvelopeFace.XMax => new Vector3(o.X + s.X, o.Y + 0.5f * s.Y, zMid),
                    EnvelopeFace.YMin => new Vector3(o.X + 0.5f * s.X, o.Y, zMid),
                    EnvelopeFace.YMax => new Vector3(o.X + 0.5f * s.X, o.Y + s.Y, zMid),
                    EnvelopeFace.ZMin => new Vector3(o.X + 0.5f * s.X, o.Y + 0.5f * s.Y, o.Z),
                    _ => new Vector3(o.X + 0.5f * s.X, o.Y + 0.5f * s.Y, o.Z + s.Z)
                };
                Vector3 size = face switch
                {
                    EnvelopeFace.XMin or EnvelopeFace.XMax => new Vector3(0f, s.Y, zSpan),
                    EnvelopeFace.YMin or EnvelopeFace.YMax => new Vector3(s.X, 0f, zSpan),
                    _ => new Vector3(s.X, s.Y, 0f)
                };
                return new BoundaryZoneSpec(name, BoundaryZoneRole.FluidWall, BoundaryZoneShape.Plane, origin, normal, SizeMm: size);
            }

            float z = face == EnvelopeFace.ZMin ? env.Origin.Z : env.Origin.Z + env.LengthMm;
            return new BoundaryZoneSpec(
                name, BoundaryZoneRole.FluidWall, BoundaryZoneShape.Ring,
                new Vector3(env.Origin.X, env.Origin.Y, z), normal,
                RadiusMm: env.ShellInnerRadiusMm, InnerRadiusMm: env.CoreOuterRadiusMm);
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
                ["BaseplateThicknessMm"] = env.BaseplateThicknessMm,
                ["BuildDirection"] = Vec(env.BuildDirection),
                ["FlowDirection"] = Vec(env.FlowDirection),
                ["HeatedSurface"] = env.HeatedSurface.ToString()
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
                    ["Porosity"] = d.Porosity,
                    ["InletOutletConnected"] = d.Connectivity?.InletOutletConnected,
                    ["TrappedVolumeFraction"] = d.Connectivity?.TrappedVolumeFraction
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
                    ["OverhangAreaFraction"] = r.OverhangAreaFraction,
                    ["HotColdLeakVoxels"] = r.HotColdLeakVoxels,
                    ["InletOutletConnected"] = r.InletOutletConnected,
                    ["TrappedFluidVolumeFraction"] = r.TrappedFluidVolumeFraction,
                    ["NominalMinWallMm"] = r.NominalMinWallMm,
                    ["NominalMinGapMm"] = float.IsNaN(r.NominalMinGapMm) ? null : r.NominalMinGapMm
                }
            };

            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), System.Text.Encoding.UTF8);
        }
    }
}
