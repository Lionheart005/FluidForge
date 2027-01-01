using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>
    /// WP 7.5-FEM.3A: verification strategy of structural optimization loops, mirroring the CFD architecture (calibrate
    /// once, verify the Top-K champions). Pure configuration logic; no solver types.
    /// </summary>
    public static class FemVerificationPolicy
    {
        /// <summary>
        /// True when an optimization loop may run its candidates on the single production mesh and leave the double-mesh
        /// convergence check (h vs. h/1.5) to ChampionVerification: every active stage runs a production (<c>StandardFine</c>)
        /// <c>Fem:</c> preset and ChampionVerification re-evaluates champions (<c>Final</c>, <c>FinalTopN</c> or
        /// <c>EachIteration</c>). With verification off the loop keeps the full check, so a Final grade stays reachable.
        /// Mixed CFD/FEM stage chains keep today's behaviour (the CFD verification refines the mesh factor).
        /// </summary>
        public static bool DefersMeshConvergence(SimulationConfig simulation, IReadOnlyList<StageConfigDto>? stages)
        {
            ArgumentNullException.ThrowIfNull(simulation);
            string mode = (simulation.ChampionVerification?.Mode ?? "Off").Trim();
            if (mode.Length == 0 || mode.Equals("Off", StringComparison.OrdinalIgnoreCase)) return false;

            var presets = ResultGrading.ActivePresets(simulation, stages);
            return presets.Count > 0
                   && presets.All(p => p.Preset != null
                                       && p.Preset.StartsWith("Fem:", StringComparison.OrdinalIgnoreCase)
                                       && SimulationPresets.IsProduction(p.Preset));
        }
    }
}
