import fs from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { realRepo } from "./helpers.js";

/**
 * Plan §7 "Zero LLM Dependency Check": no LLM SDK and no AI API endpoint anywhere in src/FluidForge/, studio/ or
 * tools/ -- checked on every resolved npm package (package-lock.json), every .NET PackageReference and the sources.
 */
const BANNED_PACKAGES = /(^|\/)(@anthropic-ai|anthropic|openai|@ai-sdk|ai|langchain|@langchain|@google\/generative-ai|@google\/genai|cohere-ai|@mistralai|ollama|llamaindex|@huggingface)(\/|$)/i;
const BANNED_NUGET = /(Anthropic|OpenAI|SemanticKernel|Microsoft\.Extensions\.AI|Azure\.AI|LLamaSharp|Mistral)/i;
const BANNED_ENDPOINTS = /(api\.anthropic\.com|api\.openai\.com|generativelanguage\.googleapis\.com|api\.mistral\.ai|api\.cohere\.ai)/i;

function walk(dir: string, exts: string[], out: string[] = []): string[] {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    if (["node_modules", "bin", "obj", "dist", "test-results", "screenshots", ".git"].includes(e.name)) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) walk(p, exts, out);
    else if (exts.includes(path.extname(e.name))) out.push(p);
  }
  return out;
}

describe("zero LLM dependency (plan §7)", () => {
  it("no resolved npm package of studio/ is an LLM SDK", () => {
    const lock = JSON.parse(fs.readFileSync(path.join(realRepo, "studio", "package-lock.json"), "utf8"));
    const names = Object.keys(lock.packages ?? {}).map(k => k.replace(/^.*node_modules\//, "")).filter(Boolean);
    expect(names.length).toBeGreaterThan(50);
    expect(names.filter(n => BANNED_PACKAGES.test(n))).toEqual([]);
  });

  it("no .NET project references an LLM SDK", () => {
    const projects = [...walk(path.join(realRepo, "src"), [".csproj"]), ...walk(path.join(realRepo, "tools"), [".csproj"])];
    expect(projects.length).toBeGreaterThanOrEqual(2);
    for (const p of projects) expect(fs.readFileSync(p, "utf8")).not.toMatch(BANNED_NUGET);
  });

  it("no source file in src/FluidForge, studio or tools calls an AI API endpoint", () => {
    const files = [
      ...walk(path.join(realRepo, "src", "FluidForge"), [".cs"]),
      ...walk(path.join(realRepo, "studio"), [".ts", ".tsx", ".mjs"]),
      ...walk(path.join(realRepo, "tools"), [".cs"])
    ].filter(f => !f.endsWith("zeroLlm.test.ts"));
    expect(files.length).toBeGreaterThan(100);
    expect(files.filter(f => BANNED_ENDPOINTS.test(fs.readFileSync(f, "utf8")))).toEqual([]);
  });
});
