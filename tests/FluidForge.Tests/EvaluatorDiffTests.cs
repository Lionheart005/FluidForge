using System;
using System.Collections.Generic;
using Xunit;

using FluidForge.Core.Specification;

namespace FluidForge.Tests
{
    /// <summary>
    /// K2 / E4: the change card shows a unified diff of the evaluator code, stored in spec-history.json because
    /// project folders have no git history. Pure and deterministic.
    /// </summary>
    public class EvaluatorDiffTests
    {
        private static Dictionary<string, string> Files(params (string Path, string Text)[] files)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (p, t) in files) d[p] = t;
            return d;
        }

        [Fact]
        public void A_Changed_Line_Appears_With_Three_Lines_Of_Context_And_Correct_Hunk_Numbers()
        {
            string before = "l1\nl2\nl3\nl4\nlimit = 160;\nl6\nl7\nl8\nl9\n";
            string after = "l1\nl2\nl3\nl4\nlimit = 220;\nl6\nl7\nl8\nl9\n";

            string diff = EvaluatorDiff.Compute(Files(("Eval.cs", before)), Files(("Eval.cs", after)));

            Assert.Equal(
                "--- a/Eval.cs\n+++ b/Eval.cs\n@@ -2,7 +2,7 @@\n l2\n l3\n l4\n-limit = 160;\n+limit = 220;\n l6\n l7\n l8\n",
                diff);
        }

        [Fact]
        public void Added_And_Removed_Files_Diff_Against_Dev_Null()
        {
            string diff = EvaluatorDiff.Compute(Files(("Old.cs", "a\nb\n")), Files(("New.cs", "c\n")));

            Assert.Equal(
                "--- /dev/null\n+++ b/New.cs\n@@ -0,0 +1,1 @@\n+c\n"
                + "--- a/Old.cs\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-a\n-b\n",
                diff);
        }

        [Fact]
        public void Distant_Changes_Form_Separate_Hunks_And_Unchanged_Files_Are_Omitted()
        {
            var lines = new List<string>();
            for (int i = 1; i <= 30; i++) lines.Add("x" + i);
            string before = string.Join("\n", lines) + "\n";
            lines[1] = "changed2";
            lines[27] = "changed28";
            string after = string.Join("\n", lines) + "\n";

            string diff = EvaluatorDiff.Compute(
                Files(("A.cs", before), ("Same.cs", "s\n")),
                Files(("A.cs", after), ("Same.cs", "s\n")));

            Assert.DoesNotContain("Same.cs", diff);
            Assert.Contains("@@ -1,5 +1,5 @@\n x1\n-x2\n+changed2\n x3\n x4\n x5\n", diff);
            Assert.Contains("@@ -25,6 +25,6 @@\n x25\n x26\n x27\n-x28\n+changed28\n x29\n x30\n", diff);
        }

        [Fact]
        public void Identical_Sources_Give_An_Empty_Diff()
        {
            Assert.Equal("", EvaluatorDiff.Compute(Files(("A.cs", "a\n")), Files(("A.cs", "a\n"))));
        }
    }
}
