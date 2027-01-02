import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { makeTestRepo } from "./helpers.js";

const PNG = Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), Buffer.from("fake-png-body")]);

/** Results tab: AI results overview and the raster-image endpoint (strict types, no path traversal, no symlink escape). */
describe("results summary and image endpoints", () => {
  let cleanup = () => {};
  const extra: string[] = [];
  afterEach(() => { cleanup(); for (const d of extra.splice(0)) fs.rmSync(d, { recursive: true, force: true }); });

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });

  function setup() {
    const t = makeTestRepo();
    cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const put = (rel: string, data: string | Buffer) => { const f = path.join(t.root, rel); fs.mkdirSync(path.dirname(f), { recursive: true }); fs.writeFileSync(f, data); return f; };
    const summary = async () => (await json(await app.request("/api/projects/DemoManifold/results/summary"))).body;
    const image = (p: string, extraQuery = "") => app.request(`/api/projects/DemoManifold/results/image?path=${encodeURIComponent(p)}${extraQuery}`);
    return { t, app, put, summary, image };
  }

  it("summarises design_summary.md, workflow, key figures and images with their sources", async () => {
    const { put, summary } = setup();
    put("src/projects/DemoManifold/media/hero.png", PNG);
    put("results/DemoManifold/plots/convergence.png", PNG);
    put("results/DemoManifold/plots/notes.txt", "not an image");
    put("results/DemoManifold/plots/vector.svg", "<svg onload='alert(1)'/>");
    put("results/DemoManifold/thumbnails/Gen1_Var1.png", PNG); // thumbnails are not gallery material
    const r = await summary();

    expect(r.summary).toMatchObject({ sourcePath: "src/projects/DemoManifold/design_summary.md", truncated: false });
    expect(r.summary.markdown.length).toBeGreaterThan(20);
    expect(r.summary.updatedAt).toMatch(/^\d{4}-\d{2}-\d{2}T/);

    expect(r.workflow).toMatchObject({ sourcePath: "results/DemoManifold/workflow-state.json", overallStatus: "PausedForApproval" });
    expect(r.workflow.steps.map((s: any) => [s.id, s.status])).toEqual([["opt", "Completed"], ["select_top3", "PausedForApproval"], ["validate", "Pending"]]);
    expect(r.workflow.steps[0].durationSec).toBe(4 * 3600 + 34 * 60); // 20:55 -> 01:29
    expect(r.workflow.steps[2].durationSec).toBeNull();
    expect(r.workflow.totalDurationSec).toBe(4 * 3600 + 35 * 60);

    expect(r.metrics.run).toMatchObject({ evaluations: 49, sourcePath: expect.stringMatching(/^results\/DemoManifold\/.*results\.csv$/) });
    expect(r.metrics.run.valid).toBeGreaterThan(0);
    expect(r.metrics.spec).toMatchObject({ currentVersion: "v3", outcome: "NoSignificantImprovement", versions: 3 });

    const refs = r.images.map((i: any) => i.ref);
    expect(refs[0]).toBe("media/hero.png"); // project media first
    expect(refs).toContain("results/plots/convergence.png");
    expect(refs).not.toContain("results/plots/vector.svg");
    expect(refs).not.toContain("results/plots/notes.txt");
    expect(refs.some((x: string) => x.includes("thumbnails"))).toBe(false);
    expect(r.images[0]).toMatchObject({ area: "media", name: "hero.png", sizeBytes: PNG.length });
  });

  it("prioritises design_summary.md and names the others; falls back in a fixed order", async () => {
    const { t, put, summary } = setup();
    put("results/DemoManifold/summary.md", "# generic\n");
    put("results/DemoManifold/results_summary.md", "# results summary\n");
    let r = await summary();
    expect(r.summary.sourcePath).toBe("src/projects/DemoManifold/design_summary.md");
    expect(r.otherSummaries.map((o: any) => o.sourcePath)).toEqual(["results/DemoManifold/results_summary.md", "results/DemoManifold/summary.md"]);

    fs.rmSync(path.join(t.root, "src/projects/DemoManifold/design_summary.md"));
    r = await summary();
    expect(r.summary).toMatchObject({ sourcePath: "results/DemoManifold/results_summary.md", markdown: "# results summary\n" });
    expect(r.otherSummaries.map((o: any) => o.sourcePath)).toEqual(["results/DemoManifold/summary.md"]);
  });

  it("is tolerant: broken JSON files and an empty project leave only the affected part empty", async () => {
    const { t, put, summary } = setup();
    put("results/DemoManifold/workflow-state.json", "{ not json");
    put("results/DemoManifold/summary.json", JSON.stringify({ Valid: 12, Label: "run A", Nested: { a: 1 }, List: [1, 2] }));
    let r = await summary();
    expect(r.workflow).toBeNull();
    expect(r.metrics.summaryJson).toEqual({ sourcePath: "results/DemoManifold/summary.json", entries: [{ key: "Valid", value: "12" }, { key: "Label", value: "run A" }] });
    expect(r.metrics.run.evaluations).toBe(49);

    put("results/DemoManifold/summary.json", "[1,2,3]");
    put("results/DemoManifold/workflow-state.json", JSON.stringify({ Steps: [null, 5, { StepId: "s", Status: 7, StartedUtc: "garbage" }], OverallStatus: 3 }));
    r = await summary();
    expect(r.metrics.summaryJson).toBeNull();
    expect(r.workflow.overallStatus).toBeNull();
    expect(r.workflow.steps).toEqual([expect.objectContaining({ id: "s", status: "Unknown", durationSec: null })]);

    fs.rmSync(path.join(t.root, "results"), { recursive: true, force: true });
    fs.rmSync(path.join(t.root, "src/projects/DemoManifold/design_summary.md"));
    r = await summary();
    expect(r).toMatchObject({ summary: null, workflow: null, images: [], hasResultsDir: false, metrics: { run: null, spec: null, summaryJson: null } });
  });

  it("caps the gallery at 40 images and says so", async () => {
    const { put, summary } = setup();
    for (let i = 0; i < 45; i++) put(`results/DemoManifold/gallery/img${String(i).padStart(2, "0")}.png`, PNG);
    const r = await summary();
    expect(r.images).toHaveLength(40);
    expect(r.imagesTruncated).toBe(true);
  });

  it("serves png / jpg / jpeg / webp from media/ and results/ with safe headers", async () => {
    const { put, image } = setup();
    put("src/projects/DemoManifold/media/a.png", PNG);
    put("results/DemoManifold/plots/b.JPG", Buffer.from([0xff, 0xd8, 0xff, 0xe0, 1, 2, 3]));
    put("results/DemoManifold/plots/c.jpeg", Buffer.from([0xff, 0xd8, 0xff, 0xe1, 1, 2, 3]));
    put("results/DemoManifold/plots/d.webp", Buffer.concat([Buffer.from("RIFF"), Buffer.from([1, 0, 0, 0]), Buffer.from("WEBPVP8 ")]));

    for (const [p, type] of [["media/a.png", "image/png"], ["results/plots/b.JPG", "image/jpeg"], ["results/plots/c.jpeg", "image/jpeg"], ["results/plots/d.webp", "image/webp"]] as const) {
      const res = await image(p);
      expect(res.status, p).toBe(200);
      expect(res.headers.get("content-type")).toBe(type);
      expect(res.headers.get("x-content-type-options")).toBe("nosniff");
      expect(res.headers.get("content-security-policy")).toContain("default-src 'none'");
    }
    expect(Buffer.from(await (await image("media/a.png")).arrayBuffer()).equals(PNG)).toBe(true);
  });

  it("refuses other types (svg!), bad prefixes, missing files and content that is not the claimed image", async () => {
    const { put, image } = setup();
    put("results/DemoManifold/plots/vector.svg", "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>");
    put("results/DemoManifold/plots/notes.txt", "x");
    put("results/DemoManifold/plots/fake.png", "<html><script>alert(1)</script></html>");
    put("src/projects/DemoManifold/design_summary.png", PNG);

    expect((await image("results/plots/vector.svg")).status).toBe(400);
    expect((await image("results/plots/notes.txt")).status).toBe(400);
    expect((await image("results/plots/fake.png")).status).toBe(400);
    expect((await image("results/plots/noext")).status).toBe(400);
    expect((await image("")).status).toBe(400);
    expect((await image("plots/a.png")).status).toBe(400); // neither media/ nor results/
    expect((await image("project/design_summary.png")).status).toBe(400);
    expect((await image("results/plots/none.png")).status).toBe(404);
    expect((await image("media/none.png")).status).toBe(404);
    expect((await image("results/plots")).status).toBe(400);
    expect((await image("results/plots/x.png%00.txt")).status).toBe(400);
  });

  it("blocks path traversal out of media/ and results/", async () => {
    const { t, put, image } = setup();
    put("results/OtherProject/secret.png", PNG);
    put("src/projects/DemoManifold/secret.png", PNG); // inside the project, but not in media/
    put("outside.png", PNG);
    for (const p of [
      "results/../OtherProject/secret.png", "results/../../outside.png", "media/../secret.png", "media/../../../outside.png",
      "results/plots/../../../outside.png", "results/..\\..\\outside.png", "media/..%2f..%2foutside.png"
    ]) {
      const res = await image(p);
      expect([403, 404], p).toContain(res.status);
      expect(res.status, p).not.toBe(200);
    }
    expect((await image("results/../OtherProject/secret.png")).status).toBe(403);
    expect((await image("media/../secret.png")).status).toBe(403);
    expect((await image(path.join(t.root, "outside.png"))).status).toBe(400); // absolute path
  });

  it("does not follow symlinks out of the allowed roots (file and directory links), and never lists them", async () => {
    const { t, put, image, summary } = setup();
    const outside = fs.mkdtempSync(path.join(os.tmpdir(), "ff-outside-"));
    extra.push(outside);
    fs.writeFileSync(path.join(outside, "secret.png"), PNG);
    put("results/DemoManifold/plots/real.png", PNG);
    try {
      fs.symlinkSync(path.join(outside, "secret.png"), path.join(t.root, "results/DemoManifold/plots/file-link.png"));
      fs.symlinkSync(outside, path.join(t.root, "results/DemoManifold/dir-link"));
      fs.mkdirSync(path.join(t.root, "src/projects/DemoManifold/media"), { recursive: true });
      fs.symlinkSync(path.join(outside, "secret.png"), path.join(t.root, "src/projects/DemoManifold/media/media-link.png"));
    } catch { return; } // symlinks not permitted on this platform

    expect((await image("results/plots/file-link.png")).status).toBe(403);
    expect((await image("results/dir-link/secret.png")).status).toBe(403);
    expect((await image("media/media-link.png")).status).toBe(403);
    expect((await image("results/plots/real.png")).status).toBe(200);

    const refs = (await summary()).images.map((i: any) => i.ref);
    expect(refs).toContain("results/plots/real.png");
    expect(refs.some((x: string) => x.includes("link"))).toBe(false);
  });

  it("rejects an invalid project name and unknown sources", async () => {
    const { app } = setup();
    expect((await app.request("/api/projects/..%2Fx/results/summary")).status).toBeGreaterThanOrEqual(400);
    expect((await app.request("/api/projects/_Template3D/results/summary")).status).toBe(409);
    expect((await app.request("/api/projects/DemoManifold/results/summary?source=evil")).status).toBe(400);
    expect((await app.request("/api/projects/DemoManifold/results/image?path=results/a.png&source=evil")).status).toBe(400);
  });

  it("reads print_sheet.json (WP 7.5-FEM.2c), prefers CalculiX over NativeGrower, else most recent", async () => {
    const { put, summary } = setup();
    // Missing by default
    expect((await summary()).printSheet).toBeNull();

    const growerOld = put("results/DemoManifold/workflow/grow/cand_1/print_sheet.json", JSON.stringify({
      SchemaVersion: 1, Source: "NativeGrower", Material: "CPE_FDM_XY", InfillPercent: 100,
      BuildDirection: [0, 0, 1], BuildDirectionLabel: "+Z", LayerModelActive: true,
      MinMemberThicknessMm: 2.5, MinThicknessSource: "PartScaleFallback", Process: null,
      OverhangRuleDeg: 45, BridgeLengthMm: 0,
      AssumptionsSummary: "Calculated for: CPE_FDM_XY, 100 % infill."
    }));
    const growerNew = put("results/DemoManifold/workflow/grow/cand_2/print_sheet.json", JSON.stringify({
      SchemaVersion: 1, Source: "NativeGrower", Material: "PLA_FDM_XY", InfillPercent: 100,
      BuildDirection: [1, 0, 0], BuildDirectionLabel: "+X", LayerModelActive: false,
      MinMemberThicknessMm: 2.0, MinThicknessSource: "Printer", Process: "FDM",
      OverhangRuleDeg: 45, BridgeLengthMm: 5.0,
      AssumptionsSummary: "Calculated for: PLA_FDM_XY, 100 % infill, build direction +X."
    }));
    const t0 = new Date("2026-01-01T10:00:00Z");
    const t1 = new Date("2026-01-01T11:00:00Z");
    const t2 = new Date("2026-01-01T12:00:00Z");
    fs.utimesSync(growerOld, t0, t0);
    fs.utimesSync(growerNew, t2, t2);

    // Without CalculiX, the most recent NativeGrower sheet wins.
    let r = await summary();
    expect(r.printSheet).toMatchObject({
      schemaVersion: 1, source: "NativeGrower", material: "PLA_FDM_XY", infillPercent: 100,
      buildDirection: [1, 0, 0], buildDirectionLabel: "+X", layerModelActive: false,
      minMemberThicknessMm: 2.0, minThicknessSource: "Printer", process: "FDM",
      overhangRuleDeg: 45, bridgeLengthMm: 5.0, splitPartNote: null,
      assumptionsSummary: "Calculated for: PLA_FDM_XY, 100 % infill, build direction +X.",
      sourcePath: "results/DemoManifold/workflow/grow/cand_2/print_sheet.json",
      otherCount: 1
    });

    // Adding an older CalculiX sheet next to fem_summary.json still beats the newer NativeGrower sheet.
    put("results/DemoManifold/workflow/validate/FemCase_1/fem_summary.json", "{}");
    const ccx = put("results/DemoManifold/workflow/validate/FemCase_1/print_sheet.json", JSON.stringify({
      SchemaVersion: 1, Source: "CalculiX", Material: "PLA_FDM_XY", InfillPercent: 100,
      BuildDirection: [0, 0, 1], BuildDirectionLabel: "+Z", LayerModelActive: true,
      MinMemberThicknessMm: 2.0, MinThicknessSource: "Printer", Process: "FDM",
      OverhangRuleDeg: 45, BridgeLengthMm: 5.0,
      SplitPartNote: "Joint faces verified with applied loads; adhesive/fastener joint not verified.",
      AssumptionsSummary: "Calculated for: PLA_FDM_XY, 100 % infill, build direction +Z, thinnest member 2.0 mm."
    }));
    fs.utimesSync(ccx, t1, t1);

    r = await summary();
    expect(r.printSheet).toMatchObject({
      source: "CalculiX", material: "PLA_FDM_XY", buildDirectionLabel: "+Z", layerModelActive: true,
      splitPartNote: "Joint faces verified with applied loads; adhesive/fastener joint not verified.",
      sourcePath: "results/DemoManifold/workflow/validate/FemCase_1/print_sheet.json",
      otherCount: 2
    });
  });

  it("tolerates invalid, non-object and partial print_sheet.json files without failing the summary", async () => {
    const { put, summary } = setup();
    put("results/DemoManifold/workflow/validate/broken/print_sheet.json", "{ not valid json");
    put("results/DemoManifold/workflow/validate/array/print_sheet.json", "[1, 2, 3]");
    expect((await summary()).printSheet).toBeNull();

    // A partial old-run file with missing fields is still accepted alongside invalid siblings.
    put("results/DemoManifold/workflow/validate/legacy/print_sheet.json", JSON.stringify({
      Material: "PLA", BuildDirection: [0, 1, 0]
    }));
    const r = await summary();
    expect(r.printSheet).toMatchObject({
      schemaVersion: null, source: null, material: "PLA", infillPercent: null,
      buildDirection: [0, 1, 0], buildDirectionLabel: null, layerModelActive: null,
      minMemberThicknessMm: null, minThicknessSource: null, process: null,
      overhangRuleDeg: null, bridgeLengthMm: null, splitPartNote: null, assumptionsSummary: null,
      sourcePath: "results/DemoManifold/workflow/validate/legacy/print_sheet.json",
      otherCount: 0
    });
    expect(r.metrics.run.evaluations).toBe(49);
  });

  it("reads Fem_SurfaceRemeshMaxDevMm from the newest fem_summary.json (WP 7.5-FEM.3B)", async () => {
    const { put, summary } = setup();
    expect((await summary()).femSummary).toBeNull();

    const unchanged = put("results/DemoManifold/workflow/validate/FemCase_1/fem_summary.json", JSON.stringify({
      Fem_SurfaceRemeshMaxDevMm: 0, Fem_UsedSurfaceRemesh: 0, Fem_Elements: 12000, Fem_TargetElementSizeMm: 0.667,
      Fem_MinWallThicknessMm: 2.0, Fem_MaxVonMisesMPa: 85.5, Fem_MinSafetyFactor: 3.2
    }));
    const remeshed = put("results/DemoManifold/workflow/validate/FemCase_2/fem_summary.json", JSON.stringify({
      Fem_SurfaceRemeshMaxDevMm: 0.042, Fem_UsedSurfaceRemesh: 1, Fem_Elements: 48000
    }));
    put("results/DemoManifold/workflow/validate/broken/fem_summary.json", "{ not valid json");
    fs.utimesSync(unchanged, new Date("2026-01-01T10:00:00Z"), new Date("2026-01-01T10:00:00Z"));
    fs.utimesSync(remeshed, new Date("2026-01-01T12:00:00Z"), new Date("2026-01-01T12:00:00Z"));

    let r = await summary();
    expect(r.femSummary).toMatchObject({
      surfaceRemeshMaxDevMm: 0.042, usedSurfaceRemesh: true, elements: 48000, targetElementSizeMm: null,
      minWallThicknessMm: null, maxVonMisesMPa: null, minSafetyFactor: null,
      sourcePath: "results/DemoManifold/workflow/validate/FemCase_2/fem_summary.json", otherCount: 1
    });

    fs.utimesSync(unchanged, new Date("2026-01-02T10:00:00Z"), new Date("2026-01-02T10:00:00Z"));
    r = await summary();
    expect(r.femSummary).toMatchObject({
      surfaceRemeshMaxDevMm: 0, usedSurfaceRemesh: false, elements: 12000, targetElementSizeMm: 0.667,
      minWallThicknessMm: 2.0, maxVonMisesMPa: 85.5, minSafetyFactor: 3.2,
      sourcePath: "results/DemoManifold/workflow/validate/FemCase_1/fem_summary.json"
    });
  });
});
