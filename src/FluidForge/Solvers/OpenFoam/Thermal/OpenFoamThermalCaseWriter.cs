using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Solvers.Common;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>Wall patch roles of a thermal case (heated and adiabatic walls; constraint patches are excluded).</summary>
    public sealed record ThermalPatchRoles(IReadOnlyList<string> Heated, IReadOnlyList<string> Adiabatic)
    {
        /// <summary>All wall patches (heated first).</summary>
        public IReadOnlyList<string> Walls => Heated.Concat(Adiabatic).ToList();
    }

    /// <summary>
    /// Case metadata written next to a thermal case (<see cref="OpenFoamThermalCaseWriter.MetadataFileName"/>) so the
    /// post-processor works with exactly the properties and patch roles the case was generated with.
    /// </summary>
    public sealed record ThermalCaseMetadata(
        FluidThermalProperties Fluid,
        string EquationOfState,
        string WallThermalMode,
        double WallTemperatureK,
        double WallHeatFluxWm2,
        double InletTemperatureK,
        double CharacteristicLengthM,
        double InletAreaM2,
        IReadOnlyList<string> HeatedPatches,
        IReadOnlyList<string> AdiabaticPatches);

    /// <summary>
    /// Phase 7B: writes the <c>buoyantSimpleFoam</c> (OpenFOAM v2506) part of an <c>Internal3D</c> case:
    /// <c>constant/thermophysicalProperties</c> (<c>heRhoThermo</c>, <c>pureMixture</c>, <c>const</c>, <c>hConst</c>,
    /// <c>rhoConst</c> / <c>Boussinesq</c> / <c>perfectGas</c>), <c>constant/g</c>, <c>constant/turbulenceProperties</c>
    /// (with <c>Prt</c>), the fields <c>0/T</c>, <c>0/p_rgh</c> (Pa), <c>0/p</c> (Pa), <c>0/U</c>, <c>0/alphat</c>,
    /// <c>0/nut</c>, <c>0/k</c>, <c>0/omega</c>|<c>0/epsilon</c>, the thermal <c>fvSchemes</c>/<c>fvSolution</c> and the
    /// thermal function objects (<c>wallHeatFlux</c>, mass-flux weighted bulk temperatures, mass flows, pressure drop).
    /// Called by <see cref="OpenFoamCaseGenerator"/> only when <see cref="OpenFoamOptions.Thermal"/> is enabled.
    /// </summary>
    public static class OpenFoamThermalCaseWriter
    {
        /// <summary>Solver application used when <see cref="OpenFoamOptions.Application"/> is left at <c>simpleFoam</c>.</summary>
        public const string ThermalApplication = "buoyantSimpleFoam";

        /// <summary>Case metadata file read by <see cref="OpenFoamThermalPostProcessor"/>.</summary>
        public const string MetadataFileName = "fluidforge_thermal.json";

        /// <summary>Wall function for <c>alphat</c> on walls (RAS).</summary>
        public const string AlphatWallFunction = "compressible::alphatJayatillekeWallFunction";

        /// <summary>Fluid–solid interface temperature condition prepared for the conjugate (CHT) package 7C.</summary>
        public const string CoupledWallTemperatureCondition = "compressible::turbulentTemperatureCoupledBaffleMixed";

        /// <summary>Values the thermal writer always writes (documented in <c>schemas/native-keywords.json</c>).</summary>
        public static readonly IReadOnlyList<FixedNativeEntry> FixedEntries = new[]
        {
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.type", "heRhoThermo"),
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.mixture", "pureMixture"),
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.transport", "const"),
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.thermo", "hConst"),
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.specie", "specie"),
            new FixedNativeEntry("constant/thermophysicalProperties", "thermoType.energy", "sensibleEnthalpy"),
            new FixedNativeEntry("constant/thermophysicalProperties", "mixture.thermodynamics.Hf", "0"),
            new FixedNativeEntry("system/fvSolution", "solvers.p_rgh.solver", "PCG", "preconditioner DIC, tolerance 1e-7, relTol 0.01, maxIter 500"),
            new FixedNativeEntry("system/fvSolution", "SIMPLE.momentumPredictor", "yes"),
            new FixedNativeEntry("system/fvSolution", "SIMPLE.nNonOrthogonalCorrectors", "1"),
            new FixedNativeEntry("system/fvSolution", "relaxationFactors.fields.p_rgh", "0.3"),
            new FixedNativeEntry("system/fvSolution", "relaxationFactors.fields.rho", "1"),
            new FixedNativeEntry("system/fvSolution", "relaxationFactors.equations.U", "0.7"),
            new FixedNativeEntry("system/fvSchemes", "divSchemes.div(phi,h)", "bounded Gauss linearUpwind grad(h)"),
            new FixedNativeEntry("0/p_rgh", "boundaryField.<wall>.type", "fixedFluxPressure"),
            new FixedNativeEntry("0/p", "boundaryField.<all>.type", "calculated"),
            new FixedNativeEntry("0/nut", "boundaryField.<wall>.type", "nutkWallFunction"),
            new FixedNativeEntry("0/alphat", "boundaryField.<wall>.type", AlphatWallFunction),
            new FixedNativeEntry("system/controlDict", "functions.inletBulkTemp.weightField", "phi", "Mass-flux weighted (mixed-cup) bulk temperature; never area weighted."),
            new FixedNativeEntry("system/controlDict", "functions.outletBulkTemp.weightField", "phi", "Mass-flux weighted (mixed-cup) bulk temperature; never area weighted.")
        };

        private static string F(double value) => (value == 0.0 ? 0.0 : value).ToString("G9", CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------ option resolution

        /// <summary>True when <paramref name="options"/> requests the thermal (buoyantSimpleFoam) setup.</summary>
        public static bool IsEnabled(OpenFoamOptions? options) => options?.Thermal?.Enabled == true;

        /// <summary>
        /// The options a thermal case is generated, solved and post-processed with: <paramref name="options"/> itself when
        /// the thermal setup is off (no change at all); otherwise a copy with <c>Application = buoyantSimpleFoam</c> (unless
        /// set explicitly to something other than <c>simpleFoam</c>) and the fluid preset's density and viscosity.
        /// </summary>
        public static OpenFoamOptions ResolveEffectiveOptions(OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (!IsEnabled(options)) return options;

            OpenFoamOptions copy = options.Clone();
            string app = (copy.Application ?? string.Empty).Trim();
            if (app.Length == 0 || app.Equals("simpleFoam", StringComparison.Ordinal))
                copy.Application = ThermalApplication;

            FluidThermalProperties fluid = ResolveFluid(copy);
            copy.Density = (float)fluid.DensityKgM3;
            copy.DynamicViscosity = (float)fluid.DynamicViscosityPaS;
            return copy;
        }

        /// <summary>Fluid properties of <see cref="OpenFoamThermalOptions.FluidPreset"/> (<c>Custom</c>: Density/DynamicViscosity + Custom* values).</summary>
        public static FluidThermalProperties ResolveFluid(OpenFoamOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            string name = (t.FluidPreset ?? string.Empty).Trim();
            if (name.Length == 0 || name.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                double rho = options.Density, mu = options.DynamicViscosity, k = t.CustomThermalConductivityWmK, cp = t.CustomSpecificHeatJkgK;
                if (!(rho > 0) || !(mu > 0) || !(k > 0) || !(cp > 0) || !(t.CustomMolarMassKgKmol > 0))
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Thermal.FluidPreset 'Custom' needs positive Density, DynamicViscosity, "
                        + "Thermal.CustomThermalConductivityWmK, Thermal.CustomSpecificHeatJkgK and Thermal.CustomMolarMassKgKmol.");
                return new FluidThermalProperties(
                    "Custom", rho, mu, k, cp, t.CustomMolarMassKgKmol, t.CustomThermalExpansion1PerK,
                    t.InletTemperatureK, "rhoConst", "User-defined (solvers/openfoam.json)");
            }

            try
            {
                return ThermalMaterials.GetFluid(name);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException($"{OutputConventions.ConfigTag} Thermal.FluidPreset: {ex.Message} (or 'Custom').", ex);
            }
        }

        /// <summary>Resolves <see cref="OpenFoamThermalOptions.EquationOfState"/> to <c>rhoConst</c>, <c>Boussinesq</c> or <c>perfectGas</c>.</summary>
        public static string ResolveEquationOfState(OpenFoamThermalOptions thermal, FluidThermalProperties fluid)
        {
            ArgumentNullException.ThrowIfNull(thermal);
            ArgumentNullException.ThrowIfNull(fluid);
            string eos = (thermal.EquationOfState ?? "Auto").Trim();
            if (eos.Length == 0 || eos.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                bool gas = fluid.DefaultEquationOfState.Equals("perfectGas", StringComparison.OrdinalIgnoreCase);
                if (gas) return "perfectGas";
                return thermal.EnableBuoyancy ? "Boussinesq" : "rhoConst";
            }
            foreach (string valid in new[] { "rhoConst", "Boussinesq", "perfectGas" })
                if (eos.Equals(valid, StringComparison.OrdinalIgnoreCase)) return valid;
            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} Unknown Thermal.EquationOfState '{thermal.EquationOfState}'. Valid values: Auto, rhoConst, Boussinesq, perfectGas.");
        }

        /// <summary>Normalizes <see cref="OpenFoamThermalOptions.WallThermalMode"/> (<c>Isothermal</c> or <c>ConstantHeatFlux</c>).</summary>
        public static string ResolveWallThermalMode(OpenFoamThermalOptions thermal)
        {
            string mode = (thermal.WallThermalMode ?? "Isothermal").Trim();
            if (mode.Length == 0 || mode.Equals("Isothermal", StringComparison.OrdinalIgnoreCase)) return "Isothermal";
            if (mode.Equals("ConstantHeatFlux", StringComparison.OrdinalIgnoreCase)) return "ConstantHeatFlux";
            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} Unknown Thermal.WallThermalMode '{thermal.WallThermalMode}'. Valid values: Isothermal, ConstantHeatFlux.");
        }

        private static string ResolveTurbulenceModel(OpenFoamOptions options)
        {
            string turb = (options.TurbulenceModel ?? "kOmegaSST").Trim();
            foreach (string valid in new[] { "laminar", "kOmegaSST", "kEpsilon" })
                if (turb.Equals(valid, StringComparison.OrdinalIgnoreCase)) return valid;
            throw new InvalidOperationException(
                $"{OutputConventions.ConfigTag} TurbulenceModel '{options.TurbulenceModel}' is not supported with Thermal.Enabled. "
                + "Valid values: laminar, kOmegaSST, kEpsilon.");
        }

        // ------------------------------------------------------------------ patch roles

        /// <summary>Constraint patch type from the patch name prefix (<c>wedge*</c>, <c>empty*</c>, <c>symmetry*</c>), otherwise <c>null</c>.</summary>
        internal static string? ConstraintType(string patch)
        {
            if (patch.StartsWith("wedge", StringComparison.OrdinalIgnoreCase)) return "wedge";
            if (patch.StartsWith("empty", StringComparison.OrdinalIgnoreCase)) return "empty";
            if (patch.StartsWith("symmetry", StringComparison.OrdinalIgnoreCase)) return "symmetry";
            return null;
        }

        private static bool IsInlet(string patch, string inletName) => patch.Equals(inletName, StringComparison.OrdinalIgnoreCase);

        private static bool IsOutlet(string patch, string outletPrefix) => patch.StartsWith(outletPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Heated and adiabatic walls among <paramref name="patchNames"/> (inlet, outlets, <c>slip*</c> and constraint
        /// patches are not walls). If no configured heated patch exists, every wall not listed as adiabatic is heated.
        /// </summary>
        public static ThermalPatchRoles ClassifyPatches(
            IEnumerable<string> patchNames, string inletName, string outletPrefix, OpenFoamThermalOptions thermal)
        {
            var walls = patchNames
                .Where(p => !IsInlet(p, inletName) && !IsOutlet(p, outletPrefix)
                            && !OpenFoamCaseGenerator.IsSlipPatch(p) && ConstraintType(p) == null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var heatedCfg = new HashSet<string>(thermal.HeatedWallPatches ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var adiabaticCfg = new HashSet<string>(thermal.AdiabaticWallPatches ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            List<string> heated = walls.Where(heatedCfg.Contains).ToList();
            if (heated.Count == 0)
                heated = walls.Where(w => !adiabaticCfg.Contains(w)).ToList();
            List<string> adiabatic = walls.Where(w => !heated.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
            return new ThermalPatchRoles(heated, adiabatic);
        }

        // ------------------------------------------------------------------ 0/ fields

        /// <summary>Writes <c>0/U</c>, <c>0/p</c>, <c>0/p_rgh</c>, <c>0/T</c> and (RAS) <c>0/k</c>, <c>0/omega</c>|<c>0/epsilon</c>, <c>0/nut</c>, <c>0/alphat</c>.</summary>
        public static void WriteZeroFields(
            string caseDir,
            OpenFoamOptions options,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix,
            Vector3 inletDirection,
            float inletAreaM2,
            float nominalInletAreaM2)
        {
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            ThermalPatchRoles roles = ClassifyPatches(patchNames, inletName, outletPrefix, t);
            string mode = ResolveWallThermalMode(t);
            string turb = ResolveTurbulenceModel(options);
            bool laminar = turb == "laminar";

            float speed = OpenFoamCaseGenerator.ResolveEffectiveSpeed(options, inletAreaM2);
            Vector3 uVec = inletDirection * speed;
            string uVecStr = $"({F(uVec.X)} {F(uVec.Y)} {F(uVec.Z)})";
            float nominalFlow = nominalInletAreaM2 > 0f && options.InletDirection is not { Length: 3 } ? speed * nominalInletAreaM2 : 0f;
            string cond = (options.InletCondition ?? "Velocity").Trim();

            string pRef = F(t.ReferencePressurePa);
            string tIn = F(t.InletTemperatureK);

            bool IsHeated(string p) => roles.Heated.Contains(p, StringComparer.OrdinalIgnoreCase);

            // U
            WriteField(caseDir, options, "volVectorField", "U", "[0 1 -1 0 0 0 0]", $"uniform {uVecStr}", patchNames, patch =>
            {
                if (IsInlet(patch, inletName))
                {
                    if (cond.Equals("VolumetricFlowRate", StringComparison.OrdinalIgnoreCase))
                        return new[] { "type            flowRateInletVelocity;", $"volumetricFlowRate constant {F(options.InletVolumetricFlowRate)};", "value           uniform (0 0 0);" };
                    if (cond.Equals("MassFlowRate", StringComparison.OrdinalIgnoreCase))
                        return new[] { "type            flowRateInletVelocity;", $"massFlowRate    constant {F(options.InletMassFlowRate)};", $"rhoInlet        {F(options.Density)};", "value           uniform (0 0 0);" };
                    if (nominalFlow > 0f)
                        return new[] { "type            flowRateInletVelocity;", $"volumetricFlowRate constant {F(nominalFlow)};", "value           uniform (0 0 0);" };
                    return new[] { "type            fixedValue;", $"value           uniform {uVecStr};" };
                }
                if (IsOutlet(patch, outletPrefix))
                    return new[] { "type            inletOutlet;", "inletValue      uniform (0 0 0);", "value           uniform (0 0 0);" };
                if (OpenFoamCaseGenerator.IsSlipPatch(patch))
                    return new[] { "type            slip;" };
                return new[] { "type            noSlip;" };
            });

            // p (static pressure in Pa, computed from p_rgh)
            WriteField(caseDir, options, "volScalarField", "p", "[1 -1 -2 0 0 0 0]", $"uniform {pRef}", patchNames,
                _ => new[] { "type            calculated;", $"value           uniform {pRef};" });

            // p_rgh (Pa)
            WriteField(caseDir, options, "volScalarField", "p_rgh", "[1 -1 -2 0 0 0 0]", $"uniform {pRef}", patchNames, patch =>
                IsOutlet(patch, outletPrefix)
                    ? new[] { "type            fixedValue;", $"value           uniform {pRef};" }
                    : new[] { "type            fixedFluxPressure;", $"value           uniform {pRef};" });

            // T
            WriteField(caseDir, options, "volScalarField", "T", "[0 0 0 1 0 0 0]", $"uniform {tIn}", patchNames, patch =>
            {
                if (IsInlet(patch, inletName))
                    return new[] { "type            fixedValue;", $"value           uniform {tIn};" };
                if (IsOutlet(patch, outletPrefix))
                    return new[] { "type            inletOutlet;", $"inletValue      uniform {tIn};", $"value           uniform {tIn};" };
                if (OpenFoamCaseGenerator.IsSlipPatch(patch) || !IsHeated(patch))
                    return new[] { "type            zeroGradient;" };
                if (mode == "ConstantHeatFlux")
                    return new[]
                    {
                        "type            externalWallHeatFluxTemperature;",
                        "mode            flux;",
                        $"q               uniform {F(t.WallHeatFluxWm2)};",
                        "kappaMethod     fluidThermo;",
                        $"value           uniform {tIn};"
                    };
                return new[] { "type            fixedValue;", $"value           uniform {F(t.WallTemperatureK)};" };
            });

            if (laminar)
                return;

            (double kVal, double omegaVal, double epsilonVal, _) =
                OpenFoamCaseGenerator.ComputeInflowTurbulence(options, isExternal: false, speed, inletAreaM2);

            string[] InflowOutflow(string patch, string val) => IsInlet(patch, inletName)
                ? new[] { "type            fixedValue;", $"value           uniform {val};" }
                : new[] { "type            inletOutlet;", $"inletValue      uniform {val};", $"value           uniform {val};" };

            bool IsFlowPort(string patch) => IsInlet(patch, inletName) || IsOutlet(patch, outletPrefix);

            string kStr = F(kVal);
            string kWall = options.TargetYPlus <= 5.0f ? "kLowReWallFunction" : "kqRWallFunction";
            WriteField(caseDir, options, "volScalarField", "k", "[0 2 -2 0 0 0 0]", $"uniform {kStr}", patchNames, patch =>
                IsFlowPort(patch) ? InflowOutflow(patch, kStr)
                : OpenFoamCaseGenerator.IsSlipPatch(patch) ? new[] { "type            slip;" }
                : new[] { $"type            {kWall};", $"value           uniform {kStr};" });

            if (turb == "kEpsilon")
            {
                string eStr = F(epsilonVal);
                WriteField(caseDir, options, "volScalarField", "epsilon", "[0 2 -3 0 0 0 0]", $"uniform {eStr}", patchNames, patch =>
                    IsFlowPort(patch) ? InflowOutflow(patch, eStr)
                    : OpenFoamCaseGenerator.IsSlipPatch(patch) ? new[] { "type            slip;" }
                    : new[] { "type            epsilonWallFunction;", $"value           uniform {eStr};" });
            }
            else
            {
                string oStr = F(omegaVal);
                WriteField(caseDir, options, "volScalarField", "omega", "[0 0 -1 0 0 0 0]", $"uniform {oStr}", patchNames, patch =>
                    IsFlowPort(patch) ? InflowOutflow(patch, oStr)
                    : OpenFoamCaseGenerator.IsSlipPatch(patch) ? new[] { "type            slip;" }
                    : new[] { "type            omegaWallFunction;", "blending        binomial;", $"value           uniform {oStr};" });
            }

            WriteField(caseDir, options, "volScalarField", "nut", "[0 2 -1 0 0 0 0]", "uniform 0", patchNames, patch =>
                IsFlowPort(patch) ? new[] { "type            calculated;", "value           uniform 0;" }
                : OpenFoamCaseGenerator.IsSlipPatch(patch) ? new[] { "type            slip;" }
                : new[] { "type            nutkWallFunction;", "value           uniform 0;" });

            string prt = F(t.TurbulentPrandtl > 0f ? t.TurbulentPrandtl : 0.85f);
            WriteField(caseDir, options, "volScalarField", "alphat", "[1 -1 -1 0 0 0 0]", "uniform 0", patchNames, patch =>
                IsFlowPort(patch) ? new[] { "type            calculated;", "value           uniform 0;" }
                : OpenFoamCaseGenerator.IsSlipPatch(patch) ? new[] { "type            slip;" }
                : new[] { $"type            {AlphatWallFunction};", $"Prt             {prt};", "value           uniform 0;" });
        }

        private static void WriteField(
            string caseDir,
            OpenFoamOptions options,
            string foamClass,
            string objectName,
            string dimensions,
            string internalField,
            IReadOnlyList<string> patchNames,
            Func<string, string[]> boundary)
        {
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, foamClass, "0", objectName);
            sb.AppendLine($"dimensions      {dimensions};");
            sb.AppendLine();
            sb.AppendLine($"internalField   {internalField};");
            sb.AppendLine();
            sb.AppendLine("boundaryField");
            sb.AppendLine("{");
            foreach (string patch in patchNames)
            {
                sb.AppendLine($"    {patch}");
                sb.AppendLine("    {");
                string? constraint = ConstraintType(patch);
                string[] lines = constraint != null ? new[] { $"type            {constraint};" } : boundary(patch);
                foreach (string line in lines)
                    sb.AppendLine("        " + line);
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "0/" + objectName, sb.ToString(), options);
        }

        // ------------------------------------------------------------------ constant/

        /// <summary>Writes <c>constant/thermophysicalProperties</c>, <c>constant/g</c> and <c>constant/turbulenceProperties</c>.</summary>
        public static void WriteConstantDictionaries(string caseDir, OpenFoamOptions options)
        {
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            FluidThermalProperties fluid = ResolveFluid(options);
            string eos = ResolveEquationOfState(t, fluid);

            var tp = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(tp, "dictionary", "constant", "thermophysicalProperties");
            tp.AppendLine($"// Fluid: {fluid.Name} ({fluid.Source})");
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
            if (eos == "rhoConst")
            {
                tp.AppendLine("    equationOfState");
                tp.AppendLine("    {");
                tp.AppendLine($"        rho             {F(fluid.DensityKgM3)};");
                tp.AppendLine("    }");
            }
            else if (eos == "Boussinesq")
            {
                tp.AppendLine("    equationOfState");
                tp.AppendLine("    {");
                tp.AppendLine($"        rho0            {F(fluid.DensityKgM3)};");
                tp.AppendLine($"        T0              {F(t.InletTemperatureK)};");
                tp.AppendLine($"        beta            {F(fluid.ThermalExpansion1PerK)};");
                tp.AppendLine("    }");
            }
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
            tp.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(tp);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "constant/thermophysicalProperties", tp.ToString(), options);

            Vector3 g = Vector3.Zero;
            if (t.EnableBuoyancy)
            {
                if (t.Gravity is not { Length: 3 } || t.Gravity.Any(v => !float.IsFinite(v)))
                    throw new InvalidOperationException($"{OutputConventions.ConfigTag} Thermal.Gravity must have three finite components.");
                g = new Vector3(t.Gravity[0], t.Gravity[1], t.Gravity[2]);
            }
            var gsb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(gsb, "uniformDimensionedVectorField", "constant", "g");
            gsb.AppendLine("dimensions      [0 1 -2 0 0 0 0];");
            gsb.AppendLine($"value           ({F(g.X)} {F(g.Y)} {F(g.Z)});");
            OpenFoamCaseGenerator.AppendFoamFooter(gsb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "constant/g", gsb.ToString(), options);

            string turb = ResolveTurbulenceModel(options);
            var tsb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(tsb, "dictionary", "constant", "turbulenceProperties");
            if (turb == "laminar")
            {
                tsb.AppendLine("simulationType  laminar;");
            }
            else
            {
                tsb.AppendLine("simulationType  RAS;");
                tsb.AppendLine();
                tsb.AppendLine("RAS");
                tsb.AppendLine("{");
                tsb.AppendLine($"    RASModel        {turb};");
                tsb.AppendLine("    turbulence      on;");
                tsb.AppendLine("    printCoeffs     on;");
                tsb.AppendLine();
                // EddyDiffusivity reads Prt from the model coefficients (default 1.0 in v2506).
                tsb.AppendLine($"    {turb}Coeffs");
                tsb.AppendLine("    {");
                tsb.AppendLine($"        Prt             {F(t.TurbulentPrandtl > 0f ? t.TurbulentPrandtl : 0.85f)};");
                tsb.AppendLine("    }");
                tsb.AppendLine("}");
            }
            OpenFoamCaseGenerator.AppendFoamFooter(tsb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "constant/turbulenceProperties", tsb.ToString(), options);
        }

        // ------------------------------------------------------------------ system/

        /// <summary>Thermal <c>system/fvSchemes</c> for <c>buoyantSimpleFoam</c> (second-order bounded energy convection).</summary>
        public static void WriteFvSchemes(string caseDir, OpenFoamOptions options)
        {
            string turbScheme = options.SecondOrderTurbulence ? "bounded Gauss linearUpwind grad({0})" : "bounded Gauss upwind";
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "fvSchemes");
            sb.AppendLine("ddtSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         steadyState;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("gradSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         Gauss linear;");
            sb.AppendLine("    grad(U)         cellLimited Gauss linear 1;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("divSchemes");
            sb.AppendLine("{");
            sb.AppendLine("    default         none;");
            sb.AppendLine("    div(phi,U)      bounded Gauss linearUpwindV grad(U);");
            sb.AppendLine("    div(phi,h)      bounded Gauss linearUpwind grad(h);");
            sb.AppendLine("    div(phi,e)      bounded Gauss linearUpwind grad(e);");
            sb.AppendLine("    div(phi,K)      bounded Gauss upwind;");
            sb.AppendLine("    div(phi,Ekp)    bounded Gauss upwind;");
            foreach (string f in new[] { "k", "omega", "epsilon" })
                sb.AppendLine($"    div(phi,{f}){new string(' ', Math.Max(1, 8 - f.Length))}{string.Format(CultureInfo.InvariantCulture, turbScheme, f)};");
            sb.AppendLine("    div(((rho*nuEff)*dev2(T(grad(U))))) Gauss linear;");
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
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSchemes", sb.ToString(), options);
        }

        /// <summary>Thermal <c>system/fvSolution</c> (<c>p_rgh</c> PCG/DIC, <c>U/h/turb</c> PBiCGStab/DILU, SIMPLE with energy residual control).</summary>
        public static void WriteFvSolution(string caseDir, OpenFoamOptions options)
        {
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            FluidThermalProperties fluid = ResolveFluid(options);
            bool coupled = t.EnableBuoyancy || !ResolveEquationOfState(t, fluid).Equals("rhoConst", StringComparison.Ordinal);
            string res = F(MathF.Max(options.ResidualTarget, 1e-8f));
            // Constant density without gravity: the energy equation is a passive scalar -> nearly unrelaxed.
            string hRelax = coupled ? "0.9" : "0.95";

            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "fvSolution");
            sb.AppendLine("solvers");
            sb.AppendLine("{");
            sb.AppendLine("    p_rgh");
            sb.AppendLine("    {");
            sb.AppendLine("        solver          PCG;");
            sb.AppendLine("        preconditioner  DIC;");
            sb.AppendLine("        tolerance       1e-7;");
            sb.AppendLine("        relTol          0.01;");
            sb.AppendLine("        maxIter         500;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    \"(U|h|e|k|omega|epsilon)\"");
            sb.AppendLine("    {");
            sb.AppendLine("        solver          PBiCGStab;");
            sb.AppendLine("        preconditioner  DILU;");
            sb.AppendLine("        tolerance       1e-9;");
            sb.AppendLine("        relTol          0.05;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("SIMPLE");
            sb.AppendLine("{");
            sb.AppendLine("    momentumPredictor yes;");
            sb.AppendLine("    nNonOrthogonalCorrectors 1;");
            sb.AppendLine();
            sb.AppendLine("    residualControl");
            sb.AppendLine("    {");
            sb.AppendLine($"        p_rgh           {res};");
            sb.AppendLine($"        U               {res};");
            sb.AppendLine($"        \"(h|e)\"         {res};");
            sb.AppendLine($"        \"(k|omega|epsilon)\" {res};");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("relaxationFactors");
            sb.AppendLine("{");
            sb.AppendLine("    fields");
            sb.AppendLine("    {");
            sb.AppendLine("        rho             1;");
            sb.AppendLine("        p_rgh           0.3;");
            sb.AppendLine("    }");
            sb.AppendLine("    equations");
            sb.AppendLine("    {");
            sb.AppendLine("        U               0.7;");
            sb.AppendLine($"        \"(h|e)\"         {hRelax};");
            sb.AppendLine("        \"(k|omega|epsilon)\" 0.7;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSolution", sb.ToString(), options);
        }

        /// <summary>
        /// Appends the thermal function objects to an open <c>functions { }</c> block of <c>system/controlDict</c>:
        /// <c>wallHeatFlux</c>, the mass-flux weighted (<c>weightField phi</c>) <c>inletBulkTemp</c>/<c>outletBulkTemp</c>,
        /// <c>massFlowInlet</c>/<c>massFlowOutlet</c>, <c>pressureDrop</c> (area-mean <c>p_rgh</c> inlet minus outlets),
        /// <c>heatedWallTemp</c> and, for <c>ConstantHeatFlux</c>, <c>wallMaxTemp</c> plus <c>wallTemp_&lt;patch&gt;</c>.
        /// </summary>
        public static void AppendControlDictFunctions(
            StringBuilder sb,
            OpenFoamOptions options,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix,
            IReadOnlyList<string> outletPatches)
        {
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            ThermalPatchRoles roles = ClassifyPatches(patchNames, inletName, outletPrefix, t);
            List<string> outlets = outletPatches.Count > 0 ? outletPatches.ToList() : new List<string> { outletPrefix };
            string outletList = string.Join(" ", outlets);

            void Header(string name, string type)
            {
                sb.AppendLine();
                sb.AppendLine($"    {name}");
                sb.AppendLine("    {");
                sb.AppendLine($"        type            {type};");
                sb.AppendLine("        libs            (fieldFunctionObjects);");
            }

            void SurfaceValue(string name, IReadOnlyList<string> patches, string operation, string fields, string? weightField = null, bool writeArea = false)
            {
                Header(name, "surfaceFieldValue");
                sb.AppendLine("        writeControl    timeStep;");
                sb.AppendLine("        writeInterval   1;");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        writeFields     false;");
                sb.AppendLine("        log             false;");
                sb.AppendLine("        regionType      patch;");
                // OpenFOAM v2506 surfaceFieldValue reads `name` as keyType::LITERAL and `names` as wordRes for multiple patches.
                sb.AppendLine($"        name            {patches[0]};");
                if (patches.Count > 1)
                    sb.AppendLine($"        names           ({string.Join(" ", patches)});");
                sb.AppendLine($"        operation       {operation};");
                if (weightField != null)
                    sb.AppendLine($"        weightField     {weightField};");
                if (writeArea)
                    sb.AppendLine("        writeArea       true;");
                sb.AppendLine($"        fields          ({fields});");
                sb.AppendLine("    }");
            }

            // Mixed-cup (mass-flux weighted) bulk temperatures: weightedAverage with weightField phi, never area weighted.
            SurfaceValue("inletBulkTemp", new[] { inletName }, "weightedAverage", "T", weightField: "phi");
            SurfaceValue("outletBulkTemp", outlets, "weightedAverage", "T", weightField: "phi");
            SurfaceValue("massFlowInlet", new[] { inletName }, "sum", "phi");
            SurfaceValue("massFlowOutlet", outlets, "sum", "phi");

            if (roles.Walls.Count > 0)
            {
                Header("wallHeatFlux", "wallHeatFlux");
                sb.AppendLine("        executeControl  timeStep;");
                sb.AppendLine("        executeInterval 1;");
                sb.AppendLine("        writeControl    writeTime;");
                sb.AppendLine("        log             false;");
                sb.AppendLine($"        patches         ({string.Join(" ", roles.Walls)});");
                sb.AppendLine("    }");
            }

            if (roles.Heated.Count > 0)
            {
                SurfaceValue("heatedWallTemp", roles.Heated, "areaAverage", "T", writeArea: true);
                if (ResolveWallThermalMode(t) == "ConstantHeatFlux")
                {
                    SurfaceValue("wallMaxTemp", roles.Heated, "max", "T");
                    foreach (string patch in roles.Heated)
                        SurfaceValue($"wallTemp_{patch}", new[] { patch }, "areaAverage", "T", writeArea: true);
                }
            }

            // Static pressure drop (area mean p_rgh inlet minus outlets) in Pa.
            Header("pressureDrop", "multiFieldValue");
            sb.AppendLine("        operation       subtract;");
            sb.AppendLine("        writeControl    timeStep;");
            sb.AppendLine("        writeInterval   1;");
            sb.AppendLine("        executeControl  timeStep;");
            sb.AppendLine("        executeInterval 1;");
            sb.AppendLine("        log             false;");
            sb.AppendLine("        functions");
            sb.AppendLine("        {");
            foreach ((string region, string patches) in new[] { ("inletRegion", inletName), ("outletRegion", outletList) })
            {
                string[] list = patches.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                sb.AppendLine($"            {region}");
                sb.AppendLine("            {");
                sb.AppendLine("                type            surfaceFieldValue;");
                sb.AppendLine("                libs            (fieldFunctionObjects);");
                sb.AppendLine("                regionType      patch;");
                sb.AppendLine($"                name            {list[0]};");
                if (list.Length > 1)
                    sb.AppendLine($"                names           ({string.Join(" ", list)});");
                sb.AppendLine("                operation       areaAverage;");
                sb.AppendLine("                fields          (p_rgh);");
                sb.AppendLine("                writeFields     false;");
                sb.AppendLine("                log             false;");
                sb.AppendLine("            }");
            }
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        // ------------------------------------------------------------------ metadata

        /// <summary>Builds the metadata of a thermal case from the effective options.</summary>
        public static ThermalCaseMetadata BuildMetadata(
            OpenFoamOptions options,
            IReadOnlyList<string> patchNames,
            string inletName,
            string outletPrefix,
            float smallestPortAreaM2,
            float inletAreaM2,
            ModelRecord? record = null)
        {
            OpenFoamThermalOptions t = options.Thermal ?? new OpenFoamThermalOptions();
            FluidThermalProperties fluid = ResolveFluid(options);
            ThermalPatchRoles roles = ClassifyPatches(patchNames, inletName, outletPrefix, t);
            double length = ResolveCharacteristicLengthM(options, smallestPortAreaM2, record);
            return new ThermalCaseMetadata(
                fluid, ResolveEquationOfState(t, fluid), ResolveWallThermalMode(t),
                t.WallTemperatureK, t.WallHeatFluxWm2, t.InletTemperatureK,
                length, inletAreaM2, roles.Heated, roles.Adiabatic);
        }

        /// <summary>
        /// Length for Nu and Re: <see cref="OpenFoamThermalOptions.CharacteristicLengthMm"/>, else
        /// <see cref="OpenFoamOptions.HydraulicDiameter"/>, else the geometry's hydraulic diameter
        /// (<see cref="GeometryHydraulicDiameterKey"/> in mm from <paramref name="record"/>), else the equivalent diameter
        /// <c>sqrt(4 A / pi)</c> of the smallest port.
        /// </summary>
        public static double ResolveCharacteristicLengthM(OpenFoamOptions options, float smallestPortAreaM2, ModelRecord? record = null)
        {
            float mm = options.Thermal?.CharacteristicLengthMm ?? 0f;
            if (mm > 0f && float.IsFinite(mm)) return mm * 1e-3;
            if (options.HydraulicDiameter > 0f) return options.HydraulicDiameter;
            if (record?.PassiveParameters != null)
            {
                foreach (string key in new[] { GeometryHydraulicDiameterKey, GeometryMetricHydraulicDiameterKey })
                {
                    if (record.PassiveParameters.TryGetValue(key, out float dhMm) && float.IsFinite(dhMm) && dhMm > 0f)
                        return dhMm * 1e-3;
                }
            }
            return smallestPortAreaM2 > 1e-12f ? Math.Sqrt(4.0 * smallestPortAreaM2 / Math.PI) : 0.0;
        }

        /// <summary>Record key (mm) of the geometry hydraulic diameter (preferred).</summary>
        public const string GeometryHydraulicDiameterKey = "Geometry_HydraulicDiameterMm";

        /// <summary>Record key (mm) under which geometry generators publish <c>AddMetric("HydraulicDiameterMm", ...)</c>.</summary>
        public const string GeometryMetricHydraulicDiameterKey = "HydraulicDiameterMm";

        /// <summary>Writes <see cref="MetadataFileName"/> into <paramref name="caseDir"/>.</summary>
        public static void WriteMetadata(string caseDir, ThermalCaseMetadata metadata)
        {
            var root = new JsonObject
            {
                ["Fluid"] = new JsonObject
                {
                    ["Name"] = metadata.Fluid.Name,
                    ["DensityKgM3"] = metadata.Fluid.DensityKgM3,
                    ["DynamicViscosityPaS"] = metadata.Fluid.DynamicViscosityPaS,
                    ["ThermalConductivityWmK"] = metadata.Fluid.ThermalConductivityWmK,
                    ["SpecificHeatJkgK"] = metadata.Fluid.SpecificHeatJkgK,
                    ["MolarMassKgKmol"] = metadata.Fluid.MolarMassKgKmol,
                    ["ThermalExpansion1PerK"] = metadata.Fluid.ThermalExpansion1PerK,
                    ["ReferenceTemperatureK"] = metadata.Fluid.ReferenceTemperatureK,
                    ["DefaultEquationOfState"] = metadata.Fluid.DefaultEquationOfState,
                    ["Source"] = metadata.Fluid.Source
                },
                ["EquationOfState"] = metadata.EquationOfState,
                ["WallThermalMode"] = metadata.WallThermalMode,
                ["WallTemperatureK"] = metadata.WallTemperatureK,
                ["WallHeatFluxWm2"] = metadata.WallHeatFluxWm2,
                ["InletTemperatureK"] = metadata.InletTemperatureK,
                ["CharacteristicLengthM"] = metadata.CharacteristicLengthM,
                ["InletAreaM2"] = metadata.InletAreaM2,
                ["HeatedPatches"] = new JsonArray(metadata.HeatedPatches.Select(p => (JsonNode?)p).ToArray()),
                ["AdiabaticPatches"] = new JsonArray(metadata.AdiabaticPatches.Select(p => (JsonNode?)p).ToArray())
            };
            File.WriteAllText(
                Path.Combine(caseDir, MetadataFileName),
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        /// <summary>Reads <see cref="MetadataFileName"/> from <paramref name="caseDir"/>; <c>null</c> when missing or unreadable.</summary>
        public static ThermalCaseMetadata? ReadMetadata(string caseDir)
        {
            string path = Path.Combine(caseDir, MetadataFileName);
            if (!File.Exists(path)) return null;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root || root["Fluid"] is not JsonObject f)
                    return null;
                double D(JsonObject o, string key) => o[key]?.GetValue<double>() ?? 0.0;
                string S(JsonObject o, string key) => o[key]?.GetValue<string>() ?? string.Empty;
                IReadOnlyList<string> L(string key) => root[key] is JsonArray a
                    ? a.Select(n => n?.GetValue<string>() ?? string.Empty).Where(s => s.Length > 0).ToList()
                    : Array.Empty<string>();
                var fluid = new FluidThermalProperties(
                    S(f, "Name"), D(f, "DensityKgM3"), D(f, "DynamicViscosityPaS"), D(f, "ThermalConductivityWmK"),
                    D(f, "SpecificHeatJkgK"), D(f, "MolarMassKgKmol"), D(f, "ThermalExpansion1PerK"),
                    D(f, "ReferenceTemperatureK"), S(f, "DefaultEquationOfState"), S(f, "Source"));
                return new ThermalCaseMetadata(
                    fluid, S(root, "EquationOfState"), S(root, "WallThermalMode"),
                    D(root, "WallTemperatureK"), D(root, "WallHeatFluxWm2"), D(root, "InletTemperatureK"),
                    D(root, "CharacteristicLengthM"), D(root, "InletAreaM2"), L("HeatedPatches"), L("AdiabaticPatches"));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or FormatException)
            {
                SimulationLog.Warning($"[OpenFOAM] Ignoring unreadable thermal case metadata '{path}': {ex.Message}");
                return null;
            }
        }
    }
}
