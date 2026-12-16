using System;
using System.Collections.Generic;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;

namespace FluidForge.Projects.TwoTierRing
{
    /// <summary>
    /// Project wiring for a vascular (organic branched channel) OpenFOAM internal-flow project built on
    /// <c>FluidForge.Kernels.Vascular</c>, extended with Level-2 Scenario A multi-physics workflow hooks
    /// (<c>TwoTierRingTopoOptPrep</c> transformer and <c>FemValidate</c> evaluator).
    /// </summary>
    public sealed class TwoTierRingProject : OpenFoamProjectDefinition, IWorkflowProjectDefinition
    {
        /// <inheritdoc />
        public override string Name => "TwoTierRing";

        /// <inheritdoc />
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
            => new TwoTierRingGeometryGenerator(context.Project);

        /// <inheritdoc />
        public override IGeometryConstraintEvaluator? CreateGeometryConstraints(ProjectContext context)
            => new TwoTierRingGeometryConstraints();

        /// <inheritdoc />
        public override IFitnessCalculator CreateFitness(ProjectContext context)
            => new TwoTierRingFitnessCalculator(context.Project);

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredTransformers => new[] { TwoTierRingTopoOptPrepTransformer.DefaultName };

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredEvaluators => new[] { "FemValidate" };

        /// <inheritdoc />
        public IVariantTransformer? CreateTransformer(string name, ProjectContext context)
        {
            if (string.Equals(name, TwoTierRingTopoOptPrepTransformer.DefaultName, StringComparison.OrdinalIgnoreCase))
                return new TwoTierRingTopoOptPrepTransformer();
            return null;
        }

        /// <inheritdoc />
        public IFitnessCalculator? CreateEvaluator(string name, ProjectContext context)
        {
            if (string.Equals(name, "FemValidate", StringComparison.OrdinalIgnoreCase))
                return new TwoTierRingFemValidateEvaluator(context.Project);
            return null;
        }
    }
}
