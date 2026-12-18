using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluidForge.Core;
using FluidForge.Projects.TwoTierRing;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// Lean three-domain measurement harness for the vascular kernel (plan V.8):
    /// feasibility, failure localisation (junction / port / boundary / edge), organic-morphology metrics
    /// and a random-design gallery export. Pure C# (no PicoGK), opt-in via <c>RUN_VASCULAR_GALLERY=1</c>.
    /// Env: <c>VASCULAR_GALLERY_N</c> (Halton samples per domain, default 300),
    /// <c>VASCULAR_GALLERY_TAG</c> (output sub-folder, default "dev"),
    /// <c>VASCULAR_GALLERY_TEARDROP=1</c> (adds Ring SmoothTeardrop45 suite).
    /// </summary>
    [Trait("Category", "AtlasV5")]
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularGalleryAtlas
    {
        private readonly ITestOutputHelper _output;
        public VascularGalleryAtlas(ITestOutputHelper output) => _output = output;

        internal static readonly (string Name, float Min, float Max, float Base)[] GenericAxes =
        {
            ("BranchingAlpha",       0.22f, 0.95f, 0.68f),
            ("TargetBranchAngleDeg", 20.0f, 110.0f, 75.0f),
            ("MinBendRadiusRatio",   1.35f, 2.60f, 1.70f),
            ("PathBalanceWeight",    0.00f, 1.00f, 0.25f),
            ("MurrayExponent",       2.00f, 3.20f, 2.35f),
            ("BaseChannelScale",     0.85f, 1.22f, 1.00f),
            ("ObstacleOverpassBias", -0.40f, 1.00f, 0.60f),
            ("HydraulicBalanceGain", 0.00f, 1.00f, 0.55f),
            ("ResidualThroatTilt",   -0.30f, 0.30f, 0.00f)
        };

        /// <summary>
        /// Search box declared by the compact Box1to6 fixture. The two largest-radius corners of the generic box
        /// (Murray exponent &lt; 2.3 and channel scale &gt; 1.12 give a 6.0-6.6 mm trunk next to 7 mm pillars with 2 mm
        /// clearance) are physically unroutable there (measured Halton-2000: 2.3 / 1.12 corner = 97.4 % feasible, the
        /// excluded corners 63 % / 62 %). A project declares such limits in its own parameter bounds; they are not an
        /// engine relaxation (hard gates unchanged), see plan 9.8.
        /// </summary>
        internal static readonly (string Name, float Min, float Max, float Base)[] BoxAxes = GenericAxes
            .Select(a => a.Name switch
            {
                "MurrayExponent" => (a.Name, 2.30f, a.Max, a.Base),
                "BaseChannelScale" => (a.Name, a.Min, 1.12f, a.Base),
                _ => a
            })
            .ToArray();

        internal sealed record Domain(
            string Name,
            (string Name, float Min, float Max, float Base)[] Axes,
            Func<Dictionary<string, float>, (KV.VascularProblemSpec Spec, KV.VascularSynthesisOptions Options)> Build);

        internal sealed record Row(
            string Domain, string Set, int Index, Dictionary<string, float> Params, bool Feasible,
            string FailedGates, string WorstGate, float WorstMargin, string FailLocation,
            float TotalLengthMm, float PressureDropPa, float FlowImbalanceCv,
            float MeanGenerations, int MaxGenerations, float MeanSpreadAngleDeg, float MaxParentTurnDeg,
            string Signature, double RuntimeMs);

        [OptInFact("RUN_VASCULAR_GALLERY", "the three-domain gallery atlas")]
        public void RunGalleryAtlas()
        {

            int n = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_GALLERY_N"), out int nv) ? Math.Max(12, nv) : 300;
            string tag = Environment.GetEnvironmentVariable("VASCULAR_GALLERY_TAG") is { Length: > 0 } t ? t : "dev";
            string outDir = Path.Combine(ResolveResultsDirectory(), $"gallery_{tag}");
            Directory.CreateDirectory(outDir);

            var domains = new List<Domain>
            {
                BuildRingDomain(KV.CrossSectionProfile.Circular),
                new("Box1to6", BoxAxes, p => (VascularKernelTests.CreateBoxCoolingManifold1to6Spec(), ToOptions(p))),
                new("Plate1to16", GenericAxes, p => (CreatePlate1to16Spec(), ToOptions(p)))
            };
            if (Environment.GetEnvironmentVariable("VASCULAR_GALLERY_TEARDROP") == "1")
                domains.Add(BuildRingDomain(KV.CrossSectionProfile.SmoothTeardrop45));

            var summaries = new Dictionary<string, object>(StringComparer.Ordinal);
            var gallery = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (Domain d in domains)
            {
                var samples = BuildSamples(d.Axes, n);
                var rows = new Row[samples.Count];
                var nets = new KV.VascularNetwork[samples.Count];
                Parallel.For(0, samples.Count, i =>
                {
                    var (set, idx, prms) = samples[i];
                    var sw = Stopwatch.StartNew();
                    var (spec, opt) = d.Build(prms);
                    KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
                    sw.Stop();
                    nets[i] = net;
                    rows[i] = MakeRow(d.Name, set, idx, prms, net, spec, sw.Elapsed.TotalMilliseconds);
                });

                WriteRowsCsv(Path.Combine(outDir, $"{d.Name}_atlas.csv"), rows, d.Axes.Select(a => a.Name).ToArray());

                // Single-threaded runtime (K6) on the first 40 Halton designs after JIT warm-up
                var seq = new List<double>(40);
                for (int w = 0; w < 3; w++) { var (sw0, ow0) = d.Build(samples[0].Params); KV.VascularEngine.Build(sw0, ow0); }
                foreach (var smp in samples.Where(x => x.Set == "Halton").Take(40))
                {
                    var sw = Stopwatch.StartNew(); var (sp, op) = d.Build(smp.Params); KV.VascularEngine.Build(sp, op); sw.Stop();
                    seq.Add(sw.Elapsed.TotalMilliseconds);
                }
                seq.Sort();
                summaries[d.Name] = new { Atlas = Summarize(rows), SeqMeanMs = Math.Round(seq.Average(), 1), SeqP95Ms = Math.Round(seq[(int)Math.Ceiling(0.95 * seq.Count) - 1], 1) };

                // Gallery: Base + first 11 Halton designs (deterministic, not cherry-picked)
                var items = new List<object>();
                for (int i = 0; i < samples.Count && items.Count < 12; i++)
                {
                    if (samples[i].Set != "Base" && !(samples[i].Set == "Halton" && samples[i].Index < 11)) continue;
                    string file = $"{d.Name}_{samples[i].Set}_{samples[i].Index:D3}.csv";
                    WriteCenterlineCsv(Path.Combine(outDir, file), nets[i].Graph);
                    Row r = rows[i];
                    items.Add(new { File = file, r.Set, r.Index, r.Feasible, r.WorstGate, r.FailLocation, r.FailedGates,
                        r.TotalLengthMm, r.PressureDropPa, r.FlowImbalanceCv, r.MeanGenerations, r.MeanSpreadAngleDeg, r.Signature,
                        Alpha = r.Params.GetValueOrDefault("BranchingAlpha") });
                }
                gallery[d.Name] = items;
                _output.WriteLine($"{d.Name}: {JsonSerializer.Serialize(summaries[d.Name])}");
            }

            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(outDir, "summary.json"), JsonSerializer.Serialize(summaries, jsonOpts));
            File.WriteAllText(Path.Combine(outDir, "gallery_meta.json"), JsonSerializer.Serialize(gallery, jsonOpts));
            _output.WriteLine($"Gallery atlas written to {outDir}");
        }

        // ------------------------------------------------------------------
        // Domains
        // ------------------------------------------------------------------

        internal static Domain BuildRingDomain(KV.CrossSectionProfile profile)
        {
            ProjectConfig project = LoadRingProject(profile);
            var axes = project.ParameterBounds
                .Select(kv => (kv.Key, kv.Value.Min, kv.Value.Max, project.BaseParameters.TryGetValue(kv.Key, out float b) ? b : 0.5f * (kv.Value.Min + kv.Value.Max)))
                .ToArray();
            string name = profile == KV.CrossSectionProfile.Circular ? "Ring" : "RingTeardrop";
            return new Domain(name, axes, prms => (TwoTierRingProblem.BuildSpec(project), TwoTierRingProblem.ToOptions(prms, project)));
        }

        internal static ProjectConfig LoadRingProject(KV.CrossSectionProfile profile)
        {
            string? dir = ProjectPaths.ResolveProjectDirectory("TwoTierRing");
            Assert.NotNull(dir);
            var def = new TwoTierRingProject();
            ProjectConfig project = JsonConfigLoader.Load(
                ProjectConfigDto.FromProjectConfig(def.CreateDefaults()),
                Path.Combine(dir!, ProjectPaths.ManifestFileName)).ToProjectConfig();
            float profVal = profile == KV.CrossSectionProfile.SmoothTeardrop45 ? 0f : 1f;
            project.OptimizationTargets = new Dictionary<string, float>(project.OptimizationTargets, StringComparer.Ordinal) { ["CrossSectionProfile"] = profVal };
            return project;
        }

        internal static KV.VascularSynthesisOptions ToOptions(Dictionary<string, float> p) => new(
            BranchingAlpha: p["BranchingAlpha"],
            TargetBranchAngleDeg: p["TargetBranchAngleDeg"],
            MinBendRadiusRatio: p["MinBendRadiusRatio"],
            PathBalanceWeight: p["PathBalanceWeight"],
            MurrayExponent: p["MurrayExponent"],
            BaseChannelScale: p["BaseChannelScale"],
            ObstacleOverpassBias: p["ObstacleOverpassBias"],
            HydraulicBalanceGain: p["HydraulicBalanceGain"],
            ResidualThroatTilt: p["ResidualThroatTilt"]);

        /// <summary>
        /// Reference Domain 3 (plan V.8): flat 140 x 120 x 32 mm spreader plate with 16 outlets distributed
        /// over an irregular 4x4 area grid on the bottom face and three pillars. A multi-level tree is required here.
        /// Height 32 mm: the largest DNA trunk (r = 7.2 mm + 3.2 mm wall = 20.7 mm outer diameter) keeps vertical room to
        /// branch; the first 24 mm draft tested extreme packing instead of branching.
        /// </summary>
        public static KV.VascularProblemSpec CreatePlate1to16Spec(
            KV.CrossSectionProfile profile = KV.CrossSectionProfile.Circular)
        {
            var inlets = new[] { new KV.VascularPort("inlet", new Vector3(0f, 0f, 16f), Vector3.UnitX, 6.0f, FlowWeight: 16.0f, StraightLeadInMm: 4.0f) };
            float[] xs = { 40f, 68f, 96f, 124f };
            float[] ys = { -45f, -15f, 15f, 45f };
            // Deterministic jitter so the outlet field is not a perfect lattice
            float[] jx = { 0f, 4f, -3f, 2f, -4f, 1f, 3f, -2f, 2f, -3f, 0f, 4f, -1f, 3f, -4f, 1f };
            float[] jy = { 3f, -2f, 4f, -3f, -1f, 3f, -4f, 2f, 4f, 0f, -3f, 1f, -2f, 4f, 2f, -3f };
            var outlets = new List<KV.VascularPort>(16);
            int k = 0;
            foreach (float x in xs)
                foreach (float y in ys)
                {
                    outlets.Add(new KV.VascularPort($"outlet_{k + 1:D2}", new Vector3(x + jx[k], y + jy[k], 0f), Vector3.UnitZ, 1.8f, FlowWeight: 1.0f, StraightLeadInMm: 3.0f));
                    k++;
                }
            var obstacles = new KV.VascularObstacleSpec[]
            {
                new("Pillar_A", new KV.CylinderObstacleSdf(new Vector3(54f, 30f, 0f), new Vector3(54f, 30f, 32f), 6.0f), 2.0f),
                new("Pillar_B", new KV.CylinderObstacleSdf(new Vector3(82f, -30f, 0f), new Vector3(82f, -30f, 32f), 6.0f), 2.0f),
                new("Pillar_C", new KV.CylinderObstacleSdf(new Vector3(110f, 0f, 0f), new Vector3(110f, 0f, 32f), 5.0f), 2.0f)
            };
            return new KV.VascularProblemSpec(
                Name: "Plate1to16",
                Inlets: inlets,
                Outlets: outlets,
                KeepIn: new KV.AxisAlignedBoxKeepIn(new Vector3(0f, -60f, 0f), new Vector3(140f, 60f, 32f)),
                Obstacles: obstacles,
                CostModifiers: Array.Empty<KV.ISdfCostModifier>(),
                CrossSection: KV.CrossSectionSpec.Create(profile, Vector3.UnitZ, aspect: 1.0f),
                WallThicknessEvaluator: r => Math.Clamp(1.8f + 0.25f * MathF.Max(0f, r - 1.8f), 1.8f, 3.5f),
                Limits: KV.VascularHardLimits.Default,
                RoutingUpAxis: Vector3.UnitZ);
        }

        // ------------------------------------------------------------------
        // Metrics
        // ------------------------------------------------------------------

        private static Row MakeRow(string domain, string set, int idx, Dictionary<string, float> prms,
            KV.VascularNetwork net, KV.VascularProblemSpec spec, double ms)
        {
            GraphMetrics m = ComputeMetrics(net.Graph);
            var failed = net.Quality.Gates.Where(g => !g.Passed).ToArray();
            KV.VascularGateResult worst = net.Quality.Gates.OrderBy(g => g.NormalizedMargin).First();
            string loc = net.Quality.IsFeasible ? "" : ClassifyLocation(net.Graph, spec, failed.OrderBy(g => g.NormalizedMargin).First());
            return new Row(domain, set, idx, prms, net.Quality.IsFeasible,
                string.Join('|', failed.Select(g => g.Name)), net.Quality.IsFeasible ? "" : worst.Name, worst.NormalizedMargin, loc,
                m.TotalLengthMm, net.PredictedPressureDropPa, net.PredictedFlowImbalanceCv,
                m.MeanGenerations, m.MaxGenerations, m.MeanSpreadAngleDeg, m.MaxParentTurnDeg, m.Signature, ms);
        }

        /// <summary>Classifies where the worst failing gate was measured: Junction, Port, Boundary, Edge or Global.</summary>
        internal static string ClassifyLocation(KV.VascularTopologyGraph g, KV.VascularProblemSpec spec, KV.VascularGateResult gate)
        {
            if (gate.Name == "FluidVolumeBounds") return "Global";
            Vector3 p = gate.Location;
            foreach (KV.VascularGraphNode node in g.Nodes)
            {
                if (node.Kind != KV.VascularNodeKind.Junction) continue;
                float rMax = 0f;
                foreach (int e in node.IncidentEdgeIds) rMax = MathF.Max(rMax, MathF.Max(g.Edges[e].StartRadiusMm, g.Edges[e].EndRadiusMm));
                if (Vector3.Distance(p, node.Position) <= 3.0f * rMax + 4.0f) return "Junction";
            }
            foreach (KV.VascularGraphNode node in g.Nodes)
            {
                if (node.Kind == KV.VascularNodeKind.Junction) continue;
                KV.VascularPort port = node.Kind == KV.VascularNodeKind.Inlet ? spec.Inlets[node.PortIndex] : spec.Outlets[node.PortIndex];
                if (Vector3.Distance(p, node.Position) <= port.StraightLeadInMm + 2.0f * port.RadiusMm + 6.0f) return "Port";
            }
            return gate.Name is "KeepInClearance" or "ObstacleClearance" ? "Boundary" : "Edge";
        }

        internal readonly record struct GraphMetrics(float TotalLengthMm, float MeanGenerations, int MaxGenerations,
            float MeanSpreadAngleDeg, float MaxParentTurnDeg, string Signature);

        internal static GraphMetrics ComputeMetrics(KV.VascularTopologyGraph g)
        {
            float total = 0f;
            foreach (var e in g.Edges) total += PolyLen(e.Points);
            var children = new List<int>[g.Nodes.Count];
            var parentEdge = new int[g.Nodes.Count];
            Array.Fill(parentEdge, -1);
            for (int i = 0; i < children.Length; i++) children[i] = new List<int>(2);
            foreach (var e in g.Edges) { children[e.StartNodeId].Add(e.Id); parentEdge[e.EndNodeId] = e.Id; }

            int outCnt = 0, genSum = 0, genMax = 0;
            foreach (var node in g.Nodes)
            {
                if (node.Kind != KV.VascularNodeKind.Outlet) continue;
                int gens = 0, cur = node.Id, guard = 0;
                while (parentEdge[cur] >= 0 && guard++ < g.Edges.Count) { cur = g.Edges[parentEdge[cur]].StartNodeId; if (g.Nodes[cur].Kind == KV.VascularNodeKind.Junction) gens++; }
                genSum += gens; genMax = Math.Max(genMax, gens); outCnt++;
            }

            float spreadSum = 0f, maxTurn = 0f; int spreadCnt = 0;
            foreach (var node in g.Nodes)
            {
                if (node.Kind != KV.VascularNodeKind.Junction || children[node.Id].Count < 2) continue;
                var dirs = children[node.Id].Select(eId => DirectionAt(g.Edges[eId].Points, 6.0f)).ToArray();
                for (int a = 0; a < dirs.Length; a++)
                    for (int b = a + 1; b < dirs.Length; b++) { spreadSum += AngleDeg(dirs[a], dirs[b]); spreadCnt++; }
                if (parentEdge[node.Id] >= 0)
                {
                    var pp = g.Edges[parentEdge[node.Id]].Points;
                    Vector3 tIn = Vector3.Normalize(pp[^1] - pp[^2]);
                    foreach (Vector3 d in dirs) maxTurn = MathF.Max(maxTurn, AngleDeg(tIn, d));
                }
            }

            string sig = "";
            foreach (var node in g.Nodes)
                if (node.Kind == KV.VascularNodeKind.Inlet) sig += Signature(node.Id, g, children);
            return new GraphMetrics(total, outCnt > 0 ? genSum / (float)outCnt : 0f, genMax,
                spreadCnt > 0 ? spreadSum / spreadCnt : 0f, maxTurn, sig);
        }

        private static string Signature(int nodeId, KV.VascularTopologyGraph g, List<int>[] children)
        {
            var node = g.Nodes[nodeId];
            if (node.Kind == KV.VascularNodeKind.Outlet) return node.PortIndex.ToString(CultureInfo.InvariantCulture);
            var parts = children[nodeId].Select(e => Signature(g.Edges[e].EndNodeId, g, children)).OrderBy(s => s, StringComparer.Ordinal);
            string inner = string.Join(",", parts);
            return node.Kind == KV.VascularNodeKind.Inlet ? inner : "(" + inner + ")";
        }

        private static Vector3 DirectionAt(IReadOnlyList<Vector3> pts, float s)
        {
            float acc = 0f;
            for (int i = 1; i < pts.Count; i++)
            {
                acc += Vector3.Distance(pts[i - 1], pts[i]);
                if (acc >= s || i == pts.Count - 1) { Vector3 d = pts[i] - pts[0]; return d.LengthSquared() > 1e-8f ? Vector3.Normalize(d) : Vector3.UnitX; }
            }
            return Vector3.UnitX;
        }

        private static float AngleDeg(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f)) * 180f / MathF.PI;
        private static float PolyLen(IReadOnlyList<Vector3> p) { float s = 0f; for (int i = 1; i < p.Count; i++) s += Vector3.Distance(p[i - 1], p[i]); return s; }

        // ------------------------------------------------------------------
        // Sampling, summary & IO
        // ------------------------------------------------------------------

        internal static List<(string Set, int Index, Dictionary<string, float> Params)> BuildSamples(
            (string Name, float Min, float Max, float Base)[] axes, int n)
        {
            var baseD = axes.ToDictionary(a => a.Name, a => a.Base, StringComparer.Ordinal);
            var list = new List<(string, int, Dictionary<string, float>)> { ("Base", 0, new Dictionary<string, float>(baseD, StringComparer.Ordinal)) };
            var mid = axes.ToDictionary(a => a.Name, a => 0.5f * (a.Min + a.Max), StringComparer.Ordinal);
            list.Add(("Mid", 0, mid));
            for (int k = 0; k < n; k++)
            {
                var d = new Dictionary<string, float>(baseD, StringComparer.Ordinal);
                for (int dim = 0; dim < axes.Length; dim++)
                    d[axes[dim].Name] = axes[dim].Min + (float)Halton(k + 21, dim) * (axes[dim].Max - axes[dim].Min);
                list.Add(("Halton", k, d));
            }
            return list;
        }

        private static object Summarize(Row[] rows)
        {
            var halton = rows.Where(r => r.Set == "Halton").ToArray();
            var fails = halton.Where(r => !r.Feasible).ToArray();
            var times = rows.Select(r => r.RuntimeMs).OrderBy(x => x).ToArray();
            var first200 = halton.Take(200).ToArray();
            return new
            {
                N = halton.Length,
                FeasiblePct = Math.Round(100.0 * halton.Count(r => r.Feasible) / Math.Max(1, halton.Length), 2),
                BaseFeasible = rows.First(r => r.Set == "Base").Feasible,
                BaseWorst = rows.First(r => r.Set == "Base").WorstGate,
                MidFeasible = rows.First(r => r.Set == "Mid").Feasible,
                MidWorst = rows.First(r => r.Set == "Mid").WorstGate,
                WorstGateHistogram = fails.GroupBy(r => r.WorstGate).OrderByDescending(gr => gr.Count()).ToDictionary(gr => gr.Key, gr => gr.Count()),
                AnyGateFailHistogram = fails.SelectMany(r => r.FailedGates.Split('|')).GroupBy(x => x).OrderByDescending(gr => gr.Count()).ToDictionary(gr => gr.Key, gr => gr.Count()),
                FailLocationHistogram = fails.GroupBy(r => r.FailLocation).OrderByDescending(gr => gr.Count()).ToDictionary(gr => gr.Key, gr => gr.Count()),
                JunctionFailSharePct = fails.Length > 0 ? Math.Round(100.0 * fails.Count(r => r.FailLocation == "Junction") / fails.Length, 1) : 0.0,
                DistinctTopologies200 = first200.Select(r => r.Signature).Distinct(StringComparer.Ordinal).Count(),
                MeanGenerations = Math.Round(halton.Average(r => (double)r.MeanGenerations), 2),
                MeanMaxGenerations = Math.Round(halton.Average(r => (double)r.MaxGenerations), 2),
                MeanSpreadAngleDeg = Math.Round(halton.Average(r => (double)r.MeanSpreadAngleDeg), 1),
                MeanMaxParentTurnDeg = Math.Round(halton.Average(r => (double)r.MaxParentTurnDeg), 1),
                StdTotalLengthMm = Math.Round(Std(first200.Select(r => (double)r.TotalLengthMm)), 1),
                MeanPressureDropPa = Math.Round(halton.Where(r => r.Feasible).Select(r => (double)r.PressureDropPa).DefaultIfEmpty(0).Average(), 1),
                MeanRuntimeMs = Math.Round(times.Average(), 1),
                P95RuntimeMs = Math.Round(times[(int)Math.Min(times.Length - 1, Math.Ceiling(0.95 * times.Length) - 1)], 1)
            };
        }

        private static void WriteRowsCsv(string path, Row[] rows, string[] names)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder("Domain,Set,Index");
            foreach (string nm in names) sb.Append(',').Append(nm);
            sb.Append(",Feasible,WorstGate,WorstMargin,FailLocation,FailedGates,TotalLengthMm,PressureDropPa,FlowImbalanceCv,MeanGenerations,MaxGenerations,MeanSpreadAngleDeg,MaxParentTurnDeg,Signature,RuntimeMs\n");
            foreach (Row r in rows)
            {
                sb.Append(r.Domain).Append(',').Append(r.Set).Append(',').Append(r.Index);
                foreach (string nm in names) sb.Append(',').Append(r.Params[nm].ToString("G6", ci));
                sb.Append(',').Append(r.Feasible ? 1 : 0).Append(',').Append(r.WorstGate).Append(',').Append(r.WorstMargin.ToString("G5", ci))
                  .Append(',').Append(r.FailLocation).Append(',').Append(r.FailedGates)
                  .Append(',').Append(r.TotalLengthMm.ToString("F1", ci)).Append(',').Append(r.PressureDropPa.ToString("F1", ci))
                  .Append(',').Append(r.FlowImbalanceCv.ToString("F4", ci)).Append(',').Append(r.MeanGenerations.ToString("F2", ci))
                  .Append(',').Append(r.MaxGenerations).Append(',').Append(r.MeanSpreadAngleDeg.ToString("F1", ci))
                  .Append(',').Append(r.MaxParentTurnDeg.ToString("F1", ci)).Append(",\"").Append(r.Signature).Append('"')
                  .Append(',').Append(r.RuntimeMs.ToString("F1", ci)).Append('\n');
            }
            File.WriteAllText(path, sb.ToString());
        }

        internal static void WriteCenterlineCsv(string path, KV.VascularTopologyGraph graph)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder("edge,parent,child,k,x,y,z,r\n");
            foreach (KV.VascularGraphEdge e in graph.Edges)
                for (int k = 0; k < e.Points.Count; k++)
                {
                    Vector3 pt = e.Points[k];
                    float r = k < e.RadiiMm.Count ? e.RadiiMm[k] : e.EndRadiusMm;
                    sb.Append(e.Id).Append(',').Append(e.StartNodeId).Append(',').Append(e.EndNodeId).Append(',').Append(k).Append(',')
                      .Append(pt.X.ToString("F3", ci)).Append(',').Append(pt.Y.ToString("F3", ci)).Append(',')
                      .Append(pt.Z.ToString("F3", ci)).Append(',').Append(r.ToString("F3", ci)).Append('\n');
                }
            File.WriteAllText(path, sb.ToString());
        }

        internal static double Halton(int index, int dim)
        {
            int[] primes = { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41 };
            int b = primes[dim % primes.Length];
            double f = 1.0, r = 0.0;
            for (int i = index; i > 0; i /= b) { f /= b; r += f * (i % b); }
            return r;
        }

        private static double Std(IEnumerable<double> v)
        {
            var a = v.ToArray();
            if (a.Length < 2) return 0.0;
            double m = a.Average();
            return Math.Sqrt(a.Sum(x => (x - m) * (x - m)) / (a.Length - 1));
        }

        internal static string ResolveResultsDirectory()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "FluidForge.sln"))) dir = Path.GetDirectoryName(dir);
            return Path.Combine(dir ?? Directory.GetCurrentDirectory(), "results", "Vascular_v5_preview");
        }
    }
}
