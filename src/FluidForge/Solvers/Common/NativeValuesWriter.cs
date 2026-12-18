using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluidForge.Core;

namespace FluidForge.Solvers.Common
{
    /// <summary>
    /// Small-improvements plan SI-5: records the values FluidForge actually wrote into a generated native input
    /// (OpenFOAM dictionaries, CalculiX <c>job.inp</c>, Gmsh <c>.geo</c>, SU2 <c>.cfg</c>) for every setting that declares a
    /// <see cref="NativeKeyAttribute"/>, plus the fixed entries. Read back from the generated text, so derived values
    /// (e.g. the layer planner's <c>nSurfaceLayers</c>) show what the tool really receives.
    /// Written to <c>&lt;run dir&gt;/native-values/&lt;tool&gt;_&lt;variant&gt;.json</c> (small; included in the metadata sync).
    /// Never throws: the record is informational and must not break a run.
    /// </summary>
    public static class NativeValuesWriter
    {
        public const string FolderName = "native-values";
        private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

        /// <summary>Builds the record. <paramref name="textFor"/> returns the generated text for a NativeKey file label (or null).</summary>
        public static JsonObject Build(string section, Type optionsType, IEnumerable<FixedNativeEntry> fixedEntries,
            Func<string, string?> textFor, IReadOnlyDictionary<string, string>? placeholders = null)
        {
            var cache = new Dictionary<string, object?>(StringComparer.Ordinal);
            string? Extract(string file, string key)
            {
                if (!cache.TryGetValue(file, out object? parsed))
                {
                    string? text = textFor(file);
                    parsed = text == null ? null : IsFoamFile(file) ? FoamDictionary.Parse(text) : text;
                    cache[file] = parsed;
                }
                if (parsed == null) return null;
                if (file.Contains(".geo", StringComparison.OrdinalIgnoreCase)) return ExtractGeo((string)parsed, key);
                if (file.Contains(".cfg", StringComparison.OrdinalIgnoreCase)) return ExtractCfg((string)parsed, key);
                if (file.Contains(".inp", StringComparison.OrdinalIgnoreCase)) return ExtractInp((string)parsed, key);
                return FoamDictionary.Lookup((Dictionary<string, object>)parsed, key, placeholders);
            }

            var values = new JsonArray();
            foreach (PropertyInfo p in NativeSettings.SettingProperties(optionsType))
            {
                SettingAttribute? setting = p.GetCustomAttribute<SettingAttribute>();
                if (setting == null) continue;
                foreach (NativeKeyAttribute k in p.GetCustomAttributes<NativeKeyAttribute>())
                {
                    string? written = SafeExtract(() => Extract(k.File, k.Key));
                    if (written == null) continue;
                    values.Add(new JsonObject
                    {
                        ["Setting"] = p.Name, ["Kind"] = setting.Kind.ToString(), ["File"] = k.File, ["Key"] = k.Key, ["Written"] = written
                    });
                }
            }

            var fixedArray = new JsonArray();
            foreach (FixedNativeEntry e in fixedEntries)
            {
                string? written = SafeExtract(() => Extract(e.File, e.Key));
                if (written == null) continue;
                fixedArray.Add(new JsonObject { ["File"] = e.File, ["Key"] = e.Key, ["Expected"] = e.Value, ["Written"] = written });
            }

            return new JsonObject
            {
                ["SchemaVersion"] = 1,
                ["Section"] = section,
                ["Tool"] = optionsType.GetCustomAttribute<NativeToolAttribute>()?.Tool,
                ["GeneratedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["Note"] = "Values as written into the generated input files (before any automatic restart changes them).",
                ["Values"] = values,
                ["Fixed"] = fixedArray
            };
        }

        /// <summary>Writes the record to <c>&lt;runDirectory&gt;/native-values/&lt;stem&gt;.json</c>; returns the path or null.</summary>
        public static string? TryWrite(string runDirectory, string stem, Func<JsonObject> build)
        {
            try
            {
                string dir = Path.Combine(runDirectory, FolderName);
                Directory.CreateDirectory(dir);
                string safe = Regex.Replace(stem, @"[^A-Za-z0-9_.-]+", "_");
                string path = Path.Combine(dir, safe + ".json");
                File.WriteAllText(path, build().ToJsonString(Pretty), new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException)
            {
                SimulationLog.Warning($"Could not write {FolderName}/{stem}.json: {ex.Message}");
                return null;
            }
        }

        private static string? SafeExtract(Func<string?> f)
        {
            try { return f(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or InvalidCastException) { return null; }
        }

        private static bool IsFoamFile(string file)
            => !file.Contains(".geo", StringComparison.OrdinalIgnoreCase)
               && !file.Contains(".cfg", StringComparison.OrdinalIgnoreCase)
               && !file.Contains(".inp", StringComparison.OrdinalIgnoreCase);

        /// <summary><c>Name = value;</c> in a Gmsh script (last assignment wins).</summary>
        public static string? ExtractGeo(string text, string key)
        {
            if (key.IndexOfAny(new[] { ' ', '{', '/' }) >= 0) return null;
            MatchCollection m = Regex.Matches(text, @"(?m)^\s*" + Regex.Escape(key) + @"\s*=\s*([^;\r\n]+);");
            return m.Count == 0 ? null : m[^1].Groups[1].Value.Trim();
        }

        /// <summary><c>KEY= value</c> in an SU2 config (last assignment wins).</summary>
        public static string? ExtractCfg(string text, string key)
        {
            if (!Regex.IsMatch(key, "^[A-Z0-9_]+$")) return null;
            MatchCollection m = Regex.Matches(text, @"(?m)^\s*" + key + @"\s*=\s*(.*?)\s*$");
            return m.Count == 0 ? null : m[^1].Groups[1].Value.Trim();
        }

        /// <summary>
        /// The CalculiX card line a key refers to (plus its data line when the key asks for it). Key forms:
        /// <c>*STATIC, SOLVER=</c> (prefix), <c>*EL PRINT, ELSET=EALL (S)</c> (exact line before the comment),
        /// <c>*DLOAD, EALL, GRAV</c> (card). The most specific match wins: exact line, line prefix, card name.
        /// </summary>
        public static string? ExtractInp(string text, string key)
        {
            Match cardMatch = Regex.Match(key, @"^\*[A-Za-z]+(?: [A-Za-z]+)*");
            if (!cardMatch.Success) return null;
            string card = cardMatch.Value;
            string literal = Regex.Split(key, @" \(| \|| /| \.\.\.")[0].Trim();
            string[] lines = text.Replace("\r", "").Split('\n');

            int Find(Func<string, bool> pred)
            {
                for (int i = 0; i < lines.Length; i++) if (pred(lines[i].Trim())) return i;
                return -1;
            }

            int idx = Find(l => string.Equals(l, literal, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && literal.Length > card.Length) idx = Find(l => l.StartsWith(literal, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = Find(l => l.StartsWith(card, StringComparison.OrdinalIgnoreCase) && (l.Length == card.Length || l[card.Length] == ','));
            if (idx < 0) return null;
            string line = lines[idx].Trim();
            bool withData = key.Contains("data line", StringComparison.OrdinalIgnoreCase) && idx + 1 < lines.Length && !lines[idx + 1].TrimStart().StartsWith('*');
            return withData ? line + " | " + lines[idx + 1].Trim() : line;
        }

        /// <summary>Minimal OpenFOAM dictionary reader: nested dictionaries and <c>key value;</c> entries (values as text).</summary>
        public static class FoamDictionary
        {
            public static Dictionary<string, object> Parse(string text)
            {
                List<string> tokens = Tokenize(text);
                int i = 0;
                return ParseDict(tokens, ref i);
            }

            private static Dictionary<string, object> ParseDict(List<string> t, ref int i)
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                while (i < t.Count)
                {
                    string key = t[i];
                    if (key == "}") { i++; break; }
                    if (key == ";") { i++; continue; }
                    i++;
                    if (i < t.Count && t[i] == "{")
                    {
                        i++;
                        d[key] = ParseDict(t, ref i);
                        continue;
                    }
                    var value = new List<string>();
                    int depth = 0;
                    while (i < t.Count)
                    {
                        string tok = t[i];
                        if (tok == ";" && depth == 0) { i++; break; }
                        if (tok == "}" && depth == 0) break; // malformed: let the caller close the dictionary
                        if (tok == "(") depth++;
                        if (tok == ")") depth--;
                        value.Add(tok);
                        i++;
                    }
                    d[key] = JoinValue(value);
                }
                return d;
            }

            private static string JoinValue(List<string> v)
            {
                var sb = new StringBuilder();
                for (int k = 0; k < v.Count; k++)
                {
                    if (k > 0 && v[k] != ")" && v[k - 1] != "(") sb.Append(' ');
                    sb.Append(v[k]);
                }
                return sb.ToString();
            }

            private static List<string> Tokenize(string s)
            {
                var tokens = new List<string>();
                int i = 0;
                while (i < s.Length)
                {
                    char c = s[i];
                    if (char.IsWhiteSpace(c)) { i++; continue; }
                    if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
                    if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
                    {
                        int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        i = end < 0 ? s.Length : end + 2;
                        continue;
                    }
                    if (c == '#') { while (i < s.Length && s[i] != '\n') i++; continue; } // #include, #calc ...
                    if (c is '{' or '}' or ';' or '(' or ')') { tokens.Add(c.ToString()); i++; continue; }
                    if (c == '"')
                    {
                        int end = s.IndexOf('"', i + 1);
                        if (end < 0) end = s.Length - 1;
                        tokens.Add(s.Substring(i, end - i + 1));
                        i = end + 1;
                        continue;
                    }
                    int start = i;
                    while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('{' or '}' or ';' or '(' or ')' or '"')) i++;
                    tokens.Add(s.Substring(start, i - start));
                }
                return tokens;
            }

            /// <summary>
            /// Value at a dotted path (<c>addLayersControls.expansionRatio</c>). <c>&lt;name&gt;</c> segments are replaced via
            /// <paramref name="placeholders"/>; a trailing <c>*</c> matches a prefix. Quotes around keys are ignored.
            /// Returns null for dictionaries, missing entries and descriptive keys (with spaces, braces or slashes).
            /// </summary>
            public static string? Lookup(Dictionary<string, object> root, string path, IReadOnlyDictionary<string, string>? placeholders)
            {
                if (path.IndexOfAny(new[] { ' ', '{', '/' }) >= 0) return null;
                object current = root;
                foreach (string raw in path.Split('.'))
                {
                    string seg = raw;
                    if (seg.StartsWith('<') && placeholders != null && placeholders.TryGetValue(seg, out string? actual)) seg = actual;
                    if (current is not Dictionary<string, object> dict) return null;
                    bool prefix = seg.EndsWith('*');
                    string want = seg.TrimEnd('*').Trim('"');
                    KeyValuePair<string, object>? hit = dict.FirstOrDefault(kv =>
                        prefix ? kv.Key.Trim('"').StartsWith(want, StringComparison.Ordinal) : kv.Key.Trim('"') == want);
                    if (hit?.Key == null) return null;
                    current = hit.Value.Value;
                }
                return current as string;
            }
        }
    }
}
