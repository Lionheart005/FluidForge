import { useEffect, useMemo, useState } from "react";
import { createColumnHelper, flexRender, getCoreRowModel, getSortedRowModel, useReactTable, type SortingState } from "@tanstack/react-table";
import type { NativeValuesRecord, RunData, RunStop, SyncStatus, VariantRow } from "../../shared/types";
import { WrittenValues } from "../components/NativeKeys";
import { api, fileUrl, fmt, pct, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { Plot, STATUS_STYLE } from "../components/Plot";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import { StlViewer } from "../components/StlViewer";
import { Button, ConfirmDialog, ErrorLine, KV, Marker, outcomeLabel, outcomeTone, Panel, Unit, type Tone } from "../ui";

const TABLE_H = { min: 160, max: 1400 };
const DRAWER_W = { min: 280, max: 640 };
const WIDE_MIN = 900;
const HANDLE = 5;

const statusTone = (s: VariantRow["status"]): Tone => (s === "Valid" ? "ok" : s === "Failed" ? "bad" : s === "Infeasible" ? "warn" : s === "Baseline" ? "accent" : "neutral");

/** 6B.4: run monitoring -- sync, controls, KPIs, plots, complete evaluation table, outcome. */
export function RunView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const dirs = ctx.overview?.runDirs ?? [];
  const [dir, setDir] = useState<string | null>(null);
  const [live, setLive] = useState(false);
  const activeDir = dir ?? dirs.find(d => d.hasResults)?.id ?? dirs[0]?.id ?? null;
  const run = useApi<RunData>(activeDir != null ? `/api/projects/${p}/run${qs({ dir: activeDir, source: ctx.source === "local" ? null : ctx.source })}` : null, live ? 5000 : undefined);
  const [selected, setSelected] = useState<string | null>(null);
  useEffect(() => setSelected(null), [activeDir, ctx.project, ctx.source]);

  const data = run.data;
  const sel = data?.rows.find(r => r.id === selected) ?? null;

  // Resizable splits (persisted in localStorage, clamped). Below WIDE_MIN the previous fixed layout is used.
  const vw = useViewportWidth();
  const wide = vw >= WIDE_MIN;
  const tableH = useStoredSize("ff.layout.run.tableHeight", 480, TABLE_H.min, TABLE_H.max);
  const drawerW = useStoredSize("ff.layout.run.drawerWidth", () => Math.round(clampSize(window.innerWidth * 0.26, 300, 400)), DRAWER_W.min, DRAWER_W.max);
  const drawerMax = Math.max(DRAWER_W.min, Math.min(DRAWER_W.max, vw - 148 - 300 - HANDLE - 360));
  const drawerPx = wide ? clampSize(drawerW.size, DRAWER_W.min, drawerMax) : Math.round(clampSize(vw * 0.26, 300, 400));

  return (
    <div className="flex min-h-full flex-col gap-px bg-border" data-testid="run-view">
      <SyncAndControls ctx={ctx} live={live} setLive={setLive} onSynced={() => { run.reload(); ctx.refresh(); }} />
      <div className="flex items-center gap-3 bg-panel px-3 py-1.5 text-sm">
        <span className="text-xs uppercase tracking-wider text-fg-2">Result directory</span>
        <div className="flex flex-wrap gap-1" role="tablist">
          {dirs.map(d => (
            <button key={d.id} role="tab" aria-selected={d.id === activeDir} onClick={() => setDir(d.id)}
              className={`mono h-6 border px-2 text-xs ${d.id === activeDir ? "border-accent bg-raised text-fg" : "border-border text-fg-2 hover:text-fg"} ${d.hasResults ? "" : "opacity-60"}`}>
              {d.label}
            </button>
          ))}
          {dirs.length === 0 && <span className="text-fg-2">No results for this source yet.</span>}
        </div>
      </div>
      <ErrorLine error={run.error} />
      {data?.stop && <StopBanner stop={data.stop} />}
      {data && data.rows.length > 0 && (
        <>
          <Kpis data={data} />
          <div className="grid grid-cols-1 gap-px bg-border min-[1500px]:grid-cols-3">
            <Panel collapsible defaultOpen storageKey="ff.panel.run.convergence" title="Convergence (fitness per evaluation)" bodyClass="p-1"><Convergence data={data} onPick={setSelected} /></Panel>
            <Panel collapsible defaultOpen storageKey="ff.panel.run.pareto" title="Pareto front" bodyClass="p-1"><Pareto data={data} onPick={setSelected} /></Panel>
            <Panel collapsible defaultOpen storageKey="ff.panel.run.failures" title="Failures & constraint margins" bodyClass="p-1"><Failures data={data} /></Panel>
          </div>
          <OutcomePanel data={data} />
          {/* Vertical split: plots above, table below (drag the bar; the table height is kept). Horizontal split: table | drawer. */}
          {wide && <ResizeHandle direction="row" grow={-1} size={tableH.size} min={TABLE_H.min} max={TABLE_H.max} onChange={tableH.set} onReset={tableH.reset} label="Resize variant table height" />}
          <div className="grid bg-border" style={{ gridTemplateColumns: sel ? `minmax(0,1fr) ${wide ? `${HANDLE}px ` : ""}${drawerPx}px` : "minmax(0,1fr)", gridTemplateRows: wide ? "minmax(0,1fr)" : undefined, height: wide ? tableH.size : undefined }}>
            <VariantTable data={data} selected={selected} onSelect={setSelected} fill={wide} />
            {sel && wide && <ResizeHandle direction="col" grow={-1} size={drawerPx} min={DRAWER_W.min} max={drawerMax} onChange={drawerW.set} onReset={drawerW.reset} label="Resize variant drawer" />}
            {sel && <VariantDrawer ctx={ctx} data={data} row={sel} onClose={() => setSelected(null)} />}
          </div>
        </>
      )}
      {data && data.rows.length === 0 && <div className="bg-panel p-4 text-sm text-fg-2">This result directory has no evaluations (no results.csv).</div>}
    </div>
  );
}

