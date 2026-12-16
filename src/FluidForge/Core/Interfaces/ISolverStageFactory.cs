using System.Collections.Generic;

namespace FluidForge.Core
{
    /// <summary>
    /// Builds concrete <see cref="SolverStage"/> instances from declarative <see cref="StageConfigDto"/>
    /// definitions in <c>simulation.json</c>.
    /// </summary>
    public interface ISolverStageFactory
    {
        SolverStage[] BuildStages(ProjectContext context, IReadOnlyList<StageConfigDto> stageConfigs);
        bool CanResolve(string solverName);
        IReadOnlyCollection<string> RegisteredSolvers { get; }
    }
}
