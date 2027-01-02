import fs from "node:fs";
import path from "node:path";
import { Hono } from "hono";
import type { Context } from "hono";
import type { BriefPrinter, InspectionParameterStrip, InspectionView, ProjectBrief, ResultsImage, ResultsSummary, ResultsWorkflowStep, RunData, SyncStatus } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { ATTACHMENT_TYPES, attachmentChanges, attachmentPath, deleteAttachmentFile, storeAttachment } from "./attachments.js";
import { checkLock, emptyBrief, lockHash, persistBrief, PHYSICS_INTENTS, readBrief, readLock, signOff, writeBrief } from "./brief.js";
import { exists, listDirs, nowUtc, readJson, readText, safeJoin } from "./fsx.js";
import { headCommit } from "./git.js";
import { adoptIntoRegister } from "./register.js";
import { acceptResults } from "./resultWatch.js";
import { readFemSummary, readPrintSheet } from "./results.js";
import { acceptOtherProjects } from "./localChanges.js";
import { isScope, MAX_NOTE_LENGTH, setAck, trustReport } from "./trust.js";
import { buildLogbook } from "./logbook.js";
import { recordDecision, type Decision } from "./approvals.js";
import { applyOperational, approveCandidates, previewOperational, readOperational } from "./operational.js";
import { controlRoomDir, HttpError, listProjects, projectDir, resultsRoot, syncedServers } from "./projects.js";
import { initialBuildPrompt, refinementPrompt } from "./prompts.js";
import { createProject } from "./newProject.js";
import { allPrinters, deleteOwnPrinter, printerNotices, saveOwnPrinter } from "./printers.js";
import { PROJECT_TEMPLATES, TEMPLATE_FOR_INTENT } from "../../shared/templates.js";
import { DEFAULT_DESIGN_FREEDOM } from "../../shared/designFreedom.js";
import { isFormerPresetName, TOPOOPT_PRESETS } from "../../shared/presets.js";
import { listRunDirs, loadNativeValues, loadPipeline, loadRunData, runDirPath } from "./runs.js";
import { runStatus, startRun, stopRun } from "./runControl.js";
import { SchemaRegistry } from "./schemas.js";
import { loadState, saveState } from "./state.js";
import { SshTransport, type SyncTransport } from "./sync/transports.js";
import { localDeployHash } from "./sync/deployHash.js";

function safeDeployHash(repoRoot: string): string | null {
  try { return localDeployHash(repoRoot); } catch { return null; }
}

const CONTENT_TYPES: Record<string, string> = {
  ".png": "image/png", ".svg": "image/svg+xml", ".json": "application/json", ".stl": "model/stl", ".md": "text/markdown; charset=utf-8",
  ".csv": "text/csv; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".html": "text/html; charset=utf-8",
  ".woff2": "font/woff2", ".woff": "font/woff", ".ico": "image/x-icon"
};

// ---- Results tab: AI results overview + raster images -----------------------------------------------------------------------

/** Raster images only. SVG is deliberately NOT served here (it can carry script). */
const RESULT_IMAGE_TYPES: Record<string, string> = { ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".webp": "image/webp" };
const MAX_RESULT_IMAGES = 40;
const MAX_IMAGE_BYTES = 25 * 1024 * 1024;
const MAX_SUMMARY_BYTES = 512 * 1024;
const MAX_IMAGE_SCAN = 5000;
const SKIP_IMAGE_DIRS = new Set(["thumbnails", "native-values", "node_modules", ".git"]);

const toRel = (cfg: StudioConfig, p: string) => path.relative(cfg.repoRoot, p).replace(/\\/g, "/");
const asString = (v: unknown): string | null => (typeof v === "string" && v.length > 0 ? v : null);
const asNumber = (v: unknown): number | null => (typeof v === "number" && Number.isFinite(v) ? v : null);
const realOrNull = (p: string): string | null => { try { return fs.realpathSync(p); } catch { return null; } };

/** The file as a real regular file whose resolved path (symlinks followed) stays below the resolved `root`; else null. */
function regularFileInside(root: string, file: string): fs.Stats | null {
  const realRoot = realOrNull(root);
  const realFile = realOrNull(file);
  if (!realRoot || !realFile || !realFile.startsWith(realRoot + path.sep)) return null;
  try { const st = fs.statSync(realFile); return st.isFile() ? st : null; } catch { return null; }
}

/** Magic bytes: a text file renamed to .png is not served as an image. */
function matchesImageType(buf: Buffer, ext: string): boolean {
  if (ext === ".png") return buf.length >= 8 && buf.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  if (ext === ".jpg" || ext === ".jpeg") return buf.length >= 3 && buf[0] === 0xff && buf[1] === 0xd8 && buf[2] === 0xff;
  if (ext === ".webp") return buf.length >= 12 && buf.subarray(0, 4).toString("latin1") === "RIFF" && buf.subarray(8, 12).toString("latin1") === "WEBP";
  return false;
}

function readCapped(file: string, size: number, cap: number): { text: string; truncated: boolean } | null {
  try {
    const fd = fs.openSync(file, "r");
    try {
      const buf = Buffer.alloc(Math.min(size, cap));
      const n = fs.readSync(fd, buf, 0, buf.length, 0);
      return { text: buf.subarray(0, n).toString("utf8").replace(/^\uFEFF/, ""), truncated: size > cap };
    } finally { fs.closeSync(fd); }
  } catch { return null; }
}

