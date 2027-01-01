using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Topology;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.2b: verification of the native grower's optimizer — exact sensitivities of the full printed-density chain
    /// (filter, projection, 45° Langelaar filter, short bridges, self-weight) against finite differences, least material,
    /// connectivity, printability under rotated build directions, bridges, spike check against the frozen legacy Python
    /// reference, repulsion and determinism.
    /// </summary>
    [Collection("NativeGrower")]
    public sealed class NativeGrowerOptimizerTests
    {
        private const string Metal = "AlSi10Mg_LPBF_StressRelieved";
        private readonly ITestOutputHelper _output;

        public NativeGrowerOptimizerTests(ITestOutputHelper output) => _output = output;

        // ----------------------------------------------------------------------------------------------------------
        // 1. Finite-difference gradient checks
        // ----------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(0.0)]
        [InlineData(3.0)]
        public void Gradients_Of_Full_Chain_Match_Finite_Differences(double bridgeMm)
        {
            // 10 x 4 x 8 voxels, clamped at x = 0, tip load, strong self-weight so its sensitivity term matters
            const double h = 1.0;
            VoxelGrid grid = BoxGrid(10, 4, 8, h, new[] { 0.0, 0.0, 0.0 });
            var zones = new List<BoundaryZoneSpec>
            {
                Box("wall", new Vector3(0, 2, 4), new Vector3(0, 4, 8)),
                Box("tip", new Vector3(10, 2, 4), new Vector3(0, 2, 2))
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "wall", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -1.0 } }
                },
                GravityMmS2 = new[] { 0.0, -2e7, -5e7 }
            };
            ResolvedFemMaterial mat = Material(Metal);
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);
            var cfg = new GrowerConfig
            {
                MinMemberSizeMm = 2.0,
                BridgeLengthMm = bridgeMm,
                SolverTolerance = 1e-11,
                FinalSolverTolerance = 1e-11,
                MaxDegreeOfParallelism = 2
            };
            var engine = new NativeGrowerEngine(grid, IncompatibleVoxelElement.ForMaterial(h, mat), new[] { load }, cfg);
            GrowerProblem pb = engine.Problem;
            pb.Penalty = 3.0;
            pb.Beta = 4.0; // projection on → compliance on the eroded design (robust formulation)
            Assert.True(pb.RobustActive);
            if (bridgeMm > 0) Assert.Equal(3, pb.Chain.BridgeSpanVoxels);

            var rng = new Random(7);
            double[] x = pb.InitialDesign();
            foreach (int a in pb.FreeIndex) x[a] = 0.25 + 0.5 * rng.NextDouble();

            DisplacementResponse disp = DisplacementResponse.AtLoadZone(pb.LoadCases[0], 0, "Displacement_Default")!;
            var responses = new ITopologyResponse[] { pb.ComplianceResponses[0], pb.VolumeResponse, disp };
            // sample voxels over all layers (the printability adjoint runs top-down)
            int[] sample = Enumerable.Range(0, 16).Select(i => pb.FreeIndex[(i * 37 + 5) % pb.FreeIndex.Length]).Distinct().ToArray();
            foreach (ITopologyResponse resp in responses)
            {
                (double value, double[] grad) = pb.EvaluateResponse(resp, x);
                double num = 0, den = 0, maxAbs = sample.Max(a => Math.Abs(grad[a])), worst = 0;
                foreach (int a in sample)
                {
                    const double step = 1e-6;
                    double keep = x[a];
                    x[a] = keep + step;
                    double fp = pb.EvaluateResponse(resp, x).Value;
                    x[a] = keep - step;
                    double fm = pb.EvaluateResponse(resp, x).Value;
                    x[a] = keep;
                    double fd = (fp - fm) / (2 * step);
                    num += (fd - grad[a]) * (fd - grad[a]);
                    den += grad[a] * grad[a];
                    if (Math.Abs(grad[a]) > 1e-2 * maxAbs)
                        worst = Math.Max(worst, Math.Abs(fd - grad[a]) / Math.Abs(grad[a]));
                }
                double rel = Math.Sqrt(num / den);
                _output.WriteLine(Inv($"bridges {bridgeMm} mm, {resp.Name}: value {value:G6}, relative gradient error {rel:E2} (largest per component {worst:E2}, {sample.Length} voxels)"));
                Assert.True(rel < 1e-4, Inv($"{resp.Name}: relative gradient error {rel:E2}"));
                Assert.True(worst < 1e-4, Inv($"{resp.Name}: largest per-component gradient error {worst:E2}"));
            }
        }

        // ----------------------------------------------------------------------------------------------------------
        // 2. Least material
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Least_Material_Meets_Limits_Before_And_After_Cut_And_Stricter_Limit_Needs_More_Material()
        {
            GrowerCase c = Cantilever(24, 8, 12, 1.0);
            double uSolid = SolidTipDisplacement(c);
            NativeGrowerResult loose = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = 3.0 * uSolid });
            NativeGrowerResult strict = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = 2.0 * uSolid });
            foreach ((string name, NativeGrowerResult r) in new[] { ("3 x u_solid", loose), ("2 x u_solid", strict) })
            {
                Report(name, r);
                Assert.True(r.Accepted, $"{name}: {r.Status}");
                foreach (GrowerRequirementReport q in r.Requirements)
                {
                    Assert.True(q.RatioBeforeCut <= 1.005, Inv($"{name} {q.Name}: {q.RatioBeforeCut:P2} of the limit before the cut"));
                    Assert.True(q.RatioAfterCut <= 1.005, Inv($"{name} {q.Name}: {q.RatioAfterCut:P2} of the limit after the cut"));
                }
            }
            Assert.True(strict.Metrics["TopoOpt_MaterialPercent"] >= loose.Metrics["TopoOpt_MaterialPercent"],
                "a stricter displacement limit must never yield less material");
        }

        [Fact]
        public void Requirement_Violated_By_Solid_Design_Space_Fails_Fast_With_Config_Error()
        {
            GrowerCase c = Cantilever(12, 6, 6, 1.0);
            double uSolid = SolidTipDisplacement(c);
            var cfg = new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = 0.5 * uSolid, MaxIterations = 500 };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ex = Assert.Throws<InvalidOperationException>(() => Run(c, cfg));
            _output.WriteLine(ex.Message);
            Assert.StartsWith("[CONFIG]", ex.Message);
            Assert.Contains("not feasible in this design space", ex.Message);
            Assert.Contains("Displacement_", ex.Message);
            Assert.Contains("solid design space =", ex.Message);
            Assert.Contains("limit =", ex.Message);
            Assert.True(sw.Elapsed.TotalSeconds < 30, "the check must run before the MMA loop, not after MaxIterations");
        }

        [Fact]
        public void Self_Weight_Of_The_Solid_Design_Space_Does_Not_Abort_The_Feasibility_Check()
        {
            // WP 7.5-FEM.2B carry-over: heavy self-weight (−10⁸ mm/s²) makes the 100 % solid block sag more than the limit,
            // although the external tip load alone is well within it. A lighter design carries less of its own weight, so the
            // pre-check must only use the external loads and let the MMA run.
            GrowerCase external = Cantilever(12, 6, 6, 1.0);
            GrowerCase heavy = Cantilever(12, 6, 6, 1.0, gravityMmS2: new[] { 0.0, 0.0, -1e8 });
            Assert.True(heavy.LoadCases[0].HasSelfWeight);
            double uExternal = SolidTipDisplacement(external);
            double uWithWeight = SolidTipDisplacement(heavy);
            double limit = 1.2 * uExternal;
            _output.WriteLine(Inv($"solid tip displacement: external {uExternal:G5} mm, with self-weight {uWithWeight:G5} mm, limit {limit:G5} mm"));
            Assert.True(uWithWeight > limit, "test setup: the solid's own weight must violate the limit");

            var log = new List<string>();
            var cfg = new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = limit, MaxIterations = 6, Log = log.Add };
            NativeGrowerResult r = new NativeGrowerEngine(heavy.Grid, heavy.Element, heavy.LoadCases, cfg).Run(); // must not throw
            Assert.Equal(6, r.Iterations);
            Assert.Contains(log, l => l.Contains("external loads only", StringComparison.Ordinal));

            // a limit the external loads alone already break is still rejected up front (with self-weight on)
            var infeasible = new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = 0.5 * uExternal, MaxIterations = 6 };
            var ex = Assert.Throws<InvalidOperationException>(() => new NativeGrowerEngine(heavy.Grid, heavy.Element, heavy.LoadCases, infeasible).Run());
            Assert.Contains("not feasible in this design space", ex.Message);
            Assert.Contains("external loads alone", ex.Message);
        }

        // ----------------------------------------------------------------------------------------------------------
        // 3. Connectivity
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Unloaded_NonDesign_Island_Is_Attached_By_Self_Weight()
        {
            // printability off: only self-weight can give the island a reason to be attached (see the disconnected case below)
            GrowerCase c = IslandCase(selfWeight: true);
            NativeGrowerResult r = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, EnableOverhangFilter = false, MaxIterations = 150 });
            Report("island + self-weight", r);
            for (int k = 0; k < 14; k++)
            {
                var sb = new System.Text.StringBuilder($"k={k,2}: ");
                for (int j = 0; j < 8; j++)
                {
                    for (int i = 0; i < 16; i++) sb.Append(r.Solid[i + 16 * (j + 8 * k)] ? (c.Grid.ActiveNonDesign[i + 16 * (j + 8 * k)] ? 'N' : '#') : '.');
                    sb.Append(' ');
                }
                _output.WriteLine(sb.ToString());
            }
            Assert.True(r.Accepted, r.Status);
            Assert.Equal(1.0, r.Metrics["TopoOpt_ConnectedComponents"]);
            // every island voxel is solid and lies in the single component
            for (int a = 0; a < c.Grid.ActiveElementCount; a++)
                if (c.Grid.ActiveNonDesign[a]) Assert.True(r.Solid[a]);
        }

        [Fact]
        public void Disconnected_Designs_Are_Detected_By_Flood_Fill_And_Rejected()
        {
            // artificial mask: two blocks separated by a void layer
            const int nx = 10, ny = 4, nz = 6;
            var solid = new bool[nx * ny * nz];
            for (int k = 0; k < nz; k++)
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                        solid[i + nx * (j + ny * k)] = i < 4 || i > 5;
            GrowerDesignCheck check = GrowerDesignChecks.Evaluate(nx, ny, nz, solid, null, null, 0);
            Assert.Equal(2, check.ConnectedComponents);
            Assert.False(check.Passes(5.0));
            solid[4 + nx * (1 + ny * 2)] = solid[5 + nx * (1 + ny * 2)] = true; // one voxel bridge joins them
            Assert.Equal(1, GrowerDesignChecks.ConnectedComponents(nx, ny, nz, solid));

            // the engine rejects a design whose unloaded NonDesign island has no mechanical reason to be attached
            // (same case as the self-weight test, with self-weight switched off)
            GrowerCase c = IslandCase(selfWeight: false);
            NativeGrowerResult r = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, EnableOverhangFilter = false, ComplianceLimitFactor = 5.0, SelfWeight = false, MaxIterations = 80 });
            Report("island without self-weight", r);
            Assert.True(r.Metrics["TopoOpt_ConnectedComponents"] > 1);
            Assert.False(r.Accepted);
            Assert.Contains("disconnected", r.Status, StringComparison.Ordinal);
        }

        // ----------------------------------------------------------------------------------------------------------
        // 4. Printability, rotated build directions and short bridges
        // ----------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(0.0, 0.0, 1.0)]
        [InlineData(1.0, 0.0, 0.0)]
        [InlineData(0.0, 0.70710678118654752, 0.70710678118654752)]
        public void Printability_Holds_For_Axis_And_Rotated_Build_Directions(double bx, double by, double bz)
        {
            GrowerCase c = Cantilever(20, 8, 12, 1.0, new[] { bx, by, bz });
            NativeGrowerResult r = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, BuildDirection = new[] { bx, by, bz } });
            Report(Inv($"build direction [{bx:G3}, {by:G3}, {bz:G3}]"), r);
            Assert.True(r.Accepted, r.Status);
            Assert.True(r.Metrics["TopoOpt_OverhangViolationPercent"] <= 1.0,
                Inv($"overhang violation {r.Metrics["TopoOpt_OverhangViolationPercent"]:F2} % for build direction [{bx}, {by}, {bz}]"));
        }

        [Fact]
        public void Short_Bridges_Span_Five_Millimetres_But_Not_Longer_Overhangs()
        {
            foreach (int gap in new[] { 4, 5, 10 })
            {
                (double bridged, double bridgedViolation) = BridgeBar(gap, bridgeMm: 5.0, oneSided: false);
                (double plain, double plainViolation) = BridgeBar(gap, bridgeMm: 0.0, oneSided: false);
                _output.WriteLine(Inv($"gap {gap} mm: min xi in the bar with L_br = 5 mm {bridged:F3} (overhang violation {bridgedViolation:F1} %), without bridges {plain:F3} ({plainViolation:F1} %)"));
                Assert.True(plain < 0.2, $"without bridges a {gap} mm gap must not be printable");
                Assert.True(plainViolation > 0.0);
                if (gap <= 5)
                {
                    Assert.True(bridged > 0.9, Inv($"L_br = 5 mm must bridge a {gap} mm gap (min xi {bridged:F3})"));
                    Assert.Equal(0.0, bridgedViolation);
                }
                else
                {
                    Assert.True(bridged < 0.2, Inv($"L_br = 5 mm must not bridge a {gap} mm gap (min xi {bridged:F3})"));
                    Assert.True(bridgedViolation > 0.0);
                }
            }
            // a one-sided ledge (only one supported end) is an overhang, not a bridge
            (double ledge, double ledgeViolation) = BridgeBar(5, bridgeMm: 5.0, oneSided: true);
            _output.WriteLine(Inv($"one-sided 5 mm ledge with L_br = 5 mm: min xi {ledge:F3} (violation {ledgeViolation:F1} %)"));
            Assert.True(ledge < 0.2);
            Assert.True(ledgeViolation > 0.0);
        }

        /// <summary>
        /// Two pillars (or one) under a horizontal bar on layer 4, gap = number of voxels between the pillars (h = 1 mm); returns
        /// the smallest printed density along the bar and the discrete overhang violation of the 0/1 input.
        /// </summary>
        private static (double MinXi, double Violation) BridgeBar(int gap, double bridgeMm, bool oneSided)
        {
            const int ny = 3, nz = 6, barK = 4, a0 = 1;
            int nx = gap + 4, b0 = a0 + gap + 1;
            VoxelGrid grid = BoxGrid(nx, ny, nz, 1.0, new[] { 0.0, 0.0, 0.0 });
            var chain = new TopologyFilterChain(grid, new TopologyFilterOptions { FilterRadiusMm = 0.0, BridgeLengthMm = bridgeMm, MaxDegreeOfParallelism = 2 });
            var x = new double[grid.ActiveElementCount];
            var dense = new bool[nx * ny * nz];
            for (int a = 0; a < x.Length; a++)
            {
                int e = grid.ActiveElements[a];
                int i = e % nx, k = e / (nx * ny);
                bool pillar = k < barK && (i == a0 || (!oneSided && i == b0));
                bool bar = k == barK && i >= a0 && i <= b0;
                x[a] = pillar || bar ? 1.0 : 0.0;
                dense[e] = x[a] > 0.5;
            }
            PrintedDensityField f = chain.Forward(x, 0.0, 0.5);
            double min = double.MaxValue;
            for (int a = 0; a < x.Length; a++)
            {
                int e = grid.ActiveElements[a];
                int i = e % nx, k = e / (nx * ny);
                if (k == barK && i > a0 && i < b0) min = Math.Min(min, f.Printed[a]);
            }
            return (min, GrowerDesignChecks.OverhangViolationPercent(nx, ny, nz, dense, chain.BridgeSpanVoxels));
        }

        // ----------------------------------------------------------------------------------------------------------
        // 5. Spike test against the frozen legacy Python reference
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Spike_Test_Matches_Frozen_Python_Reference_And_Passes_At_Two_Voxel_Sizes()
        {
            string path = Path.Combine(RepoRoot(), "tests", "FluidForge.Tests", "Fixtures", "legacy_python_spike_reference.json");
            Assert.True(File.Exists(path), $"Frozen legacy Python spike reference missing: {path}");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            JsonElement caseEl = root.GetProperty("Case");
            int nx = caseEl.GetProperty("Nx").GetInt32(), ny = caseEl.GetProperty("Ny").GetInt32(), nz = caseEl.GetProperty("Nz").GetInt32();
            Assert.Equal((36, 18, 12), (nx, ny, nz));
            byte[] bits = Convert.FromBase64String(root.GetProperty("SolidMask").GetString()!);
            var legacySolid = new bool[nx * ny * nz];
            for (int e = 0; e < legacySolid.Length; e++) legacySolid[e] = (bits[e >> 3] & (1 << (e & 7))) != 0;

            // the stored values are reproduced by the C# definitions (same mask, same boundary-condition voxels)
            GrowerCase reference = SpikeCase(1.0);
            bool[] bc = GrowerDesignChecks.BoundaryConditionVoxels(reference.Grid, reference.LoadCases);
            var bcDense = new bool[legacySolid.Length];
            for (int a = 0; a < bc.Length; a++) bcDense[reference.Grid.ActiveElements[a]] = bc[a];
            GrowerDesignCheck legacy = GrowerDesignChecks.Evaluate(nx, ny, nz, legacySolid, null, bcDense, 0);
            Assert.Equal(root.GetProperty("SolidVoxels").GetInt32(), legacy.SolidVoxels);
            Assert.Equal(root.GetProperty("FreeTips").GetInt32(), legacy.FreeTips);
            Assert.Equal(root.GetProperty("OneVoxelFeaturePercent").GetDouble(), legacy.ThinFeaturePercent, 3);
            _output.WriteLine(Inv($"legacy Python grower (frozen): material {root.GetProperty("MaterialPercent").GetDouble():F2} %, one-voxel features {legacy.ThinFeaturePercent:F2} %, free tips {legacy.FreeTips}, components {legacy.ConnectedComponents}"));

            foreach (double h in new[] { 1.0, 0.75 })
            {
                GrowerCase c = SpikeCase(h);
                double uSolid = SolidTipDisplacement(c);
                NativeGrowerResult r = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, AllowedDisplacementMm = SpikeDisplacementFactor * uSolid });
                Report(Inv($"native grower, h = {h} mm"), r);
                Assert.True(r.Accepted, r.Status);
                Assert.Equal(0.0, r.Metrics["TopoOpt_FreeTips"]);
                Assert.True(r.Metrics["TopoOpt_OneVoxelFeaturePercent"] <= 5.0, Inv($"h = {h}: {r.Metrics["TopoOpt_OneVoxelFeaturePercent"]:F2} % one-voxel features"));
            }
        }

        /// <summary>Allowed tip displacement of the spike case in multiples of the solid block (provokes thin struts).</summary>
        private const double SpikeDisplacementFactor = 8.0;

        /// <summary>The 36 × 18 × 12 mm spike case of the frozen Python reference (wall at x = 0, 100 N at the x = 36 face).</summary>
        private static GrowerCase SpikeCase(double h) => Cantilever((int)Math.Round(36 / h), (int)Math.Round(18 / h), (int)Math.Round(12 / h), h);

        // ----------------------------------------------------------------------------------------------------------
        // 6. Repulsion and 7. determinism
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Repulsion_Gives_A_Feasible_Clearly_Different_Form()
        {
            GrowerCase c = Cantilever(20, 12, 12, 1.0);
            NativeGrowerResult first = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0 });
            NativeGrowerResult second = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, PreviousPrintedDensity = first.PrintedDensity });
            Report("first form", first);
            Report("repelled form (mu = 3)", second);
            Assert.True(first.Accepted, first.Status);
            Assert.True(second.Accepted, second.Status);
            Assert.Equal(3.0, second.Metrics["TopoOpt_RepulsionMu"]);
            double overlap = GrowerDesignChecks.Overlap(first.Solid, second.Solid, c.Grid.ActiveNonDesign);
            _output.WriteLine(Inv($"overlap of the repelled form with the first form: {overlap:P1}; real material {first.Metrics["TopoOpt_MaterialPercent"]:F2} % vs {second.Metrics["TopoOpt_MaterialPercent"]:F2} %"));
            Assert.True(overlap < 0.5, Inv($"overlap {overlap:P1} >= 50 %"));
        }

        [Fact]
        public void Repeated_Runs_Give_Identical_Metrics()
        {
            GrowerCase c = Cantilever(16, 6, 10, 1.0);
            NativeGrowerResult a = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, MaxDegreeOfParallelism = 1 });
            NativeGrowerResult b = Run(c, new GrowerConfig { MinMemberSizeMm = 3.0, MaxDegreeOfParallelism = 4 });
            Assert.Equal(a.PrintedDensity, b.PrintedDensity);
            Assert.Equal(a.Solid, b.Solid);
            foreach ((string key, double value) in a.Metrics)
            {
                if (key == "TopoOpt_WallTimeSeconds") continue;
                Assert.True(value.Equals(b.Metrics[key]), Inv($"{key}: {value:R} vs {b.Metrics[key]:R}"));
            }
        }

        // ----------------------------------------------------------------------------------------------------------
        // Derived defaults (§E)
        // ----------------------------------------------------------------------------------------------------------

        [Fact]
        public void Derived_Defaults_Follow_Printer_And_Design_Space()
        {
            double[] box = { 200, 80, 60 };
            GrowerDerivedSettings fdm = GrowerDerivedDefaults.Derive(new GrowerConfig { PrinterProcess = "FDM" }, box);
            Assert.Equal(2.1, fdm.MinMemberSizeMm, 12);
            Assert.Equal(2.1, fdm.FilterRadiusMm, 12);
            Assert.Equal(0.7, fdm.VoxelSizeMm, 12);
            Assert.Equal(5.0, fdm.BridgeLengthMm);

            GrowerDerivedSettings lpbf = GrowerDerivedDefaults.Derive(new GrowerConfig { PrinterProcess = "MetalLPBF" }, box, minNonDesignWallMm: 0.5);
            Assert.Equal(1.0, lpbf.MinMemberSizeMm);
            Assert.Equal(0.25, lpbf.VoxelSizeMm, 12); // thin NonDesign wall governs: t_min / 2
            Assert.Equal(0.0, lpbf.BridgeLengthMm);

            GrowerDerivedSettings free = GrowerDerivedDefaults.Derive(new GrowerConfig(), box);
            Assert.Equal(2.0, free.MinMemberSizeMm, 12); // 1 % of 200 mm
            Assert.Equal(0.0, free.BridgeLengthMm);

            GrowerDerivedSettings expl = GrowerDerivedDefaults.Derive(new GrowerConfig { PrinterProcess = "FDM", MinMemberSizeMm = 4.0, BridgeLengthMm = 3.0, VoxelSizeMm = 1.0 }, box);
            Assert.Equal(4.0, expl.MinMemberSizeMm);
            Assert.Equal(1.0, expl.VoxelSizeMm);
            Assert.Equal(3.0, expl.BridgeLengthMm);

            // memory forecast: with a printer stop and state the memory; printer-independent grow d_min until it fits
            var ex = Assert.Throws<InvalidOperationException>(() => GrowerDerivedDefaults.Derive(new GrowerConfig { PrinterProcess = "FDM", MaxRamGb = 1.0 }, box));
            Assert.Contains("GB", ex.Message, StringComparison.Ordinal);
            GrowerDerivedSettings fitted = GrowerDerivedDefaults.Derive(new GrowerConfig { MaxRamGb = 1.0 }, box);
            Assert.True(fitted.MinMemberSizeMm > 2.0);
            Assert.True(fitted.PredictedMemoryGb <= 1.0);
            Assert.Contains(fitted.Notes, n => n.Contains("increased", StringComparison.Ordinal));
        }

        // ----------------------------------------------------------------------------------------------------------
        // Helpers
        // ----------------------------------------------------------------------------------------------------------

        /// <summary>
        /// 16 × 8 × 14 mm block clamped on the lower half of x = 0 (z ∈ [0, 6]) with a 1 N tip load at the bottom of the
        /// x = 16 face and a floating, unloaded 4 × 4 × 3 NonDesign island near the far top corner (k = 9..11, outside the
        /// primary wall-to-tip load path). With <paramref name="selfWeight"/> the gravity is scaled (−10⁶ mm/s², so that
        /// the own weight of this small AlSi10Mg block is comparable to the tip load: the island weighs about 0.13 N);
        /// without it the island carries no load at all and stays disconnected.
        /// </summary>
        private static GrowerCase IslandCase(bool selfWeight)
        {
            const int nx = 16, ny = 8, nz = 14;
            var nd = new bool[nx * ny * nz];
            for (int k = 9; k < 12; k++)
                for (int j = 2; j < 6; j++)
                    for (int i = 11; i < 15; i++)
                        nd[i + nx * (j + ny * k)] = true;
            VoxelGrid grid = BoxGrid(nx, ny, nz, 1.0, new[] { 0.0, 0.0, 0.0 }, nd);
            var zones = new List<BoundaryZoneSpec>
            {
                Box("wall", new Vector3(0, 4, 3), new Vector3(0, 8, 6)),
                Box("tip", new Vector3(16, 4, 3), new Vector3(0, 4, 4))
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "wall", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -1.0 } }
            };
            ResolvedFemMaterial mat = Material(Metal);
            var spec = new FemLoadCaseSpec { BoundaryConditions = bcs, GravityMmS2 = selfWeight ? new[] { 0.0, 0.0, -1e6 } : null };
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, spec, zones, mat.DensityTonnePerMm3);
            return new GrowerCase(grid, IncompatibleVoxelElement.ForMaterial(1.0, mat), new[] { load });
        }

        private static string RepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "FluidForge.sln"))) dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("Repository root (FluidForge.sln) not found.");
        }

        private sealed record GrowerCase(VoxelGrid Grid, IncompatibleVoxelElement Element, VoxelLoadCase[] LoadCases);

        /// <summary>Clamped wall at x = 0, tip load −Z on a 4 × 4 mm patch at the middle of the x = L face.</summary>
        private static GrowerCase Cantilever(int nx, int ny, int nz, double h, double[]? buildDirection = null, double forceN = 100.0, double[]? gravityMmS2 = null)
        {
            double L = nx * h, B = ny * h, T = nz * h;
            VoxelGrid grid = buildDirection == null
                ? BoxGrid(nx, ny, nz, h, new[] { 0.0, 0.0, 0.0 })
                : VoxelGrid.FromStl(BoxStl(Vector3.Zero, new Vector3((float)L, (float)B, (float)T)), h, buildDirection);
            var zones = new List<BoundaryZoneSpec>
            {
                Box("wall", new Vector3(0, (float)(B / 2), (float)(T / 2)), new Vector3(0, (float)B, (float)T)),
                Box("tip", new Vector3((float)L, (float)(B / 2), (float)(T / 2)), new Vector3(0, 4, 4))
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "wall", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -forceN } }
                },
                GravityMmS2 = gravityMmS2
            };
            ResolvedFemMaterial mat = Material(Metal);
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);
            return new GrowerCase(grid, IncompatibleVoxelElement.ForMaterial(h, mat), new[] { load });
        }

        private static double SolidTipDisplacement(GrowerCase c)
        {
            var solver = new MatrixFreeMultigridSolver(c.Grid, c.Element, c.LoadCases[0].FixedDofs);
            VoxelSolveResult r = solver.Solve(c.LoadCases[0].AssembleLoad(c.Grid));
            DisplacementResponse d = DisplacementResponse.AtLoadZone(c.LoadCases[0], 0, "tip")!;
            double u = 0;
            for (int i = 0; i < r.Displacement.Length; i++) u += d.Selector[i] * r.Displacement[i];
            return u;
        }

        private NativeGrowerResult Run(GrowerCase c, GrowerConfig cfg)
        {
            var log = new List<string>();
            var withLog = new GrowerConfig
            {
                PrinterProcess = cfg.PrinterProcess, MinMemberSizeMm = cfg.MinMemberSizeMm, BridgeLengthMm = cfg.BridgeLengthMm,
                AllowedDisplacementMm = cfg.AllowedDisplacementMm, Requirements = cfg.Requirements, TargetVolumeFraction = cfg.TargetVolumeFraction,
                PreviousPrintedDensity = cfg.PreviousPrintedDensity, EnableOverhangFilter = cfg.EnableOverhangFilter,
                SupportNonDesignOverhangs = cfg.SupportNonDesignOverhangs, MaxIterations = cfg.MaxIterations,
                BuildDirection = cfg.BuildDirection, SelfWeight = cfg.SelfWeight, ComplianceLimitFactor = cfg.ComplianceLimitFactor,
                MaxDegreeOfParallelism = cfg.MaxDegreeOfParallelism, Log = log.Add
            };
            NativeGrowerResult r = new NativeGrowerEngine(c.Grid, c.Element, c.LoadCases, withLog).Run();
            foreach (string l in log) _output.WriteLine(l);
            return r;
        }

        private void Report(string name, NativeGrowerResult r)
        {
            IReadOnlyDictionary<string, double> m = r.Metrics;
            _output.WriteLine(Inv($"{name}: {r.Status}; {r.Iterations} it, material {m["TopoOpt_MaterialPercent"]:F2} %, thin {m["TopoOpt_OneVoxelFeaturePercent"]:F2} %, tips {m["TopoOpt_FreeTips"]}, components {m["TopoOpt_ConnectedComponents"]}, overhang {m["TopoOpt_OverhangViolationPercent"]:F2} %, {m["TopoOpt_WallTimeSeconds"]:F1} s"));
            foreach (GrowerRequirementReport q in r.Requirements)
                _output.WriteLine(Inv($"  {q.Name}: limit {q.Limit:G5}, before cut {q.RatioBeforeCut:P2}, after cut {q.RatioAfterCut:P2}, kappa {q.Kappa:G4}"));
        }

        private static ResolvedFemMaterial Material(string preset)
            => new FemMaterialOptions { Preset = preset, Model = FemMaterialModel.IsotropicLinear }.ResolveEffective();

        private static BoundaryZoneSpec Box(string name, Vector3 origin, Vector3 size)
            => new(name, BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: origin, SizeMm: size);

        private static VoxelGrid BoxGrid(int nx, int ny, int nz, double h, double[] origin, bool[]? nonDesign = null)
        {
            var active = new bool[nx * ny * nz];
            Array.Fill(active, true);
            return VoxelGrid.FromMasks(nx, ny, nz, origin, h, null, active, nonDesign);
        }

        /// <summary>Closed axis-aligned box (outward normals).</summary>
        private static List<StlTriangle> BoxStl(Vector3 lo, Vector3 hi)
        {
            Vector3 P(int i) => new((i & 1) == 0 ? lo.X : hi.X, (i & 2) == 0 ? lo.Y : hi.Y, (i & 4) == 0 ? lo.Z : hi.Z);
            int[][] quads = { new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 }, new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 } };
            var tris = new List<StlTriangle>();
            foreach (int[] q in quads)
            {
                tris.Add(new StlTriangle(P(q[0]), P(q[1]), P(q[2])));
                tris.Add(new StlTriangle(P(q[0]), P(q[2]), P(q[3])));
            }
            return tris;
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
