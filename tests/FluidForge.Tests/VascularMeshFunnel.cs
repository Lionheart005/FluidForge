using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Projects.TwoTierRing;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// K8 measurement (plan 9.9.4 / 9.10): pushes NEW feasible Halton designs (index &gt;= <c>VASCULAR_FUNNEL_START</c>, default
    /// 2000, i.e. never part of the Halton-2000 atlases) of Ring / Box1to6 / Plate1to16 through the production fluid export and
    /// the production OpenFOAM mesher of the TwoTierRing project (its preset,
    /// <c>snappyHexMesh</c> + <c>checkMesh</c> gate), then optionally runs <c>simpleFoam</c> on a quantile-spread subset and
    /// compares the CFD pressure drop (mass-flux weighted total pressure) with the 1D <c>PredictedPressureDropPa</c>
    /// (Spearman) and fits the junction loss scale A_zeta.
    /// Opt-in: <c>RUN_VASCULAR_MESH_FUNNEL=1</c>. Env: <c>VASCULAR_FUNNEL_TAG</c>, <c>VASCULAR_FUNNEL_COUNTS</c>
    /// (default <c>Ring=30,Box1to6=10,Plate1to16=10</c>), <c>VASCULAR_FUNNEL_START</c>, <c>VASCULAR_FUNNEL_MESH</c> (0 = export
    /// only), <c>VASCULAR_FUNNEL_CORES</c> (MPI cores), <c>VASCULAR_FUNNEL_CFD</c> (number of Ring designs for the CFD check,
    /// picked from the meshed designs over the 1D dP quantiles; 0 = none), <c>VASCULAR_FUNNEL_CFD_ONLY</c> (comma-separated
    /// Halton indices: only these Ring designs, export + mesh + CFD). Needs PicoGK (xvfb) and OpenFOAM for meshing.
    /// </summary>
    [Trait("Category", "AtlasV5")]
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularMeshFunnel
    {
        private readonly ITestOutputHelper _output;
        public VascularMeshFunnel(ITestOutputHelper output) => _output = output;

        private sealed class Row
        {
            public string Domain = "", Id = "", Status = "", Reason = "";
            public int Index;
            public float DpPa1D, Cv1D;
            public double ExportSec, MeshSec, CfdSec;
            public float Cells = float.NaN, NonOrthoMax = float.NaN, LayerCoverage = float.NaN, Fallback = float.NaN;
            public float CfdDpPa = float.NaN, CfdConverged = float.NaN, CfdMassBalance = float.NaN, CfdImbalance = float.NaN;
            public string StlPath = "", CaseDir = "";
            public GeometryResult? Geometry;
            public KV.VascularTopologyGraph? Graph;
            public KV.VascularProblemSpec? Spec;
            public Dictionary<string, float> Params = new(StringComparer.Ordinal);
        }

        [OptInFact("RUN_VASCULAR_MESH_FUNNEL", "the mesh funnel (needs PicoGK + OpenFOAM)")]
        public void RunMeshFunnel()
        {

            string tag = Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_TAG") is { Length: > 0 } t ? t : "dev";
            int start = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_START"), out int sv) ? sv : 2000;
            bool mesh = Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_MESH") != "0";
            int cfdN = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_CFD"), out int cv) ? cv : 0;
            int[] cfdOnly = (Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_CFD_ONLY") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            var counts = ParseCounts(Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_COUNTS") ?? "Ring=30,Box1to6=10,Plate1to16=10");
            if (cfdOnly.Length > 0) counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["Ring"] = cfdOnly.Length };

            string outDir = Path.Combine(VascularGalleryAtlas.ResolveResultsDirectory(), $"mesh_funnel_{tag}");
            string workDir = Path.Combine(outDir, "work");
            Directory.CreateDirectory(workDir);

            var definition = new TwoTierRingProject();
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, null);
            if (int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_FUNNEL_CORES"), out int cores) && cores > 0)
                context.Simulation.MpiCores = cores;
            SolverStage stage = definition.CreateStages(context)[0];
            var simContext = new SimulationContext(context.Simulation, context.Project, workDir);
            float voxel = VoxelResolutionAdvisor.Resolve(context.Simulation, context.Project, new[] { stage });
            _output.WriteLine($"Funnel '{tag}': voxel {voxel:0.###} mm, MPI cores {context.Simulation.MpiCores}, mesh={mesh}, start index {start}");

            var domains = new List<VascularGalleryAtlas.Domain>
            {
                VascularGalleryAtlas.BuildRingDomain(KV.CrossSectionProfile.Circular),
                new("Box1to6", VascularGalleryAtlas.BoxAxes, p => (VascularKernelTests.CreateBoxCoolingManifold1to6Spec(), VascularGalleryAtlas.ToOptions(p))),
                new("Plate1to16", VascularGalleryAtlas.GenericAxes, p => (VascularGalleryAtlas.CreatePlate1to16Spec(), VascularGalleryAtlas.ToOptions(p)))
            };

            var rows = new List<Row>();
            definition.CreateKernel().RunHosted(voxel, () =>
            {
                foreach (VascularGalleryAtlas.Domain d in domains)
                {
                    if (!counts.TryGetValue(d.Name, out int want) || want <= 0) continue;
                    IEnumerable<int> indices = cfdOnly.Length > 0 && d.Name == "Ring" ? cfdOnly : Enumerable.Range(start, 40 * want);
                    int got = 0, infeasible = 0;
                    foreach (int k in indices)
                    {
                        if (got >= want) break;
                        var prms = d.Axes.ToDictionary(a => a.Name, a => a.Base, StringComparer.Ordinal);
                        for (int dim = 0; dim < d.Axes.Length; dim++)
                            prms[d.Axes[dim].Name] = d.Axes[dim].Min + (float)VascularGalleryAtlas.Halton(k + 21, dim) * (d.Axes[dim].Max - d.Axes[dim].Min);
                        Row? row = ExportDesign(d, k, prms, workDir);
                        if (row == null) { infeasible++; continue; }
                        got++;
                        rows.Add(row);
                        _output.WriteLine($"{row.Id}: export {row.Status} dP1D {row.DpPa1D:0} Pa ({row.ExportSec:0.0} s) {row.Reason}");
                    }
                    _output.WriteLine($"{d.Name}: {got} feasible new designs exported, {infeasible} infeasible skipped");
                }
            });

            if (mesh)
            {
                foreach (Row row in rows.Where(r => r.Status == "exported"))
                {
                    MeshDesign(row, stage, simContext, context.Simulation);
                    _output.WriteLine($"{row.Id}: mesh {row.Status} cells {row.Cells:0} nonOrtho {row.NonOrthoMax:0.0} layers {row.LayerCoverage:0.0}% fallback {row.Fallback} ({row.MeshSec:0} s) {row.Reason}");
                }
            }
            WriteRows(Path.Combine(outDir, "funnel.csv"), rows);

            List<Row> meshed = rows.Where(r => r.Status == "meshed").ToList();
            if (mesh)
            {
                foreach (var g in rows.GroupBy(r => r.Domain))
                    _output.WriteLine($"FUNNEL {g.Key}: meshed {g.Count(r => r.Status == "meshed")}/{g.Count()}");
                _output.WriteLine($"FUNNEL TOTAL: meshed {meshed.Count}/{rows.Count} = {100.0 * meshed.Count / Math.Max(1, rows.Count):0.0} %");
            }

            List<Row> cfd = cfdOnly.Length > 0
                ? meshed.Where(r => r.Domain == "Ring").ToList()
                : PickQuantileSpread(meshed.Where(r => r.Domain == "Ring").ToList(), cfdN);
            if (cfd.Count == 0) return;

            foreach (Row row in cfd)
            {
                SolveDesign(row, stage, context.Simulation, workDir);
                _output.WriteLine($"{row.Id}: CFD dP {row.CfdDpPa:0.0} Pa vs 1D {row.DpPa1D:0.0} Pa, converged {row.CfdConverged}, massBalance {row.CfdMassBalance:0.0000} ({row.CfdSec / 60:0.0} min) {row.Reason}");
                WriteRows(Path.Combine(outDir, "cfd.csv"), cfd);
            }
            WriteCalibration(Path.Combine(outDir, "cfd_summary.txt"), cfd.Where(r => float.IsFinite(r.CfdDpPa) && r.CfdDpPa > 0f).ToList());
        }

        private static Row? ExportDesign(
            VascularGalleryAtlas.Domain d, int k, Dictionary<string, float> prms, string workDir)
        {
            var row = new Row { Domain = d.Name, Index = k, Id = $"{d.Name}_H{k}", Params = prms };
            string dir = Path.Combine(workDir, row.Id);
            var sw = Stopwatch.StartNew();
            var (spec, opt) = d.Build(prms);
            KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt, null, d.Name == "Ring" ? TwoTierRingProblem.Fluid : null);
            if (!net.Quality.IsFeasible) return null;
            row.Graph = net.Graph; row.Spec = spec;
            row.DpPa1D = net.PredictedPressureDropPa; row.Cv1D = net.PredictedFlowImbalanceCv;
            try
            {
                InternalFlowExportResult ex = VascularFluidDomainExporter.Export(net.Graph, spec, dir, $"Model_Gen0_Var{k + 2}");
                row.Geometry = ex.ToGeometryResult();
                row.StlPath = row.Geometry.StlPath; row.Status = "exported";
            }
            catch (Exception ex) { row.Status = "export_failed"; row.Reason = Short(ex.Message); }
            row.ExportSec = sw.Elapsed.TotalSeconds;
            return row;
        }

        private void MeshDesign(Row row, SolverStage stage, SimulationContext simContext, SimulationConfig config)
        {
            var sw = Stopwatch.StartNew();
            string dir = Path.GetDirectoryName(row.StlPath)!;
            try
            {
                var request = new MeshRequest(row.StlPath, 0, row.Index + 2, config, 1.0f, dir,
                    simContext.EffectiveMeshRefinementFactor, Geometry: row.Geometry);
                row.CaseDir = stage.Mesher.GenerateMesh(request);
                if (stage.Mesher is IMeshMetricsSource m)
                {
                    IReadOnlyDictionary<string, float> mm = m.LastMeshMetrics;
                    row.Cells = Get(mm, "MeshCells"); row.NonOrthoMax = Get(mm, "MeshNonOrthoMax");
                    row.LayerCoverage = Get(mm, "BoundaryLayerCoveragePct"); row.Fallback = Get(mm, ModelRecord.MeshFallbackKey);
                    _meshMetrics[row.Id] = new Dictionary<string, float>(mm, StringComparer.Ordinal);
                }
                bool fallback = float.IsFinite(row.Fallback) && row.Fallback > 0.5f;
                row.Status = fallback ? "mesh_fallback" : "meshed";
            }
            catch (Exception ex)
            {
                row.Status = "mesh_failed";
                row.Reason = Short(ex.Message);
            }
            row.MeshSec = sw.Elapsed.TotalSeconds;
        }

        private readonly Dictionary<string, Dictionary<string, float>> _meshMetrics = new(StringComparer.Ordinal);

        private void SolveDesign(Row row, SolverStage stage, SimulationConfig config, string workDir)
        {
            var sw = Stopwatch.StartNew();
            var record = new ModelRecord { Iteration = 0, Variant = row.Index + 2, StlPath = row.StlPath, MeshPath = row.CaseDir };
            foreach (var kv in row.Params) record.ActiveParameters[kv.Key] = kv.Value;
            if (_meshMetrics.TryGetValue(row.Id, out var mm))
                foreach (var kv in mm) record.PassiveParameters[kv.Key] = kv.Value;
            try
            {
                stage.Solver.Solve(row.CaseDir, record, config, workDir);
                row.CfdDpPa = Get(record.PassiveParameters, "PressureDrop");
                if (!float.IsFinite(row.CfdDpPa))
                    row.CfdDpPa = record.Objectives.FirstOrDefault(o => o.Name == "PressureDrop") is { } ov ? ov.Value : float.NaN;
                row.CfdConverged = Get(record.PassiveParameters, "OpenFoam_Converged");
                row.CfdMassBalance = Get(record.PassiveParameters, "MassBalanceError");
                row.CfdImbalance = Get(record.PassiveParameters, "FlowImbalance");
                if (record.SimulationFailed) row.Reason = "simulation_failed";
            }
            catch (Exception ex) { row.Reason = Short(ex.Message); }
            row.CfdSec = sw.Elapsed.TotalSeconds;
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(row.StlPath)!, "cfd_record.txt"),
                record.PassiveParameters.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}={kv.Value.ToString("G9", CultureInfo.InvariantCulture)}"));
        }

        /// <summary>Picks <paramref name="n"/> designs spread over the 1D dP quantiles (min, max and evenly in between).</summary>
        internal static List<T> PickQuantileSpreadBy<T>(List<T> items, int n, Func<T, float> key)
        {
            if (n <= 0 || items.Count == 0) return new List<T>();
            var sorted = items.OrderBy(key).ToList();
            if (n >= sorted.Count) return sorted;
            if (n == 1) return new List<T> { sorted[sorted.Count / 2] };
            var picked = new List<T>(n);
            for (int i = 0; i < n; i++)
            {
                int idx = (int)Math.Round(i * (sorted.Count - 1) / (double)(n - 1));
                if (!picked.Contains(sorted[idx])) picked.Add(sorted[idx]);
            }
            return picked;
        }

        private static List<Row> PickQuantileSpread(List<Row> items, int n) => PickQuantileSpreadBy(items, n, r => r.DpPa1D);

        private void WriteCalibration(string path, List<Row> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"n = {rows.Count}");
            if (rows.Count >= 3)
            {
                double rho = Spearman(rows.Select(r => (double)r.DpPa1D).ToArray(), rows.Select(r => (double)r.CfdDpPa).ToArray());
                sb.AppendLine($"Spearman(1D, CFD) at A_zeta = 1: {rho:0.000}");
                // A_zeta = junction loss scale of the 1D model: minimize sum (ln(dP1D(s)/dP_CFD))^2 by golden section on [0, 6]
                double Cost(double s) => rows.Sum(r =>
                {
                    float dp = KV.VascularHydraulics1D.Evaluate(r.Graph!, r.Spec!, KV.VascularFluidProperties.WaterDefault with { JunctionLossScale = (float)s }).TotalPressureDropPa;
                    double e = Math.Log(Math.Max(1e-6, dp) / r.CfdDpPa);
                    return e * e;
                });
                double a = 0.0, b = 6.0, g = (Math.Sqrt(5) - 1) / 2;
                double c = b - g * (b - a), d = a + g * (b - a);
                for (int i = 0; i < 60; i++)
                {
                    if (Cost(c) < Cost(d)) b = d; else a = c;
                    c = b - g * (b - a); d = a + g * (b - a);
                }
                double sBest = 0.5 * (a + b);
                double[] calibrated = rows.Select(r => (double)KV.VascularHydraulics1D.Evaluate(r.Graph!, r.Spec!,
                    KV.VascularFluidProperties.WaterDefault with { JunctionLossScale = (float)sBest }).TotalPressureDropPa).ToArray();
                double rhoCal = Spearman(calibrated, rows.Select(r => (double)r.CfdDpPa).ToArray());
                double rmsBefore = Math.Sqrt(Cost(1.0) / rows.Count), rmsAfter = Math.Sqrt(Cost(sBest) / rows.Count);
                sb.AppendLine($"A_zeta (least squares in log ratio, range [0, 6]): {sBest:0.000}");
                sb.AppendLine($"RMS log error: {rmsBefore:0.000} at A_zeta = 1 -> {rmsAfter:0.000} at A_zeta = {sBest:0.000}");
                sb.AppendLine($"Spearman(1D calibrated, CFD): {rhoCal:0.000}");
                sb.AppendLine("Id,dP1D_Pa,dP1D_cal_Pa,dPCFD_Pa,ratio_CFD_over_1D");
                for (int i = 0; i < rows.Count; i++)
                    sb.AppendLine(string.Join(",", rows[i].Id, F(rows[i].DpPa1D), F(calibrated[i]), F(rows[i].CfdDpPa), F(rows[i].CfdDpPa / rows[i].DpPa1D)));
            }
            File.WriteAllText(path, sb.ToString());
            _output.WriteLine(sb.ToString());
        }

        internal static double Spearman(double[] x, double[] y)
        {
            double[] rx = Ranks(x), ry = Ranks(y);
            double mx = rx.Average(), my = ry.Average();
            double sxy = 0, sxx = 0, syy = 0;
            for (int i = 0; i < x.Length; i++) { sxy += (rx[i] - mx) * (ry[i] - my); sxx += (rx[i] - mx) * (rx[i] - mx); syy += (ry[i] - my) * (ry[i] - my); }
            return sxx > 0 && syy > 0 ? sxy / Math.Sqrt(sxx * syy) : double.NaN;
        }

        private static double[] Ranks(double[] v)
        {
            int[] order = Enumerable.Range(0, v.Length).OrderBy(i => v[i]).ToArray();
            var r = new double[v.Length];
            for (int i = 0; i < order.Length;)
            {
                int j = i;
                while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
                double avg = 0.5 * (i + j) + 1.0;
                for (int m = i; m <= j; m++) r[order[m]] = avg;
                i = j + 1;
            }
            return r;
        }

        private static Dictionary<string, int> ParseCounts(string s) => s
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('='))
            .ToDictionary(p => p[0].Trim(), p => int.Parse(p[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);

        private static float Get(IReadOnlyDictionary<string, float> d, string key) => d.TryGetValue(key, out float v) ? v : float.NaN;
        private static string Short(string s) => s.Replace('\n', ' ').Replace('\r', ' ').Replace(',', ';') is var x && x.Length > 220 ? x[..220] : s.Replace('\n', ' ').Replace('\r', ' ').Replace(',', ';');
        private static string F(double v) => v.ToString("G6", CultureInfo.InvariantCulture);

        private static void WriteRows(string path, List<Row> rows)
        {
            var sb = new StringBuilder();
            string[] pn = rows.SelectMany(r => r.Params.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            sb.AppendLine("Domain,Id,HaltonIndex,Status,DpPa1D,Cv1D,Cells,NonOrthoMax,LayerCoveragePct,MeshFallback,ExportSec,MeshSec,CfdDpPa,CfdConverged,CfdMassBalance,CfdFlowImbalance,CfdSec,Reason," + string.Join(",", pn));
            foreach (Row r in rows)
                sb.AppendLine(string.Join(",", new[]
                {
                    r.Domain, r.Id, r.Index.ToString(CultureInfo.InvariantCulture), r.Status, F(r.DpPa1D), F(r.Cv1D), F(r.Cells), F(r.NonOrthoMax),
                    F(r.LayerCoverage), F(r.Fallback), F(r.ExportSec), F(r.MeshSec), F(r.CfdDpPa), F(r.CfdConverged), F(r.CfdMassBalance),
                    F(r.CfdImbalance), F(r.CfdSec), r.Reason
                }.Concat(pn.Select(n => r.Params.TryGetValue(n, out float v) ? F(v) : ""))));
            File.WriteAllText(path, sb.ToString());
        }
    }
}
