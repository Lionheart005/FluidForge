import fs from "node:fs";
import path from "node:path";
import type { NativeValuesRecord, RunData, RunDirInfo, RunStop, VariantRow } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { exists, listDirs, readJson, readText, safeJoin } from "./fsx.js";
import { HttpError, projectDir, resultsRoot } from "./projects.js";

const FIXED = new Set(["Iteration", "Variant", "Fitness", "StlPath", "MeshPath", "SimulationFailed", "Disqualified", "Feasible", "FailedStage", "FidelityLevel", "ResultGrade", "SpecVersion"]);

/** Active parameter names: the keys of ParameterBounds / BaseParameters in project.json. */
export function parameterNames(cfg: StudioConfig, project: string): string[] {
  const pj = readJson<{ ParameterBounds?: Record<string, unknown>; BaseParameters?: Record<string, unknown> }>(path.join(projectDir(cfg, project), "project.json"));
  return [...new Set([...Object.keys(pj?.ParameterBounds ?? {}), ...Object.keys(pj?.BaseParameters ?? {})])];
}

export interface ParsedCsv { header: string[]; rows: string[][] }

export function parseResultsCsv(text: string): ParsedCsv {
  const lines = text.replace(/^﻿/, "").split(/\r?\n/).filter(l => l.trim().length > 0);
  if (lines.length === 0) return { header: [], rows: [] };
  return { header: lines[0].split(";"), rows: lines.slice(1).map(l => l.split(";")) };
}

function num(s: string | undefined): number | null {
  if (s == null || s.trim() === "") return null;
  const v = Number(s);
  return Number.isFinite(v) ? v : null;
}

/** results.csv (written by SimulationContext.ExportToCsv) → typed rows. Unknown/new columns become metrics. */
export function toVariantRows(csv: ParsedCsv, parameters: string[], thumbnailFor: (id: string, fidelity: string) => string | null): { rows: VariantRow[]; columns: RunData["columns"] } {
  const pset = new Set(parameters);
  const idx = new Map(csv.header.map((h, i) => [h, i]));
  const get = (r: string[], name: string) => (idx.has(name) ? r[idx.get(name)!] : undefined);
  const objCols = csv.header.filter(h => h.startsWith("Obj_"));
  const conCols = csv.header.filter(h => h.startsWith("Con_") && h.endsWith("_Margin"));
  const parCols = csv.header.filter(h => pset.has(h));
  const metCols = csv.header.filter(h => !FIXED.has(h) && !pset.has(h) && !objCols.includes(h) && !conCols.includes(h));

  const rows: VariantRow[] = csv.rows.map(r => {
    const iteration = num(get(r, "Iteration")) ?? 0;
    const variant = num(get(r, "Variant")) ?? 0;
    const fidelity = get(r, "FidelityLevel") || "High";
    const failed = get(r, "SimulationFailed") === "1";
    const disq = get(r, "Disqualified") === "1";
    const feasible = get(r, "Feasible") === "1";
    const id = `Gen${iteration}_Var${variant}`;
    const status: VariantRow["status"] = iteration === 0 && variant === 0 ? "Baseline" : failed ? "Failed" : disq ? "Disqualified" : !feasible ? "Infeasible" : "Valid";
    const pick = (cols: string[], strip: (c: string) => string) => {
      const o: Record<string, number> = {};
      for (const c of cols) { const v = num(get(r, c)); if (v != null) o[strip(c)] = v; }
      return o;
    };
    return {
      id, iteration, variant, fidelity, status,
      failedStage: get(r, "FailedStage") || "None",
      fitness: num(get(r, "Fitness")),
      feasible,
      resultGrade: get(r, "ResultGrade") || null,
      specVersion: get(r, "SpecVersion") || null,
      stlPath: get(r, "StlPath") || "",
      thumbnail: thumbnailFor(id, fidelity),
      parameters: pick(parCols, c => c),
      objectives: pick(objCols, c => c.slice(4)),
      constraints: pick(conCols, c => c.slice(4, -"_Margin".length)),
      metrics: pick(metCols, c => c)
    };
  });
  return {
    rows,
    columns: {
      parameters: parCols,
      objectives: objCols.map(c => c.slice(4)),
      constraints: conCols.map(c => c.slice(4, -"_Margin".length)),
      metrics: metCols
    }
  };
}

/** Result directories of a project root: the root itself (single loop) and workflow/<step>/ folders. */
export function listRunDirs(root: string): RunDirInfo[] {
  const dirs: RunDirInfo[] = [];
  if (exists(path.join(root, "results.csv")) || exists(path.join(root, "effective-config.json")))
    dirs.push({ id: "", label: "single loop", relPath: ".", hasResults: exists(path.join(root, "results.csv")) });
  for (const step of listDirs(path.join(root, "workflow"))) {
    const p = path.join(root, "workflow", step);
    if (exists(path.join(p, "results.csv")) || exists(path.join(p, "effective-config.json")) || exists(path.join(p, "candidates.json")))
      dirs.push({ id: `workflow/${step}`, label: step, relPath: `workflow/${step}`, hasResults: exists(path.join(p, "results.csv")) });
  }
  return dirs;
}

/**
 * SI-5: values FluidForge actually wrote into the generated solver input, recorded per case as
 * <run dir>/native-values/<tool>_<case>.json. With a variant id only that variant's records are returned; otherwise the
 * newest record per tool (a representative sample for the Config view).
 */
