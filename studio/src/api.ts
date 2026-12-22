import { useCallback, useEffect, useRef, useState } from "react";

export class ApiError extends Error {
  constructor(public status: number, message: string, public body: unknown) {
    super(message);
  }
}

export async function api<T>(url: string, init?: RequestInit & { json?: unknown }): Promise<T> {
  const res = await fetch(url, {
    ...init,
    headers: init?.json !== undefined ? { "Content-Type": "application/json", ...(init?.headers ?? {}) } : init?.headers,
    body: init?.json !== undefined ? JSON.stringify(init.json) : init?.body
  });
  const text = await res.text();
  const body = text ? (() => { try { return JSON.parse(text); } catch { return text; } })() : null;
  if (!res.ok) throw new ApiError(res.status, (body as { error?: string })?.error ?? `${res.status} ${res.statusText}`, body);
  return body as T;
}

/** Fetches `url` (null = skip), optionally re-polling; returns data, error and a manual reload. */
export function useApi<T>(url: string | null, pollMs?: number): { data: T | null; error: string | null; loading: boolean; reload: () => void } {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [tick, setTick] = useState(0);
  const urlRef = useRef(url);
  urlRef.current = url;

  useEffect(() => {
    if (!url) { setData(null); return; }
    let cancelled = false;
    setLoading(true);
    api<T>(url)
      .then(d => { if (!cancelled && urlRef.current === url) { setData(d); setError(null); } })
      .catch(e => { if (!cancelled) setError((e as Error).message); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [url, tick]);

  useEffect(() => {
    if (!pollMs || !url) return;
    const id = window.setInterval(() => setTick(t => t + 1), pollMs);
    return () => window.clearInterval(id);
  }, [pollMs, url]);

  const reload = useCallback(() => setTick(t => t + 1), []);
  return { data, error, loading, reload };
}

export function qs(params: Record<string, string | null | undefined>): string {
  const p = Object.entries(params).filter(([, v]) => v != null && v !== "") as [string, string][];
  return p.length ? "?" + new URLSearchParams(p).toString() : "";
}

export function fileUrl(project: string, rel: string, source = "local", scope: "results" | "project" = "results"): string {
  return `/api/projects/${encodeURIComponent(project)}/file${qs({ rel, source: source === "local" ? null : source, scope: scope === "project" ? "project" : null })}`;
}

/** Result image (Results tab): `ref` is `media/<file>` or `results/<path>` as listed by `/results/summary`. */
export function resultImageUrl(project: string, ref: string, source = "local"): string {
  return `/api/projects/${encodeURIComponent(project)}/results/image${qs({ path: ref, source: source === "local" ? null : source })}`;
}

export function fmt(v: number | null | undefined, digits = 4): string {
  if (v == null || !Number.isFinite(v)) return "—";
  const a = Math.abs(v);
  if (a !== 0 && (a >= 1e6 || a < 1e-3)) return v.toExponential(2);
  return Number(v.toPrecision(digits)).toLocaleString("en-US", { maximumFractionDigits: 6, useGrouping: a >= 10000 });
}

export function pct(v: number | null | undefined, digits = 1): string {
  return v == null || !Number.isFinite(v) ? "—" : `${(v * 100).toFixed(digits)} %`;
}

/** Display unit from FluidForge naming conventions; shown in secondary colour. */
export function unitOf(name: string): string {
  if (/Mm$/.test(name)) return "mm";
  if (/MPa$/.test(name)) return "MPa";
  if (/Kg$/.test(name)) return "kg";
  if (/Deg$/.test(name)) return "deg";
  if (/PressureDrop|Pa$/.test(name)) return "Pa";
  if (/Drag|Force|N$/.test(name)) return "N";
  if (/Temperature|K$/.test(name)) return "K";
  return "";
}
