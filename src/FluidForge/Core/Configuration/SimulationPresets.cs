using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace FluidForge.Core
{
    /// <summary>
    /// Describes a curated Layer 1.5 physics and workflow preset applied after code defaults
    /// and before project-level JSON files.
    /// </summary>
    public sealed class PresetDefinition
    {
        private readonly JsonObject _simulationOverrides;
        private readonly Dictionary<string, JsonObject> _solverOverrides;
        private readonly JsonObject? _stepOptions;

        public PresetDefinition(
            string name,
            string domain,
            string flowRegime,
            string accuracy,
            string description,
            bool isPlaceholder,
            JsonObject simulationOverrides,
            IReadOnlyDictionary<string, JsonObject>? solverOverrides = null,
            string? formerName = null,
            JsonObject? stepOptions = null)
        {
            FormerName = formerName;
            _stepOptions = stepOptions == null ? null : (JsonObject)stepOptions.DeepClone();
            Name = name;
            Domain = domain;
            FlowRegime = flowRegime;
            Accuracy = accuracy;
            Description = description;
            IsPlaceholder = isPlaceholder;
            _simulationOverrides = (JsonObject)simulationOverrides.DeepClone();
            _solverOverrides = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

            if (solverOverrides != null)
            {
                foreach (KeyValuePair<string, JsonObject> entry in solverOverrides)
                {
                    string key = NormalizeKey(entry.Key);
                    _solverOverrides[key] = (JsonObject)entry.Value.DeepClone();
                }
            }
        }

        /// <summary>Canonical preset name, e.g. <c>"External3D:Turbulent:Medium"</c>.</summary>
        public string Name { get; }

        /// <summary>Physical domain: <c>"External2D"</c>, <c>"External3D"</c>, or <c>"Internal3D"</c>.</summary>
        public string Domain { get; }

        /// <summary>Flow regime the preset is made for; currently always <c>"Turbulent"</c>.</summary>
        public string FlowRegime { get; }

        /// <summary>Name used before the flow regime became part of it, e.g. <c>"External3D:Medium"</c>; still accepted as an alias.</summary>
        public string LegacyName => $"{Domain}:{Accuracy}";

        /// <summary>
        /// WP 7.5-FEM.3C: full three-part name the preset had before its flow regime was renamed (e.g.
        /// <c>"Fem:StaticLinear:StandardFine"</c> for <c>"Fem:Structural:StandardFine"</c>); still accepted as an alias.
        /// <c>null</c> for presets that were never renamed.
        /// </summary>
        public string? FormerName { get; }

        /// <summary>
        /// Name that enters configuration fingerprints: the former name of a renamed preset, so the rename changes no
        /// fingerprint and existing projects, journals and calibrations continue unchanged.
        /// </summary>
        public string FingerprintName => FormerName ?? Name;

        /// <summary>
        /// WP 7.5-FEM.3C: true for presets that configure a workflow step (<c>TopoOpt:*</c> on a <c>TopologyOptimize</c> step)
        /// instead of <c>simulation.json</c> / <c>solvers/*.json</c>.
        /// </summary>
        public bool IsStepPreset => _stepOptions != null;

        /// <summary>
        /// Deep clone of the step option base values (<c>TopoOpt:*</c>: <c>VoxelsPerMinMember</c>, <c>SolverTolerance</c>,
        /// <c>FinalSolverTolerance</c>, <c>MaxIterations</c>); explicit step <c>Options</c> win. <c>null</c> for simulation presets.
        /// </summary>
        public JsonObject? StepOptions => _stepOptions == null ? null : (JsonObject)_stepOptions.DeepClone();

        /// <summary>Accuracy/budget tier: <c>"FastAndDirty"</c>, <c>"Medium"</c>, or <c>"StandardFine"</c>.</summary>
        public string Accuracy { get; }

        /// <summary>Human-readable summary of intended use and key settings.</summary>
        public string Description { get; }

        /// <summary>True for presets awaiting a future solver backend (e.g. Phase 3 OpenFOAM).</summary>
        public bool IsPlaceholder { get; }

        /// <summary>Returns a deep clone of the <c>simulation.json</c> overlay for this preset.</summary>
        public JsonObject SimulationOverrides => (JsonObject)_simulationOverrides.DeepClone();

        /// <summary>
        /// Returns a case-insensitive dictionary containing deep clones of all solver overlays
        /// (keys like <c>"solvers/su2.json"</c>, <c>"solvers/gmsh.json"</c>).
        /// </summary>
        public IReadOnlyDictionary<string, JsonObject> SolverOverrides
        {
            get
            {
                var copy = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, JsonObject> entry in _solverOverrides)
                    copy[entry.Key] = (JsonObject)entry.Value.DeepClone();
                return copy;
            }
        }

        /// <summary>
        /// Returns a deep clone of the solver overlay for <paramref name="relativeName"/>
        /// (e.g. <c>"solvers/su2.json"</c>), or <c>null</c> if this preset does not override that file.
        /// </summary>
        public JsonObject? GetSolverOverrides(string relativeName)
        {
            if (string.IsNullOrWhiteSpace(relativeName)) return null;
            return _solverOverrides.TryGetValue(NormalizeKey(relativeName), out JsonObject? obj)
                ? (JsonObject)obj.DeepClone()
                : null;
        }

        private static string NormalizeKey(string key) => key.Trim().Replace('\\', '/');
    }

    /// <summary>
    /// Registry of curated presets (Layer 1.5 configuration), named <c>Domain:FlowRegime:Accuracy</c>.
    /// </summary>
    public static class SimulationPresets
    {
        private static readonly IReadOnlyList<PresetDefinition> Catalog = BuildCatalog();
        private static readonly Dictionary<string, PresetDefinition> ByName = BuildLookup(Catalog);
        private static readonly Dictionary<string, PresetDefinition> ByLegacyName = BuildLegacyLookup(Catalog);
        private static readonly ConcurrentDictionary<string, bool> ReportedLegacyNames = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> Shorthands = new(StringComparer.OrdinalIgnoreCase)
        {
            // Phase 5.1 WP10: shorthands resolve to the production preset. FastAndDirty / Medium must be named
            // explicitly and are for trying things out only.
            ["External2D"] = "External2D:Turbulent:StandardFine",
            ["External3D"] = "External3D:Turbulent:StandardFine",
            ["Internal3D"] = "Internal3D:Turbulent:StandardFine",
            ["Fem"] = "Fem:Structural:StandardFine",
            // WP 7.5-FEM.3C: native grower step presets; the two-part names are the documented short forms (no notice).
            ["TopoOpt"] = "TopoOpt:Native:StandardFine",
            ["TopoOpt:FastAndDirty"] = "TopoOpt:Native:FastAndDirty",
            ["TopoOpt:Medium"] = "TopoOpt:Native:Medium",
            ["TopoOpt:StandardFine"] = "TopoOpt:Native:StandardFine",
            ["Thermal"] = "Thermal:Convection:StandardFine"
        };

        /// <summary>
        /// Former accuracy tier names (renamed 2026-12-18 so the name says how fine a tier is) mapped to the current ones.
        /// Old preset names (e.g. <c>Internal3D:Turbulent:VerificationFine</c>, <c>Fem:StaticLinear:Standard</c>) keep
        /// working: they resolve to the renamed preset and print a notice once.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> FormerAccuracyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["VerificationFine"] = "StandardFine",
            ["StandardRans"] = "Medium",
            ["Standard"] = "Medium",
            ["FastConcept"] = "FastAndDirty"
        };

        /// <summary>Accuracy tiers from coarsest to finest.</summary>
        public static readonly IReadOnlyList<string> AccuracyTiers = new[] { "FastAndDirty", "Medium", "StandardFine" };

        /// <summary>The current accuracy tier name for a current or former one (unknown names unchanged).</summary>
        public static string CanonicalAccuracy(string accuracy)
            => FormerAccuracyNames.TryGetValue(accuracy.Trim(), out string? current) ? current : accuracy.Trim();

        /// <summary>
        /// WP 7.5-FEM.3C: former <c>Domain:FlowRegime</c> prefixes mapped to the current ones. The structural FEM presets cover
        /// <c>StaticLinear</c>, <c>Buckling</c> and <c>Frequency</c> (the analysis type comes from <c>solvers/fem.json</c>), so
        /// <c>Fem:StaticLinear:*</c> became <c>Fem:Structural:*</c>; the old names keep working and print a notice once.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> FormerRegimeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Fem:StaticLinear"] = "Fem:Structural"
        };

        /// <summary>
        /// The preset name with a former accuracy tier and a former flow regime replaced by the current ones
        /// (<c>Fem:StaticLinear:Standard</c> → <c>Fem:Structural:Medium</c>).
        /// </summary>
        public static string CanonicalName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name;
            string[] parts = name.Trim().Split(':');
            parts[^1] = CanonicalAccuracy(parts[^1]);
            if (parts.Length == 3 && FormerRegimeNames.TryGetValue($"{parts[0]}:{parts[1]}", out string? regime))
            {
                string[] current = regime.Split(':');
                parts[0] = current[0];
                parts[1] = current[1];
            }
            return string.Join(":", parts);
        }

        /// <summary>
        /// WP 7.5-FEM.3C: the name a preset reference contributes to configuration fingerprints. A name that resolves to a
        /// renamed preset through its canonical or former three-part name maps to the former name
        /// (<c>Fem:Structural:StandardFine</c> and <c>Fem:StaticLinear:StandardFine</c> → <c>Fem:StaticLinear:StandardFine</c>),
        /// so old and new names hash identically and existing projects keep their fingerprints. Every other value
        /// (shorthands, two-part names, other presets, unknown names, <c>Custom</c>) is returned unchanged.
        /// </summary>
        public static string? FingerprintName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name;
            string trimmed = name.Trim();
            if (TryGet(trimmed, out PresetDefinition? preset) && preset!.FormerName != null
                && (trimmed.Equals(preset.Name, StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals(preset.FormerName, StringComparison.OrdinalIgnoreCase)))
                return preset.FormerName;
            return name;
        }

        /// <summary>Rank of a (current or former) tier: 0 = FastAndDirty, 1 = Medium, 2 = StandardFine, -1 unknown.</summary>
        public static int AccuracyRank(string? presetOrAccuracy)
        {
            if (string.IsNullOrWhiteSpace(presetOrAccuracy)) return -1;
            string accuracy = CanonicalAccuracy(presetOrAccuracy.Split(':').Last());
            for (int i = 0; i < AccuracyTiers.Count; i++)
                if (string.Equals(AccuracyTiers[i], accuracy, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// <summary>Accuracy tier of production runs. Only results computed with it may be called a design result.</summary>
        public const string ProductionAccuracy = "StandardFine";

        /// <summary>Prefix of every non-production preset description.</summary>
        public const string ExplorationNote = "EXPLORATION ONLY (testing, smoke runs, parameter-space exploration; never a final design; recompute at StandardFine). ";

        /// <summary>Prefix of every production preset description.</summary>
        public const string ProductionNote = "PRODUCTION DEFAULT (results may be used as a design result if all gates pass). ";

        /// <summary>True for the production tier (<c>*:StandardFine</c>).</summary>
        public static bool IsProduction(string? presetName)
            => !string.IsNullOrWhiteSpace(presetName)
               && TryGet(presetName, out PresetDefinition? p)
               && string.Equals(p!.Accuracy, ProductionAccuracy, StringComparison.OrdinalIgnoreCase);

        /// <summary>All curated presets in canonical matrix order.</summary>
        public static IReadOnlyList<PresetDefinition> All => Catalog;

        /// <summary>
        /// Looks up a preset by canonical name, former two-part name, or domain shorthand (<c>"External2D"</c>,
        /// <c>"External3D"</c>, <c>"Internal3D"</c>). Empty or <c>"Custom"</c> yields <c>false</c>.
        /// </summary>
        public static bool TryGet(string? name, out PresetDefinition? preset)
        {
            preset = null;
            if (string.IsNullOrWhiteSpace(name)) return false;

            string trimmed = name.Trim();
            if (trimmed.Equals("Custom", StringComparison.OrdinalIgnoreCase)) return false;

            if (Shorthands.TryGetValue(trimmed, out string? canonical))
                trimmed = canonical;
            trimmed = CanonicalName(trimmed); // former tier names (VerificationFine, StandardRans, Standard, FastConcept)

            return ByName.TryGetValue(trimmed, out preset) || ByLegacyName.TryGetValue(trimmed, out preset);
        }

        /// <summary>
        /// Resolves <paramref name="name"/> to a <see cref="PresetDefinition"/>, or returns <c>null</c>
        /// when empty or <c>"Custom"</c>. Former two-part names print a notice once per process.
        /// Throws a clear <c>[CONFIG]</c> error on unknown names.
        /// </summary>
        public static PresetDefinition? Resolve(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            string trimmed = name.Trim();
            if (trimmed.Equals("Custom", StringComparison.OrdinalIgnoreCase)) return null;

            if (TryGet(trimmed, out PresetDefinition? preset))
            {
                bool former = !trimmed.Equals(preset!.Name, StringComparison.OrdinalIgnoreCase)
                              && !Shorthands.ContainsKey(trimmed);
                if (former && ReportedLegacyNames.TryAdd(trimmed, true))
                    Console.WriteLine($"{OutputConventions.ConfigTag} Notice: Preset '{trimmed}' is now called '{preset.Name}'; the old name still works.");
                return preset;
            }

            string validList = string.Join(", ", Catalog.Select(p => p.Name));
            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} Unknown Preset '{name}'. "
                + $"Valid presets are: {validList} "
                + "(or 'Custom' / empty for none; shorthands 'External2D', 'External3D', 'Internal3D' map to ':Turbulent:StandardFine', "
                + "'Fem' maps to 'Fem:Structural:StandardFine' (former names 'Fem:StaticLinear:*' still work) and 'TopoOpt' maps to "
                + "'TopoOpt:Native:StandardFine' (also 'TopoOpt:FastAndDirty|Medium|StandardFine')).");
        }

        /// <summary>
        /// <see cref="Resolve"/> for <c>simulation.json</c> / stage <c>Preset</c> values: step presets (<c>TopoOpt:*</c>) are
        /// rejected with a clear <c>[CONFIG]</c> error because they belong on a <c>TopologyOptimize</c> workflow step.
        /// </summary>
        public static PresetDefinition? ResolveSimulationPreset(string? name)
        {
            PresetDefinition? preset = Resolve(name);
            if (preset != null && preset.IsStepPreset)
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} Preset '{name?.Trim()}' ({preset.Name}) configures the native grower and belongs on a "
                    + "TopologyOptimize workflow step (\"Preset\" or Options.Preset), not in simulation.json or a stage.");
            return preset;
        }

        /// <summary>
        /// <see cref="Resolve"/> for a <c>TopologyOptimize</c> step: only <c>TopoOpt:*</c> presets are accepted.
        /// </summary>
        public static PresetDefinition? ResolveStepPreset(string? name)
        {
            PresetDefinition? preset = Resolve(name);
            if (preset != null && !preset.IsStepPreset)
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} Preset '{name?.Trim()}' ({preset.Name}) is a simulation preset; a TopologyOptimize step accepts "
                    + "only 'TopoOpt:FastAndDirty', 'TopoOpt:Medium', 'TopoOpt:StandardFine' (or 'TopoOpt:Native:*', shorthand 'TopoOpt').");
            return preset;
        }

        /// <summary>
        /// Preset name of a <c>TopologyOptimize</c> step: the step property <c>Preset</c>, else <c>Options.Preset</c>
        /// (<c>null</c> when neither is set).
        /// </summary>
        public static string? StepPresetName(string? stepPreset, JsonObject? options)
        {
            if (!string.IsNullOrWhiteSpace(stepPreset)) return stepPreset.Trim();
            if (options?["Preset"] is JsonValue v && v.TryGetValue(out string? fromOptions) && !string.IsNullOrWhiteSpace(fromOptions))
                return fromOptions.Trim();
            return null;
        }

        private static Dictionary<string, PresetDefinition> BuildLookup(IReadOnlyList<PresetDefinition> items)
        {
            var dict = new Dictionary<string, PresetDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (PresetDefinition item in items)
                dict[item.Name] = item;
            return dict;
        }

        private static Dictionary<string, PresetDefinition> BuildLegacyLookup(IReadOnlyList<PresetDefinition> items)
        {
            var dict = new Dictionary<string, PresetDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (PresetDefinition item in items)
                dict.TryAdd(item.LegacyName, item);
            return dict;
        }

        private static IReadOnlyList<PresetDefinition> BuildCatalog() => new PresetDefinition[]
        {
            // --- External2D ---
            new(
                name: "External2D:Turbulent:FastAndDirty",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "FastAndDirty",
                description: ExplorationNote + "Fast 2D aerodynamic screening with coarse manual mesh (1.5x), relaxed SU2 budget, and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 1500,
                    ["CauchyElements"] = 200,
                    ["CauchyTolerance"] = "1e-4",
                    ["MeshRefinementFactor"] = 1.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 2,
                        ["AutoRestartOnDrift"] = true,
                        ["TargetYPlus"] = 1.5f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["TargetYPlus"] = 1.5f,
                        ["FarfieldRadiusFactor"] = 200.0f
                    }
                }),

            new(
                name: "External2D:Turbulent:Medium",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "Medium",
                description: ExplorationNote + "Balanced 2D RANS optimization with auto mesh calibration (5%), y+ ~ 1.0, 500c farfield, and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 3000,
                    ["CauchyElements"] = 300,
                    ["CauchyTolerance"] = "5e-5",
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Auto",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 2,
                        ["AutoRestartOnDrift"] = true,
                        ["TargetYPlus"] = 1.0f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["TargetYPlus"] = 1.0f,
                        ["FarfieldRadiusFactor"] = 500.0f
                    }
                }),

            new(
                name: "External2D:Turbulent:StandardFine",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "StandardFine",
                description: ProductionNote + "High-accuracy 2D RANS (NASA-TMR aligned) with manual fine 0.5x mesh (surface cells 0.0015 chord), calibration & verification off, y+ ~ 0.8, BL growth 1.15, SlopeLimiterFlow VAN_ALBADA_EDGE (parameter-free; VenkatLimiterCoeff 0.5), SA nu_tilde/nu=3, 10k iters (Cauchy 5e-6 / floor 2e-6). Optimizer budget (MaxIterations, VariantsPerIteration, AutoStop) is set by the project, not the preset.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 10000,
                    ["CauchyElements"] = 500,
                    ["CauchyTolerance"] = "5e-6",
                    ["CauchyToleranceFloor"] = "2e-6",
                    ["MeshRefinementFactor"] = 0.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 2,
                        ["AutoRestartOnDrift"] = true,
                        ["PlateauChunkIterations"] = 1000,
                        ["TargetYPlus"] = 0.8f,
                        ["SlopeLimiterFlow"] = "VAN_ALBADA_EDGE",
                        ["VenkatLimiterCoeff"] = 0.5f,
                        ["FreestreamNuFactor"] = 3.0f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["TargetYPlus"] = 0.8f,
                        ["FarfieldRadiusFactor"] = 500.0f,
                        ["BoundaryLayerGrowthRate"] = 1.15f,
                        ["SurfaceCellSizeFactor"] = 0.003f,
                        ["NearfieldCellSizeFactor"] = 0.015f,
                        ["WakeLengthFactor"] = 5.0f,
                        ["WakeCellSizeFactor"] = 0.015f,
                        ["DetailBox"] = true,
                        ["DetailBoxLengthFactor"] = 1.5f,
                        ["DetailBoxWidthFactor"] = 0.3f,
                        ["DetailBoxCellSizeFactor"] = 0.008f,
                        ["EdgeRefinementFactor"] = 0.2f,
                        ["EdgeRefinementDistanceFactor"] = 0.08f
                    }
                }),

            // --- External3D ---
            new(
                name: "External3D:Turbulent:FastAndDirty",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "FastAndDirty",
                description: ExplorationNote + "Fast 3D external CFD smoke-test/concept run with manual 1.5x mesh, prism y+ ~ 2.0 (SU2) / wall functions y+ ~ 50 (OpenFOAM, up to 2k iters in 500-iter blocks, 30% trailing window), DetailBox off, and verification off. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 2000,
                    ["CauchyElements"] = 200,
                    ["CauchyTolerance"] = "1e-4",
                    ["MeshRefinementFactor"] = 1.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 3,
                        ["AutoRestartOnDrift"] = true,
                        ["TargetYPlus"] = 2.0f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["BoundaryLayerMode"] = "Prism",
                        ["TargetYPlus"] = 2.0f,
                        ["DetailBox"] = false
                    },
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        // E6: at this tier the 85 % layer coverage gate only warns (the hard minimum
                        // MinLayerCoveragePercent stays). FastAndDirty results are Exploration-grade screening anyway;
                        // docs/physics-presets.md explains why the gate makes no sense here.
                        ["LayerCoverageGate"] = "Warn",
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "External3D",
                        ["SymmetryPlane"] = "None",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 60.0f,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 2000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 500,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["Drag"] = "Drag",
                            ["Lift"] = "Lift"
                        }
                    }
                }),

            new(
                name: "External3D:Turbulent:Medium",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "Medium",
                description: ExplorationNote + "Balanced 3D external RANS optimization with auto mesh calibration (5%), prism y+ ~ 1.5 (SU2) / wall functions y+ ~ 50 (OpenFOAM, up to 4k iters in 1k blocks, 30% trailing window), and Top-3 verification. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 3000,
                    ["CauchyElements"] = 300,
                    ["CauchyTolerance"] = "5e-5",
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Auto",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 3,
                        ["AutoRestartOnDrift"] = true,
                        ["TargetYPlus"] = 1.5f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["BoundaryLayerMode"] = "Prism",
                        ["TargetYPlus"] = 1.5f,
                        ["DetailBox"] = false
                    },
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "External3D",
                        ["SymmetryPlane"] = "None",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 120.0f,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 4000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 1e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["Drag"] = "Drag",
                            ["Lift"] = "Lift"
                        }
                    }
                }),

            new(
                name: "External3D:Turbulent:StandardFine",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "StandardFine",
                description: ProductionNote + "High-accuracy 3D external RANS with manual fine 0.8x mesh, calibration & verification off, prism y+ ~ 1.0, smooth off-body growth (0.15), VAN_ALBADA_EDGE limiter, DetailBox on, 8k SU2 iterations (Cauchy 1e-5 / floor 1e-6), and up to 10k OpenFOAM iterations in 1k blocks with 30% trailing window.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["Su2MaxIterations"] = 8000,
                    ["CauchyElements"] = 500,
                    ["CauchyTolerance"] = "1e-5",
                    ["CauchyToleranceFloor"] = "1e-6",
                    ["MeshRefinementFactor"] = 0.8f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/su2.json"] = new JsonObject
                    {
                        ["Dimensions"] = 3,
                        ["AutoRestartOnDrift"] = true,
                        ["PlateauChunkIterations"] = 1000,
                        ["SlopeLimiterFlow"] = "VAN_ALBADA_EDGE",
                        ["TargetYPlus"] = 1.0f
                    },
                    ["solvers/gmsh.json"] = new JsonObject
                    {
                        ["BoundaryLayerMode"] = "Prism",
                        ["TargetYPlus"] = 1.0f,
                        ["DetailBox"] = true,
                        ["VolumeGrowthRate"] = 0.15f,
                        ["BoundaryLayerGrowthRate"] = 1.2f,
                        ["BoundaryLayerCoverage"] = 1.5f
                    },
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "External3D",
                        ["SymmetryPlane"] = "None",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 200.0f,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 30.0f,
                        ["SecondOrderTurbulence"] = true,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 10000,
                        ["WriteInterval"] = 500,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-5f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["Drag"] = "Drag",
                            ["Lift"] = "Lift"
                        }
                    }
                }),

            // --- Internal3D (OpenFOAM internal flow) ---
            new(
                name: "Internal3D:Turbulent:FastAndDirty",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "FastAndDirty",
                description: ExplorationNote + "Fast 3D internal OpenFOAM screening with manual 1.5x mesh, automatic wall layers, wall functions at y+ ~ 50, up to 2k simpleFoam iterations in 500-iter convergence blocks, 30% trailing window, and verification off. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        // E6: at this tier the 85 % layer coverage gate only warns (the hard minimum
                        // MinLayerCoveragePercent stays). FastAndDirty results are Exploration-grade screening anyway;
                        // docs/physics-presets.md explains why the gate makes no sense here.
                        ["LayerCoverageGate"] = "Warn",
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 10.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 1,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 2000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 500,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["PressureDrop"] = "PressureDrop"
                        }
                    }
                }),

            new(
                name: "Internal3D:Turbulent:Medium",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "Medium",
                description: ExplorationNote + "Balanced 3D internal OpenFOAM RANS optimization with auto mesh calibration (5%), automatic wall layers, wall functions at y+ ~ 50, up to 4k simpleFoam iterations in 1k convergence blocks, 30% trailing window, and Top-3 verification. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Auto",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 20.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 2,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 4000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 1e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["PressureDrop"] = "PressureDrop"
                        }
                    }
                }),

            new(
                name: "Internal3D:Turbulent:StandardFine",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "StandardFine",
                description: ProductionNote + "High-accuracy 3D internal OpenFOAM RANS with manual fine 1.0x mesh (32 wall cells per inlet diameter, at least 12 across the smallest port, automatic wall layers, wall functions at y+ ~ 30, 2nd-order turbulence, up to 10k simpleFoam iterations in 1k convergence blocks, 30% trailing window), calibration & verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 32.0f,
                        ["CellsPerSmallestPort"] = 12.0f,
                        ["SurfaceRefinementLevelMin"] = 2,
                        ["SurfaceRefinementLevelMax"] = 2,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 30.0f,
                        ["SecondOrderTurbulence"] = true,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 10000,
                        ["WriteInterval"] = 500,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-5f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["PressureDrop"] = "PressureDrop"
                        }
                    }
                }),

            // --- Fem (CalculiX + Gmsh structural FEM) ---
            new(
                name: "Fem:Structural:FastAndDirty",
                domain: "Fem",
                flowRegime: "Structural",
                accuracy: "FastAndDirty",
                formerName: "Fem:StaticLinear:FastAndDirty",
                description: ExplorationNote + "Fast 3D structural FEM (StaticLinear, Buckling, Frequency): quadratic C3D10, relative sizing h = min(L/12, t_min/1), curvature 12 per circle, no convergence check (element budget is a hardware limit derived from MaxRamGb, not part of the preset). Documented accuracy (WP9 suite): <= 15 % on deflection and reference-point stress.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/fem.json"] = new JsonObject
                    {
                        ["ElementOrder"] = 2,
                        ["ElementsPerCharacteristicLength"] = 12.0,
                        ["ElementsThroughThickness"] = 1.0,
                        ["CurvatureElementsPerCircle"] = 12,
                        ["MeshConvergenceCheck"] = false,
                        ["OptimizeNetgen"] = false
                    }
                }),

            new(
                name: "Fem:Structural:Medium",
                domain: "Fem",
                flowRegime: "Structural",
                accuracy: "Medium",
                formerName: "Fem:StaticLinear:Medium",
                description: ExplorationNote + "Balanced 3D structural FEM (StaticLinear, Buckling, Frequency): quadratic C3D10, relative sizing h = min(L/25, t_min/2), curvature 24 per circle, no convergence check (element budget is a hardware limit derived from MaxRamGb, not part of the preset). Documented accuracy (WP9 suite): <= 5 % on deflection and reference-point stress.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual", // FEM sizing is relative to the geometry; mesh adequacy is checked by the StandardFine convergence check
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/fem.json"] = new JsonObject
                    {
                        ["ElementOrder"] = 2,
                        ["ElementsPerCharacteristicLength"] = 25.0,
                        ["ElementsThroughThickness"] = 2.0,
                        ["CurvatureElementsPerCircle"] = 24,
                        ["MeshConvergenceCheck"] = false,
                        ["OptimizeNetgen"] = true
                    }
                }),

            new(
                name: "Fem:Structural:StandardFine",
                domain: "Fem",
                flowRegime: "Structural",
                accuracy: "StandardFine",
                formerName: "Fem:StaticLinear:StandardFine",
                description: ProductionNote + "3D structural FEM (StaticLinear, Buckling, Frequency): quadratic C3D10, relative sizing h = min(L/50, t_min/3), curvature 48 per circle, mesh-convergence check at h/1.5 with stress-singularity detection, equilibrium/energy gates. Standalone runs check every part at h and h/1.5; optimization loops run the single production mesh h per candidate and verify the Top-3 champions with h + h/1.5 (ChampionVerification FinalTopN), which alone reach ResultGrade Final. Element budget is a hardware limit derived from MaxRamGb, not part of the preset. Verified (WP9 suite): <= 2 % on every benchmark incl. thin-walled and x0.1/x10 scaled parts.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    // WP 7.5-FEM.3A: loop candidates run the single production mesh; the Top-3 champions get h + h/1.5
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/fem.json"] = new JsonObject
                    {
                        ["ElementOrder"] = 2,
                        ["ElementsPerCharacteristicLength"] = 50.0,
                        ["ElementsThroughThickness"] = 3.0,
                        ["CurvatureElementsPerCircle"] = 48,
                        ["MeshConvergenceCheck"] = true,
                        ["OptimizeNetgen"] = true
                    }
                }),

            // --- TopoOpt (native C# grower step presets, WP 7.5-FEM.3C) ---
            // Accuracy only: voxels per minimum member, solver tolerances and the iteration cap. d_min, R, L_br and the RAM
            // budget are still derived from printer / design space per WP 7.5-FEM.2 section E; no hardware limit here.
            TopoOptPreset("FastAndDirty", ExplorationNote + "Native C# grower (TopologyOptimize step) for quick layout exploration: 2 voxels per minimum member size (h = d_min/2), loop FCG tolerance 1e-4, final 0/1 evaluation 1e-5, at most 80 iterations. d_min, R, L_br and memory are derived from printer / design space.",
                voxelsPerMinMember: 2.0, solverTolerance: 1e-4, finalSolverTolerance: 1e-5, maxIterations: 80),
            TopoOptPreset("Medium", ExplorationNote + "Native C# grower (TopologyOptimize step), balanced: 3 voxels per minimum member size (h = d_min/3, plan default), loop FCG tolerance 1e-4, final 0/1 evaluation 1e-6, at most 120 iterations. d_min, R, L_br and memory are derived from printer / design space.",
                voxelsPerMinMember: 3.0, solverTolerance: 1e-4, finalSolverTolerance: 1e-6, maxIterations: 120),
            TopoOptPreset("StandardFine", ProductionNote + "Native C# grower (TopologyOptimize step): 3 voxels per minimum member size (h = d_min/3, RAM-safe plan default), tighter loop FCG tolerance 1e-5, final 0/1 evaluation 1e-6, at most 200 iterations. d_min, R, L_br and memory are derived from printer / design space.",
                voxelsPerMinMember: 3.0, solverTolerance: 1e-5, finalSolverTolerance: 1e-6, maxIterations: 200),

            // --- Thermal (OpenFOAM buoyantSimpleFoam single-region convective heat transfer) ---
            new(
                name: "Thermal:Convection:FastAndDirty",
                domain: "Thermal",
                flowRegime: "Convection",
                accuracy: "FastAndDirty",
                description: ExplorationNote + "Fast single-region convective heat transfer screening (buoyantSimpleFoam) with manual 1.5x mesh (10 cells/Dh), wall functions y+ ~ 50, Prt = 0.85, energy balance gate Warn (10%), and verification off. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["LayerCoverageGate"] = "Warn",
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 10.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 1,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 2000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 500,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["HeatTransfer"] = "Thermal_HeatTransferW",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Thermal"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxEnergyBalanceErrorPercent"] = 10.0f,
                            ["EnergyBalanceGate"] = "Warn"
                        }
                    }
                }),

            new(
                name: "Thermal:Convection:Medium",
                domain: "Thermal",
                flowRegime: "Convection",
                accuracy: "Medium",
                description: ExplorationNote + "Balanced single-region convective heat transfer optimization (buoyantSimpleFoam) with auto mesh calibration (5%), 20 cells/Dh, wall functions y+ ~ 50, Prt = 0.85, hard energy balance gate (<= 2%), and Top-3 verification. OpenFOAM uses SPDP mixed precision when an SPDP build is installed (else DP).",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Auto",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["MixedPrecision"] = true, // SPDP if an SPDP OpenFOAM build is installed, else clean DP fallback
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 20.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 2,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["SecondOrderTurbulence"] = false,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 4000,
                        ["WriteInterval"] = 200,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 1e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["HeatTransfer"] = "Thermal_HeatTransferW",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Thermal"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxEnergyBalanceErrorPercent"] = 2.0f,
                            ["EnergyBalanceGate"] = "Fail"
                        }
                    }
                }),

            new(
                name: "Thermal:Convection:StandardFine",
                domain: "Thermal",
                flowRegime: "Convection",
                accuracy: "StandardFine",
                description: ProductionNote + "High-accuracy single-region convective heat transfer (buoyantSimpleFoam) with manual fine 1.0x mesh (32 cells/Dh, >= 12 across smallest port), wall functions y+ ~ 30, 2nd-order turbulence, Prt = 0.85, hard energy balance gate (<= 2%), up to 10k iterations in 1k blocks, calibration & verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 32.0f,
                        ["CellsPerSmallestPort"] = 12.0f,
                        ["SurfaceRefinementLevelMin"] = 2,
                        ["SurfaceRefinementLevelMax"] = 2,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 30.0f,
                        ["SecondOrderTurbulence"] = true,
                        ["AutoRestartOnDrift"] = true,
                        ["EndTime"] = 10000,
                        ["WriteInterval"] = 500,
                        ["ConvergenceCheckInterval"] = 1000,
                        ["TrailingWindowFraction"] = 0.30f,
                        ["ResidualTarget"] = 5e-5f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["HeatTransfer"] = "Thermal_HeatTransferW",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Thermal"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxEnergyBalanceErrorPercent"] = 2.0f,
                            ["EnergyBalanceGate"] = "Fail"
                        }
                    }
                }),

            // Thermal:CHT:* / Thermal:CHTLaminar:* deliberately keep MixedPrecision at its default (false = DP): the coupled
            // multi-region CHT energy-balance gates stay double precision; opt in manually with "MixedPrecision": true.
            new(
                name: "Thermal:CHT:FastAndDirty",
                domain: "Thermal",
                flowRegime: "CHT",
                accuracy: "FastAndDirty",
                description: ExplorationNote + "Fast multi-region conjugate heat transfer exploration (chtMultiRegionSimpleFoam) with manual 1.5x conformal mesh (10 cells/Dh), splitMeshRegions -cellZonesOnly (0 orphan faces), no prism layers, 500 outer iterations, residual target 1e-3, coupled energy balance gate Warn (10%), and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.5f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["Application"] = "chtMultiRegionSimpleFoam",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 10.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 1,
                        // Multi-region baffle layers are fragile in OpenFOAM v2506; wall resolution comes from RefinementLevelMax.
                        ["AddLayers"] = false,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["ResidualTarget"] = 1e-3f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["TotalHeatTransfer"] = "Cht_TotalFluidQ_W",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Cht"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["MeshingMode"] = "SnappyHexMesh",
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxInterfaceOrphanFaces"] = 0,
                            ["MaxCoupledEnergyBalanceErrorPercent"] = 10.0f,
                            ["CoupledEnergyBalanceGate"] = "Warn",
                            ["OuterIterations"] = 500,
                            ["WriteInterval"] = 100,
                            ["ResidualTarget"] = 1e-3f
                        }
                    }
                }),

            new(
                name: "Thermal:CHT:Medium",
                domain: "Thermal",
                flowRegime: "CHT",
                accuracy: "Medium",
                description: ExplorationNote + "Balanced multi-region conjugate heat transfer (chtMultiRegionSimpleFoam) with conformal splitMeshRegions interfaces (0 orphan faces), PCG/DIC + PBiCGStab/DILU, coupled solid-fluid energy balance gate (<= 2%), auto mesh calibration (5%), and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Auto",
                        ["Tolerance"] = 0.05f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "FinalTopN",
                        ["TopN"] = 3,
                        ["RefinementSteps"] = 1
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["Application"] = "chtMultiRegionSimpleFoam",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 20.0f,
                        ["SurfaceRefinementLevelMin"] = 1,
                        ["SurfaceRefinementLevelMax"] = 2,
                        // Multi-region baffle layers are fragile in OpenFOAM v2506; wall resolution comes from RefinementLevelMax.
                        ["AddLayers"] = false,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 50.0f,
                        ["ResidualTarget"] = 1e-4f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["TotalHeatTransfer"] = "Cht_TotalFluidQ_W",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Cht"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["MeshingMode"] = "SnappyHexMesh",
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxInterfaceOrphanFaces"] = 0,
                            ["MaxCoupledEnergyBalanceErrorPercent"] = 2.0f,
                            ["CoupledEnergyBalanceGate"] = "Fail",
                            ["OuterIterations"] = 2000,
                            ["WriteInterval"] = 100,
                            ["ResidualTarget"] = 1e-4f
                        }
                    }
                }),

            new(
                name: "Thermal:CHT:StandardFine",
                domain: "Thermal",
                flowRegime: "CHT",
                accuracy: "StandardFine",
                description: ProductionNote + "High-accuracy multi-region conjugate heat transfer (chtMultiRegionSimpleFoam) with manual fine 1.0x conformal mesh, splitMeshRegions (0 orphan faces), PCG/DIC + PBiCGStab/DILU, coupled solid-fluid energy balance gate (<= 2%), up to 4000 outer iterations, calibration & verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = 1.0f,
                    ["MeshCalibration"] = new JsonObject
                    {
                        ["Mode"] = "Manual",
                        ["Tolerance"] = 0.02f
                    },
                    ["ChampionVerification"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    }
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["Application"] = "chtMultiRegionSimpleFoam",
                        ["TurbulenceModel"] = "kOmegaSST",
                        ["BaseCellSizeMm"] = 0.0f,
                        ["CellsPerCharacteristicLength"] = 32.0f,
                        ["CellsPerSmallestPort"] = 12.0f,
                        ["SurfaceRefinementLevelMin"] = 2,
                        ["SurfaceRefinementLevelMax"] = 2,
                        // Multi-region baffle layers are fragile in OpenFOAM v2506; wall resolution comes from RefinementLevelMax.
                        ["AddLayers"] = false,
                        ["BoundaryLayerLayers"] = 0,
                        ["TargetYPlus"] = 30.0f,
                        ["ResidualTarget"] = 5e-5f,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["TotalHeatTransfer"] = "Cht_TotalFluidQ_W",
                            ["PressureDrop"] = "PressureDrop"
                        },
                        ["Cht"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["MeshingMode"] = "SnappyHexMesh",
                            ["TurbulentPrandtl"] = 0.85f,
                            ["MaxInterfaceOrphanFaces"] = 0,
                            ["MaxCoupledEnergyBalanceErrorPercent"] = 2.0f,
                            ["CoupledEnergyBalanceGate"] = "Fail",
                            ["OuterIterations"] = 4000,
                            ["WriteInterval"] = 200,
                            ["ResidualTarget"] = 5e-5f
                        }
                    }
                }),

            // O7: laminar CHT (Re < 2000, e.g. low-velocity air/water heat exchangers). A result with an estimated
            // Re > 2000 (Cht_MaxRe_Est) is kept but graded Exploration (Cht_LaminarRegimeExceeded).
            ChtLaminarPreset("FastAndDirty", ExplorationNote + "Laminar multi-region CHT (chtMultiRegionSimpleFoam, Re < 2000) for quick screening: coarse 1.5x mesh, surface level 1/1, 1200 outer iterations, coupled energy balance gate (<= 2%).",
                meshRefinementFactor: 1.5f, surfMin: 1, surfMax: 1, outerIterations: 1200, residualTarget: 2e-4f),
            ChtLaminarPreset("Medium", ExplorationNote + "Laminar multi-region CHT (chtMultiRegionSimpleFoam, Re < 2000), balanced: 1.25x mesh, surface level 1/2, 2500 outer iterations, coupled energy balance gate (<= 2%).",
                meshRefinementFactor: 1.25f, surfMin: 1, surfMax: 2, outerIterations: 2500, residualTarget: 1e-4f),
            ChtLaminarPreset("StandardFine", ProductionNote + "High-accuracy laminar multi-region CHT (chtMultiRegionSimpleFoam, Re < 2000): fine 1.0x conformal mesh, surface level 2/2, up to 4000 outer iterations, coupled energy balance gate (<= 2%); Re > 2000 downgrades to Exploration.",
                meshRefinementFactor: 1.0f, surfMin: 2, surfMax: 2, outerIterations: 4000, residualTarget: 5e-5f)
        };

        /// <summary>Domain of the native grower step presets (<c>TopoOpt:Native:*</c>).</summary>
        public const string TopoOptDomain = "TopoOpt";

        private static PresetDefinition TopoOptPreset(
            string accuracy, string description, double voxelsPerMinMember, double solverTolerance, double finalSolverTolerance, int maxIterations)
            => new(
                name: $"{TopoOptDomain}:Native:{accuracy}",
                domain: TopoOptDomain,
                flowRegime: "Native",
                accuracy: accuracy,
                description: description,
                isPlaceholder: false,
                simulationOverrides: new JsonObject(),
                stepOptions: new JsonObject
                {
                    ["VoxelsPerMinMember"] = voxelsPerMinMember,
                    ["SolverTolerance"] = solverTolerance,
                    ["FinalSolverTolerance"] = finalSolverTolerance,
                    ["MaxIterations"] = maxIterations
                });

        private static PresetDefinition ChtLaminarPreset(
            string accuracy, string description, float meshRefinementFactor, int surfMin, int surfMax, int outerIterations, float residualTarget)
            => new(
                name: "Thermal:CHTLaminar:" + accuracy,
                domain: "Thermal",
                flowRegime: "CHTLaminar",
                accuracy: accuracy,
                description: description,
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MeshRefinementFactor"] = meshRefinementFactor
                },
                solverOverrides: new Dictionary<string, JsonObject>
                {
                    ["solvers/openfoam.json"] = new JsonObject
                    {
                        ["DomainMode"] = "Internal3D",
                        ["MesherBackend"] = "SnappyHexMesh",
                        ["Application"] = "chtMultiRegionSimpleFoam",
                        ["TurbulenceModel"] = "laminar",
                        ["SurfaceRefinementLevelMin"] = surfMin,
                        ["SurfaceRefinementLevelMax"] = surfMax,
                        // Multi-region baffle layers are fragile in OpenFOAM v2506; wall resolution comes from RefinementLevelMax.
                        ["AddLayers"] = false,
                        ["BoundaryLayerLayers"] = 0,
                        ["ResidualTarget"] = residualTarget,
                        ["ResultMetrics"] = new JsonObject
                        {
                            ["TotalHeatTransfer"] = "Cht_TotalFluidQ_W",
                            ["PressureDrop"] = "PressureDrop",
                            ["HeatRecovery"] = "Cht_HeatRecovery"
                        },
                        ["Cht"] = new JsonObject
                        {
                            ["Enabled"] = true,
                            ["MeshingMode"] = "SnappyHexMesh",
                            ["MaxInterfaceOrphanFaces"] = 0,
                            ["MaxCoupledEnergyBalanceErrorPercent"] = 2.0f,
                            ["CoupledEnergyBalanceGate"] = "Fail",
                            ["OuterIterations"] = outerIterations,
                            ["WriteInterval"] = 200,
                            ["ResidualTarget"] = residualTarget
                        }
                    }
                });
    }
}
