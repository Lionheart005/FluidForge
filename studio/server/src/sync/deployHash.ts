import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";

/**
 * TypeScript implementation of scripts/sync/deploy-files.rules (K1): selects the files `sim.ps1 deploy` uploads and
 * computes the same 16-character deploy hash that sim.ps1 writes to the server's `.deploy_hash`. "Launch on server"
 * compares both, so a run on the server only starts when it executes exactly the local tree the Control Room checked.
 */
export interface DeployRules {
  roots: string[];
  dirExcludes: string[];
  fileExcludes: string[];
}

export function parseDeployRules(text: string): DeployRules {
  const rules: DeployRules = { roots: [], dirExcludes: [], fileExcludes: [] };
  for (const raw of text.split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith("#")) continue;
    if (line.startsWith("root ")) rules.roots.push(line.slice(5).trim());
    else if (line.startsWith("- ") && line.endsWith("/")) rules.dirExcludes.push(line.slice(2, -1));
    else if (line.startsWith("- ")) rules.fileExcludes.push(line.slice(2));
  }
  return rules;
}

export function loadDeployRules(repoRoot: string): DeployRules {
  return parseDeployRules(fs.readFileSync(path.join(repoRoot, "scripts", "sync", "deploy-files.rules"), "utf8"));
}

function glob(pattern: string): RegExp {
  return new RegExp("^" + pattern.replace(/[.+^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*").replace(/\?/g, ".") + "$", "i");
}

/** Directory exclusion: a pattern without "/" matches the name, one with "/" the trailing path segments. */
export function dirExcluded(relDir: string, rules: DeployRules): boolean {
  const segs = relDir.split("/");
  return rules.dirExcludes.some(p => {
    const ps = p.split("/").filter(Boolean);
    if (ps.length > segs.length) return false;
    const tail = segs.slice(segs.length - ps.length);
    return ps.every((x, i) => glob(x).test(tail[i]));
  });
}

const byteOrder = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/** Relative, "/"-separated paths of the deployed files, in byte order. */
export function selectDeployFiles(repoRoot: string, rules: DeployRules = loadDeployRules(repoRoot)): string[] {
  const files: string[] = [];
  const fileRes = rules.fileExcludes.map(glob);
  const walk = (rel: string) => {
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(path.join(repoRoot, ...rel.split("/")), { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      const childRel = `${rel}/${e.name}`;
      if (e.isDirectory()) {
        if (!dirExcluded(childRel, rules)) walk(childRel);
      } else if (e.isFile() && !fileRes.some(re => re.test(e.name))) {
        files.push(childRel);
      }
    }
  };
  for (const root of rules.roots) walk(root.replace(/\\/g, "/").replace(/\/+$/, ""));
  return files.sort(byteOrder);
}

// Content hashes keyed by path + size + mtime: the overview polls every 15 s and must not re-read the whole tree.
const contentCache = new Map<string, { size: number; mtimeMs: number; sha: string }>();

function fileSha(full: string, useCache: boolean): string {
  const st = fs.statSync(full);
  const hit = contentCache.get(full);
  if (useCache && hit && hit.size === st.size && hit.mtimeMs === st.mtimeMs) return hit.sha;
  const sha = crypto.createHash("sha256").update(fs.readFileSync(full)).digest("hex").toUpperCase();
  contentCache.set(full, { size: st.size, mtimeMs: st.mtimeMs, sha });
  return sha;
}

/**
 * The deploy hash of the local tree, identical to `Get-LocalHash` in scripts/sim.ps1. `useCache: false` re-reads every
 * file (used right before a server launch); the cached form is for display.
 */
export function localDeployHash(repoRoot: string, useCache = true): string {
  const lines = selectDeployFiles(repoRoot).map(rel => `${rel}:${fileSha(path.join(repoRoot, ...rel.split("/")), useCache)}`);
  lines.sort(byteOrder);
  return crypto.createHash("sha256").update(Buffer.from(lines.join("\n"), "utf8")).digest("hex").slice(0, 16).toLowerCase();
}
