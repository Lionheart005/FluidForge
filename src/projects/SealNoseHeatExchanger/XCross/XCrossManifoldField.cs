using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;

namespace FluidForge.Projects.SealNoseHeatExchanger.XCross
{
    /// <summary>Per-sample evaluation of the X-cross manifold (fluids + duct zones + open tubes).</summary>
    public readonly record struct XCrossSample(float Hot, float Cold, float HotDuct, float ColdDuct, float HotTube, float ColdTube);

    /// <summary>
    /// V3 two-fluid manifold field (replaces <c>SealNoseManifoldField</c> for the X-cross). The family field is normalised
    /// exactly once (<see cref="TwoFluidFieldNormalization"/>); in the rhombus where both duct zones overlap the lamella
    /// field decides, with the exact separation SDFs (plan §5.3):
    /// <code>
    /// warm = max(dH, min(w/2 − e, w − dC))      cold = max(dC, min(w/2 + e, w − dH))
    /// </code>
    /// where <c>e = (S·tanh(D/S) + b)/(1 + |∇b|)</c> and the rim bias <c>b = B·(s(1 + dC/T) − s(1 + dH/T))</c> (T = TransitionMm)
    /// pinches the foreign sheets into soft tips before each duct rim (no blunt caps). Optional guide noses (LamellaNoseMm)
    /// only ever RAISE warm (resp. cold) → leak-freedom is structural: warm &lt; 0 ⇒ dH &lt; 0 ∧ (e &gt; w/2 ∨ dC &gt; w),
    /// cold &lt; 0 ⇒ dC &lt; 0 ∧ (e &lt; −w/2 ∨ dH &gt; w) — mutually exclusive. Immutable → thread-safe.
    /// </summary>
    public sealed class XCrossManifoldField : INormalizedTwoFluidField
    {
        /// <summary>Saturation S of the lamella distance in the rhombus [mm].</summary>
        public const float SaturationMm = 1.5f;

        private readonly ITwoFluidField _core;
        private readonly bool _coreNormalized;
        private readonly float _minGradient, _probe;
        private readonly float _w, _hw, _bias, _t, _nose, _noseZ, _needD;

        public XCrossManifoldField(ITwoFluidField coreField, XCrossParams p, float minGradient = 0.05f, float probeStepMm = 0.1f)
        {
            _core = coreField ?? throw new ArgumentNullException(nameof(coreField));
            Params = (p ?? throw new ArgumentNullException(nameof(p))).Clamped();
            _coreNormalized = TwoFluidFieldNormalization.IsNormalized(coreField); // cached once (K1)
            _minGradient = minGradient > 0f ? minGradient : 0.05f;
            _probe = probeStepMm > 0f ? probeStepMm : 0.1f;
            _w = Params.SeparatorWallMm;
            _hw = 0.5f * _w;
            _bias = SaturationMm + _w;
            _t = MathF.Max(1f, Params.TransitionMm);
            _nose = MathF.Max(0f, Params.LamellaNoseMm);
            _noseZ = Params.LamellaFreeAbsZMm;
            _needD = MathF.Max(_hw + SaturationMm + _bias + 1f, _nose + 1f);
        }

        public XCrossParams Params { get; }
        public ITwoFluidField CoreField => _core;
        public float WallMm => _w;

        /// <summary>Single-pass normalised lamella distance D [mm].</summary>
        public float Distance(Vector3 p)
        {
            if (_coreNormalized)
            {
                float phi = _core.Evaluate(p);
                return float.IsFinite(phi) ? phi : 0f;
            }
            return TwoFluidFieldNormalization.DivideByGradient(_core, p, _probe, _minGradient);
        }

        public XCrossSample EvaluateAll(Vector3 p)
        {
            float ht = XCrossDucts.HotTubeSdf(Params, p), ct = XCrossDucts.ColdTubeSdf(Params, p);
            float end = XCrossDucts.EndCut(Params, p.Z);
            float dH = MathF.Max(ht, end), dC = MathF.Max(ct, end);
            (float h, float c) = Fluids(p, dH, dC);
            return new XCrossSample(h, c, dH, dC, ht, ct);
        }

        public (float Hot, float Cold) EvaluateFluids(Vector3 p)
        {
            XCrossSample s = EvaluateAll(p);
            return (s.Hot, s.Cold);
        }

        /// <summary>Fluid SDFs from precomputed duct-zone distances.</summary>
        public (float Hot, float Cold) Fluids(Vector3 p, float dH, float dC)
        {
            (float h, float c) = FluidsNoKeel(p, dH, dC);
            float keel = XCrossDucts.KeelSdf(Params, p);
            if (keel < 1e2f) { h = MathF.Max(h, -keel); c = MathF.Max(c, -keel); } // keel only removes fluid → leak-free
            return (h, c);
        }

