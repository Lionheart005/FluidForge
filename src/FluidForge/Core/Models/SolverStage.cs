namespace FluidForge.Core
{
    /// <summary>
    /// One stage of the simulation chain: a solver paired with the mesher that generates its mesh.
    ///
    /// Different solvers require different meshes (CFD: fluid domain around the model;
    /// FEM: solid mesh of the model itself). Stages that share the same mesher instance
    /// mesh only once.
    /// </summary>
    public record SolverStage(IMeshGenerator Mesher, ISimulationSolver Solver)
    {
        /// <summary>Optional unique stage identifier (empty for legacy single-stage pipelines).</summary>
        public string Id { get; init; } = "";

        /// <summary>
        /// Optional explicit metric prefix override. When <c>null</c>, defaults to <c>""</c> for
        /// unnamed stages or <c>$"{Id}_"</c> for named stages. Set to <c>""</c> to explicitly disable prefixing.
        /// </summary>
        public string? ExplicitMetricPrefix { get; init; } = null;

        /// <summary>Effective prefix prepended to passive metrics emitted by this stage.</summary>
        public string MetricPrefix => ExplicitMetricPrefix ?? (string.IsNullOrEmpty(Id) ? "" : $"{Id}_");

        /// <summary>Optional ID of an earlier stage whose mesh is reused instead of re-meshing.</summary>
        public string? ReuseMeshFromStageId { get; init; } = null;

        /// <summary>Optional multiplier applied to the effective mesh refinement factor for this stage.</summary>
        public float? RefinementFactorMultiplier { get; init; } = null;

        /// <summary>Optional absolute mesh refinement factor override for this stage.</summary>
        public float? RefinementFactorOverride { get; init; } = null;

        /// <summary>Inherit the calibrated refinement factor across solver families (see <see cref="StageConfigDto.InheritCalibration"/>).</summary>
        public bool InheritCalibration { get; init; } = false;

        /// <summary>Optional maximum solver iteration cap override for this stage.</summary>
        public int? MaxSolverIterationsOverride { get; init; } = null;

        /// <summary>Artifact key selecting the input geometry for this stage.</summary>
        public string InputGeometryArtifactKey { get; init; } = OutputConventions.PrimaryGeometryArtifactKey;

        /// <summary>Optional artifact key referencing an upstream field handoff (e.g., <c>field.pressure</c>).</summary>
        public string? InputFieldArtifactKey { get; init; } = null;

        /// <summary>Optional fail-fast gate configuration evaluated after this stage completes.</summary>
        public StageGateConfig? Gate { get; init; } = null;

        /// <summary>Marks this stage as the target for automated mesh calibration in multi-stage pipelines.</summary>
        public bool Calibrate { get; init; } = false;
    }
}
