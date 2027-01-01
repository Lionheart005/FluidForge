using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Native C# VTK XML UnstructuredGrid (<c>.vtu</c>) writer supporting <c>VTK_TETRA</c> (type 10) and
    /// <c>VTK_QUADRATIC_TETRA</c> (type 24) with nodal <c>Displacement_mm</c> (vector), <c>VonMises_MPa</c>,
    /// <c>MaxPrincipal_MPa</c>, <c>BuildDirStress_MPa</c>, <c>StressExcluded</c> and optional mode shapes.
    ///
    /// <para>
    /// WP 7.5-FEM.1: every array is written as ZLib-compressed binary into <c>&lt;AppendedData encoding="raw"&gt;</c>
    /// (<c>compressor="vtkZLibDataCompressor"</c>, <c>header_type="UInt32"</c>). Per array the appended stream holds
    /// <c>UInt32 numBlocks, UInt32 blockSize, UInt32 lastBlockSize, numBlocks × UInt32 compressedSize</c> followed by
    /// the compressed blocks (each uncompressed block is <see cref="BlockSize"/> bytes, the last one
    /// <c>lastBlockSize</c>; an empty array has <c>numBlocks = 0</c>). Offsets in <c>DataArray/@offset</c> are relative
    /// to the first byte after the leading <c>_</c>. Zero external dependencies (<see cref="ZLibStream"/> from .NET).
    /// </para>
    /// </summary>
    public static class CalculixVtuWriter
    {
        /// <summary>Uncompressed VTK block size (bytes), same as VTK's default.</summary>
        public const int BlockSize = 32768;

        private sealed record AppendedArray(string Type, string? Name, int Components, byte[] Payload);

        /// <param name="useFloat64">Writes field arrays and <c>Points</c> as <c>Float64</c> instead of the default <c>Float32</c>.</param>
        public static void Write(
            string vtuPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            FemParseResult result,
            bool useFloat64 = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(vtuPath);
            ArgumentNullException.ThrowIfNull(nodes);
            ArgumentNullException.ThrowIfNull(elements);
            ArgumentNullException.ThrowIfNull(result);

            List<FemNode> orderedNodes = nodes.Values.OrderBy(n => n.Id).ToList();
            var nodeIdToIndex = new Dictionary<int, int>(orderedNodes.Count);
            for (int i = 0; i < orderedNodes.Count; i++)
                nodeIdToIndex[orderedNodes[i].Id] = i;

            string floatType = useFloat64 ? "Float64" : "Float32";
            int n = orderedNodes.Count;

            double[] Vector(IReadOnlyDictionary<int, (double, double, double)> field)
            {
                var v = new double[3 * n];
                for (int i = 0; i < n; i++)
                {
                    var u = field.TryGetValue(orderedNodes[i].Id, out var d) ? d : (0.0, 0.0, 0.0);
                    v[3 * i] = u.Item1; v[3 * i + 1] = u.Item2; v[3 * i + 2] = u.Item3;
                }
                return v;
            }

            double[] Scalar(IReadOnlyDictionary<int, double> field)
            {
                var v = new double[n];
                for (int i = 0; i < n; i++)
                    v[i] = field.TryGetValue(orderedNodes[i].Id, out double s) ? s : 0.0;
                return v;
            }

            var pointData = new List<AppendedArray>
            {
                new(floatType, "Displacement_mm", 3, EncodeFloats(Vector(result.DisplacementsMm), useFloat64)),
                new(floatType, "VonMises_MPa", 1, EncodeFloats(Scalar(result.NodalVonMisesMPa), useFloat64)),
                new(floatType, "MaxPrincipal_MPa", 1, EncodeFloats(Scalar(result.NodalMaxPrincipalMPa), useFloat64)),
                new(floatType, "BuildDirStress_MPa", 1, EncodeFloats(Scalar(result.NodalBuildDirStressMPa), useFloat64))
            };

            // 0 = evaluated, 1 = explicit exclusion (zone / ClampExclusionRadiusMm), 2 = detected stress singularity
            var excluded = new byte[n];
            for (int i = 0; i < n; i++)
            {
                int id = orderedNodes[i].Id;
                excluded[i] = result.SingularExcludedNodes.Contains(id) ? (byte)2 : (result.ExplicitlyExcludedNodes.Contains(id) ? (byte)1 : (byte)0);
            }
            pointData.Add(new("UInt8", "StressExcluded", 1, excluded));

            if (result.BucklingMode1DisplacementsMm.Count > 0)
                pointData.Add(new(floatType, "BuckleMode1_Disp_mm", 3, EncodeFloats(Vector(result.BucklingMode1DisplacementsMm), useFloat64)));
            if (result.ModalMode1DisplacementsMm.Count > 0)
                pointData.Add(new(floatType, "Mode1_Disp_mm", 3, EncodeFloats(Vector(result.ModalMode1DisplacementsMm), useFloat64)));

            var coords = new double[3 * n];
            for (int i = 0; i < n; i++)
            {
                coords[3 * i] = orderedNodes[i].X; coords[3 * i + 1] = orderedNodes[i].Y; coords[3 * i + 2] = orderedNodes[i].Z;
            }
            var points = new AppendedArray(floatType, null, 3, EncodeFloats(coords, useFloat64));

            // Cells (CalculiX C3D10 node ordering matches VTK_QUADRATIC_TETRA (24) directly!)
            int connCount = 0;
            foreach (FemTetElement el in elements) connCount += el.Nodes.Length;
            var connectivity = new int[connCount];
            var offsets = new int[elements.Count];
            var types = new byte[elements.Count];
            int c = 0;
            for (int e = 0; e < elements.Count; e++)
            {
                FemTetElement el = elements[e];
                foreach (int nodeId in el.Nodes) connectivity[c++] = nodeIdToIndex[nodeId];
                offsets[e] = c;
                types[e] = el.Order == 1 ? (byte)10 : (byte)24;
            }
            var cells = new List<AppendedArray>
            {
                new("Int32", "connectivity", 1, EncodeInts(connectivity)),
                new("Int32", "offsets", 1, EncodeInts(offsets)),
                new("UInt8", "types", 1, types)
            };

            // Compress every array, then lay out the offsets.
            var all = pointData.Concat(new[] { points }).Concat(cells).ToList();
            var blobs = all.Select(a => CompressVtkZLib(a.Payload)).ToList();
            var offsetOf = new Dictionary<AppendedArray, long>(ReferenceEqualityComparer.Instance);
            long running = 0;
            for (int i = 0; i < all.Count; i++)
            {
                offsetOf[all[i]] = running;
                running += blobs[i].Length;
            }

            string? dir = Path.GetDirectoryName(vtuPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var xml = new StringBuilder();
            xml.Append("<?xml version=\"1.0\"?>\n");
            xml.Append("<VTKFile type=\"UnstructuredGrid\" version=\"0.1\" byte_order=\"LittleEndian\" header_type=\"UInt32\" compressor=\"vtkZLibDataCompressor\">\n");
            xml.Append("  <UnstructuredGrid>\n");
            xml.Append(Inv($"    <Piece NumberOfPoints=\"{n}\" NumberOfCells=\"{elements.Count}\">\n"));
            xml.Append("      <PointData Vectors=\"Displacement_mm\" Scalars=\"VonMises_MPa\">\n");
            foreach (AppendedArray a in pointData) AppendDataArray(xml, a, offsetOf[a]);
            xml.Append("      </PointData>\n");
            xml.Append("      <Points>\n");
            AppendDataArray(xml, points, offsetOf[points]);
            xml.Append("      </Points>\n");
            xml.Append("      <Cells>\n");
            foreach (AppendedArray a in cells) AppendDataArray(xml, a, offsetOf[a]);
            xml.Append("      </Cells>\n");
            xml.Append("    </Piece>\n");
            xml.Append("  </UnstructuredGrid>\n");
            xml.Append("  <AppendedData encoding=\"raw\">\n   _");

            using var fs = new FileStream(vtuPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] head = Encoding.ASCII.GetBytes(xml.ToString());
            fs.Write(head, 0, head.Length);
            foreach (byte[] blob in blobs) fs.Write(blob, 0, blob.Length);
            byte[] tail = Encoding.ASCII.GetBytes("\n  </AppendedData>\n</VTKFile>\n");
            fs.Write(tail, 0, tail.Length);
        }

        /// <summary>
        /// Encodes <paramref name="raw"/> in the VTK ZLib block format (<c>header_type="UInt32"</c>): header
        /// <c>[numBlocks, blockSize, lastBlockSize, compressedSize_0 .. compressedSize_{numBlocks-1}]</c> followed by the
        /// compressed blocks. An empty payload yields <c>[0, BlockSize, 0]</c> with no blocks.
        /// </summary>
        public static byte[] CompressVtkZLib(ReadOnlySpan<byte> raw)
        {
            int numBlocks = raw.Length == 0 ? 0 : (raw.Length + BlockSize - 1) / BlockSize;
            int lastBlockSize = numBlocks == 0 ? 0 : raw.Length - (numBlocks - 1) * BlockSize;

            var compressed = new List<byte[]>(numBlocks);
            for (int b = 0; b < numBlocks; b++)
            {
                int len = b == numBlocks - 1 ? lastBlockSize : BlockSize;
                using var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                    z.Write(raw.Slice(b * BlockSize, len));
                compressed.Add(ms.ToArray());
            }

            int headerBytes = 4 * (3 + numBlocks);
            var output = new byte[headerBytes + compressed.Sum(x => x.Length)];
            Span<byte> span = output;
            BinaryPrimitives.WriteUInt32LittleEndian(span[0..], checked((uint)numBlocks));
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], BlockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], checked((uint)lastBlockSize));
            int pos = 12;
            foreach (byte[] block in compressed)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span[pos..], checked((uint)block.Length));
                pos += 4;
            }
            foreach (byte[] block in compressed)
            {
                block.CopyTo(span[pos..]);
                pos += block.Length;
            }
            return output;
        }

        private static void AppendDataArray(StringBuilder xml, AppendedArray a, long offset)
        {
            xml.Append("        <DataArray type=\"").Append(a.Type).Append('"');
            if (a.Name != null) xml.Append(" Name=\"").Append(a.Name).Append('"');
            xml.Append(Inv($" NumberOfComponents=\"{a.Components}\" format=\"appended\" offset=\"{offset}\"/>\n"));
        }

        private static byte[] EncodeFloats(double[] values, bool useFloat64)
        {
            int size = useFloat64 ? 8 : 4;
            var bytes = new byte[values.Length * size];
            Span<byte> span = bytes;
            for (int i = 0; i < values.Length; i++)
            {
                if (useFloat64) BinaryPrimitives.WriteDoubleLittleEndian(span[(i * 8)..], values[i]);
                else BinaryPrimitives.WriteSingleLittleEndian(span[(i * 4)..], (float)values[i]);
            }
            return bytes;
        }

        private static byte[] EncodeInts(int[] values)
        {
            var bytes = new byte[values.Length * 4];
            Span<byte> span = bytes;
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteInt32LittleEndian(span[(i * 4)..], values[i]);
            return bytes;
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
