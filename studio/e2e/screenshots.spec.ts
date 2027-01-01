import { expect, test, type Page } from "@playwright/test";
import fs from "node:fs";
import path from "node:path";

const VIEWS = ["brief", "preflight", "pipeline", "run", "config"] as const;
const SIZES = [{ width: 1920, height: 1080 }, { width: 1366, height: 768 }];
const OUT = path.resolve("screenshots");

import { designViolations } from "./design";

async function ready(page: Page, view: string) {
  await expect(page.getByTestId(`view-${view}`)).toBeVisible();
  await expect(page.getByTestId("integrity-badge")).not.toContainText("checking");
  await page.evaluate(() => document.fonts.ready);
  if (view === "run") await expect(page.getByTestId("plot-convergence").locator(".main-svg").first()).toBeVisible();
  if (view === "pipeline") await expect(page.locator(".react-flow__node").first()).toBeVisible();
  if (view === "preflight") await page.waitForFunction(() => Array.from(document.images).every(i => i.complete));
  await page.waitForTimeout(400);
}

for (const size of SIZES) {
  test.describe(`${size.width}x${size.height}`, () => {
    test.use({ viewport: size });
    for (const view of VIEWS) {
      test(`${view} view renders and follows the design language`, async ({ page }) => {
        await page.goto(`/#/DemoManifold/${view}`);
        await ready(page, view);
        expect(await designViolations(page)).toEqual([]);
        fs.mkdirSync(path.join(OUT, `${size.width}x${size.height}`), { recursive: true });
        await page.screenshot({ path: path.join(OUT, `${size.width}x${size.height}`, `${view}.png`) });
      });
    }
  });
}

test("confirmation dialog is the only overlay and uses the token shadow", async ({ page }) => {
  await page.setViewportSize({ width: 1920, height: 1080 });
  await page.goto("/#/DemoManifold/run");
  await ready(page, "run");
  await page.getByRole("button", { name: "Launch run" }).click();
  await page.getByRole("button", { name: "Stop", exact: true }).click();
  await expect(page.getByRole("dialog")).toBeVisible();
  expect(await designViolations(page)).toEqual([]);
  await page.screenshot({ path: path.join(OUT, "1920x1080", "confirm-stop.png") });
  await page.getByRole("button", { name: "Cancel" }).click();
  // Leave no (fake) run behind for later specs that expect an idle project.
  expect((await page.request.post("/api/projects/DemoManifold/control/stop")).ok()).toBe(true);
});
