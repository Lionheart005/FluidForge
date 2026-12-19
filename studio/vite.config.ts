import { defineConfig } from "vitest/config";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

const apiPort = Number(process.env.STUDIO_PORT ?? 5180);

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: Number(process.env.STUDIO_WEB_PORT ?? 5173),
    strictPort: true,
    proxy: { "/api": `http://127.0.0.1:${apiPort}` }
  },
  build: { outDir: "dist", chunkSizeWarningLimit: 6000 },
  test: {
    include: ["server/test/**/*.test.ts", "src/**/*.test.ts", "shared/**/*.test.ts"],
    environment: "node",
    testTimeout: 30000
  }
});
