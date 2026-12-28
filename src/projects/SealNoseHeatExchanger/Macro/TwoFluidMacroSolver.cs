using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger.Macro
{
    /// <summary>Options of <see cref="TwoFluidMacroSolver"/>.</summary>
    public sealed record MacroSolverOptions
    {
        /// <summary>Macro cell edge [mm] (default 4.5 mm → ~50k–130k active cells on the full part).</summary>
        public float CellMm { get; init; } = 4.5f;
        /// <summary>Use ρ_hot for both fluids (symmetry unit test).</summary>
        public bool ConstantDensity { get; init; }
        public int PicardIterations { get; init; } = 5;
        public double PcgTolerance { get; init; } = 1e-10;
        public int PcgMaxIterations { get; init; } = 20000;
        public double BiCgStabTolerance { get; init; } = 1e-11;
        public int BiCgStabMaxIterations { get; init; } = 20000;
        public int OperatingPointIterations { get; init; } = 4;
        /// <summary>Relative Q tolerance of the operating-point loop.</summary>
        public double OperatingPointTolerance { get; init; } = 0.004;
        public float DuctLossAt25M3hPa { get; init; } = 3.0f;
        public bool ConstantDuctLoss { get; init; }
        public bool DisableForchheimer { get; init; }
        /// <summary>Sub-samples per macro cell edge for the closure (3 → 3×3×3).</summary>
        public int Subdivisions { get; init; } = 3;
        /// <summary>Box-filter radius (cells) of the closure sums (REV averaging).</summary>
        public int ClosureFilterRadius { get; init; } = 1;
        /// <summary>Per-cell quasi-random sub-lattice shift of the closure sampling (anti-Moiré, see <see cref="MacroClosure.CellLatticeShift"/>).</summary>
        public bool QuasiRandomSampling { get; init; } = true;
        /// <summary>Factor of the molecular air conduction between neighbouring cells (0 = pure advection).</summary>
        public double AirConductionFactor { get; init; } = 1.0;
        public bool IncludeComparisonPoint { get; init; } = true;
        public float ComparisonFlowM3h { get; init; } = 15f;
        public bool IncludeFeedbackGrid { get; init; }

        public static MacroSolverOptions Default { get; } = new();
    }

    /// <summary>Uniform cartesian macro grid (spacing in m, origin = min corner in mm).</summary>
    public sealed class MacroGrid
    {
        public MacroGrid(int nx, int ny, int nz, double hx, double hy, double hz, Vector3 originMm)
        {
            if (nx < 1 || ny < 1 || nz < 1) throw new ArgumentOutOfRangeException(nameof(nx));
            Nx = nx; Ny = ny; Nz = nz; Hx = hx; Hy = hy; Hz = hz; OriginMm = originMm;
        }

        public int Nx { get; }
        public int Ny { get; }
        public int Nz { get; }
        public double Hx { get; }
        public double Hy { get; }
        public double Hz { get; }
        public Vector3 OriginMm { get; }
        public int Count => Nx * Ny * Nz;
        public double CellVolume => Hx * Hy * Hz;
        public int Id(int i, int j, int k) => (k * Ny + j) * Nx + i;
        public (int I, int J, int K) Ijk(int id) => (id % Nx, id / Nx % Ny, id / (Nx * Ny));
        public double H(int axis) => axis == 0 ? Hx : axis == 1 ? Hy : Hz;
        public double FaceArea(int axis) => axis == 0 ? Hy * Hz : axis == 1 ? Hx * Hz : Hx * Hy;
        public Vector3 CenterMm(int i, int j, int k)
            => OriginMm + new Vector3((float)((i + 0.5) * Hx * 1000), (float)((j + 0.5) * Hy * 1000), (float)((k + 0.5) * Hz * 1000));
        public Vector3 SizeMm => new((float)(Hx * 1000), (float)(Hy * 1000), (float)(Hz * 1000));

        /// <summary>Neighbour id along an axis/side or −1 outside.</summary>
        public int Neighbor(int id, int axis, int side)
        {
            (int i, int j, int k) = Ijk(id);
            if (axis == 0) { i += side; if (i < 0 || i >= Nx) return -1; }
            else if (axis == 1) { j += side; if (j < 0 || j >= Ny) return -1; }
            else { k += side; if (k < 0 || k >= Nz) return -1; }
            return Id(i, j, k);
        }
    }

    /// <summary>Dirichlet boundary face of one fluid: p = PressureFactor·Δp on the face (axis, side) of a cell.</summary>
    public readonly record struct MacroBoundaryFace(int Cell, int Axis, int Side, double PressureFactor);

    /// <summary>Per-cell porous-medium description of one fluid (SI units, superficial velocities).</summary>
    public sealed class MacroFluid
    {
        public MacroFluid(int n, double rho)
        {
            Active = new bool[n]; Kx = new double[n]; Ky = new double[n]; Kz = new double[n];
            Cx = new double[n]; Cy = new double[n]; Cz = new double[n]; Eps = new double[n]; Rho = rho;
        }

        public bool[] Active { get; }
        public double[] Kx { get; }
        public double[] Ky { get; }
        public double[] Kz { get; }
        public double[] Cx { get; }
        public double[] Cy { get; }
        public double[] Cz { get; }
        /// <summary>Fluid volume fraction (for the conduction term).</summary>
        public double[] Eps { get; }
        public double Rho { get; set; }
        public List<MacroBoundaryFace> Boundary { get; } = new();
        public double K(int axis, int c) => axis == 0 ? Kx[c] : axis == 1 ? Ky[c] : Kz[c];
        public double C(int axis, int c) => axis == 0 ? Cx[c] : axis == 1 ? Cy[c] : Cz[c];
    }

    /// <summary>Complete macro problem: grid, both fluids, separator conductance UA per cell [W/K].</summary>
    public sealed class MacroProblem
    {
        public MacroProblem(MacroGrid grid, double rhoHot, double rhoCold)
        {
            Grid = grid ?? throw new ArgumentNullException(nameof(grid));
            Hot = new MacroFluid(grid.Count, rhoHot);
            Cold = new MacroFluid(grid.Count, rhoCold);
            UA = new double[grid.Count];
        }

        public MacroGrid Grid { get; }
        public MacroFluid Hot { get; }
        public MacroFluid Cold { get; }
        public double[] UA { get; }
    }

    /// <summary>Flow solution of one fluid at one applied Δp.</summary>
    public sealed class MacroFlowSolution
    {
        public double DeltaPPa { get; init; }
        /// <summary>Inflow volume rate [m³/s].</summary>
        public double QIn { get; init; }
        public double QOut { get; init; }
        public double ViscousPowerW { get; init; }
        public double InertialPowerW { get; init; }
        public int PcgIterations { get; init; }
        public int PicardIterations { get; init; }
        public double[] Pressure { get; init; } = Array.Empty<double>();
        /// <summary>Flux through the +axis face of each unknown [m³/s] (N·3).</summary>
        public double[] FacePlus { get; init; } = Array.Empty<double>();
        /// <summary>Outward flux of each boundary face [m³/s].</summary>
        public double[] BoundaryOut { get; init; } = Array.Empty<double>();
        public double[] Speed { get; init; } = Array.Empty<double>();
        public double QM3h => QIn * 3600.0;
        /// <summary>Δp = αQ + βQ² fitted exactly at this point from the viscous / inertial dissipation split (Q in m³/s).</summary>
        public (double Alpha, double Beta) Characteristic
            => QIn > 1e-12 ? (ViscousPowerW / (QIn * QIn), InertialPowerW / (QIn * QIn * QIn)) : (0, 0);
    }

    /// <summary>Energy solution of the coupled two-fluid problem (θ = (T − T_c,in)/(T_h,in − T_c,in)).</summary>
    public sealed class MacroHeatSolution
    {
        public double[] ThetaHot { get; init; } = Array.Empty<double>();
        public double[] ThetaCold { get; init; } = Array.Empty<double>();
        public double HotHeatLossW { get; init; }
        public double ColdHeatGainW { get; init; }
        public double EnergyBalanceErrorPct { get; init; }
        public double HeatRecoveryCold { get; init; }
        public double HeatRecoveryHot { get; init; }
        public double CapacityHotWPerK { get; init; }
        public double CapacityColdWPerK { get; init; }
        public int Iterations { get; init; }
        public double RelativeResidual { get; init; }
    }

    /// <summary>3D feedback grid for O8 (per macro cell; NaN where the fluid is absent).</summary>
    public sealed record MacroFeedbackGrid
    {
        public int Nx { get; init; }
        public int Ny { get; init; }
        public int Nz { get; init; }
        public float[] OriginMm { get; init; } = Array.Empty<float>();
        public float[] SpacingMm { get; init; } = Array.Empty<float>();
        public float[] HotTempK { get; init; } = Array.Empty<float>();
        public float[] ColdTempK { get; init; } = Array.Empty<float>();
        public float[] HotSpeedMs { get; init; } = Array.Empty<float>();
        public float[] ColdSpeedMs { get; init; } = Array.Empty<float>();
        /// <summary>Local transferred heat per volume [W/m³].</summary>
        public float[] HeatWPerM3 { get; init; } = Array.Empty<float>();
        /// <summary>0 none, 1 hot only, 2 cold only, 3 both.</summary>
        public byte[] Zone { get; init; } = Array.Empty<byte>();
    }

    /// <summary>Result of <see cref="TwoFluidMacroSolver.SolveFullPart"/>.</summary>
    public sealed record MacroSolveResult
    {
        public string Family { get; init; } = "";
        public float QHotM3h { get; init; }
        public float QColdM3h { get; init; }
        public float FlowImbalancePct { get; init; }
        public float DeltaPHotPa { get; init; }
        public float DeltaPColdPa { get; init; }
        public float FanPressureHotPa { get; init; }
        public float FanPressureColdPa { get; init; }
        public float DuctLossHotPa { get; init; }
        public float DuctLossColdPa { get; init; }
        public float HeatRecoveryCold { get; init; }
        public float HeatRecoveryHot { get; init; }
        public float RecoveredHeatW { get; init; }
        public float EnergyBalanceErrorPct { get; init; }
        public bool InFanStallZone { get; init; }
        public float RuntimeSec { get; init; }
        public float ClosureSec { get; init; }
        public float FlowSec { get; init; }
        public float HeatSec { get; init; }
        public int GridCells { get; init; }
        public int ActiveCellsHot { get; init; }
        public int ActiveCellsCold { get; init; }
        public int OverlapCells { get; init; }
        public float ExchangeAreaM2 { get; init; }
        public float UAWPerK { get; init; }
        /// <summary>Total UA of all overlap cells [W/K] (= <see cref="UAWPerK"/>, explicit name for the stage metrics).</summary>
        public float TotalUaWPerK { get; init; }
        public float NtuMin { get; init; }
        /// <summary>
        /// Share of the hot volume flow that passes axially through exchange (overlap) cells, averaged over the z layers
        /// containing overlap cells (1 = no bypass, low = the flow bypasses the exchanger through free duct cells).
        /// </summary>
        public float OverlapFlowFractionHot { get; init; }
        /// <summary>Same as <see cref="OverlapFlowFractionHot"/> for the cold fluid.</summary>
        public float OverlapFlowFractionCold { get; init; }
        public int PcgIterations { get; init; }
        public int BiCgStabIterations { get; init; }
        /// <summary>Optional comparison point at <see cref="MacroSolverOptions.ComparisonFlowM3h"/> (both fluids).</summary>
        public float? ComparisonFlowM3h { get; init; }
        public float? DeltaPHotAtComparisonPa { get; init; }
        public float? DeltaPColdAtComparisonPa { get; init; }
        public float? HeatRecoveryColdAtComparison { get; init; }
        public MacroFeedbackGrid? Feedback { get; init; }
    }

    /// <summary>40-mm calibration slice specification (box with directed Dirichlet inflow / outflow faces).</summary>
    public sealed record MacroSliceSpec
    {
        public Vector3 SizeMm { get; init; } = new(40f, 40f, 40f);
        /// <summary>Min corner [mm]; null → centred at the origin.</summary>
        public Vector3? OriginMm { get; init; }
        public Vector3 HotDirection { get; init; } = Vector3.UnitZ;
        public Vector3 ColdDirection { get; init; } = -Vector3.UnitZ;
        public float WallMm { get; init; } = 1.2f;
        /// <summary>Mean superficial inflow velocity [m/s] (ignored when the matching Δp is set).</summary>
        public float HotVelocityMs { get; init; } = 0.5f;
        public float ColdVelocityMs { get; init; } = 0.5f;
        public float? HotDeltaPPa { get; init; }
        public float? ColdDeltaPPa { get; init; }
        /// <summary>One closure for the whole slice (homogeneous periodic sample → exact REV).</summary>
        public bool HomogeneousClosure { get; init; } = true;
        public float? CellMm { get; init; }
        /// <summary>
        /// Optional explicit (hot, cold) fluid SDFs [mm] (e.g. exactly the SDFs a CFD slice was exported from). When set, the
        /// closure is sampled from them instead of <c>w/2 ∓ D(coreField)</c>.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Func<Vector3, (float Hot, float Cold)>? Fluids { get; init; }
    }

    public sealed record MacroSliceResult
    {
        public float QHotM3h { get; init; }
        public float QColdM3h { get; init; }
        public float DeltaPHotPa { get; init; }
        public float DeltaPColdPa { get; init; }
        public float HeatRecoveryCold { get; init; }
        public float HeatRecoveryHot { get; init; }
        public float RecoveredHeatW { get; init; }
        public float EnergyBalanceErrorPct { get; init; }
        public float SuperficialVelocityHotMs { get; init; }
        public float SuperficialVelocityColdMs { get; init; }
        public ClosureCell MeanClosure { get; init; }
        public Vector3 PermeabilityHotM2 { get; init; }
        public Vector3 PermeabilityColdM2 { get; init; }
        public float UWPerM2K { get; init; }
        public int Cells { get; init; }
        public float RuntimeSec { get; init; }
    }

    /// <summary>Result of an analytic box test (ε of the C_min side vs the ε-NTU formula).</summary>
    public sealed record MacroBoxResult(double Effectiveness, double AnalyticEffectiveness, double Ntu, double CapacityRatio,
        double EnergyBalanceErrorPct, double QHotM3h, double QColdM3h, int Cells);

    /// <summary>
    /// Fast 3D two-fluid porous-medium solver on a coarse cartesian grid (default 4.5 mm). Per fluid:
    /// Darcy–Forchheimer <c>∇·(−K_eff(u)·∇p) = 0</c> (free ducts: high permeability + friction / bend losses; overlap:
    /// anisotropic closure K, C; the keel is excluded through the manifold fluids), Dirichlet inlet p = Δp / outlet p = 0,
    /// Picard iterations on K_eff with a Jacobi-preconditioned CG (warm-started), operating point against the fan curve via
    /// the exact viscous/inertial dissipation split of each solve. Energy: first-order upwind finite volumes of both fluids
    /// coupled by U·a (plus air conduction), solved simultaneously as one 2N CSR system with Jacobi-preconditioned BiCGStab
    /// (telescoping fluxes → energy balance limited only by the solver residual).
    /// <para>All entry points (<see cref="SolveFullPart"/>, <see cref="SolveSlice"/>, analytic boxes) share the same kernel.</para>
    /// </summary>
    public static class TwoFluidMacroSolver
    {
        public const double DeltaTRef = MacroAir.HotInletK - MacroAir.ColdInletK;

        // =============================================================================================================
        // Full part
        // =============================================================================================================

        public static MacroSolveResult SolveFullPart(XCrossParams p, ITwoFluidField coreField, string family, FanCurve fan, MacroCalibration cal, MacroSolverOptions? opts = null)
        {
            ArgumentNullException.ThrowIfNull(coreField);
            ArgumentNullException.ThrowIfNull(fan);
            opts ??= MacroSolverOptions.Default;
            cal ??= MacroCalibration.Builtin();
            var sw = Stopwatch.StartNew();
            p = (p ?? XCrossParams.Default).Clamped();
            FamilyClosureParams fc = cal.Get(family);
            (MacroProblem pb, int overlapCells, double area) = BuildFullPart(p, coreField, fc, opts);
            double tClosure = sw.Elapsed.TotalSeconds;

            var fsH = new FlowSystem(pb, pb.Hot, opts);
            var fsC = new FlowSystem(pb, pb.Cold, opts);
            (MacroFlowSolution sh, FanOperatingPoint oph) = OperatingPoint(fsH, fan, opts);
            (MacroFlowSolution sc, FanOperatingPoint opc) = OperatingPoint(fsC, fan, opts);
            double tFlow = sw.Elapsed.TotalSeconds;

            MacroHeatSolution heat = SolveHeat(pb, fsH, sh, fsC, sc, opts);
            double tHeat = sw.Elapsed.TotalSeconds;

            float? dph15 = null, dpc15 = null, hr15 = null;
            int pcg = sh.PcgIterations + sc.PcgIterations, bicg = heat.Iterations;
            if (opts.IncludeComparisonPoint && opts.ComparisonFlowM3h > 0f && sh.QIn > 0 && sc.QIn > 0)
            {
                MacroFlowSolution h15 = AtFlow(fsH, sh, opts.ComparisonFlowM3h / 3600.0, opts);
                MacroFlowSolution c15 = AtFlow(fsC, sc, opts.ComparisonFlowM3h / 3600.0, opts);
                MacroHeatSolution heat15 = SolveHeat(pb, fsH, h15, fsC, c15, opts);
                dph15 = (float)h15.DeltaPPa; dpc15 = (float)c15.DeltaPPa; hr15 = (float)heat15.HeatRecoveryCold;
                pcg += h15.PcgIterations + c15.PcgIterations; bicg += heat15.Iterations;
            }

            double ua = pb.UA.Sum();
            double cmin = Math.Min(heat.CapacityHotWPerK, heat.CapacityColdWPerK);
            double qh = sh.QM3h, qc = sc.QM3h;
            return new MacroSolveResult
            {
                Family = family ?? "",
                QHotM3h = (float)qh,
                QColdM3h = (float)qc,
                FlowImbalancePct = (float)(qh + qc > 0 ? 200.0 * Math.Abs(qh - qc) / (qh + qc) : 0),
                DeltaPHotPa = (float)sh.DeltaPPa,
                DeltaPColdPa = (float)sc.DeltaPPa,
                FanPressureHotPa = fan.EvaluatePressurePa((float)qh),
                FanPressureColdPa = fan.EvaluatePressurePa((float)qc),
                DuctLossHotPa = FanCurve.DuctLossPa((float)qh, opts.DuctLossAt25M3hPa, opts.ConstantDuctLoss),
                DuctLossColdPa = FanCurve.DuctLossPa((float)qc, opts.DuctLossAt25M3hPa, opts.ConstantDuctLoss),
                HeatRecoveryCold = (float)heat.HeatRecoveryCold,
                HeatRecoveryHot = (float)heat.HeatRecoveryHot,
                RecoveredHeatW = (float)heat.ColdHeatGainW,
                EnergyBalanceErrorPct = (float)heat.EnergyBalanceErrorPct,
                InFanStallZone = fan.IsInStallZone((float)qh) || fan.IsInStallZone((float)qc),
                RuntimeSec = (float)sw.Elapsed.TotalSeconds,
                ClosureSec = (float)tClosure,
                FlowSec = (float)(tFlow - tClosure),
                HeatSec = (float)(tHeat - tFlow),
                GridCells = pb.Grid.Count,
                ActiveCellsHot = fsH.N,
                ActiveCellsCold = fsC.N,
                OverlapCells = overlapCells,
                ExchangeAreaM2 = (float)area,
                UAWPerK = (float)ua,
                TotalUaWPerK = (float)ua,
                NtuMin = (float)(cmin > 0 ? ua / cmin : 0),
                OverlapFlowFractionHot = (float)OverlapFlowFraction(pb, fsH, sh),
                OverlapFlowFractionCold = (float)OverlapFlowFraction(pb, fsC, sc),
                PcgIterations = pcg,
                BiCgStabIterations = bicg,
                ComparisonFlowM3h = dph15.HasValue ? opts.ComparisonFlowM3h : null,
                DeltaPHotAtComparisonPa = dph15,
                DeltaPColdAtComparisonPa = dpc15,
                HeatRecoveryColdAtComparison = hr15,
                Feedback = opts.IncludeFeedbackGrid ? Feedback(pb, fsH, sh, fsC, sc, heat) : null
            };
        }

        /// <summary>
        /// Bypass diagnosis: per z layer with overlap (UA &gt; 0) cells, |axial flux| through overlap cells / |axial flux| through
        /// all active cells of that fluid; averaged over those layers (weighted by the layer's total axial flux).
        /// </summary>
        private static double OverlapFlowFraction(MacroProblem pb, FlowSystem fs, MacroFlowSolution s)
        {
            MacroGrid g = pb.Grid;
            if (s.FacePlus.Length < fs.N * 3) return 0;
            var over = new double[g.Nz];
            var all = new double[g.Nz];
            var has = new bool[g.Nz];
            for (int u = 0; u < fs.N; u++)
            {
                int c = fs.Cell[u];
                int k = c / (g.Nx * g.Ny);
                double f = Math.Abs(s.FacePlus[u * 3 + 2]);
                all[k] += f;
                if (pb.UA[c] > 0) { over[k] += f; has[k] = true; }
            }
            double num = 0, den = 0;
            for (int k = 0; k < g.Nz; k++)
            {
                if (!has[k] || all[k] <= 0) continue;
                num += over[k];
                den += all[k];
            }
            return den > 0 ? Math.Clamp(num / den, 0, 1) : 0;
        }

        /// <summary>Builds the porous macro problem of the whole X-cross part (A + B + C fluids).</summary>
        public static (MacroProblem Problem, int OverlapCells, double ExchangeAreaM2) BuildFullPart(XCrossParams p, ITwoFluidField coreField, FamilyClosureParams fc, MacroSolverOptions opts)
        {
            p = p.Clamped();
            var field = new XCrossManifoldField(coreField, p);
            float h = Math.Clamp(opts.CellMm, 1f, 20f);
            float xe = MathF.Max(p.PortAxisOffsetXMm + 0.5f * MathF.Max(p.FanClearDiameterMm, p.PipeOuterDiameterMm), 0.5f * p.WaistWidthMm + 25f) + 2f;
            float ye = MathF.Max(0.5f * p.FanClearDiameterMm, MathF.Max(0.5f * p.DepthMidMm + p.StrandOffsetYMm, 0.5f * p.DepthEndMm)) + 2f;
            int nx = (int)MathF.Ceiling(2f * xe / h), ny = (int)MathF.Ceiling(2f * ye / h);
            float zLen = p.ZTopMm + p.ZBotMm;
            int nz = Math.Max(4, (int)MathF.Round(zLen / h));
            double hx = h * 1e-3, hy = h * 1e-3, hz = zLen / nz * 1e-3;
            var grid = new MacroGrid(nx, ny, nz, hx, hy, hz, new Vector3(-0.5f * nx * h, -0.5f * ny * h, -p.ZBotMm));
            double rhoC = opts.ConstantDensity ? MacroAir.RhoHot : MacroAir.RhoCold;
            var pb = new MacroProblem(grid, MacroAir.RhoHot, rhoC);
            Vector3 size = grid.SizeMm;
            float r = 0.5f * size.Length();
            float hc = p.HalfCoreMm, wall = p.SeparatorWallMm;
            int sub = Math.Max(1, opts.Subdivisions);

            // per-layer duct hydraulic diameter and centreline curvature (free-duct losses)
            var dl = new double[2, nz];
            var kap = new double[2, nz];
            for (int k = 0; k < nz; k++)
            {
                float z = grid.CenterMm(0, 0, k).Z;
                for (int f = 0; f < 2; f++)
                {
                    bool hot = f == 0;
                    DuctSection s = XCrossDucts.Section(p, z, hot);
                    dl[f, k] = 4.0 * s.A * s.B / (s.A + s.B) * 1e-3;
                    const float e = 2f;
                    DuctSection s1 = XCrossDucts.Section(p, z + e, hot), s0 = XCrossDucts.Section(p, z - e, hot);
                    double cx1 = (s1.Cx - s0.Cx) / (2 * e), cy1 = (s1.Cy - s0.Cy) / (2 * e);
                    double cx2 = (s1.Cx - 2 * s.Cx + s0.Cx) / (e * e), cy2 = (s1.Cy - 2 * s.Cy + s0.Cy) / (e * e);
                    kap[f, k] = Math.Sqrt(cx2 * cx2 + cy2 * cy2) / Math.Pow(1 + cx1 * cx1 + cy1 * cy1, 1.5) * 1e3; // 1/m
                }
            }

            int n = grid.Count;
            var zone = new byte[n];                 // bit0 hot duct, bit1 cold duct, bit2 flagged (sampled)
            var open = new float[n];
            var sums = new ClosureSums[n];
            Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int id = grid.Id(i, j, k);
                        Vector3 q = grid.CenterMm(i, j, k);
                        float dH = XCrossDucts.HotDuctSdf(p, q), dC = XCrossDucts.ColdDuctSdf(p, q);
                        byte zb = (byte)((dH < 0f ? 1 : 0) | (dC < 0f ? 2 : 0));
                        Vector3 cmin = q - 0.5f * size;
                        if (MathF.Abs(q.Z) <= hc + r && dH < r && dC < r)
                        {
                            zb |= 4;
                            sums[id] = MacroClosure.SampleCell(x => field.EvaluateFluids(x), cmin, size, wall, sub,
                                opts.QuasiRandomSampling ? SymmetricShift(i, j, k, nx, ny) : default);
                        }
                        else if ((zb & 3) != 0)
                        {
                            float fo = 1f;
                            if (XCrossDucts.KeelSdf(p, q) < r)
                            {
                                int inside = 0, tot = 0;
                                for (int c = 0; c < 27; c++)
                                {
                                    var o = new Vector3((c % 3 + 0.5f) / 3f, (c / 3 % 3 + 0.5f) / 3f, (c / 9 + 0.5f) / 3f);
                                    tot++;
                                    if (XCrossDucts.KeelSdf(p, cmin + o * size) < 0f) inside++;
                                }
                                fo = 1f - (float)inside / tot;
                            }
                            open[id] = fo;
                        }
                        zone[id] = zb;
                    }
            });

            // REV filter of the closure sums over flagged neighbours
            int rad = Math.Max(0, opts.ClosureFilterRadius);
            var filt = new ClosureSums[n];
            Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int id = grid.Id(i, j, k);
                        if ((zone[id] & 4) == 0) continue;
                        var acc = new ClosureSums();
                        for (int dk = -rad; dk <= rad; dk++)
                            for (int dj = -rad; dj <= rad; dj++)
                                for (int di = -rad; di <= rad; di++)
                                {
                                    int ii = i + di, jj = j + dj, kk = k + dk;
                                    if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                                    int nid = grid.Id(ii, jj, kk);
                                    if ((zone[nid] & 4) != 0) acc.Add(sums[nid]);
                                }
                        filt[id] = acc;
                    }
            });

            double vol = grid.CellVolume;
            int overlap = 0;
            double area = 0;
            for (int id = 0; id < n; id++)
            {
                int k = id / (nx * ny);
                byte zb = zone[id];
                if ((zb & 4) == 0)
                {
                    if ((zb & 3) == 0 || open[id] < 0.15f) continue;
                    if ((zb & 1) != 0) SetFree(pb.Hot, id, open[id], dl[0, k], kap[0, k], fc);
                    if ((zb & 2) != 0) SetFree(pb.Cold, id, open[id], dl[1, k], kap[1, k], fc);
                    continue;
                }
                // Activation and porosity come from the REV-filtered closure c, never from the single macro cell: a lamella
                // pitch P with 2P ≈ cell size otherwise aliases whole y layers onto a cold (or hot) plate → local ε = 0 →
                // striped dead layers (Moiré; Runde A: plates_y Gap 3.10 / Wall 1.50 → Ref15 Δp 31 Pa, HR 6.6 %).
                // Cells whose centre lies in a duct are decided by the channel geometry; cells flagged just outside a duct
                // (rim of the sampled zone, not periodic) keep the local fallback so thin rim channels stay connected.
                ClosureCell local = MacroClosure.Finalize(sums[id], wall);
                ClosureCell c = MacroClosure.Finalize(filt[id], wall);
                bool inH = (zb & 1) != 0, inC = (zb & 2) != 0;
                bool aH = (inH || local.EpsHot > 0.02f) && c.EpsHot > 0.02f;
                bool aC = (inC || local.EpsCold > 0.02f) && c.EpsCold > 0.02f;
                if (aH) SetPorous(pb.Hot, id, c, true, c.EpsHot, dl[0, k], kap[0, k], fc);
                if (aC) SetPorous(pb.Cold, id, c, false, c.EpsCold, dl[1, k], kap[1, k], fc);
                if (aH && aC && c.ExchangeAreaPerM > 0f)
                {
                    double a = c.ExchangeAreaPerM * vol;
                    pb.UA[id] = MacroClosure.OverallU(c, fc) * a;
                    area += a;
                    overlap++;
                }
            }

            // Dirichlet ports: hot enters at the fan face (top) and leaves at DN100 (bottom); cold the other way round
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    int top = grid.Id(i, j, nz - 1), bot = grid.Id(i, j, 0);
                    if (pb.Hot.Active[top]) pb.Hot.Boundary.Add(new MacroBoundaryFace(top, 2, +1, 1.0));
                    if (pb.Hot.Active[bot]) pb.Hot.Boundary.Add(new MacroBoundaryFace(bot, 2, -1, 0.0));
                    if (pb.Cold.Active[bot]) pb.Cold.Boundary.Add(new MacroBoundaryFace(bot, 2, -1, 1.0));
                    if (pb.Cold.Active[top]) pb.Cold.Boundary.Add(new MacroBoundaryFace(top, 2, +1, 0.0));
                }
            return (pb, overlap, area);
        }

        /// <summary>
        /// Quasi-random lattice shift that is equivariant under the part's point symmetry (x, y) → (−x, −y): the mirror
        /// cell gets the same shift with negated x / y, so symmetric ducts keep hot ↔ cold symmetric closures.
        /// </summary>
        private static Vector3 SymmetricShift(int i, int j, int k, int nx, int ny)
        {
            int mi = nx - 1 - i, mj = ny - 1 - j;
            bool canonical = i < mi || (i == mi && j <= mj);
            if (canonical) return MacroClosure.CellLatticeShift(i, j, k);
            Vector3 s = MacroClosure.CellLatticeShift(mi, mj, k);
            return new Vector3(-s.X, -s.Y, s.Z);
        }

        private static (double K, double C) FreeDuct(double eps, double dLoc, double kappa, FamilyClosureParams fc)
        {
            double f = Math.Max(0.05, fc.DuctLossFactor);
            double k = eps * dLoc * dLoc / 32.0 / f;
            double c = f * (0.015 / Math.Max(1e-3, dLoc) + 0.16 * kappa);
            return (k, c);
        }

        private static void SetFree(MacroFluid fl, int id, double open, double dLoc, double kappa, FamilyClosureParams fc)
        {
            (double k, double c) = FreeDuct(open, dLoc, kappa, fc);
            fl.Active[id] = true;
            fl.Kx[id] = fl.Ky[id] = fl.Kz[id] = k;
            fl.Cx[id] = fl.Cy[id] = fl.Cz[id] = c;
            fl.Eps[id] = open;
        }

        private static void SetPorous(MacroFluid fl, int id, in ClosureCell c, bool hot, float epsLocal, double dLoc, double kappa, FamilyClosureParams fc)
        {
            // cap D_h at the local duct size (almost wall-free cells behave like the duct)
            ClosureCell cc = hot ? c with { DhHotM = (float)Math.Min(c.DhHotM, dLoc) } : c with { DhColdM = (float)Math.Min(c.DhColdM, dLoc) };
            Vector3 kp = MacroClosure.Permeability(cc, hot, fc);
            Vector3 cp = MacroClosure.Forchheimer(cc, hot, fc);
            float eps = hot ? cc.EpsHot : cc.EpsCold;
            (double kf, double cf) = FreeDuct(Math.Max(eps, 1e-3), dLoc, kappa, fc);
            double wFree = XMath.SmoothStep((epsLocal - 0.75f) / 0.2f);
            double Comb(double kpor) => kpor <= 0 ? 0 : 1.0 / (1.0 / kpor + 1.0 / kf);
            fl.Active[id] = true;
            fl.Kx[id] = (1 - wFree) * Comb(kp.X) + wFree * kf;
            fl.Ky[id] = (1 - wFree) * Comb(kp.Y) + wFree * kf;
            fl.Kz[id] = (1 - wFree) * Comb(kp.Z) + wFree * kf;
            fl.Cx[id] = (1 - wFree) * cp.X + wFree * cf;
            fl.Cy[id] = (1 - wFree) * cp.Y + wFree * cf;
            fl.Cz[id] = (1 - wFree) * cp.Z + wFree * cf;
            fl.Eps[id] = epsLocal;
        }

        // =============================================================================================================
        // Operating point
        // =============================================================================================================

        private static (MacroFlowSolution, FanOperatingPoint) OperatingPoint(FlowSystem fs, FanCurve fan, MacroSolverOptions opts)
        {
            MacroFlowSolution sol = fs.Solve(8.0, null, opts.PicardIterations);
            FanOperatingPoint op = new(0, 0, 0, fan.ShutoffPressurePa, true, 0);
            int pcg = sol.PcgIterations;
            for (int it = 0; it < Math.Max(1, opts.OperatingPointIterations); it++)
            {
                if (sol.QIn <= 1e-12) break;
                (double a, double b) = sol.Characteristic;
                float Part(float qm3h) { double q = qm3h / 3600.0; return (float)(a * q + b * q * q); }
                op = fan.SolveOperatingPoint(Part, opts.DuctLossAt25M3hPa, opts.ConstantDuctLoss);
                if (op.QM3h <= 0f) { sol = fs.Solve(0.0, null, 1); break; }
                if (it > 0 && Math.Abs(sol.QM3h - op.QM3h) <= opts.OperatingPointTolerance * op.QM3h) break;
                double dp = Part(op.QM3h);
                sol = fs.Solve(dp, Scale(sol.Pressure, dp / Math.Max(1e-12, sol.DeltaPPa)), Math.Max(2, opts.PicardIterations - 2));
                pcg += sol.PcgIterations;
            }
            return (WithPcg(sol, pcg), op);
        }

        /// <summary>Flow solution at a prescribed inflow Q [m³/s] (characteristic fit + re-solve, warm-started).</summary>
        private static MacroFlowSolution AtFlow(FlowSystem fs, MacroFlowSolution start, double q, MacroSolverOptions opts)
        {
            MacroFlowSolution sol = start;
            int pcg = 0;
            for (int it = 0; it < 4; it++)
            {
                if (sol.QIn <= 1e-12) break;
                if (it > 0 && Math.Abs(sol.QIn - q) <= opts.OperatingPointTolerance * q) break;
                (double a, double b) = sol.Characteristic;
                double dp = a * q + b * q * q;
                sol = fs.Solve(dp, Scale(sol.Pressure, dp / Math.Max(1e-12, sol.DeltaPPa)), Math.Max(2, opts.PicardIterations - 2));
                pcg += sol.PcgIterations;
            }
            return WithPcg(sol, pcg);
        }

        private static MacroFlowSolution WithPcg(MacroFlowSolution s, int pcg) => new()
        {
            DeltaPPa = s.DeltaPPa, QIn = s.QIn, QOut = s.QOut, ViscousPowerW = s.ViscousPowerW, InertialPowerW = s.InertialPowerW,
            PcgIterations = pcg, PicardIterations = s.PicardIterations, Pressure = s.Pressure, FacePlus = s.FacePlus,
            BoundaryOut = s.BoundaryOut, Speed = s.Speed
        };

        private static double[] Scale(double[] v, double f) { var r = new double[v.Length]; for (int i = 0; i < v.Length; i++) r[i] = v[i] * f; return r; }

        // =============================================================================================================
        // Slice
        // =============================================================================================================

        /// <summary>
        /// Same PDE kernel on a calibration slice (default 40 mm cube): the raw core field is normalised once, hot = w/2 − D,
        /// cold = w/2 + D. Inflow / outflow faces follow each fluid's direction (axial, oblique or crossing): Dirichlet with a
        /// linear pressure along the direction on all faces with |n·d| &gt; 0.3, walls elsewhere. Targets the given superficial
        /// velocities (or applies the given Δp).
        /// </summary>
        public static MacroSliceResult SolveSlice(ITwoFluidField coreField, string family, MacroCalibration cal, MacroSliceSpec spec, MacroSolverOptions? opts = null)
        {
            ArgumentNullException.ThrowIfNull(coreField);
            spec ??= new MacroSliceSpec();
            opts ??= MacroSolverOptions.Default;
            cal ??= MacroCalibration.Builtin();
            var sw = Stopwatch.StartNew();
            FamilyClosureParams fc = cal.Get(family);
            float cell = spec.CellMm ?? opts.CellMm;
            Vector3 size = spec.SizeMm;
            int nx = Math.Max(1, (int)MathF.Round(size.X / cell)), ny = Math.Max(1, (int)MathF.Round(size.Y / cell)), nz = Math.Max(1, (int)MathF.Round(size.Z / cell));
            Vector3 origin = spec.OriginMm ?? -0.5f * size;
            var grid = new MacroGrid(nx, ny, nz, size.X / nx * 1e-3, size.Y / ny * 1e-3, size.Z / nz * 1e-3, origin);
            var pb = new MacroProblem(grid, MacroAir.RhoHot, opts.ConstantDensity ? MacroAir.RhoHot : MacroAir.RhoCold);
            bool norm = TwoFluidFieldNormalization.IsNormalized(coreField);
            float hw = 0.5f * spec.WallMm;
            (float, float) Fluids(Vector3 q)
            {
                float d = norm ? coreField.Evaluate(q) : TwoFluidFieldNormalization.DivideByGradient(coreField, q, 0.1f, 0.05f);
                if (!float.IsFinite(d)) d = 0f;
                return (hw - d, hw + d);
            }
            int n = grid.Count;
            var sums = new ClosureSums[n];
            Vector3 cs = grid.SizeMm;
            Func<Vector3, (float, float)> fluids = spec.Fluids != null ? q => spec.Fluids(q) : Fluids;
            Parallel.For(0, n, id =>
            {
                (int i, int j, int k) = grid.Ijk(id);
                sums[id] = MacroClosure.SampleCell(fluids, grid.CenterMm(i, j, k) - 0.5f * cs, cs, spec.WallMm, Math.Max(1, opts.Subdivisions),
                    opts.QuasiRandomSampling ? MacroClosure.CellLatticeShift(i, j, k) : default);
            });
            var all = new ClosureSums();
            foreach (ClosureSums s in sums) all.Add(s);
            ClosureCell mean = MacroClosure.Finalize(all, spec.WallMm);
            // non-homogeneous slices: same REV filter as the full part (no per-cell Moiré activation)
            ClosureSums[]? filt = null;
            if (!spec.HomogeneousClosure)
            {
                int rad = Math.Max(0, opts.ClosureFilterRadius);
                filt = new ClosureSums[n];
                Parallel.For(0, n, id =>
                {
                    (int i, int j, int k) = grid.Ijk(id);
                    var acc = new ClosureSums();
                    for (int dk = -rad; dk <= rad; dk++)
                        for (int dj = -rad; dj <= rad; dj++)
                            for (int di = -rad; di <= rad; di++)
                            {
                                int ii = i + di, jj = j + dj, kk = k + dk;
                                if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                                acc.Add(sums[grid.Id(ii, jj, kk)]);
                            }
                    filt[id] = acc;
                });
            }
            const double dLoc = 1.0; // no enclosing duct in a periodic slice → free-duct limit inactive
            double vol = grid.CellVolume;
            for (int id = 0; id < n; id++)
            {
                ClosureCell c = filt == null ? mean : MacroClosure.Finalize(filt[id], spec.WallMm);
                if (c.EpsHot > 1e-4f) SetPorous(pb.Hot, id, c, true, c.EpsHot, dLoc, 0, fc);
                if (c.EpsCold > 1e-4f) SetPorous(pb.Cold, id, c, false, c.EpsCold, dLoc, 0, fc);
                if (c.EpsHot > 1e-4f && c.EpsCold > 1e-4f) pb.UA[id] = MacroClosure.OverallU(c, fc) * c.ExchangeAreaPerM * vol;
            }
            double aHot = AddDirectedBoundary(pb.Hot, grid, Normalize(spec.HotDirection));
            double aCold = AddDirectedBoundary(pb.Cold, grid, Normalize(spec.ColdDirection));

            var fsH = new FlowSystem(pb, pb.Hot, opts);
            var fsC = new FlowSystem(pb, pb.Cold, opts);
            MacroFlowSolution sh = SliceFlow(fsH, spec.HotDeltaPPa, spec.HotVelocityMs * aHot, opts);
            MacroFlowSolution sc = SliceFlow(fsC, spec.ColdDeltaPPa, spec.ColdVelocityMs * aCold, opts);
            MacroHeatSolution heat = SolveHeat(pb, fsH, sh, fsC, sc, opts);
            return new MacroSliceResult
            {
                QHotM3h = (float)sh.QM3h,
                QColdM3h = (float)sc.QM3h,
                DeltaPHotPa = (float)sh.DeltaPPa,
                DeltaPColdPa = (float)sc.DeltaPPa,
                HeatRecoveryCold = (float)heat.HeatRecoveryCold,
                HeatRecoveryHot = (float)heat.HeatRecoveryHot,
                RecoveredHeatW = (float)heat.ColdHeatGainW,
                EnergyBalanceErrorPct = (float)heat.EnergyBalanceErrorPct,
                SuperficialVelocityHotMs = (float)(aHot > 0 ? sh.QIn / aHot : 0),
                SuperficialVelocityColdMs = (float)(aCold > 0 ? sc.QIn / aCold : 0),
                MeanClosure = mean,
                PermeabilityHotM2 = MacroClosure.Permeability(mean, true, fc),
                PermeabilityColdM2 = MacroClosure.Permeability(mean, false, fc),
                UWPerM2K = (float)MacroClosure.OverallU(mean, fc),
                Cells = n,
                RuntimeSec = (float)sw.Elapsed.TotalSeconds
            };
        }

        private static MacroFlowSolution SliceFlow(FlowSystem fs, float? dp, double qTarget, MacroSolverOptions opts)
        {
            if (dp.HasValue) return fs.Solve(dp.Value, null, opts.PicardIterations);
            MacroFlowSolution s = fs.Solve(1.0, null, opts.PicardIterations);
            return qTarget > 0 ? AtFlow(fs, s, qTarget, opts) : s;
        }

        private static Vector3 Normalize(Vector3 d) => d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : Vector3.UnitZ;

        /// <summary>Dirichlet faces on the box faces with |n·d| &gt; 0.3; returns the projected inflow area [m²].</summary>
        private static double AddDirectedBoundary(MacroFluid fl, MacroGrid g, Vector3 d)
        {
            Vector3 o = g.OriginMm, e = o + new Vector3(g.Nx * g.SizeMm.X, g.Ny * g.SizeMm.Y, g.Nz * g.SizeMm.Z);
            float smin = float.MaxValue, smax = float.MinValue;
            for (int c = 0; c < 8; c++)
            {
                var corner = new Vector3((c & 1) != 0 ? e.X : o.X, (c & 2) != 0 ? e.Y : o.Y, (c & 4) != 0 ? e.Z : o.Z);
                float s = Vector3.Dot(corner, d);
                smin = MathF.Min(smin, s); smax = MathF.Max(smax, s);
            }
            float span = MathF.Max(1e-6f, smax - smin);
            double areaIn = 0;
            int[] nAx = { g.Nx, g.Ny, g.Nz };
            for (int id = 0; id < g.Count; id++)
            {
                if (!fl.Active[id]) continue;
                (int i, int j, int k) = g.Ijk(id);
                int[] ijk = { i, j, k };
                for (int a = 0; a < 3; a++)
                    for (int side = -1; side <= 1; side += 2)
                    {
                        if ((side < 0 && ijk[a] != 0) || (side > 0 && ijk[a] != nAx[a] - 1)) continue;
                        float nd = side * (a == 0 ? d.X : a == 1 ? d.Y : d.Z);
                        if (MathF.Abs(nd) <= 0.3f) continue;
                        Vector3 fcen = g.CenterMm(i, j, k);
                        float half = 0.5f * (a == 0 ? g.SizeMm.X : a == 1 ? g.SizeMm.Y : g.SizeMm.Z);
                        if (a == 0) fcen.X += side * half; else if (a == 1) fcen.Y += side * half; else fcen.Z += side * half;
                        double factor = 1.0 - (Vector3.Dot(fcen, d) - smin) / span;
                        fl.Boundary.Add(new MacroBoundaryFace(id, a, side, Math.Clamp(factor, 0.0, 1.0)));
                        if (nd < 0f) areaIn += g.FaceArea(a) * -nd;
                    }
            }
            return areaIn;
        }

        // =============================================================================================================
        // Analytic boxes
        // =============================================================================================================

        /// <summary>Counterflow ε of the C_min side (Cr &lt; 1 and Cr = 1).</summary>
        public static double CounterflowEffectiveness(double ntu, double cr)
        {
            if (Math.Abs(1 - cr) < 1e-9) return ntu / (1 + ntu);
            double e = Math.Exp(-ntu * (1 - cr));
            return (1 - e) / (1 - cr * e);
        }

        /// <summary>Unmixed–unmixed crossflow ε (exact Mason series, Kays &amp; London).</summary>
        public static double CrossflowUnmixedEffectiveness(double ntu, double cr)
        {
            if (cr <= 1e-12) return 1 - Math.Exp(-ntu);
            double sum = 0, a = ntu, b = cr * ntu;
            double ta = 1, tb = 1, sa = 1, sb = 1; // partial sums Σ_{m≤n} x^m/m!
            for (int nn = 0; nn < 400; nn++)
            {
                if (nn > 0) { ta *= a / nn; tb *= b / nn; sa += ta; sb += tb; }
                double term = (1 - Math.Exp(-a) * sa) * (1 - Math.Exp(-b) * sb);
                sum += term;
                if (term < 1e-15 && nn > 5) break;
            }
            return sum / (cr * ntu);
        }

        /// <summary>
        /// Counterflow box (2 × 2 × n cells, hot +z, cold −z, uniform closure, pure advection): the flow is solved with the
        /// same Darcy kernel, then UA is set so that the total NTU (on C_min) equals <paramref name="ntu"/>.
        /// </summary>
        public static MacroBoxResult SolveCounterflowBox(int cells = 60, double ntu = 2.0, double capacityRatio = 0.7, MacroSolverOptions? opts = null)
            => SolveBox(false, cells, ntu, capacityRatio, opts);

        /// <summary>Unmixed 90° crossflow box (n × n × 1, hot along x, cold along y), same kernel as the full part.</summary>
        public static MacroBoxResult SolveCrossflowBox(int cells = 40, double ntu = 2.0, double capacityRatio = 0.7, MacroSolverOptions? opts = null)
            => SolveBox(true, cells, ntu, capacityRatio, opts);

        private static MacroBoxResult SolveBox(bool cross, int cells, double ntu, double cr, MacroSolverOptions? opts)
        {
            opts = (opts ?? MacroSolverOptions.Default) with { AirConductionFactor = 0.0, DisableForchheimer = true };
            int n = Math.Max(4, cells);
            double h = 4.5e-3;
            MacroGrid g = cross ? new MacroGrid(n, n, 1, h, h, h, Vector3.Zero) : new MacroGrid(2, 2, n, h, h, h, Vector3.Zero);
            var pb = new MacroProblem(g, MacroAir.RhoHot, opts.ConstantDensity ? MacroAir.RhoHot : MacroAir.RhoCold);
            const double k = 2e-7;
            double kc = k * cr * pb.Hot.Rho / pb.Cold.Rho; // C_c/C_h = cr at equal Δp (Darcy is linear)
            for (int id = 0; id < g.Count; id++)
            {
                pb.Hot.Active[id] = pb.Cold.Active[id] = true;
                pb.Hot.Eps[id] = pb.Cold.Eps[id] = 0.4;
                if (cross)
                {
                    pb.Hot.Kx[id] = k; pb.Hot.Ky[id] = 1e-4 * k; pb.Hot.Kz[id] = 1e-4 * k;
                    pb.Cold.Ky[id] = kc; pb.Cold.Kx[id] = 1e-4 * kc; pb.Cold.Kz[id] = 1e-4 * kc;
                }
                else
                {
                    pb.Hot.Kz[id] = k; pb.Hot.Kx[id] = pb.Hot.Ky[id] = 1e-4 * k;
                    pb.Cold.Kz[id] = kc; pb.Cold.Kx[id] = pb.Cold.Ky[id] = 1e-4 * kc;
                }
            }
            for (int id = 0; id < g.Count; id++)
            {
                (int i, int j, int kk) = g.Ijk(id);
                if (cross)
                {
                    if (i == 0) pb.Hot.Boundary.Add(new(id, 0, -1, 1.0));
                    if (i == n - 1) pb.Hot.Boundary.Add(new(id, 0, +1, 0.0));
                    if (j == 0) pb.Cold.Boundary.Add(new(id, 1, -1, 1.0));
                    if (j == n - 1) pb.Cold.Boundary.Add(new(id, 1, +1, 0.0));
                }
                else
                {
                    if (kk == 0) { pb.Hot.Boundary.Add(new(id, 2, -1, 1.0)); pb.Cold.Boundary.Add(new(id, 2, -1, 0.0)); }
                    if (kk == n - 1) { pb.Hot.Boundary.Add(new(id, 2, +1, 0.0)); pb.Cold.Boundary.Add(new(id, 2, +1, 1.0)); }
                }
            }
            var fsH = new FlowSystem(pb, pb.Hot, opts);
            var fsC = new FlowSystem(pb, pb.Cold, opts);
            MacroFlowSolution sh = fsH.Solve(20.0, null, 1), sc = fsC.Solve(20.0, null, 1);
            double ch = pb.Hot.Rho * MacroAir.Cp * sh.QIn, cc = pb.Cold.Rho * MacroAir.Cp * sc.QIn;
            double cmin = Math.Min(ch, cc), crAct = cmin / Math.Max(ch, cc);
            double uaCell = ntu * cmin / g.Count;
            Array.Fill(pb.UA, uaCell);
            MacroHeatSolution heat = SolveHeat(pb, fsH, sh, fsC, sc, opts);
            double eff = heat.ColdHeatGainW / (cmin * DeltaTRef);
            double ana = cross ? CrossflowUnmixedEffectiveness(ntu, crAct) : CounterflowEffectiveness(ntu, crAct);
            return new MacroBoxResult(eff, ana, ntu, crAct, heat.EnergyBalanceErrorPct, sh.QM3h, sc.QM3h, g.Count);
        }

        // =============================================================================================================
        // Coupled energy solve
        // =============================================================================================================

        public static MacroHeatSolution SolveHeat(MacroProblem pb, FlowSystemHandle h, MacroFlowSolution sh, FlowSystemHandle c, MacroFlowSolution sc, MacroSolverOptions opts)
            => SolveHeat(pb, h.System, sh, c.System, sc, opts);

        internal static MacroHeatSolution SolveHeat(MacroProblem pb, FlowSystem fh, MacroFlowSolution sh, FlowSystem fc, MacroFlowSolution sc, MacroSolverOptions opts)
        {
            MacroGrid g = pb.Grid;
            int nh = fh.N, nc = fc.N, n = nh + nc;
            double rcpH = pb.Hot.Rho * MacroAir.Cp, rcpC = pb.Cold.Rho * MacroAir.Cp;
            const int slots = 8;
            var col = new int[n * slots];
            var val = new double[n * slots];
            var cnt = new int[n];
            var rhs = new double[n];
            double cond = MacroAir.KAir * Math.Max(0, opts.AirConductionFactor);

            void Rows(FlowSystem fs, MacroFlowSolution s, MacroFluid fl, double rcp, int offset, double thetaIn, FlowSystem other, int otherOffset)
            {
                Parallel.For(0, fs.N, u =>
                {
                    int row = offset + u, cell = fs.Cell[u];
                    int b0 = row * slots, m = 1;
                    double diag = 0;
                    for (int a = 0; a < 3; a++)
                    {
                        double area = g.FaceArea(a), hh = g.H(a);
                        for (int side = -1; side <= 1; side += 2)
                        {
                            int v = fs.Nb(u, a, side);
                            if (v < 0) continue;
                            double fOut = side > 0 ? s.FacePlus[u * 3 + a] : -s.FacePlus[v * 3 + a];
                            double coef = 0;
                            if (fOut > 0) diag += rcp * fOut; else coef += rcp * fOut; // inflow: −ρcp|F|·T_v
                            if (cond > 0)
                            {
                                double gt = cond * Math.Min(fl.Eps[cell], fl.Eps[fs.Cell[v]]) * area / hh;
                                diag += gt; coef -= gt;
                            }
                            if (coef != 0) { col[b0 + m] = offset + v; val[b0 + m] = coef; m++; }
                        }
                    }
                    foreach (int bi in fs.BoundaryOf(u))
                    {
                        double fo = s.BoundaryOut[bi];
                        if (fo > 0) diag += rcp * fo; else rhs[row] += rcp * -fo * thetaIn;
                    }
                    int oc = other.UnknownOf(cell);
                    double ua = pb.UA[cell];
                    if (oc >= 0 && ua > 0) { diag += ua; col[b0 + m] = otherOffset + oc; val[b0 + m] = -ua; m++; }
                    if (!(diag > 1e-14)) { diag = 1; rhs[row] = 0.5; m = 1; }
                    col[b0] = row; val[b0] = diag; cnt[row] = m;
                });
            }
            Rows(fh, sh, pb.Hot, rcpH, 0, 1.0, fc, nh);
            Rows(fc, sc, pb.Cold, rcpC, nh, 0.0, fh, 0);

            // compact CSR
            var rowPtr = new int[n + 1];
            for (int i = 0; i < n; i++) rowPtr[i + 1] = rowPtr[i] + cnt[i];
            var cols = new int[rowPtr[n]];
            var vals = new double[rowPtr[n]];
            var dinv = new double[n];
            Parallel.For(0, n, i =>
            {
                Array.Copy(col, i * slots, cols, rowPtr[i], cnt[i]);
                Array.Copy(val, i * slots, vals, rowPtr[i], cnt[i]);
                dinv[i] = 1.0 / val[i * slots];
            });
            var x = new double[n];
            for (int i = 0; i < nh; i++) x[i] = 1.0;
            (int iters, double res) = LinearAlgebra.BiCgStab(rowPtr, cols, vals, dinv, rhs, x, opts.BiCgStabTolerance, opts.BiCgStabMaxIterations);

            double Energy(FlowSystem fs, MacroFlowSolution s, double rcp, int offset, double thetaIn, out double outFlow, out double outTheta)
            {
                double inE = 0, outE = 0, of = 0;
                for (int bi = 0; bi < fs.BoundaryCount; bi++)
                {
                    double fo = s.BoundaryOut[bi];
                    double th = x[offset + fs.BoundaryUnknown(bi)];
                    if (fo > 0) { outE += rcp * fo * th; of += fo; } else inE += rcp * -fo * thetaIn;
                }
                outFlow = of;
                outTheta = of > 0 ? outE / (rcp * of) : thetaIn;
                return (inE - outE) * DeltaTRef;
            }
            double qh = Energy(fh, sh, rcpH, 0, 1.0, out double ofh, out double thh);
            double qc = -Energy(fc, sc, rcpC, nh, 0.0, out double ofc, out double thc);
            double eb = Math.Max(Math.Abs(qh), Math.Abs(qc)) > 1e-12 ? 100.0 * Math.Abs(qh - qc) / Math.Max(Math.Abs(qh), Math.Abs(qc)) : 0;
            return new MacroHeatSolution
            {
                ThetaHot = x[..nh],
                ThetaCold = x[nh..],
                HotHeatLossW = qh,
                ColdHeatGainW = qc,
                EnergyBalanceErrorPct = eb,
                HeatRecoveryCold = sc.QIn > 0 ? thc : 0,
                HeatRecoveryHot = sh.QIn > 0 ? 1.0 - thh : 0,
                CapacityHotWPerK = rcpH * sh.QIn,
                CapacityColdWPerK = rcpC * sc.QIn,
                Iterations = iters,
                RelativeResidual = res
            };
        }

        private static MacroFeedbackGrid Feedback(MacroProblem pb, FlowSystem fh, MacroFlowSolution sh, FlowSystem fc, MacroFlowSolution sc, MacroHeatSolution heat)
        {
            MacroGrid g = pb.Grid;
            int n = g.Count;
            var th = new float[n]; var tc = new float[n]; var vh = new float[n]; var vc = new float[n]; var q = new float[n]; var z = new byte[n];
            Array.Fill(th, float.NaN); Array.Fill(tc, float.NaN); Array.Fill(vh, float.NaN); Array.Fill(vc, float.NaN);
            for (int u = 0; u < fh.N; u++) { int c = fh.Cell[u]; th[c] = (float)(MacroAir.ColdInletK + DeltaTRef * heat.ThetaHot[u]); vh[c] = (float)sh.Speed[u]; z[c] |= 1; }
            for (int u = 0; u < fc.N; u++) { int c = fc.Cell[u]; tc[c] = (float)(MacroAir.ColdInletK + DeltaTRef * heat.ThetaCold[u]); vc[c] = (float)sc.Speed[u]; z[c] |= 2; }
            for (int c = 0; c < n; c++)
                q[c] = z[c] == 3 ? (float)(pb.UA[c] * (th[c] - tc[c]) / g.CellVolume) : 0f;
            Vector3 s = g.SizeMm;
            return new MacroFeedbackGrid
            {
                Nx = g.Nx, Ny = g.Ny, Nz = g.Nz,
                OriginMm = new[] { g.OriginMm.X, g.OriginMm.Y, g.OriginMm.Z },
                SpacingMm = new[] { s.X, s.Y, s.Z },
                HotTempK = th, ColdTempK = tc, HotSpeedMs = vh, ColdSpeedMs = vc, HeatWPerM3 = q, Zone = z
            };
        }
    }

    /// <summary>Opaque handle to a flow system (for advanced callers of <see cref="TwoFluidMacroSolver.SolveHeat(MacroProblem, FlowSystemHandle, MacroFlowSolution, FlowSystemHandle, MacroFlowSolution, MacroSolverOptions)"/>).</summary>
    public sealed class FlowSystemHandle
    {
        internal FlowSystemHandle(FlowSystem s) => System = s;
        internal FlowSystem System { get; }
        public int Unknowns => System.N;
        public MacroFlowSolution Solve(double deltaPPa, int picardIterations = 5) => System.Solve(deltaPPa, null, picardIterations);
        public static FlowSystemHandle Create(MacroProblem pb, bool hot, MacroSolverOptions? opts = null)
            => new(new FlowSystem(pb, hot ? pb.Hot : pb.Cold, opts ?? MacroSolverOptions.Default));
    }

    /// <summary>
    /// Darcy–Forchheimer pressure system of one fluid: unknowns = active cells reachable from a Dirichlet face through
    /// positive-permeability links; half-cell resistances R = (h/2)/A·(μ/K + ρ·C·|u|) in series per face.
    /// </summary>
    internal sealed class FlowSystem
    {
        private readonly MacroProblem _pb;
        private readonly MacroFluid _f;
        private readonly MacroSolverOptions _o;
        private readonly int[] _unknownOf;
        private readonly int[] _nb;          // N·6: (axis, side −1 → 0 / +1 → 1)
        private readonly double[] _rv, _ri;  // N·3 half-cell resistances (viscous, inertial per |u|)
        private readonly int[] _bU, _bA, _bS;
        private readonly double[] _bF;
        private readonly List<int>[] _bOf;
        private double[] _speed;

        public FlowSystem(MacroProblem pb, MacroFluid f, MacroSolverOptions o)
        {
            _pb = pb; _f = f; _o = o;
            MacroGrid g = pb.Grid;
            int n = g.Count;
            bool Cand(int c) => f.Active[c] && (f.Kx[c] > 0 || f.Ky[c] > 0 || f.Kz[c] > 0);
            // reachability from the Dirichlet faces
            var reach = new bool[n];
            var queue = new Queue<int>();
            foreach (MacroBoundaryFace b in f.Boundary)
                if (Cand(b.Cell) && f.K(b.Axis, b.Cell) > 0 && !reach[b.Cell]) { reach[b.Cell] = true; queue.Enqueue(b.Cell); }
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                for (int a = 0; a < 3; a++)
                    for (int s = -1; s <= 1; s += 2)
                    {
                        int v = g.Neighbor(c, a, s);
                        if (v < 0 || reach[v] || !Cand(v) || !(f.K(a, c) > 0 && f.K(a, v) > 0)) continue;
                        reach[v] = true; queue.Enqueue(v);
                    }
            }
            _unknownOf = new int[n];
            var cells = new List<int>();
            for (int c = 0; c < n; c++)
            {
                _unknownOf[c] = reach[c] ? cells.Count : -1;
                if (reach[c]) cells.Add(c);
            }
            Cell = cells.ToArray();
            N = Cell.Length;
            _nb = new int[N * 6];
            _rv = new double[N * 3];
            _ri = new double[N * 3];
            double mu = MacroAir.Mu;
            for (int u = 0; u < N; u++)
            {
                int c = Cell[u];
                for (int a = 0; a < 3; a++)
                {
                    for (int s = 0; s < 2; s++)
                    {
                        int v = g.Neighbor(c, a, s == 0 ? -1 : 1);
                        _nb[u * 6 + 2 * a + s] = v >= 0 ? _unknownOf[v] : -1;
                    }
                    double half = 0.5 * g.H(a) / g.FaceArea(a), k = f.K(a, c);
                    _rv[u * 3 + a] = k > 0 ? half * mu / k : 1e30;
                    _ri[u * 3 + a] = o.DisableForchheimer ? 0 : half * f.Rho * f.C(a, c);
                }
            }
            var bl = f.Boundary.Where(b => _unknownOf[b.Cell] >= 0 && f.K(b.Axis, b.Cell) > 0).ToArray();
            _bU = bl.Select(b => _unknownOf[b.Cell]).ToArray();
            _bA = bl.Select(b => b.Axis).ToArray();
            _bS = bl.Select(b => b.Side).ToArray();
            _bF = bl.Select(b => b.PressureFactor).ToArray();
            _bOf = new List<int>[N];
            for (int bi = 0; bi < _bU.Length; bi++) (_bOf[_bU[bi]] ??= new List<int>()).Add(bi);
            _speed = new double[N];
        }

        public int N { get; }
        public int[] Cell { get; }
        public int BoundaryCount => _bU.Length;
        public int BoundaryUnknown(int bi) => _bU[bi];
        public int UnknownOf(int cell) => _unknownOf[cell];
        private static readonly int[] NoFaces = Array.Empty<int>();
        public IReadOnlyList<int> BoundaryOf(int u) => (IReadOnlyList<int>?)_bOf[u] ?? NoFaces;
        public int Nb(int u, int axis, int side) => _nb[u * 6 + 2 * axis + (side > 0 ? 1 : 0)];

        public MacroFlowSolution Solve(double deltaP, double[]? warm, int picard)
        {
            MacroGrid g = _pb.Grid;
            int n = N, nbnd = _bU.Length;
            var p = warm != null && warm.Length == n ? (double[])warm.Clone() : new double[n];
            var gp = new double[n * 3];
            var gb = new double[nbnd];
            var diag = new double[n];
            var b = new double[n];
            var flux = new double[n * 3];
            var bout = new double[nbnd];
            var speedNew = new double[n];
            int pcgTotal = 0, it;
            bool forch = !_o.DisableForchheimer && picard > 1;
            int iters = forch ? Math.Max(1, picard) : 1;
            double qPrev = double.NaN, qIn = 0, qOut = 0, visc = 0, inert = 0;
            if (deltaP == 0) Array.Clear(_speed);
            for (it = 0; it < iters; it++)
            {
                double[] sp = _speed;
                Parallel.For(0, n, u =>
                {
                    for (int a = 0; a < 3; a++)
                    {
                        int v = _nb[u * 6 + 2 * a + 1];
                        double gg = 0;
                        if (v >= 0)
                        {
                            double r = _rv[u * 3 + a] + _ri[u * 3 + a] * sp[u] + _rv[v * 3 + a] + _ri[v * 3 + a] * sp[v];
                            gg = r < 1e29 ? 1.0 / r : 0;
                        }
                        gp[u * 3 + a] = gg;
                    }
                });
                Array.Clear(b);
                for (int bi = 0; bi < nbnd; bi++)
                {
                    int u = _bU[bi], a = _bA[bi];
                    double r = _rv[u * 3 + a] + _ri[u * 3 + a] * sp[u];
                    gb[bi] = r < 1e29 ? 1.0 / r : 0;
                    b[u] += gb[bi] * _bF[bi] * deltaP;
                }
                Parallel.For(0, n, u =>
                {
                    double d = 0;
                    for (int a = 0; a < 3; a++)
                    {
                        d += gp[u * 3 + a];
                        int w = _nb[u * 6 + 2 * a];
                        if (w >= 0) d += gp[w * 3 + a];
                    }
                    diag[u] = d;
                });
                for (int bi = 0; bi < nbnd; bi++) diag[_bU[bi]] += gb[bi];

                pcgTotal += LinearAlgebra.Pcg(n, _nb, gp, diag, b, p, _o.PcgTolerance, _o.PcgMaxIterations);

                // fluxes, speeds, dissipation
                Parallel.For(0, n, u =>
                {
                    for (int a = 0; a < 3; a++)
                    {
                        int v = _nb[u * 6 + 2 * a + 1];
                        flux[u * 3 + a] = v >= 0 ? gp[u * 3 + a] * (p[u] - p[v]) : 0;
                    }
                });
                qIn = 0; qOut = 0;
                var bFluxPlus = new double[n * 3]; // boundary flux in +axis direction, per unknown/axis (accumulated)
                for (int bi = 0; bi < nbnd; bi++)
                {
                    int u = _bU[bi];
                    double fo = gb[bi] * (p[u] - _bF[bi] * deltaP);
                    bout[bi] = fo;
                    if (fo > 0) qOut += fo; else qIn -= fo;
                    bFluxPlus[u * 3 + _bA[bi]] += _bS[bi] * fo;
                }
                Parallel.For(0, n, u =>
                {
                    double s2 = 0;
                    for (int a = 0; a < 3; a++)
                    {
                        int w = _nb[u * 6 + 2 * a];
                        double fsum = flux[u * 3 + a] + (w >= 0 ? flux[w * 3 + a] : 0) + bFluxPlus[u * 3 + a];
                        double vel = 0.5 * fsum / g.FaceArea(a);
                        s2 += vel * vel;
                    }
                    speedNew[u] = Math.Sqrt(s2);
                });
                // exact dissipation split at the solved state (Tellegen: Δp·Q_in = Σ F²·R)
                visc = 0; inert = 0;
                for (int u = 0; u < n; u++)
                    for (int a = 0; a < 3; a++)
                    {
                        int v = _nb[u * 6 + 2 * a + 1];
                        if (v < 0) continue;
                        double fl = flux[u * 3 + a];
                        if (fl == 0) continue;
                        double rv = _rv[u * 3 + a] + _rv[v * 3 + a], ri = _ri[u * 3 + a] * sp[u] + _ri[v * 3 + a] * sp[v];
                        double rt = rv + ri;
                        if (rt >= 1e29) continue;
                        visc += fl * fl * rv; inert += fl * fl * ri;
                    }
                for (int bi = 0; bi < nbnd; bi++)
                {
                    int u = _bU[bi], a = _bA[bi];
                    double fo = bout[bi];
                    visc += fo * fo * _rv[u * 3 + a];
                    inert += fo * fo * _ri[u * 3 + a] * sp[u];
                }
                // Picard update of |u| (geometric relaxation for the quadratic law)
                bool last = it == iters - 1;
                double change = double.IsNaN(qPrev) ? 1 : Math.Abs(qIn - qPrev) / Math.Max(1e-30, qIn);
                qPrev = qIn;
                var next = new double[n];
                for (int u = 0; u < n; u++)
                    next[u] = sp[u] > 0 && speedNew[u] > 0 ? Math.Sqrt(sp[u] * speedNew[u]) : speedNew[u];
                if (!last && forch && it > 0 && change < 2e-3) { _speed = next; it++; break; }
                if (!last) _speed = next;
                else _speed = next; // keep for warm starts
            }
            // the reported power split is consistent with the last assembled system; normalise to Δp·Q exactly
            double total = visc + inert, target = deltaP * qIn;
            if (total > 0 && target > 0) { double f = target / total; visc *= f; inert *= f; }
            return new MacroFlowSolution
            {
                DeltaPPa = deltaP, QIn = qIn, QOut = qOut, ViscousPowerW = visc, InertialPowerW = inert,
                PcgIterations = pcgTotal, PicardIterations = it, Pressure = p, FacePlus = flux, BoundaryOut = bout,
                Speed = speedNew
            };
        }
    }

    /// <summary>Jacobi-preconditioned CG (7-point stencil) and BiCGStab (CSR).</summary>
    internal static class LinearAlgebra
    {
        private const int ParallelThreshold = 16384;

        private static void For(int n, Action<int, int> body)
        {
            if (n < ParallelThreshold) { body(0, n); return; }
            int chunks = Math.Min(64, Environment.ProcessorCount * 4);
            int size = (n + chunks - 1) / chunks;
            Parallel.For(0, chunks, c => { int s = c * size, e = Math.Min(n, s + size); if (s < e) body(s, e); });
        }

        private static double Dot(double[] a, double[] b, int n)
        {
            if (n < ParallelThreshold) { double s = 0; for (int i = 0; i < n; i++) s += a[i] * b[i]; return s; }
            int chunks = Math.Min(64, Environment.ProcessorCount * 4);
            int size = (n + chunks - 1) / chunks;
            var part = new double[chunks];
            Parallel.For(0, chunks, c =>
            {
                int s0 = c * size, e = Math.Min(n, s0 + size);
                double s = 0;
                for (int i = s0; i < e; i++) s += a[i] * b[i];
                part[c] = s;
            });
            double t = 0;
            foreach (double v in part) t += v; // fixed order → deterministic
            return t;
        }

        private static void Stencil(int n, int[] nb, double[] gp, double[] diag, double[] x, double[] y)
        {
            For(n, (s, e) =>
            {
                for (int u = s; u < e; u++)
                {
                    double acc = diag[u] * x[u];
                    for (int a = 0; a < 3; a++)
                    {
                        int v = nb[u * 6 + 2 * a + 1];
                        if (v >= 0) acc -= gp[u * 3 + a] * x[v];
                        int w = nb[u * 6 + 2 * a];
                        if (w >= 0) acc -= gp[w * 3 + a] * x[w];
                    }
                    y[u] = acc;
                }
            });
        }

        /// <summary>Jacobi PCG on the symmetric conductance stencil; returns the iteration count.</summary>
        public static int Pcg(int n, int[] nb, double[] gp, double[] diag, double[] b, double[] x, double tol, int maxIt)
        {
            if (n == 0) return 0;
            var r = new double[n]; var z = new double[n]; var p = new double[n]; var ap = new double[n];
            Stencil(n, nb, gp, diag, x, ap);
            For(n, (s, e) => { for (int i = s; i < e; i++) { r[i] = b[i] - ap[i]; z[i] = diag[i] > 0 ? r[i] / diag[i] : 0; p[i] = z[i]; } });
            double bn = Math.Sqrt(Dot(b, b, n));
            if (bn == 0) { Array.Clear(x); return 0; }
            double rz = Dot(r, z, n);
            int it;
            for (it = 0; it < maxIt; it++)
            {
                if (Math.Sqrt(Dot(r, r, n)) <= tol * bn) break;
                Stencil(n, nb, gp, diag, p, ap);
                double pap = Dot(p, ap, n);
                if (!(pap > 0)) break;
                double alpha = rz / pap;
                For(n, (s, e) => { for (int i = s; i < e; i++) { x[i] += alpha * p[i]; r[i] -= alpha * ap[i]; z[i] = diag[i] > 0 ? r[i] / diag[i] : 0; } });
                double rzn = Dot(r, z, n);
                double beta = rzn / rz;
                rz = rzn;
                For(n, (s, e) => { for (int i = s; i < e; i++) p[i] = z[i] + beta * p[i]; });
            }
            return it;
        }

        private static void Csr(int[] rp, int[] ci, double[] v, double[] x, double[] y, int n)
        {
            For(n, (s, e) =>
            {
                for (int i = s; i < e; i++)
                {
                    double acc = 0;
                    for (int k = rp[i]; k < rp[i + 1]; k++) acc += v[k] * x[ci[k]];
                    y[i] = acc;
                }
            });
        }

        /// <summary>Jacobi-preconditioned BiCGStab (with restart on breakdown); returns (iterations, relative residual).</summary>
        public static (int Iterations, double Residual) BiCgStab(int[] rp, int[] ci, double[] v, double[] dinv, double[] b, double[] x, double tol, int maxIt)
        {
            int n = b.Length;
            if (n == 0) return (0, 0);
            var r = new double[n]; var r0 = new double[n]; var p = new double[n]; var vv = new double[n];
            var y = new double[n]; var s = new double[n]; var z = new double[n]; var t = new double[n];
            Csr(rp, ci, v, x, t, n);
            For(n, (a, e) => { for (int i = a; i < e; i++) { r[i] = b[i] - t[i]; r0[i] = r[i]; } });
            double bn = Math.Sqrt(Dot(b, b, n));
            if (bn == 0) bn = 1;
            double rho = 1, alpha = 1, omega = 1;
            double res = Math.Sqrt(Dot(r, r, n)) / bn;
            int it;
            for (it = 0; it < maxIt && res > tol; it++)
            {
                double rhoN = Dot(r0, r, n);
                if (Math.Abs(rhoN) < 1e-300)
                {
                    Array.Copy(r, r0, n); Array.Clear(p); Array.Clear(vv); rho = alpha = omega = 1;
                    rhoN = Dot(r0, r, n);
                    if (Math.Abs(rhoN) < 1e-300) break;
                }
                double beta = rhoN / rho * (alpha / omega);
                rho = rhoN;
                double bb = beta, om = omega;
                For(n, (a, e) => { for (int i = a; i < e; i++) { p[i] = r[i] + bb * (p[i] - om * vv[i]); y[i] = dinv[i] * p[i]; } });
                Csr(rp, ci, v, y, vv, n);
                double r0v = Dot(r0, vv, n);
                if (Math.Abs(r0v) < 1e-300) { Array.Copy(r, r0, n); Array.Clear(p); Array.Clear(vv); rho = alpha = omega = 1; continue; }
                alpha = rho / r0v;
                double al = alpha;
                For(n, (a, e) => { for (int i = a; i < e; i++) { s[i] = r[i] - al * vv[i]; z[i] = dinv[i] * s[i]; } });
                double sn = Math.Sqrt(Dot(s, s, n)) / bn;
                if (sn <= tol)
                {
                    For(n, (a, e) => { for (int i = a; i < e; i++) x[i] += al * y[i]; });
                    res = sn; it++;
                    break;
                }
                Csr(rp, ci, v, z, t, n);
                double tt = Dot(t, t, n);
                omega = tt > 0 ? Dot(t, s, n) / tt : 0;
                double w = omega;
                For(n, (a, e) => { for (int i = a; i < e; i++) { x[i] += al * y[i] + w * z[i]; r[i] = s[i] - w * t[i]; } });
                res = Math.Sqrt(Dot(r, r, n)) / bn;
                if (omega == 0) { Array.Copy(r, r0, n); Array.Clear(p); Array.Clear(vv); rho = alpha = omega = 1; }
            }
            // true residual
            Csr(rp, ci, v, x, t, n);
            double tr = 0;
            for (int i = 0; i < n; i++) { double d = b[i] - t[i]; tr += d * d; }
            return (it, Math.Sqrt(tr) / bn);
        }
    }
}
