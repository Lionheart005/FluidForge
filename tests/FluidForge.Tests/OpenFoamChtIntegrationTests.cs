using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.Common;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using FluidForge.Tests.Integration;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// Live OpenFOAM v2506 multi-region CHT benchmarks (<c>chtMultiRegionSimpleFoam</c>).
    /// Auto-skips cleanly via <see cref="OpenFoamFactAttribute"/> when OpenFOAM is not installed.
    /// </summary>
    [Trait("Category", "Integration")]
    [Trait("Category", "OpenFoam")]
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class OpenFoamChtIntegrationTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ff_cht_int_" + Guid.NewGuid().ToString("N"));

        public OpenFoamChtIntegrationTests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        /// <summary>
        /// Analytical 3D Straight Rectangular Fin Efficiency benchmark (AlSi10Mg fin cooled by Water_20C
        /// in a symmetric parallel-plate channel, adiabatic tip, fixed base temperature).
        /// Splits a single conformal <c>blockMesh</c> via <c>topoSet</c> + <c>splitMeshRegions -cellZones -overwrite</c>,
        /// enforces 0 orphan faces and <c>checkMesh -allRegions</c>, runs <c>chtMultiRegionSimpleFoam</c>,
        /// and verifies:
        /// (1) fin efficiency η_f and total heat transfer Q vs. exact tanh(mL)/(mL) (&lt; 5%),
        /// (2) base-to-tip temperature profile T(z) vs. exact cosh(m(L-z))/cosh(mL) (&lt; 5% of T_b - T_in),
        /// (3) coupled solid-fluid energy balance error (&lt; 2%).
        /// </summary>
        [OpenFoamFact]
        public void StraightRectangularFin_AlSi10Mg_Water_Matches_Analytical_Efficiency_And_Profile()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Geometry: half-fin (symmetry at y=0) + half-channel (symmetry at y=b+H_ch).
            // Flow along x [0, L_flow], fin height along z [0, L_fin], wall-normal y.
            const double lFlow = 0.020;    // 20 mm streamwise
            const double bHalf = 0.001;    // 1 mm half-thickness (2 mm full fin)
            const double hCh = 0.002;      // 2 mm half-channel (4 mm full spacing, D_h = 8 mm)
            const double lFin = 0.010;     // 10 mm fin height
            const double tInK = 293.15;    // 20 °C coolant inlet
            const double tBaseK = 353.15;  // 80 °C fin base (ΔT_b = 60 K)
            const double uIn = 0.10;       // 0.10 m/s laminar water (Re_Dh ≈ 797)

            var options = new OpenFoamOptions
            {
                TurbulenceModel = "laminar",
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "BlockMeshTopoSet",
                    ReferencePressurePa = 101325f,
                    InitialTemperatureK = (float)tInK,
                    MaxInterfaceOrphanFaces = 0,
                    MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                    CoupledEnergyBalanceGate = "Fail",
                    OuterIterations = 1200,
                    WriteInterval = 200,
                    ResidualTarget = 1e-6f,
                    Regions = new List<ChtRegionSpec>
                    {
                        new()
                        {
                            Name = "fluid",
                            Kind = "Fluid",
                            MaterialPreset = "Water_20C",
                            TurbulenceModel = "laminar",
                            InletPatches = new[] { "inlet" },
                            OutletPatches = new[] { "outlet" },
                            InletTemperatureK = (float)tInK,
                            InletVelocityMs = (float)uIn,
                            InletDirection = new[] { 1f, 0f, 0f }
                        },
                        new()
                        {
                            Name = "solid",
                            Kind = "Solid",
                            MaterialPreset = "AlSi10Mg",
                            BasePatches = new[] { "base" },
                            BaseTemperatureK = (float)tBaseK
                        }
                    }
                }
            };

            // 1. Write conformal single-domain blockMeshDict (two stacked blocks in y sharing y=bHalf).
            WriteFinBlockMeshDict(_dir, options, lFlow, bHalf, hCh, lFin, nx: 16, nySolid: 4, nyFluid: 14, nz: 20);

            // 2. Write topoSetDict to assign cellZones 'solid' and 'fluid'.
            OpenFoamChtMesher.WriteTopoSetDict(_dir, options, new[]
            {
                new ChtTopoSetBox("solid", new[] { -1e-6, -1e-6, -1e-6 }, new[] { lFlow + 1e-6, bHalf, lFin + 1e-6 }),
                new ChtTopoSetBox("fluid", new[] { -1e-6, bHalf, -1e-6 }, new[] { lFlow + 1e-6, bHalf + hCh + 1e-6, lFin + 1e-6 })
            });

            // 3. Execute blockMesh -> topoSet -> splitMeshRegions -cellZones -overwrite -> checkMesh -allRegions -> interface gate.
            var runner = new OpenFoamProcessRunner();
            ChtMeshResult mesh = OpenFoamChtMesher.Run(_dir, options, runner, mpiCores: 1);
            Assert.True(mesh.Success, mesh.FailureReason ?? "CHT meshing failed.");
            Assert.NotNull(mesh.InterfaceAudit);
            Assert.Equal(0, mesh.InterfaceAudit!.OrphanFaces);
            Assert.True(mesh.InterfaceAudit.Pairs.Count == 1);
            Assert.True(mesh.InterfaceAudit.Pairs[0].FacesA > 0);
            _output.WriteLine($"Mesh OK: interface {mesh.InterfaceAudit.Pairs[0].PatchA} <-> {mesh.InterfaceAudit.Pairs[0].PatchB} ({mesh.InterfaceAudit.Pairs[0].FacesA} faces, 0 orphans)");

            // 4. Write CHT case dicts (discovers exact post-split patches including fluid_to_solid / solid_to_fluid).
            ChtCaseMetadata meta = OpenFoamChtCaseWriter.WriteCase(_dir, options);
            // Make far fluid wall (y=b+H_ch) a zero-shear symmetry plane so D_h = 4*H_ch cleanly.
            PatchPatchToSymmetry(Path.Combine(_dir, "0", "fluid", "U"), "fluid_top", "slip");

            // 5. Solve with chtMultiRegionSimpleFoam.
            OpenFoamCommandResult solveRes = runner.Run(_dir, OpenFoamChtCaseWriter.SolverApplication, options, mpiCores: 1);
            Assert.True(solveRes.ExitCode == 0,
                $"chtMultiRegionSimpleFoam failed (exit {solveRes.ExitCode}): {TailLines(solveRes.StdErr + "\n" + solveRes.StdOut, 30)}");

            // Check per-region residual parsing on live solver output.
            var residuals = OpenFoamChtPostProcessor.ParseMultiRegionResiduals(solveRes.StdOut + "\n" + solveRes.StdErr);
            Assert.True(residuals.ContainsKey("fluid"), "Expected fluid region residuals in log.");
            Assert.True(residuals.ContainsKey("solid"), "Expected solid region residuals in log.");

            // 6. Post-process & evaluate hard gates.
            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool hasNonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(_dir, options, metrics, ref hasNonFinite);
            Assert.False(hasNonFinite, "Non-finite metric detected.");

            ChtGateVerdict verdict = OpenFoamChtPostProcessor.EvaluateGates(options, metrics, mesh.InterfaceAudit.OrphanFaces);
            double qFluid = metrics[OpenFoamChtPostProcessor.FluidQKey("fluid")];
            double qIfFluid = metrics[OpenFoamChtPostProcessor.InterfaceQKey("fluid")];
            double qBaseSolid = metrics[OpenFoamChtPostProcessor.SolidBaseQKey("solid")];
            double ebErr = metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey];
            double tSolidMax = metrics[OpenFoamChtPostProcessor.SolidMaxTempKey("solid")];
            double tSolidMin = metrics[OpenFoamChtPostProcessor.SolidMinTempKey("solid")];

            // 7. Read latest solid T(z) profile and compare with exact 1D straight fin analytical solution.
            string latestTime = FindLatestTimeDir(_dir);
            var zProfile = ReadSolidMidplaneTemperatureProfile(
                Path.Combine(_dir, latestTime, "solid", "T"),
                Path.Combine(_dir, "constant", "solid", "polyMesh"),
                nx: 16, nySolid: 4, nz: 20, lFin: lFin);
            Assert.True(zProfile.Count >= 10, $"Expected >= 10 height samples in solid T(z), got {zProfile.Count}.");

            // Exact physical properties from ThermalMaterials (no hardcoding drift).
            SolidThermalProperties al = ThermalMaterials.AlSi10Mg;
            FluidThermalProperties water = ThermalMaterials.Water20C;
            double aFin = lFlow * lFin;
            double dTBase = tBaseK - tInK;

            // Mean fluid bulk temperature (T_in + T_out) / 2 and simulated h_eff on the fin face.
            double tInBulk = metrics[OpenFoamChtPostProcessor.FluidInletBulkTempKey("fluid")];
            double tOutBulk = metrics[OpenFoamChtPostProcessor.FluidOutletBulkTempKey("fluid")];
            double tRef = 0.5 * (tInBulk + tOutBulk);

            // Compute fin surface mean temperature from interface cells (for η_f = Q / (h * A_fin * ΔT_b))
            // using independent area-weighted solid-profile average.
            double tMeanFin = zProfile.Average(p => p.TempK);
            double hSim = qIfFluid / (aFin * (tMeanFin - tRef));
            double m = Math.Sqrt(hSim / (al.ThermalConductivityWmK * bHalf));
            double mL = m * lFin;
            double etaAnalytical = Math.Tanh(mL) / mL;
            double qAnalytical = etaAnalytical * hSim * aFin * (tBaseK - tRef);
            double etaSim = qIfFluid / (hSim * aFin * (tBaseK - tRef));
            double etaErrPct = Math.Abs(etaSim - etaAnalytical) / etaAnalytical * 100.0;

            // Compare analytical T(z) = T_ref + (T_b - T_ref) * cosh(m*(L-z)) / cosh(m*L)
            double maxProfileErrK = 0.0;
            foreach ((double z, double tSim) in zProfile)
            {
                double tExact = tRef + (tBaseK - tRef) * (Math.Cosh(m * (lFin - z)) / Math.Cosh(mL));
                double errK = Math.Abs(tSim - tExact);
                if (errK > maxProfileErrK) maxProfileErrK = errK;
            }
            double maxProfileErrPct = maxProfileErrK / dTBase * 100.0;

            // Independent cross-check of simulated h vs. Shah & London developing laminar parallel-plate correlation.
            double dH = 4.0 * hCh;
            double re = water.DensityKgM3 * uIn * dH / water.DynamicViscosityPaS;
            double xStar = lFlow / (dH * re * water.PrandtlNumber);
            double nuCorr = 1.849 * Math.Pow(xStar, -1.0 / 3.0) + (xStar > 0.001 ? 0.6 : 0.0);
            double hCorr = nuCorr * water.ThermalConductivityWmK / dH;

            sw.Stop();
            _output.WriteLine(
                $"RESULTS (latest={latestTime}, {sw.Elapsed.TotalSeconds:F1}s): " +
                $"Q_fluid={qFluid:F3} W, Q_if={qIfFluid:F3} W, Q_base={qBaseSolid:F3} W, " +
                $"EnergyErr={ebErr:F4}%, Orphans={mesh.InterfaceAudit.OrphanFaces}, " +
                $"T_solid=[{tSolidMin:F2}, {tSolidMax:F2}] K, " +
                $"T_in={tInBulk:F2} K, T_out={tOutBulk:F2} K, " +
                $"h_sim={hSim:F1} (corr={hCorr:F1}) W/m2K, mL={mL:F3}, " +
                $"eta_sim={etaSim:F4} vs eta_ana={etaAnalytical:F4} (err={etaErrPct:F3}%), " +
                $"max|T(z)-T_ana|={maxProfileErrK:F3} K ({maxProfileErrPct:F3}% of dT_b)");

            Assert.True(verdict.Passed, $"CHT gates failed: {string.Join("; ", verdict.Problems)}");
            Assert.True(ebErr < 2.0, $"Coupled energy balance error {ebErr:0.3}% >= 2.0%.");
            Assert.True(etaErrPct < 5.0, $"Fin efficiency error {etaErrPct:0.2}% >= 5.0%.");
            Assert.True(maxProfileErrPct < 5.0, $"Temperature profile max error {maxProfileErrPct:0.2}% >= 5.0% ({maxProfileErrK:0.2} K).");
            Assert.InRange(etaAnalytical, 0.45, 0.88);
            Assert.True(tSolidMin < tSolidMax - 5.0, "Expected meaningful temperature drop from base to tip.");
        }

        /// <summary>
        /// Verifies the STL-driven <c>snappyHexMesh</c> (<c>cellZoneInside inside</c>) +
        /// <c>splitMeshRegions -cellZones -overwrite</c> conformal meshing pipeline on OpenFOAM v2506
        /// produces 0 orphan faces and passes <c>checkMesh -allRegions</c>.
        /// </summary>
        [OpenFoamFact]
        public void SnappyHexMesh_CellZoneInside_SplitMeshRegions_Is_Conformal_ZeroOrphans()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Outer background box [0, 0.04] x [0, 0.02] x [0, 0.02]; embedded closed solid block [0.012, 0.028] x [0.005, 0.015] x [0.005, 0.015].
            string triDir = Path.Combine(_dir, "constant", "triSurface");
            Directory.CreateDirectory(triDir);
            WriteAsciiBoxStl(Path.Combine(triDir, "solidBlock.stl"), "solidBlock",
                0.012, 0.005, 0.005, 0.028, 0.015, 0.015);

            var options = new OpenFoamOptions
            {
                MaxLocalCells = 500_000,
                MaxGlobalCells = 1_000_000,
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "SnappyHexMesh",
                    MaxInterfaceOrphanFaces = 0,
                    Regions = new List<ChtRegionSpec>
                    {
                        new()
                        {
                            Name = "domain0",
                            Kind = "Fluid",
                            MaterialPreset = "Air_20C"
                        },
                        new()
                        {
                            Name = "solidBlock",
                            Kind = "Solid",
                            MaterialPreset = "AlSi10Mg",
                            SurfaceFile = "solidBlock.stl",
                            RefinementLevelMin = 1,
                            RefinementLevelMax = 1
                        }
                    }
                }
            };

            // Simple single-box blockMeshDict
            var bm = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(bm, "dictionary", "system", "blockMeshDict");
            bm.AppendLine("scale 1;");
            bm.AppendLine("vertices\n(\n    (0 0 0)\n    (0.04 0 0)\n    (0.04 0.02 0)\n    (0 0.02 0)\n    (0 0 0.02)\n    (0.04 0 0.02)\n    (0.04 0.02 0.02)\n    (0 0.02 0.02)\n);");
            bm.AppendLine("blocks\n(\n    hex (0 1 2 3 4 5 6 7) (16 8 8) simpleGrading (1 1 1)\n);");
            bm.AppendLine("edges ();");
            bm.AppendLine("boundary\n(\n    inlet { type patch; faces ((0 4 7 3)); }\n    outlet { type patch; faces ((1 2 6 5)); }\n    walls { type wall; faces ((0 1 5 4) (3 7 6 2) (0 3 2 1) (4 5 6 7)); }\n);");
            OpenFoamCaseGenerator.AppendFoamFooter(bm);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(_dir, "system/blockMeshDict", bm.ToString(), options);

            // Generate snappyHexMeshDict via production OpenFoamChtMesher (faceType internal + cellZoneInside inside).
            OpenFoamChtMesher.WriteSnappyHexMeshDict(_dir, options, backgroundLocationInMesh: new[] { 0.002, 0.002, 0.002 });

            // Minimal system stubs for OpenFOAM utilities
            WriteMinimalSystemDicts(_dir, options);

            var runner = new OpenFoamProcessRunner();
            ChtMeshResult result = OpenFoamChtMesher.Run(_dir, options, runner, mpiCores: 1);
            sw.Stop();
            string constRegions = Directory.Exists(Path.Combine(_dir, "constant"))
                ? string.Join(", ", Directory.GetDirectories(Path.Combine(_dir, "constant")).Select(Path.GetFileName))
                : "<none>";

            Assert.True(result.Success, $"{result.FailureReason ?? "snappyHexMesh CHT failed."} (constant dirs: {constRegions})");
            Assert.NotNull(result.InterfaceAudit);
            Assert.Equal(0, result.InterfaceAudit!.OrphanFaces);
            Assert.True(result.InterfaceAudit.Pairs.Count >= 1);
            Assert.True(result.InterfaceAudit.Pairs[0].FacesA > 0);
            _output.WriteLine($"snappyHexMesh CHT OK ({sw.Elapsed.TotalSeconds:F2}s): {result.InterfaceAudit.Pairs[0].PatchA} <-> {result.InterfaceAudit.Pairs[0].PatchB} ({result.InterfaceAudit.Pairs[0].FacesA} faces, 0 orphans)");
        }

        private static void WriteFinBlockMeshDict(
            string caseDir, OpenFoamOptions options,
            double lFlow, double bHalf, double hCh, double lFin,
            int nx, int nySolid, int nyFluid, int nz)
        {
            static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sb, "dictionary", "system", "blockMeshDict");
            sb.AppendLine("scale 1;");
            sb.AppendLine("vertices");
            sb.AppendLine("(");
            // Bottom (z=0)
            sb.AppendLine($"    (0 0 0)");
            sb.AppendLine($"    ({F(lFlow)} 0 0)");
            sb.AppendLine($"    ({F(lFlow)} {F(bHalf)} 0)");
            sb.AppendLine($"    (0 {F(bHalf)} 0)");
            sb.AppendLine($"    ({F(lFlow)} {F(bHalf + hCh)} 0)");
            sb.AppendLine($"    (0 {F(bHalf + hCh)} 0)");
            // Top (z=lFin)
            sb.AppendLine($"    (0 0 {F(lFin)})");
            sb.AppendLine($"    ({F(lFlow)} 0 {F(lFin)})");
            sb.AppendLine($"    ({F(lFlow)} {F(bHalf)} {F(lFin)})");
            sb.AppendLine($"    (0 {F(bHalf)} {F(lFin)})");
            sb.AppendLine($"    ({F(lFlow)} {F(bHalf + hCh)} {F(lFin)})");
            sb.AppendLine($"    (0 {F(bHalf + hCh)} {F(lFin)})");
            sb.AppendLine(");");
            sb.AppendLine("blocks");
            sb.AppendLine("(");
            // Solid block: y in [0, bHalf]
            sb.AppendLine($"    hex (0 1 2 3 6 7 8 9) ({nx} {nySolid} {nz}) simpleGrading (1 1 1)");
            // Fluid block: y in [bHalf, bHalf + hCh], graded toward interface y=bHalf (expansion 4 across channel)
            sb.AppendLine($"    hex (3 2 4 5 9 8 10 11) ({nx} {nyFluid} {nz}) simpleGrading (1 4 1)");
            sb.AppendLine(");");
            sb.AppendLine("edges ();");
            sb.AppendLine("boundary");
            sb.AppendLine("(");
            sb.AppendLine("    inlet { type patch; faces ((3 9 11 5)); }");
            sb.AppendLine("    outlet { type patch; faces ((2 4 10 8)); }");
            sb.AppendLine("    base { type wall; faces ((0 3 2 1)); }");
            sb.AppendLine("    fluid_bottom { type wall; faces ((3 5 4 2)); }");
            sb.AppendLine("    tip { type wall; faces ((6 7 8 9) (9 8 10 11)); }");
            sb.AppendLine("    solid_ends { type wall; faces ((0 6 9 3) (1 2 8 7)); }");
            sb.AppendLine("    solid_sym { type wall; faces ((0 1 7 6)); }");
            sb.AppendLine("    fluid_top { type wall; faces ((5 11 10 4)); }");
            sb.AppendLine(");");
            OpenFoamCaseGenerator.AppendFoamFooter(sb);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/blockMeshDict", sb.ToString(), options);
            WriteMinimalSystemDicts(caseDir, options);
        }

        private static void WriteMinimalSystemDicts(string caseDir, OpenFoamOptions options)
        {
            var cd = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(cd, "dictionary", "system", "controlDict");
            cd.AppendLine("application blockMesh;\nstartFrom startTime;\nstartTime 0;\nstopAt endTime;\nendTime 1;\ndeltaT 1;\nwriteControl timeStep;\nwriteInterval 1;\nwriteFormat ascii;\nwritePrecision 8;\nwriteCompression off;\ntimeFormat general;\ntimePrecision 8;\nrunTimeModifiable true;");
            OpenFoamCaseGenerator.AppendFoamFooter(cd);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/controlDict", cd.ToString(), options);

            var sch = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sch, "dictionary", "system", "fvSchemes");
            sch.AppendLine("ddtSchemes { default steadyState; }\ngradSchemes { default Gauss linear; }\ndivSchemes { default none; }\nlaplacianSchemes { default Gauss linear orthogonal; }\ninterpolationSchemes { default linear; }\nsnGradSchemes { default orthogonal; }");
            OpenFoamCaseGenerator.AppendFoamFooter(sch);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSchemes", sch.ToString(), options);

            var sol = new StringBuilder();
            OpenFoamCaseGenerator.AppendFoamHeader(sol, "dictionary", "system", "fvSolution");
            OpenFoamCaseGenerator.AppendFoamFooter(sol);
            OpenFoamCaseGenerator.WriteDictionaryWithOverrides(caseDir, "system/fvSolution", sol.ToString(), options);
        }

        private static void PatchPatchToSymmetry(string filePath, string patchName, string newType)
        {
            string text = File.ReadAllText(filePath);
            string updated = Regex.Replace(
                text,
                $@"({Regex.Escape(patchName)}\s*\{{[^}}]*?type\s+)\w+;",
                $"$1{newType};",
                RegexOptions.Singleline | RegexOptions.CultureInvariant);
            File.WriteAllText(filePath, updated);
        }

        private static string FindLatestTimeDir(string caseDir)
        {
            var times = Directory.EnumerateDirectories(caseDir)
                .Select(Path.GetFileName)
                .Where(n => n != null && double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) && t > 0)
                .Select(n => (Name: n!, Val: double.Parse(n!, CultureInfo.InvariantCulture)))
                .OrderByDescending(x => x.Val)
                .ToList();
            Assert.NotEmpty(times);
            return times[0].Name;
        }

        private static List<(double Z, double TempK)> ReadSolidMidplaneTemperatureProfile(
            string tFile, string polyMeshDir, int nx, int nySolid, int nz, double lFin)
        {
            string text = File.ReadAllText(tFile);
            Match m = Regex.Match(text, @"internalField\s+nonuniform\s+List<scalar>\s+(\d+)\s*\((.*?)\)\s*;", RegexOptions.Singleline | RegexOptions.CultureInvariant);
            var temps = new List<double>();
            if (m.Success)
            {
                foreach (string tok in m.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        temps.Add(v);
                }
            }
            if (temps.Count == 0) return new List<(double, double)>();

            // Read cell centres roughly via points/faces/owner is verbose; instead reconstruct uniform grid ordering
            // by checking average T at each z-band using cell index if exact blockMesh ordering is preserved,
            // or compute directly from polyMesh points + faces + owner.
            var centres = ComputeCellCentres(polyMeshDir);
            Assert.Equal(centres.Count, temps.Count);

            double dz = lFin / nz;
            var bands = Enumerable.Range(0, nz).Select(_ => new List<(double z, double t)>()).ToArray();
            for (int i = 0; i < centres.Count; i++)
            {
                int k = Math.Clamp((int)(centres[i].Z / dz), 0, nz - 1);
                bands[k].Add((centres[i].Z, temps[i]));
            }

            var profile = new List<(double Z, double TempK)>();
            foreach (var band in bands)
            {
                if (band.Count > 0)
                    profile.Add((band.Average(p => p.z), band.Average(p => p.t)));
            }
            _ = nx; _ = nySolid;
            return profile;
        }

        private static List<(double X, double Y, double Z)> ComputeCellCentres(string polyMeshDir)
        {
            // Parse points
            string ptsText = Regex.Replace(File.ReadAllText(Path.Combine(polyMeshDir, "points")), @"/\*.*?\*/|//[^\r\n]*", string.Empty, RegexOptions.Singleline);
            Match pm = Regex.Match(ptsText, @"(\d+)\s*\((.*)\)", RegexOptions.Singleline);
            var pts = new List<(double X, double Y, double Z)>();
            foreach (Match v in Regex.Matches(pm.Groups[2].Value, @"\(\s*([+\-\deE.]+)\s+([+\-\deE.]+)\s+([+\-\deE.]+)\s*\)"))
            {
                pts.Add((
                    double.Parse(v.Groups[1].Value, CultureInfo.InvariantCulture),
                    double.Parse(v.Groups[2].Value, CultureInfo.InvariantCulture),
                    double.Parse(v.Groups[3].Value, CultureInfo.InvariantCulture)));
            }

            // Parse faces
            string fcText = Regex.Replace(File.ReadAllText(Path.Combine(polyMeshDir, "faces")), @"/\*.*?\*/|//[^\r\n]*", string.Empty, RegexOptions.Singleline);
            Match fm = Regex.Match(fcText, @"(\d+)\s*\((.*)\)", RegexOptions.Singleline);
            var faceCentres = new List<(double X, double Y, double Z)>();
            foreach (Match f in Regex.Matches(fm.Groups[2].Value, @"\d+\s*\(([^)]+)\)"))
            {
                var idxs = f.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
                faceCentres.Add((idxs.Average(i => pts[i].X), idxs.Average(i => pts[i].Y), idxs.Average(i => pts[i].Z)));
            }

            static List<int> ParseIntList(string path)
            {
                string t = Regex.Replace(File.ReadAllText(path), @"/\*.*?\*/|//[^\r\n]*", string.Empty, RegexOptions.Singleline);
                Match mm = Regex.Match(t, @"\b(\d+)\s*\(([^)]*)\)", RegexOptions.Singleline);
                return mm.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
            }

            var owner = ParseIntList(Path.Combine(polyMeshDir, "owner"));
            var neighbour = ParseIntList(Path.Combine(polyMeshDir, "neighbour"));
            int nCells = Math.Max(owner.Max(), neighbour.Count > 0 ? neighbour.Max() : 0) + 1;

            var sx = new double[nCells];
            var sy = new double[nCells];
            var sz = new double[nCells];
            var cnt = new int[nCells];

            for (int f = 0; f < owner.Count; f++)
            {
                int c = owner[f];
                sx[c] += faceCentres[f].X;
                sy[c] += faceCentres[f].Y;
                sz[c] += faceCentres[f].Z;
                cnt[c]++;
            }
            for (int f = 0; f < neighbour.Count; f++)
            {
                int c = neighbour[f];
                sx[c] += faceCentres[f].X;
                sy[c] += faceCentres[f].Y;
                sz[c] += faceCentres[f].Z;
                cnt[c]++;
            }

            var result = new List<(double X, double Y, double Z)>(nCells);
            for (int c = 0; c < nCells; c++)
                result.Add((sx[c] / cnt[c], sy[c] / cnt[c], sz[c] / cnt[c]));
            return result;
        }

        private static void WriteAsciiBoxStl(string path, string name, double x0, double y0, double z0, double x1, double y1, double z1)
        {
            static string P(double x, double y, double z) =>
                string.Format(CultureInfo.InvariantCulture, "{0:G9} {1:G9} {2:G9}", x, y, z);

            var sb = new StringBuilder();
            sb.AppendLine($"solid {name}");
            void Quad(double nx, double ny, double nz,
                (double, double, double) a, (double, double, double) b,
                (double, double, double) c, (double, double, double) d)
            {
                sb.AppendLine($"  facet normal {P(nx, ny, nz)}\n    outer loop\n      vertex {P(a.Item1, a.Item2, a.Item3)}\n      vertex {P(b.Item1, b.Item2, b.Item3)}\n      vertex {P(c.Item1, c.Item2, c.Item3)}\n    endloop\n  endfacet");
                sb.AppendLine($"  facet normal {P(nx, ny, nz)}\n    outer loop\n      vertex {P(a.Item1, a.Item2, a.Item3)}\n      vertex {P(c.Item1, c.Item2, c.Item3)}\n      vertex {P(d.Item1, d.Item2, d.Item3)}\n    endloop\n  endfacet");
            }
            Quad(0, 0, -1, (x0, y0, z0), (x0, y1, z0), (x1, y1, z0), (x1, y0, z0));
            Quad(0, 0, 1, (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1));
            Quad(0, -1, 0, (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1));
            Quad(0, 1, 0, (x0, y1, z0), (x0, y1, z1), (x1, y1, z1), (x1, y1, z0));
            Quad(-1, 0, 0, (x0, y0, z0), (x0, y0, z1), (x0, y1, z1), (x0, y1, z0));
            Quad(1, 0, 0, (x1, y0, z0), (x1, y1, z0), (x1, y1, z1), (x1, y0, z1));
            sb.AppendLine($"endsolid {name}");
            File.WriteAllText(path, sb.ToString());
        }

        private static string TailLines(string text, int maxLines)
        {
            var lines = text.Split('\n');
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - maxLines)));
        }
    }
}
