using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>
    /// Phase 2A/2B of SealNose V3: V3 families, monotone warps, two-fluid macro model, fan curves (plan §6.1); custom
    /// solver stage <c>SealNoseMacro</c>, workflow wiring and the V2 slice anchor (Phase 2B).
    /// </summary>
    public sealed class SealNoseV3Phase2Tests
    {
        private readonly ITestOutputHelper _out;
        public SealNoseV3Phase2Tests(ITestOutputHelper output) => _out = output;

        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

        internal static string RepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir, "FluidForge.sln"))) return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("FluidForge.sln not found above AppContext.BaseDirectory.");
        }

        private static FanCurve P12() => FanCurve.Load(FanCurve.ProjectPath(RepoRoot()), FanCurve.DefaultProfile);
        private static MacroCalibration Calibration() => MacroCalibration.Load(MacroCalibration.ProjectPath(RepoRoot()));

        // ------------------------------------------------------------------------------------------------------------- 1
        [Fact]
        public void MacroSolver_DarcyChannel_MatchesAnalyticalPoiseuille()
        {
            const float pitch = 6f, wall = 1.2f;
            var par = new Dictionary<string, double> { ["PitchMm"] = pitch, ["TiltDeg"] = 0, ["WallMm"] = wall };
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(SealNoseV3Families.PlatesY, par, 0);
            // laminar closure: CK = 2 (exact plates), no Forchheimer
            MacroCalibration cal = MacroCalibration.Builtin().With(SealNoseV3Families.PlatesY, new FamilyClosureParams { CK = 2.0, CC = 0.0, CNu = 1.0 });
            var spec = new MacroSliceSpec
            {
                SizeMm = new Vector3(120f, 24f, 20f), OriginMm = new Vector3(0f, -15f, 0f), // walls at y = −12, −6, 0, 6 all inside
                HotDirection = Vector3.UnitX, ColdDirection = -Vector3.UnitX, WallMm = wall,
                HotVelocityMs = 0.05f, ColdVelocityMs = 0.05f, CellMm = 4f
            };
            MacroSliceResult r = TwoFluidMacroSolver.SolveSlice(core, SealNoseV3Families.PlatesY, cal, spec);
            _out.WriteLine(JsonSerializer.Serialize(r, Indented));
            double g = (pitch - wall) * 1e-3, w = 0.020, l = 0.120;
            foreach ((float qm3h, float dp, string name) in new[] { (r.QHotM3h, r.DeltaPHotPa, "hot"), (r.QColdM3h, r.DeltaPColdPa, "cold") })
            {
                double q = qm3h / 3600.0;
                double ana = 12.0 * MacroAir.Mu * l * q / (2 * w * g * g * g); // 2 gaps of each fluid in the 24 mm stack
                double err = Math.Abs(dp - ana) / ana;
                _out.WriteLine($"{name}: Q {qm3h:F4} m³/h, Δp macro {dp:F4} Pa, Poiseuille {ana:F4} Pa, error {100 * err:F3} %");
                Assert.True(err <= 0.02, $"{name}: Darcy channel error {100 * err:F2} % > 2 %");
            }
            Assert.Equal(1f, r.MeanClosure.M.Y, 3);
            Assert.True(r.PermeabilityHotM2.Y <= 1.01e-4f * r.PermeabilityHotM2.X, "plates_y: K_y must be ≈ 1e-4·K_x");
            Assert.Equal(r.PermeabilityHotM2.X, r.PermeabilityHotM2.Z, 6);
        }

        // ------------------------------------------------------------------------------------------------------------- 2
        [Fact]
        public void MacroSolver_CounterflowBox_MatchesAnalyticalEpsilonNtu()
        {
            foreach ((double ntu, double cr) in new[] { (2.0, 0.7), (1.0, 1.0), (3.0, 0.4) })
            {
                MacroBoxResult r = TwoFluidMacroSolver.SolveCounterflowBox(60, ntu, cr);
                double errPp = 100 * Math.Abs(r.Effectiveness - r.AnalyticEffectiveness);
                _out.WriteLine($"counterflow NTU {ntu}, Cr {r.CapacityRatio:F3}: ε macro {r.Effectiveness:F4}, analytic {r.AnalyticEffectiveness:F4}, error {errPp:F2} pp, EB {r.EnergyBalanceErrorPct:E2} %");
                Assert.True(errPp <= 3.0, $"counterflow error {errPp:F2} pp");
                Assert.True(r.EnergyBalanceErrorPct <= 0.5, $"EB {r.EnergyBalanceErrorPct} %");
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 3
        [Fact]
        public void MacroSolver_CrossflowBox_MatchesAnalyticalEpsilonNtu()
        {
            // sanity of the Mason series against tabulated Kays & London values (NTU 1, Cr 1: 0.4764; NTU 2, Cr 0.5: 0.7172)
            Assert.Equal(0.4764, TwoFluidMacroSolver.CrossflowUnmixedEffectiveness(1.0, 1.0), 3);
            foreach ((double ntu, double cr) in new[] { (2.0, 0.7), (1.0, 1.0), (3.0, 0.5) })
            {
                MacroBoxResult r = TwoFluidMacroSolver.SolveCrossflowBox(40, ntu, cr);
                double errPp = 100 * Math.Abs(r.Effectiveness - r.AnalyticEffectiveness);
                _out.WriteLine($"crossflow NTU {ntu}, Cr {r.CapacityRatio:F3}: ε macro {r.Effectiveness:F4}, analytic {r.AnalyticEffectiveness:F4}, error {errPp:F2} pp, EB {r.EnergyBalanceErrorPct:E2} %");
                Assert.True(errPp <= 3.0, $"crossflow error {errPp:F2} pp");
                Assert.True(r.EnergyBalanceErrorPct <= 0.5, $"EB {r.EnergyBalanceErrorPct} %");
            }
        }

        // ------------------------------------------------------------------------------------------------------------- 4
        [Fact]
        public void MacroSolver_SymmetricFullPart_HotColdSymmetry_AndEnergyBalance()
        {
            XCrossParams p = XCrossParams.Default; // symmetric ducts, strand offset 0, head = foot height
            Assert.True(p.SymmetricDucts);
            ITwoFluidField core = SealNoseV3Families.Plates(6f, 0f); // odd in y → hot ↔ cold under (x, y, z) → (−x, −y, z)
            MacroSolveResult r = TwoFluidMacroSolver.SolveFullPart(p, core, SealNoseV3Families.PlatesY, P12(), Calibration(),
                new MacroSolverOptions { ConstantDensity = true });
            _out.WriteLine(JsonSerializer.Serialize(r, Indented));
            float dp = 0.5f * (r.DeltaPHotPa + r.DeltaPColdPa), q = 0.5f * (r.QHotM3h + r.QColdM3h);
            Assert.True(MathF.Abs(r.DeltaPHotPa - r.DeltaPColdPa) / dp < 0.01f, $"Δp asymmetry {r.DeltaPHotPa} vs {r.DeltaPColdPa}");
            Assert.True(MathF.Abs(r.QHotM3h - r.QColdM3h) / q < 0.01f, $"Q asymmetry {r.QHotM3h} vs {r.QColdM3h}");
            Assert.True(r.EnergyBalanceErrorPct <= 0.5f, $"EB {r.EnergyBalanceErrorPct} %");
            Assert.Equal(r.ActiveCellsHot, r.ActiveCellsCold);
            Assert.True(r.RecoveredHeatW > 0f && r.HeatRecoveryCold > 0f && r.HeatRecoveryCold < 1f);
        }

        // ------------------------------------------------------------------------------------------------------------- 5
        [Fact]
        public void MacroSolver_All5Families_FastRuntime_AndPhysicalOutputs()
        {
            FanCurve fan = P12();
            MacroCalibration cal = Calibration();
            var rows = new List<object>();
            // warm-up (JIT) on a tiny box so the first family is not charged for it
            TwoFluidMacroSolver.SolveCounterflowBox(8, 1.0, 1.0);
            foreach (string fam in SealNoseV3Families.AllFamilies)
            {
                Dictionary<string, double> par = SealNoseV3Families.DefaultParameters(fam);
                var sw = Stopwatch.StartNew();
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(fam, par, 7);
                XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(par);
                MacroSolveResult r = TwoFluidMacroSolver.SolveFullPart(xp, core, fam, fan, cal);
                double t = sw.Elapsed.TotalSeconds;
                _out.WriteLine($"{fam}: {t:F2} s | Q h/c {r.QHotM3h:F1}/{r.QColdM3h:F1} m³/h | Δp h/c {r.DeltaPHotPa:F2}/{r.DeltaPColdPa:F2} Pa | HR c/h {r.HeatRecoveryCold:P1}/{r.HeatRecoveryHot:P1} | {r.RecoveredHeatW:F1} W | EB {r.EnergyBalanceErrorPct:E2} % | stall {r.InFanStallZone} | HR@15 {r.HeatRecoveryColdAtComparison:P1}, Δp@15 {r.DeltaPHotAtComparisonPa:F2} Pa | cells h/c/ov {r.ActiveCellsHot}/{r.ActiveCellsCold}/{r.OverlapCells} | A {r.ExchangeAreaM2:F3} m², UA {r.UAWPerK:F2} W/K, NTU {r.NtuMin:F3} | t closure/flow/heat {r.ClosureSec:F2}/{r.FlowSec:F2}/{r.HeatSec:F2} s | PCG {r.PcgIterations}, BiCGStab {r.BiCgStabIterations}");
                rows.Add(new { Family = fam, Seconds = t, r.QHotM3h, r.QColdM3h, r.DeltaPHotPa, r.DeltaPColdPa, r.HeatRecoveryCold, r.HeatRecoveryHot, r.RecoveredHeatW, r.EnergyBalanceErrorPct, r.InFanStallZone, r.HeatRecoveryColdAtComparison, r.DeltaPHotAtComparisonPa });
                Assert.True(t <= 10.0, $"{fam}: {t:F2} s > 10 s");
                foreach (float v in new[] { r.QHotM3h, r.QColdM3h, r.DeltaPHotPa, r.DeltaPColdPa, r.HeatRecoveryCold, r.HeatRecoveryHot, r.RecoveredHeatW })
                    Assert.True(float.IsFinite(v), $"{fam}: non-finite output");
                Assert.InRange(r.QHotM3h, 1f, fan.FreeAirFlowM3h);
                Assert.InRange(r.QColdM3h, 1f, fan.FreeAirFlowM3h);
                Assert.InRange(r.DeltaPHotPa, 0.01f, fan.ShutoffPressurePa);
                Assert.InRange(r.DeltaPColdPa, 0.01f, fan.ShutoffPressurePa);
                Assert.InRange(r.HeatRecoveryCold, 0.001f, 0.999f);
                Assert.InRange(r.HeatRecoveryHot, 0.001f, 0.999f);
                Assert.True(r.RecoveredHeatW > 0f);
                Assert.True(r.EnergyBalanceErrorPct <= 0.5f, $"{fam}: EB {r.EnergyBalanceErrorPct} %");
                // operating point consistency: fan pressure = part + duct loss
                Assert.True(MathF.Abs(r.FanPressureHotPa - r.DeltaPHotPa - r.DuctLossHotPa) < 0.05f * r.FanPressureHotPa + 0.05f, $"{fam}: hot operating point off the fan curve");
            }
            _out.WriteLine(JsonSerializer.Serialize(rows, Indented));
        }

        // ------------------------------------------------------------------------------------------------------------- 6
        [Fact]
        public void FanCurve_Monotonic_UniqueOperatingPoint_AndStallDetection()
        {
            IReadOnlyDictionary<string, FanCurve> all = FanCurve.LoadAll(FanCurve.ProjectPath(RepoRoot()));
            Assert.Contains("arctic_p12_pwm_pst", all.Keys);
            Assert.Contains("arctic_p12_cybenetics", all.Keys);
            Assert.Contains("noctua_nf_a12x25_pwm", all.Keys);
            Assert.Contains("linear_p12_start", all.Keys);
            Assert.Equal(17.26f, all["arctic_p12_cybenetics"].ShutoffPressurePa, 2);
            Assert.Equal(88.6f, all["arctic_p12_cybenetics"].FreeAirFlowM3h, 1);
            Assert.Equal(22.95f, all["noctua_nf_a12x25_pwm"].ShutoffPressurePa, 2);
            Assert.Equal(102.1f, all["noctua_nf_a12x25_pwm"].FreeAirFlowM3h, 1);
            Assert.Equal(21.57f, all["arctic_p12_pwm_pst"].EvaluatePressurePa(0f), 2);
            Assert.Equal(12.2f, all["arctic_p12_pwm_pst"].EvaluatePressurePa(45f), 2);

            Func<float, float>[] systems =
            {
                q => 0.0035f * q * q + 0.05f * q,   // typical part
                q => 0.02f * q * q,                 // steep (into the stall zone)
                q => 0.0005f * q * q,               // very open
                q => 0.25f * q                      // linear
            };
            foreach ((string name, FanCurve f) in all)
            {
                float prev = float.MaxValue;
                for (float q = 0f; q <= f.FreeAirFlowM3h; q += 0.05f)
                {
                    float pq = f.EvaluatePressurePa(q);
                    Assert.True(pq < prev, $"{name}: not strictly decreasing at Q = {q}");
                    prev = pq;
                }
                Assert.True(MathF.Abs(f.EvaluatePressurePa(f.FreeAirFlowM3h)) < 1e-3f);
                foreach (Func<float, float> sys in systems)
                    foreach (bool constant in new[] { false, true })
                    {
                        FanOperatingPoint op = f.SolveOperatingPoint(sys, 3f, constant);
                        float G(float q) => f.EvaluatePressurePa(q) - sys(q) - FanCurve.DuctLossPa(q, 3f, constant);
                        int changes = 0;
                        float gPrev = G(0.01f);
                        for (float q = 0.02f; q <= f.FreeAirFlowM3h; q += 0.01f)
                        {
                            float gq = G(q);
                            if (MathF.Sign(gq) != MathF.Sign(gPrev) && gq != 0f) changes++;
                            gPrev = gq;
                        }
                        Assert.Equal(1, changes); // unique physical operating point
                        Assert.True(MathF.Abs(G(op.QM3h)) < 0.01f, $"{name}: residual {G(op.QM3h)} at {op.QM3h}");
                        Assert.Equal(f.EvaluatePressurePa(op.QM3h), op.FanPressurePa, 3);
                        Assert.Equal(op.FanPressurePa, op.PartPressureDropPa + op.DuctPressureDropPa, 1);
                        Assert.Equal(f.IsInStallZone(op.QM3h), op.InStallZone);
                    }
            }
            FanCurve p12 = all["arctic_p12_pwm_pst"];
            Assert.True(p12.IsInStallZone(10f) && p12.IsInStallZone(30f) && p12.IsInStallZone(35.9f));
            Assert.False(p12.IsInStallZone(40f) || p12.IsInStallZone(60f) || p12.IsInStallZone(90f));
            FanOperatingPoint steep = p12.SolveOperatingPoint(q => 0.02f * q * q);
            Assert.True(steep.InStallZone, $"steep system must land in the stall knee (Q = {steep.QM3h})");
            FanCurve lin = all["linear_p12_start"];
            for (float q = 1f; q < lin.FreeAirFlowM3h; q += 1f) Assert.False(lin.IsInStallZone(q));
            Assert.Equal(0f, lin.EvaluatePressurePa(95.7f), 3);
            Assert.Equal(21.57f * 0.5f, lin.EvaluatePressurePa(0.5f * 95.7f), 2);
            Assert.Equal(3f, FanCurve.DuctLossPa(25f, 3f, false), 4);
            Assert.Equal(12f, FanCurve.DuctLossPa(50f, 3f, false), 4);
            Assert.Equal(3f, FanCurve.DuctLossPa(50f, 3f, true), 4);
        }

        // ------------------------------------------------------------------------------------------------------------- 7
        [Fact]
        public void MonotoneAxisWarp_StrictlyMonotone_AndConstantWallThickness()
        {
            XCrossParams p = XCrossParams.Default;
            (Vector3 bMin, Vector3 bMax) = SealNoseV3Families.CoreBounds(p);
            ITwoFluidField plates = SealNoseV3Families.Plates(6f, 0f);
            var warp = new MonotoneAxisWarp(plates, new[] { 0.6f, 1.8f, 0.9f }, new[] { 0.6f, 1.8f }, new[] { 1.8f, 0.6f, 1.2f, 0.7f }, bMin, bMax);

            // strict monotonicity + dX/dx = s ∈ [0.6, 1.8], also outside the box
            for (int axis = 0; axis < 3; axis++)
            {
                float lo = (axis == 0 ? bMin.X : axis == 1 ? bMin.Y : bMin.Z) - 30f, hi = (axis == 0 ? bMax.X : axis == 1 ? bMax.Y : bMax.Z) + 30f;
                float prev = float.NegativeInfinity;
                for (float u = lo; u <= hi; u += 0.05f)
                {
                    Vector3 q = axis == 0 ? new(u, 0, 0) : axis == 1 ? new(0, u, 0) : new(0, 0, u);
                    float m = axis == 0 ? warp.Map(q).X : axis == 1 ? warp.Map(q).Y : warp.Map(q).Z;
                    Assert.True(m > prev, $"axis {axis}: not strictly monotone at {u}");
                    prev = m;
                    float s = axis == 0 ? warp.Density(q).X : axis == 1 ? warp.Density(q).Y : warp.Density(q).Z;
                    Assert.InRange(s, MonotoneAxisWarp.MinDensity, MonotoneAxisWarp.MaxDensity);
                    const float e = 0.01f;
                    Vector3 dq = axis == 0 ? new(e, 0, 0) : axis == 1 ? new(0, e, 0) : new(0, 0, e);
                    Vector3 d = (warp.Map(q + dq) - warp.Map(q - dq)) / (2 * e);
                    float num = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
                    Assert.True(MathF.Abs(num - s) < 0.02f, $"axis {axis}: dX/dx {num} ≠ s {s} at {u}");
                }
            }

            // wall thickness through the manifold (single normalisation) at x = 0, z = 0 (both ducts overlap, rim bias = 0):
            // fine region (s ≈ 1.5) and coarse region (s ≈ 0.9) vs the unwarped reference
            static List<(float Start, float Width)> Walls(XCrossManifoldField f, float y0, float y1)
            {
                var walls = new List<(float, float)>();
                float start = float.NaN;
                for (float y = y0; y <= y1; y += 0.002f)
                {
                    (float h, float c) = f.EvaluateFluids(new Vector3(0f, y, 0f));
                    bool solid = h >= 0f && c >= 0f;
                    if (solid && float.IsNaN(start)) start = y;
                    if (!solid && !float.IsNaN(start)) { if (start > y0 + 0.01f) walls.Add((start, y - start)); start = float.NaN; } // skip a wall cut by the scan start
                }
                return walls;
            }
            var reference = new XCrossManifoldField(plates, p);
            var warped = new XCrossManifoldField(warp, p);
            float refW = Walls(reference, -50f, 50f).Average(w => w.Width);
            List<(float Start, float Width)> coarse = Walls(warped, -50f, -10f), fine = Walls(warped, 10f, 50f);
            float pitchCoarse = (coarse[^1].Start - coarse[0].Start) / (coarse.Count - 1);
            float pitchFine = (fine[^1].Start - fine[0].Start) / (fine.Count - 1);
            _out.WriteLine($"reference wall {refW:F4} mm; warped coarse pitch {pitchCoarse:F2} mm (walls {string.Join(", ", coarse.Select(w => w.Width.ToString("F3")))}), fine pitch {pitchFine:F2} mm (walls {string.Join(", ", fine.Select(w => w.Width.ToString("F3")))})");
            Assert.True(pitchCoarse > 1.4f * pitchFine, "the warp must really change the local cell size");
            foreach ((float _, float wdt) in coarse.Concat(fine))
                Assert.True(MathF.Abs(wdt - refW) <= 0.03f * refW, $"wall {wdt:F4} vs {refW:F4} mm");
            Assert.True(MathF.Abs(refW - p.SeparatorWallMm) < 0.1f * p.SeparatorWallMm);

            // spatial-freedom keys are honoured by the family factory (identity when absent)
            Dictionary<string, double> par = SealNoseV3Families.DefaultParameters(SealNoseV3Families.PlatesY);
            Assert.IsNotType<MonotoneAxisWarp>(SealNoseV3Families.CreateCoreField(SealNoseV3Families.PlatesY, par, 0));
            par["Warp_Y0"] = 0.7; par["Bias_05"] = 0.8;
            ITwoFluidField sf = SealNoseV3Families.CreateCoreField(SealNoseV3Families.PlatesY, par, 0);
            Assert.False(TwoFluidFieldNormalization.IsNormalized(sf));
            var bias = new LocalBiasField(Enumerable.Repeat(9f, 24).ToArray(), bMin, bMax);
            Assert.True(bias.Evaluate(Vector3.Zero) < LocalBiasField.LimitMm && bias.Evaluate(Vector3.Zero) > 1.0f);
        }

        // ------------------------------------------------------------------------------------------------------------- extras
        [Fact]
        public void V3Families_DescribeDefaults_AndRawLeakFreeCores()
        {
            Assert.Equal(5, SealNoseV3Families.AllFamilies.Count);
            Dictionary<string, double> tpms = SealNoseV3Families.DefaultParameters(SealNoseV3Families.MacroTpmsHybrid);
            Assert.Equal(0.235, tpms["KindWeightGyroid"], 3);
            Assert.Equal(0.981, tpms["KindWeightSchwarzD"], 3);
            Assert.Equal(0.135, tpms["KindWeightSplitP"], 3);
            Assert.Equal(8.98, tpms["CellSizeMm"], 3);
            Assert.Equal(3.37, tpms["StretchZ"], 3);
            Assert.Equal(0.53, tpms["OrganicWarpMm"], 3);
            Assert.Equal(0.34, tpms["TwistDegPerMm"], 3);
            Assert.Equal(1.20, tpms["WallMm"], 3);
            int free = SealNoseV3Families.DescribeFamilyParameters(SealNoseV3Families.FreeLattice).Count(s => s.Name != "WallMm");
            Assert.InRange(free, 12, 16);
            foreach (string fam in SealNoseV3Families.AllFamilies)
            {
                Dictionary<string, double> par = SealNoseV3Families.DefaultParameters(fam);
                Assert.True(SealNoseV3Families.IsFamily(fam));
                Assert.True(SealNoseV3Families.DescribeAllParameters(fam, true).Count > SealNoseV3Families.DescribeAllParameters(fam).Count);
                XCrossParams xp = SealNoseV3Families.ExtractXCrossParams(par);
                Assert.InRange(xp.StrandOffsetYMm, 0f, 3f);
                Assert.Equal((float)par["WallMm"], xp.SeparatorWallMm, 3);
                ITwoFluidField core = SealNoseV3Families.CreateCoreField(fam, par, 3);
                Assert.False(TwoFluidFieldNormalization.IsNormalized(core), $"{fam}: core must be raw (normalised once by the manifold)");
                var f = new XCrossManifoldField(core, xp);
                var rng = new Random(5);
                int hot = 0, cold = 0;
                for (int i = 0; i < 4000; i++)
                {
                    var q = new Vector3(rng.NextSingle() * 120f - 60f, rng.NextSingle() * 120f - 60f, rng.NextSingle() * 120f - 60f);
                    (float h, float c) = f.EvaluateFluids(q);
                    Assert.False(h < 0f && c < 0f, $"{fam}: leak at {q}");
                    if (h < 0f) hot++; if (c < 0f) cold++;
                }
                Assert.True(hot > 400 && cold > 400, $"{fam}: hot {hot}, cold {cold}");
            }
            var chev = new ChevronLamellaField(4.2f, 3.5f, 12f, 0f, 1f, 0.5f);
            Assert.True(chev.MaxVerticalSlopeEffective < ChevronLamellaField.MaxVerticalSlope);
            for (float z = -20f; z <= 20f; z += 0.1f)
            {
                float s = MathF.Abs(chev.WallY(0, 3f, z + 0.01f) - chev.WallY(0, 3f, z - 0.01f)) / 0.02f;
                Assert.True(s < 0.951f, $"chevron slope {s} at z = {z}");
            }
        }

        [Fact]
        public void MacroCalibrator_FitsSyntheticFactors_AndReportsLooSpearman()
        {
            // synthetic truth: Δp ∝ CK·(1 + 0.2·i), HR = 1 − exp(−0.4·CNu·(1 + 0.1·i)); start factors off by ~40 %
            var refs = new List<CalibrationReference>();
            for (int i = 0; i < 5; i++)
                refs.Add(new CalibrationReference
                {
                    Id = $"s{i}", Family = "plates_y", CfdDeltaPPa = 3.0 * (1 + 0.2 * i),
                    CfdHeatRecovery = 1 - Math.Exp(-0.4 * 1.2 * (1 + 0.1 * i)), Parameters = new() { ["i"] = i }
                });
            (double, double) Pred(CalibrationReference r, FamilyClosureParams c)
            {
                double i = r.Parameters!["i"];
                return (c.CK / 2.0 * 3.0 * (1 + 0.2 * i), 1 - Math.Exp(-0.4 * c.CNu * (1 + 0.1 * i)));
            }
            MacroCalibration start = MacroCalibration.Builtin().With("plates_y", new FamilyClosureParams { CK = 3.0, CNu = 0.8 });
            MacroCalibrationReport rep = MacroCalibrator.Calibrate(refs, Pred, start, 300);
            _out.WriteLine(JsonSerializer.Serialize(rep, Indented));
            Assert.Equal(2.0, rep.Fitted["plates_y"].CK, 1);
            Assert.Equal(1.2, rep.Fitted["plates_y"].CNu, 1);
            Assert.Equal(1.0, rep.SpearmanDeltaP, 6);
            Assert.Equal(1.0, rep.SpearmanHeatRecovery, 6);
            Assert.Equal(1.0, rep.LooSpearmanDeltaP, 6);
            Assert.True(rep.FamilyInternalSpearman.ContainsKey("plates_y"));
            Assert.Equal(-1.0, MacroCalibrator.Spearman(new[] { 1.0, 2, 3 }, new[] { 3.0, 2, 1 }), 9);
            MacroCalibration cal = Calibration();
            Assert.Equal(5, SealNoseV3Families.AllFamilies.Count(f => cal.Families.ContainsKey(f)));
            Assert.True(cal.References.Count >= 8, $"references {cal.References.Count}"); // 8 V2 slices (+ V3 slices after a Phase 2B fit)
            // explicit V2 → V3 family mapping
            Assert.Equal("plates_y", MacroCalibrator.MapFamily("plates_baseline"));
            Assert.Equal("chevron_lamella", MacroCalibrator.MapFamily("bio_lamella_ribbon"));
            Assert.Equal("macro_tpms_hybrid", MacroCalibrator.MapFamily("macro_tpms_hybrid"));
            Assert.Equal("hybrid_morph", MacroCalibrator.MapFamily("hybrid_morph"));
            Assert.Equal("free_lattice", MacroCalibrator.MapFamily("free_lattice_spatial"));
            Assert.Same(cal.Families["plates_y"], cal.Get("plates_baseline"));
        }

        // ------------------------------------------------------------------------------------------------------------- Phase 2B

        [Fact]
        public void V3Families_PitchRange_GapClamp_AndSpatialAlias()
        {
            foreach (string fam in new[] { SealNoseV3Families.PlatesY, SealNoseV3Families.ChevronLamella })
            {
                // Phase-2B review: the optimiser sees GapMm (PitchMm = WallMm + GapMm), PitchMm is legacy input only
                TwoFluidParameterSpec gap = SealNoseV3Families.DescribeFamilyParameters(fam).Single(s => s.Name == SealNoseV3Families.GapParameter);
                Assert.Equal(2.4, gap.Min, 6);
                Assert.Equal(7.5, gap.Max, 6);
                Assert.Equal(3.2, gap.Default, 6);
                Assert.DoesNotContain(SealNoseV3Families.DescribeFamilyParameters(fam), s => s.Name == "PitchMm");
            }
            Assert.Equal(4.0f, SealNoseV3Families.ClampPitch(3.6f, 1.6f), 4); // gap ≥ 2.4 mm is hard
            Assert.Equal(4.4f, SealNoseV3Families.ClampPitch(4.4f, 1.2f), 4);
            // legacy PitchMm input still works with the clamp: pitch 3.6 with a 1.6 mm wall builds the same field as pitch 4.0
            var a = new Dictionary<string, double> { ["PitchMm"] = 3.6, ["WallMm"] = 1.6 };
            var b = new Dictionary<string, double> { ["PitchMm"] = 4.0, ["WallMm"] = 1.6 };
            foreach (string fam in new[] { SealNoseV3Families.PlatesY, SealNoseV3Families.ChevronLamella })
            {
                ITwoFluidField fa = SealNoseV3Families.CreateCoreField(fam, a, 0), fb = SealNoseV3Families.CreateCoreField(fam, b, 0);
                var rng = new Random(3);
                for (int i = 0; i < 200; i++)
                {
                    var q = new Vector3(rng.NextSingle() * 80 - 40, rng.NextSingle() * 80 - 40, rng.NextSingle() * 80 - 40);
                    Assert.Equal(fb.Evaluate(q), fa.Evaluate(q), 4);
                }
            }
            // <family>_spatial aliases
            foreach (string fam in SealNoseV3Families.AllFamilies)
            {
                string alias = fam + SealNoseV3Families.SpatialSuffix;
                Assert.True(SealNoseV3Families.IsFamily(alias));
                Assert.True(SealNoseV3Families.IsSpatialAlias(alias));
                Assert.Equal(SealNoseV3Families.IndexOf(fam), SealNoseV3Families.IndexOf(alias));
                Assert.Equal(SealNoseV3Families.DescribeAllParameters(fam, true).Count, SealNoseV3Families.DescribeAllParameters(alias).Count);
            }
            Assert.Equal(10, SealNoseV3Families.AllGeneratorNames.Count);
        }

        /// <summary>V2 slice anchor: the macro slice model (same Ø110 × 40 mm slice, 15 m³/h counterflow) vs. the V2 OpenFOAM CHT plates_baseline slices.</summary>
        [Fact]
        public void MacroSolver_Slice_MatchesV2PlatesBaseline()
        {
            string root = RepoRoot();
            string results = SealNoseV3CalibrationRunner.V2SliceResultsJson(root);
            if (!File.Exists(results)) { _out.WriteLine($"skipped: {results} not found"); return; }
            List<CalibrationReference> refs = SealNoseV3CalibrationRunner.BuildReferences(root, _out.WriteLine)
                .Where(r => r.Family == "plates_baseline").OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
            Assert.Equal(3, refs.Count);
            MacroCalibration cal = Calibration();
            double area = Math.PI * 55e-3 * 55e-3;
            const float side = 72f; // averaging box inside the Ø110 slice (homogeneous closure; superficial velocity over the disc)
            var rows = new List<(string Id, double CfdDp, double CfdHr, double MacroDp, double MacroHr, double PredDp, double PredHr)>();
            foreach (CalibrationReference r in refs)
            {
                (Func<Vector3, (float Hot, float Cold)> fl, float wall) = SealNoseV3CalibrationRunner.ReferenceField(r);
                ITwoFluidField f = SealNoseV3Families.Plates(6f, 0f); // unused: the closure is sampled from the CFD SDFs
                var spec = new MacroSliceSpec
                {
                    Fluids = fl,
                    SizeMm = new Vector3(side, side, 40f), HotDirection = Vector3.UnitZ, ColdDirection = -Vector3.UnitZ, WallMm = wall,
                    HotVelocityMs = (float)(r.MassFlowKgS / (MacroAir.RhoHot * area)),
                    ColdVelocityMs = (float)(r.MassFlowKgS / (MacroAir.RhoCold * area))
                };
                MacroSliceResult s = TwoFluidMacroSolver.SolveSlice(f, "plates_baseline", cal, spec);
                ClosureCell mc = s.MeanClosure;
                double pitch = r.Parameters!["PitchMm"], gap = pitch - wall;
                _out.WriteLine($"  closure: εh {mc.EpsHot:F3} (ideal {gap / (2 * pitch):F3}), a {mc.ExchangeAreaPerM:F0} 1/m (ideal {1000 / pitch:F0}), Dh {mc.DhHotM * 1000:F2} mm (ideal {2 * gap:F2}), M {mc.M}");
                (double pdp, double phr) = SealNoseV3CalibrationRunner.PredictSlice(r, cal.Get("plates_baseline"));
                double dp = Math.Max(s.DeltaPHotPa, s.DeltaPColdPa);
                rows.Add((r.Id, r.CfdDeltaPPa, r.CfdHeatRecovery, dp, s.HeatRecoveryCold, pdp, phr));
                _out.WriteLine($"{r.Id}: wall {wall:F3} | CFD Δp {r.CfdDeltaPPa:F3} Pa, HR {r.CfdHeatRecovery:F3} | SolveSlice Δp {dp:F3} Pa (×{dp / r.CfdDeltaPPa:F2}), HR {s.HeatRecoveryCold:F3} (Δ {s.HeatRecoveryCold - r.CfdHeatRecovery:+0.000;-0.000}) | predictor Δp {pdp:F3}, HR {phr:F3} | EB {s.EnergyBalanceErrorPct:E1} %, {s.RuntimeSec:F2} s");
                Assert.True(s.EnergyBalanceErrorPct <= 0.5f);
                Assert.InRange(dp / r.CfdDeltaPPa, 0.4, 2.5);
                Assert.InRange(s.HeatRecoveryCold - r.CfdHeatRecovery, -0.15, 0.15);
                // the fast calibration predictor agrees with the PDE slice (homogeneous axial counterflow)
                Assert.InRange(pdp / dp, 0.85, 1.15);
                Assert.InRange(phr - s.HeatRecoveryCold, -0.03, 0.03);
            }
            // ranking of Δp follows the CFD (s006 > s012 > s021)
            Assert.Equal(1.0, MacroCalibrator.Spearman(rows.Select(r => r.CfdDp).ToArray(), rows.Select(r => r.MacroDp).ToArray()), 6);
        }

        /// <summary>MacroCalibrator on the 8 V2 slices only (no file writes): reports Spearman / LOO against the trust gate.</summary>
        [Fact]
        public void MacroCalibrator_V2Slices_SpearmanReport()
        {
            string root = RepoRoot();
            if (!File.Exists(SealNoseV3CalibrationRunner.V2SliceResultsJson(root))) { _out.WriteLine("skipped: V2 results missing"); return; }
            List<CalibrationReference> refs = SealNoseV3CalibrationRunner.BuildReferences(root, _out.WriteLine).Where(r => r.Note == "V2 slice").ToList();
            Assert.Equal(8, refs.Count);
            var sw = Stopwatch.StartNew();
            MacroCalibration start = Calibration();
            foreach (CalibrationReference r in refs)
            {
                (double dp, double hr) = SealNoseV3CalibrationRunner.PredictSlice(r, start.Get(r.Family));
                ClosureCell c = SealNoseV3CalibrationRunner.SliceClosure(r);
                _out.WriteLine($"{r.Id,-26} start: Δp {dp,7:F3} (CFD {r.CfdDeltaPPa,7:F3}) HR {hr:F3} (CFD {r.CfdHeatRecovery:F3}) | εh {c.EpsHot:F3} a {c.ExchangeAreaPerM:F0} Dh {c.DhHotM * 1000:F2} mm");
            }
            MacroCalibrationReport rep = MacroCalibrator.Calibrate(refs, SealNoseV3CalibrationRunner.PredictSlice, start);
            _out.WriteLine($"fit {sw.Elapsed.TotalSeconds:F1} s | Spearman Δp {rep.SpearmanDeltaP:F3}, HR {rep.SpearmanHeatRecovery:F3} | LOO Δp {rep.LooSpearmanDeltaP:F3}, HR {rep.LooSpearmanHeatRecovery:F3} | gate {(SealNoseV3CalibrationRunner.PassesTrustGate(rep) ? "PASSED" : "FAILED")}");
            foreach (CalibrationRow row in rep.Rows)
                _out.WriteLine($"  {row.Id,-26} {row.Family,-18} Δp CFD {row.CfdDeltaPPa:F3} fit {row.FitDeltaPPa:F3} LOO {row.LooDeltaPPa:F3} | HR CFD {row.CfdHeatRecovery:F3} fit {row.FitHeatRecovery:F3} LOO {row.LooHeatRecovery:F3}");
            Assert.True(double.IsFinite(rep.SpearmanDeltaP) && double.IsFinite(rep.SpearmanHeatRecovery));
        }

        [Fact]
        public void Project_RegistersSealNoseMacro_AndPassesCheck()
        {
            var project = new SealNoseHeatExchangerProject();
            Assert.True(FluidForge.Composition.SolverStageFactory.Default.CanResolve(SealNoseMacroStage.SolverName));
            SealNoseMacroStage.EnsureRegistered(); // idempotent
            foreach (string g in SealNoseV3Families.AllGeneratorNames)
                Assert.Contains(g, project.RegisteredGenerators);

            string dir = Path.Combine(RepoRoot(), "src", "projects", SealNoseHeatExchangerProject.ProjectName);
            FluidForge.Core.ProjectConfig pc = FluidForge.Core.JsonConfigLoader.LoadForProject(new FluidForge.Core.ProjectConfig(), "project.json", dir).Value;
            FluidForge.Core.SimulationConfig sim = FluidForge.Core.JsonConfigLoader.LoadForProject(FluidForge.Core.SimulationConfig.CreateDefault(), "simulation.json", dir).Value;
            var ctx = new FluidForge.Core.ProjectContext(SealNoseHeatExchangerProject.ProjectName, dir, null, sim, pc);
            Assert.True(SealNoseMacroStage.UsesMacroStage(sim));
            FluidForge.Core.SolverStage[] stages = FluidForge.Composition.SolverStageFactory.Default.BuildStages(ctx, sim.Stages!);
            Assert.Single(stages);
            Assert.IsType<SealNoseMacroMesher>(stages[0].Mesher);
            Assert.IsType<SealNoseMacroSolver>(stages[0].Solver);
            Assert.Equal("", stages[0].MetricPrefix); // un-prefixed metrics for the declarative objectives

            // objectives / constraints of the V3 project.json
            Assert.Equal(new[] { "RecoveredHeatW", "Cht_HeatRecovery" }, pc.Objectives.Select(o => o.Metric).ToArray());
            foreach (string m in new[] { "Cht_HeatRecovery", "HotColdLeakVoxels", "MeasuredMinWallMm", "FitsPrinterEnvelope", "CoreOverhangViolations",
                         "CoreFloatingStarts", "FlowImbalancePct", "MechanicsSafetyFactor", "MechanicsDeflectionOk" })
                Assert.Contains(pc.Constraints, c => c.Metric == m);

            // workflow.json: five Optimize steps (one generator each, SealNoseMacro, Bayes 10 × 10), bounds ⊂ family parameters
            using JsonDocument wf = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "workflow.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            JsonElement[] steps = wf.RootElement.GetProperty("Steps").EnumerateArray().ToArray();
            JsonElement[] opt = steps.Where(s => s.GetProperty("Type").GetString() == "Optimize").ToArray();
            Assert.Equal(SealNoseV3Families.AllFamilies.OrderBy(x => x), opt.Select(s => s.GetProperty("GeneratorName").GetString()!).OrderBy(x => x));
            foreach (JsonElement s in opt)
            {
                string gen = s.GetProperty("GeneratorName").GetString()!;
                Assert.NotNull(project.CreateGenerator(gen, ctx));
                Assert.Equal("SealNoseMacro", s.GetProperty("Stages")[0].GetProperty("Solver").GetString());
                JsonElement so = s.GetProperty("SimulationOverrides");
                Assert.Equal("Bayes", so.GetProperty("OptimizationAlgorithm").GetString());
                Assert.Equal(100, so.GetProperty("MaxIterations").GetInt32() * so.GetProperty("VariantsPerIteration").GetInt32());
                HashSet<string> known = SealNoseV3Families.DescribeAllParameters(gen).Select(p => p.Name).ToHashSet();
                foreach (JsonProperty b in s.GetProperty("ParameterBounds").EnumerateObject())
                    Assert.True(known.Contains(b.Name), $"{gen}: unknown bound '{b.Name}'");
            }
            JsonElement sel = steps.Single(s => s.GetProperty("Id").GetString() == "rA_select_diverse");
            Assert.Equal("DiverseTopK", sel.GetProperty("Strategy").GetString());
            Assert.Equal(12, sel.GetProperty("Count").GetInt32());
            Assert.Equal("Shape_", sel.GetProperty("DiversityFeaturePrefix").GetString());
        }

        [Fact]
        public void MacroStage_EndToEnd_OneVariant()
        {
            SealNoseMacroStage.EnsureRegistered(); // no dependency on test order (stage registration is process-wide)
            string dir = Path.Combine(RepoRoot(), "src", "projects", SealNoseHeatExchangerProject.ProjectName);
            FluidForge.Core.ProjectConfig pc = FluidForge.Core.JsonConfigLoader.LoadForProject(new FluidForge.Core.ProjectConfig(), "project.json", dir).Value;
            FluidForge.Core.SimulationConfig sim = FluidForge.Core.JsonConfigLoader.LoadForProject(FluidForge.Core.SimulationConfig.CreateDefault(), "simulation.json", dir).Value;
            var ctx = new FluidForge.Core.ProjectContext(SealNoseHeatExchangerProject.ProjectName, dir, null, sim, pc);
            string work = Path.Combine(Path.GetTempPath(), "sealnose_macro_e2e_" + Guid.NewGuid().ToString("N"));
            try
            {
                SealNoseHeatExchangerGeometryGenerator gen = SealNoseHeatExchangerGeometryGenerator.ForV3(SealNoseV3Families.ChevronLamella, pc);
                Dictionary<string, float> par = SealNoseV3Families.DefaultParameters(SealNoseV3Families.ChevronLamella).ToDictionary(kv => kv.Key, kv => (float)kv.Value);
                gen.GenerateAndExport(0, 0, par, work, sim); // warm-up
                var sw = Stopwatch.StartNew();
                FluidForge.Core.GeometryResult geo = gen.GenerateAndExport(1, 2, par, work, sim);
                double tGeo = sw.Elapsed.TotalSeconds;
                _out.WriteLine($"fast path geometry: {tGeo * 1000:F1} ms → {geo.StlPath}");
                Assert.EndsWith(SealNoseVariantSpec.FileSuffix, geo.StlPath);
                Assert.True(File.Exists(geo.StlPath));
                Assert.True(tGeo < 0.1, $"fast path {tGeo:F3} s");

                var stage = FluidForge.Composition.SolverStageFactory.Default.BuildStages(ctx, sim.Stages!)[0];
                string mesh = stage.Mesher.GenerateMesh(new FluidForge.Core.MeshRequest(geo.StlPath, 1, 2, sim, 1f, work));
                Assert.Equal(geo.StlPath, mesh);
                var record = new FluidForge.Core.ModelRecord { Iteration = 1, Variant = 2, StlPath = geo.StlPath };
                foreach (var kv in par) record.ActiveParameters[kv.Key] = kv.Value;
                sw.Restart();
                stage.Solver.Solve(mesh, record, sim, work);
                double tSolve = sw.Elapsed.TotalSeconds;
                Assert.False(record.SimulationFailed, record.FailureReason);
                var pp = record.PassiveParameters;
                _out.WriteLine($"stage {tSolve:F2} s: " + string.Join(", ", pp.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value:G4}")));
                string[] keys =
                {
                    "FitsPrinterEnvelope", "MechanicsSafetyFactor", "MechanicsDeflectionOk", "HotColdLeakVoxels", "MeasuredMinWallMm",
                    "CoreOverhangViolations", "CoreFloatingStarts", "WarmPocketVolumeMm3", "CoreSolidFraction", "KeelFlowBlockageFraction",
                    "RecoveredHeatW", "Cht_HeatRecovery", "Cht_HeatRecovery_Hot", "PressureDrop", "DeltaPHotPa", "DeltaPColdPa", "QHotM3h", "QColdM3h",
                    "FlowImbalancePct", "InFanStallZone", "OverlapFlowFractionHot", "OverlapFlowFractionCold", "TotalUaWPerK", "NtuMin",
                    "Macro_EnergyBalanceErrorPct", "Ref15_HeatRecovery", "Ref15_PressureDropPa",
                    "Shape_CoreHeightNorm", "Shape_WaistNorm", "Shape_DepthNorm", "Shape_Porosity", "Shape_SurfaceAreaDensity", "Shape_DhMm",
                    "Shape_Anisotropy", "Shape_SolidFraction", "Shape_FamilyIndex"
                };
                foreach (string k in keys)
                {
                    Assert.True(pp.ContainsKey(k), $"missing metric {k}");
                    Assert.True(float.IsFinite(pp[k]), $"{k} = {pp[k]}");
                }
                Assert.True(pp["RecoveredHeatW"] > 0f);
                Assert.InRange(pp["Cht_HeatRecovery"], 0.01f, 0.999f);
                Assert.Equal(0f, pp["HotColdLeakVoxels"]);
                Assert.Equal(1f, pp["FitsPrinterEnvelope"]);
                Assert.InRange(pp["OverlapFlowFractionHot"], 0.05f, 1f);
                Assert.InRange(pp["OverlapFlowFractionCold"], 0.05f, 1f);
                Assert.Equal(pp["PressureDrop"], MathF.Max(pp["DeltaPHotPa"], pp["DeltaPColdPa"]), 4);
                Assert.Equal(1f / 4f, pp["Shape_FamilyIndex"], 4);
                Assert.True(tSolve <= 20.0, $"stage {tSolve:F1} s");

                // declarative objectives find the un-prefixed metrics
                var fit = new SealNoseHeatExchangerFitnessCalculator(pc);
                FluidForge.Core.EvaluationOutcome o = fit.EvaluateObjectives(record, sim);
                Assert.Null(o.ScalarFitnessOverride);
                Assert.Equal(2, o.Objectives.Count);
                Assert.Equal(pc.Constraints.Count, o.Constraints.Count);
                foreach (var c in o.Constraints) _out.WriteLine($"constraint {c.Name}: satisfied {c.IsSatisfied}");

                // fallback without a spec file: parameters + family index from the record
                var rec2 = new FluidForge.Core.ModelRecord { Iteration = 1, Variant = 3 };
                foreach (var kv in par) rec2.ActiveParameters[kv.Key] = kv.Value;
                rec2.PassiveParameters["SealNose_FamilyIndex"] = 1f;
                SealNoseVariantSpec fb = SealNoseMacroSolver.ResolveSpec(null, rec2);
                Assert.Equal(SealNoseV3Families.ChevronLamella, fb.Family);
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { /* best effort */ }
            }
        }
    }
}
