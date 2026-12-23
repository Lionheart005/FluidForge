# Projektauftrag: `SealNoseHeatExchanger`

Dieses Dokument ist die verbindliche Anforderung für den Agenten, der das Projekt baut. Es ergänzt `AGENT_BRIEF.md` und `docs/agent-playbook.md`. Pfade gelten ab dem Repo-Ordner.

**Voraussetzung:** Der Kernel-Plan `.plans/plan_open_two_fluid_kernel.md` ist umgesetzt.

---

## 1. Worum es geht

Gesucht ist ein Luft-Luft-Wärmetauscher für die Kabine einer Polarstation. Warme Abluft wärmt kalte Zuluft vor, ohne dass sich beide mischen.

**Wie das Teil aussieht, steht nicht fest. Das herauszufinden ist die Aufgabe.** FluidForge soll neue, komplexe und gern verrückte Formen selbst finden. Du baust den Rahmen dafür: einen weiten Suchraum, faire Regeln und eine ehrliche Prüfung.

Der Name „SealNose“ ist nur die Herkunft der Idee. Robben haben fein verzweigte Lamellen in der Nase, die viel Oberfläche auf wenig Raum bringen. **Das Ergebnis muss nicht danach aussehen** und darf damit am Ende gar nichts mehr zu tun haben.

**Aussage des Projekts:** So etwas ist möglich und denkbar.

## 2. Was feststeht

Nur diese Punkte sind gesetzt. Alles andere ist frei.

| Vorgabe | Wert |
|---|---|
| Funktion | zwei Luftströme gleichzeitig, dauerhaft, vollständig getrennt |
| Luftmenge | 15 m³/h je Richtung |
| Temperaturen | Abluft 20 °C, Zuluft −5 °C (vorgewärmt), trockene Luft |
| Bauraum | wärmetauschender Teil innerhalb Ø 110 × 200 mm. Anschlüsse dürfen je Ende bis 45 mm überstehen, Verstärkungen und Flansch außen dazukommen. |
| Anschlüsse | vier, klar getrennt, an übliche Schläuche oder Rohre anschließbar |
| Material | Kunststoff PA12 |
| Mindestmaße | Wand 0,8 mm, Kanal 1,0 mm |
| Bauteil | ein zusammenhängender Körper, nach außen dicht, plausibel herstellbar |
| Außenwirkung | organisch, mit Verstärkungen, futuristisch, aber glaubwürdig |

Ein Druck ist nicht geplant. Überhänge werden gemessen und genannt, führen aber nicht zum Ausschluss. Eis und Feuchte sind nicht Teil der Rechnung und als Grenze zu nennen.

## 3. Was ausdrücklich offen ist

- Aufbau innen: Lamellen, Labyrinthe, Bäume, Schwämme, Falten, Bänder, Mischungen oder etwas ohne Namen
- Strömungsführung: Gegenstrom, Kreuzstrom, gewunden, geteilt und wieder vereint
- Lage und Form der Anschlüsse
- ob warme oder kalte Luft innen, außen oder überall liegt
- Symmetrie, Verdrehung, Wiederholung oder gar nichts davon
- ob sich die Struktur über die Länge verändert
- Wanddicke und Kanalweite, auch örtlich verschieden
- Form der Hülle innerhalb des Bauraums
- Muster, Zahl und Richtung der Verstärkungen

**Nicht vorwegnehmen:** Schreibe keine Zielform in den Code. Feste Zahlen wie „7 Arme“ oder „60 Röhrchen“ sind nur als Startwert oder Suchgrenze erlaubt, nicht als Vorgabe.

**Selbsttest vor jedem großen Lauf:** Kannst du aus dem Code schon genau sagen, wie der Sieger aussieht? Dann ist der Suchraum zu eng.

## 4. So soll gesucht werden

