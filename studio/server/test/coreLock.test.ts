import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { describe, expect, it } from "vitest";
import { git, realRepo } from "./helpers.js";

// scripts/core-lock.sh (6C.3) on a throw-away git repository. POSIX permissions only; root ignores them.
const posix = process.platform !== "win32" && typeof process.getuid === "function" && process.getuid() !== 0;

describe.skipIf(!posix)("scripts/core-lock.sh (optional OS read-only lock, 6C.3)", () => {
  it("locks tracked core files and their folders, keeps build output writable, and unlocks again", () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "ff-lock-"));
    try {
      fs.mkdirSync(path.join(root, "scripts"));
      fs.copyFileSync(path.join(realRepo, "scripts", "core-lock.sh"), path.join(root, "scripts", "core-lock.sh"));
      for (const f of ["src/FluidForge/Core/Gate.cs", "schemas/a.schema.json", "studio/src/App.tsx", "src/projects/P/p.json"]) {
        fs.mkdirSync(path.dirname(path.join(root, f)), { recursive: true });
        fs.writeFileSync(path.join(root, f), "x");
      }
      fs.writeFileSync(path.join(root, ".gitignore"), "bin/\n");
      git(root, "init", "-q");
      git(root, "add", "-A");
      git(root, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qm", "x");
      fs.mkdirSync(path.join(root, "src/FluidForge/bin"), { recursive: true });

      const run = (cmd: string) => execFileSync("bash", [path.join(root, "scripts", "core-lock.sh"), cmd], { encoding: "utf8" });
      expect(run("status")).toContain("unlocked: 3 of 3");
      expect(run("lock")).toContain("locked 3 files");
      expect(run("status")).toContain("locked: 0 of 3");
      expect(() => fs.writeFileSync(path.join(root, "src/FluidForge/Core/Gate.cs"), "weakened")).toThrow();
      expect(() => fs.writeFileSync(path.join(root, "src/FluidForge/Core/New.cs"), "x")).toThrow();
      fs.writeFileSync(path.join(root, "src/FluidForge/bin/out.dll"), "build output stays writable");
      fs.writeFileSync(path.join(root, "src/projects/P/p.json"), "project stays writable");
      expect(run("unlock")).toContain("unlocked 3 files");
      fs.writeFileSync(path.join(root, "src/FluidForge/Core/Gate.cs"), "ok again");
    } finally {
      execFileSync("chmod", ["-R", "u+w", root]);
      fs.rmSync(root, { recursive: true, force: true });
    }
  });
});
