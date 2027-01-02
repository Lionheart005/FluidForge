import { useState } from "react";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import type { FemSummary, PrintSheet, ResultsImage, ResultsSummary } from "../../shared/types";
import { fmt, qs, resultImageUrl, useApi } from "../api";
import type { AppCtx } from "../App";
import { Empty, ErrorLine, KV, Markdown, Marker, Panel, type Tone } from "../ui";

const stepTone = (s: string): Tone =>
  s === "Completed" ? "ok" : s === "Failed" ? "bad" : s === "PausedForApproval" ? "warn" : s === "Running" ? "run" : "neutral";

const duration = (sec: number | null) => {
  if (sec == null) return "—";
  if (sec < 60) return `${sec} s`;
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60);
  return h > 0 ? `${h} h ${String(m).padStart(2, "0")} min` : `${m} min ${String(sec % 60).padStart(2, "0")} s`;
};
const stamp = (iso: string | null | undefined) => (iso ? iso.replace("T", " ").replace("Z", " UTC").slice(0, 20) : "—");

const THICKNESS_SOURCE_LABEL: Record<string, string> = {
  Printer: "Printer",
  UserOverride: "User override",
  PartScaleFallback: "Part-scale fallback"
};

function formatBuildDirection(ps: PrintSheet): string {
  if (ps.buildDirectionLabel) return ps.buildDirectionLabel;
  if (ps.buildDirection) return `[${ps.buildDirection.map(v => fmt(v)).join(", ")}]`;
  return "—";
}

function formatMinThickness(ps: PrintSheet): string {
  const src = ps.minThicknessSource ? (THICKNESS_SOURCE_LABEL[ps.minThicknessSource] ?? ps.minThicknessSource) : null;
  if (ps.minMemberThicknessMm != null) return src ? `${fmt(ps.minMemberThicknessMm)} mm (${src})` : `${fmt(ps.minMemberThicknessMm)} mm`;
  return src ?? "—";
}

/** WP 7.5-FEM.3B: largest deviation of the calculation surface from the manufacturing STL. */
export function formatSurfaceDeviation(s: FemSummary): string {
  if (s.surfaceRemeshMaxDevMm == null) return "—";
  if (s.surfaceRemeshMaxDevMm === 0 && s.usedSurfaceRemesh !== true) return "0 mm (STL meshed unchanged)";
  return `${fmt(s.surfaceRemeshMaxDevMm)} mm (simplified copy)`;
}

/**
 * Results tab: the agent's summary of the project (design_summary.md first) next to the facts the files hold
 * (workflow steps and durations, evaluations, specification outcome) and the result images. Nothing is generated or
 * interpreted here: every number names the file it comes from.
 */
