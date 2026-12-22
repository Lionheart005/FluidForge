import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { coreIntegrity } from "../src/git.js";
import { listProjects, projectDir, projectRelPrefix } from "../src/projects.js";
import type { CommandRunner } from "../src/sync/transports.js";
import { git, makeTestRepo } from "./helpers.js";

/** SI-10: the optional second project root src/projects-private/ next to src/projects/. */
describe("optional second project root src/projects-private/ (SI-10)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });
  const okBuild = async () => ({ ok: true, exitCode: 0 });

  function setup(overrides: Parameters<typeof makeTestRepo>[0] = {}) {
    const t = makeTestRepo(overrides);
    cleanup = t.cleanup;
    const put = (rel: string, text = "{}") => { const f = path.join(t.root, rel); fs.mkdirSync(path.dirname(f), { recursive: true }); fs.writeFileSync(f, text); };
    return { t, put, app: createApp(t.cfg) };
  }

  it("works unchanged without a private root", () => {
    const { t } = setup();
    expect(t.cfg.privateProjectsDir).toBe(path.join(t.root, "src", "projects-private"));
    expect(fs.existsSync(t.cfg.privateProjectsDir)).toBe(false);
    expect(listProjects(t.cfg).map(p => p.name)).toEqual(["DemoManifold"]);
    expect(projectDir(t.cfg, "DemoManifold")).toBe(path.join(t.cfg.projectsDir, "DemoManifold"));
    expect(projectRelPrefix(t.cfg, "DemoManifold")).toBe("src/projects/DemoManifold/");
    // a not yet existing project still resolves into the public root (new projects)
    expect(projectDir(t.cfg, "Brand_New")).toBe(path.join(t.cfg.projectsDir, "Brand_New"));
  });

  it("lists and resolves projects of both roots; templates and build folders are skipped", async () => {
    const { t, put, app } = setup();
    put("src/projects-private/Secret/project.json", "{}");
    put("src/projects-private/Secret/design_summary.md", "# private summary\n");
    put("src/projects-private/_TemplateX/x.cs", "//");
    put("src/projects-private/bin/x.dll", "x");
    expect(listProjects(t.cfg).map(p => p.name)).toEqual(["DemoManifold", "Secret"]);
    expect(projectDir(t.cfg, "Secret")).toBe(path.join(t.cfg.privateProjectsDir, "Secret"));
    expect(projectRelPrefix(t.cfg, "Secret")).toBe("src/projects-private/Secret/");

    const projects = await json(await app.request("/api/projects"));
    expect(projects.body.map((p: any) => p.name)).toEqual(["DemoManifold", "Secret"]);
    expect(projects.body.find((p: any) => p.name === "Secret")).toMatchObject({ hasDesignSummary: true, hasBrief: false });

    const brief = await json(await app.request("/api/projects/Secret/brief?intent=External3D"));
    expect(brief.status).toBe(200);
    expect(brief.body.saved).toBe(false);
    const summary = await json(await app.request("/api/projects/Secret/results/summary"));
    expect(summary.body.summary.sourcePath).toBe("src/projects-private/Secret/design_summary.md");
  });

  it("fails fast when a project name exists in both roots (case-insensitive)", async () => {
    const { t, put, app } = setup();
    put("src/projects-private/demomanifold/project.json", "{}");
    expect(() => projectDir(t.cfg, "DemoManifold")).toThrow(/collision/i);
    expect(() => listProjects(t.cfg)).toThrow(/collision/i);
    const list = await json(await app.request("/api/projects"));
    expect(list.status).toBe(409);
    expect(list.body.error).toContain("src/projects-private/");
    expect((await app.request("/api/projects/DemoManifold/integrity")).status).toBe(409);
  });

  it("the Core Integrity check allows exactly the project's own folder in either root", async () => {
    const { t, put } = setup();
    put("src/projects-private/Secret/Gen.cs", "// agent code");
    put("src/projects-private/Other/Gen.cs", "// other private project");
    put("src/projects/Sibling/x.json");
    const r = await coreIntegrity(t.root, "Secret", null, "src/projects-private/Secret/");
    expect(r.allowedPrefix).toBe("src/projects-private/Secret/");
    expect(r.modified.map(m => [m.path, m.area])).toEqual([["src/projects-private/Other/Gen.cs", "other-project"], ["src/projects/Sibling/x.json", "other-project"]]);
    // default prefix stays src/projects/<name>/
    expect((await coreIntegrity(t.root, "DemoManifold", null)).allowedPrefix).toBe("src/projects/DemoManifold/");
  });

  it("other gitignored projects of the private root are watched; the project itself is not 'other'", async () => {
    const { t, put, app } = setup();
    fs.appendFileSync(path.join(t.root, ".gitignore"), "src/projects-private/\n*.local.json\n");
    git(t.root, "add", "-A"); git(t.root, "commit", "-q", "-m", "ignore private root");
    const post = (url: string) => app.request(url, { method: "POST", body: "{}", headers: { "Content-Type": "application/json" } });
    put("src/projects-private/PrivOne/PrivOne.cs", "// v1");
    await post("/api/projects/DemoManifold/register/adopt");
    const integrity = async () => (await json(await app.request("/api/projects/DemoManifold/integrity"))).body;
    expect((await integrity()).status).toBe("verified"); // first sight = baseline
    put("src/projects-private/PrivOne/PrivOne.cs", "// v2 changed by an agent");
    const r = await integrity();
    expect(r.modified).toEqual([]); // invisible to git
    expect(r.findings).toEqual([expect.objectContaining({ severity: "bad", kind: "other-project", title: "Other local project changed", path: "src/projects-private/PrivOne/" })]);

    // machine overrides inside a private project are found, too
    put("src/projects-private/Mine/solvers/openfoam.local.json", "{ \"MinLayerCoveragePercent\": 20 }");
    const mine = await json(await app.request("/api/projects/Mine/integrity"));
    expect(mine.body.findings.find((f: any) => f.kind === "override")).toMatchObject({ path: "src/projects-private/Mine/solvers/openfoam.local.json" });
    expect(mine.body.allowedPrefix).toBe("src/projects-private/Mine/");
  });

  it("New project: private flag passes --private, creates in the private root and refuses a name of the other root", async () => {
    const calls: string[][] = [];
    const cli: CommandRunner = async (cmd, args) => {
      calls.push([cmd, ...args]);
      const name = args[args.indexOf("--new-project") + 1];
      const root = args.includes("--private") ? t.cfg.privateProjectsDir : t.cfg.projectsDir;
      fs.mkdirSync(path.join(root, name), { recursive: true });
      fs.writeFileSync(path.join(root, name, `${name}Project.cs`), "// generated\n");
      return { stdout: "ok\n", stderr: "" };
    };
    const { t, app } = setup({ builder: okBuild, cliRunner: cli });
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "built");
    const post = (body: unknown) => app.request("/api/projects", { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });

    expect((await post({ name: "Pub", template: "3D" })).status).toBe(201);
    expect(calls.at(-1)).toEqual(["dotnet", t.cfg.appDll, "--new-project", "Pub", "--template", "3D"]); // default: no flag
    const priv = await json(await post({ name: "Priv", template: "3D", private: true }));
    expect(priv.status).toBe(201);
    expect(calls.at(-1)).toEqual(["dotnet", t.cfg.appDll, "--new-project", "Priv", "--template", "3D", "--private"]);
    expect(fs.existsSync(path.join(t.cfg.privateProjectsDir, "Priv", "PrivProject.cs"))).toBe(true);
    expect(fs.existsSync(path.join(t.cfg.projectsDir, "Priv"))).toBe(false);

    const before = calls.length;
    const clashPublic = await json(await post({ name: "priv", template: "3D" }));
    expect(clashPublic.status).toBe(409);
    expect(clashPublic.body.error).toContain("src/projects-private/Priv/");
    const clashPrivate = await json(await post({ name: "PUB", template: "3D", private: true }));
    expect(clashPrivate.status).toBe(409);
    expect(calls.length).toBe(before); // the CLI is never run for a clash
    expect((await json(await app.request("/api/projects"))).body.map((p: any) => p.name)).toEqual(["DemoManifold", "Priv", "Pub"]);
  });
});
