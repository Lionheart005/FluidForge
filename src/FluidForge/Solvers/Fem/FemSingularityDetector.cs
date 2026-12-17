using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Solvers.Fem
{
    /// <summary>Result of the stress-singularity detection on the WP2.5 mesh pair.</summary>
    public sealed record FemSingularityReport(
        bool Detected,
        int SingularNodeCount,
        int ExcludedNodeCount,
        double MaxGrowth,
        double X,
        double Y,
        double Z,
        HashSet<int> ExcludedNodes);

    /// <summary>
    /// Phase 5.1 WP3.3: detects non-converging stress peaks instead of blindly excluding regions.
    /// <para>
    /// With the mesh pair h / (h/1.5), the LOCAL PEAK around a high-stress node is compared: the maximum nodal von Mises
    /// stress of the fine mesh within one coarse element size h_c of the node against the maximum of the coarse mesh in
    /// the same ball. A node is singular when this local peak grows by more than
    /// <see cref="FemOptions.SingularityGrowthThreshold"/> while compliance and displacement are converged. Elastic
    /// singularities grow without bound under refinement (σ ~ r^(λ−1)): a re-entrant 90° corner by
    /// ≈ 1.5^0.456 − 1 = 20 % per refinement step, a clamped free edge (ν ≈ 0.3) by ≈ 1.5^0.29 − 1 = 12 % (Williams 1952).
    /// Resolved concentrations (fillets, holes) keep their local peak within a few percent and stay in the evaluation.
    /// (A pointwise comparison against the interpolated coarse field is not used: on a steep, curved gradient such as a
    /// small hole the interpolation error alone exceeds 10 %, measured on the Kirsch plate, d/W = 0.05.)
    /// Only the singular nodes plus one element layer are excluded, and the exclusion is reported.
    /// </para>
    /// </summary>
    public static class FemSingularityDetector
    {
        /// <summary>Only nodes above this fraction of the fine-mesh peak are examined (singularities sit at the peak).</summary>
        public const double CandidateFraction = 0.5;

        public static FemSingularityReport Detect(FemCaseResult coarse, FemCaseResult fine, double growthThreshold, bool converged)
        {
            var empty = new FemSingularityReport(false, 0, 0, 0, 0, 0, 0, new HashSet<int>());
            if (!converged) return empty;

            double peak = fine.Parsed.MaxVonMisesRawMPa;
            if (peak <= 0) return empty;

            double radius = coarse.Meta.EffectiveTargetElementSizeMm > 0
                ? coarse.Meta.EffectiveTargetElementSizeMm
                : fine.Meta.EffectiveTargetElementSizeMm * GmshFemMesher.ConvergenceRefinementRatio;
            if (!(radius > 0)) return empty;

            var coarseGrid = new LocalMaxGrid(coarse, radius);
            var fineGrid = new LocalMaxGrid(fine, radius);

            var candidates = fine.Parsed.NodalVonMisesMPa
                .Where(kv => kv.Value >= CandidateFraction * peak)
                .OrderByDescending(kv => kv.Value)
                .Take(5000)
                .ToList();

            var singular = new List<(int Id, double Growth)>();
            foreach (var (id, vmFine) in candidates)
            {
                FemNode n = fine.Nodes[id];
                double coarseMax = coarseGrid.MaxWithin(n.X, n.Y, n.Z);
                if (coarseMax <= 1e-12) continue;
                double fineMax = fineGrid.MaxWithin(n.X, n.Y, n.Z);
                double growth = fineMax / coarseMax - 1.0;
                // only the nodes that carry the growing peak (not every node in the ball around it)
                if (growth > growthThreshold && vmFine >= coarseMax * (1.0 + growthThreshold))
                    singular.Add((id, growth));
            }

            if (singular.Count == 0) return empty;

            // Exclude the singular nodes plus one element layer (all nodes of fine elements touching them)
            var singularSet = singular.Select(s => s.Id).ToHashSet();
            var excluded = new HashSet<int>(singularSet);
            foreach (FemTetElement el in fine.Elements)
            {
                if (el.Nodes.Any(singularSet.Contains))
                    foreach (int nid in el.Nodes) excluded.Add(nid);
            }

            (int worstId, double worstGrowth) = singular.OrderByDescending(s => fine.Parsed.NodalVonMisesMPa[s.Id]).First();
            FemNode w = fine.Nodes[worstId];
            return new FemSingularityReport(true, singularSet.Count, excluded.Count, singular.Max(s => s.Growth), w.X, w.Y, w.Z, excluded);
        }

        /// <summary>Uniform hash grid over the nodal von Mises field for "maximum within radius" queries.</summary>
        private sealed class LocalMaxGrid
        {
            private readonly double _r;
            private readonly Dictionary<(long, long, long), List<(double X, double Y, double Z, double Vm)>> _cells = new();

            public LocalMaxGrid(FemCaseResult result, double radius)
            {
                _r = radius;
                foreach (var (id, vm) in result.Parsed.NodalVonMisesMPa)
                {
                    if (!result.Nodes.TryGetValue(id, out FemNode? n)) continue;
                    var key = Key(n.X, n.Y, n.Z);
                    if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = new();
                    list.Add((n.X, n.Y, n.Z, vm));
                }
            }

            private (long, long, long) Key(double x, double y, double z)
                => ((long)Math.Floor(x / _r), (long)Math.Floor(y / _r), (long)Math.Floor(z / _r));

            public double MaxWithin(double x, double y, double z)
            {
                var (cx, cy, cz) = Key(x, y, z);
                double r2 = _r * _r, best = 0;
                for (long i = cx - 1; i <= cx + 1; i++)
                for (long j = cy - 1; j <= cy + 1; j++)
                for (long k = cz - 1; k <= cz + 1; k++)
                {
                    if (!_cells.TryGetValue((i, j, k), out var list)) continue;
                    foreach (var p in list)
                    {
                        double dx = p.X - x, dy = p.Y - y, dz = p.Z - z;
                        if (dx * dx + dy * dy + dz * dz <= r2 && p.Vm > best) best = p.Vm;
                    }
                }
                return best;
            }
        }
    }
}
