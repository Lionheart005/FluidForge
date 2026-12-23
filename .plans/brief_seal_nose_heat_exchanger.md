# Projektauftrag: `SealNoseHeatExchanger`

Dieses Dokument ist die verbindliche Anforderung für den Agenten, der das Projekt baut. Es ergänzt `AGENT_BRIEF.md` und `docs/agent-playbook.md`. Pfade gelten ab dem Repo-Ordner.

**Voraussetzung:** Der Kernel-Plan `.plans/plan_folded_lamella_kernel.md` ist umgesetzt. Prüfe das zuerst (Abschnitt 5, Schritt 1). Fehlt etwas, baue es nicht im Projekt nach, sondern schreibe einen `Question`-Eintrag ins Logbuch.

---

## 1. Auftrag in Kürze

Baue einen runden Luft-Luft-Wärmetauscher für die Kabine einer Polarstation. Warme Abluft wärmt kalte Zuluft vor, getrennt durch **eine einzige, organisch gefaltete Wand**. Vorbild sind die verzweigten Nasenlamellen arktischer Robben.

**Das Ergebnis soll zeigen: So etwas ist möglich und denkbar.** Leonardo rendert das Teil am Ende selbst in Blender. Dafür braucht es:

1. das **vollständige Siegerteil** als hochaufgelöste STL
2. ein **klug gewähltes Schnittobjekt** desselben Teils als hochaufgelöste STL
3. eine **kurze Projektbeschreibung**, deutlich knapper als bei `TwoTierRing`

Es gibt keine Frist. Ein Druck ist nicht geplant, das Teil soll aber herstellbar wirken.

## 2. Feste Vorgaben

| Größe | Wert |
|---|---|
| Kern | Außendurchmesser 110 mm, Länge 200 mm |
| Übergänge | je 45 mm an beiden Enden, Gesamtlänge damit etwa 290 mm plus Flansch |
| Trennwand | 0,8 mm |
| Außenhülle | 1,6 mm, dazu Rippen |
| Luftmenge | 15 m³/h je Richtung, beide gleichzeitig, Gegenstrom |
| Temperaturen (Auslegung) | Abluft 20 °C, Zuluft −5 °C (elektrisch vorgewärmt) |
| Zweiter Betriebspunkt, nur Sieger | Abluft 20 °C, Außenluft 7 °C |
| Material | Kunststoff PA12 |
| Anschlüsse | warm: rund Ø 50 mm in der Mitte. Kalt: Ring außen. An beiden Enden gleich. |
| Strömung | laminar im Kern, trockene Luft |

**Zum zweiten Betriebspunkt:** 7 °C / 20 °C geht auf die Ausgabe 2014 der EN 13141-8 zurück. Vor dem Zitieren die Ausgabe 2022, Abschnitt 7.3.3, prüfen. Ohne Prüfung nicht „nach Norm“ schreiben.

**Nicht enthalten:** Bronchien-Verteiler, Eis und Feuchte, Lüfter, gedrucktes Teil. Unter −5 °C kann Feuchte in der Abluft gefrieren. Das ist als Grenze zu nennen.

## 3. Gestaltung

### 3.1 Innen: der gefaltete Kern
- Die Wand soll **gewachsen** aussehen: jeder Arm anders, weiche Bögen, runde Spitzen. Keine Spiegelung, keine sichtbaren Wiederholungen. Vorlage: `docs/images/seal_nose_section_prototype.jpg`.
- Verdrehung kräftig. Bei technisch gleichwertigen Varianten gewinnt die **stärkere** Verdrehung.
- Schönheit kommt nicht vor Gleichmäßigkeit: Schon etwas zu breite Kanäle halbieren die Leistung.

### 3.2 Enden: Wurzeln
- Die warmen Lamellen laufen in rund 60 schlanke Wurzeln zusammen, die in eine Kuppel münden. Dazwischen strömt die kalte Luft zum Ring.
- Dieser Bereich ist im Schnittbild der zweite Blickfang. Weiche Übergänge, unterschiedlich starke Wurzeln, keine geraden Zylinder von der Stange.

