using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using FluidForge.Core;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>A triangle mesh layer with its base colour (linear RGB 0..1).</summary>
    public sealed record RenderMesh(IReadOnlyList<StlTriangle> Triangles, Vector3 Color);

    /// <summary>An implicit layer (&lt; 0 inside) with its base colour; the SDF must be thread-safe.</summary>
    public sealed record RenderSdfLayer(Func<Vector3, float> Sdf, Vector3 Color);

    /// <summary>Render settings. <see cref="SectionZ"/>: clip height of the top/section view (null = bounds centre).</summary>
    public sealed record RenderOptions
    {
        public int Width { get; init; } = 1600;
        public int Height { get; init; } = 1000;
        /// <summary>Supersampling for meshes (1–3).</summary>
        public int Supersample { get; init; } = 2;
        /// <summary>Internal resolution factor of the SDF ray marcher (0.25–1); the image is resampled to Width×Height.</summary>
        public float SdfResolutionScale { get; init; } = 0.5f;
        public int SdfMaxSteps { get; init; } = 220;
        public float? SectionZ { get; init; }
        /// <summary>Optional: clip the iso view at y &gt; ClipIsoY (cut-away), null = no cut.</summary>
        public float? IsoCutY { get; init; }
    }

    /// <summary>
    /// Dependency-free software renderer (pure C#: z-buffer rasteriser for meshes, sphere tracer for SDFs, own PNG encoder via
    /// <see cref="ZLibStream"/>). Four orthographic views in a 2×2 sheet — isometric 3/4, front, side, top section — on a
    /// blue-grey studio gradient with key + fill + rim lighting and a depth / normal ambient cue.
    /// </summary>
    public static class SealNoseStlRenderer
    {
        public static readonly Vector3 HotColor = new(0.95f, 0.55f, 0.28f);   // amber / coral
        public static readonly Vector3 ColdColor = new(0.55f, 0.80f, 0.97f);  // ice blue
        public static readonly Vector3 SolidColor = new(0.40f, 0.42f, 0.46f); // titanium anthracite
        public static readonly Vector3 WhiteColor = new(0.90f, 0.90f, 0.88f);

        private enum ViewKind { Iso, Front, Side, TopSection }

        private readonly struct View
        {
            public View(ViewKind kind, Vector3 dir, Vector3 upHint)
            {
                Kind = kind;
                Dir = Vector3.Normalize(dir);
                Right = Vector3.Normalize(Vector3.Cross(Dir, upHint));
                Up = Vector3.Cross(Right, Dir);
            }
            public ViewKind Kind { get; }
            public Vector3 Dir { get; }   // camera → scene
            public Vector3 Right { get; }
            public Vector3 Up { get; }
        }

        private static View[] Views() => new[]
        {
            new View(ViewKind.Iso, new Vector3(-1f, 1.1f, -0.75f), Vector3.UnitZ),
            new View(ViewKind.Front, new Vector3(0f, 1f, 0f), Vector3.UnitZ),
            new View(ViewKind.Side, new Vector3(-1f, 0f, 0f), Vector3.UnitZ),
            new View(ViewKind.TopSection, new Vector3(0f, 0f, -1f), Vector3.UnitY)
        };

        // =============================================================================================================
        // Public entry points
        // =============================================================================================================

        /// <summary>Renders one or more STL files (binary or ASCII). Colours default to solid / hot / cold in order.</summary>
        public static void RenderStlFiles(IReadOnlyList<string> stlPaths, string pngPath, IReadOnlyList<Vector3>? colors = null, RenderOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(stlPaths);
            var defaults = new[] { SolidColor, HotColor, ColdColor, WhiteColor };
            var meshes = new List<RenderMesh>();
            for (int i = 0; i < stlPaths.Count; i++)
                meshes.Add(new RenderMesh(ReadStl(stlPaths[i]), colors != null && i < colors.Count ? colors[i] : defaults[i % defaults.Length]));
            RenderMeshes(meshes, pngPath, options);
        }

        public static void RenderMeshes(IReadOnlyList<RenderMesh> meshes, string pngPath, RenderOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(meshes);
            RenderOptions o = options ?? new RenderOptions();
            Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
            foreach (RenderMesh m in meshes)
                foreach (StlTriangle t in m.Triangles)
                {
                    bmin = Vector3.Min(bmin, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                    bmax = Vector3.Max(bmax, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                }
            if (bmin.X > bmax.X) { bmin = -Vector3.One; bmax = Vector3.One; }

            int ss = Math.Clamp(o.Supersample, 1, 3);
            int pw = o.Width / 2, ph = o.Height / 2;
            var sheet = new Vector3[o.Width * o.Height];
            View[] views = Views();
            for (int v = 0; v < 4; v++)
            {
                Vector3[] panel = RasterPanel(meshes, views[v], bmin, bmax, pw * ss, ph * ss, o);
                Blit(sheet, o.Width, Resample(panel, pw * ss, ph * ss, pw, ph), pw, ph, (v % 2) * pw, (v / 2) * ph);
            }
            WritePng(pngPath, sheet, o.Width, o.Height);
        }

        public static void RenderSdf(IReadOnlyList<RenderSdfLayer> layers, Vector3 boundsMin, Vector3 boundsMax, string pngPath, RenderOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(layers);
            if (layers.Count == 0) throw new ArgumentException("At least one layer is required.", nameof(layers));
            RenderOptions o = options ?? new RenderOptions();
            float scale = Math.Clamp(o.SdfResolutionScale, 0.1f, 1f);
            int pw = o.Width / 2, ph = o.Height / 2;
            int iw = Math.Max(8, (int)(pw * scale)), ih = Math.Max(8, (int)(ph * scale));
            var sheet = new Vector3[o.Width * o.Height];
            View[] views = Views();
            for (int v = 0; v < 4; v++)
            {
                Vector3[] panel = MarchPanel(layers, views[v], boundsMin, boundsMax, iw, ih, o);
                Blit(sheet, o.Width, Resample(panel, iw, ih, pw, ph), pw, ph, (v % 2) * pw, (v / 2) * ph);
            }
            WritePng(pngPath, sheet, o.Width, o.Height);
        }

        public static void RenderSdf(Func<Vector3, float> sdf, Vector3 boundsMin, Vector3 boundsMax, string pngPath, Vector3? color = null, RenderOptions? options = null)
            => RenderSdf(new[] { new RenderSdfLayer(sdf, color ?? SolidColor) }, boundsMin, boundsMax, pngPath, options);

        /// <summary>Reads a binary or ASCII STL.</summary>
        public static List<StlTriangle> ReadStl(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            var tris = new List<StlTriangle>();
            if (data.Length >= 84)
            {
                uint count = BitConverter.ToUInt32(data, 80);
                if (84 + 50L * count == data.Length)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int off = 84 + 50 * i + 12;
                        tris.Add(new StlTriangle(ReadVec(data, off), ReadVec(data, off + 12), ReadVec(data, off + 24)));
                    }
                    return tris;
                }
            }
            // ASCII fallback
            var verts = new List<Vector3>(3);
            foreach (string raw in Encoding.ASCII.GetString(data).Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase)) continue;
                string[] s = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (s.Length < 4) continue;
                verts.Add(new Vector3(ParseF(s[1]), ParseF(s[2]), ParseF(s[3])));
                if (verts.Count == 3) { tris.Add(new StlTriangle(verts[0], verts[1], verts[2])); verts.Clear(); }
            }
            return tris;
        }

        // =============================================================================================================
        // Camera
        // =============================================================================================================
        private readonly struct Frame
        {
            public Frame(View v, Vector3 bmin, Vector3 bmax, int w, int h)
            {
                Center = 0.5f * (bmin + bmax);
                float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue, maxDepth = 0f;
                for (int c = 0; c < 8; c++)
                {
                    Vector3 p = new((c & 1) != 0 ? bmax.X : bmin.X, (c & 2) != 0 ? bmax.Y : bmin.Y, (c & 4) != 0 ? bmax.Z : bmin.Z);
                    Vector3 d = p - Center;
                    float u = Vector3.Dot(d, v.Right), vv = Vector3.Dot(d, v.Up);
                    minU = MathF.Min(minU, u); maxU = MathF.Max(maxU, u);
                    minV = MathF.Min(minV, vv); maxV = MathF.Max(maxV, vv);
                    maxDepth = MathF.Max(maxDepth, MathF.Abs(Vector3.Dot(d, v.Dir)));
                }
                float spanU = MathF.Max(maxU - minU, 1e-3f), spanV = MathF.Max(maxV - minV, 1e-3f);
                Scale = 0.86f * MathF.Min(w / spanU, h / spanV);
                OffU = 0.5f * (minU + maxU);
                OffV = 0.5f * (minV + maxV);
                W = w; H = h;
                Depth = maxDepth + 1f;
            }
            public Vector3 Center { get; }
            public float Scale { get; }
            public float OffU { get; }
            public float OffV { get; }
            public int W { get; }
            public int H { get; }
            public float Depth { get; }
        }

        // =============================================================================================================
        // Mesh rasteriser
        // =============================================================================================================
        private static Vector3[] RasterPanel(IReadOnlyList<RenderMesh> meshes, View view, Vector3 bmin, Vector3 bmax, int w, int h, RenderOptions o)
        {
            var f = new Frame(view, bmin, bmax, w, h);
            var depth = new float[w * h];
            var normal = new Vector3[w * h];
            var color = new Vector3[w * h];
            var backFace = new bool[w * h];
            Array.Fill(depth, float.MaxValue);
            float clipZ = o.SectionZ ?? 0.5f * (bmin.Z + bmax.Z);
            bool section = view.Kind == ViewKind.TopSection;
            bool isoCut = view.Kind == ViewKind.Iso && o.IsoCutY.HasValue;
            float cutY = o.IsoCutY ?? 0f;

            foreach (RenderMesh m in meshes)
            {
                foreach (StlTriangle t in m.Triangles)
                {
                    Vector3 n = t.Normal;
                    if (n == Vector3.Zero) continue;
                    Vector2 a = Project(t.A, view, f), b = Project(t.B, view, f), c = Project(t.C, view, f);
                    float da = Vector3.Dot(t.A - f.Center, view.Dir), db = Vector3.Dot(t.B - f.Center, view.Dir), dc = Vector3.Dot(t.C - f.Center, view.Dir);
                    int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
                    int x1 = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
                    int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
                    int y1 = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
                    float area = Edge(a, b, c);
                    if (MathF.Abs(area) < 1e-9f) continue;
                    bool back = Vector3.Dot(n, view.Dir) > 0f;
                    for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        Vector2 pp = new(x + 0.5f, y + 0.5f);
                        float w0 = Edge(b, c, pp) / area, w1 = Edge(c, a, pp) / area, w2 = Edge(a, b, pp) / area;
                        if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                        float d = w0 * da + w1 * db + w2 * dc;
                        int idx = x + y * w;
                        if (d >= depth[idx]) continue;
                        if (section || isoCut)
                        {
                            Vector3 wp = w0 * t.A + w1 * t.B + w2 * t.C;
                            if (section && wp.Z > clipZ) continue;
                            if (isoCut && wp.Y < cutY) continue;
                        }
                        depth[idx] = d;
                        normal[idx] = back ? -n : n;
                        color[idx] = m.Color;
                        backFace[idx] = back;
                    }
                }
            }

            var img = new Vector3[w * h];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = x + y * w;
                    if (depth[idx] == float.MaxValue) { img[idx] = Background(x, y, w, h); continue; }
                    float dn = Math.Clamp(0.5f + 0.5f * depth[idx] / f.Depth, 0f, 1f);
                    Vector3 c = Shade(color[idx], normal[idx], view, dn);
                    if (backFace[idx]) c *= 0.55f; // interior seen through a cut
                    img[idx] = c;
                }
            });
            return img;
        }

        private static Vector2 Project(Vector3 p, View v, Frame f)
        {
            Vector3 d = p - f.Center;
            float u = (Vector3.Dot(d, v.Right) - f.OffU) * f.Scale + 0.5f * f.W;
            float vv = -(Vector3.Dot(d, v.Up) - f.OffV) * f.Scale + 0.5f * f.H;
            return new Vector2(u, vv);
        }

        private static float Edge(Vector2 a, Vector2 b, Vector2 c) => (c.X - a.X) * (b.Y - a.Y) - (c.Y - a.Y) * (b.X - a.X);

        // =============================================================================================================
        // SDF sphere tracer
        // =============================================================================================================
        private static Vector3[] MarchPanel(IReadOnlyList<RenderSdfLayer> layers, View view, Vector3 bmin, Vector3 bmax, int w, int h, RenderOptions o)
        {
            var f = new Frame(view, bmin, bmax, w, h);
            float clipZ = o.SectionZ ?? 0.5f * (bmin.Z + bmax.Z);
            bool section = view.Kind == ViewKind.TopSection;
            bool isoCut = view.Kind == ViewKind.Iso && o.IsoCutY.HasValue;
            float cutY = o.IsoCutY ?? 0f;
            float pixelMm = 1f / f.Scale;
            float eps = MathF.Max(0.02f, 0.35f * pixelMm);
            int maxSteps = Math.Max(16, o.SdfMaxSteps);
            Vector3 boxMin = bmin - new Vector3(0.5f), boxMax = bmax + new Vector3(0.5f);

            float Scene(Vector3 p, out int layer)
            {
                float best = float.MaxValue; layer = 0;
                for (int i = 0; i < layers.Count; i++)
                {
                    float d = layers[i].Sdf(p);
                    if (!float.IsFinite(d)) d = 1f;
                    if (d < best) { best = d; layer = i; }
                }
                if (section) best = MathF.Max(best, p.Z - clipZ);
                if (isoCut) best = MathF.Max(best, cutY - p.Y);
                return best;
            }

            var img = new Vector3[w * h];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float u = (x + 0.5f - 0.5f * w) / f.Scale + f.OffU;
                    float vv = -(y + 0.5f - 0.5f * h) / f.Scale + f.OffV;
                    Vector3 origin = f.Center + u * view.Right + vv * view.Up - f.Depth * view.Dir;
                    if (!RayBox(origin, view.Dir, boxMin, boxMax, out float t0, out float t1)) { img[x + y * w] = Background(x, y, w, h); continue; }
                    float t = t0;
                    bool hit = false;
                    int layer = 0;
                    Vector3 p = origin;
                    float step = eps;
                    for (int s = 0; s < maxSteps && t <= t1; s++)
                    {
                        p = origin + t * view.Dir;
                        float d = Scene(p, out layer);
                        if (d < eps) { hit = true; break; }
                        // fields need not be exact SDFs: under-relax and bound the step
                        step = Math.Clamp(0.7f * d, 0.5f * eps, 4f);
                        t += step;
                    }
                    if (!hit) { img[x + y * w] = Background(x, y, w, h); continue; }
                    // refine (bisection over the last step)
                    float lo = MathF.Max(t0, t - step), hi = t;
                    for (int r = 0; r < 6; r++)
                    {
                        float mid = 0.5f * (lo + hi);
                        if (Scene(origin + mid * view.Dir, out _) < 0f) hi = mid; else lo = mid;
                    }
                    p = origin + hi * view.Dir;
                    float hN = MathF.Max(0.05f, 0.5f * pixelMm);
                    Vector3 n = new(
                        Scene(p + new Vector3(hN, 0, 0), out _) - Scene(p - new Vector3(hN, 0, 0), out _),
                        Scene(p + new Vector3(0, hN, 0), out _) - Scene(p - new Vector3(0, hN, 0), out _),
                        Scene(p + new Vector3(0, 0, hN), out _) - Scene(p - new Vector3(0, 0, hN), out _));
                    n = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : -view.Dir;
                    Scene(p, out layer);
                    float dn = Math.Clamp((hi - t0) / MathF.Max(t1 - t0, 1e-3f), 0f, 1f);
                    Vector3 c = Shade(layers[layer].Color, n, view, dn);
                    // section face highlight
                    if ((section && MathF.Abs(p.Z - clipZ) < 2f * eps) || (isoCut && MathF.Abs(p.Y - cutY) < 2f * eps)) c = Vector3.Lerp(c, layers[layer].Color, 0.35f);
                    img[x + y * w] = c;
                }
            });
            return img;
        }

        private static bool RayBox(Vector3 o, Vector3 d, Vector3 bmin, Vector3 bmax, out float t0, out float t1)
        {
            t0 = 0f; t1 = float.MaxValue;
            for (int a = 0; a < 3; a++)
            {
                float oa = a == 0 ? o.X : a == 1 ? o.Y : o.Z;
                float da = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
                float mn = a == 0 ? bmin.X : a == 1 ? bmin.Y : bmin.Z;
                float mx = a == 0 ? bmax.X : a == 1 ? bmax.Y : bmax.Z;
                if (MathF.Abs(da) < 1e-9f)
                {
                    if (oa < mn || oa > mx) return false;
                    continue;
                }
                float ta = (mn - oa) / da, tb = (mx - oa) / da;
                if (ta > tb) (ta, tb) = (tb, ta);
                t0 = MathF.Max(t0, ta); t1 = MathF.Min(t1, tb);
                if (t0 > t1) return false;
            }
            return true;
        }

        // =============================================================================================================
        // Shading / image helpers
        // =============================================================================================================
        private static Vector3 Shade(Vector3 baseColor, Vector3 n, View view, float depth01)
        {
            Vector3 toEye = -view.Dir;
            if (Vector3.Dot(n, toEye) < 0f) n = -n;
            // lights in camera space: key upper-left-front, fill right, rim from behind
            Vector3 key = Vector3.Normalize(-0.55f * view.Right + 0.75f * view.Up + 0.6f * toEye);
            Vector3 fill = Vector3.Normalize(0.8f * view.Right - 0.1f * view.Up + 0.5f * toEye);
            float kd = MathF.Max(0f, Vector3.Dot(n, key));
            float fd = MathF.Max(0f, Vector3.Dot(n, fill));
            Vector3 half = Vector3.Normalize(key + toEye);
            float spec = MathF.Pow(MathF.Max(0f, Vector3.Dot(n, half)), 40f);
            float rim = MathF.Pow(1f - MathF.Max(0f, Vector3.Dot(n, toEye)), 3f);
            float ambient = 0.22f + 0.10f * (0.5f + 0.5f * Vector3.Dot(n, view.Up));
            float cue = 1f - 0.35f * depth01;
            Vector3 c = baseColor * (ambient + 0.78f * kd + 0.25f * fd) * cue
                        + new Vector3(0.9f, 0.93f, 1f) * (0.25f * spec + 0.35f * rim * cue);
            return Vector3.Clamp(c, Vector3.Zero, Vector3.One);
        }

        private static Vector3 Background(int x, int y, int w, int h)
        {
            float t = (float)y / Math.Max(1, h - 1);
            float rx = (x - 0.5f * w) / w;
            float vignette = 1f - 0.25f * rx * rx;
            Vector3 top = new(0.30f, 0.35f, 0.42f), bottom = new(0.12f, 0.14f, 0.18f);
            return Vector3.Lerp(top, bottom, t) * vignette;
        }

        private static Vector3[] Resample(Vector3[] src, int sw, int sh, int dw, int dh)
        {
            if (sw == dw && sh == dh) return src;
            var dst = new Vector3[dw * dh];
            bool down = sw >= dw && sh >= dh && sw % dw == 0 && sh % dh == 0;
            Parallel.For(0, dh, y =>
            {
                for (int x = 0; x < dw; x++)
                {
                    if (down)
                    {
                        int fx = sw / dw, fy = sh / dh;
                        Vector3 acc = Vector3.Zero;
                        for (int j = 0; j < fy; j++) for (int i = 0; i < fx; i++) acc += src[(x * fx + i) + (y * fy + j) * sw];
                        dst[x + y * dw] = acc / (fx * fy);
                        continue;
                    }
                    float gx = Math.Clamp((x + 0.5f) * sw / dw - 0.5f, 0f, sw - 1.001f);
                    float gy = Math.Clamp((y + 0.5f) * sh / dh - 0.5f, 0f, sh - 1.001f);
                    int x0 = (int)gx, y0 = (int)gy;
                    float tx = gx - x0, ty = gy - y0;
                    int x1 = Math.Min(x0 + 1, sw - 1), y1 = Math.Min(y0 + 1, sh - 1);
                    Vector3 a = Vector3.Lerp(src[x0 + y0 * sw], src[x1 + y0 * sw], tx);
                    Vector3 b = Vector3.Lerp(src[x0 + y1 * sw], src[x1 + y1 * sw], tx);
                    dst[x + y * dw] = Vector3.Lerp(a, b, ty);
                }
            });
            return dst;
        }

        private static void Blit(Vector3[] sheet, int sheetW, Vector3[] panel, int pw, int ph, int ox, int oy)
        {
            for (int y = 0; y < ph; y++)
            for (int x = 0; x < pw; x++)
            {
                Vector3 c = panel[x + y * pw];
                if (x == 0 || y == 0) c = Vector3.Lerp(c, new Vector3(0.55f, 0.6f, 0.68f), 0.6f); // thin panel separators
                sheet[(ox + x) + (oy + y) * sheetW] = c;
            }
        }

        // =============================================================================================================
        // PNG encoder (RGB8, filter 0, zlib)
        // =============================================================================================================
        public static void WritePng(string path, Vector3[] pixels, int width, int height)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            if (pixels.Length != width * height) throw new ArgumentException("pixels.Length must equal width*height.");
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var raw = new byte[height * (1 + 3 * width)];
            int k = 0;
            for (int y = 0; y < height; y++)
            {
                raw[k++] = 0;
                for (int x = 0; x < width; x++)
                {
                    Vector3 c = pixels[x + y * width];
                    raw[k++] = ToByte(c.X); raw[k++] = ToByte(c.Y); raw[k++] = ToByte(c.Z);
                }
            }
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw, 0, raw.Length);
                compressed = ms.ToArray();
            }

            using var fs = File.Create(path);
            fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            var ihdr = new byte[13];
            WriteBE(ihdr, 0, (uint)width); WriteBE(ihdr, 4, (uint)height);
            ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
            WriteChunk(fs, "IHDR", ihdr);
            WriteChunk(fs, "IDAT", compressed);
            WriteChunk(fs, "IEND", Array.Empty<byte>());
        }

        private static byte ToByte(float v)
        {
            // gentle gamma for a filmic look
            float g = MathF.Pow(Math.Clamp(v, 0f, 1f), 1f / 1.15f);
            return (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            WriteBE(len, 0, (uint)data.Length);
            s.Write(len);
            byte[] t = Encoding.ASCII.GetBytes(type);
            s.Write(t);
            s.Write(data);
            uint crc = Crc32(t, 0xFFFFFFFFu);
            crc = Crc32(data, crc) ^ 0xFFFFFFFFu;
            var c = new byte[4];
            WriteBE(c, 0, crc);
            s.Write(c);
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint Crc32(byte[] data, uint crc)
        {
            foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static void WriteBE(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        private static Vector3 ReadVec(byte[] d, int o) => new(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8));

        private static float ParseF(string s) => float.Parse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
    }
}
