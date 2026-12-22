import { useCallback, useEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";

export const clampSize = (n: number, min: number, max: number) => Math.min(Math.max(n, min), Math.max(min, max));

function readStored(key: string): number | null {
  try {
    const raw = window.localStorage.getItem(key);
    const n = raw == null ? NaN : Number(raw);
    return Number.isFinite(n) ? n : null;
  } catch { return null; } // storage blocked (private mode, policy): fall back to the default
}

/**
 * A pixel size kept in localStorage (`key`), always clamped to [min, max]. A stored value outside the limits (e.g. from
 * an older version) is clamped on read, so a bad value can never make a panel unusable. `reset` restores the default.
 */
export function useStoredSize(key: string, initial: number | (() => number), min: number, max: number) {
  const initialRef = useRef(initial);
  initialRef.current = initial;
  const defaultSize = () => clampSize(typeof initialRef.current === "function" ? initialRef.current() : initialRef.current, min, max);
  const [size, setSizeState] = useState<number>(() => clampSize(readStored(key) ?? defaultSize(), min, max));

  const set = useCallback((n: number) => {
    const v = clampSize(Math.round(n), min, max);
    setSizeState(v);
    try { window.localStorage.setItem(key, String(v)); } catch { /* not persisted: still applied for this session */ }
  }, [key, min, max]);

  const reset = useCallback(() => {
    try { window.localStorage.removeItem(key); } catch { /* ignore */ }
    setSizeState(clampSize(typeof initialRef.current === "function" ? initialRef.current() : initialRef.current, min, max));
  }, [key, min, max]);

  // The limits can change (viewport); the effective value never leaves them.
  return { size: clampSize(size, min, max), set, reset };
}

/** Current window width; layouts that need room (three columns, two columns) switch off their handles below a limit. */
export function useViewportWidth(): number {
  const [w, setW] = useState(() => (typeof window === "undefined" ? 1600 : window.innerWidth));
  useEffect(() => {
    const on = () => setW(window.innerWidth);
    window.addEventListener("resize", on);
    return () => window.removeEventListener("resize", on);
  }, []);
  return w;
}

/**
 * Drag handle between two panels (no dependencies; Pointer Events, keyboard, double click).
 *
 * - `direction="col"`: a vertical bar between columns, dragging changes a WIDTH.
 * - `direction="row"`: a horizontal bar between rows, dragging changes a HEIGHT.
 * - `grow`: `1` when dragging right / down makes the controlled panel larger (the handle sits at its right / bottom
 *   edge), `-1` when dragging left / up does (the handle sits at its left / top edge).
 * Arrow keys move by 16 px (Shift: 64 px), Home / End jump to the limits, double click resets the size.
 */
export function ResizeHandle({ direction, size, min, max, grow, onChange, onReset, label }: {
  direction: "col" | "row"; size: number; min: number; max: number; grow: 1 | -1;
  onChange: (n: number) => void; onReset?: () => void; label: string;
}) {
  const col = direction === "col";
  const start = useRef<{ pos: number; size: number } | null>(null);
  const [active, setActive] = useState(false);
  const pos = (e: PointerEvent) => (col ? e.clientX : e.clientY);

  const onDown = (e: PointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    e.currentTarget.setPointerCapture?.(e.pointerId);
    start.current = { pos: pos(e), size };
    setActive(true);
    e.preventDefault();
  };
  const onMove = (e: PointerEvent<HTMLDivElement>) => {
    if (!start.current) return;
    onChange(clampSize(start.current.size + grow * (pos(e) - start.current.pos), min, max));
  };
  const end = (e: PointerEvent<HTMLDivElement>) => {
    if (!start.current) return;
    start.current = null;
    setActive(false);
    if (e.currentTarget.hasPointerCapture?.(e.pointerId)) e.currentTarget.releasePointerCapture(e.pointerId);
  };
  const onKey = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = e.shiftKey ? 64 : 16;
    const dir = col
      ? e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0
      : e.key === "ArrowDown" ? 1 : e.key === "ArrowUp" ? -1 : 0;
    if (dir) onChange(clampSize(size + grow * dir * step, min, max));
    else if (e.key === "Home") onChange(min);
    else if (e.key === "End") onChange(max);
    else if (e.key === "Enter") onReset?.();
    else return;
    e.preventDefault();
  };

  return (
    <div
      role="separator"
      aria-orientation={col ? "vertical" : "horizontal"}
      aria-label={label}
      aria-valuenow={Math.round(size)}
      aria-valuemin={min}
      aria-valuemax={max}
      tabIndex={0}
      title={`${label} — drag, arrow keys or double click to reset`}
      onPointerDown={onDown} onPointerMove={onMove} onPointerUp={end} onPointerCancel={end}
      onDoubleClick={() => onReset?.()}
      onKeyDown={onKey}
      data-testid={`resize-${direction}`}
      className={`group relative z-10 shrink-0 touch-none select-none bg-panel ${col ? "w-[5px] cursor-col-resize" : "h-[5px] cursor-row-resize"}`}
    >
      <span aria-hidden className={`absolute ${col ? "inset-y-0 left-1/2 w-px -translate-x-1/2" : "inset-x-0 top-1/2 h-px -translate-y-1/2"} ${active ? "bg-accent" : "bg-transparent group-hover:bg-accent group-focus-visible:bg-accent"}`} />
    </div>
  );
}
