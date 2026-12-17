using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Immutable curated engineering material specification in SI-mm / standard engineering units.
    /// <para>
    /// All values are <b>design values</b>: the minimum over build directions / parameter sets of the cited
    /// datasheet, or the specification minimum of the cited standard — never best-case typical values.
    /// <see cref="YieldStrengthMPa"/> is the design strength used for the safety factor: 0.2 % proof stress for
    /// metals; for polymers the tensile yield stress or, where the specimen breaks without yielding (FDM Z),
    /// the tensile stress at break.
    /// </para>
    /// </summary>
    public sealed record MaterialSpec(
        string Name,
        double YoungsModulusMPa,
        double PoissonsRatio,
        double DensityKgM3,
        double YieldStrengthMPa,
        string Description,
        string Condition,
        string Source)
    {
        /// <summary>Optional build-direction (Z) Young's modulus in MPa for <see cref="FemMaterialModel.OrthotropicFdm"/>.</summary>
        public double? YoungsModulusZMPa { get; init; }

        /// <summary>Optional out-of-plane (XZ / YZ) interlayer shear modulus in MPa for <see cref="FemMaterialModel.OrthotropicFdm"/>.</summary>
        public double? ShearModulusXZMPa { get; init; }

        /// <summary>Optional out-of-plane Poisson's ratio ν_xz (= ν_yz) for <see cref="FemMaterialModel.OrthotropicFdm"/>.</summary>
        public double? PoissonsRatioXZ { get; init; }

        /// <summary>Optional build-direction (Z) interlayer tensile design strength in MPa (for <c>Fem_MinInterlayerSafetyFactor</c>).</summary>
        public double? YieldStrengthZMPa { get; init; }
    }

    /// <summary>
    /// Built-in curated structural material library for additive and machined engineering materials.
    /// Process-dependent materials are split by condition (e.g. LPBF as-built vs. stress relieved, FDM XY vs. Z),
    /// because the difference is larger than any discretization error FluidForge verifies against.
    /// The isotropic solid model does not represent FDM anisotropy; choose the <c>_Z</c> entry when the
    /// critical stress crosses layer interfaces.
    /// </summary>
    public static class MaterialLibrary
    {
        private const string UltimakerPla = "Ultimaker PLA Technical Data Sheet v2.00 (2022-04-20), ASTM D3039, 100 % infill, 0.15 mm layers; nu: typical literature value (not in TDS)";
        private const string UltimakerCpe = "Ultimaker CPE Technical Data Sheet v2.00 (2022-04-20), ASTM D3039, 100 % infill, 0.15 mm layers; nu: typical literature value (not in TDS)";
        private const string EosPa2200 = "EOS PA 2200 Balance material data sheet (ISO 527): E 1650 MPa X/Y/Z, tensile strength 48 MPa X/Y and 42 MPa Z, density 930 kg/m3 (laser-sintered); nu: typical literature value";
        private const string ColibriumAlSi10Mg = "Colibrium Additive X Line 2000R Al-Si10-Mg material data sheet Rev A (2024-11-12), ASTM E8, min over H/V and 40/60 um parameter sets; rho/nu: typical AlSi10Mg values (not in sheet)";
        private const string Astm316LWrought = "ASTM A240/A240M, UNS S31603 annealed: minimum 0.2 % yield 170 MPa; E/nu/rho: typical handbook values for 316L";
        private const string Eos316L = "EOS StainlessSteel 316L material data sheet (EOS M 290, as manufactured, ISO 6892-1): lowest listed Rp0.2 = 450 MPa (vertical, 40/80 um), density >= 7.97 g/cm3; E not in sheet -> wrought handbook value";
        private const string AstmTi64Wrought = "ASTM B348 Grade 5 (Ti-6Al-4V bar, annealed): minimum 0.2 % yield 828 MPa; E/nu/rho: typical handbook values (ASM)";
        private const string AstmTi64Pbf = "ASTM F2924 (Ti-6Al-4V powder bed fusion, heat-treated): minimum 0.2 % yield 825 MPa; E: conservative lower typical LPBF value 110 GPa";

        private static readonly IReadOnlyList<MaterialSpec> Catalog = new MaterialSpec[]
        {
            new("PLA_FDM_XY", 3250.0, 0.36, 1240.0, 52.5, "PLA, FDM, loaded in the build plane (XY flat)", "FDM XY", UltimakerPla)
            {
                YoungsModulusZMPa = 3071.0,
                ShearModulusXZMPa = 1000.0,
                PoissonsRatioXZ = 0.36,
                YieldStrengthZMPa = 33.1
            },
            new("PLA_FDM_Z", 3071.0, 0.36, 1240.0, 33.1, "PLA, FDM, loaded across layers (Z, no yield: stress at break)", "FDM Z", UltimakerPla)
            {
                YoungsModulusZMPa = 3071.0,
                ShearModulusXZMPa = 1000.0,
                PoissonsRatioXZ = 0.36,
                YieldStrengthZMPa = 33.1
            },
            new("CPE_FDM_XY", 1863.0, 0.38, 1270.0, 45.3, "Co-polyester (PETG-type, Ultimaker CPE), FDM, build plane (XY flat)", "FDM XY", UltimakerCpe)
            {
                YoungsModulusZMPa = 1632.0,
                ShearModulusXZMPa = 550.0,
                PoissonsRatioXZ = 0.38,
                YieldStrengthZMPa = 18.4
            },
            new("CPE_FDM_Z", 1632.0, 0.38, 1270.0, 18.4, "Co-polyester (PETG-type, Ultimaker CPE), FDM, across layers (Z, no yield: stress at break)", "FDM Z", UltimakerCpe)
            {
                YoungsModulusZMPa = 1632.0,
                ShearModulusXZMPa = 550.0,
                PoissonsRatioXZ = 0.38,
                YieldStrengthZMPa = 18.4
            },
            new("PA12_SLS", 1650.0, 0.40, 930.0, 42.0, "Polyamide 12 (SLS, EOS PA 2200), design strength = Z value", "SLS as-sintered (min over X/Y/Z)", EosPa2200),
            new("AlSi10Mg_LPBF_AsBuilt", 68000.0, 0.33, 2670.0, 205.0, "AlSi10Mg, laser powder bed fusion, as-built", "LPBF as-built", ColibriumAlSi10Mg),
            new("AlSi10Mg_LPBF_StressRelieved", 66000.0, 0.33, 2670.0, 165.0, "AlSi10Mg, LPBF, stress relieved SR1 (295 C / 2 h)", "LPBF stress relieved (SR1)", ColibriumAlSi10Mg),
            new("Steel_316L_Wrought", 193000.0, 0.30, 8000.0, 170.0, "Austenitic stainless steel 316L, wrought, annealed", "Wrought annealed", Astm316LWrought),
            new("Steel_316L_LPBF", 193000.0, 0.30, 7970.0, 450.0, "Austenitic stainless steel 316L, LPBF, as manufactured", "LPBF as-built", Eos316L),
            new("Ti6Al4V_Wrought", 113800.0, 0.342, 4430.0, 828.0, "Titanium Grade 5 (Ti-6Al-4V), wrought, annealed", "Wrought annealed", AstmTi64Wrought),
            new("Ti6Al4V_LPBF", 110000.0, 0.34, 4430.0, 825.0, "Titanium Grade 5 (Ti-6Al-4V), LPBF, heat-treated", "LPBF heat-treated", AstmTi64Pbf)
        };

        /// <summary>
        /// Former, condition-less names. They still resolve (with a one-time <c>[CONFIG]</c> warning) to the
        /// <b>conservative</b> entry (lowest design strength) so old projects keep running without overstating strength.
        /// </summary>
        private static readonly Dictionary<string, string> LegacyAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["PLA"] = "PLA_FDM_Z",
            ["PETG"] = "CPE_FDM_Z",
            ["AlSi10Mg"] = "AlSi10Mg_LPBF_StressRelieved",
            ["Steel_316L"] = "Steel_316L_Wrought",
            ["Ti6Al4V"] = "Ti6Al4V_LPBF"
        };

        private static readonly ConcurrentDictionary<string, bool> ReportedAliases = new(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, MaterialSpec> ByName =
            Catalog.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<MaterialSpec> All => Catalog;

        public static IReadOnlyCollection<string> Names => Catalog.Select(m => m.Name).ToArray();

        public static IReadOnlyDictionary<string, string> Aliases => LegacyAliases;

        public static bool TryGet(string? name, out MaterialSpec? spec)
        {
            spec = null;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string trimmed = name.Trim();
            if (ByName.TryGetValue(trimmed, out spec))
                return true;

            if (LegacyAliases.TryGetValue(trimmed, out string? canonical) && ByName.TryGetValue(canonical, out spec))
            {
                if (ReportedAliases.TryAdd(trimmed, true))
                {
                    Console.WriteLine(
                        $"{OutputConventions.ConfigTag} [WARNING] Material preset '{trimmed}' has no process condition; using the conservative "
                        + $"entry '{canonical}' ({spec!.Condition}, design strength {spec.YieldStrengthMPa:G4} MPa). "
                        + $"Name the condition explicitly, e.g. {string.Join(" / ", Catalog.Where(m => m.Name.StartsWith(trimmed.Split('_')[0], StringComparison.OrdinalIgnoreCase)).Select(m => m.Name))}.");
                }
                return true;
            }

            return false;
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
