# Phase 7 Implementation Plan: Organic & Technical Fin / Heat-Exchanger Kernel & OpenFOAM Thermal CFD

> **Scope:** Adds a dedicated, reusable **PicoGK Fin & Heat-Exchanger Geometry Kernel** (`src/FluidForge/Kernels/PicoGk/HeatExchanger/`) inspired by LEAP 71 / biomimetic thermal design — supporting both **technical** and **organic, growing, spatially graded lamella/fin structures** — paired with a staged **OpenFOAM Thermal CFD** capability (Stage 7b: 1-Region Convective Heat Transfer; Stage 7c: Multi-Region Conjugate Heat Transfer `chtMultiRegionSimpleFoam`) and curated, analytically verified **Thermal Presets**.  
> **Milestone Position:** **Phase 7** — cleanly separated as its own milestone **after** Phase 5 (FEM + Topology Opt) and Phase 6 (Engineering Control Room & Agent Harness), preventing scope creep while leveraging the full modular workflow pipeline (`StagePipeline` + `WorkflowGraph`), `SolidPart` kernel, and Control Room verification UI.

---

## 1. Strategic Vision & Architecture Fit

FluidForge already ships three reusable geometry kernels (`PicoGk` + `SolidPart`, `Planar2D`, and `Kernels.Vascular`). Heat sinks, cold plates, and compact heat exchangers represent a natural fourth domain where **additive manufacturing + algorithmic/biomimetic geometry + CFD** unlocks dramatic performance gains over conventional extruded fins:

- **Problem-Independent Core Purity:** Like `Kernels.Vascular` and `Kernels.PicoGk.SolidPart`, the new thermal geometry module lives under `src/FluidForge/Kernels/PicoGk/HeatExchanger/` (never referenced from `Core/`), while concrete heat-sink / heat-exchanger studies live under `src/projects/<Name>/`.
- **Multi-Objective Thermal-Hydraulic Trade-Off:** Heat-exchanger design is inherently Pareto-driven — maximizing **thermal conductance / heat transfer rate** ($\dot{Q}$, $Nu$, or minimizing thermal resistance $R_{\text{th}}$) while minimizing **pumping pressure drop** ($\Delta P$) and **part mass / volume**, optionally coupled with Phase 5 **Structural FEM** for thermal-pressure containment!
- **Printability by Design:** Every generated fin/lamella array enforces additive-manufacturing constraints (minimum wall thickness, minimum inter-fin channel gap for powder removal / resin drainage / meshability, and configurable self-supporting overhang angles).

---

## 2. Part A — Reusable PicoGK Fin & Heat-Exchanger Kernel (`Kernels/PicoGk/HeatExchanger/`)

### 2.1 Supported Geometry Families (Technical + Organic / Growing)
Designed as composable, parametric building blocks that can be mixed, spatially graded, and clipped smoothly into arbitrary bounding envelopes (cylindrical, annular, rectangular, or curved shells):

1. **Technical Lamella & Fin Primitives (`TechnicalFinBuilder.cs`):**
   - Straight plate fins, wavy / sinusoidal corrugated lamellae (with tunable amplitude, wavelength, and phase shift for boundary-layer disruption),
   - Pin-fin arrays (circular, airfoil/teardrop streamlined, diamond, staggered vs. inline),
   - Radial / spiral / helical heat-exchanger fins for annular and cylindrical jackets,
   - Interrupted / offset-strip / louvered fins with fillet transitions at the base plate.
2. **Organic, Growing & Spatially Graded Structures (`OrganicFinFieldBuilder.cs`):**
   - **Flow-Aligned & Bifurcating Lamellae:** Fins whose pitch, height, thickness, and branching count grow or split smoothly along spatial coordinate fields or estimated local thermal/velocity gradients (e.g., thicker roots near the heated base, splitting into finer secondary lamellae into the flow core — inspired by LEAP 71 / dendritic coral and leaf-vein heat transfer),
   - **Implicit / Field-Driven & Gyroid-Hybrid Cores:** Signed-distance / implicit-surface lamella and TPMS (Gyroid / Schwarz-D / Split-P) structures with spatially varying wall thickness and cell size, smoothly blended into solid headers and mounting flanges,
   - **Multi-Stream Dual-Fluid Partitioning (for Heat Exchangers):** Optional two-fluid separating wall surfaces (hot stream vs. cold stream) with guaranteed zero-leak minimum wall thickness and clean inlet/outlet manifold interfaces via `Kernels.Vascular` + `SolidPart`.
