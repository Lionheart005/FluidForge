using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FluidForge.Core.Specification
{
    /// <summary>
    /// K2 / E4: a deterministic unified diff of the evaluator sources between two specification versions. Projects are
    /// local folders without git history (SI-8), so the change card cannot point at <c>git diff</c>; the diff is stored in
    /// the version's entry of <c>spec-history.json</c> instead. Pure function of its input; no external tools.
    /// </summary>
    public static class EvaluatorDiff
    {
        /// <summary>Lines of context around each change (as <c>diff -u</c>).</summary>
        public const int Context = 3;

        /// <summary>Upper bound of the stored diff text; longer diffs are cut with a marker line.</summary>
        public const int MaxChars = 200_000;

        /// <summary>
        /// Above this many line pairs per file the LCS table would be too large; such a file is shown as removed and
        /// re-added in full (still a correct diff, only less compact).
        /// </summary>
        private const long MaxCells = 4_000_000;

        /// <summary>
        /// Unified diff of <paramref name="before"/> → <paramref name="after"/> (relative path → normalized text, "\n"
        /// line ends). Files are compared in ordinal path order; an added file diffs against <c>/dev/null</c>.
        /// Returns an empty string when nothing differs.
        /// </summary>
        public static string Compute(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
        {
            var sb = new StringBuilder();
            foreach (string file in before.Keys.Union(after.Keys).OrderBy(f => f, StringComparer.Ordinal))
            {
                before.TryGetValue(file, out string? oldText);
                after.TryGetValue(file, out string? newText);
                if (oldText == newText) continue;
                string[] a = SplitLines(oldText);
                string[] b = SplitLines(newText);
                sb.Append("--- ").Append(oldText == null ? "/dev/null" : "a/" + file).Append('\n');
                sb.Append("+++ ").Append(newText == null ? "/dev/null" : "b/" + file).Append('\n');
                AppendHunks(sb, a, b);
                if (sb.Length > MaxChars) break;
            }
            if (sb.Length > MaxChars)
            {
                sb.Length = MaxChars;
                int lastNewline = sb.ToString().LastIndexOf('\n');
                sb.Length = lastNewline + 1;
                sb.Append("... diff truncated at ").Append(MaxChars).Append(" characters ...\n");
            }
            return sb.ToString();
        }

        private static string[] SplitLines(string? text)
        {
            if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
            string t = text.EndsWith('\n') ? text.Substring(0, text.Length - 1) : text;
            return t.Split('\n');
        }

        private enum Op { Equal, Delete, Insert }

        private static List<(Op Op, string Line)> Script(string[] a, string[] b)
        {
            var ops = new List<(Op, string)>();
            if ((long)a.Length * b.Length > MaxCells)
            {
                ops.AddRange(a.Select(l => (Op.Delete, l)));
                ops.AddRange(b.Select(l => (Op.Insert, l)));
                return ops;
            }
            // Longest common subsequence, filled from the end so the walk below goes forward.
            var lcs = new int[a.Length + 1, b.Length + 1];
            for (int i = a.Length - 1; i >= 0; i--)
                for (int j = b.Length - 1; j >= 0; j--)
                    lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < a.Length && y < b.Length)
            {
                if (a[x] == b[y]) { ops.Add((Op.Equal, a[x])); x++; y++; }
                else if (lcs[x + 1, y] >= lcs[x, y + 1]) { ops.Add((Op.Delete, a[x])); x++; }
                else { ops.Add((Op.Insert, b[y])); y++; }
            }
            while (x < a.Length) ops.Add((Op.Delete, a[x++]));
            while (y < b.Length) ops.Add((Op.Insert, b[y++]));
            return ops;
        }

        private static void AppendHunks(StringBuilder sb, string[] a, string[] b)
        {
            List<(Op Op, string Line)> ops = Script(a, b);
            int k = 0;
            while (k < ops.Count)
            {
                // Find the next change and extend the hunk while changes are at most 2*Context lines apart.
                int firstChange = ops.FindIndex(k, o => o.Op != Op.Equal);
                if (firstChange < 0) break;
                int start = Math.Max(k, firstChange - Context);
                int end = firstChange;
                int lastChange = firstChange;
                while (end < ops.Count)
                {
                    if (ops[end].Op != Op.Equal) lastChange = end;
                    else if (end - lastChange > 2 * Context) break;
                    end++;
                }
                end = Math.Min(ops.Count, lastChange + Context + 1);

                // Line numbers (1-based) of the hunk start in both files.
                int oldLine = 1 + ops.Take(start).Count(o => o.Op != Op.Insert);
                int newLine = 1 + ops.Take(start).Count(o => o.Op != Op.Delete);
                int oldCount = ops.Skip(start).Take(end - start).Count(o => o.Op != Op.Insert);
                int newCount = ops.Skip(start).Take(end - start).Count(o => o.Op != Op.Delete);
                sb.Append("@@ -").Append(oldCount == 0 ? oldLine - 1 : oldLine).Append(',').Append(oldCount)
                  .Append(" +").Append(newCount == 0 ? newLine - 1 : newLine).Append(',').Append(newCount).Append(" @@\n");
                for (int i = start; i < end; i++)
                    sb.Append(ops[i].Op switch { Op.Equal => ' ', Op.Delete => '-', _ => '+' }).Append(ops[i].Line).Append('\n');
                k = end;
            }
        }
    }
}
