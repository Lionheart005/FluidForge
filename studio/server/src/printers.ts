import path from "node:path";
import type { BriefPrinter } from "../../shared/types.js";
import { buildDirectionVector, DEFAULT_BUILD_DIRECTION, isEmptyPrinter, PRINTER_CATALOG, PRINTER_PROCESSES, type PrinterPreset } from "../../shared/printers.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, readJson, writeJsonAtomic } from "./fsx.js";
import { HttpError } from "./projects.js";

/**
 * WP 7.5.4: the engineer's own printers. Stored in `<stateDir>/printers.json`, i.e. OUTSIDE the repository, so personal
 * printer entries are never committed. A brief never references an own printer: choosing it copies the values.
 */
export const PRINTERS_FILE = "printers.json";

export interface OwnPrinter extends PrinterPreset { Source: "own"; CreatedUtc: string }
interface PrintersStore { Printers: OwnPrinter[] }

export const printersFile = (cfg: StudioConfig): string => path.join(cfg.stateDir, PRINTERS_FILE);

export function listOwnPrinters(cfg: StudioConfig): OwnPrinter[] {
  return readJson<PrintersStore>(printersFile(cfg))?.Printers ?? [];
}

/** Catalog first, then the own printers. */
export function allPrinters(cfg: StudioConfig): { catalog: PrinterPreset[]; own: OwnPrinter[] } {
  return { catalog: PRINTER_CATALOG, own: listOwnPrinters(cfg) };
}

const positive = (v: unknown): boolean => v == null || (typeof v === "number" && Number.isFinite(v) && v > 0);

/** Problems of printer values (shared by own printers and the brief); every field is optional. */
export function printerProblems(p: BriefPrinter | null | undefined, prefix = "Printer"): string[] {
  if (!p) return [];
  const problems: string[] = [];
  if (p.Process != null && !PRINTER_PROCESSES.some(x => x.value === p.Process))
    problems.push(`${prefix}.Process: must be one of ${PRINTER_PROCESSES.map(x => x.value).join(", ")}`);
  for (const key of ["NozzleDiameterMm", "LineWidthMm", "MinThicknessMm"] as const)
    if (!positive(p[key])) problems.push(`${prefix}.${key}: must be a number > 0 (leave empty if unknown)`);
  if (p.BuildVolumeMm != null) {
    for (const axis of ["X", "Y", "Z"] as const)
      if (!(typeof p.BuildVolumeMm[axis] === "number" && Number.isFinite(p.BuildVolumeMm[axis]) && p.BuildVolumeMm[axis] > 0))
        problems.push(`${prefix}.BuildVolumeMm.${axis}: must be a number > 0`);
  }
  if (p.BuildDirection != null && !/^[+-][XYZ]$/.test(p.BuildDirection))
    problems.push(`${prefix}.BuildDirection: one of +Z, -Z, +X, -X, +Y, -Y`);
  return problems;
}

const slug = (name: string): string => name.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 48) || "printer";

/** Whitelist of BriefPrinter value fields kept for own printers (PresetName and unknown keys are discarded). */
function pickPrinterFields(raw: unknown): BriefPrinter {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return {};
  const r = raw as Record<string, unknown>;
  const out: BriefPrinter = {};
  if (r.Process != null && r.Process !== "") out.Process = r.Process as string;
  for (const key of ["NozzleDiameterMm", "LineWidthMm", "MinThicknessMm"] as const) {
    if (r[key] != null && r[key] !== "") out[key] = r[key] as number;
  }
  if (r.BuildVolumeMm != null) {
    if (typeof r.BuildVolumeMm === "object" && !Array.isArray(r.BuildVolumeMm)) {
      const bv = r.BuildVolumeMm as Record<string, unknown>;
      out.BuildVolumeMm = { X: bv.X as number, Y: bv.Y as number, Z: bv.Z as number };
    } else {
      out.BuildVolumeMm = { X: NaN, Y: NaN, Z: NaN };
    }
  }
  if (r.BuildDirection != null && r.BuildDirection !== "") out.BuildDirection = r.BuildDirection as string;
  return out;
}