function SyncAndControls({ ctx, live, setLive, onSynced }: { ctx: AppCtx; live: boolean; setLive: (v: boolean) => void; onSynced: () => void }) {
  const p = encodeURIComponent(ctx.project);
  const [server, setServer] = useState(() => localStorage.getItem("ff.server") ?? "");
  const [busy, setBusy] = useState<string | null>(null);
  const [msg, setMsg] = useState<{ tone: Tone; text: string } | null>(null);
  const [confirmStop, setConfirmStop] = useState(false);
  const [ack, setAck] = useState(false);
  const control = ctx.overview?.control;
  // Amber findings ("attention") are shown but do not block; changed paths and red findings need the acknowledgement.
  // Breaches the engineer accepted locally (Config view) do not need the extra acknowledgement; red findings still do.
  const red = ctx.integrity?.launchBlocked ?? (ctx.integrity?.status !== "verified" && ctx.integrity?.status !== "attention");

  const sync = async () => {
    setBusy("sync"); setMsg(null);
    localStorage.setItem("ff.server", server);
    try {
      const r = await api<SyncStatus>("/api/sync", { method: "POST", json: { server, project: ctx.project } });
      setMsg({ tone: "ok", text: r.lastResult?.message ?? "Synced." });
      onSynced();
    } catch (e) {
      setMsg({ tone: "bad", text: (e as { body?: SyncStatus }).body?.lastResult?.message ?? (e as Error).message });
    } finally { setBusy(null); }
  };
  const start = async (target: "local" | "server", resume: boolean) => {
    setBusy("start"); setMsg(null);
    try {
      await api(`/api/projects/${p}/control/start`, { method: "POST", json: { target, server, resume, acknowledgeCoreModified: ack } });
      setMsg({ tone: "run", text: `${resume ? "Resumed" : "Started"} ${target === "local" ? "locally" : `on ${server}`}.` });
      ctx.refresh();
    } catch (e) { setMsg({ tone: "bad", text: (e as Error).message }); } finally { setBusy(null); }
  };
  const stop = async () => {
    setConfirmStop(false); setBusy("stop");
    try { await api(`/api/projects/${p}/control/stop`, { method: "POST" }); setMsg({ tone: "neutral", text: "Stop requested." }); ctx.refresh(); }
    catch (e) { setMsg({ tone: "bad", text: (e as Error).message }); } finally { setBusy(null); }
  };

  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-2 bg-panel px-3 py-2 text-sm" data-testid="run-controls">
      <label className="flex items-center gap-1.5 text-xs text-fg-2">Server<input aria-label="Server" className="mono w-32" placeholder="ssh alias" value={server} onChange={e => setServer(e.target.value)} /></label>
      <Button onClick={sync} disabled={!server || busy != null}>{busy === "sync" ? "Syncing…" : "Sync from server"}</Button>
      <label className="flex items-center gap-1.5 text-xs text-fg-2"><input type="checkbox" checked={live} onChange={e => setLive(e.target.checked)} />live refresh (local, 5 s)</label>
      <span className="h-5 w-px bg-border" />
      <Button variant="primary" disabled={busy != null || (red && !ack) || control?.running} onClick={() => start("local", false)} title={red && !ack ? "Core Integrity is red: review and acknowledge first" : "Start FluidForge locally"}>Launch run</Button>
      <Button disabled={busy != null || (red && !ack) || control?.running} onClick={() => start("local", true)}>Resume</Button>
      <Button disabled={busy != null || !server || (red && !ack)} onClick={() => start("server", false)}>Launch on server</Button>
      <Button variant="danger" disabled={busy != null || !control?.target} onClick={() => setConfirmStop(true)}>Stop</Button>
      {red && (
        <label className="flex items-center gap-1.5 text-xs text-bad">
          <input type="checkbox" checked={ack} onChange={e => setAck(e.target.checked)} />I reviewed the Core Modified paths and launch anyway
        </label>
      )}
      {control?.target && <Marker tone={control.running ? "run" : "neutral"} label={<span>{control.running ? "Running" : "Not running"} · {control.target}{control.pid && control.pid > 0 ? ` · PID ${control.pid}` : ""}</span>} />}
      {msg && <Marker tone={msg.tone} label={msg.text} strong />}
      <ConfirmDialog open={confirmStop} title="Stop the active run?" confirmLabel="Stop run" onCancel={() => setConfirmStop(false)} onConfirm={stop}
        body={<>FluidForge receives an interrupt and stops after writing its journal; the run can be resumed later with <span className="mono">--resume</span>. Only the run started from this Control Room is stopped.</>} />
    </div>
  );
}

