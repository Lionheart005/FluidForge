# Cut variants — tpms_hybrid_deep_08 + helical_diagrid

Convention: `cutOutSdf(p) < 0` is removed; every layer is rendered as `max(layerSdf, -cutOutSdf)`. Layers: hot (amber), cold (ice blue), core solid + shell/ribs/flange (titanium grey).

## `v1_half_plane` — Half-plane longitudinal section

Classic clean section: y < 0 removed. Shows the full stub-to-stub architecture (4 × Ø40 stubs, transition lofts, twisted TPMS core, hot/cold separation) and the diagrid ribs in profile.

![v1_half_plane](media/cut_variant_v1_half_plane.png)

## `v2_helical_window` — Sculptural helical window

A 150° sector whose centre rotates around z with the diagrid helix pitch (k = π/200 mm⁻¹); only over the core (|z| ≤ 110 mm), so stubs and flange stay intact. Keeps ~58 % of the shell — museum look along the ribs.

![v2_helical_window](media/cut_variant_v2_helical_window.png)

## `v3_stepped_quarter_plus_core` — Stepped museum section

Middle (|z| ≤ 60 mm) opened by 180° (y < 0), free end (z > 60) only a 90° quarter (x < 0 ∧ y < 0), flange end (z < −60) fully closed. The diagrid shell acts as a bridge framing the exposed TPMS core.

![v3_stepped_quarter_plus_core](media/cut_variant_v3_stepped_quarter_plus_core.png)

## `v4_curved_scoop` — Curved scoop / organ cut

A soft ellipsoidal scoop (centre (0, −58, +10), radii 46/58/78 mm) from the side through shell and core; flange and stubs stay complete, the interior bulges out like a dissected organ.

![v4_curved_scoop](media/cut_variant_v4_curved_scoop.png)

## `v5_triple_slice_stair` — Diagonal oblique section

Oblique plane 0.85·y + 0.35·z < 0 removed: exposes cross-section and longitudinal run plus the stubs at once.

![v5_triple_slice_stair](media/cut_variant_v5_triple_slice_stair.png)

Export: `SealNoseFinalExporter.ExportFinalBundle(repoRoot, variantId, ribMode, cutName, voxelSizeMm)`.
