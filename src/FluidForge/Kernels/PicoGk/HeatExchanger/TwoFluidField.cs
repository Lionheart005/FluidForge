using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Core;
using PicoGK;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>Sign selects fluid (&gt; 0 hot, &lt; 0 cold); zero level set is the separator wall centre. Need not be an exact SDF.</summary>
    public interface ITwoFluidField { float Evaluate(Vector3 p); }

    /// <summary>
    /// Marker: the field values are already approximate signed distances in mm (|∇φ| ≈ 1 near the separator), so
    /// consumers must NOT divide by |∇φ| again (B1: double normalisation).
    /// </summary>
    public interface INormalizedTwoFluidField : ITwoFluidField { }

    /// <summary>
    /// Single source of truth for converting a sign field into an approximate signed distance [mm]. Used by
    /// <see cref="TwoFluidFieldBuilder"/>, <see cref="TwoFluidScreeningSolver"/>, <see cref="BlendField"/> and
    /// <see cref="NormalizedTwoFluidField"/>, so a field is normalised exactly once.
    /// </summary>
    public static class TwoFluidFieldNormalization
    {
        /// <summary>
        /// True if <paramref name="field"/> already yields signed distances in mm. Recognised: the
        /// <see cref="INormalizedTwoFluidField"/> marker, normalising <see cref="BlendField"/>s (or blends of two normalised
        /// inputs) and <see cref="BiasField"/>s over a normalised field. Non-isometric wrappers (<see cref="WarpField"/>,
        /// <see cref="ScaleField"/>, <see cref="ModulateField"/>, …) deliberately reset the state to false, since they break the
        /// distance metric; set <see cref="TwoFluidFieldSpec.FieldIsDistanceNormalized"/> = true to override. This walks the
        /// operator tree — evaluate it once per field, never per sample.
        /// </summary>
        public static bool IsNormalized(ITwoFluidField? field) => field switch
        {
            null => false,
            INormalizedTwoFluidField => true,
            BlendField b => b.IsNormalizing || (IsNormalized(b.A) && IsNormalized(b.B)),
            BiasField b => IsNormalized(b.Inner),
            _ => false
        };

        /// <summary>Central-difference gradient magnitude (NaN/∞ → 0).</summary>
        public static float GradientMagnitude(ITwoFluidField f, Vector3 p, float h)
        {
            float gx = f.Evaluate(p + new Vector3(h, 0, 0)) - f.Evaluate(p - new Vector3(h, 0, 0));
            float gy = f.Evaluate(p + new Vector3(0, h, 0)) - f.Evaluate(p - new Vector3(0, h, 0));
            float gz = f.Evaluate(p + new Vector3(0, 0, h)) - f.Evaluate(p - new Vector3(0, 0, h));
            float g = MathF.Sqrt(gx * gx + gy * gy + gz * gz) / (2f * h);
            return float.IsFinite(g) ? g : 0f;
        }

        /// <summary>
        /// Approximate signed distance [mm]. Normalised fields are returned unchanged (no gradient probes). Otherwise
        /// <c>d = φ / sqrt(|∇φ|² + g_min²)</c> (kink-free regularisation), optionally saturated smoothly with
        /// <c>s·tanh(d/s)</c> (<paramref name="saturationMm"/> &gt; 0) and clamped to ±<paramref name="plateauClampMm"/>
        /// where <c>|∇φ| &lt; g_min</c>. Non-finite φ → 0 (wall centre, i.e. solid).
        /// </summary>
        public static float EvaluateSignedDistance(ITwoFluidField field, Vector3 p, float probeStepMm, float minGradient, float saturationMm = 0f, float? plateauClampMm = null)
        {
            if (IsNormalized(field))
            {
                float phi = field.Evaluate(p);
                return float.IsFinite(phi) ? phi : 0f;
            }
            return DivideByGradient(field, p, probeStepMm, minGradient, saturationMm, plateauClampMm);
        }

        /// <summary>
        /// Gradient path of <see cref="EvaluateSignedDistance"/> WITHOUT the <see cref="IsNormalized"/> tree walk — for hot
        /// loops that cached the normalisation state once (callers must ensure the field is not normalised).
        /// </summary>
        public static float DivideByGradient(ITwoFluidField field, Vector3 p, float probeStepMm, float minGradient, float saturationMm = 0f, float? plateauClampMm = null)
        {
            float phi = field.Evaluate(p);
            if (!float.IsFinite(phi)) return 0f;
            float g = GradientMagnitude(field, p, probeStepMm);
            float d = phi / MathF.Sqrt(g * g + minGradient * minGradient);
            if (saturationMm > 0f) d = Saturate(d, saturationMm);
            if (plateauClampMm.HasValue && g < minGradient)
                d = Math.Clamp(d, -plateauClampMm.Value, plateauClampMm.Value);
            return d;
        }

        /// <summary>Smooth saturation <c>s·tanh(d/s)</c> (identity for s ≤ 0).</summary>
        public static float Saturate(float d, float saturationMm) => saturationMm > 0f ? saturationMm * MathF.Tanh(d / saturationMm) : d;
    }

    /// <summary>Wraps a delegate as <see cref="ITwoFluidField"/>.</summary>
    public sealed class DelegateTwoFluidField(Func<Vector3, float> eval) : ITwoFluidField
    {
        private readonly Func<Vector3, float> _eval = eval ?? throw new ArgumentNullException(nameof(eval));
        public float Evaluate(Vector3 p) => _eval(p);
    }

    /// <summary>Shape of a serialisable port region.</summary>
    public enum PortRegionKind { All, Box, Cylinder, PlaneDisc, HalfSpace }

    /// <summary>Serialises a <see cref="Vector3"/> as a JSON array [x, y, z].</summary>
    public sealed class Vector3ArrayJsonConverter : JsonConverter<Vector3>
    {
        public override Vector3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Vector3 must be a JSON array [x, y, z].");
            var v = new float[3];
            for (int i = 0; i < 3; i++)
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.Number) throw new JsonException("Vector3 needs three numbers.");
                v[i] = reader.GetSingle();
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Vector3 needs exactly three numbers.");
            return new Vector3(v[0], v[1], v[2]);
        }

        public override void Write(Utf8JsonWriter writer, Vector3 value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.X);
            writer.WriteNumberValue(value.Y);
            writer.WriteNumberValue(value.Z);
            writer.WriteEndArray();
        }
    }

    /// <summary>
    /// Serialisable (System.Text.Json) port region. <see cref="Origin"/> is the box minimum / cylinder centre / disc or plane
    /// point; <see cref="Axis"/> the box maximum / cylinder axis / disc or plane normal. <see cref="CustomRegion"/> is a
    /// non-serialised escape hatch that replaces the shape test when set.
    /// </summary>
    public sealed record PortRegionSpec
    {
        public PortRegionKind Kind { get; init; } = PortRegionKind.All;
        [JsonConverter(typeof(Vector3ArrayJsonConverter))] public Vector3 Origin { get; init; }
        [JsonConverter(typeof(Vector3ArrayJsonConverter))] public Vector3 Axis { get; init; }
        public float RadiusMm { get; init; }
        public float HalfLengthMm { get; init; }
        public float ThicknessMm { get; init; }
        [JsonIgnore] public Func<Vector3, bool>? CustomRegion { get; init; }

        public static PortRegionSpec All() => new() { Kind = PortRegionKind.All };

        public static PortRegionSpec Box(Vector3 min, Vector3 max)
            => new() { Kind = PortRegionKind.Box, Origin = Vector3.Min(min, max), Axis = Vector3.Max(min, max) };

        public static PortRegionSpec Cylinder(Vector3 origin, Vector3 axis, float radiusMm, float halfLengthMm)
            => new() { Kind = PortRegionKind.Cylinder, Origin = origin, Axis = Unit(axis, nameof(axis)), RadiusMm = Positive(radiusMm, nameof(radiusMm)), HalfLengthMm = Positive(halfLengthMm, nameof(halfLengthMm)) };

        public static PortRegionSpec PlaneDisc(Vector3 point, Vector3 normal, float radiusMm, float thicknessMm)
            => new() { Kind = PortRegionKind.PlaneDisc, Origin = point, Axis = Unit(normal, nameof(normal)), RadiusMm = Positive(radiusMm, nameof(radiusMm)), ThicknessMm = Positive(thicknessMm, nameof(thicknessMm)) };

        /// <summary>All points on the side the normal points to (dot(p − point, normal) ≥ 0).</summary>
        public static PortRegionSpec HalfSpace(Vector3 point, Vector3 normal)
            => new() { Kind = PortRegionKind.HalfSpace, Origin = point, Axis = Unit(normal, nameof(normal)) };

        public bool Contains(Vector3 p)
        {
            if (CustomRegion != null) return CustomRegion(p);
            switch (Kind)
            {
                case PortRegionKind.All:
                    return true;
                case PortRegionKind.Box:
                    return p.X >= Origin.X && p.Y >= Origin.Y && p.Z >= Origin.Z && p.X <= Axis.X && p.Y <= Axis.Y && p.Z <= Axis.Z;
                case PortRegionKind.Cylinder:
                {
                    Vector3 a = SafeUnit(Axis), v = p - Origin;
                    float t = Vector3.Dot(v, a);
                    return MathF.Abs(t) <= HalfLengthMm && (v - t * a).Length() <= RadiusMm;
                }
                case PortRegionKind.PlaneDisc:
                {
                    Vector3 n = SafeUnit(Axis), v = p - Origin;
                    float t = Vector3.Dot(v, n);
                    return MathF.Abs(t) <= 0.5f * ThicknessMm && (v - t * n).Length() <= RadiusMm;
                }
                case PortRegionKind.HalfSpace:
                    return Vector3.Dot(p - Origin, SafeUnit(Axis)) >= 0f;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Approximate signed distance to the region (&lt; 0 inside). <see cref="CustomRegion"/> is not considered
        /// (callers fall back to <see cref="Contains"/>). <c>All</c> returns −1e6.
        /// </summary>
        public float SignedDistance(Vector3 p)
        {
            switch (Kind)
            {
                case PortRegionKind.All:
                    return -1e6f;
                case PortRegionKind.Box:
                {
                    Vector3 c = 0.5f * (Origin + Axis), h = 0.5f * (Axis - Origin);
                    Vector3 q = Vector3.Abs(p - c) - h;
                    float outside = Vector3.Max(q, Vector3.Zero).Length();
                    float inside = MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
                    return outside + inside;
                }
                case PortRegionKind.Cylinder:
                {
                    Vector3 a = SafeUnit(Axis), v = p - Origin;
                    float t = Vector3.Dot(v, a);
                    return MathF.Max((v - t * a).Length() - RadiusMm, MathF.Abs(t) - HalfLengthMm);
                }
                case PortRegionKind.PlaneDisc:
                {
                    Vector3 n = SafeUnit(Axis), v = p - Origin;
                    float t = Vector3.Dot(v, n);
                    return MathF.Max((v - t * n).Length() - RadiusMm, MathF.Abs(t) - 0.5f * ThicknessMm);
                }
                case PortRegionKind.HalfSpace:
                    return -Vector3.Dot(p - Origin, SafeUnit(Axis));
                default:
                    return 1e6f;
            }
        }

        /// <summary>Checks kind, finite coordinates, positive sizes and non-zero axes.</summary>
        public void Validate()
        {
            if (!Enum.IsDefined(Kind)) throw new ArgumentException($"Invalid PortRegionKind {(int)Kind}.");
            if (!Finite(Origin) || !Finite(Axis)) throw new ArgumentException("PortRegionSpec coordinates must be finite.");
            switch (Kind)
            {
                case PortRegionKind.Cylinder:
                    if (!(Axis.LengthSquared() > 1e-12f)) throw new ArgumentException("Cylinder axis must be non-zero.");
                    if (!(RadiusMm > 0f) || !float.IsFinite(RadiusMm)) throw new ArgumentException("Cylinder RadiusMm must be finite and > 0.");
                    if (!(HalfLengthMm > 0f) || !float.IsFinite(HalfLengthMm)) throw new ArgumentException("Cylinder HalfLengthMm must be finite and > 0.");
                    break;
                case PortRegionKind.PlaneDisc:
                    if (!(Axis.LengthSquared() > 1e-12f)) throw new ArgumentException("PlaneDisc normal must be non-zero.");
                    if (!(RadiusMm > 0f) || !float.IsFinite(RadiusMm)) throw new ArgumentException("PlaneDisc RadiusMm must be finite and > 0.");
                    if (!(ThicknessMm > 0f) || !float.IsFinite(ThicknessMm)) throw new ArgumentException("PlaneDisc ThicknessMm must be finite and > 0.");
                    break;
                case PortRegionKind.HalfSpace:
                    if (!(Axis.LengthSquared() > 1e-12f)) throw new ArgumentException("HalfSpace normal must be non-zero.");
                    break;
            }
        }

        private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static Vector3 SafeUnit(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.Zero;

        private static Vector3 Unit(Vector3 v, string name)
            => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : throw new ArgumentException("Direction must be non-zero.", name);

        private static float Positive(float v, string name)
            => v > 0f && float.IsFinite(v) ? v : throw new ArgumentException("Value must be finite and > 0.", name);
    }

    /// <summary>
    /// A port of one fluid ("hot" / "cold") with role "inlet" / "outlet" anywhere on the domain boundary.
    /// <see cref="Outward"/> is the outward port normal (normalised).
    /// </summary>
    public sealed record TwoFluidPort(
        string Fluid,
        string Role,
        Vector3 Outward,
        PortRegionSpec RegionSpec,
        [property: JsonIgnore] Func<Vector3, bool>? CustomRegion = null)
    {
        public const string Hot = "hot";
        public const string Cold = "cold";
        public const string Inlet = "inlet";
        public const string Outlet = "outlet";

        /// <summary>Convenience constructor of the plan signature (region delegate + outward normal).</summary>
        public TwoFluidPort(string fluid, string role, Func<Vector3, bool> region, Vector3 outward)
            : this(fluid, role, outward, PortRegionSpec.All(), region ?? throw new ArgumentNullException(nameof(region))) { }

        /// <summary>JSON deserialisation entry (properties are set through their init accessors).</summary>
        [JsonConstructor]
        private TwoFluidPort() : this(Hot, Inlet, Vector3.Zero, PortRegionSpec.All()) { }

        [JsonConverter(typeof(Vector3ArrayJsonConverter))]
        public Vector3 Outward { get; init; } = Outward.LengthSquared() > 1e-12f ? Vector3.Normalize(Outward) : Vector3.Zero;

        private Vector3 OutwardUnit => Outward.LengthSquared() > 1e-12f ? Vector3.Normalize(Outward) : Vector3.Zero;

        public bool Contains(Vector3 p) => CustomRegion != null ? CustomRegion(p) : RegionSpec.Contains(p);

        /// <summary>
        /// True when triangle <paramref name="t"/> is a port face: normal towards <see cref="Outward"/> (dot &gt; 0.55), centroid
        /// on the domain boundary (|domainSdf| ≤ max(1 voxel, 0.25 mm)) and inside the region. Works on planar, oblique and curved
        /// boundaries alike.
        /// </summary>
        public bool MatchesTriangle(StlTriangle t, Func<Vector3, float> domainSdf, float voxelMm)
        {
            ArgumentNullException.ThrowIfNull(domainSdf);
            Vector3 n = t.Normal;
            Vector3 outward = OutwardUnit; // robust against `with { Outward = … }` (init accessor does not normalise)
            if (n == Vector3.Zero || outward == Vector3.Zero) return false;
            if (Vector3.Dot(n, outward) <= 0.55f) return false;
            Vector3 mid = (t.A + t.B + t.C) / 3f;
            if (MathF.Abs(domainSdf(mid)) > MathF.Max(1.0f * voxelMm, 0.25f)) return false;
            return Contains(mid);
        }

        public bool IsInlet => string.Equals(Role, Inlet, StringComparison.Ordinal);
        public bool IsOutlet => string.Equals(Role, Outlet, StringComparison.Ordinal);
    }

    /// <summary>
    /// Arbitrary two-fluid geometry: build space <see cref="DomainSdf"/> (&lt; 0 inside, clipped to the bounds), sign field
    /// <see cref="Field"/>, local separator wall thickness and any number of ports anywhere on the boundary.
    /// </summary>
    public sealed record TwoFluidFieldSpec(
        Func<Vector3, float> DomainSdf,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        ITwoFluidField Field,
        Func<Vector3, float> WallThicknessMm,
        IReadOnlyList<TwoFluidPort> Ports)
    {
        /// <summary>Closed outer skin inside the domain boundary (opened at the ports of each fluid); 0 = no extra skin.</summary>
        public float OuterShellThicknessMm { get; init; } = 0f;
        /// <summary>Gradient magnitude below which the stable plateau fallback is used (no division by ~0).</summary>
        public float MinGradientMagnitude { get; init; } = 0.05f;
        /// <summary>Central-difference step [mm]; 0 = auto (0.5 × voxel size).</summary>
        public float GradientProbeStepMm { get; init; } = 0f;
        /// <summary>Converts fluid bodies without inlet AND outlet into solid (reported in the diagnostics).</summary>
        public bool FillTrappedFluid { get; init; } = true;
        public Vector3 BuildDirection { get; init; } = Vector3.UnitZ;
        /// <summary>Lower clamp of <see cref="WallThicknessMm"/> (protects against ≤ 0 values).</summary>
        public float MinWallFloorMm { get; init; } = 0.1f;
        /// <summary>Declares that <see cref="Field"/> already yields signed distances in mm (skip the gradient division).</summary>
        public bool FieldIsDistanceNormalized { get; init; } = false;
        /// <summary>True if the field must not be divided by |∇φ| again (explicit flag or detected marker).</summary>
        public bool IsFieldNormalized => FieldIsDistanceNormalized || TwoFluidFieldNormalization.IsNormalized(Field);

        public void Validate()
        {
            if (DomainSdf == null) throw new ArgumentException("DomainSdf must not be null.", nameof(DomainSdf));
            if (Field == null) throw new ArgumentException("Field must not be null.", nameof(Field));
            if (WallThicknessMm == null) throw new ArgumentException("WallThicknessMm must not be null.", nameof(WallThicknessMm));
            if (Ports == null) throw new ArgumentException("Ports must not be null.", nameof(Ports));
            if (!Finite(BoundsMin) || !Finite(BoundsMax)) throw new ArgumentException("Bounds must be finite.");
            Vector3 size = BoundsMax - BoundsMin;
            if (!(size.X > 0f && size.Y > 0f && size.Z > 0f)) throw new ArgumentException("BoundsMax must exceed BoundsMin on every axis.");
            if (!(OuterShellThicknessMm >= 0f) || !float.IsFinite(OuterShellThicknessMm)) throw new ArgumentException("OuterShellThicknessMm must be finite and >= 0.");
            if (!(MinGradientMagnitude > 0f) || !float.IsFinite(MinGradientMagnitude)) throw new ArgumentException("MinGradientMagnitude must be finite and > 0.");
            if (!(GradientProbeStepMm >= 0f) || !float.IsFinite(GradientProbeStepMm)) throw new ArgumentException("GradientProbeStepMm must be finite and >= 0.");
            if (!(MinWallFloorMm > 0f) || !float.IsFinite(MinWallFloorMm)) throw new ArgumentException("MinWallFloorMm must be finite and > 0.");
            if (!(BuildDirection.LengthSquared() > 1e-12f) || !Finite(BuildDirection)) throw new ArgumentException("BuildDirection must be non-zero.");
            foreach (TwoFluidPort port in Ports)
            {
                if (port == null) throw new ArgumentException("Ports must not contain null.");
                if (port.Fluid is not (TwoFluidPort.Hot or TwoFluidPort.Cold)) throw new ArgumentException($"Port fluid '{port.Fluid}' must be \"hot\" or \"cold\".");
                if (port.Role is not (TwoFluidPort.Inlet or TwoFluidPort.Outlet)) throw new ArgumentException($"Port role '{port.Role}' must be \"inlet\" or \"outlet\".");
                if (port.Outward == Vector3.Zero) throw new ArgumentException("Port Outward must be non-zero.");
                if (port.RegionSpec == null) throw new ArgumentException("Port RegionSpec must not be null.");
                port.RegionSpec.Validate();
            }
            foreach (string fluid in new[] { TwoFluidPort.Hot, TwoFluidPort.Cold })
            {
                if (!Ports.Any(p => p.Fluid == fluid && p.IsInlet)) throw new ArgumentException($"Fluid '{fluid}' needs at least one inlet port.");
                if (!Ports.Any(p => p.Fluid == fluid && p.IsOutlet)) throw new ArgumentException($"Fluid '{fluid}' needs at least one outlet port.");
            }
        }

        private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    /// <summary>Reported (never hidden) side effects of <see cref="TwoFluidFieldBuilder.BuildFromField"/>.</summary>
    public sealed record TwoFluidBuildDiagnostics(
        float HotTrappedSolidifiedMm3,
        float ColdTrappedSolidifiedMm3,
        float LowGradientSampleFraction,
        float OuterShellThicknessMm)
    {
        public float DomainVolumeMm3 { get; init; }
        public float SampledMinWallMm { get; init; }
        public long FieldSampleCount { get; init; }
    }

    /// <summary>
    /// Builds a <see cref="HeatExchangerGeometry"/> (hot / cold fluid + solid separator) from an arbitrary
    /// <see cref="ITwoFluidField"/>. The field is normalised by its central-difference gradient, d = φ / sqrt(|∇φ|² + g_min²) (skipped for already normalised fields, see <see cref="TwoFluidFieldNormalization"/>),
    /// so the separator {|d| ≤ t(p)/2} has the true local thickness t(p); solid = domain − hot − cold (exact complement).
    /// Must run inside an active PicoGK <c>Library.Go</c> scope.
    /// </summary>
    public static class TwoFluidFieldBuilder
    {
        public const string NominalDescription = "TwoFluidField";
        private const int WallSampleGrid = 16;

        public static HeatExchangerGeometry BuildFromField(TwoFluidFieldSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            spec.Validate();

            float vox = Library.fVoxelSizeMM;
            float h = spec.GradientProbeStepMm > 0f ? spec.GradientProbeStepMm : 0.5f * vox;
            float gMin = spec.MinGradientMagnitude;
            float floor = spec.MinWallFloorMm;
            float shell = spec.OuterShellThicknessMm;
            Vector3 bmin = spec.BoundsMin, bmax = spec.BoundsMax;
            Func<Vector3, float> userDomain = spec.DomainSdf;
            Func<Vector3, float> domainSdf = p => MathF.Max(userDomain(p), HeatExchangerGeometryOps.BoxSdf(p, bmin, bmax));
            ITwoFluidField field = spec.Field;

            float Gradient(Vector3 p) => TwoFluidFieldNormalization.GradientMagnitude(field, p, h);

            bool alreadyNormalized = spec.IsFieldNormalized;
            float plateauClampMm = 4f * MathF.Max(vox, h);
            float SignedDistance(Vector3 p)
            {
                // B1: an already distance-normalised field is used as is (never divided by |∇ψ| a second time)
                if (alreadyNormalized)
                {
                    float phi = field.Evaluate(p);
                    return float.IsFinite(phi) ? phi : 0f; // undefined field → wall centre (solid)
                }
                return TwoFluidFieldNormalization.DivideByGradient(field, p, h, gMin, 0f, plateauClampMm);
            }

            float HalfWall(Vector3 p)
            {
                float w = spec.WallThicknessMm(p);
                return 0.5f * (float.IsFinite(w) ? MathF.Max(floor, w) : floor);
            }

            TwoFluidPort[] hotPorts = spec.Ports.Where(p => p.Fluid == TwoFluidPort.Hot).ToArray();
            TwoFluidPort[] coldPorts = spec.Ports.Where(p => p.Fluid == TwoFluidPort.Cold).ToArray();

            // projection onto the nearest boundary point (domainSdf == 0) via the finite-difference gradient of the domain SDF
            float hd = 0.5f * vox;
            Vector3 ProjectToBoundary(Vector3 p, float dDom)
            {
                Vector3 g = new(
                    domainSdf(p + new Vector3(hd, 0, 0)) - domainSdf(p - new Vector3(hd, 0, 0)),
                    domainSdf(p + new Vector3(0, hd, 0)) - domainSdf(p - new Vector3(0, hd, 0)),
                    domainSdf(p + new Vector3(0, 0, hd)) - domainSdf(p - new Vector3(0, 0, hd)));
                g /= 2f * hd;
                float len = g.Length();
                return len > 1e-4f && float.IsFinite(len) ? p - dDom * g / len : p;
            }

            // inner limit per fluid: closed skin of thickness `shell` except inside its own port regions near the boundary
            // (tested at p and at its boundary projection, so thin PlaneDisc regions still open the whole skin depth)
            Func<Vector3, float> Inner(TwoFluidPort[] ports) => p =>
            {
                float dDom = domainSdf(p);
                if (!(shell > 0f)) return dDom;
                if (MathF.Abs(dDom) <= 2f * shell)
                {
                    Vector3? proj = null;
                    foreach (TwoFluidPort port in ports)
                    {
                        if (port.Contains(p)) return dDom;
                        proj ??= ProjectToBoundary(p, dDom);
                        if (port.Contains(proj.Value)) return dDom;
                    }
                }
                return dDom + shell;
            };
            Func<Vector3, float> hotInner = Inner(hotPorts), coldInner = Inner(coldPorts);

            Voxels domain = HeatExchangerGeometryOps.RenderSdf(domainSdf, bmin, bmax);
            domain.CalculateProperties(out float domainVolume, out _);
            if (domain.bIsEmpty() || !(domainVolume > 0f))
            {
                domain.Dispose();
                throw new ArgumentException("DomainSdf yields an empty build space inside the bounds.", nameof(spec));
            }

            Voxels hot = HeatExchangerGeometryOps.RenderSdf(p => MathF.Max(hotInner(p), HalfWall(p) - SignedDistance(p)), bmin, bmax);
            Voxels cold = HeatExchangerGeometryOps.RenderSdf(p => MathF.Max(coldInner(p), SignedDistance(p) + HalfWall(p)), bmin, bmax);
            hot.BoolIntersect(domain);
            cold.BoolIntersect(domain);

            Voxels solid = domain.voxBoolSubtract(hot);
            solid.BoolSubtract(cold);
            domain.Dispose();

            float minWall = SampleMinWall(spec, domainSdf, floor);
            if (shell > 0f) minWall = MathF.Min(minWall, shell);

            Vector3 build = Vector3.Normalize(spec.BuildDirection);
            Vector3 flow = -hotPorts.First(p => p.IsInlet).Outward;
            if (MathF.Abs(Vector3.Dot(flow, build)) > 0.99f)
            {
                // dummy axis for FinEnvelopeSpec only — the explicit ports define the real inlets / outlets
                Vector3 c = Vector3.Cross(build, MathF.Abs(build.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY);
                flow = Vector3.Normalize(c);
            }
            Vector3 size = bmax - bmin;
            float minExtent = MathF.Min(size.X, MathF.Min(size.Y, size.Z));
            FinEnvelopeSpec env = FinEnvelopeSpec.Custom(
                domainSdf, bmin, bmax,
                baseplateThicknessMm: MathF.Min(1f, 0.25f * minExtent),
                buildDirection: build,
                flowDirection: flow);

            var hotDomain = new FluidDomain(TwoFluidPort.Hot, hot, env.InletFace, env.OutletFace) { ExplicitPorts = hotPorts };
            var coldDomain = new FluidDomain(TwoFluidPort.Cold, cold, env.InletFace, env.OutletFace) { ExplicitPorts = coldPorts };

            float hotTrapped = 0f, coldTrapped = 0f;
            if (spec.FillTrappedFluid)
            {
                hotTrapped = HeatExchangerGeometryOps.FillDisconnectedFluid(env, solid, hotDomain);
                coldTrapped = HeatExchangerGeometryOps.FillDisconnectedFluid(env, solid, coldDomain);
            }

            // normalised (possibly tanh-saturated) fields have flat channel centres by design → no plateau fallback, report 0
            (long n, long flat) = alreadyNormalized ? (0L, 0L) : SampleLowGradient(spec, domainSdf, Gradient, gMin);
            var diagnostics = new TwoFluidBuildDiagnostics(
                hotTrapped, coldTrapped, n > 0 ? (float)flat / n : 0f, shell)
            {
                DomainVolumeMm3 = domainVolume,
                SampledMinWallMm = minWall,
                FieldSampleCount = n
            };

            // min gap is not known analytically for an arbitrary field: NaN defers it to the voxel gap gate of the assembler
            var nominal = new FinNominalMetrics(minWall, float.NaN, NominalDescription);
            return new HeatExchangerGeometry(env, solid, new[] { hotDomain, coldDomain }, nominal, hasHeatedBase: false)
            {
                FlowRegionVolumeMm3 = domainVolume,
                WallProbeDepthMm = MathF.Max(4f, shell + 2f * vox),
                FieldDiagnostics = diagnostics
            };
        }

        /// <summary>
        /// Deterministic share of low-gradient (plateau / saddle) points over the same 16³ grid as <see cref="SampleMinWall"/>,
        /// counted only inside the domain (no shared counters in the voxelisation callback).
        /// </summary>
        private static (long Samples, long Flat) SampleLowGradient(
            TwoFluidFieldSpec spec, Func<Vector3, float> domainSdf, Func<Vector3, float> gradient, float gMin)
        {
            long n = 0, flat = 0;
            Vector3 size = spec.BoundsMax - spec.BoundsMin;
            for (int k = 0; k < WallSampleGrid; k++)
            for (int j = 0; j < WallSampleGrid; j++)
            for (int i = 0; i < WallSampleGrid; i++)
            {
                Vector3 p = spec.BoundsMin + size * new Vector3((i + 0.5f) / WallSampleGrid, (j + 0.5f) / WallSampleGrid, (k + 0.5f) / WallSampleGrid);
                if (!(domainSdf(p) < 0f)) continue;
                n++;
                float g = gradient(p);
                if (!(g >= gMin) || !float.IsFinite(g)) flat++;
            }
            return (n, flat);
        }

        /// <summary>Deterministic minimum of the clamped wall thickness over a regular grid of points inside the domain.</summary>
        private static float SampleMinWall(TwoFluidFieldSpec spec, Func<Vector3, float> domainSdf, float floor)
        {
            float min = float.PositiveInfinity, minAll = float.PositiveInfinity;
            Vector3 size = spec.BoundsMax - spec.BoundsMin;
            for (int k = 0; k < WallSampleGrid; k++)
            for (int j = 0; j < WallSampleGrid; j++)
            for (int i = 0; i < WallSampleGrid; i++)
            {
                Vector3 p = spec.BoundsMin + size * new Vector3((i + 0.5f) / WallSampleGrid, (j + 0.5f) / WallSampleGrid, (k + 0.5f) / WallSampleGrid);
                float w = spec.WallThicknessMm(p);
                w = float.IsFinite(w) ? MathF.Max(floor, w) : floor;
                minAll = MathF.Min(minAll, w);
                if (domainSdf(p) < 0f) min = MathF.Min(min, w);
            }
            return float.IsFinite(min) ? min : minAll;
        }
    }
}
