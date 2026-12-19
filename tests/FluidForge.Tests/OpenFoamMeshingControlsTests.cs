using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class OpenFoamMeshingControlsTests : TempDirectoryTest
    {
        private string WriteSimplePipeStl(string name = "pipe.stl")
        {
            string stlPath = Path.Combine(Sub("stl"), name);
            var tris = new List<StlTriangle>
            {
                // Minimal closed box (0..0.1, 0..0.02, 0..0.02) in meters (100x20x20 mm)
                new(new(0,0,0), new(100,0,0), new(100,20,0)),
                new(new(0,0,0), new(100,20,0), new(0,20,0)),
                new(new(0,0,20), new(100,20,20), new(100,0,20)),
                new(new(0,0,20), new(0,20,20), new(100,20,20)),
                new(new(0,0,0), new(0,20,0), new(0,20,20)),
                new(new(0,0,0), new(0,20,20), new(0,0,20)),
                new(new(100,0,0), new(100,20,20), new(100,20,0)),
                new(new(100,0,0), new(100,0,20), new(100,20,20)),
                new(new(0,0,0), new(0,0,20), new(100,0,20)),
                new(new(0,0,0), new(100,0,20), new(100,0,0)),
                new(new(0,20,0), new(100,20,0), new(100,20,20)),
                new(new(0,20,0), new(100,20,20), new(0,20,20))
            };
            StlWriter.WriteBinary(stlPath, tris);
            return stlPath;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(8)]
        [InlineData(12)]
        [InlineData(16)]
        [InlineData(20)]
        public void FactorizeSubdomains_ExactProduct_And_RespectsAspectRatio(int cores)
        {
            var iso = OpenFoamCaseGenerator.FactorizeSubdomains(cores, new Vector3(1f, 1f, 1f));
            Assert.Equal(cores, iso.Nx * iso.Ny * iso.Nz);
            Assert.True(iso.Nx >= 1 && iso.Ny >= 1 && iso.Nz >= 1);

            // Elongated along X (100 x 10 x 10): longest axis must get the largest factor
            var elongX = OpenFoamCaseGenerator.FactorizeSubdomains(cores, new Vector3(100f, 10f, 10f));
            Assert.Equal(cores, elongX.Nx * elongX.Ny * elongX.Nz);
            Assert.True(elongX.Nx >= elongX.Ny && elongX.Nx >= elongX.Nz,
                $"Cores={cores}: expected Nx >= Ny,Nz for (100,10,10), got ({elongX.Nx},{elongX.Ny},{elongX.Nz})");

            // Elongated along Z (10 x 10 x 100): Z axis must get the largest factor
            var elongZ = OpenFoamCaseGenerator.FactorizeSubdomains(cores, new Vector3(10f, 10f, 100f));
            Assert.Equal(cores, elongZ.Nx * elongZ.Ny * elongZ.Nz);
            Assert.True(elongZ.Nz >= elongZ.Nx && elongZ.Nz >= elongZ.Ny,
                $"Cores={cores}: expected Nz >= Nx,Ny for (10,10,100), got ({elongZ.Nx},{elongZ.Ny},{elongZ.Nz})");
        }

        [Theory]
        [InlineData("scotch", false)]
        [InlineData("hierarchical", true)]
        [InlineData("simple", true)]
        [InlineData("kahip", false)]
        public void WriteDecomposeParDict_Emits_Expected_Method_And_Coeffs(string method, bool expectsCoeffs)
        {
            string caseDir = Sub($"decomp_{method}");
            var opts = new OpenFoamOptions { DecompositionMethod = method, SerialSnappyMeshing = true };
            OpenFoamCaseGenerator.WriteDecomposeParDict(caseDir, opts, mpiCores: 12, domainSize: new Vector3(100f, 20f, 20f));

            string dictPath = Path.Combine(caseDir, "system", "decomposeParDict");
            Assert.True(File.Exists(dictPath));
            string content = File.ReadAllText(dictPath);

            Assert.Contains("numberOfSubdomains 12;", content);
            Assert.Contains($"method          {method};", content);
            if (expectsCoeffs)
            {
                Assert.Contains($"{method}Coeffs", content);
                Assert.Contains("delta           0.001;", content);
                if (method == "hierarchical")
                    Assert.Contains("order           xyz;", content);
            }
            else
            {
                Assert.DoesNotContain("hierarchicalCoeffs", content);
                Assert.DoesNotContain("simpleCoeffs", content);
            }
        }

        [Fact]
        public void SerialSnappyMeshing_Runs_Snappy_On_SingleCore_While_Writing_Parallel_DecomposeParDict()
        {
            string stlPath = WriteSimplePipeStl();
            string workDir = Sub("serial_snappy");
            var recordedCalls = new List<(string Cmd, int Cores)>();

            var runnerMock = new Mock<IOpenFoamCommandRunner>();
            runnerMock.Setup(r => r.Run(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<OpenFoamOptions>(), It.IsAny<int>()))
                .Returns((string _, string cmd, OpenFoamOptions _, int cores) =>
                {
                    recordedCalls.Add((cmd, cores));
                    if (cmd.Contains("checkMesh", StringComparison.Ordinal))
                    {
                        return new OpenFoamCommandResult(0,
                            "cells:            20000\nhexahedra:        18000\nprisms:           2000\n" +
                            "Max non-orthogonality = 42.0\nMax skewness = 1.2\nMesh OK.\n", "");
                    }
                    if (cmd.Contains("snappyHexMesh", StringComparison.Ordinal))
                    {
                        return new OpenFoamCommandResult(0,
                            "patch     faces    layers avg thickness[m]\n" +
                            "wall      5000     5      0.0005  (96.0%)\n", "");
                    }
                    return new OpenFoamCommandResult(0, "", "");
                });

            var opts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                DecompositionMethod = "hierarchical",
                SerialSnappyMeshing = true,
                AddLayers = true,
                BoundaryLayerLayers = 5,
                BaseCellSizeMm = 4f
            };
            var mesher = new OpenFoamSnappyMesher(opts, runnerMock.Object);
            var req = new MeshRequest(
                stlPath,
                1,
                1,
                new SimulationConfig { MpiCores = 8 },
                1.0f,
                workDir,
                1.0f);

            string caseDir = mesher.GenerateMesh(req);

            // snappyHexMesh ran serially on 1 core, with NO decomposePar / reconstructParMesh during meshing
            Assert.Contains(recordedCalls, c => c.Cmd.Contains("snappyHexMesh -overwrite", StringComparison.Ordinal) && c.Cores == 1);
            Assert.DoesNotContain(recordedCalls, c => c.Cmd.Contains("decomposePar", StringComparison.Ordinal));
            Assert.DoesNotContain(recordedCalls, c => c.Cmd.Contains("reconstructParMesh", StringComparison.Ordinal));

            // decomposeParDict was still written for 8 MPI cores so simpleFoam can run in parallel
            string decomp = File.ReadAllText(Path.Combine(caseDir, "system", "decomposeParDict"));
            Assert.Contains("numberOfSubdomains 8;", decomp);
            Assert.Contains("method          hierarchical;", decomp);
            Assert.Equal(0f, mesher.LastMeshMetrics["OpenFoam_LayerRetryStage"]);
            Assert.Equal(0f, mesher.LastMeshMetrics[OpenFoamSnappyMesher.BudgetCappedKey]);
        }

        private const string CheckMeshOk = "cells:            20000\nhexahedra:        18000\nMax skewness = 1.2\nMesh OK.\n";

        [Theory]
        [InlineData("Stopping refinement since too many cells")]
        [InlineData("Number of cells 15000123 exceeds maxGlobalCells 15000000")]
        [InlineData("Processor 3 EXCEEDS MAXLOCALCELLS")]
        [InlineData("reached maxGlobalCells")]
        [InlineData("No cells marked for refinement since reached limit 15000000.")]
        [InlineData("Reached refinement limit.")]
        public void MeshQualityParser_Detects_The_Snappy_Cell_Cap(string line)
        {
            OpenFoamMeshQualityReport report = OpenFoamMeshQualityParser.Parse(
                CheckMeshOk, "Feature refinement iteration 3\n  " + line + "\r\nFinished meshing\n");
            Assert.True(report.HitCellBudgetCap);
            Assert.Equal(line, report.CellBudgetCapDetail);

            // A capped mesh is valid: warning, not a gate violation
            OpenFoamMeshGateResult gate = OpenFoamMeshQualityParser.EvaluateGates(report, new OpenFoamOptions());
            Assert.True(gate.Passed);
            Assert.Contains(gate.Warnings!, w => w.StartsWith("[MESH][WARN] snappyHexMesh hit maxGlobalCells/maxLocalCells cap", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("Stopping refining since too few cells selected.")]
        [InlineData("    maxLocalCells   4000000;\n    maxGlobalCells  15000000;")]
        public void MeshQualityParser_Does_Not_Report_A_Cap_For_A_Normal_Log(string? log)
        {
            OpenFoamMeshQualityReport report = OpenFoamMeshQualityParser.Parse(CheckMeshOk, log);
            Assert.False(report.HitCellBudgetCap);
            Assert.Null(report.CellBudgetCapDetail);
            Assert.Empty(report.Warnings);
        }

        [Fact]
        public void SnappyMesher_Publishes_Mesh_BudgetCapped()
        {
            var runner = new Mock<IOpenFoamCommandRunner>();
            runner.Setup(r => r.Run(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<OpenFoamOptions>(), It.IsAny<int>()))
                .Returns((string _, string cmd, OpenFoamOptions _, int _) => new OpenFoamCommandResult(0,
                    cmd.Contains("checkMesh", StringComparison.Ordinal) ? CheckMeshOk
                    : cmd.Contains("snappyHexMesh", StringComparison.Ordinal) ? "Reached refinement limit.\n"
                    : "", ""));
            var mesher = new OpenFoamSnappyMesher(new OpenFoamOptions { DomainMode = "External3D", BaseCellSizeMm = 4f }, runner.Object);
            mesher.GenerateMesh(new MeshRequest(WriteSimplePipeStl("capped.stl"), 1, 1, new SimulationConfig { MpiCores = 1 }, 1.0f, Sub("capped"), 1.0f));
            Assert.Equal(1f, mesher.LastMeshMetrics[OpenFoamSnappyMesher.BudgetCappedKey]);
        }

        /// <summary>SI-4.5: every value listed as fixed really appears in a generated case (the list cannot drift).</summary>
        [Fact]
        public void Fixed_Entries_Listed_For_The_Control_Room_Appear_In_The_Generated_Case()
        {
            string stlPath = WriteSimplePipeStl("fixed.stl");
            string dir = Sub("fixed_entries");
            var options = new OpenFoamOptions { DomainMode = "External3D", AddLayers = true, BaseCellSizeMm = 4f };
            OpenFoamCaseGenerator.Generate(dir, new MeshRequest(stlPath, 1, 1, new SimulationConfig { MpiCores = 1 }, 1.0f, dir, 1.0f), options);
            Assert.NotEmpty(OpenFoamCaseGenerator.FixedEntries);
            foreach (FixedNativeEntry e in OpenFoamCaseGenerator.FixedEntries)
            {
                string text = File.ReadAllText(Path.Combine(dir, e.File.Replace('/', Path.DirectorySeparatorChar)));
                string leaf = e.Key.Substring(e.Key.LastIndexOf('.') + 1);
                Assert.True(System.Text.RegularExpressions.Regex.IsMatch(text, $@"\b{System.Text.RegularExpressions.Regex.Escape(leaf)}\s+{System.Text.RegularExpressions.Regex.Escape(e.Value)};"),
                    $"{e.File}: '{leaf} {e.Value};' not found");
            }

            // SI-5: the values as written are recorded next to the case (run dir/native-values/openfoam_<case>.json).
            string recorded = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dir))!, "native-values", "openfoam_" + Path.GetFileName(dir) + ".json");
            Assert.True(File.Exists(recorded), recorded);
            var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(recorded))!;
            var values = record["Values"]!.AsArray();
            string Written(string setting, string keyEnd) => values.First(v => v!["Setting"]!.GetValue<string>() == setting && v["Key"]!.GetValue<string>().EndsWith(keyEnd))!["Written"]!.GetValue<string>();
            Assert.Equal("5", Written("NRelaxIter", "nRelaxIter"));
            Assert.Equal(options.BoundaryLayerLayers.ToString(), Written("BoundaryLayerLayers", "nSurfaceLayers"));
            Assert.Equal(options.Application, Written("Application", "application"));
            Assert.Equal(OpenFoamCaseGenerator.FixedEntries.Count, record["Fixed"]!.AsArray().Count);
            Assert.All(record["Fixed"]!.AsArray(), f => Assert.Equal(f!["Expected"]!.GetValue<string>(), f["Written"]!.GetValue<string>()));
        }

        [Fact]
        public void AddLayersControls_Emits_Default_And_Organic_Parameters_And_RetryLadder_Tracks_Stage()
        {
            string stlPath = WriteSimplePipeStl("organic.stl");
            var config = new SimulationConfig { MpiCores = 1 };

            // 1. Default options: legacy values preserved, optional keywords omitted
            string defaultDir = Sub("layers_default");
            var defaultOpts = new OpenFoamOptions { DomainMode = "External3D", AddLayers = true, BaseCellSizeMm = 4f };
            OpenFoamCaseGenerator.Generate(defaultDir, new MeshRequest(stlPath, 1, 1, config, 1.0f, defaultDir, 1.0f), defaultOpts);
            string defaultSnappy = File.ReadAllText(Path.Combine(defaultDir, "system", "snappyHexMeshDict"));

            Assert.Contains("featureAngle    60;", defaultSnappy);
            Assert.Contains("nRelaxIter      5;", defaultSnappy);
            Assert.Contains("maxThicknessToMedialRatio 0.3;", defaultSnappy);
            Assert.Contains("minMedialAxisAngle 90;", defaultSnappy);
            Assert.DoesNotContain("slipFeatureAngle", defaultSnappy);
            Assert.DoesNotContain("nRelaxedIter", defaultSnappy);
            Assert.DoesNotContain("nMedialAxisIter", defaultSnappy);

            // 2. Organic vascular options: all 7 addLayersControls properties emitted
            string organicDir = Sub("layers_organic");
            var organicOpts = new OpenFoamOptions
            {
                DomainMode = "External3D",
                AddLayers = true,
                BaseCellSizeMm = 4f,
                LayerFeatureAngleDeg = 120f,
                SlipFeatureAngle = 30f,
                MinMedialAxisAngle = 120f,
                MaxThicknessToMedialRatio = 0.45f,
                NRelaxIter = 8,
                NRelaxedIter = 20,
                NMedialAxisIter = 10
            };
            OpenFoamCaseGenerator.Generate(organicDir, new MeshRequest(stlPath, 1, 1, config, 1.0f, organicDir, 1.0f), organicOpts);
            string organicSnappy = File.ReadAllText(Path.Combine(organicDir, "system", "snappyHexMeshDict"));

            Assert.Contains("featureAngle    120;", organicSnappy);
            Assert.Contains("slipFeatureAngle 30;", organicSnappy);
            Assert.Contains("nRelaxIter      8;", organicSnappy);
            Assert.Contains("nRelaxedIter    20;", organicSnappy);
            Assert.Contains("nMedialAxisIter 10;", organicSnappy);
            Assert.Contains("maxThicknessToMedialRatio 0.45;", organicSnappy);
            Assert.Contains("minMedialAxisAngle 120;", organicSnappy);

            // 3. Finer retry ladder check
            Assert.Equal(new[] { 0.06f, 0.10f, 0.18f, 0.25f }, OpenFoamSnappyMesher.CoverageRetryRatios);
        }
    }
}
