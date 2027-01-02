import fs from "node:fs";
import path from "node:path";
import type { FemSummary, PrintSheet } from "../../shared/types.js";
import { readJson } from "./fsx.js";

// ---- WP 7.5-FEM.2c: print assumptions (print_sheet.json) for the Results tab ---------------------------------------------

export const PRINT_SHEET_FILE = "print_sheet.json";
const MAX_SCAN_DIRS = 5000;
const MAX_DEPTH = 8;
const SKIP_DIRS = new Set(["thumbnails", "native-values", "node_modules", ".git", "inspection"]);

const str = (v: unknown): string | null => (typeof v === "string" && v.trim().length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === "number" && Number.isFinite(v) ? v : null);
const bool = (v: unknown): boolean | null => (typeof v === "boolean" ? v : null);

/** Every `print_sheet.json` below `root` (recursive, no symlinks, bounded), with its mtime. */
export function findPrintSheetFiles(root: string): { file: string; mtimeMs: number }[] {
  return findNamedFiles(root, PRINT_SHEET_FILE);
}

/** Every file called `fileName` below `root` (recursive, no symlinks, bounded), with its mtime. */
function findNamedFiles(root: string, fileName: string): { file: string; mtimeMs: number }[] {
  const out: { file: string; mtimeMs: number }[] = [];
  let dirs = 0;
  const walk = (d: string, depth: number) => {
    if (++dirs > MAX_SCAN_DIRS) return;
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(d, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (e.isSymbolicLink()) continue;
      const full = path.join(d, e.name);
      if (e.isDirectory()) { if (depth < MAX_DEPTH && !SKIP_DIRS.has(e.name)) walk(full, depth + 1); continue; }
      if (e.isFile() && e.name === fileName) {
        try { out.push({ file: full, mtimeMs: fs.statSync(full).mtimeMs }); } catch { /* vanished while listing */ }
      }
    }
  };
  walk(root, 0);
  return out;
}

/** Normalises one parsed print_sheet.json (PascalCase, every field optional) into the camelCase payload; null if not an object. */
export function parsePrintSheet(raw: unknown): Omit<PrintSheet, "sourcePath" | "updatedAt" | "otherCount"> | null {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return null;
  const r = raw as Record<string, unknown>;
  const dir = Array.isArray(r.BuildDirection) && r.BuildDirection.length === 3 && r.BuildDirection.every(x => num(x) != null)
    ? (r.BuildDirection as number[]) : null;
  return {
    schemaVersion: num(r.SchemaVersion), source: str(r.Source), material: str(r.Material), infillPercent: num(r.InfillPercent),
    buildDirection: dir, buildDirectionLabel: str(r.BuildDirectionLabel), layerModelActive: bool(r.LayerModelActive),
    minMemberThicknessMm: num(r.MinMemberThicknessMm), minThicknessSource: str(r.MinThicknessSource), process: str(r.Process),
    overhangRuleDeg: num(r.OverhangRuleDeg), bridgeLengthMm: num(r.BridgeLengthMm), splitPartNote: str(r.SplitPartNote),
    assumptionsSummary: str(r.AssumptionsSummary)
  };
}

/**
 * The print sheet to show: among all valid `print_sheet.json` files below the results root, the CalculiX one is
 * preferred (newest CalculiX first), else the most recent. Missing or invalid files are skipped; null if none is valid.
 */
export function readPrintSheet(root: string, toRel: (p: string) => string): PrintSheet | null {
  const valid = findPrintSheetFiles(root)
    .map(f => ({ ...f, sheet: parsePrintSheet(readJson(f.file)) }))
    .filter((f): f is typeof f & { sheet: NonNullable<typeof f.sheet> } => f.sheet != null);
  if (valid.length === 0) return null;
  const isCalculix = (f: (typeof valid)[number]) =>
    f.sheet.source === "CalculiX" || (f.sheet.source == null && fs.existsSync(path.join(path.dirname(f.file), "fem_summary.json")));
  valid.sort((a, b) => {
    const ca = isCalculix(a) ? 0 : 1, cb = isCalculix(b) ? 0 : 1;
    return ca - cb || b.mtimeMs - a.mtimeMs || (a.file < b.file ? -1 : 1);
  });
  const best = valid[0];
  return { ...best.sheet, sourcePath: toRel(best.file), updatedAt: new Date(best.mtimeMs).toISOString(), otherCount: valid.length - 1 };
}

// ---- WP 7.5-FEM.3B: calculation-surface deviation (fem_summary.json) for the Results tab ---------------------------------

export const FEM_SUMMARY_FILE = "fem_summary.json";

/** Normalises one parsed fem_summary.json into the camelCase payload; null if not an object. */
export function parseFemSummary(raw: unknown): Omit<FemSummary, "sourcePath" | "updatedAt" | "otherCount"> | null {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return null;
  const r = raw as Record<string, unknown>;
  const flag = num(r.Fem_UsedSurfaceRemesh);
  return {
    surfaceRemeshMaxDevMm: num(r.Fem_SurfaceRemeshMaxDevMm),
    usedSurfaceRemesh: flag == null ? bool(r.Fem_UsedSurfaceRemesh) : flag !== 0,
    elements: num(r.Fem_Elements),
    targetElementSizeMm: num(r.Fem_TargetElementSizeMm),
    minWallThicknessMm: num(r.Fem_MinWallThicknessMm),
    maxVonMisesMPa: num(r.Fem_MaxVonMisesMPa),
    minSafetyFactor: num(r.Fem_MinSafetyFactor)
  };
}

/** The newest valid `fem_summary.json` below the results root (ties: path order); null if none is valid. */
export function readFemSummary(root: string, toRel: (p: string) => string): FemSummary | null {
  const valid = findNamedFiles(root, FEM_SUMMARY_FILE)
    .map(f => ({ ...f, summary: parseFemSummary(readJson(f.file)) }))
    .filter((f): f is typeof f & { summary: NonNullable<typeof f.summary> } => f.summary != null);
  if (valid.length === 0) return null;
  valid.sort((a, b) => b.mtimeMs - a.mtimeMs || (a.file < b.file ? -1 : 1));
  const best = valid[0];
  return { ...best.summary, sourcePath: toRel(best.file), updatedAt: new Date(best.mtimeMs).toISOString(), otherCount: valid.length - 1 };
}
