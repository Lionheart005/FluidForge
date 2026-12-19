import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { createApp } from "../src/app.js";
import { sanitizeFileName } from "../src/attachments.js";
import { makeTestRepo } from "./helpers.js";

/** SI-7: documents, images and drawings attached to the brief. */
describe("brief attachments (upload, AGENT_BRIEF.md, sign-off change detection)", () => {
  let cleanup = () => {};
  afterEach(() => cleanup());

  const json = async (res: Response) => ({ status: res.status, body: (await res.json()) as any });
  const PNG = Buffer.from("89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000d49444154789c6300010000050001", "hex");
  const PDF = Buffer.from("%PDF-1.4\n1 0 obj << >> endobj\ntrailer << >>\n%%EOF\n");

  function form(files: { name: string; data: Buffer }[], fields: Record<string, string> = {}): FormData {
    const f = new FormData();
    for (const x of files) f.append("file", new File([new Uint8Array(x.data)], x.name));
    for (const [k, v] of Object.entries(fields)) f.append(k, v);
    return f;
  }

  it("stores uploads in .control-room/attachments, lists them in the brief and in AGENT_BRIEF.md", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    const up = await json(await app.request("/api/projects/DemoManifold/attachments", {
      method: "POST", body: form([{ name: "Lastenheft Ölpumpe.pdf", data: PDF }, { name: "sketch.png", data: PNG }], { description: "flange pattern", binding: "true" })
    }));
    expect(up.status).toBe(200);
    expect(up.body.attachments.map((a: any) => a.File)).toEqual(["Lastenheft_Olpumpe.pdf", "sketch.png"]);
    expect(up.body.attachments[0]).toMatchObject({ Kind: "Requirements", Binding: true, SizeBytes: PDF.length });
    expect(up.body.attachments[1].Kind).toBe("Image");
    const dir = path.join(t.root, "src/projects/DemoManifold/.control-room/attachments");
    expect(fs.readdirSync(dir).sort()).toEqual(["Lastenheft_Olpumpe.pdf", "sketch.png"]);

    const md = fs.readFileSync(path.join(t.root, "src/projects/DemoManifold/.control-room/AGENT_BRIEF.md"), "utf8");
    expect(md).toContain("## Attachments (read these before you start)");
    expect(md).toContain("`src/projects/DemoManifold/.control-room/attachments/Lastenheft_Olpumpe.pdf` — Requirements, **binding requirements**: flange pattern.");

    // Served inline with its content type; a second upload with the same name gets a suffix.
    const served = await app.request("/api/projects/DemoManifold/attachments/sketch.png");
    expect(served.headers.get("content-type")).toBe("image/png");
    const again = await json(await app.request("/api/projects/DemoManifold/attachments", { method: "POST", body: form([{ name: "sketch.png", data: PNG }]) }));
    expect(again.body.added[0].File).toBe("sketch_2.png");

    // The form may edit kind/description/binding but can neither add nor drop files or change hashes.
    const brief = (await json(await app.request("/api/projects/DemoManifold/brief"))).body.brief;
    const edited = { ...brief, Attachments: [{ ...brief.Attachments[1], Kind: "Drawing", Sha256: "0".repeat(64) }, { File: "evil.pdf", Sha256: "x", SizeBytes: 1, Kind: "Other", Binding: false }] };
    const put = await json(await app.request("/api/projects/DemoManifold/brief", { method: "PUT", body: JSON.stringify(edited), headers: { "Content-Type": "application/json" } }));
    expect(put.status).toBe(200);
    expect(put.body.brief.Attachments.map((a: any) => a.File)).toEqual(["Lastenheft_Olpumpe.pdf", "sketch.png", "sketch_2.png"]);
    expect(put.body.brief.Attachments[1]).toMatchObject({ Kind: "Drawing", Sha256: brief.Attachments[1].Sha256 });

    const del = await json(await app.request("/api/projects/DemoManifold/attachments/sketch_2.png", { method: "DELETE" }));
    expect(del.body.attachments.map((a: any) => a.File)).toEqual(["Lastenheft_Olpumpe.pdf", "sketch.png"]);
    expect(fs.existsSync(path.join(dir, "sketch_2.png"))).toBe(false);
  });

  it("refuses unknown types, empty files, path tricks and uploads before the brief is saved", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    expect((await app.request("/api/projects/DemoManifold/attachments", { method: "POST", body: form([{ name: "run.exe", data: PDF }]) })).status).toBe(415);
    expect((await app.request("/api/projects/DemoManifold/attachments", { method: "POST", body: form([{ name: "empty.pdf", data: Buffer.alloc(0) }]) })).status).toBe(400);
    expect((await app.request("/api/projects/DemoManifold/attachments/..%2F..%2Fproject.json")).status).toBe(400);
    fs.mkdirSync(path.join(t.root, "src/projects/NewPart"), { recursive: true });
    expect((await app.request("/api/projects/NewPart/attachments", { method: "POST", body: form([{ name: "a.pdf", data: PDF }]) })).status).toBe(409);
    expect(sanitizeFileName("../../.hidden name (v2).STEP")).toBe("hidden_name_v2.step");
  });

  it("reports attachments added, replaced or removed after sign-off", async () => {
    const t = makeTestRepo(); cleanup = t.cleanup;
    const app = createApp(t.cfg);
    await app.request("/api/projects/DemoManifold/attachments", { method: "POST", body: form([{ name: "spec.pdf", data: PDF }, { name: "view.png", data: PNG }]) });
    expect((await app.request("/api/projects/DemoManifold/signoff", { method: "POST", body: "{}", headers: { "Content-Type": "application/json" } })).status).toBe(200);
    let b = (await json(await app.request("/api/projects/DemoManifold/brief"))).body;
    expect(b.lock.Attachments.map((a: any) => a.File)).toEqual(["spec.pdf", "view.png"]);
    expect(b.attachmentChanges).toEqual([]);

    const dir = path.join(t.root, "src/projects/DemoManifold/.control-room/attachments");
    fs.writeFileSync(path.join(dir, "view.png"), Buffer.concat([PNG, Buffer.from([0])])); // replaced outside the Control Room
    fs.writeFileSync(path.join(dir, "extra.dxf"), "0\nEOF\n");
    fs.rmSync(path.join(dir, "spec.pdf"));
    b = (await json(await app.request("/api/projects/DemoManifold/brief"))).body;
    expect(b.attachmentChanges).toEqual([
      { file: "extra.dxf", change: "added" }, { file: "spec.pdf", change: "removed" }, { file: "view.png", change: "changed" }
    ]);

    // Signing off again refuses a brief whose listed files no longer match.
    const again = await json(await app.request("/api/projects/DemoManifold/signoff", { method: "POST", body: "{}", headers: { "Content-Type": "application/json" } }));
    expect(again.status).toBe(422);
    expect(again.body.problems.join(" ")).toContain("spec.pdf is listed in the brief but the file is missing");
  });
});
