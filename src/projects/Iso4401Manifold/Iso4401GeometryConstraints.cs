using System;
using System.Collections.Generic;
using FluidForge.Core;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// Pre-solve geometry constraints (evaluated before meshing; a violated variant skips OpenFOAM):
    /// wall between two separate channels >= 3.5 mm, channel to keep-out (F1..F4, G, M8 holes, bolt access, mount
    /// collars) >= 3.0 mm, channel to outer face >= 3.5 mm, smallest channel diameter >= 6.5 mm. The values come from
    /// the analytic sphere cover of <see cref="Iso4401Layout"/> (channel circle + rounded 45° crest).
    /// </summary>
    public sealed class Iso4401GeometryConstraints : IGeometryConstraintEvaluator
    {
        private readonly bool _drilled;

        public Iso4401GeometryConstraints(bool drilled = false)
        {
            _drilled = drilled;
        }

        /// <inheritdoc />
        public IReadOnlyList<ConstraintEvaluation> EvaluateGeometryConstraints(ModelRecord record, ProjectConfig project)
        {
            ArgumentNullException.ThrowIfNull(record);

            bool drilled = _drilled
                || Iso4401Targets.UseDrilledBaseline(project)
                || (record.PassiveParameters.TryGetValue("Geo_UseDrilledBaseline", out float flag) && flag >= 0.5f);

            float wall, keep, outer, diameter;
            if (record.PassiveParameters.TryGetValue("Geo_MinChannelWallMm", out wall)
                && record.PassiveParameters.TryGetValue("Geo_MinKeepOutClearanceMm", out keep)
                && record.PassiveParameters.TryGetValue("Geo_MinOuterWallMm", out outer)
                && record.PassiveParameters.TryGetValue("Geo_MinChannelDiameterMm", out diameter))
            {
                // metrics of the generator
            }
            else
            {
                ClearanceReport r = Iso4401Layout.Evaluate(drilled
                    ? Iso4401Layout.BuildDrilled()
                    : Iso4401Layout.BuildBionic(Iso4401Design.From(record.ActiveParameters, project)));
                wall = r.MinChannelWallMm;
                keep = r.MinKeepOutClearanceMm;
                outer = r.MinOuterWallMm;
                diameter = r.MinChannelDiameterMm;
            }

            return new[]
            {
                ConstraintEvaluation.AtLeast("MinChannelWallMm", wall, Iso4401Layout.MinChannelWallMm, isPreSolve: true),
                ConstraintEvaluation.AtLeast("MinKeepOutClearanceMm", keep, Iso4401Layout.MinKeepOutClearanceMm, isPreSolve: true),
                ConstraintEvaluation.AtLeast("MinOuterWallMm", outer, Iso4401Layout.MinChannelWallMm, isPreSolve: true),
                ConstraintEvaluation.AtLeast("MinChannelDiameterMm", diameter, Iso4401Layout.MinChannelDiameterMm, isPreSolve: true)
            };
        }
    }
}
