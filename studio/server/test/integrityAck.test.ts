import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { loadConfig } from "../src/config.js";
import { areaOf, attachFingerprints, committedFingerprint, coreIntegrity, isPlansPath, workingTreeFingerprint } from "../src/git.js";
import { ACK_FILE, applyAcknowledgements, setAck } from "../src/trust.js";
import { git, makeTestRepo, realRepo } from "./helpers.js";

describe(".plans/ is not part of Core Integrity (Bug #7)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  it("recognises only paths below .plans/", () => {
    expect(isPlansPath(".plans/a.md")).toBe(true);
    expect(isPlansPath(".plans\\sub\\a.md")).toBe(true);
    expect(isPlansPath(".plans-old/a.md")).toBe(false);
    expect(isPlansPath("docs/.plans/a.md")).toBe(false);
  });

  it("stays green for untracked and edited plan files, in the working tree and in commits since the baseline", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    fs.mkdirSync(path.join(t.root, ".plans"), { recursive: true });
    fs.writeFileSync(path.join(t.root, ".plans/plan.md"), "# plan\n");
    git(t.root, "add", "-A"); git(t.root, "commit", "-q", "-m", "plans");
    const baseline = git(t.root, "rev-parse", "HEAD").trim();

    fs.appendFileSync(path.join(t.root, ".plans/plan.md"), "edit\n"); // tracked edit
    fs.writeFileSync(path.join(t.root, ".plans/new.md"), "new\n"); // untracked
    let r = await coreIntegrity(t.root, "DemoManifold", baseline);
    expect(r.modified).toEqual([]);
    expect(r.status).toBe("verified");

    git(t.root, "commit", "-qam", "edit plan"); // committed since the baseline
    fs.rmSync(path.join(t.root, ".plans/new.md"));
    r = await coreIntegrity(t.root, "DemoManifold", baseline);
    expect(r.committedSinceBaseline).toEqual([]);
    expect(r.status).toBe("verified");
  });

  it("still reports every other path next to .plans/", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const baseline = git(t.root, "rev-parse", "HEAD").trim();
    fs.mkdirSync(path.join(t.root, ".plans"), { recursive: true });
    fs.writeFileSync(path.join(t.root, ".plans/plan.md"), "# plan\n");
    fs.writeFileSync(path.join(t.root, "tools-note.txt"), "x");
    fs.writeFileSync(path.join(t.root, "src/FluidForge/Core/Gate.cs"), "// weakened\n");
    git(t.root, "commit", "-qam", "core"); // committed
    const r = await coreIntegrity(t.root, "DemoManifold", baseline);
    expect(r.modified.map(m => m.path)).toEqual(["tools-note.txt"]);
    expect(r.committedSinceBaseline.map(m => m.path)).toEqual(["src/FluidForge/Core/Gate.cs"]);
    expect(r.status).toBe("modified");
  });

  it("scripts/core-lock.* do not guard .plans/ either (both checks agree)", () => {
    for (const f of ["core-lock.sh", "core-lock.ps1"])
      expect(fs.readFileSync(path.join(realRepo, "scripts", f), "utf8"), f).not.toContain(".plans");
  });

  it("labels both project roots (src/projects and src/projects-private) as other-project", () => {
    expect(areaOf("src/projects-private/Q/a.cs", "P")).toBe("other-project");
    expect(areaOf("src/projects-private/P/a.cs", "P")).toBe("other");
    expect(areaOf("src/projects/P/a.cs", "P")).toBe("other");
  });
});

