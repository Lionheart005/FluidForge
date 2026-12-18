# Small Improvements — Collected Backlog

A running collection of small, self-contained improvements that do not justify a plan of their own. Each item states
the problem, what the code does today (with file references), the intended change and how to verify it. Items are
independent; pick any of them as a single work package (one commit per item, binding rules from
[`README.md`](README.md) apply).

Created 2026-12-18 from the Phase 6 hand-over review ([`plan_control_room_and_agent_harness.md`](plan_control_room_and_agent_harness.md) §9.4).

| ID | Topic | Priority | Status |
| :--- | :--- | :--- | :--- |
| SI-1 | Rename the preset accuracy tiers | Low (later) | Open — not urgent |
| SI-2 | Core gate/preset key lists use names that do not exist | **High** (results can be graded too well) | Open |
| SI-3 | Guiding principle: an OpenFOAM/CalculiX expert understands every setting without a FluidForge manual | Principle | Open (applies to SI-4, SI-5) |
| SI-4 | Naming audit: FluidForge keys vs. native OpenFOAM / Gmsh / CalculiX keywords | Medium | Open — audit below, decisions pending |
| SI-5 | Control Room shows the native keyword and the value actually written for every setting | Medium | Open |
| SI-6 | Champion status is only valid under the current specification version | Medium | Open — rule to be written down, display to be fixed |
| SI-7 | Attach documents, images and drawings to the project brief | **High** (must-have) | Open — not implemented yet |

---

## SI-1 Rename the preset accuracy tiers (later)

**Today:** `FastConcept`, `Standard` / `StandardRans`, `VerificationFine` (e.g. `Internal3D:Turbulent:FastConcept`,
[`SimulationPresets.cs`](../src/FluidForge/Core/Configuration/SimulationPresets.cs)). The names do not say how
coarse a tier is; `Standard` in particular suggests the normal/production choice, which it is not.

**Idea (user, 2026-12-18):** names that describe the accuracy directly, e.g. `StandardFine` (production) /
`Medium` / `FastAndDirty`. Final names still to be decided.

**When renaming:**
- Keep the old names as accepted aliases (project files, `results/**/effective-config.json`, result-grade strings,
  `ResultGrading`, schemas, docs, Control Room, tests) — backward compatibility, no silent break of existing projects.
- `--check` prints a deprecation hint for the old names instead of failing.
- One commit; `PresetAndSchemaTests` + `HandbookCoverageTests` green.

**Note:** That the coarsest tier fails the layer-coverage gate on the `_TemplateInternal3D` tube (53 % < 85 %,
Phase 6 dry run) is expected for a quick tier and needs no fix; the template README could mention it.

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
6. **Git / sync:** decide whether attachments are committed (they belong to the brief, so probably yes; large files
   maybe via a size warning or Git LFS). They are not needed on the simulation server: exclude them in
   `scripts/sync/meta-filter.rules` and the sim-runner packing.
7. **Tests:** upload + hash + sign-off change detection (server unit tests), refused file types and size limit,
   `AGENT_BRIEF.md` lists attachments, e2e: drag & drop a PDF and a PNG, sign off, replace the PNG → "changed since
   sign-off".
