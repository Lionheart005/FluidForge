import { useEffect, useId, useRef, useState, type ComponentProps, type ReactNode } from "react";
import { unitOf } from "./api";

/** Status vocabulary: colour always paired with a square marker AND a text label (never colour alone). */
export type Tone = "ok" | "warn" | "bad" | "run" | "neutral" | "accent";

const toneClass: Record<Tone, string> = {
  ok: "bg-ok",
  warn: "bg-warn",
  bad: "bg-bad",
  run: "bg-run",
  neutral: "bg-fg-3",
  accent: "bg-accent"
};
const toneText: Record<Tone, string> = {
  ok: "text-ok",
  warn: "text-warn",
  bad: "text-bad",
  run: "text-run",
  neutral: "text-fg-2",
  accent: "text-accent"
};

export function Marker({ tone, label, title, mono = false, strong = false }: { tone: Tone; label: ReactNode; title?: string; mono?: boolean; strong?: boolean }) {
  return (
    <span className={`inline-flex items-baseline gap-1.5 ${mono ? "mono" : ""}`} title={title}>
      <span aria-hidden className={`inline-block h-2 w-2 shrink-0 translate-y-[-1px] ${toneClass[tone]}`} />
      <span className={strong ? toneText[tone] : ""}>{label}</span>
    </span>
  );
}

function readOpen(storageKey: string | undefined, fallback: boolean): boolean {
  if (!storageKey) return fallback;
  try {
    const v = window.localStorage.getItem(storageKey);
    return v === "1" ? true : v === "0" ? false : fallback;
  } catch { return fallback; }
}

export interface PanelProps {
  title?: ReactNode; actions?: ReactNode; children: ReactNode; className?: string; bodyClass?: string; id?: string;
  /** Adds a square toggle in the header; header and actions stay visible while collapsed. */
  collapsible?: boolean;
  defaultOpen?: boolean;
  /** localStorage key remembering the open state (optional). */
  storageKey?: string;
}

export function Panel({ title, actions, children, className = "", bodyClass = "p-3", id, collapsible = false, defaultOpen = true, storageKey }: PanelProps) {
  const [open, setOpen] = useState(() => (collapsible ? readOpen(storageKey, defaultOpen) : true));
  const bodyId = useId();
  const toggle = () => setOpen(o => {
    const n = !o;
    if (storageKey) { try { window.localStorage.setItem(storageKey, n ? "1" : "0"); } catch { /* storage unavailable */ } }
    return n;
  });
  const shown = !collapsible || open;
  return (
    <section id={id} className={`flex min-h-0 flex-col border border-border bg-panel ${className}`} data-collapsed={collapsible && !open ? "true" : undefined}>
      {(title || actions || collapsible) && (
        <header className={`flex h-8 shrink-0 items-center justify-between gap-2 px-3 ${shown ? "border-b border-border" : ""}`}>
          <div className="flex min-w-0 items-center gap-2">
            {collapsible && (
              <button type="button" onClick={toggle} aria-expanded={open} aria-controls={bodyId} data-testid="panel-toggle"
                title={open ? "Collapse" : "Expand"} aria-label={open ? "Collapse panel" : "Expand panel"}
                className="mono flex h-5 w-5 shrink-0 items-center justify-center border border-border text-xs leading-none text-fg-2 hover:border-fg-3 hover:text-fg">
                {open ? "-" : "+"}
              </button>
            )}
            <h2 className="truncate text-xs font-semibold uppercase tracking-wider text-fg-2">{title}</h2>
          </div>
          <div className="flex items-center gap-2">{actions}</div>
        </header>
      )}
      {shown && <div id={bodyId} className={`min-h-0 flex-1 ${bodyClass}`}>{children}</div>}
    </section>
  );
}

export function Button({ variant = "default", className = "", children, ...rest }: ComponentProps<"button"> & { variant?: "default" | "primary" | "danger" | "ghost" }) {
  const v = {
    default: "border-border bg-raised text-fg hover:border-fg-3",
    primary: "border-accent bg-accent-dim text-fg hover:bg-accent hover:text-bg",
    danger: "border-bad text-bad bg-raised hover:bg-bad hover:text-bg",
    ghost: "border-transparent bg-transparent text-fg-2 hover:text-fg hover:border-border"
  }[variant];
  return (
    <button {...rest} className={`inline-flex h-7 items-center gap-1.5 border px-2.5 text-sm disabled:cursor-not-allowed disabled:border-border disabled:bg-panel disabled:text-fg-3 ${v} ${className}`}>
      {children}
    </button>
  );
}