const STOP_LABEL: Record<string, string> = {
  WallTimeLimitExceeded: "Total time budget used up",
  DiskLimitExceeded: "Disk limit exceeded",
  RamLimitExceeded: "RAM limit exceeded"
};

/** WP 7.5.5: the run was stopped hard but resumably by a resource guard (wall time, disk, RAM). */
function StopBanner({ stop }: { stop: RunStop }) {
  const hours = stop.elapsedWallTimeSeconds != null ? stop.elapsedWallTimeSeconds / 3600 : null;
  return (
    <div className="flex flex-col gap-1 border-l-2 border-bad bg-panel px-3 py-2 text-sm" role="status" data-testid="run-stop-banner">
      <div className="flex flex-wrap items-center gap-3">
        <Marker tone="bad" strong label={<span>Stopped: {STOP_LABEL[stop.reason] ?? stop.reason}</span>} />
        <span className="mono text-xs text-fg-2">StopReason {stop.reason}</span>
        {hours != null && <span className="text-xs text-fg-2">elapsed {fmt(hours)} h (cumulative)</span>}
        <span className="text-xs text-fg-2">from {stop.source}</span>
      </div>
      {stop.message && <div className="mono whitespace-pre-wrap text-xs text-fg">{stop.message}</div>}
      <div className="text-xs text-fg-2">Results so far are kept. Raise the limit (simulation.json or the brief budget) or free resources, then press Resume.</div>
    </div>
  );
}

