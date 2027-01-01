using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Independent (writer-agnostic) decoder for VTK XML files with ZLib-compressed raw appended data
    /// (<c>header_type="UInt32"</c>, <c>compressor="vtkZLibDataCompressor"</c>).
    /// </summary>
    internal static class VtuTestReader
    {
        internal sealed record Array(string Type, string? Name, int Components, long Offset, double[] Values, uint NumBlocks, uint BlockSize, uint LastBlockSize);

        internal sealed record File(string HeaderXml, int NumberOfPoints, int NumberOfCells, Dictionary<string, Array> PointData, Array Points, Dictionary<string, Array> Cells);

        private static readonly Regex DataArrayRegex = new(@"<DataArray\s+([^>]*?)/>", RegexOptions.Compiled);
        private static readonly Regex AttrRegex = new(@"(\w+)=""([^""]*)""", RegexOptions.Compiled);

        public static File Read(string path)
        {
            byte[] bytes = System.IO.File.ReadAllBytes(path);
            byte[] marker = Encoding.ASCII.GetBytes("<AppendedData encoding=\"raw\">");
            int markerAt = IndexOf(bytes, marker);
            Assert.True(markerAt > 0, "AppendedData raw section missing");
            int underscore = System.Array.IndexOf(bytes, (byte)'_', markerAt + marker.Length);
            Assert.True(underscore > 0, "leading '_' missing");
            int dataStart = underscore + 1;
            string header = Encoding.ASCII.GetString(bytes, 0, markerAt);

            Assert.Contains("<VTKFile type=\"UnstructuredGrid\" version=\"0.1\" byte_order=\"LittleEndian\" header_type=\"UInt32\" compressor=\"vtkZLibDataCompressor\">", header);
            int nPts = int.Parse(Regex.Match(header, "NumberOfPoints=\"(\\d+)\"").Groups[1].Value, CultureInfo.InvariantCulture);
            int nCells = int.Parse(Regex.Match(header, "NumberOfCells=\"(\\d+)\"").Groups[1].Value, CultureInfo.InvariantCulture);

            string Section(string tag)
            {
                int a = header.IndexOf("<" + tag, StringComparison.Ordinal);
                int b = header.IndexOf("</" + tag + ">", StringComparison.Ordinal);
                Assert.True(a >= 0 && b > a, $"<{tag}> missing");
                return header.Substring(a, b - a);
            }

            List<Array> Parse(string xml) => DataArrayRegex.Matches(xml).Select(m =>
            {
                var attrs = AttrRegex.Matches(m.Groups[1].Value).ToDictionary(x => x.Groups[1].Value, x => x.Groups[2].Value);
                Assert.Equal("appended", attrs["format"]);
                long offset = long.Parse(attrs["offset"], CultureInfo.InvariantCulture);
                return Decode(bytes, dataStart + (int)offset, attrs["type"], attrs.GetValueOrDefault("Name"),
                    int.Parse(attrs.GetValueOrDefault("NumberOfComponents", "1"), CultureInfo.InvariantCulture), offset);
            }).ToList();

            var pd = Parse(Section("PointData")).ToDictionary(a => a.Name!, a => a);
            var pts = Parse(Section("Points")).Single();
            var cells = Parse(Section("Cells")).ToDictionary(a => a.Name!, a => a);
            return new File(header, nPts, nCells, pd, pts, cells);
        }

        private static Array Decode(byte[] bytes, int at, string type, string? name, int comps, long offset)
        {
            ReadOnlySpan<byte> s = bytes;
            uint nb = BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);
            uint bs = BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 4)..]);
            uint last = BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 8)..]);
            var sizes = new uint[nb];
            for (int i = 0; i < nb; i++) sizes[i] = BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 12 + 4 * i)..]);
            int pos = at + 12 + 4 * (int)nb;
            using var raw = new MemoryStream();
            for (int i = 0; i < nb; i++)
            {
                using var z = new ZLibStream(new MemoryStream(bytes, pos, (int)sizes[i]), CompressionMode.Decompress);
                var block = new MemoryStream();
                z.CopyTo(block);
                Assert.Equal(i == nb - 1 ? last : bs, (uint)block.Length);
                block.Position = 0; block.CopyTo(raw);
                pos += (int)sizes[i];
            }
            byte[] r = raw.ToArray();
            int size = type switch { "Float32" or "Int32" => 4, "Float64" => 8, "UInt8" => 1, _ => throw new InvalidDataException(type) };
            Assert.Equal(0, r.Length % size);
            var values = new double[r.Length / size];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = type switch
                {
                    "Float32" => BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(i * 4)),
                    "Float64" => BinaryPrimitives.ReadDoubleLittleEndian(r.AsSpan(i * 8)),
                    "Int32" => BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(i * 4)),
                    _ => r[i]
                };
            }
            return new Array(type, name, comps, offset, values, nb, bs, last);
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }
    }

    public sealed class FemBinaryVtuAndCleanupTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly ITestOutputHelper _output;

        public FemBinaryVtuAndCleanupTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_binvtu_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements, FemParseResult Result) SmallModel()
        {
            var nodes = new Dictionary<int, FemNode>
            {
                // deliberately unordered ids: the writer orders by id
                [7] = new(7, 0, 0, 10),
                [1] = new(1, 0, 0, 0),
                [3] = new(3, 10, 0, 0),
                [5] = new(5, 0, 10, 0),
                [9] = new(9, 10, 10, 10)
            };
            var elements = new List<FemTetElement>
            {
                new() { Id = 1, Order = 1, Nodes = new[] { 1, 3, 5, 7 } },
                new() { Id = 2, Order = 1, Nodes = new[] { 3, 5, 7, 9 } }
            };
            var result = new FemParseResult
            {
                DisplacementsMm = new() { [1] = (0, 0, 0), [3] = (0.125, -0.25, 0.5), [5] = (1.5, 2.25, -3.75), [7] = (0.1, 0.2, 0.3), [9] = (-1e-4, 4e-5, 7.0) },
                NodalVonMisesMPa = new() { [1] = 10.5, [3] = 12.25, [5] = 14.0, [7] = 16.125, [9] = 123.456789 },
                NodalMaxPrincipalMPa = new() { [1] = 11.5, [3] = 13.5, [5] = 15.5, [7] = 17.5 },
                NodalBuildDirStressMPa = new() { [1] = 5.25, [3] = 6.25, [5] = 7.25, [7] = 8.25, [9] = -9.5 },
                BucklingMode1DisplacementsMm = new() { [3] = (0, 1.0, 0), [5] = (0, 0.5, 0) },
                ModalMode1DisplacementsMm = new() { [3] = (0, 0, 1.0), [9] = (0, 0, 0.2) },
                ExplicitlyExcludedNodes = new HashSet<int> { 5 },
                SingularExcludedNodes = new HashSet<int> { 9 }
            };
            return (nodes, elements, result);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BinaryVtu_Roundtrip_Header_Offsets_And_All_Arrays(bool useFloat64)
        {
            var (nodes, elements, result) = SmallModel();
            string path = Path.Combine(_tempRoot, $"rt_{useFloat64}.vtu");
            CalculixVtuWriter.Write(path, nodes, elements, result, useFloat64);

            VtuTestReader.File f = VtuTestReader.Read(path);
            string ft = useFloat64 ? "Float64" : "Float32";
            Assert.Equal(5, f.NumberOfPoints);
            Assert.Equal(2, f.NumberOfCells);

            // Ordered node ids: 1, 3, 5, 7, 9
            double[] Expect(Func<int, double[]> perNode) => new[] { 1, 3, 5, 7, 9 }.SelectMany(perNode).ToArray();
            void AssertArray(VtuTestReader.Array a, string type, int comps, double[] expected)
            {
                Assert.Equal(type, a.Type);
                Assert.Equal(comps, a.Components);
                Assert.Equal(expected.Length, a.Values.Length);
                for (int i = 0; i < expected.Length; i++)
                {
                    double exp = type == "Float32" ? (float)expected[i] : expected[i];
                    Assert.Equal(exp, a.Values[i]);
                }
            }
            double[] Vec(Dictionary<int, (double Ux, double Uy, double Uz)> d, int id)
                => d.TryGetValue(id, out var u) ? new[] { u.Ux, u.Uy, u.Uz } : new double[3];
            double[] Sc(Dictionary<int, double> d, int id) => new[] { d.GetValueOrDefault(id) };

            AssertArray(f.PointData["Displacement_mm"], ft, 3, Expect(id => Vec(result.DisplacementsMm, id)));
            AssertArray(f.PointData["VonMises_MPa"], ft, 1, Expect(id => Sc(result.NodalVonMisesMPa, id)));
            AssertArray(f.PointData["MaxPrincipal_MPa"], ft, 1, Expect(id => Sc(result.NodalMaxPrincipalMPa, id)));
            AssertArray(f.PointData["BuildDirStress_MPa"], ft, 1, Expect(id => Sc(result.NodalBuildDirStressMPa, id)));
            AssertArray(f.PointData["BuckleMode1_Disp_mm"], ft, 3, Expect(id => Vec(result.BucklingMode1DisplacementsMm, id)));
            AssertArray(f.PointData["Mode1_Disp_mm"], ft, 3, Expect(id => Vec(result.ModalMode1DisplacementsMm, id)));
            AssertArray(f.PointData["StressExcluded"], "UInt8", 1, new double[] { 0, 0, 1, 0, 2 });
            AssertArray(f.Points, ft, 3, Expect(id => new[] { nodes[id].X, nodes[id].Y, nodes[id].Z }));
            AssertArray(f.Cells["connectivity"], "Int32", 1, new double[] { 0, 1, 2, 3, 1, 2, 3, 4 });
            AssertArray(f.Cells["offsets"], "Int32", 1, new double[] { 4, 8 });
            AssertArray(f.Cells["types"], "UInt8", 1, new double[] { 10, 10 });

            // Offsets strictly increasing in file order, starting at 0 directly after '_'
            var offsets = f.PointData.Values.Select(a => a.Offset).Append(f.Points.Offset).Concat(f.Cells.Values.Select(a => a.Offset)).ToList();
            Assert.Equal(0, offsets[0]);
            Assert.True(offsets.Zip(offsets.Skip(1)).All(p => p.Second > p.First));
            Assert.All(f.PointData.Values, a => Assert.Equal(1u, a.NumBlocks));
        }

        [Fact]
        public void BinaryVtu_Is_Deterministic_And_MultiBlock_Roundtrips()
        {
            var nodes = new Dictionary<int, FemNode>();
            var vm = new Dictionary<int, double>();
            for (int i = 1; i <= 20_000; i++) // 20k Float32 = 80 kB -> 3 blocks (32768, 32768, 14464)
            {
                nodes[i] = new FemNode(i, i * 0.1, Math.Sin(i), Math.Cos(i));
                vm[i] = Math.Sqrt(i);
            }
            var result = new FemParseResult { NodalVonMisesMPa = vm };
            string a = Path.Combine(_tempRoot, "det_a.vtu");
            string b = Path.Combine(_tempRoot, "det_b.vtu");
            CalculixVtuWriter.Write(a, nodes, new List<FemTetElement>(), result);
            CalculixVtuWriter.Write(b, nodes, new List<FemTetElement>(), result);
            Assert.Equal(System.IO.File.ReadAllBytes(a), System.IO.File.ReadAllBytes(b));

            VtuTestReader.Array vmArr = VtuTestReader.Read(a).PointData["VonMises_MPa"];
            Assert.Equal(3u, vmArr.NumBlocks);
            Assert.Equal((uint)CalculixVtuWriter.BlockSize, vmArr.BlockSize);
            Assert.Equal(80_000u - 2 * 32768u, vmArr.LastBlockSize);
            Assert.Equal((double)(float)Math.Sqrt(12_345), vmArr.Values[12_344]);
        }

        [Fact]
        public void BinaryVtu_ZeroElements_And_ZeroNodes_Are_Valid()
        {
            string path = Path.Combine(_tempRoot, "empty.vtu");
            CalculixVtuWriter.Write(path, new Dictionary<int, FemNode>(), new List<FemTetElement>(), new FemParseResult());
            VtuTestReader.File f = VtuTestReader.Read(path);
            Assert.Equal(0, f.NumberOfPoints);
            Assert.Equal(0, f.NumberOfCells);
            foreach (VtuTestReader.Array a in f.PointData.Values.Append(f.Points).Concat(f.Cells.Values))
            {
                Assert.Empty(a.Values);
                Assert.Equal(0u, a.NumBlocks);
                Assert.Equal(0u, a.LastBlockSize);
            }
            Assert.False(f.PointData.ContainsKey("BuckleMode1_Disp_mm"));
            Assert.False(f.PointData.ContainsKey("Mode1_Disp_mm"));

            // Nodes but no cells
            var (nodes, _, result) = SmallModel();
            CalculixVtuWriter.Write(path, nodes, new List<FemTetElement>(), result);
            f = VtuTestReader.Read(path);
            Assert.Equal(5, f.NumberOfPoints);
            Assert.Empty(f.Cells["connectivity"].Values);
            Assert.Empty(f.Cells["types"].Values);
            Assert.Equal(15, f.Points.Values.Length);
        }

        [Fact]
        public void BinaryVtu_On_100k_Tet_Mesh_Is_At_Least_5x_Smaller_Than_Float64_Ascii()
        {
            var (nodes, elements, result) = SyntheticTetMesh(cubesPerAxis: 26); // 26^3 * 6 = 105,456 tets, 19,683 nodes
            Assert.True(elements.Count >= 100_000);

            string bin = Path.Combine(_tempRoot, "big.vtu");
            string ascii = Path.Combine(_tempRoot, "big_ascii.vtu");
            CalculixVtuWriter.Write(bin, nodes, elements, result);
            LegacyAsciiVtu.Write(ascii, nodes, elements, result);

            long binBytes = new FileInfo(bin).Length;
            long asciiBytes = new FileInfo(ascii).Length;
            double factor = (double)asciiBytes / binBytes;
            _output.WriteLine(FormattableString.Invariant($"{elements.Count} tets: Float64-ASCII {asciiBytes} B, ZLib-binary Float32 {binBytes} B, factor {factor:F2}x"));
            Assert.True(factor >= 5.0, $"compression factor {factor:F2} (ascii {asciiBytes} B, binary {binBytes} B) < 5");

            VtuTestReader.File f = VtuTestReader.Read(bin);
            Assert.Equal(elements.Count, f.NumberOfCells);
            Assert.Equal(elements.Count * 4, f.Cells["connectivity"].Values.Length);
            Assert.Equal(elements.Count * 4, f.Cells["offsets"].Values[^1]);
        }

        internal static (Dictionary<int, FemNode>, List<FemTetElement>, FemParseResult) SyntheticTetMesh(int cubesPerAxis)
        {
            int n = cubesPerAxis + 1;
            int Id(int i, int j, int k) => 1 + i + n * (j + n * k);
            var nodes = new Dictionary<int, FemNode>();
            var result = new FemParseResult();
            for (int k = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        int id = Id(i, j, k);
                        double x = i * 0.5, y = j * 0.5, z = k * 0.5;
                        nodes[id] = new FemNode(id, x, y, z);
                        result.DisplacementsMm[id] = (1e-3 * x * z, -2e-4 * y * z, -5e-3 * z * z);
                        result.NodalVonMisesMPa[id] = 40.0 * Math.Exp(-0.05 * z) + 0.3 * x;
                        result.NodalMaxPrincipalMPa[id] = 35.0 * Math.Exp(-0.05 * z) + 0.1 * y;
                        result.NodalBuildDirStressMPa[id] = -12.0 + 0.2 * z;
                    }

            // Kuhn split of each cube into 6 tets
            int[][] kuhn = { new[] { 0, 1, 3, 7 }, new[] { 0, 1, 5, 7 }, new[] { 0, 2, 3, 7 }, new[] { 0, 2, 6, 7 }, new[] { 0, 4, 5, 7 }, new[] { 0, 4, 6, 7 } };
            var elements = new List<FemTetElement>();
            for (int k = 0; k < cubesPerAxis; k++)
                for (int j = 0; j < cubesPerAxis; j++)
                    for (int i = 0; i < cubesPerAxis; i++)
                    {
                        int[] c = Enumerable.Range(0, 8).Select(b => Id(i + (b & 1), j + ((b >> 1) & 1), k + ((b >> 2) & 1))).ToArray();
                        foreach (int[] t in kuhn)
                            elements.Add(new FemTetElement { Id = elements.Count + 1, Order = 1, Nodes = t.Select(x => c[x]).ToArray() });
                    }
            return (nodes, elements, result);
        }

        /// <summary>Byte-exact copy of the pre-WP 7.5-FEM.1 Float64-ASCII format (size baseline only).</summary>
        private static class LegacyAsciiVtu
        {
            public static void Write(string path, Dictionary<int, FemNode> nodes, List<FemTetElement> elements, FemParseResult r)
            {
                var ordered = nodes.Values.OrderBy(x => x.Id).ToList();
                var index = ordered.Select((x, i) => (x.Id, i)).ToDictionary(p => p.Id, p => p.i);
                using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
                string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);
                sw.WriteLine("<?xml version=\"1.0\"?>");
                sw.WriteLine("<VTKFile type=\"UnstructuredGrid\" version=\"0.1\" byte_order=\"LittleEndian\">");
                sw.WriteLine("  <UnstructuredGrid>");
                sw.WriteLine($"    <Piece NumberOfPoints=\"{ordered.Count}\" NumberOfCells=\"{elements.Count}\">");
                sw.WriteLine("      <PointData Vectors=\"Displacement_mm\" Scalars=\"VonMises_MPa\">");
                sw.WriteLine("        <DataArray type=\"Float64\" Name=\"Displacement_mm\" NumberOfComponents=\"3\" format=\"ascii\">");
                foreach (var nd in ordered) { var u = r.DisplacementsMm.GetValueOrDefault(nd.Id); sw.WriteLine($"          {F(u.Ux)} {F(u.Uy)} {F(u.Uz)}"); }
                sw.WriteLine("        </DataArray>");
                foreach (var (name, d) in new[] { ("VonMises_MPa", r.NodalVonMisesMPa), ("MaxPrincipal_MPa", r.NodalMaxPrincipalMPa), ("BuildDirStress_MPa", r.NodalBuildDirStressMPa) })
                {
                    sw.WriteLine($"        <DataArray type=\"Float64\" Name=\"{name}\" NumberOfComponents=\"1\" format=\"ascii\">");
                    foreach (var nd in ordered) sw.WriteLine("          " + F(d.GetValueOrDefault(nd.Id)));
                    sw.WriteLine("        </DataArray>");
                }
                sw.WriteLine("        <DataArray type=\"Int32\" Name=\"StressExcluded\" NumberOfComponents=\"1\" format=\"ascii\">");
                foreach (var _ in ordered) sw.WriteLine("          0");
                sw.WriteLine("        </DataArray>");
                sw.WriteLine("      </PointData>");
                sw.WriteLine("      <Points>");
                sw.WriteLine("        <DataArray type=\"Float64\" NumberOfComponents=\"3\" format=\"ascii\">");
                foreach (var nd in ordered) sw.WriteLine($"          {F(nd.X)} {F(nd.Y)} {F(nd.Z)}");
                sw.WriteLine("        </DataArray>");
                sw.WriteLine("      </Points>");
                sw.WriteLine("      <Cells>");
                sw.WriteLine("        <DataArray type=\"Int32\" Name=\"connectivity\" format=\"ascii\">");
                foreach (var el in elements) sw.WriteLine("          " + string.Join(' ', el.Nodes.Select(x => index[x].ToString(CultureInfo.InvariantCulture))));
                sw.WriteLine("        </DataArray>");
                sw.WriteLine("        <DataArray type=\"Int32\" Name=\"offsets\" format=\"ascii\">");
                int off = 0;
                sw.WriteLine("          " + string.Join(' ', elements.Select(el => (off += el.Nodes.Length).ToString(CultureInfo.InvariantCulture))));
                sw.WriteLine("        </DataArray>");
                sw.WriteLine("        <DataArray type=\"UInt8\" Name=\"types\" format=\"ascii\">");
                sw.WriteLine("          " + string.Join(' ', elements.Select(el => el.Order == 1 ? "10" : "24")));
                sw.WriteLine("        </DataArray>");
                sw.WriteLine("      </Cells>");
                sw.WriteLine("    </Piece>");
                sw.WriteLine("  </UnstructuredGrid>");
                sw.WriteLine("</VTKFile>");
            }
        }

        // ---------------------------------------------------------------- post-solve cleanup

        private static readonly string[] Intermediates =
        {
            "mesh.msh", "size_field_a.pos", "size_field_c.pos", "mesh_direct_a.geo", "job.frd", "job.cvg", "job.sta", "job.12d"
        };

        private static readonly string[] AlwaysKept =
        {
            "fem_summary.json", "mesh_meta.json", "job.vtu", "mesh.inp", "job.inp", "input_mm.stl", "ccx.log", "job.dat"
        };

        private string CreateCase(string name, bool solved)
        {
            string caseDir = Path.Combine(_tempRoot, name);
            string refined = Path.Combine(caseDir, "refined");
            Directory.CreateDirectory(refined);
            foreach (string dir in new[] { caseDir, refined })
            {
                foreach (string f in Intermediates) System.IO.File.WriteAllText(Path.Combine(dir, f), f);
                foreach (string f in AlwaysKept.Where(f => f != "fem_summary.json" && f != "input_mm.stl")) System.IO.File.WriteAllText(Path.Combine(dir, f), f);
            }
            System.IO.File.WriteAllText(Path.Combine(caseDir, "input_mm.stl"), "solid s\nendsolid s\n");
            if (solved) System.IO.File.WriteAllText(Path.Combine(caseDir, "fem_summary.json"), "{}");
            return caseDir;
        }

        [Fact]
        public void Cleanup_After_Success_Deletes_Intermediates_In_Case_And_Refined_But_Keeps_Results()
        {
            string caseDir = CreateCase("ok", solved: true);
            int deleted = CalculixSolver.CleanupAfterSuccessfulSolve(caseDir, new FemOptions { KeepMeshIntermediates = false, KeepRawFrd = false, ExportVtu = true });

            Assert.Equal(2 * Intermediates.Length, deleted);
            foreach (string dir in new[] { caseDir, Path.Combine(caseDir, "refined") })
                foreach (string f in Intermediates)
                    Assert.False(System.IO.File.Exists(Path.Combine(dir, f)), $"{dir}/{f} should be deleted");
            foreach (string f in AlwaysKept)
                Assert.True(System.IO.File.Exists(Path.Combine(caseDir, f)), $"{f} must be kept");
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "refined", "job.vtu")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "refined", "mesh_meta.json")));
        }

        [Fact]
        public void Cleanup_With_KeepMeshIntermediates_Keeps_Sta_Cvg_Msh()
        {
            string caseDir = CreateCase("keep", solved: true);
            CalculixSolver.CleanupAfterSuccessfulSolve(caseDir, new FemOptions { KeepMeshIntermediates = true, KeepRawFrd = false, ExportVtu = true });
            foreach (string f in new[] { "mesh.msh", "job.sta", "job.cvg", "job.12d", "size_field_a.pos" })
            {
                Assert.True(System.IO.File.Exists(Path.Combine(caseDir, f)));
                Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "refined", f)));
            }
            Assert.False(System.IO.File.Exists(Path.Combine(caseDir, "job.frd"))); // KeepRawFrd = false still applies
        }

        [Fact]
        public void Cleanup_Without_Summary_Or_With_KeepRawFrd_Keeps_Debug_Files()
        {
            string failed = CreateCase("failed", solved: false);
            Assert.Equal(0, CalculixSolver.CleanupAfterSuccessfulSolve(failed, new FemOptions()));
            foreach (string f in Intermediates) Assert.True(System.IO.File.Exists(Path.Combine(failed, f)));

            string keepFrd = CreateCase("keepfrd", solved: true);
            CalculixSolver.CleanupAfterSuccessfulSolve(keepFrd, new FemOptions { KeepRawFrd = true });
            Assert.True(System.IO.File.Exists(Path.Combine(keepFrd, "job.frd")));
            Assert.False(System.IO.File.Exists(Path.Combine(keepFrd, "job.sta")));

            string noVtu = CreateCase("novtu", solved: true);
            CalculixSolver.CleanupAfterSuccessfulSolve(noVtu, new FemOptions { ExportVtu = false });
            Assert.True(System.IO.File.Exists(Path.Combine(noVtu, "job.frd"))); // only field copy without job.vtu
        }

        [Fact]
        public void FailedSolve_Throws_Before_Cleanup_And_Keeps_Sta_Cvg_Msh()
        {
            string workDir = Path.Combine(_tempRoot, "failed_solve");
            Directory.CreateDirectory(workDir);
            string caseDir = Path.Combine(workDir, "FemCase_Gen1_Var1");
            Directory.CreateDirectory(caseDir);
            foreach (string f in new[] { "mesh.msh", "job.sta", "job.cvg" }) System.IO.File.WriteAllText(Path.Combine(caseDir, f), f);
            string meshInp = WriteMinimalCase(caseDir);

            var options = MockOptions();
            var solver = new CalculixSolver(options, new FailingCcxRunner());
            Assert.ThrowsAny<Exception>(() => solver.Solve(meshInp, new ModelRecord { Iteration = 1, Variant = 1 }, SimulationConfig.CreateDefault(), workDir));
            foreach (string f in new[] { "mesh.msh", "job.sta", "job.cvg" })
                Assert.True(System.IO.File.Exists(Path.Combine(caseDir, f)));
            Assert.False(System.IO.File.Exists(Path.Combine(caseDir, "fem_summary.json")));
        }

        [Fact]
        public void EndToEnd_Mocked_Solve_With_Convergence_Cleans_Up_And_Writes_No_Duplicate_Stl()
        {
            string workDir = Path.Combine(_tempRoot, "e2e");
            Directory.CreateDirectory(workDir);
            string stlPath = Path.Combine(workDir, "tet.stl");
            StlWriter.WriteBinary(stlPath, new[]
            {
                new StlTriangle(new Vector3(0,0,0), new Vector3(10,0,0), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,0,0), new Vector3(0,0,10), new Vector3(10,0,0)),
                new StlTriangle(new Vector3(10,0,0), new Vector3(0,0,10), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,10,0), new Vector3(0,0,10), new Vector3(0,0,0))
            });
            var runner = new FemSolverTests.FakeFemCommandRunner();
            FemOptions options = MockOptions();
            options.MeshConvergenceCheck = true;
            var geo = new GeometryResult
            {
                StlPath = stlPath,
                BoundaryZones =
                {
                    new("base", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.1f),
                    new("apex", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0,0,10), Axis: Vector3.UnitZ, LengthMm: 0.1f)
                }
            };

            var mesher = new GmshFemMesher(options, runner);
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, SimulationConfig.CreateDefault(), 1.0f, workDir, Geometry: geo));
            string caseDir = Path.GetDirectoryName(meshInp)!;
            string refined = Path.Combine(caseDir, "refined");

            // No duplicate STL; the refined .geo merges the parent case STL
            Assert.True(Directory.Exists(refined));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "input_mm.stl")));
            Assert.False(System.IO.File.Exists(Path.Combine(refined, "input_mm.stl")));
            string[] refinedGeos = Directory.GetFiles(refined, "*.geo");
            Assert.NotEmpty(refinedGeos);
            Assert.All(refinedGeos, g => Assert.Contains("Merge \"../input_mm.stl\";", System.IO.File.ReadAllText(g)));
            Assert.All(Directory.GetFiles(caseDir, "*.geo"), g => Assert.Contains("Merge \"input_mm.stl\";", System.IO.File.ReadAllText(g)));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "mesh.msh")));

            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            new CalculixSolver(options, runner).Solve(meshInp, record, SimulationConfig.CreateDefault(), workDir);

            foreach (string dir in new[] { caseDir, refined })
            {
                Assert.Empty(Directory.GetFiles(dir, "*.frd"));
                Assert.Empty(Directory.GetFiles(dir, "*.geo"));
                Assert.False(System.IO.File.Exists(Path.Combine(dir, "mesh.msh")));
                Assert.True(System.IO.File.Exists(Path.Combine(dir, "mesh_meta.json")));
                Assert.True(System.IO.File.Exists(Path.Combine(dir, "job.vtu")));
            }
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "fem_summary.json")));
            Assert.True(record.PassiveParameters.ContainsKey("Fem_MaxVonMisesMPa"));
            VtuTestReader.File vtu = VtuTestReader.Read(record.Artifacts["field.fem.vtu"]);
            Assert.Equal(24, vtu.Cells["types"].Values[0]);
        }

        private static FemOptions MockOptions() => new()
        {
            ElementOrder = 2,
            ExportVtu = true,
            Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
            BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "base", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "apex", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -10.0 } }
            }
        };

        private string WriteMinimalCase(string caseDir)
        {
            // Mesh + meta from the mocked mesher in a scratch dir, then moved into the case under test.
            string scratch = Path.Combine(_tempRoot, "scratch_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            string stl = Path.Combine(scratch, "tet.stl");
            StlWriter.WriteBinary(stl, new[]
            {
                new StlTriangle(new Vector3(0,0,0), new Vector3(10,0,0), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,0,0), new Vector3(0,0,10), new Vector3(10,0,0)),
                new StlTriangle(new Vector3(10,0,0), new Vector3(0,0,10), new Vector3(0,10,0)),
                new StlTriangle(new Vector3(0,10,0), new Vector3(0,0,10), new Vector3(0,0,0))
            });
            var geo = new GeometryResult
            {
                StlPath = stl,
                BoundaryZones =
                {
                    new("base", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.1f),
                    new("apex", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0,0,10), Axis: Vector3.UnitZ, LengthMm: 0.1f)
                }
            };
            string inp = new GmshFemMesher(MockOptions(), new FemSolverTests.FakeFemCommandRunner())
                .GenerateMesh(new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1.0f, scratch, Geometry: geo));
            string src = Path.GetDirectoryName(inp)!;
            foreach (string f in new[] { "mesh.inp", "mesh_meta.json" })
                System.IO.File.Copy(Path.Combine(src, f), Path.Combine(caseDir, f), overwrite: true);
            return Path.Combine(caseDir, "mesh.inp");
        }

        private sealed class FailingCcxRunner : IFemCommandRunner
        {
            public FemCommandResult Run(string executable, string arguments, string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null, int timeoutSeconds = 600)
                => new(1, "", "*ERROR: singular stiffness matrix", false, TimeSpan.FromMilliseconds(1));
        }

        // ---------------------------------------------------------------- fingerprint & janitor

        [Fact]
        public void ConfigFingerprint_Ignores_KeepMeshIntermediates_In_Solver_Sections_And_Stage_Overrides()
        {
            Assert.Contains("KeepMeshIntermediates", ConfigFingerprint.ExcludedSolverKeys);

            JsonNode femA = JsonNode.Parse("{\"ElementOrder\":2,\"KeepMeshIntermediates\":true}")!;
            JsonNode femB = JsonNode.Parse("{\"ElementOrder\":2}")!;
            ConfigFingerprint.StripRunBudgets("solvers/fem.json", femA);
            ConfigFingerprint.StripRunBudgets("solvers/fem.json", femB);
            Assert.Equal(femB.ToJsonString(), femA.ToJsonString());

            JsonNode stageA = JsonNode.Parse("{\"ElementOrder\":1,\"KeepMeshIntermediates\":true}")!;
            ConfigFingerprint.StripRunBudgets("stages/FemStatic/solvers/fem.json", stageA);
            Assert.Null(stageA["KeepMeshIntermediates"]);

            JsonNode sim = JsonNode.Parse("{\"Stages\":[{\"Id\":\"FemStatic\",\"KeepMeshIntermediates\":true,\"SolverOverrides\":{\"KeepMeshIntermediates\":true,\"ElementOrder\":1}}]}")!;
            ConfigFingerprint.StripRunBudgets("simulation.json", sim);
            Assert.Null(sim["Stages"]![0]!["KeepMeshIntermediates"]);
            Assert.Null(sim["Stages"]![0]!["SolverOverrides"]!["KeepMeshIntermediates"]);
            Assert.Equal(1, (int)sim["Stages"]![0]!["SolverOverrides"]!["ElementOrder"]!);

            // A real physics change still changes the hash
            JsonNode femC = JsonNode.Parse("{\"ElementOrder\":1}")!;
            ConfigFingerprint.StripRunBudgets("solvers/fem.json", femC);
            Assert.NotEqual(femB.ToJsonString(), femC.ToJsonString());
        }

        [Fact]
        public void FemOptions_KeepMeshIntermediates_Defaults_False_And_Is_Not_Serialized_When_Default()
        {
            var o = new FemOptions();
            Assert.False(o.KeepMeshIntermediates);
            Assert.DoesNotContain("KeepMeshIntermediates", System.Text.Json.JsonSerializer.Serialize(o));
            o.KeepMeshIntermediates = true;
            Assert.Contains("\"KeepMeshIntermediates\":true", System.Text.Json.JsonSerializer.Serialize(o));
        }

        private (string CaseDir, string TopStl, ModelRecord Champ, ModelRecord Loser) CreateFemRun(string workDir)
        {
            Directory.CreateDirectory(workDir);
            System.IO.File.WriteAllText(Path.Combine(workDir, "results.csv"), "Iteration,Variant\n");
            string caseDir = Path.Combine(workDir, "FemCase_Gen1_Var2");
            string refined = Path.Combine(caseDir, "refined");
            Directory.CreateDirectory(refined);
            foreach (string dir in new[] { caseDir, refined })
            {
                System.IO.File.WriteAllText(Path.Combine(dir, "mesh.inp"), new string('I', 4096));
                System.IO.File.WriteAllText(Path.Combine(dir, "job.vtu"), new string('V', 2048));
                System.IO.File.WriteAllText(Path.Combine(dir, "job.inp"), "*STATIC");
                System.IO.File.WriteAllText(Path.Combine(dir, "mesh_meta.json"), "{}");
            }
            System.IO.File.WriteAllText(Path.Combine(caseDir, "fem_summary.json"), "{}");
            System.IO.File.WriteAllText(Path.Combine(caseDir, "input_mm.stl"), "solid s\nendsolid s\n");
            string topStl = Path.Combine(workDir, "Model_Gen1_Var2.stl");
            System.IO.File.WriteAllText(topStl, "solid s\nendsolid s\n");

            var champ = new ModelRecord { Iteration = 1, Variant = 1, Fitness = 100f, Feasible = true };
            var loser = new ModelRecord { Iteration = 1, Variant = 2, Fitness = 1f, Feasible = true };
            loser.Artifacts["case.fem"] = caseDir;
            loser.Artifacts["field.fem.vtu"] = Path.Combine(caseDir, "job.vtu");
            loser.Artifacts[OutputConventions.PrimaryGeometryArtifactKey] = topStl;
            return (caseDir, topStl, champ, loser);
        }

        [Theory]
        [InlineData("ChampionOnly")]
        [InlineData("None")]
        [InlineData("ParetoAndTopK")]
        public void Janitor_Prunes_Unprotected_FemCase_MeshInp_And_Vtu_But_Keeps_Metadata_And_Stls(string policy)
        {
            var (caseDir, topStl, champ, loser) = CreateFemRun(Path.Combine(_tempRoot, "janitor_" + policy));
            var storage = new StorageConfig { KeepHeavyArtifacts = policy, KeepTopK = 1, KeepAllStls = true, ExportDatasetManifest = false };

            JanitorReport report = ArtifactJanitor.Prune(Path.GetDirectoryName(caseDir)!, new[] { champ, loser }, storage);

            Assert.Equal(1, report.VariantsPruned);
            foreach (string dir in new[] { caseDir, Path.Combine(caseDir, "refined") })
            {
                Assert.False(System.IO.File.Exists(Path.Combine(dir, "mesh.inp")));
                Assert.False(System.IO.File.Exists(Path.Combine(dir, "job.vtu")));
                Assert.True(System.IO.File.Exists(Path.Combine(dir, "mesh_meta.json")));
            }
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "fem_summary.json")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "input_mm.stl")));
            Assert.True(System.IO.File.Exists(topStl));
            Assert.True(System.IO.File.Exists(Path.Combine(Path.GetDirectoryName(caseDir)!, "results.csv")));

            // Idempotent: a second pass finds nothing left to prune
            Assert.Equal(0, ArtifactJanitor.Prune(Path.GetDirectoryName(caseDir)!, new[] { champ, loser }, storage).VariantsPruned);
        }

        [Fact]
        public void Janitor_Keeps_FemCase_Vtu_With_ExportDatasetManifest_And_Everything_For_Protected_Variants()
        {
            var (caseDir, _, champ, loser) = CreateFemRun(Path.Combine(_tempRoot, "janitor_dataset"));
            var storage = new StorageConfig { KeepHeavyArtifacts = "ChampionOnly", KeepAllStls = false, ExportDatasetManifest = true };
            ArtifactJanitor.Prune(Path.GetDirectoryName(caseDir)!, new[] { champ, loser }, storage);
            Assert.False(System.IO.File.Exists(Path.Combine(caseDir, "mesh.inp")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "job.vtu")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "refined", "job.vtu")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir, "input_mm.stl"))); // dataset export protects STLs

            var (caseDir2, _, champ2, loser2) = CreateFemRun(Path.Combine(_tempRoot, "janitor_protected"));
            ArtifactJanitor.Prune(Path.GetDirectoryName(caseDir2)!, new[] { champ2, loser2 }, new StorageConfig { KeepHeavyArtifacts = "All" });
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir2, "mesh.inp")));
            Assert.True(System.IO.File.Exists(Path.Combine(caseDir2, "job.vtu")));
        }
    }
}
