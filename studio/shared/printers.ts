/**
 * WP 7.5.4: small typed catalog of common printers for the optional printer section of the brief, plus the helpers
 * shared by the Brief form, the server (own printers in the state directory) and Pre-Flight. Values are typical
 * machine data for the agent's orientation; selecting a preset COPIES them into `brief.Printer`, so later changes here
 * (or to an own printer) never alter an existing project. No voxel resolutions: the agent chooses them.
 */
import type { BriefPrinter, PrinterProcess } from "./types";

export const PRINTER_PROCESSES: { value: PrinterProcess; label: string }[] = [
  { value: "FDM", label: "FDM (filament extrusion)" },
  { value: "MetalLPBF", label: "Metal LPBF (laser powder bed fusion)" }
];

export const BUILD_DIRECTIONS = ["+Z", "-Z", "+X", "-X", "+Y", "-Y"] as const;
export const DEFAULT_BUILD_DIRECTION = "+Z";

/** A printer preset: catalog entry or an own printer saved in the Control Room state directory (never in git). */
export interface PrinterPreset {
  /** Stable id ("catalog:<slug>" for the catalog, "own:<slug>" for own printers). */
  Id: string;
  Name: string;
  Source: "catalog" | "own";
  Printer: Omit<BriefPrinter, "PresetName">;
}

export const PRINTER_CATALOG: PrinterPreset[] = [
  { Id: "catalog:bambu-p1s", Name: "Bambu Lab P1S", Source: "catalog",
    Printer: { Process: "FDM", NozzleDiameterMm: 0.4, LineWidthMm: 0.42, BuildVolumeMm: { X: 256, Y: 256, Z: 256 }, BuildDirection: "+Z" } },
  { Id: "catalog:bambu-x1c", Name: "Bambu Lab X1C", Source: "catalog",
    Printer: { Process: "FDM", NozzleDiameterMm: 0.4, LineWidthMm: 0.42, BuildVolumeMm: { X: 256, Y: 256, Z: 256 }, BuildDirection: "+Z" } },
  { Id: "catalog:prusa-mk4s", Name: "Prusa MK4S", Source: "catalog",
    Printer: { Process: "FDM", NozzleDiameterMm: 0.4, LineWidthMm: 0.45, BuildVolumeMm: { X: 250, Y: 210, Z: 220 }, BuildDirection: "+Z" } },
  { Id: "catalog:voron-24-350", Name: "Voron 2.4 350", Source: "catalog",
    Printer: { Process: "FDM", NozzleDiameterMm: 0.4, LineWidthMm: 0.4, BuildVolumeMm: { X: 350, Y: 350, Z: 340 }, BuildDirection: "+Z" } },
  { Id: "catalog:eos-m290", Name: "EOS M 290 (LPBF)", Source: "catalog",
    Printer: { Process: "MetalLPBF", LineWidthMm: 0.1, MinThicknessMm: 0.4, BuildVolumeMm: { X: 250, Y: 250, Z: 325 }, BuildDirection: "+Z" } },
  { Id: "catalog:renishaw-renam500", Name: "Renishaw RenAM 500 (LPBF)", Source: "catalog",
    Printer: { Process: "MetalLPBF", LineWidthMm: 0.1, MinThicknessMm: 0.4, BuildVolumeMm: { X: 250, Y: 250, Z: 350 }, BuildDirection: "+Z" } }
];

/** Deep copy of a preset's values into a brief printer (the brief never references the preset). */
export function printerFromPreset(preset: PrinterPreset): BriefPrinter {
  const p = preset.Printer;
  return {
    PresetName: preset.Name,
    Process: p.Process ?? null,
    NozzleDiameterMm: p.NozzleDiameterMm ?? null,
    LineWidthMm: p.LineWidthMm ?? null,
    MinThicknessMm: p.MinThicknessMm ?? null,
    BuildVolumeMm: p.BuildVolumeMm ? { X: p.BuildVolumeMm.X, Y: p.BuildVolumeMm.Y, Z: p.BuildVolumeMm.Z } : null,
    BuildDirection: p.BuildDirection ?? DEFAULT_BUILD_DIRECTION
  };
}

const METALS = /^(AlSi10Mg|Ti6Al4V|Steel_316L|CuCrZr|Inconel|IN718|IN625|Steel_|Maraging)/i;
const POLYMERS = /^(PLA|CPE|PETG|ABS|ASA|PA\d*|PC|TPU)/i;

/**
 * Gentle material / process plausibility hint (null = plausible or unknown). Reads the brief's existing material preset;
 * the printer section never duplicates the material.
 */
export function materialProcessWarning(material: string | null | undefined, process: string | null | undefined): string | null {
  if (!material || !process) return null;
  if (process === "FDM" && METALS.test(material))
    return `${material} is a metal; an FDM printer extrudes polymer filament. Check the material or the printing process.`;
  if (process === "MetalLPBF" && POLYMERS.test(material))
    return `${material} is a polymer; metal LPBF melts metal powder. Check the material or the printing process.`;
  if (process === "FDM" && /_SLS$/i.test(material))
    return `${material} is a powder-bed (SLS) material, not an FDM filament. Check the material or the printing process.`;
  if (process === "MetalLPBF" && /_Wrought$/i.test(material))
    return `${material} has wrought properties; printed LPBF parts behave differently. Prefer an LPBF material preset if one exists.`;
  return null;
}

/** Unit vector of a build direction string ("+Z" -> [0, 0, 1]); null for an unknown value. */
export function buildDirectionVector(dir: string | null | undefined): [number, number, number] | null {
  const m = /^([+-])([XYZ])$/i.exec((dir ?? DEFAULT_BUILD_DIRECTION).trim());
  if (!m) return null;
  const s = m[1] === "-" ? -1 : 1;
  const axis = m[2].toUpperCase();
  return [axis === "X" ? s : 0, axis === "Y" ? s : 0, axis === "Z" ? s : 0];
}

/** True when the printer object carries no value at all (treated as "no printer"). */
export function isEmptyPrinter(p: BriefPrinter | null | undefined): boolean {
  if (!p) return true;
  return Object.values(p).every(v => v == null || v === "");
}