function seconds(from: unknown, to: unknown): number | null {
  const a = typeof from === "string" ? Date.parse(from) : NaN;
  const b = typeof to === "string" ? Date.parse(to) : NaN;
  return Number.isFinite(a) && Number.isFinite(b) && b >= a ? Math.round((b - a) / 1000) : null;
}

// ---- WP 7.5.3 individual inspection views ------------------------------------------------------------------------
const VIEW_LABELS: Record<string, string> = { top: "Top view", front: "Front view", side: "Side view", iso: "Isometric", section: "Cross-section" };
const VIEW_ORDER = Object.keys(VIEW_LABELS);
const INSPECTION_PNG = /^[A-Za-z0-9_.-]+\.png$/;

/** `inspection/<file>` when `file` is a plain PNG regular file directly in `dir` (no folders, no symlinks, no traversal). */
function inspectionFile(dir: string, file: unknown): string | null {
  if (typeof file !== "string" || !INSPECTION_PNG.test(file) || file.startsWith(".")) return null;
  const full = safeJoin(dir, file);
  try {
    if (!full) return null;
    const st = fs.lstatSync(full);
    return !st.isSymbolicLink() && st.isFile() ? `inspection/${file}` : null;
  } catch { return null; }
}

/** Views listed in the summary (`Views`), else the `view_*.png` files found in the folder; only existing files. */
export function inspectionViews(dir: string, summary: Record<string, any> | null): InspectionView[] {
  const out: InspectionView[] = [];
  const seen = new Set<string>();
  const add = (id: string, label: string, file: unknown) => {
    const rel = inspectionFile(dir, file);
    if (rel && !seen.has(rel)) { seen.add(rel); out.push({ id, label, path: rel }); }
  };
  if (Array.isArray(summary?.Views))
    for (const v of summary!.Views) if (v && typeof v.Id === "string") add(v.Id, typeof v.Label === "string" ? v.Label : VIEW_LABELS[v.Id] ?? v.Id, v.File);
  if (out.length === 0) {
    let names: string[] = [];
    try { names = fs.readdirSync(dir).filter(n => /^view_[A-Za-z0-9_]+\.png$/.test(n)); } catch { /* no inspection folder */ }
    const rank = (n: string) => { const i = VIEW_ORDER.indexOf(n.slice(5, -4)); return i < 0 ? VIEW_ORDER.length : i; };
    for (const n of names.sort((a, b) => rank(a) - rank(b) || (a < b ? -1 : 1))) {
      const id = n.slice(5, -4);
      add(id, VIEW_LABELS[id] ?? id, n);
    }
  }
  return out;
}

/** Per-parameter strip images listed in the summary (`ParameterStrips`); only existing files. */
export function inspectionParameterStrips(dir: string, summary: Record<string, any> | null): InspectionParameterStrip[] {
  if (!Array.isArray(summary?.ParameterStrips)) return [];
  const out: InspectionParameterStrip[] = [];
  for (const s of summary!.ParameterStrips) {
    if (!s || typeof s.Parameter !== "string") continue;
    const rel = inspectionFile(dir, s.File);
    if (rel) out.push({ parameter: s.Parameter, unit: typeof s.Unit === "string" && s.Unit ? s.Unit : null, path: rel });
  }
  return out;
}

/** Image files below `dir` (recursive, no symlinks, no thumbnail folders), `scanned` counts every candidate seen. */
function collectImages(dir: string, ref: (rel: string) => string, area: ResultsImage["area"], recursive: boolean, out: ResultsImage[], state: { scanned: number }): void {
  const walk = (d: string, rel: string, depth: number) => {
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(d, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1)); } catch { return; }
    for (const e of entries) {
      if (state.scanned >= MAX_IMAGE_SCAN) return;
      const relPath = rel ? `${rel}/${e.name}` : e.name;
      if (e.isSymbolicLink()) continue; // never follow links while listing
      if (e.isDirectory()) { if (recursive && depth < 6 && !SKIP_IMAGE_DIRS.has(e.name)) walk(path.join(d, e.name), relPath, depth + 1); continue; }
      if (!e.isFile() || !RESULT_IMAGE_TYPES[path.extname(e.name).toLowerCase()]) continue;
      state.scanned++;
      try {
        const st = fs.statSync(path.join(d, e.name));
        out.push({ ref: ref(relPath), name: e.name, area, sizeBytes: st.size, updatedAt: st.mtime.toISOString() });
      } catch { /* vanished while listing */ }
    }
  };
  walk(dir, "", 0);
}

/**
 * Facts for the Results tab, all read from files that exist already (never computed by an LLM): the project summary
 * markdown, workflow-state.json, results.csv, spec-history.json, summary.json and the result images. Every part is
 * tolerant: a missing or unreadable file only leaves that part empty.
 */
