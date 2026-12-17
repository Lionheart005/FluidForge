using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Exports wall-patch surface gauge pressure fields from an OpenFOAM case (<c>constant/polyMesh</c> +
    /// latest <c>&lt;T&gt;/p</c>) into the pure-Core <see cref="SurfacePressureField"/> CSV contract.
    /// <para>
    /// Automatically detects pressure units from the OpenFOAM <c>dimensions</c> header:
    /// kinematic pressure <c>[0 2 -2 0 0 0 0]</c> (e.g. <c>simpleFoam</c>) is multiplied by
    /// <c>fluidDensityKgM3</c>, while static pressure <c>[1 -1 -2 0 0 0 0]</c> is used directly in Pa.
    /// OpenFOAM meter coordinates and m² areas are converted to mm (<c>× 1000</c>) and mm² (<c>× 1e6</c>),
    /// and fluid-outward face normals are negated to point from the solid into the fluid.
    /// </para>
    /// </summary>
    public static class OpenFoamWallPressureExporter
    {
        private sealed record BoundaryPatch(string Name, string Type, int NFaces, int StartFace);

        private static readonly Regex DimensionsRegex = new(
            @"dimensions\s*\[\s*(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s*\]\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex PointTupleRegex = new(
            @"\(\s*([0-9eE+\-.]+)\s+([0-9eE+\-.]+)\s+([0-9eE+\-.]+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex FaceEntryRegex = new(
            @"(\d+)\s*\(([^)]+)\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Best-effort export invoked after an OpenFOAM solve. Writes <c>surface_pressure.csv</c> in
        /// <paramref name="caseDirectory"/> and registers <see cref="ModelRecord.CfdWallPressureField"/>
        /// in <see cref="ModelRecord.Artifacts"/> when wall pressure data is available; never throws.
        /// </summary>
        public static bool TryExportToCase(
            string caseDirectory,
            OpenFoamOptions options,
            ModelRecord record,
            string? patchNameFilter = null)
        {
            if (string.IsNullOrWhiteSpace(caseDirectory) || options == null || record == null)
                return false;

            try
            {
                double rho = options.Density > 0f ? options.Density : 998.2;
                double pRefPa = 0.0;
                SurfacePressureField? field = ExtractFromCase(caseDirectory, rho, pRefPa, patchNameFilter);
                if (field == null || field.Faces.Count == 0)
                    return false;

                string csvPath = Path.Combine(caseDirectory, "surface_pressure.csv");
                field.WriteCsv(csvPath);
                record.Artifacts[ModelRecord.CfdWallPressureField] = csvPath;
                return true;
            }
            catch (Exception ex)
            {
                SimulationLog.Warning($"[OpenFOAM] Wall pressure field export skipped: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Extracts a <see cref="SurfacePressureField"/> from an OpenFOAM case directory.
        /// Returns <c>null</c> if <c>polyMesh</c> or the pressure field <c>p</c> is missing.
        /// </summary>
        /// <param name="caseDirectory">Root directory of the OpenFOAM case.</param>
        /// <param name="fluidDensityKgM3">Fluid density in kg/m³ (used when <c>p</c> has kinematic dimensions <c>[0 2 -2 0 0 0 0]</c>).</param>
        /// <param name="referencePressurePa">Reference pressure in Pa subtracted to form gauge pressure (default 0 Pa).</param>
        /// <param name="patchNameFilter">Optional specific patch name; when null/empty, all <c>type wall</c> patches are exported.</param>
        public static SurfacePressureField? ExtractFromCase(
            string caseDirectory,
            double fluidDensityKgM3,
            double referencePressurePa = 0.0,
            string? patchNameFilter = null)
        {
            if (string.IsNullOrWhiteSpace(caseDirectory) || !Directory.Exists(caseDirectory))
                return null;

            string polyMeshDir = Path.Combine(caseDirectory, "constant", "polyMesh");
            string pointsPath = Path.Combine(polyMeshDir, "points");
            string facesPath = Path.Combine(polyMeshDir, "faces");
            string boundaryPath = Path.Combine(polyMeshDir, "boundary");

            if (!File.Exists(pointsPath) || !File.Exists(facesPath) || !File.Exists(boundaryPath))
                return null;

            string? pFilePath = FindLatestPressureFile(caseDirectory);
            if (pFilePath == null)
                return null;

            string pText = StripComments(File.ReadAllText(pFilePath));
            bool? isKinematic = TryDetectIsKinematicPressure(pText);
            if (!isKinematic.HasValue)
                return null;

            if (isKinematic.Value && (!double.IsFinite(fluidDensityKgM3) || fluidDensityKgM3 <= 0.0))
                throw new InvalidOperationException($"OpenFOAM kinematic pressure export requires fluidDensityKgM3 > 0 (got {fluidDensityKgM3}).");

            List<BoundaryPatch> patches = ParseBoundaryFile(StripComments(File.ReadAllText(boundaryPath)));
            List<BoundaryPatch> selectedPatches = patches
                .Where(p => p.NFaces > 0 && (string.IsNullOrWhiteSpace(patchNameFilter)
                    ? p.Type.Equals("wall", StringComparison.OrdinalIgnoreCase)
                    : p.Name.Equals(patchNameFilter.Trim(), StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (selectedPatches.Count == 0)
                return null;

            List<(double X, double Y, double Z)> points = ParsePointsFile(StripComments(File.ReadAllText(pointsPath)));
            List<int[]> faces = ParseFacesFile(StripComments(File.ReadAllText(facesPath)));
            if (points.Count == 0 || faces.Count == 0)
                return null;

            string? boundaryFieldBody = ExtractNamedBlock(pText, "boundaryField");
            int[]? owners = null;
            double[]? internalFieldValues = null;
            double? internalFieldUniform = null;
            bool internalFieldLoaded = false;

            var exportedFaces = new List<SurfacePressureFace>();
            var exportedPatchNames = new List<string>();

            foreach (BoundaryPatch patch in selectedPatches)
            {
                double[]? rawPressures = null;
                string? patchBlock = boundaryFieldBody != null ? ExtractNamedBlock(boundaryFieldBody, patch.Name) : null;
                if (patchBlock != null)
                    rawPressures = TryParsePatchScalarValues(patchBlock, patch.NFaces);

                if (rawPressures == null)
                {
                    // zeroGradient (or wall patch without explicit boundary value): sample adjacent owner cell from internalField
                    if (!internalFieldLoaded)
                    {
                        internalFieldLoaded = true;
                        string ownerPath = Path.Combine(polyMeshDir, "owner");
                        if (File.Exists(ownerPath))
                            owners = ParseIntListFile(StripComments(File.ReadAllText(ownerPath)));
                        TryParseInternalField(pText, out internalFieldValues, out internalFieldUniform);
                    }

                    if (internalFieldUniform.HasValue)
                    {
                        rawPressures = new double[patch.NFaces];
                        Array.Fill(rawPressures, internalFieldUniform.Value);
                    }
                    else if (owners != null && internalFieldValues != null)
                    {
                        rawPressures = new double[patch.NFaces];
                        bool allValid = true;
                        for (int i = 0; i < patch.NFaces; i++)
                        {
                            int faceIdx = patch.StartFace + i;
                            if (faceIdx < 0 || faceIdx >= owners.Length) { allValid = false; break; }
                            int cellIdx = owners[faceIdx];
                            if (cellIdx < 0 || cellIdx >= internalFieldValues.Length) { allValid = false; break; }
                            rawPressures[i] = internalFieldValues[cellIdx];
                        }
                        if (!allValid) rawPressures = null;
                    }
                }

                if (rawPressures == null || rawPressures.Length != patch.NFaces)
                    continue;

                exportedPatchNames.Add(patch.Name);

                for (int i = 0; i < patch.NFaces; i++)
                {
                    int faceIdx = patch.StartFace + i;
                    if (faceIdx < 0 || faceIdx >= faces.Count)
                        continue;

                    int[] verts = faces[faceIdx];
                    if (verts.Length < 3)
                        continue;

                    if (!TryComputePolygonGeometryMm(verts, points, out double cxMm, out double cyMm, out double czMm,
                            out double nx, out double ny, out double nz, out double areaMm2))
                        continue;

                    double pRaw = rawPressures[i];
                    if (!double.IsFinite(pRaw))
                        continue;

                    double pGaugePa = isKinematic.Value
                        ? pRaw * fluidDensityKgM3 - referencePressurePa
                        : pRaw - referencePressurePa;

                    if (!double.IsFinite(pGaugePa))
                        continue;

                    exportedFaces.Add(new SurfacePressureFace(cxMm, cyMm, czMm, nx, ny, nz, areaMm2, pGaugePa));
                }
            }

            if (exportedFaces.Count == 0)
                return null;

            return new SurfacePressureField(
                sourceSolver: "OpenFOAM",
                patchName: string.Join(",", exportedPatchNames),
                referencePressurePa: referencePressurePa,
                isGaugePressure: true,
                faces: exportedFaces);
        }

        /// <summary>
        /// Parses the OpenFOAM <c>dimensions [m l t ...];</c> line to distinguish kinematic pressure
        /// <c>[0 2 -2 0 0 0 0]</c> (returns <c>true</c>) from static pressure <c>[1 -1 -2 0 0 0 0]</c>
        /// (returns <c>false</c>). Returns <c>null</c> if missing or unrecognized.
        /// </summary>
        internal static bool? TryDetectIsKinematicPressure(string pFileText)
        {
            Match m = DimensionsRegex.Match(pFileText);
            if (!m.Success)
                return null;

            int d0 = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int d1 = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int d2 = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);

            if (d0 == 0 && d1 == 2 && d2 == -2)
                return true;
            if (d0 == 1 && d1 == -1 && d2 == -2)
                return false;

            return null;
        }

        private static string? FindLatestPressureFile(string caseDirectory)
        {
            string? bestPath = null;
            double bestTime = double.NegativeInfinity;

            foreach (string dir in Directory.EnumerateDirectories(caseDirectory))
            {
                string name = Path.GetFileName(dir);
                if (!double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) || !double.IsFinite(t))
                    continue;

                string candidate = Path.Combine(dir, "p");
                if (!File.Exists(candidate))
                    continue;

                if (t > bestTime)
                {
                    bestTime = t;
                    bestPath = candidate;
                }
            }

            return bestPath;
        }

        /// <summary>
        /// Computes centroid (mm), area (mm²), and solid→fluid unit normal of an OpenFOAM boundary polygon.
        /// OpenFOAM boundary faces are wound outward from the fluid owner cell (fluid → solid), so the
        /// resulting right-hand-rule normal is negated to point from solid → fluid.
        /// </summary>
        private static bool TryComputePolygonGeometryMm(
            int[] verts,
            IReadOnlyList<(double X, double Y, double Z)> pointsM,
            out double cxMm,
            out double cyMm,
            out double czMm,
            out double nx,
            out double ny,
            out double nz,
            out double areaMm2)
        {
            cxMm = cyMm = czMm = nx = ny = nz = areaMm2 = 0.0;
            int k = verts.Length;

            double avgX = 0.0, avgY = 0.0, avgZ = 0.0;
            for (int i = 0; i < k; i++)
            {
                int idx = verts[i];
                if (idx < 0 || idx >= pointsM.Count) return false;
                var pt = pointsM[idx];
                avgX += pt.X * 1000.0;
                avgY += pt.Y * 1000.0;
                avgZ += pt.Z * 1000.0;
            }
            avgX /= k; avgY /= k; avgZ /= k;

            double sx = 0.0, sy = 0.0, sz = 0.0;
            double wSum = 0.0;
            double wx = 0.0, wy = 0.0, wz = 0.0;

            for (int i = 0; i < k; i++)
            {
                var pA = pointsM[verts[i]];
                var pB = pointsM[verts[(i + 1) % k]];

                double ax = pA.X * 1000.0, ay = pA.Y * 1000.0, az = pA.Z * 1000.0;
                double bx = pB.X * 1000.0, by = pB.Y * 1000.0, bz = pB.Z * 1000.0;

                double ux = ax - avgX, uy = ay - avgY, uz = az - avgZ;
                double vx = bx - avgX, vy = by - avgY, vz = bz - avgZ;

                double tx = 0.5 * (uy * vz - uz * vy);
                double ty = 0.5 * (uz * vx - ux * vz);
                double tz = 0.5 * (ux * vy - uy * vx);
                double tArea = Math.Sqrt(tx * tx + ty * ty + tz * tz);

                sx += tx; sy += ty; sz += tz;
                if (tArea > 0.0)
                {
                    wSum += tArea;
                    wx += tArea * (avgX + ax + bx) / 3.0;
                    wy += tArea * (avgY + ay + by) / 3.0;
                    wz += tArea * (avgZ + az + bz) / 3.0;
                }
            }

            areaMm2 = Math.Sqrt(sx * sx + sy * sy + sz * sz);
            if (areaMm2 <= 1e-12 || !double.IsFinite(areaMm2))
                return false;

            // Negate fluid-outward normal to obtain solid-outward normal (solid -> fluid).
            nx = -sx / areaMm2;
            ny = -sy / areaMm2;
            nz = -sz / areaMm2;

            if (wSum > 1e-12)
            {
                cxMm = wx / wSum;
                cyMm = wy / wSum;
                czMm = wz / wSum;
            }
            else
            {
                cxMm = avgX; cyMm = avgY; czMm = avgZ;
            }

            return double.IsFinite(cxMm) && double.IsFinite(cyMm) && double.IsFinite(czMm);
        }

        private static List<(double X, double Y, double Z)> ParsePointsFile(string text)
        {
            string body = ExtractOuterListBody(text);
            var list = new List<(double, double, double)>();
            foreach (Match m in PointTupleRegex.Matches(body))
            {
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                    double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                {
                    list.Add((x, y, z));
                }
            }
            return list;
        }

        private static List<int[]> ParseFacesFile(string text)
        {
            string body = ExtractOuterListBody(text);
            var list = new List<int[]>();
            foreach (Match m in FaceEntryRegex.Matches(body))
            {
                string[] tokens = m.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var verts = new int[tokens.Length];
                bool ok = true;
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (!int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out verts[i]))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok && verts.Length >= 3)
                    list.Add(verts);
            }
            return list;
        }

        private static int[] ParseIntListFile(string text)
        {
            string body = ExtractOuterListBody(text);
            string[] tokens = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var values = new List<int>(tokens.Length);
            foreach (string t in tokens)
            {
                if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    values.Add(v);
            }
            return values.ToArray();
        }

        private static List<BoundaryPatch> ParseBoundaryFile(string text)
        {
            string body = ExtractOuterListBody(text);
            var patches = new List<BoundaryPatch>();

            int pos = 0;
            while (pos < body.Length)
            {
                while (pos < body.Length && char.IsWhiteSpace(body[pos])) pos++;
                if (pos >= body.Length) break;

                int nameStart = pos;
                while (pos < body.Length && !char.IsWhiteSpace(body[pos]) && body[pos] != '{') pos++;
                string patchName = body.Substring(nameStart, pos - nameStart).Trim();

                while (pos < body.Length && char.IsWhiteSpace(body[pos])) pos++;
                if (pos >= body.Length || body[pos] != '{') break;

                int blockStart = pos + 1;
                int depth = 1;
                pos++;
                while (pos < body.Length && depth > 0)
                {
                    if (body[pos] == '{') depth++;
                    else if (body[pos] == '}') depth--;
                    pos++;
                }

                string block = body.Substring(blockStart, pos - blockStart - 1);
                Match typeM = Regex.Match(block, @"\btype\s+([^\s;]+)\s*;", RegexOptions.CultureInvariant);
                Match nFacesM = Regex.Match(block, @"\bnFaces\s+(\d+)\s*;", RegexOptions.CultureInvariant);
                Match startFaceM = Regex.Match(block, @"\bstartFace\s+(\d+)\s*;", RegexOptions.CultureInvariant);

                if (patchName.Length > 0 && typeM.Success && nFacesM.Success && startFaceM.Success)
                {
                    patches.Add(new BoundaryPatch(
                        patchName,
                        typeM.Groups[1].Value.Trim(),
                        int.Parse(nFacesM.Groups[1].Value, CultureInfo.InvariantCulture),
                        int.Parse(startFaceM.Groups[1].Value, CultureInfo.InvariantCulture)));
                }
            }

            return patches;
        }

        private static double[]? TryParsePatchScalarValues(string patchBlock, int expectedCount)
        {
            Match uniformM = Regex.Match(patchBlock, @"\bvalue\s+uniform\s+([0-9eE+\-.]+)\s*;", RegexOptions.CultureInvariant);
            if (uniformM.Success && double.TryParse(uniformM.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double uVal))
            {
                var arr = new double[expectedCount];
                Array.Fill(arr, uVal);
                return arr;
            }

            Match nonUniformM = Regex.Match(
                patchBlock,
                @"\bvalue\s+nonuniform\s+List<scalar>\s*(\d+)\s*\(([^)]*)\)",
                RegexOptions.CultureInvariant | RegexOptions.Singleline);
            if (nonUniformM.Success)
            {
                string[] tokens = nonUniformM.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == expectedCount)
                {
                    var arr = new double[expectedCount];
                    for (int i = 0; i < expectedCount; i++)
                    {
                        if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]))
                            return null;
                    }
                    return arr;
                }
            }

            return null;
        }

        private static void TryParseInternalField(string pText, out double[]? nonUniform, out double? uniform)
        {
            nonUniform = null;
            uniform = null;

            Match uniformM = Regex.Match(pText, @"\binternalField\s+uniform\s+([0-9eE+\-.]+)\s*;", RegexOptions.CultureInvariant);
            if (uniformM.Success && double.TryParse(uniformM.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double uVal))
            {
                uniform = uVal;
                return;
            }

            Match nonUniformM = Regex.Match(
                pText,
                @"\binternalField\s+nonuniform\s+List<scalar>\s*(\d+)\s*\(([^)]*)\)",
                RegexOptions.CultureInvariant | RegexOptions.Singleline);
            if (nonUniformM.Success)
            {
                string[] tokens = nonUniformM.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var arr = new double[tokens.Length];
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]))
                        return;
                }
                nonUniform = arr;
            }
        }

        private static string ExtractOuterListBody(string text)
        {
            // Skip FoamFile { ... } header block if present
            int startSearch = 0;
            Match header = Regex.Match(text, @"\bFoamFile\s*\{", RegexOptions.CultureInvariant);
            if (header.Success)
            {
                int pos = header.Index + header.Length;
                int depth = 1;
                while (pos < text.Length && depth > 0)
                {
                    if (text[pos] == '{') depth++;
                    else if (text[pos] == '}') depth--;
                    pos++;
                }
                startSearch = pos;
            }

            int openParen = text.IndexOf('(', startSearch);
            int closeParen = text.LastIndexOf(')');
            if (openParen < 0 || closeParen <= openParen)
                return string.Empty;

            return text.Substring(openParen + 1, closeParen - openParen - 1);
        }

        private static string? ExtractNamedBlock(string text, string blockName)
        {
            Match m = Regex.Match(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(blockName)}\s*\{{", RegexOptions.CultureInvariant);
            if (!m.Success)
                return null;

            int pos = m.Index + m.Length;
            int start = pos;
            int depth = 1;
            while (pos < text.Length && depth > 0)
            {
                if (text[pos] == '{') depth++;
                else if (text[pos] == '}') depth--;
                pos++;
            }

            return depth == 0 ? text.Substring(start, pos - start - 1) : null;
        }

        private static string StripComments(string text)
        {
            string noBlock = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            return Regex.Replace(noBlock, @"//[^\r\n]*", string.Empty);
        }
    }
}
