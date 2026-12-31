using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.Common;
using FluidForge.Solvers.OpenFoam.Thermal;

namespace FluidForge.Solvers.OpenFoam
{
    /// <summary>
    /// Resolved, scale-invariant mesh and prism-layer sizing plan for an OpenFOAM case.
    /// </summary>
    public sealed record OpenFoamMeshPlan(
        bool IsAutoSized,
        float CharacteristicLengthM,
        float BaseCellSizeM,
        float TargetSurfaceCellSizeM,
        int LevelMin,
        int LevelMax,
        int EffectiveLayers,
        float FirstLayerThicknessM,
        float EffectiveExpansionRatio,
        bool UseRelativeLayerSizes,
        float MinLayerThicknessM,
        bool HasRefinementRegions,
        float EffectiveTargetYPlus = 0f);

    /// <summary>
    /// Metadata returned by <see cref="OpenFoamCaseGenerator.Generate"/> describing the prepared OpenFOAM case.
    /// </summary>
    public sealed record OpenFoamCaseInfo(
        string CaseDirectory,
        string TriSurfaceStlPath,
        Vector3 LocationInMeshMeters,
        Vector3 InletDirection,
        float InletAreaM2,
        float ReferenceAreaM2,
        IReadOnlyList<string> PatchNames,
        IReadOnlyList<string> OutletPatchNames,
        OpenFoamMeshPlan? MeshPlan = null,
        IReadOnlyList<string>? WallPatchNames = null,
        OpenFoamOptions? EffectiveOptions = null)
    {
        /// <summary>Fluid-side wall patches receiving boundary layers (falls back to the patches minus inlet/outlets).</summary>
        public IReadOnlyList<string> ResolvedWallPatchNames => WallPatchNames is { Count: > 0 } ? WallPatchNames : new[] { "wall" };
    }

    /// <summary>
    /// Generates ESI OpenFOAM <c>v2506</c>-compatible case directories (<c>0/</c>, <c>constant/</c>,
    /// <c>system/</c>) for <c>Internal3D</c> and <c>External3D</c> simulations, including automatic
    /// SI-meter STL scaling, multi-solid ASCII STL export, FunctionObjects, and <c>cfMesh</c> <c>meshDict</c>.
    /// </summary>
    public static class OpenFoamCaseGenerator
    {
        /// <summary>From this target y+ on, layers are planned for wall functions (few, thick).</summary>
        internal const float WallFunctionYPlus = 15f;

        private static string F(double value) => (value == 0.0 ? 0.0 : value).ToString("G7", CultureInfo.InvariantCulture);
        private static string F(float value) => (value == 0f ? 0f : value).ToString("G6", CultureInfo.InvariantCulture);

        /// <summary>
        /// Values this generator always writes (not configurable except via <see cref="OpenFoamOptions.CustomDictionaryOverrides"/>).
        /// Listed so an OpenFOAM engineer sees the complete setup (small-improvements plan SI-4.5); a test checks that
        /// every entry really appears in a generated case.
        /// </summary>
        private static string? ReadGeneratedFile(string caseDirectory, string file)
        {
            if (file.IndexOfAny(new[] { ' ', '*', '<', '|' }) >= 0) return null;
            string path = Path.Combine(caseDirectory, file.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        public static readonly IReadOnlyList<FixedNativeEntry> FixedEntries = new[]
        {
            new FixedNativeEntry("system/snappyHexMeshDict", "castellatedMeshControls.minRefinementCells", "10"),
            new FixedNativeEntry("system/snappyHexMeshDict", "castellatedMeshControls.maxLoadUnbalance", "0.10"),
            new FixedNativeEntry("system/snappyHexMeshDict", "castellatedMeshControls.nCellsBetweenLevels", "3"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.nSmoothPatch", "3"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.tolerance", "2.0"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.nSolveIter", "30"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.nRelaxIter", "5", "The configurable NRelaxIter is addLayersControls.nRelaxIter."),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.nFeatureSnapIter", "10"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.implicitFeatureSnap", "false"),
            new FixedNativeEntry("system/snappyHexMeshDict", "snapControls.explicitFeatureSnap", "true", "Feature edges from surfaceFeatureExtract."),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nGrow", "0"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nSmoothSurfaceNormals", "1"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nSmoothNormals", "3"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nSmoothThickness", "10"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.maxFaceThicknessRatio", "0.5"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nBufferCellsNoExtrude", "0"),
            new FixedNativeEntry("system/snappyHexMeshDict", "addLayersControls.nLayerIter", "50"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.maxConcave", "80"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minVol", "1e-18"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minTetQuality", "-1e30"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minTwist", "0.02"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minDeterminant", "0.001"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minFaceWeight", "0.05"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.minVolRatio", "0.01"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.nSmoothScale", "4"),
            new FixedNativeEntry("system/snappyHexMeshDict", "meshQualityControls.errorReduction", "0.75"),
            new FixedNativeEntry("system/snappyHexMeshDict", "mergeTolerance", "1e-6"),
            new FixedNativeEntry("system/fvSolution", "solvers.p.solver", "GAMG", "smoother GaussSeidel, tolerance 1e-7, relTol 0.01"),
            new FixedNativeEntry("system/fvSolution", "solvers.p.relTol", "0.01"),
            new FixedNativeEntry("system/fvSolution", "solvers.\"(U|k|omega|epsilon|nuTilda)\".solver", "smoothSolver", "smoother symGaussSeidel, tolerance 1e-7, relTol 0.1"),
            new FixedNativeEntry("system/fvSolution", "solvers.\"(U|k|omega|epsilon|nuTilda)\".relTol", "0.1"),
            new FixedNativeEntry("system/fvSolution", "SIMPLE.nNonOrthogonalCorrectors", "1"),
            new FixedNativeEntry("system/fvSolution", "SIMPLE.consistent", "yes", "SIMPLEC"),
            new FixedNativeEntry("system/fvSolution", "relaxationFactors.equations.U", "0.7", "Same 0.7 for k, omega, epsilon, nuTilda.")
        };

        /// <summary>
        /// Writes a complete OpenFOAM case into <paramref name="caseDirectory"/> for <paramref name="request"/>.
        /// </summary>
        public static OpenFoamCaseInfo Generate(
            string caseDirectory,
            MeshRequest request,
            OpenFoamOptions options,
            ModelRecord? record = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(options);
            OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(options);

            Directory.CreateDirectory(caseDirectory);
            Directory.CreateDirectory(Path.Combine(caseDirectory, "0"));
            Directory.CreateDirectory(Path.Combine(caseDirectory, "constant", "triSurface"));
            Directory.CreateDirectory(Path.Combine(caseDirectory, "system"));

            // Phase 7C: multi-region CHT (chtMultiRegionSimpleFoam) uses its own region-STL / blockMesh / snappy pipeline.
            if (OpenFoamChtCaseWriter.IsEnabled(options))
                return GenerateCht(caseDirectory, request, options, record);

            bool isExternal = string.Equals(options.DomainMode?.Trim(), "External3D", StringComparison.OrdinalIgnoreCase);

            // Phase 7B: convective heat transfer (buoyantSimpleFoam). Off (default) leaves every step below unchanged.
            bool thermal = OpenFoamThermalCaseWriter.IsEnabled(options);
            if (thermal)
            {
                if (isExternal)
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Thermal.Enabled is only supported with DomainMode Internal3D (got '{options.DomainMode}').");
                options = OpenFoamThermalCaseWriter.ResolveEffectiveOptions(options);
            }

            float safeScaleFactor = request.ScaleFactor > 0f && float.IsFinite(request.ScaleFactor) ? request.ScaleFactor : 1.0f;
            string meshUnit = request.Geometry?.MeshUnit ?? "mm";
            float unitScale = string.Equals(meshUnit.Trim(), "m", StringComparison.OrdinalIgnoreCase) ? 1.0f : 0.001f;
            float scaleToMeters = (1.0f / safeScaleFactor) * unitScale;

            string wallName = string.IsNullOrWhiteSpace(options.WallPatchName) ? "wall" : options.WallPatchName.Trim();
            string inletName = string.IsNullOrWhiteSpace(options.InletPatchName) ? "inlet" : options.InletPatchName.Trim();
            string outletPrefix = string.IsNullOrWhiteSpace(options.OutletPatchPrefix) ? "outlet" : options.OutletPatchPrefix.Trim();

            StageGeometrySource geometrySource = ResolveStageGeometrySource(request, isExternal);
            var scaledPatches = LoadAndScalePatches(geometrySource, options, scaleToMeters, isExternal, wallName, out bool bodyCutBySymmetry);
            string triSurfacePath = Path.Combine(caseDirectory, "constant", "triSurface", "geometry.stl");
            StlWriter.WriteAsciiMultiSolid(triSurfacePath, scaledPatches);

            (Vector3 minBounds, Vector3 maxBounds) = ComputeBounds(scaledPatches);
            float diagM = MathF.Max((maxBounds - minBounds).Length(), 1e-4f);

            SymmetryAxis symAxis = isExternal ? StlHalfClipper.ParseConfigValue(options.SymmetryPlane) : SymmetryAxis.None;

            Vector3 locationInMesh = ResolveLocationInMesh(
                geometrySource, options, isExternal, scaleToMeters, scaledPatches, minBounds, maxBounds, symAxis);

            List<string> patchNames = scaledPatches.Keys.ToList();
            List<string> outletPatchNames = patchNames
                .Where(p => p.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (isExternal)
            {
                if (!patchNames.Contains(inletName, StringComparer.OrdinalIgnoreCase))
                    patchNames.Add(inletName);
                if (outletPatchNames.Count == 0)
                {
                    outletPatchNames.Add(outletPrefix);
                    if (!patchNames.Contains(outletPrefix, StringComparer.OrdinalIgnoreCase))
                        patchNames.Add(outletPrefix);
                }
            }

            Vector3 inletDirection = ResolveInletDirection(options, scaledPatches, inletName, isExternal);
            float patchAreaM2 = ComputePatchArea(scaledPatches, inletName);
            float nominalInletAreaM2 = isExternal
                ? 0f
                : ResolveNominalInletArea(request.Geometry, inletName, patchAreaM2, scaleToMeters);
            float inletAreaM2 = nominalInletAreaM2 > 0f ? nominalInletAreaM2 : patchAreaM2;
            float referenceAreaM2 = ResolveReferenceAreaM2(options, record, minBounds, maxBounds, symAxis, bodyCutBySymmetry);
            float smallestPortAreaM2 = isExternal
                ? 0f
                : ResolveSmallestPortArea(request.Geometry, inletName, outletPatchNames, scaledPatches, scaleToMeters);
            OpenFoamMeshPlan meshPlan = ResolveMeshPlan(
                request, options, isExternal, minBounds, maxBounds, inletAreaM2, smallestPortAreaM2);
            if (meshPlan.EffectiveTargetYPlus > 0f)
            {
                SimulationLog.Warning(
                    $"TargetYPlus raised from {F(options.TargetYPlus)} to {F(meshPlan.EffectiveTargetYPlus)} for snappy robustness "
                    + $"(first layer {F(meshPlan.FirstLayerThicknessM * 1000f)} mm : surface cell {F(meshPlan.TargetSurfaceCellSizeM * 1000f)} mm "
                    + $"= 1:{F(meshPlan.TargetSurfaceCellSizeM / MathF.Max(meshPlan.FirstLayerThicknessM, 1e-9f))}, "
                    + $"{meshPlan.EffectiveLayers} layers, expansion {F(meshPlan.EffectiveExpansionRatio)}).");
            }

            WriteBlockMeshDict(
                caseDirectory, options, isExternal, symAxis, minBounds, maxBounds, diagM, meshPlan.BaseCellSizeM, inletName, outletPrefix);

            if (thermal)
            {
                OpenFoamThermalCaseWriter.WriteZeroFields(
                    caseDirectory, options, patchNames, inletName, outletPrefix, inletDirection, inletAreaM2, nominalInletAreaM2);
                OpenFoamThermalCaseWriter.WriteConstantDictionaries(caseDirectory, options);
                OpenFoamThermalCaseWriter.WriteMetadata(caseDirectory, OpenFoamThermalCaseWriter.BuildMetadata(
                    options, patchNames, inletName, outletPrefix, smallestPortAreaM2, inletAreaM2, record));
            }
            else
            {
                WriteZeroFields(
                    caseDirectory, options, isExternal, symAxis, patchNames, inletName, outletPrefix,
                    inletDirection, inletAreaM2, nominalInletAreaM2);

                WriteConstantDictionaries(caseDirectory, options);
            }

            WriteSystemDictionaries(
                caseDirectory, request, options, isExternal, symAxis, scaledPatches,
                inletName, outletPrefix, outletPatchNames, wallName,
                locationInMesh, minBounds, maxBounds, diagM, meshPlan, referenceAreaM2, inletDirection, patchNames);

            // SI-5: record the values as written (Control Room "Written" column; part of the metadata sync).
            string caseFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(caseDirectory));
            string caseName = Path.GetFileName(caseFull);
            string? runDir = Path.GetDirectoryName(caseFull);
            if (runDir != null)
            {
                var placeholders = new Dictionary<string, string> { ["<wall>"] = wallName, ["<inlet>"] = inletName, ["<outlet*>"] = outletPrefix + "*" };
                NativeValuesWriter.TryWrite(runDir, "openfoam_" + (caseName.StartsWith("OpenFoamCase_", StringComparison.Ordinal) ? caseName["OpenFoamCase_".Length..] : caseName),
                    () => NativeValuesWriter.Build("solvers/openfoam.json", typeof(OpenFoamOptions), FixedEntries, file => ReadGeneratedFile(caseFull, file), placeholders));
            }

            return new OpenFoamCaseInfo(
                caseDirectory,
                triSurfacePath,
                locationInMesh,
                inletDirection,
                inletAreaM2,
                referenceAreaM2,
                patchNames,
                outletPatchNames,
                meshPlan,
                ResolveWallPatchNames(scaledPatches.Keys, inletName, outletPrefix, wallName, isExternal));
        }

        internal static float ResolveEffectiveSpeed(OpenFoamOptions options, float inletAreaM2)
        {
            float speed = MathF.Max(options.InletVelocity, 1e-4f);
            if (inletAreaM2 > 1e-12f)
            {
                string cond = (options.InletCondition ?? "Velocity").Trim();
                if (cond.Equals("VolumetricFlowRate", StringComparison.OrdinalIgnoreCase) && options.InletVolumetricFlowRate > 0f)
                {
                    speed = options.InletVolumetricFlowRate / inletAreaM2;
                }
                else if (cond.Equals("MassFlowRate", StringComparison.OrdinalIgnoreCase) && options.InletMassFlowRate > 0f)
                {
                    speed = options.InletMassFlowRate / (MathF.Max(options.Density, 1e-3f) * inletAreaM2);
                }
            }
            return speed;
        }

        /// <summary>
        /// Inflow turbulence quantities. <c>Internal3D</c>: intensity plus length scale <c>0.07 * D_h</c>.
        /// <c>External3D</c>: freestream intensity plus viscosity ratio <c>nu_t/nu</c> (SA: fully turbulent <c>nuTilda = 3 nu</c>).
        /// </summary>
        internal static (double K, double Omega, double Epsilon, double NuTilda) ComputeInflowTurbulence(
            OpenFoamOptions options, bool isExternal, float speed, float inletAreaM2)
        {
            const double cMu = 0.09;
            if (isExternal)
            {
                double nu = options.DynamicViscosity / Math.Max(options.Density, 1e-3f);
                double tu = Math.Clamp(options.FreestreamTurbulenceIntensity, 1e-5, 0.5);
                double nut = Math.Max(options.FreestreamViscosityRatio, 1e-6) * nu;
                double k = Math.Max(1.5 * Math.Pow(speed * tu, 2.0), 1e-12);
                return (k, k / nut, cMu * k * k / nut, 3.0 * nu);
            }

            double dh = options.HydraulicDiameter > 0f
                ? options.HydraulicDiameter
                : (inletAreaM2 > 1e-12f ? Math.Sqrt(4.0 * inletAreaM2 / Math.PI) : Math.Max(options.ReferenceLength, 0.01));
            double intensity = Math.Clamp(options.TurbulenceIntensity, 0.001, 0.5);
            double kVal = Math.Max(1.5 * Math.Pow(speed * intensity, 2.0), 1e-8);
            double lt = Math.Max(0.07 * dh, 1e-5);
            return (
                kVal,
                Math.Sqrt(kVal) / (Math.Pow(cMu, 0.25) * lt),
                Math.Pow(cMu, 0.75) * Math.Pow(kVal, 1.5) / lt,
                Math.Sqrt(1.5) * speed * intensity * lt);
        }

