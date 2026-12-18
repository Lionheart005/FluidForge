import fs from "node:fs";
import path from "node:path";
import { spawn } from "node:child_process";
import type { RunControlStatus } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, readText } from "./fsx.js";
import { HttpError, projectDir } from "./projects.js";
import { loadState, saveState } from "./state.js";
import { defaultRunner, SshTransport, type CommandRunner } from "./sync/transports.js";
import { localDeployHash } from "./sync/deployHash.js";
import { recordLaunch } from "./resultWatch.js";

/** Starts a detached process; injectable so tests never start a real simulation. */
export type ProcessLauncher = (cmd: string, args: string[], cwd: string, logFile: string) => number;

export const defaultLauncher: ProcessLauncher = (cmd, args, cwd, logFile) => {
  fs.mkdirSync(path.dirname(logFile), { recursive: true });
  const out = fs.openSync(logFile, "a");
  const child = spawn(cmd, args, { cwd, detached: true, stdio: ["ignore", out, out], windowsHide: true });
  child.unref();
  return child.pid ?? -1;
};

/** Builds FluidForge (core + all projects, which compile into the same assembly) and appends the output to `logFile`. */
export type Builder = (cfg: StudioConfig, logFile: string) => Promise<{ ok: boolean; exitCode: number }>;

export const defaultBuilder: Builder = (cfg, logFile) => new Promise(resolve => {
  const csproj = path.join(cfg.repoRoot, "src", "FluidForge", "FluidForge.csproj");
  const out = fs.openSync(logFile, "a");
  const child = spawn(cfg.dotnet, ["build", csproj, "-nologo", "-v", "q", "-c", "Debug"], { cwd: cfg.repoRoot, stdio: ["ignore", out, out], windowsHide: true });
  const done = (code: number) => { try { fs.closeSync(out); } catch { /* closed */ } resolve({ ok: code === 0, exitCode: code }); };
  child.on("error", () => done(-1));
  child.on("close", code => done(code ?? -1));
});

/**
 * Copies the freshly built application folder to `<stateDir>/bin/<project>/` and returns the DLL to start. Every run
 * executes its own copy, so a later build (another project, the CLI, the IDE) never replaces the binaries under a
 * running simulation.
 */
export function snapshotBuild(cfg: StudioConfig, project: string): string {
  const target = path.join(cfg.stateDir, "bin", project);
  fs.rmSync(target, { recursive: true, force: true });
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.cpSync(path.dirname(cfg.appDll), target, { recursive: true });
  return path.join(target, path.basename(cfg.appDll));
}

/** Reads the server's `.deploy_hash` (written by `sim.ps1 deploy` after a successful build), or null. */
export async function serverDeployHash(cfg: StudioConfig, server: string, runner: CommandRunner): Promise<string | null> {
  try {
    const res = await runner("ssh", [...SshTransport.sshOptions, server, `cd '${cfg.remoteDir}' && bash scripts/sim-runner.sh hash`], { timeoutMs: 120_000 });
    const last = res.stdout.trim().split(/\r?\n/).at(-1)?.trim() ?? "";
    return /^[0-9a-f]{16}$/.test(last) ? last : null;
  } catch {
    return null;
  }
}

