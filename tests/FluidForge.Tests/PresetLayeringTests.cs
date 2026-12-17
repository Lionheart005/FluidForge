using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Phase 5.1 WP7: per-physics refinement inheritance.</summary>
    public sealed class PresetLayeringTests
    {
        [Theory]
        [InlineData("SymmetryPlane", true)]       // ground/symmetry plane: problem definition
        [InlineData("ResultMetrics.Drag", true)]
        [InlineData("InletVelocity", true)]
        [InlineData("CellsPerCharacteristicLength", false)] // numerics: preset-owned
        [InlineData("EndTime", false)]
        public void Problem_Definition_Keys_Are_Never_Preset_Overrides(string key, bool problemDefinition)
        {
            Assert.Equal(problemDefinition, FluidForge.Core.Workflow.WorkflowValidator.IsProblemDefinitionKey(key));
        }

        [Fact]
        public void Calibrated_Cfd_Refinement_Factor_Is_Not_Inherited_By_A_Fem_Stage()
        {
            // WP7: a CFD stage calibrated to factor 1.6 must not scale the FEM element size (other solver family).
            static SolverStage Stage(string solverName, bool calibrate = false, bool inherit = false)
            {
                var solver = new Mock<ISimulationSolver>();
                solver.SetupGet(s => s.Name).Returns(solverName);
                return new SolverStage(new Mock<IMeshGenerator>().Object, solver.Object) { Calibrate = calibrate, InheritCalibration = inherit };
            }

            SolverStage cfd = Stage("OpenFOAM", calibrate: true);
            SolverStage fem = Stage("CalculiX");
            SolverStage cfd2 = Stage("OpenFOAM");
            SolverStage femOptIn = Stage("CalculiX", inherit: true);
            var stages = new[] { cfd, fem, cfd2, femOptIn };

            Assert.False(WorkflowController.InheritsCalibration(stages, fem));
            Assert.True(WorkflowController.InheritsCalibration(stages, cfd2));
            Assert.True(WorkflowController.InheritsCalibration(stages, femOptIn));

            // With the factor not inherited (1.0), the FEM size is the preset's own relative size.
            var mesher = new GmshFemMesher(new FemOptions { ElementsPerCharacteristicLength = 25, ElementsThroughThickness = 2 });
            SurfaceGeometryStats strut = WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, 100, 0, 4, 0, 2));
            FemSizing own = mesher.ResolveSizing(strut, refinement: 1.0);
            FemSizing wouldInherit = mesher.ResolveSizing(strut, refinement: 1.6);
            Assert.Equal(1.0, own.TargetMm, 3);           // t_min / n_t, independent of any CFD calibration
            Assert.Equal(1.6, wouldInherit.TargetMm, 3);  // what the pre-5.1 pipeline did
        }
    }
}
