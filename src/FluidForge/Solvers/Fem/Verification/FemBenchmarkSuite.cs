using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluidForge.Core;

namespace FluidForge.Solvers.Fem.Verification
{
    /// <summary>One verified quantity of a benchmark run.</summary>
    public sealed record FemBenchmarkCheck(
        string Quantity,
        double Value,
        double Reference,
        double RelativeError,
        double Tolerance,
        bool Pass,
        string Note = "");

    /// <summary>Outcome of one benchmark at one preset.</summary>
    public sealed record FemBenchmarkOutcome(
        string Benchmark,
        string Preset,
        string Reference,
        bool Pass,
        IReadOnlyList<FemBenchmarkCheck> Checks,
        IReadOnlyDictionary<string, double> Metrics,
        string? Error);

    /// <summary>
    /// Phase 5.1 WP9 FEM verification benchmark suite (real Gmsh + CalculiX). Every case is run with the preset's
    /// own settings (no per-case numerical overrides; only geometry, material, loads and supports are defined by the
    /// case). Results go to a machine-readable <c>verification-report.json</c>.
    /// Reproduce with: <c>dotnet run --project src/FluidForge -- --verify-fem [--preset Fem:Structural:StandardFine] [--case Name] [--out dir]</c>
    /// (former names <c>Fem:StaticLinear:*</c> are accepted as aliases).
    /// </summary>
    public static class FemBenchmarkSuite
    {
        public static readonly string[] Presets =
        {
            "Fem:Structural:StandardFine",
            "Fem:Structural:Medium",
            "Fem:Structural:FastAndDirty"
        };

        /// <summary>Documented accuracy per preset (relative error on deflection/compliance and stress at the reference point).</summary>
        public static double ToleranceFor(string preset) => SimulationPresets.CanonicalName(preset) switch
        {
            var p when p.EndsWith("StandardFine", StringComparison.OrdinalIgnoreCase) => 0.02,
            var p when p.EndsWith("Medium", StringComparison.OrdinalIgnoreCase) => 0.05,
            _ => 0.15
        };

        public static bool IsStandardFine(string preset) => SimulationPresets.CanonicalName(preset).EndsWith("StandardFine", StringComparison.OrdinalIgnoreCase);

        public const string Material = "AlSi10Mg_LPBF_StressRelieved";

        public static IReadOnlyList<string> CaseNames { get; } = new[]
        {
            "Cantilever", "ThinStrut", "ScaleInvariance", "ThickCylinderLame", "ThinTubePressure",
            "NafemsLE1", "NafemsLE10", "PlateWithHole", "KirschSmallHole", "PlateWithHole3D",
            "LBracketSharp", "LBracketFillet", "UnderConstrained"
        };

        /// <summary>Runs the selected cases for the selected presets.</summary>
        public static List<FemBenchmarkOutcome> Run(
            IEnumerable<string> presets,
            IEnumerable<string> cases,
            string workDir,
            Action<string>? log = null,
            int threads = 4)
        {
            var outcomes = new List<FemBenchmarkOutcome>();
            foreach (string preset in presets)
            {
                foreach (string name in cases)
                {
                    log?.Invoke($"[VERIFY] {name} @ {preset} ...");
                    FemBenchmarkOutcome outcome = RunCase(name, preset, Path.Combine(workDir, Sanitize(preset), name), threads);
                    outcomes.Add(outcome);
                    log?.Invoke(Describe(outcome));
                }
            }
            return outcomes;
        }