3. **Manufacturability & Multi-Physics Handoff (`HeatExchangerPartAssembler.cs`):**
   - Built-in minimum-wall and minimum-gap checks (pre-solve geometry constraints to reject unprintable or unmeshable narrow gaps before launching CFD),
   - Clean export of **both** `geometry.fluid` (negative flow cavity with named `inlet`, `outlet`, `heated_walls`, `adiabatic_walls` patches) AND `geometry.solid` (metallic fin core + base plate for CHT or FEM),
   - Emits `BoundaryZoneSpec[]` (heated base face, fluid inlet/outlet, mounting flanges, thermal interfaces) and integrates seamlessly with `render_inspection_sheet.py` in the Phase 6 Control Room!

---

## 3. Part B — Staged OpenFOAM Thermal Simulation (`Solvers/OpenFoam/Thermal/`)

To keep engineering rigor high and avoid jumping directly into multi-region meshing complexity, OpenFOAM thermal support is delivered in **two cleanly separated stages**, each with analytical literature verification and curated presets:

### 3.1 Stage 7b — Single-Region Convective Heat Transfer (Manageable First Milestone)
Solves coupled momentum + turbulence + energy/temperature inside the **fluid region** using isothermal fin walls ($T = T_{\text{wall}}$) or prescribed wall heat flux ($q'' = \text{const}$):
- **Solvers:**
  - Incompressible constant-property forced convection: `simpleFoam` + temperature transport (`scalarTransport` functionObject or lightweight `buoyantBoussinesqSimpleFoam`),
  - Variable-density / compressible gas heat exchangers (air/coolant with buoyancy or strong $\Delta T$): `buoyantSimpleFoam` / `rhoSimpleFoam` (ESI OpenFOAM v2506 compatible).
- **Extracted Thermal-Hydraulic Metrics (`OpenFoamThermalPostProcessor.cs`):**
  - `Thermal_HeatTransferW` ($\dot{Q} = \dot{m} c_p (T_{\text{out,bulk}} - T_{\text{in,bulk}})$ and surface wall heat flux integral — cross-checked for **energy balance error** `Thermal_EnergyBalanceErrorPct` analogous to `MassBalanceError`!),
  - `Thermal_OutletBulkTempK`, `Thermal_MaxWallTempK` (for constant-$q''$ cases),
  - `Thermal_ResistanceKW` ($R_{\text{th}} = (T_{\text{wall}} - T_{\text{in}}) / \dot{Q}$),
  - `Thermal_NusseltNumber` ($Nu$) & `Thermal_HTC_Wm2K` ($h$),
  - `Thermal_ColburnJ` & `Thermal_PerformanceEvaluationCriterion` (PEC = $(Nu/Nu_0) / (f/f_0)^{1/3}$),
  - Standard hydraulic metrics (`PressureDrop`, `YPlus_P95`, `LayerCoverage`, `MassBalanceError`).
- **Hard Thermal Verification Gates:**
  - Energy conservation gate (`Thermal_EnergyBalanceErrorPct <= 2%`),
  - Thermal residual & outlet-temperature steady/unsteady convergence check in `OpenFoamConvergenceJudge`,
  - Analytical validation benchmarks (`Category=OpenFoamThermalIntegration`):
    1. **Laminar Parallel-Plate / Circular Duct Heat Transfer** (fully developed $Nu = 3.66$ isothermal / $4.36$ isoflux for tube; $Nu = 7.54$ / $8.24$ for parallel plates — target `< 5%`),
    2. **Turbulent Pipe Forced Convection** vs. **Gnielinski / Dittus-Boelter correlation** (target `< 10%`).
- **Curated, Tested Thermal Presets (`SimulationPresets.cs`):**
  - `Thermal:Convection:FastAndDirty`, `Thermal:Convection:Medium`, `Thermal:Convection:StandardFine` (with curated fluid property presets: `Air_20C`, `Water_20C`, `WaterGlycol_50_50`, `Oil_ISO32`).