export function KV({ k, v, unit, mono = true }: { k: ReactNode; v: ReactNode; unit?: string; mono?: boolean }) {
  return (
    <div className="flex items-baseline justify-between gap-3 border-b border-border/60 py-0.5 last:border-b-0">
      <span className="text-fg-2">{k}</span>
      <span className={mono ? "num" : ""}>
        {v}
        {unit ? <span className="ml-1 text-fg-2">{unit}</span> : null}
      </span>
    </div>
  );
}

export function Unit({ name }: { name: string }) {
  const u = unitOf(name);
  return u ? <span className="ml-1 text-fg-2">[{u}]</span> : null;
}

export function Empty({ children }: { children: ReactNode }) {
  return <div className="p-3 text-fg-2">{children}</div>;
}

export function ErrorLine({ error }: { error: string | null }) {
  return error ? <div className="border border-bad/60 bg-bad/10 px-3 py-1.5 text-sm text-bad">{error}</div> : null;
}

/**
 * WP 7.5.4: subtle square `i` button next to a setting. A click opens a compact anchored popover (2-4 sentences);
 * click outside, Escape or a second click closes it. Nothing but the 16 px square is visible while closed. The
 * accessible name is deliberately generic ("More information", topic in `title` / the popover label) so it never
 * competes with the field's own label.
 */
export function InfoTip({ help, title, text, extra, align, testId, className = "" }: {
  help?: { title: string; text: ReactNode }; title?: string; text?: ReactNode; extra?: ReactNode;
  align?: "left" | "right"; testId?: string; className?: string;
}) {
  const heading = title ?? help?.title ?? "";
  const body = text ?? help?.text ?? null;
  const [open, setOpen] = useState(false);
  const [side, setSide] = useState<"left" | "right">(align ?? "left");
  const wrap = useRef<HTMLSpanElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const id = useId();
  useEffect(() => {
    if (!open) return;
    const down = (e: MouseEvent) => { if (wrap.current && !wrap.current.contains(e.target as Node)) setOpen(false); };
    const key = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.stopPropagation();
      setOpen(false);
      button.current?.focus();
    };
    document.addEventListener("mousedown", down);
    document.addEventListener("keydown", key, true);
    return () => { document.removeEventListener("mousedown", down); document.removeEventListener("keydown", key, true); };
  }, [open]);
  const toggle = () => {
    if (!open && !align && button.current) {
      // Open towards the side with room: a 288 px box must not run off the right edge of the window.
      setSide(button.current.getBoundingClientRect().left + 300 > window.innerWidth ? "right" : "left");
    }
    setOpen(o => !o);
  };
  return (
    <span ref={wrap} className={`relative inline-flex shrink-0 align-middle normal-case tracking-normal ${className}`}>
      <button ref={button} type="button" onClick={toggle} aria-label="More information" title={heading ? `${heading}: more information` : "More information"}
        aria-expanded={open} aria-haspopup="dialog" aria-controls={open ? id : undefined} data-testid={testId ?? "infotip"}
        className={`inline-flex h-4 w-4 items-center justify-center border text-[10px] font-semibold leading-none focus-visible:outline focus-visible:outline-1 focus-visible:outline-accent ${open ? "border-accent bg-accent-dim text-fg" : "border-border bg-transparent text-fg-3 hover:border-fg-3 hover:text-fg"}`}>
        i
      </button>
      {open && (
        <div id={id} role="dialog" aria-label={heading || "More information"} data-testid="infotip-popover"
          className={`absolute top-5 z-40 w-72 border border-border bg-raised p-2.5 text-left text-xs font-normal leading-snug text-fg-2 shadow-overlay ${side === "right" ? "right-0" : "left-0"}`}>
          {heading && <div className="mb-1 font-semibold text-fg">{heading}</div>}
          <div>{body}</div>
          {extra && <div className="mt-1.5 border-t border-border pt-1.5">{extra}</div>}
        </div>
      )}
    </span>
  );
}

/** Modal confirmation dialog for destructive actions (plan section 3.4; alongside ImageLightbox for fullscreen inspection). */
export function ConfirmDialog({ open, title, body, confirmLabel, onConfirm, onCancel }: { open: boolean; title: string; body: ReactNode; confirmLabel: string; onConfirm: () => void; onCancel: () => void }) {
  const ref = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (!open) return;
    ref.current?.focus();
    const key = (e: KeyboardEvent) => { if (e.key === "Escape") onCancel(); };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [open, onCancel]);
  if (!open) return null;
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60" role="dialog" aria-modal="true" aria-label={title}>
      <div className="w-[440px] border border-border bg-raised shadow-overlay">
        <div className="border-b border-border px-4 py-2 text-sm font-semibold">{title}</div>
        <div className="px-4 py-3 text-sm text-fg-2">{body}</div>
        <div className="flex justify-end gap-2 border-t border-border px-4 py-2">
          <Button ref={ref} onClick={onCancel}>Cancel</Button>
          <Button variant="danger" onClick={onConfirm}>{confirmLabel}</Button>
        </div>
      </div>
    </div>
  );
}

