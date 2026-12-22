# ISO 4401 Bugfixes, Control Room UI & SI-10/SI-11 — Plan & Handover

## 1. Ziel & Kontext
- **Auftrag (User 2026-12-22):**
  1. Alle 18 Core-Bugs/Einschränkungen aus `.plans/iso4401_manifold.md` §4 pragmatisch beheben bzw. sauber absichern.
  2. UI-Wünsche aus `.plans/Kommentare.txt` umsetzen: (a) Workspace-Kacheln per Rand-Drag resizebar, (b) Core Breaches lokal als akzeptiert/intakt abhakbar, (c) neuer `Results`-Reiter mit KI-Ergebnisübersicht, (d) `.plans/` aus Core-Integrity ausschließen. *(README-Umbau bewusst auf später verschoben.)*
  3. Offene Kleinigkeiten **SI-10** (`src/projects-private/` als optionales zweites Projekt-Root, Option A) und **SI-11** (`Gmsh3DGeoScriptBuilder` Threshold-Mode `CurvatureElements`) umsetzen.
  4. Alles verifizieren, `phase6-control-room` + Fixes nach `main` mergen und nach `origin/main` pushen (**ohne** `src/projects/Iso4401Manifold/` und ohne `.plans/iso4401_manifold.md`).
  5. Danach Branch `feat/phase7-heat-exchanger` von `main` abzweigen und Phase 7 (7A + 7B + 7C.1–7C.3, **ohne** 7C.4 `RocketInjectorDome`-Lauf) komplett umsetzen und lokal in WSL (OpenFOAM 2506) verifizieren.
- **Ausgangsbasis:** Branch `fix/iso4401-and-ui` abgezweigt von `phase6-control-room` (`0b0a57a`). `feat/iso4401-manifold` (`13644f3`) bleibt unverändert erhalten.

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon (High)`):** `RECONSIDER` -> alle Punkte übernommen (SI-10 `Tests.csproj`/Studio-Integrity/Kollisions-Fail-Fast, Breach-Ack in `cfg.stateDir` + robuste Fingerprints, SI-11 `[Setting]`-Texte + `<=0`-Guard, #16 kanonisches Hashing ohne `*.local.json`, PNG-Sicherheit mit `realpathSync` + Magic-Bytes + nur Rasterbilder, `.plans/` aus `modified` & `committedSinceBaseline`, #3 klare Meldung, #10 adaptive Leiter `1e-5 -> 1e-6 -> 1e-7`, #14 gecachte Netgen-Probe, #15 adaptive Krümmungs-Drosselung ab 48 ohne `BudgetCapped`-Downgrade).
- **Post-Implementation Review (`reviewer`, `Gemini Neon (High)`):** **`APPROVE`** (minor Follow-ups: #16 `solvers/*.json` Hash feiner pro Step eingrenzen, `projects.ts:49` Case-Mismatch im Public-Root, optional `Fem_CurvatureThrottled` in `_lastMeshMetrics`).

## 3. Arbeitsstand
- [x] Read-only Audit — Research-Subagent (`Gemini Helium (Medium)`)
- [x] Pre-Decision & Post-Implementation Review — `reviewer` (`Gemini Neon (High)`, **`APPROVE`**)
- [x] **Pkg 1A** Core Workflow/Spec/Hash/Composition (`510d16f`) — Worker: `Claude CLI (model=sonnet, effort=high, session_id=331f14fa-ada1-4368-b34b-79274c6e8e5d)` — 134/134 gezielte Tests grün
- [x] **Pkg 1B** Solvers/Remesh/Gmsh/CalculiX/SI-11 (`704c0f4`) — Worker: `Claude CLI (model=opus, effort=medium, session_id=55bd7f27-2409-4a0b-a783-f4e2d9981463)` — 457/457 gezielte Tests grün
- [x] **Pkg 1C** Studio UI + `.plans/` Core Integrity + SI-10 (`8fbb217`) — Worker: `Claude CLI (model=sonnet, effort=high, session_id=0ec5ff9f-ef82-4a98-8447-3bf2828801c5)` — 125/125 .NET + 103/103 Vitest (1 skipped) + Vite Build grün *(Supervisor 2-Zeilen-Fix in `ResizeHandle.tsx` & Testreihenfolge in `privateProjects.test.ts`)*
- [x] Gesamtlauf `dotnet build` + `dotnet test --filter Category!=Integration`: **1.828 passed / 10 skipped / 3 failed** — alle 3 vorbestehend/bekannt laut `.plans/test_audit.md`: `PlateWithHole` (+2.17% nodal peak, Gauss IP -0.97%, `KnownIssue`), `CantileverBridge_5B3` (14 elem Jacobian < 0.01, `KnownIssue`), `VascularRuntimeTests` (152.29 ms Jitter -> Re-Run **1/1 passed**).
- [ ] Merge `fix/iso4401-and-ui` + `phase6-control-room` -> `main` (ohne `Iso4401Manifold`) & Push nach `origin/main`

## 4. Fehler, Risiken & Erkenntnisse
- `SU2_CFD` ist lokal nicht installiert -> SI-11 per `.geo`-Text-Unit-Test verifiziert, Live-SU2-Vergleich ausstehend.
- `#1` Sidecar-Dateikonvention (`<stem>.patches.json`, `<stem>.seed.json`) neu eingeführt (Unit-getestet); bisher kein Producer.
- `#16` hasht konservativ alle committeten `solvers/*.json` (ohne `*.local.json`) — kein Stale-Cache, aber in Multi-Physics-Workflows invalidiert Änderung an `fem.json` auch fertige `cfd`-Steps.
- `studio` `node_modules` liegt im Haupt-Repo (sauber, nicht in Git).

## 5. Nächste Schritte (Handover)
- `fix/iso4401-and-ui` nach `main` mergen, prüfen dass kein `Iso4401Manifold` enthalten ist, `origin/main` pushen, dann Branch `feat/phase7-heat-exchanger` von `main` anlegen.
