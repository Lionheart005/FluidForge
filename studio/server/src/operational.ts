import fs from "node:fs";
import path from "node:path";
import type { StudioConfig } from "./config.js";
import { parseJsonc, readText, writeTextAtomic } from "./fsx.js";
import { HttpError, projectDir } from "./projects.js";
import { canonicalTier as tierOf, TIERS } from "../../shared/presets.js";

/**
 * Safe operational overrides (6B.4): MaxIterations, VariantsPerIteration and the preset accuracy tier, edited in
 * src/projects/<Name>/simulation.json by a surgical text edit that keeps every comment and the formatting (the
 * hand-authored project JSON must never be machine-rewritten as a whole). Anything else stays a manual edit.
 */
export const OPERATIONAL_KEYS = ["MaxIterations", "VariantsPerIteration", "PresetTier"] as const;
export type OperationalKey = (typeof OPERATIONAL_KEYS)[number];

export interface OperationalPreview {
  file: string;
  current: { MaxIterations: number | null; VariantsPerIteration: number | null; Preset: string | null };
  changes: { key: string; before: string; after: string }[];
  warnings: string[];
  newText: string;
}

function simulationPath(cfg: StudioConfig, project: string): string {
  return path.join(projectDir(cfg, project), "simulation.json");
}

export function readOperational(cfg: StudioConfig, project: string) {
  const text = readText(simulationPath(cfg, project));
  if (text == null) throw new HttpError(404, `src/projects/${project}/simulation.json not found.`);
  const json = parseJsonc(text) as Record<string, unknown>;
  return {
    text,
    current: {
      MaxIterations: typeof json.MaxIterations === "number" ? json.MaxIterations : null,
      VariantsPerIteration: typeof json.VariantsPerIteration === "number" ? json.VariantsPerIteration : null,
      Preset: typeof json.Preset === "string" ? json.Preset : null
    }
  };
}

/** Replaces the value of a top-level key, or inserts it after "$schema" / the opening brace. */
export function setTopLevel(text: string, key: string, valueJson: string): string {
  const re = new RegExp(`("${key}"\\s*:\\s*)("(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|true|false|null)`);
  if (re.test(text)) return text.replace(re, `$1${valueJson}`);
  // Insert directly after the "$schema" value: `"$schema": "..."` + `,\n  "Key": value` keeps any following comma
  // valid ("..., \n "next": ...") and needs no trailing comma when $schema was the last key.
  const schema = /"\$schema"\s*:\s*"[^"]*"/.exec(text);
  if (schema) {
    const indent = /\n([ \t]*)"\$schema"/.exec(text)?.[1] ?? "  ";
    const at = schema.index + schema[0].length;
    return `${text.slice(0, at)},\n${indent}"${key}": ${valueJson}${text.slice(at)}`;
  }
  const brace = text.indexOf("{");
  const hasKeys = /"\s*:/.test(text.slice(brace + 1));
  return `${text.slice(0, brace + 1)}\n  "${key}": ${valueJson}${hasKeys ? "," : ""}${text.slice(brace + 1)}`;
}

export function previewOperational(cfg: StudioConfig, project: string, input: Partial<Record<OperationalKey, number | string>>): OperationalPreview {
  const { text, current } = readOperational(cfg, project);
  let next = text;
  const changes: OperationalPreview["changes"] = [];
  const warnings: string[] = [];

  for (const key of ["MaxIterations", "VariantsPerIteration"] as const) {
    if (input[key] == null) continue;
    const v = Number(input[key]);
    if (!Number.isInteger(v) || v < 1 || v > 10000) throw new HttpError(400, `${key} must be an integer between 1 and 10000.`);
    if (current[key] === v) continue;
    next = setTopLevel(next, key, String(v));
    changes.push({ key, before: String(current[key] ?? "(default)"), after: String(v) });
  }
  if (input.PresetTier != null) {
    const tier = String(input.PresetTier);
    if (!(TIERS as readonly string[]).includes(tier)) throw new HttpError(400, `PresetTier must be one of ${TIERS.join(", ")}.`);
    if (!current.Preset) throw new HttpError(409, "simulation.json has no top-level Preset; stage presets are edited by hand.");
    const parts = current.Preset.split(":");
    const nextPreset = [...parts.slice(0, -1), tier].join(":");
    if (nextPreset !== current.Preset) {
      next = setTopLevel(next, "Preset", JSON.stringify(nextPreset));
      changes.push({ key: "Preset", before: current.Preset, after: nextPreset });
      if (TIERS.indexOf(tier as typeof TIERS[number]) < TIERS.indexOf(tierOf(parts.at(-1) ?? "") as typeof TIERS[number])) warnings.push("Lowering the preset tier is a specification change (requirement relaxed) and makes every result Exploration-grade.");
      else warnings.push("Changing the preset tier creates a new specification version.");
    }
  }
  if (changes.some(c => c.key === "MaxIterations") && Number(input.MaxIterations) > (current.MaxIterations ?? 0))
    warnings.push("A strictly larger MaxIterations is the only change --resume accepts; anything else needs a new run.");
  // The edit must still parse and must have changed only the intended keys.
  const reparsed = parseJsonc(next) as Record<string, unknown>;
  for (const c of changes) if (String(reparsed[c.key]) !== c.after) throw new HttpError(500, `Edit of ${c.key} failed; file left unchanged.`);
  return { file: `src/projects/${project}/simulation.json`, current, changes, warnings, newText: next };
}

export function applyOperational(cfg: StudioConfig, project: string, input: Partial<Record<OperationalKey, number | string>>): OperationalPreview {
  const preview = previewOperational(cfg, project, input);
  if (preview.changes.length > 0) writeTextAtomic(simulationPath(cfg, project), preview.newText);
  return preview;
}

/** HITL checkpoint (PauseForApproval): copies the selected candidates (optionally a subset) to approved_candidates.json. */
export function approveCandidates(stepDir: string, candidateIds: string[] | null): { approved: number } {
  const selected = path.join(stepDir, "selected_candidates.json");
  if (!fs.existsSync(selected)) throw new HttpError(409, "This step is not waiting for approval (selected_candidates.json missing).");
  const collection = parseJsonc(fs.readFileSync(selected, "utf8")) as { Candidates: { CandidateId: string }[]; Approved?: boolean };
  const keep = candidateIds && candidateIds.length > 0
    ? collection.Candidates.filter(c => candidateIds.includes(c.CandidateId))
    : collection.Candidates;
  if (keep.length === 0) throw new HttpError(400, "Select at least one candidate.");
  writeTextAtomic(path.join(stepDir, "approved_candidates.json"), JSON.stringify({ ...collection, Approved: true, Candidates: keep }, null, 2));
  return { approved: keep.length };
}
