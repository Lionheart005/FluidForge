using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Parsed quality and topology metrics from <c>checkMesh</c> and <c>snappyHexMesh</c>.
    /// </summary>
    public sealed record OpenFoamMeshQualityReport(
        int Cells,
        int Hexahedra,
        int Prisms,
        int Tetrahedra,
        int Polyhedra,
        float MaxNonOrthogonality,
        float AvgNonOrthogonality,
        float MaxSkewness,
        float MaxAspectRatio,
        float LayerCoveragePercent,
        float AvgLayerThicknessM,
        bool CheckMeshPassed,
        IReadOnlyList<string> FailureReasons)
    {
        /// <summary>checkMesh findings that are accepted but logged (e.g. high-aspect-ratio boundary-layer cells).</summary>
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

        /// <summary>
        /// True when <c>snappyHexMesh</c> stopped refining at <c>maxGlobalCells</c> / <c>maxLocalCells</c>: the mesh is valid but
        /// coarser than requested in some regions.
        /// </summary>
        public bool HitCellBudgetCap { get; init; }

        /// <summary>First log line that reports the cell cap, or null.</summary>
        public string? CellBudgetCapDetail { get; init; }

        /// <summary>
        /// True when the <c>snappyHexMesh</c> log contains a layer summary table (snappy ran with <c>addLayers</c>), even if
        /// no wall patch row could be matched (<see cref="LayerCoveragePercent"/> then stays NaN).
        /// </summary>
        public bool LayerCoverageTableFound { get; init; }
    }

    /// <summary>
    /// Result of evaluating hard quality gates against <see cref="OpenFoamOptions"/>.
    /// </summary>
    /// <param name="Passed">True if no hard gate was violated.</param>
    /// <param name="Violations">Hard-gate violations (the mesh stage fails).</param>
    /// <param name="Warnings">Non-fatal findings that are logged (e.g. layer coverage below 95 %).</param>
    /// <param name="ReasonCodes">Machine-readable codes of the violations (e.g. <c>LayerCoverage</c>).</param>
    public sealed record OpenFoamMeshGateResult(
        bool Passed,
        IReadOnlyList<string> Violations,
        IReadOnlyList<string>? Warnings = null,
        IReadOnlyList<string>? ReasonCodes = null);

    /// <summary>
    /// Parses <c>checkMesh</c> and <c>snappyHexMesh</c> stdout/logs and enforces hard quality gates
    /// (checkMesh pass, non-orthogonality, skewness, and boundary-layer collapse).
    /// </summary>
    public static class OpenFoamMeshQualityParser
    {
        /// <summary>Reason code of a layer-coverage gate violation.</summary>
        public const string LayerCoverageReasonCode = "LayerCoverage";

        /// <summary>Wall layer coverage (percent of faces) below which <c>LayerCoverageGate = Fail</c> fails the mesh stage.</summary>
        public const float LayerCoverageFailBelowPercent = 85f;

        /// <summary>Wall layer coverage (percent of faces) below which a warning is logged.</summary>
        public const float LayerCoverageWarnBelowPercent = 95f;

        private static readonly Regex CellsRegex = new(@"^\s*cells:\s+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex HexRegex = new(@"^\s*hexahedra:\s+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex PrismRegex = new(@"^\s*prisms:\s+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex TetRegex = new(@"^\s*tetrahedra:\s+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex PolyRegex = new(@"^\s*polyhedra:\s+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex NonOrthoRegex = new(
            @"Mesh non-orthogonality Max:\s*([0-9eE+\-.]+)\s+average:\s*([0-9eE+\-.]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SkewnessRegex = new(
            @"Max skewness\s*=\s*([0-9eE+\-.]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AspectRatioRegex = new(
            @"Max aspect ratio\s*=\s*([0-9eE+\-.]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // checkMesh error line of the aspect-ratio check (OpenFOAM threshold 1000)
        private static readonly Regex HighAspectRegex = new(
            @"\*\*\*\s*High aspect ratio cells found",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex FailedChecksRegex = new(
            @"Failed\s+(\d+)\s+mesh\s+checks",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Matches snappyHexMesh layer summary table rows (5 columns or ESI v2506 6 columns with target), e.g.:
        //   wall            1234    5.0       0.00123       87.5
        //   wall            3075    2         1.98          0.00111       97.3
        private static readonly Regex LayerSummaryRowRegex = new(
            @"^\s*(?<patch>[A-Za-z0-9_.\-]+)\s+(?<faces>\d+)\s+(?:(?<target>[0-9eE+\-.]+)\s+)?(?<layers>[0-9eE+\-.]+)\s+(?<thick>[0-9eE+\-.]+)\s+(?<pct>[0-9eE+\-.]+)\s*%?\s*$",
            RegexOptions.Multiline | RegexOptions.Compiled);

        // Header of the snappyHexMesh layer summary table ("patch  faces  layers  overall thickness").
        private static readonly Regex LayerTableHeaderRegex = new(
            @"^\s*patch\s+faces\s+layers\b",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Messages of snappyHexMesh when refinement stops at maxGlobalCells / maxLocalCells. A plain mention of the keyword
        // (dictionary echo) and the normal "Stopping refining since too few cells selected" must not match.
        private static readonly Regex CellBudgetCapRegex = new(
            @"^.*(?:stopp\w*\s+refin\w*\b.*\btoo\s+many\s+cells"
            + @"|\b(?:exceed(?:s|ed|ing)?|reach(?:es|ed|ing)?|hit(?:s|ting)?)\s+(?:the\s+)?max(?:Global|Local)Cells"
            + @"|\bmax(?:Global|Local)Cells\b.*\b(?:exceeded|reached)\b"
            + @"|\breached\s+refinement\s+limit"
            + @"|\bmarked\s+for\s+refinement\s+since\s+reached\s+limit).*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>
        /// Parses combined <c>checkMesh</c> and optional <c>snappyHexMesh</c> logs into a structured report.
        /// </summary>
        public static OpenFoamMeshQualityReport Parse(
            string? checkMeshLog,
            string? snappyLog = null,
            string wallPatchName = "wall")
            => Parse(checkMeshLog, snappyLog, new[] { string.IsNullOrWhiteSpace(wallPatchName) ? "wall" : wallPatchName });

        /// <summary>
        /// Parses combined <c>checkMesh</c> and optional <c>snappyHexMesh</c> logs; the layer coverage is the face-weighted
        /// mean over all <paramref name="wallPatchNames"/> found in the snappy layer table.
        /// </summary>
        public static OpenFoamMeshQualityReport Parse(
            string? checkMeshLog,
            string? snappyLog,
            IReadOnlyCollection<string> wallPatchNames)
        {
            string cm = checkMeshLog ?? string.Empty;
            string sn = snappyLog ?? string.Empty;

            int cells = ParseInt(CellsRegex, cm);
            int hex = ParseInt(HexRegex, cm);
            int prism = ParseInt(PrismRegex, cm);
            int tet = ParseInt(TetRegex, cm);
            int poly = ParseInt(PolyRegex, cm);

            float maxNonOrtho = float.NaN;
            float avgNonOrtho = float.NaN;
            Match nonOrthoMatch = NonOrthoRegex.Match(cm);
            if (nonOrthoMatch.Success)
            {
                maxNonOrtho = ParseFloat(nonOrthoMatch.Groups[1].Value);
                avgNonOrtho = ParseFloat(nonOrthoMatch.Groups[2].Value);
            }

            float maxSkew = ParseRegexFloat(SkewnessRegex, cm);
            float maxAspect = ParseRegexFloat(AspectRatioRegex, cm);

            var failureReasons = new List<string>();
            var meshWarnings = new List<string>();
            bool meshOkExplicit = cm.Contains("Mesh OK.", StringComparison.OrdinalIgnoreCase);
            Match failedMatch = FailedChecksRegex.Match(cm);
            int highAspectFailures = HighAspectRegex.Matches(cm).Count;
            bool checkMeshPassed;
            if (failedMatch.Success
                && int.TryParse(failedMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int failedCount)
                && failedCount > 0 && failedCount == highAspectFailures)
            {
                // Phase 5.1 WP12 gate audit (§0.2): the ONLY failed check is checkMesh's aspect-ratio check (> 1000).
                // Wall-normal prism layers of wall-resolved meshes reach 3000-7000 and are standard practice; they do not
                // degrade the discretization, which is governed by non-orthogonality and skewness (explicit gates below).
                checkMeshPassed = true;
                meshWarnings.Add(
                    $"checkMesh: high aspect ratio cells (max {maxAspect.ToString("G4", CultureInfo.InvariantCulture)}) accepted - typical of wall-normal "
                    + "boundary layers; non-orthogonality and skewness remain hard gates.");
            }
            else if (failedMatch.Success)
            {
                checkMeshPassed = false;
                failureReasons.Add($"checkMesh reported {failedMatch.Groups[1].Value} failed mesh check(s).");
            }
            else if (meshOkExplicit)
            {
                checkMeshPassed = true;
            }
            else
            {
                checkMeshPassed = cells > 0 && !cm.Contains("***", StringComparison.Ordinal);
                if (!checkMeshPassed && cells > 0 && highAspectFailures > 0
                    && cm.Split('\n').Count(l => l.Contains("***", StringComparison.Ordinal)) == highAspectFailures)
                {
                    checkMeshPassed = true;
                    meshWarnings.Add("checkMesh: high aspect ratio cells accepted (boundary layers); non-orthogonality and skewness remain hard gates.");
                }
                if (!checkMeshPassed)
                    failureReasons.Add("checkMesh did not report 'Mesh OK.'.");
            }

            (float coveragePct, float avgThickness) = ParseLayerCoverage(sn, wallPatchNames);
            bool layerTableFound = HasLayerSummaryTable(sn);

            Match capMatch = CellBudgetCapRegex.Match(sn);
            string? capDetail = capMatch.Success ? capMatch.Value.Trim() : null;
            if (capDetail != null)
            {
                meshWarnings.Add(
                    $"[MESH][WARN] snappyHexMesh hit maxGlobalCells/maxLocalCells cap (\"{capDetail}\"): refinement stopped early, so some regions are "
                    + "coarser than requested (Mesh_BudgetCapped = 1). Raise MaxGlobalCells / MaxLocalCells or use a coarser mesh setting.");
            }

            return new OpenFoamMeshQualityReport(
                cells,
                hex,
                prism,
                tet,
                poly,
                maxNonOrtho,
                avgNonOrtho,
                maxSkew,
                maxAspect,
                coveragePct,
                avgThickness,
                checkMeshPassed,
                failureReasons)
            {
                Warnings = meshWarnings,
                HitCellBudgetCap = capDetail != null,
                CellBudgetCapDetail = capDetail,
                LayerCoverageTableFound = layerTableFound
            };
        }

        /// <summary>
        /// Evaluates hard quality gates against <paramref name="options"/>.
        /// </summary>
        public static OpenFoamMeshGateResult EvaluateGates(OpenFoamMeshQualityReport report, OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(report);
            ArgumentNullException.ThrowIfNull(options);

            var violations = new List<string>(report.FailureReasons);

            if (report.Cells <= 0)
            {
                violations.Add("Generated mesh contains 0 cells.");
            }
            else if (!report.CheckMeshPassed && report.FailureReasons.Count == 0)
            {
                violations.Add("checkMesh failed topology/geometry verification.");
            }

            if (float.IsFinite(report.MaxNonOrthogonality) && report.MaxNonOrthogonality > options.MaxNonOrthogonality)
            {
                violations.Add(
                    $"Max non-orthogonality {report.MaxNonOrthogonality.ToString("0.0", CultureInfo.InvariantCulture)} deg "
                    + $"exceeds limit {options.MaxNonOrthogonality.ToString("0.0", CultureInfo.InvariantCulture)} deg.");
            }

            if (float.IsFinite(report.MaxSkewness) && report.MaxSkewness > options.MaxSkewness)
            {
                violations.Add(
                    $"Max skewness {report.MaxSkewness.ToString("0.00", CultureInfo.InvariantCulture)} "
                    + $"exceeds limit {options.MaxSkewness.ToString("0.00", CultureInfo.InvariantCulture)}.");
            }

            var warnings = new List<string>(report.Warnings);
            var reasonCodes = new List<string>();

            if (options.AddLayers && float.IsFinite(report.LayerCoveragePercent))
            {
                float coverage = report.LayerCoveragePercent;
                string coverageText = coverage.ToString("0.0", CultureInfo.InvariantCulture);
                string mode = (options.LayerCoverageGate ?? "Fail").Trim();
                bool gateOff = mode.Equals("Off", StringComparison.OrdinalIgnoreCase);
                bool gateWarnOnly = mode.Equals("Warn", StringComparison.OrdinalIgnoreCase);

                if (coverage < options.MinLayerCoveragePercent)
                {
                    violations.Add(
                        $"[{LayerCoverageReasonCode}] Boundary layer coverage {coverageText}% "
                        + $"is below minimum {options.MinLayerCoveragePercent.ToString("0.0", CultureInfo.InvariantCulture)}% (layer collapse).");
                    reasonCodes.Add(LayerCoverageReasonCode);
                }
                else if (!gateOff && !gateWarnOnly && coverage < LayerCoverageFailBelowPercent)
                {
                    violations.Add(
                        $"[{LayerCoverageReasonCode}] Boundary layer coverage {coverageText}% is below "
                        + $"{LayerCoverageFailBelowPercent.ToString("0", CultureInfo.InvariantCulture)}% (wall function mesh would be inconsistent; "
                        + "raise TargetYPlus / the surface cell size ratio or set LayerCoverageGate to Warn).");
                    reasonCodes.Add(LayerCoverageReasonCode);
                }
                else if (!gateOff && coverage < LayerCoverageWarnBelowPercent)
                {
                    warnings.Add(
                        $"[{LayerCoverageReasonCode}] Boundary layer coverage {coverageText}% is below "
                        + $"{LayerCoverageWarnBelowPercent.ToString("0", CultureInfo.InvariantCulture)}%; y+ will deviate from TargetYPlus where layers are missing.");
                }
            }
            else if (options.AddLayers && report.LayerCoverageTableFound && float.IsNaN(report.LayerCoveragePercent))
            {
                // snappyHexMesh ran with addLayers and printed its layer table, but no wall patch (and no 'overall' row)
                // could be read: the coverage is unknown, which must not silently pass the gate.
                string mode = (options.LayerCoverageGate ?? "Fail").Trim();
                if (!mode.Equals("Off", StringComparison.OrdinalIgnoreCase))
                {
                    string message =
                        $"[{LayerCoverageReasonCode}] Boundary layer coverage could not be determined: the snappyHexMesh layer table "
                        + "lists none of the wall patches (no wall patch received layers).";
                    if (mode.Equals("Warn", StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add(message);
                    }
                    else
                    {
                        violations.Add(message);
                        reasonCodes.Add(LayerCoverageReasonCode);
                    }
                }
            }

            return new OpenFoamMeshGateResult(violations.Count == 0, violations, warnings, reasonCodes);
        }

        /// <summary>
        /// Wall layer coverage (percent of faces) and mean layer thickness of <paramref name="wallPatchName"/> from the
        /// <c>snappyHexMesh</c> layer summary table (fallback: the <c>overall</c> row; NaN when neither is present).
        /// </summary>
        public static (float CoveragePercent, float AvgThicknessM) ParseLayerCoverage(string snappyLog, string wallPatchName)
            => ParseLayerCoverage(snappyLog, new[] { string.IsNullOrWhiteSpace(wallPatchName) ? "wall" : wallPatchName.Trim() });

        /// <summary>
        /// Face-weighted wall layer coverage <c>sum(faces_i * coverage_i) / sum(faces_i)</c> (and face-weighted mean thickness)
        /// over every patch of <paramref name="wallPatchNames"/> found in the <c>snappyHexMesh</c> layer summary table.
        /// Falls back to the <c>overall</c> row when no wall patch matches; NaN when neither is present.
        /// </summary>
        public static (float CoveragePercent, float AvgThicknessM) ParseLayerCoverage(string snappyLog, IReadOnlyCollection<string> wallPatchNames)
        {
            if (string.IsNullOrWhiteSpace(snappyLog))
                return (float.NaN, float.NaN);

            var targets = new HashSet<string>(
                (wallPatchNames ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
                StringComparer.OrdinalIgnoreCase);
            if (targets.Count == 0)
                targets.Add("wall");

            // Last row per wall patch wins (snappy may print the table more than once).
            var wallRows = new Dictionary<string, (int Faces, float Pct, float Thick)>(StringComparer.OrdinalIgnoreCase);
            float? overallPct = null;
            float? overallThick = null;
            bool sawSixColumnRow = false;

            foreach (Match m in LayerSummaryRowRegex.Matches(snappyLog))
            {
                bool isSixCol = m.Groups["target"].Success;
                if (sawSixColumnRow && !isSixCol)
                    continue;
                if (isSixCol && !sawSixColumnRow)
                {
                    sawSixColumnRow = true;
                    wallRows.Clear();
                    overallPct = null;
                    overallThick = null;
                }

                string patch = m.Groups["patch"].Value.Trim();
                float thick = ParseFloat(m.Groups["thick"].Value);
                float pct = ParseFloat(m.Groups["pct"].Value);
                if (!float.IsFinite(pct)) continue;
                int faces = int.TryParse(m.Groups["faces"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int f) ? f : 0;

                if (targets.Contains(patch))
                {
                    wallRows[patch] = (faces, pct, thick);
                }
                else if (patch.Equals("overall", StringComparison.OrdinalIgnoreCase))
                {
                    overallPct = pct;
                    overallThick = thick;
                }
            }

            if (wallRows.Count > 0)
            {
                long faceSum = wallRows.Values.Sum(r => (long)Math.Max(0, r.Faces));
                if (faceSum <= 0)
                {
                    // No face counts: plain mean (a single matched patch returns its own values).
                    float meanPct = wallRows.Values.Average(r => r.Pct);
                    var finiteThick = wallRows.Values.Where(r => float.IsFinite(r.Thick)).ToList();
                    return (meanPct, finiteThick.Count > 0 ? finiteThick.Average(r => r.Thick) : float.NaN);
                }

                double pctSum = 0.0;
                double thickSum = 0.0;
                long thickFaces = 0;
                foreach (var row in wallRows.Values)
                {
                    int w = Math.Max(0, row.Faces);
                    pctSum += (double)w * row.Pct;
                    if (float.IsFinite(row.Thick))
                    {
                        thickSum += (double)w * row.Thick;
                        thickFaces += w;
                    }
                }
                return ((float)(pctSum / faceSum), thickFaces > 0 ? (float)(thickSum / thickFaces) : float.NaN);
            }

            if (overallPct.HasValue)
                return (overallPct.Value, overallThick ?? float.NaN);

            return (float.NaN, float.NaN);
        }

        /// <summary>True when <paramref name="snappyLog"/> contains the layer summary table header (<c>patch faces layers ...</c>).</summary>
        internal static bool HasLayerSummaryTable(string? snappyLog)
            => !string.IsNullOrWhiteSpace(snappyLog) && LayerTableHeaderRegex.IsMatch(snappyLog);

        private static int ParseInt(Regex regex, string input)
        {
            Match m = regex.Match(input);
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
                ? val
                : 0;
        }

        private static float ParseRegexFloat(Regex regex, string input)
        {
            Match m = regex.Match(input);
            return m.Success ? ParseFloat(m.Groups[1].Value) : float.NaN;
        }

        private static float ParseFloat(string text)
            => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
                ? v
                : float.NaN;
    }
}
