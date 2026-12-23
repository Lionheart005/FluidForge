# Konzept „Robbennase“ — Wärmetauscher für Atemluft

- **Stand:** 2026-12-23, Entwurf. Wartet auf die Entscheidungen in Abschnitt 8.
- **Branch:** `feat/seal-nose-heat-exchanger` (aus `feat/phase7-heat-exchanger`, ohne `OrganicHeatSink` und `CounterflowHeatExchanger`).
- **Danach folgen zwei Pläne:** (1) Erweiterung des Lamellen-Kernels, (2) Projektbeschreibung mit Anweisungen für den Agenten, der das Projekt baut.
- **Zahlen:** Alle Auslegungswerte sind Überschlagsrechnungen für trockene Luft und gleichmäßige Kanäle. Es gibt noch keine Simulation.

![Konzeptskizze](../docs/images/seal_nose_concept.jpg)

*Skizze, kein CAD. Die Kanäle sind gröber gezeichnet als geplant. Die breiten Mittelrippen und der offene Kern der Skizze sind so nicht erlaubt (siehe 3.2).*

---

## 1. Die Idee

In einer Polarstation muss verbrauchte warme Luft raus und eiskalte Frischluft rein. Ohne Wärmerückgewinnung heizt man nach draußen. Die Robbennase führt beide Luftströme in Gegenrichtung aneinander vorbei, getrennt nur durch eine dünne Wand. Die Wärme wandert durch die Wand, die Luft mischt sich nicht.

**Vorbild:** Arktische Robben haben stark verzweigte Lamellen in der Nase. Laut einer Studie verliert die Bartrobbe dadurch 23 % weniger Energie beim Atmen als die Mittelmeer-Mönchsrobbe [1]. Entscheidend ist dort die große Oberfläche auf kleinem Raum.

**Was wir übernehmen und was nicht:** Wir übernehmen die verzweigte Form. Die Robbe atmet abwechselnd ein und aus, bei uns strömen beide Luftströme gleichzeitig und dauerhaft. Wir sagen deshalb „inspiriert von“, nicht „funktioniert wie“.

**Nutzen:** Bei 30 m³/h (etwa eine Person), −10 °C außen, 20 °C innen und 80 % Rückgewinnung spart das Gerät rund 250 W Heizleistung.

## 2. Aufbau

| Teil | Aufgabe | Kernel |
|---|---|---|
| **Nase** (Kern) | Zwei ineinandergreifende, farnartige Kanalbäume: warme Abluft von der Mitte her, kalte Zuluft vom Rand her. Eine durchgehende Wand trennt sie. | Lamellen (Erweiterung nötig) |
| **Übergänge** (beide Enden) | Führen die Farnform weich in einen runden Anschluss in der Mitte (warm) und einen Ring außen (kalt) über. | Lamellen (Erweiterung nötig) |
| **Bronchien** (Verteiler) | Verzweigt ein Zuluftrohr gleichmäßig auf 10 Kanäle am Rand. Eigenes Teil mit Flansch. | Vascular (vorhanden) |

Jedes Teil lässt sich einzeln bauen und prüfen.

## 3. Was die Vorrechnung gezeigt hat

### 3.1 Kunststoff ist besser als Aluminium
Metall leitet die Wärme längs durch die Wand vom warmen zum kalten Ende und macht einen Teil des Gewinns zunichte. Für die mittlere Größe: **79 % mit Kunststoff, 71 % mit Aluminium**. Dass Kunststoff schlecht leitet, stört quer durch die 0,8 mm dünne Wand kaum.

### 3.2 Alle Kanäle müssen gleich breit sein
Ein doppelt so breiter Kanal lässt bei gleichem Druck etwa **achtmal so viel Luft** durch. Diese Luft wird kaum erwärmt. Breite Mittelrippen oder ein offener Kern wären also Kurzschlüsse. Das ist die wichtigste Anforderung an den Kernel.

### 3.3 Die Farnform ist kein Wundermittel
Bei gleicher Spaltbreite und Wanddicke überträgt eine Farnwand pro Fläche etwa so viel Wärme wie eine glatte Platte. Ihr Vorteil: Sie **füllt ein rundes Rohr ganz aus**. Ein üblicher eckiger Plattenblock nutzt im selben Rohr nur 64 % des Querschnitts:

