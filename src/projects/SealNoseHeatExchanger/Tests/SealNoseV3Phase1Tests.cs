using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    /// <summary>Phase 1 of SealNose V3 (X-cross manifold, 3-part joints, standard parts, exchangeable hull).</summary>
    public sealed class SealNoseV3Phase1Tests
    {
        private readonly ITestOutputHelper _out;
        public SealNoseV3Phase1Tests(ITestOutputHelper output) => _out = output;

        internal static ITwoFluidField PlatesY() => new DelegateTwoFluidField(q => MathF.Sin(2f * MathF.PI * q.Y / 6f));

        [Fact]
        public void DefaultParams_FitPrinterEnvelope_AndRespectClearances()
        {
            XCrossParams p = XCrossParams.Default;
            EnvelopeCheckResult env = XCrossDucts.CheckEnvelope(p);
            _out.WriteLine($"A {env.PartA}  B {env.PartB}  C {env.PartC}  flange {env.FlangeWidthMm}×{env.FlangeDepthMm}");
            Assert.True(env.FitsA, $"A {env.PartA} > {env.LimitAC}");
            Assert.True(env.FitsB, $"B {env.PartB} > {env.LimitB}");
            Assert.True(env.FitsC, $"C {env.PartC} > {env.LimitAC}");
            Assert.True(env.PartA.X <= 246f && env.PartA.Y <= 200f && env.PartA.Z <= 200f);
            Assert.True(env.PartB.X <= 240f && env.PartB.Y <= 200f && env.PartB.Z <= 200f);
            Assert.True(env.PartC.X <= 246f && env.PartC.Y <= 200f && env.PartC.Z <= 200f);
            Assert.True(env.FlangeWidthMm <= 232f && env.FlangeDepthMm <= 198f);
            Assert.InRange(env.CenterBridgeMm, 34f - 1e-3f, 200f);
            Assert.Equal(56f, p.JointCentreXMm, 3);
            Assert.True(JointsAndFasteners.MinFlangeRimMm(p) >= 20f - 0.05f, $"rim {JointsAndFasteners.MinFlangeRimMm(p)}");

            float nominal = JointsAndFasteners.GrooveFill(0f);
            float worst = JointsAndFasteners.GrooveFill(-JointsAndFasteners.FdmToleranceMm);
            _out.WriteLine($"O-ring fill nominal {nominal:P1}, worst {worst:P1}");
            Assert.InRange(nominal, 0.65f, 0.80f);
            Assert.True(worst < 0.88f);

            // round trip of the parameter dictionary
            XCrossParams back = XCrossParams.FromDictionary(p.ToDictionary());
            Assert.Equal(p, back);
        }

        [Fact]
        public void Manifold_ZeroLeaks_MinWallGate_AndOpenJointRings()
        {
            var sw = Stopwatch.StartNew();
            XCrossFastGateReport r = XCrossManifoldField.EvaluateFastGates(XCrossParams.Default, PlatesY(), null, 2.0f);
            _out.WriteLine(JsonSerializer.Serialize(r) + $"  ({sw.Elapsed.TotalSeconds:F1} s)");
            Assert.Equal(0, r.HotColdLeakVoxels);
            Assert.True(r.MeasuredMinWallMm >= 1.1f, $"min wall {r.MeasuredMinWallMm}");
            Assert.False(r.JointHasLamellae);
            Assert.Equal(2, r.JointOpenRingsTop);
            Assert.Equal(2, r.JointOpenRingsBottom);
            Assert.True(r.OverlapVolumeMm3 > 0f);

            // dense random leak probe incl. the rhombus rim and the noses
            var f = new XCrossManifoldField(PlatesY(), XCrossParams.Default);
            var rng = new Random(7);
            for (int i = 0; i < 20000; i++)
            {
                var q = new Vector3(rng.NextSingle() * 200f - 100f, rng.NextSingle() * 180f - 90f, rng.NextSingle() * 180f - 90f);
                (float h, float c) = f.EvaluateFluids(q);
                Assert.False(h < 0f && c < 0f, $"leak at {q}");
            }
        }

        [Fact]
        public void HullStyleSwap_BitIdenticalFluids_AndZeroKeepOutViolations()
        {
            XCrossParams p = XCrossParams.Default;
            ITwoFluidField field = PlatesY();
            XCrossAssemblySdfs ai = XCrossAssemblyBuilder.Build(p, field, HullStyleRegistry.Create("intertwined"));
            XCrossAssemblySdfs asm = XCrossAssemblyBuilder.Build(p, field, HullStyleRegistry.Create("smooth"));
            Assert.Equal("intertwined", ai.HullName);
            Assert.Equal("smooth", asm.HullName);

            var rng = new Random(12345);
            Vector3 size = ai.BoundsMax - ai.BoundsMin;
            int differentSolid = 0;
            for (int i = 0; i < 10000; i++)
            {
                Vector3 q = ai.BoundsMin + new Vector3(rng.NextSingle() * size.X, rng.NextSingle() * size.Y, rng.NextSingle() * size.Z);
                Assert.Equal(BitConverter.SingleToInt32Bits(ai.Hot(q)), BitConverter.SingleToInt32Bits(asm.Hot(q)));
                Assert.Equal(BitConverter.SingleToInt32Bits(ai.Cold(q)), BitConverter.SingleToInt32Bits(asm.Cold(q)));
                if (MathF.Sign(ai.FullSolid(q)) != MathF.Sign(asm.FullSolid(q))) differentSolid++;
            }
            _out.WriteLine($"solid sign differs at {differentSolid} / 10000 samples (hull styles really differ)");
            Assert.True(differentSolid > 0);

            foreach (XCrossAssemblySdfs a in new[] { ai, asm })
            {
                foreach (Vector3 q in KeepOutProbes(p))
                {
                    Assert.True(a.KeepOut(q) < 0f, $"{a.HullName}: probe {q} not in keep-out");
                    Assert.True(a.FullSolid(q) > 0f, $"{a.HullName}: keep-out feature blocked at {q}");
                }
                // fan sealing faces stay plane and present
                foreach (float sx in new[] { -1f, 1f })
                {
                    var face = new Vector3(sx * (p.PortAxisOffsetXMm + 58f), 30f, p.ZTopMm - 0.3f);
                    Assert.True(a.FullSolid(face) < 0f, $"{a.HullName}: fan plate missing at {face}");
                    Assert.True(a.FullSolid(face + new Vector3(0, 0, 0.6f)) > 0f, $"{a.HullName}: something above the fan face at {face}");
                }
                // outer wall ≥ 2.4 mm everywhere outside both ducts
                int viol = 0, checkedPts = 0;
                var r2 = new Random(99);
                for (int i = 0; i < 60000 && checkedPts < 6000; i++)
                {
                    Vector3 q = a.BoundsMin + new Vector3(r2.NextSingle() * size.X, r2.NextSingle() * size.Y, r2.NextSingle() * size.Z);
                    if (q.Z > p.ZTopMm - 0.5f || q.Z < -p.ZBotMm + 3f) continue;
                    float tube = MathF.Min(XCrossDucts.HotTubeSdf(p, q), XCrossDucts.ColdTubeSdf(p, q));
                    if (!(tube > 0.1f && tube < p.OuterWallMm - 0.1f)) continue;
                    checkedPts++;
                    if (a.FullSolid(q) >= 0f) viol++;
                }
                _out.WriteLine($"{a.HullName}: outer-wall probes {checkedPts}, violations {viol}");
                Assert.True(checkedPts > 500);
                Assert.Equal(0, viol);
            }
        }

        /// <summary>Points that must lie in open keep-out features (bores, pockets, seats, grooves, vent exits, notch, fan holes).</summary>
        internal static IEnumerable<Vector3> KeepOutProbes(XCrossParams p)
        {
            float hc = p.HalfCoreMm, t = p.FlangeThicknessMm;
            foreach (float zs in new[] { 1f, -1f })
            {
                float zf = zs * hc;
                foreach (JointBolt b in JointsAndFasteners.GetJointBoltPositions(p))
                {
                    var c = new Vector3(b.Xy, 0f);
                    yield return c + new Vector3(0, 0, zf - zs * 3f);                // bore in B flange
                    yield return c + new Vector3(0, 0, zf + zs * 3f);                // bore in A/C flange
                    yield return c + new Vector3(3.2f, 0, zf - zs * (t + 1f));      // washer seat / head (B)
                    yield return c + new Vector3(3.0f, 0, zf + zs * (t - 1f));      // hex pocket (A/C)
                }
                Vector2 g = JointsAndFasteners.SampleContour(p, JointsAndFasteners.GrooveCentreOffsetMm, 16, 1f).First();
                yield return new Vector3(zs > 0 ? g.X : -g.X, g.Y, zf - zs * 1.0f);
                yield return new Vector3(zs > 0 ? -g.X : g.X, g.Y, zf - zs * 1.0f);
                yield return new Vector3(0.5f, p.FlangeHalfYMm - 0.3f, zf - zs * 1.0f);   // vent exit +y (bypass arc)
                yield return new Vector3(0.5f, -p.FlangeHalfYMm + 0.3f, zf - zs * 1.0f);  // vent exit −y
                yield return new Vector3(0f, 18f, zf - zs * 1.0f);                     // vent between bolts
            }
            foreach (Vector2 c in JointsAndFasteners.GetFanBoltPositions(p))
            {
                yield return new Vector3(c, p.ZTopMm - 2f);
                yield return new Vector3(c.X + 3.0f, c.Y, p.ZTopMm - p.FanPlateThicknessMm + 1f);
            }
            float notchX = p.PortAxisOffsetXMm + 0.5f * p.FanFrameSizeMm - 1f;
            yield return new Vector3(notchX, JointsAndFasteners.FanCableNotchYMm, p.ZTopMm - 4f);
            yield return new Vector3(-notchX, JointsAndFasteners.FanCableNotchYMm, p.ZTopMm - 4f);
        }

        [Fact]
        public void Fasteners_FanPattern_Dn100_AsymmetricPins_AndMechanicsSf()
        {
            XCrossParams p = XCrossParams.Default;
            IReadOnlyList<Vector2> fan = JointsAndFasteners.GetFanBoltPositions(p);
            Assert.Equal(8, fan.Count);
            foreach (float sx in new[] { -1f, 1f })
            {
                Vector2[] holes = fan.Where(v => MathF.Sign(v.X - 0f) == sx && MathF.Abs(v.X - sx * 62f) < 60f).ToArray();
                Assert.Equal(4, holes.Length);
                Assert.Equal(sx * 62f, holes.Average(h => h.X), 3);
                Assert.Equal(0f, holes.Average(h => h.Y), 3);
                Assert.Equal(105f, holes.Max(h => h.X) - holes.Min(h => h.X), 3);
                Assert.Equal(105f, holes.Max(h => h.Y) - holes.Min(h => h.Y), 3);
            }

            // DN100: OD 99.0 (EN 1506), ID 94.2 at x = ±62
            float zSp = -p.ZBotMm + 30f;
            Assert.Equal(0f, JointsAndFasteners.SpigotsSdf(p, new Vector3(62f + 49.5f, 0f, zSp)), 2);
            Assert.Equal(0f, JointsAndFasteners.SpigotsSdf(p, new Vector3(-62f, 49.5f, zSp)), 2);
            Assert.Equal(0f, XCrossDucts.HotDuctSdf(p, new Vector3(-62f + 47.1f, 0f, zSp)), 1);
            Assert.Equal(0f, XCrossDucts.ColdDuctSdf(p, new Vector3(62f - 47.1f, 0f, zSp)), 1);

            PartsAndMechanics pm = JointsAndFasteners.ComputePartsAndMechanics(p);
            _out.WriteLine(JsonSerializer.Serialize(pm, new JsonSerializerOptions { WriteIndented = true }));
            Assert.True(pm.Mechanics.MaxPerimeterSpacingMm <= 80f, $"perimeter spacing {pm.Mechanics.MaxPerimeterSpacingMm}");
            // no bolt inside the channel depth; the centre bridge has exactly its two end bolts (0, ±(FlangeDepth/2 − 8))
            IReadOnlyList<JointBolt> jb = JointsAndFasteners.GetJointBoltPositions(p);
            Assert.DoesNotContain(jb, b => MathF.Abs(b.Xy.Y) < 0.5f * p.DepthEndMm && MathF.Abs(b.Xy.X) < p.FlangeHalfXMm - 20f);
            JointBolt[] centre = jb.Where(b => b.IsCenter).OrderBy(b => b.Xy.Y).ToArray();
            Assert.Equal(2, centre.Length);
            Assert.Equal(p.FlangeHalfYMm - JointsAndFasteners.BoltInsetFromEdgeMm, centre[1].Xy.Y, 2);
            Assert.Equal(-centre[1].Xy.Y, centre[0].Xy.Y, 2);
            JointMechanics m = pm.Mechanics;
            _out.WriteLine($"bridge: span {m.BridgeSpanMm:F0} mm, h_eff {m.BridgeHeightMm:F0} mm, I {m.BridgeInertiaMm4:F0} mm⁴, σ {m.BridgeStressMPa:F2} MPa, SF {m.SfBridge:F1}, δ {m.BridgeDeflectionMm:F4} mm (≤ {m.AllowedDeflectionMm:F3})");
            for (float d = 26f; d <= 40f; d += 2f)
            {
                JointMechanics md = JointsAndFasteners.ComputePartsAndMechanics(p with { KeelDepthMm = d }).Mechanics;
                _out.WriteLine($"keel {d:F0}: SF {md.SfBridge:F1}, δ {md.BridgeDeflectionMm:F4}, ok {md.DeflectionOk}");
            }
            float dMin = JointsAndFasteners.MinKeelDepthForDeflection(p, 26f, 48f);
            _out.WriteLine($"min keel depth for δ/SF: {dMin}");
            Assert.Equal(dMin, p.KeelDepthMm, 2); // default = smallest keel that meets δ and SF
            Assert.Equal(2f * centre[1].Xy.Y, m.BridgeSpanMm, 2);
            Assert.True(m.BridgeHeightMm >= 22f);
            Assert.True(m.SfBridge >= 3.0f, $"bridge SF {m.SfBridge}");
            Assert.True(m.BridgeDeflectionMm <= m.AllowedDeflectionMm, $"bridge δ {m.BridgeDeflectionMm}");
            Assert.True(m.DeflectionOk);
            Assert.True(m.SafetyFactor >= 3.0f, $"SF {m.SafetyFactor}");

            // the keel is really solid in part B along the whole channel depth (x = 0, below the face features)
            XCrossAssemblySdfs asmK = XCrossAssemblyBuilder.Build(p, PlatesY(), null);
            foreach (float zs in new[] { 1f, -1f })
                for (float y = -0.5f * p.DepthEndMm; y <= 0.5f * p.DepthEndMm; y += 2f)
                    for (float d = 3f; d <= p.KeelDepthMm - 3f; d += 1f)
                    {
                        var q = new Vector3(0f, y, zs * (p.HalfCoreMm - d));
                        Assert.True(asmK.PartB_Core(q) < 0f, $"keel not solid at {q}");
                    }
            Assert.Equal(8, pm.FanBoltCount);
            Assert.True(pm.JointOringLengthsMm.Count == 4 && pm.JointOringLengthsMm.All(l => l > 200f && l < 600f));

            // vent gap: open at ±y, continuous along y, always within |x| ≤ 7.8 (never touches the 2.5 mm O-ring land)
            float hy = p.FlangeHalfYMm;
            Assert.True(JointsAndFasteners.VentGap2(p, 0f, hy + 0.5f) < 0f && JointsAndFasteners.VentGap2(p, 0f, -hy - 0.5f) < 0f);
            for (float y = -hy; y <= hy; y += 0.25f)
            {
                bool open = false;
                for (float x = -1f; x <= 7.4f && !open; x += 0.1f) open = JointsAndFasteners.VentGap2(p, x, y) < 0f;
                Assert.True(open, $"vent interrupted at y = {y}");
                for (float x = 7.8f; x <= 20f; x += 0.1f)
                {
                    Assert.False(JointsAndFasteners.VentGap2(p, x, y) < 0f, $"vent too wide at ({x}, {y})");
                    Assert.False(JointsAndFasteners.VentGap2(p, -x, y) < 0f, $"vent too wide at ({-x}, {y})");
                }
            }
            // groove land: vent never closer than 2.5 mm to a channel / groove
            for (float y = -hy; y <= hy; y += 1f)
                for (float x = -8f; x <= 8f; x += 0.2f)
                    if (JointsAndFasteners.VentGap2(p, x, y) < 0f)
                    {
                        (float dh, float dc) = JointsAndFasteners.JointChannelDistance2(p, x, y, 1f);
                        Assert.True(MathF.Min(dh, dc) > JointsAndFasteners.GrooveCentreOffsetMm + 0.5f * JointsAndFasteners.GrooveWidthMm + 2.5f);
                    }

            // asymmetric pins: a 180° turn about z never maps the pin set onto itself; pins clear of bolts
            IReadOnlyList<Vector2> pins = JointsAndFasteners.GetPinPositions(p);
            Assert.Equal(2, pins.Count);
            bool selfMatch = pins.All(a => pins.Any(b => Vector2.Distance(-a, b) < 1f));
            Assert.False(selfMatch);
            foreach (Vector2 pin in pins)
            {
                Assert.True(JointsAndFasteners.FlangeOutline2(p, pin.X, pin.Y) < -5f);
                foreach (JointBolt b in JointsAndFasteners.GetJointBoltPositions(p))
                    Assert.True(Vector2.Distance(pin, b.Xy) >= 8f, $"pin {pin} too close to bolt {b.Xy}");
            }
        }

        [Theory]
        [InlineData("intertwined")]
        [InlineData("smooth")]
        public void Printability_CoreOverhang_AndZeroFloatingStarts(string style)
        {
            var sw = Stopwatch.StartNew();
            XCrossFastGateReport r = XCrossManifoldField.EvaluateFastGates(XCrossParams.Default, PlatesY(), HullStyleRegistry.Create(style), 0.5f);
            _out.WriteLine(JsonSerializer.Serialize(r) + $"  ({sw.Elapsed.TotalSeconds:F1} s)");
            Assert.Equal(0, r.CoreFloatingStarts);
            Assert.True(r.CoreMaxOverhangDeg <= 50f, $"{style}: max overhang {r.CoreMaxOverhangDeg:F1}° ({r.CoreOverhangVoxels} voxels, {r.CoreOverhangFraction:P2})");
            Assert.Equal(0, r.HotColdLeakVoxels);
            Assert.True(r.PassesHardGates, $"{style}: hard gates failed");
        }

        [Theory]
        [InlineData("intertwined")]
        [InlineData("smooth")]
        public void Printability_PartsAandC_InPrintOrientation(string style)
        {
            XCrossParams p = XCrossParams.Default;
            XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, PlatesY(), HullStyleRegistry.Create(style));
            // A flipped (fan face on the bed); the joint flange slab on top is the documented bridge zone (pockets)
            XCrossPrintReport ra = XCrossManifoldField.EvaluatePartPrintability(a.PartA_Print, a.PrintBoundsA.Min, a.PrintBoundsA.Max, 1.5f,
                p.HeadHeightMm - p.FlangeThicknessMm - 1.5f);
            // C flipped (joint flange on the bed, spigots up) — whole part
            XCrossPrintReport rc = XCrossManifoldField.EvaluatePartPrintability(a.PartC_Print, a.PrintBoundsC.Min, a.PrintBoundsC.Max, 1.5f, p.FootHeightMm);
            _out.WriteLine($"{style} A: {JsonSerializer.Serialize(ra)}");
            _out.WriteLine($"{style} C: {JsonSerializer.Serialize(rc)}");
            Assert.Equal(0, ra.FloatingStarts);
            Assert.Equal(0, rc.FloatingStarts);
            Assert.True(ra.MaxOverhangDeg <= 50f, $"A {ra.MaxOverhangDeg:F1}°");
            Assert.True(rc.MaxOverhangDeg <= 50f, $"C {rc.MaxOverhangDeg:F1}°");
            // the print transforms really put the parts on the bed
            Assert.True(a.PartA_Print(new Vector3(p.PortAxisOffsetXMm + 58f, 30f, 0.3f)) < 0f, "A fan plate not on the bed");
            Assert.True(a.PartC_Print(new Vector3(0f, 0.5f * p.DepthEndMm + 10f, 0.3f)) < 0f, "C flange not on the bed");
        }

        [Fact]
        public void Ports_AreOpen_RayTestThroughFanAndDn100Faces()
        {
            XCrossParams p = XCrossParams.Default;
            foreach (string style in new[] { "intertwined", "smooth" })
            {
                XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, PlatesY(), HullStyleRegistry.Create(style));
                int rays = 0;
                foreach (float sx in new[] { -1f, 1f })
                    for (int k = -1; k < 12; k++)
                    {
                        Vector2 c = new(sx * p.PortAxisOffsetXMm, 0f);
                        if (k >= 0) c += 35f * new Vector2(MathF.Cos(k * MathF.PI / 6f), MathF.Sin(k * MathF.PI / 6f));
                        rays++;
                        for (float z = p.ZTopMm - 40f; z <= p.ZTopMm + 2f; z += 0.25f)
                            Assert.True(a.FullSolid(new Vector3(c, z)) > 0f, $"{style}: fan port closed at ({c}, {z})");
                        Assert.True(a.FullSolid(new Vector3(c, p.ZTopMm)) > 0f);
                        for (float z = -p.ZBotMm - 2f; z <= -p.ZBotMm + 40f; z += 0.25f)
                            Assert.True(a.FullSolid(new Vector3(c, z)) > 0f, $"{style}: DN100 port closed at ({c}, {z})");
                        Assert.True(a.FullSolid(new Vector3(c, -p.ZBotMm)) > 0f);
                    }
                Assert.Equal(26, rays);
                // wide rays: r = 55 (fan) from the fan face, r = 45 (DN100) from the DN100 face, down to the joint |z| = hc.
                // Every point inside the own fluid must be open; closures are only allowed where the duct itself has
                // contracted (point outside the fluid). Report the free depth of each ray.
                float hc = p.HalfCoreMm;
                foreach (float sx in new[] { -1f, 1f })
                    for (int k = 0; k < 12; k++)
                    {
                        var dir = new Vector2(MathF.Cos(k * MathF.PI / 6f), MathF.Sin(k * MathF.PI / 6f));
                        Vector2 cf = new Vector2(sx * p.PortAxisOffsetXMm, 0f) + 55f * dir;
                        Vector2 cd = new Vector2(sx * p.PortAxisOffsetXMm, 0f) + 45f * dir;
                        float freeF = float.NaN, freeD = float.NaN;
                        for (float z = p.ZTopMm + 2f; z >= hc; z -= 0.25f)
                        {
                            var q = new Vector3(cf, z);
                            bool open = a.FullSolid(q) > 0f;
                            if (!open && float.IsNaN(freeF)) freeF = p.ZTopMm - z;
                            if (z <= p.ZTopMm - 0.25f) Assert.True(open || a.Hot(q) >= 0f, $"{style}: fan r55 blocked inside fluid at ({cf}, {z})");
                        }
                        for (float z = -p.ZBotMm - 2f; z <= -hc; z += 0.25f)
                        {
                            var q = new Vector3(cd, z);
                            bool open = a.FullSolid(q) > 0f;
                            if (!open && float.IsNaN(freeD)) freeD = z + p.ZBotMm;
                            if (z >= -p.ZBotMm + 0.25f) Assert.True(open || a.Cold(q) >= 0f, $"{style}: DN100 r45 blocked inside fluid at ({cd}, {z})");
                        }
                        _out.WriteLine($"{style} x{sx:+0;-0} k{k}: fan r55 free {(float.IsNaN(freeF) ? "to hc" : freeF.ToString("F1"))} mm, DN100 r45 free {(float.IsNaN(freeD) ? "to hc" : freeD.ToString("F1"))} mm");
                    }
                // fluids themselves still end exactly at the port faces
                Assert.True(a.Hot(new Vector3(p.PortAxisOffsetXMm, 0f, p.ZTopMm + 0.5f)) > 0f);
                Assert.True(a.Hot(new Vector3(p.PortAxisOffsetXMm, 0f, p.ZTopMm - 0.5f)) < 0f);
                Assert.True(a.Cold(new Vector3(p.PortAxisOffsetXMm, 0f, -p.ZBotMm - 0.5f)) > 0f);
            }
        }

        [Fact]
        public void ToolAccess_RayTestForEveryBolt()
        {
            XCrossParams p = XCrossParams.Default;
            float hc = p.HalfCoreMm, t = p.FlangeThicknessMm;
            foreach (string style in new[] { "intertwined", "smooth" })
            {
                XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(p, PlatesY(), HullStyleRegistry.Create(style));
                int rays = 0;
                void Ray(Vector2 c, float z0, float dir, float len, float radius, string what)
                {
                    rays++;
                    for (int k = -1; k < 8; k++)
                    {
                        Vector2 o = k < 0 ? c : c + radius * new Vector2(MathF.Cos(k * MathF.PI / 4f), MathF.Sin(k * MathF.PI / 4f));
                        for (float s = 0.2f; s <= len; s += 0.25f)
                        {
                            var q = new Vector3(o, z0 + dir * s);
                            Assert.True(a.FullSolid(q) > 0f, $"{style}: {what} blocked at {q}");
                        }
                    }
                }
                foreach (float zs in new[] { 1f, -1f })
                    foreach (JointBolt b in JointsAndFasteners.GetJointBoltPositions(p))
                    {
                        // head + washer side (part B): Ø9 hex-key ray away from B's flange back face
                        Ray(b.Xy, zs * (hc - t), -zs, JointsAndFasteners.ToolAccessLengthMm, 4.0f, $"head {b.Xy} z{zs}");
                        // nut side (A / C): ray away from the nut pocket
                        Ray(b.Xy, zs * (hc + t), zs, JointsAndFasteners.NutAccessLengthMm, 3.5f, $"nut {b.Xy} z{zs}");
                        // bore through both flanges
                        Ray(b.Xy, zs * (hc - t), zs, 2f * t, 1.8f, $"bore {b.Xy} z{zs}");
                    }
                foreach (Vector2 c in JointsAndFasteners.GetFanBoltPositions(p))
                {
                    Ray(c, p.ZTopMm, +1f, 30f, 4.0f, $"fan head {c}");                                         // above the fan
                    Ray(c, p.ZTopMm - p.FanPlateThicknessMm, -1f, JointsAndFasteners.ToolAccessLengthMm, 3.5f, $"fan nut {c}");
                    Ray(c, p.ZTopMm - p.FanPlateThicknessMm, +1f, p.FanPlateThicknessMm, 1.8f, $"fan bore {c}");
                }
                Assert.Equal(2 * 3 * JointsAndFasteners.GetJointBoltPositions(p).Count + 3 * 8, rays);
            }
        }

        /// <summary>
        /// Reviewer requirement: the sub-voxel support re-check (<c>FineSupported</c>) must never bridge a REAL air gap. A 4 × 4
        /// × 3 mm island floats above a bed-supported slab with a true gap of 0.5·vox resp. 1.0·vox. (a) Direct check of
        /// <c>FineSupported</c> for 10 sub-voxel phases of the island bottom (positive control: gap 0 → supported). (b) End to
        /// end through <see cref="XCrossManifoldField.EvaluatePartPrintability"/> with the island as a coarse candidate.
        /// </summary>
        [Theory]
        [InlineData(0.5f)]
        [InlineData(1.0f)]
        public void FineSupported_CatchesRealFloatingIslands(float gapInVoxels)
        {
            const float vox = 1.0f;
            float gap = gapInVoxels * vox;
            static Func<Vector3, float> Scene(float islandBottom, float gapMm) => q =>
            {
                float slab = Box(q, new Vector3(0f, 0f, 0.5f * (islandBottom - gapMm - 1f)), new Vector3(10f, 10f, 0.5f * (islandBottom - gapMm + 1f)));
                float island = Box(q, new Vector3(0f, 0f, islandBottom + 1.5f), new Vector3(2f, 2f, 1.5f));
                return MathF.Min(slab, island);
            };
            var fine = typeof(XCrossManifoldField).GetMethod("FineSupported", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?? throw new MissingMethodException("XCrossManifoldField.FineSupported");
            bool Supported(Func<Vector3, float> sdf, Vector3 c) => (bool)fine.Invoke(null, new object[] { sdf, c, vox })!;

            // (a) candidate voxel centre c at the first island layer; island bottom c.z − φ·vox for φ ∈ [0, 1)
            var c = new Vector3(0.1f, -0.2f, 6.25f);
            for (int s = 0; s < 10; s++)
            {
                float phi = 0.02f + 0.097f * s;
                float zb = c.Z - phi * vox;
                Assert.False(Supported(Scene(zb, gap), c), $"gap {gapInVoxels}·vox, phase {phi:F2}: floating island reported as supported");
                Assert.True(Supported(Scene(zb, 0f), c), $"control: attached island (phase {phi:F2}) must be supported");
            }

            // (b) end to end: the island bottom phase is chosen so the coarse layer below is air (candidate → fine re-check)
            const int firstLayer = 6;
            float zK = 0.25f * vox + firstLayer * vox;
            float phase = gapInVoxels < 0.9f ? 0.6f : 0.1f; // φ + gap > 1 → layer below empty
            Func<Vector3, float> scene = Scene(zK - phase * vox, gap);
            XCrossPrintReport r = XCrossManifoldField.EvaluatePartPrintability(scene, new Vector3(-10f, -10f, 0f), new Vector3(10f, 10f, 12f), vox, 12f);
            _out.WriteLine($"gap {gapInVoxels}·vox: floating starts {r.FloatingStarts}");
            Assert.True(r.FloatingStarts >= 1, $"gap {gapInVoxels}·vox: real floating island not detected");
            XCrossPrintReport ok = XCrossManifoldField.EvaluatePartPrintability(Scene(zK - phase * vox, 0f), new Vector3(-10f, -10f, 0f), new Vector3(10f, 10f, 12f), vox, 12f);
            Assert.Equal(0, ok.FloatingStarts);
        }

        private static float Box(Vector3 q, Vector3 centre, Vector3 half)
        {
            Vector3 d = Vector3.Abs(q - centre) - half;
            Vector3 o = Vector3.Max(d, Vector3.Zero);
            return o.Length() + MathF.Min(MathF.Max(d.X, MathF.Max(d.Y, d.Z)), 0f);
        }

        [Theory]
        [InlineData(135f)]
        [InlineData(200f)]
        [InlineData(95f)]
        public void Waist_IsC1_NoVKink(float waist)
        {
            XCrossParams p = XCrossParams.Default with { WaistWidthMm = waist };
            const float h = 0.01f;
            foreach (bool hot in new[] { true, false })
            {
                DuctSection s0 = XCrossDucts.Section(p, 0f, hot), sp = XCrossDucts.Section(p, h, hot), sm = XCrossDucts.Section(p, -h, hot);
                float aPlus = (sp.A - s0.A) / h, aMinus = (s0.A - sm.A) / h;
                float cPlus = (sp.Cx - s0.Cx) / h, cMinus = (s0.Cx - sm.Cx) / h;
                Assert.True(MathF.Abs(aPlus) < 0.05f && MathF.Abs(aMinus) < 0.05f, $"waist {waist}: a'(0±) = {aPlus}, {aMinus}");
                Assert.True(MathF.Abs(cPlus - cMinus) < 0.05f, $"waist {waist}: cx' jump {cPlus} vs {cMinus}");
                Assert.Equal(0.5f * waist, s0.A, 2);
            }
        }
    }

    /// <summary>On-demand renders / report of the V3 phase-1 geometry (called by <see cref="SealNoseExplorationRunnerTests"/>).</summary>
    public static class SealNoseV3Phase1Runner
    {
        private static readonly Vector3 Hot = new(0.95f, 0.45f, 0.18f);
        private static readonly Vector3 Cold = new(0.20f, 0.70f, 0.95f);
        private static readonly Vector3 Solid = new(0.22f, 0.23f, 0.25f);
        private static readonly Vector3 Back = new(0.97f, 0.97f, 0.96f);
        private static readonly Vector3 Line = new(0.55f, 0.10f, 0.55f);

        public static void RunPhase1(string repoRoot, Action<string> log)
        {
            string dir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "phase1");
            Directory.CreateDirectory(dir);
            var sw = Stopwatch.StartNew();
            XCrossParams p = XCrossParams.Default;
            ITwoFluidField field = SealNoseV3Phase1Tests.PlatesY();
            HullStyleConfig cfg = HullStyleConfig.Load(HullStyleConfig.ProjectPath(repoRoot));
            XCrossAssemblySdfs ai = XCrossAssemblyBuilder.Build(p, field, new IntertwinedHullStyle(cfg));
            XCrossAssemblySdfs asm = XCrossAssemblyBuilder.Build(p, field, new SmoothHullStyle(cfg));

            // longitudinal y = 0 cut with the quarter-period shifted test field (cos → the rhombus is filled by the
            // hot sheet that lies in y = 0, rims/tips visible) next to the z = 0 cross-section (warm/cold/wall stripes)
            var shifted = new DelegateTwoFluidField(q => MathF.Sin(2f * MathF.PI * q.Y / 6f + 0.5f * MathF.PI));
            XCrossAssemblySdfs aShift = XCrossAssemblyBuilder.Build(p, shifted, new IntertwinedHullStyle(cfg));
            RenderSectionPanels(aShift, ai, Path.Combine(dir, "v3_phase1_section_y0.png"), 0.25f);
            log($"section {sw.Elapsed.TotalSeconds:F1} s");
            RenderPartsAbc(ai, Path.Combine(dir, "v3_phase1_parts_abc.png"), 0.35f);
            log($"parts {sw.Elapsed.TotalSeconds:F1} s");
            var ro = new RenderOptions { Width = 1600, Height = 1000, SdfResolutionScale = 0.4f, SdfMaxSteps = 160 };
            Func<Vector3, float> sol = ai.FullSolid, hot = ai.Hot, cold = ai.Cold;
            SealNoseStlRenderer.RenderSdf(new[]
            {
                new RenderSdfLayer(q => MathF.Max(sol(q), -q.Y), SealNoseStlRenderer.SolidColor),
                new RenderSdfLayer(q => MathF.Max(hot(q), -q.Y), SealNoseStlRenderer.HotColor),
                new RenderSdfLayer(q => MathF.Max(cold(q), -q.Y), SealNoseStlRenderer.ColdColor)
            }, ai.BoundsMin, ai.BoundsMax, Path.Combine(dir, "v3_phase1_intertwined_front.png"), ro);
            log($"front {sw.Elapsed.TotalSeconds:F1} s");
            SealNoseStlRenderer.RenderSdf(ai.FullSolid, ai.BoundsMin, ai.BoundsMax, Path.Combine(dir, "v3_phase1_intertwined_iso.png"), SealNoseStlRenderer.SolidColor, ro);
            log($"iso intertwined {sw.Elapsed.TotalSeconds:F1} s");
            SealNoseStlRenderer.RenderSdf(asm.FullSolid, asm.BoundsMin, asm.BoundsMax, Path.Combine(dir, "v3_phase1_smooth_iso.png"), SealNoseStlRenderer.SolidColor, ro);
            log($"iso smooth {sw.Elapsed.TotalSeconds:F1} s");

            XCrossFastGateReport gates = XCrossManifoldField.EvaluateFastGates(p, field, new IntertwinedHullStyle(cfg), 1.5f);
            XCrossFastGateReport gatesSmooth = XCrossManifoldField.EvaluateFastGates(p, field, new SmoothHullStyle(cfg), 2.0f);
            var report = new Dictionary<string, object>
            {
                ["Params"] = p.ToDictionary(),
                ["HullStyle"] = cfg,
                ["Envelope"] = XCrossDucts.CheckEnvelope(p),
                ["MinFlangeRimMm"] = JointsAndFasteners.MinFlangeRimMm(p),
                ["GatesIntertwined"] = gates,
                ["GatesSmooth"] = gatesSmooth,
                ["PartsAndMechanics"] = JointsAndFasteners.ComputePartsAndMechanics(p),
                ["JointBolts"] = JointsAndFasteners.GetJointBoltPositions(p).Select(b => new { b.Xy.X, b.Xy.Y, b.IsCenter }).ToArray(),
                ["Pins"] = JointsAndFasteners.GetPinPositions(p).Select(v => new { v.X, v.Y }).ToArray(),
                ["PrintOrientation"] = new Dictionary<string, string>
                {
                    ["A"] = "flipped 180° about x: fan plates on the bed (z = 0), joint flange on top, its 45° frustum faces down",
                    ["B"] = "upright: bottom joint face on the bed, integral centring pins up",
                    ["C"] = "flipped 180° about x: joint flange on the bed, DN100 spigots up"
                },
                ["RuntimeS"] = sw.Elapsed.TotalSeconds
            };
            File.WriteAllText(Path.Combine(dir, "v3_phase1_report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            log($"report {sw.Elapsed.TotalSeconds:F1} s");
        }

        public static void RunHullPreview(string repoRoot, Action<string> log)
        {
            string dir = Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "hull_preview");
            Directory.CreateDirectory(dir);
            HullStyleConfig cfg = HullStyleConfig.Load(HullStyleConfig.ProjectPath(repoRoot));
            IHullStyle hull = HullStyleRegistry.Create(cfg);
            XCrossAssemblySdfs a = XCrossAssemblyBuilder.Build(XCrossParams.Default, SealNoseV3Phase1Tests.PlatesY(), hull);
            var ro = new RenderOptions { Width = 1600, Height = 1000, SdfResolutionScale = 0.35f, SdfMaxSteps = 150 };
            SealNoseStlRenderer.RenderSdf(a.FullSolid, a.BoundsMin, a.BoundsMax, Path.Combine(dir, $"hull_{hull.Name}_iso.png"), SealNoseStlRenderer.SolidColor, ro);
            RenderSectionY0(a, Path.Combine(dir, $"hull_{hull.Name}_section_y0.png"), 0.4f);
            File.WriteAllText(Path.Combine(dir, "hull_style_used.json"), cfg.ToJson());
            log($"hull preview '{hull.Name}' written to {dir}");
        }

        /// <summary>y = 0 section: warm orange, cold cyan, solid dark grey, joint planes dashed, framed.</summary>
        public static void RenderSectionY0(XCrossAssemblySdfs a, string png, float mmPerPx)
        {
            Vector3 bmin = a.BoundsMin - new Vector3(6f), bmax = a.BoundsMax + new Vector3(6f);
            int w = (int)((bmax.X - bmin.X) / mmPerPx), h = (int)((bmax.Z - bmin.Z) / mmPerPx);
            var px = new Vector3[w * h];
            float hc = a.Params.HalfCoreMm;
            Parallel.For(0, h, j =>
            {
                float z = bmax.Z - (j + 0.5f) * mmPerPx;
                for (int i = 0; i < w; i++)
                {
                    var q = new Vector3(bmin.X + (i + 0.5f) * mmPerPx, 0f, z);
                    XCrossSample s = a.Field.EvaluateAll(q);
                    Vector3 c = s.Hot < 0f ? Hot : s.Cold < 0f ? Cold : a.FullSolid(q) < 0f ? Solid : Back;
                    if (c == Back && MathF.Abs(MathF.Abs(z) - hc) < 0.6f * mmPerPx + 0.2f && ((int)(q.X / 4f) & 1) == 0) c = Line;
                    px[j * w + i] = c;
                }
            });
            Frame(px, w, h);
            SealNoseStlRenderer.WritePng(png, px, w, h);
        }

        /// <summary>Two panels: y = 0 longitudinal section of <paramref name="longi"/> | z = 0 cross-section of <paramref name="cross"/>.</summary>
        public static void RenderSectionPanels(XCrossAssemblySdfs longi, XCrossAssemblySdfs cross, string png, float mmPerPx)
        {
            Vector3 bmin = longi.BoundsMin - new Vector3(6f), bmax = longi.BoundsMax + new Vector3(6f);
            int w1 = (int)((bmax.X - bmin.X) / mmPerPx), h = (int)((bmax.Z - bmin.Z) / mmPerPx);
            int w2 = (int)((bmax.X - bmin.X) / mmPerPx), h2 = (int)((bmax.Y - bmin.Y) / mmPerPx);
            int gap = 40, w = w1 + gap + w2;
            var px = new Vector3[w * h];
            Array.Fill(px, Back);
            float hc = longi.Params.HalfCoreMm;
            int y0 = (h - h2) / 2;
            Parallel.For(0, h, j =>
            {
                float z = bmax.Z - (j + 0.5f) * mmPerPx;
                for (int i = 0; i < w1; i++)
                {
                    var q = new Vector3(bmin.X + (i + 0.5f) * mmPerPx, 0f, z);
                    XCrossSample s = longi.Field.EvaluateAll(q);
                    Vector3 c = s.Hot < 0f ? Hot : s.Cold < 0f ? Cold : longi.FullSolid(q) < 0f ? Solid : Back;
                    if (c == Back && MathF.Abs(MathF.Abs(z) - hc) < 0.6f * mmPerPx + 0.2f && ((int)(q.X / 4f) & 1) == 0) c = Line;
                    px[j * w + i] = c;
                }
                int jj = j - y0;
                if (jj < 0 || jj >= h2) return;
                float y = bmax.Y - (jj + 0.5f) * mmPerPx;
                for (int i = 0; i < w2; i++)
                {
                    var q = new Vector3(bmin.X + (i + 0.5f) * mmPerPx, y, 0f);
                    XCrossSample s = cross.Field.EvaluateAll(q);
                    px[j * w + w1 + gap + i] = s.Hot < 0f ? Hot : s.Cold < 0f ? Cold : cross.FullSolid(q) < 0f ? Solid : Back;
                }
            });
            Frame(px, w, h);
            SealNoseStlRenderer.WritePng(png, px, w, h);
        }

        /// <summary>Print-oriented y = 0 sections of A, B, C side by side (bed line at the bottom).</summary>
        public static void RenderPartsAbc(XCrossAssemblySdfs a, string png, float mmPerPx)
        {
            XCrossParams p = a.Params;
            float hx = a.BoundsMax.X + 4f, gap = 20f;
            float hz = MathF.Max(p.CoreHeightMm + 10f, MathF.Max(p.HeadHeightMm, p.FootHeightMm)) + 10f;
            float totalW = 3f * 2f * hx + 2f * gap;
            int w = (int)(totalW / mmPerPx), h = (int)(hz / mmPerPx);
            var px = new Vector3[w * h];
            Func<Vector3, float>[] parts = { a.PartA_Print, a.PartB_Print, a.PartC_Print };
            Parallel.For(0, h, j =>
            {
                float z = hz - 5f - (j + 0.5f) * mmPerPx;
                for (int i = 0; i < w; i++)
                {
                    float xg = (i + 0.5f) * mmPerPx;
                    int part = Math.Min(2, (int)(xg / (2f * hx + gap)));
                    float xl = xg - part * (2f * hx + gap) - hx;
                    Vector3 c = Back;
                    if (MathF.Abs(xl) <= hx)
                    {
                        var q = new Vector3(xl, 0f, z);
                        if (parts[part](q) < 0f) c = part == 0 ? new Vector3(0.75f, 0.35f, 0.15f) : part == 1 ? Solid : new Vector3(0.15f, 0.45f, 0.70f);
                        else if (MathF.Abs(z) < 0.8f) c = Line; // bed
                    }
                    px[j * w + i] = c;
                }
            });
            Frame(px, w, h);
            SealNoseStlRenderer.WritePng(png, px, w, h);
        }

        private static void Frame(Vector3[] px, int w, int h)
        {
            for (int t = 0; t < 4; t++)
            {
                for (int i = 0; i < w; i++) { px[t * w + i] = Solid; px[(h - 1 - t) * w + i] = Solid; }
                for (int j = 0; j < h; j++) { px[j * w + t] = Solid; px[j * w + w - 1 - t] = Solid; }
            }
        }
    }
}
