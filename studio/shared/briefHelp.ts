/**
 * WP 7.5.4: plain-language labels and `i` help texts of the Brief form (and "New project"), maintained in one place.
 * Labels only change what the engineer reads: the stored JSON values (PhysicsIntent, Constraint Kind,
 * SpecChangePolicy, ...) stay exactly as before. Every help text has 2-4 short sentences: what the setting controls,
 * the practical trade-off, and how FluidForge or the agent uses it.
 */
import { DESIGN_FREEDOM_LEVELS, designFreedomLevel } from "./designFreedom";
import { canonicalPreset, canonicalTier } from "./presets";

export interface HelpEntry { title: string; text: string }

// ---------------------------------------------------------------------------------------------------- labels

/** Human-readable labels of the stored `PhysicsIntent` values. */
export const INTENT_LABELS: Record<string, string> = {
  InternalCfd: "Internal fluid flow (3D CFD)",
  External3D: "External flow (3D CFD)",
  Vascular3D: "Branched organic channels (Vascular 3D)",
  StructuralFem: "Structural mechanics (FEM)",
  CoupledCfdFem: "Coupled flow + structural (CFD -> FEM)",
  CfdSolidSimpFem: "Flow + solid housing + topology optimization",
  Planar2D: "2D profile / cross-section (External 2D)"
};
export const intentLabel = (value: string): string => INTENT_LABELS[value] ?? value;

export const INTENT_HELP: Record<string, string> = {
  InternalCfd: "Fluid flows through the part (pipes, manifolds, nozzles). FluidForge meshes the fluid volume and solves it with OpenFOAM.",
  External3D: "Fluid flows around the part (hulls, fins, housings). FluidForge places the body in a virtual wind or water tunnel and solves it with SU2.",
  Vascular3D: "Organic branched channel networks (distributors, cooling channels) built by the vascular kernel and solved with OpenFOAM.",
  StructuralFem: "Load-bearing part without flow (brackets, mounts). FluidForge meshes the solid and solves it with CalculiX; no CFD stage.",
  CoupledCfdFem: "Flow results (pressures, forces) become the structural load case: a CFD stage followed by a CalculiX stage in workflow.json.",
  CfdSolidSimpFem: "Flow channels inside a solid housing whose material is distributed by topology optimization, then validated with FEM.",
  Planar2D: "2D profile or cross-section (airfoils, blade sections). Fast to evaluate; results describe the section, not the 3D part."
};

/** Labels of the stored constraint kinds (`AtMost` / `AtLeast`). */
export const CONSTRAINT_KIND_LABELS: Record<"AtMost" | "AtLeast", string> = {
  AtMost: "Upper limit (<=)",
  AtLeast: "Lower limit (>=)"
};

/** Options of the stored `SpecChangePolicy`. */
export const SPEC_CHANGE_POLICY_OPTIONS: { value: "Autonomous" | "ApprovalRequired"; label: string; help: string }[] = [
  { value: "Autonomous", label: "Agent may change the specification (logged, you review the change cards)",
    help: "Changes take effect immediately; each one is versioned and shown to you as a change card." },
  { value: "ApprovalRequired", label: "Your approval required (the runner pauses until you decide)",
    help: "The runner pauses after a specification change until you approve or reject it." }
];

/** `local` is the workstation; any other value is an SSH alias / server name known to scripts/sim.ps1. */
export const LOCAL_TARGET = "local";

// ---------------------------------------------------------------------------------------------------- field help

export type BriefHelpKey =
  | "ProblemStatement" | "Interfaces" | "KeepOuts" | "ManufacturingMethod" | "PhysicsIntent" | "DesignFreedom"
  | "Attachments" | "Presets" | "PresetSimulation" | "PresetFem" | "PresetMaterial" | "PresetOptimizer" | "AllowedDeviations"
  | "Objectives" | "Constraints" | "ConstraintKind" | "MaxIterations" | "VariantsPerIteration" | "ServerTarget"
  | "MaxWallTimeHours" | "MaxRamGb" | "MaxDiskUsageGb" | "Baseline" | "MinSignificantImprovement" | "SpecChangePolicy"
  | "Notes" | "Printer" | "PrinterPreset" | "PrinterProcess" | "NozzleDiameterMm" | "LineWidthMm" | "MinThicknessMm"
  | "BuildVolumeMm" | "BuildDirection" | "ProjectName" | "Template";

