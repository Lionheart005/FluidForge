// Starts the Control Room against a fresh temporary copy of the synthetic DemoManifold fixture (a real git
// repository) and serves the built web app (npm run build). Used by Playwright's webServer.
import { serve } from "@hono/node-server";
import { createApp } from "../server/src/app.js";
import { LocalDirectoryTransport } from "../server/src/sync/transports.js";
import { makeTestRepo } from "../server/test/helpers.js";
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const port = Number(process.env.E2E_PORT ?? 5199);
const launched: string[][] = [];
// Fake launcher: records the command and starts a harmless detached `sleep` so Stop has a real process group to signal.
const { cfg, root } = makeTestRepo({
  launcher: (cmd, args) => {
    launched.push([cmd, ...args]);
    const child = spawn("sleep", ["900"], { detached: true, stdio: "ignore" });
    child.unref();
    return child.pid ?? -1;
  },
  // Fake build (K1): the real one runs `dotnet build`; here the placeholder DLL below stands for its output.
  builder: async (_cfg, logFile) => { fs.appendFileSync(logFile, "fake dotnet build: Build succeeded.\n"); return { ok: true, exitCode: 0 }; }
});

// A "server" whose results are a local directory: the Sync button exercises the real selection and swap logic.
// (outside the repository, so it does not show up as an untracked change in the integrity check)
const serverMirror = fs.mkdtempSync(path.join(os.tmpdir(), "ff-fake-server-"));
fs.cpSync(path.join(root, "results"), serverMirror, { recursive: true });
cfg.transport = new LocalDirectoryTransport(cfg.repoRoot, serverMirror);
// The local "Launch run" copies the built DLL folder; a placeholder file is enough because the launcher is injected.
fs.mkdirSync(path.dirname(cfg.appDll), { recursive: true });
fs.writeFileSync(cfg.appDll, "placeholder");

serve({ fetch: createApp(cfg).fetch, port, hostname: "127.0.0.1" }, () => {
  console.log(`[e2e] Control Room fixture server on http://127.0.0.1:${port} (repo ${root})`);
});
process.on("SIGTERM", () => {
  fs.rmSync(root, { recursive: true, force: true });
  fs.rmSync(serverMirror, { recursive: true, force: true });
  process.exit(0);
});
