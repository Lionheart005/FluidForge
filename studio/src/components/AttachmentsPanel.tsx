import { useRef, useState } from "react";
import type { AttachmentChange, BriefAttachment } from "../../shared/types";
import { api } from "../api";
import { BRIEF_HELP } from "../../shared/briefHelp";
import { Button, ErrorLine, InfoTip, Marker, Panel } from "../ui";
import { StlViewer } from "./StlViewer";

const KINDS: BriefAttachment["Kind"][] = ["Requirements", "Drawing", "Image", "ReferenceGeometry", "Other"];
const ACCEPT = ".pdf,.docx,.md,.txt,.xlsx,.csv,.png,.jpg,.jpeg,.svg,.dxf,.dwg,.step,.stp,.stl";
const CAD_ONLY = [".dwg", ".dxf", ".step", ".stp"];

const ext = (f: string) => (f.match(/\.[^.]+$/)?.[0] ?? "").toLowerCase();
const isImage = (f: string) => [".png", ".jpg", ".jpeg", ".svg"].includes(ext(f));
const size = (b: number) => (b >= 1024 * 1024 ? `${(b / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(b / 1024))} KB`);

/**
 * SI-7: documents, images and drawings attached to the brief. Upload and removal take effect immediately (files in
 * .control-room/attachments/, never in git, never on the server); kind, description and the binding flag are part of the
 * brief form and saved with "Save brief".
 */
