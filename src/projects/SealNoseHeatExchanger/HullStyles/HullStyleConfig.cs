using System;
using System.IO;
using System.Text.Json;

namespace FluidForge.Projects.SealNoseHeatExchanger.HullStyles
{
    /// <summary>Hull style selection + tuning (loaded from <c>hull_style.json</c>).</summary>
    public sealed record HullStyleConfig
    {
        public const string FileName = "hull_style.json";

        public string Style { get; init; } = "intertwined";
        public float BlendRadiusMm { get; init; } = 8f;
        public float FlangeBlendRadiusMm { get; init; } = 18f;
        public float CreaseDepthMm { get; init; } = 3f;
        public float MuscleSwellMm { get; init; } = 2.0f;
        public float GrooveAmplitudeMm { get; init; } = 0.4f;
        public float GroovePeriodMm { get; init; } = 8f;
        public float SmoothBlendRadiusMm { get; init; } = 28f;
        /// <summary>Max. blend cushion of the smooth style (keeps it self-supporting) [mm].</summary>
        public float SmoothMaxCushionMm { get; init; } = 2.5f;
        /// <summary>Outer-only y offset of the two crossed strands at the waist (intertwined style) [mm].</summary>
        public float StrandReliefMm { get; init; } = 6.0f;

        public static HullStyleConfig Default { get; } = new();

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        public static HullStyleConfig Parse(string json) => JsonSerializer.Deserialize<HullStyleConfig>(json, Json) ?? Default;

        /// <summary>Loads the config; a missing file yields <see cref="Default"/>.</summary>
        public static HullStyleConfig Load(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : Default;

        /// <summary>Path of the project's <c>hull_style.json</c> below the repo root.</summary>
        public static string ProjectPath(string repoRoot) => Path.Combine(repoRoot, "src", "projects", "SealNoseHeatExchanger", FileName);

        public string ToJson() => JsonSerializer.Serialize(this, Json);
    }

    /// <summary>Creates hull styles by name (<c>"intertwined"</c>, <c>"smooth"</c>).</summary>
    public static class HullStyleRegistry
    {
        public static IHullStyle Create(HullStyleConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            return (config.Style ?? "").Trim().ToLowerInvariant() switch
            {
                "intertwined" => new IntertwinedHullStyle(config),
                "smooth" => new SmoothHullStyle(config),
                _ => throw new ArgumentException($"Unknown hull style '{config.Style}'. Expected: intertwined, smooth.", nameof(config))
            };
        }

        public static IHullStyle Create(string style) => Create(HullStyleConfig.Default with { Style = style });
    }
}
