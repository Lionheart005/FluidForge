using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Live Gmsh + CalculiX analytical verification tests for WP5.2.4:
    /// distributing-coupling pure moment, centrifugal rotating annular disk, and multi-load-case cantilever.
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class FemMultiLoadIntegrationTests : IDisposable
    {
        private const string Preset = "Fem:StaticLinear:VerificationFine";
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemMultiLoadIntegrationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_wp524_live_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static (ModelRecord Record, FemCaseResult Result, FemOptions Options) RunLive(
            string dir,
            IReadOnlyList<StlTriangle> stl,
            IReadOnlyList<BoundaryZoneSpec> zones,
            Action<FemOptions> configure)
        {
            Directory.CreateDirectory(dir);
            FemOptions options = FemBenchmarkSuite.LoadPresetOptions(Preset);
            options.Material = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material };
            options.GravityMmS2 = null;
            options.Threads = 4;
            options.KeepRawFrd = true;
            configure(options);
            options.Validate();

            string stlPath = Path.Combine(dir, "geometry.stl");
            StlWriter.WriteBinary(stlPath, stl.ToList());
            var geo = new GeometryResult { StlPath = stlPath, MeshUnit = "mm" };
            geo.BoundaryZones.AddRange(zones);

            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);
            var sim = SimulationConfig.CreateDefault();
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, sim, 1.0f, dir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, sim, dir);
            return (record, solver.LastResult!, options);
        }

        [Fact]
        public void Cantilever_PureTipMoment_Matches_EulerBernoulli_Within_2Percent()
        {
            const double L = 100.0, b = 10.0, h = 10.0;
            const double momentNm = 10.0; // +My puts top fiber (z=+h/2) in tension and bends tip toward -Z
            const double momentNmm = momentNm * 1000.0;

            List<StlTriangle> stl = BenchmarkGeometry.Box(0, L, -b / 2, b / 2, -h / 2, h / 2);
            const float planeTol = 0.1f;
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: planeTol),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0f, 0f), Axis: Vector3.UnitX, LengthMm: planeTol)
            };

            string dir = Path.Combine(_tempRoot, "cantilever_moment");
            var (record, result, options) = RunLive(dir, stl, zones, opts =>
            {
                opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, momentNm, 0.0 } }
                };
            });

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double E = mat.YoungsModulusMPa;
            double I = b * h * h * h / 12.0;
            double uRef = momentNmm * L * L / (2.0 * E * I);
            double thetaRef = momentNmm * L / (E * I);
            double sigmaRef = momentNmm * (h / 2.0) / I;

            var sampler = new FemFieldSampler(result);
            double uz = -sampler.Displacement(L, 0, 0)[2];
            double sxx = sampler.Stress(L / 2.0, 0, h / 2.0)[0];
            double thetaY = Assert.Single(result.Parsed.ReferenceMotions).RotationRad[1];

            double uErr = (uz - uRef) / uRef;
            double sErr = (sxx - sigmaRef) / sigmaRef;
            double thErr = (thetaY - thetaRef) / thetaRef;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "PureMoment: u_z={0:G6} mm (ref {1:G6}, err={2:+0.00%;-0.00%}), sigma_xx={3:G6} MPa (ref {4:G6}, err={5:+0.00%;-0.00%}), theta_y={6:G6} rad (ref {7:G6}, err={8:+0.00%;-0.00%}), eq={9:G3}, en={10:G3}",
                uz, uRef, uErr, sxx, sigmaRef, sErr, thetaY, thetaRef, thErr,
                record.PassiveParameters["Fem_EquilibriumError"], record.PassiveParameters["Fem_EnergyError"]));

            Assert.InRange(Math.Abs(uErr), 0.0, 0.02);
            Assert.InRange(Math.Abs(sErr), 0.0, 0.02);
            Assert.InRange(Math.Abs(thErr), 0.0, 0.02);
            Assert.True(record.PassiveParameters["Fem_EquilibriumError"] <= FemPhysicsGates.EquilibriumTolerance);
            Assert.True(record.PassiveParameters["Fem_EnergyError"] <= FemPhysicsGates.EnergyTolerance);
            Assert.Equal(1f, record.PassiveParameters["Fem_MeshConverged"]);
        }

        [Fact]
        public void RotatingAnnularDisk_Centrifugal_Matches_Timoshenko_Within_2Percent()
        {
            const double ri = 20.0, ro = 60.0, thickness = 4.0;
            const double rpm = 20_000.0;

            List<StlTriangle> stl = BenchmarkGeometry.QuarterAnnulus(ri, ro, 0.0, thickness, segments: 48);
            const float planeTol = 0.05f;
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: planeTol),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: planeTol),
                new("sym_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: planeTol)
            };

            string dir = Path.Combine(_tempRoot, "rotating_disk");
            var (record, result, options) = RunLive(dir, stl, zones, opts =>
            {
                opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0.0, 0.0 } },
                    new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1.0, 0.0 } },
                    new() { Zone = "sym_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 0.0, 1.0 } }
                };
                opts.Centrifugal = new FemCentrifugalSpec
                {
                    Rpm = rpm,
                    AxisOriginMm = new[] { 0.0, 0.0, 0.0 },
                    AxisDirection = new[] { 0.0, 0.0, 1.0 }
                };
            });

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double nu = mat.PoissonsRatio;
            double rho = mat.DensityTonnePerMm3;
            double omega2 = options.Centrifugal!.ComputeOmegaSquared();

            // Timoshenko plane-stress rotating annular disk formulas
            double rm = Math.Sqrt(ri * ro); // radius of peak radial stress
            double c = (3.0 + nu) / 8.0 * rho * omega2;
            double sigmaRRef = c * (ri * ri + ro * ro - (ri * ri * ro * ro) / (rm * rm) - rm * rm);
            double sigmaThetaMidRef = c * (ri * ri + ro * ro + (ri * ri * ro * ro) / (rm * rm) - (1.0 + 3.0 * nu) / (3.0 + nu) * rm * rm);
            double sigmaThetaInnerRef = (3.0 + nu) / 4.0 * rho * omega2 * (ro * ro + (1.0 - nu) / (3.0 + nu) * ri * ri);

            var sampler = new FemFieldSampler(result);
            // Sample at 45° on mid-plane z = thickness/2: sigma_r = (sxx+syy)/2 + sxy, sigma_theta = (sxx+syy)/2 - sxy
            double invSqrt2 = 1.0 / Math.Sqrt(2.0);
            double[] sMid = sampler.Stress(rm * invSqrt2, rm * invSqrt2, thickness / 2.0);
            double sigmaRMid = 0.5 * (sMid[0] + sMid[1]) + sMid[3];
            double sigmaThetaMid = 0.5 * (sMid[0] + sMid[1]) - sMid[3];

            double[] sInner = sampler.Stress(ri * invSqrt2, ri * invSqrt2, thickness / 2.0);
            double sigmaThetaInner = 0.5 * (sInner[0] + sInner[1]) - sInner[3];

            double errR = (sigmaRMid - sigmaRRef) / sigmaRRef;
            double errTMid = (sigmaThetaMid - sigmaThetaMidRef) / sigmaThetaMidRef;
            double errTInner = (sigmaThetaInner - sigmaThetaInnerRef) / sigmaThetaInnerRef;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "RotatingDisk: sigma_r(rm)={0:G6} MPa (ref {1:G6}, err={2:+0.00%;-0.00%}), sigma_t(rm)={3:G6} MPa (ref {4:G6}, err={5:+0.00%;-0.00%}), sigma_t(ri)={6:G6} MPa (ref {7:G6}, err={8:+0.00%;-0.00%}), eq={9:G3}, en={10:G3}",
                sigmaRMid, sigmaRRef, errR, sigmaThetaMid, sigmaThetaMidRef, errTMid, sigmaThetaInner, sigmaThetaInnerRef, errTInner,
                record.PassiveParameters["Fem_EquilibriumError"], record.PassiveParameters["Fem_EnergyError"]));

            Assert.InRange(Math.Abs(errR), 0.0, 0.02);
            Assert.InRange(Math.Abs(errTMid), 0.0, 0.02);
            Assert.InRange(Math.Abs(errTInner), 0.0, 0.02);
            Assert.True(record.PassiveParameters["Fem_EquilibriumError"] <= FemPhysicsGates.EquilibriumTolerance);
            Assert.True(record.PassiveParameters["Fem_EnergyError"] <= FemPhysicsGates.EnergyTolerance);
            Assert.Equal(1f, record.PassiveParameters["Fem_MeshConverged"]);
        }

        [Fact]
        public void TwoLoadCase_Cantilever_PlusZ_And_PlusY_Reports_Exact_Envelope_And_PerCase_Metrics()
        {
            const double L = 100.0, b = 12.0, h = 8.0; // b in Y, h in Z -> BendZ (weak axis) governs over BendY
            const double F = 100.0;

            List<StlTriangle> stl = BenchmarkGeometry.Box(0, L, -b / 2, b / 2, -h / 2, h / 2);
            const float planeTol = 0.1f;
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: planeTol),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0f, 0f), Axis: Vector3.UnitX, LengthMm: planeTol)
            };

            string dir = Path.Combine(_tempRoot, "cantilever_multiload");
            var (record, result, options) = RunLive(dir, stl, zones, opts =>
            {
                opts.LoadCases = new List<FemLoadCaseSpec>
                {
                    new()
                    {
                        Name = "BendZ",
                        Weight = 1.0,
                        BoundaryConditions = new List<FemBoundaryConditionSpec>
                        {
                            new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, F } }
                        }
                    },
                    new()
                    {
                        Name = "BendY",
                        Weight = 1.0,
                        BoundaryConditions = new List<FemBoundaryConditionSpec>
                        {
                            new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, F, 0.0 } }
                        }
                    }
                };
            });

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double E = mat.YoungsModulusMPa, nu = mat.PoissonsRatio, G = E / (2.0 * (1.0 + nu));
            double A = b * h, kappa = 10.0 * (1.0 + nu) / (12.0 + 11.0 * nu);
            double Iy = b * h * h * h / 12.0; // bending in Z
            double Iz = h * b * b * b / 12.0; // bending in Y
            double deltaZRef = F * L * L * L / (3.0 * E * Iy) + F * L / (kappa * G * A);
            double deltaYRef = F * L * L * L / (3.0 * E * Iz) + F * L / (kappa * G * A);

            Assert.Equal(2, result.LoadCases.Count);
            Assert.Equal("BendZ", result.GoverningLoadCase);

            var samplerZ = new FemFieldSampler(result.ForLoadCase(0));
            var samplerY = new FemFieldSampler(result.ForLoadCase(1));
            double uz = samplerZ.Displacement(L, 0, 0)[2];
            double uy = samplerY.Displacement(L, 0, 0)[1];
            double errZ = (uz - deltaZRef) / deltaZRef;
            double errY = (uy - deltaYRef) / deltaYRef;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "MultiLoad: BendZ u_z={0:G6} mm (ref {1:G6}, err={2:+0.00%;-0.00%}), BendY u_y={3:G6} mm (ref {4:G6}, err={5:+0.00%;-0.00%}), governing={6}, LC0 eq={7:G3} en={8:G3}, LC1 eq={9:G3} en={10:G3}",
                uz, deltaZRef, errZ, uy, deltaYRef, errY, result.GoverningLoadCase,
                result.LoadCases[0].Gates.EquilibriumError, result.LoadCases[0].Gates.EnergyError,
                result.LoadCases[1].Gates.EquilibriumError, result.LoadCases[1].Gates.EnergyError));

            Assert.InRange(Math.Abs(errZ), 0.0, 0.02);
            Assert.InRange(Math.Abs(errY), 0.0, 0.02);

            // Both load cases must pass Equilibrium & Energy gates
            foreach (FemLoadCaseResult lc in result.LoadCases)
            {
                Assert.True(lc.Gates.EquilibriumError <= FemPhysicsGates.EquilibriumTolerance,
                    $"Load case '{lc.Name}' equilibrium error {lc.Gates.EquilibriumError} exceeded tolerance.");
                Assert.True(lc.Gates.EnergyError <= FemPhysicsGates.EnergyTolerance,
                    $"Load case '{lc.Name}' energy error {lc.Gates.EnergyError} exceeded tolerance.");
            }

            // Exact envelope & Fem_LC_* metrics
            var p = record.PassiveParameters;
            Assert.Equal(2f, p["Fem_LoadCaseCount"]);
            Assert.Equal(Math.Max(p["Fem_LC_BendZ_MaxVonMisesMPa"], p["Fem_LC_BendY_MaxVonMisesMPa"]), p["Fem_MaxVonMisesMPa"], 4);
            Assert.Equal(Math.Min(p["Fem_LC_BendZ_MinSafetyFactor"], p["Fem_LC_BendY_MinSafetyFactor"]), p["Fem_MinSafetyFactor"], 4);
            Assert.Equal(Math.Max(p["Fem_LC_BendZ_MaxDisplacementMm"], p["Fem_LC_BendY_MaxDisplacementMm"]), p["Fem_MaxDisplacementMm"], 4);
            Assert.True(p["Fem_LC_BendZ_MaxDisplacementMm"] > p["Fem_LC_BendY_MaxDisplacementMm"]);
            Assert.True(p["Fem_LC_BendZ_MaxVonMisesMPa"] > p["Fem_LC_BendY_MaxVonMisesMPa"]);
            Assert.Equal(1f, p["Fem_MeshConverged"]);
        }
    }
}
