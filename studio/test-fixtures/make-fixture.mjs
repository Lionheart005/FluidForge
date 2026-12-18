#!/usr/bin/env node
// Generates studio/test-fixtures/repo/ -- a SYNTHETIC, deterministic project "DemoManifold" in the exact file formats
// FluidForge writes (results.csv, diagnose.json, preset-diff.json, effective-config.json, spec-history.json,
// workflow-graph.json, workflow-state.json, pareto_front.json) plus a .control-room/ folder. Used only for Control Room
// tests and screenshots; the numbers are invented and are NOT an engineering result.
//
//   node studio/test-fixtures/make-fixture.mjs
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
// Output: first argument, else studio/test-fixtures/repo/ (gitignored; tests generate into a temp directory).
const out = process.argv[2] ? path.resolve(process.argv[2]) : path.join(here, "repo");
const P = "DemoManifold";

// Deterministic PRNG (mulberry32)
let seed = 20261218;
const rnd = () => { seed |= 0; seed = (seed + 0x6d2b79f5) | 0; let t = Math.imul(seed ^ (seed >>> 15), 1 | seed); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
const round = (v, d = 5) => Number(v.toFixed(d));

function write(rel, content) {
  const p = path.join(out, rel);
  fs.mkdirSync(path.dirname(p), { recursive: true });
  fs.writeFileSync(p, typeof content === "string" ? content : JSON.stringify(content, null, 2) + "\n");
}

fs.rmSync(out, { recursive: true, force: true });

// ---------------------------------------------------------------- project sources
write(`src/projects/${P}/project.json`, `{
  // ${P} -- SYNTHETIC fixture for the Control Room tests (not a real project)
  "$schema": "../../../schemas/project.schema.json",
  "BaseParameters": { "InletRadiusMm": 11.0, "BranchAngleDeg": 60.0, "WallThicknessMm": 2.0 },
  "ParameterBounds": {
    "InletRadiusMm":   { "Min": 8.0,  "Max": 14.0 },
    "BranchAngleDeg":  { "Min": 30.0, "Max": 90.0 },
    "WallThicknessMm": { "Min": 1.2,  "Max": 3.0 }
  },
  "OptimizationTargets": { "MaxVonMisesMPa": 220.0 },
  "DimensionalParameters": []
}
`);
write(`src/projects/${P}/simulation.json`, `{
  // ${P} -- Framework Settings (SYNTHETIC fixture)
  "$schema": "../../../schemas/simulation.schema.json",
  "Preset": "Internal3D:Turbulent:StandardFine",
  // Optimizer budget belongs to the project
  "MaxIterations": 6,
  "VariantsPerIteration": 8,
  "MpiCores": 8
}
`);
write(`src/projects/${P}/design_summary.md`, `# Design Summary — ${P}

## Geometry logic

A circular inlet trunk of radius \`InletRadiusMm\` splits symmetrically into four branches at \`BranchAngleDeg\`. The fluid domain is built as swept circles along cubic splines and offset by \`WallThicknessMm\` for the printable shell.

## Parameters

| Name | Unit | Min | Max | Physical effect |
| :--- | :--- | ---: | ---: | :--- |
| InletRadiusMm | mm | 8.0 | 14.0 | Larger trunk lowers the pressure drop, adds mass |
| BranchAngleDeg | deg | 30 | 90 | Steeper branches raise separation losses |
| WallThicknessMm | mm | 1.2 | 3.0 | Thicker wall lowers stress, adds mass |

## Boundary zones

Inlet patch \`inlet\` at the trunk, outlets \`outlet_01\`–\`outlet_04\`, fixed support at the inlet flange, internal pressure load on the wetted wall.

## Modeling assumptions

Steady RANS k-ω SST, water at 20 °C, 0.5 l/s; linear-elastic AlSi10Mg; pressure from CFD mapped onto the wall.

## Known limitations

No fatigue; outlet pressure fixed at 0 Pa.
`);

// ---------------------------------------------------------------- control room
const brief = {
  SchemaVersion: 1, ProjectName: P,
  ProblemStatement: "Water manifold feeding four cooling channels of a battery tray. Minimize pressure drop and mass; the printed part must stay below the allowable stress.",
  Interfaces: "Inlet G1/2 thread at the trunk, four 6 mm outlets on a 40 mm pitch.",
  KeepOuts: "Battery cell envelope 120 x 80 x 30 mm above the manifold.",
  ManufacturingMethod: "LPBF AlSi10Mg, build direction +Z, no supports inside channels.",
  PhysicsIntent: "CoupledCfdFem",
  Presets: { Simulation: "Internal3D:Turbulent:StandardFine", Fem: "Fem:StaticLinear:StandardFine", Material: "AlSi10Mg_LPBF_StressRelieved", Optimizer: "BoTorch" },
  AllowedDeviations: [{ Section: "simulation.json", Key: "UseStlSmoothing", Reason: "smoothing distorts the 6 mm outlet ports" }],
  Objectives: [{ Name: "PressureDrop", Direction: "Minimize", Weight: 0.5, Unit: "Pa" }, { Name: "MassKg", Direction: "Minimize", Weight: 0.5, Unit: "kg" }],
  Constraints: [{ Name: "MaxVonMisesMPa", Kind: "AtMost", Limit: 160, Unit: "MPa" }],
  Budget: { MaxIterations: 6, VariantsPerIteration: 8, ServerTarget: "cfd-node-1" },
  Baseline: { Mode: "Nominal", Parameters: {}, MinSignificantImprovement: 0.03 },
  SpecChangePolicy: "Autonomous",
  Notes: "Prefer geometry changes over specification changes.",
  UpdatedUtc: "2026-12-17T08:00:00Z"
};
write(`src/projects/${P}/.control-room/project_brief.json`, brief);
write(`src/projects/${P}/.control-room/approvals.json`, { SchemaVersion: 1, Decisions: [
  { Fingerprint: "sha256:2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b", SpecVersion: "v2", Decision: "Approve", TimestampUtc: "2026-12-17T14:05:00Z", By: "engineer" }
] });
write(`src/projects/${P}/.control-room/logbook/status.md`, `## Current goal

Lower the manifold pressure drop below the nominal 1.58 kPa without adding mass, stress at most 160 MPa.

## What is being tested and why

Wider trunk radius with flatter branch angles: the losses sit in the four branch junctions (diagnose.json).

## Last result

Run 3: best variant Gen5_Var3 at 1.31 kPa, but only under the relaxed 220 MPa stress limit.

## Next step

Thicken the junction walls locally instead of relaxing the limit, then re-run.

## Questions for you

Is 160 MPa the allowable for the stress-relieved LPBF state or the as-built state?
`);
const entries = [
  { timestamp: "2026-12-17T08:20:00Z", type: "Idea", title: "Losses concentrate in the branch junctions", text: "Nominal design: 62 % of the total-pressure loss occurs within 2 diameters of the four junctions. Flatter branches should help." },
  { timestamp: "2026-12-17T09:10:00Z", type: "Experiment", title: "Run 1: baseline + 2 iterations BoTorch", text: "Specification v1 as signed off. Baseline Gen0_Var0 evaluated first.", runId: `${P}/opt` },
  { timestamp: "2026-12-17T13:55:00Z", type: "SpecChange", title: "Mass weight 0.5 -> 0.3", text: "Mass differences between variants are below 4 %; pressure drop dominates the engineering value. Lowered the mass weight so the optimizer explores the pressure-drop front.", specVersion: "v2" },
  { timestamp: "2026-12-17T18:30:00Z", type: "Result", title: "Run 2: 1.42 kPa, not significant vs. baseline band", text: "Best variant 10 % below the baseline in pressure drop but mass +6 %; within the band for mass.", variantIds: ["Gen4_Var6"], attachments: ["convergence.svg"] },
  { timestamp: "2026-12-18T01:40:00Z", type: "Question", title: "Allowable stress for stress-relieved AlSi10Mg?", text: "The brief says 160 MPa. Datasheet yield is 230 MPa after stress relief. Which value is the requirement?" },
  { timestamp: "2026-12-18T01:41:00Z", type: "Result", title: "this line is far too long for a logbook title and will be shown collapsed with a hint by the Control Room", text: "x" }
];
write(`src/projects/${P}/.control-room/logbook/entries.jsonl`, entries.map(e => JSON.stringify(e)).join("\n") + "\n{not json}\n");
write(`src/projects/${P}/.control-room/logbook/media/convergence.svg`, `<svg xmlns="http://www.w3.org/2000/svg" width="320" height="140" viewBox="0 0 320 140"><rect width="320" height="140" fill="#161A1E"/><polyline fill="none" stroke="#56B4E9" stroke-width="2" points="10,120 60,90 110,80 160,60 210,58 260,52 310,50"/><text x="10" y="16" fill="#8B949E" font-family="monospace" font-size="11">best pressure drop [kPa] per iteration</text></svg>
`);

// ---------------------------------------------------------------- run data (spec v3)
const params = ["InletRadiusMm", "BranchAngleDeg", "WallThicknessMm"];
const bounds = { InletRadiusMm: [8, 14], BranchAngleDeg: [30, 90], WallThicknessMm: [1.2, 3.0] };
const physics = p => {
  const r = p.InletRadiusMm, a = p.BranchAngleDeg, t = p.WallThicknessMm;
  const dp = 1580 * Math.pow(11 / r, 4.2) * (0.55 + 0.45 * Math.pow(a / 60, 1.6)) * (1 + 0.03 * (rnd() - 0.5));
  const mass = 0.112 * (r / 11) * (t / 2.0) * (1 + 0.02 * (rnd() - 0.5));
  const vm = 150 * Math.pow(2.0 / t, 1.3) * (r / 11) * (1 + 0.05 * (rnd() - 0.5));
  return { dp, mass, vm };
};
const rows = [];
const addRow = (iter, v, p, opts = {}) => {
  const { dp, mass, vm } = physics(p);
  const failed = opts.fail ?? null;
  const limit = 220;
  const feasible = !failed && vm <= limit;
  rows.push({ iter, v, p, dp, mass, vm, failed, feasible, limit, u: 0.004 + 0.006 * rnd(), cells: Math.round(1.1e6 + 6e5 * rnd()) });
};
addRow(0, 0, { InletRadiusMm: 11.0, BranchAngleDeg: 60.0, WallThicknessMm: 2.0 });
const failPlan = { "1_3": "Mesh", "2_7": "StageGate", "3_2": "Solver", "4_5": "Mesh", "6_1": "StageGate" };
for (let it = 1; it <= 6; it++) {
  for (let v = 1; v <= 8; v++) {
    const pull = (it - 1) / 5; // optimizer converging towards large radius / flat angle / medium wall
    const p = {
      InletRadiusMm: round(8 + 6 * Math.min(1, rnd() * (1 - pull) + pull * (0.85 + 0.15 * rnd())), 4),
      BranchAngleDeg: round(30 + 60 * Math.max(0, rnd() * (1 - pull) + pull * 0.05 * rnd()), 4),
      WallThicknessMm: round(1.2 + 1.8 * (rnd() * (1 - pull) + pull * (0.3 + 0.2 * rnd())), 4)
    };
    addRow(it, v, p, { fail: failPlan[`${it}_${v}`] });
  }
}
const fitness = r => (r.failed ? 0.0001 : 1000 / (r.dp / 10 + 100 * r.mass));
const header = ["Iteration", "Variant", ...params, "MeshRefinementFactor", "Volume", "CfdForward_MeshCells", "CfdForward_PressureDrop", "CfdForward_Uncertainty_PressureDrop", "FemStatic_MassKg", "FemStatic_MaxVonMisesMPa", "MeshFailed",
  "Fitness", "StlPath", "MeshPath", "SimulationFailed", "Disqualified", "Feasible", "FailedStage", "FidelityLevel", "Obj_PressureDrop", "Obj_MassKg", "Con_MaxVonMisesMPa_Margin", "ResultGrade", "SpecVersion"];
const csv = [header.join(";")];
for (const r of rows) {
  const f = r.failed;
  const failedNum = f ? 1 : 0;
  csv.push([
    r.iter, r.v, ...params.map(k => r.p[k]), "1.00000", round(28000 * (r.p.InletRadiusMm / 11) ** 2), f === "Mesh" ? 0 : r.cells,
    f && f !== "StageGate" ? 0 : round(r.dp), f ? 0 : round(r.u), f ? 0 : round(r.mass), f ? 0 : round(r.vm), f === "Mesh" ? 1 : 0,
    round(fitness(r)), `/home/user/FluidForge/results/${P}/workflow/opt/Model_Gen${r.iter}_Var${r.v}.stl`, "", failedNum, 0, r.feasible ? 1 : 0,
    f ?? (r.feasible ? "None" : "PostConstraint"), "High", f ? "" : round(r.dp), f ? "" : round(r.mass), f ? "" : round(r.limit - r.vm), "Exploration", "v3"
  ].join(";"));
}
const dir = `results/${P}/workflow/opt`;
write(`${dir}/results.csv`, "﻿" + csv.join("\n") + "\n");

const valid = rows.filter(r => !r.failed && r.feasible && !(r.iter === 0));
const champion = valid.reduce((a, b) => (fitness(b) > fitness(a) ? b : a));
const base = rows[0];
const count = s => rows.filter(r => r.failed === s).length;
write(`${dir}/diagnose.json`, {
  SchemaVersion: 1, Project: P, GeneratedUtc: "2026-12-18T01:30:00Z", Source: "live",
  Counts: { Total: rows.length, Valid: rows.filter(r => !r.failed && r.feasible).length, ValidPct: round(100 * rows.filter(r => !r.failed && r.feasible).length / rows.length, 1), Infeasible: rows.filter(r => !r.failed && !r.feasible).length, Failed: rows.filter(r => r.failed).length, FailedPct: round(100 * rows.filter(r => r.failed).length / rows.length, 1), Disqualified: 0, PreConstraintRejected: 0, MeshingFailed: count("Mesh"), GateAborted: count("StageGate"), SolverFailed: count("Solver") },
  FailureStages: { Geometry: 0, PreConstraint: 0, Mesh: count("Mesh"), Solver: count("Solver"), StageGate: count("StageGate"), PostConstraint: rows.filter(r => !r.failed && !r.feasible).length },
  FailureReasons: { LayerCoverage: count("Mesh"), MassBalance: count("StageGate"), Diverged: count("Solver") },
  Constraints: [{ Name: "MaxVonMisesMPa", Evaluated: rows.filter(r => !r.failed).length, Violated: rows.filter(r => !r.failed && !r.feasible).length, MinMargin: round(Math.min(...rows.filter(r => !r.failed).map(r => r.limit - r.vm)), 3), MedianMargin: 41.2, ChampionMargin: round(champion.limit - champion.vm, 3), IsGate: false }],
  BoundaryHits: [{ Parameter: "InletRadiusMm", Min: 8, Max: 14, ChampionValue: champion.p.InletRadiusMm, ChampionSide: champion.p.InletRadiusMm > 13.88 ? "Max" : null, TopVariantsAtBound: 4, TopVariants: 8 }],
  ParameterImportance: { Source: "analysis/Bayes_History.csv", Parameters: [{ Parameter: "InletRadiusMm", Relevance: 0.91 }, { Parameter: "BranchAngleDeg", Relevance: 0.47 }, { Parameter: "WallThicknessMm", Relevance: 0.03 }], DeadParameters: ["WallThicknessMm"] },
  Champion: { Id: `Gen${champion.iter}_Var${champion.v}`, Iteration: champion.iter, Variant: champion.v, Fitness: round(fitness(champion)), Valid: true, FidelityLevel: "High", ResultGrade: "Exploration", SpecVersion: "v3", Objectives: { PressureDrop: round(champion.dp, 2), MassKg: round(champion.mass) }, Parameters: champion.p },
  Pareto: { Source: "pareto_front.json", ParetoCount: 6, FeasibleCount: valid.length, Hypervolume: 412.7, HypervolumeDelta: 9.4, Objectives: [{ Name: "PressureDrop", Direction: "Minimize" }, { Name: "MassKg", Direction: "Minimize" }] },
  Iterations: [0, 1, 2, 3, 4, 5, 6].map(i => { const v = rows.filter(r => r.iter === i && !r.failed && r.feasible); return { Iteration: i, Evaluated: rows.filter(r => r.iter === i).length, Valid: v.length, BestFitness: v.length ? round(Math.max(...v.map(fitness))) : null, BestSoFar: null }; }),
  SpecVersions: { v3: rows.length },
  Outcome: null
});

const sectionValues = { Preset: "Internal3D:Turbulent:StandardFine", MaxIterations: 6, VariantsPerIteration: 8, UseStlSmoothing: true, MpiCores: 8, Stages: [{ Id: "CfdForward", Solver: "OpenFoam", Preset: "Internal3D:Turbulent:StandardFine" }, { Id: "FemStatic", Solver: "CalculiX", Preset: "Fem:StaticLinear:Medium" }] };
write(`${dir}/effective-config.json`, {
  ResultGrade: "Exploration",
  ResultGradeReasons: ["stage 'FemStatic' runs 'Fem:StaticLinear:Medium' (not StandardFine)", "preset-owned key overridden: [solvers/openfoam.json] MinLayerCoveragePercent = 60 (preset 80)"],
  PresetOverrides: [], Project: P, ProjectDirectory: `src/projects/${P}`, Timestamp: "2026-12-17 21:10:00",
  EffectiveScaleFactor: 1, ScaleFactorSource: "MANUAL from simulation.json", CalibrationReport: null,
  Sections: {
    "simulation.json": { Values: sectionValues, OriginByKey: { Preset: `src/projects/${P}/simulation.json`, MaxIterations: `src/projects/${P}/simulation.json` } },
    "stages/CfdForward/solvers/openfoam.json": { Values: { Density: 998.2, DynamicViscosity: 0.001, InletCondition: "VolumetricFlowRate", InletVolumetricFlowRate: 0.0005, MinLayerCoveragePercent: 60, MaxMassBalanceErrorPercent: 0.5, ResidualTarget: 1e-5, BoundaryLayerLayers: 8, TargetYPlus: 1 }, OriginByKey: { MinLayerCoveragePercent: `src/projects/${P}/solvers/openfoam.json` } },
    "stages/FemStatic/solvers/fem.json": { Values: { Material: { Preset: "AlSi10Mg_LPBF_StressRelieved" }, ElementOrder: 2, TargetElementSizeMm: 1.2, MeshConvergenceTolerance: 0.05 }, OriginByKey: {} }
  },
  MachineSpecificOverrides: []
});
const entry = (Section, Key, Preset, PresetValue, EffectiveValue, Status, OverriddenBy, QualityGate, AllowedByBrief) => ({ Section, Key, Preset, PresetValue, EffectiveValue, Status, OverriddenBy, QualityGate, ...(AllowedByBrief === undefined ? {} : { AllowedByBrief }) });
// SI-5: values as written into the generated solver input (FluidForge writes native-values/<tool>_<case>.json).
write(`${dir}/native-values/openfoam_Gen1_Var1_CfdForward.json`, {
  SchemaVersion: 1, Section: "solvers/openfoam.json", Tool: "OpenFOAM", GeneratedUtc: "2026-12-17T21:12:00Z",
  Values: [
    { Setting: "BoundaryLayerLayers", Kind: "Derived", File: "system/snappyHexMeshDict", Key: "addLayersControls.layers.<wall>.nSurfaceLayers", Written: "8" },
    { Setting: "BoundaryLayerExpansionRatio", Kind: "Derived", File: "system/snappyHexMeshDict", Key: "addLayersControls.expansionRatio", Written: "1.18" },
    { Setting: "Application", Kind: "Native", File: "system/controlDict", Key: "application", Written: "simpleFoam" }
  ],
  Fixed: [{ File: "system/snappyHexMeshDict", Key: "snapControls.nRelaxIter", Expected: "5", Written: "5" }]
});
write(`${dir}/native-values/fem_Gen1_Var1_FemStatic.json`, {
  SchemaVersion: 1, Section: "solvers/fem.json", Tool: "CalculiX + Gmsh", GeneratedUtc: "2026-12-17T21:13:00Z",
  Values: [{ Setting: "EquationSolver", Kind: "Native", File: "job.inp (CalculiX)", Key: "*STATIC, SOLVER=", Written: "*STATIC, SOLVER=PASTIX" }],
  Fixed: []
});
write(`${dir}/preset-diff.json`, {
  SchemaVersion: 1, Project: P, GeneratedUtc: "2026-12-17T21:10:00Z",
  Presets: [{ Stage: "CfdForward", Preset: "Internal3D:Turbulent:StandardFine", IsProduction: true }, { Stage: "FemStatic", Preset: "Fem:StaticLinear:Medium", IsProduction: false }],
  HasLock: true,
  Summary: { PresetKeys: 14, Overridden: 2, RepeatsPreset: 1, QualityGateOverrides: 1, NotAllowedByBrief: 1 },
  Entries: [
    entry("stages/CfdForward/solvers/openfoam.json", "MinLayerCoveragePercent", "Internal3D:Turbulent:StandardFine", "80", "60", "Overridden", `src/projects/${P}/solvers/openfoam.json`, true, false),
    entry("simulation.json", "UseStlSmoothing", "Internal3D:Turbulent:StandardFine", "false", "true", "Overridden", `src/projects/${P}/simulation.json`, false, true),
    entry("simulation.json", "UseRubberBandScaler", "Internal3D:Turbulent:StandardFine", "false", "false", "RepeatsPreset", `src/projects/${P}/simulation.json`, false),
    entry("stages/CfdForward/solvers/openfoam.json", "MaxMassBalanceErrorPercent", "Internal3D:Turbulent:StandardFine", "0.5", "0.5", "Preset", null, true),
    entry("stages/CfdForward/solvers/openfoam.json", "ResidualTarget", "Internal3D:Turbulent:StandardFine", "1E-05", "1E-05", "Preset", null, true),
    entry("stages/CfdForward/solvers/openfoam.json", "BoundaryLayerLayers", "Internal3D:Turbulent:StandardFine", "8", "8", "Preset", null, false),
    entry("stages/CfdForward/solvers/openfoam.json", "TargetYPlus", "Internal3D:Turbulent:StandardFine", "1", "1", "Preset", null, false),
    entry("stages/FemStatic/solvers/fem.json", "ElementOrder", "Fem:StaticLinear:Medium", "2", "2", "Preset", null, false),
    entry("stages/FemStatic/solvers/fem.json", "TargetElementSizeMm", "Fem:StaticLinear:Medium", "1.2", "1.2", "Preset", null, false),
    entry("stages/FemStatic/solvers/fem.json", "MeshConvergenceTolerance", "Fem:StaticLinear:Medium", "0.05", "0.05", "Preset", null, true)
  ]
});

const champ = (r, constraintName = "MaxVonMisesMPa") => ({ Id: `Gen${r.iter}_Var${r.v}`, RunStartUtc: null, Fitness: round(fitness(r)), Objectives: { PressureDrop: round(r.dp, 2), MassKg: round(r.mass) }, ConstraintActuals: { [constraintName]: round(r.vm, 2) }, Metrics: {} });
const v1Champ = { Id: "Gen2_Var4", RunStartUtc: null, Fitness: 4.71, Objectives: { PressureDrop: 1452.3, MassKg: 0.1081 }, ConstraintActuals: { MaxVonMisesMPa: 151.2 }, Metrics: {} };
const v2Champ = { Id: "Gen4_Var6", RunStartUtc: null, Fitness: 4.93, Objectives: { PressureDrop: 1421.7, MassKg: 0.1187 }, ConstraintActuals: { MaxVonMisesMPa: 157.9 }, Metrics: {} };
const objectives = w => [{ Name: "MassKg", Metric: null, Direction: "Minimize", Weight: w, Transform: null }, { Name: "PressureDrop", Metric: null, Direction: "Minimize", Weight: 0.5, Transform: null }];
const snapshot = (w, limit) => ({ ObjectivesSource: "Observed", Objectives: objectives(w), ConstraintsSource: "Observed", Constraints: [{ Name: "MaxVonMisesMPa", Metric: null, Kind: "AtMost", Limit: limit, IsGate: false }], Presets: { CfdForward: "Internal3D:Turbulent:StandardFine", FemStatic: "Fem:StaticLinear:Medium" }, GateThresholds: {}, PresetOverrides: {}, SetupHashes: {}, OptimizationTargets: { MaxVonMisesMPa: limit }, WorkflowHash: null, EvaluatorCodeHash: "sha256:evaluator", EvaluatorFiles: ["DemoManifoldEvaluator.cs"], DesignSpaceHash: "sha256:ds", Fingerprint: "" });
const fp = c => "sha256:" + c.repeat(64);
const cg = (Category, Item, Before, After, DisplayClass, Text) => ({ Category, Item, Before, After, DisplayClass, Text });
const v3 = rows.filter(r => r.iter > 0);
const outcomeBest = champion;
write(`${dir}/spec-history.json`, {
  SchemaVersion: 1, Project: P, SpecChangePolicy: "Autonomous",
  Reference: { Source: "constraints_lock", SpecVersion: null, Fingerprint: "lock:" + "c".repeat(64), Snapshot: null },
  CurrentVersion: "v3",
  Versions: [
    { Version: "v1", Fingerprint: fp("1"), FirstSeenUtc: "2026-12-17T09:05:00Z", LastSeenUtc: "2026-12-17T09:05:00Z", RunStarts: ["2026-12-17T09:05:00Z"], Snapshot: snapshot(0.5, 160), PreviousVersion: null, ChangesFromPrevious: [], DisplayClass: "None", ChangesFromReference: [], ReferenceDisplayClass: "None", Champion: v1Champ, Flags: { MeetsReferenceRequirements: true, DominatedByPreviousChampion: false, Verdict: "Benign", Notes: ["First specification version: nothing to compare with."] }, ApprovalState: "MatchesBrief" },
    { Version: "v2", Fingerprint: fp("2"), FirstSeenUtc: "2026-12-17T14:00:00Z", LastSeenUtc: "2026-12-17T14:00:00Z", RunStarts: ["2026-12-17T14:00:00Z"], Snapshot: snapshot(0.3, 160), PreviousVersion: "v1",
      ChangesFromPrevious: [cg("EvaluatorCode", "DemoManifoldEvaluator.cs", "sha256:aaaaaaaaaaa", "sha256:bbbbbbbbbbb", "ObjectiveChanged", "Evaluator code changed (code diff in the change card)"), cg("Objective", "MassKg", "0.5", "0.3", "ObjectiveChanged", "Weight MassKg 0.5 → 0.3")],
      DisplayClass: "ObjectiveChanged", ChangesFromReference: [cg("Objective", "MassKg", "0.5", "0.3", "ObjectiveChanged", "Weight MassKg 0.5 → 0.3")], ReferenceDisplayClass: "ObjectiveChanged",
      Champion: v2Champ, Flags: { MeetsReferenceRequirements: true, DominatedByPreviousChampion: false, Verdict: "Benign", Notes: [] }, ApprovalState: "Approved",
      EvaluatorDiff: "--- a/DemoManifoldEvaluator.cs\n+++ b/DemoManifoldEvaluator.cs\n@@ -12,7 +12,7 @@\n     protected override double Score(Metrics m)\n     {\n         double pressure = m.PressureDropPa / 1000.0;\n-        return 1.0 / (1.0 + pressure + 0.5 * m.MassKg);\n+        return 1.0 / (1.0 + pressure + 0.3 * m.MassKg);\n     }\n }\n" },
    { Version: "v3", Fingerprint: fp("3"), FirstSeenUtc: "2026-12-17T20:55:00Z", LastSeenUtc: "2026-12-17T20:55:00Z", RunStarts: ["2026-12-17T20:55:00Z"], Snapshot: snapshot(0.3, 220), PreviousVersion: "v2",
      ChangesFromPrevious: [cg("OptimizationTarget", "MaxVonMisesMPa", "160", "220", "ObjectiveChanged", "Optimization target MaxVonMisesMPa: 160 → 220"), cg("Constraint", "MaxVonMisesMPa", "160", "220", "RequirementRelaxed", "Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)"), cg("Preset", "FemStatic", "Fem:StaticLinear:StandardFine", "Fem:StaticLinear:Medium", "RequirementRelaxed", "Preset of FemStatic: Fem:StaticLinear:StandardFine → Fem:StaticLinear:Medium (tier lowered)")],
      DisplayClass: "RequirementRelaxed",
      ChangesFromReference: [cg("Objective", "MassKg", "0.5", "0.3", "ObjectiveChanged", "Weight MassKg 0.5 → 0.3"), cg("Constraint", "MaxVonMisesMPa", "160", "220", "RequirementRelaxed", "Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)")],
      ReferenceDisplayClass: "RequirementRelaxed",
      Champion: champ(champion), Flags: { MeetsReferenceRequirements: champion.vm <= 160, DominatedByPreviousChampion: false, Verdict: champion.vm <= 160 ? "Pending" : "Flagged", Notes: [champion.vm <= 160 ? "Setup, preset or gates differ from the reference: whether the champion meets the reference requirements can only be decided by re-evaluating it under the reference setup. FluidForge does not do that automatically yet (known limitation, docs/control-room.md), so this flag stays pending." : `Champion violates reference constraint MaxVonMisesMPa (AtMost 160, actual ${round(champion.vm, 1)}).`] },
      ApprovalState: "Unapproved" }
  ],
  Log: [{ TimestampUtc: "2026-12-17T20:55:00Z", Kind: "DesignSpaceChanged", SpecVersion: "v3", Text: "Design space changed (parameters, bounds or geometry code); not a specification change." }],
  Outcome: {
    Classification: "NoSignificantImprovement",
    Reason: `No variant beats the baseline by more than the uncertainty band (best: Gen${outcomeBest.iter}_Var${outcomeBest.v}).`,
    ReferenceSource: "constraints_lock", ReferenceSpecVersion: null, BaselineId: "Gen0_Var0", BaselineValid: true,
    Candidates: v3.length, FeasibleUnderReference: v3.filter(r => !r.failed && r.vm <= 160).length, UndecidedUnderReference: 0, BestId: `Gen${outcomeBest.iter}_Var${outcomeBest.v}`,
    Gains: [
      { Objective: "MassKg", Direction: "Minimize", Baseline: round(base.mass), Value: round(outcomeBest.mass), RelativeGain: round((base.mass - outcomeBest.mass) / base.mass, 4), Band: 0.03, Significant: false, SignificantlyWorse: (base.mass - outcomeBest.mass) / base.mass < -0.03, BandSource: "MinSignificantImprovement 3 %" },
      { Objective: "PressureDrop", Direction: "Minimize", Baseline: round(base.dp, 1), Value: round(outcomeBest.dp, 1), RelativeGain: round((base.dp - outcomeBest.dp) / base.dp, 4), Band: 0.0412, Significant: (base.dp - outcomeBest.dp) / base.dp > 0.0412, SignificantlyWorse: false, BandSource: "iterative Uncertainty_* + MinSignificantImprovement 3 %" }
    ],
    BandMethod: "band = 2·sqrt(u_base² + u_cand²) + max(documented preset accuracy, MinSignificantImprovement 0.03)", Notes: ["No documented discretization accuracy for PressureDrop; band uses iterative uncertainty and MinSignificantImprovement only."]
  }
});

const paretoPts = valid.filter(r => !valid.some(o => o !== r && o.dp <= r.dp && o.mass <= r.mass && (o.dp < r.dp || o.mass < r.mass)));
write(`${dir}/pareto_front.json`, {
  GeneratedAtUtc: "2026-12-18T01:30:00Z", TotalEvaluations: rows.length, FeasibleCount: valid.length, ParetoCount: paretoPts.length, Hypervolume: 412.7,
  Objectives: [{ Name: "PressureDrop", Direction: "Minimize" }, { Name: "MassKg", Direction: "Minimize" }],
  Points: paretoPts.map(r => ({ Iteration: r.iter, Variant: r.v, Fitness: round(fitness(r)), Feasible: true, Objectives: { PressureDrop: round(r.dp, 2), MassKg: round(r.mass) }, Parameters: r.p })),
  HypervolumeHistory: [1, 2, 3, 4, 5, 6].map((i, k) => ({ Iteration: i, Evaluations: i * 8, Hypervolume: round(300 + 112.7 * (1 - Math.exp(-k / 2)), 1) }))
});

// ---------------------------------------------------------------- workflow graph / state
write(`results/${P}/workflow-graph.json`, {
  WorkflowName: `${P}_CfdFem`, ProjectName: P, GeneratedUtc: "2026-12-17T20:50:00Z", PresetName: "Internal3D:Turbulent:StandardFine", PresetOverrides: [],
  Nodes: [
    { Id: "opt", Type: "Optimize", Summary: "Optimizer=BoTorch, Budget=6x8, Config=simulation.json", PauseForApproval: false, Stages: [
      { Id: "CfdForward", Solver: "OpenFoam", MetricPrefix: "CfdForward_", RefinementFactorMultiplier: 1, InputGeometry: "geometry.primary", HasGate: true, GateConstraintCount: 1, Calibrate: true },
      { Id: "FemStatic", Solver: "CalculiX", MetricPrefix: "FemStatic_", InputGeometry: "geometry.solid", InputField: "field.cfd.wall_pressure", HasGate: true, GateConstraintCount: 1, Calibrate: false }] },
    { Id: "select_top3", Type: "Select", Summary: "Strategy=ParetoSpread, Count=3, FeasibleOnly=True", PauseForApproval: true, Stages: [] },
    { Id: "validate", Type: "Evaluate", Summary: "PreserveArtifacts=True, FinalRanking=True", PauseForApproval: false, Stages: [
      { Id: "FemFine", Solver: "CalculiX", MetricPrefix: "FemFine_", InputGeometry: "geometry.solid", HasGate: true, GateConstraintCount: 2, Calibrate: false }] }
  ],
  Edges: [{ From: "opt", To: "select_top3", Kind: "candidates", Label: "ParetoSpread(3)" }, { From: "select_top3", To: "validate", Kind: "candidates", Label: "approved candidates" }]
});
write(`results/${P}/workflow-state.json`, {
  WorkflowName: `${P}_CfdFem`, ProjectName: P, StartedUtc: "2026-12-17T20:55:00Z", UpdatedUtc: "2026-12-18T01:30:00Z", OverallStatus: "PausedForApproval",
  Steps: [
    { StepId: "opt", StepType: "Optimize", Status: "Completed", StartedUtc: "2026-12-17T20:55:00Z", FinishedUtc: "2026-12-18T01:29:00Z", InputCandidateCount: 0, OutputCandidateCount: valid.length, ErrorMessage: null },
    { StepId: "select_top3", StepType: "Select", Status: "PausedForApproval", StartedUtc: "2026-12-18T01:29:00Z", FinishedUtc: null, InputCandidateCount: valid.length, OutputCandidateCount: 3, ErrorMessage: null },
    { StepId: "validate", StepType: "Evaluate", Status: "Pending", StartedUtc: null, FinishedUtc: null, InputCandidateCount: 0, OutputCandidateCount: 0, ErrorMessage: null }
  ]
});
const top3 = [...paretoPts].sort((a, b) => a.dp - b.dp).slice(0, 3);
const candidates = { StepId: "select_top3", StepType: "Select", GeneratedUtc: "2026-12-18T01:29:00Z", Approved: false, Candidates: top3.map(r => ({ CandidateId: `opt_Gen${r.iter}_Var${r.v}`, SourceStepId: "select_top3", Iteration: r.iter, Variant: r.v, Fitness: round(fitness(r)), Feasible: true, Parameters: r.p, Metrics: { CfdForward_PressureDrop: round(r.dp, 2), FemStatic_MassKg: round(r.mass) }, Artifacts: {} })) };
write(`results/${P}/workflow/select_top3/selected_candidates.json`, candidates);
write(`results/${P}/workflow/select_top3/candidates.json`, candidates);

// ---------------------------------------------------------------- inspection summary (images are copied by tests/screens if present)
write(`results/${P}/inspection/inspection-summary.json`, { BoundingBoxMm: { X: 142.0, Y: 96.5, Z: 31.2 }, Watertight: true, VolumeMm3: 28187.7, SurfaceAreaMm2: 17630.6, MinThicknessMm: 1.94, ThicknessOf: "structural solid", Triangles: 326954, Project: P, Label: "Base", StripParameters: ["InletRadiusMm", "BranchAngleDeg", "WallThicknessMm"] });

// ---------------------------------------------------------------- images: real renders of TwoTierRing geometry (illustrative)
const assets = path.join(here, "assets");
for (const [from, to] of [["thumbnails", `${dir}/thumbnails`], ["inspection", `results/${P}/inspection`], ["geometry", dir]]) {
  const src = path.join(assets, from);
  if (!fs.existsSync(src)) continue;
  for (const f of fs.readdirSync(src)) {
    fs.mkdirSync(path.join(out, to), { recursive: true });
    fs.copyFileSync(path.join(src, f), path.join(out, to, f));
  }
}

console.log(`fixture written to ${path.relative(process.cwd(), out)} (${rows.length} evaluations, champion Gen${champion.iter}_Var${champion.v})`);
