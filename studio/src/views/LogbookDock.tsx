import { useMemo, useState } from "react";
import type { ChangeCard, LogbookData, LogbookEntryView } from "../../shared/types";
import { api, fileUrl, fmt, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { Button, displayClassLabel, displayClassTone, Markdown, Marker, outcomeLabel, outcomeTone, type Tone } from "../ui";

const TYPES = ["Idea", "Experiment", "Result", "SpecChange", "Question"] as const;

/**
 * 6B.5: Agent Logbook (right dock). The agent's narrative (status.md, timeline) always stands next to hard facts
 * computed from FluidForge data ("Since your last visit", change cards). A technical log, not a chat.
 */
export function LogbookDock({ ctx, onVisited }: { ctx: AppCtx; onVisited: () => void }) {
  const p = encodeURIComponent(ctx.project);
  const lb = useApi<LogbookData>(`/api/projects/${p}/logbook${qs({ source: ctx.source === "local" ? null : ctx.source })}`, 20000);
  const [types, setTypes] = useState<Set<string>>(new Set([...TYPES, "ChangeCard"]));
  const data = lb.data;

  // Timeline: entries and change cards in one chronological list (cards at the time their version first appeared).
  const timeline = useMemo(() => {
    const items: ({ kind: "entry"; at: string; entry: LogbookEntryView } | { kind: "card"; at: string; card: ChangeCard })[] = [];
    for (const e of data?.entries ?? []) items.push({ kind: "entry", at: e.timestamp ?? "", entry: e });
    for (const c of data?.changeCards ?? []) items.push({ kind: "card", at: c.firstSeenUtc, card: c });
    return items.sort((a, b) => b.at.localeCompare(a.at));
  }, [data]);

  const s = data?.sinceLastVisit;
  return (
    <aside className="flex min-h-0 flex-col border-l border-border bg-panel" aria-label="Agent logbook" data-testid="logbook-dock">
      <header className="flex h-8 shrink-0 items-center justify-between border-b border-border px-3">
        <h2 className="text-xs font-semibold uppercase tracking-wider text-fg-2">Agent logbook</h2>
        <Button variant="ghost" onClick={onVisited} title="Mark everything as seen (resets 'Since your last visit')">Mark as seen</Button>
      </header>
      <div className="min-h-0 flex-1 overflow-auto">
        {/* deterministic facts */}
        <section className="border-b border-border px-3 py-2" data-testid="since-last-visit">
          <div className="mb-1 flex items-baseline justify-between text-xs uppercase tracking-wider text-fg-2">
            <span>Since your last visit</span>
            <span className="mono normal-case tracking-normal">{s?.since ? s.since.replace("T", " ").slice(0, 16) : "never visited"}</span>
          </div>
          <div className="grid grid-cols-3 gap-2 text-sm">
            <Fact label="evaluations" value={s ? String(s.evaluations) : "—"} />
            <Fact label="valid" value={s?.validPct != null ? `${s.validPct} %` : "—"} />
            <Fact label="failures" value={s ? String(s.failures) : "—"} tone={s && s.failures > 0 ? "bad" : undefined} />
          </div>
          <div className="mt-1.5 flex flex-wrap gap-3 text-sm">
            {Object.keys(s?.specChanges ?? {}).length === 0 ? <span className="text-fg-2">No specification change.</span> :
              Object.entries(s!.specChanges).map(([cls, n]) => <Marker key={cls} tone={displayClassTone(cls)} label={`${n} × ${displayClassLabel(cls)}`} />)}
          </div>
          {s?.bestImprovement && <div className="mt-1.5 text-sm"><Marker tone={outcomeTone(s.bestImprovement.classification)} label={outcomeLabel(s.bestImprovement.classification)} /></div>}
        </section>

        {/* agent narrative */}
        <section className="border-b border-border px-3 py-2" data-testid="status-md">
          <div className="mb-1 flex items-center justify-between text-xs uppercase tracking-wider text-fg-2">
            <span>Status (status.md, written by the agent)</span>
            {data?.status.problems.length ? <Marker tone="warn" label={`${data.status.problems.length} format issue(s)`} title={data.status.problems.join("\n")} /> : null}
          </div>
          {data?.status.markdown ? <Markdown text={data.status.markdown} /> : <p className="text-sm text-fg-2">No status.md yet.</p>}
        </section>

        {/* timeline */}
        <section className="px-3 py-2" id="change-cards">
          <div className="mb-2 flex flex-wrap gap-1">
            {[...TYPES, "ChangeCard"].map(t => (
              <button key={t} aria-pressed={types.has(t)} onClick={() => { const n = new Set(types); if (n.has(t)) n.delete(t); else n.add(t); setTypes(n); }}
                className={`h-6 border px-1.5 text-xs ${types.has(t) ? "border-fg-3 text-fg" : "border-border text-fg-3"}`}>
                {t === "ChangeCard" ? "Change cards" : t}
              </button>
            ))}
          </div>
          {timeline.length === 0 && <p className="text-sm text-fg-2">No entries yet.</p>}
          {timeline.map(item => item.kind === "card"
            ? types.has("ChangeCard") && <ChangeCardView key={`c-${item.card.specVersion}`} ctx={ctx} card={item.card} onDecided={lb.reload} />
            : types.has(item.entry.type ?? "") || !item.entry.valid ? <EntryView key={`e-${item.entry.line}`} ctx={ctx} e={item.entry} /> : null)}
        </section>
      </div>
    </aside>
  );
}

function Fact({ label, value, tone }: { label: string; value: string; tone?: Tone }) {
  return (
    <div className="border border-border px-2 py-1">
      <div className={`num text-left text-base ${tone === "bad" ? "text-bad" : "text-fg"}`}>{value}</div>
      <div className="text-xs text-fg-2">{label}</div>
    </div>
  );
}

function EntryView({ ctx, e }: { ctx: AppCtx; e: LogbookEntryView }) {
  const [open, setOpen] = useState(false);
  if (!e.valid) {
    return (
      <div className="mb-1.5 border border-border border-l-2 border-l-warn px-2 py-1 text-xs" data-testid="invalid-entry">
        <button className="flex w-full justify-between text-left text-fg-2" onClick={() => setOpen(!open)}>
          <span>Line {e.line}: invalid logbook entry (collapsed)</span><span>{open ? "hide" : "show"}</span>
        </button>
        {open && <><ul className="mt-1 text-warn">{e.problems.map(pr => <li key={pr}>{pr}</li>)}</ul><pre className="mono mt-1 whitespace-pre-wrap break-all text-fg-3">{e.raw}</pre></>}
      </div>
    );
  }
  const tone: Tone = e.type === "Question" ? "warn" : e.type === "SpecChange" ? "accent" : e.type === "Result" ? "ok" : "neutral";
  return (
    <article className="mb-1.5 border border-border px-2 py-1.5">
      <div className="flex items-baseline justify-between gap-2 text-xs text-fg-2">
        <Marker tone={tone} label={<span className="uppercase tracking-wider">{e.type}{e.specVersion ? ` · ${e.specVersion}` : ""}</span>} />
        <span className="mono">{e.timestamp?.replace("T", " ").slice(0, 16)}</span>
      </div>
      <h3 className="mt-0.5 text-sm font-medium text-fg">{e.title}</h3>
      <p className="text-sm text-fg-2">{e.text}</p>
      {(e.variantIds.length > 0 || e.runId) && <div className="mono mt-0.5 text-xs text-fg-3">{[e.runId, ...e.variantIds].filter(Boolean).join(" · ")}</div>}
      {e.attachments.map(a => (
        <img key={a} src={fileUrl(ctx.project, `.control-room/logbook/media/${a}`, "local", "project")} alt={`Attachment ${a}`} className="mt-1 block max-w-full border border-border" />
      ))}
    </article>
  );
}

function YesNo({ v, yes, no }: { v: boolean | null | undefined; yes: Tone; no: Tone }) {
  return v == null ? <Marker tone="run" label="pending" /> : v ? <Marker tone={yes} label="yes" /> : <Marker tone={no} label="no" />;
}

function ChangeCardView({ ctx, card, onDecided }: { ctx: AppCtx; card: ChangeCard; onDecided: () => void }) {
  const p = encodeURIComponent(ctx.project);
  const [msg, setMsg] = useState<string | null>(null);
  const tone = displayClassTone(card.displayClass);
  const decide = async (decision: "Approve" | "Reject" | "Acknowledge") => {
    try {
      await api(`/api/projects/${p}/approvals`, { method: "POST", json: { fingerprint: card.fingerprint, specVersion: card.specVersion, decision, by: "engineer" } });
      setMsg(decision === "Acknowledge" ? "Acknowledged as reference (applies at the next run start)." : `${decision}d.`);
      onDecided(); ctx.refresh();
    } catch (e) { setMsg((e as Error).message); }
  };
  const objectives = [...new Set([...Object.keys(card.championBefore?.Objectives ?? {}), ...Object.keys(card.championAfter?.Objectives ?? {})])];
  return (
    <article className={`mb-2 border ${tone === "bad" ? "border-bad" : tone === "warn" ? "border-warn" : "border-border"} bg-raised`} data-testid={`change-card-${card.specVersion}`}>
      <header className="flex items-center justify-between border-b border-border px-2 py-1">
        <Marker strong tone={tone} label={`Spec ${card.previousVersion ?? "reference"} → ${card.specVersion} · ${displayClassLabel(card.displayClass)}`} />
        <span className="mono text-xs text-fg-2">{card.firstSeenUtc.replace("T", " ").slice(0, 16)}</span>
      </header>
      <div className="space-y-2 px-2 py-1.5 text-sm">
        <div>
          <div className="text-xs uppercase tracking-wider text-fg-2">What (FluidForge diff)</div>
          <ul>{card.what.map(w => <li key={w.Category + w.Item + w.Text}><Marker tone={displayClassTone(w.DisplayClass)} label={w.Text} /></li>)}</ul>
          {card.evaluatorDiff && <CodeDiff diff={card.evaluatorDiff} />}
          {!card.evaluatorDiff && card.evaluatorDiffNote && <p className="mt-0.5 text-xs text-fg-3">{card.evaluatorDiffNote}</p>}
        </div>
        <div>
          <div className="text-xs uppercase tracking-wider text-fg-2">Why (agent logbook)</div>
          {card.why ? <p><span className="text-fg">{card.why.title}.</span> <span className="text-fg-2">{card.why.text}</span></p>
            : <p data-testid="no-justification"><Marker strong tone="bad" label="No justification given" /></p>}
        </div>
        <div>
          <div className="text-xs uppercase tracking-wider text-fg-2">Effect (champions)</div>
          {objectives.length > 0 && (
            <table className="w-full text-xs">
              <thead className="text-fg-2"><tr><th className="text-left font-normal">objective</th><th className="num font-normal">{card.championBefore?.Id ?? "before"}</th><th className="num font-normal">{card.championAfter?.Id ?? "after"}</th></tr></thead>
              <tbody>{objectives.map(o => <tr key={o}><td className="mono">{o}</td><td className="num">{fmt(card.championBefore?.Objectives[o])}</td><td className="num">{fmt(card.championAfter?.Objectives[o])}</td></tr>)}</tbody>
            </table>
          )}
          <div className="mt-1 grid grid-cols-[1fr_auto] gap-x-2 text-xs">
            <span className="text-fg-2">New champion meets the reference requirements?</span><YesNo v={card.flags?.MeetsReferenceRequirements} yes="ok" no="bad" />
            <span className="text-fg-2">Dominated by the previous champion (reference objectives)?</span><YesNo v={card.flags?.DominatedByPreviousChampion} yes="bad" no="ok" />
          </div>
          {card.flags?.Notes?.map(n => <p key={n} className="mt-0.5 text-xs text-fg-3">{n}</p>)}
        </div>
        <div className="flex flex-wrap items-center gap-2 border-t border-border pt-1.5">
          <span className="mono text-xs text-fg-2">{card.approvalState}</span>
          {card.isReference ? <Marker tone="ok" label="current reference" /> : <Button onClick={() => decide("Acknowledge")}>Acknowledge as reference</Button>}
          {!card.isReference && card.approvalState !== "Approved" && <Button variant="ghost" onClick={() => decide("Approve")}>Approve</Button>}
          {!card.isReference && <Button variant="ghost" onClick={() => decide("Reject")}>Reject</Button>}
          {msg && <span className="text-xs text-fg-2">{msg}</span>}
        </div>
      </div>
    </article>
  );
}

/** K2 / E4: evaluator code diff stored by FluidForge in spec-history.json (unified format, read-only). */
function CodeDiff({ diff }: { diff: string }) {
  const lines = diff.replace(/\n$/, "").split("\n");
  const added = lines.filter(l => l.startsWith("+") && !l.startsWith("+++")).length;
  const removed = lines.filter(l => l.startsWith("-") && !l.startsWith("---")).length;
  return (
    <details className="mt-1" data-testid="evaluator-diff">
      <summary className="cursor-pointer text-xs text-fg-2">Evaluator code diff <span className="mono text-ok">+{added}</span> <span className="mono text-bad">−{removed}</span></summary>
      <pre className="mono mt-1 max-h-80 overflow-auto border border-border bg-panel p-1.5 text-[11px] leading-snug">
        {lines.map((l, i) => (
          <div key={i} className={l.startsWith("@@") ? "text-fg-3" : l.startsWith("+++") || l.startsWith("---") ? "text-fg-2" : l.startsWith("+") ? "text-ok" : l.startsWith("-") ? "text-bad" : "text-fg-2"}>{l || " "}</div>
        ))}
      </pre>
    </details>
  );
}
