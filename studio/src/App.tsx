import { useCallback, useEffect, useMemo, useState } from "react";
import type { IntegrityReport, ProjectSummary, RunDirInfo, RunControlStatus } from "../shared/types";
import { api, qs, useApi } from "./api";
import { Marker, outcomeLabel, outcomeTone, type Tone } from "./ui";
import { BriefView } from "./views/BriefView";
import { PreFlightView } from "./views/PreFlightView";
import { PipelineView } from "./views/PipelineView";
import { RunView } from "./views/RunView";
import { ResultsView } from "./views/ResultsView";
import { ConfigView } from "./views/ConfigView";
import { LogbookDock } from "./views/LogbookDock";
import { NewProjectPanel } from "./components/NewProjectPanel";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "./components/ResizeHandle";

export type ViewId = "brief" | "preflight" | "pipeline" | "run" | "results" | "config";
export const VIEWS: { id: ViewId; label: string }[] = [
  { id: "brief", label: "Brief" },
  { id: "preflight", label: "Pre-Flight" },
  { id: "pipeline", label: "Pipeline" },
  { id: "run", label: "Run" },
  { id: "results", label: "Results" },
  { id: "config", label: "Config" }
];

/** Resizable columns (px): navigation 120–260, logbook dock 240–560. Below WIDE_MIN the fixed defaults apply, without handles. */
const NAV = { min: 120, max: 260, def: 148 };
const DOCK = { min: 240, max: 560 };
const MAIN_MIN = 360;
const WIDE_MIN = 900;
const HANDLE = 5;
const defaultDock = () => Math.round(clampSize(window.innerWidth * 0.22, 300, 400));

export interface Overview {
  project: string;
  sources: string[];
  runDirs: RunDirInfo[];
  brief: boolean;
  lock: boolean;
  policy: string;
  resultGrade: string | null;
  specVersion: string | null;
  outcome: string | null;
  runState: string;
  syncInfo: { Server?: string; SyncedUtc?: string } | null;
  control: RunControlStatus;
  lastVisit: string | null;
  /** 7.5.6: results/<p>/inspection/inspection-summary.json exists (optional for older servers). */
  hasInspection?: boolean;
  /** 7.5.6: src/projects/<p>/design_summary.md exists (optional for older servers). */
  hasDesignSummary?: boolean;
  code?: {
    run: { commit: string | null; branch: string | null; deployHash: string | null; deployedAt: string | null; uncommitted: string } | null;
    local: { commit: string | null; deployHash: string | null };
  };
}

export interface AppCtx {
  project: string;
  source: string;
  overview: Overview | null;
  integrity: IntegrityReport | null;
  refresh: () => void;
  go: (view: ViewId, anchor?: string) => void;
  /** PhysicsIntent chosen in "New project" for a project whose brief is not saved yet (K3). */
  draftIntent: string | null;
}

function readHash(): { project?: string; view?: ViewId; source?: string } {
  const m = /^#\/([^/?]+)(?:\/([a-z]+))?(?:\?source=([^&]+))?/.exec(window.location.hash);
  if (!m) return {};
  const view = m[2] && VIEWS.some(v => v.id === m[2]) ? (m[2] as ViewId) : undefined;
  return { project: decodeURIComponent(m[1]), view, source: m[3] ? decodeURIComponent(m[3]) : undefined };
}

const stepDot: Record<Tone, string> = { ok: "bg-ok", warn: "bg-warn", bad: "bg-bad", run: "bg-run", neutral: "bg-fg-3", accent: "bg-accent" };

const runStateTone = (s: string): Tone =>
  s === "Completed" ? "ok" : s === "Failed" || s === "Rejected" ? "bad" : s === "PausedForApproval" ? "warn" : s === "Running" ? "run" : "neutral";

const ACTIVE_STATES = ["Running", "Completed", "PausedForApproval", "Failed"];
const hasResults = (ov: Overview) => ov.runDirs.some(d => d.hasResults) || ACTIVE_STATES.includes(ov.runState) || !!ov.control?.running;

/** Smart landing view when the URL names no view: results/run state -> run, signed-off brief -> preflight, else brief. */
export function landingView(ov: Overview): ViewId {
  if (hasResults(ov)) return "run";
  return ov.lock ? "preflight" : "brief";
}

