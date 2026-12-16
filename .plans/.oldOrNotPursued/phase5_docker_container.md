# Phase 6: Optional Containerized Toolchain (Docker / Apptainer)

> **Status:** Planned (Phase 6 optional extension — scheduled alongside LLM Code Evolution after Phase 5 FEM & Topology Optimization so `calculix` / `pyamg` can be bundled cleanly into the image; filename preserved for stable links).  
> **Positioning:** An optional deployment path for external users, Linux workstations, HPC clusters running Apptainer/Singularity, and local Windows (Docker Desktop / WSL2) or macOS testing. The existing native rootless setup ([`src/FluidForge/setup_server.sh`](../src/FluidForge/setup_server.sh)) remains a first-class, permanently supported alternative.

---

## 1. Motivation: Why Containers Are Optional (Not a Replacement)

On restricted university or institutional Linux servers without `sudo`, container runtimes (`docker`, `podman`, `apptainer`, `singularity`) are frequently unavailable, and even rootless containers may be blocked by kernel/AppArmor restrictions (`apparmor_restrict_unprivileged_userns=1` or missing `/etc/subuid` / `/etc/subgid` mappings).

- **Native setup stays mandatory for restricted servers:** [`setup_server.sh`](../src/FluidForge/setup_server.sh) (system OpenFOAM + Conda/MPICH + `opt-py`) remains the standard path whenever containers are unavailable.
- **Containers solve onboarding everywhere else:** An optional toolchain container provides:
  1. **Zero-to-first-run onboarding** for open-source users in a single command instead of running a full native build script.
  2. **Local 2D/3D CFD runs on Windows (Docker Desktop / WSL2), macOS, and Linux** with identical solver versions.
  3. **Reproducible HPC execution** on clusters that support `apptainer` / `singularity` or `docker`.

---

## 2. Target Architecture: Toolchain-Only Container (Code via Bind-Mount)

**Core principle:** Package only the heavy, version-sensitive simulation toolchain into the container image. Keep the `FluidForge` source tree, project folders, and `results/` on the host and attach them via bind-mount (`-v` / `--bind`).

- **Fast iteration:** Editing C# generators, project configs, or optimization scripts requires **no image rebuild** (`dotnet build` runs in seconds inside the mounted workspace).
- **Clean MPI isolation:** Pinned, verified tool versions live cleanly separated inside the image (`SU2 7.5.1` + MPICH wrapper, `OpenFOAM ESI v2506` + system OpenMPI, `Gmsh 4.11.1`, prebuilt `libpicogk.so` + `xvfb-run`, `.NET 9.0 SDK`).

### Multi-Stage Image Targets

| Target | Contents | Estimated Size | Use Case |
| :--- | :--- | :--- | :--- |
| **`fluidforge-toolchain:base`** *(Default)* | Ubuntu 24.04 + `.NET 9.0` + `PicoGK` (headless, Xvfb/Mesa) + `Gmsh 4.11.1` + `SU2 7.5.1` (MPICH) + `OpenFOAM ESI v2506` (OpenMPI) | ~2.5–3.5 GB | Full 2D/3D CFD optimization using the built-in C# `Bayes` optimizer (zero Python overhead) |
| **`fluidforge-toolchain:full`** *(Optional)* | Everything in `base` + isolated Python environment (`opt-py`: CPU PyTorch, `BoTorch`, `GPyTorch`, `pymoo`, `matplotlib`, `pandas`) | ~4.0–5.5 GB | Multi-objective Pareto fronts (`qNEHVI`, `NSGA-II`), multi-fidelity BO, and in-container plotting |

---

## 3. Planned Work Packages

### C1: `docker/Dockerfile` & Entrypoint
- [ ] Create a multi-stage `docker/Dockerfile` based on `ubuntu:24.04` with `base` and `full` targets, pinning all tool versions to match `src/FluidForge/setup_server.sh`.
- [ ] Enforce clean MPI separation inside the image: `SU2_CFD` invokes MPICH (`mpiexec`) exclusively, while `OpenFOAM` invokes system OpenMPI (`/usr/bin/mpirun`) — consistent with `OpenFoamProcessRunner` and `scripts/sim-runner.sh`.
- [ ] Add `docker/entrypoint.sh` to wrap optional `xvfb-run -a` for headless `PicoGK` execution and preserve host UID/GID ownership (no `root`-owned files written into `results/`).
- [ ] Add `.dockerignore` excluding `results/`, `server-results/`, `bin/`, `obj/`, and `.git/`.

### C2: Apptainer Compatibility & Convenience Wrappers
- [ ] Ensure the Docker image runs unchanged under Apptainer (`apptainer pull fluidforge.sif docker://ghcr.io/<owner>/fluidforge-toolchain:base`): no writes required inside the container filesystem, `/tmp` and workspace mounted via `--bind`.
- [ ] Provide an optional `docker-compose.yml` or thin wrapper (`scripts/run-in-container.sh` / `.ps1`) for one-line commands: `--print-config`, `--smoke-test`, `dotnet test`, 2D SU2 test run, and 3D OpenFOAM test run (`PipeBend90`).
- [ ] Document the container workflow in `docs/container-workflow.md` and link it from `README.md` (including a clear decision guide: *when to use containers vs. `setup_server.sh`*).

### C3: Verification, Licensing & Optional GHCR Publishing
- [ ] Verify all four core checks inside the container (Docker / WSL2):
  1. `dotnet test --filter "Category!=Integration"` (all unit tests pass)
  2. `Naca2D` (`--smoke-test` + 2D SU2 integration test)
  3. `PipeBend90` (`--smoke-test` + `OpenFoamIntegrationTests` with `mpirun -np 4`)
  4. `full` target: `Category=PythonOpt` (`BoTorch` + `pymoo` + `plot_pareto.py`)
- [ ] *(Optional)* Add a GitHub Actions workflow to build and publish images to **GHCR** (`ghcr.io`) so external users do not have to compile the toolchain locally.
- [ ] Audit [`THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md): when distributing prebuilt images bundling OpenFOAM (GPL-3.0), SU2 (LGPL-2.1), Gmsh (GPL-2.0), and PicoGK (Apache-2.0), include the required license notices and source-offer compliance inside both the image and the repository.

---

## 4. Explicit Non-Goals

- **Containers are never mandatory:** `scripts/sim-runner.sh` and `src/FluidForge/setup_server.sh` continue to work natively without containers.
- **No multi-node HPC MPI over-engineering:** The target is single-node workstations and single-node servers (4–64 cores). Multi-node InfiniBand MPI is out of scope until concretely required.

---

## 5. Contributor Entry Points (Where to Start)

If you want to build or test the container toolchain, inspect these files first:

- [`src/FluidForge/setup_server.sh`](../src/FluidForge/setup_server.sh) — Authoritative reference for pinned tool versions (`OpenFOAM`, `SU2`, `Gmsh`, `PicoGK`, `.NET`) and MPI environment separation.
- [`scripts/optimizers/environment_opt.yml`](../scripts/optimizers/environment_opt.yml) — Exact Python dependency specification (`PyTorch`, `BoTorch`, `GPyTorch`, `pymoo`, plotting) for the `full` image target.
- [`scripts/sim-runner.sh`](../scripts/sim-runner.sh) — Runtime environment activation and solver execution flow that `docker/entrypoint.sh` should mirror.
- [`THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md) — License inventory for bundled third-party solvers and geometry kernels (essential before publishing prebuilt images).