export const BRIEF_HELP: Record<BriefHelpKey, HelpEntry> = {
  ProblemStatement: { title: "Engineering problem statement",
    text: "Describe what the part must do, in your own words: function, operating conditions, what counts as better. The agent reads this first and builds the search space from it. Concrete numbers (flow rates, loads, sizes) save guesswork." },
  Interfaces: { title: "Interfaces",
    text: "Fixed connections to the outside world: ports, flanges, bolt patterns, mounting faces. They stay fixed in every variant, so FluidForge only varies the rest of the part." },
  KeepOuts: { title: "Keep-outs",
    text: "Regions the part must never occupy (other components, tool access, cable routes). The agent builds them into the generator as hard exclusions, which narrows the design space." },
  ManufacturingMethod: { title: "Manufacturing method",
    text: "Free text for how the part is made (e.g. machined, cast, printed). The agent turns it into wall-thickness and overhang limits. For a concrete printer use the optional printer section below instead of describing it here." },
  PhysicsIntent: { title: "Workflow intent",
    text: "Which physics FluidForge simulates: flow, structure, or both. It selects the project template and the tested presets the agent starts from. The stored value is a code name; only the label is translated here." },
  DesignFreedom: { title: "Design freedom (1-5)",
    text: "How open the search space is. Low levels only size or shape a fixed concept (fast, predictable); level 4 (default) opens broad topology-free exploration with robust geometry; level 5 goes wild with unconventional, aggressive ranges where many variants may fail and are filtered by FluidForge's gates. The agent builds the generator for this level and Pre-Flight checks the measured variation against it." },
  Attachments: { title: "Attachments",
    text: "Documents, drawings and images the agent must read. Mark an attachment as binding when it states requirements. Files stay local: never in git, never copied to a server." },
  Presets: { title: "Tested presets",
    text: "Pre-verified solver settings the agent must use. Each preset fixes mesh, numerics and quality gates so results are comparable. Any deviation is shown to you; only the ones listed below count as approved." },
  PresetSimulation: { title: "Simulation (CFD) preset",
    text: "Flow solver settings: domain, turbulence model and accuracy tier. StandardFine is the production default; FastAndDirty and Medium give exploration-grade results only. Leave empty for structural-only projects." },
  PresetFem: { title: "FEM preset",
    text: "Structural solver settings for CalculiX: mesh density, element order and gates. StandardFine is the production default. Leave empty when the part carries no structural load case." },
  PresetMaterial: { title: "Material preset",
    text: "Material from the FEM material library (stiffness, density, strength). FEM stages use it for stress and mass; the printer section checks it against the printing process. Leave empty for flow-only projects." },
  PresetOptimizer: { title: "Optimizer",
    text: "The search algorithm that proposes new variants. Bayesian methods need few evaluations and suit expensive CFD/FEM runs; population methods need more evaluations but explore multi-objective trade-offs broadly." },
  AllowedDeviations: { title: "Allowed deviations",
    text: "Preset settings the agent may override, with your reason. Every other override is flagged as unapproved in Pre-Flight and Results. Leave the value empty to allow any value for that key." },
  Objectives: { title: "Objectives",
    text: "What FluidForge optimizes (e.g. minimize pressure drop or mass). Several objectives produce a trade-off front; weights only matter for the single ranking. These become the reference specification at sign-off." },
  Constraints: { title: "Hard constraints",
    text: "Limits every accepted design must meet (e.g. stress <= 160 MPa). Variants that violate them are infeasible, however good their objectives. Relaxing a constraint later is shown as a red change card." },
  ConstraintKind: { title: "Limit type",
    text: "Upper limit: the value must stay at or below the limit (stress, mass, pressure drop). Lower limit: it must stay at or above (stiffness, safety factor, flow rate)." },
  MaxIterations: { title: "Max iterations",
    text: "Number of optimizer rounds. More rounds find better designs but cost proportionally more compute time. The agent may size it within the total time budget." },
  VariantsPerIteration: { title: "Variants per iteration",
    text: "Designs evaluated per round (often in parallel). Larger batches explore more broadly per round; smaller batches let the optimizer learn more often." },
  ServerTarget: { title: "Target machine",
    text: "Where the runs are meant to execute: this workstation or a server reached by its SSH alias (scripts/sim.ps1). The agent sizes core counts and budgets for that machine. Runs are still started only by you." },
  MaxWallTimeHours: { title: "Total time",
    text: "Total wall time for the whole optimization, cumulative across resumes. The agent splits it across stages, iterations and solver timeouts. FluidForge stops hard but resumably when it is exceeded. Empty = unlimited." },
  MaxRamGb: { title: "Max RAM",
    text: "RAM ceiling for FluidForge and its solver processes. The agent picks mesh sizes and parallelism to fit; FluidForge stops the run cleanly instead of freezing the machine. Empty = unlimited." },
  MaxDiskUsageGb: { title: "Max disk",
    text: "Disk ceiling for the project's results folder. The agent chooses how many heavy artifacts to keep; FluidForge stops before writing more when it is exceeded. Empty = unlimited." },
  Baseline: { title: "Baseline (run 0)",
    text: "The reference design every result is compared with. Nominal uses the start parameters of project.json; a reference design uses the parameters you enter. Without a baseline, improvements cannot be judged." },
  MinSignificantImprovement: { title: "Minimum significant improvement",
    text: "Smallest relative gain over the baseline that counts as a real improvement (e.g. 3 %). Smaller gains are reported as 'no significant improvement', which protects against over-reading solver noise." },
  SpecChangePolicy: { title: "Specification change policy",
    text: "Who decides when the agent wants to change objectives, constraints, presets or load cases. Either way every change is versioned and needs a logbook entry with a reason." },
  Notes: { title: "Notes for the agent",
    text: "Anything else the agent should know: preferences, earlier experience, what to try first. Notes guide the agent but are not part of the signed-off specification." },
  Printer: { title: "Printer (optional)",
    text: "Only for parts meant for a concrete printer; leave it closed for printer-independent designs. The values are copied into the brief, so later preset changes never alter this project. The agent passes process, line width, minimum thickness and build direction to the topology step." },
  PrinterPreset: { title: "Printer preset",
    text: "Fills the fields below from a catalog printer or one of your saved printers. The values are copied; editing them afterwards only changes this brief. Your own printers are stored locally in the Control Room state folder, never in git." },
  PrinterProcess: { title: "Printing process",
    text: "FDM (filament extrusion) or metal LPBF (laser powder bed fusion). It sets the bridge-length and minimum-thickness rules the topology grower applies. It is checked against the material preset for plausibility." },
  NozzleDiameterMm: { title: "Nozzle diameter",
    text: "FDM nozzle bore in mm. Together with the line width it determines the thinnest member that prints reliably. Larger nozzles print faster but need thicker members." },
  LineWidthMm: { title: "Line width",
    text: "Width of one extruded line (FDM) or melt track (LPBF) in mm. The minimum member size is derived from it, typically two lines. Passed to the topology step of workflow.json." },
  MinThicknessMm: { title: "Min. thickness override",
    text: "Optional: overrides the minimum wall/member thickness derived from process and line width. Use it for your own proven limit, also without a printer. Thinner members save mass but risk failed prints." },
  BuildVolumeMm: { title: "Build volume",
    text: "Usable print bed / build space X x Y x Z in mm. Information for the agent and a yellow Pre-Flight notice when the part is larger; never a hard limit. Larger parts can be split (see the rules in AGENT_BRIEF.md)." },
  BuildDirection: { title: "Build direction",
    text: "Axis along which layers stack (default +Z). Overhang and anisotropy rules follow it, so it is passed on to the grower and the FEM material orientation. Change it only if the part will be printed lying on another face." },
  ProjectName: { title: "Project name",
    text: "Folder, class and namespace name of the new project. It must be a valid C# identifier: a letter first, then letters, digits or underscores. The project stays local (gitignored)." },
  Template: { title: "Template",
    text: "The starting project copied for you: geometry kernel, solver chain and tested preset. It is chosen from the workflow intent; you may pick another. The template itself is never changed." }
};

