using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.Vascular;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.InternalFlow
{
    /// <summary>
    /// Configuration options for <see cref="VascularVoxelBuilder"/>.
    /// </summary>
    public sealed record VascularVoxelBuildOptions(
        float PortOverhangMm = 5.0f,
        int PolarSteps = 48,
        float MaxRingSpacingMm = 0.65f,
        bool EnableSmoothJunctionBlends = true,
        float FinalSmoothMm = 0.25f,
        bool IncludeWallOffset = false,
        bool EnableTaperedJunctionCaps = true)
    {
        public static VascularVoxelBuildOptions FluidDefault { get; } = new(IncludeWallOffset: false);
        public static VascularVoxelBuildOptions ShellDefault { get; } = new(IncludeWallOffset: true, FinalSmoothMm: 0.0f);
    }

    /// <summary>
    /// General PicoGK voxel builder for arbitrary 3D <see cref="VascularTopologyGraph"/> networks.
    /// Uses an analytical Wang et al. (2008) double-reflection rotation-minimizing frame (RMF) closed
    /// mesh sweeper with optional circular port overhangs and localized morphological smooth-blend
    /// fillets at multi-way junctions.
    /// </summary>
    public static class VascularVoxelBuilder
    {
        /// <summary>
        /// Builds the internal fluid voxel volume (<see cref="VascularVoxelBuildOptions.IncludeWallOffset"/> forced to <c>false</c>).
        /// </summary>
        public static Voxels BuildFluidVoxels(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            VascularVoxelBuildOptions? options = null)
        {
            VascularVoxelBuildOptions effective = (options ?? VascularVoxelBuildOptions.FluidDefault) with
            {
                IncludeWallOffset = false
            };
            return BuildVoxels(graph, problem, effective);
        }

        /// <summary>
        /// Builds the outer structural shell voxel volume (<see cref="VascularVoxelBuildOptions.IncludeWallOffset"/> forced to <c>true</c>).
        /// </summary>
        public static Voxels BuildShellVoxels(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            VascularVoxelBuildOptions? options = null)
        {
            VascularVoxelBuildOptions effective = (options ?? VascularVoxelBuildOptions.ShellDefault) with
            {
                IncludeWallOffset = true
            };
            return BuildVoxels(graph, problem, effective);
        }

        /// <summary>
        /// Builds a PicoGK <see cref="Voxels"/> volume from a <see cref="VascularTopologyGraph"/> and
        /// <see cref="VascularProblemSpec"/> using the supplied <paramref name="options"/>.
        /// </summary>
        public static Voxels BuildVoxels(
            VascularTopologyGraph graph,
            VascularProblemSpec problem,
            VascularVoxelBuildOptions options)
        {
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(problem);
            ArgumentNullException.ThrowIfNull(options);

            if (options.PortOverhangMm < 0f || !float.IsFinite(options.PortOverhangMm))
                throw new ArgumentOutOfRangeException(nameof(options), "PortOverhangMm must be finite and non-negative.");
            if (options.PolarSteps < 6)
                throw new ArgumentOutOfRangeException(nameof(options), "PolarSteps must be at least 6.");
            if (options.MaxRingSpacingMm <= 0f || !float.IsFinite(options.MaxRingSpacingMm))
                throw new ArgumentOutOfRangeException(nameof(options), "MaxRingSpacingMm must be finite and positive.");
            if (options.FinalSmoothMm < 0f || !float.IsFinite(options.FinalSmoothMm))
                throw new ArgumentOutOfRangeException(nameof(options), "FinalSmoothMm must be finite and non-negative.");

            var nodesById = new Dictionary<int, VascularGraphNode>(graph.Nodes.Count);
            foreach (VascularGraphNode node in graph.Nodes)
                nodesById[node.Id] = node;

            var incidentEdgesByNode = new Dictionary<int, List<VascularGraphEdge>>(graph.Nodes.Count);
            foreach (VascularGraphNode node in graph.Nodes)
                incidentEdgesByNode[node.Id] = new List<VascularGraphEdge>();

            foreach (VascularGraphEdge edge in graph.Edges)
            {
                if (edge.Points.Count < 2)
                    continue;
                if (incidentEdgesByNode.TryGetValue(edge.StartNodeId, out List<VascularGraphEdge>? startList))
                    startList.Add(edge);
                if (edge.EndNodeId != edge.StartNodeId &&
                    incidentEdgesByNode.TryGetValue(edge.EndNodeId, out List<VascularGraphEdge>? endList))
                    endList.Add(edge);
            }

            Voxels voxTotal = new();
            try
            {
                // 1. Sweep every edge exactly once via analytical double-reflection RMF mesh sweeper
                foreach (VascularGraphEdge edge in graph.Edges)
                {
                    if (edge.Points.Count < 2)
                        continue;

                    BuildEdgeSweepData(
                        edge,
                        nodesById,
                        incidentEdgesByNode,
                        problem,
                        options.PortOverhangMm,
                        options.MaxRingSpacingMm,
                        options.IncludeWallOffset,
                        options.EnableTaperedJunctionCaps,
                        out List<Vector3> pts,
                        out List<float> radii,
                        out List<float> fades,
                        out List<float> wallOffsets);

                    if (pts.Count < 2)
                        continue;

                    using Voxels edgeVox = ConstructSweptEdgeVoxels(
                        pts,
                        radii,
                        fades,
                        wallOffsets,
                        options.PolarSteps,
                        options.MaxRingSpacingMm,
                        problem);
                    voxTotal.BoolAdd(edgeVox);
                }

                // 2. Inscribed anti-pinhole seam cores at Junction nodes (prevents pinholes at Murray radius steps)
                Lattice? seamCoreLattice = null;
                foreach (VascularGraphNode node in graph.Nodes)
                {
                    if (node.Kind != VascularNodeKind.Junction)
                        continue;

                    List<VascularGraphEdge> incident = incidentEdgesByNode[node.Id];
                    if (incident.Count == 0)
                        continue;

                    float rCore = ComputeInscribedSeamCoreRadius(node, incident, problem, options.IncludeWallOffset);
                    if (rCore <= 0f)
                        continue;

                    seamCoreLattice ??= new Lattice();
                    seamCoreLattice.AddSphere(node.Position, rCore);
                }

                if (seamCoreLattice != null)
                {
                    using Voxels seamCoreVox = new(seamCoreLattice);
                    voxTotal.BoolAdd(seamCoreVox);
                }

                // 3. Localized morphological smooth-blend fillets at multi-way Junction nodes (both Fluid and Shell)
                if (options.EnableSmoothJunctionBlends)
                {
                    foreach (VascularGraphNode node in graph.Nodes)
                    {
                        if (node.Kind != VascularNodeKind.Junction)
                            continue;

                        List<VascularGraphEdge> incident = incidentEdgesByNode[node.Id];
                        if (incident.Count < 2)
                            continue;

                        ApplySmoothJunctionBlend(
                            voxTotal,
                            node,
                            incident,
                            graph.Edges,
                            nodesById,
                            incidentEdgesByNode,
                            problem,
                            options);
                    }
                }

                // 4. Gentle final smoothing on fluid volume only (capped to preserve 45-degree teardrop roof)
                if (!options.IncludeWallOffset && options.FinalSmoothMm > 0f)
                {
                    float smooth = MathF.Min(options.FinalSmoothMm, 0.8f * Library.fVoxelSizeMM);
                    if (smooth > 0f)
                        voxTotal.Smoothen(smooth);
                }

                return voxTotal;
            }
            catch
            {
                voxTotal.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Adds the localized smooth-blend fillet at junction <paramref name="node"/>. For the shell the local blend is
        /// additionally united with the local FLUID blend dilated by the minimum incident wall thickness, so the shell always
        /// contains fluid + wall at junctions: the two closings use different fillet radii and the same capped mask radius
        /// (0.45 x distance to non-incident edges), and near such a cap the fluid fillet could reach the mask surface where the
        /// shell has no fillet (one-voxel wall breach, legacy fuzz seed 18 after the plan 9.10 pre-balancing change).
        /// </summary>
        private static void ApplySmoothJunctionBlend(
            Voxels voxTotal,
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            IReadOnlyList<VascularGraphEdge> allEdges,
            IReadOnlyDictionary<int, VascularGraphNode> nodesById,
            IReadOnlyDictionary<int, List<VascularGraphEdge>> incidentEdgesByNode,
            VascularProblemSpec problem,
            VascularVoxelBuildOptions options)
        {
            using Voxels? local = BuildLocalJunctionBlend(node, incidentEdges, allEdges, nodesById, incidentEdgesByNode, problem, options);
            if (options.IncludeWallOffset)
            {
                float rFluidMin = float.PositiveInfinity;
                foreach (VascularGraphEdge edge in incidentEdges)
                {
                    float r = GetEndpointRadius(edge, edge.StartNodeId == node.Id);
                    if (r > 0f && float.IsFinite(r)) rFluidMin = MathF.Min(rFluidMin, r);
                }
                using Voxels? fluidLocal = float.IsFinite(rFluidMin)
                    ? BuildLocalJunctionBlend(node, incidentEdges, allEdges, nodesById, incidentEdgesByNode, problem, options with { IncludeWallOffset = false })
                    : null;
                if (fluidLocal != null)
                {
                    float wallMin = problem.EvaluateWallThickness(rFluidMin);
                    if (wallMin > 0f) fluidLocal.Offset(wallMin);
                    voxTotal.BoolAdd(fluidLocal);
                }
            }
            if (local != null)
                voxTotal.BoolAdd(local);
        }

        private static Voxels? BuildLocalJunctionBlend(
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            IReadOnlyList<VascularGraphEdge> allEdges,
            IReadOnlyDictionary<int, VascularGraphNode> nodesById,
            IReadOnlyDictionary<int, List<VascularGraphEdge>> incidentEdgesByNode,
            VascularProblemSpec problem,
            VascularVoxelBuildOptions options)
        {
            float rMin = float.PositiveInfinity;
            float rMax = 0f;
            float rFluidMin = float.PositiveInfinity, rFluidMax = 0f;
            var outgoingDirs = new List<Vector3>(incidentEdges.Count);

            foreach (VascularGraphEdge edge in incidentEdges)
            {
                bool atStart = edge.StartNodeId == node.Id;
                float rFluid = GetEndpointRadius(edge, atStart);
                if (rFluid <= 0f || !float.IsFinite(rFluid))
                    continue;

                float rEff = rFluid + (options.IncludeWallOffset ? problem.EvaluateWallThickness(rFluid) : 0f);
                rFluidMin = MathF.Min(rFluidMin, rFluid);
                rFluidMax = MathF.Max(rFluidMax, rFluid);
                rMin = MathF.Min(rMin, rEff);
                rMax = MathF.Max(rMax, rEff);

                Vector3 outDir = ComputeOutgoingDirectionFromNode(edge, atStart, node.Position);
                if (outDir.LengthSquared() > 1e-8f)
                    outgoingDirs.Add(outDir);
            }

            if (!float.IsFinite(rMin) || rMin <= 0f || rMax <= 0f || outgoingDirs.Count < 2)
                return null;

            float minAngleDeg = 180f;
            for (int i = 0; i < outgoingDirs.Count; i++)
            {
                for (int j = i + 1; j < outgoingDirs.Count; j++)
                {
                    float dot = Math.Clamp(Vector3.Dot(outgoingDirs[i], outgoingDirs[j]), -1f, 1f);
                    float angleDeg = MathF.Acos(dot) * (180f / MathF.PI);
                    if (angleDeg < minAngleDeg)
                        minAngleDeg = angleDeg;
                }
            }

            // Fillet radius: r_fillet_shell >= r_fillet_fluid because rMin includes wall thickness when IncludeWallOffset == true
            float rFilletFluidBase = Math.Clamp(0.35f * rFluidMin, 0.8f, 2.2f);
            float rFilletBase = MathF.Max(rFilletFluidBase, Math.Clamp(0.35f * rMin, 0.8f, 2.2f));
            float angleScale = minAngleDeg < 35f
                ? Math.Clamp((minAngleDeg - 10f) / 25f, 0.35f, 1.0f)
                : 1.0f;
            float rFillet = rFilletBase * angleScale;

            if (rFillet <= 0.1f)
                return null;

            float rMask = MathF.Max(2.0f * rMax + 0.5f * rFillet, VascularQualityEvaluator.JunctionBlendRadiusMm(rFluidMax, rFluidMin, (problem.Limits ?? VascularHardLimits.Default).MinUnbundledGapMm));

            float minDistNonIncident = ComputeMinDistanceToNonIncidentEdges(node.Id, node.Position, allEdges);
            if (float.IsFinite(minDistNonIncident))
                rMask = MathF.Min(rMask, 0.45f * minDistNonIncident);

            if (rMask <= rMin * 0.5f)
                return null;

            float stubLen = rMask + rFillet + 1.5f;

            Voxels voxLocal = new();

            // Sweep only the local stubs up to stubLen from node v
            foreach (VascularGraphEdge edge in incidentEdges)
            {
                bool atStart = edge.StartNodeId == node.Id;
                BuildLocalStubSweepData(
                    edge,
                    atStart,
                    stubLen,
                    nodesById,
                    incidentEdgesByNode,
                    problem,
                    options.PortOverhangMm,
                    options.MaxRingSpacingMm,
                    options.IncludeWallOffset,
                    options.EnableTaperedJunctionCaps,
                    out List<Vector3> stubPts,
                    out List<float> stubRadii,
                    out List<float> stubFades,
                    out List<float> stubWallOffsets);

                if (stubPts.Count < 2)
                    continue;

                using Voxels stubVox = ConstructSweptEdgeVoxels(
                    stubPts,
                    stubRadii,
                    stubFades,
                    stubWallOffsets,
                    options.PolarSteps,
                    options.MaxRingSpacingMm,
                    problem);
                voxLocal.BoolAdd(stubVox);
            }

            // Add inscribed seam core at junction v inside local volume
            float rCore = ComputeInscribedSeamCoreRadius(node, incidentEdges, problem, options.IncludeWallOffset);
            if (rCore > 0f)
            {
                var coreLattice = new Lattice();
                coreLattice.AddSphere(node.Position, rCore);
                using Voxels coreVox = new(coreLattice);
                voxLocal.BoolAdd(coreVox);
            }

            // Morphological closing: dilate(+rFillet) then erode(-rFillet)
            voxLocal.Offset(rFillet);
            voxLocal.Offset(-rFillet);

            // Intersect with local spherical mask centered at v with radius R_mask
            var maskLattice = new Lattice();
            maskLattice.AddSphere(node.Position, rMask);
            using Voxels voxMask = new(maskLattice);
            voxLocal.BoolIntersect(voxMask);

            return voxLocal;
        }

        private static float ComputeInscribedSeamCoreRadius(
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            VascularProblemSpec problem,
            bool includeWallOffset)
        {
            float rNodeFluid = float.PositiveInfinity;
            foreach (VascularGraphEdge edge in incidentEdges)
            {
                if (edge.StartNodeId == node.Id)
                    rNodeFluid = MathF.Min(rNodeFluid, GetEndpointRadius(edge, atStart: true));
                if (edge.EndNodeId == node.Id)
                    rNodeFluid = MathF.Min(rNodeFluid, GetEndpointRadius(edge, atStart: false));
            }

            if (!float.IsFinite(rNodeFluid) || rNodeFluid <= 0f)
                return 0f;

            float sqrtAspect = MathF.Sqrt(MathF.Max(0.25f, problem.CrossSection.Aspect));
            float inscribedScale = 0.85f * MathF.Min(sqrtAspect, 1.0f / sqrtAspect);
            float rCoreFluid = rNodeFluid * inscribedScale;

            return includeWallOffset
                ? rCoreFluid + 0.85f * problem.EvaluateWallThickness(rNodeFluid)
                : rCoreFluid;
        }

        private static float ComputeMinDistanceToNonIncidentEdges(
            int nodeId,
            Vector3 nodePos,
            IReadOnlyList<VascularGraphEdge> allEdges)
        {
            float minDistSq = float.PositiveInfinity;
            foreach (VascularGraphEdge edge in allEdges)
            {
                if (edge.StartNodeId == nodeId || edge.EndNodeId == nodeId || edge.Points.Count == 0)
                    continue;

                if (edge.Points.Count == 1)
                {
                    float dSq = Vector3.DistanceSquared(nodePos, edge.Points[0]);
                    if (dSq < minDistSq) minDistSq = dSq;
                    continue;
                }

                for (int i = 0; i < edge.Points.Count - 1; i++)
                {
                    float dSq = PointToSegmentDistanceSquared(nodePos, edge.Points[i], edge.Points[i + 1]);
                    if (dSq < minDistSq) minDistSq = dSq;
                }
            }

            return float.IsFinite(minDistSq) ? MathF.Sqrt(minDistSq) : float.PositiveInfinity;
        }

        private static float PointToSegmentDistanceSquared(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.LengthSquared();
            if (lenSq < 1e-10f)
                return Vector3.DistanceSquared(p, a);

            float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
            Vector3 proj = a + t * ab;
            return Vector3.DistanceSquared(p, proj);
        }

        private static Vector3 ComputeOutgoingDirectionFromNode(VascularGraphEdge edge, bool atStart, Vector3 nodePos)
        {
            int n = edge.Points.Count;
            if (n < 2)
                return Vector3.Zero;

            if (atStart)
            {
                for (int i = 1; i < n; i++)
                {
                    Vector3 d = edge.Points[i] - nodePos;
                    if (d.LengthSquared() > 1e-6f)
                        return Vector3.Normalize(d);
                }
            }
            else
            {
                for (int i = n - 2; i >= 0; i--)
                {
                    Vector3 d = edge.Points[i] - nodePos;
                    if (d.LengthSquared() > 1e-6f)
                        return Vector3.Normalize(d);
                }
            }

            return Vector3.Zero;
        }

        private static float GetEndpointRadius(VascularGraphEdge edge, bool atStart)
        {
            if (edge.RadiiMm.Count > 0)
                return atStart ? edge.RadiiMm[0] : edge.RadiiMm[^1];
            return atStart ? edge.StartRadiusMm : edge.EndRadiusMm;
        }

        private static float GetSampleRadius(VascularGraphEdge edge, int index)
        {
            if (edge.RadiiMm.Count == edge.Points.Count)
                return edge.RadiiMm[index];
            if (edge.Points.Count <= 1)
                return edge.StartRadiusMm;
            float t = index / (float)(edge.Points.Count - 1);
            return edge.StartRadiusMm + t * (edge.EndRadiusMm - edge.StartRadiusMm);
        }

        private static float GetSampleFade(VascularGraphEdge edge, int index)
        {
            if (edge.EndCircularFades.Count == edge.Points.Count)
                return edge.EndCircularFades[index];
            return 1.0f;
        }

        private static bool TryGetPortOutwardDirection(
            VascularGraphNode node,
            VascularProblemSpec problem,
            out Vector3 outwardDir)
        {
            if (node.Kind == VascularNodeKind.Inlet)
            {
                if (node.PortIndex >= 0 && node.PortIndex < problem.Inlets.Count)
                {
                    Vector3 inward = problem.Inlets[node.PortIndex].InwardTangent;
                    if (inward.LengthSquared() > 1e-8f)
                    {
                        outwardDir = -Vector3.Normalize(inward);
                        return true;
                    }
                }
                if (node.Tangent.LengthSquared() > 1e-8f)
                {
                    outwardDir = -Vector3.Normalize(node.Tangent);
                    return true;
                }
            }
            else if (node.Kind == VascularNodeKind.Outlet)
            {
                if (node.PortIndex >= 0 && node.PortIndex < problem.Outlets.Count)
                {
                    Vector3 inward = problem.Outlets[node.PortIndex].InwardTangent;
                    if (inward.LengthSquared() > 1e-8f)
                    {
                        outwardDir = -Vector3.Normalize(inward);
                        return true;
                    }
                }
                if (node.Tangent.LengthSquared() > 1e-8f)
                {
                    outwardDir = Vector3.Normalize(node.Tangent);
                    return true;
                }
            }

            outwardDir = Vector3.Zero;
            return false;
        }

        private static void BuildEdgeSweepData(
            VascularGraphEdge edge,
            IReadOnlyDictionary<int, VascularGraphNode> nodesById,
            IReadOnlyDictionary<int, List<VascularGraphEdge>> incidentEdgesByNode,
            VascularProblemSpec problem,
            float portOverhangMm,
            float maxRingSpacingMm,
            bool includeWallOffset,
            bool enableTaperedJunctionCaps,
            out List<Vector3> points,
            out List<float> radii,
            out List<float> fades,
            out List<float> wallOffsets)
        {
            int n = edge.Points.Count;
            int overhangSteps = portOverhangMm > 0f
                ? Math.Max(2, (int)MathF.Ceiling(portOverhangMm / MathF.Max(0.2f, maxRingSpacingMm)))
                : 0;

            int capCapacity = enableTaperedJunctionCaps ? 20 : 0;
            int capacity = n + 2 * overhangSteps + capCapacity;
            points = new List<Vector3>(capacity);
            radii = new List<float>(capacity);
            fades = new List<float>(capacity);
            wallOffsets = new List<float>(capacity);

            if (n < 2)
                return;

            // Prepend circular overhang if StartNode is an Inlet/Outlet port,
            // OR prepend tapered hemispherical cap if StartNode is a Junction.
            if (nodesById.TryGetValue(edge.StartNodeId, out VascularGraphNode? startNode))
            {
                if (overhangSteps > 0 && TryGetPortOutwardDirection(startNode, problem, out Vector3 startOutward))
                {
                    Vector3 p0 = edge.Points[0];
                    float r0 = GetSampleRadius(edge, 0);
                    float w0 = includeWallOffset ? problem.EvaluateWallThickness(r0) : 0f;
                    for (int k = overhangSteps; k >= 1; k--)
                    {
                        float dist = portOverhangMm * (k / (float)overhangSteps);
                        points.Add(p0 + dist * startOutward);
                        radii.Add(r0);
                        fades.Add(0f);
                        wallOffsets.Add(w0);
                    }
                }
                else if (enableTaperedJunctionCaps &&
                         startNode.Kind == VascularNodeKind.Junction &&
                         incidentEdgesByNode.TryGetValue(startNode.Id, out List<VascularGraphEdge>? startIncident))
                {
                    PrependJunctionHemisphereCap(
                        edge,
                        atStart: true,
                        startNode,
                        startIncident,
                        problem,
                        includeWallOffset,
                        points,
                        radii,
                        fades,
                        wallOffsets);
                }
            }

            for (int i = 0; i < n; i++)
            {
                float r = GetSampleRadius(edge, i);
                points.Add(edge.Points[i]);
                radii.Add(r);
                fades.Add(GetSampleFade(edge, i));
                wallOffsets.Add(includeWallOffset ? problem.EvaluateWallThickness(r) : 0f);
            }

            // Append circular overhang if EndNode is an Inlet/Outlet port,
            // OR append tapered hemispherical cap if EndNode is a Junction.
            if (nodesById.TryGetValue(edge.EndNodeId, out VascularGraphNode? endNode))
            {
                if (overhangSteps > 0 && TryGetPortOutwardDirection(endNode, problem, out Vector3 endOutward))
                {
                    Vector3 pEnd = edge.Points[n - 1];
                    float rEnd = GetSampleRadius(edge, n - 1);
                    float wEnd = includeWallOffset ? problem.EvaluateWallThickness(rEnd) : 0f;
                    for (int k = 1; k <= overhangSteps; k++)
                    {
                        float dist = portOverhangMm * (k / (float)overhangSteps);
                        points.Add(pEnd + dist * endOutward);
                        radii.Add(rEnd);
                        fades.Add(0f);
                        wallOffsets.Add(wEnd);
                    }
                }
                else if (enableTaperedJunctionCaps &&
                         endNode.Kind == VascularNodeKind.Junction &&
                         incidentEdgesByNode.TryGetValue(endNode.Id, out List<VascularGraphEdge>? endIncident))
                {
                    AppendJunctionHemisphereCap(
                        edge,
                        atStart: false,
                        endNode,
                        endIncident,
                        problem,
                        includeWallOffset,
                        points,
                        radii,
                        fades,
                        wallOffsets);
                }
            }
        }

        private static void PrependJunctionHemisphereCap(
            VascularGraphEdge edge,
            bool atStart,
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            VascularProblemSpec problem,
            bool includeWallOffset,
            List<Vector3> points,
            List<float> radii,
            List<float> fades,
            List<float> wallOffsets)
        {
            AddJunctionHemisphereCapRings(
                edge,
                atStart,
                prependOrder: true,
                node,
                incidentEdges,
                problem,
                includeWallOffset,
                points,
                radii,
                fades,
                wallOffsets);
        }

        private static void AppendJunctionHemisphereCap(
            VascularGraphEdge edge,
            bool atStart,
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            VascularProblemSpec problem,
            bool includeWallOffset,
            List<Vector3> points,
            List<float> radii,
            List<float> fades,
            List<float> wallOffsets)
        {
            AddJunctionHemisphereCapRings(
                edge,
                atStart,
                prependOrder: false,
                node,
                incidentEdges,
                problem,
                includeWallOffset,
                points,
                radii,
                fades,
                wallOffsets);
        }

        private static void AddJunctionHemisphereCapRings(
            VascularGraphEdge edge,
            bool atStart,
            bool prependOrder,
            VascularGraphNode node,
            IReadOnlyList<VascularGraphEdge> incidentEdges,
            VascularProblemSpec problem,
            bool includeWallOffset,
            List<Vector3> points,
            List<float> radii,
            List<float> fades,
            List<float> wallOffsets)
        {
            if (node.Kind != VascularNodeKind.Junction || incidentEdges.Count == 0)
                return;

            if (!TryComputeCapDirection(edge, atStart, out Vector3 capDir))
                return;

            float edgeLenMm = ComputePolylineArcLength(edge.Points);
            float rCoreFluid = ComputeInscribedSeamCoreRadius(node, incidentEdges, problem, includeWallOffset: false);
            int endIdx = atStart ? 0 : edge.Points.Count - 1;
            Vector3 pEnd = edge.Points[endIdx];
            float rEnd = GetSampleRadius(edge, endIdx);
            float endFade = GetSampleFade(edge, endIdx);

            float lf = MathF.Min(0.65f * rEnd, MathF.Min(0.85f * rCoreFluid, 0.35f * edgeLenMm));
            if (lf <= 1e-3f || rEnd <= 1e-3f)
                return;

            // Use 8 angular steps (11.25 deg) so the exact normal-offset shell curve has negligible chord sag
            // when linearly subdivided downstream.
            const int capSteps = 8;
            float wall = includeWallOffset ? problem.EvaluateWallThickness(rEnd) : 0f;

            int kStart = prependOrder ? capSteps : 1;
            int kEnd = prependOrder ? 1 : capSteps;
            int kStep = prependOrder ? -1 : 1;

            for (int k = kStart; prependOrder ? k >= kEnd : k <= kEnd; k += kStep)
            {
                float theta = (MathF.PI * 0.5f) * (k / (float)capSteps);
                float sinTheta = MathF.Sin(theta);
                float cosTheta = MathF.Cos(theta);
                float fade = endFade * (1f - sinTheta);

                if (!includeWallOffset)
                {
                    float s = lf * sinTheta;
                    float rFluid = MathF.Max(0.05f * rEnd, rEnd * cosTheta);
                    points.Add(pEnd + s * capDir);
                    radii.Add(rFluid);
                    fades.Add(fade);
                    wallOffsets.Add(0f);
                }
                else
                {
                    // Exact parallel normal offset of the fluid quarter-ellipse (s_f = L_f sin(theta), r_f = r_end cos(theta))
                    float ns = rEnd * sinTheta;
                    float nr = lf * cosTheta;
                    float nLen = MathF.Sqrt(ns * ns + nr * nr);
                    float nHatS = nLen > 1e-8f ? ns / nLen : sinTheta;
                    float nHatR = nLen > 1e-8f ? nr / nLen : cosTheta;

                    float s = lf * sinTheta + wall * nHatS;
                    float rFluid = MathF.Max(0.02f * rEnd, rEnd * cosTheta);
                    float rShell = MathF.Max(0.05f * (rEnd + wall), rEnd * cosTheta + wall * nHatR);
                    float wallOff = MathF.Max(0f, rShell - rFluid);

                    points.Add(pEnd + s * capDir);
                    radii.Add(rFluid);
                    fades.Add(fade);
                    wallOffsets.Add(wallOff);
                }
            }
        }

        private static bool TryComputeCapDirection(VascularGraphEdge edge, bool atStart, out Vector3 capDir)
        {
            int n = edge.Points.Count;
            if (n < 2)
            {
                capDir = Vector3.Zero;
                return false;
            }

            if (atStart)
            {
                Vector3 p0 = edge.Points[0];
                for (int i = 1; i < n; i++)
                {
                    Vector3 diff = p0 - edge.Points[i];
                    if (diff.LengthSquared() > 1e-10f)
                    {
                        capDir = Vector3.Normalize(diff);
                        return true;
                    }
                }
            }
            else
            {
                Vector3 pEnd = edge.Points[n - 1];
                for (int i = n - 2; i >= 0; i--)
                {
                    Vector3 diff = pEnd - edge.Points[i];
                    if (diff.LengthSquared() > 1e-10f)
                    {
                        capDir = Vector3.Normalize(diff);
                        return true;
                    }
                }
            }

            capDir = Vector3.Zero;
            return false;
        }

        private static float ComputePolylineArcLength(IReadOnlyList<Vector3> points)
        {
            float len = 0f;
            for (int i = 1; i < points.Count; i++)
                len += Vector3.Distance(points[i - 1], points[i]);
            return len;
        }

        private static void BuildLocalStubSweepData(
            VascularGraphEdge edge,
            bool atStart,
            float maxArcLengthMm,
            IReadOnlyDictionary<int, VascularGraphNode> nodesById,
            IReadOnlyDictionary<int, List<VascularGraphEdge>> incidentEdgesByNode,
            VascularProblemSpec problem,
            float portOverhangMm,
            float maxRingSpacingMm,
            bool includeWallOffset,
            bool enableTaperedJunctionCaps,
            out List<Vector3> stubPoints,
            out List<float> stubRadii,
            out List<float> stubFades,
            out List<float> stubWallOffsets)
        {
            // Build full edge data WITHOUT junction caps (port overhang at the far end is still included if applicable).
            // Because junction nodes never get overhangs, index 0 is the junction when atStart == true,
            // and index ^1 is the junction when atStart == false.
            BuildEdgeSweepData(
                edge,
                nodesById,
                incidentEdgesByNode,
                problem,
                portOverhangMm,
                maxRingSpacingMm,
                includeWallOffset,
                enableTaperedJunctionCaps: false,
                out List<Vector3> fullPts,
                out List<float> fullRadii,
                out List<float> fullFades,
                out List<float> fullWallOffsets);

            int count = fullPts.Count;
            int capCapacity = enableTaperedJunctionCaps ? 10 : 0;
            stubPoints = new List<Vector3>(count + capCapacity);
            stubRadii = new List<float>(count + capCapacity);
            stubFades = new List<float>(count + capCapacity);
            stubWallOffsets = new List<float>(count + capCapacity);

            if (count < 2)
                return;

            // Prepend tapered hemispherical cap ONLY at the local junction end (never at the far end of the stub).
            int localNodeId = atStart ? edge.StartNodeId : edge.EndNodeId;
            if (enableTaperedJunctionCaps &&
                nodesById.TryGetValue(localNodeId, out VascularGraphNode? localNode) &&
                localNode.Kind == VascularNodeKind.Junction &&
                incidentEdgesByNode.TryGetValue(localNode.Id, out List<VascularGraphEdge>? localIncident))
            {
                PrependJunctionHemisphereCap(
                    edge,
                    atStart,
                    localNode,
                    localIncident,
                    problem,
                    includeWallOffset,
                    stubPoints,
                    stubRadii,
                    stubFades,
                    stubWallOffsets);
            }

            int idx0 = atStart ? 0 : count - 1;
            int step = atStart ? 1 : -1;

            stubPoints.Add(fullPts[idx0]);
            stubRadii.Add(fullRadii[idx0]);
            stubFades.Add(fullFades[idx0]);
            stubWallOffsets.Add(fullWallOffsets[idx0]);

            // Arc length is measured from node.Position (idx0), NOT from the cap tip.
            float accumLen = 0f;
            int prevIdx = idx0;

            for (int k = 1; k < count; k++)
            {
                int curIdx = idx0 + k * step;
                Vector3 pPrev = fullPts[prevIdx];
                Vector3 pCur = fullPts[curIdx];
                float segLen = Vector3.Distance(pPrev, pCur);

                if (segLen < 1e-6f)
                {
                    prevIdx = curIdx;
                    continue;
                }

                if (accumLen + segLen >= maxArcLengthMm)
                {
                    float frac = (maxArcLengthMm - accumLen) / segLen;
                    stubPoints.Add(Vector3.Lerp(pPrev, pCur, frac));
                    stubRadii.Add(fullRadii[prevIdx] + frac * (fullRadii[curIdx] - fullRadii[prevIdx]));
                    stubFades.Add(fullFades[prevIdx] + frac * (fullFades[curIdx] - fullFades[prevIdx]));
                    stubWallOffsets.Add(fullWallOffsets[prevIdx] + frac * (fullWallOffsets[curIdx] - fullWallOffsets[prevIdx]));
                    break;
                }

                accumLen += segLen;
                stubPoints.Add(pCur);
                stubRadii.Add(fullRadii[curIdx]);
                stubFades.Add(fullFades[curIdx]);
                stubWallOffsets.Add(fullWallOffsets[curIdx]);
                prevIdx = curIdx;
            }
        }

        private static Voxels ConstructSweptEdgeVoxels(
            IReadOnlyList<Vector3> rawPoints,
            IReadOnlyList<float> rawFluidRadii,
            IReadOnlyList<float> rawCircularFades,
            IReadOnlyList<float> rawWallOffsets,
            int polarSteps,
            float maxRingSpacingMm,
            VascularProblemSpec problem)
        {
            SubdivideSweepDataIfNeeded(
                rawPoints,
                rawFluidRadii,
                rawCircularFades,
                rawWallOffsets,
                maxRingSpacingMm,
                out List<Vector3> points,
                out List<float> fluidRadii,
                out List<float> circularFades,
                out List<float> wallOffsets);

            int ringCount = points.Count;
            if (ringCount < 2)
                return new Voxels();

            // 1. Analytical tangents via central differences (forward/backward at endpoints)
            var tangents = new Vector3[ringCount];
            tangents[0] = SafeNormalize(points[1] - points[0], Vector3.UnitX);
            for (int i = 1; i < ringCount - 1; i++)
            {
                Vector3 diff = points[i + 1] - points[i - 1];
                tangents[i] = diff.LengthSquared() > 1e-10f
                    ? Vector3.Normalize(diff)
                    : SafeNormalize(points[i + 1] - points[i], tangents[i - 1]);
            }
            tangents[ringCount - 1] = SafeNormalize(points[ringCount - 1] - points[ringCount - 2], tangents[ringCount - 2]);

            // 2. Wang et al. (2008) Double-Reflection Rotation-Minimizing Frame (RMF)
            var normals = new Vector3[ringCount];
            var binormals = new Vector3[ringCount];

            normals[0] = BuildStablePerpendicular(tangents[0]);
            binormals[0] = Vector3.Normalize(Vector3.Cross(tangents[0], normals[0]));

            for (int i = 0; i < ringCount - 1; i++)
            {
                Vector3 v1 = points[i + 1] - points[i];
                float c1 = Vector3.Dot(v1, v1);
                if (c1 < 1e-10f)
                {
                    normals[i + 1] = normals[i];
                    binormals[i + 1] = binormals[i];
                    continue;
                }

                Vector3 rL = normals[i] - (2.0f / c1) * Vector3.Dot(v1, normals[i]) * v1;
                Vector3 tL = tangents[i] - (2.0f / c1) * Vector3.Dot(v1, tangents[i]) * v1;
                Vector3 v2 = tangents[i + 1] - tL;
                float c2 = Vector3.Dot(v2, v2);
                Vector3 nNext = c2 > 1e-10f
                    ? rL - (2.0f / c2) * Vector3.Dot(v2, rL) * v2
                    : rL;

                // Re-orthogonalize against T_{i+1} to eliminate numerical drift
                nNext -= Vector3.Dot(nNext, tangents[i + 1]) * tangents[i + 1];
                float nLenSq = nNext.LengthSquared();
                normals[i + 1] = nLenSq > 1e-10f
                    ? nNext / MathF.Sqrt(nLenSq)
                    : BuildStablePerpendicular(tangents[i + 1]);
                binormals[i + 1] = Vector3.Normalize(Vector3.Cross(tangents[i + 1], normals[i + 1]));
            }

            // 3. Evaluate cross-section ring vertices using CrossSectionSpec + optional wall thickness
            var cosPhi = new float[polarSteps];
            var sinPhi = new float[polarSteps];
            float dPhi = 2.0f * MathF.PI / polarSteps;
            for (int j = 0; j < polarSteps; j++)
            {
                float phi = j * dPhi;
                cosPhi[j] = MathF.Cos(phi);
                sinPhi[j] = MathF.Sin(phi);
            }

            CrossSectionSpec section = problem.CrossSection;
            var ringVertices = new Vector3[ringCount * polarSteps];
            for (int i = 0; i < ringCount; i++)
            {
                Vector3 center = points[i];
                Vector3 tVec = tangents[i];
                Vector3 nVec = normals[i];
                Vector3 bVec = binormals[i];
                float rFluid = fluidRadii[i];
                float endFade = circularFades[i];
                float wallOffset = wallOffsets[i];
                int rowOffset = i * polarSteps;

                for (int j = 0; j < polarSteps; j++)
                {
                    Vector3 dirWorld = cosPhi[j] * nVec + sinPhi[j] * bVec;
                    float rSection = section.Radius(rFluid, dirWorld, tVec, endFade);
                    ringVertices[rowOffset + j] = center + (rSection + wallOffset) * dirWorld;
                }
            }

            // 4. Assemble watertight, consistently outward-wound PicoGK Mesh (mantle + start cap + end cap)
            // With right-handed (N, B, T) where B = T x N:
            //   (v01 - v00) x (v11 - v00) ~ (T x dir) x T = +dir (outward)
            //   Start cap (p0, v_{0,jNext}, v_{0,j}) -> normal -T_0 (outward)
            //   End cap   (p_{N-1}, v_{N-1,j}, v_{N-1,jNext}) -> normal +T_{N-1} (outward)
            using Mesh mesh = new();
            for (int i = 0; i < ringCount - 1; i++)
            {
                int row0 = i * polarSteps;
                int row1 = (i + 1) * polarSteps;
                for (int j = 0; j < polarSteps; j++)
                {
                    int jNext = (j + 1) % polarSteps;
                    Vector3 v00 = ringVertices[row0 + j];
                    Vector3 v01 = ringVertices[row0 + jNext];
                    Vector3 v10 = ringVertices[row1 + j];
                    Vector3 v11 = ringVertices[row1 + jNext];
                    mesh.nAddTriangle(v00, v01, v11);
                    mesh.nAddTriangle(v00, v11, v10);
                }
            }

            Vector3 startCenter = points[0];
            Vector3 endCenter = points[ringCount - 1];
            int lastRow = (ringCount - 1) * polarSteps;
            for (int j = 0; j < polarSteps; j++)
            {
                int jNext = (j + 1) % polarSteps;
                mesh.nAddTriangle(startCenter, ringVertices[jNext], ringVertices[j]);
                mesh.nAddTriangle(endCenter, ringVertices[lastRow + j], ringVertices[lastRow + jNext]);
            }

            return new Voxels(mesh);
        }

        private static void SubdivideSweepDataIfNeeded(
            IReadOnlyList<Vector3> rawPoints,
            IReadOnlyList<float> rawRadii,
            IReadOnlyList<float> rawFades,
            IReadOnlyList<float> rawWallOffsets,
            float maxStepMm,
            out List<Vector3> outPoints,
            out List<float> outRadii,
            out List<float> outFades,
            out List<float> outWallOffsets)
        {
            outPoints = new List<Vector3>(rawPoints.Count);
            outRadii = new List<float>(rawPoints.Count);
            outFades = new List<float>(rawPoints.Count);
            outWallOffsets = new List<float>(rawPoints.Count);

            if (rawPoints.Count == 0)
                return;

            outPoints.Add(rawPoints[0]);
            outRadii.Add(rawRadii[0]);
            outFades.Add(rawFades[0]);
            outWallOffsets.Add(rawWallOffsets[0]);

            for (int i = 1; i < rawPoints.Count; i++)
            {
                Vector3 p0 = outPoints[^1];
                Vector3 p1 = rawPoints[i];
                float segLen = Vector3.Distance(p0, p1);
                if (segLen < 1e-5f)
                    continue;

                float r0 = outRadii[^1];
                float r1 = rawRadii[i];
                float f0 = outFades[^1];
                float f1 = rawFades[i];
                float w0 = outWallOffsets[^1];
                float w1 = rawWallOffsets[i];

                if (segLen <= maxStepMm)
                {
                    outPoints.Add(p1);
                    outRadii.Add(r1);
                    outFades.Add(f1);
                    outWallOffsets.Add(w1);
                }
                else
                {
                    int subSteps = (int)MathF.Ceiling(segLen / maxStepMm);
                    for (int k = 1; k <= subSteps; k++)
                    {
                        float t = k / (float)subSteps;
                        outPoints.Add(Vector3.Lerp(p0, p1, t));
                        outRadii.Add(r0 + t * (r1 - r0));
                        outFades.Add(f0 + t * (f1 - f0));
                        outWallOffsets.Add(w0 + t * (w1 - w0));
                    }
                }
            }
        }

        private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : fallback;
        }

        private static Vector3 BuildStablePerpendicular(Vector3 tangent)
        {
            Vector3 refAxis = MathF.Abs(Vector3.Dot(tangent, Vector3.UnitZ)) < 0.9f
                ? Vector3.UnitZ
                : Vector3.UnitX;
            Vector3 ortho = refAxis - Vector3.Dot(refAxis, tangent) * tangent;
            return SafeNormalize(ortho, Vector3.UnitY);
        }
    }
}
