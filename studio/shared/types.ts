// Shared API types of the FluidForge Control Room (server <-> web). Plain data only.

/**
 * verified: nothing outside the project changed and no finding · attention: only amber findings (launch allowed) ·
 * modified: changed paths or a red finding (launch needs an explicit acknowledgement) · unknown: git unavailable.
 */
export type IntegrityStatus = "verified" | "attention" | "modified" | "unknown";

/**
 * Something the git check cannot see but the engineer must: entries in lock/approvals the Control Room did not record
 * (K2 register), results changed after the fact (K5), active machine overrides and changes in other gitignored projects
 * (K4). `warn` = amber, `bad` = red (blocks launch until acknowledged).
 */
export interface TrustFinding {
  severity: "warn" | "bad";
  kind: "register" | "override" | "other-project" | "results";
  title: string;
  detail: string;
  path?: string;
}

export interface ModifiedPath {
  path: string;
  /** git porcelain code, e.g. "M", "A", "D", "??", or "committed" for changes since the baseline commit. */
  code: string;
  /** Protected area the path belongs to. */
  area: "core" | "schemas" | "scripts" | "studio" | "tools" | "tests" | "third_party" | "other-project" | "other";
}

export interface IntegrityReport {
  status: IntegrityStatus;
  gitAvailable: boolean;
  headSha: string | null;
  shortSha: string | null;
  branch: string | null;
  project: string | null;
  allowedPrefix: string | null;
  modified: ModifiedPath[];
  committedSinceBaseline: ModifiedPath[];
  baselineCommit: string | null;
  baselineNote: string;
  checkedAt: string;
  message: string;
  /** K2/K4: findings beyond git (register, machine overrides); empty when none. */
  findings: TrustFinding[];
}

export interface ProjectSummary {
  name: string;
  hasBrief: boolean;
  hasLock: boolean;
  hasLogbook: boolean;
  hasDesignSummary: boolean;
  hasLocalResults: boolean;
  syncedServers: string[];
}

export interface BriefObjective { Name: string; Metric?: string | null; Direction: "Minimize" | "Maximize"; Weight: number; Unit?: string | null }
export interface BriefConstraint { Name: string; Metric?: string | null; Kind: "AtMost" | "AtLeast"; Limit: number; Unit?: string | null }
export interface AllowedDeviation { Section: string; Key: string; Value?: string | null; Reason: string }
export interface BaselineSpec { Mode: "None" | "Nominal" | "Parameters"; Parameters: Record<string, number>; Description?: string | null; MinSignificantImprovement?: number | null }

/** SI-7: a file in .control-room/attachments/ (never in git, never on the server). */
export interface BriefAttachment {
  File: string; Sha256: string; SizeBytes: number;
  Kind: "Requirements" | "Drawing" | "Image" | "ReferenceGeometry" | "Other";
  Description?: string | null; Binding: boolean; AddedUtc?: string | null;
}
export interface AttachmentChange { file: string; change: "added" | "removed" | "changed" }

export interface ProjectBrief {
  SchemaVersion: number;
  ProjectName: string;
  ProblemStatement: string;
  Interfaces?: string | null;
  KeepOuts?: string | null;
  ManufacturingMethod?: string | null;
  PhysicsIntent: string;
  Presets: { Simulation?: string | null; Fem?: string | null; Material?: string | null; Optimizer?: string | null };
  AllowedDeviations: AllowedDeviation[];
  Objectives: BriefObjective[];
  Constraints: BriefConstraint[];
  Budget: { MaxIterations: number; VariantsPerIteration: number; ServerTarget?: string | null };
  Baseline: BaselineSpec;
  SpecChangePolicy: "Autonomous" | "ApprovalRequired";
  Notes?: string | null;
  UpdatedUtc?: string | null;
  Attachments?: BriefAttachment[];
}

export interface ConstraintsLock extends Omit<ProjectBrief, "ProjectName" | "ProblemStatement" | "Interfaces" | "KeepOuts" | "ManufacturingMethod" | "PhysicsIntent" | "Budget" | "Notes" | "UpdatedUtc" | "SchemaVersion"> {
  SchemaVersion: number;
  Project: string;
  SignedOffUtc: string;
  SignedOffBy?: string | null;
  BriefSha256?: string | null;
  LockSha256?: string | null;
  CoreBaselineCommit?: string | null;
}

export interface LockCheck {
  present: boolean;
  integrity: "ok" | "tampered" | "missing" | "unsigned";
  expectedSha256: string | null;
  storedSha256: string | null;
  briefChangedSinceSignOff: boolean | null;
  /** SI-7: attachments added, removed or changed since sign-off (compared with the hashes in the lock). */
  attachmentChanges: AttachmentChange[];
  presetChecks: { role: string; brief: string; actual: string[]; ok: boolean }[];
  unapprovedOverrides: { section: string; key: string; presetValue: string; effectiveValue: string; qualityGate: boolean }[];
  approvedOverrides: { section: string; key: string; effectiveValue: string; reason: string }[];
}

/** SI-5: schemas/native-keywords.json (generated from the C# [Setting]/[NativeKey] attributes). */
export interface NativeSetting {
  Kind: "Native" | "Derived" | "FluidForgeOnly" | "Machine";
  Native: { File: string; Key: string }[];
  Note: string; FormerNames: string[]; Description: string;
}
export type NativeMap = Record<string, unknown>;
/** SI-5: <run dir>/native-values/<tool>_<case>.json — values as written into the generated solver input. */
export interface NativeValuesRecord {
  File: string; Section: string; Tool: string | null; GeneratedUtc: string;
  Values: { Setting: string; Kind: string; File: string; Key: string; Written: string }[];
  Fixed: { File: string; Key: string; Expected: string; Written: string }[];
}

