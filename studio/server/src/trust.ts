import path from "node:path";
import type { IntegrityAck, IntegrityReport, IntegrityScope, ModifiedPath, TrustFinding } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { lockHash, readLock } from "./brief.js";
import { attachFingerprints, coreIntegrity } from "./git.js";
import { nowUtc, readJson, writeJsonAtomic } from "./fsx.js";
import { projectRelPrefix } from "./projects.js";
import { registerFindings } from "./register.js";
import { resultFindings } from "./resultWatch.js";
import { otherProjectFindings, overrideFindings } from "./localChanges.js";

/**
 * The Core Integrity badge: the independent git check (6B.1) plus what git cannot see -- lock and approvals the Control
 * Room did not record (K2 register), results changed after the fact (K5), machine overrides and changes in other
 * gitignored projects (K4). Red findings count like changed core paths: launching needs an explicit
 * acknowledgement. Amber findings are shown, but do not block.
 *
 * Breaches (paths outside the project folder) can be accepted locally one by one (see "acknowledgements" below, stored
 * outside the repository and bound to a fingerprint of the exact state). The raw status and message stay as git
 * reports them; the report only adds the counts and `launchBlocked`, which is false once every breach is accepted and
 * nothing else is red.
 */
export async function trustReport(cfg: StudioConfig, project: string): Promise<IntegrityReport> {
  const lock = readLock(cfg, project);
  const report = await coreIntegrity(cfg.repoRoot, project, lock?.CoreBaselineCommit ?? null, projectRelPrefix(cfg, project));
  if (report.gitAvailable) await attachFingerprints(cfg.repoRoot, report);
  const withAll = withFindings(report, [
    ...registerFindings(cfg, project, lock, lockHash),
    ...resultFindings(cfg, project),
    ...overrideFindings(cfg, project),
    ...(report.gitAvailable ? await otherProjectFindings(cfg, project) : [])
  ]);
  return applyAcknowledgements(cfg, withAll);
}

export function withFindings(report: IntegrityReport, findings: TrustFinding[]): IntegrityReport {
  if (findings.length === 0 || report.status === "unknown") return { ...report, findings };
  const bad = findings.filter(f => f.severity === "bad").length;
  const warn = findings.length - bad;
  const paths = report.modified.length + report.committedSinceBaseline.length;
  const status = paths > 0 || bad > 0 ? "modified" : "attention";
  const parts = [
    paths > 0 ? `${paths} path${paths === 1 ? "" : "s"} outside ${report.allowedPrefix ?? "the project folder"}` : null,
    bad > 0 ? `${bad} red finding${bad === 1 ? "" : "s"}` : null,
    warn > 0 ? `${warn} note${warn === 1 ? "" : "s"}` : null
  ].filter(Boolean).join(", ");
  const message = status === "modified"
    ? `${paths > 0 ? "Core Modified" : "Not Recorded"} — Review Required (${parts})`
    : `Core Verified @ ${report.shortSha} · ${parts}`;
  return { ...report, status, message, findings };
}

// ---- local acknowledgement of Core Integrity breaches ("accepted / intact") ----------------------------------------------
//
// Stored OUTSIDE the repository in `<stateDir>/integrity-acks.json` (STUDIO_STATE_DIR in tests), so neither an agent
// nor a commit can fake one. An acknowledgement is bound to (project, scope, path) AND the fingerprint of exactly the
// state the engineer looked at (git.ts: workingTreeFingerprint / committedFingerprint). Any later change of the file,
// of the diff or a new commit changes the fingerprint, so the acknowledgement lapses by itself and the path counts as
// unacknowledged again. The raw git status is never altered.

interface AckFile { SchemaVersion: 1; Projects: Record<string, Record<string, IntegrityAck>> }

export const ACK_FILE = "integrity-acks.json";
export const MAX_NOTE_LENGTH = 500;

const ackFile = (cfg: StudioConfig) => path.join(cfg.stateDir, ACK_FILE);
const ackKey = (scope: IntegrityScope, p: string) => `${scope}|${p.replace(/\\/g, "/")}`;

export function isScope(v: unknown): v is IntegrityScope {
  return v === "workingTree" || v === "committedSinceBaseline";
}

function loadAcks(cfg: StudioConfig): AckFile {
  const f = readJson<Partial<AckFile>>(ackFile(cfg));
  return { SchemaVersion: 1, Projects: f && typeof f.Projects === "object" && f.Projects ? f.Projects : {} };
}

/** Records (accepted) or removes (reopened) the acknowledgement of one breach. The caller validated the fingerprint. */
export function setAck(cfg: StudioConfig, project: string, entry: { path: string; scope: IntegrityScope; fingerprint?: string; accepted: boolean; note?: string }): void {
  const file = loadAcks(cfg);
  const mine = { ...(file.Projects[project] ?? {}) };
  const key = ackKey(entry.scope, entry.path);
  if (entry.accepted) {
    mine[key] = {
      path: entry.path, scope: entry.scope, fingerprint: entry.fingerprint ?? "", acceptedAt: nowUtc(),
      ...(entry.note ? { note: entry.note } : {})
    };
  } else {
    delete mine[key];
  }
  file.Projects[project] = mine;
  writeJsonAtomic(ackFile(cfg), file);
}

/** Marks every breach of the report as acknowledged / stale and adds the counts and the launch decision. */
export function applyAcknowledgements(cfg: StudioConfig, report: IntegrityReport): IntegrityReport {
  const stored = report.project ? loadAcks(cfg).Projects[report.project] ?? {} : {};
  const valid: IntegrityAck[] = [];
  const mark = (m: ModifiedPath): ModifiedPath => {
    const ack = m.scope && m.fingerprint ? stored[ackKey(m.scope, m.path)] : undefined;
    if (!ack) return m;
    if (ack.fingerprint === m.fingerprint) {
      valid.push({ path: m.path, scope: ack.scope, fingerprint: ack.fingerprint, acceptedAt: ack.acceptedAt, ...(ack.note ? { note: ack.note } : {}) });
      return { ...m, acknowledged: true, acceptedAt: ack.acceptedAt, ...(ack.note ? { ackNote: ack.note } : {}) };
    }
    return { ...m, acknowledged: false, ackStale: true };
  };
  const modified = report.modified.map(mark);
  const committedSinceBaseline = report.committedSinceBaseline.map(mark);

  const total = modified.length + committedSinceBaseline.length;
  const acknowledgedCount = valid.length;
  const unacknowledgedCount = total - acknowledgedCount;
  const allAcknowledged = total > 0 && unacknowledgedCount === 0;
  const redFindings = (report.findings ?? []).some(f => f.severity === "bad");
  const launchBlocked = report.status === "verified" || report.status === "attention"
    ? false
    : !(report.status === "modified" && allAcknowledged && !redFindings && !report.baselineUnverifiable);
  return { ...report, modified, committedSinceBaseline, acknowledged: valid, acknowledgedCount, unacknowledgedCount, allAcknowledged, launchBlocked };
}
