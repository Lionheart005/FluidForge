using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.HeatExchanger;
using FluidForge.Projects.SealNoseHeatExchanger.HullStyles;
using FluidForge.Projects.SealNoseHeatExchanger.XCross;

namespace FluidForge.Projects.SealNoseHeatExchanger.Macro
{
    /// <summary>
    /// Reproducible V3 variant description written by the geometry generator's fast path (<c>*variant_spec.json</c>) and
    /// read by <see cref="SealNoseMacroSolver"/>: family (optionally <c>_spatial</c>), seed and the flat parameter set
    /// (family + shared X-cross + optional Warp_/Bias_ keys).
    /// </summary>
    public sealed record SealNoseVariantSpec
    {
        public const string FileSuffix = "variant_spec.json";

        public string Family { get; init; } = SealNoseV3Families.PlatesY;
        public int Seed { get; init; }
        public Dictionary<string, double> Parameters { get; init; } = new(StringComparer.Ordinal);
        public int Iteration { get; init; }
        public int Variant { get; init; }

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static bool IsSpecPath(string? path) => path != null && path.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase);

        public static SealNoseVariantSpec Load(string path)
        {
            SealNoseVariantSpec s = JsonSerializer.Deserialize<SealNoseVariantSpec>(File.ReadAllText(path), Json)
                                    ?? throw new InvalidDataException($"Empty variant spec '{path}'.");
            if (!SealNoseV3Families.IsFamily(s.Family))
                throw new InvalidDataException($"Unknown V3 family '{s.Family}' in '{path}'.");
            return s with { Parameters = new Dictionary<string, double>(s.Parameters ?? new(), StringComparer.Ordinal) };
        }