/** Help text of one design freedom level (from shared/designFreedom.ts, so the wording never drifts). */
export function designFreedomHelp(level: number | null | undefined): HelpEntry {
  const l = designFreedomLevel(level);
  return { title: `Level ${l.level}: ${l.title}`, text: `${l.summary} ${l.guidance}` };
}

export const DESIGN_FREEDOM_HELP: Record<number, HelpEntry> = Object.fromEntries(DESIGN_FREEDOM_LEVELS.map(l => [l.level, designFreedomHelp(l.level)]));

// ---------------------------------------------------------------------------------------------------- preset help

/** Domain + physics part of a curated preset name ("Internal3D:Turbulent"). */
export const PRESET_FAMILY_HELP: Record<string, string> = {
  "External2D:Turbulent": "2D external flow around a profile (Gmsh 2D mesh, SU2 RANS). Very fast; results describe a section per unit span.",
  "External3D:Turbulent": "3D external flow around a body in a virtual tunnel (Gmsh 3D mesh with boundary layers, SU2 RANS).",
  "Internal3D:Turbulent": "3D internal flow through the part (snappyHexMesh, OpenFOAM RANS): pressure drop, flow split, velocities.",
  "Fem:Structural": "Structural analysis (Gmsh tetrahedra, CalculiX): linear static, buckling or natural frequencies; stresses, displacements, mass and compliance. Former name Fem:StaticLinear still loads.",
  "TopoOpt:Native": "Native C# topology grower (TopologyOptimize step): accuracy only (voxels per minimum member, solver tolerances, iteration cap); member size and bridges come from the printer.",
  "Thermal:Convection": "Fluid flow with heat transport (buoyant OpenFOAM): heat removal by natural or forced convection.",
  "Thermal:CHT": "Conjugate heat transfer: turbulent fluid and solid conduction solved together (OpenFOAM multi-region).",
  "Thermal:CHTLaminar": "Conjugate heat transfer for laminar flow: fluid and solid conduction solved together (OpenFOAM multi-region)."
};

