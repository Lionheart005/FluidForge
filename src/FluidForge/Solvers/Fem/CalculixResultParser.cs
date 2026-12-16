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
        public double MaxVonMisesRawMPa { get; init; }
        public double MaxVonMisesMPa { get; init; }
        public double VonMisesP99MPa { get; init; }
        public double MaxDisplacementMm { get; init; }
        public double ComplianceJ { get; init; }
        public double MassKg { get; init; }
        public double MinSafetyFactor { get; init; }
        public double? DatTotalVolumeMm3 { get; init; }
        public double? DatTotalEnergyNmm { get; init; }
        public int ExcludedStressNodeCount { get; init; }
    }

    /// <summary>
    /// Parses CalculiX ASCII <c>.frd</c> (DISP, STRESS) and <c>.dat</c> (ENER, EVOL) outputs,
    /// computes von Mises stresses, clamp/singular-zone exclusions, P99, compliance, mass,
    /// safety factor, and enforces hard physical sanity gates (NaN/Inf, RigidBody).
    /// </summary>
    public static class CalculixResultParser
    {
        public static FemParseResult Parse(
            string frdPath,
            string? datPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            FemOptions options,
            FemMeshMeta meta)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(frdPath);
            ArgumentNullException.ThrowIfNull(nodes);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(meta);

            if (!File.Exists(frdPath))
            {
                throw new FemSolveException($"CalculiX result file not found: '{frdPath}'.", "FemMissingFrd");
            }

            var displacements = new Dictionary<int, (double Ux, double Uy, double Uz)>();
            var vonMisesByNode = new Dictionary<int, double>();

            ParseFrd(frdPath, displacements, vonMisesByNode);

            if (displacements.Count == 0)
            {
                throw new FemSolveException($"No DISP records found in '{frdPath}'.", "FemEmptyFrd");
            }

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

            // Rigid-body gate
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

            // Build stress-exclusion node set: explicit ExcludeFromStressEval zones + Fixed/Pinned clamp radius
            HashSet<int> excludedNodes = BuildExcludedStressNodes(nodes, options, meta);

            var includedStresses = new List<double>(vonMisesByNode.Count);
            foreach (var kvp in vonMisesByNode)
            {
                if (!excludedNodes.Contains(kvp.Key))
                    includedStresses.Add(kvp.Value);
            }

            // Fallback to all nodes if exclusion radius covered the entire mesh
            if (includedStresses.Count == 0 && vonMisesByNode.Count > 0)
            {
                includedStresses.AddRange(vonMisesByNode.Values);
            }

            includedStresses.Sort();
            double maxVm = includedStresses.Count > 0 ? includedStresses[^1] : 0.0;
            double vmP99 = ComputePercentile(includedStresses, 0.99);

            // Parse .dat for total internal energy (N·mm) and total volume (mm³)
            (double? datEnergyNmm, double? datVolumeMm3) = (!string.IsNullOrWhiteSpace(datPath) && File.Exists(datPath))
                ? ParseDatTotals(datPath)
                : (null, null);

            double complianceJ;
            if (datEnergyNmm.HasValue && double.IsFinite(datEnergyNmm.Value))
            {
                complianceJ = datEnergyNmm.Value * 1e-3; // N·mm (mJ) -> J
            }
            else
            {
                complianceJ = ComputeExternalWorkComplianceJ(options, meta, displacements);
            }

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            double volumeMm3 = datVolumeMm3.HasValue && datVolumeMm3.Value > 0.0
                ? datVolumeMm3.Value
                : meta.TotalVolumeMm3;
            double massKg = volumeMm3 * mat.DensityKgM3 * 1e-9;
            double minSafetyFactor = mat.YieldStrengthMPa / Math.Max(maxVm, 1e-6);

            return new FemParseResult
            {
                DisplacementsMm = displacements,
                NodalVonMisesMPa = vonMisesByNode,
                MaxVonMisesRawMPa = maxVmRaw,
                MaxVonMisesMPa = maxVm,
                VonMisesP99MPa = vmP99,
                MaxDisplacementMm = maxDispMm,
                ComplianceJ = complianceJ,
                MassKg = massKg,
                MinSafetyFactor = minSafetyFactor,
                DatTotalVolumeMm3 = datVolumeMm3,
                DatTotalEnergyNmm = datEnergyNmm,
                ExcludedStressNodeCount = excludedNodes.Count
            };
        }

        private static void ParseFrd(
            string frdPath,
            Dictionary<int, (double Ux, double Uy, double Uz)> displacements,
            Dictionary<int, double> vonMisesByNode)
        {
            string activeBlock = string.Empty;

            foreach (string line in File.ReadLines(frdPath))
            {
                if (line.Length < 3)
                    continue;

                if (line.StartsWith(" -4", StringComparison.Ordinal))
                {
                    if (line.Contains("DISP", StringComparison.OrdinalIgnoreCase))
                        activeBlock = "DISP";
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

                if (activeBlock == "DISP")
                {
                    if (TryParseFrdDataLine(line, 3, out int nodeId, out double[] vals))
                    {
                        displacements[nodeId] = (vals[0], vals[1], vals[2]);
                    }
                }
                else if (activeBlock == "STRESS")
                {
                    if (TryParseFrdDataLine(line, 6, out int nodeId, out double[] s))
                    {
                        double vm = ComputeVonMises(s[0], s[1], s[2], s[3], s[4], s[5]);
                        vonMisesByNode[nodeId] = vm;
                    }
                }
            }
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

        private static HashSet<int> BuildExcludedStressNodes(
            IReadOnlyDictionary<int, FemNode> nodes,
            FemOptions options,
            FemMeshMeta meta)
        {
            var excluded = new HashSet<int>(meta.ExcludeFromStressEvalNodes);

            double clampRadius = options.ClampExclusionRadiusMm > 0.0
                ? options.ClampExclusionRadiusMm
                : options.ClampExclusionMultiplier * meta.EffectiveTargetElementSizeMm;

            if (clampRadius <= 0.0)
                return excluded;

            var clampCoords = new List<FemNode>();
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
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

        internal static (double? EnergyNmm, double? VolumeMm3) ParseDatTotals(string datPath)
        {
            double? energy = null;
            double? volume = null;
            string? pendingHeader = null;

            foreach (string rawLine in File.ReadLines(datPath))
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

        private static double ComputeExternalWorkComplianceJ(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, (double Ux, double Uy, double Uz)> displacements)
        {
            double workNmm = 0.0;
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
            {
                if (bc.Type != FemBoundaryConditionType.TotalForce || bc.ForceN == null || bc.ForceN.Length != 3)
                    continue;
                if (!meta.ZoneForceWeights.TryGetValue(bc.Zone, out Dictionary<int, double>? weights))
                    continue;

                foreach (var kvp in weights)
                {
                    if (!displacements.TryGetValue(kvp.Key, out var u))
                        continue;
                    double w = kvp.Value;
                    workNmm += 0.5 * w * (bc.ForceN[0] * u.Ux + bc.ForceN[1] * u.Uy + bc.ForceN[2] * u.Uz);
                }
            }
            return workNmm * 1e-3;
        }
    }
}
