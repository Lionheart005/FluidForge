using FluidForge.Composition;
using FluidForge.Core;

namespace FluidForge.Projects.OrganicHeatSink
{
    /// <summary>
    /// Phase 7B showcase project comparing <c>StraightPlate</c> baseline fins against
    /// <c>GrowingLamellae</c> branching organic fins using the <c>Kernels.PicoGk.HeatExchanger</c>
    /// geometry kernel and OpenFOAM v2506 <c>buoyantSimpleFoam</c> convective heat transfer.
    /// Objectives (<c>Thermal_ResistanceKW</c> vs. <c>PressureDrop</c>) and constraints are declared
    /// in <c>project.json</c> and evaluated via <see cref="DeclarativeObjectiveEvaluator"/>.
    /// </summary>
    public sealed class OrganicHeatSinkProject : OpenFoamProjectDefinition
    {
        /// <inheritdoc />
        public override string Name => "OrganicHeatSink";

        /// <inheritdoc />
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
            => new OrganicHeatSinkGeometryGenerator(context.Project);

        /// <inheritdoc />
        public override IFitnessCalculator CreateFitness(ProjectContext context)
            => base.CreateFitness(context);
    }
}
