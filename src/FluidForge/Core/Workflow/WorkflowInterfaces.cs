using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Execution context passed to <see cref="IVariantTransformer.Transform"/>.
    /// </summary>
    public sealed record TransformContext(
        ProjectContext ProjectContext,
        WorkflowStepConfig Step,
        string StepWorkingDirectory,
        JsonObject? Options = null);

    /// <summary>
    /// Transforms a single <see cref="CandidateRecord"/> (e.g., generating a solid shell from a fluid void,
    /// exporting manufacturing geometry, or preparing FEA boundary surfaces).
    /// </summary>
    public interface IVariantTransformer
    {
        /// <summary>Unique transformer name referenced by <see cref="WorkflowStepConfig.Transformer"/>.</summary>
        string Name { get; }

        /// <summary>Optional artifact keys required on the incoming candidate.</summary>
        IReadOnlyCollection<string> RequiredInputArtifacts => Array.Empty<string>();

        /// <summary>Optional artifact keys produced on the outgoing candidate.</summary>
        IReadOnlyCollection<string> ProducedArtifacts => Array.Empty<string>();

        /// <summary>Transforms <paramref name="input"/> and returns the updated candidate record.</summary>
        CandidateRecord Transform(CandidateRecord input, TransformContext context);
    }

    /// <summary>
    /// Input request passed to <see cref="ITopologyOptimizer.Optimize"/>. <paramref name="Feedback"/> (WP 7.5-FEM.2B) carries
    /// the CalculiX feedback of <see cref="TopologyFeedbackOrchestrator"/>: limit scales, reinforcement spheres (world mm),
    /// warm-start and repulsion density fields; <c>null</c> = a plain first growth.
    /// </summary>
    public sealed record TopologyOptimizationRequest(
        CandidateRecord Candidate,
        WorkflowStepConfig Step,
        string StepWorkingDirectory,
        ProjectContext ProjectContext,
        TopologyFeedback? Feedback = null);

    /// <summary>
    /// Pure-Core interface for structural/thermal topology optimization backends.
    /// </summary>
    public interface ITopologyOptimizer
    {
        /// <summary>Backend identifier referenced by <see cref="WorkflowStepConfig.Backend"/>.</summary>
        string BackendName { get; }

        /// <summary>Optional artifact keys required on the incoming candidate.</summary>
        IReadOnlyCollection<string> RequiredInputArtifacts => Array.Empty<string>();

        /// <summary>Artifact keys produced by this backend.</summary>
        IReadOnlyCollection<string> ProducedArtifacts => new[] { VoxelDensityField.ArtifactKey, "field.topopt.density", PrintSheet.ArtifactKey };

        /// <summary>Runs topology optimization for a single candidate and returns the updated candidate record.</summary>
        CandidateRecord Optimize(TopologyOptimizationRequest request);
    }

    /// <summary>
    /// Optional extension of <see cref="IProjectDefinition"/> for projects that supply named
    /// transformers, evaluators, or geometry generators to Level-2 workflows.
    /// </summary>
    public interface IWorkflowProjectDefinition : IProjectDefinition
    {
        IVariantTransformer? CreateTransformer(string name, ProjectContext context) => null;
        IFitnessCalculator? CreateEvaluator(string name, ProjectContext context) => null;
        IGeometryGenerator? CreateGenerator(string name, ProjectContext context) => null;

        IReadOnlyCollection<string> RegisteredTransformers => Array.Empty<string>();
        IReadOnlyCollection<string> RegisteredEvaluators => Array.Empty<string>();
        IReadOnlyCollection<string> RegisteredGenerators => Array.Empty<string>();
    }

    /// <summary>
    /// Registry of named <see cref="IVariantTransformer"/> implementations.
    /// </summary>
    public interface IVariantTransformerRegistry
    {
        bool CanResolve(string name);
        IVariantTransformer? Resolve(string name, ProjectContext context);
        IReadOnlyCollection<string> RegisteredNames { get; }
    }

    /// <summary>
    /// Default in-memory implementation of <see cref="IVariantTransformerRegistry"/>.
    /// </summary>
    public sealed class VariantTransformerRegistry : IVariantTransformerRegistry
    {
        private readonly Dictionary<string, Func<ProjectContext, IVariantTransformer>> _factories =
            new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<string> RegisteredNames => _factories.Keys.ToList().AsReadOnly();

        public void Register(IVariantTransformer transformer)
        {
            ArgumentNullException.ThrowIfNull(transformer);
            ArgumentException.ThrowIfNullOrWhiteSpace(transformer.Name);
            _factories[transformer.Name.Trim()] = _ => transformer;
        }

        public void Register(string name, Func<ProjectContext, IVariantTransformer> factory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(factory);
            _factories[name.Trim()] = factory;
        }

        public bool CanResolve(string name)
            => !string.IsNullOrWhiteSpace(name) && _factories.ContainsKey(name.Trim());

        public IVariantTransformer? Resolve(string name, ProjectContext context)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            return _factories.TryGetValue(name.Trim(), out var factory) ? factory(context) : null;
        }
    }

    /// <summary>
    /// Registry of named <see cref="ITopologyOptimizer"/> backends.
    /// </summary>
    public interface ITopologyOptimizerRegistry
    {
        bool CanResolve(string backendName);
        ITopologyOptimizer? Resolve(string backendName, ProjectContext context);
        IReadOnlyCollection<string> RegisteredBackends { get; }
    }

    /// <summary>
    /// Default in-memory implementation of <see cref="ITopologyOptimizerRegistry"/>.
    /// </summary>
    public sealed class TopologyOptimizerRegistry : ITopologyOptimizerRegistry
    {
        private readonly Dictionary<string, Func<ProjectContext, ITopologyOptimizer>> _factories =
            new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<string> RegisteredBackends => _factories.Keys.ToList().AsReadOnly();

        public void Register(ITopologyOptimizer optimizer)
        {
            ArgumentNullException.ThrowIfNull(optimizer);
            ArgumentException.ThrowIfNullOrWhiteSpace(optimizer.BackendName);
            _factories[optimizer.BackendName.Trim()] = _ => optimizer;
        }

        public void Register(string backendName, Func<ProjectContext, ITopologyOptimizer> factory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(backendName);
            ArgumentNullException.ThrowIfNull(factory);
            _factories[backendName.Trim()] = factory;
        }

        public bool CanResolve(string backendName)
            => !string.IsNullOrWhiteSpace(backendName) && _factories.ContainsKey(backendName.Trim());

        public ITopologyOptimizer? Resolve(string backendName, ProjectContext context)
        {
            if (string.IsNullOrWhiteSpace(backendName)) return null;
            return _factories.TryGetValue(backendName.Trim(), out var factory) ? factory(context) : null;
        }
    }

    /// <summary>
    /// Runtime session returned by <see cref="IWorkflowControllerFactory.CreateForStep"/> for an
    /// <see cref="WorkflowStepType.Optimize"/> or <see cref="WorkflowStepType.Evaluate"/> step.
    /// </summary>
    public sealed class WorkflowControllerSession
    {
        public WorkflowControllerSession(
            WorkflowController controller,
            SimulationContext simulationContext,
            ProjectContext stepProjectContext,
            RunJournal? journal = null,
            Action? onCompleted = null)
        {
            Controller = controller ?? throw new ArgumentNullException(nameof(controller));
            SimulationContext = simulationContext ?? throw new ArgumentNullException(nameof(simulationContext));
            StepProjectContext = stepProjectContext ?? throw new ArgumentNullException(nameof(stepProjectContext));
            Journal = journal;
            OnCompleted = onCompleted;
        }

        public WorkflowController Controller { get; }
        public SimulationContext SimulationContext { get; }
        public ProjectContext StepProjectContext { get; }
        public RunJournal? Journal { get; }
        public Action? OnCompleted { get; }
    }

    /// <summary>
    /// Factory constructing a configured <see cref="WorkflowControllerSession"/> for an
    /// <see cref="WorkflowStepType.Optimize"/> or <see cref="WorkflowStepType.Evaluate"/> workflow step.
    /// </summary>
    public interface IWorkflowControllerFactory
    {
        WorkflowControllerSession CreateForStep(
            IProjectDefinition project,
            ProjectContext baseContext,
            WorkflowStepConfig step,
            string stepWorkingDirectory,
            IArtifactPinRegistry pinRegistry,
            bool resume);
    }
}
