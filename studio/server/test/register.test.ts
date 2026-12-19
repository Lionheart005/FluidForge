import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { lockHash } from "../src/brief.js";
import { defaultStateDir, loadConfig } from "../src/config.js";
import { makeTestRepo } from "./helpers.js";

/**
 * K2 / E4 (b): projects have no git history (SI-8) and .control-room/ is in the agent's write area. The Control Room
 * records sign-offs and its own decisions in a register outside the repository and shows everything else red.
 */
describe("Control Room register of sign-offs and approvals (K2)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });

  function setup() {
    const t = makeTestRepo({ launcher: () => 999999, builder: async () => ({ ok: true, exitCode: 0 }) });
    cleanup = t.cleanup;
    fs.mkdirSync(path.dirname(t.cfg.appDll), { recursive: true });
    fs.writeFileSync(t.cfg.appDll, "built");
    const app = createApp(t.cfg);
    const post = (url: string, body: unknown) => app.request(url, { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    const integrity = async () => (await json(await app.request("/api/projects/DemoManifold/integrity"))).body;
    const approvals = path.join(t.root, "src/projects/DemoManifold/.control-room/approvals.json");
    return { t, app, post, integrity, approvals };
  }

  it("keeps its state outside the repository by default", () => {
    const repo = path.join(os.tmpdir(), "some-checkout", "FluidForge");
    const cfg = loadConfig({}, { repoRoot: repo });
    expect(cfg.stateDir).toBe(defaultStateDir(repo));
    expect(cfg.stateDir.startsWith(path.join(os.homedir(), ".fluidforge-studio") + path.sep)).toBe(true);
    expect(path.relative(repo, cfg.stateDir).startsWith("..")).toBe(true);
    expect(defaultStateDir(path.join(os.tmpdir(), "other", "FluidForge"))).not.toBe(cfg.stateDir);
  });

  it("shows pre-existing approvals amber until the engineer adopts them; then the badge is green", async () => {
    const { post, integrity } = setup();
    const before = await integrity();
    expect(before.status).toBe("attention");
    expect(before.findings).toEqual([expect.objectContaining({ severity: "warn", kind: "register" })]);
    expect(before.message).toMatch(/^Core Verified @ [0-9a-f]{7} · 1 note$/);

    const adopted = await json(await post("/api/projects/DemoManifold/register/adopt", {}));
    expect(adopted.body.status).toBe("verified");
    expect(adopted.body.findings).toEqual([]);
  });

  it("an approval written outside the Control Room is red and blocks launch; one written by the Control Room is not", async () => {
    const { post, integrity, approvals } = setup();
    await post("/api/projects/DemoManifold/register/adopt", {});

    const fp = "sha256:" + "4".repeat(64);
    expect((await post("/api/projects/DemoManifold/approvals", { fingerprint: fp, specVersion: "v3", decision: "Approve", by: "engineer" })).status).toBe(200);
    expect((await integrity()).status).toBe("verified");

    // An agent unlocks an ApprovalRequired run by writing approvals.json itself.
    const file = JSON.parse(fs.readFileSync(approvals, "utf8"));
    file.Decisions.push({ Fingerprint: "sha256:" + "5".repeat(64), SpecVersion: "v4", Decision: "Approve", TimestampUtc: "2026-12-18T10:00:00Z", By: "engineer" });
    fs.writeFileSync(approvals, JSON.stringify(file, null, 2));
    const red = await integrity();
    expect(red.status).toBe("modified");
    expect(red.message).toContain("Not Recorded — Review Required (1 red finding)");
    expect(red.findings).toEqual([expect.objectContaining({ severity: "bad", title: "Approval not recorded by the Control Room" })]);
    expect(red.findings[0].detail).toContain("Approve of v4");

    const refused = await json(await post("/api/projects/DemoManifold/control/start", { target: "local" }));
    expect(refused.status).toBe(409);
    expect((await post("/api/projects/DemoManifold/control/start", { target: "local", acknowledgeCoreModified: true })).status).toBe(200);
    await post("/api/projects/DemoManifold/control/stop", {});

    // Deleting a recorded decision is a change as well.
    file.Decisions = file.Decisions.filter((d: any) => d.Fingerprint !== fp);
    fs.writeFileSync(approvals, JSON.stringify(file, null, 2));
    expect((await integrity()).findings.map((f: any) => f.title)).toContain("Recorded decision removed from approvals.json");
  });

  it("detects a lock rewritten with a valid self-hash, and a restored older lock", async () => {
    const { t, post, integrity } = setup();
    await post("/api/projects/DemoManifold/register/adopt", {});
    expect((await post("/api/projects/DemoManifold/signoff", { by: "engineer" })).status).toBe(200);
    const lockFile = path.join(t.root, "src/projects/DemoManifold/.control-room/constraints_lock.json");
    const original = fs.readFileSync(lockFile, "utf8");
    expect((await integrity()).status).toBe("verified");

    // Relax a constraint and recompute the self-hash: the lock check alone would call this intact.
    const lock = JSON.parse(original);
    lock.Constraints[0].Limit = lock.Constraints[0].Limit * 2;
    lock.LockSha256 = lockHash(lock);
    fs.writeFileSync(lockFile, JSON.stringify(lock, null, 2));
    expect((await integrity()).findings.map((f: any) => f.title)).toEqual(["Lock not recorded by the Control Room"]);

    fs.writeFileSync(lockFile, original);
    expect((await integrity()).status).toBe("verified");

    // A second sign-off makes the first lock an older state: restoring it is not the current reference.
    await new Promise(r => setTimeout(r, 1100)); // SignedOffUtc has second resolution
    expect((await post("/api/projects/DemoManifold/signoff", { by: "engineer" })).status).toBe(200);
    expect((await integrity()).status).toBe("verified");
    fs.writeFileSync(lockFile, original);
    expect((await integrity()).findings.map((f: any) => f.title)).toEqual(["Lock not recorded by the Control Room"]);

    fs.rmSync(lockFile);
    expect((await integrity()).findings.map((f: any) => f.title)).toEqual(["Signed-off lock removed"]);
  });
});
