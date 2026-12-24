using System;
using System.Collections.Generic;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Project form source #1 — two interpenetrating coral / gill-like channel trees.
    /// <para>The hot tree grows outward from an axial hub, the cold tree grows inward from a peripheral ring. Each tree has
    /// <c>PrimaryCount</c> fronds (search range 3..14, no target count), each frond carries <c>BranchDepth</c> levels of
    /// paired side twigs whose spread breathes along z (<c>SecondaryFreq</c>). Both trees twist helically along z in opposite
    /// senses (<c>TwistDegPerMm</c>, <c>CounterRotation</c>), tips breathe radially (<c>AxialModulation</c>), and
    /// <c>RadialBias</c> moves the meeting radius of the two trees. The sign field is</para>
    /// <c>φ(p) = d_cold_skeleton(p) − d_hot_skeleton(p)</c> (&gt; 0 hot),
    /// so each fluid is the Voronoi region of its own connected skeleton (hub/ring + fronds) and both networks stay connected.
    /// Distances are evaluated in the z-slice (2D) against the two nearest fronds of each tree only (O(BranchDepth) per point).
    /// Immutable after construction → thread-safe. Seeded irregularity only through the explicit seed.
    /// </summary>
    public sealed class VascularCoralField : ITwoFluidFormSource
    {
        public const string Name = "VascularCoral";
        private const float OuterRingRadiusMm = PortManifold.CoreRadiusMm - 2.5f;

        private static readonly TwoFluidParameterSpec[] Specs =
        {
            new("PrimaryCount", 7, 3, 14, "Primary fronds per tree (search range, not a target)."),
            new("BranchDepth", 2, 0, 4, "Levels of paired side twigs per frond."),
            new("SecondaryFreq", 0.08, 0, 0.3, "Axial frequency of the twig spread modulation [rad/mm]."),
            new("TwistDegPerMm", 0.5, -2, 2, "Helical twist of the hot tree [deg/mm]."),
            new("CounterRotation", 1, 0, 1.5, "Cold tree twist = −CounterRotation · hot twist."),
            new("AxialModulation", 0.15, 0, 0.4, "Organic breathing of frond tips / angles along z (relative)."),
            new("RadialBias", 0, -0.5, 0.5, "Shifts the meeting radius of both trees (> 0 = hot reaches further out)."),
            new("HubRadiusMm", 6, 2, 15, "Radius of the hot axial hub [mm]."),
            new("TwigSpreadDeg", 40, 15, 70, "Mean angle between twig and frond [deg]."),
            new("Jitter", 0.3, 0, 1, "Seeded irregularity of angles and lengths.")
        };

        private readonly int _n, _depth;
        private readonly float _secFreq, _twistHot, _twistCold, _axMod, _hubR, _spread, _meetFrac;
        private readonly float[] _hotAngle, _hotLen, _hotPhase, _coldAngle, _coldLen, _coldPhase;

        public VascularCoralField(int seed, int primaryCount, int branchDepth, float secondaryFreq, float twistDegPerMm,
            float counterRotation, float axialModulation, float radialBias, float hubRadiusMm, float twigSpreadDeg, float jitter)
        {
            foreach (float f in new[] { secondaryFreq, twistDegPerMm, counterRotation, axialModulation, radialBias, hubRadiusMm, twigSpreadDeg, jitter })
                if (!float.IsFinite(f)) throw new ArgumentException("Parameters must be finite.");
            _n = Math.Clamp(primaryCount, 3, 14);
            _depth = Math.Clamp(branchDepth, 0, 4);
            _secFreq = secondaryFreq;
            _twistHot = twistDegPerMm * MathF.PI / 180f;
            _twistCold = -counterRotation * _twistHot;
            _axMod = Math.Clamp(axialModulation, 0f, 0.4f);
            _hubR = Math.Clamp(hubRadiusMm, 2f, 15f);
            _spread = Math.Clamp(twigSpreadDeg, 15f, 70f) * MathF.PI / 180f;
            _meetFrac = 0.5f + 0.3f * Math.Clamp(radialBias, -0.5f, 0.5f); // fraction of the ring radius where the trees meet
            float j = Math.Clamp(jitter, 0f, 1f);

            var rng = new SealNoseRandom(seed, 0x434F52414CUL);
            float sector = 2f * MathF.PI / _n;
            _hotAngle = new float[_n]; _hotLen = new float[_n]; _hotPhase = new float[_n];
            _coldAngle = new float[_n]; _coldLen = new float[_n]; _coldPhase = new float[_n];
            for (int i = 0; i < _n; i++)
            {
                _hotAngle[i] = i * sector + 0.25f * j * sector * rng.NextSigned();
                _hotLen[i] = 1f - 0.2f * j * rng.NextFloat();
                _hotPhase[i] = 2f * MathF.PI * rng.NextFloat();
                _coldAngle[i] = (i + 0.5f) * sector + 0.25f * j * sector * rng.NextSigned();
                _coldLen[i] = 1f - 0.2f * j * rng.NextFloat();
                _coldPhase[i] = 2f * MathF.PI * rng.NextFloat();
            }
        }

        public static IReadOnlyList<TwoFluidParameterSpec> Describe() => Array.AsReadOnly(Specs);

        public static VascularCoralField FromParameters(IReadOnlyDictionary<string, double>? parameters, int seed)
        {
            Dictionary<string, double> v = TwoFluidParameters.Resolve(Specs, parameters);
            return new VascularCoralField(seed, (int)Math.Round(v["PrimaryCount"]), (int)Math.Round(v["BranchDepth"]),
                (float)v["SecondaryFreq"], (float)v["TwistDegPerMm"], (float)v["CounterRotation"], (float)v["AxialModulation"],
                (float)v["RadialBias"], (float)v["HubRadiusMm"], (float)v["TwigSpreadDeg"], (float)v["Jitter"]);
        }

        public string SourceName => Name;
        public IReadOnlyList<TwoFluidParameterSpec> DescribeParameters() => Array.AsReadOnly(Specs);

        public float Evaluate(Vector3 p)
        {
            float r = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
            float th = MathF.Atan2(p.Y, p.X);
            float z = p.Z;
            float wobble = 0.5f * _axMod * MathF.Sin(2f * MathF.PI * z / 60f);
            float meet = _meetFrac * OuterRingRadiusMm;

            // hot: hub + fronds growing outward from the hub towards (and past) the meeting radius
            float dHot = r - _hubR;
            dHot = MathF.Min(dHot, TreeDistance(r, th - _twistHot * z - wobble, z, _hotAngle, _hotLen, _hotPhase,
                rootR: _hubR, tipR: meet + 0.35f * (OuterRingRadiusMm - meet), outward: true));

            // cold: peripheral ring + fronds growing inward from the ring towards (and past) the meeting radius
            float dCold = OuterRingRadiusMm - r;
            dCold = MathF.Min(dCold, TreeDistance(r, th - _twistCold * z + wobble, z, _coldAngle, _coldLen, _coldPhase,
                rootR: OuterRingRadiusMm, tipR: meet - 0.45f * (meet - _hubR), outward: false));

            return dCold - dHot;
        }

        /// <summary>2D distance in the slice to the two angularly nearest fronds (with twigs) of one tree.</summary>
        private float TreeDistance(float r, float theta, float z, float[] angles, float[] lens, float[] phases, float rootR, float tipR, bool outward)
        {
            float sector = 2f * MathF.PI / _n;
            float a0 = angles[0];
            float rel = Wrap(theta - a0);
            int i0 = (int)MathF.Floor(rel / sector);
            float best = float.MaxValue;
            for (int k = -1; k <= 2; k++)
            {
                int i = ((i0 + k) % _n + _n) % _n;
                // local frame: frond along +u
                float d = Wrap(theta - angles[i]);
                if (MathF.Abs(d) > 1.6f * sector) continue;
                float u = r * MathF.Cos(d), v = r * MathF.Sin(d);
                float breath = 1f + _axMod * MathF.Sin(2f * MathF.PI * z / 45f + phases[i]);
                float tip = rootR + (tipR - rootR) * lens[i] * breath;
                float lo = MathF.Min(rootR, tip), hi = MathF.Max(rootR, tip);
                best = MathF.Min(best, Segment2(u, v, lo, 0f, hi, 0f));

                // paired side twigs at BranchDepth levels along the frond, angled away from the root
                float spread = _spread * (1f + 0.5f * MathF.Sin(_secFreq * z + phases[i]));
                float dir = outward ? 1f : -1f;
                for (int level = 1; level <= _depth; level++)
                {
                    float t = level / (_depth + 1f);
                    float bu = rootR + (tip - rootR) * t;
                    float halfGap = 0.5f * sector * MathF.Max(bu, 1f);         // arc to the sector midline at this radius
                    float len = MathF.Min(0.8f * halfGap / MathF.Max(MathF.Sin(spread), 0.2f), 0.6f * MathF.Abs(tip - rootR) / level);
                    float cu = bu + dir * len * MathF.Cos(spread), cv = len * MathF.Sin(spread);
                    best = MathF.Min(best, Segment2(u, v, bu, 0f, cu, cv));
                    best = MathF.Min(best, Segment2(u, v, bu, 0f, cu, -cv));
                }
            }
            return best;
        }

        private static float Wrap(float a)
        {
            const float twoPi = 2f * MathF.PI;
            a %= twoPi;
            if (a > MathF.PI) a -= twoPi;
            else if (a < -MathF.PI) a += twoPi;
            return a;
        }

        private static float Segment2(float px, float py, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax, dy = by - ay;
            float l2 = dx * dx + dy * dy;
            float t = l2 > 1e-12f ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0f, 1f) : 0f;
            float ex = px - ax - t * dx, ey = py - ay - t * dy;
            return MathF.Sqrt(ex * ex + ey * ey);
        }
    }
}
