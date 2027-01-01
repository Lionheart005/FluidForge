using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Solvers.Fem;

namespace FluidForge.Composition
{
    /// <summary>
    /// Composition-root factory constructing default Level-2 workflow registries
    /// (<see cref="IVariantTransformerRegistry"/> and <see cref="ITopologyOptimizerRegistry"/>)
    /// pre-populated with built-in FluidForge transformers and topology optimization backends.
    /// </summary>
    public static class WorkflowRegistryFactory
    {
        /// <summary>
        /// Creates a <see cref="VariantTransformerRegistry"/> pre-registered with built-in transformers
        /// (including <c>PicoGkSimpReconstruct</c>).
        /// </summary>
        public static VariantTransformerRegistry CreateDefaultTransformers()
        {
            var registry = new VariantTransformerRegistry();
            registry.Register(new SimpReconstructionTransformer());
            return registry;
        }

        /// <summary>
        /// Creates a <see cref="TopologyOptimizerRegistry"/> pre-registered with built-in topology
        /// optimization backends (<c>VoxelSimpLangelaar</c> and alias <c>NativeAmGrower</c>).
        /// </summary>
        public static TopologyOptimizerRegistry CreateDefaultTopologyOptimizers()
        {
            var registry = new TopologyOptimizerRegistry();
            var grower = new VoxelSimpTopologyOptimizer();
            registry.Register(grower);
            registry.Register(VoxelSimpTopologyOptimizer.NativeBackendAlias, _ => grower);
            return registry;
        }
    }
}
