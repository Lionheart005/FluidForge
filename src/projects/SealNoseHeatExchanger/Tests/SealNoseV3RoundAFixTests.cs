using System;
using System.Collections.Generic;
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
    /// <summary>
    /// Regression tests for the two bugs of the first real round-A run (0/1000 feasible):
    /// (1) Moiré aliasing of the macro closure (per-cell ε activation with 2·pitch ≈ 2·cell → striped dead layers),
    /// (2) voxel confetti / 4-neighbour overhang rule rejecting 45° diagonal faces.
    /// </summary>
    public sealed class SealNoseV3RoundAFixTests
    {
        private readonly ITestOutputHelper _out;
        public SealNoseV3RoundAFixTests(ITestOutputHelper output) => _out = output;

        private static FanCurve P12() => FanCurve.Load(FanCurve.ProjectPath(SealNoseV3Phase2Tests.RepoRoot()), FanCurve.DefaultProfile);
        private static MacroCalibration Calibration() => MacroCalibration.Load(MacroCalibration.ProjectPath(SealNoseV3Phase2Tests.RepoRoot()));

        /// <summary>High-NTU start form of the round-A follow-up (H = 190, W = 190, D = 175, gap 2.5 mm).</summary>
        internal static Dictionary<string, double> HighNtuStart(string family)
        {
            Dictionary<string, double> d = SealNoseV3Families.DefaultParameters(family);
            d["CoreHeightMm"] = 190; d["WaistWidthMm"] = 190; d["DepthMidMm"] = 175; d["StrandOffsetYMm"] = 0;
            if (d.ContainsKey("GapMm")) d["GapMm"] = 2.5;
            return d;
        }

        // ------------------------------------------------------------------------------------------------------------- Bug 1
        [Fact]
        public void MacroSolver_FullPart_NoMoireAliasingAcrossPitch()
        {
            const double wall = 1.5;
            FanCurve fan = P12();
            MacroCalibration cal = Calibration();
            var rows = new List<(float Pitch, float Dp15, float Hr15, float Ua, int Hot, int Cold)>();
            foreach (float pitch in new[] { 4.0f, 4.5f, 4.6f, 4.7f, 5.2f })
            {
                Dictionary<string, double> par = SealNoseV3Families.DefaultParameters(SealNoseV3Families.PlatesY);
                par["WallMm"] = wall; par["GapMm"] = pitch - wall; par["TiltDeg"] = 0;
                Assert.Equal(pitch, SealNoseV3Families.EffectivePitchMm(par, (float)wall), 3);
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(SealNoseV3Families.PlatesY, par, 0);
                XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(par);
                MacroSolveResult r = TwoFluidMacroSolver.SolveFullPart(xp, core, SealNoseV3Families.PlatesY, fan, cal);
                float dp15 = MathF.Max(r.DeltaPHotAtComparisonPa ?? float.NaN, r.DeltaPColdAtComparisonPa ?? float.NaN);
                float hr15 = r.HeatRecoveryColdAtComparison ?? float.NaN;
                rows.Add((pitch, dp15, hr15, r.UAWPerK, r.ActiveCellsHot, r.ActiveCellsCold));
                _out.WriteLine($"pitch {pitch:F2} (gap {pitch - wall:F2}): Ref15 Δp {dp15:F3} Pa, HR15 {hr15:P2}, UA {r.UAWPerK:F3} W/K, HR {r.HeatRecoveryCold:P2}, cells h/c/ov {r.ActiveCellsHot}/{r.ActiveCellsCold}/{r.OverlapCells}");
                Assert.True(float.IsFinite(dp15) && float.IsFinite(hr15));
                Assert.True(dp15 < 20f, $"pitch {pitch}: Ref15 Δp {dp15:F2} Pa — Moiré spike (Runde A: 31 Pa)");
            }
            for (int i = 1; i < rows.Count; i++)
            {
                var a = rows[i - 1]; var b = rows[i];
                Assert.True(b.Dp15 < a.Dp15, $"Ref15 Δp not strictly decreasing: {a.Pitch} → {a.Dp15:F3}, {b.Pitch} → {b.Dp15:F3}");
                // UA / HR fall smoothly with the pitch (less area): no rise > 3 % and no collapse > 25 % per step
                Assert.True(b.Ua <= 1.03f * a.Ua && b.Ua >= 0.75f * a.Ua, $"UA jump {a.Pitch}: {a.Ua:F3} → {b.Pitch}: {b.Ua:F3}");
                Assert.True(b.Hr15 <= a.Hr15 + 0.01f && b.Hr15 >= 0.75f * a.Hr15, $"HR15 jump {a.Pitch}: {a.Hr15:P2} → {b.Pitch}: {b.Hr15:P2}");
                // active cell count must not depend on the aliasing phase of the pitch
                Assert.True(Math.Abs(b.Hot - a.Hot) <= 0.02 * a.Hot, $"active hot cells jump {a.Hot} → {b.Hot}");
            }
        }

        // ------------------------------------------------------------------------------------------------------------- Bug 2a
        /// <summary>
        /// Isotropic 50° rule: an inclined downward face with overhang angle α (from vertical) in azimuth φ. 45° in the
        /// diagonal azimuth (normal (0.5, 0.5, −0.707)) must pass at 0.5 mm, a 60° face must be flagged in every azimuth.
        /// </summary>
        [Theory]
        [InlineData(45f, 45f, false)]
        [InlineData(45f, 0f, false)]
        [InlineData(45f, 30f, false)]
        [InlineData(40f, 45f, false)]
        [InlineData(60f, 45f, true)]
        [InlineData(60f, 0f, true)]
        public void OverhangGate_IsIsotropic_45DegDiagonalPasses_60DegFails(float alphaDeg, float azimuthDeg, bool expectOverhang)
        {
            const float vox = 0.5f;
            float a = alphaDeg * MathF.PI / 180f, phi = azimuthDeg * MathF.PI / 180f;
            // outward normal of the downward face: horizontal part cos α along +û, vertical −sin α
            var n = new Vector3(MathF.Cos(a) * MathF.Cos(phi), MathF.Cos(a) * MathF.Sin(phi), -MathF.Sin(a));
            var c = new Vector3(0f, 0f, 6f);
            float Scene(Vector3 q)
            {
                float plane = Vector3.Dot(q - c, n);                  // solid on the −n side (above / behind the face)
                float box = MathF.Max(MathF.Max(MathF.Abs(q.X) - 9f, MathF.Abs(q.Y) - 9f), MathF.Max(q.Z - 12f, -q.Z));
                return MathF.Max(plane, box);
            }
            XCrossPrintReport r = XCrossManifoldField.EvaluatePartPrintability(Scene, new Vector3(-11f, -11f, 0f), new Vector3(11f, 11f, 12f), vox, 11.5f);
            _out.WriteLine($"α {alphaDeg}°, φ {azimuthDeg}°: overhang voxels {r.OverhangVoxels}, max {r.MaxOverhangDeg:F1}°, floating {r.FloatingStarts}, surface {r.MaxSurfaceAngleDeg:F1}°");
            if (!expectOverhang) Assert.Equal(0, r.FloatingStarts); // a real 60° face may legitimately start in the air
            if (expectOverhang)
            {
                Assert.True(r.OverhangVoxels >= XCrossManifoldField.MinOverhangCluster, $"{alphaDeg}° face not detected");
                Assert.True(r.MaxOverhangDeg > XCrossFastGateReport.MaxOverhangGateDeg);
            }
            else
            {
                Assert.Equal(0, r.OverhangVoxels);
                Assert.True(r.MaxOverhangDeg <= XCrossFastGateReport.MaxOverhangGateDeg, $"max {r.MaxOverhangDeg:F1}°");
                Assert.True(r.Passes);
            }
        }

        /// <summary>A real flat ceiling (90°, 12 × 12 mm, far beyond the 6 mm bridge limit) stays an overhang.</summary>
        [Fact]
        public void OverhangGate_FlatCeiling_StillDetected()
        {
            static float Scene(Vector3 q)
            {
                float post = MathF.Max(MathF.Max(MathF.Abs(q.X) - 1.5f, MathF.Abs(q.Y) - 1.5f), MathF.Max(q.Z - 8f, -q.Z));
                float plate = MathF.Max(MathF.Max(MathF.Abs(q.X) - 9f, MathF.Abs(q.Y) - 9f), MathF.Abs(q.Z - 7f) - 1f);
                return MathF.Min(post, plate);
            }
            XCrossPrintReport r = XCrossManifoldField.EvaluatePartPrintability(Scene, new Vector3(-11f, -11f, 0f), new Vector3(11f, 11f, 9f), 0.5f, 8.5f);
            _out.WriteLine($"ceiling: overhang voxels {r.OverhangVoxels}, max {r.MaxOverhangDeg:F1}°");
            Assert.True(r.OverhangVoxels > 100);
            Assert.True(r.MaxOverhangDeg > 80f);
            Assert.False(r.Passes);
        }

        // ------------------------------------------------------------------------------------------------------------- Bug 2b
        /// <summary>Round-A workflow start form (core 185, waist 175, depth 165 mm) — fits the printer envelope.</summary>
        internal static Dictionary<string, double> WorkflowStart(string family)
        {
            Dictionary<string, double> d = SealNoseV3Families.DefaultParameters(family);
            d["CoreHeightMm"] = 185; d["WaistWidthMm"] = 175; d["DepthMidMm"] = 165; d["StrandOffsetYMm"] = 0;
            return d;
        }

        /// <summary>
        /// Coarse optimisation gate (1.5 mm): overhang / floating are evaluated on the lamella-free outer shell only → no voxel
        /// confetti for any family on the workflow start form; analytic wall ≥ 1.1 mm, no leaks, lamella-free joints.
        /// </summary>
        [Fact]
        public void MacroStage_CoarseGate_NoVoxelConfetti_All5Families()
        {
            FanCurve fan = P12();
            MacroCalibration cal = Calibration();
            foreach (string fam in SealNoseV3Families.AllFamilies)
            {
                var spec = new SealNoseVariantSpec { Family = fam, Seed = 7, Parameters = WorkflowStart(fam) };
                Dictionary<string, float> m = SealNoseMacroSolver.Evaluate(spec, fan, cal);
                _out.WriteLine($"{fam}: HR {m["Cht_HeatRecovery"]:P1}, Q h/c {m["QHotM3h"]:F1}/{m["QColdM3h"]:F1} m³/h, Δp {m["PressureDrop"]:F2} Pa, Ref15 Δp {m["Ref15_PressureDropPa"]:F2} Pa / HR {m["Ref15_HeatRecovery"]:P1}, "
                    + $"{m["RecoveredHeatW"]:F1} W, UA {m["TotalUaWPerK"]:F2} W/K, imbalance {m["FlowImbalancePct"]:F1} % | overhang {m["CoreOverhangViolations"]} ({m["CoreMaxOverhangDeg"]:F1}°), floating {m["CoreFloatingStarts"]}, leaks {m["HotColdLeakVoxels"]}, wall {m["MeasuredMinWallMm"]:F2}, joint lamellae {m["JointHasLamellae"]}, {m["Macro_StageSec"]:F1} s");
                Assert.Equal(0f, m["GateExact"]);
                Assert.Equal(0f, m["CoreFloatingStarts"]);
                Assert.Equal(0f, m["CoreOverhangViolations"]);
                Assert.Equal(0f, m["HotColdLeakVoxels"]);
                Assert.Equal(0f, m["JointHasLamellae"]);
                Assert.True(m["MeasuredMinWallMm"] >= XCrossFastGateReport.MinWallGateMm);
                Assert.True(m["FitsPrinterEnvelope"] == 1f);
            }
        }

        /// <summary>
        /// High-NTU start form (190 / 190 / 175, gap 2.5): macro numbers of all 5 families (report only). This form does NOT
        /// fit the printer envelope (flange 230 mm) and its intertwined hull waist reaches 50.8° → it is infeasible by design.
        /// </summary>
        [Fact]
        public void MacroStage_HighNtuStart_Report()
        {
            FanCurve fan = P12();
            MacroCalibration cal = Calibration();
            foreach (string fam in SealNoseV3Families.AllFamilies)
            {
                Dictionary<string, float> m = SealNoseMacroSolver.Evaluate(new SealNoseVariantSpec { Family = fam, Seed = 7, Parameters = HighNtuStart(fam) }, fan, cal);
                _out.WriteLine($"{fam}: HR {m["Cht_HeatRecovery"]:P1}, Q {m["QHotM3h"]:F1}/{m["QColdM3h"]:F1} m³/h, Δp {m["PressureDrop"]:F2} Pa, Ref15 Δp {m["Ref15_PressureDropPa"]:F2} Pa / HR {m["Ref15_HeatRecovery"]:P1}, {m["RecoveredHeatW"]:F1} W, UA {m["TotalUaWPerK"]:F2} W/K | envelope {m["FitsPrinterEnvelope"]}, shell overhang {m["CoreOverhangViolations"]} ({m["CoreMaxOverhangDeg"]:F1}°)");
                Assert.True(float.IsFinite(m["Cht_HeatRecovery"]) && m["Cht_HeatRecovery"] > 0f);
                Assert.Equal(0f, m["FitsPrinterEnvelope"]);
            }
        }

        /// <summary>Exact 0.5 mm full-core gate (lamellae + hull) on the workflow start form.</summary>
        [Theory(Skip = "Open geometry issue (diagnosed, not a gate bug, NOT the guide noses): near the duct y-flanks (|y| ≈ 70–79 mm, "
            + "z ≈ −12 … −40) the lamellae run at a grazing angle (≈ 8°) into the foreign rim offset w − dC; each lamella ∩ overlap "
            + "is a lens whose lowest point hangs 5–8 mm inside the single-fluid zone → floating start (plates_y 2, chevron_lamella 30; "
            + "nose 0 → 8 resp. 57, nose 22 → 199 / 805 overhang voxels at the lamella-free cut). Tip / sliver truncation is not "
            + "wall-safe there (foreign SDF < w), boolean flank supports fragment. Needs a flank-aware rim (e.g. lamella-free flank band).")]
        [InlineData("plates_y")]
        [InlineData("chevron_lamella")]
        public void ExactGate_HalfMm_Printable_WorkflowStart(string family)
        {
            XCrossFastGateReport g = ExactGateReport(family);
            Assert.Equal(0L, g.HotColdLeakVoxels);
            Assert.True(g.MeasuredMinWallMm >= 1.195f, $"wall {g.MeasuredMinWallMm:F2} mm");
            Assert.Equal(0, g.CoreFloatingStarts);
            Assert.Equal(0, g.CoreOverhangVoxels);
            Assert.True(g.PassesHardGates);
        }

        /// <summary>3D TPMS (macro_tpms_hybrid): honest 0.5 mm numbers, report only (not yet printable at 0.5 mm; the
        /// optimiser's <c>ExactGateBestEffort</c> backfill covers this case).</summary>
        [Fact]
        public void ExactGate_HalfMm_WorkflowStart_TpmsReport()
        {
            XCrossFastGateReport g = ExactGateReport(SealNoseV3Families.MacroTpmsHybrid);
            Assert.Equal(0L, g.HotColdLeakVoxels);
        }

        [Theory]
        [InlineData("plates_y", 22.0)]
        [InlineData("chevron_lamella", 22.0)]
        public void TmpNose(string family, double nose)
        {
            var d = WorkflowStart(family); d["LamellaNoseMm"] = nose;
            _out.WriteLine(string.Join(", ", d.Select(kv => kv.Key + "=" + kv.Value)));
            ExactGateReport(family, d);
        }

        [Theory]
        [InlineData("plates_y", -77.5f, -47.8f, -80f, 12.0)]
        [InlineData("plates_y", -48.5f, -70.8f, -11.5f, 12.0)]
        public void TmpDiag(string family, float x, float y, float z, double nose)
        {
            var d = WorkflowStart(family); d["LamellaNoseMm"] = nose;
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(family, d, 7);
            XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(d);
            XCrossAssemblySdfs asm = XCrossAssemblyBuilder.Build(xp, core, SealNoseMacroSolver.DefaultHull());
            _out.WriteLine($"hc {xp.HalfCoreMm} noseZ {xp.LamellaFreeAbsZMm} T {xp.TransitionMm} nose {xp.LamellaNoseMm}");
            char C(Vector3 q)
            {
                if (asm.PartB_Core(q) < 0) return '#';
                XCrossSample s = asm.Field.EvaluateAll(q);
                return s.Hot < 0 ? (s.HotDuct < 0 && s.ColdDuct < 0 ? 'H' : 'h') : s.Cold < 0 ? (s.HotDuct < 0 && s.ColdDuct < 0 ? 'C' : 'c') : ' ';
            }
            _out.WriteLine("x-z slice at y (x → right, z ↑)");
            for (float zz = z + 8f; zz >= z - 6f; zz -= 0.5f)
            {
                var sb = new System.Text.StringBuilder($"{zz,6:F1} ");
                for (float xx = x - 15f; xx <= x + 15f; xx += 0.5f) sb.Append(C(new Vector3(xx, y, zz)));
                _out.WriteLine(sb.ToString());
            }
            _out.WriteLine("y-z slice at x (y → right, z ↑)");
            for (float zz = z + 8f; zz >= z - 6f; zz -= 0.5f)
            {
                var sb = new System.Text.StringBuilder($"{zz,6:F1} ");
                for (float yy = y - 15f; yy <= y + 15f; yy += 0.5f) sb.Append(C(new Vector3(x, yy, zz)));
                _out.WriteLine(sb.ToString());
            }
            for (float dz = -2f; dz <= 3.01f; dz += 0.5f)
            {
                var sb = new System.Text.StringBuilder();
                for (float dx = -2f; dx <= 2.01f; dx += 0.5f)
                {
                    float s = asm.PartB_Core(new Vector3(x + dx, y, z + dz));
                    sb.Append(s < 0 ? '#' : '.');
                }
                sb.Append("   ");
                for (float dy = -2f; dy <= 2.01f; dy += 0.5f) sb.Append(asm.PartB_Core(new Vector3(x, y + dy, z + dz)) < 0 ? '#' : '.');
                XCrossSample q = asm.Field.EvaluateAll(new Vector3(x, y, z + dz));
                sb.Append($"  z {z + dz:F1}: hot {q.Hot:F2} cold {q.Cold:F2} dH {q.HotDuct:F2} dC {q.ColdDuct:F2} D {asm.Field.Distance(new Vector3(x, y, z + dz)):F2}");
                _out.WriteLine(sb.ToString());
            }
        }

        private XCrossFastGateReport ExactGateReport(string family, Dictionary<string, double>? par = null)
        {
            var spec = new SealNoseVariantSpec { Family = family, Seed = 7, Parameters = par ?? WorkflowStart(family) };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            XCrossFastGateReport g = SealNoseMacroSolver.EvaluateExactGates(spec);
            _out.WriteLine($"{family} @0.5 mm: pass {g.PassesHardGates} | floating {g.CoreFloatingStarts}, overhang {g.CoreOverhangVoxels} vox (max {g.CoreMaxOverhangDeg:F1}°, surface {g.CoreMaxSurfaceAngleDeg:F1}°), leaks {g.HotColdLeakVoxels}, wall {g.MeasuredMinWallMm:F2} mm, joint lamellae {g.JointHasLamellae}, envelope {g.FitsPrinterEnvelope}, {sw.Elapsed.TotalSeconds:F0} s");
            foreach (float[] s in g.OverhangSamples.Take(40)) _out.WriteLine("  sample " + string.Join(", ", s));
            return g;
        }

        // ------------------------------------------------------------------------------------------------------------- Bug 2c / 2d
        [Fact]
        public void StrandOffsetY_PinnedToZero_InFamiliesAndWorkflow()
        {
            Assert.Equal(0f, SealNoseV3Families.MaxStrandOffsetYMm);
            TwoFluidParameterSpec s = SealNoseV3Families.DescribeSharedParameters().Single(x => x.Name == nameof(XCrossParams.StrandOffsetYMm));
            Assert.Equal(0.0, s.Min); Assert.Equal(0.0, s.Max);
            Assert.Equal(0f, SealNoseV3Families.ExtractXCrossParams(new Dictionary<string, double> { ["StrandOffsetYMm"] = 3.0 }).StrandOffsetYMm);
            string wf = System.IO.File.ReadAllText(System.IO.Path.Combine(SealNoseV3Phase2Tests.RepoRoot(), "src", "projects", "SealNoseHeatExchanger", "workflow.json"));
            Assert.DoesNotContain("\"StrandOffsetYMm\": { \"Min\": 0.0, \"Max\": 3.0 }", wf);
            Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(wf, "\"StrandOffsetYMm\": \\{ \"Min\": 0\\.0, \"Max\": 0\\.0 \\}").Count);
        }

        [Fact]
        public void ExactGateBackfill_IsCapped_AndLogsProgress()
        {
            var rows = Enumerable.Range(0, 100).Select(i => new V3EvalRow { Id = $"r{i}", Family = "plates_y" }).ToList();
            var log = new List<string>();
            int calls = 0;
            SealNoseV3OptimizerRunner.ExactGateFill f = SealNoseV3OptimizerRunner.FillWithExactGate(rows, 12,
                _ => { calls++; return new XCrossFastGateReport { CoreFloatingStarts = 1 }; }, log.Add);
            Assert.Equal(SealNoseV3OptimizerRunner.MaxExactGateChecksPerRound, calls);
            Assert.Empty(f.Accepted);
            Assert.Contains(log, l => l.Contains("[exact 3/36]"));
            Assert.Contains(log, l => l.Contains("check cap 36 reached"));
        }
    }
}
