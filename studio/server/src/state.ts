import path from "node:path";
import type { StudioConfig } from "./config.js";
import { readJson, writeJsonAtomic } from "./fsx.js";

/** Studio-private state (gitignored): last visit per project, PIDs of runs started from the UI. */
export interface StudioState {
  lastVisit: Record<string, string>;
  runs: Record<string, { pid: number; target: "local" | "server"; startedAt: string; logFile: string; server?: string }>;
}

export function loadState(cfg: StudioConfig): StudioState {
  const s = readJson<Partial<StudioState>>(path.join(cfg.stateDir, "state.json"));
  return { lastVisit: s?.lastVisit ?? {}, runs: s?.runs ?? {} };
}

export function saveState(cfg: StudioConfig, state: StudioState): void {
  writeJsonAtomic(path.join(cfg.stateDir, "state.json"), state);
}
