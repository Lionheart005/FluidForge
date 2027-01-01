using System;
using System.Threading.Tasks;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>
    /// Method of Moving Asymptotes (Svanberg 1987) as specified in WP 7.5-FEM.2 C.6. Every iteration replaces the
    /// objective and every requirement g_j ≤ 0 by the convex separable approximation
    /// g̃_j(x) = c_j + Σ_e [p_je / (U_e − x_e) + q_je / (x_e − L_e)] with
    /// p_je = (U_e − x_e)² (1.001 g⁺ + 0.001 g⁻ + 10⁻⁵/n), q_je = (x_e − L_e)² (0.001 g⁺ + 1.001 g⁻ + 10⁻⁵/n).
    /// The dual has only m unknowns λ_j ≥ 0 and is solved by cyclic bisection; the primal minimizer is
    /// x_e(λ) = clip((√p_e L_e + √q_e U_e) / (√p_e + √q_e), α_e, β_e) with p_e = p_0e + Σ λ_j p_je.
    /// Asymptotes start at x ± 0.5 (times the variable range), widen by 1.2 (steady) or shrink by 0.7 (oscillating);
    /// move limit 0.2. Deterministic: fixed-block reductions independent of the thread count.
    /// </summary>
    public sealed class MmaOptimizer
    {
        private const int Block = 4096;

        private readonly int _n, _m;
        private readonly double _move, _asyInit, _asyIncr, _asyDecr;
        private readonly ParallelOptions _parallel;
        private readonly double[] _low, _upp, _xold1, _xold2, _alpha, _beta;
        private readonly double[] _p0, _q0;
        private readonly double[][] _p, _q;
        private readonly double[] _c;
        private readonly double[] _lambda;
        private readonly double[] _xTrial;
        private double[] _partials = Array.Empty<double>();
        private int _iteration;
        private bool _soft;

        public MmaOptimizer(int variables, int constraints, double moveLimit = 0.2, double asymptoteInit = 0.5, double asymptoteIncrease = 1.2,
            double asymptoteDecrease = 0.7, int maxDegreeOfParallelism = -1)
        {
            if (variables < 1) throw new ArgumentOutOfRangeException(nameof(variables));
            if (constraints < 0) throw new ArgumentOutOfRangeException(nameof(constraints));
            if (!(moveLimit > 0.0 && moveLimit <= 1.0)) throw new ArgumentOutOfRangeException(nameof(moveLimit));
            _n = variables; _m = constraints;
            _move = moveLimit; _asyInit = asymptoteInit; _asyIncr = asymptoteIncrease; _asyDecr = asymptoteDecrease;
            _parallel = new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount };
            _low = new double[_n]; _upp = new double[_n]; _xold1 = new double[_n]; _xold2 = new double[_n];
            _alpha = new double[_n]; _beta = new double[_n]; _p0 = new double[_n]; _q0 = new double[_n];
            _p = new double[_m][]; _q = new double[_m][];
            for (int j = 0; j < _m; j++) { _p[j] = new double[_n]; _q[j] = new double[_n]; }
            _c = new double[_m];
            _lambda = new double[_m];
            _xTrial = new double[_n];
        }

        public int Variables => _n;

        public int Constraints => _m;

        /// <summary>Number of updates since construction or the last <see cref="ResetHistory"/>.</summary>
        public int Iteration => _iteration;

        /// <summary>Dual prices λ_j of the last update.</summary>
        public ReadOnlySpan<double> Lambda => _lambda;

        /// <summary>Forgets the asymptotes and the oscillation history (warm start from a new x, WP 7.5-FEM.2B).</summary>
        public void ResetHistory()
        {
            _iteration = 0;
            _soft = false;
            Array.Clear(_lambda);
        }

        /// <summary>
        /// Gentle reset after an abrupt change of the problem (κ update of the robust formulation, β or p step): the
        /// oscillation history is forgotten (no shrinking or widening in the next step) and the asymptote distances are
        /// clamped to [<see cref="SoftResetMinDistance"/>, <see cref="SoftResetMaxDistance"/>] of the variable range, so the
        /// approximation neither stays locked in a tiny trust region nor jumps with wide asymptotes into the changed problem.
        /// </summary>
        public void SoftReset() => _soft = _iteration >= 1;

        /// <summary>Smallest asymptote distance (fraction of the variable range) after <see cref="SoftReset"/>.</summary>
        public const double SoftResetMinDistance = 0.05;

        /// <summary>Largest asymptote distance (fraction of the variable range) after <see cref="SoftReset"/>.</summary>
        public const double SoftResetMaxDistance = 0.2;

        /// <summary>
        /// One MMA step; <paramref name="x"/> is updated in place. <paramref name="objectiveGradient"/> = ∂f₀/∂x,
        /// <paramref name="constraints"/> = g_j(x) (≤ 0 feasible), <paramref name="constraintGradients"/>[j] = ∂g_j/∂x.
        /// Returns the largest change |Δx|.
        /// </summary>
        public double Update(double[] x, ReadOnlySpan<double> objectiveGradient, ReadOnlySpan<double> constraints, double[][] constraintGradients,
            double xMin = 0.0, double xMax = 1.0)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(constraintGradients);
            if (x.Length != _n || objectiveGradient.Length != _n) throw new ArgumentException("Vector lengths must equal the number of variables.");
            if (constraints.Length != _m || constraintGradients.Length != _m) throw new ArgumentException("Constraint count mismatch.");
            for (int j = 0; j < _m; j++)
                if (constraintGradients[j] == null || constraintGradients[j].Length != _n) throw new ArgumentException($"Gradient of constraint {j} has the wrong length.");
            double range = xMax - xMin;
            if (!(range > 0.0)) throw new ArgumentException("xMax must exceed xMin.");

            // asymptotes
            bool soft = _soft;
            _soft = false;
            int it = _iteration;
            for (int e = 0; e < _n; e++)
            {
                double xe = x[e];
                if (it < 2)
                {
                    if (it == 1 && soft)
                    {
                        _low[e] = xe - Math.Clamp(_xold1[e] - _low[e], SoftResetMinDistance * range, SoftResetMaxDistance * range);
                        _upp[e] = xe + Math.Clamp(_upp[e] - _xold1[e], SoftResetMinDistance * range, SoftResetMaxDistance * range);
                    }
                    else
                    {
                        _low[e] = xe - _asyInit * range;
                        _upp[e] = xe + _asyInit * range;
                    }
                }
                else
                {
                    double gamma;
                    if (soft) gamma = 1.0;
                    else
                    {
                        double s = (xe - _xold1[e]) * (_xold1[e] - _xold2[e]);
                        gamma = s < 0.0 ? _asyDecr : s > 0.0 ? _asyIncr : 1.0;
                    }
                    double dl = gamma * (_xold1[e] - _low[e]);
                    double du = gamma * (_upp[e] - _xold1[e]);
                    if (soft)
                    {
                        dl = Math.Clamp(dl, SoftResetMinDistance * range, SoftResetMaxDistance * range);
                        du = Math.Clamp(du, SoftResetMinDistance * range, SoftResetMaxDistance * range);
                    }
                    _low[e] = xe - Math.Clamp(dl, 0.01 * range, 10.0 * range);
                    _upp[e] = xe + Math.Clamp(du, 0.01 * range, 10.0 * range);
                }
                _alpha[e] = Math.Max(Math.Max(xMin, _low[e] + 0.1 * (xe - _low[e])), xe - _move * range);
                _beta[e] = Math.Min(Math.Min(xMax, _upp[e] - 0.1 * (_upp[e] - xe)), xe + _move * range);
                if (_alpha[e] > _beta[e]) _alpha[e] = _beta[e] = Math.Clamp(xe, xMin, xMax);
            }

            // approximation coefficients
            double reg = 1e-5 / _n;
            for (int e = 0; e < _n; e++)
            {
                double ux = _upp[e] - x[e], xl = x[e] - _low[e];
                double gp = Math.Max(objectiveGradient[e], 0.0), gm = Math.Max(-objectiveGradient[e], 0.0);
                _p0[e] = ux * ux * (1.001 * gp + 0.001 * gm + reg);
                _q0[e] = xl * xl * (0.001 * gp + 1.001 * gm + reg);
            }
            for (int j = 0; j < _m; j++)
            {
                double[] gr = constraintGradients[j];
                double[] pj = _p[j], qj = _q[j];
                for (int e = 0; e < _n; e++)
                {
                    double ux = _upp[e] - x[e], xl = x[e] - _low[e];
                    double gp = Math.Max(gr[e], 0.0), gm = Math.Max(-gr[e], 0.0);
                    pj[e] = ux * ux * (1.001 * gp + 0.001 * gm + reg);
                    qj[e] = xl * xl * (0.001 * gp + 1.001 * gm + reg);
                }
                // c_j = g_j(x) − Σ (p/(U − x) + q/(x − L)) at the current x
                double s = BlockSum(e => pj[e] / (_upp[e] - x[e]) + qj[e] / (x[e] - _low[e]));
                _c[j] = constraints[j] - s;
            }

            SolveDual();
            PrimalFromDual(_lambda, _xTrial);

            double maxChange = 0.0;
            Array.Copy(_xold1, _xold2, _n);
            Array.Copy(x, _xold1, _n);
            for (int e = 0; e < _n; e++)
            {
                maxChange = Math.Max(maxChange, Math.Abs(_xTrial[e] - x[e]));
                x[e] = _xTrial[e];
            }
            _iteration++;
            return maxChange;
        }

        /// <summary>Cyclic bisection of the concave dual: each λ_j in turn solves g̃_j(x(λ)) = 0 (or λ_j = 0 if g̃_j &lt; 0 there).</summary>
        private void SolveDual()
        {
            if (_m == 0) return;
            for (int j = 0; j < _m; j++)
                if (!double.IsFinite(_lambda[j]) || _lambda[j] < 0.0) _lambda[j] = 0.0;
            const double lambdaMax = 1e12;
            for (int cycle = 0; cycle < 100; cycle++)
            {
                double maxRel = 0.0;
                for (int j = 0; j < _m; j++)
                {
                    double old = _lambda[j];
                    _lambda[j] = 0.0;
                    double value;
                    if (ApproxConstraint(j) <= 0.0) value = 0.0;
                    else
                    {
                        double lo = 0.0, hi = Math.Max(old, 1e-6);
                        _lambda[j] = hi;
                        while (ApproxConstraint(j) > 0.0 && hi < lambdaMax)
                        {
                            lo = hi;
                            hi *= 4.0;
                            _lambda[j] = hi;
                        }
                        // bisection (geometric once the bracket is positive)
                        for (int b = 0; b < 80; b++)
                        {
                            double mid = lo > 0.0 ? Math.Sqrt(lo * hi) : 0.5 * hi;
                            _lambda[j] = mid;
                            if (ApproxConstraint(j) > 0.0) lo = mid; else hi = mid;
                            if (hi - lo <= 1e-12 * hi) break;
                        }
                        value = hi;
                    }
                    _lambda[j] = value;
                    double rel = Math.Abs(value - old) / Math.Max(Math.Max(value, old), 1e-300);
                    if (value != old) maxRel = Math.Max(maxRel, rel);
                }
                if (_m == 1 || maxRel < 1e-8) break;
            }
        }

        private double ApproxConstraint(int j)
        {
            PrimalFromDual(_lambda, _xTrial);
            double[] pj = _p[j], qj = _q[j];
            return _c[j] + BlockSum(e => pj[e] / (_upp[e] - _xTrial[e]) + qj[e] / (_xTrial[e] - _low[e]));
        }

        private void PrimalFromDual(double[] lambda, double[] xOut)
        {
            int m = _m;
            Parallel.For(0, (_n + Block - 1) / Block, _parallel, blk =>
            {
                int lo = blk * Block, hi = Math.Min(_n, lo + Block);
                for (int e = lo; e < hi; e++)
                {
                    double pe = _p0[e], qe = _q0[e];
                    for (int j = 0; j < m; j++)
                    {
                        if (lambda[j] == 0.0) continue;
                        pe += lambda[j] * _p[j][e];
                        qe += lambda[j] * _q[j][e];
                    }
                    double sp = Math.Sqrt(pe), sq = Math.Sqrt(qe);
                    double xe = (sp * _low[e] + sq * _upp[e]) / (sp + sq);
                    xOut[e] = Math.Clamp(xe, _alpha[e], _beta[e]);
                }
            });
        }

        private double BlockSum(Func<int, double> term)
        {
            int blocks = (_n + Block - 1) / Block;
            if (_partials.Length < blocks) _partials = new double[blocks];
            double[] partials = _partials;
            Parallel.For(0, blocks, _parallel, blk =>
            {
                int lo = blk * Block, hi = Math.Min(_n, lo + Block);
                double s = 0.0;
                for (int e = lo; e < hi; e++) s += term(e);
                partials[blk] = s;
            });
            double total = 0.0;
            for (int b = 0; b < blocks; b++) total += partials[b];
            return total;
        }
    }
}
