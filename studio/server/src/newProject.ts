import fs from "node:fs";
import path from "node:path";
import { PROJECT_TEMPLATES } from "../../shared/templates.js";
import type { StudioConfig } from "./config.js";
import { nowUtc } from "./fsx.js";
import { HttpError, PRIVATE_ROOT_REL, PUBLIC_ROOT_REL, TEMPLATE_PREFIX } from "./projects.js";
import { defaultBuilder } from "./runControl.js";
import { defaultRunner } from "./sync/transports.js";

/**
 * "New project" (K3): runs `FluidForge --new-project <Name> --template <Key>`, the same command the CLI, the
 * PowerShell wrapper and the agent use. The Control Room builds first so the command is available, then starts the
 * built DLL. It never copies or renames files itself.
 */
export async function createProject(cfg: StudioConfig, body: { name?: string; template?: string; private?: boolean }): Promise<{ project: string; template: string; output: string }> {
  // SI-10: `private: true` creates the project in the optional second root src/projects-private/ (CLI flag --private).
  const isPrivate = body.private === true;
  const rootRel = isPrivate ? PRIVATE_ROOT_REL : PUBLIC_ROOT_REL;
  const targetRoot = isPrivate ? cfg.privateProjectsDir : cfg.projectsDir;
  const name = (body.name ?? "").trim();
  const template = PROJECT_TEMPLATES.find(t => t.key === body.template);
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(name) || name.startsWith(TEMPLATE_PREFIX))
    throw new HttpError(400, "Project name: start with a letter, then letters, digits or underscores (it becomes the C# class and namespace name).");
  if (!template) throw new HttpError(400, `Template: one of ${PROJECT_TEMPLATES.map(t => t.key).join(", ")}.`);
  // The name must be unique across BOTH roots (a clash would make every later lookup fail fast).
  for (const [dir, rel] of [[cfg.projectsDir, PUBLIC_ROOT_REL], [cfg.privateProjectsDir, PRIVATE_ROOT_REL]] as const) {
    const clash = fs.existsSync(dir) ? fs.readdirSync(dir).find(d => d.toLowerCase() === name.toLowerCase()) : undefined;
    if (clash) throw new HttpError(409, `${rel}/${clash}/ already exists. Nothing is overwritten.`);
  }

  const logFile = path.join(cfg.stateDir, "new-project.log");
  fs.mkdirSync(path.dirname(logFile), { recursive: true });
  fs.appendFileSync(logFile, `\n=== ${nowUtc()} Control Room: dotnet build (for --new-project ${name} --template ${template.key})\n`);
  const build = await (cfg.builder ?? defaultBuilder)(cfg, logFile);
  if (!build.ok || !fs.existsSync(cfg.appDll)) throw new HttpError(422, `Build failed (exit ${build.exitCode}); no project created. See ${logFile}.`);

  const args = [cfg.appDll, "--new-project", name, "--template", template.key, ...(isPrivate ? ["--private"] : [])];
  let output: string;
  try {
    const res = await (cfg.cliRunner ?? defaultRunner)(cfg.dotnet, args, { timeoutMs: 120_000, cwd: cfg.repoRoot });
    output = res.stdout + res.stderr;
  } catch (e) {
    const err = e as { stdout?: string; stderr?: string; message: string };
    output = `${err.stdout ?? ""}${err.stderr ?? ""}` || err.message;
    fs.appendFileSync(logFile, output);
    throw new HttpError(422, `FluidForge --new-project failed: ${output.trim().split(/\r?\n/).slice(-3).join(" ")}`);
  }
  fs.appendFileSync(logFile, output);
  if (!fs.existsSync(path.join(targetRoot, name))) throw new HttpError(500, `FluidForge reported success but ${rootRel}/${name}/ is missing.`);
  return { project: name, template: template.key, output };
}
