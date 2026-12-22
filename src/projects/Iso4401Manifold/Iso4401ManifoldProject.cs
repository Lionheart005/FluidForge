using System;
using System.Collections.Generic;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// Bionic 2-station ISO 4401-03-02-0-05 (CETOP 3 / NG6) high-pressure valve manifold, PN350, Ti6Al4V_LPBF.
    /// Level-2 workflow (workflow.json): SupplyP CFD optimization → Pareto selection → ReturnT CFD → topology-optimization
    /// prep → Voxel-SIMP (45° AM) → PicoGK reconstruction → CalculiX validation. The 90° drilled reference block runs the
    /// same pipeline without topology optimization (workflow_baseline.json, or <c>UseDrilledBaseline = 1</c>).
    /// </summary>
    public sealed class Iso4401ManifoldProject : OpenFoamProjectDefinition, IWorkflowProjectDefinition
    {
        public const string SupplyPGenerator = "SupplyP";
        public const string ReturnTGenerator = "ReturnT";
        public const string BaselineSupplyPGenerator = "BaselineSupplyP";
        public const string BaselineReturnTGenerator = "BaselineReturnT";
        public const string ReturnTEvaluator = "ReturnT";
        public const string FemValidateEvaluator = "FemValidate";
        public const string FemModalEvaluator = "FemModal";

        /// <inheritdoc />
        public override string Name => "Iso4401Manifold";

        /// <summary>
        /// Default generator (smoke test, inspection sheet, steps without GeneratorName): the SupplyP domain, or the
        /// ReturnT domain with <c>OptimizationTargets.InspectDomain = 1</c>. The workflow steps name their generator.
        /// </summary>
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
            => new Iso4401ManifoldGeometryGenerator(
                context.Project,
                Iso4401Targets.Flag(context.Project, "InspectDomain", false) ? Iso4401CfdDomain.ReturnT : Iso4401CfdDomain.SupplyP);

        /// <inheritdoc />
        public override IGeometryConstraintEvaluator? CreateGeometryConstraints(ProjectContext context)
            => new Iso4401GeometryConstraints();

        /// <summary>
        /// Objectives and constraints of the CFD optimization are declared as data in project.json
        /// (<c>Objectives</c>, <c>Constraints</c>); OpenFoamProjectDefinition does not wire the declarative evaluator itself.
        /// </summary>
        public override IFitnessCalculator CreateFitness(ProjectContext context)
            => new DeclarativeObjectiveEvaluator(context.Project);

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredGenerators => new[]
        {
            SupplyPGenerator, ReturnTGenerator, BaselineSupplyPGenerator, BaselineReturnTGenerator
        };

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredTransformers => new[]
        {
            Iso4401TopoOptPrepTransformer.BionicName,
            Iso4401TopoOptPrepTransformer.BaselineName,
            Iso4401FemRemeshTransformer.DefaultName
        };

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredEvaluators => new[] { ReturnTEvaluator, FemValidateEvaluator, FemModalEvaluator };

        /// <inheritdoc />
        public IGeometryGenerator? CreateGenerator(string name, ProjectContext context)
        {
            if (Is(name, SupplyPGenerator)) return new Iso4401ManifoldGeometryGenerator(context.Project, Iso4401CfdDomain.SupplyP);
            if (Is(name, ReturnTGenerator)) return new Iso4401ManifoldGeometryGenerator(context.Project, Iso4401CfdDomain.ReturnT);
            if (Is(name, BaselineSupplyPGenerator)) return new Iso4401ManifoldGeometryGenerator(context.Project, Iso4401CfdDomain.SupplyP, forceDrilled: true);
            if (Is(name, BaselineReturnTGenerator)) return new Iso4401ManifoldGeometryGenerator(context.Project, Iso4401CfdDomain.ReturnT, forceDrilled: true);
            return null;
        }

        /// <inheritdoc />
        public IVariantTransformer? CreateTransformer(string name, ProjectContext context)
        {
            // UseDrilledBaseline = 1 also switches the bionic prep name to the drilled block (one switch for everything).
            if (Is(name, Iso4401TopoOptPrepTransformer.BionicName))
                return new Iso4401TopoOptPrepTransformer(drilled: Iso4401Targets.UseDrilledBaseline(context.Project));
            if (Is(name, Iso4401TopoOptPrepTransformer.BaselineName))
                return new Iso4401TopoOptPrepTransformer(drilled: true);
            if (Is(name, Iso4401FemRemeshTransformer.DefaultName))
                return new Iso4401FemRemeshTransformer();
            return null;
        }

        /// <inheritdoc />
        public IFitnessCalculator? CreateEvaluator(string name, ProjectContext context)
        {
            if (Is(name, ReturnTEvaluator)) return new Iso4401ReturnTEvaluator(context.Project);
            if (Is(name, FemValidateEvaluator)) return new Iso4401FemValidateEvaluator(context.Project);
            if (Is(name, FemModalEvaluator)) return new Iso4401FemModalEvaluator(context.Project);
            return null;
        }

        private static bool Is(string name, string expected)
            => string.Equals(name?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
    }
}
