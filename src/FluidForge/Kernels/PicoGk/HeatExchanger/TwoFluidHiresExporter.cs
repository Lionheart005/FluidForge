using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluidForge.Core;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>Options for <see cref="TwoFluidHiresExporter"/> (O12).</summary>
    public sealed class HiresExportOptions
    {
        /// <summary>Grid spacing of the isosurface extraction in mm.</summary>
        public float VoxelSizeMm { get; init; } = 0.2f;

        /// <summary>Height of one Z-slab in mm. Only one slab (its vertices and triangles) is held in RAM at a time.</summary>
        public float SlabHeightMm { get; init; } = 20f;

        /// <summary>Places every vertex on <c>sdf == 0</c> by a secant search (Illinois) on its grid edge instead of linear interpolation.</summary>
        public bool ProjectToSdf { get; init; } = true;

        /// <summary>Secant iterations per vertex when <see cref="ProjectToSdf"/> is on.</summary>
        public int ProjectionIterations { get; init; } = 3;

        /// <summary>Maximum deviation of a simplified flat region from the unsimplified surface, in mm.</summary>
        public float MaxSimplificationErrorMm { get; init; } = 0.05f;

        /// <summary>Removes interior vertices of flat regions by edge collapse. Slab boundary vertices are never touched.</summary>
        public bool SimplifyFlatRegions { get; init; } = true;

        /// <summary>
        /// Optional cut body. <b>Convention: <c>cutOutSdf(p) &lt; 0</c> marks material that is REMOVED.</b>
        /// The exported field is <c>keepSdf = MathF.Max(solidSdf, -cutOutSdf)</c>; the cut face is closed automatically.
        /// </summary>
        public Func<Vector3, float>? CutOutSdf { get; init; }

        /// <summary>Reference volume (e.g. from the optimisation run) for the volume comparison; 0 = no comparison.</summary>
        public float ReferenceVolumeMm3 { get; init; }

        internal HiresExportOptions With(Func<Vector3, float>? cutOut, float referenceVolume) => new()
        {
            VoxelSizeMm = VoxelSizeMm,
            SlabHeightMm = SlabHeightMm,
            ProjectToSdf = ProjectToSdf,
            ProjectionIterations = ProjectionIterations,
            MaxSimplificationErrorMm = MaxSimplificationErrorMm,
            SimplifyFlatRegions = SimplifyFlatRegions,
            CutOutSdf = cutOut,
            ReferenceVolumeMm3 = referenceVolume,
        };
    }

    /// <summary>Result of one streamed STL export.</summary>
    public sealed record HiresStlStats(
        string Path,
        ulong TriangleCount,
        double VolumeMm3,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        int SlabCount,
        int RemovedVertices);

    /// <summary>One exported file in <see cref="HiresExportManifest"/>.</summary>
    public sealed class HiresPartManifest
    {
        public string Name { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public ulong TriangleCount { get; init; }
        public double VolumeMm3 { get; init; }
        public float[] BoundsMin { get; init; } = Array.Empty<float>();
        public float[] BoundsMax { get; init; } = Array.Empty<float>();
        public string Sha256 { get; init; } = string.Empty;
    }

    /// <summary>Content of <c>export-manifest.json</c>.</summary>
    public sealed class HiresExportManifest
    {
        public string Project { get; init; } = string.Empty;
        public string Variant { get; init; } = string.Empty;
        public float VoxelSizeMm { get; init; }
        public float SlabHeightMm { get; init; }
        public bool ProjectToSdf { get; init; }
        public int ProjectionIterations { get; init; }
        public bool SimplifyFlatRegions { get; init; }
        public float MaxSimplificationErrorMm { get; init; }
        public bool CutApplied { get; init; }
        public string CutConvention { get; init; } = "keepSdf = max(solidSdf, -cutOutSdf); cutOutSdf < 0 is removed";
        public bool PartsCut { get; init; }
        public string CoordinateSystem { get; init; } = "all files share the project coordinate system (mm)";
        public float[] BoundsMin { get; init; } = Array.Empty<float>();
        public float[] BoundsMax { get; init; } = Array.Empty<float>();
        public double ReferenceVolumeMm3 { get; init; }
        public double FullVolumeMm3 { get; init; }
        /// <summary>(full - reference) / reference * 100; null without reference.</summary>
        public double? VolumeDeviationPercent { get; init; }
        /// <summary>False when the volume deviates by more than 1 % from the reference (or a mesh check failed).</summary>
        public bool WithinTolerance { get; set; } = true;
        public string CreatedUtc { get; init; } = string.Empty;
        public List<HiresPartManifest> Files { get; init; } = new();
    }

    /// <summary>
    /// Fields of one variant for <see cref="TwoFluidHiresExporter.ExportAssembly"/>. All fields: &lt; 0 inside, same
    /// coordinate system. Only <see cref="Full"/> is required.
    /// </summary>
    public sealed class HiresAssembly
    {
        public string ProjectName { get; init; } = string.Empty;
        public string VariantId { get; init; } = string.Empty;
        public required Func<Vector3, float> Full { get; init; }
        public required Vector3 BoundsMin { get; init; }
        public required Vector3 BoundsMax { get; init; }
        public Func<Vector3, float>? Core { get; init; }
        public Func<Vector3, float>? Shell { get; init; }
        public Func<Vector3, float>? FluidHot { get; init; }
        public Func<Vector3, float>? FluidCold { get; init; }
        /// <summary>Volume of the variant from the optimisation run (mm³), 0 = unknown. Overrides the option value when &gt; 0.</summary>
        public float ReferenceVolumeMm3 { get; init; }
    }

    /// <summary>
    /// Binary STL writer that streams triangles straight to disk (never keeps them in RAM). Header + a placeholder count
    /// are written first; <see cref="Complete"/> seeks back to byte 80 and writes the real count.
    /// Accumulates signed volume (double) and bounds on the fly.
    /// </summary>
    public sealed class StreamingBinaryStlWriter : IDisposable
    {
        private readonly FileStream _stream;
        private readonly BinaryWriter _writer;
        private double _signedVolume;
        private Vector3 _min = new(float.PositiveInfinity);
        private Vector3 _max = new(float.NegativeInfinity);
        private bool _completed;

        public StreamingBinaryStlWriter(string path, string header = "FluidForge hires export (O12)")
        {
            string? directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            Path = path;
            _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20);
            _writer = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: true);

            byte[] headerBytes = new byte[80];
            byte[] text = Encoding.ASCII.GetBytes(header);
            Array.Copy(text, headerBytes, Math.Min(text.Length, 80));
            _writer.Write(headerBytes);
            _writer.Write(0u);
        }

        public string Path { get; }
        public ulong TriangleCount { get; private set; }
        public double SignedVolumeMm3 => _signedVolume;
        public Vector3 BoundsMin => TriangleCount == 0 ? Vector3.Zero : _min;
        public Vector3 BoundsMax => TriangleCount == 0 ? Vector3.Zero : _max;

        public void WriteTriangle(StlTriangle t)
        {
            if (_completed) throw new InvalidOperationException("STL writer already completed.");
            if (TriangleCount >= uint.MaxValue) throw new InvalidOperationException("Binary STL cannot hold more than uint.MaxValue triangles.");

            Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
            float len = n.Length();
            n = len > 0f ? n / len : Vector3.Zero;
            WriteVector(n);
            WriteVector(t.A);
            WriteVector(t.B);
            WriteVector(t.C);
            _writer.Write((ushort)0);

            TriangleCount++;
            var a = new Vector3D(t.A); var b = new Vector3D(t.B); var c = new Vector3D(t.C);
            _signedVolume += a.Dot(b.Cross(c)) / 6.0;
            _min = Vector3.Min(_min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
            _max = Vector3.Max(_max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
        }

        public void WriteTriangles(IEnumerable<StlTriangle> triangles)
        {
            foreach (StlTriangle t in triangles) WriteTriangle(t);
        }

        /// <summary>Writes the real triangle count at byte 80 and flushes. Idempotent.</summary>
        public void Complete()
        {
            if (_completed) return;
            _writer.Flush();
            _stream.Seek(80, SeekOrigin.Begin);
            _writer.Write((uint)TriangleCount);
            _writer.Flush();
            _stream.Seek(0, SeekOrigin.End);
            _completed = true;
        }

        public void Dispose()
        {
            try { Complete(); }
            finally
            {
                _writer.Dispose();
                _stream.Dispose();
            }
        }

        private void WriteVector(Vector3 v)
        {
            _writer.Write(v.X);
            _writer.Write(v.Y);
            _writer.Write(v.Z);
        }

        private readonly struct Vector3D
        {
            private readonly double _x, _y, _z;
            public Vector3D(Vector3 v) { _x = v.X; _y = v.Y; _z = v.Z; }
            private Vector3D(double x, double y, double z) { _x = x; _y = y; _z = z; }
            public double Dot(Vector3D o) => _x * o._x + _y * o._y + _z * o._z;
            public Vector3D Cross(Vector3D o) => new(_y * o._z - _z * o._y, _z * o._x - _x * o._z, _x * o._y - _y * o._x);
        }
    }

    /// <summary>Result of <see cref="TwoFluidHiresExporter.CheckBinaryStlWatertightness"/> (edges counted after welding).</summary>
    public sealed record StlWatertightnessReport(ulong TriangleCount, long OpenEdges, long NonManifoldEdges, long DegenerateTriangles, double SignedVolumeMm3)
    {
        public bool IsWatertight => TriangleCount > 0 && OpenEdges == 0 && NonManifoldEdges == 0;
    }

    /// <summary>
    /// O12: high-resolution, watertight STL export of arbitrary SDF fields, independent of the PicoGK voxel scope.
    ///
    /// <para><b>Method:</b> deterministic marching tetrahedra (6 tets per cube around the main diagonal) on a regular
    /// grid, processed layer pair by layer pair in Z-slabs. Only two Z-layers of field values (<c>float[nx*ny]</c>) plus
    /// the current slab's mesh are in RAM. Neighbouring slabs share the very same boundary layer array, and every edge
    /// vertex is computed from its canonically ordered grid endpoints, so vertices on slab seams are bit-identical:
    /// no seam, no internal caps, 0 open / 0 non-manifold edges by construction.</para>
    ///
    /// <para><b>No voxel stairs:</b> each vertex is placed on <c>sdf == 0</c> by an Illinois secant search along its
    /// grid edge (<see cref="HiresExportOptions.ProjectToSdf"/>).</para>
    ///
    /// <para><b>Simplification:</b> optional greedy edge collapse of interior vertices whose one-ring is planar within
    /// <c>MaxSimplificationErrorMm / 2</c>; surviving vertices are never moved (they stay exactly on the surface). Each
    /// surviving vertex carries the accumulated deviation of the patches collapsed into it; a collapse v → u is only
    /// allowed while <c>err[v] + err[u] + localDev ≤ MaxSimplificationErrorMm</c>, so repeated passes cannot exceed it.
    /// Vertices on slab boundary layers are locked and no new edge between two locked vertices is created, so the file
    /// stays watertight.</para>
    /// </summary>
    public static class TwoFluidHiresExporter
    {
        // =============================================================================================================
        // O12 / K4: memory-bounded watertightness check for arbitrarily large binary STLs
        // =============================================================================================================

        private readonly record struct QuantizedVertex(long X, long Y, long Z)
        {
            public int CompareTo(QuantizedVertex o) => X != o.X ? X.CompareTo(o.X) : Y != o.Y ? Y.CompareTo(o.Y) : Z.CompareTo(o.Z);
        }

        private readonly record struct EdgeKey(QuantizedVertex A, QuantizedVertex B);

        /// <summary>
        /// Streams a binary STL in up to <paramref name="bucketCount"/> passes; each pass only counts the welded, undirected
        /// edges whose 64-bit hash falls into that bucket, so peak RAM is ~ (edges / buckets) dictionary entries plus a 4 MB
        /// read buffer. Deterministic. Vertices are welded by rounding to a grid of <paramref name="weldToleranceMm"/>.
        /// Files with ≤ 200k triangles use a single pass.
        /// </summary>
        public static StlWatertightnessReport CheckBinaryStlWatertightness(string stlPath, float weldToleranceMm = 1e-4f, int bucketCount = 16)
            => CheckBinaryStlWatertightnessCore(stlPath, weldToleranceMm, bucketCount, smallFileThreshold: 200_000);

        /// <summary>Test hook: same as <see cref="CheckBinaryStlWatertightness"/> with a configurable single-pass threshold.</summary>
        internal static StlWatertightnessReport CheckBinaryStlWatertightnessCore(string stlPath, float weldToleranceMm, int bucketCount, uint smallFileThreshold)
        {
            ArgumentException.ThrowIfNullOrEmpty(stlPath);
            if (!(weldToleranceMm > 0f)) throw new ArgumentOutOfRangeException(nameof(weldToleranceMm));
            const int RecordSize = 50;
            uint triCount;
            using (var probe = new FileStream(stlPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (probe.Length < 84) throw new InvalidDataException($"'{stlPath}' is too short for a binary STL.");
                byte[] head = new byte[84];
                probe.ReadExactly(head);
                triCount = BitConverter.ToUInt32(head, 80);
                if (84L + (long)RecordSize * triCount > probe.Length)
                    throw new InvalidDataException($"'{stlPath}': header announces {triCount} triangles but the file is truncated.");
            }

            int effectiveBuckets = triCount <= smallFileThreshold ? 1 : Math.Clamp(bucketCount, 1, 64);
            double inv = 1.0 / weldToleranceMm;
            long open = 0, nonManifold = 0, degenerate = 0;
            double volume = 0.0;
            const int TrisPerChunk = 80_000; // 4 MB
            byte[] buffer = new byte[TrisPerChunk * RecordSize];
            var q = new QuantizedVertex[3];
            var p = new double[9];

            for (int b = 0; b < effectiveBuckets; b++)
            {
                var counts = new Dictionary<EdgeKey, int>();
                using (var stream = new FileStream(stlPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 22, FileOptions.SequentialScan))
                {
                    stream.Seek(84, SeekOrigin.Begin);
                    uint remaining = triCount;
                    while (remaining > 0)
                    {
                        int n = (int)Math.Min(remaining, (uint)TrisPerChunk);
                        stream.ReadExactly(buffer, 0, n * RecordSize);
                        remaining -= (uint)n;
                        for (int i = 0; i < n; i++)
                        {
                            int off = i * RecordSize + 12;
                            for (int c = 0; c < 9; c++) p[c] = BitConverter.ToSingle(buffer, off + 4 * c);
                            for (int k = 0; k < 3; k++)
                                q[k] = new QuantizedVertex((long)Math.Round(p[3 * k] * inv), (long)Math.Round(p[3 * k + 1] * inv), (long)Math.Round(p[3 * k + 2] * inv));
                            if (b == 0)
                                volume += (p[0] * (p[4] * p[8] - p[5] * p[7]) + p[1] * (p[5] * p[6] - p[3] * p[8]) + p[2] * (p[3] * p[7] - p[4] * p[6])) / 6.0;
                            if (q[0] == q[1] || q[1] == q[2] || q[0] == q[2])
                            {
                                if (b == 0) degenerate++;
                                continue;
                            }
                            for (int e = 0; e < 3; e++)
                            {
                                QuantizedVertex u = q[e], v = q[(e + 1) % 3];
                                EdgeKey key = u.CompareTo(v) <= 0 ? new EdgeKey(u, v) : new EdgeKey(v, u);
                                if (effectiveBuckets > 1 && (int)(EdgeHash(key) % (ulong)effectiveBuckets) != b) continue;
                                counts[key] = counts.TryGetValue(key, out int cnt) ? cnt + 1 : 1;
                            }
                        }
                    }
                }
                foreach (int c in counts.Values)
                {
                    if (c == 1) open++;
                    else if (c > 2) nonManifold++;
                }
            }
            return new StlWatertightnessReport(triCount, open, nonManifold, degenerate, volume);
        }

        private static ulong EdgeHash(EdgeKey k)
        {
            ulong h = 0x9E3779B97F4A7C15UL;
            h = Mix(h ^ (ulong)k.A.X); h = Mix(h ^ (ulong)k.A.Y); h = Mix(h ^ (ulong)k.A.Z);
            h = Mix(h ^ (ulong)k.B.X); h = Mix(h ^ (ulong)k.B.Y); h = Mix(h ^ (ulong)k.B.Z);
            return h;

            static ulong Mix(ulong z)
            {
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>Fractional grid shift (in voxels) so axis-aligned faces at "round" coordinates never hit grid points exactly.</summary>
        private const float GridShiftFraction = 0.0137f;

        /// <summary>Relative volume tolerance against the reference volume (1 %).</summary>
        public const double VolumeTolerance = 0.01;

        private static readonly int[][] CubeCorners =
        {
            new[] { 0, 0, 0 }, new[] { 1, 0, 0 }, new[] { 1, 1, 0 }, new[] { 0, 1, 0 },
            new[] { 0, 0, 1 }, new[] { 1, 0, 1 }, new[] { 1, 1, 1 }, new[] { 0, 1, 1 },
        };

        /// <summary>Six tetrahedra sharing the diagonal 0–6; face diagonals are consistent between neighbouring cubes.</summary>
        private static readonly int[][] Tetrahedra =
        {
            new[] { 0, 1, 2, 6 }, new[] { 0, 2, 3, 6 }, new[] { 0, 3, 7, 6 },
            new[] { 0, 7, 4, 6 }, new[] { 0, 4, 5, 6 }, new[] { 0, 5, 1, 6 },
        };

        /// <summary>
        /// Extracts the zero isosurface of <paramref name="sdf"/> (&lt; 0 inside) within the bounds and streams it into a
        /// binary STL. With <see cref="HiresExportOptions.CutOutSdf"/> the field <c>max(sdf, -cutOutSdf)</c> is exported.
        /// </summary>
        public static HiresStlStats ExportSdfSlabbed(
            Func<Vector3, float> sdf,
            Vector3 boundsMin,
            Vector3 boundsMax,
            string outputStlPath,
            HiresExportOptions options)
        {
            ArgumentNullException.ThrowIfNull(sdf);
            ArgumentNullException.ThrowIfNull(options);
            if (string.IsNullOrWhiteSpace(outputStlPath)) throw new ArgumentException("Output path must not be empty.", nameof(outputStlPath));
            float v = options.VoxelSizeMm;
            if (!(v > 0f) || float.IsInfinity(v)) throw new ArgumentOutOfRangeException(nameof(options), "VoxelSizeMm must be > 0.");
            if (!(boundsMax.X > boundsMin.X && boundsMax.Y > boundsMin.Y && boundsMax.Z > boundsMin.Z))
                throw new ArgumentException("boundsMax must be greater than boundsMin on all axes.");

            Func<Vector3, float> field = options.CutOutSdf is { } cut
                ? p => MathF.Max(sdf(p), -cut(p))
                : sdf;

            // Two padding cells on each side guarantee a closed surface even if the part touches the bounds.
            Vector3 origin = boundsMin - new Vector3(2f * v) - new Vector3(GridShiftFraction * v);
            Vector3 extent = boundsMax - boundsMin;
            int nx = (int)MathF.Ceiling(extent.X / v) + 5;
            int ny = (int)MathF.Ceiling(extent.Y / v) + 5;
            int nz = (int)MathF.Ceiling(extent.Z / v) + 5;
            if ((long)nx * ny > int.MaxValue) throw new ArgumentException("Cross section too large for the given voxel size.");

            int cellsPerSlab = Math.Max(1, (int)MathF.Round(options.SlabHeightMm / v));
            var grid = new Grid(origin, v, nx, ny, nz);

            using var writer = new StreamingBinaryStlWriter(outputStlPath);
            float[] lower = new float[nx * ny];
            float[] upper = new float[nx * ny];
            EvaluateLayer(field, grid, 0, lower);

            int slabCount = 0;
            int removedVertices = 0;
            for (int k0 = 0; k0 < nz - 1; k0 += cellsPerSlab)
            {
                int k1 = Math.Min(nz - 1, k0 + cellsPerSlab);
                var mesh = new SlabMesh(k0, k1);
                for (int k = k0; k < k1; k++)
                {
                    EvaluateLayer(field, grid, k + 1, upper);
                    MarchLayerPair(field, grid, k, lower, upper, mesh, options);
                    // The upper layer becomes the lower layer of the next pair (and of the next slab): shared array.
                    (lower, upper) = (upper, lower);
                }

                if (options.SimplifyFlatRegions && options.MaxSimplificationErrorMm > 0f)
                    removedVertices += mesh.Simplify(options.MaxSimplificationErrorMm);
                mesh.WriteTo(writer);
                slabCount++;
            }

            writer.Complete();
            return new HiresStlStats(
                outputStlPath, writer.TriangleCount, Math.Abs(writer.SignedVolumeMm3),
                writer.BoundsMin, writer.BoundsMax, slabCount, removedVertices);
        }

        /// <summary>
        /// Exports <c>full.stl</c>, optionally <c>cut.stl</c>, the parts under <c>parts/</c> (core, shell, cut_caps,
        /// fluid_hot, fluid_cold — only those provided) and <c>export-manifest.json</c> with SHA-256 checksums.
        /// When a cut body is set, the parts are cut as well so they line up with <c>cut.stl</c>.
        /// </summary>
        public static HiresExportManifest ExportAssembly(HiresAssembly assembly, string outputDirectory, HiresExportOptions options)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            ArgumentNullException.ThrowIfNull(options);
            Directory.CreateDirectory(outputDirectory);
            string partsDirectory = Path.Combine(outputDirectory, "parts");
            Directory.CreateDirectory(partsDirectory);

            float reference = assembly.ReferenceVolumeMm3 > 0f ? assembly.ReferenceVolumeMm3 : options.ReferenceVolumeMm3;
            Func<Vector3, float>? cut = options.CutOutSdf;
            HiresExportOptions uncut = options.With(null, reference);
            HiresExportOptions partOptions = options.With(cut, reference);
            var files = new List<HiresPartManifest>();

            HiresPartManifest Export(string name, string relativePath, Func<Vector3, float> field, HiresExportOptions o)
            {
                string path = Path.Combine(outputDirectory, relativePath);
                HiresStlStats stats = ExportSdfSlabbed(field, assembly.BoundsMin, assembly.BoundsMax, path, o);
                var part = new HiresPartManifest
                {
                    Name = name,
                    RelativePath = relativePath.Replace('\\', '/'),
                    TriangleCount = stats.TriangleCount,
                    VolumeMm3 = stats.VolumeMm3,
                    BoundsMin = ToArray(stats.BoundsMin),
                    BoundsMax = ToArray(stats.BoundsMax),
                    Sha256 = ComputeSha256(path),
                };
                files.Add(part);
                return part;
            }

            HiresPartManifest full = Export("full", "full.stl", assembly.Full, uncut);
            if (cut != null) Export("cut", "cut.stl", assembly.Full, partOptions);
            if (assembly.Core != null) Export("core", Path.Combine("parts", "core.stl"), assembly.Core, partOptions);
            if (assembly.Shell != null) Export("shell", Path.Combine("parts", "shell.stl"), assembly.Shell, partOptions);
            if (cut != null)
            {
                // Cap slab of thickness 3 voxels on the REMOVED side (cutOutSdf ∈ [-3v, 0]) inside the solid: thick
                // enough to be resolved without holes/slivers, and offset from the cut face of cut.stl (no z-fighting).
                float halfBand = 1.5f * options.VoxelSizeMm;
                Func<Vector3, float> solid = assembly.Full;
                Export("cut_caps", Path.Combine("parts", "cut_caps.stl"),
                       p => MathF.Max(solid(p), MathF.Abs(cut(p) + halfBand) - halfBand), uncut);
            }
            if (assembly.FluidHot != null) Export("fluid_hot", Path.Combine("parts", "fluid_hot.stl"), assembly.FluidHot, partOptions);
            if (assembly.FluidCold != null) Export("fluid_cold", Path.Combine("parts", "fluid_cold.stl"), assembly.FluidCold, partOptions);

            var manifest = new HiresExportManifest
            {
                Project = assembly.ProjectName,
                Variant = assembly.VariantId,
                VoxelSizeMm = options.VoxelSizeMm,
                SlabHeightMm = options.SlabHeightMm,
                ProjectToSdf = options.ProjectToSdf,
                ProjectionIterations = options.ProjectionIterations,
                SimplifyFlatRegions = options.SimplifyFlatRegions,
                MaxSimplificationErrorMm = options.MaxSimplificationErrorMm,
                CutApplied = cut != null,
                PartsCut = cut != null,
                BoundsMin = ToArray(assembly.BoundsMin),
                BoundsMax = ToArray(assembly.BoundsMax),
                ReferenceVolumeMm3 = reference,
                FullVolumeMm3 = full.VolumeMm3,
                VolumeDeviationPercent = reference > 0f ? (full.VolumeMm3 - reference) / reference * 100.0 : null,
                WithinTolerance = !(reference > 0f) || Math.Abs(full.VolumeMm3 - reference) / reference <= VolumeTolerance,
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                Files = files,
            };

            string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(outputDirectory, "export-manifest.json"), json);
            return manifest;
        }

        /// <summary>Lower-case hex SHA-256 of a file.</summary>
        public static string ComputeSha256(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private static float[] ToArray(Vector3 v) => new[] { v.X, v.Y, v.Z };

        // ---------------------------------------------------------------- grid & marching

        private readonly struct Grid
        {
            public Grid(Vector3 origin, float voxel, int nx, int ny, int nz)
            {
                Origin = origin; Voxel = voxel; Nx = nx; Ny = ny; Nz = nz;
            }

            public Vector3 Origin { get; }
            public float Voxel { get; }
            public int Nx { get; }
            public int Ny { get; }
            public int Nz { get; }

            /// <summary>The single place grid coordinates are computed, so every caller gets bit-identical points.</summary>
            public Vector3 Point(int i, int j, int k) =>
                new(Origin.X + i * Voxel, Origin.Y + j * Voxel, Origin.Z + k * Voxel);

            public long Index(int i, int j, int k) => i + (long)Nx * (j + (long)Ny * k);
        }

        private static void EvaluateLayer(Func<Vector3, float> field, Grid grid, int k, float[] layer)
        {
            int nx = grid.Nx;
            Parallel.For(0, grid.Ny, j =>
            {
                int row = j * nx;
                for (int i = 0; i < nx; i++)
                {
                    float d = field(grid.Point(i, j, k));
                    layer[row + i] = float.IsNaN(d) ? 1f : d;
                }
            });
        }

        private static void MarchLayerPair(
            Func<Vector3, float> field, Grid grid, int k, float[] lower, float[] upper, SlabMesh mesh, HiresExportOptions options)
        {
            int nx = grid.Nx;
            Span<float> values = stackalloc float[8];
            Span<int> ci = stackalloc int[8];
            Span<int> cj = stackalloc int[8];
            Span<int> ck = stackalloc int[8];

            for (int j = 0; j < grid.Ny - 1; j++)
            {
                for (int i = 0; i < nx - 1; i++)
                {
                    int insideCount = 0;
                    for (int c = 0; c < 8; c++)
                    {
                        int[] o = CubeCorners[c];
                        ci[c] = i + o[0]; cj[c] = j + o[1]; ck[c] = k + o[2];
                        float[] layer = o[2] == 0 ? lower : upper;
                        values[c] = layer[cj[c] * nx + ci[c]];
                        if (values[c] < 0f) insideCount++;
                    }
                    if (insideCount == 0 || insideCount == 8) continue;

                    foreach (int[] tet in Tetrahedra)
                        MarchTetrahedron(field, grid, tet, values, ci, cj, ck, mesh, options);
                }
            }
        }

        private static void MarchTetrahedron(
            Func<Vector3, float> field, Grid grid, int[] tet, ReadOnlySpan<float> values,
            ReadOnlySpan<int> ci, ReadOnlySpan<int> cj, ReadOnlySpan<int> ck, SlabMesh mesh, HiresExportOptions options)
        {
            Span<int> inside = stackalloc int[4];
            Span<int> outside = stackalloc int[4];
            int nIn = 0, nOut = 0;
            for (int t = 0; t < 4; t++)
            {
                int c = tet[t];
                if (values[c] < 0f) inside[nIn++] = c; else outside[nOut++] = c;
            }
            if (nIn == 0 || nOut == 0) return;

            if (nIn == 1 || nOut == 1)
            {
                bool single = nIn == 1;
                int apex = single ? inside[0] : outside[0];
                Span<int> others = single ? outside : inside;
                int a = Vertex(field, grid, apex, others[0], values, ci, cj, ck, mesh, options);
                int b = Vertex(field, grid, apex, others[1], values, ci, cj, ck, mesh, options);
                int c = Vertex(field, grid, apex, others[2], values, ci, cj, ck, mesh, options);
                Vector3 pApex = Corner(grid, apex, ci, cj, ck);
                Vector3 pOthers = Corner(grid, others[0], ci, cj, ck) + Corner(grid, others[1], ci, cj, ck) + Corner(grid, others[2], ci, cj, ck);
                Vector3 direction = single ? pOthers - 3f * pApex : 3f * pApex - pOthers;
                mesh.AddTriangle(a, b, c, direction);
            }
            else
            {
                int i1 = inside[0], i2 = inside[1], o1 = outside[0], o2 = outside[1];
                int q0 = Vertex(field, grid, i1, o1, values, ci, cj, ck, mesh, options);
                int q1 = Vertex(field, grid, i1, o2, values, ci, cj, ck, mesh, options);
                int q2 = Vertex(field, grid, i2, o2, values, ci, cj, ck, mesh, options);
                int q3 = Vertex(field, grid, i2, o1, values, ci, cj, ck, mesh, options);
                Vector3 direction = Corner(grid, o1, ci, cj, ck) + Corner(grid, o2, ci, cj, ck)
                                  - Corner(grid, i1, ci, cj, ck) - Corner(grid, i2, ci, cj, ck);
                mesh.AddTriangle(q0, q1, q2, direction);
                mesh.AddTriangle(q0, q2, q3, direction);
            }
        }

        private static int Vertex(Func<Vector3, float> field, Grid grid, int a, int b, ReadOnlySpan<float> values,
                                  ReadOnlySpan<int> ci, ReadOnlySpan<int> cj, ReadOnlySpan<int> ck, SlabMesh mesh, HiresExportOptions options)
            => mesh.EdgeVertex(field, grid, ci[a], cj[a], ck[a], values[a], ci[b], cj[b], ck[b], values[b], options);

        private static Vector3 Corner(Grid grid, int c, ReadOnlySpan<int> ci, ReadOnlySpan<int> cj, ReadOnlySpan<int> ck)
            => grid.Point(ci[c], cj[c], ck[c]);

        /// <summary>
        /// Zero of the field on the segment inside(f&lt;0) → outside(f≥0) by the Illinois variant of regula falsi.
        /// Deterministic: always called with the canonically ordered endpoints.
        /// </summary>
        private static Vector3 FindZero(Func<Vector3, float> field, Vector3 pIn, float fIn, Vector3 pOut, float fOut, HiresExportOptions options)
        {
            float t = Interpolate(fIn, fOut);
            if (!options.ProjectToSdf || options.ProjectionIterations <= 0) return Vector3.Lerp(pIn, pOut, t);

            float a = 0f, b = 1f, fa = fIn, fb = fOut;
            int side = 0;
            for (int iteration = 0; iteration < options.ProjectionIterations; iteration++)
            {
                float f = field(Vector3.Lerp(pIn, pOut, t));
                if (float.IsNaN(f) || f == 0f) break;
                if (f < 0f)
                {
                    a = t; fa = f;
                    if (side == -1) fb *= 0.5f;
                    side = -1;
                }
                else
                {
                    b = t; fb = f;
                    if (side == 1) fa *= 0.5f;
                    side = 1;
                }
                t = a + (b - a) * Interpolate(fa, fb);
            }
            return Vector3.Lerp(pIn, pOut, Math.Clamp(t, EdgeClampEps, 1f - EdgeClampEps));
        }

        /// <summary>
        /// Edge-parameter margin: a corner value f == 0 would otherwise snap t to exactly 0/1, so several edges collapse
        /// onto the same grid node (±1 ULP) → degenerate triangles / non-manifold pinch edges (count 4, openEdges 0).
        /// 2e-3 · 0.22 mm voxel = 0.44 µm (≫ weld tolerance 1e-4 mm, invisible geometrically).
        /// </summary>
        private const float EdgeClampEps = 2e-3f;

        private static float Interpolate(float fIn, float fOut)
        {
            float denominator = fIn - fOut;
            float t = denominator != 0f ? fIn / denominator : 0.5f;
            return float.IsFinite(t) ? Math.Clamp(t, EdgeClampEps, 1f - EdgeClampEps) : 0.5f;
        }

        // ---------------------------------------------------------------- slab mesh

        private sealed class SlabMesh
        {
            private readonly int _k0, _k1;
            private readonly Dictionary<(long, long), int> _edgeVertices = new();
            private readonly List<Vector3> _positions = new();
            private readonly List<bool> _locked = new();
            private readonly List<int> _triangles = new();

            public SlabMesh(int k0, int k1)
            {
                _k0 = k0; _k1 = k1;
            }

            public int EdgeVertex(Func<Vector3, float> field, Grid grid,
                                  int ia, int ja, int ka, float fa, int ib, int jb, int kb, float fb, HiresExportOptions options)
            {
                long la = grid.Index(ia, ja, ka), lb = grid.Index(ib, jb, kb);
                if (la > lb)
                {
                    (ia, ib) = (ib, ia); (ja, jb) = (jb, ja); (ka, kb) = (kb, ka); (fa, fb) = (fb, fa); (la, lb) = (lb, la);
                }
                if (_edgeVertices.TryGetValue((la, lb), out int existing)) return existing;

                Vector3 pa = grid.Point(ia, ja, ka), pb = grid.Point(ib, jb, kb);
                // Canonical order (lower index first) for the search; orientation of the search by sign only.
                Vector3 p = fa < 0f ? FindZero(field, pa, fa, pb, fb, options) : FindZero(field, pb, fb, pa, fa, options);

                int index = _positions.Count;
                _positions.Add(p);
                // Vertices on an edge lying entirely in a slab boundary layer are shared with the neighbouring slab.
                _locked.Add(ka == kb && (ka == _k0 || ka == _k1));
                _edgeVertices[(la, lb)] = index;
                return index;
            }

            public void AddTriangle(int a, int b, int c, Vector3 outward)
            {
                if (a == b || b == c || c == a) return;
                Vector3 pa = _positions[a], pb = _positions[b], pc = _positions[c];
                if (pa == pb || pb == pc || pc == pa) return; // degenerate (vertex on a grid corner)
                Vector3 normal = Vector3.Cross(pb - pa, pc - pa);
                if (Vector3.Dot(normal, outward) < 0f) (b, c) = (c, b);
                _triangles.Add(a); _triangles.Add(b); _triangles.Add(c);
            }

            public void WriteTo(StreamingBinaryStlWriter writer)
            {
                for (int t = 0; t < _triangles.Count; t += 3)
                {
                    int a = _triangles[t];
                    if (a < 0) continue;
                    writer.WriteTriangle(new StlTriangle(_positions[a], _positions[_triangles[t + 1]], _positions[_triangles[t + 2]]));
                }
            }

            /// <summary>Greedy edge collapse of flat interior vertices. Returns the number of removed vertices.</summary>
            public int Simplify(float maxErrorMm)
            {
                int vertexCount = _positions.Count;
                int triangleCount = _triangles.Count / 3;
                var faces = new List<int>[vertexCount];
                for (int v = 0; v < vertexCount; v++) faces[v] = new List<int>(6);
                for (int t = 0; t < triangleCount; t++)
                    for (int c = 0; c < 3; c++) faces[_triangles[3 * t + c]].Add(t);

                float planeTolerance = 0.5f * maxErrorMm;
                const float normalCosine = 0.985f;   // ~10° between face normals inside a "flat" region
                const float flipCosine = 0.9f;
                var removed = new bool[vertexCount];
                // Accumulated deviation (mm) of the patch represented by each surviving vertex.
                var vertexError = new float[vertexCount];
                int removedCount = 0;
                var ring = new HashSet<int>();
                var ringU = new HashSet<int>();

                for (int pass = 0; pass < 4; pass++)
                {
                    int removedThisPass = 0;
                    for (int v = 0; v < vertexCount; v++)
                    {
                        if (removed[v] || _locked[v]) continue;
                        faces[v].RemoveAll(t => _triangles[3 * t] < 0);
                        List<int> fv = faces[v];
                        if (fv.Count < 3) continue;

                        Vector3 pv = _positions[v];
                        Vector3 sum = Vector3.Zero;
                        foreach (int t in fv) sum += FaceNormal(t);
                        if (sum.LengthSquared() < 1e-20f) continue;
                        Vector3 n = Vector3.Normalize(sum);

                        bool flat = true;
                        float localDev = 0f;
                        ring.Clear();
                        foreach (int t in fv)
                        {
                            if (Vector3.Dot(UnitFaceNormal(t), n) < normalCosine) { flat = false; break; }
                            for (int c = 0; c < 3; c++)
                            {
                                int w = _triangles[3 * t + c];
                                if (w == v) continue;
                                float deviation = MathF.Abs(Vector3.Dot(_positions[w] - pv, n));
                                if (deviation > planeTolerance) { flat = false; break; }
                                localDev = MathF.Max(localDev, deviation);
                                ring.Add(w);
                            }
                            if (!flat) break;
                        }
                        if (!flat) continue;

                        foreach (int u in ring)
                        {
                            // Cumulative bound: deviations of earlier collapses add up along the chain.
                            float accumulated = vertexError[v] + vertexError[u] + localDev;
                            if (accumulated > maxErrorMm) continue;
                            if (TryCollapse(v, u, faces, ring, ringU, flipCosine))
                            {
                                vertexError[u] = accumulated;
                                removed[v] = true;
                                removedCount++;
                                removedThisPass++;
                                break;
                            }
                        }
                    }
                    if (removedThisPass == 0) break;
                }
                return removedCount;
            }

            private bool TryCollapse(int v, int u, List<int>[] faces, HashSet<int> ringV, HashSet<int> ringU, float flipCosine)
            {
                faces[u].RemoveAll(t => _triangles[3 * t] < 0);
                ringU.Clear();
                foreach (int t in faces[u])
                    for (int c = 0; c < 3; c++)
                    {
                        int w = _triangles[3 * t + c];
                        if (w != u) ringU.Add(w);
                    }

                // Link condition for a closed 2-manifold: exactly two common neighbours.
                int common = 0;
                foreach (int w in ringV) if (w != u && ringU.Contains(w)) common++;
                if (common != 2) return false;

                // Never create a new edge between two slab-boundary vertices (it could duplicate an edge of the next slab).
                if (_locked[u])
                    foreach (int w in ringV)
                        if (w != u && _locked[w] && !ringU.Contains(w)) return false;

                // Flip / degeneration check on the faces that survive.
                foreach (int t in faces[v])
                {
                    int a = _triangles[3 * t], b = _triangles[3 * t + 1], c = _triangles[3 * t + 2];
                    if (a == u || b == u || c == u) continue;
                    Vector3 before = UnitFaceNormal(t);
                    Vector3 pa = _positions[a == v ? u : a], pb = _positions[b == v ? u : b], pc = _positions[c == v ? u : c];
                    Vector3 after = Vector3.Cross(pb - pa, pc - pa);
                    float length = after.Length();
                    if (length < 1e-12f) return false;
                    if (Vector3.Dot(before, after / length) < flipCosine) return false;
                }

                foreach (int t in faces[v])
                {
                    int baseIndex = 3 * t;
                    int a = _triangles[baseIndex], b = _triangles[baseIndex + 1], c = _triangles[baseIndex + 2];
                    if (a == u || b == u || c == u)
                    {
                        _triangles[baseIndex] = -1;
                        continue;
                    }
                    for (int k = 0; k < 3; k++)
                        if (_triangles[baseIndex + k] == v) _triangles[baseIndex + k] = u;
                    faces[u].Add(t);
                }
                faces[v].Clear();
                return true;
            }

            private Vector3 FaceNormal(int t)
            {
                Vector3 a = _positions[_triangles[3 * t]], b = _positions[_triangles[3 * t + 1]], c = _positions[_triangles[3 * t + 2]];
                return Vector3.Cross(b - a, c - a);
            }

            private Vector3 UnitFaceNormal(int t)
            {
                Vector3 n = FaceNormal(t);
                float length = n.Length();
                return length > 0f ? n / length : Vector3.Zero;
            }
        }
    }
}