/** Deterministic status marker per workflow step (sidebar). */
function stepTones(ov: Overview | null, integ: IntegrityReport | null): Partial<Record<ViewId, Tone>> {
  if (!ov) return {};
  const pfTone: Tone = integ?.launchBlocked ? "bad"
    : ov.hasInspection && ov.hasDesignSummary ? "ok"
    : ov.hasInspection || ov.hasDesignSummary || ov.lock ? "warn" : "neutral";
  return {
    brief: ov.lock ? "ok" : ov.brief ? "warn" : "neutral",
    preflight: pfTone,
    pipeline: runStateTone(ov.runState),
    run: runStateTone(ov.runState),
    results: ov.runDirs.some(d => d.hasResults) || !!ov.outcome ? "ok" : "neutral"
  };
}

/** One deterministic "next step" hint plus the view that acts on it. */
export function nextStep(ov: Overview | null, integ: IntegrityReport | null): { text: string; target: ViewId | null } {
  if (!ov) return { text: "Loading project state.", target: null };
  if (ov.runState === "PausedForApproval") return { text: "A checkpoint or specification change is waiting for your approval.", target: "pipeline" };
  if (ov.runState === "Running") return { text: "Run in progress: watch convergence and failures.", target: "run" };
  if (ov.runState === "Failed" || ov.runState === "Rejected") return { text: "The last run did not finish: inspect the failed step and the logbook.", target: "pipeline" };
  if (ov.runDirs.some(d => d.hasResults) || ov.runState === "Completed") return { text: "Results are available: review the summary, images and outcome.", target: "results" };
  if (!ov.brief) return { text: "Fill in the project brief and save it.", target: "brief" };
  if (!ov.lock) return { text: "Sign off the brief to lock the reference specification.", target: "brief" };
  if (integ?.launchBlocked) return { text: "Core integrity blocks the launch: review the breaches.", target: "config" };
  if (!ov.hasInspection || !ov.hasDesignSummary) return { text: "Let the agent build the generator, then check the pre-flight inspection sheet and design summary.", target: "preflight" };
  return { text: "Pre-flight is complete: review the pipeline and start the run.", target: "pipeline" };
}

const WORKFLOW_VIEWS = VIEWS.filter(v => v.id !== "config");
const REFERENCE_VIEWS = VIEWS.filter(v => v.id === "config");

/**
 * K1: for server results, the code that produced them (run-info.json: commit, uncommitted changes, deploy hash) next
 * to the local tree the integrity badge refers to. Green only when the deploy hashes match.
 */
function CodeOrigin({ code }: { code: Overview["code"] }) {
  const run = code?.run;
  const local = code?.local;
  const same = !!run?.deployHash && run.deployHash === local?.deployHash;
  const short = (sha: string | null | undefined) => (sha ? sha.slice(0, 7) : "—");
  const title = run
    ? `Results produced by commit ${run.commit ?? "unknown"}${run.branch ? ` (${run.branch})` : ""}, uncommitted changes: ${run.uncommitted}, deploy hash ${run.deployHash ?? "unknown"}${run.deployedAt ? `, deployed ${run.deployedAt}` : ""}.\n`
      + `Local tree: commit ${local?.commit ?? "unknown"}, deploy hash ${local?.deployHash ?? "unknown"}.\n`
      + (same ? "Same code as the local tree." : "The server ran other code than the local tree: the integrity badge does not cover these results.")
    : "No run-info.json in the selected server results.";
  return (
    <span data-testid="code-origin" title={title}>
      <Marker tone={!run ? "neutral" : same ? "ok" : "warn"} label={
        <span>Code <span className="mono">{short(run?.commit)}{run?.uncommitted === "true" ? "+dirty" : ""} · {run?.deployHash ?? "—"}</span>
          <span className="hidden text-fg-2 min-[1500px]:inline"> (local <span className="mono">{short(local?.commit)} · {local?.deployHash ?? "—"}</span>)</span></span>
      } />
    </span>
  );
}

