using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using FluidForge.Core;
using FluidForge.Solvers.Common;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using FluidForge.Tests.Integration;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 7B live benchmarks (OpenFOAM v2506 <c>buoyantSimpleFoam</c>): the production thermal case writer, solver,
    /// post-processor and convergence judge on structured <c>blockMesh</c> meshes, against analytical / empirical Nusselt
    /// numbers. The local Nusselt number is evaluated on a short heated end segment (<c>heated_walls_end</c>) near the outlet
    /// where the flow is thermally and hydrodynamically developed:
    /// <list type="bullet">
    /// <item>laminar parallel plates, isothermal walls: Nu_Dh = 7.541 (target &lt; 5 %);</item>
    /// <item>laminar parallel plates, uniform heat flux: Nu_Dh = 8.235 (target &lt; 5 %);</item>
    /// <item>turbulent pipe (axisymmetric wedge, Re = 20 000, air, Prt = 0.85, resolved wall y+ &lt; 1): Gnielinski (target &lt; 10 %).</item>
    /// </list>
    /// Every case must also close the energy balance (wall heat flux integral vs. m·cp·ΔT_bulk) within 2 %.
    /// </summary>
    [Trait("Category", "Integration")]
    [Trait("Category", "OpenFoam")]
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class OpenFoamThermalIntegrationTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _workDir;

        public OpenFoamThermalIntegrationTests(ITestOutputHelper output)
        {
            _output = output;
            _workDir = Path.Combine(Path.GetTempPath(), "openfoam_thermal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workDir);
        }

        public void Dispose()
        {
            if (Environment.GetEnvironmentVariable("FF_KEEP_THERMAL_CASES") == "1") return;
            if (Directory.Exists(_workDir))
            {
                try { Directory.Delete(_workDir, recursive: true); } catch { }
            }
        }

        // ------------------------------------------------------------------ laminar parallel plates

        private const double PlateGapM = 0.002;          // H
        private const double PlateDh = 2.0 * PlateGapM;  // D_h = 2 H
        private const double PlateDepthM = 1e-4;         // one cell in z (empty front/back planes, 2D planar)
        private const double PlateRe = 30.0;             // Pe = Re * Pr = 210 (axial conduction negligible)
        private const double PlateLengthPe = 0.04;       // x* = L / (D_h Pe) at the outlet
        private const double PlateEndFraction = 0.10;    // heated_walls_end = last 10 % of the length

        [OpenFoamFact]
        public void LaminarParallelPlates_IsothermalWalls_MatchesNu754()
        {
            ThermalRun run = RunParallelPlates("Isothermal");
            FluidThermalProperties water = ThermalMaterials.Water20C;

            double qEnd = Metric(run, OpenFoamThermalPostProcessor.WallHeatPatchPrefix + "heated_walls_end");
            double m = Metric(run, OpenFoamThermalPostProcessor.MassFlowKey);
            double tOut = Metric(run, OpenFoamThermalPostProcessor.OutletBulkTempKey);
            double tWall = run.Options.Thermal!.WallTemperatureK;
            double tStart = tOut - qEnd / (m * water.SpecificHeatJkgK);
            double a = tWall - tStart, b = tWall - tOut;
            double lmtd = (a - b) / Math.Log(a / b);
            double areaEnd = 2.0 * PlateEndFraction * run.LengthM * PlateDepthM;
            double nuLocal = qEnd / (areaEnd * lmtd) * PlateDh / water.ThermalConductivityWmK;

            Report(run, "Laminar plates, isothermal", nuLocal, 7.541);
            Assert.InRange(Math.Abs(nuLocal / 7.541 - 1.0), 0.0, 0.05);
            Assert.True(Metric(run, OpenFoamThermalPostProcessor.EnergyBalanceErrorKey) < 2.0);
        }

        [OpenFoamFact]
        public void LaminarParallelPlates_UniformHeatFlux_MatchesNu824()
        {
            ThermalRun run = RunParallelPlates("ConstantHeatFlux");
            FluidThermalProperties water = ThermalMaterials.Water20C;

            double qEnd = Metric(run, OpenFoamThermalPostProcessor.WallHeatPatchPrefix + "heated_walls_end");
            double m = Metric(run, OpenFoamThermalPostProcessor.MassFlowKey);
            double tOut = Metric(run, OpenFoamThermalPostProcessor.OutletBulkTempKey);
            double tWallEnd = Metric(run, OpenFoamThermalPostProcessor.WallTempPatchPrefix + "heated_walls_end");
            double tBulkMean = tOut - 0.5 * qEnd / (m * water.SpecificHeatJkgK);
            double areaEnd = 2.0 * PlateEndFraction * run.LengthM * PlateDepthM;
            double qFlux = qEnd / areaEnd;
            double nuLocal = qFlux * PlateDh / (water.ThermalConductivityWmK * (tWallEnd - tBulkMean));

            Report(run, "Laminar plates, uniform heat flux", nuLocal, 8.235);
            Assert.InRange(Math.Abs(qFlux / run.Options.Thermal!.WallHeatFluxWm2 - 1.0), 0.0, 0.01);
            Assert.InRange(Math.Abs(nuLocal / 8.235 - 1.0), 0.0, 0.05);
            Assert.True(Metric(run, OpenFoamThermalPostProcessor.EnergyBalanceErrorKey) < 2.0);
        }

        private ThermalRun RunParallelPlates(string wallMode)
        {
            FluidThermalProperties water = ThermalMaterials.Water20C;
            double u = PlateRe * water.KinematicViscosityM2S / PlateDh;
            double length = PlateLengthPe * PlateDh * PlateRe * water.PrandtlNumber;
            double split = (1.0 - PlateEndFraction) * length;
            double h = PlateGapM, w = PlateDepthM;

            var vertices = new[]
            {
                new Vector3d(0, 0, 0), new Vector3d(split, 0, 0), new Vector3d(split, h, 0), new Vector3d(0, h, 0),
                new Vector3d(0, 0, w), new Vector3d(split, 0, w), new Vector3d(split, h, w), new Vector3d(0, h, w),
                new Vector3d(length, 0, 0), new Vector3d(length, h, 0), new Vector3d(length, 0, w), new Vector3d(length, h, w)
            };
            const int ny = 40;
            double dx = 0.1e-3;
            int nx1 = (int)Math.Round(split / dx), nx2 = Math.Max(4, (int)Math.Round((length - split) / dx));
            var blocks = new[]
            {
                $"hex (0 1 2 3 4 5 6 7) ({nx1} {ny} 1) simpleGrading (1 1 1)",
                $"hex (1 8 9 2 5 10 11 6) ({nx2} {ny} 1) simpleGrading (1 1 1)"
            };
            var patches = new List<BlockPatch>
            {
                new("inlet", "patch", new[] { new[] { 0, 4, 7, 3 } }),
                new("outlet", "patch", new[] { new[] { 9, 11, 10, 8 } }),
                new("heated_walls", "wall", new[] { new[] { 1, 5, 4, 0 }, new[] { 3, 7, 6, 2 } }),
                new("heated_walls_end", "wall", new[] { new[] { 8, 10, 5, 1 }, new[] { 2, 6, 11, 9 } }),
                new("empty_sides", "empty", new[] { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 1, 2, 9, 8 }, new[] { 5, 10, 11, 6 } })
            };

            var options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                TurbulenceModel = "laminar",
                InletVelocity = (float)u,
                InletDirection = new[] { 1f, 0f, 0f },
                AddLayers = false,
                EndTime = 2500,
                WriteInterval = 500,
                ResidualTarget = 1e-6f,
                TrailingWindowIterations = 50,
                MaxMassBalanceErrorPercent = 1.0f,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = "Water_20C",
                    WallThermalMode = wallMode,
                    InletTemperatureK = 293.15f,
                    WallTemperatureK = 303.15f,
                    WallHeatFluxWm2 = 2000f,
                    HeatedWallPatches = new[] { "heated_walls", "heated_walls_end" },
                    CharacteristicLengthMm = (float)(PlateDh * 1000.0)
                }
            };

            return RunCase("plates_" + wallMode, vertices, blocks, patches, mergePoints: false,
                new Vector3((float)(0.5 * length), (float)(0.5 * h), (float)(0.5 * w)), options, length);
        }

        // ------------------------------------------------------------------ turbulent pipe (wedge)

        [OpenFoamFact]
        public void TurbulentPipe_Re20000_Air_MatchesGnielinski()
        {
            const double d = 0.02, r = 0.5 * d, re = 20000.0;
            const double halfAngle = 2.5 * Math.PI / 180.0;
            FluidThermalProperties air = ThermalMaterials.Air20C;
            double u = re * air.KinematicViscosityM2S / d;
            double[] stations = { 0.0, 20 * d, 55 * d, 60 * d };
            int[] nx = { 50, 88, 13 };
            const int nr = 70;
            const double radialGrading = 1.0 / 29.0; // first wall cell ~0.017 mm -> y+ ~ 0.5 at the wall

            double rc = r * Math.Cos(halfAngle), rs = r * Math.Sin(halfAngle);
            var vertices = new List<Vector3d>();
            foreach (double x in stations)
            {
                vertices.Add(new Vector3d(x, 0, 0));      // axis
                vertices.Add(new Vector3d(x, rc, -rs));   // wedge_front side
                vertices.Add(new Vector3d(x, rc, rs));    // wedge_back side
            }
            static int A(int s) => 3 * s;
            static int M(int s) => 3 * s + 1;
            static int P(int s) => 3 * s + 2;

            var blocks = new List<string>();
            string[] wallNames = { "adiabatic_walls", "heated_walls", "heated_walls_end" };
            var wallFaces = wallNames.ToDictionary(n => n, _ => new List<int[]>());
            var front = new List<int[]>();
            var back = new List<int[]>();
            for (int s = 0; s < 3; s++)
            {
                blocks.Add($"hex ({A(s)} {M(s)} {P(s)} {A(s)} {A(s + 1)} {M(s + 1)} {P(s + 1)} {A(s + 1)}) ({nr} 1 {nx[s]}) simpleGrading ({F(radialGrading)} 1 1)");
                wallFaces[wallNames[s]].Add(new[] { P(s), P(s + 1), M(s + 1), M(s) });
                front.Add(new[] { M(s), M(s + 1), A(s + 1), A(s) });
                back.Add(new[] { A(s), A(s + 1), P(s + 1), P(s) });
            }

            var patches = new List<BlockPatch>
            {
                new("inlet", "patch", new[] { new[] { A(0), A(0), P(0), M(0) } }),
                new("outlet", "patch", new[] { new[] { A(3), M(3), P(3), A(3) } })
            };
            patches.AddRange(wallNames.Select(n => new BlockPatch(n, "wall", wallFaces[n].ToArray())));
            patches.Add(new BlockPatch("wedge_front", "wedge", front.ToArray()));
            patches.Add(new BlockPatch("wedge_back", "wedge", back.ToArray()));

            var options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                TurbulenceModel = "kOmegaSST",
                InletVelocity = (float)u,
                InletDirection = new[] { 1f, 0f, 0f },
                HydraulicDiameter = (float)d,
                TurbulenceIntensity = 0.05f,
                TargetYPlus = 1f,
                AddLayers = false,
                EndTime = 3000,
                WriteInterval = 500,
                ResidualTarget = 1e-5f,
                TrailingWindowIterations = 100,
                MaxMassBalanceErrorPercent = 1.0f,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = "Air_20C",
                    EquationOfState = "Auto",
                    WallThermalMode = "ConstantHeatFlux",
                    WallHeatFluxWm2 = 1000f,
                    InletTemperatureK = 293.15f,
                    HeatedWallPatches = new[] { "heated_walls", "heated_walls_end" },
                    AdiabaticWallPatches = new[] { "adiabatic_walls" },
                    TurbulentPrandtl = 0.85f,
                    CharacteristicLengthMm = (float)(d * 1000.0)
                }
            };

            ThermalRun run = RunCase("pipe_turbulent", vertices.ToArray(), blocks.ToArray(), patches, mergePoints: true,
                new Vector3((float)(0.5 * stations[^1]), (float)(0.5 * rc), 0f), options, stations[^1]);

            Assert.Equal("perfectGas", OpenFoamThermalCaseWriter.ReadMetadata(run.CaseDir)!.EquationOfState);
            Assert.Contains("Prt             0.85", File.ReadAllText(Path.Combine(run.CaseDir, "constant", "turbulenceProperties")));

            double qEnd = Metric(run, OpenFoamThermalPostProcessor.WallHeatPatchPrefix + "heated_walls_end");
            double m = Metric(run, OpenFoamThermalPostProcessor.MassFlowKey);
            double tOut = Metric(run, OpenFoamThermalPostProcessor.OutletBulkTempKey);
            double tWallEnd = Metric(run, OpenFoamThermalPostProcessor.WallTempPatchPrefix + "heated_walls_end");
            double areaEnd = Metric(run, OpenFoamThermalPostProcessor.WallAreaPatchPrefix + "heated_walls_end");
            double tBulkMean = tOut - 0.5 * qEnd / (m * air.SpecificHeatJkgK);
            double nuLocal = qEnd / areaEnd * d / (air.ThermalConductivityWmK * (tWallEnd - tBulkMean));

            // Gnielinski with the actual Reynolds number (mass flow of the 5 deg wedge -> full pipe).
            double reActual = 4.0 * m * (360.0 / 5.0) / (Math.PI * d * air.DynamicViscosityPaS);
            double pr = air.PrandtlNumber;
            double f = Math.Pow(0.790 * Math.Log(reActual) - 1.64, -2.0);
            double nuGnielinski = (f / 8.0) * (reActual - 1000.0) * pr / (1.0 + 12.7 * Math.Sqrt(f / 8.0) * (Math.Pow(pr, 2.0 / 3.0) - 1.0));

            _output.WriteLine($"Re = {reActual:F0}, Pr = {pr:F4}, f(Petukhov) = {f:F5}");
            Report(run, "Turbulent pipe (kOmegaSST, Gnielinski)", nuLocal, nuGnielinski);
            Assert.InRange(Math.Abs(nuLocal / nuGnielinski - 1.0), 0.0, 0.10);
            Assert.True(Metric(run, OpenFoamThermalPostProcessor.EnergyBalanceErrorKey) < 2.0);
            Assert.True(run.Record.PassiveParameters.TryGetValue("YPlus_Max", out float yPlusMax) && yPlusMax < 5f,
                $"Wall y+ must stay in the viscous sublayer (no buffer layer 5 < y+ < 30), got max {yPlusMax:F2}.");
        }

        // ------------------------------------------------------------------ harness

        private readonly record struct Vector3d(double X, double Y, double Z)
        {
            public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
        }

        private sealed record BlockPatch(string Name, string Type, int[][] Faces);

        private sealed record ThermalRun(string CaseDir, OpenFoamOptions Options, ModelRecord Record, double LengthM, TimeSpan Elapsed);

        private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

        private static double Metric(ThermalRun run, string key)
        {
            Assert.True(run.Record.PassiveParameters.TryGetValue(key, out float v), $"Metric '{key}' missing.");
            return v;
        }

        private void Report(ThermalRun run, string label, double nu, double reference)
        {
            IReadOnlyDictionary<string, float> p = run.Record.PassiveParameters;
            string G(string key) => p.TryGetValue(key, out float v) ? v.ToString("G5", CultureInfo.InvariantCulture) : "n/a";
            _output.WriteLine(
                $"{label}: Nu_local = {nu:F3} vs {reference:F3} ({(nu / reference - 1.0) * 100.0:+0.00;-0.00}%), "
                + $"EnergyBalanceErr = {G(OpenFoamThermalPostProcessor.EnergyBalanceErrorKey)}%, "
                + $"Q_fluid = {G(OpenFoamThermalPostProcessor.HeatTransferKey)} W, Q_wall = {G(OpenFoamThermalPostProcessor.WallHeatTransferKey)} W, "
                + $"T_in = {G(OpenFoamThermalPostProcessor.InletBulkTempKey)} K, T_out = {G(OpenFoamThermalPostProcessor.OutletBulkTempKey)} K, "
                + $"Nu_mean(LMTD) = {G(OpenFoamThermalPostProcessor.NusseltKey)}, h = {G(OpenFoamThermalPostProcessor.HtcKey)} W/m2K, "
                + $"MassErr = {G("MassBalanceError")}%, dp = {G("PressureDrop")} Pa, y+ med/max = {G("YPlus_Med")}/{G("YPlus_Max")}, "
                + $"iters = {G("OpenFoam_Iterations")}, elapsed = {run.Elapsed.TotalSeconds:F1} s");
        }

        private ThermalRun RunCase(
            string name,
            IReadOnlyList<Vector3d> vertices,
            IReadOnlyList<string> blocks,
            IReadOnlyList<BlockPatch> patches,
            bool mergePoints,
            Vector3 seed,
            OpenFoamOptions options,
            double lengthM)
        {
            var sw = Stopwatch.StartNew();
            string geoDir = Path.Combine(_workDir, name + "_geo");
            Directory.CreateDirectory(geoDir);

            // Multi-patch STL (meters) from the same faces as the block mesh: patch names and inlet direction for the generator.
            var geo = new GeometryResult { Kind = GeometryKind.SurfaceStl, FluidSeedPoint = seed, MeshUnit = "m" };
            var all = new List<StlTriangle>();
            foreach (BlockPatch patch in patches)
            {
                var tris = new List<StlTriangle>();
                foreach (int[] face in patch.Faces)
                {
                    int[] distinct = face.Distinct().ToArray();
                    for (int k = 1; k + 1 < distinct.Length; k++)
                        tris.Add(new StlTriangle(vertices[distinct[0]].ToVector3(), vertices[distinct[k]].ToVector3(), vertices[distinct[k + 1]].ToVector3()));
                }
                string path = Path.Combine(geoDir, $"{name}_{patch.Name}.stl");
                StlWriter.WriteBinary(path, tris);
                geo.AddSurfacePatch(patch.Name, path);
                all.AddRange(tris);
            }
            geo.StlPath = Path.Combine(geoDir, name + ".stl");
            StlWriter.WriteBinary(geo.StlPath, all);

            var config = new SimulationConfig { MpiCores = 1 };
            string caseDir = Path.Combine(_workDir, name);
            OpenFoamCaseGenerator.Generate(caseDir, new MeshRequest(geo.StlPath, 1, 1, config, 1.0f, _workDir, Geometry: geo), options);

            File.WriteAllText(Path.Combine(caseDir, "system", "blockMeshDict"), BuildBlockMeshDict(vertices, blocks, patches, mergePoints));
            var runner = new OpenFoamProcessRunner();
            OpenFoamCommandResult mesh = runner.Run(caseDir, "blockMesh", options);
            Assert.True(mesh.ExitCode == 0, "blockMesh failed:\n" + mesh.CombinedOutput);

            var record = new ModelRecord { Iteration = 1, Variant = 1, StlPath = geo.StlPath, MeshPath = caseDir };
            var solver = new OpenFoamSimpleSolver(options);
            Assert.Equal("buoyantSimpleFoam", solver.Options.Application);
            solver.Solve(caseDir, record, config, _workDir);
            sw.Stop();

            Assert.False(record.SimulationFailed, $"buoyantSimpleFoam case '{name}' failed: {record.FailureReason}");
            Assert.True(record.PassiveParameters.TryGetValue("MassBalanceError", out float mb) && mb < 1f, $"Mass balance error {mb}%.");
            return new ThermalRun(caseDir, solver.Options, record, lengthM, sw.Elapsed);
        }

        private static string BuildBlockMeshDict(
            IReadOnlyList<Vector3d> vertices, IReadOnlyList<string> blocks, IReadOnlyList<BlockPatch> patches, bool mergePoints)
        {
            var sb = new StringBuilder();
            sb.AppendLine("FoamFile { version 2.0; format ascii; class dictionary; object blockMeshDict; }");
            if (mergePoints) sb.AppendLine("mergeType points;");
            sb.AppendLine("scale 1;");
            sb.AppendLine("vertices (");
            foreach (Vector3d v in vertices) sb.AppendLine($"    ({F(v.X)} {F(v.Y)} {F(v.Z)})");
            sb.AppendLine(");");
            sb.AppendLine("blocks (");
            foreach (string b in blocks) sb.AppendLine("    " + b);
            sb.AppendLine(");");
            sb.AppendLine("edges ();");
            sb.AppendLine("boundary (");
            foreach (BlockPatch p in patches)
            {
                sb.AppendLine($"    {p.Name} {{ type {p.Type}; faces (");
                foreach (int[] f in p.Faces) sb.AppendLine($"        ({string.Join(" ", f)})");
                sb.AppendLine("    ); }");
            }
            sb.AppendLine(");");
            sb.AppendLine("mergePatchPairs ();");
            return sb.ToString();
        }
    }
}
