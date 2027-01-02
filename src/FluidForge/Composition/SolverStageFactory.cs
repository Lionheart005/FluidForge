using System;
using System.Collections.Generic;
using System.Linq;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;

namespace FluidForge.Composition
{
    /// <summary>
    /// Declarative factory constructing <see cref="SolverStage"/> instances from
    /// <see cref="StageConfigDto"/> entries in <c>simulation.json</c>.
    /// Supports <c>OpenFoam</c>, <c>Su2</c>, and <c>Su2_2D</c> out of the box and allows
    /// registering additional solvers (e.g., structural/FEA solvers) via <see cref="Register"/>.
    /// </summary>
    public sealed class SolverStageFactory : ISolverStageFactory
    {
        private readonly Dictionary<string, Func<ProjectContext, StageConfigDto, SolverStage>> _builders =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Default factory pre-registered with built-in FluidForge solvers.</summary>
        public static SolverStageFactory Default { get; } = CreateDefault();

        /// <inheritdoc />
        public IReadOnlyCollection<string> RegisteredSolvers => _builders.Keys.ToList().AsReadOnly();

        /// <inheritdoc />
        public bool CanResolve(string solverName)
            => !string.IsNullOrWhiteSpace(solverName) && _builders.ContainsKey(solverName.Trim());

        /// <summary>
        /// Registers or replaces a stage builder for <paramref name="solverName"/>.
        /// </summary>
        public void Register(string solverName, Func<ProjectContext, StageConfigDto, SolverStage> builder)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(solverName);
            ArgumentNullException.ThrowIfNull(builder);
            _builders[solverName.Trim()] = builder;
        }

        /// <inheritdoc />
        public SolverStage[] BuildStages(ProjectContext context, IReadOnlyList<StageConfigDto> stageConfigs)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(stageConfigs);

