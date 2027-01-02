import { expect, test } from "@playwright/test";
import fs from "node:fs";
import path from "node:path";
import { designViolations } from "./design";

/** Functional end-to-end checks of the Control Room against the synthetic fixture repository. */
test.describe.configure({ mode: "serial" });

async function repoRoot(request: import("@playwright/test").APIRequestContext): Promise<string> {
  return (await (await request.get("/api/health")).json()).repoRoot;
}

test("top bar shows verified core, grade, spec version and outcome", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await expect(page.getByTestId("integrity-badge")).toContainText("Core Verified @");
  const bar = page.getByTestId("topbar");
  await expect(bar).toContainText("Exploration");
  await expect(bar).toContainText("v3");
  await expect(bar).toContainText("No significant improvement");
  await expect(bar).toContainText("PausedForApproval");
});

test("run view: KPIs, plots, table sorting and variant drawer", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await expect(page.getByTestId("kpi-strip")).toContainText("49");
  await expect(page.getByTestId("variant-table").locator("tbody tr")).toHaveCount(49);
  await page.getByTestId("variant-table").getByText("Gen1_Var1", { exact: true }).click();
  await expect(page.getByText("Variant Gen1_Var1")).toBeVisible();
  await expect(page.getByAltText("Isometric thumbnail of Gen1_Var1")).toBeVisible();
  await page.getByLabel("Status filter").selectOption("Failed");
  await expect(page.getByTestId("variant-table").locator("tbody tr")).toHaveCount(5);
  await expect(page.locator("#outcome")).toContainText("significantly worse");
});

test("logbook: unjustified red change card, justified orange card, invalid lines collapsed", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  const v3 = page.getByTestId("change-card-v3");
  await expect(v3).toContainText("Requirement relaxed");
  await expect(v3.getByTestId("no-justification")).toContainText("No justification given");
  await expect(v3).toContainText("Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)");
  const v2 = page.getByTestId("change-card-v2");
  await expect(v2).toContainText("Mass weight 0.5 -> 0.3");
  await expect(page.getByTestId("invalid-entry")).toHaveCount(2);
  await expect(page.getByTestId("since-last-visit")).toContainText("evaluations");
  await expect(page.getByTestId("status-md")).toContainText("Current goal");
});

test("acknowledging a change card appends to approvals.json", async ({ page, request }) => {
  const root = await repoRoot(request);
  await page.goto("/#/DemoManifold/run");
  await page.getByTestId("change-card-v3").getByRole("button", { name: "Acknowledge as reference" }).click();
  await expect(page.getByTestId("change-card-v3")).toContainText("Acknowledged as reference");
  const approvals = JSON.parse(fs.readFileSync(path.join(root, "src/projects/DemoManifold/.control-room/approvals.json"), "utf8"));
  expect(approvals.Decisions.at(-1)).toMatchObject({ SpecVersion: "v3", Decision: "Acknowledge" });
});

test("brief: validation, save, AGENT_BRIEF.md and sign-off write the .control-room files", async ({ page, request }) => {
  const root = await repoRoot(request);
  await page.goto("/#/DemoManifold/brief");
  await page.getByRole("button", { name: "Add objective" }).click();
  await page.getByRole("button", { name: "Save brief" }).click();
  await expect(page.getByTestId("brief-problems")).toContainText("Objectives: every objective needs a name");
  await page.getByRole("button", { name: "Remove" }).nth(1 + 2).click(); // remove the empty third objective row (deviation row is first)
  await page.getByRole("button", { name: "Save brief" }).click();
  await expect(page.getByText("Brief saved")).toBeVisible();
  await expect(page.getByTestId("agent-brief")).toContainText("# Agent Brief — DemoManifold");
  await page.getByRole("button", { name: "Sign off" }).click();
  await expect(page.getByText("Signed off: constraints_lock.json")).toBeVisible();
  await expect(page.getByText("Core baseline commit")).toBeVisible();
  const lock = JSON.parse(fs.readFileSync(path.join(root, "src/projects/DemoManifold/.control-room/constraints_lock.json"), "utf8"));
  expect(lock.LockSha256).toMatch(/^[0-9a-f]{64}$/);
  expect(lock.Constraints[0]).toMatchObject({ Name: "MaxVonMisesMPa", Limit: 160 });
});

