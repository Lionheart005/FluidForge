using FluidForge.Composition;
using FluidForge.Core;

namespace FluidForge.Projects.CounterflowHeatExchanger
{
    /// <summary>
    /// Phase 7C showcase project modeling a compact dual-fluid counterflow heat exchanger built
    /// with the <c>Kernels.PicoGk.HeatExchanger</c> dual-fluid core (<c>AlternatingLayers</c>)
    /// and solved with OpenFOAM v2506 <c>chtMultiRegionSimpleFoam</c> (<c>Thermal:CHT:Medium</c>).
    /// Objectives (<c>Cht_fluid_hot_Q_W</c> maximize vs. <c>PressureDrop</c> minimize) and
    /// hard constraints (<c>Mass</c>, <c>Cht_OrphanInterfaceFaces == 0</c>,
    /// <c>Cht_EnergyBalanceErrorPct &lt;= 2.0</c>, <c>HotColdLeakVoxels == 0</c>) are declared
    /// in <c>project.json</c> and evaluated via <see cref="DeclarativeObjectiveEvaluator"/>.
    /// </summary>
    public sealed class CounterflowHeatExchangerProject : OpenFoamProjectDefinition
    {
        /// <inheritdoc />
        public override string Name => "CounterflowHeatExchanger";

        /// <inheritdoc />
        public override IGeometryGenerator CreateGeometry(ProjectContext context)
            => new CounterflowHeatExchangerGeometryGenerator(context.Project);

        /// <inheritdoc />
        public override IFitnessCalculator CreateFitness(ProjectContext context)
            => base.CreateFitness(context);
    }
}
