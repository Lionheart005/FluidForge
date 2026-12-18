import path from "node:path";
import { fileURLToPath } from "node:url";
import type { CommandRunner, SyncTransport } from "./sync/transports.js";
import type { Builder, ProcessLauncher } from "./runControl.js";

/**
 * Control Room configuration. The studio runs OUTSIDE src/FluidForge/ and reads the repository as plain files plus
 * `git` -- it never trusts integrity flags reported by the C# engine (plan section 2, Layer 1).
 */
export interface StudioConfig {
  repoRoot: string;
  projectsDir: string;
  resultsDir: string;
  /** Root of server syncs: <syncDir>/<Server>/<Project>/ (written by sim.ps1 pull-meta / the sync transport). */
  syncDir: string;
  /** Studio-private state (last visits, run PIDs); gitignored. */
  stateDir: string;
  schemasDir: string;
  templatesDir: string;
  /** FluidForge application DLL started by "Launch run" (local target). */
  appDll: string;
  dotnet: string;
  /** Built web app (vite build), served by the API server in production and in the e2e tests. */
  distDir: string;
  port: number;
  /** Remote directory of the repo on servers (sim.ps1 -RemoteDir). */
  remoteDir: string;
  transport?: SyncTransport;
  launcher?: ProcessLauncher;
  /** Build step before a local launch (K1); injectable so tests never run dotnet. */
  builder?: Builder;
  /** Runs short FluidForge CLI commands such as --new-project (K3); injectable for tests. */
  cliRunner?: CommandRunner;
}

const here = path.dirname(fileURLToPath(import.meta.url));

export function defaultRepoRoot(): string {
  // studio/server/src -> repo root
  return path.resolve(here, "..", "..", "..");
}

export function loadConfig(env: NodeJS.ProcessEnv = process.env, overrides: Partial<StudioConfig> = {}): StudioConfig {
  const repoRoot = path.resolve(overrides.repoRoot ?? env.STUDIO_REPO_ROOT ?? defaultRepoRoot());
  return {
    repoRoot,
    projectsDir: path.join(repoRoot, "src", "projects"),
    resultsDir: path.join(repoRoot, "results"),
    syncDir: path.join(repoRoot, env.STUDIO_SYNC_DIR ?? "server-results"),
    stateDir: path.resolve(env.STUDIO_STATE_DIR ?? path.join(repoRoot, "studio", ".studio-state")),
    schemasDir: path.join(repoRoot, "schemas"),
    templatesDir: path.join(repoRoot, "docs", "templates"),
    appDll: path.join(repoRoot, "src", "FluidForge", "bin", "Debug", "net9.0", "FluidForge.dll"),
    dotnet: env.STUDIO_DOTNET ?? "dotnet",
    distDir: path.resolve(here, "..", "..", "dist"),
    port: Number(env.STUDIO_PORT ?? 5180),
    remoteDir: env.STUDIO_REMOTE_DIR ?? "Documents/FluidForge",
    ...overrides
  };
}