| Gleiches Rohr, gleiche Spalte und Wände | Rückgewinnung | Druckverlust |
|---|---|---|
| Eckiger Plattenblock | 70 % | 34 Pa |
| Farnform | 79 % | 21 Pa |

Diesen Vergleich sollten wir ehrlich so zeigen und mit Simulation belegen.

### 3.4 Auch ein einzelner Farnarm ist zu groß für die Simulation
Er bräuchte rund 33 Millionen Zellen, erlaubt sind standardmäßig 15 Millionen. Wir simulieren stattdessen **ein Lamellenpaar über die volle Länge** (je ein halber warmer und kalter Kanal), das sind etwa 1–2 Millionen Zellen. Das Ergebnis rechnen wir auf das ganze Teil hoch.

### 3.5 Das ganze Teil ergibt sehr große Dateien
Bei 0,3–0,4 mm Voxelgröße hätte die STL-Datei der mittleren Größe etwa 2–4 GB. Der Kernel-Plan muss dafür eine Lösung enthalten (z. B. gröbere Ansichtsmodelle, vereinfachtes Netz oder Export einzelner Abschnitte).

## 4. Größen zur Auswahl

Spalt 2,0 mm, Wand 0,8 mm, Kunststoff:

| | S | M | L |
|---|---|---|---|
| Kern (Durchmesser × Länge) | 110 × 200 mm | 148 × 300 mm | 190 × 350 mm |
| Luftmenge | 15 m³/h | 30 m³/h | 45 m³/h |
| Rückgewinnung | 73 % | 79 % | 83 % |
| Druckverlust im Kern | 13 Pa | 21 Pa | 23 Pa |
| Passt in | Tischmodell | übliche 160er-Wandbohrung | großes Rohr |

M mit 400 mm Länge käme auf 83 %. Zum Vergleich: Das Seriengerät LUNOS e²60 für ein 160er-Rohr gibt 90 % bei 40 m³/h an [2]. Es arbeitet mit einem Keramikspeicher und wechselnder Luftrichtung, ist also nur in Leistung und Größe vergleichbar, nicht im Prinzip.

## 5. Was FluidForge kann und was fehlt

| Thema | Vorhanden | Fehlt |
|---|---|---|
| Zwei getrennte Fluide | ja: ebene Schichten, TPMS-Strukturen (beide eckig) sowie Rohr-in-Rohr (rund) | **runde, verzweigte Anordnung** |
| Verzweigte Lamellen | ja, aber nur für **ein** Fluid, von einer beheizten Wand aus | hohle Verzweigungen mit zweitem Fluid innen |
| Prüfungen vor der Simulation | Dichtheit zwischen warm und kalt, Mindestwand, Überhang, eingeschlossene Hohlräume, Durchgängigkeit | Prüfung auf **gleichmäßige Kanalbreite** |
| Anschlüsse | auf ebenen Stirnflächen, auf Teilbereiche begrenzbar | weiche Übergänge von der Farnform zu Rohr und Ring |
| Simulation mit zwei Fluiden und Wand | ja, stationär | Symmetrieflächen für den kleinen Ausschnitt |
| Laminare Strömung | einstellbar und an ebenen Platten geprüft | eigenes Preset. Klären, ob Ergebnisse als `Final` gelten dürfen |
| Verteiler | ja, bis 24 Auslässe getestet | nichts Grundsätzliches. In dünnen Ästen liegt die Strömung zwischen laminar und turbulent |
| Feuchte, Kondensation, Eis | nein | bewusst nicht Teil dieses Projekts |

**Kernpunkt für Plan 1:** Die neue Anordnung soll allgemein nutzbar sein (runde Zweifluid-Kerne mit verzweigten Kanälen) und keine Sonderlösung für dieses eine Projekt. Projektspezifische Maße gehören nach `src/projects/`.

## 6. Nachweis

1. **Rechenweg prüfen:** Gegenstrom zwischen ebenen Platten simulieren und mit der bekannten Formel vergleichen.
2. **Lamellenpaar simulieren:** Rückgewinnung und Druckverlust der echten Form, mit Netzstudie.
3. **Hochrechnen auf das ganze Teil,** mit gemessener Verteilung der Kanalbreiten aus der Geometrie.
4. **Fairer Vergleich:** eckiger Plattenblock im selben Rohr (siehe 3.3).
5. **Optional:** gedrucktes Teil mit zwei Lüftern und vier Thermometern messen.

