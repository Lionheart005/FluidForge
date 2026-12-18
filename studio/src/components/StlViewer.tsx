import { lazy, Suspense } from "react";

/** 6C.1: the Three.js viewer is lazy-loaded so the dashboard never pays for it unless a 3D preview is opened. */
const Inner = lazy(() => import("./StlViewerInner"));

export function StlViewer({ url, onClose }: { url: string; onClose: () => void }) {
  return (
    <Suspense fallback={<div className="border border-border p-3 text-xs text-fg-2">Loading 3D viewer…</div>}>
      <Inner url={url} onClose={onClose} />
    </Suspense>
  );
}
