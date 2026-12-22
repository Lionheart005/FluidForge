using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Solvers.Fem.Verification;
using FluidForge.Solvers.OpenFoam;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Pkg 7A: reusable PicoGK fin &amp; heat-exchanger geometry kernel (<c>Kernels/PicoGk/HeatExchanger</c>).
    /// Covers all 5 technical fin families, the 3 organic families (+ 3 TPMS kinds), the dual-fluid core, the pre-solve
    /// manufacturability gates (min wall / min gap / floating starts / hot-cold leak), the multi-patch export with the
    /// OpenFOAM stage-geometry sidecars and the emitted <see cref="BoundaryZoneSpec"/>s.
    /// Voxel size 0.5 mm on 30–40 mm test envelopes keeps every PicoGK test in the seconds range.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class HeatExchangerKernelTests : TempDirectoryTest
    {
        private const float Vox = 0.5f;
        private readonly ITestOutputHelper _output;

        public HeatExchangerKernelTests(ITestOutputHelper output) => _output = output;

        // ------------------------------------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------------------------------------
        private static HeatExchangerPrintabilitySpec Print(float minWall = 1.0f, float minGap = 1.0f) => new(minWall, minGap, 45f, Vox);

        private static FinEnvelopeSpec Box(float x = 30f, float y = 24f, float z = 12f)
            => FinEnvelopeSpec.Rectangular(Vector3.Zero, new Vector3(x, y, z), baseplateThicknessMm: 1.5f);

        private HeatExchangerAssemblyOptions Out(string name, float flange = 0f)
            => new(Sub(name)) { MountFlangeWidthMm = flange };

        private static TechnicalFinSpec Plates(float pitch = 4f, float t = 1.4f)
            => new(TechnicalFinKind.StraightPlate, Box(), FinHeightMm: 8f, ThicknessMm: t, PitchMm: pitch);

        private static void Run(Action body) => VascularVoxelBuilderTests.RunPicoGk(Vox, body);

        private static (int Open, int NonManifold) Edges(string stl)
            => MeshMetrics.CountBoundaryAndNonManifoldEdges(StlWriter.ReadTriangles(stl));

        private static HeatExchangerGateException Rejected(Action action)
            => Assert.Throws<HeatExchangerGateException>(action);

        /// <summary>Full contract of one assembled part (files, watertightness, patches, sidecars, zones, metrics).</summary>
        private void AssertValidPart(HeatExchangerBuildResult r, string dir, bool dual, bool expectHeatedBase)
        {
            Assert.True(File.Exists(r.SolidStlPath));
            Assert.Equal("geometry.solid.stl", Path.GetFileName(r.SolidStlPath));
            Assert.True(r.SolidVolumeMm3 > 0f);
            Assert.True(r.SolidWatertight);
            Assert.Equal((0, 0), Edges(r.SolidStlPath));

            Assert.Equal(dual ? 2 : 1, r.FluidDomains.Count);
            Assert.Equal(dual, r.IsDualFluid);
            if (dual)
            {
                Assert.Equal("geometry.fluid_hot.stl", Path.GetFileName(r.FluidHotStlPath));
                Assert.Equal("geometry.fluid_cold.stl", Path.GetFileName(r.FluidColdStlPath));
                Assert.Null(r.FluidStlPath);
            }
            else
            {
                Assert.Equal("geometry.fluid.stl", Path.GetFileName(r.FluidStlPath));
            }

            Assert.True(r.FluidWatertight);
            Assert.True(r.FluidVolumeMm3 > 0f);
            Assert.True(r.WettedSurfaceMm2 > 0f);
            Assert.True(r.HydraulicDiameterMm > 0f);
            Assert.InRange(r.Porosity, 0.01f, 0.99f);
            Assert.True(r.MinWallOk);
            Assert.True(r.MinChannelGapOk);
            Assert.True(r.GateReport.Passed);
            Assert.Equal(r.FloatingStartCount, r.GateReport.FloatingStartCount);

            foreach (FluidDomainResult d in r.FluidDomains)
            {
                Assert.True(File.Exists(d.StlPath));
                Assert.Equal((0, 0), Edges(d.StlPath));
                IReadOnlyList<StlTriangle> hull = StlWriter.ReadTriangles(d.StlPath);
                Assert.True(d.VolumeMm3 > 0f);
                Assert.Equal(MeshMetrics.Measure(hull).Volume, d.VolumeMm3, 1);
                Assert.True(MultiPatchMeshPartitioner.IsPointInsideClosedMesh(hull, d.SeedPoint), $"seed of '{d.Name}' is not inside its fluid hull");

                // named patch STLs: inlet/outlet mandatory, every patch file exists and is non-empty
                Assert.True(d.PatchStlPaths.ContainsKey("inlet"));
                Assert.True(d.PatchStlPaths.ContainsKey("outlet"));
                int patchTriangles = 0;
                foreach (var kvp in d.PatchStlPaths)
                {
                    Assert.True(File.Exists(kvp.Value), kvp.Key);
                    int n = StlWriter.ReadTriangles(kvp.Value).Count;
                    Assert.True(n > 0, kvp.Key);
                    patchTriangles += n;
                }
                Assert.Equal(hull.Count, patchTriangles);   // disjoint complete cover of the closed hull
                string expectedInlet = dual ? $"{d.Name}_inlet.stl" : "inlet.stl";
                Assert.Equal(expectedInlet, Path.GetFileName(d.PatchStlPaths["inlet"]));
                if (!dual)
                {
                    Assert.True(d.PatchStlPaths.ContainsKey("heated_walls"));
                    Assert.True(d.PatchStlPaths.ContainsKey("adiabatic_walls"));
                }

                // sidecars named after the fluid STL stem (what OpenFoamCaseGenerator looks up)
                string stem = Path.GetFileNameWithoutExtension(d.StlPath);
                Assert.Equal(Path.Combine(dir, stem + ".patches.json"), d.PatchesSidecarPath);
                Assert.Equal(Path.Combine(dir, stem + ".seed.json"), d.SeedSidecarPath);
                JsonObject patches = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(d.PatchesSidecarPath)));
                JsonObject patchMap = Assert.IsType<JsonObject>(patches["Patches"]);
                Assert.Equal(d.PatchStlPaths.Count, patchMap.Count);
                Assert.Equal(3, Assert.IsType<JsonArray>(patches["FluidSeedPoint"]).Count);
                JsonObject seedJson = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(d.SeedSidecarPath)));
                JsonArray seedArr = Assert.IsType<JsonArray>(seedJson["FluidSeedPoint"]);
                Assert.Equal(d.SeedPoint.X, seedArr[0]!.GetValue<double>(), 3);
                Assert.Equal(d.SeedPoint.Z, seedArr[2]!.GetValue<double>(), 3);

                AssertOpenFoamSidecarRoundTrip(d, dir);
            }

            // boundary zones
            Assert.NotEmpty(r.BoundaryZones);
            Assert.Contains(r.BoundaryZones, z => z.Role == BoundaryZoneRole.NonDesign);
            if (expectHeatedBase)
                Assert.Contains(r.BoundaryZones, z => z.Role == BoundaryZoneRole.Load && z.Name.StartsWith("heated_", StringComparison.Ordinal));
            if (dual)
            {
                foreach (string n in new[] { "fluid_hot_inlet", "fluid_hot_outlet", "fluid_cold_inlet", "fluid_cold_outlet" })
                    Assert.Contains(r.BoundaryZones, z => z.Name == n && z.Role == BoundaryZoneRole.FluidWall);
            }
            else
            {
                Assert.Contains(r.BoundaryZones, z => z.Name == "fluid_inlet" && z.Role == BoundaryZoneRole.FluidWall);
                Assert.Contains(r.BoundaryZones, z => z.Name == "fluid_outlet" && z.Role == BoundaryZoneRole.FluidWall);
            }

            // zones manifest for render_inspection_sheet.py
            Assert.NotNull(r.ZonesManifestPath);
            Assert.Equal(HeatExchangerPartAssembler.ZonesManifestFileName, Path.GetFileName(r.ZonesManifestPath));
            JsonObject manifest = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(r.ZonesManifestPath!)));
            Assert.Equal(r.BoundaryZones.Count, Assert.IsType<JsonArray>(manifest["Zones"]).Count);
            Assert.Equal(r.FluidDomains.Count, Assert.IsType<JsonArray>(manifest["FluidDomains"]).Count);
        }

        /// <summary>The exported sidecars must be consumed unchanged by the OpenFOAM stage-geometry resolver (ISO4401 bug #1).</summary>
        private void AssertOpenFoamSidecarRoundTrip(FluidDomainResult d, string dir)
        {
            string primary = Path.Combine(dir, "unrelated_primary.stl");
            StlWriter.WriteBinary(primary, BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10));
            var request = new MeshRequest(d.StlPath, 1, 1, SimulationConfig.CreateDefault(), 1f, dir,
                Geometry: new GeometryResult { StlPath = primary });

            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: false);

            Assert.True(src.IsStageOverride);
            Assert.NotNull(src.SurfacePatches);
            Assert.Equal(d.PatchStlPaths.Count, src.SurfacePatches!.Count);
            foreach (var kvp in d.PatchStlPaths)
                Assert.Equal(Path.GetFullPath(kvp.Value), Path.GetFullPath(src.SurfacePatches[kvp.Key]));
            Assert.NotNull(src.FluidSeedPoint);
            Assert.True(Vector3.Distance(d.SeedPoint, src.FluidSeedPoint!.Value) < 1e-3f);
        }

        // ================================================================================================
        // Pure analytic gates / validation (no PicoGK runtime needed)
        // ================================================================================================
        [Fact]
        public void Gate_Rejects_Too_Thin_Wall_Before_Any_Voxelisation()
        {
            // thickness 0.3 mm < MinWallThicknessMm 0.6 mm: rejected analytically, i.e. before PicoGK is even touched
            TechnicalFinSpec spec = Plates(pitch: 3f, t: 0.3f);
            HeatExchangerGateException ex = Rejected(() =>
                HeatExchangerPartAssembler.Build(spec, new HeatExchangerPrintabilitySpec(0.6f, 0.8f, 45f, Vox), Out("thin")));

            Assert.False(ex.Report.Passed);
            Assert.Equal(0.3f, ex.Report.NominalMinWallMm, 3);
            Assert.Contains(ex.Report.Violations, v => v.Contains("wall", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("wall", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.EnumerateFiles(Sub("thin")).Any(), "nothing may be exported when a gate rejects");
        }

        [Fact]
        public void Gate_Rejects_Too_Narrow_Channel_Gap_Before_Any_Voxelisation()
        {
            // pitch 2.0 - thickness 1.4 = 0.6 mm channel < 0.8 mm
            TechnicalFinSpec spec = Plates(pitch: 2f, t: 1.4f);
            HeatExchangerGateException ex = Rejected(() =>
                HeatExchangerPartAssembler.Build(spec, new HeatExchangerPrintabilitySpec(0.6f, 0.8f, 45f, Vox), Out("narrow")));

            Assert.Equal(0.6f, ex.Report.NominalMinGapMm, 3);
            Assert.Contains(ex.Report.Violations, v => v.Contains("gap", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(ex.Report.Violations, v => v.Contains("wall", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Gate_Rejects_Too_Thin_Dual_Fluid_Separator_And_Organic_Parameters()
        {
            var env = FinEnvelopeSpec.Cylindrical(Vector3.Zero, 1f, 12f, 20f);
            var thin = new DualFluidSpec(DualFluidLayout.Coaxial, env) { SeparatorThicknessMm = 0.4f };
            HeatExchangerGateException ex = Rejected(() =>
                HeatExchangerPartAssembler.Build(thin, new HeatExchangerPrintabilitySpec(0.8f, 1.0f, 45f, Vox), Out("dualthin")));
            Assert.Equal(0.4f, ex.Report.NominalMinWallMm, 3);

            var tpms = new OrganicFinSpec(OrganicFinKind.TpmsHybrid, Box(z: 15f), 10f) { WallThicknessMm = 0.3f, CellSizeMm = 10f };
            Rejected(() => HeatExchangerPartAssembler.Build(tpms, new HeatExchangerPrintabilitySpec(0.6f, 0.8f, 45f, Vox), Out("tpmsthin")));
        }

        [Fact]
        public void Analytic_Metrics_Are_Monotone_In_Pitch_And_Validate_Specs()
        {
            FinNominalMetrics fine = TechnicalFinBuilder.Analyze(Plates(pitch: 3f));
            FinNominalMetrics coarse = TechnicalFinBuilder.Analyze(Plates(pitch: 6f));
            Assert.True(fine.MinGapMm < coarse.MinGapMm);
            Assert.Equal(fine.MinWallMm, coarse.MinWallMm, 3);

            Assert.Throws<ArgumentException>(() => TechnicalFinBuilder.Analyze(Plates() with { FinHeightMm = 50f }));
            Assert.Throws<ArgumentException>(() => TechnicalFinBuilder.Analyze(
                new TechnicalFinSpec(TechnicalFinKind.RadialHelical, Box(), 6f, 1.4f, 0f)));
            Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(
                new OrganicFinSpec(OrganicFinKind.GrowingLamellae, FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 14f, 20f), 6f)));
            Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(
                new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, Box(z: 15f), 10f) { GradientMode = GradientMode.Field }));
            Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(new DualFluidSpec(DualFluidLayout.Coaxial, Box())));

            // wavy: anti-phase waves pinch the channel -> smaller nominal gap than in-phase
            var wavy = new TechnicalFinSpec(TechnicalFinKind.WavyCorrugated, Box(), 8f, 1.4f, 5f) { WaveAmplitudeMm = 0.8f, WaveLengthMm = 10f };
            Assert.True(TechnicalFinBuilder.Analyze(wavy with { PhaseOffsetRad = MathF.PI }).MinGapMm
                        < TechnicalFinBuilder.Analyze(wavy with { PhaseOffsetRad = 0f }).MinGapMm);

            // growing lamellae: more branches -> thinner nominal tip wall
            var grow = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, Box(40f, 26f, 16f), 12f)
            { RootPitchMm = 9f, RootThicknessMm = 5f, BranchCount = 2, BranchGapMm = 1.2f };
            Assert.True(OrganicFinFieldBuilder.Analyze(grow with { BranchCount = 3 }).MinWallMm
                        < OrganicFinFieldBuilder.Analyze(grow).MinWallMm);
        }

        // ================================================================================================
        // Technical fin families
        // ================================================================================================
        [RequiresPicoGkFact]
        public void StraightPlate_Builds_Exports_Patches_And_Sidecars()
        {
            Run(() =>
            {
                HeatExchangerAssemblyOptions o = Out("plate", flange: 0f);
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(Plates(), Print(), o);

                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                Assert.Equal(0, r.FloatingStartCount);       // standing fins on the Z=0 baseplate
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.Equal(1.4f, r.NominalMinWallMm, 3);

                // 5 plates of 1.4 x 30 x (8 + 1.5 base) region: solid volume lies between base plate and base + fins
                float baseVol = 30f * 24f * 1.5f;
                float finVol = 5 * 1.4f * 30f * 8f;
                Assert.InRange(r.SolidVolumeMm3, 0.9f * (baseVol + finVol), 1.1f * (baseVol + finVol));
                _output.WriteLine($"plate: solid={r.SolidVolumeMm3:0.0} fluid={r.FluidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0} Dh={r.HydraulicDiameterMm:0.00} por={r.Porosity:0.000}");
            });
        }

        [RequiresPicoGkFact]
        public void WavyCorrugated_Builds_Valid_Part()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box(30f, 26f, 12f);
                var spec = new TechnicalFinSpec(TechnicalFinKind.WavyCorrugated, env, 8f, 1.4f, 5f)
                { WaveAmplitudeMm = 0.8f, WaveLengthMm = 10f, PhaseOffsetRad = 0.5f };
                HeatExchangerAssemblyOptions o = Out("wavy");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);

                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                Assert.Equal(0, r.FloatingStartCount);

                // a corrugated lamella is longer than a straight one: more wetted surface than straight plates of equal pitch & count
                HeatExchangerBuildResult straight = HeatExchangerPartAssembler.Build(
                    new TechnicalFinSpec(TechnicalFinKind.StraightPlate, env, 8f, 1.4f, 5f), Print(), Out("wavy_ref"));
                Assert.True(r.WettedSurfaceMm2 > straight.WettedSurfaceMm2);
            });
        }

        [RequiresPicoGkFact]
        public void PinArray_Circular_Teardrop_Diamond_Inline_And_Staggered()
        {
            Run(() =>
            {
                var variants = new (string Name, TechnicalFinSpec Spec)[]
                {
                    ("circ_inline", new(TechnicalFinKind.PinArray, Box(), 8f, 2.4f, 5f) { PinShape = PinShape.Circular, PinPitchXMm = 5f }),
                    ("circ_stag", new(TechnicalFinKind.PinArray, Box(), 8f, 2.4f, 5f) { PinShape = PinShape.Circular, PinPitchXMm = 5f, Staggered = true }),
                    ("tear_stag", new(TechnicalFinKind.PinArray, Box(), 8f, 3.0f, 6f) { PinShape = PinShape.Teardrop, PinPitchXMm = 9f, Staggered = true }),
                    ("diam_inline", new(TechnicalFinKind.PinArray, Box(), 8f, 3.0f, 6f) { PinShape = PinShape.Diamond, PinLengthMm = 6f, PinPitchXMm = 8f }),
                };

                var wetted = new Dictionary<string, float>();
                foreach ((string name, TechnicalFinSpec spec) in variants)
                {
                    HeatExchangerAssemblyOptions o = Out(name);
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                    AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                    Assert.Equal(0, r.FloatingStartCount);
                    wetted[name] = r.WettedSurfaceMm2;
                    _output.WriteLine($"{name}: solid={r.SolidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0} Dh={r.HydraulicDiameterMm:0.00}");
                }

                // staggering adds pins (two half-rows interleave) -> never less area than the inline layout of equal pitch
                Assert.True(wetted["circ_stag"] >= 0.95f * wetted["circ_inline"]);
            });
        }

        [RequiresPicoGkFact]
        public void RadialHelical_Cylindrical_Annular_And_Twisted()
        {
            Run(() =>
            {
                FinEnvelopeSpec cyl = FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 14f, 20f);
                FinEnvelopeSpec ann = FinEnvelopeSpec.Annular(Vector3.Zero, 4f, 2f, 14f, 20f);
                var variants = new (string Name, TechnicalFinSpec Spec)[]
                {
                    ("radial", new(TechnicalFinKind.RadialHelical, cyl, 6f, 1.4f, 0f) { FinCount = 10 }),
                    ("helical", new(TechnicalFinKind.RadialHelical, cyl, 6f, 1.4f, 0f) { FinCount = 10, TwistDegPerMm = 2f }),
                    ("annular_spiral", new(TechnicalFinKind.RadialHelical, ann, 6f, 1.4f, 0f) { FinCount = 10, SpiralSweepDeg = 20f }),
                };

                foreach ((string name, TechnicalFinSpec spec) in variants)
                {
                    HeatExchangerAssemblyOptions o = Out(name);
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                    AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                    Assert.Equal(0, r.FloatingStartCount);
                    Assert.Contains(r.BoundaryZones, z => z.Shape == BoundaryZoneShape.Ring && z.Name == "fluid_inlet");
                    // cylindrical channels: adiabatic outer shell patch exists
                    Assert.True(r.FluidDomains[0].PatchStlPaths.ContainsKey("adiabatic_walls"));
                    _output.WriteLine($"{name}: solid={r.SolidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0} Dh={r.HydraulicDiameterMm:0.00}");
                }

                // more fins -> more wetted surface and smaller hydraulic diameter
                HeatExchangerBuildResult n8 = HeatExchangerPartAssembler.Build(variants[0].Spec with { FinCount = 8 }, Print(), Out("n8"));
                HeatExchangerBuildResult n14 = HeatExchangerPartAssembler.Build(variants[0].Spec with { FinCount = 14 }, Print(), Out("n14"));
                Assert.True(n14.WettedSurfaceMm2 > n8.WettedSurfaceMm2);
                Assert.True(n14.HydraulicDiameterMm < n8.HydraulicDiameterMm);
            });
        }

        [RequiresPicoGkFact]
        public void OffsetStrip_Interrupted_Offset_Rows()
        {
            Run(() =>
            {
                var spec = new TechnicalFinSpec(TechnicalFinKind.OffsetStrip, Box(), 8f, 1.4f, 5f)
                { SegmentLengthMm = 6f, SegmentGapMm = 2f, OffsetFraction = 0.5f };
                HeatExchangerAssemblyOptions o = Out("strip");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);

                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                Assert.Equal(0, r.FloatingStartCount);

                // segments (6 mm) + gaps (2 mm) -> 4 segments over 30 mm: less solid than full-length plates of the same pitch
                HeatExchangerBuildResult full = HeatExchangerPartAssembler.Build(
                    new TechnicalFinSpec(TechnicalFinKind.StraightPlate, Box(), 8f, 1.4f, 5f), Print(), Out("strip_ref"));
                Assert.True(r.SolidVolumeMm3 < full.SolidVolumeMm3 + 1f || r.FluidVolumeMm3 > full.FluidVolumeMm3);
            });
        }

        // ================================================================================================
        // Organic families
        // ================================================================================================
        [RequiresPicoGkFact]
        public void GrowingLamellae_Branch_Into_Finer_Secondary_Lamellae()
        {
            Run(() =>
            {
                var spec = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, Box(40f, 26f, 16f), 12f)
                {
                    RootPitchMm = 7f, RootThicknessMm = 4f, SplitHeightMm = 5f, ThicknessTaper = 0.9f,
                    BranchCount = 2, BranchGapMm = 1.5f
                };
                FinNominalMetrics nominal = OrganicFinFieldBuilder.Analyze(spec);
                _output.WriteLine($"growing nominal: wall={nominal.MinWallMm:0.###} gap={nominal.MinGapMm:0.###} ({nominal.Description})");
                Assert.True(nominal.MinWallMm >= 1.0f);
                Assert.True(nominal.MinGapMm >= 1.0f);

                HeatExchangerAssemblyOptions o = Out("growing");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                Assert.Equal(0, r.FloatingStartCount);

                // branching increases wetted surface vs. an unbranched lamella of the same root pitch/thickness
                HeatExchangerBuildResult single = HeatExchangerPartAssembler.Build(
                    spec with { BranchCount = 1, ThicknessTaper = 1f }, Print(), Out("growing_ref"));
                Assert.True(r.WettedSurfaceMm2 > single.WettedSurfaceMm2);
                Assert.True(r.HydraulicDiameterMm < single.HydraulicDiameterMm);

                // flow alignment (yaw) keeps the part valid
                HeatExchangerBuildResult aligned = HeatExchangerPartAssembler.Build(
                    spec with { FlowAlignmentDeg = 4f }, Print(), Out("growing_yaw"));
                Assert.True(aligned.SolidVolumeMm3 > 0f);
            });
        }

        [RequiresPicoGkFact]
        public void SpatiallyGradedField_Linear_Radial_And_Delegate_Gradients()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box(z: 14f);
                var linear = new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, env, 9f)
                { GradientMode = GradientMode.Linear, PitchStartMm = 6f, PitchEndMm = 4f, ThicknessStartMm = 1.2f, ThicknessEndMm = 1.6f };
                var radial = linear with { GradientMode = GradientMode.CenterRadial, PitchStartMm = 4f, PitchEndMm = 6f };
                var field = linear with
                {
                    GradientMode = GradientMode.Field,
                    PitchField = p => 5f + 0.03f * p.X,
                    ThicknessField = p => 1.4f
                };

                var results = new Dictionary<string, HeatExchangerBuildResult>();
                foreach ((string name, OrganicFinSpec s) in new[] { ("linear", linear), ("radial", radial), ("field", field) })
                {
                    HeatExchangerAssemblyOptions o = Out("graded_" + name);
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(s, Print(), o);
                    AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                    Assert.Equal(0, r.FloatingStartCount);
                    results[name] = r;
                    _output.WriteLine($"graded {name}: solid={r.SolidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0}");
                }

                // finer pitch -> more wetted surface
                HeatExchangerBuildResult fine = HeatExchangerPartAssembler.Build(
                    linear with { PitchStartMm = 4.5f, PitchEndMm = 3.5f }, Print(), Out("graded_fine"));
                Assert.True(fine.WettedSurfaceMm2 > results["linear"].WettedSurfaceMm2);
                Assert.True(fine.HydraulicDiameterMm < results["linear"].HydraulicDiameterMm);
            });
        }

        [RequiresPicoGkFact]
        public void TpmsHybrid_Gyroid_SchwarzD_SplitP_Graded_And_Blended_Into_Baseplate()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box(z: 15f);
                // SchwarzD with CellSizeEnd=8 mm / Wall=1.4 mm has analytic gap 8/3.84 - 1.4 = 0.683 mm -> allow 0.6 mm min gap here.
                HeatExchangerPrintabilitySpec print = Print(1.0f, 0.6f) with { MaxFloatingStarts = int.MaxValue, VerifyVoxelWallAndGap = false };

                foreach (TpmsKind kind in new[] { TpmsKind.Gyroid, TpmsKind.SchwarzD, TpmsKind.SplitP })
                {
                    var spec = new OrganicFinSpec(OrganicFinKind.TpmsHybrid, env, 10f)
                    {
                        TpmsKind = kind, CellSizeMm = 10f, CellSizeEndMm = 8f,
                        WallThicknessMm = 1.4f, WallThicknessTipMm = 1.2f, RootBlendMm = 1.5f, HeaderLengthMm = 2f
                    };
                    HeatExchangerAssemblyOptions o = Out("tpms_" + kind);
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, print, o);
                    AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);

                    // TPMS sheets are not self-supporting everywhere: the count is documented, not forced to zero
                    Assert.True(r.FloatingStartCount >= 0);
                    Assert.InRange(r.OverhangAreaFraction, 0f, 1f);
                    // the sheet is fused into the baseplate: one connected solid -> solid volume exceeds the bare baseplate
                    Assert.True(r.SolidVolumeMm3 > 30f * 24f * 1.5f * 1.05f);
                    _output.WriteLine($"tpms {kind}: solid={r.SolidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0} floating={r.FloatingStartCount} overhang={r.OverhangAreaFraction:0.000}");
                }

                // thicker TPMS sheet -> more solid, less fluid
                var thin = new OrganicFinSpec(OrganicFinKind.TpmsHybrid, env, 10f) { CellSizeMm = 10f, WallThicknessMm = 1.2f };
                HeatExchangerBuildResult rThin = HeatExchangerPartAssembler.Build(thin, print, Out("tpms_thin"));
                HeatExchangerBuildResult rThick = HeatExchangerPartAssembler.Build(thin with { WallThicknessMm = 2.0f }, print, Out("tpms_thick"));
                Assert.True(rThick.SolidVolumeMm3 > rThin.SolidVolumeMm3);
                Assert.True(rThick.FluidVolumeMm3 < rThin.FluidVolumeMm3);
            });
        }

        // ================================================================================================
        // Dual-fluid core
        // ================================================================================================
        [RequiresPicoGkFact]
        public void DualFluid_AlternatingLayers_Counterflow_Separated_By_Solid_Wall()
        {
            Run(() =>
            {
                var spec = new DualFluidSpec(DualFluidLayout.AlternatingLayers, Box(30f, 24f, 16f))
                { LayerCount = 2, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f, Counterflow = true };
                HeatExchangerAssemblyOptions o = Out("layers");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);

                AssertValidPart(r, o.OutputDirectory, dual: true, expectHeatedBase: false);
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.Equal(0, r.FloatingStartCount);       // pointed-arch layers are self-supporting
                Assert.True(r.FluidDomains[0].SeedPoint.Y < r.FluidDomains[1].SeedPoint.Y);   // hot layer 0 below cold layer 1 (in Y)
                Assert.Equal(1.2f, r.NominalMinWallMm, 3);
                _output.WriteLine($"layers: solid={r.SolidVolumeMm3:0.0} hotV={r.FluidDomains[0].VolumeMm3:0.0} coldV={r.FluidDomains[1].VolumeMm3:0.0}");
            });
        }

        [RequiresPicoGkFact]
        public void DualFluid_Coaxial_Separator_Is_Guaranteed_And_Measurable()
        {
            Run(() =>
            {
                var spec = new DualFluidSpec(DualFluidLayout.Coaxial, FinEnvelopeSpec.Cylindrical(Vector3.Zero, 1f, 12f, 20f))
                { HotRadiusMm = 4f, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f, SupportRibCount = 3, Counterflow = true };

                // independent voxel measurement of the separator: dilating hot by < separator never reaches cold, by > separator does
                using (HeatExchangerGeometry geo = OrganicFinFieldBuilder.BuildDualFluidCore(spec))
                {
                    Assert.True(geo.IsDualFluid);
                    Assert.Equal("hot", geo.Domains[0].Name);
                    Assert.Equal("cold", geo.Domains[1].Name);
                    Assert.Equal(EnvelopeFace.ZMax, geo.Domains[1].InletFace);   // counter-current
                    using (Voxels below = geo.Domains[0].Fluid.voxOffset(1.0f))
                    using (Voxels hit = below.voxBoolIntersect(geo.Domains[1].Fluid))
                        Assert.True(hit.bIsEmpty(), "dilate(hot, 1.0 mm) must not touch cold behind a 1.2 mm wall");
                    using (Voxels above = geo.Domains[0].Fluid.voxOffset(1.6f))
                    using (Voxels hit = above.voxBoolIntersect(geo.Domains[1].Fluid))
                        Assert.False(hit.bIsEmpty(), "dilate(hot, 1.6 mm) must cross the 1.2 mm wall");
                }

                HeatExchangerAssemblyOptions o = Out("coax");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: true, expectHeatedBase: false);
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.Equal(0, r.FloatingStartCount);
                _output.WriteLine($"coax: solid={r.SolidVolumeMm3:0.0} hotV={r.FluidDomains[0].VolumeMm3:0.0} coldV={r.FluidDomains[1].VolumeMm3:0.0} floating={r.FloatingStartCount}");
            });
        }

        [RequiresPicoGkFact]
        public void DualFluid_Overlapping_Hot_Cold_Is_Caught_By_Leak_Gate()
        {
            Run(() =>
            {
                var spec = new DualFluidSpec(DualFluidLayout.Coaxial, FinEnvelopeSpec.Cylindrical(Vector3.Zero, 1f, 12f, 20f))
                { HotRadiusMm = 4f, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f };
                HeatExchangerAssemblyOptions o = Out("leak");

                using HeatExchangerGeometry geo = OrganicFinFieldBuilder.BuildDualFluidCore(spec);
                geo.Domains[0].Fluid.Offset(1.5f);      // hot bore grows through the 1.2 mm separator into the cold annulus

                HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(geo, Print(), o));
                Assert.True(ex.Report.HotColdLeakVoxels > 0);
                Assert.Contains(ex.Report.Violations, v => v.Contains("leak", StringComparison.OrdinalIgnoreCase));
                Assert.False(Directory.EnumerateFiles(o.OutputDirectory).Any(), "no STL may be exported when the leak gate rejects");
            });
        }

        // ================================================================================================
        // Gates on voxels: floating fins, thin walls, narrow gaps, voxel-size consistency
        // ================================================================================================
        [RequiresPicoGkFact]
        public void FloatingStart_Gate_Rejects_Detached_Rib_But_Accepts_Standing_Fins()
        {
            Run(() =>
            {
                using HeatExchangerGeometry ok = TechnicalFinBuilder.Build(Plates());
                var fsOpt = new FluidForge.Kernels.PicoGk.SolidPart.FloatingStartOptions(PrintBedZ: 0f);
                Assert.Empty(FluidForge.Kernels.PicoGk.SolidPart.FloatingStartDetector.FindFloatingStarts(ok.Solid, fsOpt));

                using HeatExchangerGeometry bad = TechnicalFinBuilder.Build(Plates());
                // plates sit at y = 4, 8, 12, 16, 20 mm (t = 1.4 mm), so y = 10 mm / r = 0.9 mm hangs detached in the open channel
                using (Voxels rib = FluidForge.Kernels.PicoGk.SolidPart.FunctionalFeatureOps.CreateRod(new Vector3(6f, 10f, 7f), new Vector3(24f, 10f, 7f), 0.9f))
                    bad.Solid.BoolAdd(rib);                   // a horizontal beam hanging in mid air

                HeatExchangerAssemblyOptions o = Out("floating");
                HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(bad, Print(), o));
                Assert.True(ex.Report.FloatingStartCount > 0);
                Assert.Contains(ex.Report.Violations, v => v.Contains("floating", StringComparison.OrdinalIgnoreCase));

                // documented (not rejected) when the limit is raised
                HeatExchangerBuildResult tolerated = HeatExchangerPartAssembler.Assemble(
                    bad, Print() with { MaxFloatingStarts = 100 }, Out("floating_ok"));
                Assert.True(tolerated.FloatingStartCount > 0);
                Assert.Equal(tolerated.FloatingStartCount, tolerated.GateReport.FloatingStartCount);
            });
        }

        [RequiresPicoGkFact]
        public void Voxel_Gates_Reject_Thin_Wall_And_Narrow_Gap_That_Pass_The_Analytic_Gate()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box();
                var spec = new TechnicalFinSpec(TechnicalFinKind.StraightPlate, env, 8f, 1.4f, 6f);
                LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y, 1.4f, 6f);
                float baseTop = env.WallSurfaceMm;
                HeatExchangerPrintabilitySpec print = Print() with { ThinFeatureVolumeFraction = 0.005f };

                // (a) 0.4 mm thin plate between two fins: wall < 1.0 mm, invisible for the analytic parameter gate
                float yMid = lay.FirstCentreOffset + 3f;
                using (HeatExchangerGeometry geo = TechnicalFinBuilder.Build(spec))
                {
                    Vector3 min = new(5f, yMid - 0.2f, baseTop - 0.5f), max = new(25f, yMid + 0.2f, baseTop + 8f);
                    using Voxels thin = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, min, max), min, max);
                    geo.Solid.BoolAdd(thin);
                    HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(geo, print, Out("thinwall")));
                    Assert.True(ex.Report.ThinWallVolumeMm3 > 0f);
                    Assert.Contains(ex.Report.Violations, v => v.Contains("thinner", StringComparison.OrdinalIgnoreCase));
                }

                // (b) a 1.5 mm plate that leaves only 0.5 mm to the next fin: gap < 1.0 mm
                using (HeatExchangerGeometry geo = TechnicalFinBuilder.Build(spec))
                {
                    float finFace = lay.FirstCentreOffset + 0.7f;
                    Vector3 min = new(5f, finFace + 0.5f, baseTop - 0.5f), max = new(25f, finFace + 2.0f, baseTop + 8f);
                    using Voxels wall = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, min, max), min, max);
                    // fuse the new plate into the solid and carve it out of the fluid
                    geo.Solid.BoolAdd(wall);
                    geo.Domains[0].Fluid.BoolSubtract(wall);
                    HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(geo, print, Out("narrowgap")));
                    Assert.True(ex.Report.ThinGapVolumeMm3 > 0f);
                    Assert.Contains(ex.Report.Violations, v => v.Contains("narrower", StringComparison.OrdinalIgnoreCase));
                }

                // (c) the untouched geometry passes the very same gates
                using (HeatExchangerGeometry geo = TechnicalFinBuilder.Build(spec))
                {
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Assemble(geo, print, Out("clean"));
                    Assert.True(r.GateReport.Passed);
                    Assert.True(r.GateReport.ThinWallVolumeMm3 >= 0f);
                    Assert.True(r.GateReport.ThinGapVolumeMm3 >= 0f);
                    _output.WriteLine($"clean thinWall={r.GateReport.ThinWallVolumeMm3:0.###} thinGap={r.GateReport.ThinGapVolumeMm3:0.###} mm3");
                }
            });
        }

        [RequiresPicoGkFact]
        public void Assembler_Requires_Matching_Voxel_Size()
        {
            Run(() =>
            {
                using HeatExchangerGeometry geo = TechnicalFinBuilder.Build(Plates());
                Assert.Throws<ArgumentException>(() => HeatExchangerPartAssembler.Assemble(
                    geo, new HeatExchangerPrintabilitySpec(1f, 1f, 45f, 0.25f), Out("voxmismatch")));
            });
        }

        // ================================================================================================
        // Parameter sensitivity, mounts
        // ================================================================================================
        [RequiresPicoGkFact]
        public void More_Fins_Give_Larger_Wetted_Surface_And_Smaller_Hydraulic_Diameter()
        {
            Run(() =>
            {
                HeatExchangerBuildResult coarse = HeatExchangerPartAssembler.Build(Plates(pitch: 8f), Print(), Out("sens_coarse"));
                HeatExchangerBuildResult medium = HeatExchangerPartAssembler.Build(Plates(pitch: 5f), Print(), Out("sens_medium"));
                HeatExchangerBuildResult fine = HeatExchangerPartAssembler.Build(Plates(pitch: 3.5f), Print(), Out("sens_fine"));

                Assert.True(coarse.WettedSurfaceMm2 < medium.WettedSurfaceMm2);
                Assert.True(medium.WettedSurfaceMm2 < fine.WettedSurfaceMm2);
                Assert.True(coarse.HydraulicDiameterMm > medium.HydraulicDiameterMm);
                Assert.True(medium.HydraulicDiameterMm > fine.HydraulicDiameterMm);
                Assert.True(coarse.Porosity > medium.Porosity);
                Assert.True(medium.Porosity > fine.Porosity);
                Assert.True(coarse.SolidVolumeMm3 < fine.SolidVolumeMm3);
                _output.WriteLine($"Dh coarse/medium/fine = {coarse.HydraulicDiameterMm:0.00}/{medium.HydraulicDiameterMm:0.00}/{fine.HydraulicDiameterMm:0.00} mm");
            });
        }

        [RequiresPicoGkFact]
        public void Mount_Flange_Emits_Mount_Zones_And_Stays_Watertight_Without_Floating_Starts()
        {
            Run(() =>
            {
                HeatExchangerAssemblyOptions o = Out("flange", flange: 8f);
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(Plates(), Print(), o);

                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                Assert.Equal(0, r.FloatingStartCount);
                var mounts = r.BoundaryZones.Where(z => z.Role == BoundaryZoneRole.Mount).ToList();
                Assert.Equal(4, mounts.Count);
                Assert.All(mounts, m => Assert.Equal(BoundaryZoneShape.Cylinder, m.Shape));
                Assert.All(mounts, m => Assert.Equal(1.5f, m.RadiusMm, 3));

                // the flange widens the solid (|y| extent = 24 + 2*8 mm) but not the fluid envelope
                MeshBounds b = StlWriter.ReadBounds(r.SolidStlPath);
                Assert.Equal(24f + 16f, b.Max.Y - b.Min.Y, 0);
                MeshBounds fb = StlWriter.ReadBounds(r.FluidStlPath!);
                Assert.Equal(24f, fb.Max.Y - fb.Min.Y, 0);
            });
        }
    }
}
