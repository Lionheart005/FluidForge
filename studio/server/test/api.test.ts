import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { setTopLevel } from "../src/operational.js";
import { parseResultsCsv, toVariantRows } from "../src/runs.js";
import { makeTestRepo } from "./helpers.js";

describe("Control Room API (createApp against a temporary fixture repository)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });

  it("lists projects, overview, run data, pipeline and prompts", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const projects = await json(await app.request("/api/projects"));
    expect(projects.body.map((p: any) => p.name)).toEqual(["DemoManifold"]);
    expect(projects.body[0]).toMatchObject({ hasBrief: true, hasLock: false, hasLogbook: true, hasDesignSummary: true, hasLocalResults: true });

    const overview = await json(await app.request("/api/projects/DemoManifold/overview"));
    expect(overview.body).toMatchObject({
      specVersion: "v3", outcome: "NoSignificantImprovement", resultGrade: "Exploration", runState: "PausedForApproval",
      hasInspection: true, hasDesignSummary: true
    });

    const run = await json(await app.request("/api/projects/DemoManifold/run?dir=workflow/opt"));
    expect(run.body.rows).toHaveLength(49);
    expect(run.body.rows[0]).toMatchObject({ id: "Gen0_Var0", status: "Baseline", specVersion: "v3" });
    expect(run.body.columns.parameters).toEqual(["InletRadiusMm", "BranchAngleDeg", "WallThicknessMm"]);
    expect(run.body.rows.find((r: any) => r.id === "Gen1_Var1").thumbnail).toBe("workflow/opt/thumbnails/Gen1_Var1.png");

    const pipeline = await json(await app.request("/api/projects/DemoManifold/pipeline"));
    expect(pipeline.body.graph.Nodes.map((n: any) => n.Id)).toEqual(["opt", "select_top3", "validate"]);
    expect(pipeline.body.nodeDetails.select_top3.approvalPending).toBe(true);

    const prompts = await json(await app.request("/api/projects/DemoManifold/prompts?dir=workflow/opt&note=Check%20the%20junctions"));
    expect(prompts.body.initial).toContain("src/projects/DemoManifold/.control-room/AGENT_BRIEF.md");
    expect(prompts.body.refinement).toContain("49 evaluations");
    expect(prompts.body.refinement).toContain("WallThicknessMm");
    expect(prompts.body.refinement).toContain("Check the junctions");
  });

  it("refuses to launch while Core Integrity is red unless acknowledged; starts and stops via the injected launcher", async () => {
    const launched: string[][] = [];
    const t = makeTestRepo({ launcher: (cmd, args) => { launched.push([cmd, ...args]); return 999999; }, builder: async () => ({ ok: true, exitCode: 0 }) });
    cleanup = t.cleanup;
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "fake");
    fs.writeFileSync(path.join(t.root, "src/FluidForge/Core/Gate.cs"), "// changed\n");
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });

    const refused = await json(await post("/api/projects/DemoManifold/control/start", { target: "local" }));
    expect(refused.status).toBe(409);
    expect(refused.body.error).toContain("Core Modified");
    expect(launched).toHaveLength(0);

    const started = await json(await post("/api/projects/DemoManifold/control/start", { target: "local", resume: true, acknowledgeCoreModified: true }));
    expect(started.status).toBe(200);
    expect(launched[0]).toEqual(["dotnet", path.join(t.cfg.stateDir, "bin", "DemoManifold", "FluidForge.dll"), "DemoManifold", "--resume"]);
    const stopped = await json(await post("/api/projects/DemoManifold/control/stop", {}));
    expect(stopped.body.running).toBe(false);
  });

  it("records approvals append-only and approves a HITL selection", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    const fp = "sha256:" + "3".repeat(64);
    const res = await json(await post("/api/projects/DemoManifold/approvals", { fingerprint: fp, specVersion: "v3", decision: "Acknowledge", by: "engineer" }));
    expect(res.body.Decisions).toHaveLength(2);
    expect(res.body.Decisions[1]).toMatchObject({ Fingerprint: fp, Decision: "Acknowledge", SpecVersion: "v3" });
    expect((await post("/api/projects/DemoManifold/approvals", { fingerprint: "nope", decision: "Approve" })).status).toBe(400);

    const sel = JSON.parse(fs.readFileSync(path.join(t.root, "results/DemoManifold/workflow/select_top3/selected_candidates.json"), "utf8"));
    const id = sel.Candidates[0].CandidateId;
    const approved = await json(await post("/api/projects/DemoManifold/hitl/approve", { step: "select_top3", candidateIds: [id] }));
    expect(approved.body.approved).toBe(1);
    const file = JSON.parse(fs.readFileSync(path.join(t.root, "results/DemoManifold/workflow/select_top3/approved_candidates.json"), "utf8"));
    expect(file.Approved).toBe(true);
    expect(file.Candidates.map((c: any) => c.CandidateId)).toEqual([id]);
  });

  it("edits operational keys surgically, keeping comments, and warns about spec-relevant changes", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    const preview = await json(await post("/api/projects/DemoManifold/operational/preview", { MaxIterations: 12, PresetTier: "FastAndDirty" }));
    expect(preview.body.changes).toEqual([
      { key: "MaxIterations", before: "6", after: "12" },
      { key: "Preset", before: "Internal3D:Turbulent:StandardFine", after: "Internal3D:Turbulent:FastAndDirty" }
    ]);
    expect(preview.body.warnings.join(" ")).toContain("requirement relaxed");
    await post("/api/projects/DemoManifold/operational/apply", { MaxIterations: 12 });
    const text = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/simulation.json"), "utf8");
    expect(text).toContain("\"MaxIterations\": 12");
    expect(text).toContain("// Optimizer budget belongs to the project");
    expect(setTopLevel('{\n  "$schema": "x"\n}', "VariantsPerIteration", "4")).toBe('{\n  "$schema": "x",\n  "VariantsPerIteration": 4\n}');
    expect(setTopLevel('{\n  "$schema": "x",\n  "A": 1\n}', "B", "2")).toBe('{\n  "$schema": "x",\n  "B": 2,\n  "A": 1\n}');
    expect(setTopLevel('{ "A": 1 }', "B", "2")).toBe('{\n  "B": 2, "A": 1 }');
    expect((await post("/api/projects/DemoManifold/operational/preview", { MaxIterations: 0 })).status).toBe(400);
  });

  it("serves only whitelisted files, blocks traversal and sandboxes agent SVGs", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const ok = await app.request("/api/projects/DemoManifold/file?rel=inspection/inspection-sheet.png");
    expect(ok.status).toBe(200);
    expect(ok.headers.get("Content-Type")).toBe("image/png");
    expect((await app.request("/api/projects/DemoManifold/file?rel=../../src/FluidForge/Core/Gate.cs")).status).toBe(400);
    expect((await app.request("/api/projects/DemoManifold/file?scope=project&rel=project.json")).status).toBe(403);
    const svg = await app.request("/api/projects/DemoManifold/file?scope=project&rel=.control-room/logbook/media/convergence.svg");
    expect(svg.status).toBe(200);
    expect(svg.headers.get("Content-Security-Policy")).toContain("sandbox");
    expect((await app.request("/api/projects/..%2F..%2Fetc/overview")).status).toBe(400);
  });

  it("lists individual inspection views and parameter strips for the pre-flight (WP 7.5.3), legacy renders included", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const dir = path.join(t.root, "results/DemoManifold/inspection");
    const legacy = await json(await app.request("/api/projects/DemoManifold/preflight"));
    expect(legacy.body.designFreedom).toBe(4);
    expect(legacy.body.inspection.sheet).toBe("inspection/inspection-sheet.png");
    expect(legacy.body.inspection.views).toEqual([]);
    expect(legacy.body.inspection.parameterStrips).toEqual([]);

    // Fallback without a Views manifest: existing view_*.png files in canonical order (symlinks rejected).
    const png = fs.readFileSync(path.join(dir, "inspection-sheet.png"));
    for (const f of ["view_side.png", "view_top.png", "param_WallThicknessMm.png"]) fs.writeFileSync(path.join(dir, f), png);
    fs.symlinkSync(path.join(dir, "inspection-sheet.png"), path.join(dir, "view_iso.png"));
    const found = await json(await app.request("/api/projects/DemoManifold/preflight"));
    expect(found.body.inspection.views).toEqual([
      { id: "top", label: "Top view", path: "inspection/view_top.png" },
      { id: "side", label: "Side view", path: "inspection/view_side.png" }
    ]);

    // Manifest: only existing plain regular files inside inspection/ are returned (traversal & symlinks ignored).
    const summaryPath = path.join(dir, "inspection-summary.json");
    const summary = { ...(JSON.parse(fs.readFileSync(summaryPath, "utf8")) as object),
      Views: [{ Id: "side", Label: "Side view", File: "view_side.png" }, { Id: "front", Label: "Front view", File: "view_front.png" },
              { Id: "iso", Label: "Symlink view", File: "view_iso.png" },
              { Id: "evil", Label: "x", File: "../../../src/projects/DemoManifold/project.json" }, { Id: "top", Label: "Top view", File: "view_top.png" }],
      ParameterStrips: [{ Parameter: "WallThicknessMm", Unit: "mm", File: "param_WallThicknessMm.png" },
                        { Parameter: "Missing", Unit: null, File: "param_Missing.png" }, { Parameter: "Evil", File: "../x.png" }] };
    fs.writeFileSync(summaryPath, JSON.stringify(summary));
    const res = await json(await app.request("/api/projects/DemoManifold/preflight"));
    expect(res.body.inspection.views.map((v: any) => v.id)).toEqual(["side", "top"]);
    expect(res.body.inspection.parameterStrips).toEqual([{ parameter: "WallThicknessMm", unit: "mm", path: "inspection/param_WallThicknessMm.png" }]);
    for (const p of [...res.body.inspection.views.map((v: any) => v.path), res.body.inspection.parameterStrips[0].path]) {
      const served = await app.request(`/api/projects/DemoManifold/file?rel=${encodeURIComponent(p)}`);
      expect(served.status).toBe(200);
      expect(served.headers.get("Content-Type")).toBe("image/png");
    }
    expect((await app.request("/api/projects/DemoManifold/file?rel=inspection/../../../src/projects/DemoManifold/project.json")).status).toBe(400);
  });

  it("parses results.csv rows including older files without SpecVersion", () => {
    const csv = parseResultsCsv("Iteration;Variant;A;Fitness;StlPath;MeshPath;SimulationFailed;Disqualified;Feasible;FailedStage;FidelityLevel;Obj_Drag;Con_Stress_Margin;ResultGrade\n1;2;0.5;3.1;m.stl;;0;0;0;PostConstraint;High;1.2;-4;Exploration\n");
    const { rows, columns } = toVariantRows(csv, ["A"], () => null);
    expect(columns).toEqual({ parameters: ["A"], objectives: ["Drag"], constraints: ["Stress"], metrics: [] });
    expect(rows[0]).toMatchObject({ id: "Gen1_Var2", status: "Infeasible", specVersion: null, objectives: { Drag: 1.2 }, constraints: { Stress: -4 } });
  });
});
