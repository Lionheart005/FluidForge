import { useMemo, useState } from "react";
import dagre from "@dagrejs/dagre";
import { Background, Controls, Handle, Position, ReactFlow, type Edge, type Node, type NodeProps } from "@xyflow/react";
import type { PresetDiffEntry } from "../../shared/types";
import { api, qs, useApi } from "../api";
import type { AppCtx } from "../App";
import { clampSize, ResizeHandle, useStoredSize, useViewportWidth } from "../components/ResizeHandle";
import { Button, ErrorLine, KV, Marker, Panel, type Tone } from "../ui";

interface GraphStage { Id: string; Solver: string; MetricPrefix?: string; InputGeometry?: string; InputField?: string | null; HasGate?: boolean; GateConstraintCount?: number; Calibrate?: boolean; RefinementFactorMultiplier?: number | null }
interface GraphNode { Id: string; Type: string; Summary?: string; PauseForApproval?: boolean; Stages?: GraphStage[] }
interface StepState { StepId: string; Status: string; StartedUtc?: string | null; FinishedUtc?: string | null; InputCandidateCount?: number; OutputCandidateCount?: number; ErrorMessage?: string | null }
interface Pipeline {
  graph: { WorkflowName?: string; PresetName?: string; Nodes: GraphNode[]; Edges: { From: string; To: string; Kind?: string; Label?: string }[] } | null;
  state: { OverallStatus?: string; Steps?: StepState[] } | null;
  nodeDetails: Record<string, { effectiveConfig: any; presetDiff: { Entries: PresetDiffEntry[] } | null; candidates: number | null; approvalPending: boolean }>;
  singleLoopConfig: any;
  root: string;
}

export const statusTone = (s?: string): Tone =>
  s === "Completed" ? "ok" : s === "Failed" ? "bad" : s === "PausedForApproval" ? "warn" : s === "Running" ? "run" : "neutral";

const NODE_W = 280;

function StepNode({ data, selected }: NodeProps<Node<{ node: GraphNode; state?: StepState; preset: Record<string, string> }>>) {
  const { node, state, preset } = data;
  const tone = statusTone(state?.Status);
  const border = { ok: "border-ok/70", bad: "border-bad", warn: "border-warn", run: "border-run", neutral: "border-border", accent: "border-accent" }[tone];
  return (
    <div className={`border bg-panel text-left ${selected ? "border-accent" : border}`} style={{ width: NODE_W }}>
      <Handle type="target" position={Position.Top} style={{ background: "#2A3038", border: 0, borderRadius: 0 }} />
      <div className="flex items-center justify-between border-b border-border px-2.5 py-1">
        <span className="text-xs uppercase tracking-wider text-fg-2">{node.Type}{node.PauseForApproval ? " · HITL" : ""}</span>
        <Marker tone={tone} label={<span className="text-xs">{state?.Status ?? "Pending"}</span>} />
      </div>
      <div className="px-2.5 py-1.5">
        <div className="mono text-sm text-fg">{node.Id}</div>
        {node.Summary && <div className="mono mt-0.5 text-[11px] leading-snug text-fg-2">{node.Summary}</div>}
        {(node.Stages ?? []).map(st => (
          <div key={st.Id} className="mt-1.5 border-t border-border/70 pt-1 text-[11px]">
            <div className="flex justify-between"><span className="mono text-fg">{st.Id}</span><span className="mono text-fg-2">{st.Solver}</span></div>
            <div className="mono text-fg-2">{preset[st.Id] ?? "preset: (simulation preset)"}</div>
            <div className="flex gap-2 text-fg-2">
              {st.HasGate && <span>gate {st.GateConstraintCount ? `(${st.GateConstraintCount})` : ""}</span>}
              {st.Calibrate && <span>calibrated mesh</span>}
              {st.InputField && <span className="mono">← {st.InputField}</span>}
            </div>
          </div>
        ))}
        {state && (state.InputCandidateCount || state.OutputCandidateCount) ? (
          <div className="mono mt-1 text-[11px] text-fg-2">candidates {state.InputCandidateCount ?? 0} → {state.OutputCandidateCount ?? 0}</div>
        ) : null}
      </div>
      <Handle type="source" position={Position.Bottom} style={{ background: "#2A3038", border: 0, borderRadius: 0 }} />
    </div>
  );
}

