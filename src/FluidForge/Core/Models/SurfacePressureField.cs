using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FluidForge.Core
{
    /// <summary>
    /// Single wetted wall face sample in a solver-agnostic CFD surface pressure field.
    /// <para>
    /// <b>Sign convention:</b> <c>(Nx, Ny, Nz)</c> is the unit outward normal pointing <b>from the solid into the fluid</b>.
    /// A positive gauge overpressure (<c>PressurePa &gt; 0</c>) pushes in direction <c>-n</c> onto the solid surface,
    /// matching the standard structural distributed-pressure convention (positive pressure = compression into the solid).
    /// </para>
    /// </summary>
    /// <param name="XMm">Face centroid X coordinate in millimeters.</param>
    /// <param name="YMm">Face centroid Y coordinate in millimeters.</param>
    /// <param name="ZMm">Face centroid Z coordinate in millimeters.</param>
    /// <param name="Nx">Unit outward normal X component (solid → fluid).</param>
    /// <param name="Ny">Unit outward normal Y component (solid → fluid).</param>
    /// <param name="Nz">Unit outward normal Z component (solid → fluid).</param>
    /// <param name="AreaMm2">Face area in square millimeters (&gt; 0).</param>
    /// <param name="PressurePa">Surface gauge pressure <c>p - p_ref</c> in Pascals (Pa).</param>
    public sealed record SurfacePressureFace(
        double XMm,
        double YMm,
        double ZMm,
        double Nx,
        double Ny,
        double Nz,
        double AreaMm2,
        double PressurePa);

    /// <summary>
    /// Pure-Core exchange contract for 1-way CFD → structural spatial surface pressure coupling.
    /// Carries face-centered gauge pressures (Pa), centroids (mm), outward solid→fluid unit normals,
    /// and face areas (mm²) with CSV persistence and resultant force/moment integration.
    /// </summary>
    public sealed class SurfacePressureField
    {
        /// <summary>
        /// Canonical <see cref="ModelRecord.Artifacts"/> key for exported CFD wall pressure CSV files.
        /// </summary>
        public const string CfdWallPressureField = ModelRecord.CfdWallPressureField;

        private const string CsvHeader = "x_mm,y_mm,z_mm,nx,ny,nz,area_mm2,pressure_pa";

        public string SourceSolver { get; init; } = string.Empty;
        public string PatchName { get; init; } = string.Empty;
        public double ReferencePressurePa { get; init; }
        public bool IsGaugePressure { get; init; } = true;
        public IReadOnlyList<SurfacePressureFace> Faces { get; init; } = Array.Empty<SurfacePressureFace>();

        public SurfacePressureField()
        {
        }

        public SurfacePressureField(
            string sourceSolver,
            string patchName,
            double referencePressurePa,
            bool isGaugePressure,
            IReadOnlyList<SurfacePressureFace> faces)
        {
            SourceSolver = sourceSolver ?? string.Empty;
            PatchName = patchName ?? string.Empty;
            ReferencePressurePa = referencePressurePa;
            IsGaugePressure = isGaugePressure;
            Faces = faces ?? throw new ArgumentNullException(nameof(faces));
        }

        /// <summary>
        /// Computes the resultant pressure force vector <c>Σ (-p · 1e-6 · A · n)</c> in Newtons (N).
        /// </summary>
        public double[] ComputeResultantForceN()
        {
            double fx = 0.0, fy = 0.0, fz = 0.0;
            foreach (SurfacePressureFace face in Faces)
            {
                double fMag = -face.PressurePa * 1e-6 * face.AreaMm2;
                fx += fMag * face.Nx;
                fy += fMag * face.Ny;
                fz += fMag * face.Nz;
            }
            return new[] { fx, fy, fz };
        }

        /// <summary>
        /// Computes the resultant pressure moment vector <c>Σ (x - o) × f</c> in N·mm about the
        /// reference point <c>(ox, oy, oz)</c> in mm, where <c>f = -p · 1e-6 · A · n</c> (N).
        /// </summary>
        public double[] ComputeResultantMomentNmm(double ox, double oy, double oz)
        {
            double mx = 0.0, my = 0.0, mz = 0.0;
            foreach (SurfacePressureFace face in Faces)
            {
                double fMag = -face.PressurePa * 1e-6 * face.AreaMm2;
                double fx = fMag * face.Nx;
                double fy = fMag * face.Ny;
                double fz = fMag * face.Nz;

                double rx = face.XMm - ox;
                double ry = face.YMm - oy;
                double rz = face.ZMm - oz;

                mx += ry * fz - rz * fy;
                my += rz * fx - rx * fz;
                mz += rx * fy - ry * fx;
            }
            return new[] { mx, my, mz };
        }

        /// <summary>
        /// Writes this pressure field to a UTF-8 CSV file with metadata header comments.
        /// </summary>
        public void WriteCsv(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);

            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.WriteLine($"# SourceSolver={SourceSolver}");
            writer.WriteLine($"# PatchName={PatchName}");
            writer.WriteLine(FormattableString.Invariant($"# ReferencePressurePa={ReferencePressurePa:G17}"));
            writer.WriteLine($"# IsGaugePressure={(IsGaugePressure ? "true" : "false")}");
            writer.WriteLine(CsvHeader);

            foreach (SurfacePressureFace f in Faces)
            {
                writer.WriteLine(FormattableString.Invariant(
                    $"{f.XMm:G17},{f.YMm:G17},{f.ZMm:G17},{f.Nx:G17},{f.Ny:G17},{f.Nz:G17},{f.AreaMm2:G17},{f.PressurePa:G17}"));
            }
        }

        /// <summary>
        /// Reads a <see cref="SurfacePressureField"/> from a CSV file written by <see cref="WriteCsv"/>.
        /// </summary>
        public static SurfacePressureField ReadCsv(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Surface pressure field CSV not found: '{path}'.", path);

            string sourceSolver = string.Empty;
            string patchName = string.Empty;
            double referencePressurePa = 0.0;
            bool isGaugePressure = true;
            bool headerSeen = false;
            var faces = new List<SurfacePressureFace>();

            int lineNum = 0;
            foreach (string rawLine in File.ReadLines(path))
            {
                lineNum++;
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                if (line.StartsWith('#'))
                {
                    string meta = line.Substring(1).Trim();
                    int eq = meta.IndexOf('=');
                    if (eq > 0)
                    {
                        string key = meta.Substring(0, eq).Trim();
                        string val = meta.Substring(eq + 1).Trim();
                        if (key.Equals("SourceSolver", StringComparison.OrdinalIgnoreCase))
                            sourceSolver = val;
                        else if (key.Equals("PatchName", StringComparison.OrdinalIgnoreCase))
                            patchName = val;
                        else if (key.Equals("ReferencePressurePa", StringComparison.OrdinalIgnoreCase)
                                 && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double pRef)
                                 && double.IsFinite(pRef))
                            referencePressurePa = pRef;
                        else if (key.Equals("IsGaugePressure", StringComparison.OrdinalIgnoreCase)
                                 && bool.TryParse(val, out bool isGauge))
                            isGaugePressure = isGauge;
                    }
                    continue;
                }

                if (!headerSeen && line.StartsWith("x_mm", StringComparison.OrdinalIgnoreCase))
                {
                    headerSeen = true;
                    continue;
                }

                string[] parts = line.Split(',');
                if (parts.Length < 8)
                {
                    throw new FormatException(
                        $"Invalid surface pressure CSV row at line {lineNum} in '{path}': expected 8 columns, got {parts.Length}.");
                }

                if (!TryParseFinite(parts[0], out double x) ||
                    !TryParseFinite(parts[1], out double y) ||
                    !TryParseFinite(parts[2], out double z) ||
                    !TryParseFinite(parts[3], out double nx) ||
                    !TryParseFinite(parts[4], out double ny) ||
                    !TryParseFinite(parts[5], out double nz) ||
                    !TryParseFinite(parts[6], out double area) ||
                    !TryParseFinite(parts[7], out double pressure))
                {
                    throw new FormatException(
                        $"Non-numeric or non-finite value at line {lineNum} in '{path}'.");
                }

                if (area <= 0.0)
                    continue;

                double nLen = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (nLen <= 1e-12)
                    continue;

                faces.Add(new SurfacePressureFace(x, y, z, nx / nLen, ny / nLen, nz / nLen, area, pressure));
            }

            return new SurfacePressureField(sourceSolver, patchName, referencePressurePa, isGaugePressure, faces);
        }

        private static bool TryParseFinite(string token, out double value)
            => double.TryParse(token.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }
}