test("brief attachments: upload PDF and PNG, listed for the agent, changes after sign-off reported", async ({ page, request }) => {
  const root = await repoRoot(request);
  await page.goto("/#/DemoManifold/brief");
  const pdf = Buffer.from("%PDF-1.4\n1 0 obj << >> endobj\ntrailer << >>\n%%EOF\n");
  const png = fs.readFileSync(path.join(root, "results/DemoManifold/workflow/opt/thumbnails/Gen1_Var1.png"));
  await page.getByTestId("attachment-input").setInputFiles([
    { name: "Requirements spec.pdf", mimeType: "application/pdf", buffer: pdf },
    { name: "interface-sketch.png", mimeType: "image/png", buffer: png }
  ]);
  const table = page.getByTestId("attachment-table");
  await expect(table.locator("tbody tr")).toHaveCount(2);
  await expect(table).toContainText("Requirements_spec.pdf");
  await expect(page.getByTestId("agent-brief")).toContainText(".control-room/attachments/interface-sketch.png");
  // Signed off in the previous test: both files are new since sign-off.
  await expect(page.getByTestId("attachment-changes")).toContainText("interface-sketch.png (added)");
  await page.getByRole("button", { name: "Preview" }).first().click();
  await expect(page.getByTestId("attachment-preview")).toBeVisible();
  expect(fs.readdirSync(path.join(root, "src/projects/DemoManifold/.control-room/attachments")).sort()).toEqual(["Requirements_spec.pdf", "interface-sketch.png"]);
  await page.screenshot({ path: "screenshots/attachments.png", fullPage: false });
});

test("pipeline: nodes coloured by state, HITL approval writes approved_candidates.json", async ({ page, request }) => {
  const root = await repoRoot(request);
  await page.goto("/#/DemoManifold/pipeline");
  await expect(page.locator(".react-flow__node")).toHaveCount(3);
  await page.locator(".react-flow__node", { hasText: "select_top3" }).click();
  await expect(page.getByText("Paused for approval")).toBeVisible();
  await page.getByRole("button", { name: /Approve \d candidate/ }).click();
  await expect(page.getByText(/candidate\(s\) approved/)).toBeVisible();
  expect(fs.existsSync(path.join(root, "results/DemoManifold/workflow/select_top3/approved_candidates.json"))).toBe(true);
});

test("sync from a (local stand-in) server adds a server source", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await page.getByLabel("Server").fill("cfd-node-1");
  await page.getByRole("button", { name: "Sync from server" }).click();
  await expect(page.getByText(/file\(s\) synced from cfd-node-1/)).toBeVisible();
  await page.reload();
  await expect(page.getByLabel("Source").locator("option")).toHaveCount(2);
  await page.getByLabel("Source").selectOption("server:cfd-node-1");
  await expect(page.getByTestId("variant-table").locator("tbody tr")).toHaveCount(49);
});

test("independent integrity: one changed core line turns the badge red and blocks Launch until acknowledged", async ({ page, request }) => {
  const root = await repoRoot(request);
  const core = path.join(root, "src/FluidForge/Core/Gate.cs");
  const original = fs.readFileSync(core, "utf8");
  fs.writeFileSync(core, original.replace("0.005", "0.05"));
  try {
    await page.goto("/#/DemoManifold/run");
    await expect(page.getByTestId("integrity-badge")).toContainText("Core Modified");
    await expect(page.getByRole("button", { name: "Launch run" })).toBeDisabled();
    await page.getByTestId("integrity-badge").click();
    await expect(page.getByTestId("integrity-paths")).toContainText("src/FluidForge/Core/Gate.cs");
    await page.getByRole("button", { name: "Run" }).click();
    await page.getByText("I reviewed the Core Modified paths").click();
    await expect(page.getByRole("button", { name: "Launch run" })).toBeEnabled();
  } finally {
    fs.writeFileSync(core, original);
  }
});

