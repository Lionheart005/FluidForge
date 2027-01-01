import { useEffect, useState } from "react";
import type { ProjectTemplate } from "../../shared/templates";
import { api, useApi } from "../api";
import { BRIEF_HELP, INTENT_HELP, intentLabel } from "../../shared/briefHelp";
import { Button, ErrorLine, InfoTip, Panel } from "../ui";

interface TemplatesResponse { templates: ProjectTemplate[]; templateForIntent: Record<string, string>; physicsIntents: string[] }

/**
 * K3: start of the "engineer defines the brief -> agent builds the project" flow. Creates src/projects/<Name>/ with
 * `FluidForge --new-project` (the same command the agent and the CLI use) and then opens the brief of the new project.
 * Shown in the main area, not as an overlay: the confirmation dialog stays the app's only modal.
 */
export function NewProjectPanel({ onCreated, onCancel }: { onCreated: (name: string, intent: string) => void; onCancel: () => void }) {
  const res = useApi<TemplatesResponse>("/api/templates");
  const [name, setName] = useState("");
  const [intent, setIntent] = useState("InternalCfd");
  const [template, setTemplate] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (res.data) setTemplate(res.data.templateForIntent[intent] ?? res.data.templates[0]?.key ?? "");
  }, [res.data, intent]);

  const valid = /^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(name) && !!template;
  const create = async () => {
    setBusy(true); setError(null);
    try {
      await api("/api/projects", { method: "POST", json: { name, template } });
      onCreated(name, intent);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="max-w-[760px] p-px" data-testid="new-project">
      <Panel title="New project" actions={<><Button onClick={onCancel}>Cancel</Button><Button variant="primary" onClick={create} disabled={!valid || busy}>{busy ? "Creating…" : "Create and open brief"}</Button></>}>
        <div className="grid grid-cols-[180px_minmax(0,1fr)] items-center gap-x-3 gap-y-2 text-sm">
          <span className="flex items-center gap-1.5"><label htmlFor="np-name" className="text-fg-2">Project name</label><InfoTip help={BRIEF_HELP.ProjectName} /></span>
          <input id="np-name" className="mono" value={name} onChange={e => setName(e.target.value.trim())} placeholder="Propeller" autoFocus />
          <span className="flex items-center gap-1.5">
            <label htmlFor="np-intent" className="text-fg-2">Physics intent</label>
            <InfoTip help={BRIEF_HELP.PhysicsIntent} extra={INTENT_HELP[intent] ? <><span className="text-fg">{intentLabel(intent)}:</span> {INTENT_HELP[intent]}</> : null} />
          </span>
          <select id="np-intent" value={intent} onChange={e => setIntent(e.target.value)}>
            {(res.data?.physicsIntents ?? [intent]).map(i => <option key={i} value={i}>{intentLabel(i)}</option>)}
          </select>
          <span className="flex items-center gap-1.5"><label htmlFor="np-template" className="text-fg-2">Template</label><InfoTip help={BRIEF_HELP.Template} /></span>
          <select id="np-template" value={template} onChange={e => setTemplate(e.target.value)}>
            {(res.data?.templates ?? []).map(t => <option key={t.key} value={t.key}>{t.key} — {t.label}</option>)}
          </select>
        </div>
        <p className="mt-3 text-xs text-fg-2">
          Runs <span className="mono">FluidForge --new-project {name || "<Name>"} --template {template || "<Key>"}</span>: copies the template to
          <span className="mono"> src/projects/{name || "<Name>"}/</span> (local, gitignored) and replaces the placeholder name. The name becomes the C# class
          and namespace name. The template itself is never changed. Structural-only parts start from the <span className="mono">Fem</span> template
          (PicoGK solid → CalculiX, no CFD); coupled problems start from the template of their flow part and add FEM stages in <span className="mono">workflow.json</span>.
        </p>
        {!valid && name && <p className="mt-2 text-xs text-warn">Start with a letter, then letters, digits or underscores.</p>}
        <div className="mt-2"><ErrorLine error={error ?? res.error} /></div>
      </Panel>
    </div>
  );
}
