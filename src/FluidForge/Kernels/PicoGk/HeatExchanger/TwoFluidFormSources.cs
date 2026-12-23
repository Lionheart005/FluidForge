using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    // O4: form sources as independent starting points behind ITwoFluidField. No source is a default or a recommendation.
    // All randomness flows exclusively through an explicit `int seed`; identical input yields a bit-identical field.
    // Every source is immutable after construction and therefore thread-safe.

    /// <summary>Self-described parameter of a form source with sensible bounds (<c>Min ≤ Default ≤ Max</c>).</summary>
    public sealed record TwoFluidParameterSpec(string Name, double Default, double Min, double Max, string Description);

    /// <summary>A two-fluid field that reports its own parameters so projects can bind it without special knowledge.</summary>
    public interface ITwoFluidFormSource : ITwoFluidField
    {
        string SourceName { get; }
        IReadOnlyList<TwoFluidParameterSpec> DescribeParameters();
    }

    /// <summary>Resolves named parameter values against a source's parameter specs.</summary>
    public static class TwoFluidParameters
    {
        /// <summary>
        /// Returns one value per spec: the supplied value clamped to [Min, Max], or Default when missing / non-finite.
        /// Unknown names throw (typo protection).
        /// </summary>
        public static Dictionary<string, double> Resolve(IReadOnlyList<TwoFluidParameterSpec> specs, IReadOnlyDictionary<string, double>? values)
        {
            ArgumentNullException.ThrowIfNull(specs);
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            if (values != null)
            {
                foreach (string key in values.Keys)
                    if (!specs.Any(s => string.Equals(s.Name, key, StringComparison.Ordinal)))
                        throw new ArgumentException($"Unknown parameter '{key}'. Known: {string.Join(", ", specs.Select(s => s.Name))}.");
            }
            foreach (TwoFluidParameterSpec s in specs)
            {
                double v = s.Default;
                if (values != null && values.TryGetValue(s.Name, out double given) && double.IsFinite(given)) v = given;
                result[s.Name] = Math.Clamp(v, s.Min, s.Max);
            }
            return result;
        }

        /// <summary>Default value of every spec.</summary>
        public static Dictionary<string, double> Defaults(IReadOnlyList<TwoFluidParameterSpec> specs)
            => specs.ToDictionary(s => s.Name, s => s.Default, StringComparer.Ordinal);
    }

    /// <summary>
    /// Optional factory directory. Projects register their own sources here without touching the kernel.
    /// The built-in sources are pre-registered under their <see cref="ITwoFluidFormSource.SourceName"/>.
    /// </summary>
    public static class TwoFluidFormSourceRegistry
    {
        private sealed record Entry(Func<IReadOnlyList<TwoFluidParameterSpec>> Describe, Func<IReadOnlyDictionary<string, double>?, int, ITwoFluidFormSource> Create);

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);

        static TwoFluidFormSourceRegistry()
        {
            Register(TpmsField.Name, TpmsField.Describe, (p, s) => TpmsField.FromParameters(p, s));
            Register(ControlLatticeField.Name, ControlLatticeField.Describe, (p, s) => ControlLatticeField.FromParameters(p, s));
            Register(NetworkPatternField.Name, NetworkPatternField.Describe, (p, s) => NetworkPatternField.FromParameters(p, s));
            Register(PatternFormationField.Name, PatternFormationField.Describe, (p, s) => PatternFormationField.FromParameters(p, s));
            Register(FoldedWallField.Name, FoldedWallField.Describe, (p, s) => FoldedWallField.FromParameters(p, s));
        }

        /// <summary>Registers a source factory. An existing name throws unless <paramref name="replace"/> is set.</summary>
        public static void Register(
            string name,
            Func<IReadOnlyList<TwoFluidParameterSpec>> describe,
            Func<IReadOnlyDictionary<string, double>?, int, ITwoFluidFormSource> create,
            bool replace = false)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name must not be empty.", nameof(name));
            ArgumentNullException.ThrowIfNull(describe);
            ArgumentNullException.ThrowIfNull(create);
            lock (Gate)
            {
                if (!replace && Entries.ContainsKey(name)) throw new ArgumentException($"Form source '{name}' is already registered.", nameof(name));
                Entries[name] = new Entry(describe, create);
            }
        }

        public static ITwoFluidFormSource Create(string name, IReadOnlyDictionary<string, double>? parameters, int seed)
            => Get(name).Create(parameters, seed);

        public static IReadOnlyList<TwoFluidParameterSpec> Describe(string name) => Get(name).Describe();

        public static IReadOnlyList<string> Names
        {
            get { lock (Gate) return Entries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(); }
        }

        private static Entry Get(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            lock (Gate)
            {
                if (Entries.TryGetValue(name, out Entry? e)) return e;
            }
            throw new KeyNotFoundException($"Form source '{name}' is not registered.");
        }
    }

    /// <summary>Deterministic seeded helpers (SplitMix64 + hashed value noise). No global state.</summary>
    internal struct TwoFluidRng
    {
        private ulong _s;
        public TwoFluidRng(int seed, ulong stream = 0) { _s = unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL ^ (stream + 0xD1B54A32D192ED03UL)); }

        public ulong NextULong()
        {
            unchecked
            {
                ulong z = _s += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>Uniform in [0, 1).</summary>
        public float NextFloat() => (NextULong() >> 40) * (1f / (1 << 24));
        /// <summary>Uniform in [-1, 1).</summary>
        public float NextSigned() => 2f * NextFloat() - 1f;
        public int NextInt(int maxExclusive) => (int)(NextULong() % (ulong)maxExclusive);

        public static uint Hash(int x, int y, int z, uint seed)
        {
            unchecked
            {
                uint h = seed ^ 0x27D4EB2Du;
                h ^= (uint)x * 0x8DA6B343u; h = (h << 13) | (h >> 19);
                h ^= (uint)y * 0xD8163841u; h = (h << 13) | (h >> 19);
                h ^= (uint)z * 0xCB1AB31Fu;
                h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
                return h;
            }
        }

        private static float Lattice(int x, int y, int z, uint seed) => (Hash(x, y, z, seed) & 0xFFFFFF) / (float)0x7FFFFF - 1f;

        public static float Smooth(float t) => t * t * (3f - 2f * t);

        /// <summary>Smoothstep-trilinear value noise in [-1, 1].</summary>
        public static float ValueNoise(Vector3 q, uint seed)
        {
            float fx = MathF.Floor(q.X), fy = MathF.Floor(q.Y), fz = MathF.Floor(q.Z);
            int x = (int)fx, y = (int)fy, z = (int)fz;
            float tx = Smooth(q.X - fx), ty = Smooth(q.Y - fy), tz = Smooth(q.Z - fz);
            float c000 = Lattice(x, y, z, seed), c100 = Lattice(x + 1, y, z, seed);
            float c010 = Lattice(x, y + 1, z, seed), c110 = Lattice(x + 1, y + 1, z, seed);
            float c001 = Lattice(x, y, z + 1, seed), c101 = Lattice(x + 1, y, z + 1, seed);
            float c011 = Lattice(x, y + 1, z + 1, seed), c111 = Lattice(x + 1, y + 1, z + 1, seed);
            float x00 = c000 + tx * (c100 - c000), x10 = c010 + tx * (c110 - c010);
            float x01 = c001 + tx * (c101 - c001), x11 = c011 + tx * (c111 - c011);
            float y0 = x00 + ty * (x10 - x00), y1 = x01 + ty * (x11 - x01);
            return y0 + tz * (y1 - y0);
        }

        public static void Basis(Vector3 axis, out Vector3 a, out Vector3 e1, out Vector3 e2)
        {
            a = axis.LengthSquared() > 1e-12f && float.IsFinite(axis.LengthSquared()) ? Vector3.Normalize(axis) : Vector3.UnitZ;
            Vector3 helper = MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            e1 = Vector3.Normalize(helper - Vector3.Dot(helper, a) * a);
            e2 = Vector3.Cross(a, e1);
        }
    }

    // =====================================================================================================================
    /// <summary>
    /// Freely mixable TPMS (Gyroid, Schwarz-D, Split-P; same formulas as the organic fin builder):
    /// <c>φ = (wG·G + wD·D + wP·P) / (|wG| + |wD| + |wP|)</c> at <c>x = k·p.x + phaseX</c>, <c>y = k·p.y + phaseY</c>,
    /// <c>z = k·p.z / StretchZ + phaseZ</c>, <c>k = 2π / CellSizeMm</c>. Seed-independent.
    /// </summary>
    public sealed class TpmsField : ITwoFluidFormSource
    {
        public const string Name = "Tpms";

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("KindWeightGyroid", 1, 0, 1, "Weight of the Gyroid term."),
            new("KindWeightSchwarzD", 0, 0, 1, "Weight of the Schwarz-D term."),
            new("KindWeightSplitP", 0, 0, 1, "Weight of the Split-P term."),
            new("CellSizeMm", 8, 1, 100, "Unit cell edge length [mm]."),
            new("StretchZ", 1, 0.25, 4, "Cell stretch along z (> 1 = longer cells)."),
            new("PhaseX", 0, -Math.PI, Math.PI, "Phase shift along x [rad]."),
            new("PhaseY", 0, -Math.PI, Math.PI, "Phase shift along y [rad]."),
            new("PhaseZ", 0, -Math.PI, Math.PI, "Phase shift along z [rad].")
        };

        private readonly float _wG, _wD, _wP, _invSum, _k, _invStretch;
        private readonly Vector3 _phase;

        public TpmsField(float weightGyroid, float weightSchwarzD, float weightSplitP, float cellSizeMm, float stretchZ = 1f, Vector3 phase = default)
        {
            float sum = MathF.Abs(weightGyroid) + MathF.Abs(weightSchwarzD) + MathF.Abs(weightSplitP);
            if (!(sum > 0f) || !float.IsFinite(sum)) throw new ArgumentException("At least one TPMS weight must be non-zero and all must be finite.");
            if (!(cellSizeMm > 0f) || !float.IsFinite(cellSizeMm)) throw new ArgumentOutOfRangeException(nameof(cellSizeMm), "must be finite and > 0");
            if (!(stretchZ > 0f) || !float.IsFinite(stretchZ)) throw new ArgumentOutOfRangeException(nameof(stretchZ), "must be finite and > 0");
            TwoFluidOperators.RequireFinite(phase, nameof(phase));
            _wG = weightGyroid; _wD = weightSchwarzD; _wP = weightSplitP;
            _invSum = 1f / sum;
            _k = 2f * MathF.PI / cellSizeMm;
            _invStretch = 1f / stretchZ;
            _phase = phase;
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static TpmsField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed = 0)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new TpmsField((float)v["KindWeightGyroid"], (float)v["KindWeightSchwarzD"], (float)v["KindWeightSplitP"],
                (float)v["CellSizeMm"], (float)v["StretchZ"], new Vector3((float)v["PhaseX"], (float)v["PhaseY"], (float)v["PhaseZ"]));
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            float x = _k * p.X + _phase.X, y = _k * p.Y + _phase.Y, z = _k * p.Z * _invStretch + _phase.Z;
            float sx = MathF.Sin(x), cx = MathF.Cos(x), sy = MathF.Sin(y), cy = MathF.Cos(y), sz = MathF.Sin(z), cz = MathF.Cos(z);
            float acc = 0f;
            if (_wG != 0f) acc += _wG * (sx * cy + sy * cz + sz * cx);
            if (_wD != 0f) acc += _wD * (sx * sy * sz + sx * cy * cz + cx * sy * cz + cx * cy * sz);
            if (_wP != 0f)
            {
                float s2x = MathF.Sin(2f * x), s2y = MathF.Sin(2f * y), s2z = MathF.Sin(2f * z);
                float c2x = MathF.Cos(2f * x), c2y = MathF.Cos(2f * y), c2z = MathF.Cos(2f * z);
                acc += _wP * (1.1f * (s2x * cy * sz + s2y * cz * sx + s2z * cx * sy)
                            - 0.2f * (c2x * c2y + c2y * c2z + c2z * c2x)
                            - 0.4f * (c2x + c2y + c2z));
            }
            return acc * _invSum;
        }
    }

    // =====================================================================================================================
    /// <summary>
    /// Freely movable control values on an <c>nx × ny × nz</c> lattice spanning [boundsMin, boundsMax], blended by a
    /// uniform cubic B-spline (4×4×4 support, indices clamped at the borders): C²-continuous with a non-vanishing gradient
    /// through the nodes. The values are B-spline control points (the field approximates, not interpolates them; linear
    /// ramps are reproduced exactly away from the border). Outside the bounds the coordinate is clamped. An optimiser can
    /// shape the field directly without any template.
    /// </summary>
    public sealed class ControlLatticeField : ITwoFluidFormSource
    {
        public const string Name = "ControlLattice";

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("NX", 6, 2, 24, "Control points along x."),
            new("NY", 6, 2, 24, "Control points along y."),
            new("NZ", 6, 2, 24, "Control points along z."),
            new("SpacingMm", 4, 0.5, 50, "Distance between neighbouring control points [mm]."),
            new("OriginX", 0, -1000, 1000, "Lattice minimum corner x [mm]."),
            new("OriginY", 0, -1000, 1000, "Lattice minimum corner y [mm]."),
            new("OriginZ", 0, -1000, 1000, "Lattice minimum corner z [mm]."),
            new("Amplitude", 1, 0.01, 10, "Amplitude of the seeded start values."),
            new("Frequency", 0.35, 0.05, 1, "Noise frequency in control-point units (higher = busier)."),
            new("Roughness", 0.5, 0, 1, "Octave persistence of the seeded start values (0 = smooth).")
        };

        private readonly float[] _v;
        private readonly int _nx, _ny, _nz;
        private readonly Vector3 _min, _scale;

        public ControlLatticeField(float[] values, int nx, int ny, int nz, Vector3 boundsMin, Vector3 boundsMax)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (nx < 2 || ny < 2 || nz < 2) throw new ArgumentOutOfRangeException(nameof(nx), "nx, ny, nz must be >= 2");
            if (values.Length != nx * ny * nz) throw new ArgumentException("values.Length must equal nx*ny*nz.", nameof(values));
            foreach (float f in values) if (!float.IsFinite(f)) throw new ArgumentException("values must be finite.", nameof(values));
            TwoFluidOperators.RequireFinite(boundsMin, nameof(boundsMin));
            TwoFluidOperators.RequireFinite(boundsMax, nameof(boundsMax));
            Vector3 size = boundsMax - boundsMin;
            if (!(size.X > 0f && size.Y > 0f && size.Z > 0f)) throw new ArgumentException("boundsMax must exceed boundsMin on every axis.");
            _v = (float[])values.Clone();
            _nx = nx; _ny = ny; _nz = nz;
            _min = boundsMin;
            _scale = new Vector3(nx - 1, ny - 1, nz - 1) / size;
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        /// <summary>
        /// Seeded multi-octave start values (mean removed, so both fluids are present); <paramref name="lattice"/> values,
        /// when given (length NX·NY·NZ, x fastest), are added on top.
        /// </summary>
        public static ControlLatticeField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed, float[]? lattice = null)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            int nx = (int)Math.Round(v["NX"]), ny = (int)Math.Round(v["NY"]), nz = (int)Math.Round(v["NZ"]);
            float spacing = (float)v["SpacingMm"], amp = (float)v["Amplitude"], freq = (float)v["Frequency"], rough = (float)v["Roughness"];
            Vector3 origin = new((float)v["OriginX"], (float)v["OriginY"], (float)v["OriginZ"]);
            if (lattice != null && lattice.Length != nx * ny * nz) throw new ArgumentException("lattice length must equal NX*NY*NZ.", nameof(lattice));

            const int octaves = 3;
            var rng = new TwoFluidRng(seed, 0x4C41545449434531UL);
            var seeds = new uint[octaves];
            var offsets = new Vector3[octaves];
            for (int o = 0; o < octaves; o++)
            {
                seeds[o] = (uint)rng.NextULong();
                offsets[o] = 64f * new Vector3(rng.NextFloat(), rng.NextFloat(), rng.NextFloat());
            }
            float norm = 0f, w = 1f;
            for (int o = 0; o < octaves; o++) { norm += w; w *= rough; }

            var values = new float[nx * ny * nz];
            double mean = 0;
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                float acc = 0f, weight = 1f, f = freq;
                for (int o = 0; o < octaves; o++)
                {
                    acc += weight * TwoFluidRng.ValueNoise(new Vector3(i, j, k) * f + offsets[o], seeds[o]);
                    weight *= rough; f *= 2f;
                }
                float val = amp * acc / norm;
                values[i + nx * (j + ny * k)] = val;
                mean += val;
            }
            mean /= values.Length;
            for (int n = 0; n < values.Length; n++)
                values[n] = values[n] - (float)mean + (lattice != null ? lattice[n] : 0f);

            Vector3 max = origin + spacing * new Vector3(nx - 1, ny - 1, nz - 1);
            return new ControlLatticeField(values, nx, ny, nz, origin, max);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        /// <summary>Copy of the control values (x fastest).</summary>
        public float[] Values => (float[])_v.Clone();

        public float Evaluate(Vector3 p)
        {
            Vector3 u = (p - _min) * _scale;
            Span<int> ix = stackalloc int[4], iy = stackalloc int[4], iz = stackalloc int[4];
            Span<float> wx = stackalloc float[4], wy = stackalloc float[4], wz = stackalloc float[4];
            Axis(u.X, _nx, ix, wx);
            Axis(u.Y, _ny, iy, wy);
            Axis(u.Z, _nz, iz, wz);
            float acc = 0f;
            for (int c = 0; c < 4; c++)
            {
                float accY = 0f;
                for (int b = 0; b < 4; b++)
                {
                    int row = _nx * (iy[b] + _ny * iz[c]);
                    float accX = wx[0] * _v[ix[0] + row] + wx[1] * _v[ix[1] + row] + wx[2] * _v[ix[2] + row] + wx[3] * _v[ix[3] + row];
                    accY += wy[b] * accX;
                }
                acc += wz[c] * accY;
            }
            return acc;
        }

        /// <summary>Uniform cubic B-spline weights for indices i−1 … i+2 (clamped to the lattice).</summary>
        private static void Axis(float u, int n, Span<int> idx, Span<float> w)
        {
            if (!float.IsFinite(u)) u = 0f;
            u = Math.Clamp(u, 0f, n - 1);
            int i = Math.Min((int)MathF.Floor(u), n - 1);
            float t = u - i, t2 = t * t, t3 = t2 * t, s = 1f - t;
            w[0] = s * s * s / 6f;
            w[1] = (3f * t3 - 6f * t2 + 4f) / 6f;
            w[2] = (-3f * t3 + 3f * t2 + 3f * t + 1f) / 6f;
            w[3] = t3 / 6f;
            for (int k = 0; k < 4; k++) idx[k] = Math.Clamp(i - 1 + k, 0, n - 1);
        }
    }

    // =====================================================================================================================
    /// <summary>
    /// Compositional pattern-producing network (CPPN): normalised <c>(x, y, z, r)</c> → 2–3 hidden layers with seeded,
    /// mixed activations (sin / tanh / cos / gaussian) → one scalar. The output is standardised to mean 0 / σ 1 only over
    /// the normalised cube <c>q = (p − Center) / ScaleMm ∈ [−1, 1]³</c> (deterministic 8³ calibration grid), so there
    /// <c>Bias</c> is in standard deviations and both fluids are present. Outside that cube the statistics are not
    /// controlled: the amplitude may grow or saturate as the activations dictate.
    /// </summary>
    public sealed class NetworkPatternField : ITwoFluidFormSource
    {
        public const string Name = "NetworkPattern";
        private const int MaxWidth = 32;
        private const int Inputs = 5; // x, y, z, r, 1

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("Frequency", 2, 0.25, 6, "Input frequency (pattern busyness)."),
            new("HiddenWidth", 8, 2, 24, "Neurons per hidden layer."),
            new("Layers", 3, 2, 3, "Number of hidden layers."),
            new("WeightScale", 1.5, 0.25, 4, "Scale of the seeded weights (higher = more folded)."),
            new("RadialMix", 0.5, 0, 2, "Weight of the radial input r."),
            new("Bias", 0, -1, 1, "Iso-level shift in standard deviations (> 0 favours hot)."),
            new("CenterX", 0, -1000, 1000, "Normalisation centre x [mm]."),
            new("CenterY", 0, -1000, 1000, "Normalisation centre y [mm]."),
            new("CenterZ", 0, -1000, 1000, "Normalisation centre z [mm]."),
            new("ScaleMm", 20, 1, 1000, "Length that maps to 1 in normalised coordinates [mm].")
        };

        private readonly int _width, _layers;
        private readonly float[][] _w;      // per layer: width × (fanIn + 1)
        private readonly int[][] _act;      // per layer: activation index per neuron
        private readonly float[] _out;      // width + 1
        private readonly float _freq, _radialMix, _bias, _invScale, _mean, _invStd;
        private readonly Vector3 _center;

        public NetworkPatternField(int seed, float frequency, int hiddenWidth, int layers, float weightScale, float radialMix, float bias, Vector3 center, float scaleMm)
        {
            if (hiddenWidth < 1 || hiddenWidth > MaxWidth) throw new ArgumentOutOfRangeException(nameof(hiddenWidth), $"must be in 1..{MaxWidth}");
            if (layers < 1 || layers > 4) throw new ArgumentOutOfRangeException(nameof(layers), "must be in 1..4");
            foreach (float f in new[] { frequency, weightScale, radialMix, bias, scaleMm })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            if (!(scaleMm > 0f)) throw new ArgumentOutOfRangeException(nameof(scaleMm), "must be > 0");
            TwoFluidOperators.RequireFinite(center, nameof(center));

            _width = hiddenWidth; _layers = layers;
            _freq = frequency; _radialMix = radialMix; _bias = bias;
            _center = center; _invScale = 1f / scaleMm;

            var rng = new TwoFluidRng(seed, 0x4350504E00000001UL);
            _w = new float[layers][];
            _act = new int[layers][];
            for (int l = 0; l < layers; l++)
            {
                int fanIn = l == 0 ? Inputs : hiddenWidth;
                float s = weightScale * MathF.Sqrt(3f / fanIn);
                _w[l] = new float[hiddenWidth * fanIn];
                for (int n = 0; n < _w[l].Length; n++) _w[l][n] = s * rng.NextSigned();
                _act[l] = new int[hiddenWidth];
                for (int n = 0; n < hiddenWidth; n++) _act[l][n] = rng.NextInt(4);
            }
            _out = new float[hiddenWidth + 1];
            float so = MathF.Sqrt(3f / (hiddenWidth + 1));
            for (int n = 0; n < _out.Length; n++) _out[n] = so * rng.NextSigned();

            // deterministic standardisation over the normalised unit cube
            const int g = 8;
            double sum = 0, sum2 = 0;
            _mean = 0f; _invStd = 1f;
            for (int k = 0; k < g; k++)
            for (int j = 0; j < g; j++)
            for (int i = 0; i < g; i++)
            {
                Vector3 q = new(-1f + 2f * (i + 0.5f) / g, -1f + 2f * (j + 0.5f) / g, -1f + 2f * (k + 0.5f) / g);
                double r = Raw(q);
                sum += r; sum2 += r * r;
            }
            int cnt = g * g * g;
            double mean = sum / cnt, var = Math.Max(0, sum2 / cnt - mean * mean);
            _mean = (float)mean;
            _invStd = (float)(1.0 / Math.Max(Math.Sqrt(var), 1e-6));
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static NetworkPatternField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new NetworkPatternField(seed, (float)v["Frequency"], (int)Math.Round(v["HiddenWidth"]), (int)Math.Round(v["Layers"]),
                (float)v["WeightScale"], (float)v["RadialMix"], (float)v["Bias"],
                new Vector3((float)v["CenterX"], (float)v["CenterY"], (float)v["CenterZ"]), (float)v["ScaleMm"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p) => (Raw((p - _center) * _invScale) - _mean) * _invStd + _bias;

        private float Raw(Vector3 q)
        {
            Span<float> a = stackalloc float[MaxWidth];
            Span<float> b = stackalloc float[MaxWidth];
            Span<float> input = stackalloc float[Inputs];
            input[0] = _freq * q.X; input[1] = _freq * q.Y; input[2] = _freq * q.Z;
            input[3] = _freq * _radialMix * q.Length(); input[4] = 1f;

            for (int n = 0; n < _width; n++) a[n] = Activate(_act[0][n], Dot(_w[0], n * Inputs, input));
            for (int l = 1; l < _layers; l++)
            {
                ReadOnlySpan<float> prev = a[.._width];
                for (int n = 0; n < _width; n++) b[n] = Activate(_act[l][n], Dot(_w[l], n * _width, prev));
                b[.._width].CopyTo(a);
            }
            float o = _out[_width];
            for (int n = 0; n < _width; n++) o += _out[n] * a[n];
            return o;
        }

        private static float Dot(float[] w, int offset, ReadOnlySpan<float> x)
        {
            float s = 0f;
            for (int i = 0; i < x.Length; i++) s += w[offset + i] * x[i];
            return s;
        }

        private static float Activate(int kind, float x) => kind switch
        {
            0 => MathF.Sin(x),
            1 => MathF.Tanh(x),
            2 => MathF.Cos(x),
            _ => 2f * MathF.Exp(-x * x) - 1f
        };
    }

    // =====================================================================================================================
    /// <summary>
    /// Growing source: deterministic 3D spinodal phase separation (mass-conserving Allen–Cahn) on a small periodic grid,
    /// sampled trilinearly: <c>u_t = DiffA·Δu + Feed·u − Kill·u³ − DiffB·u</c>, mean(u) projected to 0 after each step,
    /// explicit Euler (dt = 0.2, stable for all bounded parameters). Seeded smoothed noise start. The result is divided by
    /// one common <c>max|u|</c> (no slope change at u = 0). The equation is symmetric under u → −u and conserves mean 0,
    /// so both phases saturate at similar magnitude and a two-phase labyrinth exists for every <c>|IsoLevel| ≤ 0.5</c>.
    /// Parameter mapping: Feed = linear growth, Kill = cubic saturation, DiffA = interface diffusion,
    /// DiffB = plain linear damping (reduces the effective growth rate to Feed − DiffB; it is <b>not</b> a long-range
    /// Ohta–Kawasaki inhibition), Seed = additional seed offset combined with the explicit seed.
    /// The field tiles periodically with period <c>DomainSizeMm</c>.
    /// </summary>
    public sealed class PatternFormationField : ITwoFluidFormSource
    {
        public const string Name = "PatternFormation";
        private const float Dt = 0.2f;

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("DomainSizeMm", 32, 4, 400, "Edge length of the periodic simulation tile [mm]."),
            new("GridSize", 28, 16, 40, "Grid cells per tile edge."),
            new("Steps", 80, 10, 200, "Number of explicit time steps."),
            new("Feed", 1, 0.5, 2, "Linear growth rate of the phase separation."),
            new("Kill", 1, 0.5, 2, "Cubic saturation coefficient."),
            new("DiffA", 0.12, 0.05, 0.25, "Interface diffusion (grid units²)."),
            new("DiffB", 0.1, 0, 0.3, "Linear damping (effective growth rate = Feed - DiffB)."),
            new("IsoLevel", 0, -0.5, 0.5, "Iso-level shift (> 0 favours cold, < 0 favours hot)."),
            new("Seed", 0, 0, 1000000, "Additional seed offset (combined with the explicit seed).")
        };

        private readonly float[] _u;
        private readonly int _n;
        private readonly float _invCell, _iso;
        private readonly Vector3 _origin;

        public PatternFormationField(int seed, float domainSizeMm, int gridSize, int steps, float feed, float kill, float diffA, float diffB, float isoLevel, Vector3 origin = default)
        {
            foreach (float f in new[] { domainSizeMm, feed, kill, diffA, diffB, isoLevel })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            if (!(domainSizeMm > 0f)) throw new ArgumentOutOfRangeException(nameof(domainSizeMm), "must be > 0");
            TwoFluidOperators.RequireFinite(origin, nameof(origin));
            int n = Math.Clamp(gridSize, 16, 40);
            steps = Math.Clamp(steps, 10, 200);
            feed = Math.Clamp(feed, 0.5f, 2f);
            kill = Math.Clamp(kill, 0.5f, 2f);
            diffA = Math.Clamp(diffA, 0.05f, 0.25f);
            diffB = Math.Clamp(diffB, 0f, 0.3f);
            _iso = Math.Clamp(isoLevel, -0.5f, 0.5f);
            _n = n;
            _invCell = n / domainSizeMm;
            _origin = origin;
            _u = Simulate(seed, n, steps, feed, kill, diffA, diffB);
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static PatternFormationField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            int combined = unchecked(seed + (int)Math.Round(v["Seed"]) * 1000003);
            return new PatternFormationField(combined, (float)v["DomainSizeMm"], (int)Math.Round(v["GridSize"]), (int)Math.Round(v["Steps"]),
                (float)v["Feed"], (float)v["Kill"], (float)v["DiffA"], (float)v["DiffB"], (float)v["IsoLevel"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            Vector3 g = (p - _origin) * _invCell;
            if (!float.IsFinite(g.X) || !float.IsFinite(g.Y) || !float.IsFinite(g.Z)) return float.NaN;
            float fx = MathF.Floor(g.X), fy = MathF.Floor(g.Y), fz = MathF.Floor(g.Z);
            float tx = g.X - fx, ty = g.Y - fy, tz = g.Z - fz;
            int i0 = Wrap((long)fx), j0 = Wrap((long)fy), k0 = Wrap((long)fz);
            int i1 = i0 + 1 == _n ? 0 : i0 + 1, j1 = j0 + 1 == _n ? 0 : j0 + 1, k1 = k0 + 1 == _n ? 0 : k0 + 1;
            float V(int i, int j, int k) => _u[i + _n * (j + _n * k)];
            float x00 = V(i0, j0, k0) + tx * (V(i1, j0, k0) - V(i0, j0, k0));
            float x10 = V(i0, j1, k0) + tx * (V(i1, j1, k0) - V(i0, j1, k0));
            float x01 = V(i0, j0, k1) + tx * (V(i1, j0, k1) - V(i0, j0, k1));
            float x11 = V(i0, j1, k1) + tx * (V(i1, j1, k1) - V(i0, j1, k1));
            float y0 = x00 + ty * (x10 - x00), y1 = x01 + ty * (x11 - x01);
            return y0 + tz * (y1 - y0) - _iso;
        }

        private int Wrap(long i)
        {
            long m = i % _n;
            return (int)(m < 0 ? m + _n : m);
        }

        private static float[] Simulate(int seed, int n, int steps, float feed, float kill, float diffA, float diffB)
        {
            int count = n * n * n;
            var u = new float[count];
            var tmp = new float[count];
            var rng = new TwoFluidRng(seed, 0x5350494E4F44414CUL);
            for (int c = 0; c < count; c++) u[c] = rng.NextSigned();

            // two smoothing passes give spatially correlated start noise
            for (int pass = 0; pass < 2; pass++)
            {
                for (int k = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                    tmp[Idx(i, j, k, n)] = (u[Idx(i, j, k, n)] + NeighbourSum(u, i, j, k, n)) / 7f;
                (u, tmp) = (tmp, u);
            }
            RemoveMean(u);
            ScaleTo(u, 0.1f);

            for (int s = 0; s < steps; s++)
            {
                for (int k = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int c = Idx(i, j, k, n);
                    float x = u[c];
                    float lap = NeighbourSum(u, i, j, k, n) - 6f * x;
                    tmp[c] = x + Dt * (diffA * lap + (feed - diffB) * x - kill * x * x * x);
                }
                RemoveMean(tmp);
                (u, tmp) = (tmp, u);
            }

            // one common scale: max|u| = 1, slope continuous through u = 0
            bool pos = false, neg = false;
            foreach (float x in u) { pos |= x > 0f; neg |= x < 0f; }
            if (!pos || !neg) throw new InvalidOperationException("Pattern formation degenerated to a single phase.");
            ScaleTo(u, 1f);
            return u;
        }

        private static int Idx(int i, int j, int k, int n) => i + n * (j + n * k);

        private static float NeighbourSum(float[] u, int i, int j, int k, int n)
        {
            int ip = i + 1 == n ? 0 : i + 1, im = i == 0 ? n - 1 : i - 1;
            int jp = j + 1 == n ? 0 : j + 1, jm = j == 0 ? n - 1 : j - 1;
            int kp = k + 1 == n ? 0 : k + 1, km = k == 0 ? n - 1 : k - 1;
            return u[Idx(ip, j, k, n)] + u[Idx(im, j, k, n)] + u[Idx(i, jp, k, n)] + u[Idx(i, jm, k, n)] + u[Idx(i, j, kp, n)] + u[Idx(i, j, km, n)];
        }

        private static void RemoveMean(float[] u)
        {
            double sum = 0;
            foreach (float x in u) sum += x;
            float mean = (float)(sum / u.Length);
            for (int c = 0; c < u.Length; c++) u[c] -= mean;
        }

        private static void ScaleTo(float[] u, float target)
        {
            float max = 0f;
            foreach (float x in u) max = MathF.Max(max, MathF.Abs(x));
            if (!(max > 0f)) return;
            float s = target / max;
            for (int c = 0; c < u.Length; c++) u[c] *= s;
        }
    }

    // =====================================================================================================================
    /// <summary>
    /// Closed radially folded separator wall around an axis (one source among many, without precedence):
    /// <c>φ = R(θ', h) − r</c> with <c>R = max(RadiusMm + RadialBias + FoldDepth·(sin(nθ') + H2·sin(2nθ') + H3·sin(3nθ')), 0.05·RadiusMm)</c>,
    /// <c>θ' = θ + TwistRadPerMm·h</c>, <c>n = LobeCount</c>. Inside (r &lt; R) is hot. Seed-independent.
    /// </summary>
    public sealed class FoldedWallField : ITwoFluidFormSource
    {
        public const string Name = "FoldedWall";

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("RadiusMm", 10, 0.5, 500, "Mean wall radius [mm]."),
            new("LobeCount", 6, 1, 64, "Number of folds around the axis (rounded)."),
            new("FoldDepth", 2, 0, 100, "Fold amplitude [mm]."),
            new("Harmonic2", 0, -1, 1, "Relative amplitude of the 2nd harmonic."),
            new("Harmonic3", 0, -1, 1, "Relative amplitude of the 3rd harmonic."),
            new("TwistRadPerMm", 0, -1, 1, "Helical twist of the folds along the axis [rad/mm]."),
            new("RadialBias", 0, -100, 100, "Additional radial offset of the wall [mm]."),
            new("CenterX", 0, -1000, 1000, "Axis point x [mm]."),
            new("CenterY", 0, -1000, 1000, "Axis point y [mm]."),
            new("CenterZ", 0, -1000, 1000, "Axis point z [mm]."),
            new("AxisX", 0, -1, 1, "Axis direction x (zero axis falls back to +z)."),
            new("AxisY", 0, -1, 1, "Axis direction y."),
            new("AxisZ", 1, -1, 1, "Axis direction z.")
        };

        private readonly float _radius, _depth, _h2, _h3, _twist, _bias, _minR;
        private readonly int _lobes;
        private readonly Vector3 _center, _axis, _e1, _e2;

        public FoldedWallField(float radiusMm, int lobeCount, float foldDepth, float harmonic2 = 0f, float harmonic3 = 0f,
            float twistRadPerMm = 0f, float radialBias = 0f, Vector3 center = default, Vector3 axis = default)
        {
            foreach (float f in new[] { radiusMm, foldDepth, harmonic2, harmonic3, twistRadPerMm, radialBias })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            if (!(radiusMm > 0f)) throw new ArgumentOutOfRangeException(nameof(radiusMm), "must be > 0");
            if (lobeCount < 1) throw new ArgumentOutOfRangeException(nameof(lobeCount), "must be >= 1");
            TwoFluidOperators.RequireFinite(center, nameof(center));
            TwoFluidOperators.RequireFinite(axis, nameof(axis));
            _radius = radiusMm; _lobes = lobeCount; _depth = foldDepth; _h2 = harmonic2; _h3 = harmonic3;
            _twist = twistRadPerMm; _bias = radialBias; _minR = 0.05f * radiusMm;
            _center = center;
            TwoFluidRng.Basis(axis, out _axis, out _e1, out _e2);
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static FoldedWallField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed = 0)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new FoldedWallField((float)v["RadiusMm"], (int)Math.Round(v["LobeCount"]), (float)v["FoldDepth"],
                (float)v["Harmonic2"], (float)v["Harmonic3"], (float)v["TwistRadPerMm"], (float)v["RadialBias"],
                new Vector3((float)v["CenterX"], (float)v["CenterY"], (float)v["CenterZ"]),
                new Vector3((float)v["AxisX"], (float)v["AxisY"], (float)v["AxisZ"]));
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            Vector3 d = p - _center;
            float h = Vector3.Dot(d, _axis), x = Vector3.Dot(d, _e1), y = Vector3.Dot(d, _e2);
            float r = MathF.Sqrt(x * x + y * y);
            float th = MathF.Atan2(y, x) + _twist * h;
            float a = _lobes * th;
            float fold = MathF.Sin(a) + _h2 * MathF.Sin(2f * a) + _h3 * MathF.Sin(3f * a);
            float R = MathF.Max(_radius + _bias + _depth * fold, _minR);
            return R - r;
        }
    }
}
