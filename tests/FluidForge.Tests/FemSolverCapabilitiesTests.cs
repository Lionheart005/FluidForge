using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>WP5.3.1: CalculiX solver capability probe, Auto priority, fail-fast and thread policy.</summary>
    public sealed class FemSolverCapabilitiesTests : IDisposable
    {
        private const string UbuntuLdd = """
            linux-vdso.so.1 (0x00007ffc)
            libspooles.so.2.2 => /lib/x86_64-linux-gnu/libspooles.so.2.2 (0x00007f)
            libarpack.so.2 => /lib/x86_64-linux-gnu/libarpack.so.2 (0x00007f)
            libgfortran.so.5 => /lib/x86_64-linux-gnu/libgfortran.so.5 (0x00007f)
            libc.so.6 => /lib/x86_64-linux-gnu/libc.so.6 (0x00007f)
            """;

        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "fem_caps_tests_" + Guid.NewGuid().ToString("N"));

        public FemSolverCapabilitiesTests() => Directory.CreateDirectory(_tempRoot);

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void ParseLddOutput_Ubuntu_Spooles_And_Arpack_Without_Pastix()
        {
            CalculixCapabilities c = CalculixSolverCapabilities.ParseLddOutput(UbuntuLdd);
            Assert.True(c.HasSpooles);
            Assert.True(c.HasArpack);
            Assert.False(c.HasPastix);
            Assert.False(c.HasPardiso);
        }

        [Fact]
        public void ParseLddOutput_Detects_Pastix_CaseInsensitive()
        {
            CalculixCapabilities c = CalculixSolverCapabilities.ParseLddOutput(UbuntuLdd + "\n\tLIBPASTIX.so.6 => /usr/lib/libpastix.so.6 (0x1)");
            Assert.True(c.HasPastix);
            Assert.False(c.HasPardiso);
        }

        [Theory]
        [InlineData("libpardiso.so => /opt/libpardiso.so (0x1)")]
        [InlineData("libmkl_rt.so.2 => /opt/intel/libmkl_rt.so.2 (0x1)")]
        [InlineData("libmkl_intel_lp64.so => /opt/intel/libmkl_intel_lp64.so (0x1)")]
        [InlineData("libmkl_gf_lp64.so.2 => /home/u/miniconda/envs/ccx-mkl/lib/libmkl_gf_lp64.so.2 (0x1)")]
        [InlineData("libmkl_core.so.2 => /home/u/miniconda/envs/ccx-mkl/lib/libmkl_core.so.2 (0x1)")]
        public void ParseLddOutput_Detects_Pardiso(string line)
        {
            CalculixCapabilities c = CalculixSolverCapabilities.ParseLddOutput(UbuntuLdd + "\n" + line);
            Assert.True(c.HasPardiso);
            Assert.False(c.HasPastix);
        }

        [Theory]
        [InlineData("                 U pardiso_", true)]
        [InlineData("                 U pardiso", true)]
        [InlineData("                 U dgemm_\n                 U free", false)]
        [InlineData("                 U dgemm_\n                 U PARDISO_\n", true)]
        [InlineData("0000000000001234 T pardiso_main", false)]
        [InlineData("", false)]
        public void HasPardisoSymbol_Detects_Only_The_Pardiso_Import(string nmOutput, bool expected)
            => Assert.Equal(expected, CalculixSolverCapabilities.HasPardisoSymbol(nmOutput));

        [Fact]
        public void Live_Probe_Of_Local_CcxPardiso_Reports_Pardiso_And_Arpack()
        {
            const string path = "/home/leonardo/software/bin/ccx_pardiso";
            if (!OperatingSystem.IsLinux() || !File.Exists(path))
                return; // local build not present on this machine
            CalculixCapabilities c = CalculixSolverCapabilities.Probe(path);
            Assert.True(c.HasPardiso);
            Assert.True(c.HasArpack);
        }

        [Fact]
        public void ParseLddOutput_Empty_Has_No_Capabilities()
        {
            CalculixCapabilities c = CalculixSolverCapabilities.ParseLddOutput("");
            Assert.False(c.HasSpooles || c.HasPastix || c.HasPardiso || c.HasArpack);
        }

        [Theory]
        [InlineData("This is Version 2.21", "2.21")]
        [InlineData("  Version 2.19\n", "2.19")]
        [InlineData("nothing", null)]
        [InlineData("", null)]
        public void ParseVersion_Parses_Ccx_Output(string output, string? expected)
            => Assert.Equal(expected, CalculixSolverCapabilities.ParseVersion(output));

        [Fact]
        public void Resolve_Uses_CcxPastix_Only_For_Default_Name_And_Real_Capability()
        {
            CalculixCapabilities Plain(string p) => new(p, "2.21", true, false, false, true);
            CalculixCapabilities Probe(string p) => p == "/opt/ccx_pastix" ? new(p, "2.21", true, true, false, true) : Plain(p);
            string? Find(string n) => n == "ccx_pastix" ? "/opt/ccx_pastix" : null;

            Assert.Equal("/opt/ccx_pastix", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Auto, Probe, Find).ExecutablePath);
            Assert.Equal("/opt/ccx_pastix", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pastix, Probe, Find).ExecutablePath);
            // Explicit user path is never replaced
            Assert.Equal("/usr/local/bin/ccx", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("/usr/local/bin/ccx", FemEquationSolver.Auto, Probe, Find).ExecutablePath);
            // Spooles requested: keep plain ccx
            Assert.Equal("ccx", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Spooles, Probe, Find).ExecutablePath);
            // A ccx_pastix without the capability is never used
            CalculixCapabilities Broken(string p) => Plain(p);
            CalculixCapabilities r = CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pastix, Broken, Find);
            Assert.Equal("ccx", r.ExecutablePath);
            Assert.False(r.HasPastix);
        }

        [Fact]
        public void Resolve_Uses_CcxPardiso_For_Pardiso()
        {
            CalculixCapabilities Probe(string p) => new(p, null, true, false, p == "/opt/ccx_pardiso", false);
            string? Find(string n) => n == "ccx_pardiso" ? "/opt/ccx_pardiso" : null;
            CalculixCapabilities r = CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pardiso, Probe, Find);
            Assert.Equal("/opt/ccx_pardiso", r.ExecutablePath);
            Assert.True(r.HasPardiso);
        }

        [Fact]
        public void Resolve_RequireArpack_Skips_Replacement_Binaries_Without_Arpack()
        {
            // Third-party ccx_pastix / ccx_pardiso with the capability but without ARPACK.
            CalculixCapabilities NoArpack(string p) => new(p, "2.21", true, p == "/opt/ccx_pastix", p == "/opt/ccx_pardiso", p == "ccx");
            string? Find(string n) => n == "ccx_pastix" ? "/opt/ccx_pastix" : n == "ccx_pardiso" ? "/opt/ccx_pardiso" : null;

            // Default (requireArpack: false) keeps the old behaviour.
            Assert.Equal("/opt/ccx_pardiso", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pardiso, NoArpack, Find).ExecutablePath);
            Assert.Equal("/opt/ccx_pastix", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pastix, NoArpack, Find).ExecutablePath);

            // Eigenvalue steps: never switch to a binary without ARPACK.
            CalculixCapabilities r = CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pardiso, NoArpack, Find, requireArpack: true);
            Assert.Equal("ccx", r.ExecutablePath);
            Assert.True(r.HasArpack);
            Assert.Equal("ccx", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pastix, NoArpack, Find, requireArpack: true).ExecutablePath);

            // With ARPACK the replacement is still chosen.
            CalculixCapabilities WithArpack(string p) => new(p, "2.21", true, false, p == "/opt/ccx_pardiso", true);
            Assert.Equal("/opt/ccx_pardiso", CalculixSolverCapabilities.ResolveExecutableAndCapabilities("ccx", FemEquationSolver.Pardiso, WithArpack, Find, requireArpack: true).ExecutablePath);
        }

        [Theory]
        [InlineData(FemAnalysisType.StaticLinear, 0, 0, false)]
        [InlineData(FemAnalysisType.Buckling, 0, 0, true)]
        [InlineData(FemAnalysisType.Frequency, 0, 0, true)]
        [InlineData(FemAnalysisType.StaticLinear, 3, 0, true)]
        [InlineData(FemAnalysisType.StaticLinear, 0, 4, true)]
        public void RequiresArpack_For_Eigenvalue_Steps(FemAnalysisType type, int buckling, int modal, bool expected)
            => Assert.Equal(expected, CalculixSolver.RequiresArpack(new FemOptions { AnalysisType = type, ComputeBucklingModes = buckling, ComputeModalModes = modal }));

        [Fact]
        public void Pardiso_Sets_Mkl_Threads_And_Gnu_Threading_Layer()
        {
            var caps = new CalculixCapabilities("ccx", "2.21", true, false, true, true);
            Run run = Solve(new FemOptions { EquationSolver = FemEquationSolver.Pardiso, Threads = 6 }, (_, _) => caps);
            Assert.Equal("6", run.Env["MKL_NUM_THREADS"]);
            Assert.Equal("GNU", run.Env["MKL_THREADING_LAYER"]);

            Run pastix = Solve(new FemOptions { EquationSolver = FemEquationSolver.Pastix, Threads = 6 },
                (_, _) => new CalculixCapabilities("ccx", "2.21", true, true, false, true));
            Assert.False(pastix.Env.ContainsKey("MKL_NUM_THREADS"));
            Assert.False(pastix.Env.ContainsKey("MKL_THREADING_LAYER"));
        }

        [Theory]
        [InlineData(FemEquationSolver.Pastix, "SOLVER=PASTIX")]
        [InlineData(FemEquationSolver.Pardiso, "SOLVER=PARDISO")]
        [InlineData(FemEquationSolver.IterativeCholesky, "SOLVER=ITERATIVE CHOLESKY")]
        public void Deck_Emits_Solver_Card(FemEquationSolver solver, string expected)
        {
            Assert.Contains(expected, CalculixDeckGenerator.StaticCard(solver));
            Assert.Equal("*STATIC", CalculixDeckGenerator.StaticCard(FemEquationSolver.Spooles));
            Assert.Equal("*STATIC", CalculixDeckGenerator.StaticCard(FemEquationSolver.Auto));
        }

        [Theory]
        [InlineData(FemEquationSolver.Pastix, "SOLVER=PASTIX")]
        [InlineData(FemEquationSolver.Pardiso, "SOLVER=PARDISO")]
        public void Solver_Writes_Deck_With_Parallel_Direct_Solver(FemEquationSolver solver, string card)
        {
            var caps = new CalculixCapabilities("ccx", "2.21", true, true, true, true);
            Run run = Solve(new FemOptions { EquationSolver = solver }, (_, _) => caps);
            Assert.Contains(card, run.JobInp);
            Assert.Equal(solver.ToString(), run.SummaryUsed);
        }

        [Theory]
        [InlineData(FemEquationSolver.Pastix, true, false)]
        [InlineData(FemEquationSolver.Pardiso, false, true)]
        public void Parallel_Direct_Solvers_Use_All_Threads_And_Double_Precision(FemEquationSolver solver, bool pastix, bool pardiso)
        {
            var caps = new CalculixCapabilities("ccx", "2.21", true, pastix, pardiso, true);
            Run run = Solve(new FemOptions { EquationSolver = solver, Threads = 6 }, (_, _) => caps);
            Assert.Equal("6", run.Env["CCX_NPROC_EQUATION_SOLVER"]);
            Assert.Equal("0", run.Env["PASTIX_MIXED_PRECISION"]);
        }

        [Theory]
        [InlineData(FemEquationSolver.Spooles)]
        [InlineData(FemEquationSolver.Auto)]
        [InlineData(FemEquationSolver.IterativeCholesky)]
        public void Spooles_And_Iterative_Use_One_Equation_Solver_Thread(FemEquationSolver solver)
        {
            var caps = new CalculixCapabilities("ccx", "2.21", true, false, false, true);
            Run run = Solve(new FemOptions { EquationSolver = solver, Threads = 6 }, (_, _) => caps);
            Assert.Equal("1", run.Env["CCX_NPROC_EQUATION_SOLVER"]);
            Assert.Equal("6", run.Env["CCX_NPROC_STIFFNESS"]);
            Assert.False(run.Env.ContainsKey("PASTIX_MIXED_PRECISION"));
        }

        [Fact]
        public void Auto_Prefers_Pastix_Then_Pardiso_Then_Spooles_And_Reports_It()
        {
            Run both = Solve(new FemOptions(), (_, _) => new("/opt/ccx_pastix", "2.21", true, true, true, true));
            Assert.Contains("SOLVER=PASTIX", both.JobInp);
            Assert.Equal("/opt/ccx_pastix", both.Executable);
            Assert.Equal("Pastix", both.SummaryUsed);

            Run pardiso = Solve(new FemOptions(), (_, _) => new("ccx", "2.21", true, false, true, true));
            Assert.Contains("SOLVER=PARDISO", pardiso.JobInp);
            Assert.Equal("Pardiso", pardiso.SummaryUsed);

            Run spooles = Solve(new FemOptions(), (_, _) => new("ccx", "2.21", true, false, false, true));
            Assert.DoesNotContain("SOLVER=", spooles.JobInp);
            Assert.Equal("Spooles", spooles.SummaryUsed);
        }

        [Fact]
        public void Auto_Uses_Iterative_Above_Threshold_Without_Parallel_Direct()
        {
            Run run = Solve(new FemOptions { IterativeSolverMinEquations = 1 }, (_, _) => new("ccx", "2.21", true, false, false, true));
            Assert.Contains("SOLVER=ITERATIVE CHOLESKY", run.JobInp);
            Assert.Equal("IterativeCholesky", run.SummaryUsed);
        }

        [Theory]
        [InlineData(FemEquationSolver.Pastix, "ccx_pastix")]
        [InlineData(FemEquationSolver.Pardiso, "ccx_pardiso")]
        public void Explicit_Unavailable_Solver_Fails_Fast_Without_Running_Ccx(FemEquationSolver solver, string hint)
        {
            var caps = new CalculixCapabilities("ccx", "2.21", true, false, false, true);
            var ex = Assert.Throws<FemSolveException>(() => Solve(new FemOptions { EquationSolver = solver }, (_, _) => caps));
            Assert.Equal("FemSolverUnavailable", ex.ReasonCode);
            Assert.Contains(hint, ex.Message);
        }

        [Fact]
        public void Probe_Of_Missing_Binary_Falls_Back_To_Safe_Defaults()
        {
            CalculixCapabilities c = CalculixSolverCapabilities.Probe(Path.Combine(_tempRoot, "does-not-exist-ccx"));
            Assert.True(c.HasSpooles);
            Assert.False(c.HasPastix);
            Assert.False(c.HasPardiso);
        }

        [RequiresLinuxExecutableFact("/usr/bin/ccx")]
        public void Live_Probe_Of_Ubuntu_Ccx_Reports_Spooles_Arpack_No_Pastix()
        {
            CalculixCapabilities c = CalculixSolverCapabilities.Probe("/usr/bin/ccx");
            Assert.True(c.HasSpooles);
            Assert.True(c.HasArpack);
            Assert.False(c.HasPastix);
            Assert.NotNull(c.Version);
        }

        private sealed record Run(string JobInp, string Executable, Dictionary<string, string> Env, string SummaryUsed);

        private sealed class RecordingRunner : IFemCommandRunner
        {
            private readonly FemSolverTests.FakeFemCommandRunner _inner = new();
            public string? Executable;
            public string JobInp = "";
            public Dictionary<string, string> Env = new();

            public FemCommandResult Run(string executable, string arguments, string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null, int timeoutSeconds = 600)
            {
                if (!executable.Contains("gmsh", StringComparison.OrdinalIgnoreCase))
                {
                    Executable = executable;
                    JobInp = File.ReadAllText(Path.Combine(workingDirectory, "job.inp"));
                    Env = new Dictionary<string, string>(environmentVariables ?? new Dictionary<string, string>());
                }

                return _inner.Run(executable, arguments, workingDirectory, environmentVariables, timeoutSeconds);
            }
        }

        private Run Solve(FemOptions options, Func<string, FemEquationSolver, CalculixCapabilities> resolver)
        {
            string workDir = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            string stlPath = Path.Combine(workDir, "tet.stl");
            StlWriter.WriteBinary(stlPath, new[]
            {
                new StlTriangle(new Vector3(0,0,0), new Vector3(10,0,0), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,0,0), new Vector3(0,0,10), new Vector3(10,0,0)),
                new StlTriangle(new Vector3(10,0,0), new Vector3(0,0,10), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,10,0), new Vector3(0,0,10), new Vector3(0,0,0))
            });

            options.ElementOrder = 2;
            options.Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" };
            options.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "base", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "apex", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -10.0 } }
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

            var runner = new RecordingRunner();
            var mesher = new GmshFemMesher(options, runner);
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, SimulationConfig.CreateDefault(), 1.0f, workDir, Geometry: geo));

            var solver = new CalculixSolver(options, runner, resolver);
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, SimulationConfig.CreateDefault(), workDir);

            string used = "";
            string summaryPath = Path.Combine(record.Artifacts["case.fem"], "fem_summary.json");
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath)))
                used = doc.RootElement.GetProperty("EquationSolverUsed").GetString() ?? "";

            return new Run(runner.JobInp, runner.Executable ?? "", runner.Env, used);
        }
    }
}
