import fs from "node:fs";
import path from "node:path";
import type { ChangeCard, LogbookData, LogbookEntryView, SinceLastVisit, SpecHistory } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { exists, readText } from "./fsx.js";
import { controlRoomDir } from "./projects.js";
import type { RunData } from "../../shared/types.js";
import type { SchemaRegistry } from "./schemas.js";

export const STATUS_HEADINGS = ["Current goal", "What is being tested and why", "Last result", "Next step", "Questions for you"];
export const MAX_STATUS_WORDS = 150;

/** Same rules as FluidForge.Core.ControlRoom.LogbookContract.ValidateStatus. */
export function validateStatus(markdown: string): string[] {
  const problems: string[] = [];
  const headings = markdown.replace(/\r\n/g, "\n").split("\n").filter(l => l.startsWith("## ")).map(l => l.slice(3).trim().toLowerCase());
  let last = -1;
  for (const required of STATUS_HEADINGS) {
    const idx = headings.indexOf(required.toLowerCase());
    if (idx < 0) problems.push(`missing heading '## ${required}'`);
    else if (idx < last) problems.push(`heading '## ${required}' is out of order`);
    else last = idx;
  }
  const words = markdown.split(/\s+/).filter(w => w && !w.startsWith("#")).length;
  const headingWords = STATUS_HEADINGS.reduce((n, h) => n + h.split(" ").length, 0);
  if (words - headingWords > MAX_STATUS_WORDS) problems.push(`status.md has about ${words - headingWords} words (max ${MAX_STATUS_WORDS})`);
  return problems;
}

export function readEntries(cfg: StudioConfig, schemas: SchemaRegistry, project: string): LogbookEntryView[] {
  const file = path.join(controlRoomDir(cfg, project), "logbook", "entries.jsonl");
  const text = readText(file);
  if (!text) return [];
  const mediaDir = path.join(controlRoomDir(cfg, project), "logbook", "media");
  const views: LogbookEntryView[] = [];
  text.split(/\r?\n/).forEach((raw, i) => {
    if (!raw.trim()) return;
    let obj: Record<string, unknown> | null = null;
    const problems: string[] = [];
    try {
      const parsed = JSON.parse(raw);
      if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) obj = parsed as Record<string, unknown>;
      else problems.push("not a JSON object");
    } catch (e) {
      problems.push(`not valid JSON (${(e as Error).message})`);
    }
    if (obj) problems.push(...schemas.validate("logbook.schema.json", obj));
    const attachments = Array.isArray(obj?.attachments) ? (obj!.attachments as unknown[]).filter((a): a is string => typeof a === "string") : [];
    for (const a of attachments)
      if (/^[A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(png|svg)$/.test(a) && !exists(path.join(mediaDir, a))) problems.push(`attachment media/${a} not found`);
    const str = (k: string) => (typeof obj?.[k] === "string" ? (obj![k] as string) : null);
    views.push({
      line: i + 1,
      valid: problems.length === 0,
      problems,
      raw: raw.length > 2000 ? raw.slice(0, 2000) + "…" : raw,
      timestamp: str("timestamp"),
      type: str("type"),
      title: str("title"),
      text: str("text"),
      specVersion: str("specVersion"),
      runId: str("runId"),
      variantIds: Array.isArray(obj?.variantIds) ? (obj!.variantIds as unknown[]).filter((v): v is string => typeof v === "string") : [],
      attachments
    });
  });
  // newest first; invalid lines stay in the list (shown collapsed with a hint)
  return views.sort((a, b) => (b.timestamp ?? "").localeCompare(a.timestamp ?? "") || b.line - a.line);
}

/**
 * One change card per specification version (plan section 2a.2). "What" comes from spec-history.json (FluidForge's
 * deterministic diff), "Why" from the newest valid SpecChange logbook entry naming that version -- otherwise the
 * card says "No justification given". Flags come from FluidForge's stored champions.
 */
