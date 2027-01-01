using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Topology;
using FluidForge.Solvers.Fem.Verification;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.2a: verification of the native grower's mechanics — Q8+9 incompatible voxel element, orthotropic print
    /// layers, matrix-free geometric multigrid + flexible CG, equilibrium gate, determinism and thin-frame performance.
    /// The CalculiX comparison runs in category <c>FemIntegration</c> (needs gmsh + ccx), the 0.6 mm thin frame in
    /// <c>Performance</c>.
    /// </summary>
    [Collection("NativeGrower")]
    public sealed class NativeGrowerSolverTests
    {
        private const string Metal = "AlSi10Mg_LPBF_StressRelieved";
        private readonly ITestOutputHelper _output;

        public NativeGrowerSolverTests(ITestOutputHelper output) => _output = output;

        // ----------------------------------------------------------------------------------------------------------
        // Element
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Element_Matrix_Is_Symmetric_With_Six_Rigid_Body_Modes()
        {
            ResolvedFemMaterial mat = Material(Metal);
            var el = IncompatibleVoxelElement.ForMaterial(1.5, mat);
            double[] k = el.K0;
            double maxAbs = k.Max(Math.Abs);
            for (int i = 0; i < 24; i++)
                for (int j = 0; j < 24; j++)
                    Assert.Equal(k[24 * i + j], k[24 * j + i]);

            // 3 translations + 3 infinitesimal rotations about the element centre produce no forces
            for (int mode = 0; mode < 6; mode++)
            {
                var u = new double[24];
                for (int n = 0; n < 8; n++)
                {
                    double x = (n & 1) - 0.5, y = ((n >> 1) & 1) - 0.5, z = ((n >> 2) & 1) - 0.5;
                    double[] v = mode switch
                    {
                        0 => new[] { 1.0, 0, 0 },
                        1 => new[] { 0, 1.0, 0 },
                        2 => new[] { 0, 0, 1.0 },
                        3 => new[] { 0, -z, y },
                        4 => new[] { z, 0, -x },
                        _ => new[] { -y, x, 0 }
                    };
                    for (int d = 0; d < 3; d++) u[3 * n + d] = v[d];
                }
                for (int i = 0; i < 24; i++)
                {
                    double f = 0;
                    for (int j = 0; j < 24; j++) f += k[24 * i + j] * u[j];
                    Assert.True(Math.Abs(f) < 1e-12 * maxAbs * 24, $"mode {mode}: residual force {f:G3}");
                }
            }
            Assert.Equal(mat.YoungsModulusMPa, el.ReferenceModulusMPa, 6);
        }

        [Fact]
        public void Orthotropic_Elasticity_Rejects_Non_Positive_Definite_Layer_Data()
        {
            Assert.Throws<InvalidOperationException>(() => ElasticityMatrix.TransverselyIsotropic(3000, 3000, 0.45, 0.9, 1000));
            Assert.Throws<ArgumentOutOfRangeException>(() => ElasticityMatrix.TransverselyIsotropic(3000, -1, 0.3, 0.3, 1000));

            double[,] c = ElasticityMatrix.FromMaterial(Material("PLA_FDM_XY", orthotropic: true));
            Assert.True(c[0, 0] > c[2, 2], "in-plane stiffness must exceed the build-direction stiffness for PLA_FDM_XY");
            Assert.Equal(1000.0, c[3, 3], 9);
            Assert.Equal(1000.0, c[4, 4], 9);
            Assert.Equal(3250.0 / (2 * 1.36), c[5, 5], 9);

            var incomplete = new FemMaterialOptions { Preset = "PA12_SLS" }.ResolveEffective();
            Assert.Throws<InvalidOperationException>(() => ElasticityMatrix.FromMaterial(incomplete, orthotropic: true));
        }

        [Fact]
        public void Simp_Law_Has_Emin_And_Self_Weight_Linearization()
        {
            var law = SimpMaterialLaw.Create(3.0, selfWeight: false);
            Assert.Equal(1e-6, law.RelativeStiffness(0.0), 15);
            Assert.Equal(1.0, law.RelativeStiffness(1.0), 12);
            Assert.Equal(1e-6 + 0.125 * (1 - 1e-6), law.RelativeStiffness(0.5), 12);

            var sw = SimpMaterialLaw.Create(3.0, selfWeight: true);
            // linear below 0.1 with slope 0.1^(p-1), continuous at 0.1
            Assert.Equal(sw.RelativeStiffness(0.1 - 1e-12), sw.RelativeStiffness(0.1), 9);
            Assert.Equal(1e-6 + 0.05 * 0.01 * (1 - 1e-6), sw.RelativeStiffness(0.05), 12);
            Assert.Equal(0.01 * (1 - 1e-6), sw.RelativeStiffnessDerivative(0.05), 12);
            double fd = (law.RelativeStiffness(0.6 + 1e-6) - law.RelativeStiffness(0.6 - 1e-6)) / 2e-6;
            Assert.Equal(fd, law.RelativeStiffnessDerivative(0.6), 6);
        }

        // ----------------------------------------------------------------------------------------------------------
        // 1. Bending accuracy of walls 1–4 voxels thick
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Voxel_Bending_Walls_One_To_Four_Voxels_Match_Beam_Theory_Within_Two_Percent()
        {
            ResolvedFemMaterial mat = Material(Metal);
            var rows = new List<string>();
            for (int t = 1; t <= 4; t++)
            {
                double ratioQ9 = CantileverRatio(t, mat, incompatibleModes: true);
                double ratioQ8 = CantileverRatio(t, mat, incompatibleModes: false);
                rows.Add(Inv($"t = {t} voxel(s): deflection / Timoshenko  Q8+9 = {ratioQ9:F4}   plain Q8 = {ratioQ8:F4}"));
                Assert.True(Math.Abs(ratioQ9 - 1.0) <= 0.02, Inv($"Q8+9 wall of {t} voxel(s): ratio {ratioQ9:F4} outside 2 %"));
                // the plain element locks in bending; the incompatible element must be clearly better
                Assert.True(ratioQ8 < ratioQ9, $"Q8 should be stiffer than Q8+9 for t = {t}");
                if (t <= 2) Assert.True(ratioQ8 < 0.9, Inv($"plain Q8 at t = {t} unexpectedly accurate ({ratioQ8:F4})"));
            }
            foreach (string r in rows) _output.WriteLine(r);
        }

        /// <summary>Cantilever wall t voxels thick (z), 2 voxels wide (y), L = 20 t (x); tip shear force; mean tip deflection / Timoshenko.</summary>
        private static double CantileverRatio(int t, ResolvedFemMaterial mat, bool incompatibleModes)
        {
            const double h = 1.0;
            int nx = 20 * t, ny = 2, nz = t;
            double L = nx * h, b = ny * h, th = nz * h, F = 10.0;
            VoxelGrid grid = BoxGrid(nx, ny, nz, h, new[] { 0.0, -b / 2, -th / 2 });
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0, 0), Axis: Vector3.UnitX)
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -F } }
                }
            };
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);
            var el = IncompatibleVoxelElement.Create(h, ElasticityMatrix.FromMaterial(mat), incompatibleModes);
            var solver = new MatrixFreeMultigridSolver(grid, el, load.FixedDofs);
            // 1e-8 is far below the 2 % accuracy target; slender 1-voxel walls (cond ~1e9) cannot reach 1e-10 with a float32 preconditioner.
            VoxelSolveResult res = solver.Solve(load.AssembleLoad(grid), tolerance: 1e-8);

            double uz = MeanAtX(grid, res.Displacement, L, 2);
            double E = mat.YoungsModulusMPa, nu = mat.PoissonsRatio, G = E / (2 * (1 + nu));
            double I = b * th * th * th / 12, A = b * th, kappa = 10 * (1 + nu) / (12 + 11 * nu);
            double delta = F * L * L * L / (3 * E * I) + F * L / (kappa * G * A);
            return -uz / delta;
        }

        // ----------------------------------------------------------------------------------------------------------
        // 2. Orthotropic print layers
        // ----------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("X", 0.0, 0.0, 1.0)]  // bar in the layer plane: E_xy
        [InlineData("Z", 0.0, 0.0, 1.0)]  // bar along the build direction: E_z
        [InlineData("X", 1.0, 0.0, 0.0)]  // world X bar, build direction +X: E_z (rotated frame)
        [InlineData("Y", 0.0, 0.0, 1.0)]  // bar in the layer plane: E_xy
        public void Orthotropic_Uniaxial_Tension_Matches_Layer_Moduli(string axis, double bx, double by, double bz)
        {
            ResolvedFemMaterial mat = Material("PLA_FDM_XY", orthotropic: true);
            double[] buildDir = { bx, by, bz };
            int ax = "XYZ".IndexOf(axis, StringComparison.Ordinal);
            const double h = 1.0, L = 20, s = 4, F = 160.0;
            double[] size = { s, s, s };
            size[ax] = L;
            List<StlTriangle> stl = BenchmarkGeometry.Box(0, size[0], 0, size[1], 0, size[2]);
            VoxelGrid grid = VoxelGrid.FromStl(stl, h, buildDir);
            Assert.Equal((int)(L * s * s), grid.ActiveElementCount);

            var zones = new List<BoundaryZoneSpec>();
            var bcs = new List<FemBoundaryConditionSpec>();
            for (int d = 0; d < 3; d++)
            {
                Vector3 n = d == 0 ? Vector3.UnitX : d == 1 ? Vector3.UnitY : Vector3.UnitZ;
                zones.Add(new BoundaryZoneSpec($"sym{d}", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: n));
                bcs.Add(new FemBoundaryConditionSpec { Zone = $"sym{d}", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { (double)n.X, n.Y, n.Z } });
            }
            Vector3 axisVec = ax == 0 ? Vector3.UnitX : ax == 1 ? Vector3.UnitY : Vector3.UnitZ;
            zones.Add(new BoundaryZoneSpec("end", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: axisVec * (float)L, Axis: axisVec));
            var force = new double[3];
            force[ax] = F;
            bcs.Add(new FemBoundaryConditionSpec { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = force });

            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, new FemLoadCaseSpec { BoundaryConditions = bcs }, zones, mat.DensityTonnePerMm3);
            var el = IncompatibleVoxelElement.ForMaterial(h, mat);
            VoxelSolveResult res = new MatrixFreeMultigridSolver(grid, el, load.FixedDofs).Solve(load.AssembleLoad(grid), tolerance: 1e-10);

            // Build-frame axis of the bar: the layer model applies E_z when the bar runs along the build direction.
            var bAxis = new double[3];
            BuildFrame.ToBuild(grid.BuildRotation, axisVec.X, axisVec.Y, axisVec.Z, bAxis);
            bool alongBuild = Math.Abs(bAxis[2]) > 0.999;
            double eAxial = alongBuild ? mat.YoungsModulusZMPa!.Value : mat.YoungsModulusMPa;
            double sigma = F / (s * s);
            double expected = sigma / eAxial * L;
            double[] uw = WorldDisplacementMeanOnPlane(grid, res.Displacement, ax, L);
            double err = uw[ax] / expected - 1.0;
            _output.WriteLine(Inv($"axis {axis}, build [{bx},{by},{bz}]: u = {uw[ax]:G6} mm, analytical {expected:G6} mm (E = {eAxial}), error {err:P4}"));
            Assert.True(Math.Abs(err) < 0.01, Inv($"axial stretch error {err:P3}"));

            // Lateral contraction: ν_xy in the layer plane, ν_xz across layers (ε_lat = −ν σ / E_axial with ν_zx/E_z = ν_xz/E_xy).
            for (int d = 0; d < 3; d++)
            {
                if (d == ax) continue;
                Vector3 lat = d == 0 ? Vector3.UnitX : d == 1 ? Vector3.UnitY : Vector3.UnitZ;
                var bLat = new double[3];
                BuildFrame.ToBuild(grid.BuildRotation, lat.X, lat.Y, lat.Z, bLat);
                bool latAlongBuild = Math.Abs(bLat[2]) > 0.999;
                double strainLat = alongBuild || latAlongBuild
                    ? -mat.PoissonsRatioXZ!.Value * sigma / mat.YoungsModulusMPa
                    : -mat.PoissonsRatio * sigma / mat.YoungsModulusMPa;
                double uLat = WorldDisplacementMeanOnPlane(grid, res.Displacement, d, s)[d];
                double errLat = uLat / (strainLat * s) - 1.0;
                Assert.True(Math.Abs(errLat) < 0.01, Inv($"lateral contraction along {"XYZ"[d]}: error {errLat:P3}"));
            }
        }

        [Fact]
        public void Orthotropic_Bending_Across_And_Along_Layers_Matches_Analytical_Ratio()
        {
            ResolvedFemMaterial mat = Material("PLA_FDM_XY", orthotropic: true);
            const int t = 4;
            const double h = 1.0, L = 40, F = 20;
            // horizontal cantilever (world X, layers XY): bending stress in the layer plane (E_xy)
            double dHorizontal = OrthoCantilever(mat, new[] { 0.0, 0, 1 }, beamAxis: 0, loadAxis: 2, t, h, L, F);
            // vertical cantilever (world Z = build direction): bending stress across layers (E_z)
            double dVertical = OrthoCantilever(mat, new[] { 0.0, 0, 1 }, beamAxis: 2, loadAxis: 0, t, h, L, F);
            // world X cantilever printed with BuildDirection [1,0,0]: same mechanics as the vertical one
            double dRotated = OrthoCantilever(mat, new[] { 1.0, 0, 0 }, beamAxis: 0, loadAxis: 2, t, h, L, F);

            double A = t * t * h * h, I = Math.Pow(t * h, 4) / 12;
            double kappa = 10 * (1 + mat.PoissonsRatio) / (12 + 11 * mat.PoissonsRatio);
            double gxz = mat.ShearModulusXZMPa!.Value;
            double aH = F * L * L * L / (3 * mat.YoungsModulusMPa * I) + F * L / (kappa * gxz * A);
            double aV = F * L * L * L / (3 * mat.YoungsModulusZMPa!.Value * I) + F * L / (kappa * gxz * A);

            double ratio = dVertical / dHorizontal, aRatio = aV / aH;
            _output.WriteLine(Inv($"horizontal {dHorizontal:G6} mm (beam {aH:G6}, {dHorizontal / aH - 1:P2}); vertical {dVertical:G6} mm (beam {aV:G6}, {dVertical / aV - 1:P2}); rotated build dir {dRotated:G6} mm"));
            _output.WriteLine(Inv($"ratio vertical / horizontal: voxel {ratio:F5}, analytical {aRatio:F5}, error {ratio / aRatio - 1:P3}"));
            Assert.True(Math.Abs(ratio / aRatio - 1) < 0.01, Inv($"stiffness ratio error {ratio / aRatio - 1:P3}"));
            Assert.True(Math.Abs(dHorizontal / aH - 1) < 0.02, Inv($"horizontal deflection error {dHorizontal / aH - 1:P3}"));
            Assert.True(Math.Abs(dVertical / aV - 1) < 0.02, Inv($"vertical deflection error {dVertical / aV - 1:P3}"));
            Assert.True(Math.Abs(dRotated / dVertical - 1) < 1e-6, Inv($"rotated build direction differs from the vertical beam by {dRotated / dVertical - 1:G3}"));
        }

        private static double OrthoCantilever(ResolvedFemMaterial mat, double[] buildDir, int beamAxis, int loadAxis, int t, double h, double L, double F)
        {
            double w = t * h;
            double[] lo = { -w / 2, -w / 2, -w / 2 }, hi = { w / 2, w / 2, w / 2 };
            lo[beamAxis] = 0; hi[beamAxis] = L;
            VoxelGrid grid = VoxelGrid.FromStl(BenchmarkGeometry.Box(lo[0], hi[0], lo[1], hi[1], lo[2], hi[2]), h, buildDir);
            Vector3 ax = beamAxis == 0 ? Vector3.UnitX : beamAxis == 1 ? Vector3.UnitY : Vector3.UnitZ;
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: ax),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: ax * (float)L, Axis: ax)
            };
            var force = new double[3];
            force[loadAxis] = F;
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = force }
                }
            };
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);
            var el = IncompatibleVoxelElement.ForMaterial(h, mat);
            VoxelSolveResult res = new MatrixFreeMultigridSolver(grid, el, load.FixedDofs).Solve(load.AssembleLoad(grid), tolerance: 1e-10);
            return WorldDisplacementMeanOnPlane(grid, res.Displacement, beamAxis, L)[loadAxis];
        }

        // ----------------------------------------------------------------------------------------------------------
        // 3. Equilibrium gate, supports and loads
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Equilibrium_Gate_Single_And_Multi_Load_With_Self_Weight_And_Pressure()
        {
            // 30 x 10 x 12 mm block at h = 1 mm, fixed bottom, loads on the top face
            const double h = 1.0;
            VoxelGrid grid = VoxelGrid.FromStl(BenchmarkGeometry.Box(0, 30, 0, 10, 0, 12), h);
            var zones = new List<BoundaryZoneSpec>
            {
                new("bottom", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ),
                new("top", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0, 0, 12), Axis: Vector3.UnitZ),
                new("end", BoundaryZoneRole.Load, BoundaryZoneShape.Box, Origin: new Vector3(30, 5, 6), SizeMm: new Vector3(0.1f, 10, 12))
            };
            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = Metal },
                LoadCases = new()
                {
                    new FemLoadCaseSpec
                    {
                        Name = "Shear",
                        BoundaryConditions = new()
                        {
                            new() { Zone = "bottom", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 300.0, -500.0 } }
                        }
                    },
                    new FemLoadCaseSpec
                    {
                        Name = "PressureAndWeight",
                        Weight = 2.0,
                        GravityMmS2 = new[] { 0.0, 0.0, -9810.0 * 500.0 },
                        BoundaryConditions = new()
                        {
                            new() { Zone = "bottom", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "top", Type = FemBoundaryConditionType.Pressure, PressureMPa = 0.8 },
                            new() { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 150.0, 0.0, 0.0 } }
                        }
                    }
                }
            };
            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            IReadOnlyList<VoxelLoadCase> cases = VoxelBoundaryConditions.Build(grid, options, zones);
            Assert.Equal(2, cases.Count);
            Assert.True(cases[1].HasSelfWeight);
            Assert.Equal(2.0, cases[1].Weight);

            var el = IncompatibleVoxelElement.ForMaterial(h, mat);
            var density = Enumerable.Repeat(0.5, grid.ActiveElementCount).ToArray();
            var law = SimpMaterialLaw.Create(3.0, selfWeight: true);
            IReadOnlyList<VoxelSolveResult> res = VoxelStaticAnalysis.Solve(grid, el, cases, density, law,
                new MultigridSolverOptions { Tolerance = MultigridSolverOptions.FinalTolerance });

            // applied resultants: TotalForce exact, pressure p·A into the top face, self-weight ρ g V ξ
            double[] shear = VoxelBoundaryConditions.ResultantWorld(grid, res[0].AppliedForceBuild);
            Assert.Equal(300.0, shear[1], 9);
            Assert.Equal(-500.0, shear[2], 9);
            double weight = mat.DensityTonnePerMm3 * 9810.0 * 500.0 * 30 * 10 * 12 * 0.5;
            double[] second = VoxelBoundaryConditions.ResultantWorld(grid, res[1].AppliedForceBuild);
            Assert.Equal(150.0, second[0], 9);
            Assert.Equal(-0.8 * 30 * 10 - weight, second[2], 6);

            for (int k = 0; k < 2; k++)
            {
                VoxelSolveResult r = res[k];
                _output.WriteLine(Inv($"{cases[k].Name}: {r.Iterations} it, rel. residual {r.RelativeResidual:G3}, equilibrium {r.EquilibriumError:G3}, applied [{string.Join(", ", r.AppliedForceBuild.Select(v => v.ToString("G6", CultureInfo.InvariantCulture)))}], reaction [{string.Join(", ", r.ReactionForceBuild.Select(v => v.ToString("G6", CultureInfo.InvariantCulture)))}]"));
                Assert.True(r.EquilibriumError <= 1e-3, Inv($"equilibrium error {r.EquilibriumError:G3}"));
                for (int d = 0; d < 3; d++)
                    Assert.True(Math.Abs(r.AppliedForceBuild[d] + r.ReactionForceBuild[d]) <= 1e-3 * Math.Max(1.0, Math.Abs(r.AppliedForceBuild[d])));
                Assert.True(r.RelativeResidual <= 1.5e-6);
                Assert.True(r.ComplianceNmm > 0);
            }
        }

        [Fact]
        public void Unsupported_Loads_And_Supports_Are_Rejected_With_Instructions()
        {
            VoxelGrid grid = BoxGrid(6, 4, 4, 1.0, new[] { 0.0, 0, 0 });
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(6, 0, 0), Axis: Vector3.UnitX)
            };
            FemOptions Opts(FemBoundaryConditionSpec load, FemCentrifugalSpec? cf = null) => new()
            {
                Material = new FemMaterialOptions { Preset = Metal },
                Centrifugal = cf,
                BoundaryConditions = new() { new() { Zone = "root", Type = FemBoundaryConditionType.Fixed }, load }
            };

            var moment = Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.Build(grid,
                Opts(new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 0, 5 } }), zones));
            Assert.Contains("TotalForce couple", moment.Message);
            var remote = Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.Build(grid,
                Opts(new() { Zone = "tip", Type = FemBoundaryConditionType.RemoteForce, ForceN = new[] { 0.0, 0, 5 }, ReferencePointMm = new[] { 20.0, 0, 0 } }), zones));
            Assert.Contains("RemoteForce", remote.Message);
            var centrifugal = Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.Build(grid,
                Opts(new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0, 5 } }, new FemCentrifugalSpec { Rpm = 3000 }), zones));
            Assert.Contains("GravityMmS2", centrifugal.Message);

            // oblique sliding normal in the build frame
            var oblique = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 1.0, 0.0 } },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0, 5 } }
                }
            };
            var ex = Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.BuildLoadCase(grid, oblique, zones, 2.7e-9));
            Assert.Contains("not aligned with a voxel axis", ex.Message);

            // rigid-body motion along Y and Z
            var underConstrained = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0.0, 0.0 } },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 5.0, 0, 0 } }
                }
            };
            ex = Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.BuildLoadCase(grid, underConstrained, zones, 2.7e-9));
            Assert.Contains("under-constrained", ex.Message);

            // unknown zone
            var unknown = new FemLoadCaseSpec { BoundaryConditions = new() { new() { Zone = "nowhere", Type = FemBoundaryConditionType.Fixed } } };
            Assert.Throws<InvalidOperationException>(() => VoxelBoundaryConditions.BuildLoadCase(grid, unknown, zones, 2.7e-9));
        }

        [Fact]
        public void Voxelizer_Handles_Overlapping_Shells_Cavities_And_Thin_NonDesign_Walls()
        {
            // two overlapping boxes (union) — a parity voxelizer would hollow out the overlap
            var stl = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10);
            stl.AddRange(BenchmarkGeometry.Box(5, 15, 0, 10, 0, 10));
            VoxelGrid union = VoxelGrid.FromStl(stl, 1.0);
            Assert.Equal(15 * 10 * 10, union.ActiveElementCount);

            // fluid void removes voxels; its faces are wetted
            VoxelGrid withVoid = VoxelGrid.FromStl(BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10), 1.0,
                fluidVoid: BenchmarkGeometry.Box(3, 7, 3, 7, 3, 7));
            Assert.Equal(1000 - 64, withVoid.ActiveElementCount);
            VoxelBoundaryFaces faces = VoxelBoundaryFaces.Compute(withVoid);
            Assert.Equal(6 * 16, faces.Wetted.Count(w => w));

            // NonDesign wall thinner than a voxel: error, or warning in exploration mode
            var thin = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 0.4);
            Assert.Throws<InvalidOperationException>(() => VoxelGrid.FromStl(BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10), 1.0, nonDesign: thin));
            VoxelGrid warned = VoxelGrid.FromStl(BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10), 1.0, nonDesign: thin, thinWallPolicy: ThinWallPolicy.Warn);
            Assert.NotEmpty(warned.Warnings);

            // rotated build direction: the box occupies the same number of voxels in the build frame
            VoxelGrid rotated = VoxelGrid.FromStl(BenchmarkGeometry.Box(0, 12, 0, 6, 0, 4), 1.0, new[] { 1.0, 0, 0 });
            Assert.Equal(12 * 6 * 4, rotated.ActiveElementCount);
            Assert.Equal(12, rotated.Nz);
        }

        // ----------------------------------------------------------------------------------------------------------
        // 4. Determinism over thread counts
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Solution_Is_Bit_Identical_For_One_And_Four_Threads_And_Repeated_Runs()
        {
            FrameCase frame = ThinFrame(3.0);
            var results = new List<VoxelSolveResult>();
            foreach (int threads in new[] { 1, 4, 4, 1 })
            {
                var opts = new MultigridSolverOptions { MaxDegreeOfParallelism = threads, Tolerance = 1e-8 };
                var solver = new MatrixFreeMultigridSolver(frame.Grid, frame.Element, frame.Load.FixedDofs, options: opts);
                results.Add(solver.Solve(frame.Load.AssembleLoad(frame.Grid)));
            }
            VoxelSolveResult first = results[0];
            _output.WriteLine(Inv($"frame 3 mm: {frame.Grid.ActiveElementCount} voxels, {first.Iterations} iterations, compliance {first.ComplianceNmm:G17}"));
            foreach (VoxelSolveResult r in results.Skip(1))
            {
                Assert.Equal(first.Iterations, r.Iterations);
                Assert.Equal(first.ComplianceNmm, r.ComplianceNmm);
                Assert.True(first.Displacement.AsSpan().SequenceEqual(r.Displacement), "displacements differ between thread counts / runs");
            }
        }

        // ----------------------------------------------------------------------------------------------------------
        // 5. Thin-frame stress benchmark
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Thin_Frame_At_1_5_mm_Converges_To_1e5_In_Seconds()
        {
            var sw = Stopwatch.StartNew();
            FrameCase frame = ThinFrame(1.5);
            double buildSeconds = sw.Elapsed.TotalSeconds;
            var solver = new MatrixFreeMultigridSolver(frame.Grid, frame.Element, frame.Load.FixedDofs,
                options: new MultigridSolverOptions { Tolerance = 1e-5 });
            VoxelSolveResult res = solver.Solve(frame.Load.AssembleLoad(frame.Grid));
            double total = sw.Elapsed.TotalSeconds;
            _output.WriteLine(Inv($"1.5 mm thin frame: {frame.Grid.ActiveElementCount:N0} voxels, {frame.Grid.DofCount:N0} DOFs, levels {string.Join(" > ", solver.LevelNodeCounts)}"));
            _output.WriteLine(Inv($"  voxelize+BC {buildSeconds:F2} s, MG setup {solver.SetupSeconds:F2} s, FCG {res.SolveSeconds:F2} s ({res.Iterations} it, restarts {res.Restarts}, rel. res {res.RelativeResidual:G3}), total {total:F2} s, equilibrium {res.EquilibriumError:G2}, max |u| {res.MaxDisplacementMm:G4} mm, dropped pivots {solver.DroppedPivots}"));
            Assert.InRange(frame.Grid.ActiveElementCount, 20_000, 40_000);
            Assert.True(res.RelativeResidual <= 1.5e-5);
            Assert.True(res.Iterations <= 150, $"{res.Iterations} FCG iterations");
            Assert.True(res.EquilibriumError <= 1e-3);
            Assert.True(double.IsFinite(res.MaxDisplacementMm) && res.MaxDisplacementMm > 0);
            Assert.True(total < 30, Inv($"thin frame took {total:F1} s"));
        }

        [Fact]
        [Trait("Category", "Performance")]
        public void Thin_Frame_At_0_6_mm_Converges_Under_One_Gigabyte_With_Multicore_Speedup()
        {
            // 0.6 mm first, so the peak working set belongs to this solve only
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long baseline = Process.GetCurrentProcess().WorkingSet64;
            var sw = Stopwatch.StartNew();
            FrameCase fine = ThinFrame(0.6);
            double build = sw.Elapsed.TotalSeconds;
            var solver = new MatrixFreeMultigridSolver(fine.Grid, fine.Element, fine.Load.FixedDofs, options: new MultigridSolverOptions { Tolerance = 1e-5 });
            VoxelSolveResult res = solver.Solve(fine.Load.AssembleLoad(fine.Grid));
            double total = sw.Elapsed.TotalSeconds;
            var proc = Process.GetCurrentProcess();
            proc.Refresh();
            double peakGb = proc.PeakWorkingSet64 / 1e9;
            double managedPeakGb = GC.GetGCMemoryInfo(GCKind.Any).HeapSizeBytes / 1e9;
            _output.WriteLine(Inv($"0.6 mm thin frame: {fine.Grid.ActiveElementCount:N0} voxels, {fine.Grid.DofCount:N0} DOFs, levels {string.Join(" > ", solver.LevelNodeCounts)}"));
            _output.WriteLine(Inv($"  voxelize+BC {build:F2} s, MG setup {solver.SetupSeconds:F2} s, FCG {res.SolveSeconds:F2} s ({res.Iterations} it, restarts {res.Restarts}, rel. res {res.RelativeResidual:G3}), total {total:F2} s"));
            _output.WriteLine(Inv($"  peak working set {peakGb:F2} GB (process incl. test host; baseline {baseline / 1e9:F2} GB), managed heap after solve {managedPeakGb:F2} GB, equilibrium {res.EquilibriumError:G2}"));
            Assert.True(res.RelativeResidual <= 1.5e-5);
            Assert.True(res.EquilibriumError <= 1e-3);
            Assert.True(peakGb < 1.0, Inv($"peak working set {peakGb:F2} GB"));
            fine = null!;
            solver = null!;
            GC.Collect();

            // multi-core speedup at 1.0 mm (bit-identical result)
            FrameCase mid = ThinFrame(1.0);
            double t1 = TimedSolve(mid, threads: 1, out VoxelSolveResult r1);
            double tn = TimedSolve(mid, threads: Environment.ProcessorCount, out VoxelSolveResult rn);
            _output.WriteLine(Inv($"1.0 mm frame: {mid.Grid.ActiveElementCount:N0} voxels; 1 thread {t1:F2} s ({r1.Iterations} it) vs {Environment.ProcessorCount} threads {tn:F2} s ({rn.Iterations} it): speedup {t1 / tn:F2}x"));
            Assert.Equal(r1.ComplianceNmm, rn.ComplianceNmm);
            Assert.True(t1 / tn > 1.5, Inv($"no multi-core speedup ({t1 / tn:F2}x)"));
        }

        private static double TimedSolve(FrameCase frame, int threads, out VoxelSolveResult result)
        {
            var sw = Stopwatch.StartNew();
            var solver = new MatrixFreeMultigridSolver(frame.Grid, frame.Element, frame.Load.FixedDofs,
                options: new MultigridSolverOptions { Tolerance = 1e-5, MaxDegreeOfParallelism = threads });
            result = solver.Solve(frame.Load.AssembleLoad(frame.Grid));
            return sw.Elapsed.TotalSeconds;
        }

        private sealed record FrameCase(VoxelGrid Grid, IncompatibleVoxelElement Element, VoxelLoadCase Load);

        /// <summary>
        /// Thin frame 240 × 160 × 160 mm of 6 mm square bars: the 12 box edges plus two face diagonals and one space
        /// diagonal that do not line up with the (coarse) voxel grid. Fixed at the four bottom corners, loaded at a top corner.
        /// </summary>
        private static FrameCase ThinFrame(double h)
        {
            const double a = 240, b = 160, c = 160, s = 6;
            var stl = new List<StlTriangle>();
            double lo = s / 2;
            double[] xs = { lo, a - lo }, ys = { lo, b - lo }, zs = { lo, c - lo };
            foreach (double y in ys) foreach (double z in zs) stl.AddRange(Bar(new(xs[0], y, z), new(xs[1], y, z), s));
            foreach (double x in xs) foreach (double z in zs) stl.AddRange(Bar(new(x, ys[0], z), new(x, ys[1], z), s));
            foreach (double x in xs) foreach (double y in ys) stl.AddRange(Bar(new(x, y, zs[0]), new(x, y, zs[1]), s));
            stl.AddRange(Bar(new(xs[0], ys[0], zs[0]), new(xs[1], ys[0], zs[1]), s)); // front face diagonal
            stl.AddRange(Bar(new(xs[0], ys[1], zs[1]), new(xs[1], ys[1], zs[0]), s)); // back face diagonal
            stl.AddRange(Bar(new(xs[0], ys[0], zs[1]), new(xs[1], ys[1], zs[0]), s)); // space diagonal

            VoxelGrid grid = VoxelGrid.FromStl(stl, h);
            var zones = new List<BoundaryZoneSpec>();
            var bcs = new List<FemBoundaryConditionSpec>();
            int i = 0;
            foreach (double x in new[] { 0.0, a })
                foreach (double y in new[] { 0.0, b })
                {
                    string name = $"foot{i++}";
                    zones.Add(new BoundaryZoneSpec(name, BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3((float)x, (float)y, 0), SizeMm: new Vector3(12, 12, 1)));
                    bcs.Add(new FemBoundaryConditionSpec { Zone = name, Type = FemBoundaryConditionType.Fixed });
                }
            zones.Add(new BoundaryZoneSpec("load", BoundaryZoneRole.Load, BoundaryZoneShape.Box, Origin: new Vector3((float)a, (float)b, (float)c), SizeMm: new Vector3(12, 12, 1)));
            bcs.Add(new FemBoundaryConditionSpec { Zone = "load", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 400.0, -300.0, -800.0 } });

            ResolvedFemMaterial mat = Material(Metal);
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, new FemLoadCaseSpec { BoundaryConditions = bcs }, zones, mat.DensityTonnePerMm3);
            return new FrameCase(grid, IncompatibleVoxelElement.ForMaterial(h, mat), load);
        }

        /// <summary>Closed square bar (side s) from p0 to p1, extended by s/2 at both ends so the joints overlap.</summary>
        private static IEnumerable<StlTriangle> Bar(Vector3D p0, Vector3D p1, double s)
        {
            Vector3D axis = (p1 - p0).Normalized();
            Vector3D start = p0 - axis * (s / 2), end = p1 + axis * (s / 2);
            Vector3D helper = Math.Abs(axis.Z) < 0.9 ? new Vector3D(0, 0, 1) : new Vector3D(1, 0, 0);
            Vector3D e2 = Vector3D.Cross(axis, helper).Normalized() * (s / 2);
            Vector3D e3 = Vector3D.Cross(axis, e2).Normalized() * (s / 2);
            Vector3D[] corners =
            {
                start - e2 - e3, start + e2 - e3, start + e2 + e3, start - e2 + e3,
                end - e2 - e3, end + e2 - e3, end + e2 + e3, end - e2 + e3
            };
            int[][] quads = { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 }, new[] { 1, 2, 6, 5 }, new[] { 2, 3, 7, 6 }, new[] { 3, 0, 4, 7 } };
            foreach (int[] q in quads)
            {
                yield return new StlTriangle(corners[q[0]].ToVector3(), corners[q[1]].ToVector3(), corners[q[2]].ToVector3());
                yield return new StlTriangle(corners[q[0]].ToVector3(), corners[q[2]].ToVector3(), corners[q[3]].ToVector3());
            }
        }

        private readonly record struct Vector3D(double X, double Y, double Z)
        {
            public static Vector3D operator +(Vector3D a, Vector3D b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
            public static Vector3D operator -(Vector3D a, Vector3D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static Vector3D operator *(Vector3D a, double s) => new(a.X * s, a.Y * s, a.Z * s);
            public static Vector3D Cross(Vector3D a, Vector3D b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
            public Vector3D Normalized() { double n = Math.Sqrt(X * X + Y * Y + Z * Z); return new(X / n, Y / n, Z / n); }
            public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
        }

        // ----------------------------------------------------------------------------------------------------------
        // 6. Physics agreement with CalculiX C3D10
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        [Trait("Category", "FemIntegration")]
        public void Cantilever_And_Mbb_Beam_Agree_With_CalculiX_C3D10()
        {
            string root = Path.Combine(Path.GetTempPath(), "native_grower_ccx_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                const string preset = "Fem:StaticLinear:StandardFine";
                ResolvedFemMaterial mat = Material(Metal);

                // Cantilever 100 x 10 x 10 mm, fixed root, tip force −z (same case as --verify-fem "Cantilever")
                {
                    const double L = 100, w = 10, F = 100, h = 1.0;
                    List<StlTriangle> stl = BenchmarkGeometry.Box(0, L, -w / 2, w / 2, -w / 2, w / 2);
                    var zones = new List<BoundaryZoneSpec>
                    {
                        new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.1f),
                        new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.1f)
                    };
                    var bcs = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -F } }
                    };
                    var sw = Stopwatch.StartNew();
                    FemBenchmarkSuite.CaseRun ccx = FemBenchmarkSuite.Solve(preset, Path.Combine(root, "cantilever"), stl, zones, bcs, threads: 4);
                    double ccxSeconds = sw.Elapsed.TotalSeconds;
                    double ccxTip = -new FemFieldSampler(ccx.Result).Displacement(L, 0, 0)[2];
                    double ccxEnergy = ccx.Result.Parsed.ComplianceJ * 1e3;

                    sw.Restart();
                    (VoxelGrid grid, VoxelSolveResult vox) = VoxelSolve(stl, zones, bcs, h, mat);
                    double voxSeconds = sw.Elapsed.TotalSeconds;
                    double voxTip = -DisplacementAt(grid, vox.Displacement, new[] { L, 0, 0 })[2];
                    Report("Cantilever", ccx, ccxTip, ccxEnergy, ccxSeconds, grid, vox, voxTip, voxSeconds);
                    Assert.True(Math.Abs(voxTip / ccxTip - 1) <= 0.02, Inv($"cantilever tip deflection differs by {voxTip / ccxTip - 1:P2}"));
                    Assert.True(Math.Abs(vox.StrainEnergyNmm / ccxEnergy - 1) <= 0.02, Inv($"cantilever strain energy differs by {vox.StrainEnergyNmm / ccxEnergy - 1:P2}"));
                }

                // MBB beam (quarter model): 120 x 10 x 20 mm, symmetry planes x = 0 and y = 0, roller strip at the far
                // bottom edge, load strip at the top of the symmetry plane.
                {
                    const double L = 120, B = 10, H = 20, F = 200, h = 1.0;
                    List<StlTriangle> stl = BenchmarkGeometry.Box(0, L, 0, B, 0, H);
                    var zones = new List<BoundaryZoneSpec>
                    {
                        new("symX", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.1f),
                        new("symY", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 0.1f),
                        new("roller", BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3((float)(L - 2), (float)(B / 2), 0), SizeMm: new Vector3(4, (float)B, 0.2f)),
                        new("load", BoundaryZoneRole.Load, BoundaryZoneShape.Box, Origin: new Vector3(2, (float)(B / 2), (float)H), SizeMm: new Vector3(4, (float)B, 0.2f))
                    };
                    var bcs = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "symX", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                        new() { Zone = "symY", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1, 0 } },
                        new() { Zone = "roller", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 0, 1 } },
                        new() { Zone = "load", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -F } }
                    };
                    var sw = Stopwatch.StartNew();
                    FemBenchmarkSuite.CaseRun ccx = FemBenchmarkSuite.Solve(preset, Path.Combine(root, "mbb"), stl, zones, bcs, threads: 4);
                    double ccxSeconds = sw.Elapsed.TotalSeconds;
                    double ccxMid = -new FemFieldSampler(ccx.Result).Displacement(0, B / 2, 0)[2];
                    double ccxEnergy = ccx.Result.Parsed.ComplianceJ * 1e3;

                    sw.Restart();
                    (VoxelGrid grid, VoxelSolveResult vox) = VoxelSolve(stl, zones, bcs, h, mat);
                    double voxSeconds = sw.Elapsed.TotalSeconds;
                    double voxMid = -DisplacementAt(grid, vox.Displacement, new[] { 0, B / 2, 0 })[2];
                    Report("MBB", ccx, ccxMid, ccxEnergy, ccxSeconds, grid, vox, voxMid, voxSeconds);
                    Assert.True(Math.Abs(voxMid / ccxMid - 1) <= 0.03, Inv($"MBB midspan deflection differs by {voxMid / ccxMid - 1:P2}"));
                    Assert.True(Math.Abs(vox.StrainEnergyNmm / ccxEnergy - 1) <= 0.03, Inv($"MBB strain energy differs by {vox.StrainEnergyNmm / ccxEnergy - 1:P2}"));
                }
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private void Report(string name, FemBenchmarkSuite.CaseRun ccx, double ccxU, double ccxEnergy, double ccxSeconds, VoxelGrid grid, VoxelSolveResult vox, double voxU, double voxSeconds)
        {
            ccx.Record.PassiveParameters.TryGetValue("Fem_Elements", out float ne);
            ccx.Record.PassiveParameters.TryGetValue("Fem_EquilibriumError", out float ccxEq);
            _output.WriteLine(Inv($"{name}: CalculiX C3D10 ({ne:N0} elements, {ccxSeconds:F1} s, equilibrium {ccxEq:G2}): u = {ccxU:G6} mm, U = {ccxEnergy:G6} N·mm"));
            _output.WriteLine(Inv($"{name}: voxel Q8+9 ({grid.ActiveElementCount:N0} voxels, {vox.Iterations} it, {voxSeconds:F2} s, equilibrium {vox.EquilibriumError:G2}): u = {voxU:G6} mm ({voxU / ccxU - 1:P2}), U = {vox.StrainEnergyNmm:G6} N·mm ({vox.StrainEnergyNmm / ccxEnergy - 1:P2})"));
        }

        private static (VoxelGrid Grid, VoxelSolveResult Result) VoxelSolve(
            List<StlTriangle> stl, List<BoundaryZoneSpec> zones, List<FemBoundaryConditionSpec> bcs, double h, ResolvedFemMaterial mat)
        {
            VoxelGrid grid = VoxelGrid.FromStl(stl, h);
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, new FemLoadCaseSpec { BoundaryConditions = bcs }, zones, mat.DensityTonnePerMm3);
            var solver = new MatrixFreeMultigridSolver(grid, IncompatibleVoxelElement.ForMaterial(h, mat), load.FixedDofs);
            return (grid, solver.Solve(load.AssembleLoad(grid)));
        }

        // ----------------------------------------------------------------------------------------------------------
        // Helpers
        // ----------------------------------------------------------------------------------------------------------

        private static ResolvedFemMaterial Material(string preset, bool orthotropic = false)
            => new FemMaterialOptions { Preset = preset, Model = orthotropic ? FemMaterialModel.OrthotropicFdm : FemMaterialModel.IsotropicLinear }.ResolveEffective();

        private static VoxelGrid BoxGrid(int nx, int ny, int nz, double h, double[] origin)
        {
            var active = new bool[nx * ny * nz];
            Array.Fill(active, true);
            return VoxelGrid.FromMasks(nx, ny, nz, origin, h, null, active);
        }

        /// <summary>Mean build-frame displacement component <paramref name="comp"/> over nodes with build x = <paramref name="x"/>.</summary>
        private static double MeanAtX(VoxelGrid grid, double[] u, double x, int comp)
        {
            double sum = 0;
            int count = 0;
            var p = new double[3];
            for (int n = 0; n < grid.NodeCount; n++)
            {
                grid.NodePositionBuild(n, p);
                if (Math.Abs(p[0] - x) > 1e-9) continue;
                sum += u[3 * n + comp];
                count++;
            }
            return sum / count;
        }

        /// <summary>Mean world displacement over the nodes on the world plane x_axis = value.</summary>
        private static double[] WorldDisplacementMeanOnPlane(VoxelGrid grid, double[] u, int axis, double value)
        {
            var sum = new double[3];
            int count = 0;
            var p = new double[3];
            var w = new double[3];
            for (int n = 0; n < grid.NodeCount; n++)
            {
                grid.NodePositionWorld(n, p);
                if (Math.Abs(p[axis] - value) > 1e-6) continue;
                BuildFrame.ToWorld(grid.BuildRotation, u[3 * n], u[3 * n + 1], u[3 * n + 2], w);
                for (int d = 0; d < 3; d++) sum[d] += w[d];
                count++;
            }
            Assert.True(count > 0, $"no node on plane {"XYZ"[axis]} = {value}");
            return sum.Select(s => s / count).ToArray();
        }

        /// <summary>World displacement of the node at a world position (must coincide with a voxel node).</summary>
        private static double[] DisplacementAt(VoxelGrid grid, double[] u, double[] world)
        {
            var p = new double[3];
            var w = new double[3];
            for (int n = 0; n < grid.NodeCount; n++)
            {
                grid.NodePositionWorld(n, p);
                if (Math.Abs(p[0] - world[0]) < 1e-6 && Math.Abs(p[1] - world[1]) < 1e-6 && Math.Abs(p[2] - world[2]) < 1e-6)
                {
                    BuildFrame.ToWorld(grid.BuildRotation, u[3 * n], u[3 * n + 1], u[3 * n + 2], w);
                    return w;
                }
            }
            throw new InvalidOperationException($"No voxel node at ({world[0]}, {world[1]}, {world[2]}).");
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
