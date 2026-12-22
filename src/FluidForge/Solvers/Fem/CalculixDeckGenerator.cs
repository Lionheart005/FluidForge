using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FluidForge.Core;
using FluidForge.Solvers.Common;

namespace FluidForge.Solvers.Fem
{
    /// <summary>Generated input deck: file path and the reference nodes of its distributing couplings.</summary>
    public sealed record CalculixDeck(string JobInpPath, IReadOnlyList<FemDistributingCoupling> Couplings);

    /// <summary>Kind of a generated CalculiX <c>*STEP</c>.</summary>
    internal enum CalculixStepKind
    {
        Static,
        Buckling,
        Frequency
    }

    /// <summary>One planned <c>*STEP</c> in <c>job.inp</c>, used to keep deck generation and result parsing in lockstep.</summary>
    internal sealed record CalculixStepPlan(CalculixStepKind Kind, int LoadCaseIndex, int ModeCount);

    /// <summary>
    /// Generates CalculiX <c>job.inp</c> input decks in consistent SI-mm units
    /// (mm, N, MPa, tonne/mm³) referencing <c>mesh.inp</c> and <see cref="FemMeshMeta"/>.
    /// Every effective load case becomes one <c>*STEP</c> on the same mesh; with several load cases all supports and
    /// loads are redefined per step (<c>OP=NEW</c>), so the steps are independent of each other.
    /// </summary>
    public static class CalculixDeckGenerator
    {
        /// <summary>Node set containing the reference nodes of all distributing couplings.</summary>
        public const string ReferenceNodeSetName = "N_REF_NODES";

        /// <summary>Writes the deck and returns the path of <c>job.inp</c>.</summary>
        public static string Generate(
            string caseDirectory,
            string meshInpFileName,
            FemOptions options,
            FemMeshMeta meta,
            bool iterativeSolver = false)
            => GenerateDeck(caseDirectory, meshInpFileName, options, meta, iterativeSolver).JobInpPath;

        /// <summary>Writes the deck for an explicit equation solver and returns the path of <c>job.inp</c>.</summary>
        public static string Generate(
            string caseDirectory,
            string meshInpFileName,
            FemOptions options,
            FemMeshMeta meta,
            FemEquationSolver solver,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = null)
            => GenerateDeck(caseDirectory, meshInpFileName, options, meta, solver, mappedPressures).JobInpPath;

        /// <summary>Writes the deck and returns its path together with the reference-node assignment.</summary>
        /// <summary>
        /// SI-5: records what was written into job.inp and the Gmsh script of this case (newest <c>.geo</c> in the case
        /// directory or its parent) as <c>native-values/fem_&lt;case&gt;.json</c> in the run directory.
        /// </summary>
        private static void WriteNativeValues(string caseDirectory, string jobInpPath)
        {
            string caseFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(caseDirectory));
            string? runDir = Path.GetDirectoryName(caseFull);
            if (runDir == null) return;
            string? geo = new[] { caseFull, runDir }
                .SelectMany(d => Directory.Exists(d) ? Directory.GetFiles(d, "*.geo") : Array.Empty<string>())
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            string caseName = Path.GetFileName(caseFull);
            NativeValuesWriter.TryWrite(runDir, "fem_" + (caseName.StartsWith("FemCase_", StringComparison.Ordinal) ? caseName["FemCase_".Length..] : caseName),
                () => NativeValuesWriter.Build("solvers/fem.json", typeof(FemOptions), GmshFemMesher.FixedEntries,
                    file => file.Contains(".inp", StringComparison.Ordinal) ? File.ReadAllText(jobInpPath)
                          : file.Contains(".geo", StringComparison.Ordinal) && geo != null ? File.ReadAllText(geo) : null));
        }

        public static CalculixDeck GenerateDeck(
            string caseDirectory,
            string meshInpFileName,
            FemOptions options,
            FemMeshMeta meta,
            bool iterativeSolver = false)
            => GenerateDeck(caseDirectory, meshInpFileName, options, meta,
                iterativeSolver ? FemEquationSolver.IterativeCholesky : FemEquationSolver.Spooles);

        /// <summary>The <c>*STATIC</c> card for an equation solver (SPOOLES is the CalculiX default).</summary>
        internal static string StaticCard(FemEquationSolver solver) => solver switch
        {
            FemEquationSolver.Pastix => "*STATIC, SOLVER=PASTIX",
            FemEquationSolver.Pardiso => "*STATIC, SOLVER=PARDISO",
            FemEquationSolver.IterativeCholesky => "*STATIC, SOLVER=ITERATIVE CHOLESKY",
            _ => "*STATIC"
        };

