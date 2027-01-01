using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FluidForge.Core
{
    /// <summary>
    /// Manufacturing and structural calculation assumptions written as <c>print_sheet.json</c> alongside every
    /// structural FEM and topology optimization result (WP 7.5-FEM.2c, Plan §D).
    /// </summary>
    public sealed class PrintSheet
    {
        public const string FileName = "print_sheet.json";
        public const string ArtifactKey = "report.print_sheet";

        public const string SourceStructuralSolver = "StructuralSolver";
        public const string SourceTopologyOptimizer = "NativeGrower";

        public const string ThicknessSourcePrinter = "Printer";
        public const string ThicknessSourceUserOverride = "UserOverride";
        public const string ThicknessSourcePartScaleFallback = "PartScaleFallback";

        public const string DefaultSplitPartNote =
            "If the part is split for printing, each piece is verified separately with the joint forces as loads; "
            + "joints themselves (glue, screws, plug connections) are not verified by FluidForge.";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public int SchemaVersion { get; set; } = 1;
        public string Source { get; set; } = "";
        public string Material { get; set; } = "";
        public double InfillPercent { get; set; } = 100.0;
        public double[] BuildDirection { get; set; } = new[] { 0.0, 0.0, 1.0 };
        public string BuildDirectionLabel { get; set; } = "+Z";
        public bool LayerModelActive { get; set; }
        public double? MinMemberThicknessMm { get; set; }
        public string MinThicknessSource { get; set; } = ThicknessSourcePartScaleFallback;
        public string? Process { get; set; }
        public double OverhangRuleDeg { get; set; } = 45.0;
        public double BridgeLengthMm { get; set; }
        public string SplitPartNote { get; set; } = DefaultSplitPartNote;
        public string AssumptionsSummary { get; set; } = "";

        public static PrintSheet Create(
            string source,
            string material,
            double[]? buildDirection,
            bool layerModelActive,
            double? minMemberThicknessMm,
            string minThicknessSource,
            string? process,
            double overhangRuleDeg = 45.0,
            double bridgeLengthMm = 0.0,
            double infillPercent = 100.0,
            string? splitPartNote = null)
        {
            double[] normalized = NormalizeDirection(buildDirection);
            string dirLabel = FormatBuildDirection(normalized);
            string matName = string.IsNullOrWhiteSpace(material) ? "CustomMaterial" : material.Trim();
            string thicknessSrc = string.IsNullOrWhiteSpace(minThicknessSource)
                ? ThicknessSourcePartScaleFallback
                : minThicknessSource.Trim();

            var sheet = new PrintSheet
            {
                SchemaVersion = 1,
                Source = string.IsNullOrWhiteSpace(source) ? SourceStructuralSolver : source.Trim(),
                Material = matName,
                InfillPercent = infillPercent,
                BuildDirection = normalized,
                BuildDirectionLabel = dirLabel,
                LayerModelActive = layerModelActive,
                MinMemberThicknessMm = minMemberThicknessMm is double t && double.IsFinite(t) && t > 0.0 ? t : null,
                MinThicknessSource = thicknessSrc,
                Process = string.IsNullOrWhiteSpace(process) ? null : process.Trim(),
                OverhangRuleDeg = overhangRuleDeg,
                BridgeLengthMm = Math.Max(0.0, bridgeLengthMm),
                SplitPartNote = string.IsNullOrWhiteSpace(splitPartNote) ? DefaultSplitPartNote : splitPartNote.Trim()
            };
            sheet.AssumptionsSummary = BuildAssumptionsSummary(sheet);
            return sheet;
        }

        public static string FormatBuildDirection(double[]? direction)
        {
            double[] n = NormalizeDirection(direction);
            const double tol = 1e-3;
            if (Math.Abs(n[0] - 1.0) < tol && Math.Abs(n[1]) < tol && Math.Abs(n[2]) < tol) return "+X";
            if (Math.Abs(n[0] + 1.0) < tol && Math.Abs(n[1]) < tol && Math.Abs(n[2]) < tol) return "-X";
            if (Math.Abs(n[0]) < tol && Math.Abs(n[1] - 1.0) < tol && Math.Abs(n[2]) < tol) return "+Y";
            if (Math.Abs(n[0]) < tol && Math.Abs(n[1] + 1.0) < tol && Math.Abs(n[2]) < tol) return "-Y";
            if (Math.Abs(n[0]) < tol && Math.Abs(n[1]) < tol && Math.Abs(n[2] - 1.0) < tol) return "+Z";
            if (Math.Abs(n[0]) < tol && Math.Abs(n[1]) < tol && Math.Abs(n[2] + 1.0) < tol) return "-Z";
            return FormattableString.Invariant($"[{n[0]:0.##}, {n[1]:0.##}, {n[2]:0.##}]");
        }

        public static string BuildAssumptionsSummary(PrintSheet sheet)
        {
            ArgumentNullException.ThrowIfNull(sheet);
            string infill = sheet.InfillPercent.ToString("0.#", CultureInfo.InvariantCulture);
            if (sheet.MinMemberThicknessMm is double t && double.IsFinite(t) && t > 0.0)
            {
                string thickText = t.ToString("0.0#", CultureInfo.InvariantCulture);
                string suffix = string.Equals(sheet.MinThicknessSource, ThicknessSourcePartScaleFallback, StringComparison.OrdinalIgnoreCase)
                    ? " (calculation value — check against printer)"
                    : "";
                return $"Calculated for: {sheet.Material}, {infill} % infill, build direction {sheet.BuildDirectionLabel}, "
                    + $"thinnest member {thickText} mm{suffix}. "
                    + "With other print settings the strength verification no longer applies.";
            }

            return $"Calculated for: {sheet.Material}, {infill} % infill, build direction {sheet.BuildDirectionLabel}. "
                + "With other print settings the strength verification no longer applies.";
        }

        public void Write(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (string.IsNullOrWhiteSpace(AssumptionsSummary))
                AssumptionsSummary = BuildAssumptionsSummary(this);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
        }

        public static PrintSheet Read(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<PrintSheet>(json, JsonOptions)
                ?? throw new InvalidDataException($"Could not deserialize PrintSheet from '{path}'.");
        }

        public static bool TryRead(string? path, out PrintSheet? sheet)
        {
            sheet = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;
            try
            {
                sheet = Read(path);
                return sheet != null;
            }
            catch
            {
                return false;
            }
        }

        private static double[] NormalizeDirection(double[]? direction)
        {
            if (direction == null || direction.Length < 3)
                return new[] { 0.0, 0.0, 1.0 };
            double x = direction[0], y = direction[1], z = direction[2];
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                return new[] { 0.0, 0.0, 1.0 };
            double norm = Math.Sqrt(x * x + y * y + z * z);
            if (norm < 1e-12)
                return new[] { 0.0, 0.0, 1.0 };
            return new[] { x / norm, y / norm, z / norm };
        }
    }
}