function buildResultsSummary(cfg: StudioConfig, project: string, source: string): ResultsSummary {
  const projDir = projectDir(cfg, project);
  const root = resultsRoot(cfg, project, source);

  // Summary markdown, clearly prioritised: design_summary.md of the project, then of the results folder, then
  // results_summary.md and summary.md (results folder before project folder).
  const candidates: { file: string; base: string }[] = [
    { file: path.join(projDir, "design_summary.md"), base: projDir },
    { file: path.join(root, "design_summary.md"), base: root },
    { file: path.join(root, "results_summary.md"), base: root },
    { file: path.join(projDir, "results_summary.md"), base: projDir },
    { file: path.join(root, "summary.md"), base: root },
    { file: path.join(projDir, "summary.md"), base: projDir }
  ];
  let summary: ResultsSummary["summary"] = null;
  const otherSummaries: ResultsSummary["otherSummaries"] = [];
  for (const c of candidates) {
    const st = regularFileInside(c.base, c.file);
    if (!st) continue;
    if (!summary) {
      const read = readCapped(c.file, st.size, MAX_SUMMARY_BYTES);
      if (read && read.text.trim().length > 0) { summary = { sourcePath: toRel(cfg, c.file), updatedAt: st.mtime.toISOString(), markdown: read.text, truncated: read.truncated }; continue; }
    }
    otherSummaries.push({ sourcePath: toRel(cfg, c.file), updatedAt: st.mtime.toISOString() });
  }

  // Workflow steps and durations.
  const wsFile = path.join(root, "workflow-state.json");
  const ws = readJson<Record<string, unknown>>(wsFile);
  const workflow: ResultsSummary["workflow"] = ws && typeof ws === "object" ? {
    sourcePath: toRel(cfg, wsFile),
    name: asString(ws.WorkflowName), overallStatus: asString(ws.OverallStatus),
    startedUtc: asString(ws.StartedUtc), updatedUtc: asString(ws.UpdatedUtc),
    totalDurationSec: seconds(ws.StartedUtc, ws.UpdatedUtc),
    steps: (Array.isArray(ws.Steps) ? ws.Steps : []).filter((s): s is Record<string, unknown> => !!s && typeof s === "object").map((s): ResultsWorkflowStep => ({
      id: asString(s.StepId) ?? "?", type: asString(s.StepType), status: asString(s.Status) ?? "Unknown",
      durationSec: seconds(s.StartedUtc, s.FinishedUtc), startedUtc: asString(s.StartedUtc), finishedUtc: asString(s.FinishedUtc),
      inputCount: asNumber(s.InputCandidateCount), outputCount: asNumber(s.OutputCandidateCount), error: asString(s.ErrorMessage)
    }))
  } : null;

  // results.csv (first result directory that has one) and spec-history.json.
  let run: ResultsSummary["metrics"]["run"] = null;
  let spec: ResultsSummary["metrics"]["spec"] = null;
  try {
    const primary = listRunDirs(root).find(d => d.hasResults);
    if (!primary) throw new Error("no result directory with results.csv");
    const data = loadRunData(cfg, project, source, primary.id);
    const rows = data.rows;
    if (rows.length > 0) {
      const valid = rows.filter(r => r.status === "Valid");
      const best = valid.filter(r => r.fitness != null).sort((a, b) => (b.fitness as number) - (a.fitness as number))[0] ?? null;
      run = {
        sourcePath: toRel(cfg, path.join(root, data.dir.relPath, "results.csv")),
        evaluations: rows.length, valid: valid.length, feasible: rows.filter(r => r.feasible).length, failed: rows.filter(r => r.status === "Failed").length,
        bestFitness: best?.fitness ?? null, bestId: best?.id ?? null
      };
    }
    const sh = data.specHistory as { CurrentVersion?: unknown; Outcome?: { Classification?: unknown } | null; Versions?: unknown } | null;
    if (sh && typeof sh === "object") {
      spec = {
        sourcePath: toRel(cfg, path.join(root, data.dir.relPath, "spec-history.json")),
        currentVersion: asString(sh.CurrentVersion), outcome: asString(sh.Outcome?.Classification), versions: Array.isArray(sh.Versions) ? sh.Versions.length : null
      };
    }
  } catch { /* no result directory or unreadable files: leave both parts empty */ }

  // summary.json: top-level scalar entries only (the file has no fixed schema).
  const sjFile = path.join(root, "summary.json");
  const sj = readJson<Record<string, unknown>>(sjFile);
  const summaryJson: ResultsSummary["metrics"]["summaryJson"] = sj && typeof sj === "object" && !Array.isArray(sj)
    ? { sourcePath: toRel(cfg, sjFile), entries: Object.entries(sj).filter(([, v]) => ["string", "number", "boolean"].includes(typeof v)).slice(0, 16).map(([key, v]) => ({ key, value: String(v) })) }
    : null;

  // Images: <project>/media/*.{png,jpg,jpeg,webp} first, then results/<project>/**.
  const found: ResultsImage[] = [];
  const state = { scanned: 0 };
  collectImages(path.join(projDir, "media"), rel => `media/${rel}`, "media", false, found, state);
  const mediaCount = found.length;
  collectImages(root, rel => `results/${rel}`, "results", true, found, state);
  const media = found.slice(0, mediaCount).sort((a, b) => b.updatedAt.localeCompare(a.updatedAt) || a.ref.localeCompare(b.ref));
  const results = found.slice(mediaCount).sort((a, b) => b.updatedAt.localeCompare(a.updatedAt) || a.ref.localeCompare(b.ref));
  const all = [...media, ...results];

  return {
    project, summary, otherSummaries, workflow, metrics: { run, spec, summaryJson },
    images: all.slice(0, MAX_RESULT_IMAGES), imagesTruncated: all.length > MAX_RESULT_IMAGES || state.scanned >= MAX_IMAGE_SCAN,
    hasResultsDir: exists(root),
    printSheet: readPrintSheet(root, p => toRel(cfg, p)),
    femSummary: readFemSummary(root, p => toRel(cfg, p))
  };
}

