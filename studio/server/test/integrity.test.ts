import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { areaOf, coreIntegrity, parsePorcelainZ } from "../src/git.js";
import { git, makeTestRepo } from "./helpers.js";

describe("independent Core Integrity verifier (plan §2 Layer 1, §7 Independent Integrity Test)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  it("is green for a clean tree and for edits inside the project folder", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    expect((await coreIntegrity(t.root, "DemoManifold", null)).status).toBe("verified");

    fs.appendFileSync(path.join(t.root, "src/projects/DemoManifold/project.json"), "\n");
    fs.writeFileSync(path.join(t.root, "src/projects/DemoManifold/NewGenerator.cs"), "// agent code\n");
    const r = await coreIntegrity(t.root, "DemoManifold", null);
    expect(r.status).toBe("verified");
    expect(r.message).toMatch(/^Core Verified @ [0-9a-f]{7}$/);
  });

  it("turns red when one line in src/FluidForge/Core changes, without any rebuild or C# involvement", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const core = path.join(t.root, "src/FluidForge/Core/Gate.cs");
    fs.writeFileSync(core, fs.readFileSync(core, "utf8").replace("0.005", "0.05"));
    const r = await coreIntegrity(t.root, "DemoManifold", null);
    expect(r.status).toBe("modified");
    expect(r.modified).toEqual([{ path: "src/FluidForge/Core/Gate.cs", code: "M", area: "core" }]);
    expect(r.message).toContain("Core Modified");
  });

  it("reports untracked files, other projects and committed changes since the sign-off commit", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const baseline = git(t.root, "rev-parse", "HEAD").trim();
    fs.mkdirSync(path.join(t.root, "src/projects/Other"), { recursive: true });
    fs.writeFileSync(path.join(t.root, "src/projects/Other/x.json"), "{}");
    fs.writeFileSync(path.join(t.root, "schemas/new.schema.json"), "{}");
    let r = await coreIntegrity(t.root, "DemoManifold", baseline);
    expect(r.modified.map(m => m.area).sort()).toEqual(["other-project", "schemas"]);

    // An agent that commits its core change makes `git status` clean -- the baseline diff still shows it.
    fs.rmSync(path.join(t.root, "src/projects/Other"), { recursive: true });
    fs.rmSync(path.join(t.root, "schemas/new.schema.json"));
    fs.writeFileSync(path.join(t.root, "src/FluidForge/Core/Gate.cs"), "// weakened\n");
    git(t.root, "commit", "-qam", "agent: tweak");
    r = await coreIntegrity(t.root, "DemoManifold", baseline);
    expect(r.modified).toEqual([]);
    expect(r.committedSinceBaseline).toEqual([{ path: "src/FluidForge/Core/Gate.cs", code: "committed", area: "core" }]);
    expect(r.status).toBe("modified");

    const unknownBase = await coreIntegrity(t.root, "DemoManifold", "0123456789abcdef0123456789abcdef01234567");
    expect(unknownBase.status).toBe("modified");
    expect(unknownBase.baselineNote).toContain("not in this repository");
  });

  it("is 'unknown' outside a git repository", async () => {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    fs.rmSync(path.join(t.root, ".git"), { recursive: true, force: true });
    const r = await coreIntegrity(t.root, "DemoManifold", null);
    expect(r.status).toBe("unknown");
    expect(r.gitAvailable).toBe(false);
  });

  it("parses porcelain -z including renames and labels areas", () => {
    expect(parsePorcelainZ(" M a.txt\0R  new.cs\0old.cs\0?? x/y z.json\0")).toEqual([
      { code: "M", path: "a.txt" }, { code: "R", path: "new.cs" }, { code: "??", path: "x/y z.json" }
    ]);
    expect(areaOf("src/FluidForge/Core/X.cs", "P")).toBe("core");
    expect(areaOf("studio/src/App.tsx", "P")).toBe("studio");
    expect(areaOf("src/projects/Q/a.cs", "P")).toBe("other-project");
    expect(areaOf(".plans/x.md", "P")).toBe("other");
  });
});
