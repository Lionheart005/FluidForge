using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Structural FEM solver executing CalculiX (<c>ccx</c>) on a Gmsh-generated <c>mesh.inp</c>,
    /// parsing results into <c>record.PassiveParameters</c> (<c>Fem_*</c>), exporting <c>.vtu</c>,
    /// and implementing <see cref="ISolverArtifactCompactor"/> to prune raw <c>.frd/.cvg/.sta/.12d</c> files.
    /// </summary>
    public sealed class CalculixSolver : ISimulationSolver, ISolverArtifactCompactor
    {
        public const string FemCaseArtifactKey = "case.fem";
        private static readonly string[] CompactableExtensions = { ".frd", ".cvg", ".sta", ".12d" };

        private readonly FemOptions _options;
        // Options of the current Solve call: _options with metric-driven loads resolved for this candidate.
        private FemOptions _run;
        private readonly IFemCommandRunner _runner;

        private readonly Func<string, FemEquationSolver, CalculixCapabilities> _capabilityResolver;

        /// <param name="capabilityResolver">Optional (configured ccx path, requested solver) -> capabilities; injectable for deterministic tests. Default probes the real binary.</param>
        public CalculixSolver(
            FemOptions options,
            IFemCommandRunner? runner = null,
            Func<string, FemEquationSolver, CalculixCapabilities>? capabilityResolver = null)
        {
            _capabilityResolver = capabilityResolver ?? ((path, requested) =>
                CalculixSolverCapabilities.ResolveExecutableAndCapabilities(
                    path, requested, requireArpack: RequiresArpack(_run!)));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _run = _options;
            _runner = runner ?? ProcessFemCommandRunner.Default;
        }

        public FemOptions Options => _options;

        /// <summary>True if the deck contains eigenvalue steps (*BUCKLE / *FREQUENCY) that need ARPACK.</summary>
        internal static bool RequiresArpack(FemOptions o)
            => o.AnalysisType is FemAnalysisType.Buckling or FemAnalysisType.Frequency
               || o.ComputeBucklingModes > 0 || o.ComputeModalModes > 0;

        public string Name => "CalculiX";

        public string ArtifactKey => FemCaseArtifactKey;

        /// <summary>Result of the last <see cref="Solve"/> (reported mesh), for verification tests and post-processing.</summary>
        public FemCaseResult? LastResult { get; private set; }

        /// <summary>WP 7.5-FEM.4: remesher of the adaptive passes (the stage's <see cref="GmshFemMesher"/>); required when Adaptation is enabled.</summary>
        public IFemAdaptiveRemesher? AdaptiveRemesher { get; set; }

        /// <summary>Result of the coarse (primary) mesh when the WP2.5 convergence check or FEM-AMR ran; otherwise null.</summary>
        public FemCaseResult? LastCoarseResult { get; private set; }

        public void Solve(
            string meshPath,
            ModelRecord record,
            SimulationConfig config,
            string workingDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(meshPath);
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(config);

            _run = _options.ResolveMetricLoads(record.PassiveParameters, msg => Console.WriteLine(msg));
            var fieldCache = new Dictionary<string, SurfacePressureField>(StringComparer.OrdinalIgnoreCase);
            FemCaseResult primary = SolveCase(meshPath, record.Artifacts, workingDirectory, fieldCache);
            FemCaseResult reported = primary;
            FemConvergenceReport? convergence = null;
            FemSingularityReport? singularity = null;
            AmrOutcome? amr = null;
            FemCaseResult? comparisonFine = null;

            if (primary.Meta.AdaptationEnabled)
            {
                // WP 7.5-FEM.4: coarse Pass 1 -> ZZ estimate -> adapted remesh/solve. With the mesh-convergence check,
                // Pass 1 vs. the final adapted pass replaces the uniform h / h/1.5 pair.
                amr = RunAdaptation(primary, record, workingDirectory, fieldCache);
                reported = amr.Final;
                if (_options.MeshConvergenceCheck && amr.Passes > 0) comparisonFine = amr.Final;
            }
            else if (!string.IsNullOrWhiteSpace(primary.Meta.ConvergenceMeshInp))
            {
                string fineMesh = Path.Combine(primary.CaseDirectory, primary.Meta.ConvergenceMeshInp);
                comparisonFine = SolveCase(fineMesh, record.Artifacts, workingDirectory, fieldCache);
            }

            // WP2.5: mesh-convergence check (h vs. h / 1.5). The finer mesh is reported; the change is the evidence.
            if (comparisonFine != null)
            {
                FemCaseResult fine = comparisonFine;
                LastCoarseResult = primary;
                // Several load cases: the envelope metrics of both meshes are compared
                convergence = FemConvergenceReport.Compare(primary, fine, _options.MeshConvergenceTolerance);
                if (_run.AnalysisType != FemAnalysisType.Frequency)
                {
                    (reported, singularity) = ExcludeSingularities(primary, fine);
                    if (singularity.Detected && !string.IsNullOrWhiteSpace(reported.VtuPath))
                        CalculixVtuWriter.Write(reported.VtuPath!, reported.Nodes, reported.Elements, reported.Parsed);
                }
                else
                {
                    reported = fine;
                }
            }
            else
            {
                LastCoarseResult = amr != null ? primary : null;
            }

            LastResult = reported;
            FemParseResult parsed = reported.Parsed;
            FemMeshMeta meta = reported.Meta;
            string caseDir = primary.CaseDirectory;

            // Write summary JSON
            var summary = new Dictionary<string, object?>
            {
                ["Fem_MaxVonMisesMPa"] = parsed.MaxVonMisesMPa,
                ["Fem_MaxVonMisesRawMPa"] = parsed.MaxVonMisesRawMPa,
                ["Fem_MaxVonMisesEvalMPa"] = parsed.MaxVonMisesEvalMPa,
                ["Fem_MaxPrincipalStressMPa"] = parsed.MaxPrincipalStressMPa,
                ["Fem_MinPrincipalStressMPa"] = parsed.MinPrincipalStressMPa,
                ["Fem_MaxBuildDirStressMPa"] = parsed.MaxBuildDirStressMPa,
                ["Fem_VonMisesP99MPa"] = parsed.VonMisesP99MPa,
                ["Fem_VonMisesPNormMPa"] = parsed.VonMisesPNormMPa,
                ["Fem_ComplianceNmm"] = parsed.ComplianceNmm,
                ["Fem_StrainEnergyJ"] = parsed.StrainEnergyJ,
                ["Fem_ExcludedStressVolumeFraction"] = parsed.ExcludedStressVolumeFraction,
                ["Fem_EquilibriumError"] = reported.Gates?.EquilibriumError,
                ["Fem_EnergyError"] = reported.Gates?.EnergyError,
                ["Fem_SolverWarnings"] = reported.Gates?.SolverWarnings,
                ["Fem_EquationSolver"] = reported.EquationSolver.ToString(),
                ["EquationSolverUsed"] = reported.EquationSolver.ToString(),
                ["Fem_MaxDisplacementMm"] = parsed.MaxDisplacementMm,
                ["Fem_ComplianceJ"] = parsed.ComplianceJ,
                ["Fem_MassKg"] = parsed.MassKg,
                ["Fem_MinSafetyFactor"] = parsed.MinSafetyFactor,
                ["Fem_Nodes"] = meta.NodeCount,
                ["Fem_Elements"] = meta.ElementCount,
                ["Fem_MinJacobian"] = meta.MinJacobian,
                ["Fem_JacobianP01"] = meta.JacobianP01,
                ["Fem_SliverFraction"] = meta.SliverFraction,
                ["Fem_TargetElementSizeMm"] = meta.EffectiveTargetElementSizeMm,
                ["Fem_MinWallThicknessMm"] = meta.MinWallThicknessMm,
                ["Fem_CharacteristicLengthMm"] = meta.CharacteristicLengthMm,
                ["Fem_SizingMode"] = meta.SizingMode,
                ["Fem_BudgetCapped"] = primary.Meta.BudgetCapped ? 1 : 0,
                ["Fem_BudgetScaleFactor"] = primary.Meta.BudgetScaleFactor,
                ["Fem_UsedSurfaceRemesh"] = (meta.UsedSurfaceRemesh || primary.Meta.UsedSurfaceRemesh) ? 1 : 0,
                ["Fem_SurfaceRemeshMaxDevMm"] = Math.Max(primary.Meta.SurfaceRemeshMaxDevMm, meta.SurfaceRemeshMaxDevMm),
                ["ExcludedStressNodeCount"] = parsed.ExcludedStressNodeCount,
                ["Material"] = reported.Material.Name,
                ["MaterialModel"] = reported.Material.Model.ToString(),
                ["Fem_LayerModelActive"] = reported.Material.Model == FemMaterialModel.OrthotropicFdm ? 1 : 0,
                ["MaterialCondition"] = reported.Material.Condition,
                ["MaterialSource"] = reported.Material.Source
            };
            if (parsed.MaxVonMisesIpMPa.HasValue)
                summary["Fem_MaxVonMisesIpMPa"] = parsed.MaxVonMisesIpMPa.Value;
            // WP 7.5-FEM.2B: world position of the governing peak (singular nodes excluded) for the topology feedback loop
            (double X, double Y, double Z)? peak = CalculixResultParser.FindPeakStressLocation(parsed, reported.Nodes);
            if (peak is { } pk)
            {
                summary["Fem_PeakStressX"] = pk.X;
                summary["Fem_PeakStressY"] = pk.Y;
                summary["Fem_PeakStressZ"] = pk.Z;
            }
            if (reported.PressureMapForceError.HasValue)
                summary["Fem_PressureMapForceErr"] = reported.PressureMapForceError.Value;
            if (reported.PressureMapMomentError.HasValue)
                summary["Fem_PressureMapMomentErr"] = reported.PressureMapMomentError.Value;
            if (parsed.MinInterlayerSafetyFactor.HasValue)
                summary["Fem_MinInterlayerSafetyFactor"] = parsed.MinInterlayerSafetyFactor.Value;
            if (parsed.BucklingLoadFactor.HasValue)
                summary["Fem_BucklingLoadFactor"] = parsed.BucklingLoadFactor.Value;
            if (parsed.BucklingMinAbsLoadFactor.HasValue)
                summary["Fem_BucklingMinAbsLoadFactor"] = parsed.BucklingMinAbsLoadFactor.Value;
            if (parsed.BucklingFactors.Count > 0)
                summary["BucklingFactors"] = parsed.BucklingFactors;
            if (parsed.FirstNaturalFreqHz.HasValue)
                summary["Fem_FirstNaturalFreqHz"] = parsed.FirstNaturalFreqHz.Value;
            if (parsed.ModalFrequenciesHz.Count > 0)
            {
                summary["ModalFrequenciesHz"] = parsed.ModalFrequenciesHz;
                int modeLimit = Math.Min(parsed.ModalFrequenciesHz.Count, 6);
                for (int m = 0; m < modeLimit; m++)
                    summary[$"Fem_ModeFreqHz_{m + 1}"] = parsed.ModalFrequenciesHz[m];
            }
            if (primary.Meta.MaxElements > 0)
            {
                summary["Fem_MaxElements"] = primary.Meta.MaxElements;
                summary["Fem_MaxElementsSource"] = primary.Meta.MaxElementsSource;
            }
            if (primary.Meta.ConvergenceDeferred)
                summary["Fem_MeshConvergenceDeferred"] = 1;
            if (convergence != null)
            {
                summary["Fem_MeshConverged"] = convergence.Converged ? 1 : 0;
                summary["Fem_MeshDeltaCompliance"] = convergence.DeltaCompliance;
                summary["Fem_MeshDeltaDisplacement"] = convergence.DeltaDisplacement;
                summary["Fem_MeshDeltaPeakStress"] = convergence.DeltaPeakStress;
                summary["Fem_CoarseElements"] = primary.Meta.ElementCount;
                summary["Fem_StressSingularityDetected"] = singularity?.Detected == true ? 1 : 0;
                if (singularity?.Detected == true)
                {
                    summary["Fem_StressSingularityLocationMm"] = new[] { singularity.X, singularity.Y, singularity.Z };
                    summary["Fem_SingularNodeCount"] = singularity.SingularNodeCount;
                    summary["Fem_StressSingularityGrowth"] = singularity.MaxGrowth;
                }
            }
            if (amr != null)
            {
                summary["Fem_AmrPasses"] = amr.Passes;
                summary["Fem_AmrEstimatedError"] = amr.EstimatedError;
                summary["Fem_AmrElementReductionRatio"] = amr.ElementReductionRatio;
                summary["Fem_AmrSingularityCappedElements"] = amr.SingularityCappedElements;
                if (amr.TargetNotReached) summary[ResultGrading.AmrTargetNotReachedMetric] = 1;
                summary["Fem_AmrPass1Elements"] = primary.Meta.ElementCount;
                summary["Fem_AmrPass1EstimatedError"] = amr.Pass1EstimatedError;
            }
            if (reported.LoadCases.Count > 1)
            {
                summary["Fem_LoadCaseCount"] = reported.LoadCases.Count;
                summary["GoverningLoadCase"] = reported.GoverningLoadCase;
                summary["LoadCases"] = reported.LoadCases.Select((_, k) => SummarizeLoadCase(reported, convergence != null ? primary : null, k)).ToList();
            }
            else if (parsed.ReferenceMotions.Count > 0)
            {
                summary["ReferenceMotions"] = SummarizeReferenceMotions(parsed);
            }
            File.WriteAllText(
                Path.Combine(caseDir, "fem_summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

            // Populate ModelRecord metrics & artifacts
            record.PassiveParameters["Fem_MaxVonMisesMPa"] = (float)parsed.MaxVonMisesMPa;
            record.PassiveParameters["Fem_MaxVonMisesRawMPa"] = (float)parsed.MaxVonMisesRawMPa;
            record.PassiveParameters["Fem_MaxVonMisesEvalMPa"] = (float)parsed.MaxVonMisesEvalMPa;
            if (parsed.MaxVonMisesIpMPa.HasValue)
                record.PassiveParameters["Fem_MaxVonMisesIpMPa"] = (float)parsed.MaxVonMisesIpMPa.Value;
            record.PassiveParameters["Fem_MaxPrincipalStressMPa"] = (float)parsed.MaxPrincipalStressMPa;
            record.PassiveParameters["Fem_MinPrincipalStressMPa"] = (float)parsed.MinPrincipalStressMPa;
            record.PassiveParameters["Fem_MaxBuildDirStressMPa"] = (float)parsed.MaxBuildDirStressMPa;
            if (parsed.MinInterlayerSafetyFactor.HasValue)
                record.PassiveParameters["Fem_MinInterlayerSafetyFactor"] = (float)parsed.MinInterlayerSafetyFactor.Value;
            if (parsed.BucklingLoadFactor.HasValue)
                record.PassiveParameters["Fem_BucklingLoadFactor"] = (float)parsed.BucklingLoadFactor.Value;
            if (parsed.BucklingMinAbsLoadFactor.HasValue)
                record.PassiveParameters["Fem_BucklingMinAbsLoadFactor"] = (float)parsed.BucklingMinAbsLoadFactor.Value;
            if (parsed.BucklingHasNoPositiveFactor)
            {
                SimulationLog.Warning(
                    $"{OutputConventions.SolverTag} FEM buckling analysis produced {parsed.BucklingFactors.Count} mode(s), "
                    + $"none with a positive buckling factor λ > 0 (min |λ| = {parsed.BucklingMinAbsLoadFactor:G4}; negative factors indicate buckling only under reversed load). "
                    + "Fem_BucklingLoadFactor is omitted (never masked with a negative value).");
            }
            if (parsed.FirstNaturalFreqHz.HasValue)
                record.PassiveParameters["Fem_FirstNaturalFreqHz"] = (float)parsed.FirstNaturalFreqHz.Value;
            if (parsed.ModalFrequenciesHz.Count > 0)
            {
                int modeLimit = Math.Min(parsed.ModalFrequenciesHz.Count, 6);
                for (int m = 0; m < modeLimit; m++)
                    record.PassiveParameters[$"Fem_ModeFreqHz_{m + 1}"] = (float)parsed.ModalFrequenciesHz[m];
            }
            record.PassiveParameters["Fem_VonMisesP99MPa"] = (float)parsed.VonMisesP99MPa;
            if (peak is { } peakMm)
            {
                record.PassiveParameters["Fem_PeakStressX"] = (float)peakMm.X;
                record.PassiveParameters["Fem_PeakStressY"] = (float)peakMm.Y;
                record.PassiveParameters["Fem_PeakStressZ"] = (float)peakMm.Z;
            }
            else
            {
                record.PassiveParameters.Remove("Fem_PeakStressX");
                record.PassiveParameters.Remove("Fem_PeakStressY");
                record.PassiveParameters.Remove("Fem_PeakStressZ");
            }
            record.PassiveParameters["Fem_VonMisesPNormMPa"] = (float)parsed.VonMisesPNormMPa;
            record.PassiveParameters["Fem_ComplianceNmm"] = (float)parsed.ComplianceNmm;
            record.PassiveParameters["Fem_StrainEnergyJ"] = (float)parsed.StrainEnergyJ;
            record.PassiveParameters["Fem_ExcludedStressVolumeFraction"] = (float)parsed.ExcludedStressVolumeFraction;
            if (reported.Gates != null)
            {
                record.PassiveParameters["Fem_EquilibriumError"] = (float)reported.Gates.EquilibriumError;
                record.PassiveParameters["Fem_EnergyError"] = (float)reported.Gates.EnergyError;
                record.PassiveParameters["Fem_SolverWarnings"] = reported.Gates.SolverWarnings;
                record.PassiveParameters["Fem_IterativeSolver"] = reported.EquationSolver == FemEquationSolver.IterativeCholesky ? 1f : 0f;
            }
            if (reported.PressureMapForceError.HasValue)
                record.PassiveParameters["Fem_PressureMapForceErr"] = (float)reported.PressureMapForceError.Value;
            if (reported.PressureMapMomentError.HasValue)
                record.PassiveParameters["Fem_PressureMapMomentErr"] = (float)reported.PressureMapMomentError.Value;
            record.PassiveParameters["Fem_MaxDisplacementMm"] = (float)parsed.MaxDisplacementMm;
            record.PassiveParameters["Fem_ComplianceJ"] = (float)parsed.ComplianceJ;
            record.PassiveParameters["Fem_MassKg"] = (float)parsed.MassKg;
            record.PassiveParameters["Fem_MinSafetyFactor"] = (float)parsed.MinSafetyFactor;
            record.PassiveParameters["Fem_Elements"] = meta.ElementCount;
            record.PassiveParameters["Fem_TargetElementSizeMm"] = (float)meta.EffectiveTargetElementSizeMm;
            record.PassiveParameters["Fem_MinWallThicknessMm"] = (float)meta.MinWallThicknessMm;
            record.PassiveParameters["Fem_MinJacobian"] = (float)meta.MinJacobian;
            record.PassiveParameters["Fem_JacobianP01"] = (float)meta.JacobianP01;
            record.PassiveParameters["Fem_SliverFraction"] = (float)meta.SliverFraction;
            record.PassiveParameters["Fem_AbsoluteSizingOverride"] = meta.SizingMode == "Absolute" ? 1f : 0f;
            record.PassiveParameters["Fem_BudgetCapped"] = primary.Meta.BudgetCapped ? 1f : 0f;
            record.PassiveParameters["Fem_BudgetScaleFactor"] = (float)primary.Meta.BudgetScaleFactor;
            record.PassiveParameters["Fem_UsedSurfaceRemesh"] = (meta.UsedSurfaceRemesh || primary.Meta.UsedSurfaceRemesh) ? 1f : 0f;
            record.PassiveParameters["Fem_SurfaceRemeshMaxDevMm"] = (float)Math.Max(primary.Meta.SurfaceRemeshMaxDevMm, meta.SurfaceRemeshMaxDevMm);
            if (amr != null)
            {
                record.PassiveParameters["Fem_AmrPasses"] = amr.Passes;
                record.PassiveParameters["Fem_AmrEstimatedError"] = (float)amr.EstimatedError;
                record.PassiveParameters["Fem_AmrElementReductionRatio"] = (float)amr.ElementReductionRatio;
                record.PassiveParameters["Fem_AmrSingularityCappedElements"] = amr.SingularityCappedElements;
                if (amr.TargetNotReached)
                    record.PassiveParameters[ResultGrading.AmrTargetNotReachedMetric] = 1f;
                else
                    record.PassiveParameters.Remove(ResultGrading.AmrTargetNotReachedMetric);
            }
            else
            {
                record.PassiveParameters.Remove("Fem_AmrPasses");
                record.PassiveParameters.Remove("Fem_AmrEstimatedError");
                record.PassiveParameters.Remove("Fem_AmrElementReductionRatio");
                record.PassiveParameters.Remove("Fem_AmrSingularityCappedElements");
                record.PassiveParameters.Remove(ResultGrading.AmrTargetNotReachedMetric);
            }
            // WP 7.5-FEM.3A: loop candidate on the single production mesh -> no Fem_MeshConverged before ChampionVerification
            if (primary.Meta.ConvergenceDeferred && convergence == null)
                record.PassiveParameters["Fem_MeshConvergenceDeferred"] = 1f;
            else
                record.PassiveParameters.Remove("Fem_MeshConvergenceDeferred");
            if (convergence != null)
            {
                record.PassiveParameters["Fem_MeshConverged"] = convergence.Converged ? 1f : 0f;
                record.PassiveParameters["Fem_MeshDeltaCompliance"] = (float)convergence.DeltaCompliance;
                record.PassiveParameters["Fem_MeshDeltaDisplacement"] = (float)convergence.DeltaDisplacement;
                record.PassiveParameters["Fem_MeshDeltaPeakStress"] = (float)convergence.DeltaPeakStress;
                record.PassiveParameters["Fem_StressSingularityDetected"] = singularity?.Detected == true ? 1f : 0f;
                if (singularity?.Detected == true)
                {
                    record.PassiveParameters["Fem_StressSingularityX"] = (float)singularity.X;
                    record.PassiveParameters["Fem_StressSingularityY"] = (float)singularity.Y;
                    record.PassiveParameters["Fem_StressSingularityZ"] = (float)singularity.Z;
                    record.PassiveParameters["Fem_SingularNodeCount"] = singularity.SingularNodeCount;
                    SimulationLog.Warning(
                        $"{OutputConventions.SolverTag} FEM stress singularity detected at ({singularity.X:G4}, {singularity.Y:G4}, {singularity.Z:G4}) mm: "
                        + $"peak grows by {singularity.MaxGrowth * 100.0:F1}% between h and h/1.5 while compliance is converged. "
                        + $"{singularity.SingularNodeCount} node(s) + one element layer excluded from Fem_MaxVonMisesMPa "
                        + $"(raw peak {parsed.MaxVonMisesRawMPa:G4} MPa kept as Fem_MaxVonMisesRawMPa). Fillet the corner or refine the BC to obtain a meaningful peak.");
                }
                if (!convergence.Converged)
                {
                    SimulationLog.Warning(
                        $"{OutputConventions.SolverTag} FEM mesh not converged: compliance changed by {convergence.DeltaCompliance * 100.0:F2}%, "
                        + $"max displacement by {convergence.DeltaDisplacement * 100.0:F2}% between h and h/1.5 (tolerance {_options.MeshConvergenceTolerance * 100.0:F1}%).");
                }
            }

            // Unprefixed short aliases so multi-stage prefixing yields e.g. FemStatic_MaxVonMisesMPa,
            // FemStatic_MassKg, and StageGate constraints can reference "MaxVonMisesMPa" directly.
            record.PassiveParameters["MaxVonMisesMPa"] = (float)parsed.MaxVonMisesMPa;
            record.PassiveParameters["MaxDisplacementMm"] = (float)parsed.MaxDisplacementMm;
            record.PassiveParameters["MassKg"] = (float)parsed.MassKg;
            record.PassiveParameters["ComplianceJ"] = (float)parsed.ComplianceJ;
            record.PassiveParameters["ComplianceNmm"] = (float)parsed.ComplianceNmm;
            record.PassiveParameters["StrainEnergyJ"] = (float)parsed.StrainEnergyJ;
            record.PassiveParameters["MaxVonMisesEvalMPa"] = (float)parsed.MaxVonMisesEvalMPa;
            if (parsed.MaxVonMisesIpMPa.HasValue)
                record.PassiveParameters["MaxVonMisesIpMPa"] = (float)parsed.MaxVonMisesIpMPa.Value;
            record.PassiveParameters["MaxPrincipalStressMPa"] = (float)parsed.MaxPrincipalStressMPa;
            record.PassiveParameters["MinPrincipalStressMPa"] = (float)parsed.MinPrincipalStressMPa;
            record.PassiveParameters["MaxBuildDirStressMPa"] = (float)parsed.MaxBuildDirStressMPa;
            record.PassiveParameters["MinSafetyFactor"] = (float)parsed.MinSafetyFactor;
            if (parsed.MinInterlayerSafetyFactor.HasValue)
                record.PassiveParameters["MinInterlayerSafetyFactor"] = (float)parsed.MinInterlayerSafetyFactor.Value;
            if (parsed.BucklingLoadFactor.HasValue)
                record.PassiveParameters["BucklingLoadFactor"] = (float)parsed.BucklingLoadFactor.Value;
            if (parsed.BucklingMinAbsLoadFactor.HasValue)
                record.PassiveParameters["BucklingMinAbsLoadFactor"] = (float)parsed.BucklingMinAbsLoadFactor.Value;
            if (parsed.FirstNaturalFreqHz.HasValue)
                record.PassiveParameters["FirstNaturalFreqHz"] = (float)parsed.FirstNaturalFreqHz.Value;

            if (reported.LoadCases.Count > 1)
            {
                // The metrics above are the worst case over all load cases; these are the individual ones.
                record.PassiveParameters["Fem_LoadCaseCount"] = reported.LoadCases.Count;
                foreach (FemLoadCaseResult loadCase in reported.LoadCases)
                {
                    string prefix = $"Fem_LC_{FemLoadCaseSpec.SafeName(loadCase.Name)}_";
                    record.PassiveParameters[prefix + "MaxVonMisesMPa"] = (float)loadCase.Parsed.MaxVonMisesMPa;
                    if (loadCase.Parsed.MaxVonMisesIpMPa.HasValue)
                        record.PassiveParameters[prefix + "MaxVonMisesIpMPa"] = (float)loadCase.Parsed.MaxVonMisesIpMPa.Value;
                    record.PassiveParameters[prefix + "MaxPrincipalStressMPa"] = (float)loadCase.Parsed.MaxPrincipalStressMPa;
                    record.PassiveParameters[prefix + "MinPrincipalStressMPa"] = (float)loadCase.Parsed.MinPrincipalStressMPa;
                    record.PassiveParameters[prefix + "MaxBuildDirStressMPa"] = (float)loadCase.Parsed.MaxBuildDirStressMPa;
                    record.PassiveParameters[prefix + "MaxDisplacementMm"] = (float)loadCase.Parsed.MaxDisplacementMm;
                    record.PassiveParameters[prefix + "ComplianceJ"] = (float)loadCase.Parsed.ComplianceJ;
                    record.PassiveParameters[prefix + "MinSafetyFactor"] = (float)loadCase.Parsed.MinSafetyFactor;
                    if (loadCase.Parsed.MinInterlayerSafetyFactor.HasValue)
                        record.PassiveParameters[prefix + "MinInterlayerSafetyFactor"] = (float)loadCase.Parsed.MinInterlayerSafetyFactor.Value;
                    if (loadCase.Parsed.BucklingLoadFactor.HasValue)
                        record.PassiveParameters[prefix + "BucklingLoadFactor"] = (float)loadCase.Parsed.BucklingLoadFactor.Value;
                    if (loadCase.Parsed.BucklingMinAbsLoadFactor.HasValue)
                        record.PassiveParameters[prefix + "BucklingMinAbsLoadFactor"] = (float)loadCase.Parsed.BucklingMinAbsLoadFactor.Value;
                }
                Console.WriteLine(FormattableString.Invariant(
                    $"[FEM] {reported.LoadCases.Count} load cases solved; governing: '{reported.GoverningLoadCase}' (max von Mises {parsed.MaxVonMisesMPa:G4} MPa, min safety factor {parsed.MinSafetyFactor:G4})."));
            }

            record.Artifacts[FemCaseArtifactKey] = caseDir;
            if (!string.IsNullOrWhiteSpace(reported.VtuPath))
                record.Artifacts["field.fem.vtu"] = reported.VtuPath!;

            // WP 7.5-FEM.2c (§D): write print_sheet.json alongside every structural FEM result.
            PrintSheet printSheet = BuildPrintSheet(reported, record);
            string printSheetPath = Path.Combine(caseDir, PrintSheet.FileName);
            printSheet.Write(printSheetPath);
            record.Artifacts[PrintSheet.ArtifactKey] = printSheetPath;

            // WP 7.5-FEM.1: post-solve cleanup. Only reached after a successful parse and fem_summary.json write;
            // every failure path above throws first, so a failed solve keeps .sta/.cvg/mesh.msh for debugging.
            CleanupAfterSuccessfulSolve(caseDir, _options);
        }

        /// <summary>
        /// Post-solve cleanup of a <b>successfully</b> solved case directory (and its <c>refined/</c> sub-folder). Does
        /// nothing unless <c>fem_summary.json</c> exists. With <see cref="FemOptions.KeepMeshIntermediates"/> = false, deletes
        /// <c>mesh.msh</c>, <c>size_field_*.pos</c>, <c>*.geo</c> and the raw <c>.cvg/.sta/.12d</c> files. <c>.frd</c> is deleted
        /// (in both modes) only when <see cref="FemOptions.KeepRawFrd"/> = false and <see cref="FemOptions.ExportVtu"/> = true.
        /// With <c>KeepMeshIntermediates</c> = true, everything else is kept.
        /// <c>fem_summary.json</c>, <c>mesh_meta.json</c>, <c>mesh.inp</c>, <c>job.inp</c>, STLs and <c>job.vtu</c> are never deleted.
        /// </summary>
        /// <returns>Number of deleted files.</returns>
        public static int CleanupAfterSuccessfulSolve(string caseDir, FemOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (string.IsNullOrWhiteSpace(caseDir) || !Directory.Exists(caseDir)
                || !File.Exists(Path.Combine(caseDir, "fem_summary.json")))
                return 0;

            var dirs = new List<string> { caseDir };
            string refined = Path.Combine(caseDir, "refined");
            if (Directory.Exists(refined)) dirs.Add(refined);
            // WP 7.5-FEM.4: adaptive passes amr1..amr3
            dirs.AddRange(Directory.EnumerateDirectories(caseDir, "amr*").OrderBy(d => d, StringComparer.Ordinal));

            int deleted = 0;
            foreach (string dir in dirs)
            {
                foreach (string file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.Ordinal).ToList())
                {
                    if (!IsPostSolveIntermediate(Path.GetFileName(file), options)) continue;
                    try { File.Delete(file); deleted++; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return deleted;
        }

        private static bool IsPostSolveIntermediate(string fileName, FemOptions options)
        {
            string ext = Path.GetExtension(fileName);
            bool isFrd = string.Equals(ext, ".frd", StringComparison.OrdinalIgnoreCase);
            bool isRawCcx = CompactableExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);

            // job.frd is the only copy of the fields unless job.vtu was exported.
            bool dropFrd = isFrd && !options.KeepRawFrd && options.ExportVtu;
            if (options.KeepMeshIntermediates)
                return dropFrd;

            if (isFrd) return dropFrd;
            if (isRawCcx) return true;
            if (string.Equals(fileName, "mesh.msh", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(ext, ".geo", StringComparison.OrdinalIgnoreCase)) return true;
            // WP 7.5-FEM.3B: size_grid_*.dat is the volumetric part of the same size field
            // WP 7.5-FEM.4: adapt_size_field*.pos / adapt_size_grid*.dat of the adaptive passes
            if (fileName.StartsWith("adapt_size_", StringComparison.OrdinalIgnoreCase)) fileName = fileName["adapt_".Length..];
            return (fileName.StartsWith("size_field", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ext, ".pos", StringComparison.OrdinalIgnoreCase))
                   || (fileName.StartsWith("size_grid", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ext, ".dat", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Detects stress singularities in every load case of the mesh pair and excludes them from its peak stress.
        /// Returns the fine result with the updated envelope and the report of the most highly stressed affected load case.
        /// </summary>
        /// <summary>WP 7.5-FEM.4: outcome of the adaptive passes (Final = reported mesh; Pass 1 itself when no remesh was needed).</summary>
        private sealed record AmrOutcome(FemCaseResult Final, int Passes, double EstimatedError, double Pass1EstimatedError,
            double ElementReductionRatio, int SingularityCappedElements, bool TargetNotReached);

        /// <summary>
        /// WP 7.5-FEM.4 Stage A: up to <see cref="FemAdaptationOptions.MaxPasses"/> cycles of ZZ estimate → adapted Gmsh
        /// remesh (<c>amr&lt;n&gt;/</c>) → CalculiX solve (all physics gates of <see cref="SolveCase"/>). Stops as soon as the
        /// estimated relative energy-norm error meets <see cref="FemAdaptationOptions.TargetRelativeError"/>.
        /// </summary>
        private AmrOutcome RunAdaptation(FemCaseResult primary, ModelRecord record, string workingDirectory, Dictionary<string, SurfacePressureField> fieldCache)
        {
            IFemAdaptiveRemesher remesher = AdaptiveRemesher
                ?? throw new FemSolveException(
                    "FEM Adaptation is enabled but the solver has no adaptive remesher (construct the stage with the GmshFemMesher as CalculixSolver.AdaptiveRemesher).",
                    "FemAdaptationNoRemesher");
            FemAdaptationOptions a = _options.Adaptation;
            string caseDir = primary.CaseDirectory;
            double hCoarse = primary.Meta.EffectiveTargetElementSizeMm;
            double hMin = a.MinElementSizeMm ?? Math.Min(remesher.ReferenceMinSizeMm(caseDir), hCoarse / 8.0);
            // Uniform far fields stay at h_coarse: upper bound max(h_preset, h_coarse).
            double hRef = primary.Meta.AmrReferenceTargetMm > 0 ? primary.Meta.AmrReferenceTargetMm : hCoarse;
            double coarseRatio = Math.Max(1.0, hCoarse / hRef);
            double hMax = remesher.ReferenceGlobalSizeMm(caseDir) * coarseRatio;
            // h_global raised to h_coarse only; curvature/thickness refinement stays unscaled at the preset
            Func<System.Numerics.Vector3, double> geometry = remesher.GeometrySizeAt(caseDir, coarseRatio);

            FemErrorEstimate EstimateOn(FemCaseResult result, IReadOnlySet<int>? singular) => FemErrorEstimator.Estimate(result, new FemErrorEstimatorOptions
            {
                TargetRelativeError = a.TargetRelativeError,
                MinSizeMm = hMin,
                MaxSizeMm = hMax,
                MaxRefinementRatioPerPass = a.MaxRefinementRatioPerPass,
                CoarseSizeMm = hCoarse,
                GeometrySizeAt = geometry,
                SingularNodes = singular
            });

            FemCaseResult current = primary;
            HashSet<int>? singularNodes = null;
            FemErrorEstimate estimate = EstimateOn(current, null);
            double pass1Eta = estimate.EstimatedRelativeError;
            int passes = 0, capped = 0;
            for (int pass = 1; pass <= a.MaxPasses; pass++)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"[FEM] AMR estimate on {(pass == 1 ? "Pass 1" : $"pass {pass - 1}")}: eta = {estimate.EstimatedRelativeError:P3} (target {a.TargetRelativeError:P2}), ")
                    + FormattableString.Invariant($"{estimate.SingularityCappedElements} singularity-capped element(s), h_adapt in [{estimate.MinTargetSizeMm:G4}, {estimate.MaxTargetSizeMm:G4}] mm."));
                bool needsPass = estimate.EstimatedRelativeError > a.TargetRelativeError
                                 || estimate.PeakRegionRelativeError > a.TargetRelativeError
                                 || (pass == 1 && _options.MeshConvergenceCheck && estimate.EstimatedRelativeError > 1e-6);
                if (!needsPass) break;
                capped = Math.Max(capped, estimate.SingularityCappedElements);
                var field = new AdaptedSizeField(estimate, hMin, hMax, geometry);
                string mesh = remesher.GenerateAdaptedMesh(caseDir, pass, field);
                FemCaseResult next = SolveCase(mesh, record.Artifacts, workingDirectory, fieldCache);
                passes = pass;
                if (_run.AnalysisType != FemAnalysisType.Frequency)
                {
                    bool converged = FemConvergenceReport.Compare(current, next, _options.MeshConvergenceTolerance).Converged;
                    FemSingularityReport rep = FemSingularityDetector.Detect(current, next, _options.SingularityGrowthThreshold, converged);
                    singularNodes = rep.Detected ? rep.ExcludedNodes : null;
                }
                current = next;
                estimate = EstimateOn(current, singularNodes);
            }

            double calibration = primary.Meta.EstimatedElements > 0 ? (double)primary.Meta.ElementCount / primary.Meta.EstimatedElements : 1.0;
            double uniform = primary.Meta.AmrUniformReferenceEstimatedElements * calibration;
            double ratio = uniform > 0 ? current.Meta.ElementCount / uniform : 1.0;
            Console.WriteLine(FormattableString.Invariant(
                $"[FEM] AMR: {passes} adaptive pass(es), final {current.Meta.ElementCount:N0} elements (Pass 1: {primary.Meta.ElementCount:N0}, uniform reference ~{uniform:N0}), ")
                + FormattableString.Invariant($"eta = {estimate.EstimatedRelativeError:P3}, Fem_AmrElementReductionRatio = {ratio:G4}."));
            bool notReached = passes >= a.MaxPasses
                && (estimate.EstimatedRelativeError > a.TargetRelativeError || estimate.PeakRegionRelativeError > a.TargetRelativeError);
            if (notReached)
            {
                SimulationLog.Warning(FormattableString.Invariant(
                    $"{OutputConventions.SolverTag} FEM-AMR target not reached: eta = {estimate.EstimatedRelativeError:P3}, peakEta = {estimate.PeakRegionRelativeError:P3} > {a.TargetRelativeError:P2} after MaxPasses = {a.MaxPasses} ")
                    + "(Fem_AmrTargetNotReached = 1, graded Exploration). Raise Adaptation.MaxPasses or MaxRefinementRatioPerPass, or check for unguarded singularities.");
            }
            return new AmrOutcome(current, passes, estimate.EstimatedRelativeError, pass1Eta, ratio, capped, notReached);
        }

        private (FemCaseResult Fine, FemSingularityReport Singularity) ExcludeSingularities(FemCaseResult coarse, FemCaseResult fine)
        {
            var reports = new List<FemSingularityReport>();
            for (int k = 0; k < fine.LoadCases.Count; k++)
            {
                FemCaseResult coarseCase = coarse.ForLoadCase(k), fineCase = fine.ForLoadCase(k);
                bool converged = FemConvergenceReport.Compare(coarseCase, fineCase, _options.MeshConvergenceTolerance).Converged;
                FemSingularityReport report = FemSingularityDetector.Detect(coarseCase, fineCase, _options.SingularityGrowthThreshold, converged);
                ApplyStressExclusions(fineCase, report.ExcludedNodes);
                reports.Add(report);
            }
            FemSingularityReport reported = reports
                .Select((report, k) => (Report: report, Peak: fine.LoadCases[k].Parsed.MaxVonMisesRawMPa))
                .OrderByDescending(r => r.Report.Detected)
                .ThenByDescending(r => r.Peak)
                .First().Report;
            // The exclusions change the peaks of the load cases and possibly which one governs.
            return (fine.WithLoadCases(fine.LoadCases), reported);
        }

        private Dictionary<string, object?> SummarizeLoadCase(FemCaseResult result, FemCaseResult? coarse, int index)
        {
            FemLoadCaseResult loadCase = result.LoadCases[index];
            FemParseResult p = loadCase.Parsed;
            var summary = new Dictionary<string, object?>
            {
                ["Name"] = loadCase.Name,
                ["MetricPrefix"] = $"Fem_LC_{FemLoadCaseSpec.SafeName(loadCase.Name)}_",
                ["MaxVonMisesMPa"] = p.MaxVonMisesMPa,
                ["MaxVonMisesRawMPa"] = p.MaxVonMisesRawMPa,
                ["MaxVonMisesEvalMPa"] = p.MaxVonMisesEvalMPa,
                ["MaxPrincipalStressMPa"] = p.MaxPrincipalStressMPa,
                ["MinPrincipalStressMPa"] = p.MinPrincipalStressMPa,
                ["MaxBuildDirStressMPa"] = p.MaxBuildDirStressMPa,
                ["VonMisesP99MPa"] = p.VonMisesP99MPa,
                ["MaxDisplacementMm"] = p.MaxDisplacementMm,
                ["ComplianceJ"] = p.ComplianceJ,
                ["MinSafetyFactor"] = p.MinSafetyFactor,
                ["EquilibriumError"] = loadCase.Gates.EquilibriumError,
                ["EnergyError"] = loadCase.Gates.EnergyError,
                ["AppliedResultantN"] = loadCase.Gates.AppliedResultantN,
                ["ReactionResultantN"] = loadCase.Gates.ReactionResultantN
            };
            if (p.MaxVonMisesIpMPa.HasValue)
                summary["MaxVonMisesIpMPa"] = p.MaxVonMisesIpMPa.Value;
            if (p.MinInterlayerSafetyFactor.HasValue)
                summary["MinInterlayerSafetyFactor"] = p.MinInterlayerSafetyFactor.Value;
            if (p.BucklingLoadFactor.HasValue)
                summary["BucklingLoadFactor"] = p.BucklingLoadFactor.Value;
            if (p.BucklingMinAbsLoadFactor.HasValue)
                summary["BucklingMinAbsLoadFactor"] = p.BucklingMinAbsLoadFactor.Value;
            if (p.BucklingFactors.Count > 0)
                summary["BucklingFactors"] = p.BucklingFactors;
            if (coarse != null)
            {
                FemConvergenceReport delta = FemConvergenceReport.Compare(coarse.ForLoadCase(index), result.ForLoadCase(index), _options.MeshConvergenceTolerance);
                summary["MeshConverged"] = delta.Converged ? 1 : 0;
                summary["MeshDeltaCompliance"] = delta.DeltaCompliance;
                summary["MeshDeltaDisplacement"] = delta.DeltaDisplacement;
                summary["MeshDeltaPeakStress"] = delta.DeltaPeakStress;
            }
            if (p.ReferenceMotions.Count > 0)
                summary["ReferenceMotions"] = SummarizeReferenceMotions(p);
            return summary;
        }

        private static List<Dictionary<string, object?>> SummarizeReferenceMotions(FemParseResult parsed)
            => parsed.ReferenceMotions
                .Select(m => new Dictionary<string, object?>
                {
                    ["Zone"] = m.Zone,
                    ["ReferencePointMm"] = m.ReferencePointMm,
                    ["DisplacementMm"] = m.DisplacementMm,
                    ["RotationRad"] = m.RotationRad
                })
                .ToList();

        /// <summary>Generates the deck, runs CalculiX, and parses one case directory (mesh.inp + mesh_meta.json).</summary>
        private FemCaseResult SolveCase(
            string meshPath,
            IReadOnlyDictionary<string, string>? artifacts,
            string? workingDirectory,
            Dictionary<string, SurfacePressureField> fieldCache)
        {
            if (!File.Exists(meshPath))
            {
                throw new FemSolveException($"FEM mesh file not found: '{meshPath}'.", "FemMissingMesh");
            }

            string caseDir = Path.GetDirectoryName(Path.GetFullPath(meshPath))
                             ?? throw new InvalidOperationException($"Cannot determine case directory for '{meshPath}'.");
            string metaPath = Path.Combine(caseDir, "mesh_meta.json");
            if (!File.Exists(metaPath))
            {
                throw new FemSolveException($"FEM mesh metadata not found: '{metaPath}'.", "FemMissingMeshMeta");
            }

            FemMeshMeta meta = JsonSerializer.Deserialize<FemMeshMeta>(File.ReadAllText(metaPath))
                               ?? throw new FemSolveException($"Failed to deserialize '{metaPath}'.", "FemInvalidMeshMeta");

            (Dictionary<int, FemNode> nodes, List<FemTetElement> elements) = ReadNodesAndElementsFromMeshInp(meshPath);
            Dictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = ResolveCfdPressureMappings(
                _run, meta, nodes, elements, artifacts, workingDirectory, caseDir, fieldCache,
                out double? worstForceErr, out double? worstMomentErr);

            long equations = 3L * nodes.Count;
            string configured = string.IsNullOrWhiteSpace(_run.CalculixPath) ? "ccx" : _run.CalculixPath;
            FemEquationSolver requested = _options.EquationSolver;
            CalculixCapabilities caps = _capabilityResolver(configured, requested);
            string ccxExe = string.IsNullOrWhiteSpace(caps.ExecutablePath) ? configured : caps.ExecutablePath;

            if (requested == FemEquationSolver.Pastix && !caps.HasPastix)
            {
                throw new FemSolveException(
                    $"FEM EquationSolver 'Pastix' was requested but '{caps.ExecutablePath}' is not linked against PaStiX. " +
                    "Install a PaStiX-enabled CalculiX as 'ccx_pastix' in PATH (or set Fem CalculixPath to it), or use EquationSolver 'Auto' / 'Spooles'. Run 'sim-runner.sh doctor' for details.",
                    "FemSolverUnavailable");
            }

            if (requested == FemEquationSolver.Pardiso && !caps.HasPardiso)
            {
                throw new FemSolveException(
                    $"FEM EquationSolver 'Pardiso' was requested but '{caps.ExecutablePath}' is not linked against PARDISO (MKL). " +
                    "Install a PARDISO-enabled CalculiX as 'ccx_pardiso' in PATH (or set Fem CalculixPath to it), or use EquationSolver 'Auto' / 'Spooles'. Run 'sim-runner.sh doctor' for details.",
                    "FemSolverUnavailable");
            }

            bool frequencyOnly = _run.AnalysisType == FemAnalysisType.Frequency;
            FemEquationSolver chosen = requested switch
            {
                FemEquationSolver.Auto when caps.HasPastix => FemEquationSolver.Pastix,
                FemEquationSolver.Auto when caps.HasPardiso => FemEquationSolver.Pardiso,
                FemEquationSolver.Auto when !frequencyOnly && equations > _options.IterativeSolverMinEquations => FemEquationSolver.IterativeCholesky,
                FemEquationSolver.Auto => FemEquationSolver.Spooles,
                FemEquationSolver.IterativeCholesky when frequencyOnly => FemEquationSolver.Spooles,
                _ => requested
            };
            Console.WriteLine($"[FEM] Equation solver: {chosen} (requested {requested}; {equations:N0} equations; ccx '{ccxExe}'{(caps.Version != null ? " v" + caps.Version : "")}).");

            if (chosen != FemEquationSolver.IterativeCholesky)
                return RunAndParse(caseDir, meshPath, meta, nodes, elements, chosen, ccxExe, mappedPressures, worstForceErr, worstMomentErr);

            try
            {
                return RunAndParse(caseDir, meshPath, meta, nodes, elements, FemEquationSolver.IterativeCholesky, ccxExe, mappedPressures, worstForceErr, worstMomentErr);
            }
            catch (FemSolveException ex) when (_options.EquationSolver == FemEquationSolver.Auto
                                               && ex.ReasonCode is "FemIterativeNotConverged" or "FemEnergy" or "FemEquilibrium")
            {
                // An unconverged PCG solution fails the convergence flag, the energy gate or the equilibrium gate;
                // never accept it: retry with the direct solver.
                Console.WriteLine($"[FEM] [WARNING] Iterative Cholesky solution rejected ({ex.ReasonCode}: {ex.Message}); retrying with SPOOLES ({equations:N0} equations).");
                return RunAndParse(caseDir, meshPath, meta, nodes, elements, FemEquationSolver.Spooles, ccxExe, mappedPressures, worstForceErr, worstMomentErr);
            }
        }

        private static Dictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? ResolveCfdPressureMappings(
            FemOptions options,
            FemMeshMeta meta,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            IReadOnlyDictionary<string, string>? artifacts,
            string? workingDirectory,
            string caseDir,
            Dictionary<string, SurfacePressureField> fieldCache,
            out double? worstForceErr,
            out double? worstMomentErr)
        {
            worstForceErr = null;
            worstMomentErr = null;

            List<FemBoundaryConditionSpec> cfdBcs = options.AllBoundaryConditions()
                .Where(bc => bc.Type == FemBoundaryConditionType.Pressure && bc.LoadSource == FemLoadSource.CfdSurfacePressureField)
                .ToList();
            if (cfdBcs.Count == 0)
                return null;

            var mapped = new Dictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>(cfdBcs.Count);
            foreach (FemBoundaryConditionSpec bc in cfdBcs)
            {
                string? rawPath = !string.IsNullOrWhiteSpace(bc.PressureFieldPath)
                    ? bc.PressureFieldPath.Trim()
                    : (artifacts != null && !string.IsNullOrWhiteSpace(bc.PressureFieldArtifactKey)
                       && artifacts.TryGetValue(bc.PressureFieldArtifactKey, out string? artifactPath)
                        ? artifactPath
                        : null);

                string? resolvedPath = ResolveExistingPath(rawPath, workingDirectory, caseDir);
                if (resolvedPath == null)
                {
                    throw new FemSolveException(
                        $"FEM Pressure BC on zone '{bc.Zone}' with LoadSource 'CfdSurfacePressureField' could not find surface pressure CSV "
                        + $"(PressureFieldPath='{bc.PressureFieldPath ?? ""}', PressureFieldArtifactKey='{bc.PressureFieldArtifactKey}'). "
                        + "Ensure the upstream CFD stage ran and exported 'field.cfd.wall_pressure', or set PressureFieldPath explicitly.",
                        "FemPressureFieldMissing");
                }

                if (!fieldCache.TryGetValue(resolvedPath, out SurfacePressureField? field))
                {
                    field = SurfacePressureField.ReadCsv(resolvedPath);
                    fieldCache[resolvedPath] = field;
                }

                List<FemSurfaceFace> femFaces = CfdSurfacePressureMapper.ExtractZoneSurfaceFaces(bc.Zone, meta, nodes, elements);
                CfdPressureMappingResult result = CfdSurfacePressureMapper.MapZone(
                    field,
                    bc.Zone,
                    femFaces,
                    nodes,
                    pressureScale: bc.PressureFieldScale,
                    maxForceError: bc.PressureFieldMaxForceError);

                mapped[bc] = result;
                worstForceErr = worstForceErr.HasValue ? Math.Max(worstForceErr.Value, result.ForceError) : result.ForceError;
                worstMomentErr = worstMomentErr.HasValue ? Math.Max(worstMomentErr.Value, result.MomentError) : result.MomentError;

                SimulationLog.Detail(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[FEM] Mapped CFD surface pressure onto zone '{bc.Zone}' ({result.MappedFaces.Count} FEM faces from {result.MatchedCfdFaceCount} CFD faces): forceErr={result.ForceError:P3}, momentErr={result.MomentError:P3}."));
            }

            return mapped;
        }

        private static string? ResolveExistingPath(string? path, string? workingDirectory, string caseDir)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            if (File.Exists(path))
                return Path.GetFullPath(path);
            if (!Path.IsPathRooted(path))
            {
                if (!string.IsNullOrWhiteSpace(workingDirectory))
                {
                    string inWork = Path.Combine(workingDirectory, path);
                    if (File.Exists(inWork)) return Path.GetFullPath(inWork);
                }
                string inCase = Path.Combine(caseDir, path);
                if (File.Exists(inCase)) return Path.GetFullPath(inCase);
            }
            return null;
        }

        private FemCaseResult RunAndParse(
            string caseDir,
            string meshPath,
            FemMeshMeta meta,
            Dictionary<int, FemNode> nodes,
            List<FemTetElement> elements,
            FemEquationSolver solver,
            string ccxExe,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures,
            double? pressureMapForceErr,
            double? pressureMapMomentErr)
        {
            bool iterative = solver == FemEquationSolver.IterativeCholesky;
            bool parallelDirect = solver is FemEquationSolver.Pastix or FemEquationSolver.Pardiso;
            CalculixDeckGenerator.Generate(caseDir, Path.GetFileName(meshPath), _run, meta, solver, mappedPressures);

            int threads = Math.Max(1, _run.Threads);
            var env = new Dictionary<string, string>
            {
                ["OMP_NUM_THREADS"] = threads.ToString(CultureInfo.InvariantCulture),
                ["CCX_NPROC_STIFFNESS"] = threads.ToString(CultureInfo.InvariantCulture),
                ["CCX_NPROC_RESULTS"] = threads.ToString(CultureInfo.InvariantCulture),
                // The multithreaded SPOOLES solver of CalculiX 2.21 (Ubuntu package) is non-deterministic: on an
                // identical input deck, 8 solver threads returned a wrong displacement field in 2-3 of 16 runs
                // (Phase 5.1 review, thin-strut benchmark); 1 solver thread was correct in 16/16 runs. Assembly and
                // stress recovery stay parallel. Never raise this without re-running the determinism check.
                // Only the parallel direct solvers (PaStiX / PARDISO) use all threads.
                ["CCX_NPROC_EQUATION_SOLVER"] = parallelDirect ? threads.ToString(CultureInfo.InvariantCulture) : "1"
            };
            if (parallelDirect)
                env["PASTIX_MIXED_PRECISION"] = "0"; // double precision for the physics gates
            if (solver == FemEquationSolver.Pardiso)
            {
                // gfortran MKL build (mkl_gnu_thread): keep MKL on libgomp so libiomp5/libgomp do not oversubscribe.
                env["MKL_NUM_THREADS"] = threads.ToString(CultureInfo.InvariantCulture);
                env["MKL_THREADING_LAYER"] = "GNU";
            }

            FemCommandResult cmd = _runner.Run(ccxExe, "-i job", caseDir, env, _run.TimeoutSeconds);
            File.WriteAllText(Path.Combine(caseDir, "ccx.log"), cmd.StdOut + Environment.NewLine + cmd.StdErr);

            if (cmd.TimedOut)
            {
                throw new FemSolveException(
                    $"CalculiX timed out after {_run.TimeoutSeconds}s in '{caseDir}'.",
                    "FemTimeout");
            }

            int solverWarnings = FemPhysicsGates.ScanSolverLog(cmd.StdOut + "\n" + cmd.StdErr);
            if (iterative && FemPhysicsGates.IterativeSolverFailed(cmd.StdOut + "\n" + cmd.StdErr))
            {
                throw new FemSolveException(
                    $"CalculiX iterative Cholesky solver did not converge in '{caseDir}' (error condition = 1).",
                    "FemIterativeNotConverged");
            }

            if (cmd.ExitCode != 0)
            {
                throw new FemSolveException(
                    $"CalculiX exited with code {cmd.ExitCode}: {TruncateError(cmd.StdErr, cmd.StdOut)}",
                    "FemSolverFailed");
            }

            string frdPath = Path.Combine(caseDir, "job.frd");
            string datPath = Path.Combine(caseDir, "job.dat");
            IReadOnlyList<FemParseResult> parsed = CalculixResultParser.ParseLoadCases(frdPath, datPath, nodes, _run, meta, elements);

            // Physics gates for every load case: standalone Frequency skips static equilibrium/energy gates (no static
            // loads), while StaticLinear and Buckling enforce full equilibrium and Clapeyron energy gates on every static step.
            List<FemLoadCaseResult> loadCases;
            if (_run.AnalysisType == FemAnalysisType.Frequency)
            {
                FemLoadCaseSpec lc0 = _run.GetEffectiveLoadCases()[0];
                var freqGate = new FemGateReport(0.0, 0.0, 0.0, new double[3], new double[3], solverWarnings);
                loadCases = new List<FemLoadCaseResult> { new FemLoadCaseResult(lc0.Name, parsed[0], freqGate) };
            }
            else
            {
                loadCases = _run.GetEffectiveLoadCases()
                    .Select((loadCase, k) => new FemLoadCaseResult(
                        loadCase.Name,
                        parsed[k],
                        FemPhysicsGates.Evaluate(_run, meta, nodes, elements, parsed[k], solverWarnings, iterativeSolver: iterative, loadCase: loadCase, mappedPressures: mappedPressures)))
                    .ToList();
            }

            string? vtuPath = _run.ExportVtu ? Path.Combine(caseDir, "job.vtu") : null;
            FemCaseResult result = new FemCaseResult(caseDir, meta, nodes, elements, parsed[0], _run.Material.ResolveEffective(), vtuPath)
            {
                EquationSolver = solver,
                PressureMapForceError = pressureMapForceErr,
                PressureMapMomentError = pressureMapMomentErr
            }.WithLoadCases(loadCases);

            // Several load cases: the fields of the governing one
            if (vtuPath != null)
                CalculixVtuWriter.Write(vtuPath, nodes, elements, result.Parsed);
            return result;
        }

        /// <summary>
        /// Applies detected singularity exclusions: the conservative peak (gates, safety factor) excludes only the
        /// singular nodes; the evaluated peak additionally excludes explicit zones.
        /// </summary>
        private static void ApplyStressExclusions(FemCaseResult result, HashSet<int> singularExcluded)
        {
            FemParseResult p = result.Parsed;
            if (singularExcluded.Count == 0) return;
            p.SingularExcludedNodes = singularExcluded;

            double maxCons = 0.0, maxEval = 0.0, totalW = 0.0, exclW = 0.0;
            foreach (var kv in p.NodalVonMisesMPa)
            {
                bool sing = singularExcluded.Contains(kv.Key);
                bool expl = p.ExplicitlyExcludedNodes.Contains(kv.Key);
                if (!sing && kv.Value > maxCons) maxCons = kv.Value;
                if (!sing && !expl && kv.Value > maxEval) maxEval = kv.Value;
                double w = p.NodalVolumeMm3.Count > 0 ? p.NodalVolumeMm3.GetValueOrDefault(kv.Key) : 1.0;
                totalW += w;
                if (sing || expl) exclW += w;
            }
            p.MaxVonMisesMPa = maxCons;
            p.MaxVonMisesEvalMPa = maxEval;
            p.ExcludedStressNodeCount = p.ExplicitlyExcludedNodes.Union(singularExcluded).Count();
            p.ExcludedStressVolumeFraction = totalW > 0 ? exclW / totalW : 0.0;

            (double maxPrincipal, double minPrincipal, double maxBuildDir) = CalculixResultParser.ComputeEvaluatedPrincipalAndBuildDirExtremes(
                p.NodalMaxPrincipalMPa, p.NodalMinPrincipalMPa, p.NodalBuildDirStressMPa, p.ExplicitlyExcludedNodes, singularExcluded);
            p.MaxPrincipalStressMPa = maxPrincipal;
            p.MinPrincipalStressMPa = minPrincipal;
            p.MaxBuildDirStressMPa = maxBuildDir;
            p.MinInterlayerSafetyFactor = CalculixResultParser.ComputeInterlayerSafetyFactor(result.Material.YieldStrengthZMPa, maxBuildDir);
            double vmSafetyFactor = result.Material.YieldStrengthMPa / Math.Max(maxCons, 1e-6);
            p.MinSafetyFactor = result.Material.Model == FemMaterialModel.OrthotropicFdm && p.MinInterlayerSafetyFactor.HasValue
                ? Math.Min(vmSafetyFactor, p.MinInterlayerSafetyFactor.Value)
                : vmSafetyFactor;
        }

        internal static PrintSheet BuildPrintSheet(FemCaseResult reported, ModelRecord record)
        {
            ResolvedFemMaterial mat = reported.Material;
            PrintSheet? upstream = null;
            if (record.Artifacts.TryGetValue(PrintSheet.ArtifactKey, out string? upstreamPath))
                PrintSheet.TryRead(upstreamPath, out upstream);

            bool layerModelActive = mat.Model == FemMaterialModel.OrthotropicFdm;
            string? process = upstream?.Process;
            if (string.IsNullOrWhiteSpace(process))
            {
                if (layerModelActive || mat.Condition.StartsWith("FDM", StringComparison.OrdinalIgnoreCase))
                    process = "FDM";
                else if (mat.Condition.StartsWith("LPBF", StringComparison.OrdinalIgnoreCase))
                    process = "MetalLPBF";
            }

            double? minThickness = upstream?.MinMemberThicknessMm;
            string minThicknessSource = upstream?.MinThicknessSource ?? PrintSheet.ThicknessSourcePartScaleFallback;
            if (!minThickness.HasValue && reported.Meta.MinWallThicknessMm > 0.0 && double.IsFinite(reported.Meta.MinWallThicknessMm))
            {
                minThickness = reported.Meta.MinWallThicknessMm;
                minThicknessSource = PrintSheet.ThicknessSourcePartScaleFallback;
            }

            double overhangDeg = upstream?.OverhangRuleDeg ?? 45.0;
            double bridgeMm = upstream?.BridgeLengthMm ?? (string.Equals(process, "FDM", StringComparison.OrdinalIgnoreCase) ? 5.0 : 0.0);
            double[] buildDir = upstream?.BuildDirection is { Length: >= 3 }
                && mat.BuildDirection is [0.0, 0.0, 1.0]
                ? upstream.BuildDirection
                : mat.BuildDirection;

            return PrintSheet.Create(
                source: "CalculiX",
                material: mat.Name,
                buildDirection: buildDir,
                layerModelActive: layerModelActive,
                minMemberThicknessMm: minThickness,
                minThicknessSource: minThicknessSource,
                process: process,
                overhangRuleDeg: overhangDeg,
                bridgeLengthMm: bridgeMm);
        }

        public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(storage);

            string mode = (storage.CompactionMode ?? "Off").Trim();
            if (string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                return new CompactionResult(true, ArtifactKey, 0, "CompactionMode is Off.");

            if (!TryResolveCaseDirectory(record, out string caseDir))
                return new CompactionResult(true, ArtifactKey, 0, "No FEM case directory attached to record.");

            (int count, long bytesFreed) = PruneRawFiles(caseDir, dryRun);
            string verb = dryRun ? "Would free" : "Freed";
            return new CompactionResult(
                true,
                ArtifactKey,
                bytesFreed,
                $"{verb} {bytesFreed / (1024.0 * 1024.0):F2} MB ({count} raw CalculiX file(s) pruned; kept .vtu and summary).");
        }

        private static (int Count, long BytesFreed) PruneRawFiles(string caseDir, bool dryRun)
        {
            int count = 0;
            long bytesFreed = 0;
            foreach (string file in Directory.EnumerateFiles(caseDir))
            {
                string ext = Path.GetExtension(file);
                if (!CompactableExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                var info = new FileInfo(file);
                bytesFreed += info.Length;
                count++;
                if (!dryRun)
                    File.Delete(file);
            }
            return (count, bytesFreed);
        }

        private static bool TryResolveCaseDirectory(ModelRecord record, out string caseDir)
        {
            caseDir = string.Empty;
            if (record.Artifacts.TryGetValue(FemCaseArtifactKey, out string? direct)
                && !string.IsNullOrWhiteSpace(direct)
                && Directory.Exists(direct))
            {
                caseDir = direct;
                return true;
            }

            foreach (var kvp in record.Artifacts)
            {
                if (kvp.Key.StartsWith("case.", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(kvp.Value)
                    && Directory.Exists(kvp.Value)
                    && File.Exists(Path.Combine(kvp.Value, "fem_summary.json")))
                {
                    caseDir = kvp.Value;
                    return true;
                }
            }

            return false;
        }

        internal static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements) ReadNodesAndElementsFromMeshInp(string meshInpPath)
        {
            var nodes = new Dictionary<int, FemNode>();
            var elements = new List<FemTetElement>();
            string section = string.Empty;
            int currentOrder = 2;

            foreach (string rawLine in File.ReadLines(meshInpPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("**", StringComparison.Ordinal))
                    continue;

                if (line.StartsWith("*", StringComparison.Ordinal))
                {
                    if (line.StartsWith("*NODE", StringComparison.OrdinalIgnoreCase))
                    {
                        section = "NODE";
                    }
                    else if (line.StartsWith("*ELEMENT", StringComparison.OrdinalIgnoreCase))
                    {
                        section = "ELEMENT";
                        currentOrder = line.Contains("C3D4", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                    }
                    else
                    {
                        section = string.Empty;
                    }
                    continue;
                }

                string[] parts = line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (section == "NODE" && parts.Length >= 4)
                {
                    int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    double x = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    double y = double.Parse(parts[2], CultureInfo.InvariantCulture);
                    double z = double.Parse(parts[3], CultureInfo.InvariantCulture);
                    nodes[id] = new FemNode(id, x, y, z);
                }
                else if (section == "ELEMENT" && parts.Length >= 5)
                {
                    int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    int nodeCount = currentOrder == 1 ? 4 : 10;
                    if (parts.Length >= 1 + nodeCount)
                    {
                        int[] elemNodes = new int[nodeCount];
                        for (int k = 0; k < nodeCount; k++)
                            elemNodes[k] = int.Parse(parts[1 + k], CultureInfo.InvariantCulture);
                        elements.Add(new FemTetElement { Id = id, Order = currentOrder, Nodes = elemNodes });
                    }
                }
            }

            return (nodes, elements);
        }

        private static string TruncateError(string stderr, string stdout)
        {
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            combined = combined.Trim();
            return combined.Length > 600 ? combined.Substring(combined.Length - 600) : combined;
        }
    }
}
