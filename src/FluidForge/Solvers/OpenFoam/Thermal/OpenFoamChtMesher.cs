using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>Structured axis-aligned cell-zone box definition for <c>blockMesh + topoSet + splitMeshRegions</c>.</summary>
    public sealed record ChtTopoSetBox(string RegionName, double[] Min, double[] Max);

    /// <summary>One coupled <c>mappedWall</c> patch parsed from <c>constant/&lt;region&gt;/polyMesh/boundary</c>.</summary>
    public sealed record ChtBoundaryPatchInfo(
        string Region,
        string PatchName,
        string Type,
        int NFaces,
        string? SampleRegion,
        string? SamplePatch);

    /// <summary>One verified reciprocal interface pair between two regions.</summary>
    public sealed record ChtInterfacePair(
        string RegionA,
        string PatchA,
        int FacesA,
        string RegionB,
        string PatchB,
        int FacesB)
    {
        public int FaceMismatch => Math.Abs(FacesA - FacesB);
        public bool IsConformal => FacesA > 0 && FacesA == FacesB;
    }

    /// <summary>Result of the conformal interface integrity check after <c>splitMeshRegions -cellZones -overwrite</c>.</summary>
    public sealed record ChtInterfaceAudit(
        bool Passed,
        int OrphanFaces,
        int MaxAllowedOrphanFaces,
        IReadOnlyList<ChtInterfacePair> Pairs,
        IReadOnlyList<string> Problems);

    /// <summary>Result of running the full CHT meshing pipeline.</summary>
    public sealed record ChtMeshResult(
        bool Success,
        ChtInterfaceAudit? InterfaceAudit,
        string? FailureReason);

    /// <summary>
    /// Phase 7C: conformal multi-region meshing helpers for OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c>.
    /// Builds a single outer domain with embedded separating surfaces (<c>cellZoneInside inside</c> in
    /// <c>snappyHexMeshDict</c>) or structured <c>topoSetDict</c> cell zones, splits via
    /// <c>splitMeshRegions -cellZones -overwrite</c>, and enforces the strict 0-orphan-face interface gate.
    /// </summary>
    public static class OpenFoamChtMesher
    {
        public const string SplitMeshRegionsCommand = "splitMeshRegions -cellZones -overwrite";
        public const string CheckMeshAllRegionsCommand = "checkMesh -allRegions";

        private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

        /// <summary>
        /// Writes <c>system/snappyHexMeshDict</c> for a conformal multi-region domain using
        /// <c>faceZone</c> / <c>cellZone</c> / <c>cellZoneInside inside</c> on each region surface.
        /// Works for 1-fluid+solid as well as 2-fluid+solid counterflow heat exchangers.
        /// </summary>
        public static string WriteSnappyHexMeshDict(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<ChtRegionSpec>? regionOverrides = null,
            double[]? backgroundLocationInMesh = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            IReadOnlyList<ChtRegionSpec> regions = regionOverrides ?? cht.Regions;
            if (regions.Count < 2)
                throw new InvalidOperationException("CHT snappyHexMeshDict requires at least 2 regions.");

            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "snappyHexMeshDict");
            sb.AppendLine("castellatedMesh true;");
            sb.AppendLine("snap            true;");
            sb.AppendLine("addLayers       false;");
            sb.AppendLine();

            // geometry block: each region with a SurfaceFile (skip background region when SurfaceFile is empty and not explicitly required)
            sb.AppendLine("geometry");
            sb.AppendLine("{");
            var surfaceRegions = regions
                .Where(r => !string.IsNullOrWhiteSpace(r.SurfaceFile))
                .ToList();
            if (surfaceRegions.Count == 0)
                surfaceRegions = regions.ToList();

            foreach (ChtRegionSpec r in surfaceRegions)
            {
                string file = string.IsNullOrWhiteSpace(r.SurfaceFile) ? $"{r.Name}.stl" : r.SurfaceFile.Trim();
                sb.AppendLine($"    {file}");
                sb.AppendLine("    {");
                sb.AppendLine("        type    triSurfaceMesh;");
                sb.AppendLine($"        name    {r.Name};");
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            sb.AppendLine();

            // castellatedMeshControls
            sb.AppendLine("castellatedMeshControls");
            sb.AppendLine("{");
            sb.AppendLine($"    maxLocalCells       {Math.Max(100_000, options.MaxLocalCells)};");
            sb.AppendLine($"    maxGlobalCells      {Math.Max(200_000, options.MaxGlobalCells)};");
            sb.AppendLine("    minRefinementCells  0;");
            sb.AppendLine("    nCellsBetweenLevels 3;");
            sb.AppendLine("    maxLoadUnbalance    0.10;");
            sb.AppendLine("    resolveFeatureAngle 30;");
            sb.AppendLine("    allowFreeStandingZoneFaces true;");
            sb.AppendLine();
            sb.AppendLine("    features ();");
            sb.AppendLine();
            sb.AppendLine("    refinementSurfaces");
            sb.AppendLine("    {");
            foreach (ChtRegionSpec r in surfaceRegions)
            {
                int lMin = Math.Max(0, r.RefinementLevelMin);
                int lMax = Math.Max(lMin, r.RefinementLevelMax);
                sb.AppendLine($"        {r.Name}");
                sb.AppendLine("        {");
                sb.AppendLine($"            level           ({lMin} {lMax});");
                sb.AppendLine($"            faceZone        {r.Name};");
                sb.AppendLine($"            cellZone        {r.Name};");
                sb.AppendLine("            faceType        internal;");
                sb.AppendLine("            cellZoneInside  inside;");
                sb.AppendLine("        }");
            }
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    refinementRegions {}");
            sb.AppendLine();

            // OpenFOAM v2506: with faceType internal + cellZoneInside inside, use a single locationInMesh
            // in the outer background domain (combining locationsInMesh with cellZoneInside inside can leak cellZone 0).
            if (backgroundLocationInMesh != null && backgroundLocationInMesh.Length == 3)
            {
                sb.AppendLine($"    locationInMesh ({F(backgroundLocationInMesh[0])} {F(backgroundLocationInMesh[1])} {F(backgroundLocationInMesh[2])});");
            }
            else
            {
                ChtRegionSpec? bgSeed = regions.FirstOrDefault(r =>
                    string.IsNullOrWhiteSpace(r.SurfaceFile) && r.InsidePoint != null && r.InsidePoint.Length == 3 && r.InsidePoint.All(float.IsFinite));
                if (bgSeed != null)
                {
                    sb.AppendLine($"    locationInMesh ({F(bgSeed.InsidePoint[0])} {F(bgSeed.InsidePoint[1])} {F(bgSeed.InsidePoint[2])});");
                }
                else
                {
                    var regionSeeds = regions
                        .Where(r => r.InsidePoint != null && r.InsidePoint.Length == 3 && r.InsidePoint.All(float.IsFinite))
                        .ToList();
                    if (regionSeeds.Count > 0)
                    {
                        sb.AppendLine("    locationsInMesh");
                        sb.AppendLine("    (");
                        foreach (ChtRegionSpec r in regionSeeds)
                        {
                            sb.AppendLine($"        (({F(r.InsidePoint[0])} {F(r.InsidePoint[1])} {F(r.InsidePoint[2])}) {r.Name})");
                        }
                        sb.AppendLine("    );");
                    }
                    else
                    {
                        sb.AppendLine("    locationInMesh (0 0 0);");
                    }
                }
            }

            sb.AppendLine("}");
            sb.AppendLine();

            // snapControls — multiRegionFeatureSnap preserves shared interface edges cleanly.
            sb.AppendLine("snapControls");
            sb.AppendLine("{");
            sb.AppendLine("    nSmoothPatch            3;");
            sb.AppendLine("    tolerance               2.0;");
            sb.AppendLine("    nSolveIter              50;");
            sb.AppendLine("    nRelaxIter              5;");
            sb.AppendLine("    nFeatureSnapIter        10;");
            sb.AppendLine("    implicitFeatureSnap     true;");
            sb.AppendLine("    explicitFeatureSnap     false;");
            sb.AppendLine("    multiRegionFeatureSnap  true;");
            sb.AppendLine("    detectNearSurfacesSnap  true;");
            sb.AppendLine("}");
            sb.AppendLine();

            // addLayersControls (disabled by default for clean conformal interfaces)
            sb.AppendLine("addLayersControls");
            sb.AppendLine("{");
            sb.AppendLine("    relativeSizes       true;");
            sb.AppendLine("    layers {}");
            sb.AppendLine("    expansionRatio      1.2;");
            sb.AppendLine("    finalLayerThickness 0.3;");
            sb.AppendLine("    minThickness        0.1;");
            sb.AppendLine("    nGrow               0;");
            sb.AppendLine("    featureAngle        60;");
            sb.AppendLine("    nRelaxIter          3;");
            sb.AppendLine("    nSmoothSurfaceNormals 1;");
            sb.AppendLine("    nSmoothNormals      3;");
            sb.AppendLine("    nSmoothThickness    10;");
            sb.AppendLine("    maxFaceThicknessRatio 0.5;");
            sb.AppendLine("    maxThicknessToMedialRatio 0.3;");
            sb.AppendLine("    minMedialAxisAngle  90;");
            sb.AppendLine("    nBufferCellsNoExtrude 0;");
            sb.AppendLine("    nLayerIter          50;");
            sb.AppendLine("}");
            sb.AppendLine();

            sb.AppendLine("meshQualityControls");
            sb.AppendLine("{");
            sb.AppendLine("    maxNonOrtho         65;");
            sb.AppendLine("    maxBoundarySkewness 20;");
            sb.AppendLine("    maxInternalSkewness 4;");
            sb.AppendLine("    maxConcave          80;");
            sb.AppendLine("    minVol              1e-18;");
            sb.AppendLine("    minTetQuality       1e-15;");
            sb.AppendLine("    minArea             -1;");
            sb.AppendLine("    minTwist            0.02;");
            sb.AppendLine("    minDeterminant      0.001;");
            sb.AppendLine("    minFaceWeight       0.02;");
            sb.AppendLine("    minVolRatio         0.01;");
            sb.AppendLine("    minTriangleTwist    -1;");
            sb.AppendLine("    nSmoothScale        4;");
            sb.AppendLine("    errorReduction      0.75;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("mergeTolerance 1e-6;");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);

            string rel = "system/snappyHexMeshDict";
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, rel, sb.ToString(), options);
            return Path.Combine(caseDir, rel);
        }

        /// <summary>
        /// Writes <c>system/topoSetDict</c> creating one <c>cellZone</c> per <see cref="ChtTopoSetBox"/>
        /// for structured <c>blockMesh + topoSet + splitMeshRegions -cellZones -overwrite</c> workflows.
        /// Note: later boxes can overwrite earlier overlapping cells, so declare background fluid first and solid inserts after.
        /// </summary>
        public static string WriteTopoSetDict(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<ChtTopoSetBox> boxes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);
            if (boxes == null || boxes.Count == 0)
                throw new ArgumentException("At least one ChtTopoSetBox is required.", nameof(boxes));

            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "topoSetDict");
            sb.AppendLine("actions");
            sb.AppendLine("(");

            foreach (ChtTopoSetBox box in boxes)
            {
                if (box.Min.Length != 3 || box.Max.Length != 3)
                    throw new ArgumentException($"ChtTopoSetBox '{box.RegionName}' must have 3D Min and Max coordinates.");

                string setName = $"{box.RegionName}Set";
                sb.AppendLine("    {");
                sb.AppendLine($"        name    {setName};");
                sb.AppendLine("        type    cellSet;");
                sb.AppendLine("        action  new;");
                sb.AppendLine("        source  boxToCell;");
                sb.AppendLine($"        box     ({F(box.Min[0])} {F(box.Min[1])} {F(box.Min[2])}) ({F(box.Max[0])} {F(box.Max[1])} {F(box.Max[2])});");
                sb.AppendLine("    }");
                sb.AppendLine("    {");
                sb.AppendLine($"        name    {box.RegionName};");
                sb.AppendLine("        type    cellZoneSet;");
                sb.AppendLine("        action  new;");
                sb.AppendLine("        source  setToCellZone;");
                sb.AppendLine($"        set     {setName};");
                sb.AppendLine("    }");
            }

            sb.AppendLine(");");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);

            string rel = "system/topoSetDict";
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, rel, sb.ToString(), options);
            return Path.Combine(caseDir, rel);
        }

        /// <summary>
        /// Parses all patch headers in a region's <c>polyMesh/boundary</c> file, extracting patch name,
        /// type, <c>nFaces</c>, <c>sampleRegion</c> and <c>samplePatch</c>.
        /// </summary>
        public static IReadOnlyList<ChtBoundaryPatchInfo> ParseBoundaryFile(string regionName, string boundaryFilePath)
        {
            if (!File.Exists(boundaryFilePath)) return Array.Empty<ChtBoundaryPatchInfo>();

            string text = File.ReadAllText(boundaryFilePath);
            text = StripFoamComments(text);

            int openParen = text.IndexOf('(');
            int closeParen = text.LastIndexOf(')');
            if (openParen < 0 || closeParen <= openParen) return Array.Empty<ChtBoundaryPatchInfo>();

            string body = text.Substring(openParen + 1, closeParen - openParen - 1);
            var patches = new List<ChtBoundaryPatchInfo>();

            var headerRegex = new Regex(@"([A-Za-z_][A-Za-z0-9_.\-]*)\s*\{", RegexOptions.CultureInvariant);
            int pos = 0;
            while (pos < body.Length)
            {
                Match m = headerRegex.Match(body, pos);
                if (!m.Success) break;

                string patchName = m.Groups[1].Value;
                int braceStart = m.Index + m.Length - 1;
                int depth = 1;
                int i = braceStart + 1;
                while (i < body.Length && depth > 0)
                {
                    if (body[i] == '{') depth++;
                    else if (body[i] == '}') depth--;
                    i++;
                }

                string block = body.Substring(braceStart + 1, Math.Max(0, i - braceStart - 2));
                string type = MatchKeywordValue(block, "type") ?? string.Empty;
                string? nFacesStr = MatchKeywordValue(block, "nFaces");
                int nFaces = int.TryParse(nFacesStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nf) ? nf : 0;
                string? sampleRegion = MatchKeywordValue(block, "sampleRegion");
                string? samplePatch = MatchKeywordValue(block, "samplePatch");

                patches.Add(new ChtBoundaryPatchInfo(regionName, patchName, type, nFaces, sampleRegion, samplePatch));
                pos = i;
            }

            return patches;
        }

        /// <summary>
        /// Interface integrity gate: verifies that all coupled <c>mappedWall</c> interface patches
        /// exist in matching reciprocal pairs with identical <c>nFaces</c> (0 orphan faces by default).
        /// </summary>
        public static ChtInterfaceAudit VerifyInterfaces(
            string caseDir,
            OpenFoamOptions options,
            bool requireAtLeastOneInterface = true)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            int maxOrphans = Math.Max(0, cht.MaxInterfaceOrphanFaces);
            var regionNames = cht.Regions.Select(r => r.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            var problems = new List<string>();
            var allCoupled = new List<ChtBoundaryPatchInfo>();

            foreach (string region in regionNames)
            {
                string boundaryPath = Path.Combine(caseDir, "constant", region, "polyMesh", "boundary");
                if (!File.Exists(boundaryPath))
                {
                    problems.Add($"Missing polyMesh/boundary for region '{region}' at '{boundaryPath}'.");
                    continue;
                }

                IReadOnlyList<ChtBoundaryPatchInfo> patches = ParseBoundaryFile(region, boundaryPath);
                foreach (ChtBoundaryPatchInfo p in patches)
                {
                    bool isMapped = p.Type.Contains("mapped", StringComparison.OrdinalIgnoreCase);
                    bool looksCoupled = !string.IsNullOrEmpty(p.SampleRegion) || p.PatchName.Contains("_to_", StringComparison.Ordinal);
                    if (isMapped || looksCoupled)
                        allCoupled.Add(p);
                }
            }

            var lookup = new Dictionary<string, ChtBoundaryPatchInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (ChtBoundaryPatchInfo p in allCoupled)
                lookup[$"{p.Region}::{p.PatchName}"] = p;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pairs = new List<ChtInterfacePair>();
            int orphanFaces = 0;

            foreach (ChtBoundaryPatchInfo a in allCoupled)
            {
                string keyA = $"{a.Region}::{a.PatchName}";
                if (!visited.Add(keyA)) continue;

                string? targetRegion = a.SampleRegion;
                string? targetPatch = a.SamplePatch;
                if (string.IsNullOrWhiteSpace(targetRegion) || string.IsNullOrWhiteSpace(targetPatch))
                {
                    int idx = a.PatchName.IndexOf("_to_", StringComparison.Ordinal);
                    if (idx > 0 && idx + 4 < a.PatchName.Length)
                    {
                        targetRegion = a.PatchName.Substring(idx + 4);
                        targetPatch = $"{targetRegion}_to_{a.Region}";
                    }
                }

                string? keyB = (!string.IsNullOrWhiteSpace(targetRegion) && !string.IsNullOrWhiteSpace(targetPatch))
                    ? $"{targetRegion}::{targetPatch}"
                    : null;

                if (keyB == null || !lookup.TryGetValue(keyB, out ChtBoundaryPatchInfo? b))
                {
                    orphanFaces += Math.Max(0, a.NFaces);
                    problems.Add(
                        $"One-sided coupled patch '{a.Region}/{a.PatchName}' ({a.NFaces} faces) has no matching reciprocal patch"
                        + (keyB != null ? $" '{targetRegion}/{targetPatch}'." : "."));
                    continue;
                }

                visited.Add(keyB);
                var pair = new ChtInterfacePair(a.Region, a.PatchName, a.NFaces, b.Region, b.PatchName, b.NFaces);
                pairs.Add(pair);

                if (pair.FacesA != pair.FacesB)
                {
                    orphanFaces += pair.FaceMismatch;
                    problems.Add(
                        $"Non-conformal interface '{a.Region}/{a.PatchName}' ({a.NFaces} faces) <-> '{b.Region}/{b.PatchName}' ({b.NFaces} faces): "
                        + $"{pair.FaceMismatch} orphan face(s).");
                }
                else if (pair.FacesA == 0)
                {
                    problems.Add($"Coupled interface '{a.Region}/{a.PatchName}' <-> '{b.Region}/{b.PatchName}' has 0 faces.");
                }
            }

            if (requireAtLeastOneInterface && pairs.Count == 0)
            {
                problems.Add("No coupled interface pairs found across CHT regions.");
            }

            bool passed = orphanFaces <= maxOrphans
                          && (!requireAtLeastOneInterface || pairs.Count > 0)
                          && !problems.Any(p => p.StartsWith("Missing polyMesh/boundary", StringComparison.Ordinal))
                          && !problems.Any(p => p.Contains("has 0 faces", StringComparison.Ordinal));

            return new ChtInterfaceAudit(passed, orphanFaces, maxOrphans, pairs, problems);
        }

        /// <summary>
        /// Executes the conformal CHT meshing pipeline: <c>blockMesh</c>, either <c>snappyHexMesh -overwrite</c>
        /// or <c>topoSet</c>, <c>splitMeshRegions -cellZones -overwrite</c>, <c>checkMesh -allRegions</c>,
        /// and the interface integrity gate.
        /// </summary>
        public static ChtMeshResult Run(
            string caseDir,
            OpenFoamOptions options,
            IOpenFoamCommandRunner runner,
            int mpiCores = 1)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(runner);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            bool useTopoSet = string.Equals(cht.MeshingMode?.Trim(), "BlockMeshTopoSet", StringComparison.OrdinalIgnoreCase);

            if (File.Exists(Path.Combine(caseDir, "system", "blockMeshDict")))
            {
                OpenFoamCommandResult bm = runner.Run(caseDir, "blockMesh", options, mpiCores: 1);
                if (bm.ExitCode != 0)
                    return new ChtMeshResult(false, null, $"blockMesh failed (exit code {bm.ExitCode}).");
            }

            string meshCmd = useTopoSet ? "topoSet" : "snappyHexMesh -overwrite";
            int meshCores = !useTopoSet && mpiCores > 1 ? mpiCores : 1;
            OpenFoamCommandResult meshRes = runner.Run(caseDir, meshCmd, options, meshCores);
            if (meshRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"{meshCmd} failed (exit code {meshRes.ExitCode}).");

            OpenFoamCommandResult splitRes = runner.Run(caseDir, SplitMeshRegionsCommand, options, mpiCores: 1);
            if (splitRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"splitMeshRegions failed (exit code {splitRes.ExitCode}).");

            OpenFoamCommandResult checkRes = runner.Run(caseDir, CheckMeshAllRegionsCommand, options, mpiCores: 1);
            if (checkRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"checkMesh -allRegions failed (exit code {checkRes.ExitCode}).");

            ChtInterfaceAudit audit = VerifyInterfaces(caseDir, options, requireAtLeastOneInterface: true);
            if (!audit.Passed)
            {
                string detail = audit.Problems.Count > 0
                    ? string.Join("; ", audit.Problems)
                    : $"OrphanFaces={audit.OrphanFaces} > MaxAllowed={audit.MaxAllowedOrphanFaces}";
                return new ChtMeshResult(false, audit, $"Interface integrity gate failed: {detail}");
            }

            return new ChtMeshResult(true, audit, null);
        }

        private static string StripFoamComments(string text)
        {
            text = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            text = Regex.Replace(text, @"//[^\r\n]*", string.Empty);
            return text;
        }

        private static string? MatchKeywordValue(string block, string keyword)
        {
            Match m = Regex.Match(block, $@"\b{Regex.Escape(keyword)}\s+([^\s;]+)\s*;", RegexOptions.CultureInvariant);
            return m.Success ? m.Groups[1].Value : null;
        }
    }
}
