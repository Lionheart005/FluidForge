import path from "node:path";
import type { StudioConfig } from "./config.js";
import { nowUtc, readJson, writeJsonAtomic } from "./fsx.js";
import { controlRoomDir, HttpError } from "./projects.js";
import { recordRegisterDecision } from "./register.js";
import type { SchemaRegistry } from "./schemas.js";

export type Decision = "Approve" | "Reject" | "Acknowledge";

export interface ApprovalsFile {
  SchemaVersion: number;
  Decisions: { Fingerprint: string; SpecVersion?: string; Decision: Decision; TimestampUtc: string; By?: string; Note?: string }[];
}

/**
 * Appends a human decision to .control-room/approvals.json (append-only; FluidForge's SpecApprovalGate reads the
 * newest decision per fingerprint) and to the Control Room's register outside the repository (K2): a decision written
 * by anyone else is shown red. Tamper-evident, not tamper-proof (plan section 2a.3, docs/control-room.md).
 */
export function recordDecision(cfg: StudioConfig, schemas: SchemaRegistry, project: string,
  input: { fingerprint: string; specVersion?: string; decision: Decision; by?: string; note?: string }): ApprovalsFile {
  if (!/^(sha256|lock):[0-9a-f]{16,64}$/.test(input.fingerprint)) throw new HttpError(400, "Invalid fingerprint.");
  if (!["Approve", "Reject", "Acknowledge"].includes(input.decision)) throw new HttpError(400, "Decision must be Approve, Reject or Acknowledge.");
  const file = path.join(controlRoomDir(cfg, project), "approvals.json");
  const current = readJson<ApprovalsFile>(file) ?? { SchemaVersion: 1, Decisions: [] };
  const entry: ApprovalsFile["Decisions"][number] = { Fingerprint: input.fingerprint, Decision: input.decision, TimestampUtc: nowUtc() };
  if (input.specVersion) entry.SpecVersion = input.specVersion;
  if (input.by) entry.By = input.by;
  if (input.note) entry.Note = input.note.slice(0, 600);
  const next: ApprovalsFile = { SchemaVersion: 1, Decisions: [...current.Decisions, entry] };
  const problems = schemas.validate("approvals.schema.json", next);
  if (problems.length > 0) throw new HttpError(400, `approvals.json would be invalid: ${problems.join("; ")}`);
  writeJsonAtomic(file, next);
  recordRegisterDecision(cfg, project, entry); // K2: register outside the repository
  return next;
}
