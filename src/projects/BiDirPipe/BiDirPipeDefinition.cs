using FluidForge.Composition;
using FluidForge.Core;

namespace FluidForge.Projects.BiDirPipe
{
    /// <summary>
    /// Lightweight bidirectional internal-flow reference project demonstrating
    /// Level-1 multi-stage OpenFOAM evaluation (<c>CfdForward</c> + <c>CfdReverse</c>)
    /// and a Level-2 workflow (<c>Optimize</c> -> <c>Select</c>).
    /// </summary>
    public sealed class BiDirPipeDefinition : OpenFoamProjectDefinition
    {
        /// <inheritdoc />
        public override string Name => "BiDirPipe";

        /// <inheritdoc />
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
            => new BiDirPipeGeometry(context.Project);

        /// <inheritdoc />
        public override IFitnessCalculator CreateFitness(ProjectContext context)
            => new BiDirPipeFitness(context.Project);
    }
}
