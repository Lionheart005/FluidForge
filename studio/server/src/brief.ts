import fs from "node:fs";
import path from "node:path";
import type { AllowedDeviation, ConstraintsLock, LockCheck, PresetDiffEntry, ProjectBrief } from "../../shared/types.js";
import { templateFor } from "../../shared/templates.js";
import { samePreset } from "../../shared/presets.js";
import { designFreedomLevel, DEFAULT_DESIGN_FREEDOM } from "../../shared/designFreedom.js";
import { DEFAULT_BUILD_DIRECTION, isEmptyPrinter, materialProcessWarning, PRINTER_PROCESSES } from "../../shared/printers.js";
import { printerProblems } from "./printers.js";
import type { StudioConfig } from "./config.js";
import { canonicalJson, exists, nowUtc, readJson, readText, sha256Hex, writeJsonAtomic, writeTextAtomic } from "./fsx.js";
import { headCommit } from "./git.js";
import { attachmentChanges, attachmentProblems, mergeAttachmentMetadata, renderAttachments } from "./attachments.js";
import { controlRoomDir, HttpError, projectDir } from "./projects.js";
import { recordSignoff } from "./register.js";
import type { SchemaRegistry } from "./schemas.js";

export const BRIEF_FILE = "project_brief.json";
export const LOCK_FILE = "constraints_lock.json";
export const AGENT_BRIEF_FILE = "AGENT_BRIEF.md";

export const PHYSICS_INTENTS = ["InternalCfd", "External3D", "Vascular3D", "StructuralFem", "CoupledCfdFem", "CfdSolidSimpFem", "Planar2D"];

/** Removes null/undefined/empty-string optional values (the generated schemas type optional strings as "string"). */
export function dropEmpty<T>(value: T): T {
  if (Array.isArray(value)) return value.map(v => dropEmpty(v)) as unknown as T;
  if (value && typeof value === "object") {
    const out: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
      if (v === null || v === undefined) continue;
      out[k] = dropEmpty(v);
    }
    return out as T;
  }
  return value;
}

/**
 * An unsaved brief; `intent` (from "New project") preselects PhysicsIntent and the template's production preset(s).
 * Structural-only intents (template "Fem") get no CFD preset, only the FEM preset.
 */
export function emptyBrief(project: string, intent?: string | null): ProjectBrief {
  const physicsIntent = intent && PHYSICS_INTENTS.includes(intent) ? intent : "InternalCfd";
  const template = templateFor(physicsIntent);
  const presets: ProjectBrief["Presets"] = { Optimizer: "Bayes" };
  if (template.simulationPreset) presets.Simulation = template.simulationPreset;
  if (template.femPreset) presets.Fem = template.femPreset;
  return {
    SchemaVersion: 1,
    ProjectName: project,
    ProblemStatement: "",
    PhysicsIntent: physicsIntent,
    Presets: presets,
    AllowedDeviations: [],
    Objectives: [],
    Constraints: [],
    Budget: { MaxIterations: 10, VariantsPerIteration: 6, ServerTarget: "local" },
    Baseline: { Mode: "Nominal", Parameters: {} },
    SpecChangePolicy: "Autonomous",
    Attachments: [],
    DesignFreedom: DEFAULT_DESIGN_FREEDOM
  };
}

export function readBrief(cfg: StudioConfig, project: string): ProjectBrief | null {
  return readJson<ProjectBrief>(path.join(controlRoomDir(cfg, project), BRIEF_FILE));
}

export function readLock(cfg: StudioConfig, project: string): ConstraintsLock | null {
  return readJson<ConstraintsLock>(path.join(controlRoomDir(cfg, project), LOCK_FILE));
}

/** Writes project_brief.json and AGENT_BRIEF.md. Creates src/projects/<Name>/.control-room/ for a new project. */
export function writeBrief(cfg: StudioConfig, schemas: SchemaRegistry, project: string, input: ProjectBrief): { brief: ProjectBrief; problems: string[] } {
  projectDir(cfg, project);
  // The attachment list is owned by the upload/delete endpoints; the form may only edit kind, description and binding.
  const attachments = mergeAttachmentMetadata(readBrief(cfg, project)?.Attachments ?? [], input.Attachments);
  return persistBrief(cfg, schemas, project, { ...input, Attachments: attachments });
}