### 3.2 Stage 7c — Multi-Region Conjugate Heat Transfer (CHT — `chtMultiRegionSimpleFoam`)
Adds true **solid-body heat conduction inside the fins** coupled across the solid-fluid interface — essential when fin efficiency $\eta_f < 1$ matters (long thin fins, polymer/titanium/stainless heat sinks, or two-fluid heat exchangers where heat conducts across a separating wall):
- **Dual-Region Meshing Pipeline (`OpenFoamChtMesher.cs`):**
  - Multi-region `snappyHexMesh` + `splitMeshRegions -cellZones -overwrite` generating conforming `fluid` (or `fluid_hot` + `fluid_cold`) and `solid` meshes with mapped `turbulentTemperatureCoupledBaffleMixed` interface patches.
  - Strict interface quality and zero-orphan-face gates.
- **Solid Thermal Material Properties:** Extends the material library (shared with Phase 5 FEM) with thermal conductivity $k_s$ and specific heat $c_p$ (`AlSi10Mg`, `CuCrZr`, `Steel_316L`, `Ti6Al4V`, `GraphitePolymer`).
- **Analytical CHT Verification Benchmark:**
  - **1D/3D Straight Rectangular Fin in Cross-Flow / Channel Flow:** Verify simulated solid base-to-tip temperature profile and total heat dissipation against the exact analytical fin-efficiency solution $\eta_f = \tanh(mL)/(mL)$ (target `< 5%`).
- **Curated CHT Presets:** `Thermal:CHT:Medium` and `Thermal:CHT:StandardFine`.

---

## 4. Work Packages & Execution Order

### Phase 7a — PicoGK Fin & Heat-Exchanger Geometry Kernel (Local + Unit Tests)
- [x] **7A.1 — Core Thermal Kernel Primitives (`Kernels/PicoGk/HeatExchanger/`):** Implement `TechnicalFinBuilder` (straight, wavy, pin-fin, radial/helical, offset-strip) and `OrganicFinFieldBuilder` (growing/bifurcating lamellae, spatially graded fin fields, TPMS/gyroid-hybrid cores).
- [x] **7A.2 — Manufacturability Gates & Multi-Patch Export (`HeatExchangerPartAssembler.cs`):** Enforce minimum wall/gap constraints, emit watertight `geometry.fluid` + `geometry.solid` STLs + `BoundaryZoneSpec[]`, and verify clean rendering with Phase 6's `render_inspection_sheet.py`. *(Note: `pyvista` unavailable in default python; STL/patch/zone/sidecar round-trip verified.)*
- [x] **7A.3 — Geometry Regression & Printability Tests:** Unit/PicoGK tests verifying zero leaks, exact min-wall/min-gap bounds, overhang compliance (`FloatingStartDetector`), and monotonic parameter sensitivity.

### Phase 7b — 1-Region OpenFOAM Convective Heat Transfer
- [x] **7B.1 — Thermal Options, Fluid Library & Tested Presets:** Add `ThermalOptions` to `OpenFoamOptions` (or `ThermalOpenFoamOptions`), fluid thermo-property presets, and `Thermal:Convection:*` presets + JSON schemas + `docs/config-reference.md`.
- [x] **7B.2 — Case Generation, Energy-Balance Post-Processing & Convergence Gates:** Emit OpenFOAM thermal dictionaries (`thermophysicalProperties`, `T` BCs, `wallHeatFlux` / bulk-temp functionObjects), extract $\dot{Q}$, $R_{\text{th}}$, $Nu$, PEC, and enforce `Thermal_EnergyBalanceErrorPct` gate.
- [x] **7B.3 — Analytical Benchmarks & Reference Heat-Sink Project:** Verify laminar duct & turbulent Gnielinski benchmarks on Linux server, and create a showcase project (`src/projects/OrganicHeatSink/`) optimizing **Thermal Resistance vs. Pressure Drop** on a growing/graded lamella cooler. *(Verified live in WSL OpenFOAM v2506: laminar isothermal −0.05%, isoflux +0.01%, turbulent Gnielinski +1.17%; `OrganicHeatSink` StraightPlate vs GrowingLamellae +17.9% Q / −15.2% R_th / −19.0% mass.)*

