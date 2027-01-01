#!/usr/bin/env python3
"""Deterministic headless Engineering Inspection Sheet renderer (FluidForge Phase 6, 6A.3).

Renders, without any window, from a generated geometry:
  * inspection-sheet.png  - Top / Front / Side (orthographic), isometric view, mid-plane cross-section,
                            colour-coded boundary zones and an information panel (bounding box in mm,
                            watertightness, volume, surface area, minimum local thickness estimate),
  * parameter-strip.png   - Min / Nominal / Max renders of the most influential design parameters,
  * view_top.png, view_front.png, view_side.png, view_iso.png, view_section.png - every sheet view on its own at
                            1200x900 px with larger annotations (WP 7.5.3, zoomable in the Control Room),
  * param_<name>.png      - one 1650x500 px Min / Nominal / Max image per strip row (identical scale per row),
  * inspection-summary.json - the numbers shown on the sheet plus the design-space ``Variation`` metrics
                            across the strip (machine readable, for the Control Room),
  * or a single small isometric thumbnail (--thumbnail).

Inputs come either from an inspection request JSON written by `FluidForge <Project> --smoke-test --render`
(``--request``) or directly from the command line (``--stl``, ``--patch name=path``).

Deterministic: fixed camera directions, fixed colours, fixed sampling (no random numbers), fixed window
size. Requires pyvista/vtk (``opt-py`` environment). Headless servers without a display use OSMesa/EGL
builds of VTK or ``xvfb`` (started automatically when available).

Colour roles (Okabe-Ito, colour-blind safe): inlet blue, outlet green, keep-out / non-design orange,
fixed support red, load purple, fluid wall sky blue, excluded-from-stress yellow.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import re
import shutil
import sys
from dataclasses import dataclass, field
from typing import Dict, List, Optional, Sequence, Tuple

# --- design tokens (match docs/control-room.md / studio theme) ------------------------------------------------
BACKGROUND = "#0F1114"
PANEL = "#161A1E"
TEXT = "#D8DDE3"
TEXT_SECONDARY = "#8B949E"
GEOMETRY = "#AEB6BF"
EDGE = "#2A3038"

ROLE_COLOURS = {
    "Inlet": "#0072B2",
    "Outlet": "#009E73",
    "KeepOut": "#E69F00",
    "NonDesign": "#E69F00",
    "Mount": "#D55E00",
    "CompressionSupport": "#D55E00",
    "Load": "#CC79A7",
    "FluidWall": "#56B4E9",
    "ExcludeFromStressEval": "#F0E442",
    "Patch": "#8B949E",
}
ROLE_LABELS = {
    "Inlet": "Inlet",
    "Outlet": "Outlet",
    "KeepOut": "Keep-out",
    "NonDesign": "Keep-out / non-design",
    "Mount": "Fixed support",
    "CompressionSupport": "Compression support",
    "Load": "Force / pressure load",
    "FluidWall": "Fluid wall",
    "ExcludeFromStressEval": "Excluded from stress eval",
    "Patch": "Other patch",
}

SHEET_SIZE = (1920, 1200)
THUMB_SIZE = (320, 240)
VIEW_SIZE = (1200, 900)
PARAM_SIZE = (1650, 500)
VIEW_FONT = 15
VIEW_SUB_FONT = 11

# WP 7.5.3: individual views (id, label, file); order = order in the Control Room view switcher.
VIEWS = [
    ("top", "Top view", "view_top.png"),
    ("front", "Front view", "view_front.png"),
    ("side", "Side view", "view_side.png"),
    ("iso", "Isometric", "view_iso.png"),
    ("section", "Cross-section", "view_section.png"),
]
THICKNESS_SAMPLES = 600
SHAPE_SAMPLES = 400      # deterministic triangle-centre samples per mesh (same as DesignVariationAnalyzer.cs)
SHAPE_TARGETS = 20000    # nearest-point targets per mesh


@dataclass
class Geometry:
    label: str
    stl: str
    patches: Dict[str, str] = field(default_factory=dict)
    zones: List[dict] = field(default_factory=list)
    parameters: Dict[str, float] = field(default_factory=dict)
    scale: float = 1.0  # geometry-file units -> mm (rubber-band scaler)
    solid: Optional[str] = None  # structural solid (geometry.solid) used for cross-section and wall thickness


def sanitize_name(name: str) -> str:
    """File-name safe parameter name (same rule as InspectionCommand.Sanitize: non-alphanumerics -> '_')."""
    return re.sub(r"[^A-Za-z0-9]", "_", str(name))


def param_file_name(name: str) -> str:
    return f"param_{sanitize_name(name)}.png"


def views_manifest() -> List[dict]:
    """``Views`` entry of inspection-summary.json."""
    return [{"Id": vid, "Label": label, "File": file} for vid, label, file in VIEWS]


def parameter_strips_manifest(rows: Sequence[dict]) -> List[dict]:
    """``ParameterStrips`` entry of inspection-summary.json (rows: {"parameter", "unit"})."""
    return [{"Parameter": r["parameter"], "Unit": r.get("unit") or None, "File": param_file_name(r["parameter"])}
            for r in rows]


def boundary_zones(entries) -> List[dict]:
    """``BoundaryZones`` entry: (role, name) pairs grouped by role, sorted, with Okabe-Ito colour and label."""
    grouped: Dict[str, set] = {}
    for role, name in entries:
        if role:
            grouped.setdefault(role, set()).add(str(name))
    return [{"Role": role, "Label": ROLE_LABELS.get(role, role), "Color": ROLE_COLOURS.get(role, ROLE_COLOURS["Patch"]),
             "Names": sorted(names)} for role, names in sorted(grouped.items())]


def _import_pyvista():
    try:
        import pyvista as pv  # noqa: WPS433 (runtime import keeps --help usable without pyvista)
    except ImportError as exc:  # pragma: no cover - environment dependent
        sys.stderr.write(
            "[RENDER] pyvista is not installed in this Python environment. Use the opt-py env "
            "(scripts/optimizers/environment_opt.yml) or set ExternalOptimizer.PythonExecutable.\n")
        raise SystemExit(3) from exc
    pv.OFF_SCREEN = True
    if not os.environ.get("DISPLAY") and sys.platform.startswith("linux") and shutil.which("Xvfb"):
        try:
            pv.start_xvfb()
        except Exception:  # pragma: no cover - environment dependent
            pass
    return pv


def classify_patch(name: str) -> str:
    n = name.lower()
    if n.startswith("inlet"):
        return "Inlet"
    if n.startswith("outlet"):
        return "Outlet"
    if "keep" in n or "nondesign" in n or "non_design" in n:
        return "KeepOut"
    if "fix" in n or "mount" in n or "support" in n:
        return "Mount"
    if "load" in n or "force" in n or "pressure" in n:
        return "Load"
    if n.startswith("wall"):
        return ""  # the geometry itself
    return "Patch"


def zone_mesh(pv, zone: dict):
    """Primitive boundary zone as a pyvista mesh (BoundaryZoneSpec shapes)."""
    shape = zone.get("Shape", "")
    origin = zone.get("Origin", [0, 0, 0])
    axis = zone.get("Axis", [0, 0, 1]) or [0, 0, 1]
    if all(abs(a) < 1e-12 for a in axis):
        axis = [0, 0, 1]
    radius = float(zone.get("RadiusMm", 0) or 0)
    inner = float(zone.get("InnerRadiusMm", 0) or 0)
    length = float(zone.get("LengthMm", 0) or 0)
    size = zone.get("SizeMm", [0, 0, 0]) or [0, 0, 0]
    if shape == "Cylinder" and radius > 0:
        return pv.Cylinder(center=origin, direction=axis, radius=radius, height=max(length, 1e-3), resolution=48)
    if shape == "Ring" and radius > 0:
        return pv.CylinderStructured(center=origin, direction=axis, radius=[max(inner, 1e-3), radius],
                                     height=max(length, 1e-3), theta_resolution=48).extract_surface()
    if shape == "Box" and any(s > 0 for s in size):
        half = [s / 2.0 for s in size]
        return pv.Box(bounds=(origin[0] - half[0], origin[0] + half[0], origin[1] - half[1], origin[1] + half[1],
                              origin[2] - half[2], origin[2] + half[2]))
    if shape in ("Plane", "HalfSpace"):
        extent = max(radius, length, max(size) if size else 0, 10.0)
        return pv.Plane(center=origin, direction=axis, i_size=extent, j_size=extent)
    if shape == "PatchStl" and zone.get("PatchStlPath") and os.path.isfile(zone["PatchStlPath"]):
        return pv.read(zone["PatchStlPath"])
    return None


def _surface(pv, data):
    return data if isinstance(data, pv.PolyData) else data.extract_surface()


def load_geometry(pv, geo: Geometry):
    mesh = _surface(pv, pv.read(geo.stl)).triangulate().clean()
    if abs(geo.scale - 1.0) > 1e-9:
        mesh = mesh.scale(geo.scale, inplace=False)
    overlays: List[Tuple[str, str, object]] = []  # (role, name, mesh)
    for name, path in sorted(geo.patches.items()):
        role = classify_patch(name)
        if not role or not os.path.isfile(path):
            continue
        patch = _surface(pv, pv.read(path))
        if abs(geo.scale - 1.0) > 1e-9:
            patch = patch.scale(geo.scale, inplace=False)
        overlays.append((role, name, patch))
    for zone in geo.zones:
        role = zone.get("Role", "Patch")
        m = zone_mesh(pv, zone)
        if m is not None:
            overlays.append((role, zone.get("Name", role), m))
    return mesh, overlays


def measure(pv, mesh) -> dict:
    """Bounding box, watertightness, volume, area and a minimum-thickness estimate (inward ray casting)."""
    import numpy as np

    b = mesh.bounds
    dims = [b[1] - b[0], b[3] - b[2], b[5] - b[4]]
    open_edges = int(mesh.n_open_edges)
    watertight = open_edges == 0
    result = {
        "BoundingBoxMm": {"X": round(dims[0], 3), "Y": round(dims[1], 3), "Z": round(dims[2], 3)},
        "BoundsMm": [round(v, 3) for v in b],
        "Triangles": int(mesh.n_cells),
        "OpenEdges": open_edges,
        "Watertight": watertight,
        "VolumeMm3": round(float(mesh.volume), 3) if watertight else None,
        "SurfaceAreaMm2": round(float(mesh.area), 3),
        "MinThicknessMm": None,
        "ThicknessP01Mm": None,
        "ThicknessMethod": "inward ray casting from %d deterministic surface samples (estimate)" % THICKNESS_SAMPLES,
    }
    if not watertight or mesh.n_cells == 0:
        return result

    normals = mesh.compute_normals(cell_normals=True, point_normals=False, auto_orient_normals=True,
                                   consistent_normals=True)
    centers = normals.cell_centers().points
    cell_normals = normals.cell_data["Normals"]
    step = max(1, mesh.n_cells // THICKNESS_SAMPLES)
    diag = math.sqrt(sum(d * d for d in dims))
    eps = 1e-4 * diag
    obb = _obb_locator(normals)
    thickness = []
    for i in range(0, normals.n_cells, step):
        c = centers[i]
        n = cell_normals[i]
        start = c - n * eps
        end = c - n * diag
        hit = _first_hit(obb, start, end)
        if hit is not None:
            thickness.append(float(np.linalg.norm(hit - start)) + eps)
    if thickness:
        thickness.sort()
        result["MinThicknessMm"] = round(thickness[0], 3)
        result["ThicknessP01Mm"] = round(thickness[max(0, int(0.01 * len(thickness)) - 1)], 3)
        result["ThicknessSamples"] = len(thickness)
    return result


def _stride(points, limit: int):
    """Deterministic subsample: every ceil(n / limit)-th point (matches DesignVariationAnalyzer.Stride)."""
    n = len(points)
    if n <= limit:
        return points
    return points[::(n + limit - 1) // limit]


def _raw_measure(pv, geo: Geometry) -> dict:
    """Volume, area, bounding box, watertightness and sampled triangle centres of one STL (mm)."""
    import numpy as np

    mesh = load_geometry(pv, geo)[0]
    b = mesh.bounds
    size = np.array([b[1] - b[0], b[3] - b[2], b[5] - b[4]], dtype=float)
    centres = np.asarray(mesh.cell_centers().points, dtype=float)
    return {
        "volume": abs(float(mesh.volume)),
        "area": float(mesh.area),
        "bbox": float(size[0] * size[1] * size[2]),
        "diag": float(np.linalg.norm(size)),
        "watertight": int(mesh.n_open_edges) == 0 and mesh.n_cells > 0,
        "samples": _stride(centres, SHAPE_SAMPLES),
        "targets": _stride(centres, SHAPE_TARGETS),
    }


def _mean_nearest(src, dst) -> float:
    import numpy as np

    if len(src) == 0 or len(dst) == 0:
        return 0.0
    total = 0.0
    for start in range(0, len(src), 50):
        chunk = src[start:start + 50]
        d2 = ((chunk[:, None, :] - dst[None, :, :]) ** 2).sum(axis=2)
        total += float(np.sqrt(d2.min(axis=1)).sum())
    return total / len(src)


def _spread(values, nominal: float) -> float:
    return (max(values) - min(values)) / max(nominal, 1e-9) * 100.0 if values else 0.0


def design_variation(pv, main: Geometry, rows: List[dict]) -> dict:
    """Design-space variation across the Min / Nominal / Max strip (same schema and formulas as
    src/FluidForge/Cli/DesignVariationAnalyzer.cs, which writes it when pyvista is unavailable)."""
    nominal = _raw_measure(pv, main)
    diag = max(nominal["diag"], 1e-9)
    every = [nominal]
    per_parameter = []
    total = watertight = 0
    for row in rows:
        lo = _raw_measure(pv, row["min"]) if row.get("min") else None
        hi = _raw_measure(pv, row["max"]) if row.get("max") else None
        present = [m for m in (lo, nominal, hi) if m is not None]
        for m in (lo, hi):
            if m is None:
                continue
            every.append(m)
            total += 1
            watertight += 1 if m["watertight"] else 0
        shape = 0.0
        if lo is not None and hi is not None:
            shape = max(_mean_nearest(lo["samples"], hi["targets"]), _mean_nearest(hi["samples"], lo["targets"])) / diag * 100.0
        per_parameter.append({
            "Parameter": row["parameter"],
            "VolumeSpreadPct": round(_spread([m["volume"] for m in present], nominal["volume"]), 3),
            "SurfaceAreaSpreadPct": round(_spread([m["area"] for m in present], nominal["area"]), 3),
            "BBoxVolumeSpreadPct": round(_spread([m["bbox"] for m in present], nominal["bbox"]), 3),
            "ShapeDeviationPct": round(shape, 3),
            "MinWatertight": None if lo is None else lo["watertight"],
            "MaxWatertight": None if hi is None else hi["watertight"],
        })
    result = {
        "SampleCount": len(every),
        "VolumeSpreadPct": round(_spread([m["volume"] for m in every], nominal["volume"]), 3),
        "SurfaceAreaSpreadPct": round(_spread([m["area"] for m in every], nominal["area"]), 3),
        "BBoxVolumeSpreadPct": round(_spread([m["bbox"] for m in every], nominal["bbox"]), 3),
        "ShapeDeviationPct": max((p["ShapeDeviationPct"] for p in per_parameter), default=0.0),
    }
    result["EffectiveSpreadPct"] = max(result["VolumeSpreadPct"], result["SurfaceAreaSpreadPct"],
                                       result["BBoxVolumeSpreadPct"], result["ShapeDeviationPct"])
    result["ExtremeWatertightCount"] = watertight
    result["ExtremeTotalCount"] = total
    result["PerParameter"] = per_parameter
    return result


def _obb_locator(mesh):
    import vtk

    locator = vtk.vtkOBBTree()
    locator.SetDataSet(mesh)
    locator.BuildLocator()
    return locator


def _first_hit(locator, start, end):
    import numpy as np
    import vtk

    points = vtk.vtkPoints()
    cells = vtk.vtkIdList()
    code = locator.IntersectWithLine(list(map(float, start)), list(map(float, end)), points, cells)
    if code == 0 or points.GetNumberOfPoints() == 0:
        return None
    return np.array(points.GetPoint(0))


def _add_geometry(plotter, mesh, overlays, opacity=1.0, show_edges=False):
    plotter.add_mesh(mesh, color=GEOMETRY, smooth_shading=True, opacity=opacity, show_edges=show_edges,
                     edge_color=EDGE, specular=0.15)
    for role, _name, m in overlays:
        plotter.add_mesh(m, color=ROLE_COLOURS.get(role, ROLE_COLOURS["Patch"]), opacity=0.85 if role != "Patch" else 0.6,
                         smooth_shading=True)


def _camera(plotter, mesh, view: str, common_bounds=None):
    """Fixed camera direction per view. With ``common_bounds`` every subplot of a row gets the same focal point
    and the same parallel scale, so sizes are comparable between Min / Nominal / Max (no per-subplot zoom)."""
    b = common_bounds if common_bounds is not None else mesh.bounds
    center = [(b[0] + b[1]) / 2, (b[2] + b[3]) / 2, (b[4] + b[5]) / 2]
    diag = math.sqrt((b[1] - b[0]) ** 2 + (b[3] - b[2]) ** 2 + (b[5] - b[4]) ** 2) or 1.0
    directions = {
        "top": ((0, 0, 1), (0, 1, 0)),
        "front": ((0, -1, 0), (0, 0, 1)),
        "side": ((1, 0, 0), (0, 0, 1)),
        "iso": ((1, -1, 0.8), (0, 0, 1)),
    }
    d, up = directions[view]
    norm = math.sqrt(sum(x * x for x in d))
    pos = [center[i] + d[i] / norm * diag * 2.5 for i in range(3)]
    plotter.camera_position = [pos, center, up]
    if common_bounds is not None:
        plotter.camera.parallel_projection = True
        plotter.camera.parallel_scale = diag * 0.42
        plotter.reset_camera_clipping_range()
        return
    if view == "iso":
        plotter.camera.parallel_projection = False
        plotter.reset_camera()
        return
    # Orthographic: fit the projected extent (width, height) into the viewport with a 10 % margin.
    extents = {"top": (b[1] - b[0], b[3] - b[2]), "front": (b[1] - b[0], b[5] - b[4]), "side": (b[3] - b[2], b[5] - b[4])}
    width, height = extents[view]
    vw, vh = plotter.renderer.GetSize() if plotter.renderer.GetSize()[1] else (1, 1)
    aspect = vw / vh if vh else 1.0
    plotter.camera.parallel_projection = True
    plotter.camera.parallel_scale = max(height / 2.0, width / 2.0 / aspect) * 1.12 or 1.0
    plotter.reset_camera_clipping_range()


def _title(plotter, text: str, sub: Optional[str] = None, size: int = 11, sub_size: int = 8):
    plotter.add_text(text, position="upper_left", font_size=size, color=TEXT, font="courier")
    if sub:
        plotter.add_text(sub, position="lower_left", font_size=sub_size, color=TEXT_SECONDARY, font="courier")


def _cross_section(pv, mesh):
    """Mid-plane cut perpendicular to the longest bounding-box axis.

    The section contours are filled with vtkContourTriangulator, which keeps nested contours as holes, so a
    channel or cavity appears as a hole in the grey material (not filled over)."""
    import vtk

    b = mesh.bounds
    dims = [b[1] - b[0], b[3] - b[2], b[5] - b[4]]
    axis = int(max(range(3), key=lambda i: dims[i]))
    normal = [0.0, 0.0, 0.0]
    normal[axis] = 1.0
    origin = [(b[0] + b[1]) / 2, (b[2] + b[3]) / 2, (b[4] + b[5]) / 2]
    section = mesh.slice(normal=normal, origin=origin)
    filled = None
    if section.n_points > 0:
        tri = vtk.vtkContourTriangulator()
        tri.SetInputData(section)
        tri.Update()
        filled = pv.wrap(tri.GetOutput())
        if filled.n_cells == 0:
            filled = None
    return filled, section, "XYZ"[axis], normal, origin


def _legend(plotter, roles, offset: int = 14, size: int = 10):
    """Legend as coloured text lines (no truncation, square markers + text, never colour alone)."""
    step = int(size * 2.2)
    for i, role in enumerate(roles):
        plotter.add_text(ROLE_LABELS.get(role, role), position=(12, offset + step * (len(roles) - 1 - i)),
                         font_size=size, color=ROLE_COLOURS.get(role, ROLE_COLOURS["Patch"]), font="courier")


def solid_mesh(pv, geo: Geometry):
    """The structural solid when the generator exports one (FEM/AM projects), else None."""
    if geo.solid and os.path.isfile(geo.solid) and os.path.abspath(geo.solid) != os.path.abspath(geo.stl):
        m = _surface(pv, pv.read(geo.solid)).triangulate().clean()
        return m.scale(geo.scale, inplace=False) if abs(geo.scale - 1.0) > 1e-9 else m
    return None


def _draw_view(plotter, pv, geo: Geometry, mesh, overlays, solid, view: str, bbox: dict,
               size: int = 11, sub_size: int = 8) -> None:
    """One sheet view into the active (sub)plot; shared by the combined sheet and the individual exports."""
    ortho = {"top": ("TOP", "X-Y"), "front": ("FRONT", "X-Z"), "side": ("SIDE", "Y-Z")}
    if view in ortho:
        label, axes = ortho[view]
        _add_geometry(plotter, mesh, overlays)
        _camera(plotter, mesh, view)
        _title(plotter, f"{label}  ({axes}, orthographic)",
               f"X {bbox['X']:.1f} mm  Y {bbox['Y']:.1f} mm  Z {bbox['Z']:.1f} mm", size, sub_size)
        return
    if view == "iso":
        _add_geometry(plotter, mesh, overlays)
        plotter.show_bounds(color=TEXT_SECONDARY, font_size=max(8, sub_size), xtitle="X [mm]", ytitle="Y [mm]",
                            ztitle="Z [mm]", grid=False, location="outer", ticks="outside")
        _camera(plotter, mesh, "iso")
        _title(plotter, "ISOMETRIC", geo.label, size, sub_size)
        return
    section_source = solid if solid is not None else mesh
    filled, section, axis_name, _normal, _origin = _cross_section(pv, section_source)
    if filled is not None:
        plotter.add_mesh(filled, color=GEOMETRY, lighting=False)
    if section.n_points > 0:
        plotter.add_mesh(section, color=TEXT, line_width=2, lighting=False)
    _camera(plotter, mesh, {"X": "side", "Y": "front", "Z": "top"}[axis_name])
    _title(plotter, f"CROSS-SECTION  (mid-plane normal {axis_name}{', structural solid' if solid is not None else ''})",
           "grey = cut body (solid part, or fluid domain for internal flow)   white = contour   holes = enclosed voids",
           size, sub_size)


def render_views(pv, geo: Geometry, out_dir: str, summary: dict) -> List[dict]:
    """WP 7.5.3: every sheet view as its own VIEW_SIZE PNG in ``out_dir``; returns the ``Views`` manifest."""
    mesh, overlays = load_geometry(pv, geo)
    solid = solid_mesh(pv, geo)
    roles = sorted({r for r, _n, _m in overlays})
    os.makedirs(out_dir, exist_ok=True)
    for vid, _label, file in VIEWS:
        plotter = pv.Plotter(off_screen=True, window_size=VIEW_SIZE)
        plotter.set_background(BACKGROUND)
        _draw_view(plotter, pv, geo, mesh, overlays, solid, vid, summary["BoundingBoxMm"], VIEW_FONT, VIEW_SUB_FONT)
        if roles and vid != "section":
            _legend(plotter, roles, offset=40, size=VIEW_SUB_FONT)
        plotter.screenshot(os.path.join(out_dir, file))
        plotter.close()
    return views_manifest()


def render_sheet(pv, geo: Geometry, out_png: str, title: str, summary: dict) -> None:
    mesh, overlays = load_geometry(pv, geo)
    solid = solid_mesh(pv, geo)
    plotter = pv.Plotter(off_screen=True, shape=(2, 3), window_size=SHEET_SIZE, border=True,
                         border_color=EDGE, border_width=1)
    plotter.set_background(BACKGROUND)
    bbox = summary["BoundingBoxMm"]

    for col, view in enumerate(("top", "front", "side")):
        plotter.subplot(0, col)
        _draw_view(plotter, pv, geo, mesh, overlays, solid, view, bbox)
    plotter.subplot(1, 0)
    _draw_view(plotter, pv, geo, mesh, overlays, solid, "iso", bbox)
    plotter.subplot(1, 1)
    _draw_view(plotter, pv, geo, mesh, overlays, solid, "section", bbox)

    plotter.subplot(1, 2)
    lines = [
        title,
        "",
        f"Geometry        {os.path.basename(geo.stl)}",
        f"Bounding box    {bbox['X']:.2f} x {bbox['Y']:.2f} x {bbox['Z']:.2f} mm",
        f"Watertight      {'yes' if summary['Watertight'] else 'NO (%d open edges)' % summary['OpenEdges']}",
        f"Volume          {summary['VolumeMm3']:.1f} mm3" if summary["VolumeMm3"] is not None else "Volume          n/a (not closed)",
        f"Surface area    {summary['SurfaceAreaMm2']:.1f} mm2",
        f"Min. thickness  {summary['MinThicknessMm']:.3f} mm (ray estimate, {summary.get('ThicknessOf', 'geometry')})"
        if summary["MinThicknessMm"] is not None else "Min. thickness  n/a",
        f"Triangles       {summary['Triangles']}",
        "",
        "Boundary zones",
    ]
    roles = sorted({r for r, _n, _m in overlays})
    if not roles:
        lines.append("  (none exported)")
    for role in roles:
        names = ", ".join(sorted({n for r, n, _m in overlays if r == role}))
        if len(names) > 48:
            names = names[:45] + "..."
        lines.append(f"  [{ROLE_LABELS.get(role, role)}] {names}")
    if geo.parameters:
        lines += ["", "Parameters (nominal)"]
        for k, v in sorted(geo.parameters.items())[:12]:
            lines.append(f"  {k:<26} {v:.4g}")
    plotter.add_text("\n".join(lines), position="upper_left", font_size=11, color=TEXT, font="courier")
    if roles:
        _legend(plotter, roles)

    os.makedirs(os.path.dirname(os.path.abspath(out_png)), exist_ok=True)
    plotter.screenshot(out_png)
    plotter.close()


def render_strip(pv, rows: List[dict], out_png: str) -> None:
    """rows: [{"parameter": name, "unit": str, "min": Geometry, "nominal": Geometry, "max": Geometry}]"""
    if not rows:
        return
    plotter = pv.Plotter(off_screen=True, shape=(len(rows), 3), window_size=(1500, 380 * len(rows)), border=True,
                         border_color=EDGE, border_width=1)
    plotter.set_background(BACKGROUND)
    for r, row in enumerate(rows):
        _draw_strip_row(plotter, pv, row, r)
    plotter.screenshot(out_png)
    plotter.close()


def _draw_strip_row(plotter, pv, row: dict, r: int, size: int = 11, sub_size: int = 8) -> None:
    """One Min / Nominal / Max row (same camera scale for all three) into plotter row ``r``."""
    loaded = {}
    for key in ("min", "nominal", "max"):
        geo = row.get(key)
        if geo is not None and os.path.isfile(geo.stl):
            loaded[key] = (geo,) + load_geometry(pv, geo)
    union = None
    for _geo, mesh, _ov in loaded.values():
        b = mesh.bounds
        union = list(b) if union is None else [min(union[0], b[0]), max(union[1], b[1]), min(union[2], b[2]),
                                               max(union[3], b[3]), min(union[4], b[4]), max(union[5], b[5])]
    for c, key in enumerate(("min", "nominal", "max")):
        plotter.subplot(r, c)
        if key not in loaded:
            _title(plotter, f"{row['parameter']} {key.upper()}", "geometry not available", size, sub_size)
            continue
        geo, mesh, overlays = loaded[key]
        _add_geometry(plotter, mesh, overlays)
        _camera(plotter, mesh, "iso", common_bounds=union)
        value = geo.parameters.get(row["parameter"])
        unit = row.get("unit") or ""
        b = mesh.bounds
        _title(plotter, f"{row['parameter']} = {value:.4g} {unit}".rstrip() + f"   [{key.upper()}]",
               f"bbox {b[1]-b[0]:.1f} x {b[3]-b[2]:.1f} x {b[5]-b[4]:.1f} mm   (same scale in this row)", size, sub_size)


def render_parameter_strips(pv, rows: List[dict], out_dir: str) -> List[dict]:
    """WP 7.5.3: one PARAM_SIZE PNG per strip row in ``out_dir`` (same scale within the row); returns the manifest."""
    os.makedirs(out_dir, exist_ok=True)
    for row in rows:
        plotter = pv.Plotter(off_screen=True, shape=(1, 3), window_size=PARAM_SIZE, border=True,
                             border_color=EDGE, border_width=1)
        plotter.set_background(BACKGROUND)
        _draw_strip_row(plotter, pv, row, 0, VIEW_FONT - 1, VIEW_SUB_FONT)
        plotter.screenshot(os.path.join(out_dir, param_file_name(row["parameter"])))
        plotter.close()
    return parameter_strips_manifest(rows)


def render_thumbnail(pv, geo: Geometry, out_png: str) -> None:
    mesh, overlays = load_geometry(pv, geo)
    plotter = pv.Plotter(off_screen=True, window_size=THUMB_SIZE)
    plotter.set_background(BACKGROUND)
    _add_geometry(plotter, mesh, overlays)
    _camera(plotter, mesh, "iso")
    os.makedirs(os.path.dirname(os.path.abspath(out_png)), exist_ok=True)
    plotter.screenshot(out_png)
    plotter.close()


def _geometry_from(obj: Optional[dict]) -> Optional[Geometry]:
    if not obj:
        return None
    return Geometry(label=obj.get("label", ""), stl=obj["stl"], patches=obj.get("patches") or {},
                    zones=obj.get("zones") or [], parameters=obj.get("parameters") or {},
                    scale=float(obj.get("scale") or 1.0), solid=obj.get("solid"))


def main(argv: Optional[Sequence[str]] = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--request", help="inspection request JSON written by FluidForge --smoke-test --render")
    ap.add_argument("--stl", help="geometry STL (direct mode)")
    ap.add_argument("--patch", action="append", default=[], help="name=path of a surface patch STL (repeatable)")
    ap.add_argument("--zones", help="JSON file with a list of BoundaryZoneSpec objects")
    ap.add_argument("--out", help="output PNG (sheet, or thumbnail with --thumbnail)")
    ap.add_argument("--summary", help="output JSON with the measured numbers")
    ap.add_argument("--title", default="FluidForge Engineering Inspection Sheet")
    ap.add_argument("--thumbnail", action="store_true", help="render one small isometric thumbnail")
    ap.add_argument("--thumbnails", help="JSON list of {stl, out[, scale]}: render many thumbnails in one process")
    args = ap.parse_args(argv)

    pv = _import_pyvista()

    if args.thumbnails:
        with open(args.thumbnails, "r", encoding="utf-8") as fh:
            jobs = json.load(fh)
        failed = 0
        for job in jobs:
            try:
                render_thumbnail(pv, Geometry(label="", stl=job["stl"], scale=float(job.get("scale") or 1.0)), job["out"])
            except Exception as exc:  # one broken STL must not stop the batch
                failed += 1
                sys.stderr.write(f"[RENDER] thumbnail failed for {job.get('stl')}: {exc}\n")
        print(f"[RENDER] {len(jobs) - failed}/{len(jobs)} thumbnails")
        return 0 if failed == 0 else 4

    if args.request:
        with open(args.request, "r", encoding="utf-8") as fh:
            req = json.load(fh)
        main_geo = _geometry_from(req["main"])
        out = req["out"]
        title = req.get("title") or f"{req.get('project', '')} - Engineering Inspection Sheet"
        summary = measure(pv, load_geometry(pv, main_geo)[0])
        solid = solid_mesh(pv, main_geo)
        summary["ThicknessOf"] = "primary geometry (fluid domain for internal flow: smallest channel size)"
        if solid is not None:
            solid_summary = measure(pv, solid)
            summary["Solid"] = solid_summary
            summary["MinThicknessMm"] = solid_summary["MinThicknessMm"]
            summary["ThicknessP01Mm"] = solid_summary["ThicknessP01Mm"]
            summary["ThicknessOf"] = "structural solid"
        summary["Project"] = req.get("project")
        summary["Label"] = main_geo.label
        render_sheet(pv, main_geo, out["sheet"], title, summary)
        out_dir = os.path.dirname(os.path.abspath(out["sheet"]))
        summary["Parameters"] = dict(sorted(main_geo.parameters.items()))
        summary["BoundaryZones"] = boundary_zones((role, name) for role, name, _m in load_geometry(pv, main_geo)[1])
        summary["Views"] = render_views(pv, main_geo, out_dir, summary)
        rows = []
        for row in req.get("strip") or []:
            rows.append({"parameter": row["parameter"], "unit": row.get("unit"),
                         "min": _geometry_from(row.get("min")), "nominal": _geometry_from(row.get("nominal")),
                         "max": _geometry_from(row.get("max"))})
        if rows and out.get("strip"):
            render_strip(pv, rows, out["strip"])
            summary["StripParameters"] = [r["parameter"] for r in rows]
            summary["ParameterStrips"] = render_parameter_strips(pv, rows, os.path.dirname(os.path.abspath(out["strip"])))
        summary["Variation"] = design_variation(pv, main_geo, rows)
        if out.get("summary"):
            with open(out["summary"], "w", encoding="utf-8") as fh:
                json.dump(summary, fh, indent=2)
        print(f"[RENDER] {out['sheet']}")
        return 0

    if not args.stl or not args.out:
        ap.error("either --request or --stl and --out are required")
    patches = {}
    for item in args.patch:
        name, _, path = item.partition("=")
        patches[name] = path
    zones = []
    if args.zones:
        with open(args.zones, "r", encoding="utf-8") as fh:
            zones = json.load(fh)
    geo = Geometry(label=os.path.basename(args.stl), stl=args.stl, patches=patches, zones=zones)
    if args.thumbnail:
        render_thumbnail(pv, geo, args.out)
        print(f"[RENDER] {args.out}")
        return 0
    summary = measure(pv, load_geometry(pv, geo)[0])
    render_sheet(pv, geo, args.out, args.title, summary)
    if args.summary:
        with open(args.summary, "w", encoding="utf-8") as fh:
            json.dump(summary, fh, indent=2)
    print(f"[RENDER] {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
