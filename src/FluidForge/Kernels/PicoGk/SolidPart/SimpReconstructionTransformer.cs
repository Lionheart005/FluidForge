using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.SolidPart
{
    /// <summary>
    /// Wraps a neutral <see cref="VoxelDensityField"/> as a PicoGK <see cref="IImplicit"/> signed-distance-like field
    /// so PicoGK evaluates the isosurface directly on its own finer voxel grid (WP 7.5-FEM.2c, Plan §C.11).
    /// </summary>
    public sealed class VoxelDensityImplicit : IImplicit
    {
        private readonly VoxelDensityField _field;

        public VoxelDensityImplicit(VoxelDensityField field)
        {
            _field = field ?? throw new ArgumentNullException(nameof(field));
        }

        public float fSignedDistance(in Vector3 vecPt)
            => _field.SampleSignedDistanceLikeWorld(vecPt.X, vecPt.Y, vecPt.Z);
    }

    /// <summary>
    /// Level-2 <see cref="IVariantTransformer"/> that reconstructs a watertight, manufacturable solid STL
    /// directly from a topology optimization density field (<c>field.topopt.field</c>, with legacy STL fallback
    /// <c>geometry.topopt</c>) inside an active PicoGK <c>Library.Go</c> scope: direct <see cref="IImplicit"/>
    /// evaluation on PicoGK's finer voxel grid, optional smoothing (default <c>0</c>), exact union with preserved
    /// <c>NonDesign</c>, guaranteed subtraction of <c>FluidVoid</c> and <c>KeepOut</c>, optional Z-planar trims,
    /// floating-start verification, and binary STL export.
    /// </summary>
    public sealed class SimpReconstructionTransformer : IVariantTransformer
    {
        public const string DefaultName = "PicoGkSimpReconstruct";
        public const string DensityFieldArtifactKey = VoxelDensityField.ArtifactKey;
        public const string TopOptGeometryArtifactKey = "geometry.topopt";
        public const string SolidGeometryArtifactKey = "geometry.solid";
        public const string DefaultNonDesignArtifactKey = "geometry.non_design";
        public const string DefaultFluidVoidArtifactKey = "geometry.fluid_void";
        public const string DefaultKeepOutArtifactKey = "geometry.keep_out";

        private readonly Action<Voxels, CandidateRecord, TransformContext>? _postProcessHook;

        public SimpReconstructionTransformer(
            Action<Voxels, CandidateRecord, TransformContext>? postProcessHook = null)
        {
            _postProcessHook = postProcessHook;
        }

        public string Name => DefaultName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { DensityFieldArtifactKey };

        public IReadOnlyCollection<string> ProducedArtifacts => new[] { SolidGeometryArtifactKey, TopOptGeometryArtifactKey };

        public CandidateRecord Transform(CandidateRecord input, TransformContext context)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(context);

            JsonObject? options = context.Options ?? context.Step?.Options;

            bool hasDensityField = TryResolveExistingArtifact(input, DensityFieldArtifactKey, out string densityFieldPath);
            bool hasLegacyStl = !hasDensityField && TryResolveExistingArtifact(input, TopOptGeometryArtifactKey, out string legacyStlPath);
            if (!hasDensityField && !hasLegacyStl)
            {
                input.Artifacts.TryGetValue(DensityFieldArtifactKey, out string? missingFieldPath);
                throw new FileNotFoundException(
                    $"{OutputConventions.ErrorTag} SimpReconstructionTransformer requires an existing '{DensityFieldArtifactKey}' density field "
                    + $"(or legacy '{TopOptGeometryArtifactKey}' STL fallback) on candidate '{input.CandidateId}'.",
                    missingFieldPath ?? DensityFieldArtifactKey);
            }

            float smoothMm = GetFloatOption(options, "SmoothMm") ?? 0f;
            string nonDesignKey = GetStringOption(options, "NonDesignArtifact") ?? DefaultNonDesignArtifactKey;
            string fluidVoidKey = GetStringOption(options, "FluidVoidArtifact") ?? DefaultFluidVoidArtifactKey;
            string keepOutKey = GetStringOption(options, "KeepOutArtifact") ?? DefaultKeepOutArtifactKey;
            float? explicitPrintBedZ = GetFloatOption(options, "PrintBedZ");
            float? cutMinZMm = GetFloatOption(options, "CutMinZMm");
            float? cutMaxZMm = GetFloatOption(options, "CutMaxZMm");
            bool detectFloatingStarts = GetBoolOption(options, "DetectFloatingStarts") ?? true;
            float floatingStartMinHeightMm = GetFloatOption(options, "FloatingStartMinHeightMm") ?? 1.0f;
            bool repairFloatingStarts = GetBoolOption(options, "RepairFloatingStarts") ?? false;
            int maxFloatingStartPasses = GetIntOption(options, "MaxFloatingStartPasses") ?? 4;
            float maxOverhangDeg = GetFloatOption(options, "MaxOverhangDeg") ?? 45f;

            string candidateDirName = SanitizePathSegment(
                string.IsNullOrWhiteSpace(input.CandidateId) ? "candidate" : input.CandidateId);
            string outDir = Path.Combine(context.StepWorkingDirectory, candidateDirName);
            Directory.CreateDirectory(outDir);
            string outputStlPath = Path.Combine(outDir, "reconstructed_solid.stl");

            float? nonDesignMinZ = null;
            Vector3 buildDirection = Vector3.UnitZ;
            Voxels solid;
            if (hasDensityField)
            {
                VoxelDensityField field = VoxelDensityField.Read(densityFieldPath);
                double padMm = Math.Max(2.0 * field.VoxelSizeMm, 4.0 * Library.fVoxelSizeMM);
                (double[] minD, double[] maxD) = field.ComputeWorldBoundingBox(paddingMm: padMm, tightToNonZero: true);
                var bbox = new BBox3(
                    new Vector3((float)minD[0], (float)minD[1], (float)minD[2]),
                    new Vector3((float)maxD[0], (float)maxD[1], (float)maxD[2]));
                solid = new Voxels(new VoxelDensityImplicit(field), bbox);

                // R * b_world = [0, 0, 1] => b_world = R^T * [0, 0, 1] = row 2 of R
                double[] r = field.BuildRotation;
                var bVec = new Vector3((float)r[6], (float)r[7], (float)r[8]);
                if (bVec.LengthSquared() > 1e-6f)
                    buildDirection = Vector3.Normalize(bVec);
            }
            else
            {
                input.Artifacts.TryGetValue(TopOptGeometryArtifactKey, out string? topOptStlPath);
                solid = LoadVoxelsFromStl(topOptStlPath!);
            }

            try
            {
                // 1. Optional morphological smoothing on the raw SIMP marching-cubes isosurface
                if (smoothMm > 0f)
                {
                    Voxels smoothed = solid.voxSmoothen(smoothMm);
                    solid.Dispose();
                    solid = smoothed;
                }

                // 2. Union with NonDesign solid (exact functional interfaces, mounting bosses, fluid shells)
                if (TryResolveExistingArtifact(input, nonDesignKey, out string nonDesignPath))
                {
                    using Voxels nonDesignVoxels = LoadVoxelsFromStl(nonDesignPath);
                    if (!explicitPrintBedZ.HasValue)
                    {
                        var (ndMin, _) = ComputeBounds(nonDesignVoxels);
                        if (float.IsFinite(ndMin.Z))
                            nonDesignMinZ = ndMin.Z;
                    }
                    solid.BoolAdd(nonDesignVoxels);
                }

                // 3. Hard fluid protection guarantee: subtract FluidVoid after union & smoothing
                if (TryResolveExistingArtifact(input, fluidVoidKey, out string fluidVoidPath))
                {
                    using Voxels fluidVoxels = LoadVoxelsFromStl(fluidVoidPath);
                    solid.BoolSubtract(fluidVoxels);
                }

                // 4. Subtract KeepOut clearance volumes
                if (TryResolveExistingArtifact(input, keepOutKey, out string keepOutPath))
                {
                    using Voxels keepOutVoxels = LoadVoxelsFromStl(keepOutPath);
                    solid.BoolSubtract(keepOutVoxels);
                }

                // 5. Optional planar Z trims (e.g., flat print-bed bottom or top mating face)
                if (cutMinZMm.HasValue || cutMaxZMm.HasValue)
                {
                    var (bMin, bMax) = ComputeBounds(solid);
                    if (float.IsFinite(bMin.X) && float.IsFinite(bMax.X))
                    {
                        float cx = 0.5f * (bMin.X + bMax.X);
                        float cy = 0.5f * (bMin.Y + bMax.Y);
                        float spanXY = MathF.Max(bMax.X - bMin.X, bMax.Y - bMin.Y) + 40f;
                        float cutDepth = MathF.Max(24f, (bMax.Z - bMin.Z) + 20f);

                        if (cutMinZMm.HasValue)
                        {
                            FunctionalFeatureOps.CutHalfSpace(
                                solid,
                                new Vector3(cx, cy, cutMinZMm.Value),
                                -Vector3.UnitZ,
                                spanXY,
                                cutDepth);
                        }

                        if (cutMaxZMm.HasValue)
                        {
                            FunctionalFeatureOps.CutHalfSpace(
                                solid,
                                new Vector3(cx, cy, cutMaxZMm.Value),
                                Vector3.UnitZ,
                                spanXY,
                                cutDepth);
                        }
                    }
                }

                // 6. Optional project-specific post-processing hook
                _postProcessHook?.Invoke(solid, input, context);

                // 7. Floating-start verification (and optional iterative pillar repair for NonDesign overhangs)
                int floatingStartsCount = 0;
                int floatingStartsFixed = 0;
                int floatingStartsBeforeRepair = 0;
                float? bedZForReport = null;
                if (detectFloatingStarts || repairFloatingStarts)
                {
                    float printBedZ;
                    if (explicitPrintBedZ.HasValue)
                    {
                        printBedZ = explicitPrintBedZ.Value;
                    }
                    else if (cutMinZMm.HasValue)
                    {
                        printBedZ = cutMinZMm.Value;
                    }
                    else if (nonDesignMinZ.HasValue)
                    {
                        printBedZ = nonDesignMinZ.Value;
                    }
                    else
                    {
                        var (sMin, _) = ComputeBounds(solid);
                        printBedZ = float.IsFinite(sMin.Z) ? sMin.Z : 0f;
                    }

                    var fsOptions = new FloatingStartOptions(
                        PrintBedZ: printBedZ,
                        MinHeightAboveBedMm: floatingStartMinHeightMm);
                    bedZForReport = printBedZ;

                    // WP6.2: count before any repair, so the reported printability is not "thanks to" the pillars
                    floatingStartsBeforeRepair = FloatingStartDetector.FindFloatingStarts(solid, fsOptions).Count;

                    if (repairFloatingStarts && maxFloatingStartPasses > 0)
                    {
                        SupportGenerationOptions supOpt = SupportGenerationOptions.Default with
                        {
                            FootBaseZ = printBedZ
                        };
                        for (int pass = 0; pass < maxFloatingStartPasses; pass++)
                        {
                            List<Vector3> starts = FloatingStartDetector.FindFloatingStarts(solid, fsOptions);
                            if (starts.Count == 0) break;

                            floatingStartsFixed += starts.Count;
                            var extra = new Lattice();
                            foreach (Vector3 s in starts)
                                SelfSupportingStructureGenerator.AddStraightPillar(extra, s + new Vector3(0f, 0f, 1.5f), supOpt);

                            using (Voxels extraVox = new(extra))
                                solid.BoolAdd(extraVox);

                            // Re-enforce hard FluidVoid & KeepOut protection and planar bed trim after adding pillars
                            if (TryResolveExistingArtifact(input, fluidVoidKey, out string fvPath))
                            {
                                using Voxels fv = LoadVoxelsFromStl(fvPath);
                                solid.BoolSubtract(fv);
                            }
                            if (TryResolveExistingArtifact(input, keepOutKey, out string koPath))
                            {
                                using Voxels ko = LoadVoxelsFromStl(koPath);
                                solid.BoolSubtract(ko);
                            }
                            if (cutMinZMm.HasValue)
                            {
                                var (bMin, bMax) = ComputeBounds(solid);
                                if (float.IsFinite(bMin.X) && float.IsFinite(bMax.X))
                                {
                                    FunctionalFeatureOps.CutHalfSpace(
                                        solid,
                                        new Vector3(0.5f * (bMin.X + bMax.X), 0.5f * (bMin.Y + bMax.Y), cutMinZMm.Value),
                                        -Vector3.UnitZ,
                                        MathF.Max(bMax.X - bMin.X, bMax.Y - bMin.Y) + 40f,
                                        MathF.Max(24f, (bMax.Z - bMin.Z) + 20f));
                                }
                            }
                        }
                    }

                    if (detectFloatingStarts)
                    {
                        floatingStartsCount = FloatingStartDetector.FindFloatingStarts(solid, fsOptions).Count;
                    }
                }

                // 8. Export watertight binary STL and measure volume
                float volumeMm3 = FunctionalFeatureOps.ExportBinaryStl(solid, outputStlPath);
                if (volumeMm3 <= 0f || !File.Exists(outputStlPath))
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ErrorTag} SimpReconstructionTransformer produced an empty solid for candidate '{input.CandidateId}'.");
                }

                // 8b. Close microscopic open seams (~1e-4 mm) left by the planar half-space cuts / sliver filter (ISO4401 bug #18)
                CloseExportedSeams(outputStlPath, input.CandidateId);

                // 9. Preserve all upstream artifacts & metrics and attach reconstructed solid
                CandidateRecord output = input.Clone();
                output.Artifacts[SolidGeometryArtifactKey] = outputStlPath;
                if (!output.Artifacts.ContainsKey(TopOptGeometryArtifactKey))
                    output.Artifacts[TopOptGeometryArtifactKey] = outputStlPath;
                output.Metrics["Reconstructed_VolumeMm3"] = volumeMm3;
                output.Metrics["Reconstructed_UsedDensityField"] = hasDensityField ? 1f : 0f;
                if (detectFloatingStarts || repairFloatingStarts)
                    output.Metrics["Reconstructed_FloatingStartsBeforeRepair"] = floatingStartsBeforeRepair;
                if (detectFloatingStarts)
                    output.Metrics["Reconstructed_FloatingStarts"] = floatingStartsCount;
                if (repairFloatingStarts)
                    output.Metrics["Reconstructed_FloatingStartsFixed"] = floatingStartsFixed;

                // WP6.2: facet-based overhang check of the exported STL, independent of the SIMP voxel stencil
                OverhangAreaReport overhang = OverhangAreaAnalyzer.Analyze(
                    StlWriter.ReadTriangles(outputStlPath), buildDirection, maxOverhangDeg, bedZForReport, bedToleranceMm: 0.1);
                output.Metrics["Reconstructed_OverhangAreaViolationPercent"] = (float)overhang.ViolationPercentOfSurface;
                output.Metrics["Reconstructed_OverhangAreaViolationMm2"] = (float)overhang.ViolatingAreaMm2;

                return output;
            }
            finally
            {
                solid.Dispose();
            }
        }

        /// <summary>Weld tolerances (mm) tried in ascending order to close open seams of the exported STL.</summary>
        internal static readonly double[] SeamWeldToleranceLadderMm = { 1e-6, 1e-5, 1e-4, 5e-4, 1e-3 };

        /// <summary>Outcome of <see cref="TryCloseSeams"/>.</summary>
        internal readonly record struct SeamWeldResult(
            IReadOnlyList<StlTriangle> Triangles,
            double? ToleranceMm,
            int OpenEdgesBefore,
            int NonManifoldEdgesBefore,
            int OpenEdgesAfter,
            int NonManifoldEdgesAfter)
        {
            /// <summary>True when the input already was closed or a ladder tolerance closed it.</summary>
            public bool IsClosed => OpenEdgesAfter == 0 && NonManifoldEdgesAfter == 0;
            /// <summary>True when <see cref="Triangles"/> differs from the input (a ladder tolerance was applied).</summary>
            public bool Changed => ToleranceMm.HasValue;
        }

        /// <summary>
        /// If <paramref name="triangles"/> has open edges, welds vertices with each tolerance of
        /// <see cref="SeamWeldToleranceLadderMm"/> (smallest first) and returns the first result with
        /// <c>openEdges == 0 &amp;&amp; nonManifoldEdges == 0</c>. Returns the input unchanged when it already has no open
        /// edges or when no tolerance closes it (then <see cref="SeamWeldResult.ToleranceMm"/> is null and the "after"
        /// counts equal the "before" counts).
        /// </summary>
        internal static SeamWeldResult TryCloseSeams(IReadOnlyList<StlTriangle> triangles)
        {
            ArgumentNullException.ThrowIfNull(triangles);
            (int open0, int nonManifold0) = MeshMetrics.CountBoundaryAndNonManifoldEdges(triangles);
            if (open0 == 0)
                return new SeamWeldResult(triangles, null, open0, nonManifold0, open0, nonManifold0);

            foreach (double tol in SeamWeldToleranceLadderMm)
            {
                List<StlTriangle> welded = WeldVertices(triangles, tol);
                (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(welded);
                if (open == 0 && nonManifold == 0 && welded.Count >= 4)
                    return new SeamWeldResult(welded, tol, open0, nonManifold0, 0, 0);
            }

            return new SeamWeldResult(triangles, null, open0, nonManifold0, open0, nonManifold0);
        }

        /// <summary>
        /// Snaps every vertex to the first-seen representative within <paramref name="toleranceMm"/> (Euclidean, searched in
        /// the 27 neighbouring grid cells, so welding does not depend on grid alignment) and drops triangles that collapse.
        /// Deterministic for a given input order.
        /// </summary>
        internal static List<StlTriangle> WeldVertices(IReadOnlyList<StlTriangle> triangles, double toleranceMm)
        {
            double inv = 1.0 / Math.Max(1e-12, toleranceMm);
            double tolSq = toleranceMm * toleranceMm;
            var cells = new Dictionary<(long, long, long), List<Vector3>>(triangles.Count);

            Vector3 Snap(Vector3 p)
            {
                long cx = (long)Math.Floor(p.X * inv), cy = (long)Math.Floor(p.Y * inv), cz = (long)Math.Floor(p.Z * inv);
                for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                for (long dz = -1; dz <= 1; dz++)
                {
                    if (!cells.TryGetValue((cx + dx, cy + dy, cz + dz), out List<Vector3>? reps)) continue;
                    foreach (Vector3 r in reps)
                    {
                        double ddx = r.X - (double)p.X, ddy = r.Y - (double)p.Y, ddz = r.Z - (double)p.Z;
                        if (ddx * ddx + ddy * ddy + ddz * ddz <= tolSq)
                            return r;
                    }
                }

                if (!cells.TryGetValue((cx, cy, cz), out List<Vector3>? own))
                {
                    own = new List<Vector3>(1);
                    cells.Add((cx, cy, cz), own);
                }
                own.Add(p);
                return p;
            }

            var result = new List<StlTriangle>(triangles.Count);
            foreach (StlTriangle t in triangles)
            {
                Vector3 a = Snap(t.A), b = Snap(t.B), c = Snap(t.C);
                if (a == b || b == c || c == a) continue;
                result.Add(new StlTriangle(a, b, c));
            }
            return result;
        }

        private static void CloseExportedSeams(string stlPath, string? candidateId)
        {
            IReadOnlyList<StlTriangle> exported = StlWriter.ReadTriangles(stlPath);
            SeamWeldResult seams = TryCloseSeams(exported);
            if (seams.Changed)
            {
                StlWriter.WriteBinary(stlPath, seams.Triangles);
                SimulationLog.Detail(
                    FormattableString.Invariant($"[SIMP] Reconstructed solid '{candidateId}': closed {seams.OpenEdgesBefore} open seam edge(s) ")
                    + FormattableString.Invariant($"by welding with {seams.ToleranceMm!.Value:G3} mm."));
            }
            else if (!seams.IsClosed)
            {
                SimulationLog.Warning(
                    FormattableString.Invariant($"[SIMP] Reconstructed solid '{candidateId}' still has {seams.OpenEdgesAfter} open and ")
                    + FormattableString.Invariant($"{seams.NonManifoldEdgesAfter} non-manifold edge(s) after the weld ladder ")
                    + FormattableString.Invariant($"(up to {SeamWeldToleranceLadderMm[^1]:G3} mm); downstream meshing may fail."));
            }
        }

        private static Voxels LoadVoxelsFromStl(string stlPath)
        {
            using Mesh mesh = Mesh.mshFromStlFile(stlPath);
            return new Voxels(mesh);
        }

        private static (Vector3 Min, Vector3 Max) ComputeBounds(Voxels voxels)
        {
            using Mesh mesh = new(voxels);
            Vector3 min = new(float.PositiveInfinity);
            Vector3 max = new(float.NegativeInfinity);
            foreach (StlTriangle t in PicoGkMeshMetrics.ToTriangles(mesh))
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            return (min, max);
        }

        private static bool TryResolveExistingArtifact(CandidateRecord candidate, string key, out string path)
        {
            path = string.Empty;
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (!candidate.Artifacts.TryGetValue(key.Trim(), out string? found) || string.IsNullOrWhiteSpace(found))
                return false;
            if (!File.Exists(found))
                return false;
            path = found;
            return true;
        }

        private static bool TryGetPropertyIgnoreCase(JsonObject? obj, string key, out JsonNode? value)
        {
            value = null;
            if (obj == null) return false;
            foreach (var kvp in obj)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
            return false;
        }

        private static string? GetStringOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv && jv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
            return null;
        }

        private static float? GetFloatOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out float f) && float.IsFinite(f)) return f;
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return (float)d;
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out string? s) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed))
                    return parsed;
            }
            return null;
        }

        private static int? GetIntOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out int i)) return i;
                if (jv.TryGetValue(out double d) && double.IsFinite(d)) return (int)Math.Round(d);
                if (jv.TryGetValue(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    return parsed;
            }
            return null;
        }

        private static bool? GetBoolOption(JsonObject? options, string key)
        {
            if (!TryGetPropertyIgnoreCase(options, key, out JsonNode? node) || node == null)
                return null;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue(out bool b)) return b;
                if (jv.TryGetValue(out string? s) && bool.TryParse(s, out bool parsed)) return parsed;
            }
            return null;
        }

        private static string SanitizePathSegment(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? "candidate" : result;
        }
    }
}
