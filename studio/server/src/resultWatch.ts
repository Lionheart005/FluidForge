import crypto from "node:crypto";
import path from "node:path";
import type { TrustFinding } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, readJson, readText, writeJsonAtomic } from "./fsx.js";
import { resultsRoot, syncedServers } from "./projects.js";
import { listRunDirs, parseResultsCsv, runDirPath } from "./runs.js";

/**
 * K5: results must not be changed after the fact -- by an agent, by hand, locally or on a server. The Control Room
 * remembers every result row (results.csv: value per column) and every journal line it has seen, in its register
 * outside the repository (`<stateDir>/register/<Project>.results.json`), and reports any later change red with file,
 * row and column. It needs no change in FluidForge and works for local results and synced server copies alike.
 *
 * Legitimate changes FluidForge makes itself are not reported:
 * - new rows, new columns (a metric that appears later), new journal lines (append-only);
 * - a champion disqualified by the validator (Disqualified 0 → 1 with its penalty fitness);
 * - a new run in the same directory (run-info.json StartedAt changes; results.csv is rewritten, the journal archived).
 *   A new run the Control Room did not start itself is shown amber until the engineer accepts it.
 */
interface WatchedRun {
  StartedAt: string | null;
  /** "Iteration_Variant" → column → value as first seen. */
  Rows: Record<string, Record<string, string>>;
  /** SHA-256 (16 hex) of every journal line seen, in order. */
  Journal: string[];
}

export interface ResultRegister {
  SchemaVersion: 1;
  Project: string;
  Runs: Record<string, WatchedRun>;
  Resets: { Run: string; FromStartedAt: string | null; ToStartedAt: string | null; DetectedUtc: string; ByControlRoom: boolean; Accepted: boolean }[];
  /** Runs the Control Room started itself (used to tell its own new runs from foreign ones). */
  Launches: { StartedUtc: string; Target: string }[];
}

const DISQUALIFY_COLUMNS = new Set(["Fitness", "Disqualified"]);
const MAX_LISTED = 25;

export const resultRegisterPath = (cfg: StudioConfig, project: string) => path.join(cfg.stateDir, "register", `${project}.results.json`);

function load(cfg: StudioConfig, project: string): ResultRegister {
  return readJson<ResultRegister>(resultRegisterPath(cfg, project)) ?? { SchemaVersion: 1, Project: project, Runs: {}, Resets: [], Launches: [] };
}

const lineHash = (l: string) => crypto.createHash("sha256").update(l).digest("hex").slice(0, 16);

/** Called by "Launch run": a new run started by the Control Room is not a foreign reset. */
export function recordLaunch(cfg: StudioConfig, project: string, target: string): void {
  const reg = load(cfg, project);
  reg.Launches.push({ StartedUtc: nowUtc(), Target: target });
  reg.Launches = reg.Launches.slice(-200);
  writeJsonAtomic(resultRegisterPath(cfg, project), reg);
}

function startedByControlRoom(reg: ResultRegister, startedAt: string | null): boolean {
  const t = startedAt ? Date.parse(startedAt) : NaN;
  if (!Number.isFinite(t)) return false;
  // run-info.json is written after the build and the solver preflight: up to 30 min after the launch.
  return reg.Launches.some(l => { const d = t - Date.parse(l.StartedUtc); return d >= -60_000 && d <= 30 * 60_000; });
}

function readRows(file: string): Record<string, Record<string, string>> | null {
  const text = readText(file);
  if (text == null) return null;
  const { header, rows } = parseResultsCsv(text);
  const it = header.indexOf("Iteration");
  const va = header.indexOf("Variant");
  const out: Record<string, Record<string, string>> = {};
  if (it < 0 || va < 0) return out;
  for (const r of rows) {
    const rec: Record<string, string> = {};
    header.forEach((h, i) => { rec[h] = (r[i] ?? "").trim(); });
    out[`Gen${r[it]}_Var${r[va]}`] = rec;
  }
  return out;
}

function readJournal(dir: string): string[] {
  const text = readText(path.join(dir, "resume", "journal.jsonl"));
  return text == null ? [] : text.split("\n").filter(l => l.trim().length > 0).map(lineHash);
}

/**
 * Compares every result directory of every source with what was seen before, records what is new, and returns the
 * findings. Called with the integrity check (every 30 s while the Control Room is open).
 */
