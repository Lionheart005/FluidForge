# Plan: Offener Zweifluid-Kernel — beliebige Formen bauen, prüfen und simulieren

- **Stand:** 2026-12-23, ersetzt die erste Fassung vom 2026-12-23. Jene hatte eine einzelne Formfamilie (gefaltete Wand, gleicher Querschnitt, feste Wurzeln, feste Rippen) festgeschrieben.
- **Branch:** `feat/seal-nose-heat-exchanger`
- **Projekt danach:** [`brief_seal_nose_heat_exchanger.md`](brief_seal_nose_heat_exchanger.md)
- **Herkunft:** [Konzept](konzept_seal_nose_heat_exchanger.md), [Prototyp](prototypes/seal_nose/README.md) (nur noch ein Beispiel unter vielen)

---

## 1. Ziel und Leitlinie

Der Kernel soll **jede** Geometrie verarbeiten können, in der eine Wand zwei Fluide trennt. Er liefert Logik, Werkzeuge und Prüfungen. Er kennt keine Wunschform.

**Vier Regeln für alle Arbeitspakete**
1. **Formen kommen von außen.** Der Kernel nimmt ein beliebiges Feld entgegen. Eigene Formquellen sind austauschbare Beispiele, keine Sonderfälle im Kern.
2. **Harte Gates nur für echte Fehler:** undicht, verstopft, zu dünn, nicht wasserdicht. Ungewohnt oder vermutlich schlecht ist kein Ablehnungsgrund. Das entscheidet die Simulation.
3. **Die Rechenmethode schränkt die Form nicht ein.** Schnelle Sonderwege sind erlaubt, aber nie Voraussetzung.
4. **Nichts Projektspezifisches im Kernel:** keine Namen, Maße, Anschlusslagen oder Armzahlen aus diesem Projekt.

**Prüffrage für jede Schnittstelle:** Könnte man damit auch einen Ölkühler, einen Rekuperator in Quaderform oder etwas nie Gesehenes bauen, ohne den Kernel zu ändern?

## 2. Die Grundidee: ein Feld statt einer Form

Eine Funktion `φ(x, y, z)` ordnet jedem Punkt im Raum eine Zahl zu:

```text
φ > +w/2  → warmes Fluid
φ < −w/2  → kaltes Fluid
dazwischen → Wand der Dicke w
```

Damit liegt **immer** eine Wand zwischen den Fluiden, egal wie wild das Feld ist. Lamellen, Labyrinthe, Bäume, Schwämme, Falten und alles dazwischen sind nur unterschiedliche Felder. Formfindung heißt: das Feld verändern.

```text
Formquelle(n) ─► Operatoren ─► Anschlüsse ─► Voxelteil ─► Gates ─► Simulation
      ▲                                                               │
      └──── Rückkopplung: Feld dort ändern, wo es nicht gut läuft ◄────┘
```

**Heute möglich:** Schichten, Rohr-in-Rohr und drei TPMS-Strukturen, jeweils als feste Auswahl in `DualFluidLayout`. Freie Felder gibt es nur für einzelne Rippen (`PitchField`, `ThicknessField`), nicht für zwei Fluide.

---

## 3. Arbeitspakete

