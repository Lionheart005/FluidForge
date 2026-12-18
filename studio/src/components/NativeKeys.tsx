import type { NativeMap, NativeSetting } from "../../shared/types";
import { Panel } from "../ui";

/**
 * SI-5: where a FluidForge setting ends up in OpenFOAM / CalculiX / Gmsh, from schemas/native-keywords.json (generated
 * from the C# [Setting]/[NativeKey] attributes). An engineer who knows the tool sees the native keyword next to every key.
 */
export function findNative(map: NativeMap | null | undefined, section: string, key: string): NativeSetting | null {
  if (!map) return null;
  const s = section.replace(/\\/g, "/");
  const name = Object.keys(map).find(n => n.includes("/") && (s === n || s.endsWith("/" + n) || s.endsWith(n)));
  const keys = name ? (map[name] as { Keys?: Record<string, NativeSetting> }).Keys : undefined;
  if (!keys) return null;
  const top = key.split(".")[0];
  return keys[top] ?? Object.entries(keys).find(([, v]) => (v.FormerNames ?? []).some(f => f.toLowerCase() === top.toLowerCase()))?.[1] ?? null;
}

export function NativeCell({ setting }: { setting: NativeSetting | null }) {
  if (!setting) return <span className="text-fg-3">—</span>;
  if (setting.Kind === "FluidForgeOnly") return <span className="text-fg-2" title={setting.Description}>FluidForge only</span>;
  if (setting.Kind === "Machine") return <span className="text-fg-3" title={setting.Description}>machine</span>;
  const first = setting.Native[0];
  return (
    <span title={setting.Description} className="mono text-xs">
      <span className="text-fg-2">{first.File} →</span> {first.Key}
      {setting.Native.length > 1 && <span className="text-fg-3"> +{setting.Native.length - 1}</span>}
      {setting.Kind === "Derived" && <span className="ml-1.5 border border-border px-1 text-[10px] text-fg-2">COMPUTED</span>}
    </span>
  );
}

/** Values FluidForge always writes into the generated input files (not configurable except by dictionary overrides). */
export function FixedValuesPanel({ map }: { map: NativeMap | null }) {
  const sections = Object.entries(map ?? {}).filter(([n]) => n.includes("/")) as [string, { Tool?: string; Fixed?: { File: string; Key: string; Value: string; Note?: string }[] }][];
  return (
    <Panel title="Always written by FluidForge (not configurable)" bodyClass="p-0">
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
