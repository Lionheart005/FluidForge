# Control Room test fixtures

`make-fixture.mjs` writes a **synthetic, deterministic** project `DemoManifold` in the exact file formats FluidForge produces (`results.csv`, `diagnose.json`, `preset-diff.json`, `effective-config.json`, `spec-history.json`, `pareto_front.json`, `workflow-graph.json`, `workflow-state.json`, `native-values/*.json`, `.control-room/` brief, approvals and logbook):

```bash
node studio/test-fixtures/make-fixture.mjs            # -> studio/test-fixtures/repo/ (gitignored)
node studio/test-fixtures/make-fixture.mjs /tmp/demo  # -> any directory (used by the tests)
```

- The numbers are invented. They are **not an engineering result**; they exist to exercise every Control Room view (three specification versions with an orange and a red change card, one missing justification, a run paused for approval, failures in every stage, a preset override that the brief allows and one quality-gate override it does not).
- `assets/` holds real renders produced by `scripts/visualization/render_inspection_sheet.py` from TwoTierRing smoke-test geometry (inspection sheet, parameter strip, six thumbnails). They are illustrative only and do not show the synthetic `DemoManifold` numbers.
- Server tests and Playwright copy the generated tree into a temporary git repository together with the real `schemas/`, `docs/templates/` and `scripts/sync/` of this repository.
