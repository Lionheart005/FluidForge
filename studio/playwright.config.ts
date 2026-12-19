import { defineConfig } from "@playwright/test";

const port = Number(process.env.E2E_PORT ?? 5199);

export default defineConfig({
  testDir: "e2e",
  timeout: 60_000,
  fullyParallel: false,
  workers: 1,
  reporter: [["list"]],
  outputDir: "test-results",
  use: {
    baseURL: `http://127.0.0.1:${port}`,
    colorScheme: "dark",
    deviceScaleFactor: 1
  },
  webServer: {
    // The web app must be built first: `npm run test:e2e` runs `vite build` before Playwright.
    command: "npx tsx e2e/serve-fixture.ts",
    url: `http://127.0.0.1:${port}/api/health`,
    reuseExistingServer: false,
    timeout: 60_000
  },
  projects: [{ name: "chromium", use: { browserName: "chromium" } }]
});