### 3.3 Außen: Hülle mit Stützrippen
- Organisch, futuristisch, aber plausibel. Leitbild: Sehnen oder Blattadern, die der inneren Verdrehung folgen.
- 5–9 Hauptrippen laufen schraubenförmig von Flansch zu Flansch, verzweigen sich zu den Enden und gehen weich in Anschluss und Flansch über. Wenige Querverbindungen, dazwischen flache Mulden.
- Jede Rippe braucht einen Zweck: Steifigkeit, Lastweg zum Flansch oder Schutz der Anschlüsse. Keine aufgesetzte Zierde.
- Die Hülle bleibt geschlossen. Keine Fenster, keine Löcher.
- Ein Flansch mit 6 Schrauben M4 am warmen Ende, damit das Teil in einer Wanddurchführung sitzen kann.

### 3.4 Was nicht passieren darf
- glattes Rohr mit sichtbarem Muster nur an der Stirnfläche
- regelmäßiges Zahnrad- oder Schneeflockenmuster
- Voxeltreppen, dünne Splitter, frei schwebende Teile
- Kopie eines bekannten Bauteils, etwa von LEAP 71, oder spiralförmig gewickelte Platten (aktives GE-Patent US10830141B2)

## 4. Technische Umsetzung

### 4.1 Dateien
Nur in `src/projects/SealNoseHeatExchanger/`:

| Datei | Inhalt |
|---|---|
| `SealNoseHeatExchangerProject.cs` | Registrierung |
| `SealNoseHeatExchangerGeometryGenerator.cs` | setzt Kernel-Bausteine zusammen, **keine eigene Geometrie-Mathematik** |
| `project.json` | Parameter, Ziele, Grenzen als Daten |
| `simulation.json` | Preset und Laufeinstellungen |
| `solvers/openfoam.json` | drei Bereiche: `fluid_hot`, `fluid_cold`, `solid` |
| `solvers/fem.json` | Lastfall der Hülle |
| `workflow.json` | Ablauf nach 4.5 |
| `README.md`, `design_summary.md` | siehe Abschnitt 7 |

Bausteine: `FoldedSeparator` → `DualFluidLayout.FoldedLamellae` → `RootManifoldSpec` → `OrganicRibShell` → `HeatExchangerPartAssembler`.

### 4.2 Parameter

| Name | Einheit | Start | Min | Max | Wirkung |
|---|---|---|---|---|---|
| `GapMm` | mm | 1,6 | 1,4 | 2,0 | Enger: mehr Rückgewinnung, mehr Druckverlust. Stärkster Einfluss. |
| `TwistDeg` | Grad | 120 | 0 | 170 | Längerer Weg, lebendigere Form. Über 170° wird der Überhang zu steil. |
| `ArmCount` | – | 6 | 5 | 9 | Zahl der Hauptarme, im Erzeuger runden |
| `FingerSlope` | – | 0,4 | 0,1 | 0,6 | Schräge der Seitenlamellen |

Fest in `OptimizationTargets`: `WallMm = 0.8`, `Irregularity = 0.4`, `SeedCandidates = 8`, Außenmaße, Wurzel- und Rippenwerte.

**Startzahl:** Der Kernel probiert je Variante 8 Startzahlen und nimmt die beste laut Querschnittslöser. Die gewählte Zahl kommt als Kennzahl in die Ergebnisse, sonst ist das Teil nicht wiederholbar.

### 4.3 Ziele und Grenzen
In `project.json` als Daten eintragen:

| Art | Name | Kennzahl | Wert |
|---|---|---|---|
| Ziel | `HeatRecovery` | `Cht_HeatRecovery` | maximieren, Gewicht 1 |
| Ziel | `PressureDrop` | `PressureDrop` | minimieren, Gewicht 1 |
| Grenze | `MinRecovery` | `Cht_HeatRecovery` | ≥ 0,65 |
| Grenze | `MaxPressureDropPa` | `PressureDrop` | ≤ 30 Pa, nur Kern |
| Grenze | `HotColdLeakVoxels` | gleich | ≤ 0 |
| Grenze | `OrphanInterfaceFaces` | `Cht_OrphanInterfaceFaces` | ≤ 0 |
| Grenze | `EnergyBalanceErrorPct` | `Cht_EnergyBalanceErrorPct` | ≤ 2 % |
| Grenze | `GapUniformity` | `GapWithin15Pct` | ≥ 0,75 |

