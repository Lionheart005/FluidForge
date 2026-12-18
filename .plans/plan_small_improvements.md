# Small Improvements — Collected Backlog

A running collection of small, self-contained improvements that do not justify a plan of their own. Each item states
the problem, what the code does today (with file references), the intended change and how to verify it. Items are
independent; pick any of them as a single work package (one commit per item, binding rules from
[`README.md`](README.md) apply).

Created 2026-12-18 from the Phase 6 hand-over review ([`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md) §9.4).

| ID | Topic | Priority | Status |
| :--- | :--- | :--- | :--- |
| SI-1 | Rename the preset accuracy tiers | Low → done on request | **Done** — `FastAndDirty` / `Medium` / `StandardFine`, former names still load |
| SI-2 | Core gate/preset key lists use names that do not exist | **High** (results can be graded too well) | **Done** — `0cb1a53` |
| SI-3 | Guiding principle: an OpenFOAM/CalculiX expert understands every setting without a FluidForge manual | Principle | **Applied** in SI-4/SI-5 (`7bbe007`) |
| SI-4 | Naming audit: FluidForge keys vs. native OpenFOAM / Gmsh / CalculiX keywords | Medium | **Done** — OpenFOAM + FEM `7bbe007`, SU2 + CFD-Gmsh see SI-9 |
| SI-5 | Control Room shows the native keyword and the value actually written for every setting | Medium | **Done** — `7bbe007` (keyword, explanation, fixed values) + SI-9 (values as written) |
| SI-6 | Champion status is only valid under the current specification version | Medium | **Done** — `34fa4b7` |
| SI-7 | Attach documents, images and drawings to the project brief | **High** (must-have) | **Done** — `a5d9f62` |
| SI-8 | Projects are local by default; only templates + report-launch projects are public | High (user decision) | **Done** — `5695c95` (old GitHub history still contains WindTower/BiDirPipe, see §SI-8) |
| SI-9 | SU2 / CFD-Gmsh mapping and the values actually written into every generated input | Medium | **Done** — see §SI-9 |
| SI-10 | Private GitHub home for local projects (develop privately, present publicly) | High (user request) | **Proposed** — see §SI-10, waiting for the user's choice |

Implementation log (2026-12-18, branch `phase6-control-room`, not pushed): one commit per item, as listed above. Verification
per item is given in its section; the full .NET suite and the studio tests are recorded in §Verification at the end.

---

## SI-1 Rename the preset accuracy tiers

**Before:** `FastConcept`, `Standard` (FEM) / `StandardRans` (CFD), `VerificationFine` (e.g.
`Internal3D:Turbulent:FastConcept`). The names did not say how coarse a tier is; `Standard` in particular suggested
the normal/production choice, which it is not.

**Decision (user, 2026-12-18):** names that describe the accuracy directly — **`FastAndDirty`** (coarse, quick checks),
**`Medium`** (screening; replaces both `Standard` and `StandardRans`), **`StandardFine`** (production default, verified).

**Implemented (2026-12-18).**
- Renamed everywhere: preset catalog and shorthands (`SimulationPresets`), `ProductionAccuracy`, result-grade texts,
  spec diff tier ranking, FEM benchmark suite tolerances, schemas (`Preset` enum), all project files and templates,
  local projects, docs, plans, tests, the Control Room (operational tier editor, brief warning) and the test fixtures.
- **Backward compatibility:** `SimulationPresets.FormerAccuracyNames` maps the former names; `TryGet`/`Resolve` accept
  every former three-part and two-part name and print one notice (`Preset 'X' is now called 'Y'`). Tier ranking
  (`AccuracyRank`) and `IsProduction` treat former and current names alike, so older `spec-history.json`,
  `effective-config.json` and `results.csv` files compare correctly. The Control Room uses the same mapping
  (`studio/shared/presets.ts`).
- Tests: `PresetAndSchemaTests.Former_Tier_Names_Resolve_To_The_Renamed_Presets` (7 cases) and
  `Accuracy_Tiers_Are_Ordered_Coarse_To_Fine_And_Only_StandardFine_Is_Production`.
- Not renamed: archived plans in `.plans/.oldOrNotPursued/` (historical record).

**Note:** That the coarsest tier fails the layer-coverage gate on the `_TemplateInternal3D` tube (53 % < 85 %,
Phase 6 dry run) is expected for a quick tier and needs no fix.

---

## SI-2 Core gate/preset key lists use names that do not exist (fix first)

**Problem.** Two hard-coded lists in
[`WorkflowValidator.cs`](../src/FluidForge/Core/Workflow/WorkflowValidator.cs) decide whether a project file
"overrides a quality gate" or "overrides a preset-owned key":

| List | Contains | Actual option name in [`OpenFoamOptions.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamOptions.cs) |
| :--- | :--- | :--- |
| `QualityGateKeys` (line 62) | `MaxMassBalanceError` | `MaxMassBalanceErrorPercent` |
| `QualityGateKeys` (line 62) | `MinBoundaryLayerCoverage` | `MinLayerCoveragePercent` (and the switch `LayerCoverageGate`) |
| `PresetOwnedKeys["solvers/openfoam.json"]` (line 97) | `MaxMassBalanceError` | `MaxMassBalanceErrorPercent` |

The names in the lists exist nowhere else in the code, so these entries never match.

**Consequence (code reading, Phase 6).** A project that writes e.g. `"MaxMassBalanceErrorPercent": 50` or
`"LayerCoverageGate": "Warn"` into `solvers/openfoam.json`
- gets **no** `[PRESET-OVERRIDE]` / `[QUALITY GATE OVERRIDE]` line in `--check`,
- is **not** marked as a gate override in `effective-config.json`,
- is **not** downgraded to grade `Exploration` by
  [`ResultGrading`](../src/FluidForge/Core/Configuration/ResultGrading.cs) (it only counts listed preset overrides).

So a loosened plausibility gate can produce a result graded `Final`. No current project in `src/projects` sets these
keys, so no existing result is affected.

**What already works.** The Control Room does not depend on these lists for display: `preset-diff.json`
([`PresetDiffWriter.cs`](../src/FluidForge/Core/Configuration/PresetDiffWriter.cs), `AdditionalGateLeaves`)
recognises `MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`, `LayerCoverageGate`, the FEM clamp keys,
`MinUnsteadyIterations`/`Periods`, `EndTime` and `TreatUnconvergedAsFailed` and shows any project value for them as a
gate change (compared with the code default when the preset does not set the key). This was deliberately a display-only
workaround because Phase 6 was not allowed to change gate behaviour.

**Fix.**
1. Replace the wrong names in `QualityGateKeys` and `PresetOwnedKeys` with the real option names
   (`MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`, `LayerCoverageGate`); keep the old spellings only if a
   project file could contain them (none does).
2. Add a test that **every** entry of both lists names an existing property of the corresponding options class
   (reflection over `OpenFoamOptions`, `FemOptions`, `SimulationConfig`) — this makes the mismatch impossible to
   reintroduce.
3. Two-sided tests: overriding each gate key → `Exploration` + gate-override flag; not touching it → `Final`.
4. Then shrink `PresetDiffWriter.AdditionalGateLeaves` to the keys that really are display-only.

Behaviour change: projects that loosen these gates are graded `Exploration` from then on — that is the intended
Phase 5.1 rule ("projects may not lower gate thresholds"), not a weakening.


**Implemented (`0cb1a53`).** `QualityGateKeys` now names `MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`,
`LayerCoverageGate`, `TreatUnconvergedAsFailed`, `MinUnsteadyIterations/Periods`, the FEM gates and clamp keys; dead
names (`MaxMassBalanceError`, `MinBoundaryLayerCoverage`, `MaxAspectRatio`, `ConvergenceTolerance`) removed.
`PresetOwnedKeys["solvers/openfoam.json"]` additionally owns the OpenFOAM gates the presets leave at the code default, so
loosening one grades the run `Exploration`. `PresetDiffWriter.AdditionalGateLeaves` shrank to `EndTime`. Tests:
`GateKeyNamesTests` (reflection: every list entry is a real option; two-sided: untouched TwoTierRing stays `Final`, each
loosened gate → gate override + `Exploration`). No project sets these keys, so no existing grade changes.

---

## SI-3 Guiding principle: readable for solver experts without a FluidForge manual

**Principle (user, 2026-12-18).** Someone who knows OpenFOAM or CalculiX but not FluidForge must understand
*immediately* what is set, where it ends up in the solver input and why — after at most a short introduction, without
reading a manual first. Concretely:

1. A FluidForge setting that is passed 1:1 to a solver keyword uses that keyword's name (PascalCase allowed, unit
   suffixes such as `Mm`/`Deg` allowed where FluidForge converts units).
