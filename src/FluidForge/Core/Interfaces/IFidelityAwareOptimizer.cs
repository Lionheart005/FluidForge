namespace FluidForge.Core
{
    /// <summary>
    /// Optional extension to <see cref="IOptimizationAlgorithm"/> for optimizers that propose
    /// a target fidelity level per candidate (e.g., multi-fidelity BoTorch / external workers).
    /// </summary>
    public interface IFidelityAwareOptimizer
    {
        /// <summary>
        /// Normalized fidelity in (0, 1] proposed for the most recently generated parameter vector,
        /// or null if the optimizer did not specify a custom fidelity (defaults to High / 1.0).
        /// </summary>
        double? LastProposedFidelity { get; }
    }
}
