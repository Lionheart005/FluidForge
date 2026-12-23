using System;
using System.Collections.Generic;

namespace FluidForge.Solvers.Common
{
    /// <summary>
    /// Constant thermophysical properties for a single-phase coolant/gas used by OpenFOAM thermal solvers
    /// (<c>buoyantSimpleFoam</c>, <c>chtMultiRegionSimpleFoam</c>). Shared under <c>Solvers.Common</c> so
    /// <c>Solvers.OpenFoam</c> and <c>Solvers.Fem</c> remain mutually decoupled.
    /// </summary>
    public sealed record FluidThermalProperties(
        string Name,
        double DensityKgM3,
        double DynamicViscosityPaS,
        double ThermalConductivityWmK,
        double SpecificHeatJkgK,
        double MolarMassKgKmol,
        double ThermalExpansion1PerK,
        double ReferenceTemperatureK,
        string DefaultEquationOfState,
        string Source)
    {
        /// <summary>Prandtl number Pr = μ · cp / k.</summary>
        public double PrandtlNumber => DynamicViscosityPaS * SpecificHeatJkgK / ThermalConductivityWmK;

        /// <summary>Kinematic viscosity ν = μ / ρ [m²/s].</summary>
        public double KinematicViscosityM2S => DynamicViscosityPaS / DensityKgM3;

        /// <summary>Thermal diffusivity α = k / (ρ · cp) [m²/s].</summary>
        public double ThermalDiffusivityM2S => ThermalConductivityWmK / (DensityKgM3 * SpecificHeatJkgK);
    }

    /// <summary>
    /// Constant thermal properties for a solid heat-exchanger / structural alloy used by conjugate heat transfer (CHT).
    /// </summary>
    public sealed record SolidThermalProperties(
        string Name,
        double DensityKgM3,
        double ThermalConductivityWmK,
        double SpecificHeatJkgK,
        string Source)
    {
        /// <summary>Thermal diffusivity α = k / (ρ · cp) [m²/s].</summary>
        public double ThermalDiffusivityM2S => ThermalConductivityWmK / (DensityKgM3 * SpecificHeatJkgK);
    }

    /// <summary>
    /// Curated, literature-sourced fluid and solid thermal property presets shared across thermal solvers.
    /// </summary>
    public static class ThermalMaterials
    {
        public static readonly FluidThermalProperties Air20C = new(
            "Air_20C",
            DensityKgM3: 1.204,
            DynamicViscosityPaS: 1.825e-5,
            ThermalConductivityWmK: 0.02514,
            SpecificHeatJkgK: 1007.0,
            MolarMassKgKmol: 28.96,
            ThermalExpansion1PerK: 1.0 / 293.15,
            ReferenceTemperatureK: 293.15,
            DefaultEquationOfState: "perfectGas",
            Source: "Incropera et al. / Cengel & Ghajar, dry air at 20 °C, 1 atm");

        public static readonly FluidThermalProperties Air5C = new(
            "Air_5C",
            DensityKgM3: 1.269,
            DynamicViscosityPaS: 1.745e-5,
            ThermalConductivityWmK: 0.02454,
            SpecificHeatJkgK: 1005.7,
            MolarMassKgKmol: 28.96,
            ThermalExpansion1PerK: 1.0 / 278.15,
            ReferenceTemperatureK: 278.15,
            DefaultEquationOfState: "perfectGas",
            Source: "NIST / Incropera et al., dry air at 5 °C (278.15 K), 1 atm");

        public static readonly FluidThermalProperties Water20C = new(
            "Water_20C",
            DensityKgM3: 998.2,
            DynamicViscosityPaS: 1.002e-3,
            ThermalConductivityWmK: 0.598,
            SpecificHeatJkgK: 4182.0,
            MolarMassKgKmol: 18.015,
            ThermalExpansion1PerK: 2.07e-4,
            ReferenceTemperatureK: 293.15,
            DefaultEquationOfState: "rhoConst",
            Source: "NIST / Incropera et al., liquid water at 20 °C, 1 atm");

        public static readonly FluidThermalProperties WaterGlycol5050 = new(
            "WaterGlycol_50_50",
            DensityKgM3: 1072.0,
            DynamicViscosityPaS: 3.4e-3,
            ThermalConductivityWmK: 0.39,
            SpecificHeatJkgK: 3350.0,
            MolarMassKgKmol: 30.0,
            ThermalExpansion1PerK: 4.5e-4,
            ReferenceTemperatureK: 293.15,
            DefaultEquationOfState: "rhoConst",
            Source: "ASHRAE Handbook — Fundamentals, 50/50 vol. ethylene glycol–water at 20 °C");

