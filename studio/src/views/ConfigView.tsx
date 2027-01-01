import { useMemo, useState } from "react";
import type { LockCheck, NativeMap, NativeValuesRecord, RunData } from "../../shared/types";
import { canonicalTier } from "../../shared/presets";
import { FixedValuesPanel, findNative, findWritten, NativeCell, writtenIndex } from "../components/NativeKeys";
import { api, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { IntegrityPanel, LockPanel, PresetTable } from "../components/TrustPanels";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import { Button, ErrorLine, KV, Marker, Panel } from "../ui";

/** 6B.1/6B.4: trust boundary details, preset & override table, full effective configuration, safe operational edits. */
export function ConfigView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const dirs = ctx.overview?.runDirs ?? [];
  const [dir, setDir] = useState<string | null>(null);
  const activeDir = dir ?? dirs.find(d => d.hasResults)?.id ?? dirs[0]?.id ?? null;
  const src = ctx.source === "local" ? null : ctx.source;
  const run = useApi<RunData>(activeDir != null ? `/api/projects/${p}/run${qs({ dir: activeDir, source: src })}` : null);
  const lock = useApi<LockCheck>(`/api/projects/${p}/lock-check${qs({ dir: activeDir ?? "", source: src })}`);
  const nativeMap = useApi<NativeMap>("/api/native-map");
  // SI-5: a representative record of the values as written (newest case per tool in this result directory).
  const written = useApi<NativeValuesRecord[]>(activeDir != null ? `/api/projects/${p}/native-values${qs({ dir: activeDir, source: src })}` : null);
  const writtenIdx = useMemo(() => writtenIndex(written.data), [written.data]);
  const sample = (written.data ?? []).map(r => r.File.replace(/\.json$/, "")).join(", ");
  // 7.5.6: two columns from 1200 px on; the right column is resizable and remembered.
  const vw = useViewportWidth();
  const twoCols = vw >= 1200;
  const side = useStoredSize("ff.layout.config.sideWidth", 440, 320, 760);
  const sideMax = Math.max(320, Math.min(760, vw - 148 - 300 - 5 - 360));
  const sidePx = clampSize(side.size, 320, sideMax);

  return (
    <div className={`grid gap-px bg-border ${twoCols ? "" : "grid-cols-1"}`} style={twoCols ? { gridTemplateColumns: `minmax(0,1fr) 5px ${sidePx}px` } : undefined} data-testid="config-view">
      <div className="min-w-0 space-y-px bg-border">
        <div className="flex items-center gap-2 bg-panel px-3 py-1.5 text-sm">
          <span className="text-xs uppercase tracking-wider text-fg-2">Result directory</span>
          {dirs.map(d => (
            <button key={d.id} onClick={() => setDir(d.id)} className={`mono h-6 border px-2 text-xs ${d.id === activeDir ? "border-accent bg-raised" : "border-border text-fg-2"}`}>{d.label}</button>
          ))}
        </div>
        <PresetTable id="preset-table" run={run.data} lock={lock.data} nativeMap={nativeMap.data} written={writtenIdx} writtenFrom={sample} />
        <EffectiveConfig config={run.data?.effectiveConfig ?? null} nativeMap={nativeMap.data} written={writtenIdx} />
      </div>
      {twoCols && <ResizeHandle direction="col" grow={-1} size={sidePx} min={320} max={sideMax} onChange={side.set} onReset={side.reset} label="Resize side column" />}
      <div className="min-w-0 space-y-px bg-border">
        <IntegrityPanel integrity={ctx.integrity} project={ctx.project} onChanged={ctx.refresh} />
        <LockPanel check={lock.data} />
        <OperationalEditor ctx={ctx} />
        <FixedValuesPanel map={nativeMap.data} />
      </div>
    </div>
  );
}

