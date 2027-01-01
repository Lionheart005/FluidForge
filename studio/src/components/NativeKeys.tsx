import type { NativeMap, NativeSetting, NativeValuesRecord } from "../../shared/types";
import { Panel } from "../ui";

/**
 * SI-5: where a FluidForge setting ends up in OpenFOAM / CalculiX / Gmsh, from schemas/native-keywords.json (generated
 * from the C# [Setting]/[NativeKey] attributes). An engineer who knows the tool sees the native keyword next to every key.
 */
export function findNative(map: NativeMap | null | undefined, section: string, key: string): NativeSetting | null {
  if (!map) return null;
  const s = section.replace(/\\/g, "/");
  const top = key.split(".")[0];
  // "solvers/gmsh.json" has a 3D and a 2D variant ("solvers/gmsh.json (2D projects)"): look in every matching section.
  for (const name of Object.keys(map).filter(n => n.includes("/"))) {
    const file = name.split(" ")[0];
    if (!(s === file || s.endsWith("/" + file) || s.endsWith(file))) continue;
    const keys = (map[name] as { Keys?: Record<string, NativeSetting> }).Keys ?? {};
    const hit = keys[top] ?? Object.entries(keys).find(([, v]) => (v.FormerNames ?? []).some(f => f.toLowerCase() === top.toLowerCase()))?.[1];
    if (hit) return hit;
  }
  return null;
}

/** Written value lookup "section|setting" -> "value (file key)" from native-values records. */
export function writtenIndex(records: NativeValuesRecord[] | null | undefined): Map<string, string> {
  const m = new Map<string, string>();
  for (const r of records ?? []) for (const v of r.Values) {
    const k = `${r.Section}|${v.Setting}`;
    m.set(k, m.has(k) ? `${m.get(k)}; ${v.Written}` : v.Written);
  }
  return m;
}

export function findWritten(index: Map<string, string> | null | undefined, section: string, key: string): string | null {
  if (!index) return null;
  const s = section.replace(/\\/g, "/");
  const top = key.split(".")[0];
  for (const [k, v] of index) {
    const [sec, setting] = k.split("|");
    if (setting === top && (s === sec || s.endsWith("/" + sec) || s.endsWith(sec))) return v;
  }
  return null;
}

export function NativeCell({ setting, written }: { setting: NativeSetting | null; written?: string | null }) {
  if (!setting) return <span className="text-fg-3">—</span>;
  if (setting.Kind === "FluidForgeOnly") return <span className="text-fg-2" title={setting.Description}>FluidForge only</span>;
  if (setting.Kind === "Machine") return <span className="text-fg-3" title={setting.Description}>machine</span>;
  const first = setting.Native[0];
  return (
    <span title={setting.Description} className="mono text-xs">
      <span className="text-fg-2">{first.File} →</span> {first.Key}
      {setting.Native.length > 1 && <span className="text-fg-3"> +{setting.Native.length - 1}</span>}
      {setting.Kind === "Derived" && <span className="ml-1.5 border border-border px-1 text-[10px] text-fg-2">COMPUTED</span>}
      {written != null && <span className="ml-1.5 text-fg" data-testid="written-value"> = {written}</span>}
    </span>
  );
}

/** Values FluidForge always writes into the generated input files (not configurable except by dictionary overrides). */
export function FixedValuesPanel({ map }: { map: NativeMap | null }) {
  const sections = Object.entries(map ?? {}).filter(([n]) => n.includes("/")) as [string, { Tool?: string; Fixed?: { File: string; Key: string; Value: string; Note?: string }[] }][];
  return (
    <Panel collapsible defaultOpen storageKey="ff.panel.config.fixed" title="Always written by FluidForge (not configurable)" bodyClass="p-0">
      {sections.length === 0 ? <div className="p-3 text-sm text-fg-2">schemas/native-keywords.json not found.</div> : sections.map(([name, sec]) => (
        <details key={name} className="border-b border-border" data-testid="fixed-values">
          <summary className="cursor-pointer px-3 py-1 text-sm"><span className="text-fg">{sec.Tool}</span> <span className="mono text-fg-3">{name} ({sec.Fixed?.length ?? 0})</span></summary>
          <table className="w-full text-xs">
            <tbody>
              {(sec.Fixed ?? []).map(f => (
                <tr key={f.File + f.Key} className="border-t border-border/50" title={f.Note || undefined}>
                  <td className="mono px-3 py-0.5 text-fg-2">{f.File}</td>
                  <td className="mono px-2 py-0.5">{f.Key}</td>
                  <td className="mono px-2 py-0.5 text-right">{f.Value}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </details>
      ))}
      <div className="px-3 py-1.5 text-xs text-fg-3">Change one only through <span className="mono">CustomDictionaryOverrides</span> (OpenFOAM); every override is shown in the preset table.</div>
    </Panel>
  );
}

/** SI-5: what FluidForge wrote into the solver input of one variant (native-values/<tool>_<case>.json). */
export function WrittenValues({ records }: { records: NativeValuesRecord[] | null }) {
  if (!records) return null;
  if (records.length === 0) return <div className="mb-2 text-xs text-fg-2">No record of the written solver input for this variant (runs before this feature, or the case was not generated).</div>;
  return (
    <div className="mb-2" data-testid="written-values">
      <div className="mb-0.5 text-xs uppercase tracking-wider text-fg-2">Written to the solver input</div>
      {records.map(r => (
        <details key={r.File} className="border-t border-border/60">
          <summary className="cursor-pointer py-0.5 text-sm"><span className="text-fg">{r.Tool}</span> <span className="mono text-xs text-fg-3">{r.File}</span></summary>
          <table className="w-full text-xs">
            <tbody>
              {r.Values.map(v => (
                <tr key={v.Setting + v.Key} className="border-t border-border/40" title={`${v.Setting} (${v.Kind})`}>
                  <td className="mono py-0.5 pr-2 text-fg-2">{v.Setting}</td>
                  <td className="mono pr-2 text-fg-3">{v.File} → {v.Key}</td>
                  <td className="mono break-all text-right">{v.Written}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </details>
      ))}
    </div>
  );
}