**Zielwert für den Sieger:** mindestens 70 % Rückgewinnung. Der 2D-Prototyp schaffte 71 % bei 23 Pa (Spalt 1,6 mm, 120°). Das ist noch keine 3D-Rechnung. Werden 70 % verfehlt, ehrlich berichten und **nicht** Grenzen lockern, Luftmenge senken oder Netz vergröbern.

### 4.4 Simulation
- Preset `Thermal:CHTLaminar:StandardFine`. `FastAndDirty` und `Medium` nur zum Ausprobieren.
- Gerechnet wird der **ganze Kern** mit echter Verdrehung im gestapelten Netz.
- **Die Übergänge fehlen in dieser Rechnung.** Ihr Druckverlust wird nur beim Sieger getrennt gerechnet, ohne Wärme, und getrennt angegeben. Der Anschluss liegt mit Re ≈ 7.600 im turbulenten Bereich. Das Ergebnis heißt daher `Exploration`. Richtwert für Kern plus beide Enden: höchstens 45 Pa.
- Kein Gate lockern, kein Preset überschreiben.

### 4.5 Ablauf (`workflow.json`)

| Schritt | Art | Inhalt |
|---|---|---|
| 1 `screen` | im Erzeuger | Querschnittslöser wählt je Variante die Startzahl |
| 2 `cht_opt` | `Optimize` | Bayes mit zwei Zielen, zuerst Startwerte als Vergleich |
| 3 `pick` | `Select` | `ParetoSpread`, 3 Kandidaten |
| 4 `verify` | `Evaluate` | feineres Netz und zweiter Betriebspunkt |
| 5 `shell_fem` | `Evaluate` | FEM der Hülle für 3 Rippenvarianten am Sieger |

Falls ein Schritt so nicht als Workflow geht, einzeln ausführen und im Logbuch begründen.

**Budget:** höchstens 40 Varianten in `cht_opt`. Vorher Laufzeit und Speicher aus dem Kernel-Plan (K10) nehmen und die Gesamtdauer im Logbuch schätzen. Serverläufe startet Leonardo im Studio, nicht der Agent.

### 4.6 FEM der Hülle
Der Innendruck ist mit einigen zehn Pascal vernachlässigbar. Maßgeblich ist grobes Anfassen beim Einbau. Dafür gibt es keine Norm, die Lasten sind **Annahmen** und so zu benennen:

- Flansch-Schraubenlöcher fest
- 100 N quer am freien Anschluss und 200 N längs, getrennt gerechnet
- Eigengewicht des ganzen Teils
- Material `PA12_SLS`, Preset `Fem:StaticLinear:StandardFine`
- Geometrie `geometry.shell_fem`, also ohne Lamellen (vorsichtige Annahme)

Vergleiche **glatte Hülle, Startrippen, kräftige Rippen**. Gesucht ist die leichteste Variante mit Sicherheit ≥ 2 gegen die Festigkeit und höchstens 1 mm Verformung. Ist schon die glatte Hülle stark genug, das ehrlich schreiben: Dann sind die Rippen für Steifigkeit und Optik da, nicht für die Festigkeit.

## 5. Vorgehen Schritt für Schritt

1. **Lesen und prüfen:** Playbook, Kernel-Plan, Konzept `.plans/konzept_seal_nose_heat_exchanger.md`, vor allem Abschnitt 0. Prüfen, ob alle Kernel-Bausteine und das Preset vorhanden sind.
2. **Gerüst:** Vorlage `Internal3D`, falls der Ordner fehlt. Parameter, Ziele, Grenzen eintragen, `--check` grün.
3. **Querschnitte:** Startwerte plus die vier Eckfälle von `GapMm` und `TwistDeg` erzeugen. Form gegen Abschnitt 3 prüfen.
4. **Ganzes Teil:** Kern, Wurzeln und Hülle zusammensetzen. `--smoke-test --render`. Bilder von außen, Querschnitt, Längsschnitt und Wurzeln in `logbook/media/` ablegen und eintragen. Weiterarbeiten, nicht auf Antwort warten.
5. **Eine Rechnung:** Startwerte mit `Medium`, dann `StandardFine`. Energiebilanz, Netz und Abweichung zum 2D-Wert prüfen. Über 10 Prozentpunkte Abweichung zuerst klären.
6. **Optimierung vorbereiten:** `--explain-workflow`, Dauer schätzen, Logbuch aktualisieren, Startbefehl nennen.
7. **Auswerten:** Pareto-Kurve, 3 Kandidaten, Nachrechnung. **Siegerwahl:** Rückgewinnung mindestens 70 %, davon die beste Abwägung zum Druckverlust. Liegen Kandidaten innerhalb der Rechenunsicherheit, gewinnt die stärkere Verdrehung und danach die schönere Form. Begründung in zwei Sätzen.
8. **Hülle:** FEM-Vergleich, Rippen festlegen.
9. **STL-Dateien** nach Abschnitt 6.
10. **Beschreibung** nach Abschnitt 7, Checkliste in Abschnitt 8.

