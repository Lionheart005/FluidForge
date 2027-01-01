import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { readBrief, writeBrief } from "../src/brief.js";
import { printerNotices, PRINTERS_FILE } from "../src/printers.js";
import { SchemaRegistry } from "../src/schemas.js";
import { materialProcessWarning, PRINTER_CATALOG, printerFromPreset, type PrinterPreset } from "../../shared/printers.js";
import { git, makeTestRepo } from "./helpers.js";

/** WP 7.5.4: printer presets (catalog + own printers outside the repository) and the Pre-Flight printer notices. */
describe("printer presets and Pre-Flight printer notices (WP 7.5.4)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });

  function setup() {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const send = (url: string, method: string, body?: unknown) =>
      app.request(url, { method, body: body === undefined ? undefined : JSON.stringify(body), headers: { "Content-Type": "application/json" } });
    return { t, app, send };
  }

  it("lists the catalog and stores own printers in the state directory, never in the repository", async () => {
    const { t, app, send } = setup();
    const initial = await json(await app.request("/api/printers"));
    expect(initial.body.catalog.map((p: PrinterPreset) => p.Name)).toEqual(expect.arrayContaining(["Bambu Lab P1S", "Prusa MK4S", "EOS M 290 (LPBF)"]));
    expect(initial.body.own).toEqual([]);

    const saved = await json(await send("/api/printers", "POST", { Name: "Workshop Voron", Printer: { PresetName: "ignored", Process: "FDM", NozzleDiameterMm: 0.6, LineWidthMm: 0.65, BuildVolumeMm: { X: 300, Y: 300, Z: 280 } } }));
    expect(saved.status).toBe(201);
    expect(saved.body.printer).toMatchObject({ Id: "own:workshop-voron", Name: "Workshop Voron", Source: "own", Printer: { Process: "FDM", NozzleDiameterMm: 0.6 } });
    expect(saved.body.printer.Printer).not.toHaveProperty("PresetName");

    const file = path.join(t.cfg.stateDir, PRINTERS_FILE);
    expect(fs.existsSync(file)).toBe(true);
    expect(path.relative(t.cfg.repoRoot, file).startsWith(".state")).toBe(true); // the test state dir; default is outside the repo
    expect(git(t.root, "status", "--porcelain")).not.toContain(PRINTERS_FILE);
    expect(fs.readdirSync(path.join(t.root, "src/projects/DemoManifold/.control-room")).some(f => f.includes("printer"))).toBe(false);
    expect((await json(await app.request("/api/printers"))).body.own.map((p: PrinterPreset) => p.Name)).toEqual(["Workshop Voron"]);

    expect((await send("/api/printers", "POST", { Name: "", Printer: {} })).status).toBe(400);
    expect((await send("/api/printers", "POST", { Name: "Bad", Printer: { LineWidthMm: -1 } })).status).toBe(400);

    const deleted = await json(await send(`/api/printers/${encodeURIComponent("own:workshop-voron")}`, "DELETE"));
    expect(deleted.status).toBe(200);
    expect(deleted.body.own).toEqual([]);
    expect((await send(`/api/printers/${encodeURIComponent("catalog:bambu-p1s")}`, "DELETE")).status).toBe(404);
  });

  it("choosing a preset copies its values: later preset changes never alter the brief", () => {
    const preset: PrinterPreset = JSON.parse(JSON.stringify(PRINTER_CATALOG.find(p => p.Id === "catalog:prusa-mk4s")));
    const copied = printerFromPreset(preset);
    expect(copied).toEqual({ PresetName: "Prusa MK4S", Process: "FDM", NozzleDiameterMm: 0.4, LineWidthMm: 0.45, MinThicknessMm: null, BuildVolumeMm: { X: 250, Y: 210, Z: 220 }, BuildDirection: "+Z" });
    preset.Printer.LineWidthMm = 0.9;
    preset.Printer.BuildVolumeMm!.X = 999;
    expect(copied.LineWidthMm).toBe(0.45);
    expect(copied.BuildVolumeMm!.X).toBe(250);
  });

  it("warns gently about implausible material / process combinations", () => {
    for (const metal of ["AlSi10Mg_LPBF_StressRelieved", "Ti6Al4V_LPBF", "Steel_316L_LPBF", "CuCrZr"])
      expect(materialProcessWarning(metal, "FDM")).toMatch(/is a metal/);
    expect(materialProcessWarning("PLA_FDM_Z", "MetalLPBF")).toMatch(/is a polymer/);
    expect(materialProcessWarning("PA12_SLS", "FDM")).toMatch(/SLS/);
    expect(materialProcessWarning("PLA_FDM_Z", "FDM")).toBeNull();
    expect(materialProcessWarning("AlSi10Mg_LPBF_AsBuilt", "MetalLPBF")).toBeNull();
    expect(materialProcessWarning(null, "FDM")).toBeNull();
  });

  it("Pre-Flight: a bounding box larger than the build volume is a notice (never a blocker); none without a printer", async () => {
    const { t, app } = setup();
    const schemas = new SchemaRegistry(t.cfg.schemasDir);
    // Fixture bounding box: 142 x 96.5 x 31.2 mm.
    expect((await json(await app.request("/api/projects/DemoManifold/preflight"))).body).toMatchObject({ printer: null, printerNotices: [] });

    const small = { PresetName: "Tiny", Process: "FDM", BuildVolumeMm: { X: 120, Y: 120, Z: 120 }, BuildDirection: "+Z" };
    expect(writeBrief(t.cfg, schemas, "DemoManifold", { ...readBrief(t.cfg, "DemoManifold")!, Printer: small }).problems).toEqual([]);
    const pf = await json(await app.request("/api/projects/DemoManifold/preflight"));
    expect(pf.status).toBe(200);
    expect(pf.body.printer).toMatchObject({ PresetName: "Tiny" });
    expect(pf.body.printerNotices).toEqual([expect.stringMatching(/exceeds the build volume of Tiny \(120 × 120 × 120 mm\) along X/)]);

    const big = { ...small, BuildVolumeMm: { X: 256, Y: 256, Z: 256 } };
    writeBrief(t.cfg, schemas, "DemoManifold", { ...readBrief(t.cfg, "DemoManifold")!, Printer: big });
    expect((await json(await app.request("/api/projects/DemoManifold/preflight"))).body.printerNotices).toEqual([]);
  });

  it("Pre-Flight: the topology step of workflow.json is compared with the brief's direction, process and minimum thickness", () => {
    const printer = { Process: "MetalLPBF", MinThicknessMm: 0.4, LineWidthMm: 0.1, BuildDirection: "+Z" };
    const workflow = (step: Record<string, unknown>) => ({ Steps: [{ Id: "cfd", Type: "Optimize" }, { Id: "topopt_am", Type: "TopologyOptimize", ...step }] });
    expect(printerNotices(printer, null, workflow({ BuildDirection: [0, 0, 1], Options: { Process: "MetalLPBF", MinThicknessMm: 0.4, LineWidthMm: 0.1 } }))).toEqual([]);
    const notices = printerNotices(printer, null, workflow({ BuildDirection: [1, 0, 0], Process: "FDM" }));
    expect(notices).toEqual([
      expect.stringMatching(/BuildDirection \[1, 0, 0\] differs from the brief's build direction \+Z/),
      expect.stringMatching(/process FDM differs from the brief \(MetalLPBF\)/),
      expect.stringMatching(/minimum thickness not set \(brief: 0.4 mm\)/)
    ]);
    expect(printerNotices(printer, null, { Steps: [{ Id: "cfd", Type: "Optimize" }] })).toEqual([]); // no topology step
    expect(printerNotices(null, { BoundingBoxMm: { X: 1e6, Y: 1, Z: 1 } }, workflow({}))).toEqual([]); // printer-independent
  });
});
