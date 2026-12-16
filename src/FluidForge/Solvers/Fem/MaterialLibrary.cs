using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Immutable curated engineering material specification in SI-mm / standard engineering units.
    /// </summary>
    public sealed record MaterialSpec(
        string Name,
        double YoungsModulusMPa,
        double PoissonsRatio,
        double DensityKgM3,
        double YieldStrengthMPa,
        string Description);

    /// <summary>
    /// Built-in curated structural material library for additive and machined engineering materials.
    /// </summary>
    public static class MaterialLibrary
    {
        private static readonly IReadOnlyList<MaterialSpec> Catalog = new MaterialSpec[]
        {
            new("PLA",        3500.0,   0.36, 1240.0,  50.0, "Polylactic acid (FDM polymer)"),
            new("PETG",       2100.0,   0.38, 1270.0,  45.0, "Polyethylene terephthalate glycol (FDM polymer)"),
            new("PA12_SLS",   1700.0,   0.40, 1010.0,  48.0, "Polyamide 12 (SLS laser-sintered nylon)"),
            new("AlSi10Mg",   70000.0,  0.33, 2670.0, 240.0, "Aluminum-Silicon-Magnesium alloy (LPBF / cast)"),
            new("Steel_316L", 193000.0, 0.30, 7990.0, 290.0, "Austenitic stainless steel 316L"),
            new("Ti6Al4V",    114000.0, 0.34, 4430.0, 880.0, "Titanium Grade 5 alloy (Ti-6Al-4V)")
        };

        private static readonly Dictionary<string, MaterialSpec> ByName =
            Catalog.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<MaterialSpec> All => Catalog;

        public static IReadOnlyCollection<string> Names => Catalog.Select(m => m.Name).ToArray();

        public static bool TryGet(string? name, out MaterialSpec? spec)
        {
            spec = null;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            return ByName.TryGetValue(name.Trim(), out spec);
        }

        public static MaterialSpec Get(string name)
        {
            if (TryGet(name, out MaterialSpec? spec))
                return spec!;

            throw new KeyNotFoundException(
                $"Unknown material '{name}'. Available materials: {string.Join(", ", Names)}.");
        }
    }
}
