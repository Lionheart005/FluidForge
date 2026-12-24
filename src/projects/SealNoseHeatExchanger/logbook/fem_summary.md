# FEM shell-rib study (C3D8I voxel-hex + CalculiX)

**ASSUMPTIONS (no customer load specification exists):**

- Material PA12_SLS (ASSUMPTION): E = 1700 MPa, ν = 0.40, ρ = 930 kg/m³, σ_y = 48 MPa, required SF ≥ 2.0 → σ_zul = 24 MPa. Isotropic, linear elastic (SLS anisotropy / creep ignored).
- Support (ASSUMPTION): fixed XYZ at all nodes with z ∈ [-104, -96] mm and r ≥ 56 mm (flange / bolt ring, Ø134 flange, 8 × Ø5.5 holes).
- Loads (ASSUMPTION): F_x = 100 N transverse + F_z = 200 N axial, equally distributed over all nodes z ≥ +140 mm; self weight g = 9810 mm/s² in −z.
- Geometry: hollow shell = OuterBodySdf(mode) minus FullDomain inset by 2.6 mm (core + loft + stubs; stub ends closed by a 2.6 mm cap), ribs h = 5.0 mm, b = 4.0 mm, n = 8. STL via O12 at 2.00 mm (render/reference only); FEM mesh = direct conforming C3D8I voxel-hex mesh from the shell SDF, dx = 2.40 mm.

| Mode | Element | Nodes | Elements | Mass [g] | σ_vM max [MPa] | |u| max [mm] | SF = σ_y/σ_max | SF ≥ 2 | Image |
|---|---|---:|---:|---:|---:|---:|---:|---|---|
| smooth | C3D8I (hex voxel) | 46819 | 21917 | 281.8 | 9.19 | 0.576 | 5.22 | yes | media/fem_smooth.png |
| helical_diagrid | C3D8I (hex voxel) | 55474 | 26667 | 342.8 | 8.91 | 0.524 | 5.39 | yes | media/fem_helical_diagrid.png |
| load_path_tapered | C3D8I (hex voxel) | 48710 | 23224 | 298.6 | 9.12 | 0.544 | 5.27 | yes | media/fem_load_path_tapered.png |
| organic_vein | C3D8I (hex voxel) | 51323 | 23970 | 308.2 | 9.07 | 0.558 | 5.29 | yes | media/fem_organic_vein.png |

## Assessment

- smooth shell already satisfies SF ≥ 2.0 under the assumed load case; ribs primarily serve stiffness/buckling margin and visual identity.
- helical_diagrid: mass +61.1 g vs. smooth, σ_max 8.91 MPa (-3 %), |u| 0.524 mm (-9 %).
- load_path_tapered: mass +16.8 g vs. smooth, σ_max 9.12 MPa (-1 %), |u| 0.544 mm (-5 %).
- organic_vein: mass +26.4 g vs. smooth, σ_max 9.07 MPa (-1 %), |u| 0.558 mm (-3 %).
- Caveats: linear static only (no buckling / creep / fatigue / thermal stress); peak stresses at the fixed-node boundary and re-entrant corners (bolt holes, rib roots) are partly mesh-dependent singularities; the voxel-hex mesh has a staircase boundary (wall thickness quantised to dx, ~1 C3D8I element through the 2.6 mm wall — incompatible modes capture linear bending well) and produces artificial stress peaks at voxel edges/corners. Results are for comparison between modes, not certification.
- smooth: Voxel-hex C3D8I mesh at dx = 2.40 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 89 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- helical_diagrid: Voxel-hex C3D8I mesh at dx = 2.40 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 89 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- load_path_tapered: Voxel-hex C3D8I mesh at dx = 2.40 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 89 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
- organic_vein: Voxel-hex C3D8I mesh at dx = 2.40 mm (cell active if SDF(center) <= 0, largest 6-connected component kept, 104 loose voxels dropped). Staircase boundary: wall thickness quantised to multiples of dx, mass = n_el*dx^3*rho deviates from the STL volume; expect artificial stress peaks at voxel edges/corners — compare modes, do not certify.
