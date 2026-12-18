using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Cli
{
    /// <summary>
    /// Runs designs with the finest preset of the project's domain (<c>&lt;Domain&gt;:&lt;Flow&gt;:StandardFine</c>) including the project's own
    /// overrides. Used as calibration reference and for the final verification of the best designs.
    /// </summary>
    internal sealed class FineReference
    {
        public const string Accuracy = "StandardFine";

        private readonly Lazy<WorkflowController> _controller;
        private readonly Lazy<SimulationContext> _simulationContext;

        private FineReference(ProjectContext context, Func<SimulationContext> createContext, Func<SimulationContext, WorkflowController> createController)
        {
            Context = context;
            _simulationContext = new Lazy<SimulationContext>(createContext);
            _controller = new Lazy<WorkflowController>(() => createController(_simulationContext.Value));
        }

        /// <summary>Project context loaded with the fine preset.</summary>
        public ProjectContext Context { get; }

        public string PresetName => Context.Simulation.Preset ?? string.Empty;

        public float MeshFactor => Context.Simulation.MeshRefinementFactor > 0f ? Context.Simulation.MeshRefinementFactor : 1f;

        public double? LastDurationSeconds => _controller.IsValueCreated ? _controller.Value.LastCallDurationSeconds : null;

        /// <summary>Name of the fine preset for <paramref name="presetName"/>, or <c>null</c> without a curated preset.</summary>
        public static string? ResolvePresetName(string? presetName)
        {
            PresetDefinition? active = SimulationPresets.Resolve(presetName);
            if (active == null) return null;
            string fine = $"{active.Domain}:{active.FlowRegime}:{Accuracy}";
            return SimulationPresets.TryGet(fine, out _) ? fine : null;
        }

        /// <summary>Returns <c>null</c> when the project uses no curated preset (no defined finest level).</summary>
        public static FineReference? TryCreate(
            IProjectDefinition definition,
            ProjectContext context,
            SimulationContext simulationContext,
            IFitnessCalculator fitness,
            IModelValidator validator,
            IOptimizationAlgorithm optimizer,
            RunJournal? journal)
        {
            string? presetName = ResolvePresetName(context.Simulation.Preset);
            if (presetName == null || string.IsNullOrWhiteSpace(context.ProjectDirectory)) return null;

            // LoadConfiguration expects the projects root, not the project folder.
            string? projectsRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(context.ProjectDirectory));
            ProjectContext fineContext = OptimizeCommand.LoadConfiguration(definition, projectsRoot, presetName);
            fineContext.Project.ProjectName = context.Project.ProjectName;

            return new FineReference(
                fineContext,
                () => new SimulationContext(fineContext.Simulation, fineContext.Project, simulationContext.WorkingDirectory),
                fineSimulation => new WorkflowController(
                    definition.CreateGeometry(fineContext),
                    definition.CreateStages(fineContext),
                    validator,
                    optimizer,
                    fineSimulation,
                    fitness.RequiredMetrics,
                    journal,
                    definition.CreateGeometryConstraints(fineContext)));
        }

        /// <param name="factorScale">Multiplier on the mesh factor of the fine preset (1 = exactly the preset).</param>
        public ModelRecord Run(
            Dictionary<string, float> parameters, int iteration, int variant, string tag, string? fidelity = null, float factorScale = 1f)
            => _controller.Value.RunPipeline(
                parameters, iteration, variant,
                customRefinementFactor: factorScale == 1f ? null : MeshFactor * factorScale,
                customTag: tag, customFidelityLevel: fidelity);

        /// <summary>
        /// Identifies the reference: solver/mesher files and base geometry, the effective simulation settings, the parameter bounds
        /// (probe designs), and the compiled code (geometry generators included).
        /// </summary>
        public string Fingerprint()
        {
            var sb = new StringBuilder();
            sb.Append(MeshCalibration.ComputeFingerprint(Context)).Append('|');
            sb.Append(JsonSerializer.Serialize(Context.Simulation, new JsonSerializerOptions
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
            })).Append('|');
            foreach (var b in Context.Project.ParameterBounds.OrderBy(b => b.Key, StringComparer.Ordinal))
                sb.Append(FormattableString.Invariant($"{b.Key}={b.Value.Min:R}..{b.Value.Max:R};"));
            foreach (var t in Context.Project.OptimizationTargets.OrderBy(t => t.Key, StringComparer.Ordinal))
                sb.Append(FormattableString.Invariant($"{t.Key}={t.Value:R};"));
            sb.Append(typeof(FineReference).Assembly.ManifestModule.ModuleVersionId);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        }
    }
}
