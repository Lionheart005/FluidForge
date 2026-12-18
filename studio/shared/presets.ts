/**
 * Preset accuracy tiers (renamed 2026-12-18 so the name says how fine a tier is). Former names still appear in older
 * project files and results; FluidForge resolves them to the renamed presets (SimulationPresets.FormerAccuracyNames).
 */
export const TIERS = ["FastAndDirty", "Medium", "StandardFine"] as const;
export const FORMER_TIERS: Record<string, string> = { FastConcept: "FastAndDirty", Standard: "Medium", StandardRans: "Medium", VerificationFine: "StandardFine" };

/** Current tier name for a current or former one. */
export const canonicalTier = (tier: string): string => FORMER_TIERS[tier] ?? tier;

/** Preset name with a former tier replaced, e.g. "Fem:StaticLinear:Standard" -> "Fem:StaticLinear:Medium". */
export function canonicalPreset(name: string): string {
  const parts = name.split(":");
  parts[parts.length - 1] = canonicalTier(parts[parts.length - 1]);
  return parts.join(":");
}

export const isProductionPreset = (name: string | null | undefined): boolean => !!name && canonicalPreset(name).endsWith(":StandardFine");
