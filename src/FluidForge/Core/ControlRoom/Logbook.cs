using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FluidForge.Core.ControlRoom
{
    /// <summary>
    /// Phase 6 (6A.6): the agent logbook contract (plan §2a.4). File-only, so any agent that can write files can use
    /// it: <c>.control-room/logbook/status.md</c> (situation summary, overwritten) and <c>entries.jsonl</c> (append-only
    /// timeline). The same rules are expressed in <c>schemas/logbook.schema.json</c> and checked by the Control Room.
    /// </summary>
    public static class LogbookContract
    {
        public const int MaxTitleLength = 80;
        public const int MaxTextLength = 600;
        public const int MaxStatusWords = 150;

        public static readonly IReadOnlyList<string> EntryTypes = new[] { "Idea", "Experiment", "Result", "SpecChange", "Question" };

        /// <summary>Required headings of <c>status.md</c>, in this order.</summary>
        public static readonly IReadOnlyList<string> StatusHeadings = new[]
        {
            "Current goal", "What is being tested and why", "Last result", "Next step", "Questions for you"
        };

        private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
        {
            "timestamp", "type", "title", "text", "specVersion", "runId", "variantIds", "attachments"
        };

        private static readonly Regex TimestampPattern = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex SpecVersionPattern = new(@"^v[0-9]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex VariantPattern = new(@"^Gen[0-9]+_Var[0-9]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex AttachmentPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(png|svg)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        /// <summary>Problems of one <c>entries.jsonl</c> line; empty when valid.</summary>
        public static List<string> ValidateEntry(string line)
        {
            var problems = new List<string>();
            JsonObject? obj;
            try { obj = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException ex) { return new List<string> { $"not valid JSON ({ex.Message})" }; }
            if (obj == null) return new List<string> { "not a JSON object" };

            foreach (var kv in obj)
                if (!KnownFields.Contains(kv.Key)) problems.Add($"unknown field '{kv.Key}'");

            string? Str(string key) => obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

            string? timestamp = Str("timestamp");
            if (timestamp == null || !TimestampPattern.IsMatch(timestamp)) problems.Add("timestamp must be ISO 8601 (e.g. 2026-12-18T03:12:00Z)");
            string? type = Str("type");
            if (type == null || !EntryTypes.Contains(type)) problems.Add($"type must be one of {string.Join(", ", EntryTypes)}");
            string? title = Str("title");
            if (string.IsNullOrEmpty(title)) problems.Add("title is required");
            else if (title.Length > MaxTitleLength) problems.Add($"title has {title.Length} characters (max {MaxTitleLength})");
            string? text = Str("text");
            if (string.IsNullOrEmpty(text)) problems.Add("text is required");
            else if (text.Length > MaxTextLength) problems.Add($"text has {text.Length} characters (max {MaxTextLength})");

            string? spec = Str("specVersion");
            if (obj.ContainsKey("specVersion") && (spec == null || !SpecVersionPattern.IsMatch(spec))) problems.Add("specVersion must look like v3");
            if (type == "SpecChange" && spec == null) problems.Add("SpecChange entries need specVersion");

            if (obj.ContainsKey("runId") && Str("runId") == null) problems.Add("runId must be a string");
            if (obj["variantIds"] is JsonNode variants)
            {
                if (variants is not JsonArray arr || arr.Any(v => v is not JsonValue jv || !jv.TryGetValue(out string? s) || !VariantPattern.IsMatch(s)))
                    problems.Add("variantIds must be a list like [\"Gen3_Var2\"]");
            }
            if (obj["attachments"] is JsonNode attachments)
            {
                if (attachments is not JsonArray arr || arr.Any(v => v is not JsonValue jv || !jv.TryGetValue(out string? s) || !AttachmentPattern.IsMatch(s)))
                    problems.Add("attachments must be PNG/SVG file names inside logbook/media/ (no paths)");
            }
            return problems;
        }

        /// <summary>Problems of <c>status.md</c>: missing headings or more than <see cref="MaxStatusWords"/> words.</summary>
        public static List<string> ValidateStatus(string markdown)
        {
            var problems = new List<string>();
            var headings = markdown.Replace("\r\n", "\n").Split('\n')
                .Where(l => l.StartsWith("## ", StringComparison.Ordinal))
                .Select(l => l.Substring(3).Trim())
                .ToList();
            int last = -1;
            foreach (string required in StatusHeadings)
            {
                int idx = headings.FindIndex(h => string.Equals(h, required, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) problems.Add($"missing heading '## {required}'");
                else if (idx < last) problems.Add($"heading '## {required}' is out of order");
                else last = idx;
            }
            int words = markdown.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Count(w => !w.StartsWith("#", StringComparison.Ordinal));
            int headingWords = StatusHeadings.Sum(h => h.Split(' ').Length);
            if (words - headingWords > MaxStatusWords) problems.Add($"status.md has about {words - headingWords} words (max {MaxStatusWords})");
            return problems;
        }

        /// <summary>
        /// Checks a project's logbook; returns human-readable warnings (never throws). Used by <c>--check</c> so an agent
        /// can verify its own logbook deterministically before hand-over.
        /// </summary>
        public static List<string> CheckProject(string? projectDirectory)
        {
            var warnings = new List<string>();
            if (projectDirectory == null) return warnings;
            string dir = ControlRoomPaths.LogbookDirectory(projectDirectory);
            if (!Directory.Exists(dir)) return warnings;

            string status = Path.Combine(dir, ControlRoomPaths.LogbookStatusFileName);
            if (File.Exists(status))
                warnings.AddRange(ValidateStatus(File.ReadAllText(status)).Select(p => $"logbook/status.md: {p}"));

            string entries = Path.Combine(dir, ControlRoomPaths.LogbookEntriesFileName);
            if (File.Exists(entries))
            {
                string[] lines = File.ReadAllLines(entries);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    foreach (string p in ValidateEntry(lines[i])) warnings.Add($"logbook/entries.jsonl line {i + 1}: {p}");
                    if (TryAttachments(lines[i]) is { } names)
                        foreach (string n in names.Where(n => !File.Exists(Path.Combine(dir, ControlRoomPaths.LogbookMediaDirectoryName, n))))
                            warnings.Add($"logbook/entries.jsonl line {i + 1}: attachment media/{n} not found");
                }
            }
            return warnings;
        }

        private static IEnumerable<string>? TryAttachments(string line)
        {
            try
            {
                return (JsonNode.Parse(line)?["attachments"] as JsonArray)?
                    .Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null)
                    .Where(s => s != null && AttachmentPattern.IsMatch(s))!
                    .Cast<string>().ToList();
            }
            catch (JsonException) { return null; }
        }
    }
}
