# Print & Assembly Guide — `SealNoseHeatExchanger` v3 (3-Part FDM X-Crossflow)

> **Print test coupons FIRST (`final/coupons/`), then print Part B (the core), then Parts A and C.**
> All three print STLs (`final/print/A_head.stl`, `B_core.stl`, `C_foot.stl`) are already exported in their **support-free print orientation resting flat on `z = 0`** for a **250 × 210 × 210 mm** build volume (0.4 mm nozzle).

---

## 1. Material & Slicer Settings (PETG, 0.4 mm Nozzle)

| Setting | Recommended Value | Rationale |
|---|---|---|
| Material | **PETG** | Moisture-resistant (warm exhaust condensate), low thermal conductivity (`k ≈ 0.20–0.23 W/(m·K)` limits axial conduction losses), ductile under bolt preload |
| Nozzle | **0.4 mm** | Separator wall `≥ 1.2 mm` = exact **3 perimeters** (airtight target); outer wall `≥ 2.4 mm` = **6 perimeters** |
| Layer height | **0.20 mm** (0.16 mm optional for finer lamella curves) | Keeps 45–50° overhangs crisp; matches groove depths (`2.3 mm`) within ±0.1 mm |
| Perimeters / Wall loops | **3** (inner separator walls) / **4–6** (outer shell & flanges) | Avoids thin-wall pinholes between hot and cold air |
| Top / Bottom solid layers | **5** (≥ 1.0 mm) | Rigid flat O-ring & fan gasket seats |
| Infill | **25 % Gyroid** (flanges, keels, fan plates) | Core lamellae print as solid perimeters |
| Supports | **NONE (OFF)** | All three parts are designed support-free; internal core supports are impossible to remove |
| Seam position | **Aligned / Rear** (outer walls), **Nearest** (internal lamellae) | Prevents seam blobs inside narrow channels |
| Cooling | **30–50 %** PETG fan | Maximizes interlayer adhesion (airtightness!) without drooping overhangs |
| Print time & filament | *Determine in your slicer (PrusaSlicer / OrcaSlicer / Bambu Studio) once the final `print/*.stl` files are sliced — no unverified estimate is claimed here.* | Depends on final optimized core height, waist width, and printer speed |

---

## 2. Step 0 — Mandatory Test Coupons (`final/coupons/`)

Print and verify all four small coupons **before** committing filament to the full core:

1. **`coupon_lamella_40mm.stl`** (40 × 40 × 40 mm core sample):
   - Check that all lamellae print cleanly with **zero supports**, **zero stringing plugs**, and **no light shining through the separator walls** when held up to a flashlight.
2. **`coupon_joint_seal_bolt.stl`** (flange corner + O-ring groove + vent slot + M4 bore + hex pocket + pin):
   - Press a piece of **Ø 3.0 mm silicone/EPDM cord** into the `4.2 × 2.3 mm` groove: verify it sits proud by ~0.7 mm and closes cleanly under M4 preload (nominal groove fill `73.2 %`).
   - Test-fit **M4 DIN 934 nut** in the `7.3 mm` AF hex pocket (snug, does not spin) and **M4 DIN 912 screw + DIN 125 washer** through the `Ø 4.5 mm` hole.
   - Verify the `2.2 × 2.2 mm` open vent groove exits cleanly to the outside.
3. **`coupon_fan_pattern.stl`** (120 mm fan rim):
   - Bolt a real **120 mm PC fan** (e.g., Arctic P12 PWM PST) onto the `105 × 105 mm` hole pattern with M4×40 DIN 912 screws; verify clear bore (`Ø 115 mm`), cable notch, and gasket seat.
4. **`coupon_dn100_spigot.stl`** (DN 100 spigot ring):
   - Slide a real **EN 1506 DN 100 spiral duct** (`ID 100 mm`) over the `Ø 99.0 mm` spigot with a Ø 3.0 mm O-ring in the groove; verify smooth push-fit with firm seal compression.

---

## 3. Print Orientations (`final/print/`)

