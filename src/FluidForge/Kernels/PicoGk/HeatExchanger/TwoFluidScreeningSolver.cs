using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>Options of the coarse 3D two-fluid screening solver (O6). Neutral defaults (air-like fluid, plastic wall).</summary>
    public sealed record TwoFluidScreeningOptions
    {
        /// <summary>Axis cell limit of the automatic sizing (ignored when <see cref="TargetCellSizeMm"/> &gt; 0).</summary>
        public int MaxCellsPerAxis { get; init; } = 96;
        /// <summary>Hard cell budget; the cell size is enlarged until it is met (also for <see cref="TargetCellSizeMm"/>).</summary>
        public int MaxTotalCells { get; init; } = 250_000;
        /// <summary>Lower bound of the automatic cell size [mm].</summary>
        public float MinCellSizeMm { get; init; } = 0.5f;
        /// <summary>
        /// Explicit cell size [mm]; 0 = automatic from <see cref="MaxCellsPerAxis"/> / <see cref="MaxTotalCells"/> / <see cref="MinCellSizeMm"/>.
        /// Used directly as long as the grid stays within <see cref="MaxTotalCells"/>, otherwise enlarged until it does.
        /// </summary>
        public float TargetCellSizeMm { get; init; } = 0f;
        public float HotVolumeFlowM3S { get; init; } = 1e-3f;
        public float ColdVolumeFlowM3S { get; init; } = 1e-3f;
        public float HotInletTempK { get; init; } = 300f;
        public float ColdInletTempK { get; init; } = 280f;
        public float FluidDensityKgM3 { get; init; } = 1.2f;
        public float FluidViscosityPaS { get; init; } = 1.8e-5f;
        public float FluidConductivityWmK { get; init; } = 0.025f;
        public float FluidSpecificHeatJkgK { get; init; } = 1005f;
        public float SolidConductivityWmK { get; init; } = 0.23f;
        /// <summary>
        /// Wall-to-bulk Nusselt number referred to the hydraulic diameter of a plate gap, D_h = 2·w (w = local channel width):
        /// h = Nu·k / max(2·w, dx). Default 7.54 = fully developed laminar flow between parallel plates, constant wall temperature.
        /// </summary>
        public float NusseltNumber { get; init; } = 7.54f;
        /// <summary>
        /// Multiplier of the fluid conductance between same-fluid neighbours transverse to the local flow direction.
        /// The Nusselt film already models wall-to-bulk resistance, so each cross-section is lumped (well mixed) by a
        /// large transverse conductance. It is weighted by (1 − cos²) of the flow direction, so no axial conduction is added.
        /// </summary>
        public float TransverseMixingFactor { get; init; } = 10f;
        /// <summary>Maximum number of solid cells between a hot and a cold cell that still couple thermally.</summary>
        public int MaxSolidCellsBetween { get; init; } = 2;
        public int MaxPressureIterations { get; init; } = 400;
        /// <summary>BiCGStab iteration cap of the temperature solve (relative residual target 1e-9).</summary>
        public int MaxThermalIterations { get; init; } = 400;
        public float ConvergenceTol { get; init; } = 1e-4f;

        public void Validate()
        {
            if (MaxCellsPerAxis < 2) throw new ArgumentException("MaxCellsPerAxis must be >= 2.");
            if (MaxTotalCells < 8) throw new ArgumentException("MaxTotalCells must be >= 8.");
            if (MaxPressureIterations < 1 || MaxThermalIterations < 1) throw new ArgumentException("Iteration limits must be >= 1.");
            if (MaxSolidCellsBetween < 0) throw new ArgumentException("MaxSolidCellsBetween must be >= 0.");
            foreach ((float v, string name) in new[]
            {
                (MinCellSizeMm, nameof(MinCellSizeMm)), (HotVolumeFlowM3S, nameof(HotVolumeFlowM3S)), (ColdVolumeFlowM3S, nameof(ColdVolumeFlowM3S)),
                (FluidDensityKgM3, nameof(FluidDensityKgM3)), (FluidViscosityPaS, nameof(FluidViscosityPaS)),
                (FluidConductivityWmK, nameof(FluidConductivityWmK)), (FluidSpecificHeatJkgK, nameof(FluidSpecificHeatJkgK)),
                (SolidConductivityWmK, nameof(SolidConductivityWmK)), (NusseltNumber, nameof(NusseltNumber)), (ConvergenceTol, nameof(ConvergenceTol))
            })
                if (!(v > 0f) || !float.IsFinite(v)) throw new ArgumentException($"{name} must be finite and > 0.");
            if (!(TargetCellSizeMm >= 0f) || !float.IsFinite(TargetCellSizeMm)) throw new ArgumentException("TargetCellSizeMm must be finite and >= 0.");
            if (!(TransverseMixingFactor >= 0f) || !float.IsFinite(TransverseMixingFactor)) throw new ArgumentException("TransverseMixingFactor must be finite and >= 0.");
            if (!float.IsFinite(HotInletTempK) || !float.IsFinite(ColdInletTempK) || HotInletTempK <= 0f || ColdInletTempK <= 0f)
                throw new ArgumentException("Inlet temperatures must be finite and > 0 K.");
        }
    }

    /// <summary>
    /// Result of <see cref="TwoFluidScreeningSolver"/>. Always graded <c>Exploration</c> (ranking only).
    /// Cell arrays use index <c>(k·Ny + j)·Nx + i</c>; cell centres are <c>BoundsMin + (i+½, j+½, k+½)·CellSizeMm</c>.
    /// A blocked fluid (no inlet→outlet path) reports <c>Connected = false</c> and an infinite pressure drop.
    /// </summary>
    public sealed record TwoFluidScreeningResult
    {
        public string ResultGrade { get; init; } = TwoFluidScreeningSolver.ExplorationGrade;
        public bool HotConnected { get; init; }
        public bool ColdConnected { get; init; }
        public float HotPressureDropPa { get; init; }
        public float ColdPressureDropPa { get; init; }
        public float MaxPressureDropPa { get; init; }
        public float HeatRecoveryCold { get; init; }
        public float HeatRecoveryHot { get; init; }
        public float HotOutletTempK { get; init; }
        public float ColdOutletTempK { get; init; }
        public float TotalHeatTransferW { get; init; }
        public float EnergyBalanceErrorPct { get; init; }
        /// <summary>
        /// True only if both fluids are connected, the temperature solve converged (or was not needed: no coupling),
        /// both outlet temperatures are finite and within [min(T_in) − 0.5 K, max(T_in) + 0.5 K], and the energy-balance
        /// error is finite and ≤ 5 %. False for a blocked fluid or a non-converged / unphysical thermal solution.
        /// </summary>
        public bool ThermalConverged { get; init; } = false;
        public int PressureIterationsHot { get; init; }
        public int PressureIterationsCold { get; init; }
        public int ThermalIterations { get; init; }
        public double RuntimeMs { get; init; }

        public int Nx { get; init; }
        public int Ny { get; init; }
        public int Nz { get; init; }
        public Vector3 BoundsMin { get; init; }
        public Vector3 BoundsMax { get; init; }
        public float CellSizeMm { get; init; }

        /// <summary>Cell-averaged hot-fluid speed [m/s] (0 outside hot cells).</summary>
        public float[] CellSpeedHotMs { get; init; } = Array.Empty<float>();
        /// <summary>Cell-averaged cold-fluid speed [m/s] (0 outside cold cells).</summary>
        public float[] CellSpeedColdMs { get; init; } = Array.Empty<float>();
        /// <summary>Heat flux hot→cold through the cell's coupled walls [W/m², per cell face area]; positive on both sides.</summary>
        public float[] CellHeatFluxWm2 { get; init; } = Array.Empty<float>();
        /// <summary>1 = hot, −1 = cold, 0 = solid / outside.</summary>
        public sbyte[] CellLabel { get; init; } = Array.Empty<sbyte>();

        public Vector3 CellCenter(int i, int j, int k) => BoundsMin + CellSizeMm * new Vector3(i + 0.5f, j + 0.5f, k + 0.5f);

        /// <summary>Nearest cell index of <paramref name="p"/> or −1 outside the grid (pure read, thread-safe).</summary>
        public int CellIndex(Vector3 p)
        {
            if (CellSizeMm <= 0f || Nx <= 0) return -1;
            Vector3 r = (p - BoundsMin) / CellSizeMm;
            if (!(r.X >= 0f && r.Y >= 0f && r.Z >= 0f)) return -1;
            int i = (int)MathF.Floor(r.X), j = (int)MathF.Floor(r.Y), k = (int)MathF.Floor(r.Z);
            if (i >= Nx || j >= Ny || k >= Nz) return -1;
            return (k * Ny + j) * Nx + i;
        }

        public int SampleLabel(Vector3 p) { int idx = CellIndex(p); return idx < 0 ? 0 : CellLabel[idx]; }

        /// <summary>Speed of the fluid occupying the nearest cell [m/s] (0 in solid / outside).</summary>
        public float SampleSpeed(Vector3 p)
        {
            int idx = CellIndex(p);
            if (idx < 0) return 0f;
            return CellLabel[idx] switch { 1 => CellSpeedHotMs[idx], -1 => CellSpeedColdMs[idx], _ => 0f };
        }

        public float SampleHeatFlux(Vector3 p) { int idx = CellIndex(p); return idx < 0 ? 0f : CellHeatFluxWm2[idx]; }
    }

    /// <summary>
    /// O6: fast coarse 3D screening of an arbitrary <see cref="TwoFluidFieldSpec"/> (any port layout, any flow arrangement,
    /// no constant cross-section assumed). Flow: local-gap Poiseuille conductances (w = local thickness from an exact 3D EDT)
    /// solved per fluid as a linear Laplace problem with Jacobi-PCG, scaled to the target volume flow. Heat: implicit upwind
    /// energy balance per fluid cell with wall coupling UA = A / (1/h_h + t/k_s + 1/h_c), solved by symmetric Gauss-Seidel.
    /// Deterministic (purely sequential), no explicit time stepping. Results are ranking information only (Exploration).
    /// </summary>
    public static class TwoFluidScreeningSolver
    {
        public const string ExplorationGrade = "Exploration";

        private const sbyte Outside = 2, Hot = 1, Cold = -1, Solid = 0;

        public static TwoFluidScreeningResult Run(TwoFluidFieldSpec spec, TwoFluidScreeningOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(spec);
            spec.Validate();
            TwoFluidScreeningOptions o = options ?? new TwoFluidScreeningOptions();
            o.Validate();
            var sw = Stopwatch.StartNew();

            // ---------------- Grid ----------------
            Vector3 size = spec.BoundsMax - spec.BoundsMin;
            bool explicitSize = o.TargetCellSizeMm > 0f;
            float dx;
            if (explicitSize) dx = o.TargetCellSizeMm;
            else
            {
                dx = MathF.Max(o.MinCellSizeMm, MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / o.MaxCellsPerAxis);
                dx = MathF.Max(dx, MathF.Cbrt(size.X * size.Y * size.Z / o.MaxTotalCells));
            }
            int nx, ny, nz;
            while (true)
            {
                nx = Cells(size.X, dx); ny = Cells(size.Y, dx); nz = Cells(size.Z, dx);
                bool axisOk = explicitSize || (nx <= o.MaxCellsPerAxis && ny <= o.MaxCellsPerAxis && nz <= o.MaxCellsPerAxis);
                if ((long)nx * ny * nz <= o.MaxTotalCells && axisOk) break;
                dx *= 1.02f;
            }
            int n = nx * ny * nz, sxy = nx * ny;
            Vector3 origin = spec.BoundsMin;
            double dxm = dx * 1e-3, area = dxm * dxm;
            Vector3 Center(int idx) => origin + dx * new Vector3(idx % nx + 0.5f, idx / nx % ny + 0.5f, idx / sxy + 0.5f);

            // ---------------- Classification (as O1: shared TwoFluidFieldNormalization; normalised fields used as is) ----------------
            var label = new sbyte[n];
            var sdf = new float[n];
            float h = spec.GradientProbeStepMm > 0f ? spec.GradientProbeStepMm : 0.5f * dx;
            bool fieldNormalized = spec.IsFieldNormalized;
            for (int idx = 0; idx < n; idx++)
            {
                Vector3 c = Center(idx);
                float s = spec.DomainSdf(c);
                sdf[idx] = s;
                if (!(s <= 0f)) { label[idx] = Outside; continue; }
                float dNorm;
                if (fieldNormalized)
                {
                    float phi = spec.Field.Evaluate(c); // B1: already in mm, no second |∇ψ| division
                    dNorm = float.IsFinite(phi) ? phi : 0f;
                }
                else dNorm = TwoFluidFieldNormalization.DivideByGradient(spec.Field, c, h, spec.MinGradientMagnitude);
                float halfWall = 0.5f * WallMm(spec, c);
                label[idx] = !float.IsFinite(dNorm) ? Solid : dNorm > halfWall ? Hot : dNorm < -halfWall ? Cold : Solid;
            }

            // ---------------- Neighbour table (6 faces, same fluid only) ----------------
            // d: 0 −x, 1 +x, 2 −y, 3 +y, 4 −z, 5 +z
            var nb = new int[6 * n];
            for (int idx = 0; idx < n; idx++)
            {
                int i = idx % nx, j = idx / nx % ny, k = idx / sxy;
                for (int d = 0; d < 6; d++)
                {
                    int m = NeighbourIndex(i, j, k, d, nx, ny, nz);
                    nb[6 * idx + d] = m >= 0 && (label[idx] is Hot or Cold) && label[m] == label[idx] ? m : -1;
                }
            }

            // ---------------- Local channel width (exact EDT + local thickness), metres ----------------
            var width = new double[n];
            foreach (sbyte f in new[] { Hot, Cold })
            {
                var inside = new bool[n];
                for (int idx = 0; idx < n; idx++) inside[idx] = label[idx] == f;
                double[] r = LocalThicknessCells(inside, nx, ny, nz);
                for (int idx = 0; idx < n; idx++)
                    if (inside[idx]) width[idx] = Math.Max(0.5 * dxm, (2.0 * r[idx] - 0.5) * dxm); // −½ cell: EDT measures to the wall-cell centre
            }

            // ---------------- Flow per fluid ----------------
            var gFace = new double[6 * n];
            double mu = o.FluidViscosityPaS;
            for (int idx = 0; idx < n; idx++)
                for (int d = 0; d < 6; d++)
                {
                    int m = nb[6 * idx + d];
                    if (m < 0) continue;
                    double wEff = 0.5 * (width[idx] + width[m]);
                    gFace[6 * idx + d] = wEff * wEff * dxm / (12.0 * mu); // q_cell = w²/(12μ)·dx·Δp  [m³/s]
                }

            var flux = new double[6 * n];       // outgoing volume flux per face [m³/s]
            var bnd = new double[n];            // boundary inflow (> 0 inlet) / −outflow (< 0 outlet) [m³/s]
            var portDir = new Vector3[n];
            var active = new bool[n];
            FlowResult hotFlow = SolveFlow(spec, o, Hot, o.HotVolumeFlowM3S);
            FlowResult coldFlow = SolveFlow(spec, o, Cold, o.ColdVolumeFlowM3S);

            // Cell speeds
            var speedHot = new float[n];
            var speedCold = new float[n];
            for (int idx = 0; idx < n; idx++)
            {
                if (!active[idx]) continue;
                Vector3 v = new(
                    (float)(0.5 * (flux[6 * idx + 1] - flux[6 * idx + 0]) / area),
                    (float)(0.5 * (flux[6 * idx + 3] - flux[6 * idx + 2]) / area),
                    (float)(0.5 * (flux[6 * idx + 5] - flux[6 * idx + 4]) / area));
                if (bnd[idx] != 0.0) v += (float)(0.5 * bnd[idx] / area) * -portDir[idx];
                if (label[idx] == Hot) speedHot[idx] = v.Length(); else speedCold[idx] = v.Length();
            }

            // ---------------- Thermal coupling ----------------
            double kf = o.FluidConductivityWmK, ks = o.SolidConductivityWmK, nu = o.NusseltNumber;
            var pairHot = new List<int>(); var pairCold = new List<int>(); var pairUa = new List<double>();
            for (int idx = 0; idx < n; idx++)
            {
                if (label[idx] != Hot || !active[idx]) continue;
                int i = idx % nx, j = idx / nx % ny, k = idx / sxy;
                for (int d = 0; d < 6; d++)
                {
                    int ci = i, cj = j, ck = k;
                    for (int s = 1; s <= o.MaxSolidCellsBetween + 1; s++)
                    {
                        Step(ref ci, ref cj, ref ck, d);
                        if (ci < 0 || cj < 0 || ck < 0 || ci >= nx || cj >= ny || ck >= nz) break;
                        int m = (ck * ny + cj) * nx + ci;
                        if (label[m] == Solid) continue;
                        if (label[m] == Cold && active[m])
                        {
                            Vector3 mid = 0.5f * (Center(idx) + Center(m));
                            double tMm = Math.Max(WallMm(spec, mid), (s - 1) * dx);
                            // Nu refers to the plate-gap hydraulic diameter D_h = 2·w.
                            double hh = nu * kf / Math.Max(2.0 * width[idx], dxm), hc = nu * kf / Math.Max(2.0 * width[m], dxm);
                            pairHot.Add(idx); pairCold.Add(m);
                            pairUa.Add(area / (1.0 / hh + tMm * 1e-3 / ks + 1.0 / hc));
                        }
                        break;
                    }
                }
            }
            // CSR adjacency of the coupling pairs
            var cplStart = new int[n + 1];
            for (int p = 0; p < pairUa.Count; p++) { cplStart[pairHot[p] + 1]++; cplStart[pairCold[p] + 1]++; }
            for (int idx = 0; idx < n; idx++) cplStart[idx + 1] += cplStart[idx];
            var cplOther = new int[2 * pairUa.Count];
            var cplUa = new double[2 * pairUa.Count];
            var fill = new int[n];
            for (int p = 0; p < pairUa.Count; p++)
            {
                int a = pairHot[p], b = pairCold[p];
                int ia = cplStart[a] + fill[a]++; cplOther[ia] = b; cplUa[ia] = pairUa[p];
                int ib = cplStart[b] + fill[b]++; cplOther[ib] = a; cplUa[ib] = pairUa[p];
            }

            // Transverse mixing conductance (no axial conduction)
            var mix = new double[6 * n];
            double gMix = o.TransverseMixingFactor * kf * dxm;
            var vel = new Vector3[n];
            for (int idx = 0; idx < n; idx++)
                if (active[idx]) vel[idx] = DirVel(idx);
            Vector3 DirVel(int idx) => new(
                (float)(flux[6 * idx + 1] - flux[6 * idx + 0] - bnd[idx] * portDir[idx].X),
                (float)(flux[6 * idx + 3] - flux[6 * idx + 2] - bnd[idx] * portDir[idx].Y),
                (float)(flux[6 * idx + 5] - flux[6 * idx + 4] - bnd[idx] * portDir[idx].Z));
            for (int idx = 0; idx < n; idx++)
            {
                if (!active[idx]) continue;
                for (int d = 0; d < 6; d++)
                {
                    int m = nb[6 * idx + d];
                    if (m < 0 || !active[m]) continue;
                    Vector3 va = vel[idx] + vel[m];
                    float l2 = va.LengthSquared();
                    float comp = (d >> 1) switch { 0 => va.X, 1 => va.Y, _ => va.Z };
                    double cos2 = l2 > 0f ? comp * comp / l2 : 0.0;
                    mix[6 * idx + d] = gMix * (1.0 - cos2);
                }
            }

            // ---------------- Temperature: implicit upwind energy balance, A·T = b, Jacobi-BiCGStab ----------------
            // Row i (active fluid cell):
            //   (Σ_out ρcp·F + ρcp·Q_bnd,out + Σ G_mix + Σ UA)·T_i − Σ_in ρcp·|F|·T_nb − Σ G_mix·T_nb − Σ UA·T_other = ρcp·Q_bnd,in·T_in
            // flux[6a+d] > 0 = outflow a→m (diagonal); < 0 = inflow m→a (off-diagonal −ρcp|F|). flux is exactly antisymmetric
            // (same g from the commutative w_eff sum, negated Δp), so the upwind form conserves energy face by face.
            double rcp = o.FluidDensityKgM3 * o.FluidSpecificHeatJkgK;
            double tHin = o.HotInletTempK, tCin = o.ColdInletTempK, dTin = tHin - tCin;
            var T = new double[n];
            for (int idx = 0; idx < n; idx++) T[idx] = label[idx] == Hot ? tHin : label[idx] == Cold ? tCin : 0.0;

            var row = new int[n];
            int rows = 0;
            for (int idx = 0; idx < n; idx++) row[idx] = active[idx] ? rows++ : -1;
            var cell = new int[rows];
            for (int idx = 0; idx < n; idx++) if (row[idx] >= 0) cell[row[idx]] = idx;

            var aStart = new int[rows + 1];
            var aCol = new List<int>(rows * 8);
            var aVal = new List<double>(rows * 8);
            var aDiag = new double[rows];
            var rhsT = new double[rows];
            for (int r = 0; r < rows; r++)
            {
                int idx = cell[r], b6 = 6 * idx;
                double diag = 0.0;
                for (int d = 0; d < 6; d++)
                {
                    int m = nb[b6 + d];
                    if (m < 0 || !active[m]) continue;
                    double f = flux[b6 + d], gm = mix[b6 + d];
                    double off = -gm;
                    diag += gm;
                    if (f > 0.0) diag += f * rcp; else off += f * rcp; // f < 0: inflow → −ρcp|F| off-diagonal
                    if (off != 0.0) { aCol.Add(row[m]); aVal.Add(off); }
                }
                double bq = bnd[idx];
                if (bq > 0.0) rhsT[r] = bq * rcp * (label[idx] == Hot ? tHin : tCin);
                else if (bq < 0.0) diag += -bq * rcp;
                for (int c = cplStart[idx]; c < cplStart[idx + 1]; c++)
                {
                    diag += cplUa[c];
                    aCol.Add(row[cplOther[c]]); aVal.Add(-cplUa[c]);
                }
                if (!(diag > 0.0))
                {
                    // Isolated cell (no flow, no coupling): keep its inlet temperature.
                    aCol.RemoveRange(aStart[r], aCol.Count - aStart[r]);
                    aVal.RemoveRange(aStart[r], aVal.Count - aStart[r]);
                    diag = 1.0; rhsT[r] = T[idx];
                }
                aDiag[r] = diag;
                aStart[r + 1] = aCol.Count;
            }
            int[] colArr = aCol.ToArray();
            double[] valArr = aVal.ToArray();
            var x = new double[rows];
            for (int r = 0; r < rows; r++) x[r] = T[cell[r]];
            int thermalIters = 0;
            // pairUa.Count == 0 fast path: outlets = inlets, balance 0 → healthy. Otherwise: tolerance reached, or iteration
            // cap with a finite iterate that the physical checks (outlet bounds, energy balance ≤ 5 %) below must accept.
            bool solverHealthy = true;
            if (pairUa.Count > 0)
            {
                thermalIters = SolveBiCgStab(rows, aStart, colArr, valArr, aDiag, rhsT, x, o.MaxThermalIterations, 1e-9, out _, out bool solverFailed);
                solverHealthy = !solverFailed;
                for (int r = 0; r < rows; r++) T[cell[r]] = x[r];
            }

            // ---------------- Integral results ----------------
            double qHotIn = 0, qColdIn = 0, hotOutW = 0, hotOutT = 0, coldOutW = 0, coldOutT = 0;
            for (int idx = 0; idx < n; idx++)
            {
                if (!active[idx]) continue;
                double bq = bnd[idx];
                if (label[idx] == Hot) { if (bq > 0) qHotIn += bq; else if (bq < 0) { hotOutW += -bq; hotOutT += -bq * T[idx]; } }
                else { if (bq > 0) qColdIn += bq; else if (bq < 0) { coldOutW += -bq; coldOutT += -bq * T[idx]; } }
            }
            double tHout = hotOutW > 0 ? hotOutT / hotOutW : tHin;
            double tCout = coldOutW > 0 ? coldOutT / coldOutW : tCin;
            // Enthalpy-flux balance (exact even if Σ inflow ≠ Σ outflow within the pressure tolerance).
            double qHot = rcp * (qHotIn * tHin - hotOutT);
            double qCold = rcp * (coldOutT - qColdIn * tCin);
            var heatFlux = new float[n];
            double total = 0.0;
            for (int p = 0; p < pairUa.Count; p++)
            {
                double q = pairUa[p] * (T[pairHot[p]] - T[pairCold[p]]);
                total += q;
                heatFlux[pairHot[p]] += (float)(q / area);
                heatFlux[pairCold[p]] += (float)(q / area);
            }
            double scale = Math.Max(Math.Abs(qHot), Math.Abs(qCold));
            double balance = scale > 1e-12 ? 100.0 * Math.Abs(qHot - qCold) / scale : 0.0;
            bool dTok = Math.Abs(dTin) > 1e-9;

            var outLabel = new sbyte[n];
            for (int idx = 0; idx < n; idx++) outLabel[idx] = label[idx] is Hot or Cold ? label[idx] : (sbyte)0;
            float dpHot = hotFlow.Connected ? (float)hotFlow.DeltaP : float.PositiveInfinity;
            float dpCold = coldFlow.Connected ? (float)coldFlow.DeltaP : float.PositiveInfinity;
            sw.Stop();

            float hotOut = (float)tHout, coldOut = (float)tCout, ebPct = (float)balance;
            float tLo = MathF.Min(o.HotInletTempK, o.ColdInletTempK) - 0.5f;
            float tHi = MathF.Max(o.HotInletTempK, o.ColdInletTempK) + 0.5f;
            bool thermalConverged =
                hotFlow.Connected && coldFlow.Connected
                && solverHealthy
                && float.IsFinite(hotOut) && float.IsFinite(coldOut)
                && hotOut >= tLo && hotOut <= tHi && coldOut >= tLo && coldOut <= tHi
                && float.IsFinite(ebPct) && ebPct <= 5.0f;

            return new TwoFluidScreeningResult
            {
                ResultGrade = ExplorationGrade,
                HotConnected = hotFlow.Connected,
                ColdConnected = coldFlow.Connected,
                HotPressureDropPa = dpHot,
                ColdPressureDropPa = dpCold,
                MaxPressureDropPa = MathF.Max(dpHot, dpCold),
                HeatRecoveryCold = dTok ? (float)((tCout - tCin) / dTin) : 0f,
                HeatRecoveryHot = dTok ? (float)((tHin - tHout) / dTin) : 0f,
                HotOutletTempK = (float)tHout,
                ColdOutletTempK = (float)tCout,
                TotalHeatTransferW = (float)total,
                EnergyBalanceErrorPct = (float)balance,
                ThermalConverged = thermalConverged,
                PressureIterationsHot = hotFlow.Iterations,
                PressureIterationsCold = coldFlow.Iterations,
                ThermalIterations = thermalIters,
                RuntimeMs = sw.Elapsed.TotalMilliseconds,
                Nx = nx, Ny = ny, Nz = nz,
                BoundsMin = origin,
                BoundsMax = origin + dx * new Vector3(nx, ny, nz),
                CellSizeMm = dx,
                CellSpeedHotMs = speedHot,
                CellSpeedColdMs = speedCold,
                CellHeatFluxWm2 = heatFlux,
                CellLabel = outLabel
            };

            // ---------------- Local: flow solve for one fluid ----------------
            FlowResult SolveFlow(TwoFluidFieldSpec sp, TwoFluidScreeningOptions op, sbyte fluid, float targetQ)
            {
                string name = fluid == Hot ? TwoFluidPort.Hot : TwoFluidPort.Cold;
                var role = new sbyte[n]; // 1 inlet (p = 1), −1 outlet (p = 0)
                foreach (TwoFluidPort port in sp.Ports)
                {
                    if (port.Fluid != name) continue;
                    sbyte r = port.IsInlet ? (sbyte)1 : (sbyte)-1;
                    Vector3 outward = port.Outward.LengthSquared() > 1e-12f ? Vector3.Normalize(port.Outward) : Vector3.Zero;
                    bool any = false;
                    for (int idx = 0; idx < n; idx++)
                    {
                        if (label[idx] != fluid || MathF.Abs(sdf[idx]) > 1.5f * dx) continue;
                        Vector3 c = Center(idx);
                        if (!port.Contains(c) || !OpenTowards(sp, c + 1.5f * dx * outward)) continue;
                        Mark(idx, r, outward); any = true;
                    }
                    if (any) continue;
                    // Fallback for coarse grids: outermost layer of fluid cells (along Outward) inside the port region.
                    float best = float.NegativeInfinity;
                    for (int idx = 0; idx < n; idx++)
                        if (label[idx] == fluid && port.Contains(Center(idx))) best = MathF.Max(best, Vector3.Dot(Center(idx), outward));
                    if (float.IsNegativeInfinity(best)) continue;
                    for (int idx = 0; idx < n; idx++)
                        if (label[idx] == fluid && port.Contains(Center(idx)) && Vector3.Dot(Center(idx), outward) >= best - 0.5f * dx)
                            Mark(idx, r, outward);
                }

                void Mark(int idx, sbyte r, Vector3 outward)
                {
                    if (role[idx] == 1) return; // inlet wins over outlet on shared cells
                    role[idx] = r;
                    portDir[idx] = outward;
                }

                // Components that contain an inlet AND an outlet are active.
                var comp = new int[n];
                Array.Fill(comp, -1);
                var hasIn = new List<bool>(); var hasOut = new List<bool>();
                var stack = new Stack<int>();
                for (int seed = 0; seed < n; seed++)
                {
                    if (label[seed] != fluid || comp[seed] >= 0) continue;
                    int id = hasIn.Count; bool fin = false, fout = false;
                    comp[seed] = id; stack.Push(seed);
                    while (stack.Count > 0)
                    {
                        int c = stack.Pop();
                        if (role[c] == 1) fin = true; else if (role[c] == -1) fout = true;
                        for (int d = 0; d < 6; d++)
                        {
                            int m = nb[6 * c + d];
                            if (m >= 0 && comp[m] < 0) { comp[m] = id; stack.Push(m); }
                        }
                    }
                    hasIn.Add(fin); hasOut.Add(fout);
                }
                bool connected = false;
                for (int idx = 0; idx < n; idx++)
                {
                    bool a = label[idx] == fluid && comp[idx] >= 0 && hasIn[comp[idx]] && hasOut[comp[idx]];
                    active[idx] = a || (label[idx] != fluid && active[idx]);
                    if (a) connected = true;
                }
                if (!connected) return new FlowResult(false, 0.0, 0);

                // Jacobi-preconditioned CG on L p = 0 with p = 1 (inlets), p = 0 (outlets).
                var p = new double[n];
                var unk = new bool[n];
                var diag = new double[n];
                var rhs = new double[n];
                for (int idx = 0; idx < n; idx++)
                {
                    if (label[idx] != fluid || !active[idx]) continue;
                    if (role[idx] == 1) p[idx] = 1.0;
                    else if (role[idx] == 0) unk[idx] = true;
                }
                double bNorm = 0.0;
                for (int idx = 0; idx < n; idx++)
                {
                    if (!unk[idx]) continue;
                    for (int d = 0; d < 6; d++)
                    {
                        int m = nb[6 * idx + d];
                        if (m < 0) continue;
                        double g = gFace[6 * idx + d];
                        diag[idx] += g;
                        if (!unk[m]) rhs[idx] += g * p[m];
                    }
                    bNorm += rhs[idx] * rhs[idx];
                }
                bNorm = Math.Sqrt(bNorm);
                int iters = 0;
                if (bNorm > 0.0)
                {
                    var r = (double[])rhs.Clone();
                    var z = new double[n]; var s = new double[n]; var ap = new double[n];
                    double rz = 0.0;
                    for (int idx = 0; idx < n; idx++) if (unk[idx]) { z[idx] = r[idx] / diag[idx]; s[idx] = z[idx]; rz += r[idx] * z[idx]; }
                    for (int it = 0; it < op.MaxPressureIterations; it++)
                    {
                        iters = it + 1;
                        double sAs = 0.0;
                        for (int idx = 0; idx < n; idx++)
                        {
                            if (!unk[idx]) continue;
                            double v = diag[idx] * s[idx];
                            for (int d = 0; d < 6; d++)
                            {
                                int m = nb[6 * idx + d];
                                if (m >= 0 && unk[m]) v -= gFace[6 * idx + d] * s[m];
                            }
                            ap[idx] = v; sAs += s[idx] * v;
                        }
                        if (!(sAs > 0.0)) break;
                        double alpha = rz / sAs, rNorm = 0.0;
                        for (int idx = 0; idx < n; idx++)
                        {
                            if (!unk[idx]) continue;
                            p[idx] += alpha * s[idx];
                            r[idx] -= alpha * ap[idx];
                            rNorm += r[idx] * r[idx];
                        }
                        if (Math.Sqrt(rNorm) <= op.ConvergenceTol * bNorm) break;
                        double rzNew = 0.0;
                        for (int idx = 0; idx < n; idx++) if (unk[idx]) { z[idx] = r[idx] / diag[idx]; rzNew += r[idx] * z[idx]; }
                        double beta = rzNew / rz; rz = rzNew;
                        for (int idx = 0; idx < n; idx++) if (unk[idx]) s[idx] = z[idx] + beta * s[idx];
                    }
                }

                // Unit inflow and scaling to the target volume flow.
                double qUnit = 0.0;
                for (int idx = 0; idx < n; idx++)
                {
                    if (label[idx] != fluid || !active[idx] || role[idx] != 1) continue;
                    for (int d = 0; d < 6; d++)
                    {
                        int m = nb[6 * idx + d];
                        if (m >= 0 && active[m]) qUnit += gFace[6 * idx + d] * (p[idx] - p[m]);
                    }
                }
                if (!(qUnit > 1e-300)) { for (int idx = 0; idx < n; idx++) if (label[idx] == fluid) active[idx] = false; return new FlowResult(false, 0.0, iters); }
                double dp = targetQ / qUnit;
                for (int idx = 0; idx < n; idx++)
                {
                    if (label[idx] != fluid || !active[idx]) continue;
                    double net = 0.0;
                    for (int d = 0; d < 6; d++)
                    {
                        int m = nb[6 * idx + d];
                        if (m < 0 || !active[m]) continue;
                        double f = gFace[6 * idx + d] * (p[idx] - p[m]) * dp;
                        flux[6 * idx + d] = f;
                        net += f;
                    }
                    if (role[idx] != 0) bnd[idx] = net; // inlet: inflow (> 0); outlet: −outflow (< 0)
                }
                return new FlowResult(true, dp, iters);
            }
        }

        private readonly record struct FlowResult(bool Connected, double DeltaP, int Iterations);

        /// <summary>Right-Jacobi-preconditioned BiCGStab on a CSR matrix (off-diagonals in col/val, diagonal separate). Returns iterations;
        /// <paramref name="converged"/> = relative residual ≤ <paramref name="relTol"/> reached with a finite solution
        /// (false on iteration cap, NaN/∞ or unrecoverable breakdown); <paramref name="failed"/> = NaN/∞ or unrecoverable
        /// breakdown (an iteration cap with a finite iterate is no failure — the caller judges its physical consistency).</summary>
        private static int SolveBiCgStab(int rows, int[] start, int[] col, double[] val, double[] diag, double[] b, double[] x, int maxIter, double relTol, out bool converged, out bool failed)
        {
            converged = false; failed = false;
            if (rows == 0) { converged = true; return 0; }
            void Mul(double[] v, double[] res)
            {
                for (int r = 0; r < rows; r++)
                {
                    double s = diag[r] * v[r];
                    for (int e = start[r]; e < start[r + 1]; e++) s += val[e] * v[col[e]];
                    res[r] = s;
                }
            }
            static double Dot(double[] a, double[] c) { double s = 0.0; for (int i = 0; i < a.Length; i++) s += a[i] * c[i]; return s; }

            var res0 = new double[rows];
            Mul(x, res0);
            var rv = new double[rows];
            for (int i = 0; i < rows; i++) rv[i] = b[i] - res0[i];
            double bNorm = Math.Sqrt(Dot(b, b));
            if (!(bNorm > 0.0)) bNorm = 1.0;
            double tol = relTol * bNorm;
            if (Math.Sqrt(Dot(rv, rv)) <= tol) { converged = AllFinite(x); failed = !converged; return 0; }

            var rHat = (double[])rv.Clone();
            var p = new double[rows]; var v = new double[rows]; var y = new double[rows];
            var s = new double[rows]; var z = new double[rows]; var t = new double[rows];
            double rho = 1.0, alpha = 1.0, omega = 1.0;
            for (int it = 1; it <= maxIter; it++)
            {
                double rhoNew = Dot(rHat, rv);
                if (rhoNew == 0.0 || omega == 0.0)
                {
                    // Breakdown: restart with the current residual as shadow vector.
                    Array.Copy(rv, rHat, rows); Array.Clear(p); Array.Clear(v);
                    rho = alpha = omega = 1.0;
                    rhoNew = Dot(rHat, rv);
                    // ‖r‖² = 0 → exact solution; NaN never compares equal and falls through to the NaN checks below.
                    if (rhoNew == 0.0) { converged = AllFinite(x); failed = !converged; return it; }
                }
                double beta = rhoNew / rho * (alpha / omega);
                for (int i = 0; i < rows; i++) { p[i] = rv[i] + beta * (p[i] - omega * v[i]); y[i] = p[i] / diag[i]; }
                Mul(y, v);
                double rv2 = Dot(rHat, v);
                if (rv2 == 0.0 || !double.IsFinite(rv2)) { failed = true; return it; }   // unrecoverable breakdown
                alpha = rhoNew / rv2;
                for (int i = 0; i < rows; i++) { x[i] += alpha * y[i]; s[i] = rv[i] - alpha * v[i]; }
                double sNorm = Math.Sqrt(Dot(s, s));
                if (!double.IsFinite(sNorm)) { failed = true; return it; }
                if (sNorm <= tol) { converged = AllFinite(x); failed = !converged; return it; }
                for (int i = 0; i < rows; i++) z[i] = s[i] / diag[i];
                Mul(z, t);
                double tt = Dot(t, t);
                omega = tt > 0.0 ? Dot(t, s) / tt : 0.0;
                for (int i = 0; i < rows; i++) { x[i] += omega * z[i]; rv[i] = s[i] - omega * t[i]; }
                rho = rhoNew;
                double rNorm = Math.Sqrt(Dot(rv, rv));
                if (!double.IsFinite(rNorm)) { failed = true; return it; }
                if (rNorm <= tol) { converged = AllFinite(x); failed = !converged; return it; }
            }
            failed = !AllFinite(x);
            return maxIter; // iteration cap hit without reaching the tolerance

            static bool AllFinite(double[] a) { foreach (double q in a) if (!double.IsFinite(q)) return false; return true; }
        }

        private static int Cells(float s, float dx) => Math.Max(1, (int)MathF.Ceiling(s / dx - 1e-4f));

        private static float WallMm(TwoFluidFieldSpec spec, Vector3 p)
        {
            float t = spec.WallThicknessMm(p);
            return float.IsFinite(t) ? MathF.Max(t, spec.MinWallFloorMm) : spec.MinWallFloorMm;
        }

        /// <summary>True when <paramref name="q"/> lies outside the domain (or beyond the bounds, where the domain is clipped).</summary>
        private static bool OpenTowards(TwoFluidFieldSpec spec, Vector3 q)
        {
            if (q.X < spec.BoundsMin.X || q.Y < spec.BoundsMin.Y || q.Z < spec.BoundsMin.Z
                || q.X > spec.BoundsMax.X || q.Y > spec.BoundsMax.Y || q.Z > spec.BoundsMax.Z) return true;
            return spec.DomainSdf(q) > 0f;
        }

        private static void Step(ref int i, ref int j, ref int k, int d)
        {
            int s = (d & 1) == 0 ? -1 : 1;
            switch (d >> 1) { case 0: i += s; break; case 1: j += s; break; default: k += s; break; }
        }

        private static int NeighbourIndex(int i, int j, int k, int d, int nx, int ny, int nz)
        {
            Step(ref i, ref j, ref k, d);
            return i < 0 || j < 0 || k < 0 || i >= nx || j >= ny || k >= nz ? -1 : (k * ny + j) * nx + i;
        }

        /// <summary>
        /// Local thickness radius [cells] of every inside cell: radius of the largest EDT ball (exact 3D EDT, Felzenszwalb-
        /// Huttenlocher) that covers the cell, propagated through the fluid. Grid edges are not walls (open ports).
        /// </summary>
        internal static double[] LocalThicknessCells(bool[] inside, int nx, int ny, int nz)
        {
            int n = nx * ny * nz, sxy = nx * ny, maxDim = Math.Max(nx, Math.Max(ny, nz));
            double[] d2 = ExactEdtSquared(inside, nx, ny, nz);
            double cap = (double)maxDim * maxDim;
            var r2 = new double[n];
            var cen = new int[n];
            for (int idx = 0; idx < n; idx++) { d2[idx] = Math.Min(d2[idx], cap); r2[idx] = inside[idx] ? d2[idx] : 0.0; cen[idx] = idx; }

            bool changed = true;
            for (int pass = 0; changed && pass < 4 * maxDim; pass++)
            {
                changed = false;
                for (int dir = 0; dir < 2; dir++)
                    for (int t = 0; t < n; t++)
                    {
                        int idx = dir == 0 ? t : n - 1 - t;
                        if (!inside[idx]) continue;
                        int i = idx % nx, j = idx / nx % ny, k = idx / sxy;
                        for (int d = 0; d < 6; d++)
                        {
                            int m = NeighbourIndex(i, j, k, d, nx, ny, nz);
                            if (m < 0 || !inside[m]) continue;
                            int c = cen[m];
                            double rc2 = d2[c];
                            if (rc2 <= r2[idx]) continue;
                            int ci = c % nx, cj = c / nx % ny, ck = c / sxy;
                            double dist2 = (double)(i - ci) * (i - ci) + (double)(j - cj) * (j - cj) + (double)(k - ck) * (k - ck);
                            if (dist2 < rc2) { r2[idx] = rc2; cen[idx] = c; changed = true; }
                        }
                    }
            }
            var r = new double[n];
            for (int idx = 0; idx < n; idx++) r[idx] = inside[idx] ? Math.Sqrt(r2[idx]) : 0.0;
            return r;
        }

        /// <summary>Exact squared Euclidean distance [cells²] of each cell to the nearest non-inside cell (O(N), FH separable).</summary>
        internal static double[] ExactEdtSquared(bool[] inside, int nx, int ny, int nz)
        {
            int n = nx * ny * nz;
            const double Inf = 1e20;
            var f = new double[n];
            for (int idx = 0; idx < n; idx++) f[idx] = inside[idx] ? Inf : 0.0;
            int maxDim = Math.Max(nx, Math.Max(ny, nz));
            var line = new double[maxDim]; var dst = new double[maxDim]; var v = new int[maxDim]; var z = new double[maxDim + 1];

            for (int k = 0; k < nz; k++)
                for (int j = 0; j < ny; j++)
                {
                    int b = (k * ny + j) * nx;
                    for (int i = 0; i < nx; i++) line[i] = f[b + i];
                    Edt1D(line, nx, dst, v, z);
                    for (int i = 0; i < nx; i++) f[b + i] = dst[i];
                }
            for (int k = 0; k < nz; k++)
                for (int i = 0; i < nx; i++)
                {
                    for (int j = 0; j < ny; j++) line[j] = f[(k * ny + j) * nx + i];
                    Edt1D(line, ny, dst, v, z);
                    for (int j = 0; j < ny; j++) f[(k * ny + j) * nx + i] = dst[j];
                }
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    for (int k = 0; k < nz; k++) line[k] = f[(k * ny + j) * nx + i];
                    Edt1D(line, nz, dst, v, z);
                    for (int k = 0; k < nz; k++) f[(k * ny + j) * nx + i] = dst[k];
                }
            return f;

            static void Edt1D(double[] src, int len, double[] d, int[] vb, double[] zb)
            {
                int k = 0;
                vb[0] = 0; zb[0] = double.NegativeInfinity; zb[1] = double.PositiveInfinity;
                for (int q = 1; q < len; q++)
                {
                    double s;
                    while (true)
                    {
                        int r = vb[k];
                        s = ((src[q] + q * (double)q) - (src[r] + r * (double)r)) / (2.0 * q - 2.0 * r);
                        if (s <= zb[k]) k--;
                        else break;
                    }
                    k++;
                    vb[k] = q; zb[k] = s; zb[k + 1] = double.PositiveInfinity;
                }
                k = 0;
                for (int q = 0; q < len; q++)
                {
                    while (zb[k + 1] < q) k++;
                    double dq = q - vb[k];
                    d[q] = dq * dq + src[vb[k]];
                }
            }
        }
    }
}
