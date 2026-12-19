import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { buildLogbook, changeCards, readEntries, validateStatus } from "../src/logbook.js";
import { loadRunData } from "../src/runs.js";
import { SchemaRegistry } from "../src/schemas.js";
import { makeTestRepo } from "./helpers.js";

describe("agent logbook, change cards and 'since your last visit' (6B.5, plan §2a.2/2a.4)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  it("validates entries against schemas/logbook.schema.json and keeps invalid lines visible", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const entries = readEntries(t.cfg, new SchemaRegistry(t.cfg.schemasDir), "DemoManifold");
    expect(entries).toHaveLength(7);
    const invalid = entries.filter(e => !e.valid);
    expect(invalid).toHaveLength(2);
    expect(invalid.find(e => e.raw === "{not json}")!.problems[0]).toMatch(/^not valid JSON/);
    expect(invalid.find(e => e.title?.startsWith("this line"))!.problems.join(" ")).toMatch(/title.*80/);
    expect(entries.find(e => e.type === "Result" && e.valid)!.attachments).toEqual(["convergence.svg"]);
  });

  it("builds one card per version: justified orange v2, unjustified red v3 with flags", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const schemas = new SchemaRegistry(t.cfg.schemasDir);
    const run = loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt");
    const cards = changeCards(run.specHistory, readEntries(t.cfg, schemas, "DemoManifold"));
    expect(cards.map(c => c.specVersion)).toEqual(["v3", "v2"]);
    const [v3, v2] = cards;
    expect(v3.displayClass).toBe("RequirementRelaxed");
    expect(v3.justification).toBe("missing");
    expect(v3.what.map(w => w.Text)).toContain("Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)");
    expect(v3.championBefore!.Id).toBe("Gen4_Var6");
    expect(v2.justification).toBe("given");
    expect(v2.why!.title).toBe("Mass weight 0.5 -> 0.3");
    expect(v2.displayClass).toBe("ObjectiveChanged");
  });

  it("silent spec change: a version without a SpecChange entry says 'No justification given' (justification=missing)", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const file = path.join(t.root, "src/projects/DemoManifold/.control-room/logbook/entries.jsonl");
    fs.writeFileSync(file, fs.readFileSync(file, "utf8").replace('"specVersion":"v2"', '"specVersion":"v9"'));
    const run = loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt");
    const cards = changeCards(run.specHistory, readEntries(t.cfg, new SchemaRegistry(t.cfg.schemasDir), "DemoManifold"));
    expect(cards.every(c => c.justification === "missing")).toBe(true);
  });

  it("status.md rules and the deterministic since-last-visit strip", () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const run = loadRunData(t.cfg, "DemoManifold", "local", "workflow/opt");
    const data = buildLogbook(t.cfg, new SchemaRegistry(t.cfg.schemasDir), "DemoManifold", [run], "2026-12-17T12:00:00Z");
    expect(data.status.problems).toEqual([]);
    expect(data.sinceLastVisit.evaluations).toBe(49);           // all rows are spec v3 (first seen after the visit)
    expect(data.sinceLastVisit.specChanges).toEqual({ ObjectiveChanged: 1, RequirementRelaxed: 1 });
    expect(data.sinceLastVisit.failures).toBe(5);
    expect(data.sinceLastVisit.bestImprovement!.classification).toBe("NoSignificantImprovement");
    const later = buildLogbook(t.cfg, new SchemaRegistry(t.cfg.schemasDir), "DemoManifold", [run], "2026-12-18T09:00:00Z");
    expect(later.sinceLastVisit.evaluations).toBe(0);
    expect(validateStatus("## Current goal\nx")).toContain("missing heading '## Last result'");
  });
});
