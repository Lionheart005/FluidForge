# Plan: Gefaltete Zweifluid-Lamellen („Robbennase“) — Kernel, Vernetzung, Export

- **Stand:** 2026-12-23, bereit zur Umsetzung.
- **Branch:** `feat/seal-nose-heat-exchanger`
- **Grundlage:** [Konzept](konzept_seal_nose_heat_exchanger.md) mit den Entscheidungen E1–E11.
- **Danach:** Das Projekt selbst baut ein Agent nach [`brief_seal_nose_heat_exchanger.md`](brief_seal_nose_heat_exchanger.md). Projektmaße gehören dorthin, nicht in den Kernel.
- **Prototyp:** [`prototypes/seal_nose/`](prototypes/seal_nose/README.md)

---

## 1. Ziel

FluidForge soll runde Wärmetauscherkerne bauen, prüfen und simulieren können, in denen **eine einzige, organisch gefaltete Wand** zwei Luftströme trennt. Der Kern darf entlang der Achse stark verdreht sein. Dazu kommen Übergänge zu runden Anschlüssen, eine organische Außenhülle mit Stützrippen und hochaufgelöste STL-Dateien für Blender.

**Nicht Teil dieses Plans:** Feuchte, Eis, zeitabhängige Strömung, Bronchien-Verteiler (E7 c), Druckversuche (E10 c).

## 2. Was der Prototyp gezeigt hat

![Berechnete Querschnitte](../docs/images/seal_nose_section_prototype.jpg)

Kern 110 × 200 mm, Wand 0,8 mm, Kunststoff, 15 m³/h je Richtung, trockene Luft:

| Kurve | Spalt | Verdrehung | Druckverlust | Rückgewinnung |
|---|---|---|---|---|
| a, kurz ausgeglichen | 1,8 mm | 0° | 14 Pa | 57 % |
| d, länger ausgeglichen | 1,8 mm | 0° | 17 Pa | 65 % |
| e, länger ausgeglichen | 1,6 mm | 0° | 20 Pa | 70 % |
| e | 1,6 mm | 120° | 23 Pa | 71 % |
| e | 1,6 mm | 170° | 27 Pa | 71 % |
| e bei 10 m³/h | 1,6 mm | 120° | 16 Pa | 78 % |
| ideale Platten zum Vergleich | 1,6 mm | – | 23 Pa | 79 % |

**Folgerungen**
1. **Gleichmäßige Kanäle entscheiden über alles.** Frühe Kurven mit zu breiten Stämmen kamen auf 22–34 %, obwohl sie fast gleich aussahen.
2. **80 % sind in Größe S bei 15 m³/h nicht realistisch.** Ziel ist jetzt 70 %.
3. **Das ganze Teil ist doch simulierbar.** Der Querschnitt bleibt gleich und dreht sich nur. Ein 2D-Netz, das mitgedreht gestapelt wird, ergab für 200 mm und 120° 4,5 Mio. Zellen. `checkMesh` meldete für das Gesamtnetz „Mesh OK“ (größte Nichtorthogonalität 61°, Schiefe 1,4). Nach `splitMeshRegions` hatten beide Seiten jeder Kontaktfläche gleich viele Flächen (293.960 und 294.200). Damit entfällt die Einschränkung aus Konzept 3.4.
4. **Die Verdrehung kann optimiert werden,** weil jeder Winkel dieselbe Simulation durchläuft (E4).
5. **Dieselben Zahlen mit anderer Startzahl oder Armzahl streuen stark** (59 % bei 9 Armen gegen 70 % bei 6). Der Erzeuger muss mehrere Startzahlen probieren.

**Noch nicht belegt:** Es lief keine 3D-Strömungsrechnung. Die Zahlen stammen aus einem 2D-Löser für eingelaufene Strömung. An gleichmäßigen Streifen ergab er 71 %, die Plattenformel sagt 76 %. Ein Teil der Differenz kommt von den schmaleren Randkanälen des Testfalls.