        public void Save(string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
        }
    }

    /// <summary>
    /// Custom FluidForge solver stage <c>"SealNoseMacro"</c>: a pass-through mesher + the two-fluid macro solver
    /// (<see cref="TwoFluidMacroSolver.SolveFullPart"/>) with fast SDF gates, envelope and joint mechanics.
    /// </summary>
    public static class SealNoseMacroStage
    {
        public const string SolverName = "SealNoseMacro";
        private static readonly object Gate = new();
        private static bool _registered;

        /// <summary>Registers <see cref="SolverName"/> in <see cref="SolverStageFactory.Default"/> (thread-safe, idempotent).</summary>
        public static void EnsureRegistered()
        {
            if (_registered) return;
            lock (Gate)
            {
                if (_registered) return;
                SolverStageFactory.Default.Register(SolverName, (ctx, dto) => new SolverStage(new SealNoseMacroMesher(), new SealNoseMacroSolver(ctx)));
                _registered = true;
            }
        }

        /// <summary>True when any configured stage uses the macro solver.</summary>
        public static bool UsesMacroStage(SimulationConfig? config)
            => config?.Stages != null && config.Stages.Any(s => string.Equals(s?.Solver?.Trim(), SolverName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Pass-through "mesher": the macro solver works directly on the variant spec (no OpenFOAM, no PicoGK).</summary>
    public sealed class SealNoseMacroMesher : IMeshGenerator
    {
        public string GenerateMesh(MeshRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return request.GeometryPath ?? "";
        }
    }

    /// <summary>
    /// Macro solver stage. Reads the variant spec (from the mesh path, a neighbouring <c>*variant_spec.json</c>, or as
    /// fallback from <c>record.ActiveParameters</c> + <c>SealNose_FamilyIndex</c>), loads <c>fan_curves.json</c> and
    /// <c>macro_calibration.json</c> from the project folder (cached), runs the fast gates and the full-part macro solve and
    /// writes every metric into <c>record.PassiveParameters</c> (the canonical metric store read by
    /// <see cref="DeclarativeObjectiveEvaluator"/> and the workflow controller).
    /// </summary>
    public sealed class SealNoseMacroSolver : ISimulationSolver
    {
        /// <summary>Voxel size of the fast SDF gates during the optimisation [mm].</summary>
        public const float FastGateVoxelMm = 2.0f;
        /// <summary>Voxel size of the exact gates for the Top-K [mm].</summary>
        public const float ExactGateVoxelMm = 0.5f;

        private static readonly ConcurrentDictionary<string, FanCurve> FanCache = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, MacroCalibration> CalibrationCache = new(StringComparer.Ordinal);

        private readonly string? _projectDirectory;

        public SealNoseMacroSolver(ProjectContext? context = null, float gateVoxelMm = FastGateVoxelMm, string fanProfile = FanCurve.DefaultProfile)
        {
            _projectDirectory = context?.ProjectDirectory;
            GateVoxelMm = gateVoxelMm;
            FanProfile = fanProfile;
        }

        public string Name => SealNoseMacroStage.SolverName;
        public float GateVoxelMm { get; }
        public string FanProfile { get; }

        public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory)
        {
            ArgumentNullException.ThrowIfNull(record);
            try
            {
                SealNoseVariantSpec spec = ResolveSpec(meshPath, record);
                string? dir = _projectDirectory ?? FindProjectDirectory();
                Dictionary<string, float> m = Evaluate(spec, LoadFan(dir, FanProfile), LoadCalibration(dir), GateVoxelMm);
                foreach (KeyValuePair<string, float> kv in m) record.PassiveParameters[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                record.SimulationFailed = true;
                record.Feasible = false;
                record.FailedStage = EvaluationFailureStage.Solver;
                record.FailureReason = "SealNoseMacro:" + ex.GetType().Name;
                SimulationLog.Error($"[SealNoseMacro] {ex.Message}");
            }
        }

        // ------------------------------------------------------------------------------------------------------------- inputs

        /// <summary>
        /// Variant spec from the mesh path / a neighbouring spec file / the record (only with an explicit, valid
        /// <c>SealNose_FamilyIndex</c>). Phase-2B review: a missing <c>variant_spec.json</c> without an explicit family no
        /// longer falls back silently to <c>plates_y</c> but throws a clear <see cref="InvalidOperationException"/>.
        /// </summary>
        public static SealNoseVariantSpec ResolveSpec(string? meshPath, ModelRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (SealNoseVariantSpec.IsSpecPath(meshPath) && File.Exists(meshPath)) return SealNoseVariantSpec.Load(meshPath!);
            if (!string.IsNullOrWhiteSpace(meshPath))
            {
                string? d = Path.GetDirectoryName(meshPath);
                string neighbour = Path.Combine(d ?? "", Path.GetFileNameWithoutExtension(meshPath) + "." + SealNoseVariantSpec.FileSuffix);
                if (File.Exists(neighbour)) return SealNoseVariantSpec.Load(neighbour);
            }
            if (record.StlPath != null && SealNoseVariantSpec.IsSpecPath(record.StlPath) && File.Exists(record.StlPath))
                return SealNoseVariantSpec.Load(record.StlPath);

            bool hasFamily = record.PassiveParameters.TryGetValue("SealNose_FamilyIndex", out float f) && float.IsFinite(f);
            int fi = hasFamily ? (int)MathF.Round(f) : -1;
            if (!hasFamily || fi < 0 || fi >= SealNoseV3Families.AllFamilies.Count)
                throw new InvalidOperationException(
                    $"[SealNoseMacro] variant_spec.json missing for Gen{record.Iteration}_Var{record.Variant} (mesh path '{meshPath ?? "<null>"}', "
                    + $"STL path '{record.StlPath ?? "<null>"}') and no valid SealNose_FamilyIndex on the record — refusing to guess a family "
                    + "(no silent plates_y fallback). Use a V3 generator with the SealNoseMacro stage, which writes the spec.");
            string family = SealNoseV3Families.AllFamilies[fi];
            int seed = record.PassiveParameters.TryGetValue("SealNose_Seed", out float s) && float.IsFinite(s) ? (int)MathF.Round(s) : 0;
            var pars = record.ActiveParameters.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal);
            if (pars.Keys.Any(k => k.StartsWith(SealNoseV3Families.WarpPrefix, StringComparison.Ordinal) || k.StartsWith(SealNoseV3Families.BiasPrefix, StringComparison.Ordinal)))
                family += SealNoseV3Families.SpatialSuffix;
            return new SealNoseVariantSpec { Family = family, Seed = seed, Parameters = pars, Iteration = record.Iteration, Variant = record.Variant };
        }

        public static FanCurve LoadFan(string? projectDirectory, string profile = FanCurve.DefaultProfile)
        {
            string path = projectDirectory == null ? "" : Path.Combine(projectDirectory, FanCurve.FileName);
            return FanCache.GetOrAdd(path + "|" + profile, _ => File.Exists(path) ? FanCurve.Load(path, profile) : FanCurve.ArcticP12Builtin);
        }

        public static MacroCalibration LoadCalibration(string? projectDirectory)
        {
            string path = projectDirectory == null ? "" : Path.Combine(projectDirectory, MacroCalibration.FileName);
            return CalibrationCache.GetOrAdd(path, p => File.Exists(p) ? MacroCalibration.Load(p) : MacroCalibration.Builtin());
        }

        /// <summary>Drops the cached fan curves / calibrations (after a re-calibration).</summary>
        public static void ClearCaches() { FanCache.Clear(); CalibrationCache.Clear(); }

        private static string? FindProjectDirectory()
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                string? d = start;
                while (d != null)
                {
                    string cand = Path.Combine(d, "src", "projects", SealNoseHeatExchangerProject.ProjectName);
                    if (Directory.Exists(cand)) return cand;
                    d = Directory.GetParent(d)?.FullName;
                }
            }
            return null;
        }

        // ------------------------------------------------------------------------------------------------------------- evaluation

        /// <summary>All stage metrics of one variant (gates, mechanics, macro solve, shape descriptors).</summary>
        public static Dictionary<string, float> Evaluate(SealNoseVariantSpec spec, FanCurve fan, MacroCalibration cal, float gateVoxelMm = FastGateVoxelMm)
        {
            ArgumentNullException.ThrowIfNull(spec);
            var sw = Stopwatch.StartNew();
            string family = spec.Family;
            string baseFamily = SealNoseV3Families.BaseFamily(family);
            IReadOnlyDictionary<string, double> par = spec.Parameters;
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(par).Clamped();
            ITwoFluidField core = SealNoseV3Families.CreateCoreField(family, par, spec.Seed);
            var m = new Dictionary<string, float>(StringComparer.Ordinal);

            // envelope + joint mechanics (hand calculation, µs)
            EnvelopeCheckResult env = XCrossDucts.CheckEnvelope(p);
            m["FitsPrinterEnvelope"] = env.Fits ? 1f : 0f;
            JointMechanics mech = JointsAndFasteners.ComputePartsAndMechanics(p).Mechanics;
            m["MechanicsSafetyFactor"] = mech.SafetyFactor;
            m["MechanicsDeflectionOk"] = mech.DeflectionOk ? 1f : 0f;

            // SDF gates with the default IntertwinedHullStyle. Optimisation mode (voxel > 0.5 mm) is aliasing-robust:
            // leak / wall are analytically exact (structural X-cross separation, see XCrossManifoldField), bed / mechanics are
            // hand calculations, the joint ring check is a plane check, and the hull overhang is voxelised at ≤ 1.5 mm.
            // The exact 0.5 mm isotropic gate (EvaluateExactGates) is mandatory for the Top-K.
            bool exact = gateVoxelMm <= ExactGateVoxelMm + 1e-4f;
            float vox = exact ? ExactGateVoxelMm : MathF.Min(gateVoxelMm, HullOverhangVoxelMm);
            // coarse mode: overhang / floating only on the smooth lamella-free outer shell (no 1.2 mm lamella confetti at
            // 1.5 mm voxels); the full core incl. lamellae is checked by the exact 0.5 mm Top-K gate
            XCrossFastGateReport g = XCrossManifoldField.EvaluateFastGates(p, core, DefaultHull(), vox, shellOnlyPrintability: !exact);
            double tGates = sw.Elapsed.TotalSeconds;
            m["GateExact"] = exact ? 1f : 0f;
            m["SampledLeakVoxels"] = g.HotColdLeakVoxels;
            m["SampledMinWallMm"] = float.IsFinite(g.MeasuredMinWallMm) ? g.MeasuredMinWallMm : p.SeparatorWallMm;
            m["HotColdLeakVoxels"] = exact ? g.HotColdLeakVoxels : AnalyticLeakVoxels(g);
            m["MeasuredMinWallMm"] = exact ? g.MeasuredMinWallMm : AnalyticMinWallMm(p);
            m["CoreOverhangViolations"] = g.CoreOverhangVoxels;
            m["CoreMaxOverhangDeg"] = g.CoreMaxOverhangDeg;
            m["CoreFloatingStarts"] = g.CoreFloatingStarts;
            m["WarmPocketVolumeMm3"] = g.WarmPocketVolumeMm3;
            m["CoreSolidFraction"] = g.CoreSolidFraction;
            m["KeelFlowBlockageFraction"] = g.KeelFlowBlockageFraction;
            m["JointHasLamellae"] = g.JointHasLamellae ? 1f : 0f;
            m["GateVoxelMm"] = g.VoxelMm;

            // macro solve
            MacroSolveResult r = TwoFluidMacroSolver.SolveFullPart(p, core, baseFamily, fan, cal);
            m["RecoveredHeatW"] = r.RecoveredHeatW;
            m["Cht_HeatRecovery"] = r.HeatRecoveryCold;
            m["Cht_HeatRecovery_Hot"] = r.HeatRecoveryHot;
            m["PressureDrop"] = MathF.Max(r.DeltaPHotPa, r.DeltaPColdPa);
            m["DeltaPHotPa"] = r.DeltaPHotPa;
            m["DeltaPColdPa"] = r.DeltaPColdPa;
            m["QHotM3h"] = r.QHotM3h;
            m["QColdM3h"] = r.QColdM3h;
            m["FlowImbalancePct"] = r.FlowImbalancePct;
            m["InFanStallZone"] = r.InFanStallZone ? 1f : 0f;
            m["OverlapFlowFractionHot"] = r.OverlapFlowFractionHot;
            m["OverlapFlowFractionCold"] = r.OverlapFlowFractionCold;
            m["TotalUaWPerK"] = r.TotalUaWPerK;
            m["NtuMin"] = r.NtuMin;
            m["Macro_EnergyBalanceErrorPct"] = r.EnergyBalanceErrorPct;
            m["Ref15_HeatRecovery"] = r.HeatRecoveryColdAtComparison ?? float.NaN;
            m["Ref15_PressureDropPa"] = r.DeltaPHotAtComparisonPa.HasValue && r.DeltaPColdAtComparisonPa.HasValue
                ? MathF.Max(r.DeltaPHotAtComparisonPa.Value, r.DeltaPColdAtComparisonPa.Value)
                : float.NaN;
            m["Macro_RuntimeSec"] = r.RuntimeSec;

            // shape descriptors for DiverseTopK
            foreach (KeyValuePair<string, float> kv in ShapeDescriptors(family, p, core, g.CoreSolidFraction)) m[kv.Key] = kv.Value;

            m["SealNose_FamilyIndex"] = SealNoseV3Families.IndexOf(family);
            m["SealNose_Seed"] = spec.Seed;
            m["SealNose_Spatial"] = SealNoseV3Families.IsSpatialAlias(family) ? 1f : 0f;
            m["Macro_GateSec"] = (float)tGates;
            m["Macro_StageSec"] = (float)sw.Elapsed.TotalSeconds;
            return m;
        }

        /// <summary>Exact 0.5 mm isotropic gates for the Top-K (same keys as the fast gates, default <see cref="IntertwinedHullStyle"/>).</summary>
        public static XCrossFastGateReport EvaluateExactGates(SealNoseVariantSpec spec, IHullStyle? hull = null, float voxelMm = ExactGateVoxelMm)
        {
            ArgumentNullException.ThrowIfNull(spec);
            XCrossParams p = SealNoseV3Families.ExtractXCrossParams(spec.Parameters).Clamped();
            return XCrossManifoldField.EvaluateFastGates(p, SealNoseV3Families.CreateCoreField(spec.Family, spec.Parameters, spec.Seed), hull ?? DefaultHull(), voxelMm);
        }

        /// <summary>Voxel size of the hull-overhang part of the optimisation gates [mm].</summary>
        public const float HullOverhangVoxelMm = 1.5f;

        /// <summary>Default hull style of the V3 gates (intertwined, default config).</summary>
        public static IHullStyle DefaultHull() => new IntertwinedHullStyle();

        /// <summary>
        /// Leak voxels for the optimisation gates: the X-cross separation is structurally leak-free (warm &lt; 0 and cold &lt; 0
        /// are mutually exclusive by construction), so coarse-voxel sampling can only report true leaks; the count is kept.
        /// </summary>
        public static float AnalyticLeakVoxels(XCrossFastGateReport g) => g.HotColdLeakVoxels;

        /// <summary>
        /// Analytic minimum separator wall: the exact separation SDFs guarantee <c>hot + cold ≥ w</c> wherever the lamella
        /// field decides (plan §5.3), so the wall equals <see cref="XCrossParams.SeparatorWallMm"/>; the coarse Lipschitz
        /// sampling (aliasing-prone) is reported as <c>SampledMinWallMm</c> only.
        /// </summary>
        public static float AnalyticMinWallMm(XCrossParams p) => p.SeparatorWallMm;

        /// <summary>
        /// <c>Shape_*</c> descriptors: large form (core height, waist, depth normalised to their parameter ranges), local
        /// closure of a 40 mm block at the core centre (porosity, exchange area density [1/mm], D_h [mm], structure-tensor
        /// anisotropy), core solid fraction and the normalised family index.
        /// </summary>
        public static Dictionary<string, float> ShapeDescriptors(string family, XCrossParams p, ITwoFluidField core, float coreSolidFraction)
        {
            var field = new XCrossManifoldField(core, p);
            ClosureSums sums = MacroClosure.SampleCell(q => field.EvaluateFluids(q), new Vector3(-20f), new Vector3(40f), p.SeparatorWallMm, 14);
            ClosureCell c = MacroClosure.Finalize(sums, p.SeparatorWallMm);
            float Norm(string name, float v)
            {
                XCrossParamInfo i = XCrossParams.DescribeParameters().First(x => x.Name == name);
                return (float)Math.Clamp((v - i.Min) / Math.Max(1e-9, i.Max - i.Min), 0.0, 1.0);
            }
            float mMax = MathF.Max(c.M.X, MathF.Max(c.M.Y, c.M.Z)), mMin = MathF.Min(c.M.X, MathF.Min(c.M.Y, c.M.Z));
            int n = SealNoseV3Families.AllFamilies.Count;
            return new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["Shape_CoreHeightNorm"] = Norm(nameof(XCrossParams.CoreHeightMm), p.CoreHeightMm),
                ["Shape_WaistNorm"] = Norm(nameof(XCrossParams.WaistWidthMm), p.WaistWidthMm),
                ["Shape_DepthNorm"] = Norm(nameof(XCrossParams.DepthMidMm), p.DepthMidMm),
                ["Shape_Porosity"] = Math.Clamp(c.EpsHot + c.EpsCold, 0f, 1f),
                ["Shape_SurfaceAreaDensity"] = c.ExchangeAreaPerM / 1000f,
                ["Shape_DhMm"] = 500f * (c.DhHotM + c.DhColdM),
                ["Shape_Anisotropy"] = mMax - mMin,
                ["Shape_SolidFraction"] = coreSolidFraction,
                ["Shape_FamilyIndex"] = n > 1 ? SealNoseV3Families.IndexOf(family) / (float)(n - 1) : 0f
            };
        }

        internal static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
