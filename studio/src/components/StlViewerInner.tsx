import { useEffect, useRef, useState } from "react";
import * as THREE from "three";
import { STLLoader } from "three/examples/jsm/loaders/STLLoader.js";
import { OrbitControls } from "three/examples/jsm/controls/OrbitControls.js";
import { Button } from "../ui";

/** Interactive orbit preview of a variant STL (6C.1). Plain Three.js, no post effects; disposed on close. */
export default function StlViewerInner({ url, onClose }: { url: string; onClose: () => void }) {
  const host = useRef<HTMLDivElement>(null);
  const [state, setState] = useState<"loading" | "ready" | "error">("loading");
  const [info, setInfo] = useState("");

  useEffect(() => {
    const el = host.current;
    if (!el) return;
    const width = el.clientWidth || 360, height = 280;
    const renderer = new THREE.WebGLRenderer({ antialias: true, preserveDrawingBuffer: true });
    renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
    renderer.setSize(width, height);
    renderer.setClearColor(0x0f1114);
    el.appendChild(renderer.domElement);
    const scene = new THREE.Scene();
    const camera = new THREE.PerspectiveCamera(35, width / height, 0.1, 1e6);
    scene.add(new THREE.HemisphereLight(0xd8dde3, 0x1d2227, 1.1));
    const dir = new THREE.DirectionalLight(0xffffff, 1.2);
    dir.position.set(1, -1, 2);
    scene.add(dir);
    const controls = new OrbitControls(camera, renderer.domElement);
    controls.enableDamping = false;
    let frame = 0;
    let disposed = false;
    const render = () => { if (disposed) return; renderer.render(scene, camera); frame = requestAnimationFrame(render); };

    new STLLoader().load(url, geometry => {
      if (disposed) return;
      geometry.computeVertexNormals();
      geometry.computeBoundingBox();
      const box = geometry.boundingBox!;
      const size = new THREE.Vector3(); box.getSize(size);
      const center = new THREE.Vector3(); box.getCenter(center);
      geometry.translate(-center.x, -center.y, -center.z);
      const mesh = new THREE.Mesh(geometry, new THREE.MeshStandardMaterial({ color: 0xaeb6bf, metalness: 0.1, roughness: 0.7 }));
      scene.add(mesh);
      const r = size.length() / 2 || 1;
      camera.position.set(r * 1.8, -r * 1.8, r * 1.4);
      camera.up.set(0, 0, 1);
      camera.near = r / 100; camera.far = r * 100; camera.updateProjectionMatrix();
      controls.target.set(0, 0, 0); controls.update();
      setInfo(`${size.x.toFixed(1)} × ${size.y.toFixed(1)} × ${size.z.toFixed(1)} mm · ${(geometry.attributes.position.count / 3).toLocaleString("en-US")} triangles`);
      setState("ready");
      render();
    }, undefined, () => setState("error"));

    return () => {
      disposed = true;
      cancelAnimationFrame(frame);
      controls.dispose();
      scene.traverse(o => { const m = o as THREE.Mesh; if (m.geometry) m.geometry.dispose(); if (m.material) (m.material as THREE.Material).dispose(); });
      renderer.dispose();
      el.removeChild(renderer.domElement);
    };
  }, [url]);

  return (
    <div className="border border-border" data-testid="stl-viewer">
      <div ref={host} className="h-[280px] w-full" />
      <div className="flex items-center justify-between border-t border-border px-2 py-1 text-xs text-fg-2">
        <span className="mono">{state === "loading" ? "loading STL…" : state === "error" ? "STL could not be loaded" : info}</span>
        <Button variant="ghost" onClick={onClose}>Close 3D</Button>
      </div>
    </div>
  );
}
