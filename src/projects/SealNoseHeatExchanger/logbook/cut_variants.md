# V2 cut-away study — macro_tpms_hybrid_s015 + organic_vein

Convention: `cutOutSdf(p) < 0` is removed; layers: hot (amber), cold (ice blue), core + shell/ribs/flange (titanium).

## `v1_half_plane` — Half-plane longitudinal section (y = 0)

y < 0 removed: shows both axial hot bells (z = ±155), both cold ring plena, both ±X cold stubs (x = ±100) and the complete organic core with its hard hot/cold separation in one view.

![v1_half_plane](media/cut_variant_v1_half_plane.png)

## `v2_helical_window` — 155° helical window

A 155° sector whose centre follows the diagrid helix (k = π/200 mm⁻¹), only along the core |z| ≤ 95 mm: ribs, flange and all four stubs stay intact — museum look.

![v2_helical_window](media/cut_variant_v2_helical_window.png)

## `v3_stepped_organ` — Stepped organ section

Upper half (z > 0, y < 0) opened 180°, lower half only a 90° sector (x < 0, y < 0): shows the channel cross-section AND the transition of the top cold stub into its ring plenum.

![v3_stepped_organ](media/cut_variant_v3_stepped_organ.png)

## `v4_curved_scoop` — Curved scoop

Organic ellipsoidal scoop from the flank (centre (0, −62, 0), radii 42/44/70 mm): all four stubs and the flange stay complete, the core bulges out like a dissected organ.

![v4_curved_scoop](media/cut_variant_v4_curved_scoop.png)

Export: `SealNoseFinalExporter.ExportFinalBundle(repoRoot, variant, ribMode, cutName, voxelSizeMm ≤ 0.30)`.
