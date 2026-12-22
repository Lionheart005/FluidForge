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

/** Template folders (src/projects/_Template*) are public and read-only in the Control Room (K3). */
export const TEMPLATE_PREFIX = "_Template";

export const PUBLIC_ROOT_REL = "src/projects";
export const PRIVATE_ROOT_REL = "src/projects-private";

/** One project folder of either root (SI-10). `rel` is the repository-relative prefix with trailing slash. */
export interface ProjectEntry { name: string; dir: string; root: "public" | "private"; rel: string }

/** Project folders of both roots (`src/projects/`, optional `src/projects-private/`); a clash is left to the caller. */
export function projectEntries(cfg: StudioConfig): ProjectEntry[] {
  const of = (rootDir: string, root: ProjectEntry["root"], relRoot: string) =>
    listDirs(rootDir)
      .filter(name => !name.startsWith(TEMPLATE_PREFIX) && isValidProjectName(name) && !["bin", "obj"].includes(name))
      .map(name => ({ name, dir: path.join(rootDir, name), root, rel: `${relRoot}/${name}/` }));
  return [...of(cfg.projectsDir, "public", PUBLIC_ROOT_REL), ...of(cfg.privateProjectsDir, "private", PRIVATE_ROOT_REL)];
}

function collisionError(names: string[]): HttpError {
  return new HttpError(409, `Project name collision: ${names.join(", ")} exists in both ${PUBLIC_ROOT_REL}/ and ${PRIVATE_ROOT_REL}/. `
    + "Rename or remove one of the folders; a project name must be unique across both roots.");
}

/** Where a project lives: the private root when its folder exists there, otherwise the public one (also for new names). */
export function locateProject(cfg: StudioConfig, name: string): { dir: string; root: "public" | "private"; rel: string } {
  if (name.startsWith(TEMPLATE_PREFIX))
    throw new HttpError(409, `${name} is a template and read-only: brief, sign-off and launch would write into the public template. Create a project from it with "New project".`);
  if (!isValidProjectName(name)) throw new HttpError(400, `Invalid project name '${name}'.`);
  const lc = name.toLowerCase();
  const inPublic = listDirs(cfg.projectsDir).filter(d => d.toLowerCase() === lc);
  const inPrivate = listDirs(cfg.privateProjectsDir).filter(d => d.toLowerCase() === lc);
  if (inPublic.length > 0 && inPrivate.length > 0) throw collisionError([name]);
  const privateRoot = inPrivate.length > 0;
  const rootDir = privateRoot ? cfg.privateProjectsDir : cfg.projectsDir;
  const dir = safeJoin(rootDir, privateRoot ? (inPrivate.includes(name) ? name : inPrivate[0]) : name);
  if (!dir) throw new HttpError(400, "Invalid project path.");
  return { dir, root: privateRoot ? "private" : "public", rel: `${privateRoot ? PRIVATE_ROOT_REL : PUBLIC_ROOT_REL}/${path.basename(dir)}/` };
}

export function projectDir(cfg: StudioConfig, name: string): string {
  return locateProject(cfg, name).dir;
}

/** Repository-relative folder of a project (`src/projects/<Name>/` or `src/projects-private/<Name>/`). */
export function projectRelPrefix(cfg: StudioConfig, name: string): string {
  return locateProject(cfg, name).rel;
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

/** Projects only: templates are offered by "New project", not as something to brief or launch. */
export function listProjects(cfg: StudioConfig): ProjectSummary[] {
  const entries = projectEntries(cfg);
  const seen = new Set<string>();
  const clashes = new Set<string>();
  for (const e of entries) { const k = e.name.toLowerCase(); if (seen.has(k)) clashes.add(e.name); seen.add(k); }
  if (clashes.size > 0) throw collisionError([...clashes].sort());
  return entries
    .map(({ name, dir }) => {
      const cr = path.join(dir, CONTROL_ROOM);
      return {
        name,
        hasBrief: fs.existsSync(path.join(cr, "project_brief.json")),
        hasLock: fs.existsSync(path.join(cr, "constraints_lock.json")),
        hasLogbook: fs.existsSync(path.join(cr, "logbook")),
        hasDesignSummary: fs.existsSync(path.join(dir, "design_summary.md")),
        hasLocalResults: fs.existsSync(path.join(cfg.resultsDir, name)),
        syncedServers: syncedServers(cfg, name)
      };
    })
    .sort((a, b) => a.name.localeCompare(b.name));
}

/** Result root of a project for a source: "local" or "server:<name>". */
export function resultsRoot(cfg: StudioConfig, project: string, source: string): string {
  projectDir(cfg, project); // validates the name
  if (!source || source === "local") return path.join(cfg.resultsDir, project);
  const m = /^server:([A-Za-z0-9._-]{1,64})$/.exec(source);
  if (!m) throw new HttpError(400, `Invalid source '${source}'.`);
  return path.join(cfg.syncDir, m[1], project);
}
