import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import type { CommandRunner } from "../src/sync/transports.js";
import { makeTestRepo } from "./helpers.js";

/** K3: "New project" runs FluidForge --new-project; templates are read-only in the Control Room. */
describe("new project from a template; templates are read-only (K3)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });
  const okBuild = async () => ({ ok: true, exitCode: 0 });

  /** Stands in for the real CLI (covered by NewProjectCommandTests in .NET): creates the folder like it would. */
  const fakeCli = (calls: string[][], projectsDir: () => string): CommandRunner => async (cmd, args) => {
    calls.push([cmd, ...args]);
    const name = args[args.indexOf("--new-project") + 1];
    fs.mkdirSync(path.join(projectsDir(), name), { recursive: true });
    fs.writeFileSync(path.join(projectsDir(), name, `${name}Project.cs`), "// generated\n");
    return { stdout: `[SYSTEM] Created src/projects/${name}/\n`, stderr: "" };
  };

  function setup(overrides: Parameters<typeof makeTestRepo>[0] = {}) {
    const calls: string[][] = [];
    let projectsDir = "";
    const t = makeTestRepo({ builder: okBuild, cliRunner: fakeCli(calls, () => projectsDir), ...overrides });
    projectsDir = t.cfg.projectsDir;
    fs.mkdirSync(path.join(t.cfg.projectsDir, "_Template3D"), { recursive: true });
    fs.writeFileSync(path.join(t.cfg.projectsDir, "_Template3D", "MyProjectProject.cs"), "// template\n");
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "built");
    cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    return { t, app, post, calls };
  }

  it("creates the project with the CLI command and opens an unsaved brief with the chosen intent", async () => {
    const { t, app, post, calls } = setup();
    const templates = await json(await app.request("/api/templates"));
    expect(templates.body.templates.map((x: any) => x.key)).toEqual(["3D"]);
    expect(templates.body.templateForIntent.External3D).toBe("3D");

    const created = await json(await post("/api/projects", { name: "Propeller", template: "3D" }));
    expect(created.status).toBe(201);
    expect(calls).toEqual([["dotnet", t.cfg.appDll, "--new-project", "Propeller", "--template", "3D"]]);

    const projects = await json(await app.request("/api/projects"));
    expect(projects.body.map((p: any) => p.name)).toEqual(["DemoManifold", "Propeller"]);

    const brief = await json(await app.request("/api/projects/Propeller/brief?intent=External3D"));
    expect(brief.body.saved).toBe(false);
    expect(brief.body.brief.PhysicsIntent).toBe("External3D");
    expect(brief.body.brief.Presets.Simulation).toBe("External3D:Turbulent:StandardFine");
  });

  it("WP 7.5.4: offers the structural Fem template and maps StructuralFem to it without a CFD preset", async () => {
    const { t, app, post, calls } = setup();
    fs.mkdirSync(path.join(t.cfg.projectsDir, "_TemplateFem"), { recursive: true });
    fs.writeFileSync(path.join(t.cfg.projectsDir, "_TemplateFem", "MyFemProjectProject.cs"), "// template\n");
    const templates = await json(await app.request("/api/templates"));
    expect(templates.body.templates.map((x: any) => x.key)).toEqual(["3D", "Fem"]);
    expect(templates.body.templateForIntent.StructuralFem).toBe("Fem");
    expect(templates.body.templates.find((x: any) => x.key === "Fem")).toMatchObject({ simulationPreset: "", femPreset: "Fem:StaticLinear:StandardFine" });

    expect((await post("/api/projects", { name: "Bracket", template: "Fem" })).status).toBe(201);
    expect(calls).toEqual([["dotnet", t.cfg.appDll, "--new-project", "Bracket", "--template", "Fem"]]);
    const brief = await json(await app.request("/api/projects/Bracket/brief?intent=StructuralFem"));
    expect(brief.body.brief.PhysicsIntent).toBe("StructuralFem");
    expect(brief.body.brief.Presets.Fem).toBe("Fem:StaticLinear:StandardFine");
    expect(brief.body.brief.Presets.Simulation).toBeUndefined();
  });

  it("refuses invalid names, unknown templates and existing folders (case-insensitive) without running the CLI", async () => {
    const { post, calls } = setup();
    expect((await post("/api/projects", { name: "has-hyphen", template: "3D" })).status).toBe(400);
    expect((await post("/api/projects", { name: "_TemplateX", template: "3D" })).status).toBe(400);
    expect((await post("/api/projects", { name: "Propeller", template: "Nope" })).status).toBe(400);
    expect((await post("/api/projects", { name: "demomanifold", template: "3D" })).status).toBe(409);
    expect(calls).toHaveLength(0);
  });

  it("creates nothing when the build or the CLI fails", async () => {
    const failingBuild = setup({ builder: async () => ({ ok: false, exitCode: 1 }) });
    expect((await failingBuild.post("/api/projects", { name: "Propeller", template: "3D" })).status).toBe(422);
    expect(failingBuild.calls).toHaveLength(0);
    cleanup();

    const failingCli = setup({ cliRunner: async () => { throw Object.assign(new Error("exit 1"), { stdout: "", stderr: "[ERROR] Template folder missing" }); } });
    const res = await json(await failingCli.post("/api/projects", { name: "Propeller", template: "3D" }));
    expect(res.status).toBe(422);
    expect(res.body.error).toContain("Template folder missing");
  });

  it("never lists a template and answers brief, sign-off and launch on a template with 409", async () => {
    const { t, app, post } = setup();
    expect((await json(await app.request("/api/projects"))).body.map((p: any) => p.name)).not.toContain("_Template3D");
    const put = await app.request("/api/projects/_Template3D/brief", { method: "PUT", body: "{}", headers: { "Content-Type": "application/json" } });
    expect(put.status).toBe(409);
    expect((await json(put)).body.error).toContain("read-only");
    expect((await post("/api/projects/_Template3D/signoff", {})).status).toBe(409);
    expect((await post("/api/projects/_Template3D/control/start", { target: "local", acknowledgeCoreModified: true })).status).toBe(409);
    expect(fs.existsSync(path.join(t.cfg.projectsDir, "_Template3D", ".control-room"))).toBe(false);
  });
});
