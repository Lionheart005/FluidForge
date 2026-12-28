using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FluidForge.Projects.SealNoseHeatExchanger.Macro
{
    /// <summary>Physical operating point of one fan + part + external duct (Q in m³/h, pressures in Pa).</summary>
    public sealed record FanOperatingPoint(float QM3h, float PartPressureDropPa, float DuctPressureDropPa, float FanPressurePa, bool InStallZone, int Iterations);

    /// <summary>
    /// Fan P/Q curve (static pressure vs volume flow) loaded from <c>fan_curves.json</c>. The raw points are turned into a
    /// <b>strictly decreasing stable characteristic</b> (cumulative minimum with a small step, then a monotone Fritsch–Carlson
    /// PCHIP), so the operating point with any non-decreasing system curve is unique. The stall knee (Q below
    /// <see cref="StallBelowM3h"/> or locally flat dp/dQ) is flagged by <see cref="IsInStallZone"/>. Immutable → thread-safe.
    /// </summary>
    public sealed class FanCurve
    {
        public const string FileName = "fan_curves.json";
        public const string DefaultProfile = "arctic_p12_pwm_pst";
        /// <summary>Reference flow of the quadratic external duct loss [m³/h].</summary>
        public const float DuctReferenceM3h = 25f;
        /// <summary>|dp/dQ| below this fraction of the mean slope p0/Qmax counts as "flat" (stall knee).</summary>
        public const float FlatSlopeFraction = 0.35f;

        private readonly float[] _q, _p, _d;

        public FanCurve(string name, IReadOnlyList<(float QM3h, float PressurePa)> points, float stallBelowM3h = 0f, string source = "")
        {
            if (points == null || points.Count < 2) throw new ArgumentException("A fan curve needs at least two points.", nameof(points));
            Name = name ?? "fan";
            Source = source ?? "";
            RawPoints = points.ToArray();
            (float Q, float P)[] pts = points.Where(t => float.IsFinite(t.QM3h) && float.IsFinite(t.PressurePa))
                .OrderBy(t => t.QM3h).Select(t => (MathF.Max(0f, t.QM3h), MathF.Max(0f, t.PressurePa))).ToArray();
            // merge duplicate Q, enforce strictly decreasing p (cumulative minimum − step)
            var q = new List<float>(); var p = new List<float>();
            float step = 1e-3f * MathF.Max(1e-3f, pts[0].P);
            foreach ((float qi, float pi) in pts)
            {
                if (q.Count > 0 && qi - q[^1] < 1e-4f) { p[^1] = MathF.Min(p[^1], pi); continue; }
                float pv = q.Count == 0 ? pi : MathF.Min(pi, p[^1] - step);
                q.Add(qi); p.Add(pv);
            }
            if (q.Count < 2) throw new ArgumentException("Fan curve needs two distinct flows.", nameof(points));
            if (q[0] > 0f) { q.Insert(0, 0f); p.Insert(0, p[0] + step); }
            // end at p = 0 (free air): extrapolate linearly with the last secant if needed
            if (p[^1] > 0f)
            {
                float s = (p[^1] - p[^2]) / (q[^1] - q[^2]);
                q.Add(q[^1] - p[^1] / s); p.Add(0f);
            }
            // drop points after the first p ≤ 0
            int last = p.FindIndex(v => v <= 0f);
            if (last >= 0 && last < p.Count - 1) { q.RemoveRange(last + 1, q.Count - last - 1); p.RemoveRange(last + 1, p.Count - last - 1); }
            p[^1] = 0f;
            _q = q.ToArray(); _p = p.ToArray();
            _d = PchipSlopes(_q, _p);
            StallBelowM3h = MathF.Max(0f, stallBelowM3h);
        }

        public string Name { get; }
        public string Source { get; }
        public IReadOnlyList<(float QM3h, float PressurePa)> RawPoints { get; }
        /// <summary>Stable (strictly decreasing) knots used for the interpolation.</summary>
        public IReadOnlyList<(float QM3h, float PressurePa)> StablePoints => _q.Select((v, i) => (v, _p[i])).ToArray();
        public float StallBelowM3h { get; }
        public float ShutoffPressurePa => _p[0];
        public float FreeAirFlowM3h => _q[^1];

        // ------------------------------------------------------------------------------------------------------------- loading

        public static string ProjectPath(string repoRoot) => Path.Combine(repoRoot, "src", "projects", "SealNoseHeatExchanger", FileName);

        /// <summary>Loads all profiles of a <c>fan_curves.json</c> (profiles with <c>ScaledFrom</c> scale the referenced shape to their end points).</summary>
        public static IReadOnlyDictionary<string, FanCurve> LoadAll(string path) => ParseAll(File.ReadAllText(path));

        public static FanCurve Load(string path, string? profile = null)
        {
            string json = File.ReadAllText(path);
            IReadOnlyDictionary<string, FanCurve> all = ParseAll(json);
            using JsonDocument doc = JsonDocument.Parse(json);
            string name = profile ?? (doc.RootElement.TryGetProperty("DefaultProfile", out JsonElement d) ? d.GetString() : null) ?? DefaultProfile;
            return all.TryGetValue(name, out FanCurve? f) ? f : throw new KeyNotFoundException($"Fan profile '{name}' not in {path}.");
        }

        /// <summary>Built-in copy of the default ARCTIC P12 PWM PST curve (used when no JSON is available).</summary>
        public static FanCurve ArcticP12Builtin { get; } = new(DefaultProfile, new (float, float)[]
        {
            (0f, 21.57f), (21.39f, 20.59f), (23.43f, 19.61f), (27.61f, 18.63f), (31.72f, 17.65f), (34.49f, 16.67f), (34.93f, 15.69f),
            (35.36f, 14.71f), (45f, 12.2f), (55f, 9.6f), (65f, 7.1f), (75f, 4.7f), (85f, 2.3f), (95.7f, 0f)
        }, 36f, "ARCTIC P12 PWM PST official curve (built-in copy)");

        public static IReadOnlyDictionary<string, FanCurve> ParseAll(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonElement profiles = doc.RootElement.GetProperty("Profiles");
            var raw = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty pr in profiles.EnumerateObject()) raw[pr.Name] = pr.Value.Clone();
            var result = new Dictionary<string, FanCurve>(StringComparer.Ordinal);
            FanCurve Build(string name, int depth)
            {
                if (result.TryGetValue(name, out FanCurve? done)) return done;
                if (depth > 4 || !raw.TryGetValue(name, out JsonElement e)) throw new InvalidDataException($"Fan profile '{name}' missing or cyclic.");
                string src = e.TryGetProperty("Source", out JsonElement s) ? s.GetString() ?? "" : "";
                FanCurve f;
                if (e.TryGetProperty("ScaledFrom", out JsonElement sf))
                {
                    FanCurve b = Build(sf.GetString() ?? DefaultProfile, depth + 1);
                    float p0 = e.GetProperty("ShutoffPressurePa").GetSingle(), q0 = e.GetProperty("FreeAirFlowM3h").GetSingle();
                    float kp = p0 / b.ShutoffPressurePa, kq = q0 / b.FreeAirFlowM3h;
                    float stall = e.TryGetProperty("StallBelowM3h", out JsonElement st) ? st.GetSingle() : b.StallBelowM3h * kq;
                    f = new FanCurve(name, b.RawPoints.Select(t => (t.QM3h * kq, t.PressurePa * kp)).ToArray(), stall, src);
                }
                else
                {
                    var pts = new List<(float, float)>();
                    foreach (JsonElement pt in e.GetProperty("Points").EnumerateArray()) pts.Add((pt[0].GetSingle(), pt[1].GetSingle()));
                    float stall = e.TryGetProperty("StallBelowM3h", out JsonElement st) ? st.GetSingle() : 0f;
                    f = new FanCurve(name, pts, stall, src);
                }
                result[name] = f;
                return f;
            }
            foreach (string n in raw.Keys) Build(n, 0);
            return result;
        }

        // ------------------------------------------------------------------------------------------------------------- evaluation

        /// <summary>Static pressure of the stable (strictly decreasing) curve [Pa]; linear continuation beyond free air (negative).</summary>
        public float EvaluatePressurePa(float qM3h)
        {
            if (!float.IsFinite(qM3h)) return float.NaN;
            if (qM3h <= _q[0]) return _p[0] + _d[0] * (qM3h - _q[0]);
            int n = _q.Length - 1;
            if (qM3h >= _q[n]) return _p[n] + _d[n] * (qM3h - _q[n]);
            int i = Array.BinarySearch(_q, qM3h);
            if (i >= 0) return _p[i];
            i = ~i - 1;
            float h = _q[i + 1] - _q[i], t = (qM3h - _q[i]) / h;
            float t2 = t * t, t3 = t2 * t;
            return (2f * t3 - 3f * t2 + 1f) * _p[i] + (t3 - 2f * t2 + t) * h * _d[i] + (-2f * t3 + 3f * t2) * _p[i + 1] + (t3 - t2) * h * _d[i + 1];
        }

        /// <summary>Numerical slope dp/dQ of the stable curve [Pa/(m³/h)] (always &lt; 0).</summary>
        public float SlopePaPerM3h(float qM3h)
        {
            const float e = 0.05f;
            return (EvaluatePressurePa(qM3h + e) - EvaluatePressurePa(MathF.Max(0f, qM3h - e))) / (qM3h + e - MathF.Max(0f, qM3h - e));
        }

        /// <summary>True in the unstable knee: Q below the stall limit or the characteristic locally flat (|dp/dQ| small).</summary>
        public bool IsInStallZone(float qM3h)
        {
            if (!float.IsFinite(qM3h) || qM3h < 0f) return true;
            if (qM3h < StallBelowM3h) return true;
            if (qM3h >= FreeAirFlowM3h) return false;
            float meanSlope = ShutoffPressurePa / FreeAirFlowM3h;
            return MathF.Abs(SlopePaPerM3h(qM3h)) < FlatSlopeFraction * meanSlope;
        }

        /// <summary>External duct loss [Pa]: quadratic <c>Δp25·(Q/25)²</c> or constant <c>Δp25</c>.</summary>
        public static float DuctLossPa(float qM3h, float ductLossAt25M3hPa, bool constant)
            => constant ? (qM3h > 0f ? ductLossAt25M3hPa : 0f) : ductLossAt25M3hPa * (qM3h / DuctReferenceM3h) * (qM3h / DuctReferenceM3h);

        /// <summary>
        /// Physical operating point: root of <c>g(Q) = p_fan(Q) − Δp_part(Q) − Δp_duct(Q)</c> on [0, Q_free]. p_fan is strictly
        /// decreasing; for a non-decreasing system curve g is strictly decreasing → unique root, found by bracketing bisection
        /// (with an Illinois secant acceleration, always kept inside the bracket). If the system pressure at Q → 0 already
        /// exceeds the shut-off pressure, Q = 0.
        /// </summary>
        public FanOperatingPoint SolveOperatingPoint(Func<float, float> partPressureDropPa, float ductLossAt25M3hPa = 3.0f, bool constantDuctLoss = false)
        {
            ArgumentNullException.ThrowIfNull(partPressureDropPa);
            float G(float q) => EvaluatePressurePa(q) - partPressureDropPa(q) - DuctLossPa(q, ductLossAt25M3hPa, constantDuctLoss);
            float lo = 0f, hi = FreeAirFlowM3h;
            float glo = G(1e-4f), ghi = G(hi);
            int it = 0;
            if (!(glo > 0f)) return Point(0f, 0);
            if (ghi >= 0f) return Point(hi, 0);
            int side = 0;
            for (it = 1; it <= 200 && hi - lo > 1e-5f * MathF.Max(1f, hi); it++)
            {
                // Illinois regula falsi step, safeguarded by bisection
                float qs = hi - ghi * (hi - lo) / (ghi - glo);
                if (!(qs > lo && qs < hi) || (it % 3 == 0)) qs = 0.5f * (lo + hi);
                float gs = G(qs);
                if (gs == 0f) { lo = hi = qs; break; }
                if (gs > 0f) { lo = qs; glo = gs; if (side == 1) ghi *= 0.5f; side = 1; }
                else { hi = qs; ghi = gs; if (side == -1) glo *= 0.5f; side = -1; }
            }
            return Point(0.5f * (lo + hi), it);

            FanOperatingPoint Point(float q, int n)
            {
                float part = q > 0f ? partPressureDropPa(q) : 0f;
                float duct = DuctLossPa(q, ductLossAt25M3hPa, constantDuctLoss);
                return new FanOperatingPoint(q, part, duct, EvaluatePressurePa(q), IsInStallZone(q), n);
            }
        }

        private static float[] PchipSlopes(float[] x, float[] y)
        {
            int n = x.Length;
            var d = new float[n];
            var h = new float[n - 1];
            var del = new float[n - 1];
            for (int i = 0; i < n - 1; i++) { h[i] = x[i + 1] - x[i]; del[i] = (y[i + 1] - y[i]) / h[i]; }
            if (n == 2) { d[0] = d[1] = del[0]; return d; }
            for (int i = 1; i < n - 1; i++)
            {
                if (del[i - 1] * del[i] <= 0f) { d[i] = 0f; continue; }
                float w1 = 2f * h[i] + h[i - 1], w2 = h[i] + 2f * h[i - 1];
                d[i] = (w1 + w2) / (w1 / del[i - 1] + w2 / del[i]);
            }
            d[0] = EndSlope(h[0], h[1], del[0], del[1]);
            d[n - 1] = EndSlope(h[n - 2], h[n - 3 < 0 ? 0 : n - 3], del[n - 2], del[n - 3 < 0 ? 0 : n - 3]);
            return d;

            static float EndSlope(float h0, float h1, float d0, float d1)
            {
                float s = ((2f * h0 + h1) * d0 - h0 * d1) / (h0 + h1);
                if (MathF.Sign(s) != MathF.Sign(d0)) return 0.5f * d0;
                if (MathF.Sign(d0) != MathF.Sign(d1) && MathF.Abs(s) > MathF.Abs(3f * d0)) return 3f * d0;
                return s;
            }
        }
    }
}
