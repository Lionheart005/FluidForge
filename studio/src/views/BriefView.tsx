import { cloneElement, useEffect, useId, useState, type ReactElement, type ReactNode } from "react";
import type { AttachmentChange, BriefAttachment, BriefConstraint, BriefObjective, BriefPrinter, ConstraintsLock, ProjectBrief } from "../../shared/types";
import { isProductionPreset } from "../../shared/presets";
import { DEFAULT_DESIGN_FREEDOM, DESIGN_FREEDOM_LEVELS, designFreedomLevel } from "../../shared/designFreedom";
import {
  BRIEF_HELP, CONSTRAINT_KIND_LABELS, designFreedomHelp, INTENT_HELP, intentLabel, LOCAL_TARGET, presetHelp,
  SPEC_CHANGE_POLICY_OPTIONS, type HelpEntry
} from "../../shared/briefHelp";
import {
  BUILD_DIRECTIONS, DEFAULT_BUILD_DIRECTION, isEmptyPrinter, materialProcessWarning, PRINTER_PROCESSES, printerFromPreset, type PrinterPreset
} from "../../shared/printers";
import { AttachmentsPanel } from "../components/AttachmentsPanel";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import { api, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { Button, ConfirmDialog, CopyButton, ErrorLine, InfoTip, KV, Marker, Panel } from "../ui";

interface BriefResponse { brief: ProjectBrief; saved: boolean; lock: ConstraintsLock | null; agentBrief: string | null; attachmentChanges: AttachmentChange[] }
interface Catalog { simulationPresets: string[]; femPresets: string[]; materials: string[]; optimizers: string[]; physicsIntents: string[]; servers?: string[] }
interface PrintersResponse { catalog: PrinterPreset[]; own: PrinterPreset[] }

const label = "flex flex-col gap-1 text-xs text-fg-2";

/** WP 7.5.5: optional hard resource limits of the brief budget (empty = unlimited). */
const BUDGET_LIMITS: { key: "MaxWallTimeHours" | "MaxRamGb" | "MaxDiskUsageGb"; label: string; step: number }[] = [
  { key: "MaxWallTimeHours", label: "Total time [h]", step: 0.5 },
  { key: "MaxRamGb", label: "Max RAM [GB]", step: 1 },
  { key: "MaxDiskUsageGb", label: "Max disk [GB]", step: 1 }
];
const field = "w-full";
const CUSTOM_TARGET = "__custom__";

/** WP 7.5.4: a labelled form control with its `i` help next to the label (the help button is never inside the <label>). */
function Field({ text, help, extra, className = "", children }: { text: ReactNode; help?: HelpEntry; extra?: ReactNode; className?: string; children: ReactElement<{ id?: string }> }) {
  const id = useId();
  return (
    <div className={`${label} ${className}`}>
      <span className="flex items-center gap-1.5">
        <label htmlFor={id}>{text}</label>
        {help && <InfoTip help={help} extra={extra} />}
      </span>
      {cloneElement(children, { id })}
    </div>
  );
}

/** Heading of an input group (tables, fieldsets) with its `i` help. */
function GroupHeading({ text, help }: { text: ReactNode; help: HelpEntry }) {
  return <span className="flex items-center gap-1.5"><span>{text}</span><InfoTip help={help} /></span>;
}

const numOrNull = (v: string): number | null => (v === "" ? null : Number(v));

/** 6B.2: structured Project Setup Form, sign-off and 1-click agent handover. Writes only .control-room/ files. */
export function BriefView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const res = useApi<BriefResponse>(`/api/projects/${p}/brief${qs({ intent: ctx.draftIntent })}`);
  const catalog = useApi<Catalog>("/api/catalog");
  const printers = useApi<PrintersResponse>("/api/printers");
  const [brief, setBrief] = useState<ProjectBrief | null>(null);
  const [problems, setProblems] = useState<string[]>([]);
  const [status, setStatus] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [note, setNote] = useState("");
  const [dirty, setDirty] = useState(false);
  const [agentBrief, setAgentBrief] = useState<string | null>(null);
  const [attChanges, setAttChanges] = useState<AttachmentChange[]>([]);
  const [customTarget, setCustomTarget] = useState(false);
  const [printerOpen, setPrinterOpen] = useState<boolean | null>(null); // null = follow the brief (open when filled)
  const [printerPresetId, setPrinterPresetId] = useState("");
  const [ownName, setOwnName] = useState("");
  const [printerMsg, setPrinterMsg] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState<PrinterPreset | null>(null);
  // 7.5.6: two columns from 1200 px on; the right column is resizable (double-click resets) and remembered.
  const vw = useViewportWidth();
  const side = useStoredSize("ff.layout.brief.sideWidth", 420, 320, 760);

  useEffect(() => {
    if (res.data) { setBrief(res.data.brief); setDirty(false); setAgentBrief(res.data.agentBrief); setAttChanges(res.data.attachmentChanges ?? []); }
  }, [res.data]);

  if (!brief) return <div className="p-4 text-fg-2">{res.error ?? "Loading brief…"}</div>;
  const set = (patch: Partial<ProjectBrief>) => { setBrief({ ...brief, ...patch }); setDirty(true); };
  const lock = res.data?.lock ?? null;
  const cat = catalog.data;

  const save = async () => {
    setError(null); setStatus(null);
    try {
      await api(`/api/projects/${p}/brief`, { method: "PUT", json: brief });
      setProblems([]); setStatus("Brief saved: project_brief.json and AGENT_BRIEF.md written."); setDirty(false); res.reload(); ctx.refresh();
    } catch (e) {
      const body = (e as { body?: { problems?: string[] } }).body;
      if (body?.problems) setProblems(body.problems); else setError((e as Error).message);
    }
  };
  const signOff = async () => {
    setError(null); setStatus(null);
    try {
      await api(`/api/projects/${p}/signoff`, { method: "POST", json: { by: "engineer" } });
      setStatus("Signed off: constraints_lock.json is the new reference specification."); res.reload(); ctx.refresh();
    } catch (e) {
      const body = (e as { body?: { problems?: string[] } }).body;
      if (body?.problems) setProblems(body.problems); else setError((e as Error).message);
    }
  };

  // Upload/remove changed the saved brief on the server: take over only the list, keep unsaved form edits.
  const attachmentsChanged = async (next: BriefAttachment[]) => {
    setBrief(b => (b ? { ...b, Attachments: next } : b));
    try {
      const fresh = await api<BriefResponse>(`/api/projects/${p}/brief`);
      setAgentBrief(fresh.agentBrief); setAttChanges(fresh.attachmentChanges ?? []);
    } catch { /* preview refresh only */ }
    ctx.refresh();
  };

  const updObj = (i: number, patch: Partial<BriefObjective>) => set({ Objectives: brief.Objectives.map((o, j) => (j === i ? { ...o, ...patch } : o)) });
  const updCon = (i: number, patch: Partial<BriefConstraint>) => set({ Constraints: brief.Constraints.map((o, j) => (j === i ? { ...o, ...patch } : o)) });

  // ---- guided target machine: local, known servers (synced results) or an own SSH alias ----------------------------
  const servers = cat?.servers ?? [];
  const target = brief.Budget.ServerTarget ?? LOCAL_TARGET;
  const knownTarget = target === LOCAL_TARGET || servers.includes(target);
  const showCustomTarget = customTarget || !knownTarget;

  // ---- WP 7.5.4 optional printer ------------------------------------------------------------------------------------
  const printer = brief.Printer ?? null;
  const showPrinter = printerOpen ?? !isEmptyPrinter(printer);
  const setPrinter = (patch: Partial<BriefPrinter>) => set({ Printer: { BuildDirection: DEFAULT_BUILD_DIRECTION, ...(printer ?? {}), ...patch } });
  const allPresets = [...(printers.data?.catalog ?? []), ...(printers.data?.own ?? [])];
  const selectedPreset = allPresets.find(x => x.Id === printerPresetId) ?? null;
  const processWarning = materialProcessWarning(brief.Presets.Material, printer?.Process);
  const applyPreset = (id: string) => {
    setPrinterPresetId(id); setPrinterMsg(null);
    const preset = allPresets.find(x => x.Id === id);
    if (preset) set({ Printer: printerFromPreset(preset) }); // copy: later preset changes never alter this brief
  };
  const saveOwnPrinter = async () => {
    setPrinterMsg(null);
    try {
      const r = await api<PrintersResponse & { printer: PrinterPreset }>("/api/printers", { method: "POST", json: { Name: ownName, Printer: printer ?? {} } });
      printers.reload(); setPrinterPresetId(r.printer.Id); setPrinter({ PresetName: r.printer.Name });
      setPrinterMsg(`Saved "${r.printer.Name}" as own printer (stored locally, outside the repository).`); setOwnName("");
    } catch (e) { setPrinterMsg((e as Error).message); }
  };
  const deleteOwnPrinter = async (preset: PrinterPreset) => {
    setConfirmDelete(null); setPrinterMsg(null);
    try {
      await api(`/api/printers/${encodeURIComponent(preset.Id)}`, { method: "DELETE" });
      printers.reload(); setPrinterPresetId("");
      setPrinterMsg(`Deleted own printer "${preset.Name}". Briefs that copied its values keep them.`);
    } catch (e) { setPrinterMsg((e as Error).message); }
  };
  const vol = printer?.BuildVolumeMm ?? null;
  const setVol = (axis: "X" | "Y" | "Z", value: string) => {
    const next = { X: vol?.X ?? 0, Y: vol?.Y ?? 0, Z: vol?.Z ?? 0, [axis]: value === "" ? 0 : Number(value) };
    setPrinter({ BuildVolumeMm: next.X || next.Y || next.Z ? next : null });
  };

  const twoCols = vw >= 1200;
  const sideMax = Math.max(320, Math.min(760, vw - 148 - 300 - 5 - 460));
  const sidePx = clampSize(side.size, 320, sideMax);

  return (
    <div className={`grid gap-px bg-border ${twoCols ? "" : "grid-cols-1"}`} style={twoCols ? { gridTemplateColumns: `minmax(0,1fr) 5px ${sidePx}px` } : undefined} data-testid="brief-view">
      <div className="min-w-0 space-y-px bg-border">
        <Panel title={`Project brief — ${ctx.project}`} actions={
          <>
            {dirty && <Marker tone="warn" label="unsaved changes" />}
            <Button variant="primary" onClick={save}>Save brief</Button>
            <Button onClick={signOff} disabled={dirty || !res.data?.saved} title={dirty ? "Save first" : "Write constraints_lock.json (reference specification)"}>Sign off</Button>
          </>
        }>
          <ErrorLine error={error} />
          {status && <div className="mb-2 border border-ok/50 bg-ok/10 px-3 py-1.5 text-sm text-ok">{status}</div>}
          {problems.length > 0 && (
            <ul className="mb-2 border border-bad/60 bg-bad/10 px-3 py-1.5 text-sm text-bad" data-testid="brief-problems">
              {problems.map(pr => <li key={pr}>{pr}</li>)}
            </ul>
          )}
          <div className="grid grid-cols-2 gap-3">
            <Field className="col-span-2" text="Engineering problem statement (goals, interfaces, keep-outs, manufacturing)" help={BRIEF_HELP.ProblemStatement}>
              <textarea rows={3} className={field} value={brief.ProblemStatement} onChange={e => set({ ProblemStatement: e.target.value })} />
            </Field>
            <Field text="Interfaces" help={BRIEF_HELP.Interfaces}>
              <input className={field} value={brief.Interfaces ?? ""} onChange={e => set({ Interfaces: e.target.value })} />
            </Field>
            <Field text="Keep-outs" help={BRIEF_HELP.KeepOuts}>
              <input className={field} value={brief.KeepOuts ?? ""} onChange={e => set({ KeepOuts: e.target.value })} />
            </Field>
            <Field text="Manufacturing method" help={BRIEF_HELP.ManufacturingMethod}>
              <input className={field} value={brief.ManufacturingMethod ?? ""} onChange={e => set({ ManufacturingMethod: e.target.value })} />
            </Field>
            <Field text="Workflow intent" help={BRIEF_HELP.PhysicsIntent}
              extra={INTENT_HELP[brief.PhysicsIntent] ? <><span className="text-fg">{intentLabel(brief.PhysicsIntent)}:</span> {INTENT_HELP[brief.PhysicsIntent]}</> : null}>
              <select className={field} value={brief.PhysicsIntent} onChange={e => set({ PhysicsIntent: e.target.value })}>
                {(cat?.physicsIntents ?? [brief.PhysicsIntent]).map(x => <option key={x} value={x}>{intentLabel(x)}</option>)}
              </select>
            </Field>
            <Field className="col-span-2" text="Design freedom (1–5)" help={BRIEF_HELP.DesignFreedom}
              extra={(() => { const h = designFreedomHelp(brief.DesignFreedom); return <><span className="text-fg">{h.title}.</span> {h.text}</>; })()}>
              <select className={field} data-testid="design-freedom" value={brief.DesignFreedom ?? DEFAULT_DESIGN_FREEDOM}
                onChange={e => set({ DesignFreedom: Number(e.target.value) })}>
                {DESIGN_FREEDOM_LEVELS.map(l => <option key={l.level} value={l.level}>{l.level} — {l.title}{l.level === DEFAULT_DESIGN_FREEDOM ? " (default)" : ""}</option>)}
              </select>
            </Field>
            <span className="col-span-2 -mt-2 text-xs text-fg-3">{designFreedomLevel(brief.DesignFreedom).summary}</span>
          </div>
        </Panel>

        <AttachmentsPanel project={ctx.project} saved={!!res.data?.saved} attachments={brief.Attachments ?? []} changes={attChanges}
          onChange={next => set({ Attachments: next })} onListChanged={attachmentsChanged} />

        <Panel title="Tested presets" actions={<InfoTip help={BRIEF_HELP.Presets} align="right" />}>
          <div className="grid grid-cols-2 min-[1600px]:grid-cols-4 gap-3">
            <PresetSelect text="Simulation (CFD)" help={BRIEF_HELP.PresetSimulation} role="Simulation" value={brief.Presets.Simulation} options={cat?.simulationPresets} onChange={v => set({ Presets: { ...brief.Presets, Simulation: v } })} />
            <PresetSelect text="FEM" help={BRIEF_HELP.PresetFem} role="Fem" value={brief.Presets.Fem} options={cat?.femPresets} onChange={v => set({ Presets: { ...brief.Presets, Fem: v } })} />
            <PresetSelect text="Material" help={BRIEF_HELP.PresetMaterial} role="Material" value={brief.Presets.Material} options={cat?.materials} onChange={v => set({ Presets: { ...brief.Presets, Material: v } })} />
            <PresetSelect text="Optimizer" help={BRIEF_HELP.PresetOptimizer} role="Optimizer" value={brief.Presets.Optimizer} options={cat?.optimizers} onChange={v => set({ Presets: { ...brief.Presets, Optimizer: v } })} />
          </div>
          {[brief.Presets.Simulation, brief.Presets.Fem].some(x => x && !isProductionPreset(x)) && (
            <div className="mt-2 text-sm"><Marker tone="warn" label="FastAndDirty/Medium presets give Exploration-grade results only. StandardFine is the production default." /></div>
          )}
          <div className="mt-3">
            <div className="mb-1 flex items-center justify-between text-xs text-fg-2">
              <GroupHeading text="Allowed deviations from the presets (everything else is shown as an unapproved override)" help={BRIEF_HELP.AllowedDeviations} />
              <Button variant="ghost" onClick={() => set({ AllowedDeviations: [...brief.AllowedDeviations, { Section: "simulation.json", Key: "", Reason: "" }] })}>Add deviation</Button>
            </div>
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead className="text-left text-xs text-fg-2"><tr><th className="min-[1600px]:w-52 font-normal">Section</th><th className="min-[1600px]:w-56 font-normal">Key</th><th className="min-[1600px]:w-28 font-normal">Value (optional)</th><th className="font-normal">Reason</th><th /></tr></thead>
              <tbody>
                {brief.AllowedDeviations.map((d, i) => (
                  <tr key={i}>
                    <td><input className="mono w-full" value={d.Section} onChange={e => set({ AllowedDeviations: brief.AllowedDeviations.map((x, j) => j === i ? { ...x, Section: e.target.value } : x) })} /></td>
                    <td><input className="mono w-full" value={d.Key} onChange={e => set({ AllowedDeviations: brief.AllowedDeviations.map((x, j) => j === i ? { ...x, Key: e.target.value } : x) })} /></td>
                    <td><input className="mono w-full" value={d.Value ?? ""} onChange={e => set({ AllowedDeviations: brief.AllowedDeviations.map((x, j) => j === i ? { ...x, Value: e.target.value || null } : x) })} /></td>
                    <td><input className="w-full" value={d.Reason} onChange={e => set({ AllowedDeviations: brief.AllowedDeviations.map((x, j) => j === i ? { ...x, Reason: e.target.value } : x) })} /></td>
                    <td><Button variant="ghost" onClick={() => set({ AllowedDeviations: brief.AllowedDeviations.filter((_, j) => j !== i) })}>Remove</Button></td>
                  </tr>
                ))}
                {brief.AllowedDeviations.length === 0 && <tr><td colSpan={5} className="py-1 text-fg-3">None</td></tr>}
              </tbody>
              </table>
            </div>
          </div>
        </Panel>

        <Panel title="Specification (reference at sign-off)">
          <div className="grid grid-cols-1 min-[1600px]:grid-cols-2 gap-4">
            <div>
              <div className="mb-1 flex items-center justify-between text-xs text-fg-2">
                <GroupHeading text="Objectives" help={BRIEF_HELP.Objectives} />
                <Button variant="ghost" onClick={() => set({ Objectives: [...brief.Objectives, { Name: "", Direction: "Minimize", Weight: 1 }] })}>Add objective</Button>
              </div>
              <table className="w-full text-sm">
                <thead className="text-left text-xs text-fg-2"><tr><th className="font-normal">Name</th><th className="font-normal">Direction</th><th className="w-16 font-normal">Weight</th><th className="w-14 font-normal">Unit</th><th /></tr></thead>
                <tbody>
                  {brief.Objectives.map((o, i) => (
                    <tr key={i}>
                      <td><input className="mono w-full" value={o.Name} onChange={e => updObj(i, { Name: e.target.value })} /></td>
                      <td><select value={o.Direction} onChange={e => updObj(i, { Direction: e.target.value as BriefObjective["Direction"] })}><option>Minimize</option><option>Maximize</option></select></td>
                      <td><input className="num w-full" type="number" step="0.1" value={o.Weight} onChange={e => updObj(i, { Weight: Number(e.target.value) })} /></td>
                      <td><input className="mono w-full" value={o.Unit ?? ""} onChange={e => updObj(i, { Unit: e.target.value || null })} /></td>
                      <td><Button variant="ghost" onClick={() => set({ Objectives: brief.Objectives.filter((_, j) => j !== i) })}>Remove</Button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <div>
              <div className="mb-1 flex items-center justify-between text-xs text-fg-2">
                <GroupHeading text="Hard constraints" help={BRIEF_HELP.Constraints} />
                <Button variant="ghost" onClick={() => set({ Constraints: [...brief.Constraints, { Name: "", Kind: "AtMost", Limit: 0 }] })}>Add constraint</Button>
              </div>
              <table className="w-full text-sm">
                <thead className="text-left text-xs text-fg-2"><tr><th className="font-normal">Name</th><th className="font-normal"><GroupHeading text="Limit type" help={BRIEF_HELP.ConstraintKind} /></th><th className="w-20 font-normal">Limit</th><th className="w-14 font-normal">Unit</th><th /></tr></thead>
                <tbody>
                  {brief.Constraints.map((c, i) => (
                    <tr key={i}>
                      <td><input className="mono w-full" value={c.Name} onChange={e => updCon(i, { Name: e.target.value })} /></td>
                      <td><select value={c.Kind} onChange={e => updCon(i, { Kind: e.target.value as BriefConstraint["Kind"] })}>
                        <option value="AtMost">{CONSTRAINT_KIND_LABELS.AtMost}</option><option value="AtLeast">{CONSTRAINT_KIND_LABELS.AtLeast}</option>
                      </select></td>
                      <td><input className="num w-full" type="number" value={c.Limit} onChange={e => updCon(i, { Limit: Number(e.target.value) })} /></td>
                      <td><input className="mono w-full" value={c.Unit ?? ""} onChange={e => updCon(i, { Unit: e.target.value || null })} /></td>
                      <td><Button variant="ghost" onClick={() => set({ Constraints: brief.Constraints.filter((_, j) => j !== i) })}>Remove</Button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>
          <div className="mt-4 grid grid-cols-2 min-[1600px]:grid-cols-4 gap-3">
            <Field text="Max iterations" help={BRIEF_HELP.MaxIterations}>
              <input className="num" type="number" min={1} value={brief.Budget.MaxIterations} onChange={e => set({ Budget: { ...brief.Budget, MaxIterations: Number(e.target.value) } })} />
            </Field>
            <Field text="Variants per iteration" help={BRIEF_HELP.VariantsPerIteration}>
              <input className="num" type="number" min={1} value={brief.Budget.VariantsPerIteration} onChange={e => set({ Budget: { ...brief.Budget, VariantsPerIteration: Number(e.target.value) } })} />
            </Field>
            <Field text="Target machine" help={BRIEF_HELP.ServerTarget}>
              <select data-testid="brief-target" value={showCustomTarget ? CUSTOM_TARGET : target}
                onChange={e => {
                  const v = e.target.value;
                  if (v === CUSTOM_TARGET) { setCustomTarget(true); if (target === LOCAL_TARGET) set({ Budget: { ...brief.Budget, ServerTarget: null } }); return; }
                  setCustomTarget(false); set({ Budget: { ...brief.Budget, ServerTarget: v } });
                }}>
                <option value={LOCAL_TARGET}>Local machine (this workstation)</option>
                {servers.map(s => <option key={s} value={s}>Server: {s}</option>)}
                <option value={CUSTOM_TARGET}>Other server (SSH alias)…</option>
              </select>
            </Field>
            {showCustomTarget && (
              <Field text="SSH alias of the server">
                <input className="mono" placeholder="e.g. cfd-node-1" value={target === LOCAL_TARGET ? "" : target}
                  onChange={e => set({ Budget: { ...brief.Budget, ServerTarget: e.target.value.trim() || null } })} />
              </Field>
            )}
            {/* WP 7.5.5: optional hard limits; empty = unlimited (key removed). The agent plans within them; FluidForge stops hard and resumably. */}
            {BUDGET_LIMITS.map(l => (
              <div key={l.key} className={label}>
                <span className="flex items-center gap-1.5"><span>{l.label}</span><InfoTip help={BRIEF_HELP[l.key]} /></span>
                <input className="num" type="number" min={0} step={l.step} placeholder="unlimited" aria-label={l.label} data-testid={`brief-budget-${l.key}`}
                  value={brief.Budget[l.key] ?? ""}
                  onChange={e => {
                    const next = { ...brief.Budget };
                    if (e.target.value === "") delete next[l.key]; else next[l.key] = Number(e.target.value);
                    set({ Budget: next });
                  }} />
              </div>
            ))}
            <Field text="Baseline (run 0)" help={BRIEF_HELP.Baseline}>
              <select value={brief.Baseline.Mode} onChange={e => set({ Baseline: { ...brief.Baseline, Mode: e.target.value as ProjectBrief["Baseline"]["Mode"] } })}>
                <option value="Nominal">Nominal parameter set</option><option value="Parameters">Reference design (parameters)</option><option value="None">None</option>
              </select>
            </Field>
            {brief.Baseline.Mode === "Parameters" && (
              <Field className="col-span-2" text="Reference design parameters (Name=value, comma separated)">
                <input className="mono" value={Object.entries(brief.Baseline.Parameters).map(([k, v]) => `${k}=${v}`).join(", ")}
                  onChange={e => set({ Baseline: { ...brief.Baseline, Parameters: Object.fromEntries(e.target.value.split(",").map(s => s.split("=").map(x => x.trim())).filter(x => x.length === 2 && x[0] && Number.isFinite(Number(x[1]))).map(([k, v]) => [k, Number(v)])) } })} />
              </Field>
            )}
            <Field text="Minimum significant improvement [%]" help={BRIEF_HELP.MinSignificantImprovement}>
              <input className="num" type="number" min={0} max={99} step={0.5} value={brief.Baseline.MinSignificantImprovement != null ? brief.Baseline.MinSignificantImprovement * 100 : ""}
                onChange={e => set({ Baseline: { ...brief.Baseline, MinSignificantImprovement: e.target.value === "" ? null : Number(e.target.value) / 100 } })} />
            </Field>
            <fieldset className={`${label} col-span-2`}>
              <legend className="mb-1"><GroupHeading text="Specification change policy" help={BRIEF_HELP.SpecChangePolicy} /></legend>
              <div className="flex flex-col gap-1 text-sm text-fg">
                {SPEC_CHANGE_POLICY_OPTIONS.map(o => (
                  <label key={o.value} className="flex items-center gap-1.5" title={o.help}>
                    <input type="radio" name="policy" checked={brief.SpecChangePolicy === o.value} onChange={() => set({ SpecChangePolicy: o.value })} />
                    {o.label}
                  </label>
                ))}
              </div>
            </fieldset>
          </div>
          <Field className="mt-3" text="Notes for the agent" help={BRIEF_HELP.Notes}>
            <textarea rows={2} value={brief.Notes ?? ""} onChange={e => set({ Notes: e.target.value })} />
          </Field>
        </Panel>

        <Panel title="Printer (optional — leave empty for printer-independent parts)" actions={<>
          {!showPrinter && !isEmptyPrinter(printer) && <span className="text-xs text-fg-2">{printer?.PresetName ?? printer?.Process ?? "set"}</span>}
          <InfoTip help={BRIEF_HELP.Printer} align="right" />
          <Button variant="ghost" className="h-6 text-xs" aria-expanded={showPrinter} data-testid="printer-toggle" onClick={() => setPrinterOpen(!showPrinter)}>
            {showPrinter ? "Collapse" : "Expand"}
          </Button>
        </>} bodyClass={showPrinter ? "p-3" : "p-0"}>
          {showPrinter && (
            <div data-testid="printer-section">
              <div className="grid grid-cols-2 min-[1600px]:grid-cols-4 gap-3">
                <Field className="col-span-2" text="Printer preset (values are copied)" help={BRIEF_HELP.PrinterPreset}>
                  <select data-testid="printer-preset" value={printerPresetId} onChange={e => applyPreset(e.target.value)}>
                    <option value="">{printer?.PresetName ? `Copied from: ${printer.PresetName}` : "Choose a preset…"}</option>
                    <optgroup label="Catalog">
                      {(printers.data?.catalog ?? []).map(x => <option key={x.Id} value={x.Id}>{x.Name}</option>)}
                    </optgroup>
                    {(printers.data?.own.length ?? 0) > 0 && (
                      <optgroup label="Own printers (local)">
                        {printers.data!.own.map(x => <option key={x.Id} value={x.Id}>{x.Name}</option>)}
                      </optgroup>
                    )}
                  </select>
                </Field>
                <Field className="col-span-2" text="Printing process" help={BRIEF_HELP.PrinterProcess}>
                  <select data-testid="printer-process" value={printer?.Process ?? ""} onChange={e => setPrinter({ Process: e.target.value || null })}>
                    <option value="">(not set)</option>
                    {PRINTER_PROCESSES.map(x => <option key={x.value} value={x.value}>{x.label}</option>)}
                  </select>
                </Field>
                <Field text="Nozzle diameter [mm]" help={BRIEF_HELP.NozzleDiameterMm}>
                  <input className="num" type="number" min={0} step={0.05} value={printer?.NozzleDiameterMm ?? ""} onChange={e => setPrinter({ NozzleDiameterMm: numOrNull(e.target.value) })} />
                </Field>
                <Field text="Line width [mm]" help={BRIEF_HELP.LineWidthMm}>
                  <input className="num" type="number" min={0} step={0.01} value={printer?.LineWidthMm ?? ""} onChange={e => setPrinter({ LineWidthMm: numOrNull(e.target.value) })} />
                </Field>
                <Field text="Min. thickness override [mm]" help={BRIEF_HELP.MinThicknessMm}>
                  <input className="num" type="number" min={0} step={0.05} placeholder="derived" value={printer?.MinThicknessMm ?? ""} onChange={e => setPrinter({ MinThicknessMm: numOrNull(e.target.value) })} />
                </Field>
                <Field text="Build direction" help={BRIEF_HELP.BuildDirection}>
                  <select value={printer?.BuildDirection ?? DEFAULT_BUILD_DIRECTION} onChange={e => setPrinter({ BuildDirection: e.target.value })}>
                    {BUILD_DIRECTIONS.map(d => <option key={d} value={d}>{d}{d === DEFAULT_BUILD_DIRECTION ? " (default)" : ""}</option>)}
                  </select>
                </Field>
                <div className={`${label} col-span-2`}>
                  <span className="flex items-center gap-1.5"><span>Build volume X × Y × Z [mm]</span><InfoTip help={BRIEF_HELP.BuildVolumeMm} /></span>
                  <div className="flex items-center gap-1.5">
                    {(["X", "Y", "Z"] as const).map((a, i) => (
                      <span key={a} className="flex items-center gap-1.5">
                        {i > 0 && <span className="text-fg-3">×</span>}
                        <input className="num w-20" type="number" min={0} step={1} aria-label={`Build volume ${a} [mm]`} value={vol?.[a] || ""} onChange={e => setVol(a, e.target.value)} />
                      </span>
                    ))}
                  </div>
                </div>
              </div>
              {processWarning && <div className="mt-2 text-sm" data-testid="printer-material-warning"><Marker tone="warn" label={processWarning} title="Plausibility hint only; the material stays the one in Tested presets" /></div>}
              <div className="mt-3 flex flex-wrap items-center gap-2 border-t border-border pt-2">
                <input className="w-56" placeholder="Name for your own printer" aria-label="Own printer name" value={ownName} onChange={e => setOwnName(e.target.value)} />
                <Button onClick={saveOwnPrinter} disabled={!ownName.trim() || isEmptyPrinter(printer)} title="Stored locally in the Control Room state folder, never in git">Save as own printer</Button>
                {selectedPreset?.Source === "own" && <Button variant="danger" onClick={() => setConfirmDelete(selectedPreset)}>Delete own printer</Button>}
                <span className="flex-1" />
                <Button variant="ghost" disabled={isEmptyPrinter(printer)} onClick={() => { setPrinterPresetId(""); setPrinterMsg(null); set({ Printer: null }); }}>Clear printer</Button>
              </div>
              {printerMsg && <div className="mt-1 text-xs text-fg-2">{printerMsg}</div>}
            </div>
          )}
        </Panel>
        <ConfirmDialog open={!!confirmDelete} title="Delete own printer" confirmLabel="Delete"
          body={<>Delete the saved printer <span className="mono">{confirmDelete?.Name}</span>? Briefs that already copied its values keep them.</>}
          onConfirm={() => confirmDelete && deleteOwnPrinter(confirmDelete)} onCancel={() => setConfirmDelete(null)} />
      </div>

      {twoCols && <ResizeHandle direction="col" grow={-1} size={sidePx} min={320} max={sideMax} onChange={side.set} onReset={side.reset} label="Resize side column" />}
      <div className="min-w-0 space-y-px bg-border">
        <Panel title="Agent handover (no LLM inside FluidForge)">
          <p className="mb-2 text-sm text-fg-2">Paste into Claude Code, Codex, Cursor or Antigravity running in this workspace. The prompts point at files; the agent reads the brief and the playbook itself.</p>
          <div className="flex flex-wrap gap-2">
            <CopyButton label="Copy initial build prompt" disabled={!res.data?.saved} text={async () => (await api<{ initial: string }>(`/api/projects/${p}/prompts`)).initial} />
            <CopyButton label="Copy refinement / debug prompt" text={async () => (await api<{ refinement: string }>(`/api/projects/${p}/prompts${qs({ note, source: ctx.source === "local" ? null : ctx.source })}`)).refinement} />
          </div>
          <label className={`${label} mt-2`}>Quick note (added to the refinement prompt)
            <textarea rows={2} value={note} onChange={e => setNote(e.target.value)} placeholder="e.g. stress hot spot at the left junction" />
          </label>
        </Panel>
        <Panel collapsible defaultOpen storageKey="ff.panel.brief.lock" title="Reference specification (constraints_lock.json)">
          {lock ? (
            <div className="text-sm">
              <KV k="Signed off" v={lock.SignedOffUtc.replace("T", " ").replace("Z", " UTC")} />
              <KV k="By" v={lock.SignedOffBy ?? "—"} />
              <KV k="Policy" v={lock.SpecChangePolicy} />
              <KV k="Core baseline commit" v={lock.CoreBaselineCommit?.slice(0, 10) ?? "—"} />
              <KV k="Lock SHA-256" v={lock.LockSha256?.slice(0, 16) + "…"} />
            </div>
          ) : <div className="text-sm text-fg-2">Not signed off yet. Until then the first specification version that runs is the reference.</div>}
        </Panel>
        <Panel collapsible defaultOpen storageKey="ff.panel.brief.agentBrief" title="AGENT_BRIEF.md (generated)" bodyClass="p-0">
          <pre className="mono max-h-[520px] overflow-auto whitespace-pre-wrap p-3 text-xs text-fg-2" data-testid="agent-brief">{agentBrief ?? "Saved briefs generate .control-room/AGENT_BRIEF.md from docs/templates/AGENT_BRIEF.template.md."}</pre>
        </Panel>
      </div>
    </div>
  );
}

/** Preset selector with the field help plus the help of the currently selected preset (dynamic). */
function PresetSelect({ text, help, role, value, options, onChange }: {
  text: string; help: HelpEntry; role: "Simulation" | "Fem" | "Material" | "Optimizer";
  value?: string | null; options?: string[]; onChange: (v: string | null) => void;
}) {
  const opts = options ?? [];
  const selected = presetHelp(role, value);
  return (
    <Field text={text} help={help} extra={selected ? <><span className="mono text-fg">{selected.title}:</span> {selected.text}</> : null}>
      <select className="mono w-full" value={value ?? ""} onChange={e => onChange(e.target.value || null)}>
        <option value="">(none)</option>
        {value && !opts.includes(value) && <option value={value}>{value}</option>}
        {opts.map(o => <option key={o} value={o}>{o}</option>)}
      </select>
    </Field>
  );
}