/** Saves (or updates, by exact name) an own printer. Only known printer fields are kept; PresetName is the name itself. */
export function saveOwnPrinter(cfg: StudioConfig, input: { Name?: string; Printer?: BriefPrinter }): OwnPrinter {
  const name = (input.Name ?? "").trim();
  if (!name) throw new HttpError(400, "Give the printer a name.");
  if (name.length > 80) throw new HttpError(400, "Printer name too long (max. 80 characters).");
  const values = pickPrinterFields(input.Printer);
  const problems = printerProblems(values);
  if (problems.length > 0) throw new HttpError(400, problems.join("; "));
  const printers = listOwnPrinters(cfg);
  const id = `own:${slug(name)}`;
  const existing = printers.find(p => p.Id === id);
  if (existing && existing.Name !== name)
    throw new HttpError(409, `A saved printer named "${existing.Name}" already uses id "${id}". Choose a distinct name.`);
  const entry: OwnPrinter = {
    Id: id, Name: name, Source: "own", CreatedUtc: nowUtc(),
    Printer: JSON.parse(JSON.stringify(values))
  };
  const next = [...printers.filter(p => p.Id !== id), entry].sort((a, b) => a.Name.localeCompare(b.Name));
  writeJsonAtomic(printersFile(cfg), { Printers: next } satisfies PrintersStore);
  return entry;
}

interface Bbox { X?: number; Y?: number; Z?: number }
interface WorkflowStep { Id?: string; Type?: string; BuildDirection?: unknown; Options?: Record<string, unknown> | null; [key: string]: unknown }

const fmtMm = (v: number) => `${Math.round(v * 10) / 10}`;
const isFinitePos = (v: unknown): v is number => typeof v === "number" && Number.isFinite(v) && v > 0;
const isFiniteNum = (v: unknown): v is number => typeof v === "number" && Number.isFinite(v);
const parseStepNumber = (v: unknown): number => (typeof v === "number" ? v : typeof v === "string" && v.trim() !== "" ? Number(v) : NaN);

/** Case-insensitive lookup on the step itself, then in its Options (the agent may put printer values in either). */
function stepValue(step: WorkflowStep, ...names: string[]): unknown {
  for (const scope of [step as Record<string, unknown>, (step.Options ?? {}) as Record<string, unknown>]) {
    for (const [k, v] of Object.entries(scope)) if (names.some(n => n.toLowerCase() === k.toLowerCase()) && v != null) return v;
  }
  return undefined;
}

/**
 * WP 7.5.4 Pre-Flight notices (yellow, never blockers):
 * - the measured bounding box (inspection-summary.json BoundingBoxMm) oriented by printer.BuildDirection exceeds the
 *   printer's build volume (height along BuildDirection vs BuildVolumeMm.Z; remaining two axes rotated 90° on the bed);
 * - the topology step of workflow.json (if any) carries an invalid or differing build direction, or explicitly sets
 *   Process / MinThicknessMm / LineWidthMm to a value that is invalid or differs from the brief.
 */
