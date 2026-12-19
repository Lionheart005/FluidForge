import type { LockCheck, RunData } from "../../shared/types";
import { fileUrl, fmt, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { IntegrityPanel, LockPanel, PresetTable } from "../components/TrustPanels";
import { KV, Markdown, Marker, Panel } from "../ui";

interface PreFlight {
  designSummary: string | null;
  inspection: { sheet: string | null; strip: string | null; summary: Record<string, any> | null; renderedUtc: string | null };
  command: string;
}

/** 6B.3: Engineering Inspection Sheet, agent design summary and trust checks -- before any server hours are spent. */
export function PreFlightView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const pf = useApi<PreFlight>(`/api/projects/${p}/preflight`);
  const runDir = ctx.overview?.runDirs.find(d => d.hasResults)?.id ?? "";
  const run = useApi<RunData>(ctx.overview?.runDirs.length ? `/api/projects/${p}/run${qs({ dir: runDir, source: ctx.source === "local" ? null : ctx.source })}` : null);
  const lock = useApi<LockCheck>(`/api/projects/${p}/lock-check${qs({ dir: runDir, source: ctx.source === "local" ? null : ctx.source })}`);
  const s = pf.data?.inspection.summary;

  return (
    <div className="grid grid-cols-1 min-[1600px]:grid-cols-[minmax(0,1fr)_440px] gap-px bg-border" data-testid="preflight-view">
      <div className="space-y-px bg-border">
        <Panel title="Engineering inspection sheet" actions={<span className="mono text-xs text-fg-2">{pf.data?.inspection.renderedUtc ? `rendered ${pf.data.inspection.renderedUtc.replace("T", " ").slice(0, 16)}` : ""}</span>} bodyClass="p-0">
          {pf.data?.inspection.sheet ? (
            <a href={fileUrl(ctx.project, pf.data.inspection.sheet)} target="_blank" rel="noreferrer" title="Open full resolution">
              <img src={fileUrl(ctx.project, pf.data.inspection.sheet)} alt="Engineering inspection sheet: orthographic views, isometric view, cross-section and boundary zones" className="block w-full" />
            </a>
          ) : (
            <div className="p-4 text-sm text-fg-2">
              No inspection sheet yet. Render it (geometry kernel only, no solver):
              <pre className="mono mt-2 border border-border bg-bg p-2 text-fg">{pf.data?.command}</pre>
            </div>
          )}
        </Panel>
        {pf.data?.inspection.strip && (
          <Panel title="Parameter extremes (Min / Nominal / Max, same scale per row)" bodyClass="p-0">
            <img src={fileUrl(ctx.project, pf.data.inspection.strip)} alt="Parameter strip: minimum, nominal and maximum geometry of the most influential parameters" className="block w-full" />
          </Panel>
        )}
        <PresetTable run={run.data} lock={lock.data} />
      </div>
      <div className="space-y-px bg-border">
        <IntegrityPanel integrity={ctx.integrity} compact />
        <LockPanel check={lock.data} />
        <Panel title="Measured geometry (inspection-summary.json)">
          {s ? (
            <div className="text-sm">
              <KV k="Bounding box" v={`${fmt(s.BoundingBoxMm?.X)} × ${fmt(s.BoundingBoxMm?.Y)} × ${fmt(s.BoundingBoxMm?.Z)}`} unit="mm" />
              <KV k="Watertight" v={<Marker tone={s.Watertight ? "ok" : "bad"} label={s.Watertight ? "yes" : `no (${s.OpenEdges} open edges)`} />} />
              <KV k="Volume" v={fmt(s.VolumeMm3)} unit="mm³" />
              <KV k="Surface area" v={fmt(s.SurfaceAreaMm2)} unit="mm²" />
              <KV k="Min. thickness (ray estimate)" v={fmt(s.MinThicknessMm, 3)} unit="mm" />
              <KV k="Thickness measured on" v={s.ThicknessOf ?? "—"} mono={false} />
              <KV k="Strip parameters" v={(s.StripParameters ?? []).join(", ") || "—"} />
            </div>
          ) : <div className="text-sm text-fg-2">Not rendered yet.</div>}
        </Panel>
        <Panel title="Agent design summary (design_summary.md)">
          {pf.data?.designSummary ? <Markdown text={pf.data.designSummary} /> : (
            <div className="text-sm"><Marker tone="warn" label="design_summary.md missing" /><p className="mt-1 text-fg-2">The agent must write it (docs/templates/design_summary.template.md).</p></div>
          )}
        </Panel>
      </div>
    </div>
  );
}