function Kpis({ data }: { data: RunData }) {
  const rows = data.rows;
  const n = rows.length;
  const c = (data.diagnose?.Counts ?? {}) as Record<string, number>;
  const count = (f: (r: VariantRow) => boolean) => rows.filter(f).length;
  const champ = (data.diagnose?.Champion ?? null) as { Id?: string; Fitness?: number; Valid?: boolean } | null;
  // SI-6: the champion is only valid under the current specification version; an earlier version's best variant is
  // shown as "not re-evaluated" and never as the champion.
  const spec = (data.diagnose?.CurrentSpecVersion ?? null) as string | null;
  const former = (data.diagnose?.FormerChampion ?? null) as { Id?: string; SpecVersion?: string } | null;
  const champValue = champ?.Id && champ.Valid !== false
    ? `${champ.Id} (${fmt(champ.Fitness)})`
    : former?.Id ? `none under ${spec} yet · ${former.SpecVersion} best ${former.Id} not re-evaluated` : "none (no valid variant)";
  const items: { label: string; value: string; tone: Tone }[] = [
    { label: "Evaluated", value: String(n), tone: "neutral" },
    { label: "Valid", value: pct(count(r => r.status === "Valid" || (r.status === "Baseline" && r.feasible)) / n), tone: "ok" },
    { label: "Gate-aborted", value: pct((c.GateAborted ?? count(r => r.failedStage === "StageGate")) / n), tone: "warn" },
    { label: "Meshing failed", value: pct((c.MeshingFailed ?? count(r => r.failedStage === "Mesh")) / n), tone: "bad" },
    { label: "Solver failed", value: pct((c.SolverFailed ?? count(r => r.failedStage === "Solver")) / n), tone: "bad" },
    { label: "Infeasible", value: pct(count(r => r.status === "Infeasible") / n), tone: "warn" },
    { label: spec ? `Champion under ${spec}` : "Best feasible champion", value: champValue, tone: "accent" }
  ];
  return (
    <div className="grid grid-cols-4 gap-px bg-border min-[1600px]:grid-cols-7" data-testid="kpi-strip">
      {items.map(i => (
        <div key={i.label} className="bg-panel px-3 py-2">
          <div className="text-xs text-fg-2"><Marker tone={i.tone} label={i.label} /></div>
          <div className="num mt-0.5 text-left text-lg text-fg">{i.value}</div>
        </div>
      ))}
    </div>
  );
}

function Convergence({ data, onPick }: { data: RunData; onPick: (id: string) => void }) {
  const traces = useMemo(() => {
    const rows = data.rows.map((r, i) => ({ ...r, i }));
    let best = -Infinity;
    const bestX: number[] = [], bestY: (number | null)[] = [];
    for (const r of rows) {
      if ((r.status === "Valid" || r.status === "Baseline") && r.fitness != null && r.feasible) best = Math.max(best, r.fitness);
      bestX.push(r.i); bestY.push(Number.isFinite(best) ? best : null);
    }
    const byStatus = Object.keys(STATUS_STYLE).map(s => {
      const sub = rows.filter(r => r.status === s);
      return {
        type: "scatter", mode: "markers", name: s, x: sub.map(r => r.i), y: sub.map(r => (r.status === "Failed" ? null : r.fitness)),
        customdata: sub.map(r => r.id), text: sub.map(r => r.id), hovertemplate: "%{text}<br>fitness %{y:.4g}<extra></extra>",
        marker: { color: STATUS_STYLE[s].color, symbol: STATUS_STYLE[s].symbol, size: 7, line: { width: 0 } }
      };
    }).filter(t => t.x.length > 0);
    return [...byStatus, { type: "scatter", mode: "lines", name: "best so far", x: bestX, y: bestY, line: { color: "#D8DDE3", width: 1.5, shape: "hv" }, hoverinfo: "skip" }];
  }, [data]);
  return <Plot testId="plot-convergence" data={traces as any} layout={{ xaxis: { title: { text: "evaluation" } }, yaxis: { title: { text: "fitness" } } }} onPointClick={id => onPick(String(id))} />;
}

