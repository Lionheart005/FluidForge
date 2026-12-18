using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// Final 3D generality stress test of the vascular kernel (plan 9.9): hand-built diagnostic scenarios (ports on all faces,
    /// curved and non-convex keep-ins, tilted planes, opposed inlets, tilted rods / wall-mounted obstacles, oblique ports)
    /// and the random <c>Fuzz3D</c> class (box / cylinder / sphere / L keep-ins in random orientation, 1-3 inlets, 3-24
    /// surface outlets tilted up to 45°, arbitrarily oriented obstacles incl. wall-touching ones, random routing up axis,
    /// circular and teardrop sections). The legacy generator <see cref="VascularRobustnessFuzzTests.BuildRandomProblem"/>
    /// stays unchanged as the regression class.
    /// Opt-in measurement: <c>RUN_VASCULAR_3D=1</c> with <c>VASCULAR_3D_N</c> (Halton samples per scenario and profile),
    /// <c>VASCULAR_FUZZ3D_N</c>, <c>VASCULAR_FUZZ_LEGACY_N</c>, <c>VASCULAR_3D_TAG</c>.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularGenerality3DTests
    {
        private readonly ITestOutputHelper _output;
        public VascularGenerality3DTests(ITestOutputHelper output) => _output = output;

        internal sealed record Scenario(string Name, Func<VascularScene3D> Build);

        // =====================================================================================================
        // Hand-built diagnostic scenarios (deterministic)
        // =====================================================================================================

        internal static IReadOnlyList<Scenario> Scenarios { get; } = new Scenario[]
        {
            new("Cube6Faces", BuildCube6Faces),
            new("SphereShellRadial", BuildSphereShell),
            new("TiltedPlate30", BuildTiltedPlate30),
            new("TwoInletsOpposed", BuildTwoInletsOpposed),
            new("CylinderEndsMantle", BuildCylinderEndsMantle),
            new("TiltedRodField", BuildTiltedRodField),
            new("LShape", BuildLShape)
        };

        private static KV.VascularPort Port(string name, Vector3 pos, Vector3 tan, float r, float flow, float lead) =>
            new(name, pos, Vector3.Normalize(tan), r, FlowWeight: flow, StraightLeadInMm: lead);

        /// <summary>120 mm cube, inlet on -X, two outlets on each of the six faces (incl. the inlet face: U-turn).</summary>
        internal static VascularScene3D BuildCube6Faces()
        {
            var s = new VascularScene3D("Cube6Faces");
            s.SetBox(Vector3.Zero, new Vector3(60f), KV.VascularFrame3.Identity);
            s.Inlets.Add(Port("inlet", new Vector3(-60f, 0f, 0f), Vector3.UnitX, 6.0f, 12f, 4f));
            (Vector3 P, Vector3 T)[] o =
            {
                (new(-60f, 35f, 30f), Vector3.UnitX), (new(-60f, -35f, -30f), Vector3.UnitX),
                (new(60f, 20f, -25f), -Vector3.UnitX), (new(60f, -25f, 20f), -Vector3.UnitX),
                (new(25f, -60f, 30f), Vector3.UnitY), (new(-30f, -60f, -20f), Vector3.UnitY),
                (new(-20f, 60f, 30f), -Vector3.UnitY), (new(30f, 60f, -30f), -Vector3.UnitY),
                (new(20f, 25f, -60f), Vector3.UnitZ), (new(-25f, -20f, -60f), Vector3.UnitZ),
                (new(-30f, 20f, 60f), -Vector3.UnitZ), (new(25f, -30f, 60f), -Vector3.UnitZ)
            };
            for (int i = 0; i < o.Length; i++) s.Outlets.Add(Port($"outlet_{i + 1:D2}", o[i].P, o[i].T, 1.8f, 1f, 3f));
            return s;
        }

        /// <summary>Hollow sphere (R 70, core 22 mm): inlet at the pole pointing at the core, 10 outlets pointing radially inwards.</summary>
        internal static VascularScene3D BuildSphereShell()
        {
            var s = new VascularScene3D("SphereShellRadial");
            s.SetSphere(Vector3.Zero, 70f, 22f);
            s.Inlets.Add(Port("inlet", new Vector3(0f, 0f, 70f), -Vector3.UnitZ, 5.5f, 10f, 4f));
            for (int i = 0; i < 10; i++)
            {
                float th = (55f + 110f * (i + 0.5f) / 10f) * MathF.PI / 180f, ph = i * 137.5f * MathF.PI / 180f;
                var d = new Vector3(MathF.Sin(th) * MathF.Cos(ph), MathF.Sin(th) * MathF.Sin(ph), MathF.Cos(th));
                s.Outlets.Add(Port($"outlet_{i + 1:D2}", 70f * d, -d, 1.8f, 1f, 3f));
            }
            return s;
        }

        /// <summary>Plate 140 x 100 x 32 mm tilted 30° about Y, normal ports on the lower face, a through-pillar, routing up = world Z.</summary>
        internal static VascularScene3D BuildTiltedPlate30()
        {
            var s = new VascularScene3D("TiltedPlate30");
            float a = 30f * MathF.PI / 180f;
            var f = new KV.VascularFrame3(new Vector3(MathF.Cos(a), 0f, MathF.Sin(a)), Vector3.UnitY);
            s.SetBox(Vector3.Zero, new Vector3(70f, 50f, 16f), f);
            s.Inlets.Add(Port("inlet", f.ToWorld(new Vector3(-70f, 0f, 0f)), f.U, 5.5f, 12f, 4f));
            float[] xs = { -32f, -6f, 20f, 46f }, ys = { -32f, 0f, 32f };
            float[] jx = { 0f, 3f, -2f, 2f, -3f, 1f, 3f, -2f, 2f, -3f, 0f, 2f }, jy = { 2f, -3f, 3f, -2f, 0f, 3f, -3f, 2f, 3f, 0f, -2f, 1f };
            int k = 0;
            foreach (float x in xs)
                foreach (float y in ys)
                {
                    s.Outlets.Add(Port($"outlet_{k + 1:D2}", f.ToWorld(new Vector3(x + jx[k], y + jy[k], -16f)), f.W, 1.8f, 1f, 3f));
                    k++;
                }
            s.AddCylinder("Pillar", f.ToWorld(new Vector3(8f, 16f, -18f)), f.ToWorld(new Vector3(8f, 16f, 18f)), 5f, 2f);
            s.Up = Vector3.UnitZ;
            return s;
        }

        /// <summary>180 x 110 x 40 mm box fed from both ends (2 inlets facing each other), 14 floor outlets, 2 pillars.</summary>
        internal static VascularScene3D BuildTwoInletsOpposed()
        {
            var s = new VascularScene3D("TwoInletsOpposed");
            s.SetBox(new Vector3(90f, 0f, 20f), new Vector3(90f, 55f, 20f), KV.VascularFrame3.Identity);
            s.Inlets.Add(Port("inlet_W", new Vector3(0f, -20f, 22f), Vector3.UnitX, 5.0f, 7f, 4f));
            s.Inlets.Add(Port("inlet_E", new Vector3(180f, 20f, 22f), -Vector3.UnitX, 5.0f, 7f, 4f));
            float[] xs = { 22f, 45f, 68f, 91f, 114f, 137f, 160f };
            int k = 0;
            foreach (float x in xs)
                foreach (float y in new[] { -30f, 30f })
                {
                    s.Outlets.Add(Port($"outlet_{k + 1:D2}", new Vector3(x + (k % 3 - 1) * 3f, y + (k % 2 == 0 ? 3f : -2f), 0f), Vector3.UnitZ, 1.8f, 1f, 3f));
                    k++;
                }
            s.AddCylinder("Pillar_A", new Vector3(57f, 2f, -1f), new Vector3(57f, 2f, 41f), 5f, 2f);
            s.AddCylinder("Pillar_B", new Vector3(125f, -4f, -1f), new Vector3(125f, -4f, 41f), 5f, 2f);
            return s;
        }

        /// <summary>Horizontal cylinder (R 40, L 150 along X): inlet on one end cap, 2 outlets on the other cap, 8 on the mantle.</summary>
        internal static VascularScene3D BuildCylinderEndsMantle()
        {
            var s = new VascularScene3D("CylinderEndsMantle");
            s.SetCylinder(new Vector3(75f, 0f, 0f), KV.VascularFrame3.Identity, 40f, 75f);
            s.Inlets.Add(Port("inlet", Vector3.Zero, Vector3.UnitX, 6.0f, 10f, 4f));
            s.Outlets.Add(Port("outlet_01", new Vector3(150f, 18f, 0f), -Vector3.UnitX, 1.8f, 1f, 3f));
            s.Outlets.Add(Port("outlet_02", new Vector3(150f, -12f, 14f), -Vector3.UnitX, 1.8f, 1f, 3f));
            (float X, float Psi)[] m = { (28f, -90f), (48f, 150f), (68f, 30f), (88f, -150f), (100f, 90f), (115f, -30f), (128f, 180f), (138f, 60f) };
            for (int i = 0; i < m.Length; i++)
            {
                float p = m[i].Psi * MathF.PI / 180f;
                var radial = new Vector3(0f, MathF.Cos(p), MathF.Sin(p));
                s.Outlets.Add(Port($"outlet_{i + 3:D2}", new Vector3(m[i].X, 0f, 0f) + 40f * radial, -radial, 1.8f, 1f, 3f));
            }
            return s;
        }

        /// <summary>
        /// 150 x 120 x 45 mm box with six tilted rods crossing floor and ceiling (wall-touching), a wall-mounted block on +X,
        /// 8 floor outlets tilted 30° in alternating directions and 4 normal outlets on the +Y wall.
        /// </summary>
        internal static VascularScene3D BuildTiltedRodField()
        {
            var s = new VascularScene3D("TiltedRodField");
            s.SetBox(new Vector3(75f, 0f, 22.5f), new Vector3(75f, 60f, 22.5f), KV.VascularFrame3.Identity);
            s.Inlets.Add(Port("inlet", new Vector3(0f, 0f, 24f), Vector3.UnitX, 6.0f, 12f, 4f));
            float tilt = 30f * MathF.PI / 180f;
            Vector3[] dirs = { Vector3.UnitX, -Vector3.UnitY, -Vector3.UnitX, Vector3.UnitY };
            float[] xs = { 42f, 70f, 100f, 128f }, ys = { -34f, 30f };
            int k = 0;
            foreach (float x in xs)
                foreach (float y in ys)
                {
                    Vector3 t = MathF.Cos(tilt) * Vector3.UnitZ + MathF.Sin(tilt) * dirs[k % 4];
                    s.Outlets.Add(Port($"outlet_{k + 1:D2}", new Vector3(x, y + (k % 3 - 1) * 2f, 0f), t, 1.8f, 1f, 3f));
                    k++;
                }
            float[] wx = { 45f, 75f, 105f, 132f }, wz = { 14f, 30f, 16f, 31f };
            for (int i = 0; i < 4; i++) s.Outlets.Add(Port($"outlet_{k + 1 + i:D2}", new Vector3(wx[i], 60f, wz[i]), -Vector3.UnitY, 1.8f, 1f, 3f));

            (float X, float Y, float Th, float Ph)[] rods = { (26f, 12f, 25f, 0f), (55f, -8f, 35f, 120f), (85f, 6f, 30f, 240f), (88f, -42f, 40f, 60f), (115f, 12f, 28f, 180f), (140f, -22f, 33f, 300f) };
            for (int i = 0; i < rods.Length; i++)
            {
                float th = rods[i].Th * MathF.PI / 180f, ph = rods[i].Ph * MathF.PI / 180f;
                var d = new Vector3(MathF.Sin(th) * MathF.Cos(ph), MathF.Sin(th) * MathF.Sin(ph), MathF.Cos(th));
                Vector3 a = new(rods[i].X, rods[i].Y, 22.5f);
                s.AddCapsule($"Rod_{i + 1}", a - 32f * d, a + 32f * d, 4f, 2f);
            }
            s.AddBox("WallBlock", new Vector3(150f, 24f, 20f), new Vector3(9f, 9f, 11f), KV.VascularFrame3.Identity, 2f);
            return s;
        }

        /// <summary>Non-convex L-shaped keep-in (two 170 mm arms, 40 mm high): inlet at the corner, outlets at both arm ends.</summary>
        internal static VascularScene3D BuildLShape()
        {
            var s = new VascularScene3D("LShape");
            var a = new KV.OrientedBoxKeepIn(new Vector3(85f, 30f, 20f), new Vector3(85f, 30f, 20f), KV.VascularFrame3.Identity);
            var b = new KV.OrientedBoxKeepIn(new Vector3(30f, 85f, 20f), new Vector3(30f, 85f, 20f), KV.VascularFrame3.Identity);
            s.SetL(a, b);
            s.Inlets.Add(Port("inlet", new Vector3(0f, 30f, 20f), Vector3.UnitX, 5.5f, 10f, 4f));
            (Vector3 P, Vector3 T)[] o =
            {
                (new(170f, 15f, 20f), -Vector3.UnitX), (new(170f, 45f, 20f), -Vector3.UnitX),
                (new(120f, 30f, 0f), Vector3.UnitZ), (new(145f, 14f, 0f), Vector3.UnitZ), (new(95f, 45f, 40f), -Vector3.UnitZ),
                (new(15f, 170f, 20f), -Vector3.UnitY), (new(45f, 170f, 20f), -Vector3.UnitY),
                (new(30f, 120f, 0f), Vector3.UnitZ), (new(14f, 145f, 0f), Vector3.UnitZ), (new(45f, 100f, 40f), -Vector3.UnitZ)
            };
            for (int i = 0; i < o.Length; i++) s.Outlets.Add(Port($"outlet_{i + 1:D2}", o[i].P, o[i].T, 1.8f, 1f, 3f));
            return s;
        }

        // =====================================================================================================
        // Fuzz3D generator
        // =====================================================================================================

        internal sealed record Fuzz3DCase(KV.VascularProblemSpec Spec, KV.VascularSynthesisOptions Options, bool Degenerate,
            string DegenerateReason, VascularScene3D Scene, string KeepInKind, float MaxTiltDeg);

        /// <summary><c>VASCULAR_FUZZ3D_LUNION=1</c>: build the L keep-in as the (conservative) box union instead of the exact prism.</summary>
        internal static bool UseUnionForL => Environment.GetEnvironmentVariable("VASCULAR_FUZZ3D_LUNION") == "1";

        internal static Fuzz3DCase BuildRandomProblem3D(int seed)
        {
            var rng = new Random(7000 + seed);
            float F(float a, float b) => a + (float)rng.NextDouble() * (b - a);
            var scene = new VascularScene3D($"Fuzz3D_{seed}");
            KV.VascularFrame3 frame = VascularScene3D.RandomFrame(rng);
            int kind = rng.Next(4);
            switch (kind)
            {
                case 0:
                    scene.SetBox(Vector3.Zero, new Vector3(F(35f, 95f), F(30f, 75f), F(15f, 40f)), frame);
                    break;
                case 1:
                    scene.SetCylinder(Vector3.Zero, frame, F(22f, 55f), F(35f, 95f));
                    break;
                case 2:
                {
                    float r = F(40f, 85f);
                    scene.SetSphere(Vector3.Zero, r, rng.NextDouble() < 0.3 ? F(0.2f, 0.35f) * r : 0f);
                    break;
                }
                default:
                {
                    float t = F(15f, 35f), la = F(100f, 180f), wa = F(40f, 70f), lb = F(100f, 180f), wb = F(40f, 70f);
                    Vector3 off = new(0.5f * la, 0.5f * lb, 0f);
                    if (UseUnionForL)
                    {
                        // Conservative union of two boxes (lower-bound SDF inside), kept for the comparison measurement (plan 9.9).
                        var a = new KV.OrientedBoxKeepIn(frame.ToWorld(new Vector3(0.5f * la, 0.5f * wa, 0f) - off), new Vector3(0.5f * la, 0.5f * wa, t), frame);
                        var b = new KV.OrientedBoxKeepIn(frame.ToWorld(new Vector3(0.5f * wb, 0.5f * lb, 0f) - off), new Vector3(0.5f * wb, 0.5f * lb, t), frame);
                        scene.SetL(a, b);
                    }
                    else
                    {
                        // Same L as an exact extruded polygon (default since the union under-estimates clearance at the re-entrant edge).
                        var poly = new[] { new Vector2(0f, 0f), new Vector2(la, 0f), new Vector2(la, wa), new Vector2(wb, wa), new Vector2(wb, lb), new Vector2(0f, lb) }
                            .Select(q => q - new Vector2(off.X, off.Y)).ToArray();
                        scene.SetPrism(Vector3.Zero, frame, poly, -t, t);
                    }
                    break;
                }
            }

            scene.Up = VascularScene3D.RandomUnit(rng);
            KV.CrossSectionProfile prof = rng.Next(3) == 0 ? KV.CrossSectionProfile.SmoothTeardrop45 : KV.CrossSectionProfile.Circular;
            float wall = F(1.5f, 3.0f);
            scene.Wall = _ => wall;
            KV.ISdfKeepIn keepIn = scene.KeepIn!;
            VascularScene3D.Shape shape = scene.KeepInShape!;

            int nIn = rng.Next(1, 4), nOut = rng.Next(3, 25);
            var placed = new List<(Vector3 P, Vector3 T, float Outer, float Foot, float L)>();
            float maxTilt = 0f;
            KV.VascularPort? TryPlace(string name, float r, float lead, float flow)
            {
                for (int attempt = 0; attempt < 80; attempt++)
                {
                    float tilt = F(0f, 45f);
                    float outer = r + wall, foot = outer / MathF.Cos(tilt * MathF.PI / 180f), margin = foot + 3f;
                    if (shape.Sample(rng, margin) is not { } smp) continue;
                    Vector3 t = VascularScene3D.Tilt(smp.InwardNormal, tilt, rng);
                    float len = lead + outer + 2f;
                    if (keepIn.EvaluateDistanceAndGradient(smp.Pos + len * t, out _) < outer + 1f) continue;
                    bool clash = false;
                    foreach (var q in placed)
                    {
                        if (Vector3.Distance(smp.Pos, q.P) < foot + q.Foot + 2f ||
                            SegmentDistance(smp.Pos, smp.Pos + len * t, q.P, q.P + q.L * q.T) < outer + q.Outer + 2f) { clash = true; break; }
                    }
                    if (clash) continue;
                    placed.Add((smp.Pos, t, outer, foot, len));
                    maxTilt = MathF.Max(maxTilt, tilt);
                    return new KV.VascularPort(name, smp.Pos, t, r, FlowWeight: flow, StraightLeadInMm: lead);
                }
                return null;
            }

            var inletRadii = Enumerable.Range(0, nIn).Select(_ => F(3.5f, 7.0f)).ToArray();
            foreach (float r in inletRadii) if (TryPlace($"inlet_{scene.Inlets.Count + 1}", r, 4f, 1f) is { } p) scene.Inlets.Add(p);
            for (int k = 0; k < nOut; k++) if (TryPlace($"outlet_{scene.Outlets.Count + 1:D2}", F(1.6f, 2.6f), 3f, 1f) is { } p) scene.Outlets.Add(p);

            string degReason = "";
            if (scene.Inlets.Count == 0 || scene.Outlets.Count == 0)
            {
                // Practically unreachable with the size ranges above; keep the spec valid for the engine and flag it.
                degReason = "NoPortPlaced";
                if (scene.Inlets.Count == 0) scene.Inlets.Add(new KV.VascularPort("inlet_1", Vector3.Zero, Vector3.UnitX, 4f, 1f, 4f));
                if (scene.Outlets.Count == 0) scene.Outlets.Add(new KV.VascularPort("outlet_01", new Vector3(10f, 0f, 0f), Vector3.UnitX, 2f, 1f, 3f));
            }
            for (int i = 0; i < scene.Inlets.Count; i++)
                scene.Inlets[i] = scene.Inlets[i] with { FlowWeight = scene.Outlets.Count / (float)scene.Inlets.Count };

            int nObs = rng.Next(0, 7);
            VascularBounds3Wrapper bounds = new(keepIn.Bounds);
            for (int k = 0; k < nObs; k++)
            {
                int type = rng.Next(4);
                bool wallMounted = rng.NextDouble() < 0.3;
                Vector3 c = Vector3.Zero;
                bool ok = false;
                for (int tries = 0; tries < 50 && !ok; tries++)
                {
                    if (wallMounted && shape.Sample(rng, 1f) is { } ws) { c = ws.Pos; ok = true; }
                    else
                    {
                        c = bounds.Random(rng);
                        ok = keepIn.EvaluateDistanceAndGradient(c, out _) > 4f;
                    }
                }
                if (!ok) continue;
                float clr = F(1f, 3f);
                Vector3 d = VascularScene3D.RandomUnit(rng);
                float hl = F(10f, 50f), r = F(3f, 8f);
                Vector3 half = new(F(3f, 14f), F(3f, 14f), F(3f, 14f));
                KV.VascularFrame3 of = VascularScene3D.RandomFrame(rng);
                float sr = F(4f, 12f);
                KV.ISdfObstacle sdf = type switch
                {
                    0 => new KV.CapsuleObstacleSdf(c - hl * d, c + hl * d, r),
                    1 => new KV.CylinderObstacleSdf(c - hl * d, c + hl * d, r),
                    2 => new KV.OrientedBoxObstacleSdf(c, half, of),
                    _ => new KV.SphereObstacleSdf(c, sr)
                };
                bool nearPort = false;
                foreach (var q in placed)
                    for (int st = 0; st <= 6 && !nearPort; st++)
                        if (sdf.EvaluateDistanceAndGradient(q.P + (st / 6f) * q.L * q.T, out _) - clr < q.Outer + 2f) nearPort = true;
                if (nearPort)
                {
                    if (rng.NextDouble() > 0.15) continue;   // 15 % of the port-clashing obstacles are kept on purpose (degenerate input)
                    degReason = degReason.Length > 0 ? degReason : "ObstacleOnPort";
                }
                string name = $"obs{k}";
                switch (type)
                {
                    case 0: scene.AddCapsule(name, c - hl * d, c + hl * d, r, clr); break;
                    case 1: scene.AddCylinder(name, c - hl * d, c + hl * d, r, clr); break;
                    case 2: scene.AddBox(name, c, half, of, clr); break;
                    default: scene.AddSphere(name, c, sr, clr); break;
                }
            }

            var spec = scene.ToSpec(prof);
            if (degReason.Length == 0 && !AllOutletsReachable(spec)) degReason = "Disconnected";

            var opt = new KV.VascularSynthesisOptions(
                BranchingAlpha: F(0.22f, 0.95f), TargetBranchAngleDeg: F(20f, 110f), MinBendRadiusRatio: F(1.35f, 2.6f),
                PathBalanceWeight: F(0f, 1f), MurrayExponent: F(2.0f, 3.2f), BaseChannelScale: F(0.85f, 1.22f),
                ObstacleOverpassBias: F(-0.4f, 1f), HydraulicBalanceGain: F(0f, 1f), ResidualThroatTilt: F(-0.3f, 0.3f));
            return new Fuzz3DCase(spec, opt, degReason.Length > 0, degReason, scene, shape.Kind, maxTilt);
        }

        private readonly struct VascularBounds3Wrapper
        {
            private readonly KV.VascularBounds3 _b;
            public VascularBounds3Wrapper(KV.VascularBounds3 b) => _b = b;
            public Vector3 Random(Random rng) => _b.Min + new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble()) * _b.Size;
        }

        /// <summary>Necessary solvability check: every outlet lead-in end is topologically reachable from an inlet (geodesic field).</summary>
        private static bool AllOutletsReachable(KV.VascularProblemSpec spec)
        {
            var field = new KV.VascularGeodesicField(spec);
            var src = spec.Inlets.Select(p => p.Position + (p.StraightLeadInMm + p.RadiusMm) * Vector3.Normalize(p.InwardTangent)).ToArray();
            var df = field.ComputeDistanceField(src, 1.5f);
            foreach (KV.VascularPort o in spec.Outlets)
                if (!float.IsFinite(df.SampleDistance(o.Position + (o.StraightLeadInMm + o.RadiusMm) * Vector3.Normalize(o.InwardTangent)))) return false;
            return true;
        }

        internal static float SegmentDistance(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r), s, t;
            if (a <= 1e-9f && e <= 1e-9f) return r.Length();
            if (a <= 1e-9f) { s = 0f; t = Math.Clamp(f / e, 0f, 1f); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-9f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                else
                {
                    float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                    s = den > 1e-9f ? Math.Clamp((b * f - c * e) / den, 0f, 1f) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                    else if (t > 1f) { t = 1f; s = Math.Clamp((b - c) / a, 0f, 1f); }
                }
            }
            return Vector3.Distance(p1 + s * d1, p2 + t * d2);
        }

        // =====================================================================================================
        // Invariants
        // =====================================================================================================

        /// <summary>Legacy invariants plus: every inlet feeds at least one edge and every outlet has exactly one incident edge.</summary>
        internal static string? Validate3D(KV.VascularNetwork net, KV.VascularProblemSpec spec)
        {
            string? legacy = VascularRobustnessFuzzTests.Validate(net, spec);
            if (legacy != null) return legacy;
            foreach (KV.VascularGraphNode n in net.Graph.Nodes)
            {
                if (n.Kind == KV.VascularNodeKind.Inlet && n.IncidentEdgeIds.Count == 0) return $"inlet {n.PortIndex} is not connected (dead inlet)";
                if (n.Kind == KV.VascularNodeKind.Outlet && n.IncidentEdgeIds.Count != 1) return $"outlet {n.PortIndex} has {n.IncidentEdgeIds.Count} incident edges";
            }
            return null;
        }

        internal static KV.VascularSynthesisOptions BaseOptions => VascularGalleryAtlas.ToOptions(
            VascularGalleryAtlas.GenericAxes.ToDictionary(a => a.Name, a => a.Base, StringComparer.Ordinal));

        [Fact]
        public void Diagnostic3D_Scenarios_Are_Robust_With_Base_Dna()
        {
            var problems = new List<string>();
            foreach (Scenario sc in Scenarios)
                foreach (KV.CrossSectionProfile prof in new[] { KV.CrossSectionProfile.Circular, KV.CrossSectionProfile.SmoothTeardrop45 })
                {
                    VascularScene3D scene = sc.Build();
                    KV.VascularProblemSpec spec = scene.ToSpec(prof);
                    var sw = Stopwatch.StartNew();
                    KV.VascularNetwork net = KV.VascularEngine.Build(spec, BaseOptions);
                    sw.Stop();
                    string? bad = Validate3D(net, spec);
                    if (bad != null) problems.Add($"{sc.Name}/{prof}: {bad}");
                    // Regression (plan 9.9): every hand-built scenario is feasible with the Base DNA after the port-opening,
                    // solid-cylinder and multi-inlet fixes (before: sphere, cylinder and tilted-rod scenarios failed at the ports).
                    if (!net.Quality.IsFeasible) problems.Add($"{sc.Name}/{prof}: Base DNA infeasible");
                    var failed = net.Quality.Gates.Where(g => !g.Passed).Select(g =>
                    {
                        var ports = spec.Inlets.Concat(spec.Outlets).ToArray();
                        KV.VascularPort near = ports.OrderBy(p => Vector3.Distance(p.Position, g.Location)).First();
                        return $"{g.Name}({g.Value:F3} @ {Vector3.Distance(near.Position, g.Location):F1} mm from {near.Name})";
                    });
                    _output.WriteLine($"{sc.Name,-20} {prof,-16} feasible={net.Quality.IsFeasible,-5} dP={net.PredictedPressureDropPa,8:F0} Pa Cv={net.PredictedFlowImbalanceCv:F3} " +
                        $"{sw.Elapsed.TotalMilliseconds,6:F0} ms {string.Join(' ', failed)}");
                }
            Assert.True(problems.Count == 0, string.Join("; ", problems));
        }

        [Fact]
        public void Fuzz3D_Engine_Never_Throws_Hangs_Or_Emits_Invalid_Graphs()
        {
            int n = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_FUZZ3D_N"), out int nv) ? Math.Max(1, nv) : 30;
            var failures = new ConcurrentBag<string>();
            int feasible = 0, degenerate = 0;
            Parallel.For(0, n, seed =>
            {
                Fuzz3DCase c;
                try { c = BuildRandomProblem3D(seed); }
                catch (Exception ex) { failures.Add($"seed {seed}: generator {ex.GetType().Name}: {ex.Message}"); return; }
                var sw = Stopwatch.StartNew();
                try
                {
                    KV.VascularNetwork net = KV.VascularEngine.Build(c.Spec, c.Options);
                    sw.Stop();
                    if (Validate3D(net, c.Spec) is { } bad) failures.Add($"seed {seed} ({c.KeepInKind}, {c.Spec.Inlets.Count}->{c.Spec.Outlets.Count}): {bad}");
                    if (sw.Elapsed.TotalSeconds > (n > 100 ? 30.0 : 15.0)) failures.Add($"seed {seed}: took {sw.Elapsed.TotalSeconds:F1} s");
                    if (net.Quality.IsFeasible) Interlocked.Increment(ref feasible);
                    if (c.Degenerate) Interlocked.Increment(ref degenerate);
                }
                catch (Exception ex) { failures.Add($"seed {seed} ({c.KeepInKind}): THREW {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
            });
            _output.WriteLine($"Fuzz3D N={n}: feasible={feasible}, degenerate fixtures={degenerate}, failures={failures.Count}");
            foreach (string f in failures.OrderBy(x => x).Take(30)) _output.WriteLine("  FAIL " + f);
            Assert.True(failures.IsEmpty, $"{failures.Count}/{n} Fuzz3D problems broke the engine; first: {failures.OrderBy(x => x).FirstOrDefault()}");
        }

        // =====================================================================================================
        // Opt-in measurement (server): feasibility, gate histograms, runtime, determinism, galleries
        // =====================================================================================================

        internal sealed record Row(string Class, string Name, string Set, int Index, string Kind, string Profile, int NIn, int NOut, int NObs,
            float MaxTiltDeg, bool Degenerate, string DegReason, bool Feasible, string WorstGate, float WorstMargin, string FailLocation,
            string FailedGates, float PressureDropPa, float Cv, float MeanGenerations, double Ms, string Error);

        [OptInFact("RUN_VASCULAR_3D", "the 3D generality measurement")]
        public void Run3DGeneralityMeasurement()
        {
            int nScen = EnvInt("VASCULAR_3D_N", 60), nFuzz = EnvInt("VASCULAR_FUZZ3D_N", 200), nLegacy = EnvInt("VASCULAR_FUZZ_LEGACY_N", 0);
            string tag = Environment.GetEnvironmentVariable("VASCULAR_3D_TAG") is { Length: > 0 } t ? t : "dev";
            string outDir = Path.Combine(VascularGalleryAtlas.ResolveResultsDirectory(), $"generality3d_{tag}");
            Directory.CreateDirectory(outDir);
            var rows = new ConcurrentBag<Row>();
            var summary = new Dictionary<string, object>(StringComparer.Ordinal);
            var gallery = new List<object>();

            // ---- 1) hand-built scenarios: Base, Mid + Halton DNA, circular and teardrop ----
            foreach (Scenario sc in Scenarios)
                foreach (KV.CrossSectionProfile prof in new[] { KV.CrossSectionProfile.Circular, KV.CrossSectionProfile.SmoothTeardrop45 })
                {
                    var samples = VascularGalleryAtlas.BuildSamples(VascularGalleryAtlas.GenericAxes, nScen);
                    VascularScene3D scene0 = sc.Build();
                    var nets = new KV.VascularNetwork?[samples.Count];
                    Parallel.For(0, samples.Count, i =>
                    {
                        VascularScene3D scene = sc.Build();
                        KV.VascularProblemSpec spec = scene.ToSpec(prof);
                        nets[i] = RunOne(rows, "Scenario", $"{sc.Name}_{ProfTag(prof)}", samples[i].Set, samples[i].Index, scene.KeepInShape!.Kind, prof,
                            spec, VascularGalleryAtlas.ToOptions(samples[i].Params), false, "", 0f);
                    });
                    for (int i = 0; i < samples.Count && i < 4; i++)
                        if (nets[i] is { } net) gallery.Add(WriteGalleryItem(outDir, $"{sc.Name}_{ProfTag(prof)}_{samples[i].Set}_{samples[i].Index:D3}", net, scene0.ToSpec(prof), scene0, rows));
                }

            // ---- 2) Fuzz3D ----
            var fuzzNets = new ConcurrentDictionary<int, (KV.VascularNetwork Net, Fuzz3DCase Case)>();
            Parallel.For(0, nFuzz, seed =>
            {
                Fuzz3DCase c;
                try { c = BuildRandomProblem3D(seed); }
                catch (Exception ex) { rows.Add(ErrorRow("Fuzz3D", seed, "generator " + ex.GetType().Name)); return; }
                var net = RunOne(rows, "Fuzz3D", $"Fuzz3D_{seed}", "Seed", seed, c.KeepInKind, c.Spec.CrossSection.Profile, c.Spec, c.Options, c.Degenerate, c.DegenerateReason, c.MaxTiltDeg);
                if (net != null && seed < 400) fuzzNets[seed] = (net, c);
            });
            foreach (var kv in fuzzNets.Where(x => !x.Value.Case.Degenerate).OrderBy(x => x.Key).Take(16))
                gallery.Add(WriteGalleryItem(outDir, $"Fuzz3D_{kv.Key:D4}", kv.Value.Net, kv.Value.Case.Spec, kv.Value.Case.Scene, rows));

            // ---- 3) legacy regression class (unchanged generator) ----
            Parallel.For(0, nLegacy, seed =>
            {
                var (spec, opt, deg) = VascularRobustnessFuzzTests.BuildRandomProblem(seed);
                RunOne(rows, "Legacy", $"Fuzz{seed}", "Seed", seed, "AxisBox", spec.CrossSection.Profile, spec, opt, deg, deg ? "ObstacleOnPort" : "", 0f);
            });

            // ---- 4) determinism (sequential rebuild of every 25th Fuzz3D seed vs. a parallel build) + sequential runtime ----
            int detChecked = 0, detMismatch = 0;
            var seqMs = new List<double>();
            for (int seed = 0; seed < nFuzz; seed += 25)
            {
                Fuzz3DCase c = BuildRandomProblem3D(seed);
                string a = VascularRobustnessFuzzTests.Fingerprint(KV.VascularEngine.Build(c.Spec, c.Options));
                var sw = Stopwatch.StartNew();
                string b = VascularRobustnessFuzzTests.Fingerprint(KV.VascularEngine.Build(c.Spec, c.Options));
                sw.Stop();
                seqMs.Add(sw.Elapsed.TotalMilliseconds);
                string p = "";
                Parallel.Invoke(() => p = VascularRobustnessFuzzTests.Fingerprint(KV.VascularEngine.Build(c.Spec, c.Options)), () => KV.VascularEngine.Build(BuildRandomProblem3D(seed + 1).Spec, c.Options));
                detChecked++;
                if (a != b || a != p) detMismatch++;
            }

            var all = rows.ToArray();
            WriteRows(Path.Combine(outDir, "rows.csv"), all);
            foreach (var g in all.GroupBy(r => r.Class == "Scenario" ? r.Name : r.Class))
                summary[g.Key] = Summarize(g.ToArray());
            foreach (var g in all.Where(r => r.Class == "Fuzz3D" && !r.Degenerate).GroupBy(r => $"Fuzz3D[{r.Kind},{r.Profile}]"))
                summary[g.Key] = Summarize(g.ToArray());
            summary["Determinism"] = new { Checked = detChecked, Mismatches = detMismatch };
            seqMs.Sort();
            summary["Fuzz3DSequentialRuntime"] = seqMs.Count == 0 ? new { MeanMs = 0.0, P95Ms = 0.0, MaxMs = 0.0 } :
                new { MeanMs = Math.Round(seqMs.Average(), 1), P95Ms = Math.Round(seqMs[Math.Min(seqMs.Count - 1, (int)Math.Ceiling(0.95 * seqMs.Count) - 1)], 1), MaxMs = Math.Round(seqMs[^1], 1) };
            var jo = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(outDir, "summary.json"), JsonSerializer.Serialize(summary, jo));
            File.WriteAllText(Path.Combine(outDir, "gallery_meta.json"), JsonSerializer.Serialize(gallery, jo));
            foreach (var kv in summary) _output.WriteLine($"{kv.Key}: {JsonSerializer.Serialize(kv.Value)}");
            _output.WriteLine($"Output: {outDir}");

            int errors = all.Count(r => r.Error.Length > 0);
            Assert.True(errors == 0, $"{errors} runs threw / produced invalid graphs: {string.Join("; ", all.Where(r => r.Error.Length > 0).Take(5).Select(r => r.Name + ":" + r.Error))}");
            Assert.True(detMismatch == 0, $"{detMismatch}/{detChecked} determinism checks failed");
        }

        private static string ProfTag(KV.CrossSectionProfile p) => p == KV.CrossSectionProfile.Circular ? "Circ" : "Tear";
        private static int EnvInt(string name, int def) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? Math.Max(0, v) : def;

        private static KV.VascularNetwork? RunOne(ConcurrentBag<Row> rows, string cls, string name, string set, int idx, string kind,
            KV.CrossSectionProfile prof, KV.VascularProblemSpec spec, KV.VascularSynthesisOptions opt, bool deg, string degReason, float tilt)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
                sw.Stop();
                string err = Validate3D(net, spec) ?? "";
                if (sw.Elapsed.TotalSeconds > 30) err += $"slow {sw.Elapsed.TotalSeconds:F0}s";
                var failed = net.Quality.Gates.Where(g => !g.Passed).ToArray();
                KV.VascularGateResult worst = net.Quality.Gates.OrderBy(g => g.NormalizedMargin).First();
                string loc = net.Quality.IsFeasible ? "" : VascularGalleryAtlas.ClassifyLocation(net.Graph, spec, failed.OrderBy(g => g.NormalizedMargin).First());
                var m = VascularGalleryAtlas.ComputeMetrics(net.Graph);
                rows.Add(new Row(cls, name, set, idx, kind, ProfTag(prof), spec.Inlets.Count, spec.Outlets.Count, spec.Obstacles.Count, tilt, deg, degReason,
                    net.Quality.IsFeasible, net.Quality.IsFeasible ? "" : worst.Name, worst.NormalizedMargin, loc, string.Join('|', failed.Select(g => g.Name)),
                    net.PredictedPressureDropPa, net.PredictedFlowImbalanceCv, m.MeanGenerations, sw.Elapsed.TotalMilliseconds, err));
                return net;
            }
            catch (Exception ex)
            {
                rows.Add(new Row(cls, name, set, idx, kind, ProfTag(prof), spec.Inlets.Count, spec.Outlets.Count, spec.Obstacles.Count, tilt, deg, degReason,
                    false, "", 0f, "", "", 0f, 0f, 0f, sw.Elapsed.TotalMilliseconds, "THREW " + ex.GetType().Name + ": " + ex.Message.Split('\n')[0]));
                return null;
            }
        }

        private static Row ErrorRow(string cls, int seed, string err) =>
            new(cls, $"{cls}_{seed}", "Seed", seed, "", "", 0, 0, 0, 0f, false, "", false, "", 0f, "", "", 0f, 0f, 0f, 0.0, err);

        private static object WriteGalleryItem(string outDir, string id, KV.VascularNetwork net, KV.VascularProblemSpec spec, VascularScene3D scene, IEnumerable<Row> rows)
        {
            VascularGalleryAtlas.WriteCenterlineCsv(Path.Combine(outDir, id + ".csv"), net.Graph);
            VascularScene3D.WriteSceneJson(Path.Combine(outDir, id + ".scene.json"), spec, scene);
            var failed = net.Quality.Gates.Where(g => !g.Passed).Select(g => g.Name).ToArray();
            return new { Id = id, net.Quality.IsFeasible, Failed = string.Join('|', failed), net.PredictedPressureDropPa, net.PredictedFlowImbalanceCv };
        }

        private static object Summarize(Row[] rows)
        {
            var valid = rows.Where(r => !r.Degenerate && r.Error.Length == 0).ToArray();
            var fails = valid.Where(r => !r.Feasible).ToArray();
            var ms = rows.Select(r => r.Ms).OrderBy(x => x).ToArray();
            return new
            {
                N = rows.Length,
                Degenerate = rows.Count(r => r.Degenerate),
                Errors = rows.Count(r => r.Error.Length > 0),
                FeasiblePct = valid.Length > 0 ? Math.Round(100.0 * valid.Count(r => r.Feasible) / valid.Length, 2) : 0.0,
                BaseFeasible = rows.FirstOrDefault(r => r.Set == "Base")?.Feasible,
                WorstGateHistogram = fails.GroupBy(r => r.WorstGate).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
                AnyGateFailHistogram = fails.SelectMany(r => r.FailedGates.Split('|')).GroupBy(x => x).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
                FailLocationHistogram = fails.GroupBy(r => r.FailLocation).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
                MeanMs = ms.Length > 0 ? Math.Round(ms.Average(), 1) : 0.0,
                P95Ms = ms.Length > 0 ? Math.Round(ms[Math.Min(ms.Length - 1, (int)Math.Ceiling(0.95 * ms.Length) - 1)], 1) : 0.0,
                MaxMs = ms.Length > 0 ? Math.Round(ms[^1], 1) : 0.0
            };
        }

        private static void WriteRows(string path, Row[] rows)
        {
            var sb = new StringBuilder("Class,Name,Set,Index,Kind,Profile,NIn,NOut,NObs,MaxTiltDeg,Degenerate,DegReason,Feasible,WorstGate,WorstMargin,FailLocation,FailedGates,PressureDropPa,Cv,MeanGenerations,Ms,Error\n");
            foreach (Row r in rows.OrderBy(r => r.Class).ThenBy(r => r.Name).ThenBy(r => r.Set).ThenBy(r => r.Index))
                sb.Append(string.Join(',', r.Class, r.Name, r.Set, r.Index, r.Kind, r.Profile, r.NIn, r.NOut, r.NObs, VascularScene3D.F(r.MaxTiltDeg),
                    r.Degenerate ? 1 : 0, r.DegReason, r.Feasible ? 1 : 0, r.WorstGate, VascularScene3D.F(r.WorstMargin), r.FailLocation, r.FailedGates,
                    VascularScene3D.F(r.PressureDropPa), VascularScene3D.F(r.Cv), VascularScene3D.F(r.MeanGenerations), VascularScene3D.F(r.Ms),
                    '"' + r.Error.Replace("\"", "'") + '"')).Append('\n');
            File.WriteAllText(path, sb.ToString());
        }
    }
}
