import fs from "node:fs";
import path from "node:path";
import { Hono } from "hono";
import type { Context } from "hono";
import type { ProjectBrief, RunData, SyncStatus } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { ATTACHMENT_TYPES, attachmentChanges, attachmentPath, deleteAttachmentFile, storeAttachment } from "./attachments.js";
import { checkLock, emptyBrief, persistBrief, PHYSICS_INTENTS, readBrief, readLock, signOff, writeBrief } from "./brief.js";
import { exists, nowUtc, readJson, readText, safeJoin } from "./fsx.js";
import { coreIntegrity } from "./git.js";
import { buildLogbook } from "./logbook.js";
import { recordDecision, type Decision } from "./approvals.js";
import { applyOperational, approveCandidates, previewOperational, readOperational } from "./operational.js";
import { controlRoomDir, HttpError, listProjects, projectDir, resultsRoot, syncedServers } from "./projects.js";
import { initialBuildPrompt, refinementPrompt } from "./prompts.js";
import { listRunDirs, loadPipeline, loadRunData, runDirPath } from "./runs.js";
import { runStatus, startRun, stopRun } from "./runControl.js";
import { SchemaRegistry } from "./schemas.js";
import { loadState, saveState } from "./state.js";
import { SshTransport, type SyncTransport } from "./sync/transports.js";

const CONTENT_TYPES: Record<string, string> = {
  ".png": "image/png", ".svg": "image/svg+xml", ".json": "application/json", ".stl": "model/stl", ".md": "text/markdown; charset=utf-8",
  ".csv": "text/csv; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".html": "text/html; charset=utf-8",
  ".woff2": "font/woff2", ".woff": "font/woff", ".ico": "image/x-icon"
};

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

  // Tested presets from schemas/simulation.schema.json (generated from SimulationPresets), material presets from the
  // FEM material library source, optimizer names from OptimizationAlgorithmFactory. Read as data, never executed.
  app.get("/api/catalog", c => {
    const sim = readJson<{ properties?: { Preset?: { enum?: string[] } } }>(path.join(cfg.schemasDir, "simulation.schema.json"));
    const presets = (sim?.properties?.Preset?.enum ?? []).filter(p => p.split(":").length === 3);
    const lib = readText(path.join(cfg.repoRoot, "src", "FluidForge", "Solvers", "Fem", "MaterialLibrary.cs")) ?? "";
    const materials = [...new Set([...lib.matchAll(/new\("([A-Za-z0-9_]+)",\s*[0-9]/g)].map(m => m[1]))];
    return c.json({
      simulationPresets: presets.filter(p => !p.startsWith("Fem:")),
      femPresets: presets.filter(p => p.startsWith("Fem:")),
      materials,
      optimizers: ["Bayes", "BoTorch", "Pymoo", "IdwBaseline", "Rsm", "ExternalPython"],
      physicsIntents: PHYSICS_INTENTS
    });
  });

  app.get("/api/projects/:p/overview", c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const source = src(c);
    const root = resultsRoot(cfg, p, source);
    const dirs = listRunDirs(root);
    const primary = dirs.find(d => d.hasResults);
    const run = primary ? loadRunData(cfg, p, source, primary.id) : null;
    const state = readJson<{ OverallStatus?: string }>(path.join(root, "workflow-state.json"));
    // Single-loop runs have no workflow-state.json: run-info.json carries running / completed / aborted.
    const info = primary ? readJson<{ Status?: string }>(path.join(runDirPath(root, primary.id), "run-info.json")) : null;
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
      lastVisit: loadState(cfg).lastVisit[p] ?? null
    });
  });

  // ---- 6B.1 independent trust verifier ------------------------------------------------------------------------------
  app.get("/api/projects/:p/integrity", async c => {
    const p = c.req.param("p");
    projectDir(cfg, p);
    const lock = readLock(cfg, p);
    return c.json(await coreIntegrity(cfg.repoRoot, p, lock?.CoreBaselineCommit ?? null));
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
      brief: brief ?? emptyBrief(p), saved: !!brief, lock, agentBrief, physicsIntents: PHYSICS_INTENTS,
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
    return c.json({
      designSummary: readText(path.join(dir, "design_summary.md")),
      inspection: {
        sheet: exists(path.join(inspection, "inspection-sheet.png")) ? "inspection/inspection-sheet.png" : null,
        strip: exists(path.join(inspection, "parameter-strip.png")) ? "inspection/parameter-strip.png" : null,
        summary: readJson(path.join(inspection, "inspection-summary.json")),
        renderedUtc: exists(path.join(inspection, "inspection-sheet.png")) ? fs.statSync(path.join(inspection, "inspection-sheet.png")).mtime.toISOString() : null
      },
      command: `dotnet run --project src/FluidForge -- ${p} --smoke-test --render`
    });
  });

  app.get("/api/projects/:p/pipeline", c => c.json(loadPipeline(cfg, c.req.param("p"), src(c))));

  // ---- 6B.4 run monitoring & controls -----------------------------------------------------------------------------
  app.get("/api/projects/:p/run", c => {
    const p = c.req.param("p");
    return c.json(loadRunData(cfg, p, src(c), c.req.query("dir") ?? ""));
  });

  app.get("/api/projects/:p/control", c => c.json(runStatus(cfg, c.req.param("p"))));

  app.post("/api/projects/:p/control/start", async c => {
    const p = c.req.param("p");
    const body = (await c.req.json()) as { target: "local" | "server"; server?: string; resume?: boolean; acknowledgeCoreModified?: boolean };
    const integrity = await coreIntegrity(cfg.repoRoot, p, readLock(cfg, p)?.CoreBaselineCommit ?? null);
    if (integrity.status !== "verified" && !body.acknowledgeCoreModified)
      throw new HttpError(409, `${integrity.message}. Review the listed paths and acknowledge explicitly to launch anyway.`);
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
