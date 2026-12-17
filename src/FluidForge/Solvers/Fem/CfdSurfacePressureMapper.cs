using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Single FEM boundary face with its mapped CFD gauge pressure in MPa (N/mm²).
    /// </summary>
    public sealed record FemMappedFacePressure(
        int ElementId,
        string FaceLabel,
        double PressureMPa,
        int C0,
        int C1,
        int C2,
        int[] MidEdgeNodes,
        double AreaMm2,
        double[] OutwardNormal);

    /// <summary>
    /// Outcome of mapping a <see cref="SurfacePressureField"/> onto a FEM boundary zone, including
    /// resultant force and moment conservation diagnostics.
    /// </summary>
    public sealed record CfdPressureMappingResult(
        string Zone,
        IReadOnlyList<FemMappedFacePressure> MappedFaces,
        double ForceError,
        double MomentError,
        double[] FemResultantForceN,
        double[] CfdResultantForceN,
        double[] FemResultantMomentNmm,
        double[] CfdResultantMomentNmm,
        int MatchedCfdFaceCount);

    /// <summary>
    /// Maps solver-agnostic <see cref="SurfacePressureField"/> wall gauge pressures (Pa) onto FEM boundary faces (MPa)
    /// using a uniform 3D spatial hash grid, inverse-distance-weighted k-NN (<c>k = 4</c>), a surface normal
    /// compatibility filter (<c>dot(n_cfd, n_fem) &gt;= 0.2</c>) to prevent thin-wall cross-bleed, and a hard
    /// resultant force &amp; moment conservation gate (<c>&lt;= PressureFieldMaxForceError</c>, default 1%).
    /// </summary>
    public static class CfdSurfacePressureMapper
    {
        public const int DefaultKNearest = 4;
        public const double DefaultMinNormalDot = 0.2;

        // CalculiX C3D4 / C3D10 local face node indices (0-based, matching GmshFemMesher.ExtractBoundaryFaces)
        private static readonly Dictionary<string, (int A, int B, int C, int M0, int M1, int M2)> FaceDefs =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["S1"] = (0, 1, 2, 4, 5, 6),
                ["S2"] = (0, 3, 1, 7, 8, 4),
                ["S3"] = (1, 3, 2, 8, 9, 5),
                ["S4"] = (2, 3, 0, 9, 7, 6)
            };

        /// <summary>
        /// Reconstructs the <see cref="FemSurfaceFace"/> list for <paramref name="zone"/> from
        /// <see cref="FemMeshMeta.ZonePressureFaces"/> (falling back to boundary-face extraction filtered by
        /// <see cref="FemMeshMeta.ZoneNodes"/> when <c>ZonePressureFaces</c> is absent).
        /// </summary>
        public static List<FemSurfaceFace> ExtractZoneSurfaceFaces(
            string zone,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(zone);
            ArgumentNullException.ThrowIfNull(meta);
            ArgumentNullException.ThrowIfNull(nodes);
            ArgumentNullException.ThrowIfNull(elements);

            if (meta.ZonePressureFaces.TryGetValue(zone, out List<FemZoneFace>? zoneFaces) && zoneFaces.Count > 0)
            {
                var elemById = new Dictionary<int, FemTetElement>(elements.Count);
                foreach (FemTetElement el in elements)
                    elemById[el.Id] = el;

                var result = new List<FemSurfaceFace>(zoneFaces.Count);
                foreach (FemZoneFace zf in zoneFaces)
                {
                    if (!elemById.TryGetValue(zf.ElementId, out FemTetElement? el))
                        continue;
                    if (!FaceDefs.TryGetValue(zf.FaceLabel, out var fd))
                        continue;

                    int[] n = el.Nodes;
                    if (n.Length < 4) continue;
                    int c0 = n[fd.A], c1 = n[fd.B], c2 = n[fd.C];
                    int opposite = n[6 - fd.A - fd.B - fd.C];
                    int[] mids = el.Order == 2 && n.Length >= 10
                        ? new[] { n[fd.M0], n[fd.M1], n[fd.M2] }
                        : Array.Empty<int>();

                    FemNode p0 = nodes[c0], p1 = nodes[c1], p2 = nodes[c2], pOpp = nodes[opposite];
                    double area = ComputeTriangleAreaAndNormal(p0, p1, p2, pOpp, out double[] normal);
                    result.Add(new FemSurfaceFace(el.Id, zf.FaceLabel.ToUpperInvariant(), c0, c1, c2, mids, area)
                    {
                        OutwardNormal = normal
                    });
                }
                return result;
            }

            if (!meta.ZoneNodes.TryGetValue(zone, out List<int>? zNodes) || zNodes.Count == 0)
                return new List<FemSurfaceFace>();

            var nodeSet = new HashSet<int>(zNodes);
            List<FemSurfaceFace> allBoundary = GmshFemMesher.ExtractBoundaryFaces(nodes, elements);
            return allBoundary
                .Where(f => nodeSet.Contains(f.C0) && nodeSet.Contains(f.C1) && nodeSet.Contains(f.C2))
                .ToList();
        }

        /// <summary>
        /// Maps <paramref name="field"/> onto <paramref name="femFaces"/> for <paramref name="zone"/> and
        /// enforces the resultant force &amp; moment conservation gate.
        /// Throws <see cref="FemSolveException"/> (<c>FemPressureMappingMismatch</c>) if mapping fails or
        /// either conservation error exceeds <paramref name="maxForceError"/>.
        /// </summary>
        public static CfdPressureMappingResult MapZone(
            SurfacePressureField field,
            string zone,
            IReadOnlyList<FemSurfaceFace> femFaces,
            IReadOnlyDictionary<int, FemNode> nodes,
            double pressureScale = 1.0,
            double maxForceError = 0.01,
            int kNearest = DefaultKNearest,
            double minNormalDot = DefaultMinNormalDot)
        {
            ArgumentNullException.ThrowIfNull(field);
            ArgumentNullException.ThrowIfNull(femFaces);
            ArgumentNullException.ThrowIfNull(nodes);

            if (femFaces.Count == 0)
            {
                throw new FemSolveException(
                    $"FEM pressure mapping for zone '{zone}' failed: zone has 0 boundary faces.",
                    "FemPressureMappingMismatch");
            }
            if (field.Faces.Count == 0)
            {
                throw new FemSolveException(
                    $"FEM pressure mapping for zone '{zone}' failed: CFD surface pressure field has 0 faces.",
                    "FemPressureMappingMismatch");
            }

            kNearest = Math.Max(1, kNearest);
            IReadOnlyList<SurfacePressureFace> cfdFaces = field.Faces;

            // Build uniform 3D spatial hash grid over all CFD faces
            var cfdGrid = new SpatialHashGrid(cfdFaces);

            // Precompute FEM face centroids, zone bounding box, and area-weighted zone centroid
            var femCentroids = new (double X, double Y, double Z)[femFaces.Count];
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            double ox = 0.0, oy = 0.0, oz = 0.0, totalFemArea = 0.0;

            for (int i = 0; i < femFaces.Count; i++)
            {
                FemSurfaceFace f = femFaces[i];
                FemNode a = nodes[f.C0], b = nodes[f.C1], c = nodes[f.C2];
                double cx = (a.X + b.X + c.X) / 3.0;
                double cy = (a.Y + b.Y + c.Y) / 3.0;
                double cz = (a.Z + b.Z + c.Z) / 3.0;
                femCentroids[i] = (cx, cy, cz);

                IncludePoint(a, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
                IncludePoint(b, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
                IncludePoint(c, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);

                if (f.AreaMm2 > 0.0)
                {
                    ox += cx * f.AreaMm2;
                    oy += cy * f.AreaMm2;
                    oz += cz * f.AreaMm2;
                    totalFemArea += f.AreaMm2;
                }
            }

            if (totalFemArea <= 1e-12)
            {
                throw new FemSolveException(
                    $"FEM pressure mapping for zone '{zone}' failed: zone has zero surface area.",
                    "FemPressureMappingMismatch");
            }

            ox /= totalFemArea;
            oy /= totalFemArea;
            oz /= totalFemArea;

            double dxBox = maxX - minX, dyBox = maxY - minY, dzBox = maxZ - minZ;
            double zoneCharLengthMm = Math.Max(Math.Sqrt(dxBox * dxBox + dyBox * dyBox + dzBox * dzBox), 1.0);

            // Map pressure onto every FEM face via IDW k-NN with normal compatibility filter
            var mappedFaces = new List<FemMappedFacePressure>(femFaces.Count);
            double[] femForce = new double[3];
            double[] femMoment = new double[3];

            for (int i = 0; i < femFaces.Count; i++)
            {
                FemSurfaceFace f = femFaces[i];
                var (cx, cy, cz) = femCentroids[i];
                double nx = f.OutwardNormal.Length == 3 ? f.OutwardNormal[0] : 0.0;
                double ny = f.OutwardNormal.Length == 3 ? f.OutwardNormal[1] : 0.0;
                double nz = f.OutwardNormal.Length == 3 ? f.OutwardNormal[2] : 0.0;

                if (!cfdGrid.TryInterpolateIdw(cx, cy, cz, nx, ny, nz, kNearest, minNormalDot, out double pressurePa))
                {
                    throw new FemSolveException(
                        $"FEM pressure mapping for zone '{zone}' failed: no CFD wall face with compatible normal (dot >= {minNormalDot:G3}) found near ({cx:G4}, {cy:G4}, {cz:G4}) mm.",
                        "FemPressureMappingMismatch");
                }

                double pressureMPa = pressurePa * pressureScale * 1e-6;
                mappedFaces.Add(new FemMappedFacePressure(
                    f.ElementId, f.FaceLabel, pressureMPa, f.C0, f.C1, f.C2, f.MidEdgeNodes, f.AreaMm2, f.OutwardNormal));

                double fMag = -pressureMPa * f.AreaMm2; // N (MPa * mm² = N)
                double fx = fMag * nx, fy = fMag * ny, fz = fMag * nz;
                femForce[0] += fx;
                femForce[1] += fy;
                femForce[2] += fz;

                double rx = cx - ox, ry = cy - oy, rz = cz - oz;
                femMoment[0] += ry * fz - rz * fy;
                femMoment[1] += rz * fx - rx * fz;
                femMoment[2] += rx * fy - ry * fx;
            }

            // Build spatial grid over FEM zone faces to match reference CFD faces in the zone footprint + normal filter
            var femGrid = new FemFaceSpatialGrid(femFaces, femCentroids, zoneCharLengthMm);
            double pad = Math.Max(1e-3 * zoneCharLengthMm, 0.05);

            double[] cfdForce = new double[3];
            double[] cfdMoment = new double[3];
            double sumAbsCfdForce = 0.0;
            int matchedCfdCount = 0;

            for (int i = 0; i < cfdFaces.Count; i++)
            {
                SurfacePressureFace cf = cfdFaces[i];
                if (cf.XMm < minX - pad || cf.XMm > maxX + pad ||
                    cf.YMm < minY - pad || cf.YMm > maxY + pad ||
                    cf.ZMm < minZ - pad || cf.ZMm > maxZ + pad)
                {
                    continue;
                }

                if (!femGrid.HasNormalCompatibleNeighbor(cf.XMm, cf.YMm, cf.ZMm, cf.Nx, cf.Ny, cf.Nz, minNormalDot))
                    continue;

                matchedCfdCount++;
                double pMPa = cf.PressurePa * pressureScale * 1e-6;
                double fMag = -pMPa * cf.AreaMm2;
                double fx = fMag * cf.Nx, fy = fMag * cf.Ny, fz = fMag * cf.Nz;

                cfdForce[0] += fx;
                cfdForce[1] += fy;
                cfdForce[2] += fz;
                sumAbsCfdForce += Math.Abs(fMag);

                double rx = cf.XMm - ox, ry = cf.YMm - oy, rz = cf.ZMm - oz;
                cfdMoment[0] += ry * fz - rz * fy;
                cfdMoment[1] += rz * fx - rx * fz;
                cfdMoment[2] += rx * fy - ry * fx;
            }

            if (matchedCfdCount == 0)
            {
                throw new FemSolveException(
                    $"FEM pressure mapping for zone '{zone}' failed: 0 CFD faces matched within zone bounding box and normal filter (dot >= {minNormalDot:G3}).",
                    "FemPressureMappingMismatch");
            }

            double cfdForceNorm = Norm(cfdForce);
            double fDenom = Math.Max(cfdForceNorm, sumAbsCfdForce);
            double forceDiff = NormDiff(femForce, cfdForce);
            double forceErr = fDenom > 1e-12 ? forceDiff / fDenom : (Norm(femForce) > 1e-12 ? 1.0 : 0.0);

            double cfdMomentNorm = Norm(cfdMoment);
            double mDenom = Math.Max(cfdMomentNorm, fDenom * zoneCharLengthMm);
            double momentDiff = NormDiff(femMoment, cfdMoment);
            double momentErr = mDenom > 1e-12 ? momentDiff / mDenom : (Norm(femMoment) > 1e-12 ? 1.0 : 0.0);

            if (!double.IsFinite(forceErr) || !double.IsFinite(momentErr) || forceErr > maxForceError || momentErr > maxForceError)
            {
                throw new FemSolveException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"CFD -> FEM pressure mapping conservation gate failed on zone '{zone}': forceErr = {forceErr:P3}, momentErr = {momentErr:P3} (limit {maxForceError:P2}). F_fem = ({femForce[0]:G5}, {femForce[1]:G5}, {femForce[2]:G5}) N vs F_cfd = ({cfdForce[0]:G5}, {cfdForce[1]:G5}, {cfdForce[2]:G5}) N ({matchedCfdCount} matched CFD face(s))."),
                    "FemPressureMappingMismatch");
            }

            return new CfdPressureMappingResult(
                zone,
                mappedFaces,
                forceErr,
                momentErr,
                femForce,
                cfdForce,
                femMoment,
                cfdMoment,
                matchedCfdCount);
        }

        private static void IncludePoint(
            FemNode p,
            ref double minX, ref double minY, ref double minZ,
            ref double maxX, ref double maxY, ref double maxZ)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Z < minZ) minZ = p.Z;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (p.Z > maxZ) maxZ = p.Z;
        }

        private static double ComputeTriangleAreaAndNormal(
            FemNode a, FemNode b, FemNode c, FemNode opposite, out double[] outwardNormal)
        {
            double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            double nx = uy * vz - uz * vy;
            double ny = uz * vx - ux * vz;
            double nz = ux * vy - uy * vx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len <= 1e-300)
            {
                outwardNormal = new[] { 0.0, 0.0, 0.0 };
                return 0.0;
            }
            double area = 0.5 * len;
            nx /= len; ny /= len; nz /= len;
            double dx = opposite.X - a.X, dy = opposite.Y - a.Y, dz = opposite.Z - a.Z;
            if (nx * dx + ny * dy + nz * dz > 0.0)
            {
                nx = -nx; ny = -ny; nz = -nz;
            }
            outwardNormal = new[] { nx, ny, nz };
            return area;
        }

        private static double Norm(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

        private static double NormDiff(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Uniform 3D spatial hash grid over <see cref="SurfacePressureFace"/> centroids for fast k-NN IDW lookup.
        /// </summary>
        private sealed class SpatialHashGrid
        {
            private readonly IReadOnlyList<SurfacePressureFace> _faces;
            private readonly double _invCellSize;
            private readonly double _cellSize;
            private readonly int _maxSearchRadius;
            private readonly Dictionary<(int, int, int), List<int>> _buckets;

            public SpatialHashGrid(IReadOnlyList<SurfacePressureFace> faces)
            {
                _faces = faces;
                double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                double totalArea = 0.0;

                for (int i = 0; i < faces.Count; i++)
                {
                    SurfacePressureFace f = faces[i];
                    if (f.XMm < minX) minX = f.XMm;
                    if (f.YMm < minY) minY = f.YMm;
                    if (f.ZMm < minZ) minZ = f.ZMm;
                    if (f.XMm > maxX) maxX = f.XMm;
                    if (f.YMm > maxY) maxY = f.YMm;
                    if (f.ZMm > maxZ) maxZ = f.ZMm;
                    totalArea += Math.Max(0.0, f.AreaMm2);
                }

                double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
                double diag = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                double avgSpacing = Math.Sqrt(Math.Max(totalArea / Math.Max(1, faces.Count), 1e-6));
                _cellSize = Math.Max(Math.Max(avgSpacing * 2.0, diag / 64.0), 1e-3);
                _invCellSize = 1.0 / _cellSize;
                _maxSearchRadius = Math.Min(12, Math.Max(2, (int)Math.Ceiling(Math.Max(dx, Math.Max(dy, dz)) * _invCellSize)));

                _buckets = new Dictionary<(int, int, int), List<int>>(Math.Min(faces.Count, 16384));
                for (int i = 0; i < faces.Count; i++)
                {
                    var key = CellOf(faces[i].XMm, faces[i].YMm, faces[i].ZMm);
                    if (!_buckets.TryGetValue(key, out List<int>? list))
                        _buckets[key] = list = new List<int>(4);
                    list.Add(i);
                }
            }

            private (int X, int Y, int Z) CellOf(double x, double y, double z)
                => ((int)Math.Floor(x * _invCellSize), (int)Math.Floor(y * _invCellSize), (int)Math.Floor(z * _invCellSize));

            public bool TryInterpolateIdw(
                double x, double y, double z,
                double nx, double ny, double nz,
                int k,
                double minNormalDot,
                out double pressurePa)
            {
                pressurePa = 0.0;
                var best = new List<(double DistSq, double Pressure)>(k + 1);
                var (cx, cy, cz) = CellOf(x, y, z);

                int stopRadius = _maxSearchRadius;
                for (int r = 0; r <= stopRadius; r++)
                {
                    for (int iz = cz - r; iz <= cz + r; iz++)
                    {
                        for (int iy = cy - r; iy <= cy + r; iy++)
                        {
                            for (int ix = cx - r; ix <= cx + r; ix++)
                            {
                                if (r > 0 && Math.Abs(ix - cx) < r && Math.Abs(iy - cy) < r && Math.Abs(iz - cz) < r)
                                    continue;

                                if (!_buckets.TryGetValue((ix, iy, iz), out List<int>? bucket))
                                    continue;

                                for (int b = 0; b < bucket.Count; b++)
                                {
                                    SurfacePressureFace cf = _faces[bucket[b]];
                                    double dot = cf.Nx * nx + cf.Ny * ny + cf.Nz * nz;
                                    if (dot < minNormalDot)
                                        continue;

                                    double dx = cf.XMm - x, dy = cf.YMm - y, dz = cf.ZMm - z;
                                    double dSq = dx * dx + dy * dy + dz * dz;
                                    InsertTopK(best, k, dSq, cf.PressurePa);
                                }
                            }
                        }
                    }

                    if (best.Count == k)
                    {
                        double maxDist = Math.Sqrt(best[k - 1].DistSq);
                        int neededRadius = (int)Math.Ceiling(maxDist * _invCellSize) + 1;
                        if (neededRadius < stopRadius)
                            stopRadius = neededRadius;
                        if (r >= neededRadius)
                            break;
                    }
                }

                // Fallback full scan if expanding rings did not reach k normal-compatible neighbors
                if (best.Count < k)
                {
                    best.Clear();
                    for (int i = 0; i < _faces.Count; i++)
                    {
                        SurfacePressureFace cf = _faces[i];
                        double dot = cf.Nx * nx + cf.Ny * ny + cf.Nz * nz;
                        if (dot < minNormalDot)
                            continue;

                        double dx = cf.XMm - x, dy = cf.YMm - y, dz = cf.ZMm - z;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        InsertTopK(best, k, dSq, cf.PressurePa);
                    }
                }

                if (best.Count == 0)
                    return false;

                // Exact-match shortcut (distance <= 1e-9 mm)
                double exactSum = 0.0;
                int exactCount = 0;
                for (int i = 0; i < best.Count; i++)
                {
                    if (best[i].DistSq <= 1e-18)
                    {
                        exactSum += best[i].Pressure;
                        exactCount++;
                    }
                }
                if (exactCount > 0)
                {
                    pressurePa = exactSum / exactCount;
                    return true;
                }

                double wSum = 0.0, wpSum = 0.0;
                for (int i = 0; i < best.Count; i++)
                {
                    double w = 1.0 / best[i].DistSq;
                    wSum += w;
                    wpSum += w * best[i].Pressure;
                }

                pressurePa = wpSum / wSum;
                return double.IsFinite(pressurePa);
            }

            private static void InsertTopK(List<(double DistSq, double Pressure)> best, int k, double distSq, double pressure)
            {
                if (best.Count == k && distSq >= best[k - 1].DistSq)
                    return;

                int idx = best.Count;
                while (idx > 0 && distSq < best[idx - 1].DistSq)
                    idx--;

                if (best.Count < k)
                    best.Insert(idx, (distSq, pressure));
                else
                {
                    best.Insert(idx, (distSq, pressure));
                    best.RemoveAt(k);
                }
            }
        }

        /// <summary>
        /// Spatial hash grid over FEM zone faces to test normal compatibility of candidate CFD faces.
        /// </summary>
        private sealed class FemFaceSpatialGrid
        {
            private readonly IReadOnlyList<FemSurfaceFace> _faces;
            private readonly (double X, double Y, double Z)[] _centroids;
            private readonly double _invCellSize;
            private readonly Dictionary<(int, int, int), List<int>> _buckets;

            public FemFaceSpatialGrid(
                IReadOnlyList<FemSurfaceFace> faces,
                (double X, double Y, double Z)[] centroids,
                double zoneCharLengthMm)
            {
                _faces = faces;
                _centroids = centroids;
                double totalArea = faces.Sum(f => Math.Max(0.0, f.AreaMm2));
                double avgSpacing = Math.Sqrt(Math.Max(totalArea / Math.Max(1, faces.Count), 1e-6));
                double cellSize = Math.Max(Math.Max(avgSpacing * 2.0, zoneCharLengthMm / 32.0), 1e-3);
                _invCellSize = 1.0 / cellSize;

                _buckets = new Dictionary<(int, int, int), List<int>>(Math.Min(faces.Count, 8192));
                for (int i = 0; i < faces.Count; i++)
                {
                    var key = CellOf(centroids[i].X, centroids[i].Y, centroids[i].Z);
                    if (!_buckets.TryGetValue(key, out List<int>? list))
                        _buckets[key] = list = new List<int>(4);
                    list.Add(i);
                }
            }

            private (int X, int Y, int Z) CellOf(double x, double y, double z)
                => ((int)Math.Floor(x * _invCellSize), (int)Math.Floor(y * _invCellSize), (int)Math.Floor(z * _invCellSize));

            public bool HasNormalCompatibleNeighbor(double x, double y, double z, double nx, double ny, double nz, double minNormalDot)
            {
                var (cx, cy, cz) = CellOf(x, y, z);
                int bestIdx = -1;
                double bestDistSq = double.PositiveInfinity;

                for (int r = 0; r <= 2 && bestIdx < 0; r++)
                {
                    for (int iz = cz - r; iz <= cz + r; iz++)
                    {
                        for (int iy = cy - r; iy <= cy + r; iy++)
                        {
                            for (int ix = cx - r; ix <= cx + r; ix++)
                            {
                                if (r > 0 && Math.Abs(ix - cx) < r && Math.Abs(iy - cy) < r && Math.Abs(iz - cz) < r)
                                    continue;
                                if (!_buckets.TryGetValue((ix, iy, iz), out List<int>? bucket))
                                    continue;

                                for (int b = 0; b < bucket.Count; b++)
                                {
                                    int idx = bucket[b];
                                    var c = _centroids[idx];
                                    double dx = c.X - x, dy = c.Y - y, dz = c.Z - z;
                                    double dSq = dx * dx + dy * dy + dz * dz;
                                    if (dSq < bestDistSq)
                                    {
                                        bestDistSq = dSq;
                                        bestIdx = idx;
                                    }
                                }
                            }
                        }
                    }
                }

                if (bestIdx < 0)
                {
                    for (int i = 0; i < _faces.Count; i++)
                    {
                        var c = _centroids[i];
                        double dx = c.X - x, dy = c.Y - y, dz = c.Z - z;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestIdx = i;
                        }
                    }
                }

                if (bestIdx < 0) return false;
                double[] fn = _faces[bestIdx].OutwardNormal;
                if (fn.Length != 3) return false;
                return fn[0] * nx + fn[1] * ny + fn[2] * nz >= minNormalDot;
            }
        }
    }
}
