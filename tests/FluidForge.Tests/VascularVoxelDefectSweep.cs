using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using PicoGK;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// Merge gate G2 measurement (plan 9.5): pushes designs that PASS the pure-C# hard gates through the production voxel
    /// pipeline (<see cref="VascularVoxelBuilder"/>) and counts "shipped defects", i.e. designs the evaluator accepts but
    /// whose solid is broken: non-watertight or multi-component fluid / shell, fluid leaking out of the shell, shell walls
    /// intruding into obstacle clearance or the keep-in boundary (outside port regions).
    /// Opt-in: <c>RUN_VASCULAR_VOXEL_SWEEP=1</c>. Env: <c>VASCULAR_SWEEP_N</c> feasible designs per domain (default 30),
    /// <c>VASCULAR_SWEEP_VOXEL</c> voxel size in mm (default 0.5), <c>VASCULAR_SWEEP_TAG</c> output folder suffix.
    /// Needs PicoGK (run under <c>xvfb-run</c> with <c>libpicogk.so</c> next to the test DLL).
    /// </summary>
    [Trait("Category", "AtlasV5")]
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularVoxelDefectSweep
    {
        private readonly ITestOutputHelper _output;
        public VascularVoxelDefectSweep(ITestOutputHelper output) => _output = output;

        private sealed record SweepRow(string Domain, string Set, int Index, string Defects, double FluidVolMm3, double EstVolMm3,
            int FluidComps, int ShellComps, double LeakMm3, double MinObstacleMarginMm, double MinKeepInMarginMm, double Seconds,
            double MinObstacleMarginSphereRuleMm, double MinKeepInMarginSphereRuleMm);

        [OptInFact("RUN_VASCULAR_VOXEL_SWEEP", "the voxel defect sweep (needs PicoGK + xvfb)")]
        public void RunVoxelDefectSweep()
        {

            int n = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_SWEEP_N"), out int nv) ? Math.Max(2, nv) : 30;
            float voxel = float.TryParse(Environment.GetEnvironmentVariable("VASCULAR_SWEEP_VOXEL"), NumberStyles.Float, CultureInfo.InvariantCulture, out float vv) ? vv : 0.5f;
            string tag = Environment.GetEnvironmentVariable("VASCULAR_SWEEP_TAG") is { Length: > 0 } t ? t : "dev";
            string outDir = Path.Combine(VascularGalleryAtlas.ResolveResultsDirectory(), $"voxel_sweep_{tag}");
            Directory.CreateDirectory(outDir);

            var domains = new List<VascularGalleryAtlas.Domain>
            {
                VascularGalleryAtlas.BuildRingDomain(KV.CrossSectionProfile.Circular),
                VascularGalleryAtlas.BuildRingDomain(KV.CrossSectionProfile.SmoothTeardrop45),
                new("Box1to6", VascularGalleryAtlas.BoxAxes, p => (VascularKernelTests.CreateBoxCoolingManifold1to6Spec(), VascularGalleryAtlas.ToOptions(p))),
                new("Plate1to16", VascularGalleryAtlas.GenericAxes, p => (VascularGalleryAtlas.CreatePlate1to16Spec(), VascularGalleryAtlas.ToOptions(p)))
            };

            var all = new List<SweepRow>();
            VascularVoxelBuilderTests.RunPicoGk(voxel, () =>
            {
                foreach (VascularGalleryAtlas.Domain d in domains)
                {
                    var samples = VascularGalleryAtlas.BuildSamples(d.Axes, 4 * n + 20);
                    int built = 0, infeasible = 0;
                    foreach (var smp in samples)
                    {
                        if (built >= n) break;
                        var (spec, opt) = d.Build(smp.Params);
                        KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
                        if (!net.Quality.IsFeasible) { infeasible++; continue; }
                        built++;
                        all.Add(CheckDesign(d.Name, smp.Set, smp.Index, net, spec, voxel));
                    }
                    var rows = all.Where(r => r.Domain == d.Name).ToList();
                    int bad = rows.Count(r => r.Defects.Length > 0);
                    _output.WriteLine($"{d.Name}: {rows.Count} feasible designs voxelized (skipped {infeasible} infeasible), defects={bad}" +
                        (bad > 0 ? " -> " + string.Join("; ", rows.Where(r => r.Defects.Length > 0).Take(8).Select(r => $"{r.Set}#{r.Index}:{r.Defects}")) : ""));
                }

                // Random problems (not a hand-built fixture): feasible, non-degenerate designs of the fuzz generator.
                int fuzzN = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_SWEEP_FUZZ"), out int fz) ? fz : 20;
                int fuzzDone = 0;
                for (int seed = 0; seed < 20 * Math.Max(1, fuzzN) && fuzzDone < fuzzN; seed++)
                {
                    var (spec, opt, degenerate) = VascularRobustnessFuzzTests.BuildRandomProblem(seed);
                    if (degenerate) continue;
                    KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
                    if (!net.Quality.IsFeasible) continue;
                    fuzzDone++;
                    all.Add(CheckDesign("Fuzz", "Seed", seed, net, spec, voxel));
                }
                var fuzzRows = all.Where(r => r.Domain == "Fuzz").ToList();
                _output.WriteLine($"Fuzz: {fuzzRows.Count} feasible random designs voxelized, defects={fuzzRows.Count(r => r.Defects.Length > 0)}" +
                    string.Join("; ", fuzzRows.Where(r => r.Defects.Length > 0).Take(8).Select(r => $" Seed#{r.Index}:{r.Defects}")));

                // 3D generality (plan 9.9): hand-built scenarios (Base, both profiles) and feasible non-degenerate Fuzz3D designs
                // (oblique ports, curved / non-convex keep-ins, arbitrary obstacles). Optional STL export for visual review.
                int fuzz3dN = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_SWEEP_FUZZ3D"), out int f3) ? f3 : 0;
                int stlN = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_SWEEP_STL"), out int sn) ? sn : 0;
                string stlDir = Path.Combine(outDir, "stl");
                int stlDone = 0;
                void MaybeExport(string id, KV.VascularNetwork net, KV.VascularProblemSpec spec)
                {
                    if (stlDone >= stlN) return;
                    Directory.CreateDirectory(stlDir);
                    using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(net.Graph, spec);
                    StlWriter.WriteBinary(Path.Combine(stlDir, id + "_fluid.stl"), VascularVoxelBuilderTests.ExtractCleanTriangles(fluid));
                    VascularGalleryAtlas.WriteCenterlineCsv(Path.Combine(stlDir, id + ".csv"), net.Graph);
                    stlDone++;
                }
                if (fuzz3dN > 0)
                {
                    foreach (var sc in VascularGenerality3DTests.Scenarios)
                        foreach (var prof in new[] { KV.CrossSectionProfile.Circular, KV.CrossSectionProfile.SmoothTeardrop45 })
                        {
                            VascularScene3D scene = sc.Build();
                            var spec = scene.ToSpec(prof);
                            var net = KV.VascularEngine.Build(spec, VascularGenerality3DTests.BaseOptions);
                            if (!net.Quality.IsFeasible) continue;
                            var row = CheckDesign("Scenario3D", sc.Name + "_" + prof, 0, net, spec, voxel);
                            all.Add(row);
                            if (prof == KV.CrossSectionProfile.Circular) MaybeExport(sc.Name, net, spec);
                        }
                    int done3d = 0;
                    for (int seed = 0; seed < 20 * fuzz3dN && done3d < fuzz3dN; seed++)
                    {
                        var c = VascularGenerality3DTests.BuildRandomProblem3D(seed);
                        if (c.Degenerate) continue;
                        var net = KV.VascularEngine.Build(c.Spec, c.Options);
                        if (!net.Quality.IsFeasible) continue;
                        done3d++;
                        all.Add(CheckDesign("Fuzz3D", c.KeepInKind + "_" + c.Spec.CrossSection.Profile, seed, net, c.Spec, voxel));
                        if (done3d <= 3) MaybeExport($"Fuzz3D_{seed:D4}_{c.KeepInKind}", net, c.Spec);
                    }
                    foreach (string dom in new[] { "Scenario3D", "Fuzz3D" })
                    {
                        var rr = all.Where(r => r.Domain == dom).ToList();
                        _output.WriteLine($"{dom}: {rr.Count} feasible designs voxelized, defects={rr.Count(r => r.Defects.Length > 0)}" +
                            string.Join("; ", rr.Where(r => r.Defects.Length > 0).Take(8).Select(r => $" {r.Set}#{r.Index}:{r.Defects}")));
                    }
                }
            });

            var sb = new StringBuilder("Domain,Set,Index,Defects,FluidVolMm3,EstVolMm3,FluidComps,ShellComps,LeakMm3,MinObstacleMarginMm,MinKeepInMarginMm,Seconds,MinObstacleMarginSphereRuleMm,MinKeepInMarginSphereRuleMm\n");
            foreach (SweepRow r in all)
                sb.AppendLine(string.Join(',', r.Domain, r.Set, r.Index, '"' + r.Defects + '"',
                    F(r.FluidVolMm3), F(r.EstVolMm3), r.FluidComps, r.ShellComps, F(r.LeakMm3), F(r.MinObstacleMarginMm), F(r.MinKeepInMarginMm), F(r.Seconds),
                    F(r.MinObstacleMarginSphereRuleMm), F(r.MinKeepInMarginSphereRuleMm)));
            File.WriteAllText(Path.Combine(outDir, "voxel_sweep.csv"), sb.ToString());

            int totalBad = all.Count(r => r.Defects.Length > 0);
            File.WriteAllText(Path.Combine(outDir, "summary.txt"),
                $"designs={all.Count} defects={totalBad} voxel={voxel}\n" +
                string.Join('\n', all.GroupBy(r => r.Domain).Select(g => $"{g.Key}: n={g.Count()} defects={g.Count(r => r.Defects.Length > 0)}")));
            _output.WriteLine($"Voxel sweep: {all.Count} designs, {totalBad} with defects. Output: {outDir}");
            Assert.True(totalBad == 0, $"G2 violated: {totalBad}/{all.Count} designs pass the hard gates but ship a voxel defect (see voxel_sweep.csv).");
        }


        /// <summary>Triangle count, signed volume and bounding-box centre of the smaller components (diagnostics for multi-component meshes).</summary>
        private static (int Significant, string Detail) DescribeComponents(IReadOnlyList<StlTriangle> tris)
        {
            var key = new Dictionary<(int, int, int), int>();
            var parent = new List<int>();
            int Id(Vector3 v)
            {
                var k = (BitConverter.SingleToInt32Bits(v.X == 0f ? 0f : v.X), BitConverter.SingleToInt32Bits(v.Y == 0f ? 0f : v.Y), BitConverter.SingleToInt32Bits(v.Z == 0f ? 0f : v.Z));
                if (!key.TryGetValue(k, out int id)) { id = parent.Count; key[k] = id; parent.Add(id); }
                return id;
            }
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            var ids = new (int, int, int)[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                ids[i] = (Id(tris[i].A), Id(tris[i].B), Id(tris[i].C));
                int ra = Find(ids[i].Item1), rb = Find(ids[i].Item2), rc = Find(ids[i].Item3);
                if (ra != rb) parent[ra] = rb;
                rb = Find(ids[i].Item2); if (rc != rb) parent[rc] = rb;
            }
            var groups = new Dictionary<int, List<StlTriangle>>();
            for (int i = 0; i < tris.Count; i++)
            {
                int r = Find(ids[i].Item1);
                if (!groups.TryGetValue(r, out var l)) groups[r] = l = new List<StlTriangle>();
                l.Add(tris[i]);
            }
            const int minSignificantTriangles = 100;
            int significant = groups.Values.Count(g => g.Count >= minSignificantTriangles);
            string detail = string.Join(";", groups.Values.OrderByDescending(g => g.Count).Where(g => g.Count >= minSignificantTriangles).Skip(1).Take(4).Select(g =>
            {
                Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
                foreach (var t in g) foreach (var v in new[] { t.A, t.B, t.C }) { mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v); }
                Vector3 c = 0.5f * (mn + mx), sz = mx - mn;
                return $"tri={g.Count} vol={MeshMetrics.Measure(g).SignedVolume:F1} c=({c.X:F0},{c.Y:F0},{c.Z:F0}) size=({sz.X:F1},{sz.Y:F1},{sz.Z:F1})";
            }));
            return (significant, detail);
        }

        private static string F(double v) => v.ToString("G6", CultureInfo.InvariantCulture);

        private static SweepRow CheckDesign(string domain, string set, int index, KV.VascularNetwork net, KV.VascularProblemSpec spec, float voxel)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var defects = new List<string>();
            double fluidVol = 0, leak = 0, minObs = double.MaxValue, minKeep = double.MaxValue;
            double minObsSphereRule = double.MaxValue, minKeepSphereRule = double.MaxValue;
            int fluidComps = 0, shellComps = 0;
            try
            {
                using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(net.Graph, spec);
                using Voxels shell = VascularVoxelBuilder.BuildShellVoxels(net.Graph, spec);
                var fluidTris = VascularVoxelBuilderTests.ExtractCleanTriangles(fluid);
                var shellTris = VascularVoxelBuilderTests.ExtractCleanTriangles(shell);
                if (fluidTris.Count < 100) defects.Add("FluidEmpty");
                if (shellTris.Count < 100) defects.Add("ShellEmpty");

                var fb = MeshMetrics.CountBoundaryAndNonManifoldEdges(fluidTris);
                var sb = MeshMetrics.CountBoundaryAndNonManifoldEdges(shellTris);
                if (fb != (0, 0)) defects.Add($"FluidNotWatertight({fb.Item1}/{fb.Item2})");
                if (sb != (0, 0)) defects.Add($"ShellNotWatertight({sb.Item1}/{sb.Item2})");

                fluidComps = VascularVoxelBuilderTests.CountConnectedComponents(fluidTris);
                shellComps = VascularVoxelBuilderTests.CountConnectedComponents(shellTris);
                // A multi-inlet network is a forest (one independent tree per inlet): its fluid must have exactly one component
                // per graph component; the shells of separate trees may touch and fuse, so 1..graphComps significant shells are fine.
                int graphComps = GraphComponents(net.Graph);
                if (fluidComps != graphComps) defects.Add($"FluidComponents={fluidComps}(graph={graphComps})");
                // Marching-cubes leaves zero-volume closed "dust" islands (12-20 triangles, <= 1 voxel) in the shell mesh; they are
                // reported (ShellComps column) but only components with real size count as a defect.
                (int significant, string detail) = DescribeComponents(shellTris);
                if (significant < 1 || significant > graphComps) defects.Add($"ShellSignificantComponents={significant}(graph={graphComps})[{detail}]");
                if (fluidTris.Count > 0) fluidVol = MeshMetrics.Measure(fluidTris).Volume;

                using Voxels leaked = fluid.voxBoolSubtract(shell);
                var leakTris = VascularVoxelBuilderTests.ExtractCleanTriangles(leaked);
                leak = leakTris.Count > 0 ? MeshMetrics.Measure(leakTris).Volume : 0.0;
                if (leak > 0.05) defects.Add($"FluidLeaksShell({leak:F3}mm3)");

                // Outer wall vs obstacles / keep-in away from port regions (tolerance: one voxel for discretization).
                // Port region (plan 9.9, correct for oblique ports): the port's own bore cylinder, i.e. points within the
                // port's outer radius (+2 voxels) of the port axis, from the 5 mm voxel overhang outside up to the depth
                // where the (possibly tilted) bore has fully entered the keep-in. The former sphere rule (radius
                // r + wall + lead + 3 mm around the port point) is kept as a comparison column only: it also exempted
                // shell regions beside the bore.
                float tol = 1.0f * voxel;
                var ports = spec.Inlets.Concat(spec.Outlets).ToArray();
                var bores = PortBores(net, spec, voxel);
                foreach (StlTriangle tri in shellTris)
                {
                    foreach (Vector3 v in new[] { tri.A, tri.B, tri.C })
                    {
                        bool nearPortSphere = false;
                        foreach (KV.VascularPort p in ports)
                        {
                            float reach = p.RadiusMm + spec.EvaluateWallThickness(p.RadiusMm) + p.StraightLeadInMm + 3.0f;
                            if (Vector3.DistanceSquared(v, p.Position) < reach * reach) { nearPortSphere = true; break; }
                        }
                        if (!nearPortSphere)
                        {
                            foreach (KV.VascularObstacleSpec obs in spec.Obstacles)
                                minObsSphereRule = Math.Min(minObsSphereRule, obs.Sdf.EvaluateDistanceAndGradient(v, out _) - obs.RequiredClearanceMm);
                            minKeepSphereRule = Math.Min(minKeepSphereRule, spec.KeepIn.EvaluateDistanceAndGradient(v, out _));
                        }
                        bool inBore = false;
                        foreach (var (pos, tan, radius, a0, a1) in bores)
                        {
                            float ax = Vector3.Dot(v - pos, tan);
                            if (ax < a0 || ax > a1) continue;
                            if ((v - pos - ax * tan).Length() <= radius) { inBore = true; break; }
                        }
                        if (inBore) continue;
                        foreach (KV.VascularObstacleSpec obs in spec.Obstacles)
                        {
                            float margin = obs.Sdf.EvaluateDistanceAndGradient(v, out _) - obs.RequiredClearanceMm;
                            if (margin < minObs) minObs = margin;
                        }
                        float k = spec.KeepIn.EvaluateDistanceAndGradient(v, out _);
                        if (k < minKeep) minKeep = k;
                    }
                }
                if (minObs < -tol) defects.Add($"ShellIntrudesObstacle({minObs:F2}mm)");
                if (minKeep < -tol) defects.Add($"ShellLeavesKeepIn({minKeep:F2}mm)");
            }
            catch (Exception ex)
            {
                defects.Add("Exception:" + ex.GetType().Name);
            }
            sw.Stop();
            static double N(double v) => v == double.MaxValue ? double.NaN : v;
            return new SweepRow(domain, set, index, string.Join('|', defects), fluidVol, net.Quality.EstimatedFluidVolumeMm3,
                fluidComps, shellComps, leak, N(minObs), N(minKeep), sw.Elapsed.TotalSeconds, N(minObsSphereRule), N(minKeepSphereRule));
        }

        /// <summary>Number of connected components of the network graph (1 for a tree, one per inlet tree for a forest).</summary>
        internal static int GraphComponents(KV.VascularTopologyGraph g)
        {
            var parent = Enumerable.Range(0, g.Nodes.Count).ToArray();
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            foreach (KV.VascularGraphEdge e in g.Edges) parent[Find(e.StartNodeId)] = Find(e.EndNodeId);
            return g.Nodes.Select(n => Find(n.Id)).Distinct().Count();
        }

        /// <summary>Bore cylinder of every port: (port point, inward axis, exempt radius, axial range) for the port-region rule.</summary>
        internal static List<(Vector3 Pos, Vector3 Tan, float Radius, float A0, float A1)> PortBores(KV.VascularNetwork net, KV.VascularProblemSpec spec, float voxel)
        {
            var list = new List<(Vector3, Vector3, float, float, float)>();
            var opts = VascularVoxelBuildOptions.ShellDefault;
            foreach (KV.VascularGraphNode node in net.Graph.Nodes)
            {
                if (node.Kind == KV.VascularNodeKind.Junction) continue;
                KV.VascularPort port = node.Kind == KV.VascularNodeKind.Inlet ? spec.Inlets[node.PortIndex] : spec.Outlets[node.PortIndex];
                float r = port.RadiusMm;
                foreach (int eId in node.IncidentEdgeIds)
                {
                    KV.VascularGraphEdge e = net.Graph.Edges[eId];
                    if (e.RadiiMm.Count > 0) r = MathF.Max(r, e.StartNodeId == node.Id ? e.RadiiMm[0] : e.RadiiMm[^1]);
                }
                float outer = r * spec.CrossSection.MaxRadiusFactor + spec.EvaluateWallThickness(r);
                var open = KV.VascularPortOpening.Create(port, spec.KeepIn);
                float a1 = open.FullEntryDepth(outer) + 1.0f + voxel;
                // The channel may already taper (widen) inside the bore: use the largest radius over the bore length.
                foreach (int eId in node.IncidentEdgeIds)
                {
                    KV.VascularGraphEdge e = net.Graph.Edges[eId];
                    for (int k = 0; k < e.Points.Count && k < e.RadiiMm.Count; k++)
                        if (Vector3.Distance(e.Points[k], port.Position) <= a1) r = MathF.Max(r, e.RadiiMm[k]);
                }
                outer = r * spec.CrossSection.MaxRadiusFactor + spec.EvaluateWallThickness(r);
                list.Add((port.Position, open.Tangent, outer + 2f * voxel + opts.FinalSmoothMm, -(opts.PortOverhangMm + voxel), a1));
            }
            return list;
        }
    }
}
