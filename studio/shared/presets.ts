/**
 * Preset accuracy tiers (renamed 2026-12-18 so the name says how fine a tier is). Former names still appear in older
 * project files and results; FluidForge resolves them to the renamed presets (SimulationPresets.FormerAccuracyNames).
 */
export const TIERS = ["FastAndDirty", "Medium", "StandardFine"] as const;
export const FORMER_TIERS: Record<string, string> = { FastConcept: "FastAndDirty", Standard: "Medium", StandardRans: "Medium", VerificationFine: "StandardFine" };

/**
 * WP 7.5-FEM.3C: former `Domain:FlowRegime` prefixes (SimulationPresets.FormerRegimeNames). The structural FEM presets
 * cover StaticLinear, Buckling and Frequency, so `Fem:StaticLinear:*` became `Fem:Structural:*` (old names still load and
 * hash identically).
 */
export const FORMER_FAMILIES: Record<string, string> = { "Fem:StaticLinear": "Fem:Structural" };

/** Shorthands resolved by FluidForge (SimulationPresets.Shorthands), incl. the native grower step presets (TopoOpt:*). */
export const PRESET_SHORTHANDS: Record<string, string> = {
  External2D: "External2D:Turbulent:StandardFine",
  External3D: "External3D:Turbulent:StandardFine",
  Internal3D: "Internal3D:Turbulent:StandardFine",
  Fem: "Fem:Structural:StandardFine",
  Thermal: "Thermal:Convection:StandardFine",
  TopoOpt: "TopoOpt:Native:StandardFine",
  "TopoOpt:FastAndDirty": "TopoOpt:Native:FastAndDirty",
  "TopoOpt:Medium": "TopoOpt:Native:Medium",
  "TopoOpt:StandardFine": "TopoOpt:Native:StandardFine"
};

/** Native grower accuracy presets of a TopologyOptimize step (short names as written in workflow.json). */
export const TOPOOPT_PRESETS = ["TopoOpt:FastAndDirty", "TopoOpt:Medium", "TopoOpt:StandardFine"] as const;

/** Current tier name for a current or former one. */
export const canonicalTier = (tier: string): string => FORMER_TIERS[tier] ?? tier;

const lookup = (map: Record<string, string>, key: string): string | undefined =>
  Object.entries(map).find(([k]) => k.toLowerCase() === key.toLowerCase())?.[1];

/**
 * Canonical preset name: shorthand expanded, former tier and former family replaced, e.g.
 * "Fem:StaticLinear:Standard" -> "Fem:Structural:Medium", "TopoOpt:Medium" -> "TopoOpt:Native:Medium", "Fem" -> "Fem:Structural:StandardFine".
 */
export function canonicalPreset(name: string): string {
  const trimmed = name.trim();
  const parts = (lookup(PRESET_SHORTHANDS, trimmed) ?? trimmed).split(":");
  parts[parts.length - 1] = canonicalTier(parts[parts.length - 1]);
  if (parts.length === 3) {
    const family = lookup(FORMER_FAMILIES, `${parts[0]}:${parts[1]}`);
    if (family) parts.splice(0, 2, ...family.split(":"));
  }
  return parts.join(":");
}

/** True when both names resolve to the same preset (case-insensitive, aliases and former names included). */
export const samePreset = (a: string, b: string): boolean => canonicalPreset(a).toLowerCase() === canonicalPreset(b).toLowerCase();

/** True for a former name kept only for compatibility (e.g. "Fem:StaticLinear:Medium"); the catalog lists current names. */
export const isFormerPresetName = (name: string): boolean => canonicalPreset(name) !== name.trim();

export const isProductionPreset = (name: string | null | undefined): boolean => !!name && canonicalPreset(name).endsWith(":StandardFine");
