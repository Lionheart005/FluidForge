using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FluidForge.Solvers.Fem
{
    public sealed class FemSolveException : Exception
    {
        public FemSolveException(string message, string reasonCode) : base(message)
        {
            ReasonCode = reasonCode;
        }

        public string ReasonCode { get; }
    }

    public sealed class FemParseResult
    {
        public Dictionary<int, (double Ux, double Uy, double Uz)> DisplacementsMm { get; init; } = new();
        public Dictionary<int, double> NodalVonMisesMPa { get; init; } = new();

        /// <summary>Nodal stress tensor (Sxx, Syy, Szz, Sxy, Syz, Szx) in MPa as written by CalculiX (extrapolated, averaged).</summary>
        public Dictionary<int, double[]> NodalStressMPa { get; init; } = new();

        /// <summary>Nodal maximum principal stress σ_1 (MPa, Rankine tension criterion).</summary>
        public Dictionary<int, double> NodalMaxPrincipalMPa { get; init; } = new();

        /// <summary>Nodal minimum principal stress σ_3 (MPa, maximum compression).</summary>
        public Dictionary<int, double> NodalMinPrincipalMPa { get; init; } = new();

        /// <summary>Nodal normal stress along the normalized build direction b^T · σ · b (MPa, interlayer tension/compression).</summary>
        public Dictionary<int, double> NodalBuildDirStressMPa { get; init; } = new();

        /// <summary>Peak von Mises over all nodes (no exclusion at all).</summary>
        public double MaxVonMisesRawMPa { get; init; }

        /// <summary>
        /// Conservative peak used by gates and the safety factor: all nodes except automatically detected,
        /// non-converging stress singularities (VerificationFine convergence check). Explicit exclusions never apply.
        /// </summary>
        public double MaxVonMisesMPa { get; set; }

        /// <summary>Peak outside explicit exclusions (<c>ExcludeFromStressEval</c> zones, <c>ClampExclusionRadiusMm</c>) and singularities.</summary>
        public double MaxVonMisesEvalMPa { get; set; }

        /// <summary>
        /// Opt-in peak von Mises stress evaluated directly at Gauss integration points from CalculiX <c>.dat</c>
        /// (<c>*EL PRINT, ELSET=EALL</c> <c>S</c>), without element-to-node extrapolation (excluding elements touching
        /// explicit exclusion zones when active). Null when <see cref="FemOptions.OutputIntegrationPointStress"/> is false.
        /// </summary>
        public double? MaxVonMisesIpMPa { get; set; }

        /// <summary>Maximum principal stress max(σ_1) over evaluated (non-excluded) nodes in MPa.</summary>
        public double MaxPrincipalStressMPa { get; set; }

        /// <summary>Minimum principal stress min(σ_3) over evaluated (non-excluded) nodes in MPa.</summary>
        public double MinPrincipalStressMPa { get; set; }

        /// <summary>Maximum build-direction normal stress max(b^T · σ · b) over evaluated (non-excluded) nodes in MPa.</summary>
        public double MaxBuildDirStressMPa { get; set; }

        /// <summary>Interlayer safety factor YieldStrengthZMPa / max(MaxBuildDirStressMPa, 1e-6) when YieldStrengthZMPa is configured; otherwise null.</summary>
        public double? MinInterlayerSafetyFactor { get; set; }

        /// <summary>Volume-weighted 99th percentile of the nodal von Mises stress.</summary>
        public double VonMisesP99MPa { get; init; }

        /// <summary>Volume-normalised p-mean aggregate (Σ w σ^p / Σ w)^(1/p) (Le et al. 2010; Holmberg et al. 2013).</summary>
        public double VonMisesPNormMPa { get; init; }

        public double MaxDisplacementMm { get; init; }

        /// <summary>Strain energy U in J (= 1/2 fᵀu). Deprecated name kept for compatibility; see <see cref="StrainEnergyJ"/>.</summary>
        public double ComplianceJ { get; init; }

        /// <summary>Strain energy U = 1/2 fᵀu in J.</summary>
        public double StrainEnergyJ => ComplianceJ;

        /// <summary>Compliance fᵀu = 2U in N·mm (same definition as the SIMP optimizer's compliance).</summary>
        public double ComplianceNmm => 2.0 * ComplianceJ * 1e3;

        public double MassKg { get; init; }
        public double MinSafetyFactor { get; set; }
        public double? DatTotalVolumeMm3 { get; init; }
        public double? DatTotalEnergyNmm { get; init; }

        /// <summary>Σ reaction (internal) force over the union of all support nodes, global axes, from <c>*NODE PRINT RF</c>.</summary>
        public double[]? SupportReactionN { get; init; }

        public int ExcludedStressNodeCount { get; set; }

        /// <summary>Volume fraction of the part excluded from the evaluated peak (explicit exclusions + singularities).</summary>
        public double ExcludedStressVolumeFraction { get; set; }

        /// <summary>Lumped nodal volume weights (mm³) used for volume-weighted statistics.</summary>
        public Dictionary<int, double> NodalVolumeMm3 { get; init; } = new();

        /// <summary>Nodes excluded explicitly (zones / clamp radius).</summary>
        public HashSet<int> ExplicitlyExcludedNodes { get; init; } = new();

        /// <summary>Nodes excluded as detected stress singularities (plus one element layer).</summary>
        public HashSet<int> SingularExcludedNodes { get; set; } = new();

        /// <summary>Motion of the reference points of all Moment / RemoteForce loads of this load case.</summary>
        public IReadOnlyList<FemReferenceMotion> ReferenceMotions { get; init; } = Array.Empty<FemReferenceMotion>();

        /// <summary>
        /// Worst-case envelope over several load cases: every scalar metric is the worst value over all cases; nodal
        /// fields, exclusions and reactions are those of the governing load case.
        /// </summary>
        public static FemParseResult Envelope(FemParseResult governing, IReadOnlyList<FemParseResult> all) => new()
        {
            DisplacementsMm = governing.DisplacementsMm,
            NodalVonMisesMPa = governing.NodalVonMisesMPa,
            NodalStressMPa = governing.NodalStressMPa,
            NodalMaxPrincipalMPa = governing.NodalMaxPrincipalMPa,
            NodalMinPrincipalMPa = governing.NodalMinPrincipalMPa,
            NodalBuildDirStressMPa = governing.NodalBuildDirStressMPa,
            NodalVolumeMm3 = governing.NodalVolumeMm3,
            ExplicitlyExcludedNodes = governing.ExplicitlyExcludedNodes,
            SingularExcludedNodes = governing.SingularExcludedNodes,
            ExcludedStressNodeCount = governing.ExcludedStressNodeCount,
            SupportReactionN = governing.SupportReactionN,
            ReferenceMotions = governing.ReferenceMotions,
            DatTotalEnergyNmm = governing.DatTotalEnergyNmm,
            DatTotalVolumeMm3 = governing.DatTotalVolumeMm3,
            MassKg = governing.MassKg,
            MaxVonMisesRawMPa = all.Max(p => p.MaxVonMisesRawMPa),
            MaxVonMisesMPa = all.Max(p => p.MaxVonMisesMPa),
            MaxVonMisesEvalMPa = all.Max(p => p.MaxVonMisesEvalMPa),
            MaxVonMisesIpMPa = all.Any(p => p.MaxVonMisesIpMPa.HasValue)
                ? all.Where(p => p.MaxVonMisesIpMPa.HasValue).Max(p => p.MaxVonMisesIpMPa!.Value)
                : null,
            MaxPrincipalStressMPa = all.Max(p => p.MaxPrincipalStressMPa),
            MinPrincipalStressMPa = all.Min(p => p.MinPrincipalStressMPa),
            MaxBuildDirStressMPa = all.Max(p => p.MaxBuildDirStressMPa),
            MinInterlayerSafetyFactor = all.All(p => p.MinInterlayerSafetyFactor.HasValue)
                ? all.Min(p => p.MinInterlayerSafetyFactor!.Value)
                : null,
            VonMisesP99MPa = all.Max(p => p.VonMisesP99MPa),
            VonMisesPNormMPa = all.Max(p => p.VonMisesPNormMPa),
            MaxDisplacementMm = all.Max(p => p.MaxDisplacementMm),
            ComplianceJ = all.Max(p => p.ComplianceJ),
            MinSafetyFactor = all.Min(p => p.MinSafetyFactor),
            ExcludedStressVolumeFraction = all.Max(p => p.ExcludedStressVolumeFraction)
        };
    }

    /// <summary>
    /// Parses CalculiX ASCII <c>.frd</c> (DISP, STRESS) and <c>.dat</c> (ELSE, EVOL totals) outputs,
    /// computes von Mises stresses, clamp/singular-zone exclusions, P99, compliance, mass,
    /// safety factor, and enforces hard physical sanity gates (NaN/Inf, RigidBody).
    /// Every <c>*STEP</c> of the deck is one load case.
    /// </summary>
    public static class CalculixResultParser
    {
        /// <summary>Parses the result of a single load case.</summary>
        public static FemParseResult Parse(
            string frdPath,
            string? datPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyList<FemTetElement>? elements = null)
        {
            IReadOnlyList<FemParseResult> results = ParseLoadCases(frdPath, datPath, nodes, options, meta, elements);
            return results.Count == 1
                ? results[0]
                : throw new InvalidOperationException($"The result has {results.Count} load cases; use {nameof(ParseLoadCases)}.");
        }

        /// <summary>Parses one result per effective load case, in the order of the <c>*STEP</c> blocks.</summary>
        public static IReadOnlyList<FemParseResult> ParseLoadCases(
            string frdPath,
            string? datPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyList<FemTetElement>? elements = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(frdPath);
            ArgumentNullException.ThrowIfNull(nodes);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(meta);

            if (!File.Exists(frdPath))
            {
                throw new FemSolveException($"CalculiX result file not found: '{frdPath}'.", "FemMissingFrd");
            }

            IReadOnlyList<FemLoadCaseSpec> loadCases = options.GetEffectiveLoadCases();
            int maxMeshNodeId = nodes.Count > 0 ? nodes.Keys.Max() : int.MaxValue;
            List<FrdStep> steps = ParseFrd(frdPath, maxMeshNodeId);
            if (steps.Count == 0 || steps.Exists(s => s.Displacements.Count == 0))
            {
                throw new FemSolveException($"No DISP records found in '{frdPath}'.", "FemEmptyFrd");
            }

            bool hasDat = !string.IsNullOrWhiteSpace(datPath) && File.Exists(datPath);
            List<List<string>> datSteps = hasDat ? SplitDatSteps(File.ReadLines(datPath!)) : new List<List<string>>();
            if (steps.Count != loadCases.Count || (hasDat && datSteps.Count != loadCases.Count))
            {
                throw new FemSolveException(
                    $"CalculiX results are incomplete: {loadCases.Count} load case(s) expected, found {steps.Count} step(s) in the .frd"
                    + (hasDat ? $" and {datSteps.Count} in the .dat file." : "."),
                    "FemIncompleteResults");
            }

            // Lumped nodal volume weights: each element's volume split equally over its nodes
            Dictionary<int, double> nodalVolume = ComputeNodalVolumes(nodes, elements);
            string?[] supportSets = CalculixDeckGenerator.ResolveSupportSetNames(options, meta);
            List<FemDistributingCoupling> couplings = FemDistributingCoupling.Resolve(options, meta);

            return loadCases
                .Select((loadCase, k) => EvaluateStep(
                    steps[k], hasDat ? datSteps[k] : null, supportSets[k] ?? GmshFemMesher.SupportNodeSetName,
                    loadCase, couplings, nodalVolume, nodes, options, meta, elements))
                .ToList();
        }

        private static FemParseResult EvaluateStep(
            FrdStep step,
            IReadOnlyList<string>? datLines,
            string supportSetName,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<FemDistributingCoupling> couplings,
            Dictionary<int, double> nodalVolume,
            IReadOnlyDictionary<int, FemNode> nodes,
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyList<FemTetElement>? elements)
        {
            Dictionary<int, (double Ux, double Uy, double Uz)> displacements = step.Displacements;
            Dictionary<int, double> vonMisesByNode = step.VonMises;
            Dictionary<int, double[]> stressByNode = step.Stress;

            // NaN / Inf gate & max displacement
            double maxDispMm = 0.0;
            foreach (var kvp in displacements)
            {
                var (ux, uy, uz) = kvp.Value;
                if (!double.IsFinite(ux) || !double.IsFinite(uy) || !double.IsFinite(uz))
                {
                    throw new FemSolveException(
                        $"Non-finite displacement detected at node {kvp.Key}.",
                        "FemNonFiniteResult");
                }
                double mag = Math.Sqrt(ux * ux + uy * uy + uz * uz);
                if (mag > maxDispMm)
                    maxDispMm = mag;
            }

            // Last-resort sanity bound (mechanisms are primarily caught by the equilibrium/energy gates in CalculixSolver)
            double rigidLimit = options.RigidBodyDisplacementMultiplier * meta.BBoxDiagonalMm;
            if (meta.BBoxDiagonalMm > 0.0 && options.RigidBodyDisplacementMultiplier > 0.0 && maxDispMm > rigidLimit)
            {
                throw new FemSolveException(
                    $"Rigid-body motion detected: max displacement {maxDispMm:G6} mm exceeds {options.RigidBodyDisplacementMultiplier:G3}x bbox diagonal ({rigidLimit:G6} mm).",
                    "FemRigidBody");
            }

            // Stress NaN/Inf gate & raw max
            double maxVmRaw = 0.0;
            foreach (var kvp in vonMisesByNode)
            {
                if (!double.IsFinite(kvp.Value))
                {
                    throw new FemSolveException(
                        $"Non-finite von Mises stress detected at node {kvp.Key}.",
                        "FemNonFiniteResult");
                }
                if (kvp.Value > maxVmRaw)
                    maxVmRaw = kvp.Value;
            }

            // Explicit exclusions (ExcludeFromStressEval zones + optional ClampExclusionRadiusMm in mm)
            HashSet<int> excludedNodes = BuildExcludedStressNodes(nodes, loadCase, options, meta);

            double maxEval = 0.0;
            foreach (var kvp in vonMisesByNode)
            {
                if (!excludedNodes.Contains(kvp.Key) && kvp.Value > maxEval)
                    maxEval = kvp.Value;
            }
            if (excludedNodes.Count > 0 && excludedNodes.Count >= vonMisesByNode.Count)
                maxEval = maxVmRaw;

            double totalW = 0.0, excludedW = 0.0;
            var weighted = new List<(double Value, double Weight)>(vonMisesByNode.Count);
            foreach (var kvp in vonMisesByNode)
            {
                double w = nodalVolume.Count > 0 ? nodalVolume.GetValueOrDefault(kvp.Key) : 1.0;
                totalW += w;
                if (excludedNodes.Contains(kvp.Key)) excludedW += w;
                weighted.Add((kvp.Value, w));
            }
            double vmP99 = WeightedPercentile(weighted, 0.99);
            double pNorm = PMean(weighted, options.StressPNormExponent, maxVmRaw);

            // Parse .dat for total internal energy (N·mm), total volume (mm³), support reactions, and opt-in IP stress
            (double? datEnergyNmm, double? datVolumeMm3) = datLines != null ? ParseDatTotals(datLines) : (null, null);
            double[]? reaction = datLines != null ? ParseDatTotalForce(datLines, supportSetName) : null;
            HashSet<int>? excludedElements = null;
            if (excludedNodes.Count > 0 && elements is { Count: > 0 })
            {
                excludedElements = new HashSet<int>();
                foreach (FemTetElement el in elements)
                {
                    foreach (int nid in el.Nodes)
                    {
                        if (excludedNodes.Contains(nid))
                        {
                            excludedElements.Add(el.Id);
                            break;
                        }
                    }
                }
            }
            double? maxVmIp = datLines != null ? ParseDatIntegrationPointMaxVonMises(datLines, excludedElements) : null;

            double complianceJ;
            if (datEnergyNmm.HasValue && double.IsFinite(datEnergyNmm.Value))
            {
                complianceJ = datEnergyNmm.Value * 1e-3; // N·mm (mJ) -> J
            }
            else
            {
                Dictionary<int, double[]> loads = FemPhysicsGates.AssembleNodalLoads(
                    options, loadCase, meta, nodes, elements ?? Array.Empty<FemTetElement>(), out _);
                complianceJ = 0.5 * FemPhysicsGates.ComputeExternalWork(loads, displacements) * 1e-3;
            }

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double volumeMm3 = datVolumeMm3.HasValue && datVolumeMm3.Value > 0.0
                ? datVolumeMm3.Value
                : meta.TotalVolumeMm3;
            double massKg = volumeMm3 * mat.DensityKgM3 * 1e-9;
            double minSafetyFactor = mat.YieldStrengthMPa / Math.Max(maxVmRaw, 1e-6);

            // Per-node principal stresses (3x3 symmetric eigensolver) and build-direction normal stress b^T * sigma * b
            var nodalMaxPrincipal = new Dictionary<int, double>(stressByNode.Count);
            var nodalMinPrincipal = new Dictionary<int, double>(stressByNode.Count);
            var nodalBuildDirStress = new Dictionary<int, double>(stressByNode.Count);
            foreach (var kvp in stressByNode)
            {
                double[] s = kvp.Value;
                for (int c = 0; c < 6; c++)
                {
                    if (!double.IsFinite(s[c]))
                    {
                        throw new FemSolveException(
                            $"Non-finite stress tensor component detected at node {kvp.Key}.",
                            "FemNonFiniteResult");
                    }
                }
                (double s1, _, double s3) = ComputePrincipalStresses(s[0], s[1], s[2], s[3], s[4], s[5]);
                double sb = ComputeBuildDirStress(s[0], s[1], s[2], s[3], s[4], s[5], mat.BuildDirection);
                nodalMaxPrincipal[kvp.Key] = s1;
                nodalMinPrincipal[kvp.Key] = s3;
                nodalBuildDirStress[kvp.Key] = sb;
            }

            (double maxPrincipal, double minPrincipal, double maxBuildDir) = ComputeEvaluatedPrincipalAndBuildDirExtremes(
                nodalMaxPrincipal, nodalMinPrincipal, nodalBuildDirStress, excludedNodes, singularExcluded: null);
            double? minInterlayerSf = ComputeInterlayerSafetyFactor(mat.YieldStrengthZMPa, maxBuildDir);

            return new FemParseResult
            {
                DisplacementsMm = displacements,
                NodalVonMisesMPa = vonMisesByNode,
                NodalStressMPa = stressByNode,
                NodalMaxPrincipalMPa = nodalMaxPrincipal,
                NodalMinPrincipalMPa = nodalMinPrincipal,
                NodalBuildDirStressMPa = nodalBuildDirStress,
                MaxVonMisesRawMPa = maxVmRaw,
                MaxVonMisesMPa = maxVmRaw,
                MaxVonMisesEvalMPa = maxEval,
                MaxVonMisesIpMPa = maxVmIp,
                MaxPrincipalStressMPa = maxPrincipal,
                MinPrincipalStressMPa = minPrincipal,
                MaxBuildDirStressMPa = maxBuildDir,
                MinInterlayerSafetyFactor = minInterlayerSf,
                VonMisesP99MPa = vmP99,
                VonMisesPNormMPa = pNorm,
                MaxDisplacementMm = maxDispMm,
                ComplianceJ = complianceJ,
                MassKg = massKg,
                MinSafetyFactor = minSafetyFactor,
                DatTotalVolumeMm3 = datVolumeMm3,
                DatTotalEnergyNmm = datEnergyNmm,
                SupportReactionN = reaction,
                ExcludedStressNodeCount = excludedNodes.Count,
                ExcludedStressVolumeFraction = totalW > 0 ? excludedW / totalW : 0.0,
                NodalVolumeMm3 = nodalVolume,
                ExplicitlyExcludedNodes = excludedNodes,
                ReferenceMotions = couplings
                    .Where(c => c.Loads.Exists(l => l.LoadCase == loadCase.Name))
                    .Select(c =>
                    {
                        (double[] u, double[] theta) = new FemCouplingDistribution(c.Zone, c.ReferencePointMm, meta.ZoneForceWeights[c.Zone], nodes).Motion(displacements);
                        return new FemReferenceMotion(c.RefNodeId, c.Zone, c.ReferencePointMm, u, theta);
                    })
                    .ToList()
            };
        }

        internal static Dictionary<int, double> ComputeNodalVolumes(IReadOnlyDictionary<int, FemNode> nodes, IReadOnlyList<FemTetElement>? elements)
        {
            var result = new Dictionary<int, double>();
            if (elements == null) return result;
            foreach (FemTetElement el in elements)
            {
                double v = Math.Abs(GmshFemMesher.ComputeSignedTetVolume(nodes, el.Nodes));
                double share = v / el.Nodes.Length;
                foreach (int n in el.Nodes)
                    result[n] = result.GetValueOrDefault(n) + share;
            }
            return result;
        }

        internal static double WeightedPercentile(List<(double Value, double Weight)> samples, double p)
        {
            if (samples.Count == 0) return 0.0;
            var sorted = samples.OrderBy(s => s.Value).ToList();
            double total = sorted.Sum(s => s.Weight);
            if (total <= 0.0) return sorted[^1].Value;
            double target = p * total, acc = 0.0;
            foreach (var s in sorted)
            {
                acc += s.Weight;
                if (acc >= target) return s.Value;
            }
            return sorted[^1].Value;
        }

        internal static double PMean(List<(double Value, double Weight)> samples, double p, double max)
        {
            if (samples.Count == 0 || max <= 0.0) return 0.0;
            double num = 0.0, den = 0.0;
            foreach (var (v, w) in samples)
            {
                num += w * Math.Pow(v / max, p);
                den += w;
            }
            return den > 0 ? max * Math.Pow(num / den, 1.0 / p) : 0.0;
        }

        /// <summary>Reads the <c>total force (fx,fy,fz) for set NAME</c> block written by <c>*NODE PRINT ..., TOTALS=ONLY</c>.</summary>
        internal static double[]? ParseDatTotalForce(string datPath, string setName)
            => ParseDatTotalForce(File.ReadLines(datPath), setName);

        internal static double[]? ParseDatTotalForce(IEnumerable<string> datLines, string setName)
        {
            bool pending = false;
            foreach (string raw in datLines)
            {
                string t = raw.Trim();
                if (t.Length == 0) continue;
                if (t.StartsWith("total force", StringComparison.OrdinalIgnoreCase))
                {
                    pending = t.Contains(" " + setName + " ", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (pending)
                {
                    string[] parts = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3
                        && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double fx)
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double fy)
                        && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double fz))
                    {
                        return new[] { fx, fy, fz };
                    }
                    pending = false;
                }
            }
            return null;
        }

        /// <summary>Nodal fields of one <c>*STEP</c> of the <c>.frd</c> file.</summary>
        private sealed class FrdStep
        {
            public Dictionary<int, (double Ux, double Uy, double Uz)> Displacements { get; } = new();
            public Dictionary<int, double> VonMises { get; } = new();
            public Dictionary<int, double[]> Stress { get; } = new();
        }

        /// <summary>
        /// Splits the lines of a <c>.dat</c> file at the <c>S T E P  n</c> headers (one block per step; later increments
        /// of the same step stay in its block). A file without headers is a single block.
        /// </summary>
        private static List<List<string>> SplitDatSteps(IEnumerable<string> lines)
        {
            var steps = new List<List<string>> { new() };
            string? current = null;
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("S T E P", StringComparison.Ordinal))
                {
                    if (current != null && current != trimmed)
                        steps.Add(new List<string>());
                    current = trimmed;
                    continue;
                }
                steps[^1].Add(line);
            }
            return steps;
        }

        /// <summary>Step number of a <c>1PSTEP</c> record (counter, increment, step), or null for any other line.</summary>
        private static int? ParseFrdStepNumber(string line)
        {
            int tag = line.IndexOf("1PSTEP", StringComparison.Ordinal);
            if (tag < 0) return null;
            string[] parts = line[(tag + 6)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int step) ? step : null;
        }

        /// <summary>
        /// Reads DISP and STRESS of every step. A new step starts with a DISP block of another step number (or, in files
        /// without <c>1PSTEP</c> records, with every further DISP block). Synthetic nodes above
        /// <paramref name="maxMeshNodeId"/> (reference nodes of couplings) are not part of the mesh and are skipped.
        /// </summary>
        private static List<FrdStep> ParseFrd(string frdPath, int maxMeshNodeId)
        {
            var steps = new List<FrdStep>();
            int? stepNumber = null;
            int? currentNumber = null;
            string activeBlock = string.Empty;

            foreach (string line in File.ReadLines(frdPath))
            {
                if (line.Length < 3)
                    continue;

                if (line.StartsWith("    1P", StringComparison.Ordinal))
                {
                    stepNumber = ParseFrdStepNumber(line) ?? stepNumber;
                    continue;
                }

                if (line.StartsWith(" -4", StringComparison.Ordinal))
                {
                    if (line.Contains("DISP", StringComparison.OrdinalIgnoreCase))
                    {
                        activeBlock = "DISP";
                        if (steps.Count == 0 || stepNumber == null || stepNumber != currentNumber)
                            steps.Add(new FrdStep());
                        currentNumber = stepNumber;
                    }
                    else if (line.Contains("STRESS", StringComparison.OrdinalIgnoreCase))
                        activeBlock = "STRESS";
                    else
                        activeBlock = string.Empty;
                    continue;
                }

                if (line.StartsWith(" -3", StringComparison.Ordinal))
                {
                    activeBlock = string.Empty;
                    continue;
                }

                if (!line.StartsWith(" -1", StringComparison.Ordinal) || activeBlock.Length == 0)
                    continue;

                if (steps.Count == 0)
                    continue;
                FrdStep step = steps[^1];

                if (activeBlock == "DISP")
                {
                    if (TryParseFrdDataLine(line, 3, out int nodeId, out double[] vals) && nodeId <= maxMeshNodeId)
                    {
                        step.Displacements[nodeId] = (vals[0], vals[1], vals[2]);
                    }
                }
                else if (activeBlock == "STRESS")
                {
                    if (TryParseFrdDataLine(line, 6, out int nodeId, out double[] s) && nodeId <= maxMeshNodeId)
                    {
                        double vm = ComputeVonMises(s[0], s[1], s[2], s[3], s[4], s[5]);
                        step.VonMises[nodeId] = vm;
                        step.Stress[nodeId] = s;
                    }
                }
            }
            return steps;
        }

        private static bool TryParseFrdDataLine(string line, int expectedCount, out int nodeId, out double[] values)
        {
            nodeId = 0;
            values = new double[expectedCount];

            // CalculiX standard fixed-width FRD format:
            // cols 0..3: " -1"
            // cols 3..13: nodeId (10 chars)
            // cols 13 + k*12 .. +12: value k (12 chars, e.g. " 1.23456E+00" or "-1.23456E+00")
            int requiredLen = 13 + expectedCount * 12;
            if (line.Length >= requiredLen
                && int.TryParse(line.AsSpan(3, 10).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fixedId))
            {
                bool allOk = true;
                for (int k = 0; k < expectedCount; k++)
                {
                    ReadOnlySpan<char> slice = line.AsSpan(13 + k * 12, 12).Trim();
                    if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                    {
                        allOk = false;
                        break;
                    }
                    values[k] = v;
                }
                if (allOk)
                {
                    nodeId = fixedId;
                    return true;
                }
            }

            // Fallback: whitespace-separated (useful for compact synthetic test files)
            string[] parts = line.Substring(3).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 + expectedCount
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wsId))
            {
                for (int k = 0; k < expectedCount; k++)
                {
                    if (!double.TryParse(parts[1 + k], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        return false;
                    values[k] = v;
                }
                nodeId = wsId;
                return true;
            }

            return false;
        }

        internal static double ComputeVonMises(double sxx, double syy, double szz, double sxy, double syz, double szx)
        {
            double d1 = sxx - syy;
            double d2 = syy - szz;
            double d3 = szz - sxx;
            double term = 0.5 * (d1 * d1 + d2 * d2 + d3 * d3) + 3.0 * (sxy * sxy + syz * syz + szx * szx);
            return term > 0.0 ? Math.Sqrt(term) : 0.0;
        }

        /// <summary>
        /// Exact 3x3 real symmetric eigenvalue solver (cyclic Jacobi with scaling) for the 6-component Cauchy stress
        /// tensor <c>(sxx, syy, szz, sxy, syz, szx)</c>. Returns principal stresses sorted descending:
        /// <c>Sigma1 &gt;= Sigma2 &gt;= Sigma3</c>.
        /// </summary>
        internal static (double Sigma1, double Sigma2, double Sigma3) ComputePrincipalStresses(
            double sxx, double syy, double szz, double sxy, double syz, double szx)
        {
            double scale = Math.Max(
                Math.Max(Math.Abs(sxx), Math.Max(Math.Abs(syy), Math.Abs(szz))),
                Math.Max(Math.Abs(sxy), Math.Max(Math.Abs(syz), Math.Abs(szx))));
            if (scale == 0.0)
                return (0.0, 0.0, 0.0);

            double a00 = sxx / scale;
            double a11 = syy / scale;
            double a22 = szz / scale;
            double a01 = sxy / scale;
            double a12 = syz / scale;
            double a02 = szx / scale;

            const double tol = 1e-15;
            for (int sweep = 0; sweep < 50; sweep++)
            {
                if (Math.Abs(a01) + Math.Abs(a02) + Math.Abs(a12) <= tol)
                    break;

                // Rotate (0, 1) with third index r = 2
                if (Math.Abs(a01) > tol)
                {
                    double tau = (a11 - a00) / (2.0 * a01);
                    double t = tau >= 0.0
                        ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                        : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
                    double c = 1.0 / Math.Sqrt(1.0 + t * t);
                    double s = t * c;
                    a00 -= t * a01;
                    a11 += t * a01;
                    a01 = 0.0;
                    double r0 = a02, r1 = a12;
                    a02 = c * r0 - s * r1;
                    a12 = s * r0 + c * r1;
                }

                // Rotate (0, 2) with third index r = 1
                if (Math.Abs(a02) > tol)
                {
                    double tau = (a22 - a00) / (2.0 * a02);
                    double t = tau >= 0.0
                        ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                        : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
                    double c = 1.0 / Math.Sqrt(1.0 + t * t);
                    double s = t * c;
                    a00 -= t * a02;
                    a22 += t * a02;
                    a02 = 0.0;
                    double r0 = a01, r2 = a12;
                    a01 = c * r0 - s * r2;
                    a12 = s * r0 + c * r2;
                }

                // Rotate (1, 2) with third index r = 0
                if (Math.Abs(a12) > tol)
                {
                    double tau = (a22 - a11) / (2.0 * a12);
                    double t = tau >= 0.0
                        ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                        : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
                    double c = 1.0 / Math.Sqrt(1.0 + t * t);
                    double s = t * c;
                    a11 -= t * a12;
                    a22 += t * a12;
                    a12 = 0.0;
                    double r1 = a01, r2 = a02;
                    a01 = c * r1 - s * r2;
                    a02 = s * r1 + c * r2;
                }
            }

            double e1 = a00 * scale;
            double e2 = a11 * scale;
            double e3 = a22 * scale;

            // Sort descending: e1 >= e2 >= e3
            if (e1 < e2) (e1, e2) = (e2, e1);
            if (e2 < e3) (e2, e3) = (e3, e2);
            if (e1 < e2) (e1, e2) = (e2, e1);

            return (e1, e2, e3);
        }

        /// <summary>Normal stress along unit build direction <paramref name="b"/>: <c>b^T · σ · b</c>.</summary>
        internal static double ComputeBuildDirStress(
            double sxx, double syy, double szz, double sxy, double syz, double szx, double[] b)
        {
            double bx = b[0], by = b[1], bz = b[2];
            return bx * bx * sxx
                 + by * by * syy
                 + bz * bz * szz
                 + 2.0 * (bx * by * sxy + by * bz * syz + bz * bx * szx);
        }

        internal static (double MaxPrincipal, double MinPrincipal, double MaxBuildDir) ComputeEvaluatedPrincipalAndBuildDirExtremes(
            IReadOnlyDictionary<int, double> nodalMaxPrincipal,
            IReadOnlyDictionary<int, double> nodalMinPrincipal,
            IReadOnlyDictionary<int, double> nodalBuildDirStress,
            HashSet<int> explicitlyExcluded,
            HashSet<int>? singularExcluded)
        {
            if (nodalMaxPrincipal.Count == 0)
                return (0.0, 0.0, 0.0);

            double maxS1 = double.NegativeInfinity;
            double minS3 = double.PositiveInfinity;
            double maxSb = double.NegativeInfinity;
            int evaluatedCount = 0;

            foreach (var kvp in nodalMaxPrincipal)
            {
                int id = kvp.Key;
                if (explicitlyExcluded.Contains(id) || (singularExcluded != null && singularExcluded.Contains(id)))
                    continue;
                evaluatedCount++;
                if (kvp.Value > maxS1) maxS1 = kvp.Value;
                if (nodalMinPrincipal.TryGetValue(id, out double s3) && s3 < minS3) minS3 = s3;
                if (nodalBuildDirStress.TryGetValue(id, out double sb) && sb > maxSb) maxSb = sb;
            }

            if (evaluatedCount == 0)
            {
                // Fallback to all nodes if exclusions cover the entire mesh (consistent with MaxVonMisesEvalMPa).
                foreach (var kvp in nodalMaxPrincipal)
                {
                    if (kvp.Value > maxS1) maxS1 = kvp.Value;
                    if (nodalMinPrincipal.TryGetValue(kvp.Key, out double s3) && s3 < minS3) minS3 = s3;
                    if (nodalBuildDirStress.TryGetValue(kvp.Key, out double sb) && sb > maxSb) maxSb = sb;
                }
            }

            return (
                double.IsFinite(maxS1) ? maxS1 : 0.0,
                double.IsFinite(minS3) ? minS3 : 0.0,
                double.IsFinite(maxSb) ? maxSb : 0.0);
        }

        internal static double? ComputeInterlayerSafetyFactor(double? yieldStrengthZMPa, double maxBuildDirStressMPa)
        {
            if (yieldStrengthZMPa is not > 0.0)
                return null;
            return yieldStrengthZMPa.Value / Math.Max(maxBuildDirStressMPa, 1e-6);
        }

        private static HashSet<int> BuildExcludedStressNodes(
            IReadOnlyDictionary<int, FemNode> nodes,
            FemLoadCaseSpec loadCase,
            FemOptions options,
            FemMeshMeta meta)
        {
            var excluded = new HashSet<int>(meta.ExcludeFromStressEvalNodes);

            double clampRadius = Math.Max(0.0, options.ClampExclusionRadiusMm);

            if (clampRadius <= 0.0)
                return excluded;

            var clampCoords = new List<FemNode>();
            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
            {
                if (bc.Type is not (FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned))
                    continue;
                if (string.IsNullOrWhiteSpace(bc.Zone))
                    continue;
                if (!meta.ZoneNodes.TryGetValue(bc.Zone, out List<int>? zNodes))
                    continue;

                foreach (int nid in zNodes)
                {
                    excluded.Add(nid);
                    if (nodes.TryGetValue(nid, out FemNode? cn))
                        clampCoords.Add(cn);
                }
            }

            if (clampCoords.Count == 0)
                return excluded;

            // Bounding box pre-filter around clamp points for fast spatial exclusion
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (FemNode c in clampCoords)
            {
                if (c.X < minX) minX = c.X;
                if (c.Y < minY) minY = c.Y;
                if (c.Z < minZ) minZ = c.Z;
                if (c.X > maxX) maxX = c.X;
                if (c.Y > maxY) maxY = c.Y;
                if (c.Z > maxZ) maxZ = c.Z;
            }
            minX -= clampRadius; minY -= clampRadius; minZ -= clampRadius;
            maxX += clampRadius; maxY += clampRadius; maxZ += clampRadius;

            double rSq = clampRadius * clampRadius;
            foreach (FemNode n in nodes.Values)
            {
                if (excluded.Contains(n.Id)) continue;
                if (n.X < minX || n.X > maxX || n.Y < minY || n.Y > maxY || n.Z < minZ || n.Z > maxZ)
                    continue;

                for (int i = 0; i < clampCoords.Count; i++)
                {
                    FemNode c = clampCoords[i];
                    double dx = n.X - c.X, dy = n.Y - c.Y, dz = n.Z - c.Z;
                    if (dx * dx + dy * dy + dz * dz <= rSq)
                    {
                        excluded.Add(n.Id);
                        break;
                    }
                }
            }

            return excluded;
        }

        private static double ComputePercentile(IReadOnlyList<double> sortedValues, double p)
        {
            if (sortedValues.Count == 0) return 0.0;
            if (sortedValues.Count == 1) return sortedValues[0];

            double idx = p * (sortedValues.Count - 1);
            int lo = (int)Math.Floor(idx);
            int hi = (int)Math.Ceiling(idx);
            if (lo == hi) return sortedValues[lo];
            double frac = idx - lo;
            return sortedValues[lo] * (1.0 - frac) + sortedValues[hi] * frac;
        }

        internal static (double? EnergyNmm, double? VolumeMm3) ParseDatTotals(IEnumerable<string> datLines)
        {
            double? energy = null;
            double? volume = null;
            string? pendingHeader = null;

            foreach (string rawLine in datLines)
            {
                string trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                if (trimmed.Contains("total internal energy", StringComparison.OrdinalIgnoreCase))
                {
                    pendingHeader = "ENER";
                    continue;
                }
                if (trimmed.Contains("total volume", StringComparison.OrdinalIgnoreCase))
                {
                    pendingHeader = "EVOL";
                    continue;
                }

                if (pendingHeader != null)
                {
                    string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 1 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        if (pendingHeader == "ENER") energy = val;
                        else if (pendingHeader == "EVOL") volume = val;
                        pendingHeader = null;
                    }
                }
            }

            return (energy, volume);
        }

        /// <summary>
        /// Parses CalculiX <c>.dat</c> integration-point stress blocks written by <c>*EL PRINT, ELSET=EALL</c> (<c>S</c>):
        /// <c>stresses (elem, integ.pnt.,sxx,syy,szz,sxy,sxz,syz)</c>. Returns the peak von Mises stress across all
        /// non-excluded integration points (or all points if exclusions cover every element), or null if no block exists.
        /// </summary>
        internal static double? ParseDatIntegrationPointMaxVonMises(
            IEnumerable<string> datLines,
            HashSet<int>? excludedElements = null)
        {
            bool inStressBlock = false;
            bool foundAnyBlock = false;
            double maxAll = 0.0;
            double maxEval = 0.0;
            int evalCount = 0;

            foreach (string rawLine in datLines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                    continue;

                if (trimmed.StartsWith("stresses", StringComparison.OrdinalIgnoreCase)
                    && trimmed.Contains("integ.pnt", StringComparison.OrdinalIgnoreCase))
                {
                    inStressBlock = true;
                    foundAnyBlock = true;
                    // A later increment in the same step supersedes an earlier one.
                    maxAll = 0.0;
                    maxEval = 0.0;
                    evalCount = 0;
                    continue;
                }

                if (!inStressBlock)
                    continue;

                string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8
                    || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int elemId)
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    inStressBlock = false;
                    continue;
                }

                // Exact CalculiX .dat column order: elem, integ.pnt., sxx, syy, szz, sxy, sxz, syz
                if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sxx)
                    || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double syy)
                    || !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double szz)
                    || !double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double sxy)
                    || !double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double sxz)
                    || !double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double syz))
                {
                    throw new FemSolveException(
                        $"Unparseable integration-point stress value at element {elemId}: '{trimmed}'.",
                        "FemNonFiniteResult");
                }

                if (!double.IsFinite(sxx) || !double.IsFinite(syy) || !double.IsFinite(szz)
                    || !double.IsFinite(sxy) || !double.IsFinite(sxz) || !double.IsFinite(syz))
                {
                    throw new FemSolveException(
                        $"Non-finite integration-point stress detected at element {elemId}.",
                        "FemNonFiniteResult");
                }

                double vm = ComputeVonMises(sxx, syy, szz, sxy, syz, sxz);
                if (vm > maxAll)
                    maxAll = vm;

                if (excludedElements == null || !excludedElements.Contains(elemId))
                {
                    evalCount++;
                    if (vm > maxEval)
                        maxEval = vm;
                }
            }

            if (!foundAnyBlock)
                return null;

            return evalCount > 0 ? maxEval : maxAll;
        }
    }
}