        public static readonly FluidThermalProperties OilIso32 = new(
            "Oil_ISO32",
            DensityKgM3: 857.0,
            DynamicViscosityPaS: 0.068,
            ThermalConductivityWmK: 0.138,
            SpecificHeatJkgK: 1920.0,
            MolarMassKgKmol: 400.0,
            ThermalExpansion1PerK: 7.0e-4,
            ReferenceTemperatureK: 293.15,
            DefaultEquationOfState: "rhoConst",
            Source: "Typical mineral hydraulic oil ISO VG 32 at 20 °C (reference engineering values)");

        public static readonly SolidThermalProperties AlSi10Mg = new(
            "AlSi10Mg",
            DensityKgM3: 2670.0,
            ThermalConductivityWmK: 130.0,
            SpecificHeatJkgK: 910.0,
            Source: "EOS / Renishaw LPBF AlSi10Mg datasheet (typical as-built/stress-relieved)");

        public static readonly SolidThermalProperties PA12 = new(
            "PA12",
            DensityKgM3: 930.0,
            ThermalConductivityWmK: 0.23,
            SpecificHeatJkgK: 1700.0,
            Source: "EOS PA 2200 (sintered density 930 kg/m³) / typical bulk PA12 thermal values (~20 °C, k ≈ 0.21–0.25 W/m·K, cp ≈ 1600–1800 J/kg·K); steady CHT uses k only");

        public static readonly SolidThermalProperties CuCrZr = new(
            "CuCrZr",
            DensityKgM3: 8900.0,
            ThermalConductivityWmK: 320.0,
            SpecificHeatJkgK: 385.0,
            Source: "EOS CuCrZr / EN CW106C typical aged conductivity");

        public static readonly SolidThermalProperties Steel316L = new(
            "Steel_316L",
            DensityKgM3: 7990.0,
            ThermalConductivityWmK: 15.0,
            SpecificHeatJkgK: 500.0,
            Source: "ASM Handbook, austenitic stainless steel 316L at ~20–100 °C");

        public static readonly SolidThermalProperties Ti6Al4V = new(
            "Ti6Al4V",
            DensityKgM3: 4430.0,
            ThermalConductivityWmK: 6.7,
            SpecificHeatJkgK: 526.0,
            Source: "ASM / MMPDS Ti-6Al-4V typical room-temperature conductivity");

        public static readonly SolidThermalProperties GraphitePolymer = new(
            "GraphitePolymer",
            DensityKgM3: 1450.0,
            ThermalConductivityWmK: 12.0,
            SpecificHeatJkgK: 1100.0,
            Source: "Typical thermally conductive graphite-filled polymer composite (in-plane/isotropic nominal)");

        public static readonly IReadOnlyDictionary<string, FluidThermalProperties> Fluids =
            new Dictionary<string, FluidThermalProperties>(StringComparer.OrdinalIgnoreCase)
            {
                [Air20C.Name] = Air20C,
                [Air5C.Name] = Air5C,
                [Water20C.Name] = Water20C,
                [WaterGlycol5050.Name] = WaterGlycol5050,
                [OilIso32.Name] = OilIso32
            };

        public static readonly IReadOnlyDictionary<string, SolidThermalProperties> Solids =
            new Dictionary<string, SolidThermalProperties>(StringComparer.OrdinalIgnoreCase)
            {
                [AlSi10Mg.Name] = AlSi10Mg,
                [PA12.Name] = PA12,
                [CuCrZr.Name] = CuCrZr,
                [Steel316L.Name] = Steel316L,
                [Ti6Al4V.Name] = Ti6Al4V,
                [GraphitePolymer.Name] = GraphitePolymer
            };

        public static FluidThermalProperties GetFluid(string name)
        {
            if (Fluids.TryGetValue(name, out FluidThermalProperties? f)) return f;
            throw new ArgumentException(
                $"Unknown fluid thermal preset '{name}'. Available: {string.Join(", ", Fluids.Keys)}.",
                nameof(name));
        }

        public static SolidThermalProperties GetSolid(string name)
        {
            if (Solids.TryGetValue(name, out SolidThermalProperties? s)) return s;
            throw new ArgumentException(
                $"Unknown solid thermal preset '{name}'. Available: {string.Join(", ", Solids.Keys)}.",
                nameof(name));
        }
    }
}
