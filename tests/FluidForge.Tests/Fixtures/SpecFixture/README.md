# SpecFixture — test-only project

A minimal, frozen project for the core tests of specification versioning, preset diff and gate keys
(`SpecificationVersioningTests`, `PresetDiffAndDiagnoseTests`, `GateKeyNamesTests`). Those tests check FluidForge,
not an example: they copy this folder to a temporary `projects/` root and change single values in it (limits, load
case, machine keys, evaluator code). Public examples such as `TwoTierRing` can therefore change freely.

**Do not change values here without adapting the tests** — the tests search for exact text such as
`"InletVolumetricFlowRate": 0.001` and `MaxDisplacementLimitMm = 2.0f;`. The C# files are compiled into the test
assembly (the project definition is found there); the JSON files are only read from the temporary copy.
