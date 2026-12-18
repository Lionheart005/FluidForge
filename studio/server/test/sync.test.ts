import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { afterEach, describe, expect, it } from "vitest";
import { globMatch, loadRules, parseRules, selectMeta } from "../src/sync/metaFilter.js";
import { LocalDirectoryTransport, SshTransport, type CommandRunner } from "../src/sync/transports.js";
import { realRepo } from "./helpers.js";

function fixture(): string {
  const f = fs.mkdtempSync(path.join(os.tmpdir(), "ff-meta-"));
  const w = (rel: string, content: string | Buffer = "x") => {
    fs.mkdirSync(path.dirname(path.join(f, rel)), { recursive: true });
    fs.writeFileSync(path.join(f, rel), content);
  };
  w("workflow/opt/results.csv"); w("workflow/opt/diagnose.json", "{}"); w("workflow/opt/spec-history.json", "{}");
  w("workflow/opt/resume/journal.jsonl"); w("workflow/opt/processor0/constant/U.json");
  w("workflow/opt/OpenFoamCase_Gen1_Var1_X/system/a.json"); w("workflow/opt/VTK/x.png"); w("workflow/opt/surface.vtu");
  w("workflow/opt/Model.stl"); w("workflow/opt/thumbnails/Gen1_Var1.png"); w("inspection/inspection-sheet.png");
  w("smoke-test/probe_1/m.json"); w("workflow-graph.json", "{}"); w("analysis/Bayes_History.csv"); w("notes.txt");
  w("a b/space name.json", "{}"); w("workflow/opt/huge.json", Buffer.alloc(51 * 1024 * 1024));
  return f;
}

const EXPECTED = [
  "a b/space name.json", "analysis/Bayes_History.csv", "inspection/inspection-sheet.png", "workflow-graph.json",
  "workflow/opt/diagnose.json", "workflow/opt/results.csv", "workflow/opt/resume/journal.jsonl", "workflow/opt/spec-history.json",
  "workflow/opt/thumbnails/Gen1_Var1.png"
];

describe("metadata sync selection (6A.4 rules shared by bash and TypeScript)", () => {
  const dirs: string[] = [];
  afterEach(() => { for (const d of dirs.splice(0)) fs.rmSync(d, { recursive: true, force: true }); });

  it("pulls telemetry, manifests and previews -- never processor*, VTK, case folders, STL or oversized files", () => {
    const f = fixture(); dirs.push(f);
    const sel = selectMeta(f, loadRules(realRepo));
    expect(sel.files).toEqual(EXPECTED);
    expect(sel.skippedLarge).toEqual(["workflow/opt/huge.json"]);
  });

  it("selects exactly the same files as scripts/sync/select-meta.sh", () => {
    const f = fixture(); dirs.push(f);
    const out = execFileSync("bash", [path.join(realRepo, "scripts/sync/select-meta.sh"), f], { encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] });
    expect(out.trim().split("\n")).toEqual(selectMeta(f, loadRules(realRepo)).files);
  });

  it("parses the rule file and matches globs on names only", () => {
    const r = parseRules("# max-file-mb: 2\n- processor*/\n- *.vtk\n+ *.json\n");
    expect(r).toEqual({ dirExcludes: ["processor*"], fileExcludes: ["*.vtk"], fileIncludes: ["*.json"], maxFileBytes: 2 * 1024 * 1024 });
    expect(globMatch("processor12", "processor*")).toBe(true);
    expect(globMatch("a.json.bak", "*.json")).toBe(false);
    expect(globMatch("Gen1_Var1.png", "Gen?_Var?.png")).toBe(true);
  });

  it("LocalDirectoryTransport replaces the target folder atomically with only the selection", async () => {
    const f = fixture(); dirs.push(f);
    const src = fs.mkdtempSync(path.join(os.tmpdir(), "ff-src-")); dirs.push(src);
    fs.cpSync(f, path.join(src, "DemoManifold"), { recursive: true });
    const target = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "ff-dst-")), "srv", "DemoManifold"); dirs.push(path.dirname(path.dirname(target)));
    fs.mkdirSync(target, { recursive: true });
    fs.writeFileSync(path.join(target, "stale.json"), "{}");
    const res = await new LocalDirectoryTransport(realRepo, src).pull("srv", "DemoManifold", target);
    expect(res.files).toBe(EXPECTED.length);
    expect(fs.existsSync(path.join(target, "stale.json"))).toBe(false);
    expect(fs.existsSync(path.join(target, "workflow/opt/processor0"))).toBe(false);
    expect(JSON.parse(fs.readFileSync(path.join(target, ".sync-info.json"), "utf8")).Server).toBe("srv");
  });

  it("SshTransport asks the server to pack with the same rules and never leaves partial data", async () => {
    const calls: string[][] = [];
    const runner: CommandRunner = async (cmd, args) => {
      calls.push([cmd, ...args]);
      if (cmd === "ssh" && args.at(-1)!.includes("pack")) return { stdout: "noise\n/tmp/sim_DemoManifold_meta_1.tar.gz\n", stderr: "" };
      if (cmd === "tar") { const dest = args[args.indexOf("-C") + 1]; fs.writeFileSync(path.join(dest, "results.csv"), "x"); }
      return { stdout: "", stderr: "" };
    };
    const target = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "ff-ssh-")), "srv", "DemoManifold"); dirs.push(path.dirname(path.dirname(target)));
    const res = await new SshTransport("Documents/FluidForge", runner).pull("my-server", "DemoManifold", target);
    expect(res.files).toBe(1);
    expect(calls[0]).toEqual(["ssh", ...SshTransport.sshOptions, "my-server", "cd 'Documents/FluidForge' && bash scripts/sim-runner.sh pack 'DemoManifold' meta"]);
    expect(calls[1][0]).toBe("scp");
    expect(calls.at(-1)).toEqual(["ssh", ...SshTransport.sshOptions, "my-server", "rm -f '/tmp/sim_DemoManifold_meta_1.tar.gz'"]);
    expect(fs.readdirSync(path.dirname(target))).toEqual(["DemoManifold"]); // no *.partial-* left behind
    await expect(new SshTransport("x", runner).pull("bad host;rm", "P", target)).rejects.toThrow("Invalid");
  });
});
