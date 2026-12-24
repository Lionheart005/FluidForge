using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>FEM result of one shell mode (serialised to fem_results.json).</summary>
    public sealed class SealNoseFemModeResult
    {
        public string Mode { get; set; } = "";
        public string ShellStl { get; set; } = "";
        public ulong StlTriangles { get; set; }
        public double StlVolumeMm3 { get; set; }
        public string ElementType { get; set; } = "";
        public int Nodes { get; set; }
        public int Elements { get; set; }
        public int FixedNodes { get; set; }
        public int LoadNodes { get; set; }
        public double MeshVolumeMm3 { get; set; }
        public double MassG { get; set; }
        public double MaxVonMisesMPa { get; set; }
        public double MaxDisplacementMm { get; set; }
        public double SafetyFactor { get; set; }
        public bool MeetsSafety { get; set; }
        public double ExportSec { get; set; }
        public double MeshSec { get; set; }
        public double SolveSec { get; set; }
        public string? DeviationNote { get; set; }
        public string? Error { get; set; }
    }

    public sealed class SealNoseFemStudy
    {
        public string Assumptions { get; set; } = "";
        public float MeshSizeMm { get; set; }
        public float VoxelSizeMm { get; set; }
        public float ShellWallMm { get; set; }
        public float RibHeightMm { get; set; }
        public float RibWidthMm { get; set; }
        public int RibCount { get; set; }
        public double YoungsModulusMPa { get; set; }
        public double Poisson { get; set; }
        public double DensityTonPerMm3 { get; set; }
        public double YieldMPa { get; set; }
        public double RequiredSafety { get; set; }
        public double AllowableMPa { get; set; }
        public double ForceXN { get; set; }
        public double ForceZN { get; set; }
        public double GravityMmS2 { get; set; }
        public List<SealNoseFemModeResult> Modes { get; set; } = new();
    }

    /// <summary>
    /// Shell-rib FEM study: O12 watertight STL of the hollow load-bearing outer shell (reinforced outer body minus the
    /// 2.6 mm inset cavity incl. loft and stubs; for render/reference) + direct C3D8I voxel-hex mesh from the shell SDF → CalculiX (ccx) linear static → max von Mises,
    /// max displacement, mass, safety factor. ALL load case / material values are ASSUMPTIONS (no customer load spec).
    /// </summary>
    public static class SealNoseFemRunner
    {
        // ---- ASSUMPTIONS ------------------------------------------------------------------------------------------
        public const float ShellWallMm = 2.6f;
        public const float RibHeightMm = 5.0f;
        public const float RibWidthMm = 4.0f;
        public const int RibCount = 8;
        public const double YoungsModulusMPa = 1700.0;   // PA12_SLS (ASSUMPTION)
        public const double Poisson = 0.40;              // ASSUMPTION
        public const double DensityTonPerMm3 = 9.3e-10;  // 930 kg/m³ (ASSUMPTION)
        public const double YieldMPa = 48.0;             // ASSUMPTION
        public const double RequiredSafety = 2.0;        // ASSUMPTION → σ_zul = 24 MPa
        public const double ForceXN = 100.0;             // transverse, free end (ASSUMPTION)
        public const double ForceZN = 200.0;             // axial, free end (ASSUMPTION)
        public const double GravityMmS2 = 9810.0;        // self weight in −z (ASSUMPTION: axis vertical)
        /// <summary>Default C3D8I voxel step (≥ 1.4 elements through the 2.6 mm skin).</summary>
        public const float VoxelStepMm = 1.8f;
        /// <summary>Clamp at the flange (z = FlangeZMm ± FlangeHalfThicknessMm = [−107, −99]).</summary>
        public const float FixZMin = SealNoseShellRibs.FlangeZMm - SealNoseShellRibs.FlangeHalfThicknessMm;
        public const float FixZMax = SealNoseShellRibs.FlangeZMm + SealNoseShellRibs.FlangeHalfThicknessMm;
        public const float FixRMin = 56f;
        /// <summary>Load band at the free top stub end (z = +155): all nodes with z ≥ 155 − 15 mm.</summary>
        public const float LoadBandMm = 15f;
        public const float LoadZMin = PortManifold.TotalHalfLengthMm - LoadBandMm;

        public static int CcxTimeoutSec { get; set; } = 3600;

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string FemDir(string repoRoot) => Path.Combine(repoRoot, "results", "SealNoseHeatExchanger", "fem");

        /// <summary>Cavity of the hollow shell (&lt; 0 inside the cavity): full domain (core + loft + stubs) inset by 2.6 mm.</summary>
        public static float InnerCavitySdf(Vector3 p) => PortManifold.FullDomainSdf(p) + ShellWallMm;

        /// <summary>Hollow load-bearing shell: dOuter ≤ 0 && dInner ≥ 0 ⇔ max(dOuter, −dInner) ≤ 0.</summary>
        public static Func<Vector3, float> ShellSdf(string mode)
        {
            Func<Vector3, float> outer = SealNoseShellRibs.OuterBodySdf(mode, RibHeightMm, RibWidthMm, RibCount, withFlange: true);
            return p => MathF.Max(outer(p), -InnerCavitySdf(p));
        }

        // =============================================================================================================
        public static SealNoseFemStudy RunFemStudy(string repoRoot, float meshSizeMm = VoxelStepMm, float voxelSizeMm = 1.0f)
        {
            float dx = Math.Clamp(meshSizeMm, 1.4f, 5.0f); // hex step size [mm]
            meshSizeMm = dx;
            var study = new SealNoseFemStudy
            {
                Assumptions = "ASSUMPTION (no customer load spec): PA12_SLS E=1700 MPa, nu=0.40, rho=930 kg/m3, sigma_y=48 MPa, SF>=2.0 (sigma_allow=24 MPa); " +
                              Inv($"fixed XYZ at flange/bolt ring z in [{FixZMin:F0},{FixZMax:F0}] and r>={FixRMin:F0} mm; F_x=100 N + F_z=200 N distributed equally over all nodes z>=+{LoadZMin:F0} mm (top stub end z=+{PortManifold.TotalHalfLengthMm:F0}); ") +
                              "self weight g=9810 mm/s2 in -z. Linear static, small strain, isotropic (SLS anisotropy ignored).",
                MeshSizeMm = meshSizeMm,
                VoxelSizeMm = voxelSizeMm,
                ShellWallMm = ShellWallMm,
                RibHeightMm = RibHeightMm,
                RibWidthMm = RibWidthMm,
                RibCount = RibCount,
                YoungsModulusMPa = YoungsModulusMPa,
                Poisson = Poisson,
                DensityTonPerMm3 = DensityTonPerMm3,
                YieldMPa = YieldMPa,
                RequiredSafety = RequiredSafety,
                AllowableMPa = YieldMPa / RequiredSafety,
                ForceXN = ForceXN,
                ForceZN = ForceZN,
                GravityMmS2 = GravityMmS2
            };

            string femRoot = FemDir(repoRoot);
            string media = SealNoseExplorer.MediaDir(repoRoot);
            Directory.CreateDirectory(femRoot);
            Directory.CreateDirectory(media);

            foreach (string mode in SealNoseShellRibs.AllModes)
            {
                var r = new SealNoseFemModeResult { Mode = mode };
                study.Modes.Add(r);
                string dir = Path.Combine(femRoot, mode);
                Directory.CreateDirectory(dir);
                try
                {
                    Func<Vector3, float> shell = ShellSdf(mode);

                    // 1) watertight shell STL (O12)
                    var sw = Stopwatch.StartNew();
                    string stl = Path.Combine(dir, "shell.stl");
                    HiresStlStats st = TwoFluidHiresExporter.ExportSdfSlabbed(shell, SealNoseShellRibs.BoundsMin, SealNoseShellRibs.BoundsMax, stl,
                        new HiresExportOptions
                        {
                            VoxelSizeMm = voxelSizeMm,
                            SlabHeightMm = 10f,
                            SimplifyFlatRegions = true,
                            MaxSimplificationErrorMm = MathF.Max(0.01f, 0.05f * voxelSizeMm),
                            ProjectToSdf = true,
                            ProjectionIterations = 3
                        });
                    r.ShellStl = Path.GetRelativePath(repoRoot, stl);
                    r.StlTriangles = st.TriangleCount;
                    r.StlVolumeMm3 = st.VolumeMm3;
                    r.ExportSec = sw.Elapsed.TotalSeconds;
                    Console.WriteLine(Inv($"[fem] {mode}: STL {st.TriangleCount} tris, V={st.VolumeMm3:F0} mm³, {r.ExportSec:F1} s"));

                    // 2) render (4-view studio)
                    try
                    {
                        SealNoseStlRenderer.RenderSdf(shell, SealNoseShellRibs.BoundsMin, SealNoseShellRibs.BoundsMax,
                            Path.Combine(media, $"fem_{mode}.png"), SealNoseStlRenderer.SolidColor,
                            new RenderOptions { Width = 1600, Height = 1000, SdfResolutionScale = 0.5f, SdfMaxSteps = 220 });
                    }
                    catch (Exception ex) { Console.WriteLine($"[fem] {mode}: render failed: {ex.Message}"); }

                    // 3) direct conforming C3D8I voxel-hex mesh from the shell SDF (replaces gmsh) + CalculiX deck
                    sw.Restart();
                    HexMeshInfo hex = BuildHexInp(shell, dx, Path.Combine(dir, "shell.inp"));
                    r.MeshSec = sw.Elapsed.TotalSeconds;
                    r.ElementType = "C3D8I (hex voxel)";
                    r.Nodes = hex.Nodes;
                    r.Elements = hex.Elements;
                    r.FixedNodes = hex.FixedNodes;
                    r.LoadNodes = hex.LoadNodes;
                    r.MeshVolumeMm3 = hex.VolumeMm3;
                    r.MassG = r.MeshVolumeMm3 * DensityTonPerMm3 * 1e6; // t → g
                    r.DeviationNote = string.Format(CultureInfo.InvariantCulture,
                        "Voxel-hex C3D8I mesh at dx = {0:F2} mm (cell active if SDF(center) <= 0, largest 6-connected component kept, {1} loose voxels dropped{2}). " +
                        "Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; " +
                        "expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.",
                        dx, hex.DroppedElements, hex.FixBandWidened ? Inv($", fixation band widened to z in [{FixZMin - 1f:F0},{FixZMax + 1f:F0}], r>=54") : "");
                    Console.WriteLine(Inv($"[fem] {mode}: hex mesh {hex.Elements} el / {hex.Nodes} nodes, fixed {hex.FixedNodes}, load {hex.LoadNodes}, dropped {hex.DroppedElements}, {r.MeshSec:F1} s"));
                    if (hex.FixedNodes == 0 || hex.LoadNodes == 0)
                        throw new InvalidOperationException($"Empty node set (fixed {hex.FixedNodes}, load {hex.LoadNodes}).");

                    sw.Restart();
                    string frd = Path.Combine(dir, "shell.frd");
                    if (File.Exists(frd)) File.Delete(frd);
                    (int ccxCode, string ccxOut) = RunProcess("ccx", "-i shell", dir, CcxTimeoutSec);
                    File.WriteAllText(Path.Combine(dir, "ccx.log"), ccxOut);
                    r.SolveSec = sw.Elapsed.TotalSeconds;
                    if (!File.Exists(frd) || ccxOut.Contains("*ERROR", StringComparison.Ordinal))
                        throw new InvalidOperationException($"ccx failed (exit {ccxCode}), see {mode}/ccx.log.");

                    (double vm, double u) = ParseFrd(frd);
                    r.MaxVonMisesMPa = vm;
                    r.MaxDisplacementMm = u;
                    r.SafetyFactor = vm > 0 ? YieldMPa / vm : double.PositiveInfinity;
                    r.MeetsSafety = r.SafetyFactor >= RequiredSafety;
                    Console.WriteLine(Inv($"[fem] {mode}: {r.ElementType} {r.Nodes} nodes / {r.Elements} el, mass {r.MassG:F1} g, σvM {vm:F2} MPa, |u| {u:F3} mm, SF {r.SafetyFactor:F2}"));
                }
                catch (Exception ex)
                {
                    r.Error = ex.GetType().Name + ": " + ex.Message;
                    Console.WriteLine($"[fem] {mode}: ERROR {r.Error}");
                }
            }

            File.WriteAllText(Path.Combine(femRoot, "fem_results.json"), JsonSerializer.Serialize(study, Json));
            WriteSummary(repoRoot, study);
            return study;
        }

        // =============================================================================================================
        // Direct conforming C3D8I voxel-hex mesher (replaces gmsh: deterministic, no degenerate triangles)
        // =============================================================================================================
        public readonly record struct HexMeshInfo(int Nodes, int Elements, int DroppedElements, int FixedNodes, int LoadNodes,
                                                  bool FixBandWidened, double VolumeMm3);

        /// <summary>
        /// Rasterises SealNoseShellRibs.BoundsMin..BoundsMax with step <paramref name="stepMm"/>; voxel (i,j,k) is active if
        /// shellSdf(center) ≤ 0. Keeps only the largest 6-connected component (no loose nodes → no singular stiffness),
        /// shares grid-corner nodes (conforming) and writes a complete CalculiX deck with C3D8I elements.
        /// Node order (Abaqus/CalculiX brick): 1..4 = bottom face (−z) counter-clockwise seen from +z, 5..8 = top face above 1..4:
        /// (i,j,k) (i+1,j,k) (i+1,j+1,k) (i,j+1,k) | (i,j,k+1) (i+1,j,k+1) (i+1,j+1,k+1) (i,j+1,k+1) → Jacobian det = dx³ > 0.
        /// </summary>
        public static HexMeshInfo BuildHexInp(Func<Vector3, float> shellSdf, float stepMm, string inpPath)
        {
            if (!(stepMm > 0f)) throw new ArgumentOutOfRangeException(nameof(stepMm));
            float dx = stepMm;
            Vector3 o = SealNoseShellRibs.BoundsMin, ext = SealNoseShellRibs.BoundsMax - o;
            int nx = Math.Max(1, (int)MathF.Ceiling(ext.X / dx));
            int ny = Math.Max(1, (int)MathF.Ceiling(ext.Y / dx));
            int nz = Math.Max(1, (int)MathF.Ceiling(ext.Z / dx));
            long nCells = (long)nx * ny * nz;
            if (nCells > int.MaxValue / 2) throw new InvalidOperationException("hex grid too large");
            int Cell(int i, int j, int k) => (k * ny + j) * nx + i;

            // 1) classify voxel centres
            var active = new bool[nCells];
            System.Threading.Tasks.Parallel.For(0, nz, k =>
            {
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        var c = o + new Vector3((i + 0.5f) * dx, (j + 0.5f) * dx, (k + 0.5f) * dx);
                        active[Cell(i, j, k)] = shellSdf(c) <= 0f;
                    }
            });

            // 2) largest 6-connected component (iterative BFS, deterministic scan order)
            var label = new int[nCells];
            int bestLabel = 0, bestSize = 0, totalActive = 0, nextLabel = 0;
            var queue = new Queue<int>();
            for (int s = 0; s < nCells; s++)
            {
                if (!active[s] || label[s] != 0) continue;
                int lab = ++nextLabel, size = 0;
                label[s] = lab;
                queue.Enqueue(s);
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    size++;
                    int i = c % nx, j = (c / nx) % ny, k = c / (nx * ny);
                    void Visit(int ii, int jj, int kk)
                    {
                        if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) return;
                        int n = Cell(ii, jj, kk);
                        if (!active[n] || label[n] != 0) return;
                        label[n] = lab;
                        queue.Enqueue(n);
                    }
                    Visit(i - 1, j, k); Visit(i + 1, j, k);
                    Visit(i, j - 1, k); Visit(i, j + 1, k);
                    Visit(i, j, k - 1); Visit(i, j, k + 1);
                }
                totalActive += size;
                if (size > bestSize) { bestSize = size; bestLabel = lab; }
            }
            if (bestSize == 0) throw new InvalidOperationException("hex mesher: no active voxels");

            // 3) conforming corner nodes (1-based ids in first-use order) + elements
            int cx = nx + 1, cy = ny + 1;
            var nodeId = new int[(long)cx * cy * (nz + 1)];
            var nodePos = new List<Vector3>();
            var elems = new List<int[]>(bestSize);
            int Node(int i, int j, int k)
            {
                int key = (k * cy + j) * cx + i;
                if (nodeId[key] == 0)
                {
                    nodePos.Add(o + new Vector3(i * dx, j * dx, k * dx));
                    nodeId[key] = nodePos.Count;
                }
                return nodeId[key];
            }
            for (int k = 0; k < nz; k++)
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        if (label[Cell(i, j, k)] != bestLabel) continue;
                        int[] e =
                        {
                            Node(i, j, k), Node(i + 1, j, k), Node(i + 1, j + 1, k), Node(i, j + 1, k),
                            Node(i, j, k + 1), Node(i + 1, j, k + 1), Node(i + 1, j + 1, k + 1), Node(i, j + 1, k + 1)
                        };
                        // orientation check: (n2−n1)×(n4−n1)·(n5−n1) must be +dx³ (right-hand rule, V > 0)
                        Vector3 p1 = nodePos[e[0] - 1];
                        float det = Vector3.Dot(Vector3.Cross(nodePos[e[1] - 1] - p1, nodePos[e[3] - 1] - p1), nodePos[e[4] - 1] - p1);
                        if (!(det > 0f)) throw new InvalidOperationException($"hex mesher: non-positive element volume {det}");
                        elems.Add(e);
                    }

            // 4) node sets (with fallback band if the fixation set is empty)
            List<int> SelectFix(float zMin, float zMax, float rMin)
            {
                var l = new List<int>();
                for (int n = 0; n < nodePos.Count; n++)
                {
                    Vector3 p = nodePos[n];
                    if (p.Z >= zMin && p.Z <= zMax && MathF.Sqrt(p.X * p.X + p.Y * p.Y) >= rMin) l.Add(n + 1);
                }
                return l;
            }
            List<int> fix = SelectFix(FixZMin, FixZMax, FixRMin);
            bool widened = false;
            if (fix.Count == 0) { fix = SelectFix(FixZMin - 1f, FixZMax + 1f, 54f); widened = true; }
            var load = new List<int>();
            for (int n = 0; n < nodePos.Count; n++) if (nodePos[n].Z >= LoadZMin) load.Add(n + 1);
            Console.WriteLine(Inv($"[fem] hex: dx={dx:F2} grid {nx}x{ny}x{nz}, active {totalActive}, kept {bestSize}, nodes {nodePos.Count}, fixedNodes {fix.Count}{(widened ? " (widened band)" : "")}, loadNodes {load.Count}"));
            if (fix.Count == 0 || load.Count == 0)
                throw new InvalidOperationException($"hex mesher: empty node set (fixedNodes {fix.Count}, loadNodes {load.Count})");

            // 5) CalculiX deck
            using (var w = new StreamWriter(inpPath, false, new UTF8Encoding(false)))
            {
                w.WriteLine("*HEADING");
                w.WriteLine(Inv($"SealNose shell FEM, C3D8I voxel hex dx={dx:F3} mm - ALL loads/material are ASSUMPTIONS"));
                w.WriteLine("*NODE, NSET=NALL");
                for (int n = 0; n < nodePos.Count; n++)
                {
                    Vector3 p = nodePos[n];
                    w.WriteLine(Inv($"{n + 1}, {p.X:R}, {p.Y:R}, {p.Z:R}"));
                }
                w.WriteLine("*ELEMENT, TYPE=C3D8I, ELSET=SHELL");
                for (int i = 0; i < elems.Count; i++)
                {
                    int[] e = elems[i];
                    w.WriteLine(Inv($"{i + 1}, {e[0]}, {e[1]}, {e[2]}, {e[3]}, {e[4]}, {e[5]}, {e[6]}, {e[7]}"));
                }
                WriteSet(w, "*NSET, NSET=NFIX", fix);
                WriteSet(w, "*NSET, NSET=NLOAD", load);
                w.WriteLine("*MATERIAL, NAME=PA12_SLS");
                w.WriteLine("*ELASTIC");
                w.WriteLine(Inv($"{YoungsModulusMPa:R}, {Poisson:R}"));
                w.WriteLine("*DENSITY");
                w.WriteLine(Inv($"{DensityTonPerMm3:E3}"));
                w.WriteLine("*SOLID SECTION, ELSET=SHELL, MATERIAL=PA12_SLS");
                w.WriteLine("*BOUNDARY");
                w.WriteLine("NFIX, 1, 3");
                w.WriteLine("*STEP");
                w.WriteLine("*STATIC");
                w.WriteLine("*DLOAD");
                w.WriteLine(Inv($"SHELL, GRAV, {GravityMmS2:R}, 0., 0., -1."));
                w.WriteLine("*CLOAD");
                w.WriteLine(Inv($"NLOAD, 1, {ForceXN / load.Count:E6}"));
                w.WriteLine(Inv($"NLOAD, 3, {ForceZN / load.Count:E6}"));
                w.WriteLine("*NODE FILE");
                w.WriteLine("U");
                // *EL FILE S: ccx extrapolates integration-point stresses to the nodes and writes the nodal STRESS block to .frd (parsed by ParseFrd)
                w.WriteLine("*EL FILE");
                w.WriteLine("S");
                w.WriteLine("*NODE PRINT, NSET=NALL");
                w.WriteLine("U");
                w.WriteLine("*END STEP");
            }

            double vol = (double)elems.Count * dx * dx * dx;
            return new HexMeshInfo(nodePos.Count, elems.Count, totalActive - bestSize, fix.Count, load.Count, widened, vol);
        }

        private static void WriteSet(StreamWriter w, string header, List<int> ids)
        {
            w.WriteLine(header);
            for (int i = 0; i < ids.Count; i += 8)
                w.WriteLine(string.Join(", ", ids.Skip(i).Take(8).Select(x => x.ToString(CultureInfo.InvariantCulture))) + (i + 8 < ids.Count ? "," : ""));
        }

        /// <summary>Max nodal von Mises [MPa] (from the extrapolated STRESS block) and max |U| [mm] from a CalculiX .frd.</summary>
        private static (double MaxVm, double MaxU) ParseFrd(string path)
        {
            double maxVm = 0, maxU = 0;
            string block = "";
            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith(" -4", StringComparison.Ordinal))
                {
                    block = line.Length > 5 ? line.Substring(5).Trim().Split(' ')[0] : "";
                    continue;
                }
                if (line.StartsWith(" -3", StringComparison.Ordinal)) { block = ""; continue; }
                if (!line.StartsWith(" -1", StringComparison.Ordinal) || block.Length == 0) continue;
                if (block != "DISP" && block != "STRESS") continue;
                // fixed width: " -1" + I10 node + n × E12.5
                var v = new List<double>(6);
                for (int pos = 13; pos + 12 <= line.Length; pos += 12)
                    if (double.TryParse(line.AsSpan(pos, 12), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) v.Add(d);
                if (block == "DISP" && v.Count >= 3)
                    maxU = Math.Max(maxU, Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]));
                else if (block == "STRESS" && v.Count >= 6)
                {
                    double sx = v[0], sy = v[1], sz = v[2], txy = v[3], tyz = v[4], tzx = v[5];
                    double vm = Math.Sqrt(0.5 * ((sx - sy) * (sx - sy) + (sy - sz) * (sy - sz) + (sz - sx) * (sz - sx))
                                          + 3.0 * (txy * txy + tyz * tyz + tzx * tzx));
                    if (double.IsFinite(vm)) maxVm = Math.Max(maxVm, vm);
                }
            }
            return (maxVm, maxU);
        }

        // =============================================================================================================
        private static (int ExitCode, string Output) RunProcess(string file, string args, string workDir, int timeoutSec)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["OMP_NUM_THREADS"] = Math.Max(1, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            const int MaxChars = 65536;
            void AppendCapped(string? line)
            {
                if (line == null) return;
                lock (sb)
                {
                    if (sb.Length > MaxChars) sb.Remove(0, sb.Length - MaxChars / 2);
                    sb.AppendLine(line);
                }
            }
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => AppendCapped(e.Data);
            p.ErrorDataReceived += (_, e) => AppendCapped(e.Data);
            try { p.Start(); }
            catch (Exception ex) { return (-1, $"cannot start '{file}': {ex.Message}"); }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutSec * 1000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                lock (sb) sb.AppendLine($"TIMEOUT after {timeoutSec} s");
                return (-2, sb.ToString());
            }
            p.WaitForExit();
            lock (sb) return (p.ExitCode, sb.ToString());
        }

        // =============================================================================================================
        private static void WriteSummary(string repoRoot, SealNoseFemStudy s)
        {
            var md = new StringBuilder();
            md.AppendLine("# FEM shell-rib study (C3D8I voxel-hex + CalculiX)");
            md.AppendLine();
            md.AppendLine("**ASSUMPTIONS (no customer load specification exists):**");
            md.AppendLine();
            md.AppendLine(Inv($"- Material PA12_SLS (ASSUMPTION): E = {s.YoungsModulusMPa:F0} MPa, ν = {s.Poisson:F2}, ρ = 930 kg/m³, σ_y = {s.YieldMPa:F0} MPa, required SF ≥ {s.RequiredSafety:F1} → σ_zul = {s.AllowableMPa:F0} MPa. Isotropic, linear elastic (SLS anisotropy / creep ignored)."));
            md.AppendLine(Inv($"- Support (ASSUMPTION): fixed XYZ at all nodes with z ∈ [{FixZMin:F0}, {FixZMax:F0}] mm and r ≥ {FixRMin:F0} mm (flange / bolt ring, Ø134 flange, 8 × Ø5.5 holes)."));
            md.AppendLine(Inv($"- Loads (ASSUMPTION): F_x = {s.ForceXN:F0} N transverse + F_z = {s.ForceZN:F0} N axial, equally distributed over all nodes z ≥ +{LoadZMin:F0} mm; self weight g = {s.GravityMmS2:F0} mm/s² in −z."));
            md.AppendLine(Inv($"- Geometry: hollow shell = OuterBodySdf(mode) minus FullDomain inset by {s.ShellWallMm:F1} mm (core + loft + stubs; stub ends closed by a {s.ShellWallMm:F1} mm cap), ribs h = {s.RibHeightMm:F1} mm, b = {s.RibWidthMm:F1} mm, n = {s.RibCount}. STL via O12 at {s.VoxelSizeMm:F2} mm (render/reference only); FEM mesh = direct conforming C3D8I voxel-hex mesh from the shell SDF, dx = {s.MeshSizeMm:F2} mm."));
            md.AppendLine();
            md.AppendLine("| Mode | Element | Nodes | Elements | Mass [g] | σ_vM max [MPa] | |u| max [mm] | SF = σ_y/σ_max | SF ≥ 2 | Image |");
            md.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---|---|");
            foreach (SealNoseFemModeResult r in s.Modes)
                md.AppendLine(r.Error != null
                    ? $"| {r.Mode} | ERROR: {r.Error} | | | | | | | | media/fem_{r.Mode}.png |"
                    : Inv($"| {r.Mode} | {r.ElementType} | {r.Nodes} | {r.Elements} | {r.MassG:F1} | {r.MaxVonMisesMPa:F2} | {r.MaxDisplacementMm:F3} | {r.SafetyFactor:F2} | {(r.MeetsSafety ? "yes" : "NO")} | media/fem_{r.Mode}.png |"));
            md.AppendLine();
            md.AppendLine("## Assessment");
            md.AppendLine();
            SealNoseFemModeResult? smooth = s.Modes.FirstOrDefault(m => m.Mode == SealNoseShellRibs.Smooth && m.Error == null);
            List<SealNoseFemModeResult> ok = s.Modes.Where(m => m.Error == null).ToList();
            if (smooth != null && smooth.MeetsSafety)
                md.AppendLine("- smooth shell already satisfies SF ≥ 2.0 under the assumed load case; ribs primarily serve stiffness/buckling margin and visual identity.");
            else if (smooth != null)
                md.AppendLine(Inv($"- The smooth shell does NOT meet SF ≥ 2.0 under the assumed load case (SF = {smooth.SafetyFactor:F2}); reinforcement is structurally required."));
            if (smooth != null)
                foreach (SealNoseFemModeResult r in ok.Where(m => m.Mode != SealNoseShellRibs.Smooth))
                    md.AppendLine(Inv($"- {r.Mode}: mass {r.MassG - smooth.MassG:+0.0;-0.0} g vs. smooth, σ_max {r.MaxVonMisesMPa:F2} MPa ({(smooth.MaxVonMisesMPa > 0 ? 100.0 * (r.MaxVonMisesMPa / smooth.MaxVonMisesMPa - 1.0) : 0):+0;-0} %), |u| {r.MaxDisplacementMm:F3} mm ({(smooth.MaxDisplacementMm > 0 ? 100.0 * (r.MaxDisplacementMm / smooth.MaxDisplacementMm - 1.0) : 0):+0;-0} %)."));
            md.AppendLine("- Caveats: linear static only (no buckling / creep / fatigue / thermal stress); peak stresses at the fixed-node boundary and re-entrant corners (bolt holes, rib roots) are partly mesh-dependent singularities; " +
                          "the voxel-hex mesh has a staircase boundary (wall thickness quantised to dx, ~1 C3D8I element through the 2.6 mm wall — incompatible modes capture linear bending well) " +
                          "and produces artificial stress peaks at voxel edges/corners. Results are for comparison between modes, not certification.");
            foreach (SealNoseFemModeResult r in s.Modes.Where(m => m.DeviationNote != null))
                md.AppendLine($"- {r.Mode}: {r.DeviationNote}");
            Directory.CreateDirectory(SealNoseExplorer.LogbookDir(repoRoot));
            File.WriteAllText(Path.Combine(SealNoseExplorer.LogbookDir(repoRoot), "fem_summary.md"), md.ToString());
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
