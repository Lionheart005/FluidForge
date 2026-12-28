# Hull styles (V3, plan §5.5)

The hull is pure decoration around the functional X-cross. It **never** changes the fluids: `XCrossAssemblyBuilder`
clips every hull to the part envelope and then subtracts the fluids, all ports and the keep-out SDF
(`JointsAndFasteners.KeepOutSubtractionSdf`: bores, hex pockets, tool access, O-ring grooves, vent gap, pins, fan
sealing face, cable notch, DN100 seal groove). A hull therefore cannot cover a functional feature.

## Creating a new `IHullStyle`
1. Add `HullStyles/MyHullStyle.cs` implementing `IHullStyle` (`Name` + `EvaluateAddedOuterSdf(Vector3 q, in HullContext ctx)`).
   Return an SDF (< 0 inside) of the material *added* around the ducts. `HullContext` gives the params, the hot / cold
   duct distances at `q`, the duct SDF delegates and the functional solid — blend against those (e.g. smooth-min with
   `ctx.FunctionalSolid`), do not rebuild the ducts. Keep it pure and thread-safe (no state, no allocations per call).
2. Keep it support-free: surfaces ≤ 45° overhang in the print orientations (A and C flipped, B upright).
3. Register the name in `HullStyleRegistry.Create` (`HullStyles/HullStyleConfig.cs`) and, if needed, add its tuning
   fields to `HullStyleConfig` (defaults = sensible values).

## Selecting / tuning it: `hull_style.json`
```json
{ "style": "intertwined", "blendRadiusMm": 8.0, "flangeBlendRadiusMm": 18.0, "creaseDepthMm": 3.0,
  "muscleSwellMm": 2.0, "grooveAmplitudeMm": 0.4, "groovePeriodMm": 8.0,
  "smoothBlendRadiusMm": 28.0, "smoothMaxCushionMm": 2.5, "strandReliefMm": 6.0 }
```
`style` = `intertwined` | `smooth` | your new name. Missing keys fall back to the defaults. The file is read by the
hull preview and by the Phase 6 export (`SealNoseV3CfdAndExportRunner.LoadHull`); the optimisation gates use the default
`IntertwinedHullStyle`.

## Preview
```bash
SEALNOSE_PHASE=hull_preview dotnet test tests/FluidForge.Tests -c Debug --filter "FullyQualifiedName~SealNoseExplorationRunnerTests"
```
Renders the configured style to `results/SealNoseHeatExchanger/hull_preview/`. Check the renders, then run the
`SealNoseV3Phase1Tests` (keep-out, leak and printability gates) before using a new style for the export.
