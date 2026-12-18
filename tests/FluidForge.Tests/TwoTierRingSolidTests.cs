using System.Collections.Generic;
using System.IO;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.InternalFlow;
using FluidForge.Kernels.Vascular;
using FluidForge.Projects.TwoTierRing;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Printable part of <c>TwoTierRing</c> (coarse voxels): closed, one body, within 180 mm.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class TwoTierRingSolidTests : TempDirectoryTest
    {
        [RequiresPicoGkFact]
        public void Printable_Part_Is_One_Closed_Body_Within_180_Mm()
        {
            VascularProblemSpec spec = TwoTierRingProblem.BuildSpec(null);
            VascularNetwork net = VascularEngine.Build(spec, VascularSynthesisOptions.Default with { MurrayExponent = 2.7f }, null, TwoTierRingProblem.Fluid);
            Assert.True(net.Quality.IsFeasible);
            string stl = Path.Combine(Sub("ring"), "part.stl");
            VascularVoxelBuilderTests.RunPicoGk(0.8f, () => TwoTierRingSolidBuilder.BuildAndExport(net.Graph, spec, TwoTierRingLayout.Default, stl));

            IReadOnlyList<StlTriangle> tris = StlWriter.ReadTriangles(stl);
            (int open, int nonManifold) = MeshMetrics.CountBoundaryAndNonManifoldEdges(tris);
            Assert.Equal(0, open);
            Assert.Equal(0, nonManifold);
            StlComponentFilter.RemoveDust(tris, float.MaxValue, out int components);
            Assert.Equal(1, components);
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue;
            foreach (StlTriangle t in tris)
                foreach (var v in new[] { t.A, t.B, t.C })
                {
                    minX = System.MathF.Min(minX, v.X);
                    maxX = System.MathF.Max(maxX, v.X);
                    minZ = System.MathF.Min(minZ, v.Z);
                }
            Assert.InRange(maxX - minX, 170f, 180.5f);
            Assert.InRange(minZ, -0.2f, 0.2f);
            Assert.InRange(MeshMetrics.Measure(tris).SignedVolume, 120_000f, 300_000f);
        }
    }
}
