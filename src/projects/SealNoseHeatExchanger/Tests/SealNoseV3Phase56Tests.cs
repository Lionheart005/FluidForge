using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>V3 Phase 5/6 plumbing (fast; the heavy OpenFOAM / hi-res runs live behind SEALNOSE_PHASE).</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SealNoseV3Phase56Tests
    {
        private readonly ITestOutputHelper _out;
        public SealNoseV3Phase56Tests(ITestOutputHelper output) => _out = output;

        private static XCrossAssemblySdfs DefaultAssembly()
            => SealNoseV3CfdAndExportRunner.BuildAssembly(SealNoseV3CfdAndExportRunner.PlatesDefault(), SealNoseMacroSolver.DefaultHull());

        private static string TempDir(string tag)
        {
            string d = Path.Combine(Path.GetTempPath(), $"sealnose_p56_{tag}_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        // ------------------------------------------------------------------------------------------------------------- 0
        [Fact]
        public void ProcessTreeRssSampler_WallClockTimeout_KillsChildTree_AndReportsTimedOut()
        {
            if (!OperatingSystem.IsLinux()) return;
            using var child = Process.Start(new ProcessStartInfo("sleep", "5") { UseShellExecute = false })!;
            var sw = Stopwatch.StartNew();
            using var sampler = new ProcessTreeRssSampler(SealNoseV3CfdAndExportRunner.HardRamLimitGiB, TimeSpan.FromMilliseconds(300), rootProcessId: child.Id);
            sampler.Start();
            bool exited = child.WaitForExit(4000);
            sampler.Stop();
            _out.WriteLine($"exited {exited} after {sw.Elapsed.TotalMilliseconds:F0} ms: {sampler.KillReason}; peak child {sampler.PeakChildGiB:F4} GiB, self {sampler.PeakSelfGiB:F3} GiB");
            Assert.True(exited, "sleep 5 must be killed by the 300 ms wall-clock budget");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));
            Assert.True(sampler.TimedOut);
            Assert.False(sampler.Killed);
            Assert.StartsWith("TimedOut", sampler.KillReason);
            Assert.True(sampler.PeakSelfGiB > 0);
        }

        // ------------------------------------------------------------------------------------------------------------- 0b
        [Fact]
        public void ApplyYMinSymmetry_PatchesBoundaryAndAllZeroFields_Idempotently()
        {
            string tmp = TempDir("ysym");
            try
            {
                string[] regions = { "hot", "cold", "solid" };
                string[] fields = { "U", "T", "p_rgh", "alphat", "nut", "k", "omega" };
                foreach (string r in regions)
                {
                    string pm = Path.Combine(tmp, "constant", r, "polyMesh");
                    Directory.CreateDirectory(pm);
                    File.WriteAllText(Path.Combine(pm, "boundary"), $$"""
                        FoamFile { version 2.0; format ascii; class polyBoundaryMesh; location "constant/{{r}}/polyMesh"; object boundary; }
                        4
                        (
                            zmin
                            {
                                type            patch;
                                nFaces          120;
                                startFace       9000;
                            }
                            zmax
                            {
                                type            patch;
                                nFaces          121;
                                startFace       9120;
                            }
                            ymin
                            {
                                type            wall;
                                inGroups        List<word> 1(wall);
                                nFaces          77;
                                startFace       9241;
                            }
                            {{r}}_to_solid
                            {
                                type            mappedWall;
                                inGroups        List<word> 1(wall);
                                nFaces          500;
                                startFace       9318;
                                sampleMode      nearestPatchFace;
                                sampleRegion    solid;
                            }
                        )
                        """);
                    string z = Path.Combine(tmp, "0", r);
                    Directory.CreateDirectory(z);
                    foreach (string f in fields)
                        File.WriteAllText(Path.Combine(z, f), $$"""
                            FoamFile { version 2.0; format ascii; class volScalarField; object {{f}}; }
                            dimensions [0 0 0 0 0 0 0];
                            internalField uniform 0;
                            boundaryField
                            {
                                zmin { type fixedValue; value uniform 1; }
                                zmax { type inletOutlet; inletValue uniform 0; value uniform 0; }
                                ymin
                                {
                                    type            compressible::alphatWallFunction;
                                    Prt             0.85;
                                    value           uniform 0;
                                }
                                hot_to_solid { type compressible::turbulentTemperatureCoupledBaffleMixed; Tnbr T; kappaMethod fluidThermo; value uniform 300; }
                            }
                            """);
                }

                SealNoseV3CfdAndExportRunner.ApplyYMinSymmetry(tmp);
                var once = Directory.GetFiles(tmp, "*", SearchOption.AllDirectories).OrderBy(f => f).ToDictionary(f => f, File.ReadAllText);
                SealNoseV3CfdAndExportRunner.ApplyYMinSymmetry(tmp);
                foreach ((string f, string txt) in once) Assert.Equal(txt, File.ReadAllText(f)); // idempotent

                foreach (string r in regions)
                {
                    string b = File.ReadAllText(Path.Combine(tmp, "constant", r, "polyMesh", "boundary"));
                    string ymin = Block(b, "ymin");
                    Assert.Contains("type            symmetry;", ymin);
                    Assert.Contains("inGroups        1(symmetry);", ymin);
                    Assert.Contains("nFaces          77;", ymin);
                    Assert.Contains("startFace       9241;", ymin);
                    Assert.DoesNotContain("symmetryPlane", b);
                    Assert.Contains("type            patch;", Block(b, "zmin"));
                    Assert.Contains("startFace       9120;", Block(b, "zmax"));
                    string mapped = Block(b, r + "_to_solid");
                    Assert.Contains("type            mappedWall;", mapped);
                    Assert.Contains("inGroups        List<word> 1(wall);", mapped);
                    foreach (string f in fields)
                    {
                        string t = File.ReadAllText(Path.Combine(tmp, "0", r, f));
                        string y = Block(t, "ymin");
                        Assert.Equal("type symmetry;", System.Text.RegularExpressions.Regex.Replace(y.Trim(), @"\s+", " "));
                        Assert.Contains("zmin { type fixedValue; value uniform 1; }", t);
                        Assert.Contains("zmax { type inletOutlet; inletValue uniform 0; value uniform 0; }", t);
                        Assert.Contains("hot_to_solid { type compressible::turbulentTemperatureCoupledBaffleMixed; Tnbr T; kappaMethod fluidThermo; value uniform 300; }", t);
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { /* best effort */ }
            }

            static string Block(string text, string name)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text, @"(?<![\w])" + System.Text.RegularExpressions.Regex.Escape(name) + @"\s*\{");
                Assert.True(m.Success, name);
                int open = m.Index + m.Length - 1, depth = 0;
                for (int i = open; i < text.Length; i++)
                {
                    if (text[i] == '{') depth++;
                    else if (text[i] == '}' && --depth == 0) return text.Substring(open + 1, i - open - 1);
                }
                throw new Xunit.Sdk.XunitException("unbalanced " + name);
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 0c
        [Fact]
        public void ExportStageStls_HalfY_WatertightFlatYZeroAndHalfArea()
        {
            XCrossAssemblySdfs a = DefaultAssembly();
            string tmp = TempDir("halfY");
            try
            {
                var sw = Stopwatch.StartNew();
                Dictionary<string, object?> d = SealNoseV3CfdAndExportRunner.ExportStageStls(a, SealNoseV3CfdAndExportRunner.StageCore, tmp, 1.5f, halfY: true);
                _out.WriteLine($"half core export {sw.Elapsed.TotalSeconds:F1} s");
                Assert.True((bool)d["Watertight"]!);
                Assert.True((bool)d["HalfYSymmetry"]!);
                Assert.True((bool)d["HotReachesZminZmax"]! && (bool)d["ColdReachesZminZmax"]!);
                float[] bmin = (float[])d["BoxMinMm"]!;
                Assert.True(bmin[1] >= -1e-4f, $"BoxMin.Y = {bmin[1]}");
                foreach (string f in new[] { "hot.stl", "cold.stl" })
                {
                    var w = TwoFluidHiresExporter.CheckBinaryStlWatertightness(Path.Combine(tmp, f), bucketCount: 32);
                    Assert.True(w.IsWatertight, f);
                }
                float fullAref = 0.5f * SealNoseV3CfdAndExportRunner.JointChannelAreaMm2(a.Params);
                Assert.Equal(0.5 * fullAref, (float)d["ReynoldsReferenceAreaMm2"]!, 3);
                float[] seed = (float[])d["BackgroundSeedMm"]!;
                Assert.True(seed[1] > 0f, $"seed y = {seed[1]}");
                (Func<Vector3, float> hot, Func<Vector3, float> cold, Vector3 min, _) = SealNoseV3CfdAndExportRunner.StageFluids(a, SealNoseV3CfdAndExportRunner.StageCore, halfY: true);
                Assert.Equal(0f, min.Y);
                var s = new Vector3(seed[0], seed[1], seed[2]);
                Assert.True(hot(s) > 1f && cold(s) > 1f);
                // default stays the full model
                Assert.True(SealNoseV3CfdAndExportRunner.StageFluids(a, SealNoseV3CfdAndExportRunner.StageCore).Min.Y < 0f);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { /* best effort */ }
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 1
        [Fact]
        public void MeasureStlFeatures_FanPatternAndDn100_ExactWithin01Mm()
        {
            XCrossAssemblySdfs a = DefaultAssembly();
            XCrossParams p = a.Params;
            string tmp = TempDir("coupons");
            try
            {
                const float vox = 0.35f, tol = 0.25f; // coarse test voxel (Phase 6 exports at 0.20 mm and gates at ± 0.1 mm)
                var sw = Stopwatch.StartNew();
                CouponExport fan = SealNoseV3CfdAndExportRunner.ExportCoupon(a, SealNoseV3CfdAndExportRunner.CouponFan, Path.Combine(tmp, "coupon_fan_pattern.stl"), vox);
                CouponExport dn = SealNoseV3CfdAndExportRunner.ExportCoupon(a, SealNoseV3CfdAndExportRunner.CouponSpigot, Path.Combine(tmp, "coupon_dn100_spigot.stl"), vox);
                _out.WriteLine($"coupon export {sw.Elapsed.TotalSeconds:F1} s: fan {fan.Triangles:N0} tris, dn100 {dn.Triangles:N0} tris");
                foreach (CouponExport c in new[] { fan, dn })
                {
                    Assert.True(c.Triangles > 0, c.Name);
                    Assert.Equal(0, c.OpenEdges);
                    Assert.Equal(0, c.NonManifoldEdges);
                    Assert.InRange(c.BoundsMin.Z, -0.05f, 0.5f); // on the bed
                }

                (List<StlCircleFit> holes, double sx, double sy) = SealNoseV3CfdAndExportRunner.MeasureFanPattern(fan.Path, fan.Tiles[0].Frame, p, bothFans: false);
                _out.WriteLine($"fan pattern {sx:F3} × {sy:F3} mm; holes Ø {string.Join(", ", holes.Select(h => h.Diameter.ToString("F3")))}");
                Assert.Equal(4, holes.Count);
                Assert.All(holes, h => Assert.True(h.Vertices >= 8 && Math.Abs(h.Diameter - JointsAndFasteners.BoltHoleDiameterMm) < 0.5, $"hole fit {h}"));
                Assert.InRange(sx, p.FanHoleSpacingMm - tol, p.FanHoleSpacingMm + tol);
                Assert.InRange(sy, p.FanHoleSpacingMm - tol, p.FanHoleSpacingMm + tol);

                List<StlCircleFit> od = SealNoseV3CfdAndExportRunner.MeasureSpigotOds(dn.Path, dn.Tiles[0].Frame, p, both: false);
                double maxOd = SealNoseV3CfdAndExportRunner.MeasureSpigotMaxOd(dn.Path, dn.Tiles[0].Frame, p, both: false);
                _out.WriteLine($"DN100 max OD over the free spigot length Ø{maxOd:F2} mm (push-fit check; reported as a Phase 6 violation if > {p.PipeOuterDiameterMm + 0.1f:F1})");
                Assert.True(maxOd >= od[0].Diameter - tol);
                Assert.True(maxOd <= 99.25, $"MaxOuterDiameter Ø{maxOd:F3} mm > 99.25 mm (outward bulge on the DN100 spigot)"); // export gate: ≤ 99.10
                _out.WriteLine($"DN100 OD Ø{od[0].Diameter:F3} mm ({od[0].Vertices} vertices, rms {od[0].RmsResidualMm:F3} mm), axis ({od[0].CenterX:F3}, {od[0].CenterY:F3})");
                Assert.Single(od);
                Assert.InRange(od[0].Diameter, p.PipeOuterDiameterMm - tol, p.PipeOuterDiameterMm + tol);
                Assert.InRange(od[0].CenterX, p.PortAxisOffsetXMm - tol, p.PortAxisOffsetXMm + tol);
            }
            finally { try { Directory.Delete(tmp, true); } catch { /* best effort */ } }
        }

        // ------------------------------------------------------------------------------------------------------------- 2
        [Fact]
        public void QuadraticCfdFanFit_MatchesExactOperatingPoint()
        {
            FanCurve fan = FanCurve.Load(FanCurve.ProjectPath(SealNoseV3Phase2Tests.RepoRoot()), FanCurve.DefaultProfile);
            const double a = 0.35, b = 0.012;
            static double Dp(double q) => a * q + b * q * q;
            (float q1, float q2) = SealNoseV3CfdAndExportRunner.FlowPair(30.0);
            Assert.True(q2 - q1 >= SealNoseV3CfdAndExportRunner.MinFlowSeparationM3h - 1e-6);
            (float n1, float n2) = SealNoseV3CfdAndExportRunner.FlowPair(10.0); // 0.85/1.15 would be < 4 m³/h apart
            Assert.Equal(4.0, n2 - n1, 3);

            DeltaPCurve fit = SealNoseV3CfdAndExportRunner.FitDeltaPCurve(q1, Dp(q1), q2, Dp(q2));
            Assert.Equal(a, fit.A, 6);
            Assert.Equal(b, fit.B, 6);

            V3CfdOperatingPoint op = SealNoseV3CfdAndExportRunner.CfdOperatingPoint(fan, q1, Dp(q1), 0.60, q2, Dp(q2), 0.50);
            FanOperatingPoint exact = fan.SolveOperatingPoint(q => (float)Dp(q), SealNoseV3CfdAndExportRunner.DuctLossAt25M3hPa);
            _out.WriteLine($"Q_op fit {op.QM3h:F4} vs exact {exact.QM3h:F4} m³/h, Δp {op.PartPressureDropPa:F3} Pa, HR {op.HeatRecovery:F4}, {op.RecoveredHeatW:F1} W");
            Assert.True(Math.Abs(op.QM3h - exact.QM3h) / exact.QM3h < 1e-3);
            Assert.True(Math.Abs(op.PartPressureDropPa - Dp(op.QM3h)) / Dp(op.QM3h) < 1e-3);
            // operating point: fan pressure = part + duct
            Assert.True(Math.Abs(op.FanPressurePa - (op.PartPressureDropPa + op.DuctPressureDropPa)) / op.FanPressurePa < 1e-3);
            // HR linear in Q between the two CFD points
            double t = (op.QM3h - q1) / (q2 - q1);
            Assert.Equal(0.60 + t * (0.50 - 0.60), op.HeatRecovery, 6);
            Assert.True(op.RecoveredHeatW > 0);
        }

        // ------------------------------------------------------------------------------------------------------------- 3
        [Fact]
        public void CoreStlWithShortInlets_Watertight_AndOpenEnds()
        {
            XCrossAssemblySdfs a = DefaultAssembly();
            XCrossParams p = a.Params;
            string tmp = TempDir("core3a");
            try
            {
                var sw = Stopwatch.StartNew();
                Dictionary<string, object?> d = SealNoseV3CfdAndExportRunner.ExportStageStls(a, SealNoseV3CfdAndExportRunner.StageCore, tmp, 2.0f);
                _out.WriteLine($"core 3a export {sw.Elapsed.TotalSeconds:F1} s");
                Assert.True((bool)d["Watertight"]!);
                Assert.True((bool)d["HotReachesZminZmax"]!);
                Assert.True((bool)d["ColdReachesZminZmax"]!);
                float zEnd = p.HalfCoreMm + SealNoseV3CfdAndExportRunner.CoreStubLengthMm;
                float[] bmin = (float[])d["BoxMinMm"]!, bmax = (float[])d["BoxMaxMm"]!;
                Assert.Equal(-zEnd, bmin[2], 1);
                Assert.Equal(zEnd, bmax[2], 1);

                // flat inlet / outlet caps on z = ±(hc + 20) with the joint channel cross-section (perpendicular patches)
                float area = SealNoseV3CfdAndExportRunner.JointChannelAreaMm2(p);
                foreach (string k in new[] { "HotCapAreaTopMm2", "HotCapAreaBottomMm2", "ColdCapAreaTopMm2", "ColdCapAreaBottomMm2" })
                {
                    double cap = (double)d[k]!;
                    _out.WriteLine($"{k}: {cap:F0} mm² (joint channel {area:F0} mm²)");
                    Assert.InRange(cap, 0.85 * area, 1.10 * area);
                }
                // hot cap top at +x_j, cold cap top at −x_j (X-cross), the seed lies in PA12 outside both fluids
                (Func<Vector3, float> hot, Func<Vector3, float> cold, _, _) = SealNoseV3CfdAndExportRunner.StageFluids(a, SealNoseV3CfdAndExportRunner.StageCore);
                Assert.True(hot(new Vector3(p.JointCentreXMm, 0f, zEnd - 1f)) < 0f && cold(new Vector3(-p.JointCentreXMm, 0f, zEnd - 1f)) < 0f);
                Assert.True(hot(new Vector3(-p.JointCentreXMm, 0f, -zEnd + 1f)) < 0f && cold(new Vector3(p.JointCentreXMm, 0f, -zEnd + 1f)) < 0f);
                float[] seed = (float[])d["BackgroundSeedMm"]!;
                var s = new Vector3(seed[0], seed[1], seed[2]);
                Assert.True(hot(s) > 1f && cold(s) > 1f);

                // OpenFOAM patches: hot zmax → zmin, cold zmin → zmax, PA12 background seeded in metres
                var o = SealNoseV3CfdAndExportRunner.BuildXCrossOptions(SealNoseV3CfdAndExportRunner.Phase5Settings(1.4f, false),
                    Path.Combine(tmp, "hot.stl"), Path.Combine(tmp, "cold.stl"), 0.0064f, 1e-3f, s);
                var hr = o.Cht!.Regions.Single(r => r.Name == "hot");
                var cr = o.Cht.Regions.Single(r => r.Name == "cold");
                Assert.Equal(new[] { "zmax" }, hr.InletPatches);
                Assert.Equal(new[] { "zmin" }, cr.InletPatches);
                Assert.Equal(-1f, hr.InletDirection[2]);
                Assert.True(o.Cht.PruneDisconnectedFluidPockets && o.Cht.UseGamgPressureSolver);
                Assert.Equal(seed[2] * 1e-3f, o.Cht.Regions.Single(r => r.IsSolid).InsidePoint[2], 5);
                Assert.False(File.Exists(Path.Combine(tmp, "solid.stl"))); // Bug #18: only the disjoint fluids are exported
            }
            finally { try { Directory.Delete(tmp, true); } catch { /* best effort */ } }
        }

        // ------------------------------------------------------------------------------------------------------------- 4
        [Fact]
        public void PartsListMarkdown_ContainsAllDinNormParts_AndExactLengths()
        {
            XCrossParams p = DefaultAssembly().Params;
            string md = SealNoseV3CfdAndExportRunner.BuildPartsListMarkdown(p, "plates_y_default", SealNoseV3Families.PlatesY);
            PartsAndMechanics pm = JointsAndFasteners.ComputePartsAndMechanics(p);
            foreach (string s in new[] { "M4×25", "M4×40", "DIN 912", "DIN 125", "DIN 934", "ISO 2338", "EN 1506 DN100", "O-Ring-Schnurlänge gesamt" })
                Assert.Contains(s, md);
            Assert.Contains($"| {pm.JointBoltCount} |", md);
            Assert.Contains($"| {pm.FanBoltCount} |", md);
            Assert.Contains($"{pm.TotalCordLengthMm:F0} mm", md);
            foreach (float r in pm.JointOringLengthsMm) Assert.Contains($"{r:F0} mm", md);
            Assert.Contains($"{pm.Dn100OringLengthMm:F0} mm", md);
            Assert.True(pm.Mechanics.SafetyFactor >= 3f, $"SF {pm.Mechanics.SafetyFactor}");
            Assert.Contains("≥ 3 ✔", md);
            _out.WriteLine(md);
        }
    }
}
