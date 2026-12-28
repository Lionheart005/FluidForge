using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Projects.SealNoseHeatExchanger.Macro
{
    /// <summary>Air / solid properties consistent with the OpenFOAM <c>Air_5C</c> setup of the CHT runs.</summary>
    public static class MacroAir
    {
        public const double HotInletK = 293.15;
        public const double ColdInletK = 268.15;
        public const double RhoHot = 1.204;
        public const double RhoCold = 1.316; // ρ_cold/ρ_hot = 1.093
        public const double Cp = 1006.0;
        public const double Mu = 1.745e-5;
        public const double KAir = 0.0246;
        /// <summary>PA12 [W/(m·K)].</summary>
        public const double KSolid = 0.23;
        /// <summary>Fully developed laminar Nu (parallel plates / ducts, constant wall temperature) used as the closure base.</summary>
        public const double NuBase = 7.54;
    }

    /// <summary>Family calibration factors of the macro closure.</summary>
    public sealed record FamilyClosureParams
    {
        /// <summary>Permeability divisor: <c>K = ε·D_h²/(24·CK)·(1 − M_ii)^p</c> (CK = 2 → exact laminar parallel plates).</summary>
        public double CK { get; init; } = 2.0;
        /// <summary>Forchheimer factor: <c>C_i = CC·(0.2 + M_ii)·τ / D_h</c> [1/m].</summary>
        public double CC { get; init; } = 0.6;
        /// <summary>Nusselt factor: <c>Nu = CNu·7.54</c>.</summary>
        public double CNu { get; init; } = 1.0;
        /// <summary>Exponent p of the structure-tensor anisotropy factor (1 − M_ii)^p.</summary>
        public double AnisotropyPower { get; init; } = 1.0;
        /// <summary>Multiplier of the free-duct losses (friction + bends) inside the part.</summary>
        public double DuctLossFactor { get; init; } = 1.0;

        public static FamilyClosureParams Default { get; } = new();
    }

    /// <summary>One CFD slice reference point for the calibration.</summary>
    public sealed record CalibrationReference
    {
        public string Id { get; init; } = "";
        public string Family { get; init; } = "";
        public double CfdDeltaPPa { get; init; }
        public double CfdHeatRecovery { get; init; }
        public double MassFlowKgS { get; init; }
        public string Note { get; init; } = "";
        public Dictionary<string, double>? Parameters { get; init; }
    }

    /// <summary>Family calibration set (<c>macro_calibration.json</c>).</summary>
    public sealed class MacroCalibration
    {
        public const string FileName = "macro_calibration.json";

        public int Version { get; set; } = 1;
        public string Source { get; set; } = "";
        public string Notes { get; set; } = "";
        public FamilyClosureParams Default { get; set; } = FamilyClosureParams.Default;
        public Dictionary<string, FamilyClosureParams> Families { get; set; } = new(StringComparer.Ordinal);
        public List<CalibrationReference> References { get; set; } = new();

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static string ProjectPath(string repoRoot) => Path.Combine(repoRoot, "src", "projects", "SealNoseHeatExchanger", FileName);

        public static MacroCalibration Load(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : Builtin();

        public static MacroCalibration Parse(string json)
        {
            MacroCalibration c = JsonSerializer.Deserialize<MacroCalibration>(json, Json) ?? Builtin();
            c.Families = new Dictionary<string, FamilyClosureParams>(c.Families ?? new(), StringComparer.Ordinal);
            c.References ??= new();
            c.Default ??= FamilyClosureParams.Default;
            return c;
        }

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        public void Save(string path) => File.WriteAllText(path, ToJson());

        public FamilyClosureParams Get(string? family)
            => family != null && (Families.TryGetValue(family, out FamilyClosureParams? f) || Families.TryGetValue(MacroCalibrator.MapFamily(family), out f))
                ? f
                : Default;

        /// <summary>Uniform physical start values (CK = 2, CNu = 1 → exact laminar plates) for every family.</summary>
        public static MacroCalibration Builtin() => new() { Source = "builtin", Notes = "uncalibrated physical start values" };

        /// <summary>The same calibration with one family replaced.</summary>
        public MacroCalibration With(string family, FamilyClosureParams p)
        {
            var c = new MacroCalibration
            {
                Version = Version, Source = Source, Notes = Notes, Default = Default,
                Families = new Dictionary<string, FamilyClosureParams>(Families, StringComparer.Ordinal), References = References
            };
            c.Families[family] = p;
            return c;
        }
    }

    /// <summary>Accumulated sub-samples of one macro cell (sums; finalised by <see cref="MacroClosure.Finalize"/>).</summary>
    public struct ClosureSums
    {
        public float N, EpsHot, EpsCold, WetHot, WetCold, Exchange, Mxx, Myy, Mzz, Mxy, Mxz, Myz, MWeight;

        public void Add(in ClosureSums o)
        {
            N += o.N; EpsHot += o.EpsHot; EpsCold += o.EpsCold; WetHot += o.WetHot; WetCold += o.WetCold; Exchange += o.Exchange;
            Mxx += o.Mxx; Myy += o.Myy; Mzz += o.Mzz; Mxy += o.Mxy; Mxz += o.Mxz; Myz += o.Myz; MWeight += o.MWeight;
        }
    }

    /// <summary>
    /// Local closure state of one macro cell (SI units): porosities, separator (heat-exchange) area per volume
    /// <c>ExchangeAreaPerM</c> [m²/m³], wetted area densities, hydraulic diameters, wall, the diagonal of the wall-normal
    /// structure tensor <c>M = ⟨n ⊗ n⟩</c> (trace 1), its largest eigenvalue λ_max ∈ [1/3, 1] (rotation invariant) and the
    /// tortuosity proxy <c>τ = 1 + 2·(1 − λ_max)</c> ∈ [1, 2.33] (= 1 for flat plates at ANY orientation).
    /// </summary>
    public readonly record struct ClosureCell(
        float EpsHot, float EpsCold, float ExchangeAreaPerM, float WetHotPerM, float WetColdPerM,
        float DhHotM, float DhColdM, float WallM, Vector3 M, float Tortuosity, float LambdaMax = 1f);

    /// <summary>
    /// Macro closure of the porous overlap region from direct local SDF sampling (3×3×3 sub-samples per macro cell):
    /// porosities ε_h, ε_c (smoothed Heaviside, exact for planes), wetted / exchange area densities (hat kernel, exact
    /// partition of unity for planes), hydraulic diameter <c>D_h = 4ε/a</c>, and the wall-normal structure tensor
    /// <c>M = ⟨n ⊗ n⟩</c> (n = ∇d/|∇d|), which yields the anisotropic permeability
    /// <c>K_i = ε·D_h²/(24·CK)·max(10⁻⁴, 1 − M_ii)^p</c> (plates_y: K_x = K_z = ε·D_h²/48 for CK = 2, K_y = 10⁻⁴·K_x), the
    /// Forchheimer coefficients <c>C_i = CC·(0.2 + M_ii)·τ/D_h</c> and <c>U</c> from <c>1/U = 1/h_h + w/k_s + 1/h_c</c>,
    /// <c>h = Nu·k_air/D_h</c>.
    /// </summary>
    public static class MacroClosure
    {
        public const float MinAnisotropyFactor = 1e-4f;

        /// <summary>
        /// Deterministic quasi-random sub-lattice shift of macro cell (i, j, k) in [−0.5, 0.5)³ (R3 Kronecker sequence of
        /// the plastic number over a hashed cell index → neighbouring cells of an REV box cover the sampling phases evenly).
        /// </summary>
        public static Vector3 CellLatticeShift(int i, int j, int k)
        {
            const double g = 1.2207440846057596; // plastic number
            uint h = unchecked((uint)i * 73856093u ^ (uint)j * 19349663u ^ (uint)k * 83492791u) % 1000003u;
            double a1 = 1.0 / g, a2 = 1.0 / (g * g), a3 = 1.0 / (g * g * g);
            static float F(double v) => (float)(v - Math.Floor(v)) - 0.5f;
            return new Vector3(F(0.5 + a1 * h), F(0.5 + a2 * h), F(0.5 + a3 * h));
        }
        /// <summary>Cap of the hydraulic diameter where a cell has (almost) no walls [m].</summary>
        public const float MaxDhM = 0.25f;

        /// <summary>
        /// Samples one macro cell box [min, min + size] with <paramref name="sub"/>³ points (fluids: hot / cold SDF in mm,
        /// &lt; 0 inside). The wall normal is the finite-difference gradient of the hot SDF inside the sub-block.
        /// <para><paramref name="latticeShift"/> (fractions of the sub-spacing, |·| ≤ 0.5) shifts the whole sub-lattice; a
        /// per-cell quasi-random shift (<see cref="CellLatticeShift"/>) decorrelates the sampling phase from periodic
        /// structures whose period is commensurate with the cell (e.g. plates pitch 4.5 mm on 4.5 mm cells: −24 % ε bias in
        /// every cell, which no REV filter can remove).</para>
        /// </summary>
        public static ClosureSums SampleCell(Func<Vector3, (float Hot, float Cold)> fluids, Vector3 min, Vector3 size, float wallMm, int sub = 3, Vector3 latticeShift = default)
        {
            int n = Math.Max(1, sub), n3 = n * n * n;
            Vector3 s = size / n;
            min += Vector3.Clamp(latticeShift, new Vector3(-0.5f), new Vector3(0.5f)) * s;
            Span<float> hot = n3 <= 343 ? stackalloc float[n3] : new float[n3];
            Span<float> cold = n3 <= 343 ? stackalloc float[n3] : new float[n3];
            for (int k = 0, id = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++, id++)
                    {
                        (float h, float c) = fluids(min + new Vector3((i + 0.5f) * s.X, (j + 0.5f) * s.Y, (k + 0.5f) * s.Z));
                        hot[id] = float.IsFinite(h) ? h : 0f;
                        cold[id] = float.IsFinite(c) ? c : 0f;
                    }
            var r = new ClosureSums { N = n3 };
            float sMean = (s.X + s.Y + s.Z) / 3f;
            const float Eps = 0.15f;
            for (int k = 0, id = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++, id++)
                    {
                        float h = hot[id], c = cold[id];
                        bool hasH = false, hasC = false;
                        Vector3 nh = Vector3.Zero, nc = Vector3.Zero;
                        float hnH = sMean, hnC = sMean;
                        // Wall normal from a true local 0.15 mm probe (only near a wall → cheap). The former sub-block
                        // difference spans 2·s and bridges thin channels (pitch < 2·s) → |∇| ≈ 0.3–0.5, wrong normals.
                        // Values are used as mm distances; they are only re-normalised where the local gradient is sane.
                        if (n >= 2 && (MathF.Abs(h) < 1.5f * sMean || MathF.Abs(c) < 1.5f * sMean))
                        {
                            Vector3 q = min + new Vector3((i + 0.5f) * s.X, (j + 0.5f) * s.Y, (k + 0.5f) * s.Z);
                            (float hx1, float cx1) = fluids(q + new Vector3(Eps, 0, 0)); (float hx0, float cx0) = fluids(q - new Vector3(Eps, 0, 0));
                            (float hy1, float cy1) = fluids(q + new Vector3(0, Eps, 0)); (float hy0, float cy0) = fluids(q - new Vector3(0, Eps, 0));
                            (float hz1, float cz1) = fluids(q + new Vector3(0, 0, Eps)); (float hz0, float cz0) = fluids(q - new Vector3(0, 0, Eps));
                            var gh = new Vector3(hx1 - hx0, hy1 - hy0, hz1 - hz0) / (2f * Eps);
                            var gc = new Vector3(cx1 - cx0, cy1 - cy0, cz1 - cz0) / (2f * Eps);
                            float lh = gh.Length(), lc = gc.Length();
                            if (float.IsFinite(lh) && lh > 0.5f)
                            {
                                hasH = true; nh = gh / lh; hnH = Width(nh, s);
                                if (lh < 4f) h /= lh;
                            }
                            if (float.IsFinite(lc) && lc > 0.5f)
                            {
                                hasC = true; nc = gc / lc; hnC = Width(nc, s);
                                if (lc < 4f) c /= lc;
                            }
                        }
                        r.EpsHot += Math.Clamp(0.5f - h / hnH, 0f, 1f);
                        r.EpsCold += Math.Clamp(0.5f - c / hnC, 0f, 1f);
                        float hatH = MathF.Max(0f, 1f - MathF.Abs(h) / hnH) / hnH;
                        float hatC = MathF.Max(0f, 1f - MathF.Abs(c) / hnC) / hnC;
                        r.WetHot += hatH;
                        r.WetCold += hatC;
                        r.Exchange += 0.5f * ((c < wallMm + 1.5f * hnH ? hatH : 0f) + (h < wallMm + 1.5f * hnC ? hatC : 0f));
                        float wh = hasH ? hatH : 0f, wc = hasC ? hatC : 0f;
                        r.Mxx += wh * nh.X * nh.X + wc * nc.X * nc.X;
                        r.Myy += wh * nh.Y * nh.Y + wc * nc.Y * nc.Y;
                        r.Mzz += wh * nh.Z * nh.Z + wc * nc.Z * nc.Z;
                        r.Mxy += wh * nh.X * nh.Y + wc * nc.X * nc.Y;
                        r.Mxz += wh * nh.X * nh.Z + wc * nc.X * nc.Z;
                        r.Myz += wh * nh.Y * nh.Z + wc * nc.Y * nc.Z;
                        r.MWeight += wh + wc;
                    }
            return r;
        }

        /// <summary>Hat width along a unit normal: the sub-sample spacing projected on it.</summary>
        private static float Width(Vector3 nv, Vector3 s) => MathF.Abs(nv.X) * s.X + MathF.Abs(nv.Y) * s.Y + MathF.Abs(nv.Z) * s.Z;

        /// <summary>Turns accumulated sums into the local closure state (lengths: sums in mm → SI).</summary>
        public static ClosureCell Finalize(in ClosureSums s, float wallMm)
        {
            float n = MathF.Max(1f, s.N);
            float eh = Math.Clamp(s.EpsHot / n, 0f, 1f), ec = Math.Clamp(s.EpsCold / n, 0f, 1f);
            float wh = 1000f * s.WetHot / n, wc = 1000f * s.WetCold / n, ex = 1000f * s.Exchange / n;
            float dh = wh > 1e-3f ? MathF.Min(MaxDhM, 4f * eh / wh) : MaxDhM;
            float dc = wc > 1e-3f ? MathF.Min(MaxDhM, 4f * ec / wc) : MaxDhM;
            Vector3 m = new(1f / 3f);
            float lMax = 1f / 3f;
            if (s.MWeight > 1e-6f)
            {
                double w = s.MWeight, a = s.Mxx / w, b = s.Myy / w, c = s.Mzz / w, d = s.Mxy / w, e = s.Mxz / w, f = s.Myz / w;
                double tr = a + b + c;
                if (tr > 1e-9) { a /= tr; b /= tr; c /= tr; d /= tr; e /= tr; f /= tr; }
                m = new Vector3((float)a, (float)b, (float)c);
                lMax = (float)LargestEigenvalue(a, b, c, d, e, f);
            }
            lMax = Math.Clamp(lMax, 1f / 3f, 1f);
            float tau = 1f + 2f * (1f - lMax);
            return new ClosureCell(eh, ec, ex, wh, wc, dh, dc, wallMm * 1e-3f, m, Math.Clamp(tau, 1f, 7f / 3f), lMax);
        }

        /// <summary>
        /// Largest eigenvalue of the symmetric 3×3 matrix [[a, d, e], [d, b, f], [e, f, c]] (closed-form trigonometric
        /// solution, Smith 1961; exact, rotation invariant).
        /// </summary>
        public static double LargestEigenvalue(double a, double b, double c, double d, double e, double f)
        {
            double p1 = d * d + e * e + f * f;
            if (p1 < 1e-18) return Math.Max(a, Math.Max(b, c));
            double q = (a + b + c) / 3.0;
            double p2 = (a - q) * (a - q) + (b - q) * (b - q) + (c - q) * (c - q) + 2.0 * p1;
            double p = Math.Sqrt(p2 / 6.0);
            if (p < 1e-15) return q;
            double ba = (a - q) / p, bb = (b - q) / p, bc = (c - q) / p, bd = d / p, be = e / p, bf = f / p;
            double det = ba * (bb * bc - bf * bf) - bd * (bd * bc - bf * be) + be * (bd * bf - bb * be);
            double r = Math.Clamp(det / 2.0, -1.0, 1.0);
            return q + 2.0 * p * Math.Cos(Math.Acos(r) / 3.0);
        }

        /// <summary>Analytic closure of ideal parallel plates (normal y): wall w, gap g (alternating hot/cold layers).</summary>
        public static ClosureCell ParallelPlates(float gapMm, float wallMm)
        {
            float pitch = gapMm + wallMm;
            float eps = gapMm / (2f * pitch);
            float a = 1000f / pitch;
            return new ClosureCell(eps, eps, a, a, a, 2e-3f * gapMm, 2e-3f * gapMm, wallMm * 1e-3f, new Vector3(0f, 1f, 0f), 1f);
        }

        /// <summary>Anisotropic Darcy permeability of one fluid [m²] (superficial velocity).</summary>
        public static Vector3 Permeability(in ClosureCell c, bool hot, FamilyClosureParams f)
        {
            float eps = hot ? c.EpsHot : c.EpsCold, dh = hot ? c.DhHotM : c.DhColdM;
            if (eps < 1e-5f) return Vector3.Zero;
            float k0 = (float)(eps * dh * dh / (24.0 * Math.Max(1e-3, f.CK)));
            float p = (float)Math.Max(0.05, f.AnisotropyPower);
            return new Vector3(k0 * Aniso(c.M.X, p), k0 * Aniso(c.M.Y, p), k0 * Aniso(c.M.Z, p));
        }

        private static float Aniso(float mii, float p) => MathF.Max(MinAnisotropyFactor, MathF.Pow(MathF.Max(0f, 1f - mii), p));

        /// <summary>Anisotropic Forchheimer coefficients [1/m]: Δp/L = μ/K·u + ρ·C·|u|·u.</summary>
        public static Vector3 Forchheimer(in ClosureCell c, bool hot, FamilyClosureParams f)
        {
            float dh = hot ? c.DhHotM : c.DhColdM;
            float k = (float)Math.Max(0.0, f.CC) * c.Tortuosity / MathF.Max(1e-4f, dh);
            return new Vector3(k * (0.2f + c.M.X), k * (0.2f + c.M.Y), k * (0.2f + c.M.Z));
        }

        public static double Nusselt(FamilyClosureParams f) => Math.Max(0.05, f.CNu) * MacroAir.NuBase;

        /// <summary>Overall heat transfer coefficient through the separator [W/(m²·K)].</summary>
        public static double OverallU(in ClosureCell c, FamilyClosureParams f)
        {
            double nu = Nusselt(f);
            double hh = nu * MacroAir.KAir / Math.Max(1e-5, c.DhHotM), hc = nu * MacroAir.KAir / Math.Max(1e-5, c.DhColdM);
            return 1.0 / (1.0 / hh + c.WallM / MacroAir.KSolid + 1.0 / hc);
        }
    }

    // =====================================================================================================================
    // Calibration
    // =====================================================================================================================

    /// <summary>Macro prediction (Δp [Pa], cold heat recovery [-]) of one reference with given closure factors.</summary>
    public delegate (double DeltaPPa, double HeatRecovery) MacroPredictor(CalibrationReference reference, FamilyClosureParams closure);

    public sealed record CalibrationRow(string Id, string Family, double CfdDeltaPPa, double CfdHeatRecovery,
        double FitDeltaPPa, double FitHeatRecovery, double LooDeltaPPa, double LooHeatRecovery);

    public sealed record MacroCalibrationReport
    {
        public Dictionary<string, FamilyClosureParams> Fitted { get; init; } = new(StringComparer.Ordinal);
        public IReadOnlyList<CalibrationRow> Rows { get; init; } = Array.Empty<CalibrationRow>();
        public double SpearmanDeltaP { get; init; }
        public double SpearmanHeatRecovery { get; init; }
        /// <summary>Leave-one-out cross-validated Spearman ρ (each point predicted by a fit without it).</summary>
        public double LooSpearmanDeltaP { get; init; }
        public double LooSpearmanHeatRecovery { get; init; }
        /// <summary>Family-internal rank correlations (fitted; families with ≥ 3 points): family → (ρ_dP, ρ_HR).</summary>
        public Dictionary<string, double[]> FamilyInternalSpearman { get; init; } = new(StringComparer.Ordinal);
        public int Evaluations { get; init; }
    }

    /// <summary>
    /// Fits the family closure factors (CK, CC, CNu; log-space Nelder–Mead, nonlinear least squares on
    /// ln(Δp_macro/Δp_CFD) and (HR_macro − HR_CFD)/σ_HR plus a weak prior towards the start values) to CFD slice reference
    /// points and reports overall + leave-one-out Spearman ρ for Δp and HR and family-internal rank correlations.
    /// </summary>
    public static class MacroCalibrator
    {
        /// <summary>Explicit V2 → V3 closure-family mapping (V2 reference slices calibrate the nearest V3 family).</summary>
        public static IReadOnlyDictionary<string, string> FamilyMap { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plates_baseline"] = "plates_y",
            ["bio_lamella_ribbon"] = "chevron_lamella",
            ["macro_tpms_hybrid"] = "macro_tpms_hybrid",
            ["hybrid_morph"] = "hybrid_morph",
            ["free_lattice"] = "free_lattice"
        };

        /// <summary>Closure family of a reference family (mapped V2 names, <c>_spatial</c> alias stripped, unknown names unchanged).</summary>
        public static string MapFamily(string? family)
        {
            if (string.IsNullOrEmpty(family)) return "";
            string f = family.EndsWith("_spatial", StringComparison.Ordinal) ? family[..^"_spatial".Length] : family;
            return FamilyMap.TryGetValue(f, out string? m) ? m : f;
        }

        /// <summary>Upper bound of the fitted Forchheimer factor CC.</summary>
        public const double MaxCC = 1.5;
        /// <summary>Prior value / weight of CC for families measured at a single flow rate only.</summary>
        public const double CcPrior = 0.25, CcPriorWeight = 0.5;

        public static MacroCalibrationReport Calibrate(IReadOnlyList<CalibrationReference> references, MacroPredictor predictor, MacroCalibration start,
            int maxEvaluationsPerFit = 120, double hrSigma = 0.03, double priorWeight = 0.02)
        {
            ArgumentNullException.ThrowIfNull(references);
            ArgumentNullException.ThrowIfNull(predictor);
            start ??= MacroCalibration.Builtin();
            CalibrationReference[] refs = references.Where(r => double.IsFinite(r.CfdDeltaPPa) && r.CfdDeltaPPa > 0 && double.IsFinite(r.CfdHeatRecovery)).ToArray();
            int evals = 0;

            FamilyClosureParams Fit(string family, IReadOnlyList<CalibrationReference> pts)
            {
                FamilyClosureParams s0 = start.Get(family);
                if (pts.Count == 0) return s0;
                double[] x0 = { Math.Log(s0.CK), Math.Log(s0.CC + 0.05), Math.Log(s0.CNu) };
                // CC regularisation: with a single flow rate CK and CC are collinear → weak prior towards CC = 0.25 and a hard
                // cap CC ≤ 1.5; with ≥ 2 distinct mass flows the Forchheimer term is identifiable (cap only).
                bool singleFlow = pts.Select(p => Math.Round(p.MassFlowKgS, 6)).Distinct().Count() < 2;
                FamilyClosureParams Make(double[] x) => s0 with { CK = Math.Exp(x[0]), CC = Math.Clamp(Math.Exp(x[1]) - 0.05, 0, MaxCC), CNu = Math.Exp(x[2]) };
                double Obj(double[] x)
                {
                    FamilyClosureParams p = Make(x);
                    double sum = 0;
                    foreach (CalibrationReference r in pts)
                    {
                        (double dp, double hr) = predictor(r, p);
                        evals++;
                        if (!double.IsFinite(dp) || dp <= 0 || !double.IsFinite(hr)) return 1e6;
                        sum += Sq(Math.Log(dp / r.CfdDeltaPPa)) + Sq((hr - r.CfdHeatRecovery) / hrSigma);
                    }
                    for (int i = 0; i < 3; i++) sum += priorWeight * Sq(x[i] - x0[i]);
                    if (singleFlow) sum += CcPriorWeight * Sq(x[1] - Math.Log(CcPrior + 0.05));
                    return sum;
                }
                return Make(NelderMead(Obj, x0, 0.35, maxEvaluationsPerFit));
            }

            var fitted = new Dictionary<string, FamilyClosureParams>(StringComparer.Ordinal);
            foreach (IGrouping<string, CalibrationReference> g in refs.GroupBy(r => MapFamily(r.Family)))
                fitted[g.Key] = Fit(g.Key, g.ToArray());

            var rows = new List<CalibrationRow>();
            foreach (CalibrationReference r in refs)
            {
                string rf = MapFamily(r.Family);
                (double dp, double hr) = predictor(r, fitted[rf]);
                FamilyClosureParams loo = Fit(rf, refs.Where(o => MapFamily(o.Family) == rf && !ReferenceEquals(o, r)).ToArray());
                (double ldp, double lhr) = predictor(r, loo);
                evals += 2;
                rows.Add(new CalibrationRow(r.Id, rf, r.CfdDeltaPPa, r.CfdHeatRecovery, dp, hr, ldp, lhr));
            }
            var fam = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (IGrouping<string, CalibrationRow> g in rows.GroupBy(r => r.Family).Where(g => g.Count() >= 3))
                fam[g.Key] = new[]
                {
                    Spearman(g.Select(r => r.CfdDeltaPPa).ToArray(), g.Select(r => r.FitDeltaPPa).ToArray()),
                    Spearman(g.Select(r => r.CfdHeatRecovery).ToArray(), g.Select(r => r.FitHeatRecovery).ToArray())
                };
            return new MacroCalibrationReport
            {
                Fitted = fitted,
                Rows = rows,
                SpearmanDeltaP = Spearman(rows.Select(r => r.CfdDeltaPPa).ToArray(), rows.Select(r => r.FitDeltaPPa).ToArray()),
                SpearmanHeatRecovery = Spearman(rows.Select(r => r.CfdHeatRecovery).ToArray(), rows.Select(r => r.FitHeatRecovery).ToArray()),
                LooSpearmanDeltaP = Spearman(rows.Select(r => r.CfdDeltaPPa).ToArray(), rows.Select(r => r.LooDeltaPPa).ToArray()),
                LooSpearmanHeatRecovery = Spearman(rows.Select(r => r.CfdHeatRecovery).ToArray(), rows.Select(r => r.LooHeatRecovery).ToArray()),
                FamilyInternalSpearman = fam,
                Evaluations = evals
            };
        }

        /// <summary>Spearman rank correlation (average ranks for ties); NaN for fewer than 2 points or zero variance.</summary>
        public static double Spearman(IReadOnlyList<double> a, IReadOnlyList<double> b)
        {
            if (a == null || b == null || a.Count != b.Count || a.Count < 2) return double.NaN;
            double[] ra = Ranks(a), rb = Ranks(b);
            double ma = ra.Average(), mb = rb.Average(), sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < ra.Length; i++) { sab += (ra[i] - ma) * (rb[i] - mb); saa += Sq(ra[i] - ma); sbb += Sq(rb[i] - mb); }
            return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : double.NaN;
        }

        private static double[] Ranks(IReadOnlyList<double> v)
        {
            int[] idx = Enumerable.Range(0, v.Count).OrderBy(i => v[i]).ToArray();
            var r = new double[v.Count];
            for (int s = 0; s < idx.Length;)
            {
                int e = s;
                while (e + 1 < idx.Length && v[idx[e + 1]] == v[idx[s]]) e++;
                double avg = 0.5 * (s + e) + 1;
                for (int t = s; t <= e; t++) r[idx[t]] = avg;
                s = e + 1;
            }
            return r;
        }

        /// <summary>Plain Nelder–Mead minimiser.</summary>
        public static double[] NelderMead(Func<double[], double> f, double[] x0, double step, int maxEvaluations)
        {
            int n = x0.Length;
            var pts = new double[n + 1][];
            var val = new double[n + 1];
            pts[0] = (double[])x0.Clone(); val[0] = f(pts[0]);
            for (int i = 0; i < n; i++) { pts[i + 1] = (double[])x0.Clone(); pts[i + 1][i] += step; val[i + 1] = f(pts[i + 1]); }
            int evals = n + 1;
            while (evals < maxEvaluations)
            {
                int[] order = Enumerable.Range(0, n + 1).OrderBy(i => val[i]).ToArray();
                pts = order.Select(i => pts[i]).ToArray(); val = order.Select(i => val[i]).ToArray();
                if (Math.Abs(val[n] - val[0]) < 1e-10 * (1 + Math.Abs(val[0]))) break;
                var c = new double[n];
                for (int i = 0; i < n; i++) for (int d = 0; d < n; d++) c[d] += pts[i][d] / n;
                double[] Along(double t) => c.Select((cd, d) => cd + t * (pts[n][d] - cd)).ToArray();
                double[] xr = Along(-1); double fr = f(xr); evals++;
                if (fr < val[0])
                {
                    double[] xe = Along(-2); double fe = f(xe); evals++;
                    if (fe < fr) { pts[n] = xe; val[n] = fe; } else { pts[n] = xr; val[n] = fr; }
                }
                else if (fr < val[n - 1]) { pts[n] = xr; val[n] = fr; }
                else
                {
                    double[] xc = Along(fr < val[n] ? -0.5 : 0.5); double fc = f(xc); evals++;
                    if (fc < Math.Min(fr, val[n])) { pts[n] = xc; val[n] = fc; }
                    else
                        for (int i = 1; i <= n; i++)
                        {
                            for (int d = 0; d < n; d++) pts[i][d] = pts[0][d] + 0.5 * (pts[i][d] - pts[0][d]);
                            val[i] = f(pts[i]); evals++;
                        }
                }
            }
            int best = Array.IndexOf(val, val.Min());
            return pts[best];
        }

        private static double Sq(double x) => x * x;
    }
}
