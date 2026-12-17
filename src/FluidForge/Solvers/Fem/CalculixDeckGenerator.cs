using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Generates CalculiX <c>job.inp</c> input decks in consistent SI-mm units
    /// (mm, N, MPa, tonne/mm³) referencing <c>mesh.inp</c> and <see cref="FemMeshMeta"/>.
    /// </summary>
    public static class CalculixDeckGenerator
    {
        public static string Generate(
            string caseDirectory,
            string meshInpFileName,
            FemOptions options,
            FemMeshMeta meta,
            bool iterativeSolver = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(meshInpFileName);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(meta);

            if (options.AnalysisType != FemAnalysisType.StaticLinear)
            {
                throw new NotSupportedException(
                    $"FEM AnalysisType '{options.AnalysisType}' is not yet supported in Phase 5a (only StaticLinear is supported).");
            }

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            string matName = GmshFemMesher.SanitizeSetName(string.IsNullOrWhiteSpace(mat.Name) ? "MAT1" : mat.Name);

            var sb = new StringBuilder();
            sb.AppendLine("** FluidForge CalculiX Input Deck (SI-mm: mm, N, MPa, tonne/mm^3)");
            sb.AppendLine($"*INCLUDE, INPUT={meshInpFileName}");
            sb.AppendLine();

            // Emit *TRANSFORM definitions before *STEP for any oblique Sliding normals
            var slidingConstraints = new List<(string NsetName, int Dof)>();
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
            {
                if (bc.Type != FemBoundaryConditionType.Sliding || string.IsNullOrWhiteSpace(bc.Zone))
                    continue;

                string nset = GmshFemMesher.SanitizeSetName("N_" + bc.Zone);
                double[] normal = NormalizeVector(bc.SlideNormal, fallback: new[] { 0.0, 0.0, 1.0 });

                if (TryGetAxisAlignedDof(normal, out int axisDof))
                {
                    slidingConstraints.Add((nset, axisDof));
                }
                else
                {
                    double[] e2 = BuildOrthogonalUnitVector(normal);
                    sb.AppendLine($"*TRANSFORM, NSET={nset}, TYPE=R");
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:G12}, {1:G12}, {2:G12}, {3:G12}, {4:G12}, {5:G12}",
                        normal[0], normal[1], normal[2], e2[0], e2[1], e2[2]));
                    slidingConstraints.Add((nset, 1));
                }
            }

            sb.AppendLine($"** Material: {mat.Name} | condition: {mat.Condition} | source: {mat.Source}");
            sb.AppendLine($"*MATERIAL, NAME={matName}");
            sb.AppendLine("*ELASTIC");
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:G12}, {1:G12}",
                mat.YoungsModulusMPa, mat.PoissonsRatio));
            sb.AppendLine("*DENSITY");
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:G12}",
                mat.DensityTonnePerMm3));
            sb.AppendLine($"*SOLID SECTION, ELSET=EALL, MATERIAL={matName}");
            sb.AppendLine();

            sb.AppendLine("*STEP");
            sb.AppendLine(iterativeSolver ? "*STATIC, SOLVER=ITERATIVE CHOLESKY" : "*STATIC");

            // Displacement boundary conditions (*BOUNDARY)
            bool hasBoundary = options.BoundaryConditions.Any(bc =>
                bc.Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned or FemBoundaryConditionType.Sliding);

            if (hasBoundary)
            {
                sb.AppendLine("*BOUNDARY");
                foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
                {
                    if (string.IsNullOrWhiteSpace(bc.Zone)) continue;
                    string nset = GmshFemMesher.SanitizeSetName("N_" + bc.Zone);

                    if (bc.Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned)
                    {
                        sb.AppendLine($"{nset}, 1, 3, 0.0");
                    }
                }
                foreach (var (nset, dof) in slidingConstraints)
                {
                    sb.AppendLine($"{nset}, {dof}, {dof}, 0.0");
                }
            }

            // Concentrated nodal loads (*CLOAD) from TotalForce BCs using consistent surface integration weights
            Dictionary<int, (double Fx, double Fy, double Fz)> nodalLoads = ComputeTotalForceNodalLoads(options, meta);

            if (nodalLoads.Count > 0)
            {
                sb.AppendLine("*CLOAD");
                foreach (var kvp in nodalLoads.OrderBy(k => k.Key))
                {
                    int nodeId = kvp.Key;
                    var (fx, fy, fz) = kvp.Value;
                    if (Math.Abs(fx) > 1e-15)
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}, 1, {1:G12}", nodeId, fx));
                    if (Math.Abs(fy) > 1e-15)
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}, 2, {1:G12}", nodeId, fy));
                    if (Math.Abs(fz) > 1e-15)
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}, 3, {1:G12}", nodeId, fz));
                }
            }

            // Distributed surface pressure (*DSLOAD)
            var pressureBcs = options.BoundaryConditions
                .Where(bc => bc.Type == FemBoundaryConditionType.Pressure && !string.IsNullOrWhiteSpace(bc.Zone))
                .ToList();

            if (pressureBcs.Count > 0)
            {
                sb.AppendLine("*DSLOAD");
                foreach (FemBoundaryConditionSpec bc in pressureBcs)
                {
                    string surf = GmshFemMesher.SanitizeSetName("SURF_" + bc.Zone);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}, P, {1:G12}", surf, bc.PressureMPa));
                }
            }

            // Body gravity load (*DLOAD, GRAV)
            if (options.GravityMmS2 != null && options.GravityMmS2.Length == 3)
            {
                double gx = options.GravityMmS2[0];
                double gy = options.GravityMmS2[1];
                double gz = options.GravityMmS2[2];
                double gMag = Math.Sqrt(gx * gx + gy * gy + gz * gz);
                if (gMag > 1e-12)
                {
                    sb.AppendLine("*DLOAD");
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "EALL, GRAV, {0:G12}, {1:G12}, {2:G12}, {3:G12}",
                        gMag, gx / gMag, gy / gMag, gz / gMag));
                }
            }

            // Outputs
            sb.AppendLine("*NODE FILE");
            sb.AppendLine("U");
            sb.AppendLine("*EL FILE");
            sb.AppendLine("S, E, ENER");
            // ELSE = internal (strain) energy per element; with TOTALS=ONLY ccx prints "total internal energy".
            // ENER would be the energy *density* per integration point, which ccx 2.21 never totals.
            sb.AppendLine("*EL PRINT, ELSET=EALL, TOTALS=ONLY");
            sb.AppendLine("ELSE, EVOL");
            if (meta.SupportNodeCount > 0)
            {
                // Equilibrium gate: total internal force (RF = K·u) over the union of all support nodes, global axes.
                sb.AppendLine($"*NODE PRINT, NSET={GmshFemMesher.SupportNodeSetName}, TOTALS=ONLY, GLOBAL=YES");
                sb.AppendLine("RF");
            }
            sb.AppendLine("*END STEP");

            string jobInpPath = Path.Combine(caseDirectory, "job.inp");
            File.WriteAllText(jobInpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return jobInpPath;
        }

        /// <summary>
        /// Nodal forces (N) written as <c>*CLOAD</c> for all TotalForce BCs: the zone's consistent area weights
        /// (sum = 1) times the total force vector.
        /// </summary>
        public static Dictionary<int, (double Fx, double Fy, double Fz)> ComputeTotalForceNodalLoads(FemOptions options, FemMeshMeta meta)
        {
            var nodalLoads = new Dictionary<int, (double Fx, double Fy, double Fz)>();
            foreach (FemBoundaryConditionSpec bc in options.BoundaryConditions)
            {
                if (bc.Type != FemBoundaryConditionType.TotalForce || string.IsNullOrWhiteSpace(bc.Zone))
                    continue;

                if (bc.ForceN == null || bc.ForceN.Length != 3)
                {
                    throw new InvalidOperationException(
                        $"[CONFIG] FEM TotalForce BC on zone '{bc.Zone}' requires ForceN = [Fx, Fy, Fz].");
                }

                if (!meta.ZoneForceWeights.TryGetValue(bc.Zone, out Dictionary<int, double>? weights) || weights.Count == 0)
                {
                    if (!meta.ZoneNodes.TryGetValue(bc.Zone, out List<int>? zNodes) || zNodes.Count == 0)
                        continue;

                    double uniform = 1.0 / zNodes.Count;
                    weights = zNodes.ToDictionary(id => id, _ => uniform);
                }

                foreach (var kvp in weights)
                {
                    double w = kvp.Value;
                    if (Math.Abs(w) < 1e-15) continue;

                    var prev = nodalLoads.GetValueOrDefault(kvp.Key);
                    nodalLoads[kvp.Key] = (prev.Fx + w * bc.ForceN[0], prev.Fy + w * bc.ForceN[1], prev.Fz + w * bc.ForceN[2]);
                }
            }
            return nodalLoads;
        }

        private static double[] NormalizeVector(double[]? v, double[] fallback)
        {
            if (v == null || v.Length != 3)
                return fallback;
            double len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            if (len < 1e-12)
                return fallback;
            return new[] { v[0] / len, v[1] / len, v[2] / len };
        }

        private static bool TryGetAxisAlignedDof(double[] unitNormal, out int dof)
        {
            const double tol = 1e-6;
            if (Math.Abs(Math.Abs(unitNormal[0]) - 1.0) < tol && Math.Abs(unitNormal[1]) < tol && Math.Abs(unitNormal[2]) < tol)
            {
                dof = 1;
                return true;
            }
            if (Math.Abs(Math.Abs(unitNormal[1]) - 1.0) < tol && Math.Abs(unitNormal[0]) < tol && Math.Abs(unitNormal[2]) < tol)
            {
                dof = 2;
                return true;
            }
            if (Math.Abs(Math.Abs(unitNormal[2]) - 1.0) < tol && Math.Abs(unitNormal[0]) < tol && Math.Abs(unitNormal[1]) < tol)
            {
                dof = 3;
                return true;
            }
            dof = 0;
            return false;
        }

        private static double[] BuildOrthogonalUnitVector(double[] n)
        {
            double[] refVec = Math.Abs(n[0]) < 0.9 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
            double dot = refVec[0] * n[0] + refVec[1] * n[1] + refVec[2] * n[2];
            double[] ortho = { refVec[0] - dot * n[0], refVec[1] - dot * n[1], refVec[2] - dot * n[2] };
            double len = Math.Sqrt(ortho[0] * ortho[0] + ortho[1] * ortho[1] + ortho[2] * ortho[2]);
            return new[] { ortho[0] / len, ortho[1] / len, ortho[2] / len };
        }
    }
}
