using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

namespace FluidForge.Core
{
    /// <summary>
    /// How a FluidForge setting relates to the input of the external tool (OpenFOAM, CalculiX, Gmsh). Small-improvements
    /// plan SI-3..SI-5: an engineer who knows the tool but not FluidForge must see where every setting ends up.
    /// </summary>
    public enum SettingKind
    {
        /// <summary>Written 1:1 to the listed native keyword(s) (at most clamped to a valid range).</summary>
        Native,

        /// <summary>FluidForge computes the written value(s) from this setting (and others); the note says how.</summary>
        Derived,

        /// <summary>No native counterpart: a FluidForge gate, convergence judge, metric or orchestration switch.</summary>
        FluidForgeOnly,

        /// <summary>Describes the machine (paths, cores, threads), not the problem.</summary>
        Machine
    }

    /// <summary>Class-level: the external tool a configuration type feeds (e.g. <c>OpenFOAM</c>, <c>CalculiX + Gmsh</c>).</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    public sealed class NativeToolAttribute : Attribute
    {
        public NativeToolAttribute(string tool) => Tool = tool;
        public string Tool { get; }
    }

    /// <summary>Relation of a setting to the native tool input (see <see cref="SettingKind"/>).</summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
    public sealed class SettingAttribute : Attribute
    {
        public SettingAttribute(SettingKind kind, string note = "")
        {
            Kind = kind;
            Note = note;
        }

        public SettingKind Kind { get; }
        public string Note { get; }
    }

    /// <summary>A native keyword the setting is written to: file (e.g. <c>system/snappyHexMeshDict</c>, <c>job.inp</c>) and key path.</summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
    public sealed class NativeKeyAttribute : Attribute
    {
        public NativeKeyAttribute(string file, string key)
        {
            File = file;
            Key = key;
        }

        public string File { get; }
        public string Key { get; }
    }

    /// <summary>
    /// An earlier JSON name of the property. Configuration files using it still load: the loader renames the key and
    /// prints a hint (backward compatibility for renames towards the native tool's names).
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
    public sealed class FormerNameAttribute : Attribute
    {
        public FormerNameAttribute(string name) => Name = name;
        public string Name { get; }
    }

    /// <summary>A value FluidForge always writes into a generated native file (not configurable except by dictionary overrides).</summary>
    public sealed record FixedNativeEntry(string File, string Key, string Value, string Note = "");

    /// <summary>Builds descriptions and the <c>native-keywords.json</c> map from the attributes (single source of truth).</summary>
    public static class NativeSettings
    {
        public const string MapFileName = "native-keywords.json";

        public static IEnumerable<PropertyInfo> SettingProperties(Type type)
            => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 && p.Name != "Schema")
                .OrderBy(p => p.Name, StringComparer.Ordinal);

        /// <summary>One line for schema descriptions and tooltips, e.g. "OpenFOAM: system/snappyHexMeshDict → addLayersControls.nRelaxIter."</summary>
        public static string? Describe(PropertyInfo property)
        {
            SettingAttribute? setting = property.GetCustomAttribute<SettingAttribute>();
            if (setting == null) return null;
            string tool = property.DeclaringType?.GetCustomAttribute<NativeToolAttribute>()?.Tool ?? "native";
            string keys = string.Join("; ", property.GetCustomAttributes<NativeKeyAttribute>().Select(k => $"{k.File} → {k.Key}"));
            string head = setting.Kind switch
            {
                SettingKind.Native => $"{tool}: {keys} (written 1:1).",
                SettingKind.Derived => keys.Length > 0 ? $"{tool}: {keys} (value computed by FluidForge)." : $"{tool}: value computed by FluidForge.",
                SettingKind.FluidForgeOnly => $"FluidForge only (no {tool} keyword).",
                _ => "Machine setting (not part of the problem)."
            };
            return string.IsNullOrWhiteSpace(setting.Note) ? head : head + " " + setting.Note.Trim();
        }

        /// <summary>The map of one configuration file: every setting with kind, native keys, note and former names, plus fixed entries.</summary>
        public static JsonObject BuildSection(Type type, IEnumerable<FixedNativeEntry>? fixedEntries)
        {
            var keys = new JsonObject();
            foreach (PropertyInfo p in SettingProperties(type))
            {
                SettingAttribute? setting = p.GetCustomAttribute<SettingAttribute>();
                if (setting == null) continue;
                var native = new JsonArray();
                foreach (NativeKeyAttribute k in p.GetCustomAttributes<NativeKeyAttribute>())
                    native.Add(new JsonObject { ["File"] = k.File, ["Key"] = k.Key });
                var former = new JsonArray();
                foreach (FormerNameAttribute f in p.GetCustomAttributes<FormerNameAttribute>()) former.Add(f.Name);
                keys[p.Name] = new JsonObject
                {
                    ["Kind"] = setting.Kind.ToString(),
                    ["Native"] = native,
                    ["Note"] = setting.Note,
                    ["FormerNames"] = former,
                    ["Description"] = Describe(p)
                };
            }

            var fixedArray = new JsonArray();
            foreach (FixedNativeEntry e in fixedEntries ?? Array.Empty<FixedNativeEntry>())
                fixedArray.Add(new JsonObject { ["File"] = e.File, ["Key"] = e.Key, ["Value"] = e.Value, ["Note"] = e.Note });

            return new JsonObject
            {
                ["Tool"] = type.GetCustomAttribute<NativeToolAttribute>()?.Tool,
                ["Keys"] = keys,
                ["Fixed"] = fixedArray
            };
        }

        /// <summary>
        /// Renames former key names in <paramref name="overlay"/> (recursively for nested option classes) to the current
        /// names. Returns one hint per renamed key; throws when both names are set.
        /// </summary>
        public static List<string> ApplyFormerNames(Type type, JsonObject overlay, string label)
        {
            var hints = new List<string>();
            Apply(type, overlay, label, prefix: string.Empty, hints);
            return hints;
        }

        private static void Apply(Type type, JsonObject overlay, string label, string prefix, List<string> hints)
        {
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (FormerNameAttribute former in p.GetCustomAttributes<FormerNameAttribute>())
                {
                    string? oldKey = overlay.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, former.Name, StringComparison.OrdinalIgnoreCase));
                    if (oldKey == null) continue;
                    if (overlay.Any(kv => string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException(
                            $"{OutputConventions.ConfigTag} '{label}' sets both '{prefix}{p.Name}' and its former name '{prefix}{oldKey}'. Keep only '{prefix}{p.Name}'.");
                    JsonNode? value = overlay[oldKey];
                    overlay.Remove(oldKey);
                    overlay[p.Name] = value;
                    hints.Add($"{OutputConventions.ConfigTag} {label}: '{prefix}{oldKey}' is now called '{prefix}{p.Name}' (same meaning; rename it).");
                }

                Type t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                JsonNode? child = overlay.FirstOrDefault(kv => string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase)).Value;
                if (child is JsonObject nested && t.IsClass && t != typeof(string) && t.Namespace?.StartsWith("FluidForge", StringComparison.Ordinal) == true)
                    Apply(t, nested, label, prefix + p.Name + ".", hints);
            }
        }
    }
}
