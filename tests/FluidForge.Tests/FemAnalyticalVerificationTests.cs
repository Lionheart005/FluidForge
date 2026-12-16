using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Live CalculiX + Gmsh analytical verification benchmarks (run in WSL Ubuntu-24.04 / Linux where
    /// <c>gmsh</c> and <c>ccx</c> are installed).
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class FemAnalyticalVerificationTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemAnalyticalVerificationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_analytical_" + Guid.NewGuid().ToString("N"));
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
        [InlineData("Fem:StaticLinear:VerificationFine", 0.02)]
        [InlineData("Fem:StaticLinear:Standard", 0.03)]
        public void CantileverBeam_Matches_Timoshenko_Deflection_And_BendingStress(string presetName, double maxRelError)
        {
            // 3D Cantilever Beam: L = 100 mm, b = 10 mm, h = 10 mm, AlSi10Mg, Fz = -100 N at X = 100 mm
            const double L = 100.0;
            const double b = 10.0;
            const double h = 10.0;
            const double F = 100.0;
            const double clampExclMm = 10.0; // 1 beam depth from fixed end (Saint-Venant decay zone)

            string workDir = Path.Combine(_tempRoot, "beam_" + presetName.Replace(':', '_'));
            Directory.CreateDirectory(workDir);
            string stlPath = Path.Combine(workDir, "beam.stl");
            StlWriter.WriteBinary(stlPath, BuildBoxStl(0f, (float)L, -(float)(b / 2), (float)(b / 2), -(float)(h / 2), (float)(h / 2)));

            PresetDefinition preset = SimulationPresets.Resolve(presetName)!;
            FemOptions options = JsonConfigLoader.LoadWithPresetCore(
                new FemOptions(),
                preset.Name,
                preset.GetSolverOverrides("solvers/fem.json"),
                printOrigins: false).Value;

            options.Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" };
            options.ClampExclusionRadiusMm = clampExclMm;
            options.GravityMmS2 = null;
            options.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -F } }
            };

            var geo = new GeometryResult
            {
                StlPath = stlPath,
                MeshUnit = "mm",
                BoundaryZones =
                {
                    new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                        Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.05f),
                    new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane,
                        Origin: new Vector3((float)L, 0f, 0f), Axis: Vector3.UnitX, LengthMm: 0.05f)
                }
            };

            var simConfig = SimulationConfig.CreateDefault();
            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);

            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, simConfig, 1.0f, workDir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, simConfig, workDir);

            // Analytical Timoshenko beam theory
            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double E = mat.YoungsModulusMPa;
            double nu = mat.PoissonsRatio;
            double G = E / (2.0 * (1.0 + nu));
            double I = b * h * h * h / 12.0;
            double A = b * h;
            double kappa = 10.0 * (1.0 + nu) / (12.0 + 11.0 * nu); // Cowper (1966) rectangular section
            double expectedDispMm = (F * L * L * L) / (3.0 * E * I) + (F * L) / (kappa * G * A);

            // Bending stress at the boundary of the clamp-exclusion zone (x = clampExclMm)
            double expectedStressMPa = F * (L - clampExclMm) * (h / 2.0) / I;

            double actualDispMm = record.PassiveParameters["Fem_MaxDisplacementMm"];
            double actualStressMPa = record.PassiveParameters["Fem_MaxVonMisesMPa"];

            double dispRelErr = Math.Abs(actualDispMm - expectedDispMm) / expectedDispMm;
            double stressRelErr = Math.Abs(actualStressMPa - expectedStressMPa) / expectedStressMPa;

            _output.WriteLine($"[CantileverBeam | {presetName}] Nodes={mesher.LastMeshMetrics["Fem_Nodes"]}, Elems={mesher.LastMeshMetrics["Fem_Elements"]}, MinJac={mesher.LastMeshMetrics["Fem_MinJacobian"]:F4}");
            _output.WriteLine($"  Displacement: FEM={actualDispMm:F5} mm vs Analytical={expectedDispMm:F5} mm (err={dispRelErr * 100.0:F2}%)");
            _output.WriteLine($"  MaxVonMises (excl {clampExclMm}mm): FEM={actualStressMPa:F3} MPa vs Analytical={expectedStressMPa:F3} MPa (err={stressRelErr * 100.0:F2}%)");

            Assert.True(dispRelErr < maxRelError,
                $"CantileverBeam ({presetName}) displacement error {dispRelErr * 100.0:F2}% exceeded {maxRelError * 100.0:F1}% (FEM={actualDispMm:F5} vs Analytical={expectedDispMm:F5}).");
            Assert.True(stressRelErr < maxRelError,
                $"CantileverBeam ({presetName}) bending stress error {stressRelErr * 100.0:F2}% exceeded {maxRelError * 100.0:F1}% (FEM={actualStressMPa:F3} vs Analytical={expectedStressMPa:F3}).");
        }

        [Theory]
        [InlineData("Fem:StaticLinear:VerificationFine", 0.02)]
        [InlineData("Fem:StaticLinear:Standard", 0.03)]
        public void PressurizedCylinder_Matches_Lame_ThickWall_VonMises_Stress(string presetName, double maxRelError)
        {
            // Thick-walled pressurized cylinder (quarter symmetry: x>=0, y>=0, z in [0, H])
            // r_i = 20 mm, r_o = 35 mm, H = 40 mm, p_i = 10 MPa
            const double ri = 20.0;
            const double ro = 35.0;
            const double H = 40.0;
            const double pi = 10.0;

            string workDir = Path.Combine(_tempRoot, "cyl_" + presetName.Replace(':', '_'));
            Directory.CreateDirectory(workDir);
            string stlPath = Path.Combine(workDir, "quarter_cylinder.stl");
            StlWriter.WriteBinary(stlPath, BuildQuarterCylinderStl((float)ri, (float)ro, (float)H, angularSegments: 36));

            PresetDefinition preset = SimulationPresets.Resolve(presetName)!;
            FemOptions options = JsonConfigLoader.LoadWithPresetCore(
                new FemOptions(),
                preset.Name,
                preset.GetSolverOverrides("solvers/fem.json"),
                printOrigins: false).Value;

            options.Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" };
            options.GravityMmS2 = null;
            options.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0.0, 0.0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1.0, 0.0 } },
                new() { Zone = "sym_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 0.0, 1.0 } },
                new() { Zone = "inner_wall", Type = FemBoundaryConditionType.Pressure, PressureMPa = pi }
            };

            var geo = new GeometryResult
            {
                StlPath = stlPath,
                MeshUnit = "mm",
                BoundaryZones =
                {
                    new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                        Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.05f),
                    new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                        Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 0.05f),
                    new("sym_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane,
                        Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.05f),
                    new("inner_wall", BoundaryZoneRole.Load, BoundaryZoneShape.Cylinder,
                        Origin: Vector3.Zero, Axis: Vector3.UnitZ,
                        InnerRadiusMm: (float)(ri - 0.3), RadiusMm: (float)(ri + 0.3), LengthMm: (float)H)
                }
            };

            var simConfig = SimulationConfig.CreateDefault();
            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);

            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, simConfig, 1.0f, workDir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, simConfig, workDir);

            // Analytical Lamé solution at inner radius r = r_i (open-ended plane stress: sigma_z = 0)
            double sigmaTheta = pi * (ro * ro + ri * ri) / (ro * ro - ri * ri);
            double sigmaRadial = -pi;
            double expectedVmMPa = Math.Sqrt(sigmaTheta * sigmaTheta - sigmaTheta * sigmaRadial + sigmaRadial * sigmaRadial);

            double actualVmMPa = record.PassiveParameters["Fem_MaxVonMisesMPa"];
            double vmRelErr = Math.Abs(actualVmMPa - expectedVmMPa) / expectedVmMPa;

            _output.WriteLine($"[PressurizedCylinder | {presetName}] Nodes={mesher.LastMeshMetrics["Fem_Nodes"]}, Elems={mesher.LastMeshMetrics["Fem_Elements"]}, MinJac={mesher.LastMeshMetrics["Fem_MinJacobian"]:F4}");
            _output.WriteLine($"  Inner-wall VonMises: FEM={actualVmMPa:F3} MPa vs Lame={expectedVmMPa:F3} MPa (err={vmRelErr * 100.0:F2}%)");

            Assert.True(vmRelErr < maxRelError,
                $"PressurizedCylinder ({presetName}) Lamé von Mises error {vmRelErr * 100.0:F2}% exceeded {maxRelError * 100.0:F1}% (FEM={actualVmMPa:F3} vs Lamé={expectedVmMPa:F3}).");
        }

        private static List<StlTriangle> BuildBoxStl(float x0, float x1, float y0, float y1, float z0, float z1)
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
                // -Z
                new(p000, p010, p110), new(p000, p110, p100),
                // +Z
                new(p001, p101, p111), new(p001, p111, p011),
                // -Y
                new(p000, p100, p101), new(p000, p101, p001),
                // +Y
                new(p010, p011, p111), new(p010, p111, p110),
                // -X
                new(p000, p001, p011), new(p000, p011, p010),
                // +X
                new(p100, p110, p111), new(p100, p111, p101)
            };
        }

        private static List<StlTriangle> BuildQuarterCylinderStl(float ri, float ro, float height, int angularSegments)
        {
            var tris = new List<StlTriangle>();
            float dTheta = (MathF.PI * 0.5f) / angularSegments;

            Vector3 Pt(float r, int idx, float z)
            {
                if (idx == 0) return new(r, 0f, z);
                if (idx == angularSegments) return new(0f, r, z);
                float theta = idx * dTheta;
                return new(r * MathF.Cos(theta), r * MathF.Sin(theta), z);
            }

            for (int i = 0; i < angularSegments; i++)
            {
                Vector3 i0b = Pt(ri, i, 0f);
                Vector3 i1b = Pt(ri, i + 1, 0f);
                Vector3 i0t = Pt(ri, i, height);
                Vector3 i1t = Pt(ri, i + 1, height);

                Vector3 o0b = Pt(ro, i, 0f);
                Vector3 o1b = Pt(ro, i + 1, 0f);
                Vector3 o0t = Pt(ro, i, height);
                Vector3 o1t = Pt(ro, i + 1, height);

                // Bottom cap (z = 0, outward normal -Z)
                tris.Add(new StlTriangle(i0b, i1b, o1b));
                tris.Add(new StlTriangle(i0b, o1b, o0b));

                // Top cap (z = H, outward normal +Z)
                tris.Add(new StlTriangle(i0t, o1t, i1t));
                tris.Add(new StlTriangle(i0t, o0t, o1t));

                // Outer wall (r = ro, outward normal +r)
                tris.Add(new StlTriangle(o0b, o1b, o1t));
                tris.Add(new StlTriangle(o0b, o1t, o0t));

                // Inner wall (r = ri, outward normal -r)
                tris.Add(new StlTriangle(i0b, i1t, i1b));
                tris.Add(new StlTriangle(i0b, i0t, i1t));
            }

            // Symmetry plane y = 0 (theta = 0, outward normal -Y)
            Vector3 y0_ib = new(ri, 0f, 0f);
            Vector3 y0_ob = new(ro, 0f, 0f);
            Vector3 y0_it = new(ri, 0f, height);
            Vector3 y0_ot = new(ro, 0f, height);
            tris.Add(new StlTriangle(y0_ib, y0_ob, y0_ot));
            tris.Add(new StlTriangle(y0_ib, y0_ot, y0_it));

            // Symmetry plane x = 0 (theta = pi/2, outward normal -X)
            Vector3 x0_ib = new(0f, ri, 0f);
            Vector3 x0_ob = new(0f, ro, 0f);
            Vector3 x0_it = new(0f, ri, height);
            Vector3 x0_ot = new(0f, ro, height);
            tris.Add(new StlTriangle(x0_ib, x0_ot, x0_ob));
            tris.Add(new StlTriangle(x0_ib, x0_it, x0_ot));

            return tris;
        }
    }
}