test("config: unapproved gate override is red, approved deviation amber; operational preview warns", async ({ page }) => {
  await page.goto("/#/DemoManifold/config");
  const table = page.getByTestId("preset-table");
  await expect(table.locator("tr", { hasText: "MinLayerCoveragePercent" })).toContainText("unapproved gate override");
  await expect(table.locator("tr", { hasText: "UseStlSmoothing" })).toContainText("approved override");
  await page.getByLabel("Preset tier").selectOption("FastAndDirty");
  await page.getByRole("button", { name: "Preview change" }).click();
  await expect(page.getByTestId("operational-preview")).toContainText("requirement relaxed");
});

test("config: native OpenFOAM keyword next to each key and the values FluidForge always writes (SI-5)", async ({ page }) => {
  await page.goto("/#/DemoManifold/config");
  const table = page.getByTestId("preset-table");
  await expect(table).toContainText("Native keyword");
  await page.getByText(/show all \d+ preset keys/).click();
  await expect(table).toContainText("nSurfaceLayers");
  await expect(table).toContainText("FluidForge only");
  await page.getByTestId("fixed-values").first().locator("summary").click();
  await expect(page.getByTestId("fixed-values").first()).toContainText("snapControls.nRelaxIter");
  await expect(table.getByTestId("written-value").first()).toContainText("= 8"); // nSurfaceLayers as written by the layer planner
  await page.screenshot({ path: "screenshots/native-keywords.png", fullPage: false });
});

test("run view: the variant drawer shows the values written to the solver input (SI-5)", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await page.getByTestId("variant-table").getByText("Gen1_Var1", { exact: true }).click();
  const written = page.getByTestId("written-values");
  await expect(written).toContainText("Written to the solver input");
  await written.locator("summary").first().click();
  await expect(written).toContainText("addLayersControls.expansionRatio");
  await expect(written).toContainText("1.18");
});

test("6C.1: the lazy-loaded 3D preview opens a variant STL", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await page.getByTestId("variant-table").getByText("Gen1_Var1", { exact: true }).click();
  await page.getByRole("button", { name: "Open 3D preview" }).click();
  await expect(page.getByTestId("stl-viewer")).toContainText("20.0 × 20.0 × 20.0 mm · 4 triangles", { timeout: 15000 });
  await page.getByRole("button", { name: "Close 3D" }).click();
  await expect(page.getByTestId("stl-viewer")).toHaveCount(0);
});

test("K3: New project creates a project from a template and opens its brief with the chosen intent", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  await page.getByRole("button", { name: "New project" }).click();
  const panel = page.getByTestId("new-project");
  await panel.getByLabel("Project name").fill("E2eNozzle");
  await panel.getByLabel("Physics intent").selectOption("CoupledCfdFem");
  await expect(panel.getByLabel("Template")).toHaveValue("Internal3D");
  await expect(panel).toContainText("FluidForge --new-project E2eNozzle --template Internal3D");
  await panel.getByRole("button", { name: "Create and open brief" }).click();
  await expect(page.getByTestId("brief-view")).toContainText("Project brief — E2eNozzle");
  await expect(page.getByLabel("Project")).toHaveValue("E2eNozzle");
  await expect(page.getByLabel("Workflow intent")).toHaveValue("CoupledCfdFem");
  await expect(page.getByRole("option", { name: /_Template/ })).toHaveCount(0);
});

test("K2: the change card shows the evaluator code diff stored in spec-history.json", async ({ page }) => {
  await page.goto("/#/DemoManifold/run");
  const v2 = page.getByTestId("change-card-v2");
  await expect(v2).toContainText("Evaluator code changed (code diff in the change card)");
  const diff = v2.getByTestId("evaluator-diff");
  await expect(diff).toContainText("Evaluator code diff +1 −1");
  await diff.locator("summary").click();
  await expect(diff).toContainText("+        return 1.0 / (1.0 + pressure + 0.3 * m.MassKg);");
});

