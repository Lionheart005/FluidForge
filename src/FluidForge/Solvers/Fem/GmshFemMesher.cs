using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Generates 3D tetrahedral meshes (C3D4 or C3D10) from surface STLs via Gmsh MSH 2.2,
    /// performs Gmsh->CalculiX node reordering, orientation/Jacobian validation &amp; repair,
    /// boundary-zone node/surface matching, and emits <c>mesh.inp</c> + <c>mesh_meta.json</c>.
    /// </summary>
    public sealed class GmshFemMesher : IMeshGenerator, IMeshMetricsSource, IMeshResolutionTarget, IFemAdaptiveRemesher
    {
        /// <summary>WP 7.5-FEM.4: everything the adaptive remesh of a case needs from its <see cref="GenerateMesh"/> call.</summary>
        private sealed record AdaptContext(MeshRequest Request, SurfaceGeometryStats Stats, FemSizing Reference, LocalThicknessField? Thickness, int Order, int MaxElements);

        private readonly Dictionary<string, AdaptContext> _adaptContexts = new(StringComparer.Ordinal);

        private static readonly JsonSerializerOptions MetaJsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly FemOptions _options;
        private readonly IFemCommandRunner _runner;
        private readonly Dictionary<string, float> _lastMeshMetrics = new(StringComparer.OrdinalIgnoreCase);
        private bool _netgenUnavailable;
        private bool _deferralLogged;

        /// <summary>
        /// WP 7.5-FEM.3A: effective element budget (hardware limit). Resolved per request from the explicit legacy
        /// <see cref="FemOptions.MaxElements"/> or <c>simulation.json</c> <c>MaxRamGb</c> (<see cref="FemOptions.ResolveMaxElements"/>).
        /// </summary>
        private int _maxElements;

        public GmshFemMesher(FemOptions options, IFemCommandRunner? runner = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _runner = runner ?? ProcessFemCommandRunner.Default;
            _maxElements = FemOptions.ResolveMaxElements(_options.MaxElements, null).MaxElements;
        }

        public FemOptions Options => _options;

        /// <summary>Effective element budget of the last (or next) mesh and where it came from.</summary>
        public int EffectiveMaxElements => _maxElements;

        /// <summary>Origin of <see cref="EffectiveMaxElements"/> (explicit override, MaxRamGb or default).</summary>
        public string EffectiveMaxElementsSource { get; private set; } = "default (no MaxRamGb configured)";

        public IReadOnlyDictionary<string, float> LastMeshMetrics => _lastMeshMetrics;

        /// <summary>
        /// Absolute FEM size only when an expert <see cref="FemOptions.TargetElementSizeMm"/> is set; relative sizing
        /// depends on the geometry and therefore does not constrain the geometry kernel's voxel resolution (0).
        /// </summary>
        public float TargetSurfaceCellSizeMm => _options.TargetElementSizeMm is double h && h > 0 ? (float)h : 0f;

        /// <summary>Refinement ratio of the WP2.5 mesh-convergence mesh (h_fine = h / 1.5).</summary>
        public const double ConvergenceRefinementRatio = 1.5;

        /// <summary>
        /// Empirical element-count constant: Gmsh Delaunay/HXT tetrahedra with target edge length h fill a volume V
        /// with about <c>C · V / h³</c> elements (a regular tetrahedron has volume h³/(6√2) ≈ 0.118 h³; Delaunay meshes
        /// average ~0.1 h³ per element). Used only for the pre-mesh element budget guard.
        /// </summary>
        public const double ElementCountConstant = 10.0;

        /// <summary>Fraction of <see cref="FemOptions.MaxElements"/> that budget scaling aims for (margin for the scatter of the count).</summary>
        public const double BudgetFillFraction = 0.9;

        /// <summary>Maximum number of re-meshing runs when a real Gmsh mesh exceeds the budget (<see cref="ElementBudgetPolicy.ScaleToFit"/>).</summary>
        public const int MaxBudgetRetries = 2;

        /// <summary>Scaled-Jacobian bound below which an element counts as a sliver for the reported sliver fraction.</summary>
        public const double SliverJacobian = 0.05;

        /// <summary>Sliver fraction above which a quality warning is printed (0.1 %).</summary>
        public const double SliverWarningFraction = 0.001;

        public static long EstimateElementCount(double volumeMm3, double hMm)
            => hMm <= 0.0 ? long.MaxValue : (long)Math.Ceiling(ElementCountConstant * volumeMm3 / (hMm * hMm * hMm));

        /// <summary>
        /// Resolves the effective element sizes (Phase 5.1 WP1):
        /// h_target = min(L_ref / N_L, t_min / n_t) (or the expert absolute override), h_min = h_target / 4.
        /// </summary>
        public FemSizing ResolveSizing(SurfaceGeometryStats stats, double refinement = 1.0)
        {
            double lRef = _options.CharacteristicLengthMm is double l && l > 0 ? l : stats.BBoxDiagonalMm;
            double tMin = _options.MinWallThicknessMm is double t && t > 0
                ? t
                : (stats.MinWallThicknessMm > 0 ? stats.MinWallThicknessMm : lRef);
            double hLength = lRef / Math.Max(1e-9, _options.ElementsPerCharacteristicLength);
            double hThickness = tMin / Math.Max(1e-9, _options.ElementsThroughThickness);
            bool absolute = _options.TargetElementSizeMm is double abs && abs > 0;
            double h = absolute ? _options.TargetElementSizeMm!.Value : Math.Min(hLength, hThickness);
            string governedBy = absolute ? "TargetElementSizeMm (expert override)" : (hThickness < hLength ? "wall thickness" : "characteristic length");
            // WP 7.5-FEM.3B: local thickness sizing. h (TargetMm) stays the thin-wall size t_min / n_t (budget floor, h/1.5
            // check, Fem_TargetElementSizeMm), but it is applied only where the wall is locally thin; the field's upper
            // bound is h_global = L_ref / N_L = GlobalCapRatio · h.
            bool local = !absolute
                         && _options.LocalThicknessSizing
                         && !(_options.MinWallThicknessMm is double tExplicit && tExplicit > 0)
                         && stats.MinWallThicknessMm > 0
                         && hThickness < hLength;
            double reference = h;
            double r = refinement > 0 && double.IsFinite(refinement) ? refinement : 1.0;
            h *= r;
            double hMin = _options.MinElementSizeMm is double m && m > 0 ? m * r : h / 4.0;
            hMin = Math.Min(hMin, h);
            return new FemSizing(h, hMin, lRef, tMin, absolute ? "Absolute" : "Relative", governedBy,
                EstimateElementCount(stats.VolumeMm3, h))
            {
                LocalThickness = local,
                GlobalCapRatio = local ? hLength / hThickness : 1.0,
                ReferenceTargetMm = reference
            };
        }

        /// <summary>
        /// WP 7.5-FEM.3B: options of the combined local size field for one mesh attempt with target (thin-wall) size
        /// <paramref name="targetMm"/> and lower bound <paramref name="minMm"/>.
        /// </summary>
        internal LocalSizeFieldOptions LocalFieldOptions(FemSizing sizing, double targetMm, double minMm, double volumeMm3, bool buildVolumeGrid)
        {
            double reference = sizing.ReferenceTargetMm > 0 ? sizing.ReferenceTargetMm : sizing.TargetMm;
            return new LocalSizeFieldOptions
            {
                GlobalMm = targetMm * sizing.GlobalCapRatio,
                MinMm = Math.Min(minMm, targetMm),
                ElementsPerCircle = Math.Max(0, _options.CurvatureElementsPerCircle),
                ThicknessElements = _options.ElementsThroughThickness,
                ThicknessScale = targetMm / reference,
                Gradation = _options.SizeFieldGradation,
                BuildVolumeGrid = buildVolumeGrid && sizing.LocalThickness,
                VolumeMm3 = volumeMm3
            };
        }

        /// <summary>Ratio t_90 / t_min up to which a part counts as uniformly thick.</summary>
        public const double UniformThicknessRatio = 1.25;

        /// <summary>Local / uniform element-estimate ratio from which local sizing brings no relevant saving.</summary>
        public const double UniformEstimateFraction = 0.85;

        /// <summary>
        /// WP 7.5-FEM.3B: a part is essentially uniformly thick when t_90 ≤ 1.25 · t_min (area-weighted 90th percentile of
        /// the local thickness) or the local-field estimate is ≥ 0.85 × the uniform t_min/n_t estimate. Such parts use the
        /// uniform h = min(L_ref/N_L, t_min/n_t) with the curvature field; only real multi-thickness parts get the local field.
        /// </summary>
        public static bool IsEssentiallyUniformThickness(LocalThicknessField thickness, double tMin, long localEstimate, long uniformEstimate)
        {
            ArgumentNullException.ThrowIfNull(thickness);
            bool thin90 = tMin > 0 && double.IsFinite(thickness.P90ThicknessMm) && thickness.P90ThicknessMm <= UniformThicknessRatio * tMin;
            bool noSaving = uniformEstimate > 0 && localEstimate >= UniformEstimateFraction * uniformEstimate;
            return thin90 || noSaving;
        }

        /// <summary>Local wall-thickness field of the current <see cref="GenerateMesh"/> call (null = uniform sizing).</summary>
        private LocalThicknessField? _thickness;

        public string GenerateMesh(MeshRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (string.IsNullOrWhiteSpace(request.GeometryPath) || !File.Exists(request.GeometryPath))
            {
                throw new MeshGenerationException(
                    $"Input STL geometry not found: '{request.GeometryPath}'.",
                    "FemMissingGeometry");
            }

            int order = _options.ElementOrder == 1 ? 1 : 2;
            double refinement = request.RefinementFactor > 0f ? request.RefinementFactor : 1.0;

            string caseDir = Path.Combine(request.WorkingDirectory, $"FemCase_{request.BaseSuffix}");
            Directory.CreateDirectory(caseDir);

            // 1. Prepare physical-mm STL and geometry statistics (L_ref, t_min, V)
            string scaledStlPath = Path.Combine(caseDir, "input_mm.stl");
            PreparePhysicalMmStl(request, scaledStlPath);
            IReadOnlyList<StlTriangle> inputSurface = ReadStlTriangles(scaledStlPath);
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(inputSurface);

            // 2. Relative, thickness-aware sizing + element budget
            (_maxElements, string budgetSource) = FemOptions.ResolveMaxElements(_options.MaxElements, request.Config?.MaxRamGb);
            EffectiveMaxElementsSource = budgetSource;
            FemSizing presetSizing = ResolveSizing(stats, refinement);

            // WP 7.5-FEM.3B: local wall thickness t(x) and element estimate from the combined local field (instead of V / h³)
            _thickness = presetSizing.LocalThickness ? WallThicknessEstimator.ComputeLocalThickness(inputSurface, stats) : null;
            LocalSizeField presetField = CurvatureSizeField.ComputeLocal(inputSurface, _thickness,
                LocalFieldOptions(presetSizing, presetSizing.TargetMm, presetSizing.MinMm, stats.VolumeMm3, buildVolumeGrid: false));
            long uniformEstimate = EstimateElementCount(stats.VolumeMm3, presetSizing.TargetMm);
            if (presetSizing.LocalThickness
                && IsEssentiallyUniformThickness(_thickness!, presetSizing.MinWallThicknessMm, presetField.EstimatedElements, uniformEstimate))
            {
                // Uniformly thick part: the proven uniform h = min(L/N_L, t_min/n_t) plus the curvature .pos field, no volume grid.
                SimulationLog.Detail(FormattableString.Invariant(
                    $"{OutputConventions.MeshTag} Local thickness sizing not needed (t_90 = {_thickness!.P90ThicknessMm:G4} mm, t_min = {presetSizing.MinWallThicknessMm:G4} mm, ")
                    + FormattableString.Invariant($"local ~{presetField.EstimatedElements:N0} vs uniform ~{uniformEstimate:N0} elements): uniform h = {presetSizing.TargetMm:G4} mm."));
                presetSizing = presetSizing with { LocalThickness = false, GlobalCapRatio = 1.0 };
                _thickness = null;
                presetField = CurvatureSizeField.ComputeLocal(inputSurface, null,
                    LocalFieldOptions(presetSizing, presetSizing.TargetMm, presetSizing.MinMm, stats.VolumeMm3, buildVolumeGrid: false));
            }
            presetSizing = presetSizing with { EstimatedElements = presetField.EstimatedElements };
            if (presetSizing.LocalThickness)
            {
                SimulationLog.Detail(FormattableString.Invariant(
                    $"{OutputConventions.MeshTag} Local thickness sizing: t(x) in [{_thickness!.MinThicknessMm:G4}, {_thickness.MaxThicknessMm:G4}] mm, ")
                    + FormattableString.Invariant(
                    $"h(x) in [{presetField.MinSizeMm:G4}, {presetField.GlobalMm:G4}] mm (g = {_options.SizeFieldGradation:G3}), ")
                    + FormattableString.Invariant(
                    $"~{presetField.EstimatedElements:N0} elements (uniform t_min/n_t: ~{EstimateElementCount(stats.VolumeMm3, presetSizing.TargetMm):N0})."));
            }
            FemBudgetSizing plan = PlanElementBudget(presetSizing, stats);

            // WP 7.5-FEM.3A: optimization-loop evaluation -> single calibrated production mesh h. The budget is planned as if
            // the check ran, so h is identical to the later ChampionVerification (h + h/1.5) of the same design.
            bool convergenceDeferred = request.DeferMeshConvergenceCheck && _options.MeshConvergenceCheck && plan.Convergence != null;
            if (convergenceDeferred)
            {
                plan = plan with { Convergence = null };
                if (!_deferralLogged)
                {
                    _deferralLogged = true;
                    SimulationLog.Detail(
                        $"{OutputConventions.MeshTag} {OutputConventions.VerificationTag} Optimization loop: FEM mesh-convergence check (h vs. h/1.5) deferred to "
                        + "ChampionVerification; loop candidates run the single production mesh h (Fem_MeshConvergenceDeferred = 1, graded Exploration until verified).");
                }
            }

            // WP 7.5-FEM.4: error-driven AMR replaces the uniform h/1.5 mesh; Pass 1 is the coarse mesh CoarseScaleFactor x h.
            // Optimization-loop evaluations (deferred check) keep the single production mesh h.
            bool adapt = _options.Adaptation is { Enabled: true } && order == 2 && !request.DeferMeshConvergenceCheck
                         && _options.AnalysisType != FemAnalysisType.Frequency;
            FemSizing amrReference = plan.Primary;
            long amrUniformEstimate = 0;
            if (adapt)
            {
                double f = _options.Adaptation.CoarseScaleFactor;
                amrUniformEstimate = plan.Convergence?.EstimatedElements ?? plan.Primary.EstimatedElements;
                plan = plan with { Primary = CoarseSizing(plan.Primary, f), Convergence = null };
                SimulationLog.Detail(FormattableString.Invariant(
                    $"{OutputConventions.MeshTag} FEM-AMR (Stage A, GmshPos): coarse Pass 1 at h_coarse = {plan.Primary.TargetMm:G4} mm ({f:G3} x h = {amrReference.TargetMm:G4} mm), ")
                    + FormattableString.Invariant($"uniform reference ~{amrUniformEstimate:N0} elements."));
            }
            FemSizing plannedPass1 = plan.Primary;

            // 3./4. Primary mesh and WP2.5 convergence mesh (h / 1.5, sub-folder "refined"), each with the retry ladder inside
            string fineDir = Path.Combine(caseDir, "refined");
            (FemMeshMeta Meta, FemMeshQuality Quality, bool UsedResample)? primary = null;
            (FemMeshMeta Meta, FemMeshQuality Quality, bool UsedResample)? fine = null;
            for (int retries = 0; ; retries++)
            {
                try
                {
                    primary = BuildCase(request, caseDir, scaledStlPath, order, plan.Primary, stats);
                    if (plan.Convergence != null)
                    {
                        Directory.CreateDirectory(fineDir);
                        // WP 7.5-FEM.1: no duplicate refined/input_mm.stl; the .geo merges "../input_mm.stl".
                        string staleCopy = Path.Combine(fineDir, "input_mm.stl");
                        if (File.Exists(staleCopy)) File.Delete(staleCopy);
                        fine = BuildCase(request, fineDir, scaledStlPath, order, plan.Convergence, stats);
                    }
                    break;
                }
                catch (ElementBudgetOverflowException overflow)
                {
                    if (_options.ElementBudgetPolicy == ElementBudgetPolicy.Fail || retries >= MaxBudgetRetries)
                        throw new MeshGenerationException(overflow.Message, "FemTooManyElements");

                    FemBudgetSizing next = RescaleToMeasuredCount(plan, primary?.Meta.ElementCount, overflow);
                    bool coarser = next.Primary.TargetMm > plan.Primary.TargetMm;
                    if (!coarser && (primary == null || !next.ConvergenceSkipped))
                    {
                        // The planned size fits; only the finer 0.7 h repair rung exceeds the budget, so coarsening does not help.
                        throw new MeshGenerationException(overflow.Message, "FemTooManyElements");
                    }

                    LogBudgetScaling(presetSizing, plan, next);
                    plan = next with { ConvergenceSkipped = plan.ConvergenceSkipped || next.ConvergenceSkipped };
                    if (!coarser)
                        break; // the primary mesh fits and is kept; only the convergence mesh is dropped
                    primary = null;
                }
            }

            (FemMeshMeta meta, FemMeshQuality quality, bool usedResample) = primary!.Value;
            FemMeshQuality? fineQuality = fine?.Quality;
            FemSizing sizing = plan.Primary;
            meta.BudgetScaleFactor = sizing.TargetMm / presetSizing.TargetMm;
            meta.BudgetCapped = plan.ConvergenceSkipped || meta.BudgetScaleFactor != 1.0;
            meta.ConvergenceDeferred = convergenceDeferred;
            meta.MaxElements = _maxElements;
            meta.MaxElementsSource = budgetSource;
            if (fine != null)
            {
                FemMeshMeta fineMeta = fine.Value.Meta;
                fineMeta.BudgetScaleFactor = meta.BudgetScaleFactor;
                fineMeta.BudgetCapped = meta.BudgetCapped;
                File.WriteAllText(Path.Combine(fineDir, "mesh_meta.json"), JsonSerializer.Serialize(fineMeta, MetaJsonOptions));
                meta.ConvergenceMeshInp = Path.Combine("refined", "mesh.inp");
            }

            if (adapt)
            {
                double budgetRatio = sizing.TargetMm / plannedPass1.TargetMm; // 1 unless the retry loop coarsened Pass 1
                FemSizing reference = amrReference with { TargetMm = amrReference.TargetMm * budgetRatio, MinMm = amrReference.MinMm * budgetRatio };
                meta.AdaptationEnabled = true;
                meta.AmrPass = 0;
                meta.AmrCoarseScaleFactor = _options.Adaptation.CoarseScaleFactor;
                meta.AmrReferenceTargetMm = reference.TargetMm;
                meta.AmrUniformReferenceEstimatedElements = amrUniformEstimate;
                meta.BudgetScaleFactor = reference.TargetMm / presetSizing.TargetMm;
                meta.BudgetCapped = plan.ConvergenceSkipped || Math.Abs(meta.BudgetScaleFactor - 1.0) > 1e-9;
                _adaptContexts[Path.GetFullPath(caseDir)] = new AdaptContext(request, stats, reference, _thickness, order, _maxElements);
            }

            File.WriteAllText(Path.Combine(caseDir, "mesh_meta.json"), JsonSerializer.Serialize(meta, MetaJsonOptions));

            // 5. Publish mesh metrics
            _lastMeshMetrics.Clear();
            _lastMeshMetrics["MeshCells"] = meta.ElementCount;
            _lastMeshMetrics["Fem_Nodes"] = meta.NodeCount;
            _lastMeshMetrics["Fem_Elements"] = meta.ElementCount;
            _lastMeshMetrics["Fem_MinJacobian"] = (float)quality.MinScaledJacobian;
            _lastMeshMetrics["Fem_JacobianP01"] = (float)quality.JacobianP01;
            _lastMeshMetrics["Fem_SliverFraction"] = (float)quality.SliverFraction;
            _lastMeshMetrics["Fem_MeshAttempts"] = meta.MeshAttempts;
            _lastMeshMetrics["Fem_TargetElementSizeMm"] = (float)sizing.TargetMm;
            _lastMeshMetrics["Fem_CharacteristicLengthMm"] = (float)sizing.CharacteristicLengthMm;
            _lastMeshMetrics["Fem_MinWallThicknessMm"] = (float)sizing.MinWallThicknessMm;
            _lastMeshMetrics["Fem_ElementsThroughThickness"] = (float)(sizing.MinWallThicknessMm / sizing.TargetMm);
            _lastMeshMetrics["Fem_UsedResampleFallback"] = usedResample ? 1f : 0f;
            _lastMeshMetrics["Fem_UsedSurfaceRemesh"] = meta.UsedSurfaceRemesh ? 1f : 0f;
            _lastMeshMetrics["Fem_SurfaceRemeshMaxDevMm"] = (float)meta.SurfaceRemeshMaxDevMm;
            _lastMeshMetrics["Fem_LocalThicknessSizing"] = meta.LocalThicknessSizing ? 1f : 0f;
            _lastMeshMetrics["Fem_GlobalElementSizeMm"] = (float)meta.GlobalElementSizeMm;
            _lastMeshMetrics["Fem_LocalMinElementSizeMm"] = (float)meta.LocalMinElementSizeMm;
            _lastMeshMetrics["Fem_EstimatedElements"] = meta.EstimatedElements;
            _lastMeshMetrics["Fem_AbsoluteSizingOverride"] = sizing.Mode == "Absolute" ? 1f : 0f;
            _lastMeshMetrics["Fem_BudgetCapped"] = meta.BudgetCapped ? 1f : 0f;
            _lastMeshMetrics["Fem_BudgetScaleFactor"] = (float)meta.BudgetScaleFactor;
            _lastMeshMetrics["Fem_MaxElements"] = _maxElements;
            if (convergenceDeferred)
                _lastMeshMetrics["Fem_MeshConvergenceDeferred"] = 1f;
            else
                _lastMeshMetrics.Remove("Fem_MeshConvergenceDeferred");
            if (fineQuality != null)
                _lastMeshMetrics["Fem_ConvergenceMeshMinJacobian"] = (float)fineQuality.MinScaledJacobian;

            SimulationLog.Detail(
                $"{OutputConventions.MeshTag} FEM sizing ({sizing.Mode}): L_ref={sizing.CharacteristicLengthMm:G4} mm, t_min={sizing.MinWallThicknessMm:G4} mm, "
                + $"h={sizing.TargetMm:G4} mm (governed by {sizing.GovernedBy}{(sizing.LocalThickness ? FormattableString.Invariant($", local field up to h_global={meta.GlobalElementSizeMm:G4} mm") : "")}), "
                + $"elements={meta.ElementCount} (estimate {meta.EstimatedElements}), maxDev={meta.SurfaceRemeshMaxDevMm:G3} mm, minJac={quality.MinScaledJacobian:F3}, "
                + $"P01={quality.JacobianP01:F3}, slivers={quality.SliverFraction * 100.0:F3}%, attempts={meta.MeshAttempts}.");

            return Path.Combine(caseDir, "mesh.inp");
        }

        private static FemSizing CoarseSizing(FemSizing reference, double factor) => reference with
        {
            TargetMm = reference.TargetMm * factor,
            MinMm = reference.MinMm * factor,
            EstimatedElements = (long)Math.Ceiling(reference.EstimatedElements / Math.Pow(factor, 3))
        };

        /// <inheritdoc />
        public Func<Vector3, double> GeometrySizeAt(string primaryCaseDir, double globalScale = 1.0)
        {
            AdaptContext ctx = GetAdaptContext(primaryCaseDir);
            IReadOnlyList<StlTriangle> surface = ReadStlTriangles(Path.Combine(Path.GetFullPath(primaryCaseDir), "input_mm.stl"));
            LocalSizeFieldOptions o = LocalFieldOptions(ctx.Reference, ctx.Reference.TargetMm, ctx.Reference.MinMm, ctx.Stats.VolumeMm3, buildVolumeGrid: false);
            // WP 7.5-FEM.4: only h_global is raised (flat far field at h_coarse); curvature (N_c per circle, h_min) and
            // thickness sizes stay at the preset so holes and fillets are not coarsened.
            LocalSizeField geom = CurvatureSizeField.ComputeLocal(surface, ctx.Thickness,
                o with { GlobalMm = o.GlobalMm * Math.Max(1.0, globalScale) });
            return geom.SizeAt;
        }

        /// <inheritdoc />
        public double ReferenceMinSizeMm(string primaryCaseDir) => GetAdaptContext(primaryCaseDir).Reference.MinMm;

        /// <inheritdoc />
        public double ReferenceGlobalSizeMm(string primaryCaseDir) => GetAdaptContext(primaryCaseDir).Reference.GlobalMm;

        private AdaptContext GetAdaptContext(string primaryCaseDir)
            => _adaptContexts.TryGetValue(Path.GetFullPath(primaryCaseDir), out AdaptContext? ctx)
                ? ctx
                : throw new MeshGenerationException(
                    $"FEM adaptation: no Pass 1 mesh context for '{primaryCaseDir}' (GenerateMesh with Adaptation.Enabled must run first).",
                    "FemAdaptationNoContext");

        /// <inheritdoc />
        public string GenerateAdaptedMesh(string primaryCaseDir, int pass, AdaptedSizeField field)
        {
            ArgumentNullException.ThrowIfNull(field);
            AdaptContext ctx = GetAdaptContext(primaryCaseDir);
            string caseDir = Path.GetFullPath(primaryCaseDir);
            string dir = Path.Combine(caseDir, FormattableString.Invariant($"amr{pass}"));
            Directory.CreateDirectory(dir);
            string staleCopy = Path.Combine(dir, "input_mm.stl");
            if (File.Exists(staleCopy)) File.Delete(staleCopy);
            _maxElements = ctx.MaxElements;

            // Element budget: scale the whole adapted field up until its estimate fits (ScaleToFit) or reject (Fail).
            double limit = BudgetFillFraction * ctx.MaxElements;
            bool capped = false;
            if (field.EstimatedElements > limit)
            {
                if (_options.ElementBudgetPolicy == ElementBudgetPolicy.Fail)
                {
                    throw new MeshGenerationException(FormattableString.Invariant(
                        $"FEM-AMR pass {pass}: adapted field needs ~{field.EstimatedElements:N0} elements, above MaxElements={ctx.MaxElements:N0} (ElementBudgetPolicy Fail)."),
                        "FemTooManyElements");
                }
                field = field.Scaled(Math.Cbrt(field.EstimatedElements / limit));
                capped = true;
            }

            string scaledStl = Path.Combine(caseDir, "input_mm.stl");
            for (int retries = 0; ; retries++)
            {
                FemSizing sizing = ctx.Reference with
                {
                    TargetMm = ctx.Reference.TargetMm * field.Scale,
                    MinMm = field.MinMm,
                    EstimatedElements = field.EstimatedElements
                };
                try
                {
                    (FemMeshMeta meta, FemMeshQuality quality, _) = BuildCase(ctx.Request, dir, scaledStl, ctx.Order, sizing, ctx.Stats, field);
                    meta.AdaptationEnabled = true;
                    meta.AmrPass = pass;
                    meta.AmrCoarseScaleFactor = _options.Adaptation.CoarseScaleFactor;
                    meta.AmrReferenceTargetMm = ctx.Reference.TargetMm;
                    meta.LocalMinElementSizeMm = field.MinMm;
                    meta.BudgetScaleFactor = field.Scale;
                    meta.BudgetCapped = capped;
                    meta.MaxElements = ctx.MaxElements;
                    meta.MaxElementsSource = EffectiveMaxElementsSource;
                    File.WriteAllText(Path.Combine(dir, "mesh_meta.json"), JsonSerializer.Serialize(meta, MetaJsonOptions));
                    SimulationLog.Detail(FormattableString.Invariant(
                        $"{OutputConventions.MeshTag} FEM-AMR pass {pass}: adapted mesh {meta.ElementCount:N0} elements (estimate {field.EstimatedElements:N0}), ")
                        + FormattableString.Invariant($"h in [{field.MinMm:G4}, {field.MaxMm:G4}] mm, minJac={quality.MinScaledJacobian:F3}."));
                    return Path.Combine(dir, "mesh.inp");
                }
                catch (ElementBudgetOverflowException overflow)
                {
                    if (_options.ElementBudgetPolicy == ElementBudgetPolicy.Fail || retries >= MaxBudgetRetries)
                        throw new MeshGenerationException(overflow.Message, "FemTooManyElements");
                    field = field.Scaled(Math.Cbrt(overflow.ElementCount / limit));
                    capped = true;
                }
            }
        }

        private static FemSizing ConvergenceSizing(FemSizing primary, long estimatedElements) => primary with
        {
            TargetMm = primary.TargetMm / ConvergenceRefinementRatio,
            MinMm = primary.MinMm / ConvergenceRefinementRatio,
            EstimatedElements = estimatedElements
        };

        /// <summary>Applies <see cref="FemOptions.ElementBudgetPolicy"/> to the estimated element counts before Gmsh runs.</summary>
        private FemBudgetSizing PlanElementBudget(FemSizing sizing, SurfaceGeometryStats stats)
        {
            // Every size of the (local) field scales with h, so the h/1.5 mesh has 1.5³ times the estimated elements.
            double fineEstimate = sizing.EstimatedElements * Math.Pow(ConvergenceRefinementRatio, 3);
            FemSizing fine = ConvergenceSizing(sizing, fineEstimate >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(fineEstimate));
            if (_options.ElementBudgetPolicy == ElementBudgetPolicy.Fail)
            {
                EnsureElementBudget(sizing, stats, "primary");
                if (_options.MeshConvergenceCheck)
                    EnsureElementBudget(fine, stats, "mesh-convergence (h/1.5)");
                return new FemBudgetSizing(sizing, _options.MeshConvergenceCheck ? fine : null, ConvergenceSkipped: false);
            }

            FemBudgetSizing plan = ResolveBudgetScaledSizing(
                sizing, sizing.EstimatedElements, fine.EstimatedElements, _options.MeshConvergenceCheck, _maxElements);
            LogBudgetScaling(sizing, previous: null, plan);
            return plan;
        }

        /// <summary>
        /// <see cref="ElementBudgetPolicy.ScaleToFit"/>: the finest sizing whose meshes fit <paramref name="maxElements"/>,
        /// h_fit = h · (N / (0.9 · N_max))^(1/3).
        /// <list type="number">
        /// <item>With a convergence check, h is scaled so that the h/1.5 mesh fits and the check is kept.</item>
        /// <item>If that h would exceed t_min, only the primary mesh is fitted and the check is dropped.</item>
        /// <item>If the primary h would exceed t_min as well (less than one element through the wall): <c>FemTooManyElements</c>.</item>
        /// </list>
        /// Sizings that fit the budget are returned unchanged.
        /// </summary>
        /// <param name="sizing">Current sizing of the primary mesh.</param>
        /// <param name="primaryElements">Estimated or measured element count of the primary mesh at <paramref name="sizing"/>.</param>
        /// <param name="convergenceElements">Estimated or measured element count of the h/1.5 mesh.</param>
        /// <param name="convergenceCheck">Whether the h/1.5 mesh is requested.</param>
        /// <param name="maxElements">Element budget per mesh.</param>
        internal static FemBudgetSizing ResolveBudgetScaledSizing(
            FemSizing sizing,
            double primaryElements,
            double convergenceElements,
            bool convergenceCheck,
            int maxElements)
        {
            double tMin = sizing.MinWallThicknessMm;

            double Fit(double elements) => elements > maxElements
                ? sizing.TargetMm * Math.Pow(elements / (BudgetFillFraction * maxElements), 1.0 / 3.0)
                : sizing.TargetMm;

            bool Allowed(double h) => h > 0.0 && double.IsFinite(h) && (tMin <= 0.0 || h <= tMin);

            FemBudgetSizing Build(double h, bool keepConvergence)
            {
                double f = h / sizing.TargetMm;
                FemSizing primary = f == 1.0
                    ? sizing
                    : sizing with
                    {
                        TargetMm = h,
                        MinMm = sizing.MinMm * f,
                        GovernedBy = "element budget",
                        EstimatedElements = (long)Math.Ceiling(primaryElements / (f * f * f))
                    };
                return new FemBudgetSizing(
                    primary,
                    keepConvergence ? ConvergenceSizing(primary, (long)Math.Ceiling(convergenceElements / (f * f * f))) : null,
                    ConvergenceSkipped: convergenceCheck && !keepConvergence);
            }

            if (primaryElements <= maxElements && (!convergenceCheck || convergenceElements <= maxElements))
                return Build(sizing.TargetMm, keepConvergence: convergenceCheck);

            if (convergenceCheck)
            {
                double hConvergence = Fit(convergenceElements);
                if (Allowed(hConvergence))
                    return Build(hConvergence, keepConvergence: true);
            }

            double hFit = Fit(primaryElements);
            if (Allowed(hFit))
                return Build(hFit, keepConvergence: false);

            throw new MeshGenerationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"FEM mesh with ~{(convergenceCheck ? convergenceElements : primaryElements):N0} elements cannot be scaled to MaxElements={maxElements:N0}: the target size h={hFit:G4} mm (preset {sizing.TargetMm:G4} mm) would exceed t_min={tMin:G4} mm, ")
                + "i.e. less than one element through the minimum wall thickness. "
                + "Thin-walled shell structures (e.g. wings, large panels) need shell elements (CalculiX S6/S8R), which are not supported yet.",
                "FemTooManyElements");
        }

        /// <summary>New budget sizing from the measured element count of a real mesh that exceeded the budget.</summary>
        /// <param name="plan">Sizing that was meshed.</param>
        /// <param name="primaryElements">Element count of the primary mesh, or null when the primary mesh itself overflowed.</param>
        /// <param name="overflow">The mesh that exceeded the budget.</param>
        private FemBudgetSizing RescaleToMeasuredCount(FemBudgetSizing plan, int? primaryElements, ElementBudgetOverflowException overflow)
        {
            double plannedH = primaryElements == null ? plan.Primary.TargetMm : plan.Primary.TargetMm / ConvergenceRefinementRatio;
            // Count at the planned size (differs from the measured one only when the 0.7 h repair rung overflowed)
            double measured = overflow.ElementCount * Math.Pow(overflow.TargetMm / plannedH, 3);
            return ResolveBudgetScaledSizing(
                plan.Primary,
                primaryElements ?? measured,
                primaryElements == null ? measured * Math.Pow(ConvergenceRefinementRatio, 3) : measured,
                plan.Convergence != null,
                _maxElements);
        }

        private void LogBudgetScaling(FemSizing preset, FemBudgetSizing? previous, FemBudgetSizing plan)
        {
            if (plan.Primary.TargetMm != (previous?.Primary ?? preset).TargetMm)
            {
                SimulationLog.Warning(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{OutputConventions.MeshTag} Scaled FEM target size h = {preset.TargetMm:F3} -> {plan.Primary.TargetMm:F3} mm to fit MaxElements = {_maxElements} (Fem_BudgetCapped = 1). ")
                    + "Note: for multi-variant optimization loops, use consistent run-level sizing so candidates share discretization fidelity.");
            }

            if (plan.ConvergenceSkipped)
            {
                SimulationLog.Warning(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{OutputConventions.MeshTag} FEM mesh-convergence check skipped: the h/1.5 mesh does not fit MaxElements = {_maxElements} with at least one primary element through t_min = {plan.Primary.MinWallThicknessMm:G4} mm ")
                    + "(Fem_BudgetCapped = 1, no Fem_MeshConverged): the result is graded Exploration.");
            }
        }

        /// <summary>A real Gmsh mesh exceeded <see cref="FemOptions.MaxElements"/>; never leaves <see cref="GenerateMesh"/>.</summary>
        private sealed class ElementBudgetOverflowException : Exception
        {
            public ElementBudgetOverflowException(string message, int elementCount, double targetMm) : base(message)
            {
                ElementCount = elementCount;
                TargetMm = targetMm;
            }

            public int ElementCount { get; }

            /// <summary>Target element size of the mesh that overflowed.</summary>
            public double TargetMm { get; }
        }

        private void EnsureElementBudget(FemSizing sizing, SurfaceGeometryStats stats, string label)
        {
            if (sizing.EstimatedElements <= _maxElements)
                return;

            double ratio = sizing.CharacteristicLengthMm > 0 ? sizing.MinWallThicknessMm / sizing.CharacteristicLengthMm : 1.0;
            string shellHint = ratio < 0.02
                ? " The geometry is thin-walled (t_min/L_ref = " + ratio.ToString("G3", CultureInfo.InvariantCulture)
                  + "): thin-walled shell structures (e.g. wings, large panels) need shell elements (CalculiX S6/S8R), which are not supported yet."
                : " Reduce the part size or ElementsPerCharacteristicLength / ElementsThroughThickness only for exploration runs.";
            throw new MeshGenerationException(
                $"FEM {label} mesh would need ~{sizing.EstimatedElements:N0} elements (V={stats.VolumeMm3:G4} mm³, h={sizing.TargetMm:G4} mm "
                + $"for {_options.ElementsThroughThickness:G3} elements through t_min={sizing.MinWallThicknessMm:G4} mm), above MaxElements={_maxElements:N0}."
                + shellHint,
                "FemTooManyElements");
        }

        internal static bool ShouldPreRemeshSurface(int facetCount, double surfaceAreaMm2, double targetElementSizeMm)
            => facetCount > 100_000
               && surfaceAreaMm2 > 0.0
               && targetElementSizeMm > 0.0
               && facetCount > 4.0 * surfaceAreaMm2 / (0.433 * targetElementSizeMm * targetElementSizeMm);

        /// <summary>Per-process cache: Gmsh executable path -> whether it was built with Netgen (ISO4401 bug #14).</summary>
        private static readonly ConcurrentDictionary<string, bool> NetgenSupportCache = new(StringComparer.Ordinal);

        /// <summary>
        /// Tiny Gmsh model (one tetrahedron of edge 1, h = 0.5) used to probe for <c>-optimize_netgen</c> support in well
        /// under a second, instead of discovering a Netgen-less build only after a full (possibly 17 min) volume mesh.
        /// </summary>
        internal const string NetgenProbeGeo =
            "Point(1) = {0, 0, 0, 0.5};\nPoint(2) = {1, 0, 0, 0.5};\nPoint(3) = {0, 1, 0, 0.5};\nPoint(4) = {0, 0, 1, 0.5};\n"
            + "Line(1) = {1, 2};\nLine(2) = {2, 3};\nLine(3) = {3, 1};\nLine(4) = {1, 4};\nLine(5) = {2, 4};\nLine(6) = {3, 4};\n"
            + "Curve Loop(1) = {1, 2, 3};\nPlane Surface(1) = {1};\n"
            + "Curve Loop(2) = {1, 5, -4};\nPlane Surface(2) = {2};\n"
            + "Curve Loop(3) = {2, 6, -5};\nPlane Surface(3) = {3};\n"
            + "Curve Loop(4) = {3, 4, -6};\nPlane Surface(4) = {4};\n"
            + "Surface Loop(1) = {1, 2, 3, 4};\nVolume(1) = {1};\n"
            + "Mesh.OptimizeNetgen = 1;\n";

        /// <summary>
        /// Whether <paramref name="gmshExe"/> supports Netgen optimization, probed once per executable path and process.
        /// Only definitive answers are cached; an inconclusive probe (Gmsh missing, timeout, unrelated error) returns true,
        /// so the reactive "Netgen not compiled" fallback in <see cref="RunGmshVolumeMeshing"/> still applies.
        /// </summary>
        internal static bool IsNetgenSupported(string gmshExe, IFemCommandRunner runner)
        {
            if (NetgenSupportCache.TryGetValue(gmshExe, out bool cached))
                return cached;

            bool? probed = ProbeNetgenSupport(gmshExe, runner);
            if (probed is not bool supported)
                return true;

            supported = NetgenSupportCache.GetOrAdd(gmshExe, supported);
            if (!supported)
            {
                SimulationLog.Detail(
                    $"{OutputConventions.MeshTag} Gmsh '{gmshExe}' has no Netgen (probe); using Gmsh's built-in -optimize instead of -optimize_netgen.");
            }
            return supported;
        }

        /// <summary>Clears the per-process Netgen probe cache (tests only).</summary>
        internal static void ResetNetgenSupportCache() => NetgenSupportCache.Clear();

        /// <summary>Runs the mini-model probe; true/false when definitive, null when inconclusive.</summary>
        internal static bool? ProbeNetgenSupport(string gmshExe, IFemCommandRunner runner)
        {
            string dir = Path.Combine(Path.GetTempPath(), "fluidforge_netgen_probe_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "probe.geo"), NetgenProbeGeo);
                FemCommandResult res = runner.Run(gmshExe, "\"probe.geo\" -3 -optimize_netgen -format msh2 -o \"probe.msh\"", dir, null, 30);
                if (IsNetgenUnavailable(res))
                    return false;
                if (res.ExitCode == 0 && !res.TimedOut)
                    return true;
                return null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        /// <summary>
        /// Meshes one case directory with the WP2 retry ladder:
        /// (a) preset settings -> (b) other 3D algorithm, OptimizeThreshold 0.3, smoothing -> (c) 0.7 × h -> fail.
        /// Only invalid elements (non-positive volume / Gauss-point Jacobian or scaled Jacobian below the validity bound)
        /// trigger a retry; slivers above the bound are reported as distribution metrics.
        /// </summary>
        private (FemMeshMeta Meta, FemMeshQuality Quality, bool UsedResample) BuildCase(
            MeshRequest request, string caseDir, string scaledStlPath, int order, FemSizing sizing, SurfaceGeometryStats stats,
            AdaptedSizeField? adapted = null)
        {
            var attempts = new List<GmshAttempt>
            {
                new("a", sizing.TargetMm, sizing.MinMm, SwapAlgorithm: false, OptimizeThreshold: 0.5, Smoothing: 0),
                new("b", sizing.TargetMm, sizing.MinMm, SwapAlgorithm: true, OptimizeThreshold: 0.3, Smoothing: 5),
            };
            // (c) 0.7 h only when its estimate (every size of the local field scales with h) still fits the budget
            double refinedH = 0.7 * sizing.TargetMm;
            if (sizing.EstimatedElements / (0.7 * 0.7 * 0.7) <= _maxElements)
                attempts.Add(new("c", refinedH, Math.Min(sizing.MinMm, refinedH), SwapAlgorithm: true, OptimizeThreshold: 0.3, Smoothing: 5));

            // WP 7.5-FEM.3B: combined local size field on the manufacturing STL (thickness + curvature + gradation); it sets
            // the adaptive target edge 0.8 h(x) of the calculation surface.
            IReadOnlyList<StlTriangle> surface = ReadStlTriangles(scaledStlPath);
            LocalSizeField inputField = CurvatureSizeField.ComputeLocal(surface, _thickness,
                LocalFieldOptions(sizing, sizing.TargetMm, sizing.MinMm, stats.VolumeMm3, buildVolumeGrid: false));
            Func<Vector3, double> edgeTargetAt = adapted != null ? p => 0.8 * adapted.SizeAt(p) : p => 0.8 * inputField.SizeAt(p);

            // Pre-Gmsh deterministic, locally adaptive surface remeshing for heavily over-tessellated STLs (e.g. PicoGK
            // marching cubes). Only the calculation copy is simplified; the manufacturing STL is never changed.
            string activeStlPath = scaledStlPath;
            bool preRemeshed = false;
            double preRemeshMaxDevMm = 0.0;
            if (ShouldPreRemeshSurface(surface.Count, stats.SurfaceAreaMm2, inputField.EffectiveSurfaceSizeMm))
            {
                string remeshedPath = Path.Combine(caseDir, "surface_remeshed.stl");
                SurfaceRemeshResult remesh = StlSurfaceRemesher.RemeshAdaptive(surface, remeshedPath, edgeTargetAt, maxErrorRatio: 0.25);
                if (remesh.Succeeded)
                {
                    activeStlPath = remesh.OutputStlPath;
                    surface = ReadStlTriangles(activeStlPath);
                    preRemeshed = true;
                    preRemeshMaxDevMm = remesh.MaxDeviationMm;
                    SimulationLog.Detail(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{OutputConventions.MeshTag} Pre-Gmsh adaptive surface remesh: {remesh.OriginalFacets:N0} -> {remesh.RemeshedFacets:N0} facets "
                            + $"(targetEdge={0.8 * inputField.MinSizeMm:G4}..{0.8 * inputField.GlobalMm:G4} mm, volErr={remesh.VolumeRelError * 100.0:F3}%, "
                            + $"maxDev={remesh.MaxDeviationMm:F3} mm = Fem_SurfaceRemeshMaxDevMm)."));
                }
                else
                {
                    SimulationLog.Warning(
                        $"{OutputConventions.MeshTag} Pre-Gmsh surface remesh skipped ({remesh.FailureReason}); continuing with original STL.");
                }
            }

            // Combined local size field on the active surface (Gmsh's discrete-curvature sizing is unreliable on STL input).
            // Active on every STL, remeshed or not: the adaptive remesh already sized the surface facets to h(x), so the
            // background field and the fixed Direct Surface Loop facets agree.
            var attemptFieldMin = new double[attempts.Count];
            for (int i = 0; i < attempts.Count && adapted != null; i++)
            {
                // WP 7.5-FEM.4 Stage A: adapted ZZ field (surface view + volume grid, combined by a Gmsh Min field)
                double ratio = attempts[i].TargetMm / sizing.TargetMm;
                AdaptedSizeField af = ratio == 1.0 ? adapted : adapted.Scaled(ratio);
                // 3D SS(...) view over the Pass-1 tetrahedra: exact in volume and on the surface, no Structured grid
                string posName = $"adapt_size_field_{attempts[i].Label}.pos";
                af.Write(Path.Combine(caseDir, posName), null, surface);
                // CharacteristicLengthMin/Max = field bounds (h_min .. h_global at h_coarse)
                attempts[i] = attempts[i] with { MinMm = af.MinMm, MaxMm = af.MaxMm, SizeFieldPos = posName, SizeGridFile = null };
                attemptFieldMin[i] = af.MinMm;
            }
            for (int i = 0; i < attempts.Count && adapted == null; i++)
            {
                LocalSizeField field = CurvatureSizeField.ComputeLocal(surface, _thickness,
                    LocalFieldOptions(sizing, attempts[i].TargetMm, attempts[i].MinMm, stats.VolumeMm3, buildVolumeGrid: true));
                attempts[i] = attempts[i] with { MaxMm = field.GlobalMm };
                attemptFieldMin[i] = field.MinSizeMm;
                if (!field.IsRefined) continue;
                string posName = $"size_field_{attempts[i].Label}.pos";
                CurvatureSizeField.WritePos(Path.Combine(caseDir, posName), surface, field.Surface);
                string? gridName = null;
                if (field.Volume is { HasRefinement: true } grid)
                {
                    gridName = $"size_grid_{attempts[i].Label}.dat";
                    grid.WriteStructured(Path.Combine(caseDir, gridName));
                }
                attempts[i] = attempts[i] with { SizeFieldPos = posName, SizeGridFile = gridName };
            }

            string mshPath = Path.Combine(caseDir, "mesh.msh");
            var failures = new List<string>();
            for (int i = 0; i < attempts.Count; i++)
            {
                GmshAttempt attempt = attempts[i];
                bool usedResample;
                bool fallbackRemeshed;
                double fallbackRemeshMaxDevMm;
                try
                {
                    (usedResample, fallbackRemeshed, fallbackRemeshMaxDevMm) = RunGmshVolumeMeshing(
                        request, caseDir, activeStlPath, mshPath, order, attempt, surface.Count, preRemeshed,
                        attempt.TargetMm == sizing.TargetMm ? edgeTargetAt : p => attempt.TargetMm / sizing.TargetMm * edgeTargetAt(p));
                }
                catch (MeshGenerationException ex) when (i < attempts.Count - 1 && ex.ReasonCode != "FemGmshTimeout")
                {
                    failures.Add($"attempt {attempt.Label}: {ex.ReasonCode}");
                    continue;
                }

                (Dictionary<int, FemNode> nodes, List<FemTetElement> elements) = ParseMsh2(mshPath);
                if (elements.Count > _maxElements)
                {
                    throw new ElementBudgetOverflowException(
                        $"FEM mesh has {elements.Count:N0} elements (curvature refinement included), above MaxElements={_maxElements:N0}. "
                        + "The geometry has more fine features than the element budget allows; simplify small features or use an exploration preset.",
                        elements.Count, attempt.TargetMm);
                }
                FemMeshQuality quality = EvaluateAndRepair(nodes, elements, _options.MinJacobianThreshold);
                if (quality.InvalidElementCount > 0)
                {
                    failures.Add($"attempt {attempt.Label} (h={attempt.TargetMm:G4} mm): {quality.InvalidElementCount} invalid element(s), "
                        + $"worst #{quality.FirstInvalidElementId} ({quality.FirstInvalidReason})");
                    SimulationLog.Warning($"{OutputConventions.MeshTag} FEM mesh {failures[^1]} -> retrying.");
                    continue;
                }

                if (quality.SliverFraction > SliverWarningFraction)
                {
                    SimulationLog.Warning(
                        $"{OutputConventions.MeshTag} FEM mesh has {quality.SliverFraction * 100.0:F2}% slivers (scaled Jacobian < {SliverJacobian}); "
                        + "elements are valid, results are kept, but check Fem_JacobianP01.");
                }

                FemMeshMeta meta = WriteCase(request, caseDir, nodes, elements, order, sizing with { TargetMm = attempt.TargetMm }, quality);
                meta.MeshAttempts = i + 1;
                meta.UsedSurfaceRemesh = preRemeshed || fallbackRemeshed;
                meta.SurfaceRemeshMaxDevMm = fallbackRemeshed ? fallbackRemeshMaxDevMm : preRemeshMaxDevMm;
                meta.CurvatureElementsPerCircleUsed = Math.Max(0, _options.CurvatureElementsPerCircle);
                meta.LocalThicknessSizing = sizing.LocalThickness;
                meta.GlobalElementSizeMm = attempt.EffectiveMaxMm;
                meta.LocalMinElementSizeMm = attemptFieldMin[i];
                meta.EstimatedElements = (long)Math.Ceiling(sizing.EstimatedElements * Math.Pow(sizing.TargetMm / attempt.TargetMm, 3));
                return (meta, quality, usedResample);
            }

            throw new MeshGenerationException(
                $"FEM mesh could not be made valid after {attempts.Count} attempts (retry ladder: algorithm swap + optimization, 0.7 × h refinement): "
                + string.Join("; ", failures) + ".",
                "FemInvertedElement");
        }

        private FemMeshMeta WriteCase(
            MeshRequest request,
            string caseDir,
            Dictionary<int, FemNode> nodes,
            List<FemTetElement> elements,
            int order,
            FemSizing sizing,
            FemMeshQuality quality)
        {
            double bboxDiagMm = ComputeBBoxDiagonal(nodes.Values);

            // Exterior boundary faces (with CalculiX S1..S4 labels, mid-edge nodes and outward normals)
            List<FemSurfaceFace> boundaryFaces = ExtractBoundaryFaces(nodes, elements);
            HashSet<int> surfaceNodeIds = CollectSurfaceNodeIds(boundaryFaces);

            IReadOnlyList<BoundaryZoneSpec> zones = request.Geometry?.BoundaryZones ?? (IReadOnlyList<BoundaryZoneSpec>)Array.Empty<BoundaryZoneSpec>();
            var zoneNodes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var zoneFaces = new Dictionary<string, List<FemSurfaceFace>>(StringComparer.OrdinalIgnoreCase);
            var zoneForceWeights = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
            var zoneAreas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var zoneFaceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var zoneAreaVectors = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            var excludeNodes = new HashSet<int>();

            var referencedZones = new HashSet<string>(
                _options.AllBoundaryConditions()
                    .Where(bc => !string.IsNullOrWhiteSpace(bc.Zone))
                    .Select(bc => bc.Zone.Trim()),
                StringComparer.OrdinalIgnoreCase);

            foreach (BoundaryZoneSpec zone in zones)
            {
                if (string.IsNullOrWhiteSpace(zone.Name))
                    continue;

                // Skip unreferenced zones (e.g. heavy PatchStl NonDesign zones used only by topology optimization)
                if (zone.Role != BoundaryZoneRole.ExcludeFromStressEval
                    && referencedZones.Count > 0
                    && !referencedZones.Contains(zone.Name.Trim()))
                {
                    continue;
                }

                IReadOnlyList<StlTriangle>? patchTris = null;
                FemZoneMatcher.PatchStlIndex? patchIndex = null;
                if (zone.Shape == BoundaryZoneShape.PatchStl && !string.IsNullOrWhiteSpace(zone.PatchStlPath) && File.Exists(zone.PatchStlPath))
                {
                    patchTris = ReadStlTrianglesWithUnitScale(zone.PatchStlPath, request);
                    if (patchTris.Count > 64)
                        patchIndex = new FemZoneMatcher.PatchStlIndex(patchTris, zone.LengthMm > 0f ? zone.LengthMm : 0.25f);
                }

                var matchedNodeSet = new HashSet<int>();
                foreach (int nodeId in surfaceNodeIds)
                {
                    Vector3 pt = nodes[nodeId].ToVector3();
                    bool hit = patchIndex != null
                        ? patchIndex.ContainsPoint(pt)
                        : FemZoneMatcher.ContainsPoint(zone, pt, patchTris);
                    if (hit)
                        matchedNodeSet.Add(nodeId);
                }

                var matchedFaces = new List<FemSurfaceFace>();
                foreach (FemSurfaceFace face in boundaryFaces)
                {
                    if (matchedNodeSet.Contains(face.C0)
                        && matchedNodeSet.Contains(face.C1)
                        && matchedNodeSet.Contains(face.C2))
                    {
                        matchedFaces.Add(face);
                        foreach (int mid in face.MidEdgeNodes)
                            matchedNodeSet.Add(mid);
                    }
                }

                var sortedNodes = matchedNodeSet.OrderBy(id => id).ToList();
                zoneNodes[zone.Name] = sortedNodes;
                zoneFaces[zone.Name] = matchedFaces;
                zoneFaceCounts[zone.Name] = matchedFaces.Count;
                zoneAreas[zone.Name] = matchedFaces.Sum(f => f.AreaMm2);
                zoneAreaVectors[zone.Name] = new[]
                {
                    matchedFaces.Sum(f => f.AreaMm2 * f.OutwardNormal.ElementAtOrDefault(0)),
                    matchedFaces.Sum(f => f.AreaMm2 * f.OutwardNormal.ElementAtOrDefault(1)),
                    matchedFaces.Sum(f => f.AreaMm2 * f.OutwardNormal.ElementAtOrDefault(2))
                };
                zoneForceWeights[zone.Name] = ComputeConsistentForceWeights(sortedNodes, matchedFaces, order);

                if (zone.Role == BoundaryZoneRole.ExcludeFromStressEval)
                {
                    foreach (int nid in sortedNodes)
                        excludeNodes.Add(nid);
                }
            }

            // Validate all zones referenced by the boundary conditions of any load case are non-empty
            foreach (FemBoundaryConditionSpec bc in _options.AllBoundaryConditions())
            {
                if (string.IsNullOrWhiteSpace(bc.Zone))
                    continue;

                if (!zoneNodes.TryGetValue(bc.Zone, out List<int>? matched) || matched.Count == 0)
                {
                    throw new MeshGenerationException(
                        $"Boundary zone '{bc.Zone}' referenced by FEM boundary condition ({bc.Type}) matched 0 surface nodes.",
                        "FemZoneEmpty");
                }

                bool noFaces = !zoneFaces.TryGetValue(bc.Zone, out List<FemSurfaceFace>? matchedFaces) || matchedFaces.Count == 0;
                if ((bc.Type == FemBoundaryConditionType.Pressure || bc.IsCoupling) && noFaces)
                {
                    throw new MeshGenerationException(
                        $"Boundary zone '{bc.Zone}' referenced by FEM {bc.Type} condition matched 0 boundary faces.",
                        "FemZoneEmpty");
                }
                if (bc.Type == FemBoundaryConditionType.TotalForce && noFaces)
                {
                    SimulationLog.Warning(
                        $"{OutputConventions.MeshTag} FEM TotalForce zone '{bc.Zone}' matched nodes but no complete boundary face: "
                        + "the force is spread uniformly over the matched nodes (not an area-weighted traction). Widen the zone.");
                }
            }

            // Consistent nodal area vectors and face list of Pressure zones (exact load bookkeeping + CFD pressure mapping)
            var zoneNodalAreaVectors = new Dictionary<string, Dictionary<int, double[]>>(StringComparer.OrdinalIgnoreCase);
            var zonePressureFaces = new Dictionary<string, List<FemZoneFace>>(StringComparer.OrdinalIgnoreCase);
            foreach (FemBoundaryConditionSpec bc in _options.AllBoundaryConditions())
            {
                if (bc.Type != FemBoundaryConditionType.Pressure || !zoneFaces.TryGetValue(bc.Zone, out List<FemSurfaceFace>? pf))
                    continue;
                if (!zonePressureFaces.ContainsKey(bc.Zone))
                    zonePressureFaces[bc.Zone] = pf.Select(f => new FemZoneFace(f.ElementId, f.FaceLabel)).ToList();
                var vec = new Dictionary<int, double[]>();
                foreach (FemSurfaceFace f in pf)
                {
                    if (f.OutwardNormal.Length != 3) continue;
                    int[] loaded = order == 2 && f.MidEdgeNodes.Length == 3 ? f.MidEdgeNodes : new[] { f.C0, f.C1, f.C2 };
                    double w = f.AreaMm2 / 3.0;
                    foreach (int n in loaded)
                    {
                        double[] v = vec.TryGetValue(n, out double[]? e) ? e : (vec[n] = new double[3]);
                        v[0] += w * f.OutwardNormal[0];
                        v[1] += w * f.OutwardNormal[1];
                        v[2] += w * f.OutwardNormal[2];
                    }
                }
                zoneNodalAreaVectors[bc.Zone] = vec;
            }

            // Coupling surface and centroid of Moment / RemoteForce zones
            var zoneCouplingFaces = new Dictionary<string, List<FemZoneFace>>(StringComparer.OrdinalIgnoreCase);
            var zoneCentroids = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            foreach (FemBoundaryConditionSpec bc in _options.AllBoundaryConditions())
            {
                if (!bc.IsCoupling || zoneCouplingFaces.ContainsKey(bc.Zone) || !zoneFaces.TryGetValue(bc.Zone, out List<FemSurfaceFace>? cf))
                    continue;
                zoneCouplingFaces[bc.Zone] = cf.Select(f => new FemZoneFace(f.ElementId, f.FaceLabel)).ToList();
                // The consistent area weights (sum = 1) reproduce the area centroid of planar facets exactly.
                var centroid = new double[3];
                foreach ((int id, double w) in zoneForceWeights[bc.Zone])
                {
                    centroid[0] += w * nodes[id].X;
                    centroid[1] += w * nodes[id].Y;
                    centroid[2] += w * nodes[id].Z;
                }
                zoneCentroids[bc.Zone] = centroid;
            }

            // Union of all displacement-support nodes over all load cases (for the equilibrium gate: one node is counted once)
            var supportNodes = new SortedSet<int>();
            foreach (FemBoundaryConditionSpec bc in _options.AllBoundaryConditions())
            {
                if (bc.IsSupport && zoneNodes.TryGetValue(bc.Zone, out List<int>? zn))
                {
                    foreach (int id in zn) supportNodes.Add(id);
                }
            }

            string meshInpPath = Path.Combine(caseDir, "mesh.inp");
            WriteCalculixMeshInp(meshInpPath, nodes, elements, order, zoneNodes, zoneFaces, supportNodes.ToList());

            return new FemMeshMeta
            {
                ElementOrder = order,
                NodeCount = nodes.Count,
                ElementCount = elements.Count,
                MinJacobian = quality.MinScaledJacobian,
                JacobianP01 = quality.JacobianP01,
                SliverFraction = quality.SliverFraction,
                TotalVolumeMm3 = quality.TotalVolumeMm3,
                BBoxDiagonalMm = bboxDiagMm,
                EffectiveTargetElementSizeMm = sizing.TargetMm,
                CharacteristicLengthMm = sizing.CharacteristicLengthMm,
                MinWallThicknessMm = sizing.MinWallThicknessMm,
                SizingMode = sizing.Mode,
                ZoneNodes = zoneNodes,
                ZoneForceWeights = zoneForceWeights,
                ZoneAreasMm2 = zoneAreas,
                ZoneAreaVectorsMm2 = zoneAreaVectors,
                ZoneNodalAreaVectorsMm2 = zoneNodalAreaVectors,
                ZoneFaceCounts = zoneFaceCounts,
                ExcludeFromStressEvalNodes = excludeNodes.OrderBy(id => id).ToList(),
                SupportNodeCount = supportNodes.Count,
                MaxNodeId = nodes.Keys.Max(),
                ZonePressureFaces = zonePressureFaces,
                ZoneCouplingFaces = zoneCouplingFaces,
                ZoneCentroidsMm = zoneCentroids
            };
        }

        private void PreparePhysicalMmStl(MeshRequest request, string outputStlPath)
        {
            double unitScale = GetUnitToMmScale(request.Geometry?.MeshUnit);
            double shrinkScale = request.ScaleFactor > 0f ? 1.0 / request.ScaleFactor : 1.0;
            double totalScale = unitScale * shrinkScale;

            IReadOnlyList<StlTriangle> triangles = ReadStlTriangles(request.GeometryPath);
            if (triangles.Count == 0)
            {
                File.Copy(request.GeometryPath, outputStlPath, overwrite: true);
                return;
            }

            float s = (float)totalScale;
            bool needScale = Math.Abs(totalScale - 1.0) >= 1e-6;
            List<StlTriangle> cleaned = CleanStlTriangles(triangles, needScale ? s : 1f);
            if (cleaned.Count == 0)
            {
                File.Copy(request.GeometryPath, outputStlPath, overwrite: true);
                return;
            }

            StlWriter.WriteBinary(outputStlPath, cleaned);
        }

        internal static List<StlTriangle> CleanStlTriangles(IReadOnlyList<StlTriangle> triangles, float scale)
        {
            var cleaned = new List<StlTriangle>(triangles.Count);
            var seen = new HashSet<((long, long, long), (long, long, long), (long, long, long))>();

            static (long X, long Y, long Z) Quantize(Vector3 v) => (
                (long)Math.Round(v.X * 10000.0),
                (long)Math.Round(v.Y * 10000.0),
                (long)Math.Round(v.Z * 10000.0));

            static int Cmp((long X, long Y, long Z) a, (long X, long Y, long Z) b)
            {
                int c = a.X.CompareTo(b.X);
                if (c != 0) return c;
                c = a.Y.CompareTo(b.Y);
                return c != 0 ? c : a.Z.CompareTo(b.Z);
            }

            for (int i = 0; i < triangles.Count; i++)
            {
                StlTriangle t = triangles[i];
                Vector3 a = scale == 1f ? t.A : t.A * scale;
                Vector3 b = scale == 1f ? t.B : t.B * scale;
                Vector3 c = scale == 1f ? t.C : t.C * scale;

                // Drop degenerate zero-area triangles (area < 5e-7 mm^2 => |cross|^2 < 1e-12)
                if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-12f)
                    continue;

                var qa = Quantize(a);
                var qb = Quantize(b);
                var qc = Quantize(c);
                if (qa == qb || qb == qc || qa == qc)
                    continue;

                // Canonical cyclic key for exact duplicate detection (preserves orientation, zero hash collisions)
                var key = Cmp(qa, qb) <= 0 && Cmp(qa, qc) <= 0
                    ? (qa, qb, qc)
                    : (Cmp(qb, qa) <= 0 && Cmp(qb, qc) <= 0 ? (qb, qc, qa) : (qc, qa, qb));
                if (!seen.Add(key))
                    continue;

                cleaned.Add(new StlTriangle(a, b, c));
            }

            return cleaned;
        }

        private IReadOnlyList<StlTriangle> ReadStlTrianglesWithUnitScale(string path, MeshRequest request)
        {
            IReadOnlyList<StlTriangle> tris = ReadStlTriangles(path);
            double unitScale = GetUnitToMmScale(request.Geometry?.MeshUnit);
            double shrinkScale = request.ScaleFactor > 0f ? 1.0 / request.ScaleFactor : 1.0;
            float s = (float)(unitScale * shrinkScale);
            if (Math.Abs(s - 1f) < 1e-6f)
                return tris;

            var scaled = new StlTriangle[tris.Count];
            for (int i = 0; i < tris.Count; i++)
                scaled[i] = new StlTriangle(tris[i].A * s, tris[i].B * s, tris[i].C * s);
            return scaled;
        }

        private static IReadOnlyList<StlTriangle> ReadStlTriangles(string path)
        {
            IReadOnlyList<StlTriangle> binary = StlWriter.ReadTriangles(path);
            if (binary.Count > 0)
                return binary;

            // Fallback: simple ASCII STL reader
            var ascii = new List<StlTriangle>();
            var verts = new List<Vector3>(3);
            foreach (string rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    verts.Add(new Vector3(x, y, z));
                    if (verts.Count == 3)
                    {
                        ascii.Add(new StlTriangle(verts[0], verts[1], verts[2]));
                        verts.Clear();
                    }
                }
            }
            return ascii;
        }

        private static double GetUnitToMmScale(string? meshUnit)
        {
            if (string.IsNullOrWhiteSpace(meshUnit))
                return 1.0;

            return meshUnit.Trim().ToLowerInvariant() switch
            {
                "m" or "meter" or "meters" => 1000.0,
                "cm" => 10.0,
                "in" or "inch" or "inches" => 25.4,
                _ => 1.0
            };
        }

        private (bool UsedResample, bool FallbackRemeshed, double FallbackRemeshMaxDevMm) RunGmshVolumeMeshing(
            MeshRequest request,
            string caseDir,
            string stlPath,
            string mshPath,
            int order,
            GmshAttempt attempt,
            int facetCount,
            bool alreadyRemeshed,
            Func<Vector3, double>? edgeTargetAt = null)
        {
            string gmshExe = !string.IsNullOrWhiteSpace(_options.GmshPath)
                ? _options.GmshPath
                : (string.IsNullOrWhiteSpace(request.Config.GmshPath) ? "gmsh" : request.Config.GmshPath);

            int threads = Math.Max(1, _options.Threads > 0 ? _options.Threads : request.Config.GmshCores);
            var env = new Dictionary<string, string>
            {
                ["OMP_NUM_THREADS"] = threads.ToString(CultureInfo.InvariantCulture)
            };

            // WP 7.5-FEM.1: relative to the case directory, so the convergence mesh (refined/) can reference the parent
            // case's input_mm.stl ("../input_mm.stl") instead of a duplicate copy.
            string stlFileName = Path.GetRelativePath(caseDir, stlPath).Replace('\\', '/');
            string mshFileName = Path.GetFileName(mshPath);

            // ISO4401 bug #14: probe Netgen support once per Gmsh path (cached per process) before the first real run.
            // Only with the real process runner; injected test runners keep the reactive fallback below.
            if (_options.OptimizeNetgen && !_netgenUnavailable && _runner is ProcessFemCommandRunner
                && !IsNetgenSupported(gmshExe, _runner))
            {
                _netgenUnavailable = true;
            }

            bool useNetgen = _options.OptimizeNetgen && !_netgenUnavailable;
            bool skipClassify = (_options.SecondOrderLinear && _options.CurvatureElementsPerCircle <= 0)
                                || (alreadyRemeshed && facetCount > 5_000);
            FemCommandResult lastRes = default!;
            if (!skipClassify)
            {
                lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: true, useNetgen: useNetgen, logName: "gmsh.log");
                if (IsGmshSuccess(lastRes, mshPath))
                    return (false, false, 0.0);

                // Some distro Gmsh builds (e.g., Ubuntu apt) omit Netgen: fall back to Gmsh's built-in optimizer
                if (useNetgen && IsNetgenUnavailable(lastRes))
                {
                    _netgenUnavailable = true;
                    useNetgen = false;
                    lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: true, useNetgen: false, logName: "gmsh_nonetgen.log");
                    if (IsGmshSuccess(lastRes, mshPath))
                        return (false, false, 0.0);
                }
            }

            // Fallback: Direct Surface Loop without ClassifySurfaces/CreateGeometry
            lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: false, useNetgen: useNetgen, logName: "gmsh_fallback.log");
            if (IsGmshSuccess(lastRes, mshPath))
                return (false, false, 0.0);

            if (useNetgen && IsNetgenUnavailable(lastRes))
            {
                _netgenUnavailable = true;
                lastRes = TryRunGmsh(gmshExe, caseDir, stlFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_fallback_nonetgen.log");
                if (IsGmshSuccess(lastRes, mshPath))
                    return (false, false, 0.0);
            }

            // Fallback before voxel resampling: deterministic QEM surface remeshing on high-resolution STLs
            if (!alreadyRemeshed && facetCount > 5_000)
            {
                string remeshedFileName = "surface_remeshed.stl";
                string remeshedPath = Path.Combine(caseDir, remeshedFileName);
                double targetEdgeMm = 0.8 * attempt.TargetMm;
                SurfaceRemeshResult remesh = edgeTargetAt != null
                    ? StlSurfaceRemesher.RemeshAdaptive(ReadStlTriangles(stlPath), remeshedPath, edgeTargetAt, maxErrorRatio: 0.25)
                    : StlSurfaceRemesher.Remesh(stlPath, remeshedPath, targetEdgeMm, 0.25 * attempt.TargetMm);
                if (remesh.Succeeded)
                {
                    SimulationLog.Detail(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{OutputConventions.MeshTag} Gmsh fallback surface remesh ({(edgeTargetAt != null ? "adaptive 0.8 h(x)" : $"targetEdge={targetEdgeMm:G4} mm")}): "
                            + $"{remesh.OriginalFacets:N0} -> {remesh.RemeshedFacets:N0} facets "
                            + $"(volErr={remesh.VolumeRelError * 100.0:F3}%, maxDev={remesh.MaxDeviationMm:F3} mm)."));
                    lastRes = TryRunGmsh(gmshExe, caseDir, remeshedFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_remeshed_fallback.log");
                    if (IsGmshSuccess(lastRes, mshPath))
                        return (false, true, remesh.MaxDeviationMm);
                }
            }

            // Fallback for dense voxel/marching-cubes STLs with touching pinch edges or overlapping facets:
            // (1) Laplacian pre-melting + HC smoothing to separate zero-distance voxel pinches;
            // (2) If still self-intersecting, cavity-preserving Z-ray-parity voxel resampling with hard ±5% volume gate.
            if (IsOverlappingFacetFailure(lastRes))
            {
                string repairedFileName = "input_mm_repaired.stl";
                string repairedPath = Path.Combine(caseDir, repairedFileName);
                try
                {
                    StlSmoother.SmoothStl(stlPath, repairedPath, iterations: 2, preMeltingSteps: 2);
                    List<StlTriangle> cleanedRepaired = CleanStlTriangles(ReadStlTriangles(repairedPath), 1f);
                    if (cleanedRepaired.Count >= 4)
                    {
                        StlWriter.WriteBinary(repairedPath, cleanedRepaired);
                        lastRes = TryRunGmsh(gmshExe, caseDir, repairedFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_repaired.log");
                        if (IsGmshSuccess(lastRes, mshPath))
                            return (false, false, 0.0);
                    }
                }
                catch
                {
                    // Fall through to cavity-preserving voxel-resample fallback
                }

                if (IsOverlappingFacetFailure(lastRes))
                {
                    string resampledFileName = "input_mm_resampled.stl";
                    string resampledPath = Path.Combine(caseDir, resampledFileName);
                    // Relative to the element size (scale-independent): 0.8 h first to avoid tet explosion, then 0.4 h, 0.3 h, 0.2 h
                    double[] candidatePitches = new[] { 0.8, 0.4, 0.3, 0.2 }.Select(f => f * attempt.TargetMm).ToArray();

                    foreach (double pitchMm in candidatePitches)
                    {
                        if (TryVoxelResampleStl(request, stlPath, resampledPath, pitchMm, caseDir, out double origVolMm3, out double newVolMm3, out double relErr))
                        {
                            SimulationLog.Warning(
                                $"{OutputConventions.MeshTag} Gmsh FEM used cavity-preserving ray-parity resample fallback " +
                                $"(pitch={pitchMm:F2} mm, V_orig={origVolMm3:F1} mm³, V_new={newVolMm3:F1} mm³, relErr={relErr * 100.0:F2}%).");
                            lastRes = TryRunGmsh(gmshExe, caseDir, resampledFileName, mshFileName, mshPath, order, attempt, threads, env, classifySurfaces: false, useNetgen: false, logName: "gmsh_resampled.log");
                            if (IsGmshSuccess(lastRes, mshPath))
                                return (true, false, 0.0);
                        }
                    }
                }
            }

            if (lastRes.TimedOut)
            {
                throw new MeshGenerationException(
                    $"Gmsh timed out after {_options.TimeoutSeconds}s while meshing '{stlPath}'.",
                    "FemGmshTimeout");
            }

            throw new MeshGenerationException(
                $"Gmsh failed to generate 3D FEM mesh (exit={lastRes.ExitCode}): {TruncateError(lastRes.StdErr, lastRes.StdOut)}",
                "FemGmshFailed");
        }

        private FemCommandResult TryRunGmsh(
            string gmshExe,
            string caseDir,
            string stlFileName,
            string mshFileName,
            string mshPath,
            int order,
            GmshAttempt attempt,
            int threads,
            IReadOnlyDictionary<string, string> env,
            bool classifySurfaces,
            bool useNetgen,
            string logName)
        {
            if (File.Exists(mshPath))
            {
                try { File.Delete(mshPath); } catch { }
            }

            string geoFileName = classifySurfaces
                ? (useNetgen ? $"mesh_remesh_{attempt.Label}.geo" : $"mesh_remesh_opt_{attempt.Label}.geo")
                : (useNetgen ? $"mesh_direct_{attempt.Label}.geo" : $"mesh_direct_opt_{attempt.Label}.geo");
            string geoPath = Path.Combine(caseDir, geoFileName);
            File.WriteAllText(geoPath, BuildGmshGeo(stlFileName, attempt, classifySurfaces, useNetgen));

            string args = BuildGmshArguments(geoFileName, mshFileName, order, threads, useNetgen);
            FemCommandResult res = _runner.Run(gmshExe, args, caseDir, env, _options.TimeoutSeconds);
            File.WriteAllText(Path.Combine(caseDir, logName.Replace(".log", $"_{attempt.Label}.log")), res.StdOut + Environment.NewLine + res.StdErr);
            return res;
        }

        private static bool IsGmshSuccess(FemCommandResult res, string mshPath)
            => res.ExitCode == 0 && !res.TimedOut && File.Exists(mshPath) && new FileInfo(mshPath).Length > 0;

        private static bool IsNetgenUnavailable(FemCommandResult res)
        {
            string combined = (res.StdErr ?? string.Empty) + "\n" + (res.StdOut ?? string.Empty);
            return combined.Contains("Netgen", StringComparison.OrdinalIgnoreCase)
                && combined.Contains("not compiled", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOverlappingFacetFailure(FemCommandResult res)
        {
            string combined = (res.StdErr ?? string.Empty) + "\n" + (res.StdOut ?? string.Empty);
            return combined.Contains("overlapping facets", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Invalid boundary mesh", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("No elements in volume", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryVoxelResampleStl(
            MeshRequest request,
            string inputStlPath,
            string outputStlPath,
            double pitchMm,
            string caseDir,
            out double origVolMm3,
            out double newVolMm3,
            out double relErr)
        {
            origVolMm3 = 0.0;
            newVolMm3 = 0.0;
            relErr = double.PositiveInfinity;

            try
            {
                string? python = ProcessExternalOptimizerTransport.ResolvePythonExecutable(
                    request.Config.ExternalOptimizer ?? new ExternalOptimizerConfig());
                if (string.IsNullOrWhiteSpace(python))
                    return false;

                const double maxVolumeRelError = 0.05;
                string scriptPath = Path.Combine(caseDir, "resample_stl.py");
                File.WriteAllText(scriptPath, """
import sys, numpy as np, trimesh
from skimage import measure

in_stl, out_stl, pitch, max_rel_err = sys.argv[1], sys.argv[2], float(sys.argv[3]), float(sys.argv[4])
m = trimesh.load(in_stl, force="mesh")
if isinstance(m, trimesh.Scene):
    m = trimesh.util.concatenate([g for g in m.geometry.values() if isinstance(g, trimesh.Trimesh)])
orig_vol = abs(float(m.volume))
if orig_vol <= 1e-6:
    sys.exit(3)

# Cavity-preserving vectorized Z-ray odd-even parity voxelization (never uses .fill()!)
tris = np.asarray(m.triangles, dtype=np.float64)
bmin = m.bounds[0]
bmax = m.bounds[1]
nx = max(4, int(np.ceil((bmax[0] - bmin[0]) / pitch)) + 1)
ny = max(4, int(np.ceil((bmax[1] - bmin[1]) / pitch)) + 1)
nz = max(4, int(np.ceil((bmax[2] - bmin[2]) / pitch)) + 1)

if nx * ny * nz > 120_000_000:
    sys.exit(4)

# Tiny irrational XY jitter ensures rays never hit triangle edges/vertices exactly
xs = bmin[0] + (np.arange(nx) + 0.500137) * pitch
ys = bmin[1] + (np.arange(ny) + 0.500293) * pitch
z0 = bmin[2] + 0.5 * pitch

parity = np.zeros((nx, ny, nz + 1), dtype=np.uint8)
a = tris[:, 0, :]
b = tris[:, 1, :]
c = tris[:, 2, :]

abx, aby = b[:, 0] - a[:, 0], b[:, 1] - a[:, 1]
acx, acy = c[:, 0] - a[:, 0], c[:, 1] - a[:, 1]
det = abx * acy - aby * acx
valid = np.abs(det) > 1e-12
a, b, c = a[valid], b[valid], c[valid]
abx, aby, acx, acy, det = abx[valid], aby[valid], acx[valid], acy[valid], det[valid]
inv_det = 1.0 / det

tx_min = np.floor((np.minimum(np.minimum(a[:, 0], b[:, 0]), c[:, 0]) - bmin[0]) / pitch).astype(np.int64)
tx_max = np.ceil((np.maximum(np.maximum(a[:, 0], b[:, 0]), c[:, 0]) - bmin[0]) / pitch).astype(np.int64)
ty_min = np.floor((np.minimum(np.minimum(a[:, 1], b[:, 1]), c[:, 1]) - bmin[1]) / pitch).astype(np.int64)
ty_max = np.ceil((np.maximum(np.maximum(a[:, 1], b[:, 1]), c[:, 1]) - bmin[1]) / pitch).astype(np.int64)

tx_min = np.clip(tx_min, 0, nx - 1)
tx_max = np.clip(tx_max, 0, nx - 1)
ty_min = np.clip(ty_min, 0, ny - 1)
ty_max = np.clip(ty_max, 0, ny - 1)

az = a[:, 2]
abz = b[:, 2] - az
acz = c[:, 2] - az

for i in range(len(a)):
    ix0, ix1 = int(tx_min[i]), int(tx_max[i])
    iy0, iy1 = int(ty_min[i]), int(ty_max[i])
    gx = xs[ix0:ix1 + 1][:, None] - a[i, 0]
    gy = ys[iy0:iy1 + 1][None, :] - a[i, 1]
    u = (gx * acy[i] - gy * acx[i]) * inv_det[i]
    v = (abx[i] * gy - aby[i] * gx) * inv_det[i]
    hit = (u >= 0.0) & (v >= 0.0) & (u + v <= 1.0)
    if not np.any(hit):
        continue
    hi, hj = np.nonzero(hit)
    zh = az[i] + u[hi, hj] * abz[i] + v[hi, hj] * acz[i]
    iz = np.ceil((zh - z0) / pitch).astype(np.int64)
    iz = np.clip(iz, 0, nz)
    parity[ix0 + hi, iy0 + hj, iz] ^= 1

occ = (np.bitwise_xor.accumulate(parity, axis=2)[:, :, :nz] & 1).astype(np.float32)
grid = np.pad(occ, 1, mode="constant", constant_values=0.0)
verts, faces, _, _ = measure.marching_cubes(grid, level=0.5, spacing=(pitch, pitch, pitch))
verts = verts + (bmin - np.array([0.5 * pitch, 0.5 * pitch, 0.5 * pitch]))
rm = trimesh.Trimesh(vertices=verts, faces=faces)
rm.fix_normals()
new_vol = abs(float(rm.volume))
rel_err = abs(new_vol - orig_vol) / orig_vol
print(f"RESAMPLE_VOL {orig_vol:.6f} {new_vol:.6f} {rel_err:.6f}")
if rel_err > max_rel_err:
    sys.exit(2)
rm.export(out_stl)
""");

                string args = string.Format(
                    CultureInfo.InvariantCulture,
                    "\"{0}\" \"{1}\" \"{2}\" {3:G9} {4:G9}",
                    scriptPath,
                    inputStlPath,
                    outputStlPath,
                    pitchMm,
                    maxVolumeRelError);
                FemCommandResult res = _runner.Run(python, args, caseDir, null, Math.Min(120, Math.Max(30, _options.TimeoutSeconds)));
                File.WriteAllText(
                    Path.Combine(caseDir, $"resample_{pitchMm:F2}.log"),
                    res.StdOut + Environment.NewLine + res.StdErr);

                foreach (string line in (res.StdOut ?? string.Empty).Split('\n'))
                {
                    if (!line.StartsWith("RESAMPLE_VOL ", StringComparison.Ordinal)) continue;
                    string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double ov)
                        && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double nv)
                        && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double re))
                    {
                        origVolMm3 = ov;
                        newVolMm3 = nv;
                        relErr = re;
                    }
                }

                if (res.ExitCode != 0 || res.TimedOut || !File.Exists(outputStlPath) || new FileInfo(outputStlPath).Length == 0)
                {
                    if (res.ExitCode == 2)
                    {
                        SimulationLog.Warning(
                            $"{OutputConventions.MeshTag} Rejected voxel-resample at pitch={pitchMm:F2} mm: " +
                            $"volume error {relErr * 100.0:F2}% exceeded 5.0% gate (V_orig={origVolMm3:F1}, V_new={newVolMm3:F1} mm³).");
                    }
                    return false;
                }

                return relErr <= maxVolumeRelError;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Gmsh options this mesher always writes (small-improvements plan SI-4.5); a test checks them against
        /// <see cref="BuildGmshGeo"/>.
        /// </summary>
        public static readonly IReadOnlyList<FixedNativeEntry> FixedEntries = new[]
        {
            new FixedNativeEntry("mesh.geo (Gmsh)", "Mesh.Algorithm", "6", "Frontal-Delaunay 2D."),
            new FixedNativeEntry("mesh.geo (Gmsh)", "Mesh.Algorithm3D", "1", "Delaunay; 10 (HXT) when the STL surfaces are classified. The retry ladder swaps the two."),
            new FixedNativeEntry("mesh.geo (Gmsh)", "Mesh.RandomSeed", "1", "Deterministic meshes."),
            new FixedNativeEntry("mesh.geo (Gmsh)", "Mesh.MeshSizeFromCurvature", "0", "Gmsh's curvature sizing is unreliable on STL; FluidForge uses CurvatureElementsPerCircle instead."),
            new FixedNativeEntry("mesh.geo (Gmsh)", "Mesh.Optimize", "1", "")
        };

        internal string BuildGmshGeo(string stlFileName, GmshAttempt attempt, bool classifySurfaces, bool useNetgen)
        {
            var sb = new StringBuilder();
            if (!classifySurfaces)
                sb.AppendLine("Mesh.StlRemoveDuplicateTriangles = 1;");
            sb.AppendLine($"Merge \"{stlFileName}\";");
            sb.AppendLine("Mesh.Algorithm = 6;"); // Frontal-Delaunay 2D
            // Retry ladder (b)/(c) swaps the 3D algorithm: HXT (10) <-> Delaunay (1)
            bool hxt = classifySurfaces ^ attempt.SwapAlgorithm;
            sb.AppendLine(hxt ? "Mesh.Algorithm3D = 10;" : "Mesh.Algorithm3D = 1;");
            sb.AppendLine("Mesh.RandomSeed = 1;");
            // The target size is the largest element size: Gmsh uses CharacteristicLengthMax wherever no finer
            // constraint (curvature) applies. CharacteristicLengthMin bounds curvature refinement at h/4.
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mesh.CharacteristicLengthMin = {0:G9};", attempt.MinMm));
            // WP 7.5-FEM.3B: with local thickness sizing the largest size is h_global; the local field refines below it.
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mesh.CharacteristicLengthMax = {0:G9};", attempt.EffectiveMaxMm));
            // Gmsh's own curvature sizing is disabled: on discrete STL geometry it refines even flat faces to h_min.
            // Curvature refinement comes from CurvatureSizeField (CurvatureElementsPerCircle elements per full circle).
            sb.AppendLine("Mesh.MeshSizeFromCurvature = 0;");
            bool hasSizeField = !string.IsNullOrWhiteSpace(attempt.SizeFieldPos);
            if (hasSizeField)
            {
                // With an active PostView background field, MeshSizeExtendFromBoundary = 1 propagates the smallest
                // boundary size (h_min) into the entire surface/volume (4x-5x inflation on curved parts such as
                // hollow mast profiles).
                sb.AppendLine("Mesh.MeshSizeExtendFromBoundary = 0;");
                sb.AppendLine("Mesh.MeshSizeFromPoints = 0;");
            }
            else
            {
                sb.AppendLine("Mesh.MeshSizeExtendFromBoundary = 1;");
            }
            sb.AppendLine("Mesh.Optimize = 1;");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mesh.OptimizeThreshold = {0:G3};", attempt.OptimizeThreshold));
            if (attempt.Smoothing > 0)
                sb.AppendLine($"Mesh.Smoothing = {attempt.Smoothing};");
            if (_options.SecondOrderLinear)
            {
                sb.AppendLine("Mesh.SecondOrderLinear = 1;");
            }
            else if (_options.ElementOrder == 2)
            {
                sb.AppendLine("Mesh.HighOrderOptimize = 2;");
            }
            sb.AppendLine(useNetgen ? "Mesh.OptimizeNetgen = 1;" : "Mesh.OptimizeNetgen = 0;");

            if (classifySurfaces)
            {
                sb.AppendLine("ClassifySurfaces{40 * Pi / 180, 1, 1};");
                sb.AppendLine("CreateGeometry;");
                sb.AppendLine("s[] = Surface{:};");
                sb.AppendLine("Surface Loop(1) = s[];");
                sb.AppendLine("Volume(1) = {1};");
            }
            else
            {
                sb.AppendLine("Surface Loop(1) = {1};");
                sb.AppendLine("Volume(1) = {1};");
            }

            if (!string.IsNullOrWhiteSpace(attempt.SizeFieldPos))
            {
                sb.AppendLine($"Merge \"{attempt.SizeFieldPos}\";");
                sb.AppendLine("Field[1] = PostView;");
                sb.AppendLine("Field[1].ViewIndex = 0;");
                if (!string.IsNullOrWhiteSpace(attempt.SizeGridFile))
                {
                    // WP 7.5-FEM.3B: volumetric extension (thin walls keep t/n_t through their thickness, graded towards h_global)
                    sb.AppendLine("Field[2] = Structured;");
                    sb.AppendLine($"Field[2].FileName = \"{attempt.SizeGridFile}\";");
                    sb.AppendLine("Field[2].TextFormat = 1;");
                    sb.AppendLine("Field[2].SetOutsideValue = 1;");
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Field[2].OutsideValue = {0:G9};", attempt.EffectiveMaxMm));
                    sb.AppendLine("Field[3] = Min;");
                    sb.AppendLine("Field[3].FieldsList = {1, 2};");
                    sb.AppendLine("Background Field = 3;");
                }
                else
                {
                    sb.AppendLine("Background Field = 1;");
                }
            }

            return sb.ToString();
        }

        private static string BuildGmshArguments(string geoFileName, string mshFileName, int order, int threads, bool useNetgen)
        {
            string opt = useNetgen ? " -optimize_netgen" : " -optimize";
            return $"\"{geoFileName}\" -3 -order {order} -format msh2 -nt {threads}{opt} -o \"{mshFileName}\"";
        }

        /// <summary>
        /// Parses Gmsh MSH 2.2, repairs orientation and validates element quality; throws
        /// <c>FemInvertedElement</c> if any element is invalid (kept for callers that need a single-shot check;
        /// the mesher itself uses <see cref="EvaluateAndRepair"/> with its retry ladder).
        /// </summary>
        internal static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements, double MinJacobian, double TotalVolumeMm3)
            ParseAndValidateMsh2(string mshPath, int expectedOrder, double minJacobianThreshold)
        {
            (Dictionary<int, FemNode> nodes, List<FemTetElement> elements) = ParseMsh2(mshPath);
            FemMeshQuality q = EvaluateAndRepair(nodes, elements, minJacobianThreshold);
            if (q.InvalidElementCount > 0)
            {
                throw new MeshGenerationException(
                    $"Degenerate or inverted tetrahedral element #{q.FirstInvalidElementId} ({q.FirstInvalidReason}); "
                    + $"{q.InvalidElementCount} invalid element(s).",
                    "FemInvertedElement");
            }
            return (nodes, elements, q.MinScaledJacobian, q.TotalVolumeMm3);
        }

        /// <summary>
        /// Parses a Gmsh MSH 2.2 ASCII file and maps C3D10 nodes (swapping 9 and 10 from Gmsh to CalculiX order).
        /// </summary>
        internal static (Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements) ParseMsh2(string mshPath)
        {
            var nodes = new Dictionary<int, FemNode>();
            var elements = new List<FemTetElement>();

            using var reader = new StreamReader(mshPath);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (trimmed == "$Nodes")
                {
                    string? countLine = reader.ReadLine();
                    if (countLine == null || !int.TryParse(countLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int nodeCount))
                        throw new MeshGenerationException("Invalid $Nodes header in Gmsh MSH 2.2 file.", "FemInvalidMesh");

                    for (int i = 0; i < nodeCount; i++)
                    {
                        string? nLine = reader.ReadLine();
                        if (nLine == null) break;
                        string[] parts = nLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 4) continue;

                        int id = int.Parse(parts[0], CultureInfo.InvariantCulture);
                        double x = double.Parse(parts[1], CultureInfo.InvariantCulture);
                        double y = double.Parse(parts[2], CultureInfo.InvariantCulture);
                        double z = double.Parse(parts[3], CultureInfo.InvariantCulture);
                        nodes[id] = new FemNode(id, x, y, z);
                    }
                }
                else if (trimmed == "$Elements")
                {
                    string? countLine = reader.ReadLine();
                    if (countLine == null || !int.TryParse(countLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int elemCount))
                        throw new MeshGenerationException("Invalid $Elements header in Gmsh MSH 2.2 file.", "FemInvalidMesh");

                    int nextElemId = 1;
                    for (int i = 0; i < elemCount; i++)
                    {
                        string? eLine = reader.ReadLine();
                        if (eLine == null) break;
                        string[] parts = eLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 5) continue;

                        int elemType = int.Parse(parts[1], CultureInfo.InvariantCulture);
                        int numTags = int.Parse(parts[2], CultureInfo.InvariantCulture);
                        int nodeStart = 3 + numTags;

                        if (elemType == 4 && parts.Length >= nodeStart + 4)
                        {
                            int[] n = new int[4];
                            for (int k = 0; k < 4; k++)
                                n[k] = int.Parse(parts[nodeStart + k], CultureInfo.InvariantCulture);
                            elements.Add(new FemTetElement { Id = nextElemId++, Order = 1, Nodes = n });
                        }
                        else if (elemType == 11 && parts.Length >= nodeStart + 10)
                        {
                            // Gmsh MSH2 type 11: (1,2,3,4, 5=12, 6=23, 7=31, 8=14, 9=34, 10=24)
                            // CalculiX C3D10:    (1,2,3,4, 5=12, 6=23, 7=31, 8=14, 9=24, 10=34) -> swap 9 & 10!
                            int[] n = new int[10];
                            for (int k = 0; k < 10; k++)
                                n[k] = int.Parse(parts[nodeStart + k], CultureInfo.InvariantCulture);
                            (n[8], n[9]) = (n[9], n[8]);
                            elements.Add(new FemTetElement { Id = nextElemId++, Order = 2, Nodes = n });
                        }
                    }
                }
            }

            if (nodes.Count == 0 || elements.Count == 0)
            {
                throw new MeshGenerationException(
                    $"Gmsh MSH 2.2 file '{mshPath}' contains no 3D tetrahedral elements (nodes={nodes.Count}, tets={elements.Count}).",
                    "FemEmptyMesh");
            }

            return (nodes, elements);
        }

        /// <summary>
        /// Repairs negative-volume elements (consistent corner and mid-edge swap) and evaluates the quality
        /// distribution. An element is <b>invalid</b> when its volume is not positive, its corner scaled Jacobian is
        /// below <paramref name="validityBound"/>, or (C3D10) the Jacobian determinant at any of the 4 Gauss points
        /// is not positive. Slivers above the bound are valid and only reported.
        /// </summary>
        internal static FemMeshQuality EvaluateAndRepair(
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            double validityBound)
        {
            var scaled = new double[elements.Count];
            int invalid = 0, slivers = 0, firstInvalidId = 0;
            string firstReason = string.Empty;
            double worstValue = double.MaxValue;
            double totalVolume = 0.0, minGaussRatio = double.MaxValue;

            for (int i = 0; i < elements.Count; i++)
            {
                FemTetElement el = elements[i];
                double vol = ComputeSignedTetVolume(nodes, el.Nodes);
                if (vol < 0.0)
                {
                    RepairTetOrientation(el);
                    vol = ComputeSignedTetVolume(nodes, el.Nodes);
                }

                double sj = ComputeScaledJacobian(nodes, el.Nodes, vol);
                scaled[i] = double.IsFinite(sj) ? sj : -1.0;
                string? reason = null;
                if (vol <= 0.0 || !double.IsFinite(sj) || sj <= 0.0)
                    reason = $"volume={vol:G4}, scaledJacobian={sj:G4}";
                else if (sj < validityBound)
                    reason = $"scaledJacobian={sj:G4} < validity bound {validityBound:G3}";
                else if (el.Order == 2 && el.Nodes.Length >= 10)
                {
                    double ratio = MinQuadraticJacobianRatio(nodes, el.Nodes, vol);
                    if (ratio < minGaussRatio) minGaussRatio = ratio;
                    if (!(ratio > 0.0))
                        reason = $"C3D10 Gauss-point Jacobian ratio={ratio:G4} (curved mid-edge nodes invert the element)";
                }

                if (reason != null)
                {
                    invalid++;
                    if (sj < worstValue)
                    {
                        worstValue = sj;
                        firstInvalidId = el.Id;
                        firstReason = reason;
                    }
                }
                if (sj < SliverJacobian) slivers++;
                totalVolume += Math.Max(0.0, vol);
            }

            double[] sorted = (double[])scaled.Clone();
            Array.Sort(sorted);
            double p01 = sorted.Length == 0 ? 0.0 : sorted[(int)Math.Floor(0.01 * (sorted.Length - 1))];

            return new FemMeshQuality(
                MinScaledJacobian: sorted.Length == 0 ? 0.0 : sorted[0],
                JacobianP01: p01,
                SliverFraction: elements.Count == 0 ? 0.0 : (double)slivers / elements.Count,
                InvalidElementCount: invalid,
                FirstInvalidElementId: firstInvalidId,
                FirstInvalidReason: firstReason,
                MinGaussJacobianRatio: minGaussRatio == double.MaxValue ? 1.0 : minGaussRatio,
                TotalVolumeMm3: totalVolume);
        }

        private static readonly double[][] TetGaussPoints = BuildTetGaussPoints();

        private static double[][] BuildTetGaussPoints()
        {
            const double a = 0.5854101966249685, b = 0.1381966011250105;
            return new[]
            {
                new[] { a, b, b, b }, new[] { b, a, b, b }, new[] { b, b, a, b }, new[] { b, b, b, a }
            };
        }

        /// <summary>
        /// Minimum over the 4 Gauss points of det(J_quadratic) / det(J_linear) for a C3D10 element in CalculiX order
        /// (corners 1-4, mid-edges 5=12, 6=23, 7=31, 8=14, 9=24, 10=34). Equals 1 for straight-sided elements.
        /// </summary>
        internal static double MinQuadraticJacobianRatio(IReadOnlyDictionary<int, FemNode> nodes, int[] n, double linearVolume)
        {
            double detLinear = 6.0 * linearVolume;
            if (detLinear <= 0.0) return -1.0;

            // Barycentric derivatives d L_i / d(r,s,t) with L1 = 1 - r - s - t, L2 = r, L3 = s, L4 = t
            double[][] dL = { new[] { -1.0, -1.0, -1.0 }, new[] { 1.0, 0.0, 0.0 }, new[] { 0.0, 1.0, 0.0 }, new[] { 0.0, 0.0, 1.0 } };
            (int A, int B)[] edges = { (0, 1), (1, 2), (2, 0), (0, 3), (1, 3), (2, 3) };
            double minRatio = double.MaxValue;

            foreach (double[] L in TetGaussPoints)
            {
                var J = new double[3, 3];
                for (int k = 0; k < 10; k++)
                {
                    double[] dN = new double[3];
                    if (k < 4)
                    {
                        double f = 4.0 * L[k] - 1.0;
                        for (int d = 0; d < 3; d++) dN[d] = f * dL[k][d];
                    }
                    else
                    {
                        (int ea, int eb) = edges[k - 4];
                        for (int d = 0; d < 3; d++) dN[d] = 4.0 * (L[ea] * dL[eb][d] + L[eb] * dL[ea][d]);
                    }

                    FemNode p = nodes[n[k]];
                    for (int d = 0; d < 3; d++)
                    {
                        J[0, d] += p.X * dN[d];
                        J[1, d] += p.Y * dN[d];
                        J[2, d] += p.Z * dN[d];
                    }
                }

                double det = J[0, 0] * (J[1, 1] * J[2, 2] - J[1, 2] * J[2, 1])
                           - J[0, 1] * (J[1, 0] * J[2, 2] - J[1, 2] * J[2, 0])
                           + J[0, 2] * (J[1, 0] * J[2, 1] - J[1, 1] * J[2, 0]);
                minRatio = Math.Min(minRatio, det / detLinear);
            }

            return minRatio;
        }

        /// <summary>
        /// Swaps vertices 1 and 2 (0-based) and updates C3D10 mid-edge nodes accordingly
        /// (0-based swaps: 4&lt;-&gt;6 and 8&lt;-&gt;9 in CalculiX ordering) to flip negative volume to positive.
        /// </summary>
        internal static void RepairTetOrientation(FemTetElement el)
        {
            int[] n = el.Nodes;
            (n[1], n[2]) = (n[2], n[1]);
            if (el.Order == 2 && n.Length >= 10)
            {
                (n[4], n[6]) = (n[6], n[4]);
                (n[8], n[9]) = (n[9], n[8]);
            }
        }

        internal static double ComputeSignedTetVolume(IReadOnlyDictionary<int, FemNode> nodes, int[] tetNodes)
        {
            FemNode p0 = nodes[tetNodes[0]];
            FemNode p1 = nodes[tetNodes[1]];
            FemNode p2 = nodes[tetNodes[2]];
            FemNode p3 = nodes[tetNodes[3]];

            double ax = p1.X - p0.X, ay = p1.Y - p0.Y, az = p1.Z - p0.Z;
            double bx = p2.X - p0.X, by = p2.Y - p0.Y, bz = p2.Z - p0.Z;
            double cx = p3.X - p0.X, cy = p3.Y - p0.Y, cz = p3.Z - p0.Z;

            double crossX = ay * bz - az * by;
            double crossY = az * bx - ax * bz;
            double crossZ = ax * by - ay * bx;

            return (crossX * cx + crossY * cy + crossZ * cz) / 6.0;
        }

        internal static double ComputeScaledJacobian(IReadOnlyDictionary<int, FemNode> nodes, int[] tetNodes, double signedVol)
        {
            if (signedVol <= 0.0)
                return -1.0;

            FemNode p0 = nodes[tetNodes[0]];
            FemNode p1 = nodes[tetNodes[1]];
            FemNode p2 = nodes[tetNodes[2]];
            FemNode p3 = nodes[tetNodes[3]];

            double det = 6.0 * signedVol;

            double l01 = EdgeLen(p0, p1);
            double l02 = EdgeLen(p0, p2);
            double l03 = EdgeLen(p0, p3);
            double l12 = EdgeLen(p1, p2);
            double l13 = EdgeLen(p1, p3);
            double l23 = EdgeLen(p2, p3);

            double d0 = l01 * l02 * l03;
            double d1 = l01 * l12 * l13;
            double d2 = l02 * l12 * l23;
            double d3 = l03 * l13 * l23;

            double maxDenom = Math.Max(Math.Max(d0, d1), Math.Max(d2, d3));
            if (maxDenom <= 1e-30)
                return 0.0;

            // Normalized so equilateral tetrahedron = 1.0
            double scaled = Math.Sqrt(2.0) * det / maxDenom;
            return Math.Min(1.0, scaled);
        }

        private static double EdgeLen(FemNode a, FemNode b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static double ComputeBBoxDiagonal(IEnumerable<FemNode> nodes)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (FemNode n in nodes)
            {
                if (n.X < minX) minX = n.X;
                if (n.Y < minY) minY = n.Y;
                if (n.Z < minZ) minZ = n.Z;
                if (n.X > maxX) maxX = n.X;
                if (n.Y > maxY) maxY = n.Y;
                if (n.Z > maxZ) maxZ = n.Z;
            }
            double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Extracts exterior boundary faces directly from the tetrahedral volume mesh,
        /// tagging each face with its CalculiX face identifier (S1..S4).
        /// </summary>
        internal static List<FemSurfaceFace> ExtractBoundaryFaces(
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements)
        {
            // CalculiX C3D4 / C3D10 face definitions (0-based local node indices):
            // S1: corners (0, 1, 2), mids (4, 5, 6)
            // S2: corners (0, 3, 1), mids (7, 8, 4)
            // S3: corners (1, 3, 2), mids (8, 9, 5)
            // S4: corners (2, 3, 0), mids (9, 7, 6)
            (string Label, int A, int B, int C, int M0, int M1, int M2)[] faceDefs =
            {
                ("S1", 0, 1, 2, 4, 5, 6),
                ("S2", 0, 3, 1, 7, 8, 4),
                ("S3", 1, 3, 2, 8, 9, 5),
                ("S4", 2, 3, 0, 9, 7, 6)
            };

            var faceMap = new Dictionary<(int, int, int), (int Count, FemSurfaceFace Face)>();

            foreach (FemTetElement el in elements)
            {
                int[] n = el.Nodes;
                bool isQuadratic = el.Order == 2 && n.Length >= 10;

                foreach (var fd in faceDefs)
                {
                    int c0 = n[fd.A];
                    int c1 = n[fd.B];
                    int c2 = n[fd.C];
                    var key = CanonicalFaceKey(c0, c1, c2);

                    if (faceMap.TryGetValue(key, out var existing))
                    {
                        faceMap[key] = (existing.Count + 1, existing.Face);
                    }
                    else
                    {
                        double area = ComputeTriangleArea(nodes[c0], nodes[c1], nodes[c2]);
                        int[] mids = isQuadratic
                            ? new[] { n[fd.M0], n[fd.M1], n[fd.M2] }
                            : Array.Empty<int>();
                        int opposite = n[6 - fd.A - fd.B - fd.C];
                        faceMap[key] = (1, new FemSurfaceFace(el.Id, fd.Label, c0, c1, c2, mids, area)
                        {
                            OutwardNormal = ComputeOutwardNormal(nodes[c0], nodes[c1], nodes[c2], nodes[opposite])
                        });
                    }
                }
            }

            var boundary = new List<FemSurfaceFace>();
            foreach (var entry in faceMap.Values)
            {
                if (entry.Count == 1)
                    boundary.Add(entry.Face);
            }
            return boundary;
        }

        private static double[] ComputeOutwardNormal(FemNode a, FemNode b, FemNode c, FemNode opposite)
        {
            double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len <= 1e-300) return new[] { 0.0, 0.0, 0.0 };
            nx /= len; ny /= len; nz /= len;
            // Point away from the element's fourth (opposite) corner
            double dx = opposite.X - a.X, dy = opposite.Y - a.Y, dz = opposite.Z - a.Z;
            if (nx * dx + ny * dy + nz * dz > 0.0) { nx = -nx; ny = -ny; nz = -nz; }
            return new[] { nx, ny, nz };
        }

        private static (int, int, int) CanonicalFaceKey(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return (a, b, c);
        }

        private static double ComputeTriangleArea(FemNode a, FemNode b, FemNode c)
        {
            double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            double cx = uy * vz - uz * vy;
            double cy = uz * vx - ux * vz;
            double cz = ux * vy - uy * vx;
            return 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
        }

        private static HashSet<int> CollectSurfaceNodeIds(IReadOnlyList<FemSurfaceFace> boundaryFaces)
        {
            var ids = new HashSet<int>();
            foreach (FemSurfaceFace face in boundaryFaces)
            {
                ids.Add(face.C0);
                ids.Add(face.C1);
                ids.Add(face.C2);
                foreach (int mid in face.MidEdgeNodes)
                    ids.Add(mid);
            }
            return ids;
        }

        /// <summary>
        /// Computes consistent nodal load weights summing to 1.0 for uniform traction on a surface zone:
        /// T6 (C3D10): 0 on corner nodes, A/3 on each of the 3 mid-edge nodes;
        /// T3 (C3D4): A/3 on each of the 3 corner nodes;
        /// Fallback: uniform 1/N across matched nodes if no faces matched.
        /// </summary>
        internal static Dictionary<int, double> ComputeConsistentForceWeights(
            IReadOnlyList<int> matchedNodes,
            IReadOnlyList<FemSurfaceFace> matchedFaces,
            int elementOrder)
        {
            var raw = new Dictionary<int, double>();
            double totalArea = 0.0;

            if (matchedFaces.Count > 0)
            {
                foreach (FemSurfaceFace face in matchedFaces)
                {
                    if (face.AreaMm2 <= 0.0) continue;
                    totalArea += face.AreaMm2;

                    if (elementOrder == 2 && face.MidEdgeNodes.Length == 3)
                    {
                        double w = face.AreaMm2 / 3.0;
                        foreach (int mid in face.MidEdgeNodes)
                            raw[mid] = raw.GetValueOrDefault(mid) + w;
                    }
                    else
                    {
                        double w = face.AreaMm2 / 3.0;
                        raw[face.C0] = raw.GetValueOrDefault(face.C0) + w;
                        raw[face.C1] = raw.GetValueOrDefault(face.C1) + w;
                        raw[face.C2] = raw.GetValueOrDefault(face.C2) + w;
                    }
                }
            }

            var normalized = new Dictionary<int, double>();
            if (totalArea > 0.0 && raw.Count > 0)
            {
                foreach (var kvp in raw.OrderBy(k => k.Key))
                    normalized[kvp.Key] = kvp.Value / totalArea;
            }
            else if (matchedNodes.Count > 0)
            {
                double w = 1.0 / matchedNodes.Count;
                foreach (int nid in matchedNodes)
                    normalized[nid] = w;
            }

            return normalized;
        }

        private static void WriteCalculixMeshInp(
            string meshInpPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            int order,
            IReadOnlyDictionary<string, List<int>> zoneNodes,
            IReadOnlyDictionary<string, List<FemSurfaceFace>> zoneFaces,
            IReadOnlyList<int>? supportNodes = null)
        {
            using var sw = new StreamWriter(meshInpPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            sw.WriteLine("*NODE, NSET=NALL");
            foreach (FemNode node in nodes.Values.OrderBy(n => n.Id))
            {
                sw.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}, {1:G12}, {2:G12}, {3:G12}",
                    node.Id, node.X, node.Y, node.Z));
            }

            string elemType = order == 1 ? "C3D4" : "C3D10";
            sw.WriteLine($"*ELEMENT, TYPE={elemType}, ELSET=EALL");
            foreach (FemTetElement el in elements)
            {
                sw.Write(el.Id.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < el.Nodes.Length; i++)
                {
                    sw.Write(", ");
                    sw.Write(el.Nodes[i].ToString(CultureInfo.InvariantCulture));
                }
                sw.WriteLine();
            }

            foreach (var kvp in zoneNodes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Value.Count == 0) continue;
                string setName = SanitizeSetName("N_" + kvp.Key);
                sw.WriteLine($"*NSET, NSET={setName}");
                WriteWrappedIntList(sw, kvp.Value);
            }

            if (supportNodes != null && supportNodes.Count > 0)
            {
                // Union of all support nodes: the equilibrium gate sums reactions over this set (each node once).
                sw.WriteLine($"*NSET, NSET={SupportNodeSetName}");
                WriteWrappedIntList(sw, supportNodes);
            }

            foreach (var kvp in zoneFaces.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Value.Count == 0) continue;
                string surfName = SanitizeSetName("SURF_" + kvp.Key);
                sw.WriteLine($"*SURFACE, NAME={surfName}, TYPE=ELEMENT");
                foreach (FemSurfaceFace face in kvp.Value)
                {
                    sw.WriteLine($"{face.ElementId.ToString(CultureInfo.InvariantCulture)}, {face.FaceLabel}");
                }
            }
        }

        /// <summary>Node set containing every node of every displacement support (Fixed, Pinned, Sliding).</summary>
        public const string SupportNodeSetName = "N_FF_SUPPORTS";

        internal static string SanitizeSetName(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? char.ToUpperInvariant(c) : '_');
            }
            string cleaned = sb.ToString();
            return cleaned.Length > 75 ? cleaned.Substring(0, 75) : cleaned;
        }

        private static void WriteWrappedIntList(StreamWriter sw, IReadOnlyList<int> ids)
        {
            const int perLine = 10;
            for (int i = 0; i < ids.Count; i++)
            {
                if (i > 0 && i % perLine == 0)
                    sw.WriteLine();
                else if (i > 0)
                    sw.Write(", ");
                sw.Write(ids[i].ToString(CultureInfo.InvariantCulture));
            }
            sw.WriteLine();
        }

        private static string TruncateError(string stderr, string stdout)
        {
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            combined = combined.Trim();
            return combined.Length > 600 ? combined.Substring(combined.Length - 600) : combined;
        }
    }
}
