using System;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk;

namespace FluidForge.Projects.MyFemProject
{
    /// <summary>
    /// Project wiring for a structural-only FEM project (PicoGK solid -> Gmsh FEM mesh -> CalculiX), without any CFD
    /// stage. <c>FluidForge --new-project &lt;Name&gt; --template Fem</c> copies this folder and replaces
    /// <c>MyFemProject</c> across file names, classes, namespaces and JSON headers.
    ///
    /// <para>
    /// The FEM stage is declared as data: in <c>workflow.json</c> (the <c>Optimize</c> step's <c>Stages</c>) or in
    /// <c>simulation.json</c> (<c>Stages</c>). Without either, <see cref="CreateStages"/> falls back to a single
    /// CalculiX stage with the tested <see cref="DefaultFemPreset"/> reading <c>solvers/fem.json</c>.
    /// </para>
    /// </summary>
    public sealed class MyFemProjectProject : IProjectDefinition
    {
        /// <summary>Tested production preset of the FEM stage (numerics: mesh, element order, gates).</summary>
        public const string DefaultFemPreset = "Fem:StaticLinear:StandardFine";

        /// <summary>Stage id; CalculiX metrics appear as <c>Fem_MassKg</c>, <c>Fem_MaxVonMisesMPa</c>, ...</summary>
        public const string FemStageId = "Fem";

        /// <summary>Must match the folder name under <c>src/projects/</c> exactly.</summary>
        public string Name => "MyFemProject";

        /// <inheritdoc />
        public ProjectConfig CreateDefaults() => new ProjectConfig();

        /// <inheritdoc />
        public IGeometryKernel CreateKernel() => new PicoGkKernel();

        /// <inheritdoc />
        public IGeometryGenerator CreateGeometry(ProjectContext context)
            => new MyFemProjectGeometryGenerator(context.Project);

        /// <inheritdoc />
        public IFitnessCalculator CreateFitness(ProjectContext context)
            => new MyFemProjectFitnessCalculator(context.Project);

        /// <inheritdoc />
        public SolverStage[] CreateStages(ProjectContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.Simulation.Stages is { Count: > 0 })
                return SolverStageFactory.Default.BuildStages(context, context.Simulation.Stages);

            return SolverStageFactory.Default.BuildStages(context, new[]
            {
                new StageConfigDto
                {
                    Id = FemStageId,
                    Solver = "CalculiX",
                    Preset = DefaultFemPreset
                }
            });
        }
    }
}
