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
            // Stufe 3: organic families run in every envelope kind; invalid branching depth is still rejected
            Assert.True(OrganicFinFieldBuilder.Analyze(
                new OrganicFinSpec(OrganicFinKind.GrowingLamellae, FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 14f, 20f), 6f)).MinWallMm > 0f);
            Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(
                new OrganicFinSpec(OrganicFinKind.GrowingLamellae, Box(40f, 26f, 16f), 12f) { BranchLevels = 4 }));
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
                // REAL printability gates: 0 floating starts, voxel wall/gap verification, default 5 % overhang limit, inlet->outlet connectivity
                HeatExchangerPrintabilitySpec print = Print(1.0f, 0.6f);
                Assert.Equal(0, print.MaxFloatingStarts);
                Assert.True(print.VerifyVoxelWallAndGap);
                Assert.Equal(0.05f, print.MaxOverhangAreaFraction);
                Assert.True(print.RequireInletOutletConnectivity);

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

                    Assert.Equal(0, r.FloatingStartCount);
                    Assert.InRange(r.OverhangAreaFraction, 0f, 0.05f);
                    Assert.True(r.GateReport.ThinWallCheckExecuted);   // 1.0 mm wall = 2 voxels -> resolvable (0.6 mm gap is not: sentinel + warning)
                    Assert.False(r.GateReport.ThinGapCheckExecuted);
                    Assert.Equal(-1f, r.GateReport.ThinGapVolumeMm3);
                    Assert.True(r.InletOutletConnected);
                    Assert.True(r.TrappedFluidVolumeFraction <= 0.005f);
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

        // ================================================================================================
        // Stufe 2 — printability by design: connectivity / trapped powder, overhang default, gap sentinel, port rim strips
        // ================================================================================================
        private static double Area(StlTriangle t) => 0.5 * Vector3.Cross(t.B - t.A, t.C - t.A).Length();

        private static Vector3 Centroid(StlTriangle t) => (t.A + t.B + t.C) / 3f;

        private static List<StlTriangle> Inverted(IEnumerable<StlTriangle> tris) => tris.Select(t => new StlTriangle(t.A, t.C, t.B)).ToList();

        [Fact]
        public void FluidConnectivityAnalyzer_Exact_Shells_Volumes_And_Trapped_Fraction()
        {
            // flow-through box: inlet = x=0 face, outlet = x=10 face, V = 10 x 10 x 10
            List<StlTriangle> channel = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10);
            bool Inlet(IReadOnlyList<StlTriangle> t, int i) => Centroid(t[i]).X < 1e-3f;
            bool Outlet(IReadOnlyList<StlTriangle> t, int i) => Centroid(t[i]).X > 10f - 1e-3f;

            FluidConnectivityReport ok = FluidConnectivityAnalyzer.Analyze(channel, i => Inlet(channel, i), i => Outlet(channel, i));
            Assert.True(ok.InletOutletConnected);
            Assert.Single(ok.Shells);
            Assert.Equal(1000.0, ok.Shells[0].SignedVolumeMm3, 3);
            Assert.Equal(0.0, ok.TrappedVolumeFraction);
            Assert.Equal(0, ok.DisconnectedShellCount);

            // + an isolated pocket (V = 125): trapped powder, exact fraction 125 / 1125
            var withPocket = new List<StlTriangle>(channel);
            withPocket.AddRange(BenchmarkGeometry.Box(20, 25, 0, 5, 0, 5));
            FluidConnectivityReport trapped = FluidConnectivityAnalyzer.Analyze(withPocket, i => Inlet(withPocket, i), i => Outlet(withPocket, i));
            Assert.True(trapped.InletOutletConnected);          // the channel itself is still flow-through
            Assert.Equal(2, trapped.Shells.Count);
            Assert.Equal(1, trapped.DisconnectedShellCount);
            Assert.Equal(125.0, trapped.TrappedVolumeMm3, 3);
            Assert.Equal(125.0 / 1125.0, trapped.TrappedVolumeFraction, 6);

            // blocked channel: one shell sees the inlet, another one the outlet, none both -> no flow continuity
            var blocked = new List<StlTriangle>(BenchmarkGeometry.Box(0, 4, 0, 10, 0, 10));
            blocked.AddRange(BenchmarkGeometry.Box(6, 10, 0, 10, 0, 10));
            FluidConnectivityReport cut = FluidConnectivityAnalyzer.Analyze(blocked, i => Inlet(blocked, i), i => Outlet(blocked, i));
            Assert.False(cut.InletOutletConnected);
            Assert.Equal(2, cut.DisconnectedShellCount);
            Assert.Equal(1.0, cut.TrappedVolumeFraction, 6);

            // a solid island inside the fluid (inverted shell, V < 0) is never counted as fluid / trapped volume
            var island = new List<StlTriangle>(channel);
            island.AddRange(Inverted(BenchmarkGeometry.Box(3, 5, 3, 5, 3, 5)));
            FluidConnectivityReport withIsland = FluidConnectivityAnalyzer.Analyze(island, i => Inlet(island, i), i => Outlet(island, i));
            Assert.True(withIsland.InletOutletConnected);
            Assert.Equal(0.0, withIsland.TrappedVolumeFraction);
            Assert.Contains(withIsland.Shells, s => s.SignedVolumeMm3 < 0.0 && !s.IsFluidBody);
        }

        [RequiresPicoGkFact]
        public void Connectivity_Gate_Accepts_Intact_Channel_And_Rejects_Blocked_Channel_And_Isolated_Cavity()
        {
            Run(() =>
            {
                HeatExchangerPrintabilitySpec print = Print();
                Assert.True(print.RequireInletOutletConnectivity);
                Assert.Equal(0.005f, print.MaxTrappedFluidVolumeFraction);

                // (a) intact channels pass and report full continuity
                HeatExchangerBuildResult ok = HeatExchangerPartAssembler.Build(Plates(), print, Out("conn_ok"));
                Assert.True(ok.GateReport.InletOutletConnected);
                Assert.True(ok.GateReport.TrappedFluidVolumeFraction <= 0.005f);
                Assert.Equal(0, ok.GateReport.DisconnectedFluidShellCount);
                Assert.True(ok.FluidDomains[0].Connectivity!.InletOutletConnected);

                float baseTop = Box().WallSurfaceMm;

                // (b) a full-height wall across the whole flow cross-section: inlet and outlet end up in different shells
                using (HeatExchangerGeometry geo = TechnicalFinBuilder.Build(Plates()))
                {
                    Vector3 min = new(14f, 0f, baseTop - 0.5f), max = new(16f, 24f, 12f);
                    using Voxels plug = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, min, max), min, max);
                    geo.Solid.BoolAdd(plug);
                    geo.Domains[0].Fluid.BoolSubtract(plug);
                    HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(geo, print, Out("conn_blocked")));
                    Assert.False(ex.Report.InletOutletConnected);
                    Assert.Contains(ex.Report.Violations, v => v.Contains("connects inlet and outlet", StringComparison.OrdinalIgnoreCase));
                    Assert.False(Directory.EnumerateFiles(Sub("conn_blocked")).Any(), "nothing may be exported when a gate rejects");

                    // the very same blocked geometry is only tolerated when the (default-on) connectivity gate is switched off explicitly
                    Rejected(() => HeatExchangerPartAssembler.Assemble(geo, print with { RequireInletOutletConnectivity = false }, Out("conn_blocked_trapped")));
                }

                // (c) an enclosed powder pocket inside a solid block: connectivity holds, but the trapped volume exceeds 0.5 %
                using (HeatExchangerGeometry geo = TechnicalFinBuilder.Build(Plates()))
                {
                    Vector3 c = new(16f, 12f, baseTop + 4f);
                    Vector3 bmin = c - new Vector3(4f), bmax = c + new Vector3(4f);
                    using Voxels block = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax), bmin, bmax);
                    using Voxels pocket = HeatExchangerGeometryOps.RenderSdf(p => (p - c).Length() - 2.5f, c - new Vector3(3f), c + new Vector3(3f));
                    geo.Solid.BoolAdd(block);
                    geo.Domains[0].Fluid.BoolSubtract(block);
                    geo.Solid.BoolSubtract(pocket);
                    geo.Domains[0].Fluid.BoolAdd(pocket);       // a closed fluid shell without port contact
                    HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(
                        geo, print with { MaxFloatingStarts = int.MaxValue, MaxOverhangAreaFraction = 1f }, Out("conn_pocket")));
                    Assert.True(ex.Report.InletOutletConnected, "the main channels still connect inlet and outlet");
                    Assert.Equal(1, ex.Report.DisconnectedFluidShellCount);
                    Assert.True(ex.Report.TrappedFluidVolumeFraction > 0.005f);
                    Assert.True(ex.Report.TrappedFluidVolumeMm3 > 40f);   // ≈ 4/3·π·2.5³ = 65 mm³
                    Assert.Contains(ex.Report.Violations, v => v.Contains("Trapped", StringComparison.OrdinalIgnoreCase));
                    _output.WriteLine($"pocket: trapped={ex.Report.TrappedFluidVolumeMm3:0.0} mm3 ({100f * ex.Report.TrappedFluidVolumeFraction:0.00} %)");
                    Assert.False(Directory.EnumerateFiles(Sub("conn_pocket")).Any(), "nothing may be exported when a gate rejects");
                }
            });
        }

        [RequiresPicoGkFact]
        public void Overhang_Default_Gate_Accepts_Standing_And_45_Degree_Fins_And_Rejects_Flat_Bridge()
        {
            Run(() =>
            {
                HeatExchangerPrintabilitySpec print = Print();
                Assert.Equal(0.05f, print.MaxOverhangAreaFraction);

                // standing fins and the 45° self-supporting Y-split of multi-level lamellae stay within 5 %
                HeatExchangerBuildResult plates = HeatExchangerPartAssembler.Build(Plates(), print, Out("oh_plates"));
                Assert.InRange(plates.OverhangAreaFraction, 0f, 0.05f);
                HeatExchangerBuildResult y45 = HeatExchangerPartAssembler.Build(MultiLevelLamellae(), print, Out("oh_y45"));
                Assert.InRange(y45.OverhangAreaFraction, 0f, 0.05f);

                // a flat 90° bridge plate fusing all fins at mid height: > 5 % of the solid surface is unsupported
                float baseTop = Box().WallSurfaceMm;
                using HeatExchangerGeometry geo = TechnicalFinBuilder.Build(Plates());
                Vector3 min = new(0.5f, 0.5f, baseTop + 5f), max = new(29.5f, 23.5f, baseTop + 6.5f);
                using Voxels bridge = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, min, max), min, max);
                geo.Solid.BoolAdd(bridge);
                geo.Domains[0].Fluid.BoolSubtract(bridge);

                HeatExchangerPrintabilitySpec isolated = print with { MaxFloatingStarts = int.MaxValue };   // isolate the overhang gate
                HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(geo, isolated, Out("oh_bridge")));
                Assert.True(ex.Report.OverhangAreaFraction > 0.05f, $"fraction {ex.Report.OverhangAreaFraction}");
                Assert.True(ex.Report.OverhangAreaMm2 > 100f);
                Assert.Contains(ex.Report.Violations, v => v.Contains("Overhang", StringComparison.OrdinalIgnoreCase));
                _output.WriteLine($"bridge overhang fraction = {ex.Report.OverhangAreaFraction:0.000} ({ex.Report.OverhangAreaMm2:0.0} mm2)");

                // tolerated (and reported) with the legacy permissive limit
                HeatExchangerBuildResult tolerated = HeatExchangerPartAssembler.Assemble(
                    geo, isolated with { MaxOverhangAreaFraction = 1f }, Out("oh_bridge_ok"));
                Assert.True(tolerated.OverhangAreaFraction > 0.05f);
            });
        }

        [RequiresPicoGkFact]
        public void ThinGap_Sentinel_Is_Not_Masked_And_MinChannelGapOk_Catches_Narrow_Voxel_Gap()
        {
            Run(() =>
            {
                // MinChannelGap 0.6 mm < 2 voxels (1.0 mm): the voxel gap check cannot run -> sentinel -1 + explicit warning (never 0)
                HeatExchangerBuildResult unresolved = HeatExchangerPartAssembler.Build(Plates(), Print(1.0f, 0.6f), Out("gap_sentinel"));
                Assert.False(unresolved.GateReport.ThinGapCheckExecuted);
                Assert.Equal(-1f, unresolved.GateReport.ThinGapVolumeMm3);
                Assert.Contains(unresolved.GateReport.Warnings, w => w.Contains("gap check NOT executed", StringComparison.OrdinalIgnoreCase));
                Assert.True(unresolved.GateReport.ThinWallCheckExecuted);
                Assert.True(unresolved.GateReport.ThinWallVolumeMm3 >= 0f);
                Assert.True(unresolved.MinChannelGapOk);       // analytic part only

                // voxel verification disabled: both sentinels are preserved
                HeatExchangerBuildResult off = HeatExchangerPartAssembler.Build(Plates(), Print() with { VerifyVoxelWallAndGap = false }, Out("gap_off"));
                Assert.False(off.GateReport.ThinWallCheckExecuted);
                Assert.False(off.GateReport.ThinGapCheckExecuted);
                Assert.Equal(-1f, off.GateReport.ThinWallVolumeMm3);
                Assert.Equal(-1f, off.GateReport.ThinGapVolumeMm3);

                // a resolvable check reports a real (>= 0) volume and sets the flags
                HeatExchangerBuildResult clean = HeatExchangerPartAssembler.Build(Plates(), Print(), Out("gap_clean"));
                Assert.True(clean.GateReport.ThinGapCheckExecuted && clean.GateReport.ThinWallCheckExecuted);
                Assert.True(clean.GateReport.ThinGapVolumeMm3 >= 0f);
                Assert.True(clean.MinChannelGapOk && clean.MinWallOk);

                // a 0.5 mm voxel gap between plate and fin passes the analytic gate but MinChannelGapOk (voxel part) rejects it
                FinEnvelopeSpec env = Box();
                var spec = new TechnicalFinSpec(TechnicalFinKind.StraightPlate, env, 8f, 1.4f, 6f);
                LateralLayout lay = HeatExchangerGeometryOps.Lateral(env.SizeMm.Y, 1.4f, 6f);
                float baseTop = env.WallSurfaceMm;
                using HeatExchangerGeometry geo = TechnicalFinBuilder.Build(spec);
                float finFace = lay.FirstCentreOffset + 0.7f;
                Vector3 min = new(5f, finFace + 0.5f, baseTop - 0.5f), max = new(25f, finFace + 2.0f, baseTop + 8f);
                using Voxels wall = HeatExchangerGeometryOps.RenderSdf(p => HeatExchangerGeometryOps.BoxSdf(p, min, max), min, max);
                geo.Solid.BoolAdd(wall);
                geo.Domains[0].Fluid.BoolSubtract(wall);
                HeatExchangerGateException ex = Rejected(() => HeatExchangerPartAssembler.Assemble(
                    geo, Print() with { ThinFeatureVolumeFraction = 0.005f }, Out("gap_narrow")));
                Assert.True(ex.Report.NominalMinGapMm >= Print().MinChannelGapMm);   // analytic gate would have passed
                Assert.True(ex.Report.ThinGapCheckExecuted);
                Assert.True(ex.Report.ThinGapVolumeMm3 > 0f);
                Assert.False(ex.Report.MinChannelGapOk);
                Assert.True(ex.Report.MinWallOk);
            });
        }

        [RequiresPicoGkFact]
        public void Inlet_And_Outlet_Patches_Keep_Their_Rim_Strip_And_Never_Leak_Into_Heated_Walls()
        {
            Run(() =>
            {
                HeatExchangerAssemblyOptions o = Out("rim");
                FinEnvelopeSpec env = Box();
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(Plates(), Print(), o);
                FluidDomainResult d = r.FluidDomains[0];

                // nominal cross-section = (width - 1 voxel) x (free height - 1 voxel) [the marching-cubes surface sits half a voxel
                // inside the domain on every free edge] minus the 5 fin cross-sections (5 x 1.4 x 8)
                double nominal = (env.SizeMm.Y - Vox) * (env.FreeHeightMm - Vox) - 5 * 1.4 * 8.0;
                foreach ((string patch, float x) in new[] { ("inlet", 0f), ("outlet", env.SizeMm.X) })
                {
                    IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(d.PatchStlPaths[patch]);
                    double area = tris.Sum(Area);
                    _output.WriteLine($"{patch}: area={area:0.0} nominal={nominal:0.0}");
                    Assert.InRange(area, 0.96 * nominal, 1.04 * nominal);   // a lost rim strip would cost > 8 %
                    Assert.All(tris, t => Assert.InRange(MathF.Abs(Centroid(t).X - x), 0f, 0.65f * Vox + 1e-3f));
                }

                // no wall triangle lies on a port plane facing outwards (the marching-cubes rim strip of earlier versions)
                foreach (string wallPatch in new[] { "heated_walls", "adiabatic_walls" })
                {
                    foreach (StlTriangle t in StlWriter.ReadTriangles(d.PatchStlPaths[wallPatch]))
                    {
                        Vector3 c = Centroid(t), n = t.Normal;
                        bool atInlet = c.X <= 0.65f * Vox && n.X < -0.55f;
                        bool atOutlet = c.X >= env.SizeMm.X - 0.65f * Vox && n.X > 0.55f;
                        Assert.False(atInlet || atOutlet, $"{wallPatch} triangle at {c} with normal {n} belongs to a port");
                    }
                }
            });
        }

        // ================================================================================================
        // Stufe 3 — organic structures in every envelope, TPMS dual fluid, internal fins, composer
        // ================================================================================================
        /// <summary>Printability limits applied to every Stufe-3 part: the real gates, nothing relaxed.</summary>
        private void AssertAllPrintabilityGates(HeatExchangerBuildResult r)
        {
            Assert.True(r.GateReport.Passed);
            Assert.Equal(0, r.FloatingStartCount);
            Assert.InRange(r.OverhangAreaFraction, 0f, 0.05f);
            Assert.True(r.GateReport.InletOutletConnected);
            Assert.True(r.GateReport.TrappedFluidVolumeFraction <= 0.005f);
            Assert.Equal(0, r.GateReport.DisconnectedFluidShellCount);
            Assert.True(r.SolidWatertight);
            Assert.True(r.FluidWatertight);
        }

        [RequiresPicoGkFact]
        public void GrowingLamellae_MultiLevel_45_Degree_Y_Split_Passes_All_Printability_Gates()
        {
            Run(() =>
            {
                OrganicFinSpec two = MultiLevelLamellae();
                FinNominalMetrics nominal = OrganicFinFieldBuilder.Analyze(two);
                _output.WriteLine($"2-level nominal: wall={nominal.MinWallMm:0.###} gap={nominal.MinGapMm:0.###} overhang={nominal.MaxOverhangDeg:0.#} ({nominal.Description})");
                Assert.True(nominal.MinWallMm >= 1.0f && nominal.MinGapMm >= 1.0f);
                Assert.InRange(nominal.MaxOverhangDeg, 0f, 45f);                     // lateral spread slope <= tan 45°
                Assert.Contains("levels=2", nominal.Description);

                HeatExchangerAssemblyOptions o = Out("lamellae_l2");
                HeatExchangerBuildResult r2 = HeatExchangerPartAssembler.Build(two, Print(), o);
                AssertValidPart(r2, o.OutputDirectory, dual: false, expectHeatedBase: true);
                AssertAllPrintabilityGates(r2);

                // 1 -> 2 -> 4: finer tips than a single split => more wetted surface and smaller hydraulic diameter
                HeatExchangerBuildResult r1 = HeatExchangerPartAssembler.Build(two with { BranchLevels = 1 }, Print(), Out("lamellae_l1"));
                AssertAllPrintabilityGates(r1);
                Assert.True(r2.WettedSurfaceMm2 > r1.WettedSurfaceMm2);
                Assert.True(r2.HydraulicDiameterMm < r1.HydraulicDiameterMm);

                // the root fillet (SmoothMin) adds material at the baseplate: more solid than a sharp root
                HeatExchangerBuildResult sharp = HeatExchangerPartAssembler.Build(two with { RootBlendMm = 0f }, Print(), Out("lamellae_sharp"));
                Assert.True(r2.SolidVolumeMm3 > sharp.SolidVolumeMm3);

                // a spread slope above 45° is rejected analytically
                Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(two with { BranchSpreadSlope = 1.2f }));
            });
        }

        [RequiresPicoGkFact]
        public void SpatiallyGradedField_3D_Z_Dependent_Pitch_Is_Pop_Free_And_Passes_Printability_Gates()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box(z: 15f);
                float baseTop = env.WallSurfaceMm;
                var spec = new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, env, 9f)
                {
                    GradientMode = GradientMode.Field, RootBlendMm = 0.8f,
                    PitchField = p => 5f + 0.12f * (p.Z - baseTop),          // fins fan out with height (3D field: depends on Z only)
                    ThicknessField = p => 1.5f - 0.02f * (p.Z - baseTop)
                };

                // Analyze samples the 3D field (a Z-only field would be invisible to an (x,y) sampler): a tighter top pitch narrows the gap
                FinNominalMetrics wide = OrganicFinFieldBuilder.Analyze(spec);
                FinNominalMetrics narrowTop = OrganicFinFieldBuilder.Analyze(spec with { PitchField = p => 5f - 0.12f * (p.Z - baseTop) });
                _output.WriteLine($"graded3d nominal wall={wide.MinWallMm:0.###} gap={wide.MinGapMm:0.###}; narrow-top gap={narrowTop.MinGapMm:0.###}");
                Assert.True(narrowTop.MinGapMm < wide.MinGapMm);
                Assert.True(wide.MinWallMm >= 1.0f && wide.MinGapMm >= 1.0f);

                HeatExchangerAssemblyOptions o = Out("graded3d");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                AssertAllPrintabilityGates(r);

                // pop-free: the number of fins (solid runs across Y) is identical at every height of the fin zone
                using HeatExchangerGeometry geo = OrganicFinFieldBuilder.Build(spec);
                int Runs(float z)
                {
                    int runs = 0;
                    bool prev = false;
                    for (float y = 0.25f; y < 24f; y += 0.25f)
                    {
                        bool inside = geo.Solid.bIsInside(new Vector3(15f, y, z));
                        if (inside && !prev) runs++;
                        prev = inside;
                    }
                    return runs;
                }
                int reference = Runs(baseTop + 1.5f);
                Assert.True(reference >= 3);
                foreach (float h in new[] { 2.5f, 3.5f, 4.5f, 5.5f, 6.5f, 7.5f, 8.5f })
                    Assert.Equal(reference, Runs(baseTop + h));
            });
        }

        [RequiresPicoGkFact]
        public void Organic_Fins_In_Cylindrical_Annular_Envelopes_Inner_Outer_Both_Heated_Surfaces()
        {
            Run(() =>
            {
                FinEnvelopeSpec cyl = FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 16f, 24f);
                var growing = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, cyl, 8f)
                {
                    RootPitchMm = 8f, RootThicknessMm = 3.5f, SplitHeightMm = 3f, ThicknessTaper = 0.9f, BranchCount = 2, BranchGapMm = 1f
                };
                var graded = new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, cyl, 7f)
                {
                    GradientMode = GradientMode.Linear, PitchStartMm = 8f, PitchEndMm = 6f, ThicknessStartMm = 1.4f, ThicknessEndMm = 1.4f
                };
                FinEnvelopeSpec outer = cyl with { HeatedSurface = HeatedSurfaceKind.Outer, OuterShellThicknessMm = 2f };
                FinEnvelopeSpec annBoth = FinEnvelopeSpec.Annular(Vector3.Zero, 4f, 2f, 16f, 24f) with { HeatedSurface = HeatedSurfaceKind.Both, OuterShellThicknessMm = 2f };

                var variants = new (string Name, OrganicFinSpec Spec)[]
                {
                    ("cyl_inner_growing", growing),
                    ("cyl_inner_graded", graded),
                    ("cyl_outer_growing", new OrganicFinSpec(OrganicFinKind.GrowingLamellae, outer, 6f)
                        { RootPitchMm = 9f, RootThicknessMm = 2.4f, BranchCount = 1, ThicknessTaper = 1f }),
                    ("ann_both_graded", new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, annBoth, 6f)
                        { GradientMode = GradientMode.Linear, PitchStartMm = 8f, PitchEndMm = 7f, ThicknessStartMm = 1.4f, ThicknessEndMm = 1.4f }),
                };

                foreach ((string name, OrganicFinSpec spec) in variants)
                {
                    HeatExchangerAssemblyOptions o = Out(name);
                    HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                    if (spec.Envelope.HeatedSurface == HeatedSurfaceKind.Both)
                    {
                        // core AND shell are heated: no adiabatic wall exists, every wall triangle is a heated wall
                        Assert.Equal((0, 0), Edges(r.SolidStlPath));
                        Assert.Equal((0, 0), Edges(r.FluidDomains[0].StlPath));
                        Assert.False(r.FluidDomains[0].PatchStlPaths.ContainsKey("adiabatic_walls"));
                        Assert.True(r.FluidDomains[0].PatchStlPaths.ContainsKey("inlet") && r.FluidDomains[0].PatchStlPaths.ContainsKey("outlet"));
                    }
                    else
                    {
                        AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                    }
                    AssertAllPrintabilityGates(r);
                    Assert.Contains(r.BoundaryZones, z => z.Shape == BoundaryZoneShape.Ring && z.Name == "fluid_inlet");
                    Assert.True(r.FluidDomains[0].PatchStlPaths.ContainsKey("heated_walls"));
                    _output.WriteLine($"{name}: solid={r.SolidVolumeMm3:0.0} wet={r.WettedSurfaceMm2:0.0} Dh={r.HydraulicDiameterMm:0.00}");
                }

                // periodic wrapping: an integer number of lamellae around the circumference, identical analytic metrics for any start angle
                FinNominalMetrics m = OrganicFinFieldBuilder.Analyze(growing);
                Assert.Matches(@"n=\d+", m.Description);
                Assert.True(m.MinGapMm > 0f && m.MinWallMm > 0f);
            });
        }

        /// <summary>Curved (bent in plan), tapered (narrowing + sloping roof) channel given only as signed-distance function.</summary>
        private static FinEnvelopeSpec CurvedTaperedChannel()
        {
            static float Centre(float x) => 15f + 3f * MathF.Sin(MathF.PI * x / 40f);
            static float Half(float x) => 11f - 0.1f * x;
            float Domain(Vector3 p) => MathF.Max(MathF.Abs(p.Y - Centre(p.X)) - Half(p.X), MathF.Max(-p.Z, p.Z - (14f - 0.05f * p.X)));
            return FinEnvelopeSpec.Custom(Domain, new Vector3(0f, 0f, 0f), new Vector3(40f, 30f, 14f), baseplateThicknessMm: 1.5f);
        }

        [RequiresPicoGkFact]
        public void Organic_Fins_In_Custom_Voxel_Envelope_Curved_Tapered_Channel()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = CurvedTaperedChannel();
                Assert.Equal(EnvelopeKind.CustomVoxels, env.Kind);
                Assert.Equal(Vector3.UnitZ, env.BuildDirection);
                Assert.Equal(Vector3.UnitX, env.FlowDirection);
                env.Validate();

                // lamellae follow the bend of the channel (streamline offset) and fill only the SDF domain
                var growing = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, env, 8f)
                {
                    RootPitchMm = 6f, RootThicknessMm = 2.4f, BranchCount = 1, ThicknessTaper = 1f,
                    StreamlineOffsetField = p => 3f * MathF.Sin(MathF.PI * p.X / 40f)
                };
                HeatExchangerAssemblyOptions o = Out("custom_growing");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(growing, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: false, expectHeatedBase: true);
                AssertAllPrintabilityGates(r);

                // the fluid is the SDF domain (≈ 17 mm mean width x ≈ 13 mm mean height above the baseplate), not the bounding box
                MeshBounds fb = StlWriter.ReadBounds(r.FluidStlPath!);
                Assert.InRange(fb.Max.Y - fb.Min.Y, 14f, 26f);
                Assert.True(r.FluidVolumeMm3 < 40f * 30f * 12.5f * 0.6f);
                Assert.True(r.SolidVolumeMm3 > 0f);

                // the same envelope runs the other families too
                var graded = new OrganicFinSpec(OrganicFinKind.SpatiallyGradedField, env, 8f)
                { GradientMode = GradientMode.Linear, PitchStartMm = 6f, PitchEndMm = 5f, ThicknessStartMm = 1.4f, ThicknessEndMm = 1.4f };
                HeatExchangerBuildResult rg = HeatExchangerPartAssembler.Build(graded, Print(), Out("custom_graded"));
                AssertAllPrintabilityGates(rg);
                _output.WriteLine($"custom: growing wet={r.WettedSurfaceMm2:0.0} graded wet={rg.WettedSurfaceMm2:0.0}");
            });
        }

        [RequiresPicoGkFact]
        public void DualFluid_TpmsGyroid_CrossFlow_Is_Leak_Free_Connected_And_Printable()
        {
            Run(() =>
            {
                var spec = new DualFluidSpec(DualFluidLayout.TpmsGyroid, Box(40f, 40f, 26f))
                {
                    TpmsCellSizeMm = 10f, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f, TpmsHeaderBlendMm = 1.5f,
                    TpmsFlowMode = DualFluidTpmsFlowMode.CrossFlow
                };
                Assert.True(spec.IsTpms);
                FinNominalMetrics nominal = OrganicFinFieldBuilder.Analyze(spec);
                Assert.True(nominal.MinWallMm >= 1.2f - 1e-4f && nominal.MinGapMm >= 1.0f);

                HeatExchangerAssemblyOptions o = Out("tpms_dual");
                using HeatExchangerGeometry geo = OrganicFinFieldBuilder.BuildDualFluidCore(spec);
                Assert.True(geo.IsDualFluid);
                FluidDomain hot = geo.Domains.Single(d => d.Name == "hot"), cold = geo.Domains.Single(d => d.Name == "cold");
                Assert.Equal((EnvelopeFace.XMin, EnvelopeFace.XMax), (hot.InletFace, hot.OutletFace));
                Assert.Equal((EnvelopeFace.YMin, EnvelopeFace.YMax), (cold.InletFace, cold.OutletFace));

                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Assemble(geo, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: true, expectHeatedBase: false);
                AssertAllPrintabilityGates(r);
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.Equal((0, 0), Edges(r.SolidStlPath));
                foreach (FluidDomainResult d in r.FluidDomains)
                {
                    Assert.Equal((0, 0), Edges(d.StlPath));
                    Assert.True(d.Connectivity!.InletOutletConnected, $"domain {d.Name}");
                    Assert.True(d.Connectivity.TrappedVolumeFraction <= 0.005, $"domain {d.Name}");
                    Assert.True(d.VolumeMm3 > 0.1f * 40f * 40f * 26f, $"domain {d.Name} too small");
                    // the other fluid never shows up as a heated wall: separator / housing patches only
                    Assert.False(d.PatchStlPaths.ContainsKey("heated_walls"));
                    Assert.True(d.PatchStlPaths.ContainsKey("interface_walls"));
                }

                // the gradient-normalised separator is >= 1.2 mm everywhere: dilating hot by 1.0 mm never reaches cold
                using (Voxels grown = hot.Fluid.voxOffset(1.0f))
                using (Voxels hit = grown.voxBoolIntersect(cold.Fluid))
                    Assert.True(hit.bIsEmpty(), "dilate(hot, 1.0 mm) must not touch cold behind the 1.2 mm separator");
                _output.WriteLine($"tpms dual: hotV={r.FluidDomains[0].VolumeMm3:0.0} coldV={r.FluidDomains[1].VolumeMm3:0.0} floating={r.FloatingStartCount} overhang={r.OverhangAreaFraction:0.000}");
            });
        }

        [RequiresPicoGkFact]
        public void DualFluid_Internal_Fins_Enlarge_Wetted_Surface_AlternatingLayers_And_Coaxial()
        {
            Run(() =>
            {
                // ---- AlternatingLayers: wavy ribs in the hot, pin array in the cold channels ----
                var layers = new DualFluidSpec(DualFluidLayout.AlternatingLayers, Box(30f, 24f, 16f))
                { LayerCount = 2, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f, Counterflow = true };
                var finned = layers with
                {
                    InternalHotFins = new DualFluidInternalFinSpec(DualFluidInternalFinKind.WavyRibs, PitchMm: 3f, ThicknessMm: 1.2f) { AmplitudeMm = 0.5f, WaveLengthMm = 10f },
                    InternalColdFins = new DualFluidInternalFinSpec(DualFluidInternalFinKind.PinArray, PitchMm: 3.5f, ThicknessMm: 1.5f)
                };
                HeatExchangerBuildResult smooth = HeatExchangerPartAssembler.Build(layers, Print(), Out("layers_smooth"));
                HeatExchangerAssemblyOptions o = Out("layers_fins");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(finned, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: true, expectHeatedBase: false);
                AssertAllPrintabilityGates(r);
                Assert.Equal(0, r.HotColdLeakVoxels);
                Assert.True(r.FluidDomains[0].WettedSurfaceMm2 > 1.1f * smooth.FluidDomains[0].WettedSurfaceMm2, "hot ribs must enlarge the hot wetted area");
                Assert.True(r.FluidDomains[1].WettedSurfaceMm2 > 1.1f * smooth.FluidDomains[1].WettedSurfaceMm2, "cold pins must enlarge the cold wetted area");
                Assert.True(r.SolidVolumeMm3 > smooth.SolidVolumeMm3);
                Assert.True(r.HydraulicDiameterMm < smooth.HydraulicDiameterMm);
                // internal ribs of a domain are interface walls (heat-transfer surface), never a "heated base"
                Assert.False(r.FluidDomains[0].PatchStlPaths.ContainsKey("heated_walls"));
                // too fat internal fins are rejected analytically
                Assert.Throws<ArgumentException>(() => OrganicFinFieldBuilder.Analyze(layers with
                { InternalHotFins = new DualFluidInternalFinSpec(DualFluidInternalFinKind.WavyRibs, PitchMm: 1f, ThicknessMm: 1.5f) }));

                // ---- Coaxial: helical ribs in the cold annulus, wavy ribs in the hot bore ----
                var coax = new DualFluidSpec(DualFluidLayout.Coaxial, FinEnvelopeSpec.Cylindrical(Vector3.Zero, 1f, 12f, 20f))
                { HotRadiusMm = 4f, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f, SupportRibCount = 3, Counterflow = true };
                var coaxFinned = coax with
                {
                    InternalColdFins = new DualFluidInternalFinSpec(DualFluidInternalFinKind.HelicalRibs, PitchMm: 4f, ThicknessMm: 1.2f) { TwistDegPerMm = 1f },
                    InternalHotFins = new DualFluidInternalFinSpec(DualFluidInternalFinKind.WavyRibs, PitchMm: 5f, ThicknessMm: 1.2f) { AmplitudeMm = 0.4f, WaveLengthMm = 10f }
                };
                HeatExchangerBuildResult coaxSmooth = HeatExchangerPartAssembler.Build(coax, Print(), Out("coax_smooth"));
                HeatExchangerAssemblyOptions oc = Out("coax_fins");
                HeatExchangerBuildResult rc = HeatExchangerPartAssembler.Build(coaxFinned, Print(), oc);
                AssertValidPart(rc, oc.OutputDirectory, dual: true, expectHeatedBase: false);
                AssertAllPrintabilityGates(rc);
                Assert.Equal(0, rc.HotColdLeakVoxels);
                Assert.True(rc.FluidDomains[0].WettedSurfaceMm2 > coaxSmooth.FluidDomains[0].WettedSurfaceMm2, "hot bore ribs");
                Assert.True(rc.FluidDomains[1].WettedSurfaceMm2 > coaxSmooth.FluidDomains[1].WettedSurfaceMm2, "cold annulus helical ribs");
                _output.WriteLine($"coax wetted hot {coaxSmooth.FluidDomains[0].WettedSurfaceMm2:0.0} -> {rc.FluidDomains[0].WettedSurfaceMm2:0.0}, cold {coaxSmooth.FluidDomains[1].WettedSurfaceMm2:0.0} -> {rc.FluidDomains[1].WettedSurfaceMm2:0.0}");
            });
        }

        [Fact]
        public void TechnicalFin_RadialHelical_Analysis_Uses_Twist_And_Sweep_For_Gap_And_Overhang()
        {
            FinEnvelopeSpec cyl = FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 14f, 20f);
            // full-height fins (no tip clearance), so the tip clearance never masks the twist-narrowed channel
            var straight = new TechnicalFinSpec(TechnicalFinKind.RadialHelical, cyl, cyl.FreeHeightMm, 1.4f, 0f) { FinCount = 10 };
            FinNominalMetrics s0 = TechnicalFinBuilder.Analyze(straight);
            FinNominalMetrics twisted = TechnicalFinBuilder.Analyze(straight with { TwistDegPerMm = 2f });
            FinNominalMetrics swept = TechnicalFinBuilder.Analyze(straight with { SpiralSweepDeg = 30f });
            FinNominalMetrics steep = TechnicalFinBuilder.Analyze(straight with { TwistDegPerMm = 6f });

            Assert.Equal(0f, s0.MaxOverhangDeg, 3);                       // purely axial plates are vertical
            Assert.InRange(twisted.MaxOverhangDeg, 5f, 45f);              // 2 deg/mm leans the plates against the axial build direction
            Assert.True(twisted.MinGapMm < s0.MinGapMm);                  // twist narrows the perpendicular channel
            Assert.True(swept.MinGapMm < s0.MinGapMm);                    // spiral sweep too
            Assert.True(steep.MaxOverhangDeg > twisted.MaxOverhangDeg);
            Assert.True(steep.MaxOverhangDeg > 45f);
            Assert.Equal(s0.MinWallMm, twisted.MinWallMm, 3);

            // an over-steep twist is surfaced by the pre-solve gate as overhang warning (the overhang-area gate decides afterwards)
            HeatExchangerGateReport gate = HeatExchangerPartAssembler.PreSolveGate(Print(), steep);
            Assert.Contains(gate.Warnings, w => w.Contains("overhang", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(HeatExchangerPartAssembler.PreSolveGate(Print(), twisted).Warnings, w => w.Contains("overhang", StringComparison.OrdinalIgnoreCase));

            // base fillet: negative radii are invalid, the fillet itself never changes the analytic nominal wall / gap
            Assert.Throws<ArgumentException>(() => TechnicalFinBuilder.Analyze(Plates() with { BaseFilletRadiusMm = -0.5f }));
            Assert.Equal(TechnicalFinBuilder.Analyze(Plates()).MinWallMm, TechnicalFinBuilder.Analyze(Plates() with { BaseFilletRadiusMm = 1f }).MinWallMm, 3);

            // composer validation: zones must lie inside the flow length, must not overlap and share the envelope
            FinEnvelopeSpec env = Box(48f, 26f, 18f);
            var pins = new TechnicalFinSpec(TechnicalFinKind.PinArray, env, 12f, 2.4f, 5f) { PinPitchXMm = 5f };
            var plates = new TechnicalFinSpec(TechnicalFinKind.StraightPlate, env, 12f, 1.4f, 5f);
            Assert.Throws<ArgumentException>(() => HeatExchangerComposer.Analyze(
                new HeatExchangerCompositionSpec(env, new[] { HeatExchangerZoneSpec.Of(0f, 30f, pins), HeatExchangerZoneSpec.Of(20f, 48f, plates) })));
            Assert.Throws<ArgumentException>(() => HeatExchangerComposer.Analyze(
                new HeatExchangerCompositionSpec(env, new[] { HeatExchangerZoneSpec.Of(0f, 60f, pins) })));
            Assert.Throws<ArgumentException>(() => HeatExchangerComposer.Analyze(
                new HeatExchangerCompositionSpec(env, new[] { HeatExchangerZoneSpec.Of(0f, 20f, plates with { Envelope = Box(48f, 26f, 20f) }) })));
            Assert.Throws<ArgumentException>(() => HeatExchangerComposer.Analyze(new HeatExchangerCompositionSpec(env, Array.Empty<HeatExchangerZoneSpec>())));
            FinNominalMetrics composed = HeatExchangerComposer.Analyze(
                new HeatExchangerCompositionSpec(env, new[] { HeatExchangerZoneSpec.Of(0f, 20f, pins), HeatExchangerZoneSpec.Of(22f, 48f, plates) }));
            Assert.Equal(MathF.Min(TechnicalFinBuilder.Analyze(pins).MinWallMm, TechnicalFinBuilder.Analyze(plates).MinWallMm), composed.MinWallMm, 3);
            Assert.Equal(MathF.Min(TechnicalFinBuilder.Analyze(pins).MinGapMm, TechnicalFinBuilder.Analyze(plates).MinGapMm), composed.MinGapMm, 3);
        }

        [RequiresPicoGkFact]
        public void Composer_PinArray_Inlet_Plus_GrowingLamellae_Core_With_Base_Fillets_And_Patch_Naming()
        {
            Run(() =>
            {
                FinEnvelopeSpec env = Box(48f, 26f, 18f);
                var pins = new TechnicalFinSpec(TechnicalFinKind.PinArray, env, 12f, 2.4f, 5f) { PinPitchXMm = 5f, BaseFilletRadiusMm = 0.8f };
                var lamellae = new OrganicFinSpec(OrganicFinKind.GrowingLamellae, env, 12f)
                {
                    RootPitchMm = 7f, RootThicknessMm = 4f, SplitHeightMm = 5f, ThicknessTaper = 0.9f, BranchCount = 2, BranchGapMm = 1.5f
                };
                var composition = new HeatExchangerCompositionSpec(env, new[]
                {
                    HeatExchangerZoneSpec.Of(0f, 14f, pins),
                    HeatExchangerZoneSpec.Of(16f, 48f, lamellae)
                }) { BlendRadiusMm = 0.5f };

                FinNominalMetrics nominal = HeatExchangerComposer.Analyze(composition);
                Assert.Contains("Composition", nominal.Description);
                Assert.True(nominal.MinWallMm >= 1.0f && nominal.MinGapMm >= 1.0f);

                HeatExchangerAssemblyOptions o = new(Sub("composer"))
                {
                    // custom patch names reach the files, sidecars and the interface of the OpenFOAM stage resolver
                    PatchNaming = new PatchNamingSpec("in", "out", "hot_surface", "adiabatic", "interface")
                };
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(composition, Print(), o);
                AssertAllPrintabilityGates(r);
                FluidDomainResult d = r.FluidDomains.Single();
                Assert.Equal(new[] { "adiabatic", "hot_surface", "in", "out" }, d.PatchStlPaths.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
                JsonObject patchMap = Assert.IsType<JsonObject>(Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(d.PatchesSidecarPath)))["Patches"]);
                Assert.Equal(d.PatchStlPaths.Count, patchMap.Count);
                Assert.Equal("in.stl", Path.GetFileName(d.PatchStlPaths["in"]));
                Assert.Equal(StlWriter.ReadTriangles(d.StlPath).Count, d.PatchStlPaths.Values.Sum(p => StlWriter.ReadTriangles(p).Count));

                // the composition is richer than its pure lamellae core zone
                HeatExchangerBuildResult coreOnly = HeatExchangerPartAssembler.Build(
                    new HeatExchangerCompositionSpec(env, new[] { HeatExchangerZoneSpec.Of(16f, 48f, lamellae) }), Print(), Out("composer_core"));
                Assert.True(r.WettedSurfaceMm2 > coreOnly.WettedSurfaceMm2);
                Assert.True(r.SolidVolumeMm3 > coreOnly.SolidVolumeMm3);

                // base fillets (SmoothMin root) add material at the plate / baseplate roots and keep every gate green
                TechnicalFinSpec filletless = Plates();
                HeatExchangerBuildResult sharp = HeatExchangerPartAssembler.Build(filletless, Print(), Out("fillet_sharp"));
                HeatExchangerBuildResult filleted = HeatExchangerPartAssembler.Build(filletless with { BaseFilletRadiusMm = 1.0f }, Print(), Out("fillet_round"));
                AssertAllPrintabilityGates(filleted);
                Assert.True(filleted.SolidVolumeMm3 > sharp.SolidVolumeMm3 + 20f, $"{filleted.SolidVolumeMm3} vs {sharp.SolidVolumeMm3}");
                Assert.True(filleted.FluidVolumeMm3 < sharp.FluidVolumeMm3);

                // fins also run in cylindrical envelopes through the unified (s, t, h) frame
                FinEnvelopeSpec cyl = FinEnvelopeSpec.Cylindrical(Vector3.Zero, 6f, 16f, 24f);
                var wavyCyl = new TechnicalFinSpec(TechnicalFinKind.WavyCorrugated, cyl, 8f, 1.4f, 7f) { WaveAmplitudeMm = 0.6f, WaveLengthMm = 10f };
                HeatExchangerAssemblyOptions ow = Out("wavy_cyl");
                HeatExchangerBuildResult rw = HeatExchangerPartAssembler.Build(wavyCyl, Print(), ow);
                AssertValidPart(rw, ow.OutputDirectory, dual: false, expectHeatedBase: true);
            });
        }

        [RequiresPicoGkFact]
        public void DualFluid_Cold_Domain_Walls_Are_Interface_Walls_Not_Heated_Walls()
        {
            Run(() =>
            {
                var spec = new DualFluidSpec(DualFluidLayout.AlternatingLayers, Box(30f, 24f, 16f))
                { LayerCount = 2, SeparatorThicknessMm = 1.2f, OuterWallThicknessMm = 1.5f };
                HeatExchangerAssemblyOptions o = Out("cold_wall");
                HeatExchangerBuildResult r = HeatExchangerPartAssembler.Build(spec, Print(), o);
                AssertValidPart(r, o.OutputDirectory, dual: true, expectHeatedBase: false);
                foreach (FluidDomainResult d in r.FluidDomains)
                {
                    Assert.False(d.PatchStlPaths.ContainsKey("heated_walls"), $"{d.Name}: separator walls must not be labelled heated_walls");
                    Assert.True(d.PatchStlPaths.ContainsKey("interface_walls"), $"{d.Name}: separator / interface patch missing");
                    Assert.True(d.PatchStlPaths.ContainsKey("adiabatic_walls"));
                    Assert.Contains(StlWriter.ReadTriangles(d.PatchStlPaths["interface_walls"]), t => t.Normal != Vector3.Zero);
                }
                Assert.DoesNotContain(r.BoundaryZones, z => z.Role == BoundaryZoneRole.Load && z.Name.StartsWith("heated_", StringComparison.Ordinal));
            });
        }

        private static OrganicFinSpec MultiLevelLamellae(FinEnvelopeSpec? env = null) => new(OrganicFinKind.GrowingLamellae, env ?? Box(48f, 40f, 22f), 16f)
        {
            RootPitchMm = 20f, RootThicknessMm = 8f, SplitHeightMm = 4f, ThicknessTaper = 0.9f,
            BranchCount = 2, BranchLevels = 2, BranchGapMm = 1f, RootBlendMm = 0.8f
        };
    }
}
