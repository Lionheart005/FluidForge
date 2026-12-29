using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.Macro;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    // =================================================================================================================
    // Data records
    // =================================================================================================================

    /// <summary>One V3 candidate for Phase 5/6 (finalist, plates_y reference or fallback).</summary>
    public sealed class V3CfdCandidate
    {
        public string Id { get; set; } = "";
        /// <summary>Generator name (base family, optionally with the <c>_spatial</c> suffix).</summary>
        public string Family { get; set; } = SealNoseV3Families.PlatesY;
        public int Seed { get; set; }
        public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
        public bool IsPlatesReference { get; set; }
        public string Source { get; set; } = "";
        public double MacroRecoveredHeatW { get; set; } = double.NaN;
        public double MacroHeatRecovery { get; set; } = double.NaN;
        public double MacroPressureDropPa { get; set; } = double.NaN;
        /// <summary>Macro-model fan operating point (mean of hot/cold) [m³/h]; NaN until evaluated.</summary>
        public double MacroQM3h { get; set; } = double.NaN;

        [JsonIgnore] public string BaseFamily => SealNoseV3Families.BaseFamily(Family);

        public SealNoseVariantSpec ToSpec() => new() { Family = Family, Seed = Seed, Parameters = new Dictionary<string, double>(Parameters, StringComparer.Ordinal) };
    }

    /// <summary>One mesh-only attempt of the Phase 5a pilot.</summary>
    public sealed class V3MeshAttempt
    {
        public string Stage { get; set; } = "";
        public float BaseCellSizeMm { get; set; }
        public int SurfaceLevelMin { get; set; }
        public int SurfaceLevelMax { get; set; }
        public float SurfaceCellMm { get; set; }
        public float GapCells { get; set; }
        public float WallCells { get; set; }
        public bool ResolutionOk { get; set; }
        public int Cells { get; set; }
        public Dictionary<string, int> RegionCells { get; set; } = new(StringComparer.Ordinal);
        public int OrphanFaces { get; set; } = -1;
        public double PeakRssGiB { get; set; } = double.NaN;
        public double SelfVmHwmGiB { get; set; } = double.NaN;
        public bool KilledAtHardLimit { get; set; }
        public double PeakChildRamGb { get; set; } = double.NaN;
        public double PeakSelfRamGb { get; set; } = double.NaN;
        public bool TimedOut { get; set; }
        public bool MeshSuccess { get; set; }
        public bool WithinLimits { get; set; }
        public double RuntimeSec { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>Content of <c>phase5/mesh_pilot.json</c>.</summary>
    public sealed class V3MeshPilotResult
    {
        public string GeneratedUtc { get; set; } = "";
        public string CandidateId { get; set; } = "";
        public string Family { get; set; } = "";
        public float GapMm { get; set; }
        public float WallMm { get; set; }
        public double SoftRamLimitGiB { get; set; } = SealNoseV3CfdAndExportRunner.SoftRamLimitGiB;
        public double HardRamLimitGiB { get; set; } = SealNoseV3CfdAndExportRunner.HardRamLimitGiB;
        public float ChosenBaseCellSizeMmCore { get; set; } = SealNoseV3CfdAndExportRunner.StartBaseCellMm;
        public float ChosenBaseCellSizeMmFull { get; set; } = SealNoseV3CfdAndExportRunner.StartBaseCellMm;
        public int SurfaceLevelMin { get; set; } = 1;
        public int SurfaceLevelMax { get; set; } = 1;
        public bool CoreWithinLimits { get; set; }
        public bool FullWithinLimits { get; set; }
        /// <summary>Plan §6.2: coupled core 3a + separately computed head A / foot C (pressure drop) instead of the full part.</summary>
        public bool UseSplitHeadFootFallback { get; set; }
        public List<V3MeshAttempt> Attempts { get; set; } = new();
        public List<string> Notes { get; set; } = new();
    }

    /// <summary>One CHT point (candidate × stage × flow) of Phase 5b/5c.</summary>
    public sealed class V3CfdPoint
    {
        public string CandidateId { get; set; } = "";
        public string Family { get; set; } = "";
        public bool IsPlatesReference { get; set; }
        public string Stage { get; set; } = "";
        public string Label { get; set; } = "";
        public float FlowM3h { get; set; }
        public float BaseCellSizeMm { get; set; }
        public float HeatRecovery { get; set; } = float.NaN;
        public float HeatRecoveryHot { get; set; } = float.NaN;
        public float PressureDropPa { get; set; } = float.NaN;
        public float PressureDropHotPa { get; set; } = float.NaN;
        public float PressureDropColdPa { get; set; } = float.NaN;
        public float TotalHeatW { get; set; } = float.NaN;
        public float EnergyBalanceErrorPct { get; set; } = float.NaN;
        public int OrphanFaces { get; set; } = -1;
        public int Cells { get; set; }
        public int Attempts { get; set; }
        public double RuntimeSec { get; set; }
        public double PeakChildRamGb { get; set; } = double.NaN;
        public double PeakSelfRamGb { get; set; } = double.NaN;
        public bool TimedOut { get; set; }
        /// <summary>y ≥ 0 half model (ymin = symmetry, half flow; TotalHeatW scaled ×2).</summary>
        public bool HalfYSymmetry { get; set; }
        public string ResultGrade { get; set; } = ResultGrading.Exploration;
        public string? Error { get; set; }
        public string FinishedUtc { get; set; } = "";

        [JsonIgnore] public bool HasCfd => Error == null && float.IsFinite(HeatRecovery) && float.IsFinite(PressureDropPa) && PressureDropPa > 0f;
        [JsonIgnore] public bool PassesGates => HasCfd && OrphanFaces == 0 && float.IsFinite(EnergyBalanceErrorPct) && MathF.Abs(EnergyBalanceErrorPct) <= SealNoseV3CfdAndExportRunner.MaxEnergyBalancePct;
        public string Key => Inv($"{CandidateId}|{Stage}|{FlowM3h:F2}");
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Quadratic system curve Δp(Q) = a·Q + b·Q² (Q in m³/h, Δp in Pa).</summary>
    public readonly record struct DeltaPCurve(double A, double B)
    {
        public double Evaluate(double qM3h) => A * qM3h + B * qM3h * qM3h;
    }

    /// <summary>CFD-confirmed fan operating point of one candidate.</summary>
    public sealed record V3CfdOperatingPoint(
        double QM3h, double PartPressureDropPa, double DuctPressureDropPa, double FanPressurePa,
        double HeatRecovery, double RecoveredHeatW, bool InStallZone, bool Extrapolated, double FitA, double FitB);

    /// <summary>One measured cylindrical STL feature (least-squares circle).</summary>
    public sealed record StlCircleFit(double CenterX, double CenterY, double Diameter, int Vertices, double RmsResidualMm);

    /// <summary>Direct STL dimensional measurements of Phase 6.</summary>
    public sealed class StlFeatureMeasurements
    {
        public List<StlCircleFit> FanHoles { get; set; } = new();
        public double FanHoleSpacingXMm { get; set; } = double.NaN;
        public double FanHoleSpacingYMm { get; set; } = double.NaN;
        public List<StlCircleFit> SpigotOds { get; set; } = new();
        public double SpigotOdMm { get; set; } = double.NaN;
        /// <summary>Largest OD anywhere on the free spigot length (push-fit check) [mm].</summary>
        public double SpigotMaxOdMm { get; set; } = double.NaN;
        public Dictionary<string, float[]> PartExtentsMm { get; set; } = new(StringComparer.Ordinal);
        public bool PartsFitEnvelope { get; set; }
        public double PinDiameterMm { get; set; } = double.NaN;
        public double PinHoleDiameterMm { get; set; } = double.NaN;
        public double PinPlayMm { get; set; } = double.NaN;
        public Dictionary<string, float> AssemblyZ { get; set; } = new(StringComparer.Ordinal);
        public bool AssemblyInterferenceFree { get; set; }
        public List<string> Violations { get; set; } = new();
    }

    /// <summary>Print / coupon frame: <c>world = Sign ∘ print + Offset</c> (Sign = ±1 per axis, i.e. flips about x).</summary>
    public readonly record struct PrintFrame(Vector3 Sign, Vector3 Offset)
    {
        public Vector3 ToWorld(Vector3 q) => Sign * q + Offset;
        public Vector3 ToPrint(Vector3 w) => Sign * (w - Offset);
        public static PrintFrame Identity => new(Vector3.One, Vector3.Zero);
    }

    /// <summary>One coupon tile: world box of a part cut out and placed on the bed at <see cref="BedCentreX"/>.</summary>
    public sealed record CouponTile(string Part, Vector3 WorldMin, Vector3 WorldMax, bool Flip, float BedCentreX)
    {
        public PrintFrame Frame
        {
            get
            {
                Vector3 sign = Flip ? new Vector3(1f, -1f, -1f) : Vector3.One;
                Vector3 cw = 0.5f * (WorldMin + WorldMax);
                var cp = new Vector3(BedCentreX, 0f, 0.5f * (WorldMax.Z - WorldMin.Z));
                return new PrintFrame(sign, cw - sign * cp);
            }
        }
    }

    /// <summary>Exported coupon (tiles + resulting STL stats).</summary>
    public sealed record CouponExport(string Name, string Path, IReadOnlyList<CouponTile> Tiles, ulong Triangles, double VolumeMm3,
        Vector3 BoundsMin, Vector3 BoundsMax, long OpenEdges, long NonManifoldEdges);

    // =================================================================================================================
    // Runner
    // =================================================================================================================

    /// <summary>
    /// V3 Phase 5 (RAM-safe mesh pilot, stage 3a core CHT at two flows + CFD fan operating point, stage 3b full-part CHT +
    /// 15 m³/h V2 comparison) and Phase 6 (hi-res render / print / coupon export with direct STL verification, STL renders,
    /// manifest, generated parts list and winner summary). Every heavy step is resumable and cleans up after itself.
    /// <para>Flow convention of the X-cross (both fluids leave the CHT box through z faces): warm enters top (+z, fan
    /// x = +62) and leaves bottom → <c>zmax → zmin</c>; cold enters bottom (DN100 x = +62) and leaves top (fan x = −62) →
    /// <c>zmin → zmax</c>. Only the disjoint hot.stl / cold.stl are snapped; PA12 is the background region (Bug #18).</para>
    /// </summary>
    public static class SealNoseV3CfdAndExportRunner
    {
        // ---- Phase 5 constants -------------------------------------------------------------------------------------
        public const float StartBaseCellMm = 1.4f;
        public static readonly float[] BaseCellLadderMm = { 1.4f, 1.6f, 1.8f, 2.0f };
        public const double SoftRamLimitGiB = 18.0;
        public const double HardRamLimitGiB = 23.0;
        /// <summary>Emergency abort on self + child RSS.</summary>
        public const double EmergencyTotalRamGiB = 22.0;
        public static readonly TimeSpan MeshPilotWallClock = TimeSpan.FromMinutes(45);
        public static readonly TimeSpan CoreCfdWallClock = TimeSpan.FromHours(4);
        public static readonly TimeSpan FullCfdWallClock = TimeSpan.FromHours(8);
        public static readonly TimeSpan Stage3aFullWallClock = TimeSpan.FromHours(9);
        public static readonly TimeSpan Stage3aHalfWallClock = TimeSpan.FromHours(5);
        public static readonly TimeSpan Stage3bWallClock = TimeSpan.FromHours(10);
        public const string StageCoreHalfYValidation = "3a_core_halfY_validation";

        /// <summary>True for an RSS (OOM) kill of the sampler ("killed: …"), false for timeouts / solver errors.</summary>
        public static bool IsOomKill(string? error) => error != null && error.StartsWith("killed:", StringComparison.Ordinal);

        /// <summary>Full-vs-half model validation (reviewer requirement) at the same flow.</summary>
        public static Dictionary<string, object?> HalfModelValidation(V3CfdPoint full, V3CfdPoint half) => new()
        {
            ["CandidateId"] = full.CandidateId, ["FlowM3h"] = full.FlowM3h,
            ["Full"] = new { full.HeatRecovery, full.PressureDropPa, full.EnergyBalanceErrorPct, full.TotalHeatW, full.Cells },
            ["Half"] = new { half.HeatRecovery, half.PressureDropPa, half.EnergyBalanceErrorPct, half.TotalHeatW, half.Cells, half.Error },
            ["HalfValid"] = half.HasCfd,
            ["DeltaHrPctPts"] = half.HasCfd ? (half.HeatRecovery - full.HeatRecovery) * 100.0 : double.NaN,
            ["DeltaDpRelPct"] = half.HasCfd && full.PressureDropPa != 0 ? (half.PressureDropPa - full.PressureDropPa) / full.PressureDropPa * 100.0 : double.NaN
        };
        public const int MaxCellsCore = 12_000_000;
        public const int MaxCellsFull = 15_000_000;
        public const float MinGapCells = 5f;
        public const float MinWallCells = 1f;
        public const float CoreStubLengthMm = 20f;
        public const float FlowSpreadLow = 0.85f, FlowSpreadHigh = 1.15f;
        public const float MinFlowSeparationM3h = 4f;
        public const float MinHeatRecoveryGate = 0.50f;
        public const float MaxEnergyBalancePct = 2.0f;
        public const float V2ComparisonFlowM3h = 15f;
        public const float V2HeatRecovery = 0.648f;
        public const float V2PressureDropPa = 55.5f;
        public const float DuctLossAt25M3hPa = 3.0f;
        public const float PilotExportVoxelMm = SealNoseExplorer.CfdExportVoxelMm;

        public const string StageCore = "3a_core";
        public const string StageFull = "3b_full";
        public const string StageHead = "3b_head_A";
        public const string StageFoot = "3b_foot_C";

        // ---- Phase 6 constants -------------------------------------------------------------------------------------
        public const float RenderVoxelMm = 0.24f;
        public const float PrintVoxelMm = 0.22f;
        public const float PrintVoxelMaxMm = 0.24f;
        public const float PrintMaxDeviationMm = 0.05f;
        public const ulong PrintMaxTrianglesPerPart = 10_000_000;
        public const float CouponVoxelMm = 0.20f;
        public const float MeasureToleranceMm = 0.1f;
        public const float SolidFractionTolerance = 0.02f;
        public const float MacroBoxMm = 30f;
        public const int MacroPx = 1200;

        public const string CouponLamella = "coupon_lamella_40mm";
        public const string CouponJoint = "coupon_joint_seal_bolt";
        public const string CouponFan = "coupon_fan_pattern";
        public const string CouponSpigot = "coupon_dn100_spigot";
        public static IReadOnlyList<string> CouponNames { get; } = new[] { CouponLamella, CouponJoint, CouponFan, CouponSpigot };

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        // ============================================================================================================= paths

        public static string Phase4Dir(string repoRoot) => SealNoseV3OptimizerRunner.Phase4Dir(repoRoot);
        public static string Phase5Dir(string repoRoot) => Path.Combine(SealNoseCfdRunner.ResultsRoot(repoRoot), "phase5");
        public static string FinalDir(string repoRoot) => Path.Combine(SealNoseCfdRunner.ResultsRoot(repoRoot), "final");
        public static string MeshPilotJson(string repoRoot) => Path.Combine(Phase5Dir(repoRoot), "mesh_pilot.json");
        public static string Cfd3aJson(string repoRoot) => Path.Combine(Phase5Dir(repoRoot), "cfd_3a_results.json");
        public static string Winner3aJson(string repoRoot) => Path.Combine(Phase5Dir(repoRoot), "winner_3a.json");
        public static string Cfd3bJson(string repoRoot) => Path.Combine(Phase5Dir(repoRoot), "cfd_3b_results.json");

        // ============================================================================================================= candidates

        /// <summary>
        /// Finalists (≤ 3) + plates_y reference from <c>phase4/finalists.json</c>. Fallbacks: the best row of every
        /// round-A top family (<c>round_a_summary.json</c> → <c>round_a_&lt;family&gt;.json</c>), else the plates_y defaults.
        /// </summary>
        public static List<V3CfdCandidate> LoadCandidates(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            var list = new List<V3CfdCandidate>();
            string fin = Path.Combine(Phase4Dir(repoRoot), "finalists.json");
            if (File.Exists(fin))
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(fin));
                if (d.RootElement.TryGetProperty("Finalists", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement e in arr.EnumerateArray()) list.Add(FromJson(e, "phase4/finalists.json", false));
                if (d.RootElement.TryGetProperty("PlatesReference", out JsonElement pr) && pr.ValueKind == JsonValueKind.Object)
                    list.Add(FromJson(pr, "phase4/finalists.json (PlatesReference)", true));
            }
            if (list.Count == 0)
            {
                string p3 = SealNoseV3OptimizerRunner.Phase3Dir(repoRoot);
                if (File.Exists(Path.Combine(p3, "round_a_summary.json")))
                {
                    foreach (string fam in SealNoseV3OptimizerRunner.TopFamiliesFromRoundA(p3).Append(SealNoseV3Families.PlatesY).Distinct())
                    {
                        V3EvalRow? b = SealNoseV3OptimizerRunner.BestRow(SealNoseV3OptimizerRunner.LoadRun(Path.Combine(p3, $"round_a_{fam}.json"))?.Rows ?? new List<V3EvalRow>());
                        if (b == null) continue;
                        list.Add(new V3CfdCandidate
                        {
                            Id = b.Id, Family = GeneratorOf(b.Family, b.Parameters), Seed = b.Seed, Parameters = new(b.Parameters, StringComparer.Ordinal),
                            IsPlatesReference = fam == SealNoseV3Families.PlatesY, Source = "phase3/round_a fallback",
                            MacroRecoveredHeatW = b.RecoveredHeatW, MacroHeatRecovery = b.HeatRecovery, MacroPressureDropPa = b.PressureDropPa
                        });
                    }
                }
            }
            if (list.Count == 0)
            {
                log("[v3-p5] no finalists / round-A results found → plates_y defaults (documented fallback).");
                list.Add(PlatesDefault());
            }
            if (!list.Any(c => c.IsPlatesReference))
            {
                V3CfdCandidate? plates = list.FirstOrDefault(c => c.BaseFamily == SealNoseV3Families.PlatesY);
                if (plates != null) plates.IsPlatesReference = true;
            }
            return list;
        }

        public static V3CfdCandidate PlatesDefault() => new()
        {
            Id = "plates_y_default", Family = SealNoseV3Families.PlatesY, Seed = 0, IsPlatesReference = true, Source = "default fallback",
            Parameters = SealNoseV3Families.DefaultParameters(SealNoseV3Families.PlatesY)
        };

        private static V3CfdCandidate FromJson(JsonElement e, string source, bool plates)
        {
            var par = new Dictionary<string, double>(StringComparer.Ordinal);
            if (e.TryGetProperty("Parameters", out JsonElement p) && p.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty kv in p.EnumerateObject()) if (kv.Value.ValueKind == JsonValueKind.Number) par[kv.Name] = kv.Value.GetDouble();
            double D(string n) => e.TryGetProperty(n, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
            string fam = e.TryGetProperty("Family", out JsonElement f) ? f.GetString() ?? SealNoseV3Families.PlatesY : SealNoseV3Families.PlatesY;
            return new V3CfdCandidate
            {
                Id = e.TryGetProperty("Id", out JsonElement id) ? id.GetString() ?? "candidate" : "candidate",
                Family = GeneratorOf(fam, par), Seed = e.TryGetProperty("Seed", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0,
                Parameters = par, IsPlatesReference = plates, Source = source,
                MacroRecoveredHeatW = D("RecoveredHeatW"), MacroHeatRecovery = D("Cht_HeatRecovery"), MacroPressureDropPa = D("PressureDropPa")
            };
        }

        /// <summary>Generator name of a parameter set (adds <c>_spatial</c> when Warp_/Bias_ keys are present).</summary>
        public static string GeneratorOf(string family, IReadOnlyDictionary<string, double> par)
        {
            string b = SealNoseV3Families.BaseFamily(family);
            return par.Keys.Any(k => k.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal) || k.StartsWith(SealNoseV3Families.BiasPrefix, StringComparison.Ordinal))
                ? b + SealNoseV3Families.SpatialSuffix : b;
        }

        public static IHullStyle LoadHull(string repoRoot) => HullStyleRegistry.Create(HullStyleConfig.Load(HullStyleConfig.ProjectPath(repoRoot)));

        public static XCrossAssemblySdfs BuildAssembly(V3CfdCandidate c, IHullStyle? hull)
        {
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(c.Parameters).Clamped();
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(c.Family, c.Parameters, c.Seed);
            return XCrossAssemblyBuilder.Build(p, core, hull);
        }

        /// <summary>Lamella gap [mm] (GapMm, else half the macro D_h descriptor, else the 3.2 mm default) and wall [mm].</summary>
        public static (float GapMm, float WallMm) GapAndWall(V3CfdCandidate c)
        {
            float wall = (float)SealNoseV3Families.ResolveFamilyParameters(c.Family, c.Parameters)[SealNoseV3Families.WallParameter];
            if (c.Parameters.TryGetValue(SealNoseV3Families.GapParameter, out double g) && g > 0) return ((float)Math.Max(g, SealNoseV3Families.MinGapSpecMm), wall);
            if (c.BaseFamily is SealNoseV3Families.PlatesY or SealNoseV3Families.ChevronLamella)
                return (SealNoseV3Families.EffectivePitchMm(c.Parameters, wall) - wall, wall);
            return ((float)SealNoseV3Families.DefaultGapMm, wall);
        }

        /// <summary>Macro operating point (mean of hot/cold flow) + metrics of a candidate (real SealNoseMacro stage).</summary>
        public static void EvaluateMacro(string repoRoot, V3CfdCandidate c)
        {
            string dir = SealNoseV3OptimizerRunner.ProjectDir(repoRoot);
            Dictionary<string, float> m = SealNoseMacroSolver.Evaluate(c.ToSpec(), SealNoseMacroSolver.LoadFan(dir), SealNoseMacroSolver.LoadCalibration(dir));
            float qh = m.GetValueOrDefault("QHotM3h", float.NaN), qc = m.GetValueOrDefault("QColdM3h", float.NaN);
            c.MacroQM3h = 0.5 * (qh + qc);
            c.MacroRecoveredHeatW = m.GetValueOrDefault("RecoveredHeatW", float.NaN);
            c.MacroHeatRecovery = m.GetValueOrDefault("Cht_HeatRecovery", float.NaN);
            c.MacroPressureDropPa = m.GetValueOrDefault("PressureDrop", float.NaN);
        }

        // ============================================================================================================= stage geometry

        /// <summary>
        /// Hot / cold fluid SDFs and the exact CHT box of a stage. <see cref="StageCore"/>: part B + 20 mm straight stubs
        /// (the 2D joint channel contour extruded along z) on all four joint openings → every inlet / outlet sits flat and
        /// perpendicular on <c>z = ±(hc + 20)</c>. <see cref="StageFull"/>: A + B + C, ports on <c>z = +ZTop</c> / <c>z = −ZBot</c>.
        /// <see cref="StageHead"/> / <see cref="StageFoot"/>: §6.2 fallback pieces (joint plane ↔ fan / DN100 ports).
        /// </summary>
        public static (Func<Vector3, float> Hot, Func<Vector3, float> Cold, Vector3 Min, Vector3 Max) StageFluids(XCrossAssemblySdfs a, string stage, float stubMm = CoreStubLengthMm, bool halfY = false)
        {
            var full = StageFluidsFull(a, stage, stubMm);
            if (!halfY) return full;
            // y ≥ 0 half model (symmetry plane y = 0 → OpenFOAM patch ymin = symmetry)
            Func<Vector3, float> h = full.Hot, c = full.Cold;
            return (q => MathF.Max(h(q), -q.Y), q => MathF.Max(c(q), -q.Y), new Vector3(full.Min.X, 0f, full.Min.Z), full.Max);
        }

        private static (Func<Vector3, float> Hot, Func<Vector3, float> Cold, Vector3 Min, Vector3 Max) StageFluidsFull(XCrossAssemblySdfs a, string stage, float stubMm)
        {
            XCrossParams p = a.Params;
            float hc = p.HalfCoreMm;
            float bx = a.BoundsMax.X, by = a.BoundsMax.Y;
            switch (stage)
            {
                case StageCore:
                {
                    float zEnd = hc + stubMm;
                    float Stub(Vector3 q, bool hot)
                    {
                        float zs = q.Z >= 0f ? 1f : -1f;
                        (float dh, float dc) = JointsAndFasteners.JointChannelDistance2(p, q.X, q.Y, zs);
                        float d2 = hot ? dh : dc;
                        float az = MathF.Abs(q.Z);
                        return MathF.Max(d2, MathF.Max(hc - 1f - az, az - zEnd)); // 1 mm overlap into B (channel fully open there)
                    }
                    float Hot(Vector3 q) => MathF.Max(MathF.Min(MathF.Max(a.Hot(q), MathF.Abs(q.Z) - hc), Stub(q, true)), MathF.Abs(q.Z) - zEnd);
                    float Cold(Vector3 q) => MathF.Max(MathF.Min(MathF.Max(a.Cold(q), MathF.Abs(q.Z) - hc), Stub(q, false)), MathF.Abs(q.Z) - zEnd);
                    return (Hot, Cold, new Vector3(-bx, -by, -zEnd), new Vector3(bx, by, zEnd));
                }
                case StageFull:
                {
                    float zt = p.ZTopMm, zb = -p.ZBotMm;
                    float Clip(Vector3 q) => MathF.Max(q.Z - zt, zb - q.Z);
                    return (q => MathF.Max(a.Hot(q), Clip(q)), q => MathF.Max(a.Cold(q), Clip(q)), new Vector3(-bx, -by, zb), new Vector3(bx, by, zt));
                }
                case StageHead:
                {
                    float zt = p.ZTopMm;
                    float Clip(Vector3 q) => MathF.Max(q.Z - zt, hc - q.Z);
                    return (q => MathF.Max(a.Hot(q), Clip(q)), q => MathF.Max(a.Cold(q), Clip(q)), new Vector3(-bx, -by, hc), new Vector3(bx, by, zt));
                }
                case StageFoot:
                {
                    float zb = -p.ZBotMm;
                    float Clip(Vector3 q) => MathF.Max(q.Z + hc, zb - q.Z);
                    return (q => MathF.Max(a.Hot(q), Clip(q)), q => MathF.Max(a.Cold(q), Clip(q)), new Vector3(-bx, -by, zb), new Vector3(bx, by, -hc));
                }
                default: throw new ArgumentException($"Unknown stage '{stage}'.", nameof(stage));
            }
        }

        /// <summary>Area of the 2D joint channel contour (one fluid) [mm²], by 0.25 mm sampling.</summary>
        public static float JointChannelAreaMm2(XCrossParams p)
        {
            float a = 0.5f * p.JointWidthMm + 2f, b = 0.5f * p.DepthEndMm + 2f, h = 0.25f, x0 = p.JointCentreXMm;
            long n = 0;
            for (float x = x0 - a; x <= x0 + a; x += h)
                for (float y = -b; y <= b; y += h)
                    if (JointsAndFasteners.JointChannelDistance2(p, x, y, 1f).Hot < 0f) n++;
            return n * h * h;
        }

        /// <summary>
        /// Exports <c>hot.stl</c> + <c>cold.stl</c> (disjoint fluids only, Bug #18) + <c>descriptor.json</c> of a stage, checks
        /// watertightness and that both fluids reach both z faces of the CHT box (inlet / outlet patches) and returns the
        /// descriptor (incl. a verified PA12 background seed point in mm).
        /// </summary>
        public static Dictionary<string, object?> ExportStageStls(XCrossAssemblySdfs a, string stage, string outDir, float voxelMm = PilotExportVoxelMm,
            float gapMm = 3.2f, float wallMm = 1.2f, bool halfY = false)
        {
            (Func<Vector3, float> hot, Func<Vector3, float> cold, Vector3 min, Vector3 max) = StageFluids(a, stage, CoreStubLengthMm, halfY);
            Directory.CreateDirectory(outDir);
            HiresExportOptions opt = CfdExportOptions(voxelMm);
            var sw = Stopwatch.StartNew();
            TwoFluidHiresExporter.ExportSdfSlabbed(hot, min, max, Path.Combine(outDir, "hot.stl"), opt);
            TwoFluidHiresExporter.ExportSdfSlabbed(cold, min, max, Path.Combine(outDir, "cold.stl"), opt);
            // the secant projection overshoots kinks (cap rim) by up to ~¼ voxel → snap onto the exact patch planes
            (float yLo, float yHi) = halfY ? (0f, max.Y) : (float.MinValue, float.MaxValue);
            HiresStlStats sh = ClampStl(Path.Combine(outDir, "hot.stl"), min.Z, max.Z, yLo, yHi);
            HiresStlStats sc = ClampStl(Path.Combine(outDir, "cold.stl"), min.Z, max.Z, yLo, yHi);
            StlWatertightnessReport wh = TwoFluidHiresExporter.CheckBinaryStlWatertightness(sh.Path, bucketCount: 32);
            StlWatertightnessReport wc = TwoFluidHiresExporter.CheckBinaryStlWatertightness(sc.Path, bucketCount: 32);
            float tol = MathF.Max(0.3f, 1.5f * voxelMm);
            bool hotEnds = sh.BoundsMin.Z <= min.Z + tol && sh.BoundsMax.Z >= max.Z - tol;
            bool coldEnds = sc.BoundsMin.Z <= min.Z + tol && sc.BoundsMax.Z >= max.Z - tol;
            (double hotTop, double hotBot) = (CapAreaMm2(sh.Path, max.Z, voxelMm), CapAreaMm2(sh.Path, min.Z, voxelMm));
            (double coldTop, double coldBot) = (CapAreaMm2(sc.Path, max.Z, voxelMm), CapAreaMm2(sc.Path, min.Z, voxelMm));
            Vector3 boxMin = Vector3.Min(sh.BoundsMin, sc.BoundsMin), boxMax = Vector3.Max(sh.BoundsMax, sc.BoundsMax);
            Vector3 seed = FindBackgroundSeed(hot, cold, boxMin, boxMax);

            // descriptor (read by the CHT runner): D_h = 2·gap (parallel channels), Re reference area = ½ joint channel area
            var d = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Stage"] = stage, ["Exporter"] = "O12_ExportSdfSlabbed", ["VoxelSizeMm"] = voxelMm, ["ExportRuntimeSec"] = sw.Elapsed.TotalSeconds,
                ["HydraulicDiameterMm"] = 2f * gapMm, ["GapMm"] = gapMm, ["WallMm"] = wallMm,
                ["ReynoldsReferenceAreaMm2"] = (halfY ? 0.25f : 0.5f) * JointChannelAreaMm2(a.Params),
                ["HalfYSymmetry"] = halfY,
                ["HotVolumeMm3"] = sh.VolumeMm3, ["ColdVolumeMm3"] = sc.VolumeMm3,
                ["HotTriangles"] = sh.TriangleCount, ["ColdTriangles"] = sc.TriangleCount,
                ["HotOpenEdges"] = wh.OpenEdges, ["HotNonManifoldEdges"] = wh.NonManifoldEdges,
                ["ColdOpenEdges"] = wc.OpenEdges, ["ColdNonManifoldEdges"] = wc.NonManifoldEdges,
                ["Watertight"] = wh.IsWatertight && wc.IsWatertight,
                ["HotReachesZminZmax"] = hotEnds, ["ColdReachesZminZmax"] = coldEnds,
                ["HotCapAreaTopMm2"] = hotTop, ["HotCapAreaBottomMm2"] = hotBot, ["ColdCapAreaTopMm2"] = coldTop, ["ColdCapAreaBottomMm2"] = coldBot,
                ["BoxMinMm"] = new[] { boxMin.X, boxMin.Y, boxMin.Z }, ["BoxMaxMm"] = new[] { boxMax.X, boxMax.Y, boxMax.Z },
                ["BackgroundSeedMm"] = new[] { seed.X, seed.Y, seed.Z },
                ["FlowConvention"] = "hot zmax → zmin (fan +62 → DN100 −62), cold zmin → zmax (DN100 +62 → fan −62); PA12 = background region"
            };
            File.WriteAllText(Path.Combine(outDir, "descriptor.json"), JsonSerializer.Serialize(d, Json));
            if (!(wh.IsWatertight && wc.IsWatertight))
                throw new InvalidOperationException(Inv($"{stage}: fluid STLs not watertight (hot open {wh.OpenEdges}/nm {wh.NonManifoldEdges}, cold open {wc.OpenEdges}/nm {wc.NonManifoldEdges})."));
            if (!(hotEnds && coldEnds) || hotTop <= 0 || hotBot <= 0 || coldTop <= 0 || coldBot <= 0)
                throw new InvalidOperationException(Inv($"{stage}: a fluid does not reach both z faces flat (hot {hotEnds}, cold {coldEnds}; caps hot {hotTop:F0}/{hotBot:F0}, cold {coldTop:F0}/{coldBot:F0} mm²; hot z [{sh.BoundsMin.Z:F3}, {sh.BoundsMax.Z:F3}], cold z [{sc.BoundsMin.Z:F3}, {sc.BoundsMax.Z:F3}])."));
            return d;
        }

        private static HiresExportOptions CfdExportOptions(float v) => new()
        {
            VoxelSizeMm = v, SlabHeightMm = 12f, SimplifyFlatRegions = true, MaxSimplificationErrorMm = MathF.Max(0.02f, 0.12f * v),
            ProjectToSdf = true, ProjectionIterations = 3
        };

        /// <summary>
        /// Rewrites a binary STL in place with every vertex z clamped to [<paramref name="zMin"/>, <paramref name="zMax"/>]. Pure
        /// per-vertex map → bit-identical shared vertices stay identical (watertightness preserved). Returns fresh stats.
        /// </summary>
        public static HiresStlStats ClampStlZ(string path, float zMin, float zMax) => ClampStl(path, zMin, zMax, float.MinValue, float.MaxValue);

        /// <summary>Like <see cref="ClampStlZ"/>, additionally clamping y to [<paramref name="yMin"/>, <paramref name="yMax"/>] (half model).</summary>
        public static HiresStlStats ClampStl(string path, float zMin, float zMax, float yMin, float yMax)
        {
            string tmp = path + ".clamp.tmp";
            ulong n = 0;
            double vol = 0;
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            using (var w = new StreamingBinaryStlWriter(tmp, "FluidForge hires export (O12, z-clamped)"))
            {
                foreach (StlTriangle t in SealNoseStlRenderer.StreamStl(path))
                {
                    Vector3 C(Vector3 v) => new(v.X, Math.Clamp(v.Y, yMin, yMax), Math.Clamp(v.Z, zMin, zMax));
                    var c = new StlTriangle(C(t.A), C(t.B), C(t.C));
                    w.WriteTriangle(c);
                }
                w.Complete();
                n = w.TriangleCount; vol = w.SignedVolumeMm3; lo = w.BoundsMin; hi = w.BoundsMax;
            }
            File.Move(tmp, path, overwrite: true);
            return new HiresStlStats(path, n, vol, lo, hi, 0, 0);
        }

        /// <summary>Area of the planar cap (triangles with all vertices on <paramref name="z"/>, normal ∥ z) of a binary STL [mm²].</summary>
        public static double CapAreaMm2(string stl, float z, float voxelMm)
        {
            double area = 0;
            float tol = MathF.Max(1e-3f, 0.02f * voxelMm);
            foreach (StlTriangle t in SealNoseStlRenderer.StreamStl(stl))
            {
                if (MathF.Abs(t.A.Z - z) > tol || MathF.Abs(t.B.Z - z) > tol || MathF.Abs(t.C.Z - z) > tol) continue;
                area += 0.5 * Vector3.Cross(t.B - t.A, t.C - t.A).Length();
            }
            return area;
        }

        /// <summary>Box-corner seed (1.5 mm inset) of the PA12 background, moved along the diagonal until ≥ 1 mm outside both fluids.</summary>
        public static Vector3 FindBackgroundSeed(Func<Vector3, float> hot, Func<Vector3, float> cold, Vector3 min, Vector3 max)
        {
            Vector3 c = 0.5f * (min + max);
            foreach (Vector3 corner in new[] { max, min, new Vector3(max.X, min.Y, max.Z), new Vector3(min.X, max.Y, min.Z) })
            {
                Vector3 dir = Vector3.Normalize(c - corner);
                for (float s = 1.5f; s < 0.5f * (max - min).Length(); s += 1f)
                {
                    Vector3 q = Vector3.Clamp(corner + dir * s, min + new Vector3(1.5f), max - new Vector3(1.5f));
                    if (hot(q) > 1f && cold(q) > 1f) return q;
                }
            }
            throw new InvalidOperationException("No PA12 background seed found outside both fluids.");
        }

        // ============================================================================================================= OpenFOAM

        /// <summary>CHT options of an X-cross stage: hot zmax → zmin, cold zmin → zmax, PA12 background seeded at <paramref name="seedMm"/>.</summary>
        public static OpenFoamOptions BuildXCrossOptions(SealNoseCfdSettings s, string hotStl, string coldStl, float dhM, float aRefM2, Vector3 seedMm)
        {
            s.FullPart = false;
            s.AmbientRegion = false;
            OpenFoamOptions o = SealNoseCfdRunner.BuildOptions(s, hotStl, coldStl, "", dhM, aRefM2);
            foreach (ChtRegionSpec r in o.Cht!.Regions)
            {
                if (r.Name == "hot") { r.InletPatches = new[] { "zmax" }; r.OutletPatches = new[] { "zmin" }; r.InletDirection = new[] { 0f, 0f, -1f }; }
                else if (r.Name == "cold") { r.InletPatches = new[] { "zmin" }; r.OutletPatches = new[] { "zmax" }; r.InletDirection = new[] { 0f, 0f, 1f }; }
                else if (r.IsSolid) r.InsidePoint = new[] { seedMm.X * 1e-3f, seedMm.Y * 1e-3f, seedMm.Z * 1e-3f };
            }
            return o;
        }

        /// <summary>
        /// y ≥ 0 half model: turns the <c>ymin</c> patch of every region into a <c>symmetry</c> patch — in
        /// <c>constant/&lt;region&gt;/polyMesh/boundary</c> (type + inGroups only; nFaces/startFace and every other patch
        /// untouched) and in every field file of <c>0/&lt;region&gt;/</c> (whole <c>ymin</c> block → <c>type symmetry;</c>).
        /// Idempotent. Project-local text patch (no FluidForge core change).
        /// </summary>
        public static void ApplyYMinSymmetry(string caseDir)
        {
            string constant = Path.Combine(caseDir, "constant");
            if (Directory.Exists(constant))
                foreach (string region in Directory.GetDirectories(constant))
                {
                    string b = Path.Combine(region, "polyMesh", "boundary");
                    if (!File.Exists(b)) continue;
                    string txt = File.ReadAllText(b);
                    string patched = PatchYminBlocks(txt, body =>
                    {
                        string s = System.Text.RegularExpressions.Regex.Replace(body, @"(?<![\w])type\s+[^;]*;", "type            symmetry;");
                        return System.Text.RegularExpressions.Regex.Replace(s, @"(?<![\w])inGroups\s+[^;]*;", "inGroups        1(symmetry);");
                    });
                    if (patched != txt) File.WriteAllText(b, patched);
                }
            string zero = Path.Combine(caseDir, "0");
            if (Directory.Exists(zero))
                foreach (string region in Directory.GetDirectories(zero))
                    foreach (string f in Directory.GetFiles(region))
                    {
                        string txt;
                        try { txt = File.ReadAllText(f); } catch { continue; }
                        if (!txt.Contains("ymin", StringComparison.Ordinal)) continue;
                        string patched = PatchYminBlocks(txt, _ => "\n        type            symmetry;\n    ");
                        if (patched != txt) File.WriteAllText(f, patched);
                    }
        }

        /// <summary>Replaces the body (between the braces) of every <c>ymin { … }</c> block via <paramref name="patch"/>.</summary>
        private static string PatchYminBlocks(string text, Func<string, string> patch)
        {
            var rx = new System.Text.RegularExpressions.Regex(@"(?<![\w.$""])ymin\s*\{");
            var sb = new System.Text.StringBuilder();
            int pos = 0;
            while (true)
            {
                System.Text.RegularExpressions.Match m = rx.Match(text, pos);
                if (!m.Success) break;
                int open = m.Index + m.Length - 1, depth = 0, close = -1;
                for (int i = open; i < text.Length; i++)
                {
                    if (text[i] == '{') depth++;
                    else if (text[i] == '}' && --depth == 0) { close = i; break; }
                }
                if (close < 0) break;
                sb.Append(text, pos, open + 1 - pos);
                sb.Append(patch(text.Substring(open + 1, close - open - 1)));
                pos = close;
            }
            sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        private static (float DhM, float ARefM2, Vector3 SeedMm) ReadStageDescriptor(string stlDir)
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(Path.Combine(stlDir, "descriptor.json")));
            JsonElement r = d.RootElement;
            float dh = r.GetProperty("HydraulicDiameterMm").GetSingle() * 1e-3f;
            float aref = r.GetProperty("ReynoldsReferenceAreaMm2").GetSingle() * 1e-6f;
            float[] s = r.GetProperty("BackgroundSeedMm").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            return (dh, aref, new Vector3(s[0], s[1], s[2]));
        }

        /// <summary>
        /// Mesh-only pipeline (blockMesh → snappyHexMesh → K2b pocket pruning → splitMeshRegions → checkMesh -allRegions, NO
        /// solver) with descendant-process RSS sampling; the process tree is killed above <paramref name="hardLimitGiB"/>.
        /// The case directory is deleted right after the measurement.
        /// </summary>
        public static V3MeshAttempt RunMeshOnly(string repoRoot, string stlDir, string caseDir, string stage, SealNoseCfdSettings s,
            float gapMm, float wallMm, double hardLimitGiB = SoftRamLimitGiB, TimeSpan? maxWallClock = null)
        {
            maxWallClock ??= MeshPilotWallClock;
            float surf = s.BaseCellSizeMm / MathF.Pow(2f, Math.Max(0, s.SurfaceLevelMax));
            var att = new V3MeshAttempt
            {
                Stage = stage, BaseCellSizeMm = s.BaseCellSizeMm, SurfaceLevelMin = s.SurfaceLevelMin, SurfaceLevelMax = s.SurfaceLevelMax,
                SurfaceCellMm = surf, GapCells = gapMm / surf, WallCells = wallMm / surf
            };
            att.ResolutionOk = att.GapCells >= MinGapCells && att.WallCells >= MinWallCells;
            var sw = Stopwatch.StartNew();
            using var sampler = new ProcessTreeRssSampler(hardLimitGiB, maxWallClock, EmergencyTotalRamGiB);
            try
            {
                if (!IsUnder(caseDir, SealNoseCfdRunner.ResultsRoot(repoRoot))) throw new InvalidOperationException($"caseDir '{caseDir}' outside results/.");
                (float dh, float aref, Vector3 seed) = ReadStageDescriptor(stlDir);
                OpenFoamOptions options = BuildXCrossOptions(s, Path.Combine(stlDir, "hot.stl"), Path.Combine(stlDir, "cold.stl"), dh, aref, seed);
                if (Directory.Exists(caseDir)) Directory.Delete(caseDir, true);
                Directory.CreateDirectory(caseDir);
                SimulationConfig config = SimulationConfig.CreateDefault();
                config.MpiCores = Math.Max(1, s.MpiCores);
                var request = new MeshRequest(Path.Combine(stlDir, "hot.stl"), 1, 1, config, 1f, caseDir, MaxSolverIterations: Math.Max(1, s.MaxIterations));
                OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);
                ProcessTreeRssSampler.ReleaseManagedMemory();
                sampler.Start();
                ChtMeshResult mesh = OpenFoamChtMesher.Run(caseDir, info.EffectiveOptions ?? options, new OpenFoamProcessRunner(), config.MpiCores, refreshCaseFieldsAfterSplit: false);
                att.Cells = mesh.TotalCells;
                att.RegionCells = mesh.RegionCells.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                att.OrphanFaces = mesh.InterfaceAudit?.OrphanFaces ?? -1;
                att.MeshSuccess = mesh.Success;
                if (!mesh.Success) att.Error = "meshing failed: " + mesh.FailureReason;
            }
            catch (Exception ex) { att.Error = ex.GetType().Name + ": " + ex.Message; }
            finally
            {
                sampler.Stop();
                att.PeakRssGiB = sampler.PeakGiB;
                att.SelfVmHwmGiB = ProcessTreeRssSampler.SelfVmHwmGiB();
                att.PeakChildRamGb = sampler.PeakChildGiB;
                att.PeakSelfRamGb = sampler.PeakSelfGiB;
                att.KilledAtHardLimit = sampler.Killed;
                att.TimedOut = sampler.TimedOut;
                if (sampler.KillReason is { } why) { att.MeshSuccess = false; att.Error = why + (att.Error is null ? "" : " | " + att.Error); }
                try { if (Directory.Exists(caseDir)) Directory.Delete(caseDir, true); } catch { /* best effort */ }
                att.RuntimeSec = sw.Elapsed.TotalSeconds;
            }
            return att;
        }

        /// <summary>
        /// One CHT point (mesh → chtMultiRegionSimpleFoam → native post-processing) of an exported stage at <paramref name="flowM3h"/>
        /// per fluid, with one conservative retry (solver-only on the reused mesh) on failure or |EB| &gt; 2.5 %. Heavy files
        /// (processor*, time dirs) are deleted after metric extraction.
        /// </summary>
        public static V3CfdPoint RunChtPoint(string repoRoot, string stlDir, string caseDir, V3CfdCandidate c, string stage, string label, float flowM3h, SealNoseCfdSettings s,
            bool keepLatestTime = true, TimeSpan? maxWallClock = null, bool halfY = false, string? reuseMeshFromCaseDir = null)
        {
            maxWallClock ??= stage == StageFull ? FullCfdWallClock : CoreCfdWallClock;
            using var sampler = new ProcessTreeRssSampler(HardRamLimitGiB, maxWallClock, EmergencyTotalRamGiB);
            var pt = new V3CfdPoint
            {
                CandidateId = c.Id, Family = c.Family, IsPlatesReference = c.IsPlatesReference, Stage = stage, Label = label, FlowM3h = flowM3h,
                BaseCellSizeMm = s.BaseCellSizeMm, Attempts = 1, HalfYSymmetry = halfY
            };
            var sw = Stopwatch.StartNew();
            // half model: half of the flow per fluid passes the y ≥ 0 half (Δp, HR, EB are intensive → 1:1)
            s.VolumeFlowM3S = flowM3h / 3600f * (halfY ? 0.5f : 1f);
            s.CleanupHeavyFiles = true;
            ProcessTreeRssSampler.ReleaseManagedMemory();
            sampler.Start();
            SealNoseCfdRecord r1 = SolveOnce(repoRoot, stlDir, caseDir, s, reuseMesh: false, halfY: halfY, reuseMeshFromCaseDir: reuseMeshFromCaseDir);
            SealNoseCfdRecord r = r1;
            string? reason = sampler.TimedOut || sampler.Killed ? null : SealNoseCfdRunner.NeedsRetry(r1, s);
            if (reason != null)
            {
                bool meshOk = r1.CellCount > 0 && r1.CfdOrphanInterfaceFaces == 0 && File.Exists(Path.Combine(caseDir, "constant", "hot", "polyMesh", "boundary"));
                SealNoseCfdSettings rs = s.ConservativeRetry();
                rs.VolumeFlowM3S = s.VolumeFlowM3S;
                ProcessTreeRssSampler.ReleaseManagedMemory();
                SealNoseCfdRecord r2 = SolveOnce(repoRoot, stlDir, caseDir, rs, reuseMesh: meshOk, halfY: halfY);
                if (meshOk) r2.CellCount = r1.CellCount;
                pt.Attempts = 2;
                r = !r2.HasCfd && r1.HasCfd ? r1 : r2;
                r.DeviationNote += " | retry: " + reason;
            }
            sampler.Stop();
            pt.PeakChildRamGb = sampler.PeakChildGiB;
            pt.PeakSelfRamGb = sampler.PeakSelfGiB;
            pt.TimedOut = sampler.TimedOut;
            // processor* and intermediate time steps are always deleted; the reconstructed latest time step is kept
            // (3a candidates until winner selection, 3b always) for post-processing / ParaView.
            try { SealNoseCfdRunner.CleanupHeavyFiles(repoRoot, caseDir, keepLatestTime: keepLatestTime && sampler.KillReason == null); } catch { /* best effort */ }
            pt.HeatRecovery = r.CfdHeatRecovery;
            pt.HeatRecoveryHot = r.CfdHeatRecoveryHot;
            pt.PressureDropPa = r.CfdPressureDropPa;
            pt.PressureDropHotPa = r.Metrics.GetValueOrDefault(OpenFoamChtPostProcessor.FluidPressureDropKey("hot"), float.NaN);
            pt.PressureDropColdPa = r.Metrics.GetValueOrDefault(OpenFoamChtPostProcessor.FluidPressureDropKey("cold"), float.NaN);
            pt.TotalHeatW = halfY ? (float.IsFinite(r.CfdTotalHeatTransferW) ? 2f * r.CfdTotalHeatTransferW : float.NaN) : r.CfdTotalHeatTransferW;
            pt.EnergyBalanceErrorPct = r.CfdEnergyBalanceErrorPct;
            pt.OrphanFaces = r.CfdOrphanInterfaceFaces;
            pt.Cells = r.CellCount;
            pt.ResultGrade = r.ResultGrade;
            pt.Error = sampler.KillReason is { } why ? why + Inv($" (attempts {pt.Attempts}, log: {caseDir})") + (r.Error is null ? "" : " | " + r.Error) : r.Error;
            pt.RuntimeSec = sw.Elapsed.TotalSeconds;
            pt.FinishedUtc = Now();
            return pt;
        }

        /// <summary>True when <paramref name="caseDir"/> holds a split CHT mesh (constant/{hot,cold,solid}/polyMesh/boundary).</summary>
        public static bool HasReusableMesh(string? caseDir)
            => caseDir != null && Directory.Exists(caseDir)
               && new[] { "hot", "cold", "solid" }.All(r => File.Exists(Path.Combine(caseDir, "constant", r, "polyMesh", "boundary")));

        /// <summary>Total cell count of a split CHT mesh from the <c>owner</c> headers (<c>nCells:</c> note), 0 if unknown.</summary>
        public static int CountMeshCells(string caseDir)
        {
            int total = 0;
            string constant = Path.Combine(caseDir, "constant");
            if (!Directory.Exists(constant)) return 0;
            foreach (string region in Directory.GetDirectories(constant))
            {
                string owner = Path.Combine(region, "polyMesh", "owner");
                if (!File.Exists(owner)) continue;
                try
                {
                    using var rd = new StreamReader(owner);
                    for (int i = 0; i < 30 && rd.ReadLine() is { } line; i++)
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(line, @"nCells:\s*(\d+)");
                        if (m.Success) { total += int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); break; }
                    }
                }
                catch { /* header unreadable */ }
            }
            return total;
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
            foreach (string d in Directory.GetDirectories(src)) CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        private static SealNoseCfdRecord SolveOnce(string repoRoot, string stlDir, string caseDir, SealNoseCfdSettings s, bool reuseMesh,
            bool halfY = false, string? reuseMeshFromCaseDir = null)
        {
            var rec = new SealNoseCfdRecord { Id = Path.GetFileName(caseDir), BaseCellSizeMm = s.BaseCellSizeMm, SurfaceLevelMax = s.SurfaceLevelMax };
            try
            {
                if (!IsUnder(caseDir, SealNoseCfdRunner.ResultsRoot(repoRoot))) throw new InvalidOperationException($"caseDir '{caseDir}' outside results/.");
                (float dh, float aref, Vector3 seed) = ReadStageDescriptor(stlDir);
                OpenFoamOptions options = BuildXCrossOptions(s, Path.Combine(stlDir, "hot.stl"), Path.Combine(stlDir, "cold.stl"), dh, aref, seed);
                SimulationConfig config = SimulationConfig.CreateDefault();
                config.MpiCores = Math.Max(1, s.MpiCores);
                var runner = new OpenFoamProcessRunner();
                OpenFoamOptions effective;
                bool fromOther = !reuseMesh && reuseMeshFromCaseDir != null && HasReusableMesh(reuseMeshFromCaseDir)
                                 && Path.GetFullPath(reuseMeshFromCaseDir) != Path.GetFullPath(caseDir);
                if (fromOther)
                {
                    // mesh reuse from another flow point: copy constant/ + cht_metadata.json, rewrite 0/ + system/ (no snappyHexMesh)
                    if (Directory.Exists(caseDir)) Directory.Delete(caseDir, true);
                    Directory.CreateDirectory(caseDir);
                    CopyDirectory(Path.Combine(reuseMeshFromCaseDir!, "constant"), Path.Combine(caseDir, "constant"));
                    string meta = Path.Combine(reuseMeshFromCaseDir!, "cht_metadata.json");
                    if (File.Exists(meta)) File.Copy(meta, Path.Combine(caseDir, "cht_metadata.json"), overwrite: true);
                    string decomp = Path.Combine(reuseMeshFromCaseDir!, "system", "decomposeParDict");
                    if (File.Exists(decomp)) { Directory.CreateDirectory(Path.Combine(caseDir, "system")); File.Copy(decomp, Path.Combine(caseDir, "system", "decomposeParDict"), overwrite: true); }
                    effective = options;
                    OpenFoamChtCaseWriter.WriteCase(caseDir, effective, maxSolverIterations: Math.Max(1, s.MaxIterations));
                    if (halfY) ApplyYMinSymmetry(caseDir);
                    rec.CellCount = CountMeshCells(caseDir);
                    rec.CfdOrphanInterfaceFaces = 0;
                    rec.DeviationNote += " | mesh reused from " + Path.GetFileName(reuseMeshFromCaseDir!.TrimEnd(Path.DirectorySeparatorChar));
                }
                else if (reuseMesh)
                {
                    SealNoseCfdRunner.CleanupHeavyFiles(repoRoot, caseDir, keepLatestTime: false);
                    effective = options;
                    OpenFoamChtCaseWriter.WriteCase(caseDir, effective, maxSolverIterations: Math.Max(1, s.MaxIterations));
                    if (halfY) ApplyYMinSymmetry(caseDir);
                    rec.CfdOrphanInterfaceFaces = 0;
                }
                else
                {
                    if (Directory.Exists(caseDir)) Directory.Delete(caseDir, true);
                    Directory.CreateDirectory(caseDir);
                    var request = new MeshRequest(Path.Combine(stlDir, "hot.stl"), 1, 1, config, 1f, caseDir, MaxSolverIterations: Math.Max(1, s.MaxIterations));
                    OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);
                    effective = info.EffectiveOptions ?? options;
                    ChtMeshResult mesh = OpenFoamChtMesher.Run(caseDir, effective, runner, config.MpiCores);
                    rec.CellCount = mesh.TotalCells;
                    rec.CfdOrphanInterfaceFaces = mesh.InterfaceAudit?.OrphanFaces ?? -1;
                    if (!mesh.Success) throw new InvalidOperationException($"CHT meshing failed: {mesh.FailureReason}");
                    if (halfY) ApplyYMinSymmetry(caseDir);
                }
                var model = new ModelRecord();
                new OpenFoamSimpleSolver(effective, runner).Solve(caseDir, model, config, caseDir);
                foreach (var kv in model.PassiveParameters) rec.Metrics[kv.Key] = kv.Value;
                float G(string k) => rec.Metrics.TryGetValue(k, out float v) ? v : float.NaN;
                rec.CfdHeatRecovery = G(OpenFoamChtPostProcessor.HeatRecoveryKey);
                rec.CfdHeatRecoveryHot = G(OpenFoamChtPostProcessor.HeatRecoveryHotKey);
                rec.CfdTotalHeatTransferW = G(OpenFoamChtPostProcessor.TotalFluidQKey);
                rec.CfdEnergyBalanceErrorPct = G(OpenFoamChtPostProcessor.EnergyBalanceErrorKey);
                if (float.IsFinite(G(OpenFoamChtPostProcessor.OrphanFacesKey))) rec.CfdOrphanInterfaceFaces = (int)G(OpenFoamChtPostProcessor.OrphanFacesKey);
                float dp = new[] { G(OpenFoamChtPostProcessor.FluidPressureDropKey("hot")), G(OpenFoamChtPostProcessor.FluidPressureDropKey("cold")) }
                    .Where(float.IsFinite).DefaultIfEmpty(float.NaN).Max();
                rec.CfdPressureDropPa = float.IsFinite(dp) ? dp : G(OpenFoamChtPostProcessor.PressureDropKey);
                var cfg = new ResultGradeReport(ResultGrading.Exploration, new[] { "SealNose V3 custom CHT mesh settings (not a *:StandardFine preset)" });
                rec.ResultGrade = ResultGrading.ForResult(cfg, rec.Metrics, solveSucceeded: !model.SimulationFailed, feasible: !model.SimulationFailed).Grade;
                if (model.SimulationFailed) rec.Error = "Solver failed: " + model.FailureReason;
            }
            catch (Exception ex) { rec.Error = ex.GetType().Name + ": " + ex.Message; }
            return rec;
        }

        /// <summary>Base CFD settings of Phase 5 (K2b pruning + GAMG via <see cref="SealNoseCfdRunner.BuildOptions"/>, levels [1, 1], 8 MPI).</summary>
        public static SealNoseCfdSettings Phase5Settings(float baseCellMm, bool full) => new SealNoseCfdSettings
        {
            BaseCellSizeMm = baseCellMm, SurfaceLevelMin = 1, SurfaceLevelMax = 1, MpiCores = 8, MaxIterations = full ? 1200 : 1000,
            FullPart = false, AmbientRegion = false, CleanupHeavyFiles = true, KeepFinalTimeStep = false
        }.ApplyEnvOverrides();

        // ============================================================================================================= Phase 5a

        /// <summary>
        /// Phase 5a: RAM-safe mesh pilot of the best candidate (core 3a and full part 3b) with the automatic §6.2 ladder
        /// (1.4 → 1.6 → 1.8 → 2.0 mm while gap ≥ 5 and wall ≥ 1 surface cells; full part still &gt; 18 GiB → split
        /// head/foot fallback). Writes <c>phase5/mesh_pilot.json</c>.
        /// </summary>
        public static V3MeshPilotResult RunMeshPilot(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            List<V3CfdCandidate> cands = LoadCandidates(repoRoot, log);
            V3CfdCandidate best = cands.FirstOrDefault(c => !c.IsPlatesReference) ?? cands[0];
            (float gap, float wall) = GapAndWall(best);
            var res = new V3MeshPilotResult { GeneratedUtc = Now(), CandidateId = best.Id, Family = best.Family, GapMm = gap, WallMm = wall };
            XCrossAssemblySdfs a = BuildAssembly(best, LoadHull(repoRoot));
            string root = Path.Combine(Phase5Dir(repoRoot), "mesh_pilot");

            foreach ((string stage, int maxCells) in new[] { (StageCore, MaxCellsCore), (StageFull, MaxCellsFull) })
            {
                string stlDir = Path.Combine(root, "stl", stage);
                log($"[v3-p5a] {best.Id} {stage}: exporting fluid STLs ...");
                ExportStageStls(a, stage, stlDir, PilotExportVoxelMm, gap, wall);
                float chosen = BaseCellLadderMm[0];
                bool ok = false;
                foreach (float baseMm in BaseCellLadderMm)
                {
                    SealNoseCfdSettings s = Phase5Settings(baseMm, stage == StageFull);
                    float surf = baseMm / MathF.Pow(2f, s.SurfaceLevelMax);
                    bool resolution = gap / surf >= MinGapCells && wall / surf >= MinWallCells;
                    if (baseMm > BaseCellLadderMm[0] && !resolution)
                    {
                        res.Notes.Add(Inv($"{stage}: {baseMm:F1} mm would leave {gap / surf:F1} gap / {wall / surf:F1} wall cells (< {MinGapCells}/{MinWallCells}) → ladder stopped."));
                        break;
                    }
                    log(Inv($"[v3-p5a] {stage}: mesh-only @ {baseMm:F1} mm, levels [{s.SurfaceLevelMin},{s.SurfaceLevelMax}] ..."));
                    V3MeshAttempt att = RunMeshOnly(repoRoot, stlDir, Path.Combine(root, "cases", Inv($"{stage}_{baseMm:F1}")), stage, s, gap, wall);
                    att.WithinLimits = att.MeshSuccess && att.OrphanFaces == 0 && att.Cells <= maxCells
                                       && !(att.PeakChildRamGb > SoftRamLimitGiB) && !att.KilledAtHardLimit && !att.TimedOut;
                    res.Attempts.Add(att);
                    SaveJson(MeshPilotJson(repoRoot), res);
                    log(Inv($"[v3-p5a] {stage} @ {baseMm:F1} mm: {att.Cells:N0} cells, orphans {att.OrphanFaces}, peak child/self RAM {att.PeakChildRamGb:F2}/{att.PeakSelfRamGb:F2} GiB, gap {att.GapCells:F1} cells → {(att.WithinLimits ? "OK" : "over limit / failed")} {att.Error}"));
                    chosen = baseMm;
                    if (att.WithinLimits) { ok = true; break; }
                    if (att.MeshSuccess && att.OrphanFaces != 0) { res.Notes.Add($"{stage}: orphan faces {att.OrphanFaces} at {baseMm:F1} mm — coarsening cannot fix the interface; ladder continued."); }
                }
                if (stage == StageCore) { res.ChosenBaseCellSizeMmCore = chosen; res.CoreWithinLimits = ok; }
                else
                {
                    res.ChosenBaseCellSizeMmFull = chosen;
                    res.FullWithinLimits = ok;
                    res.UseSplitHeadFootFallback = !ok;
                    if (!ok) res.Notes.Add("Plan §6.2 fallback: full part 3b exceeds the 18 GiB / 15 M cell budget (or failed) → coupled core 3a + separately computed head A and foot C (pressure drop) instead of one A+B+C CHT. Deviation documented.");
                }
                if (!ok && stage == StageCore) res.Notes.Add("Core 3a did not fit the budget at any admissible base cell size → the coarsest admissible one is used and flagged.");
                SaveJson(MeshPilotJson(repoRoot), res);
            }
            try { if (Directory.Exists(Path.Combine(root, "cases"))) Directory.Delete(Path.Combine(root, "cases"), true); } catch { /* best effort */ }
            SaveJson(MeshPilotJson(repoRoot), res);
            log(Inv($"[v3-p5a] chosen: core {res.ChosenBaseCellSizeMmCore:F1} mm ({res.CoreWithinLimits}), full {res.ChosenBaseCellSizeMmFull:F1} mm ({res.FullWithinLimits}), split fallback {res.UseSplitHeadFootFallback}"));
            return res;
        }

        public static V3MeshPilotResult LoadMeshPilot(string repoRoot)
        {
            string p = MeshPilotJson(repoRoot);
            return File.Exists(p) ? JsonSerializer.Deserialize<V3MeshPilotResult>(File.ReadAllText(p), Json) ?? new V3MeshPilotResult() : new V3MeshPilotResult { Notes = { "mesh_pilot.json missing → 1.4 mm default" } };
        }

        // ============================================================================================================= Phase 5b

        /// <summary>Δp(Q) = a·Q + b·Q² through two CFD points (exact interpolation).</summary>
        public static DeltaPCurve FitDeltaPCurve(double q1, double dp1, double q2, double dp2)
        {
            if (!(q1 > 0 && q2 > 0) || Math.Abs(q2 - q1) < 1e-9) throw new ArgumentException("Two distinct positive flows are required.");
            double b = (dp2 / q2 - dp1 / q1) / (q2 - q1);
            double a = dp1 / q1 - b * q1;
            return new DeltaPCurve(a, b);
        }

        /// <summary>Two CFD flows around the macro operating point (0.85 / 1.15 · Q_pred, at least 4 m³/h apart, ≥ 3 m³/h).</summary>
        public static (float Q1, float Q2) FlowPair(double qPred)
        {
            double q = double.IsFinite(qPred) && qPred > 0 ? qPred : 15.0;
            double q1 = FlowSpreadLow * q, q2 = FlowSpreadHigh * q;
            if (q2 - q1 < MinFlowSeparationM3h) { q1 = q - 0.5 * MinFlowSeparationM3h; q2 = q + 0.5 * MinFlowSeparationM3h; }
            if (q1 < 3.0) { q2 += 3.0 - q1; q1 = 3.0; }
            return ((float)Math.Round(q1, 2), (float)Math.Round(q2, 2));
        }

        /// <summary>
        /// CFD fan operating point: intersection of the fitted part curve (+ quadratic duct loss) with the stable fan
        /// characteristic; HR is interpolated linearly in Q between the CFD points, recovered heat = HR·ṁ_cold·c_p·ΔT.
        /// </summary>
        public static V3CfdOperatingPoint CfdOperatingPoint(FanCurve fan, double q1, double dp1, double hr1, double q2, double dp2, double hr2, float ductLossAt25 = DuctLossAt25M3hPa)
        {
            DeltaPCurve c = FitDeltaPCurve(q1, dp1, q2, dp2);
            FanOperatingPoint op = fan.SolveOperatingPoint(q => (float)Math.Max(0.0, c.Evaluate(q)), ductLossAt25);
            double q = op.QM3h;
            double t = Math.Abs(q2 - q1) > 1e-9 ? (q - q1) / (q2 - q1) : 0.0;
            double hr = hr1 + t * (hr2 - hr1);
            double mdot = q / 3600.0 * MacroAir.RhoCold;
            double w = hr * mdot * MacroAir.Cp * (MacroAir.HotInletK - MacroAir.ColdInletK);
            bool extra = q < Math.Min(q1, q2) - 1e-6 || q > Math.Max(q1, q2) + 1e-6;
            return new V3CfdOperatingPoint(q, op.PartPressureDropPa, op.DuctPressureDropPa, op.FanPressurePa, hr, w, op.InStallZone, extra, c.A, c.B);
        }

        /// <summary>
        /// Phase 5b: the 3 finalists + plates_y, each at two flows around its macro fan point (core 3a, resumable after
        /// every single run), quadratic Δp fit → CFD fan operating point, V3 winner on the CFD Pareto front (HR ≥ 0.50,
        /// |EB| ≤ 2 %, 0 orphans). Writes <c>cfd_3a_results.json</c> and <c>winner_3a.json</c>.
        /// </summary>
        public static Dictionary<string, object?> RunStage3aCoreCfd(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            List<V3CfdCandidate> cands = LoadCandidates(repoRoot, log);
            V3MeshPilotResult pilot = LoadMeshPilot(repoRoot);
            FanCurve fan = SealNoseMacroSolver.LoadFan(SealNoseV3OptimizerRunner.ProjectDir(repoRoot));
            IHullStyle hull = LoadHull(repoRoot);
            string json = Cfd3aJson(repoRoot);
            List<V3CfdPoint> points = LoadPoints(json);
            string root = Path.Combine(Phase5Dir(repoRoot), "cfd_3a");

            // #1 non-plates finalist: full core (+ half-model validation); other non-plates finalists: y ≥ 0 half model
            string? primaryId = cands.FirstOrDefault(c => !c.IsPlatesReference)?.Id;
            Dictionary<string, object?>? halfValidation = null;
            foreach (V3CfdCandidate c in cands)
            {
                if (!double.IsFinite(c.MacroQM3h))
                {
                    try { EvaluateMacro(repoRoot, c); }
                    catch (Exception ex) { log($"[v3-p5b] {c.Id}: macro evaluation failed ({ex.Message}) → 15 m³/h centre."); }
                }
                (float q1, float q2) = FlowPair(c.MacroQM3h);
                bool primary = c.Id == primaryId;
                bool half = !c.IsPlatesReference && !primary;
                string KeyOf(float q) => new V3CfdPoint { CandidateId = c.Id, Stage = StageCore, FlowM3h = q }.Key;
                // resume: an existing half-model point or a full-core OOM at q1 of #1 → half model
                if (points.Any(p => p.CandidateId == c.Id && p.Stage == StageCore && p.HalfYSymmetry)) half = true;
                if (primary && points.Any(p => p.Key == KeyOf(q1) && !p.HalfYSymmetry && IsOomKill(p.Error))) half = true;
                string? prevCase = null;
                foreach ((float q, string label) in new[] { (q1, "low"), (q2, "high") })
                {
                    string key = KeyOf(q);
                    string CaseOf(bool h) => Path.Combine(root, "cases", h ? Inv($"{c.Id}_halfY_{q:F2}") : Inv($"{c.Id}_{q:F2}"));
                    V3CfdPoint? done = points.FirstOrDefault(p => p.Key == key && p.HasCfd);
                    if (done != null) { prevCase = CaseOf(done.HalfYSymmetry); log($"[v3-p5b] {key}: done, skipped."); continue; }
                    V3CfdPoint pt = Run3aPoint(c, q, label, half, prevCase);
                    if (primary && !half && label == "low" && IsOomKill(pt.Error))
                    {
                        log(Inv($"[v3-p5b] {c.Id}: full core OOM at {q:F2} m³/h ({pt.Error}) → automatic fallback to the y ≥ 0 half model."));
                        half = true;
                        points.RemoveAll(p => p.Key == key);
                        points.Add(pt);
                        SavePoints(json, points, cands);
                        pt = Run3aPoint(c, q, label, true, null);
                    }
                    points.RemoveAll(p => p.Key == key);
                    points.Add(pt);
                    SavePoints(json, points, cands);
                    prevCase = HasReusableMesh(CaseOf(half)) ? CaseOf(half) : null;
                    log(Inv($"[v3-p5b] {key}{(half ? " (halfY)" : "")}: HR {pt.HeatRecovery:F4}, Δp {pt.PressureDropPa:F2} Pa, EB {pt.EnergyBalanceErrorPct:F2} %, orphans {pt.OrphanFaces}, {pt.Cells:N0} cells, {pt.RuntimeSec:F0} s {pt.Error}"));
                }

                // reviewer requirement: direct full-vs-half validation on #1 at q1
                V3CfdPoint? fullLo = points.FirstOrDefault(p => p.Key == KeyOf(q1) && p.HasCfd && !p.HalfYSymmetry);
                if (primary && fullLo != null)
                {
                    string vKey = new V3CfdPoint { CandidateId = c.Id, Stage = StageCoreHalfYValidation, FlowM3h = q1 }.Key;
                    V3CfdPoint? hv = points.FirstOrDefault(p => p.Key == vKey && p.HasCfd);
                    if (hv == null)
                    {
                        hv = Run3aPoint(c, q1, "halfY_validation", true, null, StageCoreHalfYValidation);
                        points.RemoveAll(p => p.Key == vKey);
                        points.Add(hv);
                        SavePoints(json, points, cands);
                        log(Inv($"[v3-p5b] {vKey}: HR {hv.HeatRecovery:F4}, Δp {hv.PressureDropPa:F2} Pa, EB {hv.EnergyBalanceErrorPct:F2} % {hv.Error}"));
                    }
                    halfValidation = HalfModelValidation(fullLo, hv);
                }
            }

            V3CfdPoint Run3aPoint(V3CfdCandidate c, float q, string label, bool halfY, string? reuseFrom, string stage = StageCore)
            {
                string stlDir = Path.Combine(root, "stl", halfY ? c.Id + "_halfY" : c.Id);
                if (!File.Exists(Path.Combine(stlDir, "descriptor.json")))
                {
                    (float gap, float wall) = GapAndWall(c);
                    ExportStageStls(BuildAssembly(c, hull), StageCore, stlDir, PilotExportVoxelMm, gap, wall, halfY);
                }
                string caseDir = Path.Combine(root, "cases", halfY ? Inv($"{c.Id}_halfY_{q:F2}") : Inv($"{c.Id}_{q:F2}"));
                if (reuseFrom != null && Path.GetFullPath(reuseFrom) == Path.GetFullPath(caseDir)) reuseFrom = null;
                log(Inv($"[v3-p5b] {c.Id} core 3a{(halfY ? " y≥0 half model" : " full")} @ {q:F2} m³/h ({label}, Q_pred {c.MacroQM3h:F2}){(reuseFrom != null ? ", mesh reused" : "")} ..."));
                return RunChtPoint(repoRoot, stlDir, caseDir, c, stage, label, q, Phase5Settings(pilot.ChosenBaseCellSizeMmCore, false),
                    maxWallClock: halfY ? Stage3aHalfWallClock : Stage3aFullWallClock, halfY: halfY, reuseMeshFromCaseDir: reuseFrom);
            }

            // fits + operating points + winner
            var rows = new List<Dictionary<string, object?>>();
            foreach (V3CfdCandidate c in cands)
            {
                List<V3CfdPoint> cp = points.Where(p => p.CandidateId == c.Id && p.Stage == StageCore && p.HasCfd).OrderBy(p => p.FlowM3h).ToList();
                var row = new Dictionary<string, object?> { ["Id"] = c.Id, ["Family"] = c.Family, ["IsPlatesReference"] = c.IsPlatesReference, ["MacroQM3h"] = c.MacroQM3h,
                    ["MacroRecoveredHeatW"] = c.MacroRecoveredHeatW, ["MacroHeatRecovery"] = c.MacroHeatRecovery, ["Points"] = cp.Count,
                    ["HalfYSymmetry"] = cp.Any(p => p.HalfYSymmetry) };
                if (cp.Count >= 2)
                {
                    V3CfdPoint lo = cp.First(), hi = cp.Last();
                    V3CfdOperatingPoint op = CfdOperatingPoint(fan, lo.FlowM3h, lo.PressureDropPa, lo.HeatRecovery, hi.FlowM3h, hi.PressureDropPa, hi.HeatRecovery);
                    bool gates = lo.PassesGates && hi.PassesGates && op.HeatRecovery >= MinHeatRecoveryGate;
                    row["OperatingPoint"] = op;
                    row["PassesGates"] = gates;
                    row["MaxAbsEnergyBalancePct"] = Math.Max(MathF.Abs(lo.EnergyBalanceErrorPct), MathF.Abs(hi.EnergyBalanceErrorPct));
                    row["Orphans"] = Math.Max(lo.OrphanFaces, hi.OrphanFaces);
                    DeltaPCurve fit = FitDeltaPCurve(lo.FlowM3h, lo.PressureDropPa, hi.FlowM3h, hi.PressureDropPa);
                    double t15 = (V2ComparisonFlowM3h - lo.FlowM3h) / Math.Max(1e-9, hi.FlowM3h - lo.FlowM3h);
                    row["CoreAt15M3h"] = new { PressureDropPa = fit.Evaluate(V2ComparisonFlowM3h), HeatRecovery = lo.HeatRecovery + t15 * (hi.HeatRecovery - lo.HeatRecovery), Extrapolated = t15 < 0 || t15 > 1 };
                }
                rows.Add(row);
            }
            var usable = rows.Where(r => r.ContainsKey("OperatingPoint")).ToList();
            List<Dictionary<string, object?>> nonPlates = usable.Where(r => !(bool)r["IsPlatesReference"]!).ToList();
            if (nonPlates.Count == 0)
            {
                // no silent plates_y winner fallback
                SavePoints(json, points, cands, new Dictionary<string, object?>
                {
                    ["GeneratedUtc"] = Now(), ["Phase"] = "v3_phase5_cfd_3a", ["Candidates"] = rows, ["WinnerId"] = null,
                    ["HalfModelValidation"] = halfValidation,
                    ["Note"] = "no non-plates finalist produced 2 valid CFD points — plates_y reference NOT promoted"
                });
                throw new InvalidOperationException("Stage 3a: no non-plates finalist produced 2 valid CFD points — refusing to promote plates_y reference as V3 winner.");
            }
            List<Dictionary<string, object?>> pool = nonPlates.Where(r => (bool)r["PassesGates"]!).ToList();
            bool gatesMet = pool.Count > 0;
            if (!gatesMet) pool = nonPlates;
            V3CfdOperatingPoint Op(Dictionary<string, object?> r) => (V3CfdOperatingPoint)r["OperatingPoint"]!;
            var front = pool.Where(x => !pool.Any(y => !ReferenceEquals(x, y) && Op(y).RecoveredHeatW >= Op(x).RecoveredHeatW && Op(y).HeatRecovery >= Op(x).HeatRecovery
                                                     && (Op(y).RecoveredHeatW > Op(x).RecoveredHeatW || Op(y).HeatRecovery > Op(x).HeatRecovery))).ToList();
            Dictionary<string, object?>? win = front.OrderByDescending(r => Op(r).RecoveredHeatW).FirstOrDefault();
            bool winIsHalf = win != null && (bool)(win["HalfYSymmetry"] ?? false);
            bool rankingUncertain = false;
            string halfErrorNote = halfValidation == null
                ? "Half-model validation unavailable (error unknown — full-core #1 did not complete validation pair)."
                : "Half-model error measured on hybrid_morph #1 (lower bound for chiral TPMS families).";
            if (winIsHalf)
            {
                if (halfValidation == null || !(bool)(halfValidation["HalfValid"] ?? false))
                {
                    rankingUncertain = true;
                    halfErrorNote = "RankingUncertain: half-model winner selected without valid full-vs-half validation (error unknown); cross-check Stage 3b full-core against full-core #1.";
                }
                else
                {
                    double errHrPts = Math.Abs(Convert.ToDouble(halfValidation["DeltaHrPctPts"], CultureInfo.InvariantCulture));
                    double errDpPct = Math.Abs(Convert.ToDouble(halfValidation["DeltaDpRelPct"], CultureInfo.InvariantCulture));
                    Dictionary<string, object?>? bestFull = nonPlates.Where(r => !(bool)(r["HalfYSymmetry"] ?? false)).OrderByDescending(r => Op(r).RecoveredHeatW).FirstOrDefault();
                    if (bestFull != null)
                    {
                        double marginHrPts = Math.Abs(Op(win!).HeatRecovery - Op(bestFull).HeatRecovery) * 100.0;
                        double marginQRelPct = Math.Abs(Op(win!).RecoveredHeatW - Op(bestFull).RecoveredHeatW) / Math.Max(1e-6, Op(bestFull).RecoveredHeatW) * 100.0;
                        if (marginHrPts <= errHrPts || marginQRelPct <= errDpPct)
                        {
                            rankingUncertain = true;
                            halfErrorNote = Inv($"RankingUncertain: half-model winner margin (ΔHR {marginHrPts:F2} pp, ΔQ {marginQRelPct:F1} %) is within measured half-vs-full error band (|ΔHR| {errHrPts:F2} pp, |ΔΔp| {errDpPct:F1} %, lower bound for chiral TPMS); cross-check Stage 3b full-core against full-core #1.");
                        }
                    }
                }
            }
            var summary = new Dictionary<string, object?>
            {
                ["GeneratedUtc"] = Now(), ["Phase"] = "v3_phase5_cfd_3a", ["BaseCellSizeMm"] = pilot.ChosenBaseCellSizeMmCore,
                ["FanProfile"] = fan.Name, ["DuctLossAt25M3hPa"] = DuctLossAt25M3hPa,
                ["Gates"] = new { MinHeatRecovery = MinHeatRecoveryGate, MaxEnergyBalancePct, Orphans = 0, Met = gatesMet },
                ["Candidates"] = rows, ["ParetoFront"] = front.Select(r => r["Id"]).ToList(),
                ["WinnerId"] = win?["Id"],
                ["HalfModelValidation"] = halfValidation,
                ["RankingUncertain"] = rankingUncertain,
                ["HalfModelErrorNote"] = halfErrorNote,
                ["Note"] = gatesMet ? "winner = max CFD recovered heat on the CFD Pareto front (RecoveredHeatW_op, HR_op) of the gated finalists"
                                    : "NO finalist met all gates (HR ≥ 0.50, |EB| ≤ 2 %, 0 orphans) — best usable finalist chosen and flagged"
            };
            if (win != null)
            {
                V3CfdCandidate wc = cands.First(c => c.Id == (string)win["Id"]!);
                summary["Winner"] = new { wc.Id, wc.Family, wc.Seed, wc.Parameters, OperatingPoint = Op(win), GatesMet = gatesMet, wc.MacroQM3h, wc.MacroRecoveredHeatW, wc.MacroHeatRecovery };
                SaveJson(Winner3aJson(repoRoot), summary);
                log(Inv($"[v3-p5b] WINNER {wc.Id}: Q_op {Op(win).QM3h:F2} m³/h, Δp_op {Op(win).PartPressureDropPa:F2} Pa, HR_op {Op(win).HeatRecovery:P1}, {Op(win).RecoveredHeatW:F1} W (gates {(gatesMet ? "met" : "NOT met")})"));
            }
            else log("[v3-p5b] no candidate with two valid CFD points — winner_3a.json not written.");
            // keep the latest time step only for the 3a winner; non-winner cases lose it after selection
            string casesRoot = Path.Combine(root, "cases");
            if (win != null && Directory.Exists(casesRoot))
                foreach (string dir in Directory.GetDirectories(casesRoot))
                    if (!Path.GetFileName(dir).StartsWith((string)win["Id"]! + "_", StringComparison.Ordinal))
                        try { SealNoseCfdRunner.CleanupHeavyFiles(repoRoot, dir, keepLatestTime: false); } catch { /* best effort */ }
            SavePoints(json, points, cands, summary);
            return summary;
        }

        // ============================================================================================================= Phase 5c

        /// <summary>
        /// Phase 5c: the V3 winner as full part (A+B+C, or the documented §6.2 split: core + head A + foot C with summed
        /// Δp) at the CFD fan operating point and at the 15 m³/h V2 comparison point. Writes <c>cfd_3b_results.json</c>.
        /// </summary>
        public static Dictionary<string, object?> RunStage3bFullCfd(string repoRoot, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            if (!File.Exists(Winner3aJson(repoRoot))) throw new FileNotFoundException("Run v3_phase5_cfd_3a first.", Winner3aJson(repoRoot));
            (V3CfdCandidate w, double qOp) = LoadWinner3a(repoRoot);
            V3MeshPilotResult pilot = LoadMeshPilot(repoRoot);
            IHullStyle hull = LoadHull(repoRoot);
            XCrossAssemblySdfs a = BuildAssembly(w, hull);
            (float gap, float wall) = GapAndWall(w);
            string json = Cfd3bJson(repoRoot);
            List<V3CfdPoint> points = LoadPoints(json);
            string root = Path.Combine(Phase5Dir(repoRoot), "cfd_3b");
            bool split = pilot.UseSplitHeadFootFallback;
            string[] stages = split ? new[] { StageCore, StageHead, StageFoot } : new[] { StageFull };
            var flows = new[] { ((float)Math.Round(qOp, 2), "fan_operating_point"), (V2ComparisonFlowM3h, "v2_comparison_15m3h") };

            bool coreHalfFallback = false;
            string cases3a = Path.Combine(Phase5Dir(repoRoot), "cfd_3a", "cases");
            foreach (string stage in stages)
            {
                bool half = false;
                if (stage == StageCore)
                {
                    // resume: an existing half-model core point or a full-core OOM → half model
                    half = points.Any(p => p.CandidateId == w.Id && p.Stage == StageCore && (p.HalfYSymmetry || IsOomKill(p.Error)));
                    coreHalfFallback = half;
                }
                string? prevCase = null;
                if (stage == StageCore && !half && Directory.Exists(cases3a))
                    // the 3a winner's full-core mesh (same core STL export) can be reused directly
                    prevCase = Directory.GetDirectories(cases3a, w.Id + "_*")
                        .Where(d => !Path.GetFileName(d).StartsWith(w.Id + "_halfY_", StringComparison.Ordinal) && HasReusableMesh(d))
                        .OrderBy(d => d, StringComparer.Ordinal).FirstOrDefault();
                foreach ((float q, string label) in flows)
                {
                    string key = new V3CfdPoint { CandidateId = w.Id, Stage = stage, FlowM3h = q }.Key;
                    string CaseOf(bool h) => Path.Combine(root, "cases", Inv($"{w.Id}_{stage}{(h ? "_halfY" : "")}_{q:F2}"));
                    V3CfdPoint? done = points.FirstOrDefault(p => p.Key == key && p.HasCfd);
                    if (done != null)
                    {
                        if (HasReusableMesh(CaseOf(done.HalfYSymmetry))) prevCase = CaseOf(done.HalfYSymmetry);
                        log($"[v3-p5c] {key}: done, skipped.");
                        continue;
                    }
                    V3CfdPoint pt = Run3bPoint(stage, q, label, half, prevCase);
                    if (stage == StageCore && !half && IsOomKill(pt.Error))
                    {
                        log(Inv($"[v3-p5c] {w.Id} core: full core OOM ({pt.Error}) → automatic fallback to the y ≥ 0 half model (CoreHalfYSymmetryFallback)."));
                        half = coreHalfFallback = true;
                        points.RemoveAll(p => p.Key == key);
                        points.Add(pt);
                        SavePoints(json, points, null);
                        pt = Run3bPoint(stage, q, label, true, null);
                    }
                    points.RemoveAll(p => p.Key == key);
                    points.Add(pt);
                    SavePoints(json, points, null);
                    prevCase = HasReusableMesh(CaseOf(half)) ? CaseOf(half) : null;
                    log(Inv($"[v3-p5c] {key}{(half ? " (halfY)" : "")}: HR {pt.HeatRecovery:F4}, Δp {pt.PressureDropPa:F2} Pa, EB {pt.EnergyBalanceErrorPct:F2} %, orphans {pt.OrphanFaces} {pt.Error}"));
                }
            }

            V3CfdPoint Run3bPoint(string stage, float q, string label, bool halfY, string? reuseFrom)
            {
                string stlDir = Path.Combine(root, "stl", w.Id, halfY ? stage + "_halfY" : stage);
                if (!File.Exists(Path.Combine(stlDir, "descriptor.json"))) ExportStageStls(a, stage, stlDir, PilotExportVoxelMm, gap, wall, halfY);
                string caseDir = Path.Combine(root, "cases", Inv($"{w.Id}_{stage}{(halfY ? "_halfY" : "")}_{q:F2}"));
                if (reuseFrom != null && Path.GetFullPath(reuseFrom) == Path.GetFullPath(caseDir)) reuseFrom = null;
                float baseMm = stage == StageFull ? pilot.ChosenBaseCellSizeMmFull : pilot.ChosenBaseCellSizeMmCore;
                log(Inv($"[v3-p5c] {w.Id} {stage}{(halfY ? " y≥0 half model" : "")} @ {q:F2} m³/h ({label}), base {baseMm:F1} mm{(reuseFrom != null ? ", mesh reused from " + Path.GetFileName(reuseFrom) : "")} ..."));
                return RunChtPoint(repoRoot, stlDir, caseDir, w, stage, label, q, Phase5Settings(baseMm, stage == StageFull),
                    maxWallClock: Stage3bWallClock, halfY: halfY, reuseMeshFromCaseDir: reuseFrom);
            }

            // combine + V2 / plates_y comparison
            object Combined(float q)
            {
                List<V3CfdPoint> ps = stages.Select(s => points.FirstOrDefault(p => p.CandidateId == w.Id && p.Stage == s && Math.Abs(p.FlowM3h - q) < 0.006f)).Where(p => p != null).Cast<V3CfdPoint>().ToList();
                V3CfdPoint? heat = ps.FirstOrDefault(p => p.Stage is StageFull or StageCore);
                double dpSum = ps.All(p => p.HasCfd) && ps.Count == stages.Length ? ps.Sum(p => p.PressureDropPa) : double.NaN;
                return new
                {
                    FlowM3h = q, HeatRecovery = heat?.HeatRecovery ?? float.NaN, PressureDropPa = dpSum,
                    EnergyBalanceErrorPct = heat?.EnergyBalanceErrorPct ?? float.NaN, OrphanFaces = ps.Count == 0 ? -1 : ps.Max(p => p.OrphanFaces),
                    Stages = ps.Select(p => new { p.Stage, p.HeatRecovery, p.PressureDropPa, p.EnergyBalanceErrorPct, p.OrphanFaces, p.Cells, p.Error }).ToList(),
                    Method = split ? "§6.2 split: HR from coupled core 3a; Δp = Δp_A + Δp_B(core incl. 2×20 mm stubs) + Δp_C (stubs counted once more → slightly conservative)" : "full part A+B+C CHT"
                };
            }
            object? platesRef = null;
            if (File.Exists(Winner3aJson(repoRoot)))
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(Winner3aJson(repoRoot)));
                foreach (JsonElement r in d.RootElement.GetProperty("Candidates").EnumerateArray())
                    if (r.TryGetProperty("IsPlatesReference", out JsonElement ip) && ip.ValueKind == JsonValueKind.True && r.TryGetProperty("CoreAt15M3h", out JsonElement c15))
                        platesRef = new { Id = r.GetProperty("Id").GetString(), CoreAt15M3h = JsonSerializer.Deserialize<object>(c15.GetRawText()), Note = "plates_y core 3a, interpolated / extrapolated from its two CFD points" };
            }
            var summary = new Dictionary<string, object?>
            {
                ["GeneratedUtc"] = Now(), ["Phase"] = "v3_phase5_cfd_3b", ["WinnerId"] = w.Id, ["Family"] = w.Family,
                ["UseSplitHeadFootFallback"] = split, ["BaseCellSizeMm"] = split ? pilot.ChosenBaseCellSizeMmCore : pilot.ChosenBaseCellSizeMmFull,
                ["AtFanOperatingPoint"] = Combined((float)Math.Round(qOp, 2)),
                ["At15M3h"] = Combined(V2ComparisonFlowM3h),
                ["V2Reference"] = new { FlowM3h = V2ComparisonFlowM3h, HeatRecovery = V2HeatRecovery, PressureDropPa = V2PressureDropPa, Source = "V2 Phase 3.4 full-part CHT winner" },
                ["PlatesYReference"] = platesRef,
                ["CoreHalfYSymmetryFallback"] = coreHalfFallback,
                ["Deviation"] = split ? string.Join(" ", pilot.Notes) : ""
            };
            SavePoints(json, points, null, summary);
            log($"[v3-p5c] summary written ({(split ? "split head/foot fallback" : "full part")}).");
            return summary;
        }

        /// <summary>Winner of <c>winner_3a.json</c> and its CFD operating flow.</summary>
        public static (V3CfdCandidate Winner, double QOpM3h) LoadWinner3a(string repoRoot)
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(Winner3aJson(repoRoot)));
            JsonElement w = d.RootElement.GetProperty("Winner");
            V3CfdCandidate c = FromJson(w, "phase5/winner_3a.json", false);
            double q = w.GetProperty("OperatingPoint").GetProperty("QM3h").GetDouble();
            return (c, q);
        }

        public static List<V3CfdPoint> LoadPoints(string json)
        {
            if (!File.Exists(json)) return new List<V3CfdPoint>();
            try
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(json));
                return d.RootElement.TryGetProperty("Points", out JsonElement p) ? JsonSerializer.Deserialize<List<V3CfdPoint>>(p.GetRawText(), Json) ?? new() : new();
            }
            catch (JsonException) { return new List<V3CfdPoint>(); }
        }

        private static void SavePoints(string json, List<V3CfdPoint> points, List<V3CfdCandidate>? cands, Dictionary<string, object?>? summary = null)
        {
            Dictionary<string, object?>? old = null;
            if (summary == null && File.Exists(json))
            {
                try
                {
                    using JsonDocument d = JsonDocument.Parse(File.ReadAllText(json));
                    if (d.RootElement.TryGetProperty("Summary", out JsonElement s)) old = JsonSerializer.Deserialize<Dictionary<string, object?>>(s.GetRawText(), Json);
                }
                catch (JsonException) { /* rewritten */ }
            }
            SaveJson(json, new { GeneratedUtc = Now(), Candidates = cands, Points = points, Summary = summary ?? old });
        }

        // ============================================================================================================= Phase 6

        /// <summary>Phase 6 winner: winner_3a.json, else SEALNOSE_VARIANT (variant_spec path / inline JSON / family name), else the best candidate.</summary>
        public static V3CfdCandidate LoadPhase6Winner(string repoRoot, string? variant, Action<string> log)
        {
            if (!string.IsNullOrWhiteSpace(variant) && variant.Trim() != SealNoseFinalExporter.DefaultVariantId)
            {
                string v = variant.Trim();
                if (v.StartsWith('{') || File.Exists(v))
                {
                    SealNoseVariantSpec s = v.StartsWith('{') ? JsonSerializer.Deserialize<SealNoseVariantSpec>(v, Json)! : SealNoseVariantSpec.Load(v);
                    return new V3CfdCandidate { Id = "variant_" + SealNoseV3Families.BaseFamily(s.Family), Family = s.Family, Seed = s.Seed, Parameters = s.Parameters, Source = "SEALNOSE_VARIANT" };
                }
                if (SealNoseV3Families.IsFamily(v))
                    return new V3CfdCandidate { Id = v + "_default", Family = v, Parameters = SealNoseV3Families.DefaultParameters(v), Source = "SEALNOSE_VARIANT family defaults" };
                V3CfdCandidate? byId = LoadCandidates(repoRoot, log).FirstOrDefault(c => c.Id == v);
                if (byId != null) return byId;
                throw new InvalidOperationException($"SEALNOSE_VARIANT '{v}' is neither a variant_spec.json, inline JSON, a V3 family nor a candidate id.");
            }
            if (File.Exists(Winner3aJson(repoRoot))) return LoadWinner3a(repoRoot).Winner;
            log("[v3-p6] winner_3a.json missing → best available candidate (documented fallback).");
            List<V3CfdCandidate> c0 = LoadCandidates(repoRoot, log);
            return c0.FirstOrDefault(c => !c.IsPlatesReference) ?? c0[0];
        }

        /// <summary>Coupon tiles (world boxes + bed placement) of the four test coupons.</summary>
        public static IReadOnlyList<CouponTile> CouponTiles(XCrossParams p, string coupon)
        {
            float hc = p.HalfCoreMm, x0 = p.PortAxisOffsetXMm, h = 0.5f * p.FanFrameSizeMm;
            switch (coupon)
            {
                case CouponLamella:
                    return new[] { new CouponTile("B", new Vector3(-20f), new Vector3(20f), false, 0f) };
                case CouponFan:
                    // right fan plate (+62) incl. 2 mm of the duct wall behind it, fan face down
                    return new[] { new CouponTile("A", new Vector3(x0 - h - 1f, -h - 1f, p.ZTopMm - p.FanPlateThicknessMm - 2f), new Vector3(x0 + h + 1f, h + 1f, p.ZTopMm), true, 0f) };
                case CouponSpigot:
                {
                    // 25 mm ring: lead-in chamfer, seal groove (16 ± 2.1 mm) and the complete inner seal bead (10.3 … 21.7 mm)
                    float r = 0.5f * p.PipeOuterDiameterMm + 3f;
                    return new[] { new CouponTile("C", new Vector3(x0 - r, -r, -p.ZBotMm), new Vector3(x0 + r, r, -p.ZBotMm + 25f), true, 0f) };
                }
                case CouponJoint:
                {
                    // site 1: centre-bridge bolt (0, +y) → hole, washer seat (B), hex pocket (A), vent gap + bypass, O-ring grooves
                    // site 2: centring pin (−x_pin, 0) → integral pin (B) / pin hole (A), groove of the cold channel
                    JointBolt cb = JointsAndFasteners.GetJointBoltPositions(p).Where(b => b.IsCenter).OrderByDescending(b => b.Xy.Y).First();
                    Vector2 pin = JointsAndFasteners.GetPinPositions(p)[0];
                    var s1Min = new Vector2(-24f, cb.Xy.Y - 30f); var s1Max = new Vector2(24f, p.FlangeHalfYMm + 1f);
                    var s2Min = new Vector2(pin.X - 13f, -18f); var s2Max = new Vector2(pin.X + 24f, 18f);
                    float zB0 = hc - 14f, zB1 = hc + JointsAndFasteners.PinHeightMm + 0.5f, zA0 = hc, zA1 = hc + 14f;
                    float w1 = s1Max.X - s1Min.X, w2 = s2Max.X - s2Min.X, gap = 6f;
                    float c1 = 0f, c2 = 0.5f * w1 + gap + 0.5f * w2, c3 = c2 + 0.5f * w2 + gap + 0.5f * w1, c4 = c3 + 0.5f * w1 + gap + 0.5f * w2;
                    return new[]
                    {
                        new CouponTile("B", new Vector3(s1Min, zB0), new Vector3(s1Max, zB1), false, c1),
                        new CouponTile("B", new Vector3(s2Min, zB0), new Vector3(s2Max, zB1), false, c2),
                        new CouponTile("A", new Vector3(s1Min, zA0), new Vector3(s1Max, zA1), true, c3),
                        new CouponTile("A", new Vector3(s2Min, zA0), new Vector3(s2Max, zA1), true, c4)
                    };
                }
                default: throw new ArgumentException($"Unknown coupon '{coupon}'.", nameof(coupon));
            }
        }

        private static Func<Vector3, float> PartSdf(XCrossAssemblySdfs a, string part) => part switch
        {
            "A" => a.PartA_Head, "B" => a.PartB_Core, "C" => a.PartC_Foot, _ => throw new ArgumentException(part)
        };

        /// <summary>Exports one coupon (union of its tiles, each in print orientation on z = 0) and checks K4 watertightness.</summary>
        public static CouponExport ExportCoupon(XCrossAssemblySdfs a, string coupon, string path, float voxelMm = CouponVoxelMm)
        {
            IReadOnlyList<CouponTile> tiles = CouponTiles(a.Params, coupon);
            var fs = tiles.Select(t =>
            {
                Func<Vector3, float> f = PartSdf(a, t.Part);
                PrintFrame fr = t.Frame;
                Vector3 lo = t.WorldMin, hi = t.WorldMax;
                return (Func<Vector3, float>)(q =>
                {
                    Vector3 w = fr.ToWorld(q);
                    float box = MathF.Max(MathF.Max(MathF.Max(lo.X - w.X, w.X - hi.X), MathF.Max(lo.Y - w.Y, w.Y - hi.Y)), MathF.Max(lo.Z - w.Z, w.Z - hi.Z));
                    if (box > 2f) return box;
                    return MathF.Max(f(w), box);
                });
            }).ToArray();
            Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
            foreach (CouponTile t in tiles)
            {
                Vector3 p0 = t.Frame.ToPrint(t.WorldMin), p1 = t.Frame.ToPrint(t.WorldMax);
                bmin = Vector3.Min(bmin, Vector3.Min(p0, p1)); bmax = Vector3.Max(bmax, Vector3.Max(p0, p1));
            }
            float Sdf(Vector3 q) { float m = float.MaxValue; foreach (var f in fs) m = MathF.Min(m, f(q)); return m; }
            TwoFluidHiresExporter.ExportSdfSlabbed(Sdf, bmin - new Vector3(0.5f), bmax + new Vector3(0.5f), path, PrintOptions(voxelMm));
            HiresStlStats st = ClampStlZ(path, 0f, float.MaxValue); // exact bed contact (projection overshoot at kinks)
            StlWatertightnessReport wt = TwoFluidHiresExporter.CheckBinaryStlWatertightness(path, bucketCount: 32);
            return new CouponExport(coupon, path, tiles, st.TriangleCount, st.VolumeMm3, st.BoundsMin, st.BoundsMax, wt.OpenEdges, wt.NonManifoldEdges);
        }

        private static HiresExportOptions PrintOptions(float v) => new()
        {
            VoxelSizeMm = v, SlabHeightMm = 12f, SimplifyFlatRegions = true, MaxSimplificationErrorMm = MathF.Min(PrintMaxDeviationMm, MathF.Max(0.02f, 0.12f * v)),
            ProjectToSdf = true, ProjectionIterations = 3
        };

        private static HiresExportOptions RenderOptionsHires(float v, Func<Vector3, float>? cut = null) => new()
        {
            VoxelSizeMm = v, SlabHeightMm = 12f, SimplifyFlatRegions = true, MaxSimplificationErrorMm = MathF.Max(0.02f, 0.12f * v),
            ProjectToSdf = true, ProjectionIterations = 3, CutOutSdf = cut
        };

        // ------------------------------------------------------------------------------------------------------------- STL measurement

        /// <summary>Least-squares (Kåsa) circle through 2D points.</summary>
        public static StlCircleFit FitCircle(IReadOnlyList<Vector2> pts)
        {
            if (pts.Count < 3) return new StlCircleFit(double.NaN, double.NaN, double.NaN, pts.Count, double.NaN);
            double mx = pts.Average(p => p.X), my = pts.Average(p => p.Y);
            double suu = 0, svv = 0, suv = 0, suuu = 0, svvv = 0, suvv = 0, svuu = 0;
            foreach (Vector2 p in pts)
            {
                double u = p.X - mx, v = p.Y - my;
                suu += u * u; svv += v * v; suv += u * v; suuu += u * u * u; svvv += v * v * v; suvv += u * v * v; svuu += v * u * u;
            }
            double r1 = 0.5 * (suuu + suvv), r2 = 0.5 * (svvv + svuu), det = suu * svv - suv * suv;
            if (Math.Abs(det) < 1e-12) return new StlCircleFit(double.NaN, double.NaN, double.NaN, pts.Count, double.NaN);
            double uc = (r1 * svv - r2 * suv) / det, vc = (r2 * suu - r1 * suv) / det;
            double r = Math.Sqrt(uc * uc + vc * vc + (suu + svv) / pts.Count);
            double cx = uc + mx, cy = vc + my;
            double rms = Math.Sqrt(pts.Average(p => Math.Pow(Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)) - r, 2)));
            return new StlCircleFit(cx, cy, 2 * r, pts.Count, rms);
        }

        /// <summary>
        /// Circle fits of vertical cylinder walls directly from the STL triangles: for each nominal world axis (x, y) all
        /// vertices of near-vertical triangles (|n_z| &lt; 0.5) whose world z lies in [<paramref name="zLo"/>, <paramref name="zHi"/>]
        /// and whose radial distance from the nominal axis lies in [<paramref name="rMin"/>, <paramref name="rMax"/>] (selection
        /// window only — the fitted centre / diameter come from the triangles).
        /// </summary>
        public static List<StlCircleFit> MeasureCylinders(string stl, PrintFrame frame, IReadOnlyList<Vector2> nominalAxes, float zLo, float zHi, float rMin, float rMax)
        {
            var sets = nominalAxes.Select(_ => new HashSet<(float, float, float)>()).ToArray();
            foreach (StlTriangle t in SealNoseStlRenderer.StreamStl(stl))
            {
                Vector3 a = frame.ToWorld(t.A), b = frame.ToWorld(t.B), c = frame.ToWorld(t.C);
                Vector3 n = Vector3.Cross(b - a, c - a);
                float len = n.Length();
                if (len < 1e-12f || MathF.Abs(n.Z / len) > 0.5f) continue;
                foreach (Vector3 v in new[] { a, b, c })
                {
                    if (v.Z < zLo || v.Z > zHi) continue;
                    for (int i = 0; i < nominalAxes.Count; i++)
                    {
                        float r = Vector2.Distance(new Vector2(v.X, v.Y), nominalAxes[i]);
                        if (r >= rMin && r <= rMax) sets[i].Add((MathF.Round(v.X, 4), MathF.Round(v.Y, 4), MathF.Round(v.Z, 4)));
                    }
                }
            }
            return sets.Select(s => FitCircle(s.Select(v => new Vector2(v.Item1, v.Item2)).ToList())).ToList();
        }

        /// <summary>105 × 105 fan hole pattern of one or both fans (hole-only z band of the plate, below the arrow engraving and above the hex pockets).</summary>
        public static (List<StlCircleFit> Holes, double SpacingX, double SpacingY) MeasureFanPattern(string stl, PrintFrame frame, XCrossParams p, bool bothFans)
        {
            List<Vector2> nominal = JointsAndFasteners.GetFanBoltPositions(p).Where(v => bothFans || v.X > 0f).ToList();
            float r = 0.5f * JointsAndFasteners.BoltHoleDiameterMm;
            List<StlCircleFit> fits = MeasureCylinders(stl, frame, nominal, p.ZTopMm - 4.0f, p.ZTopMm - 1.0f, r - 1.2f, r + 1.2f);
            var sx = new List<double>(); var sy = new List<double>();
            for (int i = 0; i < fits.Count; i++)
                for (int j = 0; j < fits.Count; j++)
                {
                    if (j <= i) continue;
                    Vector2 a = nominal[i], b = nominal[j];
                    bool sameFan = MathF.Sign(a.X) == MathF.Sign(b.X);
                    if (!sameFan) continue;
                    if (MathF.Abs(a.Y - b.Y) < 1e-3f) sx.Add(Math.Abs(fits[i].CenterX - fits[j].CenterX));
                    if (MathF.Abs(a.X - b.X) < 1e-3f) sy.Add(Math.Abs(fits[i].CenterY - fits[j].CenterY));
                }
            return (fits, sx.Count > 0 ? sx.Average() : double.NaN, sy.Count > 0 ? sy.Average() : double.NaN);
        }

        /// <summary>DN100 spigot OD(s) from the straight band between the 45° lead-in chamfer and the seal groove.</summary>
        public static List<StlCircleFit> MeasureSpigotOds(string stl, PrintFrame frame, XCrossParams p, bool both)
        {
            var axes = new List<Vector2> { new(p.PortAxisOffsetXMm, 0f) };
            if (both) axes.Insert(0, new Vector2(-p.PortAxisOffsetXMm, 0f));
            float rOut = 0.5f * p.PipeOuterDiameterMm, zEnd = -p.ZBotMm;
            // straight band: after the 2 mm lead-in chamfer, before the inner seal-bead ramp (starts 10.3 mm from the end)
            return MeasureCylinders(stl, frame, axes, zEnd + 3.5f, zEnd + 9.5f, rOut - 1.2f, rOut + 1.5f);
        }

        /// <summary>
        /// Largest radial vertex distance from the spigot axes over the free spigot length (2.5 mm … spigot length − 5 mm from the
        /// end) [mm, as diameter]. Catches any outward bulge that would block the DN100 push-fit (e.g. the seal-bead ramp).
        /// </summary>
        public static double MeasureSpigotMaxOd(string stl, PrintFrame frame, XCrossParams p, bool both)
        {
            var axes = new List<Vector2> { new(p.PortAxisOffsetXMm, 0f) };
            if (both) axes.Add(new Vector2(-p.PortAxisOffsetXMm, 0f));
            float zEnd = -p.ZBotMm, rOut = 0.5f * p.PipeOuterDiameterMm;
            float zLo = zEnd + 2.5f, zHi = zEnd + p.PipeSpigotLengthMm - 5f;
            double rMax = 0;
            foreach (StlTriangle t in SealNoseStlRenderer.StreamStl(stl))
                foreach (Vector3 v0 in new[] { t.A, t.B, t.C })
                {
                    Vector3 v = frame.ToWorld(v0);
                    if (v.Z < zLo || v.Z > zHi) continue;
                    foreach (Vector2 a in axes)
                    {
                        float r = Vector2.Distance(new Vector2(v.X, v.Y), a);
                        if (r < rOut + 6f && r > rMax) rMax = r;
                    }
                }
            return 2 * rMax;
        }

        /// <summary>
        /// Direct STL dimension checks of Phase 6: 105 × 105 fan pattern (print/A_head.stl), Ø99.0 DN100 OD (print/C_foot.stl),
        /// print bounding boxes vs. the 250 × 210 × 210 bed, assembly z limits of the world part STLs and the centring-pin play.
        /// </summary>
        public static StlFeatureMeasurements MeasureStlFeatures(string finalDir, XCrossAssemblySdfs a)
        {
            XCrossParams p = a.Params;
            float hc = p.HalfCoreMm;
            var m = new StlFeatureMeasurements();
            string pA = Path.Combine(finalDir, "print", "A_head.stl"), pB = Path.Combine(finalDir, "print", "B_core.stl"), pC = Path.Combine(finalDir, "print", "C_foot.stl");
            (m.FanHoles, m.FanHoleSpacingXMm, m.FanHoleSpacingYMm) = MeasureFanPattern(pA, FrameA(p), p, bothFans: true);
            m.SpigotOds = MeasureSpigotOds(pC, FrameC(p), p, both: true);
            m.SpigotOdMm = m.SpigotOds.Where(f => double.IsFinite(f.Diameter)).Select(f => f.Diameter).DefaultIfEmpty(double.NaN).Average();
            if (!(Math.Abs(m.FanHoleSpacingXMm - p.FanHoleSpacingMm) <= MeasureToleranceMm && Math.Abs(m.FanHoleSpacingYMm - p.FanHoleSpacingMm) <= MeasureToleranceMm))
                m.Violations.Add(Inv($"fan pattern {m.FanHoleSpacingXMm:F3} × {m.FanHoleSpacingYMm:F3} mm ∉ {p.FanHoleSpacingMm} ± {MeasureToleranceMm}"));
            if (!(m.SpigotOds.Count > 0 && m.SpigotOds.All(f => Math.Abs(f.Diameter - p.PipeOuterDiameterMm) <= MeasureToleranceMm)))
                m.Violations.Add($"DN100 OD {string.Join(" / ", m.SpigotOds.Select(f => f.Diameter.ToString("F3", CultureInfo.InvariantCulture)))} mm ∉ {p.PipeOuterDiameterMm} ± {MeasureToleranceMm}");
            m.SpigotMaxOdMm = MeasureSpigotMaxOd(pC, FrameC(p), p, both: true);
            if (m.SpigotMaxOdMm > p.PipeOuterDiameterMm + MeasureToleranceMm)
                m.Violations.Add(Inv($"DN100 spigot max OD {m.SpigotMaxOdMm:F2} mm > {p.PipeOuterDiameterMm + MeasureToleranceMm:F1} mm (outward bulge blocks the pipe push-fit; seal-bead ramp in XCrossDucts.TubeSdf)"));

            Vector3 env = p.PrinterEnvelopeMm;
            bool fits = true;
            foreach ((string name, string path) in new[] { ("A_head", pA), ("B_core", pB), ("C_foot", pC) })
            {
                (Vector3 lo, Vector3 hi) = StlBounds(path);
                Vector3 e = hi - lo;
                m.PartExtentsMm[name] = new[] { e.X, e.Y, e.Z, lo.Z };
                bool f = e.X <= env.X + 1e-3f && e.Y <= env.Y + 1e-3f && e.Z <= env.Z + 1e-3f && lo.Z >= -0.05f && lo.Z <= 0.3f;
                if (!f) m.Violations.Add(Inv($"{name}: {e.X:F1} × {e.Y:F1} × {e.Z:F1} mm (z_min {lo.Z:F2}) does not fit {env.X} × {env.Y} × {env.Z} on z = 0"));
                fits &= f;
            }
            m.PartsFitEnvelope = fits;

            // assembly: world part STLs (render/parts) must stay in their z slots; the only overlap is the pin in its hole
            (Vector3 hLo, _) = StlBounds(Path.Combine(finalDir, "render", "parts", "head.stl"));
            (Vector3 cLo, Vector3 cHi) = StlBounds(Path.Combine(finalDir, "render", "parts", "core.stl"));
            (_, Vector3 fHi) = StlBounds(Path.Combine(finalDir, "render", "parts", "foot.stl"));
            m.AssemblyZ["HeadZmin"] = hLo.Z; m.AssemblyZ["CoreZmin"] = cLo.Z; m.AssemblyZ["CoreZmax"] = cHi.Z; m.AssemblyZ["FootZmax"] = fHi.Z;
            float tol = 0.3f;
            bool zOk = hLo.Z >= hc - tol && fHi.Z <= -hc + tol && cLo.Z >= -hc - tol && cHi.Z <= hc + JointsAndFasteners.PinHeightMm + tol;
            List<Vector2> pins = JointsAndFasteners.GetPinPositions(p).ToList();
            float rp = 0.5f * JointsAndFasteners.PinDiameterMm, rh = 0.5f * JointsAndFasteners.PinHoleDiameterMm;
            List<StlCircleFit> pinFits = MeasureCylinders(Path.Combine(finalDir, "render", "parts", "core.stl"), PrintFrame.Identity, pins, hc + 0.8f, hc + 3.0f, rp - 1.0f, rp + 0.12f);
            List<StlCircleFit> holeFits = MeasureCylinders(Path.Combine(finalDir, "render", "parts", "head.stl"), PrintFrame.Identity, pins, hc + 0.8f, hc + 3.5f, rh - 0.12f, rh + 1.0f);
            m.PinDiameterMm = pinFits.Select(f => f.Diameter).Where(double.IsFinite).DefaultIfEmpty(double.NaN).Max();
            m.PinHoleDiameterMm = holeFits.Select(f => f.Diameter).Where(double.IsFinite).DefaultIfEmpty(double.NaN).Min();
            m.PinPlayMm = m.PinHoleDiameterMm - m.PinDiameterMm;
            bool pinOk = m.PinPlayMm > 0.05 && JointsAndFasteners.PinHeightMm < JointsAndFasteners.PinHoleDepthMm;
            m.AssemblyInterferenceFree = zOk && pinOk;
            if (!zOk) m.Violations.Add(Inv($"assembly z overlap: head z_min {hLo.Z:F2}, core [{cLo.Z:F2}, {cHi.Z:F2}], foot z_max {fHi.Z:F2} (joints ±{hc:F1})"));
            if (!pinOk) m.Violations.Add(Inv($"pin play {m.PinPlayMm:F3} mm (pin Ø{m.PinDiameterMm:F3}, hole Ø{m.PinHoleDiameterMm:F3})"));
            return m;
        }

        public static PrintFrame FrameA(XCrossParams p) => new(new Vector3(1f, -1f, -1f), new Vector3(0f, 0f, p.ZTopMm));
        public static PrintFrame FrameB(XCrossParams p) => new(Vector3.One, new Vector3(0f, 0f, -p.HalfCoreMm));
        public static PrintFrame FrameC(XCrossParams p) => new(new Vector3(1f, -1f, -1f), new Vector3(0f, 0f, -p.HalfCoreMm));

        public static (Vector3 Min, Vector3 Max) StlBounds(string stl)
        {
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach (StlTriangle t in SealNoseStlRenderer.StreamStl(stl))
            {
                lo = Vector3.Min(lo, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                hi = Vector3.Max(hi, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            return (lo, hi);
        }

        // ------------------------------------------------------------------------------------------------------------- parts list

        /// <summary>Generated bill of materials + mechanics hand calculation of the real winner (markdown).</summary>
        public static string BuildPartsListMarkdown(XCrossParams p, string winnerId, string family, StlFeatureMeasurements? meas = null)
        {
            PartsAndMechanics pm = JointsAndFasteners.ComputePartsAndMechanics(p);
            JointMechanics m = pm.Mechanics;
            var sb = new StringBuilder();
            sb.AppendLine($"# Stückliste & Mechanik — V3-Sieger `{winnerId}` ({family})");
            sb.AppendLine();
            sb.AppendLine($"_Automatisch erzeugt aus den echten Siegerparametern ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC) — `JointsAndFasteners.ComputePartsAndMechanics`._");
            sb.AppendLine();
            sb.AppendLine("## Gedruckte Teile (PETG, stützfrei)");
            sb.AppendLine();
            sb.AppendLine("| Teil | Datei | Druckausrichtung | Höhe [mm] |");
            sb.AppendLine("|---|---|---|---|");
            sb.AppendLine(Inv($"| A Kopf (2 × 120-mm-Lüfterplatte) | `print/A_head.stl` | gedreht, Lüfterfläche auf z = 0 | {p.HeadHeightMm:F1} |"));
            sb.AppendLine(Inv($"| B Kern (Lamellen, Passstifte oben) | `print/B_core.stl` | aufrecht, untere Fuge auf z = 0 | {p.CoreHeightMm + JointsAndFasteners.PinHeightMm:F1} |"));
            sb.AppendLine(Inv($"| C Fuß (2 × DN100-Stutzen) | `print/C_foot.stl` | gedreht, Fugenflansch auf z = 0 | {p.FootHeightMm:F1} |"));
            sb.AppendLine();
            sb.AppendLine("## Zukaufteile");
            sb.AppendLine();
            sb.AppendLine("| Pos | Benennung | Norm | Menge | Bemerkung |");
            sb.AppendLine("|---|---|---|---|---|");
            int pos = 1;
            foreach (BomLine b in pm.Bom)
            {
                string std = b.Item.Contains("DN100", StringComparison.Ordinal) ? Inv($"EN 1506 DN100 (OD {p.PipeOuterDiameterMm:F1} mm)") : b.Standard;
                sb.AppendLine($"| {pos++} | {b.Item} | {std} | {b.Quantity} | {b.Note.Replace("|", "/")} |");
            }
            sb.AppendLine();
            sb.AppendLine("## O-Ring-Schnur Ø3,0 mm (Zuschnitt)");
            sb.AppendLine();
            string[] ringNames = { "Fuge oben, warm", "Fuge oben, kalt", "Fuge unten, warm", "Fuge unten, kalt" };
            for (int i = 0; i < pm.JointOringLengthsMm.Count; i++) sb.AppendLine(Inv($"- {ringNames[Math.Min(i, 3)]}: **{pm.JointOringLengthsMm[i]:F0} mm**"));
            sb.AppendLine(Inv($"- DN100-Stutzen: 2 × **{pm.Dn100OringLengthMm:F0} mm**"));
            sb.AppendLine(Inv($"- **O-Ring-Schnurlänge gesamt: {pm.TotalCordLengthMm:F0} mm** (+ 10 % Verschnitt ≈ {1.1f * pm.TotalCordLengthMm:F0} mm)"));
            sb.AppendLine(Inv($"- Nut {JointsAndFasteners.GrooveWidthMm:F1} × {JointsAndFasteners.GrooveDepthMm:F1} mm: Füllgrad nominal {pm.OringFillNominal:P0}, worst case (−0,2 mm FDM) {pm.OringFillWorstCase:P0}, Verpressung {pm.OringCompressionNominal:P0}"));
            sb.AppendLine();
            sb.AppendLine("## Mechanik-Handrechnung (PETG σ_y = 45 MPa, E = 2100 MPa)");
            sb.AppendLine();
            sb.AppendLine("| Größe | Wert | SF |");
            sb.AppendLine("|---|---|---|");
            sb.AppendLine(Inv($"| Schnur-Linienlast | {m.CordLineLoadNPerMm:F2} N/mm | |"));
            sb.AppendLine(Inv($"| Dichtkraft je Fuge / je Schraube ({m.BoltsPerJoint} × M4) | {m.SealForcePerJointN:F0} N / {m.SealForcePerBoltN:F0} N | |"));
            sb.AppendLine(Inv($"| Vorspannkraft / Anzugsmoment | {m.RecommendedPreloadN:F0} N / {m.TighteningTorqueNm:F2} N·m | |"));
            sb.AppendLine(Inv($"| Flächenpressung Scheibe DIN 125 | {m.WasherPressureMPa:F2} MPa | {m.SfWasherPressure:F1} |"));
            sb.AppendLine(Inv($"| Flanschbiegung (max. Schraubenabstand {m.MaxPerimeterSpacingMm:F0} mm) | {m.FlangeBendingStressMPa:F2} MPa, δ = {m.FlangeDeflectionMm:F3} mm | {m.SfFlangeBending:F1} |"));
            sb.AppendLine(Inv($"| Schraube M4 8.8 | {m.BoltStressMPa:F1} MPa | {m.SfBolt:F1} |"));
            sb.AppendLine(Inv($"| Mittelsteg (Spannweite {m.BridgeSpanMm:F0} mm, Kiel {m.BridgeHeightMm:F1} mm) | {m.BridgeStressMPa:F2} MPa, δ = {m.BridgeDeflectionMm:F3} mm | {m.SfBridge:F1} |"));
            sb.AppendLine(Inv($"| Zul. Durchbiegung (10 % der Verpressung) | {m.AllowedDeflectionMm:F3} mm | {(m.DeflectionOk ? "OK" : "NICHT OK")} |"));
            sb.AppendLine();
            sb.AppendLine(Inv($"**Mechanik-SF_min = {m.SafetyFactor:F2} {(m.SafetyFactor >= 3f ? "≥ 3 ✔" : "< 3 ✘")}**, Durchbiegung {(m.DeflectionOk ? "OK ✔" : "zu groß ✘")}."));
            if (meas != null)
            {
                sb.AppendLine();
                sb.AppendLine("## Direkt aus den Druck-STLs gemessen");
                sb.AppendLine();
                sb.AppendLine(Inv($"- Lüfterlochbild: {meas.FanHoleSpacingXMm:F3} × {meas.FanHoleSpacingYMm:F3} mm (Soll {p.FanHoleSpacingMm:F1} × {p.FanHoleSpacingMm:F1} ± {MeasureToleranceMm})"));
                sb.AppendLine(Inv($"- DN100-Außendurchmesser: {meas.SpigotOdMm:F3} mm (Soll {p.PipeOuterDiameterMm:F1} ± {MeasureToleranceMm})"));
                sb.AppendLine(Inv($"- Passstift-Spiel: {meas.PinPlayMm:F3} mm (Stift Ø{meas.PinDiameterMm:F3}, Bohrung Ø{meas.PinHoleDiameterMm:F3})"));
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------------------------------------------------- Phase 6 main

        /// <summary>
        /// Phase 6: hi-res render / print / coupon export of the final V3 winner to <c>results/SealNoseHeatExchanger/final/</c>,
        /// hard STL verification suite (watertightness of every file, core solid fraction vs. CFD geometry, direct STL
        /// dimensions, assembly), direct STL renders + 30 mm macros, manifest, generated parts list and winner summary.
        /// </summary>
        public static Dictionary<string, object?> RunPhase6Export(string repoRoot, string? variant = null, Action<string>? log = null)
        {
            log ??= Console.WriteLine;
            var swAll = Stopwatch.StartNew();
            V3CfdCandidate w = LoadPhase6Winner(repoRoot, variant, log);
            HullStyleConfig hullCfg = HullStyleConfig.Load(HullStyleConfig.ProjectPath(repoRoot));
            XCrossAssemblySdfs a = BuildAssembly(w, HullStyleRegistry.Create(hullCfg));
            XCrossParams p = a.Params;
            float hc = p.HalfCoreMm;
            string fin = FinalDir(repoRoot);
            Directory.CreateDirectory(fin);
            if (!(RenderVoxelMm >= 0.20f && RenderVoxelMm <= 0.25f)) throw new InvalidOperationException("render voxel must lie in [0.20, 0.25] mm");
            var files = new List<Dictionary<string, object?>>();
            var violations = new List<string>();
            log(Inv($"[v3-p6] winner {w.Id} ({w.Family}), hull '{hullCfg.Style}', render {RenderVoxelMm} mm, print {PrintVoxelMm}–{PrintVoxelMaxMm} mm, coupons {CouponVoxelMm} mm"));

            void Record(string rel, HiresStlStats st, float voxel, string kind)
            {
                string path = Path.Combine(fin, rel);
                StlWatertightnessReport wt = TwoFluidHiresExporter.CheckBinaryStlWatertightness(path, bucketCount: 32);
                bool ok = wt.OpenEdges == 0 && wt.NonManifoldEdges == 0 && wt.TriangleCount > 0;
                if (!ok) violations.Add($"{rel}: open {wt.OpenEdges}, nm {wt.NonManifoldEdges}");
                files.Add(new Dictionary<string, object?>
                {
                    ["RelativePath"] = rel.Replace('\\', '/'), ["Kind"] = kind, ["VoxelSizeMm"] = voxel, ["Triangles"] = st.TriangleCount,
                    ["VolumeMm3"] = st.VolumeMm3, ["SizeMb"] = Math.Round(new FileInfo(path).Length / 1e6, 3),
                    ["BoundsMin"] = new[] { st.BoundsMin.X, st.BoundsMin.Y, st.BoundsMin.Z }, ["BoundsMax"] = new[] { st.BoundsMax.X, st.BoundsMax.Y, st.BoundsMax.Z },
                    ["OpenEdges"] = wt.OpenEdges, ["NonManifoldEdges"] = wt.NonManifoldEdges, ["Watertight"] = ok
                });
                log(Inv($"[v3-p6] {rel,-36} {st.TriangleCount,12:N0} tris  {st.VolumeMm3 / 1000.0,9:F1} cm³  open {wt.OpenEdges} nm {wt.NonManifoldEdges}"));
            }
            HiresStlStats Export(string rel, Func<Vector3, float> f, Vector3 lo, Vector3 hi, HiresExportOptions o, string kind)
            {
                string path = Path.Combine(fin, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                HiresStlStats st = TwoFluidHiresExporter.ExportSdfSlabbed(f, lo, hi, path, o);
                Record(rel, st, o.VoxelSizeMm, kind);
                return st;
            }

            // ---- 1. render/ (world coordinates) ----------------------------------------------------------------------
            Vector3 bmin = a.BoundsMin, bmax = a.BoundsMax;
            float pinTop = hc + JointsAndFasteners.PinHeightMm + 1f;
            HiresExportOptions ro = RenderOptionsHires(RenderVoxelMm);
            Export("render/full.stl", a.FullSolid, bmin, bmax, ro, "render");
            Export("render/cut.stl", a.FullSolid, bmin, bmax, RenderOptionsHires(RenderVoxelMm, q => q.Y), "render (y < 0 removed, full x)");
            Export("render/parts/head.stl", a.PartA_Head, new Vector3(bmin.X, bmin.Y, hc - 1f), bmax, ro, "render part A");
            Export("render/parts/core.stl", a.PartB_Core, new Vector3(bmin.X, bmin.Y, -hc - 1f), new Vector3(bmax.X, bmax.Y, pinTop), ro, "render part B");
            Export("render/parts/foot.stl", a.PartC_Foot, bmin, new Vector3(bmax.X, bmax.Y, -hc + 1f), ro, "render part C");
            float zt = p.ZTopMm, zb = -p.ZBotMm;
            Export("render/fluid_hot.stl", q => MathF.Max(a.Hot(q), MathF.Max(q.Z - zt, zb - q.Z)), bmin, bmax, ro, "render fluid");
            Export("render/fluid_cold.stl", q => MathF.Max(a.Cold(q), MathF.Max(q.Z - zt, zb - q.Z)), bmin, bmax, ro, "render fluid");

            // ---- 2. print/ (support-free orientation on z = 0, adaptive voxel) ---------------------------------------
            var printVoxels = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach ((string name, Func<Vector3, float> f, (Vector3 Min, Vector3 Max) b) in new[]
                     { ("A_head", a.PartA_Print, a.PrintBoundsA), ("B_core", a.PartB_Print, a.PrintBoundsB), ("C_foot", a.PartC_Print, a.PrintBoundsC) })
            {
                string rel = $"print/{name}.stl";
                float v = PrintVoxelMm;
                string path = Path.Combine(fin, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                HiresStlStats st = TwoFluidHiresExporter.ExportSdfSlabbed(f, b.Min, b.Max, path, PrintOptions(v));
                if (st.TriangleCount > PrintMaxTrianglesPerPart)
                {
                    log(Inv($"[v3-p6] {rel}: {st.TriangleCount:N0} tris > {PrintMaxTrianglesPerPart:N0} at {v} mm → {PrintVoxelMaxMm} mm"));
                    v = PrintVoxelMaxMm;
                    st = TwoFluidHiresExporter.ExportSdfSlabbed(f, b.Min, b.Max, path, PrintOptions(v));
                }
                st = ClampStlZ(path, 0f, float.MaxValue); // exact bed contact
                printVoxels[name] = v;
                Record(rel, st, v, Inv($"print (max deviation ≤ {PrintOptions(v).MaxSimplificationErrorMm:F3} mm, vertices projected onto the SDF)"));
            }

            // ---- 3. coupons/ (0.20 mm, print orientation) -----------------------------------------------------------
            var coupons = new List<CouponExport>();
            foreach (string c in CouponNames)
            {
                string rel = $"coupons/{c}.stl";
                Directory.CreateDirectory(Path.Combine(fin, "coupons"));
                CouponExport ce = ExportCoupon(a, c, Path.Combine(fin, rel), CouponVoxelMm);
                coupons.Add(ce);
                Record(rel, new HiresStlStats(ce.Path, ce.Triangles, ce.VolumeMm3, ce.BoundsMin, ce.BoundsMax, 0, 0), CouponVoxelMm, "coupon");
            }
            var couponFan = MeasureFanPattern(Path.Combine(fin, "coupons", CouponFan + ".stl"), CouponTiles(p, CouponFan)[0].Frame, p, bothFans: false);
            List<StlCircleFit> couponOd = MeasureSpigotOds(Path.Combine(fin, "coupons", CouponSpigot + ".stl"), CouponTiles(p, CouponSpigot)[0].Frame, p, both: false);

            // ---- 4. core solid fraction: hi-res STL volumes vs. CFD-geometry STL volumes (same core zone) ------------
            (Vector3 zMin, Vector3 zMax) = CoreZone(p);
            Func<Vector3, float> Zone(Func<Vector3, float> f) => q => MathF.Max(f(q), BoxSdf(q, zMin, zMax));
            HiresStlStats zh = Export("verify/core_zone_hot.stl", Zone(a.Hot), zMin, zMax, ro, "verify (render voxel)");
            HiresStlStats zc = Export("verify/core_zone_cold.stl", Zone(a.Cold), zMin, zMax, ro, "verify (render voxel)");
            string cfdH = Path.Combine(fin, "verify", "cfd_zone_hot.stl"), cfdC = Path.Combine(fin, "verify", "cfd_zone_cold.stl");
            TwoFluidHiresExporter.ExportSdfSlabbed(Zone(a.Hot), zMin, zMax, cfdH, CfdExportOptions(PilotExportVoxelMm));
            TwoFluidHiresExporter.ExportSdfSlabbed(Zone(a.Cold), zMin, zMax, cfdC, CfdExportOptions(PilotExportVoxelMm));
            double vBox = (zMax.X - zMin.X) * (double)(zMax.Y - zMin.Y) * (zMax.Z - zMin.Z);
            double vHiH = Math.Abs(TwoFluidHiresExporter.CheckBinaryStlWatertightness(zh.Path, bucketCount: 32).SignedVolumeMm3);
            double vHiC = Math.Abs(TwoFluidHiresExporter.CheckBinaryStlWatertightness(zc.Path, bucketCount: 32).SignedVolumeMm3);
            double vCfdH = Math.Abs(MeshMetrics.Volume(SealNoseStlRenderer.ReadStl(cfdH))), vCfdC = Math.Abs(MeshMetrics.Volume(SealNoseStlRenderer.ReadStl(cfdC)));
            double sfHi = 1 - (vHiH + vHiC) / vBox, sfCfd = 1 - (vCfdH + vCfdC) / vBox;
            double sfDev = Math.Abs(sfHi - sfCfd) / Math.Max(1e-9, sfCfd);
            bool sfOk = sfDev <= SolidFractionTolerance;
            if (!sfOk) violations.Add(Inv($"core solid fraction {sfHi:F4} (hi-res STL) vs {sfCfd:F4} (CFD STL): {sfDev:P2} > {SolidFractionTolerance:P0}"));

            // ---- 5. direct STL measurements ---------------------------------------------------------------------------
            StlFeatureMeasurements meas = MeasureStlFeatures(fin, a);
            violations.AddRange(meas.Violations);
            if (!(Math.Abs(couponFan.SpacingX - p.FanHoleSpacingMm) <= MeasureToleranceMm && Math.Abs(couponFan.SpacingY - p.FanHoleSpacingMm) <= MeasureToleranceMm))
                violations.Add(Inv($"coupon fan pattern {couponFan.SpacingX:F3} × {couponFan.SpacingY:F3} mm"));
            if (!(couponOd.Count == 1 && Math.Abs(couponOd[0].Diameter - p.PipeOuterDiameterMm) <= MeasureToleranceMm))
                violations.Add(Inv($"coupon DN100 OD {couponOd.FirstOrDefault()?.Diameter:F3} mm"));

            // ---- 6. direct STL renders + 30 mm macros -----------------------------------------------------------------
            string rdir = Path.Combine(fin, "renders");
            Directory.CreateDirectory(rdir);
            var renders = new List<string>();
            void Render(string png, Action act)
            {
                try { act(); renders.Add(Path.GetRelativePath(repoRoot, png)); log($"[v3-p6] render {Path.GetFileName(png)}"); }
                catch (Exception ex) { violations.Add($"render {Path.GetFileName(png)} failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            var hero = new RenderOptions { Width = 1600, Height = 1000, Supersample = 2 };
            string R(string n) => Path.Combine(fin, "render", n);
            Render(Path.Combine(rdir, "final_stl_full.png"), () => SealNoseStlRenderer.RenderStlFilesStreaming(new[] { R("full.stl") }, Path.Combine(rdir, "final_stl_full.png"), options: hero));
            Render(Path.Combine(rdir, "final_stl_cut_y0.png"), () => SealNoseStlRenderer.RenderStlFilesStreaming(new[] { R("cut.stl") }, Path.Combine(rdir, "final_stl_cut_y0.png"), options: hero));
            Render(Path.Combine(rdir, "final_stl_parts_abc.png"), () => SealNoseStlRenderer.RenderStlFilesStreaming(
                new[] { R("parts/head.stl"), R("parts/core.stl"), R("parts/foot.stl") }, Path.Combine(rdir, "final_stl_parts_abc.png"),
                new[] { SealNoseStlRenderer.HotColor, SealNoseStlRenderer.SolidColor, SealNoseStlRenderer.ColdColor }, hero));
            Render(Path.Combine(rdir, "final_stl_macro_lamellae.png"), () =>
            {
                int n = SealNoseStlRenderer.RenderStlZoom(R("parts/core.stl"), Vector3.Zero, MacroBoxMm, new Vector3(0.3f, -1f, 0.4f), Path.Combine(rdir, "final_stl_macro_lamellae.png"), MacroPx);
                if (n == 0) throw new InvalidOperationException("no core triangles in the 30 mm macro box");
            });
            Render(Path.Combine(rdir, "final_stl_macro_joint.png"), () =>
            {
                // O-ring groove on the outer side of the warm channel at the top joint (y = 0) + flange face
                var focus = new Vector3(p.JointCentreXMm + 0.5f * p.JointWidthMm + JointsAndFasteners.GrooveCentreOffsetMm, 0f, hc - 2f);
                int n = SealNoseStlRenderer.RenderStlZoom(R("parts/core.stl"), focus, MacroBoxMm, new Vector3(0.5f, -0.6f, 1f), Path.Combine(rdir, "final_stl_macro_joint.png"), MacroPx);
                if (n == 0) throw new InvalidOperationException("no core triangles in the 30 mm joint macro box");
            });

            // ---- 7. manifest, parts list, winner summary ---------------------------------------------------------------
            bool watertight = files.All(f => (bool)f["Watertight"]!);
            var gates = new Dictionary<string, object?>
            {
                ["AllWatertight"] = watertight, ["CoreSolidFractionHiresStl"] = sfHi, ["CoreSolidFractionCfdStl"] = sfCfd, ["CoreSolidFractionRelDeviation"] = sfDev,
                ["CoreSolidFractionGatePassed"] = sfOk, ["FanPatternMm"] = new[] { meas.FanHoleSpacingXMm, meas.FanHoleSpacingYMm }, ["SpigotOdMm"] = meas.SpigotOdMm, ["SpigotMaxOdMm"] = meas.SpigotMaxOdMm,
                ["CouponFanPatternMm"] = new[] { couponFan.SpacingX, couponFan.SpacingY }, ["CouponSpigotOdMm"] = couponOd.FirstOrDefault()?.Diameter ?? double.NaN,
                ["PartsFitEnvelope"] = meas.PartsFitEnvelope, ["AssemblyInterferenceFree"] = meas.AssemblyInterferenceFree, ["PinPlayMm"] = meas.PinPlayMm,
                ["Renders"] = renders, ["RendersOk"] = renders.Count == 5, ["Violations"] = violations,
                ["Passed"] = violations.Count == 0 && renders.Count == 5
            };
            var manifest = new Dictionary<string, object?>
            {
                ["Project"] = "SealNoseHeatExchanger", ["Version"] = "V3 X-cross", ["Winner"] = w.Id, ["Family"] = w.Family, ["Seed"] = w.Seed, ["Parameters"] = w.Parameters,
                ["HullStyle"] = hullCfg, ["RenderVoxelMm"] = RenderVoxelMm, ["PrintVoxelsMm"] = printVoxels, ["CouponVoxelMm"] = CouponVoxelMm,
                ["CoordinateSystems"] = new
                {
                    Render = "world (mm): x = width (fans / DN100 at x = ±62), y = depth, z = height, z = 0 = centre of part B",
                    Print = "A: flipped about x (fan face on z = 0); B: upright (bottom joint face on z = 0); C: flipped about x (joint flange on z = 0); coupons: tiles in print orientation on z = 0"
                },
                ["BlenderImport"] = "File > Import > STL: scale 0.001 (mm → m), Forward −Y / Up Z; Merge by Distance ≈ 0.0001 m.",
                ["Coupons"] = coupons.Select(c => new { c.Name, Tiles = c.Tiles.Select(t => new { t.Part, WorldMin = new[] { t.WorldMin.X, t.WorldMin.Y, t.WorldMin.Z }, WorldMax = new[] { t.WorldMax.X, t.WorldMax.Y, t.WorldMax.Z }, t.Flip, t.BedCentreX }) }).ToList(),
                ["Files"] = files, ["Measurements"] = meas, ["Gates"] = gates,
                ["ExportSeconds"] = Math.Round(swAll.Elapsed.TotalSeconds, 1), ["CreatedUtc"] = Now()
            };
            SaveJson(Path.Combine(fin, "export-manifest.json"), manifest);
            File.WriteAllText(Path.Combine(fin, "parts_list_generated.md"), BuildPartsListMarkdown(p, w.Id, w.Family, meas));
            SaveJson(Path.Combine(fin, "winner_summary.json"), BuildWinnerSummary(repoRoot, w, p, hullCfg, gates, files));
            log(Inv($"[v3-p6] done in {swAll.Elapsed.TotalMinutes:F1} min — fan {meas.FanHoleSpacingXMm:F3} × {meas.FanHoleSpacingYMm:F3} mm, DN100 Ø{meas.SpigotOdMm:F3} mm, SF core {sfHi:F3}/{sfCfd:F3}, watertight {watertight}, violations {violations.Count}"));
            if (violations.Count > 0 || renders.Count < 5)
                throw new InvalidOperationException("Phase 6 gates failed: " + string.Join("; ", violations) + " (see final/export-manifest.json)");
            return manifest;
        }

        /// <summary>Pure lamella zone of part B (core bounds in x / y, |z| ≤ lamella-free limit).</summary>
        public static (Vector3 Min, Vector3 Max) CoreZone(XCrossParams p)
        {
            (Vector3 lo, Vector3 hi) = SealNoseV3Families.CoreBounds(p);
            float z = p.LamellaFreeAbsZMm - 2f;
            return (new Vector3(lo.X, lo.Y, -z), new Vector3(hi.X, hi.Y, z));
        }

        private static Dictionary<string, object?> BuildWinnerSummary(string repoRoot, V3CfdCandidate w, XCrossParams p, HullStyleConfig hull,
            Dictionary<string, object?> gates, List<Dictionary<string, object?>> files)
        {
            object? Read(string path)
            {
                if (!File.Exists(path)) return null;
                try { return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)); } catch { return null; }
            }
            PartsAndMechanics pm = JointsAndFasteners.ComputePartsAndMechanics(p);
            return new Dictionary<string, object?>
            {
                ["GeneratedUtc"] = Now(),
                ["Purpose"] = "Complete V3 evaluation summary for a later analysis agent (all numbers from the persisted phase files).",
                ["Winner"] = new { w.Id, w.Family, BaseFamily = w.BaseFamily, w.Seed, w.Parameters, w.Source, w.MacroQM3h, w.MacroRecoveredHeatW, w.MacroHeatRecovery, w.MacroPressureDropPa },
                ["XCrossParams"] = p.ToDictionary(), ["HullStyle"] = hull,
                ["Envelope"] = XCrossDucts.CheckEnvelope(p),
                ["Mechanics"] = pm.Mechanics, ["Bom"] = pm.Bom, ["TotalCordLengthMm"] = pm.TotalCordLengthMm,
                ["Phase4Finalists"] = Read(Path.Combine(Phase4Dir(repoRoot), "finalists.json")),
                ["Phase5MeshPilot"] = Read(MeshPilotJson(repoRoot)),
                ["Phase5Cfd3a"] = Read(Winner3aJson(repoRoot)),
                ["Phase5Cfd3b"] = Read(Cfd3bJson(repoRoot)) is JsonElement e3 && e3.TryGetProperty("Summary", out JsonElement s3) ? s3 : null,
                ["V2Reference"] = new { FlowM3h = V2ComparisonFlowM3h, HeatRecovery = V2HeatRecovery, PressureDropPa = V2PressureDropPa },
                ["Phase6Gates"] = gates,
                ["Phase6Files"] = files.Select(f => new { Path = f["RelativePath"], Triangles = f["Triangles"], Watertight = f["Watertight"] }).ToList(),
                ["Honesty"] = new[]
                {
                    "All CFD results are graded 'Exploration' (custom mesh settings, no boundary layers, laminar).",
                    "Δp(Q) is a two-point quadratic fit of the max(hot, cold) CFD pressure drop; HR at Q_op is interpolated linearly between the two CFD points.",
                    "PA12 is the background region of every CHT box (Bug #18): box corners outside the part are PA12 instead of ambient air.",
                    "If mesh_pilot.json reports UseSplitHeadFootFallback, 3b is core 3a + separate head A / foot C cases (plan §6.2)."
                }
            };
        }

        // ============================================================================================================= helpers

        private static float BoxSdf(Vector3 q, Vector3 lo, Vector3 hi)
            => MathF.Max(MathF.Max(MathF.Max(lo.X - q.X, q.X - hi.X), MathF.Max(lo.Y - q.Y, q.Y - hi.Y)), MathF.Max(lo.Z - q.Z, q.Z - hi.Z));

        private static bool IsUnder(string path, string root)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            return full.StartsWith(r, StringComparison.Ordinal) && full.Length > r.Length;
        }

        public static void SaveJson(string path, object payload)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, Json));
            File.Move(tmp, path, overwrite: true);
        }

        private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Samples VmRSS of this process (<see cref="SelfRssKb"/>) and the summed VmRSS of all descendant processes
    /// (<see cref="ChildRssKb"/>: OpenFOAM, mpirun ranks) every 250 ms from <c>/proc</c>. Kills the descendant trees when
    /// child RSS exceeds the child hard limit, total RSS exceeds the emergency limit (default 22 GiB) or the wall clock
    /// exceeds <c>maxWallClock</c> (<see cref="TimedOut"/>). RSS sampling only on Linux.
    /// </summary>
    public sealed class ProcessTreeRssSampler : IDisposable
    {
        public const double DefaultEmergencyTotalGiB = 22.0;
        private const double KbPerGiB = 1024.0 * 1024.0;
        private readonly double _childLimitGiB;
        private readonly double _totalLimitGiB;
        private readonly TimeSpan? _maxWallClock;
        private readonly int? _rootPid;
        private readonly Stopwatch _clock = new();
        private Timer? _timer;
        private double _peakChildKb, _peakSelfKb, _peakTotalKb;
        private int _busy;

        /// <param name="childHardLimitGiB">Kill limit on the summed RSS of the descendant processes.</param>
        /// <param name="maxWallClock">Optional wall-clock budget measured from <see cref="Start"/>.</param>
        /// <param name="emergencyTotalGiB">Emergency kill limit on self + children RSS.</param>
        /// <param name="rootProcessId">Optional: watch/kill only this process tree instead of all children of this process.</param>
        public ProcessTreeRssSampler(double childHardLimitGiB, TimeSpan? maxWallClock = null, double emergencyTotalGiB = DefaultEmergencyTotalGiB, int? rootProcessId = null)
        {
            _rootPid = rootProcessId;
            _childLimitGiB = childHardLimitGiB;
            _totalLimitGiB = emergencyTotalGiB;
            _maxWallClock = maxWallClock;
        }

        public double ChildRssKb { get; private set; }
        public double SelfRssKb { get; private set; }
        public double TotalRssKb => ChildRssKb + SelfRssKb;
        public double PeakChildGiB => _peakChildKb > 0 ? _peakChildKb / KbPerGiB : double.NaN;
        public double PeakSelfGiB => _peakSelfKb > 0 ? _peakSelfKb / KbPerGiB : double.NaN;
        public double PeakGiB => _peakTotalKb > 0 ? _peakTotalKb / KbPerGiB : double.NaN;
        /// <summary>Killed because of an RSS limit (child hard limit or emergency total).</summary>
        public bool Killed { get; private set; }
        public bool KilledAtEmergencyTotal { get; private set; }
        /// <summary>Killed because the wall-clock budget was exceeded.</summary>
        public bool TimedOut { get; private set; }
        public TimeSpan Elapsed => _clock.Elapsed;

        /// <summary>Clean error text for a killed run, null when nothing was killed.</summary>
        public string? KillReason =>
            TimedOut ? Inv($"TimedOut: wall clock {_clock.Elapsed.TotalMinutes:F1} min > budget {_maxWallClock!.Value.TotalMinutes:F1} min, child process tree killed")
            : KilledAtEmergencyTotal ? Inv($"killed: total RSS {PeakGiB:F2} GiB > emergency limit {_totalLimitGiB:F1} GiB")
            : Killed ? Inv($"killed: child RSS {PeakChildGiB:F2} GiB > hard limit {_childLimitGiB:F1} GiB")
            : null;

        /// <summary>Releases managed memory of this process before an OpenFOAM start.</summary>
        public static void ReleaseManagedMemory()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        public void Start()
        {
            _clock.Restart();
            _timer = new Timer(_ => Sample(), null, 0, 250);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
            Sample();
            _clock.Stop();
        }

        public void Dispose() => Stop();

        private void Sample()
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            try
            {
                int self = Environment.ProcessId;
                if (_maxWallClock is { } max && _clock.IsRunning && _clock.Elapsed > max && !TimedOut)
                {
                    TimedOut = true;
                    KillDirectChildren(self);
                }
                if (!Directory.Exists("/proc")) return;
                var parent = new Dictionary<int, int>();
                foreach (string d in Directory.EnumerateDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(d), out int pid)) continue;
                    try
                    {
                        string stat = File.ReadAllText(Path.Combine(d, "stat"));
                        int close = stat.LastIndexOf(')');
                        string[] f = stat[(close + 2)..].Split(' ');
                        parent[pid] = int.Parse(f[1], CultureInfo.InvariantCulture);
                    }
                    catch { /* process vanished */ }
                }
                int anchor = _rootPid ?? self;
                var desc = new List<int>();
                if (_rootPid.HasValue && parent.ContainsKey(anchor)) desc.Add(anchor);
                foreach (int pid in parent.Keys)
                {
                    int cur = pid, guard = 0;
                    while (parent.TryGetValue(cur, out int pp) && pp > 1 && guard++ < 64)
                    {
                        if (pp == anchor) { desc.Add(pid); break; }
                        cur = pp;
                    }
                }
                SelfRssKb = RssKb(self);
                ChildRssKb = desc.Sum(RssKb);
                _peakSelfKb = Math.Max(_peakSelfKb, SelfRssKb);
                _peakChildKb = Math.Max(_peakChildKb, ChildRssKb);
                _peakTotalKb = Math.Max(_peakTotalKb, TotalRssKb);
                if (desc.Count == 0) return;
                bool overChild = ChildRssKb / KbPerGiB > _childLimitGiB;
                bool overTotal = TotalRssKb / KbPerGiB > _totalLimitGiB;
                if (overChild || overTotal)
                {
                    Killed = true;
                    if (overTotal) KilledAtEmergencyTotal = true;
                    KillDirectChildren(self);
                }
            }
            catch { /* sampling is best effort */ }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        private void KillDirectChildren(int self)
        {
            if (_rootPid is { } root)
            {
                try { using var p = System.Diagnostics.Process.GetProcessById(root); p.Kill(entireProcessTree: true); } catch { /* gone */ }
                return;
            }
            System.Diagnostics.Process[] all;
            try { all = System.Diagnostics.Process.GetProcesses(); } catch { return; }
            foreach (var p in all)
            {
                try { if (p.Id != self && ParentPid(p.Id) == self) p.Kill(entireProcessTree: true); }
                catch { /* gone */ }
                finally { p.Dispose(); }
            }
        }

        private static int ParentPid(int pid)
        {
            try
            {
                string stat = File.ReadAllText($"/proc/{pid}/stat");
                int close = stat.LastIndexOf(')');
                return int.Parse(stat[(close + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
            }
            catch { return -1; }
        }

        private static string Inv(FormattableString f) => f.ToString(CultureInfo.InvariantCulture);

        private static double RssKb(int pid)
        {
            try
            {
                foreach (string line in File.ReadLines($"/proc/{pid}/status"))
                    if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                        return double.Parse(line[6..].Trim().Split(' ')[0], CultureInfo.InvariantCulture);
            }
            catch { /* gone */ }
            return 0;
        }

        /// <summary>Peak resident set of this process (<c>VmHWM</c> of /proc/self/status) [GiB], NaN off Linux.</summary>
        public static double SelfVmHwmGiB()
        {
            try
            {
                foreach (string line in File.ReadLines("/proc/self/status"))
                    if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                        return double.Parse(line[6..].Trim().Split(' ')[0], CultureInfo.InvariantCulture) / (1024.0 * 1024.0);
            }
            catch { /* not linux */ }
            return double.NaN;
        }
    }
}