2. A setting that is **not** 1:1 (one key feeds several keywords, the value is derived, or it is a FluidForge-only gate)
   must say so where it is shown — never look like a native keyword when it is not ("false friend").
3. Values that FluidForge hard-codes into generated dictionaries are visible too, not only the configurable ones.
4. Explanations appear on the fly (tooltip / inline note in the Control Room, comment in `--check`), generated from one
   source of truth so CLI, docs and Control Room cannot drift apart.

SI-4 lists where the current names deviate; SI-5 is the display part.

---

## SI-4 Naming audit: FluidForge keys vs. native keywords

Audit by code reading of [`OpenFoamCaseGenerator.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs),
[`GmshFemMesher.cs`](../src/FluidForge/Solvers/Fem/GmshFemMesher.cs) and
[`CalculixDeckGenerator.cs`](../src/FluidForge/Solvers/Fem/CalculixDeckGenerator.cs) (2026-12-18). Renames only
with the old name kept as an alias (backward compatibility); decide per row before implementing.

### 4.1 OpenFOAM — same keyword, fine as is

`AddLayers` → `addLayers`, `EndTime` → `endTime`, `WriteInterval` → `writeInterval`, `MaxLocalCells` →
`maxLocalCells`, `MaxGlobalCells` → `maxGlobalCells`, `FirstLayerThickness` → `firstLayerThickness`,
`FinalLayerThickness` → `finalLayerThickness`, `MaxThicknessToMedialRatio` → `maxThicknessToMedialRatio`,
`DecompositionMethod` → `decomposeParDict.method`, `TurbulenceModel` → `constant/turbulenceProperties`
`RAS.RASModel` (value `laminar` writes `simulationType laminar` instead).

### 4.2 OpenFOAM — 1:1 but needlessly renamed (rename candidates)

| FluidForge key | Native keyword (dictionary) | Note |
| :--- | :--- | :--- |
| `BoundaryLayerLayers` | `nSurfaceLayers` (`snappyHexMeshDict/addLayersControls/layers`) | see 4.3: the written value can differ (layer planner) |
| `BoundaryLayerExpansionRatio` | `expansionRatio` (`addLayersControls`) | clamped to ≥ 1.01 / 1.05 |
| `RelativeLayerSizes` | `relativeSizes` (`addLayersControls`) | |
| `MinLayerThickness` | `minThickness` (`addLayersControls`) | |
| `LayerFeatureAngleDeg` | `featureAngle` (`addLayersControls`) | |
| `SlipFeatureAngleDeg` | `slipFeatureAngle` (`addLayersControls`) | only written when > 0 |
| `MinMedialAxisAngleDeg` | `minMedialAxisAngle` (`addLayersControls`) | |
| `LayerRelaxIterations` | `nRelaxIter` (`addLayersControls`) | `snapControls` also has a (hard-coded) `nRelaxIter 5` |
| `LayerRelaxedIterations` | `nRelaxedIter` (`addLayersControls`) | only written when > 0 |
| `LayerMedialAxisIterations` | `nMedialAxisIter` (`addLayersControls`) | only written when > 0 |
| `MaxNonOrthogonality` | `maxNonOrtho` (`meshQualityControls`) | also a FluidForge checkMesh gate, see 4.3 |
| `Solver` | `application` (`controlDict`) | |

Because several of these keywords exist in more than one sub-dictionary (`featureAngle`, `nRelaxIter`), a plain rename
is not enough for an expert; the display must also show the dictionary path (SI-5).

### 4.3 OpenFOAM — not 1:1 (keep the name, but explain it)

| FluidForge key | What is written | Why it is not 1:1 |
| :--- | :--- | :--- |
| `FeatureAngleDeg` | `resolveFeatureAngle` (castellated) **and** `includedAngle = 180 − x` (`surfaceFeatureExtractDict`) | one key, two keywords, one inverted |
| `MaxSkewness` | `maxBoundarySkewness` **and** `maxInternalSkewness` (snappy) **and** FluidForge's checkMesh gate | one key, three uses |
| `MaxNonOrthogonality` | `maxNonOrtho` (snappy) **and** FluidForge's checkMesh gate | snappy target and pass/fail gate share one value |
| `ResidualTarget` | `residualControl` for `p`, `U`, `(k\|omega\|epsilon\|nuTilda)` (same value) **and** FluidForge convergence judge | one value for all fields; floor `ResidualTargetFloor` |
| `BoundaryLayerLayers`, `FirstLayerThickness`, `TargetYPlus` | `nSurfaceLayers` / `firstLayerThickness` from the layer planner (`EffectiveLayers`, `FirstLayerThicknessM`) | derived; the effective values can differ from the configured ones |
| `SurfaceRefinementLevelMin/Max` | `refinementSurfaces/<wall>/level (min max)` | two keys → one tuple |
| `BaseCellSizeMm`, `CellsPerCharacteristicLength`, `CellsPerSmallestPort` | `blockMeshDict` cell counts | derived |

### 4.4 OpenFOAM — FluidForge-only (no native counterpart; must be labelled as such)

Gates and judges: `MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`, `LayerCoverageGate`,
`MinFirstLayerToSurfaceCellRatio`, `TreatUnconvergedAsFailed`, `TrailingWindowIterations`, `TrailingWindowFraction`,
`RelativeDriftTolerance`, `MinUnsteadyIterations`, `MinUnsteadyPeriods`, `AutoRestartOnDrift`,
`MaxConvergenceRestarts`, `ResidualTargetFloor`, `ConvergenceCheckInterval`, `YPlusWarnFactor`. Domain:
`Tunnel*Factor`, `DomainMode`, `SymmetryPlane`.

### 4.5 OpenFOAM — hard-coded in generated dictionaries (not configurable except via `CustomDictionaryOverrides`)

Examples an expert will look for: the whole `snapControls` block (`nSmoothPatch 3`, `tolerance 2.0`, `nSolveIter 30`,
`nRelaxIter 5`, `nFeatureSnapIter 10`, explicit feature snapping), `nGrow 0`, `nSmoothSurfaceNormals 1`,
`nSmoothNormals 3`, `nSmoothThickness 10`, `maxFaceThicknessRatio 0.5`, `nLayerIter 50`, `maxConcave 80`,
`minTwist 0.02`, and the `fvSolution` linear solvers (`p`: GAMG/GaussSeidel, `tolerance 1e-7`, `relTol 0.01`).
These must be visible (SI-5), otherwise "what is set" is only half the truth.

### 4.6 Gmsh / CalculiX

- Gmsh: `ElementOrder`, `OptimizeNetgen`, `SecondOrderLinear` are `Mesh.*` options with the same name (good).
  `MinElementSizeMm` / `MaxElementSizeMm` → `Mesh.MeshSizeMin` / `Mesh.MeshSizeMax` (rename candidates).
- **False friend:** `MeshSizeFromCurvature` has the name of Gmsh's `Mesh.MeshSizeFromCurvature`, but FluidForge
  writes `Mesh.MeshSizeFromCurvature = 0` and applies its own size field
  ([`CurvatureSizeField.cs`](../src/FluidForge/Solvers/Fem/CurvatureSizeField.cs)) because Gmsh's option is
  unreliable on STL. Either rename (e.g. `CurvatureElementsPerCircle`) or label it clearly.
- CalculiX is card-based (`*ELASTIC`, `*STATIC, SOLVER=…`, `*FREQUENCY`, `*BUCKLE`, `*BOUNDARY`, `*CLOAD`,
  `*DLOAD`); descriptive FluidForge names (`YoungsModulusMPa`, `EquationSolver`, `AnalysisType`, …) are fine, but each
  should show the card it ends up in (SI-5). The full card mapping is still to be checked against the deck generator.


### 4.7 Decisions and implementation (`7bbe007`)

- **Renamed to the native name** (value written 1:1, native name unambiguous): `Solver` → `Application`,
  `SlipFeatureAngleDeg` → `SlipFeatureAngle`, `MinMedialAxisAngleDeg` → `MinMedialAxisAngle`, `LayerRelaxIterations` →
  `NRelaxIter`, `LayerRelaxedIterations` → `NRelaxedIter`, `LayerMedialAxisIterations` → `NMedialAxisIter`; FEM false friend
  `MeshSizeFromCurvature` → `CurvatureElementsPerCircle`. Former names keep loading (`[FormerName]`, rename hint, error
  when both are set; deprecated entries in the schemas).
- **Not renamed, marked `Derived`:** the layer keys of 4.2 (`BoundaryLayerLayers`, `BoundaryLayerExpansionRatio`,
  `RelativeLayerSizes`, `MinLayerThickness`, `FirstLayerThickness`): the code review showed that the layer planner
  recomputes them from y+ whenever `TargetYPlus > 0` and (`BaseCellSizeMm <= 0` or `BoundaryLayerLayers <= 0`), so a
  native name would promise a 1:1 value that is not written. `MaxNonOrthogonality` / `MaxSkewness` keep their names
  because they are FluidForge gates as well. `LayerFeatureAngleDeg` keeps the prefix because snappyHexMeshDict has two
  feature angles. `MinElementSizeMm` / `TargetElementSizeMm` stay (scaled, derived).
- **Corrections to the audit above:** `TurbulenceModel` → `constant/turbulenceProperties` `RAS.RASModel` (verified);
  Gmsh `Mesh.Algorithm3D` is `1` (Delaunay) by default and `10` (HXT) only for classified surfaces (found by the new test).
- **Open:** SU2 (`su2.json`) and CFD-Gmsh (`gmsh.json`) options are not annotated yet (same mechanism; the
  `NativeSettingsTests` completeness test can simply be extended to `Su2SolverOptions` / `GmshMesherOptions`).

---

## SI-5 Control Room: native keyword and written value for every setting

**Goal (from SI-3).** In the Config view, every setting shows
- the FluidForge key and its source (preset / project / code default) — exists today,
- the native target: `system/snappyHexMeshDict → addLayersControls.expansionRatio`, `*STATIC, SOLVER=` …, or
  "FluidForge-only gate",
- the value actually written into the generated case (read from a variant's case files when available, so derived
  values such as `nSurfaceLayers` from the layer planner are visible),
- a one-line explanation as a tooltip.

Plus: a "hard-coded in generated files" section (SI-4.5) and a link to open the generated dictionaries of a variant.

**Single source of truth.** Put the mapping next to the option (e.g. an attribute
`[NativeKey("system/snappyHexMeshDict", "addLayersControls.expansionRatio")]` / `[FluidForgeOnly("…")]` on each
property of `OpenFoamOptions` / `FemOptions`), export it with `--export-schemas` into the schemas, and let
`--check`, `docs/config-reference.md` and the Control Room read it. A test requires every option to carry one of the
two attributes.

The Control Room keeps working whatever the names are: it reads keys from `preset-diff.json` / `effective-config.json`
and the mapping from the schema, so SI-4 renames only need the aliases in one place.


**Implemented (`7bbe007`).** Single source of truth = attributes on the option properties (`[Setting(kind, note)]`,
`[NativeKey(file, key)]`, `[FormerName]`, class `[NativeTool]`), `FixedEntries` lists in `OpenFoamCaseGenerator` and
`GmshFemMesher`. `--export-schemas` writes `schemas/native-keywords.json` and puts the one-line explanation into each
schema property description (editor hover). Control Room Config view: "Native keyword" column (hover = explanation, a
`COMPUTED` tag for derived values) in the preset table and the effective configuration, plus the panel "Always written by
FluidForge (not configurable)". Tests: `NativeSettingsTests` (completeness for all 121 settings, map in sync, schema
description, former names, both-names error), fixed entries checked against a generated OpenFOAM case and Gmsh `.geo`,
e2e "native OpenFOAM keyword". **Open:** showing the value actually written into a variant's dictionaries (needs the case
files locally or a small `native-values.json` per variant; the meta sync does not pull case directories).

---

## SI-6 Champion status only under the current specification version

**Rule (user, 2026-12-18).** A champion is only a champion under the metric, constraints and setup it was evaluated
with. When the specification changes (new spec version), the previous best variant loses its champion status until it
has been re-evaluated under the current version. The re-evaluation is **not** started automatically (it would block
hours of compute); it is an explicit step that the agent proposes in the logbook and the user starts.

**Today.**
- Change cards are already per version: [`SpecTracker.cs`](../src/FluidForge/Core/Specification/SpecTracker.cs)
  (line 237) picks each version's champion only from valid records of that version; with a setup change the flag
  "meets reference requirements" stays `pending`.
- **Not yet:** `diagnose.json` picks its champion over **all** records, regardless of spec version
  ([`DiagnoseWriter.cs`](../src/FluidForge/Core/Logging/DiagnoseWriter.cs) line 112), and the Control Room KPI
  "Best feasible champion" ([`RunView.tsx`](../studio/src/views/RunView.tsx) line 133) shows that one. After a
  spec change it can therefore show a variant from an older version as the champion.

**Change.**
1. `diagnose.json`: champion only from valid records of the current spec version; the best variant of earlier versions
   is reported separately as `FormerChampion` with its version and "not re-evaluated under vN".
2. Control Room: KPI shows the current-version champion (or "none under vN yet"); former champions in grey with the
   version label.
3. Write the rule into [`docs/agent-playbook.md`](../docs/agent-playbook.md) and
   [`docs/templates/AGENT_BRIEF.template.md`](../docs/templates/AGENT_BRIEF.template.md): never report a variant as
   champion that was not evaluated under the current spec version; after a spec change, propose the re-evaluation
   (logbook entry), do not start it on your own.
4. The existing `ChampionVerification` step (finer re-run of the champion) counts as a re-evaluation only if it runs
   under the current spec version.
5. Tests: two spec versions, better variant in v1 → `diagnose.json` champion is the v2 best, v1 best appears as
   `FormerChampion`.


**Implemented (`34fa4b7`).** `diagnose.json`: `Champion` only among records of the current spec version (live: the
runner's version; `--diagnose`: latest version in `spec-history.json`, else the highest stamped `vN`), plus
`CurrentSpecVersion` and `FormerChampion` (best valid variant of an earlier version, `NotReEvaluatedUnder`, note). Runs
without spec versions keep the old selection. Control Room KPI "Champion under vN" / "none under vN yet · v1 best …
not re-evaluated". Rule in `docs/agent-playbook.md` and `AGENT_BRIEF.template.md` (no automatic re-evaluation; propose it
in a `Question` entry). Tests: 4 new in `PresetDiffAndDiagnoseTests`. Not changed: the run's own final "best" printout
(`WorkflowController.FinishOptimization`) still uses all records of the run directory.

---

## SI-7 Attach documents, images and drawings to the project brief (must-have)

**Requirement (user, 2026-12-18).** In the Brief view the user must be able to upload whole documents (e.g. a
requirements spec as PDF/DOCX), images (photos, sketches) and technical drawings, so the agent works from the same
material as the engineer. Without this, everything outside the form fields is lost at the handover.

**Today.** Not possible. The Brief view ([`BriefView.tsx`](../studio/src/views/BriefView.tsx)) has only form fields;
the server ([`brief.ts`](../studio/server/src/brief.ts)) writes `project_brief.json`, `AGENT_BRIEF.md` and, at
sign-off, `constraints_lock.json` with the brief's hash. No upload endpoint, no attachment list in the contract
([`ControlRoomContract.cs`](../src/FluidForge/Core/ControlRoom/ControlRoomContract.cs) `ProjectBrief`).

**Change.**
1. **Upload:** drag & drop / file picker in the Brief view; files are stored under
   `<project>/.control-room/attachments/` (original file name, sanitised; collisions get a suffix). Accepted:
   documents (`.pdf`, `.docx`, `.md`, `.txt`, `.xlsx`/`.csv`), images (`.png`, `.jpg`, `.svg`), drawings and geometry
   (`.dxf`, `.dwg`, `.step`/`.stp`, `.stl`). Size limit per file (e.g. 50 MB); executables and archives are refused.
2. **Contract:** `ProjectBrief.Attachments[]` with `File`, `Sha256`, `Kind` (`Requirements`, `Drawing`, `Image`,
   `ReferenceGeometry`, `Other`), a short user `Description` and an optional `Binding` flag (the document states
   requirements the design must meet vs. background information). Schema regenerated with `--export-schemas`,
   `config-reference.md`/`control-room.md` updated.
3. **Sign-off / integrity:** the lock stores every attachment's hash; an attachment that is added, removed or changed
   after sign-off shows "brief changed since sign-off" exactly like an edited form field. Attachments are read-only for
   the agent (playbook rule); the integrity check reports any change by someone other than the Control Room.
4. **Handover:** `AGENT_BRIEF.md` lists every attachment with path, kind, description and binding flag, and the
   prompt tells the agent to read them before scaffolding (agents such as Claude Code read PDFs and images directly).
   For CAD formats the agent cannot read well (`.dwg`, `.step`), the view suggests also attaching a PDF/PNG export of
   the drawing.
5. **View:** thumbnails for images, inline PDF viewer, STL in the existing 3D viewer, download link for the rest.
6. **Git / sync (decided 2026-12-18):** attachments are **never committed** (`**/.control-room/attachments/` in
   `.gitignore`; projects are local anyway, SI-8) and never deployed to the server (excluded in `sim.ps1`
   `Get-DeployFiles`).
7. **Tests:** upload + hash + sign-off change detection (server unit tests), refused file types and size limit,
   `AGENT_BRIEF.md` lists attachments, e2e: drag & drop a PDF and a PNG, sign off, replace the PNG → "changed since
   sign-off".

**Implemented (`a5d9f62`).** As specified above: upload/serve/delete endpoints and `studio/server/src/attachments.ts`,
`ProjectBrief.Attachments` / `ConstraintsLock.Attachments` (schemas regenerated), sign-off stores hashes and refuses
missing/changed files, change detection after sign-off (Brief view + lock panel), `AGENT_BRIEF.md` section
"Attachments (read these before you start)", playbook row "read first, never edit", previews (image, PDF, STL), CAD-only
warning. Tests: `studio/server/test/attachments.test.ts` (3) + e2e "brief attachments" (1).

---

## SI-8 Projects stay local; the public repository holds templates and report-launch projects only

**Decision (user, 2026-12-18).** Projects do not belong in the public repository. Public are the templates and the projects
that were public at the technical-report launch (commit `5392233`, 2026-12-10: `TwoTierRing`). `WindTower` and `BiDirPipe`
(added 2026-12-16) must not be on GitHub; brief attachments never go into git.

**Implemented (`5695c95`).**
- `.gitignore`: `src/projects/*` with exceptions for `README.md`, the four templates and `TwoTierRing`; plus
  `**/.control-room/attachments/`. A new project is local by default; publishing one is a deliberate `!` line.
- `WindTower` and `BiDirPipe` removed from the index only (`git rm --cached`): the folders stay on disk and still deploy
  (`sim.ps1` packs files from disk, not from git).
- Project tests live in the project folder (`src/projects/<Name>/Tests/`), excluded from the app build and compiled by
  `FluidForge.Tests`, so a clone without the project still builds: `ScenarioBWindTowerTests` and the BiDirPipe workflow
  test moved there; `SpecificationVersioningTests` use a copy of `TwoTierRing` with injected stress/displacement targets;
  `ProjectRegistryTests` only require `TwoTierRing`.
- Verified: the staged tree (what a public clone gets, without WindTower/BiDirPipe) builds with 0 errors and the 162
  affected tests pass.

**Update (user decision, 2026-12-18, later the same day):** until a private project repository exists (SI-10),
`WindTower` and `BiDirPipe` are tracked again (two `!src/projects/<Name>/` lines in `.gitignore`), so they are backed
up on GitHub. The rule "new projects are local by default" stays; their tests stay in the project folders.

**Open (user decision, not done autonomously):**
- The **existing GitHub history** (`origin/main`, pushed 2026-12-16..18) still contains `WindTower` and `BiDirPipe`.
  Removing them from history needs a history rewrite (`git filter-repo`) and a force push — a destructive action that
  only the user may decide. Merging this branch removes them from the current tree on GitHub, not from the history.
- Switching between `main` (still tracks the two folders) and this branch makes git delete/restore the tracked files of
  the two folders in the working tree. Nothing is lost (they are in `main`'s history), but do not keep uncommitted edits in
  those folders while switching; after the merge the problem is gone.

---

## SI-9 SU2 / CFD-Gmsh mapping and the values actually written

**Request (user, 2026-12-18).** SU2 and Gmsh settings get the same mapping (at least where values are passed 1:1), and the
Control Room shows the values actually written.

**Implemented.**
- `Su2SolverOptions` (35), `GmshMesherOptions` (40) and `Gmsh2DMesherOptions` (21) carry `[Setting]`/`[NativeKey]`; the
  completeness test covers all five option classes. No renames were needed: the SU2 names already are the config keys in
  PascalCase (`CflNumber` = `CFL_NUMBER`, `SlopeLimiterFlow`, `FreestreamNuFactor`, `HistoryOutput`, …). Most Gmsh keys
  are `Derived` (scaled by mesh factor and geometry scale into size fields / extruded layers); only
  `Gmsh2DMesherOptions.BoundaryLayerGrowthRate` → `Field[1].Ratio` is 1:1. `Su2ConfigGenerator.FixedEntries` lists the
  fixed config lines (checked against a generated config).
- **Values as written:** `Solvers/Common/NativeValuesWriter` reads the generated text back (OpenFOAM dictionary reader,
  `.geo` assignments, `.cfg` keys, CalculiX cards) for every `[NativeKey]` and fixed entry and writes
  `<run dir>/native-values/<tool>_<case>.json` (OpenFOAM after case generation, CalculiX after the deck, SU2 after the
  config, Gmsh after the script). Small JSON files, so `sim.ps1 pull-meta` / the Control Room sync bring them along;
  case directories stay excluded. Recorded "as generated" (automatic restarts may later tighten `residualControl` or move
  `endTime`).
- **Control Room:** variant drawer "Written to the solver input" (per tool); Config view shows `= value` next to the
  native keyword from the newest recorded case per tool. API `GET /api/projects/:p/native-values?dir=&variant=`.
- Tests: SU2 record + fixed lines, OpenFOAM record (written `nSurfaceLayers`, `application`, all fixed entries equal),
  CalculiX record (`*EL PRINT`, `*STATIC`), dictionary-reader unit test, 2 e2e tests. The CalculiX card matcher first read
  `*EL PRINT` as `*EL` (matched `*EL FILE`); the test found it, fixed (exact line → line prefix → card name).

**Found, not changed (core behaviour, needs a decision):** in `Threshold` boundary-layer mode the CFD Gmsh script writes
`Mesh.MeshSizeFromCurvature = 1` when `MeshSizeFromCurvature = true` (`Gmsh3DGeoScriptBuilder`, threshold branch). In
Gmsh ≥ 4 this option is the number of elements per 2π, so `1` requests almost no curvature refinement, and
`CurvatureElements` (used by the Hexa/Prism branch) is ignored. Probably the Threshold branch should also write
`CurvatureElements`; changing it changes meshes of existing SU2 projects, so it is left for an explicit decision.

---

## SI-10 Private GitHub home for local projects

**Request (user, 2026-12-18).** Projects should be on GitHub privately (to develop on them from anywhere) but not in the
public repository; development and presentation should be cleanly separated.

**Proposal (not implemented yet):** see the answer of 2026-12-18 in the session; options compared there: (A) one private
repository with the private project folders as a nested repository under `src/projects-private/` plus a second project
root in FluidForge (cleanest, needs a small core change: `ProjectPaths`, csproj glob, `sim.ps1` deploy, Control Room project
list), (B) one nested private repository per project inside `src/projects/<Name>/` (works today, no core change),
(C) private development fork with a curated public mirror (not recommended: history mixing, leak risk).

---

## Verification (2026-12-18)

**After SI-1 (tier rename) and SI-9, head `1358dd5`:** .NET full suite **1776 passed, 8 failed, 1784 total** (23 min 54 s).
Seven failures are the known pre-existing set (WindTower Live_B1/B2, DoubleWedge3D, FEM PlateWithHole StandardFine,
TwoTierRing 6-step live, CantileverBridge, VascularRuntime timing). The eighth was caused by the rename and is fixed:
`FidelityLevels.IsCoarse` no longer accepted the former label `FastConcept` found in older results; it now accepts both
(`MultiFidelityTests` 115/115 with the preset and ranking tests). studio: `tsc` clean, 31 unit + 24 e2e tests pass.

- **.NET full suite** (repo, head `7bbe007`, local WSL): **1764 passed, 7 failed, 1771 total** (23 min 36 s). The 7
  failures are exactly the pre-existing set recorded in the Phase 6 plan §9.1/§9.6 (WindTower Live_B1/B2,
  DoubleWedge3D, FEM PlateWithHole StandardFine, TwoTierRing 6-step live, CantileverBridge, VascularRuntime timing);
  no new failure. +21 tests compared with the Phase 6 hand-over (1750).
- **Public-clone check:** staged tree without WindTower/BiDirPipe builds with 0 errors; the 162 affected tests pass.
- **studio/:** `tsc` clean, 31 unit tests pass (+3 attachments), 23 Playwright e2e tests pass (+1 attachments,
  +1 native keywords); screenshots reviewed (`studio/screenshots/attachments.png`, `native-keywords.png`, config view at
  1920x1080 — the preset table overflow into the right column was found here and fixed).
