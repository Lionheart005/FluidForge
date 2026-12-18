using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using PicoGK;
using Xunit;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// G2 regression (plan 9.10): the printable shell must contain the fluid at every junction blend. Legacy fuzz seed 18
    /// has a junction whose blend mask is capped by a nearby non-incident edge; before the fix the fluid fillet reached the
    /// mask surface where the shell had no fillet (0.11 mm³ = one voxel of fluid outside the shell).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class VascularShellGuaranteeTests
    {
        [RequiresPicoGkFact]
        public void Shell_Contains_The_Fluid_At_A_Capped_Junction_Blend()
        {
            var (spec, opt, degenerate) = VascularRobustnessFuzzTests.BuildRandomProblem(18);
            Assert.False(degenerate);
            KV.VascularNetwork net = KV.VascularEngine.Build(spec, opt);
            Assert.True(net.Quality.IsFeasible);
            double leak = double.NaN;
            VascularVoxelBuilderTests.RunPicoGk(0.5f, () =>
            {
                using Voxels fluid = VascularVoxelBuilder.BuildFluidVoxels(net.Graph, spec);
                using Voxels shell = VascularVoxelBuilder.BuildShellVoxels(net.Graph, spec);
                using Voxels leaked = fluid.voxBoolSubtract(shell);
                var tris = VascularVoxelBuilderTests.ExtractCleanTriangles(leaked);
                leak = tris.Count > 0 ? MeshMetrics.Measure(tris).Volume : 0.0;
            });
            Assert.True(leak <= 0.05, $"fluid outside the shell: {leak:F3} mm3");
        }
    }
}
