using System;
using FluidForge.Core;

namespace FluidForge.Solvers.OpenFoam.Thermal
{
    /// <summary>
    /// Phase 7B: single-region convective heat transfer with OpenFOAM v2506 <c>buoyantSimpleFoam</c>
    /// (<c>heRhoThermo</c> / <c>pureMixture</c> / <c>const</c> transport / <c>hConst</c> thermo / <c>sensibleEnthalpy</c>).
    /// Nested under <see cref="OpenFoamOptions.Thermal"/> in <c>solvers/openfoam.json</c>; <c>null</c> or
    /// <see cref="Enabled"/> = <c>false</c> leaves the isothermal <c>simpleFoam</c> setup completely unchanged.
    /// </summary>
    [NativeTool("OpenFOAM")]
    public sealed class OpenFoamThermalOptions
    {
        /// <summary>Switches the case to <c>buoyantSimpleFoam</c> with an energy equation (default <c>false</c>).</summary>
        [Setting(SettingKind.Derived, "true: application buoyantSimpleFoam (unless Application is set explicitly), thermophysicalProperties, g, T, p_rgh, alphat and the thermal function objects are written; p becomes the static pressure in Pa.")]
        [NativeKey("system/controlDict", "application")]
        [NativeKey("constant/thermophysicalProperties", "thermoType")]
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// Fluid property preset from <c>ThermalMaterials</c>: <c>Water_20C</c> (default), <c>Air_20C</c>,
        /// <c>WaterGlycol_50_50</c>, <c>Oil_ISO32</c>, or <c>Custom</c> (density and viscosity from
        /// <see cref="OpenFoamOptions.Density"/> / <see cref="OpenFoamOptions.DynamicViscosity"/> plus the <c>Custom*</c> values).
        /// A named preset also sets the density and viscosity used for mesh planning and the Reynolds number.
        /// </summary>
        [Setting(SettingKind.Derived, "Preset values become rho/rho0, mu, Pr = mu*cp/k, Cp and molWeight; Custom takes Density, DynamicViscosity and the Custom* settings.")]
        [NativeKey("constant/thermophysicalProperties", "mixture.transport.mu / Pr")]
        [NativeKey("constant/thermophysicalProperties", "mixture.thermodynamics.Cp")]
        [NativeKey("constant/thermophysicalProperties", "mixture.specie.molWeight")]
        [NativeKey("constant/thermophysicalProperties", "mixture.equationOfState")]
        public string FluidPreset { get; set; } = "Water_20C";

        /// <summary>
        /// Equation of state: <c>Auto</c> (default; <c>Boussinesq</c> for liquids with buoyancy, otherwise the preset's
        /// default: <c>rhoConst</c> for liquids, <c>perfectGas</c> for gases), <c>rhoConst</c>, <c>Boussinesq</c> or <c>perfectGas</c>.
        /// </summary>
        [Setting(SettingKind.Derived, "Auto: Boussinesq for liquids with EnableBuoyancy, otherwise the fluid preset's default (rhoConst for liquids, perfectGas for gases).")]
        [NativeKey("constant/thermophysicalProperties", "thermoType.equationOfState")]
        public string EquationOfState { get; set; } = "Auto";

        /// <summary>Gravity on (buoyancy); <c>false</c> (default) writes <c>g = (0 0 0)</c> for pure forced convection.</summary>
        [Setting(SettingKind.Derived, "false writes value (0 0 0) to constant/g (no buoyancy); true writes Gravity.")]
        [NativeKey("constant/g", "value")]
        public bool EnableBuoyancy { get; set; } = false;

        /// <summary>Gravity vector in m/s² used when <see cref="EnableBuoyancy"/> is <c>true</c> (default <c>[0, 0, -9.81]</c>).</summary>
        [Setting(SettingKind.Derived, "Written to constant/g only when EnableBuoyancy is true.")]
        [NativeKey("constant/g", "value")]
        public float[] Gravity { get; set; } = { 0f, 0f, -9.81f };

