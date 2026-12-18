# Third-Party Notices

This project uses the following third-party libraries and external tools. They belong to their respective authors and are governed by their own licenses. The code in this repository is licensed under the `LICENSE` file.

## Libraries Referenced by the Application (via NuGet, not vendored in this repository)

| Name | Purpose | License | Source |
| --- | --- | --- | --- |
| **PicoGK** (LEAP 71) | 3D voxel geometry kernel | Apache License 2.0 | <https://github.com/leap71/PicoGK> |
| **Clipper2** (Angus Johnson) | Polygon clipping/offsetting in the `Planar2D` kernel | Boost Software License 1.0 | <https://www.angusj.com/clipper2/> |
| **ModelContextProtocol** C# SDK (1.4.2) | stdio MCP server of the optional MCP facade (`tools/FluidForge.Mcp/`) | Apache License 2.0 | <https://github.com/modelcontextprotocol/csharp-sdk> |
| **Microsoft.Extensions.Hosting** (9.0.0) | Host of the MCP facade | MIT License | <https://github.com/dotnet/runtime> |

## Engineering Control Room (`studio/`, via npm, not vendored in this repository)

Installed by `npm install` / `npm ci` from `studio/package.json`; the built web app (`npm run build`) bundles them.

| Name | Purpose | License | Source |
| --- | --- | --- | --- |
| **React**, **React DOM** | User interface | MIT License | <https://react.dev/> |
| **Hono**, **@hono/node-server** | Local HTTP API | MIT License | <https://hono.dev/> |
| **@xyflow/react** (React Flow) | Pipeline graph | MIT License | <https://reactflow.dev/> |
| **@dagrejs/dagre** | Graph layout | MIT License | <https://github.com/dagrejs/dagre> |
| **Plotly.js** (`plotly.js-dist-min`) | Convergence, Pareto and failure plots | MIT License | <https://plotly.com/javascript/> |
| **TanStack Table** (`@tanstack/react-table`) | Variant table | MIT License | <https://tanstack.com/table> |
| **three.js** | 3D STL preview | MIT License | <https://threejs.org/> |
| **Lucide** (`lucide-react`) | Icons | ISC License | <https://lucide.dev/> |
| **Ajv** | JSON schema validation of brief, lock, approvals and logbook | MIT License | <https://ajv.js.org/> |
| **IBM Plex Sans / Mono** (`@fontsource/ibm-plex-*`) | Fonts | SIL Open Font License 1.1 | <https://github.com/IBM/plex> |

Development-only (not bundled): TypeScript, Vite, Vitest, Playwright, Tailwind CSS, tsx — see `studio/package.json`.

## Vendored Third-Party Libraries

| Name | Purpose | License | Pinned Source |
| --- | --- | --- | --- |
| **LEAP 71 ShapeKernel** | Parametric geometry primitives (`BasePipe`, `BaseCylinder`, `BaseBox`, `Frames`) on top of PicoGK under `third_party/ShapeKernel/` | Apache License 2.0 (see [`third_party/ShapeKernel/LICENSE`](third_party/ShapeKernel/LICENSE)) | <https://github.com/leap71/LEAP71_ShapeKernel> (commit `09545ba15eacb64fb12a5707056dbe95b605e52d`) |

## External Tools (invoked as separate processes, not bundled)

The framework launches these programs as separate child processes. It does not contain their source code, link against them, or redistribute their binaries. Users install them independently (see `scripts/README.md`).

| Name | Purpose | License | Source |
| --- | --- | --- | --- |
| **SU2** | Computational fluid dynamics (CFD) solver | LGPL 2.1 | <https://su2code.github.io/> |
| **OpenFOAM** | Computational fluid dynamics (CFD) solver & `snappyHexMesh` mesher | GPL 3.0 | <https://www.openfoam.com/> |
| **Gmsh** | Mesh generator | GPL 2 or later (with exceptions for certain packages) | <https://gmsh.info/> |
| **CalculiX** (`ccx`) | Structural FEM solver | GPL 2 | <http://www.calculix.de/> |
| **MPICH** | Parallel execution (MPI) | MPICH License (BSD-like) | <https://www.mpich.org/> |
| **ParaView** (optional) | Visualization of simulation results | BSD 3-Clause | <https://www.paraview.org/> |

## Optional External Python Optimizer Environment (`scripts/optimizers/environment_opt.yml`)

Installed independently by the user in a separate Conda environment (`opt-py`) and invoked as a child process over stdin/stdout JSON:

| Name | Purpose | License | Source |
| --- | --- | --- | --- |
| **BoTorch** | Bayesian optimization (`qLogEI`, `qLogNEHVI`) | MIT License | <https://botorch.org/> |
| **GPyTorch** | Gaussian Process backend for BoTorch | MIT License | <https://gpytorch.ai/> |
| **PyTorch** | Tensor & autograd backend for BoTorch/GPyTorch | BSD 3-Clause | <https://pytorch.org/> |
| **pymoo** | Multi-objective evolutionary optimization (`NSGA-II`) | Apache License 2.0 | <https://pymoo.org/> |
| **NumPy**, **SciPy** | Voxel-SIMP topology optimization worker (`scripts/topology/`) | BSD 3-Clause | <https://numpy.org/>, <https://scipy.org/> |
| **PyAMG** | Multigrid solver of the SIMP worker | MIT License | <https://github.com/pyamg/pyamg> |
| **scikit-image**, **trimesh** | Voxel/surface processing of the SIMP worker | BSD 3-Clause, MIT License | <https://scikit-image.org/>, <https://trimesh.org/> |
| **PyVista**, **VTK** | Engineering Inspection Sheet and thumbnails (`scripts/visualization/`) | MIT License, BSD 3-Clause | <https://pyvista.org/>, <https://vtk.org/> |

## Test Dependencies (not distributed)

xUnit (Apache 2.0), Moq (BSD 3-Clause), coverlet (MIT), Microsoft.NET.Test.Sdk (MIT).

## Implications

* **Publishing source code (GitHub):** Vendored **LEAP 71 ShapeKernel** sources reside under `third_party/ShapeKernel/` along with their Apache License 2.0 text (`third_party/ShapeKernel/LICENSE`) and upstream pin metadata (`third_party/ShapeKernel/UPSTREAM_PIN.txt`). NuGet-referenced libraries (PicoGK, Clipper2) are not stored in this repository.
* **Distributing compiled binaries (ZIP with DLLs):** If you distribute compiled binaries containing PicoGK, LEAP 71 ShapeKernel, and Clipper2, include the Apache License 2.0 text (and PicoGK's `NOTICE` file, if present) as well as the Boost Software License 1.0 text.
* **Do not copy or link SU2, OpenFOAM, Gmsh, CalculiX, or MPICH into the repository or binary.** OpenFOAM (GPL v3), Gmsh (GPL v2+) and CalculiX (GPL v2) are GPL-licensed; invoking them as standalone external processes avoids copyleft propagation to the calling program.
* Simulation outputs (numbers, plots, STL/SVG files) generated by the program belong to the user; the licenses listed above do not claim ownership of user-generated outputs.

_Last updated: 2026-12-18. NuGet and npm package details are taken from their package metadata. Please verify SU2, OpenFOAM, Gmsh, CalculiX, MPICH, ParaView, the Python packages and the fonts' licenses on their official websites prior to redistribution; this document is not legal advice._