export function printerNotices(printer: BriefPrinter | null | undefined, summary: { BoundingBoxMm?: Bbox } | null | undefined,
  workflow: { Steps?: WorkflowStep[] } | null | undefined): string[] {
  if (!printer || isEmptyPrinter(printer)) return [];
  const notices: string[] = [];
  const bb = summary?.BoundingBoxMm;
  const vol = printer.BuildVolumeMm;
  if (bb && vol && isFiniteNum(bb.X) && isFiniteNum(bb.Y) && isFiniteNum(bb.Z)
    && isFinitePos(vol.X) && isFinitePos(vol.Y) && isFinitePos(vol.Z)) {
    const dims: Record<"X" | "Y" | "Z", number> = { X: bb.X, Y: bb.Y, Z: bb.Z };
    const dir = printer.BuildDirection ?? DEFAULT_BUILD_DIRECTION;
    const heightAxis: "X" | "Y" | "Z" = /^[+-]X$/i.test(dir) ? "X" : /^[+-]Y$/i.test(dir) ? "Y" : "Z";
    const horizAxes: ["X" | "Y" | "Z", "X" | "Y" | "Z"] = heightAxis === "X" ? ["Y", "Z"] : heightAxis === "Y" ? ["X", "Z"] : ["X", "Y"];
    const partHeight = dims[heightAxis];
    const [partMin, partMax] = [dims[horizAxes[0]], dims[horizAxes[1]]].sort((a, b) => a - b);
    const [bedMin, bedMax] = [vol.X, vol.Y].sort((a, b) => a - b);
    const exceeded: string[] = [];
    if (partMin > bedMin || partMax > bedMax) exceeded.push(`bed (${horizAxes[0]}×${horizAxes[1]} = ${fmtMm(partMax)} × ${fmtMm(partMin)} mm vs ${fmtMm(bedMax)} × ${fmtMm(bedMin)} mm)`);
    if (partHeight > vol.Z) exceeded.push(`height (${heightAxis} = ${fmtMm(partHeight)} mm vs Z ${fmtMm(vol.Z)} mm for ${dir})`);
    if (exceeded.length > 0) {
      notices.push(`Part (${fmtMm(bb.X)} × ${fmtMm(bb.Y)} × ${fmtMm(bb.Z)} mm, build ${dir}) exceeds the build volume of `
        + `${printer.PresetName ?? "the printer"} (${vol.X} × ${vol.Y} × ${vol.Z} mm): ${exceeded.join("; ")}. `
        + "Rotate or split the part (joint rules in AGENT_BRIEF.md); FluidForge does not limit the size.");
    }
  }

  const topo = (workflow?.Steps ?? []).filter(s => typeof s?.Type === "string" && s.Type.toLowerCase() === "topologyoptimize");
  for (const step of topo) {
    const id = step.Id ?? "topology step";
    const want = buildDirectionVector(printer.BuildDirection);
    if (want) {
      if (step.BuildDirection != null) {
        const raw = step.BuildDirection;
        const validVec = Array.isArray(raw) && raw.length === 3 && raw.every(n => isFiniteNum(n));
        const len = validVec ? Math.hypot(raw[0], raw[1], raw[2]) : 0;
        if (!validVec || len < 1e-12) {
          notices.push(`Topology step '${id}': invalid BuildDirection (${JSON.stringify(raw)}); expected a non-zero 3D numeric vector matching the brief (${printer.BuildDirection ?? DEFAULT_BUILD_DIRECTION}).`);
        } else {
          const dot = (raw[0] * want[0] + raw[1] * want[1] + raw[2] * want[2]) / len;
          if (!Number.isFinite(dot) || dot < 0.999)
            notices.push(`Topology step '${id}': BuildDirection [${raw.join(", ")}] differs from the brief's build direction ${printer.BuildDirection ?? DEFAULT_BUILD_DIRECTION}.`);
        }
      } else {
        // Core defaults omitted BuildDirection to [0, 0, 1].
        const dot = want[2];
        if (dot < 0.999)
          notices.push(`Topology step '${id}': BuildDirection [0, 0, 1] differs from the brief's build direction ${printer.BuildDirection ?? DEFAULT_BUILD_DIRECTION}.`);
      }
    }
    // Core introduces Process / MinThicknessMm / LineWidthMm on TopologyOptimize in WP 7.5-FEM.2:
    // only report when explicitly set and differing or invalid (never when simply absent).
    if (printer.Process) {
      const process = stepValue(step, "Process", "PrintingProcess");
      if (process != null) {
        if (typeof process !== "string" || process.trim() === "")
          notices.push(`Topology step '${id}': invalid printing process (${String(process)}); brief specifies ${printer.Process}.`);
        else if (process.trim().toLowerCase() !== printer.Process.toLowerCase())
          notices.push(`Topology step '${id}': process ${process} differs from the brief (${printer.Process}).`);
      }
    }
    if (isFinitePos(printer.MinThicknessMm)) {
      const t = stepValue(step, "MinThicknessMm", "MinMemberSizeMm");
      if (t != null) {
        const num = parseStepNumber(t);
        if (!isFinitePos(num))
          notices.push(`Topology step '${id}': invalid minimum thickness (${String(t)}); brief specifies ${printer.MinThicknessMm} mm.`);
        else if (Math.abs(num - printer.MinThicknessMm) > 1e-6)
          notices.push(`Topology step '${id}': minimum thickness ${num} mm differs from the brief (${printer.MinThicknessMm} mm).`);
      }
    }
    if (isFinitePos(printer.LineWidthMm)) {
      const w = stepValue(step, "LineWidthMm");
      if (w != null) {
        const num = parseStepNumber(w);
        if (!isFinitePos(num))
          notices.push(`Topology step '${id}': invalid line width (${String(w)}); brief specifies ${printer.LineWidthMm} mm.`);
        else if (Math.abs(num - printer.LineWidthMm) > 1e-6)
          notices.push(`Topology step '${id}': line width ${num} mm differs from the brief (${printer.LineWidthMm} mm).`);
      }
    }
  }
  return notices;
}

export function deleteOwnPrinter(cfg: StudioConfig, id: string): boolean {
  const printers = listOwnPrinters(cfg);
  const next = printers.filter(p => p.Id !== id);
  if (next.length === printers.length) return false;
  writeJsonAtomic(printersFile(cfg), { Printers: next } satisfies PrintersStore);
  return true;
}