        /// <summary>
        /// Solver suffix for eigenvalue cards (<c>*BUCKLE</c>, <c>*FREQUENCY</c>). ARPACK requires a direct solver, so
        /// <c>ITERATIVE CHOLESKY</c> is never emitted. PaStiX/PARDISO are kept when explicitly selected; every other
        /// solver (SPOOLES, iterative Cholesky, Auto) gets an explicit <c>SOLVER=SPOOLES</c>: omitting the parameter
        /// lets CalculiX inherit the solver of a preceding <c>*STATIC</c> step (e.g. ITERATIVE CHOLESKY), which
        /// crashes the eigen step (ISO4401 bug #17).
        /// </summary>
        internal static string EigenSolverSuffix(FemEquationSolver solver) => solver switch
        {
            FemEquationSolver.Pastix => ", SOLVER=PASTIX",
            FemEquationSolver.Pardiso => ", SOLVER=PARDISO",
            _ => ", SOLVER=SPOOLES"
        };

        /// <summary>
        /// Ordered list of CalculiX <c>*STEP</c> blocks emitted for <paramref name="options"/>.
        /// Both <see cref="CalculixDeckGenerator"/> and <see cref="CalculixResultParser"/> use this exact plan.
        /// </summary>
        internal static IReadOnlyList<CalculixStepPlan> BuildStepPlan(FemOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            IReadOnlyList<FemLoadCaseSpec> loadCases = options.GetEffectiveLoadCases();
            var plan = new List<CalculixStepPlan>();

            switch (options.AnalysisType)
            {
                case FemAnalysisType.Frequency:
                    plan.Add(new CalculixStepPlan(CalculixStepKind.Frequency, 0, Math.Clamp(options.EigenModesCount, 1, 50)));
                    break;

                case FemAnalysisType.Buckling:
                    int buckleModes = Math.Clamp(options.EigenModesCount, 1, 50);
                    for (int k = 0; k < loadCases.Count; k++)
                    {
                        plan.Add(new CalculixStepPlan(CalculixStepKind.Static, k, 0));
                        plan.Add(new CalculixStepPlan(CalculixStepKind.Buckling, k, buckleModes));
                    }
                    break;

                case FemAnalysisType.StaticLinear:
                    for (int k = 0; k < loadCases.Count; k++)
                    {
                        plan.Add(new CalculixStepPlan(CalculixStepKind.Static, k, 0));
                        if (options.ComputeBucklingModes > 0)
                            plan.Add(new CalculixStepPlan(CalculixStepKind.Buckling, k, Math.Clamp(options.ComputeBucklingModes, 1, 50)));
                    }
                    if (options.ComputeModalModes > 0)
                        plan.Add(new CalculixStepPlan(CalculixStepKind.Frequency, 0, Math.Clamp(options.ComputeModalModes, 1, 50)));
                    break;

                default:
                    throw new NotSupportedException(
                        $"FEM AnalysisType '{options.AnalysisType}' is not yet supported (supported: StaticLinear, Buckling, Frequency).");
            }

            return plan;
        }

