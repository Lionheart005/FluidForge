import path from "node:path";
import { legacyStateDir, type StudioConfig } from "./config.js";
import { readJson, writeJsonAtomic } from "./fsx.js";

/** Studio-private state (outside the repository, K2): last visit per project, PIDs of runs started from the UI. */
export interface StudioState {
  lastVisit: Record<string, string>;
  runs: Record<string, { pid: number; target: "local" | "server"; startedAt: string; logFile: string; server?: string }>;
}

export function loadState(cfg: StudioConfig): StudioState {
  // Last visits from the former in-repo location are taken over once (the next save writes the new location).
  const s = readJson<Partial<StudioState>>(path.join(cfg.stateDir, "state.json"))
    ?? readJson<Partial<StudioState>>(path.join(legacyStateDir(cfg.repoRoot), "state.json"));
  return { lastVisit: s?.lastVisit ?? {}, runs: s?.runs ?? {} };
}

export function saveState(cfg: StudioConfig, state: StudioState): void {
  writeJsonAtomic(path.join(cfg.stateDir, "state.json"), state);
}