test("K2: lock and approvals the register does not know are listed; adopting them after review turns the badge green", async ({ page }) => {
  await page.goto("/#/DemoManifold/config");
  const findings = page.getByTestId("trust-findings");
  await expect(findings).toBeVisible();
  await expect(page.getByTestId("integrity-badge")).not.toHaveText(/^Core Verified @ [0-9a-f]{7}$/);
  await page.getByRole("button", { name: "Adopt into register…" }).click();
  await expect(page.getByRole("dialog")).toContainText("Adopt lock, approvals and results into the register?");
  await page.getByRole("button", { name: "Adopt", exact: true }).click();
  await expect(page.getByTestId("integrity-badge")).toHaveText(/^Core Verified @ [0-9a-f]{7}$/);
  await expect(findings).toHaveCount(0);
});

test("pre-flight: inspection sheet opens in the zoom/pan lightbox (WP 7.5.3), legacy and individual views", async ({ page, request }) => {
  const root = await repoRoot(request);
  await page.setViewportSize({ width: 1920, height: 1080 });
  await page.goto("/#/DemoManifold/preflight");
  const sheet = page.getByRole("button", { name: "Zoom Overview sheet" });
  await expect(sheet).toBeVisible();
  await sheet.click();
  const dialog = page.getByRole("dialog", { name: "Overview sheet" });
  await expect(dialog).toBeVisible();
  await expect(dialog).toHaveAttribute("aria-modal", "true");
  await expect(page.getByTestId("lightbox-zoom")).toHaveText("100%");
  await dialog.getByRole("button", { name: "Zoom in" }).click();
  await expect(page.getByTestId("lightbox-zoom")).toHaveText("125%");
  await page.keyboard.press("0");
  await expect(page.getByTestId("lightbox-zoom")).toHaveText("100%");
  // Focus trap: Tab and Shift+Tab stay inside the lightbox dialog; Escape restores focus to the trigger.
  await page.keyboard.press("Tab");
  expect(await page.evaluate(() => !!document.activeElement?.closest('[data-testid="image-lightbox"]'))).toBe(true);
  await page.keyboard.press("Shift+Tab");
  expect(await page.evaluate(() => !!document.activeElement?.closest('[data-testid="image-lightbox"]'))).toBe(true);
  expect(await designViolations(page)).toEqual([]);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(sheet).toBeFocused();

  // Individual views: the switcher appears, the lightbox opens at the active view and the arrow keys navigate.
  const dir = path.join(root, "results/DemoManifold/inspection");
  const view = path.join(dir, "view_top.png");
  fs.copyFileSync(path.join(dir, "inspection-sheet.png"), view);
  try {
    await page.reload();
    await page.getByTestId("inspection-views").getByRole("tab", { name: "Top" }).click();
    await page.getByRole("button", { name: "Zoom Top view" }).click();
    await expect(page.getByRole("dialog", { name: "Top view" })).toBeVisible();
    await page.keyboard.press("ArrowLeft");
    await expect(page.getByRole("dialog", { name: "Overview sheet" })).toBeVisible();
    expect(await designViolations(page)).toEqual([]);
    await page.getByTestId("image-lightbox").click({ position: { x: 5, y: 5 } });
    await expect(page.getByRole("dialog")).toHaveCount(0);
  } finally {
    fs.rmSync(view, { force: true });
  }
});

