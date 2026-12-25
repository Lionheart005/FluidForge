using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;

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
        string? FailureReason)
    {
        /// <summary>Combined output of <c>checkMesh -allRegions</c> (empty when not reached).</summary>
        public string CheckMeshLog { get; init; } = string.Empty;

        /// <summary>Total cell count over all regions parsed from <c>checkMesh -allRegions</c>.</summary>
        public int TotalCells { get; init; }

        /// <summary>Per-region cell counts parsed from <c>checkMesh -allRegions</c> (empty when the log has no region headers).</summary>
        public IReadOnlyDictionary<string, int> RegionCells { get; init; } = new Dictionary<string, int>();
    }

    /// <summary>
    /// Phase 7C: conformal multi-region meshing helpers for OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c>.
    /// Builds a single outer domain with embedded separating surfaces (<c>cellZoneInside inside</c> in
    /// <c>snappyHexMeshDict</c>) or structured <c>topoSetDict</c> cell zones, splits via
    /// <c>splitMeshRegions -cellZones -overwrite</c>, and enforces the strict 0-orphan-face interface gate.
    /// </summary>
    public static class OpenFoamChtMesher
    {
        public const string SplitMeshRegionsCommand = "splitMeshRegions -cellZones -overwrite";
        public const string SplitMeshRegionsCellZonesOnlyCommand = "splitMeshRegions -cellZonesOnly -overwrite";
        public const string CheckMeshAllRegionsCommand = "checkMesh -allRegions";

        /// <summary>Case-relative topoSet dictionary that gives the background region an explicit cellZone.</summary>
        public const string BackgroundTopoSetDictRelativePath = "system/topoSetDict.background";
        public const string BackgroundTopoSetCommand = "topoSet -dict " + BackgroundTopoSetDictRelativePath;

        private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

        /// <summary>Split command for <see cref="OpenFoamChtOptions.SplitCellZonesOnly"/>.</summary>
        public static string ResolveSplitCommand(OpenFoamChtOptions? cht)
            => (cht?.SplitCellZonesOnly ?? true) ? SplitMeshRegionsCellZonesOnlyCommand : SplitMeshRegionsCommand;

        /// <summary>
        /// Background region of the multi-region domain: the region without <c>SurfaceFile</c>, otherwise the first solid
        /// (it collects every cell outside the other region cellZones).
        /// </summary>
        public static ChtRegionSpec? ResolveBackgroundRegion(IReadOnlyList<ChtRegionSpec> regions)
            => regions.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.SurfaceFile)) ?? regions.FirstOrDefault(r => r.IsSolid);

        /// <summary>
        /// True for a coupled interface patch: <c>type mappedWall</c> (any <c>mapped*</c> type) or a <c>sampleRegion</c> entry.
        /// The <c>&lt;region&gt;_to_&lt;otherRegion&gt;</c> naming of <c>splitMeshRegions</c> is only a fallback when the type
        /// carries no information (empty) and the suffix is a known region, so ordinary patch names containing <c>_to_</c>
        /// are not misclassified.
        /// </summary>
        public static bool IsCoupledPatch(ChtBoundaryPatchInfo patch, IReadOnlyCollection<string> regionNames)
        {
            if (patch.Type.Contains("mapped", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(patch.SampleRegion)) return true;
            return string.IsNullOrWhiteSpace(patch.Type) && IsSplitInterfaceName(patch.Region, patch.PatchName, regionNames);
        }

        /// <summary>True when <paramref name="patchName"/> is exactly <c>&lt;region&gt;_to_&lt;otherKnownRegion&gt;</c>.</summary>
        public static bool IsSplitInterfaceName(string region, string patchName, IReadOnlyCollection<string> regionNames)
        {
            string prefix = region + "_to_";
            if (!patchName.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string other = patchName.Substring(prefix.Length);
            return other.Length > 0
                   && !other.Equals(region, StringComparison.OrdinalIgnoreCase)
                   && regionNames.Contains(other, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Writes <see cref="BackgroundTopoSetDictRelativePath"/>: selects every cell (<c>boxToCell</c> over the whole domain),
        /// removes the cellZones of all other zoned regions (<c>zoneToCell</c>, <c>action delete</c>) and stores the remainder
        /// as the background region's cellZone (<c>setToCellZone</c>), so <c>splitMeshRegions -cellZonesOnly</c> leaves no
        /// unzoned cells. Returns <c>null</c> when no background region exists.
        /// </summary>
        public static string? WriteBackgroundCellZoneTopoSetDict(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<ChtRegionSpec>? regionOverrides = null,
            double[]? domainMin = null,
            double[]? domainMax = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            IReadOnlyList<ChtRegionSpec> regions = regionOverrides ?? cht.Regions;
            ChtRegionSpec? background = ResolveBackgroundRegion(regions);
            if (background == null) return null;

            bool topoMode = string.Equals(cht.MeshingMode?.Trim(), "BlockMeshTopoSet", StringComparison.OrdinalIgnoreCase);
            var zonedOthers = regions
                .Where(r => !ReferenceEquals(r, background) && !r.Name.Equals(background.Name, StringComparison.OrdinalIgnoreCase))
                .Where(r => topoMode || !string.IsNullOrWhiteSpace(r.SurfaceFile))
                .Select(r => r.Name)
                .ToList();

            // Enlarged box: captures every cell regardless of snapping tolerance.
            double[] lo = domainMin is { Length: 3 } ? domainMin : new[] { -1e6, -1e6, -1e6 };
            double[] hi = domainMax is { Length: 3 } ? domainMax : new[] { 1e6, 1e6, 1e6 };
            double pad = Math.Max(1e-6, 0.01 * Math.Max(hi[0] - lo[0], Math.Max(hi[1] - lo[1], hi[2] - lo[2])));

            string setName = $"{background.Name}BackgroundSet";
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "topoSetDict.background");
            sb.AppendLine("actions");
            sb.AppendLine("(");
            sb.AppendLine("    {");
            sb.AppendLine($"        name    {setName};");
            sb.AppendLine("        type    cellSet;");
            sb.AppendLine("        action  new;");
            sb.AppendLine("        source  boxToCell;");
            sb.AppendLine($"        box     ({F(lo[0] - pad)} {F(lo[1] - pad)} {F(lo[2] - pad)}) ({F(hi[0] + pad)} {F(hi[1] + pad)} {F(hi[2] + pad)});");
            sb.AppendLine("    }");
            if (zonedOthers.Count > 0)
            {
                sb.AppendLine("    {");
                sb.AppendLine($"        name    {setName};");
                sb.AppendLine("        type    cellSet;");
                sb.AppendLine("        action  delete;");
                sb.AppendLine("        source  zoneToCell;");
                sb.AppendLine($"        zones   ({string.Join(" ", zonedOthers)});");
                sb.AppendLine("    }");
            }
            sb.AppendLine("    {");
            sb.AppendLine($"        name    {background.Name};");
            sb.AppendLine("        type    cellZoneSet;");
            sb.AppendLine("        action  new;");
            sb.AppendLine("        source  setToCellZone;");
            sb.AppendLine($"        set     {setName};");
            sb.AppendLine("    }");
            sb.AppendLine(");");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);

            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, BackgroundTopoSetDictRelativePath, sb.ToString(), options);
            return Path.Combine(caseDir, BackgroundTopoSetDictRelativePath);
        }

        /// <summary>
        /// Writes <c>system/snappyHexMeshDict</c> for a conformal multi-region domain using
        /// <c>faceZone</c> / <c>cellZone</c> / <c>cellZoneInside inside</c> on each region surface.
        /// Works for 1-fluid+solid as well as 2-fluid+solid counterflow heat exchangers.
        /// </summary>
        public static string WriteSnappyHexMeshDict(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<ChtRegionSpec>? regionOverrides = null,
            double[]? backgroundLocationInMesh = null,
            double[]? domainMin = null,
            double[]? domainMax = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);

            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            IReadOnlyList<ChtRegionSpec> regions = regionOverrides ?? cht.Regions;
            if (regions.Count < 2)
                throw new InvalidOperationException("CHT snappyHexMeshDict requires at least 2 regions.");

            // -cellZonesOnly: the background region needs an explicit cellZone (topoSet after snappyHexMesh).
            string bgTopo = Path.Combine(caseDir, BackgroundTopoSetDictRelativePath);
            if (cht.SplitCellZonesOnly)
                WriteBackgroundCellZoneTopoSetDict(caseDir, options, regions, domainMin, domainMax);
            else if (File.Exists(bgTopo))
                File.Delete(bgTopo);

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
            sb.AppendLine($"    nSmoothPatch            {Math.Max(0, cht.SnappyNSmoothPatch)};");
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
            sb.AppendLine($"    maxNonOrtho         {cht.SnappyMaxNonOrtho};");
            sb.AppendLine("    maxBoundarySkewness 20;");
            sb.AppendLine($"    maxInternalSkewness {cht.SnappyMaxInternalSkewness.ToString(CultureInfo.InvariantCulture)};");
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
                    if (IsCoupledPatch(p, regionNames))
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
        /// Executes the conformal CHT meshing pipeline: <c>blockMesh</c>, <c>surfaceFeatureExtract</c> (if a dictionary
        /// exists), either <c>snappyHexMesh -overwrite</c> or <c>topoSet</c>, the background-cellZone <c>topoSet</c>
        /// (<see cref="OpenFoamChtOptions.SplitCellZonesOnly"/>, if generated), <c>splitMeshRegions -cellZonesOnly|-cellZones
        /// -overwrite</c>, <c>checkMesh -allRegions</c>, and the interface integrity gate.
        /// </summary>
        public static ChtMeshResult Run(
            string caseDir,
            OpenFoamOptions options,
            IOpenFoamCommandRunner runner,
            int mpiCores = 1,
            bool refreshCaseFieldsAfterSplit = true)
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

            if (!useTopoSet && File.Exists(Path.Combine(caseDir, "system", "surfaceFeatureExtractDict")))
            {
                OpenFoamCommandResult fe = runner.Run(caseDir, "surfaceFeatureExtract", options, mpiCores: 1);
                if (fe.ExitCode != 0)
                    SimulationLog.Warning($"[OpenFOAM] CHT surfaceFeatureExtract exited with code {fe.ExitCode}; continuing (features are optional).");
            }

            string meshCmd = useTopoSet ? "topoSet" : "snappyHexMesh -overwrite";
            int meshCores = !useTopoSet && mpiCores > 1 ? mpiCores : 1;
            OpenFoamCommandResult meshRes = runner.Run(caseDir, meshCmd, options, meshCores);
            if (meshRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"{meshCmd} failed (exit code {meshRes.ExitCode}).");

            if (cht.SplitCellZonesOnly && File.Exists(Path.Combine(caseDir, BackgroundTopoSetDictRelativePath)))
            {
                OpenFoamCommandResult bgRes = runner.Run(caseDir, BackgroundTopoSetCommand, options, mpiCores: 1);
                if (bgRes.ExitCode != 0)
                    return new ChtMeshResult(false, null, $"{BackgroundTopoSetCommand} failed (exit code {bgRes.ExitCode}).");
            }

            if (cht.PruneDisconnectedFluidPockets)
                PruneDisconnectedFluidCellZones(caseDir, options);

            string splitCmd = ResolveSplitCommand(cht);
            OpenFoamCommandResult splitRes = runner.Run(caseDir, splitCmd, options, mpiCores: 1);
            if (splitRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"splitMeshRegions failed (exit code {splitRes.ExitCode}).");

            OpenFoamCommandResult checkRes = runner.Run(caseDir, CheckMeshAllRegionsCommand, options, mpiCores: 1);
            if (checkRes.ExitCode != 0)
                return new ChtMeshResult(false, null, $"checkMesh -allRegions failed (exit code {checkRes.ExitCode}).");

            // B9: a configured region with 0 cells after the split crashes decomposePar later — fail clearly here.
            (IReadOnlyDictionary<string, int> regionCells, string? cellProblem) =
                ReadRegionCellCounts(caseDir, cht, checkRes.CombinedOutput, mpiCores);
            if (cellProblem != null)
            {
                return new ChtMeshResult(false, null, cellProblem)
                {
                    CheckMeshLog = checkRes.CombinedOutput,
                    RegionCells = regionCells
                };
            }

            // B7: rewrite 0/<region>/* (and system/controlDict) from the real post-split boundary files so every
            // external patch (e.g. xmin, xmax, solid_to_hot) has a boundary condition before decomposePar.
            if (refreshCaseFieldsAfterSplit
                && Directory.Exists(Path.Combine(caseDir, "0"))
                && (cht.Regions ?? new List<ChtRegionSpec>()).Any(r => !string.IsNullOrWhiteSpace(r.Name)
                    && File.Exists(Path.Combine(caseDir, "constant", r.Name, "polyMesh", "boundary"))))
            {
                int? endTime = ReadControlDictEndTime(caseDir);
                try
                {
                    OpenFoamChtCaseWriter.WriteCase(caseDir, options, maxSolverIterations: endTime);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
                {
                    return new ChtMeshResult(false, null, $"Post-split case refresh failed: {ex.Message}")
                    {
                        CheckMeshLog = checkRes.CombinedOutput,
                        RegionCells = regionCells
                    };
                }
            }

            ChtInterfaceAudit audit = VerifyInterfaces(caseDir, options, requireAtLeastOneInterface: true);
            if (!audit.Passed)
            {
                string detail = audit.Problems.Count > 0
                    ? string.Join("; ", audit.Problems)
                    : $"OrphanFaces={audit.OrphanFaces} > MaxAllowed={audit.MaxAllowedOrphanFaces}";
                return new ChtMeshResult(false, audit, $"Interface integrity gate failed: {detail}")
                {
                    CheckMeshLog = checkRes.CombinedOutput,
                    RegionCells = regionCells
                };
            }

            return new ChtMeshResult(true, audit, null)
            {
                CheckMeshLog = checkRes.CombinedOutput,
                TotalCells = ParseTotalCells(checkRes.CombinedOutput),
                RegionCells = regionCells
            };
        }

        /// <summary>
        /// K2b: moves fluid cells that are not reachable (through internal faces of their own cellZone) from the region's
        /// inlet AND outlet patches into the background solid cellZone of <c>constant/polyMesh/cellZones</c>. Removes the
        /// disconnected snappyHexMesh micro-pockets (no outlet → <c>D[i] == 0</c> in the pressure matrix → SIGFPE).
        /// Silently skips binary/missing/unparsable mesh files. Returns the number of moved cells per fluid region.
        /// </summary>
        public static IReadOnlyDictionary<string, int> PruneDisconnectedFluidCellZones(string caseDir, OpenFoamOptions options)
        {
            var moved = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(caseDir) || options == null) return moved;
            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            List<ChtRegionSpec> regions = cht.Regions ?? new List<ChtRegionSpec>();
            string? bgName = ResolveBackgroundRegion(regions)?.Name;
            if (string.IsNullOrWhiteSpace(bgName)) return moved;

            string meshDir = Path.Combine(caseDir, "constant", "polyMesh");
            string ownerPath = Path.Combine(meshDir, "owner"), neighPath = Path.Combine(meshDir, "neighbour");
            string boundaryPath = Path.Combine(meshDir, "boundary"), zonesPath = Path.Combine(meshDir, "cellZones");
            if (!File.Exists(ownerPath) || !File.Exists(neighPath) || !File.Exists(boundaryPath) || !File.Exists(zonesPath))
                return moved;

            int[] owner, neighbour;
            List<(string Name, int Start, int Count)> patches;
            List<(string Name, List<int> Labels)> zones;
            try
            {
                string ownerText = File.ReadAllText(ownerPath);
                string neighText = File.ReadAllText(neighPath);
                string boundaryText = File.ReadAllText(boundaryPath);
                string zonesText = File.ReadAllText(zonesPath);
                if (IsBinaryFoamFile(ownerText) || IsBinaryFoamFile(neighText) || IsBinaryFoamFile(zonesText) || IsBinaryFoamFile(boundaryText))
                    return moved;
                owner = new FoamLexer(ownerText).ReadTopLevelLabelList();
                neighbour = new FoamLexer(neighText).ReadTopLevelLabelList();
                patches = ParsePolyBoundary(boundaryText);
                zones = ParseCellZones(zonesText);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException or ArgumentException)
            {
                SimulationLog.Detail($"[OpenFOAM] CHT pocket pruning skipped (unreadable polyMesh: {ex.Message}).");
                return moved;
            }

            int bgZone = zones.FindIndex(z => string.Equals(z.Name, bgName, StringComparison.Ordinal));
            if (bgZone < 0 || neighbour.Length > owner.Length) return moved;

            int nCells = 0;
            foreach (int o in owner) if (o + 1 > nCells) nCells = o + 1;
            foreach (int n in neighbour) if (n + 1 > nCells) nCells = n + 1;
            foreach (var z in zones) foreach (int c in z.Labels) if (c + 1 > nCells) nCells = c + 1;
            if (nCells == 0) return moved;

            var zoneOf = new int[nCells];
            Array.Fill(zoneOf, -1);
            for (int zi = 0; zi < zones.Count; zi++)
                foreach (int c in zones[zi].Labels)
                    if (c >= 0) zoneOf[c] = zi;

            // CSR adjacency over internal faces.
            var offsets = new int[nCells + 1];
            for (int f = 0; f < neighbour.Length; f++) { offsets[owner[f] + 1]++; offsets[neighbour[f] + 1]++; }
            for (int c = 0; c < nCells; c++) offsets[c + 1] += offsets[c];
            var adj = new int[offsets[nCells]];
            var fill = (int[])offsets.Clone();
            for (int f = 0; f < neighbour.Length; f++)
            {
                adj[fill[owner[f]]++] = neighbour[f];
                adj[fill[neighbour[f]]++] = owner[f];
            }

            int fluidCount = regions.Count(r => !r.IsSolid);
            bool changed = false;
            var mark = new byte[nCells];
            var queue = new int[nCells];
            foreach (ChtRegionSpec r in regions)
            {
                if (r.IsSolid || string.IsNullOrWhiteSpace(r.Name)) continue;
                int zi = zones.FindIndex(z => string.Equals(z.Name, r.Name, StringComparison.Ordinal));
                if (zi < 0 || zi == bgZone) continue;

                HashSet<string> inPatches = ResolvePrunePatches(r.InletPatches, patches, "inlet", r.Name, fluidCount);
                HashSet<string> outPatches = ResolvePrunePatches(r.OutletPatches, patches, "outlet", r.Name, fluidCount);
                List<int> inSeeds = CollectPatchSeeds(patches, inPatches, owner, zoneOf, zi);
                List<int> outSeeds = CollectPatchSeeds(patches, outPatches, owner, zoneOf, zi);
                if (outSeeds.Count == 0) continue;

                // mark bit 1 = reached from outlet, bit 2 = reached from inlet.
                Array.Clear(mark);
                Bfs(outSeeds, 1, zi, zoneOf, offsets, adj, mark, queue);
                byte keepMask = 1;
                if (inSeeds.Count > 0)
                {
                    Bfs(inSeeds, 2, zi, zoneOf, offsets, adj, mark, queue);
                    bool anyBoth = false;
                    foreach (int c in zones[zi].Labels) if (mark[c] == 3) { anyBoth = true; break; }
                    if (anyBoth) keepMask = 3;
                }

                var keep = new List<int>(zones[zi].Labels.Count);
                int removed = 0;
                foreach (int c in zones[zi].Labels)
                {
                    if ((mark[c] & keepMask) == keepMask) keep.Add(c);
                    else { zones[bgZone].Labels.Add(c); zoneOf[c] = bgZone; removed++; }
                }
                if (removed > 0)
                {
                    zones[zi] = (zones[zi].Name, keep);
                    moved[r.Name] = removed;
                    changed = true;
                    SimulationLog.Detail($"[OpenFOAM] CHT pocket pruning: moved {removed} disconnected cell(s) of fluid region '{r.Name}' into background solid '{bgName}'.");
                }
            }

            if (changed)
                File.WriteAllText(zonesPath, FormatCellZones(zones));
            return moved;
        }

        private static void Bfs(List<int> seeds, byte bit, int zi, int[] zoneOf, int[] offsets, int[] adj, byte[] mark, int[] queue)
        {
            int head = 0, tail = 0;
            foreach (int s in seeds)
                if ((mark[s] & bit) == 0) { mark[s] |= bit; queue[tail++] = s; }
            while (head < tail)
            {
                int c = queue[head++];
                for (int k = offsets[c]; k < offsets[c + 1]; k++)
                {
                    int n = adj[k];
                    if (zoneOf[n] == zi && (mark[n] & bit) == 0) { mark[n] |= bit; queue[tail++] = n; }
                }
            }
        }

        private static HashSet<string> ResolvePrunePatches(
            string[]? configured, List<(string Name, int Start, int Count)> patches, string token, string regionName, int fluidCount)
        {
            var set = new HashSet<string>((configured ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            if (set.Count > 0) return set;
            foreach (var p in patches)
                if (p.Name.Contains(token, StringComparison.OrdinalIgnoreCase)) set.Add(p.Name);
            if (set.Count == 0) set.Add(fluidCount > 1 ? $"{regionName}_{token}" : token);
            return set;
        }

        private static List<int> CollectPatchSeeds(
            List<(string Name, int Start, int Count)> patches, HashSet<string> names, int[] owner, int[] zoneOf, int zi)
        {
            var seeds = new List<int>();
            foreach (var p in patches)
            {
                if (!names.Contains(p.Name)) continue;
                int end = Math.Min(owner.Length, p.Start + p.Count);
                for (int f = Math.Max(0, p.Start); f < end; f++)
                    if (zoneOf[owner[f]] == zi) seeds.Add(owner[f]);
            }
            return seeds;
        }

        private static bool IsBinaryFoamFile(string text)
        {
            int idx = text.IndexOf("FoamFile", StringComparison.Ordinal);
            if (idx < 0) return false;
            int end = text.IndexOf('}', idx);
            if (end < 0) return false;
            return Regex.IsMatch(text.AsSpan(idx, end - idx).ToString(), @"\bformat\s+binary\s*;");
        }

        private static List<(string Name, int Start, int Count)> ParsePolyBoundary(string text)
        {
            var lex = new FoamLexer(text);
            lex.SkipHeader();
            var result = new List<(string, int, int)>();
            lex.ExpectInt();
            lex.Expect("(");
            while (true)
            {
                string name = lex.Next();
                if (name == ")") break;
                lex.Expect("{");
                int start = -1, count = -1, depth = 1;
                while (depth > 0)
                {
                    string t = lex.Next();
                    if (t == "{") depth++;
                    else if (t == "}") depth--;
                    else if (depth == 1 && t == "startFace") start = lex.ExpectInt();
                    else if (depth == 1 && t == "nFaces") count = lex.ExpectInt();
                }
                if (start < 0 || count < 0) throw new FormatException($"Patch '{name}' lacks startFace/nFaces.");
                result.Add((name, start, count));
            }
            return result;
        }

        private static List<(string Name, List<int> Labels)> ParseCellZones(string text)
        {
            var lex = new FoamLexer(text);
            lex.SkipHeader();
            var result = new List<(string, List<int>)>();
            lex.ExpectInt();
            lex.Expect("(");
            while (true)
            {
                string name = lex.Next();
                if (name == ")") break;
                lex.Expect("{");
                List<int>? labels = null;
                int depth = 1;
                while (depth > 0)
                {
                    string t = lex.Next();
                    if (t == "{") depth++;
                    else if (t == "}") depth--;
                    else if (depth == 1 && t == "cellLabels")
                    {
                        if (lex.PeekWord("List<label>")) lex.Next();
                        labels = new List<int>(lex.ReadLabelList());
                    }
                }
                result.Add((name, labels ?? new List<int>()));
            }
            return result;
        }

        private static string FormatCellZones(List<(string Name, List<int> Labels)> zones)
        {
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "regIOobject", "constant/polyMesh", "cellZones");
            sb.Append(zones.Count.ToString(CultureInfo.InvariantCulture)).Append('\n').Append("(\n");
            foreach (var z in zones)
            {
                var labels = z.Labels.Distinct().OrderBy(c => c).ToList();
                sb.Append(z.Name).Append("\n{\n    type cellZone;\ncellLabels      List<label> ")
                  .Append(labels.Count.ToString(CultureInfo.InvariantCulture)).Append("\n(\n");
                foreach (int c in labels) sb.Append(c.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append(")\n;\n}\n\n");
            }
            sb.Append(")\n");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            return sb.ToString();
        }

        /// <summary>Minimal OpenFOAM ASCII tokenizer (comments, words, punctuation, fast label lists).</summary>
        private sealed class FoamLexer
        {
            private readonly string _s;
            private int _p;
            public FoamLexer(string s) { _s = s; }

            private void SkipWs()
            {
                while (_p < _s.Length)
                {
                    char ch = _s[_p];
                    if (char.IsWhiteSpace(ch)) { _p++; continue; }
                    if (ch == '/' && _p + 1 < _s.Length && _s[_p + 1] == '/')
                    {
                        while (_p < _s.Length && _s[_p] != '\n') _p++;
                        continue;
                    }
                    if (ch == '/' && _p + 1 < _s.Length && _s[_p + 1] == '*')
                    {
                        int e = _s.IndexOf("*/", _p + 2, StringComparison.Ordinal);
                        _p = e < 0 ? _s.Length : e + 2;
                        continue;
                    }
                    break;
                }
            }

            private static bool IsPunct(char c) => c is '(' or ')' or '{' or '}' or ';';

            public string Next()
            {
                SkipWs();
                if (_p >= _s.Length) throw new FormatException("Unexpected end of OpenFOAM file.");
                if (IsPunct(_s[_p])) return _s[_p++].ToString();
                if (_s[_p] == '"')
                {
                    int e = _s.IndexOf('"', _p + 1);
                    if (e < 0) throw new FormatException("Unterminated string.");
                    string q = _s.Substring(_p, e - _p + 1);
                    _p = e + 1;
                    return q;
                }
                int st = _p;
                while (_p < _s.Length && !char.IsWhiteSpace(_s[_p]) && !IsPunct(_s[_p])) _p++;
                return _s.Substring(st, _p - st);
            }

            public void Expect(string tok)
            {
                string t = Next();
                if (t != tok) throw new FormatException($"Expected '{tok}' but found '{t}'.");
            }

            public int ExpectInt() => int.Parse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture);

            public bool PeekWord(string w)
            {
                SkipWs();
                return string.CompareOrdinal(_s, _p, w, 0, w.Length) == 0;
            }

            public void SkipHeader()
            {
                SkipWs();
                if (!PeekWord("FoamFile")) return;
                Next();
                Expect("{");
                int depth = 1;
                while (depth > 0)
                {
                    string t = Next();
                    if (t == "{") depth++;
                    else if (t == "}") depth--;
                }
            }

            /// <summary>Reads <c>N ( l0 l1 ... )</c>, <c>N { v }</c> or <c>( ... )</c>.</summary>
            public int[] ReadLabelList()
            {
                SkipWs();
                int n = -1;
                if (_p < _s.Length && char.IsDigit(_s[_p])) n = ExpectInt();
                string open = Next();
                if (open == "{")
                {
                    int v = ExpectInt();
                    Expect("}");
                    var u = new int[Math.Max(0, n)];
                    Array.Fill(u, v);
                    return u;
                }
                if (open != "(") throw new FormatException($"Expected label list but found '{open}'.");
                var list = n >= 0 ? new List<int>(n) : new List<int>();
                while (true)
                {
                    SkipWs();
                    if (_p >= _s.Length) throw new FormatException("Unterminated label list.");
                    if (_s[_p] == ')') { _p++; break; }
                    bool neg = _s[_p] == '-';
                    if (neg) _p++;
                    if (_p >= _s.Length || !char.IsDigit(_s[_p])) throw new FormatException("Invalid label.");
                    long v = 0;
                    while (_p < _s.Length && char.IsDigit(_s[_p])) { v = v * 10 + (_s[_p] - '0'); _p++; }
                    list.Add(checked((int)(neg ? -v : v)));
                }
                if (n >= 0 && list.Count != n) throw new FormatException($"Label list size {list.Count} != {n}.");
                return list.ToArray();
            }

            public int[] ReadTopLevelLabelList()
            {
                SkipHeader();
                return ReadLabelList();
            }
        }

        private static readonly Regex OwnerNCellsRegex = new(@"nCells:\s*(\d+)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// Reads <c>nCells</c> from the <c>note</c> header of <c>constant/&lt;region&gt;/polyMesh/owner</c>
        /// (OpenFOAM v2506: <c>note "nPoints:... nCells:12345 nFaces:... nInternalFaces:...";</c>), scanning the first 32 lines.
        /// </summary>
        public static bool TryReadRegionCellCountFromOwner(string caseDir, string regionName, out int nCells)
        {
            nCells = 0;
            if (string.IsNullOrWhiteSpace(caseDir) || string.IsNullOrWhiteSpace(regionName)) return false;
            string path = Path.Combine(caseDir, "constant", regionName, "polyMesh", "owner");
            if (!File.Exists(path)) return false;
            try
            {
                foreach (string line in File.ReadLines(path).Take(32))
                {
                    Match m = OwnerNCellsRegex.Match(line);
                    if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    {
                        nCells = n;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            return false;
        }

        /// <summary>
        /// Per-region cell counts for the pre-<c>decomposePar</c> sanity gate. Prefers the real
        /// <c>constant/&lt;region&gt;/polyMesh/owner</c> headers; when at least one exists, every configured region must have one
        /// with <c>nCells &gt; 0</c>. Without any owner file (mock runs) falls back to <see cref="ParseRegionCellCounts"/>.
        /// With <paramref name="mpiCores"/> &gt; 1 a region with fewer cells than cores fails (empty processor parts in decomposePar).
        /// Returns the counts and a failure reason (<c>null</c> = OK).
        /// </summary>
        public static (IReadOnlyDictionary<string, int> Cells, string? Problem) ReadRegionCellCounts(
            string caseDir, OpenFoamChtOptions cht, string? checkMeshLog, int mpiCores = 1)
        {
            ArgumentNullException.ThrowIfNull(cht);
            var names = (cht.Regions ?? new List<ChtRegionSpec>())
                .Select(r => r.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();

            var fromOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();
            foreach (string name in names)
            {
                if (TryReadRegionCellCountFromOwner(caseDir, name, out int n)) fromOwner[name] = n;
                else missing.Add(name);
            }

            IReadOnlyDictionary<string, int> cells;
            if (fromOwner.Count > 0)
            {
                cells = fromOwner;
                foreach (string name in missing)
                    return (cells, $"Region '{name}' is missing or has 0 cells after splitMeshRegions (no readable constant/{name}/polyMesh/owner; would crash decomposePar).");
                foreach (string name in names)
                    if (fromOwner[name] <= 0)
                        return (cells, $"Region '{name}' is missing or has 0 cells after splitMeshRegions (would crash decomposePar).");
            }
            else
            {
                cells = ParseRegionCellCounts(checkMeshLog);
                foreach (string name in names)
                    if (cells.TryGetValue(name, out int n) && n <= 0)
                        return (cells, $"Region '{name}' has 0 cells after splitMeshRegions (would crash decomposePar).");
            }

            if (mpiCores > 1)
            {
                foreach (string name in names)
                    if (cells.TryGetValue(name, out int n) && n < mpiCores)
                        return (cells, $"Region '{name}' has only {n} cells, fewer than mpiCores={mpiCores}; would fail decomposePar.");
            }
            return (cells, null);
        }

        /// <summary><c>endTime</c> from <c>system/controlDict</c> (positive integer), else <c>null</c>.</summary>
        private static int? ReadControlDictEndTime(string caseDir)
        {
            string path = Path.Combine(caseDir, "system", "controlDict");
            if (!File.Exists(path)) return null;
            Match m = Regex.Match(StripFoamComments(File.ReadAllText(path)), @"^\s*endTime\s+(\d+)\s*;", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0
                ? v
                : null;
        }

        private static readonly Regex RegionHeaderRegex = new(
            @"^\s*(?:Create\s+(?:poly)?[Mm]esh\s+(?:for\s+region\s+)?(?<r>[A-Za-z_][\w.\-]*)\s+for\s+time"
            + @"|Create\s+(?:poly)?[Mm]esh\s+for\s+time\s*=\s*\S+\s*,?\s*regionName\s*[=:]?\s*(?<r>[A-Za-z_][\w.\-]*)"
            + @"|(?:Checking|Check)\s+(?:mesh\s+)?(?:for\s+)?region\s*[:=]?\s*(?<r>[A-Za-z_][\w.\-]*))",
            RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex CellsLineRegex = new(
            @"^\s*cells:\s+(\d+)", RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// Per-region cell counts from <c>checkMesh -allRegions</c> output. A region section starts at a header such as
        /// <c>Create mesh &lt;region&gt; for time = 0</c> (OpenFOAM v2506), <c>Create mesh for time = 0, regionName = &lt;region&gt;</c>
        /// or <c>Checking region &lt;region&gt;</c>; the first <c>cells: N</c> line of its <c>Mesh stats</c> block is assigned to it
        /// (the last occurrence wins when a region is checked for several times). Logs without region headers (e.g. a bare
        /// <c>cells: 100</c>) yield an empty dictionary.
        /// </summary>
        public static IReadOnlyDictionary<string, int> ParseRegionCellCounts(string? checkMeshAllRegionsLog)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(checkMeshAllRegionsLog)) return result;

            List<Match> headers = RegionHeaderRegex.Matches(checkMeshAllRegionsLog).ToList();
            for (int i = 0; i < headers.Count; i++)
            {
                string region = headers[i].Groups["r"].Value;
                if (string.IsNullOrEmpty(region)) continue;
                int start = headers[i].Index + headers[i].Length;
                int end = i + 1 < headers.Count ? headers[i + 1].Index : checkMeshAllRegionsLog.Length;
                Match cells = CellsLineRegex.Match(checkMeshAllRegionsLog, start, end - start);
                if (cells.Success && int.TryParse(cells.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    result[region] = n;
                else if (!result.ContainsKey(region))
                    result[region] = 0; // header present but no cells reported: treat as empty region
            }
            return result;
        }

        /// <summary>Sum of <c>cells:</c> over all regions reported by <c>checkMesh -allRegions</c> (0 if none parsed).</summary>
        public static int ParseTotalCells(string? checkMeshAllRegionsLog)
        {
            if (string.IsNullOrEmpty(checkMeshAllRegionsLog)) return 0;
            long total = 0;
            foreach (Match m in Regex.Matches(checkMeshAllRegionsLog, @"^\s*cells:\s+(\d+)", RegexOptions.Multiline | RegexOptions.CultureInvariant))
            {
                if (long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long c))
                    total += c;
            }
            return (int)Math.Min(int.MaxValue, total);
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