## 6. STL-Dateien für Blender

Ablage: `results/SealNoseHeatExchanger/final/`. Die Dateien sind zu groß für GitHub und werden nicht eingecheckt.

| Datei | Inhalt | Pflicht |
|---|---|---|
| `seal_nose_full.stl` | vollständiges Siegerteil | ja |
| `seal_nose_cut.stl` | Schnittobjekt, geschlossener Körper | ja |
| `parts/core.stl`, `parts/shell.stl` | Kern und Hülle getrennt, für zwei Materialien | ja |
| `parts/cut_core.stl`, `parts/cut_shell.stl` | dasselbe geschnitten | ja |
| `parts/cut_faces.stl` | nur die Schnittflächen, für eine eigene Farbe | wenn möglich |
| `parts/air_warm.stl`, `parts/air_cold.stl` | Luftvolumen, für farbige Darstellung | wenn möglich |
| `export-manifest.json` | Variante, Startzahl, Parameter, Maße, Prüfsummen | ja |

**Qualität**
- Mit `--export-hires` aus der gerechneten Siegervariante, nicht aus neuen Parametern.
- Auflösung 0,2 mm, bei Speichermangel 0,25 mm. Netzpunkte liegen auf der berechneten Fläche, keine Treppen.
- 10–25 Mio. Dreiecke je Hauptdatei, Abweichung höchstens 0,05 mm.
- Millimeter, gemeinsamer Nullpunkt, Achse +Z, wasserdicht, Flächen zeigen nach außen.
- Jede Datei testweise öffnen und aus vier Richtungen ansehen. Ist Blender nicht installiert, die vorhandene Bilderzeugung nutzen und das vermerken.

### Der Schnitt
Ein gutes Schnittobjekt zeigt in **einem** Blick: gewachsenen Querschnitt, durchlaufende verdrehte Lamellen, Wurzeln mit Kuppel und unversehrte Rippen außen.

**Ausgangsvorschlag:** gestufter Schnitt.
1. Oben am warmen Ende einen Keil von etwa 120° herausnehmen, bis auf etwa 55 % der Höhe. Seine Seitenflächen folgen der **Verdrehung**, damit die Lamellen als lange Bänder sichtbar bleiben und nicht zerhackt werden.
2. Den Boden des Keils waagerecht lassen. Dort sieht man den Querschnitt.
3. Eine Seitenfläche so drehen, dass sie durch die Mitte mehrerer Wurzeln und den Anschluss geht.
4. Mindestens 60 % der Außenhülle bleiben stehen.

Erzeuge **4 Schnittvarianten** in grober Auflösung mit Bild aus demselben Blickwinkel. Wähle eine, begründe kurz und exportiere nur diese fein. Die anderen Bilder bleiben im Logbuch, damit Leonardo umentscheiden kann.

**Hinweis für Leonardo in die Übergabe:** in Blender beim Import Skalierung 0,001 (mm → m), danach doppelte Punkte verschmelzen und glatt schattieren.

## 7. Texte

**`README.md`:** höchstens eine Bildschirmseite, auf Englisch wie die übrigen Projekte. Inhalt: Idee in zwei Sätzen, ein Bildplatzhalter `docs/images/seal_nose_render.jpg` (kommt von Leonardo), Tabelle mit 5–6 Kennzahlen, drei Sätze zum Ablauf, Grenzen, ein Befehl zum Nachrechnen.