        private (float Hot, float Cold) FluidsNoKeel(Vector3 p, float dH, float dC)
        {
            float w = _w, hw = _hw;
            float az = MathF.Abs(p.Z);
            if (az > Params.HalfCoreMm || dH >= _needD || dC >= _needD)
                return (MathF.Max(dH, w - dC), MathF.Max(dC, w - dH)); // e-terms cannot be active (|e| ≤ S + B)

            (float hIn, float cIn, float ds) = WallTerms(p, dH, dC);
            float hot = MathF.Max(dH, hIn);
            float cold = MathF.Max(dC, cIn);

            if (_nose > 0f && az < _noseZ)
            {
                // guide noses: the foreign sheet pinched away by b becomes a tapering solid fin (only raises hot / cold)
                float zGate = 1f - XMath.SmoothStep((az - (_noseZ - 5f)) / 5f);
                float span = _t + _nose;
                float thrH = -hw - (SaturationMm - hw) * MathF.Max(XMath.SmoothStep((dC + _t) / span), 1f - zGate);
                float thrC = -hw - (SaturationMm - hw) * MathF.Max(XMath.SmoothStep((dH + _t) / span), 1f - zGate);
                if (zGate <= 0f) { thrH -= 1f; thrC -= 1f; }
                if (dC > -_t && dC < _nose) hot = MathF.Max(hot, thrH - ds);
                if (dH > -_t && dH < _nose) cold = MathF.Max(cold, thrC + ds);
            }
            return (hot, cold);
        }

        /// <summary>Lamella wall terms (hot-side min(w/2 − e, w − dC), cold-side min(w/2 + e, w − dH)) and the saturated distance.</summary>
        private (float HotIn, float ColdIn, float Ds) WallTerms(Vector3 p, float dH, float dC)
        {
            float w = _w, hw = _hw;
            float ds = TwoFluidFieldNormalization.Saturate(Distance(p), SaturationMm);
            float uh = 1f + dC / _t, uc = 1f + dH / _t;
            float b = _bias * (XMath.SmoothStep(uh) - XMath.SmoothStep(uc));
            float g = _bias * (XMath.SmoothStepDerivative(uh) + XMath.SmoothStepDerivative(uc)) / _t; // local |∇b| bound
            float e = (ds + b) / (1f + g);
            return (MathF.Min(hw - e, w - dC), MathF.Min(hw + e, w - dH), ds);
        }

        public float Hot(Vector3 p) => EvaluateFluids(p).Hot;
        public float Cold(Vector3 p) => EvaluateFluids(p).Cold;

        /// <summary>Classification value: V &gt; w/2 ⇔ hot, V &lt; −w/2 ⇔ cold, |V| ≤ w/2 ⇔ solid (continuous).</summary>
        public float Evaluate(Vector3 p)
        {
            (float h, float c) = EvaluateFluids(p);
            float a = -h, b = -c, hw = _hw;
            if (a > 0f) return hw + a;
            if (b > 0f) return -hw - b;
            float s = -(a + b);
            return s > 1e-12f ? hw * (a - b) / s : 0f;
        }

        // =============================================================================================================
        // Fast gates
        // =============================================================================================================