export function CopyButton({ text, label, disabled }: { text: () => Promise<string> | string; label: string; disabled?: boolean }) {
  const [state, setState] = useState<"idle" | "copied" | "failed">("idle");
  return (
    <Button
      disabled={disabled}
      onClick={async () => {
        try {
          const value = await text();
          await navigator.clipboard.writeText(value);
          setState("copied");
        } catch {
          setState("failed");
        }
        window.setTimeout(() => setState("idle"), 1600);
      }}
    >
      {state === "copied" ? "Copied" : state === "failed" ? "Copy failed" : label}
    </Button>
  );
}

/** Minimal, safe Markdown subset for design_summary.md / status.md: headings, paragraphs, lists, tables, inline code. */
export function Markdown({ text }: { text: string }) {
  const blocks: ReactNode[] = [];
  const lines = text.replace(/\r\n/g, "\n").split("\n");
  let i = 0;
  const inline = (s: string, key: string | number) => (
    <span key={key}>
      {s.split(/(`[^`]+`|\*\*[^*]+\*\*)/g).map((part, j) =>
        part.startsWith("`") && part.endsWith("`") ? <code key={j}>{part.slice(1, -1)}</code>
        : part.startsWith("**") && part.endsWith("**") ? <strong key={j}>{part.slice(2, -2)}</strong>
        : part
      )}
    </span>
  );
  while (i < lines.length) {
    const line = lines[i];
    if (/^#\s/.test(line)) { blocks.push(<h1 key={i}>{inline(line.slice(2), 0)}</h1>); i++; continue; }
    if (/^##+\s/.test(line)) { blocks.push(<h2 key={i}>{inline(line.replace(/^##+\s/, ""), 0)}</h2>); i++; continue; }
    if (line.startsWith("|")) {
      const rows: string[][] = [];
      while (i < lines.length && lines[i].startsWith("|")) {
        const cells = lines[i].split("|").slice(1, -1).map(c => c.trim());
        if (!cells.every(c => /^:?-+:?$/.test(c))) rows.push(cells);
        i++;
      }
      blocks.push(
        <table key={`t${i}`}>
          <thead><tr>{rows[0]?.map((c, j) => <th key={j}>{inline(c, j)}</th>)}</tr></thead>
          <tbody>{rows.slice(1).map((r, k) => <tr key={k}>{r.map((c, j) => <td key={j} className={/^-?[\d.]+$/.test(c) ? "num" : ""}>{inline(c, j)}</td>)}</tr>)}</tbody>
        </table>
      );
      continue;
    }
    if (/^\s*[-*]\s/.test(line)) {
      const items: string[] = [];
      while (i < lines.length && /^\s*[-*]\s/.test(lines[i])) { items.push(lines[i].replace(/^\s*[-*]\s/, "")); i++; }
      blocks.push(<ul key={`u${i}`}>{items.map((it, j) => <li key={j}>{inline(it, j)}</li>)}</ul>);
      continue;
    }
    if (line.trim() === "" || line.startsWith(">")) { i++; continue; }
    const para: string[] = [];
    while (i < lines.length && lines[i].trim() !== "" && !/^(#|\||\s*[-*]\s)/.test(lines[i])) { para.push(lines[i]); i++; }
    blocks.push(<p key={`p${i}`}>{inline(para.join(" "), 0)}</p>);
  }
  return <div className="md">{blocks}</div>;
}

export function displayClassTone(cls: string | null | undefined): Tone {
  return cls === "RequirementRelaxed" ? "bad" : cls === "ObjectiveChanged" ? "warn" : cls === "LoggedOnly" ? "neutral" : "neutral";
}

export function displayClassLabel(cls: string | null | undefined): string {
  return cls === "RequirementRelaxed" ? "Requirement relaxed" : cls === "ObjectiveChanged" ? "Objective changed" : cls === "LoggedOnly" ? "Logged only" : "No change";
}

export function outcomeTone(c: string | null | undefined): Tone {
  return c === "Improved" ? "ok" : c === "Infeasible" ? "bad" : c === "NoSignificantImprovement" ? "warn" : "neutral";
}

export function outcomeLabel(c: string | null | undefined): string {
  return c === "NoSignificantImprovement" ? "No significant improvement" : c === "NotClassified" ? "Not classified" : c ?? "—";
}
