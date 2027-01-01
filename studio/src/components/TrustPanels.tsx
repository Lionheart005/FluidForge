import { useState } from "react";
import type { IntegrityReport, LockCheck, ModifiedPath, NativeMap, PresetDiffEntry, RunData } from "../../shared/types";
import { api } from "../api";
import { Button, ConfirmDialog, KV, Marker, Panel, type Tone } from "../ui";
import { findNative, findWritten, NativeCell } from "./NativeKeys";

export const integrityTone = (status: IntegrityReport["status"] | undefined): Tone =>
  status === "verified" ? "ok" : status === "attention" ? "warn" : status === "modified" ? "bad" : "neutral";

/**
 * 6B.1: Core Integrity details -- every path outside the project folder, never hidden -- and the findings git cannot
 * see (K2 register of sign-offs and approvals, K4 machine overrides).
 */
export function IntegrityPanel({ integrity, compact = false, project, onChanged }: { integrity: IntegrityReport | null; compact?: boolean; project?: string; onChanged?: () => void }) {
  const [confirmAdopt, setConfirmAdopt] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notes, setNotes] = useState<Record<string, string>>({});
  const [busyKey, setBusyKey] = useState<string | null>(null);
  if (!integrity) return <Panel title="Core integrity" id="integrity"><span className="text-fg-2">Checking…</span></Panel>;
  const all = [...integrity.modified, ...integrity.committedSinceBaseline];
  const findings = integrity.findings ?? [];
  // Machine overrides cannot be adopted: they stay listed while the file exists (remove it, or acknowledge at launch).
  const registerFindings = findings.filter(f => f.kind === "register" || f.kind === "results" || f.kind === "other-project");
  const adopt = async () => {
    setConfirmAdopt(false); setError(null);
    try { await api(`/api/projects/${encodeURIComponent(project ?? "")}/register/adopt`, { method: "POST" }); onChanged?.(); }
    catch (e) { setError((e as Error).message); }
  };
  const pathKey = (m: ModifiedPath) => `${m.scope ?? "workingTree"}|${m.path}`;
  /** Accept (with an optional note) or reopen one breach; the server binds the acceptance to the state we are looking at. */
  const toggleAck = async (m: ModifiedPath, accepted: boolean) => {
    if (!project || !m.scope) return;
    const key = pathKey(m);
    setBusyKey(key); setError(null);
    try {
      await api(`/api/projects/${encodeURIComponent(project)}/integrity/ack`, {
        method: "POST",
        json: { path: m.path, scope: m.scope, fingerprint: m.fingerprint, accepted, note: accepted ? (notes[key] ?? "").trim() || undefined : undefined }
      });
      onChanged?.();
    } catch (e) { setError((e as Error).message); onChanged?.(); }
    finally { setBusyKey(null); }
  };
  const acceptedCount = integrity.acknowledgedCount ?? 0;
  const openCount = integrity.unacknowledgedCount ?? all.length;
  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.integrity" title="Core integrity (independent git check)" id="integrity" actions={<span className="mono text-xs text-fg-2">{integrity.checkedAt.replace("T", " ").replace("Z", " UTC")}</span>}>
      <div className="mb-2 text-sm">
        <Marker strong tone={integrityTone(integrity.status)} label={integrity.message} />
      </div>
      {all.length > 0 && (
        <div className="mb-2 text-sm" data-testid="integrity-ack-summary">
          <Marker tone={openCount === 0 ? "warn" : "bad"} label={
            openCount === 0
              ? <span>Accepted ({acceptedCount}) <span className="text-fg-2">· all {all.length} path{all.length === 1 ? "" : "s"} accepted locally by you; the git status above is unchanged</span></span>
              : <span>{acceptedCount} of {all.length} accepted <span className="text-fg-2">· {openCount} still need a review</span></span>
          } />
        </div>
      )}
      {findings.length > 0 && (
        <ul className="mb-2 space-y-1 text-sm" data-testid="trust-findings">
          {findings.slice(0, compact ? 4 : 200).map((f, i) => (
            <li key={i}>
              <Marker tone={f.severity === "bad" ? "bad" : "warn"} label={<span><span className="text-fg">{f.title}</span>{f.path ? <span className="mono text-fg-2"> · {f.path}</span> : null}</span>} />
              {!compact && <p className="ml-3.5 text-xs text-fg-2">{f.detail}</p>}
            </li>
          ))}
        </ul>
      )}
      {registerFindings.length > 0 && project && !compact && (
        <div className="mb-2 flex items-center gap-2">
          <Button onClick={() => setConfirmAdopt(true)}>Adopt into register…</Button>
          <span className="text-xs text-fg-2">only after you reviewed the lock and every listed decision</span>
        </div>
      )}
      {error && <p className="mb-2 text-xs text-bad">{error}</p>}
      <ConfirmDialog open={confirmAdopt} title="Adopt lock, approvals and results into the register?" confirmLabel="Adopt"
        onCancel={() => setConfirmAdopt(false)} onConfirm={adopt}
        body={<>The current <span className="mono">constraints_lock.json</span>, every decision in <span className="mono">approvals.json</span>, the current result files and the current state of the other local projects are recorded as accepted by you. FluidForge's runner acts on approvals; adopt only what you reviewed.</>} />
      {!compact && (
        <div className="mb-2 text-sm">
          <KV k="HEAD" v={`${integrity.shortSha ?? "—"} (${integrity.branch ?? "—"})`} />
          <KV k="Allowed edit area" v={integrity.allowedPrefix ?? "—"} />
          <KV k="Baseline" v={integrity.baselineCommit ? integrity.baselineCommit.slice(0, 10) : "none"} />
        </div>
      )}
      <p className="mb-2 text-xs text-fg-2">{integrity.baselineNote}</p>
      {all.length > 0 && (
        <table className="w-full text-sm" data-testid="integrity-paths">
          <thead className="text-left text-xs text-fg-2"><tr>
            {!compact && project && <th className="w-24 font-normal" title="Accept this exact change as intact. The acceptance lapses when the file or the commit changes.">Accepted</th>}
            <th className="w-24 font-normal">Change</th><th className="w-28 font-normal">Area</th><th className="font-normal">Path</th>
          </tr></thead>
          <tbody>
            {all.slice(0, compact ? 8 : 400).map(m => {
              const key = pathKey(m);
              return (
                <tr key={key} className="border-t border-border/60 align-top" data-acknowledged={m.acknowledged ? "true" : "false"}>
                  {!compact && project && (
                    <td className="py-0.5">
                      <label className="inline-flex items-center gap-1.5 text-xs text-fg-2">
                        <input type="checkbox" checked={!!m.acknowledged} disabled={busyKey === key || !m.fingerprint || !m.scope}
                          aria-label={`${m.acknowledged ? "Reopen" : "Accept as intact"}: ${m.path}`}
                          title={!m.fingerprint ? "Too many changed paths: review them instead of ticking them off." : m.acknowledged ? "Accepted by you; untick to reopen" : "Accept this exact change as intact (local, outside the repository)"}
                          onChange={e => toggleAck(m, e.target.checked)} />
                        {m.acknowledged ? "accepted" : "open"}
                      </label>
                    </td>
                  )}
                  <td className={`mono ${m.acknowledged ? "text-warn" : "text-bad"}`}>{m.code}</td>
                  <td className="mono">{m.area}</td>
                  <td className="mono break-all">
                    {m.path}
                    {compact && m.acknowledged && <span className="ml-2 text-xs text-warn">accepted</span>}
                    {m.ackStale && <div className="text-xs text-warn">An earlier acceptance lapsed: the file or the commit changed since.</div>}
                    {m.acknowledged && m.ackNote && <div className="font-sans text-xs text-fg-2">Note: {m.ackNote}{m.acceptedAt ? ` · ${m.acceptedAt.replace("T", " ").replace("Z", " UTC")}` : ""}</div>}
                    {!compact && project && !m.acknowledged && m.fingerprint && (
                      <input className="mt-0.5 block w-full max-w-[420px] font-sans text-xs" placeholder="Optional note for the acceptance" maxLength={500}
                        aria-label={`Note for ${m.path}`} value={notes[key] ?? ""} onChange={e => setNotes(n => ({ ...n, [key]: e.target.value }))} />
                    )}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
      {compact && all.length > 8 && <div className="mt-1 text-xs text-fg-2">… {all.length - 8} more (Config view)</div>}
    </Panel>
  );
}

/** 6B.1: lock self-hash, brief edits after sign-off, presets in effect vs. brief. */
export function LockPanel({ check }: { check: LockCheck | null }) {
  if (!check) return <Panel title="Reference specification lock"><span className="text-fg-2">Loading…</span></Panel>;
  const integrityTone = check.integrity === "ok" ? "ok" : check.integrity === "missing" ? "neutral" : "bad";
  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.lock" title="Reference specification lock">
      <div className="space-y-1 text-sm">
        <Marker strong tone={integrityTone} label={
          check.integrity === "ok" ? "constraints_lock.json intact (SHA-256 matches)" :
          check.integrity === "missing" ? "No sign-off yet (no constraints_lock.json)" :
          check.integrity === "unsigned" ? "Lock has no self-hash" : "Lock content changed after sign-off (hash mismatch)"} />
        {check.briefChangedSinceSignOff != null && (
          <div><Marker tone={check.briefChangedSinceSignOff ? "warn" : "ok"} label={check.briefChangedSinceSignOff ? "Brief edited after sign-off (sign off again to make it the reference)" : "Brief unchanged since sign-off"} /></div>
        )}
        {(check.attachmentChanges ?? []).length > 0 && (
          <div><Marker tone="warn" label={`Attachments changed since sign-off: ${check.attachmentChanges.map(c => `${c.file} (${c.change})`).join(", ")}`} /></div>
        )}
        {check.presetChecks.map(pc => (
          <div key={pc.role}>
            <Marker tone={pc.ok ? "ok" : "bad"} label={<span>{pc.role} preset: brief <span className="mono">{pc.brief}</span>, in effect <span className="mono">{pc.actual.join(", ") || "not used"}</span></span>} />
          </div>
        ))}
        {check.present && (
          <div><Marker tone={check.unapprovedOverrides.length ? "bad" : "ok"} label={`${check.unapprovedOverrides.length} unapproved / ${check.approvedOverrides.length} approved preset override(s)`} /></div>
        )}
      </div>
    </Panel>
  );
}

/** Plan §2 Layer 2: every preset parameter with preset vs. effective value; overrides amber (approved) / red (unapproved or gate). */
export function PresetTable({ run, lock, id, nativeMap, written, writtenFrom }: { run: RunData | null; lock: LockCheck | null; id?: string; nativeMap?: NativeMap | null; written?: Map<string, string>; writtenFrom?: string }) {
  const [showAll, setShowAll] = useState(false);
  const entries = run?.presetDiff?.Entries ?? [];
  const rows = showAll ? entries : entries.filter(e => e.Status !== "Preset");
  const approved = new Set((lock?.approvedOverrides ?? []).map(o => `${o.section}|${o.key}`));
  const tone = (e: PresetDiffEntry) => e.Status === "Preset" ? "neutral" : e.Status === "RepeatsPreset" ? "neutral"
    : approved.has(`${e.Section}|${e.Key}`) || e.AllowedByBrief ? "warn" : "bad";
  const status = (e: PresetDiffEntry) => e.Status === "Preset" ? "preset" : e.Status === "RepeatsPreset" ? "repeats preset value"
    : approved.has(`${e.Section}|${e.Key}`) || e.AllowedByBrief ? "approved override" : e.QualityGate ? "unapproved gate override" : "unapproved override";
  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.presets" id={id} title="Preset & overrides (preset-diff.json)" bodyClass="p-0" actions={
      <label className="flex items-center gap-1.5 text-xs text-fg-2"><input type="checkbox" checked={showAll} onChange={e => setShowAll(e.target.checked)} />show all {entries.length} preset keys</label>
    }>
      {(run?.presetDiff?.Presets ?? []).length > 0 && (
        <div className="flex flex-wrap gap-4 border-b border-border px-3 py-2 text-sm">
          {run!.presetDiff!.Presets.map(pr => (
            <Marker key={pr.Stage} tone={pr.IsProduction ? "ok" : "warn"} label={<span><span className="text-fg-2">{pr.Stage}</span> <span className="mono">{pr.Preset}</span>{pr.IsProduction ? "" : " (exploration)"}</span>} />
          ))}
        </div>
      )}
      {entries.length === 0 ? <div className="p-3 text-sm text-fg-2">No preset-diff.json for this result directory yet (written with effective-config.json at run start).</div> : (
        <div className="overflow-x-auto">
        <table className="w-full text-sm" data-testid="preset-table">
          <thead className="sticky top-0 bg-panel text-left text-xs text-fg-2">
            <tr className="border-b border-border"><th className="px-3 py-1 font-normal">Status</th><th className="font-normal">Section</th><th className="font-normal">Key</th><th className="num pr-2 font-normal">Preset</th><th className="num pr-2 font-normal">Effective</th><th className="px-2 font-normal" title={`Where the value ends up in OpenFOAM / CalculiX / Gmsh / SU2; hover for the explanation.${writtenFrom ? ` "= value" is what was written in ${writtenFrom}.` : ""}`}>Native keyword{writtenFrom ? " = written" : ""}</th><th className="px-2 font-normal">Set by</th></tr>
          </thead>
          <tbody>
            {rows.map(e => (
              <tr key={e.Section + e.Key} className={`border-b border-border/60 ${tone(e) === "bad" ? "bg-bad/10" : tone(e) === "warn" ? "bg-warn/10" : ""}`}>
                <td className="whitespace-nowrap px-3 py-0.5"><Marker tone={tone(e)} label={status(e)} /></td>
                <td className="mono break-all pr-3 text-xs text-fg-2">{e.Section}</td>
                <td className="mono whitespace-nowrap pr-2">{e.Key}{e.QualityGate ? <span className="ml-1.5 border border-border px-1 text-[10px] text-fg-2">GATE</span> : null}</td>
                <td className="num pr-2">{e.PresetValue}</td>
                <td className={`num pr-2 ${e.Status === "Overridden" ? "text-fg" : "text-fg-2"}`}>{e.EffectiveValue}</td>
                <td className="px-2"><NativeCell setting={findNative(nativeMap, e.Section, e.Key)} written={findWritten(written, e.Section, e.Key)} /></td>
                <td className="mono break-all px-2 text-xs text-fg-2">{e.OverriddenBy ?? ""}</td>
              </tr>
            ))}
            {rows.length === 0 && <tr><td colSpan={7} className="px-3 py-2 text-fg-2">No overrides: every preset key is at its preset value.</td></tr>}
          </tbody>
        </table>
        </div>
      )}
    </Panel>
  );
}