const nodeTypes = { step: StepNode };

/** Stage presets from a step's effective-config.json (simulation preset when the stage has none). */
function stagePresets(effectiveConfig: any): Record<string, string> {
  const sim = effectiveConfig?.Sections?.["simulation.json"]?.Values;
  const out: Record<string, string> = {};
  for (const st of sim?.Stages ?? []) out[st.Id] = st.Preset ?? sim?.Preset ?? "Custom";
  return out;
}

function layout(nodes: GraphNode[], edges: { From: string; To: string }[], heights: Record<string, number>) {
  const g = new dagre.graphlib.Graph();
  g.setGraph({ rankdir: "TB", nodesep: 40, ranksep: 56 });
  g.setDefaultEdgeLabel(() => ({}));
  for (const n of nodes) g.setNode(n.Id, { width: NODE_W, height: heights[n.Id] });
  for (const e of edges) g.setEdge(e.From, e.To);
  dagre.layout(g);
  return Object.fromEntries(nodes.map(n => { const p = g.node(n.Id); return [n.Id, { x: p.x - NODE_W / 2, y: p.y - heights[n.Id] / 2 }]; }));
}

/** 6B.3 + 6B.4 overlay: read-only pipeline from workflow-graph.json, coloured by workflow-state.json. */
export function PipelineView({ ctx }: { ctx: AppCtx }) {
  const p = encodeURIComponent(ctx.project);
  const pipe = useApi<Pipeline>(`/api/projects/${p}/pipeline${qs({ source: ctx.source === "local" ? null : ctx.source })}`, 10000);
  const [selected, setSelected] = useState<string | null>(null);
  const graph = pipe.data?.graph;
  // 7.5.6: resizable detail column from 1200 px on (width remembered, double-click resets).
  const vw = useViewportWidth();
  const twoCols = vw >= 1200;
  const side = useStoredSize("ff.layout.pipeline.sideWidth", 380, 320, 720);
  const sideMax = Math.max(320, Math.min(720, vw - 148 - 300 - 5 - 360));
  const sidePx = clampSize(side.size, 320, sideMax);

  const { nodes, edges } = useMemo(() => {
    if (!graph) return { nodes: [] as Node[], edges: [] as Edge[] };
    const states = new Map((pipe.data?.state?.Steps ?? []).map(s => [s.StepId, s]));
    // Height estimate for the dagre layout (header, id, wrapped summary at ~38 mono chars per line, stages, counts).
    const heights = Object.fromEntries(graph.Nodes.map(n => {
      const summaryLines = n.Summary ? Math.ceil(n.Summary.length / 38) : 0;
      const st = states.get(n.Id);
      const counts = st && (st.InputCandidateCount || st.OutputCandidateCount) ? 20 : 0;
      return [n.Id, 30 + 26 + summaryLines * 16 + (n.Stages?.length ?? 0) * 64 + counts + 12];
    }));
    const pos = layout(graph.Nodes, graph.Edges, heights);
    return {
      nodes: graph.Nodes.map(n => ({
        id: n.Id, type: "step", position: pos[n.Id], selected: selected === n.Id, draggable: false,
        data: { node: n, state: states.get(n.Id), preset: stagePresets(pipe.data?.nodeDetails[n.Id]?.effectiveConfig ?? pipe.data?.singleLoopConfig) }
      })),
      edges: graph.Edges.map(e => ({ id: `${e.From}-${e.To}`, source: e.From, target: e.To, label: e.Label, type: "smoothstep" }))
    };
  }, [graph, pipe.data, selected]);

  if (pipe.error) return <div className="p-4"><ErrorLine error={pipe.error} /></div>;
  if (pipe.data && !graph) {
    return (
      <div className="p-4 text-sm text-fg-2" data-testid="pipeline-view">
        No workflow-graph.json for this source yet. Generate it without running solvers:
        <pre className="mono mt-2 border border-border bg-bg p-2 text-fg">dotnet run --project src/FluidForge -- {ctx.project} --explain-workflow --format json --out results/{ctx.project}/workflow-graph.json</pre>
      </div>
    );
  }

  const node = graph?.Nodes.find(n => n.Id === selected) ?? null;
  return (
    <div className={`grid h-full gap-px bg-border ${twoCols ? "" : "grid-cols-1"}`} style={twoCols ? { gridTemplateColumns: `minmax(0,1fr) 5px ${sidePx}px` } : undefined} data-testid="pipeline-view">
      <Panel title={`Pipeline — ${graph?.WorkflowName ?? ctx.project}`} bodyClass="p-0" actions={
        <span className="flex gap-3 text-xs">
          {["Pending", "Running", "PausedForApproval", "Completed", "Failed"].map(s => <Marker key={s} tone={statusTone(s)} label={s} />)}
        </span>
      }>
        <div className="h-full min-h-[560px]">
          <ReactFlow nodes={nodes} edges={edges} nodeTypes={nodeTypes} fitView fitViewOptions={{ padding: 0.15, maxZoom: 1 }} nodesConnectable={false} nodesDraggable={false}
            elementsSelectable onNodeClick={(_, n) => setSelected(n.id)} onPaneClick={() => setSelected(null)} proOptions={{ hideAttribution: true }} minZoom={0.3}
            colorMode="dark" style={{ background: "#0F1114" }}>
            <Background color="#1D2227" gap={24} size={1} />
            <Controls showInteractive={false} position="bottom-left" />
          </ReactFlow>
        </div>
      </Panel>
      {twoCols && <ResizeHandle direction="col" grow={-1} size={sidePx} min={320} max={sideMax} onChange={side.set} onReset={side.reset} label="Resize step details" />}
      <div className="min-h-0 overflow-auto bg-bg">
        {node ? <NodeDetails ctx={ctx} node={node} pipe={pipe.data!} onChanged={pipe.reload} /> : (
          <Panel title="Step details"><p className="text-sm text-fg-2">Select a step to inspect its solver stages, presets, overrides and gates. The graph is read-only: workflow.json is authored in the project folder.</p></Panel>
        )}
      </div>
    </div>
  );
}

