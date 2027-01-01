/**
 * WP 7.5.2: design freedom levels (brief field `DesignFreedom`, 1..5, default 5). Form-neutral on purpose: the levels
 * describe how open the search space is, never which shape family to use. Shared by the Brief form, AGENT_BRIEF.md
 * rendering and the Pre-Flight variation check.
 */
export const DEFAULT_DESIGN_FREEDOM = 5;

export interface DesignFreedomLevel {
  level: number;
  title: string;
  /** One line for the Brief form. */
  summary: string;
  /** Guidance rendered into AGENT_BRIEF.md. */
  guidance: string;
  /** Pre-Flight warns when the measured EffectiveSpreadPct is below this value (null = no check). */
  minEffectiveSpreadPct: number | null;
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
    summary: "The generator offers several distinct concepts or families for FluidForge to compare.",
    guidance: "Expose several genuinely different concepts or form families (for example through a discrete or continuous selector) so FluidForge can compare them under the same physics."
  },
  {
    level: 4, title: "Generative / topology-open", minEffectiveSpreadPct: 8,
    summary: "Topology may change; only interfaces, keep-outs and manufacturing limits are fixed.",
    guidance: "Build a generative search space in which topology and form may change. Fix only interfaces, keep-outs and manufacturing limits." + QUALITY
  },
  {
    level: 5, title: "Maximum exploration", minEffectiveSpreadPct: 12,
    summary: "Widest geometric and topological freedom; only hard constraints restrict FluidForge.",
    guidance: "Give FluidForge the widest geometric and topological freedom you can make robust; any technically or organically suitable form family, or a combination of families, is welcome. Only hard constraints, interfaces, keep-outs and manufacturing limits may restrict the space. Write the generator so that extreme parameter combinations still produce valid, watertight, meshable geometry." + QUALITY
  }
];

/** Level definition for a stored value (null/absent or out of range -> default 5). */
export function designFreedomLevel(value: number | null | undefined): DesignFreedomLevel {
  const v = value ?? DEFAULT_DESIGN_FREEDOM;
  return DESIGN_FREEDOM_LEVELS.find(l => l.level === v) ?? DESIGN_FREEDOM_LEVELS[DEFAULT_DESIGN_FREEDOM - 1];
}