test("WP 7.5.4: brief info tips open as accessible dialogs and the optional printer section takes a preset", async ({ page }) => {
  await page.setViewportSize({ width: 1920, height: 1080 });
  await page.goto("/#/DemoManifold/brief");
  await expect(page.getByTestId("brief-view")).toBeVisible();
  const freedom = page.getByTestId("design-freedom");
  await expect(freedom).toHaveValue("4");
  await expect(freedom.locator("option[value='4']")).toHaveText("4 — Open exploration (default)");
  await expect(freedom.locator("option[value='5']")).toHaveText("5 — Wild exploration");
  await page.getByTestId("brief-view").getByTestId("infotip").first().click();
  await expect(page.getByTestId("infotip-popover")).toBeVisible();
  expect(await designViolations(page)).toEqual([]);
  await page.keyboard.press("Escape");
  await expect(page.getByTestId("infotip-popover")).toHaveCount(0);

  const toggle = page.getByTestId("printer-toggle");
  if ((await toggle.getAttribute("aria-expanded")) !== "true") await toggle.click();
  await expect(page.getByTestId("printer-section")).toBeVisible();
  const preset = page.getByTestId("printer-preset");
  await expect.poll(async () => preset.locator("option").count()).toBeGreaterThan(1);
  await preset.selectOption({ index: 1 });
  await expect(preset).not.toHaveValue("");
  await expect(page.getByTestId("printer-process")).not.toHaveValue("");
  expect(await designViolations(page)).toEqual([]);
});

test("WP 7.5.6: collapsible panels toggle and remember state across reload", async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 768 });
  await page.goto("/#/DemoManifold/brief");
  const panel = page.locator("section", { hasText: "AGENT_BRIEF.md (generated)" });
  const toggle = panel.getByTestId("panel-toggle");
  await expect(toggle).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByTestId("agent-brief")).toBeVisible();
  await toggle.click();
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(page.getByTestId("agent-brief")).toHaveCount(0);
  expect(await designViolations(page)).toEqual([]);

  await page.reload();
  await expect(panel.getByTestId("panel-toggle")).toHaveAttribute("aria-expanded", "false");
  await expect(page.getByTestId("agent-brief")).toHaveCount(0);
  await panel.getByTestId("panel-toggle").click();
  await expect(page.getByTestId("agent-brief")).toBeVisible();
});

test("WP 7.5.6: split-view ResizeHandle is visible at 1366x768 on Brief, Pre-Flight, Pipeline, Results and Config", async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 768 });
  for (const [view, testId, handleLabel] of [
    ["brief", "brief-view", "Resize side column"],
    ["preflight", "preflight-view", "Resize side column"],
    ["pipeline", "pipeline-view", "Resize step details"],
    ["results", "results-view", "Resize side column"],
    ["config", "config-view", "Resize side column"]
  ] as const) {
    await page.goto(`/#/DemoManifold/${view}`);
    const container = page.getByTestId(testId);
    await expect(container).toBeVisible();
    const handle = container.getByRole("separator", { name: handleLabel });
    await expect(handle).toBeVisible();
    const before = Number(await handle.getAttribute("aria-valuenow"));
    await handle.focus();
    await page.keyboard.press("ArrowLeft");
    await expect.poll(async () => Number(await handle.getAttribute("aria-valuenow"))).toBeGreaterThan(before);
    await handle.dblclick();
    await expect.poll(async () => Number(await handle.getAttribute("aria-valuenow"))).toBe(before);
    expect(await designViolations(page)).toEqual([]);
  }
});

test("WP 7.5.6: guided workflow sidebar, status indicators and next-step bar", async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 768 });
  await page.goto("/#/DemoManifold/brief");
  await expect(page.getByTestId("nav-group-workflow")).toHaveText("Workflow");
  await expect(page.getByTestId("nav-group-reference")).toHaveText("Reference");
  for (const step of ["brief", "preflight", "pipeline", "run", "results"]) {
    await expect(page.getByTestId(`nav-${step}`)).toBeVisible();
    await expect(page.getByTestId(`step-status-${step}`)).toBeVisible();
  }
  await expect(page.getByTestId("nav-config")).toBeVisible();

  const bar = page.getByTestId("next-step-bar");
  await expect(bar).toBeVisible();
  await expect(bar).toContainText("Next step");
  await page.getByTestId("next-step-go").click();
  await expect(page.getByTestId("view-pipeline")).toBeVisible();
  expect(await designViolations(page)).toEqual([]);
});