function Pareto({ data, onPick }: { data: RunData; onPick: (id: string) => void }) {
  const objs = data.columns.objectives;
  const [ax, setAx] = useState<[string, string]>([objs[0] ?? "", objs[1] ?? objs[0] ?? ""]);
  useEffect(() => setAx([objs[0] ?? "", objs[1] ?? objs[0] ?? ""]), [objs.join(",")]);
  const pareto = (data.pareto?.Points ?? []) as { Iteration: number; Variant: number }[];
  const front = new Set(pareto.map(pt => `Gen${pt.Iteration}_Var${pt.Variant}`));
  const traces = useMemo(() => {
    const rows = data.rows.filter(r => r.objectives[ax[0]] != null && r.objectives[ax[1]] != null);
    const groups: { name: string; filter: (r: VariantRow) => boolean; color: string; symbol: string; size: number }[] = [
      { name: "Pareto front", filter: r => front.has(r.id), color: "#E69F00", symbol: "circle", size: 10 },
      { name: "feasible", filter: r => !front.has(r.id) && r.feasible && r.status !== "Baseline", color: "#56B4E9", symbol: "circle", size: 7 },
      { name: "infeasible", filter: r => !front.has(r.id) && !r.feasible && r.status !== "Baseline", color: "#8B949E", symbol: "triangle-up", size: 7 },
      { name: "baseline", filter: r => r.status === "Baseline", color: "#F0E442", symbol: "diamond", size: 10 }
    ];
    return groups.map(g => {
      const sub = rows.filter(g.filter);
      return {
        type: "scatter", mode: "markers", name: g.name, x: sub.map(r => r.objectives[ax[0]]), y: sub.map(r => r.objectives[ax[1]]),
        customdata: sub.map(r => r.id), text: sub.map(r => `${r.id}<br>${Object.entries(r.parameters).map(([k, v]) => `${k} ${fmt(v)}`).join("<br>")}`),
        hovertemplate: `%{text}<br>${ax[0]} %{x:.4g}<br>${ax[1]} %{y:.4g}<extra></extra>`, marker: { color: g.color, symbol: g.symbol, size: g.size }
      };
    }).filter(t => t.x.length > 0);
  }, [data, ax, pareto.length]);
  if (objs.length < 2) return <div className="p-2 text-sm text-fg-2">Single objective: see the convergence plot.</div>;
  return (
    <div>
      <div className="flex gap-2 px-2 pt-1 text-xs text-fg-2">
        x <select aria-label="Pareto x" value={ax[0]} onChange={e => setAx([e.target.value, ax[1]])}>{objs.map(o => <option key={o}>{o}</option>)}</select>
        y <select aria-label="Pareto y" value={ax[1]} onChange={e => setAx([ax[0], e.target.value])}>{objs.map(o => <option key={o}>{o}</option>)}</select>
      </div>
      <Plot testId="plot-pareto" height={232} data={traces as any} layout={{ xaxis: { title: { text: ax[0] } }, yaxis: { title: { text: ax[1] } } }} onPointClick={id => onPick(String(id))} />
    </div>
  );
}

