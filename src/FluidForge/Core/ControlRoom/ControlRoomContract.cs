using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluidForge.Core.ControlRoom
{
    /// <summary>
    /// Phase 6 (6A.1): file contract of <c>src/projects/&lt;Name&gt;/.control-room/</c>.
    ///
    /// <para>
    /// The folder is written by the engineer (or the Control Room in <c>studio/</c>) and by the workspace agent (the
    /// logbook only). FluidForge reads it; it never writes the brief or the lock. Every file is optional: a project
    /// without <c>.control-room/</c> behaves exactly as before Phase 6 (<see cref="SpecChangePolicies.Autonomous"/>,
    /// no baseline run, reference specification = the first recorded version).
    /// </para>
    /// </summary>
    public static class ControlRoomPaths
    {
        /// <summary>Folder name inside the project directory.</summary>
        public const string DirectoryName = ".control-room";

        public const string BriefFileName = "project_brief.json";
        public const string LockFileName = "constraints_lock.json";
        public const string AgentBriefFileName = "AGENT_BRIEF.md";
        public const string ApprovalsFileName = "approvals.json";
        public const string LogbookDirectoryName = "logbook";
        public const string LogbookStatusFileName = "status.md";
        public const string LogbookEntriesFileName = "entries.jsonl";
        public const string LogbookMediaDirectoryName = "media";

        /// <summary>Agent-authored design summary, next to the project's sources (not inside <c>.control-room/</c>).</summary>
        public const string DesignSummaryFileName = "design_summary.md";

        public static string DirectoryFor(string projectDirectory) => Path.Combine(projectDirectory, DirectoryName);
        public static string BriefPath(string projectDirectory) => Path.Combine(DirectoryFor(projectDirectory), BriefFileName);
        public static string LockPath(string projectDirectory) => Path.Combine(DirectoryFor(projectDirectory), LockFileName);
        public static string ApprovalsPath(string projectDirectory) => Path.Combine(DirectoryFor(projectDirectory), ApprovalsFileName);
        public static string LogbookDirectory(string projectDirectory) => Path.Combine(DirectoryFor(projectDirectory), LogbookDirectoryName);
    }

    /// <summary>Values of <c>SpecChangePolicy</c> (plan §2a.3).</summary>
    public static class SpecChangePolicies
    {
        /// <summary>Changes take effect immediately; change cards and flags are created; nothing blocks (default).</summary>
        public const string Autonomous = "Autonomous";

        /// <summary>The runner pauses before the next evaluation when the specification in effect is not approved.</summary>
        public const string ApprovalRequired = "ApprovalRequired";

        public static bool IsApprovalRequired(string? policy)
            => string.Equals((policy ?? string.Empty).Trim(), ApprovalRequired, StringComparison.OrdinalIgnoreCase);

        public static bool IsValid(string? policy)
            => string.IsNullOrWhiteSpace(policy)
               || string.Equals(policy.Trim(), Autonomous, StringComparison.OrdinalIgnoreCase)
               || IsApprovalRequired(policy);
    }

    /// <summary>Values of <see cref="BaselineSpec.Mode"/> (plan §2a.5).</summary>
    public static class BaselineModes
    {
        /// <summary>No baseline evaluation (pre-Phase-6 behavior). Outcome classification is then <c>NotClassified</c>.</summary>
        public const string None = "None";

        /// <summary>Evaluate the nominal parameter set (<c>BaseParameters</c> of <c>project.json</c>) as run 0.</summary>
        public const string Nominal = "Nominal";

        /// <summary>Evaluate <see cref="BaselineSpec.Parameters"/> (reference design from the brief) as run 0.</summary>
        public const string Parameters = "Parameters";
    }

    /// <summary>Declared objective (plain data, no code).</summary>
    public sealed class BriefObjective
    {
        /// <summary>Objective name as reported in <c>results.csv</c> (<c>Obj_&lt;Name&gt;</c>).</summary>
        public string Name { get; set; } = "";

        /// <summary>Optional metric key in the evaluation record (e.g. <c>CfdForward_PressureDrop</c>).</summary>
        public string? Metric { get; set; }

        /// <summary><c>Minimize</c> or <c>Maximize</c>.</summary>
        public string Direction { get; set; } = "Minimize";

        public float Weight { get; set; } = 1.0f;

        /// <summary>Display unit (mm, MPa, Pa, N, K, kg ...).</summary>
        public string? Unit { get; set; }
    }

    /// <summary>Declared hard constraint / acceptance limit.</summary>
    public sealed class BriefConstraint
    {
        /// <summary>Constraint name as reported in <c>results.csv</c> (<c>Con_&lt;Name&gt;_Margin</c>).</summary>
        public string Name { get; set; } = "";

        public string? Metric { get; set; }

        /// <summary><c>AtMost</c> (value &lt;= limit) or <c>AtLeast</c> (value &gt;= limit).</summary>
        public string Kind { get; set; } = "AtMost";

        public float Limit { get; set; }

        public string? Unit { get; set; }
    }

    /// <summary>Preset deviation the engineer explicitly allowed in the brief (approved override).</summary>
    public sealed class AllowedDeviation
    {
        /// <summary>Config section, e.g. <c>simulation.json</c> or <c>solvers/openfoam.json</c>.</summary>
        public string Section { get; set; } = "";

        /// <summary>Dotted key path, e.g. <c>MaxIterations</c> or <c>Mesh.MinLayerCoverage</c>.</summary>
        public string Key { get; set; } = "";

        /// <summary>Optional approved value (as JSON text). <c>null</c> approves any value.</summary>
        public string? Value { get; set; }

        public string Reason { get; set; } = "";
    }

    /// <summary>Tested presets selected in the brief.</summary>
    public sealed class BriefPresets
    {
        /// <summary>CFD / simulation preset, e.g. <c>Internal3D:Turbulent:StandardFine</c>.</summary>
        public string? Simulation { get; set; }

        /// <summary>FEM preset, e.g. <c>Fem:Structural:StandardFine</c> (former name <c>Fem:StaticLinear:StandardFine</c> still accepted).</summary>
        public string? Fem { get; set; }

        /// <summary>Material preset, e.g. <c>AlSi10Mg</c>.</summary>
        public string? Material { get; set; }

        /// <summary>Optimizer backend, e.g. <c>Bayes</c>, <c>BoTorch</c>, <c>Idw</c>.</summary>
        public string? Optimizer { get; set; }
    }

    /// <summary>Compute budget of the brief.</summary>
    public sealed class BriefBudget
    {
        public int MaxIterations { get; set; }
        public int VariantsPerIteration { get; set; }

        /// <summary>Free text: <c>local</c> or a server name from <c>scripts/sim.ps1</c>.</summary>
        public string? ServerTarget { get; set; }

        /// <summary>
        /// WP 7.5.5: total wall time available for the whole optimization in hours (cumulative across <c>--resume</c>).
        /// The agent splits it across stages, iterations and solver <c>TimeoutSeconds</c>; FluidForge stops hard and
        /// resumably when it is exceeded. <c>null</c> = unlimited. <c>simulation.json</c> <c>MaxWallTimeHours</c> wins when set.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? MaxWallTimeHours { get; set; }

        /// <summary>WP 7.5.5: RAM ceiling in GB for the FluidForge process tree (host + solver children). <c>null</c> = unlimited.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? MaxRamGb { get; set; }

        /// <summary>WP 7.5.5: disk ceiling in GB for the project's results directory. <c>null</c> = unlimited.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? MaxDiskUsageGb { get; set; }
    }

    /// <summary>Baseline (run 0) of the brief.</summary>
    public sealed class BaselineSpec
    {
        /// <summary><see cref="BaselineModes"/>: <c>None</c>, <c>Nominal</c> or <c>Parameters</c>.</summary>
        public string Mode { get; set; } = BaselineModes.Nominal;

        /// <summary>Reference design parameters (mode <c>Parameters</c>); missing keys fall back to <c>BaseParameters</c>.</summary>
        public Dictionary<string, float> Parameters { get; set; } = new();

        public string? Description { get; set; }

        /// <summary>
        /// Optional engineer-chosen minimum relative improvement (e.g. <c>0.03</c> = 3 %) below which a gain over the
        /// baseline is not called significant, in addition to the solver-reported and documented uncertainties.
        /// </summary>
        public float? MinSignificantImprovement { get; set; }
    }

    /// <summary>
    /// <c>.control-room/project_brief.json</c>: the structured problem statement written by the engineer.
    /// </summary>
    public sealed class ProjectBrief
    {
        public int SchemaVersion { get; set; } = 1;
        public string ProjectName { get; set; } = "";

        /// <summary>Plain-language engineering problem (goals, interfaces, keep-outs, manufacturing method).</summary>
        public string ProblemStatement { get; set; } = "";
        public string? Interfaces { get; set; }
        public string? KeepOuts { get; set; }
        public string? ManufacturingMethod { get; set; }

        /// <summary>Workflow intent, e.g. <c>InternalCfd</c>, <c>External3D</c>, <c>Vascular3D</c>, <c>StructuralFem</c>, <c>CoupledCfdFem</c>, <c>CfdSolidSimpFem</c>, <c>Planar2D</c>.</summary>
        public string PhysicsIntent { get; set; } = "";

        public BriefPresets Presets { get; set; } = new();
        public List<AllowedDeviation> AllowedDeviations { get; set; } = new();
        public List<BriefObjective> Objectives { get; set; } = new();
        public List<BriefConstraint> Constraints { get; set; } = new();
        public BriefBudget Budget { get; set; } = new();
        public BaselineSpec Baseline { get; set; } = new();

        /// <summary><see cref="SpecChangePolicies"/>: <c>Autonomous</c> (default) or <c>ApprovalRequired</c>.</summary>
        public string SpecChangePolicy { get; set; } = SpecChangePolicies.Autonomous;

        public string? Notes { get; set; }
        public string? UpdatedUtc { get; set; }

        /// <summary>
        /// Design freedom level <c>1..5</c> handed to the agent (WP 7.5.2): 1 = sizing only, 2 = parametric shaping,
        /// 3 = multi-concept parametric, 4 = open exploration (default; broad topology-free space with robust watertight
        /// bounds), 5 = wild exploration (radical space where many failing/non-watertight variants are acceptable and
        /// filtered by deterministic gates). <c>null</c> (older briefs) means the default <c>4</c>. Guidance for the
        /// agent only: deliberately not part of <see cref="ConstraintsLock"/>.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? DesignFreedom { get; set; }

        /// <summary>
        /// Documents, images and drawings attached to the brief (SI-7). Files live in
        /// <c>.control-room/attachments/</c>, are never committed to git and are not copied to the server.
        /// </summary>
        public List<BriefAttachment> Attachments { get; set; } = new();

        /// <summary>
        /// WP 7.5.4: optional printer settings for a part that is meant to be printed on a concrete machine. <c>null</c>
        /// (the default, and every older brief) means printer-independent. Values are copied from a preset when one is
        /// chosen, so later preset changes never alter an existing project. Agent guidance only: deliberately not part
        /// of <see cref="ConstraintsLock"/>. Voxel resolutions are not part of it (the agent chooses them).
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BriefPrinter? Printer { get; set; }
    }

    /// <summary>Printing processes of <see cref="BriefPrinter.Process"/>.</summary>
    public static class PrinterProcesses
    {
        public const string Fdm = "FDM";
        public const string MetalLpbf = "MetalLPBF";
    }

    /// <summary>
    /// WP 7.5.4: optional printer section of the brief. Every field is optional; the agent writes process, line width,
    /// minimum thickness and build direction into the topology step of <c>workflow.json</c>. The build volume is
    /// information only (Pre-Flight notice), never a hard limit.
    /// </summary>
    public sealed class BriefPrinter
    {
        /// <summary>Name of the catalog or own preset the values were copied from (information only).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PresetName { get; set; }

        /// <summary><see cref="PrinterProcesses"/>: <c>FDM</c> or <c>MetalLPBF</c>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Process { get; set; }

        /// <summary>Nozzle diameter in mm (FDM).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? NozzleDiameterMm { get; set; }

        /// <summary>Extrusion line width (FDM) or track width (LPBF) in mm; determines the minimum member size.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? LineWidthMm { get; set; }

        /// <summary>Optional override of the derived minimum thickness in mm.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? MinThicknessMm { get; set; }

        /// <summary>Print bed / build volume in mm (information for the agent and a Pre-Flight notice, never a limit).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BriefDimensionsMm? BuildVolumeMm { get; set; }

        /// <summary>Build direction, e.g. <c>+Z</c> (default), <c>-Z</c>, <c>+X</c>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BuildDirection { get; set; }
    }

    /// <summary>Box dimensions in mm.</summary>
    public sealed class BriefDimensionsMm
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }

    /// <summary>Kinds of <see cref="BriefAttachment"/>.</summary>
    public static class AttachmentKinds
    {
        public const string Requirements = "Requirements";
        public const string Drawing = "Drawing";
        public const string Image = "Image";
        public const string ReferenceGeometry = "ReferenceGeometry";
        public const string Other = "Other";
    }

    /// <summary>A file attached to the brief (<c>.control-room/attachments/&lt;File&gt;</c>).</summary>
    public sealed class BriefAttachment
    {
        /// <summary>File name inside <c>.control-room/attachments/</c> (sanitized by the Control Room).</summary>
        public string File { get; set; } = "";

        /// <summary>SHA-256 (hex) of the file content when it was attached; used to detect later changes.</summary>
        public string Sha256 { get; set; } = "";

        public long SizeBytes { get; set; }

        /// <summary><see cref="AttachmentKinds"/>: Requirements, Drawing, Image, ReferenceGeometry or Other.</summary>
        public string Kind { get; set; } = AttachmentKinds.Other;

        /// <summary>Short description by the engineer (what the agent should take from it).</summary>
        public string? Description { get; set; }

        /// <summary>True: the document states requirements the design must meet; false: background information.</summary>
        public bool Binding { get; set; }

        public string? AddedUtc { get; set; }
    }

    /// <summary>
    /// <c>.control-room/constraints_lock.json</c>: the reference specification at sign-off. Baseline for change
    /// detection (plan §2a), <b>not</b> a write lock. Written by <c>studio/</c>; read by FluidForge.
    /// </summary>
    public sealed class ConstraintsLock
    {
        public int SchemaVersion { get; set; } = 1;
        public string Project { get; set; } = "";
        public string SignedOffUtc { get; set; } = "";
        public string? SignedOffBy { get; set; }
        public string SpecChangePolicy { get; set; } = SpecChangePolicies.Autonomous;
        public BaselineSpec Baseline { get; set; } = new();
        public BriefPresets Presets { get; set; } = new();
        public List<AllowedDeviation> AllowedDeviations { get; set; } = new();
        public List<BriefObjective> Objectives { get; set; } = new();
        public List<BriefConstraint> Constraints { get; set; } = new();

        /// <summary>SHA-256 (hex) of <c>project_brief.json</c> as signed off (computed by <c>studio/</c>).</summary>
        public string? BriefSha256 { get; set; }

        /// <summary>SHA-256 (hex) of this lock's canonical content without this field (computed by <c>studio/</c>).</summary>
        public string? LockSha256 { get; set; }

        /// <summary>
        /// Git commit (full SHA) at sign-off. The Control Room independently lists every committed change outside
        /// <c>src/projects/&lt;Name&gt;/</c> since this commit (Core Integrity), in addition to uncommitted changes.
        /// </summary>
        public string? CoreBaselineCommit { get; set; }

        /// <summary>Attachments with their hashes at sign-off (SI-7): added, removed or changed files are reported.</summary>
        public List<BriefAttachment> Attachments { get; set; } = new();
    }

    /// <summary>One human decision on a specification version (<c>.control-room/approvals.json</c>).</summary>
    public sealed class SpecApproval
    {
        /// <summary>Spec fingerprint (<c>sha256:...</c>) the decision refers to.</summary>
        public string Fingerprint { get; set; } = "";

        /// <summary>Spec version label at decision time (<c>v3</c>), informational.</summary>
        public string? SpecVersion { get; set; }

        /// <summary><c>Approve</c>, <c>Reject</c> or <c>Acknowledge</c> (approve + make it the new reference).</summary>
        public string Decision { get; set; } = "Approve";

        public string TimestampUtc { get; set; } = "";
        public string? By { get; set; }
        public string? Note { get; set; }
    }

    /// <summary><c>.control-room/approvals.json</c>: append-only list of human decisions, written by <c>studio/</c>.</summary>
    public sealed class ApprovalsFile
    {
        public int SchemaVersion { get; set; } = 1;
        public List<SpecApproval> Decisions { get; set; } = new();
    }

    /// <summary>Decision labels of <see cref="SpecApproval.Decision"/>.</summary>
    public static class ApprovalDecisions
    {
        public const string Approve = "Approve";
        public const string Reject = "Reject";
        public const string Acknowledge = "Acknowledge";
    }

    /// <summary>Tolerant reader for the <c>.control-room/</c> files (comments and trailing commas allowed).</summary>
    public static class ControlRoomFiles
    {
        internal static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };

        internal static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static ProjectBrief? TryReadBrief(string? projectDirectory)
            => TryRead<ProjectBrief>(projectDirectory == null ? null : ControlRoomPaths.BriefPath(projectDirectory));

        public static ConstraintsLock? TryReadLock(string? projectDirectory)
            => TryRead<ConstraintsLock>(projectDirectory == null ? null : ControlRoomPaths.LockPath(projectDirectory));

        public static ApprovalsFile ReadApprovals(string? projectDirectory)
            => TryRead<ApprovalsFile>(projectDirectory == null ? null : ControlRoomPaths.ApprovalsPath(projectDirectory)) ?? new ApprovalsFile();

        /// <summary>Reads a JSON file; returns <c>null</c> when it is absent. A malformed file is a user error.</summary>
        public static T? TryRead<T>(string? path) where T : class
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), ReadOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"[CONTROL-ROOM] {JsonConfigLoader.Label(path)} is not valid JSON: {ex.Message}");
            }
        }

        public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, WriteOptions);
    }
}
