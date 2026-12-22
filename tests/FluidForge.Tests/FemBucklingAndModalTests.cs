using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Unit tests for WP5.3.2 Linear Buckling (*BUCKLE) & Modal Frequency (*FREQUENCY):
    /// FemOptions validation, CalculiX deck generation, .dat eigenvalue/buckling factor parsing
    /// (including negative load-reversal factors), and VTU mode-shape export.
    /// </summary>
    public sealed class FemBucklingAndModalTests : IDisposable
    {
        private readonly string _tempRoot;

        public FemBucklingAndModalTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_wp532_unit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static FemOptions MakeBaseOptions(FemAnalysisType analysisType) => new()
        {
            AnalysisType = analysisType,
            Material = new FemMaterialOptions
            {
                Name = "Steel",
                YoungsModulusMPa = 210_000.0,
                PoissonsRatio = 0.3,
                DensityKgM3 = 7850.0,
                YieldStrengthMPa = 250.0
            },
            BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -1000.0, 0.0, 0.0 } }
            }
        };

        private static FemMeshMeta MakeSyntheticMeta() => new()
        {
            NodeCount = 10,
            ElementCount = 2,
            SupportNodeCount = 3,
            BBoxDiagonalMm = 200.5,
            TotalVolumeMm3 = 20_000.0,
            ZoneNodes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase)
            {
                ["root"] = new() { 1, 2, 3 },
                ["tip"] = new() { 8, 9, 10 }
            },
            ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase)
            {
                ["tip"] = new() { [8] = 1.0 / 3.0, [9] = 1.0 / 3.0, [10] = 1.0 / 3.0 }
            }
        };

        // -------------------------------------------------------------------------
        // 1. FemOptions validation
        // -------------------------------------------------------------------------

        [Fact]
        public void Validate_Allows_Frequency_With_Supports_Only_And_Rejects_No_Supports()
        {
            FemOptions ok = MakeBaseOptions(FemAnalysisType.Frequency);
            ok.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
            };
            IReadOnlyList<string> warnings = ok.Validate();
            Assert.Empty(warnings);

            FemOptions noSupport = MakeBaseOptions(FemAnalysisType.Frequency);
            noSupport.BoundaryConditions = new List<FemBoundaryConditionSpec>();
            var ex = Assert.Throws<InvalidOperationException>(() => noSupport.Validate());
            Assert.Contains("support", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Validate_Buckling_Requires_Both_Supports_And_Loads()
        {
            FemOptions ok = MakeBaseOptions(FemAnalysisType.Buckling);
            Assert.Empty(ok.Validate());

            FemOptions noLoads = MakeBaseOptions(FemAnalysisType.Buckling);
            noLoads.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
            };
            var exLoad = Assert.Throws<InvalidOperationException>(() => noLoads.Validate());
            Assert.Contains("load", exLoad.Message, StringComparison.OrdinalIgnoreCase);

            FemOptions noSupports = MakeBaseOptions(FemAnalysisType.Buckling);
            noSupports.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -1000.0, 0.0, 0.0 } }
            };
            var exSup = Assert.Throws<InvalidOperationException>(() => noSupports.Validate());
            Assert.Contains("support", exSup.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(FemAnalysisType.Thermal)]
        [InlineData(FemAnalysisType.ThermoMechanical)]
        public void Validate_Rejects_Unsupported_Thermal_AnalysisTypes(FemAnalysisType type)
        {
            FemOptions opts = MakeBaseOptions(type);
            Assert.Throws<InvalidOperationException>(() => opts.Validate());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(51)]
        public void Validate_Rejects_OutOfRange_EigenModesCount(int count)
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.Frequency);
            opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
            };
            opts.EigenModesCount = count;
            Assert.Throws<InvalidOperationException>(() => opts.Validate());
        }

        [Theory]
        [InlineData(-1, 0)]
        [InlineData(51, 0)]
        [InlineData(0, -1)]
        [InlineData(0, 51)]
        public void Validate_Rejects_OutOfRange_Companion_Mode_Counts(int buckle, int modal)
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.StaticLinear);
            opts.ComputeBucklingModes = buckle;
            opts.ComputeModalModes = modal;
            Assert.Throws<InvalidOperationException>(() => opts.Validate());
        }

        // -------------------------------------------------------------------------
        // 2. Deck generation
        // -------------------------------------------------------------------------

        [Fact]
        public void DeckGenerator_Frequency_Standalone_Emits_Single_Frequency_Step_Without_IterativeSolver()
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.Frequency);
            opts.EigenModesCount = 8;
            opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
            };

            string dir = Path.Combine(_tempRoot, "deck_freq");
            Directory.CreateDirectory(dir);
            string inp = CalculixDeckGenerator.Generate(dir, "mesh.inp", opts, MakeSyntheticMeta(), FemEquationSolver.IterativeCholesky);
            string text = File.ReadAllText(inp);

            Assert.Contains("*FREQUENCY, SOLVER=SPOOLES\n8\n", text.Replace("\r\n", "\n"));
            Assert.DoesNotContain("ITERATIVE CHOLESKY", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("*STATIC", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("*BOUNDARY", text);
            Assert.Contains("*NODE FILE", text);
        }

        [Fact]
        public void DeckGenerator_Buckling_Standalone_Emits_Static_Preload_And_Buckle_Step_Without_IterativeOnBuckle()
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.Buckling);
            opts.EigenModesCount = 4;

            string dir = Path.Combine(_tempRoot, "deck_buckle");
            Directory.CreateDirectory(dir);
            string inp = CalculixDeckGenerator.Generate(dir, "mesh.inp", opts, MakeSyntheticMeta(), FemEquationSolver.IterativeCholesky);
            string text = File.ReadAllText(inp).Replace("\r\n", "\n");

            Assert.Contains("*STATIC, SOLVER=ITERATIVE CHOLESKY\n", text);
            Assert.Contains("*BUCKLE, SOLVER=SPOOLES\n4\n", text);
            Assert.DoesNotContain("*BUCKLE, SOLVER=ITERATIVE", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("*EL PRINT, ELSET=EALL, TOTALS=ONLY\nELSE, EVOL", text);
            Assert.Contains("RF\n", text);
        }

        [Fact]
        public void DeckGenerator_StaticLinear_With_Companions_And_Gravity_Clears_Dload_In_Frequency_Step()
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.StaticLinear);
            opts.GravityMmS2 = new[] { 0.0, 0.0, -9810.0 };
            opts.ComputeBucklingModes = 3;
            opts.ComputeModalModes = 5;

            string dir = Path.Combine(_tempRoot, "deck_companions");
            Directory.CreateDirectory(dir);
            string inp = CalculixDeckGenerator.Generate(dir, "mesh.inp", opts, MakeSyntheticMeta(), FemEquationSolver.Pastix);
            string text = File.ReadAllText(inp).Replace("\r\n", "\n");

            Assert.Contains("*STATIC, SOLVER=PASTIX\n", text);
            Assert.Contains("*BUCKLE, SOLVER=PASTIX\n3\n", text);
            Assert.Contains("*FREQUENCY, SOLVER=PASTIX\n5\n", text);

            // Verify *FREQUENCY step clears gravity via empty *DLOAD, OP=NEW
            int freqStart = text.IndexOf("*FREQUENCY", StringComparison.Ordinal);
            string freqBlock = text[freqStart..];
            Assert.Contains("*CLOAD, OP=NEW\n", freqBlock);
            Assert.Contains("*DSLOAD, OP=NEW\n", freqBlock);
            Assert.Contains("*DLOAD, OP=NEW\n*NODE FILE", freqBlock);
            Assert.DoesNotContain("GRAV", freqBlock);
        }

        [Fact]
        public void DeckGenerator_MultiLoad_With_ComputeBucklingModes_Emits_Buckle_After_Each_Static()
        {
            FemOptions opts = MakeBaseOptions(FemAnalysisType.StaticLinear);
            opts.ComputeBucklingModes = 2;
            opts.ComputeModalModes = 4;
            opts.LoadCases = new List<FemLoadCaseSpec>
            {
                new()
                {
                    Name = "CaseA",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -1000.0, 0.0, 0.0 } }
                    }
                },
                new()
                {
                    Name = "CaseB",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -2000.0, 0.0, 0.0 } }
                    }
                }
            };

            IReadOnlyList<CalculixStepPlan> plan = CalculixDeckGenerator.BuildStepPlan(opts);
            Assert.Equal(5, plan.Count);
            Assert.Equal(CalculixStepKind.Static, plan[0].Kind);
            Assert.Equal(0, plan[0].LoadCaseIndex);
            Assert.Equal(CalculixStepKind.Buckling, plan[1].Kind);
            Assert.Equal(0, plan[1].LoadCaseIndex);
            Assert.Equal(CalculixStepKind.Static, plan[2].Kind);
            Assert.Equal(1, plan[2].LoadCaseIndex);
            Assert.Equal(CalculixStepKind.Buckling, plan[3].Kind);
            Assert.Equal(1, plan[3].LoadCaseIndex);
            Assert.Equal(CalculixStepKind.Frequency, plan[4].Kind);
        }

        // -------------------------------------------------------------------------
        // 3. .dat eigenvalue & buckling factor parsers
        // -------------------------------------------------------------------------

        [Fact]
        public void ParseDatBucklingFactors_MixedNegativeAndPositive_Selects_Smallest_Positive_Lambda()
        {
            string[] lines =
            {
                "     B U C K L I N G   F A C T O R   O U T P U T",
                "",
                " MODE NO       BUCKLING",
                "                FACTOR",
                "",
                "      1  -0.3500000E+01",
                "      2  -0.1200000E+01",
                "      3   0.1080109E+02",
                "      4   0.4726294E+01",
                "",
                "                    E I G E N V A L U E    N U M B E R     1"
            };

            List<double> factors = CalculixResultParser.ParseDatBucklingFactors(lines);
            Assert.Equal(4, factors.Count);

            (double? minPos, double? minAbs, bool noPositive) = CalculixResultParser.SummarizeBucklingFactors(factors);
            Assert.False(noPositive);
            Assert.NotNull(minPos);
            Assert.NotNull(minAbs);
            Assert.Equal(4.726294, minPos!.Value, 5);
            Assert.Equal(1.2, minAbs!.Value, 6);
        }

        [Fact]
        public void SummarizeBucklingFactors_AllNegative_NeverMasks_Negative_As_Positive()
        {
            double[] allNeg = { -18.5, -4.2, -9.1 };
            (double? minPos, double? minAbs, bool noPositive) = CalculixResultParser.SummarizeBucklingFactors(allNeg);

            Assert.Null(minPos);
            Assert.True(noPositive);
            Assert.Equal(4.2, minAbs!.Value, 6);
        }

        [Fact]
        public void ParseDatModalFrequenciesHz_Extracts_CyclesPerTime_Column()
        {
            string[] lines =
            {
                "     E I G E N V A L U E   O U T P U T",
                "",
                " MODE NO    EIGENVALUE                       FREQUENCY   ",
                "                                     REAL PART            IMAGINARY PART",
                "                           (RAD/TIME)      (CYCLES/TIME     (RAD/TIME)",
                "",
                "      1   0.1724688E+07   0.1313274E+04   0.2090140E+03   0.0000000E+00",
                "      2   0.1724701E+07   0.1313279E+04   0.2090148E+03   0.0000000E+00",
                "      3   0.6619641E+08   0.8136118E+04   0.1294903E+04   0.0000000E+00",
                "",
                "     P A R T I C I P A T I O N   F A C T O R S"
            };

            List<double> freqs = CalculixResultParser.ParseDatModalFrequenciesHz(lines);
            Assert.Equal(3, freqs.Count);
            Assert.Equal(209.0140, freqs[0], 3);
            Assert.Equal(209.0148, freqs[1], 3);
            Assert.Equal(1294.903, freqs[2], 2);
        }

        // -------------------------------------------------------------------------
        // 4. VTU mode-shape export
        // -------------------------------------------------------------------------

        [Fact]
        public void VtuWriter_Emits_BuckleMode1_And_Mode1_DataArrays_When_Present()
        {
            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, 0, 0),
                [2] = new(2, 1, 0, 0),
                [3] = new(3, 0, 1, 0),
                [4] = new(4, 0, 0, 1)
            };
            var elems = new List<FemTetElement>
            {
                new() { Id = 1, Order = 1, Nodes = new[] { 1, 2, 3, 4 } }
            };
            var result = new FemParseResult
            {
                DisplacementsMm = new() { [1] = (0, 0, 0), [2] = (0.1, 0, 0), [3] = (0, 0, 0), [4] = (0, 0, 0) },
                BucklingMode1DisplacementsMm = new() { [1] = (0, 0, 0), [2] = (0, 1.0, 0), [3] = (0, 0.5, 0), [4] = (0, 0, 0) },
                ModalMode1DisplacementsMm = new() { [1] = (0, 0, 0), [2] = (0, 0, 1.0), [3] = (0, 0, 0.2), [4] = (0, 0, 0) }
            };

            string vtuPath = Path.Combine(_tempRoot, "modes.vtu");
            CalculixVtuWriter.Write(vtuPath, nodes, elems, result);
            string xml = File.ReadAllText(vtuPath);

            Assert.Contains("Name=\"BuckleMode1_Disp_mm\"", xml);
            Assert.Contains("Name=\"Mode1_Disp_mm\"", xml);
        }
    }

    /// <summary>
    /// Live Gmsh + CalculiX analytical verification benchmarks for WP5.3.2:
    /// Euler cantilever column buckling (*BUCKLE) and Euler-Bernoulli cantilever natural frequency (*FREQUENCY),
    /// both standalone and as companion steps on StaticLinear.
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class FemBucklingAndModalIntegrationTests : IDisposable
    {
        private const string Preset = "Fem:StaticLinear:StandardFine";
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemBucklingAndModalIntegrationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_wp532_live_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static (ModelRecord Record, FemCaseResult Result, FemOptions Options, string CaseDir) RunLiveSlenderBar(
            string dir,
            double L,
            double b,
            double h,
            Action<FemOptions> configure)
        {
            Directory.CreateDirectory(dir);
            List<StlTriangle> stl = BenchmarkGeometry.Box(0, L, -b / 2.0, b / 2.0, -h / 2.0, h / 2.0);
            const float planeTol = 0.1f;
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: planeTol),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0f, 0f), Axis: Vector3.UnitX, LengthMm: planeTol)
            };

            FemOptions options = FemBenchmarkSuite.LoadPresetOptions(Preset);
            options.Material = new FemMaterialOptions
            {
                Name = "BenchmarkSteel",
                YoungsModulusMPa = 210_000.0,
                PoissonsRatio = 0.3,
                DensityKgM3 = 7850.0,
                YieldStrengthMPa = 250.0
            };
            options.GravityMmS2 = null;
            options.Threads = 4;
            options.KeepRawFrd = false;
            options.ExportVtu = true;
            configure(options);
            options.Validate();

            string stlPath = Path.Combine(dir, "geometry.stl");
            StlWriter.WriteBinary(stlPath, stl);
            var geo = new GeometryResult { StlPath = stlPath, MeshUnit = "mm" };
            geo.BoundaryZones.AddRange(zones);

            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);
            var sim = SimulationConfig.CreateDefault();
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, sim, 1.0f, dir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, sim, dir);
            return (record, solver.LastResult!, options, dir);
        }

        [Fact]
        public void EulerColumn_Buckling_Standalone_And_Companion_Match_Analytical_Within_2Percent()
        {
            // 10 x 10 x 200 mm cantilever column, Steel (E = 210 GPa, nu = 0.3), axial compression P = 1000 N
            const double L = 200.0, b = 10.0, h = 10.0, P = 1000.0;
            const double E = 210_000.0;
            double I = b * h * h * h / 12.0;
            double pCrExact = Math.PI * Math.PI * E * I / (4.0 * L * L);
            double lambdaExact = pCrExact / P;

            // 1) Standalone Buckling
            var (recStandalone, resStandalone, _, dirStandalone) = RunLiveSlenderBar(
                Path.Combine(_tempRoot, "euler_standalone"), L, b, h, opts =>
                {
                    opts.AnalysisType = FemAnalysisType.Buckling;
                    opts.EigenModesCount = 4;
                    opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -P, 0.0, 0.0 } }
                    };
                });

            double lambdaStandalone = recStandalone.PassiveParameters["Fem_BucklingLoadFactor"];
            double errStandalone = (lambdaStandalone - lambdaExact) / lambdaExact;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "EulerBuckling (Standalone): lambda={0:G6} (exact={1:G6}, err={2:+0.00%;-0.00%}), eq={3:G3}, en={4:G3}, converged={5}",
                lambdaStandalone, lambdaExact, errStandalone,
                recStandalone.PassiveParameters["Fem_EquilibriumError"],
                recStandalone.PassiveParameters["Fem_EnergyError"],
                recStandalone.PassiveParameters["Fem_MeshConverged"]));

            Assert.InRange(Math.Abs(errStandalone), 0.0, 0.02);
            Assert.True(recStandalone.PassiveParameters["Fem_EquilibriumError"] <= FemPhysicsGates.EquilibriumTolerance);
            Assert.True(recStandalone.PassiveParameters["Fem_EnergyError"] <= FemPhysicsGates.EnergyTolerance);
            Assert.Equal(1f, recStandalone.PassiveParameters["Fem_MeshConverged"]);
            Assert.True(resStandalone.Parsed.BucklingMode1DisplacementsMm.Count > 0);
            Assert.Contains("Name=\"BuckleMode1_Disp_mm\"", File.ReadAllText(resStandalone.VtuPath!));

            string summaryPath = Path.Combine(recStandalone.Artifacts[CalculixSolver.FemCaseArtifactKey], "fem_summary.json");
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath)))
            {
                Assert.True(doc.RootElement.TryGetProperty("BucklingFactors", out JsonElement arr));
                Assert.Equal(4, arr.GetArrayLength());
            }

            // 2) Companion ComputeBucklingModes on StaticLinear
            var (recCompanion, resCompanion, _, _) = RunLiveSlenderBar(
                Path.Combine(_tempRoot, "euler_companion"), L, b, h, opts =>
                {
                    opts.AnalysisType = FemAnalysisType.StaticLinear;
                    opts.ComputeBucklingModes = 4;
                    opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -P, 0.0, 0.0 } }
                    };
                });

            double lambdaCompanion = recCompanion.PassiveParameters["Fem_BucklingLoadFactor"];
            double errCompanion = (lambdaCompanion - lambdaExact) / lambdaExact;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "EulerBuckling (Companion): lambda={0:G6} (exact={1:G6}, err={2:+0.00%;-0.00%}), eq={3:G3}, en={4:G3}",
                lambdaCompanion, lambdaExact, errCompanion,
                recCompanion.PassiveParameters["Fem_EquilibriumError"],
                recCompanion.PassiveParameters["Fem_EnergyError"]));

            Assert.InRange(Math.Abs(errCompanion), 0.0, 0.02);
            Assert.True(recCompanion.PassiveParameters["Fem_EquilibriumError"] <= FemPhysicsGates.EquilibriumTolerance);
            Assert.True(recCompanion.PassiveParameters["Fem_EnergyError"] <= FemPhysicsGates.EnergyTolerance);
            Assert.True(resCompanion.Parsed.MaxVonMisesMPa > 0.0);
            Assert.True(resCompanion.Parsed.BucklingMode1DisplacementsMm.Count > 0);
        }

        [Fact]
        public void Cantilever_NaturalFrequency_Standalone_And_CompanionWithGravity_Match_EulerBernoulli_Within_2Percent()
        {
            // 10 x 10 x 200 mm cantilever beam, Steel (E = 210 GPa, nu = 0.3, rho = 7850 kg/m^3)
            const double L = 200.0, b = 10.0, h = 10.0;
            const double E = 210_000.0; // MPa = N/mm^2
            const double rho = 7850.0 * 1e-12; // tonne/mm^3
            double A = b * h;
            double I = b * h * h * h / 12.0;
            const double beta1L = 1.8751040687119611;
            double f1Exact = (beta1L * beta1L / (2.0 * Math.PI * L * L)) * Math.Sqrt(E * I / (rho * A));

            // 1) Standalone Frequency (supports only, no loads!)
            var (recStandalone, resStandalone, _, dirStandalone) = RunLiveSlenderBar(
                Path.Combine(_tempRoot, "modal_standalone"), L, b, h, opts =>
                {
                    opts.AnalysisType = FemAnalysisType.Frequency;
                    opts.EigenModesCount = 6;
                    opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }
                    };
                });

            double f1Standalone = recStandalone.PassiveParameters["Fem_FirstNaturalFreqHz"];
            double errStandalone = (f1Standalone - f1Exact) / f1Exact;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "CantileverModal (Standalone): f1={0:G6} Hz (exact={1:G6} Hz, err={2:+0.00%;-0.00%}), converged={3}",
                f1Standalone, f1Exact, errStandalone, recStandalone.PassiveParameters["Fem_MeshConverged"]));

            Assert.InRange(Math.Abs(errStandalone), 0.0, 0.02);
            Assert.Equal(1f, recStandalone.PassiveParameters["Fem_MeshConverged"]);
            for (int m = 1; m <= 6; m++)
                Assert.True(recStandalone.PassiveParameters[$"Fem_ModeFreqHz_{m}"] > 0f);
            Assert.True(resStandalone.Parsed.ModalMode1DisplacementsMm.Count > 0);
            Assert.Contains("Name=\"Mode1_Disp_mm\"", File.ReadAllText(resStandalone.VtuPath!));

            string summaryPath = Path.Combine(recStandalone.Artifacts[CalculixSolver.FemCaseArtifactKey], "fem_summary.json");
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath)))
            {
                Assert.True(doc.RootElement.TryGetProperty("ModalFrequenciesHz", out JsonElement arr));
                Assert.Equal(6, arr.GetArrayLength());
            }

            // 2) Companion ComputeModalModes on StaticLinear WITH Gravity active in *STATIC
            // (verifies *DLOAD, OP=NEW clears gravity cleanly before *FREQUENCY!)
            var (recCompanion, resCompanion, _, _) = RunLiveSlenderBar(
                Path.Combine(_tempRoot, "modal_companion"), L, b, h, opts =>
                {
                    opts.AnalysisType = FemAnalysisType.StaticLinear;
                    opts.ComputeModalModes = 6;
                    opts.GravityMmS2 = new[] { 0.0, 0.0, -9810.0 };
                    opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -10.0 } }
                    };
                });

            double f1Companion = recCompanion.PassiveParameters["Fem_FirstNaturalFreqHz"];
            double errCompanion = (f1Companion - f1Exact) / f1Exact;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "CantileverModal (Companion+Gravity): f1={0:G6} Hz (exact={1:G6} Hz, err={2:+0.00%;-0.00%}), eq={3:G3}, en={4:G3}",
                f1Companion, f1Exact, errCompanion,
                recCompanion.PassiveParameters["Fem_EquilibriumError"],
                recCompanion.PassiveParameters["Fem_EnergyError"]));

            Assert.InRange(Math.Abs(errCompanion), 0.0, 0.02);
            Assert.True(recCompanion.PassiveParameters["Fem_EquilibriumError"] <= FemPhysicsGates.EquilibriumTolerance);
            Assert.True(recCompanion.PassiveParameters["Fem_EnergyError"] <= FemPhysicsGates.EnergyTolerance);
            Assert.True(resCompanion.Parsed.MaxVonMisesMPa > 0.0);
            Assert.True(resCompanion.Parsed.ModalMode1DisplacementsMm.Count > 0);
        }
    }
}
