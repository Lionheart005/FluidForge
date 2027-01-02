using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Structured outcome of <see cref="StlSurfaceRemesher"/> surface decimation and geometry-preservation checks.
    /// </summary>
    public sealed record SurfaceRemeshResult(
        string OutputStlPath,
        int OriginalFacets,
        int RemeshedFacets,
        double OriginalVolumeMm3,
        double RemeshedVolumeMm3,
        double VolumeRelError,
        double MaxDeviationMm,
        bool IsWatertight,
        bool Succeeded,
        string? FailureReason);

    /// <summary>
    /// Pure-C#, 100% deterministic Garland-Heckbert Quadric Error Metric (QEM) surface remesher
    /// with topological link-condition preservation, normal-flip guard (&lt; 60°), sliver/aspect-ratio guard,
    /// optional volume-preserving Taubin smoothing, and hard watertightness / ±1% volume preservation gates.
    /// </summary>
    public static class StlSurfaceRemesher
    {
        /// <summary>Default vertex welding quantization tolerance (mm).</summary>
        public const double DefaultWeldToleranceMm = 1e-5;

        /// <summary>Default maximum allowed relative volume change (1%).</summary>
        public const double DefaultMaxVolumeRelError = 0.01;

        /// <summary>cos(60°): dot(n_old, n_new) must stay strictly above this value during any edge collapse.</summary>
        private const double MinNormalDotCollapse = 0.5;

        /// <summary>-cos(10°): adjacent faces sharing an edge must never fold back to within 10° of each other (prevents Gmsh facet overlap).</summary>
        private const double MinAdjacentNormalDot = -0.984807753012208;

        /// <summary>sin(8°): minimum triangle angle threshold for the sliver guard.</summary>
        private const double MinAngleSinThreshold = 0.13917310096006544;

        /// <summary>Maximum allowed triangle aspect ratio (longestEdge / minAltitude = longestEdge² / (2·area)).</summary>
        private const double MaxAspectRatioThreshold = 12.0;

        /// <summary>cos(30°): vertices with incident dihedral angles exceeding 30° are treated as sharp features during Taubin smoothing.</summary>
        private const double SharpFeatureCosThreshold = 0.8660254037844386;

        /// <summary>cos(30°): maximum allowed normal rotation during a Taubin smoothing move.</summary>
        private const double MinNormalDotTaubin = 0.8660254037844386;

        /// <summary>Taubin smoothing pass-band parameters (non-shrinking low-pass filter).</summary>
        private const double TaubinLambda = 0.33;
        private const double TaubinMu = -0.34;

        /// <summary>
        /// Decimates an input binary or ASCII STL to <paramref name="targetEdgeMm"/> and writes the remeshed
        /// binary STL to <paramref name="outputStlPath"/> (never overwriting the input unless explicitly the same path).
        /// </summary>
        public static SurfaceRemeshResult Remesh(
            string inputStlPath,
            string outputStlPath,
            double targetEdgeMm,
            double? maxErrorMm = null,
            int taubinIterations = 2,
            double maxVolumeRelError = DefaultMaxVolumeRelError,
            double weldToleranceMm = DefaultWeldToleranceMm)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(inputStlPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputStlPath);
            if (!File.Exists(inputStlPath))
            {
                return new SurfaceRemeshResult(
                    outputStlPath, 0, 0, 0, 0, double.PositiveInfinity, 0, false, false,
                    $"Input STL not found: '{inputStlPath}'.");
            }

            IReadOnlyList<StlTriangle> triangles = ReadStlTriangles(inputStlPath);
            return Remesh(triangles, outputStlPath, targetEdgeMm, maxErrorMm, taubinIterations, maxVolumeRelError, weldToleranceMm);
        }

        /// <summary>
        /// Decimates an in-memory triangle soup to <paramref name="targetEdgeMm"/> and writes the remeshed
        /// binary STL to <paramref name="outputStlPath"/>.
        /// </summary>
        public static SurfaceRemeshResult Remesh(
            IReadOnlyList<StlTriangle> triangles,
            string outputStlPath,
            double targetEdgeMm,
            double? maxErrorMm = null,
            int taubinIterations = 2,
            double maxVolumeRelError = DefaultMaxVolumeRelError,
            double weldToleranceMm = DefaultWeldToleranceMm)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputStlPath);
            if (!(targetEdgeMm > 0.0) || !double.IsFinite(targetEdgeMm))
            {
                return new SurfaceRemeshResult(
                    outputStlPath, triangles.Count, 0, 0, 0, double.PositiveInfinity, 0, false, false,
                    $"Invalid target edge length: {targetEdgeMm}.");
            }

            double effectiveMaxErr = maxErrorMm is double me && me > 0.0 && double.IsFinite(me)
                ? me
                : 0.25 * targetEdgeMm;
            return RemeshCore(triangles, outputStlPath, null, targetEdgeMm, effectiveMaxErr / targetEdgeMm,
                taubinIterations, maxVolumeRelError, weldToleranceMm);
        }

        /// <summary>
        /// WP 7.5-FEM.3B: locally adaptive decimation. Every welded input vertex gets its own target edge length
        /// <paramref name="targetEdgeAt"/>(x) (the FEM mesher passes 0.8 · h(x) of the combined local size field) and its own
        /// error bound <paramref name="maxErrorRatio"/> · targetEdge(x). An edge uses the smaller target of its two end
        /// points; a collapsed vertex keeps the smaller one. Massive regions are decimated strongly while thin ribs and
        /// small fillets keep fine edges. All hard gates (watertight 2-manifold, volume, measured deviation) are unchanged.
        /// </summary>
        public static SurfaceRemeshResult RemeshAdaptive(
            IReadOnlyList<StlTriangle> triangles,
            string outputStlPath,
            Func<Vector3, double> targetEdgeAt,
            double maxErrorRatio = 0.25,
            int taubinIterations = 2,
            double maxVolumeRelError = DefaultMaxVolumeRelError,
            double weldToleranceMm = DefaultWeldToleranceMm)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            ArgumentNullException.ThrowIfNull(targetEdgeAt);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputStlPath);
            if (!(maxErrorRatio > 0.0) || !double.IsFinite(maxErrorRatio))
                maxErrorRatio = 0.25;
            return RemeshCore(triangles, outputStlPath, targetEdgeAt, 0.0, maxErrorRatio, taubinIterations, maxVolumeRelError, weldToleranceMm);
        }

        private static SurfaceRemeshResult RemeshCore(
            IReadOnlyList<StlTriangle> triangles,
            string outputStlPath,
            Func<Vector3, double>? targetEdgeAt,
            double uniformTargetEdgeMm,
            double errRatio,
            int taubinIterations,
            double maxVolumeRelError,
            double weldToleranceMm)
        {
            int origFacets = triangles.Count;
            if (origFacets < 4)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, 0, 0, 0, double.PositiveInfinity, 0, false, false,
                    $"Input STL has too few facets ({origFacets}).");
            }

            // 1. Deterministic vertex welding & face array construction (adaptive: a finer tolerance is used when the
            //    requested one collapses valid micro edges into non-manifold edges, see ISO4401 bug #10)
            MeshState mesh = BuildMeshAdaptive(triangles, weldToleranceMm, out _);
            if (mesh.AliveFaceCount < 4)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, 0, 0, 0, double.PositiveInfinity, 0, false, false,
                    "Input STL collapsed to fewer than 4 valid facets after vertex welding.");
            }

            // Per-vertex target edge length (uniform or from the local size field)
            double targetEdgeMm = 0.0;
            for (int v = 0; v < mesh.VertCount; v++)
            {
                double t = uniformTargetEdgeMm;
                if (targetEdgeAt != null)
                    t = targetEdgeAt(new Vector3((float)mesh.Vx[v], (float)mesh.Vy[v], (float)mesh.Vz[v]));
                if (!(t > 0.0) || !double.IsFinite(t))
                {
                    return new SurfaceRemeshResult(
                        outputStlPath, origFacets, 0, 0, 0, double.PositiveInfinity, 0, false, false,
                        $"Invalid target edge length: {t}.");
                }
                mesh.VTarget[v] = t;
                if (t > targetEdgeMm) targetEdgeMm = t;
            }

            double origSignedVol = mesh.ComputeSignedVolume();
            double origVol = Math.Abs(origSignedVol);
            if (origVol <= 1e-9)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, 0, origVol, 0, double.PositiveInfinity, 0, false, false,
                    "Input STL has near-zero enclosed volume.");
            }

            // Seal microscopic Marching-Cubes / float32 pinholes (small closed loops <= 8 edges, diameter <= min(1.0, 0.5*targetEdge))
            double maxHoleDiagMm = Math.Min(1.0, 0.5 * targetEdgeMm);
            mesh.TrySealMicroHoles(maxHoleDiagMm);

            // Lock non-manifold or boundary vertices so QEM never corrupts non-manifold defects
            bool inputWatertight = mesh.MarkNonManifoldVertices();
            if (!inputWatertight)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, mesh.AliveFaceCount, origVol, origVol, 0.0, 0.0, false, false,
                    "Input STL is not watertight / 2-manifold.");
            }

            // 2. Initialize area-weighted Garland-Heckbert quadrics
            mesh.InitializeQuadrics();

            // 3. QEM Edge Collapse loop
            RunQemCollapse(mesh, errRatio);

            // 3b. Collapse residual short edges (< 20% of the local target edge, e.g. 0.02-0.45 mm PicoGK voxel wrinkles)
            //     and eliminate obtuse/needle slivers via Delaunay edge flips so Gmsh Direct Surface Loop
            //     never has to attach a target-sized 3D tet to a tiny surface edge.
            CollapseMicroEdges(mesh, 0.20, errRatio);
            RunDelaunayEdgeFlips(mesh, passes: 3);
            CollapseSevereSlivers(mesh, 2.0 * errRatio);
            RunDelaunayEdgeFlips(mesh, passes: 2);

            // 4. Optional volume-preserving Taubin smoothing (with rollback if volume gate would be violated)
            if (taubinIterations > 0)
            {
                double[] backupX = (double[])mesh.Vx.Clone();
                double[] backupY = (double[])mesh.Vy.Clone();
                double[] backupZ = (double[])mesh.Vz.Clone();

                RunTaubinSmoothing(mesh, taubinIterations, Math.Min(errRatio, 0.2));

                double postTaubinVol = Math.Abs(mesh.ComputeSignedVolume());
                double postTaubinRelErr = Math.Abs(postTaubinVol - origVol) / origVol;
                if (postTaubinRelErr > maxVolumeRelError)
                {
                    Array.Copy(backupX, mesh.Vx, backupX.Length);
                    Array.Copy(backupY, mesh.Vy, backupY.Length);
                    Array.Copy(backupZ, mesh.Vz, backupZ.Length);
                }
            }

            // 5. Extract output triangles & verify hard gates (watertightness, volume, deviation)
            List<StlTriangle> outTriangles = mesh.ExtractTriangles();
            int remeshedFacets = outTriangles.Count;
            if (remeshedFacets < 4)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, remeshedFacets, origVol, 0.0, 1.0, 0.0, false, false,
                    "Remeshing produced fewer than 4 facets.");
            }

            bool isWatertight = mesh.VerifyWatertightManifold();
            double newVol = Math.Abs(mesh.ComputeSignedVolume());
            double volRelErr = Math.Abs(newVol - origVol) / origVol;
            double maxDevMm = ComputeMaxDeviationMm(triangles, mesh, outTriangles);

            if (!isWatertight)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, remeshedFacets, origVol, newVol, volRelErr, maxDevMm, false, false,
                    "Remeshed surface failed watertight 2-manifold check.");
            }

            if (volRelErr > maxVolumeRelError)
            {
                return new SurfaceRemeshResult(
                    outputStlPath, origFacets, remeshedFacets, origVol, newVol, volRelErr, maxDevMm, true, false,
                    string.Create(CultureInfo.InvariantCulture,
                        $"Volume relative error {volRelErr * 100.0:F3}% exceeded gate {maxVolumeRelError * 100.0:F2}%."));
            }

            string? outDir = Path.GetDirectoryName(outputStlPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);
            StlWriter.WriteBinary(outputStlPath, outTriangles);

            return new SurfaceRemeshResult(
                outputStlPath,
                origFacets,
                remeshedFacets,
                origVol,
                newVol,
                volRelErr,
                maxDevMm,
                IsWatertight: true,
                Succeeded: true,
                FailureReason: null);
        }

        /// <summary>Reads binary or ASCII STL triangles.</summary>
        public static IReadOnlyList<StlTriangle> ReadStlTriangles(string path)
        {
            IReadOnlyList<StlTriangle> binary = StlWriter.ReadTriangles(path);
            if (binary.Count > 0)
                return binary;

            var ascii = new List<StlTriangle>();
            var verts = new List<Vector3>(3);
            foreach (string rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    verts.Add(new Vector3(x, y, z));
                    if (verts.Count == 3)
                    {
                        ascii.Add(new StlTriangle(verts[0], verts[1], verts[2]));
                        verts.Clear();
                    }
                }
            }
            return ascii;
        }

        // ---------------- Internal Mesh Representation ----------------

        private struct Quadric
        {
            public double Q00, Q01, Q02, Q03;
            public double Q11, Q12, Q13;
            public double Q22, Q23;
            public double Q33;

            public void AddPlane(double nx, double ny, double nz, double d, double weight)
            {
                double wnx = weight * nx;
                double wny = weight * ny;
                double wnz = weight * nz;
                double wd = weight * d;

                Q00 += wnx * nx; Q01 += wnx * ny; Q02 += wnx * nz; Q03 += wnx * d;
                Q11 += wny * ny; Q12 += wny * nz; Q13 += wny * d;
                Q22 += wnz * nz; Q23 += wnz * d;
                Q33 += wd * d;
            }

            public static Quadric Add(in Quadric a, in Quadric b) => new()
            {
                Q00 = a.Q00 + b.Q00, Q01 = a.Q01 + b.Q01, Q02 = a.Q02 + b.Q02, Q03 = a.Q03 + b.Q03,
                Q11 = a.Q11 + b.Q11, Q12 = a.Q12 + b.Q12, Q13 = a.Q13 + b.Q13,
                Q22 = a.Q22 + b.Q22, Q23 = a.Q23 + b.Q23,
                Q33 = a.Q33 + b.Q33
            };

            public readonly double Evaluate(double x, double y, double z)
                => Q00 * x * x + 2.0 * Q01 * x * y + 2.0 * Q02 * x * z + 2.0 * Q03 * x
                 + Q11 * y * y + 2.0 * Q12 * y * z + 2.0 * Q13 * y
                 + Q22 * z * z + 2.0 * Q23 * z
                 + Q33;

            public readonly bool TrySolveOptimal(out double x, out double y, out double z)
            {
                // Symmetric 3x3 Cramers rule for A * p = -b
                double a00 = Q00, a01 = Q01, a02 = Q02;
                double a11 = Q11, a12 = Q12, a22 = Q22;

                double c00 = a11 * a22 - a12 * a12;
                double c01 = a02 * a12 - a01 * a22;
                double c02 = a01 * a12 - a02 * a11;
                double det = a00 * c00 + a01 * c01 + a02 * c02;

                double trace = a00 + a11 + a22;
                double scale = trace * trace * trace;
                if (Math.Abs(det) <= 1e-10 * Math.Max(1e-30, scale))
                {
                    x = y = z = 0.0;
                    return false;
                }

                double c11 = a00 * a22 - a02 * a02;
                double c12 = a01 * a02 - a00 * a12;
                double c22 = a00 * a11 - a01 * a01;

                double b0 = -Q03, b1 = -Q13, b2 = -Q23;
                double invDet = 1.0 / det;
                x = (c00 * b0 + c01 * b1 + c02 * b2) * invDet;
                y = (c01 * b0 + c11 * b1 + c12 * b2) * invDet;
                z = (c02 * b0 + c12 * b1 + c22 * b2) * invDet;
                return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
            }
        }

        private readonly struct EdgeItem
        {
            public readonly int U;
            public readonly int V;
            public readonly int VerU;
            public readonly int VerV;

            public EdgeItem(int u, int v, int verU, int verV)
            {
                U = u;
                V = v;
                VerU = verU;
                VerV = verV;
            }
        }

        private readonly struct EdgePriority : IComparable<EdgePriority>
        {
            public readonly float CostMm;
            public readonly float EdgeLenMm;
            public readonly int U;
            public readonly int V;

            public EdgePriority(double costMm, double edgeLenMm, int u, int v)
            {
                CostMm = (float)costMm;
                EdgeLenMm = (float)edgeLenMm;
                U = u;
                V = v;
            }

            public int CompareTo(EdgePriority other)
            {
                int c = CostMm.CompareTo(other.CostMm);
                if (c != 0) return c;
                c = EdgeLenMm.CompareTo(other.EdgeLenMm);
                if (c != 0) return c;
                c = U.CompareTo(other.U);
                return c != 0 ? c : V.CompareTo(other.V);
            }
        }

        private sealed class MeshState
        {
            public double[] Vx;
            public double[] Vy;
            public double[] Vz;
            public bool[] VertAlive;
            public bool[] VertLocked;
            public int[] VertVersion;

            /// <summary>Local target edge length per vertex (mm); an edge uses the smaller value of its end points.</summary>
            public double[] VTarget;
            public Quadric[] Quadrics;
            public double[] QWeight;
            public int VertCount;

            public int[] F0;
            public int[] F1;
            public int[] F2;
            public bool[] FaceAlive;
            public int FaceCount;
            public int AliveFaceCount;

            // Intrusive singly-linked list of incident faces per vertex (zero allocations during collapse)
            public int[] VHead;
            public int[] VfFace;
            public int[] VfNext;

            public MeshState(int vCount, int fCount)
            {
                VertCount = vCount;
                FaceCount = fCount;
                AliveFaceCount = fCount;

                Vx = new double[vCount];
                Vy = new double[vCount];
                Vz = new double[vCount];
                VertAlive = new bool[vCount];
                VertLocked = new bool[vCount];
                VertVersion = new int[vCount];
                VTarget = new double[vCount];
                Quadrics = new Quadric[vCount];
                QWeight = new double[vCount];

                F0 = new int[fCount];
                F1 = new int[fCount];
                F2 = new int[fCount];
                FaceAlive = new bool[fCount];

                VHead = new int[vCount];
                Array.Fill(VHead, -1);
                VfFace = new int[3 * fCount];
                VfNext = new int[3 * fCount];
            }

            public double ComputeSignedVolume()
            {
                double vol6 = 0.0;
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    double bx = Vx[b], by = Vy[b], bz = Vz[b];
                    double cx = Vx[c], cy = Vy[c], cz = Vz[c];
                    double crx = by * cz - bz * cy;
                    double cry = bz * cx - bx * cz;
                    double crz = bx * cy - by * cx;
                    vol6 += Vx[a] * crx + Vy[a] * cry + Vz[a] * crz;
                }
                return vol6 / 6.0;
            }

            public void TrySealMicroHoles(double maxLoopDiameterMm)
            {
                if (maxLoopDiameterMm <= 0.0) return;

                int heCount = AliveFaceCount * 3;
                long[] halfEdges = new long[heCount];
                int k = 0;
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    halfEdges[k++] = PackHalfEdge(a, b);
                    halfEdges[k++] = PackHalfEdge(b, c);
                    halfEdges[k++] = PackHalfEdge(c, a);
                }

                Array.Sort(halfEdges, 0, k);

                // Collect open half-edges (u -> v) that have no twin (v -> u).
                // The hole boundary loop traverses the reverse direction (v -> u).
                var nextInHole = new Dictionary<int, List<int>>();
                for (int i = 0; i < k; i++)
                {
                    long he = halfEdges[i];
                    int u = (int)(he >> 32);
                    int v = (int)(he & 0xFFFFFFFFL);
                    if (Array.BinarySearch(halfEdges, 0, k, PackHalfEdge(v, u)) < 0)
                    {
                        if (!nextInHole.TryGetValue(v, out List<int>? list))
                        {
                            list = new List<int>(2);
                            nextInHole[v] = list;
                        }
                        list.Add(u);
                    }
                }

                if (nextInHole.Count == 0) return;

                var visitedEdges = new HashSet<long>();
                var newFaces = new List<(int A, int B, int C)>();
                double maxDiagSq = maxLoopDiameterMm * maxLoopDiameterMm;

                // Deterministic iteration order over boundary vertices
                var startVerts = new List<int>(nextInHole.Keys);
                startVerts.Sort();

                foreach (int start in startVerts)
                {
                    List<int> outs = nextInHole[start];
                    outs.Sort();
                    foreach (int firstNext in outs)
                    {
                        long firstKey = PackHalfEdge(start, firstNext);
                        if (!visitedEdges.Add(firstKey)) continue;

                        var loop = new List<int>(8) { start, firstNext };
                        int curr = firstNext;
                        bool closed = false;
                        while (loop.Count <= 8)
                        {
                            if (!nextInHole.TryGetValue(curr, out List<int>? nexts)) break;
                            int chosen = -1;
                            for (int i = 0; i < nexts.Count; i++)
                            {
                                int cand = nexts[i];
                                if (cand == start)
                                {
                                    chosen = cand;
                                    break;
                                }
                                if (!visitedEdges.Contains(PackHalfEdge(curr, cand)))
                                {
                                    chosen = cand;
                                    break;
                                }
                            }
                            if (chosen < 0) break;
                            visitedEdges.Add(PackHalfEdge(curr, chosen));
                            if (chosen == start)
                            {
                                closed = true;
                                break;
                            }
                            loop.Add(chosen);
                            curr = chosen;
                        }

                        if (!closed || loop.Count < 3 || loop.Count > 8)
                            continue;

                        // Check bounding diameter of the loop
                        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
                        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
                        for (int i = 0; i < loop.Count; i++)
                        {
                            int vi = loop[i];
                            if (Vx[vi] < minX) minX = Vx[vi];
                            if (Vy[vi] < minY) minY = Vy[vi];
                            if (Vz[vi] < minZ) minZ = Vz[vi];
                            if (Vx[vi] > maxX) maxX = Vx[vi];
                            if (Vy[vi] > maxY) maxY = Vy[vi];
                            if (Vz[vi] > maxZ) maxZ = Vz[vi];
                        }
                        double ddx = maxX - minX, ddy = maxY - minY, ddz = maxZ - minZ;
                        if (ddx * ddx + ddy * ddy + ddz * ddz > maxDiagSq)
                            continue;

                        // Seal micro-hole with fan triangles along loop winding (v0, v_i, v_{i+1})
                        int v0 = loop[0];
                        for (int i = 1; i + 1 < loop.Count; i++)
                        {
                            int vi = loop[i];
                            int vj = loop[i + 1];
                            if (v0 != vi && vi != vj && vj != v0)
                                newFaces.Add((v0, vi, vj));
                        }
                    }
                }

                if (newFaces.Count == 0) return;

                int oldCount = FaceCount;
                int newCount = oldCount + newFaces.Count;
                Array.Resize(ref F0, newCount);
                Array.Resize(ref F1, newCount);
                Array.Resize(ref F2, newCount);
                Array.Resize(ref FaceAlive, newCount);
                int oldNodeCount = VfFace.Length;
                Array.Resize(ref VfFace, oldNodeCount + 3 * newFaces.Count);
                Array.Resize(ref VfNext, oldNodeCount + 3 * newFaces.Count);

                int nodeIdx = oldNodeCount;
                for (int i = 0; i < newFaces.Count; i++)
                {
                    int f = oldCount + i;
                    (int a, int b, int c) = newFaces[i];
                    F0[f] = a; F1[f] = b; F2[f] = c;
                    FaceAlive[f] = true;

                    VfFace[nodeIdx] = f; VfNext[nodeIdx] = VHead[a]; VHead[a] = nodeIdx++;
                    VfFace[nodeIdx] = f; VfNext[nodeIdx] = VHead[b]; VHead[b] = nodeIdx++;
                    VfFace[nodeIdx] = f; VfNext[nodeIdx] = VHead[c]; VHead[c] = nodeIdx++;
                }

                FaceCount = newCount;
                AliveFaceCount += newFaces.Count;
            }

            public bool MarkNonManifoldVertices()
            {
                int heCount = AliveFaceCount * 3;
                long[] halfEdges = new long[heCount];
                int k = 0;
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    halfEdges[k++] = PackHalfEdge(a, b);
                    halfEdges[k++] = PackHalfEdge(b, c);
                    halfEdges[k++] = PackHalfEdge(c, a);
                }

                Array.Sort(halfEdges, 0, k);
                bool watertight = true;

                // Every directed half-edge (u, v) must appear exactly once and have opposite (v, u) exactly once
                int i = 0;
                while (i < k)
                {
                    long he = halfEdges[i];
                    int runEnd = i + 1;
                    while (runEnd < k && halfEdges[runEnd] == he)
                        runEnd++;

                    int u = (int)(he >> 32);
                    int v = (int)(he & 0xFFFFFFFFL);
                    if (runEnd - i > 1)
                    {
                        watertight = false;
                        VertLocked[u] = true;
                        VertLocked[v] = true;
                    }
                    else
                    {
                        long opp = PackHalfEdge(v, u);
                        if (Array.BinarySearch(halfEdges, 0, k, opp) < 0)
                        {
                            watertight = false;
                            VertLocked[u] = true;
                            VertLocked[v] = true;
                        }
                    }
                    i = runEnd;
                }

                return watertight;
            }

            public bool VerifyWatertightManifold()
            {
                int count = 0;
                for (int f = 0; f < FaceCount; f++)
                    if (FaceAlive[f]) count++;
                if (count < 4) return false;

                long[] halfEdges = new long[count * 3];
                int k = 0;
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    if (a == b || b == c || c == a) return false;
                    halfEdges[k++] = PackHalfEdge(a, b);
                    halfEdges[k++] = PackHalfEdge(b, c);
                    halfEdges[k++] = PackHalfEdge(c, a);
                }

                Array.Sort(halfEdges, 0, k);
                for (int i = 0; i < k; i++)
                {
                    if (i > 0 && halfEdges[i] == halfEdges[i - 1])
                        return false;
                    long he = halfEdges[i];
                    int u = (int)(he >> 32);
                    int v = (int)(he & 0xFFFFFFFFL);
                    if (Array.BinarySearch(halfEdges, 0, k, PackHalfEdge(v, u)) < 0)
                        return false;
                }
                return true;
            }

            public void InitializeQuadrics()
            {
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    double ax = Vx[a], ay = Vy[a], az = Vz[a];
                    double ux = Vx[b] - ax, uy = Vy[b] - ay, uz = Vz[b] - az;
                    double vx = Vx[c] - ax, vy = Vy[c] - ay, vz = Vz[c] - az;
                    double nx = uy * vz - uz * vy;
                    double ny = uz * vx - ux * vz;
                    double nz = ux * vy - uy * vx;
                    double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len <= 1e-18) continue;

                    double invLen = 1.0 / len;
                    nx *= invLen; ny *= invLen; nz *= invLen;
                    double d = -(nx * ax + ny * ay + nz * az);
                    double area = 0.5 * len;

                    Quadrics[a].AddPlane(nx, ny, nz, d, area);
                    Quadrics[b].AddPlane(nx, ny, nz, d, area);
                    Quadrics[c].AddPlane(nx, ny, nz, d, area);
                    QWeight[a] += area;
                    QWeight[b] += area;
                    QWeight[c] += area;
                }
            }

            public List<StlTriangle> ExtractTriangles()
            {
                var list = new List<StlTriangle>(AliveFaceCount);
                for (int f = 0; f < FaceCount; f++)
                {
                    if (!FaceAlive[f]) continue;
                    int a = F0[f], b = F1[f], c = F2[f];
                    list.Add(new StlTriangle(
                        new Vector3((float)Vx[a], (float)Vy[a], (float)Vz[a]),
                        new Vector3((float)Vx[b], (float)Vy[b], (float)Vz[b]),
                        new Vector3((float)Vx[c], (float)Vy[c], (float)Vz[c])));
                }
                return list;
            }

            public static long PackHalfEdge(int u, int v) => ((long)u << 32) | (uint)v;
        }

        /// <summary>Finer weld tolerances (mm) tried when the requested tolerance does not give a closed 2-manifold.</summary>
        internal static readonly double[] FinerWeldToleranceLadderMm = { 1e-6, 1e-7 };

        /// <summary>
        /// Weld tolerance (mm) that <see cref="Remesh(IReadOnlyList{StlTriangle}, string, double, double?, int, double, double)"/>
        /// actually uses for <paramref name="triangles"/>: <paramref name="requestedToleranceMm"/> when it yields a watertight
        /// 2-manifold (or when no finer tolerance does), otherwise the first finer tolerance from
        /// <see cref="FinerWeldToleranceLadderMm"/> that does.
        /// </summary>
        internal static double ResolveWeldToleranceMm(IReadOnlyList<StlTriangle> triangles, double requestedToleranceMm)
        {
            BuildMeshAdaptive(triangles, requestedToleranceMm, out double used);
            return used;
        }

        /// <summary>
        /// Welds with <paramref name="requestedToleranceMm"/>; if that welded mesh is not a closed 2-manifold, tries each finer
        /// tolerance of <see cref="FinerWeldToleranceLadderMm"/> (below the requested one) and keeps the first that is.
        /// PicoGK STLs can contain valid edges shorter than the default 1e-5 mm (e.g. 5.7e-6 mm); quantizing those away
        /// collapses triangles and creates artificial non-manifold edges. If no finer tolerance helps, the original
        /// welding result is kept unchanged (its micro-hole sealing / non-manifold handling then applies as before).
        /// </summary>
        private static MeshState BuildMeshAdaptive(IReadOnlyList<StlTriangle> triangles, double requestedToleranceMm, out double usedToleranceMm)
        {
            usedToleranceMm = Math.Max(1e-9, requestedToleranceMm);
            MeshState primary = BuildMesh(triangles, 1.0 / usedToleranceMm);
            if (primary.AliveFaceCount < 4 || primary.VerifyWatertightManifold())
                return primary;

            foreach (double candidateTol in FinerWeldToleranceLadderMm)
            {
                if (candidateTol >= usedToleranceMm) continue;
                MeshState candidate = BuildMesh(triangles, 1.0 / candidateTol);
                if (candidate.AliveFaceCount >= 4 && candidate.VerifyWatertightManifold())
                {
                    SimulationLog.Detail(
                        FormattableString.Invariant($"[FEM] Surface remesher: weld tolerance {usedToleranceMm:G3} mm produced a non-manifold/open surface; ")
                        + FormattableString.Invariant($"using {candidateTol:G3} mm, which gives a closed 2-manifold ({candidate.AliveFaceCount} facets)."));
                    usedToleranceMm = candidateTol;
                    return candidate;
                }
            }

            return primary;
        }

        private static MeshState BuildMesh(IReadOnlyList<StlTriangle> triangles, double invWeld)
        {
            int nTris = triangles.Count;
            var vertMap = new Dictionary<(long, long, long), int>(Math.Min(nTris, 1_000_000));
            var vxList = new List<double>(Math.Min(nTris, 1_000_000));
            var vyList = new List<double>(Math.Min(nTris, 1_000_000));
            var vzList = new List<double>(Math.Min(nTris, 1_000_000));

            int[] tmpF0 = new int[nTris];
            int[] tmpF1 = new int[nTris];
            int[] tmpF2 = new int[nTris];
            int validFaces = 0;

            var seenFaces = new HashSet<(int, int, int)>(nTris);

            int GetOrAddVertex(Vector3 p)
            {
                var key = (
                    (long)Math.Round(p.X * invWeld),
                    (long)Math.Round(p.Y * invWeld),
                    (long)Math.Round(p.Z * invWeld));
                if (!vertMap.TryGetValue(key, out int idx))
                {
                    idx = vxList.Count;
                    vertMap.Add(key, idx);
                    vxList.Add(p.X);
                    vyList.Add(p.Y);
                    vzList.Add(p.Z);
                }
                return idx;
            }

            for (int i = 0; i < nTris; i++)
            {
                StlTriangle t = triangles[i];
                if (Vector3.Cross(t.B - t.A, t.C - t.A).LengthSquared() <= 1e-18f)
                    continue;

                int a = GetOrAddVertex(t.A);
                int b = GetOrAddVertex(t.B);
                int c = GetOrAddVertex(t.C);
                if (a == b || b == c || c == a)
                    continue;

                // Canonical cyclic key for duplicate face removal (preserves winding)
                (int, int, int) fKey = a < b && a < c
                    ? (a, b, c)
                    : (b < a && b < c ? (b, c, a) : (c, a, b));
                if (!seenFaces.Add(fKey))
                    continue;

                tmpF0[validFaces] = a;
                tmpF1[validFaces] = b;
                tmpF2[validFaces] = c;
                validFaces++;
            }

            int vCount = vxList.Count;
            var mesh = new MeshState(vCount, validFaces);
            for (int i = 0; i < vCount; i++)
            {
                mesh.Vx[i] = vxList[i];
                mesh.Vy[i] = vyList[i];
                mesh.Vz[i] = vzList[i];
                mesh.VertAlive[i] = true;
            }

            int nodeIdx = 0;
            for (int f = 0; f < validFaces; f++)
            {
                int a = tmpF0[f], b = tmpF1[f], c = tmpF2[f];
                mesh.F0[f] = a;
                mesh.F1[f] = b;
                mesh.F2[f] = c;
                mesh.FaceAlive[f] = true;

                mesh.VfFace[nodeIdx] = f;
                mesh.VfNext[nodeIdx] = mesh.VHead[a];
                mesh.VHead[a] = nodeIdx++;

                mesh.VfFace[nodeIdx] = f;
                mesh.VfNext[nodeIdx] = mesh.VHead[b];
                mesh.VHead[b] = nodeIdx++;

                mesh.VfFace[nodeIdx] = f;
                mesh.VfNext[nodeIdx] = mesh.VHead[c];
                mesh.VHead[c] = nodeIdx++;
            }

            return mesh;
        }

        // ---------------- QEM Edge Collapse Engine ----------------

        private static double EdgeTarget(MeshState mesh, int u, int v) => Math.Min(mesh.VTarget[u], mesh.VTarget[v]);

        private static void RunQemCollapse(MeshState mesh, double errRatio)
        {
            var pq = new PriorityQueue<EdgeItem, EdgePriority>(mesh.AliveFaceCount);

            // Enqueue every unique undirected edge (u < v) shorter than its local target edge length
            for (int f = 0; f < mesh.FaceCount; f++)
            {
                if (!mesh.FaceAlive[f]) continue;
                int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                if (a < b) TryEnqueueEdge(mesh, pq, a, b, errRatio);
                if (b < c) TryEnqueueEdge(mesh, pq, b, c, errRatio);
                if (c < a) TryEnqueueEdge(mesh, pq, c, a, errRatio);
            }

            // Reusable scratch buffers (zero inner-loop allocations)
            int[] facesU = new int[64];
            int[] facesV = new int[64];
            int[] nbrU = new int[64];
            int[] nbrV = new int[64];

            while (pq.TryDequeue(out EdgeItem item, out _))
            {
                int u = item.U;
                int v = item.V;
                if (!mesh.VertAlive[u] || !mesh.VertAlive[v]) continue;
                if (mesh.VertVersion[u] != item.VerU || mesh.VertVersion[v] != item.VerV) continue;
                if (mesh.VertLocked[u] || mesh.VertLocked[v]) continue;
                if (mesh.AliveFaceCount <= 4) break;

                double dx = mesh.Vx[v] - mesh.Vx[u];
                double dy = mesh.Vy[v] - mesh.Vy[u];
                double dz = mesh.Vz[v] - mesh.Vz[u];
                double edgeLenSq = dx * dx + dy * dy + dz * dz;
                double localTarget = EdgeTarget(mesh, u, v);
                if (edgeLenSq >= localTarget * localTarget) continue;
                double maxErrorMm = errRatio * localTarget;
                double maxResultEdgeSq = 1.8 * 1.8 * localTarget * localTarget;

                // Gather incident alive faces of u and v (also pruning dead linked-list nodes)
                int nFacesU = CollectIncidentFaces(mesh, u, ref facesU);
                int nFacesV = CollectIncidentFaces(mesh, v, ref facesV);
                if (nFacesU < 3 || nFacesV < 3) continue;

                // Topological Link Condition:
                // Exactly 2 shared faces containing both u and v, and N(u) ∩ N(v) == {opp0, opp1}.
                int shared0 = -1, shared1 = -1, sharedCount = 0;
                int opp0 = -1, opp1 = -1;
                int nNbrU = 0;

                for (int i = 0; i < nFacesU; i++)
                {
                    int f = facesU[i];
                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    if (a == v || b == v || c == v)
                    {
                        int opp = a != u && a != v ? a : (b != u && b != v ? b : c);
                        if (sharedCount == 0) { shared0 = f; opp0 = opp; }
                        else if (sharedCount == 1) { shared1 = f; opp1 = opp; }
                        sharedCount++;
                    }
                    else
                    {
                        if (a != u) AddUnique(ref nbrU, ref nNbrU, a);
                        if (b != u) AddUnique(ref nbrU, ref nNbrU, b);
                        if (c != u) AddUnique(ref nbrU, ref nNbrU, c);
                    }
                }

                if (sharedCount != 2 || opp0 == opp1 || opp0 < 0 || opp1 < 0)
                    continue;
                AddUnique(ref nbrU, ref nNbrU, opp0);
                AddUnique(ref nbrU, ref nNbrU, opp1);

                int nNbrV = 0;
                for (int i = 0; i < nFacesV; i++)
                {
                    int f = facesV[i];
                    if (f == shared0 || f == shared1) continue;
                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    if (a != v) AddUnique(ref nbrV, ref nNbrV, a);
                    if (b != v) AddUnique(ref nbrV, ref nNbrV, b);
                    if (c != v) AddUnique(ref nbrV, ref nNbrV, c);
                }
                AddUnique(ref nbrV, ref nNbrV, opp0);
                AddUnique(ref nbrV, ref nNbrV, opp1);

                int commonCount = 0;
                bool linkOk = true;
                for (int i = 0; i < nNbrU; i++)
                {
                    int nu = nbrU[i];
                    for (int j = 0; j < nNbrV; j++)
                    {
                        if (nbrV[j] == nu)
                        {
                            commonCount++;
                            if (nu != opp0 && nu != opp1)
                            {
                                linkOk = false;
                                break;
                            }
                        }
                    }
                    if (!linkOk) break;
                }
                if (!linkOk || commonCount != 2)
                    continue;

                // Compute optimal vertex placement & re-verify QEM error bound
                double costMm = EvaluateCollapse(mesh, u, v, edgeLenSq, out double optX, out double optY, out double optZ);
                if (costMm > maxErrorMm)
                    continue;

                // Geometric guards: normal flip (< 60°), degeneracy, aspect ratio / min angle, max edge length
                if (!CheckCollapseGeometry(mesh, u, v, shared0, shared1, facesU, nFacesU, facesV, nFacesV, optX, optY, optZ, maxResultEdgeSq))
                    continue;

                // Commit collapse: merge v into u
                mesh.VertAlive[v] = false;
                mesh.Vx[u] = optX;
                mesh.Vy[u] = optY;
                mesh.Vz[u] = optZ;
                mesh.Quadrics[u] = Quadric.Add(mesh.Quadrics[u], mesh.Quadrics[v]);
                mesh.QWeight[u] += mesh.QWeight[v];
                mesh.VTarget[u] = localTarget;
                mesh.VertVersion[u]++;
                mesh.VertVersion[v]++;

                mesh.FaceAlive[shared0] = false;
                mesh.FaceAlive[shared1] = false;
                mesh.AliveFaceCount -= 2;

                // Transfer v's surviving face-adjacency nodes to u and rewrite v -> u
                int curr = mesh.VHead[v];
                while (curr != -1)
                {
                    int next = mesh.VfNext[curr];
                    int f = mesh.VfFace[curr];
                    if (mesh.FaceAlive[f])
                    {
                        if (mesh.F0[f] == v) mesh.F0[f] = u;
                        else if (mesh.F1[f] == v) mesh.F1[f] = u;
                        else if (mesh.F2[f] == v) mesh.F2[f] = u;

                        mesh.VfNext[curr] = mesh.VHead[u];
                        mesh.VHead[u] = curr;
                    }
                    curr = next;
                }
                mesh.VHead[v] = -1;

                // Re-enqueue updated incident edges of u in deterministic sorted neighbor order
                // Union of nbrU and nbrV (excluding u and v)
                for (int j = 0; j < nNbrV; j++)
                    AddUnique(ref nbrU, ref nNbrU, nbrV[j]);
                Array.Sort(nbrU, 0, nNbrU);

                for (int i = 0; i < nNbrU; i++)
                {
                    int w = nbrU[i];
                    if (w == u || w == v || !mesh.VertAlive[w] || mesh.VertLocked[w]) continue;
                    int a = u < w ? u : w;
                    int b = u < w ? w : u;
                    TryEnqueueEdge(mesh, pq, a, b, errRatio);
                }
            }
        }

        private static void TryEnqueueEdge(
            MeshState mesh,
            PriorityQueue<EdgeItem, EdgePriority> pq,
            int u,
            int v,
            double errRatio)
        {
            if (mesh.VertLocked[u] || mesh.VertLocked[v]) return;

            double dx = mesh.Vx[v] - mesh.Vx[u];
            double dy = mesh.Vy[v] - mesh.Vy[u];
            double dz = mesh.Vz[v] - mesh.Vz[u];
            double lenSq = dx * dx + dy * dy + dz * dz;
            double localTarget = EdgeTarget(mesh, u, v);
            if (lenSq >= localTarget * localTarget) return;

            double costMm = EvaluateCollapse(mesh, u, v, lenSq, out _, out _, out _);
            if (costMm > errRatio * localTarget) return;

            pq.Enqueue(
                new EdgeItem(u, v, mesh.VertVersion[u], mesh.VertVersion[v]),
                new EdgePriority(costMm, Math.Sqrt(lenSq), u, v));
        }

        private static double EvaluateCollapse(
            MeshState mesh,
            int u,
            int v,
            double edgeLenSq,
            out double optX,
            out double optY,
            out double optZ)
        {
            Quadric qSum = Quadric.Add(mesh.Quadrics[u], mesh.Quadrics[v]);
            double wSum = Math.Max(1e-18, mesh.QWeight[u] + mesh.QWeight[v]);

            double ux = mesh.Vx[u], uy = mesh.Vy[u], uz = mesh.Vz[u];
            double vx = mesh.Vx[v], vy = mesh.Vy[v], vz = mesh.Vz[v];
            double mx = 0.5 * (ux + vx), my = 0.5 * (uy + vy), mz = 0.5 * (uz + vz);

            if (qSum.TrySolveOptimal(out double sx, out double sy, out double sz))
            {
                // Guard against near-singular quadrics shooting far outside the edge neighborhood
                double dmx = sx - mx, dmy = sy - my, dmz = sz - mz;
                if (dmx * dmx + dmy * dmy + dmz * dmz <= 1.5 * Math.Max(edgeLenSq, 1e-12))
                {
                    double errSq = Math.Max(0.0, qSum.Evaluate(sx, sy, sz));
                    optX = sx; optY = sy; optZ = sz;
                    return Math.Sqrt(errSq / wSum);
                }
            }

            // Fallback: best of endpoints and midpoint
            double errU = Math.Max(0.0, qSum.Evaluate(ux, uy, uz));
            double errV = Math.Max(0.0, qSum.Evaluate(vx, vy, vz));
            double errM = Math.Max(0.0, qSum.Evaluate(mx, my, mz));

            if (errM <= errU && errM <= errV)
            {
                optX = mx; optY = my; optZ = mz;
                return Math.Sqrt(errM / wSum);
            }
            if (errU <= errV)
            {
                optX = ux; optY = uy; optZ = uz;
                return Math.Sqrt(errU / wSum);
            }
            optX = vx; optY = vy; optZ = vz;
            return Math.Sqrt(errV / wSum);
        }

        private static bool CheckCollapseGeometry(
            MeshState mesh,
            int u,
            int v,
            int shared0,
            int shared1,
            int[] facesU,
            int nFacesU,
            int[] facesV,
            int nFacesV,
            double optX,
            double optY,
            double optZ,
            double maxResultEdgeSq)
        {
            int maxSurviving = nFacesU + nFacesV;
            Span<double> nxBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<double> nyBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<double> nzBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<int> other1Buf = maxSurviving <= 64 ? stackalloc int[maxSurviving] : new int[maxSurviving];
            Span<int> other2Buf = maxSurviving <= 64 ? stackalloc int[maxSurviving] : new int[maxSurviving];
            int count = 0;

            for (int i = 0; i < nFacesU; i++)
            {
                int f = facesU[i];
                if (f == shared0 || f == shared1) continue;
                if (!CheckFaceAfterMove(mesh, f, u, optX, optY, optZ, maxResultEdgeSq,
                        out double nnx, out double nny, out double nnz, out int o1, out int o2))
                    return false;
                nxBuf[count] = nnx; nyBuf[count] = nny; nzBuf[count] = nnz;
                other1Buf[count] = o1; other2Buf[count] = o2;
                count++;
            }
            for (int i = 0; i < nFacesV; i++)
            {
                int f = facesV[i];
                if (f == shared0 || f == shared1) continue;
                if (!CheckFaceAfterMove(mesh, f, v, optX, optY, optZ, maxResultEdgeSq,
                        out double nnx, out double nny, out double nnz, out int o1, out int o2))
                    return false;
                nxBuf[count] = nnx; nyBuf[count] = nny; nzBuf[count] = nnz;
                other1Buf[count] = o1; other2Buf[count] = o2;
                count++;
            }

            // Adjacent-face fold-over guard: no two faces sharing an edge incident to the collapsed vertex
            // may fold back within 10° of each other (dot(n1, n2) <= -cos(10°)), which causes Gmsh overlapping facets.
            for (int i = 0; i < count; i++)
            {
                int a1 = other1Buf[i], a2 = other2Buf[i];
                double ix = nxBuf[i], iy = nyBuf[i], iz = nzBuf[i];
                for (int j = i + 1; j < count; j++)
                {
                    int b1 = other1Buf[j], b2 = other2Buf[j];
                    if (a1 == b1 || a1 == b2 || a2 == b1 || a2 == b2)
                    {
                        double dot = ix * nxBuf[j] + iy * nyBuf[j] + iz * nzBuf[j];
                        if (dot <= MinAdjacentNormalDot)
                            return false;
                    }
                }
            }

            return true;
        }

        private static bool CheckFaceAfterMove(
            MeshState mesh,
            int f,
            int movedVert,
            double nx,
            double ny,
            double nz,
            double maxResultEdgeSq,
            out double unitNx,
            out double unitNy,
            out double unitNz,
            out int other1,
            out int other2)
        {
            unitNx = unitNy = unitNz = 0.0;
            int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
            if (a == movedVert) { other1 = b; other2 = c; }
            else if (b == movedVert) { other1 = a; other2 = c; }
            else { other1 = a; other2 = b; }

            double ax = mesh.Vx[a], ay = mesh.Vy[a], az = mesh.Vz[a];
            double bx = mesh.Vx[b], by = mesh.Vy[b], bz = mesh.Vz[b];
            double cx = mesh.Vx[c], cy = mesh.Vy[c], cz = mesh.Vz[c];

            double nax = a == movedVert ? nx : ax;
            double nay = a == movedVert ? ny : ay;
            double naz = a == movedVert ? nz : az;
            double nbx = b == movedVert ? nx : bx;
            double nby = b == movedVert ? ny : by;
            double nbz = b == movedVert ? nz : bz;
            double ncx = c == movedVert ? nx : cx;
            double ncy = c == movedVert ? ny : cy;
            double ncz = c == movedVert ? nz : cz;

            // Old normal
            double oux = bx - ax, ouy = by - ay, ouz = bz - az;
            double ovx = cx - ax, ovy = cy - ay, ovz = cz - az;
            double onx = ouy * ovz - ouz * ovy;
            double ony = ouz * ovx - oux * ovz;
            double onz = oux * ovy - ouy * ovx;
            double oLen = Math.Sqrt(onx * onx + ony * ony + onz * onz);

            // New normal
            double nux = nbx - nax, nuy = nby - nay, nuz = nbz - naz;
            double nvx = ncx - nax, nvy = ncy - nay, nvz = ncz - naz;
            double nnx = nuy * nvz - nuz * nvy;
            double nny = nuz * nvx - nux * nvz;
            double nnz = nux * nvy - nuy * nvx;
            double nLen = Math.Sqrt(nnx * nnx + nny * nny + nnz * nnz);

            // Reject degenerate triangle
            if (nLen <= 1e-12)
                return false;

            double invNLen = 1.0 / nLen;
            unitNx = nnx * invNLen;
            unitNy = nny * invNLen;
            unitNz = nnz * invNLen;

            // Normal-flip guard: reject if normal rotates by >= 60°
            if (oLen > 1e-12)
            {
                double dot = (onx * unitNx + ony * unitNy + onz * unitNz) / oLen;
                if (dot <= MinNormalDotCollapse)
                    return false;
            }

            // Outer-edge fold-over guard: check dihedral angle with the neighbor face across edge (other1, other2)
            for (int curr = mesh.VHead[other1]; curr != -1; curr = mesh.VfNext[curr])
            {
                int nf = mesh.VfFace[curr];
                if (nf == f || !mesh.FaceAlive[nf]) continue;
                int na = mesh.F0[nf], nb = mesh.F1[nf], nc = mesh.F2[nf];
                if (na == other2 || nb == other2 || nc == other2)
                {
                    if (TryComputeFaceUnitNormal(mesh, nf, out double fnx, out double fny, out double fnz))
                    {
                        if (unitNx * fnx + unitNy * fny + unitNz * fnz <= MinAdjacentNormalDot)
                            return false;
                    }
                    break;
                }
            }

            // New edge lengths squared
            double nw0 = nux * nux + nuy * nuy + nuz * nuz;
            double nw1 = nvx * nvx + nvy * nvy + nvz * nvz;
            double dwx = ncx - nbx, dwy = ncy - nby, dwz = ncz - nbz;
            double nw2 = dwx * dwx + dwy * dwy + dwz * dwz;

            double nMax = Math.Max(nw0, Math.Max(nw1, nw2));
            double nMin = Math.Min(nw0, Math.Min(nw1, nw2));
            double nMid = nw0 + nw1 + nw2 - nMax - nMin;

            // Prevent runaway overly long edges (unless the old triangle was already longer)
            if (nMax > maxResultEdgeSq)
            {
                double ow0 = oux * oux + ouy * ouy + ouz * ouz;
                double ow1 = ovx * ovx + ovy * ovy + ovz * ovz;
                double odwx = cx - bx, odwy = cy - by, odwz = cz - bz;
                double ow2 = odwx * odwx + odwy * odwy + odwz * odwz;
                double oMax = Math.Max(ow0, Math.Max(ow1, ow2));
                if (nMax > 1.3225 * oMax) // 1.15^2 = 1.3225
                    return false;
            }

            // Quality / aspect-ratio / sliver guard
            double nDenom = Math.Sqrt(nMid * nMax);
            double sinMinNew = nDenom > 1e-18 ? nLen / nDenom : 0.0;
            double aspectNew = nMax / nLen;

            if (sinMinNew < MinAngleSinThreshold || aspectNew > MaxAspectRatioThreshold)
            {
                if (oLen <= 1e-12)
                    return false;

                double ow0 = oux * oux + ouy * ouy + ouz * ouz;
                double ow1 = ovx * ovx + ovy * ovy + ovz * ovz;
                double odwx = cx - bx, odwy = cy - by, odwz = cz - bz;
                double ow2 = odwx * odwx + odwy * odwy + odwz * odwz;
                double oMax = Math.Max(ow0, Math.Max(ow1, ow2));
                double oMin = Math.Min(ow0, Math.Min(ow1, ow2));
                double oMid = ow0 + ow1 + ow2 - oMax - oMin;
                double oDenom = Math.Sqrt(oMid * oMax);
                double sinMinOld = oDenom > 1e-18 ? oLen / oDenom : 0.0;
                double aspectOld = oMax / oLen;

                if (sinMinNew < MinAngleSinThreshold && sinMinNew < sinMinOld)
                    return false;
                if (aspectNew > MaxAspectRatioThreshold && aspectNew > aspectOld)
                    return false;
            }

            return true;
        }

        private static int CollectIncidentFaces(MeshState mesh, int v, ref int[] buffer)
        {
            int count = 0;
            int prev = -1;
            int curr = mesh.VHead[v];
            while (curr != -1)
            {
                int next = mesh.VfNext[curr];
                int f = mesh.VfFace[curr];
                if (!mesh.FaceAlive[f])
                {
                    // Prune dead face node
                    if (prev == -1) mesh.VHead[v] = next;
                    else mesh.VfNext[prev] = next;
                }
                else
                {
                    if (count == buffer.Length)
                        Array.Resize(ref buffer, buffer.Length * 2);
                    buffer[count++] = f;
                    prev = curr;
                }
                curr = next;
            }
            return count;
        }

        private static void AddUnique(ref int[] arr, ref int count, int value)
        {
            for (int i = 0; i < count; i++)
                if (arr[i] == value) return;
            if (count == arr.Length)
                Array.Resize(ref arr, arr.Length * 2);
            arr[count++] = value;
        }

        private static void CollapseMicroEdges(MeshState mesh, double microFraction, double errRatio)
        {
            const double microMinNormalDot = 0.25881904510252074; // cos(75 deg): no inversion, preserves 90 deg corners while absorbing voxel wrinkles

            int[] facesU = new int[64];
            int[] facesV = new int[64];
            int[] nbrU = new int[64];
            int[] nbrV = new int[64];

            for (int pass = 0; pass < 4; pass++)
            {
                int collapsed = 0;
                for (int f = 0; f < mesh.FaceCount; f++)
                {
                    if (!mesh.FaceAlive[f] || mesh.AliveFaceCount <= 4) continue;
                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    double dAB = DistSq(mesh, a, b);
                    double dBC = DistSq(mesh, b, c);
                    double dCA = DistSq(mesh, c, a);

                    int u, v;
                    double edgeSq;
                    if (dAB <= dBC && dAB <= dCA) { u = a; v = b; edgeSq = dAB; }
                    else if (dBC <= dCA) { u = b; v = c; edgeSq = dBC; }
                    else { u = c; v = a; edgeSq = dCA; }

                    double localTarget = EdgeTarget(mesh, u, v);
                    double microEdge = microFraction * localTarget;
                    if (edgeSq >= microEdge * microEdge) continue;
                    double maxEdgeSq = 4.0 * localTarget * localTarget;
                    double maxErrMm = errRatio * localTarget;
                    if (u > v) (u, v) = (v, u);
                    if (!mesh.VertAlive[u] || !mesh.VertAlive[v] || mesh.VertLocked[u] || mesh.VertLocked[v])
                        continue;

                    int nFacesU = CollectIncidentFaces(mesh, u, ref facesU);
                    int nFacesV = CollectIncidentFaces(mesh, v, ref facesV);
                    if (nFacesU < 3 || nFacesV < 3) continue;

                    int shared0 = -1, shared1 = -1, sharedCount = 0;
                    int opp0 = -1, opp1 = -1, nNbrU = 0;
                    for (int i = 0; i < nFacesU; i++)
                    {
                        int fi = facesU[i];
                        int fa = mesh.F0[fi], fb = mesh.F1[fi], fc = mesh.F2[fi];
                        if (fa == v || fb == v || fc == v)
                        {
                            int opp = fa != u && fa != v ? fa : (fb != u && fb != v ? fb : fc);
                            if (sharedCount == 0) { shared0 = fi; opp0 = opp; }
                            else if (sharedCount == 1) { shared1 = fi; opp1 = opp; }
                            sharedCount++;
                        }
                        else
                        {
                            if (fa != u) AddUnique(ref nbrU, ref nNbrU, fa);
                            if (fb != u) AddUnique(ref nbrU, ref nNbrU, fb);
                            if (fc != u) AddUnique(ref nbrU, ref nNbrU, fc);
                        }
                    }
                    if (sharedCount != 2 || opp0 == opp1 || opp0 < 0 || opp1 < 0) continue;
                    AddUnique(ref nbrU, ref nNbrU, opp0);
                    AddUnique(ref nbrU, ref nNbrU, opp1);

                    int nNbrV = 0;
                    for (int i = 0; i < nFacesV; i++)
                    {
                        int fi = facesV[i];
                        if (fi == shared0 || fi == shared1) continue;
                        int fa = mesh.F0[fi], fb = mesh.F1[fi], fc = mesh.F2[fi];
                        if (fa != v) AddUnique(ref nbrV, ref nNbrV, fa);
                        if (fb != v) AddUnique(ref nbrV, ref nNbrV, fb);
                        if (fc != v) AddUnique(ref nbrV, ref nNbrV, fc);
                    }
                    AddUnique(ref nbrV, ref nNbrV, opp0);
                    AddUnique(ref nbrV, ref nNbrV, opp1);

                    int commonCount = 0;
                    bool linkOk = true;
                    for (int i = 0; i < nNbrU; i++)
                    {
                        int nu = nbrU[i];
                        for (int j = 0; j < nNbrV; j++)
                        {
                            if (nbrV[j] == nu)
                            {
                                commonCount++;
                                if (nu != opp0 && nu != opp1) { linkOk = false; break; }
                            }
                        }
                        if (!linkOk) break;
                    }
                    if (!linkOk || commonCount != 2) continue;

                    double costMm = EvaluateCollapse(mesh, u, v, edgeSq, out double optX, out double optY, out double optZ);
                    if (costMm > maxErrMm) continue;

                    if (!CheckMicroCollapseGeometry(mesh, u, v, shared0, shared1, facesU, nFacesU, facesV, nFacesV,
                            optX, optY, optZ, maxEdgeSq, microMinNormalDot))
                        continue;

                    mesh.VertAlive[v] = false;
                    mesh.Vx[u] = optX; mesh.Vy[u] = optY; mesh.Vz[u] = optZ;
                    mesh.Quadrics[u] = Quadric.Add(mesh.Quadrics[u], mesh.Quadrics[v]);
                    mesh.QWeight[u] += mesh.QWeight[v];
                    mesh.VTarget[u] = localTarget;
                    mesh.VertVersion[u]++; mesh.VertVersion[v]++;
                    mesh.FaceAlive[shared0] = false;
                    mesh.FaceAlive[shared1] = false;
                    mesh.AliveFaceCount -= 2;

                    int curr = mesh.VHead[v];
                    while (curr != -1)
                    {
                        int next = mesh.VfNext[curr];
                        int fi = mesh.VfFace[curr];
                        if (mesh.FaceAlive[fi])
                        {
                            if (mesh.F0[fi] == v) mesh.F0[fi] = u;
                            else if (mesh.F1[fi] == v) mesh.F1[fi] = u;
                            else if (mesh.F2[fi] == v) mesh.F2[fi] = u;
                            mesh.VfNext[curr] = mesh.VHead[u];
                            mesh.VHead[u] = curr;
                        }
                        curr = next;
                    }
                    mesh.VHead[v] = -1;
                    collapsed++;
                }
                if (collapsed == 0) break;
            }
        }

        private static bool CheckMicroCollapseGeometry(
            MeshState mesh,
            int u,
            int v,
            int shared0,
            int shared1,
            int[] facesU,
            int nFacesU,
            int[] facesV,
            int nFacesV,
            double optX,
            double optY,
            double optZ,
            double maxResultEdgeSq,
            double minNormalDot)
        {
            int maxSurviving = nFacesU + nFacesV;
            Span<double> nxBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<double> nyBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<double> nzBuf = maxSurviving <= 64 ? stackalloc double[maxSurviving] : new double[maxSurviving];
            Span<int> other1Buf = maxSurviving <= 64 ? stackalloc int[maxSurviving] : new int[maxSurviving];
            Span<int> other2Buf = maxSurviving <= 64 ? stackalloc int[maxSurviving] : new int[maxSurviving];
            int count = 0;

            bool CheckOne(int f, int movedVert, out double outNx, out double outNy, out double outNz, out int outO1, out int outO2)
            {
                outNx = outNy = outNz = 0.0;
                int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                if (a == movedVert) { outO1 = b; outO2 = c; }
                else if (b == movedVert) { outO1 = a; outO2 = c; }
                else { outO1 = a; outO2 = b; }

                double ax = mesh.Vx[a], ay = mesh.Vy[a], az = mesh.Vz[a];
                double bx = mesh.Vx[b], by = mesh.Vy[b], bz = mesh.Vz[b];
                double cx = mesh.Vx[c], cy = mesh.Vy[c], cz = mesh.Vz[c];
                double nax = a == movedVert ? optX : ax, nay = a == movedVert ? optY : ay, naz = a == movedVert ? optZ : az;
                double nbx = b == movedVert ? optX : bx, nby = b == movedVert ? optY : by, nbz = b == movedVert ? optZ : bz;
                double ncx = c == movedVert ? optX : cx, ncy = c == movedVert ? optY : cy, ncz = c == movedVert ? optZ : cz;

                double oux = bx - ax, ouy = by - ay, ouz = bz - az;
                double ovx = cx - ax, ovy = cy - ay, ovz = cz - az;
                double onx = ouy * ovz - ouz * ovy, ony = ouz * ovx - oux * ovz, onz = oux * ovy - ouy * ovx;
                double oLen = Math.Sqrt(onx * onx + ony * ony + onz * onz);

                double nux = nbx - nax, nuy = nby - nay, nuz = nbz - naz;
                double nvx = ncx - nax, nvy = ncy - nay, nvz = ncz - naz;
                double nnx = nuy * nvz - nuz * nvy, nny = nuz * nvx - nux * nvz, nnz = nux * nvy - nuy * nvx;
                double nLen = Math.Sqrt(nnx * nnx + nny * nny + nnz * nnz);
                if (nLen <= 1e-12) return false;

                double invN = 1.0 / nLen;
                outNx = nnx * invN; outNy = nny * invN; outNz = nnz * invN;
                if (oLen > 1e-12 && (onx * outNx + ony * outNy + onz * outNz) / oLen <= minNormalDot)
                    return false;

                // Outer-edge fold-over guard
                for (int curr = mesh.VHead[outO1]; curr != -1; curr = mesh.VfNext[curr])
                {
                    int nf = mesh.VfFace[curr];
                    if (nf == f || !mesh.FaceAlive[nf]) continue;
                    int na = mesh.F0[nf], nb = mesh.F1[nf], nc = mesh.F2[nf];
                    if (na == outO2 || nb == outO2 || nc == outO2)
                    {
                        if (TryComputeFaceUnitNormal(mesh, nf, out double fnx, out double fny, out double fnz)
                            && outNx * fnx + outNy * fny + outNz * fnz <= MinAdjacentNormalDot)
                            return false;
                        break;
                    }
                }
                return true;
            }

            for (int i = 0; i < nFacesU; i++)
            {
                if (facesU[i] == shared0 || facesU[i] == shared1) continue;
                if (!CheckOne(facesU[i], u, out double unx, out double uny, out double unz, out int o1, out int o2)) return false;
                nxBuf[count] = unx; nyBuf[count] = uny; nzBuf[count] = unz;
                other1Buf[count] = o1; other2Buf[count] = o2;
                count++;
            }
            for (int i = 0; i < nFacesV; i++)
            {
                if (facesV[i] == shared0 || facesV[i] == shared1) continue;
                if (!CheckOne(facesV[i], v, out double unx, out double uny, out double unz, out int o1, out int o2)) return false;
                nxBuf[count] = unx; nyBuf[count] = uny; nzBuf[count] = unz;
                other1Buf[count] = o1; other2Buf[count] = o2;
                count++;
            }

            for (int i = 0; i < count; i++)
            {
                int a1 = other1Buf[i], a2 = other2Buf[i];
                double ix = nxBuf[i], iy = nyBuf[i], iz = nzBuf[i];
                for (int j = i + 1; j < count; j++)
                {
                    int b1 = other1Buf[j], b2 = other2Buf[j];
                    if (a1 == b1 || a1 == b2 || a2 == b1 || a2 == b2)
                        if (ix * nxBuf[j] + iy * nyBuf[j] + iz * nzBuf[j] <= MinAdjacentNormalDot)
                            return false;
                }
            }
            return true;
        }

        // ---------------- Near-Coplanar Delaunay Edge Flips ----------------

        private static void RunDelaunayEdgeFlips(MeshState mesh, int passes)
        {
            const double minCoplanarDot = 0.90;   // ~25.8 deg max dihedral for flipping (preserves sharp creases)
            const double minFlippedDot = 0.85;    // flipped faces must stay aligned with original plane
            const double minImprovement = 0.02;   // require meaningful min-angle improvement

            for (int pass = 0; pass < passes; pass++)
            {
                int flips = 0;
                for (int f0 = 0; f0 < mesh.FaceCount; f0++)
                {
                    if (!mesh.FaceAlive[f0]) continue;

                    int v0 = mesh.F0[f0], v1 = mesh.F1[f0], v2 = mesh.F2[f0];
                    // Check each of the 3 directed edges (a -> b) of f0 with a < b for deterministic single visit
                    if (TryFlipEdge(mesh, f0, v0, v1, v2, minCoplanarDot, minFlippedDot, minImprovement)
                        || TryFlipEdge(mesh, f0, v1, v2, v0, minCoplanarDot, minFlippedDot, minImprovement)
                        || TryFlipEdge(mesh, f0, v2, v0, v1, minCoplanarDot, minFlippedDot, minImprovement))
                    {
                        flips++;
                    }
                }
                if (flips == 0) break;
            }
        }

        private static bool TryFlipEdge(
            MeshState mesh,
            int f0,
            int a,
            int b,
            int c,
            double minCoplanarDot,
            double minFlippedDot,
            double minImprovement)
        {
            if (a >= b) return false;
            if (mesh.VertLocked[a] || mesh.VertLocked[b]) return false;

            // Find the unique adjacent face f1 sharing opposite half-edge (b -> a) with opposite vertex d
            int f1 = -1;
            int d = -1;
            for (int curr = mesh.VHead[b]; curr != -1; curr = mesh.VfNext[curr])
            {
                int nf = mesh.VfFace[curr];
                if (nf == f0 || !mesh.FaceAlive[nf]) continue;
                int x = mesh.F0[nf], y = mesh.F1[nf], z = mesh.F2[nf];
                if (x == b && y == a) { f1 = nf; d = z; break; }
                if (y == b && z == a) { f1 = nf; d = x; break; }
                if (z == b && x == a) { f1 = nf; d = y; break; }
            }
            if (f1 < 0 || d < 0 || d == c) return false;

            // Ensure edge (c, d) does not already exist (preserves 2-manifoldness)
            for (int curr = mesh.VHead[c]; curr != -1; curr = mesh.VfNext[curr])
            {
                int nf = mesh.VfFace[curr];
                if (!mesh.FaceAlive[nf]) continue;
                if (mesh.F0[nf] == d || mesh.F1[nf] == d || mesh.F2[nf] == d)
                    return false;
            }

            // Old normals and min-angle quality
            if (!TryTriangleNormalAndQuality(mesh, a, b, c, out double n0x, out double n0y, out double n0z, out double q0))
                return false;
            if (!TryTriangleNormalAndQuality(mesh, b, a, d, out double n1x, out double n1y, out double n1z, out double q1))
                return false;

            // Only flip across nearly coplanar edges so sharp features are untouched
            if (n0x * n1x + n0y * n1y + n0z * n1z < minCoplanarDot)
                return false;

            double oldMinQ = Math.Min(q0, q1);
            // Skip if both triangles already have good minimum angle (> 25 deg, sin > 0.42)
            if (oldMinQ >= 0.42) return false;

            // Proposed flipped faces: f0' = (c, d, b) and f1' = (d, c, a) -- preserves outward winding!
            // Verify: f0=(a,b,c) has edges a->b, b->c, c->a; f1=(b,a,d) has edges b->a, a->d, d->b.
            // Outer boundary cycle is a->d->b->c->a.
            // Splitting along c-d gives (c, d, b) [edges c->d, d->b, b->c] and (d, c, a) [edges d->c, c->a, a->d].
            if (!TryTriangleNormalAndQuality(mesh, c, d, b, out double m0x, out double m0y, out double m0z, out double nq0))
                return false;
            if (!TryTriangleNormalAndQuality(mesh, d, c, a, out double m1x, out double m1y, out double m1z, out double nq1))
                return false;

            double newMinQ = Math.Min(nq0, nq1);
            if (newMinQ <= oldMinQ + minImprovement)
                return false;

            // Check normal alignment with original plane & no fold-over between the two flipped faces
            double avgNx = n0x + n1x, avgNy = n0y + n1y, avgNz = n0z + n1z;
            double avgLen = Math.Sqrt(avgNx * avgNx + avgNy * avgNy + avgNz * avgNz);
            if (avgLen <= 1e-12) return false;
            avgNx /= avgLen; avgNy /= avgLen; avgNz /= avgLen;

            if (m0x * avgNx + m0y * avgNy + m0z * avgNz < minFlippedDot) return false;
            if (m1x * avgNx + m1y * avgNy + m1z * avgNz < minFlippedDot) return false;
            if (m0x * m1x + m0y * m1y + m0z * m1z <= MinAdjacentNormalDot) return false;

            // Commit flip: update faces and vertex-face adjacency
            mesh.F0[f0] = c; mesh.F1[f0] = d; mesh.F2[f0] = b;
            mesh.F0[f1] = d; mesh.F1[f1] = c; mesh.F2[f1] = a;

            // Re-point the adjacency node of (a -> f0) to (d -> f0) and (b -> f1) to (c -> f1)
            MoveFaceNode(mesh, a, d, f0);
            MoveFaceNode(mesh, b, c, f1);
            return true;
        }

        private static void MoveFaceNode(MeshState mesh, int fromVert, int toVert, int faceIdx)
        {
            int prev = -1;
            int curr = mesh.VHead[fromVert];
            while (curr != -1)
            {
                int next = mesh.VfNext[curr];
                if (mesh.VfFace[curr] == faceIdx)
                {
                    if (prev == -1) mesh.VHead[fromVert] = next;
                    else mesh.VfNext[prev] = next;

                    mesh.VfNext[curr] = mesh.VHead[toVert];
                    mesh.VHead[toVert] = curr;
                    return;
                }
                prev = curr;
                curr = next;
            }
        }

        private static bool TryTriangleNormalAndQuality(
            MeshState mesh,
            int a,
            int b,
            int c,
            out double nx,
            out double ny,
            out double nz,
            out double sinMinAngle)
        {
            double ax = mesh.Vx[a], ay = mesh.Vy[a], az = mesh.Vz[a];
            double ux = mesh.Vx[b] - ax, uy = mesh.Vy[b] - ay, uz = mesh.Vz[b] - az;
            double vx = mesh.Vx[c] - ax, vy = mesh.Vy[c] - ay, vz = mesh.Vz[c] - az;
            nx = uy * vz - uz * vy;
            ny = uz * vx - ux * vz;
            nz = ux * vy - uy * vx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len <= 1e-12)
            {
                sinMinAngle = 0.0;
                return false;
            }

            double inv = 1.0 / len;
            nx *= inv; ny *= inv; nz *= inv;

            double e0 = ux * ux + uy * uy + uz * uz;
            double e1 = vx * vx + vy * vy + vz * vz;
            double wx = mesh.Vx[c] - mesh.Vx[b], wy = mesh.Vy[c] - mesh.Vy[b], wz = mesh.Vz[c] - mesh.Vz[b];
            double e2 = wx * wx + wy * wy + wz * wz;

            double eMax = Math.Max(e0, Math.Max(e1, e2));
            double eMin = Math.Min(e0, Math.Min(e1, e2));
            double eMid = e0 + e1 + e2 - eMax - eMin;
            double denom = Math.Sqrt(eMid * eMax);
            sinMinAngle = denom > 1e-18 ? len / denom : 0.0;
            return true;
        }

        private static void CollapseSevereSlivers(MeshState mesh, double sliverErrRatio)
        {
            // Any surface triangle with sin(minAngle) < 0.05 (< 2.9 deg) forces adjacent 3D tets to have
            // scaled Jacobian < 0.01 in Gmsh Direct Surface Loop. Collapse its shortest edge safely.
            const double severeSliverSin = 0.05;

            int[] facesU = new int[64];
            int[] facesV = new int[64];
            int[] nbrU = new int[64];
            int[] nbrV = new int[64];

            for (int pass = 0; pass < 3; pass++)
            {
                int collapsed = 0;
                for (int f = 0; f < mesh.FaceCount; f++)
                {
                    if (!mesh.FaceAlive[f] || mesh.AliveFaceCount <= 4) continue;
                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    if (!TryTriangleNormalAndQuality(mesh, a, b, c, out _, out _, out _, out double sinMin))
                        sinMin = 0.0;
                    if (sinMin >= severeSliverSin) continue;

                    // Pick the shortest edge of the sliver triangle
                    double dAB = DistSq(mesh, a, b);
                    double dBC = DistSq(mesh, b, c);
                    double dCA = DistSq(mesh, c, a);
                    int u, v;
                    double edgeSq;
                    if (dAB <= dBC && dAB <= dCA) { u = a; v = b; edgeSq = dAB; }
                    else if (dBC <= dCA) { u = b; v = c; edgeSq = dBC; }
                    else { u = c; v = a; edgeSq = dCA; }

                    if (u > v) (u, v) = (v, u);
                    if (!mesh.VertAlive[u] || !mesh.VertAlive[v] || mesh.VertLocked[u] || mesh.VertLocked[v])
                        continue;

                    int nFacesU = CollectIncidentFaces(mesh, u, ref facesU);
                    int nFacesV = CollectIncidentFaces(mesh, v, ref facesV);
                    if (nFacesU < 3 || nFacesV < 3) continue;

                    int shared0 = -1, shared1 = -1, sharedCount = 0;
                    int opp0 = -1, opp1 = -1, nNbrU = 0;
                    for (int i = 0; i < nFacesU; i++)
                    {
                        int fi = facesU[i];
                        int fa = mesh.F0[fi], fb = mesh.F1[fi], fc = mesh.F2[fi];
                        if (fa == v || fb == v || fc == v)
                        {
                            int opp = fa != u && fa != v ? fa : (fb != u && fb != v ? fb : fc);
                            if (sharedCount == 0) { shared0 = fi; opp0 = opp; }
                            else if (sharedCount == 1) { shared1 = fi; opp1 = opp; }
                            sharedCount++;
                        }
                        else
                        {
                            if (fa != u) AddUnique(ref nbrU, ref nNbrU, fa);
                            if (fb != u) AddUnique(ref nbrU, ref nNbrU, fb);
                            if (fc != u) AddUnique(ref nbrU, ref nNbrU, fc);
                        }
                    }
                    if (sharedCount != 2 || opp0 == opp1 || opp0 < 0 || opp1 < 0) continue;
                    AddUnique(ref nbrU, ref nNbrU, opp0);
                    AddUnique(ref nbrU, ref nNbrU, opp1);

                    int nNbrV = 0;
                    for (int i = 0; i < nFacesV; i++)
                    {
                        int fi = facesV[i];
                        if (fi == shared0 || fi == shared1) continue;
                        int fa = mesh.F0[fi], fb = mesh.F1[fi], fc = mesh.F2[fi];
                        if (fa != v) AddUnique(ref nbrV, ref nNbrV, fa);
                        if (fb != v) AddUnique(ref nbrV, ref nNbrV, fb);
                        if (fc != v) AddUnique(ref nbrV, ref nNbrV, fc);
                    }
                    AddUnique(ref nbrV, ref nNbrV, opp0);
                    AddUnique(ref nbrV, ref nNbrV, opp1);

                    int commonCount = 0;
                    bool linkOk = true;
                    for (int i = 0; i < nNbrU; i++)
                    {
                        int nu = nbrU[i];
                        for (int j = 0; j < nNbrV; j++)
                        {
                            if (nbrV[j] == nu)
                            {
                                commonCount++;
                                if (nu != opp0 && nu != opp1) { linkOk = false; break; }
                            }
                        }
                        if (!linkOk) break;
                    }
                    if (!linkOk || commonCount != 2) continue;

                    double costMm = EvaluateCollapse(mesh, u, v, edgeSq, out double optX, out double optY, out double optZ);
                    double localTarget = EdgeTarget(mesh, u, v);
                    if (costMm > sliverErrRatio * localTarget) continue;

                    if (!CheckCollapseGeometry(mesh, u, v, shared0, shared1, facesU, nFacesU, facesV, nFacesV, optX, optY, optZ, 4.0 * localTarget * localTarget))
                        continue;

                    mesh.VertAlive[v] = false;
                    mesh.Vx[u] = optX; mesh.Vy[u] = optY; mesh.Vz[u] = optZ;
                    mesh.Quadrics[u] = Quadric.Add(mesh.Quadrics[u], mesh.Quadrics[v]);
                    mesh.QWeight[u] += mesh.QWeight[v];
                    mesh.VTarget[u] = localTarget;
                    mesh.VertVersion[u]++; mesh.VertVersion[v]++;
                    mesh.FaceAlive[shared0] = false;
                    mesh.FaceAlive[shared1] = false;
                    mesh.AliveFaceCount -= 2;

                    int curr = mesh.VHead[v];
                    while (curr != -1)
                    {
                        int next = mesh.VfNext[curr];
                        int fi = mesh.VfFace[curr];
                        if (mesh.FaceAlive[fi])
                        {
                            if (mesh.F0[fi] == v) mesh.F0[fi] = u;
                            else if (mesh.F1[fi] == v) mesh.F1[fi] = u;
                            else if (mesh.F2[fi] == v) mesh.F2[fi] = u;
                            mesh.VfNext[curr] = mesh.VHead[u];
                            mesh.VHead[u] = curr;
                        }
                        curr = next;
                    }
                    mesh.VHead[v] = -1;
                    collapsed++;
                }
                if (collapsed == 0) break;
            }
        }

        private static double DistSq(MeshState mesh, int a, int b)
        {
            double dx = mesh.Vx[b] - mesh.Vx[a];
            double dy = mesh.Vy[b] - mesh.Vy[a];
            double dz = mesh.Vz[b] - mesh.Vz[a];
            return dx * dx + dy * dy + dz * dz;
        }

        // ---------------- Volume-Preserving Taubin Smoothing ----------------

        private static void RunTaubinSmoothing(MeshState mesh, int iterations, double maxDispRatio)
        {
            int vCount = mesh.VertCount;
            bool[] isSharp = new bool[vCount];
            int[] faces = new int[64];
            int[] nbrs = new int[64];

            // Detect sharp feature vertices (any pair of incident faces with dihedral angle > 30°)
            for (int v = 0; v < vCount; v++)
            {
                if (!mesh.VertAlive[v] || mesh.VertLocked[v]) { isSharp[v] = true; continue; }
                int nf = CollectIncidentFaces(mesh, v, ref faces);
                if (nf < 3) { isSharp[v] = true; continue; }

                double refNx = 0, refNy = 0, refNz = 0;
                bool hasRef = false;
                for (int i = 0; i < nf; i++)
                {
                    if (!TryComputeFaceUnitNormal(mesh, faces[i], out double nx, out double ny, out double nz))
                        continue;
                    if (!hasRef)
                    {
                        refNx = nx; refNy = ny; refNz = nz;
                        hasRef = true;
                    }
                    else if (refNx * nx + refNy * ny + refNz * nz < SharpFeatureCosThreshold)
                    {
                        isSharp[v] = true;
                        break;
                    }
                }
            }

            for (int iter = 0; iter < iterations; iter++)
            {
                TaubinStep(mesh, isSharp, TaubinLambda, maxDispRatio, ref faces, ref nbrs);
                TaubinStep(mesh, isSharp, TaubinMu, maxDispRatio, ref faces, ref nbrs);
            }
        }

        private static void TaubinStep(
            MeshState mesh,
            bool[] isSharp,
            double factor,
            double maxDispRatio,
            ref int[] faces,
            ref int[] nbrs)
        {
            int vCount = mesh.VertCount;

            // Gauss-Seidel in-place update: every vertex move is validated against the exact current
            // positions of its neighbors, preventing simultaneous neighbor crossovers / triangle inversions.
            for (int v = 0; v < vCount; v++)
            {
                if (!mesh.VertAlive[v] || isSharp[v]) continue;

                int nf = CollectIncidentFaces(mesh, v, ref faces);
                if (nf < 3) continue;

                int nn = 0;
                for (int i = 0; i < nf; i++)
                {
                    int f = faces[i];
                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    if (a != v) AddUnique(ref nbrs, ref nn, a);
                    if (b != v) AddUnique(ref nbrs, ref nn, b);
                    if (c != v) AddUnique(ref nbrs, ref nn, c);
                }
                if (nn == 0) continue;

                double sx = 0, sy = 0, sz = 0;
                for (int i = 0; i < nn; i++)
                {
                    int w = nbrs[i];
                    sx += mesh.Vx[w];
                    sy += mesh.Vy[w];
                    sz += mesh.Vz[w];
                }
                double invN = 1.0 / nn;
                double dx = (sx * invN - mesh.Vx[v]) * factor;
                double dy = (sy * invN - mesh.Vy[v]) * factor;
                double dz = (sz * invN - mesh.Vz[v]) * factor;
                double maxDisp = maxDispRatio * mesh.VTarget[v];
                if (dx * dx + dy * dy + dz * dz > maxDisp * maxDisp) continue;

                double candX = mesh.Vx[v] + dx;
                double candY = mesh.Vy[v] + dy;
                double candZ = mesh.Vz[v] + dz;

                // Normal-flip & outer-edge fold-over guard for smoothing move
                bool ok = true;
                for (int i = 0; i < nf; i++)
                {
                    int f = faces[i];
                    if (!TryComputeFaceUnitNormal(mesh, f, out double onx, out double ony, out double onz))
                    {
                        ok = false;
                        break;
                    }

                    int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
                    int o1, o2;
                    if (a == v) { o1 = b; o2 = c; }
                    else if (b == v) { o1 = a; o2 = c; }
                    else { o1 = a; o2 = b; }

                    double ax = a == v ? candX : mesh.Vx[a], ay = a == v ? candY : mesh.Vy[a], az = a == v ? candZ : mesh.Vz[a];
                    double bx = b == v ? candX : mesh.Vx[b], by = b == v ? candY : mesh.Vy[b], bz = b == v ? candZ : mesh.Vz[b];
                    double cx = c == v ? candX : mesh.Vx[c], cy = c == v ? candY : mesh.Vy[c], cz = c == v ? candZ : mesh.Vz[c];

                    double ux = bx - ax, uy = by - ay, uz = bz - az;
                    double vx = cx - ax, vy = cy - ay, vz = cz - az;
                    double nnx = uy * vz - uz * vy;
                    double nny = uz * vx - ux * vz;
                    double nnz = ux * vy - uy * vx;
                    double nLen = Math.Sqrt(nnx * nnx + nny * nny + nnz * nnz);
                    if (nLen <= 1e-12)
                    {
                        ok = false;
                        break;
                    }

                    double invLen = 1.0 / nLen;
                    double unx = nnx * invLen, uny = nny * invLen, unz = nnz * invLen;
                    if (onx * unx + ony * uny + onz * unz < MinNormalDotTaubin)
                    {
                        ok = false;
                        break;
                    }

                    // Check fold-over across outer edge (o1, o2)
                    for (int curr = mesh.VHead[o1]; curr != -1; curr = mesh.VfNext[curr])
                    {
                        int nfOuter = mesh.VfFace[curr];
                        if (nfOuter == f || !mesh.FaceAlive[nfOuter]) continue;
                        int na = mesh.F0[nfOuter], nb = mesh.F1[nfOuter], nc = mesh.F2[nfOuter];
                        if (na == o2 || nb == o2 || nc == o2)
                        {
                            if (TryComputeFaceUnitNormal(mesh, nfOuter, out double fnx, out double fny, out double fnz)
                                && unx * fnx + uny * fny + unz * fnz <= MinAdjacentNormalDot)
                            {
                                ok = false;
                            }
                            break;
                        }
                    }
                    if (!ok) break;
                }

                if (ok)
                {
                    mesh.Vx[v] = candX;
                    mesh.Vy[v] = candY;
                    mesh.Vz[v] = candZ;
                }
            }
        }

        private static bool TryComputeFaceUnitNormal(MeshState mesh, int f, out double nx, out double ny, out double nz)
        {
            int a = mesh.F0[f], b = mesh.F1[f], c = mesh.F2[f];
            double ax = mesh.Vx[a], ay = mesh.Vy[a], az = mesh.Vz[a];
            double ux = mesh.Vx[b] - ax, uy = mesh.Vy[b] - ay, uz = mesh.Vz[b] - az;
            double vx = mesh.Vx[c] - ax, vy = mesh.Vy[c] - ay, vz = mesh.Vz[c] - az;
            nx = uy * vz - uz * vy;
            ny = uz * vx - ux * vz;
            nz = ux * vy - uy * vx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len <= 1e-18) { nx = ny = nz = 0; return false; }
            double inv = 1.0 / len;
            nx *= inv; ny *= inv; nz *= inv;
            return true;
        }

        // ---------------- Spatial-Grid Deviation Check ----------------

        private static double ComputeMaxDeviationMm(
            IReadOnlyList<StlTriangle> originalTriangles,
            MeshState mesh,
            IReadOnlyList<StlTriangle> remeshedTriangles)
        {
            // 1. Exact QEM RMS deviation across all surviving vertices
            double maxQemDev = 0.0;
            for (int v = 0; v < mesh.VertCount; v++)
            {
                if (!mesh.VertAlive[v] || mesh.QWeight[v] <= 1e-18) continue;
                double errSq = Math.Max(0.0, mesh.Quadrics[v].Evaluate(mesh.Vx[v], mesh.Vy[v], mesh.Vz[v]));
                double dev = Math.Sqrt(errSq / mesh.QWeight[v]);
                if (dev > maxQemDev) maxQemDev = dev;
            }

            // 2. Deterministic sampled exact point-to-original-triangle distance via uniform 3D grid
            var grid = new DistanceGrid(originalTriangles);
            double maxSampledDev = 0.0;

            const int maxSamples = 6000;
            int stride = Math.Max(1, remeshedTriangles.Count / maxSamples);
            for (int i = 0; i < remeshedTriangles.Count; i += stride)
            {
                StlTriangle t = remeshedTriangles[i];
                Vector3 centroid = (t.A + t.B + t.C) * (1f / 3f);
                double dC = grid.DistanceToSurface(centroid);
                if (dC > maxSampledDev) maxSampledDev = dC;

                double dA = grid.DistanceToSurface(t.A);
                if (dA > maxSampledDev) maxSampledDev = dA;
            }

            return Math.Max(maxQemDev, maxSampledDev);
        }

        private sealed class DistanceGrid
        {
            private readonly IReadOnlyList<StlTriangle> _tris;
            private readonly Vector3 _min;
            private readonly Vector3 _cell;
            private readonly float _minCellDim;
            private readonly int _nx, _ny, _nz;
            private readonly int[] _cellOffsets;
            private readonly int[] _cellItems;

            public DistanceGrid(IReadOnlyList<StlTriangle> tris)
            {
                _tris = tris;
                Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
                for (int i = 0; i < tris.Count; i++)
                {
                    StlTriangle t = tris[i];
                    bmin = Vector3.Min(bmin, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                    bmax = Vector3.Max(bmax, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                }

                Vector3 size = Vector3.Max(bmax - bmin, new Vector3(1e-4f));
                _min = bmin - size * 1e-4f;
                size *= 1.0002f;

                double target = Math.Clamp(Math.Cbrt(tris.Count) * 1.2, 8.0, 64.0);
                float h = MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / (float)target;
                _nx = Math.Max(1, (int)MathF.Ceiling(size.X / h));
                _ny = Math.Max(1, (int)MathF.Ceiling(size.Y / h));
                _nz = Math.Max(1, (int)MathF.Ceiling(size.Z / h));
                _cell = new Vector3(size.X / _nx, size.Y / _ny, size.Z / _nz);
                _minCellDim = MathF.Min(_cell.X, MathF.Min(_cell.Y, _cell.Z));

                int totalCells = _nx * _ny * _nz;
                int[] counts = new int[totalCells];

                // Pass 1: count triangle-cell overlaps (using triangle centroid cell for O(F) flat CSR construction)
                for (int i = 0; i < tris.Count; i++)
                {
                    StlTriangle t = tris[i];
                    Vector3 c = (t.A + t.B + t.C) * (1f / 3f);
                    counts[CellIndex(c)]++;
                }

                _cellOffsets = new int[totalCells + 1];
                int sum = 0;
                for (int c = 0; c < totalCells; c++)
                {
                    _cellOffsets[c] = sum;
                    sum += counts[c];
                    counts[c] = _cellOffsets[c];
                }
                _cellOffsets[totalCells] = sum;

                _cellItems = new int[sum];
                for (int i = 0; i < tris.Count; i++)
                {
                    StlTriangle t = tris[i];
                    Vector3 c = (t.A + t.B + t.C) * (1f / 3f);
                    int idx = CellIndex(c);
                    _cellItems[counts[idx]++] = i;
                }
            }

            private (int X, int Y, int Z) CellCoords(Vector3 p)
            {
                Vector3 r = (p - _min) / _cell;
                return (
                    Math.Clamp((int)MathF.Floor(r.X), 0, _nx - 1),
                    Math.Clamp((int)MathF.Floor(r.Y), 0, _ny - 1),
                    Math.Clamp((int)MathF.Floor(r.Z), 0, _nz - 1));
            }

            private int CellIndex(Vector3 p)
            {
                (int x, int y, int z) = CellCoords(p);
                return (z * _ny + y) * _nx + x;
            }

            public double DistanceToSurface(Vector3 p)
            {
                (int cx, int cy, int cz) = CellCoords(p);
                float bestSq = float.MaxValue;
                int maxRadius = Math.Max(_nx, Math.Max(_ny, _nz));

                for (int r = 0; r <= maxRadius; r++)
                {
                    int x0 = Math.Max(0, cx - r), x1 = Math.Min(_nx - 1, cx + r);
                    int y0 = Math.Max(0, cy - r), y1 = Math.Min(_ny - 1, cy + r);
                    int z0 = Math.Max(0, cz - r), z1 = Math.Min(_nz - 1, cz + r);

                    for (int z = z0; z <= z1; z++)
                    {
                        bool zShell = z == cz - r || z == cz + r;
                        for (int y = y0; y <= y1; y++)
                        {
                            bool yShell = y == cy - r || y == cy + r;
                            for (int x = x0; x <= x1; x++)
                            {
                                if (r > 0 && !zShell && !yShell && x != cx - r && x != cx + r)
                                    continue;

                                int cellIdx = (z * _ny + y) * _nx + x;
                                int start = _cellOffsets[cellIdx];
                                int end = _cellOffsets[cellIdx + 1];
                                for (int k = start; k < end; k++)
                                {
                                    StlTriangle t = _tris[_cellItems[k]];
                                    float dSq = PointTriangleDistanceSquared(p, t.A, t.B, t.C);
                                    if (dSq < bestSq) bestSq = dSq;
                                }
                            }
                        }
                    }

                    // Once we have a hit within the inner shell radius, no farther shell can beat it
                    if (bestSq < float.MaxValue)
                    {
                        float minShellDist = MathF.Max(0f, r - 1) * _minCellDim;
                        if (r >= 1 && bestSq <= minShellDist * minShellDist)
                            break;
                    }
                }

                return bestSq < float.MaxValue ? Math.Sqrt(bestSq) : 0.0;
            }

            private static float PointTriangleDistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 ab = b - a;
                Vector3 ac = c - a;
                Vector3 ap = p - a;

                float d1 = Vector3.Dot(ab, ap);
                float d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0f && d2 <= 0f) return Vector3.DistanceSquared(p, a);

                Vector3 bp = p - b;
                float d3 = Vector3.Dot(ab, bp);
                float d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0f && d4 <= d3) return Vector3.DistanceSquared(p, b);

                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f)
                {
                    float v = d1 / (d1 - d3);
                    return Vector3.DistanceSquared(p, a + v * ab);
                }

                Vector3 cp = p - c;
                float d5 = Vector3.Dot(ab, cp);
                float d6 = Vector3.Dot(ac, cp);
                if (d6 >= 0f && d5 <= d6) return Vector3.DistanceSquared(p, c);

                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f)
                {
                    float w = d2 / (d2 - d6);
                    return Vector3.DistanceSquared(p, a + w * ac);
                }

                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
                {
                    float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                    return Vector3.DistanceSquared(p, b + w * (c - b));
                }

                float denom = 1f / (va + vb + vc);
                float v2 = vb * denom;
                float w2 = vc * denom;
                Vector3 closest = a + ab * v2 + ac * w2;
                return Vector3.DistanceSquared(p, closest);
            }
        }
    }
}