export const TIER_HELP: Record<string, string> = {
  FastAndDirty: "FastAndDirty: coarse mesh for quick concept screening; results are exploration-grade only.",
  Medium: "Medium: moderate mesh for trends and parameter studies; results are exploration-grade only.",
  StandardFine: "StandardFine: verified production mesh and gates; the default for results you want to rely on."
};

export const MATERIAL_HELP: Record<string, string> = {
  PLA_FDM_XY: "PLA printed by FDM, loaded in the layer plane (XY). Stiff and easy to print, but brittle and soft above about 55 C.",
  PLA_FDM_Z: "PLA printed by FDM, loaded across the layers (Z): the weaker, conservative direction because layer bonds limit strength.",
  CPE_FDM_XY: "CPE/PETG printed by FDM, loaded in the layer plane (XY). Tougher and more heat-resistant than PLA.",
  CPE_FDM_Z: "CPE/PETG printed by FDM, loaded across the layers (Z): the conservative direction for layer-bond failure.",
  PA12_SLS: "Nylon PA12 by selective laser sintering: nearly isotropic, tough, no support structures needed.",
  AlSi10Mg_LPBF_AsBuilt: "Aluminium AlSi10Mg by metal LPBF, as built: high strength but residual stresses and lower ductility.",
  AlSi10Mg_LPBF_StressRelieved: "Aluminium AlSi10Mg by metal LPBF after stress relief: the usual condition for functional printed aluminium parts.",
  Steel_316L_Wrought: "Stainless steel 316L, conventionally wrought (machined from stock): reference properties, not printed.",
  Steel_316L_LPBF: "Stainless steel 316L by metal LPBF: corrosion-resistant, ductile, heavier than aluminium.",
  Ti6Al4V_Wrought: "Titanium Ti6Al4V, conventionally wrought: very high strength-to-weight, reference properties, not printed.",
  Ti6Al4V_LPBF: "Titanium Ti6Al4V by metal LPBF: very high strength-to-weight for lightweight load-bearing parts."
};

export const OPTIMIZER_HELP: Record<string, string> = {
  Bayes: "Built-in Bayesian optimization: learns a surrogate of the design space and needs few evaluations. Good default for expensive CFD/FEM runs.",
  BoTorch: "Bayesian optimization via BoTorch (Python): strong multi-objective and constrained acquisition (e.g. qNEHVI). Needs the Python environment.",
  Pymoo: "Evolutionary multi-objective search via pymoo (Python): explores wide trade-off fronts but needs many evaluations.",
  IdwBaseline: "Simple inverse-distance-weighting surrogate: a transparent baseline to compare smarter optimizers against.",
  Rsm: "Response-surface method: fits a low-order polynomial; fast and robust for smooth, low-dimensional problems.",
  ExternalPython: "Your own optimizer script via the external Python interface. Use only when the built-in ones cannot express the problem."
};

/** Help text of a concrete preset / material / optimizer value (dynamic `i` next to the selected option). */
export function presetHelp(role: "Simulation" | "Fem" | "Material" | "Optimizer", value: string | null | undefined): HelpEntry | null {
  if (!value) return null;
  if (role === "Material") return { title: value, text: MATERIAL_HELP[value] ?? "Material from the FEM material library (src/FluidForge/Solvers/Fem/MaterialLibrary.cs)." };
  if (role === "Optimizer") return { title: value, text: OPTIMIZER_HELP[value] ?? "Optimization algorithm known to FluidForge." };
  const parts = canonicalPreset(value).split(":"); // Fem:StaticLinear:* and TopoOpt:* short names resolve to the current family
  const family = PRESET_FAMILY_HELP[parts.slice(0, 2).join(":")];
  const tier = TIER_HELP[canonicalTier(parts[parts.length - 1] ?? "")];
  if (!family && !tier) return { title: value, text: "Tested preset from schemas/simulation.schema.json." };
  return { title: value, text: [family, tier].filter(Boolean).join(" ") };
}