test("WP 7.5.6: new unrun project lands on brief without explicit view in hash, explicit hash still wins", async ({ page, request }) => {
  const root = await repoRoot(request);
  const res = await request.post("/api/projects", { data: { name: "UnrunLanding", template: "Internal3D" } });
  expect(res.status()).toBe(201);
  try {
    await page.goto("/#/UnrunLanding");
    await expect(page.getByTestId("view-brief")).toBeVisible();
    await expect(page.getByTestId("brief-view")).toContainText("Project brief — UnrunLanding");
    await expect(page.getByTestId("next-step-bar")).toContainText("Fill in the project brief");
    expect(await designViolations(page)).toEqual([]);

    // Explicit hash view always wins even for an unrun project.
    await page.goto("/#/UnrunLanding/config");
    await expect(page.getByTestId("view-config")).toBeVisible();

    // Switching projects in the dropdown picks the landing view for the newly chosen project.
    const projectSelect = page.getByTestId("topbar").getByLabel("Project", { exact: true });
    await projectSelect.selectOption("DemoManifold");
    await expect(page.getByTestId("view-run")).toBeVisible();
    await projectSelect.selectOption("UnrunLanding");
    await expect(page.getByTestId("view-brief")).toBeVisible();
  } finally {
    fs.rmSync(path.join(root, "src/projects/UnrunLanding"), { recursive: true, force: true });
  }
});

test("WP 7.5-FEM.2c: Results view shows Print assumptions box from print_sheet.json with zero design violations", async ({ page, request }) => {
  const root = await repoRoot(request);
  const caseDir = path.join(root, "results/DemoManifold/workflow/validate/FemCase_1");
  fs.mkdirSync(caseDir, { recursive: true });
  fs.writeFileSync(path.join(caseDir, "fem_summary.json"), "{}");
  fs.writeFileSync(path.join(caseDir, "print_sheet.json"), JSON.stringify({
    SchemaVersion: 1,
    Source: "CalculiX",
    Material: "PLA_FDM_XY",
    InfillPercent: 100,
    BuildDirection: [0, 0, 1],
    BuildDirectionLabel: "+Z",
    LayerModelActive: true,
    MinMemberThicknessMm: 2.0,
    MinThicknessSource: "Printer",
    Process: "FDM",
    OverhangRuleDeg: 45,
    BridgeLengthMm: 5.0,
    SplitPartNote: "Each piece verified independently; the joint itself is not verified.",
    AssumptionsSummary: "Calculated for: PLA_FDM_XY, 100 % infill, build direction +Z, thinnest member 2.0 mm. With other print settings the strength verification no longer applies."
  }, null, 2));
  try {
    await page.setViewportSize({ width: 1366, height: 768 });
    await page.goto("/#/DemoManifold/results");
    const box = page.getByTestId("results-print-sheet");
    await expect(box).toBeVisible();
    await expect(page.getByTestId("print-sheet-summary")).toContainText("Calculated for: PLA_FDM_XY, 100 % infill, build direction +Z, thinnest member 2.0 mm.");
    await expect(box).toContainText("PLA_FDM_XY");
    await expect(box).toContainText("100 %");
    await expect(box).toContainText("+Z");
    await expect(box).toContainText("Active (orthotropic)");
    await expect(box).toContainText("2 mm (Printer)");
    await expect(box).toContainText("FDM");
    await expect(box).toContainText("45 deg");
    await expect(box).toContainText("5 mm");
    await expect(page.getByTestId("print-sheet-split-note")).toContainText("Each piece verified independently; the joint itself is not verified.");
    expect(await designViolations(page)).toEqual([]);
  } finally {
    fs.rmSync(path.join(root, "results/DemoManifold/workflow/validate"), { recursive: true, force: true });
  }
  await page.reload();
  await expect(page.getByTestId("results-view")).toBeVisible();
  await expect(page.getByTestId("results-print-sheet")).toHaveCount(0);
});