export function App() {
  const initial = readHash();
  const projects = useApi<ProjectSummary[]>("/api/projects");
  const [project, setProject] = useState<string | null>(initial.project ?? null);
  const [view, setView] = useState<ViewId>(initial.view ?? "run");
  // No explicit view in the hash: pick the landing view once the project's overview has loaded (explicit hash wins).
  const [landing, setLanding] = useState(!initial.view);
  const pickView = useCallback((v: ViewId) => { setLanding(false); setView(v); }, []);
  const [source, setSource] = useState<string>(initial.source ?? "local");
  const [dockOpen, setDockOpen] = useState(true);
  const [tick, setTick] = useState(0);
  const [creating, setCreating] = useState(false);
  const [draftIntent, setDraftIntent] = useState<Record<string, string>>({});
  const vw = useViewportWidth();
  const wide = vw >= WIDE_MIN;
  const navSize = useStoredSize("ff.layout.navWidth", NAV.def, NAV.min, NAV.max);
  const dockSize = useStoredSize("ff.layout.dockWidth", defaultDock, DOCK.min, DOCK.max);
  // The main view always keeps at least MAIN_MIN px: the dock gives way first, then the navigation.
  const navPx = wide ? navSize.size : NAV.def;
  const dockMax = Math.max(DOCK.min, Math.min(DOCK.max, vw - navPx - 2 * HANDLE - MAIN_MIN));
  const dockPx = wide ? clampSize(dockSize.size, DOCK.min, dockMax) : defaultDock();
  const navMax = Math.max(NAV.min, Math.min(NAV.max, vw - (dockOpen ? dockPx + HANDLE : 0) - HANDLE - MAIN_MIN));
  const columns = [`${navPx}px`, ...(wide ? [`${HANDLE}px`] : []), "minmax(0,1fr)", ...(dockOpen ? [...(wide ? [`${HANDLE}px`] : []), `${dockPx}px`] : [])].join(" ");

  useEffect(() => {
    if (!project && projects.data?.length) setProject(projects.data[0].name);
  }, [projects.data, project]);

  useEffect(() => {
    if (project) window.history.replaceState(null, "", `#/${encodeURIComponent(project)}/${view}${source !== "local" ? `?source=${encodeURIComponent(source)}` : ""}`);
  }, [project, view, source]);

  useEffect(() => {
    const onHash = () => {
      const h = readHash();
      if (h.project) { setProject(h.project); setSource(h.source ?? "local"); }
      else if (h.source !== undefined) setSource(h.source);
      if (h.view) { setLanding(false); setView(h.view); }
      else if (h.project) setLanding(true);
    };
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  const overview = useApi<Overview>(project ? `/api/projects/${encodeURIComponent(project)}/overview${qs({ source: source === "local" ? null : source, t: String(tick) })}` : null, 15000);
  const integrity = useApi<IntegrityReport>(project ? `/api/projects/${encodeURIComponent(project)}/integrity${qs({ t: String(tick) })}` : null, 30000);

  const refresh = useCallback(() => setTick(t => t + 1), []);
  useEffect(() => {
    if (landing && overview.data && overview.data.project === project) { setView(landingView(overview.data)); setLanding(false); }
  }, [landing, overview.data, project]);

  const go = useCallback((v: ViewId, anchor?: string) => {
    setLanding(false);
    setView(v);
    if (anchor) window.setTimeout(() => document.getElementById(anchor)?.scrollIntoView({ block: "start" }), 60);
  }, []);

  // Keyboard navigation: 1-6 switch views, L toggles the logbook (ignored while typing).
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const t = e.target as HTMLElement;
      if (t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA" || t.tagName === "SELECT" || t.isContentEditable) || e.ctrlKey || e.metaKey || e.altKey) return;
      const idx = Number(e.key) - 1;
      if (idx >= 0 && idx < VIEWS.length) { setLanding(false); setView(VIEWS[idx].id); }
      if (e.key.toLowerCase() === "l") setDockOpen(o => !o);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const ctx: AppCtx | null = useMemo(() => project ? {
    project, source, overview: overview.data, integrity: integrity.data, refresh, go, draftIntent: draftIntent[project] ?? null
  } : null, [project, source, overview.data, integrity.data, refresh, go, draftIntent]);

  const ov = overview.data;
  const integ = integrity.data;
  // Every breach accepted locally and nothing else red: the badge turns amber "Accepted (N)"; the raw git status stays
  // visible in its tooltip and in the Config view.
  const accepted = integ?.status === "modified" && integ.launchBlocked === false;
  const badgeTone = accepted ? "warn" : integ?.status === "verified" ? "ok" : integ?.status === "attention" ? "warn" : integ?.status === "modified" ? "bad" : "neutral";
  const currentOv = ov && ov.project === project ? ov : null;
  const tones = stepTones(currentOv, integ ?? null);
  const hint = nextStep(currentOv, integ ?? null);
  const navButton = (v: { id: ViewId; label: string }) => (
    <button
      key={v.id}
      onClick={() => { pickView(v.id); setCreating(false); }}
      aria-current={view === v.id ? "page" : undefined}
      data-testid={`nav-${v.id}`}
      className={`flex h-8 items-center gap-2 border-l-2 px-3 text-left text-sm ${view === v.id ? "border-accent bg-raised text-fg" : "border-transparent text-fg-2 hover:bg-raised hover:text-fg"}`}
    >
      <span className="mono w-3 shrink-0 text-xs text-fg-3">{VIEWS.findIndex(x => x.id === v.id) + 1}</span>
      <span className="min-w-0 flex-1 truncate">{v.label}</span>
      {tones[v.id] && <span aria-hidden data-testid={`step-status-${v.id}`} data-tone={tones[v.id]} className={`inline-block h-2 w-2 shrink-0 ${stepDot[tones[v.id]!]}`} />}
    </button>
  );
  const badgeText = accepted ? `Accepted (${integ?.acknowledgedCount ?? 0})` : integ?.message ?? "Core integrity: checking…";

  return (
    <div className="grid h-full grid-rows-[44px_1fr] overflow-hidden">
      {/* ------------------------------------------------------------------ top bar */}
      <header className="flex min-w-0 items-center gap-3 overflow-hidden border-b border-border bg-panel px-3" data-testid="topbar">
        <div className="flex items-center gap-2">
          <span className="text-sm font-semibold tracking-wide">FluidForge</span>
          <span className="hidden text-xs uppercase tracking-wider text-fg-2 min-[1500px]:inline">Control Room</span>
        </div>
        <label className="flex items-center gap-1.5 text-xs text-fg-2">
          Project
          <select aria-label="Project" value={project ?? ""} onChange={e => { setProject(e.target.value); setSource("local"); setCreating(false); setLanding(true); }} className="mono w-40">
            {(projects.data ?? []).map(p => <option key={p.name} value={p.name}>{p.name}</option>)}
          </select>
        </label>
        <button className="h-7 border border-border px-2 text-sm text-fg-2 hover:text-fg" onClick={() => setCreating(true)} aria-pressed={creating} title="Create a project from a template (FluidForge --new-project)">
          New project
        </button>
        <label className="flex items-center gap-1.5 text-xs text-fg-2">
          Source
          <select aria-label="Source" value={source} onChange={e => setSource(e.target.value)} className="mono">
            {(ov?.sources ?? ["local"]).map(s => <option key={s} value={s}>{s === "local" ? "local results" : s.replace("server:", "server ")}</option>)}
          </select>
        </label>
        <div className="ml-1 flex min-w-0 items-center gap-3 text-sm">
          <button className="hover:underline" onClick={() => go("pipeline")} title="Run state (workflow-state.json / spec-pause.json)">
            <Marker tone={runStateTone(ov?.runState ?? "")} label={<span><span className="hidden min-[1500px]:inline">Run </span><span className="mono">{ov?.runState ?? "—"}</span></span>} />
          </button>
          <button className="hover:underline" onClick={() => go("config", "preset-table")} title="ResultGrade: Final only for StandardFine without preset-owned overrides">
            <Marker tone={ov?.resultGrade === "Final" ? "ok" : ov?.resultGrade ? "warn" : "neutral"} label={<span><span className="hidden min-[1500px]:inline">Grade </span><span className="mono">{ov?.resultGrade ?? "—"}</span></span>} />
          </button>
          <button className="hover:underline" onClick={() => { setDockOpen(true); window.setTimeout(() => document.getElementById("change-cards")?.scrollIntoView(), 60); }} title="Specification version in effect (spec-history.json)">
            <Marker tone="neutral" label={<span>Spec <span className="mono">{ov?.specVersion ?? "—"}</span></span>} />
          </button>
          <button className="hover:underline" onClick={() => go("run", "outcome")} title="Outcome against the reference specification">
            <Marker tone={outcomeTone(ov?.outcome)} label={<span><span className="hidden min-[1500px]:inline">Outcome </span><span className="mono">{outcomeLabel(ov?.outcome)}</span></span>} />
          </button>
          {source.startsWith("server:") && <CodeOrigin code={ov?.code} />}
        </div>
        <div className="ml-auto flex shrink-0 items-center gap-2">
          <button
            data-testid="integrity-badge"
            onClick={() => go("config", "integrity")}
            data-accepted={accepted ? "true" : "false"}
            className={`flex h-7 max-w-[420px] items-center gap-2 border px-2.5 text-sm ${badgeTone === "ok" ? "border-ok/60 text-ok" : badgeTone === "warn" ? "border-warn/70 text-warn" : badgeTone === "bad" ? "border-bad bg-bad/10 text-bad" : "border-border text-fg-2"}`}
            title={accepted ? `${integ?.message}\nAll ${integ?.acknowledgedCount} path(s) were accepted locally by you; the git status is unchanged (details in Config).\n${integ?.baselineNote ?? ""}` : integ?.baselineNote}
          >
            <span aria-hidden className={`inline-block h-2 w-2 ${badgeTone === "ok" ? "bg-ok" : badgeTone === "warn" ? "bg-warn" : badgeTone === "bad" ? "bg-bad" : "bg-fg-3"}`} />
            <span className="mono truncate">{badgeText}</span>
          </button>
          <button onClick={() => setDockOpen(o => !o)} className="h-7 border border-border px-2 text-sm text-fg-2 hover:text-fg" aria-pressed={dockOpen} title="Toggle the Agent Logbook (L)">
            Logbook
          </button>
        </div>
      </header>

      <div className="grid min-h-0" style={{ gridTemplateColumns: columns }}>
        {/* ---------------------------------------------------------------- navigation */}
        <nav className={`flex min-w-0 flex-col bg-panel py-2 ${wide ? "" : "border-r border-border"}`} aria-label="Views">
          <div className="px-3 pb-1 text-xs uppercase tracking-wider text-fg-3" data-testid="nav-group-workflow">Workflow</div>
          {WORKFLOW_VIEWS.map(navButton)}
          <div className="mt-2 border-t border-border px-3 pb-1 pt-2 text-xs uppercase tracking-wider text-fg-3" data-testid="nav-group-reference">Reference</div>
          {REFERENCE_VIEWS.map(navButton)}
          <div className="mt-auto space-y-1 border-t border-border px-3 pt-2 text-xs text-fg-2">
            <div>Policy <span className="mono text-fg">{ov?.policy ?? "—"}</span></div>
            <div>Brief <span className="mono text-fg">{ov ? (ov.lock ? "signed off" : ov.brief ? "draft" : "none") : "—"}</span></div>
            {ov?.syncInfo?.SyncedUtc && <div>Synced <span className="mono text-fg">{ov.syncInfo.SyncedUtc.replace("T", " ").slice(0, 16)}</span></div>}
          </div>
        </nav>

        {wide && <ResizeHandle direction="col" grow={1} size={navPx} min={NAV.min} max={navMax} onChange={navSize.set} onReset={navSize.reset} label="Resize navigation" />}

        {/* ---------------------------------------------------------------- main view */}
        <main className="min-h-0 min-w-0 overflow-auto" data-testid={`view-${view}`}>
          {!creating && ctx && (
            <div className="flex h-8 items-center gap-3 border-b border-border bg-panel px-3 text-sm" data-testid="next-step-bar">
              <span className="shrink-0 text-xs uppercase tracking-wider text-fg-3">Next step</span>
              <span className="min-w-0 flex-1 truncate text-fg-2" title={hint.text}>{hint.text}</span>
              {hint.target && hint.target !== view && (
                <button type="button" data-testid="next-step-go" onClick={() => pickView(hint.target!)} className="h-6 shrink-0 border border-border px-2 text-xs text-fg-2 hover:border-fg-3 hover:text-fg">
                  Open {VIEWS.find(v => v.id === hint.target)?.label}
                </button>
              )}
            </div>
          )}
          {projects.error && <div className="p-4 text-bad">{projects.error}</div>}
          {creating && <NewProjectPanel onCancel={() => setCreating(false)} onCreated={(name, intent) => {
            setDraftIntent(d => ({ ...d, [name]: intent })); setCreating(false); setSource("local"); setProject(name); pickView("brief"); projects.reload();
          }} />}
          {!creating && ctx && view === "brief" && <BriefView key={ctx.project} ctx={ctx} />}
          {!creating && ctx && view === "preflight" && <PreFlightView ctx={ctx} />}
          {!creating && ctx && view === "pipeline" && <PipelineView ctx={ctx} />}
          {!creating && ctx && view === "run" && <RunView ctx={ctx} />}
          {!creating && ctx && view === "results" && <ResultsView ctx={ctx} />}
          {!creating && ctx && view === "config" && <ConfigView ctx={ctx} />}
          {!creating && !ctx && !projects.error && <div className="p-4 text-fg-2">No project yet. Use <b>New project</b> to create one from a template.</div>}
        </main>

        {dockOpen && wide && <ResizeHandle direction="col" grow={-1} size={dockPx} min={DOCK.min} max={dockMax} onChange={dockSize.set} onReset={dockSize.reset} label="Resize logbook" />}
        {dockOpen && ctx && <LogbookDock ctx={ctx} onVisited={async () => { await api(`/api/projects/${encodeURIComponent(ctx.project)}/visit`, { method: "POST" }); refresh(); }} />}
      </div>
    </div>
  );
}