### Phase 7c — Multi-Region Conjugate Heat Transfer (`chtMultiRegionSimpleFoam`)
- [x] **7C.1 — Multi-Region `snappyHexMesh` + `splitMeshRegions` Mesher & Coupled Interface Generator.**
- [x] **7C.2 — `chtMultiRegionSimpleFoam` Runner, Convergence Judge & Solid-Fluid Energy Balance Gate.**
- [x] **7C.3 — Analytical Fin-Efficiency Benchmark & Two-Fluid Counterflow Heat-Exchanger Showcase** (optionally chained via Phase 4.7 `workflow.json` with Phase 5 `CalculiX` structural pressure-containment validation!). *(Verified live in WSL OpenFOAM v2506: fin efficiency 0.6387 vs 0.6402 = 0.229% error, EB 0.0934%, 0 orphan faces; `CounterflowHeatExchanger` live 3-region CHT ±52.42 W, EB 0.0148%, 0 orphan faces.)*
- [ ] **7C.4 — Planned End-to-End Multi-Physics Test Run: Liquid Rocket Propellant Injector Head (`RocketInjectorDome`, NASA SP-8089):** Full Phase 5 + Phase 6 + Phase 7 flagship test run combining internal hydraulics, faceplate thermal/CHT cooling, and structural FEM/AM topology optimization on a real aerospace component:
  - **Reference Convention & Baseline:** Designed against **NASA SP-8089** (*Liquid Rocket Engine Injectors*) with a standardized circular chamber mounting flange (e.g. ASME B16.5 / 100–120 mm bolt circle), benchmarked apples-to-apples against a classical CNC-machined flat-plenum / concentric ring-channel injector manifold.
  - **Hydraulics (`Kernels.Vascular` + `Internal3D:Turbulent:StandardFine`):** Organic 1-to-19 or 1-to-37 concentric injector manifold distributing liquid propellant (cold-flow water / LOX / RP-1) with minimal pressure drop $\Delta P$ and uniform element-to-element flow distribution ($< 2\%$ maldistribution).
  - **Thermal / CHT Cooling (`Kernels/PicoGk/HeatExchanger/` + `Thermal:CHT:StandardFine`):** Combustion-side faceplate heat flux cooled by propellant passages with integrated organic/technical micro-fins/lamellae (`chtMultiRegionSimpleFoam`), evaluating peak faceplate temperature $T_{\max}$, thermal resistance $R_{\text{th}}$, and energy-balance closure (`CuCrZr` / `Steel_316L` / `Ti6Al4V`).
  - **Structural FEM, Modal & AM Topology Optimization (`CalculiX C3D10 StandardFine` + `VoxelSimpLangelaar` 45°):** 40–60 bar (`4–6 MPa`) internal propellant dome pressure (plus mapped `CfdSurfacePressureField`), axial thrust reaction load at the chamber flange (`RemoteForce`), companion `*FREQUENCY` modal analysis (maximizing 1st natural frequency against turbopump vibration), and 45°-overhang-free bionic stiffening ribs on the dome exterior.

---

## 5. Verification Checklist
- [x] `ArchitectureBoundaryTests` confirms `Core/` stays 100% independent of `Kernels/PicoGk/HeatExchanger/` and thermal OpenFOAM solvers.
- [x] PicoGK geometry tests pass for both technical and organic/growing fin configurations with zero leaks and valid `BoundaryZoneSpec[]`.
- [x] Stage 7b analytical benchmarks pass (`Nu` within `< 5%` laminar / `< 10%` turbulent Gnielinski; energy balance error `< 2%`).
- [x] Stage 7c CHT benchmark matches analytical fin-efficiency theory within `< 5%`.
- [x] Reference heat-sink / heat-exchanger optimization runs cleanly through Phase 6's Control Room (Inspection Sheet + Thermal-vs-ΔP Pareto front + Preset-Override audit). *(Showcases `--check`, `--smoke-test`, and live WSL CFD/CHT verified; `pyvista` render optional.)*
- [ ] End-to-end Phase 7 flagship test run (`RocketInjectorDome`, 7C.4) executes through `workflow.json` + Control Room and documents quantitative hydraulic, thermal/CHT, modal, and mass outcomes against the NASA SP-8089 flat-plenum baseline.
