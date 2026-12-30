# Stückliste & Mechanik — V3-Sieger `hybrid_morph_spatial_nsga2_g08v06` (hybrid_morph_spatial)

_Automatisch erzeugt aus den echten Siegerparametern (2026-12-30 18:03 UTC) — `JointsAndFasteners.ComputePartsAndMechanics`._

## Gedruckte Teile (PETG, stützfrei)

| Teil | Datei | Druckausrichtung | Höhe [mm] |
|---|---|---|---|
| A Kopf (2 × 120-mm-Lüfterplatte) | `print/A_head.stl` | gedreht, Lüfterfläche auf z = 0 | 100.0 |
| B Kern (Lamellen, Passstifte oben) | `print/B_core.stl` | aufrecht, untere Fuge auf z = 0 | 199.0 |
| C Fuß (2 × DN100-Stutzen) | `print/C_foot.stl` | gedreht, Fugenflansch auf z = 0 | 100.0 |

## Zukaufteile

| Pos | Benennung | Norm | Menge | Bemerkung |
|---|---|---|---|---|
| 1 | Socket head cap screw M4×25 | DIN 912 / ISO 4762, 8.8 A2 | 20 | joint flanges (10 per joint, head on part B) |
| 2 | Socket head cap screw M4×40 | DIN 912 / ISO 4762, 8.8 A2 | 8 | 2 × 120 mm PC fans, 105 × 105 pattern |
| 3 | Washer M4 (4.3 × 9 × 0.8) | DIN 125-A | 28 | under every head |
| 4 | Hex nut M4 (SW 7) | DIN 934 / ISO 4032 | 28 | in SW 7.3 hex pockets |
| 5 | Dowel pin Ø5 × 8 | ISO 2338 m6 | 2 | bottom joint B/C (holes Ø5.3 × 4.5 in both) |
| 6 | O-ring cord Ø3.0 silicone/EPDM | 70 Shore A | 1 | total 2091 mm: 4 joint rings (369 / 369 / 369 / 369 mm) + 2 DN100 rings (308 mm), cut + vulcanise/glue |
| 7 | PC fan 120 mm | 120 × 120 × 25 | 2 | warm inlet top right (+62), cold outlet top left (−62) |
| 8 | Pipe DN100 | EN 1506 DN100 (OD 99.0 mm) | 2 | push-fit over spigots |

## O-Ring-Schnur Ø3,0 mm (Zuschnitt)

- Fuge oben, warm: **369 mm**
- Fuge oben, kalt: **369 mm**
- Fuge unten, warm: **369 mm**
- Fuge unten, kalt: **369 mm**
- DN100-Stutzen: 2 × **308 mm**
- **O-Ring-Schnurlänge gesamt: 2091 mm** (+ 10 % Verschnitt ≈ 2300 mm)
- Nut 4.2 × 2.3 mm: Füllgrad nominal 73 %, worst case (−0,2 mm FDM) 84 %, Verpressung 23 %

## Mechanik-Handrechnung (PETG σ_y = 45 MPa, E = 2100 MPa)

| Größe | Wert | SF |
|---|---|---|
| Schnur-Linienlast | 1.50 N/mm | |
| Dichtkraft je Fuge / je Schraube (10 × M4) | 1106 N / 111 N | |
| Vorspannkraft / Anzugsmoment | 221 N / 0.18 N·m | |
| Flächenpressung Scheibe DIN 125 | 4.51 MPa | 10.0 |
| Flanschbiegung (max. Schraubenabstand 68 mm) | 2.16 MPa, δ = 0.033 mm | 20.8 |
| Schraube M4 8.8 | 25.2 MPa | 25.4 |
| Mittelsteg (Spannweite 159 mm, Kiel 31.5 mm) | 2.99 MPa, δ = 0.059 mm | 15.1 |
| Zul. Durchbiegung (10 % der Verpressung) | 0.069 mm | OK |

**Mechanik-SF_min = 9.99 ≥ 3 ✔**, Durchbiegung OK ✔.

## Direkt aus den Druck-STLs gemessen

- Lüfterlochbild: 105.000 × 105.000 mm (Soll 105.0 × 105.0 ± 0.1)
- DN100-Außendurchmesser: 99.000 mm (Soll 99.0 ± 0.1)
- Passstift-Spiel: 0.300 mm (Stift Ø5.000, Bohrung Ø5.300)
