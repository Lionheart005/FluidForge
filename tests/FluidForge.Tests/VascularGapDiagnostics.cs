using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// Opt-in diagnostic (RUN_VASCULAR_DIAG=1): for failing gallery-atlas designs, reports which edge pair produces the
    /// worst sub-gap (sibling / parent-child / unrelated) and at which arc distance from the shared node.
    /// </summary>
    [Trait("Category", "AtlasV5")]
    public sealed class VascularGapDiagnostics
    {
        private readonly ITestOutputHelper _out;
        public VascularGapDiagnostics(ITestOutputHelper output) => _out = output;

        [OptInFact("RUN_VASCULAR_DIAG", "the vascular gap diagnostics")]
        public void ClassifyWorstGapPairs()
        {
            string domain = Environment.GetEnvironmentVariable("VASCULAR_DIAG_DOMAIN") ?? "Ring";
            var hist = new Dictionary<string, int>();
            int shown = 0;
            for (int k = 0; k < 120; k++)
            {
                var (spec, opt) = Build(domain, k);
                KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
                if (net.Quality.IsFeasible) continue;
                var g = net.Graph;
                float limit = (spec.Limits ?? KV.VascularHardLimits.Default).MinUnbundledGapMm;
                (float gap, int ea, int eb, float sa, float sb) worst = (99f, -1, -1, 0, 0);
                for (int i = 0; i < g.Edges.Count; i++)
                    for (int j = i + 1; j < g.Edges.Count; j++)
                    {
                        var A = g.Edges[i]; var B = g.Edges[j];
                        float[] arcA = Arcs(A.Points), arcB = Arcs(B.Points);
                        bool sib = A.StartNodeId == B.StartNodeId, chain = A.EndNodeId == B.StartNodeId || B.EndNodeId == A.StartNodeId;
                        for (int a = 0; a < A.Points.Count; a += 2)
                            for (int b = 0; b < B.Points.Count; b += 2)
                            {
                                float sa = arcA[a], sb = arcB[b];
                                float rA = A.RadiiMm[a], rB = B.RadiiMm[b];
                                if (sib)
                                {
                                    float zone = KV.VascularQualityEvaluator.JunctionBlendRadiusMm(Math.Max(A.StartRadiusMm, B.StartRadiusMm), Math.Min(rA, rB), limit);
                                    if (sa <= zone && sb <= zone) continue;
                                }
                                if (chain)
                                {
                                    float sA = A.EndNodeId == B.StartNodeId ? arcA[^1] - sa : sa, sB = A.EndNodeId == B.StartNodeId ? sb : arcB[^1] - sb;
                                    float rt = rA + rB + spec.EvaluateWallThickness(rA) + spec.EvaluateWallThickness(rB);
                                    if (sA <= 1.5f * rt && sB <= 1.5f * rt) continue;
                                }
                                float gap = Vector3.Distance(A.Points[a], B.Points[b]) - rA - rB;
                                if (gap < worst.gap) worst = (gap, i, j, sa, sb);
                            }
                    }
                if (worst.ea < 0) continue;
                var E1 = g.Edges[worst.ea]; var E2 = g.Edges[worst.eb];
                string rel = E1.StartNodeId == E2.StartNodeId ? "Sibling" : (E1.EndNodeId == E2.StartNodeId || E2.EndNodeId == E1.StartNodeId) ? "ParentChild"
                    : (E1.StartNodeId == E2.EndNodeId || E1.EndNodeId == E2.EndNodeId) ? "Adjacent" : "Unrelated";
                string kind1 = g.Nodes[E1.EndNodeId].Kind == KV.VascularNodeKind.Outlet ? "leaf" : "inner";
                string kind2 = g.Nodes[E2.EndNodeId].Kind == KV.VascularNodeKind.Outlet ? "leaf" : "inner";
                string key = $"{rel}:{kind1}/{kind2}";
                hist[key] = hist.GetValueOrDefault(key) + 1;
                if (shown++ < 25)
                    _out.WriteLine($"#{k} gap={worst.gap:F2} {rel} e{worst.ea}({kind1},L={Arcs(E1.Points)[^1]:F0}) s={worst.sa:F1} | e{worst.eb}({kind2},L={Arcs(E2.Points)[^1]:F0}) s={worst.sb:F1} | gates={string.Join('|', net.Quality.Gates.Where(x => !x.Passed).Select(x => x.Name))}");
            }
            foreach (var kv in hist.OrderByDescending(x => x.Value)) _out.WriteLine($"{kv.Key}: {kv.Value}");
        }

        [OptInFact("RUN_VASCULAR_DIAG", "the vascular gap diagnostics")]
        public void JunctionForwardnessBeforeAfterSplines()
        {
            string domain = Environment.GetEnvironmentVariable("VASCULAR_DIAG_DOMAIN") ?? "Ring";
            int backSynth = 0, backFinal = 0, total = 0;
            for (int k = 0; k < 60; k++)
            {
                var (spec, opt) = Build(domain, k);
                var field = new KV.VascularGeodesicField(spec);
                var topo = new KV.GeodesicBotTopologySynthesizer().Synthesize(spec, opt, field);
                var fin = KV.VascularEngine.Build(spec, opt).Graph;
                foreach (var (graph, isFinal) in new[] { (topo, false), (fin, true) })
                    foreach (var n in graph.Nodes)
                    {
                        if (n.Kind != KV.VascularNodeKind.Junction) continue;
                        var par = graph.Edges.First(e => e.EndNodeId == n.Id);
                        Vector3 tIn = Vector3.Normalize(par.Points[^1] - par.Points[Math.Max(0, par.Points.Count - 4)]);
                        foreach (var ce in graph.Edges.Where(e => e.StartNodeId == n.Id))
                        {
                            Vector3 chord = graph.Nodes[ce.EndNodeId].Position - n.Position; chord.Z = 0; Vector3 t2 = tIn; t2.Z = 0;
                            if (chord.LengthSquared() < 1 || t2.LengthSquared() < 1e-4) continue;
                            float c = Vector3.Dot(Vector3.Normalize(chord), Vector3.Normalize(t2));
                            if (!isFinal) total++;
                            if (c < -0.2f) { if (isFinal) backFinal++; else backSynth++; }
                        }
                    }
            }
            _out.WriteLine($"{domain}: child chords pointing backward (horizontal cos<-0.2): synth={backSynth}/{total}, final={backFinal}/{total}");
        }

        [OptInFact("RUN_VASCULAR_DIAG", "the vascular gap diagnostics")]
        public void SdfFailureLocations()
        {
            string domain = Environment.GetEnvironmentVariable("VASCULAR_DIAG_DOMAIN") ?? "Plate";
            for (int k = 0; k < 60; k++)
            {
                var (spec, opt) = Build(domain, k);
                var net = KV.VascularEngine.Build(spec, opt);
                foreach (var g in net.Quality.Gates.Where(x => !x.Passed && (x.Name == "KeepInClearance" || x.Name == "ObstacleClearance")))
                {
                    var nearest = net.Graph.Nodes.OrderBy(n => Vector3.Distance(n.Position, g.Location)).First();
                    _out.WriteLine(FormattableString.Invariant($"#{k} {g.Name} val={g.Value:F2} at ({g.Location.X:F1},{g.Location.Y:F1},{g.Location.Z:F1}) nearest {nearest.Kind}#{nearest.Id} d={Vector3.Distance(nearest.Position, g.Location):F1} nodeZ={nearest.Position.Z:F1}"));
                }
            }
        }

        [OptInFact("RUN_VASCULAR_DIAG", "the vascular gap diagnostics")]
        public void SdfBeforeAfterSplines()
        {
            string domain = Environment.GetEnvironmentVariable("VASCULAR_DIAG_DOMAIN") ?? "Plate";
            int bk = 0, ak = 0, bo = 0, ao = 0, n = 0;
            for (int k = 0; k < 100; k++)
            {
                var (spec, opt) = Build(domain, k);
                var topo = new KV.GeodesicBotTopologySynthesizer().Synthesize(spec, opt, new KV.VascularGeodesicField(spec));
                var pre = KV.VascularHydraulics1D.ApplyPreBalancing(topo, spec, opt, null);
                var qb = KV.VascularQualityEvaluator.Evaluate(pre, spec);
                var qa = KV.VascularQualityEvaluator.Evaluate(KV.VariationalSplineOptimizer.Optimize(pre, spec, opt), spec);
                n++;
                if (qb.MinKeepInClearanceMm < 0) bk++; if (qa.MinKeepInClearanceMm < 0) ak++;
                if (qb.MinObstacleClearanceMm < 0) bo++; if (qa.MinObstacleClearanceMm < 0) ao++;
            }
            _out.WriteLine($"{domain} n={n}: KeepIn fail before={bk} after={ak}; Obstacle fail before={bo} after={ao}");
        }

        [OptInFact("RUN_VASCULAR_DIAG", "the vascular gap diagnostics")]
        public void ExportTopologyGraphs()
        {
            string domain = Environment.GetEnvironmentVariable("VASCULAR_DIAG_DOMAIN") ?? "Ring";
            string dir = Environment.GetEnvironmentVariable("VASCULAR_DIAG_OUT") ?? System.IO.Path.GetTempPath();
            foreach (int k in new[] { 1, 2, 5, 9 })
            {
                var (spec, opt) = Build(domain, k);
                var topo = new KV.GeodesicBotTopologySynthesizer().Synthesize(spec, opt, new KV.VascularGeodesicField(spec));
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("id,kind,x,y,z,parent");
                foreach (var n in topo.Nodes)
                {
                    var pe = topo.Edges.FirstOrDefault(e => e.EndNodeId == n.Id);
                    sb.AppendLine(FormattableString.Invariant($"{n.Id},{n.Kind},{n.Position.X:F2},{n.Position.Y:F2},{n.Position.Z:F2},{(pe == null ? -1 : pe.StartNodeId)}"));
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"topo_{domain}_{k}.csv"), sb.ToString(), System.Text.Encoding.ASCII);
                VascularGalleryAtlas.WriteCenterlineCsv(System.IO.Path.Combine(dir, $"topoedges_{domain}_{k}.csv"), topo);
            }
        }

        private static (KV.VascularProblemSpec, KV.VascularSynthesisOptions) Build(string domain, int k)
        {
            if (domain == "Plate") return (VascularGalleryAtlas.CreatePlate1to16Spec(), VascularGalleryAtlas.ToOptions(HaltonParams(VascularGalleryAtlas.GenericAxes, k)));
            if (domain == "Box") return (VascularKernelTests.CreateBoxCoolingManifold1to6Spec(), VascularGalleryAtlas.ToOptions(HaltonParams(VascularGalleryAtlas.GenericAxes, k)));
            VascularGalleryAtlas.Domain ring = VascularGalleryAtlas.BuildRingDomain(KV.CrossSectionProfile.Circular);
            return ring.Build(HaltonParams(ring.Axes, k));
        }

        private static Dictionary<string, float> HaltonParams((string Name, float Min, float Max, float Base)[] axes, int k)
        {
            int[] primes = { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31 };
            var d = new Dictionary<string, float>(StringComparer.Ordinal);
            for (int dim = 0; dim < axes.Length; dim++)
            {
                int b = primes[dim]; double f = 1, r = 0; for (int i = k + 21; i > 0; i /= b) { f /= b; r += f * (i % b); }
                d[axes[dim].Name] = axes[dim].Min + (float)r * (axes[dim].Max - axes[dim].Min);
            }
            return d;
        }

        private static float[] Arcs(IReadOnlyList<Vector3> p)
        {
            var a = new float[p.Count];
            for (int i = 1; i < p.Count; i++) a[i] = a[i - 1] + Vector3.Distance(p[i - 1], p[i]);
            return a;
        }
    }
}