export interface PresetDiffEntry {
  Section: string; Key: string; Preset: string; PresetValue: string; EffectiveValue: string;
  Status: "Preset" | "Overridden" | "RepeatsPreset"; OverriddenBy: string | null; QualityGate: boolean; AllowedByBrief?: boolean;
}

export interface SpecChange { Category: string; Item: string; Before: string | null; After: string | null; DisplayClass: string; Text: string }

export interface SpecVersionEntry {
  Version: string; Fingerprint: string; FirstSeenUtc: string; LastSeenUtc: string; RunStarts: string[];
  PreviousVersion: string | null; ChangesFromPrevious: SpecChange[]; DisplayClass: string;
  ChangesFromReference: SpecChange[]; ReferenceDisplayClass: string;
  Champion: { Id: string; Fitness: number; Objectives: Record<string, number>; ConstraintActuals: Record<string, number> } | null;
  Flags: { MeetsReferenceRequirements: boolean | null; DominatedByPreviousChampion: boolean | null; Verdict: string; Notes: string[] } | null;
  ApprovalState: string;
  /** K2 / E4: unified diff of the evaluator code from the previous version (projects have no git history). */
  EvaluatorDiff?: string | null;
  EvaluatorDiffNote?: string | null;
}

export interface SpecHistory {
  Project: string; SpecChangePolicy: string; CurrentVersion: string | null;
  Reference: { Source: string; SpecVersion: string | null; Fingerprint: string | null };
  Versions: SpecVersionEntry[];
  Log: { TimestampUtc: string; Kind: string; SpecVersion: string | null; Text: string }[];
  Outcome: RunOutcome | null;
}

export interface RunOutcome {
  Classification: "Improved" | "NoSignificantImprovement" | "Infeasible" | "NotClassified";
  Reason: string; ReferenceSource: string | null; ReferenceSpecVersion: string | null; BaselineId: string | null;
  BaselineValid: boolean; Candidates: number; FeasibleUnderReference: number; UndecidedUnderReference: number; BestId: string | null;
  Gains: { Objective: string; Direction: string; Baseline: number; Value: number; RelativeGain: number; Band: number; Significant: boolean; SignificantlyWorse: boolean; BandSource: string }[];
  BandMethod: string; Notes: string[];
}

export interface VariantRow {
  id: string;
  iteration: number;
  variant: number;
  fidelity: string;
  status: "Valid" | "Infeasible" | "Failed" | "Disqualified" | "Baseline";
  failedStage: string;
  fitness: number | null;
  feasible: boolean;
  resultGrade: string | null;
  specVersion: string | null;
  stlPath: string;
  thumbnail: string | null;
  parameters: Record<string, number>;
  objectives: Record<string, number>;
  constraints: Record<string, number>;
  metrics: Record<string, number>;
}

export interface RunDirInfo { id: string; label: string; relPath: string; hasResults: boolean }

export interface RunData {
  source: string;
  dir: RunDirInfo;
  columns: { parameters: string[]; objectives: string[]; constraints: string[]; metrics: string[] };
  rows: VariantRow[];
  diagnose: Record<string, unknown> | null;
  presetDiff: { Entries: PresetDiffEntry[]; Presets: { Stage: string; Preset: string; IsProduction: boolean }[]; Summary: Record<string, number | null>; HasLock: boolean } | null;
  effectiveConfig: Record<string, unknown> | null;
  specHistory: SpecHistory | null;
  pareto: Record<string, unknown> | null;
  specPause: { State: string; SpecVersion: string; Fingerprint: string; SinceUtc: string } | null;
  resultGrade: string | null;
}

export interface LogbookEntryView {
  line: number;
  valid: boolean;
  problems: string[];
  raw: string;
  timestamp: string | null;
  type: string | null;
  title: string | null;
  text: string | null;
  specVersion: string | null;
  runId: string | null;
  variantIds: string[];
  attachments: string[];
}

export interface ChangeCard {
  specVersion: string;
  previousVersion: string | null;
  displayClass: string;
  firstSeenUtc: string;
  what: SpecChange[];
  why: { title: string; text: string; timestamp: string } | null;
  justification: "given" | "missing";
  flags: SpecVersionEntry["Flags"];
  championBefore: SpecVersionEntry["Champion"];
  championAfter: SpecVersionEntry["Champion"];
  approvalState: string;
  fingerprint: string;
  isReference: boolean;
  evaluatorDiff: string | null;
  evaluatorDiffNote: string | null;
}

export interface SinceLastVisit {
  since: string | null;
  evaluations: number;
  validPct: number | null;
  failures: number;
  specChanges: Record<string, number>;
  bestImprovement: { classification: string; text: string } | null;
}

export interface LogbookData {
  status: { markdown: string | null; problems: string[] };
  entries: LogbookEntryView[];
  changeCards: ChangeCard[];
  sinceLastVisit: SinceLastVisit;
}

export interface WorkflowGraphNode {
  Id: string; Type: string; Label?: string; InputStep?: string | null; SeedFromStep?: string | null; Optimizer?: string | null;
  PauseForApproval?: boolean; Stages?: { Id: string; Solver: string; Preset?: string | null; MeshFactor?: number | null; Gate?: unknown }[];
  [key: string]: unknown;
}

export interface SyncStatus { running: boolean; lastResult: { ok: boolean; message: string; finishedAt: string; files: number } | null }

export interface RunControlStatus {
  running: boolean;
  pid: number | null;
  target: "local" | "server" | null;
  startedAt: string | null;
  logTail: string[];
}
