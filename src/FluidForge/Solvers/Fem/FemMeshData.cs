using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    public sealed record FemNode(int Id, double X, double Y, double Z)
    {
        public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    }

    public sealed class FemTetElement
    {
        public int Id { get; init; }
        /// <summary>1 = C3D4 (4 nodes), 2 = C3D10 (10 nodes in CalculiX order).</summary>
        public int Order { get; init; }
        public int[] Nodes { get; init; } = Array.Empty<int>();
    }

    public sealed record FemSurfaceFace(
        int ElementId,
        string FaceLabel,
        int C0,
        int C1,
        int C2,
        int[] MidEdgeNodes,
        double AreaMm2)
    {
        /// <summary>Unit normal pointing out of the solid (away from the element's fourth corner).</summary>
        public double[] OutwardNormal { get; init; } = Array.Empty<double>();
    }

    /// <summary>Effective FEM element sizes and their derivation (Phase 5.1 WP1).</summary>
    public sealed record FemSizing(
        double TargetMm,
        double MinMm,
        double CharacteristicLengthMm,
        double MinWallThicknessMm,
        string Mode,
        string GovernedBy,
        long EstimatedElements)
    {
        /// <summary>
        /// WP 7.5-FEM.3B: h_global / <see cref="TargetMm"/> (1 = uniform sizing). With local thickness sizing,
        /// <see cref="TargetMm"/> is the thin-wall size t_min / n_t and h_global = L_ref / N_L is the upper bound of the field.
        /// The ratio stays constant under every scaling (refinement, h/1.5, budget, retry ladder).
        /// </summary>
        public double GlobalCapRatio { get; init; } = 1.0;

        /// <summary>True when the local wall-thickness size field is active (<see cref="FemOptions.LocalThicknessSizing"/>).</summary>
        public bool LocalThickness { get; init; }

        /// <summary>Unscaled <see cref="TargetMm"/> at refinement 1; the thickness field scales with TargetMm / this value.</summary>
        public double ReferenceTargetMm { get; init; }

        /// <summary>h_global: largest element size (Gmsh <c>CharacteristicLengthMax</c>).</summary>
        public double GlobalMm => TargetMm * GlobalCapRatio;
    }

    /// <summary>Element sizes after applying the element budget (<see cref="ElementBudgetPolicy.ScaleToFit"/>).</summary>
    /// <param name="Primary">Sizing of the primary mesh (h).</param>
    /// <param name="Convergence">Sizing of the mesh-convergence mesh (h / 1.5), or null when it is not built.</param>
    /// <param name="ConvergenceSkipped">True when the requested mesh-convergence check was dropped to fit the budget.</param>
    public sealed record FemBudgetSizing(FemSizing Primary, FemSizing? Convergence, bool ConvergenceSkipped);

    /// <summary>One rung of the mesher retry ladder (Phase 5.1 WP2).</summary>
    public sealed record GmshAttempt(
        string Label,
        double TargetMm,
        double MinMm,
        bool SwapAlgorithm,
        double OptimizeThreshold,
        int Smoothing)
    {
        /// <summary>File name of the combined surface size field (Gmsh list-based view) in the case directory, or null.</summary>
        public string? SizeFieldPos { get; init; }

        /// <summary>WP 7.5-FEM.3B: file name of the volumetric size grid (Gmsh <c>Structured</c> field), or null.</summary>
        public string? SizeGridFile { get; init; }

        /// <summary>WP 7.5-FEM.3B: largest element size h_global (<c>CharacteristicLengthMax</c>); 0 = <see cref="TargetMm"/>.</summary>
        public double MaxMm { get; init; }

        /// <summary>Effective <c>CharacteristicLengthMax</c>.</summary>
        public double EffectiveMaxMm => MaxMm > 0 ? MaxMm : TargetMm;

        /// <summary>
        /// WP 7.5-FEM.4: <see cref="SizeFieldPos"/> holds two views (0 = surface triangles, 1 = adapted volume tetrahedra),
        /// combined with the <see cref="SizeGridFile"/> grid by a Gmsh <c>Min</c> field.
        /// </summary>
        public bool AdaptiveViews { get; init; }
    }

    /// <summary>Element-quality distribution of a tetrahedral mesh (Phase 5.1 WP2).</summary>
    public sealed record FemMeshQuality(
        double MinScaledJacobian,
        double JacobianP01,
        double SliverFraction,
        int InvalidElementCount,
        int FirstInvalidElementId,
        string FirstInvalidReason,
        double MinGaussJacobianRatio,
        double TotalVolumeMm3);

    /// <summary>
    /// Persisted metadata alongside <c>mesh.inp</c> (<c>mesh_meta.json</c>) used by
    /// <see cref="CalculixDeckGenerator"/> and <see cref="CalculixResultParser"/>.
    /// </summary>
    public sealed class FemMeshMeta
    {
        public int ElementOrder { get; set; } = 2;
        public int NodeCount { get; set; }
        public int ElementCount { get; set; }
        public double MinJacobian { get; set; }
        public double TotalVolumeMm3 { get; set; }
        public double BBoxDiagonalMm { get; set; }
        public double EffectiveTargetElementSizeMm { get; set; }
        public double JacobianP01 { get; set; }
        public double SliverFraction { get; set; }
        public int MeshAttempts { get; set; } = 1;
        public double CharacteristicLengthMm { get; set; }
        public double MinWallThicknessMm { get; set; }
        public string SizingMode { get; set; } = "Relative";

        /// <summary>True when the element budget forced a coarser mesh or dropped the requested mesh-convergence check.</summary>
        public bool BudgetCapped { get; set; }

        /// <summary>
        /// WP 7.5-FEM.3A: true when the requested h/1.5 convergence mesh was deferred to ChampionVerification because this
        /// is an optimization-loop evaluation (single production mesh, <c>Fem_MeshConvergenceDeferred = 1</c>).
        /// </summary>
        public bool ConvergenceDeferred { get; set; }

        /// <summary>WP 7.5-FEM.3A: effective element budget used for this mesh (hardware limit).</summary>
        public int MaxElements { get; set; }

        /// <summary>WP 7.5-FEM.3A: origin of <see cref="MaxElements"/> (explicit override, MaxRamGb or default).</summary>
        public string? MaxElementsSource { get; set; }

        /// <summary>h_used / h_preset of the primary mesh (1 = not scaled).</summary>
        public double BudgetScaleFactor { get; set; } = 1.0;

        /// <summary>True when <see cref="StlSurfaceRemesher"/> decimated the surface STL before Gmsh.</summary>
        public bool UsedSurfaceRemesh { get; set; }

        /// <summary>
        /// Largest deviation (mm) of the calculation surface from the manufacturing STL measured by
        /// <see cref="StlSurfaceRemesher"/> (0 when the STL was meshed unchanged). The manufacturing STL is never changed.
        /// </summary>
        public double SurfaceRemeshMaxDevMm { get; set; }

        /// <summary>Elements per full circle of the curvature part of the size field (always the configured value; 0 = off).</summary>
        public int CurvatureElementsPerCircleUsed { get; set; }

        /// <summary>WP 7.5-FEM.3B: true when the local wall-thickness size field was active.</summary>
        public bool LocalThicknessSizing { get; set; }

        /// <summary>WP 7.5-FEM.3B: h_global = largest element size (mm).</summary>
        public double GlobalElementSizeMm { get; set; }

        /// <summary>WP 7.5-FEM.3B: smallest value of the combined size field (mm).</summary>
        public double LocalMinElementSizeMm { get; set; }

        /// <summary>WP 7.5-FEM.3B: element estimate from the local field before Gmsh ran.</summary>
        public long EstimatedElements { get; set; }

        public int SupportNodeCount { get; set; }

        /// <summary>Relative path of the WP2.5 convergence mesh (h / 1.5), or null when the check is off.</summary>
        public string? ConvergenceMeshInp { get; set; }

        /// <summary>WP 7.5-FEM.4: true when this case runs error-driven adaptive refinement (Pass 1 is the coarse mesh).</summary>
        public bool AdaptationEnabled { get; set; }

        /// <summary>WP 7.5-FEM.4: 0 = primary (coarse Pass 1) mesh, n = mesh of adaptation pass n (sub-folder <c>amr&lt;n&gt;</c>).</summary>
        public int AmrPass { get; set; }

        /// <summary>WP 7.5-FEM.4: h_coarse / h of the Pass 1 mesh (<see cref="FemAdaptationOptions.CoarseScaleFactor"/>).</summary>
        public double AmrCoarseScaleFactor { get; set; }

        /// <summary>WP 7.5-FEM.4: preset target size h (mm) that bounds the adapted field from above (geometry field).</summary>
        public double AmrReferenceTargetMm { get; set; }

        /// <summary>
        /// WP 7.5-FEM.4: local-field element estimate of the uniform mesh the preset reports without adaptation (h/1.5 with
        /// the mesh-convergence check, else h); calibrated with the measured Pass 1 count for <c>Fem_AmrElementReductionRatio</c>.
        /// </summary>
        public long AmrUniformReferenceEstimatedElements { get; set; }

        /// <summary>
        /// Consistent nodal area vectors (mm²) of Pressure zones: node → Σ_faces ∫N_i dA · n_out
        /// (T6: A/3 on mid-edge nodes, 0 on corners; T3: A/3 on corners). Nodal pressure force = −p · vector.
        /// </summary>
        public Dictionary<string, Dictionary<int, double[]>> ZoneNodalAreaVectorsMm2 { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Σ A·n_out per zone (mm²): pressure resultant of a zone = −p · this vector.</summary>
        public Dictionary<string, double[]> ZoneAreaVectorsMm2 { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, List<int>> ZoneNodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<int, double>> ZoneForceWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> ZoneAreasMm2 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ZoneFaceCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<int> ExcludeFromStressEvalNodes { get; set; } = new();

        /// <summary>Largest node id of the mesh; reference nodes of distributing couplings are numbered above it.</summary>
        public int MaxNodeId { get; set; }

        /// <summary>Element faces of every <c>Pressure</c> zone (for per-face CFD pressure mapping).</summary>
        public Dictionary<string, List<FemZoneFace>> ZonePressureFaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Element faces of every <c>Moment</c> / <c>RemoteForce</c> zone (coupling surface).</summary>
        public Dictionary<string, List<FemZoneFace>> ZoneCouplingFaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Area centroid (mm) of every <c>Moment</c> / <c>RemoteForce</c> zone (default reference point).</summary>
        public Dictionary<string, double[]> ZoneCentroidsMm { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One element face of a zone in CalculiX notation (element id, <c>S1</c>..<c>S4</c>).</summary>
    public sealed record FemZoneFace(int ElementId, string FaceLabel);

    /// <summary>Result of one load case on a solved mesh.</summary>
    public sealed record FemLoadCaseResult(string Name, FemParseResult Parsed, FemGateReport Gates);

    /// <summary>
    /// Parsed result of one solved FEM case directory. With several load cases <see cref="Parsed"/> is the worst-case
    /// envelope: nodal fields of the governing load case, scalar metrics = worst value over all load cases.
    /// </summary>
    public sealed record FemCaseResult(
        string CaseDirectory,
        FemMeshMeta Meta,
        Dictionary<int, FemNode> Nodes,
        List<FemTetElement> Elements,
        FemParseResult Parsed,
        ResolvedFemMaterial Material,
        string? VtuPath)
    {
        /// <summary>Physics-gate evaluation of this case (equilibrium, energy, solver warnings); worst error over all load cases.</summary>
        public FemGateReport? Gates { get; init; }

        /// <summary>Results per load case in solve order (one entry for a single load case).</summary>
        public IReadOnlyList<FemLoadCaseResult> LoadCases { get; init; } = Array.Empty<FemLoadCaseResult>();

        /// <summary>Name of the load case with the highest <c>MaxVonMisesMPa</c>; null for hand-built results.</summary>
        public string? GoverningLoadCase { get; init; }

        /// <summary>The same solved mesh, restricted to one load case.</summary>
        public FemCaseResult ForLoadCase(int index) => this with
        {
            Parsed = LoadCases[index].Parsed,
            Gates = LoadCases[index].Gates,
            LoadCases = new[] { LoadCases[index] },
            GoverningLoadCase = LoadCases[index].Name
        };

        /// <summary>
        /// Combines load-case results: returns this mesh with <see cref="Parsed"/> / <see cref="Gates"/> set to the
        /// worst-case envelope of <paramref name="loadCases"/> (unchanged case result for a single load case).
        /// </summary>
        public FemCaseResult WithLoadCases(IReadOnlyList<FemLoadCaseResult> loadCases)
        {
            FemLoadCaseResult governing = loadCases.MaxBy(c => c.Parsed.MaxVonMisesMPa)!;
            return this with
            {
                LoadCases = loadCases,
                GoverningLoadCase = governing.Name,
                Parsed = loadCases.Count == 1 ? governing.Parsed : FemParseResult.Envelope(governing.Parsed, loadCases.Select(c => c.Parsed).ToList()),
                Gates = loadCases.Count == 1 ? governing.Gates : FemGateReport.Envelope(loadCases.Select(c => c.Gates).ToList())
            };
        }

        /// <summary>CalculiX equation solver that produced this result (<c>Spooles</c> or <c>IterativeCholesky</c>).</summary>
        public FemEquationSolver EquationSolver { get; init; } = FemEquationSolver.Spooles;

        /// <summary>Worst relative force conservation error of any mapped <c>CfdSurfacePressureField</c> BC (null when none).</summary>
        public double? PressureMapForceError { get; init; }

        /// <summary>Worst relative moment conservation error of any mapped <c>CfdSurfacePressureField</c> BC (null when none).</summary>
        public double? PressureMapMomentError { get; init; }
    }

    /// <summary>
    /// WP2.5 mesh-convergence comparison between the preset mesh (h) and the refined mesh (h / 1.5).
    /// Converged when compliance (strain energy) and max displacement change by less than the tolerance.
    /// </summary>
    public sealed record FemConvergenceReport(double DeltaCompliance, double DeltaDisplacement, double DeltaPeakStress, bool Converged)
    {
        public static FemConvergenceReport Compare(FemCaseResult coarse, FemCaseResult fine, double tolerance)
        {
            static double Rel(double c, double f) => Math.Abs(f) > 1e-300 ? Math.Abs(f - c) / Math.Abs(f) : (Math.Abs(c) > 1e-300 ? 1.0 : 0.0);
            if (coarse.Parsed.FirstNaturalFreqHz.HasValue
                && fine.Parsed.FirstNaturalFreqHz.HasValue
                && coarse.Parsed.ComplianceJ == 0.0
                && fine.Parsed.ComplianceJ == 0.0)
            {
                double dF = Rel(coarse.Parsed.FirstNaturalFreqHz.Value, fine.Parsed.FirstNaturalFreqHz.Value);
                return new FemConvergenceReport(dF, 0.0, 0.0, dF <= tolerance);
            }
            double dC = Rel(coarse.Parsed.ComplianceJ, fine.Parsed.ComplianceJ);
            double dU = Rel(coarse.Parsed.MaxDisplacementMm, fine.Parsed.MaxDisplacementMm);
            double dS = Rel(coarse.Parsed.MaxVonMisesMPa, fine.Parsed.MaxVonMisesMPa);
            return new FemConvergenceReport(dC, dU, dS, dC <= tolerance && dU <= tolerance);
        }
    }

    /// <summary>
    /// Geometry matching helper for all <see cref="BoundaryZoneShape"/> primitives.
    /// </summary>
    public static class FemZoneMatcher
    {
        private const float Eps = 1e-3f;

        public static bool ContainsPoint(
            BoundaryZoneSpec zone,
            Vector3 point,
            IReadOnlyList<StlTriangle>? patchTriangles = null)
        {
            ArgumentNullException.ThrowIfNull(zone);

            return zone.Shape switch
            {
                BoundaryZoneShape.Box => MatchBox(zone, point),
                BoundaryZoneShape.Cylinder => MatchCylinder(zone, point),
                BoundaryZoneShape.Ring => MatchRing(zone, point),
                BoundaryZoneShape.HalfSpace => MatchHalfSpace(zone, point),
                BoundaryZoneShape.Plane => MatchPlane(zone, point),
                BoundaryZoneShape.PatchStl => MatchPatchStl(zone, point, patchTriangles),
                _ => false
            };
        }

        private static bool MatchBox(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 rel = p - zone.Origin;
            float hx = MathF.Max(0f, zone.SizeMm.X * 0.5f) + Eps;
            float hy = MathF.Max(0f, zone.SizeMm.Y * 0.5f) + Eps;
            float hz = MathF.Max(0f, zone.SizeMm.Z * 0.5f) + Eps;

            if (zone.Axis.LengthSquared() > 1e-8f && zone.SecondaryAxis.LengthSquared() > 1e-8f)
            {
                Vector3 e1 = Vector3.Normalize(zone.Axis);
                Vector3 e2Raw = zone.SecondaryAxis - Vector3.Dot(zone.SecondaryAxis, e1) * e1;
                if (e2Raw.LengthSquared() > 1e-8f)
                {
                    Vector3 e2 = Vector3.Normalize(e2Raw);
                    Vector3 e3 = Vector3.Cross(e1, e2);
                    float lx = MathF.Abs(Vector3.Dot(rel, e1));
                    float ly = MathF.Abs(Vector3.Dot(rel, e2));
                    float lz = MathF.Abs(Vector3.Dot(rel, e3));
                    return lx <= hx && ly <= hy && lz <= hz;
                }
            }

            return MathF.Abs(rel.X) <= hx && MathF.Abs(rel.Y) <= hy && MathF.Abs(rel.Z) <= hz;
        }

        private static bool MatchCylinder(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 axis = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float axial = Vector3.Dot(rel, axis);

            if (zone.LengthMm > 0f && (axial < -Eps || axial > zone.LengthMm + Eps))
                return false;

            Vector3 radialVec = rel - axial * axis;
            float r = radialVec.Length();

            if (zone.RadiusMm > 0f && r > zone.RadiusMm + Eps)
                return false;
            if (zone.InnerRadiusMm > 0f && r < zone.InnerRadiusMm - Eps)
                return false;

            return true;
        }

        private static bool MatchRing(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 axis = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float axial = Vector3.Dot(rel, axis);

            if (zone.LengthMm > 0f && MathF.Abs(axial) > zone.LengthMm * 0.5f + Eps)
                return false;

            Vector3 radialVec = rel - axial * axis;
            float r = radialVec.Length();

            if (zone.RadiusMm > 0f && r > zone.RadiusMm + Eps)
                return false;
            if (zone.InnerRadiusMm > 0f && r < zone.InnerRadiusMm - Eps)
                return false;

            return true;
        }

        private static bool MatchHalfSpace(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 normal = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            return Vector3.Dot(p - zone.Origin, normal) >= -Eps;
        }

        private static bool MatchPlane(BoundaryZoneSpec zone, Vector3 p)
        {
            Vector3 normal = zone.Axis.LengthSquared() > 1e-8f
                ? Vector3.Normalize(zone.Axis)
                : Vector3.UnitZ;
            Vector3 rel = p - zone.Origin;
            float dist = Vector3.Dot(rel, normal);
            float tol = zone.LengthMm > 0f ? zone.LengthMm : 0.05f;

            if (MathF.Abs(dist) > tol + 1e-6f)
                return false;

            if (zone.RadiusMm > 0f)
            {
                Vector3 inPlane = rel - dist * normal;
                if (inPlane.Length() > zone.RadiusMm + Eps)
                    return false;
            }

            return true;
        }

        private static bool MatchPatchStl(BoundaryZoneSpec zone, Vector3 p, IReadOnlyList<StlTriangle>? triangles)
        {
            if (triangles == null || triangles.Count == 0)
                return false;

            float tol = zone.LengthMm > 0f ? zone.LengthMm : 0.25f;
            float tolSq = tol * tol;

            for (int i = 0; i < triangles.Count; i++)
            {
                StlTriangle tri = triangles[i];
                if (PointTriangleDistanceSquared(p, tri.A, tri.B, tri.C) <= tolSq)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Uniform 3D spatial grid for fast <see cref="BoundaryZoneShape.PatchStl"/> node matching
        /// (turns O(N_nodes · N_patchTris) brute force into O(N_nodes) for large PicoGK fluid-void patches).
        /// </summary>
        public sealed class PatchStlIndex
        {
            private readonly IReadOnlyList<StlTriangle> _tris;
            private readonly Vector3 _min;
            private readonly Vector3 _cell;
            private readonly int _nx, _ny, _nz;
            private readonly List<int>?[] _cells;
            private readonly float _tol;
            private readonly float _tolSq;

            public PatchStlIndex(IReadOnlyList<StlTriangle> triangles, float tolMm)
            {
                _tris = triangles;
                _tol = tolMm > 0f ? tolMm : 0.25f;
                _tolSq = _tol * _tol;

                Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
                for (int i = 0; i < triangles.Count; i++)
                {
                    StlTriangle t = triangles[i];
                    bmin = Vector3.Min(bmin, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                    bmax = Vector3.Max(bmax, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                }

                Vector3 pad = new(_tol + 1e-3f);
                _min = bmin - pad;
                Vector3 size = Vector3.Max((bmax + pad) - _min, new Vector3(1e-3f));

                double target = Math.Clamp(Math.Cbrt(triangles.Count) * 1.2, 8.0, 64.0);
                float h = MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / (float)target;
                h = MathF.Max(h, _tol * 2f);
                _nx = Math.Max(1, (int)MathF.Ceiling(size.X / h));
                _ny = Math.Max(1, (int)MathF.Ceiling(size.Y / h));
                _nz = Math.Max(1, (int)MathF.Ceiling(size.Z / h));
                _cell = new Vector3(size.X / _nx, size.Y / _ny, size.Z / _nz);
                _cells = new List<int>?[_nx * _ny * _nz];

                Vector3 tolVec = new(_tol);
                for (int i = 0; i < triangles.Count; i++)
                {
                    StlTriangle t = triangles[i];
                    Vector3 lo = Vector3.Min(t.A, Vector3.Min(t.B, t.C)) - tolVec;
                    Vector3 hi = Vector3.Max(t.A, Vector3.Max(t.B, t.C)) + tolVec;
                    (int x0, int y0, int z0) = CellOf(lo);
                    (int x1, int y1, int z1) = CellOf(hi);
                    for (int z = z0; z <= z1; z++)
                        for (int y = y0; y <= y1; y++)
                            for (int x = x0; x <= x1; x++)
                                (_cells[(z * _ny + y) * _nx + x] ??= new List<int>(4)).Add(i);
                }
            }

            private (int, int, int) CellOf(Vector3 p)
            {
                Vector3 r = (p - _min) / _cell;
                return (
                    Math.Clamp((int)MathF.Floor(r.X), 0, _nx - 1),
                    Math.Clamp((int)MathF.Floor(r.Y), 0, _ny - 1),
                    Math.Clamp((int)MathF.Floor(r.Z), 0, _nz - 1));
            }

            public bool ContainsPoint(Vector3 p)
            {
                if (p.X < _min.X || p.Y < _min.Y || p.Z < _min.Z) return false;
                Vector3 r = (p - _min) / _cell;
                int x = (int)MathF.Floor(r.X);
                int y = (int)MathF.Floor(r.Y);
                int z = (int)MathF.Floor(r.Z);
                if (x < 0 || x >= _nx || y < 0 || y >= _ny || z < 0 || z >= _nz)
                    return false;

                List<int>? list = _cells[(z * _ny + y) * _nx + x];
                if (list == null) return false;

                for (int i = 0; i < list.Count; i++)
                {
                    StlTriangle tri = _tris[list[i]];
                    if (PointTriangleDistanceSquared(p, tri.A, tri.B, tri.C) <= _tolSq)
                        return true;
                }
                return false;
            }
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
