using System;
using System.Collections.Generic;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;

namespace FluidForge.Projects.WindTower
{
    /// <summary>
    /// Scenario B reference project: multi-physics cantilevered aerodynamic mast supporting both
    /// Level-1 coupled single-loop (<c>FemStatic [Gate] -> CfdWind</c>) and
    /// Level-2 two-loop FEM-first -> CFD-second workflows (<c>fem_opt -> select_top -> cfd_eval</c>).
    /// Pure C# geometry via <see cref="DirectGeometryKernel"/> (zero PicoGK dependency).
    /// </summary>
    public sealed class WindTowerProject : IWorkflowProjectDefinition
    {
        public string Name => "WindTower";

        public IGeometryKernel CreateKernel() => new DirectGeometryKernel();

        public IGeometryGenerator CreateGeometry(ProjectContext context)
            => new WindTowerGeometryGenerator(context.Project);

        public IFitnessCalculator CreateFitness(ProjectContext context)
        {
            bool hasCfdStage = context.Simulation.Stages != null
                && context.Simulation.Stages.Exists(s =>
                    string.Equals(s.Id, "CfdWind", StringComparison.OrdinalIgnoreCase));
            return new WindTowerEvaluator(context.Project, requireCfd: hasCfdStage);
        }

        public SolverStage[] CreateStages(ProjectContext context)
        {
            if (context.Simulation.Stages == null || context.Simulation.Stages.Count == 0)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} WindTower requires 'Stages' in simulation.json.");
            }

            return SolverStageFactory.Default.BuildStages(context, context.Simulation.Stages);
        }

        public IReadOnlyCollection<string> RegisteredEvaluators => new[] { "FemOnly", "MultiPhysics" };

        public IFitnessCalculator? CreateEvaluator(string name, ProjectContext context)
        {
            if (string.Equals(name, "FemOnly", StringComparison.OrdinalIgnoreCase))
                return new WindTowerEvaluator(context.Project, requireCfd: false);
            if (string.Equals(name, "MultiPhysics", StringComparison.OrdinalIgnoreCase))
                return new WindTowerEvaluator(context.Project, requireCfd: true);
            return null;
        }
    }
}
