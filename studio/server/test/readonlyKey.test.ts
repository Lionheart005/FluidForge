import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { realRepo } from "./helpers.js";

/**
 * K5: scripts/sim-readonly.sh is the forced command of the agent's SSH key on a server -- the agent may watch runs,
 * never change them. Runs the real script against a stub sim-runner.sh that only echoes what it was asked to do.
 */
const bash = spawnSync("bash", ["-c", "exit 0"]).status === 0 && process.platform !== "win32";

describe.skipIf(!bash)("read-only SSH forced command for agents (K5)", () => {
  let repo = "";
  let tmp = "";
  beforeAll(() => {
    repo = fs.mkdtempSync(path.join(os.tmpdir(), "ff-ro-"));
    tmp = fs.mkdtempSync(path.join(os.tmpdir(), "ff-ro-tmp-"));
    fs.mkdirSync(path.join(repo, "scripts"), { recursive: true });
    fs.copyFileSync(path.join(realRepo, "scripts", "sim-readonly.sh"), path.join(repo, "scripts", "sim-readonly.sh"));
    fs.writeFileSync(path.join(repo, "scripts", "sim-runner.sh"), [
      "#!/bin/bash",
      'if [ "$1" = pack ]; then a="${TMPDIR:-/tmp}/sim_${2}_meta_$$.tar.gz"; printf "ARCHIVE-BYTES" > "$a"; echo "packing"; echo "$a"; exit 0; fi',
      'echo "RUNNER project=${SIM_PROJECT:-} args=$*"'
    ].join("\n"));
  });
  afterAll(() => { fs.rmSync(repo, { recursive: true, force: true }); fs.rmSync(tmp, { recursive: true, force: true }); });

  const run = (request: string | undefined) => {
    const env: NodeJS.ProcessEnv = { PATH: process.env.PATH, TMPDIR: tmp, HOME: os.homedir() };
    if (request !== undefined) env.SSH_ORIGINAL_COMMAND = request;
    const r = spawnSync("bash", [path.join(repo, "scripts", "sim-readonly.sh")], { env, encoding: "utf8" });
    return { code: r.status, out: r.stdout.trim(), err: r.stderr.trim() };
  };

  it.each([
    ["status", "RUNNER project= args=status"],
    ["status 20", "RUNNER project= args=status 20"],
    ["log 100", "RUNNER project= args=log 100 no"],
    ["log 100 yes", "RUNNER project= args=log 100 yes"],
    ["SIM_PROJECT='TwoTierRing' bash scripts/sim-runner.sh results 5", "RUNNER project=TwoTierRing args=results 5"],
    ["cd 'Documents/FluidForge' && bash scripts/sim-runner.sh hash", "RUNNER project= args=hash"],
    ["cd 'Documents/FluidForge' && SIM_PROJECT='TwoTierRing' bash scripts/sim-runner.sh running", "RUNNER project=TwoTierRing args=running"]
  ])("allows the read-only request %s", (request, expected) => {
    const r = run(request);
    expect(r.code).toBe(0);
    expect(r.out).toBe(expected);
  });

  it("streams the metadata archive and removes it from the server", () => {
    const r = run("pack-stream TwoTierRing meta");
    expect(r.code).toBe(0);
    expect(r.out).toBe("ARCHIVE-BYTES");
    expect(fs.readdirSync(tmp)).toEqual([]);
  });

  it.each([
    undefined,
    "start",
    "stop",
    "delete TwoTierRing",
    "build",
    "SIM_PROJECT='TwoTierRing' bash scripts/sim-runner.sh start",
    "status; rm -rf results",
    "status $(touch /tmp/x)",
    "log 10 yes && bash",
    "pack TwoTierRing all",
    "pack-stream ../etc meta",
    "scp -t results/TwoTierRing/results.csv",
    "internal-sftp",
    "bash"
  ])("refuses %s", request => {
    const r = run(request);
    expect(r.code).toBe(126);
    expect(r.out).toBe("");
    expect(r.err).toContain("[READ-ONLY] Refused");
  });
});
