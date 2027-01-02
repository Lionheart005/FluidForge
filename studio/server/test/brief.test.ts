import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { checkLock, emptyBrief, lockHash, readBrief, readLock, renderAgentBrief, renderPrinter, semanticProblems, signOff, writeBrief } from "../src/brief.js";
import { DEFAULT_DESIGN_FREEDOM, designFreedomLevel } from "../../shared/designFreedom.js";
import { PRINTER_CATALOG, printerFromPreset } from "../../shared/printers.js";
import { templateFor } from "../../shared/templates.js";
import { SchemaRegistry } from "../src/schemas.js";
import { loadRunData } from "../src/runs.js";
import { git, makeTestRepo } from "./helpers.js";

describe("project brief, AGENT_BRIEF.md and sign-off (6B.2, 6B.1 lock verification)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  it("writes a schema-valid brief and renders every AGENT_BRIEF placeholder", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const schemas = new SchemaRegistry(t.cfg.schemasDir);
    const brief = { ...readBrief(t.cfg, "DemoManifold")!, Notes: "Keep the 6 mm ports." };
    const res = writeBrief(t.cfg, schemas, "DemoManifold", brief);
    expect(res.problems).toEqual([]);
    const md = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
    expect(md).not.toMatch(/\{\{/);
    expect(md).toContain("# Agent Brief — DemoManifold");
    expect(md).toContain("**MaxVonMisesMPa**: ≤ 160 MPa");
    expect(md).toContain("`simulation.json UseStlSmoothing` — smoothing distorts");
    expect(md).toContain("`Autonomous`");
    expect(md).toContain("Keep the 6 mm ports.");
  });

  it("refuses an incomplete brief with readable problems and never writes it", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const schemas = new SchemaRegistry(t.cfg.schemasDir);
    fs.mkdirSync(path.join(t.root, "src/projects/NewPart"), { recursive: true });
    const b = emptyBrief("NewPart");
    b.Objectives.push({ Name: "Drag", Direction: "Minimize", Weight: 0 });
    b.AllowedDeviations.push({ Section: "", Key: "EndTime", Reason: "" });
    const res = writeBrief(t.cfg, schemas, "NewPart", b);
    expect(res.problems).toEqual(expect.arrayContaining([
      "ProblemStatement: describe the engineering problem", "Objectives.Drag: weight must be > 0", "AllowedDeviations.EndTime: give a reason"
    ]));
    expect(fs.existsSync(path.join(t.root, "src/projects/NewPart/.control-room/project_brief.json"))).toBe(false);
  });

  it("signs off a lock with self-hash, brief hash and the baseline commit; tampering is detected", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const schemas = new SchemaRegistry(t.cfg.schemasDir);
    const { lock, problems } = await signOff(t.cfg, schemas, "DemoManifold", "engineer");
    expect(problems).toEqual([]);
    expect(lock.CoreBaselineCommit).toBe(git(t.root, "rev-parse", "HEAD").trim());
    expect(lock.LockSha256).toBe(lockHash(lock));
    expect(readLock(t.cfg, "DemoManifold")!.Constraints[0].Limit).toBe(160);

    const run = loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt");
    let check = checkLock(t.cfg, "DemoManifold", run.effectiveConfig, run.presetDiff);
    expect(check.integrity).toBe("ok");
    expect(check.briefChangedSinceSignOff).toBe(false);
    // UseStlSmoothing is allowed by the brief; the layer-coverage gate override is not.
    expect(check.approvedOverrides.map(o => o.key)).toEqual(["UseStlSmoothing"]);
    expect(check.unapprovedOverrides).toEqual([expect.objectContaining({ key: "MinLayerCoveragePercent", qualityGate: true })]);
    // The brief asks for Fem StandardFine; the run uses Standard for FemStatic.
    expect(check.presetChecks.find(p => p.role === "FEM")).toMatchObject({ ok: false, actual: ["Fem:StaticLinear:Medium"] });

    // An agent loosening the lock by hand breaks its self-hash.
    const lockPath = path.join(t.root, "src/projects/DemoManifold/.control-room/constraints_lock.json");
    fs.writeFileSync(lockPath, fs.readFileSync(lockPath, "utf8").replace('"Limit": 160', '"Limit": 220'));
    check = checkLock(t.cfg, "DemoManifold", run.effectiveConfig, run.presetDiff);
    expect(check.integrity).toBe("tampered");

    // Editing the brief after sign-off is visible too.
    const briefPath = path.join(t.root, "src/projects/DemoManifold/.control-room/project_brief.json");
    fs.appendFileSync(briefPath, "\n");
    expect(checkLock(t.cfg, "DemoManifold", null, null).briefChangedSinceSignOff).toBe(true);
  });

  it("refuses sign-off before a brief exists", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    fs.mkdirSync(path.join(t.root, "src/projects/Empty"), { recursive: true });
    await expect(signOff(t.cfg, new SchemaRegistry(t.cfg.schemasDir), "Empty", null)).rejects.toThrow("Save the brief");
    expect(renderAgentBrief(t.cfg, emptyBrief("Empty"))).toContain("Not declared in the brief");
  });

  describe("DesignFreedom (WP 7.5.2)", () => {
    it("defaults new briefs to 4 and validates whole numbers 1..5", () => {
      expect(DEFAULT_DESIGN_FREEDOM).toBe(4);
      expect(emptyBrief("NewPart").DesignFreedom).toBe(4);
      expect(designFreedomLevel(null)).toMatchObject({ level: 4, title: "Open exploration" });
      expect(designFreedomLevel(4).allowFailingExtremes).toBeFalsy();
      expect(designFreedomLevel(5)).toMatchObject({ level: 5, title: "Wild exploration", allowFailingExtremes: true });
      const base = { ...emptyBrief("NewPart"), ProblemStatement: "Duct" };
      for (const ok of [1, 2, 3, 4, 5, null, undefined]) expect(semanticProblems({ ...base, DesignFreedom: ok })).toEqual([]);
      for (const bad of [0, 6, 2.5, -1]) expect(semanticProblems({ ...base, DesignFreedom: bad })).toEqual([expect.stringMatching(/^DesignFreedom:/)]);
    });

    it("renders level 2 and level 5 (wild exploration) into AGENT_BRIEF.md and writes them schema-valid", () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const res = writeBrief(t.cfg, schemas, "DemoManifold", { ...readBrief(t.cfg, "DemoManifold")!, DesignFreedom: 2 });
      expect(res.problems).toEqual([]);
      const md = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
      expect(md).toContain("**Level 2 of 5 — Parametric shaping.**");
      expect(md).toContain("search-space & physics architect");
      expect(md).toContain("--preflight");
      expect(md).not.toMatch(/\{\{/);
      expect(readBrief(t.cfg, "DemoManifold")!.DesignFreedom).toBe(2);

      const wild = writeBrief(t.cfg, schemas, "DemoManifold", { ...readBrief(t.cfg, "DemoManifold")!, DesignFreedom: 5 });
      expect(wild.problems).toEqual([]);
      const wildMd = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
      expect(wildMd).toContain("**Level 5 of 5 — Wild exploration.**");
      expect(wildMd).toContain("Higher failure and abort rates are explicitly acceptable");
      expect(readBrief(t.cfg, "DemoManifold")!.DesignFreedom).toBe(5);
    });

    it("treats an old brief without DesignFreedom as 4 (default) in memory and never rewrites it (BriefSha256 stays valid)", async () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const briefPath = path.join(t.root, "src/projects/DemoManifold/.control-room/project_brief.json");
      const before = fs.readFileSync(briefPath, "utf8");
      expect(before).not.toContain("DesignFreedom");
      expect(schemas.validate("project-brief.schema.json", JSON.parse(before))).toEqual([]);
      const { lock } = await signOff(t.cfg, schemas, "DemoManifold", "engineer");
      expect(lock).not.toHaveProperty("DesignFreedom");
      const old = readBrief(t.cfg, "DemoManifold")!;
      expect(old.DesignFreedom).toBeUndefined();
      expect(renderAgentBrief(t.cfg, old)).toContain("**Level 4 of 5 — Open exploration.**");
      expect(fs.readFileSync(briefPath, "utf8")).toBe(before);
      expect(checkLock(t.cfg, "DemoManifold", null, null).briefChangedSinceSignOff).toBe(false);
    });
  });

  describe("Budget time / RAM / disk limits (WP 7.5.5)", () => {
    const base = () => ({ ...emptyBrief("NewPart"), ProblemStatement: "Duct" });

    it("accepts absent or positive finite limits and rejects zero, negative and non-finite values", () => {
      expect(semanticProblems(base())).toEqual([]);
      for (const key of ["MaxWallTimeHours", "MaxRamGb", "MaxDiskUsageGb"] as const) {
        for (const ok of [0.5, 1, 48, null, undefined]) {
          const b = base();
          expect(semanticProblems({ ...b, Budget: { ...b.Budget, [key]: ok } })).toEqual([]);
        }
        for (const bad of [0, -1, Number.NaN, Number.POSITIVE_INFINITY, "12" as unknown as number]) {
          const b = base();
          expect(semanticProblems({ ...b, Budget: { ...b.Budget, [key]: bad } })).toEqual([expect.stringMatching(new RegExp(`^Budget\\.${key}: must be a number > 0`))]);
        }
      }
    });

    it("renders the limits with the agent's planning responsibility and writes them schema-valid", () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const brief = readBrief(t.cfg, "DemoManifold")!;
      const res = writeBrief(t.cfg, schemas, "DemoManifold", {
        ...brief, Budget: { ...brief.Budget, MaxWallTimeHours: 36, MaxRamGb: 48, MaxDiskUsageGb: 200 }
      });
      expect(res.problems).toEqual([]);
      const md = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
      expect(md).toContain("total time 36 h (`MaxWallTimeHours`, cumulative across `--resume`)");
      expect(md).toContain("RAM 48 GB (`MaxRamGb`)");
      expect(md).toContain("disk 200 GB (`MaxDiskUsageGb`)");
      expect(md).toContain("`TimeoutSeconds`");
      expect(md).toContain("`ArtifactJanitor` is not enforced");
      expect(md).toContain("`WallTimeLimitExceeded` / `RamLimitExceeded` / `DiskLimitExceeded`");
      expect(md).not.toMatch(/\{\{/);
      const saved = readBrief(t.cfg, "DemoManifold")!;
      expect(saved.Budget).toMatchObject({ MaxWallTimeHours: 36, MaxRamGb: 48, MaxDiskUsageGb: 200 });
      expect(schemas.validate("project-brief.schema.json", JSON.parse(fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/project_brief.json"), "utf8")))).toEqual([]);
    });

    it("keeps the budget line unchanged for briefs without limits and refuses to write an invalid limit", () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const brief = readBrief(t.cfg, "DemoManifold")!;
      expect(renderAgentBrief(t.cfg, brief)).not.toContain("Hard limits:");
      const briefPath = path.join(t.root, "src/projects/DemoManifold/.control-room/project_brief.json");
      const before = fs.readFileSync(briefPath, "utf8");
      const res = writeBrief(t.cfg, schemas, "DemoManifold", { ...brief, Budget: { ...brief.Budget, MaxRamGb: 0 } });
      expect(res.problems).toEqual(expect.arrayContaining([expect.stringMatching(/^Budget\.MaxRamGb:/)]));
      expect(fs.readFileSync(briefPath, "utf8")).toBe(before);
    });

    it("surfaces a resource StopReason of a run (run-info.json) in the run data for the Control Room", () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const dir = path.join(t.root, "results/DemoManifold/workflow/opt");
      fs.writeFileSync(path.join(dir, "run-info.json"), JSON.stringify({
        Status: "aborted", StopReason: "WallTimeLimitExceeded", StopMessage: "[BUDGET] WallTimeLimitExceeded: 2 h measured, limit 2 h.", ElapsedWallTimeSeconds: 7200
      }));
      const run = loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt");
      expect(run.stop).toEqual({ reason: "WallTimeLimitExceeded", message: "[BUDGET] WallTimeLimitExceeded: 2 h measured, limit 2 h.", elapsedWallTimeSeconds: 7200, source: "run-info.json" });
      fs.writeFileSync(path.join(dir, "run-info.json"), JSON.stringify({ Status: "running" }));
      expect(loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt").stop ?? null).toBeNull();
    });
  });

  describe("Printer section and structural template (WP 7.5.4)", () => {
    const base = () => ({ ...emptyBrief("NewPart"), ProblemStatement: "Bracket" });

    it("StructuralFem preselects the Fem template presets: FEM StandardFine, no CFD preset", () => {
      const b = emptyBrief("Bracket", "StructuralFem");
      expect(templateFor("StructuralFem").key).toBe("Fem");
      expect(b.Presets.Fem).toBe("Fem:StaticLinear:StandardFine");
      expect(b.Presets.Simulation ?? null).toBeNull();
      expect(emptyBrief("Duct", "InternalCfd").Presets).toMatchObject({ Simulation: "Internal3D:Turbulent:StandardFine" });
      expect(emptyBrief("Duct", "InternalCfd").Presets.Fem).toBeUndefined();
    });

    it("a brief without Printer stays valid and renders printer-independent; values are validated when set", () => {
      expect(semanticProblems(base())).toEqual([]);
      expect(renderPrinter(undefined)).toContain("printer-independent");
      expect(semanticProblems({ ...base(), Printer: { Process: "FDM", LineWidthMm: 0.42, BuildVolumeMm: { X: 256, Y: 256, Z: 256 }, BuildDirection: "+Z" } })).toEqual([]);
      expect(semanticProblems({ ...base(), Printer: { LineWidthMm: 0, NozzleDiameterMm: -1, MinThicknessMm: Number.NaN } })).toEqual([
        expect.stringMatching(/^Printer\.NozzleDiameterMm:/), expect.stringMatching(/^Printer\.LineWidthMm:/), expect.stringMatching(/^Printer\.MinThicknessMm:/)
      ]);
      expect(semanticProblems({ ...base(), Printer: { Process: "SLA", BuildVolumeMm: { X: 100, Y: 0, Z: 100 }, BuildDirection: "up" } })).toEqual([
        expect.stringMatching(/^Printer\.Process:/), expect.stringMatching(/^Printer\.BuildVolumeMm\.Y:/), expect.stringMatching(/^Printer\.BuildDirection:/)
      ]);
    });

    it("renders {{Printer}} with the copied preset values and the joint rules, writes it schema-valid and never locks it", async () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const printer = printerFromPreset(PRINTER_CATALOG.find(p => p.Id === "catalog:eos-m290")!);
      const brief = { ...readBrief(t.cfg, "DemoManifold")!, Printer: printer, Presets: { ...readBrief(t.cfg, "DemoManifold")!.Presets, Material: "PLA_FDM_Z" } };
      const res = writeBrief(t.cfg, schemas, "DemoManifold", brief);
      expect(res.problems).toEqual([]);
      const md = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
      expect(md).not.toMatch(/\{\{/);
      expect(md).toContain("## Printer");
      expect(md).toContain("- **Preset (values copied into this brief):** EOS M 290 (LPBF)");
      expect(md).toContain("- **Printing process:** Metal LPBF (laser powder bed fusion) (`MetalLPBF`)");
      expect(md).toContain("- **Build volume:** 250 × 250 × 325 mm");
      expect(md).toContain("- **Build direction:** `+Z`");
      expect(md).toContain("PLA_FDM_Z is a polymer");
      expect(md).toContain("write the printing process, line width, minimum thickness and build direction into it");
      expect(md).toContain("treat the joint faces as fixed interfaces of each piece");
      expect(md).toContain("as loads to **each** piece");
      const stored = JSON.parse(fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/project_brief.json"), "utf8"));
      expect(stored.Printer).toEqual({ PresetName: "EOS M 290 (LPBF)", Process: "MetalLPBF", LineWidthMm: 0.1, MinThicknessMm: 0.4, BuildVolumeMm: { X: 250, Y: 250, Z: 325 }, BuildDirection: "+Z" });
      const { lock, problems } = await signOff(t.cfg, schemas, "DemoManifold", "engineer");
      expect(problems).toEqual([]);
      expect(lock).not.toHaveProperty("Printer");
    });

    it("an emptied printer section is removed instead of stored as {}", () => {
      const t = makeTestRepo(); cleanup = t.cleanup;
      const schemas = new SchemaRegistry(t.cfg.schemasDir);
      const res = writeBrief(t.cfg, schemas, "DemoManifold", { ...readBrief(t.cfg, "DemoManifold")!, Printer: { PresetName: null, Process: null, BuildVolumeMm: null } });
      expect(res.problems).toEqual([]);
      expect(readBrief(t.cfg, "DemoManifold")).not.toHaveProperty("Printer");
      expect(fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8")).toContain("design the part printer-independent");
    });
  });
});
