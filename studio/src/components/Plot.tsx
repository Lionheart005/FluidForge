import { useEffect, useRef } from "react";
import Plotly from "plotly.js-dist-min";

/** Okabe–Ito categorical palette (colour-blind safe), used for data series only. */
export const OKABE_ITO = ["#56B4E9", "#E69F00", "#009E73", "#F0E442", "#0072B2", "#D55E00", "#CC79A7", "#999999"];

/** Variant status in plots: Okabe–Ito colour AND a distinct marker symbol (never colour alone). */
export const STATUS_STYLE: Record<string, { color: string; symbol: string }> = {
  Valid: { color: "#56B4E9", symbol: "circle" },
  Baseline: { color: "#F0E442", symbol: "diamond" },
  Infeasible: { color: "#E69F00", symbol: "triangle-up" },
  Failed: { color: "#D55E00", symbol: "x" },
  Disqualified: { color: "#CC79A7", symbol: "square" }
};

const baseLayout: Partial<Plotly.Layout> = {
  paper_bgcolor: "#161A1E",
  plot_bgcolor: "#161A1E",
  font: { family: "IBM Plex Mono, monospace", size: 11, color: "#8B949E" },
  colorway: OKABE_ITO,
  margin: { l: 56, r: 12, t: 26, b: 40 },
  xaxis: { gridcolor: "#2A3038", zerolinecolor: "#2A3038", linecolor: "#2A3038", tickcolor: "#2A3038" },
  yaxis: { gridcolor: "#2A3038", zerolinecolor: "#2A3038", linecolor: "#2A3038", tickcolor: "#2A3038" },
  legend: { orientation: "h", x: 0, y: 1.0, yanchor: "bottom", font: { size: 11, color: "#8B949E" }, bgcolor: "rgba(0,0,0,0)" },
  hoverlabel: { bgcolor: "#1D2227", bordercolor: "#2A3038", font: { family: "IBM Plex Mono, monospace", size: 11, color: "#D8DDE3" } }
};

const config: Partial<Plotly.Config> = {
  displaylogo: false,
  responsive: true,
  modeBarButtonsToRemove: ["lasso2d", "select2d", "autoScale2d", "toggleSpikelines", "hoverCompareCartesian", "hoverClosestCartesian", "zoomIn2d", "zoomOut2d"],
  toImageButtonOptions: { format: "svg" }
};

function merge(a: Partial<Plotly.Layout>, b: Partial<Plotly.Layout>): Partial<Plotly.Layout> {
  const out: Record<string, unknown> = { ...a };
  for (const [k, v] of Object.entries(b)) {
    const av = (a as Record<string, unknown>)[k];
    out[k] = av && v && typeof av === "object" && typeof v === "object" && !Array.isArray(v) ? { ...av, ...v } : v;
  }
  return out as Partial<Plotly.Layout>;
}

export function Plot({ data, layout = {}, height = 260, onPointClick, testId }: {
  data: Partial<Plotly.Data>[]; layout?: Partial<Plotly.Layout>; height?: number; onPointClick?: (customdata: unknown) => void; testId?: string;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const clickRef = useRef(onPointClick);
  clickRef.current = onPointClick;

  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    Plotly.react(el, data as Plotly.Data[], merge(baseLayout, { ...layout, height }), config);
    const node = el as unknown as Plotly.PlotlyHTMLElement;
    node.removeAllListeners?.("plotly_click");
    node.on?.("plotly_click", (ev: Plotly.PlotMouseEvent) => clickRef.current?.(ev.points?.[0]?.customdata));
  }, [data, layout, height]);

  useEffect(() => {
    const el = ref.current;
    return () => { if (el) Plotly.purge(el); };
  }, []);

  return <div ref={ref} style={{ height }} data-testid={testId} />;
}
