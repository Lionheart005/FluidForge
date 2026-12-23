using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Test-only form source (never part of the kernel): helically twisted chevron sheets. The sheets run along z, so both
    /// fluids reach the axial end faces; the chevron fold and the twist make the shape clearly different from TPMS / CPPN.
    /// </summary>
    public sealed class TestOnlySpiralChevronsField : ITwoFluidFormSource
    {
        public const string Name = "TestOnlySpiralChevrons";

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("PitchMm", 6, 2, 40, "Sheet pitch [mm]."),
            new("ChevronSlope", 0.6, 0, 2, "Chevron fold slope (0 = flat sheets)."),
            new("TwistRadPerMm", 0.02, 0, 0.2, "Helical twist about z [rad/mm].")
        };

        private readonly float _k, _slope, _twist;

        public TestOnlySpiralChevronsField(float pitchMm, float chevronSlope, float twistRadPerMm)
        {
            _k = 2f * MathF.PI / pitchMm;
            _slope = chevronSlope;
            _twist = twistRadPerMm;
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static TestOnlySpiralChevronsField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new TestOnlySpiralChevronsField((float)v["PitchMm"], (float)v["ChevronSlope"], (float)v["TwistRadPerMm"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            float th = _twist * p.Z;
            float c = MathF.Cos(th), s = MathF.Sin(th);
            float u = c * p.X + s * p.Y;
            float w = -s * p.X + c * p.Y;
            return MathF.Sin(_k * (u + _slope * MathF.Abs(w))) / _k;   // ≈ mm near the zero set
        }
    }

    /// <summary>
    /// O13 openness probe: four very different parts run through exactly the same open chain without any kernel change:
    /// form source → operators → port bias → TwoFluidFieldBuilder → assembler (+shape descriptor) → ToMetrics → DiverseTopK
    /// → screening solver → hires exporter.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoFluidOpennessTests : TempDirectoryTest
    {
        private const float Vox = 0.4f;
        private const float Wall = 1.5f;
        private static readonly TwoFluidPortBiasOptions Bias = new(RangeMm: 4f, Strength: 1.5f, EdgeBlendMm: 2.0f);
        private readonly ITestOutputHelper _output;

        public TwoFluidOpennessTests(ITestOutputHelper output) => _output = output;

        private sealed record Part(string Id, TwoFluidFieldSpec Spec);

        private static HeatExchangerPrintabilitySpec Print() => new(1.0f, 1.0f, 45f, Vox)
        {
            EnforceOverhangGate = false,
            EnforceFloatingStartGate = false,
            // Arbitrary clipped fields without header fillets leave small (~3-10 %) acute wedges at the outer skin;
            // leak, watertightness, connectivity, and nominal wall thickness remain strictly enforced.
            ThinFeatureVolumeFraction = 0.15f
        };

        private static TwoFluidFieldSpec Spec(Func<Vector3, float> domain, Vector3 mn, Vector3 mx, ITwoFluidField baseField, List<TwoFluidPort> ports)
            => new(domain, mn, mx, TwoFluidPortBias.ApplyNormalized(baseField, ports, domain, Bias), _ => Wall, ports)
            {
                OuterShellThicknessMm = 1.5f
            };

        private static TwoFluidPort P(string fluid, string role, Vector3 outward, PortRegionSpec region) => new(fluid, role, outward, region);

        // ------------------------------------------------------------------------------------------------
        // the four parts
        // ------------------------------------------------------------------------------------------------

        /// <summary>1: box + gyroid, axial ports on XMin/XMax (hot in the lower y half, cold in the upper one).</summary>
        private static TwoFluidFieldSpec BoxGyroid(out Func<Vector3, float> domain, out ITwoFluidField field)
        {
            Vector3 mn = Vector3.Zero, mx = new(28f, 20f, 20f);
            domain = p => HeatExchangerGeometryOps.BoxSdf(p, mn, mx);
            var ports = new List<TwoFluidPort>
            {
                P(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.Box(new(-1f, -1f, -1f), new(1f, 10f, 21f))),
                P(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.Box(new(27f, -1f, -1f), new(29f, 10f, 21f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, PortRegionSpec.Box(new(27f, 10f, -1f), new(29f, 21f, 21f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, PortRegionSpec.Box(new(-1f, 10f, -1f), new(1f, 21f, 21f)))
            };
            var gyroid = new TpmsField(1f, 0f, 0f, 16f, phase: new Vector3(0.4f, 0.25f, 0.1f));
            TwoFluidFieldSpec spec = Spec(domain, mn, mx, gyroid, ports);
            field = spec.Field;
            return spec;
        }

        /// <summary>2: stadium prism along z + spinodal pattern formation + twist; axial ports on the z end faces.</summary>
        private static TwoFluidFieldSpec StadiumSpinodal()
        {
            const float halfLen = 9f, radius = 9f, h = 28f;
            Vector3 mn = new(-halfLen - radius, -radius, 0f), mx = new(halfLen + radius, radius, h);
            Func<Vector3, float> domain = p =>
            {
                float qx = MathF.Max(MathF.Abs(p.X) - halfLen, 0f);
                float d2 = new Vector2(qx, p.Y).Length() - radius;
                float dz = MathF.Abs(p.Z - 0.5f * h) - 0.5f * h;
                return MathF.Min(MathF.Max(d2, dz), 0f) + new Vector2(MathF.Max(d2, 0f), MathF.Max(dz, 0f)).Length();
            };
            var ports = new List<TwoFluidPort>
            {
                P(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, PortRegionSpec.Box(new(-20f, -10f, -1f), new(0f, 10f, 1f))),
                P(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, PortRegionSpec.Box(new(-20f, -10f, h - 1f), new(0f, 10f, h + 1f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitZ, PortRegionSpec.Box(new(0f, -10f, h - 1f), new(20f, 10f, h + 1f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitZ, PortRegionSpec.Box(new(0f, -10f, -1f), new(20f, 10f, 1f)))
            };
            var spinodal = new PatternFormationField(seed: 19, domainSizeMm: 42f, gridSize: 20, steps: 45,
                feed: 1f, kill: 1f, diffA: 0.16f, diffB: 0.08f, isoLevel: 0f, origin: mn);
            ITwoFluidField twisted = TwoFluidOperators.Twist(spinodal, Vector3.UnitZ, 0.04f, Vector3.Zero);
            return Spec(domain, mn, mx, twisted, ports);
        }

        /// <summary>3: cylinder (axis z) with radial side ports on the mantle (PlaneDisc + Box) and a seeded CPPN.</summary>
        private static TwoFluidFieldSpec CylinderSidePorts()
        {
            const float r = 12f, h = 24f;
            Vector3 mn = new(-r, -r, 0f), mx = new(r, r, h);
            Func<Vector3, float> domain = p =>
            {
                float dr = new Vector2(p.X, p.Y).Length() - r;
                float dz = MathF.Abs(p.Z - 0.5f * h) - 0.5f * h;
                return MathF.Min(MathF.Max(dr, dz), 0f) + new Vector2(MathF.Max(dr, 0f), MathF.Max(dz, 0f)).Length();
            };
            var ports = new List<TwoFluidPort>
            {
                P(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, PortRegionSpec.PlaneDisc(new(-r, 0f, 6f), -Vector3.UnitX, 4.5f, 3f)),
                P(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, PortRegionSpec.PlaneDisc(new(r, 0f, 18f), Vector3.UnitX, 4.5f, 3f)),
                P(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitY, PortRegionSpec.Box(new(-4.5f, r - 2f, 1.5f), new(4.5f, r + 1f, 10.5f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitY, PortRegionSpec.Box(new(-4.5f, -r - 1f, 13.5f), new(4.5f, -r + 2f, 22.5f)))
            };
            var cppn = new NetworkPatternField(seed: 7, frequency: 0.8f, hiddenWidth: 8, layers: 2, weightScale: 1.0f,
                radialMix: 0.25f, bias: 0f, center: new Vector3(0f, 0f, 0.5f * h), scaleMm: 14f);
            ITwoFluidField hybrid = TwoFluidOperators.Blend(new TpmsField(0.5f, 0.5f, 0f, 14f), cppn, 0.4f);
            return Spec(domain, mn, mx, hybrid, ports);
        }

        /// <summary>4: slightly tapered frustum + registered test-only source blended (normalized) with a control lattice.</summary>
        private static TwoFluidFieldSpec FrustumCustomSource()
        {
            const float r0 = 13f, r1 = 10f, h = 28f;
            Vector3 mn = new(-r0, -r0, 0f), mx = new(r0, r0, h);
            float slope = (r0 - r1) / h, cosA = 1f / MathF.Sqrt(1f + slope * slope);
            Func<Vector3, float> domain = p =>
            {
                float dr = (new Vector2(p.X, p.Y).Length() - (r0 - slope * p.Z)) * cosA;
                float dz = MathF.Abs(p.Z - 0.5f * h) - 0.5f * h;
                return MathF.Min(MathF.Max(dr, dz), 0f) + new Vector2(MathF.Max(dr, 0f), MathF.Max(dz, 0f)).Length();
            };
            TwoFluidFormSourceRegistry.Register(TestOnlySpiralChevronsField.Name, TestOnlySpiralChevronsField.Describe,
                (p, s) => TestOnlySpiralChevronsField.FromParameters(p, s), replace: true);
            ITwoFluidFormSource chevrons = TwoFluidFormSourceRegistry.Create(TestOnlySpiralChevronsField.Name,
                new Dictionary<string, double> { ["PitchMm"] = 14.0, ["ChevronSlope"] = 0.4, ["TwistRadPerMm"] = 0.015 }, seed: 3);
            ControlLatticeField lattice = ControlLatticeField.FromParameters(new Dictionary<string, double>
            {
                ["NX"] = 6, ["NY"] = 6, ["NZ"] = 6, ["SpacingMm"] = 6,
                ["OriginX"] = -15, ["OriginY"] = -15, ["OriginZ"] = -1
            }, seed: 11);
            ITwoFluidField blended = TwoFluidOperators.Blend(chevrons, lattice, 0.2f);
            var ports = new List<TwoFluidPort>
            {
                P(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitZ, PortRegionSpec.Box(new(-15f, -15f, -1f), new(0f, 15f, 1f))),
                P(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitZ, PortRegionSpec.Box(new(-15f, -15f, h - 1f), new(0f, 15f, h + 1f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitZ, PortRegionSpec.Box(new(0f, -15f, h - 1f), new(15f, 15f, h + 1f))),
                P(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitZ, PortRegionSpec.Box(new(0f, -15f, -1f), new(15f, 15f, 1f)))
            };
            return Spec(domain, mn, mx, blended, ports);
        }

        // ------------------------------------------------------------------------------------------------
        // measurement helper
        // ------------------------------------------------------------------------------------------------
        private T Stage<T>(string part, string stage, Func<T> body)
        {
            long mem0 = GC.GetTotalMemory(false);
            var sw = Stopwatch.StartNew();
            T result = body();
            sw.Stop();
            long delta = GC.GetTotalMemory(false) - mem0;
            _output.WriteLine($"[{part}] {stage,-12} {sw.Elapsed.TotalMilliseconds,9:F1} ms   ΔGC {delta / 1024.0,10:F1} KiB");
            return result;
        }

        // ------------------------------------------------------------------------------------------------
        // end-to-end probe
        // ------------------------------------------------------------------------------------------------
        [Fact]
        public void Four_Different_Parts_Run_Through_The_Same_Open_Chain()
        {
            var total = Stopwatch.StartNew();
            VascularVoxelBuilderTests.RunPicoGk(Vox, () =>
            {
                Func<Vector3, float> boxDomain = null!;
                ITwoFluidField boxField = null!;
                var parts = new List<Part>
                {
                    new("p1_box_gyroid", Stage("p1_box_gyroid", "field", () => BoxGyroid(out boxDomain, out boxField))),
                    new("p2_stadium_spinodal", Stage("p2_stadium_spinodal", "field", StadiumSpinodal)),
                    new("p3_cylinder_cppn", Stage("p3_cylinder_cppn", "field", CylinderSidePorts)),
                    new("p4_frustum_custom", Stage("p4_frustum_custom", "field", FrustumCustomSource))
                };

                var candidates = new List<CandidateRecord>();
                var shapes = new Dictionary<string, TwoFluidShapeDescriptor>(StringComparer.Ordinal);
                foreach (Part part in parts)
                {
                    _output.WriteLine($"--- building {part.Id} ---");
                    HeatExchangerBuildResult r;
                    try
                    {
                        r = Stage(part.Id, "build", () => HeatExchangerPartAssembler.Build(
                            part.Spec, Print(), new HeatExchangerAssemblyOptions(Sub(part.Id)) { ComputeShapeDescriptor = true }));
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException($"Part '{part.Id}' failed: {ex.Message}", ex);
                    }

                    Assert.Equal(0, r.HotColdLeakVoxels);
                    Assert.True(r.SolidWatertight, $"{part.Id}: solid not watertight");
                    Assert.True(r.FluidWatertight, $"{part.Id}: fluid not watertight");
                    Assert.True(r.InletOutletConnected, $"{part.Id}: inlet/outlet not connected");
                    Assert.NotNull(r.ShapeDescriptor);

                    Dictionary<string, float> metrics = r.ShapeDescriptor!.ToMetrics("Shape_");
                    Assert.Equal(18, metrics.Count);
                    Assert.Equal(TwoFluidShapeDescriptor.FeatureCount, metrics.Count);
                    for (int i = 0; i < 18; i++) Assert.True(metrics.ContainsKey($"Shape_F{i:00}"));

                    var record = new CandidateRecord
                    {
                        CandidateId = part.Id,
                        SourceStepId = "o13",
                        Fitness = 1f,
                        Feasible = true
                    };
                    foreach ((string k, float v) in metrics) record.Metrics[k] = v;
                    candidates.Add(record);
                    shapes[part.Id] = r.ShapeDescriptor;

                    TwoFluidScreeningResult s = Stage(part.Id, "screening", () => TwoFluidScreeningSolver.Run(part.Spec,
                        new TwoFluidScreeningOptions { MaxCellsPerAxis = 48, MaxTotalCells = 120_000 }));
                    Assert.Equal("Exploration", s.ResultGrade);
                    Assert.True(s.RuntimeMs < 60000, $"{part.Id}: screening took {s.RuntimeMs:F0} ms");
                    _output.WriteLine($"[{part.Id}] screening dp={s.MaxPressureDropPa:F2} Pa  Q={s.TotalHeatTransferW:F3} W  cells={s.Nx}x{s.Ny}x{s.Nz}");
                }

                // DiverseTopK end-to-end on the four real candidates (closes the O9 review point).
                List<CandidateRecord> chosen = Stage("all", "diverseTopK", () => CandidateSelector.Select(candidates,
                    new WorkflowStepConfig { Strategy = "DiverseTopK", Count = 3, DiversityWeight = 0.8f }));
                Assert.Equal(3, chosen.Count);
                Assert.Equal(3, chosen.Select(c => c.CandidateId).Distinct(StringComparer.Ordinal).Count());
                foreach (CandidateRecord c in chosen) Assert.Equal(18, c.Metrics.Keys.Count(k => k.StartsWith("Shape_", StringComparison.Ordinal)));
                for (int i = 0; i < chosen.Count; i++)
                    for (int j = i + 1; j < chosen.Count; j++)
                    {
                        double d = shapes[chosen[i].CandidateId].DistanceTo(shapes[chosen[j].CandidateId]);
                        _output.WriteLine($"distance {chosen[i].CandidateId} ↔ {chosen[j].CandidateId} = {d:F4}");
                        Assert.True(d > 0.0, $"{chosen[i].CandidateId} and {chosen[j].CandidateId} have identical shape descriptors");
                    }

                // Hires export of part 1 with a half cut (x > 14 removed).
                Vector3 mn = Vector3.Zero, mx = new(28f, 20f, 20f);
                float halfWall = 0.5f * Wall, shell = 1.0f;
                Func<Vector3, float> solidSdf = p =>
                {
                    float d = boxDomain(p);
                    float walls = MathF.Max(d, MathF.Abs(boxField.Evaluate(p)) - halfWall);
                    float skin = MathF.Max(d, -d - shell);
                    return MathF.Min(walls, skin);
                };
                string stl = Path.Combine(Sub("p1_hires"), "p1_half.stl");
                Directory.CreateDirectory(Path.GetDirectoryName(stl)!);
                HiresStlStats stats = Stage("p1_box_gyroid", "hires", () => TwoFluidHiresExporter.ExportSdfSlabbed(solidSdf, mn, mx, stl,
                    new HiresExportOptions { VoxelSizeMm = Vox, SlabHeightMm = 8f, CutOutSdf = p => 14f - p.X }));
                Assert.True(stats.TriangleCount > 0);
                IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(stl);
                (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(tris);
                Assert.Equal(0, open);
                Assert.Equal(0, nonManifold);
                Assert.True(stats.BoundsMax.X <= 14.5f, $"cut not applied: maxX = {stats.BoundsMax.X}");
            });
            total.Stop();
            _output.WriteLine($"total {total.Elapsed.TotalMilliseconds:F0} ms");
        }

        // ------------------------------------------------------------------------------------------------
        // pure unit test: the kernel stays project-agnostic
        // ------------------------------------------------------------------------------------------------
        [Fact]
        public void Kernel_Contains_No_Project_Specific_Terms()
        {
            string dir = Path.Combine(FindRepoRoot(), "src", "FluidForge", "Kernels", "PicoGk", "HeatExchanger");
            string[] files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            string[] forbidden = { "SealNose", "Robbe", "Polarstation", "LUNOS", "US10830141" };
            var hits = new List<string>();
            foreach (string file in files)
            {
                string[] lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                    foreach (string term in forbidden)
                        if (lines[i].Contains(term, StringComparison.OrdinalIgnoreCase))
                            hits.Add($"{Path.GetFileName(file)}:{i + 1}: {term}");
            }
            Assert.True(hits.Count == 0, "Project-specific terms in kernel:\n" + string.Join("\n", hits));
        }

        private static string FindRepoRoot()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "src", "FluidForge", "Kernels", "PicoGk", "HeatExchanger")))
                d = d.Parent;
            return d?.FullName ?? throw new DirectoryNotFoundException("Repository root (src/FluidForge/Kernels/PicoGk/HeatExchanger) not found.");
        }
    }
}
