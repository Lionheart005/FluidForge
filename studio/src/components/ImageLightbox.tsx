import { useCallback, useEffect, useRef, useState, type PointerEvent as ReactPointerEvent } from "react";
import { Button } from "../ui";

export interface LightboxImage { src: string; label: string; alt?: string }

const MIN_ZOOM = 0.5;
const MAX_ZOOM = 8;
const STEP = 1.25;
const clampZoom = (z: number) => Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, z));

/**
 * WP 7.5.3: zoom & pan lightbox for inspection views and parameter strips. Mouse wheel / + / - zoom (0.5x to 8x),
 * click-drag pan while zoomed, 1:1 (native pixels) and Fit, Prev / Next with the arrow keys, Escape or a click on the
 * dimmed backdrop closes. Square, flat overlay (design language: shadow only inside role="dialog").
 */
export function ImageLightbox({ images, index, onClose }: { images: LightboxImage[]; index: number; onClose: () => void }) {
  const [current, setCurrent] = useState(() => Math.min(Math.max(0, index), images.length - 1));
  const [zoom, setZoom] = useState(1);
  const [pan, setPan] = useState({ x: 0, y: 0 });
  const [dragging, setDragging] = useState(false);
  const drag = useRef<{ x: number; y: number; px: number; py: number } | null>(null);
  const dialogRef = useRef<HTMLDivElement>(null);
  const stage = useRef<HTMLDivElement>(null);
  const img = useRef<HTMLImageElement>(null);
  const closeRef = useRef<HTMLButtonElement>(null);
  const image = images[current];
  const many = images.length > 1;

  const fit = useCallback(() => { setZoom(1); setPan({ x: 0, y: 0 }); }, []);
  const zoomBy = useCallback((factor: number) => {
    setZoom(z => {
      const next = clampZoom(z * factor);
      if (next <= 1) setPan({ x: 0, y: 0 });
      return next;
    });
  }, []);
  const actualSize = useCallback(() => {
    const el = img.current;
    if (!el || !el.naturalWidth || !el.offsetWidth) return;
    setZoom(clampZoom(el.naturalWidth / el.offsetWidth));
    setPan({ x: 0, y: 0 });
  }, []);
  const go = useCallback((delta: number) => {
    if (images.length < 2) return;
    setCurrent(i => (i + delta + images.length) % images.length);
    setZoom(1); setPan({ x: 0, y: 0 });
  }, [images.length]);

  useEffect(() => {
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    closeRef.current?.focus();
    return () => { if (previous && previous.isConnected) previous.focus(); };
  }, []);

  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.key === "Tab") {
        const root = dialogRef.current;
        if (!root) return;
        const focusables = Array.from(root.querySelectorAll<HTMLElement>(
          'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'
        )).filter(el => el.offsetParent !== null);
        e.preventDefault();
        if (focusables.length === 0) { closeRef.current?.focus(); return; }
        const idx = focusables.indexOf(document.activeElement as HTMLElement);
        const next = e.shiftKey
          ? (idx <= 0 ? focusables.length - 1 : idx - 1)
          : (idx < 0 || idx >= focusables.length - 1 ? 0 : idx + 1);
        focusables[next].focus();
      }
      else if (e.key === "Escape") { e.preventDefault(); onClose(); }
      else if (e.key === "ArrowLeft") { e.preventDefault(); go(-1); }
      else if (e.key === "ArrowRight") { e.preventDefault(); go(1); }
      else if (e.key === "+" || e.key === "=") { e.preventDefault(); zoomBy(STEP); }
      else if (e.key === "-" || e.key === "_") { e.preventDefault(); zoomBy(1 / STEP); }
      else if (e.key === "0") { e.preventDefault(); fit(); }
    };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [onClose, go, zoomBy, fit]);

  // Native, non-passive wheel listener so the page does not scroll while zooming.
  useEffect(() => {
    const el = stage.current;
    if (!el) return;
    const wheel = (e: WheelEvent) => { e.preventDefault(); zoomBy(e.deltaY < 0 ? STEP : 1 / STEP); };
    el.addEventListener("wheel", wheel, { passive: false });
    return () => el.removeEventListener("wheel", wheel);
  }, [zoomBy]);

  const onPointerDown = (e: ReactPointerEvent<HTMLDivElement>) => {
    if (zoom <= 1 || e.button !== 0) return;
    e.preventDefault();
    drag.current = { x: e.clientX, y: e.clientY, px: pan.x, py: pan.y };
    setDragging(true);
    e.currentTarget.setPointerCapture?.(e.pointerId);
  };
  const onPointerMove = (e: ReactPointerEvent<HTMLDivElement>) => {
    const d = drag.current;
    if (!d) return;
    setPan({ x: d.px + (e.clientX - d.x) / zoom, y: d.py + (e.clientY - d.y) / zoom });
  };
  const endDrag = () => { drag.current = null; setDragging(false); };

  if (!image) return null;
  const cursor = zoom > 1 ? (dragging ? "cursor-grabbing" : "cursor-grab") : "cursor-default";
  return (
    <div ref={dialogRef} className="fixed inset-0 z-50 flex items-center justify-center bg-black/75 p-4" role="dialog" aria-modal="true" aria-label={image.label}
      data-testid="image-lightbox" onClick={e => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="flex h-full max-h-[94vh] w-full max-w-[1800px] flex-col border border-border bg-raised shadow-overlay">
        <div className="flex h-9 shrink-0 items-center gap-2 border-b border-border px-3">
          <span className="min-w-0 flex-1 truncate text-sm font-semibold">
            {image.label}
            {many && <span className="mono ml-2 text-xs font-normal text-fg-2">{current + 1} / {images.length}</span>}
          </span>
          {many && <Button variant="ghost" onClick={() => go(-1)} aria-label="Previous image">Prev</Button>}
          {many && <Button variant="ghost" onClick={() => go(1)} aria-label="Next image">Next</Button>}
          <Button onClick={() => zoomBy(1 / STEP)} aria-label="Zoom out" disabled={zoom <= MIN_ZOOM}>-</Button>
          <span className="mono w-14 text-center text-xs text-fg-2" data-testid="lightbox-zoom">{Math.round(zoom * 100)}%</span>
          <Button onClick={() => zoomBy(STEP)} aria-label="Zoom in" disabled={zoom >= MAX_ZOOM}>+</Button>
          <Button onClick={actualSize} aria-label="Actual size">1:1</Button>
          <Button onClick={fit} aria-label="Fit to window">Fit</Button>
          <Button ref={closeRef} onClick={onClose} aria-label="Close">Close</Button>
        </div>
        <div ref={stage} className={`relative flex min-h-0 flex-1 select-none items-center justify-center overflow-hidden bg-bg ${cursor}`}
          data-testid="lightbox-stage" onPointerDown={onPointerDown} onPointerMove={onPointerMove} onPointerUp={endDrag} onPointerCancel={endDrag}>
          <img ref={img} src={image.src} alt={image.alt ?? image.label} draggable={false}
            className="block max-h-full max-w-full object-contain"
            style={{ transform: `scale(${zoom}) translate(${pan.x}px, ${pan.y}px)`, transformOrigin: "center center", transition: dragging ? "none" : "transform 80ms linear" }} />
        </div>
      </div>
    </div>
  );
}
