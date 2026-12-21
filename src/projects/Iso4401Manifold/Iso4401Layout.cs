using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>One centreline sample of a channel: position, unit tangent, radius and 45° crest weight (0 = circular).</summary>
    public readonly record struct ChannelSample(Vector3 Center, Vector3 Tangent, float RadiusMm, float CrestWeight);

    /// <summary>A channel network ("P", "T", "A1", "B1", "A2", "B2") as an ordered set of centreline pieces.</summary>
    public sealed class ChannelNetwork
    {
        public ChannelNetwork(string name, bool highPressure)
        {
            Name = name;
            HighPressure = highPressure;
        }

        public string Name { get; }

        /// <summary>True for P, A and B (PN350), false for the tank return T.</summary>
        public bool HighPressure { get; }

        /// <summary>Continuous centreline pieces; consecutive samples of one piece are joined by tapered beams.</summary>
        public List<List<ChannelSample>> Pieces { get; } = new();

        public IEnumerable<ChannelSample> AllSamples => Pieces.SelectMany(p => p);
    }

    /// <summary>Vertical cylindrical keep-out (M5 thread, dowel pin, bolt head / tool access, bolt hole).</summary>
    public readonly record struct KeepOut(string Name, Vector2 Xy, float RadiusMm, float ZMin, float ZMax);

    /// <summary>Design point of the bionic routing (the 8 continuous parameters of <c>project.json</c>).</summary>
    public sealed record Iso4401Design(
        float SplitXOffset,
        float SplitYOffset,
        float SplitZ,
        float BendRadiusRatio,
        float InletTangentLength,
        float OutletTangentLength,
        float BranchDiameterRatio,
        float GalleryLayerOffsetZ)
    {
        public static readonly string[] ParameterNames =
        {
            nameof(SplitXOffset), nameof(SplitYOffset), nameof(SplitZ), nameof(BendRadiusRatio),
            nameof(InletTangentLength), nameof(OutletTangentLength), nameof(BranchDiameterRatio), nameof(GalleryLayerOffsetZ)
        };

        /// <summary>Reads the design from the variant parameters (fallback: <c>BaseParameters</c>).</summary>
        public static Iso4401Design From(IReadOnlyDictionary<string, float> parameters, ProjectConfig? project)
        {
            float Read(string name)
            {
                if (parameters.TryGetValue(name, out float v) && float.IsFinite(v)) return v;
                if (project != null && project.BaseParameters.TryGetValue(name, out float b) && float.IsFinite(b)) return b;
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} Iso4401Manifold: missing parameter '{name}'. Add it to BaseParameters and ParameterBounds in project.json.");
            }

            return new Iso4401Design(
                Read(nameof(SplitXOffset)), Read(nameof(SplitYOffset)), Read(nameof(SplitZ)), Read(nameof(BendRadiusRatio)),
                Read(nameof(InletTangentLength)), Read(nameof(OutletTangentLength)), Read(nameof(BranchDiameterRatio)),
                Read(nameof(GalleryLayerOffsetZ)));
        }
    }

    /// <summary>Minimum clearances of a channel layout (surface to surface, mm; negative = overlap).</summary>
    public sealed record ClearanceReport(
        float MinChannelWallMm,
        string MinChannelWallPair,
        float MinKeepOutClearanceMm,
        string MinKeepOutPair,
        float MinOuterWallMm,
        string MinOuterWallChannel,
        float MinChannelDiameterMm);

    /// <summary>
    /// Pure geometry (no PicoGK) of the 2-station ISO 4401-03-02-0-05 (CETOP 3 / NG6) manifold: build space, valve
    /// interface, external ports, keep-outs, the parametric bionic channel routing and the 90° drilled reference block.
    /// All coordinates in mm, build direction +Z, build plate Z = 0.
    /// </summary>
    public static class Iso4401Layout
    {
        // ---------------- build space ----------------
        public const float BoxX = 130f, BoxY = 82f, BoxZ = 68f;

        // ---------------- valve interface (ISO 4401-03-02-0-05) ----------------
        public const float PlateTopZ = 68f;
        public const float PlateBottomZ = 58f;              // 10 mm non-design valve plate incl. machining allowance
        public const float PortVerticalMm = 6f;             // last 6 mm of P, T, A, B run vertically (O-ring seat)
        public const float PortBottomZ = PlateTopZ - PortVerticalMm;
        public const float PortRadiusMm = 3.75f;            // Ø7.5 mm (max. per ISO 4401-03)
        public const float StationPitchX = 56f;
        public static readonly Vector2 StationF1 = new(16.75f, 25.50f);

        // Local coordinates relative to F1 of each station
        public static readonly Vector2 LocalP = new(21.50f, 25.90f);
        public static readonly Vector2 LocalT = new(21.50f, 5.10f);
        public static readonly Vector2 LocalA = new(12.70f, 15.50f);
        public static readonly Vector2 LocalB = new(30.20f, 15.50f);
        public static readonly Vector2[] LocalF = { new(0f, 0f), new(40.50f, -0.75f), new(40.50f, 31.75f), new(0f, 31.00f) };
        public static readonly Vector2 LocalG = new(33.00f, 31.75f);
        public const float FThreadKeepOutRadiusMm = 2.75f;  // M5, Ø5.5 mm, depth 12 mm
        public const float FThreadDepthMm = 12f;
        public const float GPinKeepOutRadiusMm = 2.0f;      // Ø4.0 mm, depth 6 mm
        public const float GPinDepthMm = 6f;

        // Valve plate (one massive bridge over both stations, rounded corners clear of the bolt access columns)
        public const float PlateXMin = 9.0f, PlateXMax = 121.0f, PlateYMin = 17.5f, PlateYMax = 64.5f, PlateCornerRadiusMm = 6.0f;

        // ---------------- external ports (ISO 1179, non-design bosses) ----------------
        public const float MainRadiusMm = 5.0f;             // Ø10 mm (G3/8)
        public const float StraightLeadInMm = 13.0f;        // >= 12 mm straight circular lead-in
        public const float G38BossRadiusMm = 12.0f;
        public const float G14BossRadiusMm = 10.0f;
        public const float BossLengthMm = 14.0f;
        public static readonly Vector3 PortPIn = new(0f, 50f, 18f);      // left face X = 0, axis +X inward
        public static readonly Vector3 PortTOut = new(130f, 31f, 42f);   // right face X = 130, axis -X inward
        public static readonly Vector2[] ExtA = { new(30f, 16f), new(84f, 16f) };   // (X, Z) on front face Y = 0
        public static readonly Vector2[] ExtB = { new(48f, 28f), new(102f, 28f) };  // staggered in Z for tool access

        // ---------------- mounting (M8, bottom) ----------------
        public static readonly Vector2[] MountXy = { new(10f, 10f), new(120f, 10f), new(120f, 72f), new(10f, 72f) };
        public const float MountHoleRadiusMm = 4.25f;       // Ø8.5 through hole
        public const float MountBossRadiusMm = 9.0f;        // Ø18 collar
        public const float MountBossHeightMm = 10.0f;
        public const float MountAccessRadiusMm = 7.5f;      // Ø15 bolt head + socket access above the collar

        // ---------------- requirements ----------------
        public const float MinChannelWallMm = 3.5f;
        public const float MinKeepOutClearanceMm = 3.0f;
        public const float MinChannelDiameterMm = 6.5f;
        public const float CrestRatio = 0.18f;              // rounded crest radius of the 45° teardrop = 0.18 R

        private const float SampleSpacingMm = 0.5f;
        private const float CrestRampMm = 3.0f;

        // ---------------- interface helpers ----------------
        public static Vector2 StationOrigin(int station) => StationF1 + new Vector2(StationPitchX * station, 0f);
        public static Vector2 PortXy(int station, Vector2 local) => StationOrigin(station) + local;
        public static Vector2 PXy(int s) => PortXy(s, LocalP);
        public static Vector2 TXy(int s) => PortXy(s, LocalT);
        public static Vector2 AXy(int s) => PortXy(s, LocalA);
        public static Vector2 BXy(int s) => PortXy(s, LocalB);

        /// <summary>Port cap centre on the valve plate (Z = 68).</summary>
        public static Vector3 ValvePortCap(Vector2 xy) => new(xy.X, xy.Y, PlateTopZ);

        public static Vector3 ExtAPort(int s) => new(ExtA[s].X, 0f, ExtA[s].Y);
        public static Vector3 ExtBPort(int s) => new(ExtB[s].X, 0f, ExtB[s].Y);

        /// <summary>All hard keep-outs: F1..F4 (M5), G (pin), bolt holes and bolt head / tool access columns.</summary>
        public static IReadOnlyList<KeepOut> KeepOuts()
        {
            var list = new List<KeepOut>();
            for (int s = 0; s < 2; s++)
            {
                for (int f = 0; f < LocalF.Length; f++)
                    list.Add(new KeepOut($"F{f + 1}_{s + 1}", PortXy(s, LocalF[f]), FThreadKeepOutRadiusMm, PlateTopZ - FThreadDepthMm, PlateTopZ));
                list.Add(new KeepOut($"G_{s + 1}", PortXy(s, LocalG), GPinKeepOutRadiusMm, PlateTopZ - GPinDepthMm, PlateTopZ));
            }

            for (int m = 0; m < MountXy.Length; m++)
            {
                list.Add(new KeepOut($"mount_hole_{m}", MountXy[m], MountHoleRadiusMm, 0f, MountBossHeightMm));
                list.Add(new KeepOut($"mount_access_{m}", MountXy[m], MountAccessRadiusMm, MountBossHeightMm, BoxZ));
            }

            return list;
        }

        /// <summary>Volumes the channels must keep >= 3 mm away from (keep-outs + the solid mount collars).</summary>
        private static IEnumerable<KeepOut> ClearanceObstacles()
        {
            foreach (KeepOut k in KeepOuts()) yield return k;
            for (int m = 0; m < MountXy.Length; m++)
                yield return new KeepOut($"mount_boss_{m}", MountXy[m], MountBossRadiusMm, 0f, MountBossHeightMm);
        }

        // =====================================================================================================
        // Bionic routing
        // =====================================================================================================

        /// <summary>Split point of the P gallery (between both stations, below the valve plate).</summary>
        public static Vector3 SplitPoint(Iso4401Design d) => new(66.25f + d.SplitXOffset, 57.0f + d.SplitYOffset, d.SplitZ);

        /// <summary>Supply network P_in → split → P1, P2 (the SupplyP CFD domain).</summary>
        public static ChannelNetwork BuildSupplyP(Iso4401Design d)
        {
            var net = new ChannelNetwork("P", highPressure: true);
            float rb = PortRadiusMm * d.BranchDiameterRatio;
            Vector3 a1 = PortPIn + new Vector3(StraightLeadInMm, 0f, 0f);
            Vector3 s = SplitPoint(d);
            Vector3 w = new(36.0f, 57.0f + 0.5f * d.SplitYOffset, 20.0f - d.GalleryLayerOffsetZ);

            // Straight circular G3/8 lead-in (13 mm inside the part, 3 mm overlength for the planar port trim)
            var trunk = Line(PortPIn - new Vector3(3f, 0f, 0f), a1, MainRadiusMm, MainRadiusMm, crest: false);
            float c1 = Vector3.Distance(a1, w);
            Append(trunk, Hermite(a1, new Vector3(d.InletTangentLength, 0f, 0f), w, new Vector3(d.BendRadiusRatio * c1, 0f, 0f),
                MainRadiusMm, MainRadiusMm, crest: true, rampIn: true, rampOut: false));
            float c2 = Vector3.Distance(w, s);
            Append(trunk, Hermite(w, new Vector3(d.BendRadiusRatio * c2, 0f, 0f), s, new Vector3(0f, 0f, d.BendRadiusRatio * c2),
                MainRadiusMm, MainRadiusMm, crest: true, rampIn: false, rampOut: false));
            net.Pieces.Add(trunk);

            for (int st = 0; st < 2; st++)
            {
                float sign = st == 0 ? -1f : 1f;
                Vector3 pb = new(PXy(st).X, PXy(st).Y, PortBottomZ);
                float c = Vector3.Distance(pb, s);
                List<ChannelSample> branch = Hermite(
                    s, Vector3.Normalize(new Vector3(sign, 0f, 0.5f)) * (0.8f * d.BendRadiusRatio * c),
                    pb, new Vector3(0f, 0f, d.OutletTangentLength),
                    MainRadiusMm, rb, crest: true, rampIn: false, rampOut: true);
                ShapeBranchRadius(branch, MainRadiusMm, rb, PortRadiusMm);
                Append(branch, Line(pb, pb + new Vector3(0f, 0f, PortVerticalMm + 2f), PortRadiusMm, PortRadiusMm, crest: false));
                net.Pieces.Add(branch);
            }

            return net;
        }

        /// <summary>Return collector T1, T2 → T_out (the ReturnT CFD domain).</summary>
        public static ChannelNetwork BuildReturnT(Iso4401Design d)
        {
            var net = new ChannelNetwork("T", highPressure: false);
            float rb = PortRadiusMm * d.BranchDiameterRatio;
            float zt = 42.0f + d.GalleryLayerOffsetZ;
            Vector3 g1 = new(46f, 14f, zt);
            Vector3 g2 = new(96f, 14f, zt);
            Vector3 e1 = PortTOut - new Vector3(StraightLeadInMm, 0f, 0f);
            Vector3 tb0 = new(TXy(0).X, TXy(0).Y, PortBottomZ);
            Vector3 tb1 = new(TXy(1).X, TXy(1).Y, PortBottomZ);

            var main = Line(tb0 + new Vector3(0f, 0f, PortVerticalMm + 2f), tb0, PortRadiusMm, PortRadiusMm, crest: false);
            float c = Vector3.Distance(tb0, g1);
            Append(main, Hermite(tb0, new Vector3(0f, 0f, -d.OutletTangentLength), g1, new Vector3(d.BendRadiusRatio * c, 0f, 0f),
                PortRadiusMm, rb, crest: true, rampIn: true, rampOut: false));
            Append(main, Hermite(g1, new Vector3(50f, 0f, 0f), g2, new Vector3(50f, 0f, 0f), rb, rb, crest: true, rampIn: false, rampOut: false));
            c = Vector3.Distance(g2, e1);
            List<ChannelSample> outlet = Hermite(g2, new Vector3(d.BendRadiusRatio * c, 0f, 0f), e1, new Vector3(d.InletTangentLength, 0f, 0f),
                rb, MainRadiusMm, crest: true, rampIn: false, rampOut: true);
            Append(main, outlet);
            Append(main, Line(e1, PortTOut + new Vector3(3f, 0f, 0f), MainRadiusMm, MainRadiusMm, crest: false));
            net.Pieces.Add(main);

            // T2 joins the collector tangentially one third along the curve towards T_out
            ChannelSample join = outlet[outlet.Count / 3];
            var t2 = Line(tb1 + new Vector3(0f, 0f, PortVerticalMm + 2f), tb1, PortRadiusMm, PortRadiusMm, crest: false);
            c = Vector3.Distance(tb1, join.Center);
            Append(t2, Hermite(tb1, new Vector3(0f, 0f, -d.OutletTangentLength), join.Center, join.Tangent * (d.BendRadiusRatio * c),
                PortRadiusMm, join.RadiusMm, crest: true, rampIn: true, rampOut: false));
            net.Pieces.Add(t2);
            return net;
        }

        /// <summary>Work ports A/B: vertical drop, smooth bend, straight circular G1/4 lead-out to the front face (fixed).</summary>
        public static ChannelNetwork BuildWorkPort(string name, Vector2 portXy, Vector2 extXz)
        {
            var net = new ChannelNetwork(name, highPressure: true);
            Vector3 top = new(portXy.X, portXy.Y, PlateTopZ + 2f);
            Vector3 q = new(portXy.X, portXy.Y, extXz.Y + 12f);
            Vector3 e = new(extXz.X, StraightLeadInMm, extXz.Y);
            var piece = Line(top, q, PortRadiusMm, PortRadiusMm, crest: false);
            Append(piece, Hermite(q, new Vector3(0f, 0f, -14f), e, new Vector3(0f, -18f, 0f), PortRadiusMm, PortRadiusMm,
                crest: true, rampIn: true, rampOut: true));
            Append(piece, Line(e, new Vector3(extXz.X, -3f, extXz.Y), PortRadiusMm, PortRadiusMm, crest: false));
            net.Pieces.Add(piece);
            return net;
        }

        /// <summary>All six channel networks of the bionic block (P, T, A1, B1, A2, B2).</summary>
        public static List<ChannelNetwork> BuildBionic(Iso4401Design d)
        {
            var list = new List<ChannelNetwork> { BuildSupplyP(d), BuildReturnT(d) };
            for (int s = 0; s < 2; s++)
            {
                list.Add(BuildWorkPort($"A{s + 1}", AXy(s), ExtA[s]));
                list.Add(BuildWorkPort($"B{s + 1}", BXy(s), ExtB[s]));
            }

            return list;
        }

        // =====================================================================================================
        // 90° drilled reference block (UseDrilledBaseline)
        // =====================================================================================================

        /// <summary>
        /// Conventional block: straight circular bores crossing at 90°, same ISO 4401 interface, same external ports.
        /// Auxiliary bores (drilled from outside and plugged in practice) end inside the block, so the plug is part of
        /// the solid and nothing leaks to the outside.
        /// </summary>
        public static List<ChannelNetwork> BuildDrilled()
        {
            var p = new ChannelNetwork("P", highPressure: true);
            p.Pieces.Add(Bore(PortPIn - new Vector3(3f, 0f, 0f), new Vector3(17f, 50f, 18f), MainRadiusMm));   // P_in
            p.Pieces.Add(Bore(new Vector3(14f, 47f, 18f), new Vector3(14f, 56f, 18f), MainRadiusMm));          // cross bore (plugged at back)
            p.Pieces.Add(Bore(new Vector3(10f, 55f, 18f), new Vector3(97.25f, 55f, 18f), MainRadiusMm));       // P gallery (plugged at left)
            for (int s = 0; s < 2; s++)
                p.Pieces.Add(Bore(new Vector3(PXy(s).X, PXy(s).Y, PlateTopZ + 2f), new Vector3(PXy(s).X, PXy(s).Y, 15f), PortRadiusMm));

            var t = new ChannelNetwork("T", highPressure: false);
            for (int s = 0; s < 2; s++)
                t.Pieces.Add(Bore(new Vector3(TXy(s).X, TXy(s).Y, PlateTopZ + 2f), new Vector3(TXy(s).X, TXy(s).Y, 40f), PortRadiusMm));
            t.Pieces.Add(Bore(new Vector3(35f, 26f, 42f), new Vector3(113f, 26f, 42f), MainRadiusMm));          // T gallery (plugged at left)
            t.Pieces.Add(Bore(new Vector3(113f, 24f, 42f), new Vector3(113f, 33f, 42f), MainRadiusMm));         // cross bore (plugged at front)
            t.Pieces.Add(Bore(new Vector3(111f, 31f, 42f), PortTOut + new Vector3(3f, 0f, 0f), MainRadiusMm));  // T_out

            var list = new List<ChannelNetwork> { p, t };
            for (int s = 0; s < 2; s++)
            {
                foreach (var (name, xy, ext) in new[] { ($"A{s + 1}", AXy(s), ExtA[s]), ($"B{s + 1}", BXy(s), ExtB[s]) })
                {
                    var w = new ChannelNetwork(name, highPressure: true);
                    w.Pieces.Add(Bore(new Vector3(xy.X, xy.Y, PlateTopZ + 2f), new Vector3(xy.X, xy.Y, ext.Y), PortRadiusMm));
                    w.Pieces.Add(Bore(new Vector3(ext.X, -3f, ext.Y), new Vector3(ext.X, xy.Y, ext.Y), PortRadiusMm));
                    list.Add(w);
                }
            }

            return list;
        }

        /// <summary>The supply / return CFD network of either variant.</summary>
        public static ChannelNetwork SelectNetwork(List<ChannelNetwork> all, string name)
            => all.First(n => string.Equals(n.Name, name, StringComparison.Ordinal));

        // =====================================================================================================
        // Clearance analysis (analytic, sphere cover of every channel incl. its 45° crest)
        // =====================================================================================================

        /// <summary>Spheres covering a channel: one per sample plus four along the vertical crest axis.</summary>
        public static List<(Vector3 C, float R)> SphereCover(ChannelNetwork net)
        {
            var list = new List<(Vector3, float)>();
            foreach (ChannelSample s in net.AllSamples)
            {
                list.Add((s.Center, s.RadiusMm));
                float h = CrestHeight(s);
                if (h <= 0f) continue;
                float rc = CrestRatio * s.RadiusMm;
                for (int k = 1; k <= 4; k++)
                {
                    float q = k / 4f;
                    list.Add((s.Center + new Vector3(0f, 0f, h * q), s.RadiusMm + (rc - s.RadiusMm) * q));
                }
            }

            return list;
        }

        /// <summary>Height of the rounded 45° crest centre above the channel axis (0 for circular sections).</summary>
        public static float CrestHeight(ChannelSample s)
        {
            if (s.CrestWeight <= 0f) return 0f;
            float rc = CrestRatio * s.RadiusMm;
            return MathF.Sqrt(2f) * (s.RadiusMm - rc) * s.CrestWeight;
        }

        public static ClearanceReport Evaluate(IReadOnlyList<ChannelNetwork> networks)
        {
            var covers = networks.Select(n => (n.Name, Cover: SphereCover(n))).ToList();

            float minWall = float.PositiveInfinity;
            string wallPair = "";
            for (int i = 0; i < covers.Count; i++)
            {
                for (int j = i + 1; j < covers.Count; j++)
                {
                    float d = MinGap(covers[i].Cover, covers[j].Cover);
                    if (d < minWall) { minWall = d; wallPair = $"{covers[i].Name}-{covers[j].Name}"; }
                }
            }

            float minKeep = float.PositiveInfinity;
            string keepPair = "";
            var obstacles = ClearanceObstacles().ToList();
            foreach (var (name, cover) in covers)
            {
                foreach (KeepOut k in obstacles)
                {
                    float d = MinGap(cover, k);
                    if (d < minKeep) { minKeep = d; keepPair = $"{name}-{k.Name}"; }
                }
            }

            float minOuter = float.PositiveInfinity;
            string outerName = "";
            foreach (var (name, cover) in covers)
            {
                foreach (var (c, r) in cover)
                {
                    // Port lead-ins and caps cross their own face on purpose; every other face is checked.
                    if (c.X < 1f || c.X > BoxX - 1f || c.Y < 1f || c.Z > PlateBottomZ) continue;
                    float d = MathF.Min(c.Z - r, BoxY - c.Y - r);
                    if (c.X >= StraightLeadInMm + 1f && c.X <= BoxX - StraightLeadInMm - 1f)
                        d = MathF.Min(d, MathF.Min(c.X - r, BoxX - c.X - r));
                    if (c.Y >= StraightLeadInMm + 1f)
                        d = MathF.Min(d, c.Y - r);
                    if (d < minOuter) { minOuter = d; outerName = name; }
                }
            }

            float minDiameter = 2f * networks.SelectMany(n => n.AllSamples).Min(s => s.RadiusMm);
            return new ClearanceReport(minWall, wallPair, minKeep, keepPair, minOuter, outerName, minDiameter);
        }

        private static float MinGap(List<(Vector3 C, float R)> a, List<(Vector3 C, float R)> b)
        {
            float best = float.PositiveInfinity;
            foreach (var (ca, ra) in a)
            {
                foreach (var (cb, rb) in b)
                {
                    float d = Vector3.Distance(ca, cb) - ra - rb;
                    if (d < best) best = d;
                }
            }

            return best;
        }

        private static float MinGap(List<(Vector3 C, float R)> a, KeepOut k)
        {
            float best = float.PositiveInfinity;
            foreach (var (c, r) in a)
            {
                float dxy = Vector2.Distance(new Vector2(c.X, c.Y), k.Xy) - k.RadiusMm;
                float dz = MathF.Max(MathF.Max(k.ZMin - c.Z, c.Z - k.ZMax), 0f);
                float d = dxy <= 0f && dz <= 0f ? -1f : MathF.Sqrt(MathF.Max(dxy, 0f) * MathF.Max(dxy, 0f) + dz * dz);
                d -= r;
                if (d < best) best = d;
            }

            return best;
        }

        // =====================================================================================================
        // Curve helpers
        // =====================================================================================================

        private static List<ChannelSample> Line(Vector3 a, Vector3 b, float r0, float r1, bool crest)
        {
            float len = Vector3.Distance(a, b);
            int n = Math.Max(2, (int)MathF.Ceiling(len / SampleSpacingMm) + 1);
            Vector3 t = Vector3.Normalize(b - a);
            var list = new List<ChannelSample>(n);
            for (int i = 0; i < n; i++)
            {
                float u = i / (float)(n - 1);
                ChannelSample s = new(Vector3.Lerp(a, b, u), t, r0 + (r1 - r0) * u, 0f);
                list.Add(crest ? s with { CrestWeight = HorizontalWeight(t) } : s);
            }

            return list;
        }

        private static List<ChannelSample> Bore(Vector3 a, Vector3 b, float r) => Line(a, b, r, r, crest: false);

        private static List<ChannelSample> Hermite(
            Vector3 p0, Vector3 t0, Vector3 p1, Vector3 t1, float r0, float r1, bool crest, bool rampIn, bool rampOut)
        {
            // Dense pre-sampling for the arc length, then ~0.5 mm spacing
            const int Dense = 400;
            var pts = new Vector3[Dense + 1];
            var arc = new float[Dense + 1];
            for (int i = 0; i <= Dense; i++)
            {
                pts[i] = HermitePoint(p0, t0, p1, t1, i / (float)Dense);
                if (i > 0) arc[i] = arc[i - 1] + Vector3.Distance(pts[i - 1], pts[i]);
            }

            float length = arc[Dense];
            int n = Math.Max(3, (int)MathF.Ceiling(length / SampleSpacingMm) + 1);
            var list = new List<ChannelSample>(n);
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                float target = length * i / (n - 1);
                while (k < Dense - 1 && arc[k + 1] < target) k++;
                float seg = MathF.Max(arc[k + 1] - arc[k], 1e-6f);
                float u = (k + Math.Clamp((target - arc[k]) / seg, 0f, 1f)) / Dense;
                Vector3 c = HermitePoint(p0, t0, p1, t1, u);
                Vector3 tan = HermiteTangent(p0, t0, p1, t1, u);
                tan = tan.LengthSquared() > 1e-12f ? Vector3.Normalize(tan) : Vector3.Normalize(p1 - p0);
                float w = 0f;
                if (crest)
                {
                    w = HorizontalWeight(tan);
                    if (rampIn) w *= SmoothStep(Math.Clamp(target / CrestRampMm, 0f, 1f));
                    if (rampOut) w *= SmoothStep(Math.Clamp((length - target) / CrestRampMm, 0f, 1f));
                }

                list.Add(new ChannelSample(c, tan, r0 + (r1 - r0) * (target / MathF.Max(length, 1e-6f)), w));
            }

            return list;
        }

        /// <summary>Branch radius profile: trunk radius → branch radius within 25 %, branch → port radius in the last 15 %.</summary>
        private static void ShapeBranchRadius(List<ChannelSample> branch, float rTrunk, float rBranch, float rPort)
        {
            int n = branch.Count;
            for (int i = 0; i < n; i++)
            {
                float f = i / (float)(n - 1);
                float r = rTrunk + (rBranch - rTrunk) * SmoothStep(MathF.Min(1f, f / 0.25f));
                if (f > 0.85f) r = rBranch + (rPort - rBranch) * SmoothStep((f - 0.85f) / 0.15f);
                branch[i] = branch[i] with { RadiusMm = r };
            }
        }

        /// <summary>45° teardrop weight: 1 for horizontal channels, 0 once the axis is >= 45° steep (self-supporting).</summary>
        private static float HorizontalWeight(Vector3 tangent)
            => SmoothStep(Math.Clamp((0.7071f - MathF.Abs(tangent.Z)) / 0.2f, 0f, 1f));

        private static float SmoothStep(float x) => x * x * (3f - 2f * x);

        private static Vector3 HermitePoint(Vector3 p0, Vector3 t0, Vector3 p1, Vector3 t1, float s)
        {
            float s2 = s * s, s3 = s2 * s;
            return (2f * s3 - 3f * s2 + 1f) * p0 + (s3 - 2f * s2 + s) * t0 + (-2f * s3 + 3f * s2) * p1 + (s3 - s2) * t1;
        }

        private static Vector3 HermiteTangent(Vector3 p0, Vector3 t0, Vector3 p1, Vector3 t1, float s)
        {
            float s2 = s * s;
            return (6f * s2 - 6f * s) * p0 + (3f * s2 - 4f * s + 1f) * t0 + (-6f * s2 + 6f * s) * p1 + (3f * s2 - 2f * s) * t1;
        }

        private static void Append(List<ChannelSample> target, List<ChannelSample> next)
        {
            // Skip the duplicated joint sample
            target.AddRange(target.Count > 0 && next.Count > 0 && Vector3.Distance(target[^1].Center, next[0].Center) < 1e-4f
                ? next.Skip(1)
                : next);
        }
    }
}