export function ResultsView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const res = useApi<ResultsSummary>(`/api/projects/${p}/results/summary${qs({ source: ctx.source === "local" ? null : ctx.source, t: String(ctx.overview?.runState ?? "") })}`);
  const [open, setOpen] = useState<ResultsImage | null>(null);
  const d = res.data;
  const nothing = !!d && !d.summary && !d.workflow && !d.metrics.run && !d.metrics.spec && !d.metrics.summaryJson && !d.printSheet && !d.femSummary && d.images.length === 0;
  // 7.5.6: two columns from 1200 px on; the right column is resizable and remembered.
  const vw = useViewportWidth();
  const twoCols = vw >= 1200;
  const side = useStoredSize("ff.layout.results.sideWidth", 380, 300, 680);
  const sideMax = Math.max(300, Math.min(680, vw - 148 - 300 - 5 - 360));
  const sidePx = clampSize(side.size, 300, sideMax);

  return (
    <div className={`grid gap-px bg-border ${twoCols ? "" : "grid-cols-1"}`} style={twoCols ? { gridTemplateColumns: `minmax(0,1fr) 5px ${sidePx}px` } : undefined} data-testid="results-view">
      {res.error && <div className="col-span-full"><ErrorLine error={res.error} /></div>}
      {!d && !res.error && <div className="bg-panel p-4 text-sm text-fg-2 col-span-full">Loading…</div>}
      {d && nothing && (
        <div className="bg-panel p-4 text-sm col-span-full" data-testid="results-empty">
          <Marker tone="neutral" label={<span className="text-fg">No results yet for <span className="mono">{ctx.project}</span></span>} />
          <p className="mt-1 text-fg-2">
            There is no summary, workflow state, evaluation table or image to show{d.hasResultsDir ? "" : " (no results folder for this source)"}. Once the agent wrote
            <span className="mono"> design_summary.md</span> and a run produced results, they appear here. Pre-Flight shows the inspection sheet before the first run.
          </p>
        </div>
      )}
      {d && !nothing && (
        <>
          <div className="min-w-0 space-y-px bg-border">
            <Panel title={d.summary ? "Summary" : "Summary (not written yet)"} actions={d.summary && <span className="mono text-xs text-fg-2" title={`Last modified ${d.summary.updatedAt}`}>{d.summary.sourcePath} · {stamp(d.summary.updatedAt)}</span>}>
              {d.summary ? (
                <div data-testid="results-summary">
                  <Markdown text={d.summary.markdown} />
                  {d.summary.truncated && <p className="mt-2 text-xs text-warn">The file is larger than 512 KB; only the beginning is shown.</p>}
                </div>
              ) : (
                <div className="text-sm"><Marker tone="warn" label="No design_summary.md (or results_summary.md / summary.md) found" />
                  <p className="mt-1 text-fg-2">The agent writes it into <span className="mono">src/projects*/{ctx.project}/design_summary.md</span> (template docs/templates/design_summary.template.md).</p></div>
              )}
              {d.otherSummaries.length > 0 && (
                <p className="mt-2 text-xs text-fg-2">Also present (not shown): {d.otherSummaries.map(o => <span key={o.sourcePath} className="mono mr-2">{o.sourcePath}</span>)}</p>
              )}
            </Panel>

            <Panel collapsible defaultOpen storageKey="ff.panel.results.images" title={`Result images (${d.images.length}${d.imagesTruncated ? "+" : ""})`}>
              {d.images.length === 0 ? <Empty>No images yet (<span className="mono">media/</span> of the project or PNG / JPEG / WebP below the results folder).</Empty> : (
                <>
                  <ul className="grid grid-cols-[repeat(auto-fill,minmax(200px,1fr))] gap-2" data-testid="results-gallery">
                    {d.images.map(img => (
                      <li key={img.ref} className="border border-border bg-bg">
                        <button type="button" className="block w-full" onClick={() => setOpen(img)} aria-label={`Open image ${img.ref}`}>
                          <img src={resultImageUrl(ctx.project, img.ref, ctx.source)} alt={`Result image ${img.name}`} loading="lazy" className="block h-36 w-full object-contain" />
                        </button>
                        <div className="truncate border-t border-border px-1.5 py-0.5 text-xs text-fg-2" title={`${img.ref} · ${stamp(img.updatedAt)}`}>
                          <span className="mono">{img.ref.replace(/^results\//, "")}</span>
                        </div>
                      </li>
                    ))}
                  </ul>
                  {d.imagesTruncated && <p className="mt-2 text-xs text-fg-2">More images exist; the newest 40 are listed.</p>}
                </>
              )}
            </Panel>
          </div>

          {twoCols && <ResizeHandle direction="col" grow={-1} size={sidePx} min={300} max={sideMax} onChange={side.set} onReset={side.reset} label="Resize side column" />}
          <div className="min-w-0 space-y-px bg-border">
            <Panel collapsible defaultOpen storageKey="ff.panel.results.workflow" title="Workflow" actions={d.workflow && <span className="mono text-xs text-fg-2">workflow-state.json</span>}>
              {d.workflow ? (
                <div className="text-sm" data-testid="results-workflow">
                  <div className="mb-2"><Marker strong tone={stepTone(d.workflow.overallStatus ?? "")} label={d.workflow.overallStatus ?? "Unknown"} />
                    <span className="ml-2 text-fg-2">{d.workflow.name ?? ""}</span></div>
                  <KV k="Started" v={stamp(d.workflow.startedUtc)} />
                  <KV k="Last update" v={stamp(d.workflow.updatedUtc)} />
                  <KV k="Elapsed (start → last update)" v={duration(d.workflow.totalDurationSec)} />
                  <table className="mt-2 w-full text-sm">
                    <thead className="text-left text-xs text-fg-2"><tr><th className="font-normal">Step</th><th className="font-normal">Status</th><th className="num font-normal">Duration</th><th className="num font-normal">Candidates in → out</th></tr></thead>
                    <tbody>
                      {d.workflow.steps.map(s => (
                        <tr key={s.id} className="border-t border-border/60 align-top">
                          <td className="mono">{s.id}{s.type ? <span className="text-fg-3"> {s.type}</span> : null}</td>
                          <td><Marker tone={stepTone(s.status)} label={s.status} /></td>
                          <td className="num">{duration(s.durationSec)}</td>
                          <td className="num">{s.inputCount ?? "—"} → {s.outputCount ?? "—"}</td>
                        </tr>
                      ))}
                      {d.workflow.steps.length === 0 && <tr><td colSpan={4} className="py-1 text-fg-2">No steps recorded.</td></tr>}
                    </tbody>
                  </table>
                  {d.workflow.steps.filter(s => s.error).map(s => <p key={s.id} className="mt-1 text-xs text-bad">{s.id}: {s.error}</p>)}
                </div>
              ) : <Empty>No <span className="mono">workflow-state.json</span> (single-loop run, or not started).</Empty>}
            </Panel>

            <Panel title="Key figures">
              <div className="text-sm" data-testid="results-metrics">
                {d.metrics.run ? (
                  <>
                    <KV k="Evaluations" v={d.metrics.run.evaluations} />
                    <KV k="Valid" v={d.metrics.run.valid} />
                    <KV k="Feasible" v={d.metrics.run.feasible} />
                    <KV k="Failed" v={d.metrics.run.failed} />
                    <KV k="Best valid fitness" v={d.metrics.run.bestFitness != null ? `${fmt(d.metrics.run.bestFitness)} (${d.metrics.run.bestId})` : "none"} />
                    <p className="mono mt-0.5 text-xs text-fg-3">{d.metrics.run.sourcePath}</p>
                  </>
                ) : <p className="text-fg-2">No <span className="mono">results.csv</span> with evaluations yet.</p>}
                {d.metrics.spec && (
                  <div className="mt-2 border-t border-border/60 pt-1">
                    <KV k="Specification version" v={d.metrics.spec.currentVersion ?? "—"} />
                    <KV k="Outcome" v={d.metrics.spec.outcome ?? "—"} />
                    {d.metrics.spec.versions != null && <KV k="Versions recorded" v={d.metrics.spec.versions} />}
                    <p className="mono mt-0.5 text-xs text-fg-3">{d.metrics.spec.sourcePath}</p>
                  </div>
                )}
                {d.metrics.summaryJson && d.metrics.summaryJson.entries.length > 0 && (
                  <div className="mt-2 border-t border-border/60 pt-1">
                    {d.metrics.summaryJson.entries.map(e => <KV key={e.key} k={<span className="mono">{e.key}</span>} v={e.value} />)}
                    <p className="mono mt-0.5 text-xs text-fg-3">{d.metrics.summaryJson.sourcePath}</p>
                  </div>
                )}
              </div>
            </Panel>

            {d.printSheet && (
              <Panel collapsible defaultOpen storageKey="ff.panel.results.printSheet" title="Print assumptions"
                actions={<span className="mono text-xs text-fg-2">{d.printSheet.source ? `${d.printSheet.source} · ` : ""}print_sheet.json</span>}>
                <div className="text-sm" data-testid="results-print-sheet">
                  {d.printSheet.assumptionsSummary && (
                    <p className="mb-2 border border-border bg-bg px-2.5 py-1.5 text-xs text-fg" data-testid="print-sheet-summary">
                      {d.printSheet.assumptionsSummary}
                    </p>
                  )}
                  <KV k="Material" v={d.printSheet.material ?? "—"} />
                  <KV k="Infill" v={d.printSheet.infillPercent != null ? `${fmt(d.printSheet.infillPercent)} %` : "—"} />
                  <KV k="Build direction" v={formatBuildDirection(d.printSheet)} />
                  <KV k="Layer model" v={d.printSheet.layerModelActive == null ? "—" : d.printSheet.layerModelActive ? "Active (orthotropic)" : "Inactive"} mono={false} />
                  <KV k="Thinnest member" v={formatMinThickness(d.printSheet)} />
                  <KV k="Process" v={d.printSheet.process ?? "—"} />
                  <KV k="Overhang rule" v={d.printSheet.overhangRuleDeg != null ? `${fmt(d.printSheet.overhangRuleDeg)} deg` : "—"} />
                  <KV k="Bridge length" v={d.printSheet.bridgeLengthMm != null ? `${fmt(d.printSheet.bridgeLengthMm)} mm` : "—"} />
                  {d.printSheet.splitPartNote && (
                    <div className="mt-1.5 border-t border-border/60 pt-1.5 text-xs" data-testid="print-sheet-split-note">
                      <div className="text-fg-2">Split-part note</div>
                      <p className="mt-0.5 text-fg">{d.printSheet.splitPartNote}</p>
                    </div>
                  )}
                  <p className="mono mt-1 text-xs text-fg-3">
                    {d.printSheet.sourcePath}{d.printSheet.otherCount > 0 ? ` (+${d.printSheet.otherCount} other)` : ""}
                  </p>
                </div>
              </Panel>
            )}

            {d.femSummary && (
              <Panel collapsible defaultOpen storageKey="ff.panel.results.femMesh" title="Calculation mesh"
                actions={<span className="mono text-xs text-fg-2">CalculiX · fem_summary.json</span>}>
                <div className="text-sm" data-testid="results-fem-summary">
                  <KV k="Surface deviation" v={<span data-testid="fem-surface-deviation">{formatSurfaceDeviation(d.femSummary)}</span>} />
                  <KV k="Elements" v={d.femSummary.elements != null ? fmt(d.femSummary.elements) : "—"} />
                  <KV k="Thin-wall size" v={d.femSummary.targetElementSizeMm != null ? `${fmt(d.femSummary.targetElementSizeMm)} mm` : "—"} />
                  <KV k="Thinnest wall" v={d.femSummary.minWallThicknessMm != null ? `${fmt(d.femSummary.minWallThicknessMm)} mm` : "—"} />
                  <KV k="Max. von Mises" v={d.femSummary.maxVonMisesMPa != null ? `${fmt(d.femSummary.maxVonMisesMPa)} MPa` : "—"} />
                  <KV k="Min. safety factor" v={d.femSummary.minSafetyFactor != null ? fmt(d.femSummary.minSafetyFactor) : "—"} />
                  <p className="mt-1 text-xs text-fg-2">Deviation of the calculation surface from the manufacturing STL; the manufacturing STL is never changed.</p>
                  <p className="mono mt-0.5 text-xs text-fg-3">
                    {d.femSummary.sourcePath}{d.femSummary.otherCount > 0 ? ` (+${d.femSummary.otherCount} other)` : ""}
                  </p>
                </div>
              </Panel>
            )}
          </div>
        </>
      )}

      {open && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/80 p-6" role="dialog" aria-modal="true" aria-label={`Image ${open.name}`}
          onClick={() => setOpen(null)} onKeyDown={e => { if (e.key === "Escape") setOpen(null); }}>
          <div className="flex max-h-full max-w-full flex-col border border-border bg-panel" onClick={e => e.stopPropagation()}>
            <div className="flex items-center justify-between gap-4 border-b border-border px-3 py-1 text-xs text-fg-2">
              <span className="mono truncate">{open.ref} · {stamp(open.updatedAt)}</span>
              <button autoFocus className="h-6 border border-border px-2 text-fg hover:border-fg-3" onClick={() => setOpen(null)}>Close</button>
            </div>
            <img src={resultImageUrl(ctx.project, open.ref, ctx.source)} alt={`Result image ${open.name}`} className="block max-h-[80vh] max-w-full object-contain" />
          </div>
        </div>
      )}
    </div>
  );
}