function EffectiveConfig({ config, nativeMap, written }: { config: Record<string, any> | null; nativeMap: NativeMap | null; written: Map<string, string> }) {
  const [filter, setFilter] = useState("");
  const sections = useMemo(() => {
    const out: { section: string; rows: { key: string; value: string; origin: string | null }[] }[] = [];
    for (const [name, sec] of Object.entries((config?.Sections ?? {}) as Record<string, { Values: unknown; OriginByKey: Record<string, string> }>)) {
      const rows: { key: string; value: string; origin: string | null }[] = [];
      const walk = (v: unknown, prefix: string) => {
        if (v && typeof v === "object" && !Array.isArray(v)) for (const [k, x] of Object.entries(v as Record<string, unknown>)) walk(x, prefix ? `${prefix}.${k}` : k);
        else rows.push({ key: prefix, value: JSON.stringify(v), origin: sec.OriginByKey?.[prefix] ?? null });
      };
      walk(sec.Values, "");
      out.push({ section: name, rows });
    }
    return out;
  }, [config]);
  if (!config) return <Panel collapsible defaultOpen storageKey="ff.panel.config.effective" title="Effective configuration"><span className="text-sm text-fg-2">No effective-config.json in this result directory.</span></Panel>;
  const f = filter.toLowerCase();
  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.config.effective" title="Effective configuration (effective-config.json, read-only)" bodyClass="p-0" actions={<input aria-label="Filter keys" placeholder="filter keys" className="mono h-6 w-44 text-xs" value={filter} onChange={e => setFilter(e.target.value)} />}>
      <div className="flex flex-wrap gap-4 border-b border-border px-3 py-2 text-sm">
        <Marker tone={config.ResultGrade === "Final" ? "ok" : "warn"} label={<span>ResultGrade <span className="mono">{config.ResultGrade}</span></span>} />
        <span className="text-fg-2">mesh factor <span className="mono text-fg">{config.EffectiveScaleFactor}</span> ({config.ScaleFactorSource})</span>
        {(config.MachineSpecificOverrides ?? []).length > 0 && <Marker tone="warn" label={`${config.MachineSpecificOverrides.length} machine-specific *.local.json override(s)`} />}
      </div>
      {(config.ResultGradeReasons ?? []).length > 0 && (
        <ul className="border-b border-border px-3 py-1.5 text-xs text-fg-2">{config.ResultGradeReasons.map((r: string) => <li key={r}>— {r}</li>)}</ul>
      )}
      <div className="max-h-[520px] overflow-auto">
        {sections.map(s => {
          const rows = s.rows.filter(r => !f || r.key.toLowerCase().includes(f) || r.value.toLowerCase().includes(f));
          if (rows.length === 0) return null;
          return (
            <details key={s.section} open={!!f || sections.length <= 2} className="border-b border-border">
              <summary className="mono cursor-pointer px-3 py-1 text-sm text-fg">{s.section} <span className="text-fg-3">({rows.length})</span></summary>
              <table className="w-full text-xs">
                <tbody>
                  {rows.map(r => (
                    <tr key={r.key} className="border-t border-border/50">
                      <td className="mono w-1/3 px-3 py-0.5 text-fg-2">{r.key}</td>
                      <td className="mono break-all px-2 py-0.5">{r.value}</td>
                      <td className="px-2 py-0.5"><NativeCell setting={findNative(nativeMap, s.section, r.key)} written={findWritten(written, s.section, r.key)} /></td>
                      <td className="mono px-2 py-0.5 text-fg-3">{r.origin ? (r.origin.startsWith("preset:") ? r.origin : "project") : "default"}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </details>
          );
        })}
      </div>
    </Panel>
  );
}

interface Preview { file: string; current: { MaxIterations: number | null; VariantsPerIteration: number | null; Preset: string | null }; changes: { key: string; before: string; after: string }[]; warnings: string[] }

/** Safe operational overrides with a preview of the exact simulation.json change before anything is written. */
function OperationalEditor({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const cur = useApi<{ current: Preview["current"] }>(`/api/projects/${p}/operational`);
  const [form, setForm] = useState<{ MaxIterations?: number; VariantsPerIteration?: number; PresetTier?: string }>({});
  const [preview, setPreview] = useState<Preview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [done, setDone] = useState<string | null>(null);
  const c = cur.data?.current;
  const tier = c?.Preset ? canonicalTier(c.Preset.split(":").at(-1) ?? "") : undefined;
  const run = async (apply: boolean) => {
    setError(null); setDone(null);
    try {
      const r = await api<Preview>(`/api/projects/${p}/operational/${apply ? "apply" : "preview"}`, { method: "POST", json: form });
      setPreview(r);
      if (apply) { setDone(`${r.changes.length} change(s) written to ${r.file}.`); cur.reload(); ctx.refresh(); setPreview(null); setForm({}); }
    } catch (e) { setError((e as Error).message); }
  };
  return (
    <Panel title="Operational overrides (simulation.json)">
      <ErrorLine error={error} />
      <div className="grid grid-cols-3 gap-2 text-xs text-fg-2">
        <label className="flex flex-col gap-1">Max iterations<input className="num" type="number" min={1} placeholder={String(c?.MaxIterations ?? "")} value={form.MaxIterations ?? ""} onChange={e => setForm({ ...form, MaxIterations: e.target.value ? Number(e.target.value) : undefined })} /></label>
        <label className="flex flex-col gap-1">Variants / iteration<input className="num" type="number" min={1} placeholder={String(c?.VariantsPerIteration ?? "")} value={form.VariantsPerIteration ?? ""} onChange={e => setForm({ ...form, VariantsPerIteration: e.target.value ? Number(e.target.value) : undefined })} /></label>
        <label className="flex flex-col gap-1">Preset tier
          <select disabled={!c?.Preset} value={form.PresetTier ?? tier ?? ""} onChange={e => setForm({ ...form, PresetTier: e.target.value === tier ? undefined : e.target.value })}>
            {c?.Preset ? ["FastAndDirty", "Medium", "StandardFine"].map(t => <option key={t}>{t}</option>) : <option value="">(stage presets)</option>}
          </select>
        </label>
      </div>
      <div className="mt-2 flex gap-2">
        <Button onClick={() => run(false)} disabled={Object.keys(form).length === 0}>Preview change</Button>
        <Button variant="primary" onClick={() => run(true)} disabled={!preview || preview.changes.length === 0}>Write to simulation.json</Button>
      </div>
      {preview && (
        <div className="mt-2 text-sm" data-testid="operational-preview">
          {preview.changes.length === 0 ? <span className="text-fg-2">No change.</span> : preview.changes.map(ch => <KV key={ch.key} k={<span className="mono">{ch.key}</span>} v={`${ch.before} → ${ch.after}`} />)}
          {preview.warnings.map(w => <div key={w} className="mt-1"><Marker tone="warn" label={w} /></div>)}
        </div>
      )}
      {done && <div className="mt-2 text-sm text-ok">{done}</div>}
      <p className="mt-2 text-xs text-fg-2">Only these keys are edited, by a surgical text change that keeps every comment. Everything else stays a deliberate edit in the project folder.</p>
    </Panel>
  );
}