/** Validates and writes project_brief.json + AGENT_BRIEF.md (attachments taken as given). */
export function persistBrief(cfg: StudioConfig, schemas: SchemaRegistry, project: string, input: ProjectBrief): { brief: ProjectBrief; problems: string[] } {
  const brief = dropEmpty({ ...input, SchemaVersion: 1, ProjectName: project, UpdatedUtc: nowUtc() }) as ProjectBrief;
  // WP 7.5.4: an emptied printer section means "printer-independent": the key is removed, never stored as {}.
  if (isEmptyPrinter(brief.Printer)) delete brief.Printer;
  const problems = [...schemas.validate("project-brief.schema.json", brief), ...semanticProblems(brief)];
  if (problems.length > 0) return { brief, problems };
  const dir = controlRoomDir(cfg, project);
  writeJsonAtomic(path.join(dir, BRIEF_FILE), brief);
  writeTextAtomic(path.join(dir, AGENT_BRIEF_FILE), renderAgentBrief(cfg, brief));
  return { brief, problems };
}

export function semanticProblems(b: ProjectBrief): string[] {
  const p: string[] = [];
  if (!b.ProblemStatement?.trim()) p.push("ProblemStatement: describe the engineering problem");
  if (!PHYSICS_INTENTS.includes(b.PhysicsIntent)) p.push(`PhysicsIntent: must be one of ${PHYSICS_INTENTS.join(", ")}`);
  const names = new Set<string>();
  for (const o of b.Objectives) {
    if (!o.Name?.trim()) p.push("Objectives: every objective needs a name");
    if (names.has(o.Name)) p.push(`Objectives: duplicate name ${o.Name}`);
    names.add(o.Name);
    if (!(o.Weight > 0)) p.push(`Objectives.${o.Name}: weight must be > 0`);
  }
  for (const c of b.Constraints) {
    if (!c.Name?.trim()) p.push("Constraints: every constraint needs a name");
    if (!Number.isFinite(c.Limit)) p.push(`Constraints.${c.Name}: limit must be a number`);
  }
  for (const d of b.AllowedDeviations) {
    if (!d.Key?.trim()) p.push("AllowedDeviations: every deviation needs a key");
    if (!d.Reason?.trim()) p.push(`AllowedDeviations.${d.Key}: give a reason`);
  }
  if (!(b.Budget.MaxIterations >= 1) || !(b.Budget.VariantsPerIteration >= 1)) p.push("Budget: MaxIterations and VariantsPerIteration must be >= 1");
  // WP 7.5.5: optional hard limits; when set they must be finite numbers > 0 (absent / null = unlimited).
  for (const key of BUDGET_LIMIT_KEYS) {
    const v = b.Budget[key];
    if (v != null && !(typeof v === "number" && Number.isFinite(v) && v > 0)) p.push(`Budget.${key}: must be a number > 0 (leave empty for unlimited)`);
  }
  if (b.Baseline.MinSignificantImprovement != null && !(b.Baseline.MinSignificantImprovement >= 0 && b.Baseline.MinSignificantImprovement < 1))
    p.push("Baseline.MinSignificantImprovement: relative value between 0 and 1 (e.g. 0.03 = 3 %)");
  if (b.DesignFreedom != null && !(Number.isInteger(b.DesignFreedom) && b.DesignFreedom >= 1 && b.DesignFreedom <= 5))
    p.push("DesignFreedom: whole number from 1 (sizing only) to 5 (wild exploration)");
  p.push(...printerProblems(b.Printer));
  return p;
}

/** AGENT_BRIEF.md text of the design freedom level; a brief without the field means 4 (default, never written back). */
export function renderDesignFreedom(value: number | null | undefined): string {
  const l = designFreedomLevel(value);
  return `**Level ${l.level} of 5 — ${l.title}.** ${l.guidance}`;
}

const md = (s: string | null | undefined, fallback = "—") => (s && s.trim() ? s.trim() : fallback);

/** WP 7.5.5: optional hard resource limits of the brief budget. */
export const BUDGET_LIMIT_KEYS = ["MaxWallTimeHours", "MaxRamGb", "MaxDiskUsageGb"] as const;

