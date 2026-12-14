using System;
using System.Collections.Generic;
using System.Numerics;

namespace FluidForge.Kernels.Vascular;

/// <summary>Flow-weighted hydraulic pressure-loss breakdown in Pa.</summary>
public readonly record struct VascularLossBreakdown(
    float FrictionPa, float BendPa, float JunctionPa, float ExitDynamicPa);

/// <summary>1D hydraulic network evaluation summary for trees, multi-inlet, and cyclic vascular graphs.</summary>
public readonly record struct VascularHydraulicResult(
    float TotalPressureDropPa, float FlowImbalanceCv, float[] OutletFlowsM3s,
    float[] EdgePressureDropsPa, int PicardIterations, bool Converged)
{
    /// <summary>Length-averaged Reynolds number of every channel (graph edge order).</summary>
    public float[] EdgeReynolds { get; init; } = Array.Empty<float>();

    /// <summary>Total-inlet to static-outlet pressure drop (p_tot,in - p_stat,out) in Pa.</summary>
    public float StaticToTotalPressureDropPa { get; init; }

    /// <summary>Flow-weighted hydraulic loss decomposition in Pa.</summary>
    public VascularLossBreakdown LossBreakdown { get; init; }
}

/// <summary>Fluid properties and boundary flow specification for 1D vascular hydraulic evaluation.</summary>
public sealed record VascularFluidProperties(
    float DensityKgM3 = 998.0f, float DynamicViscosityPaS = 0.001002f,
    float TotalVolumeFlowM3s = 1.6666667e-4f, float JunctionLossScale = 0.5f,
    float BendLossScale = 1.0f)
{
    public static VascularFluidProperties WaterDefault { get; } = new();
}

/// <summary>General 1D graph hydraulic solver (Picard nodal pressure) and pre-balancing radius tuner.</summary>
public static class VascularHydraulics1D
{
    private const double MmToM = 1e-3, UnderRelaxation = 0.5, ConvergenceTol = 1e-4;
    private const int MaxPicardIterations = 80;

    /// <summary>Evaluates 1D pressure drops and flow distribution on <paramref name="graph"/> (read-only).</summary>
    public static VascularHydraulicResult Evaluate(
        VascularTopologyGraph graph, VascularProblemSpec problem, VascularFluidProperties? fluid = null)
    {
        ArgumentNullException.ThrowIfNull(graph); ArgumentNullException.ThrowIfNull(problem);
        return SolveCore(graph, problem, fluid ?? VascularFluidProperties.WaterDefault, useEffectiveLength: false);
    }

    /// <summary>Pre-balances terminal branch radii using <c>L_eff = max(L_geo, TargetLengthMm)</c> under hard limits.</summary>
    public static VascularTopologyGraph ApplyPreBalancing(
        VascularTopologyGraph graph, VascularProblemSpec problem, VascularSynthesisOptions options,
        VascularFluidProperties? fluid = null)
    {
        ArgumentNullException.ThrowIfNull(graph); ArgumentNullException.ThrowIfNull(problem);
        VascularSynthesisOptions opt = options ?? VascularSynthesisOptions.Default;
        VascularFluidProperties fl = fluid ?? VascularFluidProperties.WaterDefault;
        float gain = Math.Clamp(opt.HydraulicBalanceGain, 0f, 1.0f), tilt = Math.Clamp(opt.ResidualThroatTilt, -0.5f, 0.5f);
        // No early return for gain = tilt = 0: one pass with scale 1 keeps gain = 0 the exact limit of gain -> 0+ (plan 9.9 K4 fix).
        // That pass leaves the synthesis profile unchanged unless its end radius lies outside the admissible band
        // [MinChannelRadius, min(start radius, 1.35 x nominal)], which is then enforced for every gain alike.
        bool passive = gain <= 1e-5f && MathF.Abs(tilt) <= 1e-5f;

        VascularHardLimits limits = problem.Limits ?? VascularHardLimits.Default;
        var nodeById = new Dictionary<int, VascularGraphNode>(graph.Nodes.Count);
        var outlets = new List<VascularGraphNode>();
        foreach (VascularGraphNode n in graph.Nodes) { nodeById[n.Id] = n; if (n.Kind == VascularNodeKind.Outlet) outlets.Add(n); }
        outlets.Sort((a, b) => a.PortIndex.CompareTo(b.PortIndex));
        if (outlets.Count < 2) return graph;

        var slotByNode = new Dictionary<int, int>(outlets.Count);
        var weights = new double[outlets.Count];
        for (int i = 0; i < outlets.Count; i++) { slotByNode[outlets[i].Id] = i; weights[i] = outlets[i].FlowWeight > 1e-6f ? outlets[i].FlowWeight : 1.0; }

        var edges = new VascularGraphEdge[graph.Edges.Count];
        var origNomR = new float[graph.Edges.Count];
        var terminals = new List<int>();
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            edges[i] = graph.Edges[i]; origNomR[i] = 0.5f * (edges[i].StartRadiusMm + edges[i].EndRadiusMm);
            if (nodeById.TryGetValue(edges[i].EndNodeId, out VascularGraphNode? en) && en.Kind == VascularNodeKind.Outlet) terminals.Add(i);
        }
        if (terminals.Count < 2) return graph;

