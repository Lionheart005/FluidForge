/**
 * WP 7.5.2: design freedom levels (brief field `DesignFreedom`, 1..5, default 4). Form-neutral on purpose: the levels
 * describe how open the search space is, never which shape family to use. Level 4 is standard open exploration (robust,
 * watertight); level 5 pushes into wild exploration where many variants may fail and are filtered by FluidForge's gates.
 * Shared by the Brief form, AGENT_BRIEF.md rendering and the Pre-Flight variation check.
 */
export const DEFAULT_DESIGN_FREEDOM = 4;

export interface DesignFreedomLevel {
  level: number;
  title: string;
  /** One line for the Brief form. */
  summary: string;
  /** Guidance rendered into AGENT_BRIEF.md. */
  guidance: string;
  /** Pre-Flight warns when the measured EffectiveSpreadPct is below this value (null = no check). */
  minEffectiveSpreadPct: number | null;
  /** True when failing / non-watertight parameter extremes are explicitly expected and acceptable (level 5). */
  allowFailingExtremes?: boolean;
}

const QUALITY =
  " Prefer a few orthogonal, robust degrees of freedom that stay valid and watertight across their entire range over a flood of fragile parameters.";

export const DESIGN_FREEDOM_LEVELS: DesignFreedomLevel[] = [
  {
    level: 1, title: "Sizing only", minEffectiveSpreadPct: null,
    summary: "Fixed concept and topology; FluidForge only sizes dimensions and thicknesses.",
    guidance: "Keep the agreed concept and topology fixed. Expose the dimensions and member or wall thicknesses that matter physically, with bounds that span the full feasible range."
  },
  {
    level: 2, title: "Parametric shaping", minEffectiveSpreadPct: 2,
    summary: "Fixed core concept; angles, contours, cross-sections and relative positions vary.",
    guidance: "Keep the core concept fixed, but let angles, contours, cross-sections and relative positions vary freely within the hard constraints."
  },
  {
    level: 3, title: "Multi-concept parametric", minEffectiveSpreadPct: 5,
    summary: "The generator offers several distinct concepts or form families for FluidForge to compare.",
    guidance: "Expose several genuinely different concepts or form families (for example through a discrete or continuous selector) so FluidForge can compare them under the same physics."
  },
  {
    level: 4, title: "Open exploration", minEffectiveSpreadPct: 10,
    summary: "Broad geometric and topological freedom; only hard constraints restrict FluidForge, with robust watertight ranges.",
    guidance: "Give FluidForge broad geometric and topological freedom; any technically or organically suitable form family, or a combination of families, is welcome. Only hard constraints, interfaces, keep-outs and manufacturing limits may restrict the space. Write the generator so that extreme parameter combinations still produce valid, watertight, meshable geometry." + QUALITY
  },
  {
    level: 5, title: "Wild exploration", minEffectiveSpreadPct: 15, allowFailingExtremes: true,
    summary: "Radical, maximally open search space where many variants may fail (non-watertight, self-intersecting, unmeshable or infeasible).",
    guidance: "Push well beyond safe, conventional bounds: give FluidForge radical geometric and topological freedom across unconventional or combined form families, higher degrees of freedom and aggressive parameter ranges. Higher failure and abort rates are explicitly acceptable and expected — many variants and extreme combinations may self-intersect, fail watertightness or meshing, or violate constraints. Keep the nominal design valid for the smoke test and never weaken FluidForge's deterministic gates; let the gates filter invalid variants while the optimizer searches the wild space."
  }
];

/** Level definition for a stored value (null/absent or out of range -> default 4). */
export function designFreedomLevel(value: number | null | undefined): DesignFreedomLevel {
  const v = value ?? DEFAULT_DESIGN_FREEDOM;
  return DESIGN_FREEDOM_LEVELS.find(l => l.level === v) ?? DESIGN_FREEDOM_LEVELS[DEFAULT_DESIGN_FREEDOM - 1];
}