/** `{{Budget}}` text: iterations, target and (when set) the hard time / RAM / disk limits with the agent's responsibility. */
export function renderBudget(budget: ProjectBrief["Budget"]): string {
  const base = `${budget.MaxIterations} iterations × ${budget.VariantsPerIteration} variants, target ${md(budget.ServerTarget, "local")}`;
  const set = (v: number | null | undefined): v is number => typeof v === "number" && Number.isFinite(v) && v > 0;
  const limits = [
    set(budget.MaxWallTimeHours) ? `total time ${budget.MaxWallTimeHours} h (\`MaxWallTimeHours\`, cumulative across \`--resume\`)` : null,
    set(budget.MaxRamGb) ? `RAM ${budget.MaxRamGb} GB (\`MaxRamGb\`)` : null,
    set(budget.MaxDiskUsageGb) ? `disk ${budget.MaxDiskUsageGb} GB (\`MaxDiskUsageGb\`)` : null
  ].filter((x): x is string => x != null);
  if (limits.length === 0) return base; // unchanged text for briefs without limits
  return `${base}. Hard limits: ${limits.join(", ")}. You plan stage/solver budgets, iterations, core counts, solver \`TimeoutSeconds\` `
    + "and optional `StorageConfig` compaction within these limits; `ArtifactJanitor` is not enforced. When a limit is exceeded, "
    + "the FluidForge core stops hard and resumably (`WallTimeLimitExceeded` / `RamLimitExceeded` / `DiskLimitExceeded`).";
}

const mm = (v: number | null | undefined): string | null => (typeof v === "number" && Number.isFinite(v) ? `${v} mm` : null);

/**
 * WP 7.5.4: `{{Printer}}` text. Without a printer the part is printer-independent. With one, the agent writes process,
 * line width, minimum thickness and build direction into the topology step of workflow.json (if the workflow has one);
 * the build volume is information plus a Pre-Flight notice, never a limit.
 */
export function renderPrinter(printer: ProjectBrief["Printer"], material?: string | null): string {
  if (!printer || isEmptyPrinter(printer)) return "None: design the part printer-independent (the manufacturing method above states any process limits).";
  const p = printer;
  const process = PRINTER_PROCESSES.find(x => x.value === p.Process)?.label ?? p.Process ?? null;
  const v = p.BuildVolumeMm;
  const rows = [
    p.PresetName ? `- **Preset (values copied into this brief):** ${p.PresetName}` : null,
    process ? `- **Printing process:** ${process} (\`${p.Process}\`)` : null,
    mm(p.NozzleDiameterMm) ? `- **Nozzle diameter:** ${mm(p.NozzleDiameterMm)}` : null,
    mm(p.LineWidthMm) ? `- **Line width:** ${mm(p.LineWidthMm)}` : null,
    mm(p.MinThicknessMm) ? `- **Minimum thickness (override):** ${mm(p.MinThicknessMm)}` : null,
    v ? `- **Build volume:** ${v.X} × ${v.Y} × ${v.Z} mm (information only, never a hard limit; Pre-Flight shows a notice when the part is larger)` : null,
    `- **Build direction:** \`${p.BuildDirection || DEFAULT_BUILD_DIRECTION}\``
  ].filter((x): x is string => x != null);
  const warning = materialProcessWarning(material, p.Process);
  if (warning) rows.push(`- **Check:** ${warning}`);
  rows.push("", "If `workflow.json` has a topology step, write the printing process, line width, minimum thickness and build direction into it; "
    + "Pre-Flight shows a notice when they differ from this brief. Voxel resolutions are not part of the brief: choose them from the requirements.");
  return rows.join("\n");
}