### Phase 1 — Breit erkunden
- Mindestens **fünf Formfamilien** mit deutlich verschiedenen Entstehungsregeln.
- Davon mindestens **zwei eigene**, die du für dieses Projekt entwickelst. Sie gehören als neue Formquelle in den Projektordner. Trau dich hier etwas.
- Familien dürfen gemischt und verschachtelt werden, auch unterschiedlich an verschiedenen Stellen.
- Keine Familie bekommt Vorrang, auch nicht die gefaltete Wand aus dem Prototyp.
- Viele billige Versuche mit der schnellen Vorauswahl, Richtwert 200–400 Varianten. Ist sie laut Kernel-Plan (O6) nicht zuverlässig genug, weniger Varianten direkt grob simulieren.

### Phase 2 — Vielfalt behalten
- Mit `DiverseTopK` 6–10 Kandidaten wählen, die gut **und** verschieden sind.
- Zusätzlich 2 **Außenseiter**: ungewöhnliche Formen, die in der Vorauswahl nicht vorn lagen.
- Alle in 3D rechnen. So zeigt sich, ob die Vorauswahl richtig sortiert.

### Phase 3 — Vertiefen
- Die besten 2–3 Familien weiter optimieren, mit Rückkopplung aus der Strömung (`FieldFeedback`).
- Suchgrenzen erweitern, wenn gute Varianten am Rand liegen.
- Zwei gute Familien zu kreuzen ist ausdrücklich erwünscht.

### Phase 4 — Sieger bestimmen
1. Nur Varianten, die mit `StandardFine` alle Prüfungen bestehen.
2. Davon die Pareto-Kurve aus Rückgewinnung und Druckverlust.
3. Unter technisch **gleichwertigen** Varianten gewinnt die eigenständigere und visuell stärkere Form.

Begründe die Wahl in zwei bis drei Sätzen. Lege Bilder der besten Vertreter **aller** Familien ab, auch der verlorenen, damit Leonardo umentscheiden kann.

**Arbeitet eine schlichte Form am besten,** ist das ein gültiges Ergebnis und wird so berichtet. Zeige dann daneben die stärkste ungewöhnliche Form mit ihrem Abstand.

## 5. Ziele, Grenzen, Vergleich

| Art | Name | Kennzahl | Wert |
|---|---|---|---|
| Ziel | `HeatRecovery` | `Cht_HeatRecovery` | maximieren |
| Ziel | `PressureDrop` | `PressureDrop` (ganzes Teil) | minimieren |
| Grenze | `MinRecovery` | `Cht_HeatRecovery` | ≥ 0,50 |
| Grenze | `MaxPressureDropPa` | `PressureDrop` | ≤ 60 Pa |
| Grenze | `HotColdLeakVoxels` | gleich | ≤ 0 |
| Grenze | `OrphanInterfaceFaces` | `Cht_OrphanInterfaceFaces` | ≤ 0 |
| Grenze | `EnergyBalanceErrorPct` | `Cht_EnergyBalanceErrorPct` | ≤ 2 % |

50 % und 60 Pa sind bewusst weite Leitplanken für „funktioniert plausibel“ und stammen nicht aus einer Norm. Die ersten Erkundungsläufe dürfen sie verfehlen.

**Vergleichsbasis (Lauf 0):** eine einfache, regelmäßige Bauweise im selben Bauraum, etwa parallele Schichten. An ihr wird gemessen, was die freie Form bringt.

**Orientierung:** Eine überschlägige Rechnung für gleichmäßige, 1,6 mm weite Kanäle ergab knapp 80 % bei etwa 23 Pa, ohne Anschlüsse. Das ist ein Anhaltspunkt, kein Ziel.

**Physikalische Hinweise, keine Bauvorschriften**
- Bei ähnlichem Druck fließt durch einen doppelt so weiten Spalt rund achtmal so viel Luft. Breite Nebenwege kosten daher oft Leistung.
- Enge Zuläufe können mehr Druck kosten als der ganze Kern.
- Dünne Wände stören wenig, auch wenn Kunststoff schlecht leitet.
- Eine Form darf das alles anders lösen. Die Simulation entscheidet.

## 6. Umsetzung