function Failures({ data }: { data: RunData }) {
  const stages = ["PreConstraint", "Geometry", "Mesh", "StageGate", "Solver", "PostConstraint"];
  const counts = stages.map(s => data.rows.filter(r => r.failedStage === s).length);
  const margins = data.columns.constraints.map(c => {
    const vals = data.rows.map(r => r.constraints[c]).filter((v): v is number => v != null);
    return { c, min: Math.min(...vals), violated: vals.filter(v => v < 0).length };
  });
  const traces = [
    { type: "bar", orientation: "h", name: "evaluations stopped at stage", y: stages, x: counts, marker: { color: stages.map(s => (s === "PostConstraint" || s === "PreConstraint" ? "#E69F00" : "#D55E00")) }, hovertemplate: "%{y}: %{x}<extra></extra>" }
  ];
  return (
    <div>
      <Plot testId="plot-failures" height={170} data={traces as any} layout={{ margin: { l: 96, r: 12, t: 4, b: 24 }, showlegend: false, yaxis: { automargin: true } }} />
      <table className="mx-2 mb-1 w-[calc(100%-16px)] text-xs">
        <thead className="text-left text-fg-2"><tr><th className="font-normal">Constraint</th><th className="num font-normal">min. margin</th><th className="num font-normal">violated</th></tr></thead>
        <tbody>{margins.map(m => <tr key={m.c}><td className="mono">{m.c}</td><td className={`num ${m.min < 0 ? "text-bad" : ""}`}>{fmt(m.min)}</td><td className="num">{m.violated}</td></tr>)}</tbody>
      </table>
    </div>
  );
}

