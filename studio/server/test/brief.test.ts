import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { checkLock, emptyBrief, lockHash, readBrief, readLock, renderAgentBrief, signOff, writeBrief } from "../src/brief.js";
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
    // The brief asks for Fem VerificationFine; the run uses Standard for FemStatic.
    expect(check.presetChecks.find(p => p.role === "FEM")).toMatchObject({ ok: false, actual: ["Fem:StaticLinear:Standard"] });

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
});