Ein Paket = ein Commit. Es gelten die [verbindlichen Regeln](README.md#binding-rules-for-every-plan-from-phase-51). Bestehende Layouts und ihre Ergebnisse ändern sich nicht.

### Teil A — Pflicht: der offene Kern

#### O1 — Schnittstelle für beliebige Felder
**Ordner:** `src/FluidForge/Kernels/PicoGk/HeatExchanger/`

```csharp
/// Vorzeichen = Fluid, Nulldurchgang = Mitte der Trennwand. Muss kein echtes Abstandsfeld sein.
public interface ITwoFluidField { float Evaluate(Vector3 p); }

public sealed record TwoFluidPort(string Fluid, string Role, Func<Vector3, bool> Region, Vector3 Outward);

public sealed record TwoFluidFieldSpec(
    Func<Vector3, float> DomainSdf, Vector3 BoundsMin, Vector3 BoundsMax,  // beliebiger Bauraum
    ITwoFluidField Field,
    Func<Vector3, float> WallThicknessMm,                                  // darf örtlich variieren
    IReadOnlyList<TwoFluidPort> Ports);                                    // beliebig viele, beliebige Lage
```

- `BuildFromField(spec)` liefert die vorhandene `HeatExchangerGeometry`, damit Gates, Export und Simulation weiterlaufen.
- **Echte Wanddicke:** Feld örtlich durch seine Steigung teilen, danach das Ergebnis im Voxelmodell nachmessen. Ist die Steigung fast null, neu als Abstandsfeld berechnen.
- **Anschlüsse** dürfen auf jeder Fläche des Bauraums liegen, auch schräg oder seitlich. Bisher sind nur achsparallele Stirnflächen möglich.
- Eingeschlossene Reste werden dem Festkörper zugeschlagen. Menge melden, nicht verstecken.

**Tests:** Zufallsfelder (feste Startzahlen) ergeben immer getrennte Fluide. Quader, Zylinder und ein krummer Bauraum funktionieren. Ein vorhandenes TPMS, als Feld übergeben, ergibt dasselbe Volumen wie das alte Layout (±2 %).

#### O2 — Operatoren zum Kombinieren
Jeder Operator nimmt Felder und gibt ein Feld zurück, also beliebig verschachtelbar:

| Operator | Wirkung |
|---|---|
| `Blend` | überblendet Felder, auch ortsabhängig |
| `Warp` | verformt den Raum: drehen, biegen, stauchen, Rauschen, eigene Funktion |
| `Scale` | örtlich feiner oder gröber |
| `Bias` | verschiebt das Gleichgewicht zugunsten eines Fluids |
| `Modulate` | steuert einen Wert durch ein zweites Feld |
| `Symmetry` | optional, nie Standard |

**Tests:** Jeder Operator ist deterministisch. Neutralwerte ändern nichts. Eine dreifach verschachtelte Kette läuft durch O1.

#### O3 — Anschlüsse wachsen aus dem Feld
Keine feste Verteilerform. In der Nähe eines Anschlusses zieht `Bias` das Feld weich zum passenden Fluid. Ob daraus Wurzeln, Trichter, Schlitze oder Schwämme entstehen, ergibt sich aus Feld und Parametern.

- Reichweite, Stärke und Verlauf sind Parameter und dürfen optimiert werden.
- Wer will, übergibt eine eigene Funktion oder ein Netz aus dem Vascular-Kernel als Feld.
- **Hinweis aus dem Prototyp, kein Gate:** Enge Zuläufe können viel schneller durchströmt sein als der Kern. Der Kernel meldet deshalb den engsten freien Querschnitt je Fluid.

#### O4 — Formquellen als Startpunkte
Unabhängige Bausteine hinter `ITwoFluidField`. **Keine Quelle ist Standard oder Empfehlung.**

| Quelle | Entstehung | Wofür sie gut ist |
|---|---|---|
| `NetworkPatternField` | kleines Netz mit gewählten Gewichten rechnet `φ` aus dem Ort (CPPN) | sehr unvorhersehbare Formen, die Parameter steuern das ganze Muster |
| `ControlLatticeField` | frei verschiebbare Stützwerte im Raum | Optimierer formt direkt, ohne Vorbild |
| `PatternFormationField` | Musterbildung aus Zufall (Reaktion und Diffusion, Entmischung) | Labyrinthe, Schwämme, Adern |
| `CompetingTreesField` | zwei Netze wachsen und verdrängen einander, Wand auf halbem Weg | verzweigte Kanäle, nutzt den Vascular-Kernel |
| `FoldedWallField` | Wand wächst und faltet sich | aus dem Prototyp |
| `TpmsField` | vorhandene Strukturen, frei mischbar | bekannte Vergleichsbasis |

- **Pflicht für die Abnahme:** `NetworkPatternField`, `ControlLatticeField`, `TpmsField` und mindestens eine wachsende Quelle. Der Rest folgt nach Aufwand.
- Jede Quelle meldet Parameter und sinnvolle Grenzen selbst (`DescribeParameters`), damit Projekte sie ohne Sonderwissen einbinden.
- Ein Projekt kann eigene Quellen schreiben, ohne den Kernel anzufassen. Ein Test beweist das mit einer Quelle, die nur im Testprojekt existiert.
- Zufall nur über Startzahlen. Gleiche Eingabe ergibt dieselbe Form.

#### O5 — Prüfen und beschreiben

| Hart, führt zum Abbruch | Nur Messwert |
|---|---|
| Leck zwischen den Fluiden | Verteilung der Kanalbreiten |
| Ein- und Austritt nicht verbunden | engster Querschnitt je Fluid |
| Mindestwand und Mindestspalt des Projekts verletzt | Oberfläche je Volumen |
| Netz nicht wasserdicht | Krümmung, Umwegfaktor, Zahl der Verzweigungen |
| zu viel eingeschlossenes Volumen | Überhang, falls das Projekt keine Grenze setzt |

Die Messwerte dienen außerdem als **Formbeschreibung**: Damit erkennt O9, ob zwei Varianten wirklich verschieden sind.

**Tests:** jedes harte Gate zweiseitig. Eine sehr ungleichmäßige, aber dichte Form muss bestehen.

#### O6 — Schnelle Vorauswahl für jede Form
`TwoFluidScreeningSolver` rechnet auf einem groben 3D-Gitter: Durchfluss aus der örtlichen Kanalbreite, dazu Wärmeaustausch zwischen den Fluiden. Er setzt weder gleichen Querschnitt noch Gegenstrom voraus.

- Ziel unter einer Minute je Variante. Nur zum **Sortieren**, Ergebnis immer `Exploration`.
- **Darf erst aussortieren, wenn er sich bewährt hat:** mindestens 8 deutlich verschiedene Formen gegen die 3D-Simulation. Rangkorrelation mindestens 0,7, sonst nur als Zusatzinfo nutzen.
- Immer einige schlecht bewertete, aber neuartige Formen trotzdem genau rechnen. So fällt auf, wenn die Vorauswahl eine Formart zu Unrecht benachteiligt.

#### O7 — Simulation beliebiger Formen
1. **Allgemeiner Weg:** `SnappyHexMesh` mit den drei Bereichen aus O1. Er ist der Maßstab und muss für jede Form funktionieren.
2. **Laminares Preset** `Thermal:CHTLaminar:*`, weil bisher nur turbulente existieren und ein Überschreiben jedes Ergebnis zu `Exploration` macht. Steigt Re örtlich über 2.000, wird das Ergebnis `Exploration`. Die Form wird nicht abgelehnt.
3. **Abkürzung für einen Sonderfall:** Bleibt ein Querschnitt über die Länge gleich oder dreht er sich nur, darf ein gestapeltes Netz genutzt werden. Der Prototyp zeigt, dass das vernetzbar ist (4,5 Mio. Zellen). FluidForge erkennt den Fall selbst. Formen ohne diese Eigenschaft bekommen dadurch keinen Nachteil.

**Offenes Problem, zuerst klären:** Ein Bauraum von Ø 110 × 290 mm braucht bei 0,4 mm Zellgröße rund 43 Mio. Zellen, bei 0,25 mm rund 176 Mio. Die Standardgrenze liegt bei 15 Mio. Deshalb **vor** O4 ein Risikotest mit zwei sehr verschiedenen Formen in kleinem Maßstab: nötige Zellen über den Spalt, Speicher, Laufzeit. Danach entscheiden:
- Grenze auf dem Server anheben
- in der Suche gröber rechnen und nur Finalisten fein
- einen repräsentativen Ausschnitt rechnen, wo die Form es zulässt

Bevorzugt eine dieser Lösungen bestimmte Formen, gehört das in den Bericht.

**Vergleiche für das Preset:** ebene Kanäle (`f·Re = 96`, 2 %), Gegenstrom zwischen Platten mit Wandwiderstand (2 Prozentpunkte), Netzstudie an einer freien Form (1 Prozentpunkt zwischen Mittel und Fein), Abkürzung gegen allgemeinen Weg (2 Prozentpunkte).

#### O8 — Rückkopplung: die Form passt sich selbst an
`FieldFeedback` nimmt ein Feld und örtliche Messwerte, etwa Geschwindigkeit oder Wärmestrom, und verändert das Feld schrittweise: enger, wo Luft ungenutzt durchrauscht, weiter, wo es klemmt.

- Die Regel ist austauschbar. Der Kernel liefert die Schleife und zwei einfache Regeln.
- Eingabe aus O6 oder aus einer 3D-Simulation.
- Abbruch, wenn sich nichts mehr verbessert. Jeder Schritt wird gespeichert.

**Test:** Ein absichtlich zu breiter Kanal wird über mehrere Schritte enger, und der vorhergesagte Kurzschluss sinkt.

#### O9 — Mehrere Formfamilien im Wettbewerb
`GeneratorName` je Optimierungsschritt gibt es schon. Es fehlen drei problemunabhängige Ergänzungen im Workflow:
- **Eigene Parameter je Schritt** (`ParameterBounds`, `BaseParameters`), weil jede Familie andere hat. Bisher gilt ein Satz pro Projekt.
- **`Select` mit mehreren Eingängen** (`InputSteps`), um Familien gemeinsam zu vergleichen.
- **Auswahl `DiverseTopK`:** die besten Varianten, die sich nach O5 zugleich deutlich unterscheiden. Sonst besteht die Auswahl aus fünf fast gleichen Teilen.

**Tests:** Auswahl deterministisch, Herkunft bleibt nachvollziehbar, alte Workflows liefern dasselbe Ergebnis. Schemas und `docs/config-reference.md` nachziehen.

### Teil B — Pflicht: was jedes Projekt braucht

#### O10 — Verstärkung der Außenhülle
Beantwortet auch die Notiz in `Kommentare.txt`: Allgemeine äußere Stützrippen gibt es bisher nicht.

- `SurfaceReinforcement` macht aus einer **beliebigen Quelle** weiche Verstärkungen auf einer Hülle: Kurven, ein Netz, ein Dickenfeld oder das Ergebnis der vorhandenen SIMP-Optimierung.
- Zahl, Richtung und Muster legt das Projekt oder die Optimierung fest, nicht der Kernel. So können Rippen aus den Lastwegen entstehen.
- `geometry.shell_fem` ohne innere Wände ausgeben, weil der Kern für ein FEM-Netz zu fein ist.

**Tests:** gleiche Eingabe = gleiche Form, Mindestwand, wasserdicht, Quelle leer = glatte Hülle.

#### O11 — Stoffwerte und Kennzahlen
- Kunststoff `PA12` und Luft bei etwa 5 °C mit Quellen in `ThermalMaterials`.
- `Cht_HeatRecovery` = (T_Zuluft,aus − T_Zuluft,ein) / (T_Abluft,ein − T_Zuluft,ein), nach Massenstrom gemittelt, unabhängig von der Strömungsführung.
- Druckverlust je Fluid zwischen Ein- und Austritt.

#### O12 — Hochaufgelöste STL und Schnittobjekte
Befehl `--export-hires <Projekt> --variant <Id> --voxel 0.2`:
- baut eine gerechnete Variante aus gespeicherten Parametern feiner nach und vergleicht das Volumen
- schiebt Netzpunkte auf die berechnete Fläche, damit keine Voxeltreppen sichtbar sind
- vereinfacht flache Bereiche, Abweichung höchstens 0,05 mm, Richtwert 10–25 Mio. Dreiecke
- arbeitet abschnittsweise, der Rechner hat 23 GB RAM
- schneidet mit **beliebigen** Schnittkörpern (als Feld übergeben) und schließt die Schnittflächen
- gibt Einzelteile im selben Koordinatensystem aus: Kern, Hülle, Schnittflächen, beide Luftvolumen

**Tests:** wasserdicht, Volumen ±1 %, Abweichung, halbierter Würfel.

#### O13 — Abschluss
- **Offenheitsprobe:** vier sehr verschiedene Teile laufen ohne Kernel-Änderung durch dieselbe Kette, mindestens eines nicht rund, eines mit seitlichen Anschlüssen und eines mit einer Quelle, die nur im Test existiert.
- Laufzeit und Speicher je Stufe messen und in den Brief eintragen.
- Doku, Schemas, Studio-Presetliste, `.gitignore`-Ausnahme für das Projekt. Volle Testläufe.

---

## 4. Reihenfolge

```text
O1 → O2 → O5 → Risikotest O7 → O3, O4 → O6 → O7 → O8 → O9 → O13
                                 O10, O11, O12 unabhängig ───┘
```

## 5. Was aus dem Prototyp bleibt

| Erkenntnis | Umgang |
|---|---|
| Breite Nebenwege können die Leistung stark senken | Messwert und Rückkopplung (O5, O8), **kein** Verbot |
| Schmale Zuläufe werden sehr schnell durchströmt | Messwert (O3), keine vorgeschriebene Wurzelform |
| Gestapeltes Netz funktioniert | Abkürzung für passende Formen (O7) |
| Startzahl hat großen Einfluss | mehrere Startzahlen je Variante |
| Gefaltete Wand sieht gut aus | eine Quelle unter mehreren, ohne Vorrang |

## 6. Risiken

| Risiko | Gegenmaßnahme |
|---|---|
| Freie Formen sind oft verstopft oder unbrauchbar | günstige Gates zuerst, Reparatur kleiner Reste, viele billige Versuche |
| Zu viele Parameter für den Optimierer | wenige Regler je Familie, Feinschliff über die Rückkopplung |
| 3D-Simulation zu teuer | Risikotest früh, Stufen von grob nach fein |
| Vorauswahl bevorzugt bekannte Formen | Rangprüfung, immer auch Außenseiter rechnen |
| Plan ist groß | Teil A zuerst, zusätzliche Quellen später |

**Bewusst nicht enthalten:** eine mathematische Topologieoptimierung für zwei Fluide mit Wärme (adjungierte Verfahren). Sie wäre der freieste Weg, braucht aber einen Löser, den FluidForge nicht hat. Siehe `LONG_TERM_OUTLOOK.md`.

## 7. Fertig, wenn

- [ ] ein Projekt eine neue Formquelle ohne Kernel-Änderung einbinden kann
- [ ] die Offenheitsprobe (O13) mit vier verschiedenen Teilen besteht
- [ ] kein Gate eine dichte, durchströmbare Form nur wegen ihres Aussehens ablehnt
- [ ] eine beliebige Form in 3D mit Energiebilanz ≤ 2 % gerechnet ist
- [ ] mehrere Familien in einem Workflow gegeneinander antreten
- [ ] im Kernel keine Maße, Namen oder Formen dieses Projekts stehen
- [ ] bestehende Layouts und Tests unverändert sind