        /// <summary>
        /// Fast voxel gates of the V3 manifold (part B core + joint planes): leak voxels, min separator wall (Lipschitz
        /// SDF-sum estimate <c>min(hot + cold)</c>, a lower bound of the EDT wall), lamella-free joint rings, print overhang /
        /// floating starts of part B (incl. hull), warm condensate pockets, envelope fit, solid fraction, overlap volume.
        /// </summary>
        /// <param name="shellOnlyPrintability">Coarse optimisation mode: overhang / floating starts are evaluated on the smooth
        /// lamella-free <see cref="XCrossAssemblySdfs.PartB_OuterShell"/> only (no voxel confetti of 1.2 mm lamellae at
        /// 1.5 mm voxels); the exact 0.5 mm gate (false) checks the full core incl. lamellae.</param>
        public static XCrossFastGateReport EvaluateFastGates(XCrossParams p, ITwoFluidField coreField, IHullStyle? hull, float voxelMm = 2.0f, bool shellOnlyPrintability = false)
        {
            ArgumentNullException.ThrowIfNull(coreField);
            p = (p ?? XCrossParams.Default).Clamped();
            float vox = Math.Clamp(voxelMm, 0.4f, 5f);
            XCrossAssemblySdfs asm = XCrossAssemblyBuilder.Build(p, coreField, hull);
            XCrossManifoldField f = asm.Field;
            Func<Vector3, float> printSdf = shellOnlyPrintability ? asm.PartB_OuterShell : asm.PartB_Core;
            float hc = p.HalfCoreMm;
            EnvelopeCheckResult env = XCrossDucts.CheckEnvelope(p);
            float xb = p.FlangeHalfXMm + 2f, yb = 0.5f * MathF.Max(env.PartB.Y, env.FlangeDepthMm) + 2f;
            int nx = (int)MathF.Ceiling(2f * xb / vox) + 1, ny = (int)MathF.Ceiling(2f * yb / vox) + 1;
            float zLim = hc - p.FlangeThicknessMm;
            int nz = (int)MathF.Floor(2f * zLim / vox) + 1;
            Vector3 o = new(-xb, -yb, -zLim);
            int n = nx * ny * nz;
            var hot = new float[n];
            var cold = new float[n];
            var solid = new bool[n];
            var zone = new byte[n];
            Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int id = (k * ny + j) * nx + i;
                        Vector3 q = o + new Vector3(i * vox, j * vox, k * vox);
                        XCrossSample s = f.EvaluateAll(q);
                        hot[id] = s.Hot; cold[id] = s.Cold;
                        zone[id] = (byte)((s.HotDuct < 0f ? 1 : 0) | (s.ColdDuct < 0f ? 2 : 0));
                        solid[id] = printSdf(q) < 0f; // no artificial dilation
                        if (zone[id] == 3 && XCrossDucts.KeelSdf(p, q) < 0f) zone[id] = 7; // keel-displaced overlap
                    }
            });

            long leaks = 0, overlap = 0, keelVox = 0, inZone = 0, solidInZone = 0;
            float minWall = float.MaxValue;
            float lamFree = p.LamellaFreeAbsZMm;
            for (int k = 0; k < nz; k++)
            {
                float z = o.Z + k * vox;
                for (int id = k * nx * ny; id < (k + 1) * nx * ny; id++)
                {
                    float h = hot[id], c = cold[id];
                    if (h < 0f && c < 0f) leaks++;
                    if (zone[id] >= 3) overlap++;
                    if (zone[id] == 7) keelVox++;
                    if (zone[id] != 0 && MathF.Abs(z) <= lamFree)
                    {
                        inZone++;
                        if (h >= 0f && c >= 0f) solidInZone++;
                    }
                    if (MathF.Min(h, c) < 2f && MathF.Max(h, c) < 4f) minWall = MathF.Min(minWall, h + c);
                }
            }

            (int ringsTop, bool lamTop) = JointRings(f, p, +hc);
            (int ringsBot, bool lamBot) = JointRings(f, p, -hc);
            (int floating, float overFrac, float overMax, int overVox) = Printability(printSdf, solid, nx, ny, nz, o, vox, out List<Vector4> ovs, out float surfAng);
            float pocket = WarmPockets(hot, nx, ny, nz, vox);

            return new XCrossFastGateReport
            {
                VoxelMm = vox,
                HotColdLeakVoxels = leaks,
                MeasuredMinWallMm = minWall == float.MaxValue ? float.NaN : minWall,
                JointHasLamellae = lamTop || lamBot,
                JointOpenRingsTop = ringsTop,
                JointOpenRingsBottom = ringsBot,
                CoreOverhangFraction = overFrac,
                CoreMaxOverhangDeg = overMax,
                CoreOverhangVoxels = overVox,
                CoreMaxSurfaceAngleDeg = surfAng,
                KeelFlowBlockageFraction = overlap > 0 ? (float)keelVox / overlap : 0f,
                OverhangSamples = ovs.Select(v => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1), MathF.Round(v.Z, 1), MathF.Round(v.W, 0) }).ToArray(),
                CoreFloatingStarts = floating,
                WarmPocketVolumeMm3 = pocket,
                FitsPrinterEnvelope = env.Fits,
                CoreSolidFraction = inZone > 0 ? (float)solidInZone / inZone : 0f,
                OverlapVolumeMm3 = overlap * vox * vox * vox,
                HullName = hull?.Name ?? "none"
            };
        }

        /// <summary>
        /// Printability of one part in its print orientation (bed at z = 0): voxelises <paramref name="printSdf"/> over
        /// [min, max] with z ∈ [0.25·vox, <paramref name="zGateMax"/>] and reports floating starts and overhang (&gt; 50°,
        /// bridges ≤ 6 mm ignored). The first layer rests on the bed.
        /// </summary>
        public static XCrossPrintReport EvaluatePartPrintability(Func<Vector3, float> printSdf, Vector3 min, Vector3 max, float voxelMm, float zGateMax)
        {
            ArgumentNullException.ThrowIfNull(printSdf);
            float vox = Math.Clamp(voxelMm, 0.4f, 5f);
            var o = new Vector3(min.X, min.Y, 0.25f * vox);
            int nx = (int)MathF.Ceiling((max.X - min.X) / vox) + 1, ny = (int)MathF.Ceiling((max.Y - min.Y) / vox) + 1;
            int nz = (int)MathF.Floor((MathF.Min(zGateMax, max.Z) - o.Z) / vox) + 1;
            var solid = new bool[nx * ny * nz];
            Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                        solid[(k * ny + j) * nx + i] = printSdf(o + new Vector3(i * vox, j * vox, k * vox)) < 0f;
            });
            (int floating, float frac, float maxDeg, int count) = Printability(printSdf, solid, nx, ny, nz, o, vox, out List<Vector4> ovs, out float surfAng);
            return new XCrossPrintReport(floating, maxDeg, count, frac, surfAng,
                ovs.Select(v => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1), MathF.Round(v.Z, 1), MathF.Round(v.W, 0) }).ToArray());
        }

        /// <summary>Counts open fluid regions in the joint plane and checks the duct interiors are 100 % fluid (no lamellae).</summary>
        private static (int Rings, bool Lamellae) JointRings(XCrossManifoldField f, XCrossParams p, float z)
        {
            const float h = 1.0f;
            float xb = p.FlangeHalfXMm, yb = p.FlangeHalfYMm;
            int nx = (int)(2f * xb / h) + 1, ny = (int)(2f * yb / h) + 1;
            var lab = new int[nx * ny]; // 0 solid, 1 hot, 2 cold
            bool lam = false;
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    var q = new Vector3(-xb + i * h, -yb + j * h, z);
                    XCrossSample s = f.EvaluateAll(q);
                    lab[j * nx + i] = s.Hot < 0f ? 1 : s.Cold < 0f ? 2 : 0;
                    if ((s.HotDuct < -0.5f && s.Hot >= 0f) || (s.ColdDuct < -0.5f && s.Cold >= 0f)) lam = true;
                }
            int rings = 0;
            var seen = new bool[nx * ny];
            var stack = new Stack<int>();
            for (int id = 0; id < lab.Length; id++)
            {
                if (lab[id] == 0 || seen[id]) continue;
                rings++;
                int l = lab[id];
                seen[id] = true; stack.Push(id);
                while (stack.Count > 0)
                {
                    int c = stack.Pop(), ci = c % nx, cj = c / nx;
                    for (int d = 0; d < 4; d++)
                    {
                        int ii = ci + (d == 0 ? 1 : d == 1 ? -1 : 0), jj = cj + (d == 2 ? 1 : d == 3 ? -1 : 0);
                        if (ii < 0 || jj < 0 || ii >= nx || jj >= ny) continue;
                        int nid = jj * nx + ii;
                        if (seen[nid] || lab[nid] != l) continue;
                        seen[nid] = true; stack.Push(nid);
                    }
                }
            }
            return (rings, lam);
        }

        /// <summary>
        /// Part-B printability (upright, +z), solid = SDF &lt; 0 (no dilation): floating starts = in-layer solid components
        /// (8-connected) without any solid in the 3 × 3 neighbourhood of the layer below (plus sub-voxel FineSupported);
        /// overhang = isotropic 50° rule on the exact SDF normal (0.15 mm): solid voxels with air directly below, not carried
        /// by an axis neighbour below, −n.z &gt; sin 50°, not a bridge ≤ 6 mm, and part of a connected cluster of ≥
        /// <see cref="MinOverhangCluster"/> such voxels. Also returns the real max surface angle of all downward faces
        /// (3×3×3 median, robust against 1–2 voxel edge spikes).
        /// </summary>
        /// <summary>Minimum connected overhang cluster size [voxels] (smaller = edge / corner artefact).</summary>
        public const int MinOverhangCluster = 4;

        private static (int Floating, float Fraction, float MaxDeg, int Count) Printability(Func<Vector3, float> sdf, bool[] solid, int nx, int ny, int nz, Vector3 o, float vox,
            out List<Vector4> overhangSamples, out float surfaceAngle)
        {
            var samples = new List<Vector4>();
            var degs = new float[solid.Length];
            Array.Fill(degs, float.NaN);
            int layer = nx * ny;
            int floating = 0;
            var comp = new int[layer];
            var stack = new Stack<int>();
            var members = new List<int>();
            for (int k = 1; k < nz; k++)
            {
                Array.Clear(comp);
                int baseId = k * layer, below = (k - 1) * layer;
                int label = 0;
                for (int c0 = 0; c0 < layer; c0++)
                {
                    if (!solid[baseId + c0] || comp[c0] != 0) continue;
                    label++;
                    bool supported = false;
                    members.Clear();
                    comp[c0] = label; stack.Push(c0);
                    while (stack.Count > 0)
                    {
                        int c = stack.Pop(), ci = c % nx, cj = c / nx;
                        members.Add(c);
                        for (int dj = -1; dj <= 1; dj++)
                            for (int di = -1; di <= 1; di++)
                            {
                                int ii = ci + di, jj = cj + dj;
                                if (ii < 0 || jj < 0 || ii >= nx || jj >= ny) continue;
                                int nid = jj * nx + ii;
                                if (!supported && solid[below + nid]) supported = true;
                                if (comp[nid] != 0 || !solid[baseId + nid]) continue;
                                comp[nid] = label; stack.Push(nid);
                            }
                    }
                    // sub-voxel re-check (no dilation, finer sampling only): a candidate is supported if its solid is connected
                    // through the TRUE solid (vox/5 grid, 6-connected) to solid at the height of the layer below
                    if (!supported && members.Count <= 64)
                        foreach (int c in members)
                            if (FineSupported(sdf, o + new Vector3((c % nx) * vox, (c / nx) * vox, k * vox), vox)) { supported = true; break; }
                    if (!supported)
                    {
                        floating++;
                        Vector3 fq = o + new Vector3((c0 % nx) * vox, (c0 / nx) * vox, k * vox);
                        if (samples.Count < 4000) samples.Add(new Vector4(fq, -1f)); // deg = −1 marks a floating start
                    }
                }
            }

            float tanLimit = XCrossFastGateReport.MaxOverhangGateDeg;
            int down = 0;
            float maxDeg = 0f;
            var cand = new bool[solid.Length]; // > 50° candidates before the cluster filter
            object gate = new();
            Parallel.For(1, nz, k =>
            {
                int lDown = 0; float lMax = 0f;
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        int id = (k * ny + j) * nx + i;
                        if (!solid[id] || solid[id - layer]) continue;
                        int bl = id - layer;
                        // bridge ≤ 6 mm: total air span along x or y (at the height of the layer below, sub-voxel exact via the
                        // SDF) between the two supporting walls
                        Vector3 qb = o + new Vector3(i * vox, j * vox, (k - 1) * vox);
                        float Gap(int di, int dj)
                        {
                            for (float t = 0.125f; t <= 6f; t += 0.125f)
                                if (sdf(qb + new Vector3(di * t, dj * t, 0f)) < 0f) return t;
                            return 1e3f;
                        }
                        if (Gap(1, 0) + Gap(-1, 0) <= 6f || Gap(0, 1) + Gap(0, -1) <= 6f) continue; // bridge ≤ 6 mm
                        // the voxel grid only proposes candidates; the decision is the isotropic surface angle of the exact
                        // SDF normal n = ∇d/|∇d| (0.15 mm central differences): overhang from vertical = asin(−n.z), i.e.
                        // vertical wall n.z = 0 → 0°, ceiling n.z = −1 → 90°, > 50° ⇔ −n.z > sin 50° = 0.766. A 45° face in
                        // any azimuth (also diagonal, e.g. TPMS / chevron) is therefore never an overhang.
                        Vector3 q = o + new Vector3(i * vox, j * vox, k * vox);
                        const float e = 0.15f;
                        var g = new Vector3(sdf(q + new Vector3(e, 0, 0)) - sdf(q - new Vector3(e, 0, 0)),
                            sdf(q + new Vector3(0, e, 0)) - sdf(q - new Vector3(0, e, 0)),
                            sdf(q + new Vector3(0, 0, e)) - sdf(q - new Vector3(0, 0, e)));
                        float gl = g.Length();
                        if (!(gl > 1e-9f)) continue;
                        float nzv = g.Z / gl;
                        if (nzv >= 0f) continue;
                        lDown++;
                        float deg = MathF.Asin(MathF.Min(1f, -nzv)) * 180f / MathF.PI;
                        degs[id] = deg;
                        if (deg <= tanLimit) { lMax = MathF.Max(lMax, deg); continue; }
                        // an axis neighbour below (staircase shift ≤ 1 vox per layer ≙ ≤ 45°) proves the face is carried
                        // geometrically → a > 50° normal there is SDF-gradient noise at an edge, not an overhang
                        bool carried = (i + 1 < nx && solid[bl + 1]) || (i > 0 && solid[bl - 1])
                            || (j + 1 < ny && solid[bl + nx]) || (j > 0 && solid[bl - nx]);
                        if (!carried) cand[id] = true;
                    }
                lock (gate) { down += lDown; maxDeg = MathF.Max(maxDeg, lMax); }
            });

            // real overhang = connected (26-neighbourhood) cluster of ≥ MinOverhangCluster candidates; isolated 1–3 voxel
            // corner / edge artefacts are dropped
            int over = 0;
            var visited = new bool[solid.Length];
            var cl = new List<int>();
            var st2 = new Stack<int>();
            for (int id0 = 0; id0 < cand.Length; id0++)
            {
                if (!cand[id0] || visited[id0]) continue;
                cl.Clear();
                visited[id0] = true; st2.Push(id0);
                while (st2.Count > 0)
                {
                    int id = st2.Pop();
                    cl.Add(id);
                    int k = id / layer, r = id % layer, j = r / nx, i = r % nx;
                    for (int dk = -1; dk <= 1; dk++)
                        for (int dj = -1; dj <= 1; dj++)
                            for (int di = -1; di <= 1; di++)
                            {
                                int ii = i + di, jj = j + dj, kk = k + dk;
                                if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                                int nid = (kk * ny + jj) * nx + ii;
                                if (!cand[nid] || visited[nid]) continue;
                                visited[nid] = true; st2.Push(nid);
                            }
                }
                if (cl.Count < MinOverhangCluster) continue;
                over += cl.Count;
                foreach (int id in cl)
                {
                    maxDeg = MathF.Max(maxDeg, degs[id]);
                    int k = id / layer, r = id % layer;
                    if (samples.Count < 4000) samples.Add(new Vector4(o + new Vector3((r % nx) * vox, (r / nx) * vox, k * vox), degs[id]));
                }
            }
            samples.Sort((a, b) => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var picked = new List<Vector4>();
            for (int s = 0; s < samples.Count; s += Math.Max(1, samples.Count / 40)) picked.Add(samples[s]);
            overhangSamples = picked;

            // honest surface angle from the SDF normals of ALL downward-facing (non-bridge) surface voxels, robust against isolated
            // 1–2 voxel edge spikes: per voxel the median over itself + its downward-facing 3×3×3 neighbours (≥ 3 samples)
            float surf = 0f;
            var buf = new List<float>(27);
            for (int id = 0; id < degs.Length; id++)
            {
                if (float.IsNaN(degs[id])) continue;
                int k = id / layer, r = id % layer, j = r / nx, i = r % nx;
                buf.Clear();
                for (int dk = -1; dk <= 1; dk++)
                    for (int dj = -1; dj <= 1; dj++)
                        for (int di = -1; di <= 1; di++)
                        {
                            int ii = i + di, jj = j + dj, kk = k + dk;
                            if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                            float d = degs[(kk * ny + jj) * nx + ii];
                            if (!float.IsNaN(d)) buf.Add(d);
                        }
                if (buf.Count < 3) continue;
                buf.Sort();
                surf = MathF.Max(surf, buf[buf.Count / 2]);
            }
            surfaceAngle = surf;
            return (floating, down > 0 ? (float)over / down : 0f, maxDeg, over);
        }

        /// <summary>
        /// Sub-voxel support check of a floating-start candidate at <paramref name="c"/>: flood fill through the true solid
        /// (SDF &lt; 0, step vox/5, 6-connected) inside the box ±vox laterally, [c.z − vox, c.z] vertically, seeded at the
        /// solid fine cells of the candidate's own voxel column; supported if the fill reaches the layer below (c.z − vox).
        /// </summary>
        private static bool FineSupported(Func<Vector3, float> sdf, Vector3 c, float vox)
        {
            const int r = 5, nzF = 6; // lateral −5..5, vertical 0..5 (top → bottom)
            float h = vox / 5f;
            int n = 2 * r + 1;
            var state = new sbyte[n * n * nzF]; // 0 unknown, 1 solid, −1 air, 2 visited
            int Id(int i, int j, int l) => (l * n + j) * n + i;
            bool Solid(int i, int j, int l)
            {
                int id = Id(i, j, l);
                if (state[id] == 0) state[id] = sdf(c + new Vector3((i - r) * h, (j - r) * h, -l * h)) < 0f ? (sbyte)1 : (sbyte)-1;
                return state[id] >= 1;
            }
            var st = new Stack<(int, int, int)>();
            for (int j = r - 2; j <= r + 2; j++)
                for (int i = r - 2; i <= r + 2; i++)
                    if (Solid(i, j, 0)) { state[Id(i, j, 0)] = 2; st.Push((i, j, 0)); }
            while (st.Count > 0)
            {
                (int i, int j, int l) = st.Pop();
                if (l == nzF - 1) return true;
                for (int d = 0; d < 6; d++)
                {
                    int ii = i, jj = j, ll = l;
                    switch (d) { case 0: ii++; break; case 1: ii--; break; case 2: jj++; break; case 3: jj--; break; case 4: ll++; break; default: ll--; break; }
                    if (ii < 0 || jj < 0 || ll < 0 || ii >= n || jj >= n || ll >= nzF) continue;
                    if (!Solid(ii, jj, ll) || state[Id(ii, jj, ll)] == 2) continue;
                    state[Id(ii, jj, ll)] = 2; st.Push((ii, jj, ll));
                }
            }
            return false;
        }

        /// <summary>
        /// Warm condensate pockets in the core: priority flood of the spill elevation from the bottom layer (warm drains to −z);
        /// a hot voxel is a pocket if its spill elevation lies above its own height.
        /// </summary>
        private static float WarmPockets(float[] hot, int nx, int ny, int nz, float vox)
        {
            int layer = nx * ny, n = hot.Length;
            var spill = new int[n];
            Array.Fill(spill, int.MaxValue);
            var pq = new PriorityQueue<int, int>();
            for (int c = 0; c < layer; c++)
                if (hot[c] < 0f) { spill[c] = 0; pq.Enqueue(c, 0); }
            while (pq.TryDequeue(out int id, out int lvl))
            {
                if (lvl > spill[id]) continue;
                int k = id / layer, r = id % layer, j = r / nx, i = r % nx;
                for (int d = 0; d < 6; d++)
                {
                    int ii = i, jj = j, kk = k;
                    switch (d) { case 0: ii++; break; case 1: ii--; break; case 2: jj++; break; case 3: jj--; break; case 4: kk++; break; default: kk--; break; }
                    if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                    int nid = (kk * ny + jj) * nx + ii;
                    if (!(hot[nid] < 0f)) continue;
                    int nl = Math.Max(lvl, kk);
                    if (nl < spill[nid]) { spill[nid] = nl; pq.Enqueue(nid, nl); }
                }
            }
            long pockets = 0;
            for (int id = 0; id < n; id++)
                if (hot[id] < 0f && spill[id] != int.MaxValue && spill[id] > id / layer) pockets++;
            return pockets * vox * vox * vox;
        }
    }

    /// <summary>Printability of one part in print orientation.</summary>
    public sealed record XCrossPrintReport(int FloatingStarts, float MaxOverhangDeg, int OverhangVoxels, float OverhangFraction, float MaxSurfaceAngleDeg, IReadOnlyList<float[]> OverhangSamples)
    {
        public bool Passes => FloatingStarts == 0 && MaxOverhangDeg <= XCrossFastGateReport.MaxOverhangGateDeg;
    }

    /// <summary>Result of <see cref="XCrossManifoldField.EvaluateFastGates"/>.</summary>
    public sealed record XCrossFastGateReport
    {
        public float VoxelMm { get; init; }
        public long HotColdLeakVoxels { get; init; }
        public float MeasuredMinWallMm { get; init; }
        public bool JointHasLamellae { get; init; }
        public int JointOpenRingsTop { get; init; }
        public int JointOpenRingsBottom { get; init; }
        public float CoreOverhangFraction { get; init; }
        public float CoreMaxOverhangDeg { get; init; }
        public int CoreOverhangVoxels { get; init; }
        /// <summary>Real max surface angle from vertical of downward faces (SDF normals, 3×3×3 median, bridges excluded) [deg].</summary>
        public float CoreMaxSurfaceAngleDeg { get; init; }
        /// <summary>Fraction of the hot∩cold overlap (rhombus) volume displaced by the centre keel.</summary>
        public float KeelFlowBlockageFraction { get; init; }
        /// <summary>Up to ~40 sampled overhang voxels (x, y, z, deg) for diagnostics.</summary>
        public IReadOnlyList<float[]> OverhangSamples { get; init; } = Array.Empty<float[]>();
        public int CoreFloatingStarts { get; init; }
        public float WarmPocketVolumeMm3 { get; init; }
        public bool FitsPrinterEnvelope { get; init; }
        public float CoreSolidFraction { get; init; }
        public float OverlapVolumeMm3 { get; init; }
        public string HullName { get; init; } = "none";

        public const float MinWallGateMm = 1.1f;
        public const float MaxOverhangGateDeg = 50f;

        public bool PassesHardGates => HotColdLeakVoxels == 0 && MeasuredMinWallMm >= MinWallGateMm && !JointHasLamellae
            && CoreFloatingStarts == 0 && CoreMaxOverhangDeg <= MaxOverhangGateDeg && FitsPrinterEnvelope;
    }

    /// <summary>All SDFs of the assembled V3 X-cross (all pure, thread-safe; &lt; 0 inside).</summary>
    public sealed record XCrossAssemblySdfs
    {
        public required XCrossParams Params { get; init; }
        public required XCrossManifoldField Field { get; init; }
        public required string HullName { get; init; }
        /// <summary>Hot / cold fluid — strictly independent of the hull style.</summary>
        public required Func<Vector3, float> Hot { get; init; }
        public required Func<Vector3, float> Cold { get; init; }
        public required Func<Vector3, float> FunctionalSolid { get; init; }
        public required Func<Vector3, float> KeepOut { get; init; }
        /// <summary>(Functional ∪ hull) − hot − cold − keep-out, ∪ centring pins.</summary>
        public required Func<Vector3, float> FullSolid { get; init; }
        public required Func<Vector3, float> PartA_Head { get; init; }
        public required Func<Vector3, float> PartB_Core { get; init; }
        public required Func<Vector3, float> PartC_Foot { get; init; }
        /// <summary>Part B without lamellae (duct interiors cleared): smooth outer shell + manifold walls for the coarse gate.</summary>
        public required Func<Vector3, float> PartB_OuterShell { get; init; }
        /// <summary>A flipped 180° about x: fan face on z = 0, joint flange on top (45° frustum faces down).</summary>
        public required Func<Vector3, float> PartA_Print { get; init; }
        /// <summary>B upright: bottom joint face on z = 0, integral pins on top.</summary>
        public required Func<Vector3, float> PartB_Print { get; init; }
        /// <summary>C flipped 180° about x: joint flange on z = 0, DN100 spigots pointing up.</summary>
        public required Func<Vector3, float> PartC_Print { get; init; }
        public required Vector3 BoundsMin { get; init; }
        public required Vector3 BoundsMax { get; init; }
        public required (Vector3 Min, Vector3 Max) PrintBoundsA { get; init; }
        public required (Vector3 Min, Vector3 Max) PrintBoundsB { get; init; }
        public required (Vector3 Min, Vector3 Max) PrintBoundsC { get; init; }
    }

    /// <summary>
    /// Builds the complete <see cref="XCrossAssemblySdfs"/> from (params, family field, hull style).
    /// <para>Print orientations (support-free): <b>A</b> flipped (fan plates on the bed — they are the widest, plane faces; the
    /// loft narrows ≤ 15° and the joint flange overhang is carried by its 45° frustum), <b>B</b> upright (bottom joint face on
    /// the bed, integral pins up; all walls ≤ 45°, flange frusta 45°), <b>C</b> flipped (joint flange on the bed, DN100 spigots up).</para>
    /// </summary>
    public static class XCrossAssemblyBuilder
    {
        public static XCrossAssemblySdfs Build(XCrossParams p, ITwoFluidField coreField, IHullStyle? hull)
        {
            p = (p ?? XCrossParams.Default).Clamped();
            var field = new XCrossManifoldField(coreField, p);
            EnvelopeCheckResult env = XCrossDucts.CheckEnvelope(p);
            float hc = p.HalfCoreMm, zTop = p.ZTopMm, zBot = p.ZBotMm;
            float hullX = MathF.Max(p.FlangeHalfXMm, p.PortAxisOffsetXMm + 0.5f * p.FanFrameSizeMm);
            float hullY = 0.5f * env.PartB.Y;
            float hullZTop = zTop - p.FanPlateThicknessMm;
            float hullZBot = -hc - (p.FootHeightMm - p.PipeSpigotLengthMm);
            Func<Vector3, float> hotDuct = q => XCrossDucts.HotDuctSdf(p, q);
            Func<Vector3, float> coldDuct = q => XCrossDucts.ColdDuctSdf(p, q);

            float FullNoPins(Vector3 q)
            {
                XCrossSample s = field.EvaluateAll(q);
                float tubes = MathF.Min(s.HotTube, s.ColdTube);
                float func = JointsAndFasteners.FunctionalSolidSdf(p, q, tubes);
                float outer = func;
                if (hull != null)
                {
                    var ctx = new HullContext(p, s.HotDuct, s.ColdDuct, hotDuct, coldDuct, func);
                    float h = hull.EvaluateAddedOuterSdf(q, in ctx);
                    float clip = MathF.Max(MathF.Max(MathF.Abs(q.X) - hullX, MathF.Abs(q.Y) - hullY), MathF.Max(q.Z - hullZTop, hullZBot - q.Z));
                    outer = MathF.Min(func, MathF.Max(h, clip));
                }
                float keep = JointsAndFasteners.KeepOutSubtractionSdf(q, p, tubes);
                float ports = XCrossDucts.OpenPortsSdf(p, q, tubes); // bores overshoot ±4 mm → no zero-thickness skin on the ports
                return MathF.Max(MathF.Max(MathF.Max(outer, -keep), -ports), MathF.Max(-s.Hot, -s.Cold));
            }

            // smooth outer shell of part B: same solid, but the duct interiors are fully cleared (no lamellae) — used by the
            // coarse optimisation gate so 1.2 mm lamellae never fall apart into voxel confetti at 1.5 mm voxels
            float ShellB(Vector3 q)
            {
                XCrossSample s = field.EvaluateAll(q);
                float tubes = MathF.Min(s.HotTube, s.ColdTube);
                float func = JointsAndFasteners.FunctionalSolidSdf(p, q, tubes);
                float outer = func;
                if (hull != null)
                {
                    var ctx = new HullContext(p, s.HotDuct, s.ColdDuct, hotDuct, coldDuct, func);
                    float h = hull.EvaluateAddedOuterSdf(q, in ctx);
                    float clip = MathF.Max(MathF.Max(MathF.Abs(q.X) - hullX, MathF.Abs(q.Y) - hullY), MathF.Max(q.Z - hullZTop, hullZBot - q.Z));
                    outer = MathF.Min(func, MathF.Max(h, clip));
                }
                float keep = JointsAndFasteners.KeepOutSubtractionSdf(q, p, tubes);
                float ports = XCrossDucts.OpenPortsSdf(p, q, tubes);
                float sh = MathF.Max(MathF.Max(MathF.Max(outer, -keep), -ports), MathF.Max(-s.HotDuct, -s.ColdDuct));
                // the hot ∩ cold overlap is a self-supporting lamella block in the real part (checked by the exact gate);
                // here it is a solid proxy, otherwise the duct separator above the overlap would hang in the air
                float block = MathF.Max(MathF.Max(s.HotDuct, s.ColdDuct), outer);
                return MathF.Max(MathF.Min(sh, block), MathF.Abs(q.Z) - hc);
            }

            float Full(Vector3 q) => MathF.Min(FullNoPins(q), JointsAndFasteners.PinsSolidSdf(p, q));
            float A(Vector3 q) => MathF.Max(FullNoPins(q), hc - q.Z);
            float B(Vector3 q) => MathF.Min(MathF.Max(FullNoPins(q), MathF.Abs(q.Z) - hc), JointsAndFasteners.PinsSolidSdf(p, q));
            float C(Vector3 q) => MathF.Max(FullNoPins(q), q.Z + hc);

            float fanX = p.PortAxisOffsetXMm + 0.5f * p.FanFrameSizeMm;
            float bx = MathF.Max(fanX, MathF.Max(p.FlangeHalfXMm, hullX)) + 2f;
            float by = MathF.Max(hullY, MathF.Max(p.FlangeHalfYMm, 0.5f * p.FanFrameSizeMm)) + 2f;
            var bmin = new Vector3(-bx, -by, -zBot - 1f);
            var bmax = new Vector3(bx, by, zTop + 1f);

            return new XCrossAssemblySdfs
            {
                Params = p,
                Field = field,
                HullName = hull?.Name ?? "none",
                Hot = q => field.EvaluateAll(q).Hot,
                Cold = q => field.EvaluateAll(q).Cold,
                FunctionalSolid = q => JointsAndFasteners.FunctionalSolidSdf(p, q),
                KeepOut = q => JointsAndFasteners.KeepOutSubtractionSdf(q, p),
                FullSolid = Full,
                PartA_Head = A,
                PartB_Core = B,
                PartC_Foot = C,
                PartB_OuterShell = ShellB,
                PartA_Print = q => A(new Vector3(q.X, -q.Y, zTop - q.Z)),
                PartB_Print = q => B(new Vector3(q.X, q.Y, q.Z - hc)),
                PartC_Print = q => C(new Vector3(q.X, -q.Y, -hc - q.Z)),
                BoundsMin = bmin,
                BoundsMax = bmax,
                PrintBoundsA = (new Vector3(-bx, -by, -1f), new Vector3(bx, by, p.HeadHeightMm + 1f)),
                PrintBoundsB = (new Vector3(-bx, -by, -1f), new Vector3(bx, by, p.CoreHeightMm + JointsAndFasteners.PinHeightMm + 1f)),
                PrintBoundsC = (new Vector3(-bx, -by, -1f), new Vector3(bx, by, p.FootHeightMm + 1f))
            };
        }
    }
}
