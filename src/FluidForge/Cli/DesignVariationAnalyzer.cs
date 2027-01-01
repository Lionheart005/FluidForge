using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>Plain mesh measurements of one STL (mm), computed without any geometry kernel or pyvista.</summary>
    internal sealed record StlVariationMeasurement(
        int Triangles,
        int OpenEdges,
        bool Watertight,
        double VolumeMm3,
        double SurfaceAreaMm2,
        Vector3 Min,
        Vector3 Max,
        Vector3[] Samples,
        Vector3[] Targets)
    {
        public Vector3 Size => Max - Min;
        public double BBoxVolumeMm3 => (double)Size.X * Size.Y * Size.Z;
        public double DiagonalMm => Size.Length();
    }

    /// <summary>One parameter row of the Min / Nominal / Max strip (null path = extreme not generated).</summary>
    internal sealed record VariationRow(string Parameter, StlVariationMeasurement? Min, StlVariationMeasurement? Max);

    /// <summary>Per-parameter spread (Min vs. Max with all other parameters nominal).</summary>
    public sealed class ParameterVariation
    {
        public string Parameter { get; set; } = "";
        public double VolumeSpreadPct { get; set; }
        public double SurfaceAreaSpreadPct { get; set; }
        public double BBoxVolumeSpreadPct { get; set; }
        public double ShapeDeviationPct { get; set; }
        public bool? MinWatertight { get; set; }
        public bool? MaxWatertight { get; set; }
    }

    /// <summary>
    /// <c>Variation</c> object of <c>inspection-summary.json</c> (WP 7.5.2). Same schema and formulas as
    /// <c>scripts/visualization/render_inspection_sheet.py</c> (<c>design_variation()</c>).
    /// </summary>
    public sealed class DesignVariation
    {
        public int SampleCount { get; set; }
        public double VolumeSpreadPct { get; set; }
        public double SurfaceAreaSpreadPct { get; set; }
        public double BBoxVolumeSpreadPct { get; set; }
        public double ShapeDeviationPct { get; set; }
        public double EffectiveSpreadPct { get; set; }
        public int ExtremeWatertightCount { get; set; }
        public int ExtremeTotalCount { get; set; }
        public List<ParameterVariation> PerParameter { get; set; } = new();
    }

    /// <summary>
    /// WP 7.5.2: quantitative design-space variation across the Min / Nominal / Max strip STLs. Pure C#
    /// (reads STL triangles), deterministic (fixed stride sampling, no random numbers), independent of pyvista.
    ///
    /// <para>
    /// Spreads are <c>(max - min) / max(nominal, 1e-9) * 100</c> over the nominal plus the generated extremes.
    /// <c>ShapeDeviationPct</c> is the symmetric mean nearest-point distance between the Min and Max surfaces
    /// (≤ <see cref="ShapeSamples"/> deterministically chosen triangle centres against ≤ <see cref="ShapeTargets"/>
    /// centres of the other mesh), normalised by the nominal bounding-box diagonal × 100. It also captures pure
    /// interior / contour changes at a constant outer envelope.
    /// </para>
    /// </summary>
    internal static class DesignVariationAnalyzer
    {
        public const int ShapeSamples = 400;
        public const int ShapeTargets = 20000;

        /// <summary>Reads and measures an STL; <paramref name="scale"/> converts file units to mm.</summary>
        public static StlVariationMeasurement? MeasureFile(string? path, float scale = 1f)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            IReadOnlyList<StlTriangle> tris = FluidForge.Solvers.Fem.StlSurfaceRemesher.ReadStlTriangles(path);
            return tris.Count == 0 ? null : Measure(tris, scale);
        }

        public static StlVariationMeasurement Measure(IReadOnlyList<StlTriangle> triangles, float scale = 1f)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            double volume = 0, area = 0;
            var edges = new Dictionary<(Vector3, Vector3), int>();
            var centres = new Vector3[triangles.Count];

            for (int i = 0; i < triangles.Count; i++)
            {
                Vector3 a = triangles[i].A * scale, b = triangles[i].B * scale, c = triangles[i].C * scale;
                min = Vector3.Min(min, Vector3.Min(a, Vector3.Min(b, c)));
                max = Vector3.Max(max, Vector3.Max(a, Vector3.Max(b, c)));
                volume += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
                area += Vector3.Cross(b - a, c - a).Length() / 2.0;
                centres[i] = (a + b + c) / 3f;
                AddEdge(edges, a, b);
                AddEdge(edges, b, c);
                AddEdge(edges, c, a);
            }

            int open = edges.Values.Count(n => n % 2 != 0);
            if (triangles.Count == 0) { min = max = Vector3.Zero; }
            return new StlVariationMeasurement(triangles.Count, open, triangles.Count > 0 && open == 0, Math.Abs(volume), area,
                                       min, max, Stride(centres, ShapeSamples), Stride(centres, ShapeTargets));
        }

        private static void AddEdge(Dictionary<(Vector3, Vector3), int> edges, Vector3 p, Vector3 q)
        {
            var key = Less(p, q) ? (p, q) : (q, p);
            edges[key] = edges.TryGetValue(key, out int n) ? n + 1 : 1;
        }

        private static bool Less(Vector3 p, Vector3 q)
            => p.X != q.X ? p.X < q.X : p.Y != q.Y ? p.Y < q.Y : p.Z < q.Z;

        /// <summary>Deterministic subsample: every <c>ceil(n / limit)</c>-th element.</summary>
        internal static Vector3[] Stride(Vector3[] points, int limit)
        {
            if (points.Length <= limit) return points;
            int step = (points.Length + limit - 1) / limit;
            var result = new List<Vector3>(limit);
            for (int i = 0; i < points.Length; i += step) result.Add(points[i]);
            return result.ToArray();
        }

        /// <summary>Symmetric mean nearest-point distance between two surfaces (mm).</summary>
        internal static double ShapeDistance(StlVariationMeasurement a, StlVariationMeasurement b)
            => Math.Max(MeanNearest(a.Samples, b.Targets), MeanNearest(b.Samples, a.Targets));

        private static double MeanNearest(Vector3[] from, Vector3[] to)
        {
            if (from.Length == 0 || to.Length == 0) return 0;
            double sum = 0;
            foreach (Vector3 p in from)
            {
                float best = float.MaxValue;
                foreach (Vector3 q in to)
                {
                    float d = Vector3.DistanceSquared(p, q);
                    if (d < best) best = d;
                }
                sum += Math.Sqrt(best);
            }
            return sum / from.Length;
        }

        internal static double Spread(IEnumerable<double> values, double nominal)
        {
            double[] v = values.ToArray();
            return v.Length == 0 ? 0 : (v.Max() - v.Min()) / Math.Max(nominal, 1e-9) * 100.0;
        }

        private static double R(double v) => Math.Round(v, 3);

        public static DesignVariation Analyze(StlVariationMeasurement nominal, IReadOnlyList<VariationRow> rows)
        {
            var all = new List<StlVariationMeasurement> { nominal };
            var result = new DesignVariation();
            double diag = Math.Max(nominal.DiagonalMm, 1e-9);
            foreach (VariationRow row in rows)
            {
                var set = new[] { row.Min, nominal, row.Max }.Where(m => m != null).Select(m => m!).ToList();
                foreach (StlVariationMeasurement? e in new[] { row.Min, row.Max })
                {
                    if (e == null) continue;
                    all.Add(e);
                    result.ExtremeTotalCount++;
                    if (e.Watertight) result.ExtremeWatertightCount++;
                }
                result.PerParameter.Add(new ParameterVariation
                {
                    Parameter = row.Parameter,
                    VolumeSpreadPct = R(Spread(set.Select(m => m.VolumeMm3), nominal.VolumeMm3)),
                    SurfaceAreaSpreadPct = R(Spread(set.Select(m => m.SurfaceAreaMm2), nominal.SurfaceAreaMm2)),
                    BBoxVolumeSpreadPct = R(Spread(set.Select(m => m.BBoxVolumeMm3), nominal.BBoxVolumeMm3)),
                    ShapeDeviationPct = row.Min != null && row.Max != null ? R(ShapeDistance(row.Min, row.Max) / diag * 100.0) : 0,
                    MinWatertight = row.Min?.Watertight,
                    MaxWatertight = row.Max?.Watertight
                });
            }

            result.SampleCount = all.Count;
            result.VolumeSpreadPct = R(Spread(all.Select(m => m.VolumeMm3), nominal.VolumeMm3));
            result.SurfaceAreaSpreadPct = R(Spread(all.Select(m => m.SurfaceAreaMm2), nominal.SurfaceAreaMm2));
            result.BBoxVolumeSpreadPct = R(Spread(all.Select(m => m.BBoxVolumeMm3), nominal.BBoxVolumeMm3));
            result.ShapeDeviationPct = result.PerParameter.Count == 0 ? 0 : result.PerParameter.Max(p => p.ShapeDeviationPct);
            result.EffectiveSpreadPct = new[] { result.VolumeSpreadPct, result.SurfaceAreaSpreadPct, result.BBoxVolumeSpreadPct, result.ShapeDeviationPct }.Max();
            return result;
        }

        /// <summary>Variation from an inspection request (<see cref="InspectionCommand.BuildRequest"/>); null without a nominal STL.</summary>
        public static DesignVariation? FromRequest(JsonObject request, out StlVariationMeasurement? nominal)
        {
            nominal = Measure(request["main"]);
            if (nominal == null) return null;
            var rows = new List<VariationRow>();
            foreach (JsonNode? row in request["strip"]?.AsArray() ?? new JsonArray())
            {
                if (row == null) continue;
                rows.Add(new VariationRow(row["parameter"]?.GetValue<string>() ?? "", Measure(row["min"]), Measure(row["max"])));
            }
            return Analyze(nominal, rows);
        }

        private static StlVariationMeasurement? Measure(JsonNode? geometry)
        {
            if (geometry == null) return null;
            string? stl = geometry["stl"]?.GetValue<string>();
            float scale = geometry["scale"] is JsonNode s
                ? float.Parse(s.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) : 1f;
            return MeasureFile(stl, scale);
        }
    }
}
