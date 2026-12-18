import fs from "node:fs";
import path from "node:path";
import type { AttachmentChange, BriefAttachment, ProjectBrief } from "../../shared/types.js";
import type { StudioConfig } from "./config.js";
import { exists, nowUtc, safeJoin, sha256Hex } from "./fsx.js";
import { controlRoomDir, HttpError } from "./projects.js";

/**
 * SI-7: documents, images and drawings attached to the project brief. Files live in
 * `src/projects/<Name>/.control-room/attachments/` (ignored by git, excluded from the server deploy) and are listed with
 * their SHA-256 in `project_brief.json`; the sign-off stores the hashes so later changes are reported.
 */
export const ATTACHMENTS_DIR = "attachments";
export const MAX_ATTACHMENT_BYTES = 50 * 1024 * 1024;
export const ATTACHMENT_KINDS = ["Requirements", "Drawing", "Image", "ReferenceGeometry", "Other"] as const;

/** Accepted file types: content type for serving and the kind proposed on upload. Everything else is refused. */
export const ATTACHMENT_TYPES: Record<string, { contentType: string; kind: BriefAttachment["Kind"] }> = {
  ".pdf": { contentType: "application/pdf", kind: "Requirements" },
  ".docx": { contentType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", kind: "Requirements" },
  ".md": { contentType: "text/markdown; charset=utf-8", kind: "Requirements" },
  ".txt": { contentType: "text/plain; charset=utf-8", kind: "Requirements" },
  ".xlsx": { contentType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", kind: "Requirements" },
  ".csv": { contentType: "text/csv; charset=utf-8", kind: "Requirements" },
  ".png": { contentType: "image/png", kind: "Image" },
  ".jpg": { contentType: "image/jpeg", kind: "Image" },
  ".jpeg": { contentType: "image/jpeg", kind: "Image" },
  ".svg": { contentType: "image/svg+xml", kind: "Drawing" },
  ".dxf": { contentType: "image/vnd.dxf", kind: "Drawing" },
  ".dwg": { contentType: "image/vnd.dwg", kind: "Drawing" },
  ".step": { contentType: "model/step", kind: "ReferenceGeometry" },
  ".stp": { contentType: "model/step", kind: "ReferenceGeometry" },
  ".stl": { contentType: "model/stl", kind: "ReferenceGeometry" }
};

/** Formats agents cannot read reliably: the view asks for an additional PDF/PNG export. */
export const CAD_ONLY_EXTENSIONS = [".dwg", ".dxf", ".step", ".stp"];

export function attachmentsDir(cfg: StudioConfig, project: string): string {
  return path.join(controlRoomDir(cfg, project), ATTACHMENTS_DIR);
}

/** Plain file name: letters, digits, '.', '_' and '-' only, no leading dot, at most 120 characters, extension kept. */
export function sanitizeFileName(original: string): string {
  const base = path.basename(original.replace(/\\/g, "/"));
  const ext = path.extname(base).toLowerCase();
  let stem = base.slice(0, base.length - ext.length).normalize("NFKD").replace(/[̀-ͯ]/g, "");
  stem = stem.replace(/[^A-Za-z0-9._-]+/g, "_").replace(/_+/g, "_").replace(/^[._-]+/, "").replace(/[._-]+$/, "");
  if (!stem) stem = "attachment";
  return stem.slice(0, 120 - ext.length) + ext;
}

function uniqueName(dir: string, name: string): string {
  const ext = path.extname(name);
  const stem = name.slice(0, name.length - ext.length);
  let candidate = name;
  for (let i = 2; exists(path.join(dir, candidate)); i++) candidate = `${stem}_${i}${ext}`;
  return candidate;
}

export function attachmentPath(cfg: StudioConfig, project: string, file: string): string {
  if (sanitizeFileName(file) !== file) throw new HttpError(400, "Invalid attachment name.");
  const p = safeJoin(attachmentsDir(cfg, project), file);
  if (!p) throw new HttpError(400, "Invalid attachment name.");
  return p;
}

/** Validates and stores an uploaded file; returns the new brief entry (not yet persisted in the brief). */
export function storeAttachment(cfg: StudioConfig, project: string, originalName: string, data: Buffer,
  meta: { kind?: string | null; description?: string | null; binding?: boolean }): BriefAttachment {
  const ext = path.extname(originalName).toLowerCase();
  const type = ATTACHMENT_TYPES[ext];
  if (!type) throw new HttpError(415, `File type '${ext || "(none)"}' is not accepted. Allowed: ${Object.keys(ATTACHMENT_TYPES).join(" ")}.`);
  if (data.length === 0) throw new HttpError(400, "The file is empty.");
  if (data.length > MAX_ATTACHMENT_BYTES) throw new HttpError(413, `The file is larger than ${MAX_ATTACHMENT_BYTES / 1024 / 1024} MB.`);
  const dir = attachmentsDir(cfg, project);
  fs.mkdirSync(dir, { recursive: true });
  const file = uniqueName(dir, sanitizeFileName(originalName));
  fs.writeFileSync(path.join(dir, file), data);
  const kind = (ATTACHMENT_KINDS as readonly string[]).includes(meta.kind ?? "") ? meta.kind as BriefAttachment["Kind"] : type.kind;
  return {
    File: file,
    Sha256: sha256Hex(data),
    SizeBytes: data.length,
    Kind: kind,
    Description: meta.description?.trim() || null,
    Binding: !!meta.binding,
    AddedUtc: nowUtc()
  };
}

export function deleteAttachmentFile(cfg: StudioConfig, project: string, file: string): void {
  const p = attachmentPath(cfg, project, file);
  if (exists(p)) fs.rmSync(p);
}

/**
 * The attachment list of a saved brief is owned by the server (upload/delete endpoints). A brief PUT from the form may
 * only change Kind, Description and Binding of existing entries; it can neither add nor remove files nor alter hashes.
 */
export function mergeAttachmentMetadata(existing: BriefAttachment[], incoming: BriefAttachment[] | undefined): BriefAttachment[] {
  const byFile = new Map((incoming ?? []).map(a => [a.File, a]));
  return existing.map(a => {
    const edit = byFile.get(a.File);
    if (!edit) return a;
    const kind = (ATTACHMENT_KINDS as readonly string[]).includes(edit.Kind) ? edit.Kind : a.Kind;
    return { ...a, Kind: kind, Description: edit.Description?.trim() || null, Binding: !!edit.Binding };
  });
}

/** Attachments whose file is missing or no longer matches the recorded hash (e.g. replaced outside the Control Room). */
export function attachmentProblems(cfg: StudioConfig, project: string, brief: ProjectBrief): string[] {
  const problems: string[] = [];
  for (const a of brief.Attachments ?? []) {
    const p = safeJoin(attachmentsDir(cfg, project), a.File);
    if (!p || !exists(p)) problems.push(`Attachment ${a.File} is listed in the brief but the file is missing.`);
    else if (sha256Hex(fs.readFileSync(p)) !== a.Sha256) problems.push(`Attachment ${a.File} was changed on disk after it was added; remove it and attach the new version.`);
  }
  return problems;
}

/** Compares the attachments signed off in the lock with the files on disk: added, removed and changed files. */
export function attachmentChanges(cfg: StudioConfig, project: string, signedOff: BriefAttachment[]): AttachmentChange[] {
  const dir = attachmentsDir(cfg, project);
  const onDisk = exists(dir) ? fs.readdirSync(dir).filter(f => fs.statSync(path.join(dir, f)).isFile()) : [];
  const changes: AttachmentChange[] = [];
  const known = new Set<string>();
  for (const a of signedOff) {
    known.add(a.File);
    const p = safeJoin(dir, a.File);
    if (!p || !exists(p)) changes.push({ file: a.File, change: "removed" });
    else if (sha256Hex(fs.readFileSync(p)) !== a.Sha256) changes.push({ file: a.File, change: "changed" });
  }
  for (const f of onDisk) if (!known.has(f)) changes.push({ file: f, change: "added" });
  return changes.sort((x, y) => x.file.localeCompare(y.file));
}

/** Markdown list for AGENT_BRIEF.md. */
export function renderAttachments(project: string, attachments: BriefAttachment[]): string {
  if (attachments.length === 0) return "- None.";
  return attachments.map(a => {
    const ext = path.extname(a.File).toLowerCase();
    const cad = CAD_ONLY_EXTENSIONS.includes(ext) ? " CAD format: if you cannot read it, ask the engineer for a PDF/PNG export in a `Question` entry." : "";
    return `- \`src/projects/${project}/.control-room/attachments/${a.File}\` — ${a.Kind}, ${a.Binding ? "**binding requirements**" : "background information"}${a.Description ? `: ${a.Description}` : ""}.${cad}`;
  }).join("\n");
}
