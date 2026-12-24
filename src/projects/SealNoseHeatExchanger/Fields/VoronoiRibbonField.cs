using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Project form source #2 — two interwoven cellular graph networks (sponge / trabecular bone look).
    /// <para>From the seed, two site clouds <c>SitesHot</c> and <c>SitesCold</c> (<c>CellCount</c> each, 8..60) are scattered in a
    /// cylinder with axial periodicity <c>TileLengthMm</c>. Each cloud is connected into ONE graph: a minimum spanning tree
    /// (guarantees connectivity) plus k-nearest-neighbour edges (loops / cellular look), both measured in a flow-aligned
    /// metric (<c>FlowStretchZ</c> &gt; 1 favours axial edges). The sign field is</para>
    /// <c>φ(p) = smin_k(dist to cold edges) − smin_k(dist to hot edges) + Bias</c>,
    /// i.e. NOT the bubble-isolating <c>d2 − d1</c> of plain Voronoi cells: every fluid region contains its own connected graph,
    /// so there are no isolated pockets by construction. The field is pre-tabulated once on a 1.25 mm grid (periodic in z) and
    /// sampled trilinearly; a helical twist (<c>TwistDegPerMm</c>) is applied as a warp. Immutable → thread-safe.
    /// </summary>
    public sealed class VoronoiRibbonField : ITwoFluidFormSource
    {
        public const string Name = "VoronoiRibbon";
        private const float GridMm = 1.25f;
        private const float SiteRadiusMm = PortManifold.CoreRadiusMm - 4f;
        private const float HalfExtentMm = PortManifold.CoreRadiusMm + 3f;

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("CellCount", 24, 8, 60, "Sites per fluid in one axial tile."),
            new("TileLengthMm", 90, 40, 300, "Axial period of the site pattern [mm]."),
            new("FlowStretchZ", 1.6, 0.5, 4, "Metric stretch along z for the graph (> 1 = flow-aligned edges)."),
            new("Neighbours", 3, 1, 5, "Extra k-nearest-neighbour edges per site (loops)."),
            new("TwistDegPerMm", 0.3, -2, 2, "Helical twist warp [deg/mm]."),
            new("SmoothnessMm", 2, 0, 6, "Soft-min blend of the edge distances [mm] (0 = hard min)."),
            new("RadialBias", 0, -0.5, 0.5, "> 0 pulls hot sites inward and pushes cold sites outward."),
            new("Bias", 0, -3, 3, "Iso shift [mm] (> 0 favours hot).")
        };

        private readonly float[] _grid;
        private readonly int _nx, _ny, _nz;
        private readonly float _tile, _twist, _bias;

        /// <summary>Hot / cold sites of one tile (copies).</summary>
        public Vector3[] SitesHot { get; }
        public Vector3[] SitesCold { get; }
        public int HotEdgeCount { get; }
        public int ColdEdgeCount { get; }

        public VoronoiRibbonField(int seed, int cellCount, float tileLengthMm, float flowStretchZ, int neighbours,
            float twistDegPerMm, float smoothnessMm, float radialBias, float bias)
        {
            foreach (float f in new[] { tileLengthMm, flowStretchZ, twistDegPerMm, smoothnessMm, radialBias, bias })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            int n = Math.Clamp(cellCount, 8, 60);
            _tile = Math.Clamp(tileLengthMm, 40f, 300f);
            float stretch = Math.Clamp(flowStretchZ, 0.5f, 4f);
            int k = Math.Clamp(neighbours, 1, 5);
            _twist = twistDegPerMm * MathF.PI / 180f;
            float smooth = Math.Clamp(smoothnessMm, 0f, 6f);
            float rb = Math.Clamp(radialBias, -0.5f, 0.5f);
            _bias = bias;

            var rng = new SealNoseRandom(seed, 0x564F524F4E4F49UL);
            SitesHot = Scatter(ref rng, n, 1f + rb);
            SitesCold = Scatter(ref rng, n, 1f - rb);
            (Vector3 A, Vector3 B)[] hotEdges = BuildGraph(SitesHot, k, stretch, _tile);
            (Vector3 A, Vector3 B)[] coldEdges = BuildGraph(SitesCold, k, stretch, _tile);
            HotEdgeCount = hotEdges.Length;
            ColdEdgeCount = coldEdges.Length;

            _nx = _ny = (int)MathF.Ceiling(2f * HalfExtentMm / GridMm) + 1;
            _nz = Math.Max(4, (int)MathF.Round(_tile / GridMm));
            float dz = _tile / _nz;
            var grid = new float[_nx * _ny * _nz];
            int nx = _nx, ny = _ny;
            float tile = _tile;
            Parallel.For(0, _nz, kz =>
            {
                float z = kz * dz;
                for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    var q = new Vector3(-HalfExtentMm + i * GridMm, -HalfExtentMm + j * GridMm, z);
                    float dh = EdgeDistance(q, hotEdges, smooth, tile);
                    float dc = EdgeDistance(q, coldEdges, smooth, tile);
                    grid[i + nx * (j + ny * kz)] = dc - dh;
                }
            });
            _grid = grid;
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static VoronoiRibbonField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new VoronoiRibbonField(seed, (int)Math.Round(v["CellCount"]), (float)v["TileLengthMm"], (float)v["FlowStretchZ"],
                (int)Math.Round(v["Neighbours"]), (float)v["TwistDegPerMm"], (float)v["SmoothnessMm"], (float)v["RadialBias"], (float)v["Bias"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return float.NaN;
            float a = -_twist * p.Z;
            float c = MathF.Cos(a), s = MathF.Sin(a);
            float x = c * p.X - s * p.Y, y = s * p.X + c * p.Y;

            float gx = Math.Clamp((x + HalfExtentMm) / GridMm, 0f, _nx - 1.001f);
            float gy = Math.Clamp((y + HalfExtentMm) / GridMm, 0f, _ny - 1.001f);
            float gz = p.Z / _tile * _nz;
            gz -= _nz * MathF.Floor(gz / _nz);
            int i0 = (int)gx, j0 = (int)gy, k0 = Math.Min((int)gz, _nz - 1);
            float tx = gx - i0, ty = gy - j0, tz = gz - k0;
            int k1 = k0 + 1 == _nz ? 0 : k0 + 1;
            float V(int i, int j, int kk) => _grid[i + _nx * (j + _ny * kk)];
            float x00 = V(i0, j0, k0) + tx * (V(i0 + 1, j0, k0) - V(i0, j0, k0));
            float x10 = V(i0, j0 + 1, k0) + tx * (V(i0 + 1, j0 + 1, k0) - V(i0, j0 + 1, k0));
            float x01 = V(i0, j0, k1) + tx * (V(i0 + 1, j0, k1) - V(i0, j0, k1));
            float x11 = V(i0, j0 + 1, k1) + tx * (V(i0 + 1, j0 + 1, k1) - V(i0, j0 + 1, k1));
            float y0 = x00 + ty * (x10 - x00), y1 = x01 + ty * (x11 - x01);
            return y0 + tz * (y1 - y0) + _bias;
        }

        // -------------------------------------------------------------------------------------------------------------
        private Vector3[] Scatter(ref SealNoseRandom rng, int n, float radialExponent)
        {
            var sites = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float u = rng.NextFloat();
                float r = SiteRadiusMm * MathF.Pow(MathF.Sqrt(u), radialExponent);
                float th = 2f * MathF.PI * rng.NextFloat();
                sites[i] = new Vector3(r * MathF.Cos(th), r * MathF.Sin(th), _tile * rng.NextFloat());
            }
            return sites;
        }

        /// <summary>Periodic-z offset of b's nearest image relative to a.</summary>
        private static float WrapDz(float dz, float tile) => dz - tile * MathF.Round(dz / tile);

        private static float Metric(Vector3 a, Vector3 b, float stretch, float tile)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y, dz = WrapDz(b.Z - a.Z, tile) / stretch;
            return dx * dx + dy * dy + dz * dz;
        }

        /// <summary>MST (Prim, guarantees one connected graph) + k nearest neighbours, in the stretched periodic metric.</summary>
        private static (Vector3 A, Vector3 B)[] BuildGraph(Vector3[] s, int k, float stretch, float tile)
        {
            int n = s.Length;
            var edges = new HashSet<(int, int)>();
            var inTree = new bool[n];
            var best = new float[n];
            var parent = new int[n];
            Array.Fill(best, float.MaxValue);
            best[0] = 0f; parent[0] = -1;
            for (int it = 0; it < n; it++)
            {
                int u = -1;
                for (int i = 0; i < n; i++) if (!inTree[i] && (u < 0 || best[i] < best[u])) u = i;
                inTree[u] = true;
                if (parent[u] >= 0) edges.Add((Math.Min(u, parent[u]), Math.Max(u, parent[u])));
                for (int i = 0; i < n; i++)
                {
                    if (inTree[i]) continue;
                    float d = Metric(s[u], s[i], stretch, tile);
                    if (d < best[i]) { best[i] = d; parent[i] = u; }
                }
            }
            var order = new int[n - 1];
            var dist = new float[n - 1];
            for (int a = 0; a < n; a++)
            {
                int m = 0;
                for (int b = 0; b < n; b++) if (b != a) { order[m] = b; dist[m] = Metric(s[a], s[b], stretch, tile); m++; }
                Array.Sort(dist, order);
                for (int q = 0; q < Math.Min(k, n - 1); q++) edges.Add((Math.Min(a, order[q]), Math.Max(a, order[q])));
            }
            var result = new List<(Vector3, Vector3)>(edges.Count);
            foreach ((int a, int b) in edges)
            {
                Vector3 pa = s[a], pb = s[b];
                pb.Z = pa.Z + WrapDz(pb.Z - pa.Z, tile); // nearest periodic image
                result.Add((pa, pb));
            }
            result.Sort((e1, e2) => e1.Item1.Z.CompareTo(e2.Item1.Z) != 0 ? e1.Item1.Z.CompareTo(e2.Item1.Z) : e1.Item2.Z.CompareTo(e2.Item2.Z));
            return result.ToArray();
        }

        private static float EdgeDistance(Vector3 q, (Vector3 A, Vector3 B)[] edges, float smooth, float tile)
        {
            float acc = float.MaxValue;
            foreach ((Vector3 a, Vector3 b) in edges)
            {
                float midZ = 0.5f * (a.Z + b.Z);
                Vector3 qq = new(q.X, q.Y, midZ + WrapDz(q.Z - midZ, tile));
                float d = SegmentDistance(qq, a, b);
                acc = smooth > 0f && acc < float.MaxValue ? PortManifold.SmoothMin(acc, d, smooth) : MathF.Min(acc, d);
            }
            return acc;
        }

        private static float SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float l2 = ab.LengthSquared();
            float t = l2 > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / l2, 0f, 1f) : 0f;
            return Vector3.Distance(p, a + t * ab);
        }
    }
}
