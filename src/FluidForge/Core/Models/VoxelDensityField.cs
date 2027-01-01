using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace FluidForge.Core
{
    /// <summary>
    /// Neutral, solver- and kernel-agnostic 3D voxel density field (<c>field.topopt.field</c>, WP 7.5-FEM.2c).
    /// <para>
    /// Stored in the build frame where local +Z is the build direction: voxel <c>(i, j, k)</c> has center
    /// <c>OriginMm + ((i + 0.5) * h, (j + 0.5) * h, (k + 0.5) * h)</c> and dense index <c>i + Nx * (j + Ny * k)</c>.
    /// World coordinates map to build coordinates via <c>p_build = BuildRotation * p_world</c> (row-major 3x3 orthogonal
    /// rotation matrix) and back via <c>p_world = BuildRotation^T * p_build</c>.
    /// </para>
    /// </summary>
    public sealed class VoxelDensityField
    {
        public const string ArtifactKey = "field.topopt.field";
        public const string DefaultFileName = "density_field.ffdf";
        public const int CurrentFormatVersion = 1;
        public const float DefaultIsoLevel = 0.5f;

        private static readonly byte[] MagicBytes = { (byte)'F', (byte)'F', (byte)'D', (byte)'F' };
        private const uint FlagHasDesignVariableX = 1u << 0;
        private const uint FlagHasBeta = 1u << 1;

        public VoxelDensityField(
            int nx,
            int ny,
            int nz,
            double voxelSizeMm,
            double[] originMm,
            double[] buildRotation,
            float[] printedDensity,
            float[]? designVariableX = null,
            double? beta = null,
            float isoLevel = DefaultIsoLevel)
        {
            if (nx < 1 || ny < 1 || nz < 1)
                throw new ArgumentOutOfRangeException(nameof(nx), "Grid dimensions must be >= 1.");
            if (!double.IsFinite(voxelSizeMm) || voxelSizeMm <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), "VoxelSizeMm must be finite and > 0.");
            ArgumentNullException.ThrowIfNull(originMm);
            ArgumentNullException.ThrowIfNull(buildRotation);
            ArgumentNullException.ThrowIfNull(printedDensity);
            if (originMm.Length != 3)
                throw new ArgumentException("OriginMm must have length 3.", nameof(originMm));
            if (buildRotation.Length != 9)
                throw new ArgumentException("BuildRotation must have length 9 (row-major 3x3).", nameof(buildRotation));
            for (int i = 0; i < 3; i++)
                if (!double.IsFinite(originMm[i]))
                    throw new ArgumentException("OriginMm entries must be finite.", nameof(originMm));
            for (int i = 0; i < 9; i++)
                if (!double.IsFinite(buildRotation[i]))
                    throw new ArgumentException("BuildRotation entries must be finite.", nameof(buildRotation));

            int count = checked(nx * ny * nz);
            if (printedDensity.Length != count)
                throw new ArgumentException($"PrintedDensity length ({printedDensity.Length}) must equal Nx*Ny*Nz ({count}).", nameof(printedDensity));
            if (designVariableX != null && designVariableX.Length != count)
                throw new ArgumentException($"DesignVariableX length ({designVariableX.Length}) must equal Nx*Ny*Nz ({count}).", nameof(designVariableX));
            if (beta.HasValue && (!double.IsFinite(beta.Value) || beta.Value < 0.0))
                throw new ArgumentOutOfRangeException(nameof(beta), "Beta must be finite and >= 0.");
            if (!float.IsFinite(isoLevel) || isoLevel <= 0f || isoLevel >= 1f)
                throw new ArgumentOutOfRangeException(nameof(isoLevel), "IsoLevel must be strictly inside (0, 1).");

            Nx = nx;
            Ny = ny;
            Nz = nz;
            VoxelSizeMm = voxelSizeMm;
            OriginMm = (double[])originMm.Clone();
            BuildRotation = (double[])buildRotation.Clone();
            PrintedDensity = printedDensity;
            DesignVariableX = designVariableX;
            Beta = beta;
            IsoLevel = isoLevel;
        }

        public int Nx { get; }
        public int Ny { get; }
        public int Nz { get; }
        public double VoxelSizeMm { get; }

        /// <summary>Build-frame origin (mm) of grid node (0, 0, 0).</summary>
        public double[] OriginMm { get; }

        /// <summary>Row-major 3x3 orthogonal rotation matrix mapping world coordinates to build-frame coordinates.</summary>
        public double[] BuildRotation { get; }

        /// <summary>Printed physical density xi in [0, 1] per voxel in dense build-frame order i + Nx * (j + Ny * k).</summary>
        public float[] PrintedDensity { get; }

        /// <summary>Optional design variable x in [0, 1] per voxel (for warm-start feedback in WP 7.5-FEM.2B).</summary>
        public float[]? DesignVariableX { get; }

        /// <summary>Optional final projection sharpness beta.</summary>
        public double? Beta { get; }

        /// <summary>Isosurface density threshold (default 0.5).</summary>
        public float IsoLevel { get; }

        public int VoxelCount => Nx * Ny * Nz;

        /// <summary>Dense index i + Nx * (j + Ny * k).</summary>
        public int Index(int i, int j, int k) => i + Nx * (j + Ny * k);

        /// <summary>
        /// Converts a 3x3 rotation matrix <c>double[3, 3]</c> into row-major <c>double[9]</c>.
        /// </summary>
        public static double[] FlattenRotation(double[,] rotation)
        {
            ArgumentNullException.ThrowIfNull(rotation);
            if (rotation.GetLength(0) != 3 || rotation.GetLength(1) != 3)
                throw new ArgumentException("Rotation matrix must be 3x3.", nameof(rotation));
            return new[]
            {
                rotation[0, 0], rotation[0, 1], rotation[0, 2],
                rotation[1, 0], rotation[1, 1], rotation[1, 2],
                rotation[2, 0], rotation[2, 1], rotation[2, 2]
            };
        }

        /// <summary>
        /// Transforms a world point (mm) into continuous voxel-center coordinates <c>(fx, fy, fz)</c>
        /// where voxel <c>(i, j, k)</c> has center at <c>(i, j, k)</c>.
        /// </summary>
        public (double Fx, double Fy, double Fz) WorldToGridCoords(double wx, double wy, double wz)
        {
            double[] r = BuildRotation;
            double bx = r[0] * wx + r[1] * wy + r[2] * wz;
            double by = r[3] * wx + r[4] * wy + r[5] * wz;
            double bz = r[6] * wx + r[7] * wy + r[8] * wz;
            double invH = 1.0 / VoxelSizeMm;
            return (
                (bx - OriginMm[0]) * invH - 0.5,
                (by - OriginMm[1]) * invH - 0.5,
                (bz - OriginMm[2]) * invH - 0.5);
        }

        /// <summary>
        /// Trilinearly samples <see cref="PrintedDensity"/> at a world point <c>(wx, wy, wz)</c> (mm).
        /// Values outside the voxel grid are treated as zero so solid boundary voxels terminate cleanly
        /// at the exact outer domain faces (<c>OriginMm</c> and <c>OriginMm + N * h</c>).
        /// </summary>
        public float SampleTrilinearWorld(float wx, float wy, float wz)
        {
            (double fx, double fy, double fz) = WorldToGridCoords(wx, wy, wz);
            if (fx <= -1.0 || fy <= -1.0 || fz <= -1.0 || fx >= Nx || fy >= Ny || fz >= Nz)
                return 0f;

            int i0 = (int)Math.Floor(fx);
            int j0 = (int)Math.Floor(fy);
            int k0 = (int)Math.Floor(fz);
            double tx = fx - i0;
            double ty = fy - j0;
            double tz = fz - k0;

            double c000 = GetDensityZeroPadded(i0, j0, k0);
            double c100 = GetDensityZeroPadded(i0 + 1, j0, k0);
            double c010 = GetDensityZeroPadded(i0, j0 + 1, k0);
            double c110 = GetDensityZeroPadded(i0 + 1, j0 + 1, k0);
            double c001 = GetDensityZeroPadded(i0, j0, k0 + 1);
            double c101 = GetDensityZeroPadded(i0 + 1, j0, k0 + 1);
            double c011 = GetDensityZeroPadded(i0, j0 + 1, k0 + 1);
            double c111 = GetDensityZeroPadded(i0 + 1, j0 + 1, k0 + 1);

            double c00 = c000 + tx * (c100 - c000);
            double c10 = c010 + tx * (c110 - c010);
            double c01 = c001 + tx * (c101 - c001);
            double c11 = c011 + tx * (c111 - c011);

            double c0 = c00 + ty * (c10 - c00);
            double c1 = c01 + ty * (c11 - c01);

            return (float)(c0 + tz * (c1 - c0));
        }

        /// <summary>
        /// Evaluates a smooth signed-distance-like implicit value (mm, negative inside, zero strictly on
        /// <c>xi(x) = IsoLevel</c>, positive outside) directly from trilinearly interpolated <c>xi(x)</c>
        /// without ill-conditioned inverse projection (<c>atanh</c>):
        /// <c>d(x) = (IsoLevel - xi(x)) / max(||grad xi(x)||, g_min)</c>.
        /// </summary>
        public float SampleSignedDistanceLikeWorld(float wx, float wy, float wz)
        {
            (double fx, double fy, double fz) = WorldToGridCoords(wx, wy, wz);
            double gMin = 0.25 / VoxelSizeMm;

            if (fx <= -1.0 || fy <= -1.0 || fz <= -1.0 || fx >= Nx || fy >= Ny || fz >= Nz)
                return (float)(IsoLevel / gMin);

            int i0 = (int)Math.Floor(fx);
            int j0 = (int)Math.Floor(fy);
            int k0 = (int)Math.Floor(fz);
            double tx = fx - i0;
            double ty = fy - j0;
            double tz = fz - k0;

            double c000 = GetDensityZeroPadded(i0, j0, k0);
            double c100 = GetDensityZeroPadded(i0 + 1, j0, k0);
            double c010 = GetDensityZeroPadded(i0, j0 + 1, k0);
            double c110 = GetDensityZeroPadded(i0 + 1, j0 + 1, k0);
            double c001 = GetDensityZeroPadded(i0, j0, k0 + 1);
            double c101 = GetDensityZeroPadded(i0 + 1, j0, k0 + 1);
            double c011 = GetDensityZeroPadded(i0, j0 + 1, k0 + 1);
            double c111 = GetDensityZeroPadded(i0 + 1, j0 + 1, k0 + 1);

            double omx = 1.0 - tx;
            double omy = 1.0 - ty;
            double omz = 1.0 - tz;

            double c00 = c000 * omx + c100 * tx;
            double c10 = c010 * omx + c110 * tx;
            double c01 = c001 * omx + c101 * tx;
            double c11 = c011 * omx + c111 * tx;

            double c0 = c00 * omy + c10 * ty;
            double c1 = c01 * omy + c11 * ty;

            double xi = c0 * omz + c1 * tz;

            // Analytical gradient of trilinear interpolant with respect to grid coordinates (fx, fy, fz)
            double dxiDfx = ((c100 - c000) * omy + (c110 - c010) * ty) * omz
                          + ((c101 - c001) * omy + (c111 - c011) * ty) * tz;
            double dxiDfy = (c10 - c00) * omz + (c11 - c01) * tz;
            double dxiDfz = c1 - c0;

            double gradNormMm = Math.Sqrt(dxiDfx * dxiDfx + dxiDfy * dxiDfy + dxiDfz * dxiDfz) / VoxelSizeMm;
            double denom = Math.Max(gradNormMm, gMin);
            return (float)((IsoLevel - xi) / denom);
        }

        /// <summary>
        /// Computes the world-space axis-aligned bounding box enclosing the voxel grid (or the non-empty support of
        /// <see cref="PrintedDensity"/> when <paramref name="tightToNonZero"/> is true), padded by
        /// <paramref name="paddingMm"/> on all sides.
        /// </summary>
        public (double[] Min, double[] Max) ComputeWorldBoundingBox(double paddingMm = 0.0, bool tightToNonZero = true)
        {
            int iMin = 0, jMin = 0, kMin = 0;
            int iMax = Nx, jMax = Ny, kMax = Nz;

            if (tightToNonZero)
            {
                int ti0 = Nx, tj0 = Ny, tk0 = Nz;
                int ti1 = -1, tj1 = -1, tk1 = -1;
                for (int k = 0; k < Nz; k++)
                {
                    int kOff = k * Nx * Ny;
                    for (int j = 0; j < Ny; j++)
                    {
                        int jkOff = kOff + j * Nx;
                        for (int i = 0; i < Nx; i++)
                        {
                            if (PrintedDensity[jkOff + i] > 1e-6f)
                            {
                                if (i < ti0) ti0 = i;
                                if (j < tj0) tj0 = j;
                                if (k < tk0) tk0 = k;
                                if (i > ti1) ti1 = i;
                                if (j > tj1) tj1 = j;
                                if (k > tk1) tk1 = k;
                            }
                        }
                    }
                }
                if (ti1 >= ti0)
                {
                    iMin = Math.Max(0, ti0 - 1);
                    jMin = Math.Max(0, tj0 - 1);
                    kMin = Math.Max(0, tk0 - 1);
                    iMax = Math.Min(Nx, ti1 + 2);
                    jMax = Math.Min(Ny, tj1 + 2);
                    kMax = Math.Min(Nz, tk1 + 2);
                }
            }

            double[] bx = { OriginMm[0] + iMin * VoxelSizeMm, OriginMm[0] + iMax * VoxelSizeMm };
            double[] by = { OriginMm[1] + jMin * VoxelSizeMm, OriginMm[1] + jMax * VoxelSizeMm };
            double[] bz = { OriginMm[2] + kMin * VoxelSizeMm, OriginMm[2] + kMax * VoxelSizeMm };

            var wMin = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var wMax = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
            double[] r = BuildRotation;

            // p_world = R^T * p_build
            for (int a = 0; a < 2; a++)
            for (int b = 0; b < 2; b++)
            for (int c = 0; c < 2; c++)
            {
                double x = bx[a], y = by[b], z = bz[c];
                double wx = r[0] * x + r[3] * y + r[6] * z;
                double wy = r[1] * x + r[4] * y + r[7] * z;
                double wz = r[2] * x + r[5] * y + r[8] * z;
                if (wx < wMin[0]) wMin[0] = wx;
                if (wy < wMin[1]) wMin[1] = wy;
                if (wz < wMin[2]) wMin[2] = wz;
                if (wx > wMax[0]) wMax[0] = wx;
                if (wy > wMax[1]) wMax[1] = wy;
                if (wz > wMax[2]) wMax[2] = wz;
            }

            double pad = Math.Max(0.0, paddingMm);
            for (int d = 0; d < 3; d++)
            {
                wMin[d] -= pad;
                wMax[d] += pad;
            }
            return (wMin, wMax);
        }

        /// <summary>
        /// Serializes this density field to a compact ZLib-compressed binary file (<c>FFDF</c> v1).
        /// </summary>
        public void Write(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            uint flags = 0u;
            if (DesignVariableX != null) flags |= FlagHasDesignVariableX;
            if (Beta.HasValue) flags |= FlagHasBeta;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var bw = new BinaryWriter(fs);

            bw.Write(MagicBytes);
            bw.Write(CurrentFormatVersion);
            bw.Write(flags);
            bw.Write(Nx);
            bw.Write(Ny);
            bw.Write(Nz);
            bw.Write(VoxelSizeMm);
            for (int i = 0; i < 3; i++) bw.Write(OriginMm[i]);
            for (int i = 0; i < 9; i++) bw.Write(BuildRotation[i]);
            bw.Write(IsoLevel);
            if (Beta.HasValue) bw.Write(Beta.Value);
            bw.Flush();

            using var zlib = new ZLibStream(fs, CompressionLevel.SmallestSize, leaveOpen: true);
            WriteFloatArray(zlib, PrintedDensity);
            if (DesignVariableX != null)
                WriteFloatArray(zlib, DesignVariableX);
        }

        /// <summary>
        /// Reads a <see cref="VoxelDensityField"/> from a compact ZLib-compressed binary file (<c>FFDF</c> v1).
        /// </summary>
        public static VoxelDensityField Read(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Density field file not found: '{path}'.", path);

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);

            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4
                || magic[0] != MagicBytes[0]
                || magic[1] != MagicBytes[1]
                || magic[2] != MagicBytes[2]
                || magic[3] != MagicBytes[3])
            {
                throw new InvalidDataException($"Invalid VoxelDensityField header magic in '{path}'.");
            }

            int version = br.ReadInt32();
            if (version != CurrentFormatVersion)
                throw new InvalidDataException($"Unsupported VoxelDensityField format version {version} in '{path}' (expected {CurrentFormatVersion}).");

            uint flags = br.ReadUInt32();
            int nx = br.ReadInt32();
            int ny = br.ReadInt32();
            int nz = br.ReadInt32();
            double voxelSizeMm = br.ReadDouble();

            var origin = new double[3];
            for (int i = 0; i < 3; i++) origin[i] = br.ReadDouble();

            var rot = new double[9];
            for (int i = 0; i < 9; i++) rot[i] = br.ReadDouble();

            float isoLevel = br.ReadSingle();
            double? beta = (flags & FlagHasBeta) != 0 ? br.ReadDouble() : null;

            int count = checked(nx * ny * nz);
            using var zlib = new ZLibStream(fs, CompressionMode.Decompress, leaveOpen: true);
            float[] printed = ReadFloatArray(zlib, count);
            float[]? designX = (flags & FlagHasDesignVariableX) != 0 ? ReadFloatArray(zlib, count) : null;

            return new VoxelDensityField(nx, ny, nz, voxelSizeMm, origin, rot, printed, designX, beta, isoLevel);
        }

        private float GetDensityZeroPadded(int i, int j, int k)
        {
            if ((uint)i >= (uint)Nx || (uint)j >= (uint)Ny || (uint)k >= (uint)Nz)
                return 0f;
            return PrintedDensity[i + Nx * (j + Ny * k)];
        }

        private static void WriteFloatArray(Stream stream, float[] data)
        {
            const int chunkFloats = 8192;
            var buffer = new byte[chunkFloats * 4];
            int offset = 0;
            while (offset < data.Length)
            {
                int n = Math.Min(chunkFloats, data.Length - offset);
                Span<byte> span = buffer.AsSpan(0, n * 4);
                for (int i = 0; i < n; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(span[(i * 4)..], data[offset + i]);
                stream.Write(buffer, 0, n * 4);
                offset += n;
            }
        }

        private static float[] ReadFloatArray(Stream stream, int count)
        {
            var result = new float[count];
            const int chunkFloats = 8192;
            var buffer = new byte[chunkFloats * 4];
            int offset = 0;
            while (offset < count)
            {
                int n = Math.Min(chunkFloats, count - offset);
                int bytesNeeded = n * 4;
                int bytesRead = 0;
                while (bytesRead < bytesNeeded)
                {
                    int r = stream.Read(buffer, bytesRead, bytesNeeded - bytesRead);
                    if (r == 0)
                        throw new EndOfStreamException("Unexpected end of compressed VoxelDensityField payload.");
                    bytesRead += r;
                }
                ReadOnlySpan<byte> span = buffer.AsSpan(0, bytesNeeded);
                for (int i = 0; i < n; i++)
                    result[offset + i] = BinaryPrimitives.ReadSingleLittleEndian(span[(i * 4)..]);
                offset += n;
            }
            return result;
        }
    }
}