/** Builds the Control Room HTTP API. All state lives in the repository files; the API is a thin, testable layer. */
export function createApp(cfg: StudioConfig) {
  const app = new Hono();
  const schemas = new SchemaRegistry(cfg.schemasDir);
  const transport: SyncTransport = cfg.transport ?? new SshTransport(cfg.remoteDir);
  const syncStatus: SyncStatus = { running: false, lastResult: null };

  app.onError((err, c) => {
    const status = err instanceof HttpError ? err.status : 500;
    return c.json({ error: err.message }, status as 400);
  });

  const allRuns = (project: string, source: string): RunData[] => {
    const root = resultsRoot(cfg, project, source);
    return listRunDirs(root).filter(d => d.hasResults).map(d => loadRunData(cfg, project, source, d.id));
  };
  const src = (c: Context) => c.req.query("source") || "local";

  app.get("/api/health", c => c.json({ ok: true, repoRoot: cfg.repoRoot, transport: transport.name, time: nowUtc() }));

  app.get("/api/projects", c => c.json(listProjects(cfg)));

  // ---- K3 new project from a template (FluidForge --new-project) --------------------------------------------------
  app.get("/api/templates", c => c.json({
    templates: PROJECT_TEMPLATES.filter(t => exists(path.join(cfg.projectsDir, t.folder))),
    templateForIntent: TEMPLATE_FOR_INTENT,
    physicsIntents: PHYSICS_INTENTS
  }));

  app.post("/api/projects", async c => {
    const body = (await c.req.json().catch(() => ({}))) as { name?: string; template?: string; private?: boolean };
    return c.json(await createProject(cfg, body), 201);
  });

  // Tested presets from schemas/simulation.schema.json (generated from SimulationPresets), material presets from the
  // FEM material library source, optimizer names from OptimizationAlgorithmFactory. Read as data, never executed.
  // SI-5: where every OpenFOAM / CalculiX / Gmsh setting ends up (generated by --export-schemas).
  app.get("/api/native-map", c => c.json(readJson(path.join(cfg.schemasDir, "native-keywords.json")) ?? {}));

  app.get("/api/catalog", c => {
    const sim = readJson<{ properties?: { Preset?: { enum?: string[] } } }>(path.join(cfg.schemasDir, "simulation.schema.json"));
    // WP 7.5-FEM.3C: former names (Fem:StaticLinear:*) stay in the schema for old projects but are not offered again
    const presets = (sim?.properties?.Preset?.enum ?? []).filter(p => p.split(":").length === 3 && !isFormerPresetName(p));
    const lib = readText(path.join(cfg.repoRoot, "src", "FluidForge", "Solvers", "Fem", "MaterialLibrary.cs")) ?? "";
    const materials = [...new Set([...lib.matchAll(/new\("([A-Za-z0-9_]+)",\s*[0-9]/g)].map(m => m[1]))];
    return c.json({
      simulationPresets: presets.filter(p => !p.startsWith("Fem:")),
      femPresets: presets.filter(p => p.startsWith("Fem:")),
      // native grower accuracy presets of a TopologyOptimize step (workflow.json "Preset")
      topoOptPresets: [...TOPOOPT_PRESETS],
      materials,
      optimizers: ["Bayes", "BoTorch", "Pymoo", "IdwBaseline", "Rsm", "ExternalPython"],
      physicsIntents: PHYSICS_INTENTS,
      // WP 7.5.4: servers results were synced from (SSH aliases) for the guided "Target machine" selector.
      servers: listDirs(cfg.syncDir).sort()
    });
  });

  // ---- WP 7.5.4 printer presets: typed catalog + own printers in <stateDir>/printers.json (outside the repository) --
  app.get("/api/printers", c => c.json(allPrinters(cfg)));

  app.post("/api/printers", async c => {
    const body = (await c.req.json().catch(() => ({}))) as { Name?: string; Printer?: BriefPrinter };
    return c.json({ printer: saveOwnPrinter(cfg, body), ...allPrinters(cfg) }, 201);
  });

  app.delete("/api/printers/:id", c => {
    if (!deleteOwnPrinter(cfg, c.req.param("id"))) throw new HttpError(404, "No own printer with this id (catalog printers cannot be deleted).");
    return c.json(allPrinters(cfg));
  });

  app.get("/api/projects/:p/overview", async c => {
    const p = c.req.param("p");
    const projDir = projectDir(cfg, p);
    const source = src(c);
    const root = resultsRoot(cfg, p, source);
    const dirs = listRunDirs(root);
    const primary = dirs.find(d => d.hasResults);
    const run = primary ? loadRunData(cfg, p, source, primary.id) : null;
    const state = readJson<{ OverallStatus?: string }>(path.join(root, "workflow-state.json"));
    // Single-loop runs have no workflow-state.json: run-info.json carries running / completed / aborted.
    const info = primary ? readJson<{ Status?: string; Source?: { Commit?: string | null; Branch?: string | null; DeployHash?: string | null; DeployedAt?: string | null; UncommittedChanges?: string } }>(path.join(runDirPath(root, primary.id), "run-info.json")) : null;
    const infoState = info?.Status === "completed" ? "Completed" : info?.Status === "aborted" ? "Failed" : info?.Status === "running" ? "Running" : null;
    const pause = dirs.map(d => readJson<{ State: string; SpecVersion: string }>(path.join(runDirPath(root, d.id), "spec-pause.json"))).find(Boolean) ?? null;
    const brief = readBrief(cfg, p);
    const lock = readLock(cfg, p);
    return c.json({
      project: p,
      sources: ["local", ...syncedServers(cfg, p).map(s => `server:${s}`)],
      runDirs: dirs,
      brief: !!brief,
      lock: !!lock,
      policy: lock?.SpecChangePolicy ?? brief?.SpecChangePolicy ?? "Autonomous",
      resultGrade: run?.resultGrade ?? null,
      specVersion: run?.specHistory?.CurrentVersion ?? null,
      outcome: run?.specHistory?.Outcome?.Classification ?? null,
      runState: pause ? (pause.State === "Rejected" ? "Rejected" : "PausedForApproval") : state?.OverallStatus ?? infoState ?? (run ? (run.rows.length > 0 ? "HasResults" : "Empty") : "NoResults"),
      syncInfo: readJson(path.join(root, ".sync-info.json")),
      control: runStatus(cfg, p),
      lastVisit: loadState(cfg).lastVisit[p] ?? null,
      // 7.5.6 guided workflow: cheap file-existence flags for the Pre-Flight step indicator.
      hasInspection: exists(path.join(cfg.resultsDir, p, "inspection", "inspection-summary.json")),
      hasDesignSummary: exists(path.join(projDir, "design_summary.md")),
      // K1: which code produced the shown results (run-info.json) next to the local tree the integrity badge checks.
      code: {
        run: info?.Source ? {
          commit: info.Source.Commit ?? null, branch: info.Source.Branch ?? null, deployHash: info.Source.DeployHash ?? null,
          deployedAt: info.Source.DeployedAt ?? null, uncommitted: info.Source.UncommittedChanges ?? "unknown"
        } : null,
        local: { commit: await headCommit(cfg.repoRoot), deployHash: safeDeployHash(cfg.repoRoot) }
      }
    });
  });

  // ---- 6B.1 independent trust verifier ------------------------------------------------------------------------------
  app.get("/api/projects/:p/integrity", async c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    return c.json(await trustReport(cfg, p));
  });

  // Local acknowledgement of one Core Integrity breach ("accepted / intact"). Stored outside the repository (stateDir) and
  // bound to the fingerprint of the exact state the client saw: when the file, its diff or the commit changes, the
  // acknowledgement lapses. Reopening (accepted: false) needs no fingerprint.
  app.post("/api/projects/:p/integrity/ack", async c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const body = (await c.req.json().catch(() => null)) as { path?: unknown; scope?: unknown; fingerprint?: unknown; accepted?: unknown; note?: unknown } | null;
    if (!body || typeof body.path !== "string" || body.path.length === 0 || body.path.length > 1024 || body.path.includes("\0"))
      throw new HttpError(400, "path (string) is required.");
    if (!isScope(body.scope)) throw new HttpError(400, "scope must be 'workingTree' or 'committedSinceBaseline'.");
    if (typeof body.accepted !== "boolean") throw new HttpError(400, "accepted (boolean) is required.");
    if (body.note != null && (typeof body.note !== "string" || body.note.length > MAX_NOTE_LENGTH)) throw new HttpError(400, `note must be a string of at most ${MAX_NOTE_LENGTH} characters.`);
    const note = typeof body.note === "string" ? body.note.trim() : "";
    const wanted = body.path.replace(/\\/g, "/");

    if (body.accepted) {
      if (typeof body.fingerprint !== "string" || body.fingerprint.length === 0) throw new HttpError(400, "fingerprint (string) is required to accept.");
      const report = await trustReport(cfg, p);
      const entry = [...report.modified, ...report.committedSinceBaseline].find(m => m.scope === body.scope && m.path.replace(/\\/g, "/") === wanted);
      if (!entry) throw new HttpError(404, `${body.path} is not a current breach (${body.scope}); nothing to accept.`);
      if (!entry.fingerprint) throw new HttpError(409, "Too many changed paths: this one cannot be accepted individually. Review the changes first.");
      if (entry.fingerprint !== body.fingerprint) throw new HttpError(409, `${body.path} changed since you reviewed it. Reload the integrity report and review it again.`);
      setAck(cfg, p, { path: entry.path, scope: body.scope, fingerprint: entry.fingerprint, accepted: true, note });
    } else {
      setAck(cfg, p, { path: wanted, scope: body.scope, accepted: false });
    }
    return c.json(await trustReport(cfg, p));
  });

  // K2/K5: the engineer reviewed lock, approvals and result changes the register does not know and accepts them.
  app.post("/api/projects/:p/register/adopt", async c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    adoptIntoRegister(cfg, p, readLock(cfg, p), lockHash);
    acceptResults(cfg, p);
    acceptOtherProjects(cfg, p);
    return c.json(await trustReport(cfg, p));
  });

  app.get("/api/projects/:p/lock-check", c => {
    const p = c.req.param("p");
    const runs = allRuns(p, src(c));
    const run = runs.find(r => r.dir.id === (c.req.query("dir") ?? "")) ?? runs[0] ?? null;
    return c.json(checkLock(cfg, p, run?.effectiveConfig ?? null, run?.presetDiff ?? null));
  });

  // ---- 6B.2 brief, sign-off, prompts ------------------------------------------------------------------------------
  app.get("/api/projects/:p/brief", c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const brief = readBrief(cfg, p);
    const agentBrief = readText(path.join(controlRoomDir(cfg, p), "AGENT_BRIEF.md"));
    const lock = readLock(cfg, p);
    return c.json({
      brief: brief ?? emptyBrief(p, c.req.query("intent")), saved: !!brief, lock, agentBrief, physicsIntents: PHYSICS_INTENTS,
      attachmentChanges: lock ? attachmentChanges(cfg, p, lock.Attachments ?? []) : []
    });
  });

  app.put("/api/projects/:p/brief", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json()) as ProjectBrief;
    const { brief, problems } = writeBrief(cfg, schemas, p, body);
    if (problems.length > 0) return c.json({ brief, problems }, 422);
    return c.json({ brief, problems });
  });

  // ---- SI-7 brief attachments (documents, images, drawings; never in git, never on the server) -------------------
  app.post("/api/projects/:p/attachments", async c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const brief = readBrief(cfg, p);
    if (!brief) throw new HttpError(409, "Save the brief once before adding attachments (they are part of the brief).");
    const form = await c.req.parseBody({ all: true });
    const files = ([] as unknown[]).concat(form["file"] ?? []).filter((f): f is File => typeof f === "object" && f !== null && "arrayBuffer" in f);
    if (files.length === 0) throw new HttpError(400, "No file in the upload (form field 'file').");
    const one = (v: unknown) => (Array.isArray(v) ? v[0] : v) as string | undefined;
    const added = [];
    for (const f of files) {
      const entry = storeAttachment(cfg, p, f.name, Buffer.from(await f.arrayBuffer()),
        { kind: one(form["kind"]) ?? null, description: one(form["description"]) ?? null, binding: one(form["binding"]) === "true" });
      added.push(entry);
    }
    const { brief: saved, problems } = persistBrief(cfg, schemas, p, { ...brief, Attachments: [...(brief.Attachments ?? []), ...added] });
    if (problems.length > 0) {
      for (const a of added) deleteAttachmentFile(cfg, p, a.File);
      return c.json({ problems }, 422);
    }
    return c.json({ added, attachments: saved.Attachments ?? [] });
  });

  app.delete("/api/projects/:p/attachments/:file", c => {
    const p = c.req.param("p");
    const file = c.req.param("file");
    const brief = readBrief(cfg, p);
    attachmentPath(cfg, p, file); // validates the name
    deleteAttachmentFile(cfg, p, file);
    if (!brief) return c.json({ attachments: [] });
    const { brief: saved, problems } = persistBrief(cfg, schemas, p, { ...brief, Attachments: (brief.Attachments ?? []).filter(a => a.File !== file) });
    if (problems.length > 0) return c.json({ problems }, 422);
    return c.json({ attachments: saved.Attachments ?? [] });
  });

  app.get("/api/projects/:p/attachments/:file", c => {
    const p = c.req.param("p");
    const file = attachmentPath(cfg, p, c.req.param("file"));
    const ext = path.extname(file).toLowerCase();
    const type = ATTACHMENT_TYPES[ext];
    if (!type) throw new HttpError(400, "File type not served.");
    if (!exists(file) || !fs.statSync(file).isFile()) throw new HttpError(404, "Not found.");
    const inline = [".pdf", ".png", ".jpg", ".jpeg", ".svg", ".txt", ".md", ".csv", ".stl"].includes(ext);
    const headers: Record<string, string> = {
      "Content-Type": type.contentType, "Cache-Control": "no-cache", "X-Content-Type-Options": "nosniff",
      "Content-Disposition": `${inline ? "inline" : "attachment"}; filename="${path.basename(file)}"`
    };
    if (ext === ".svg") headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    return new Response(new Uint8Array(fs.readFileSync(file)), { headers });
  });

  app.post("/api/projects/:p/signoff", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json().catch(() => ({}))) as { by?: string };
    const { lock, problems } = await signOff(cfg, schemas, p, body.by ?? null);
    if (problems.length > 0) return c.json({ lock, problems }, 422);
    return c.json({ lock, problems });
  });

  app.get("/api/projects/:p/prompts", c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const runs = allRuns(p, src(c));
    const run = runs.find(r => r.dir.id === (c.req.query("dir") ?? "")) ?? runs[0] ?? null;
    return c.json({ initial: initialBuildPrompt(p), refinement: refinementPrompt(p, run, c.req.query("note") ?? "") });
  });

  // ---- 6B.3 pre-flight & pipeline ---------------------------------------------------------------------------------
  app.get("/api/projects/:p/preflight", c => {
    const p = c.req.param("p");
    const dir = projectDir(cfg, p);
    const inspection = path.join(cfg.resultsDir, p, "inspection");
    const summary = readJson<Record<string, any>>(path.join(inspection, "inspection-summary.json"));
    const brief = readBrief(cfg, p);
    return c.json({
      designSummary: readText(path.join(dir, "design_summary.md")),
      inspection: {
        sheet: exists(path.join(inspection, "inspection-sheet.png")) ? "inspection/inspection-sheet.png" : null,
        strip: exists(path.join(inspection, "parameter-strip.png")) ? "inspection/parameter-strip.png" : null,
        summary,
        renderedUtc: exists(path.join(inspection, "inspection-sheet.png")) ? fs.statSync(path.join(inspection, "inspection-sheet.png")).mtime.toISOString() : null,
        views: inspectionViews(inspection, summary),
        parameterStrips: inspectionParameterStrips(inspection, summary)
      },
      designFreedom: brief?.DesignFreedom ?? DEFAULT_DESIGN_FREEDOM, // read-only: an old brief is never rewritten
      printer: brief?.Printer ?? null,
      printerNotices: printerNotices(brief?.Printer, summary, readJson<Record<string, unknown>>(path.join(dir, "workflow.json"))),
      command: `dotnet run --project src/FluidForge -- ${p} --preflight`
    });
  });

  app.get("/api/projects/:p/pipeline", c => c.json(loadPipeline(cfg, c.req.param("p"), src(c))));

  // ---- 6B.4 run monitoring & controls -----------------------------------------------------------------------------
  app.get("/api/projects/:p/run", c => {
    const p = c.req.param("p");
    return c.json(loadRunData(cfg, p, src(c), c.req.query("dir") ?? ""));
  });

  // SI-5: values as written into the generated solver input (per variant, or the newest record per tool).
  app.get("/api/projects/:p/native-values", c => {
    const p = c.req.param("p");
    const variant = c.req.query("variant") || null;
    if (variant && !/^Gen\d+_Var\d+$/.test(variant)) throw new HttpError(400, "Invalid variant id.");
    return c.json(loadNativeValues(runDirPath(resultsRoot(cfg, p, src(c)), c.req.query("dir") ?? ""), variant));
  });

  app.get("/api/projects/:p/control", c => c.json(runStatus(cfg, c.req.param("p"))));

  app.post("/api/projects/:p/control/start", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json()) as { target: "local" | "server"; server?: string; resume?: boolean; acknowledgeCoreModified?: boolean };
    const integrity = await trustReport(cfg, p);
    // `launchBlocked` is false for verified / attention and when every breach was accepted locally (trust.ts) and nothing
    // else is red; `status` and `message` stay the raw git result either way.
    const blocked = integrity.launchBlocked ?? (integrity.status !== "verified" && integrity.status !== "attention");
    if (blocked && !body.acknowledgeCoreModified) {
      const stale = [...integrity.modified, ...integrity.committedSinceBaseline].filter(m => m.ackStale).length;
      throw new HttpError(409, `${integrity.message}. Review the listed paths and acknowledge explicitly to launch anyway.${stale > 0 ? ` ${stale} earlier acceptance(s) lapsed because the file or commit changed.` : ""}`);
    }
    return c.json(await startRun(cfg, p, { target: body.target === "server" ? "server" : "local", server: body.server, resume: !!body.resume }));
  });

  app.post("/api/projects/:p/control/stop", async c => c.json(await stopRun(cfg, c.req.param("p"))));

  app.get("/api/projects/:p/operational", c => {
    const p = c.req.param("p");
    return c.json({ current: readOperational(cfg, p).current });
  });

  app.post("/api/projects/:p/operational/preview", async c => {
    const preview = previewOperational(cfg, c.req.param("p"), await c.req.json());
    return c.json({ ...preview, newText: undefined });
  });

  app.post("/api/projects/:p/operational/apply", async c => {
    const preview = applyOperational(cfg, c.req.param("p"), await c.req.json());
    return c.json({ ...preview, newText: undefined });
  });

  app.post("/api/projects/:p/hitl/approve", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json()) as { step: string; candidateIds?: string[] };
    const root = resultsRoot(cfg, p, "local");
    return c.json(approveCandidates(runDirPath(root, `workflow/${body.step}`), body.candidateIds ?? null));
  });

  app.post("/api/sync", async c => {
    const body = (await c.req.json()) as { server: string; project: string };
    projectDir(cfg, body.project);
    if (!/^[A-Za-z0-9._@-]{1,64}$/.test(body.server ?? "")) throw new HttpError(400, "Server name required (ssh host alias).");
    if (syncStatus.running) throw new HttpError(409, "A sync is already running.");
    syncStatus.running = true;
    try {
      const target = path.join(cfg.syncDir, body.server, body.project);
      const res = await transport.pull(body.server, body.project, target);
      syncStatus.lastResult = { ok: true, message: `${res.files} file(s) synced from ${body.server}${res.skipped.length ? `, ${res.skipped.length} oversized skipped` : ""}.`, finishedAt: nowUtc(), files: res.files };
    } catch (e) {
      syncStatus.lastResult = { ok: false, message: (e as Error).message, finishedAt: nowUtc(), files: 0 };
    } finally {
      syncStatus.running = false;
    }
    return c.json(syncStatus, syncStatus.lastResult?.ok ? 200 : 502);
  });

  app.get("/api/sync/status", c => c.json(syncStatus));

  // ---- 6B.5 logbook, change cards, approvals ----------------------------------------------------------------------
  app.get("/api/projects/:p/logbook", c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const since = c.req.query("since") || loadState(cfg).lastVisit[p] || null;
    return c.json(buildLogbook(cfg, schemas, p, allRuns(p, src(c)), since));
  });

  app.post("/api/projects/:p/visit", c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const state = loadState(cfg);
    state.lastVisit[p] = nowUtc();
    saveState(cfg, state);
    return c.json({ lastVisit: state.lastVisit[p] });
  });

  app.post("/api/projects/:p/approvals", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json()) as { fingerprint: string; specVersion?: string; decision: Decision; by?: string; note?: string };
    return c.json(recordDecision(cfg, schemas, p, body));
  });

  // ---- Results tab: AI results overview and result images -----------------------------------------------------------
  app.get("/api/projects/:p/results/summary", c => {
    const p = c.req.param("p");
    return c.json(buildResultsSummary(cfg, p, src(c)));
  });

  // Raster images only (.png .jpg .jpeg .webp; never .svg), from exactly two roots: <project>/media/ and the results
  // folder of the selected source. `path` = "media/<file>" or "results/<relative path>"; lexical traversal -> 403,
  // symlink escape (resolved path outside the root) -> 403, wrong type -> 400, missing -> 404.
  app.get("/api/projects/:p/results/image", c => {
    const p = c.req.param("p");
    const projDir = projectDir(cfg, p);
    const raw = c.req.query("path") ?? "";
    if (!raw || raw.length > 1024 || raw.includes("\0")) throw new HttpError(400, "path is required.");
    const ref = raw.replace(/\\/g, "/");
    const ext = path.extname(ref).toLowerCase();
    if (!RESULT_IMAGE_TYPES[ext]) throw new HttpError(400, "Only .png, .jpg, .jpeg and .webp images are served.");
    const m = /^(media|results)\/(.+)$/.exec(ref);
    if (!m) throw new HttpError(400, "path must start with media/ or results/.");
    const root = m[1] === "media" ? path.join(projDir, "media") : resultsRoot(cfg, p, src(c));
    const file = safeJoin(root, m[2]);
    if (!file) throw new HttpError(403, "Path escapes the allowed folder.");
    const realRoot = realOrNull(root);
    const realFile = realOrNull(file);
    if (!realRoot || !realFile) throw new HttpError(404, "Not found.");
    if (!realFile.startsWith(realRoot + path.sep)) throw new HttpError(403, "Path escapes the allowed folder.");
    const st = regularFileInside(root, file);
    if (!st) throw new HttpError(404, "Not found.");
    if (st.size > MAX_IMAGE_BYTES) throw new HttpError(413, "Image too large to serve.");
    const data = fs.readFileSync(realFile);
    if (!matchesImageType(data, ext)) throw new HttpError(400, "File content does not match its image type.");
    return new Response(new Uint8Array(data), { headers: {
      "Content-Type": RESULT_IMAGE_TYPES[ext], "Cache-Control": "no-cache", "X-Content-Type-Options": "nosniff",
      "Content-Security-Policy": "default-src 'none'; sandbox", "Content-Disposition": `inline; filename="${path.basename(file).replace(/["\r\n]/g, "_")}"`
    } });
  });

  // ---- files (results of a source, or project files such as logbook media) ----------------------------------------
  app.get("/api/projects/:p/file", c => {
    const p = c.req.param("p");
    const rel = c.req.query("rel") ?? "";
    const scope = c.req.query("scope") ?? "results";
    const base = scope === "project" ? projectDir(cfg, p) : resultsRoot(cfg, p, src(c));
    const file = safeJoin(base, rel);
    const ext = path.extname(rel).toLowerCase();
    if (!file || !CONTENT_TYPES[ext] || [".js", ".css", ".html"].includes(ext)) throw new HttpError(400, "File type not served.");
    if (scope === "project" && !rel.replace(/\\/g, "/").startsWith(".control-room/logbook/media/") && rel !== "design_summary.md") throw new HttpError(403, "Only logbook media and design_summary.md are served from the project folder.");
    if (!exists(file) || !fs.statSync(file).isFile()) throw new HttpError(404, "Not found.");
    const headers: Record<string, string> = { "Content-Type": CONTENT_TYPES[ext], "Cache-Control": "no-cache", "X-Content-Type-Options": "nosniff" };
    // Agent-provided SVGs are rendered as <img> only; forbid scripts even if opened directly.
    if (ext === ".svg") headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    return new Response(new Uint8Array(fs.readFileSync(file)), { headers });
  });

  // ---- built web app (npm run build) -----------------------------------------------------------------------------
  const dist = cfg.distDir;
  app.get("*", c => {
    if (c.req.path.startsWith("/api/")) throw new HttpError(404, "Unknown API route.");
    const rel = c.req.path === "/" ? "index.html" : c.req.path.replace(/^\//, "");
    let file = safeJoin(dist, rel);
    if (!file || !exists(file) || fs.statSync(file).isDirectory()) file = path.join(dist, "index.html");
    if (!exists(file)) return c.text("Control Room web app not built. Use `npm run dev` (development) or `npm run build`.", 404);
    const ext = path.extname(file).toLowerCase();
    return new Response(new Uint8Array(fs.readFileSync(file)), { headers: { "Content-Type": CONTENT_TYPES[ext] ?? "application/octet-stream" } });
  });

  return app;
}