        internal static OpenFoamMeshPlan ResolveMeshPlan(
            MeshRequest request,
            OpenFoamOptions options,
            bool isExternal,
            Vector3 minBounds,
            Vector3 maxBounds,
            float inletAreaM2,
            float smallestPortAreaM2 = 0f)
        {
            float rf = MathF.Max(request.RefinementFactor, 0.05f);
            Vector3 size = maxBounds - minBounds;
            float lenX = MathF.Max(size.X, 1e-3f);
            float dh = options.HydraulicDiameter > 0f
                ? options.HydraulicDiameter
                : (inletAreaM2 > 1e-12f
                    ? MathF.Sqrt(4f * inletAreaM2 / MathF.PI)
                    : MathF.Max(MathF.Min(size.X, MathF.Min(size.Y, size.Z)), 1e-4f));
            float charLenM = isExternal ? lenX : dh;

            bool isAutoSized = options.BaseCellSizeMm <= 0f;
            float baseCellM;
            float targetSurfM;
            int levelMin;
            int levelMax;
            bool hasRefinementRegions;

            if (!isAutoSized)
            {
                baseCellM = MathF.Max(options.BaseCellSizeMm * 0.001f * rf, 1e-5f);
                levelMin = Math.Max(0, options.SurfaceRefinementLevelMin);
                levelMax = Math.Max(levelMin, options.SurfaceRefinementLevelMax);
                targetSurfM = baseCellM / MathF.Pow(2f, levelMax);
                hasRefinementRegions = false;
            }
            else if (!isExternal)
            {
                float nCells = options.CellsPerCharacteristicLength > 0f ? options.CellsPerCharacteristicLength : 20f;
                float surfaceCellM = dh / nCells;
                if (options.CellsPerSmallestPort > 0f && smallestPortAreaM2 > 1e-12f)
                    surfaceCellM = MathF.Min(surfaceCellM, MathF.Sqrt(4f * smallestPortAreaM2 / MathF.PI) / options.CellsPerSmallestPort);
                targetSurfM = MathF.Max(surfaceCellM * rf, 1e-5f);
                levelMin = Math.Max(0, options.SurfaceRefinementLevelMin);
                levelMax = Math.Max(levelMin, options.SurfaceRefinementLevelMax);
                baseCellM = MathF.Max(MathF.Min(targetSurfM * MathF.Pow(2f, levelMax), dh / 5.0f), 1e-5f);
                targetSurfM = baseCellM / MathF.Pow(2f, levelMax);
                hasRefinementRegions = false;
            }
            else
            {
                float nCells = options.CellsPerCharacteristicLength > 0f ? options.CellsPerCharacteristicLength : 120f;
                targetSurfM = MathF.Max((lenX / nCells) * rf, 1e-5f);
                baseCellM = MathF.Max(lenX * 0.25f * rf, targetSurfM * 2f);
                levelMin = Math.Clamp((int)MathF.Round(MathF.Log2(baseCellM / targetSurfM)), 1, 7);
                levelMax = Math.Min(levelMin + 1, 8);
                hasRefinementRegions = true;
            }

            bool physicsLayers = options.AddLayers &&
                                 options.TargetYPlus > 0f &&
                                 (options.BaseCellSizeMm <= 0f || options.BoundaryLayerLayers <= 0);

            int effLayers;
            float firstLayerM;
            float effRatio;
            bool useRel;
            float minLayerThicknessM;

            float effectiveYPlus = 0f;

            if (physicsLayers)
            {
                float uRef = ResolveEffectiveSpeed(options, inletAreaM2);
                float r0 = MathF.Max(options.BoundaryLayerExpansionRatio, 1.05f);
                float rhoPlan = MathF.Max(options.Density, 1e-3f);
                float muPlan = MathF.Max(options.DynamicViscosity, 1e-9f);
                float lenPlanMm = MathF.Max(charLenM * 1000f, 1e-3f);
                BoundaryLayerSpec spec = BoundaryLayerCalculator.Calculate(
                    rhoPlan, uRef, muPlan, lenPlanMm, options.TargetYPlus, r0);

                // Robustness: a first layer that is tiny compared to the surface cell makes snappyHexMesh collapse the
                // layers over large areas. Raise the effective y+ to meet the minimum ratio (y1 is proportional to y+).
                float firstRawM = 2.0f * spec.FirstLayerHeightMm * 0.001f;
                float yPlusEff = RaiseYPlusForFirstLayerRatio(
                    options.TargetYPlus, firstRawM, targetSurfM, options.MinFirstLayerToSurfaceCellRatio);
                bool yPlusRaised = yPlusEff > options.TargetYPlus * 1.0005f;
                if (yPlusRaised)
                {
                    spec = BoundaryLayerCalculator.Calculate(rhoPlan, uRef, muPlan, lenPlanMm, yPlusEff, r0);
                    effectiveYPlus = yPlusEff;
                }

                firstLayerM = Math.Clamp(2.0f * spec.FirstLayerHeightMm * 0.001f, 1e-7f, 0.5f * targetSurfM);
                if (options.BoundaryLayerLayers > 0)
                {
                    effLayers = options.BoundaryLayerLayers;
                    effRatio = r0;
                }
                else
                {
                    float tTarget = 0.5f * targetSurfM;
                    float maxTotal = isExternal
                        ? MathF.Min(1.5f * spec.BoundaryLayerThicknessMm * 0.001f, 0.35f * MathF.Max(size.Y, MathF.Max(size.Z, 1e-3f)))
                        : 0.20f * dh;
                    // The layers must also fit into the smallest port (snappy drops layers thicker than 0.3 x the medial distance).
                    if (!isExternal && options.CellsPerSmallestPort > 0f && smallestPortAreaM2 > 1e-12f)
                        maxTotal = MathF.Min(maxTotal, 0.10f * MathF.Sqrt(4f * smallestPortAreaM2 / MathF.PI));

                    static int ComputeGeomLayers(float firstM, float targetM, float maxTotM, float ratio)
                    {
                        int nTarget = firstM >= targetM
                            ? 1
                            : 1 + (int)MathF.Ceiling(MathF.Log(targetM / firstM) / MathF.Log(ratio));
                        if (maxTotM > firstM)
                        {
                            int nCap = (int)MathF.Floor(MathF.Log(1f + (maxTotM / firstM) * (ratio - 1f)) / MathF.Log(ratio));
                            nTarget = Math.Min(nTarget, Math.Max(1, nCap));
                        }
                        return nTarget;
                    }

                    if (yPlusRaised || options.TargetYPlus >= WallFunctionYPlus)
                    {
                        // Wall function regime: total layer thickness ~ one surface cell, few layers (robust extrusion).
                        float totalTarget = maxTotal > firstLayerM ? MathF.Min(targetSurfM, maxTotal) : targetSurfM;
                        (effLayers, effRatio) = PlanLayersForTotalThickness(firstLayerM, totalTarget, r0);
                    }
                    else
                    {
                        effRatio = r0;
                        int nGeom = ComputeGeomLayers(firstLayerM, tTarget, maxTotal, effRatio);
                        if (nGeom > 25 && effRatio < 1.25f)
                        {
                            effRatio = 1.25f;
                            nGeom = ComputeGeomLayers(firstLayerM, tTarget, maxTotal, effRatio);
                        }
                        effLayers = Math.Clamp(nGeom, 3, 28);
                    }
                }

                useRel = false;
                minLayerThicknessM = MathF.Max(firstLayerM * 0.25f, 1e-8f);
            }
            else
            {
                useRel = options.RelativeLayerSizes;
                effLayers = Math.Max(1, options.BoundaryLayerLayers);
                firstLayerM = options.FirstLayerThickness;
                minLayerThicknessM = options.MinLayerThickness;
                effRatio = MathF.Max(options.BoundaryLayerExpansionRatio, 1.01f);
            }

            return new OpenFoamMeshPlan(
                isAutoSized,
                charLenM,
                baseCellM,
                targetSurfM,
                levelMin,
                levelMax,
                effLayers,
                firstLayerM,
                effRatio,
                useRel,
                minLayerThicknessM,
                hasRefinementRegions,
                effectiveYPlus);
        }

        /// <summary>
        /// Effective y+ that makes the first layer at least <paramref name="minRatio"/> times the surface cell size;
        /// returns <paramref name="targetYPlus"/> unchanged if the ratio already holds or the limit is disabled
        /// (<c>minRatio &lt;= 0</c>). The first layer height is proportional to y+ (<c>y1 = y+ * nu / u_tau</c>).
        /// </summary>
        internal static float RaiseYPlusForFirstLayerRatio(
            float targetYPlus, float firstLayerM, float surfaceCellM, float minRatio)
        {
            if (minRatio <= 0f || surfaceCellM <= 0f || firstLayerM <= 0f) return targetYPlus;

            float required = minRatio * surfaceCellM;
            return firstLayerM < required ? targetYPlus * (required / firstLayerM) : targetYPlus;
        }

        /// <summary>
        /// Layer count and expansion ratio for a given first layer such that the total thickness
        /// <c>first * (r^n - 1) / (r - 1)</c> reaches <paramref name="totalThicknessM"/>: the expansion starts at
        /// <paramref name="startRatio"/> (at least 1.05) and grows to at most 1.3 until at most 12 layers suffice;
        /// the count is clamped to 3..12.
        /// </summary>
        internal static (int Layers, float Ratio) PlanLayersForTotalThickness(
            float firstLayerM, float totalThicknessM, float startRatio)
        {
            const float MaxRatio = 1.3f;
            const int MinLayers = 3;
            const int MaxLayers = 12;

            float first = MathF.Max(firstLayerM, 1e-9f);
            float total = MathF.Max(totalThicknessM, first);

            for (float r = Math.Clamp(startRatio, 1.05f, MaxRatio); r <= MaxRatio + 1e-4f; r += 0.025f)
            {
                int n = (int)MathF.Ceiling(MathF.Log(1f + total * (r - 1f) / first) / MathF.Log(r));
                if (n <= MaxLayers)
                    return (Math.Max(n, MinLayers), r);
            }

            return (MaxLayers, MaxRatio);
        }

        /// <summary>
        /// Geometry the case is built from (ISO4401 bug #1): either the primary <see cref="GeometryResult"/> or a
        /// stage-specific <c>Stages[].InputGeometry</c> STL with optional sidecar patches / seed point.
        /// </summary>
        internal sealed record StageGeometrySource(
            string? StlPath,
            IReadOnlyDictionary<string, string>? SurfacePatches,
            Vector3? FluidSeedPoint,
            bool IsStageOverride,
            string Description);

        /// <summary>
        /// Resolves which geometry the case uses.
        /// <list type="number">
        /// <item>No stage override (<see cref="MeshRequest.GeometryPath"/> empty or equal to <see cref="GeometryResult.StlPath"/>,
        /// or no <see cref="GeometryResult.StlPath"/> at all): unchanged legacy behaviour — the primary
        /// <see cref="GeometryResult.SurfacePatches"/> (internal flows) or the primary STL, and <see cref="GeometryResult.FluidSeedPoint"/>.</item>
        /// <item>Stage override (<see cref="MeshRequest.GeometryPath"/> is an existing STL different from
        /// <see cref="GeometryResult.StlPath"/>): the stage STL wins. Patches come from the sidecar
        /// <c>&lt;stem&gt;.patches.json</c> next to it (flat <c>{"inlet": "a.stl", ...}</c> or
        /// <c>{"Patches": {...}, "FluidSeedPoint": [x, y, z]}</c>; relative paths are resolved against the STL folder), else
        /// from the named solids of an ASCII multi-solid stage STL (≥ 2 solids). The seed point comes from
        /// <c>&lt;stem&gt;.seed.json</c> (<c>[x, y, z]</c> or <c>{"FluidSeedPoint": [x, y, z]}</c>, geometry units), else from
        /// the patches sidecar, else from <see cref="GeometryResult.FluidSeedPoint"/>, else the bounding-box centre.</item>
        /// <item>Fallback: an internal-flow stage STL without patch information while the primary geometry has patches
        /// cannot provide inlet/outlet patches; the primary patches are kept and a warning names the expected sidecar.
        /// Without primary patches (or for External3D) the stage STL is meshed as the single wall surface.</item>
        /// </list>
        /// </summary>
        internal static StageGeometrySource ResolveStageGeometrySource(MeshRequest request, bool isExternal)
        {
            GeometryResult? geometry = request.Geometry;
            string? primaryStl = geometry?.StlPath;
            string? stagePath = request.GeometryPath;
            IReadOnlyDictionary<string, string>? primaryPatches =
                !isExternal && geometry != null && geometry.HasSurfacePatches ? geometry.SurfacePatches : null;

            bool isOverride = !string.IsNullOrWhiteSpace(stagePath)
                && !string.IsNullOrWhiteSpace(primaryStl)
                && File.Exists(stagePath)
                && !SamePath(stagePath, primaryStl);

            if (!isOverride)
            {
                string? stl = !string.IsNullOrWhiteSpace(primaryStl) ? primaryStl : stagePath;
                return new StageGeometrySource(stl, primaryPatches, geometry?.FluidSeedPoint, false, "primary geometry");
            }

            string stageStl = stagePath!;
            Dictionary<string, string>? sidecarPatches = null;
            Vector3? sidecarSeed = null;
            if (!isExternal)
            {
                string patchesJson = SidecarPath(stageStl, ".patches.json");
                if (File.Exists(patchesJson))
                    (sidecarPatches, sidecarSeed) = ReadPatchesSidecar(patchesJson);
            }

            string seedJson = SidecarPath(stageStl, ".seed.json");
            if (File.Exists(seedJson) && ReadSeedSidecar(seedJson) is Vector3 explicitSeed)
                sidecarSeed = explicitSeed;

            Vector3? seed = sidecarSeed ?? geometry?.FluidSeedPoint;

            if (sidecarPatches is { Count: > 0 })
                return new StageGeometrySource(stageStl, sidecarPatches, seed, true, $"stage geometry '{stageStl}' with patches sidecar");

            if (!isExternal && IsMultiSolidStl(stageStl))
                return new StageGeometrySource(stageStl, null, seed, true, $"stage geometry '{stageStl}' (multi-solid patches)");

            if (primaryPatches != null)
            {
                SimulationLog.Warning(
                    $"[OpenFOAM] Stage InputGeometry '{stageStl}' differs from the primary geometry but has no patch information "
                    + $"('{Path.GetFileName(SidecarPath(stageStl, ".patches.json"))}' or a multi-solid ASCII STL); "
                    + "using the primary geometry's surface patches instead.");
                return new StageGeometrySource(primaryStl, primaryPatches, geometry?.FluidSeedPoint, false, "primary patches (stage fallback)");
            }

            return new StageGeometrySource(stageStl, null, seed, true, $"stage geometry '{stageStl}'");
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return string.Equals(a, b, StringComparison.Ordinal);
            }
        }

