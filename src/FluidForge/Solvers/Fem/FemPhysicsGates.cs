using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace FluidForge.Solvers.Fem
{
    /// <summary>Outcome of the physics-based solver gates of one solved case.</summary>
    public sealed record FemGateReport(
        double EquilibriumError,
        double EnergyError,
        double LoadScaleN,
        double[] AppliedResultantN,
        double[] ReactionResultantN,
        int SolverWarnings);

    /// <summary>
    /// Physics-based solver gates (Phase 5.1 WP3.5). They reject results that violate the governing equations
    /// instead of relying on heuristics:
    /// <list type="bullet">
    /// <item><b>Equilibrium:</b> the support reactions must balance all applied loads (point/traction, pressure,
    /// gravity): |R + ΣF| / Σ|F_k| &lt; 1e-3. CalculiX prints RF = K·u (internal force) at support nodes, which includes
    /// loads applied directly on those nodes, so R = ΣRF_supports − Σf_supports with the exact consistent nodal loads.</item>
    /// <item><b>Energy (Clapeyron):</b> for linear statics the external work ½ fᵀu equals the strain energy U: |½fᵀu − U|/U &lt; 1 %.</item>
    /// <item><b>Solver log:</b> CalculiX <c>*ERROR</c> or singular / zero-pivot / non-positive-Jacobian messages fail the solve.</item>
    /// </list>
    /// A violation means the numbers are not a solution of the stated problem (mechanism, solver failure, lost or
    /// duplicated load) — never that the design is merely bad.
    /// </summary>
    public static class FemPhysicsGates
    {
        public const double EquilibriumTolerance = 1e-3;

        /// <summary>
        /// Equilibrium tolerance for an iterative (PCG) solution. PCG stops at a residual norm |r|/|f| ~ 1e-5; the
        /// reaction sum is the sum of all residual entries and can be up to sqrt(n) larger (n ~ 1e6 -> ~1e-2).
        /// Measured: 0.16-0.18 % on 0.8 M-equation plates, 4e-5 on the Lame cylinder, while nodal von Mises stayed
        /// within 0.16 % of SPOOLES. 1 % (= the energy gate) still rejects lost/duplicated loads and mechanisms.
        /// </summary>
        public const double IterativeEquilibriumTolerance = 1e-2;
        public const double EnergyTolerance = 0.01;

        private static readonly Regex FatalLog = new(
            @"\*ERROR|zero pivot|matrix .*singular|singular matrix|nonpositive jacobian|negative jacobian|jacobian determinant .* negative",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Fails on CalculiX log messages that make the result meaningless; returns the count of other warnings.</summary>
        public static int ScanSolverLog(string log)
        {
            if (string.IsNullOrEmpty(log)) return 0;
            foreach (string line in log.Split('\n'))
            {
                if (FatalLog.IsMatch(line))
                {
                    throw new FemSolveException(
                        $"CalculiX reported a fatal condition: '{line.Trim()}'. The result is not a valid solution (check supports for mechanisms and the mesh).",
                        "FemSolverError");
                }
            }
            return Regex.Matches(log, @"\*WARNING", RegexOptions.IgnoreCase).Count;
        }

        private static readonly Regex IterativeFailed = new(
            @"error condition \(0=good, 1=bad\)\s*=\s*1", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>True when the CalculiX iterative (PCG) solver reports a non-converged solve.</summary>
        public static bool IterativeSolverFailed(string log) => !string.IsNullOrEmpty(log) && IterativeFailed.IsMatch(log);

        /// <summary>Exact consistent nodal load vector (N) of all applied loads, as CalculiX assembles it.</summary>
        public static Dictionary<int, double[]> AssembleNodalLoads(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            out double loadScaleN)
        {
            var f = new Dictionary<int, double[]>();
            double[] Get(int id) => f.TryGetValue(id, out double[]? v) ? v : (f[id] = new double[3]);
            loadScaleN = 0.0;

            foreach (var kv in CalculixDeckGenerator.ComputeTotalForceNodalLoads(options, meta))
            {
                double[] v = Get(kv.Key);
                v[0] += kv.Value.Fx; v[1] += kv.Value.Fy; v[2] += kv.Value.Fz;
            }
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
            {
                if (bc.Type == FemBoundaryConditionType.TotalForce && bc.ForceN is { Length: 3 } F)
                    loadScaleN += Math.Sqrt(F[0] * F[0] + F[1] * F[1] + F[2] * F[2]);

                if (bc.Type == FemBoundaryConditionType.Pressure
                    && meta.ZoneNodalAreaVectorsMm2.TryGetValue(bc.Zone, out Dictionary<int, double[]>? areas))
                {
                    foreach (var kv in areas)
                    {
                        double[] v = Get(kv.Key);
                        // *DSLOAD P: positive pressure pushes into the surface, i.e. against the outward normal.
                        v[0] -= bc.PressureMPa * kv.Value[0];
                        v[1] -= bc.PressureMPa * kv.Value[1];
                        v[2] -= bc.PressureMPa * kv.Value[2];
                    }
                    loadScaleN += Math.Abs(bc.PressureMPa) * meta.ZoneAreasMm2.GetValueOrDefault(bc.Zone);
                }
            }

            if (options.GravityMmS2 is { Length: 3 } g && (g[0] != 0 || g[1] != 0 || g[2] != 0))
            {
                double rho = options.Material.ResolveEffective().DensityTonnePerMm3;
                double totalMass = 0.0;
                foreach (FemTetElement el in elements)
                {
                    double vol = Math.Abs(GmshFemMesher.ComputeSignedTetVolume(nodes, el.Nodes));
                    double m = rho * vol;
                    totalMass += m;
                    if (el.Order == 2 && el.Nodes.Length >= 10)
                    {
                        // ∫N_i dV of the quadratic tetrahedron: corners −V/20, mid-edge nodes +V/5
                        for (int k = 0; k < 4; k++) Add(Get(el.Nodes[k]), g, -m / 20.0);
                        for (int k = 4; k < 10; k++) Add(Get(el.Nodes[k]), g, m / 5.0);
                    }
                    else
                    {
                        for (int k = 0; k < 4; k++) Add(Get(el.Nodes[k]), g, m / 4.0);
                    }
                }
                loadScaleN += totalMass * Math.Sqrt(g[0] * g[0] + g[1] * g[1] + g[2] * g[2]);
            }

            return f;
        }

        private static void Add(double[] v, double[] g, double s)
        {
            v[0] += s * g[0]; v[1] += s * g[1]; v[2] += s * g[2];
        }

        /// <summary>Evaluates equilibrium and energy consistency; throws <see cref="FemSolveException"/> on violation.</summary>
        public static FemGateReport Evaluate(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            FemParseResult parsed,
            int solverWarnings,
            bool throwOnViolation = true,
            bool iterativeSolver = false)
        {
            double eqTolerance = iterativeSolver ? IterativeEquilibriumTolerance : EquilibriumTolerance;
            Dictionary<int, double[]> f = AssembleNodalLoads(options, meta, nodes, elements, out double scale);

            var supportNodes = new HashSet<int>();
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
            {
                if (bc.Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned or FemBoundaryConditionType.Sliding
                    && meta.ZoneNodes.TryGetValue(bc.Zone, out List<int>? zn))
                {
                    foreach (int id in zn) supportNodes.Add(id);
                }
            }

            var applied = new double[3];
            var onSupports = new double[3];
            double work = 0.0;
            foreach (var kv in f)
            {
                for (int d = 0; d < 3; d++) applied[d] += kv.Value[d];
                if (supportNodes.Contains(kv.Key))
                    for (int d = 0; d < 3; d++) onSupports[d] += kv.Value[d];
                if (parsed.DisplacementsMm.TryGetValue(kv.Key, out var u))
                    work += kv.Value[0] * u.Ux + kv.Value[1] * u.Uy + kv.Value[2] * u.Uz;
            }

            double[] rf = parsed.SupportReactionN ?? new double[3];
            var reaction = new[] { rf[0] - onSupports[0], rf[1] - onSupports[1], rf[2] - onSupports[2] };

            double eqError = 0.0;
            if (scale > 1e-12)
            {
                double rx = reaction[0] + applied[0], ry = reaction[1] + applied[1], rz = reaction[2] + applied[2];
                eqError = Math.Sqrt(rx * rx + ry * ry + rz * rz) / scale;
            }

            double energyError = 0.0;
            double strainEnergyNmm = parsed.DatTotalEnergyNmm ?? double.NaN;
            double externalWorkNmm = 0.5 * work;
            if (double.IsFinite(strainEnergyNmm) && Math.Abs(strainEnergyNmm) > 1e-300)
                energyError = Math.Abs(externalWorkNmm - strainEnergyNmm) / Math.Abs(strainEnergyNmm);
            else if (Math.Abs(externalWorkNmm) > 1e-300)
                energyError = 1.0;

            var report = new FemGateReport(eqError, energyError, scale, applied, reaction, solverWarnings);
            if (!throwOnViolation) return report;

            if (eqError > eqTolerance)
            {
                string why = supportNodes.Count == 0 || parsed.SupportReactionN == null
                    ? "no support reaction was found (the model has no displacement support)"
                    : "the supports do not balance the applied loads (mechanism, solver failure, or a lost/duplicated load)";
                throw new FemSolveException(
                    $"Equilibrium gate failed: |R + ΣF| / Σ|F| = {eqError:G3} > {eqTolerance:G1}; applied ΣF = ({applied[0]:G5}, {applied[1]:G5}, {applied[2]:G5}) N, "
                    + $"reactions R = ({reaction[0]:G5}, {reaction[1]:G5}, {reaction[2]:G5}) N: {why}.",
                    "FemEquilibrium");
            }
            if (energyError > EnergyTolerance)
            {
                throw new FemSolveException(
                    $"Energy gate failed: external work 1/2 f^T u = {externalWorkNmm:G6} N·mm vs strain energy U = {strainEnergyNmm:G6} N·mm "
                    + $"(relative difference {energyError:P2} > {EnergyTolerance:P0}). The displacement field is not the solution of the applied load case.",
                    "FemEnergy");
            }
            return report;
        }
    }
}
