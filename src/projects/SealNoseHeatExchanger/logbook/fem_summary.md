# FEM shell-rib study (C3D8I voxel-hex + CalculiX)

**ASSUMPTIONS (no customer load specification exists):**

- Material PA12_SLS (ASSUMPTION): E = 1700 MPa, ν = 0.40, ρ = 930 kg/m³, σ_y = 48 MPa, required SF ≥ 2.0 → σ_zul = 24 MPa. Isotropic, linear elastic (SLS anisotropy / creep ignored).
- Support (ASSUMPTION): fixed XYZ at all nodes with z ∈ [-107, -99] mm and r ≥ 56 mm (flange / bolt ring, Ø134 flange, 8 × Ø5.5 holes).
- Loads (ASSUMPTION): F_x = 100 N transverse + F_z = 200 N axial, equally distributed over all nodes z ≥ +140 mm; self weight g = 9810 mm/s² in −z.
- Geometry: hollow shell = OuterBodySdf(mode) minus FullDomain inset by 2.6 mm (core + loft + stubs; stub ends closed by a 2.6 mm cap), ribs h = 5.0 mm, b = 4.0 mm, n = 8. STL via O12 at 1.00 mm (render/reference only); FEM mesh = direct conforming C3D8I voxel-hex mesh from the shell SDF, dx = 1.80 mm.

| Mode | Element | Nodes | Elements | Mass [g] | σ_vM max [MPa] | |u| max [mm] | SF = σ_y/σ_max | SF ≥ 2 | Image |
|---|---|---:|---:|---:|---:|---:|---:|---|---|
| smooth | C3D8I (hex voxel) | 133806 | 75289 | 408.3 | 10.98 | 2.038 | 4.37 | yes | media/fem_smooth.png |
| helical_diagrid | C3D8I (hex voxel) | 142344 | 80499 | 436.6 | 425.59 | 1.822 | 0.11 | NO | media/fem_helical_diagrid.png |
| load_path_tapered | C3D8I (hex voxel) | 135890 | 76859 | 416.9 | 10.56 | 1.904 | 4.55 | yes | media/fem_load_path_tapered.png |
| organic_vein | C3D8I (hex voxel) | 138140 | 77499 | 420.3 | 10.32 | 1.935 | 4.65 | yes | media/fem_organic_vein.png |

## Assessment

- smooth shell already satisfies SF ≥ 2.0 under the assumed load case; ribs primarily serve stiffness/buckling margin and visual identity.
- helical_diagrid: mass +28.3 g vs. smooth, σ_max 425.59 MPa (+3775 %), |u| 1.822 mm (-11 %).
- load_path_tapered: mass +8.5 g vs. smooth, σ_max 10.56 MPa (-4 %), |u| 1.904 mm (-7 %).
- organic_vein: mass +12.0 g vs. smooth, σ_max 10.32 MPa (-6 %), |u| 1.935 mm (-5 %).
- Caveats: linear static only (no buckling / creep / fatigue / thermal stress); peak stresses at the fixed-node boundary and re-entrant corners (bolt holes, rib roots) are partly mesh-dependent singularities; the voxel-hex mesh has a staircase boundary (wall thickness quantised to dx, ~1 C3D8I element through the 2.6 mm wall — incompatible modes capture linear bending well) and produces artificial stress peaks at voxel edges/corners. Results are for comparison between modes, not certification.
- smooth: Voxel-hex C3D8I mesh at dx = 1.80 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 0 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- helical_diagrid: Voxel-hex C3D8I mesh at dx = 1.80 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 0 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- load_path_tapered: Voxel-hex C3D8I mesh at dx = 1.80 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 0 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- organic_vein: Voxel-hex C3D8I mesh at dx = 1.80 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 0 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
