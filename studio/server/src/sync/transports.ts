import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { loadRules, selectMeta } from "./metaFilter.js";
import { nowUtc } from "../fsx.js";

const run = promisify(execFile);

/**
 * Swappable transport for "Sync from Server" (rule 8.4.8: no server is reachable during development, so the file
 * selection is tested against a local directory and the SSH transport is left for the user's real-server test).
 * Every transport writes into a staging folder and swaps it in only when complete.
 */
export interface SyncTransport {
  readonly name: string;
  /** Pulls the metadata of `project` from `server` into `targetDir` (replaced as a whole). */
  pull(server: string, project: string, targetDir: string): Promise<{ files: number; skipped: string[] }>;
}

function swapIn(staging: string, targetDir: string, info: Record<string, unknown>): void {
  fs.writeFileSync(path.join(staging, ".sync-info.json"), JSON.stringify({ ...info, SyncedUtc: nowUtc() }, null, 2));
  fs.rmSync(targetDir, { recursive: true, force: true });
  fs.mkdirSync(path.dirname(targetDir), { recursive: true });
  fs.renameSync(staging, targetDir);
}

/**
 * Copies the selection from a local directory that mirrors the server's results (`<sourceRoot>/<project>/`): used by
 * tests and for runs on a mounted or locally reachable results folder.
 */
export class LocalDirectoryTransport implements SyncTransport {
  readonly name = "local-directory";
  constructor(private readonly repoRoot: string, private readonly sourceRoot: string) {}

  async pull(server: string, project: string, targetDir: string) {
    const src = path.join(this.sourceRoot, project);
    if (!fs.existsSync(src)) throw new Error(`No results for ${project} in ${this.sourceRoot}.`);
    const selection = selectMeta(src, loadRules(this.repoRoot));
    const staging = `${targetDir}.partial-${process.pid}`;
    fs.rmSync(staging, { recursive: true, force: true });
    for (const rel of selection.files) {
      const dest = path.join(staging, ...rel.split("/"));
      fs.mkdirSync(path.dirname(dest), { recursive: true });
      fs.copyFileSync(path.join(src, ...rel.split("/")), dest);
    }
    fs.mkdirSync(staging, { recursive: true });
    swapIn(staging, targetDir, { Server: server, Project: project, Transport: this.name });
    return { files: selection.files.length, skipped: selection.skippedLarge };
  }
}

/** Runs a command; injectable for tests. */
export type CommandRunner = (cmd: string, args: string[], opts?: { timeoutMs?: number; cwd?: string }) => Promise<{ stdout: string; stderr: string }>;

export const defaultRunner: CommandRunner = async (cmd, args, opts) => {
  const { stdout, stderr } = await run(cmd, args, { timeout: opts?.timeoutMs ?? 15 * 60_000, maxBuffer: 64 * 1024 * 1024, windowsHide: true, cwd: opts?.cwd });
  return { stdout, stderr };
};

/**
 * SSH transport: the server packs the selection itself (`sim-runner.sh pack <Project> meta`, same rules file),
 * then scp + tar. Equivalent to `scripts/sim.ps1 pull-meta` but usable from Linux/WSL without PowerShell.
 * Uses the same non-interactive SSH options as sim.ps1 (BatchMode, timeouts).
 */
export class SshTransport implements SyncTransport {
  readonly name = "ssh";
  static readonly sshOptions = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=60", "-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=6"];

  constructor(private readonly remoteDir: string, private readonly runner: CommandRunner = defaultRunner) {}

  async pull(server: string, project: string, targetDir: string) {
    if (!/^[A-Za-z0-9._@-]+$/.test(server) || !/^[A-Za-z][A-Za-z0-9_-]*$/.test(project)) throw new Error("Invalid server or project name.");
    const packed = await this.runner("ssh", [...SshTransport.sshOptions, server, `cd '${this.remoteDir}' && bash scripts/sim-runner.sh pack '${project}' meta`]);
    const remoteArchive = packed.stdout.trim().split(/\r?\n/).at(-1)?.trim();
    if (!remoteArchive || !remoteArchive.endsWith(".tar.gz")) throw new Error(`Server did not return an archive path: ${packed.stdout.slice(0, 200)}`);
    const local = path.join(os.tmpdir(), `ff-meta-${project}-${process.pid}-${Date.now()}.tar.gz`);
    const staging = `${targetDir}.partial-${process.pid}`;
    try {
      await this.runner("scp", [...SshTransport.sshOptions, "-q", `${server}:${remoteArchive}`, local]);
      fs.rmSync(staging, { recursive: true, force: true });
      fs.mkdirSync(staging, { recursive: true });
      await this.runner("tar", ["-xzf", local, "-C", staging]);
      const count = countFiles(staging);
      swapIn(staging, targetDir, { Server: server, Project: project, Transport: this.name });
      return { files: count, skipped: [] };
    } finally {
      fs.rmSync(local, { force: true });
      fs.rmSync(staging, { recursive: true, force: true });
      await this.runner("ssh", [...SshTransport.sshOptions, server, `rm -f '${remoteArchive}'`]).catch(() => undefined);
    }
  }
}

function countFiles(dir: string): number {
  let n = 0;
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) n += e.isDirectory() ? countFiles(path.join(dir, e.name)) : 1;
  return n;
}
