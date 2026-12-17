using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace FluidForge.Solvers.Fem
{
    /// <summary>Outcome of the physics-based solver gates of one solved load case.</summary>
    public sealed record FemGateReport(
        double EquilibriumError,
        double EnergyError,
        double LoadScaleN,
        double[] AppliedResultantN,
        double[] ReactionResultantN,
        int SolverWarnings)
    {
        /// <summary>Worst errors over several load cases; resultants are those of the load case with the largest equilibrium error.</summary>
        public static FemGateReport Envelope(IReadOnlyList<FemGateReport> reports)
            => reports.MaxBy(r => r.EquilibriumError)! with
            {
                EnergyError = reports.Max(r => r.EnergyError),
                SolverWarnings = reports.Max(r => r.SolverWarnings)
            };
    }

    /// <summary>
    /// Physics-based solver gates (Phase 5.1 WP3.5), evaluated for every load case. They reject results that violate the
    /// governing equations instead of relying on heuristics:
    /// <list type="bullet">
    /// <item><b>Equilibrium:</b> the support reactions must balance all applied loads (point/traction, pressure, coupled
    /// remote forces, gravity, centrifugal): |R + ΣF| / scale &lt; 1e-3 with
    /// scale = max(|ΣF|, Σ|f_node|, Σ|M| / L_ref). Self-equilibrated loads (pure moment, rotating disk) have ΣF ≈ 0, so
    /// |ΣF| alone must not be the reference. CalculiX prints RF = K·u (internal force) at support nodes, which includes
    /// loads applied directly on those nodes, so R = ΣRF_supports − Σf_supports with the exact consistent nodal loads.</item>
    /// <item><b>Energy (Clapeyron):</b> for linear statics the external work ½ fᵀu equals the strain energy U: |½fᵀu − U|/U &lt; 1 %.
    /// This also catches a lost or wrongly distributed moment, which the force balance cannot see.</item>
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

        /// <summary>
        /// Two-part ccx 2.21 messages about deck parameters FluidForge writes on purpose and ccx safely ignores:
        /// <c>TYPE=DISTRIBUTING</c> (the type comes from the <c>*DISTRIBUTING</c> card) and <c>OP=NEW</c> on the second
        /// distributed-load card of a step (the first one has already removed all previous distributed loads).
        /// </summary>
        private static readonly Regex HarmlessParameterWarning = new(
            @"\*WARNING reading (\*COUPLING): parameter not recognized:\s*TYPE=DISTRIBUTING\s*\*WARNING reading \*COUPLING\. Card image:"
            + @"|\*WARNING reading (\*DS?LOAD): parameter not recognized:\s*OP=NEW\s*\*WARNING reading \*DS?LOAD\. Card image:",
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
            return Regex.Matches(HarmlessParameterWarning.Replace(log, ""), @"\*WARNING", RegexOptions.IgnoreCase).Count;
        }

        private static readonly Regex IterativeFailed = new(
            @"error condition \(0=good, 1=bad\)\s*=\s*1", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>True when the CalculiX iterative (PCG) solver reports a non-converged solve (in any load case).</summary>
        public static bool IterativeSolverFailed(string log) => !string.IsNullOrEmpty(log) && IterativeFailed.IsMatch(log);

        /// <summary>Exact consistent nodal load vector (N) of the first (only) load case, as CalculiX assembles it.</summary>
        public static Dictionary<int, double[]> AssembleNodalLoads(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            out double loadScaleN,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = null)
            => AssembleNodalLoads(options, options.GetEffectiveLoadCases()[0], meta, nodes, elements, out loadScaleN, mappedPressures);

        /// <summary>
        /// Exact consistent nodal load vector (N) of all loads of <paramref name="loadCase"/>, as CalculiX assembles it.
        /// <paramref name="loadScaleN"/> is the sum of the load magnitudes (moments divided by L_ref).
        /// </summary>
        public static Dictionary<int, double[]> AssembleNodalLoads(
            FemOptions options,
            FemLoadCaseSpec loadCase,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            out double loadScaleN,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = null)
        {
            var f = new Dictionary<int, double[]>();
            double[] Get(int id) => f.TryGetValue(id, out double[]? v) ? v : (f[id] = new double[3]);
            loadScaleN = AppliedMomentNmm(loadCase) / ReferenceLengthMm(meta);

            foreach (var kv in CalculixDeckGenerator.ComputeTotalForceNodalLoads(loadCase, meta))
            {
                double[] v = Get(kv.Key);
                v[0] += kv.Value.Fx; v[1] += kv.Value.Fy; v[2] += kv.Value.Fz;
            }
            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
            {
                if (bc.Type is FemBoundaryConditionType.TotalForce or FemBoundaryConditionType.RemoteForce && bc.ForceN is { Length: 3 } F)
                    loadScaleN += FemOptions.Norm(F);

                if (bc.IsCoupling && meta.ZoneForceWeights.TryGetValue(bc.Zone, out Dictionary<int, double>? weights))
                {
                    // Work of these nodal forces = F·u_ref + M·θ_ref (FemCouplingDistribution.Motion)
                    var coupling = new FemCouplingDistribution(bc.Zone, FemDistributingCoupling.ReferencePointOf(bc, meta), weights, nodes);
                    (double[] force, double[] momentNmm) = CalculixDeckGenerator.CouplingLoad(bc);
                    foreach ((int id, double[] nodal) in coupling.NodalForces(force, momentNmm))
                        Add(Get(id), nodal, 1.0);
                }

                if (bc.Type == FemBoundaryConditionType.Pressure)
                {
                    if (bc.LoadSource == FemLoadSource.CfdSurfacePressureField)
                    {
                        if (mappedPressures != null && mappedPressures.TryGetValue(bc, out CfdPressureMappingResult? mapped))
                        {
                            // Exact consistent nodal loads per face (C3D10 T6: A/3 on mid-edge nodes, 0 on corners; C3D4 T3: A/3 on corners).
                            foreach (FemMappedFacePressure face in mapped.MappedFaces)
                            {
                                if (face.OutwardNormal.Length != 3 || face.AreaMm2 <= 0.0) continue;
                                int[] loaded = meta.ElementOrder == 2 && face.MidEdgeNodes.Length == 3
                                    ? face.MidEdgeNodes
                                    : new[] { face.C0, face.C1, face.C2 };
                                double fNode = -face.PressureMPa * (face.AreaMm2 / 3.0);
                                foreach (int nid in loaded)
                                    Add(Get(nid), face.OutwardNormal, fNode);
                                loadScaleN += Math.Abs(face.PressureMPa) * face.AreaMm2;
                            }
                        }
                    }
                    else if (meta.ZoneNodalAreaVectorsMm2.TryGetValue(bc.Zone, out Dictionary<int, double[]>? areas))
                    {
                        // *DSLOAD P: positive pressure pushes into the surface, i.e. against the outward normal.
                        foreach (var kv in areas)
                            Add(Get(kv.Key), kv.Value, -bc.PressureMPa);
                        loadScaleN += Math.Abs(bc.PressureMPa) * meta.ZoneAreasMm2.GetValueOrDefault(bc.Zone);
                    }
                }
            }

            if (loadCase.GravityMmS2 is { Length: 3 } g && (g[0] != 0 || g[1] != 0 || g[2] != 0))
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
                loadScaleN += totalMass * FemOptions.Norm(g);
            }

            if (loadCase.Centrifugal is { Rpm: > 0.0 } rotation)
            {
                double rhoOmega2 = options.Material.ResolveEffective().DensityTonnePerMm3 * rotation.ComputeOmegaSquared();
                double[] axis = rotation.GetUnitAxis();
                foreach (FemTetElement el in elements)
                    loadScaleN += AddCentrifugalLoads(el, nodes, rhoOmega2, rotation.AxisOriginMm, axis, Get);
            }

            return f;
        }

        // 4-point Gauss rule of the tetrahedron (degree 2, weight 1/24 each on the reference tetrahedron of volume 1/6)
        private const double GaussA = 0.58541019662496845446;
        private const double GaussB = 0.13819660112501051518;

        /// <summary>Corner pairs of the mid-edge nodes 5..10 (CalculiX C3D10 order).</summary>
        private static readonly (int A, int B)[] MidEdges = { (0, 1), (1, 2), (2, 0), (0, 3), (1, 3), (2, 3) };

        /// <summary>
        /// Adds ∫ N_i ρω² r⊥ dV of one element, r⊥(x) = (x − o) − ((x − o)·n) n, with the quadrature CalculiX uses: 4 Gauss
        /// points and isoparametric quadratic shape functions for C3D10, one point for C3D4. Returns the magnitude of the
        /// element resultant (N).
        /// </summary>
        private static double AddCentrifugalLoads(
            FemTetElement el, IReadOnlyDictionary<int, FemNode> nodes, double rhoOmega2, double[] origin, double[] axis, Func<int, double[]> nodal)
        {
            bool quadratic = el.Order == 2 && el.Nodes.Length >= 10;
            int count = quadratic ? 10 : 4;
            var x = new FemNode[count];
            for (int i = 0; i < count; i++) x[i] = nodes[el.Nodes[i]];

            Span<double> L = stackalloc double[4];
            Span<double> N = stackalloc double[10];
            var resultant = new double[3];
            int points = quadratic ? 4 : 1;
            for (int gp = 0; gp < points; gp++)
            {
                double dV;
                if (quadratic)
                {
                    for (int i = 0; i < 4; i++) L[i] = i == gp ? GaussA : GaussB;
                    for (int i = 0; i < 4; i++) N[i] = L[i] * (2.0 * L[i] - 1.0);
                    for (int e = 0; e < 6; e++) N[4 + e] = 4.0 * L[MidEdges[e].A] * L[MidEdges[e].B];
                    dV = QuadraticJacobian(x, L) / 24.0;
                }
                else
                {
                    for (int i = 0; i < 4; i++) N[i] = 0.25;
                    dV = Math.Abs(GmshFemMesher.ComputeSignedTetVolume(nodes, el.Nodes));
                }

                double px = -origin[0], py = -origin[1], pz = -origin[2];
                for (int i = 0; i < count; i++)
                {
                    px += N[i] * x[i].X; py += N[i] * x[i].Y; pz += N[i] * x[i].Z;
                }
                double along = px * axis[0] + py * axis[1] + pz * axis[2];
                double s = rhoOmega2 * dV;
                double[] b = { s * (px - along * axis[0]), s * (py - along * axis[1]), s * (pz - along * axis[2]) };
                Add(resultant, b, 1.0);
                for (int i = 0; i < count; i++)
                    Add(nodal(el.Nodes[i]), b, N[i]);
            }
            return FemOptions.Norm(resultant);
        }

        /// <summary>|det ∂x/∂ξ| of the isoparametric quadratic tetrahedron at barycentric coordinates L (= 6V for straight edges).</summary>
        private static double QuadraticJacobian(FemNode[] x, ReadOnlySpan<double> L)
        {
            // dx/dL_i for independent barycentrics; with L0 = 1 − L1 − L2 − L3 the columns are dx/dL_j − dx/dL_0.
            Span<double> d = stackalloc double[12];
            for (int i = 0; i < 4; i++) Accumulate(d, i, x[i], 4.0 * L[i] - 1.0);
            for (int e = 0; e < 6; e++)
            {
                (int a, int b) = MidEdges[e];
                Accumulate(d, a, x[4 + e], 4.0 * L[b]);
                Accumulate(d, b, x[4 + e], 4.0 * L[a]);
            }
            double ax = d[3] - d[0], ay = d[4] - d[1], az = d[5] - d[2];
            double bx = d[6] - d[0], by = d[7] - d[1], bz = d[8] - d[2];
            double cx = d[9] - d[0], cy = d[10] - d[1], cz = d[11] - d[2];
            return Math.Abs(ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx));

            static void Accumulate(Span<double> d, int i, FemNode n, double w)
            {
                d[3 * i] += w * n.X; d[3 * i + 1] += w * n.Y; d[3 * i + 2] += w * n.Z;
            }
        }

        private static void Add(double[] v, double[] g, double s)
        {
            v[0] += s * g[0]; v[1] += s * g[1]; v[2] += s * g[2];
        }

        /// <summary>Σ|M| (N·mm) of all applied moments.</summary>
        private static double AppliedMomentNmm(FemLoadCaseSpec loadCase)
            => loadCase.BoundaryConditions
                .Where(bc => bc.Type == FemBoundaryConditionType.Moment)
                .Sum(bc => FemOptions.Norm(CalculixDeckGenerator.CouplingLoad(bc).MomentNmm));

        private static double ReferenceLengthMm(FemMeshMeta meta) => Math.Max(meta.BBoxDiagonalMm, 1.0);

        /// <summary>External work sum f·u (N·mm) of nodal loads; linear statics: strain energy = half of it.</summary>
        public static double ComputeExternalWork(
            IReadOnlyDictionary<int, double[]> nodalLoads, IReadOnlyDictionary<int, (double Ux, double Uy, double Uz)> displacements)
        {
            double work = 0.0;
            foreach (var (id, f) in nodalLoads)
            {
                if (displacements.TryGetValue(id, out var u))
                    work += f[0] * u.Ux + f[1] * u.Uy + f[2] * u.Uz;
            }
            return work;
        }

        /// <summary>
        /// Evaluates equilibrium and energy consistency of one load case (default: the first one); throws
        /// <see cref="FemSolveException"/> on violation.
        /// </summary>
        public static FemGateReport Evaluate(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            FemParseResult parsed,
            int solverWarnings,
            bool throwOnViolation = true,
            bool iterativeSolver = false,
            FemLoadCaseSpec? loadCase = null,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = null)
        {
            IReadOnlyList<FemLoadCaseSpec> allCases = options.GetEffectiveLoadCases();
            loadCase ??= allCases[0];
            string inCase = allCases.Count > 1 ? $" in load case '{loadCase.Name}'" : "";

            double eqTolerance = iterativeSolver ? IterativeEquilibriumTolerance : EquilibriumTolerance;
            Dictionary<int, double[]> f = AssembleNodalLoads(options, loadCase, meta, nodes, elements, out _, mappedPressures);
            SortedSet<int> supportNodes = CalculixDeckGenerator.SupportNodes(loadCase, meta);

            var applied = new double[3];
            var onSupports = new double[3];
            double nodalForceSum = 0.0, freeForceSum = 0.0;
            foreach (var kv in f)
            {
                double magnitude = FemOptions.Norm(kv.Value);
                nodalForceSum += magnitude;
                Add(applied, kv.Value, 1.0);
                if (supportNodes.Contains(kv.Key))
                    Add(onSupports, kv.Value, 1.0);
                else
                    freeForceSum += magnitude;
            }
            double scale = Math.Max(FemOptions.Norm(applied), Math.Max(nodalForceSum, AppliedMomentNmm(loadCase) / ReferenceLengthMm(meta)));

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
            double externalWorkNmm = 0.5 * ComputeExternalWork(f, parsed.DisplacementsMm);
            if (double.IsFinite(strainEnergyNmm) && Math.Abs(strainEnergyNmm) > 1e-300)
                energyError = Math.Abs(externalWorkNmm - strainEnergyNmm) / Math.Abs(strainEnergyNmm);
            else if (Math.Abs(externalWorkNmm) > 1e-300 || freeForceSum > 1e-9 * scale)
                // A load on unsupported nodes always deforms the part: zero energy means the load was lost
                // (invisible to the force balance when ΣF = 0, e.g. a pure moment).
                energyError = 1.0;

            var report = new FemGateReport(eqError, energyError, scale, applied, reaction, solverWarnings);
            if (!throwOnViolation) return report;

            if (eqError > eqTolerance)
            {
                string why = supportNodes.Count == 0 || parsed.SupportReactionN == null
                    ? "no support reaction was found (the model has no displacement support)"
                    : "the supports do not balance the applied loads (mechanism, solver failure, or a lost/duplicated load)";
                throw new FemSolveException(
                    $"Equilibrium gate failed{inCase}: |R + ΣF| / scale = {eqError:G3} > {eqTolerance:G1} (scale {scale:G5} N); applied ΣF = ({applied[0]:G5}, {applied[1]:G5}, {applied[2]:G5}) N, "
                    + $"reactions R = ({reaction[0]:G5}, {reaction[1]:G5}, {reaction[2]:G5}) N: {why}.",
                    "FemEquilibrium");
            }
            if (energyError > EnergyTolerance)
            {
                throw new FemSolveException(
                    $"Energy gate failed{inCase}: external work 1/2 f^T u = {externalWorkNmm:G6} N·mm vs strain energy U = {strainEnergyNmm:G6} N·mm "
                    + $"(relative difference {energyError:P2} > {EnergyTolerance:P0}). The displacement field is not the solution of the applied load case.",
                    "FemEnergy");
            }
            return report;
        }
    }
}