        /// <summary>Writes the deck for an explicit equation solver.</summary>
        public static CalculixDeck GenerateDeck(
            string caseDirectory,
            string meshInpFileName,
            FemOptions options,
            FemMeshMeta meta,
            FemEquationSolver solver,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caseDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(meshInpFileName);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(meta);

            if (options.AnalysisType is not (FemAnalysisType.StaticLinear or FemAnalysisType.Buckling or FemAnalysisType.Frequency))
            {
                throw new NotSupportedException(
                    $"FEM AnalysisType '{options.AnalysisType}' is not yet supported (supported: StaticLinear, Buckling, Frequency).");
            }

            IReadOnlyList<FemLoadCaseSpec> loadCases = options.GetEffectiveLoadCases();
            IReadOnlyList<CalculixStepPlan> stepPlan = BuildStepPlan(options);
            List<FemDistributingCoupling> couplings = options.AnalysisType == FemAnalysisType.Frequency
                ? new List<FemDistributingCoupling>()
                : FemDistributingCoupling.Resolve(options, meta);
            string?[] supportSets = ResolveSupportSetNames(options, meta);

            ResolvedFemMaterial mat = options.Material.ResolveEffective();
            string matName = GmshFemMesher.SanitizeSetName(string.IsNullOrWhiteSpace(mat.Name) ? "MAT1" : mat.Name);

            var sb = new StringBuilder();
            sb.AppendLine("** FluidForge CalculiX Input Deck (SI-mm: mm, N, MPa, tonne/mm^3)");
            sb.AppendLine($"*INCLUDE, INPUT={meshInpFileName}");
            sb.AppendLine();

            // *TRANSFORM definitions for oblique Sliding normals belong to the model definition (before the first *STEP)
            List<(string NsetName, int Dof)>[] sliding = WriteSlidingTransforms(sb, loadCases);
            WriteCouplings(sb, couplings, meta);
            WriteLoadCaseSupportSets(sb, loadCases, supportSets, meta);

            sb.AppendLine($"** Material: {mat.Name} | condition: {mat.Condition} | source: {mat.Source}");
            if (mat.Model == FemMaterialModel.OrthotropicFdm)
            {
                (double[] e1, double[] e2, _) = BuildMaterialOrientationBasis(mat.BuildDirection);
                sb.AppendLine("*ORIENTATION, NAME=ORI_BUILD");
                sb.AppendLine(Invariant($"{e1[0]:G12}, {e1[1]:G12}, {e1[2]:G12}, {e2[0]:G12}, {e2[1]:G12}, {e2[2]:G12}"));
                sb.AppendLine($"*MATERIAL, NAME={matName}");
                sb.AppendLine("*ELASTIC, TYPE=ENGINEERING CONSTANTS");
                double eXy = mat.YoungsModulusMPa;
                double eZ = mat.YoungsModulusZMPa!.Value;
                double nuXy = mat.PoissonsRatio;
                double nuXz = mat.PoissonsRatioXZ!.Value;
                double gXy = mat.ShearModulusXYMPa ?? (eXy / (2.0 * (1.0 + nuXy)));
                double gXz = mat.ShearModulusXZMPa!.Value;
                sb.AppendLine(Invariant($"{eXy:G12}, {eXy:G12}, {eZ:G12}, {nuXy:G12}, {nuXz:G12}, {nuXz:G12}, {gXy:G12}, {gXz:G12}"));
                sb.AppendLine(Invariant($"{gXz:G12}"));
                sb.AppendLine("*DENSITY");
                sb.AppendLine(Invariant($"{mat.DensityTonnePerMm3:G12}"));
                sb.AppendLine($"*SOLID SECTION, ELSET=EALL, MATERIAL={matName}, ORIENTATION=ORI_BUILD");
            }
            else
            {
                sb.AppendLine($"*MATERIAL, NAME={matName}");
                sb.AppendLine("*ELASTIC");
                sb.AppendLine(Invariant($"{mat.YoungsModulusMPa:G12}, {mat.PoissonsRatio:G12}"));
                sb.AppendLine("*DENSITY");
                sb.AppendLine(Invariant($"{mat.DensityTonnePerMm3:G12}"));
                sb.AppendLine($"*SOLID SECTION, ELSET=EALL, MATERIAL={matName}");
            }
            sb.AppendLine();

            bool multiStep = stepPlan.Count > 1;
            for (int s = 0; s < stepPlan.Count; s++)
            {
                CalculixStepPlan step = stepPlan[s];
                int k = step.LoadCaseIndex;
                if (step.Kind == CalculixStepKind.Static)
                {
                    if (loadCases.Count > 1)
                        sb.AppendLine($"** Load case {k + 1}/{loadCases.Count}: {FemLoadCaseSpec.SafeName(loadCases[k].Name)}");
                    WriteStep(sb, loadCases[k], sliding[k], supportSets[k], couplings, meta, solver, multiLoad: multiStep, options.OutputIntegrationPointStress, mappedPressures);
                }
                else if (step.Kind == CalculixStepKind.Buckling)
                {
                    sb.AppendLine($"** Linear buckling ({step.ModeCount} modes) for load case {k + 1}/{loadCases.Count}: {FemLoadCaseSpec.SafeName(loadCases[k].Name)}");
                    WriteBucklingStep(sb, loadCases[k], sliding[k], couplings, meta, solver, step.ModeCount, multiStep, mappedPressures);
                }
                else if (step.Kind == CalculixStepKind.Frequency)
                {
                    sb.AppendLine($"** Modal frequency analysis ({step.ModeCount} modes)");
                    WriteFrequencyStep(sb, loadCases[k], sliding[k], solver, step.ModeCount, multiStep);
                }
            }

            string jobInpPath = Path.Combine(caseDirectory, "job.inp");
            File.WriteAllText(jobInpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            WriteNativeValues(caseDirectory, jobInpPath);
            return new CalculixDeck(jobInpPath, couplings);
        }

        /// <summary>
        /// Name of the node set over which the reactions of each load case are totalled: the union set of
        /// <c>mesh.inp</c> when the load case supports all of its nodes, otherwise a set of its own; null without supports.
        /// </summary>
        internal static string?[] ResolveSupportSetNames(FemOptions options, FemMeshMeta meta)
        {
            IReadOnlyList<FemLoadCaseSpec> loadCases = options.GetEffectiveLoadCases();
            if (loadCases.Count == 1)
                return new[] { meta.SupportNodeCount > 0 ? GmshFemMesher.SupportNodeSetName : null };

            SortedSet<int>[] nodes = loadCases.Select(c => SupportNodes(c, meta)).ToArray();
            int unionCount = nodes.SelectMany(n => n).Distinct().Count();
            return nodes
                .Select((n, k) => n.Count == 0 ? null
                    : n.Count == unionCount ? GmshFemMesher.SupportNodeSetName
                    : Invariant($"{GmshFemMesher.SupportNodeSetName}_LC{k}"))
                .ToArray();
        }

        /// <summary>All nodes held by a displacement support of the load case.</summary>
        internal static SortedSet<int> SupportNodes(FemLoadCaseSpec loadCase, FemMeshMeta meta)
        {
            var result = new SortedSet<int>();
            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
            {
                if (bc.IsSupport && meta.ZoneNodes.TryGetValue(bc.Zone, out List<int>? zn))
                    result.UnionWith(zn);
            }
            return result;
        }

        private static List<(string NsetName, int Dof)>[] WriteSlidingTransforms(StringBuilder sb, IReadOnlyList<FemLoadCaseSpec> loadCases)
        {
            var constraints = new List<(string NsetName, int Dof)>[loadCases.Count];
            // First normal per zone: a *TRANSFORM rotates the DOFs of the zone in every step, so a zone with an oblique
            // normal cannot have a second, different normal (the constraint would silently act in the wrong direction).
            var zoneNormals = new Dictionary<string, (double[] Normal, bool Oblique)>(StringComparer.Ordinal);

            for (int k = 0; k < loadCases.Count; k++)
            {
                constraints[k] = new List<(string NsetName, int Dof)>();
                foreach (FemBoundaryConditionSpec bc in loadCases[k].BoundaryConditions)
                {
                    if (bc.Type != FemBoundaryConditionType.Sliding || string.IsNullOrWhiteSpace(bc.Zone))
                        continue;

                    string nset = GmshFemMesher.SanitizeSetName("N_" + bc.Zone);
                    double[] normal = NormalizeVector(bc.SlideNormal, fallback: new[] { 0.0, 0.0, 1.0 });
                    bool oblique = !TryGetAxisAlignedDof(normal, out int axisDof);
                    constraints[k].Add((nset, oblique ? 1 : axisDof));

                    if (zoneNormals.TryGetValue(nset, out var first))
                    {
                        double dot = first.Normal[0] * normal[0] + first.Normal[1] * normal[1] + first.Normal[2] * normal[2];
                        if ((oblique || first.Oblique) && Math.Abs(dot) < 1.0 - 1e-9)
                        {
                            throw new InvalidOperationException(
                                $"[CONFIG] FEM zone '{bc.Zone}' has Sliding supports with different normals, at least one of them oblique. "
                                + "CalculiX allows one local coordinate system per node; use separate zones or axis-aligned normals.");
                        }
                        continue;
                    }

                    zoneNormals[nset] = (normal, oblique);
                    if (!oblique) continue;

                    double[] e2 = BuildOrthogonalUnitVector(normal);
                    sb.AppendLine($"*TRANSFORM, NSET={nset}, TYPE=R");
                    sb.AppendLine(Invariant($"{normal[0]:G12}, {normal[1]:G12}, {normal[2]:G12}, {e2[0]:G12}, {e2[1]:G12}, {e2[2]:G12}"));
                }
            }
            return constraints;
        }

        private static void WriteCouplings(StringBuilder sb, IReadOnlyList<FemDistributingCoupling> couplings, FemMeshMeta meta)
        {
            if (couplings.Count == 0) return;

            sb.AppendLine($"*NODE, NSET={ReferenceNodeSetName}");
            foreach (FemDistributingCoupling c in couplings)
                sb.AppendLine(Invariant($"{c.RefNodeId}, {c.ReferencePointMm[0]:G12}, {c.ReferencePointMm[1]:G12}, {c.ReferencePointMm[2]:G12}"));

            foreach (FemDistributingCoupling c in couplings)
            {
                if (!meta.ZoneCouplingFaces.TryGetValue(c.Zone, out List<FemZoneFace>? faces) || faces.Count == 0)
                    throw new InvalidOperationException($"[CONFIG] FEM Moment/RemoteForce zone '{c.Zone}' has no meshed faces to couple. Widen the zone.");

                sb.AppendLine(Invariant($"*SURFACE, NAME=SURF_COUP_{c.Index}, TYPE=ELEMENT"));
                foreach (FemZoneFace face in faces)
                    sb.AppendLine(Invariant($"{face.ElementId}, {face.FaceLabel}"));
                // ccx 2.21 takes the type from the *DISTRIBUTING card and ignores TYPE= with a warning (see FemPhysicsGates.ScanSolverLog).
                sb.AppendLine(Invariant($"*COUPLING, CONSTRAINT NAME=COUP_{c.Index}, REF NODE={c.RefNodeId}, SURFACE=SURF_COUP_{c.Index}, TYPE=DISTRIBUTING"));
                // DOFs 1-6: without 4-6 the applied moments would not be coupled.
                sb.AppendLine("*DISTRIBUTING");
                sb.AppendLine("1, 6");
            }
            sb.AppendLine();
        }

        private static void WriteLoadCaseSupportSets(StringBuilder sb, IReadOnlyList<FemLoadCaseSpec> loadCases, string?[] supportSets, FemMeshMeta meta)
        {
            for (int k = 0; k < loadCases.Count; k++)
            {
                if (supportSets[k] == null || supportSets[k] == GmshFemMesher.SupportNodeSetName) continue;
                sb.AppendLine($"*NSET, NSET={supportSets[k]}");
                foreach (int[] line in SupportNodes(loadCases[k], meta).Chunk(10))
                    sb.AppendLine(string.Join(", ", line.Select(id => id.ToString(CultureInfo.InvariantCulture))));
            }
        }

        private static void WriteStep(
            StringBuilder sb,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<(string NsetName, int Dof)> sliding,
            string? supportSet,
            IReadOnlyList<FemDistributingCoupling> couplings,
            FemMeshMeta meta,
            FemEquationSolver solver,
            bool multiLoad,
            bool outputIntegrationPointStress,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures)
        {
            // Without OP=NEW the supports and loads of the previous step stay active. Every card is therefore written in
            // every step of a multi-load deck, even without data lines (checked with ccx 2.21).
            string op = multiLoad ? ", OP=NEW" : "";

            sb.AppendLine("*STEP");
            sb.AppendLine(StaticCard(solver));

            // Displacement boundary conditions (*BOUNDARY)
            if (multiLoad || loadCase.BoundaryConditions.Exists(bc => bc.IsSupport))
            {
                sb.AppendLine("*BOUNDARY" + op);
                foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
                {
                    if (string.IsNullOrWhiteSpace(bc.Zone)) continue;
                    if (bc.Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned)
                        sb.AppendLine($"{GmshFemMesher.SanitizeSetName("N_" + bc.Zone)}, 1, 3, 0.0");
                }
                foreach (var (nset, dof) in sliding)
                    sb.AppendLine(Invariant($"{nset}, {dof}, {dof}, 0.0"));
            }

            // Concentrated loads (*CLOAD): TotalForce on the zone nodes (consistent surface integration weights),
            // RemoteForce / Moment on the reference nodes (DOFs 1-3 in N, 4-6 in N·mm)
            Dictionary<int, (double Fx, double Fy, double Fz)> nodalLoads = ComputeTotalForceNodalLoads(loadCase, meta);
            List<(int Node, double[] Load)> referenceLoads = ComputeReferenceNodeLoads(loadCase, couplings, meta);
            if (multiLoad || nodalLoads.Count > 0 || referenceLoads.Count > 0)
            {
                sb.AppendLine("*CLOAD" + op);
                foreach (var (nodeId, (fx, fy, fz)) in nodalLoads.OrderBy(k => k.Key))
                    WriteCload(sb, nodeId, new[] { fx, fy, fz });
                foreach (var (nodeId, load) in referenceLoads)
                    WriteCload(sb, nodeId, load);
            }

            // Distributed surface pressure (*DSLOAD)
            List<FemBoundaryConditionSpec> pressureBcs = loadCase.BoundaryConditions
                .Where(bc => bc.Type == FemBoundaryConditionType.Pressure && !string.IsNullOrWhiteSpace(bc.Zone))
                .ToList();
            if (multiLoad || pressureBcs.Count > 0)
            {
                sb.AppendLine("*DSLOAD" + op);
                WritePressureDsloadLines(sb, pressureBcs, mappedPressures);
            }

            // Body loads (*DLOAD, GRAV / CENTRIF)
            List<string> bodyLoads = BodyLoadLines(loadCase);
            if (multiLoad || bodyLoads.Count > 0)
            {
                sb.AppendLine("*DLOAD" + op);
                foreach (string line in bodyLoads)
                    sb.AppendLine(line);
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
            if (outputIntegrationPointStress)
            {
                // Opt-in unextrapolated Gauss integration-point stresses for Fem_MaxVonMisesIpMPa.
                sb.AppendLine("*EL PRINT, ELSET=EALL");
                sb.AppendLine("S");
            }
            if (supportSet != null)
            {
                // Equilibrium gate: total internal force (RF = K·u) over the union of all support nodes, global axes.
                sb.AppendLine($"*NODE PRINT, NSET={supportSet}, TOTALS=ONLY, GLOBAL=YES");
                sb.AppendLine("RF");
            }
            if (couplings.Count > 0)
            {
                // Informational only: ccx 2.21 moves the loads of a distributing reference node to the surface nodes and
                // always prints U = 0 for it. The energy gate uses FemCouplingDistribution.Motion instead.
                sb.AppendLine($"*NODE PRINT, NSET={ReferenceNodeSetName}");
                sb.AppendLine("U");
            }
            sb.AppendLine("*END STEP");
        }

        private static void WriteBoundaryCards(
            StringBuilder sb,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<(string NsetName, int Dof)> sliding,
            bool multiStep)
        {
            string op = multiStep ? ", OP=NEW" : "";
            if (multiStep || loadCase.BoundaryConditions.Exists(bc => bc.IsSupport))
            {
                sb.AppendLine("*BOUNDARY" + op);
                foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
                {
                    if (string.IsNullOrWhiteSpace(bc.Zone)) continue;
                    if (bc.Type is FemBoundaryConditionType.Fixed or FemBoundaryConditionType.Pinned)
                        sb.AppendLine($"{GmshFemMesher.SanitizeSetName("N_" + bc.Zone)}, 1, 3, 0.0");
                }
                foreach (var (nset, dof) in sliding)
                    sb.AppendLine(Invariant($"{nset}, {dof}, {dof}, 0.0"));
            }
        }

        private static void WriteBucklingStep(
            StringBuilder sb,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<(string NsetName, int Dof)> sliding,
            IReadOnlyList<FemDistributingCoupling> couplings,
            FemMeshMeta meta,
            FemEquationSolver solver,
            int modeCount,
            bool multiStep,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures)
        {
            string op = multiStep ? ", OP=NEW" : "";
            sb.AppendLine("*STEP");
            sb.AppendLine("*BUCKLE" + EigenSolverSuffix(solver));
            sb.AppendLine(Invariant($"{modeCount}"));

            WriteBoundaryCards(sb, loadCase, sliding, multiStep);

            // CalculiX 2.21 *BUCKLE solves the perturbation eigenproblem for the loads declared inside the *BUCKLE step.
            Dictionary<int, (double Fx, double Fy, double Fz)> nodalLoads = ComputeTotalForceNodalLoads(loadCase, meta);
            List<(int Node, double[] Load)> referenceLoads = ComputeReferenceNodeLoads(loadCase, couplings, meta);
            if (multiStep || nodalLoads.Count > 0 || referenceLoads.Count > 0)
            {
                sb.AppendLine("*CLOAD" + op);
                foreach (var (nodeId, (fx, fy, fz)) in nodalLoads.OrderBy(k => k.Key))
                    WriteCload(sb, nodeId, new[] { fx, fy, fz });
                foreach (var (nodeId, load) in referenceLoads)
                    WriteCload(sb, nodeId, load);
            }

            List<FemBoundaryConditionSpec> pressureBcs = loadCase.BoundaryConditions
                .Where(bc => bc.Type == FemBoundaryConditionType.Pressure && !string.IsNullOrWhiteSpace(bc.Zone))
                .ToList();
            if (multiStep || pressureBcs.Count > 0)
            {
                sb.AppendLine("*DSLOAD" + op);
                WritePressureDsloadLines(sb, pressureBcs, mappedPressures);
            }

            List<string> bodyLoads = BodyLoadLines(loadCase);
            if (multiStep || bodyLoads.Count > 0)
            {
                sb.AppendLine("*DLOAD" + op);
                foreach (string line in bodyLoads)
                    sb.AppendLine(line);
            }

            sb.AppendLine("*NODE FILE");
            sb.AppendLine("U");
            sb.AppendLine("*END STEP");
        }

        private static void WriteFrequencyStep(
            StringBuilder sb,
            FemLoadCaseSpec loadCase,
            IReadOnlyList<(string NsetName, int Dof)> sliding,
            FemEquationSolver solver,
            int modeCount,
            bool multiStep)
        {
            sb.AppendLine("*STEP");
            sb.AppendLine("*FREQUENCY" + EigenSolverSuffix(solver));
            sb.AppendLine(Invariant($"{modeCount}"));

            WriteBoundaryCards(sb, loadCase, sliding, multiStep);

            // Clear any loads carried over from earlier *STATIC/*BUCKLE steps; in particular, CalculiX ARPACK rejects
            // active *DLOAD (GRAV/CENTRIF) in *FREQUENCY steps.
            if (multiStep)
            {
                sb.AppendLine("*CLOAD, OP=NEW");
                sb.AppendLine("*DSLOAD, OP=NEW");
                sb.AppendLine("*DLOAD, OP=NEW");
            }

            sb.AppendLine("*NODE FILE");
            sb.AppendLine("U");
            sb.AppendLine("*END STEP");
        }

        private static void WritePressureDsloadLines(
            StringBuilder sb,
            IReadOnlyList<FemBoundaryConditionSpec> pressureBcs,
            IReadOnlyDictionary<FemBoundaryConditionSpec, CfdPressureMappingResult>? mappedPressures)
        {
            foreach (FemBoundaryConditionSpec bc in pressureBcs)
            {
                if (bc.LoadSource == FemLoadSource.CfdSurfacePressureField)
                {
                    if (mappedPressures == null || !mappedPressures.TryGetValue(bc, out CfdPressureMappingResult? mapped))
                    {
                        throw new FemSolveException(
                            $"FEM Pressure BC on zone '{bc.Zone}' uses LoadSource 'CfdSurfacePressureField' but no mapped face pressures were provided to deck generation.",
                            "FemPressureFieldMissing");
                    }
                    foreach (FemMappedFacePressure face in mapped.MappedFaces)
                    {
                        string pLabel = face.FaceLabel.StartsWith("S", StringComparison.OrdinalIgnoreCase)
                            ? "P" + face.FaceLabel.Substring(1)
                            : face.FaceLabel;
                        sb.AppendLine(Invariant($"{face.ElementId}, {pLabel}, {face.PressureMPa:G12}"));
                    }
                }
                else
                {
                    sb.AppendLine(Invariant($"{GmshFemMesher.SanitizeSetName("SURF_" + bc.Zone)}, P, {bc.PressureMPa:G12}"));
                }
            }
        }

        private static List<string> BodyLoadLines(FemLoadCaseSpec loadCase)
        {
            var lines = new List<string>();
            if (loadCase.GravityMmS2 is { Length: 3 } g)
            {
                double gMag = FemOptions.Norm(g);
                if (gMag > 1e-12)
                    lines.Add(Invariant($"EALL, GRAV, {gMag:G12}, {g[0] / gMag:G12}, {g[1] / gMag:G12}, {g[2] / gMag:G12}"));
            }
            if (loadCase.Centrifugal is { Rpm: > 0.0 } rot)
            {
                // ω² [(rad/s)²], point on the axis, unit direction vector (not a second point on the axis)
                double[] o = rot.AxisOriginMm, n = rot.GetUnitAxis();
                lines.Add(Invariant($"EALL, CENTRIF, {rot.ComputeOmegaSquared():G12}, {o[0]:G12}, {o[1]:G12}, {o[2]:G12}, {n[0]:G12}, {n[1]:G12}, {n[2]:G12}"));
            }
            return lines;
        }

        private static void WriteCload(StringBuilder sb, int nodeId, double[] components)
        {
            for (int d = 0; d < components.Length; d++)
            {
                if (Math.Abs(components[d]) > 1e-15)
                    sb.AppendLine(Invariant($"{nodeId}, {d + 1}, {components[d]:G12}"));
            }
        }

        /// <summary>Resultant [Fx, Fy, Fz (N), Mx, My, Mz (N·mm)] of the load case on every loaded reference node.</summary>
        private static List<(int Node, double[] Load)> ComputeReferenceNodeLoads(
            FemLoadCaseSpec loadCase, IReadOnlyList<FemDistributingCoupling> couplings, FemMeshMeta meta)
        {
            var loads = new List<(int Node, double[] Load)>();
            foreach (FemDistributingCoupling coupling in couplings)
            {
                double[]? sum = null;
                foreach (FemCouplingLoad load in coupling.Loads.Where(l => l.LoadCase == loadCase.Name))
                {
                    sum ??= new double[6];
                    (double[] force, double[] momentNmm) = CouplingLoad(load.BoundaryCondition);
                    for (int d = 0; d < 3; d++)
                    {
                        sum[d] += force[d];
                        sum[3 + d] += momentNmm[d];
                    }
                }
                if (sum != null) loads.Add((coupling.RefNodeId, sum));
            }
            return loads;
        }

        /// <summary>Force (N) and moment (N·mm) of a <c>RemoteForce</c> or <c>Moment</c> at its reference point.</summary>
        internal static (double[] ForceN, double[] MomentNmm) CouplingLoad(FemBoundaryConditionSpec bc)
            => bc.Type switch
            {
                FemBoundaryConditionType.RemoteForce when bc.ForceN is { Length: 3 } f => (f, new double[3]),
                FemBoundaryConditionType.Moment when bc.MomentNm is { Length: 3 } m => (new double[3], new[] { m[0] * 1000.0, m[1] * 1000.0, m[2] * 1000.0 }),
                _ => throw new InvalidOperationException(
                    $"[CONFIG] FEM {bc.Type} BC on zone '{bc.Zone}' requires {(bc.Type == FemBoundaryConditionType.Moment ? "MomentNm = [Mx, My, Mz]" : "ForceN = [Fx, Fy, Fz]")}.")
            };

        /// <summary>
        /// Nodal forces (N) written as <c>*CLOAD</c> for all TotalForce BCs of a single load case: the zone's consistent
        /// area weights (sum = 1) times the total force vector.
        /// </summary>
        public static Dictionary<int, (double Fx, double Fy, double Fz)> ComputeTotalForceNodalLoads(FemOptions options, FemMeshMeta meta)
            => ComputeTotalForceNodalLoads(options.GetEffectiveLoadCases()[0], meta);

        /// <inheritdoc cref="ComputeTotalForceNodalLoads(FemOptions, FemMeshMeta)"/>
        public static Dictionary<int, (double Fx, double Fy, double Fz)> ComputeTotalForceNodalLoads(FemLoadCaseSpec loadCase, FemMeshMeta meta)
        {
            var nodalLoads = new Dictionary<int, (double Fx, double Fy, double Fz)>();
            foreach (FemBoundaryConditionSpec bc in loadCase.BoundaryConditions)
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

        private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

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

        /// <summary>
        /// Builds a deterministic right-handed orthonormal basis <c>(e1, e2, e3)</c> where <c>e3 = normalize(buildDirection)</c>,
        /// <c>e1 = normalize(aux × e3)</c>, and <c>e2 = e3 × e1</c>. For <c>[0, 0, 1]</c> this yields the canonical basis
        /// <c>e1 = [1, 0, 0]</c>, <c>e2 = [0, 1, 0]</c>, <c>e3 = [0, 0, 1]</c>.
        /// </summary>
        internal static (double[] E1, double[] E2, double[] E3) BuildMaterialOrientationBasis(double[] buildDirection)
        {
            double[] e3 = NormalizeVector(buildDirection, fallback: new[] { 0.0, 0.0, 1.0 });
            double[] aux = Math.Abs(e3[1]) < 0.9 ? new[] { 0.0, 1.0, 0.0 } : new[] { 1.0, 0.0, 0.0 };

            // e1 = normalize(aux x e3)
            double[] rawE1 =
            {
                aux[1] * e3[2] - aux[2] * e3[1],
                aux[2] * e3[0] - aux[0] * e3[2],
                aux[0] * e3[1] - aux[1] * e3[0]
            };
            double lenE1 = Math.Sqrt(rawE1[0] * rawE1[0] + rawE1[1] * rawE1[1] + rawE1[2] * rawE1[2]);
            double[] e1 = { rawE1[0] / lenE1, rawE1[1] / lenE1, rawE1[2] / lenE1 };

            // e2 = e3 x e1 (already unit length because e3 and e1 are orthonormal)
            double[] e2 =
            {
                e3[1] * e1[2] - e3[2] * e1[1],
                e3[2] * e1[0] - e3[0] * e1[2],
                e3[0] * e1[1] - e3[1] * e1[0]
            };

            return (e1, e2, e3);
        }
    }
}
