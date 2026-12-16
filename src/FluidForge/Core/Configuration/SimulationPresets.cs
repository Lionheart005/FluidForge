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

        public PresetDefinition(
            string name,
            string domain,
            string flowRegime,
            string accuracy,
            string description,
            bool isPlaceholder,
            JsonObject simulationOverrides,
            IReadOnlyDictionary<string, JsonObject>? solverOverrides = null)
        {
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

        /// <summary>Canonical preset name, e.g. <c>"External3D:Turbulent:StandardRans"</c>.</summary>
        public string Name { get; }

        /// <summary>Physical domain: <c>"External2D"</c>, <c>"External3D"</c>, or <c>"Internal3D"</c>.</summary>
        public string Domain { get; }

        /// <summary>Flow regime the preset is made for; currently always <c>"Turbulent"</c>.</summary>
        public string FlowRegime { get; }

        /// <summary>Name used before the flow regime became part of it, e.g. <c>"External3D:StandardRans"</c>; still accepted as an alias.</summary>
        public string LegacyName => $"{Domain}:{Accuracy}";

        /// <summary>Accuracy/budget tier: <c>"FastConcept"</c>, <c>"StandardRans"</c>, or <c>"VerificationFine"</c>.</summary>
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
        private static readonly Dictionary<string, PresetDefinition> ByLegacyName =
            Catalog.ToDictionary(p => p.LegacyName, StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, bool> ReportedLegacyNames = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> Shorthands = new(StringComparer.OrdinalIgnoreCase)
        {
            ["External2D"] = "External2D:Turbulent:StandardRans",
            ["External3D"] = "External3D:Turbulent:StandardRans",
            ["Internal3D"] = "Internal3D:Turbulent:StandardRans",
            ["Fem"] = "Fem:StaticLinear:Standard"
        };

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
                if (trimmed.Equals(preset!.LegacyName, StringComparison.OrdinalIgnoreCase)
                    && ReportedLegacyNames.TryAdd(preset.LegacyName, true))
                    Console.WriteLine($"{OutputConventions.ConfigTag} Notice: Preset '{trimmed}' is now called '{preset.Name}'; the old name still works.");
                return preset;
            }

            string validList = string.Join(", ", Catalog.Select(p => p.Name));
            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} Unknown Preset '{name}'. "
                + $"Valid presets are: {validList} "
                + "(or 'Custom' / empty for none; shorthands 'External2D', 'External3D', 'Internal3D' map to ':Turbulent:StandardRans' and 'Fem' maps to 'Fem:StaticLinear:Standard').");
        }

        private static Dictionary<string, PresetDefinition> BuildLookup(IReadOnlyList<PresetDefinition> items)
        {
            var dict = new Dictionary<string, PresetDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (PresetDefinition item in items)
                dict[item.Name] = item;
            return dict;
        }

        private static IReadOnlyList<PresetDefinition> BuildCatalog() => new PresetDefinition[]
        {
            // --- External2D ---
            new(
                name: "External2D:Turbulent:FastConcept",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "FastConcept",
                description: "Fast 2D aerodynamic screening with coarse manual mesh (1.5x), relaxed SU2 budget, and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 5,
                    ["VariantsPerIteration"] = 6,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 12
                    },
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
                name: "External2D:Turbulent:StandardRans",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "StandardRans",
                description: "Balanced 2D RANS optimization with auto mesh calibration (5%), y+ ~ 1.0, 500c farfield, and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 10,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 20
                    },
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
                name: "External2D:Turbulent:VerificationFine",
                domain: "External2D",
                flowRegime: "Turbulent",
                accuracy: "VerificationFine",
                description: "High-accuracy 2D RANS (NASA-TMR aligned) with manual fine 0.5x mesh (surface cells 0.0015 chord), calibration & verification off, y+ ~ 0.8, BL growth 1.15, SlopeLimiterFlow VAN_ALBADA_EDGE (parameter-free; VenkatLimiterCoeff 0.5), SA nu_tilde/nu=3, 10k iters (Cauchy 5e-6 / floor 2e-6), AutoStop off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 10,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    },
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
                name: "External3D:Turbulent:FastConcept",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "FastConcept",
                description: "Fast 3D external CFD smoke-test/concept run with manual 1.5x mesh, prism y+ ~ 2.0 (SU2) / wall functions y+ ~ 50 (OpenFOAM, up to 2k iters in 500-iter blocks, 30% trailing window), DetailBox off, and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 5,
                    ["VariantsPerIteration"] = 6,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 12
                    },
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
                name: "External3D:Turbulent:StandardRans",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "StandardRans",
                description: "Production 3D external RANS optimization with auto mesh calibration (5%), prism y+ ~ 1.5 (SU2) / wall functions y+ ~ 50 (OpenFOAM, up to 4k iters in 1k blocks, 30% trailing window), and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 8,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 20
                    },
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
                name: "External3D:Turbulent:VerificationFine",
                domain: "External3D",
                flowRegime: "Turbulent",
                accuracy: "VerificationFine",
                description: "High-accuracy 3D external RANS with manual fine 0.8x mesh, calibration & verification off, prism y+ ~ 1.0, smooth off-body growth (0.15), VAN_ALBADA_EDGE limiter, DetailBox on, 8k SU2 iterations (Cauchy 1e-5 / floor 1e-6), and up to 10k OpenFOAM iterations in 1k blocks with 30% trailing window.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 10,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    },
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
                name: "Internal3D:Turbulent:FastConcept",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "FastConcept",
                description: "Fast 3D internal OpenFOAM screening with manual 1.5x mesh, automatic wall layers, wall functions at y+ ~ 50, up to 2k simpleFoam iterations in 500-iter convergence blocks, 30% trailing window, and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 5,
                    ["VariantsPerIteration"] = 6,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 12
                    },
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
                name: "Internal3D:Turbulent:StandardRans",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "StandardRans",
                description: "Production 3D internal OpenFOAM RANS optimization with auto mesh calibration (5%), automatic wall layers, wall functions at y+ ~ 50, up to 4k simpleFoam iterations in 1k convergence blocks, 30% trailing window, and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 8,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 20
                    },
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
                name: "Internal3D:Turbulent:VerificationFine",
                domain: "Internal3D",
                flowRegime: "Turbulent",
                accuracy: "VerificationFine",
                description: "High-accuracy 3D internal OpenFOAM RANS with manual fine 1.0x mesh (32 wall cells per inlet diameter, at least 12 across the smallest port, automatic wall layers, wall functions at y+ ~ 30, 2nd-order turbulence, up to 10k simpleFoam iterations in 1k convergence blocks, 30% trailing window), calibration & verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 10,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    },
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
                name: "Fem:StaticLinear:FastConcept",
                domain: "Fem",
                flowRegime: "StaticLinear",
                accuracy: "FastConcept",
                description: "Fast 3D linear static FEM screening with linear C3D4 tetrahedra (4.0 mm target), Netgen optimization off, manual 1.0x mesh, and verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 5,
                    ["VariantsPerIteration"] = 6,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 12
                    },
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
                        ["ElementOrder"] = 1,
                        ["TargetElementSizeMm"] = 4.0,
                        ["MinElementSizeMm"] = 1.5,
                        ["MaxElementSizeMm"] = 12.0,
                        ["ClampExclusionMultiplier"] = 2.0,
                        ["OptimizeNetgen"] = false
                    }
                }),

            new(
                name: "Fem:StaticLinear:Standard",
                domain: "Fem",
                flowRegime: "StaticLinear",
                accuracy: "Standard",
                description: "Production 3D linear static FEM with quadratic C3D10 tetrahedra (2.5 mm target), Netgen optimization on, auto mesh calibration (5%), and Top-3 verification.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 8,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "On",
                        ["MinImprovement"] = 0.01f,
                        ["WindowVariants"] = 20
                    },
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
                    ["solvers/fem.json"] = new JsonObject
                    {
                        ["ElementOrder"] = 2,
                        ["TargetElementSizeMm"] = 2.5,
                        ["MinElementSizeMm"] = 0.8,
                        ["MaxElementSizeMm"] = 10.0,
                        ["ClampExclusionMultiplier"] = 2.0,
                        ["OptimizeNetgen"] = true
                    }
                }),

            new(
                name: "Fem:StaticLinear:VerificationFine",
                domain: "Fem",
                flowRegime: "StaticLinear",
                accuracy: "VerificationFine",
                description: "High-accuracy 3D linear static FEM with fine quadratic C3D10 tetrahedra (1.5 mm target, min 0.5 mm, max 6.0 mm), Netgen optimization on, manual 1.0x mesh, calibration & verification off.",
                isPlaceholder: false,
                simulationOverrides: new JsonObject
                {
                    ["UseRubberBandScaler"] = false,
                    ["UseStlSmoothing"] = false,
                    ["MaxIterations"] = 10,
                    ["VariantsPerIteration"] = 10,
                    ["AutoStop"] = new JsonObject
                    {
                        ["Mode"] = "Off"
                    },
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
                    ["solvers/fem.json"] = new JsonObject
                    {
                        ["ElementOrder"] = 2,
                        ["TargetElementSizeMm"] = 1.5,
                        ["MinElementSizeMm"] = 0.5,
                        ["MaxElementSizeMm"] = 6.0,
                        ["ClampExclusionMultiplier"] = 2.0,
                        ["OptimizeNetgen"] = true
                    }
                })
        };
    }
}
