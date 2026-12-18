using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FluidForge.Core
{
    /// <summary>
    /// Phase 6 (6A.2): reads a <c>results.csv</c> written by <see cref="SimulationContext.ExportToCsv"/> back into
    /// <see cref="ModelRecord"/>s — for <c>--diagnose</c> on finished runs and for the Control Room contract tests.
    ///
    /// <para>
    /// Tolerant by design: columns added later (e.g. <c>SpecVersion</c>) are optional, so outputs of older runs keep
    /// loading. Active parameters are the names in <paramref name="activeParameterNames"/> (the project's
    /// <c>ParameterBounds</c>); every other numeric column becomes a passive metric.
    /// </para>
    /// </summary>
    public static class ResultsCsvReader
    {
        private static readonly HashSet<string> FixedColumns = new(StringComparer.Ordinal)
        {
            "Iteration", "Variant", "Fitness", "StlPath", "MeshPath", "SimulationFailed", "Disqualified", "Feasible",
            "FailedStage", "FidelityLevel", "ResultGrade", SpecColumns.SpecVersion
        };

        /// <summary>Parsed row with the columns that have no <see cref="ModelRecord"/> property.</summary>
        public sealed record CsvRecord(ModelRecord Record, string? ResultGrade, string? SpecVersion);

        public static List<CsvRecord> Read(string path, IEnumerable<string>? activeParameterNames = null)
        {
            var result = new List<CsvRecord>();
            if (!File.Exists(path)) return result;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length == 0) return result;

            string[] header = lines[0].TrimStart('﻿').Split(';');
            var active = new HashSet<string>(activeParameterNames ?? Array.Empty<string>(), StringComparer.Ordinal);
            CultureInfo inv = CultureInfo.InvariantCulture;

            for (int row = 1; row < lines.Length; row++)
            {
                if (string.IsNullOrWhiteSpace(lines[row])) continue;
                string[] cells = lines[row].Split(';');
                var record = new ModelRecord();
                string? grade = null, spec = null;

                for (int c = 0; c < header.Length && c < cells.Length; c++)
                {
                    string name = header[c];
                    string cell = cells[c];
                    bool isNumber = float.TryParse(cell, NumberStyles.Float, inv, out float value);

                    switch (name)
                    {
                        case "Iteration": record.Iteration = isNumber ? (int)value : 0; continue;
                        case "Variant": record.Variant = isNumber ? (int)value : 0; continue;
                        case "Fitness": record.Fitness = isNumber ? value : 0f; continue;
                        case "StlPath": record.StlPath = cell; continue;
                        case "MeshPath": record.MeshPath = cell; continue;
                        case "SimulationFailed": record.SimulationFailed = cell == "1"; continue;
                        case "Disqualified": record.Disqualified = cell == "1"; continue;
                        case "Feasible": record.Feasible = cell == "1"; continue;
                        case "FailedStage":
                            record.FailedStage = Enum.TryParse(cell, true, out EvaluationFailureStage stage) ? stage : EvaluationFailureStage.None;
                            continue;
                        case "FidelityLevel": record.FidelityLevel = string.IsNullOrWhiteSpace(cell) ? FidelityLevels.High : cell; continue;
                        case "ResultGrade": grade = string.IsNullOrWhiteSpace(cell) ? null : cell; continue;
                    }
                    if (name == SpecColumns.SpecVersion) { spec = string.IsNullOrWhiteSpace(cell) ? null : cell; continue; }

                    if (name.StartsWith("Obj_", StringComparison.Ordinal))
                    {
                        if (isNumber) record.Objectives.Add(new ObjectiveValue(name.Substring(4), value));
                        continue;
                    }
                    if (name.StartsWith("Con_", StringComparison.Ordinal) && name.EndsWith("_Margin", StringComparison.Ordinal))
                    {
                        if (isNumber)
                        {
                            string cname = name.Substring(4, name.Length - 4 - "_Margin".Length);
                            record.Constraints.Add(new ConstraintEvaluation(cname, float.NaN, float.NaN, value >= 0f, value,
                                IsGate: cname.StartsWith("Gate_", StringComparison.Ordinal)));
                        }
                        continue;
                    }
                    if (!isNumber || FixedColumns.Contains(name)) continue;
                    if (active.Contains(name)) record.ActiveParameters[name] = value;
                    else record.PassiveParameters[name] = value;
                }

                result.Add(new CsvRecord(record, grade, spec));
            }
            return result;
        }
    }

    /// <summary>Column names added in Phase 6.</summary>
    public static class SpecColumns
    {
        /// <summary>Specification version (<c>v1</c>, <c>v2</c>, …) in effect for an evaluation (6A.5).</summary>
        public const string SpecVersion = "SpecVersion";
    }
}
