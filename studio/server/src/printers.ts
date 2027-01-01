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

/** Saves (or replaces, by name) an own printer. Only the printer values are kept; PresetName is the name itself. */
export function saveOwnPrinter(cfg: StudioConfig, input: { Name?: string; Printer?: BriefPrinter }): OwnPrinter {
  const name = (input.Name ?? "").trim();
  if (!name) throw new HttpError(400, "Give the printer a name.");
  if (name.length > 80) throw new HttpError(400, "Printer name too long (max. 80 characters).");
  const { PresetName: _ignored, ...values } = input.Printer ?? {};
  const problems = printerProblems(values);
  if (problems.length > 0) throw new HttpError(400, problems.join("; "));
  const printers = listOwnPrinters(cfg);
  const id = `own:${slug(name)}`;
  const entry: OwnPrinter = {
    Id: id, Name: name, Source: "own", CreatedUtc: nowUtc(),
    Printer: JSON.parse(JSON.stringify(Object.fromEntries(Object.entries(values).filter(([, v]) => v != null && v !== ""))))
  };
  const next = [...printers.filter(p => p.Id !== id), entry].sort((a, b) => a.Name.localeCompare(b.Name));
  writeJsonAtomic(printersFile(cfg), { Printers: next } satisfies PrintersStore);
  return entry;
}

interface Bbox { X?: number; Y?: number; Z?: number }
interface WorkflowStep { Id?: string; Type?: string; BuildDirection?: number[] | null; Options?: Record<string, unknown> | null; [key: string]: unknown }

const fmtMm = (v: number) => `${Math.round(v * 10) / 10}`;

/** Case-insensitive lookup on the step itself, then in its Options (the agent may put printer values in either). */
function stepValue(step: WorkflowStep, ...names: string[]): unknown {
  for (const scope of [step as Record<string, unknown>, (step.Options ?? {}) as Record<string, unknown>]) {
    for (const [k, v] of Object.entries(scope)) if (names.some(n => n.toLowerCase() === k.toLowerCase()) && v != null) return v;
  }
  return undefined;
}

/**
 * WP 7.5.4 Pre-Flight notices (yellow, never blockers):
 * - the measured bounding box (inspection-summary.json BoundingBoxMm) exceeds the printer's build volume;
 * - the topology step of workflow.json (if any) does not carry the brief's build direction, process or minimum thickness.
 */
export function printerNotices(printer: BriefPrinter | null | undefined, summary: { BoundingBoxMm?: Bbox } | null | undefined,
  workflow: { Steps?: WorkflowStep[] } | null | undefined): string[] {
  if (!printer || isEmptyPrinter(printer)) return [];
  const notices: string[] = [];
  const bb = summary?.BoundingBoxMm;
  const vol = printer.BuildVolumeMm;
  if (bb && vol) {
    const over = (["X", "Y", "Z"] as const).filter(a => typeof bb[a] === "number" && bb[a]! > vol[a]);
    if (over.length > 0) {
      notices.push(`Part (${fmtMm(bb.X ?? 0)} × ${fmtMm(bb.Y ?? 0)} × ${fmtMm(bb.Z ?? 0)} mm) exceeds the build volume of `
        + `${printer.PresetName ?? "the printer"} (${vol.X} × ${vol.Y} × ${vol.Z} mm) along ${over.join(", ")}. `
        + "Rotate or split the part (joint rules in AGENT_BRIEF.md); FluidForge does not limit the size.");
    }
  }

  const topo = (workflow?.Steps ?? []).filter(s => typeof s?.Type === "string" && s.Type.toLowerCase() === "topologyoptimize");
  for (const step of topo) {
    const id = step.Id ?? "topology step";
    const want = buildDirectionVector(printer.BuildDirection);
    const have = Array.isArray(step.BuildDirection) && step.BuildDirection.length === 3 ? step.BuildDirection : [0, 0, 1];
    if (want) {
      const len = Math.hypot(have[0], have[1], have[2]) || 1;
      const dot = (have[0] * want[0] + have[1] * want[1] + have[2] * want[2]) / len;
      if (dot < 0.999) notices.push(`Topology step '${id}': BuildDirection [${have.join(", ")}] differs from the brief's build direction ${printer.BuildDirection ?? DEFAULT_BUILD_DIRECTION}.`);
    }
    if (printer.Process) {
      const process = stepValue(step, "Process", "PrintingProcess");
      if (process == null) notices.push(`Topology step '${id}': printing process not set (brief: ${printer.Process}).`);
      else if (String(process).toLowerCase() !== printer.Process.toLowerCase()) notices.push(`Topology step '${id}': process ${String(process)} differs from the brief (${printer.Process}).`);
    }
    if (printer.MinThicknessMm != null) {
      const t = stepValue(step, "MinThicknessMm", "MinMemberSizeMm");
      if (t == null) notices.push(`Topology step '${id}': minimum thickness not set (brief: ${printer.MinThicknessMm} mm).`);
      else if (Math.abs(Number(t) - printer.MinThicknessMm) > 1e-6) notices.push(`Topology step '${id}': minimum thickness ${String(t)} mm differs from the brief (${printer.MinThicknessMm} mm).`);
    }
    if (printer.LineWidthMm != null) {
      const w = stepValue(step, "LineWidthMm");
      if (w != null && Math.abs(Number(w) - printer.LineWidthMm) > 1e-6) notices.push(`Topology step '${id}': line width ${String(w)} mm differs from the brief (${printer.LineWidthMm} mm).`);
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
