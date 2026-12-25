using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using FluidForge.Solvers.Common;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>Serialized metadata written to <c>cht_metadata.json</c> for deterministic post-processing.</summary>
    public sealed class ChtCaseMetadata
    {
        public List<ChtRegionMetadata> Regions { get; set; } = new();
    }

    /// <summary>Per-region metadata inside <see cref="ChtCaseMetadata"/>.</summary>
    public sealed class ChtRegionMetadata
    {
        public string Name { get; set; } = string.Empty;
        public bool IsSolid { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public double DensityKgM3 { get; set; }
        public double SpecificHeatJkgK { get; set; }
        public double ThermalConductivityWmK { get; set; }
        public double DynamicViscosityPaS { get; set; }
        public double InletTemperatureK { get; set; }
        public List<string> InletPatches { get; set; } = new();
        public List<string> OutletPatches { get; set; } = new();
        public List<string> BasePatches { get; set; } = new();
        public List<string> CoupledPatches { get; set; } = new();
        public List<string> AdiabaticPatches { get; set; } = new();

        /// <summary>Region volume in m³ (from the region STLs / background box; 0 = unknown).</summary>
        public double VolumeM3 { get; set; }

        /// <summary>Uniform volumetric heat source in W/m³ (solid regions; 0 = none).</summary>
        public double VolumetricHeatSourceWm3 { get; set; }

        /// <summary>Effective hydraulic diameter in m used for the inlet turbulence mixing length (fluid regions).</summary>
        public double HydraulicDiameterM { get; set; }
    }

    /// <summary>
    /// Phase 7C: writes a complete OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c> case using
    /// <c>ThermalMaterials</c> (<c>Solvers.Common</c>), conformal coupled interfaces
    /// (<c>compressible::turbulentTemperatureCoupledBaffleMixed</c>), stable <c>PCG/DIC</c> +
    /// <c>PBiCGStab/DILU</c> linear solvers, and mass-flux-weighted (<c>weightField phi</c>) function objects.
    /// </summary>
    public static class OpenFoamChtCaseWriter
    {
        public const string SolverApplication = "chtMultiRegionSimpleFoam";
        public const string CoupledBcType = "compressible::turbulentTemperatureCoupledBaffleMixed";
        public const string MetadataFileName = "cht_metadata.json";

        private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

        /// <summary>Message of the mutual-exclusion gate between Phase 7B (1-region) and Phase 7C (multi-region) heat transfer.</summary>
        public const string ThermalChtExclusiveMessage = "Thermal (1-region) and Cht (multi-region) cannot be enabled simultaneously.";

        /// <summary>Default hydraulic diameter in m for the inlet turbulence mixing length when nothing else is configured.</summary>
        public const double DefaultHydraulicDiameterM = 0.02;

        /// <summary>Returns true when <see cref="OpenFoamOptions.Cht"/> is present and enabled.</summary>
        public static bool IsEnabled(OpenFoamOptions? options) => options?.Cht?.Enabled == true;

        /// <summary>Throws when both <see cref="OpenFoamOptions.Thermal"/> and <see cref="OpenFoamOptions.Cht"/> are enabled.</summary>
        public static void EnsureThermalAndChtExclusive(OpenFoamOptions? options)
        {
            if (options?.Thermal?.Enabled == true && options.Cht?.Enabled == true)
                throw new InvalidOperationException(ThermalChtExclusiveMessage);
        }

        /// <summary>
        /// Hydraulic diameter of a fluid region in m: <see cref="ChtRegionSpec.HydraulicDiameterM"/>, else
        /// <see cref="OpenFoamOptions.HydraulicDiameter"/>, else <see cref="DefaultHydraulicDiameterM"/>.
        /// </summary>
        public static double ResolveRegionHydraulicDiameterM(ChtRegionSpec region, OpenFoamOptions options)
        {
            if (region.HydraulicDiameterM > 0f && float.IsFinite(region.HydraulicDiameterM)) return region.HydraulicDiameterM;
            if (options.HydraulicDiameter > 0f && float.IsFinite(options.HydraulicDiameter)) return options.HydraulicDiameter;
            return DefaultHydraulicDiameterM;
        }

        private static bool IsPositiveFinite(double v) => v > 0.0 && double.IsFinite(v);

        /// <summary>
        /// Resolves fluid properties for a fluid region via <see cref="ThermalMaterials"/> or, for <c>Custom</c>, strictly from the
        /// region's <c>Custom*</c> fields (density, viscosity, conductivity, specific heat and molar mass must be positive and finite;
        /// no silent water defaults, consistent with Phase 7B).
        /// </summary>
        public static FluidThermalProperties ResolveFluidMaterial(ChtRegionSpec region, OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(region);
            string preset = (region.MaterialPreset ?? "Water_20C").Trim();
            if (!preset.Equals("Custom", StringComparison.OrdinalIgnoreCase))
                return ThermalMaterials.GetFluid(preset);

            double rho = region.CustomDensityKgM3;
            double mu = region.CustomDynamicViscosityPaS;
            double k = region.CustomThermalConductivityWmK;
            double cp = region.CustomSpecificHeatJkgK;
            double mw = region.CustomMolarMassKgKmol;
            if (!IsPositiveFinite(rho) || !IsPositiveFinite(mu) || !IsPositiveFinite(k) || !IsPositiveFinite(cp) || !IsPositiveFinite(mw))
            {
                throw new InvalidOperationException(
                    $"{FluidForge.Core.OutputConventions.ConfigTag} Cht region '{region.Name}': MaterialPreset 'Custom' (fluid) needs positive, finite "
                    + "CustomDensityKgM3, CustomDynamicViscosityPaS, CustomThermalConductivityWmK, CustomSpecificHeatJkgK and CustomMolarMassKgKmol "
                    + $"(got rho={rho}, mu={mu}, k={k}, cp={cp}, M={mw}).");
            }
            return new FluidThermalProperties(
                "Custom", rho, mu, k, cp, mw, 2.07e-4, 293.15, "rhoConst", "Custom CHT fluid region");
        }

        /// <summary>
        /// Resolves solid properties for a solid region via <see cref="ThermalMaterials"/> or, for <c>Custom</c>, strictly from the
        /// region's <c>Custom*</c> fields (density, conductivity and specific heat must be positive and finite).
        /// </summary>
        public static SolidThermalProperties ResolveSolidMaterial(ChtRegionSpec region)
        {
            ArgumentNullException.ThrowIfNull(region);
            string preset = (region.MaterialPreset ?? "AlSi10Mg").Trim();
            if (!preset.Equals("Custom", StringComparison.OrdinalIgnoreCase))
                return ThermalMaterials.GetSolid(preset);

            double rho = region.CustomDensityKgM3;
            double k = region.CustomThermalConductivityWmK;
            double cp = region.CustomSpecificHeatJkgK;
            if (!IsPositiveFinite(rho) || !IsPositiveFinite(k) || !IsPositiveFinite(cp))
            {
                throw new InvalidOperationException(
                    $"{FluidForge.Core.OutputConventions.ConfigTag} Cht region '{region.Name}': MaterialPreset 'Custom' (solid) needs positive, finite "
                    + $"CustomDensityKgM3, CustomThermalConductivityWmK and CustomSpecificHeatJkgK (got rho={rho}, k={k}, cp={cp}).");
            }
            return new SolidThermalProperties(
                "Custom", rho, k, cp, "Custom CHT solid region");
        }

        /// <summary>Resolves the fluid equation of state to <c>rhoConst</c>, <c>Boussinesq</c> or <c>perfectGas</c>.</summary>
        public static string ResolveEquationOfState(ChtRegionSpec region, OpenFoamChtOptions cht, FluidThermalProperties fluid)
        {
            string requested = (region.EquationOfState ?? "Auto").Trim();
            if (requested.Equals("rhoConst", StringComparison.OrdinalIgnoreCase)) return "rhoConst";
            if (requested.Equals("Boussinesq", StringComparison.OrdinalIgnoreCase)) return "Boussinesq";
            if (requested.Equals("perfectGas", StringComparison.OrdinalIgnoreCase)) return "perfectGas";

            if (cht.EnableBuoyancy && fluid.DefaultEquationOfState.Equals("rhoConst", StringComparison.OrdinalIgnoreCase))
                return "Boussinesq";
            return fluid.DefaultEquationOfState;
        }

        /// <summary>Resolves the turbulence model string for a fluid region.</summary>
        public static string ResolveTurbulenceModel(ChtRegionSpec region, OpenFoamOptions options)
        {
            string model = string.IsNullOrWhiteSpace(region.TurbulenceModel)
                ? options.TurbulenceModel
                : region.TurbulenceModel;
            return string.IsNullOrWhiteSpace(model) ? "kOmegaSST" : model.Trim();
        }

        /// <summary>
        /// Writes the full <c>chtMultiRegionSimpleFoam</c> case files for <paramref name="options"/>:
        /// <c>constant/</c>, <c>0/</c>, <c>system/</c>, and <c>cht_metadata.json</c>.
        /// If <c>constant/&lt;region&gt;/polyMesh/boundary</c> exists, real patch names (including
        /// <c>&lt;r1&gt;_to_&lt;r2&gt;</c> mappedWall patches) are discovered automatically.
        /// <paramref name="maxSolverIterations"/> (&gt; 0) overrides <see cref="OpenFoamChtOptions.OuterIterations"/> as
        /// <c>endTime</c>; <paramref name="regionVolumesM3"/> is stored in <c>cht_metadata.json</c> (volumes of an existing
        /// metadata file are kept when not supplied, e.g. for the post-<c>splitMeshRegions</c> rewrite).
        /// </summary>
        public static ChtCaseMetadata WriteCase(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyDictionary<string, IReadOnlyList<ChtBoundaryPatchInfo>>? regionPatchesOverride = null,
            int? maxSolverIterations = null,
            IReadOnlyDictionary<string, double>? regionVolumesM3 = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDir);
            ArgumentNullException.ThrowIfNull(options);
            EnsureThermalAndChtExclusive(options);

            OpenFoamChtOptions cht = options.Cht ?? throw new InvalidOperationException("OpenFoamOptions.Cht is null.");
            if (cht.Regions == null || cht.Regions.Count < 2)
                throw new InvalidOperationException("OpenFoamChtOptions.Regions must contain at least 2 regions.");

            var fluids = cht.Regions.Where(r => !r.IsSolid).ToList();
            var solids = cht.Regions.Where(r => r.IsSolid).ToList();
            if (fluids.Count == 0 || solids.Count == 0)
                throw new InvalidOperationException("CHT case requires at least one Fluid and one Solid region.");

            // Discover or synthesize patch lists per region.
            var metadata = new ChtCaseMetadata();
            var discoveredByRegion = new Dictionary<string, IReadOnlyList<ChtBoundaryPatchInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (ChtRegionSpec r in cht.Regions)
            {
                if (regionPatchesOverride != null && regionPatchesOverride.TryGetValue(r.Name, out var ov))
                {
                    discoveredByRegion[r.Name] = ov;
                }
                else
                {
                    string bp = Path.Combine(caseDir, "constant", r.Name, "polyMesh", "boundary");
                    discoveredByRegion[r.Name] = File.Exists(bp)
                        ? OpenFoamChtMesher.ParseBoundaryFile(r.Name, bp)
                        : Array.Empty<ChtBoundaryPatchInfo>();
                }
            }

            // Validate every material (strict Custom check) before any file is written.
            foreach (ChtRegionSpec r in cht.Regions)
            {
                if (r.IsSolid) ResolveSolidMaterial(r);
                else ResolveFluidMaterial(r, options);
            }

            // Region volumes: explicit, else carried over from an earlier cht_metadata.json of this case.
            var previousVolumes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ChtRegionMetadata prev in ReadMetadata(caseDir)?.Regions ?? new List<ChtRegionMetadata>())
                    if (IsPositiveFinite(prev.VolumeM3)) previousVolumes[prev.Name] = prev.VolumeM3;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // unreadable previous metadata: volumes stay unknown
            }

            WriteRegionProperties(caseDir, options, fluids, solids);
            WriteGravity(caseDir, options, cht);
            WriteGlobalSystemStubs(caseDir, options);

            var regionNames = cht.Regions.Select(x => x.Name).ToList();
            foreach (ChtRegionSpec r in cht.Regions)
            {
                ChtRegionMetadata rMeta = BuildRegionMetadata(r, cht, options, discoveredByRegion[r.Name], fluids.Count, regionNames);
                if (regionVolumesM3 != null && regionVolumesM3.TryGetValue(r.Name, out double vol) && IsPositiveFinite(vol))
                    rMeta.VolumeM3 = vol;
                else if (previousVolumes.TryGetValue(r.Name, out double prevVol))
                    rMeta.VolumeM3 = prevVol;
                metadata.Regions.Add(rMeta);

                if (r.IsSolid)
                {
                    SolidThermalProperties solid = ResolveSolidMaterial(r);
                    WriteSolidConstantFiles(caseDir, options, r, solid);
                    WriteSolidZeroFields(caseDir, options, cht, r, rMeta, discoveredByRegion[r.Name]);
                    WriteSolidSystemFiles(caseDir, options, cht, r);
                }
                else
                {
                    FluidThermalProperties fluid = ResolveFluidMaterial(r, options);
                    WriteFluidConstantFiles(caseDir, options, cht, r, fluid);
                    WriteFluidZeroFields(caseDir, options, cht, r, rMeta, fluid, discoveredByRegion[r.Name]);
                    WriteFluidSystemFiles(caseDir, options, cht, r, fluid);
                }
            }

            WriteControlDict(caseDir, options, cht, metadata, maxSolverIterations);
            WriteMetadata(caseDir, metadata);
            return metadata;
        }

        private static ChtRegionMetadata BuildRegionMetadata(
            ChtRegionSpec r,
            OpenFoamChtOptions cht,
            OpenFoamOptions options,
            IReadOnlyList<ChtBoundaryPatchInfo> discovered,
            int totalFluidCount,
            IReadOnlyCollection<string> regionNames)
        {
            var meta = new ChtRegionMetadata
            {
                Name = r.Name,
                IsSolid = r.IsSolid,
                InletTemperatureK = r.InletTemperatureK > 0f ? r.InletTemperatureK : cht.InitialTemperatureK,
                VolumetricHeatSourceWm3 = r.IsSolid && float.IsFinite(r.VolumetricHeatSourceWm3) ? r.VolumetricHeatSourceWm3 : 0.0,
                HydraulicDiameterM = r.IsSolid ? 0.0 : ResolveRegionHydraulicDiameterM(r, options)
            };

            if (r.IsSolid)
            {
                SolidThermalProperties s = ResolveSolidMaterial(r);
                meta.MaterialName = s.Name;
                meta.DensityKgM3 = s.DensityKgM3;
                meta.SpecificHeatJkgK = s.SpecificHeatJkgK;
                meta.ThermalConductivityWmK = s.ThermalConductivityWmK;
            }
            else
            {
                FluidThermalProperties f = ResolveFluidMaterial(r, options);
                meta.MaterialName = f.Name;
                meta.DensityKgM3 = f.DensityKgM3;
                meta.SpecificHeatJkgK = f.SpecificHeatJkgK;
                meta.ThermalConductivityWmK = f.ThermalConductivityWmK;
                meta.DynamicViscosityPaS = f.DynamicViscosityPaS;
            }

            // Coupled patches
            var coupled = discovered
                .Where(p => OpenFoamChtMesher.IsCoupledPatch(p, regionNames))
                .Select(p => p.PatchName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (coupled.Count == 0 && discovered.Count == 0)
            {
                // Pre-mesh default synthesis for documentation/unit tests: pair every opposite-kind region.
                foreach (ChtRegionSpec other in cht.Regions)
                {
                    if (!string.Equals(other.Name, r.Name, StringComparison.OrdinalIgnoreCase) && other.IsSolid != r.IsSolid)
                        coupled.Add($"{r.Name}_to_{other.Name}");
                }
            }
            meta.CoupledPatches = coupled;

            var coupledSet = new HashSet<string>(coupled, StringComparer.OrdinalIgnoreCase);
            var adiabatic = (r.AdiabaticPatches ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            meta.AdiabaticPatches = adiabatic;

            if (r.IsSolid)
            {
                var basePatches = (r.BasePatches ?? Array.Empty<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (basePatches.Count == 0 && (r.BaseTemperatureK > 0f || Math.Abs(r.BaseHeatFluxWm2) > 0f))
                    basePatches.Add("base");
                meta.BasePatches = basePatches;
            }
            else
            {
                var inlets = (r.InletPatches ?? Array.Empty<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var outlets = (r.OutletPatches ?? Array.Empty<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (inlets.Count == 0)
                {
                    if (discovered.Count > 0)
                    {
                        inlets = discovered
                            .Where(p => !coupledSet.Contains(p.PatchName)
                                        && !p.Type.Equals("empty", StringComparison.OrdinalIgnoreCase)
                                        && p.PatchName.Contains("inlet", StringComparison.OrdinalIgnoreCase))
                            .Select(p => p.PatchName)
                            .ToList();
                    }
                    else
                    {
                        inlets.Add(totalFluidCount > 1 ? $"{r.Name}_inlet" : "inlet");
                    }
                }

                if (outlets.Count == 0)
                {
                    if (discovered.Count > 0)
                    {
                        outlets = discovered
                            .Where(p => !coupledSet.Contains(p.PatchName)
                                        && !p.Type.Equals("empty", StringComparison.OrdinalIgnoreCase)
                                        && p.PatchName.Contains("outlet", StringComparison.OrdinalIgnoreCase))
                            .Select(p => p.PatchName)
                            .ToList();
                    }
                    else
                    {
                        outlets.Add(totalFluidCount > 1 ? $"{r.Name}_outlet" : "outlet");
                    }
                }

                meta.InletPatches = inlets;
                meta.OutletPatches = outlets;
            }

            return meta;
        }

        private static void WriteRegionProperties(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<ChtRegionSpec> fluids,
            IReadOnlyList<ChtRegionSpec> solids)
        {
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "constant", "regionProperties");
            sb.AppendLine("regions");
            sb.AppendLine("(");
            sb.AppendLine($"    fluid ({string.Join(" ", fluids.Select(r => r.Name))})");
            sb.AppendLine($"    solid ({string.Join(" ", solids.Select(r => r.Name))})");
            sb.AppendLine(");");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "constant/regionProperties", sb.ToString(), options);
        }

        private static void WriteGravity(string caseDir, OpenFoamOptions options, OpenFoamChtOptions cht)
        {
            double gx = 0, gy = 0, gz = 0;
            if (cht.EnableBuoyancy && cht.Gravity != null && cht.Gravity.Length == 3)
            {
                gx = cht.Gravity[0];
                gy = cht.Gravity[1];
                gz = cht.Gravity[2];
            }

            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "uniformDimensionedVectorField", "constant", "g");
            sb.AppendLine("dimensions      [0 1 -2 0 0 0 0];");
            sb.AppendLine($"value           ({F(gx)} {F(gy)} {F(gz)});");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "constant/g", sb.ToString(), options);
        }

        private static void WriteFluidConstantFiles(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtRegionSpec r,
            FluidThermalProperties fluid)
        {
            string eos = ResolveEquationOfState(r, cht, fluid);
            var tp = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(tp, "dictionary", $"constant/{r.Name}", "thermophysicalProperties");
            tp.AppendLine("thermoType");
            tp.AppendLine("{");
            tp.AppendLine("    type            heRhoThermo;");
            tp.AppendLine("    mixture         pureMixture;");
            tp.AppendLine("    transport       const;");
            tp.AppendLine("    thermo          hConst;");
            tp.AppendLine($"    equationOfState {eos};");
            tp.AppendLine("    specie          specie;");
            tp.AppendLine("    energy          sensibleEnthalpy;");
            tp.AppendLine("}");
            tp.AppendLine();
            tp.AppendLine("mixture");
            tp.AppendLine("{");
            tp.AppendLine("    specie");
            tp.AppendLine("    {");
            tp.AppendLine($"        molWeight       {F(fluid.MolarMassKgKmol)};");
            tp.AppendLine("    }");
            tp.AppendLine("    thermodynamics");
            tp.AppendLine("    {");
            tp.AppendLine($"        Cp              {F(fluid.SpecificHeatJkgK)};");
            tp.AppendLine("        Hf              0;");
            tp.AppendLine("    }");
            tp.AppendLine("    transport");
            tp.AppendLine("    {");
            tp.AppendLine($"        mu              {F(fluid.DynamicViscosityPaS)};");
            tp.AppendLine($"        Pr              {F(fluid.PrandtlNumber)};");
            tp.AppendLine("    }");
            if (eos.Equals("rhoConst", StringComparison.Ordinal))
            {
                tp.AppendLine("    equationOfState");
                tp.AppendLine("    {");
                tp.AppendLine($"        rho             {F(fluid.DensityKgM3)};");
                tp.AppendLine("    }");
            }
            else if (eos.Equals("Boussinesq", StringComparison.Ordinal))
            {
                double t0 = r.InletTemperatureK > 0f ? r.InletTemperatureK : fluid.ReferenceTemperatureK;
                tp.AppendLine("    equationOfState");
                tp.AppendLine("    {");
                tp.AppendLine($"        rho0            {F(fluid.DensityKgM3)};");
                tp.AppendLine($"        T0              {F(t0)};");
                tp.AppendLine($"        beta            {F(fluid.ThermalExpansion1PerK)};");
                tp.AppendLine("    }");
            }
            tp.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(tp);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"constant/{r.Name}/thermophysicalProperties", tp.ToString(), options);

            string model = ResolveTurbulenceModel(r, options);
            bool isLaminar = model.Equals("laminar", StringComparison.OrdinalIgnoreCase);
            var turb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(turb, "dictionary", $"constant/{r.Name}", "turbulenceProperties");
            if (isLaminar)
            {
                turb.AppendLine("simulationType  laminar;");
            }
            else
            {
                double prt = cht.TurbulentPrandtl > 0f ? cht.TurbulentPrandtl : 0.85;
                turb.AppendLine("simulationType  RAS;");
                turb.AppendLine("RAS");
                turb.AppendLine("{");
                turb.AppendLine($"    RASModel        {model};");
                turb.AppendLine("    turbulence      on;");
                turb.AppendLine("    printCoeffs     on;");
                turb.AppendLine($"    {model}Coeffs");
                turb.AppendLine("    {");
                turb.AppendLine($"        Prt             {F(prt)};");
                turb.AppendLine("    }");
                turb.AppendLine("}");
            }
            OpenFoamCaseGenerator.AppendFoamFooter(turb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"constant/{r.Name}/turbulenceProperties", turb.ToString(), options);
        }

        private static void WriteSolidConstantFiles(
            string caseDir,
            OpenFoamOptions options,
            ChtRegionSpec r,
            SolidThermalProperties solid)
        {
            var tp = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(tp, "dictionary", $"constant/{r.Name}", "thermophysicalProperties");
            tp.AppendLine("thermoType");
            tp.AppendLine("{");
            tp.AppendLine("    type            heSolidThermo;");
            tp.AppendLine("    mixture         pureMixture;");
            tp.AppendLine("    transport       constIso;");
            tp.AppendLine("    thermo          hConst;");
            tp.AppendLine("    equationOfState rhoConst;");
            tp.AppendLine("    specie          specie;");
            tp.AppendLine("    energy          sensibleEnthalpy;");
            tp.AppendLine("}");
            tp.AppendLine();
            tp.AppendLine("mixture");
            tp.AppendLine("{");
            tp.AppendLine("    specie");
            tp.AppendLine("    {");
            tp.AppendLine("        nMoles          1;");
            tp.AppendLine("        molWeight       26.98;");
            tp.AppendLine("    }");
            tp.AppendLine("    thermodynamics");
            tp.AppendLine("    {");
            tp.AppendLine("        Hf              0;");
            tp.AppendLine("        Sf              0;");
            tp.AppendLine($"        Cp              {F(solid.SpecificHeatJkgK)};");
            tp.AppendLine("    }");
            tp.AppendLine("    transport");
            tp.AppendLine("    {");
            tp.AppendLine($"        kappa           {F(solid.ThermalConductivityWmK)};");
            tp.AppendLine("    }");
            tp.AppendLine("    equationOfState");
            tp.AppendLine("    {");
            tp.AppendLine($"        rho             {F(solid.DensityKgM3)};");
            tp.AppendLine("    }");
            tp.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(tp);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"constant/{r.Name}/thermophysicalProperties", tp.ToString(), options);

            if (Math.Abs(r.VolumetricHeatSourceWm3) > 0f)
            {
                var fo = new StringBuilder();
                OpenFoamCaseGenerator.AppendFoamHeader(fo, "dictionary", $"constant/{r.Name}", "fvOptions");
                fo.AppendLine("heatSource");
                fo.AppendLine("{");
                fo.AppendLine("    type            scalarSemiImplicitSource;");
                fo.AppendLine("    active          true;");
                fo.AppendLine("    scalarSemiImplicitSourceCoeffs");
                fo.AppendLine("    {");
                fo.AppendLine("        selectionMode   all;");
                fo.AppendLine("        volumeMode      specific;");
                fo.AppendLine("        injectionRateSuSp");
                fo.AppendLine("        {");
                fo.AppendLine($"            h               ({F(r.VolumetricHeatSourceWm3)} 0);");
                fo.AppendLine("        }");
                fo.AppendLine("    }");
                fo.AppendLine("}");
                OpenFoamCaseGenerator.AppendFoamFooter(fo);
                OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"constant/{r.Name}/fvOptions", fo.ToString(), options);
            }
        }

        private static void WriteFluidZeroFields(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtRegionSpec r,
            ChtRegionMetadata meta,
            FluidThermalProperties fluid,
            IReadOnlyList<ChtBoundaryPatchInfo> discovered)
        {
            double t0 = meta.InletTemperatureK;
            double p0 = cht.ReferencePressurePa > 0f ? cht.ReferencePressurePa : 101325.0;
            string model = ResolveTurbulenceModel(r, options);
            bool isLaminar = model.Equals("laminar", StringComparison.OrdinalIgnoreCase);
            bool useEpsilon = model.Contains("Epsilon", StringComparison.OrdinalIgnoreCase);
            double prt = cht.TurbulentPrandtl > 0f ? cht.TurbulentPrandtl : 0.85;

            var emptyPatches = new HashSet<string>(
                discovered.Where(p => p.Type.Equals("empty", StringComparison.OrdinalIgnoreCase)).Select(p => p.PatchName),
                StringComparer.OrdinalIgnoreCase);
            var coupledSet = new HashSet<string>(meta.CoupledPatches, StringComparer.OrdinalIgnoreCase);
            var inletSet = new HashSet<string>(meta.InletPatches, StringComparer.OrdinalIgnoreCase);
            var outletSet = new HashSet<string>(meta.OutletPatches, StringComparer.OrdinalIgnoreCase);

            var allPatchNames = new List<string>();
            if (discovered.Count > 0)
            {
                allPatchNames.AddRange(discovered.Select(p => p.PatchName));
            }
            else
            {
                allPatchNames.AddRange(meta.InletPatches);
                allPatchNames.AddRange(meta.OutletPatches);
                allPatchNames.AddRange(meta.CoupledPatches);
                allPatchNames.AddRange(meta.AdiabaticPatches);
            }
            allPatchNames = allPatchNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Unit inlet velocity vector
            double dx = 1, dy = 0, dz = 0;
            if (r.InletDirection != null && r.InletDirection.Length == 3)
            {
                double len = Math.Sqrt(r.InletDirection[0] * r.InletDirection[0] + r.InletDirection[1] * r.InletDirection[1] + r.InletDirection[2] * r.InletDirection[2]);
                if (len > 1e-12)
                {
                    dx = r.InletDirection[0] / len;
                    dy = r.InletDirection[1] / len;
                    dz = r.InletDirection[2] / len;
                }
            }
            double uMag = r.InletVelocityMs > 0f ? r.InletVelocityMs : 0.0;
            string uVec = $"({F(uMag * dx)} {F(uMag * dy)} {F(uMag * dz)})";

            // 0/<fluid>/T
            WriteField(caseDir, options, $"0/{r.Name}/T", "volScalarField", "T", "[0 0 0 1 0 0 0]", $"uniform {F(t0)}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (coupledSet.Contains(p))
                    return $"        type            {CoupledBcType};\n        Tnbr            T;\n        kappaMethod     fluidThermo;\n        value           uniform {F(t0)};";
                if (inletSet.Contains(p))
                    return $"        type            fixedValue;\n        value           uniform {F(t0)};";
                if (outletSet.Contains(p))
                    return $"        type            inletOutlet;\n        inletValue      uniform {F(t0)};\n        value           uniform {F(t0)};";
                return "        type            zeroGradient;";
            });

            // 0/<fluid>/p_rgh
            WriteField(caseDir, options, $"0/{r.Name}/p_rgh", "volScalarField", "p_rgh", "[1 -1 -2 0 0 0 0]", $"uniform {F(p0)}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (outletSet.Contains(p))
                    return $"        type            fixedValue;\n        value           uniform {F(p0)};";
                return $"        type            fixedFluxPressure;\n        value           uniform {F(p0)};";
            });

            // 0/<fluid>/p
            WriteField(caseDir, options, $"0/{r.Name}/p", "volScalarField", "p", "[1 -1 -2 0 0 0 0]", $"uniform {F(p0)}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                return $"        type            calculated;\n        value           uniform {F(p0)};";
            });

            // 0/<fluid>/U
            WriteField(caseDir, options, $"0/{r.Name}/U", "volVectorField", "U", "[0 1 -1 0 0 0 0]", $"uniform {uVec}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (inletSet.Contains(p))
                {
                    if (r.InletVelocityMs <= 0f && r.VolumetricFlowRate > 0f)
                        return $"        type            flowRateInletVelocity;\n        volumetricFlowRate constant {F(r.VolumetricFlowRate)};\n        value           uniform (0 0 0);";
                    return $"        type            fixedValue;\n        value           uniform {uVec};";
                }
                if (outletSet.Contains(p))
                    return "        type            inletOutlet;\n        inletValue      uniform (0 0 0);\n        value           uniform (0 0 0);";
                return "        type            noSlip;";
            });

            // 0/<fluid>/alphat
            WriteField(caseDir, options, $"0/{r.Name}/alphat", "volScalarField", "alphat", "[1 -1 -1 0 0 0 0]", "uniform 0", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (inletSet.Contains(p) || outletSet.Contains(p))
                    return "        type            calculated;\n        value           uniform 0;";
                if (isLaminar)
                    return "        type            calculated;\n        value           uniform 0;";
                // Same wall function as Phase 7B (thermal-sublayer aware Jayatilleke), on walls and coupled interfaces.
                return $"        type            {OpenFoamThermalCaseWriter.AlphatWallFunction};\n        Prt             {F(prt)};\n        value           uniform 0;";
            });

            // 0/<fluid>/nut
            WriteField(caseDir, options, $"0/{r.Name}/nut", "volScalarField", "nut", "[0 2 -1 0 0 0 0]", "uniform 0", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (inletSet.Contains(p) || outletSet.Contains(p) || isLaminar)
                    return "        type            calculated;\n        value           uniform 0;";
                return "        type            nutkWallFunction;\n        value           uniform 0;";
            });

            if (!isLaminar)
            {
                double uRef = Math.Max(uMag, 0.1);
                double intensity = Math.Clamp(options.TurbulenceIntensity, 0.001f, 0.5f);
                double kVal = 1.5 * Math.Pow(uRef * intensity, 2);
                double dH = ResolveRegionHydraulicDiameterM(r, options);
                double lMix = 0.07 * dH;
                double cMu = 0.09;
                double epsVal = Math.Pow(cMu, 0.75) * Math.Pow(kVal, 1.5) / Math.Max(lMix, 1e-6);
                double omegaVal = Math.Sqrt(kVal) / Math.Max(Math.Pow(cMu, 0.25) * lMix, 1e-6);

                WriteField(caseDir, options, $"0/{r.Name}/k", "volScalarField", "k", "[0 2 -2 0 0 0 0]", $"uniform {F(kVal)}", allPatchNames, p =>
                {
                    if (emptyPatches.Contains(p)) return "        type            empty;";
                    if (inletSet.Contains(p))
                        return $"        type            fixedValue;\n        value           uniform {F(kVal)};";
                    if (outletSet.Contains(p))
                        return $"        type            inletOutlet;\n        inletValue      uniform {F(kVal)};\n        value           uniform {F(kVal)};";
                    return options.TargetYPlus <= 5f
                        ? $"        type            kLowReWallFunction;\n        value           uniform {F(kVal)};"
                        : $"        type            kqRWallFunction;\n        value           uniform {F(kVal)};";
                });

                if (useEpsilon)
                {
                    WriteField(caseDir, options, $"0/{r.Name}/epsilon", "volScalarField", "epsilon", "[0 2 -3 0 0 0 0]", $"uniform {F(epsVal)}", allPatchNames, p =>
                    {
                        if (emptyPatches.Contains(p)) return "        type            empty;";
                        if (inletSet.Contains(p))
                            return $"        type            fixedValue;\n        value           uniform {F(epsVal)};";
                        if (outletSet.Contains(p))
                            return $"        type            inletOutlet;\n        inletValue      uniform {F(epsVal)};\n        value           uniform {F(epsVal)};";
                        return $"        type            epsilonWallFunction;\n        value           uniform {F(epsVal)};";
                    });
                }
                else
                {
                    WriteField(caseDir, options, $"0/{r.Name}/omega", "volScalarField", "omega", "[0 0 -1 0 0 0 0]", $"uniform {F(omegaVal)}", allPatchNames, p =>
                    {
                        if (emptyPatches.Contains(p)) return "        type            empty;";
                        if (inletSet.Contains(p))
                            return $"        type            fixedValue;\n        value           uniform {F(omegaVal)};";
                        if (outletSet.Contains(p))
                            return $"        type            inletOutlet;\n        inletValue      uniform {F(omegaVal)};\n        value           uniform {F(omegaVal)};";
                        return $"        type            omegaWallFunction;\n        blending        binomial;\n        value           uniform {F(omegaVal)};";
                    });
                }
            }
        }

        private static void WriteSolidZeroFields(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtRegionSpec r,
            ChtRegionMetadata meta,
            IReadOnlyList<ChtBoundaryPatchInfo> discovered)
        {
            double t0 = r.BaseTemperatureK > 0f ? r.BaseTemperatureK : cht.InitialTemperatureK;
            double p0 = cht.ReferencePressurePa > 0f ? cht.ReferencePressurePa : 101325.0;

            var emptyPatches = new HashSet<string>(
                discovered.Where(p => p.Type.Equals("empty", StringComparison.OrdinalIgnoreCase)).Select(p => p.PatchName),
                StringComparer.OrdinalIgnoreCase);
            var coupledSet = new HashSet<string>(meta.CoupledPatches, StringComparer.OrdinalIgnoreCase);
            var baseSet = new HashSet<string>(meta.BasePatches, StringComparer.OrdinalIgnoreCase);

            var allPatchNames = new List<string>();
            if (discovered.Count > 0)
            {
                allPatchNames.AddRange(discovered.Select(p => p.PatchName));
            }
            else
            {
                allPatchNames.AddRange(meta.BasePatches);
                allPatchNames.AddRange(meta.CoupledPatches);
                allPatchNames.AddRange(meta.AdiabaticPatches);
            }
            allPatchNames = allPatchNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            WriteField(caseDir, options, $"0/{r.Name}/T", "volScalarField", "T", "[0 0 0 1 0 0 0]", $"uniform {F(cht.InitialTemperatureK)}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                if (coupledSet.Contains(p))
                    return $"        type            {CoupledBcType};\n        Tnbr            T;\n        kappaMethod     solidThermo;\n        value           uniform {F(cht.InitialTemperatureK)};";
                if (baseSet.Contains(p))
                {
                    if (r.BaseTemperatureK > 0f)
                        return $"        type            fixedValue;\n        value           uniform {F(r.BaseTemperatureK)};";
                    if (Math.Abs(r.BaseHeatFluxWm2) > 0f)
                        return $"        type            externalWallHeatFluxTemperature;\n        kappaMethod     solidThermo;\n        mode            flux;\n        q               uniform {F(r.BaseHeatFluxWm2)};\n        Ta              uniform {F(t0)};\n        value           uniform {F(cht.InitialTemperatureK)};";
                }
                return "        type            zeroGradient;";
            });

            WriteField(caseDir, options, $"0/{r.Name}/p", "volScalarField", "p", "[1 -1 -2 0 0 0 0]", $"uniform {F(p0)}", allPatchNames, p =>
            {
                if (emptyPatches.Contains(p)) return "        type            empty;";
                return $"        type            calculated;\n        value           uniform {F(p0)};";
            });
        }

        private static void WriteField(
            string caseDir,
            OpenFoamOptions options,
            string relPath,
            string foamClass,
            string objName,
            string dimensions,
            string internalField,
            IReadOnlyList<string> patches,
            Func<string, string> bcBody)
        {
            var sb = new StringBuilder();
            string location = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? "0";
            OpenFoamCaseGenerator.AppendFoamHeader(sb, foamClass, location, objName);
            sb.AppendLine($"dimensions      {dimensions};");
            sb.AppendLine();
            sb.AppendLine($"internalField   {internalField};");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");
            sb.AppendLine("    #includeEtc \"caseDicts/setConstraintTypes\"");
            foreach (string p in patches)
            {
                sb.AppendLine($"    {p}");
                sb.AppendLine("    {");
                sb.AppendLine(bcBody(p));
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, relPath, sb.ToString(), options);
        }

        private static void WriteGlobalSystemStubs(string caseDir, OpenFoamOptions options)
        {
            var sch = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sch, "dictionary", "system", "fvSchemes");
            sch.AppendLine("ddtSchemes {}");
            sch.AppendLine("gradSchemes {}");
            sch.AppendLine("divSchemes {}");
            sch.AppendLine("laplacianSchemes {}");
            sch.AppendLine("interpolationSchemes {}");
            sch.AppendLine("snGradSchemes {}");
            OpenFoamCaseGenerator.AppendFoamFooter(sch);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSchemes", sch.ToString(), options);

            var sol = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sol, "dictionary", "system", "fvSolution");
            OpenFoamCaseGenerator.AppendFoamFooter(sol);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSolution", sol.ToString(), options);
        }

        private static string GradScheme(OpenFoamChtOptions cht)
            => cht.UseCellLimitedGrad ? "cellLimited Gauss linear 1" : "Gauss linear";

        private static string Limiter(OpenFoamChtOptions cht)
            => Fs(float.IsFinite(cht.LaplacianLimiter) ? Math.Clamp(cht.LaplacianLimiter, 0f, 1f) : 0.5f);

        /// <summary>Shortest round-trip float formatting (0.3f -> "0.3", not the widened-double "0.300000012").</summary>
        private static string Fs(float v) => v.ToString(CultureInfo.InvariantCulture);

        private static void WriteFluidSystemFiles(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtRegionSpec r,
            FluidThermalProperties fluid)
        {
            string res = F(Math.Max(cht.ResidualTarget, 1e-8f));
            bool coupled = cht.EnableBuoyancy || !ResolveEquationOfState(r, cht, fluid).Equals("rhoConst", StringComparison.Ordinal);
            string hRelax = Fs(OpenFoamChtOptions.ResolveRelaxation(cht.RelaxationH, coupled ? 0.9f : 0.95f));
            string pRelax = Fs(OpenFoamChtOptions.ResolveRelaxation(cht.RelaxationP, 0.3f));
            string uRelax = Fs(OpenFoamChtOptions.ResolveRelaxation(cht.RelaxationU, 0.7f));
            string? conv = cht.UseFirstOrderConvection ? "bounded Gauss upwind" : null;

            // Turbulence convection: linearUpwind with SecondOrderTurbulence (as Phase 7B), else bounded upwind.
            string Turb(string field) => options.SecondOrderTurbulence
                ? $"bounded Gauss linearUpwind grad({field})"
                : "bounded Gauss upwind";

            var sch = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sch, "dictionary", $"system/{r.Name}", "fvSchemes");
            sch.AppendLine("ddtSchemes\n{\n    default         steadyState;\n}");
            sch.AppendLine($"gradSchemes\n{{\n    default         {GradScheme(cht)};\n}}");
            sch.AppendLine("divSchemes");
            sch.AppendLine("{");
            sch.AppendLine("    default         none;");
            sch.AppendLine($"    div(phi,U)      {conv ?? "bounded Gauss linearUpwind grad(U)"};");
            sch.AppendLine($"    div(phi,h)      {conv ?? "bounded Gauss linearUpwind grad(h)"};");
            sch.AppendLine($"    div(phi,K)      {conv ?? "bounded Gauss linearUpwind default"};");
            sch.AppendLine("    div(phid,p)     bounded Gauss upwind;");
            sch.AppendLine($"    div(phi,k)      {Turb("k")};");
            sch.AppendLine($"    div(phi,omega)  {Turb("omega")};");
            sch.AppendLine($"    div(phi,epsilon) {Turb("epsilon")};");
            sch.AppendLine("    div(((rho*nuEff)*dev2(T(grad(U))))) Gauss linear;");
            sch.AppendLine("}");
            sch.AppendLine($"laplacianSchemes\n{{\n    default         Gauss linear limited {Limiter(cht)};\n}}");
            sch.AppendLine("interpolationSchemes\n{\n    default         linear;\n}");
            sch.AppendLine($"snGradSchemes\n{{\n    default         limited {Limiter(cht)};\n}}");
            sch.AppendLine("fluxRequired\n{\n    default         no;\n    p_rgh           ;\n}");
            sch.AppendLine("wallDist\n{\n    method          meshWave;\n}");
            OpenFoamCaseGenerator.AppendFoamFooter(sch);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"system/{r.Name}/fvSchemes", sch.ToString(), options);

            var sol = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sol, "dictionary", $"system/{r.Name}", "fvSolution");
            sol.AppendLine("solvers");
            sol.AppendLine("{");
            sol.AppendLine("    rho");
            sol.AppendLine("    {");
            sol.AppendLine("        solver          PCG;");
            sol.AppendLine("        preconditioner  DIC;");
            sol.AppendLine("        tolerance       1e-7;");
            sol.AppendLine("        relTol          0;");
            sol.AppendLine("    }");
            sol.AppendLine("    p_rgh");
            sol.AppendLine("    {");
            if (cht.UseGamgPressureSolver)
            {
                sol.AppendLine("        solver          GAMG;");
                sol.AppendLine("        smoother        GaussSeidel;");
                sol.AppendLine("        tolerance       1e-7;");
                sol.AppendLine("        relTol          0.01;");
                sol.AppendLine("        maxIter         100;");
            }
            else
            {
                sol.AppendLine("        solver          PCG;");
                sol.AppendLine("        preconditioner  DIC;");
                sol.AppendLine("        tolerance       1e-7;");
                sol.AppendLine("        relTol          0.01;");
                sol.AppendLine("        maxIter         500;");
            }
            sol.AppendLine("    }");
            sol.AppendLine("    \"(U|h|e|k|omega|epsilon)\"");
            sol.AppendLine("    {");
            sol.AppendLine("        solver          PBiCGStab;");
            sol.AppendLine("        preconditioner  DILU;");
            sol.AppendLine("        tolerance       1e-9;");
            sol.AppendLine("        relTol          0.05;");
            sol.AppendLine("    }");
            sol.AppendLine("}");
            sol.AppendLine("SIMPLE");
            sol.AppendLine("{");
            sol.AppendLine("    momentumPredictor yes;");
            sol.AppendLine($"    nNonOrthogonalCorrectors {Math.Max(0, cht.NonOrthogonalCorrectors)};");
            sol.AppendLine("    residualControl");
            sol.AppendLine("    {");
            sol.AppendLine($"        p_rgh           {res};");
            sol.AppendLine($"        U               {res};");
            sol.AppendLine($"        \"(h|e)\"         {res};");
            sol.AppendLine($"        \"(k|omega|epsilon)\" {res};");
            sol.AppendLine("    }");
            sol.AppendLine("}");
            sol.AppendLine("relaxationFactors");
            sol.AppendLine("{");
            sol.AppendLine($"    fields\n    {{\n        rho             1;\n        p_rgh           {pRelax};\n    }}");
            sol.AppendLine($"    equations\n    {{\n        U               {uRelax};\n        \"(h|e)\"         {hRelax};\n        \"(k|omega|epsilon)\" 0.7;\n    }}");
            sol.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(sol);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"system/{r.Name}/fvSolution", sol.ToString(), options);
        }

        private static void WriteSolidSystemFiles(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtRegionSpec r)
        {
            string res = F(Math.Max(cht.ResidualTarget, 1e-8f));

            var sch = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sch, "dictionary", $"system/{r.Name}", "fvSchemes");
            sch.AppendLine("ddtSchemes\n{\n    default         steadyState;\n}");
            sch.AppendLine($"gradSchemes\n{{\n    default         {GradScheme(cht)};\n}}");
            sch.AppendLine("divSchemes\n{\n    default         Gauss linear;\n}");
            sch.AppendLine($"laplacianSchemes\n{{\n    default         Gauss linear limited {Limiter(cht)};\n}}");
            sch.AppendLine("interpolationSchemes\n{\n    default         linear;\n}");
            sch.AppendLine($"snGradSchemes\n{{\n    default         limited {Limiter(cht)};\n}}");
            OpenFoamCaseGenerator.AppendFoamFooter(sch);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"system/{r.Name}/fvSchemes", sch.ToString(), options);

            var sol = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sol, "dictionary", $"system/{r.Name}", "fvSolution");
            sol.AppendLine("solvers");
            sol.AppendLine("{");
            sol.AppendLine("    h");
            sol.AppendLine("    {");
            sol.AppendLine("        solver          PCG;");
            sol.AppendLine("        preconditioner  DIC;");
            sol.AppendLine("        tolerance       1e-9;");
            sol.AppendLine("        relTol          0.01;");
            sol.AppendLine("        maxIter         500;");
            sol.AppendLine("    }");
            sol.AppendLine("}");
            sol.AppendLine("SIMPLE");
            sol.AppendLine("{");
            sol.AppendLine($"    nNonOrthogonalCorrectors {Math.Max(0, cht.NonOrthogonalCorrectors)};");
            sol.AppendLine("    residualControl");
            sol.AppendLine("    {");
            sol.AppendLine($"        \"(h|e)\"         {res};");
            sol.AppendLine("    }");
            sol.AppendLine("}");
            // Solid conduction is linear (PCG): keep h relaxation at 1 so fluid tuning (RelaxationH) never slows it down.
            sol.AppendLine("relaxationFactors\n{\n    fields {}\n    equations\n    {\n        h               1;\n    }\n}");
            OpenFoamCaseGenerator.AppendFoamFooter(sol);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, $"system/{r.Name}/fvSolution", sol.ToString(), options);
        }

        private static void WriteControlDict(
            string caseDir,
            OpenFoamOptions options,
            OpenFoamChtOptions cht,
            ChtCaseMetadata metadata,
            int? maxSolverIterations = null)
        {
            int endTime = ResolveEndTime(cht, maxSolverIterations);
            int writeInterval = Math.Max(1, Math.Min(cht.WriteInterval, endTime));
            int sampleInterval = ResolveSampleInterval(endTime);

            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "controlDict");
            sb.AppendLine($"application     {SolverApplication};");
            sb.AppendLine("startFrom       startTime;");
            sb.AppendLine("startTime       0;");
            sb.AppendLine("stopAt          endTime;");
            sb.AppendLine($"endTime         {endTime};");
            sb.AppendLine("deltaT          1;");
            sb.AppendLine("writeControl    timeStep;");
            sb.AppendLine($"writeInterval   {writeInterval};");
            sb.AppendLine("purgeWrite      3;");
            sb.AppendLine("writeFormat     ascii;");
            sb.AppendLine("writePrecision  8;");
            sb.AppendLine("writeCompression off;");
            sb.AppendLine("timeFormat      general;");
            sb.AppendLine("timePrecision   8;");
            sb.AppendLine("runTimeModifiable true;");
            sb.AppendLine();
            sb.AppendLine("functions");
            sb.AppendLine("{");

            foreach (ChtRegionMetadata r in metadata.Regions)
            {
                if (!r.IsSolid)
                {
                    if (r.InletPatches.Count > 0)
                    {
                        WriteSurfaceFieldValue(sb, $"cht_{r.Name}_inletBulkT", r.Name, r.InletPatches, "weightedAverage", "phi", "T", sampleInterval);
                        WriteSurfaceFieldValue(sb, $"cht_{r.Name}_massFlowIn", r.Name, r.InletPatches, "sum", null, "phi", sampleInterval);
                        WriteSurfaceFieldValue(sb, PressureInletFunction(r.Name), r.Name, r.InletPatches, "areaAverage", null, "p_rgh p", sampleInterval);
                        WriteSurfaceFieldValue(sb, FlowInletFunction(r.Name), r.Name, r.InletPatches, "sum", null, "phi", sampleInterval);
                    }
                    if (r.OutletPatches.Count > 0)
                    {
                        WriteSurfaceFieldValue(sb, $"cht_{r.Name}_outletBulkT", r.Name, r.OutletPatches, "weightedAverage", "phi", "T", sampleInterval);
                        WriteSurfaceFieldValue(sb, $"cht_{r.Name}_massFlowOut", r.Name, r.OutletPatches, "sum", null, "phi", sampleInterval);
                        WriteSurfaceFieldValue(sb, PressureOutletFunction(r.Name), r.Name, r.OutletPatches, "areaAverage", null, "p_rgh p", sampleInterval);
                        WriteSurfaceFieldValue(sb, FlowOutletFunction(r.Name), r.Name, r.OutletPatches, "sum", null, "phi", sampleInterval);
                    }
                    if (r.CoupledPatches.Count > 0)
                    {
                        WriteWallHeatFlux(sb, $"cht_{r.Name}_wallHeatFlux", r.Name, r.CoupledPatches, sampleInterval);
                    }
                    WriteYPlus(sb, YPlusFunction(r.Name), r.Name, sampleInterval);
                }
                else
                {
                    WriteVolFieldValue(sb, $"cht_{r.Name}_tempMax", r.Name, "max", "T", sampleInterval);
                    WriteVolFieldValue(sb, $"cht_{r.Name}_tempMin", r.Name, "min", "T", sampleInterval);
                    var whfPatches = r.CoupledPatches.Concat(r.BasePatches).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (whfPatches.Count > 0)
                    {
                        WriteWallHeatFlux(sb, $"cht_{r.Name}_wallHeatFlux", r.Name, whfPatches, sampleInterval);
                    }
                }
            }

            sb.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/controlDict", sb.ToString(), options);
        }

        /// <summary><c>endTime</c>: <paramref name="maxSolverIterations"/> when &gt; 0, else <see cref="OpenFoamChtOptions.OuterIterations"/>.</summary>
        public static int ResolveEndTime(OpenFoamChtOptions cht, int? maxSolverIterations)
            => maxSolverIterations is > 0 ? maxSolverIterations.Value : Math.Max(1, cht.OuterIterations);

        /// <summary>
        /// Function-object sampling interval in iterations (<c>max(1, min(10, endTime / 20))</c>) so the post-processor
        /// has enough samples for its trailing-window mean.
        /// </summary>
        public static int ResolveSampleInterval(int endTime) => Math.Max(1, Math.Min(10, endTime / 20));

        public static string PressureInletFunction(string region) => $"pressure_inlet_{region}";
        public static string PressureOutletFunction(string region) => $"pressure_outlet_{region}";
        public static string FlowInletFunction(string region) => $"flow_inlet_{region}";
        public static string FlowOutletFunction(string region) => $"flow_outlet_{region}";
        public static string YPlusFunction(string region) => $"yPlus_{region}";

        private static void AppendSampling(StringBuilder sb, int sampleInterval)
        {
            sb.AppendLine("        executeControl  timeStep;");
            sb.AppendLine($"        executeInterval {sampleInterval};");
            sb.AppendLine("        writeControl    timeStep;");
            sb.AppendLine($"        writeInterval   {sampleInterval};");
        }

        private static void WriteSurfaceFieldValue(
            StringBuilder sb, string name, string region, IReadOnlyList<string> patches, string operation, string? weightField, string fields, int sampleInterval)
        {
            sb.AppendLine($"    {name}");
            sb.AppendLine("    {");
            sb.AppendLine("        type            surfaceFieldValue;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine($"        region          {region};");
            AppendSampling(sb, sampleInterval);
            sb.AppendLine("        log             false;");
            sb.AppendLine("        writeFields     false;");
            sb.AppendLine("        regionType      patch;");
            sb.AppendLine($"        name            {patches[0]};");
            if (patches.Count > 1)
                sb.AppendLine($"        names           ({string.Join(" ", patches)});");
            sb.AppendLine($"        operation       {operation};");
            if (weightField != null)
                sb.AppendLine($"        weightField     {weightField};");
            sb.AppendLine($"        fields          ({fields});");
            sb.AppendLine("    }");
        }

        private static void WriteVolFieldValue(StringBuilder sb, string name, string region, string operation, string field, int sampleInterval)
        {
            sb.AppendLine($"    {name}");
            sb.AppendLine("    {");
            sb.AppendLine("        type            volFieldValue;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine($"        region          {region};");
            AppendSampling(sb, sampleInterval);
            sb.AppendLine("        log             false;");
            sb.AppendLine("        writeFields     false;");
            sb.AppendLine("        regionType      all;");
            sb.AppendLine($"        operation       {operation};");
            sb.AppendLine($"        fields          ({field});");
            sb.AppendLine("    }");
        }

        private static void WriteWallHeatFlux(StringBuilder sb, string name, string region, IReadOnlyList<string> patches, int sampleInterval)
        {
            sb.AppendLine($"    {name}");
            sb.AppendLine("    {");
            sb.AppendLine("        type            wallHeatFlux;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine($"        region          {region};");
            AppendSampling(sb, sampleInterval);
            sb.AppendLine("        log             false;");
            sb.AppendLine("        writeFields     false;");
            sb.AppendLine($"        patches         ({string.Join(" ", patches)});");
            sb.AppendLine("    }");
        }

        private static void WriteYPlus(StringBuilder sb, string name, string region, int sampleInterval)
        {
            sb.AppendLine($"    {name}");
            sb.AppendLine("    {");
            sb.AppendLine("        type            yPlus;");
            sb.AppendLine("        libs            (fieldFunctionObjects);");
            sb.AppendLine($"        region          {region};");
            AppendSampling(sb, sampleInterval);
            sb.AppendLine("        log             false;");
            sb.AppendLine("        writeFields     false;");
            sb.AppendLine("    }");
        }

        public static void WriteMetadata(string caseDir, ChtCaseMetadata metadata)
        {
            string path = Path.Combine(caseDir, MetadataFileName);
            string json = JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json + Environment.NewLine);
        }

        public static ChtCaseMetadata? ReadMetadata(string caseDir)
        {
            string path = Path.Combine(caseDir, MetadataFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ChtCaseMetadata>(File.ReadAllText(path));
        }
    }
}
