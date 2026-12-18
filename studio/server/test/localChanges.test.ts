import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { git, makeTestRepo } from "./helpers.js";

/** K4: gitignored machine overrides and other gitignored projects are visible in the integrity badge. */
describe("machine overrides and other local projects (K4)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });

  function setup() {
    const t = makeTestRepo({ launcher: () => 999999, builder: async () => ({ ok: true, exitCode: 0 }) });
    cleanup = t.cleanup;
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "built");
    // As in the real repository: *.local.json and local projects are gitignored (SI-8).
    fs.appendFileSync(path.join(t.root, ".gitignore"), "*.local.json\nsrc/projects/*/\n!src/projects/DemoManifold/\n");
    git(t.root, "add", "-A"); git(t.root, "commit", "-q", "-m", "ignore local files");
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    // Pre-existing approvals of the fixture are adopted first, so only K4 findings remain.
    const ready = post("/api/projects/DemoManifold/register/adopt", {});
    const integrity = async () => { await ready; return (await json(await app.request("/api/projects/DemoManifold/integrity"))).body; };
    const put = (rel: string, text: string) => { fs.mkdirSync(path.dirname(path.join(t.root, rel)), { recursive: true }); fs.writeFileSync(path.join(t.root, rel), text); };
    return { t, post, integrity, put };
  }

  it("lists an active machine override amber; git alone would stay green", async () => {
    const { integrity, put } = setup();
    expect((await integrity()).status).toBe("verified");
    put("config/simulation.local.json", "// my workstation\n{ \"MpiCores\": 4, \"OpenFoamPath\": \"/opt/of\" }\n");
    const r = await integrity();
    expect(r.modified).toEqual([]);
    expect(r.status).toBe("attention");
    expect(r.findings).toEqual([expect.objectContaining({ severity: "warn", kind: "override", title: "Machine override active", path: "config/simulation.local.json" })]);
    expect(r.findings[0].detail).toContain("MpiCores, OpenFoamPath");
  });

  it("a machine override of a gate is red and blocks launch until acknowledged", async () => {
    const { integrity, put, post } = setup();
    put("src/projects/DemoManifold/solvers/openfoam.local.json", "{ \"MinLayerCoveragePercent\": 20 }");
    put("config/simulation.local.json", "{ \"Stages\": [ { \"Id\": \"cfd\", \"Gate\": { \"MaxValue\": 9 } } ] }");
    const r = await integrity();
    expect(r.status).toBe("modified");
    expect(r.findings.map((f: any) => [f.title, f.path])).toEqual([
      ["Machine override changes a gate", "config/simulation.local.json"],
      ["Machine override changes a gate", "src/projects/DemoManifold/solvers/openfoam.local.json"]
    ]);
    expect(r.findings[1].detail).toContain("MinLayerCoveragePercent");
    expect((await post("/api/projects/DemoManifold/control/start", { target: "local" })).status).toBe(409);
    expect((await post("/api/projects/DemoManifold/control/start", { target: "local", acknowledgeCoreModified: true })).status).toBe(200);
    await post("/api/projects/DemoManifold/control/stop", {});
  });

  it("an unreadable override is red", async () => {
    const { integrity, put } = setup();
    put("config/fem.local.json", "{ not json");
    expect((await integrity()).findings).toEqual([expect.objectContaining({ severity: "bad", title: "Machine override unreadable" })]);
  });

  it("changes in other gitignored projects are red until adopted; created and removed projects too", async () => {
    const { t, integrity, put, post } = setup();
    put("src/projects/OtherPump/OtherPumpProject.cs", "// v1\n");
    expect((await integrity()).status).toBe("verified"); // first sight: baseline

    put("src/projects/OtherPump/OtherPumpProject.cs", "// v2 -- an agent tuned the other project\n");
    const r = await integrity();
    expect(r.modified).toEqual([]); // invisible to git
    expect(r.findings).toEqual([expect.objectContaining({ severity: "bad", kind: "other-project", title: "Other local project changed", path: "src/projects/OtherPump/" })]);

    await post("/api/projects/DemoManifold/register/adopt", {});
    expect((await integrity()).status).toBe("verified");

    put("src/projects/NewFan/NewFanProject.cs", "// new\n");
    expect((await integrity()).findings.map((f: any) => f.title)).toEqual(["Other local project was created"]);
    await post("/api/projects/DemoManifold/register/adopt", {});
    fs.rmSync(path.join(t.root, "src/projects/NewFan"), { recursive: true, force: true });
    expect((await integrity()).findings.map((f: any) => f.title)).toEqual(["Other local project was removed"]);
  });
});
