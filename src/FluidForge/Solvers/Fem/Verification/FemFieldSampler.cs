using System;
using System.Collections.Generic;

namespace FluidForge.Solvers.Fem.Verification
{
    /// <summary>
    /// Interpolates nodal FEM fields (displacement, stress tensor) at arbitrary points using the element shape
    /// functions of the containing tetrahedron (linear for C3D4, quadratic for C3D10). Used to compare against
    /// analytical reference values at the benchmark's reference point instead of the nearest node.
    /// </summary>
    public sealed class FemFieldSampler
    {
        private readonly FemCaseResult _result;
        private readonly double _minX, _minY, _minZ, _cell;
        private readonly int _nx, _ny, _nz;
        private readonly List<int>?[] _grid;

        public FemFieldSampler(FemCaseResult result)
        {
            _result = result ?? throw new ArgumentNullException(nameof(result));

            // Uniform grid over element bounding boxes for point location
            _minX = _minY = _minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (FemNode n in result.Nodes.Values)
            {
                _minX = Math.Min(_minX, n.X); _minY = Math.Min(_minY, n.Y); _minZ = Math.Min(_minZ, n.Z);
                maxX = Math.Max(maxX, n.X); maxY = Math.Max(maxY, n.Y); maxZ = Math.Max(maxZ, n.Z);
            }
            double ext = Math.Max(maxX - _minX, Math.Max(maxY - _minY, maxZ - _minZ));
            double cells = Math.Clamp(Math.Cbrt(Math.Max(1, result.Elements.Count)) * 1.5, 1, 150);
            _cell = Math.Max(ext / cells, 1e-9);
            _nx = Math.Max(1, (int)Math.Ceiling((maxX - _minX) / _cell) + 1);
            _ny = Math.Max(1, (int)Math.Ceiling((maxY - _minY) / _cell) + 1);
            _nz = Math.Max(1, (int)Math.Ceiling((maxZ - _minZ) / _cell) + 1);
            _grid = new List<int>?[_nx * _ny * _nz];
            for (int e = 0; e < result.Elements.Count; e++)
            {
                FemTetElement el = result.Elements[e];
                double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                for (int k = 0; k < 4; k++)
                {
                    FemNode p = result.Nodes[el.Nodes[k]];
                    x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                    x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
                }
                (int ix0, int iy0, int iz0) = Cell(x0, y0, z0);
                (int ix1, int iy1, int iz1) = Cell(x1, y1, z1);
                for (int z = iz0; z <= iz1; z++)
                    for (int y = iy0; y <= iy1; y++)
                        for (int x = ix0; x <= ix1; x++)
                            (_grid[(z * _ny + y) * _nx + x] ??= new List<int>()).Add(e);
            }
        }

        private (int, int, int) Cell(double x, double y, double z) => (
            Math.Clamp((int)Math.Floor((x - _minX) / _cell), 0, _nx - 1),
            Math.Clamp((int)Math.Floor((y - _minY) / _cell), 0, _ny - 1),
            Math.Clamp((int)Math.Floor((z - _minZ) / _cell), 0, _nz - 1));

        private IEnumerable<FemTetElement> Candidates(double x, double y, double z)
        {
            (int cx, int cy, int cz) = Cell(x, y, z);
            // Search the containing cell and its neighbours (points on/near the faceted surface may lie just outside)
            var seen = new HashSet<int>();
            for (int dz = -1; dz <= 1; dz++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int gx = cx + dx, gy = cy + dy, gz = cz + dz;
                        if (gx < 0 || gy < 0 || gz < 0 || gx >= _nx || gy >= _ny || gz >= _nz) continue;
                        List<int>? list = _grid[(gz * _ny + gy) * _nx + gx];
                        if (list == null) continue;
                        foreach (int e in list)
                            if (seen.Add(e)) yield return _result.Elements[e];
                    }
        }

        /// <summary>Displacement vector (mm) at the point.</summary>
        public double[] Displacement(double x, double y, double z)
            => Interpolate(x, y, z, id =>
            {
                var u = _result.Parsed.DisplacementsMm.TryGetValue(id, out var d) ? d : (0.0, 0.0, 0.0);
                return new[] { u.Item1, u.Item2, u.Item3 };
            }, 3);