        /// <summary>Absolute reference/outlet pressure in Pa (default 101325); <c>p_rgh</c> and <c>p</c> are in Pa, not <c>p/rho</c>.</summary>
        [Setting(SettingKind.Native, "Absolute pressure in Pa (not p/rho): p_rgh outlet value and the initial p / p_rgh fields.")]
        [NativeKey("0/p_rgh", "boundaryField.<outlet*>.value")]
        [NativeKey("0/p_rgh", "internalField")]
        [NativeKey("0/p", "internalField")]
        public float ReferencePressurePa { get; set; } = 101325f;

        /// <summary>Inlet (and initial) temperature in K (default 293.15).</summary>
        [Setting(SettingKind.Native, "Also the initial field, the outlet backflow value and T0 of the Boussinesq equation of state.")]
        [NativeKey("0/T", "boundaryField.<inlet>.value")]
        [NativeKey("0/T", "internalField")]
        public float InletTemperatureK { get; set; } = 293.15f;

        /// <summary>Thermal condition of the heated walls: <c>Isothermal</c> (default; fixed <see cref="WallTemperatureK"/>) or <c>ConstantHeatFlux</c> (<see cref="WallHeatFluxWm2"/>).</summary>
        [Setting(SettingKind.Derived, "Isothermal -> fixedValue; ConstantHeatFlux -> externalWallHeatFluxTemperature (mode flux, kappaMethod fluidThermo).")]
        [NativeKey("0/T", "boundaryField.<heated>.type")]
        public string WallThermalMode { get; set; } = "Isothermal";

        /// <summary>Temperature of the heated walls in K for <c>Isothermal</c> (default 353.15).</summary>
        [Setting(SettingKind.Native, "Used when WallThermalMode is Isothermal.")]
        [NativeKey("0/T", "boundaryField.<heated>.value")]
        public float WallTemperatureK { get; set; } = 353.15f;

        /// <summary>Heat flux into the fluid in W/m² for <c>ConstantHeatFlux</c> (default 10000).</summary>
        [Setting(SettingKind.Native, "Used when WallThermalMode is ConstantHeatFlux (positive = heating the fluid).")]
        [NativeKey("0/T", "boundaryField.<heated>.q")]
        public float WallHeatFluxWm2 { get; set; } = 10000f;

        /// <summary>
        /// Heated wall patches (default <c>["heated_walls"]</c>). If none of them exists in the mesh, every wall patch
        /// that is not listed in <see cref="AdiabaticWallPatches"/> is heated (e.g. the plain <c>wall</c> patch).
        /// </summary>
        [Setting(SettingKind.Native, "Patch names in the multi-solid STL / mesh; fallback: all walls not listed as adiabatic (e.g. 'wall').")]
        [NativeKey("0/T", "boundaryField.<heated>")]
        public string[] HeatedWallPatches { get; set; } = { "heated_walls" };

        /// <summary>Adiabatic wall patches (default <c>["adiabatic_walls"]</c>; <c>zeroGradient</c> temperature).</summary>
        [Setting(SettingKind.Native, "Patch names written with zeroGradient temperature.")]
        [NativeKey("0/T", "boundaryField.<adiabatic>")]
        public string[] AdiabaticWallPatches { get; set; } = { "adiabatic_walls" };

        /// <summary>Turbulent Prandtl number <c>Prt</c> (default 0.85) for <c>alphat</c> (RAS only).</summary>
        [Setting(SettingKind.Native, "Same value in the turbulence model coefficients and the alphat wall function.")]
        [NativeKey("constant/turbulenceProperties", "RAS.<model>Coeffs.Prt")]
        [NativeKey("0/alphat", "boundaryField.<wall>.Prt")]
        public float TurbulentPrandtl { get; set; } = 0.85f;

        /// <summary>
        /// Length in mm for the Nusselt and Reynolds numbers (0 = default: <see cref="OpenFoamOptions.HydraulicDiameter"/>,
        /// otherwise the equivalent diameter of the smallest port).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Nu = h * L / k and Re use this length (0 = HydraulicDiameter, otherwise the equivalent diameter of the smallest port).")]
        public float CharacteristicLengthMm { get; set; } = 0f;

