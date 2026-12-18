import fs from "node:fs";
import path from "node:path";
import type { ConstraintsLock, TrustFinding } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, readJson, writeJsonAtomic } from "./fsx.js";
import { controlRoomDir } from "./projects.js";

/**
 * K2 / E4 (b): the Control Room's own register, kept OUTSIDE the repository (`<stateDir>/register/<Project>.json`,
 * by default under `~/.fluidforge-studio/<repo-id>/`). Projects are gitignored (SI-8), so git no longer keeps a history
 * of `.control-room/`, and that folder lies inside the agent's write area. The register records every sign-off and
 * every decision the Control Room itself writes; anything in `constraints_lock.json` / `approvals.json` it did not
 * record is shown red ("not recorded by the Control Room").
 *
 * Honest limit: a process with the engineer's user rights can also write the register. It turns silent edits of the
 * project folder into visible ones; it is not a security boundary (docs/control-room.md).
 */
export interface RegisterDecision { Fingerprint: string; Decision: string; TimestampUtc: string; SpecVersion?: string; By?: string; Note?: string }

export interface ProjectRegister {
  SchemaVersion: 1;
  Project: string;
  /**
   * Every lock state the Control Room accepted, in the order it happened: its own sign-offs and explicit adoptions
   * (`LockSha256` = content hash from `lockHash`, null = no lock). The project's lock must equal the last one.
   */
  LockEvents: { Kind: "SignOff" | "Adopted"; LockSha256: string | null; SignedOffUtc?: string; RecordedUtc: string }[];
  /** Every decision the Control Room appended to approvals.json (or adopted). */
  Decisions: RegisterDecision[];
  /** Explicit adoptions of files that existed before the register (or that the engineer reviewed and accepted). */
  Adoptions: { RecordedUtc: string; Decisions: number }[];
}

export function registerPath(cfg: StudioConfig, project: string): string {
  return path.join(cfg.stateDir, "register", `${project}.json`);
}

export function readRegister(cfg: StudioConfig, project: string): ProjectRegister | null {
  return readJson<ProjectRegister>(registerPath(cfg, project));
}

function load(cfg: StudioConfig, project: string): ProjectRegister {
  return readRegister(cfg, project) ?? { SchemaVersion: 1, Project: project, LockEvents: [], Decisions: [], Adoptions: [] };
}

export function recordSignoff(cfg: StudioConfig, project: string, lockSha256: string, signedOffUtc: string): void {
  const reg = load(cfg, project);
  reg.LockEvents.push({ Kind: "SignOff", LockSha256: lockSha256, SignedOffUtc: signedOffUtc, RecordedUtc: nowUtc() });
  writeJsonAtomic(registerPath(cfg, project), reg);
}

export function recordRegisterDecision(cfg: StudioConfig, project: string, decision: RegisterDecision): void {
  const reg = load(cfg, project);
  reg.Decisions.push({ ...decision });
  writeJsonAtomic(registerPath(cfg, project), reg);
}

/** Lock hash of the newest lock event; null = no lock expected. */
function latestLock(reg: ProjectRegister): string | null {
  return reg.LockEvents.at(-1)?.LockSha256 ?? null;
}

const key = (d: { Fingerprint: string; Decision: string; TimestampUtc: string }) => `${d.Fingerprint}|${d.Decision}|${d.TimestampUtc}`;

function readApprovals(cfg: StudioConfig, project: string): RegisterDecision[] {
  return readJson<{ Decisions?: RegisterDecision[] }>(path.join(controlRoomDir(cfg, project), "approvals.json"))?.Decisions ?? [];
}

/**
 * Compares the project's lock and approvals with the register. `lockHashOf` computes the content hash of a lock (the
 * same function the sign-off uses), so a lock whose content AND self-hash were rewritten is still detected.
 */
export function registerFindings(cfg: StudioConfig, project: string, lock: ConstraintsLock | null, lockHashOf: (l: ConstraintsLock) => string): TrustFinding[] {
  const reg = readRegister(cfg, project);
  const approvals = readApprovals(cfg, project);
  const where = path.relative(cfg.repoRoot, controlRoomDir(cfg, project)).replace(/\\/g, "/");
  if (!reg) {
    if (!lock && approvals.length === 0) return [];
    return [{
      severity: "warn", kind: "register",
      title: "Sign-off and approvals not yet in the Control Room register",
      detail: `${where}/ has ${lock ? "a constraints_lock.json" : "no lock"} and ${approvals.length} approval decision(s), but the register (${registerPath(cfg, project)}) does not exist yet `
        + "(files from before the register, or written outside the Control Room). Review them and adopt them, or sign off again.",
      path: `${where}/`
    }];
  }

  const findings: TrustFinding[] = [];
  // The lock must equal the LATEST recorded state: restoring an older signed-off lock is a change as well.
  const expected = latestLock(reg);
  if (lock && lockHashOf(lock) !== expected) {
    findings.push({ severity: "bad", kind: "register", title: "Lock not recorded by the Control Room",
      detail: "constraints_lock.json differs from the last sign-off the Control Room recorded: it was written or changed outside the Control Room.",
      path: `${where}/constraints_lock.json` });
  }
  if (!lock && expected) {
    findings.push({ severity: "bad", kind: "register", title: "Signed-off lock removed",
      detail: "The Control Room recorded a sign-off, but constraints_lock.json is missing.", path: `${where}/constraints_lock.json` });
  }
  const recorded = new Set(reg.Decisions.map(key));
  for (const d of approvals.filter(a => !recorded.has(key(a)))) {
    findings.push({ severity: "bad", kind: "register", title: "Approval not recorded by the Control Room",
      detail: `${d.Decision} of ${d.SpecVersion ?? d.Fingerprint.slice(0, 19)} at ${d.TimestampUtc}${d.By ? ` by ${d.By}` : ""} was not recorded by this Control Room (written outside it, or before its register existed). FluidForge's runner reads approvals.json and acts on it.`,
      path: `${where}/approvals.json` });
  }
  const present = new Set(approvals.map(key));
  for (const d of reg.Decisions.filter(r => !present.has(key(r)))) {
    findings.push({ severity: "bad", kind: "register", title: "Recorded decision removed from approvals.json",
      detail: `${d.Decision} of ${d.SpecVersion ?? d.Fingerprint.slice(0, 19)} at ${d.TimestampUtc} is in the register but no longer in approvals.json.`,
      path: `${where}/approvals.json` });
  }
  return findings;
}

/** The engineer reviewed the current lock and approvals and accepts them into the register (explicit action). */
export function adoptIntoRegister(cfg: StudioConfig, project: string, lock: ConstraintsLock | null, lockHashOf: (l: ConstraintsLock) => string): ProjectRegister {
  const reg = load(cfg, project);
  const recorded = new Set(reg.Decisions.map(key));
  const approvals = readApprovals(cfg, project);
  const fresh = approvals.filter(a => !recorded.has(key(a)));
  // Decisions that were removed from approvals.json stay removed in the register as well: adopt the file as it is.
  const present = new Set(approvals.map(key));
  reg.Decisions = [...reg.Decisions.filter(d => present.has(key(d))), ...fresh];
  reg.LockEvents.push({ Kind: "Adopted", LockSha256: lock ? lockHashOf(lock) : null, RecordedUtc: nowUtc() });
  reg.Adoptions.push({ RecordedUtc: nowUtc(), Decisions: fresh.length });
  fs.mkdirSync(path.dirname(registerPath(cfg, project)), { recursive: true });
  writeJsonAtomic(registerPath(cfg, project), reg);
  return reg;
}
