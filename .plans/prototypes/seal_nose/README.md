# Prototyp „Robbennase“ (Wegwerfcode)

**Nur ein Beispiel, keine Zielform.** Der Prototyp zeigt eine mögliche Formquelle (`FoldedWallField`) und das gestapelte Netz aus dem [Kernel-Plan](../../plan_open_two_fluid_kernel.md). Kein Produktivcode: nicht einbinden, sondern in C# neu schreiben und testen.

| Datei | Zweck |
|---|---|
| `grow.cpp` | Erzeugt die gefaltete Trennwand als eine geschlossene Kurve und gleicht die Kanalbreiten aus |
| `sect.cpp` | Rechnet Strömung, Druckverlust und Rückgewinnung im Querschnitt, auch verdreht |
| `geo.py` | Macht aus der Kurve die Gmsh-Eingabe mit drei Bereichen (kalt, Wand, warm) |
| `stack.py` | Stapelt das 2D-Netz mitgedreht zu einem 3D-Netz (MSH 2.2) |

```bash
g++ -O3 -march=native -fopenmp grow.cpp -o grow && g++ -O3 -march=native -fopenmp sect.cpp -o sect
# Radius Spalt Wand Arme Unregelmaessigkeit Startzahl Schraege Ausgabe
KG=.1 RG=.8 PF=1 ./grow 53.5 1.8 0.8 6 0.4 2 0.4 a.txt                      # Kurve a
KG=.2 RG=.8 GT=.95 PF=.9 IT=12000 ./grow 53.5 1.8 0.8 6 0.4 2 0.4 d.txt     # Kurve d
KG=.2 RG=.8 GT=.95 PF=.9 IT=9000 ./grow 53.5 1.6 0.8 6 0.4 2 0.4 e.txt      # Kurve e
# Kurve Radius Wand Laenge m3/h Verdrehung[Grad] Gitter[mm] Kernstab-Radius
./sect e.txt 53.5 0.8 200 15 120 0.2 4
python3 geo.py a.txt s.geo 0.3 3.2 && gmsh -2 s.geo -o s.msh && python3 stack.py s.msh s3.msh 200 120 20
# danach: gmshToFoam s3.msh ; splitMeshRegions -cellZonesOnly -overwrite ; checkMesh
```

Umgebungsvariablen von `grow`: `KG` Stärke des Breitenausgleichs, `RG` Randspalt/Sollspalt, `GT` Zielabstand der Lamellenspitzen, `PF` Dichte der Startkurve, `IT` Schritte.

**Bekannte Schwächen**

- Enge Spitzen können die Wandkontur überschneiden. Bei Kurve e blieb nach Glättung eine Stelle übrig, vernetzt wurde deshalb Kurve a.
- Kurven mit engerem Spalt (1,4 mm) kreuzten sich teilweise selbst. Solche Kurven muss die Formquelle verwerfen.
- Gmsh 4.12.1 stürzte mit `Mesh.Algorithm=8` ab, mit `6` lief es.
- `sect` setzt eingelaufene Strömung voraus und rechnet weder Sekundärströmung noch Wärmeleitung längs der Wand.