/** Renders docs/templates/AGENT_BRIEF.template.md (single template shared with the documentation). */
export function renderAgentBrief(cfg: StudioConfig, b: ProjectBrief): string {
  const template = readText(path.join(cfg.templatesDir, "AGENT_BRIEF.template.md"));
  if (!template) throw new HttpError(500, "docs/templates/AGENT_BRIEF.template.md is missing.");
  const values: Record<string, string> = {
    ProjectName: b.ProjectName,
    UpdatedUtc: b.UpdatedUtc ?? nowUtc(),
    ProblemStatement: md(b.ProblemStatement),
    Interfaces: md(b.Interfaces),
    KeepOuts: md(b.KeepOuts),
    ManufacturingMethod: md(b.ManufacturingMethod),
    PhysicsIntent: md(b.PhysicsIntent),
    "Presets.Simulation": md(b.Presets.Simulation, "(none)"),
    "Presets.Fem": md(b.Presets.Fem, "(none)"),
    "Presets.Material": md(b.Presets.Material, "(none)"),
    "Presets.Optimizer": md(b.Presets.Optimizer, "(project default)"),
    AllowedDeviations: b.AllowedDeviations.length === 0
      ? "- None. Every preset override is reported to the engineer as unapproved."
      : b.AllowedDeviations.map(d => `- \`${d.Section ? d.Section + " " : ""}${d.Key}\`${d.Value ? ` = \`${d.Value}\`` : ""} — ${d.Reason}`).join("\n"),
    Objectives: b.Objectives.length === 0
      ? "- Not declared in the brief: propose them in `project.json` (`Objectives`) and log a `SpecChange` entry."
      : b.Objectives.map(o => `- **${o.Name}**: ${o.Direction}${o.Metric ? ` \`${o.Metric}\`` : ""}, weight ${o.Weight}${o.Unit ? ` [${o.Unit}]` : ""}`).join("\n"),
    Constraints: b.Constraints.length === 0
      ? "- None declared."
      : b.Constraints.map(c => `- **${c.Name}**: ${c.Kind === "AtLeast" ? "≥" : "≤"} ${c.Limit}${c.Unit ? ` ${c.Unit}` : ""}${c.Metric ? ` (\`${c.Metric}\`)` : ""}`).join("\n"),
    Baseline: b.Baseline.Mode === "None" ? "none (no baseline run)"
      : b.Baseline.Mode === "Nominal" ? "nominal parameter set (`BaseParameters` of `project.json`) as run 0"
      : `reference design ${Object.entries(b.Baseline.Parameters).map(([k, v]) => `${k} = ${v}`).join(", ")} as run 0`,
    Budget: renderBudget(b.Budget),
    SpecChangePolicy: b.SpecChangePolicy,
    Attachments: renderAttachments(b.ProjectName, b.Attachments ?? []),
    Notes: md(b.Notes, "None."),
    DesignFreedom: renderDesignFreedom(b.DesignFreedom),
    Printer: renderPrinter(b.Printer, b.Presets.Material)
  };
  return template.replace(/\{\{([A-Za-z.]+)\}\}/g, (m, key: string) => (key in values ? values[key] : m));
}

/** Lock self-hash: SHA-256 of the canonical JSON without LockSha256. */
export function lockHash(lock: ConstraintsLock): string {
  const { LockSha256: _ignored, ...rest } = lock;
  return sha256Hex(canonicalJson(rest));
}

/** "Sign off": writes constraints_lock.json = the reference specification (baseline for change detection). */
export async function signOff(cfg: StudioConfig, schemas: SchemaRegistry, project: string, by: string | null): Promise<{ lock: ConstraintsLock; problems: string[] }> {
  const dir = controlRoomDir(cfg, project);
  const briefPath = path.join(dir, BRIEF_FILE);
  const brief = readBrief(cfg, project);
  if (!brief || !exists(briefPath)) throw new HttpError(409, "Save the brief before signing off.");
  const semantic = [...semanticProblems(brief), ...attachmentProblems(cfg, project, brief)];
  if (semantic.length > 0) return { lock: null as unknown as ConstraintsLock, problems: semantic };
  const lock: ConstraintsLock = dropEmpty({
    SchemaVersion: 1,
    Project: project,
    SignedOffUtc: nowUtc(),
    SignedOffBy: by || undefined,
    SpecChangePolicy: brief.SpecChangePolicy,
    Baseline: brief.Baseline,
    Presets: brief.Presets,
    AllowedDeviations: brief.AllowedDeviations,
    Objectives: brief.Objectives,
    Constraints: brief.Constraints,
    BriefSha256: sha256Hex(fs.readFileSync(briefPath)),
    Attachments: brief.Attachments ?? [],
    CoreBaselineCommit: (await headCommit(cfg.repoRoot)) ?? undefined
  } as ConstraintsLock);
  lock.LockSha256 = lockHash(lock);
  const problems = schemas.validate("constraints-lock.schema.json", lock);
  if (problems.length > 0) return { lock, problems };
  writeJsonAtomic(path.join(dir, LOCK_FILE), lock);
  recordSignoff(cfg, project, lock.LockSha256!, lock.SignedOffUtc); // K2: register outside the repository
  return { lock, problems };
}

/** Same matching rule as FluidForge's PresetDiffWriter.IsAllowed (key case-insensitive, optional section and value). */
export function isAllowed(allowed: AllowedDeviation[], section: string, key: string, effective: string): AllowedDeviation | null {
  for (const a of allowed) {
    if ((a.Key ?? "").trim().toLowerCase() !== key.toLowerCase()) continue;
    if (a.Section && a.Section.trim().replace(/\\/g, "/").toLowerCase() !== section.toLowerCase()) continue;
    if (a.Value == null || leafEquals(a.Value, effective)) return a;
  }
  return null;
}

function leafEquals(a: string, b: string): boolean {
  const unq = (s: string) => s.trim().replace(/^"(.*)"$/, "$1");
  const na = Number(unq(a)), nb = Number(unq(b));
  if (Number.isFinite(na) && Number.isFinite(nb)) return Math.abs(na - nb) <= 1e-6 * Math.max(1, Math.abs(na), Math.abs(nb));
  return unq(a).toLowerCase() === unq(b).toLowerCase();
}

/**
 * Independent lock verification (6B.1): the lock's self-hash, whether the brief changed after sign-off, the brief's
 * presets against the presets actually used (effective-config.json), and every override in preset-diff.json against
 * the approved deviations.
 */
export function checkLock(cfg: StudioConfig, project: string, effectiveConfig: Record<string, unknown> | null, presetDiff: { Entries: PresetDiffEntry[] } | null): LockCheck {
  const lock = readLock(cfg, project);
  const result: LockCheck = {
    present: !!lock, integrity: lock ? "ok" : "missing", expectedSha256: null, storedSha256: lock?.LockSha256 ?? null,
    briefChangedSinceSignOff: null, attachmentChanges: [], presetChecks: [], unapprovedOverrides: [], approvedOverrides: []
  };
  if (!lock) return result;
  result.expectedSha256 = lockHash(lock);
  if (!lock.LockSha256) result.integrity = "unsigned";
  else if (lock.LockSha256 !== result.expectedSha256) result.integrity = "tampered";

  const briefPath = path.join(controlRoomDir(cfg, project), BRIEF_FILE);
  if (exists(briefPath) && lock.BriefSha256) result.briefChangedSinceSignOff = sha256Hex(fs.readFileSync(briefPath)) !== lock.BriefSha256;
  result.attachmentChanges = attachmentChanges(cfg, project, lock.Attachments ?? []);
  if (result.attachmentChanges.length > 0 && result.briefChangedSinceSignOff === false) result.briefChangedSinceSignOff = true;

  const active = activePresets(effectiveConfig);
  for (const [role, preset] of [["Simulation", lock.Presets?.Simulation], ["FEM", lock.Presets?.Fem]] as const) {
    if (!preset) continue;
    const domain = preset.split(":")[0].toLowerCase();
    const actual = active.filter(p => p.split(":")[0].toLowerCase() === domain);
    // WP 7.5-FEM.3C: aliases and former names count as the same preset (Fem:StaticLinear:* = Fem:Structural:*)
    result.presetChecks.push({ role, brief: preset, actual, ok: actual.length > 0 && actual.every(a => samePreset(a, preset)) });
  }

  for (const e of presetDiff?.Entries ?? []) {
    if (e.Status !== "Overridden") continue;
    const ok = isAllowed(lock.AllowedDeviations ?? [], e.Section, e.Key, e.EffectiveValue);
    if (ok) result.approvedOverrides.push({ section: e.Section, key: e.Key, effectiveValue: e.EffectiveValue, reason: ok.Reason });
    else result.unapprovedOverrides.push({ section: e.Section, key: e.Key, presetValue: e.PresetValue, effectiveValue: e.EffectiveValue, qualityGate: e.QualityGate });
  }
  return result;
}

/** Presets in effect according to effective-config.json (simulation preset and stage presets). */
export function activePresets(effectiveConfig: Record<string, unknown> | null): string[] {
  const sim = (effectiveConfig?.Sections as Record<string, { Values?: Record<string, unknown> }> | undefined)?.["simulation.json"]?.Values;
  if (!sim) return [];
  const result = new Set<string>();
  if (typeof sim.Preset === "string" && sim.Preset) result.add(sim.Preset);
  for (const st of (sim.Stages as { Preset?: string }[] | undefined) ?? []) if (st?.Preset) result.add(st.Preset);
  return [...result];
}
