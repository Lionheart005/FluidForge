import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { acceptResults, recordLaunch, resultFindings } from "../src/resultWatch.js";
import { makeTestRepo } from "./helpers.js";

/** K5: the Control Room notices results that change after it has seen them -- locally and in synced server copies. */
describe("results changed after the fact (K5)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  function setup() {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const dir = path.join(t.root, "results/DemoManifold/workflow/opt");
    const csv = path.join(dir, "results.csv");
    const runInfo = (startedAt: string) => fs.writeFileSync(path.join(dir, "run-info.json"), JSON.stringify({ Format: 1, Project: "DemoManifold", StartedAt: startedAt, Status: "completed" }));
    runInfo("2026-12-17T20:55:00+00:00");
    fs.mkdirSync(path.join(dir, "resume"), { recursive: true });
    fs.writeFileSync(path.join(dir, "resume", "journal.jsonl"), "{\"h\":1}\n{\"e\":\"Gen0_Var0\"}\n");
    const edit = (fn: (lines: string[][], header: string[]) => void) => {
      const [header, ...rows] = fs.readFileSync(csv, "utf8").trimEnd().split("\n").map(l => l.split(";"));
      fn(rows, header);
      fs.writeFileSync(csv, [header, ...rows].map(l => l.join(";")).join("\n") + "\n");
    };
    const col = (header: string[], name: string) => header.map(h => h.replace(/^\uFEFF/, "")).indexOf(name);
    const key = (r: string[], header: string[]) => `Gen${r[col(header, "Iteration")]}_Var${r[col(header, "Variant")]}`;
    return { t, dir, csv, edit, col, key, runInfo };
  }

  it("is silent on first sight and while FluidForge only appends rows, columns and journal lines", () => {
    const { t, dir, edit } = setup();
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);
    edit((rows, header) => {
      header.push("NewMetric");
      rows.forEach(r => r.push("1.5"));
      rows.push([...rows[rows.length - 1]].map((v, i) => (i === 0 ? "99" : v)));
    });
    fs.appendFileSync(path.join(dir, "resume", "journal.jsonl"), "{\"e\":\"Gen1_Var0\"}\n");
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);
  });

  it("reports a changed value with file, row and column, and keeps reporting it", () => {
    const { t, edit, col, key } = setup();
    resultFindings(t.cfg, "DemoManifold");
    let before = "", id = "";
    edit((rows, header) => { const i = col(header, "Fitness"); before = rows[2][i]; id = key(rows[2], header); rows[2][i] = "0.999"; });

    const findings = resultFindings(t.cfg, "DemoManifold");
    expect(findings).toHaveLength(1);
    expect(findings[0]).toMatchObject({ severity: "bad", kind: "results", title: "Result changed after the fact", path: "results/DemoManifold/workflow/opt/results.csv" });
    expect(findings[0].detail).toBe(`Row ${id}, Fitness: ${before} → 0.999.`);
    expect(resultFindings(t.cfg, "DemoManifold")).toHaveLength(1);

    acceptResults(t.cfg, "DemoManifold");
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);
  });

  it("accepts the validator's disqualification, but not other edits of the same row", () => {
    const { t, edit, col, key } = setup();
    resultFindings(t.cfg, "DemoManifold");
    let id = "";
    edit((rows, header) => { id = key(rows[3], header); rows[3][col(header, "Disqualified")] = "1"; rows[3][col(header, "Fitness")] = "-1"; });
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);
    edit((rows, header) => { rows[3][col(header, "Feasible")] = rows[3][col(header, "Feasible")] === "1" ? "0" : "1"; });
    expect(resultFindings(t.cfg, "DemoManifold").map(f => f.detail)[0]).toMatch(new RegExp(`^Row ${id}, Feasible: `));
  });

  it("reports removed rows and a rewritten journal line", () => {
    const { t, dir, edit, key } = setup();
    resultFindings(t.cfg, "DemoManifold");
    let id = "";
    edit((rows, header) => { id = key(rows[5], header); rows.splice(5, 1); });
    fs.writeFileSync(path.join(dir, "resume", "journal.jsonl"), "{\"h\":1}\n{\"e\":\"forged\"}\n");
    const details = resultFindings(t.cfg, "DemoManifold").map(f => f.detail);
    expect(details).toContain("Line 2 changed.");
    expect(details).toContain(`Row ${id} was removed.`);
  });

  it("a new run started by the Control Room re-baselines silently; a foreign one is amber until accepted", () => {
    const { t, edit, col, runInfo } = setup();
    resultFindings(t.cfg, "DemoManifold");

    recordLaunch(t.cfg, "DemoManifold", "local");
    runInfo(new Date(Date.now() + 5_000).toISOString());
    edit((rows, header) => { rows[0][col(header, "Fitness")] = "0.123"; });
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);

    runInfo("2027-01-05T08:00:00+00:00");
    const amber = resultFindings(t.cfg, "DemoManifold");
    expect(amber).toEqual([expect.objectContaining({ severity: "warn", title: "New run not started by the Control Room" })]);
    acceptResults(t.cfg, "DemoManifold");
    expect(resultFindings(t.cfg, "DemoManifold")).toEqual([]);
  });

  it("watches synced server copies too: a value that differs from the previous sync is red", () => {
    const { t } = setup();
    const server = path.join(t.cfg.syncDir, "gpu1", "DemoManifold");
    fs.cpSync(path.join(t.root, "results/DemoManifold"), server, { recursive: true });
    resultFindings(t.cfg, "DemoManifold");
    const csv = path.join(server, "workflow/opt/results.csv");
    const lines = fs.readFileSync(csv, "utf8").split("\n");
    const fit = lines[0].split(";").indexOf("Fitness");
    const cells = lines[1].split(";"); cells[fit] = "7777"; lines[1] = cells.join(";");
    fs.writeFileSync(csv, lines.join("\n"));
    const f = resultFindings(t.cfg, "DemoManifold");
    expect(f.length).toBeGreaterThan(0);
    expect(f[0].path).toBe("server:gpu1/DemoManifold/workflow/opt/results.csv");
  });
});
