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

/** Where a breach comes from: the working tree (`git status`) or commits since the signed-off baseline commit. */
export type IntegrityScope = "workingTree" | "committedSinceBaseline";

export interface ModifiedPath {
  path: string;
  /** git porcelain code, e.g. "M", "A", "D", "??", or "committed" for changes since the baseline commit. */
  code: string;
  /** Protected area the path belongs to. */
  area: "core" | "schemas" | "scripts" | "studio" | "tools" | "tests" | "third_party" | "other-project" | "other";
  /** Which list the path is in (set by the server). */
  scope?: IntegrityScope;
  /**
   * Content fingerprint of exactly this state (working tree: hash of `git diff HEAD -- path`, `DELETED` sentinel or
   * file hash; committed: hash of baseline, HEAD and path). An acknowledgement is only valid for this fingerprint.
   */
  fingerprint?: string;
  /** The engineer accepted exactly this state locally (acknowledgement outside the repository). */
  acknowledged?: boolean;
  /** An acknowledgement exists, but the state changed since (fingerprint differs): it no longer counts. */
  ackStale?: boolean;
  acceptedAt?: string;
  ackNote?: string;
}

/** A valid local acknowledgement of one breach (stored outside the repository, never in git). */
export interface IntegrityAck {
  path: string;
  scope: IntegrityScope;
  fingerprint: string;
  acceptedAt: string;
  note?: string;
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
  /** The signed-off baseline commit is not in this repository: committed changes cannot be checked at all. */
  baselineUnverifiable?: boolean;
  checkedAt: string;
  message: string;
  /** K2/K4: findings beyond git (register, machine overrides); empty when none. */
  findings: TrustFinding[];
  /** Local acknowledgements that still match the current state of their path. */
  acknowledged?: IntegrityAck[];
  acknowledgedCount?: number;
  /** Breaches (paths outside the project) without a valid acknowledgement, stale ones included. */
  unacknowledgedCount?: number;
  /** Every breach is acknowledged (and there is at least one). Does NOT cover red findings or an unreadable baseline. */
  allAcknowledged?: boolean;
  /**
   * Launching needs the explicit "launch anyway" acknowledgement. False for verified / attention, and for
   * `modified` only when every breach is acknowledged and nothing else is red (`status` itself stays honest).
   */
  launchBlocked?: boolean;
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
  /**
   * WP 7.5.5: MaxWallTimeHours / MaxRamGb / MaxDiskUsageGb are optional hard limits (absent = unlimited). The agent plans
   * within them; FluidForge stops hard and resumably when one is exceeded. simulation.json values win when set.
   */
  Budget: {
    MaxIterations: number; VariantsPerIteration: number; ServerTarget?: string | null;
    MaxWallTimeHours?: number | null; MaxRamGb?: number | null; MaxDiskUsageGb?: number | null;
  };
  Baseline: BaselineSpec;
  SpecChangePolicy: "Autonomous" | "ApprovalRequired";
  Notes?: string | null;
  UpdatedUtc?: string | null;
  Attachments?: BriefAttachment[];
  /** WP 7.5.2: design freedom 1..5 (null/absent = 4, default). Agent guidance only, never part of the lock. */
  DesignFreedom?: number | null;
  /**
   * WP 7.5.4: optional printer settings (absent = printer-independent). Values are copied from a preset, so later preset
   * changes never alter the project. Agent guidance only, never part of the lock. No voxel resolutions (the agent decides).
   */
  Printer?: BriefPrinter | null;
}

/** WP 7.5.4: box dimensions in mm. */
export interface BriefDimensionsMm { X: number; Y: number; Z: number }

export type PrinterProcess = "FDM" | "MetalLPBF";

/** WP 7.5.4: optional printer section of the brief (C#: Core.ControlRoom.BriefPrinter). Every field is optional. */
export interface BriefPrinter {
  PresetName?: string | null;
  Process?: PrinterProcess | string | null;
  NozzleDiameterMm?: number | null;
  LineWidthMm?: number | null;
  MinThicknessMm?: number | null;
  BuildVolumeMm?: BriefDimensionsMm | null;
  /** "+Z" (default), "-Z", "+X", "-X", "+Y", "-Y". */
  BuildDirection?: string | null;
}

export interface ConstraintsLock extends Omit<ProjectBrief, "ProjectName" | "ProblemStatement" | "Interfaces" | "KeepOuts" | "ManufacturingMethod" | "PhysicsIntent" | "Budget" | "Notes" | "UpdatedUtc" | "SchemaVersion" | "DesignFreedom" | "Printer"> {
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
  /** WP 7.5.5: hard resource stop (run-info.json / workflow-state.json / diagnose.json), or null. */
  stop?: RunStop | null;
}