        private static string SidecarPath(string stlPath, string suffix)
            => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stlPath)) ?? string.Empty,
                Path.GetFileNameWithoutExtension(stlPath) + suffix);

        private static (Dictionary<string, string>? Patches, Vector3? Seed) ReadPatchesSidecar(string jsonPath)
        {
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(jsonPath)) is not System.Text.Json.Nodes.JsonObject root)
                    return (null, null);

                System.Text.Json.Nodes.JsonObject patchObject = root;
                Vector3? seed = null;
                foreach (var kvp in root)
                {
                    if (kvp.Key.Equals("Patches", StringComparison.OrdinalIgnoreCase) && kvp.Value is System.Text.Json.Nodes.JsonObject nested)
                        patchObject = nested;
                    else if (kvp.Key.Equals("FluidSeedPoint", StringComparison.OrdinalIgnoreCase))
                        seed = ParseVector(kvp.Value);
                }

                string baseDir = Path.GetDirectoryName(Path.GetFullPath(jsonPath)) ?? string.Empty;
                var patches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in patchObject)
                {
                    if (kvp.Key.Equals("FluidSeedPoint", StringComparison.OrdinalIgnoreCase)) continue;
                    if (kvp.Value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? rel) && !string.IsNullOrWhiteSpace(rel))
                        patches[kvp.Key.Trim()] = Path.IsPathRooted(rel) ? rel : Path.Combine(baseDir, rel);
                }
                return (patches, seed);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                SimulationLog.Warning($"[OpenFOAM] Ignoring unreadable patches sidecar '{jsonPath}': {ex.Message}");
                return (null, null);
            }
        }

        private static Vector3? ReadSeedSidecar(string jsonPath)
        {
            try
            {
                System.Text.Json.Nodes.JsonNode? root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(jsonPath));
                if (root is System.Text.Json.Nodes.JsonObject obj)
                {
                    foreach (var kvp in obj)
                        if (kvp.Key.Equals("FluidSeedPoint", StringComparison.OrdinalIgnoreCase))
                            return ParseVector(kvp.Value);
                    return null;
                }
                return ParseVector(root);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                SimulationLog.Warning($"[OpenFOAM] Ignoring unreadable seed sidecar '{jsonPath}': {ex.Message}");
                return null;
            }
        }

        private static Vector3? ParseVector(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is not System.Text.Json.Nodes.JsonArray arr || arr.Count != 3) return null;
            var c = new float[3];
            for (int i = 0; i < 3; i++)
            {
                if (arr[i] is not System.Text.Json.Nodes.JsonValue v || !v.TryGetValue(out double d) || !double.IsFinite(d))
                    return null;
                c[i] = (float)d;
            }
            return new Vector3(c[0], c[1], c[2]);
        }

        private static bool IsMultiSolidStl(string stlPath)
        {
            try
            {
                return File.Exists(stlPath)
                    && IsLikelyAsciiStl(stlPath)
                    && StlWriter.ReadAsciiSolidNames(stlPath)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count() >= 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Triangles of each named <c>solid</c> block of an ASCII multi-solid STL (same-named blocks are merged).</summary>
        private static Dictionary<string, List<StlTriangle>> ReadAsciiSolids(string stlPath)
        {
            var solids = new Dictionary<string, List<StlTriangle>>(StringComparer.OrdinalIgnoreCase);
            List<StlTriangle>? current = null;
            var verts = new List<Vector3>(3);
            foreach (string rawLine in File.ReadLines(stlPath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("solid", StringComparison.OrdinalIgnoreCase) && (line.Length == 5 || char.IsWhiteSpace(line[5])))
                {
                    string name = line.Length > 5 ? line.Substring(5).Trim() : string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) name = "wall";
                    if (!solids.TryGetValue(name, out current))
                        solids[name] = current = new List<StlTriangle>();
                    verts.Clear();
                    continue;
                }
                if (current == null || !line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                    float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    verts.Add(new Vector3(x, y, z));
                    if (verts.Count == 3)
                    {
                        current.Add(new StlTriangle(verts[0], verts[1], verts[2]));
                        verts.Clear();
                    }
                }
            }
            return solids.Where(kvp => kvp.Value.Count > 0).ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
        }

        private static Dictionary<string, IReadOnlyList<StlTriangle>> LoadAndScalePatches(
            StageGeometrySource source,
            OpenFoamOptions options,
            float scaleToMeters,
            bool isExternal,
            string wallName,
            out bool bodyCutBySymmetry)
        {
            var result = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase);
            bodyCutBySymmetry = false;

            if (source.IsStageOverride)
                SimulationLog.Detail($"[OpenFOAM] Case geometry: {source.Description}.");

            if (!isExternal && source.SurfacePatches is { Count: > 0 } patches)
            {
                foreach (KeyValuePair<string, string> kvp in patches)
                {
                    IReadOnlyList<StlTriangle> raw = ReadTrianglesAny(kvp.Value);
                    result[kvp.Key.Trim()] = ScaleTriangles(raw, scaleToMeters);
                }
                return result;
            }

            if (!isExternal && source.IsStageOverride && !string.IsNullOrWhiteSpace(source.StlPath) && IsMultiSolidStl(source.StlPath))
            {
                foreach (KeyValuePair<string, List<StlTriangle>> kvp in ReadAsciiSolids(source.StlPath))
                    result[kvp.Key] = ScaleTriangles(kvp.Value, scaleToMeters);
                if (result.Count > 0)
                    return result;
            }

            string? stlPath = source.StlPath;

            if (string.IsNullOrWhiteSpace(stlPath) || !File.Exists(stlPath))
                throw new FileNotFoundException($"Geometry STL file not found for OpenFOAM case: '{stlPath}'.", stlPath);

            IReadOnlyList<StlTriangle> triangles = ReadTrianglesAny(stlPath);
            if (isExternal)
            {
                SymmetryAxis symAxis = StlHalfClipper.ParseConfigValue(options.SymmetryPlane);
                if (symAxis != SymmetryAxis.None)
                {
                    HalfClipResult clipped = StlHalfClipper.ClipToHalfSpace(triangles, symAxis);
                    bodyCutBySymmetry = clipped.InputWasFullBody;
                    if (clipped.HalfTriangles.Count > 0)
                        triangles = clipped.HalfTriangles;
                }
            }

            result[wallName] = ScaleTriangles(triangles, scaleToMeters);
            return result;
        }

        /// <summary>Reads binary or ASCII STL triangles cleanly.</summary>
        public static IReadOnlyList<StlTriangle> ReadTrianglesAny(string stlPath)
        {
            if (string.IsNullOrWhiteSpace(stlPath))
                throw new ArgumentException("STL path must not be empty.", nameof(stlPath));
            if (!File.Exists(stlPath))
                throw new FileNotFoundException("STL file not found.", stlPath);

            byte[] headerBytes = new byte[Math.Min(80, new FileInfo(stlPath).Length)];
            using (FileStream fs = File.OpenRead(stlPath))
            {
                _ = fs.Read(headerBytes, 0, headerBytes.Length);
            }

            string headerText = Encoding.ASCII.GetString(headerBytes).TrimStart();
            if (headerText.StartsWith("solid", StringComparison.OrdinalIgnoreCase) && IsLikelyAsciiStl(stlPath))
            {
                return ReadAsciiTriangles(stlPath);
            }

            IReadOnlyList<StlTriangle> binary = StlWriter.ReadTriangles(stlPath);
            return binary.Count > 0 ? binary : ReadAsciiTriangles(stlPath);
        }

        private static bool IsLikelyAsciiStl(string stlPath)
        {
            long length = new FileInfo(stlPath).Length;
            if (length >= 84)
            {
                using var br = new BinaryReader(File.OpenRead(stlPath));
                br.BaseStream.Seek(80, SeekOrigin.Begin);
                uint triCount = br.ReadUInt32();
                if (length == 84L + (long)triCount * 50L)
                    return false;
            }
            return true;
        }

        private static IReadOnlyList<StlTriangle> ReadAsciiTriangles(string stlPath)
        {
            var triangles = new List<StlTriangle>();
            var verts = new List<Vector3>(3);

            foreach (string rawLine in File.ReadLines(stlPath))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                    float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    verts.Add(new Vector3(x, y, z));
                    if (verts.Count == 3)
                    {
                        triangles.Add(new StlTriangle(verts[0], verts[1], verts[2]));
                        verts.Clear();
                    }
                }
            }

            return triangles;
        }

        private static IReadOnlyList<StlTriangle> ScaleTriangles(IReadOnlyList<StlTriangle> triangles, float scale)
        {
            if (MathF.Abs(scale - 1.0f) < 1e-7f)
                return triangles;

            var scaled = new StlTriangle[triangles.Count];
            for (int i = 0; i < triangles.Count; i++)
            {
                StlTriangle t = triangles[i];
                scaled[i] = new StlTriangle(t.A * scale, t.B * scale, t.C * scale);
            }
            return scaled;
        }

        private static (Vector3 Min, Vector3 Max) ComputeBounds(IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> patches)
        {
            Vector3 min = new(float.MaxValue);
            Vector3 max = new(float.MinValue);
            bool any = false;

            foreach (IReadOnlyList<StlTriangle> tris in patches.Values)
            {
                foreach (StlTriangle t in tris)
                {
                    any = true;
                    min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                    max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
                }
            }

            return any ? (min, max) : (Vector3.Zero, Vector3.One);
        }

        private static Vector3 ResolveLocationInMesh(
            StageGeometrySource source,
            OpenFoamOptions options,
            bool isExternal,
            float scaleToMeters,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> scaledPatches,
            Vector3 bodyMin,
            Vector3 bodyMax,
            SymmetryAxis symAxis)
        {
            if (!isExternal && source.FluidSeedPoint is Vector3 seed)
            {
                return seed * scaleToMeters;
            }

            if (isExternal)
            {
                Vector3 size = bodyMax - bodyMin;
                float lenX = MathF.Max(size.X, 1e-3f);
                float xUp = bodyMin.X - MathF.Max(options.TunnelUpstreamFactor, 1.0f) * lenX;
                float xSample = 0.5f * (xUp + bodyMin.X);
                float ySample = symAxis == SymmetryAxis.Y0
                    ? bodyMax.Y + MathF.Max(size.Y, lenX * 0.25f) * 0.5f
                    : 0.5f * (bodyMin.Y + bodyMax.Y);
                float zSample = symAxis == SymmetryAxis.Z0
                    ? bodyMax.Z + MathF.Max(size.Z, lenX * 0.25f) * 0.5f
                    : 0.5f * (bodyMin.Z + bodyMax.Z);
                return new Vector3(xSample, ySample, zSample);
            }

            // Fallback for internal flows without explicit FluidSeedPoint: center of scaled bounding box.
            if (scaledPatches.Count > 0)
                return 0.5f * (bodyMin + bodyMax);

            return Vector3.Zero;
        }

        /// <summary>
        /// Computes the unit inflow velocity direction vector in SI coordinates.
        /// For <c>Internal3D</c>, negates the area-weighted outward normal of the <c>inlet</c> STL patch.
        /// </summary>
        public static Vector3 ResolveInletDirection(
            OpenFoamOptions options,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> patches,
            string inletPatchName,
            bool isExternal)
        {
            if (options.InletDirection != null && options.InletDirection.Length == 3)
            {
                var explicitDir = new Vector3(
                    options.InletDirection[0],
                    options.InletDirection[1],
                    options.InletDirection[2]);
                float len = explicitDir.Length();
                if (float.IsFinite(len) && len > 1e-6f)
                    return explicitDir / len;
            }

            if (!isExternal && patches.TryGetValue(inletPatchName, out IReadOnlyList<StlTriangle>? inletTris) && inletTris.Count > 0)
            {
                Vector3 weightedNormal = Vector3.Zero;
                foreach (StlTriangle tri in inletTris)
                {
                    // Cross product magnitude is 2 * area and points along the outward triangle normal.
                    weightedNormal += Vector3.Cross(tri.B - tri.A, tri.C - tri.A);
                }

                if (weightedNormal.LengthSquared() > 1e-18f)
                {
                    Vector3 dir = -Vector3.Normalize(weightedNormal);
                    return new Vector3(
                        MathF.Abs(dir.X) < 1e-6f ? 0f : dir.X,
                        MathF.Abs(dir.Y) < 1e-6f ? 0f : dir.Y,
                        MathF.Abs(dir.Z) < 1e-6f ? 0f : dir.Z);
                }
            }

            if (isExternal && MathF.Abs(options.AngleOfAttackDeg) > 1e-6f)
            {
                float rad = options.AngleOfAttackDeg * (MathF.PI / 180.0f);
                return Vector3.Normalize(new Vector3(MathF.Cos(rad), 0f, MathF.Sin(rad)));
            }

            return Vector3.UnitX;
        }

        /// <summary>
        /// Nominal inlet area (m²) from the geometry metric <c>PortArea_&lt;inlet&gt;</c>; 0 when the geometry does not
        /// declare it or it does not plausibly match the patch (ratio outside 0.95..1.25, e.g. a non-circular port).
        /// </summary>
        internal static float ResolveNominalInletArea(
            GeometryResult? geometry, string inletName, float patchAreaM2, float scaleToMeters)
        {
            if (geometry == null || patchAreaM2 <= 1e-12f) return 0f;

            foreach (var kvp in geometry.Metrics)
            {
                if (!kvp.Key.Equals($"PortArea_{inletName}", StringComparison.OrdinalIgnoreCase)) continue;

                float nominal = kvp.Value * scaleToMeters * scaleToMeters;
                float ratio = nominal / patchAreaM2;
                return float.IsFinite(ratio) && ratio is >= 0.95f and <= 1.25f ? nominal : 0f;
            }

            return 0f;
        }

        /// <summary>
        /// Smallest nominal area (m²) of inlet and outlets; the meshed patch area replaces a missing or implausible nominal value.
        /// Basis of <see cref="OpenFoamOptions.CellsPerSmallestPort"/>.
        /// <para>
        /// ISO4401 bug #5: a patch can merge several separate openings (e.g. collector <c>inlet</c> = caps T1 + T2). Such a
        /// patch is split into edge-connected triangle components (shared vertices, tolerance 1e-6 × patch diagonal) and the
        /// smallest component area is used instead of the summed patch area (the nominal <c>PortArea_&lt;port&gt;</c>
        /// metric describes the whole patch and is then not used). Components below
        /// <see cref="MinPortComponentAreaFraction"/> of the patch area are treated as stray facets and ignored.
        /// </para>
        /// </summary>
        internal static float ResolveSmallestPortArea(
            GeometryResult? geometry,
            string inletName,
            IEnumerable<string> outletPatchNames,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> patches,
            float scaleToMeters)
        {
            float smallest = float.PositiveInfinity;
            foreach (string port in outletPatchNames.Prepend(inletName))
            {
                float patch = ComputePatchArea(patches, port);
                float area;
                IReadOnlyList<double> components = patches.TryGetValue(port, out IReadOnlyList<StlTriangle>? tris)
                    ? ComputeConnectedComponentAreas(tris)
                    : Array.Empty<double>();
                if (components.Count > 1)
                {
                    area = (float)components.Min();
                }
                else
                {
                    float nominal = ResolveNominalInletArea(geometry, port, patch, scaleToMeters);
                    area = nominal > 0f ? nominal : patch;
                }
                if (area > 1e-12f) smallest = MathF.Min(smallest, area);
            }
            return float.IsFinite(smallest) ? smallest : 0f;
        }

        /// <summary>Components smaller than this fraction of the whole patch area are ignored by <see cref="ComputeConnectedComponentAreas"/>.</summary>
        internal const double MinPortComponentAreaFraction = 1e-3;

        /// <summary>
        /// Areas of the edge-connected triangle components of a patch (vertices welded with 1e-6 × patch bounding-box
        /// diagonal), sorted ascending; components below <see cref="MinPortComponentAreaFraction"/> of the total are dropped.
        /// </summary>
        internal static IReadOnlyList<double> ComputeConnectedComponentAreas(IReadOnlyList<StlTriangle> tris)
        {
            if (tris == null || tris.Count == 0) return Array.Empty<double>();

            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (StlTriangle t in tris)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            double tol = Math.Max(1e-6 * Vector3.Distance(min, max), 1e-12);
            double inv = 1.0 / tol;

            var vertexIds = new Dictionary<(long, long, long), int>(tris.Count * 3);
            var parent = new List<int>(tris.Count * 3);
            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            int Id(Vector3 p)
            {
                var key = ((long)Math.Round(p.X * inv), (long)Math.Round(p.Y * inv), (long)Math.Round(p.Z * inv));
                if (!vertexIds.TryGetValue(key, out int id))
                {
                    id = parent.Count;
                    vertexIds[key] = id;
                    parent.Add(id);
                }
                return id;
            }
            void Union(int a, int b)
            {
                int ra = Find(a), rb = Find(b);
                if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
            }

            var triVertex = new int[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                int a = Id(t.A), b = Id(t.B), c = Id(t.C);
                Union(a, b);
                Union(b, c);
                triVertex[i] = a;
            }

            var areas = new Dictionary<int, double>();
            double total = 0.0;
            for (int i = 0; i < tris.Count; i++)
            {
                StlTriangle t = tris[i];
                double area = 0.5 * Vector3.Cross(t.B - t.A, t.C - t.A).Length();
                total += area;
                int root = Find(triVertex[i]);
                areas[root] = areas.TryGetValue(root, out double acc) ? acc + area : area;
            }

            return areas.Values
                .Where(a => a > MinPortComponentAreaFraction * total)
                .OrderBy(a => a)
                .ToList();
        }

        private static float ComputePatchArea(IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> patches, string patchName)
        {
            if (!patches.TryGetValue(patchName, out IReadOnlyList<StlTriangle>? tris) || tris.Count == 0)
                return 0f;

            double area = 0.0;
            foreach (StlTriangle tri in tris)
            {
                area += 0.5 * Vector3.Cross(tri.B - tri.A, tri.C - tri.A).Length();
            }
            return (float)area;
        }

        internal static float ResolveReferenceAreaM2(
            OpenFoamOptions options,
            ModelRecord? record,
            Vector3 bodyMin,
            Vector3 bodyMax,
            SymmetryAxis symAxis,
            bool bodyCutBySymmetry = true)
        {
            // The full-body reference area is halved only when the symmetry plane actually cuts the body (half model of
            // a symmetric body). A body lying entirely on one side, e.g. a mast standing on a Z0 ground plane, is
            // simulated completely, so its coefficients refer to its full projected area (Phase 5.1 WP8).
            bool halve = symAxis != SymmetryAxis.None && bodyCutBySymmetry;
            if (options.ReferenceArea > 0f && float.IsFinite(options.ReferenceArea))
                return halve ? options.ReferenceArea * 0.5f : options.ReferenceArea;

            if (record != null && !string.IsNullOrWhiteSpace(options.ReferenceAreaMetric) &&
                record.PassiveParameters.TryGetValue(options.ReferenceAreaMetric, out float mm2) &&
                float.IsFinite(mm2) && mm2 > 0f)
            {
                float areaM2 = mm2 * 1e-6f;
                return halve ? areaM2 * 0.5f : areaM2;
            }

            Vector3 size = bodyMax - bodyMin;
            float boxArea = MathF.Max(size.Y * size.Z, 1e-6f);
            return boxArea;
        }

        private static (Vector3 BoxMin, Vector3 BoxMax) ComputeBlockMeshBounds(
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            Vector3 bodyMin,
            Vector3 bodyMax,
            float diagM,
            float cellSizeM)
        {
            if (isExternal)
            {
                Vector3 size = bodyMax - bodyMin;
                float lenX = MathF.Max(size.X, 1e-3f);
                float latY = MathF.Max(size.Y, lenX * 0.25f) * MathF.Max(options.TunnelLateralFactor, 1.0f);
                float latZ = MathF.Max(size.Z, lenX * 0.25f) * MathF.Max(options.TunnelLateralFactor, 1.0f);

                var boxMin = new Vector3(
                    bodyMin.X - MathF.Max(options.TunnelUpstreamFactor, 1.0f) * lenX,
                    symAxis == SymmetryAxis.Y0 ? 0.0f : bodyMin.Y - latY,
                    symAxis == SymmetryAxis.Z0 ? 0.0f : bodyMin.Z - latZ);
                var boxMax = new Vector3(
                    bodyMax.X + MathF.Max(options.TunnelDownstreamFactor, 2.0f) * lenX,
                    bodyMax.Y + latY,
                    bodyMax.Z + latZ);
                return (boxMin, boxMax);
            }

            float pad = MathF.Max(2.5f * cellSizeM, 0.05f * diagM);
            return (bodyMin - new Vector3(pad), bodyMax + new Vector3(pad));
        }

        private static void WriteBlockMeshDict(
            string caseDir,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            Vector3 bodyMin,
            Vector3 bodyMax,
            float diagM,
            float cellSizeM,
            string inletName,
            string outletName)
        {
            (Vector3 boxMin, Vector3 boxMax) = ComputeBlockMeshBounds(
                options, isExternal, symAxis, bodyMin, bodyMax, diagM, cellSizeM);

            Vector3 span = boxMax - boxMin;
            int nx = Math.Max(4, (int)MathF.Ceiling(span.X / cellSizeM));
            int ny = Math.Max(4, (int)MathF.Ceiling(span.Y / cellSizeM));
            int nz = Math.Max(4, (int)MathF.Ceiling(span.Z / cellSizeM));

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "blockMeshDict");
            sb.AppendLine("scale   1;");
            sb.AppendLine();
            sb.AppendLine("vertices");
            sb.AppendLine("(");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMin.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMin.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMax.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMax.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMin.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMin.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMax.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMax.Y)} {F(boxMax.Z)})");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("blocks");
            sb.AppendLine("(");
            sb.AppendLine($"    hex (0 1 2 3 4 5 6 7) ({nx} {ny} {nz}) simpleGrading (1 1 1)");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("edges");
            sb.AppendLine("(");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("boundary");
            sb.AppendLine("(");

            if (isExternal)
            {
                sb.AppendLine($"    {inletName}");
                sb.AppendLine("    {");
                sb.AppendLine("        type patch;");
                sb.AppendLine("        faces ( (0 4 7 3) );");
                sb.AppendLine("    }");
                sb.AppendLine($"    {outletName}");
                sb.AppendLine("    {");
                sb.AppendLine("        type patch;");
                sb.AppendLine("        faces ( (1 2 6 5) );");
                sb.AppendLine("    }");

                if (symAxis == SymmetryAxis.Y0)
                {
                    sb.AppendLine("    symmetry");
                    sb.AppendLine("    {");
                    sb.AppendLine("        type symmetry;");
                    sb.AppendLine("        faces ( (0 1 5 4) );");
                    sb.AppendLine("    }");
                    sb.AppendLine("    freestream");
                    sb.AppendLine("    {");
                    sb.AppendLine("        type patch;");
                    sb.AppendLine("        faces ( (3 7 6 2) (0 3 2 1) (4 5 6 7) );");
                    sb.AppendLine("    }");
                }
                else if (symAxis == SymmetryAxis.Z0)
                {
                    sb.AppendLine("    symmetry");
                    sb.AppendLine("    {");
                    sb.AppendLine("        type symmetry;");
                    sb.AppendLine("        faces ( (0 3 2 1) );");
                    sb.AppendLine("    }");
                    sb.AppendLine("    freestream");
                    sb.AppendLine("    {");
                    sb.AppendLine("        type patch;");
                    sb.AppendLine("        faces ( (4 5 6 7) (0 1 5 4) (3 7 6 2) );");
                    sb.AppendLine("    }");
                }
                else
                {
                    sb.AppendLine("    freestream");
                    sb.AppendLine("    {");
                    sb.AppendLine("        type patch;");
                    sb.AppendLine("        faces ( (0 1 5 4) (3 7 6 2) (0 3 2 1) (4 5 6 7) );");
                    sb.AppendLine("    }");
                }
            }
            else
            {
                sb.AppendLine("    background");
                sb.AppendLine("    {");
                sb.AppendLine("        type patch;");
                sb.AppendLine("        faces");
                sb.AppendLine("        (");
                sb.AppendLine("            (0 4 7 3)");
                sb.AppendLine("            (1 2 6 5)");
                sb.AppendLine("            (0 1 5 4)");
                sb.AppendLine("            (3 7 6 2)");
                sb.AppendLine("            (0 3 2 1)");
                sb.AppendLine("            (4 5 6 7)");
                sb.AppendLine("        );");
                sb.AppendLine("    }");
            }

            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("mergePatchPairs");
            sb.AppendLine("(");
            sb.AppendLine(");");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/blockMeshDict", sb.ToString(), options);
        }

        private static void WriteZeroFields(
            string caseDir,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix,
            Vector3 inletDirection,
            float inletAreaM2,
            float nominalInletAreaM2)
        {
            float speed = ResolveEffectiveSpeed(options, inletAreaM2);

            Vector3 uVec = inletDirection * speed;
            string uVecStr = $"({F(uVec.X)} {F(uVec.Y)} {F(uVec.Z)})";

            WritePressureField(caseDir, options, isExternal, symAxis, patchNames, inletName, outletPrefix);
            WriteVelocityField(caseDir, options, isExternal, symAxis, patchNames, inletName, outletPrefix, uVecStr,
                nominalInletAreaM2 > 0f && options.InletDirection is not { Length: 3 } ? speed * nominalInletAreaM2 : 0f);

            string turb = (options.TurbulenceModel ?? "kOmegaSST").Trim();
            if (turb.Equals("laminar", StringComparison.OrdinalIgnoreCase))
                return;

            (double kVal, double omegaVal, double epsilonVal, double nuTildaVal) =
                ComputeInflowTurbulence(options, isExternal, speed, inletAreaM2);

            if (turb.Equals("SpalartAllmaras", StringComparison.OrdinalIgnoreCase))
            {
                WriteScalarTurbulenceField(
                    caseDir, options, "0/nuTilda", "nuTilda", "[0 2 -1 0 0 0 0]",
                    nuTildaVal, "fixedValue", $"uniform {F(0.0)}",
                    isExternal, symAxis, patchNames, inletName, outletPrefix);
            }
            else if (turb.Equals("kEpsilon", StringComparison.OrdinalIgnoreCase))
            {
                WriteScalarTurbulenceField(
                    caseDir, options, "0/k", "k", "[0 2 -2 0 0 0 0]",
                    kVal, "kqRWallFunction", $"uniform {F(kVal)}",
                    isExternal, symAxis, patchNames, inletName, outletPrefix);
                WriteScalarTurbulenceField(
                    caseDir, options, "0/epsilon", "epsilon", "[0 2 -3 0 0 0 0]",
                    epsilonVal, "epsilonWallFunction", $"uniform {F(epsilonVal)}",
                    isExternal, symAxis, patchNames, inletName, outletPrefix);
            }
            else
            {
                string kWallType = options.TargetYPlus <= 5.0f ? "kLowReWallFunction" : "kqRWallFunction";
                WriteScalarTurbulenceField(
                    caseDir, options, "0/k", "k", "[0 2 -2 0 0 0 0]",
                    kVal, kWallType, $"uniform {F(kVal)}",
                    isExternal, symAxis, patchNames, inletName, outletPrefix);
                WriteScalarTurbulenceField(
                    caseDir, options, "0/omega", "omega", "[0 0 -1 0 0 0 0]",
                    omegaVal, "omegaWallFunction", $"uniform {F(omegaVal)}",
                    isExternal, symAxis, patchNames, inletName, outletPrefix);
            }

            WriteNutField(caseDir, options, turb, isExternal, symAxis, patchNames, inletName, outletPrefix);
        }

        private static void WritePressureField(
            string caseDir,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix)
        {
            string pOut = F(options.OutletPressure);
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "volScalarField", "0", "p");
            sb.AppendLine("dimensions      [0 2 -2 0 0 0 0];");
            sb.AppendLine();
            sb.AppendLine($"internalField   uniform {pOut};");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");

            foreach (string patch in patchNames)
            {
                sb.AppendLine($"    {patch}");
                sb.AppendLine("    {");
                if (patch.Equals(inletName, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            zeroGradient;");
                }
                else if (patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            fixedValue;");
                    sb.AppendLine($"        value           uniform {pOut};");
                }
                else
                {
                    sb.AppendLine("        type            zeroGradient;");
                }
                sb.AppendLine("    }");
            }

            if (isExternal)
            {
                AppendExternalOuterBoundary(sb, "freestream", "zeroGradient", symAxis, "symmetry");
            }

            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "0/p", sb.ToString(), options);
        }

        /// <summary>Frictionless plane of an internal domain (patch name starts with <c>slip</c>): slip condition, no wall distance, no layers.</summary>
        internal static bool IsSlipPatch(string patch) => patch.StartsWith("slip", StringComparison.OrdinalIgnoreCase);

        private static void WriteVelocityField(
            string caseDir,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix,
            string uVecStr,
            float nominalFlowRateM3S)
        {
            string cond = (options.InletCondition ?? "Velocity").Trim();
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "volVectorField", "0", "U");
            sb.AppendLine("dimensions      [0 1 -1 0 0 0 0];");
            sb.AppendLine();
            sb.AppendLine($"internalField   uniform {uVecStr};");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");

            foreach (string patch in patchNames)
            {
                sb.AppendLine($"    {patch}");
                sb.AppendLine("    {");
                if (patch.Equals(inletName, StringComparison.OrdinalIgnoreCase))
                {
                    if (cond.Equals("VolumetricFlowRate", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine("        type            flowRateInletVelocity;");
                        sb.AppendLine($"        volumetricFlowRate constant {F(options.InletVolumetricFlowRate)};");
                        sb.AppendLine("        value           uniform (0 0 0);");
                    }
                    else if (cond.Equals("MassFlowRate", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine("        type            flowRateInletVelocity;");
                        sb.AppendLine($"        massFlowRate    constant {F(options.InletMassFlowRate)};");
                        sb.AppendLine($"        rhoInlet        {F(options.Density)};");
                        sb.AppendLine("        value           uniform (0 0 0);");
                    }
                    else if (nominalFlowRateM3S > 0f)
                    {
                        // Mean velocity in the nominal port section: the meshed patch is a few percent smaller
                        // (bevelled voxel rim), so a fixed velocity would deliver too little flow.
                        sb.AppendLine("        type            flowRateInletVelocity;");
                        sb.AppendLine($"        volumetricFlowRate constant {F(nominalFlowRateM3S)};");
                        sb.AppendLine("        value           uniform (0 0 0);");
                    }
                    else
                    {
                        sb.AppendLine("        type            fixedValue;");
                        sb.AppendLine($"        value           uniform {uVecStr};");
                    }
                }
                else if (patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            inletOutlet;");
                    sb.AppendLine("        inletValue      uniform (0 0 0);");
                    sb.AppendLine("        value           uniform (0 0 0);");
                }
                else if (IsSlipPatch(patch))
                {
                    sb.AppendLine("        type            slip;");
                }
                else
                {
                    sb.AppendLine("        type            noSlip;");
                }
                sb.AppendLine("    }");
            }

            if (isExternal)
            {
                AppendExternalOuterBoundary(sb, "freestream", "slip", symAxis, "symmetry");
            }

            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "0/U", sb.ToString(), options);
        }

        private static void WriteScalarTurbulenceField(
            string caseDir,
            OpenFoamOptions options,
            string relPath,
            string fieldObject,
            string dimensions,
            double internalVal,
            string wallType,
            string wallValue,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix)
        {
            string valStr = F(internalVal);
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "volScalarField", "0", fieldObject);
            sb.AppendLine($"dimensions      {dimensions};");
            sb.AppendLine();
            sb.AppendLine($"internalField   uniform {valStr};");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");

            foreach (string patch in patchNames)
            {
                sb.AppendLine($"    {patch}");
                sb.AppendLine("    {");
                if (patch.Equals(inletName, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            fixedValue;");
                    sb.AppendLine($"        value           uniform {valStr};");
                }
                else if (patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            inletOutlet;");
                    sb.AppendLine($"        inletValue      uniform {valStr};");
                    sb.AppendLine($"        value           uniform {valStr};");
                }
                else if (IsSlipPatch(patch))
                {
                    sb.AppendLine("        type            slip;");
                }
                else
                {
                    sb.AppendLine($"        type            {wallType};");
                    if (wallType == "omegaWallFunction")
                    {
                        // binomial (n = 2) is the OpenFOAM recommendation for automatic wall treatment. Developed pipe flow
                        // against the Superpipe data: y+ 20-40 within -4..+1 %; tanh is 6-8 % low at y+ 20-120.
                        sb.AppendLine("        blending        binomial;");
                    }
                    sb.AppendLine($"        value           {wallValue};");
                }
                sb.AppendLine("    }");
            }

            if (isExternal)
            {
                AppendExternalOuterBoundary(sb, "freestream", "slip", symAxis, "symmetry");
            }

            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, relPath, sb.ToString(), options);
        }

        private static void WriteNutField(
            string caseDir,
            OpenFoamOptions options,
            string turbulenceModel,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix)
        {
            string wallType = turbulenceModel.Equals("kOmegaSST", StringComparison.OrdinalIgnoreCase) ||
                              turbulenceModel.Equals("kOmegaSSTLM", StringComparison.OrdinalIgnoreCase) ||
                              turbulenceModel.Equals("SpalartAllmaras", StringComparison.OrdinalIgnoreCase)
                ? "nutUSpaldingWallFunction"
                : "nutkWallFunction";

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "volScalarField", "0", "nut");
            sb.AppendLine("dimensions      [0 2 -1 0 0 0 0];");
            sb.AppendLine();
            sb.AppendLine("internalField   uniform 0;");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");

            foreach (string patch in patchNames)
            {
                sb.AppendLine($"    {patch}");
                sb.AppendLine("    {");
                if (patch.Equals(inletName, StringComparison.OrdinalIgnoreCase) ||
                    patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("        type            calculated;");
                    sb.AppendLine("        value           uniform 0;");
                }
                else if (IsSlipPatch(patch))
                {
                    sb.AppendLine("        type            slip;");
                }
                else
                {
                    sb.AppendLine($"        type            {wallType};");
                    sb.AppendLine("        value           uniform 0;");
                }
                sb.AppendLine("    }");
            }

            if (isExternal)
            {
                AppendExternalOuterBoundary(sb, "freestream", "calculated;\n        value           uniform 0", symAxis, "symmetry");
            }

            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "0/nut", sb.ToString(), options);
        }

        private static void AppendExternalOuterBoundary(
            StringBuilder sb,
            string freestreamPatch,
            string freestreamBody,
            SymmetryAxis symAxis,
            string symmetryPatch)
        {
            sb.AppendLine($"    {freestreamPatch}");
            sb.AppendLine("    {");
            sb.AppendLine($"        type            {freestreamBody};");
            sb.AppendLine("    }");

            if (symAxis != SymmetryAxis.None)
            {
                sb.AppendLine($"    {symmetryPatch}");
                sb.AppendLine("    {");
                sb.AppendLine("        type            symmetry;");
                sb.AppendLine("    }");
            }
        }

        private static void WriteConstantDictionaries(string caseDir, OpenFoamOptions options)
        {
            double nu = options.DynamicViscosity / Math.Max(options.Density, 1e-6f);
            var tp = new StringBuilder();
            AppendFoamHeader(tp, "dictionary", "constant", "transportProperties");
            tp.AppendLine("transportModel  Newtonian;");
            tp.AppendLine();
            tp.AppendLine($"nu              [0 2 -1 0 0 0 0] {F(nu)};");
            AppendFoamFooter(tp);
            WriteDictionaryWithOverrides(caseDir, "constant/transportProperties", tp.ToString(), options);

            string turbModel = (options.TurbulenceModel ?? "kOmegaSST").Trim();
            var turb = new StringBuilder();
            AppendFoamHeader(turb, "dictionary", "constant", "turbulenceProperties");
            if (turbModel.Equals("laminar", StringComparison.OrdinalIgnoreCase))
            {
                turb.AppendLine("simulationType  laminar;");
            }
            else
            {
                turb.AppendLine("simulationType  RAS;");
                turb.AppendLine();
                turb.AppendLine("RAS");
                turb.AppendLine("{");
                turb.AppendLine($"    RASModel        {turbModel};");
                turb.AppendLine("    turbulence      on;");
                turb.AppendLine("    printCoeffs     on;");
                turb.AppendLine("}");
            }
            AppendFoamFooter(turb);
            WriteDictionaryWithOverrides(caseDir, "constant/turbulenceProperties", turb.ToString(), options);
        }

        private static void WriteSystemDictionaries(
            string caseDir,
            MeshRequest request,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> scaledPatches,
            string inletName,
            string outletPrefix,
            IReadOnlyList<string> outletPatches,
            string wallName,
            Vector3 locationInMesh,
            Vector3 bodyMin,
            Vector3 bodyMax,
            float diagM,
            OpenFoamMeshPlan plan,
            float referenceAreaM2,
            Vector3 inletDirection,
            IReadOnlyList<string> patchNames)
        {
            int mpiCores = Math.Max(1, request.Config.MpiCores);
            WriteControlDict(caseDir, request, options, isExternal, inletName, outletPatches, wallName, referenceAreaM2, inletDirection, patchNames, outletPrefix);
            if (OpenFoamThermalCaseWriter.IsEnabled(options))
            {
                OpenFoamThermalCaseWriter.WriteFvSchemes(caseDir, options);
                OpenFoamThermalCaseWriter.WriteFvSolution(caseDir, options);
            }
            else
            {
                WriteFvSchemes(caseDir, options);
                WriteFvSolution(caseDir, options);
            }
            WriteSurfaceFeatureExtractDict(caseDir, options);
            WriteSnappyHexMeshDict(caseDir, options, isExternal, symAxis, scaledPatches, inletName, outletPrefix, wallName, locationInMesh, bodyMin, bodyMax, diagM, mpiCores, plan);
            WriteCfMeshDict(caseDir, options, wallName, plan);
            WriteDecomposeParDict(caseDir, options, mpiCores, bodyMax - bodyMin);
        }

        private static void WriteControlDict(
            string caseDir,
            MeshRequest request,
            OpenFoamOptions options,
            bool isExternal,
            string inletName,
            IReadOnlyList<string> outletPatches,
            string wallName,
            float referenceAreaM2,
            Vector3 inletDirection,
            IReadOnlyList<string> patchNames,
            string outletPrefix)
        {
            bool thermal = OpenFoamThermalCaseWriter.IsEnabled(options);
            // buoyantSimpleFoam: monitor p_rgh (Pa) instead of the kinematic p of simpleFoam.
            string pField = thermal ? "p_rgh" : "p";
            int configuredEndTime = Math.Max(1, options.EndTime);
            int endTime = request.MaxSolverIterations.HasValue && request.MaxSolverIterations.Value > 0
                ? Math.Min(configuredEndTime, request.MaxSolverIterations.Value)
                : configuredEndTime;
            int writeInterval = Math.Clamp(options.WriteInterval, 1, endTime);

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "controlDict");
            sb.AppendLine($"application     {options.Application};");
            sb.AppendLine("startFrom       startTime;");
            sb.AppendLine("startTime       0;");
            sb.AppendLine("stopAt          endTime;");
            sb.AppendLine($"endTime         {endTime};");
            sb.AppendLine("deltaT          1;");
            sb.AppendLine("writeControl    timeStep;");
            sb.AppendLine($"writeInterval   {writeInterval};");
            sb.AppendLine("purgeWrite      2;");
            sb.AppendLine("writeFormat     ascii;");
            sb.AppendLine("writePrecision  8;");
            sb.AppendLine("writeCompression off;");
            sb.AppendLine("timeFormat      general;");
            sb.AppendLine("timePrecision   6;");
            sb.AppendLine("runTimeModifiable true;");
            sb.AppendLine();
            sb.AppendLine("functions");
            sb.AppendLine("{");

            var monitoredPatches = new List<string> { inletName };
            foreach (string outlet in outletPatches)
            {
                if (!monitoredPatches.Contains(outlet, StringComparer.OrdinalIgnoreCase))
                    monitoredPatches.Add(outlet);
            }

            // |U|^2 per cell for the mass-flux weighted total pressure (totalPressure_<patch> below).
            sb.AppendLine("    magSqrU");
            sb.AppendLine("    {");
            sb.AppendLine("        type            magSqr;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine("        field           U;");
            sb.AppendLine("        result          magSqrU;");
            sb.AppendLine("        executeControl  timeStep;");
            sb.AppendLine("        executeInterval 1;");
            sb.AppendLine("        writeControl    writeTime;");
            sb.AppendLine("    }");
            sb.AppendLine();

            foreach (string patch in monitoredPatches)
            {
                sb.AppendLine($"    pressure_{patch}");
                sb.AppendLine("    {");
                sb.AppendLine("        type            surfaceFieldValue;");
                sb.AppendLine("        libs            (fieldFunctionObjects);");
                sb.AppendLine("        writeControl    timeStep;");
                sb.AppendLine("        writeInterval   1;");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        writeFields     false;");
                sb.AppendLine("        log             true;");
                sb.AppendLine("        operation       areaAverage;");
                sb.AppendLine("        regionType      patch;");
                sb.AppendLine($"        name            {patch};");
                sb.AppendLine($"        fields          ({pField} U);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    flow_{patch}");
                sb.AppendLine("    {");
                sb.AppendLine("        type            surfaceFieldValue;");
                sb.AppendLine("        libs            (fieldFunctionObjects);");
                sb.AppendLine("        writeControl    timeStep;");
                sb.AppendLine("        writeInterval   1;");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        writeFields     false;");
                sb.AppendLine("        log             true;");
                sb.AppendLine("        operation       sum;");
                sb.AppendLine("        regionType      patch;");
                sb.AppendLine($"        name            {patch};");
                sb.AppendLine("        fields          (phi);");
                sb.AppendLine("    }");
                sb.AppendLine();
                // Mass-flux weighted p and |U|^2: p0 = p + |U|^2/2 is then the flux-averaged total pressure.
                sb.AppendLine($"    totalPressure_{patch}");
                sb.AppendLine("    {");
                sb.AppendLine("        type            surfaceFieldValue;");
                sb.AppendLine("        libs            (fieldFunctionObjects);");
                sb.AppendLine("        writeControl    timeStep;");
                sb.AppendLine("        writeInterval   1;");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        writeFields     false;");
                sb.AppendLine("        log             true;");
                sb.AppendLine("        operation       weightedAverage;");
                sb.AppendLine("        weightFields    (phi);");
                sb.AppendLine("        regionType      patch;");
                sb.AppendLine($"        name            {patch};");
                sb.AppendLine($"        fields          ({pField} magSqrU);");
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            sb.AppendLine("    yPlus");
            sb.AppendLine("    {");
            sb.AppendLine("        type            yPlus;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine("        writeControl    writeTime;");
            sb.AppendLine("        executeControl  writeTime;");
            sb.AppendLine("        writeFields     false;");
            sb.AppendLine("        log             true;");
            sb.AppendLine("    }");

            if (isExternal)
            {
                Vector3 dragDir = Vector3.Normalize(inletDirection);
                Vector3 liftDir = Vector3.Normalize(new Vector3(-dragDir.Z, 0f, dragDir.X));
                if (liftDir.LengthSquared() < 1e-6f)
                    liftDir = Vector3.UnitZ;

                sb.AppendLine();
                sb.AppendLine("    forceCoeffs");
                sb.AppendLine("    {");
                sb.AppendLine("        type            forceCoeffs;");
                sb.AppendLine("        libs            (forces);");
                sb.AppendLine("        writeControl    timeStep;");
                sb.AppendLine("        writeInterval   1;");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        log             true;");
                sb.AppendLine($"        patches         ({wallName});");
                sb.AppendLine("        rho             rhoInf;");
                sb.AppendLine($"        rhoInf          {F(options.Density)};");
                sb.AppendLine("        CofR            (0 0 0);");
                sb.AppendLine($"        liftDir         ({F(liftDir.X)} {F(liftDir.Y)} {F(liftDir.Z)});");
                sb.AppendLine($"        dragDir         ({F(dragDir.X)} {F(dragDir.Y)} {F(dragDir.Z)});");
                sb.AppendLine("        pitchAxis       (0 1 0);");
                sb.AppendLine($"        magUInf         {F(MathF.Max(options.InletVelocity, 1e-4f))};");
                sb.AppendLine($"        lRef            {F(MathF.Max(options.ReferenceLength, 1e-4f))};");
                sb.AppendLine($"        Aref            {F(MathF.Max(referenceAreaM2, 1e-6f))};");
                sb.AppendLine("    }");
            }

            if (thermal)
                OpenFoamThermalCaseWriter.AppendControlDictFunctions(sb, options, patchNames, inletName, outletPrefix, outletPatches);

            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/controlDict", sb.ToString(), options);
        }

        private static void WriteFvSchemes(string caseDir, OpenFoamOptions options)
        {
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "fvSchemes");
            sb.AppendLine("ddtSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         steadyState;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("gradSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         Gauss linear;");
            sb.AppendLine("    grad(U)         cellLimited Gauss linear 1;");
            if (options.SecondOrderTurbulence)
            {
                sb.AppendLine("    grad(k)         cellLimited Gauss linear 1;");
                sb.AppendLine("    grad(omega)     cellLimited Gauss linear 1;");
                sb.AppendLine("    grad(epsilon)   cellLimited Gauss linear 1;");
                sb.AppendLine("    grad(nuTilda)   cellLimited Gauss linear 1;");
            }
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("divSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         none;");
            sb.AppendLine("    div(phi,U)      bounded Gauss linearUpwindV grad(U);");
            if (options.SecondOrderTurbulence)
            {
                sb.AppendLine("    div(phi,k)      bounded Gauss linearUpwind grad(k);");
                sb.AppendLine("    div(phi,omega)  bounded Gauss linearUpwind grad(omega);");
                sb.AppendLine("    div(phi,epsilon) bounded Gauss linearUpwind grad(epsilon);");
                sb.AppendLine("    div(phi,nuTilda) bounded Gauss linearUpwind grad(nuTilda);");
            }
            else
            {
                sb.AppendLine("    div(phi,k)      bounded Gauss upwind;");
                sb.AppendLine("    div(phi,omega)  bounded Gauss upwind;");
                sb.AppendLine("    div(phi,epsilon) bounded Gauss upwind;");
                sb.AppendLine("    div(phi,nuTilda) bounded Gauss upwind;");
            }
            sb.AppendLine("    div((nuEff*dev2(T(grad(U))))) Gauss linear;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("laplacianSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         Gauss linear corrected;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("interpolationSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         linear;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("snGradSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         corrected;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("wallDist");
            sb.AppendLine("{");
            sb.AppendLine("    method          meshWave;");
            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/fvSchemes", sb.ToString(), options);
        }

        private static void WriteFvSolution(string caseDir, OpenFoamOptions options)
        {
            string res = F(MathF.Max(options.ResidualTarget, 1e-8f));
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "fvSolution");
            sb.AppendLine("solvers");
            sb.AppendLine("{");
            sb.AppendLine("    p");
            sb.AppendLine("    {");
            sb.AppendLine("        solver          GAMG;");
            sb.AppendLine("        smoother        GaussSeidel;");
            sb.AppendLine("        tolerance       1e-7;");
            sb.AppendLine("        relTol          0.01;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    Phi");
            sb.AppendLine("    {");
            sb.AppendLine("        $p;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    \"(U|k|omega|epsilon|nuTilda)\"");
            sb.AppendLine("    {");
            sb.AppendLine("        solver          smoothSolver;");
            sb.AppendLine("        smoother        symGaussSeidel;");
            sb.AppendLine("        tolerance       1e-7;");
            sb.AppendLine("        relTol          0.1;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("SIMPLE");
            sb.AppendLine("{");
            sb.AppendLine("    nNonOrthogonalCorrectors 1;");
            sb.AppendLine("    consistent      yes;");
            sb.AppendLine();
            sb.AppendLine("    residualControl");
            sb.AppendLine("    {");
            sb.AppendLine($"        p               {res};");
            sb.AppendLine($"        U               {res};");
            sb.AppendLine($"        \"(k|omega|epsilon|nuTilda)\" {res};");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("relaxationFactors");
            sb.AppendLine("{");
            sb.AppendLine("    equations");
            sb.AppendLine("    {");
            sb.AppendLine("        U               0.7;");
            sb.AppendLine("        k               0.7;");
            sb.AppendLine("        omega           0.7;");
            sb.AppendLine("        epsilon         0.7;");
            sb.AppendLine("        nuTilda         0.7;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/fvSolution", sb.ToString(), options);
        }

        private static void WriteSurfaceFeatureExtractDict(string caseDir, OpenFoamOptions options)
        {
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "surfaceFeatureExtractDict");
            sb.AppendLine("geometry.stl");
            sb.AppendLine("{");
            sb.AppendLine("    extractionMethod    extractFromSurface;");
            sb.AppendLine();
            sb.AppendLine("    extractFromSurfaceCoeffs");
            sb.AppendLine("    {");
            sb.AppendLine($"        includedAngle   {F(180.0f - Math.Clamp(options.FeatureAngleDeg, 5f, 175f))};");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    writeObj            yes;");
            sb.AppendLine("}");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/surfaceFeatureExtractDict", sb.ToString(), options);
        }

        /// <summary>
        /// Near-field and wake refinement boxes of an external body (flow along +X).
        /// Streamwise: near box 0.25 L upstream to 0.75 L downstream, wake box 0.5 L upstream to 3 L downstream
        /// (L = body length along X). Cross-flow, each axis on its own: the body extent in that axis plus a margin
        /// of 0.1 l (near) and 1.0 l (wake), where l = max(smaller cross-flow extent, 0.5 L) is the section scale
        /// that sets the width of the disturbed flow. A body cut by the symmetry plane is measured as its mirrored
        /// whole; the boxes then start at the plane. For a compact body (cross-flow extents equal, at least 0.5 L)
        /// this reproduces the former centre ± 0.6 / 1.5 × size boxes. The former rule used the largest cross-flow
        /// extent for both axes and centred the box on the symmetry plane, so a tall slender mast on a ground plane
        /// got a box ± its height wide in the thin direction (24 M cells at StandardFine) that still ended at
        /// 0.6 × its height.
        /// </summary>
        internal static (Vector3 NearMin, Vector3 NearMax, Vector3 WakeMin, Vector3 WakeMax) ComputeRefinementBoxes(
            Vector3 bodyMin, Vector3 bodyMax, SymmetryAxis symAxis, Vector3 domainMin, Vector3 domainMax)
        {
            Vector3 size = bodyMax - bodyMin;
            float lenX = MathF.Max(size.X, 1e-3f);
            float spanY = symAxis == SymmetryAxis.Y0
                ? 2f * MathF.Max(MathF.Abs(bodyMin.Y), MathF.Abs(bodyMax.Y))
                : size.Y;
            float spanZ = symAxis == SymmetryAxis.Z0
                ? 2f * MathF.Max(MathF.Abs(bodyMin.Z), MathF.Abs(bodyMax.Z))
                : size.Z;
            float sectionScale = MathF.Max(MathF.Min(spanY, spanZ), 0.5f * lenX);
            float nearMargin = 0.1f * sectionScale;
            float wakeMargin = 1.0f * sectionScale;

            Vector3 nearMin = Vector3.Clamp(
                new Vector3(bodyMin.X - 0.25f * lenX, bodyMin.Y - nearMargin, bodyMin.Z - nearMargin),
                domainMin, domainMax);
            Vector3 nearMax = Vector3.Clamp(
                new Vector3(bodyMax.X + 0.75f * lenX, bodyMax.Y + nearMargin, bodyMax.Z + nearMargin),
                domainMin, domainMax);
            Vector3 wakeMin = Vector3.Clamp(
                new Vector3(bodyMin.X - 0.5f * lenX, bodyMin.Y - wakeMargin, bodyMin.Z - wakeMargin),
                domainMin, domainMax);
            Vector3 wakeMax = Vector3.Clamp(
                new Vector3(bodyMax.X + 3.0f * lenX, bodyMax.Y + wakeMargin, bodyMax.Z + wakeMargin),
                domainMin, domainMax);
            return (nearMin, nearMax, wakeMin, wakeMax);
        }

        private static void WriteSnappyHexMeshDict(
            string caseDir,
            OpenFoamOptions options,
            bool isExternal,
            SymmetryAxis symAxis,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> scaledPatches,
            string inletName,
            string outletPrefix,
            string wallName,
            Vector3 locationInMesh,
            Vector3 bodyMin,
            Vector3 bodyMax,
            float diagM,
            int mpiCores,
            OpenFoamMeshPlan plan)
        {
            int levelMin = plan.LevelMin;
            int levelMax = plan.LevelMax;
            string addLayersBool = options.AddLayers ? "true" : "false";
            string relSizesBool = plan.UseRelativeLayerSizes ? "true" : "false";
            int maxLocalCells = mpiCores <= 1
                ? Math.Max(1000, Math.Max(options.MaxLocalCells, options.MaxGlobalCells))
                : Math.Max(1000, options.MaxLocalCells);

            (Vector3 boxMin, Vector3 boxMax) = ComputeBlockMeshBounds(
                options, isExternal, symAxis, bodyMin, bodyMax, diagM, plan.BaseCellSizeM);
            (Vector3 nearMin, Vector3 nearMax, Vector3 wakeMin, Vector3 wakeMax) =
                ComputeRefinementBoxes(bodyMin, bodyMax, symAxis, boxMin, boxMax);

            int wakeLevel = Math.Max(1, levelMin - 2);
            int nearLevel = Math.Max(1, levelMin - 1);

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "snappyHexMeshDict");
            sb.AppendLine("castellatedMesh true;");
            sb.AppendLine("snap            true;");
            sb.AppendLine($"addLayers       {addLayersBool};");
            sb.AppendLine();
            sb.AppendLine("geometry");
            sb.AppendLine("{");
            sb.AppendLine("    geometry.stl");
            sb.AppendLine("    {");
            sb.AppendLine("        type triSurfaceMesh;");
            sb.AppendLine("        name geometry;");
            sb.AppendLine("        regions");
            sb.AppendLine("        {");
            foreach (string patch in scaledPatches.Keys)
            {
                sb.AppendLine($"            {patch} {{ name {patch}; }}");
            }
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            if (plan.HasRefinementRegions)
            {
                sb.AppendLine("    wakeBox");
                sb.AppendLine("    {");
                sb.AppendLine("        type searchableBox;");
                sb.AppendLine($"        min ({F(wakeMin.X)} {F(wakeMin.Y)} {F(wakeMin.Z)});");
                sb.AppendLine($"        max ({F(wakeMax.X)} {F(wakeMax.Y)} {F(wakeMax.Z)});");
                sb.AppendLine("    }");
                sb.AppendLine("    nearfieldBox");
                sb.AppendLine("    {");
                sb.AppendLine("        type searchableBox;");
                sb.AppendLine($"        min ({F(nearMin.X)} {F(nearMin.Y)} {F(nearMin.Z)});");
                sb.AppendLine($"        max ({F(nearMax.X)} {F(nearMax.Y)} {F(nearMax.Z)});");
                sb.AppendLine("    }");
            }
            sb.AppendLine("};");
            sb.AppendLine();
            sb.AppendLine("castellatedMeshControls");
            sb.AppendLine("{");
            sb.AppendLine($"    maxLocalCells   {maxLocalCells};");
            sb.AppendLine($"    maxGlobalCells  {Math.Max(1000, options.MaxGlobalCells)};");
            sb.AppendLine("    minRefinementCells 10;");
            sb.AppendLine("    maxLoadUnbalance 0.10;");
            sb.AppendLine("    nCellsBetweenLevels 3;");
            sb.AppendLine();
            sb.AppendLine("    features");
            sb.AppendLine("    (");
            sb.AppendLine("        {");
            sb.AppendLine("            file \"geometry.eMesh\";");
            sb.AppendLine($"            level {levelMin};");
            sb.AppendLine("        }");
            sb.AppendLine("    );");
            sb.AppendLine();
            sb.AppendLine("    refinementSurfaces");
            sb.AppendLine("    {");
            sb.AppendLine("        geometry");
            sb.AppendLine("        {");
            sb.AppendLine($"            level ({levelMin} {levelMax});");
            sb.AppendLine("            regions");
            sb.AppendLine("            {");
            foreach (string patch in scaledPatches.Keys)
            {
                string patchType = (!isExternal &&
                    (patch.Equals(inletName, StringComparison.OrdinalIgnoreCase) ||
                     patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase) ||
                     IsSlipPatch(patch)))
                    ? "patch"
                    : "wall";
                sb.AppendLine($"                {patch}");
                sb.AppendLine("                {");
                sb.AppendLine($"                    level ({levelMin} {levelMax});");
                sb.AppendLine("                    patchInfo");
                sb.AppendLine("                    {");
                sb.AppendLine($"                        type {patchType};");
                sb.AppendLine("                    }");
                sb.AppendLine("                }");
            }
            sb.AppendLine("            }");
            sb.AppendLine("            patchInfo");
            sb.AppendLine("            {");
            sb.AppendLine("                type wall;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    resolveFeatureAngle {F(options.FeatureAngleDeg)};");
            if (plan.HasRefinementRegions)
            {
                sb.AppendLine("    refinementRegions");
                sb.AppendLine("    {");
                sb.AppendLine("        wakeBox");
                sb.AppendLine("        {");
                sb.AppendLine("            mode inside;");
                sb.AppendLine($"            levels ((1E15 {wakeLevel}));");
                sb.AppendLine("        }");
                sb.AppendLine("        nearfieldBox");
                sb.AppendLine("        {");
                sb.AppendLine("            mode inside;");
                sb.AppendLine($"            levels ((1E15 {nearLevel}));");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
            }
            else
            {
                sb.AppendLine("    refinementRegions {}");
            }
            sb.AppendLine($"    locationInMesh ({F(locationInMesh.X)} {F(locationInMesh.Y)} {F(locationInMesh.Z)});");
            sb.AppendLine("    allowFreeStandingZoneFaces true;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("snapControls");
            sb.AppendLine("{");
            sb.AppendLine("    nSmoothPatch    3;");
            sb.AppendLine("    tolerance       2.0;");
            sb.AppendLine("    nSolveIter      30;");
            sb.AppendLine("    nRelaxIter      5;");
            sb.AppendLine("    nFeatureSnapIter 10;");
            sb.AppendLine("    implicitFeatureSnap false;");
            sb.AppendLine("    explicitFeatureSnap true;");
            sb.AppendLine("    multiRegionFeatureSnap false;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("addLayersControls");
            sb.AppendLine("{");
            sb.AppendLine($"    relativeSizes   {relSizesBool};");
            sb.AppendLine("    layers");
            sb.AppendLine("    {");
            // Every fluid-side wall patch gets layers (multi-solid STLs: e.g. heated_walls AND adiabatic_walls).
            foreach (string layerPatch in ResolveWallPatchNames(scaledPatches.Keys, inletName, outletPrefix, wallName, isExternal))
            {
                sb.AppendLine($"        \"{layerPatch}\"");
                sb.AppendLine("        {");
                sb.AppendLine($"            nSurfaceLayers {Math.Max(1, plan.EffectiveLayers)};");
                sb.AppendLine("        }");
            }
            sb.AppendLine("    }");
            sb.AppendLine($"    expansionRatio  {F(plan.EffectiveExpansionRatio)};");
            if (plan.UseRelativeLayerSizes)
                sb.AppendLine($"    finalLayerThickness {F(options.FinalLayerThickness)};");
            else
                sb.AppendLine($"    firstLayerThickness {F(plan.FirstLayerThicknessM)};");
            sb.AppendLine($"    minThickness    {F(plan.MinLayerThicknessM)};");
            sb.AppendLine("    nGrow           0;");
            sb.AppendLine($"    featureAngle    {F(options.LayerFeatureAngleDeg)};");
            if (options.SlipFeatureAngle > 0f)
                sb.AppendLine($"    slipFeatureAngle {F(options.SlipFeatureAngle)};");
            sb.AppendLine($"    nRelaxIter      {Math.Max(1, options.NRelaxIter)};");
            if (options.NRelaxedIter > 0)
                sb.AppendLine($"    nRelaxedIter    {options.NRelaxedIter};");
            if (options.NMedialAxisIter > 0)
                sb.AppendLine($"    nMedialAxisIter {options.NMedialAxisIter};");
            sb.AppendLine("    nSmoothSurfaceNormals 1;");
            sb.AppendLine("    nSmoothNormals  3;");
            sb.AppendLine("    nSmoothThickness 10;");
            sb.AppendLine("    maxFaceThicknessRatio 0.5;");
            sb.AppendLine($"    maxThicknessToMedialRatio {F(options.MaxThicknessToMedialRatio)};");
            sb.AppendLine($"    minMedialAxisAngle {F(options.MinMedialAxisAngle)};");
            sb.AppendLine("    nBufferCellsNoExtrude 0;");
            sb.AppendLine("    nLayerIter      50;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("meshQualityControls");
            sb.AppendLine("{");
            sb.AppendLine($"    maxNonOrtho     {F(options.MaxNonOrthogonality)};");
            sb.AppendLine($"    maxBoundarySkewness {F(options.MaxSkewness)};");
            sb.AppendLine($"    maxInternalSkewness {F(options.MaxSkewness)};");
            sb.AppendLine("    maxConcave      80;");
            sb.AppendLine("    minVol          1e-18;");
            sb.AppendLine("    minTetQuality   -1e30;");
            sb.AppendLine("    minArea         -1;");
            sb.AppendLine("    minTwist        0.02;");
            sb.AppendLine("    minDeterminant  0.001;");
            sb.AppendLine("    minFaceWeight   0.05;");
            sb.AppendLine("    minVolRatio     0.01;");
            sb.AppendLine("    minTriangleTwist -1;");
            sb.AppendLine("    nSmoothScale    4;");
            sb.AppendLine("    errorReduction  0.75;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("mergeTolerance 1e-6;");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/snappyHexMeshDict", sb.ToString(), options);
        }

        /// <summary>
        /// Fluid-side wall patches of an internal case: every surface patch except the inlet, the outlets
        /// (<paramref name="outletPrefix"/>*) and slip patches. Falls back to <c>[wallName]</c> for external cases,
        /// single-solid STLs, or when no other patch remains.
        /// </summary>
        internal static IReadOnlyList<string> ResolveWallPatchNames(
            IEnumerable<string> patchNames,
            string inletName,
            string outletPrefix,
            string wallName,
            bool isExternal)
        {
            if (isExternal || patchNames == null)
                return new[] { wallName };

            List<string> walls = patchNames
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Where(p => !p.Equals(inletName, StringComparison.OrdinalIgnoreCase)
                            && !p.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase)
                            && !IsSlipPatch(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return walls.Count > 0 ? walls : new[] { wallName };
        }

        private static void WriteCfMeshDict(string caseDir, OpenFoamOptions options, string wallName, OpenFoamMeshPlan plan)
        {
            float maxCellSizeM = MathF.Min(plan.BaseCellSizeM, plan.TargetSurfaceCellSizeM * 4f);
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "meshDict");
            sb.AppendLine("surfaceFile     \"constant/triSurface/geometry.stl\";");
            sb.AppendLine();
            sb.AppendLine($"maxCellSize     {F(maxCellSizeM)};");
            sb.AppendLine($"boundaryCellSize {F(plan.TargetSurfaceCellSizeM)};");
            if (options.AddLayers)
            {
                float firstLayerM = plan.UseRelativeLayerSizes
                    ? plan.BaseCellSizeM * 0.1f
                    : MathF.Max(plan.FirstLayerThicknessM, 1e-6f);
                sb.AppendLine();
                sb.AppendLine("boundaryLayers");
                sb.AppendLine("{");
                sb.AppendLine("    patchBoundaryLayers");
                sb.AppendLine("    {");
                sb.AppendLine($"        {wallName}");
                sb.AppendLine("        {");
                sb.AppendLine($"            nLayers         {Math.Max(1, plan.EffectiveLayers)};");
                sb.AppendLine($"            thicknessRatio  {F(plan.EffectiveExpansionRatio)};");
                sb.AppendLine($"            maxFirstLayerThickness {F(firstLayerM)};");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/meshDict", sb.ToString(), options);
        }

        internal static (int Nx, int Ny, int Nz) FactorizeSubdomains(int mpiCores, Vector3 domainSize)
        {
            int n = Math.Max(1, mpiCores);
            if (n == 1) return (1, 1, 1);

            double lx = domainSize.X > 1e-9f && float.IsFinite(domainSize.X) ? domainSize.X : 1.0;
            double ly = domainSize.Y > 1e-9f && float.IsFinite(domainSize.Y) ? domainSize.Y : 1.0;
            double lz = domainSize.Z > 1e-9f && float.IsFinite(domainSize.Z) ? domainSize.Z : 1.0;

            int bestNx = n, bestNy = 1, bestNz = 1;
            double bestCost = double.PositiveInfinity;

            for (int nx = 1; nx <= n; nx++)
            {
                if (n % nx != 0) continue;
                int rem = n / nx;
                for (int ny = 1; ny <= rem; ny++)
                {
                    if (rem % ny != 0) continue;
                    int nz = rem / ny;
                    double cost = (nx / lx) + (ny / ly) + (nz / lz);
                    if (cost < bestCost - 1e-12 || (Math.Abs(cost - bestCost) <= 1e-12 && (nx > bestNx || (nx == bestNx && ny > bestNy))))
                    {
                        bestCost = cost;
                        bestNx = nx;
                        bestNy = ny;
                        bestNz = nz;
                    }
                }
            }

            return (bestNx, bestNy, bestNz);
        }

        private static string ResolveDecompositionMethod(string? configured)
        {
            string trimmed = (configured ?? "scotch").Trim().ToLowerInvariant();
            if (trimmed is "scotch" or "hierarchical" or "simple" or "kahip")
                return trimmed;

            SimulationLog.Warning(
                $"[OpenFOAM] Unknown DecompositionMethod '{configured}'; falling back to 'scotch'. "
                + "Valid values: scotch, hierarchical, simple, kahip.");
            return "scotch";
        }

        internal static void WriteDecomposeParDict(string caseDir, OpenFoamOptions options, int mpiCores, Vector3 domainSize = default)
        {
            int cores = Math.Max(1, mpiCores);
            string method = ResolveDecompositionMethod(options.DecompositionMethod);

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "decomposeParDict");
            sb.AppendLine($"numberOfSubdomains {cores};");
            sb.AppendLine();
            sb.AppendLine($"method          {method};");

            if (method is "hierarchical" or "simple")
            {
                (int nx, int ny, int nz) = FactorizeSubdomains(cores, domainSize);
                sb.AppendLine();
                sb.AppendLine($"{method}Coeffs");
                sb.AppendLine("{");
                sb.AppendLine($"    n               ({nx} {ny} {nz});");
                sb.AppendLine("    delta           0.001;");
                if (method == "hierarchical")
                    sb.AppendLine("    order           xyz;");
                sb.AppendLine("}");
            }

            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/decomposeParDict", sb.ToString(), options);
        }

        // ------------------------------------------------------------------ Phase 7C: multi-region CHT case generation

        /// <summary>Faces of the CHT background box (blockMesh vertex order as in <see cref="WriteBlockMeshDict"/>).</summary>
        private static readonly (string Name, string Face)[] ChtBoxFaces =
        {
            ("xmin", "(0 4 7 3)"),
            ("xmax", "(1 2 6 5)"),
            ("ymin", "(0 1 5 4)"),
            ("ymax", "(3 7 6 2)"),
            ("zmin", "(0 3 2 1)"),
            ("zmax", "(4 5 6 7)")
        };

        /// <summary>
        /// Phase 7C CHT branch of <see cref="Generate"/>: copies (and scales to meters) every region STL into
        /// <c>constant/triSurface/</c>, fills missing <c>InsidePoint</c>s from <c>&lt;stem&gt;.seed.json</c>, writes a
        /// background <c>blockMeshDict</c> flush with the overall region bounding box (outer <c>inlet</c>/<c>outlet</c>
        /// patches survive <c>splitMeshRegions</c>), <c>surfaceFeatureExtractDict</c>, the conformal multi-region
        /// <c>snappyHexMeshDict</c>, <c>decomposeParDict</c>, and the initial <c>chtMultiRegionSimpleFoam</c> case.
        /// The resolved region set is returned as <see cref="OpenFoamCaseInfo.EffectiveOptions"/>.
        /// </summary>
        private static OpenFoamCaseInfo GenerateCht(
            string caseDirectory,
            MeshRequest request,
            OpenFoamOptions options,
            ModelRecord? record)
        {
            OpenFoamOptions effective = options.Clone();
            OpenFoamChtOptions cht = effective.Cht ?? throw new InvalidOperationException("OpenFoamOptions.Cht is null.");
            if (cht.Regions == null || cht.Regions.Count < 2)
                throw new InvalidOperationException("OpenFoamChtOptions.Regions must contain at least 2 regions.");

            float safeScaleFactor = request.ScaleFactor > 0f && float.IsFinite(request.ScaleFactor) ? request.ScaleFactor : 1.0f;
            string meshUnit = request.Geometry?.MeshUnit ?? "mm";
            float unitScale = string.Equals(meshUnit.Trim(), "m", StringComparison.OrdinalIgnoreCase) ? 1.0f : 0.001f;
            float scaleToMeters = (1.0f / safeScaleFactor) * unitScale;

            IReadOnlyList<string> searchDirs = CollectChtSourceDirectories(request, record);
            int fluidCount = cht.Regions.Count(r => !r.IsSolid);
            var regionTris = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase);
            var regionSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? firstTriSurface = null;

            foreach (ChtRegionSpec region in cht.Regions)
            {
                if (string.IsNullOrWhiteSpace(region.SurfaceFile))
                    continue; // background region (cells outside every region surface)

                string? source = ResolveChtRegionStl(region, fluidCount, request, record, searchDirs);
                if (source == null)
                {
                    string searched = searchDirs.Count > 0 ? string.Join(", ", searchDirs) : "(no geometry directory)";
                    if (!region.IsSolid)
                    {
                        throw new FileNotFoundException(
                            $"{OutputConventions.ConfigTag} CHT fluid region '{region.Name}': SurfaceFile '{region.SurfaceFile}' was not found "
                            + $"(searched geometry artifacts 'geometry.{region.Name}', 'geometry.fluid_{region.Name}', 'geometry.fluid', 'geometry.primary' "
                            + $"and the directories {searched}).",
                            region.SurfaceFile);
                    }

                    SimulationLog.Warning(
                        $"[OpenFOAM] CHT solid region '{region.Name}': SurfaceFile '{region.SurfaceFile}' not found (searched {searched}); "
                        + "the region is meshed as background (all cells outside the other region surfaces).");
                    region.SurfaceFile = string.Empty;
                    continue;
                }

                IReadOnlyList<StlTriangle> tris = ScaleTriangles(ReadTrianglesAny(source), scaleToMeters);
                if (tris.Count == 0)
                    throw new InvalidOperationException($"CHT region '{region.Name}': surface '{source}' contains no triangles.");

                string fileName = Path.GetFileName(region.SurfaceFile.Trim());
                string target = Path.Combine(caseDirectory, "constant", "triSurface", fileName);
                StlWriter.WriteAsciiMultiSolid(target, new Dictionary<string, IReadOnlyList<StlTriangle>> { [region.Name] = tris });
                region.SurfaceFile = fileName;
                firstTriSurface ??= target;
                regionTris[region.Name] = tris;
                regionSources[region.Name] = source;

                if (!HasValidPoint(region.InsidePoint) && TryReadChtSeed(source, scaleToMeters) is Vector3 seed)
                    region.InsidePoint = new[] { seed.X, seed.Y, seed.Z };
            }

            if (regionTris.Count == 0)
                throw new InvalidOperationException("CHT case generation requires at least one region with a SurfaceFile.");

            (Vector3 minBounds, Vector3 maxBounds) = ComputeBounds(regionTris);

            // Background region: the region without SurfaceFile, otherwise the first solid (topoSet assigns it all non-fluid cells).
            ChtRegionSpec? background = cht.Regions.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.SurfaceFile))
                                        ?? cht.Regions.FirstOrDefault(r => r.IsSolid);
            Vector3 backgroundPoint = ResolveChtBackgroundPoint(
                background, regionSources, request, record, searchDirs, scaleToMeters, minBounds, maxBounds);
            if (background != null && string.IsNullOrWhiteSpace(background.SurfaceFile) && !HasValidPoint(background.InsidePoint))
                background.InsidePoint = new[] { backgroundPoint.X, backgroundPoint.Y, backgroundPoint.Z };

            IReadOnlyDictionary<int, string> facePatchNames = ResolveChtBoxPatchNames(cht, out IReadOnlySet<int> flowFaces);
            float baseCellM = ResolveChtBaseCellSizeM(effective, request, record, minBounds, maxBounds);
            WriteChtBlockMeshDict(caseDirectory, effective, minBounds, maxBounds, baseCellM, facePatchNames, flowFaces);
            WriteChtSurfaceFeatureExtractDict(caseDirectory, effective, cht.Regions);

            double[] bg = { backgroundPoint.X, backgroundPoint.Y, backgroundPoint.Z };
            OpenFoamChtMesher.WriteSnappyHexMeshDict(
                caseDirectory, effective, regionOverrides: null, backgroundLocationInMesh: bg,
                domainMin: new double[] { minBounds.X, minBounds.Y, minBounds.Z },
                domainMax: new double[] { maxBounds.X, maxBounds.Y, maxBounds.Z });

            int mpiCores = Math.Max(1, request.Config?.MpiCores ?? 1);
            WriteDecomposeParDict(caseDirectory, effective, mpiCores, maxBounds - minBounds);

            Dictionary<string, double> volumes = ComputeChtRegionVolumes(cht, regionTris, background, minBounds, maxBounds);
            OpenFoamChtCaseWriter.WriteCase(
                caseDirectory, effective, maxSolverIterations: request.MaxSolverIterations, regionVolumesM3: volumes);

            ChtRegionSpec firstFluid = cht.Regions.First(r => !r.IsSolid);
            Vector3 inletDir = firstFluid.InletDirection is { Length: 3 } d ? new Vector3(d[0], d[1], d[2]) : Vector3.UnitX;
            var outletNames = cht.Regions.Where(r => !r.IsSolid)
                .SelectMany(r => r.OutletPatches ?? Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new OpenFoamCaseInfo(
                caseDirectory,
                firstTriSurface!,
                backgroundPoint,
                inletDir.LengthSquared() > 1e-12f ? Vector3.Normalize(inletDir) : Vector3.UnitX,
                0f,
                0f,
                facePatchNames.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                outletNames,
                MeshPlan: null,
                WallPatchNames: null,
                EffectiveOptions: effective);
        }

        private static bool HasValidPoint(float[]? p) => p is { Length: 3 } && p.All(float.IsFinite);

        /// <summary>Directories searched for CHT region STLs: the stage/primary geometry and every <c>geometry.*</c> artifact.</summary>
        private static IReadOnlyList<string> CollectChtSourceDirectories(MeshRequest request, ModelRecord? record)
        {
            var dirs = new List<string>();
            void Add(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && !dirs.Contains(dir, StringComparer.Ordinal))
                        dirs.Add(dir);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // ignore malformed paths
                }
            }

            Add(request.GeometryPath);
            Add(request.Geometry?.StlPath);
            foreach (KeyValuePair<string, string> kvp in EnumerateGeometryArtifacts(request, record))
                Add(kvp.Value);
            return dirs;
        }

        private static IEnumerable<KeyValuePair<string, string>> EnumerateGeometryArtifacts(MeshRequest request, ModelRecord? record)
        {
            if (record?.Artifacts != null)
            {
                foreach (KeyValuePair<string, string> kvp in record.Artifacts)
                    if (kvp.Key.StartsWith(OutputConventions.GeometryArtifactPrefix, StringComparison.OrdinalIgnoreCase))
                        yield return kvp;
            }
            if (request.Geometry?.NamedGeometries != null)
            {
                foreach (KeyValuePair<string, string> kvp in request.Geometry.NamedGeometries)
                    if (kvp.Key.StartsWith(OutputConventions.GeometryArtifactPrefix, StringComparison.OrdinalIgnoreCase))
                        yield return kvp;
            }
        }

        private static string? LookupGeometryArtifact(MeshRequest request, ModelRecord? record, string key)
        {
            if (record?.Artifacts != null && record.Artifacts.TryGetValue(key, out string? a) && !string.IsNullOrWhiteSpace(a) && File.Exists(a))
                return a;
            if (request.Geometry?.NamedGeometries != null && request.Geometry.NamedGeometries.TryGetValue(key, out string? n)
                && !string.IsNullOrWhiteSpace(n) && File.Exists(n))
                return n;
            return null;
        }

        /// <summary>
        /// Locates the source STL of a CHT region: an absolute <c>SurfaceFile</c>, a <c>geometry.*</c> artifact with the same file
        /// name, the artifacts <c>geometry.&lt;region&gt;</c> / <c>geometry.solid</c> / <c>geometry.fluid_&lt;region&gt;</c> /
        /// <c>geometry.fluid</c> / <c>geometry.primary</c> (single fluid only), then the geometry directories
        /// (<c>&lt;dir&gt;/&lt;SurfaceFile&gt;</c> or <c>&lt;dir&gt;/*.&lt;SurfaceFile&gt;</c>).
        /// </summary>
        internal static string? ResolveChtRegionStl(
            ChtRegionSpec region,
            int fluidCount,
            MeshRequest request,
            ModelRecord? record,
            IReadOnlyList<string> searchDirs)
        {
            string file = region.SurfaceFile.Trim();
            if (Path.IsPathRooted(file) && File.Exists(file))
                return file;

            string fileName = Path.GetFileName(file);
            foreach (KeyValuePair<string, string> kvp in EnumerateGeometryArtifacts(request, record))
            {
                if (!string.IsNullOrWhiteSpace(kvp.Value)
                    && string.Equals(Path.GetFileName(kvp.Value), fileName, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(kvp.Value))
                    return kvp.Value;
            }

            var keys = new List<string> { $"{OutputConventions.GeometryArtifactPrefix}{region.Name}" };
            if (region.IsSolid)
            {
                keys.Add($"{OutputConventions.GeometryArtifactPrefix}solid");
            }
            else
            {
                keys.Add($"{OutputConventions.GeometryArtifactPrefix}fluid_{region.Name}");
                if (fluidCount == 1)
                {
                    keys.Add($"{OutputConventions.GeometryArtifactPrefix}fluid");
                    keys.Add(OutputConventions.PrimaryGeometryArtifactKey);
                }
            }
            foreach (string key in keys)
            {
                string? hit = LookupGeometryArtifact(request, record, key);
                if (hit != null) return hit;
            }

            foreach (string dir in searchDirs)
            {
                string direct = Path.Combine(dir, fileName);
                if (File.Exists(direct)) return direct;
            }
            foreach (string dir in searchDirs)
            {
                string? suffixed = Directory.EnumerateFiles(dir, "*." + fileName)
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (suffixed != null) return suffixed;
            }
            return null;
        }

        /// <summary>Reads <c>&lt;stem&gt;.seed.json</c> (<c>{"FluidSeedPoint": [x, y, z]}</c>) next to <paramref name="stlPath"/>, scaled to meters.</summary>
        internal static Vector3? TryReadChtSeed(string stlPath, float scaleToMeters)
        {
            string seedJson = SidecarPath(stlPath, ".seed.json");
            if (!File.Exists(seedJson)) return null;
            return ReadSeedSidecar(seedJson) is Vector3 seed ? seed * scaleToMeters : null;
        }

        /// <summary>
        /// <c>locationInMesh</c> of the background region: its <c>InsidePoint</c>, else its own / the <c>geometry.solid</c>
        /// <c>.seed.json</c>, else a deterministic off-center point inside the domain bounding box (never <c>(0 0 0)</c> blindly).
        /// </summary>
        private static Vector3 ResolveChtBackgroundPoint(
            ChtRegionSpec? background,
            IReadOnlyDictionary<string, string> regionSources,
            MeshRequest request,
            ModelRecord? record,
            IReadOnlyList<string> searchDirs,
            float scaleToMeters,
            Vector3 minBounds,
            Vector3 maxBounds)
        {
            if (background != null && HasValidPoint(background.InsidePoint))
                return new Vector3(background.InsidePoint[0], background.InsidePoint[1], background.InsidePoint[2]);

            if (background != null && regionSources.TryGetValue(background.Name, out string? own)
                && TryReadChtSeed(own, scaleToMeters) is Vector3 ownSeed)
                return ownSeed;

            if (background is { IsSolid: true })
            {
                string? solidStl = LookupGeometryArtifact(request, record, $"{OutputConventions.GeometryArtifactPrefix}solid");
                if (solidStl != null && TryReadChtSeed(solidStl, scaleToMeters) is Vector3 solidSeed)
                    return solidSeed;
                foreach (string dir in searchDirs)
                {
                    string? sidecar = Directory.EnumerateFiles(dir, "*solid.seed.json").OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
                    if (sidecar != null && ReadSeedSidecar(sidecar) is Vector3 s)
                        return s * scaleToMeters;
                }
            }

            return ChtSafeBoxPoint(minBounds, maxBounds);
        }

        /// <summary>Deterministic point strictly inside the box, offset from center and cell-face planes by irrational fractions.</summary>
        internal static Vector3 ChtSafeBoxPoint(Vector3 minBounds, Vector3 maxBounds)
        {
            Vector3 span = maxBounds - minBounds;
            return minBounds + span * new Vector3(0.5123457f, 0.4871093f, 0.5317349f);
        }

        /// <summary>
        /// Names the six background-box faces for <c>blockMesh</c>. A face that is the inlet (or outlet) of every fluid touching
        /// it (flow axis = dominant <c>InletDirection</c> component) is named by the fluid's single explicit patch name or
        /// <c>inlet</c> / <c>outlet</c>; a face shared by an inlet and an outlet (counterflow) keeps its axis name (e.g. <c>xmin</c>);
        /// faces without flow keep their axis name. Fluids without explicit <c>InletPatches</c> / <c>OutletPatches</c> are assigned
        /// the resulting names so the post-split case finds them. <paramref name="flowFaces"/> receives inlet/outlet faces.
        /// </summary>
        internal static IReadOnlyDictionary<int, string> ResolveChtBoxPatchNames(OpenFoamChtOptions cht, out IReadOnlySet<int> flowFaces)
        {
            var roles = new Dictionary<int, List<(ChtRegionSpec Fluid, bool IsInlet)>>();
            void AddRole(int face, ChtRegionSpec fluid, bool isInlet)
            {
                if (!roles.TryGetValue(face, out var list))
                    roles[face] = list = new List<(ChtRegionSpec Fluid, bool IsInlet)>();
                list.Add((fluid, isInlet));
            }

            foreach (ChtRegionSpec fluid in cht.Regions.Where(r => !r.IsSolid))
            {
                float[] dir = fluid.InletDirection is { Length: 3 } d && d.All(float.IsFinite) ? d : new[] { 1f, 0f, 0f };
                int axis = 0;
                for (int i = 1; i < 3; i++)
                    if (MathF.Abs(dir[i]) > MathF.Abs(dir[axis])) axis = i;
                if (MathF.Abs(dir[axis]) < 1e-9f) axis = 0;
                bool positive = dir[axis] >= 0f;
                int inletFace = axis * 2 + (positive ? 0 : 1);
                int outletFace = axis * 2 + (positive ? 1 : 0);
                AddRole(inletFace, fluid, isInlet: true);
                AddRole(outletFace, fluid, isInlet: false);
            }

            static string? Explicit(ChtRegionSpec f, bool inlet)
            {
                string[] list = (inlet ? f.InletPatches : f.OutletPatches) ?? Array.Empty<string>();
                string[] clean = list.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray();
                return clean.Length == 1 ? clean[0] : null;
            }

            var names = new Dictionary<int, string>();
            var flow = new HashSet<int>();
            for (int face = 0; face < ChtBoxFaces.Length; face++)
            {
                if (!roles.TryGetValue(face, out var entries) || entries.Count == 0)
                {
                    names[face] = ChtBoxFaces[face].Name;
                    continue;
                }

                flow.Add(face);
                bool sameRole = entries.All(e => e.IsInlet == entries[0].IsInlet);
                var explicitNames = entries.Select(e => Explicit(e.Fluid, e.IsInlet)).ToList();
                string name;
                if (sameRole && explicitNames.All(n => n != null)
                    && explicitNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                    name = explicitNames[0]!;
                else if (sameRole && explicitNames.All(n => n == null))
                    name = entries[0].IsInlet ? "inlet" : "outlet";
                else
                    name = ChtBoxFaces[face].Name;
                names[face] = name;

                foreach ((ChtRegionSpec fluid, bool isInlet) in entries)
                {
                    string[] current = ((isInlet ? fluid.InletPatches : fluid.OutletPatches) ?? Array.Empty<string>())
                        .Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                    if (current.Length > 0 && !current.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        SimulationLog.Warning(
                            $"[OpenFOAM] CHT fluid region '{fluid.Name}': {(isInlet ? "InletPatches" : "OutletPatches")} [{string.Join(", ", current)}] "
                            + $"do not exist on the generated background box; using the box face patch '{name}'.");
                    }
                    if (isInlet) fluid.InletPatches = new[] { name };
                    else fluid.OutletPatches = new[] { name };
                }
            }

            flowFaces = flow;
            return names;
        }

        /// <summary>
        /// Background cell size of the CHT box: <c>BaseCellSizeMm</c>, else <c>D_h / CellsPerCharacteristicLength * 2^levelMax</c>
        /// (scaled by the mesh refinement factor) with <c>D_h</c> from the fluid regions, <c>HydraulicDiameter</c>, the geometry metric,
        /// or the smallest box extent.
        /// </summary>
        internal static float ResolveChtBaseCellSizeM(
            OpenFoamOptions options, MeshRequest request, ModelRecord? record, Vector3 minBounds, Vector3 maxBounds)
        {
            OpenFoamChtOptions cht = options.Cht ?? new OpenFoamChtOptions();
            Vector3 span = maxBounds - minBounds;
            float maxSpan = MathF.Max(span.X, MathF.Max(span.Y, span.Z));
            float minSpan = MathF.Max(MathF.Min(span.X, MathF.Min(span.Y, span.Z)), 1e-6f);
            float rf = MathF.Max(request.RefinementFactor, 0.05f);

            if (options.BaseCellSizeMm > 0f)
                return MathF.Max(options.BaseCellSizeMm * 0.001f * rf, 1e-6f);

            float dh = cht.Regions.Where(r => !r.IsSolid && r.HydraulicDiameterM > 0f && float.IsFinite(r.HydraulicDiameterM))
                .Select(r => r.HydraulicDiameterM)
                .DefaultIfEmpty(0f)
                .Min();
            if (dh <= 0f && options.HydraulicDiameter > 0f) dh = options.HydraulicDiameter;
            if (dh <= 0f)
            {
                double geomDh = OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(
                    new OpenFoamOptions(), 0f, record);
                if (geomDh > 0) dh = (float)geomDh;
            }
            if (dh <= 0f) dh = minSpan;

            int levelMax = cht.Regions.Select(r => Math.Max(0, Math.Max(r.RefinementLevelMin, r.RefinementLevelMax))).DefaultIfEmpty(0).Max();
            float nCells = options.CellsPerCharacteristicLength > 0f ? options.CellsPerCharacteristicLength : 20f;
            float surfaceCell = dh / nCells * rf;
            float baseCell = surfaceCell * MathF.Pow(2f, levelMax);
            return Math.Clamp(baseCell, 1e-6f, MathF.Max(maxSpan / 4f, 1e-6f));
        }

        private static void WriteChtBlockMeshDict(
            string caseDir,
            OpenFoamOptions options,
            Vector3 boxMin,
            Vector3 boxMax,
            float cellSizeM,
            IReadOnlyDictionary<int, string> facePatchNames,
            IReadOnlySet<int> flowFaces)
        {
            // Exact flush bounds (no padding): the fluid inlet/outlet faces coincide with the box faces, so the outer
            // inlet/outlet patches exist after splitMeshRegions.
            Vector3 span = boxMax - boxMin;
            int nx = Math.Clamp((int)MathF.Ceiling(span.X / cellSizeM), 4, 1000);
            int ny = Math.Clamp((int)MathF.Ceiling(span.Y / cellSizeM), 4, 1000);
            int nz = Math.Clamp((int)MathF.Ceiling(span.Z / cellSizeM), 4, 1000);

            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "blockMeshDict");
            sb.AppendLine("scale   1;");
            sb.AppendLine();
            sb.AppendLine("vertices");
            sb.AppendLine("(");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMin.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMin.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMax.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMax.Y)} {F(boxMin.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMin.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMin.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMax.X)} {F(boxMax.Y)} {F(boxMax.Z)})");
            sb.AppendLine($"    ({F(boxMin.X)} {F(boxMax.Y)} {F(boxMax.Z)})");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("blocks");
            sb.AppendLine("(");
            sb.AppendLine($"    hex (0 1 2 3 4 5 6 7) ({nx} {ny} {nz}) simpleGrading (1 1 1)");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("edges");
            sb.AppendLine("(");
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("boundary");
            sb.AppendLine("(");
            foreach (var group in Enumerable.Range(0, ChtBoxFaces.Length)
                         .GroupBy(f => facePatchNames.TryGetValue(f, out string? n) ? n : ChtBoxFaces[f].Name, StringComparer.OrdinalIgnoreCase))
            {
                // Inlet/outlet faces are plain patches; all other outer faces are walls (wall functions need type wall).
                bool isFlow = group.Any(flowFaces.Contains);
                sb.AppendLine($"    {group.Key}");
                sb.AppendLine("    {");
                sb.AppendLine($"        type {(isFlow ? "patch" : "wall")};");
                sb.AppendLine($"        faces ( {string.Join(" ", group.Select(f => ChtBoxFaces[f].Face))} );");
                sb.AppendLine("    }");
            }
            sb.AppendLine(");");
            sb.AppendLine();
            sb.AppendLine("mergePatchPairs");
            sb.AppendLine("(");
            sb.AppendLine(");");
            AppendFoamFooter(sb);

            WriteDictionaryWithOverrides(caseDir, "system/blockMeshDict", sb.ToString(), options);
        }

        private static void WriteChtSurfaceFeatureExtractDict(string caseDir, OpenFoamOptions options, IReadOnlyList<ChtRegionSpec> regions)
        {
            var sb = new StringBuilder();
            AppendFoamHeader(sb, "dictionary", "system", "surfaceFeatureExtractDict");
            foreach (string file in regions
                         .Where(r => !string.IsNullOrWhiteSpace(r.SurfaceFile))
                         .Select(r => r.SurfaceFile.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine(file);
                sb.AppendLine("{");
                sb.AppendLine("    extractionMethod    extractFromSurface;");
                sb.AppendLine("    extractFromSurfaceCoeffs");
                sb.AppendLine("    {");
                sb.AppendLine($"        includedAngle   {F(180.0f - Math.Clamp(options.FeatureAngleDeg, 5f, 175f))};");
                sb.AppendLine("    }");
                sb.AppendLine("    writeObj            no;");
                sb.AppendLine("}");
            }
            AppendFoamFooter(sb);
            WriteDictionaryWithOverrides(caseDir, "system/surfaceFeatureExtractDict", sb.ToString(), options);
        }

        /// <summary>
        /// Region volumes in m³ for <c>cht_metadata.json</c>: closed region surfaces by the divergence theorem; the background
        /// region (no surface, or the solid collecting all non-fluid cells with <c>SplitCellZonesOnly</c>) gets the box volume
        /// minus all other region volumes.
        /// </summary>
        private static Dictionary<string, double> ComputeChtRegionVolumes(
            OpenFoamChtOptions cht,
            IReadOnlyDictionary<string, IReadOnlyList<StlTriangle>> regionTris,
            ChtRegionSpec? background,
            Vector3 minBounds,
            Vector3 maxBounds)
        {
            var volumes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in regionTris)
                volumes[kvp.Key] = Math.Abs(SignedVolume(kvp.Value));

            if (background != null && (string.IsNullOrWhiteSpace(background.SurfaceFile) || cht.SplitCellZonesOnly))
            {
                Vector3 span = maxBounds - minBounds;
                double box = (double)span.X * span.Y * span.Z;
                double others = volumes.Where(kvp => !kvp.Key.Equals(background.Name, StringComparison.OrdinalIgnoreCase)).Sum(kvp => kvp.Value);
                volumes[background.Name] = Math.Max(0.0, box - others);
            }
            return volumes;
        }

        internal static double SignedVolume(IReadOnlyList<StlTriangle> tris)
        {
            double v = 0.0;
            foreach (StlTriangle t in tris)
                v += Vector3.Dot(t.A, Vector3.Cross(t.B, t.C));
            return v / 6.0;
        }

        /// <summary>
        /// Writes a dictionary file after checking <see cref="OpenFoamOptions.CustomTemplateDirectory"/>
        /// and applying <see cref="OpenFoamOptions.CustomDictionaryOverrides"/>.
        /// </summary>
        internal static void WriteDictionaryWithOverrides(
            string caseDir,
            string relativePath,
            string generatedContent,
            OpenFoamOptions options)
        {
            string normalizedRel = relativePath.Replace('\\', '/').TrimStart('/');
            string content = generatedContent;

            if (!string.IsNullOrWhiteSpace(options.CustomTemplateDirectory))
            {
                string templateFile = Path.Combine(
                    options.CustomTemplateDirectory,
                    normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(templateFile))
                {
                    content = File.ReadAllText(templateFile);
                }
            }

            if (options.CustomDictionaryOverrides != null && options.CustomDictionaryOverrides.Count > 0)
            {
                foreach (KeyValuePair<string, Dictionary<string, string>> entry in options.CustomDictionaryOverrides)
                {
                    string keyPath = entry.Key.Replace('\\', '/').TrimStart('/');
                    if (!keyPath.Equals(normalizedRel, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (entry.Value != null)
                    {
                        content = ApplyOverrides(content, entry.Value);
                    }
                }
            }

            string targetPath = Path.Combine(caseDir, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.WriteAllText(targetPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private static string ApplyOverrides(string content, IReadOnlyDictionary<string, string> overrides)
        {
            string updated = content;
            foreach (KeyValuePair<string, string> kvp in overrides)
            {
                string key = (kvp.Key ?? string.Empty).Trim();
                if (key.Length == 0) continue;
                string value = (kvp.Value ?? string.Empty).Trim().TrimEnd(';');

                var keyPattern = new Regex(
                    $@"(?m)^([ \t]*){Regex.Escape(key)}\b[ \t]+[^;\r\n]*;",
                    RegexOptions.CultureInvariant);

                if (keyPattern.IsMatch(updated))
                {
                    updated = keyPattern.Replace(updated, $"$1{key} {value};", count: 1);
                }
                else
                {
                    const string footerMarker = "// ************************************************************************* //";
                    string line = $"{key} {value};";
                    int footerIdx = updated.LastIndexOf(footerMarker, StringComparison.Ordinal);
                    if (footerIdx >= 0)
                    {
                        updated = updated.Insert(footerIdx, line + Environment.NewLine + Environment.NewLine);
                    }
                    else
                    {
                        updated = updated.TrimEnd() + Environment.NewLine + line + Environment.NewLine;
                    }
                }
            }
            return updated;
        }

        internal static void AppendFoamHeader(StringBuilder sb, string foamClass, string location, string objectName)
        {
            sb.AppendLine("/*--------------------------------*- C++ -*----------------------------------*\\");
            sb.AppendLine("| =========                 |                                                 |");
            sb.AppendLine("| \\\\      /  F ield         | OpenFOAM: The Open Source CFD Toolbox           |");
            sb.AppendLine("|  \\\\    /   O peration     | Version:  v2506                                 |");
            sb.AppendLine("|   \\\\  /    A nd           | Website:  www.openfoam.com                      |");
            sb.AppendLine("|    \\\\/     M anipulation  |                                                 |");
            sb.AppendLine("\\*---------------------------------------------------------------------------*/");
            sb.AppendLine("FoamFile");
            sb.AppendLine("{");
            sb.AppendLine("    version     2.0;");
            sb.AppendLine("    format      ascii;");
            sb.AppendLine($"    class       {foamClass};");
            sb.AppendLine($"    location    \"{location}\";");
            sb.AppendLine($"    object      {objectName};");
            sb.AppendLine("}");
            sb.AppendLine("// * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * //");
            sb.AppendLine();
        }

        internal static void AppendFoamFooter(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("// ************************************************************************* //");
        }
    }
}
