using System;
using System.Linq;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public class TwoFluidScreeningSolverTests
    {
        private const float L = 40f, W = 10f, Wall = 1f;
        private readonly ITestOutputHelper _out;

        public TwoFluidScreeningSolverTests(ITestOutputHelper output) => _out = output;

        private static readonly TwoFluidScreeningOptions PhysicsOptions = new()
        {
            HotVolumeFlowM3S = 2e-6f,
            ColdVolumeFlowM3S = 2e-6f,
            MaxThermalIterations = 300
        };

        /// <summary>
        /// Two stacked plate channels along x (cold below, hot above, one separator wall), ports at the x ends.
        /// The domain is padded by 1 mm in z inside the bounds so the outer plates are walls; y spans the full bounds (wide plates).
        /// </summary>
        private static TwoFluidFieldSpec Plates(float gap, bool counterFlow = true, Func<Vector3, float>? field = null)
        {
            float height = 2f * gap + Wall;
            Vector3 dMin = new(0, 0, 0), dMax = new(L, W, height);
            float mid = gap + 0.5f * Wall;
            Func<Vector3, float> sdf = p => BoxSdf(p, dMin, dMax);
            var lowEnd = PortRegionSpec.HalfSpace(new Vector3(2f, 0, 0), -Vector3.UnitX);
            var highEnd = PortRegionSpec.HalfSpace(new Vector3(L - 2f, 0, 0), Vector3.UnitX);
            var ports = new[]
            {
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Inlet, -Vector3.UnitX, lowEnd),
                new TwoFluidPort(TwoFluidPort.Hot, TwoFluidPort.Outlet, Vector3.UnitX, highEnd),
                counterFlow
                    ? new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, Vector3.UnitX, highEnd)
                    : new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Inlet, -Vector3.UnitX, lowEnd),
                counterFlow
                    ? new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, -Vector3.UnitX, lowEnd)
                    : new TwoFluidPort(TwoFluidPort.Cold, TwoFluidPort.Outlet, Vector3.UnitX, highEnd)
            };
            return new TwoFluidFieldSpec(
                sdf,
                new Vector3(0, 0, -1f),
                new Vector3(L, W, height + 1f),
                new DelegateTwoFluidField(field ?? (p => p.Z - mid)),
                _ => Wall,
                ports);
        }

        private static float BoxSdf(Vector3 p, Vector3 min, Vector3 max)
        {
            Vector3 c = 0.5f * (min + max), half = 0.5f * (max - min);
            Vector3 q = Vector3.Abs(p - c) - half;
            return Vector3.Max(q, Vector3.Zero).Length() + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
        }

        private TwoFluidScreeningResult Run(TwoFluidFieldSpec spec, TwoFluidScreeningOptions? o = null)
        {
            TwoFluidScreeningResult r = TwoFluidScreeningSolver.Run(spec, o ?? PhysicsOptions);
            _out.WriteLine($"grid {r.Nx}x{r.Ny}x{r.Nz} dx={r.CellSizeMm}mm dpH={r.HotPressureDropPa:G4} dpC={r.ColdPressureDropPa:G4} " +
                           $"recC={r.HeatRecoveryCold:F3} recH={r.HeatRecoveryHot:F3} Q={r.TotalHeatTransferW:G4}W bal={r.EnergyBalanceErrorPct:F2}% " +
                           $"it={r.ThermalIterations} t={r.RuntimeMs:F0}ms");
            Assert.Equal("Exploration", r.ResultGrade);
            Assert.True(r.RuntimeMs < 5000, $"Screening took {r.RuntimeMs} ms");
            return r;
        }

        [Fact]
        public void DefaultOptions_AlwaysExploration_AndFieldArraysSized()
        {
            TwoFluidScreeningResult r = Run(Plates(4f), new TwoFluidScreeningOptions());
            int n = r.Nx * r.Ny * r.Nz;
            Assert.True(n <= new TwoFluidScreeningOptions().MaxTotalCells);
            Assert.Equal(n, r.CellLabel.Length);
            Assert.Equal(n, r.CellSpeedHotMs.Length);
            Assert.Equal(n, r.CellSpeedColdMs.Length);
            Assert.Equal(n, r.CellHeatFluxWm2.Length);
            Assert.True(r.HotConnected && r.ColdConnected);
        }

        [Fact]
        public void Deterministic_BitIdentical()
        {
            TwoFluidScreeningResult a = Run(Plates(4f));
            TwoFluidScreeningResult b = Run(Plates(4f));
            Assert.Equal(a.HotPressureDropPa, b.HotPressureDropPa);
            Assert.Equal(a.ColdPressureDropPa, b.ColdPressureDropPa);
            Assert.Equal(a.HeatRecoveryCold, b.HeatRecoveryCold);
            Assert.Equal(a.HeatRecoveryHot, b.HeatRecoveryHot);
            Assert.Equal(a.TotalHeatTransferW, b.TotalHeatTransferW);
            Assert.Equal(a.EnergyBalanceErrorPct, b.EnergyBalanceErrorPct);
            Assert.True(a.CellSpeedHotMs.SequenceEqual(b.CellSpeedHotMs));
            Assert.True(a.CellHeatFluxWm2.SequenceEqual(b.CellHeatFluxWm2));
            Assert.True(a.CellLabel.SequenceEqual(b.CellLabel));
        }

        [Fact]
        public void CounterflowPlates_PlausibleResult()
        {
            TwoFluidScreeningResult r = Run(Plates(4f));
            Assert.True(r.HotConnected && r.ColdConnected);
            Assert.True(r.HotPressureDropPa > 0f && float.IsFinite(r.HotPressureDropPa));
            Assert.True(r.ColdPressureDropPa > 0f && float.IsFinite(r.ColdPressureDropPa));
            Assert.Equal(MathF.Max(r.HotPressureDropPa, r.ColdPressureDropPa), r.MaxPressureDropPa);
            Assert.InRange(r.HeatRecoveryCold, 0.05f, 0.99f);
            Assert.InRange(r.HeatRecoveryHot, 0.05f, 0.99f);
            Assert.True(r.EnergyBalanceErrorPct < 10f, $"Energy balance error {r.EnergyBalanceErrorPct}%");
            Assert.True(r.TotalHeatTransferW > 0f);
            Assert.True(r.HotOutletTempK < 300f && r.ColdOutletTempK > 280f);
        }

        [Fact]
        public void ThermalConverged_TrueForCleanCounterflow_FalseForBlockedOrIterationStarved()
        {
            float tLo = MathF.Min(PhysicsOptions.HotInletTempK, PhysicsOptions.ColdInletTempK);
            float tHi = MathF.Max(PhysicsOptions.HotInletTempK, PhysicsOptions.ColdInletTempK);

            // (a) clean plate counterflow
            TwoFluidScreeningResult clean = Run(Plates(4f));
            Assert.True(clean.ThermalConverged);
            Assert.True(clean.EnergyBalanceErrorPct <= 5f, $"Energy balance error {clean.EnergyBalanceErrorPct}%");
            Assert.InRange(clean.HotOutletTempK, tLo, tHi);
            Assert.InRange(clean.ColdOutletTempK, tLo, tHi);

            // (b) blocked hot fluid
            Assert.False(Run(Plates(4f, field: _ => -1f)).ThermalConverged);

            // (c) BiCGStab starved to a single iteration: tolerance not reached, energy balance not closed
            TwoFluidScreeningResult starved = Run(Plates(4f), PhysicsOptions with { MaxThermalIterations = 1 });
            Assert.True(starved.HotConnected && starved.ColdConnected);
            Assert.True(starved.EnergyBalanceErrorPct > 5f, $"Energy balance error {starved.EnergyBalanceErrorPct}%");
            Assert.False(starved.ThermalConverged);
        }

        [Fact]
        public void PressureDrop_MatchesPlatePoiseuille()
        {
            const float gap = 4f;
            TwoFluidScreeningResult r = Run(Plates(gap));
            double mu = PhysicsOptions.FluidViscosityPaS, q = PhysicsOptions.HotVolumeFlowM3S;
            double h = gap * 1e-3, w = W * 1e-3, len = L * 1e-3;
            double analytic = 12.0 * mu * len * q / (w * h * h * h);
            double ratio = r.HotPressureDropPa / analytic;
            _out.WriteLine($"analytic {analytic:G4} Pa, ratio {ratio:F3}");
            Assert.InRange(ratio, 0.6, 1.4);
        }

        [Fact]
        public void NarrowGap_HasMuchHigherPressureDrop()
        {
            TwoFluidScreeningResult wide = Run(Plates(4f));
            TwoFluidScreeningResult narrow = Run(Plates(2f));
            Assert.True(narrow.HotPressureDropPa > 3f * wide.HotPressureDropPa,
                $"narrow {narrow.HotPressureDropPa} vs wide {wide.HotPressureDropPa}");
        }

        [Fact]
        public void Counterflow_RecoversMoreThanCoflow()
        {
            TwoFluidScreeningOptions opts = PhysicsOptions with { HotVolumeFlowM3S = 0.3e-6f, ColdVolumeFlowM3S = 0.3e-6f };
            TwoFluidScreeningResult counter = Run(Plates(4f, counterFlow: true), opts);
            TwoFluidScreeningResult co = Run(Plates(4f, counterFlow: false), opts);
            Assert.True(counter.HeatRecoveryCold > co.HeatRecoveryCold + 0.02f,
                $"counter {counter.HeatRecoveryCold} vs co {co.HeatRecoveryCold}");
            Assert.True(co.HeatRecoveryCold < 0.55f); // co-current limit is 0.5 for equal capacity rates
        }

        [Fact]
        public void BlockedHotSide_ReportsDisconnected_WithoutCrash()
        {
            TwoFluidScreeningResult r = Run(Plates(4f, field: _ => -1f));
            Assert.False(r.HotConnected);
            Assert.True(r.ColdConnected);
            Assert.True(float.IsPositiveInfinity(r.HotPressureDropPa));
            Assert.Equal(0f, r.TotalHeatTransferW);
            Assert.InRange(MathF.Abs(r.HeatRecoveryCold), 0f, 1e-3f);
            Assert.DoesNotContain(r.CellLabel, l => l == 1);
        }

        [Fact]
        public void Sampling_ReturnsNearestCellValues()
        {
            TwoFluidScreeningResult r = Run(Plates(4f));
            Vector3 hotPoint = new(20.2f, 5.1f, 7.0f), coldPoint = new(20.2f, 5.1f, 2.0f);
            Assert.Equal(1, r.SampleLabel(hotPoint));
            Assert.Equal(-1, r.SampleLabel(coldPoint));
            Assert.True(r.SampleSpeed(hotPoint) > 0f);
            Assert.True(r.SampleSpeed(coldPoint) > 0f);
            Assert.Equal(0, r.SampleLabel(new Vector3(-100, 0, 0)));
            Assert.Equal(0f, r.SampleSpeed(new Vector3(-100, 0, 0)));
            Assert.True(r.CellHeatFluxWm2.Max() > 0f);
            Vector3 c = r.CellCenter(0, 0, 0);
            Assert.Equal(r.BoundsMin + new Vector3(0.5f * r.CellSizeMm), c);
        }
    }
}