        /// <summary>
        /// Energy balance gate: maximum <c>|Q_wall - Q_fluid| / max(Q_wall, Q_fluid)</c> in percent (default 2.0;
        /// the FastAndDirty preset uses 10 with <see cref="EnergyBalanceGate"/> = <c>Warn</c>).
        /// </summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate: energy balance error (wall heat flux integral vs. m*cp*(T_out - T_in)) above this fails the run (EnergyBalanceGate = Fail) or warns (Warn).")]
        public float MaxEnergyBalanceErrorPercent { get; set; } = 2.0f;

        /// <summary>Energy balance gate switch: <c>Fail</c> (default; hard gate), <c>Warn</c> (log only) or <c>Off</c>.</summary>
        [Setting(SettingKind.FluidForgeOnly, "Gate switch for MaxEnergyBalanceErrorPercent (Off / Warn / Fail).")]
        public string EnergyBalanceGate { get; set; } = "Fail";

        /// <summary>Reference (baseline) Nusselt number <c>Nu0</c> for the performance evaluation criterion (0 = no PEC).</summary>
        [Setting(SettingKind.FluidForgeOnly, "PEC = (Nu/Nu0) / (f/f0)^(1/3); 0 = PEC not computed.")]
        public float ReferenceNusselt { get; set; } = 0f;

        /// <summary>Reference (baseline) Darcy friction factor <c>f0</c> for the performance evaluation criterion (0 = no PEC).</summary>
        [Setting(SettingKind.FluidForgeOnly, "PEC = (Nu/Nu0) / (f/f0)^(1/3); 0 = PEC not computed.")]
        public float ReferenceFrictionFactor { get; set; } = 0f;

        /// <summary>Thermal conductivity in W/(m·K) for <c>FluidPreset = Custom</c> (written as <c>Pr = mu*cp/k</c>).</summary>
        [Setting(SettingKind.Derived, "FluidPreset Custom only: written as Pr = DynamicViscosity * Cp / k.")]
        [NativeKey("constant/thermophysicalProperties", "mixture.transport.Pr")]
        public float CustomThermalConductivityWmK { get; set; } = 0.598f;

        /// <summary>Specific heat capacity in J/(kg·K) for <c>FluidPreset = Custom</c>.</summary>
        [Setting(SettingKind.Native, "FluidPreset Custom only.")]
        [NativeKey("constant/thermophysicalProperties", "mixture.thermodynamics.Cp")]
        public float CustomSpecificHeatJkgK { get; set; } = 4182f;

        /// <summary>Molar mass in kg/kmol for <c>FluidPreset = Custom</c>.</summary>
        [Setting(SettingKind.Native, "FluidPreset Custom only.")]
        [NativeKey("constant/thermophysicalProperties", "mixture.specie.molWeight")]
        public float CustomMolarMassKgKmol { get; set; } = 18.015f;

        /// <summary>Thermal expansion coefficient in 1/K for <c>FluidPreset = Custom</c> (Boussinesq <c>beta</c>).</summary>
        [Setting(SettingKind.Native, "FluidPreset Custom with the Boussinesq equation of state only.")]
        [NativeKey("constant/thermophysicalProperties", "mixture.equationOfState.beta")]
        public float CustomThermalExpansion1PerK { get; set; } = 2.07e-4f;

        /// <summary>Deep copy.</summary>
        public OpenFoamThermalOptions Clone()
        {
            var copy = (OpenFoamThermalOptions)MemberwiseClone();
            copy.Gravity = Gravity != null ? (float[])Gravity.Clone() : new[] { 0f, 0f, -9.81f };
            copy.HeatedWallPatches = HeatedWallPatches != null ? (string[])HeatedWallPatches.Clone() : Array.Empty<string>();
            copy.AdiabaticWallPatches = AdiabaticWallPatches != null ? (string[])AdiabaticWallPatches.Clone() : Array.Empty<string>();
            return copy;
        }
    }
}
