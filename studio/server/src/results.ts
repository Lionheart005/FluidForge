import fs from "node:fs";
import path from "node:path";
import type { PrintSheet } from "../../shared/types.js";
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
      if (e.isFile() && e.name === PRINT_SHEET_FILE) {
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