export function AttachmentsPanel({ project, saved, attachments, onChange, onListChanged, changes }: {
  project: string;
  saved: boolean;
  attachments: BriefAttachment[];
  onChange: (next: BriefAttachment[]) => void;
  onListChanged: (next: BriefAttachment[]) => void;
  changes: AttachmentChange[];
}) {
  const p = encodeURIComponent(project);
  const input = useRef<HTMLInputElement>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [over, setOver] = useState(false);
  const [preview, setPreview] = useState<string | null>(null);
  const url = (f: string) => `/api/projects/${p}/attachments/${encodeURIComponent(f)}`;

  const upload = async (files: FileList | File[]) => {
    const list = Array.from(files);
    if (list.length === 0) return;
    setError(null); setBusy(true);
    try {
      const form = new FormData();
      for (const f of list) form.append("file", f);
      const res = await api<{ attachments: BriefAttachment[] }>(`/api/projects/${p}/attachments`, { method: "POST", body: form });
      onListChanged(res.attachments);
    } catch (e) {
      const body = (e as { body?: { problems?: string[] } }).body;
      setError(body?.problems?.join(" ") ?? (e as Error).message);
    } finally {
      setBusy(false);
      if (input.current) input.current.value = "";
    }
  };
  const remove = async (file: string) => {
    setError(null);
    try {
      const res = await api<{ attachments: BriefAttachment[] }>(url(file), { method: "DELETE" });
      onListChanged(res.attachments);
      if (preview === file) setPreview(null);
    } catch (e) { setError((e as Error).message); }
  };
  const upd = (file: string, patch: Partial<BriefAttachment>) => onChange(attachments.map(a => (a.File === file ? { ...a, ...patch } : a)));
  const cadOnly = attachments.some(a => CAD_ONLY.includes(ext(a.File))) && !attachments.some(a => [".pdf", ".png", ".jpg", ".jpeg", ".svg"].includes(ext(a.File)));

  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.brief.attachments" title="Attachments — documents, images, drawings" actions={<>
      <InfoTip help={BRIEF_HELP.Attachments} align="right" />
      <Button onClick={() => input.current?.click()} disabled={!saved || busy} title={saved ? "Add files" : "Save the brief first"}>Add files</Button>
    </>}>
      <input ref={input} type="file" multiple accept={ACCEPT} className="hidden" data-testid="attachment-input"
        onChange={e => e.target.files && upload(e.target.files)} />
      <div
        data-testid="attachment-dropzone"
        onDragOver={e => { e.preventDefault(); if (saved) setOver(true); }}
        onDragLeave={() => setOver(false)}
        onDrop={e => { e.preventDefault(); setOver(false); if (saved) upload(e.dataTransfer.files); }}
        className={`mb-2 border border-dashed px-3 py-3 text-sm ${over ? "border-accent bg-accent-dim text-fg" : "border-border text-fg-2"}`}
      >
        {saved
          ? <>Drop requirement documents (PDF, DOCX, MD, TXT, XLSX, CSV), images (PNG, JPG, SVG) or drawings and geometry (DXF, DWG, STEP, STL) here. Max. 50 MB per file. Files stay on this machine: <span className="mono">.control-room/attachments/</span> is never committed to git and never copied to the server.</>
          : <>Save the brief once before adding attachments (they are part of the brief).</>}
      </div>
      <ErrorLine error={error} />
      {busy && <div className="mb-2 text-sm text-fg-2">Uploading…</div>}
      {changes.length > 0 && (
        <div className="mb-2 text-sm" data-testid="attachment-changes">
          <Marker tone="warn" strong label={`Changed since sign-off: ${changes.map(c => `${c.file} (${c.change})`).join(", ")}. Sign off again to make them the reference.`} />
        </div>
      )}
      {cadOnly && (
        <div className="mb-2 text-sm"><Marker tone="warn" label="Only CAD files attached: agents cannot read DWG/DXF/STEP reliably. Add a PDF or PNG export of the drawing as well." /></div>
      )}
      {attachments.length > 0 ? (
        <table className="w-full text-sm" data-testid="attachment-table">
          <thead className="text-left text-xs text-fg-2">
            <tr><th className="w-14 font-normal" /><th className="font-normal">File</th><th className="w-40 font-normal">Kind</th><th className="font-normal">Description (what the agent should take from it)</th><th className="w-20 font-normal">Binding</th><th className="w-16 text-right font-normal">Size</th><th className="w-40" /></tr>
          </thead>
          <tbody>
            {attachments.map(a => (
              <tr key={a.File} className="border-t border-border align-middle">
                <td className="py-1">
                  {isImage(a.File)
                    ? <img src={url(a.File)} alt="" className="h-10 w-12 border border-border bg-bg object-contain" />
                    : <span className="mono inline-block w-12 border border-border py-2 text-center text-xs text-fg-2">{ext(a.File).slice(1).toUpperCase()}</span>}
                </td>
                <td className="mono break-all pr-2"><a className="text-accent hover:underline" href={url(a.File)} target="_blank" rel="noreferrer">{a.File}</a></td>
                <td><select className="w-full" value={a.Kind} onChange={e => upd(a.File, { Kind: e.target.value as BriefAttachment["Kind"] })}>{KINDS.map(k => <option key={k}>{k}</option>)}</select></td>
                <td><input className="w-full" value={a.Description ?? ""} onChange={e => upd(a.File, { Description: e.target.value })} placeholder="e.g. interface drawing, flange pattern binding" /></td>
                <td><label className="flex items-center gap-1.5 text-xs"><input type="checkbox" checked={a.Binding} onChange={e => upd(a.File, { Binding: e.target.checked })} />requirement</label></td>
                <td className="num text-right text-fg-2">{size(a.SizeBytes)}</td>
                <td className="whitespace-nowrap text-right">
                  {[".pdf", ".stl", ".png", ".jpg", ".jpeg", ".svg"].includes(ext(a.File)) && (
                    <Button variant="ghost" onClick={() => setPreview(preview === a.File ? null : a.File)}>{preview === a.File ? "Close" : "Preview"}</Button>
                  )}
                  <Button variant="ghost" onClick={() => remove(a.File)}>Remove</Button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : <div className="text-sm text-fg-3">No attachments.</div>}
      {preview && (
        <div className="mt-2 border border-border" data-testid="attachment-preview">
          {ext(preview) === ".pdf" && <iframe title={preview} src={url(preview)} className="h-[560px] w-full bg-bg" />}
          {isImage(preview) && <img src={url(preview)} alt={preview} className="max-h-[560px] w-full bg-bg object-contain" />}
          {ext(preview) === ".stl" && <StlViewer url={url(preview)} onClose={() => setPreview(null)} />}
        </div>
      )}
    </Panel>
  );
}