function OutcomePanel({ data }: { data: RunData }) {
  const o = data.specHistory?.Outcome;
  if (!o) return null;
  return (
    <Panel id="outcome" title="Outcome against the reference specification">
      <div className="grid grid-cols-1 gap-4 text-sm min-[1500px]:grid-cols-[320px_1fr]">
        <div>
          <div className="mb-1 text-base"><Marker strong tone={outcomeTone(o.Classification)} label={outcomeLabel(o.Classification)} /></div>
          <p className="text-fg-2">{o.Reason}</p>
          <div className="mt-2">
            <KV k="Reference" v={`${o.ReferenceSource ?? "—"}${o.ReferenceSpecVersion ? ` ${o.ReferenceSpecVersion}` : ""}`} />
            <KV k="Baseline" v={o.BaselineId ?? "none"} />
            <KV k="Candidates feasible under reference" v={`${o.FeasibleUnderReference} / ${o.Candidates}`} />
            {o.UndecidedUnderReference > 0 && <KV k="Undecidable from stored data" v={o.UndecidedUnderReference} />}
          </div>
        </div>
        <div>
          {o.Gains.length > 0 && (
            <table className="w-full">
              <thead className="text-left text-xs text-fg-2"><tr><th className="font-normal">Objective ({o.BestId})</th><th className="num font-normal">baseline</th><th className="num font-normal">best</th><th className="num font-normal">gain</th><th className="num font-normal">band</th><th className="pl-3 font-normal">verdict</th></tr></thead>
              <tbody>
                {o.Gains.map(g => (
                  <tr key={g.Objective} className="border-t border-border/60">
                    <td className="mono">{g.Objective}<Unit name={g.Objective} /> <span className="text-fg-3">{g.Direction === "Minimize" ? "min" : "max"}</span></td>
                    <td className="num">{fmt(g.Baseline)}</td><td className="num">{fmt(g.Value)}</td>
                    <td className="num">{pct(g.RelativeGain)}</td><td className="num">± {pct(g.Band)}</td>
                    <td className="pl-3"><Marker tone={g.Significant ? "ok" : g.SignificantlyWorse ? "bad" : "neutral"} label={g.Significant ? "significant" : g.SignificantlyWorse ? "significantly worse" : "within band"} /></td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          <p className="mono mt-2 text-xs text-fg-2">{o.BandMethod}</p>
          {o.Notes.map(n => <p key={n} className="text-xs text-fg-2">{n}</p>)}
        </div>
      </div>
    </Panel>
  );
}

const helper = createColumnHelper<VariantRow>();

function VariantTable({ data, selected, onSelect, fill }: { data: RunData; selected: string | null; onSelect: (id: string) => void; fill: boolean }) {
  const [sorting, setSorting] = useState<SortingState>([]);
  const [filter, setFilter] = useState<string>("All");
  const columns = useMemo(() => [
    helper.accessor("id", { header: "Gen/Var", cell: i => <span className="mono">{i.getValue()}</span> }),
    helper.accessor("status", { header: "Status", cell: i => <Marker tone={statusTone(i.getValue())} label={i.getValue()} /> }),
    helper.accessor("failedStage", { header: "Failed stage", cell: i => <span className="mono text-fg-2">{i.getValue() === "None" ? "" : i.getValue()}</span> }),
    helper.accessor("fitness", { header: "Fitness", cell: i => <span className="num block">{fmt(i.getValue())}</span> }),
    ...data.columns.objectives.map(o => helper.accessor(r => r.objectives[o], { id: `obj_${o}`, header: () => <span>{o}<Unit name={o} /></span>, cell: i => <span className="num block">{fmt(i.getValue() as number)}</span> })),
    ...data.columns.constraints.map(c => helper.accessor(r => r.constraints[c], { id: `con_${c}`, header: () => <span>margin {c}</span>, cell: i => { const v = i.getValue() as number | undefined; return <span className={`num block ${v != null && v < 0 ? "text-bad" : ""}`}>{fmt(v)}</span>; } })),
    ...data.columns.parameters.map(pn => helper.accessor(r => r.parameters[pn], { id: `par_${pn}`, header: () => <span>{pn}<Unit name={pn} /></span>, cell: i => <span className="num block">{fmt(i.getValue() as number)}</span> })),
    helper.accessor("specVersion", { header: "Spec", cell: i => <span className="mono">{i.getValue() ?? ""}</span> }),
    helper.accessor("resultGrade", { header: "Grade", cell: i => <span className="mono text-fg-2">{i.getValue() ?? ""}</span> })
  ], [data.columns]);
  const rows = useMemo(() => (filter === "All" ? data.rows : data.rows.filter(r => r.status === filter)), [data.rows, filter]);
  const table = useReactTable({ data: rows, columns, state: { sorting }, onSortingChange: setSorting, getCoreRowModel: getCoreRowModel(), getSortedRowModel: getSortedRowModel() });

  const exportCsv = () => {
    const header = table.getAllLeafColumns().map(c => c.id);
    const lines = [header.join(";"), ...table.getRowModel().rows.map(r => r.getAllCells().map(c => String(c.getValue() ?? "")).join(";"))];
    const blob = new Blob([lines.join("\n")], { type: "text/csv" });
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = `variants_${data.dir.label}.csv`;
    a.click();
  };

  return (
    <Panel title={`All evaluations (${rows.length})`} className={fill ? "h-full" : ""} bodyClass={fill ? "p-0 overflow-auto" : "p-0 overflow-auto max-h-[560px]"} actions={
      <>
        <select aria-label="Status filter" value={filter} onChange={e => setFilter(e.target.value)} className="h-6 text-xs">
          {["All", "Valid", "Infeasible", "Failed", "Baseline"].map(s => <option key={s}>{s}</option>)}
        </select>
        <Button variant="ghost" onClick={exportCsv}>Export CSV</Button>
      </>
    }>
      <table className="w-full text-sm" data-testid="variant-table">
        <thead className="sticky top-0 z-10 bg-panel">
          {table.getHeaderGroups().map(hg => (
            <tr key={hg.id} className="border-b border-border">
              {hg.headers.map(h => (
                <th key={h.id} className="cursor-pointer select-none whitespace-nowrap px-2 py-1 text-left text-xs font-normal text-fg-2 hover:text-fg" onClick={h.column.getToggleSortingHandler()}>
                  {flexRender(h.column.columnDef.header, h.getContext())}{{ asc: " ▲", desc: " ▼" }[h.column.getIsSorted() as string] ?? ""}
                </th>
              ))}
            </tr>
          ))}
        </thead>
        <tbody>
          {table.getRowModel().rows.map(r => (
            <tr key={r.id} onClick={() => onSelect(r.original.id)} className={`cursor-pointer border-b border-border/50 hover:bg-raised ${selected === r.original.id ? "bg-raised outline outline-1 -outline-offset-1 outline-accent" : ""}`}>
              {r.getVisibleCells().map(c => <td key={c.id} className="whitespace-nowrap px-2 py-0.5">{flexRender(c.column.columnDef.cell, c.getContext())}</td>)}
            </tr>
          ))}
        </tbody>
      </table>
    </Panel>
  );
}

function VariantDrawer({ ctx, data, row, onClose }: { ctx: AppCtx; data: RunData; row: VariantRow; onClose: () => void }) {
  const [show3d, setShow3d] = useState(false);
  const written = useApi<NativeValuesRecord[]>(`/api/projects/${encodeURIComponent(ctx.project)}/native-values${qs({ dir: data.dir.id, variant: row.id, source: ctx.source === "local" ? null : ctx.source })}`);
  const stlRel = row.stlPath ? row.stlPath.replace(/\\/g, "/").split("/").pop() : null;
  const relDir = data.dir.id ? `${data.dir.id}/` : "";
  return (
    <Panel title={`Variant ${row.id}`} actions={<Button variant="ghost" onClick={onClose}>Close</Button>} bodyClass="p-3 overflow-auto max-h-[560px]">
      <div className="mb-2"><Marker strong tone={statusTone(row.status)} label={`${row.status}${row.failedStage !== "None" ? ` · ${row.failedStage}` : ""}`} /></div>
      {row.thumbnail ? <img src={fileUrl(ctx.project, row.thumbnail, ctx.source)} alt={`Isometric thumbnail of ${row.id}`} className="mb-2 block w-full border border-border" />
        : <div className="mb-2 border border-border p-3 text-xs text-fg-2">No thumbnail. Render with <span className="mono">--thumbnails</span>.</div>}
      {stlRel && ctx.source === "local" && (
        <div className="mb-2">
          {show3d ? <StlViewer url={fileUrl(ctx.project, `${relDir}${stlRel}`)} onClose={() => setShow3d(false)} /> : <Button onClick={() => setShow3d(true)}>Open 3D preview</Button>}
        </div>
      )}
      <Section title="Objectives" values={row.objectives} />
      <Section title="Constraint margins (≥ 0 feasible)" values={row.constraints} bad={v => v < 0} />
      <Section title="Design parameters" values={row.parameters} />
      <Section title="Metrics" values={row.metrics} />
      <WrittenValues records={written.data} />
      <KV k="Spec version" v={row.specVersion ?? "—"} />
      <KV k="Result grade" v={row.resultGrade ?? "—"} />
      <KV k="Fidelity" v={row.fidelity} />
    </Panel>
  );
}

function Section({ title, values, bad }: { title: string; values: Record<string, number>; bad?: (v: number) => boolean }) {
  const entries = Object.entries(values);
  if (entries.length === 0) return null;
  return (
    <div className="mb-2">
      <div className="mb-0.5 text-xs uppercase tracking-wider text-fg-2">{title}</div>
      {entries.map(([k, v]) => <KV key={k} k={<span className="mono">{k}</span>} v={<span className={bad?.(v) ? "text-bad" : ""}>{fmt(v)}</span>} unit={undefined} />)}
    </div>
  );
}
