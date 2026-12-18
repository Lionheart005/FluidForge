import fs from "node:fs";
import path from "node:path";
import { spawn } from "node:child_process";
import type { RunControlStatus } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { nowUtc, readText } from "./fsx.js";
import { HttpError, projectDir } from "./projects.js";
import { loadState, saveState } from "./state.js";
import { defaultRunner, SshTransport, type CommandRunner } from "./sync/transports.js";

/** Starts a detached process; injectable so tests never start a real simulation. */
export type ProcessLauncher = (cmd: string, args: string[], cwd: string, logFile: string) => number;

export const defaultLauncher: ProcessLauncher = (cmd, args, cwd, logFile) => {
  fs.mkdirSync(path.dirname(logFile), { recursive: true });
  const out = fs.openSync(logFile, "a");
  const child = spawn(cmd, args, { cwd, detached: true, stdio: ["ignore", out, out], windowsHide: true });
  child.unref();
  return child.pid ?? -1;
};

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
 * ssh), stop it, and read its log tail. Only the process this studio started is ever stopped (by PID). Launching is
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
    if (!fs.existsSync(cfg.appDll)) throw new HttpError(409, `FluidForge is not built (${path.relative(cfg.repoRoot, cfg.appDll)} missing). Run: dotnet build FluidForge.sln`);
    const args = [cfg.appDll, project, ...(opts.resume ? ["--resume"] : [])];
    fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: dotnet ${args.join(" ")}\n`);
    const pid = launcher(cfg.dotnet, args, cfg.repoRoot, logFile);
    state.runs[project] = { pid, target: "local", startedAt: nowUtc(), logFile };
  } else {
    const server = opts.server ?? "";
    if (!/^[A-Za-z0-9._@-]+$/.test(server)) throw new HttpError(400, "Server name required (ssh host alias).");
    const cmd = `cd '${cfg.remoteDir}' && SIM_PROJECT='${project}' bash scripts/sim-runner.sh ${opts.resume ? "resume" : "start"}`;
    fs.mkdirSync(path.dirname(logFile), { recursive: true });
    fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: ssh ${server} ${cmd}\n`);
    const res = await runner("ssh", [...SshTransport.sshOptions, server, cmd]);
    fs.appendFileSync(logFile, res.stdout + res.stderr);
    state.runs[project] = { pid: -1, target: "server", startedAt: nowUtc(), logFile, server };
  }
  saveState(cfg, state);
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
