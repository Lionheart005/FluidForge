import { execFile } from "node:child_process";
import { promisify } from "node:util";
import type { IntegrityReport, ModifiedPath } from "../../shared/types.js";
import { nowUtc } from "./fsx.js";

const run = promisify(execFile);

async function git(repoRoot: string, args: string[]): Promise<string> {
  const { stdout } = await run("git", ["-C", repoRoot, ...args], { maxBuffer: 64 * 1024 * 1024, windowsHide: true });
  return stdout;
}

/** Area label of a repository path (display only; everything outside the project folder counts). */
export function areaOf(p: string, project: string | null): ModifiedPath["area"] {
  const s = p.replace(/\\/g, "/");
  if (s.startsWith("src/FluidForge/")) return "core";
  if (s.startsWith("schemas/")) return "schemas";
  if (s.startsWith("scripts/")) return "scripts";
  if (s.startsWith("studio/")) return "studio";
  if (s.startsWith("tools/")) return "tools";
  if (s.startsWith("tests/")) return "tests";
  if (s.startsWith("third_party/")) return "third_party";
  if (s.startsWith("src/projects/") && (!project || !s.startsWith(`src/projects/${project}/`))) return "other-project";
  return "other";
}

/** Parses `git status --porcelain=v1 -z` output (handles renames: "R  new\0old\0"). */
export function parsePorcelainZ(output: string): { code: string; path: string }[] {
  const parts = output.split("\0").filter(x => x.length > 0);
  const result: { code: string; path: string }[] = [];
  for (let i = 0; i < parts.length; i++) {
    const entry = parts[i];
    const code = entry.slice(0, 2).trim() || "?";
    const p = entry.slice(3);
    result.push({ code, path: p });
    if (entry[0] === "R" || entry[0] === "C") i++; // skip the "from" path of a rename/copy
  }
  return result;
}

/**
 * Independent Core Integrity check (plan section 2, Layer 1): runs `git` itself and never trusts self-reported
 * flags. Green only when there is no tracked or untracked modification outside `src/projects/<project>/`, and --
 * when the signed-off lock names a baseline commit -- no committed change outside that folder since the baseline.
 * Gitignored files (results/, bin/, *.local.json, local projects) are not reported by git; trust.ts adds what of them
 * matters (machine overrides, other local projects, results, the register).
 */
export async function coreIntegrity(repoRoot: string, project: string | null, baselineCommit: string | null): Promise<IntegrityReport> {
  const allowedPrefix = project ? `src/projects/${project}/` : null;
  const base: IntegrityReport = {
    status: "unknown", gitAvailable: false, headSha: null, shortSha: null, branch: null, project, allowedPrefix,
    modified: [], committedSinceBaseline: [], baselineCommit, baselineNote: "", checkedAt: nowUtc(), message: "", findings: []
  };
  try {
    const head = (await git(repoRoot, ["rev-parse", "HEAD"])).trim();
    base.gitAvailable = true;
    base.headSha = head;
    base.shortSha = head.slice(0, 7);
    base.branch = (await git(repoRoot, ["rev-parse", "--abbrev-ref", "HEAD"])).trim();
  } catch (e) {
    base.message = `git is not available or ${repoRoot} is not a git repository: ${(e as Error).message.split("\n")[0]}`;
    return base;
  }

  const status = parsePorcelainZ(await git(repoRoot, ["status", "--porcelain=v1", "-z", "--untracked-files=all"]));
  base.modified = status
    .filter(s => !allowedPrefix || !s.path.replace(/\\/g, "/").startsWith(allowedPrefix))
    .map(s => ({ path: s.path, code: s.code, area: areaOf(s.path, project) }));

  if (baselineCommit) {
    try {
      const names = (await git(repoRoot, ["diff", "--name-only", "-z", `${baselineCommit}`, "HEAD"])).split("\0").filter(Boolean);
      base.committedSinceBaseline = names
        .filter(n => !allowedPrefix || !n.startsWith(allowedPrefix))
        .map(n => ({ path: n, code: "committed", area: areaOf(n, project) }));
      base.baselineNote = `Committed changes compared with the sign-off commit ${baselineCommit.slice(0, 7)}.`;
    } catch {
      base.baselineNote = `Sign-off commit ${baselineCommit.slice(0, 7)} is not in this repository: committed changes cannot be checked.`;
      base.status = "modified";
    }
  } else {
    base.baselineNote = "No signed-off baseline commit (constraints_lock.json): only uncommitted changes are checked.";
  }

  const count = base.modified.length + base.committedSinceBaseline.length;
  if (base.status !== "modified") base.status = count === 0 ? "verified" : "modified";
  base.message = base.status === "verified"
    ? `Core Verified @ ${base.shortSha}`
    : `Core Modified — Review Required (${count} path${count === 1 ? "" : "s"} outside ${allowedPrefix ?? "the project folder"})`;
  return base;
}

export async function headCommit(repoRoot: string): Promise<string | null> {
  try {
    return (await git(repoRoot, ["rev-parse", "HEAD"])).trim();
  } catch {
    return null;
  }
}
