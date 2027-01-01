import { useEffect, useState } from "react";
import type { AttachmentChange, BriefAttachment, BriefConstraint, BriefObjective, ConstraintsLock, ProjectBrief } from "../../shared/types";
import { isProductionPreset } from "../../shared/presets";
import { DESIGN_FREEDOM_LEVELS, designFreedomLevel } from "../../shared/designFreedom";
import { AttachmentsPanel } from "../components/AttachmentsPanel";
import { api, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { Button, CopyButton, ErrorLine, KV, Marker, Panel } from "../ui";

interface BriefResponse { brief: ProjectBrief; saved: boolean; lock: ConstraintsLock | null; agentBrief: string | null; attachmentChanges: AttachmentChange[] }
interface Catalog { simulationPresets: string[]; femPresets: string[]; materials: string[]; optimizers: string[]; physicsIntents: string[] }

const label = "flex flex-col gap-1 text-xs text-fg-2";

/** WP 7.5.5: optional hard resource limits of the brief budget (empty = unlimited). */
const BUDGET_LIMITS: { key: "MaxWallTimeHours" | "MaxRamGb" | "MaxDiskUsageGb"; label: string; step: number; help: string }[] = [
  { key: "MaxWallTimeHours", label: "Total time [h]", step: 0.5, help: "Total wall time available for the whole optimization (cumulative across resumes). Empty = unlimited." },
  { key: "MaxRamGb", label: "Max RAM [GB]", step: 1, help: "RAM ceiling for FluidForge and its solver processes. Empty = unlimited." },
  { key: "MaxDiskUsageGb", label: "Max disk [GB]", step: 1, help: "Disk ceiling for the project's results directory. Empty = unlimited." }
];
const field = "w-full";

/** 6B.2: structured Project Setup Form, sign-off and 1-click agent handover. Writes only .control-room/ files. */
export function BriefView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const res = useApi<BriefResponse>(`/api/projects/${p}/brief${qs({ intent: ctx.draftIntent })}`);
  const catalog = useApi<Catalog>("/api/catalog");
  const [brief, setBrief] = useState<ProjectBrief | null>(null);
  const [problems, setProblems] = useState<string[]>([]);
  const [status, setStatus] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [note, setNote] = useState("");
  const [dirty, setDirty] = useState(false);
  const [agentBrief, setAgentBrief] = useState<string | null>(null);
  const [attChanges, setAttChanges] = useState<AttachmentChange[]>([]);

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

  return (
    <div className="grid grid-cols-1 min-[1600px]:grid-cols-[minmax(0,1fr)_420px] gap-px bg-border" data-testid="brief-view">
      <div className="space-y-px bg-border">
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
            <label className={`${label} col-span-2`}>Engineering problem statement (goals, interfaces, keep-outs, manufacturing)
              <textarea rows={3} className={field} value={brief.ProblemStatement} onChange={e => set({ ProblemStatement: e.target.value })} />
            </label>
            <label className={label}>Interfaces<input className={field} value={brief.Interfaces ?? ""} onChange={e => set({ Interfaces: e.target.value })} /></label>
            <label className={label}>Keep-outs<input className={field} value={brief.KeepOuts ?? ""} onChange={e => set({ KeepOuts: e.target.value })} /></label>
            <label className={label}>Manufacturing method<input className={field} value={brief.ManufacturingMethod ?? ""} onChange={e => set({ ManufacturingMethod: e.target.value })} /></label>
            <label className={label}>Workflow intent
              <select className={field} value={brief.PhysicsIntent} onChange={e => set({ PhysicsIntent: e.target.value })}>
                {(cat?.physicsIntents ?? [brief.PhysicsIntent]).map(x => <option key={x}>{x}</option>)}
              </select>
            </label>
            <label className={`${label} col-span-2`}>Design freedom (1–5)
              <select className={field} data-testid="design-freedom" value={brief.DesignFreedom ?? designFreedomLevel(null).level}
                onChange={e => set({ DesignFreedom: Number(e.target.value) })}>
                {DESIGN_FREEDOM_LEVELS.map(l => <option key={l.level} value={l.level}>{l.level} — {l.title}{l.level === 5 ? " (default)" : ""}</option>)}
              </select>
              <span className="text-fg-3">{designFreedomLevel(brief.DesignFreedom).summary}</span>
            </label>
          </div>
        </Panel>

        <AttachmentsPanel project={ctx.project} saved={!!res.data?.saved} attachments={brief.Attachments ?? []} changes={attChanges}
          onChange={next => set({ Attachments: next })} onListChanged={attachmentsChanged} />

        <Panel title="Tested presets">
          <div className="grid grid-cols-4 gap-3">
            <PresetSelect label="Simulation (CFD)" value={brief.Presets.Simulation} options={cat?.simulationPresets} onChange={v => set({ Presets: { ...brief.Presets, Simulation: v } })} />
            <PresetSelect label="FEM" value={brief.Presets.Fem} options={cat?.femPresets} onChange={v => set({ Presets: { ...brief.Presets, Fem: v } })} />
            <PresetSelect label="Material" value={brief.Presets.Material} options={cat?.materials} onChange={v => set({ Presets: { ...brief.Presets, Material: v } })} />
            <PresetSelect label="Optimizer" value={brief.Presets.Optimizer} options={cat?.optimizers} onChange={v => set({ Presets: { ...brief.Presets, Optimizer: v } })} />
          </div>
          {[brief.Presets.Simulation, brief.Presets.Fem].some(x => x && !isProductionPreset(x)) && (
            <div className="mt-2 text-sm"><Marker tone="warn" label="FastAndDirty/Medium presets give Exploration-grade results only. StandardFine is the production default." /></div>
          )}
          <div className="mt-3">
            <div className="mb-1 flex items-center justify-between text-xs text-fg-2">
              <span>Allowed deviations from the presets (everything else is shown as an unapproved override)</span>
              <Button variant="ghost" onClick={() => set({ AllowedDeviations: [...brief.AllowedDeviations, { Section: "simulation.json", Key: "", Reason: "" }] })}>Add deviation</Button>
            </div>
            <table className="w-full text-sm">
              <thead className="text-left text-xs text-fg-2"><tr><th className="w-52 font-normal">Section</th><th className="w-56 font-normal">Key</th><th className="w-28 font-normal">Value (optional)</th><th className="font-normal">Reason</th><th /></tr></thead>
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
        </Panel>

        <Panel title="Specification (reference at sign-off)">
          <div className="grid grid-cols-2 gap-4">
            <div>
              <div className="mb-1 flex items-center justify-between text-xs text-fg-2">
                <span>Objectives</span>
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
                <span>Hard constraints</span>
                <Button variant="ghost" onClick={() => set({ Constraints: [...brief.Constraints, { Name: "", Kind: "AtMost", Limit: 0 }] })}>Add constraint</Button>
              </div>
              <table className="w-full text-sm">
                <thead className="text-left text-xs text-fg-2"><tr><th className="font-normal">Name</th><th className="font-normal">Kind</th><th className="w-20 font-normal">Limit</th><th className="w-14 font-normal">Unit</th><th /></tr></thead>
                <tbody>
                  {brief.Constraints.map((c, i) => (
                    <tr key={i}>
                      <td><input className="mono w-full" value={c.Name} onChange={e => updCon(i, { Name: e.target.value })} /></td>
                      <td><select value={c.Kind} onChange={e => updCon(i, { Kind: e.target.value as BriefConstraint["Kind"] })}><option value="AtMost">≤ AtMost</option><option value="AtLeast">≥ AtLeast</option></select></td>
                      <td><input className="num w-full" type="number" value={c.Limit} onChange={e => updCon(i, { Limit: Number(e.target.value) })} /></td>
                      <td><input className="mono w-full" value={c.Unit ?? ""} onChange={e => updCon(i, { Unit: e.target.value || null })} /></td>
                      <td><Button variant="ghost" onClick={() => set({ Constraints: brief.Constraints.filter((_, j) => j !== i) })}>Remove</Button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>
          <div className="mt-4 grid grid-cols-4 gap-3">
            <label className={label}>Max iterations<input className="num" type="number" min={1} value={brief.Budget.MaxIterations} onChange={e => set({ Budget: { ...brief.Budget, MaxIterations: Number(e.target.value) } })} /></label>
            <label className={label}>Variants per iteration<input className="num" type="number" min={1} value={brief.Budget.VariantsPerIteration} onChange={e => set({ Budget: { ...brief.Budget, VariantsPerIteration: Number(e.target.value) } })} /></label>
            <label className={label}>Server target<input className="mono" value={brief.Budget.ServerTarget ?? ""} onChange={e => set({ Budget: { ...brief.Budget, ServerTarget: e.target.value || null } })} /></label>
            {/* WP 7.5.5: optional hard limits; empty = unlimited (key removed). The agent plans within them; FluidForge stops hard and resumably. */}
            {BUDGET_LIMITS.map(l => (
              <label key={l.key} className={label} title={l.help}>{l.label}
                <input className="num" type="number" min={0} step={l.step} placeholder="unlimited" aria-label={l.label} data-testid={`brief-budget-${l.key}`}
                  value={brief.Budget[l.key] ?? ""}
                  onChange={e => {
                    const next = { ...brief.Budget };
                    if (e.target.value === "") delete next[l.key]; else next[l.key] = Number(e.target.value);
                    set({ Budget: next });
                  }} />
              </label>
            ))}
            <label className={label}>Baseline (run 0)
              <select value={brief.Baseline.Mode} onChange={e => set({ Baseline: { ...brief.Baseline, Mode: e.target.value as ProjectBrief["Baseline"]["Mode"] } })}>
                <option value="Nominal">Nominal parameter set</option><option value="Parameters">Reference design (parameters)</option><option value="None">None</option>
              </select>
            </label>
            {brief.Baseline.Mode === "Parameters" && (
              <label className={`${label} col-span-2`}>Reference design parameters (Name=value, comma separated)
                <input className="mono" value={Object.entries(brief.Baseline.Parameters).map(([k, v]) => `${k}=${v}`).join(", ")}
                  onChange={e => set({ Baseline: { ...brief.Baseline, Parameters: Object.fromEntries(e.target.value.split(",").map(s => s.split("=").map(x => x.trim())).filter(x => x.length === 2 && x[0] && Number.isFinite(Number(x[1]))).map(([k, v]) => [k, Number(v)])) } })} />
              </label>
            )}
            <label className={label}>Minimum significant improvement [%]
              <input className="num" type="number" min={0} max={99} step={0.5} value={brief.Baseline.MinSignificantImprovement != null ? brief.Baseline.MinSignificantImprovement * 100 : ""}
                onChange={e => set({ Baseline: { ...brief.Baseline, MinSignificantImprovement: e.target.value === "" ? null : Number(e.target.value) / 100 } })} />
            </label>
            <fieldset className={`${label} col-span-2`}>
              <legend className="mb-1">Specification change policy</legend>
              <div className="flex gap-4 text-sm text-fg">
                {(["Autonomous", "ApprovalRequired"] as const).map(v => (
                  <label key={v} className="flex items-center gap-1.5">
                    <input type="radio" name="policy" checked={brief.SpecChangePolicy === v} onChange={() => set({ SpecChangePolicy: v })} />
                    {v === "Autonomous" ? "Autonomous (changes take effect, cards are created)" : "Approval required (runner pauses)"}
                  </label>
                ))}
              </div>
            </fieldset>
          </div>
          <label className={`${label} mt-3`}>Notes for the agent<textarea rows={2} value={brief.Notes ?? ""} onChange={e => set({ Notes: e.target.value })} /></label>
        </Panel>
      </div>

      <div className="space-y-px bg-border">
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
        <Panel title="Reference specification (constraints_lock.json)">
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
        <Panel title="AGENT_BRIEF.md (generated)" bodyClass="p-0">
          <pre className="mono max-h-[520px] overflow-auto whitespace-pre-wrap p-3 text-xs text-fg-2" data-testid="agent-brief">{agentBrief ?? "Saved briefs generate .control-room/AGENT_BRIEF.md from docs/templates/AGENT_BRIEF.template.md."}</pre>
        </Panel>
      </div>
    </div>
  );
}

function PresetSelect({ label: l, value, options, onChange }: { label: string; value?: string | null; options?: string[]; onChange: (v: string | null) => void }) {
  const opts = options ?? [];
  return (
    <label className={label}>{l}
      <select className="mono w-full" value={value ?? ""} onChange={e => onChange(e.target.value || null)}>
        <option value="">(none)</option>
        {value && !opts.includes(value) && <option value={value}>{value}</option>}
        {opts.map(o => <option key={o} value={o}>{o}</option>)}
      </select>
    </label>
  );
}
