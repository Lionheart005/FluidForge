import { useCallback, useEffect, useMemo, useState } from "react";
import type { InspectionBoundaryZone, LockCheck, PreFlightData, RunData } from "../../shared/types";
import { fileUrl, fmt, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { ImageLightbox, type LightboxImage } from "../components/ImageLightbox";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import { IntegrityPanel, LockPanel, PresetTable } from "../components/TrustPanels";
import { designFreedomLevel } from "../../shared/designFreedom";
import { Button, KV, Markdown, Marker, Panel } from "../ui";

const SIDE = { min: 320, max: 800 };
const HANDLE = 5;

type PreFlight = PreFlightData;
type Inspection = PreFlightData["inspection"] | undefined;

/** Overview sheet first, then the individual views (WP 7.5.3); legacy renders give the sheet only. */
export function inspectionImages(project: string, insp: Inspection): (LightboxImage & { tab: string })[] {
  if (!insp) return [];
  const out: (LightboxImage & { tab: string })[] = [];
  if (insp.sheet) out.push({ tab: "Overview sheet", label: "Overview sheet", src: fileUrl(project, insp.sheet),
    alt: "Engineering inspection sheet: orthographic views, isometric view, cross-section and boundary zones" });
  for (const v of insp.views ?? []) out.push({ tab: v.label.replace(/ view$/, ""), label: v.label, src: fileUrl(project, v.path), alt: `Inspection view: ${v.label}` });
  return out;
}

/** Combined strip first, then one image per parameter; legacy renders give the combined strip only. */
export function stripGalleryImages(project: string, insp: Inspection): (LightboxImage & { tab: string })[] {
  if (!insp) return [];
  const out: (LightboxImage & { tab: string })[] = [];
  if (insp.strip) out.push({ tab: "Combined strip", label: "Parameter extremes: combined strip", src: fileUrl(project, insp.strip),
    alt: "Parameter strip: minimum, nominal and maximum geometry of the most influential parameters" });
  for (const p of insp.parameterStrips ?? []) {
    const label = `${p.parameter}${p.unit ? ` [${p.unit}]` : ""}: Min / Nominal / Max`;
    out.push({ tab: p.parameter, label, src: fileUrl(project, p.path), alt: `Parameter extremes of ${p.parameter}` });
  }
  return out;
}

/** Tab switcher (only with more than one image) plus the active image; a click on the image opens the lightbox. */
function ImageGallery({ images, active, onSelect, onOpen, label, testId }: {
  images: (LightboxImage & { tab: string })[]; active: number; onSelect: (i: number) => void; onOpen: () => void; label: string; testId: string;
}) {
  const idx = Math.min(active, images.length - 1);
  useEffect(() => { if (active !== idx) onSelect(idx); }, [active, idx, onSelect]);
  const img = images[idx];
  return (
    <div data-testid={testId}>
      {images.length > 1 && (
        <div className="flex flex-wrap gap-px border-b border-border bg-border" role="tablist" aria-label={`${label}s`}>
          {images.map((im, i) => (
            <button key={im.src} type="button" role="tab" aria-selected={i === idx} onClick={() => onSelect(i)}
              className={`h-7 px-3 text-xs ${i === idx ? "bg-raised text-fg" : "bg-panel text-fg-2 hover:text-fg"}`}>{im.tab}</button>
          ))}
        </div>
      )}
      <button type="button" className="block w-full cursor-zoom-in" onClick={onOpen} title="Click to zoom" aria-label={`Zoom ${img.label}`}>
        <img src={img.src} alt={img.alt ?? img.label} className="block w-full" />
      </button>
    </div>
  );
}

interface Variation {
  SampleCount: number; VolumeSpreadPct: number; SurfaceAreaSpreadPct: number; BBoxVolumeSpreadPct: number; ShapeDeviationPct: number;
  EffectiveSpreadPct: number; ExtremeWatertightCount: number; ExtremeTotalCount: number;
}

/** WP 7.5.2: informative warnings only (never a blocker): small spread for the chosen design freedom, non-watertight extremes (acceptable in part at level 5). */
export function variationWarnings(v: Variation | null | undefined, designFreedom: number | null | undefined): string[] {
  if (!v) return [];
  const warnings: string[] = [];
  const level = designFreedomLevel(designFreedom);
  if (level.minEffectiveSpreadPct != null && v.EffectiveSpreadPct < level.minEffectiveSpreadPct)
    warnings.push(`Small design-space variation for freedom level ${level.level} (${fmt(v.EffectiveSpreadPct)} % < ${level.minEffectiveSpreadPct} %)`);
  if (v.ExtremeWatertightCount < v.ExtremeTotalCount) {
    if (!level.allowFailingExtremes)
      warnings.push(`${v.ExtremeTotalCount - v.ExtremeWatertightCount} of ${v.ExtremeTotalCount} parameter extremes not watertight`);
    else if (v.ExtremeTotalCount > 0 && v.ExtremeWatertightCount === 0)
      warnings.push(`All ${v.ExtremeTotalCount} parameter extremes not watertight (even at freedom level ${level.level}, keep some valid extremes)`);
  }
  return warnings;
}

function VariationBlock({ v, designFreedom }: { v: Variation; designFreedom?: number }) {
  const level = designFreedomLevel(designFreedom);
  const warnings = variationWarnings(v, designFreedom);
  const failedExtremes = v.ExtremeTotalCount - v.ExtremeWatertightCount;
  const watertightText = failedExtremes > 0 && level.allowFailingExtremes && v.ExtremeWatertightCount > 0
    ? `${v.ExtremeWatertightCount} / ${v.ExtremeTotalCount} (failures acceptable at level ${level.level})`
    : `${v.ExtremeWatertightCount} / ${v.ExtremeTotalCount}`;
  return (
    <div className="mt-2 border-t border-border pt-2" data-testid="variation">
      <div className="mb-1 text-xs text-fg-2">Design-space variation (Min / Nominal / Max, {v.SampleCount} samples, freedom level {level.level})</div>
      <KV k="Effective spread" v={fmt(v.EffectiveSpreadPct)} unit="%" />
      <KV k="Volume / area / bbox spread" v={`${fmt(v.VolumeSpreadPct)} / ${fmt(v.SurfaceAreaSpreadPct)} / ${fmt(v.BBoxVolumeSpreadPct)}`} unit="%" />
      <KV k="Shape deviation" v={fmt(v.ShapeDeviationPct)} unit="%" />
      <KV k="Watertight extremes" v={watertightText} />
      {warnings.map(w => <div key={w} className="mt-1" data-testid="variation-warning"><Marker tone="warn" label={w} title="Informative only; never blocks a run" /></div>)}
    </div>
  );
}

/** 6B.3: Engineering Inspection Sheet, agent design summary and trust checks -- before any server hours are spent. */
export function PreFlightView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const pf = useApi<PreFlight>(`/api/projects/${p}/preflight`);
  const runDir = ctx.overview?.runDirs.find(d => d.hasResults)?.id ?? "";
  const run = useApi<RunData>(ctx.overview?.runDirs.length ? `/api/projects/${p}/run${qs({ dir: runDir, source: ctx.source === "local" ? null : ctx.source })}` : null);
  const lock = useApi<LockCheck>(`/api/projects/${p}/lock-check${qs({ dir: runDir, source: ctx.source === "local" ? null : ctx.source })}`);
  const s = pf.data?.inspection.summary;
  const insp = pf.data?.inspection;
  const sheetImages = useMemo(() => inspectionImages(ctx.project, insp), [ctx.project, insp]);
  const stripImages = useMemo(() => stripGalleryImages(ctx.project, insp), [ctx.project, insp]);
  const [viewIdx, setViewIdx] = useState(0);
  const [stripIdx, setStripIdx] = useState(0);
  const [lightbox, setLightbox] = useState<{ images: LightboxImage[]; index: number } | null>(null);
  const closeLightbox = useCallback(() => setLightbox(null), []);
  const zones: InspectionBoundaryZone[] = Array.isArray(s?.BoundaryZones) ? s!.BoundaryZones : [];
  const params: [string, unknown][] = s?.Parameters && typeof s.Parameters === "object" ? Object.entries(s.Parameters) : [];

  // Two columns from 1200 px on (7.5.6); the right column is resizable and the width is remembered.
  const vw = useViewportWidth();
  const twoCols = vw >= 1200;
  const side = useStoredSize("ff.layout.preflight.sideWidth", 440, SIDE.min, SIDE.max);
  const sideMax = Math.max(SIDE.min, Math.min(SIDE.max, vw - 148 - 300 - HANDLE - 360));
  const sidePx = clampSize(side.size, SIDE.min, sideMax);

  return (
    <div className={`grid gap-px bg-border ${twoCols ? "" : "grid-cols-1"}`} style={twoCols ? { gridTemplateColumns: `minmax(0,1fr) ${HANDLE}px ${sidePx}px` } : undefined} data-testid="preflight-view">
      <div className="min-w-0 space-y-px bg-border">
        <Panel title="Engineering inspection sheet" actions={<>
          <span className="mono text-xs text-fg-2">{pf.data?.inspection.renderedUtc ? `rendered ${pf.data.inspection.renderedUtc.replace("T", " ").slice(0, 16)}` : ""}</span>
          {sheetImages.length > 0 && <Button variant="ghost" className="h-6 text-xs" onClick={() => setLightbox({ images: sheetImages, index: viewIdx })}>Zoom / Fullscreen</Button>}
        </>} bodyClass="p-0">
          {sheetImages.length > 0 ? (
            <ImageGallery images={sheetImages} active={viewIdx} onSelect={setViewIdx} label="Inspection view" testId="inspection-views"
              onOpen={() => setLightbox({ images: sheetImages, index: viewIdx })} />
          ) : (
            <div className="p-4 text-sm text-fg-2">
              No inspection sheet yet. Run the pre-flight check (geometry kernel only, no solver):
              <pre className="mono mt-2 border border-border bg-bg p-2 text-fg">{pf.data?.command}</pre>
            </div>
          )}
        </Panel>
        {stripImages.length > 0 && (
          <Panel collapsible defaultOpen storageKey="ff.panel.preflight.strips" title="Parameter extremes (Min / Nominal / Max, same scale per row)" bodyClass="p-0"
            actions={<Button variant="ghost" className="h-6 text-xs" onClick={() => setLightbox({ images: stripImages, index: stripIdx })}>Zoom / Fullscreen</Button>}>
            <ImageGallery images={stripImages} active={stripIdx} onSelect={setStripIdx} label="Parameter strip" testId="parameter-strips"
              onOpen={() => setLightbox({ images: stripImages, index: stripIdx })} />
          </Panel>
        )}
        {lightbox && <ImageLightbox images={lightbox.images} index={lightbox.index} onClose={closeLightbox} />}
        <PresetTable run={run.data} lock={lock.data} />
      </div>
      {twoCols && <ResizeHandle direction="col" grow={-1} size={sidePx} min={SIDE.min} max={sideMax} onChange={side.set} onReset={side.reset} label="Resize side column" />}
      <div className="min-w-0 space-y-px bg-border">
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
              {s.Variation && <VariationBlock v={s.Variation} designFreedom={pf.data?.designFreedom} />}
              {zones.length > 0 && (
                <div className="mt-2 border-t border-border pt-2" data-testid="boundary-zones">
                  <div className="mb-1 text-xs text-fg-2">Boundary zones</div>
                  {zones.map(z => (
                    <div key={z.Role} className="flex items-baseline gap-2 py-0.5">
                      <span className="inline-block h-2.5 w-2.5 shrink-0 border border-border" style={{ backgroundColor: z.Color }} aria-hidden="true" />
                      <span className="shrink-0">{z.Label}</span>
                      <span className="mono min-w-0 truncate text-xs text-fg-2" title={z.Names.join(", ")}>{z.Names.join(", ")}</span>
                    </div>
                  ))}
                </div>
              )}
              {params.length > 0 && (
                <div className="mt-2 border-t border-border pt-2" data-testid="nominal-parameters">
                  <div className="mb-1 text-xs text-fg-2">Nominal parameters</div>
                  <table className="w-full text-sm">
                    <tbody>
                      {params.map(([k, v]) => (
                        <tr key={k} className="border-b border-border/60 last:border-b-0">
                          <td className="mono py-0.5 pr-3 text-fg-2">{k}</td>
                          <td className="num py-0.5 text-right">{typeof v === "number" ? fmt(v, 4) : String(v)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          ) : <div className="text-sm text-fg-2">Not rendered yet.</div>}
        </Panel>
        {pf.data?.printer && (
          <Panel title="Printer (from the brief)">
            <div className="text-sm" data-testid="preflight-printer">
              <KV k="Printer" v={pf.data.printer.PresetName ?? "own values"} mono={false} />
              {pf.data.printer.Process && <KV k="Process" v={pf.data.printer.Process} />}
              {pf.data.printer.BuildVolumeMm && (
                <KV k="Build volume" v={`${pf.data.printer.BuildVolumeMm.X} × ${pf.data.printer.BuildVolumeMm.Y} × ${pf.data.printer.BuildVolumeMm.Z}`} unit="mm" />
              )}
              <KV k="Build direction" v={pf.data.printer.BuildDirection ?? "+Z"} />
              {(pf.data.printerNotices ?? []).map(n => (
                <div key={n} className="mt-1" data-testid="printer-notice"><Marker tone="warn" label={n} title="Notice only; never blocks a run" /></div>
              ))}
              {(pf.data.printerNotices ?? []).length === 0 && <div className="mt-1 text-fg-2">No printer notices.</div>}
            </div>
          </Panel>
        )}
        <Panel collapsible defaultOpen storageKey="ff.panel.preflight.designSummary" title="Agent design summary (design_summary.md)">
          {pf.data?.designSummary ? <Markdown text={pf.data.designSummary} /> : (
            <div className="text-sm"><Marker tone="warn" label="design_summary.md missing" /><p className="mt-1 text-fg-2">The agent must write it (docs/templates/design_summary.template.md).</p></div>
          )}
        </Panel>
      </div>
    </div>
  );
}
