import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import type { TrustFinding } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, parseJsonc, readJson, readText, writeJsonAtomic } from "./fsx.js";
import { projectDir, projectEntries, projectRelPrefix, type ProjectEntry } from "./projects.js";

const run = promisify(execFile);

/**
 * K4: what `git status` cannot see because it is gitignored, but still changes what a run does.
 *
 * 1. Machine overrides (`config/**\/*.local.json`, `src/projects/<Name>/**\/*.local.json`, layers 3/4) can override any
 *    key, gates included. Every active file is amber ("machine override active"); one that sets a gate key
 *    (schemas/gate-keys.json, generated from the C# gate list) is red and blocks launch until acknowledged.
 * 2. Other local projects are gitignored (SI-8): an agent's edit there is invisible to git. The Control Room keeps a
 *    fingerprint (paths, sizes, modification times) of every other gitignored project in its register and reports
 *    changes, new and removed projects red, like git reports a changed tracked project.
 */
export function overrideFindings(cfg: StudioConfig, project: string): TrustFinding[] {
  const gates = new Set((readJson<{ GateKeys?: string[] }>(path.join(cfg.schemasDir, "gate-keys.json"))?.GateKeys ?? []).map(k => k.toLowerCase()));
  // SI-10: the project folder is in src/projects/ or src/projects-private/.
  let projectFolder: string;
  try { projectFolder = projectDir(cfg, project); } catch { projectFolder = path.join(cfg.projectsDir, project); }
  const files = [
    ...localJsonFiles(path.join(cfg.repoRoot, "config")),
    ...localJsonFiles(projectFolder)
  ];
  return files.map(file => {
    const rel = path.relative(cfg.repoRoot, file).replace(/\\/g, "/");
    let keys: string[];
    try {
      keys = leafKeys(parseJsonc(readText(file) ?? ""));
    } catch {
      return { severity: "bad", kind: "override", title: "Machine override unreadable", detail: `${rel} is not valid JSON; FluidForge will refuse to load it.`, path: rel } as TrustFinding;
    }
    const gateKeys = keys.filter(k => gates.has(k.split(".").at(-1)!.replace(/\[\d+\]$/, "").toLowerCase()) || /(^|\.)Gate(\.|$)/.test(k));
    const listed = keys.length > 8 ? `${keys.slice(0, 8).join(", ")} … (${keys.length} keys)` : keys.join(", ") || "no keys";
    return gateKeys.length > 0
      ? { severity: "bad", kind: "override", title: "Machine override changes a gate", path: rel,
          detail: `${rel} (gitignored, this machine only) sets the gate key${gateKeys.length === 1 ? "" : "s"} ${gateKeys.join(", ")}. Gates protect physical plausibility; review before launching.` } as TrustFinding
      : { severity: "warn", kind: "override", title: "Machine override active", path: rel,
          detail: `${rel} (gitignored, this machine only) overrides: ${listed}. See effective-config.json / preset-diff.json of the next run.` } as TrustFinding;
  });
}

function localJsonFiles(root: string): string[] {
  const out: string[] = [];
  const walk = (dir: string) => {
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (e.isDirectory()) { if (![".control-room", "bin", "obj", "node_modules", ".git"].includes(e.name)) walk(path.join(dir, e.name)); }
      else if (e.isFile() && e.name.toLowerCase().endsWith(".local.json")) out.push(path.join(dir, e.name));
    }
  };
  walk(root);
  return out.sort();
}

/** "OpenFoam.MinLayerCoveragePercent", "Stages[0].Gate.MaxResidual", … for every leaf of a JSON document. */
export function leafKeys(value: unknown, prefix = ""): string[] {
  if (Array.isArray(value)) return value.flatMap((v, i) => leafKeys(v, `${prefix}[${i}]`));
  if (value && typeof value === "object") {
    return Object.entries(value as Record<string, unknown>)
      .filter(([k]) => !k.startsWith("$"))
      .flatMap(([k, v]) => leafKeys(v, prefix ? `${prefix}.${k}` : k));
  }
  return prefix ? [prefix] : [];
}

// ---- other gitignored projects --------------------------------------------------------------------------------------

interface OthersRegister { SchemaVersion: 1; Project: string; Baseline: Record<string, string> | null; SinceUtc: string | null }

const othersPath = (cfg: StudioConfig, project: string) => path.join(cfg.stateDir, "register", `${project}.other-projects.json`);

/** Fingerprint of a project folder from paths, sizes and modification times (no content reads; build output skipped). */
function folderFingerprint(dir: string): string {
  const h = crypto.createHash("sha256");
  const walk = (d: string, rel: string) => {
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(d, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1)); } catch { return; }
    for (const e of entries) {
      if (e.isDirectory()) { if (!["bin", "obj"].includes(e.name)) walk(path.join(d, e.name), `${rel}${e.name}/`); continue; }
      if (!e.isFile()) continue;
      const st = fs.statSync(path.join(d, e.name));
      h.update(`${rel}${e.name}\0${st.size}\0${Math.round(st.mtimeMs)}\n`);
    }
  };
  walk(dir, "");
  return h.digest("hex").slice(0, 16);
}

/** Other project folders of BOTH roots (src/projects/, src/projects-private/) that git ignores; keyed by project name. */
async function ignoredOtherProjects(cfg: StudioConfig, project: string): Promise<ProjectEntry[]> {
  const candidates = projectEntries(cfg).filter(e => e.name !== project);
  if (candidates.length === 0) return [];
  try {
    const { stdout } = await run("git", ["-C", cfg.repoRoot, "check-ignore", ...candidates.map(e => e.rel)], { windowsHide: true });
    const ignored = new Set(stdout.split(/\r?\n/).filter(Boolean).map(l => (l.endsWith("/") ? l : `${l}/`)));
    return candidates.filter(e => ignored.has(e.rel));
  } catch {
    return []; // exit code 1: none of them is ignored (or git is unavailable: the git check reports that)
  }
}

export async function otherProjectFindings(cfg: StudioConfig, project: string): Promise<TrustFinding[]> {
  const current: Record<string, string> = {};
  const relOf: Record<string, string> = {};
  for (const e of await ignoredOtherProjects(cfg, project)) { current[e.name] = folderFingerprint(e.dir); relOf[e.name] = e.rel; }
  let ownRel = `src/projects/${project}/`;
  try { ownRel = projectRelPrefix(cfg, project); } catch { /* keep the default */ }
  const file = othersPath(cfg, project);
  const reg = readJson<OthersRegister>(file);
  if (!reg?.Baseline) {
    writeJsonAtomic(file, { SchemaVersion: 1, Project: project, Baseline: current, SinceUtc: nowUtc() });
    return [];
  }
  const findings: TrustFinding[] = [];
  const since = reg.SinceUtc ?? "the first check";
  for (const name of Object.keys({ ...reg.Baseline, ...current }).sort()) {
    const before = reg.Baseline[name];
    const now = current[name];
    if (before === now) continue;
    const what = !before ? "was created" : !now ? "was removed" : "changed";
    const rel = relOf[name] ?? `src/projects/${name}/`; // a removed project is no longer found in either root
    findings.push({ severity: "bad", kind: "other-project", title: `Other local project ${what}`, path: rel,
      detail: `${rel} (gitignored, so git does not see it) ${what} since ${since}. Only ${ownRel} belongs to this project.` });
  }
  return findings;
}

/** Accept the current state of the other local projects (part of "Adopt into register"). */
export function acceptOtherProjects(cfg: StudioConfig, project: string): void {
  fs.rmSync(othersPath(cfg, project), { force: true });
}
