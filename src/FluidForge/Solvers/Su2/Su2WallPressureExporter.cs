using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FluidForge.Core;

namespace FluidForge.Solvers.Su2
{
    /// <summary>
    /// Exports wall-surface gauge pressure fields from SU2 <c>surface.vtu</c> (or <c>surface_flow.vtu</c>)
    /// into the pure-Core <see cref="SurfacePressureField"/> CSV contract.
    /// <para>
    /// Always produces <b>gauge pressure</b> (<c>p - p_ref</c>, or <c>0.5 * rhoInf * UInf^2 * Cp</c> when
    /// <c>Pressure_Coefficient</c> is available) so atmospheric pressure never introduces a hydrostatic offset.
    /// Converts SU2 meter coordinates and m² areas to mm (<c>× 1000</c>) and mm² (<c>× 1e6</c>).
    /// </para>
    /// </summary>
    public static class Su2WallPressureExporter
    {
        public const double DefaultReferencePressurePa = 101325.0;

        /// <summary>
        /// Best-effort export invoked after a 3D SU2 solve. Writes <c>surface_pressure.csv</c> in
        /// <paramref name="workingDirectory"/> and registers <see cref="ModelRecord.CfdWallPressureField"/>
        /// in <see cref="ModelRecord.Artifacts"/> when 3D surface pressure data is available; never throws.
        /// </summary>
        public static bool TryExportFromDirectory(
            string workingDirectory,
            FlowConditions flow,
            Su2SolverOptions options,
            ModelRecord record,
            string? archiveSuffix = null)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) || flow == null || options == null || record == null)
                return false;

            if (options.Dimensions == 2)
                return false;

            try
            {
                string[] vtuCandidates = { "surface.vtu", "surface_flow.vtu" };
                string? vtuPath = null;
                foreach (string name in vtuCandidates)
                {
                    string candidate = Path.Combine(workingDirectory, name);
                    if (File.Exists(candidate))
                    {
                        vtuPath = candidate;
                        break;
                    }
                }

                if (vtuPath == null)
                    return false;

                double dynamicPressurePa = 0.5 * flow.Density * flow.Velocity * flow.Velocity;
                SurfacePressureField? field = ExtractFromVtu(
                    vtuPath,
                    dynamicPressurePa: dynamicPressurePa,
                    referencePressurePa: DefaultReferencePressurePa,
                    lengthScaleToMm: 1000.0);

                if (field == null || field.Faces.Count == 0)
                    return false;

                string fileName = string.IsNullOrWhiteSpace(archiveSuffix)
                    ? "surface_pressure.csv"
                    : $"surface_pressure{archiveSuffix}.csv";
                string csvPath = Path.Combine(workingDirectory, fileName);
                field.WriteCsv(csvPath);
                record.Artifacts[ModelRecord.CfdWallPressureField] = csvPath;
                return true;
            }
            catch (Exception ex)
            {
                SimulationLog.Warning($"[SU2] Wall pressure field export skipped: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Extracts a gauge <see cref="SurfacePressureField"/> from an SU2 3D surface <c>.vtu</c> file
        /// (ASCII or appended binary).
        /// <para>
        /// Prefers <c>Pressure_Coefficient</c> (<c>p_gauge = qInf * Cp</c>) when <paramref name="dynamicPressurePa"/> &gt; 0
        /// and the array is present; otherwise falls back to <c>Pressure</c> (<c>p_gauge = p - referencePressurePa</c>).
        /// </para>
        /// </summary>
        public static SurfacePressureField? ExtractFromVtu(
            string vtuPath,
            double dynamicPressurePa,
            double referencePressurePa = DefaultReferencePressurePa,
            double lengthScaleToMm = 1000.0,
            string patchName = "Wall")
        {
            if (string.IsNullOrWhiteSpace(vtuPath) || !File.Exists(vtuPath))
                return null;
            if (!double.IsFinite(lengthScaleToMm) || lengthScaleToMm <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(lengthScaleToMm), "lengthScaleToMm must be finite and > 0.");

            byte[] fileBytes = File.ReadAllBytes(vtuPath);
            int appIdx = Su2SurfaceAnalyzer.FindAsciiBytesIgnoreCase(fileBytes, "<AppendedData");
            int underscoreByteIdx = appIdx >= 0 ? Array.IndexOf(fileBytes, (byte)'_', appIdx) : -1;

            int headerLength = appIdx >= 0 ? appIdx : fileBytes.Length;
            string headerXml = Encoding.UTF8.GetString(fileBytes, 0, headerLength);

            bool isHeader64 = headerXml.Contains("header_type=\"UInt64\"", StringComparison.OrdinalIgnoreCase)
                              || headerXml.Contains("header_type='UInt64'", StringComparison.OrdinalIgnoreCase);

            if (!Su2SurfaceAnalyzer.TryExtractSection(headerXml, "Points", out string pointsSection))
                return null;
            if (!Su2SurfaceAnalyzer.TryExtractSection(headerXml, "Cells", out string cellsSection))
                return null;
            if (!Su2SurfaceAnalyzer.TryExtractSection(headerXml, "PointData", out string pointDataSection))
                return null;

            List<Su2SurfaceAnalyzer.VtuDataArrayTag> pointsArrays = Su2SurfaceAnalyzer.ParseDataArrays(pointsSection);
            if (pointsArrays.Count == 0) return null;

            List<Su2SurfaceAnalyzer.VtuDataArrayTag> cellArrays = Su2SurfaceAnalyzer.ParseDataArrays(cellsSection);
            var connTag = Su2SurfaceAnalyzer.FindDataArray(cellArrays, "connectivity");
            var offsetsTag = Su2SurfaceAnalyzer.FindDataArray(cellArrays, "offsets");
            var typesTag = Su2SurfaceAnalyzer.FindDataArray(cellArrays, "types");
            if (connTag == null || offsetsTag == null || typesTag == null)
                return null;

            List<Su2SurfaceAnalyzer.VtuDataArrayTag> pointArrays = Su2SurfaceAnalyzer.ParseDataArrays(pointDataSection);
            var cpTag = Su2SurfaceAnalyzer.FindDataArray(pointArrays, "Pressure_Coefficient");
            var pTag = Su2SurfaceAnalyzer.FindDataArray(pointArrays, "Pressure");

            bool useCp = cpTag != null && double.IsFinite(dynamicPressurePa) && dynamicPressurePa > 0.0;
            if (!useCp && pTag == null)
                return null;

            double[]? points = Su2SurfaceAnalyzer.ReadDoubleArray(pointsArrays[0], fileBytes, underscoreByteIdx, isHeader64);
            long[]? connectivity = Su2SurfaceAnalyzer.ReadLongArray(connTag, fileBytes, underscoreByteIdx, isHeader64);
            long[]? offsets = Su2SurfaceAnalyzer.ReadLongArray(offsetsTag, fileBytes, underscoreByteIdx, isHeader64);
            long[]? types = Su2SurfaceAnalyzer.ReadLongArray(typesTag, fileBytes, underscoreByteIdx, isHeader64);
            double[]? nodalScalar = Su2SurfaceAnalyzer.ReadDoubleArray(useCp ? cpTag! : pTag!, fileBytes, underscoreByteIdx, isHeader64);

            if (points == null || connectivity == null || offsets == null || types == null || nodalScalar == null)
                return null;
            if (points.Length < 3 || points.Length % 3 != 0)
                return null;

            int numPoints = points.Length / 3;
            if (nodalScalar.Length < numPoints)
                return null;

            int numCells = Math.Min(offsets.Length, types.Length);
            if (numCells == 0)
                return null;

            // Collect raw triangles first so we can orient normals consistently outward for closed bodies.
            var rawTris = new List<(double Cx, double Cy, double Cz, double Sx, double Sy, double Sz, double Area, double PressurePa)>();
            double meanX = 0.0, meanY = 0.0, meanZ = 0.0, totalArea = 0.0;

            for (int c = 0; c < numCells; c++)
            {
                long start = c == 0 ? 0 : offsets[c - 1];
                long end = offsets[c];
                if (start < 0 || end > connectivity.Length)
                    continue;

                long cellType = types[c];
                long vCount = end - start;
                if (cellType == 5 && vCount >= 3)
                {
                    TryAddTriangle(
                        connectivity[start], connectivity[start + 1], connectivity[start + 2],
                        numPoints, points, nodalScalar, useCp, dynamicPressurePa, referencePressurePa, lengthScaleToMm,
                        rawTris, ref meanX, ref meanY, ref meanZ, ref totalArea);
                }
                else if (cellType == 9 && vCount >= 4)
                {
                    TryAddTriangle(
                        connectivity[start], connectivity[start + 1], connectivity[start + 2],
                        numPoints, points, nodalScalar, useCp, dynamicPressurePa, referencePressurePa, lengthScaleToMm,
                        rawTris, ref meanX, ref meanY, ref meanZ, ref totalArea);
                    TryAddTriangle(
                        connectivity[start], connectivity[start + 2], connectivity[start + 3],
                        numPoints, points, nodalScalar, useCp, dynamicPressurePa, referencePressurePa, lengthScaleToMm,
                        rawTris, ref meanX, ref meanY, ref meanZ, ref totalArea);
                }
            }

            if (rawTris.Count == 0 || totalArea <= 1e-12)
                return null;

            meanX /= totalArea;
            meanY /= totalArea;
            meanZ /= totalArea;

            double signedVol = 0.0;
            double maxDist = 0.0;
            foreach (var tri in rawTris)
            {
                double rx = tri.Cx - meanX;
                double ry = tri.Cy - meanY;
                double rz = tri.Cz - meanZ;
                signedVol += (rx * tri.Sx + ry * tri.Sy + rz * tri.Sz) / 3.0;
                double d = Math.Sqrt(rx * rx + ry * ry + rz * rz);
                if (d > maxDist) maxDist = d;
            }

            // For closed 3D bodies, signedVol < 0 indicates inward-pointing triangle winding; flip to solid -> fluid.
            // For open planar patches (signedVol ~ 0), preserve native winding.
            double orient = signedVol < -1e-9 * totalArea * Math.Max(maxDist, 1.0) ? -1.0 : 1.0;

            var faces = new List<SurfacePressureFace>(rawTris.Count);
            foreach (var tri in rawTris)
            {
                double nx = orient * tri.Sx / tri.Area;
                double ny = orient * tri.Sy / tri.Area;
                double nz = orient * tri.Sz / tri.Area;
                faces.Add(new SurfacePressureFace(tri.Cx, tri.Cy, tri.Cz, nx, ny, nz, tri.Area, tri.PressurePa));
            }

            return new SurfacePressureField(
                sourceSolver: "SU2",
                patchName: patchName,
                referencePressurePa: useCp ? 0.0 : referencePressurePa,
                isGaugePressure: true,
                faces: faces);
        }

        private static void TryAddTriangle(
            long i0, long i1, long i2,
            int numPoints,
            double[] points,
            double[] nodalScalar,
            bool useCp,
            double dynamicPressurePa,
            double referencePressurePa,
            double scaleToMm,
            List<(double Cx, double Cy, double Cz, double Sx, double Sy, double Sz, double Area, double PressurePa)> tris,
            ref double meanX, ref double meanY, ref double meanZ, ref double totalArea)
        {
            if (i0 < 0 || i0 >= numPoints || i1 < 0 || i1 >= numPoints || i2 < 0 || i2 >= numPoints)
                return;

            double x0 = points[i0 * 3] * scaleToMm, y0 = points[i0 * 3 + 1] * scaleToMm, z0 = points[i0 * 3 + 2] * scaleToMm;
            double x1 = points[i1 * 3] * scaleToMm, y1 = points[i1 * 3 + 1] * scaleToMm, z1 = points[i1 * 3 + 2] * scaleToMm;
            double x2 = points[i2 * 3] * scaleToMm, y2 = points[i2 * 3 + 1] * scaleToMm, z2 = points[i2 * 3 + 2] * scaleToMm;

            double ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
            double vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;

            double sx = 0.5 * (uy * vz - uz * vy);
            double sy = 0.5 * (uz * vx - ux * vz);
            double sz = 0.5 * (ux * vy - uy * vx);
            double area = Math.Sqrt(sx * sx + sy * sy + sz * sz);
            if (area <= 1e-12 || !double.IsFinite(area))
                return;

            double s0 = nodalScalar[i0], s1 = nodalScalar[i1], s2 = nodalScalar[i2];
            if (!double.IsFinite(s0) || !double.IsFinite(s1) || !double.IsFinite(s2))
                return;

            double sAvg = (s0 + s1 + s2) / 3.0;
            double pGaugePa = useCp
                ? dynamicPressurePa * sAvg
                : sAvg - referencePressurePa;

            if (!double.IsFinite(pGaugePa))
                return;

            double cx = (x0 + x1 + x2) / 3.0;
            double cy = (y0 + y1 + y2) / 3.0;
            double cz = (z0 + z1 + z2) / 3.0;

            tris.Add((cx, cy, cz, sx, sy, sz, area, pGaugePa));
            meanX += cx * area;
            meanY += cy * area;
            meanZ += cz * area;
            totalArea += area;
        }
    }
}