**Vorgeschlagene Ziele** (Größe M, 30 m³/h, trocken):

| Kriterium | Ziel |
|---|---|
| Wärmerückgewinnung | mindestens 80 % |
| Druckverlust im Kern | höchstens 25 Pa |
| Kanalbreite | 90 % der Fläche innerhalb ±15 % vom Sollwert |
| Leck zwischen warm und kalt | keines |
| Druckbarkeit | keine Überhänge über 45° |
| Fehler der Energiebilanz | höchstens 2 % |

## 7. Grenzen und Risiken

- **Vereisung:** Unter etwa −5 °C kann Feuchte aus der Abluft gefrieren [3]. FluidForge kann das nicht berechnen.
- **Optik ist noch nicht bewiesen.** Deshalb kommt früh ein Sichttermin mit dir, vor jeder teuren Simulation.
- **Gleichmäßige Kanäle in der Mitte** sind geometrisch schwierig, weil die Arme dort zusammenlaufen. Wahrscheinlich braucht es einen geschlossenen Kern.
- **Druck:** Größe M enthält rund 1,5 Liter Kunststoff allein im Kern und ist höher als viele Hobbydrucker. Dünne Wände können undicht sein.
- **Patente:** In einer kurzen Suche fand sich nichts zu Wärmetauschern nach dem Vorbild der Robbennase. Das ist keine Rechtsprüfung. GE hält ein aktives Patent auf **spiralförmige** Wärmetauscher aus einem Stück mit ganz bestimmter Lage der Anschlüsse [4]. Wir vermeiden daher Spiralplatten, und Plan 1 prüft die Anschlusslage dagegen.

---

## 8. Entscheidungen, die du treffen musst

Trag einfach den Buchstaben ein. „Empfehlung“ gilt, wenn du nichts dagegen hast.

### Vor Plan 1 (Kernel)

**E1 — Funktionsprinzip**
- a) Zwei Luftströme gleichzeitig, dauerhaft. **Empfehlung**, denn das können wir simulieren.
- b) Eine Luftrichtung im Wechsel wie beim echten Atmen. Näher am Vorbild, braucht aber eine zeitabhängige Simulation, die FluidForge nicht hat.
- Deine Antwort:

**E2 — Größe**
- a) S, gut auf dem Hobbydrucker machbar, aber weniger Leistung
- b) M, passt in eine übliche Wandbohrung. **Empfehlung**, dazu eine 60–80 mm hohe Scheibe zum Drucken und Anfassen.
- c) L, beste Leistung, sehr große Dateien
- Deine Antwort:

**E3 — Material**
- a) Kunststoff. **Empfehlung** (siehe 3.1).
- b) Aluminium: wirkt hochwertiger, kostet aber rund 8 Prozentpunkte Rückgewinnung.
- Deine Antwort:

**E4 — Drehung der Farnform über die Länge**
- a) Gerade: am einfachsten zu rechnen, wirkt ruhiger
- b) Leicht verdreht, 30–45°. **Empfehlung**: sieht lebendiger aus, die Kanäle werden dabei weniger als 2 % länger, die gerade Simulation bleibt also brauchbar.
- c) Stark verdreht: spektakulärer, aber die einfache Simulation gilt dann nicht mehr
- Deine Antwort:

**E5 — Wie wild darf die Form sein?**
- a) Regelmäßiger Farn, alle Arme gleich. **Empfehlung** für den Anfang, weil ein Ausschnitt für alle gilt.
- b) Jeder Arm etwas anders, wie gewachsen. Organischer, aber mehrere Ausschnitte nötig.
- Deine Antwort:

### Vor Plan 2 (Projekt)

**E6 — Einsatzort als Geschichte**
- a) Kabine in einer Polarstation. **Empfehlung**, weil es solche Anlagen wirklich gibt.
- b) Mars-Habitat: futuristischer, aber mit anderem Luftdruck, also neuer Auslegung
- c) Normale Wohnung: am besten vergleichbar, weniger besonders
- Deine Antwort:

**E7 — Bronchien-Verteiler**
- a) Zuerst nur die Nase mit einfachen Anschlüssen, Bronchien danach als zweites Teil. **Empfehlung**
- b) Beides von Anfang an
- c) Nur die Nase
- Deine Antwort:

**E8 — Was soll optimiert werden?** (Größe und Luftmenge fest)
- a) Beste Kompromisse aus Rückgewinnung und Druckverlust. **Empfehlung**, 3–4 Parameter: Spalt, Wand, Länge der Seitenlamellen, Zahl der Arme.
- b) Nur maximale Rückgewinnung
- c) Kleinstes Gerät, das 80 % schafft
- Deine Antwort:

**E9 — Umgang mit Eis**
- a) Als Grenze offen nennen und Frischluft auf −5 °C vorwärmen. **Empfehlung**
- b) Zwei Geräte im Wechsel vorsehen, ohne Berechnung
- Deine Antwort:

**E10 — Echter Test**
- a) Offen lassen, aber druckbar konstruieren. **Empfehlung**
- b) Fest einplanen: Hast du einen Drucker, und wie groß ist sein Bauraum?
- c) Nur digital
- Deine Antwort:

**E11 — Projektname** (Ordner unter `src/projects/`)
- a) `SealNose`. **Empfehlung**
- b) `SealNoseHeatExchanger`
- c) Eigener Vorschlag
- Deine Antwort:

### Offene Fragen an dich
1. Soll das Teil von außen eher technisch-glatt oder ebenfalls organisch wirken?
2. Gibt es eine Frist, z. B. für Studium, Bewerbung oder Veröffentlichung?
3. Was wäre für dich das wichtigste Bild am Ende: Schnittmodell, Animation oder gedrucktes Teil?

### Schon entschieden
- Robbennase statt Stator oder E-Motor-Mantel.
- Eigener Branch. Nach Abschluss Merge nach `main`, dort liegen dann nur `TwoTierRing` und dieses Projekt (plus Vorlagen).
- Projekte sind per `.gitignore` standardmäßig lokal. Das neue Projekt braucht deshalb eine bewusste Ausnahme `!src/projects/<Name>/`.

---

## 9. Ablauf

| Schritt | Ergebnis | Du bist gefragt |
|---|---|---|
| 1. Konzept | dieses Dokument | **E1–E11** |
| 2. Plan 1: Kernel-Erweiterung | Schnittstellen, Prüfungen, Tests | Freigabe |
| 3. Plan 2: Projektbeschreibung | genaue Anweisungen für den Bau-Agenten | Freigabe |
| 4. Kernel bauen und testen | runde, verzweigte Zweifluid-Kerne | |
| 5. Erstes 3D-Modell | aufgeschnittene Nase | **Sichttermin: Überzeugt es dich? Sonst Stopp oder Umbau** |
| 6. Rechenweg und Lamellenpaar prüfen | Nachweis nach Abschnitt 6 | |
| 7. Optimierung | beste Varianten | Auswahl |
| 8. Endfassung, Bilder, Bericht | vorzeigbares Projekt | Freigabe |
| 9. Merge nach `main` | | Freigabe |

## 10. Quellen

1. Structure-function relationships in the nasal cavity of Arctic and subtropical seals, Biophysical Journal 2023: <https://pmc.ncbi.nlm.nih.gov/articles/PMC10754691/>
2. LUNOS e²60, technisches Datenblatt: <https://cdn.shopify.com/s/files/1/0555/3707/4348/files/tech_data.pdf>
3. Analysis of Frost Prevention for Heat Recovery Ventilation in an Arctic Facility, NREL: <https://research-hub.nrel.gov/en/publications/analysis-of-frost-prevention-for-heat-recovery-ventilation-in-an-/fingerprints/>
4. US10830141B2, Recuperator for gas turbine engine, GE, aktiv bis 2038: <https://patents.google.com/patent/US10830141B2/en>
5. Außenluft pro Person, 30–70 m³/h nach DIN EN 16798-1 (Nichtwohngebäude), cci Zeitung 08/2022: <https://cci-dialog.de/wp-content/uploads/2022/06/cci_zeitung-2022-08.pdf>
6. Prüfnorm für dezentrale Lüftungsgeräte: EN 13141-8:2022. Prüftemperaturen vor Plan 2 im Normtext nachschlagen: <https://standards.iteh.ai/catalog/standards/cen/35eb72cf-e7eb-47d8-9b57-1a00ecddeff8/en-13141-8-2022>
