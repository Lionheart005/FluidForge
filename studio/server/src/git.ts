import crypto from "node:crypto";
import fs from "node:fs";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import path from "node:path";
import type { IntegrityReport, IntegrityScope, ModifiedPath } from "../../shared/types.js";
import { nowUtc } from "./fsx.js";

const run = promisify(execFile);

async function git(repoRoot: string, args: string[]): Promise<string> {
  const { stdout } = await run("git", ["-C", repoRoot, ...args], { maxBuffer: 64 * 1024 * 1024, windowsHide: true });
  return stdout;
}

const norm = (p: string) => p.replace(/\\/g, "/");

/**
 * `.plans/` holds the planning documents of the engineer and the supervisor, not code that influences a run. Editing a
 * plan must not turn the Core Integrity badge red (scripts/core-lock.* do not guard it either), so it is excluded from
 * both lists below. Every other path outside the project folder still counts.
 */
export const PLANS_PREFIX = ".plans/";
export const isPlansPath = (p: string) => norm(p).startsWith(PLANS_PREFIX);

/** Area label of a repository path (display only; everything outside the project folder counts). */
export function areaOf(p: string, project: string | null): ModifiedPath["area"] {
  const s = norm(p);
  if (s.startsWith("src/FluidForge/")) return "core";
  if (s.startsWith("schemas/")) return "schemas";
  if (s.startsWith("scripts/")) return "scripts";
  if (s.startsWith("studio/")) return "studio";
  if (s.startsWith("tools/")) return "tools";
  if (s.startsWith("tests/")) return "tests";
  if (s.startsWith("third_party/")) return "third_party";
  // SI-10: projects live in src/projects/ or in the optional src/projects-private/ (a name exists in one root only).
  for (const root of ["src/projects/", "src/projects-private/"])
    if (s.startsWith(root) && (!project || !s.startsWith(`${root}${project}/`))) return "other-project";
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
 * flags. Green only when there is no tracked or untracked modification outside `src/projects/<project>/` (or
 * `src/projects-private/<project>/`, passed as `allowedPrefixOverride`), and -- when the signed-off lock names a
 * baseline commit -- no committed change outside that folder since the baseline. `.plans/` is not counted.
 * Gitignored files (results/, bin/, *.local.json, local projects) are not reported by git; trust.ts adds what of them
 * matters (machine overrides, other local projects, results, the register).
 */
export async function coreIntegrity(repoRoot: string, project: string | null, baselineCommit: string | null, allowedPrefixOverride?: string): Promise<IntegrityReport> {
  const allowedPrefix = project ? (allowedPrefixOverride ?? `src/projects/${project}/`) : null;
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
    .filter(s => !isPlansPath(s.path))
    .filter(s => !allowedPrefix || !norm(s.path).startsWith(allowedPrefix))
    .map(s => ({ path: s.path, code: s.code, area: areaOf(s.path, project) }));

  if (baselineCommit) {
    try {
      const names = (await git(repoRoot, ["diff", "--name-only", "-z", `${baselineCommit}`, "HEAD"])).split("\0").filter(Boolean);
      base.committedSinceBaseline = names
        .filter(n => !isPlansPath(n))
        .filter(n => !allowedPrefix || !n.startsWith(allowedPrefix))
        .map(n => ({ path: n, code: "committed", area: areaOf(n, project) }));
      base.baselineNote = `Committed changes compared with the sign-off commit ${baselineCommit.slice(0, 7)}.`;
    } catch {
      base.baselineNote = `Sign-off commit ${baselineCommit.slice(0, 7)} is not in this repository: committed changes cannot be checked.`;
      base.status = "modified";
      base.baselineUnverifiable = true;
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

// ---- fingerprints for local acknowledgements -------------------------------------------------------------------------

const sha = (...parts: string[]) => crypto.createHash("sha256").update(parts.join("\0")).digest("hex");

/** SHA-256 of a file, streamed (an untracked file may be large); never throws. */
function hashFile(abs: string): Promise<string> {
  return new Promise(resolve => {
    const h = crypto.createHash("sha256");
    const s = fs.createReadStream(abs);
    s.on("error", () => resolve("UNREADABLE"));
    s.on("data", d => h.update(d));
    s.on("end", () => resolve(h.digest("hex")));
  });
}

/** Fingerprint of a committed breach: the baseline, the current HEAD and the path (any new commit invalidates it). */
export function committedFingerprint(baselineCommit: string, headSha: string, p: string): string {
  return sha("committed", baselineCommit, headSha, norm(p));
}

/**
 * Fingerprint of a working-tree breach, bound to exactly the current content:
 * - deleted file: the `DELETED` sentinel together with the diff against HEAD (no read of a file that is gone),
 * - untracked file: SHA-256 of its content (symlink: of its target; directory / nested repository: of its type),
 * - tracked file: SHA-256 of `git diff HEAD -- <path>` (index and working tree against HEAD).
 * Any later edit, revert or new commit changes the value, so the acknowledgement lapses by itself.
 */
export async function workingTreeFingerprint(repoRoot: string, m: { path: string; code: string }): Promise<string> {
  const abs = path.join(repoRoot, m.path);
  let st: fs.Stats | null = null;
  try { st = await fs.promises.lstat(abs); } catch { st = null; } // ENOENT / ENOTDIR: the file is gone

  const diff = async () => {
    try { return await git(repoRoot, ["--literal-pathspecs", "diff", "HEAD", "--no-ext-diff", "--no-color", "--", m.path]); }
    catch { return ""; }
  };

  if (!st) return sha("workingTree", "DELETED", norm(m.path), sha(await diff()));
  if (m.code === "??") {
    if (st.isSymbolicLink()) {
      let target = "";
      try { target = await fs.promises.readlink(abs); } catch { /* unreadable link: type only */ }
      return sha("workingTree", "untracked-symlink", norm(m.path), target);
    }
    if (st.isDirectory()) return sha("workingTree", "untracked-directory", norm(m.path));
    return sha("workingTree", "untracked", norm(m.path), await hashFile(abs));
  }
  const d = await diff();
  if (d.length > 0) return sha("workingTree", "diff", norm(m.path), sha(d));
  // No diff text (e.g. a staged add that equals HEAD is not possible; unmerged paths and odd states): bind to content.
  return sha("workingTree", "state", m.code, norm(m.path), st.isFile() ? await hashFile(abs) : "non-file");
}

const MAX_FINGERPRINTED = 500;

/**
 * Adds `scope` and `fingerprint` to every breach of the report (in place). More than 500 paths are not fingerprinted
 * beyond the first 500 (they cannot be acknowledged individually; a mass change should be looked at, not ticked off).
 */
export async function attachFingerprints(repoRoot: string, report: IntegrityReport): Promise<void> {
  const jobs: { m: ModifiedPath; scope: IntegrityScope }[] = [
    ...report.modified.map(m => ({ m, scope: "workingTree" as const })),
    ...report.committedSinceBaseline.map(m => ({ m, scope: "committedSinceBaseline" as const }))
  ];
  for (const j of jobs) j.m.scope = j.scope;
  const todo = jobs.slice(0, MAX_FINGERPRINTED);
  let next = 0;
  const worker = async () => {
    for (;;) {
      const i = next++;
      if (i >= todo.length) return;
      const { m, scope } = todo[i];
      m.fingerprint = scope === "workingTree"
        ? await workingTreeFingerprint(repoRoot, m)
        : committedFingerprint(report.baselineCommit ?? "", report.headSha ?? "", m.path);
    }
  };
  await Promise.all(Array.from({ length: Math.min(8, todo.length) }, worker));
}