        for (int pass = 0; pass < (passive ? 1 : 4); pass++)
        {
            VascularHydraulicResult res = SolveCore(new VascularTopologyGraph(graph.Nodes, edges, graph.IsTree), problem, fl, true);
            if (res.OutletFlowsM3s.Length != outlets.Count) break;
            double meanNorm = 0.0;
            var qNorm = new double[outlets.Count];
            for (int k = 0; k < outlets.Count; k++) { qNorm[k] = res.OutletFlowsM3s[k] / weights[k]; meanNorm += qNorm[k]; }
            if ((meanNorm /= outlets.Count) <= 1e-18) break;
            foreach (int eIdx in terminals)
            {
                VascularGraphEdge e = edges[eIdx]; int slot = slotByNode[e.EndNodeId];
                double scale = gain > 1e-5f ? Math.Pow(1.0 / Math.Clamp(qNorm[slot] / meanNorm, 0.2, 5.0), 0.25 * gain) : 1.0;
                if (pass == 0 && MathF.Abs(tilt) > 1e-5f) scale *= 1.0 + 0.15 * tilt * (2.0 * slot / (outlets.Count - 1) - 1.0);
                float minR = limits.MinChannelRadiusMm, maxR = MathF.Max(minR, MathF.Min(e.StartRadiusMm, 1.35f * origNomR[eIdx]));
                VascularPort port = problem.Outlets[nodeById[e.EndNodeId].PortIndex];
                if (port.FixedBoreMm > 0f && e.Points.Count >= 2)
                {
                    float nominal = Math.Clamp((float)((e.NominalRadiusMm > 0f ? e.NominalRadiusMm : MedianRadius(e)) * scale), minR, maxR);
                    edges[eIdx] = e with
                    {
                        EndRadiusMm = port.RadiusMm, NominalRadiusMm = nominal, EndBoreMm = port.FixedBoreMm,
                        RadiiMm = VariationalSplineOptimizer.FixedBoreRadii(e.Points, e.StartRadiusMm, nominal, port.RadiusMm, port.FixedBoreMm, limits.MaxTaperSlope)
                    };
                    continue;
                }
                float target = Math.Clamp((float)(e.EndRadiusMm * scale), minR, maxR);
                edges[eIdx] = opt.AdditivePreBalancing
                    ? ShiftEdgeRadii(graph.Edges[eIdx], target, minR, maxR, limits.MaxTaperSlope)
                    : RebuildEdgeRadii(e, target, minR, maxR, limits.MaxTaperSlope);
            }
        }
        return new VascularTopologyGraph(graph.Nodes, edges, graph.IsTree);
    }

    /// <summary>
    /// Additive pre-balancing (plan 9.10): keeps the synthesis radius profile of the terminal edge (start taper, Murray
    /// nominal radius, end taper) and adds a smooth correction <c>Δ·SmoothStep(s/L)</c> towards the balanced end radius;
    /// Δ is limited so that the taper slope stays below the hard limit, Δ = 0 returns the profile unchanged (gain 0 is the
    /// exact limit). Rebuilding the profile from start to end radius instead replaced the Murray nominal radius by the mean
    /// of start and end radius and balanced worse (Halton-200 reference domains: Cv 0.55 vs 0.37 on the 1-to-12 ring). Edges without a per-sample
    /// radius profile fall back to <see cref="RebuildEdgeRadii"/>. <see cref="VascularSynthesisOptions.AdditivePreBalancing"/> = false
    /// selects the former rebuild (one smooth ramp from start to balanced end radius) for every terminal edge.
    /// </summary>
    private static VascularGraphEdge ShiftEdgeRadii(VascularGraphEdge orig, float targetEndR, float minR, float maxR, float maxTaperSlope)
    {
        IReadOnlyList<Vector3> pts = orig.Points; IReadOnlyList<float> r0 = orig.RadiiMm; int n = pts.Count;
        if (n < 2 || r0.Count != n) return RebuildEdgeRadii(orig, targetEndR, minR, maxR, maxTaperSlope);
        var arcs = new float[n]; var w = new float[n];
        for (int k = 1; k < n; k++) arcs[k] = arcs[k - 1] + Vector3.Distance(pts[k - 1], pts[k]);
        float len = MathF.Max(1e-5f, arcs[n - 1]);
        for (int k = 0; k < n; k++) w[k] = CrossSectionSpec.SmoothStep(arcs[k] / len);
        double lo = double.NegativeInfinity, hi = double.PositiveInfinity, lim = 0.98 * maxTaperSlope;
        for (int k = 1; k < n; k++)
        {
            double ds = arcs[k] - arcs[k - 1]; if (ds < 1e-6) continue;
            double s0 = (r0[k] - r0[k - 1]) / ds, c = (w[k] - w[k - 1]) / ds; if (Math.Abs(c) < 1e-12) continue;
            double a = (-lim - s0) / c, b = (lim - s0) / c; lo = Math.Max(lo, Math.Min(a, b)); hi = Math.Min(hi, Math.Max(a, b));
        }
        double delta = targetEndR - r0[n - 1];
        delta = lo <= hi ? Math.Clamp(delta, Math.Min(lo, 0.0), Math.Max(hi, 0.0)) : 0.0;
        var radii = new float[n];
        for (int k = 0; k < n; k++)
            radii[k] = Math.Clamp(r0[k] + (float)delta * w[k], MathF.Min(minR, r0[k]), MathF.Max(maxR, r0[k]));
        return orig with { StartRadiusMm = radii[0], EndRadiusMm = radii[n - 1], RadiiMm = radii };
    }

    private static float MedianRadius(VascularGraphEdge e) => e.RadiiMm.Count > 2 ? e.RadiiMm[e.RadiiMm.Count / 2] : 0.5f * (e.StartRadiusMm + e.EndRadiusMm);

    private static VascularGraphEdge RebuildEdgeRadii(VascularGraphEdge edge, float targetEndR, float minR, float maxR, float maxTaperSlope)
    {
        IReadOnlyList<Vector3> pts = edge.Points; int n = pts.Count;
        if (n < 2) return edge with { EndRadiusMm = Math.Clamp(targetEndR, minR, maxR) };
        var arcs = new float[n];
        for (int k = 1; k < n; k++) arcs[k] = arcs[k - 1] + Vector3.Distance(pts[k - 1], pts[k]);
        float len = arcs[n - 1], rStart = MathF.Max(minR, edge.StartRadiusMm);
        float maxDelta = (MathF.Max(1e-3f, 0.98f * maxTaperSlope) * len) / 1.5f;
        float rEnd = Math.Clamp(Math.Clamp(targetEndR, rStart - maxDelta, rStart + maxDelta), minR, maxR);
        var radii = new float[n];
        for (int k = 0; k < n; k++)
            radii[k] = Math.Clamp(rStart + (rEnd - rStart) * CrossSectionSpec.SmoothStep(len > 1e-5f ? arcs[k] / len : (float)k / (n - 1)), minR, maxR);
        return edge with { StartRadiusMm = rStart, EndRadiusMm = radii[n - 1], RadiiMm = radii };
    }

    private readonly record struct EdgeSeg(double Ds, double Area, double Dh, double RLam);
    private sealed record EdgeData(
        int U, int V, Vector3 TanStart, Vector3 TanEnd, double MeanArea,
        double StartArea, double EndArea, double BendZeta, double TotalRLam, EdgeSeg[] Segs);

    private static VascularHydraulicResult SolveCore(
        VascularTopologyGraph graph, VascularProblemSpec problem, VascularFluidProperties fluid, bool useEffectiveLength)
    {
        int nodeCount = graph.Nodes.Count, edgeCount = graph.Edges.Count;
        if (nodeCount == 0 || edgeCount == 0) return new VascularHydraulicResult(0f, 0f, Array.Empty<float>(), Array.Empty<float>(), 0, true);

        double rho = Math.Max(1.0, fluid.DensityKgM3), mu = Math.Max(1e-7, fluid.DynamicViscosityPaS);
        double qTotal = Math.Max(1e-12, fluid.TotalVolumeFlowM3s), jScale = Math.Max(0.0, fluid.JunctionLossScale);
        double bScale = Math.Max(0.0, fluid.BendLossScale);
        var nodeIndexById = new Dictionary<int, int>(nodeCount);
        var unknownIdx = new int[nodeCount];
        var inlets = new List<int>(); var outlets = new List<int>();
        int numUnknowns = 0;
        for (int i = 0; i < nodeCount; i++)
        {
            VascularGraphNode node = graph.Nodes[i]; nodeIndexById[node.Id] = i;
            if (node.Kind == VascularNodeKind.Outlet) { unknownIdx[i] = -1; outlets.Add(i); }
            else { unknownIdx[i] = numUnknowns++; if (node.Kind == VascularNodeKind.Inlet) inlets.Add(i); }
        }
        if (outlets.Count == 0 || inlets.Count == 0 || numUnknowns == 0)
            return new VascularHydraulicResult(0f, 0f, Array.Empty<float>(), new float[edgeCount], 0, true);

        outlets.Sort((a, b) => graph.Nodes[a].PortIndex.CompareTo(graph.Nodes[b].PortIndex));
        double inWeightSum = 0.0;
        foreach (int idx in inlets) inWeightSum += Math.Max(0.0, graph.Nodes[idx].FlowWeight);
        var rhs = new double[numUnknowns];
        foreach (int idx in inlets)
            rhs[unknownIdx[idx]] = qTotal * (inWeightSum > 1e-12 ? Math.Max(0.0, graph.Nodes[idx].FlowWeight) / inWeightSum : 1.0 / inlets.Count);

        SectionFactorTable factorTable = problem.CrossSection.BuildFactorTable();
        var edgeData = new EdgeData[edgeCount];
        var incident = new List<int>[nodeCount];
        for (int i = 0; i < nodeCount; i++) incident[i] = new List<int>(4);
        for (int e = 0; e < edgeCount; e++)
        {
            edgeData[e] = BuildEdgeData(graph.Edges[e], graph.Nodes, nodeIndexById, factorTable, mu, bScale, useEffectiveLength);
            incident[edgeData[e].U].Add(e); incident[edgeData[e].V].Add(e);
        }

        double[] qEdge = new double[edgeCount], gEdge = new double[edgeCount], rFric = new double[edgeCount], rBend = new double[edgeCount], rJunc = new double[edgeCount], pNode = new double[nodeCount];
        double qScale = Math.Max(1e-12, 1e-4 * qTotal);
        bool converged = false; int iterations = 0;
        for (int iter = 1; iter <= MaxPicardIterations; iter++)
        {
            iterations = iter; Array.Clear(rJunc);
            if (iter > 1 && jScale > 0.0) AccumulateJunctionResistances(graph.Nodes, edgeData, incident, qEdge, rho, jScale, rJunc);
            for (int e = 0; e < edgeCount; e++)
            {
                // The outlets discharge at zero static pressure, so the dynamic pressure at the outlet plane is a loss of the driving total pressure.
                double rExit = iter > 1 && graph.Nodes[edgeData[e].V].Kind == VascularNodeKind.Outlet
                    ? 0.5 * rho * Math.Abs(qEdge[e]) / (edgeData[e].EndArea * edgeData[e].EndArea) : 0.0;
                (double rf, double rb) = EvaluateEdgeResistanceComponents(edgeData[e], iter == 1 ? 0.0 : qEdge[e], rho, mu);
                rFric[e] = rf; rBend[e] = rb;
                gEdge[e] = 1.0 / Math.Max(1e-18, rf + rb + rJunc[e] + rExit);
            }

            double[] pUnk = SolveNodalSystem(numUnknowns, unknownIdx, edgeData, gEdge, rhs);
            for (int i = 0; i < nodeCount; i++) pNode[i] = unknownIdx[i] >= 0 ? pUnk[unknownIdx[i]] : 0.0;

            double maxRelDelta = 0.0;
            for (int e = 0; e < edgeCount; e++)
            {
                double qNew = gEdge[e] * (pNode[edgeData[e].U] - pNode[edgeData[e].V]);
                if (iter == 1) { qEdge[e] = qNew; maxRelDelta = 1.0; }
                else
                {
                    maxRelDelta = Math.Max(maxRelDelta, Math.Abs(qNew - qEdge[e]) / Math.Max(Math.Abs(qNew), qScale));
                    qEdge[e] = (1.0 - UnderRelaxation) * qEdge[e] + UnderRelaxation * qNew;
                }
            }
            if (iter > 1 && maxRelDelta < ConvergenceTol) { converged = true; break; }
        }

        var edgeDrops = new float[edgeCount]; var exactQ = new double[edgeCount]; var edgeRe = new float[edgeCount];
        double fricPower = 0.0, bendPower = 0.0, juncPower = 0.0;
        for (int e = 0; e < edgeCount; e++)
        {
            double dp = pNode[edgeData[e].U] - pNode[edgeData[e].V]; exactQ[e] = gEdge[e] * dp; edgeDrops[e] = (float)Math.Abs(dp);
            edgeRe[e] = (float)MeanReynolds(edgeData[e], exactQ[e], rho, mu);
            double q2 = exactQ[e] * exactQ[e];
            fricPower += q2 * rFric[e]; bendPower += q2 * rBend[e]; juncPower += q2 * rJunc[e];
        }

        double weightedInP = 0.0, meanNorm = 0.0;
        foreach (int idx in inlets) weightedInP += rhs[unknownIdx[idx]] * pNode[idx];
        var outletFlows = new float[outlets.Count]; var normFlows = new double[outlets.Count];
        double exitDynNum = 0.0, exitDynDen = 0.0;
        for (int k = 0; k < outlets.Count; k++)
        {
            int oIdx = outlets[k]; double qOut = 0.0, areaOut = 0.0;
            foreach (int e in incident[oIdx])
            {
                bool intoOutlet = edgeData[e].V == oIdx;
                qOut += intoOutlet ? exactQ[e] : -exactQ[e];
                areaOut += intoOutlet ? edgeData[e].EndArea : edgeData[e].StartArea;
            }
            outletFlows[k] = (float)qOut;
            if (qOut > 0.0 && areaOut > 1e-18)
            {
                double vOut = qOut / areaOut;
                exitDynNum += qOut * 0.5 * rho * vOut * vOut;
                exitDynDen += qOut;
            }
            normFlows[k] = qOut / (graph.Nodes[oIdx].FlowWeight > 1e-6f ? graph.Nodes[oIdx].FlowWeight : 1.0);
            meanNorm += normFlows[k];
        }
        meanNorm /= outlets.Count;
        float cv = 0f;
        if (outlets.Count > 1 && Math.Abs(meanNorm) > 1e-18)
        {
            double sumSq = 0.0;
            for (int k = 0; k < outlets.Count; k++) { double d = normFlows[k] - meanNorm; sumSq += d * d; }
            cv = (float)(Math.Sqrt(sumSq / outlets.Count) / Math.Abs(meanNorm));
        }

        double staticToTotalPa = weightedInP / qTotal;
        double exitDynamicHeadPa = exitDynDen > 1e-18 ? exitDynNum / exitDynDen : 0.0;
        double totalPressureDropPa = Math.Max(0.0, staticToTotalPa - exitDynamicHeadPa);
        var breakdown = new VascularLossBreakdown(
            (float)(fricPower / qTotal),
            (float)(bendPower / qTotal),
            (float)(juncPower / qTotal),
            (float)exitDynamicHeadPa);

        return new VascularHydraulicResult((float)totalPressureDropPa, cv, outletFlows, edgeDrops, iterations, converged)
        {
            EdgeReynolds = edgeRe,
            StaticToTotalPressureDropPa = (float)staticToTotalPa,
            LossBreakdown = breakdown
        };
    }

    private static double MeanReynolds(EdgeData e, double q, double rho, double mu)
    {
        double sum = 0.0, len = 0.0;
        foreach (EdgeSeg s in e.Segs) { sum += rho * Math.Abs(q) * s.Dh / (s.Area * mu) * s.Ds; len += s.Ds; }
        return len > 0.0 ? sum / len : 0.0;
    }

    private static EdgeData BuildEdgeData(
        VascularGraphEdge edge, IReadOnlyList<VascularGraphNode> nodes, Dictionary<int, int> nodeIndexById,
        SectionFactorTable factorTable, double mu, double bendLossScale, bool useEffectiveLength)
    {
        int u = nodeIndexById[edge.StartNodeId], v = nodeIndexById[edge.EndNodeId];
        IReadOnlyList<Vector3> pts = edge.Points; IReadOnlyList<float> radii = edge.RadiiMm;
        Vector3[] fallback = pts.Count >= 2 ? null! : new[] { nodes[u].Position, nodes[v].Position };
        int n = pts.Count >= 2 ? pts.Count : 2;
        Vector3 Pt(int i) => pts.Count >= 2 ? pts[i] : fallback[i];
        float Rad(int i) => radii.Count == n ? MathF.Max(0.05f, radii[i])
            : MathF.Max(0.05f, edge.StartRadiusMm + (edge.EndRadiusMm - edge.StartRadiusMm) * ((float)i / Math.Max(1, n - 1)));

        double geoLenMm = 0.0;
        for (int k = 1; k < n; k++) geoLenMm += Vector3.Distance(Pt(k - 1), Pt(k));
        double lenScale = useEffectiveLength && geoLenMm > 1e-6 && edge.TargetLengthMm > geoLenMm ? edge.TargetLengthMm / geoLenMm : 1.0;

        var segs = new List<EdgeSeg>(n - 1); var tans = new List<Vector3>(n - 1);
        double sumAreaLen = 0.0, sumLen = 0.0, totalRLam = 0.0;
        for (int k = 1; k < n; k++)
        {
            Vector3 d = Pt(k) - Pt(k - 1); float dsMm = d.Length();
            if (dsMm <= 1e-6f) continue;
            Vector3 tan = d / dsMm; (float fA, float fDh) = factorTable.Sample(tan);
            double ds = dsMm * MmToM * lenScale, r = 0.5 * (Rad(k - 1) + Rad(k)) * MmToM;
            double area = Math.PI * r * r * fA, dh = 2.0 * r * fDh, rLam = 32.0 * mu * ds / Math.Max(1e-30, area * dh * dh);
            segs.Add(new EdgeSeg(ds, area, dh, rLam)); tans.Add(tan);
            sumAreaLen += area * ds; sumLen += ds; totalRLam += rLam;
        }
        if (segs.Count == 0)
        {
            double r = Math.Max(0.05, 0.5 * (edge.StartRadiusMm + edge.EndRadiusMm)) * MmToM;
            double area = Math.PI * r * r, dh = 2.0 * r, ds = Math.Max(1e-3, edge.TargetLengthMm) * MmToM, rLam = 32.0 * mu * ds / (area * dh * dh);
            segs.Add(new EdgeSeg(ds, area, dh, rLam)); tans.Add(Vector3.UnitX); sumAreaLen = area * ds; sumLen = ds; totalRLam = rLam;
        }
        double bendZeta = bendLossScale > 0.0 ? ComputeWindowedBendZeta(segs, tans, bendLossScale) : 0.0;
        return new EdgeData(u, v, tans[0], tans[^1], sumAreaLen / Math.Max(1e-12, sumLen), segs[0].Area, segs[^1].Area, bendZeta, totalRLam, segs.ToArray());
    }

    /// <summary>
    /// Computes discretization-independent secondary-flow bend loss (Idelchik/Miller) by smoothing curvature
    /// over an arc-length window W = max(1.0 * Dh, ds) and integrating dZeta = (dTheta / (pi/2)) * zeta_90(Rc/Dh).
    /// </summary>
    private static double ComputeWindowedBendZeta(List<EdgeSeg> segs, List<Vector3> tans, double bendLossScale)
    {
        int m = segs.Count;
        if (m < 2) return 0.0;
        var sMid = new double[m];
        double acc = 0.0;
        for (int k = 0; k < m; k++) { sMid[k] = acc + 0.5 * segs[k].Ds; acc += segs[k].Ds; }
        double sFirst = sMid[0], sLast = sMid[m - 1];
        if (sLast - sFirst <= 1e-9) return 0.0;

        double bendZeta = 0.0;
        for (int k = 0; k < m; k++)
        {
            double halfW = 0.5 * Math.Max(segs[k].Dh, segs[k].Ds);
            double sMinus = Math.Clamp(sMid[k] - halfW, sFirst, sLast);
            double sPlus = Math.Clamp(sMid[k] + halfW, sFirst, sLast);
            double dsWindow = sPlus - sMinus;
            if (dsWindow <= 1e-9) continue;

            Vector3 tMinus = SampleTangentAtArcLength(sMinus, sMid, tans);
            Vector3 tPlus = SampleTangentAtArcLength(sPlus, sMid, tans);
            double dThetaW = Math.Acos(Math.Clamp((double)Vector3.Dot(tMinus, tPlus), -1.0, 1.0));
            if (dThetaW <= 1e-6) continue;

            double kappa = dThetaW / dsWindow;
            double dh = Math.Max(1e-6, segs[k].Dh);
            if (kappa * dh <= 1e-5) continue;

            double rcOverDh = Math.Clamp(1.0 / (kappa * dh), 0.5, 50.0);
            double dThetaSeg = kappa * segs[k].Ds;
            double zeta90 = rcOverDh < 1.0 ? 0.21 / Math.Pow(rcOverDh, 1.5) : 0.21 / Math.Sqrt(rcOverDh);
            bendZeta += bendLossScale * (dThetaSeg / (0.5 * Math.PI)) * zeta90;
        }
        return bendZeta;
    }

    private static Vector3 SampleTangentAtArcLength(double s, double[] sMid, List<Vector3> tans)
    {
        int n = sMid.Length;
        if (s <= sMid[0]) return tans[0];
        if (s >= sMid[n - 1]) return tans[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (sMid[mid] <= s) lo = mid; else hi = mid;
        }
        double span = sMid[hi] - sMid[lo];
        float alpha = span > 1e-12 ? (float)((s - sMid[lo]) / span) : 0f;
        Vector3 interp = Vector3.Lerp(tans[lo], tans[hi], alpha);
        float lenSq = interp.LengthSquared();
        return lenSq > 1e-12f ? interp / MathF.Sqrt(lenSq) : tans[lo];
    }

    private static double EvaluateSmoothPipeFrictionFactor(double re)
    {
        double reSafe = Math.Max(re, 1e-6);
        if (reSafe <= 1800.0) return 64.0 / reSafe;
        double invSqrtFTurb = 1.8 * Math.Log10(reSafe / 6.9);
        double fTurb = 1.0 / (invSqrtFTurb * invSqrtFTurb);
        if (reSafe >= 3200.0) return fTurb;
        double fLam = 64.0 / reSafe;
        double u = (reSafe - 1800.0) / 1400.0;
        double t = u * u * (3.0 - 2.0 * u);
        return fLam + t * (fTurb - fLam);
    }

    private static (double RFric, double RBend) EvaluateEdgeResistanceComponents(EdgeData e, double q, double rho, double mu)
    {
        double qAbs = Math.Abs(q);
        if (qAbs <= 1e-15) return (e.TotalRLam, 0.0);
        double rFric = 0.0;
        for (int k = 0; k < e.Segs.Length; k++)
        {
            EdgeSeg s = e.Segs[k]; double v = qAbs / s.Area, re = rho * v * s.Dh / mu;
            double f = EvaluateSmoothPipeFrictionFactor(re);
            rFric += f * (s.Ds / s.Dh) * 0.5 * rho * v / s.Area;
        }
        double rBend = e.BendZeta > 0.0 ? e.BendZeta * 0.5 * rho * qAbs / (e.MeanArea * e.MeanArea) : 0.0;
        return (rFric, rBend);
    }

    /// <summary>
    /// Junction loss of Idelchik: <c>dp = 0.5 rho |v_in - v_out|^2</c> with the velocity vectors of the incoming flow and of the branch
    /// (times <see cref="VascularFluidProperties.JunctionLossScale"/>). A slow branch that leaves sideways thus loses the dynamic pressure of the trunk.
    /// </summary>
    private static void AccumulateJunctionResistances(
        IReadOnlyList<VascularGraphNode> nodes, EdgeData[] edges, List<int>[] incident,
        double[] qEdge, double rho, double jScale, double[] rJunc)
    {
        for (int n = 0; n < nodes.Count; n++)
        {
            if (nodes[n].Kind != VascularNodeKind.Junction || incident[n].Count < 3) continue;
            double qInTotal = 0.0; Vector3 momentum = Vector3.Zero;
            foreach (int eIdx in incident[n])
            {
                EdgeData e = edges[eIdx]; double qInto = e.V == n ? qEdge[eIdx] : -qEdge[eIdx];
                if (qInto <= 1e-15) continue;
                momentum += (e.V == n ? e.TanEnd : -e.TanStart) * (float)(qInto * qInto / (e.V == n ? e.EndArea : e.StartArea)); qInTotal += qInto;
            }
            if (qInTotal <= 1e-15) continue;
            Vector3 vIn = momentum / (float)qInTotal;
            foreach (int eIdx in incident[n])
            {
                EdgeData e = edges[eIdx]; double qOut = e.U == n ? qEdge[eIdx] : -qEdge[eIdx];
                if (qOut <= 1e-15) continue;
                Vector3 vOut = (e.U == n ? e.TanStart : -e.TanEnd) * (float)(qOut / (e.U == n ? e.StartArea : e.EndArea));
                rJunc[eIdx] += jScale * 0.5 * rho * (vIn - vOut).LengthSquared() / Math.Max(qOut, 1e-3 * qInTotal);
            }
        }
    }

    private static double[] SolveNodalSystem(int n, int[] unknownIdx, EdgeData[] edges, double[] gEdge, double[] rhs)
    {
        var a = new double[n, n]; var b = new double[n]; Array.Copy(rhs, b, n);
        for (int e = 0; e < edges.Length; e++)
        {
            double g = gEdge[e]; int iu = unknownIdx[edges[e].U], iv = unknownIdx[edges[e].V];
            if (iu >= 0) a[iu, iu] += g;
            if (iv >= 0) a[iv, iv] += g;
            if (iu >= 0 && iv >= 0) { a[iu, iv] -= g; a[iv, iu] -= g; }
        }
        for (int col = 0; col < n; col++)
        {
            int pivot = col; double maxAbs = Math.Abs(a[col, col]);
            for (int r = col + 1; r < n; r++) { double v = Math.Abs(a[r, col]); if (v > maxAbs) { maxAbs = v; pivot = r; } }
            if (pivot != col) { for (int k = col; k < n; k++) (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]); (b[col], b[pivot]) = (b[pivot], b[col]); }
            double diag = a[col, col];
            if (Math.Abs(diag) < 1e-24) continue;
            for (int r = col + 1; r < n; r++)
            {
                double f = a[r, col] / diag;
                if (f == 0.0) continue;
                for (int k = col + 1; k < n; k++) a[r, k] -= f * a[col, k];
                b[r] -= f * b[col];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int k = r + 1; k < n; k++) sum -= a[r, k] * x[k];
            x[r] = Math.Abs(a[r, r]) > 1e-24 ? sum / a[r, r] : 0.0;
        }
        return x;
    }
}