function NodeDetails({ ctx, node, pipe, onChanged }: { ctx: AppCtx; node: GraphNode; pipe: Pipeline; onChanged: () => void }) {
  const detail = pipe.nodeDetails[node.Id];
  const state = pipe.state?.Steps?.find(s => s.StepId === node.Id);
  const presets = stagePresets(detail?.effectiveConfig ?? pipe.singleLoopConfig);
  const overrides = (detail?.presetDiff?.Entries ?? []).filter(e => e.Status === "Overridden");
  const gates = (detail?.presetDiff?.Entries ?? []).filter(e => e.QualityGate);
  return (
    <div className="space-y-px bg-border">
      <Panel title={`${node.Type} · ${node.Id}`}>
        <div className="text-sm">
          <KV k="Status" v={<Marker tone={statusTone(state?.Status)} label={state?.Status ?? "Pending"} />} />
          <KV k="Started" v={state?.StartedUtc?.replace("T", " ").slice(0, 19) ?? "—"} />
          <KV k="Finished" v={state?.FinishedUtc?.replace("T", " ").slice(0, 19) ?? "—"} />
          <KV k="Candidates in → out" v={`${state?.InputCandidateCount ?? 0} → ${state?.OutputCandidateCount ?? 0}`} />
          {node.Summary && <KV k="Configuration" v={node.Summary} />}
          {state?.ErrorMessage && <div className="mt-2 text-bad">{state.ErrorMessage}</div>}
        </div>
      </Panel>
      {(node.Stages ?? []).length > 0 && (
        <Panel title="Solver stages">
          {node.Stages!.map(st => (
            <div key={st.Id} className="mb-2 border border-border p-2 text-sm last:mb-0">
              <div className="mono mb-1 text-fg">{st.Id} · {st.Solver}</div>
              <KV k="Preset" v={presets[st.Id] ?? pipe.graph?.PresetName ?? "—"} />
              <KV k="Metric prefix" v={st.MetricPrefix ?? "—"} />
              <KV k="Input geometry" v={st.InputGeometry ?? "—"} />
              {st.InputField && <KV k="Input field" v={st.InputField} />}
              <KV k="Mesh factor multiplier" v={st.RefinementFactorMultiplier ?? "inherited"} />
              <KV k="Stage gate" v={st.HasGate ? `${st.GateConstraintCount ?? 0} constraint(s)` : "none"} />
            </div>
          ))}
        </Panel>
      )}
      <Panel title={`Preset overrides (${overrides.length})`}>
        {overrides.length === 0 ? <p className="text-sm text-fg-2">{detail?.presetDiff ? "None." : "No preset-diff.json for this step yet."}</p> : overrides.map(o => (
          <div key={o.Section + o.Key} className="text-sm"><Marker tone={o.AllowedByBrief ? "warn" : "bad"} label={<span className="mono">{o.Key}: {o.PresetValue} → {o.EffectiveValue}</span>} /></div>
        ))}
      </Panel>
      {gates.length > 0 && (
        <Panel title="Gate thresholds">
          {gates.map(g => <KV key={g.Section + g.Key} k={<span className="mono">{g.Key}</span>} v={g.EffectiveValue} />)}
        </Panel>
      )}
      {node.PauseForApproval && <HitlApproval ctx={ctx} step={node.Id} pending={!!detail?.approvalPending} onChanged={onChanged} />}
    </div>
  );
}