**Nur in** `src/projects/SealNoseHeatExchanger/`:

| Baustein | Inhalt |
|---|---|
| Projektdatei | meldet alle Formfamilien als eigene Generatoren an |
| ein Generator je Familie | Formquelle, Operatoren, Anschlüsse, Hülle |
| `Fields/` | deine eigenen Formquellen |
| `project.json`, `workflow.json` | Ziele und Grenzen als Daten, Phasen aus Abschnitt 4 |
| `simulation.json`, `solvers/` | Presets und Randbedingungen |

- Parameter je Familie selbst wählen, Richtwert 4–10. Startzahlen immer speichern, damit jede Form wiederholbar bleibt.
- Endergebnisse mit `Thermal:CHTLaminar:StandardFine`. Gröbere Stufen nur für die Suche. Keine Gates lockern.
- Fehlt dem Kernel etwas Allgemeines, `Question` ins Logbuch schreiben. Eine fehlende **Form** ist kein Grund dafür: Die baust du selbst als Formquelle.
- Serverläufe startet Leonardo im Studio. Nenne vorher Dauer und Startbefehl.

**Hülle und Verstärkungen:** Lass sie möglichst aus den Lasten entstehen, etwa mit der vorhandenen SIMP-Optimierung in der Außenzone, oder aus derselben Formregel wie das Innere. Vergleiche mit einer glatten Hülle. Lasten sind **Annahmen** und so zu nennen: 100 N quer und 200 N längs am freien Anschluss, Eigengewicht, Befestigung am Flansch, Material `PA12_SLS`, Sicherheit mindestens 2. Reicht die glatte Hülle, ehrlich schreiben, dass die Verstärkungen vor allem Gestaltung sind.

**Patente:** Vorher nichts ausschließen. Den Sieger am Ende kurz gegen US10830141B2 (spiralförmiger Wärmetauscher aus einem Stück) und naheliegende Treffer vergleichen. Das ersetzt keine Rechtsprüfung.

## 7. Schritte

1. Playbook, Kernel-Plan und dieses Dokument lesen. Prüfen, ob alle Bausteine vorhanden sind.
2. Projekt aus Vorlage `Internal3D`, Lauf 0 aufsetzen, `--check`.
3. Formfamilien bauen. Von jeder 4–6 zufällige Vertreter als Bild in `logbook/media/`. Sehen sie sich zu ähnlich, Familien ersetzen.
4. Je Familie einen Vertreter durch die ganze Kette schicken, `--smoke-test --render`.
5. Phasen 1 bis 4. Nach jeder Phase `logbook/status.md` aktualisieren und Bilder ablegen. Nicht auf Antwort warten, außer es ist ein Serverlauf zu starten.
6. Hülle und FEM, STL-Dateien, Texte.

## 8. STL-Dateien für Blender

Leonardo rendert selbst. Ablage: `results/SealNoseHeatExchanger/final/`, zu groß für GitHub.

| Datei | Inhalt |
|---|---|
| `full.stl` | vollständiges Siegerteil |
| `cut.stl` | klug gewähltes Schnittobjekt, geschlossener Körper |
| `parts/` | Kern, Hülle, Schnittflächen und beide Luftvolumen einzeln, wo sinnvoll |
| `export-manifest.json` | Variante, Startzahl, Parameter, Maße, Prüfsummen |

- Aus der gerechneten Siegervariante mit `--export-hires`, Auflösung 0,2 mm, bei Speichermangel 0,25 mm.
- 10–25 Mio. Dreiecke je Hauptdatei, keine sichtbaren Treppen, wasserdicht, Millimeter, gemeinsamer Nullpunkt.
- Jede Datei öffnen und aus vier Richtungen ansehen.

**Der Schnitt richtet sich nach der gefundenen Form.** Er soll in einem Blick zeigen, was innen besonders ist, wie sich die Luftwege trennen und wie Innen und Außen zusammenhängen. Etwa die Hälfte der Außenseite bleibt stehen. Schneide so, dass Strukturen lesbar bleiben und nicht zerhackt wirken, bei Bedarf entlang einer gekrümmten Fläche. Erstelle mindestens vier Varianten grob mit Bild, wähle eine und begründe kurz.

