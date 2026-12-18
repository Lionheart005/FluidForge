import { serve } from "@hono/node-server";
import { createApp } from "./app.js";
import { loadConfig } from "./config.js";
import { LocalDirectoryTransport } from "./sync/transports.js";

const cfg = loadConfig();
// STUDIO_SYNC_SOURCE=<dir> replaces SSH with a local directory that mirrors a server's results/ (tests, mounted shares).
if (process.env.STUDIO_SYNC_SOURCE) cfg.transport = new LocalDirectoryTransport(cfg.repoRoot, process.env.STUDIO_SYNC_SOURCE);

const app = createApp(cfg);
serve({ fetch: app.fetch, port: cfg.port, hostname: process.env.STUDIO_HOST ?? "127.0.0.1" }, info => {
  console.log(`[studio] FluidForge Control Room API on http://${info.address}:${info.port} (repo ${cfg.repoRoot})`);
});