/** HITL checkpoint (PauseForApproval): approve all or a subset of the selected candidates, then resume the run. */
function HitlApproval({ ctx, step, pending, onChanged }: { ctx: AppCtx; step: string; pending: boolean; onChanged: () => void }) {
  const p = encodeURIComponent(ctx.project);
  const sel = useApi<any>(pending ? `/api/projects/${p}/file${qs({ rel: `workflow/${step}/selected_candidates.json` })}` : null);
  const [chosen, setChosen] = useState<string[] | null>(null);
  const [msg, setMsg] = useState<string | null>(null);
  const list: { CandidateId: string; Fitness: number; Metrics?: Record<string, number> }[] = sel.data?.Candidates ?? [];
  const ids = chosen ?? list.map(c => c.CandidateId);
  return (
    <Panel title="Human-in-the-loop checkpoint">
      {msg && <div className="mb-2 text-sm text-ok">{msg}</div>}
      {!pending ? <p className="text-sm text-fg-2">Not waiting for approval.</p> : (
        <div className="text-sm">
          <Marker tone="warn" strong label="Paused for approval: the run continues only with approved candidates." />
          <table className="mt-2 w-full">
            <tbody>
              {list.map(c => (
                <tr key={c.CandidateId} className="border-t border-border/60">
                  <td className="w-6"><input type="checkbox" checked={ids.includes(c.CandidateId)} onChange={e => setChosen(e.target.checked ? [...ids, c.CandidateId] : ids.filter(i => i !== c.CandidateId))} /></td>
                  <td className="mono">{c.CandidateId}</td>
                  <td className="num">{Object.entries(c.Metrics ?? {}).slice(0, 2).map(([k, v]) => `${k.replace(/^.*_/, "")} ${v.toFixed(3)}`).join("  ")}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <div className="mt-2 flex items-center gap-2">
            <Button variant="primary" disabled={ids.length === 0} onClick={async () => {
              const r = await api<{ approved: number }>(`/api/projects/${p}/hitl/approve`, { method: "POST", json: { step, candidateIds: ids } });
              setMsg(`${r.approved} candidate(s) approved (approved_candidates.json). Resume the run to continue.`);
              onChanged();
            }}>Approve {ids.length} candidate(s)</Button>
          </div>
        </div>
      )}
    </Panel>
  );
}
