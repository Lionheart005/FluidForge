using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests.SealNose
{
    public sealed class SealNoseExplorationTests
    {
        private static readonly Vector3[] Probes = BuildProbes();
        private readonly ITestOutputHelper _out;

        public SealNoseExplorationTests(ITestOutputHelper output) => _out = output;

        public static IEnumerable<object[]> V2Families()
        {
            foreach (string f in SealNoseFamilyGenerators.AllFamilies) yield return new object[] { f };
        }

        private static Vector3[] BuildProbes()
        {
            var list = new List<Vector3>();
            var rng = new SealNoseRandom(42, 7);
            while (list.Count < 64)
            {
                var p = new Vector3(55f * rng.NextSigned(), 55f * rng.NextSigned(), 100f * rng.NextSigned());
                if (p.X * p.X + p.Y * p.Y < 53f * 53f) list.Add(p);
            }
            return list.ToArray();
        }

        private static (TwoFluidFieldSpec Spec, SealNoseManifoldField Field) FullSpec(string family)
        {
            Dictionary<string, double> prm = SealNoseFamilyGenerators.DefaultParameters(family);
            TwoFluidFieldSpec spec = PortManifold.BuildFullSpec(SealNoseFamilyGenerators.CreateField(family, prm, 0),
                SealNoseFamilyGenerators.WallMm(family, prm));
            return (spec, Assert.IsType<SealNoseManifoldField>(spec.Field));
        }

        private static (TwoFluidFieldSpec Spec, SealNoseManifoldField Field) SliceSpec(string family, float halfLen = 20f)
        {
            Dictionary<string, double> prm = SealNoseFamilyGenerators.DefaultParameters(family);
            TwoFluidFieldSpec spec = PortManifold.BuildSliceSpec(SealNoseFamilyGenerators.CreateField(family, prm, 0),
                SealNoseFamilyGenerators.WallMm(family, prm), halfLen);
            return (spec, Assert.IsType<SealNoseManifoldField>(spec.Field));
        }

        // =============================================================================================================
        // Families
        // =============================================================================================================

        [Fact]
        public void All_Six_V2_Families_Describe_Themselves_And_Are_Deterministic()
        {
            Assert.Equal(6, SealNoseFamilyGenerators.AllFamilies.Count);
            foreach (string family in SealNoseFamilyGenerators.AllFamilies)
            {
                IReadOnlyList<TwoFluidParameterSpec> specs = SealNoseFamilyGenerators.DescribeParameters(family);
                Assert.InRange(specs.Count, 3, 11);
                TwoFluidParameterSpec wall = Assert.Single(specs, s => s.Name == SealNoseFamilyGenerators.WallParameter);
                Assert.True(wall.Min >= 1.1 - 1e-9 && wall.Max <= 1.4 + 1e-9 && Math.Abs(wall.Default - 1.2) < 1e-9, $"{family}: WallMm range");
                foreach (TwoFluidParameterSpec s in specs) Assert.True(s.Min <= s.Default && s.Default <= s.Max, $"{family}.{s.Name}");

                Dictionary<string, double> sample = SealNoseFamilyGenerators.SampleRandomParameters(family, 5);
                Assert.Equal(sample, SealNoseFamilyGenerators.SampleRandomParameters(family, 5));
                foreach (TwoFluidParameterSpec s in specs) Assert.InRange(sample[s.Name], s.Min, s.Max);

                ITwoFluidField a = SealNoseFamilyGenerators.CreateField(family, sample, 11);
                ITwoFluidField b = SealNoseFamilyGenerators.CreateField(family, sample, 11);
                int pos = 0, neg = 0;
                foreach (Vector3 p in Probes)
                {
                    float va = a.Evaluate(p);
                    Assert.True(float.IsFinite(va), $"{family}: non-finite field at {p}");
                    Assert.Equal(va, b.Evaluate(p));
                    if (va > 0f) pos++; else if (va < 0f) neg++;
                }
                Assert.True(pos > 0 && neg > 0, $"{family}: both fluids must be present (pos {pos}, neg {neg}).");

                TwoFluidFieldSpec spec = PortManifold.BuildFullSpec(a, SealNoseFamilyGenerators.WallMm(family, sample));
                spec.Validate();
                Assert.True(spec.IsFieldNormalized, $"{family}: manifold field must be marked normalised (K1)");
                Assert.Equal(4, spec.Ports.Count);
            }
        }

        [Fact]
        public void Crossover_Blends_Two_Families()
        {
            ITwoFluidField x = SealNoseFamilyGenerators.CreateCrossoverField(
                SealNoseFamilyGenerators.BranchingGills, null, 1, SealNoseFamilyGenerators.MacroTpmsHybrid, null, 2, 0.5f);
            foreach (Vector3 p in Probes) Assert.True(float.IsFinite(x.Evaluate(p)));
            Assert.True(TwoFluidFieldNormalization.IsNormalized(x));
            for (int mode = 0; mode <= 3; mode++)
            {
                var prm = new Dictionary<string, double> { ["MorphMode"] = mode };
                ITwoFluidField m = SealNoseFamilyGenerators.CreateField(SealNoseFamilyGenerators.HybridMorph, prm, 3);
                Assert.True(TwoFluidFieldNormalization.IsNormalized(m), $"hybrid_morph mode {mode}: blend must stay the outermost (normalised) operator");
                foreach (Vector3 p in Probes) Assert.True(float.IsFinite(m.Evaluate(p)));
            }
        }

        // =============================================================================================================
        // Manifold geometry
        // =============================================================================================================

        [Fact]
        public void V2_Manifold_Has_Core_Bells_Plena_And_Flat_Port_Faces()
        {
            Func<Vector3, float> d = PortManifold.FullDomainSdf;
            Assert.True(d(Vector3.Zero) < 0f);
            Assert.True(d(new Vector3(54f, 0f, 0f)) < 0f);
            Assert.True(d(new Vector3(56f, 0f, 0f)) > 0f, "core skin ends at r = 55 outside the plena");
            // bells: Ø40 flat at z = ±155
            foreach (float z in new[] { -154.5f, 154.5f })
            {
                Assert.True(d(new Vector3(0f, 0f, z)) < 0f);
                Assert.True(d(new Vector3(19.5f, 0f, z)) < 0f);
                Assert.True(d(new Vector3(23f, 0f, z)) > 0f);
            }
            Assert.True(d(new Vector3(0f, 0f, 155.5f)) > 0f && d(new Vector3(0f, 0f, -155.5f)) > 0f);
            Assert.InRange(PortManifold.BodyRadius(127.5f, out _), 36f, 39f); // S-curve midpoint (55 + 20) / 2
            // plena (outer skin r = 71) and side stubs flat at x = ±100
            Assert.True(d(new Vector3(0f, 70.5f, 73f)) < 0f && d(new Vector3(0f, 71.5f, 73f)) > 0f);
            Assert.True(d(new Vector3(0f, 70.5f, -73f)) < 0f);
            Assert.True(d(new Vector3(99.5f, 0f, 73f)) < 0f && d(new Vector3(100.5f, 0f, 73f)) > 0f);
            Assert.True(d(new Vector3(-99.5f, 0f, -73f)) < 0f && d(new Vector3(-100.5f, 0f, -73f)) > 0f);
            Assert.True(d(new Vector3(-99.5f, 0f, 73f)) > 0f, "top stub only towards +x");
            Assert.True(d(new Vector3(99.5f, 0f, -73f)) > 0f, "bottom stub only towards −x");
            Assert.True(d(new Vector3(0f, 60f, 30f)) > 0f, "no plenum around the visible core");

            Assert.Equal(588f, PortManifold.ColdPlenumHalfRingAreaMm2, 3);
            Assert.Equal(new Vector3(-100f, -71f, -155f), PortManifold.FullBoundsMin);
            Assert.Equal(new Vector3(100f, 71f, 155f), PortManifold.FullBoundsMax);
            Assert.True(PortManifold.SliceDomainSdf(new Vector3(0f, 0f, 19f)) < 0f);
            Assert.True(PortManifold.SliceDomainSdf(new Vector3(0f, 0f, 21f)) > 0f);
            PortManifold.BuildSliceSpec(new DelegateTwoFluidField(p => -p.X), 1.2f).Validate();
            PortManifold.BuildFullSpec(new DelegateTwoFluidField(p => -p.X), 1.2f).Validate();

            // header biases never overlap
            for (float z = 0f; z <= 155f; z += 0.25f)
            {
                var p = new Vector3(50f, 0f, z);
                Assert.False(PortManifold.ColdHeaderBias(p) != 0f && PortManifold.HotHeaderBias(p) != 0f, $"biases overlap at z = {z}");
            }
        }

        [Fact]
        public void Stub_Hydraulics_Match_The_Hand_Calculation()
        {
            StubHydraulics s = PortManifold.StubHydraulicStats();
            Assert.InRange(s.VelocityMs, 3.30f, 3.33f);
            Assert.InRange(s.Reynolds, 9400f, 9800f);
            Assert.InRange(s.DynamicHeadPa, 6.9f, 7.05f);
            Assert.True(s.EstimatedMinorLossPa > 0f && s.EstimatedMinorLossPa < 2f * s.DynamicHeadPa);
        }

        // =============================================================================================================
        // Hard CI gate 1: full part — leak + box-face exclusivity
        // =============================================================================================================

        private sealed class GridStats
        {
            public int Leak, Hot, Cold;
            public float MinColdSdfAtHot = float.PositiveInfinity, MinEdtMm = float.PositiveInfinity;
            public float HotMaxAbsX, HotMaxAbsY, ColdMaxAbsZ, ColdMaxAbsY, HotMaxZ = float.NegativeInfinity, HotMinZ = float.PositiveInfinity;
            public float ColdMaxX = float.NegativeInfinity, ColdMinX = float.PositiveInfinity;
            public Vector3 WorstAt;
        }

        /// <summary>Samples hot / cold on a cell-centred grid, accumulates separation + extents, then the exact 3D EDT hot→cold.</summary>
        private static void SampleGrid(SealNoseManifoldField f, Vector3 min, Vector3 max, float dx, GridStats s)
        {
            int nx = Math.Max(1, (int)MathF.Round((max.X - min.X) / dx)), ny = Math.Max(1, (int)MathF.Round((max.Y - min.Y) / dx)),
                nz = Math.Max(1, (int)MathF.Round((max.Z - min.Z) / dx));
            int n = nx * ny * nz;
            var label = new sbyte[n];
            var minSep = new float[nz];
            var lockObj = new object();
            Parallel.For(0, nz, k =>
            {
                float localSep = float.PositiveInfinity;
                int leak = 0, hot = 0, cold = 0;
                float hx = 0, hy = 0, cz = 0, cy = 0, hzMax = float.NegativeInfinity, hzMin = float.PositiveInfinity, cxMax = float.NegativeInfinity, cxMin = float.PositiveInfinity;
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        var p = min + dx * new Vector3(i + 0.5f, j + 0.5f, k + 0.5f);
                        (float h, float c) = f.EvaluateFluids(p);
                        int idx = (k * ny + j) * nx + i;
                        if (h < 0f && c < 0f) { leak++; continue; }
                        if (h < 0f)
                        {
                            label[idx] = 1; hot++;
                            localSep = MathF.Min(localSep, c);
                            hx = MathF.Max(hx, MathF.Abs(p.X)); hy = MathF.Max(hy, MathF.Abs(p.Y));
                            hzMax = MathF.Max(hzMax, p.Z); hzMin = MathF.Min(hzMin, p.Z);
                        }
                        else if (c < 0f)
                        {
                            label[idx] = -1; cold++;
                            cz = MathF.Max(cz, MathF.Abs(p.Z)); cy = MathF.Max(cy, MathF.Abs(p.Y));
                            cxMax = MathF.Max(cxMax, p.X); cxMin = MathF.Min(cxMin, p.X);
                        }
                    }
                lock (lockObj)
                {
                    s.Leak += leak; s.Hot += hot; s.Cold += cold;
                    s.MinColdSdfAtHot = MathF.Min(s.MinColdSdfAtHot, localSep);
                    s.HotMaxAbsX = MathF.Max(s.HotMaxAbsX, hx); s.HotMaxAbsY = MathF.Max(s.HotMaxAbsY, hy);
                    s.ColdMaxAbsZ = MathF.Max(s.ColdMaxAbsZ, cz); s.ColdMaxAbsY = MathF.Max(s.ColdMaxAbsY, cy);
                    s.HotMaxZ = MathF.Max(s.HotMaxZ, hzMax); s.HotMinZ = MathF.Min(s.HotMinZ, hzMin);
                    s.ColdMaxX = MathF.Max(s.ColdMaxX, cxMax); s.ColdMinX = MathF.Min(s.ColdMinX, cxMin);
                }
            });
            var notCold = new bool[n];
            for (int idx = 0; idx < n; idx++) notCold[idx] = label[idx] != -1;
            double[] d2 = TwoFluidScreeningSolver.ExactEdtSquared(notCold, nx, ny, nz);
            double best = double.PositiveInfinity;
            int bestIdx = -1;
            for (int idx = 0; idx < n; idx++)
                if (label[idx] == 1 && d2[idx] < best) { best = d2[idx]; bestIdx = idx; }
            if (best < 1e19 && (float)(Math.Sqrt(best) * dx) < s.MinEdtMm)
            {
                s.MinEdtMm = (float)(Math.Sqrt(best) * dx);
                s.WorstAt = min + dx * new Vector3(bestIdx % nx + 0.5f, bestIdx / nx % ny + 0.5f, bestIdx / (nx * ny) + 0.5f);
            }
        }

        [Theory]
        [MemberData(nameof(V2Families))]
        public void All_V2_Families_Pass_Hard_FullPart_Leak_And_BoxFace_Gates(string family)
        {
            (_, SealNoseManifoldField f) = FullSpec(family);
            Vector3 bmin = PortManifold.FullBoundsMin, bmax = PortManifold.FullBoundsMax;

            // (a) whole part at dx = 2.0 mm
            var coarse = new GridStats();
            SampleGrid(f, bmin, bmax, 2.0f, coarse);
            // (b) critical plenum / bell transitions |z| ∈ [48, 104] at dx = 1.5 mm (both ends)
            var crit = new GridStats();
            SampleGrid(f, new Vector3(bmin.X, bmin.Y, 48f), new Vector3(bmax.X, bmax.Y, 104f), 1.5f, crit);
            SampleGrid(f, new Vector3(bmin.X, bmin.Y, -104f), new Vector3(bmax.X, bmax.Y, -48f), 1.5f, crit);
            // (c) fine 0.5 mm slabs through both stub junctions, the transition ring and the bell entry
            var fine = new GridStats();
            SampleGrid(f, new Vector3(0f, -4f, 46f), new Vector3(75f, 4f, 104f), 0.5f, fine);
            SampleGrid(f, new Vector3(-75f, -4f, -104f), new Vector3(0f, 4f, -46f), 0.5f, fine);

            _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{family}: leak {coarse.Leak}/{crit.Leak}/{fine.Leak} | minColdSdf@hot {MathF.Min(coarse.MinColdSdfAtHot, MathF.Min(crit.MinColdSdfAtHot, fine.MinColdSdfAtHot)):F3} mm | "
                + $"EDT minDist(hot,cold) 2.0: {coarse.MinEdtMm:F2} / 1.5: {crit.MinEdtMm:F2} / 0.5: {fine.MinEdtMm:F2} mm (at {fine.WorstAt}) | "
                + $"hot |x|max {coarse.HotMaxAbsX:F1} |y|max {coarse.HotMaxAbsY:F1} z [{coarse.HotMinZ:F1}, {coarse.HotMaxZ:F1}] | "
                + $"cold |z|max {coarse.ColdMaxAbsZ:F1} |y|max {coarse.ColdMaxAbsY:F1} x [{coarse.ColdMinX:F1}, {coarse.ColdMaxX:F1}]"));

            if (fine.MinEdtMm < 1.0f)
                for (int k = -1; k <= 1; k++)
                    for (int j = -1; j <= 1; j++)
                        for (int i = -1; i <= 1; i++)
                        {
                            Vector3 q = fine.WorstAt + 0.5f * new Vector3(i, j, k);
                            (float hh, float cc) = f.EvaluateFluids(q);
                            _out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"DBG {q}: r {MathF.Sqrt(q.X * q.X + q.Y * q.Y):F2} D {f.Distance(q):F3} hot {hh:F3} cold {cc:F3}"));
                        }
            foreach ((string name, GridStats s) in new[] { ("coarse", coarse), ("critical", crit), ("fine", fine) })
            {
                Assert.True(s.Leak == 0, $"{family}/{name}: {s.Leak} leak voxels (hot ∩ cold)");
                Assert.True(s.MinColdSdfAtHot >= 1.0f, $"{family}/{name}: hot/cold SDF separation {s.MinColdSdfAtHot:F3} mm < 1.0 mm");
                Assert.True(s.MinEdtMm >= 1.0f - 1e-3f, $"{family}/{name}: EDT minDist(hot, cold) {s.MinEdtMm:F3} mm < 1.0 mm");
                Assert.True(s.HotMaxAbsX < 98f && s.HotMaxAbsY < 70f, $"{family}/{name}: hot reaches |x| {s.HotMaxAbsX} / |y| {s.HotMaxAbsY}");
                Assert.True(s.ColdMaxAbsZ < 100f && s.ColdMaxAbsY < 70f, $"{family}/{name}: cold reaches |z| {s.ColdMaxAbsZ} / |y| {s.ColdMaxAbsY}");
            }
            Assert.True(coarse.Hot > 0 && coarse.Cold > 0);
            // box-face exclusivity: hot touches z = ±155 (zmin / zmax), cold touches x = ±100 (xmin / xmax)
            Assert.True(coarse.HotMinZ <= -154f && coarse.HotMaxZ >= 154f, $"{family}: hot z range [{coarse.HotMinZ}, {coarse.HotMaxZ}]");
            Assert.True(coarse.ColdMinX <= -99f && coarse.ColdMaxX >= 99f, $"{family}: cold x range [{coarse.ColdMinX}, {coarse.ColdMaxX}]");
            Assert.True(f.Hot(new Vector3(0f, 0f, -154.95f)) < 0f && f.Hot(new Vector3(0f, 0f, 154.95f)) < 0f, $"{family}: hot stubs must be open");
            Assert.True(f.Cold(new Vector3(99.95f, 0f, 73f)) < 0f && f.Cold(new Vector3(-99.95f, 0f, -73f)) < 0f, $"{family}: cold stubs must be open");
            Assert.True(f.Cold(new Vector3(0f, 0f, -154.95f)) > 0f && f.Hot(new Vector3(99.95f, 0f, 73f)) > 0f, $"{family}: ports must be exclusive");
        }

        // =============================================================================================================
        // Hard CI gate 2: 40 mm slice — solid fraction, balance, O6 screening
        // =============================================================================================================

        [Theory]
        [MemberData(nameof(V2Families))]
        public void All_V2_Families_Meet_SolidFraction_Balance_And_Screening_Gates(string family)
        {
            (TwoFluidFieldSpec spec, SealNoseManifoldField f) = SliceSpec(family);
            const float dx = 1.2f, half = 20f, rr = PortManifold.CoreRadiusMm;
            int n = (int)MathF.Round(2f * rr / dx), nz = (int)MathF.Round(2f * half / dx);
            long inside = 0, hot = 0, cold = 0;
            var gate = new object();
            Parallel.For(0, nz, k =>
            {
                long li = 0, lh = 0, lc = 0;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        var p = new Vector3(-rr + (i + 0.5f) * dx, -rr + (j + 0.5f) * dx, -half + (k + 0.5f) * dx);
                        if (PortManifold.SliceDomainSdf(p, half) > 0f) continue;
                        li++;
                        (float h, float c) = f.EvaluateFluids(p);
                        if (h < 0f) lh++; else if (c < 0f) lc++;
                    }
                lock (gate) { inside += li; hot += lh; cold += lc; }
            });
            float solid = 1f - (float)(hot + cold) / inside;
            float balance = (float)hot / (hot + cold);

            TwoFluidScreeningResult r = TwoFluidScreeningSolver.Run(spec, SealNoseExplorer.ScreeningOptions(dx));
            _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{family}: SolidFraction {solid:F3} | Hot/(Hot+Cold) {balance:F3} | O6 dx {r.CellSizeMm:F2}: hotConn {r.HotConnected} coldConn {r.ColdConnected} "
                + $"conv {r.ThermalConverged} dP {r.MaxPressureDropPa:F2} Pa rec {r.HeatRecoveryCold:F3} EB {r.EnergyBalanceErrorPct:F2} %"));

            Assert.InRange(solid, 0.24f, 0.48f);
            Assert.InRange(balance, 0.38f, 0.62f);
            Assert.True(r.HotConnected && r.ColdConnected, $"{family}: both fluids must be connected");
            Assert.True(r.ThermalConverged, $"{family}: O6 thermal solution not converged / unphysical");
            Assert.True(r.MaxPressureDropPa < 60f, $"{family}: dP {r.MaxPressureDropPa} Pa");
            Assert.True(r.HeatRecoveryCold > 0.05f, $"{family}: recovery {r.HeatRecoveryCold}");
        }

        // =============================================================================================================
        // Hard CI gate 3: branching_gills — constant gap over all radii (Auflage 2)
        // =============================================================================================================

        [Fact]
        public void BranchingGills_Has_Consistent_Gap_Across_Radii()
        {
            (_, SealNoseManifoldField f) = SliceSpec(SealNoseFamilyGenerators.BranchingGills);
            float Band(float r0, float r1)
            {
                double fluidArc = 0; long channels = 0;
                for (float r = r0; r <= r1 + 1e-3f; r += 1f)
                {
                    int m = (int)MathF.Ceiling(2f * MathF.PI * r / 0.05f);
                    float dTh = 2f * MathF.PI / m;
                    var fluid = new bool[m];
                    for (int i = 0; i < m; i++)
                    {
                        float th = i * dTh;
                        (float h, float c) = f.EvaluateFluids(new Vector3(r * MathF.Cos(th), r * MathF.Sin(th), 0f));
                        fluid[i] = h < 0f || c < 0f;
                    }
                    for (int i = 0; i < m; i++)
                    {
                        if (!fluid[i]) continue;
                        fluidArc += r * dTh;
                        if (!fluid[(i + m - 1) % m]) channels++;
                    }
                }
                return channels > 0 ? (float)(fluidArc / channels) : float.PositiveInfinity;
            }
            float inner = Band(13f, 25f), mid = Band(25f, 38f), outer = Band(38f, 51f);
            _out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"branching_gills mean gap: inner {inner:F2} | mid {mid:F2} | outer {outer:F2} mm"));
            Assert.InRange(inner, 2.0f, 5.2f);
            Assert.InRange(mid, 2.0f, 5.2f);
            Assert.InRange(outer, 2.0f, 5.2f);
        }

        // =============================================================================================================
        // Shell, renderer, K1
        // =============================================================================================================

        [Fact]
        public void Helical_Diagrid_Adds_Material_Over_The_Smooth_Shell_And_Fades_Before_The_Plena()
        {
            Func<Vector3, float> smooth = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.Smooth, withFlange: false);
            Func<Vector3, float> ribbed = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.HelicalDiagrid, withFlange: false);
            var onRib = new Vector3(PortManifold.CoreRadiusMm + 2f, 0f, 0f); // helix crossing at θ = 0, z = 0
            Assert.True(smooth(onRib) > 0f);
            Assert.True(ribbed(onRib) < 0f);

            int vs = 0, vr = 0;
            for (float z = -10f; z <= 10f; z += 2f)
            for (float y = -64f; y <= 64f; y += 2f)
            for (float x = -64f; x <= 64f; x += 2f)
            {
                var p = new Vector3(x, y, z);
                if (smooth(p) < 0f) vs++;
                if (ribbed(p) < 0f) vr++;
            }
            Assert.True(vr > vs, $"ribbed {vr} vs smooth {vs}");

            // no rib beyond |z| = 50 (plena) and none around the side stubs
            foreach (string mode in new[] { SealNoseShellRibs.HelicalDiagrid, SealNoseShellRibs.LoadPathTapered, SealNoseShellRibs.OrganicVein })
            {
                IReinforcementSource src = SealNoseShellRibs.CreateRibSource(mode, 5f, 4f, 8)!;
                for (float z = -155f; z <= 155f; z += 1f)
                    for (float th = 0f; th < 2f * MathF.PI; th += 0.05f)
                    {
                        var p = new Vector3(55f * MathF.Cos(th), 55f * MathF.Sin(th), z);
                        if (MathF.Abs(z) >= SealNoseShellRibs.RibFadeEndAbsZMm) Assert.Equal(0f, src.EvaluateHeightMm(p));
                    }
                Assert.Equal(0f, src.EvaluateHeightMm(new Vector3(80f, 0f, 73f)));
                Assert.Equal(0f, src.EvaluateHeightMm(new Vector3(-80f, 0f, -73f)));
            }
            Assert.Equal(0f, SealNoseShellRibs.NozzleFade(new Vector3(70f, 0f, 60f)));

            Func<Vector3, float> flanged = SealNoseShellRibs.OuterBodySdf(SealNoseShellRibs.Smooth, withFlange: true);
            Assert.True(flanged(new Vector3(72f, 0f, -103f)) < 0f);
            Assert.True(flanged(new Vector3(72f, 0f, -96f)) > 0f, "flange stays below the lower plenum");
            Vector3 bmin = SealNoseShellRibs.BoundsMin, bmax = SealNoseShellRibs.BoundsMax;
            Assert.Equal(new Vector3(-103f, -78f, -158f), bmin);
            Assert.Equal(new Vector3(103f, 78f, 158f), bmax);
            foreach (string mode in SealNoseShellRibs.AllModes) SealNoseShellRibs.BuildFemShellSpec(mode).Validate();
        }

        [Fact]
        public void Renderer_Writes_A_Valid_Png_Of_A_Sphere()
        {
            string dir = Path.Combine(Path.GetTempPath(), "sealnose_render_" + Guid.NewGuid().ToString("N"));
            try
            {
                string png = Path.Combine(dir, "sphere.png");
                SealNoseStlRenderer.RenderSdf(p => p.Length() - 10f, new Vector3(-12f), new Vector3(12f), png,
                    SealNoseStlRenderer.HotColor, new RenderOptions { Width = 320, Height = 200, SdfResolutionScale = 1f });
                byte[] bytes = File.ReadAllBytes(png);
                Assert.True(bytes.Length > 1024, $"PNG only {bytes.Length} bytes");
                Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes[..4]);

                // mesh path: octahedron
                Vector3 px = Vector3.UnitX * 10, nx = -px, py = Vector3.UnitY * 10, ny = -py, pz = Vector3.UnitZ * 10, nz = -pz;
                var tris = new List<StlTriangle>
                {
                    new(px, py, pz), new(py, nx, pz), new(nx, ny, pz), new(ny, px, pz),
                    new(py, px, nz), new(nx, py, nz), new(ny, nx, nz), new(px, ny, nz)
                };
                string png2 = Path.Combine(dir, "octa.png");
                SealNoseStlRenderer.RenderMeshes(new[] { new RenderMesh(tris, SealNoseStlRenderer.ColdColor) }, png2,
                    new RenderOptions { Width = 320, Height = 200, Supersample = 1 });
                Assert.True(new FileInfo(png2).Length > 1024);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        /// <summary>K1/B1: SealNoseSdfs.From must not divide an ApplyNormalized field by |∇ψ| a second time (sampled inside |z|<=4, r<=20 where port bias is 0).</summary>
        [Fact]
        public void Sdfs_From_ApplyNormalized_Field_Matches_Raw_Solid_Fraction()
        {
            const float r = 40f, zHalf = 15f, wall = 0.91f;
            ITwoFluidField raw = TwoFluidOperators.Stretch(new TpmsField(1f, 1f, 0f, 6.6f), new Vector3(1f, 1f, 2.87f));
            Func<Vector3, float> cyl = p => MathF.Max(MathF.Sqrt(p.X * p.X + p.Y * p.Y) - r, MathF.Abs(p.Z) - zHalf);
            var top = PortRegionSpec.HalfSpace(new Vector3(0, 0, zHalf - 2f), Vector3.UnitZ);
            var bottom = PortRegionSpec.HalfSpace(new Vector3(0, 0, -zHalf + 2f), -Vector3.UnitZ);
            var ports = new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, Vector3.UnitZ, top),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, -Vector3.UnitZ, bottom),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, -Vector3.UnitZ, bottom),
                new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, Vector3.UnitZ, top)
            };
            ITwoFluidField biased = TwoFluidPortBias.ApplyNormalized(raw, ports, cyl, new TwoFluidPortBiasOptions(RangeMm: 8f, Strength: 4f));

            float SolidFraction(ITwoFluidField f)
            {
                var spec = new TwoFluidFieldSpec(cyl, new Vector3(-r - 1f, -r - 1f, -zHalf - 1f), new Vector3(r + 1f, r + 1f, zHalf + 1f), f, _ => wall, ports);
                SealNoseSdfs s = SealNoseSdfs.From(spec, SealNoseShellRibs.Smooth);
                long inside = 0, solid = 0;
                for (float z = -4f; z <= 4f; z += 0.5f)
                    for (float y = -20f; y <= 20f; y += 0.5f)
                        for (float x = -20f; x <= 20f; x += 0.5f)
                        {
                            var p = new Vector3(x, y, z);
                            inside++;
                            if (s.Hot(p) >= 0f && s.Cold(p) >= 0f) solid++;
                        }
                return (float)solid / inside;
            }

            float fRaw = SolidFraction(raw), fBiased = SolidFraction(biased);
            Assert.InRange(fBiased, fRaw - 0.02f, fRaw + 0.02f);
        }

        [Fact]
        public void Sdfs_From_Uses_The_Manifold_Single_Source_Of_Truth()
        {
            (TwoFluidFieldSpec spec, SealNoseManifoldField f) = FullSpec(SealNoseFamilyGenerators.PlatesBaseline);
            SealNoseSdfs s = SealNoseSdfs.From(spec, SealNoseShellRibs.Smooth);
            foreach (Vector3 p in Probes)
            {
                Assert.Equal(f.Hot(p), s.Hot(p));
                Assert.Equal(f.Cold(p), s.Cold(p));
                Assert.Equal(MathF.Max(spec.DomainSdf(p), -MathF.Min(f.Hot(p), f.Cold(p))), s.CoreSolid(p));
            }
        }

        // =============================================================================================================
        // Phase 2B
        // =============================================================================================================

        [Fact]
        public void CfdRunner_BuildOptions_Uses_Stabilized_K2_And_ThreeRegion_BackgroundSolid()
        {
            SealNoseCfdSettings s = SealNoseCfdSettings.FullPartPreset();
            Assert.Equal(1.4f, s.BaseCellSizeMm);
            Assert.Equal((1, 1), (s.SurfaceLevelMin, s.SurfaceLevelMax));
            Assert.Equal((8, 1200), (s.MpiCores, s.MaxIterations));
            FluidForge.Solvers.OpenFoam.OpenFoamOptions o = SealNoseCfdRunner.BuildOptions(s, "hot.stl", "cold.stl", "solid.stl", 0.005f, 1e-3f);
            var cht = o.Cht!;
            Assert.True(cht.Enabled);
            Assert.True(cht.UseCellLimitedGrad);
            Assert.Equal(0.333f, cht.LaplacianLimiter);
            Assert.Equal(2, cht.NonOrthogonalCorrectors);
            Assert.False(cht.UseFirstOrderConvection);
            Assert.True(cht.UseGamgPressureSolver);
            Assert.True(cht.PruneDisconnectedFluidPockets);
            Assert.Equal((0.2f, 0.5f, 0.7f), (cht.RelaxationP, cht.RelaxationU, cht.RelaxationH));
            Assert.Equal(60, cht.SnappyMaxNonOrtho);
            Assert.Equal(3f, cht.SnappyMaxInternalSkewness);
            Assert.Equal(5, cht.SnappyNSmoothPatch);
            Assert.False(s.AmbientRegion);
            Assert.False(SealNoseCfdSettings.SlicePreset().AmbientRegion);
            Assert.Equal(3, cht.Regions.Count);
            Assert.DoesNotContain(cht.Regions, r => r.Name == "ambient");
            // only the two disjoint fluid STLs are snapped (no coincident solid.stl)
            Assert.Equal(new[] { "cold.stl", "hot.stl" }, cht.Regions.Where(r => !string.IsNullOrEmpty(r.SurfaceFile)).Select(r => r.SurfaceFile).OrderBy(x => x, StringComparer.Ordinal));

            var hot = Assert.Single(cht.Regions, r => r.Name == "hot");
            Assert.Equal(("Fluid", "Air_5C", "laminar", "hot.stl"), (hot.Kind, hot.MaterialPreset, hot.TurbulenceModel, hot.SurfaceFile));
            Assert.Equal(new[] { "zmin" }, hot.InletPatches);
            Assert.Equal(new[] { "zmax" }, hot.OutletPatches);
            Assert.Equal(new[] { 0f, 0f, 1f }, hot.InletDirection);
            Assert.Equal(15f / 3600f, hot.VolumetricFlowRate, 6);
            Assert.Equal(293.15f, hot.InletTemperatureK, 3);

            var cold = Assert.Single(cht.Regions, r => r.Name == "cold");
            Assert.Equal(("Fluid", "Air_5C", "laminar", "cold.stl"), (cold.Kind, cold.MaterialPreset, cold.TurbulenceModel, cold.SurfaceFile));
            Assert.Equal(new[] { "xmax" }, cold.InletPatches);
            Assert.Equal(new[] { "xmin" }, cold.OutletPatches);
            Assert.Equal(new[] { -1f, 0f, 0f }, cold.InletDirection);
            Assert.Equal(15f / 3600f, cold.VolumetricFlowRate, 6);
            Assert.Equal(268.15f, cold.InletTemperatureK, 3);

            var solid = Assert.Single(cht.Regions, r => r.Name == "solid");
            Assert.Equal(("Solid", "PA12", ""), (solid.Kind, solid.MaterialPreset, solid.SurfaceFile));
            Assert.Equal(new[] { 0.095f, 0.068f, 0.150f }, solid.InsidePoint);
            var ip = new Vector3(solid.InsidePoint[0], solid.InsidePoint[1], solid.InsidePoint[2]) * 1000f;
            Assert.True(PortManifold.FullDomainSdf(ip) > 5f, "background solid seed must lie outside hot/cold");
            var sliceRegions = SealNoseCfdRunner.BuildOptions(SealNoseCfdSettings.SlicePreset(), "h", "c", "s", 0.005f, 1e-3f).Cht!.Regions;
            Assert.Equal(3, sliceRegions.Count);
            var sliceSolid = Assert.Single(sliceRegions, r => r.Name == "solid");
            Assert.Equal("", sliceSolid.SurfaceFile);
            Assert.Equal(new[] { 0.052f, 0.052f, 0.0f }, sliceSolid.InsidePoint);
            Assert.True(PortManifold.SliceDomainSdf(new Vector3(52f, 52f, 0f)) > 5f);

            // legacy opt-in 4-region setup still available
            SealNoseCfdSettings legacy = SealNoseCfdSettings.FullPartPreset();
            legacy.AmbientRegion = true;
            var legacyRegions = SealNoseCfdRunner.BuildOptions(legacy, "hot.stl", "cold.stl", "solid.stl", 0.005f, 1e-3f).Cht!.Regions;
            Assert.Equal(4, legacyRegions.Count);
            Assert.Equal("solid.stl", Assert.Single(legacyRegions, r => r.Name == "solid").SurfaceFile);
            Assert.Equal(1e-4f, Assert.Single(legacyRegions, r => r.Name == "ambient").CustomThermalConductivityWmK);

            // env overrides for mesh studies
            var env = new Dictionary<string, string?>
            {
                ["SEALNOSE_BASE_CELL_MM"] = "1.2", ["SEALNOSE_SURF_MIN"] = "2", ["SEALNOSE_SURF_MAX"] = "3",
                ["SEALNOSE_MAX_ITER"] = "500", ["SEALNOSE_MPI_CORES"] = "4"
            };
            SealNoseCfdSettings ov = SealNoseCfdSettings.SlicePreset().ApplyEnvOverrides(k => env.GetValueOrDefault(k));
            Assert.Equal((1.2f, 2, 3, 500, 4), (ov.BaseCellSizeMm, ov.SurfaceLevelMin, ov.SurfaceLevelMax, ov.MaxIterations, ov.MpiCores));
            SealNoseCfdSettings none = SealNoseCfdSettings.SlicePreset().ApplyEnvOverrides(_ => null);
            Assert.Equal((1.2f, 1, 1, 600, 8), (none.BaseCellSizeMm, none.SurfaceLevelMin, none.SurfaceLevelMax, none.MaxIterations, none.MpiCores));

            // slice preset: 0.60 mm walls, cold counterflow zmax → zmin
            SealNoseCfdSettings sl = SealNoseCfdSettings.SlicePreset();
            Assert.Equal(0.60f, sl.BaseCellSizeMm / (1 << sl.SurfaceLevelMax), 3);
            var sliceCold = Assert.Single(SealNoseCfdRunner.BuildOptions(sl, "h", "c", "s", 0.005f, 1e-3f).Cht!.Regions, r => r.Name == "cold");
            Assert.Equal(new[] { "zmax" }, sliceCold.InletPatches);
            Assert.Equal(new[] { 0f, 0f, -1f }, sliceCold.InletDirection);

            // conservative retry numerics + trigger
            SealNoseCfdSettings r2 = s.ConservativeRetry();
            Assert.True(r2.UseFirstOrderConvection);
            Assert.Equal((3, 0.15f, 0.4f, 0.6f, 1200), (r2.NonOrthogonalCorrectors, r2.RelaxationP, r2.RelaxationU, r2.RelaxationH, r2.MaxIterations));
            Assert.False(r2.AutoRetry);
            Assert.NotNull(SealNoseCfdRunner.NeedsRetry(new SealNoseCfdRecord { Error = "Solver failed: SIGFPE" }, s));
            Assert.NotNull(SealNoseCfdRunner.NeedsRetry(new SealNoseCfdRecord { CfdHeatRecovery = 0.3f, CfdPressureDropPa = 5f, CfdEnergyBalanceErrorPct = 3.1f }, s));
            Assert.Null(SealNoseCfdRunner.NeedsRetry(new SealNoseCfdRecord { CfdHeatRecovery = 0.3f, CfdPressureDropPa = 5f, CfdEnergyBalanceErrorPct = 1.0f }, s));
        }

        [Fact]
        public void FinalExporter_Rejects_Coarse_VoxelSize_Above_0p30mm()
        {
            string root = Path.Combine(Path.GetTempPath(), "ff-sealnose-final-" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => SealNoseFinalExporter.ExportFinalBundle(root, voxelSizeMm: 0.65f));
                Assert.Throws<ArgumentOutOfRangeException>(() => SealNoseFinalExporter.ExportFinalBundle(root, voxelSizeMm: 0.31f));
                Assert.False(Directory.Exists(root), "the guard must fire before any file is written");
                SealNoseFinalExporter.ValidateVoxelSize(0.22f);
                SealNoseFinalExporter.ValidateVoxelSize(0.30f);
                Assert.Equal(0.22f, SealNoseFinalExporter.DefaultVoxelSizeMm);
                Assert.Equal(4, SealNoseFinalExporter.CutVariants.Count);
                Assert.InRange(SealNoseFinalExporter.CoreSolidFraction(35, 30, 35), 0.349, 0.351);
                // core-zone fraction: hot x > 1, cold x < −1 → solid slab |x| ≤ 1 of a r = 53 disc ≈ 2·2·53 / (π·53²) ≈ 0.024
                double cz = SealNoseFinalExporter.CoreZoneSolidFraction(p => 1f - p.X, p => p.X + 1f, 1f);
                Assert.InRange(cz, 0.015, 0.035);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Phase2B_Helpers_TrappedFluid_B8Filter_And_Fem_Clamp()
        {
            // two disconnected boxes along z; only the one touching z ≥ 9 is seeded → half the fluid is trapped
            Func<Vector3, float> two = p => MathF.Min(
                MathF.Max(MathF.Abs(p.X) - 3f, MathF.Max(MathF.Abs(p.Y) - 3f, MathF.Abs(p.Z - 6f) - 4f)),
                MathF.Max(MathF.Abs(p.X) - 3f, MathF.Max(MathF.Abs(p.Y) - 3f, MathF.Abs(p.Z + 6f) - 4f)));
            float trapped = SealNoseExplorer.TrappedFluidFraction(two, new Vector3(-5f, -5f, -10f), new Vector3(5f, 5f, 10f), 1f, p => p.Z >= 9f);
            Assert.InRange(trapped, 0.35f, 0.55f);
            Assert.Equal(0f, SealNoseExplorer.TrappedFluidFraction(two, new Vector3(-5f, -5f, -10f), new Vector3(5f, 5f, 10f), 1f, p => MathF.Abs(p.Z) >= 9f));

            var ok = new SealNoseVariantRecord
            {
                Id = "x", Family = SealNoseFamilyGenerators.FlowSponge, ThermalConverged = true, HotConnected = true, ColdConnected = true,
                EnergyBalanceErrorPct = 1f, HeatRecoveryCold = 0.3f, MaxPressureDropPa = 10f,
                Descriptors = { [SealNoseExplorer.DescriptorPrefix + "SolidFraction"] = 0.35f, [SealNoseExplorer.DescriptorPrefix + "HotColdBalance"] = 0.5f }
            };
            Assert.True(SealNoseExplorer.PassesB8Filter(ok));
            ok.ThermalConverged = false;
            Assert.False(SealNoseExplorer.PassesB8Filter(ok));

            Assert.Equal((-107f, -99f), (SealNoseFemRunner.FixZMin, SealNoseFemRunner.FixZMax));
            Assert.Equal(1.8f, SealNoseFemRunner.VoxelStepMm);
            Assert.True(SealNoseFemRunner.LoadZMin < PortManifold.TotalHalfLengthMm && SealNoseFemRunner.LoadZMin >= PortManifold.TotalHalfLengthMm - 20f);
            foreach (string mode in SealNoseShellRibs.AllModes)
            {
                Func<Vector3, float> shell = SealNoseFemRunner.ShellSdf(mode);
                Assert.True(shell(new Vector3(SealNoseShellRibs.BoltCircleRadiusMm + 5f, 0f, SealNoseShellRibs.FlangeZMm)) < 0f, $"{mode}: flange solid at the clamp band");
                float zLoad = PortManifold.TotalHalfLengthMm - 5f;
                float rWall = PortManifold.BodyRadius(zLoad, out _) - 0.5f * SealNoseFemRunner.ShellWallMm; // mid-plane of the 2.6 mm stub wall
                Assert.True(shell(new Vector3(0f, rWall, zLoad)) < 0f, $"{mode}: top stub wall in the load band");
            }

            // hot header bias: |∇b| analytic, ramp only in |z| ∈ (97, 101)
            PortManifold.HotHeaderBias(new Vector3(0f, 0f, 99f), out float g);
            Assert.InRange(g, 11f, 11.5f);
            PortManifold.HotHeaderBias(new Vector3(0f, 0f, 102f), out float g2);
            Assert.Equal(0f, g2);
        }

        [Fact]
        public void Streaming_Stl_Renderers_Write_NonEmpty_Png_From_Binary_Stl()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ff-sealnose-render-" + Guid.NewGuid().ToString("N"));
            try
            {
                string stl = Path.Combine(dir, "sphere.stl");
                var bound = new Vector3(11f);
                TwoFluidHiresExporter.ExportSdfSlabbed(p => p.Length() - 10f, -bound, bound, stl, new HiresExportOptions { VoxelSizeMm = 1.5f });

                string zoom = Path.Combine(dir, "zoom.png");
                int rendered = SealNoseStlRenderer.RenderStlZoom(stl, new Vector3(0f, 0f, 10f), 6f, new Vector3(0f, 0f, -1f), zoom, sizePx: 128);
                Assert.True(rendered > 0);
                Assert.Equal(0, SealNoseStlRenderer.RenderStlZoom(stl, new Vector3(100f), 2f, Vector3.UnitX, Path.Combine(dir, "empty.png"), sizePx: 64));

                string sheet = Path.Combine(dir, "sheet.png");
                SealNoseStlRenderer.RenderStlFilesStreaming(new[] { stl }, sheet, options: new RenderOptions { Width = 320, Height = 200, Supersample = 1 });

                byte[] signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
                foreach (string png in new[] { zoom, sheet })
                {
                    byte[] bytes = File.ReadAllBytes(png);
                    Assert.True(bytes.Length > 1024, png);
                    Assert.Equal(signature, bytes[..8]);
                }
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
