import fs from "node:fs";
import path from "node:path";
import type { ProjectSummary } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { exists, listDirs, safeJoin } from "./fsx.js";

export const CONTROL_ROOM = ".control-room";

/** Project names are folder names: letters, digits, '_' and '-' only (no path tricks). */
export function isValidProjectName(name: string): boolean {
  return /^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(name);
}

export function projectDir(cfg: StudioConfig, name: string): string {
  if (!isValidProjectName(name)) throw new HttpError(400, `Invalid project name '${name}'.`);
  const dir = safeJoin(cfg.projectsDir, name);
  if (!dir) throw new HttpError(400, "Invalid project path.");
  return dir;
}

export function controlRoomDir(cfg: StudioConfig, name: string): string {
  return path.join(projectDir(cfg, name), CONTROL_ROOM);
}

export class HttpError extends Error {
  constructor(public status: number, message: string) {
    super(message);
  }
}

export function syncedServers(cfg: StudioConfig, project: string): string[] {
  return listDirs(cfg.syncDir).filter(server => exists(path.join(cfg.syncDir, server, project)));
}

export function listProjects(cfg: StudioConfig): ProjectSummary[] {
  return listDirs(cfg.projectsDir)
    .filter(name => isValidProjectName(name) && !["bin", "obj"].includes(name))
    .map(name => {
      const dir = path.join(cfg.projectsDir, name);
      const cr = path.join(dir, CONTROL_ROOM);
      return {
        name,
        isTemplate: name.startsWith("_Template"),
        hasBrief: fs.existsSync(path.join(cr, "project_brief.json")),
        hasLock: fs.existsSync(path.join(cr, "constraints_lock.json")),
        hasLogbook: fs.existsSync(path.join(cr, "logbook")),
        hasDesignSummary: fs.existsSync(path.join(dir, "design_summary.md")),
        hasLocalResults: fs.existsSync(path.join(cfg.resultsDir, name)),
        syncedServers: syncedServers(cfg, name)
      };
    })
    .sort((a, b) => Number(a.isTemplate) - Number(b.isTemplate) || a.name.localeCompare(b.name));
}

/** Result root of a project for a source: "local" or "server:<name>". */
export function resultsRoot(cfg: StudioConfig, project: string, source: string): string {
  projectDir(cfg, project); // validates the name
  if (!source || source === "local") return path.join(cfg.resultsDir, project);
  const m = /^server:([A-Za-z0-9._-]{1,64})$/.exec(source);
  if (!m) throw new HttpError(400, `Invalid source '${source}'.`);
  return path.join(cfg.syncDir, m[1], project);
}