            if (stageConfigs.Count == 0)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} 'Stages' list in simulation.json must contain at least one stage.");
            }

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stages = new SolverStage[stageConfigs.Count];

            for (int i = 0; i < stageConfigs.Count; i++)
            {
                StageConfigDto dto = stageConfigs[i]
                    ?? throw new InvalidOperationException($"{OutputConventions.ConfigTag} Stages[{i}] is null.");

                string stageId = (dto.Id ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(stageId) && !seenIds.Add(stageId))
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Duplicate stage Id '{stageId}' in simulation.json 'Stages'.");
                }

                if (!string.IsNullOrWhiteSpace(dto.ReuseMeshFromStageId)
                    && !seenIds.Contains(dto.ReuseMeshFromStageId.Trim()))
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Stage '{stageId}' references ReuseMeshFromStageId "
                        + $"'{dto.ReuseMeshFromStageId}', which is not defined by an earlier stage.");
                }

                string solverKey = (dto.Solver ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(solverKey) || !_builders.TryGetValue(solverKey, out var builder))
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} Unknown solver '{dto.Solver}' in stage '{stageId}'. "
                        + $"Registered solvers: {string.Join(", ", RegisteredSolvers)}.");
                }

                SolverStage built = builder(context, dto);
                stages[i] = built with
                {
                    Id = stageId,
                    ExplicitMetricPrefix = dto.MetricPrefix,
                    ReuseMeshFromStageId = string.IsNullOrWhiteSpace(dto.ReuseMeshFromStageId) ? null : dto.ReuseMeshFromStageId.Trim(),
                    RefinementFactorMultiplier = dto.RefinementFactorMultiplier,
                    RefinementFactorOverride = dto.RefinementFactorOverride,
                    MaxSolverIterationsOverride = dto.MaxSolverIterationsOverride,
                    InputGeometryArtifactKey = string.IsNullOrWhiteSpace(dto.InputGeometry)
                        ? OutputConventions.PrimaryGeometryArtifactKey
                        : dto.InputGeometry.Trim(),
                    InputFieldArtifactKey = string.IsNullOrWhiteSpace(dto.InputField) ? null : dto.InputField.Trim(),
                    Gate = dto.Gate,
                    Calibrate = dto.Calibrate,
                    InheritCalibration = dto.InheritCalibration
                };
            }

            return stages;
        }

        public static SolverStageFactory CreateDefault()
        {
            var factory = new SolverStageFactory();
            factory.Register("OpenFoam", BuildOpenFoamStage);
            factory.Register("Su2", BuildSu23DStage);
            factory.Register("Su2_2D", BuildSu22DStage);
            factory.Register("CalculiX", BuildCalculixFemStage);
            factory.Register("Fem", BuildCalculixFemStage);
            return factory;
        }

        private static SolverStage BuildCalculixFemStage(ProjectContext context, StageConfigDto dto)
        {
            string solverConfigName = ResolveSolverConfigName(dto.SolverConfigFile, "fem");
            string sectionName = BuildSectionName(dto.Id, solverConfigName);
            var options = context.LoadSolverOptions<FemOptions>(
                solverConfigName,
                dto.SolverOverrides,
                sectionName,
                presetOverride: dto.Preset);
            foreach (string warning in options.Validate())
                ReportOnce(warning);
            var femMesher = new GmshFemMesher(options);
            return new SolverStage(femMesher, new CalculixSolver(options) { AdaptiveRemesher = femMesher });
        }

        private static SolverStage BuildOpenFoamStage(ProjectContext context, StageConfigDto dto)
        {
            string solverConfigName = ResolveSolverConfigName(dto.SolverConfigFile, "openfoam");
            string sectionName = BuildSectionName(dto.Id, solverConfigName);
            var options = context.LoadSolverOptions<OpenFoamOptions>(
                solverConfigName,
                dto.SolverOverrides,
                sectionName,
                presetOverride: dto.Preset);
            return new SolverStage(new OpenFoamSnappyMesher(options), new OpenFoamSimpleSolver(options));
        }

        private static SolverStage BuildSu23DStage(ProjectContext context, StageConfigDto dto)
        {
            string solverConfigName = ResolveSolverConfigName(dto.SolverConfigFile, "su2");
            string sectionName = BuildSectionName(dto.Id, solverConfigName);
            var su2Options = context.LoadSolverOptions<Su2SolverOptions>(
                solverConfigName,
                dto.SolverOverrides,
                sectionName,
                presetOverride: dto.Preset);
            var gmshOptions = context.LoadSolverOptions<GmshMesherOptions>(
                "gmsh",
                inlineOverrides: null,
                sectionNameOverride: BuildSectionName(dto.Id, "gmsh"),
                presetOverride: dto.Preset);

            SymmetryAxis su2Sym = StlHalfClipper.ParseConfigValue(su2Options.SymmetryPlane);
            SymmetryAxis gmshSym = StlHalfClipper.ParseConfigValue(gmshOptions.SymmetryPlane);
            if (su2Sym != SymmetryAxis.None && gmshSym != SymmetryAxis.None && su2Sym != gmshSym)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ConfigTag} Conflicting SymmetryPlane settings in stage '{dto.Id}': "
                    + $"gmsh specifies '{gmshOptions.SymmetryPlane}', while su2 specifies '{su2Options.SymmetryPlane}'.");
            }
            if (gmshSym != SymmetryAxis.None && su2Sym == SymmetryAxis.None)
                su2Options.SymmetryPlane = gmshOptions.SymmetryPlane;
            else if (su2Sym != SymmetryAxis.None && gmshSym == SymmetryAxis.None)
                gmshOptions.SymmetryPlane = su2Options.SymmetryPlane;

            FlowConditions flow = FlowConditions.From(context.Simulation, su2Options);
            return new SolverStage(new GmshCfdMesher(gmshOptions, flow), new Su2Solver(su2Options, flow));
        }

        private static SolverStage BuildSu22DStage(ProjectContext context, StageConfigDto dto)
        {
            string solverConfigName = ResolveSolverConfigName(dto.SolverConfigFile, "su2");
            string sectionName = BuildSectionName(dto.Id, solverConfigName);
            var su2Options = context.LoadSolverOptions<Su2SolverOptions>(
                solverConfigName,
                dto.SolverOverrides,
                sectionName,
                presetOverride: dto.Preset);
            if (su2Options.Dimensions != 2)
                su2Options.Dimensions = 2;

            var gmshOptions = context.LoadSolverOptions<Gmsh2DMesherOptions>(
                "gmsh",
                inlineOverrides: null,
                sectionNameOverride: BuildSectionName(dto.Id, "gmsh"),
                presetOverride: dto.Preset);

            FlowConditions flow = FlowConditions.From(context.Simulation, su2Options);
            return new SolverStage(new Gmsh2DMesher(gmshOptions, flow), new Su2Solver(su2Options, flow));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ReportedWarnings = new();

        private static void ReportOnce(string warning)
        {
            if (ReportedWarnings.TryAdd(warning, true))
                Console.WriteLine(warning);
        }

        private static string ResolveSolverConfigName(string? solverConfigFile, string defaultName)
        {
            if (string.IsNullOrWhiteSpace(solverConfigFile))
                return defaultName;

            string normalized = solverConfigFile.Trim().Replace('\\', '/');
            if (normalized.StartsWith("solvers/", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring("solvers/".Length);
            if (normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(0, normalized.Length - ".json".Length);

            return string.IsNullOrWhiteSpace(normalized) ? defaultName : normalized;
        }

        private static string BuildSectionName(string? stageId, string solverConfigName)
        {
            string relativeFile = $"solvers/{solverConfigName}.json";
            return string.IsNullOrWhiteSpace(stageId)
                ? relativeFile
                : $"stages/{stageId.Trim()}/{relativeFile}";
        }
    }
}