**Hinweis für die Übergabe:** in Blender mit Skalierung 0,001 importieren, doppelte Punkte verschmelzen, glatt schattieren.

## 9. Texte

**`README.md`** auf Englisch, höchstens eine Bildschirmseite: Idee, Platz für Leonardos Render, 5–6 Kennzahlen, wie die Form gefunden wurde, Grenzen, ein Befehl zum Nachrechnen. **`design_summary.md`** knapp nach Vorlage.

- Beschreibe die Form, die wirklich herauskam. Die Robbe nur als Ausgangsidee erwähnen, etwa „the search started from the idea of seal nasal turbinates“.
- Nicht behaupten: „getestet“ oder „validiert“ ohne Messung, „nach Norm“, „patentfrei“, „besser als handelsübliche Geräte“.
- Quelle zur Ausgangsidee: <https://pmc.ncbi.nlm.nih.gov/articles/PMC10754691/>

## 10. Abnahme

- [ ] mindestens fünf deutlich verschiedene Familien gerechnet, davon zwei eigene
- [ ] Außenseiter mitgerechnet, Vorauswahl gegen 3D geprüft
- [ ] im Code steht keine Zielform, der Selbsttest aus Abschnitt 3 ist beantwortet
- [ ] Sieger mit `ResultGrade = Final`, Vergleich mit Lauf 0
- [ ] Bilder aller Familien liegen im Logbuch
- [ ] Hülle gerechnet, Lasten als Annahme benannt
- [ ] beide STL wasserdicht, geöffnet und angesehen
- [ ] README kurz und ehrlich, `logbook/status.md` aktuell
- [ ] Änderungen nur im Projektordner

---

## Anhang: Eingaben im Studio (für Leonardo)

1. **New project:** Name `SealNoseHeatExchanger`, Intent `InternalCfd`.
2. Felder ausfüllen, **Save brief**.
3. Diese Datei anhängen und **binding** ankreuzen. **Keine Bilder anhängen,** sonst baut der Agent sie nach.
4. **Save brief**, **Sign off**, **Copy initial build prompt**.

| Feld | Eingabe |
|---|---|
| Problem statement | Luft-Luft-Wärmetauscher für die Kabine einer Polarstation. Die Form ist offen: FluidForge soll aus mehreren sehr verschiedenen Formfamilien neue, komplexe Geometrien selbst finden. Ziel sind hohe Wärmerückgewinnung, kleiner Druckverlust und ein eigenständiges, plausibles Teil. Details im angehängten Projektauftrag. |
| Interfaces | Vier getrennte Anschlüsse, Lage frei. 15 m³/h je Richtung. |
| Keep-outs | Wärmetauscher innerhalb Ø 110 × 200 mm, Anschlüsse je Ende bis 45 mm länger. |
| Manufacturing method | SLS PA12, nur digital. Wand mindestens 0,8 mm, Kanal mindestens 1,0 mm. |
| Workflow intent | `InternalCfd` |
| Simulation | `Thermal:CHTLaminar:StandardFine` (erscheint erst nach dem Kernel-Plan) |
| FEM / Material / Optimizer | `Fem:StaticLinear:StandardFine` / `PA12_SLS` / `Bayes` |
| Objectives | `HeatRecovery` Maximize 1 · `PressureDrop` Minimize 1, Einheit Pa |
| Constraints | `MinRecovery` ≥ 0,5 · `MaxPressureDropPa` ≤ 60 · `HotColdLeakVoxels` ≤ 0 · `OrphanInterfaceFaces` ≤ 0 · `EnergyBalanceErrorPct` ≤ 2 |
| Budget | 8 Iterationen × 5 Varianten je Familie in Phase 3 |
| Baseline | Nominal parameter set, kleinste bedeutsame Verbesserung 3 % |
| Change policy | Autonomous |
