import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync, spawnSync } from "node:child_process";
import { afterEach, describe, expect, it } from "vitest";
import { localDeployHash, selectDeployFiles } from "../src/sync/deployHash.js";
import { realRepo } from "./helpers.js";

/** A small tree that exercises every rule of scripts/sync/deploy-files.rules. */
function makeTree(): string {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "ff-deploy-"));
  const put = (rel: string, text: string) => {
    fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
    fs.writeFileSync(path.join(root, rel), text);
  };
  fs.mkdirSync(path.join(root, "scripts", "sync"), { recursive: true });
  fs.copyFileSync(path.join(realRepo, "scripts", "sync", "deploy-files.rules"), path.join(root, "scripts", "sync", "deploy-files.rules"));
  put("src/FluidForge/Core/Gate.cs", "class Gate {}\n");
  put("src/FluidForge/bin/Debug/FluidForge.dll", "binary");
  put("src/FluidForge/obj/x.cache", "cache");
  put("src/projects/Demo/Demo.cs", "class Demo {}\n");
  put("src/projects/Demo/simulation.json", "{}\n");
  put("src/projects/Demo/simulation.local.json", "{\"override\":1}\n");
  put("src/projects/Demo/README.md", "# readme\n");
  put("src/projects/Demo/.control-room/constraints_lock.json", "{}\n");
  put("src/projects/Demo/.control-room/approvals.json", "{}\n");
  put("src/projects/Demo/.control-room/attachments/drawing.pdf", "pdf");
  put("src/projects/Demo/.control-room/attachments/notes.txt", "secret");
  put("src/projects/Demo/attachments/kept.txt", "a folder named attachments elsewhere is deployed");
  put("src/projects/Demo/Upper_Case.CS", "class U {}\n");
  put("src/projects/Demo/BIG.MD", "upper-case extension is excluded too\n");
  put("config/simulation.json", "{}\n");
  put("config/simulation.local.json", "{}\n");
  put("scripts/sim-runner.sh", "#!/bin/bash\n");
  put("scripts/sim.ps1", "# windows client\n");
  put("third_party/x/LICENSE", "MIT\n");
  put("tests/ignored.cs", "not a deploy root\n");
  put("docs/ignored.md", "not a deploy root\n");
  return root;
}

const EXPECTED_FILES = [
  "config/simulation.json",
  "scripts/sim-runner.sh",
  "scripts/sync/deploy-files.rules",
  "src/FluidForge/Core/Gate.cs",
  "src/projects/Demo/.control-room/approvals.json",
  "src/projects/Demo/.control-room/constraints_lock.json",
  "src/projects/Demo/Demo.cs",
  "src/projects/Demo/Upper_Case.CS",
  "src/projects/Demo/attachments/kept.txt",
  "src/projects/Demo/simulation.json",
  "third_party/x/LICENSE"
];

/** Runs the real Get-LocalHash / Get-DeployFiles of scripts/sim.ps1 (functions extracted by the PowerShell parser). */
function powershellHash(root: string): { hash: string; files: string[] } | null {
  const shell = ["pwsh", "powershell.exe"].find(s => spawnSync(s, ["-NoProfile", "-Command", "exit 0"], { stdio: "ignore" }).status === 0);
  if (!shell) return null;
  const toShellPath = (p: string) => (shell === "powershell.exe" && process.platform === "linux"
    ? execFileSync("wslpath", ["-w", p], { encoding: "utf8" }).trim() : p);
  const script = `
$ErrorActionPreference = 'Stop'
$ast = [System.Management.Automation.Language.Parser]::ParseFile('${toShellPath(path.join(realRepo, "scripts", "sim.ps1"))}', [ref]$null, [ref]$null)
$names = 'Get-DeployRules','Test-DeployDirExcluded','Get-DeployFiles','Get-RelativePath','Get-LocalHash'
foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
  if ($names -contains $f.Name) { . ([ScriptBlock]::Create($f.Extent.Text)) }
}
$RepoRoot = (Resolve-Path -LiteralPath '${toShellPath(root)}').ProviderPath.TrimEnd('\\','/')
$DeployRulesFile = Join-Path $RepoRoot 'scripts/sync/deploy-files.rules'
Get-DeployFiles | ForEach-Object { 'FILE ' + (Get-RelativePath $_) }
'HASH ' + (Get-LocalHash)
`;
  const out = execFileSync(shell, ["-NoProfile", "-NonInteractive", "-Command", script], { encoding: "utf8" });
  const lines = out.split(/\r?\n/).map(l => l.trim());
  return { hash: lines.find(l => l.startsWith("HASH "))!.slice(5), files: lines.filter(l => l.startsWith("FILE ")).map(l => l.slice(5)).sort() };
}

describe("deploy hash (scripts/sync/deploy-files.rules, K1)", () => {
  let root = "";
  afterEach(() => { if (root) fs.rmSync(root, { recursive: true, force: true }); root = ""; });

  it("selects exactly the deploy roots minus bin/obj, attachments, *.local.json and docs/scripts for Windows", () => {
    root = makeTree();
    expect(selectDeployFiles(root)).toEqual(EXPECTED_FILES);
  });

  it("changes with content and path of a deployed file, not with an excluded one", () => {
    root = makeTree();
    const h0 = localDeployHash(root);
    expect(h0).toMatch(/^[0-9a-f]{16}$/);
    fs.writeFileSync(path.join(root, "src/projects/Demo/README.md"), "# edited readme\n");
    fs.writeFileSync(path.join(root, "src/projects/Demo/.control-room/attachments/notes.txt"), "edited");
    expect(localDeployHash(root)).toBe(h0);
    fs.writeFileSync(path.join(root, "src/projects/Demo/Demo.cs"), "class Demo { int x; }\n");
    const h1 = localDeployHash(root);
    expect(h1).not.toBe(h0);
    fs.renameSync(path.join(root, "src/projects/Demo/Demo.cs"), path.join(root, "src/projects/Demo/Demo2.cs"));
    expect(localDeployHash(root)).not.toBe(h1);
  });

  // The hash on the server's .deploy_hash is written by sim.ps1; both implementations must agree byte for byte.
  // Runs wherever PowerShell is reachable (Windows, or WSL with interop); skipped otherwise.
  it("is identical to Get-LocalHash in scripts/sim.ps1", ctx => {
    root = makeTree();
    let ps: ReturnType<typeof powershellHash>;
    try { ps = powershellHash(root); } catch (e) { throw new Error(`PowerShell harness failed: ${(e as Error).message}`); }
    if (!ps) { ctx.skip(); return; }
    expect(ps.files).toEqual(EXPECTED_FILES);
    expect(ps.hash).toBe(localDeployHash(root));
  });
});
