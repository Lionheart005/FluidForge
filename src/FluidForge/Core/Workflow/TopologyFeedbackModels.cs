using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// WP 7.5-FEM.2B: a local reinforcement sphere in <b>world coordinates (mm)</b>. The topology backend fixes every free
    /// design voxel whose centre lies within <see cref="RadiusMm"/> of the centre to solid (never FluidVoid / KeepOut).
    /// Never voxel indices: the grid belongs to the backend, the feedback loop only knows the CalculiX world position.
    /// </summary>
    public sealed record TopologyReinforcementRegion(double XMm, double YMm, double ZMm, double RadiusMm);

    /// <summary>
    /// WP 7.5-FEM.2B: optional feedback data for one topology run (<see cref="TopologyOptimizationRequest.Feedback"/>),
    /// produced by <see cref="TopologyFeedbackOrchestrator"/> from the CalculiX result of the previous cycle.
    /// </summary>
    public sealed record TopologyFeedback
    {
        /// <summary>Scale of every compliance limit (below 1 tightens, above 1 relaxes).</summary>
        public double ComplianceLimitScale { get; init; } = 1.0;

        /// <summary>Scale of every displacement limit (calibrated by the grower / CalculiX model-error ratio).</summary>
        public double DisplacementLimitScale { get; init; } = 1.0;

        /// <summary>Local reinforcement spheres (world mm), accumulated over the cycles of one form.</summary>
        public IReadOnlyList<TopologyReinforcementRegion> ReinforcementRegions { get; init; } = Array.Empty<TopologyReinforcementRegion>();

        /// <summary>Density field (<c>field.topopt.field</c>) whose design variables x seed a warm start; null = cold start.</summary>
        public string? WarmStartFieldPath { get; init; }

        /// <summary>Density field of a discarded form whose printed density repels the new form (μ = 3); null = none.</summary>
        public string? RepulsionFieldPath { get; init; }

        /// <summary>β at which a warm start re-enters the continuation (p stays at its final value).</summary>
        public double WarmStartBeta { get; init; } = 2.0;

        /// <summary>Correction cycle of the form (0 = first growth).</summary>
        public int CycleIndex { get; init; }

        /// <summary>Form index (0 = primary form, 1 = repulsion form).</summary>
        public int FormIndex { get; init; }
    }

    /// <summary>
    /// WP 7.5-FEM.2B: configuration of the CalculiX → grower feedback loop, set on the CalculiX <c>Evaluate</c> step as
    /// <see cref="WorkflowStepConfig.FeedbackLoop"/>. The loop re-runs the topology step (and the reconstruction step) with
    /// adjusted limits until CalculiX confirms the requirements, within a fixed correction budget per form.
    /// </summary>
    public sealed class TopologyFeedbackConfig
    {
        /// <summary>Turns the loop on. Off (default): the Evaluate step checks each candidate once, as before.</summary>
        public bool Enabled { get; set; }

        /// <summary>Id of the <c>TopologyOptimize</c> step to re-run; null = the nearest one upstream of this step.</summary>
        public string? TopologyStepId { get; set; }

        /// <summary>Id of the reconstruction <c>Transform</c> step (e.g. <c>PicoGkSimpReconstruct</c>); null = the one between the two steps.</summary>
        public string? ReconstructStepId { get; set; }

        /// <summary>Required safety factor S_req against min(Fem_MinSafetyFactor, Fem_MinInterlayerSafetyFactor).</summary>
        public double RequiredSafetyFactor { get; set; } = 1.5;

        /// <summary>Allowed displacement u_req in mm (checked against Fem_MaxDisplacementMm); null = no displacement requirement.</summary>
        public double? AllowedDisplacementMm { get; set; }

        /// <summary>Corrections per form (default 3).</summary>
        public int MaxCorrections { get; set; } = 3;

        /// <summary>Clearly different forms grown with repulsion (μ = 3) after the primary form failed (default 1).</summary>
        public int MaxRepulsionForms { get; set; } = 1;

        /// <summary>A feasible design with S_meas above this multiple of S_req counts as oversized and is relaxed (default 1.5).</summary>
        public double OversizedSafetyFactorMultiplier { get; set; } = 1.5;

        /// <summary>Peak / P99 von Mises ratio from which a strength deficit counts as a local hot spot (default 1.5).</summary>
        public double HotSpotConcentrationRatio { get; set; } = 1.5;

        /// <summary>Radius of a reinforcement sphere in mm; null = the minimum member size d_min of the grower (<c>TopoOpt_MinMemberSizeMm</c>).</summary>
        public double? ReinforcementRadiusMm { get; set; }

        /// <summary>Wall-time budget of the loop per candidate in seconds; null = only <c>MaxWallTimeHours</c> applies.</summary>
        public double? TimeoutSeconds { get; set; }
    }

    /// <summary>Diagnosis of one CalculiX check in the feedback loop (plan §WP 7.5-FEM.2B).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TopologyFeedbackDiagnosis
    {
        /// <summary>All requirements met, not oversized.</summary>
        Feasible,

        /// <summary>Numerical peak at a sharp corner (Fem_StressSingularityDetected): reported, never chased.</summary>
        StressSingularity,

        /// <summary>Strength deficit concentrated at one world position.</summary>
        LocalHotSpot,

        /// <summary>Strength or displacement deficit of the whole design.</summary>
        TooWeak,

        /// <summary>Feasible with a large safety margin: material can be saved.</summary>
        Oversized,

        /// <summary>The minimum member size decides the shape (TopoOpt_MinimumThicknessGoverns): no further relaxation.</summary>
        MinimumThicknessGoverns,

        /// <summary>The grower, the reconstruction or CalculiX failed for this cycle.</summary>
        EvaluationFailed
    }

    /// <summary>Reaction of the loop to a diagnosis.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TopologyFeedbackAction
    {
        /// <summary>Stop: the design is accepted (or no further improvement is possible).</summary>
        Accept,

        /// <summary>Tighten the limits and continue from the last x.</summary>
        TightenLimits,

        /// <summary>Fix the voxels around the hot spot to solid and continue from the last x.</summary>
        Reinforce,

        /// <summary>Relax the limits to save material and continue from the last x.</summary>
        RelaxLimits,

        /// <summary>Report only (singularity): no change of the grower input.</summary>
        ReportOnly,

        /// <summary>The correction budget of the form is used up: discard it and grow a repulsion form.</summary>
        DiscardForm,

        /// <summary>Stop: budget or time used up.</summary>
        Stop
    }

    /// <summary>Journal entry of one feedback cycle (one grow → reconstruct → CalculiX → diagnose).</summary>
    public sealed class TopologyFeedbackCycleRecord
    {
        public int FormIndex { get; set; }
        public int CycleIndex { get; set; }
        public TopologyFeedbackDiagnosis Diagnosis { get; set; }
        public TopologyFeedbackAction Action { get; set; }

        /// <summary>Limit scales the grower used in this cycle.</summary>
        public double ComplianceLimitScale { get; set; } = 1.0;
        public double DisplacementLimitScale { get; set; } = 1.0;
        public int ReinforcementCount { get; set; }

        /// <summary>Material of the grown design (TopoOpt_MaterialPercent, % of the free design space).</summary>
        public double? MaterialPercent { get; set; }

        /// <summary>S_meas = min(Fem_MinSafetyFactor, Fem_MinInterlayerSafetyFactor).</summary>
        public double? MinSafetyFactor { get; set; }
        public double? MaxDisplacementMm { get; set; }
        public bool SingularityDetected { get; set; }

        /// <summary>Fem_MeshConverged of the double-mesh check; null on single-mesh loop evaluations.</summary>
        public bool? MeshConverged { get; set; }

        /// <summary>True when this cycle ran the full h vs. h/1.5 check.</summary>
        public bool FullConvergenceCheck { get; set; }
        public bool Feasible { get; set; }

        /// <summary>World position of the hot spot / singularity (mm) when known.</summary>
        public double[]? PeakStressLocationMm { get; set; }

        /// <summary>Human-readable explanation of the diagnosis and the action.</summary>
        public string Message { get; set; } = "";

        /// <summary>Wall time of the cycle (informational; excluded from determinism comparisons).</summary>
        public double ElapsedSeconds { get; set; }
    }

    /// <summary>Result of the feedback loop for one candidate (written as <c>topology_feedback_journal.json</c>).</summary>
    public sealed class TopologyFeedbackResult
    {
        /// <summary>Status text when no form meets the requirements.</summary>
        public const string NotFeasibleStatus = "not feasible in this design space";

        public string CandidateId { get; set; } = "";

        /// <summary><c>feasible</c>, <c>not feasible in this design space</c>, or <c>stopped (...)</c> with the best verified design.</summary>
        public string Status { get; set; } = "";
        public bool Feasible { get; set; }

        /// <summary>Requirement that blocks feasibility (e.g. <c>MinSafetyFactor</c>, <c>MaxDisplacementMm</c>); null when feasible.</summary>
        public string? BlockingRequirement { get; set; }
        public int Cycles { get; set; }
        public int FormsTried { get; set; }
        public double? BestMaterialPercent { get; set; }
        public int? BestFormIndex { get; set; }
        public int? BestCycleIndex { get; set; }
        public double RequiredSafetyFactor { get; set; }
        public double? AllowedDisplacementMm { get; set; }
        public List<TopologyFeedbackCycleRecord> Journal { get; set; } = new();

        /// <summary>The best verified design (null only when no cycle produced an evaluated design).</summary>
        [JsonIgnore]
        public CandidateRecord? BestCandidate { get; set; }
    }
}
