using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class FemMultiLoadAndCouplingTests : IDisposable
    {
        private readonly string _tempRoot;

        public FemMultiLoadAndCouplingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_multiload_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static FemOptions BaseOptions() => new()
        {
            Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" }
        };

        // ------------------------------------------------------------------------------------------------
        // 1. FemOptions validation & ResolveMetricLoads
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void Validate_Accepts_Valid_LoadCases_Moment_RemoteForce_And_Centrifugal()
        {
            FemOptions opts = BaseOptions();
            opts.LoadCases = new List<FemLoadCaseSpec>
            {
                new()
                {
                    Name = "Bending-Z",
                    Weight = 2.0,
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 12.5, 0.0 } }
                    }
                },
                new()
                {
                    Name = "Spin & Offset",
                    Weight = 1.0,
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new()
                        {
                            Zone = "tip",
                            Type = FemBoundaryConditionType.RemoteForce,
                            ForceN = new[] { 0.0, 50.0, 0.0 },
                            ReferencePointMm = new[] { 120.0, 0.0, 10.0 }
                        }
                    },
                    Centrifugal = new FemCentrifugalSpec
                    {
                        Rpm = 6000.0,
                        AxisOriginMm = new[] { 0.0, 0.0, 0.0 },
                        AxisDirection = new[] { 0.0, 0.0, 2.0 }
                    }
                }
            };

            IReadOnlyList<string> warnings = opts.Validate();
            Assert.Empty(warnings);
            Assert.Equal(2, opts.GetEffectiveLoadCases().Count);
            Assert.Equal("Bending_Z", FemLoadCaseSpec.SafeName("Bending-Z"));
            Assert.Equal("Spin___Offset", FemLoadCaseSpec.SafeName("Spin & Offset"));
        }

        [Fact]
        public void Validate_Rejects_Invalid_LoadCases_Names_And_Weights()
        {
            // Empty name
            FemOptions emptyName = BaseOptions();
            emptyName.LoadCases = new List<FemLoadCaseSpec>
            {
                new() { Name = "  ", BoundaryConditions = { new() { Zone = "root", Type = FemBoundaryConditionType.Fixed } } }
            };
            Assert.Contains("[CONFIG]", Assert.Throws<InvalidOperationException>(() => emptyName.Validate()).Message);

            // Duplicate after sanitization (case-insensitive)
            FemOptions dupName = BaseOptions();
            dupName.LoadCases = new List<FemLoadCaseSpec>
            {
                new() { Name = "Case-1", BoundaryConditions = { new() { Zone = "root", Type = FemBoundaryConditionType.Fixed } } },
                new() { Name = "case 1", BoundaryConditions = { new() { Zone = "root", Type = FemBoundaryConditionType.Fixed } } }
            };
            Assert.Contains("unique", Assert.Throws<InvalidOperationException>(() => dupName.Validate()).Message, StringComparison.OrdinalIgnoreCase);

            // Non-positive weight
            FemOptions badWeight = BaseOptions();
            badWeight.LoadCases = new List<FemLoadCaseSpec>
            {
                new() { Name = "LC1", Weight = 0.0, BoundaryConditions = { new() { Zone = "root", Type = FemBoundaryConditionType.Fixed } } }
            };
            Assert.Contains("Weight", Assert.Throws<InvalidOperationException>(() => badWeight.Validate()).Message);

            // Warning when load case lacks support and when top-level loads are also set
            FemOptions warnOpts = BaseOptions();
            warnOpts.GravityMmS2 = new[] { 0.0, 0.0, -9810.0 };
            warnOpts.LoadCases = new List<FemLoadCaseSpec>
            {
                new() { Name = "NoSupport", BoundaryConditions = { new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -10.0 } } } }
            };
            IReadOnlyList<string> warnings = warnOpts.Validate();
            Assert.Contains(warnings, w => w.Contains("no displacement support", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(warnings, w => w.Contains("top-level", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Validate_Rejects_Invalid_Moment_RemoteForce_And_Centrifugal_And_Warns_On_Ignored_Fields()
        {
            // Zero moment
            FemOptions zeroMoment = BaseOptions();
            zeroMoment.BoundaryConditions.Add(new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 0.0, 0.0 } });
            Assert.Contains("MomentNm", Assert.Throws<InvalidOperationException>(() => zeroMoment.Validate()).Message);

            // Missing RemoteForce ForceN
            FemOptions missingRemoteForce = BaseOptions();
            missingRemoteForce.BoundaryConditions.Add(new() { Zone = "tip", Type = FemBoundaryConditionType.RemoteForce });
            Assert.Contains("ForceN", Assert.Throws<InvalidOperationException>(() => missingRemoteForce.Validate()).Message);

            // Invalid ReferencePointMm
            FemOptions badRef = BaseOptions();
            badRef.BoundaryConditions.Add(new()
            {
                Zone = "tip",
                Type = FemBoundaryConditionType.RemoteForce,
                ForceN = new[] { 1.0, 0.0, 0.0 },
                ReferencePointMm = new[] { double.NaN, 0.0, 0.0 }
            });
            Assert.Contains("ReferencePointMm", Assert.Throws<InvalidOperationException>(() => badRef.Validate()).Message);

            // Negative RPM
            FemOptions negRpm = BaseOptions();
            negRpm.Centrifugal = new FemCentrifugalSpec { Rpm = -100.0 };
            Assert.Contains("Rpm", Assert.Throws<InvalidOperationException>(() => negRpm.Validate()).Message);

            // Zero AxisDirection
            FemOptions zeroAxis = BaseOptions();
            zeroAxis.Centrifugal = new FemCentrifugalSpec { Rpm = 1000.0, AxisDirection = new[] { 0.0, 0.0, 0.0 } };
            Assert.Contains("AxisDirection", Assert.Throws<InvalidOperationException>(() => zeroAxis.Validate()).Message);

            // Ignored coupling fields produce warning
            FemOptions ignoredFields = BaseOptions();
            ignoredFields.BoundaryConditions.Add(new()
            {
                Zone = "tip",
                Type = FemBoundaryConditionType.TotalForce,
                ForceN = new[] { 0.0, 0.0, -10.0 },
                MomentNm = new[] { 0.0, 5.0, 0.0 },
                ReferencePointMm = new[] { 1.0, 2.0, 3.0 }
            });
            IReadOnlyList<string> warnings = ignoredFields.Validate();
            Assert.Contains(warnings, w => w.Contains("MomentNm") && w.Contains("ReferencePointMm"));
        }

        [Fact]
        public void CentrifugalSpec_Computes_OmegaSquared_And_UnitAxis()
        {
            var spec = new FemCentrifugalSpec
            {
                Rpm = 3000.0,
                AxisOriginMm = new[] { 10.0, 20.0, 30.0 },
                AxisDirection = new[] { 0.0, 3.0, 4.0 }
            };
            double expectedOmega = 2.0 * Math.PI * 3000.0 / 60.0;
            Assert.Equal(expectedOmega * expectedOmega, spec.ComputeOmegaSquared(), 9);
            double[] u = spec.GetUnitAxis();
            Assert.Equal(0.0, u[0], 12);
            Assert.Equal(0.6, u[1], 12);
            Assert.Equal(0.8, u[2], 12);
        }

        [Fact]
        public void ResolveMetricLoads_Resolves_Across_All_LoadCases_Without_Mutating_Original()
        {
            FemOptions opts = BaseOptions();
            opts.LoadCases = new List<FemLoadCaseSpec>
            {
                new()
                {
                    Name = "Aero",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new()
                        {
                            Zone = "wing",
                            Type = FemBoundaryConditionType.TotalForce,
                            LoadFromMetrics = new[] { "LiftCoeff", "RefArea" },
                            LoadMetricScale = 2.0,
                            ForceDirection = new[] { 0.0, 0.0, 10.0 }
                        }
                    }
                },
                new()
                {
                    Name = "Pressure",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new()
                        {
                            Zone = "wall",
                            Type = FemBoundaryConditionType.Pressure,
                            PressureMPa = 0.5,
                            LoadFromMetrics = new[] { "DeltaP" },
                            LoadMetricScale = 1e-6
                        }
                    }
                }
            };

            var metrics = new Dictionary<string, float>
            {
                ["LiftCoeff"] = 1.5f,
                ["RefArea"] = 20.0f,
                ["DeltaP"] = 250_000f
            };

            FemOptions resolved = opts.ResolveMetricLoads(metrics);
            Assert.NotSame(opts, resolved);
            Assert.NotNull(opts.LoadCases[0].BoundaryConditions[1].LoadFromMetrics);
            Assert.Null(resolved.LoadCases![0].BoundaryConditions[1].LoadFromMetrics);
            Assert.Equal(new[] { 0.0, 0.0, 60.0 }, resolved.LoadCases[0].BoundaryConditions[1].ForceN!);
            Assert.Equal(0.75, resolved.LoadCases[1].BoundaryConditions[1].PressureMPa, 6);

            // Missing metric throws FemLoadMetricMissing
            var ex = Assert.Throws<FemSolveException>(() =>
                opts.ResolveMetricLoads(new Dictionary<string, float> { ["LiftCoeff"] = 1.0f }));
            Assert.Equal("FemLoadMetricMissing", ex.ReasonCode);
        }

        // ------------------------------------------------------------------------------------------------
        // 2. CalculixDeckGenerator: Couplings, Centrifugal, Multi-Step OP=NEW
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void DeckGenerator_Writes_DistributingCoupling_Centrifugal_And_MultiStep_OpNew()
        {
            var meta = new FemMeshMeta
            {
                MaxNodeId = 100,
                NodeCount = 100,
                SupportNodeCount = 6,
                ZoneNodes = new Dictionary<string, List<int>>
                {
                    ["root"] = new() { 1, 2, 3, 4 },
                    ["side"] = new() { 5, 6 },
                    ["tip"] = new() { 10, 11, 12 }
                },
                ZoneCentroidsMm = new Dictionary<string, double[]>
                {
                    ["tip"] = new[] { 100.0, 0.0, 0.0 }
                },
                ZoneCouplingFaces = new Dictionary<string, List<FemZoneFace>>
                {
                    ["tip"] = new() { new FemZoneFace(1, "S2"), new FemZoneFace(2, "S3") }
                },
                ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>
                {
                    ["tip"] = new() { [10] = 0.25, [11] = 0.25, [12] = 0.5 }
                }
            };

            FemOptions opts = BaseOptions();
            opts.LoadCases = new List<FemLoadCaseSpec>
            {
                new()
                {
                    Name = "PureMoment",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 12.5, 0.0 } }
                    }
                },
                new()
                {
                    Name = "SpinAndRemote",
                    BoundaryConditions = new List<FemBoundaryConditionSpec>
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "side", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1.0, 0.0 } },
                        new()
                        {
                            Zone = "tip",
                            Type = FemBoundaryConditionType.RemoteForce,
                            ForceN = new[] { 0.0, 0.0, -200.0 },
                            ReferencePointMm = new[] { 100.0, 0.0, 0.0 } // same as centroid -> deduplicated!
                        }
                    },
                    Centrifugal = new FemCentrifugalSpec
                    {
                        Rpm = 6000.0,
                        AxisOriginMm = new[] { 10.0, 20.0, 30.0 },
                        AxisDirection = new[] { 0.0, 3.0, 4.0 } // unnormalized -> must write 0, 0.6, 0.8 (not 10, 23, 34!)
                    }
                }
            };

            string dir = Path.Combine(_tempRoot, "deck_multi");
            Directory.CreateDirectory(dir);
            CalculixDeck deck = CalculixDeckGenerator.GenerateDeck(dir, "mesh.inp", opts, meta);
            string text = File.ReadAllText(deck.JobInpPath);

            // Single deduplicated coupling at ref node 101
            Assert.Single(deck.Couplings);
            Assert.Equal(101, deck.Couplings[0].RefNodeId);

            // Coupling cards must appear before the first *STEP
            int firstStepIdx = text.IndexOf("*STEP", StringComparison.Ordinal);
            int coupIdx = text.IndexOf("*COUPLING, CONSTRAINT NAME=COUP_0, REF NODE=101, SURFACE=SURF_COUP_0, TYPE=DISTRIBUTING", StringComparison.Ordinal);
            int distIdx = text.IndexOf("*DISTRIBUTING\n1, 6", StringComparison.Ordinal);
            if (distIdx < 0) distIdx = text.IndexOf("*DISTRIBUTING\r\n1, 6", StringComparison.Ordinal);
            Assert.True(coupIdx > 0 && coupIdx < firstStepIdx, "Expected *COUPLING, TYPE=DISTRIBUTING before *STEP.");
            Assert.True(distIdx > coupIdx && distIdx < firstStepIdx, "Expected *DISTRIBUTING with 1, 6 before *STEP.");

            // Split into steps
            string[] steps = text.Split("*STEP", StringSplitOptions.None);
            Assert.Equal(3, steps.Length); // header + 2 steps

            // Step 1: MomentNm = 12.5 N·m -> 12500 N·mm on DOF 5, OP=NEW on all load/BC cards
            string step1 = steps[1];
            Assert.Contains("*BOUNDARY, OP=NEW", step1);
            Assert.Contains("*CLOAD, OP=NEW", step1);
            Assert.Contains("*DSLOAD, OP=NEW", step1);
            Assert.Contains("*DLOAD, OP=NEW", step1);
            Assert.Contains("101, 5, 12500", step1);
            Assert.DoesNotContain("CENTRIF", step1);
            Assert.Contains(GmshFemMesher.SupportNodeSetName + "_LC0", step1); // LC0 supports only root (4 nodes < 6 union)

            // Step 2: RemoteForce on DOF 3, CENTRIF with omega^2 and unit vector (0, 0.6, 0.8)
            string step2 = steps[2];
            Assert.Contains("*BOUNDARY, OP=NEW", step2);
            Assert.Contains("*CLOAD, OP=NEW", step2);
            Assert.Contains("*DSLOAD, OP=NEW", step2);
            Assert.Contains("*DLOAD, OP=NEW", step2);
            Assert.Contains("101, 3, -200", step2);
            double expectedOmega2 = Math.Pow(2.0 * Math.PI * 6000.0 / 60.0, 2);
            string expectedCentrif = FormattableString.Invariant($"EALL, CENTRIF, {expectedOmega2:G12}, 10, 20, 30, 0, 0.6, 0.8");
            Assert.Contains(expectedCentrif, step2);
            Assert.Contains($"NSET={GmshFemMesher.SupportNodeSetName},", step2); // LC1 supports root + side (6 == union)
        }

        // ------------------------------------------------------------------------------------------------
        // 3. FemCouplingDistribution, Centrifugal Quadrature, Physics Gates & Multi-Step Parser
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void CouplingDistribution_Preserves_Statics_And_Work_Conjugacy()
        {
            // Square face in x = 100 plane with 4 nodes
            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 100, -5, -5),
                [2] = new(2, 100,  5, -5),
                [3] = new(3, 100,  5,  5),
                [4] = new(4, 100, -5,  5)
            };
            var weights = new Dictionary<int, double> { [1] = 0.25, [2] = 0.25, [3] = 0.25, [4] = 0.25 };
            double[] refPt = { 120.0, 2.0, -3.0 }; // offset from centroid (100, 0, 0)

            var dist = new FemCouplingDistribution("tip", refPt, weights, nodes);
            double[] F = { 10.0, -25.0, 40.0 };
            double[] M = { 500.0, -800.0, 300.0 }; // N·mm

            var nodalForces = dist.NodalForces(F, M).ToList();

            // Check force balance: Σ f_i == F
            double[] sumF = new double[3];
            double[] sumMRef = new double[3];
            foreach (var (id, f) in nodalForces)
            {
                FemNode n = nodes[id];
                double[] r = { n.X - refPt[0], n.Y - refPt[1], n.Z - refPt[2] };
                sumF[0] += f[0]; sumF[1] += f[1]; sumF[2] += f[2];
                sumMRef[0] += r[1] * f[2] - r[2] * f[1];
                sumMRef[1] += r[2] * f[0] - r[0] * f[2];
                sumMRef[2] += r[0] * f[1] - r[1] * f[0];
            }
            for (int d = 0; d < 3; d++)
            {
                Assert.Equal(F[d], sumF[d], 8);
                Assert.Equal(M[d], sumMRef[d], 8);
            }

            // Check work conjugacy for an arbitrary displacement field: Σ f_i · u_i == F · u_ref + M · θ_ref
            var disp = new Dictionary<int, (double Ux, double Uy, double Uz)>
            {
                [1] = (0.12, -0.04, 0.31),
                [2] = (0.15, -0.02, 0.27),
                [3] = (0.09,  0.03, 0.25),
                [4] = (0.07,  0.01, 0.33)
            };
            double nodalWork = nodalForces.Sum(nf =>
            {
                var u = disp[nf.NodeId];
                return nf.Force[0] * u.Ux + nf.Force[1] * u.Uy + nf.Force[2] * u.Uz;
            });
            var (uRef, thetaRef) = dist.Motion(disp);
            double refWork = F[0] * uRef[0] + F[1] * uRef[1] + F[2] * uRef[2]
                           + M[0] * thetaRef[0] + M[1] * thetaRef[1] + M[2] * thetaRef[2];
            Assert.Equal(nodalWork, refWork, 10);
        }

        [Fact]
        public void PhysicsGates_Centrifugal_Quadrature_Matches_Exact_Volume_Integral_On_C3D10()
        {
            // Single straight-sided C3D10 tetrahedron shifted away from Z axis
            var corners = new[]
            {
                new FemNode(1, 10, 0, 0),
                new FemNode(2, 20, 0, 0),
                new FemNode(3, 10, 12, 0),
                new FemNode(4, 10, 0, 15)
            };
            var nodes = new Dictionary<int, FemNode>();
            foreach (FemNode c in corners) nodes[c.Id] = c;
            (int A, int B)[] edges = { (0, 1), (1, 2), (2, 0), (0, 3), (1, 3), (2, 3) };
            for (int e = 0; e < 6; e++)
            {
                FemNode a = corners[edges[e].A], b = corners[edges[e].B];
                nodes[5 + e] = new FemNode(5 + e, 0.5 * (a.X + b.X), 0.5 * (a.Y + b.Y), 0.5 * (a.Z + b.Z));
            }
            var elements = new List<FemTetElement>
            {
                new() { Id = 1, Order = 2, Nodes = Enumerable.Range(1, 10).ToArray() }
            };

            FemOptions opts = BaseOptions();
            opts.Centrifugal = new FemCentrifugalSpec
            {
                Rpm = 6000.0,
                AxisOriginMm = new[] { 0.0, 0.0, 0.0 },
                AxisDirection = new[] { 0.0, 0.0, 1.0 }
            };

            var meta = new FemMeshMeta { BBoxDiagonalMm = 25.0 };
            Dictionary<int, double[]> f = FemPhysicsGates.AssembleNodalLoads(opts, meta, nodes, elements, out double scale);

            double[] total = new double[3];
            foreach (double[] v in f.Values)
            {
                total[0] += v[0]; total[1] += v[1]; total[2] += v[2];
            }

            // Analytical integral: ∫_V ρ ω² r_⊥ dV = ρ ω² V (x_centroid, y_centroid, 0)
            double vol = (10.0 * 12.0 * 15.0) / 6.0; // 300 mm³
            double xc = (10 + 20 + 10 + 10) / 4.0;   // 12.5 mm
            double yc = (0 + 0 + 12 + 0) / 4.0;      // 3.0 mm
            double rho = opts.Material.ResolveEffective().DensityTonnePerMm3;
            double omega2 = opts.Centrifugal.ComputeOmegaSquared();

            Assert.Equal(rho * omega2 * vol * xc, total[0], 10);
            Assert.Equal(rho * omega2 * vol * yc, total[1], 10);
            Assert.Equal(0.0, total[2], 12);
            Assert.Equal(Math.Sqrt(total[0] * total[0] + total[1] * total[1]), scale, 10);
        }

        [Fact]
        public void PhysicsGates_PureMoment_ZeroNetForce_Is_Protected_And_Catches_Lost_Moment()
        {
            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, -5, -5),
                [2] = new(2, 100, -5, -5),
                [3] = new(3, 100,  5, -5),
                [4] = new(4, 100,  5,  5),
                [5] = new(5, 100, -5,  5)
            };
            var meta = new FemMeshMeta
            {
                BBoxDiagonalMm = 100.0,
                ZoneNodes = new() { ["root"] = new() { 1 }, ["tip"] = new() { 2, 3, 4, 5 } },
                ZoneCentroidsMm = new() { ["tip"] = new[] { 100.0, 0.0, 0.0 } },
                ZoneForceWeights = new() { ["tip"] = new() { [2] = 0.25, [3] = 0.25, [4] = 0.25, [5] = 0.25 } }
            };
            FemOptions opts = BaseOptions();
            opts.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 10.0, 0.0 } }
            };

            // Zero strain energy & zero displacements -> pure moment was lost: equilibrium looks 0/scale == 0,
            // so the energy gate MUST catch it!
            var zeroParsed = new FemParseResult
            {
                DisplacementsMm = nodes.Keys.ToDictionary(id => id, _ => (0.0, 0.0, 0.0)),
                SupportReactionN = new[] { 0.0, 0.0, 0.0 },
                DatTotalEnergyNmm = 0.0
            };

            FemGateReport report = FemPhysicsGates.Evaluate(
                opts, meta, nodes, Array.Empty<FemTetElement>(), zeroParsed, solverWarnings: 0, throwOnViolation: false);
            Assert.True(report.LoadScaleN > 0.0, "Zero-net-force pure moment must still have a positive load scale.");
            Assert.Equal(0.0, report.EquilibriumError, 12);
            Assert.Equal(1.0, report.EnergyError, 12);

            var ex = Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(opts, meta, nodes, Array.Empty<FemTetElement>(), zeroParsed, solverWarnings: 0, throwOnViolation: true));
            Assert.Equal("FemEnergy", ex.ReasonCode);
        }

        [Fact]
        public void ScanSolverLog_Ignores_Harmless_Coupling_And_OpNew_Warnings_But_Counts_Real_Ones()
        {
            string log =
                "*WARNING reading *COUPLING: parameter not recognized:\n"
              + "         TYPE=DISTRIBUTING\n"
              + "*WARNING reading *COUPLING. Card image:\n"
              + "         *COUPLING,CONSTRAINTNAME=COUP_0,REFNODE=101,SURFACE=SURF_COUP_0,TYPE=DISTRIBUTING\n"
              + "*WARNING reading *DLOAD: parameter not recognized:\n"
              + "         OP=NEW\n"
              + "*WARNING reading *DLOAD. Card image:\n"
              + "         *DLOAD,OP=NEW\n"
              + "*WARNING in something_real: check element quality\n";

            Assert.Equal(1, FemPhysicsGates.ScanSolverLog(log));
        }

        [Fact]
        public void Parser_And_Solver_Handle_MultiStep_Frd_Dat_Envelope_And_PerLoadCase_Metrics()
        {
            // Minimal 1-element C3D4 mesh + synthetic 2-step .frd/.dat + stub ccx runner
            string caseDir = Path.Combine(_tempRoot, "multi_solve");
            Directory.CreateDirectory(caseDir);

            string meshInp = Path.Combine(caseDir, "mesh.inp");
            File.WriteAllText(meshInp, string.Join('\n', new[]
            {
                "*NODE, NSET=NALL",
                "1, 0, 0, 0",
                "2, 10, 0, 0",
                "3, 0, 10, 0",
                "4, 0, 0, 10",
                "*ELEMENT, TYPE=C3D4, ELSET=EALL",
                "1, 1, 2, 3, 4",
                "*NSET, NSET=N_root",
                "1, 3, 4",
                "*NSET, NSET=N_tip",
                "2",
                $"*NSET, NSET={GmshFemMesher.SupportNodeSetName}",
                "1, 3, 4"
            }));

            var meta = new FemMeshMeta
            {
                NodeCount = 4,
                MaxNodeId = 4,
                ElementCount = 1,
                BBoxDiagonalMm = Math.Sqrt(300.0),
                TotalVolumeMm3 = 1000.0 / 6.0,
                SupportNodeCount = 3,
                ZoneNodes = new() { ["root"] = new() { 1, 3, 4 }, ["tip"] = new() { 2 } },
                ZoneForceWeights = new() { ["tip"] = new() { [2] = 1.0 } }
            };
            File.WriteAllText(Path.Combine(caseDir, "mesh_meta.json"), JsonSerializer.Serialize(meta));

            FemOptions opts = BaseOptions();
            opts.ExportVtu = false;
            opts.LoadCases = new List<FemLoadCaseSpec>
            {
                new()
                {
                    Name = "Push-Z",
                    BoundaryConditions = new()
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, 100.0 } }
                    }
                },
                new()
                {
                    Name = "Push-Y",
                    BoundaryConditions = new()
                    {
                        new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                        new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 200.0, 0.0 } }
                    }
                }
            };

            // Step 1: Fz = 100 N, uz(2) = 0.2 mm -> U = 0.5 * 100 * 0.2 = 10 N·mm, sxx = 40 MPa
            // Step 2: Fy = 200 N, uy(2) = 0.5 mm -> U = 0.5 * 200 * 0.5 = 50 N·mm, sxx = 110 MPa (governing)
            var runner = new StubCcxRunner(dir =>
            {
                string frd = string.Join('\n', new[]
                {
                    "    1PSTEP                         1           1           1",
                    " -4  DISP        4    1",
                    " -1         1 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         2 0.00000E+00 0.00000E+00 2.00000E-01",
                    " -1         3 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         4 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1       999 9.99999E+05 0.00000E+00 0.00000E+00", // synthetic node > MaxNodeId -> must be ignored
                    " -3",
                    " -4  STRESS      6    1",
                    " -1         1 4.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         2 2.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         3 1.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         4 1.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -3",
                    "    1PSTEP                         2           1           2",
                    " -4  DISP        4    1",
                    " -1         1 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         2 0.00000E+00 5.00000E-01 0.00000E+00",
                    " -1         3 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         4 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -3",
                    " -4  STRESS      6    1",
                    " -1         1 1.10000E+02 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         2 5.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         3 2.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -1         4 2.00000E+01 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00",
                    " -3"
                });
                string dat = string.Join('\n', new[]
                {
                    " S T E P  1",
                    " total internal energy for set EALL and time  0.1000000E+01",
                    "  1.000000E+01",
                    " total volume for set EALL and time  0.1000000E+01",
                    "  1.666667E+02",
                    $" total force (fx,fy,fz) for set {GmshFemMesher.SupportNodeSetName} and time  0.1000000E+01",
                    "  0.000000E+00  0.000000E+00 -1.000000E+02",
                    " S T E P  2",
                    " total internal energy for set EALL and time  0.2000000E+01",
                    "  5.000000E+01",
                    " total volume for set EALL and time  0.2000000E+01",
                    "  1.666667E+02",
                    $" total force (fx,fy,fz) for set {GmshFemMesher.SupportNodeSetName} and time  0.2000000E+01",
                    "  0.000000E+00 -2.000000E+02  0.000000E+00"
                });
                File.WriteAllText(Path.Combine(dir, "job.frd"), frd);
                File.WriteAllText(Path.Combine(dir, "job.dat"), dat);
            });

            var solver = new CalculixSolver(opts, runner);
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, SimulationConfig.CreateDefault(), caseDir);

            double yield = opts.Material.ResolveEffective().YieldStrengthMPa; // 165 MPa
            Assert.Equal(2f, record.PassiveParameters["Fem_LoadCaseCount"]);
            Assert.Equal(110f, record.PassiveParameters["Fem_MaxVonMisesMPa"], 3);
            Assert.Equal(0.5f, record.PassiveParameters["Fem_MaxDisplacementMm"], 5);
            Assert.Equal((float)(yield / 110.0), record.PassiveParameters["Fem_MinSafetyFactor"], 4);

            // Individual load-case metrics
            Assert.Equal(40f, record.PassiveParameters["Fem_LC_Push_Z_MaxVonMisesMPa"], 3);
            Assert.Equal(0.2f, record.PassiveParameters["Fem_LC_Push_Z_MaxDisplacementMm"], 5);
            Assert.Equal(0.01f, record.PassiveParameters["Fem_LC_Push_Z_ComplianceJ"], 5);
            Assert.Equal((float)(yield / 40.0), record.PassiveParameters["Fem_LC_Push_Z_MinSafetyFactor"], 4);

            Assert.Equal(110f, record.PassiveParameters["Fem_LC_Push_Y_MaxVonMisesMPa"], 3);
            Assert.Equal(0.5f, record.PassiveParameters["Fem_LC_Push_Y_MaxDisplacementMm"], 5);
            Assert.Equal(0.05f, record.PassiveParameters["Fem_LC_Push_Y_ComplianceJ"], 5);
            Assert.Equal((float)(yield / 110.0), record.PassiveParameters["Fem_LC_Push_Y_MinSafetyFactor"], 4);

            // Summary JSON
            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(caseDir, "fem_summary.json")));
            Assert.Equal("Push-Y", summary.RootElement.GetProperty("GoverningLoadCase").GetString());
            Assert.Equal(2, summary.RootElement.GetProperty("LoadCases").GetArrayLength());
        }

        private sealed class StubCcxRunner : IFemCommandRunner
        {
            private readonly Action<string> _writeOutputs;
            public StubCcxRunner(Action<string> writeOutputs) => _writeOutputs = writeOutputs;
            public FemCommandResult Run(string executable, string arguments, string workingDirectory, IReadOnlyDictionary<string, string>? environment, int timeoutSeconds)
            {
                _writeOutputs(workingDirectory);
                return new FemCommandResult(0, "Job finished", "", false, TimeSpan.Zero);
            }
        }
    }
}