        /// <summary>Stress tensor (Sxx, Syy, Szz, Sxy, Syz, Szx) in MPa at the point.</summary>
        public double[] Stress(double x, double y, double z)
            => Interpolate(x, y, z, id => _result.Parsed.NodalStressMPa.TryGetValue(id, out double[]? s) ? s : new double[6], 6);

        /// <summary>Von Mises stress from the interpolated nodal von Mises field (used for coarse/fine comparisons).</summary>
        public double VonMisesField(double x, double y, double z)
            => Interpolate(x, y, z, id => new[] { _result.Parsed.NodalVonMisesMPa.GetValueOrDefault(id) }, 1)[0];

        public double VonMises(double x, double y, double z)
        {
            double[] s = Stress(x, y, z);
            return CalculixResultParser.ComputeVonMises(s[0], s[1], s[2], s[3], s[4], s[5]);
        }

        private double[] Interpolate(double x, double y, double z, Func<int, double[]> nodal, int components)
        {
            FemTetElement? best = null;
            double[]? bestL = null;
            double bestOutside = double.MaxValue;

            foreach (FemTetElement el in Candidates(x, y, z))
            {
                double[]? L = Barycentric(el, x, y, z);
                if (L == null) continue;
                double outside = 0.0;
                foreach (double l in L) if (l < 0.0) outside -= l;
                if (outside < bestOutside)
                {
                    bestOutside = outside;
                    best = el;
                    bestL = L;
                    if (outside == 0.0) break;
                }
            }

            if (best == null || bestL == null)
                throw new InvalidOperationException($"Point ({x}, {y}, {z}) is not inside the mesh.");

            // Clamp tiny negative barycentrics of points on the surface and renormalise
            double sum = 0.0;
            for (int i = 0; i < 4; i++) { bestL[i] = Math.Max(0.0, bestL[i]); sum += bestL[i]; }
            for (int i = 0; i < 4; i++) bestL[i] /= sum;

            double[] N = ShapeFunctions(best, bestL);
            var result = new double[components];
            for (int k = 0; k < N.Length; k++)
            {
                double[] v = nodal(best.Nodes[k]);
                for (int c = 0; c < components; c++) result[c] += N[k] * v[c];
            }
            return result;
        }

        private static double[] ShapeFunctions(FemTetElement el, double[] L)
        {
            if (el.Order == 1 || el.Nodes.Length < 10)
                return new[] { L[0], L[1], L[2], L[3] };

            (int A, int B)[] edges = { (0, 1), (1, 2), (2, 0), (0, 3), (1, 3), (2, 3) };
            var N = new double[10];
            for (int i = 0; i < 4; i++) N[i] = L[i] * (2.0 * L[i] - 1.0);
            for (int e = 0; e < 6; e++) N[4 + e] = 4.0 * L[edges[e].A] * L[edges[e].B];
            return N;
        }

        private double[]? Barycentric(FemTetElement el, double x, double y, double z)
        {
            FemNode p0 = _result.Nodes[el.Nodes[0]], p1 = _result.Nodes[el.Nodes[1]], p2 = _result.Nodes[el.Nodes[2]], p3 = _result.Nodes[el.Nodes[3]];
            double[,] m =
            {
                { p1.X - p0.X, p2.X - p0.X, p3.X - p0.X },
                { p1.Y - p0.Y, p2.Y - p0.Y, p3.Y - p0.Y },
                { p1.Z - p0.Z, p2.Z - p0.Z, p3.Z - p0.Z }
            };
            double det = m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
                       - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
                       + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
            if (Math.Abs(det) < 1e-300) return null;

            double bx = x - p0.X, by = y - p0.Y, bz = z - p0.Z;
            // Cramer's rule
            double l1 = (bx * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1]) - m[0, 1] * (by * m[2, 2] - m[1, 2] * bz) + m[0, 2] * (by * m[2, 1] - m[1, 1] * bz)) / det;
            double l2 = (m[0, 0] * (by * m[2, 2] - m[1, 2] * bz) - bx * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0]) + m[0, 2] * (m[1, 0] * bz - by * m[2, 0])) / det;
            double l3 = (m[0, 0] * (m[1, 1] * bz - by * m[2, 1]) - m[0, 1] * (m[1, 0] * bz - by * m[2, 0]) + bx * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0])) / det;
            return new[] { 1.0 - l1 - l2 - l3, l1, l2, l3 };
        }
    }
}