## 3. Aufbau der Lösung

```text
FoldedSeparatorSpec ─► K1 Kurve (2D, reines C#)
                          ├─► K2 Querschnittslöser ─► Vorauswahl, Gate Kanalbreite
                          ├─► K3 verdrehter Kern (Voxel) ─► K4 Wurzel-Übergänge ─► K5 Hülle + Rippen
                          │        └─► vorhandene Gates ─► K9 STL für Blender
                          └─► K6 gestapeltes Netz ─► K7 laminares CHT-Preset ─► K8 Kennzahlen
```

**Grundsatz:** Voxelmodell und Simulationsnetz entstehen aus **derselben Kurve**. Ein Test vergleicht beide (K6).

**Koordinaten:** Achse +Z, Länge in mm, `z = 0` ist das kalte Ende (Außenluft), `z = L` das warme Ende (Raum). Verdrehung linear: `φ(z) = φ₀ + τ·z`.

| | warmer Strom (Abluft) | kalter Strom (Zuluft) |
|---|---|---|
| Eintritt | `z = L`, runder Anschluss in der Mitte | `z = 0`, äußerer Ring |
| Austritt | `z = 0`, runder Anschluss in der Mitte | `z = L`, äußerer Ring |

---

## 4. Arbeitspakete

Ein Paket = ein Commit. Es gelten die [verbindlichen Regeln](README.md#binding-rules-for-every-plan-from-phase-51): `StandardFine` als Standard, zweiseitige Gate-Tests, deterministische Tests ohne installierte Löser.

### K0 — Ausgangslage sichern
- `dotnet build` und schnelle Tests laufen lassen, Ergebnis notieren. Drei bekannte Fehlschläge stehen in `docs/known-issues.md`.
- Bestehende Layouts (`AlternatingLayers`, `Coaxial`, `Tpms*`) dürfen sich in keinem Paket ändern.

### K1 — Erzeuger der gefalteten Trennwand
**Neu:** `src/FluidForge/Kernels/Planar2D/FoldedSeparator.cs` und `FoldedSeparatorSpec.cs`. Reines C#, kein PicoGK.

```csharp
public sealed record FoldedSeparatorSpec(float OuterRadiusMm, float GapMm, float WallMm)
{
    public int ArmCount { get; init; } = 6;            // Hauptarme der Startkurve
    public float FingerSlope { get; init; } = 0.4f;    // Schräge der Seitenlamellen (Farnwinkel)
    public float Irregularity { get; init; } = 0.4f;   // 0 = regelmäßig, 1 = stark gewachsen
    public float RimGapFactor { get; init; } = 0.8f;   // Randkanal hat nur eine Heizfläche
    public float CoreRodRadiusMm { get; init; } = 0f;  // 0 = automatisch
    public float TwistRadPerMm { get; init; } = 0f;    // für den Breitenausgleich, siehe unten
    public int Seed { get; init; } = 1;
    public int SeedCandidates { get; init; } = 8;      // beste Startzahl laut K2
}
public sealed record FoldedSeparatorCurve(IReadOnlyList<Vector2> Points, float CoreRodRadiusMm, ChannelGapReport Gaps, int UsedSeed);
```

**Ablauf**
1. **Startkurve:** je Arm zwei Halbsektoren. Die Wand läuft kammartig zwischen warmem Stamm (von der Mitte) und kaltem Stamm (vom Rand) hin und her. Gerade Zahl an Durchgängen, damit die Kurve an Rand und Kern richtig schließt.
2. **Unregelmäßigkeit:** Startzahl steuert Armwinkel, Krümmung und Lamellenschräge.
3. **Ausgleich:** je Schritt Glättung vierter Ordnung, Abstoßung unterhalb des Sollabstands `Spalt + Wand`, Verschiebung zur breiteren Seite. Lamellenspitzen wachsen in zu breite Stämme hinein.
4. **Verdrehung berücksichtigen:** In einem verdrehten Kanal ist der echte Spalt kleiner als der im Querschnitt. Bei 120° und 110 mm sind es am Rand bis zu 13 %. Sollabstand in der Ebene daher `s₂D = s · √(1 + τ²·r²·n_φ²)`, mit `n_φ` = Anteil der Wandnormalen in Umfangsrichtung. Der Prototyp hat diese Korrektur noch nicht.
5. **Krümmung begrenzen:** Radius der Mittellinie mindestens `Wand/2 + 0,3 mm`, sonst überschneiden sich die Wandseiten.
6. **Schlussprüfung:** keine Selbstüberschneidung der Kurve und beider Wandseiten. Sonst Startzahl verwerfen. Bleibt keine übrig: klare Fehlermeldung.

Gleiche Eingabe muss auf jedem Rechner dieselbe Kurve ergeben. Also eigener Zufallsgenerator mit fester Startzahl, feste Reihenfolge und Kräfte je Punkt ohne parallele Summen.

**Tests** (`FoldedSeparatorTests.cs`)
- Gleiche Startzahl ergibt gleiche Punkte, andere Startzahl eine andere Kurve.
- Eine geschlossene Kurve, 0 Überschneidungen, warmer und kalter Bereich jeweils zusammenhängend.
- Zweiseitig: Eine absichtlich gekreuzte Kurve wird abgelehnt.
- Für Spalt 1,4 / 1,6 / 2,0 mm und 5 / 6 / 9 Arme: mindestens 80 % der Wandlänge innerhalb ±15 % des Sollspalts (Prototyp: 73–84 %).
- Mit Verdrehung 120°: senkrecht zur Wand gemessener Spalt erfüllt dieselbe Grenze.
- Laufzeit je Startzahl als `Performance`-Test, Ziel unter 10 s im Release-Build.

### K2 — Schneller Querschnittslöser und Gate für die Kanalbreite
**Neu:** `src/FluidForge/Solvers/Common/CounterflowSectionSolver.cs`. Der Kernel darf Löser nicht kennen. Deshalb bekommt K1 die Bewertung als Funktion übergeben, das Projekt verbindet beides.

Rechnet auf einem 2D-Gitter in mitgedrehten Koordinaten: Geschwindigkeit laminar, daraus Druckverlust, danach Wärmeübergang bei gleichen Gegenströmen. Ausgabe: `RecoveryEstimate`, `PressureDropHotPa`, `PressureDropColdPa`, `FastFlowFraction`.

- **Zweck:** Vorauswahl von Startzahlen und unabhängige Gegenprobe der 3D-Rechnung. **Nie** als Endergebnis ausgeben, Kennzeichnung immer `Exploration`.
- **Kurzschluss-Gate** im Kernel, rein geometrisch: `MinGapWithinToleranceFraction` (Standard 0,75) und `MaxLocalGapRatio` (Standard 1,8). Gemessen wird der größte Kreis, der in den Kanal passt, nicht der Strahl entlang eines Stamms.

**Tests:** ebene Kanäle gegen `f·Re = 96` und `Nu = 8,235` (je ±2 %), mit Wandwiderstand gegen die Plattenformel, Gitterverfeinerung konvergiert, Verdrehung 0 = unverdreht. Gate zweiseitig: Kurve mit künstlich verbreitertem Stamm fällt durch, gute Kurve besteht.

### K3 — Verdrehter Kern im Lamellen-Kernel
**Ändern:** `HeatExchangerSpec.cs` (`DualFluidLayout.FoldedLamellae`, `DualFluidSpec.Folded`), `OrganicFinFieldBuilder.cs` (`BuildFolded`, `Analyze`). Vorbild ist `BuildCoaxial`.

- Abstandsfeld einmal in 2D (vorhandenes `Edt2D` als Muster, Gitter 0,1 mm), danach je Voxel um `−φ(z)` zurückdrehen. Abstand durch `√(1 + τ²(∂f/∂φ)²)` teilen, damit Wanddicke und Versatz stimmen.
- Wand 0,8 mm senkrecht zur Oberfläche, Kernstab und Randzylinder gehören zum Festkörper.
- **Überhang:** Neigung am Rand `atan(R·Θ/L)`. Bei 110 × 200 mm: 29° bei 120°, 38° bei 170°. `Analyze` meldet den Wert und lehnt mehr als 45° ab.

**Tests:** Wanddicke und Spalt im Voxelmodell, 0 Leckvoxel, beide Fluide durchgängig, Volumen Voxel gegen 2D-Fläche × Länge (±2 %), Überhang-Grenze zweiseitig, alte Layouts unverändert.

### K4 — Wurzel-Übergänge an beiden Enden
**Warum nötig:** Würde die Luft nur durch die schmalen Stämme in die Lamellen gelangen, wären es bei 6 Stämmen, 1,6 mm Breite und 30 mm Höhe rund **14 m/s** statt 1,4 m/s im Kern. Der Druckverlust wäre höher als im ganzen Kern und die Verteilung schlecht.

**Lösung, von den Bronchien abgeschaut:** Am Ende ziehen sich die warmen Lamellen zurück und laufen in viele runde **Wurzeln** zusammen, die in eine Kuppel mit dem mittigen Anschluss münden. Um die Wurzeln herum entsteht ein freier Raum, durch den die kalte Luft zum äußeren Ring strömt.

```text
   Ring kalt │  Anschluss warm  │ Ring kalt
        ╲    │     Kuppel 45°   │    ╱
          ╲  ╲  ╲  │  │  ╱  ╱  ╱          Wurzeln, dazwischen kalte Luft
           ║ ║ ║ ║ ║ ║ ║ ║ ║              Lamellen
```

- **Neu:** `RootManifoldSpec { RootCount = 60, RootDiameterMm = 6, HeightMm = 45, HotPortDiameterMm = 50, MaxSlopeDeg = 40 }` und `FoldedRootManifold.cs`.
- **Wurzelpunkte:** gleichmäßig auf der Mittellinie des warmen Bereichs verteilt, gemessen **entlang der Kanäle**. Jeder Zweig bekommt mindestens eine Wurzel.
- **Rückzug:** In Höhe `s` bleibt vom warmen Bereich nur, was entlang des Kanals näher als `D(s)` an einer Wurzel liegt. `D` nimmt höchstens mit 40° ab. So entsteht über jeder Lamelle ein Bogen.
- **Wurzeln** wachsen gleichzeitig weich von Spaltbreite auf vollen Durchmesser. Der kalte Bereich ist der Rest abzüglich Wand. An jeder Höhe gelten Mindestwand und Mindestspalt.
- 60 Wurzeln à 6 mm ergeben 2,5 m/s, der Anschluss Ø 50 mm 2,1 m/s (3 Pa Staudruck).
- Beide Anschlüsse liegen auf derselben Stirnfläche: innen Kreis, außen Ring. Dafür reichen die vorhandenen `InletRegion`/`OutletRegion`.
- **Patent-Gegenprobe:** Anschlusslage und Bauart gegen die Ansprüche von US10830141B2 (spiralförmiger Rekuperator) vergleichen und das Ergebnis in zwei Sätzen festhalten. Das ersetzt keine Rechtsprüfung.

**Tests:** 0 Leckvoxel, beide Fluide verbunden, kein Einschluss über 0,5 %, kleinster freier Querschnitt je Fluid mindestens so groß wie im Kern × 0,5, Überhang. Negativtest: zu wenige oder zu dicke Wurzeln werden mit klarer Meldung abgelehnt.

### K5 — Organische Hülle, Stützrippen, Flansch
Beantwortet auch die Notiz in `Kommentare.txt`: **Allgemeine äußere Stützrippen gibt es bisher nicht**, nur Rippen in Kanälen und am Koaxialrohr. Gegen Überhänge gibt es `SelfSupportingStructureGenerator`, für tragende Formen die SIMP-Optimierung.

**Neu:** `src/FluidForge/Kernels/PicoGk/SolidPart/OrganicRibShell.cs`, nutzbar für jedes runde Teil.

```csharp
public sealed record OrganicRibShellSpec(float ShellThicknessMm = 1.6f)
{
    public int PrimaryRibCount { get; init; } = 7;
    public float RibHeightMm { get; init; } = 5f;
    public float RibWidthMm { get; init; } = 3f;
    public float TwistDeg { get; init; } = 120f;       // folgt der inneren Verdrehung
    public int BranchLevels { get; init; } = 2;        // Rippen verzweigen sich zu den Enden
    public float CrossLinkDensity { get; init; } = 0.4f;
    public float RootFilletMm { get; init; } = 2.5f;
    public float WindowDepthMm { get; init; } = 0f;    // flache Mulden, nie Durchbrüche
    public int Seed { get; init; } = 1;
}
```

- Hauptrippen laufen als Schraubenlinien, verzweigen sich zu den Enden und gehen weich in Flansch und Hülle über. Übergänge mit `SmoothMin`.
- Die Hülle bleibt dicht: Mulden dürfen die Mindestwand nie unterschreiten.
- **Für FEM getrennt ausgeben:** Hülle + Rippen + Flansche ohne Lamellen (`geometry.shell_fem`). Der Kern ist für ein FEM-Netz zu fein. Ihn wegzulassen macht das Teil rechnerisch weicher und ist damit in der Regel die vorsichtige Annahme.
- Flansch über vorhandenes `MountFlangeSpec.BoltCircle`.

**Tests:** gleiche Startzahl = gleiche Form, kleinste Wanddicke, wasserdicht, keine schwebenden Anfänge, `geometry.shell_fem` lässt sich mit den vorhandenen Prüfungen öffnen, Rippenhöhe 0 = glatte Hülle.

### K6 — Gestapeltes, verdrehtes Simulationsnetz
**Neu:** `Solvers/OpenFoam/Thermal/SweptSectionMesher.cs`, `Cht.MeshingMode = "SweptSection"`. `SnappyHexMesh` und `BlockMeshTopoSet` bleiben unverändert.

1. Der Geometrie-Erzeuger legt `geometry.section.json` ab: Kurve, Radien, Wand, Länge, Verdrehung, Prüfsumme.
2. **2D-Netz:** entlang der Wand geordnete Vierecke, senkrecht zur Wand fein abgestuft. Restflächen (Lamellenspitzen, Stämme) mit Gmsh. Nicht `Mesh.Algorithm = 8` verwenden, das stürzte in Gmsh 4.12.1 ab.
3. **Stapeln** mit Drehung zu Hexaedern und Prismen, axial an beiden Enden feiner. Eigener MSH‑2.2‑Schreiber, danach `gmshToFoam` → `splitMeshRegions -cellZonesOnly` → vorhandene Flächenprüfung (0 verwaiste Flächen).
4. **Randflächen** je Bereich: `hot_inlet`, `hot_outlet`, `cold_inlet`, `cold_outlet`, `outer_walls`, Stirnflächen der Wand. Letztere sind adiabat.
5. **Eintritt:** `flowRateInletVelocity` mit `extrapolateProfile true` als neue Einstellung. Bei gleichmäßiger Geschwindigkeit bekäme jeder Kanal erzwungen dieselbe Luft, und Kurzschlüsse wären zu Beginn versteckt.

**Auflösung für `StandardFine`:** 8 Zellen über den Spalt, 3 über die Wand, axial höchstens 2,5 mm, insgesamt unter 15 Mio. Zellen. Der Prototyp hatte rund 6 Zellen über den Spalt und nur 20 Schichten.

**Tests ohne Löser:** Netzschreiber (Zellzahl, keine negativen Volumina, Volumen gegen Analytik ±0,5 %), Volumen gegen Voxelmodell ±2 %, falsche Prüfsumme wird abgelehnt.
**Integrationstest:** kleines verdrehtes Ringsegment, `checkMesh` aller drei Bereiche in Ordnung, 0 verwaiste Flächen.

### K7 — Laminares CHT-Preset
Bisher gibt es keine laminaren Presets, und ein überschriebenes Turbulenzmodell macht ein Ergebnis zu `Exploration`.

- **Neu:** `Thermal:CHTLaminar:FastAndDirty`, `:Medium`, `:StandardFine` mit `TurbulenceModel = laminar`, `MeshingMode = SweptSection` und Energiebilanz-Gate 2 %. Vorher prüfen, wie Preset-Namen zerlegt werden, und die Namen in Studio und Schema übernehmen.
- **Gültigkeits-Gate:** Re (hydraulisch) über 1.500 warnt, über 2.000 schlägt fehl. Begründung und zweiseitiger Test gehören dazu.
- `StandardFine` erst als getestet bezeichnen, wenn alle Vergleiche bestehen:

| Vergleich | Sollwert | Toleranz |
|---|---|---|
| Ebene Kanäle, Druckverlust | `f·Re = 96` | 2 % |
| Gegenstrom zwischen Platten mit Kunststoffwand | Formel mit Längsleitung in der Wand | 2 Prozentpunkte |
| Verdrehtes Ringrohr bei kleiner Drehung | unverdrehter Fall mit Weglängenkorrektur | 3 % |
| Netzstudie an einer echten Kurve, drei Netze | Änderung der Rückgewinnung zwischen Mittel und Fein | 1 Prozentpunkt |
| Echte Kurve gegen K2 | Abweichung erklären | nur berichten |

### K8 — Stoffwerte und Kennzahlen
- `ThermalMaterials`: Kunststoff `PA12` (passend zu `PA12_SLS` in der FEM-Bibliothek) und `Air_5C`. Wärmeleitfähigkeit und Stoffwerte mit Quelle nachschlagen. Der Prototyp nutzte 0,2 W/(m·K).
- `OpenFoamChtPostProcessor`: `Cht_HeatRecovery` = (T_Zuluft,aus − T_Zuluft,ein) / (T_Abluft,ein − T_Zuluft,ein), dazu `Cht_HeatRecovery_HotSide`, `Cht_NTU` und `Cht_UA_WK`. Gemittelt wird nach Massenstrom.
- `HeatExchangerPartAssembler` meldet `GapWithin15Pct`, `MaxLocalGapRatio`, `RimLeanDeg`, `RootMinFreeAreaMm2`.
- **Tests:** Handrechnung an künstlichen Daten. Vertauschte Ein- und Austritte müssen auffallen.

### K9 — Hochaufgelöste STL-Dateien und Schnittobjekt
**Neu:** `Kernels/PicoGk/SolidPart/HighResExporter.cs` und Befehl `--export-hires <Projekt> --variant <Id> --voxel 0.2`.

- Baut eine **fertige Variante** aus ihren gespeicherten Parametern feiner nach und prüft, dass Volumen und Kurve zur gerechneten Variante passen.
- **Glatte Flächen:** Netzpunkte auf das berechnete Abstandsfeld schieben, damit keine Voxeltreppen im Render sichtbar sind.
- **Vereinfachen:** flache Bereiche ausdünnen, Abweichung höchstens 0,05 mm. Zielgröße je Datei 10–25 Mio. Dreiecke (0,5–1,25 GB). Ohne Vereinfachung wären es bei 0,3 mm rund 1,5 GB und bei 0,2 mm rund 3,5 GB.
- **Speicher:** abschnittsweise schreiben, nie das ganze Netz mehrfach halten. Der Rechner hat 23 GB RAM.
- **Schnittobjekt:** Schnittkörper als Liste (Ebenen, Keil, **schraubenförmiger Keil**, der den Kanälen folgt). Das Ergebnis ist ein geschlossener Körper mit sauberen Schnittflächen.
- **Zusatzdateien für Blender-Materialien,** alle im selben Koordinatensystem: Kern, Hülle, Schnittflächen, warme und kalte Luft.
- Alle Dateien wasserdicht, in mm. Beiliegende `export-manifest.json` nennt Variante, Einheiten, Dreiecke und Prüfsummen.

**Tests:** kleines Teil: wasserdicht, Volumen ±1 %, Abweichung ≤ 0,05 mm, halbierter Würfel ergibt halbes Volumen, Schraubenkeil geschlossen.

### K10 — Abschluss
- `docs/config-reference.md`, `docs/physics-presets.md`, `schemas/`, Kernel-README und Studio-Presetliste nachziehen (`HandbookCoverageTests`, `PresetAndSchemaTests`).
- `.gitignore`: Ausnahme `!src/projects/SealNoseHeatExchanger/`. Große STL-Dateien bleiben unter `results/` und kommen nicht nach GitHub.
- **Generalprobe** mit einer kleinen Beispielgeometrie im Test (Ø 40 × 40 mm): Kurve → Voxel → Gates → Netz → CHT → Kennzahlen → Export. Kein neues Projekt dafür anlegen.
- Laufzeit und Speicher einer Rechnung der Größe 110 × 200 mm mit `Medium` und `StandardFine` messen und in den Brief eintragen. Davon hängt das Optimierungsbudget ab.
- Volle Testläufe, bekannte Fehlschläge vergleichen, Preset-Status ehrlich eintragen.

---

## 5. Reihenfolge

```text
K0 → K1 → K2 → K3 → K4 → K5 ─────────► K9 ─┐
          └──► K6 → K7 ; K8 ───────────────┴─► K10
```

**Bilder nach K4:** Querschnitt, aufgeschnittener Kern und Wurzeln unter `docs/images/` ablegen, damit Leonardo die Form früh sehen kann. Die Arbeit wartet nicht darauf.

**Früher Risikotest:** Vor dem Ausbau von K6 eine einzige grobe 3D-Rechnung mit dem Prototypnetz laufen lassen. Weicht die Rückgewinnung um mehr als 10 Prozentpunkte vom 2D-Wert ab, zuerst die Ursache klären.

## 6. Risiken

| Risiko | Gegenmaßnahme |
|---|---|
| Kurven streuen stark je Startzahl | 8 Startzahlen je Variante, Auswahl mit K2 |
| Kurzschlüsse in Stämmen | Gate K2, Spitzen wachsen in Stämme hinein (K1) |
| Übergänge verteilen ungleich | Druckverlust der Übergänge klein gegenüber dem Kern halten, beim Sieger nachrechnen |
| 3D-Rechnung langsam oder speicherhungrig | in K10 messen, Vorauswahl mit K2, Server nutzen |
| Übergänge sind im gestapelten Netz nicht enthalten | getrennte Rechnung ohne Wärme mit `SnappyHexMesh`, ehrlich getrennt ausweisen |
| STL zu groß für Blender | Vereinfachung und Einzeldateien (K9) |

## 7. Fertig, wenn

- [ ] eine Kurve mit 1,6 mm Spalt alle Gates besteht und sichtbar unregelmäßig ist
- [ ] ein Teil 110 × 200 mm mit 120° Verdrehung samt Übergängen dicht und durchgängig gebaut wird
- [ ] der ganze Kern in 3D gerechnet ist: 0 verwaiste Flächen, Energiebilanz ≤ 2 %
- [ ] `Thermal:CHTLaminar:StandardFine` seine Vergleiche besteht und `Final` liefern kann
- [ ] vollständiges Teil und Schnittobjekt als wasserdichte STL vorliegen und sich in Blender öffnen lassen
- [ ] bestehende Layouts und Tests unverändert sind