export function changeCards(history: SpecHistory | null, entries: LogbookEntryView[]): ChangeCard[] {
  if (!history) return [];
  const cards: ChangeCard[] = [];
  for (const v of history.Versions) {
    if (!v.PreviousVersion && v.ChangesFromReference.length === 0) continue; // first version that matches the reference
    const why = entries.find(e => e.valid && e.type === "SpecChange" && e.specVersion === v.Version) ?? null;
    const previous = history.Versions.find(p => p.Version === v.PreviousVersion) ?? null;
    const what = v.PreviousVersion ? v.ChangesFromPrevious : v.ChangesFromReference;
    if (what.length === 0) continue;
    cards.push({
      specVersion: v.Version,
      previousVersion: v.PreviousVersion,
      displayClass: v.PreviousVersion ? v.DisplayClass : v.ReferenceDisplayClass,
      firstSeenUtc: v.FirstSeenUtc,
      what,
      why: why ? { title: why.title ?? "", text: why.text ?? "", timestamp: why.timestamp ?? "" } : null,
      justification: why ? "given" : "missing",
      flags: v.Flags,
      championBefore: previous?.Champion ?? null,
      championAfter: v.Champion,
      approvalState: v.ApprovalState,
      fingerprint: v.Fingerprint,
      isReference: history.Reference?.Fingerprint === v.Fingerprint,
      evaluatorDiff: v.EvaluatorDiff || null,
      evaluatorDiffNote: v.EvaluatorDiffNote ?? null
    });
  }
  return cards.reverse();
}

/** Deterministic "Since your last visit" strip from FluidForge data (never from the agent's text). */
export function sinceLastVisit(since: string | null, runs: RunData[]): SinceLastVisit {
  const result: SinceLastVisit = { since, evaluations: 0, validPct: null, failures: 0, specChanges: {}, bestImprovement: null };
  let valid = 0;
  for (const run of runs) {
    const history = run.specHistory;
    const recentVersions = new Set((history?.Versions ?? []).filter(v => !since || v.FirstSeenUtc > since).map(v => v.Version));
    for (const v of history?.Versions ?? []) {
      if (!recentVersions.has(v.Version) || !v.PreviousVersion) continue;
      result.specChanges[v.DisplayClass] = (result.specChanges[v.DisplayClass] ?? 0) + 1;
    }
    // Without per-row timestamps, rows of versions first seen after `since`, or all rows when never visited.
    const rows = run.rows.filter(r => !since || (r.specVersion != null && recentVersions.has(r.specVersion)) || isNewerRun(run, since));
    result.evaluations += rows.length;
    valid += rows.filter(r => r.status === "Valid").length;
    // A failed baseline is a failure too (its status is "Baseline", its failed stage tells).
    result.failures += rows.filter(r => r.status === "Failed" || (r.status === "Baseline" && ["Geometry", "Mesh", "Solver", "StageGate"].includes(r.failedStage))).length;
    const o = history?.Outcome;
    if (o && !result.bestImprovement) result.bestImprovement = { classification: o.Classification, text: o.Reason };
  }
  result.validPct = result.evaluations > 0 ? Math.round((1000 * valid) / result.evaluations) / 10 : null;
  return result;
}

function isNewerRun(run: RunData, since: string): boolean {
  const start = (run.specHistory?.Versions ?? []).flatMap(v => v.RunStarts).sort().at(-1);
  return !!start && start > since;
}

export function readStatus(cfg: StudioConfig, project: string): { markdown: string | null; problems: string[] } {
  const file = path.join(controlRoomDir(cfg, project), "logbook", "status.md");
  const markdown = fs.existsSync(file) ? readText(file) : null;
  return { markdown, problems: markdown == null ? [] : validateStatus(markdown) };
}

export function buildLogbook(cfg: StudioConfig, schemas: SchemaRegistry, project: string, runs: RunData[], since: string | null): LogbookData {
  const entries = readEntries(cfg, schemas, project);
  const history = runs.find(r => r.specHistory)?.specHistory ?? null;
  return {
    status: readStatus(cfg, project),
    entries,
    changeCards: changeCards(history, entries),
    sinceLastVisit: sinceLastVisit(since, runs)
  };
}
