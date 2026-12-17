using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Grading of results whose FEM mesh was coarsened to the element budget (<c>Fem_BudgetCapped</c>).</summary>
    public sealed class ResultGradingTests
    {
        private static readonly ResultGradeReport FinalConfig = new(ResultGrading.Final, Array.Empty<string>());

        private static ResultGradeReport Grade(params (string Key, float Value)[] metrics)
            => ResultGrading.ForResult(FinalConfig, metrics.ToDictionary(m => m.Key, m => m.Value), solveSucceeded: true, feasible: true);

        [Fact]
        public void BudgetCapped_Is_Final_Only_With_A_Passed_Convergence_Check()
        {
            Assert.True(Grade(("Fem_BudgetCapped", 1f), ("Fem_MeshConverged", 1f)).IsFinal);

            ResultGradeReport notConverged = Grade(("Fem_BudgetCapped", 1f), ("Fem_MeshConverged", 0f));
            Assert.Equal(ResultGrading.Exploration, notConverged.Grade);
            Assert.Contains(notConverged.Reasons, r => r.Contains("Fem_BudgetCapped"));

            // Convergence check skipped to fit the budget: no Fem_MeshConverged at all
            ResultGradeReport skipped = Grade(("Fem_BudgetCapped", 1f));
            Assert.Equal(ResultGrading.Exploration, skipped.Grade);
            Assert.Contains("Fem_BudgetCapped", Assert.Single(skipped.Reasons));
        }

        [Fact]
        public void Uncapped_Mesh_Does_Not_Change_The_Grade()
            => Assert.True(Grade(("Fem_BudgetCapped", 0f), ("Fem_BudgetScaleFactor", 1f)).IsFinal);

        [Fact]
        public void BudgetCapped_Stage_Is_Not_Excused_By_Another_Converged_Stage()
        {
            ResultGradeReport grade = Grade(("A_Fem_BudgetCapped", 0f), ("A_Fem_MeshConverged", 1f), ("B_Fem_BudgetCapped", 1f));
            Assert.Equal(ResultGrading.Exploration, grade.Grade);
            Assert.Contains("B_Fem_BudgetCapped", Assert.Single(grade.Reasons));

            Assert.True(Grade(("A_Fem_BudgetCapped", 1f), ("A_Fem_MeshConverged", 1f)).IsFinal);
        }
    }
}
