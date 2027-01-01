using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Topology;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.2c mandatory verification suite (Plan §F &amp; reviewer requirements):
    /// <list type="number">
    /// <item><see cref="VoxelDensityField"/> ZLib binary round-trip + <see cref="VtiDensityWriter"/> ZLib binary <c>.vti</c> (+ live PyVista verification).</item>
    /// <item>Smooth <c>PicoGkSimpReconstruct</c> <c>IImplicit</c> hand-over with <c>SmoothMm = 0</c>: slanted round strut peak-to-peak roughness &lt;= 0.4 grower voxels, watertight &amp; non-inverted STL, volume &amp; displacement within 5 % of grower prediction.</item>
    /// <item><see cref="PrintSheet"/> (<c>print_sheet.json</c>) written on every structural result and FDM layer model active by default (<c>PLA_FDM_*</c>/<c>CPE_FDM_*</c>) with <c>Fem_MinInterlayerSafetyFactor</c> governing <c>Fem_MinSafetyFactor</c>.</item>
    /// <item>High-contrast random 0/1 field (<c>E_min = 1e-6 E_0</c>, <c>E_z/E_xy ≈ 0.3</c>), floating-island actionable error + <c>DroppedPivots</c> logging, and oblique <c>BuildDirection = [1, 1, 1]</c> voxelization &amp; orthotropy.</item>
    /// </list>
    /// </summary>
    [Collection("NativeGrower")]
    public sealed class NativeGrowerEndToEndTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public NativeGrowerEndToEndTests(ITestOutputHelper output) => _output = output;

        // ----------------------------------------------------------------------------------------------------------
        // 1. VoxelDensityField ZLib Binary Round-Trip + ZLib Binary .vti + Live PyVista Check
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void VoxelDensityField_RoundTrip_And_VtiZLib_Are_Compact_Valid_And_PyVistaReadable()
        {
            const int nx = 12, ny = 10, nz = 8;
            const double h = 0.8;
            double[] origin = { -4.5, 1.25, -0.75 };
            double[,] rotMat = BuildFrame.ComputeRotation(new[] { 1.0, 1.0, 1.0 });
            double[] rotFlat = VoxelDensityField.FlattenRotation(rotMat);

            int total = nx * ny * nz;
            var printed = new float[total];
            var designX = new float[total];
            var nonDesign = new byte[total];
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int idx = i + nx * (j + ny * k);
                // Smooth linear ramp along build X so trilinear & gradient checks are analytical
                float xi = Math.Clamp((float)i / (nx - 1), 0f, 1f);
                printed[idx] = xi;
                designX[idx] = Math.Clamp(0.2f + 0.6f * xi, 0f, 1f);
                nonDesign[idx] = (byte)(i == 0 ? 1 : 0);
            }

            var original = new VoxelDensityField(nx, ny, nz, h, origin, rotFlat, printed, designX, beta: 8.0, isoLevel: 0.5f);
            string fieldPath = Path.Combine(Sub("field"), VoxelDensityField.DefaultFileName);
            original.Write(fieldPath);

            Assert.True(File.Exists(fieldPath));
            long rawPayloadBytes = 2L * total * sizeof(float);
            long fileBytes = new FileInfo(fieldPath).Length;
            _output.WriteLine($"VoxelDensityField size: {fileBytes} bytes (raw float32 payload {rawPayloadBytes} bytes)");
            Assert.True(fileBytes < rawPayloadBytes, "ZLib-compressed density field should be smaller than uncompressed floats.");

            VoxelDensityField loaded = VoxelDensityField.Read(fieldPath);
            Assert.Equal(nx, loaded.Nx);
            Assert.Equal(ny, loaded.Ny);
            Assert.Equal(nz, loaded.Nz);
            Assert.Equal(h, loaded.VoxelSizeMm, 12);
            Assert.Equal(origin, loaded.OriginMm);
            Assert.Equal(rotFlat, loaded.BuildRotation);
            Assert.Equal(8.0, loaded.Beta!.Value, 12);
            Assert.Equal(0.5f, loaded.IsoLevel);
            Assert.Equal(printed, loaded.PrintedDensity);
            Assert.Equal(designX, loaded.DesignVariableX);

            // World-space sampling checks: center of voxel (i, j, k) maps back to world via R^T
            Span<double> worldPt = stackalloc double[3];
            for (int i = 1; i < nx - 1; i += 2)
            {
                double bx = origin[0] + (i + 0.5) * h;
                double by = origin[1] + (4 + 0.5) * h;
                double bz = origin[2] + (3 + 0.5) * h;
                BuildFrame.ToWorld(rotMat, bx, by, bz, worldPt);

                float sampled = loaded.SampleTrilinearWorld((float)worldPt[0], (float)worldPt[1], (float)worldPt[2]);
                float expected = (float)i / (nx - 1);
                Assert.InRange(Math.Abs(sampled - expected), 0f, 1e-4f);

                float sdf = loaded.SampleSignedDistanceLikeWorld((float)worldPt[0], (float)worldPt[1], (float)worldPt[2]);
                Assert.True(float.IsFinite(sdf));
                if (expected > 0.5f + 1e-3f) Assert.True(sdf < 0f, $"Expected negative SDF inside (xi={expected}), got {sdf}");
                if (expected < 0.5f - 1e-3f) Assert.True(sdf > 0f, $"Expected positive SDF outside (xi={expected}), got {sdf}");
            }

            // Exact zero crossing on xi = 0.5 (midpoint at fx = (nx-1)/2 = 5.5)
            BuildFrame.ToWorld(rotMat, origin[0] + (5.5 + 0.5) * h, origin[1] + 4.5 * h, origin[2] + 3.5 * h, worldPt);
            float zeroSdf = loaded.SampleSignedDistanceLikeWorld((float)worldPt[0], (float)worldPt[1], (float)worldPt[2]);
            Assert.InRange(Math.Abs(zeroSdf), 0f, 1e-4f);

            // Far outside grid: positive, bounded, finite
            float farSdf = loaded.SampleSignedDistanceLikeWorld(1000f, 1000f, 1000f);
            Assert.True(float.IsFinite(farSdf) && farSdf > 0f);

            // ZLib binary .vti writer check
            string vtiPath = Path.Combine(Sub("vti"), "density_field.vti");
            VtiDensityWriter.Write(vtiPath, loaded, nonDesign);
            Assert.True(File.Exists(vtiPath));

            string vtiTextPrefix = Encoding.ASCII.GetString(File.ReadAllBytes(vtiPath).Take(1200).ToArray());
            Assert.Contains("type=\"ImageData\"", vtiTextPrefix);
            Assert.Contains("compressor=\"vtkZLibDataCompressor\"", vtiTextPrefix);
            Assert.Contains("<AppendedData encoding=\"raw\">", vtiTextPrefix);
            Assert.Contains("type=\"Float32\" Name=\"density\"", vtiTextPrefix);
            Assert.Contains("type=\"Float32\" Name=\"design_x\"", vtiTextPrefix);
            Assert.Contains("type=\"UInt8\" Name=\"non_design\"", vtiTextPrefix);
            Assert.DoesNotContain("format=\"ascii\"", vtiTextPrefix);

            // Live PyVista validation when opt-py is installed (WSL / Linux dev environment)
            const string optPy = "/home/leonardo/miniconda/envs/opt-py/bin/python";
            if (File.Exists(optPy))
            {
                string pyScript =
                    "import sys, numpy as np, pyvista as pv; " +
                    "g = pv.read(sys.argv[1]); " +
                    "assert g.dimensions == (13, 11, 9), f'bad dims {g.dimensions}'; " +
                    "assert np.allclose(g.spacing, (0.8, 0.8, 0.8), atol=1e-6), f'bad spacing {g.spacing}'; " +
                    "assert 'density' in g.cell_data and 'design_x' in g.cell_data and 'non_design' in g.cell_data; " +
                    "d = g.cell_data['density']; " +
                    "assert d.dtype == np.float32 and d.size == 960; " +
                    "assert abs(float(d[0]) - 0.0) < 1e-6 and abs(float(d[11]) - 1.0) < 1e-6; " +
                    "print('PYVISTA_VTI_OK', g.dimensions, d.dtype, d.min(), d.max())";

                var psi = new ProcessStartInfo
                {
                    FileName = optPy,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(pyScript);
                psi.ArgumentList.Add(vtiPath);

                using Process proc = Process.Start(psi)!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(30_000);
                _output.WriteLine($"[PyVista VTI] exit={proc.ExitCode} stdout={stdout.Trim()} stderr={stderr.Trim()}");
                Assert.Equal(0, proc.ExitCode);
                Assert.Contains("PYVISTA_VTI_OK", stdout);
            }
        }

        // ----------------------------------------------------------------------------------------------------------
        // 2. Smooth PicoGkSimpReconstruct IImplicit Hand-Over (Plan §C.11 & §F)
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void SmoothHandover_SlantedRoundStrut_Roughness_Under_04_GrowerVoxels_WithoutSmoothing()
        {
            // Plan §C.11 benchmark: slanted round strut of ~6 grower voxels diameter
            // (grower h = 0.7 mm, radius R = 2.1 mm, PicoGK voxel size = 0.2 mm, SmoothMm = 0).
            const double h = 0.7;
            const double radiusMm = 2.1; // diameter = 6 grower voxels
            const int nx = 28, ny = 28, nz = 32;
            double[] origin = { 0.0, 0.0, 0.0 };
            double[] identityRot = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };

            Vector3 p0 = new(6.0f, 6.0f, 3.5f);
            Vector3 p1 = new(13.5f, 12.0f, 18.5f);
            Vector3 axis = Vector3.Normalize(p1 - p0);
            float lengthMm = Vector3.Distance(p0, p1);

            // Populate smooth continuous printed density xi in [0, 1] by sub-voxel occupancy + 1-voxel smooth filter
            // (representing a filtered grower field whose xi = 0.5 isosurface is the true cylinder surface).
            var rawOcc = new float[nx * ny * nz];
            const int sub = 4;
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int inside = 0;
                for (int sz = 0; sz < sub; sz++)
                for (int sy = 0; sy < sub; sy++)
                for (int sx = 0; sx < sub; sx++)
                {
                    float wx = (float)(origin[0] + (i + (sx + 0.5) / sub) * h);
                    float wy = (float)(origin[1] + (j + (sy + 0.5) / sub) * h);
                    float wz = (float)(origin[2] + (k + (sz + 0.5) / sub) * h);
                    Vector3 rel = new Vector3(wx, wy, wz) - p0;
                    float axial = Vector3.Dot(rel, axis);
                    if (axial >= 0f && axial <= lengthMm)
                    {
                        float radial = (rel - axial * axis).Length();
                        if (radial <= (float)radiusMm) inside++;
                    }
                }
                rawOcc[i + nx * (j + ny * k)] = (float)inside / (sub * sub * sub);
            }

            var field = new VoxelDensityField(nx, ny, nz, h, origin, identityRot, rawOcc);
            string fieldPath = Path.Combine(Sub("strut_field"), VoxelDensityField.DefaultFileName);
            field.Write(fieldPath);

            var projectContext = new ProjectContext(
                "SmoothHandoverStrut",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "SmoothHandoverStrut" });

            var step = new WorkflowStepConfig
            {
                Id = "reconstruct",
                Type = WorkflowStepType.Transform,
                Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject
                {
                    ["SmoothMm"] = 0.0,
                    ["DetectFloatingStarts"] = false
                }
            };
            var candidate = new CandidateRecord
            {
                CandidateId = "SlantedStrut",
                Artifacts = { [VoxelDensityField.ArtifactKey] = fieldPath }
            };

            var reconstructor = new SimpReconstructionTransformer();
            CandidateRecord? reconstructed = null;
            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 0.2f, () =>
            {
                reconstructed = reconstructor.Transform(
                    candidate,
                    new TransformContext(projectContext, step, Sub("strut_recon"), step.Options));
            });

            Assert.NotNull(reconstructed);
            Assert.Equal(1f, reconstructed!.Metrics["Reconstructed_UsedDensityField"]);
            string stlPath = reconstructed.Artifacts["geometry.solid"];
            Assert.True(File.Exists(stlPath));

            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(stlPath);
            (int openEdges, int nonManifoldEdges) = MeshMetrics.CountBoundaryAndNonManifoldEdges(tris);
            var meas = MeshMetrics.Measure(tris);
            Assert.Equal(0, openEdges);
            Assert.Equal(0, nonManifoldEdges);
            Assert.True(meas.Volume > 0f, "Reconstructed STL must have positive (non-inverted) volume.");

            // Measure peak-to-peak radial deviation on the lateral barrel away from the two end caps
            double minR = double.PositiveInfinity, maxR = double.NegativeInfinity;
            int lateralCount = 0;
            foreach (StlTriangle tri in tris)
            {
                foreach (Vector3 v in new[] { tri.A, tri.B, tri.C })
                {
                    Vector3 rel = v - p0;
                    float axial = Vector3.Dot(rel, axis);
                    if (axial >= 2.5f * (float)h && axial <= lengthMm - 2.5f * (float)h)
                    {
                        double r = (rel - axial * axis).Length();
                        if (r < minR) minR = r;
                        if (r > maxR) maxR = r;
                        lateralCount++;
                    }
                }
            }

            Assert.True(lateralCount > 100, $"Too few lateral vertices sampled ({lateralCount}).");
            double peakToPeakMm = maxR - minR;
            double peakToPeakVoxels = peakToPeakMm / h;
            double expectedCylVol = Math.PI * radiusMm * radiusMm * lengthMm;
            double volErrPct = 100.0 * Math.Abs(meas.Volume - expectedCylVol) / expectedCylVol;

            _output.WriteLine(FormattableString.Invariant(
                $"[SmoothHandover Strut] lateralVerts={lateralCount}, r in [{minR:F4}, {maxR:F4}] mm (true {radiusMm:F2}), peak-to-peak={peakToPeakMm:F4} mm = {peakToPeakVoxels:F3} grower voxels (limit <= 0.4), STL vol={meas.Volume:F1} mm3 vs analytic {expectedCylVol:F1} mm3 (err {volErrPct:F2} %)"));

            Assert.True(peakToPeakVoxels <= 0.4,
                FormattableString.Invariant($"Peak-to-peak surface roughness {peakToPeakVoxels:F3} grower voxels exceeds limit 0.4 without smoothing."));
        }

        [Fact]
        public void SmoothHandover_SharpCorners_And_SingleVoxel_Features_Export_Watertight_Stl()
        {
            // Hard 0/1 field: an L-shaped block with sharp 90° (convex and concave) corners, a 1-voxel-thick web standing on
            // it and a single-voxel spike/ledge -> PicoGkSimpReconstruct (SmoothMm = 0) must give a strictly watertight STL.
            const double h = 1.0;
            const int nx = 14, ny = 12, nz = 12;
            double[] origin = { 0.0, 0.0, 0.0 };
            double[] identityRot = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            var occ = new float[nx * ny * nz];
            void Set(int i, int j, int k) => occ[i + nx * (j + ny * k)] = 1f;

            for (int k = 2; k < 6; k++)
            for (int j = 2; j < 10; j++)
            for (int i = 2; i < 12; i++)
                if (!(i >= 7 && j >= 6)) Set(i, j, k);          // L-shaped base: concave 90° corner at (7, 6)
            for (int k = 6; k < 10; k++)
            for (int i = 2; i < 7; i++)
                Set(i, 4, k);                                    // 1-voxel-thick web
            for (int k = 6; k < 10; k++) Set(10, 3, k);          // 1-voxel spike
            Set(12, 3, 4);                                       // 1-voxel ledge on the side face

            var field = new VoxelDensityField(nx, ny, nz, h, origin, identityRot, occ);
            string fieldPath = Path.Combine(Sub("corner_field"), VoxelDensityField.DefaultFileName);
            field.Write(fieldPath);

            var projectContext = new ProjectContext("SharpCorners", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "SharpCorners" });
            var step = new WorkflowStepConfig
            {
                Id = "reconstruct",
                Type = WorkflowStepType.Transform,
                Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject { ["SmoothMm"] = 0.0, ["DetectFloatingStarts"] = false }
            };
            var candidate = new CandidateRecord { CandidateId = "SharpCorners", Artifacts = { [VoxelDensityField.ArtifactKey] = fieldPath } };

            CandidateRecord? reconstructed = null;
            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 0.25f, () =>
            {
                reconstructed = new SimpReconstructionTransformer().Transform(
                    candidate, new TransformContext(projectContext, step, Sub("corner_recon"), step.Options));
            });

            Assert.NotNull(reconstructed);
            Assert.Equal(1f, reconstructed!.Metrics["Reconstructed_UsedDensityField"]);
            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(reconstructed.Artifacts["geometry.solid"]);
            (int openEdges, int nonManifoldEdges) = MeshMetrics.CountBoundaryAndNonManifoldEdges(tris);
            var meas = MeshMetrics.Measure(tris);
            _output.WriteLine(FormattableString.Invariant($"[SharpCorners] {tris.Count} triangles, openEdges={openEdges}, nonManifold={nonManifoldEdges}, volume={meas.Volume:F2} mm3"));

            Assert.True(tris.Count > 0);
            Assert.Equal(0, openEdges);
            Assert.Equal(0, nonManifoldEdges);
            Assert.True(meas.Volume > 0f, "Reconstructed STL must have positive (non-inverted) volume.");
        }

        [Fact]
        public void SmoothHandover_GrowerToPicoGk_Watertight_And_VolumeDisplacement_Agree_Within_5Percent()
        {
            // Full pipeline: Native Grower (VoxelSimpTopologyOptimizer) -> field.topopt.field ->
            // PicoGkSimpReconstruct (SmoothMm = 0) -> watertight non-inverted STL ->
            // verify STL volume & static tip displacement agree with grower prediction within 5 %.
            const double h = 1.0;
            string geomDir = Sub("grower_e2e_geom");
            string envStl = Path.Combine(geomDir, "envelope.stl");
            string ndStl = Path.Combine(geomDir, "non_design.stl");
            string zonesPath = Path.Combine(geomDir, "zones.json");

            StlWriter.WriteBinary(envStl, BuildBoxTriangles(0f, 20f, 0f, 8f, 0f, 10f));
            var ndTris = new List<StlTriangle>();
            ndTris.AddRange(BuildBoxTriangles(0f, 2f, 0f, 8f, 0f, 10f));
            ndTris.AddRange(BuildBoxTriangles(18f, 20f, 0f, 8f, 0f, 4f));
            StlWriter.WriteBinary(ndStl, ndTris);

            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: new Vector3(0f, 4f, 5f), Axis: Vector3.UnitX, LengthMm: 0.4f),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(20f, 4f, 2f), Axis: Vector3.UnitX, LengthMm: 0.4f)
            };
            File.WriteAllText(zonesPath, JsonSerializer.Serialize(new
            {
                boundaryZones = zones.Select(z => new
                {
                    name = z.Name,
                    role = z.Role.ToString(),
                    shape = z.Shape.ToString(),
                    origin = new[] { z.Origin.X, z.Origin.Y, z.Origin.Z },
                    axis = new[] { z.Axis.X, z.Axis.Y, z.Axis.Z },
                    lengthMm = z.LengthMm
                })
            }));

            var femOptions = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -200.0 } }
                }
            };

            var projectContext = new ProjectContext(
                "GrowerHandoverE2E",
                null,
                null,
                SimulationConfig.CreateDefault(),
                new ProjectConfig { ProjectName = "GrowerHandoverE2E" });

            var optimizer = new VoxelSimpTopologyOptimizer(femOptionsOverride: femOptions);
            var growStep = new WorkflowStepConfig
            {
                Id = "grow",
                Type = WorkflowStepType.TopologyOptimize,
                Backend = VoxelSimpTopologyOptimizer.DefaultBackendName,
                MaxOverhangDeg = 45.0f,
                BuildDirection = new[] { 0f, 0f, 1f },
                NonDesignArtifact = "geometry.non_design",
                Options = new JsonObject
                {
                    ["MinThicknessMm"] = 3.0,
                    ["VoxelSizeMm"] = h,
                    ["EnableOverhangFilter"] = true,
                    ["SelfWeight"] = false,
                    ["MaxIterations"] = 90,
                    ["MaxDegreeOfParallelism"] = 2
                }
            };
            var inputCand = new CandidateRecord
            {
                CandidateId = "Beam_E2E",
                Artifacts =
                {
                    [VoxelSimpTopologyOptimizer.DesignEnvelopeArtifactKey] = envStl,
                    ["geometry.non_design"] = ndStl,
                    [OutputConventions.ZonesManifestArtifactKey] = zonesPath
                }
            };

            CandidateRecord grown = optimizer.Optimize(new TopologyOptimizationRequest(inputCand, growStep, Sub("grow_out"), projectContext));
            Assert.True(File.Exists(grown.Artifacts[VoxelDensityField.ArtifactKey]));
            Assert.True(File.Exists(grown.Artifacts[PrintSheet.ArtifactKey]));

            float growerVolMm3 = grown.Metrics["TopoOpt_MaterialVolumeMm3"];
            float growerCompNmm = grown.Metrics["TopoOpt_ComplianceNmm"];
            // Force-weighted tip displacement along load direction: u_tip = compliance / |F|
            double growerTipDispMm = growerCompNmm / 200.0;

            var reconStep = new WorkflowStepConfig
            {
                Id = "reconstruct",
                Type = WorkflowStepType.Transform,
                Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject
                {
                    ["SmoothMm"] = 0.0,
                    ["CutMinZMm"] = 0.0,
                    ["PrintBedZ"] = 0.0,
                    ["DetectFloatingStarts"] = true
                }
            };
            var reconstructor = new SimpReconstructionTransformer();
            CandidateRecord? reconstructed = null;
            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 0.25f, () =>
            {
                reconstructed = reconstructor.Transform(
                    grown.Clone(),
                    new TransformContext(projectContext, reconStep, Sub("recon_out"), reconStep.Options));
            });

            Assert.NotNull(reconstructed);
            string stlPath = reconstructed!.Artifacts["geometry.solid"];
            Assert.True(File.Exists(stlPath));

            IReadOnlyList<StlTriangle> stlTris = StlWriter.ReadTriangles(stlPath);
            (int openEdges, int nonManifoldEdges) = MeshMetrics.CountBoundaryAndNonManifoldEdges(stlTris);
            var meas = MeshMetrics.Measure(stlTris);
            Assert.Equal(0, openEdges);
            Assert.Equal(0, nonManifoldEdges);
            Assert.True(meas.Volume > 0f, "Reconstructed STL volume must be positive (non-inverted).");

            double volRelErr = Math.Abs(meas.Volume - growerVolMm3) / growerVolMm3;

            // Independent displacement check of the reconstructed STL geometry (at finer pitch h/2 = 0.5 mm)
            VoxelGrid stlGrid = VoxelGrid.FromStl(stlTris, 0.5, new[] { 0.0, 0.0, 1.0 });
            ResolvedFemMaterial mat = femOptions.Material.ResolveEffective();
            IncompatibleVoxelElement elem = IncompatibleVoxelElement.ForMaterial(0.5, mat);
            IReadOnlyList<VoxelLoadCase> stlCases = VoxelBoundaryConditions.Build(stlGrid, femOptions, zones);
            var stlSolver = new MatrixFreeMultigridSolver(stlGrid, elem, stlCases[0].FixedDofs,
                options: new MultigridSolverOptions { Tolerance = 1e-6, MaxDegreeOfParallelism = 2 });
            var ones = new double[stlGrid.ActiveElementCount];
            Array.Fill(ones, 1.0);
            VoxelSolveResult stlSolve = stlSolver.Solve(stlCases[0].AssembleLoad(stlGrid, ones));
            double stlTipDispMm = stlSolve.ComplianceNmm / 200.0;
            double dispRelErr = Math.Abs(stlTipDispMm - growerTipDispMm) / growerTipDispMm;

            _output.WriteLine(FormattableString.Invariant(
                $"[Grower->PicoGK E2E] Grower vol={growerVolMm3:F1} mm3 vs STL vol={meas.Volume:F1} mm3 (err {volRelErr * 100:F2} %); Grower u_tip={growerTipDispMm:G5} mm vs STL u_tip={stlTipDispMm:G5} mm (err {dispRelErr * 100:F2} %); openEdges={openEdges}, nonManifold={nonManifoldEdges}"));

            Assert.True(volRelErr <= 0.05, FormattableString.Invariant($"STL volume deviates by {volRelErr * 100:F2} % (> 5 %) from grower prediction."));
            Assert.True(dispRelErr <= 0.05, FormattableString.Invariant($"STL displacement deviates by {dispRelErr * 100:F2} % (> 5 %) from grower prediction."));
        }

        // ----------------------------------------------------------------------------------------------------------
        // 3. Print Sheet & FDM Layer Model Default (Plan §D)
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void FdmLayerModel_Is_Default_For_FdmPresets_And_Governs_MinSafetyFactor_And_Writes_PrintSheet()
        {
            // 3a. FDM presets automatically activate OrthotropicFdm unless explicitly overridden
            foreach (string preset in new[] { "PLA_FDM_XY", "PLA_FDM_Z", "CPE_FDM_XY", "CPE_FDM_Z" })
            {
                ResolvedFemMaterial resolved = new FemMaterialOptions { Preset = preset }.ResolveEffective();
                Assert.Equal(FemMaterialModel.OrthotropicFdm, resolved.Model);
                Assert.True(resolved.YoungsModulusZMPa.HasValue);
                Assert.True(resolved.YieldStrengthZMPa.HasValue);
            }

            // Explicit IsotropicLinear override is respected
            ResolvedFemMaterial plaIsoOverride = new FemMaterialOptions
            {
                Preset = "PLA_FDM_XY",
                Model = FemMaterialModel.IsotropicLinear
            }.ResolveEffective();
            Assert.Equal(FemMaterialModel.IsotropicLinear, plaIsoOverride.Model);

            // Non-FDM materials remain IsotropicLinear by default
            foreach (string preset in new[] { "AlSi10Mg_LPBF_StressRelieved", "Steel_316L_LPBF", "Ti6Al4V_LPBF", "PA12_SLS" })
            {
                ResolvedFemMaterial resolved = new FemMaterialOptions { Preset = preset }.ResolveEffective();
                Assert.Equal(FemMaterialModel.IsotropicLinear, resolved.Model);
            }

            // 3b. Deck generator automatically emits *ORIENTATION + ENGINEERING CONSTANTS for default PLA_FDM_XY
            var meta = new FemMeshMeta
            {
                ElementOrder = 2,
                NodeCount = 10,
                ElementCount = 1,
                TotalVolumeMm3 = 100.0,
                MinWallThicknessMm = 2.4
            };
            var plaOpts = new FemOptions { Material = new FemMaterialOptions { Preset = "PLA_FDM_XY" } };
            string deckDir = Sub("deck_pla_auto");
            string deckText = File.ReadAllText(CalculixDeckGenerator.Generate(deckDir, "mesh.inp", plaOpts, meta));
            Assert.Contains("*ORIENTATION, NAME=ORI_BUILD", deckText);
            Assert.Contains("*ELASTIC, TYPE=ENGINEERING CONSTANTS", deckText);

            // 3c. MinInterlayerSafetyFactor counts toward MinSafetyFactor when OrthotropicFdm is active
            // Construct a minimal synthetic .frd with Sxx=0, Syy=0, Szz=20 MPa (von Mises = 20 MPa, build-dir tension = 20 MPa).
            // For PLA_FDM_XY: YieldStrengthMPa = 52.5 -> vmSF = 52.5 / 20 = 2.625
            //                 YieldStrengthZMPa = 33.1 -> interlayerSF = 33.1 / 20 = 1.655 -> must govern MinSafetyFactor!
            string frdDir = Sub("frd_pla_sf");
            string frdPath = Path.Combine(frdDir, "job.frd");
            string datPath = Path.Combine(frdDir, "job.dat");
            WriteSyntheticUniaxialZFrd(frdPath, stressZMPa: 20.0);
            File.WriteAllText(datPath, "");

            var synthNodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, 0, 0),
                [2] = new(2, 10, 0, 0),
                [3] = new(3, 0, 10, 0),
                [4] = new(4, 0, 0, 10)
            };
            FemParseResult parsedOrtho = CalculixResultParser.Parse(frdPath, datPath, synthNodes, plaOpts, meta);
            Assert.NotNull(parsedOrtho.MinInterlayerSafetyFactor);
            Assert.Equal(33.1 / 20.0, parsedOrtho.MinInterlayerSafetyFactor!.Value, 4);
            Assert.Equal(parsedOrtho.MinInterlayerSafetyFactor!.Value, parsedOrtho.MinSafetyFactor, 4);

            // Explicit IsotropicLinear override -> von Mises SF only
            var plaIsoOpts = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "PLA_FDM_XY", Model = FemMaterialModel.IsotropicLinear }
            };
            FemParseResult parsedIso = CalculixResultParser.Parse(frdPath, datPath, synthNodes, plaIsoOpts, meta);
            Assert.Equal(52.5 / 20.0, parsedIso.MinSafetyFactor, 4);

            // 3d. CalculixSolver.BuildPrintSheet produces complete PrintSheet & writes print_sheet.json
            var dummyRecord = new ModelRecord { Iteration = 1, Variant = 1 };
            var caseResult = new FemCaseResult(
                frdDir,
                meta,
                new Dictionary<int, FemNode>(),
                new List<FemTetElement>(),
                parsedOrtho,
                plaOpts.Material.ResolveEffective(),
                null);
            PrintSheet sheet = CalculixSolver.BuildPrintSheet(caseResult, dummyRecord);
            string sheetPath = Path.Combine(frdDir, PrintSheet.FileName);
            sheet.Write(sheetPath);

            PrintSheet reloaded = PrintSheet.Read(sheetPath);
            Assert.Equal("CalculiX", reloaded.Source);
            Assert.Equal("PLA_FDM_XY", reloaded.Material);
            Assert.Equal(100.0, reloaded.InfillPercent);
            Assert.Equal("+Z", reloaded.BuildDirectionLabel);
            Assert.True(reloaded.LayerModelActive);
            Assert.Equal("FDM", reloaded.Process);
            Assert.Equal(45.0, reloaded.OverhangRuleDeg);
            Assert.Equal(5.0, reloaded.BridgeLengthMm);
            Assert.Equal(2.4, reloaded.MinMemberThicknessMm!.Value, 4);
            Assert.Contains("PLA_FDM_XY", reloaded.AssumptionsSummary);
            Assert.Contains("100 % infill", reloaded.AssumptionsSummary);
            Assert.Contains("With other print settings the strength verification no longer applies.", reloaded.AssumptionsSummary);
            Assert.False(string.IsNullOrWhiteSpace(reloaded.SplitPartNote));
        }

        // ----------------------------------------------------------------------------------------------------------
        // 4. Reviewer Requirements: High-Contrast 0/1 Orthotropic, Floating Island, Oblique BuildDirection [1,1,1]
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void HighContrast_Random01_With_StrongOrthotropy_Converges_Stably_In_BoundedIterations()
        {
            // Random 0/1 density field with E_min = 1e-6 E_0 and E_z / E_xy ≈ 0.3
            const int nx = 16, ny = 8, nz = 8;
            const double h = 1.0;
            bool[] active = new bool[nx * ny * nz];
            Array.Fill(active, true);
            VoxelGrid grid = VoxelGrid.FromMasks(nx, ny, nz, new[] { 0.0, 0.0, 0.0 }, h, null, active);

            // Strong orthotropy: E_xy = 3000 MPa, E_z = 900 MPa (E_z / E_xy = 0.3), G_xz = 400 MPa
            var orthoMat = new FemMaterialOptions
            {
                Name = "StrongOrthoFdm",
                Model = FemMaterialModel.OrthotropicFdm,
                YoungsModulusMPa = 3000.0,
                PoissonsRatio = 0.30,
                DensityKgM3 = 1240.0,
                YieldStrengthMPa = 45.0,
                YoungsModulusZMPa = 900.0,
                ShearModulusXZMPa = 400.0,
                PoissonsRatioXZ = 0.30,
                YieldStrengthZMPa = 20.0
            }.ResolveEffective();

            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3(0, 4, 4), SizeMm: new Vector3(0.01f, 8, 8)),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Box, Origin: new Vector3(16, 4, 4), SizeMm: new Vector3(0.01f, 8, 8))
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -100.0 } }
                }
            };

            VoxelLoadCase loadCase = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, orthoMat.DensityTonnePerMm3);
            IncompatibleVoxelElement elem = IncompatibleVoxelElement.ForMaterial(h, orthoMat);

            // Random 0/1 field with E_min = 1e-6 E_0 (keep end faces solid so load and support remain attached)
            var rng = new Random(42);
            var relStiff = new double[grid.ActiveElementCount];
            for (int a = 0; a < grid.ActiveElementCount; a++)
            {
                int dense = grid.ActiveElements[a];
                int i = dense % nx;
                bool isSolid = i == 0 || i == nx - 1 || rng.NextDouble() < 0.55;
                relStiff[a] = isSolid ? 1.0 : 1e-6;
            }

            var opts = new MultigridSolverOptions { Tolerance = 1e-6, MaxCgIterations = 250, MaxDegreeOfParallelism = 2 };
            var solver = new MatrixFreeMultigridSolver(grid, elem, loadCase.FixedDofs, relStiff, opts);
            VoxelSolveResult res = solver.Solve(loadCase.SurfaceLoad);

            _output.WriteLine(FormattableString.Invariant(
                $"[HighContrast 0/1 Ortho] it={res.Iterations}, relRes={res.RelativeResidual:E2}, eqErr={res.EquilibriumError:E2}, droppedPivots={res.DroppedPivots}, maxDisp={res.MaxDisplacementMm:G5} mm"));

            Assert.True(res.Iterations <= 200, $"Expected bounded iterations <= 200, got {res.Iterations}.");
            Assert.True(res.RelativeResidual <= 1.5e-6);
            Assert.True(res.EquilibriumError <= 1e-3);
            Assert.True(double.IsFinite(res.ComplianceNmm) && res.ComplianceNmm > 0.0);
        }

        [Fact]
        public void FloatingIsland_Throws_Specific_Diagnostic_And_Logs_DroppedPivots()
        {
            // Two disconnected blocks in one grid:
            //   Block A: x in [0, 3], y in [0, 3], z in [0, 3] (fixed at x = 0)
            //   Block B: x in [6, 9], y in [0, 3], z in [0, 3] (freely floating island, loaded at x = 9)
            const int nx = 9, ny = 3, nz = 3;
            const double h = 1.0;
            var active = new bool[nx * ny * nz];
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < 3; i++) active[i + nx * (j + ny * k)] = true;
                for (int i = 6; i < 9; i++) active[i + nx * (j + ny * k)] = true;
            }

            VoxelGrid grid = VoxelGrid.FromMasks(nx, ny, nz, new[] { 0.0, 0.0, 0.0 }, h, null, active);
            ResolvedFemMaterial mat = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" }.ResolveEffective();
            IncompatibleVoxelElement elem = IncompatibleVoxelElement.ForMaterial(h, mat);

            var zones = new List<BoundaryZoneSpec>
            {
                new("mount", BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3(0, 1.5f, 1.5f), SizeMm: new Vector3(0.01f, 3, 3)),
                new("island_load", BoundaryZoneRole.Load, BoundaryZoneShape.Box, Origin: new Vector3(9, 1.5f, 1.5f), SizeMm: new Vector3(0.01f, 3, 3))
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "mount", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "island_load", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -50.0 } }
                }
            };
            VoxelLoadCase loadCase = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);

            var logs = new List<string>();
            var solver = new MatrixFreeMultigridSolver(
                grid,
                elem,
                loadCase.FixedDofs,
                options: new MultigridSolverOptions
                {
                    MaxDegreeOfParallelism = 2,
                    Log = msg => logs.Add(msg)
                });

            _output.WriteLine($"Floating island coarse dropped pivots: {solver.DroppedPivots}");
            Assert.True(solver.DroppedPivots > 0, $"Expected > 0 singular rigid-body pivots dropped for floating island, got {solver.DroppedPivots}.");
            Assert.Contains(logs, l => l.Contains("coarse pivots dropped", StringComparison.OrdinalIgnoreCase));

            var ex = Assert.Throws<VoxelSolverException>(() => solver.Solve(loadCase.SurfaceLoad));
            _output.WriteLine($"Floating island exception: {ex.Message}");
            Assert.Contains("floating", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("island", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("did not converge", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(solver.DroppedPivots, ex.DroppedPivots);
        }

        [Fact]
        public void ObliqueBuildDirection_111_Verifies_Voxelization_And_Orthotropy_In_RotatedBuildFrame()
        {
            // Create a bar aligned with build direction b = normalize([1, 1, 1]):
            //   In build frame: [0, 4] x [0, 4] x [0, 12] mm (12 mm along build Z, 4x4 mm cross-section in build XY).
            // Transform the STL into world frame via R^T, voxelize with BuildDirection = [1, 1, 1],
            // then compare axial compliance along build Z (governed by E_z) against an isotropic control of E = E_xy.
            double[] buildDir = { 1.0, 1.0, 1.0 };
            double[,] rot = BuildFrame.ComputeRotation(buildDir);

            List<StlTriangle> buildBoxTris = BuildBoxTriangles(0f, 4f, 0f, 4f, 0f, 12f);
            var worldTris = new List<StlTriangle>(buildBoxTris.Count);
            Vector3 ToWorldVec(Vector3 b)
            {
                Span<double> w = stackalloc double[3];
                BuildFrame.ToWorld(rot, b.X, b.Y, b.Z, w);
                return new Vector3((float)w[0], (float)w[1], (float)w[2]);
            }
            foreach (StlTriangle t in buildBoxTris)
                worldTris.Add(new StlTriangle(ToWorldVec(t.A), ToWorldVec(t.B), ToWorldVec(t.C)));

            const double h = 1.0;
            VoxelGrid grid = VoxelGrid.FromStl(worldTris, h, buildDir);

            // Exact volume in rotated build frame: 4 * 4 * 12 = 192 voxels
            double expectedVolumeMm3 = 4.0 * 4.0 * 12.0;
            double voxelVolumeMm3 = grid.ActiveElementCount * h * h * h;
            _output.WriteLine($"[Oblique 1,1,1] grid={grid.Nx}x{grid.Ny}x{grid.Nz}, active={grid.ActiveElementCount} (expected 192)");
            Assert.Equal(192, grid.ActiveElementCount);
            Assert.InRange(Math.Abs(voxelVolumeMm3 - expectedVolumeMm3) / expectedVolumeMm3, 0.0, 0.02);

            // Fix bottom face (build z = 0) and apply axial tension along world build direction b = [1, 1, 1]/sqrt(3)
            // on the top face (build z = 12).
            Vector3 bUnit = Vector3.Normalize(new Vector3(1f, 1f, 1f));
            Vector3 botCenter = ToWorldVec(new Vector3(2f, 2f, 0f));
            Vector3 topCenter = ToWorldVec(new Vector3(2f, 2f, 12f));
            const double forceMag = 160.0; // 10 MPa across 16 mm^2 cross-section
            var zones = new List<BoundaryZoneSpec>
            {
                new("bot", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: botCenter, Axis: bUnit, LengthMm: 0.25f),
                new("top", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: topCenter, Axis: bUnit, LengthMm: 0.25f)
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "bot", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "top", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { forceMag * bUnit.X, forceMag * bUnit.Y, forceMag * bUnit.Z } }
                }
            };

            // Orthotropic material: E_xy = 4000 MPa, E_z = 1600 MPa (2.5x softer along build direction [1, 1, 1])
            // Using nu_xy = nu_xz = 0 so uniaxial extension is exact: u_z = F * L / (E_z * A)
            var orthoMat = new FemMaterialOptions
            {
                Name = "OrthoObliqueTest",
                Model = FemMaterialModel.OrthotropicFdm,
                YoungsModulusMPa = 4000.0,
                PoissonsRatio = 0.0,
                DensityKgM3 = 1240.0,
                YieldStrengthMPa = 50.0,
                YoungsModulusZMPa = 1600.0,
                ShearModulusXZMPa = 800.0,
                PoissonsRatioXZ = 0.0,
                BuildDirection = buildDir,
                YieldStrengthZMPa = 25.0
            }.ResolveEffective();

            var isoMat = new FemMaterialOptions
            {
                Name = "IsoObliqueTest",
                Model = FemMaterialModel.IsotropicLinear,
                YoungsModulusMPa = 4000.0,
                PoissonsRatio = 0.0,
                DensityKgM3 = 1240.0,
                YieldStrengthMPa = 50.0
            }.ResolveEffective();

            VoxelLoadCase vlc = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, orthoMat.DensityTonnePerMm3);

            VoxelSolveResult resOrtho = new MatrixFreeMultigridSolver(
                grid, IncompatibleVoxelElement.ForMaterial(h, orthoMat), vlc.FixedDofs,
                options: new MultigridSolverOptions { Tolerance = 1e-8, MaxDegreeOfParallelism = 2 }).Solve(vlc.SurfaceLoad);
            VoxelSolveResult resIso = new MatrixFreeMultigridSolver(
                grid, IncompatibleVoxelElement.ForMaterial(h, isoMat), vlc.FixedDofs,
                options: new MultigridSolverOptions { Tolerance = 1e-8, MaxDegreeOfParallelism = 2 }).Solve(vlc.SurfaceLoad);

            double expectedDispOrtho = forceMag * 12.0 / (1600.0 * 16.0);
            double expectedDispIso = forceMag * 12.0 / (4000.0 * 16.0);
            double ratio = resOrtho.ComplianceNmm / resIso.ComplianceNmm;

            _output.WriteLine(FormattableString.Invariant(
                $"[Oblique 1,1,1 Ortho] ortho u={resOrtho.ComplianceNmm / forceMag:G6} mm (analytic {expectedDispOrtho:G6}), iso u={resIso.ComplianceNmm / forceMag:G6} mm (analytic {expectedDispIso:G6}), ratio={ratio:F4} (expected 2.5000)"));

            Assert.InRange(ratio, 2.48, 2.52);
            Assert.InRange(Math.Abs(resOrtho.ComplianceNmm / forceMag - expectedDispOrtho) / expectedDispOrtho, 0.0, 0.01);
        }

        // ----------------------------------------------------------------------------------------------------------
        // Helpers
        // ----------------------------------------------------------------------------------------------------------

        private static void WriteSyntheticUniaxialZFrd(string frdPath, double stressZMPa)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(frdPath)!);
            var sb = new StringBuilder();
            sb.AppendLine("    1C");
            sb.AppendLine("    2C                  4                                     1");
            // 4 corner nodes of a simple unit tetrahedron
            sb.AppendLine(FormattableString.Invariant($" -1         1{0.0,12:E5}{0.0,12:E5}{0.0,12:E5}"));
            sb.AppendLine(FormattableString.Invariant($" -1         2{10.0,12:E5}{0.0,12:E5}{0.0,12:E5}"));
            sb.AppendLine(FormattableString.Invariant($" -1         3{0.0,12:E5}{10.0,12:E5}{0.0,12:E5}"));
            sb.AppendLine(FormattableString.Invariant($" -1         4{0.0,12:E5}{0.0,12:E5}{10.0,12:E5}"));
            sb.AppendLine(" -3");
            sb.AppendLine("    3C                  1                                     1");
            sb.AppendLine(" -1         1    3    0    0");
            sb.AppendLine(" -2         1         2         3         4");
            sb.AppendLine(" -3");
            // Displacement block
            sb.AppendLine("  100CL  101 1.00000E+00                     4                     0    1           1");
            sb.AppendLine(" -4  DISP        4    1");
            sb.AppendLine(" -5  D1          1    2    1    0");
            sb.AppendLine(" -5  D2          1    2    2    0");
            sb.AppendLine(" -5  D3          1    2    3    0");
            sb.AppendLine(" -5  ALL         1    2    0    0    1ALL");
            for (int id = 1; id <= 4; id++)
            {
                double uz = id == 4 ? 0.05 : 0.0;
                sb.AppendLine(FormattableString.Invariant($" -1{id,10}{0.0,12:E5}{0.0,12:E5}{uz,12:E5}"));
            }
            sb.AppendLine(" -3");
            // Stress block (Sxx, Syy, Szz, Sxy, Syz, Szx)
            sb.AppendLine("  100CL  101 1.00000E+00                     4                     0    1           1");
            sb.AppendLine(" -4  STRESS      6    1");
            sb.AppendLine(" -5  SXX         1    4    1    1");
            sb.AppendLine(" -5  SYY         1    4    2    2");
            sb.AppendLine(" -5  SZZ         1    4    3    3");
            sb.AppendLine(" -5  SXY         1    4    1    2");
            sb.AppendLine(" -5  SYZ         1    4    2    3");
            sb.AppendLine(" -5  SZX         1    4    3    1");
            for (int id = 1; id <= 4; id++)
            {
                sb.AppendLine(FormattableString.Invariant(
                    $" -1{id,10}{0.0,12:E5}{0.0,12:E5}{stressZMPa,12:E5}{0.0,12:E5}{0.0,12:E5}{0.0,12:E5}"));
            }
            sb.AppendLine(" -3");
            sb.AppendLine(" 9999");
            File.WriteAllText(frdPath, sb.ToString(), Encoding.ASCII);
        }

        private static List<StlTriangle> BuildBoxTriangles(float x0, float x1, float y0, float y1, float z0, float z1)
        {
            var p000 = new Vector3(x0, y0, z0);
            var p100 = new Vector3(x1, y0, z0);
            var p110 = new Vector3(x1, y1, z0);
            var p010 = new Vector3(x0, y1, z0);
            var p001 = new Vector3(x0, y0, z1);
            var p101 = new Vector3(x1, y0, z1);
            var p111 = new Vector3(x1, y1, z1);
            var p011 = new Vector3(x0, y1, z1);

            return new List<StlTriangle>
            {
                new(p000, p010, p110), new(p000, p110, p100),
                new(p001, p101, p111), new(p001, p111, p011),
                new(p000, p100, p101), new(p000, p101, p001),
                new(p010, p011, p111), new(p010, p111, p110),
                new(p000, p001, p011), new(p000, p011, p010),
                new(p100, p110, p111), new(p100, p111, p101)
            };
        }
    }
}