export function loadNativeValues(runDir: string, variant: string | null): NativeValuesRecord[] {
  const dir = path.join(runDir, "native-values");
  if (!exists(dir)) return [];
  const files = fs.readdirSync(dir).filter(f => f.endsWith(".json"));
  const pick = variant
    ? files.filter(f => new RegExp(`(^|_)${variant.replace(/[^A-Za-z0-9_]/g, "")}(_|\\.json$)`).test(f))
    : [...new Map(files
        .map(f => ({ f, t: fs.statSync(path.join(dir, f)).mtimeMs }))
        .sort((a, b) => b.t - a.t)
        .map(x => [x.f.split("_")[0], x.f] as const)
        .reverse()).values()];
  return pick.sort().flatMap(f => {
    const rec = readJson<NativeValuesRecord>(path.join(dir, f));
    return rec ? [{ ...rec, File: f }] : [];
  });
}

export function runDirPath(root: string, id: string): string {
  if (id && !/^workflow\/[A-Za-z0-9._-]+$/.test(id)) throw new HttpError(400, `Invalid run directory '${id}'.`);
  const p = id ? safeJoin(root, id) : root;
  if (!p) throw new HttpError(400, "Invalid run directory.");
  return p;
}

/**
 * WP 7.5.5: hard resource stop of a result directory. run-info.json (single loop) wins, then the workflow-state.json of
 * the results root (Level-2 workflows), then diagnose.json. Only reported while the file still carries a StopReason
 * (a resumed run clears it).
 */
export function readRunStop(root: string, dirPath: string): RunStop | null {
  type StopFile = { StopReason?: string | null; StopMessage?: string | null; ElapsedWallTimeSeconds?: number | null };
  const pick = (file: StopFile | null, source: RunStop["source"]): RunStop | null =>
    file?.StopReason && typeof file.StopReason === "string"
      ? { reason: file.StopReason, message: file.StopMessage ?? null, elapsedWallTimeSeconds: typeof file.ElapsedWallTimeSeconds === "number" ? file.ElapsedWallTimeSeconds : null, source }
      : null;
  return pick(readJson<StopFile>(path.join(dirPath, "run-info.json")), "run-info.json")
    ?? pick(readJson<StopFile>(path.join(root, "workflow-state.json")), "workflow-state.json")
    ?? pick(readJson<StopFile>(path.join(dirPath, "diagnose.json")), "diagnose.json");
}

/** Everything the Run, Config and Pipeline views need from one result directory. Pure file reads. */
export function loadRunData(cfg: StudioConfig, project: string, source: string, dirId: string): RunData {
  const root = resultsRoot(cfg, project, source);
  const dirs = listRunDirs(root);
  const dir = dirs.find(d => d.id === dirId) ?? dirs.find(d => d.hasResults) ?? dirs[0];
  if (!dir) throw new HttpError(404, `No results for ${project} (${source || "local"}).`);
  const p = runDirPath(root, dir.id);
  const csvText = readText(path.join(p, "results.csv"));
  const thumbDir = path.join(p, "thumbnails");
  const thumbs = new Set(fs.existsSync(thumbDir) ? fs.readdirSync(thumbDir) : []);
  const prefix = dir.id ? `${dir.id}/` : "";
  const parsed = csvText ? toVariantRows(parseResultsCsv(csvText), parameterNames(cfg, project), (id, fidelity) => {
    const name = fidelity === "High" ? `${id}.png` : `${id}_${fidelity}.png`;
    return thumbs.has(name) ? `${prefix}thumbnails/${name}` : null;
  }) : { rows: [], columns: { parameters: [], objectives: [], constraints: [], metrics: [] } };
  const effectiveConfig = readJson<Record<string, unknown>>(path.join(p, "effective-config.json"));
  return {
    source: source || "local",
    dir,
    columns: parsed.columns,
    rows: parsed.rows,
    diagnose: readJson(path.join(p, "diagnose.json")),
    presetDiff: readJson(path.join(p, "preset-diff.json")),
    effectiveConfig,
    specHistory: readJson(path.join(p, "spec-history.json")),
    pareto: readJson(path.join(p, "pareto_front.json")),
    specPause: readJson(path.join(p, "spec-pause.json")),
    resultGrade: (effectiveConfig?.ResultGrade as string | undefined) ?? null,
    stop: readRunStop(root, p)
  };
}

/** Workflow graph + live state for the pipeline view (workflow-graph.json from --explain-workflow or a run). */
export function loadPipeline(cfg: StudioConfig, project: string, source: string) {
  const root = resultsRoot(cfg, project, source);
  const graph = readJson<Record<string, unknown>>(path.join(root, "workflow-graph.json"));
  const state = readJson<Record<string, unknown>>(path.join(root, "workflow-state.json"));
  const nodeDetails: Record<string, { effectiveConfig: unknown; presetDiff: unknown; candidates: number | null; approvalPending: boolean }> = {};
  for (const step of listDirs(path.join(root, "workflow"))) {
    const p = path.join(root, "workflow", step);
    const candidates = readJson<{ Candidates?: unknown[]; Approved?: boolean }>(path.join(p, "candidates.json"));
    nodeDetails[step] = {
      effectiveConfig: readJson(path.join(p, "effective-config.json")),
      presetDiff: readJson(path.join(p, "preset-diff.json")),
      candidates: candidates?.Candidates ? candidates.Candidates.length : null,
      approvalPending: exists(path.join(p, "selected_candidates.json")) && !exists(path.join(p, "approved_candidates.json"))
    };
  }
  const single = readJson<Record<string, unknown>>(path.join(root, "effective-config.json"));
  return { graph, state, nodeDetails, singleLoopConfig: single, root: path.relative(cfg.repoRoot, root).replace(/\\/g, "/") };
}
