using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Solvers.Fem
{
    /// <summary>One load acting on a distributing coupling, with the load case it belongs to.</summary>
    public sealed record FemCouplingLoad(string LoadCase, FemBoundaryConditionSpec BoundaryCondition);

    /// <summary>
    /// Distributing coupling between a synthetic reference node and the faces of a zone
    /// (<c>*COUPLING</c> + <c>*DISTRIBUTING</c>), shared by all loads with the same zone and reference point.
    /// </summary>
    public sealed record FemDistributingCoupling(int Index, int RefNodeId, string Zone, double[] ReferencePointMm)
    {
        /// <summary>All <c>Moment</c> / <c>RemoteForce</c> loads on this coupling over all load cases.</summary>
        public List<FemCouplingLoad> Loads { get; } = new();

        /// <summary>
        /// Couplings of all effective load cases, deduplicated by (zone, reference point). Reference nodes are numbered
        /// directly above the largest mesh node id.
        /// </summary>
        public static List<FemDistributingCoupling> Resolve(FemOptions options, FemMeshMeta meta)
        {
            var couplings = new List<FemDistributingCoupling>();
            foreach (FemLoadCaseSpec loadCase in options.GetEffectiveLoadCases())
            {
                foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions.Where(b => b.IsCoupling))
                {
                    double[] point = ReferencePointOf(bc, meta);
                    FemDistributingCoupling? coupling = couplings.Find(c => c.Matches(bc.Zone, point));
                    if (coupling == null)
                    {
                        if (meta.MaxNodeId <= 0)
                            throw new InvalidOperationException("FEM mesh metadata has no MaxNodeId: cannot number the reference nodes of Moment/RemoteForce loads. Re-mesh the part.");
                        coupling = new FemDistributingCoupling(couplings.Count, meta.MaxNodeId + 1 + couplings.Count, bc.Zone, point);
                        couplings.Add(coupling);
                    }
                    coupling.Loads.Add(new FemCouplingLoad(loadCase.Name, bc));
                }
            }
            return couplings;
        }

        private bool Matches(string zone, double[] point)
            => string.Equals(Zone, zone, StringComparison.OrdinalIgnoreCase) && ReferencePointMm.SequenceEqual(point);

        /// <summary>Explicit <see cref="FemBoundaryConditionSpec.ReferencePointMm"/>, or the area centroid of the zone faces.</summary>
        public static double[] ReferencePointOf(FemBoundaryConditionSpec bc, FemMeshMeta meta)
        {
            if (bc.ReferencePointMm is { Length: 3 } explicitPoint)
                return explicitPoint;
            if (meta.ZoneCentroidsMm.TryGetValue(bc.Zone, out double[]? centroid))
                return centroid;
            throw new InvalidOperationException(
                $"[CONFIG] FEM {bc.Type} BC on zone '{bc.Zone}': the zone has no meshed faces, so it has no centroid to use as reference point.");
        }
    }

    /// <summary>
    /// Mean rigid-body motion of a coupled surface at the reference point: translation (mm) and rotation (rad).
    /// Work-conjugate to the applied force and moment: f·u over the coupled nodes = F·u_ref + M·θ_ref.
    /// </summary>
    public sealed record FemReferenceMotion(int RefNodeId, string Zone, double[] ReferencePointMm, double[] DisplacementMm, double[] RotationRad);

    /// <summary>
    /// Statics and kinematics of a distributing coupling with nodal weights w_i (area weights of the zone faces, Σ w_i = 1):
    /// <c>f_i = w_i (F + (T⁻¹ M_c) × r_i)</c> with r_i measured from the weighted centroid c,
    /// <c>M_c = M + (x_ref − c) × F</c> and <c>T = Σ w_i (|r_i|² I − r_i r_iᵀ)</c>.
    /// <para>
    /// CalculiX 2.21 converts the loads on a distributing reference node into exactly these nodal forces (checked against
    /// ccx: forces and moments on a non-planar surface with an offset reference point), but always prints zero
    /// displacement for that node. The reference motion is therefore evaluated here from the surface displacements:
    /// <c>θ = T⁻¹ Σ w_i r_i × u_i</c>, <c>u_ref = Σ w_i u_i + θ × (x_ref − c)</c>.
    /// </para>
    /// </summary>
    public sealed class FemCouplingDistribution
    {
        private readonly List<(int Id, double Weight, double[] Arm)> _nodes = new();
        private readonly double[] _refArm;
        private readonly double[,] _inverseT;

        public FemCouplingDistribution(
            string zone,
            double[] referencePointMm,
            IReadOnlyDictionary<int, double> weights,
            IReadOnlyDictionary<int, FemNode> nodes)
        {
            ArgumentNullException.ThrowIfNull(weights);
            ArgumentNullException.ThrowIfNull(nodes);

            double total = weights.Values.Sum();
            var c = new double[3];
            foreach ((int id, double w) in weights)
            {
                FemNode n = nodes[id];
                c[0] += w * n.X / total; c[1] += w * n.Y / total; c[2] += w * n.Z / total;
            }

            var t = new double[3, 3];
            foreach ((int id, double raw) in weights)
            {
                if (raw == 0.0) continue;
                FemNode n = nodes[id];
                double w = raw / total;
                double[] r = { n.X - c[0], n.Y - c[1], n.Z - c[2] };
                _nodes.Add((id, w, r));
                double rr = Dot(r, r);
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        t[i, j] += w * ((i == j ? rr : 0.0) - r[i] * r[j]);
            }

            _refArm = new[] { referencePointMm[0] - c[0], referencePointMm[1] - c[1], referencePointMm[2] - c[2] };
            _inverseT = Invert(t)
                ?? throw new InvalidOperationException($"[CONFIG] The faces of FEM coupling zone '{zone}' are degenerate (all nodes on a line) and cannot carry a moment. Widen the zone.");
        }

        /// <summary>Nodal forces (N) statically equivalent to force (N) and moment (N·mm) at the reference point.</summary>
        public IEnumerable<(int NodeId, double[] Force)> NodalForces(double[] forceN, double[] momentNmm)
        {
            double[] offsetMoment = Cross(_refArm, forceN);
            double[] a = Multiply(_inverseT, new[] { momentNmm[0] + offsetMoment[0], momentNmm[1] + offsetMoment[1], momentNmm[2] + offsetMoment[2] });
            foreach (var (id, w, r) in _nodes)
            {
                double[] rot = Cross(a, r);
                yield return (id, new[] { w * (forceN[0] + rot[0]), w * (forceN[1] + rot[1]), w * (forceN[2] + rot[2]) });
            }
        }

        /// <summary>Mean translation (mm) at the reference point and mean rotation (rad) of the coupled surface.</summary>
        public (double[] DisplacementMm, double[] RotationRad) Motion(IReadOnlyDictionary<int, (double Ux, double Uy, double Uz)> displacements)
        {
            var mean = new double[3];
            var moment = new double[3];
            foreach (var (id, w, r) in _nodes)
            {
                if (!displacements.TryGetValue(id, out var d)) continue;
                double[] u = { d.Ux, d.Uy, d.Uz };
                double[] ru = Cross(r, u);
                for (int i = 0; i < 3; i++)
                {
                    mean[i] += w * u[i];
                    moment[i] += w * ru[i];
                }
            }
            double[] theta = Multiply(_inverseT, moment);
            double[] arm = Cross(theta, _refArm);
            return (new[] { mean[0] + arm[0], mean[1] + arm[1], mean[2] + arm[2] }, theta);
        }

        private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

        private static double[] Cross(double[] a, double[] b) => new[]
        {
            a[1] * b[2] - a[2] * b[1],
            a[2] * b[0] - a[0] * b[2],
            a[0] * b[1] - a[1] * b[0]
        };

        private static double[] Multiply(double[,] m, double[] v) => new[]
        {
            m[0, 0] * v[0] + m[0, 1] * v[1] + m[0, 2] * v[2],
            m[1, 0] * v[0] + m[1, 1] * v[1] + m[1, 2] * v[2],
            m[2, 0] * v[0] + m[2, 1] * v[1] + m[2, 2] * v[2]
        };

        /// <summary>Inverse of a symmetric positive definite 3×3 matrix; null when it is numerically singular.</summary>
        private static double[,]? Invert(double[,] m)
        {
            double c00 = m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1];
            double c01 = m[1, 2] * m[2, 0] - m[1, 0] * m[2, 2];
            double c02 = m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0];
            double det = m[0, 0] * c00 + m[0, 1] * c01 + m[0, 2] * c02;
            double scale = (m[0, 0] + m[1, 1] + m[2, 2]) / 3.0;
            if (!(det > 1e-12 * scale * scale * scale)) return null;
            return new[,]
            {
                { c00 / det, (m[0, 2] * m[2, 1] - m[0, 1] * m[2, 2]) / det, (m[0, 1] * m[1, 2] - m[0, 2] * m[1, 1]) / det },
                { c01 / det, (m[0, 0] * m[2, 2] - m[0, 2] * m[2, 0]) / det, (m[0, 2] * m[1, 0] - m[0, 0] * m[1, 2]) / det },
                { c02 / det, (m[0, 1] * m[2, 0] - m[0, 0] * m[2, 1]) / det, (m[0, 0] * m[1, 1] - m[0, 1] * m[1, 0]) / det }
            };
        }
    }
}