describe("local acknowledgement of Core Integrity breaches", () => {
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
    // The fixture's own approvals are adopted first, so only the git breaches remain.
    const ready = post("/api/projects/DemoManifold/register/adopt", {});
    const integrity = async () => { await ready; return (await json(await app.request("/api/projects/DemoManifold/integrity"))).body; };
    const ack = (body: Record<string, unknown>) => post("/api/projects/DemoManifold/integrity/ack", body);
    const gate = path.join(t.root, "src/FluidForge/Core/Gate.cs");
    return { t, app, post, integrity, ack, gate };
  }

  it("accepts a changed core file only for exactly this state; the raw status stays 'modified'", async () => {
    const { t, integrity, ack, post, gate } = setup();
    fs.writeFileSync(gate, fs.readFileSync(gate, "utf8").replace("0.005", "0.05"));
    let r = await integrity();
    expect(r.status).toBe("modified");
    expect(r.launchBlocked).toBe(true);
    expect(r.unacknowledgedCount).toBe(1);
    expect(r.acknowledgedCount).toBe(0);
    expect(r.allAcknowledged).toBe(false);
    const m = r.modified[0];
    expect(m).toMatchObject({ path: "src/FluidForge/Core/Gate.cs", scope: "workingTree", code: "M" });
    expect(m.fingerprint).toMatch(/^[0-9a-f]{64}$/);

    // wrong fingerprint (the file changed behind the client's back) and bad input are refused
    expect((await ack({ path: m.path, scope: "workingTree", fingerprint: "0".repeat(64), accepted: true })).status).toBe(409);
    expect((await ack({ path: m.path, scope: "bogus", fingerprint: m.fingerprint, accepted: true })).status).toBe(400);
    expect((await ack({ path: m.path, scope: "workingTree", accepted: true })).status).toBe(400);
    expect((await ack({ path: m.path, scope: "workingTree", fingerprint: m.fingerprint, accepted: "yes" })).status).toBe(400);
    expect((await ack({ path: m.path, scope: "workingTree", fingerprint: m.fingerprint, accepted: true, note: "x".repeat(501) })).status).toBe(400);
    expect((await ack({ path: "README.md", scope: "workingTree", fingerprint: m.fingerprint, accepted: true })).status).toBe(404);
    expect((await ack({ path: m.path, scope: "committedSinceBaseline", fingerprint: m.fingerprint, accepted: true })).status).toBe(404);

    // launch is blocked until accepted
    expect((await post("/api/projects/DemoManifold/control/start", { target: "local" })).status).toBe(409);

    const accepted = await json(await ack({ path: m.path, scope: "workingTree", fingerprint: m.fingerprint, accepted: true, note: "  intentional gate tweak, reviewed  " }));
    expect(accepted.status).toBe(200);
    r = accepted.body;
    expect(r).toMatchObject({ status: "modified", acknowledgedCount: 1, unacknowledgedCount: 0, allAcknowledged: true, launchBlocked: false });
    expect(r.message).toContain("Core Modified"); // honest git status, not rewritten
    expect(r.acknowledged).toEqual([expect.objectContaining({ path: m.path, scope: "workingTree", fingerprint: m.fingerprint, note: "intentional gate tweak, reviewed" })]);
    expect(r.modified[0]).toMatchObject({ acknowledged: true, ackNote: "intentional gate tweak, reviewed" });

    // the launch gate follows: no extra acknowledgement needed any more
    expect((await post("/api/projects/DemoManifold/control/start", { target: "local" })).status).toBe(200);
    await post("/api/projects/DemoManifold/control/stop", {});

    // the acknowledgement lives in the state directory (never in a tracked path) and is invisible to git
    expect(fs.existsSync(path.join(t.cfg.stateDir, ACK_FILE))).toBe(true);
    expect(git(t.root, "status", "--porcelain", "--untracked-files=all")).not.toContain("integrity-acks");
  });

  it("lapses automatically when the file changes again, and can be reopened by hand", async () => {
    const { integrity, ack, post, gate } = setup();
    fs.writeFileSync(gate, "// v1\n");
    let r = await integrity();
    await ack({ path: r.modified[0].path, scope: "workingTree", fingerprint: r.modified[0].fingerprint, accepted: true });
    r = await integrity();
    expect(r).toMatchObject({ acknowledgedCount: 1, launchBlocked: false });

    fs.writeFileSync(gate, "// v2 -- changed after the acceptance\n");
    r = await integrity();
    expect(r.modified[0]).toMatchObject({ acknowledged: false, ackStale: true });
    expect(r).toMatchObject({ acknowledgedCount: 0, unacknowledgedCount: 1, allAcknowledged: false, launchBlocked: true });
    const blocked = await json(await post("/api/projects/DemoManifold/control/start", { target: "local" }));
    expect(blocked.status).toBe(409);
    expect(blocked.body.error).toContain("lapsed");

    // accept v2, then reopen it
    await ack({ path: r.modified[0].path, scope: "workingTree", fingerprint: r.modified[0].fingerprint, accepted: true });
    expect((await integrity()).launchBlocked).toBe(false);
    const reopened = await json(await ack({ path: r.modified[0].path, scope: "workingTree", accepted: false }));
    expect(reopened.body).toMatchObject({ acknowledgedCount: 0, unacknowledgedCount: 1, launchBlocked: true });
  });

  it("handles deleted and untracked files without reading anything that is gone", async () => {
    const { t, integrity, ack, gate } = setup();
    fs.rmSync(gate); // tracked file deleted: no file to read
    fs.mkdirSync(path.join(t.root, "tools"), { recursive: true });
    fs.writeFileSync(path.join(t.root, "tools/new tool [1].txt"), "one");
    let r = await integrity();
    const del = r.modified.find((m: any) => m.code === "D");
    const unt = r.modified.find((m: any) => m.code === "??");
    expect(del.fingerprint).toMatch(/^[0-9a-f]{64}$/);
    expect(unt.fingerprint).toMatch(/^[0-9a-f]{64}$/);
    for (const m of [del, unt]) expect((await ack({ path: m.path, scope: "workingTree", fingerprint: m.fingerprint, accepted: true })).status).toBe(200);
    r = await integrity();
    expect(r).toMatchObject({ acknowledgedCount: 2, unacknowledgedCount: 0, launchBlocked: false });

    // untracked file edited: its content hash changes -> stale. Deleted file restored with other content: no longer a breach of "D".
    fs.writeFileSync(path.join(t.root, "tools/new tool [1].txt"), "two");
    r = await integrity();
    expect(r.acknowledgedCount).toBe(1);
    expect(r.modified.find((m: any) => m.code === "??")).toMatchObject({ ackStale: true });
    fs.writeFileSync(gate, "// recreated with other content\n");
    r = await integrity();
    expect(r.modified.find((m: any) => m.path === "src/FluidForge/Core/Gate.cs")).toMatchObject({ code: "M", acknowledged: false });
  });

  it("fingerprints: working tree = diff against HEAD, committed = baseline + HEAD + path; any new commit invalidates", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const baseline = git(t.root, "rev-parse", "HEAD").trim();
    const gate = path.join(t.root, "src/FluidForge/Core/Gate.cs");
    fs.writeFileSync(gate, "// a\n");
    const a = await workingTreeFingerprint(t.root, { path: "src/FluidForge/Core/Gate.cs", code: "M" });
    expect(await workingTreeFingerprint(t.root, { path: "src/FluidForge/Core/Gate.cs", code: "M" })).toBe(a); // stable
    fs.writeFileSync(gate, "// b\n");
    expect(await workingTreeFingerprint(t.root, { path: "src/FluidForge/Core/Gate.cs", code: "M" })).not.toBe(a);
    fs.rmSync(gate);
    const deleted = await workingTreeFingerprint(t.root, { path: "src/FluidForge/Core/Gate.cs", code: "D" });
    expect(deleted).toMatch(/^[0-9a-f]{64}$/);
    // a path that never existed (race between status and fingerprint) does not throw
    await expect(workingTreeFingerprint(t.root, { path: "nope/missing.txt", code: "??" })).resolves.toMatch(/^[0-9a-f]{64}$/);

    fs.writeFileSync(gate, "// committed\n");
    git(t.root, "commit", "-qam", "agent: core");
    let report = await coreIntegrity(t.root, "DemoManifold", baseline);
    await attachFingerprints(t.root, report);
    const head1 = report.headSha!;
    const c1 = report.committedSinceBaseline[0];
    expect(c1).toMatchObject({ scope: "committedSinceBaseline", fingerprint: committedFingerprint(baseline, head1, "src/FluidForge/Core/Gate.cs") });

    // acknowledgement bound to that fingerprint ...
    setAck(t.cfg, "DemoManifold", { path: c1.path, scope: "committedSinceBaseline", fingerprint: c1.fingerprint, accepted: true });
    let applied = applyAcknowledgements(t.cfg, report);
    expect(applied).toMatchObject({ acknowledgedCount: 1, unacknowledgedCount: 0, allAcknowledged: true, launchBlocked: false });

    // ... lapses with the next commit (even one that touches another file)
    fs.writeFileSync(path.join(t.root, "schemas/another.json"), "{}");
    git(t.root, "add", "-A"); git(t.root, "commit", "-qm", "another commit");
    report = await coreIntegrity(t.root, "DemoManifold", baseline);
    await attachFingerprints(t.root, report);
    applied = applyAcknowledgements(t.cfg, report);
    expect(applied.committedSinceBaseline.find(m => m.path === "src/FluidForge/Core/Gate.cs")).toMatchObject({ acknowledged: false, ackStale: true });
    expect(applied).toMatchObject({ acknowledgedCount: 0, unacknowledgedCount: 2, launchBlocked: true });
  });

  it("an acknowledgement never covers red findings or an unverifiable baseline", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    fs.writeFileSync(path.join(t.root, "src/FluidForge/Core/Gate.cs"), "// x\n");
    const report = await coreIntegrity(t.root, "DemoManifold", null);
    await attachFingerprints(t.root, report);
    const m = report.modified[0];
    setAck(t.cfg, "DemoManifold", { path: m.path, scope: "workingTree", fingerprint: m.fingerprint, accepted: true });
    expect(applyAcknowledgements(t.cfg, report).launchBlocked).toBe(false);
    const red = { ...report, findings: [{ severity: "bad" as const, kind: "register" as const, title: "t", detail: "d" }] };
    expect(applyAcknowledgements(t.cfg, red).launchBlocked).toBe(true);
    expect(applyAcknowledgements(t.cfg, { ...report, baselineUnverifiable: true }).launchBlocked).toBe(true);
  });

  it("stores the acknowledgements under STUDIO_STATE_DIR (outside the repository)", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const stateDir = fs.mkdtempSync(path.join(os.tmpdir(), "ff-state-"));
    try {
      const cfg = loadConfig({ STUDIO_STATE_DIR: stateDir }, { repoRoot: t.root });
      expect(cfg.stateDir).toBe(path.resolve(stateDir));
      fs.writeFileSync(path.join(t.root, "src/FluidForge/Core/Gate.cs"), "// y\n");
      const report = await coreIntegrity(t.root, "DemoManifold", null);
      await attachFingerprints(t.root, report);
      setAck(cfg, "DemoManifold", { path: report.modified[0].path, scope: "workingTree", fingerprint: report.modified[0].fingerprint, accepted: true });
      expect(fs.existsSync(path.join(stateDir, ACK_FILE))).toBe(true);
      expect(fs.existsSync(path.join(t.root, ACK_FILE))).toBe(false);
      expect(applyAcknowledgements(cfg, report).acknowledgedCount).toBe(1);
      // another project's acknowledgements do not apply
      expect(applyAcknowledgements(cfg, { ...report, project: "Other" }).acknowledgedCount).toBe(0);
    } finally {
      fs.rmSync(stateDir, { recursive: true, force: true });
    }
  });
});
