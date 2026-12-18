import type { IntegrityReport, TrustFinding } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { lockHash, readLock } from "./brief.js";
import { coreIntegrity } from "./git.js";
import { registerFindings } from "./register.js";
import { resultFindings } from "./resultWatch.js";
import { otherProjectFindings, overrideFindings } from "./localChanges.js";

/**
 * The Core Integrity badge: the independent git check (6B.1) plus what git cannot see -- lock and approvals the Control
 * Room did not record (K2 register), results changed after the fact (K5), machine overrides and changes in other
 * gitignored projects (K4). Red findings count like changed core paths: launching needs an explicit
 * acknowledgement. Amber findings are shown, but do not block.
 */
export async function trustReport(cfg: StudioConfig, project: string): Promise<IntegrityReport> {
  const lock = readLock(cfg, project);
  const report = await coreIntegrity(cfg.repoRoot, project, lock?.CoreBaselineCommit ?? null);
  return withFindings(report, [
    ...registerFindings(cfg, project, lock, lockHash),
    ...resultFindings(cfg, project),
    ...overrideFindings(cfg, project),
    ...(report.gitAvailable ? await otherProjectFindings(cfg, project) : [])
  ]);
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