        public static string Describe(FemBenchmarkOutcome o)
        {
            var lines = new List<string> { $"[VERIFY] {(o.Pass ? "PASS" : "FAIL")} {o.Benchmark} @ {o.Preset}{(o.Error != null ? " -- " + o.Error : "")}" };
            foreach (FemBenchmarkCheck c in o.Checks)
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture,
                    "           {0,-5} {1}: value={2:G6} ref={3:G6} err={4:+0.00%;-0.00%} tol={5:0.0%} {6}",
                    c.Pass ? "ok" : "FAIL", c.Quantity, c.Value, c.Reference, c.RelativeError, c.Tolerance, c.Note));
            }
            if (o.Metrics.TryGetValue("Fem_Elements", out double el))
                lines.Add($"           elements={el:N0}, h={o.Metrics.GetValueOrDefault("Fem_TargetElementSizeMm"):G4} mm, t_min={o.Metrics.GetValueOrDefault("Fem_MinWallThicknessMm"):G4} mm");
            return string.Join(Environment.NewLine, lines);
        }

        public static void WriteReport(string path, IReadOnlyList<FemBenchmarkOutcome> outcomes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var rows = outcomes.SelectMany(o => o.Checks.Select(c => new
            {
                benchmark = o.Benchmark,
                preset = o.Preset,
                reference = o.Reference,
                quantity = c.Quantity,
                value = c.Value,
                referenceValue = c.Reference,
                error = c.RelativeError,
                tolerance = c.Tolerance,
                pass = c.Pass,
                note = c.Note
            })).ToList();
            var report = new
            {
                generatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                command = "dotnet run --project src/FluidForge -- --verify-fem",
                summary = outcomes.Select(o => new
                {
                    benchmark = o.Benchmark,
                    preset = o.Preset,
                    pass = o.Pass,
                    error = o.Error,
                    metrics = o.Metrics
                }),
                results = rows
            };
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }

        private static string Sanitize(string s) => s.Replace(':', '_');

        // ------------------------------------------------------------------------------------------------
        // Case dispatch
        // ------------------------------------------------------------------------------------------------

        public static FemBenchmarkOutcome RunCase(string name, string preset, string dir, int threads = 4)
        {
            Directory.CreateDirectory(dir);
            try
            {
                return name switch
                {
                    "Cantilever" => Cantilever(preset, dir, threads, "Cantilever", 100, 10, 10, 100, 1.0),
                    "ThinStrut" => Cantilever(preset, dir, threads, "ThinStrut", 100, 4, 2, 2, 1.0),
                    "ScaleInvariance" => ScaleInvariance(preset, dir, threads),
                    "ThickCylinderLame" => PressurizedCylinder(preset, dir, threads, "ThickCylinderLame", 20, 35, 40, 10.0),
                    "ThinTubePressure" => PressurizedCylinder(preset, dir, threads, "ThinTubePressure", 30, 32, 40, 2.0),
                    "NafemsLE1" => NafemsLE1(preset, dir, threads),
                    "NafemsLE10" => NafemsLE10(preset, dir, threads),
                    "PlateWithHole" => PlateWithHole(preset, dir, threads),
                    "KirschSmallHole" => PlateWithHole(preset, dir, threads, "KirschSmallHole", r: 5),
                    "PlateWithHole3D" => PlateWithHole3D(preset, dir, threads),
                    "LBracketSharp" => LBracket(preset, dir, threads, sharp: true),
                    "LBracketFillet" => LBracket(preset, dir, threads, sharp: false),
                    "UnderConstrained" => UnderConstrained(preset, dir, threads),
                    _ => throw new ArgumentException($"Unknown FEM benchmark '{name}'. Known: {string.Join(", ", CaseNames)}.")
                };
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                return new FemBenchmarkOutcome(name, preset, "", false, Array.Empty<FemBenchmarkCheck>(),
                    new Dictionary<string, double>(), $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Shared runner
        // ------------------------------------------------------------------------------------------------

        public sealed record CaseRun(
            ModelRecord Record,
            FemCaseResult Result,
            FemCaseResult? Coarse,
            IReadOnlyDictionary<string, float> MeshMetrics,
            FemOptions Options);

        private static readonly System.Threading.AsyncLocal<Action<FemOptions>?> OptionsOverride = new();

        /// <summary>
        /// WP 7.5-FEM.4: applies <paramref name="configure"/> to the preset options of every case solved in the current async
        /// flow until the returned scope is disposed (e.g. <c>Adaptation.Enabled = true</c> for the AMR benchmarks).
        /// </summary>
        public static IDisposable WithOptions(Action<FemOptions> configure)
        {
            Action<FemOptions>? previous = OptionsOverride.Value;
            OptionsOverride.Value = configure;
            return new Scope(() => OptionsOverride.Value = previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly Action _dispose;
            public Scope(Action dispose) => _dispose = dispose;
            public void Dispose() => _dispose();
        }

        public static FemOptions LoadPresetOptions(string preset)
        {
            PresetDefinition def = SimulationPresets.Resolve(preset)
                ?? throw new ArgumentException($"Unknown preset '{preset}'.");
            return JsonConfigLoader.LoadWithPresetCore(new FemOptions(), def.Name, def.GetSolverOverrides("solvers/fem.json"), printOrigins: false).Value;
        }

        public static CaseRun Solve(
            string preset,
            string dir,
            IReadOnlyList<StlTriangle> stl,
            IReadOnlyList<BoundaryZoneSpec> zones,
            IReadOnlyList<FemBoundaryConditionSpec> bcs,
            int threads,
            FemMaterialOptions? material = null,
            bool outputIntegrationPointStress = false)
        {
            FemOptions options = LoadPresetOptions(preset);
            options.Material = material ?? new FemMaterialOptions { Preset = Material };
            options.GravityMmS2 = null;
            options.Threads = threads;
            // WP 7.5-FEM.1: the benchmark evaluates the in-memory parse result only; job.frd, mesh.msh and the raw ccx
            // files are removed after fem_summary.json is written (fields stay available in the compressed job.vtu).
            options.KeepRawFrd = false;
            options.KeepMeshIntermediates = false;
            options.OutputIntegrationPointStress = outputIntegrationPointStress;
            options.BoundaryConditions = bcs.ToList();
            OptionsOverride.Value?.Invoke(options);
            options.Validate();

            string stlPath = Path.Combine(dir, "geometry.stl");
            StlWriter.WriteBinary(stlPath, stl.ToList());
            var geo = new GeometryResult { StlPath = stlPath, MeshUnit = "mm" };
            geo.BoundaryZones.AddRange(zones);

            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options) { AdaptiveRemesher = mesher };
            var sim = SimulationConfig.CreateDefault();
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, sim, 1.0f, dir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, sim, dir);
            return new CaseRun(record, solver.LastResult!, solver.LastCoarseResult, new Dictionary<string, float>(mesher.LastMeshMetrics), options);
        }

        private static FemBenchmarkCheck Check(string quantity, double value, double reference, double tol, string note = "")
        {
            double err = Math.Abs(reference) > 1e-300 ? (value - reference) / Math.Abs(reference) : value;
            return new FemBenchmarkCheck(quantity, value, reference, err, tol, Math.Abs(err) <= tol, note);
        }

        /// <summary>Peak check: the reported peak must not hide the critical section (value ≥ (1 − tol) · reference).</summary>
        private static FemBenchmarkCheck ConservativeCheck(string quantity, double value, double reference, double tol, string note = "")
        {
            double err = (value - reference) / Math.Abs(reference);
            return new FemBenchmarkCheck(quantity, value, reference, err, tol, err >= -tol, note == "" ? "conservative: value >= (1 - tol) * reference" : note);
        }

        private static FemBenchmarkCheck BoolCheck(string quantity, bool ok, double value, double reference, string note)
            => new(quantity, value, reference, ok ? 0.0 : 1.0, 0.0, ok, note);

        private static Dictionary<string, double> Metrics(CaseRun run)
        {
            var m = run.Record.PassiveParameters.Where(kv => kv.Key.StartsWith("Fem_", StringComparison.Ordinal))
                .ToDictionary(kv => kv.Key, kv => (double)kv.Value);
            foreach (var kv in run.MeshMetrics)
                m.TryAdd(kv.Key, kv.Value);
            return m;
        }

        /// <summary>Physics gates every successful benchmark must also pass (equilibrium, energy, convergence).</summary>
        private static IEnumerable<FemBenchmarkCheck> GateChecks(CaseRun run, string preset)
        {
            var p = run.Record.PassiveParameters;
            if (p.TryGetValue("Fem_EquilibriumError", out float eq))
            {
                // Same tolerance as the production gate (FemPhysicsGates): 1e-3 for the direct solver, 1e-2 for the
                // preconditioned CG used above 300 k equations (its residual is a solver tolerance, not a model error;
                // PCG vs. SPOOLES on the Lamé cylinder: energy 6e-7, nodal von Mises within 0.16 %).
                bool iterative = p.TryGetValue("Fem_IterativeSolver", out float it) && it >= 0.5f;
                double tol = iterative ? FemPhysicsGates.IterativeEquilibriumTolerance : FemPhysicsGates.EquilibriumTolerance;
                yield return new FemBenchmarkCheck(
                    iterative ? "Equilibrium |ΣRF+ΣF|/|F| (iterative solver)" : "Equilibrium |ΣRF+ΣF|/|F|",
                    eq, 0.0, eq, tol, eq <= tol);
            }
            if (p.TryGetValue("Fem_EnergyError", out float en))
                yield return new FemBenchmarkCheck("Energy |½fᵀu−U|/U", en, 0.0, en, 0.01, en <= 0.01);
            if (IsStandardFine(preset))
            {
                bool has = p.TryGetValue("Fem_MeshConverged", out float conv);
                yield return BoolCheck("Fem_MeshConverged", has && conv >= 0.5f, has ? conv : double.NaN, 1.0,
                    has ? $"Δcompliance={p.GetValueOrDefault("Fem_MeshDeltaCompliance"):P2}, Δdisp={p.GetValueOrDefault("Fem_MeshDeltaDisplacement"):P2}" : "convergence check did not run");
            }
        }

        private static FemBenchmarkOutcome Outcome(string name, string preset, string reference, CaseRun? run, List<FemBenchmarkCheck> checks)
        {
            if (run != null) checks.AddRange(GateChecks(run, preset));
            return new FemBenchmarkOutcome(name, preset, reference, checks.All(c => c.Pass), checks,
                run != null ? Metrics(run) : new Dictionary<string, double>(), null);
        }

        // ------------------------------------------------------------------------------------------------
        // Cases
        // ------------------------------------------------------------------------------------------------

        /// <summary>
        /// Cantilever L × b × h, fixed root (x = 0), tip traction F in −z. Reference: Timoshenko beam with Cowper shear
        /// coefficient κ = 10(1+ν)/(12+11ν): δ = FL³/(3EI) + FL/(κGA); σ_xx(L/2, top) = F(L/2)(h/2)/I.
        /// </summary>
        private static FemBenchmarkOutcome Cantilever(string preset, string dir, int threads, string name, double L, double b, double h, double F, double scale)
        {
            double tol = ToleranceFor(preset);
            float s = (float)scale;
            L *= scale; b *= scale; h *= scale; F *= scale * scale; // stress-preserving scaling
            var stl = BenchmarkGeometry.Box(0, L, -b / 2, b / 2, -h / 2, h / 2);
            float planeTol = (float)(1e-3 * L);
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: planeTol),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)L, 0f, 0f), Axis: Vector3.UnitX, LengthMm: planeTol)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -F } }
            };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads);

            ResolvedFemMaterial mat = run.Options.Material.ResolveEffective();
            double E = mat.YoungsModulusMPa, nu = mat.PoissonsRatio, G = E / (2 * (1 + nu));
            double I = b * h * h * h / 12.0, A = b * h, kappa = 10 * (1 + nu) / (12 + 11 * nu);
            double delta = F * L * L * L / (3 * E * I) + F * L / (kappa * G * A);
            double sigmaMid = F * (L / 2) * (h / 2) / I;
            double sigmaRoot = F * L * (h / 2) / I;

            var sampler = new FemFieldSampler(run.Result);
            double uz = -sampler.Displacement(L, 0, 0)[2];
            double sxx = sampler.Stress(L / 2, 0, h / 2)[0];

            var checks = new List<FemBenchmarkCheck>
            {
                Check("Tip deflection u_z(L,0,0) [mm]", uz, delta, tol),
                Check("σ_xx(L/2, top fibre) [MPa]", sxx, sigmaMid, tol),
                ConservativeCheck("Fem_MaxVonMisesMPa vs nominal root stress [MPa]", run.Record.PassiveParameters["Fem_MaxVonMisesMPa"], sigmaRoot, tol)
            };
            return Outcome(name, preset, "Timoshenko beam + Cowper shear coefficient", run, checks);
        }

        /// <summary>The same cantilever at ×0.1, ×1, ×10 must give the same relative error and element count (relative sizing).</summary>
        private static FemBenchmarkOutcome ScaleInvariance(string preset, string dir, int threads)
        {
            var results = new List<(double Scale, FemBenchmarkOutcome Outcome)>();
            foreach (double s in new[] { 0.1, 1.0, 10.0 })
                results.Add((s, Cantilever(preset, Path.Combine(dir, $"x{s.ToString(CultureInfo.InvariantCulture)}"), threads, "ScaleInvariance", 100, 10, 10, 100, s)));

            if (results.Any(r => r.Outcome.Checks.Count == 0))
            {
                string err = string.Join("; ", results.Where(r => r.Outcome.Error != null).Select(r => $"x{r.Scale}: {r.Outcome.Error}"));
                return new FemBenchmarkOutcome("ScaleInvariance", preset, "", false, Array.Empty<FemBenchmarkCheck>(), new Dictionary<string, double>(), err);
            }

            FemBenchmarkOutcome baseOutcome = results.Single(r => r.Scale == 1.0).Outcome;
            double baseErr = baseOutcome.Checks[0].RelativeError;
            double baseElems = baseOutcome.Metrics.GetValueOrDefault("Fem_Elements");
            var checks = new List<FemBenchmarkCheck>();
            foreach (var (scale, o) in results)
            {
                checks.Add(new FemBenchmarkCheck($"x{scale}: deflection error − error at x1", o.Checks[0].RelativeError - baseErr, 0.0,
                    o.Checks[0].RelativeError - baseErr, 0.005, Math.Abs(o.Checks[0].RelativeError - baseErr) <= 0.005,
                    $"error at x{scale} = {o.Checks[0].RelativeError:P2}"));
                double elems = o.Metrics.GetValueOrDefault("Fem_Elements");
                double ratio = baseElems > 0 ? elems / baseElems - 1.0 : 1.0;
                checks.Add(new FemBenchmarkCheck($"x{scale}: element count / count at x1 − 1", ratio, 0.0, ratio, 0.2, Math.Abs(ratio) <= 0.2,
                    $"{elems:N0} vs {baseElems:N0} elements"));
                checks.AddRange(o.Checks.Where(c => !c.Pass).Select(c => c with { Quantity = $"x{scale}: {c.Quantity}" }));
            }
            return new FemBenchmarkOutcome("ScaleInvariance", preset, "relative sizing: same error and element count at x0.1 / x1 / x10",
                checks.All(c => c.Pass), checks, baseOutcome.Metrics, null);
        }

        /// <summary>
        /// Open-ended pressurised cylinder (quarter model, symmetry planes). Reference: Lamé (σ_z = 0):
        /// σ_θ(r_i) = p(r_o²+r_i²)/(r_o²−r_i²), σ_r(r_i) = −p, u_r(r_i) = [(1−ν)A r_i + (1+ν)B/r_i]/E with
        /// A = p r_i²/(r_o²−r_i²), B = p r_i² r_o²/(r_o²−r_i²).
        /// </summary>
        private static FemBenchmarkOutcome PressurizedCylinder(string preset, string dir, int threads, string name, double ri, double ro, double H, double p)
        {
            double tol = ToleranceFor(preset);
            var stl = BenchmarkGeometry.QuarterAnnulus(ri, ro, 0, H, 72);
            float pt = (float)(1e-3 * ro);
            // Narrow band around r_i: wide enough for the facet sagitta of the 72-segment STL (r(1-cos(pi/144)) = 2.4e-4 r),
            // narrow enough that no face of the symmetry planes or end caps has all its corners inside the zone.
            float band = (float)(2.5e-3 * ri);
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: pt),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: pt),
                new("sym_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: pt),
                new("inner_wall", BoundaryZoneRole.Load, BoundaryZoneShape.Cylinder, Origin: Vector3.Zero, Axis: Vector3.UnitZ,
                    InnerRadiusMm: (float)ri - band, RadiusMm: (float)ri + band, LengthMm: (float)H)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "sym_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 0, 1.0 } },
                new() { Zone = "inner_wall", Type = FemBoundaryConditionType.Pressure, PressureMPa = p }
            };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads);

            ResolvedFemMaterial mat = run.Options.Material.ResolveEffective();
            double E = mat.YoungsModulusMPa, nu = mat.PoissonsRatio;
            double sTheta = p * (ro * ro + ri * ri) / (ro * ro - ri * ri), sR = -p;
            double vm = Math.Sqrt(sTheta * sTheta - sTheta * sR + sR * sR);
            double A = p * ri * ri / (ro * ro - ri * ri), B = p * ri * ri * ro * ro / (ro * ro - ri * ri);
            double ur = ((1 - nu) * A * ri + (1 + nu) * B / ri) / E;

            var sampler = new FemFieldSampler(run.Result);
            double c = Math.Cos(Math.PI / 4), sn = Math.Sin(Math.PI / 4);
            // Sample just inside the inner wall at 45° (a vertex of the faceted STL, i.e. exactly on r = r_i)
            double rS = ri + 1e-4;
            double[] u = sampler.Displacement(rS * c, rS * sn, H / 2);
            double urFem = u[0] * c + u[1] * sn;
            double vmFem = sampler.VonMises(rS * c, rS * sn, H / 2);

            var checks = new List<FemBenchmarkCheck>
            {
                Check("u_r(r_i, 45°, H/2) [mm]", urFem, ur, tol),
                Check("von Mises at inner wall (45°, H/2) [MPa]", vmFem, vm, tol),
                Check("Fem_MaxVonMisesMPa vs Lamé inner-wall von Mises [MPa]", run.Record.PassiveParameters["Fem_MaxVonMisesMPa"], vm, tol),
                // Load bookkeeping: the pressure acts on exactly the inner wall (pi/2 * r_i * H; faceting changes it by 1e-4)
                Check("Pressure zone area [mm²]", run.Result.Meta.ZoneAreasMm2.GetValueOrDefault("inner_wall"), 0.5 * Math.PI * ri * H, 0.005)
            };
            return Outcome(name, preset, $"Lamé thick-walled cylinder, open ends (r_i={ri}, r_o={ro}, r/t={0.5 * (ri + ro) / (ro - ri):G3})", run, checks);
        }

        /// <summary>
        /// NAFEMS LE1 elliptic membrane (NAFEMS R0015, test LE1): plane stress, E = 210 GPa, ν = 0.3, thickness 0.1 m,
        /// outer edge normal traction 10 MPa (outward). Target σ_yy at D (2, 0) m = 92.7 MPa.
        /// </summary>
        private static FemBenchmarkOutcome NafemsLE1(string preset, string dir, int threads)
        {
            double tol = ToleranceFor(preset);
            var stl = BenchmarkGeometry.QuarterEllipticAnnulus(2000, 1000, 3250, 2750, 0, 100, 96);
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 1f),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 1f),
                new("base_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 1f),
                new("outer", BoundaryZoneRole.Load, BoundaryZoneShape.PatchStl, LengthMm: 2f,
                    PatchStlPath: WritePatch(dir, "outer_patch.stl", BenchmarkGeometry.QuarterEllipticAnnulus(3249.5, 2749.5, 3250, 2750, -1, 101, 96)
                        .Where(t => IsOnEllipse(t, 3250, 2750)).ToList()))
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "base_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 0, 1.0 } },
                new() { Zone = "outer", Type = FemBoundaryConditionType.Pressure, PressureMPa = -10.0 }
            };
            var steel = new FemMaterialOptions { Name = "NAFEMS_Steel", YoungsModulusMPa = 210000, PoissonsRatio = 0.3, DensityKgM3 = 7800, YieldStrengthMPa = 1000 };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads, steel);
            double syy = new FemFieldSampler(run.Result).Stress(2000.0 + 1e-3, 1e-3, 50)[1];
            var checks = new List<FemBenchmarkCheck> { Check("σ_yy at D (2000, 0) [MPa]", syy, 92.7, tol) };
            return Outcome("NafemsLE1", preset, "NAFEMS LE1 elliptic membrane, σ_yy(D) = 92.7 MPa", run, checks);
        }

        /// <summary>
        /// NAFEMS LE10 thick plate (NAFEMS R0015, test LE10): elliptic annulus as LE1, thickness 0.6 m, uniform pressure
        /// 1 MPa on the upper face; x = 0: u_x = 0; y = 0: u_y = 0; outer curved face: u_x = u_y = 0; outer face mid-plane
        /// line: u_z = 0 (modelled by a ±h/2 band). Target σ_yy at D (2, 0, 0.3) m = −5.38 MPa.
        /// </summary>
        private static FemBenchmarkOutcome NafemsLE10(string preset, string dir, int threads)
        {
            double tol = ToleranceFor(preset);
            var stl = BenchmarkGeometry.QuarterEllipticAnnulus(2000, 1000, 3250, 2750, -300, 300, 96);
            var outerPatch = BenchmarkGeometry.QuarterEllipticAnnulus(3249.5, 2749.5, 3250, 2750, -301, 301, 96)
                .Where(t => IsOnEllipse(t, 3250, 2750)).ToList();
            var midline = BenchmarkGeometry.QuarterEllipticAnnulus(3249.5, 2749.5, 3250, 2750, -0.01, 0.01, 96)
                .Where(t => IsOnEllipse(t, 3250, 2750)).ToList();
            double h = LoadPresetOptions(preset).ElementsPerCharacteristicLength is double nl && nl > 0
                ? Math.Sqrt(3250.0 * 3250 + 2750.0 * 2750 + 600.0 * 600) / nl : 100;
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 1f),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 1f),
                new("outer", BoundaryZoneRole.Mount, BoundaryZoneShape.PatchStl, LengthMm: 2f, PatchStlPath: WritePatch(dir, "outer.stl", outerPatch)),
                new("outer_mid", BoundaryZoneRole.Mount, BoundaryZoneShape.PatchStl, LengthMm: (float)(0.5 * h), PatchStlPath: WritePatch(dir, "outer_mid.stl", midline)),
                new("top", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0, 0, 300), Axis: Vector3.UnitZ, LengthMm: 1f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "outer", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "outer", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "outer_mid", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 0, 1.0 } },
                new() { Zone = "top", Type = FemBoundaryConditionType.Pressure, PressureMPa = 1.0 }
            };
            var steel = new FemMaterialOptions { Name = "NAFEMS_Steel", YoungsModulusMPa = 210000, PoissonsRatio = 0.3, DensityKgM3 = 7800, YieldStrengthMPa = 1000 };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads, steel);
            double syy = new FemFieldSampler(run.Result).Stress(2000.0 + 1e-3, 1e-3, 300 - 1e-3)[1];
            var checks = new List<FemBenchmarkCheck> { Check("σ_yy at D (2000, 0, 300) [MPa]", syy, -5.38, tol) };
            return Outcome("NafemsLE10", preset, "NAFEMS LE10 thick plate, σ_yy(D) = −5.38 MPa", run, checks);
        }

        /// <summary>
        /// Finite-width plate with a central hole in tension (quarter model, d/W = 0.2). ν = 0 makes the 3D solution
        /// identical to the 2D elasticity solution, so the reference is exact up to the chart fit: Peterson/Howland
        /// K_tn = 3.000 − 3.140(d/W) + 3.667(d/W)² − 1.527(d/W)³ (Pilkey &amp; Pilkey, Peterson's SCF, Chart 4.1),
        /// σ_max = K_tn · σ_net. The concentration must stay in the evaluated peak (no exclusion).
        /// </summary>
        private static FemBenchmarkOutcome PlateWithHole(string preset, string dir, int threads, string name = "PlateWithHole", double r = 20)
        {
            double tol = ToleranceFor(preset);
            const double W = 200, halfLength = 400, t = 10, sigma = 100;
            var stl = BenchmarkGeometry.QuarterPlateWithHole(halfLength, W / 2, r, 0, t, 48);
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.05f),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 0.05f),
                new("base_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.05f),
                new("end", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)halfLength, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.05f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "base_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 0, 1.0 } },
                new() { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { sigma * (W / 2) * t, 0, 0 } }
            };
            var mat = new FemMaterialOptions { Name = "Steel_nu0", YoungsModulusMPa = 200000, PoissonsRatio = 0.0, DensityKgM3 = 7850, YieldStrengthMPa = 1000 };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads, mat, outputIntegrationPointStress: true);
            double dW = 2 * r / W;
            double ktn = 3.000 - 3.140 * dW + 3.667 * dW * dW - 1.527 * dW * dW * dW;
            double sigmaMax = ktn * sigma / (1 - dW);
            var p = run.Record.PassiveParameters;
            string ipNote = p.TryGetValue("Fem_MaxVonMisesIpMPa", out float ipVm)
                ? string.Format(CultureInfo.InvariantCulture, "Gauss IP peak Fem_MaxVonMisesIpMPa={0:F2} MPa ({1:+0.00%;-0.00%})", ipVm, (ipVm - sigmaMax) / sigmaMax)
                : "";
            var checks = new List<FemBenchmarkCheck>
            {
                Check("Fem_MaxVonMisesMPa vs K_t σ_net [MPa]", p["Fem_MaxVonMisesMPa"], sigmaMax, tol, ipNote),
                Check("σ_xx at hole edge (0, r, t/2) [MPa]", new FemFieldSampler(run.Result).Stress(1e-4, r + 1e-4, t / 2)[0], sigmaMax, tol),
            };
            if (p.TryGetValue("Fem_StressSingularityDetected", out float sing))
                checks.Add(BoolCheck("No singularity flagged at a resolved concentration", sing < 0.5f, sing, 0, "real stress concentrations converge and stay in the evaluation"));
            return Outcome(name, preset, string.Format(CultureInfo.InvariantCulture, "Peterson/Howland K_tn = {0:F4} (d/W = {1:G3}), ν = 0", ktn, dW), run, checks);
        }

        /// <summary>
        /// 3D finite-thickness plate with a central circular hole in tension (1/8 symmetry model: W = 200, halfLength = 400,
        /// r = 10 -> d/W = 0.1, full thickness t = 20 -> t/d = 1.0, modelled as z in [0, 10] with z = 0 mid-plane symmetry
        /// and z = 10 free surface; E = 210 GPa, ν = 0.3, σ = 100 MPa).
        /// Reference: 2D Howland (1930) K_tg,2D = 3.035 for d/W = 0.1 combined with the 3D finite-thickness mid-plane
        /// triaxiality factor K_t,mid / K_t,2D ≈ 1.030 at t/d = 1.0, ν = 0.3 (Sternberg &amp; Sadowsky 1949; Folias &amp; Wang 1990,
        /// Int. J. Fracture 44:153-168; Li, Guo &amp; Sternberg 2000) -> K_t,mid ≈ 3.126, σ_xx,mid ≈ 312.6 MPa;
        /// at the free surface z = t/2, σ_xx,surf &lt; σ_xx,2D and at the mid-plane σ_zz,mid &gt; 0.
        /// </summary>
        private static FemBenchmarkOutcome PlateWithHole3D(string preset, string dir, int threads)
        {
            double tol = ToleranceFor(preset);
            const double W = 200, halfLength = 400, r = 10, tFull = 20, tHalf = tFull / 2.0, sigma = 100;
            var stl = BenchmarkGeometry.QuarterPlateWithHole(halfLength, W / 2, r, 0, tHalf, 48);
            var zones = new List<BoundaryZoneSpec>
            {
                new("sym_x", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.05f),
                new("sym_y", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: 0.05f),
                new("sym_z", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.05f),
                new("end", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)halfLength, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.05f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "sym_x", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "sym_y", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 1.0, 0 } },
                new() { Zone = "sym_z", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0, 0, 1.0 } },
                new() { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { sigma * (W / 2) * tHalf, 0, 0 } }
            };
            var steel = new FemMaterialOptions { Name = "Steel_3D_nu03", YoungsModulusMPa = 210000, PoissonsRatio = 0.3, DensityKgM3 = 7850, YieldStrengthMPa = 1000 };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads, steel, outputIntegrationPointStress: true);

            const double kt2D = 3.035;
            const double ktMid3D = 3.126; // 3.035 * 1.030 (Folias & Wang 1990 / Li, Guo & Sternberg 2000 for t/d = 1.0, nu = 0.3)
            double sigmaMidRef = ktMid3D * sigma;

            var sampler = new FemFieldSampler(run.Result);
            double[] sMid = sampler.Stress(1e-4, r + 1e-4, 1e-4);
            double[] sSurf = sampler.Stress(1e-4, r + 1e-4, tHalf - 1e-4);
            var p = run.Record.PassiveParameters;

            string peakNote = p.TryGetValue("Fem_MaxVonMisesIpMPa", out float ipVm3d)
                ? string.Format(CultureInfo.InvariantCulture, "nodal Fem_MaxVonMisesMPa={0:F2} MPa, Gauss IP Fem_MaxVonMisesIpMPa={1:F2} MPa", p["Fem_MaxVonMisesMPa"], ipVm3d)
                : "";

            var checks = new List<FemBenchmarkCheck>
            {
                Check("σ_xx at hole edge mid-plane (0, r, 0) [MPa]", sMid[0], sigmaMidRef, tol, peakNote),
                BoolCheck("3D triaxiality: σ_xx(mid) > σ_xx(surface)", sMid[0] > sSurf[0], sMid[0], sSurf[0],
                    string.Format(CultureInfo.InvariantCulture, "mid={0:F2} MPa > surface={1:F2} MPa (2D={2:F1} MPa)", sMid[0], sSurf[0], kt2D * sigma)),
                BoolCheck("3D triaxiality: σ_zz(mid) > 0 [MPa]", sMid[2] > 0.0, sMid[2], 0.0,
                    string.Format(CultureInfo.InvariantCulture, "σ_zz(mid)={0:F2} MPa, σ_zz(surface)={1:F2} MPa", sMid[2], sSurf[2]))
            };
            if (p.TryGetValue("Fem_StressSingularityDetected", out float sing))
                checks.Add(BoolCheck("No singularity flagged at a resolved 3D hole", sing < 0.5f, sing, 0, "resolved 3D notch converges"));
            return Outcome("PlateWithHole3D", preset, "Folias & Wang (1990) / Sternberg & Sadowsky (1949) 3D hole plate, d/W = 0.1, t/d = 1.0, ν = 0.3 (K_t,mid = 3.126)", run, checks);
        }

        /// <summary>
        /// L-bracket (legs 100 × 40 mm, 20 mm thick), fixed at the top of the vertical leg, end load on the horizontal leg.
        /// Sharp re-entrant corner: the elastic peak does not converge (σ ~ r^(λ−1), λ ≈ 0.544) and must be detected and
        /// localised by the StandardFine singularity check. Filleted corner (r = 10 mm): must not be flagged.
        /// </summary>
        private static FemBenchmarkOutcome LBracket(string preset, string dir, int threads, bool sharp)
        {
            string name = sharp ? "LBracketSharp" : "LBracketFillet";
            var stl = BenchmarkGeometry.LBracket(100, 40, sharp ? 0 : 10, 0, 20);
            var zones = new List<BoundaryZoneSpec>
            {
                new("top", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: new Vector3(0, 100, 0), Axis: Vector3.UnitY, LengthMm: 0.05f),
                new("end", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(100, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.05f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "top", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "end", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0, -2000.0, 0 } }
            };
            CaseRun run = Solve(preset, dir, stl, zones, bcs, threads);
            var p = run.Record.PassiveParameters;
            var checks = new List<FemBenchmarkCheck>();
            if (IsStandardFine(preset))
            {
                bool has = p.TryGetValue("Fem_StressSingularityDetected", out float sing);
                if (sharp)
                {
                    checks.Add(BoolCheck("Singularity detected", has && sing >= 0.5f, has ? sing : double.NaN, 1, "re-entrant corner"));
                    double dx = p.GetValueOrDefault("Fem_StressSingularityX") - 40, dy = p.GetValueOrDefault("Fem_StressSingularityY") - 40;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    checks.Add(new FemBenchmarkCheck("Singularity distance to corner (40, 40) [mm]", dist, 0, dist, 5.0, has && dist <= 5.0, "localised within 5 mm"));
                }
                else
                {
                    // The clamped edge of the fixed top face IS a genuine singularity and may be flagged; the fillet must not be.
                    int nearFillet = run.Result.Parsed.SingularExcludedNodes.Count(id =>
                        run.Result.Nodes.TryGetValue(id, out FemNode? n) && Math.Sqrt((n.X - 40) * (n.X - 40) + (n.Y - 40) * (n.Y - 40)) < 15.0);
                    checks.Add(BoolCheck("No node excluded within 15 mm of the fillet", has && nearFillet == 0, nearFillet, 0,
                        "filleted corner converges" + (has && sing >= 0.5f
                            ? string.Format(CultureInfo.InvariantCulture, "; singularity flagged elsewhere at ({0:G4}, {1:G4}) mm (clamped support edge)",
                                p.GetValueOrDefault("Fem_StressSingularityX"), p.GetValueOrDefault("Fem_StressSingularityY"))
                            : "")));
                }
            }
            else
            {
                checks.Add(BoolCheck("Solve completes (singularity detection runs in StandardFine only)", true, 1, 1, "informational"));
            }
            return Outcome(name, preset, sharp ? "re-entrant corner singularity (Williams 1952)" : "filleted corner (converging concentration)", run, checks);
        }

        /// <summary>A cantilever held only by a sliding support (mechanism): the physics gates must reject it.</summary>
        private static FemBenchmarkOutcome UnderConstrained(string preset, string dir, int threads)
        {
            var stl = BenchmarkGeometry.Box(0, 100, -5, 5, -5, 5);
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: 0.05f),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(100, 0, 0), Axis: Vector3.UnitX, LengthMm: 0.05f)
            };
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0, 0 } },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0, 0, -100.0 } }
            };
            try
            {
                CaseRun run = Solve(preset, dir, stl, zones, bcs, threads);
                return Outcome("UnderConstrained", preset, "mechanism must be rejected", run,
                    new List<FemBenchmarkCheck> { BoolCheck("Rejected by a physics gate", false, 0, 1, "solve was accepted") });
            }
            catch (FemSolveException ex)
            {
                return new FemBenchmarkOutcome("UnderConstrained", preset, "mechanism must be rejected", true,
                    new List<FemBenchmarkCheck> { BoolCheck($"Rejected by a physics gate ({ex.ReasonCode})", true, 1, 1, ex.Message.Length > 160 ? ex.Message[..160] : ex.Message) },
                    new Dictionary<string, double>(), null);
            }
        }

        // ------------------------------------------------------------------------------------------------

        private static string WritePatch(string dir, string name, List<StlTriangle> tris)
        {
            string path = Path.Combine(dir, name);
            StlWriter.WriteBinary(path, tris);
            return path;
        }

        private static bool IsOnEllipse(StlTriangle t, double a, double b)
        {
            static double F(Vector3 p, double a, double b) => (p.X / a) * (p.X / a) + (p.Y / b) * (p.Y / b);
            return Math.Abs(F(t.A, a, b) - 1) < 1e-3 && Math.Abs(F(t.B, a, b) - 1) < 1e-3 && Math.Abs(F(t.C, a, b) - 1) < 1e-3;
        }
    }
}