**`design_summary.md`:** nach Vorlage, knapp.

**Erlaubt:** „inspired by the nasal turbinates of Arctic seals“, „simulated“, „a plausible design study“.
**Nicht erlaubt:** „funktioniert wie eine Robbennase“ (die Robbe atmet abwechselnd, hier strömt es dauerhaft), „getestet“ oder „validiert“ ohne Messung, „nach EN 13141“, „patentfrei“, „besser als handelsübliche Geräte“.

**Fairer Vergleich in einem Satz:** gleichmäßige Platten mit gleichem Spalt schaffen rechnerisch etwa 79 %, die organische Form also etwas weniger. Ihr Vorteil ist, dass sie das runde Rohr ganz ausfüllt. Den Wert mit der endgültigen Spaltbreite neu berechnen.

Quelle für das Vorbild: <https://pmc.ncbi.nlm.nih.gov/articles/PMC10754691/>

## 8. Abnahme

- [ ] Änderungen nur in `src/projects/SealNoseHeatExchanger/`
- [ ] `--check`, `--explain-workflow`, `--smoke-test --render` erfolgreich
- [ ] Sieger mit `ResultGrade = Final`, 0 Leckvoxel, 0 verwaiste Flächen, Energiebilanz ≤ 2 %
- [ ] Rückgewinnung ≥ 70 % oder ehrliche Begründung
- [ ] Druckverlust für Kern und Übergänge getrennt angegeben
- [ ] FEM der Hülle gerechnet, Lasten als Annahme benannt
- [ ] beide Haupt-STL wasserdicht, geöffnet und angesehen
- [ ] Schnitt zeigt Querschnitt, Lamellenbänder, Wurzeln und Rippen
- [ ] README höchstens eine Bildschirmseite, Aussagen nach Abschnitt 7
- [ ] `logbook/status.md` aktuell, alle offenen Punkte genannt

---

## Anhang: Eingaben im Studio (für Leonardo)

1. **New project:** Name `SealNoseHeatExchanger`, Intent `InternalCfd`.
2. Felder ausfüllen, dann **Save brief**.
3. Unter *Attachments* diese Datei hochladen, dazu `docs/images/seal_nose_section_prototype.jpg` und `docs/images/seal_nose_concept.jpg`. Bei dieser Datei **binding** ankreuzen, bei den Bildern nicht.
4. **Save brief**, **Sign off**, dann **Copy initial build prompt**.

| Feld | Eingabe |
|---|---|
| Problem statement | Runder Luft-Luft-Gegenstrom-Wärmetauscher für die Kabine einer Polarstation. Eine organisch gefaltete, verdrehte Wand trennt warme Abluft und kalte Zuluft. Ziel: hohe Wärmerückgewinnung bei kleinem Druckverlust und ein beeindruckendes, plausibles Teil für ein Blender-Render. Verbindliche Details im angehängten Projektauftrag. |
| Interfaces | Warm: Ø 50 mm mittig. Kalt: Ring außen. Beide Enden gleich. Flansch 6 × M4 am warmen Ende. |
| Keep-outs | Kern Ø 110 × 200 mm. Keine Öffnungen in der Außenhülle. |
| Manufacturing method | SLS PA12, nur digital. Mindestwand 0,8 mm, Überhang höchstens 45°. |
| Workflow intent | `InternalCfd` |
| Simulation | `Thermal:CHTLaminar:StandardFine` (erscheint erst nach Umsetzung des Kernel-Plans) |
| FEM / Material / Optimizer | `Fem:StaticLinear:StandardFine` / `PA12_SLS` / `Bayes` |
| Objectives | `HeatRecovery` Maximize 1 · `PressureDrop` Minimize 1, Einheit Pa |
| Constraints | `MinRecovery` ≥ 0,65 · `MaxPressureDropPa` ≤ 30 · `HotColdLeakVoxels` ≤ 0 · `OrphanInterfaceFaces` ≤ 0 · `EnergyBalanceErrorPct` ≤ 2 · `GapUniformity` ≥ 0,75 |
| Budget | 8 Iterationen × 5 Varianten |
| Baseline | Nominal parameter set, kleinste bedeutsame Verbesserung 3 % |
| Change policy | Autonomous |
