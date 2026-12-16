using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Generates 3D tetrahedral meshes (C3D4 or C3D10) from surface STLs via Gmsh MSH 2.2,
    /// performs Gmsh->CalculiX node reordering, orientation/Jacobian validation &amp; repair,
    /// boundary-zone node/surface matching, and emits <c>mesh.inp</c> + <c>mesh_meta.json</c>.
    /// </summary>
    public sealed class GmshFemMesher : IMeshGenerator, IMeshMetricsSource, IMeshResolutionTarget
    {
        private static readonly JsonSerializerOptions MetaJsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly FemOptions _options;
        private readonly IFemCommandRunner _runner;
        private readonly Dictionary<string, float> _lastMeshMetrics = new(StringComparer.OrdinalIgnoreCase);

        public GmshFemMesher(FemOptions options, IFemCommandRunner? runner = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _runner = runner ?? ProcessFemCommandRunner.Default;
        }

        public FemOptions Options => _options;

        public IReadOnlyDictionary<string, float> LastMeshMetrics => _lastMeshMetrics;

        public float TargetSurfaceCellSizeMm => (float)Math.Max(0.1, _options.TargetElementSizeMm);

        public string GenerateMesh(MeshRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (string.IsNullOrWhiteSpace(request.GeometryPath) || !File.Exists(request.GeometryPath))
            {
                throw new MeshGenerationException(
                    $"Input STL geometry not found: '{request.GeometryPath}'.",
                    "FemMissingGeometry");
            }

            int order = _options.ElementOrder == 1 ? 1 : 2;
            double refinement = request.RefinementFactor > 0f ? request.RefinementFactor : 1.0;
            double targetSize = Math.Max(0.05, _options.TargetElementSizeMm * refinement);
            double minSize = Math.Max(0.02, _options.MinElementSizeMm * refinement);
            double maxSize = Math.Max(targetSize, _options.MaxElementSizeMm * refinement);

            string caseDir = Path.Combine(request.WorkingDirectory, $"FemCase_{request.BaseSuffix}");
            Directory.CreateDirectory(caseDir);

            // 1. Prepare physical-mm STL
            string scaledStlPath = Path.Combine(caseDir, "input_mm.stl");
            PreparePhysicalMmStl(request, scaledStlPath);

            // 2. Run Gmsh (first try ClassifySurfaces + CreateGeometry for clean remeshing; fallback to direct surface loop)
            string mshPath = Path.Combine(caseDir, "mesh.msh");
            bool usedResampleFallback = RunGmshVolumeMeshing(request, caseDir, scaledStlPath, mshPath, order, minSize, maxSize, targetSize);

            // 3. Parse MSH 2.2, reorder C3D10 nodes 9<->10, validate & repair element orientations/Jacobians
            (Dictionary<int, FemNode> nodes, List<FemTetElement> elements, double minJacobian, double totalVolumeMm3) =
                ParseAndValidateMsh2(mshPath, order, _options.MinJacobianThreshold);

            // 4. Compute bounding box diagonal
            double bboxDiagMm = ComputeBBoxDiagonal(nodes.Values);

            // 5. Extract exterior boundary faces (with CalculiX S1..S4 labels & mid-edge nodes)
            List<FemSurfaceFace> boundaryFaces = ExtractBoundaryFaces(nodes, elements);
            HashSet<int> surfaceNodeIds = CollectSurfaceNodeIds(boundaryFaces);

            // 6. Match BoundaryZones against surface nodes and boundary faces
            IReadOnlyList<BoundaryZoneSpec> zones = request.Geometry?.BoundaryZones ?? (IReadOnlyList<BoundaryZoneSpec>)Array.Empty<BoundaryZoneSpec>();
            var zoneNodes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var zoneFaces = new Dictionary<string, List<FemSurfaceFace>>(StringComparer.OrdinalIgnoreCase);
            var zoneForceWeights = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
            var zoneAreas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var zoneFaceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var excludeNodes = new HashSet<int>();

            var referencedZones = new HashSet<string>(
                _options.BoundaryConditions
                    .Where(bc => !string.IsNullOrWhiteSpace(bc.Zone))
                    .Select(bc => bc.Zone.Trim()),
                StringComparer.OrdinalIgnoreCase);

            foreach (BoundaryZoneSpec zone in zones)
            {
                if (string.IsNullOrWhiteSpace(zone.Name))
                    continue;

                // Skip unreferenced zones (e.g. heavy PatchStl NonDesign zones used only by topology optimization)
                if (zone.Role != BoundaryZoneRole.ExcludeFromStressEval
                    && referencedZones.Count > 0
                    && !referencedZones.Contains(zone.Name.Trim()))
                {
                    continue;
                }

                IReadOnlyList<StlTriangle>? patchTris = null;
                if (zone.Shape == BoundaryZoneShape.PatchStl && !string.IsNullOrWhiteSpace(zone.PatchStlPath) && File.Exists(zone.PatchStlPath))
                {
                    patchTris = ReadStlTrianglesWithUnitScale(zone.PatchStlPath, request);
                }

                var matchedNodeSet = new HashSet<int>();
                foreach (int nodeId in surfaceNodeIds)
                {
                    if (FemZoneMatcher.ContainsPoint(zone, nodes[nodeId].ToVector3(), patchTris))
                        matchedNodeSet.Add(nodeId);
                }

                var matchedFaces = new List<FemSurfaceFace>();
                foreach (FemSurfaceFace face in boundaryFaces)
                {
                    if (matchedNodeSet.Contains(face.C0)
                        && matchedNodeSet.Contains(face.C1)
                        && matchedNodeSet.Contains(face.C2))
                    {
                        matchedFaces.Add(face);
                        foreach (int mid in face.MidEdgeNodes)
                            matchedNodeSet.Add(mid);
                    }
                }

                var sortedNodes = matchedNodeSet.OrderBy(id => id).ToList();
                zoneNodes[zone.Name] = sortedNodes;
                zoneFaces[zone.Name] = matchedFaces;
                zoneFaceCounts[zone.Name] = matchedFaces.Count;
                zoneAreas[zone.Name] = matchedFaces.Sum(f => f.AreaMm2);
                zoneForceWeights[zone.Name] = ComputeConsistentForceWeights(sortedNodes, matchedFaces, order);

                if (zone.Role == BoundaryZoneRole.ExcludeFromStressEval)
                {
                    foreach (int nid in sortedNodes)
                        excludeNodes.Add(nid);
                }
            }

            // 7. Validate all zones referenced by BoundaryConditions are non-empty
            foreach (FemBoundaryConditionSpec bc in _options.BoundaryConditions)
            {
                if (string.IsNullOrWhiteSpace(bc.Zone))
                    continue;

                if (!zoneNodes.TryGetValue(bc.Zone, out List<int>? matched) || matched.Count == 0)
                {
                    throw new MeshGenerationException(
                        $"Boundary zone '{bc.Zone}' referenced by FEM boundary condition ({bc.Type}) matched 0 surface nodes.",
                        "FemZoneEmpty");
                }

                if (bc.Type == FemBoundaryConditionType.Pressure
                    && (!zoneFaces.TryGetValue(bc.Zone, out List<FemSurfaceFace>? matchedFaces) || matchedFaces.Count == 0))
                {
                    throw new MeshGenerationException(
                        $"Boundary zone '{bc.Zone}' referenced by FEM Pressure condition matched 0 boundary faces.",
                        "FemZoneEmpty");
                }
            }

            // 8. Write CalculiX mesh.inp
            string meshInpPath = Path.Combine(caseDir, "mesh.inp");
            WriteCalculixMeshInp(meshInpPath, nodes, elements, order, zoneNodes, zoneFaces);

            // 9. Write mesh_meta.json
            var meta = new FemMeshMeta
            {
                ElementOrder = order,
                NodeCount = nodes.Count,
                ElementCount = elements.Count,
                MinJacobian = minJacobian,
                TotalVolumeMm3 = totalVolumeMm3,
                BBoxDiagonalMm = bboxDiagMm,
                EffectiveTargetElementSizeMm = targetSize,
                ZoneNodes = zoneNodes,
                ZoneForceWeights = zoneForceWeights,
                ZoneAreasMm2 = zoneAreas,
                ZoneFaceCounts = zoneFaceCounts,
                ExcludeFromStressEvalNodes = excludeNodes.OrderBy(id => id).ToList()
            };
            File.WriteAllText(Path.Combine(caseDir, "mesh_meta.json"), JsonSerializer.Serialize(meta, MetaJsonOptions));

            // 10. Publish mesh metrics
            _lastMeshMetrics.Clear();
            _lastMeshMetrics["MeshCells"] = elements.Count;
            _lastMeshMetrics["Fem_Nodes"] = nodes.Count;
            _lastMeshMetrics["Fem_Elements"] = elements.Count;
            _lastMeshMetrics["Fem_MinJacobian"] = (float)minJacobian;
            _lastMeshMetrics["Fem_UsedResampleFallback"] = usedResampleFallback ? 1f : 0f;

            return meshInpPath;
        }

        private void PreparePhysicalMmStl(MeshRequest request, string outputStlPath)
        {
            double unitScale = GetUnitToMmScale(request.Geometry?.MeshUnit);
            double shrinkScale = request.ScaleFactor > 0f ? 1.0 / request.ScaleFactor : 1.0;
            double totalScale = unitScale * shrinkScale;

            IReadOnlyList<StlTriangle> triangles = ReadStlTriangles(request.GeometryPath);
            if (triangles.Count == 0)
            {
                File.Copy(request.GeometryPath, outputStlPath, overwrite: true);
                return;
            }

            float s = (float)totalScale;
            bool needScale = Math.Abs(totalScale - 1.0) >= 1e-6;
            List<StlTriangle> cleaned = CleanStlTriangles(triangles, needScale ? s : 1f);
            if (cleaned.Count == 0)
            {
                File.Copy(request.GeometryPath, outputStlPath, overwrite: true);
                return;
            }

            StlWriter.WriteBinary(outputStlPath, cleaned);
        }

        internal static List<StlTriangle> CleanStlTriangles(IReadOnlyList<StlTriangle> triangles, float scale)
        {
            var cleaned = new List<StlTriangle>(triangles.Count);
            var seen = new HashSet<((long, long, long), (long, long, long), (long, long, long))>();

            static (long X, long Y, long Z) Quantize(Vector3 v) => (
                (long)Math.Round(v.X * 10000.0),
                (long)Math.Round(v.Y * 10000.0),
                (long)Math.Round(v.Z * 10000.0));

            static int Cmp((long X, long Y, long Z) a, (long X, long Y, long Z) b)
            {
                int c = a.X.CompareTo(b.X);
                if (c != 0) return c;
                c = a.Y.CompareTo(b.Y);
                return c != 0 ? c : a.Z.CompareTo(b.Z);
            }

            for (int i = 0; i < triangles.Count; i++)
            {
                StlTriangle t = triangles[i];
                Vector3 a = scale == 1f ? t.A : t.A * scale;
                Vector3 b = scale == 1f ? t.B : t.B * scale;
                Vector3 c = scale == 1f ? t.C : t.C * scale;

                // Drop degenerate zero-area triangles (area < 5e-7 mm^2 => |cross|^2 < 1e-12)
                if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-12f)
                    continue;

                var qa = Quantize(a);
                var qb = Quantize(b);
                var qc = Quantize(c);
                if (qa == qb || qb == qc || qa == qc)
                    continue;

                // Canonical cyclic key for exact duplicate detection (preserves orientation, zero hash collisions)
                var key = Cmp(qa, qb) <= 0 && Cmp(qa, qc) <= 0
                    ? (qa, qb, qc)
                    : (Cmp(qb, qa) <= 0 && Cmp(qb, qc) <= 0 ? (qb, qc, qa) : (qc, qa, qb));
                if (!seen.Add(key))
                    continue;

                cleaned.Add(new StlTriangle(a, b, c));
            }

            return cleaned;
        }

        private IReadOnlyList<StlTriangle> ReadStlTrianglesWithUnitScale(string path, MeshRequest request)
        {
            IReadOnlyList<StlTriangle> tris = ReadStlTriangles(path);
            double unitScale = GetUnitToMmScale(request.Geometry?.MeshUnit);
            double shrinkScale = request.ScaleFactor > 0f ? 1.0 / request.ScaleFactor : 1.0;
            float s = (float)(unitScale * shrinkScale);
            if (Math.Abs(s - 1f) < 1e-6f)
                return tris;

            var scaled = new StlTriangle[tris.Count];
            for (int i = 0; i < tris.Count; i++)
                scaled[i] = new StlTriangle(tris[i].A * s, tris[i].B * s, tris[i].C * s);
            return scaled;
        }

        private static IReadOnlyList<StlTriangle> ReadStlTriangles(string path)
        {
            IReadOnlyList<StlTriangle> binary = StlWriter.ReadTriangles(path);
            if (binary.Count > 0)
                return binary;

            // Fallback: simple ASCII STL reader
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

        private static double GetUnitToMmScale(string? meshUnit)
        {
            if (string.IsNullOrWhiteSpace(meshUnit))
                return 1.0;

            return meshUnit.Trim().ToLowerInvariant() switch
            {
                "m" or "meter" or "meters" => 1000.0,
                "cm" => 10.0,
                "in" or "inch" or "inches" => 25.4,
                _ => 1.0
            };
        }

        private bool RunGmshVolumeMeshing(
            MeshRequest request,
            string caseDir,
            string stlPath,
            string mshPath,
            int order,
            double minSize,
            double maxSize,
            double targetSize)
        {
            string gmshExe = !string.IsNullOrWhiteSpace(_options.GmshPath)
                ? _options.GmshPath
                : (string.IsNullOrWhiteSpace(request.Config.GmshPath) ? "gmsh" : request.Config.GmshPath);

            int threads = Math.Max(1, _options.Threads > 0 ? _options.Threads : request.Config.GmshCores);
            var env = new Dictionary<string, string>
            {
                ["OMP_NUM_THREADS"] = threads.ToString(CultureInfo.InvariantCulture)
            };

            string stlFileName = Path.GetFileName(stlPath);
            string mshFileName = Path.GetFileName(mshPath);

            bool useNetgen = _options.OptimizeNetgen;
            bool skipClassify = _options.SecondOrderLinear && _options.MeshSizeFromCurvature <= 0;
            FemCommandResult lastRes = default!;
            if (!skipClassify)
            {
                lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: true, useNetgen: useNetgen, logName: "gmsh.log");
                if (IsGmshSuccess(lastRes, mshPath))
                    return false;

                // Some distro Gmsh builds (e.g., Ubuntu apt) omit Netgen: fall back to Gmsh's built-in optimizer
                if (useNetgen && IsNetgenUnavailable(lastRes))
                {
                    useNetgen = false;
                    lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: true, useNetgen: false, logName: "gmsh_nonetgen.log");
                    if (IsGmshSuccess(lastRes, mshPath))
                        return false;
                }
            }

            // Fallback: Direct Surface Loop without ClassifySurfaces/CreateGeometry
            lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: false, useNetgen: useNetgen, logName: "gmsh_fallback.log");
            if (IsGmshSuccess(lastRes, mshPath))
                return false;

            if (useNetgen && IsNetgenUnavailable(lastRes))
            {
                lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_fallback_nonetgen.log");
                if (IsGmshSuccess(lastRes, mshPath))
                    return false;
            }

            // Fallback for dense voxel/marching-cubes STLs with touching pinch edges or overlapping facets:
            // (1) Laplacian pre-melting + HC smoothing to separate zero-distance voxel pinches;
            // (2) If still self-intersecting, cavity-preserving Z-ray-parity voxel resampling with hard ±5% volume gate.
            if (IsOverlappingFacetFailure(lastRes))
            {
                string repairedFileName = "input_mm_repaired.stl";
                string repairedPath = Path.Combine(caseDir, repairedFileName);
                try
                {
                    StlSmoother.SmoothStl(stlPath, repairedPath, iterations: 2, preMeltingSteps: 2);
                    List<StlTriangle> cleanedRepaired = CleanStlTriangles(ReadStlTriangles(repairedPath), 1f);
                    if (cleanedRepaired.Count >= 4)
                    {
                        StlWriter.WriteBinary(repairedPath, cleanedRepaired);
                        lastRes = TryRunGmsh(gmshExe, caseDir, repairedFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_repaired.log");
                        if (IsGmshSuccess(lastRes, mshPath))
                            return false;
                    }
                }
                catch
                {
                    // Fall through to cavity-preserving voxel-resample fallback
                }

                if (IsOverlappingFacetFailure(lastRes))
                {
                    string resampledFileName = "input_mm_resampled.stl";
                    string resampledPath = Path.Combine(caseDir, resampledFileName);
                    double initialPitch = Math.Clamp(targetSize * 0.4, 1.0, 2.2);
                    double[] candidatePitches = new[] { initialPitch, 1.5, 1.0, 0.75, 0.5 }
                        .Where(p => p <= initialPitch + 1e-6)
                        .Distinct()
                        .OrderByDescending(p => p)
                        .ToArray();

                    foreach (double pitchMm in candidatePitches)
                    {
                        if (TryVoxelResampleStl(request, stlPath, resampledPath, pitchMm, caseDir, out double origVolMm3, out double newVolMm3, out double relErr))
                        {
                            SimulationLog.Warning(
                                $"{OutputConventions.MeshTag} Gmsh FEM used cavity-preserving ray-parity resample fallback " +
                                $"(pitch={pitchMm:F2} mm, V_orig={origVolMm3:F1} mm³, V_new={newVolMm3:F1} mm³, relErr={relErr * 100.0:F2}%).");
                            lastRes = TryRunGmsh(gmshExe, caseDir, resampledFileName, mshFileName, mshPath, order, minSize, maxSize, targetSize, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_resampled.log");
                            if (IsGmshSuccess(lastRes, mshPath))
                                return true;
                        }
                    }
                }
            }

            if (lastRes.TimedOut)
            {
                throw new MeshGenerationException(
                    $"Gmsh timed out after {_options.TimeoutSeconds}s while meshing '{stlPath}'.",
                    "FemGmshTimeout");
            }

            throw new MeshGenerationException(
                $"Gmsh failed to generate 3D FEM mesh (exit={lastRes.ExitCode}): {TruncateError(lastRes.StdErr, lastRes.StdOut)}",
                "FemGmshFailed");
        }

        private FemCommandResult TryRunGmsh(
            string gmshExe,
            string caseDir,
            string stlFileName,
            string mshFileName,
            string mshPath,
            int order,
            double minSize,
            double maxSize,
            double targetSize,
            int threads,
            IReadOnlyDictionary<string, string> env,
            bool classifySurfaces,
            bool useNetgen,
            string logName)
        {
            if (File.Exists(mshPath))
            {
                try { File.Delete(mshPath); } catch { }
            }

            string geoFileName = classifySurfaces
                ? (useNetgen ? "mesh_remesh.geo" : "mesh_remesh_opt.geo")
                : (useNetgen ? "mesh_direct.geo" : "mesh_direct_opt.geo");
            string geoPath = Path.Combine(caseDir, geoFileName);
            File.WriteAllText(geoPath, BuildGmshGeo(stlFileName, minSize, maxSize, targetSize, classifySurfaces, useNetgen));

            string args = BuildGmshArguments(geoFileName, mshFileName, order, threads, useNetgen);
            FemCommandResult res = _runner.Run(gmshExe, args, caseDir, env, _options.TimeoutSeconds);
            File.WriteAllText(Path.Combine(caseDir, logName), res.StdOut + Environment.NewLine + res.StdErr);
            return res;
        }

        private static bool IsGmshSuccess(FemCommandResult res, string mshPath)
            => res.ExitCode == 0 && !res.TimedOut && File.Exists(mshPath) && new FileInfo(mshPath).Length > 0;

        private static bool IsNetgenUnavailable(FemCommandResult res)
        {
            string combined = (res.StdErr ?? string.Empty) + "\n" + (res.StdOut ?? string.Empty);
            return combined.Contains("Netgen", StringComparison.OrdinalIgnoreCase)
                && combined.Contains("not compiled", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOverlappingFacetFailure(FemCommandResult res)
        {
            string combined = (res.StdErr ?? string.Empty) + "\n" + (res.StdOut ?? string.Empty);
            return combined.Contains("overlapping facets", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Invalid boundary mesh", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("No elements in volume", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryVoxelResampleStl(
            MeshRequest request,
            string inputStlPath,
            string outputStlPath,
            double pitchMm,
            string caseDir,
            out double origVolMm3,
            out double newVolMm3,
            out double relErr)
        {
            origVolMm3 = 0.0;
            newVolMm3 = 0.0;
            relErr = double.PositiveInfinity;

            try
            {
                string? python = ProcessExternalOptimizerTransport.ResolvePythonExecutable(
                    request.Config.ExternalOptimizer ?? new ExternalOptimizerConfig());
                if (string.IsNullOrWhiteSpace(python))
                    return false;

                const double maxVolumeRelError = 0.05;
                string scriptPath = Path.Combine(caseDir, "resample_stl.py");
                File.WriteAllText(scriptPath, """
import sys, numpy as np, trimesh
from skimage import measure

in_stl, out_stl, pitch, max_rel_err = sys.argv[1], sys.argv[2], float(sys.argv[3]), float(sys.argv[4])
m = trimesh.load(in_stl, force="mesh")
if isinstance(m, trimesh.Scene):
    m = trimesh.util.concatenate([g for g in m.geometry.values() if isinstance(g, trimesh.Trimesh)])
orig_vol = abs(float(m.volume))
if orig_vol <= 1e-6:
    sys.exit(3)

# Cavity-preserving vectorized Z-ray odd-even parity voxelization (never uses .fill()!)
tris = np.asarray(m.triangles, dtype=np.float64)
bmin = m.bounds[0]
bmax = m.bounds[1]
nx = max(4, int(np.ceil((bmax[0] - bmin[0]) / pitch)) + 1)
ny = max(4, int(np.ceil((bmax[1] - bmin[1]) / pitch)) + 1)
nz = max(4, int(np.ceil((bmax[2] - bmin[2]) / pitch)) + 1)

if nx * ny * nz > 120_000_000:
    sys.exit(4)

# Tiny irrational XY jitter ensures rays never hit triangle edges/vertices exactly
xs = bmin[0] + (np.arange(nx) + 0.500137) * pitch
ys = bmin[1] + (np.arange(ny) + 0.500293) * pitch
z0 = bmin[2] + 0.5 * pitch

parity = np.zeros((nx, ny, nz + 1), dtype=np.uint8)
a = tris[:, 0, :]
b = tris[:, 1, :]
c = tris[:, 2, :]

abx, aby = b[:, 0] - a[:, 0], b[:, 1] - a[:, 1]
acx, acy = c[:, 0] - a[:, 0], c[:, 1] - a[:, 1]
det = abx * acy - aby * acx
valid = np.abs(det) > 1e-12
a, b, c = a[valid], b[valid], c[valid]
abx, aby, acx, acy, det = abx[valid], aby[valid], acx[valid], acy[valid], det[valid]
inv_det = 1.0 / det

tx_min = np.floor((np.minimum(np.minimum(a[:, 0], b[:, 0]), c[:, 0]) - bmin[0]) / pitch).astype(np.int64)
tx_max = np.ceil((np.maximum(np.maximum(a[:, 0], b[:, 0]), c[:, 0]) - bmin[0]) / pitch).astype(np.int64)
ty_min = np.floor((np.minimum(np.minimum(a[:, 1], b[:, 1]), c[:, 1]) - bmin[1]) / pitch).astype(np.int64)
ty_max = np.ceil((np.maximum(np.maximum(a[:, 1], b[:, 1]), c[:, 1]) - bmin[1]) / pitch).astype(np.int64)

tx_min = np.clip(tx_min, 0, nx - 1)
tx_max = np.clip(tx_max, 0, nx - 1)
ty_min = np.clip(ty_min, 0, ny - 1)
ty_max = np.clip(ty_max, 0, ny - 1)

az = a[:, 2]
abz = b[:, 2] - az
acz = c[:, 2] - az

for i in range(len(a)):
    ix0, ix1 = int(tx_min[i]), int(tx_max[i])
    iy0, iy1 = int(ty_min[i]), int(ty_max[i])
    gx = xs[ix0:ix1 + 1][:, None] - a[i, 0]
    gy = ys[iy0:iy1 + 1][None, :] - a[i, 1]
    u = (gx * acy[i] - gy * acx[i]) * inv_det[i]
    v = (abx[i] * gy - aby[i] * gx) * inv_det[i]
    hit = (u >= 0.0) & (v >= 0.0) & (u + v <= 1.0)
    if not np.any(hit):
        continue
    hi, hj = np.nonzero(hit)
    zh = az[i] + u[hi, hj] * abz[i] + v[hi, hj] * acz[i]
    iz = np.ceil((zh - z0) / pitch).astype(np.int64)
    iz = np.clip(iz, 0, nz)
    parity[ix0 + hi, iy0 + hj, iz] ^= 1

occ = (np.bitwise_xor.accumulate(parity, axis=2)[:, :, :nz] & 1).astype(np.float32)
grid = np.pad(occ, 1, mode="constant", constant_values=0.0)
verts, faces, _, _ = measure.marching_cubes(grid, level=0.5, spacing=(pitch, pitch, pitch))
verts = verts + (bmin - np.array([0.5 * pitch, 0.5 * pitch, 0.5 * pitch]))
rm = trimesh.Trimesh(vertices=verts, faces=faces)
rm.fix_normals()
new_vol = abs(float(rm.volume))
rel_err = abs(new_vol - orig_vol) / orig_vol
print(f"RESAMPLE_VOL {orig_vol:.6f} {new_vol:.6f} {rel_err:.6f}")
if rel_err > max_rel_err:
    sys.exit(2)
rm.export(out_stl)
""");

                string args = string.Format(
                    CultureInfo.InvariantCulture,
                    "\"{0}\" \"{1}\" \"{2}\" {3:G9} {4:G9}",
                    scriptPath,
                    inputStlPath,
                    outputStlPath,
                    pitchMm,
                    maxVolumeRelError);
                FemCommandResult res = _runner.Run(python, args, caseDir, null, Math.Min(120, Math.Max(30, _options.TimeoutSeconds)));
                File.WriteAllText(
                    Path.Combine(caseDir, $"resample_{pitchMm:F2}.log"),
                    res.StdOut + Environment.NewLine + res.StdErr);

                foreach (string line in (res.StdOut ?? string.Empty).Split('\n'))
                {
                    if (!line.StartsWith("RESAMPLE_VOL ", StringComparison.Ordinal)) continue;
                    string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double ov)
                        && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double nv)
                        && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double re))
                    {
                        origVolMm3 = ov;
                        newVolMm3 = nv;
                        relErr = re;
                    }
                }

                if (res.ExitCode != 0 || res.TimedOut || !File.Exists(outputStlPath) || new FileInfo(outputStlPath).Length == 0)
                {
                    if (res.ExitCode == 2)
                    {
                        SimulationLog.Warning(
                            $"{OutputConventions.MeshTag} Rejected voxel-resample at pitch={pitchMm:F2} mm: " +
                            $"volume error {relErr * 100.0:F2}% exceeded 5.0% gate (V_orig={origVolMm3:F1}, V_new={newVolMm3:F1} mm³).");
                    }
                    return false;
                }

                return relErr <= maxVolumeRelError;
            }
            catch
            {
                return false;
            }
        }

        private string BuildGmshGeo(string stlFileName, double minSize, double maxSize, double targetSize, bool classifySurfaces, bool useNetgen)
        {
            var sb = new StringBuilder();
            if (!classifySurfaces)
                sb.AppendLine("Mesh.StlRemoveDuplicateTriangles = 1;");
            sb.AppendLine($"Merge \"{stlFileName}\";");
            sb.AppendLine("Mesh.Algorithm = 6;"); // Frontal-Delaunay 2D
            sb.AppendLine(classifySurfaces ? "Mesh.Algorithm3D = 10;" : "Mesh.Algorithm3D = 1;"); // HXT 3D (sliver exudation) with Delaunay fallback
            sb.AppendLine("Mesh.RandomSeed = 1;");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mesh.CharacteristicLengthMin = {0:G9};", minSize));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mesh.CharacteristicLengthMax = {0:G9};", Math.Min(maxSize, targetSize)));
            if (_options.MeshSizeFromCurvature > 0)
            {
                sb.AppendLine($"Mesh.MeshSizeFromCurvature = {_options.MeshSizeFromCurvature};");
            }
            sb.AppendLine("Mesh.MeshSizeExtendFromBoundary = 1;");
            sb.AppendLine("Mesh.Optimize = 1;");
            sb.AppendLine("Mesh.OptimizeThreshold = 0.5;");
            if (_options.SecondOrderLinear)
            {
                sb.AppendLine("Mesh.SecondOrderLinear = 1;");
            }
            sb.AppendLine(useNetgen ? "Mesh.OptimizeNetgen = 1;" : "Mesh.OptimizeNetgen = 0;");

            if (classifySurfaces)
            {
                sb.AppendLine("ClassifySurfaces{40 * Pi / 180, 1, 1};");
                sb.AppendLine("CreateGeometry;");
                sb.AppendLine("s[] = Surface{:};");
                sb.AppendLine("Surface Loop(1) = s[];");
                sb.AppendLine("Volume(1) = {1};");
            }
            else
            {
                sb.AppendLine("Surface Loop(1) = {1};");
                sb.AppendLine("Volume(1) = {1};");
            }

            return sb.ToString();
        }

        private static string BuildGmshArguments(string geoFileName, string mshFileName, int order, int threads, bool useNetgen)
        {
            string opt = useNetgen ? " -optimize_netgen" : " -optimize";
            return $"\"{geoFileName}\" -3 -order {order} -format msh2 -nt {threads}{opt} -o \"{mshFileName}\"";
        }

        /// <summary>
        /// Parses Gmsh MSH 2.2 ASCII file, maps C3D10 nodes (swapping 9 and 10 from Gmsh to CalculiX),
        /// repairs inverted tetrahedra, and validates minimum scaled Jacobian.
        /// </summary>
        internal static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements, double MinJacobian, double TotalVolumeMm3)
            ParseAndValidateMsh2(string mshPath, int expectedOrder, double minJacobianThreshold)
        {
            var nodes = new Dictionary<int, FemNode>();
            var elements = new List<FemTetElement>();

            using var reader = new StreamReader(mshPath);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (trimmed == "$Nodes")
                {
                    string? countLine = reader.ReadLine();
                    if (countLine == null || !int.TryParse(countLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int nodeCount))
                        throw new MeshGenerationException("Invalid $Nodes header in Gmsh MSH 2.2 file.", "FemInvalidMesh");

                    for (int i = 0; i < nodeCount; i++)
                    {
                        string? nLine = reader.ReadLine();
                        if (nLine == null) break;
                        string[] parts = nLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 4) continue;

                        int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                        double x = double.Parse(parts[1], CultureInfo.InvariantCulture);
                        double y = double.Parse(parts[2], CultureInfo.InvariantCulture);
                        double z = double.Parse(parts[3], CultureInfo.InvariantCulture);
                        nodes[id] = new FemNode(id, x, y, z);
                    }
                }
                else if (trimmed == "$Elements")
                {
                    string? countLine = reader.ReadLine();
                    if (countLine == null || !int.TryParse(countLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int elemCount))
                        throw new MeshGenerationException("Invalid $Elements header in Gmsh MSH 2.2 file.", "FemInvalidMesh");

                    int nextElemId = 1;
                    for (int i = 0; i < elemCount; i++)
                    {
                        string? eLine = reader.ReadLine();
                        if (eLine == null) break;
                        string[] parts = eLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 5) continue;

                        int elemType = int.Parse(parts[1], CultureInfo.InvariantCulture);
                        int numTags = int.Parse(parts[2], CultureInfo.InvariantCulture);
                        int nodeStart = 3 + numTags;

                        if (elemType == 4 && parts.Length >= nodeStart + 4)
                        {
                            int[] n = new int[4];
                            for (int k = 0; k < 4; k++)
                                n[k] = int.Parse(parts[nodeStart + k], CultureInfo.InvariantCulture);
                            elements.Add(new FemTetElement { Id = nextElemId++, Order = 1, Nodes = n });
                        }
                        else if (elemType == 11 && parts.Length >= nodeStart + 10)
                        {
                            // Gmsh MSH2 type 11: (1,2,3,4, 5=12, 6=23, 7=31, 8=14, 9=34, 10=24)
                            // CalculiX C3D10:    (1,2,3,4, 5=12, 6=23, 7=31, 8=14, 9=24, 10=34) -> swap 9 & 10!
                            int[] n = new int[10];
                            for (int k = 0; k < 10; k++)
                                n[k] = int.Parse(parts[nodeStart + k], CultureInfo.InvariantCulture);
                            (n[8], n[9]) = (n[9], n[8]);
                            elements.Add(new FemTetElement { Id = nextElemId++, Order = 2, Nodes = n });
                        }
                    }
                }
            }

            if (nodes.Count == 0 || elements.Count == 0)
            {
                throw new MeshGenerationException(
                    $"Gmsh MSH 2.2 file '{mshPath}' contains no 3D tetrahedral elements (nodes={nodes.Count}, tets={elements.Count}).",
                    "FemEmptyMesh");
            }

            // Validate orientation & scaled Jacobian, repairing negative-volume elements consistently
            double minJacobian = double.MaxValue;
            double totalVolumeMm3 = 0.0;

            foreach (FemTetElement el in elements)
            {
                double vol = ComputeSignedTetVolume(nodes, el.Nodes);
                if (vol < 0.0)
                {
                    RepairTetOrientation(el);
                    vol = ComputeSignedTetVolume(nodes, el.Nodes);
                }

                double scaledJac = ComputeScaledJacobian(nodes, el.Nodes, vol);
                if (vol <= 0.0 || !double.IsFinite(scaledJac) || scaledJac <= 0.0 || scaledJac < minJacobianThreshold)
                {
                    throw new MeshGenerationException(
                        $"Degenerate or inverted tetrahedral element #{el.Id} (volume={vol:G6}, scaledJacobian={scaledJac:G4} < {minJacobianThreshold:G4}).",
                        "FemInvertedElement");
                }

                if (scaledJac < minJacobian)
                    minJacobian = scaledJac;
                totalVolumeMm3 += vol;
            }

            return (nodes, elements, minJacobian, totalVolumeMm3);
        }

        /// <summary>
        /// Swaps vertices 1 and 2 (0-based) and updates C3D10 mid-edge nodes accordingly
        /// (0-based swaps: 4&lt;-&gt;6 and 8&lt;-&gt;9 in CalculiX ordering) to flip negative volume to positive.
        /// </summary>
        internal static void RepairTetOrientation(FemTetElement el)
        {
            int[] n = el.Nodes;
            (n[1], n[2]) = (n[2], n[1]);
            if (el.Order == 2 && n.Length >= 10)
            {
                (n[4], n[6]) = (n[6], n[4]);
                (n[8], n[9]) = (n[9], n[8]);
            }
        }

        internal static double ComputeSignedTetVolume(IReadOnlyDictionary<int, FemNode> nodes, int[] tetNodes)
        {
            FemNode p0 = nodes[tetNodes[0]];
            FemNode p1 = nodes[tetNodes[1]];
            FemNode p2 = nodes[tetNodes[2]];
            FemNode p3 = nodes[tetNodes[3]];

            double ax = p1.X - p0.X, ay = p1.Y - p0.Y, az = p1.Z - p0.Z;
            double bx = p2.X - p0.X, by = p2.Y - p0.Y, bz = p2.Z - p0.Z;
            double cx = p3.X - p0.X, cy = p3.Y - p0.Y, cz = p3.Z - p0.Z;

            double crossX = ay * bz - az * by;
            double crossY = az * bx - ax * bz;
            double crossZ = ax * by - ay * bx;

            return (crossX * cx + crossY * cy + crossZ * cz) / 6.0;
        }

        internal static double ComputeScaledJacobian(IReadOnlyDictionary<int, FemNode> nodes, int[] tetNodes, double signedVol)
        {
            if (signedVol <= 0.0)
                return -1.0;

            FemNode p0 = nodes[tetNodes[0]];
            FemNode p1 = nodes[tetNodes[1]];
            FemNode p2 = nodes[tetNodes[2]];
            FemNode p3 = nodes[tetNodes[3]];

            double det = 6.0 * signedVol;

            double l01 = EdgeLen(p0, p1);
            double l02 = EdgeLen(p0, p2);
            double l03 = EdgeLen(p0, p3);
            double l12 = EdgeLen(p1, p2);
            double l13 = EdgeLen(p1, p3);
            double l23 = EdgeLen(p2, p3);

            double d0 = l01 * l02 * l03;
            double d1 = l01 * l12 * l13;
            double d2 = l02 * l12 * l23;
            double d3 = l03 * l13 * l23;

            double maxDenom = Math.Max(Math.Max(d0, d1), Math.Max(d2, d3));
            if (maxDenom <= 1e-30)
                return 0.0;

            // Normalized so equilateral tetrahedron = 1.0
            double scaled = Math.Sqrt(2.0) * det / maxDenom;
            return Math.Min(1.0, scaled);
        }

        private static double EdgeLen(FemNode a, FemNode b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static double ComputeBBoxDiagonal(IEnumerable<FemNode> nodes)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (FemNode n in nodes)
            {
                if (n.X < minX) minX = n.X;
                if (n.Y < minY) minY = n.Y;
                if (n.Z < minZ) minZ = n.Z;
                if (n.X > maxX) maxX = n.X;
                if (n.Y > maxY) maxY = n.Y;
                if (n.Z > maxZ) maxZ = n.Z;
            }
            double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Extracts exterior boundary faces directly from the tetrahedral volume mesh,
        /// tagging each face with its CalculiX face identifier (S1..S4).
        /// </summary>
        internal static List<FemSurfaceFace> ExtractBoundaryFaces(
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements)
        {
            // CalculiX C3D4 / C3D10 face definitions (0-based local node indices):
            // S1: corners (0, 1, 2), mids (4, 5, 6)
            // S2: corners (0, 3, 1), mids (7, 8, 4)
            // S3: corners (1, 3, 2), mids (8, 9, 5)
            // S4: corners (2, 3, 0), mids (9, 7, 6)
            (string Label, int A, int B, int C, int M0, int M1, int M2)[] faceDefs =
            {
                ("S1", 0, 1, 2, 4, 5, 6),
                ("S2", 0, 3, 1, 7, 8, 4),
                ("S3", 1, 3, 2, 8, 9, 5),
                ("S4", 2, 3, 0, 9, 7, 6)
            };

            var faceMap = new Dictionary<(int, int, int), (int Count, FemSurfaceFace Face)>();

            foreach (FemTetElement el in elements)
            {
                int[] n = el.Nodes;
                bool isQuadratic = el.Order == 2 && n.Length >= 10;

                foreach (var fd in faceDefs)
                {
                    int c0 = n[fd.A];
                    int c1 = n[fd.B];
                    int c2 = n[fd.C];
                    var key = CanonicalFaceKey(c0, c1, c2);

                    if (faceMap.TryGetValue(key, out var existing))
                    {
                        faceMap[key] = (existing.Count + 1, existing.Face);
                    }
                    else
                    {
                        double area = ComputeTriangleArea(nodes[c0], nodes[c1], nodes[c2]);
                        int[] mids = isQuadratic
                            ? new[] { n[fd.M0], n[fd.M1], n[fd.M2] }
                            : Array.Empty<int>();
                        faceMap[key] = (1, new FemSurfaceFace(el.Id, fd.Label, c0, c1, c2, mids, area));
                    }
                }
            }

            var boundary = new List<FemSurfaceFace>();
            foreach (var entry in faceMap.Values)
            {
                if (entry.Count == 1)
                    boundary.Add(entry.Face);
            }
            return boundary;
        }

        private static (int, int, int) CanonicalFaceKey(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return (a, b, c);
        }

        private static double ComputeTriangleArea(FemNode a, FemNode b, FemNode c)
        {
            double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            double cx = uy * vz - uz * vy;
            double cy = uz * vx - ux * vz;
            double cz = ux * vy - uy * vx;
            return 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
        }

        private static HashSet<int> CollectSurfaceNodeIds(IReadOnlyList<FemSurfaceFace> boundaryFaces)
        {
            var ids = new HashSet<int>();
            foreach (FemSurfaceFace face in boundaryFaces)
            {
                ids.Add(face.C0);
                ids.Add(face.C1);
                ids.Add(face.C2);
                foreach (int mid in face.MidEdgeNodes)
                    ids.Add(mid);
            }
            return ids;
        }

        /// <summary>
        /// Computes consistent nodal load weights summing to 1.0 for uniform traction on a surface zone:
        /// T6 (C3D10): 0 on corner nodes, A/3 on each of the 3 mid-edge nodes;
        /// T3 (C3D4): A/3 on each of the 3 corner nodes;
        /// Fallback: uniform 1/N across matched nodes if no faces matched.
        /// </summary>
        internal static Dictionary<int, double> ComputeConsistentForceWeights(
            IReadOnlyList<int> matchedNodes,
            IReadOnlyList<FemSurfaceFace> matchedFaces,
            int elementOrder)
        {
            var raw = new Dictionary<int, double>();
            double totalArea = 0.0;

            if (matchedFaces.Count > 0)
            {
                foreach (FemSurfaceFace face in matchedFaces)
                {
                    if (face.AreaMm2 <= 0.0) continue;
                    totalArea += face.AreaMm2;

                    if (elementOrder == 2 && face.MidEdgeNodes.Length == 3)
                    {
                        double w = face.AreaMm2 / 3.0;
                        foreach (int mid in face.MidEdgeNodes)
                            raw[mid] = raw.GetValueOrDefault(mid) + w;
                    }
                    else
                    {
                        double w = face.AreaMm2 / 3.0;
                        raw[face.C0] = raw.GetValueOrDefault(face.C0) + w;
                        raw[face.C1] = raw.GetValueOrDefault(face.C1) + w;
                        raw[face.C2] = raw.GetValueOrDefault(face.C2) + w;
                    }
                }
            }

            var normalized = new Dictionary<int, double>();
            if (totalArea > 0.0 && raw.Count > 0)
            {
                foreach (var kvp in raw.OrderBy(k => k.Key))
                    normalized[kvp.Key] = kvp.Value / totalArea;
            }
            else if (matchedNodes.Count > 0)
            {
                double w = 1.0 / matchedNodes.Count;
                foreach (int nid in matchedNodes)
                    normalized[nid] = w;
            }

            return normalized;
        }

        private static void WriteCalculixMeshInp(
            string meshInpPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            int order,
            IReadOnlyDictionary<string, List<int>> zoneNodes,
            IReadOnlyDictionary<string, List<FemSurfaceFace>> zoneFaces)
        {
            using var sw = new StreamWriter(meshInpPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            sw.WriteLine("*NODE, NSET=NALL");
            foreach (FemNode node in nodes.Values.OrderBy(n => n.Id))
            {
                sw.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}, {1:G12}, {2:G12}, {3:G12}",
                    node.Id, node.X, node.Y, node.Z));
            }

            string elemType = order == 1 ? "C3D4" : "C3D10";
            sw.WriteLine($"*ELEMENT, TYPE={elemType}, ELSET=EALL");
            foreach (FemTetElement el in elements)
            {
                sw.Write(el.Id.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < el.Nodes.Length; i++)
                {
                    sw.Write(", ");
                    sw.Write(el.Nodes[i].ToString(CultureInfo.InvariantCulture));
                }
                sw.WriteLine();
            }

            foreach (var kvp in zoneNodes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Value.Count == 0) continue;
                string setName = SanitizeSetName("N_" + kvp.Key);
                sw.WriteLine($"*NSET, NSET={setName}");
                WriteWrappedIntList(sw, kvp.Value);
            }

            foreach (var kvp in zoneFaces.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Value.Count == 0) continue;
                string surfName = SanitizeSetName("SURF_" + kvp.Key);
                sw.WriteLine($"*SURFACE, NAME={surfName}, TYPE=ELEMENT");
                foreach (FemSurfaceFace face in kvp.Value)
                {
                    sw.WriteLine($"{face.ElementId.ToString(CultureInfo.InvariantCulture)}, {face.FaceLabel}");
                }
            }
        }

        internal static string SanitizeSetName(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? char.ToUpperInvariant(c) : '_');
            }
            string cleaned = sb.ToString();
            return cleaned.Length > 75 ? cleaned.Substring(0, 75) : cleaned;
        }

        private static void WriteWrappedIntList(StreamWriter sw, IReadOnlyList<int> ids)
        {
            const int perLine = 10;
            for (int i = 0; i < ids.Count; i++)
            {
                if (i > 0 && i % perLine == 0)
                    sw.WriteLine();
                else if (i > 0)
                    sw.Write(", ");
                sw.Write(ids[i].ToString(CultureInfo.InvariantCulture));
            }
            sw.WriteLine();
        }

        private static string TruncateError(string stderr, string stdout)
        {
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            combined = combined.Trim();
            return combined.Length > 600 ? combined.Substring(combined.Length - 600) : combined;
        }
    }
}