| File | Orientation on Build Plate (`z = 0`) | Notes |
|---|---|---|
| **`B_core.stl`** | **Upright (`+z`)** — bottom joint flange flat on bed, integral alignment pins pointing UP | Print first after coupons; verify first-layer adhesion on the 230 × 180 mm flange footprint |
| **`A_head.stl`** | **Inverted (180° about `x`)** — flat dual fan mounting plates on bed, joint flange at top with 45° support frustum underneath | Zero supports needed; smooth upward duct transition |
| **`C_foot.stl`** | **Inverted (180° about `x`)** — flat joint flange on bed, dual DN 100 spigots pointing straight UP | Zero supports needed; 45° internal groove boss prints cleanly |

---

## 4. Assembly Sequence

See [`parts_list.md`](parts_list.md) (generated from the final winner geometry in `final/parts_list_generated.md`) for exact quantities and cord lengths.

1. **Prepare O-ring seals:** Cut Ø 3.0 mm silicone/EPDM cord (70 Shore A) to the exact per-groove lengths in `parts_list.md` (4 joint rings + 2 DN 100 spigot rings) and butt-glue with cyanoacrylate/silicone adhesive on a clean 45° scarf cut. Seat all 4 joint rings into the grooves on **Part B** (2 top, 2 bottom).
2. **Seat captive nuts:** Press **20× M4 DIN 934 hex nuts** into the `7.3 mm` AF pockets on the joint flanges of **Part A** (10) and **Part C** (10), and **8× M4 DIN 934 nuts** into the fan mounting pockets of **Part A**.
3. **Insert bottom dowel pins:** Push **2× ISO 2338 Ø 5 × 8 mm dowel pins** into the asymmetric alignment holes on the bottom face of **Part B** (top face has integral printed alignment pins — asymmetric placement makes 180° misassembly impossible).
4. **Bolt Part B ↔ Part C (bottom joint) and Part B ↔ Part A (top joint):**
   - Place **M4 DIN 125 washers** under all **20× M4×25 DIN 912** screw heads (inserted from the Part B side).
   - Tighten in a **crisscross star pattern** in two passes to **`0.20–0.30 N·m`** (hand-tight with a short 3 mm Allen key — required sealing preload is `~221 N` / `~0.18 N·m`, PETG washer bearing safety factor `≈ 10`, do NOT over-torque!).
   - Verify the two **vent slots** along `x = 0` at `±y` remain visibly open and unobstructed.
5. **Mount the two 120 mm PC fans onto Part A:**
   - Place a thin foam or TPU gasket on the flat fan seats.
   - **Check airflow direction against the embossed arrows on Part A!**
     - **Right fan (`+x = +62 mm`, Abluft / Warm inlet):** **PUSHES** warm indoor exhaust air **DOWN** into the heat exchanger.
     - **Left fan (`-x = -62 mm`, Zuluft / Cold outlet):** **PULLS** warmed fresh supply air **UP** out of the heat exchanger into the room.
   - Route fan cables through the perimeter cable notches and fasten with **8× M4×40 DIN 912** screws + DIN 125 washers + DIN 934 nuts (`~0.25 N·m`).
6. **Connect DN 100 ducts onto Part C:**
   - Seat the 2 DN 100 O-rings into the spigot grooves and push the EN 1506 DN 100 ducts over the spigots (left `-62 mm`: cooled exhaust Fortluft going outside; right `+62 mm`: cold fresh Außenluft coming in).

---

## 5. Mandatory Airtightness & Cross-Leak Test (Before Deployment)

1. **Cross-leak test (Hot ↔ Cold):** Seal both ends of the **warm** path (top-right fan opening + bottom-left DN 100 spigot) with tape/plugs, leaving a small hose fitting at one end. Apply gentle positive pressure (`~50–100 Pa`, e.g., by mouth or small aquarium pump / soapy water test) to the warm channel while checking the **open cold** channel (and the **joint vent slots** at `x = 0, ±y`) for airflow or bubbles.
   - **Pass criterion:** Zero flow out of the cold channel; any tiny flange-gasket weep exits harmlessly through the open vent slot to ambient, never across to the supply stream.
2. **External porosity mitigation (if needed):** If FDM thin-wall micro-porosity is detected in a coupon or core, seal the exterior/interior lightly with a thin coat of food-safe/low-VOC epoxy or acrylic conformal sealer (drained thoroughly while wet so narrow `≥ 2.4 mm` channels never bridge).