export function isAlive(pid: number | null | undefined): boolean {
  if (!pid || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
}

/**
 * Safe operational controls (6B.4): start / resume a run locally (FluidForge.dll) or on a server (sim-runner.sh via
 * ssh), stop it, and read its log tail. A local launch builds first and runs a private copy of the build; a server
 * launch requires the server's deploy hash to equal the local tree (K1). Only the process this studio started is ever stopped (by PID). Launching is
 * refused while Core Integrity is red unless the engineer explicitly acknowledged it.
 */
export function runStatus(cfg: StudioConfig, project: string): RunControlStatus {
  const st = loadState(cfg).runs[project];
  if (!st) return { running: false, pid: null, target: null, startedAt: null, logTail: [] };
  const log = readText(st.logFile) ?? "";
  return {
    running: st.target === "local" ? isAlive(st.pid) : true,
    pid: st.pid,
    target: st.target,
    startedAt: st.startedAt,
    logTail: log.split(/\r?\n/).filter(Boolean).slice(-40)
  };
}

export async function startRun(cfg: StudioConfig, project: string, opts: { target: "local" | "server"; server?: string; resume: boolean },
  launcher = cfg.launcher ?? defaultLauncher, runner: CommandRunner = defaultRunner): Promise<RunControlStatus> {
  projectDir(cfg, project);
  const state = loadState(cfg);
  const existing = state.runs[project];
  if (existing && existing.target === "local" && isAlive(existing.pid)) throw new HttpError(409, `A run of ${project} started from the Control Room is still active (PID ${existing.pid}).`);
  const logFile = path.join(cfg.stateDir, "runs", `${project}.log`);
  fs.mkdirSync(path.dirname(logFile), { recursive: true });

  if (opts.target === "local") {
    // K1: the run must execute the tree the Control Room just checked. Projects compile into FluidForge.dll and the
    // specification fingerprint hashes the source files, so a stale build would run old code under a new SpecVersion.
    fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: dotnet build src/FluidForge/FluidForge.csproj\n`);
    const build = await (cfg.builder ?? defaultBuilder)(cfg, logFile);
    if (!build.ok || !fs.existsSync(cfg.appDll)) {
      fs.appendFileSync(logFile, `=== ${nowUtc()} Control Room: build failed (exit ${build.exitCode}); nothing was started.\n`);
      throw new HttpError(422, `Build failed (exit ${build.exitCode}); nothing was started. The build output is in the run log.`);
    }
    const dll = snapshotBuild(cfg, project);
    const args = [dll, project, ...(opts.resume ? ["--resume"] : [])];
    fs.appendFileSync(logFile, `=== ${nowUtc()} Control Room: dotnet ${args.join(" ")}\n`);
    const pid = launcher(cfg.dotnet, args, cfg.repoRoot, logFile);
    state.runs[project] = { pid, target: "local", startedAt: nowUtc(), logFile };
  } else {
    const server = opts.server ?? "";
    if (!/^[A-Za-z0-9._@-]+$/.test(server)) throw new HttpError(400, "Server name required (ssh host alias).");
    // K1: the server builds what `sim.ps1 deploy` uploaded and records its hash in .deploy_hash. A new run starts only
    // when that is exactly the local tree the integrity badge refers to. A resume continues the code the run began
    // with (like `sim.ps1 resume`), so a difference is logged, not blocked.
    const local = localDeployHash(cfg.repoRoot, false);
    const remote = await serverDeployHash(cfg, server, runner);
    if (remote !== local) {
      const msg = `Server ${server} has deploy hash ${remote ?? "unknown"}, the local tree ${local}`;
      if (!opts.resume) throw new HttpError(409, `${msg}: the server would run other code than the one checked here. Deploy first: scripts/sim.ps1 deploy -Server ${server}`);
      fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: WARNING ${msg}; the resumed run continues with the server's code.\n`);
    }
    const cmd = `cd '${cfg.remoteDir}' && SIM_PROJECT='${project}' bash scripts/sim-runner.sh ${opts.resume ? "resume" : "start"}`;
    fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: ssh ${server} ${cmd}\n`);
    const res = await runner("ssh", [...SshTransport.sshOptions, server, cmd]);
    fs.appendFileSync(logFile, res.stdout + res.stderr);
    state.runs[project] = { pid: -1, target: "server", startedAt: nowUtc(), logFile, server };
  }
  saveState(cfg, state);
  recordLaunch(cfg, project, opts.target); // K5: a new run the Control Room started is not a foreign reset
  return runStatus(cfg, project);
}

export async function stopRun(cfg: StudioConfig, project: string, runner: CommandRunner = defaultRunner): Promise<RunControlStatus> {
  const state = loadState(cfg);
  const st = state.runs[project];
  if (!st) throw new HttpError(404, `No run of ${project} was started from the Control Room.`);
  if (st.target === "local") {
    if (isAlive(st.pid)) {
      // The run was spawned detached (own process group): signal the whole group so solver children
      // (mpirun, snappyHexMesh, ccx) stop with it. SIGINT lets FluidForge write its journal and run-info first.
      try { process.kill(process.platform === "win32" ? st.pid : -st.pid, "SIGINT"); } catch {
        try { process.kill(st.pid, "SIGINT"); } catch { /* already gone */ }
      }
    }
    fs.appendFileSync(st.logFile, `\n=== ${nowUtc()} Control Room: stop requested (PID ${st.pid})\n`);
  } else if (st.server) {
    const res = await runner("ssh", [...SshTransport.sshOptions, st.server, `cd '${cfg.remoteDir}' && bash scripts/sim-runner.sh stop`]);
    fs.appendFileSync(st.logFile, res.stdout + res.stderr);
  }
  delete state.runs[project];
  saveState(cfg, state);
  return { running: false, pid: null, target: null, startedAt: null, logTail: (readText(st.logFile) ?? "").split(/\r?\n/).filter(Boolean).slice(-40) };
}
