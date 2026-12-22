using System;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk;
using FluidForge.Solvers.OpenFoam;

namespace FluidForge.Composition
{
    /// <summary>
    /// Base class for OpenFOAM 3D internal/external CFD projects:
    /// wires <see cref="PicoGkKernel"/>, <see cref="OpenFoamSnappyMesher"/>, and
    /// <see cref="OpenFoamSimpleSolver"/> using <c>solvers/openfoam.json</c>.
    /// </summary>
    public abstract class OpenFoamProjectDefinition : IProjectDefinition
    {
        /// <inheritdoc />
        public abstract string Name { get; }

        /// <inheritdoc />
        public virtual ProjectConfig CreateDefaults() => new ProjectConfig();

        /// <inheritdoc />
        public virtual IGeometryKernel CreateKernel() => new PicoGkKernel();

        /// <inheritdoc />
        public abstract IGeometryGenerator CreateGeometry(ProjectContext context);

        /// <inheritdoc />
        public virtual IFitnessCalculator CreateFitness(ProjectContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            bool hasObjectives = context.Project.Objectives is { Count: > 0 };
            bool hasConstraints = context.Project.Constraints is { Count: > 0 };
            if (hasObjectives || hasConstraints)
                return new DeclarativeObjectiveEvaluator(context.Project);

            throw new InvalidOperationException(
                $"[CONFIG] Project '{Name}' defines no fitness: declare 'Objectives' (and optionally 'Constraints') in project.json "
                + "or override CreateFitness in the project definition.");
        }

        /// <inheritdoc />
        public virtual IGeometryConstraintEvaluator? CreateGeometryConstraints(ProjectContext context) => null;

        /// <summary>Allows subclasses to adjust loaded OpenFOAM options before constructing mesher and solver.</summary>
        protected virtual void ConfigureOpenFoamOptions(OpenFoamOptions options) { }

        /// <inheritdoc />
        public virtual SolverStage[] CreateStages(ProjectContext context)
        {
            if (context.Simulation.Stages is { Count: > 0 })
            {
                return SolverStageFactory.Default.BuildStages(context, context.Simulation.Stages);
            }

            var options = context.LoadSolverOptions<OpenFoamOptions>("openfoam");
            ConfigureOpenFoamOptions(options);

            return new[]
            {
                new SolverStage(new OpenFoamSnappyMesher(options), new OpenFoamSimpleSolver(options))
            };
        }
    }
}
