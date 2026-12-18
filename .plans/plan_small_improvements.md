# Small Improvements — Open Items

Small, self-contained improvements that do not justify a plan of their own. Items SI-1 … SI-9 are done; their full
descriptions and verification are archived in [`.oldOrNotPursued/plan_small_improvements.md`](.oldOrNotPursued/plan_small_improvements.md).
Binding rules from [`README.md`](README.md) apply; one commit per item.

| ID | Topic | Priority | Status |
| :--- | :--- | :--- | :--- |
| SI-10 | Private GitHub home for local projects (develop privately, present publicly) | High (user request) | **Proposed** — waiting for the user's choice |
| SI-11 | CFD-Gmsh threshold mode writes `Mesh.MeshSizeFromCurvature = 1` | Medium | **Found, not changed** — needs a decision (changes existing SU2 meshes) |

---

## SI-10 Private GitHub home for local projects

**Request (user, 2026-12-18).** Projects should be on GitHub privately (to develop on them from anywhere) but not in the
public repository; development and presentation should be cleanly separated. Since SI-8 new projects are local
(gitignored); WindTower and BiDirPipe now live in the local archive `.old/projects/`.

**Options:**
- **(A)** One private repository holding the private project folders, checked out as a nested repository under
  `src/projects-private/`, plus a second project root in FluidForge. Cleanest separation; needs a small core change
  (`ProjectPaths`, csproj compile glob, `sim.ps1` deploy rules, Control Room project list).
- **(B)** One nested private repository per project inside `src/projects/<Name>/`. Works today without a core change;
  more repositories to manage.
- **(C)** Private development fork with a curated public mirror. Not recommended: history mixing, leak risk.

---

## SI-11 CFD-Gmsh threshold mode: curvature refinement is effectively off

**Found during SI-9 (2026-12-18).** In `Threshold` boundary-layer mode the CFD Gmsh script writes
`Mesh.MeshSizeFromCurvature = 1` when `MeshSizeFromCurvature = true` (`Gmsh3DGeoScriptBuilder`, threshold branch). In
Gmsh ≥ 4 this option is the number of elements per 2π, so `1` requests almost no curvature refinement, and
`CurvatureElements` (used by the Hexa/Prism branch) is ignored.

**Proposed change:** the threshold branch writes `CurvatureElements` like the other branches. **Decision needed:** it
changes the meshes of existing SU2 projects in threshold mode, so results before and after are not comparable; verify
with one SU2 benchmark (NACA 0012 / SUBOFF) before and after.