/** WP 7.5.5: why a run stopped early and resumably (WallTimeLimitExceeded, DiskLimitExceeded, RamLimitExceeded). */
export interface RunStop {
  reason: string;
  message: string | null;
  elapsedWallTimeSeconds: number | null;
  /** File the stop was read from. */
  source: "run-info.json" | "workflow-state.json" | "diagnose.json";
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

// ---- Results tab: AI results overview (GET /api/projects/:p/results/summary) ---------------------------------------------

/** A markdown summary found for the project (design_summary.md first), with where it came from. */
export interface ResultsMarkdownSource { sourcePath: string; updatedAt: string; markdown: string; truncated: boolean }

export interface ResultsWorkflowStep {
  id: string; type: string | null; status: string; durationSec: number | null;
  startedUtc: string | null; finishedUtc: string | null; inputCount: number | null; outputCount: number | null; error: string | null;
}

export interface ResultsImage {
  /** Value for `GET .../results/image?path=`: `media/<file>` or `results/<relative path>`. */
  ref: string;
  name: string;
  area: "media" | "results";
  sizeBytes: number;
  updatedAt: string;
}

export interface ResultsSummary {
  project: string;
  /** Highest-priority summary file that exists, or null. */
  summary: ResultsMarkdownSource | null;
  /** Lower-priority summary files that exist as well (not rendered). */
  otherSummaries: { sourcePath: string; updatedAt: string }[];
  /** workflow-state.json (Level-2 workflow) or null for single-loop runs / no results. */
  workflow: { sourcePath: string; name: string | null; overallStatus: string | null; startedUtc: string | null; updatedUtc: string | null; totalDurationSec: number | null; steps: ResultsWorkflowStep[] } | null;
  /** Facts from results.csv / spec-history.json / summary.json; every part is null when the file is missing or unreadable. */
  metrics: {
    run: { sourcePath: string; evaluations: number; valid: number; feasible: number; failed: number; bestFitness: number | null; bestId: string | null } | null;
    spec: { sourcePath: string; currentVersion: string | null; outcome: string | null; versions: number | null } | null;
    summaryJson: { sourcePath: string; entries: { key: string; value: string }[] } | null;
  };
  images: ResultsImage[];
  /** More images exist than the listed maximum. */
  imagesTruncated: boolean;
  hasResultsDir: boolean;
  /** WP 7.5-FEM.2c: print assumptions of the structural result (print_sheet.json); null/absent when none exists. */
  printSheet?: PrintSheet | null;
  /** WP 7.5-FEM.3B: mesh facts of the newest CalculiX result (fem_summary.json); null/absent when none exists. */
  femSummary?: FemSummary | null;
}

/**
 * WP 7.5-FEM.3B: calculation-mesh facts of a CalculiX result (fem_summary.json). The calculation surface may be a
 * simplified copy of the manufacturing STL; `surfaceRemeshMaxDevMm` is its largest deviation (0 = STL meshed unchanged).
 * The manufacturing STL is never changed. Every field may be null (older runs).
 */
export interface FemSummary {
  surfaceRemeshMaxDevMm: number | null;
  usedSurfaceRemesh: boolean | null;
  elements: number | null;
  targetElementSizeMm: number | null;
  minWallThicknessMm: number | null;
  maxVonMisesMPa: number | null;
  minSafetyFactor: number | null;
  /** Repository-relative path of the file shown. */
  sourcePath: string;
  updatedAt: string;
  /** Further fem_summary.json files found (not shown). */
  otherCount: number;
}

/**
 * WP 7.5-FEM.2c: the print settings a structural verification was calculated for (print_sheet.json next to a
 * CalculiX case or a topology-grower candidate). Every field may be null (older runs / older schema).
 */
export interface PrintSheet {
  schemaVersion: number | null;
  /** "CalculiX" | "NativeGrower". */
  source: string | null;
  material: string | null;
  infillPercent: number | null;
  buildDirection: number[] | null;
  buildDirectionLabel: string | null;
  layerModelActive: boolean | null;
  minMemberThicknessMm: number | null;
  /** "Printer" | "UserOverride" | "PartScaleFallback". */
  minThicknessSource: string | null;
  /** "FDM" | "MetalLPBF" | null. */
  process: string | null;
  overhangRuleDeg: number | null;
  bridgeLengthMm: number | null;
  splitPartNote: string | null;
  assumptionsSummary: string | null;
  /** Repository-relative path of the file shown. */
  sourcePath: string;
  updatedAt: string;
  /** Further valid print_sheet.json files found (not shown). */
  otherCount: number;
}

/** WP 7.5.3: one individual high-resolution inspection view (path relative to the results root). */
export interface InspectionView { id: string; label: string; path: string }

/** WP 7.5.3: one per-parameter Min / Nominal / Max image (path relative to the results root). */
export interface InspectionParameterStrip { parameter: string; unit?: string | null; path: string }

/** WP 7.5.3: `BoundaryZones` entry of inspection-summary.json. */
export interface InspectionBoundaryZone { Role: string; Label: string; Color: string; Names: string[] }

/** GET /api/projects/:p/preflight */
export interface PreFlightData {
  designSummary: string | null;
  inspection: {
    sheet: string | null;
    strip: string | null;
    summary: Record<string, any> | null;
    renderedUtc: string | null;
    /** Individual views that exist on disk (empty for legacy renders). */
    views: InspectionView[];
    /** Per-parameter strip images that exist on disk (empty for legacy renders). */
    parameterStrips: InspectionParameterStrip[];
  };
  designFreedom?: number;
  /** WP 7.5.4: printer of the brief (null = printer-independent) and informative notices (never blockers). */
  printer?: BriefPrinter | null;
  printerNotices?: string[];
  command: string;
}
