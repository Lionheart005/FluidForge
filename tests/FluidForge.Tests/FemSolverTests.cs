using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class FemSolverTests : IDisposable
    {
        private readonly string _tempRoot;

        public FemSolverTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_solver_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("PLA_FDM_XY", 3250.0, 0.36, 1240.0, 52.5)]
        [InlineData("pla_fdm_z", 3071.0, 0.36, 1240.0, 33.1)]
        [InlineData("CPE_FDM_XY", 1863.0, 0.38, 1270.0, 45.3)]
        [InlineData("CPE_FDM_Z", 1632.0, 0.38, 1270.0, 18.4)]
        [InlineData("PA12_SLS", 1650.0, 0.40, 930.0, 42.0)]
        [InlineData("alsi10mg_lpbf_asbuilt", 68000.0, 0.33, 2670.0, 205.0)]
        [InlineData("AlSi10Mg_LPBF_StressRelieved", 66000.0, 0.33, 2670.0, 165.0)]
        [InlineData("Steel_316L_Wrought", 193000.0, 0.30, 8000.0, 170.0)]
        [InlineData("Steel_316L_LPBF", 193000.0, 0.30, 7970.0, 450.0)]
        [InlineData("Ti6Al4V_Wrought", 113800.0, 0.342, 4430.0, 828.0)]
        [InlineData("Ti6Al4V_LPBF", 110000.0, 0.34, 4430.0, 825.0)]
        public void MaterialLibrary_Resolves_All_Curated_Materials_CaseInsensitively(
            string name, double expectedE, double expectedNu, double expectedRho, double expectedYield)
        {
            Assert.True(MaterialLibrary.TryGet(name, out MaterialSpec? spec));
            Assert.NotNull(spec);
            Assert.Equal(expectedE, spec!.YoungsModulusMPa, 6);
            Assert.Equal(expectedNu, spec.PoissonsRatio, 6);
            Assert.Equal(expectedRho, spec.DensityKgM3, 6);
            Assert.Equal(expectedYield, spec.YieldStrengthMPa, 6);
        }

        private static System.Text.Json.Nodes.JsonObject MaterialOverlay(string preset = "AlSi10Mg_LPBF_StressRelieved")
            => new() { ["Material"] = new System.Text.Json.Nodes.JsonObject { ["Preset"] = preset } };

        [Fact]
        public void MaterialLibrary_Every_Entry_Has_Source_And_Condition()
        {
            foreach (MaterialSpec spec in MaterialLibrary.All)
            {
                Assert.False(string.IsNullOrWhiteSpace(spec.Source), $"{spec.Name} has no Source.");
                Assert.False(string.IsNullOrWhiteSpace(spec.Condition), $"{spec.Name} has no Condition.");
            }
        }

        [Theory]
        [InlineData("PLA", "PLA_FDM_Z")]
        [InlineData("PETG", "CPE_FDM_Z")]
        [InlineData("AlSi10Mg", "AlSi10Mg_LPBF_StressRelieved")]
        [InlineData("Steel_316L", "Steel_316L_Wrought")]
        [InlineData("Ti6Al4V", "Ti6Al4V_LPBF")]
        public void MaterialLibrary_Legacy_Names_Resolve_To_The_Conservative_Condition(string legacy, string expected)
        {
            Assert.True(MaterialLibrary.TryGet(legacy, out MaterialSpec? spec));
            Assert.Equal(expected, spec!.Name);
            // Conservative = the lowest design strength among the entries of that material family.
            string family = expected.Split('_')[0];
            double minStrength = MaterialLibrary.All.Where(m => m.Name.StartsWith(family + "_", StringComparison.Ordinal)).Min(m => m.YieldStrengthMPa);
            Assert.Equal(minStrength, spec.YieldStrengthMPa, 6);
        }

        [Fact]
        public void FemMaterialOptions_ResolveEffective_Applies_Overrides_And_Rejects_Invalid_Values()
        {
            var opts = new FemMaterialOptions
            {
                Preset = "Ti6Al4V_LPBF",
                Name = "CustomTi",
                YoungsModulusMPa = 120000.0,
                YieldStrengthMPa = 950.0
            };

            ResolvedFemMaterial resolved = opts.ResolveEffective();
            Assert.Equal("CustomTi", resolved.Name);
            Assert.Equal(120000.0, resolved.YoungsModulusMPa, 6);
            Assert.Equal(0.34, resolved.PoissonsRatio, 6);
            Assert.Equal(4430.0, resolved.DensityKgM3, 6);
            Assert.Equal(950.0, resolved.YieldStrengthMPa, 6);
            Assert.Equal(4430.0 * 1e-12, resolved.DensityTonnePerMm3, 15);
            Assert.Contains("overrid", resolved.Source, StringComparison.OrdinalIgnoreCase);

            var badPreset = new FemMaterialOptions { Preset = "Unobtainium" };
            Assert.Throws<InvalidOperationException>(() => badPreset.ResolveEffective());

            var badNu = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved", PoissonsRatio = 0.5 };
            Assert.Throws<InvalidOperationException>(() => badNu.ResolveEffective());
        }

        [Fact]
        public void FemMaterialOptions_Preset_Without_Name_Is_Labelled_With_The_Preset_Not_AlSi10Mg()
        {
            // Regression: Name used to default to "AlSi10Mg", so a PLA preset was written as ALSI10MG into the deck.
            ResolvedFemMaterial pla = new FemMaterialOptions { Preset = "PLA_FDM_XY" }.ResolveEffective();
            Assert.Equal("PLA_FDM_XY", pla.Name);
            Assert.Equal(3250.0, pla.YoungsModulusMPa, 6);
            Assert.Equal("FDM XY", pla.Condition);

            ResolvedFemMaterial named = new FemMaterialOptions { Preset = "PLA_FDM_XY", Name = "Bracket PLA" }.ResolveEffective();
            Assert.Equal("Bracket PLA", named.Name);
        }

        [Fact]
        public void FemMaterialOptions_Custom_Material_Requires_All_Four_Properties()
        {
            var incomplete = new FemMaterialOptions { Name = "MyAlloy", YoungsModulusMPa = 90000.0, PoissonsRatio = 0.3 };
            var ex = Assert.Throws<InvalidOperationException>(() => incomplete.ResolveEffective());
            Assert.Contains("[CONFIG]", ex.Message);
            Assert.Contains("DensityKgM3", ex.Message);
            Assert.Contains("YieldStrengthMPa", ex.Message);
            Assert.StartsWith("[CONFIG] FEM material 'MyAlloy' has no 'Preset' and is missing DensityKgM3, YieldStrengthMPa.", ex.Message);

            var complete = new FemMaterialOptions
            {
                Name = "MyAlloy", YoungsModulusMPa = 90000.0, PoissonsRatio = 0.3, DensityKgM3 = 5000.0, YieldStrengthMPa = 300.0
            };
            ResolvedFemMaterial r = complete.ResolveEffective();
            Assert.Equal("MyAlloy", r.Name);
            Assert.Equal("Custom", r.Condition);

            ResolvedFemMaterial unnamed = new FemMaterialOptions
            {
                YoungsModulusMPa = 90000.0, PoissonsRatio = 0.3, DensityKgM3 = 5000.0, YieldStrengthMPa = 300.0
            }.ResolveEffective();
            Assert.Equal("CustomMaterial", unnamed.Name);
        }

        [Fact]
        public void FemOptions_Validate_Rejects_Unimplemented_CfdSurfacePressure_LoadSource()
        {
            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                BoundaryConditions =
                {
                    new FemBoundaryConditionSpec { Zone = "wall", Type = FemBoundaryConditionType.Pressure, LoadSource = FemLoadSource.CfdSurfacePressureField }
                }
            };
            var ex = Assert.Throws<InvalidOperationException>(() => options.Validate());
            Assert.Contains("[CONFIG]", ex.Message);
            Assert.Contains("CfdSurfacePressureField", ex.Message);

            options.BoundaryConditions[0].LoadSource = FemLoadSource.Fixed;
            options.BoundaryConditions[0].PressureMPa = 1.0;
            Assert.Empty(options.Validate());
        }

        [Fact]
        public void FemOptions_Validate_Warns_For_Pinned_And_Linear_Elements()
        {
            var options = new FemOptions
            {
                ElementOrder = 1,
                Material = new FemMaterialOptions { Preset = "Steel_316L_Wrought" },
                BoundaryConditions = { new FemBoundaryConditionSpec { Zone = "base", Type = FemBoundaryConditionType.Pinned } }
            };
            IReadOnlyList<string> warnings = options.Validate();
            Assert.Contains(warnings, w => w.Contains("Pinned", StringComparison.Ordinal) && w.Contains("identical to 'Fixed'", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains("C3D4", StringComparison.Ordinal));
        }

        [Fact]
        public void SolverStageFactory_Fails_Fast_On_Unsupported_LoadSource()
        {
            var context = new ProjectContext("FemStageLoadSource", null, null, SimulationConfig.CreateDefault(), new ProjectConfig());
            var dtos = new List<StageConfigDto>
            {
                new()
                {
                    Id = "Fem", Solver = "CalculiX",
                    SolverOverrides = System.Text.Json.Nodes.JsonNode.Parse(
                        "{\"Material\":{\"Preset\":\"PA12_SLS\"},\"BoundaryConditions\":[{\"Zone\":\"w\",\"Type\":\"Pressure\",\"LoadSource\":\"CfdSurfacePressureField\"}]}")!.AsObject()
                }
            };
            var ex = Assert.Throws<InvalidOperationException>(() => SolverStageFactory.Default.BuildStages(context, dtos));
            Assert.Contains("LoadSource", ex.Message);
        }

        [Fact]
        public void SolverStageFactory_Registers_CalculiX_And_Fem_And_Applies_Stage_Preset()
        {
            Assert.True(SolverStageFactory.Default.CanResolve("CalculiX"));
            Assert.True(SolverStageFactory.Default.CanResolve("Fem"));

            var context = new ProjectContext("FemStageTest", null, null, SimulationConfig.CreateDefault(), new ProjectConfig());
            var dtos = new List<StageConfigDto>
            {
                new() { Id = "FemFast", Solver = "CalculiX", Preset = "Fem:StaticLinear:FastConcept", SolverOverrides = MaterialOverlay() },
                new() { Id = "FemFine", Solver = "Fem", Preset = "Fem:StaticLinear:VerificationFine", SolverOverrides = MaterialOverlay() }
            };

            SolverStage[] stages = SolverStageFactory.Default.BuildStages(context, dtos);
            Assert.Equal(2, stages.Length);

            var fastMesher = Assert.IsType<GmshFemMesher>(stages[0].Mesher);
            Assert.IsType<CalculixSolver>(stages[0].Solver);
            // Every FEM preset uses quadratic C3D10 and relative sizing (no absolute millimetres).
            Assert.Equal(2, fastMesher.Options.ElementOrder);
            Assert.Null(fastMesher.Options.TargetElementSizeMm);
            Assert.Equal(12.0, fastMesher.Options.ElementsPerCharacteristicLength, 6);
            Assert.Equal(1.0, fastMesher.Options.ElementsThroughThickness, 6);
            Assert.False(fastMesher.Options.MeshConvergenceCheck);
            Assert.False(fastMesher.Options.OptimizeNetgen);

            var fineMesher = Assert.IsType<GmshFemMesher>(stages[1].Mesher);
            Assert.IsType<CalculixSolver>(stages[1].Solver);
            Assert.Equal(2, fineMesher.Options.ElementOrder);
            Assert.Null(fineMesher.Options.TargetElementSizeMm);
            Assert.Equal(50.0, fineMesher.Options.ElementsPerCharacteristicLength, 6);
            Assert.Equal(3.0, fineMesher.Options.ElementsThroughThickness, 6);
            Assert.Equal(48, fineMesher.Options.MeshSizeFromCurvature);
            Assert.True(fineMesher.Options.MeshConvergenceCheck);
            Assert.True(fineMesher.Options.OptimizeNetgen);
        }

        [Fact]
        public void Msh2_C3D10_Swaps_Nodes_9_And_10_And_Repairs_Inverted_Tet()
        {
            // Reference positively-oriented tet: p0=(0,0,0), p1=(10,0,0), p2=(0,10,0), p3=(0,0,10)
            // We intentionally write it INVERTED in MSH2 (swapping p1 and p2) to test BOTH:
            //   1) Gmsh->CalculiX swap of nodes 9 & 10
            //   2) Orientation repair (swap corners 1<->2, mids 4<->6 and 8<->9)
            string mshPath = Path.Combine(_tempRoot, "c3d10_inverted.msh");
            File.WriteAllText(mshPath, """
                $MeshFormat
                2.2 0 8
                $EndMeshFormat
                $Nodes
                10
                1 0 0 0
                2 10 0 0
                3 0 10 0
                4 0 0 10
                5 5 0 0
                6 5 5 0
                7 0 5 0
                8 0 0 5
                9 0 5 5
                10 5 0 5
                $EndNodes
                $Elements
                2
                1 11 2 1 1 1 2 3 4 5 6 7 8 9 10
                2 11 2 1 1 1 3 2 4 7 6 5 8 10 9
                $EndElements
                """);

            var (nodes, elements, minJac, totalVol) = GmshFemMesher.ParseAndValidateMsh2(mshPath, expectedOrder: 2, minJacobianThreshold: 0.05);

            Assert.Equal(10, nodes.Count);
            Assert.Equal(2, elements.Count);
            Assert.True(minJac > 0.5);
            Assert.Equal(2.0 * (1000.0 / 6.0), totalVol, 4);

            // Element 1 (originally positive): Gmsh 9=node9(34), 10=node10(24) -> CalculiX 9=node10(24), 10=node9(34)
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 10, 9 }, elements[0].Nodes);

            // Element 2 (originally inverted: corners 1,3,2,4 with Gmsh mids 7=13, 6=32, 5=21, 8=14, 10=24, 9=34)
            // After Gmsh->CalculiX swap (9<->10): [1, 3, 2, 4, 7, 6, 5, 8, 9, 10]
            // After orientation repair (1<->2, 4<->6, 8<->9): [1, 2, 3, 4, 5, 6, 7, 8, 10, 9]
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 10, 9 }, elements[1].Nodes);
        }

        [Fact]
        public void CleanStlTriangles_Removes_Exact_Duplicates_And_Degenerates_Without_Dropping_Distinct_Triangles()
        {
            var t1 = new StlTriangle(new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0));
            var t1CyclicDup = new StlTriangle(new Vector3(1, 0, 0), new Vector3(0, 1, 0), new Vector3(0, 0, 0));
            var tDegenerate = new StlTriangle(new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(2, 0, 0));
            var tDistinct = new StlTriangle(new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(0, 0, 1));

            var input = new List<StlTriangle> { t1, t1CyclicDup, tDegenerate, tDistinct };
            // Also add 5,000 distinct non-degenerate triangles to verify exact ValueTuple keys drop zero valid facets
            for (int i = 1; i <= 5000; i++)
            {
                float z = i * 0.01f;
                input.Add(new StlTriangle(new Vector3(0, 0, z), new Vector3(1, 0, z), new Vector3(0, 1, z)));
            }

            List<StlTriangle> cleaned = GmshFemMesher.CleanStlTriangles(input, scale: 1f);
            Assert.Equal(5002, cleaned.Count);
        }

        [Fact]
        public void Msh2_Degenerate_Sliver_Throws_FemInvertedElement()
        {
            string mshPath = Path.Combine(_tempRoot, "degenerate.msh");
            File.WriteAllText(mshPath, """
                $MeshFormat
                2.2 0 8
                $EndMeshFormat
                $Nodes
                4
                1 0 0 0
                2 10 0 0
                3 0 10 0
                4 1 1 0
                $EndNodes
                $Elements
                1
                1 4 2 1 1 1 2 3 4
                $EndElements
                """);

            var ex = Assert.Throws<MeshGenerationException>(
                () => GmshFemMesher.ParseAndValidateMsh2(mshPath, expectedOrder: 1, minJacobianThreshold: 0.05));
            Assert.Equal("FemInvertedElement", ex.ReasonCode);
        }

        [Fact]
        public void FemZoneMatcher_Supports_All_BoundaryZoneShapes_Including_Plane_And_PatchStl()
        {
            var box = new BoundaryZoneSpec("box", BoundaryZoneRole.Mount, BoundaryZoneShape.Box,
                Origin: new Vector3(10, 0, 0), SizeMm: new Vector3(4, 4, 4));
            Assert.True(FemZoneMatcher.ContainsPoint(box, new Vector3(11.5f, 1.5f, -1.5f)));
            Assert.False(FemZoneMatcher.ContainsPoint(box, new Vector3(13f, 0f, 0f)));

            var cyl = new BoundaryZoneSpec("cyl", BoundaryZoneRole.Load, BoundaryZoneShape.Cylinder,
                Origin: Vector3.Zero, Axis: Vector3.UnitZ, InnerRadiusMm: 19.5f, RadiusMm: 20.5f, LengthMm: 40f);
            Assert.True(FemZoneMatcher.ContainsPoint(cyl, new Vector3(20f, 0f, 20f)));
            Assert.False(FemZoneMatcher.ContainsPoint(cyl, new Vector3(15f, 0f, 20f)));
            Assert.False(FemZoneMatcher.ContainsPoint(cyl, new Vector3(20f, 0f, 45f)));

            var ring = new BoundaryZoneSpec("ring", BoundaryZoneRole.Mount, BoundaryZoneShape.Ring,
                Origin: Vector3.Zero, Axis: Vector3.UnitX, InnerRadiusMm: 10f, RadiusMm: 15f, LengthMm: 4f);
            Assert.True(FemZoneMatcher.ContainsPoint(ring, new Vector3(1.5f, 12f, 0f)));
            Assert.False(FemZoneMatcher.ContainsPoint(ring, new Vector3(5f, 12f, 0f)));

            var halfSpace = new BoundaryZoneSpec("hs", BoundaryZoneRole.NonDesign, BoundaryZoneShape.HalfSpace,
                Origin: new Vector3(50, 0, 0), Axis: Vector3.UnitX);
            Assert.True(FemZoneMatcher.ContainsPoint(halfSpace, new Vector3(60, 0, 0)));
            Assert.False(FemZoneMatcher.ContainsPoint(halfSpace, new Vector3(40, 0, 0)));

            var planeNoClip = new BoundaryZoneSpec("plane", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                Origin: new Vector3(0, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.1f);
            Assert.True(FemZoneMatcher.ContainsPoint(planeNoClip, new Vector3(0.05f, 50f, -20f)));
            Assert.False(FemZoneMatcher.ContainsPoint(planeNoClip, new Vector3(0.5f, 0f, 0f)));

            var planeClipped = new BoundaryZoneSpec("plane_clip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane,
                Origin: new Vector3(100, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.1f, RadiusMm: 10f);
            Assert.True(FemZoneMatcher.ContainsPoint(planeClipped, new Vector3(100f, 6f, 6f)));
            Assert.False(FemZoneMatcher.ContainsPoint(planeClipped, new Vector3(100f, 12f, 0f)));

            var patchTris = new[] { new StlTriangle(new Vector3(0, 0, 0), new Vector3(10, 0, 0), new Vector3(0, 10, 0)) };
            var patchZone = new BoundaryZoneSpec("patch", BoundaryZoneRole.Load, BoundaryZoneShape.PatchStl, LengthMm: 0.2f);
            Assert.True(FemZoneMatcher.ContainsPoint(patchZone, new Vector3(2f, 2f, 0.1f), patchTris));
            Assert.False(FemZoneMatcher.ContainsPoint(patchZone, new Vector3(2f, 2f, 1.0f), patchTris));
        }

        [Fact]
        public void Consistent_ForceWeights_Distribute_T6_To_MidEdge_And_T3_To_Corners()
        {
            var faceT6 = new FemSurfaceFace(1, "S1", 1, 2, 3, new[] { 5, 6, 7 }, AreaMm2: 50.0);
            var wT6 = GmshFemMesher.ComputeConsistentForceWeights(new[] { 1, 2, 3, 5, 6, 7 }, new[] { faceT6 }, elementOrder: 2);
            Assert.Equal(3, wT6.Count);
            Assert.False(wT6.ContainsKey(1));
            Assert.Equal(1.0 / 3.0, wT6[5], 6);
            Assert.Equal(1.0 / 3.0, wT6[6], 6);
            Assert.Equal(1.0 / 3.0, wT6[7], 6);

            var faceT3 = new FemSurfaceFace(1, "S1", 1, 2, 3, Array.Empty<int>(), AreaMm2: 50.0);
            var wT3 = GmshFemMesher.ComputeConsistentForceWeights(new[] { 1, 2, 3 }, new[] { faceT3 }, elementOrder: 1);
            Assert.Equal(3, wT3.Count);
            Assert.Equal(1.0 / 3.0, wT3[1], 6);
            Assert.Equal(1.0 / 3.0, wT3[2], 6);
            Assert.Equal(1.0 / 3.0, wT3[3], 6);
        }

        [Fact]
        public void CalculixDeckGenerator_Emits_Valid_SI_mm_Deck_With_All_BC_Types_And_Gravity()
        {
            string dir = Path.Combine(_tempRoot, "deck");
            Directory.CreateDirectory(dir);

            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                GravityMmS2 = new[] { 0.0, 0.0, -9810.0 },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1.0, 0.0 } },
                    new() { Zone = "oblique", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 1.0, 0.0 } },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -100.0 } },
                    new() { Zone = "bore", Type = FemBoundaryConditionType.Pressure, PressureMPa = 10.0 }
                }
            };

            var meta = new FemMeshMeta
            {
                ZoneNodes = new Dictionary<string, List<int>>
                {
                    ["root"] = new() { 1, 2 },
                    ["sym_y"] = new() { 3 },
                    ["oblique"] = new() { 4 },
                    ["tip"] = new() { 5, 6 },
                    ["bore"] = new() { 7, 8 }
                },
                ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>
                {
                    ["tip"] = new() { [5] = 0.4, [6] = 0.6 }
                }
            };

            string jobPath = CalculixDeckGenerator.Generate(dir, "mesh.inp", options, meta);
            string deck = File.ReadAllText(jobPath);

            Assert.Contains("*INCLUDE, INPUT=mesh.inp", deck);
            Assert.Contains("*TRANSFORM, NSET=N_OBLIQUE, TYPE=R", deck);
            Assert.Contains("66000, 0.33", deck);
            Assert.Contains("2.67E-09", deck);
            Assert.Contains("N_ROOT, 1, 3, 0.0", deck);
            Assert.Contains("N_SYM_Y, 2, 2, 0.0", deck);
            Assert.Contains("N_OBLIQUE, 1, 1, 0.0", deck);
            Assert.Contains("*CLOAD", deck);
            Assert.Contains("5, 3, -40", deck);
            Assert.Contains("6, 3, -60", deck);
            Assert.Contains("*DSLOAD", deck);
            Assert.Contains("SURF_BORE, P, 10", deck);
            Assert.Contains("EALL, GRAV, 9810, 0, 0, -1", deck);
            Assert.Contains("*EL PRINT, ELSET=EALL, TOTALS=ONLY", deck);
            // ELSE (element energy) is totalled by ccx; ENER is a per-integration-point density and never totalled.
            Assert.Contains("ELSE, EVOL", deck);
            Assert.Contains("*STATIC" + Environment.NewLine, deck);

            string iterDeck = File.ReadAllText(CalculixDeckGenerator.Generate(dir, "mesh.inp", options, meta, iterativeSolver: true));
            Assert.Contains("*STATIC, SOLVER=ITERATIVE CHOLESKY", iterDeck);
        }

        [Fact]
        public void CalculixResultParser_Conservative_Peak_Explicit_Exclusion_DatEnergy_And_Gates()
        {
            string dir = Path.Combine(_tempRoot, "parse");
            Directory.CreateDirectory(dir);

            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, 0, 0),    // Fixed clamp node -> excluded
                [2] = new(2, 2, 0, 0),    // Within 5 mm clamp exclusion -> excluded
                [3] = new(3, 50, 0, 0),   // Free interior node -> included
                [4] = new(4, 100, 0, 0)   // Tip node -> included
            };

            string frdPath = Path.Combine(dir, "job.frd");
            // Fixed-width CalculiX lines with adjacent negative values (no whitespace between numbers)
            File.WriteAllText(frdPath, string.Join("\n", new[]
            {
                " -4  DISP        4    1",
                " -1         1 0.00000E+00 0.00000E+00 0.00000E+00",
                " -1         2 1.00000E-03-2.00000E-03-5.00000E-03",
                " -1         3 1.00000E-02-2.00000E-02-2.50000E-01",
                " -1         4 2.00000E-02-1.00000E-02-5.75000E-01",
                " -3",
                " -4  STRESS      6    1",
                " -1         1 5.00000E+02 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                " -1         2 3.00000E+02 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                " -1         3 8.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                " -1         4 2.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                " -3"
            }));

            string datPath = Path.Combine(dir, "job.dat");
            File.WriteAllText(datPath, """
                 total internal energy for set EALL and time  0.1000000E+01

                        2.875000E+01

                 total volume for set EALL and time  0.1000000E+01

                        1.000000E+04
                """);

            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                ClampExclusionRadiusMm = 5.0,
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
                }
            };
            var meta = new FemMeshMeta
            {
                BBoxDiagonalMm = 100.0,
                TotalVolumeMm3 = 10000.0,
                EffectiveTargetElementSizeMm = 2.5,
                ZoneNodes = new Dictionary<string, List<int>> { ["root"] = new() { 1 } }
            };

            FemParseResult res = CalculixResultParser.Parse(frdPath, datPath, nodes, options, meta);

            // Conservative peak (gates, safety factor) covers ALL nodes: an explicit exclusion never hides the
            // critical section; the explicit 5 mm exclusion only affects the evaluated peak.
            Assert.Equal(500.0, res.MaxVonMisesRawMPa, 3);
            Assert.Equal(500.0, res.MaxVonMisesMPa, 3);
            Assert.Equal(80.0, res.MaxVonMisesEvalMPa, 3);
            Assert.Equal(2, res.ExcludedStressNodeCount);
            Assert.Equal(0.5, res.ExcludedStressVolumeFraction, 6); // no elements given -> node-count weights
            Assert.Equal(500.0, res.VonMisesP99MPa, 3);
            Assert.True(res.VonMisesPNormMPa > 0.0 && res.VonMisesPNormMPa < 500.0);
            Assert.Equal(Math.Sqrt(0.02 * 0.02 + 0.01 * 0.01 + 0.575 * 0.575), res.MaxDisplacementMm, 5);
            Assert.Equal(0.02875, res.ComplianceJ, 6);
            Assert.Equal(0.02875, res.StrainEnergyJ, 6);
            Assert.Equal(57.5, res.ComplianceNmm, 6); // f^T u = 2U in N·mm
            Assert.Equal(10000.0 * 2670.0 * 1e-9, res.MassKg, 6);
            Assert.Equal(165.0 / 500.0, res.MinSafetyFactor, 4);

            // Rigid-body gate
            string rigidFrd = Path.Combine(dir, "rigid.frd");
            File.WriteAllText(rigidFrd, """
                 -4  DISP        4    1
                 -1         1 0.00000E+00 0.00000E+00 5.00000E+03
                 -3
                """);
            var rigidEx = Assert.Throws<FemSolveException>(() => CalculixResultParser.Parse(rigidFrd, null, nodes, options, meta));
            Assert.Equal("FemRigidBody", rigidEx.ReasonCode);

            // NaN gate
            string nanFrd = Path.Combine(dir, "nan.frd");
            File.WriteAllText(nanFrd, """
                 -4  DISP        4    1
                 -1         1 NaN 0.0 0.0
                 -3
                """);
            var nanEx = Assert.Throws<FemSolveException>(() => CalculixResultParser.Parse(nanFrd, null, nodes, options, meta));
            Assert.Equal("FemNonFiniteResult", nanEx.ReasonCode);
        }

        [Fact]
        public void CalculixVtuWriter_And_Solver_EndToEnd_Mocked_With_Compactor()
        {
            string workDir = Path.Combine(_tempRoot, "e2e_mock");
            Directory.CreateDirectory(workDir);

            // Minimal STL
            string stlPath = Path.Combine(workDir, "tet.stl");
            StlWriter.WriteBinary(stlPath, new[]
            {
                new StlTriangle(new Vector3(0,0,0), new Vector3(10,0,0), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,0,0), new Vector3(0,0,10), new Vector3(10,0,0)),
                new StlTriangle(new Vector3(10,0,0), new Vector3(0,0,10), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,10,0), new Vector3(0,0,10), new Vector3(0,0,0))
            });

            var mockRunner = new FakeFemCommandRunner();
            var options = new FemOptions
            {
                ElementOrder = 2,
                KeepRawFrd = true,
                ExportVtu = true,
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "base", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "apex", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -10.0 } }
                }
            };

            var geo = new GeometryResult
            {
                StlPath = stlPath,
                BoundaryZones =
                {
                    new("base", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.1f),
                    new("apex", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0,0,10), Axis: Vector3.UnitZ, LengthMm: 0.1f)
                }
            };

            var mesher = new GmshFemMesher(options, mockRunner);
            var req = new MeshRequest(stlPath, 1, 1, SimulationConfig.CreateDefault(), 1.0f, workDir, Geometry: geo);
            string meshInp = mesher.GenerateMesh(req);

            Assert.True(File.Exists(meshInp));
            Assert.Equal(1f, mesher.LastMeshMetrics["MeshCells"]);
            Assert.Equal(10f, mesher.LastMeshMetrics["Fem_Nodes"]);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_Elements"]);
            Assert.True(mesher.LastMeshMetrics["Fem_MinJacobian"] > 0.5f);

            var solver = new CalculixSolver(options, mockRunner);
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, SimulationConfig.CreateDefault(), workDir);

            Assert.True(record.PassiveParameters.ContainsKey("Fem_MaxVonMisesMPa"));
            Assert.True(record.PassiveParameters.ContainsKey("Fem_MaxDisplacementMm"));
            Assert.True(record.PassiveParameters.ContainsKey("Fem_ComplianceJ"));
            Assert.True(record.PassiveParameters.ContainsKey("Fem_MassKg"));
            Assert.True(record.PassiveParameters.ContainsKey("Fem_MinSafetyFactor"));
            Assert.True(record.PassiveParameters["Fem_EquilibriumError"] < 1e-6f);
            Assert.True(record.PassiveParameters["Fem_EnergyError"] < 1e-6f);
            Assert.Equal(0f, record.PassiveParameters["Fem_BudgetCapped"]);
            Assert.Equal(1f, record.PassiveParameters["Fem_BudgetScaleFactor"]);
            Assert.True(record.Artifacts.TryGetValue("case.fem", out string? caseDir));

            // Element-budget flags of a scaled mesh reach the record and fem_summary.json
            options.MaxElements = 1000;
            options.MinWallThicknessMm = 10; // governs the floor only: h = L_ref / 25 = 0.69 mm
            var cappedRecord = new ModelRecord { Iteration = 1, Variant = 2 };
            string cappedInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 2, SimulationConfig.CreateDefault(), 1.0f, workDir, Geometry: geo));
            solver.Solve(cappedInp, cappedRecord, SimulationConfig.CreateDefault(), workDir);
            Assert.Equal(1f, cappedRecord.PassiveParameters["Fem_BudgetCapped"]);
            Assert.True(cappedRecord.PassiveParameters["Fem_BudgetScaleFactor"] > 1f);
            using (var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(cappedRecord.Artifacts["case.fem"], "fem_summary.json"))))
            {
                Assert.Equal(1, summary.RootElement.GetProperty("Fem_BudgetCapped").GetInt32());
                Assert.True(summary.RootElement.GetProperty("Fem_BudgetScaleFactor").GetDouble() > 1.0);
            }
            Assert.True(record.Artifacts.TryGetValue("field.fem.vtu", out string? vtuPath));
            Assert.True(File.Exists(vtuPath));

            // Validate generated VTU XML structure
            XDocument vtuXml = XDocument.Load(vtuPath!);
            Assert.Equal("VTKFile", vtuXml.Root?.Name.LocalName);
            Assert.Contains("Displacement_mm", File.ReadAllText(vtuPath!));
            Assert.Contains("VonMises_MPa", File.ReadAllText(vtuPath!));
            Assert.Contains("StressExcluded", File.ReadAllText(vtuPath!));
            Assert.Contains("24", vtuXml.Descendants("DataArray").First(e => (string?)e.Attribute("Name") == "types").Value);

            // Test ISolverArtifactCompactor prunes .frd/.cvg/.sta/.12d and retains .vtu & summary
            File.WriteAllText(Path.Combine(caseDir!, "job.cvg"), "cvg");
            File.WriteAllText(Path.Combine(caseDir!, "job.sta"), "sta");
            File.WriteAllText(Path.Combine(caseDir!, "job.12d"), "12d");

            var storage = new StorageConfig { CompactionMode = "DeleteProcessors" };
            CompactionResult dry = solver.Compact(record, storage, dryRun: true);
            Assert.True(dry.Succeeded);
            Assert.True(dry.BytesFreed > 0);
            Assert.True(File.Exists(Path.Combine(caseDir!, "job.frd")));

            CompactionResult real = solver.Compact(record, storage, dryRun: false);
            Assert.True(real.Succeeded);
            Assert.False(File.Exists(Path.Combine(caseDir!, "job.frd")));
            Assert.False(File.Exists(Path.Combine(caseDir!, "job.cvg")));
            Assert.False(File.Exists(Path.Combine(caseDir!, "job.sta")));
            Assert.False(File.Exists(Path.Combine(caseDir!, "job.12d")));
            Assert.True(File.Exists(vtuPath));
            Assert.True(File.Exists(Path.Combine(caseDir!, "fem_summary.json")));
        }

        internal sealed class FakeFemCommandRunner : IFemCommandRunner
        {
            public FemCommandResult Run(
                string executable,
                string arguments,
                string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null,
                int timeoutSeconds = 600)
            {
                if (executable.Contains("gmsh", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(Path.Combine(workingDirectory, "mesh.msh"), """
                        $MeshFormat
                        2.2 0 8
                        $EndMeshFormat
                        $Nodes
                        10
                        1 0 0 0
                        2 10 0 0
                        3 0 10 0
                        4 0 0 10
                        5 5 0 0
                        6 5 5 0
                        7 0 5 0
                        8 0 0 5
                        9 0 5 5
                        10 5 0 5
                        $EndNodes
                        $Elements
                        1
                        1 11 2 1 1 1 2 3 4 5 6 7 8 9 10
                        $EndElements
                        """);
                    return new FemCommandResult(0, "gmsh ok", "", false, TimeSpan.FromMilliseconds(5));
                }

                // CalculiX mock
                var frd = new StringBuilder();
                frd.AppendLine(" -4  DISP        4    1");
                // Physically consistent mock: supported base nodes (z = 0) do not move, the loaded apex moves -0.01 mm,
                // mid-height nodes -0.005 mm; reactions balance the -10 N load and 1/2 f^T u equals the strain energy.
                for (int i = 1; i <= 10; i++)
                {
                    double uz = i is 1 or 2 or 3 or 5 or 6 or 7 ? 0.0 : (i == 4 ? -0.01 : -0.005);
                    frd.AppendLine(string.Format(CultureInfo.InvariantCulture, " -1{0,10} 0.00000E+00 0.00000E+00{1,12}", i, uz.ToString("0.00000E+00", CultureInfo.InvariantCulture)));
                }
                frd.AppendLine(" -3");
                frd.AppendLine(" -4  STRESS      6    1");
                for (int i = 1; i <= 10; i++)
                    frd.AppendLine(string.Format(CultureInfo.InvariantCulture, " -1{0,10} 4.50000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00", i));
                frd.AppendLine(" -3");
                File.WriteAllText(Path.Combine(workingDirectory, "job.frd"), frd.ToString());

                File.WriteAllText(Path.Combine(workingDirectory, "job.dat"), """
                     total internal energy for set EALL and time  0.1000000E+01

                            5.000000E-02

                     total volume for set EALL and time  0.1000000E+01

                            1.666667E+02

                     total force (fx,fy,fz) for set N_FF_SUPPORTS and time  0.1000000E+01

                            0.000000E+00  0.000000E+00  1.000000E+01
                    """);

                return new FemCommandResult(0, "ccx ok", "", false, TimeSpan.FromMilliseconds(5));
            }
        }
    }
}
