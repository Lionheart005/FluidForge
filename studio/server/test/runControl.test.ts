import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { startRun } from "../src/runControl.js";
import { localDeployHash } from "../src/sync/deployHash.js";
import type { CommandRunner } from "../src/sync/transports.js";
import { makeTestRepo } from "./helpers.js";

/** K1: a launch runs exactly the code the Control Room checked -- locally by building first, on a server by hash. */
describe("run control: launch runs the checked code (K1)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  /** A builder that "compiles" by writing the current project source into the DLL, so the snapshot shows what ran. */
  const fakeBuild = (calls: string[], ok = true) => async (cfg: { appDll: string; repoRoot: string }, logFile: string) => {
    calls.push("build");
    fs.appendFileSync(logFile, "fake dotnet build output\n");
    if (ok) {
      fs.mkdirSync(path.dirname(cfg.appDll), { recursive: true });
      fs.writeFileSync(cfg.appDll, fs.readFileSync(path.join(cfg.repoRoot, "src/projects/DemoManifold/DemoManifold.cs")));
    }
    return { ok, exitCode: ok ? 0 : 1 };
  };

  it("builds before a local launch and starts a private copy of the new build", async () => {
    const calls: string[] = [];
    const launched: string[][] = [];
    const t = makeTestRepo({
      builder: fakeBuild(calls),
      launcher: (cmd, args) => { calls.push("launch"); launched.push([cmd, ...args]); return 999999; }
    });
    cleanup = t.cleanup;
    const src = path.join(t.root, "src/projects/DemoManifold/DemoManifold.cs");
    fs.mkdirSync(path.dirname(src), { recursive: true });
    fs.writeFileSync(src, "// version 1\n");
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "stale build of an older version");

    const status = await startRun(t.cfg, "DemoManifold", { target: "local", resume: false });
    expect(calls).toEqual(["build", "launch"]);
    const dll = launched[0][1];
    expect(dll).toBe(path.join(t.cfg.stateDir, "bin", "DemoManifold", "FluidForge.dll"));
    expect(fs.readFileSync(dll, "utf8")).toBe("// version 1\n");
    expect(status.logTail.join("\n")).toContain("dotnet build");
    expect(status.logTail.join("\n")).toContain("fake dotnet build output");

    // A later build (here: of a changed project) must not touch the binaries of the run that is already going.
    fs.writeFileSync(src, "// version 2\n");
    await fakeBuild([])(t.cfg, path.join(t.root, "other.log"));
    expect(fs.readFileSync(dll, "utf8")).toBe("// version 1\n");
  });

  it("starts nothing when the build fails", async () => {
    const calls: string[] = [];
    const t = makeTestRepo({ builder: fakeBuild(calls, false), launcher: () => { calls.push("launch"); return 1; } });
    cleanup = t.cleanup;
    await expect(startRun(t.cfg, "DemoManifold", { target: "local", resume: false })).rejects.toMatchObject({ status: 422 });
    expect(calls).toEqual(["build"]);
    expect(fs.readFileSync(path.join(t.cfg.stateDir, "runs", "DemoManifold.log"), "utf8")).toContain("build failed");
  });

  /** Fake ssh: answers `sim-runner.sh hash` with `serverHash` and records the commands it was asked to run. */
  const fakeSsh = (serverHash: string, commands: string[]): CommandRunner => async (_cmd, args) => {
    const remote = args.at(-1) ?? "";
    commands.push(remote);
    return { stdout: remote.endsWith("sim-runner.sh hash") ? `${serverHash}\n` : "started\n", stderr: "" };
  };

  it("refuses a server start when the server's deploy hash differs from the local tree", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const commands: string[] = [];
    const err = await startRun(t.cfg, "DemoManifold", { target: "server", server: "gpu1", resume: false }, undefined, fakeSsh("0123456789abcdef", commands))
      .catch(e => e);
    expect(err.status).toBe(409);
    expect(err.message).toContain("sim.ps1 deploy");
    expect(commands.some(c => c.includes(" start"))).toBe(false);

    const unknown = await startRun(t.cfg, "DemoManifold", { target: "server", server: "gpu1", resume: false }, undefined, fakeSsh("unknown", [])).catch(e => e);
    expect(unknown.status).toBe(409);
  });

  it("starts on the server when the hashes match; a resume with a different hash continues with a logged warning", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const local = localDeployHash(t.root, false);
    const commands: string[] = [];
    await startRun(t.cfg, "DemoManifold", { target: "server", server: "gpu1", resume: false }, undefined, fakeSsh(local, commands));
    expect(commands.at(-1)).toContain("SIM_PROJECT='DemoManifold' bash scripts/sim-runner.sh start");

    const resumed: string[] = [];
    const status = await startRun(t.cfg, "DemoManifold", { target: "server", server: "gpu1", resume: true }, undefined, fakeSsh("0123456789abcdef", resumed));
    expect(resumed.at(-1)).toContain("sim-runner.sh resume");
    expect(status.logTail.join("\n")).toContain("WARNING Server gpu1 has deploy hash 0123456789abcdef");
  });
});