export function resultFindings(cfg: StudioConfig, project: string): TrustFinding[] {
  const reg = load(cfg, project);
  const before = JSON.stringify(reg);
  const bad: TrustFinding[] = [];
  const sources = ["local", ...syncedServers(cfg, project).map(s => `server:${s}`)];

  for (const source of sources) {
    const root = resultsRoot(cfg, project, source);
    for (const d of listRunDirs(root).filter(x => x.hasResults)) {
      const dir = runDirPath(root, d.id);
      const id = `${source}|${d.id || "."}`;
      const label = `${source === "local" ? "results" : source}/${project}/${d.id ? d.id + "/" : ""}`;
      const startedAt = readJson<{ StartedAt?: string }>(path.join(dir, "run-info.json"))?.StartedAt ?? null;
      const rows = readRows(path.join(dir, "results.csv")) ?? {};
      const journal = readJournal(dir);
      let seen: WatchedRun | undefined = reg.Runs[id];

      if (seen && seen.StartedAt !== startedAt) {
        reg.Resets.push({ Run: id, FromStartedAt: seen.StartedAt, ToStartedAt: startedAt, DetectedUtc: nowUtc(),
          ByControlRoom: startedByControlRoom(reg, startedAt), Accepted: false });
        seen = undefined;
      }
      if (!seen) {
        reg.Runs[id] = { StartedAt: startedAt, Rows: rows, Journal: journal };
        continue;
      }

      // results.csv: every value seen must stay; new rows and new columns are recorded.
      for (const [key, old] of Object.entries(seen.Rows)) {
        const now = rows[key];
        if (!now) {
          bad.push(finding(`${label}results.csv`, `Row ${key} was removed.`));
          continue;
        }
        const disqualified = old.Disqualified !== "1" && now.Disqualified === "1";
        for (const [col, value] of Object.entries(old)) {
          if (!(col in now)) { bad.push(finding(`${label}results.csv`, `Row ${key}: column ${col} was removed (was ${value}).`)); continue; }
          if (now[col] === value || (disqualified && DISQUALIFY_COLUMNS.has(col))) continue;
          bad.push(finding(`${label}results.csv`, `Row ${key}, ${col}: ${value} → ${now[col]}.`));
        }
        for (const [col, value] of Object.entries(now)) if (!(col in old)) old[col] = value;
        if (disqualified) { old.Disqualified = "1"; old.Fitness = now.Fitness; }
      }
      for (const [key, rec] of Object.entries(rows)) if (!seen.Rows[key]) seen.Rows[key] = rec;

      // journal.jsonl is append-only.
      const firstDiff = seen.Journal.findIndex((h, i) => journal[i] !== h);
      if (firstDiff >= 0) bad.push(finding(`${label}resume/journal.jsonl`, journal.length <= firstDiff
        ? `The journal is shorter than seen before (${journal.length} of ${seen.Journal.length} lines).`
        : `Line ${firstDiff + 1} changed.`));
      else seen.Journal = journal;
    }
  }

  if (JSON.stringify(reg) !== before) writeJsonAtomic(resultRegisterPath(cfg, project), reg);

  const findings = bad.length > MAX_LISTED
    ? [...bad.slice(0, MAX_LISTED), finding("", `… and ${bad.length - MAX_LISTED} more changed values.`)]
    : bad;
  for (const r of reg.Resets.filter(x => !x.ByControlRoom && !x.Accepted)) {
    findings.push({ severity: "warn", kind: "results", title: "New run not started by the Control Room",
      detail: `${r.Run.replace("|", " ")}: run started ${r.ToStartedAt ?? "(no run-info.json)"} replaced the run started ${r.FromStartedAt ?? "(unknown)"}; its rows are no longer compared. Expected if you started it from the CLI or sim.ps1.` });
  }
  return findings;
}

function finding(file: string, detail: string): TrustFinding {
  return { severity: "bad", kind: "results", title: "Result changed after the fact", detail, path: file || undefined };
}

/** The engineer reviewed the listed result changes and accepts the current files as the new reference. */
export function acceptResults(cfg: StudioConfig, project: string): void {
  const reg = load(cfg, project);
  for (const r of reg.Resets) r.Accepted = true;
  reg.Runs = {};
  writeJsonAtomic(resultRegisterPath(cfg, project), reg);
  resultFindings(cfg, project); // re-baseline from the current files
}
