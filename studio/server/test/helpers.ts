import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { loadConfig, type StudioConfig } from "../src/config.js";

const here = path.dirname(fileURLToPath(import.meta.url));
export const realRepo = path.resolve(here, "..", "..", "..");

function copyDir(src: string, dest: string) {
  fs.cpSync(src, dest, { recursive: true });
}

export function git(repo: string, ...args: string[]): string {
  return execFileSync("git", ["-C", repo, ...args], { encoding: "utf8" });
}

/**
 * Temporary git repository = generated DemoManifold fixture + the real schemas/, docs/templates/ and scripts/sync/ of
 * this repository + a fake core file, all committed. Returns a Control Room config pointing at it.
 */
export function makeTestRepo(overrides: Partial<StudioConfig> = {}): { cfg: StudioConfig; root: string; cleanup: () => void } {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "ff-studio-"));
  execFileSync(process.execPath, [path.join(realRepo, "studio", "test-fixtures", "make-fixture.mjs"), root], { stdio: "ignore" });
  copyDir(path.join(realRepo, "schemas"), path.join(root, "schemas"));
  copyDir(path.join(realRepo, "docs", "templates"), path.join(root, "docs", "templates"));
  copyDir(path.join(realRepo, "scripts", "sync"), path.join(root, "scripts", "sync"));
  fs.mkdirSync(path.join(root, "src", "FluidForge", "Core"), { recursive: true });
  fs.writeFileSync(path.join(root, "src", "FluidForge", "Core", "Gate.cs"), "namespace FluidForge.Core { public static class Gate { public const double MaxMassBalanceError = 0.005; } }\n");
  fs.writeFileSync(path.join(root, ".gitignore"), "results/\nserver-results/\n.state/\nbin/\nobj/\n");
  git(root, "init", "-q", "-b", "main");
  git(root, "config", "user.email", "test@example.invalid");
  git(root, "config", "user.name", "Studio Test");
  git(root, "add", "-A");
  git(root, "commit", "-q", "-m", "fixture");
  const cfg = loadConfig({}, { repoRoot: root, stateDir: path.join(root, ".state"), ...overrides });
  return { cfg, root, cleanup: () => fs.rmSync(root, { recursive: true, force: true }) };
}
