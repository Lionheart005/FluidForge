using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>
    /// Native C# ZLib-compressed binary VTK XML <c>ImageData</c> (<c>.vti</c>) writer for topology optimization density
    /// fields (<c>field.topopt.density</c>, WP 7.5-FEM.1 / WP 7.5-FEM.2c).
    /// <para>
    /// Writes <c>Float32</c> cell data (and optional <c>UInt8</c> <c>non_design</c> mask) into
    /// <c>&lt;AppendedData encoding="raw"&gt;</c> using <c>vtkZLibDataCompressor</c> (<see cref="CalculixVtuWriter.CompressVtkZLib"/>).
    /// Zero uncompressed ASCII dumps and zero external dependencies. Compatible with ParaView and PyVista.
    /// </para>
    /// </summary>
    public static class VtiDensityWriter
    {
        private sealed record AppendedArray(string Type, string Name, int Components, byte[] Payload);

        /// <summary>
        /// Writes a <see cref="VoxelDensityField"/> to a ZLib-compressed binary VTK XML <c>.vti</c> file.
        /// Cell data arrays include <c>density</c> (<c>Float32</c>), optional <c>design_x</c> (<c>Float32</c>),
        /// and optional <c>non_design</c> (<c>UInt8</c>).
        /// </summary>
        public static void Write(string vtiPath, VoxelDensityField field, byte[]? nonDesignMask = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(vtiPath);
            ArgumentNullException.ThrowIfNull(field);
            if (nonDesignMask != null && nonDesignMask.Length != field.VoxelCount)
                throw new ArgumentException($"nonDesignMask length ({nonDesignMask.Length}) must equal VoxelCount ({field.VoxelCount}).", nameof(nonDesignMask));

            var cellData = new List<AppendedArray>
            {
                new("Float32", "density", 1, EncodeFloats(field.PrintedDensity))
            };
            if (field.DesignVariableX != null)
                cellData.Add(new("Float32", "design_x", 1, EncodeFloats(field.DesignVariableX)));
            if (nonDesignMask != null)
                cellData.Add(new("UInt8", "non_design", 1, nonDesignMask));

            var blobs = cellData.Select(a => CalculixVtuWriter.CompressVtkZLib(a.Payload)).ToList();
            var offsets = new long[cellData.Count];
            long running = 0;
            for (int i = 0; i < cellData.Count; i++)
            {
                offsets[i] = running;
                running += blobs[i].Length;
            }

            // VTK ImageData Direction is the 3x3 build-to-world rotation matrix R^T (columns = build axes in world frame),
            // and Origin is the world position of grid point (0, 0, 0): Origin_world = R^T * Origin_build.
            double[] r = field.BuildRotation;
            double ox = r[0] * field.OriginMm[0] + r[3] * field.OriginMm[1] + r[6] * field.OriginMm[2];
            double oy = r[1] * field.OriginMm[0] + r[4] * field.OriginMm[1] + r[7] * field.OriginMm[2];
            double oz = r[2] * field.OriginMm[0] + r[5] * field.OriginMm[1] + r[8] * field.OriginMm[2];

            // Row-major R^T = [r0, r3, r6, r1, r4, r7, r2, r5, r8]
            double[] dir = { r[0], r[3], r[6], r[1], r[4], r[7], r[2], r[5], r[8] };
            bool isIdentity = Math.Abs(r[0] - 1.0) < 1e-12 && Math.Abs(r[4] - 1.0) < 1e-12 && Math.Abs(r[8] - 1.0) < 1e-12
                && Math.Abs(r[1]) < 1e-12 && Math.Abs(r[2]) < 1e-12 && Math.Abs(r[3]) < 1e-12
                && Math.Abs(r[5]) < 1e-12 && Math.Abs(r[6]) < 1e-12 && Math.Abs(r[7]) < 1e-12;

            string? outDir = Path.GetDirectoryName(vtiPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            double h = field.VoxelSizeMm;
            var xml = new StringBuilder();
            xml.Append("<?xml version=\"1.0\"?>\n");
            xml.Append("<VTKFile type=\"ImageData\" version=\"0.1\" byte_order=\"LittleEndian\" header_type=\"UInt32\" compressor=\"vtkZLibDataCompressor\">\n");
            xml.Append(Inv($"  <ImageData WholeExtent=\"0 {field.Nx} 0 {field.Ny} 0 {field.Nz}\" Origin=\"{ox:G17} {oy:G17} {oz:G17}\" Spacing=\"{h:G17} {h:G17} {h:G17}\""));
            if (!isIdentity)
            {
                xml.Append(" Direction=\"");
                for (int i = 0; i < 9; i++)
                {
                    if (i > 0) xml.Append(' ');
                    xml.Append(dir[i].ToString("G17", CultureInfo.InvariantCulture));
                }
                xml.Append('"');
            }
            xml.Append(">\n");
            xml.Append(Inv($"    <Piece Extent=\"0 {field.Nx} 0 {field.Ny} 0 {field.Nz}\">\n"));
            xml.Append("      <CellData Scalars=\"density\">\n");
            for (int i = 0; i < cellData.Count; i++)
            {
                AppendedArray a = cellData[i];
                xml.Append(Inv($"        <DataArray type=\"{a.Type}\" Name=\"{a.Name}\" NumberOfComponents=\"{a.Components}\" format=\"appended\" offset=\"{offsets[i]}\"/>\n"));
            }
            xml.Append("      </CellData>\n");
            xml.Append("    </Piece>\n");
            xml.Append("  </ImageData>\n");
            xml.Append("  <AppendedData encoding=\"raw\">\n   _");

            using var fs = new FileStream(vtiPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] head = Encoding.ASCII.GetBytes(xml.ToString());
            fs.Write(head, 0, head.Length);
            foreach (byte[] blob in blobs) fs.Write(blob, 0, blob.Length);
            byte[] tail = Encoding.ASCII.GetBytes("\n  </AppendedData>\n</VTKFile>\n");
            fs.Write(tail, 0, tail.Length);
        }

        /// <summary>
        /// Builds a <see cref="VoxelDensityField"/> from a <see cref="NativeGrowerResult"/> (dense build-frame layout,
        /// inactive/excluded voxels set to 0) and optionally populates a dense <c>non_design</c> mask.
        /// </summary>
        public static VoxelDensityField ToDensityField(NativeGrowerResult result, out byte[] nonDesignMask)
        {
            ArgumentNullException.ThrowIfNull(result);
            VoxelGrid grid = result.Grid;
            int total = checked(grid.Nx * grid.Ny * grid.Nz);
            var printed = new float[total];
            var designX = new float[total];
            nonDesignMask = new byte[total];

            int[] active = grid.ActiveElements;
            for (int a = 0; a < active.Length; a++)
            {
                int dense = active[a];
                printed[dense] = (float)result.PrintedDensity[a];
                designX[dense] = (float)result.DesignVariables[a];
                if (grid.ActiveNonDesign[a])
                    nonDesignMask[dense] = 1;
            }

            double? beta = result.Metrics.TryGetValue("TopoOpt_FinalBeta", out double b) && b > 0.0 ? b : null;
            return new VoxelDensityField(
                grid.Nx,
                grid.Ny,
                grid.Nz,
                grid.VoxelSizeMm,
                grid.Origin,
                VoxelDensityField.FlattenRotation(grid.BuildRotation),
                printed,
                designX,
                beta);
        }

        private static byte[] EncodeFloats(float[] values)
        {
            var bytes = new byte[values.Length * 4];
            Span<byte> span = bytes;
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(span[(i * 4)..], values[i]);
            return bytes;
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
