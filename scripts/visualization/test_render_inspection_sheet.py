#!/usr/bin/env python3
"""Renderer test (Phase 6, 6A.3): builds a test geometry with known dimensions, renders the inspection sheet,
parameter strip and a thumbnail, and checks the measured numbers.

Run with the opt-py interpreter (needs pyvista):
    ~/miniconda/envs/opt-py/bin/python scripts/visualization/test_render_inspection_sheet.py
Exit code 0 = all checks passed. Not part of the .NET suite (which must not depend on Python packages).
"""
from __future__ import annotations

import json
import math
import os
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import render_inspection_sheet as r  # noqa: E402


def tube(pv, outer=10.0, inner=8.0, length=60.0):
    """Closed tube (annulus extruded along X): wall thickness = outer - inner = 2 mm."""
    ring = pv.Disc(center=(0, 0, 0), inner=inner, outer=outer, normal=(1, 0, 0), r_res=1, c_res=96)
    solid = ring.extrude((length, 0, 0), capping=True).triangulate().clean()
    return solid


def cap(pv, x, radius):
    return pv.Disc(center=(x, 0, 0), inner=0.0, outer=radius, normal=(1, 0, 0), r_res=1, c_res=48).triangulate()


def check(cond, message, failures):
    print(("ok   " if cond else "FAIL ") + message)
    if not cond:
        failures.append(message)


def main() -> int:
    pv = r._import_pyvista()
    failures = []
    with tempfile.TemporaryDirectory(prefix="ff_render_") as tmp:
        stl = os.path.join(tmp, "tube.stl")
        tube(pv).save(stl)
        inlet = os.path.join(tmp, "tube_inlet.stl")
        cap(pv, 0.0, 8.0).save(inlet)
        outlet = os.path.join(tmp, "tube_outlet_01.stl")
        cap(pv, 60.0, 8.0).save(outlet)
        variants = {}
        for label, length in (("min", 40.0), ("nominal", 60.0), ("max", 80.0)):
            path = os.path.join(tmp, f"tube_{label}.stl")
            tube(pv, length=length).save(path)
            variants[label] = {"label": label, "stl": path, "parameters": {"LengthMm": length}}

        request = {
            "project": "RenderTest",
            "title": "RenderTest - Engineering Inspection Sheet",
            "main": {
                "label": "Base", "stl": stl,
                "patches": {"inlet": inlet, "outlet_01": outlet, "wall": stl},
                "zones": [{"Name": "clamp", "Role": "Mount", "Shape": "Cylinder", "Origin": [5, 0, 0],
                           "Axis": [1, 0, 0], "RadiusMm": 10.5, "LengthMm": 4},
                          {"Name": "tip_load", "Role": "Load", "Shape": "Box", "Origin": [57, 0, 0],
                           "SizeMm": [6, 22, 22]}],
                "parameters": {"LengthMm": 60.0, "WallMm": 2.0},
            },
            "strip": [{"parameter": "LengthMm", "unit": "mm", **variants}],
            "out": {"sheet": os.path.join(tmp, "inspection", "inspection-sheet.png"),
                    "strip": os.path.join(tmp, "inspection", "parameter-strip.png"),
                    "summary": os.path.join(tmp, "inspection", "inspection-summary.json")},
        }
        req_path = os.path.join(tmp, "request.json")
        with open(req_path, "w", encoding="utf-8") as fh:
            json.dump(request, fh)

        rc = r.main(["--request", req_path])
        check(rc == 0, "request mode exits 0", failures)
        for key in ("sheet", "strip", "summary"):
            path = request["out"][key]
            check(os.path.isfile(path) and os.path.getsize(path) > (100 if key == "summary" else 1000), f"{key} written ({path})", failures)

        with open(request["out"]["summary"], "r", encoding="utf-8") as fh:
            s = json.load(fh)
        bb = s["BoundingBoxMm"]
        check(abs(bb["X"] - 60.0) < 0.05 and abs(bb["Y"] - 20.0) < 0.1 and abs(bb["Z"] - 20.0) < 0.1,
              f"bounding box 60 x 20 x 20 mm (got {bb})", failures)
        check(s["Watertight"] is True, "tube is watertight", failures)
        expected_volume = math.pi * (10.0 ** 2 - 8.0 ** 2) * 60.0
        check(abs(s["VolumeMm3"] - expected_volume) / expected_volume < 0.01,
              f"volume within 1 % of {expected_volume:.0f} mm3 (got {s['VolumeMm3']})", failures)
        check(s["MinThicknessMm"] is not None and 1.8 < s["ThicknessP01Mm"] < 2.2,
              f"1st-percentile thickness ~2.0 mm (got min {s['MinThicknessMm']}, p01 {s['ThicknessP01Mm']})", failures)
        check(s.get("StripParameters") == ["LengthMm"], "strip lists LengthMm", failures)
        # WP 7.5.3: individual high-res views, per-parameter strips and HTML-panel metadata.
        inspection_dir = os.path.dirname(request["out"]["sheet"])
        check([v["Id"] for v in s.get("Views", [])] == ["top", "front", "side", "iso", "section"], "Views manifest", failures)
        check(s.get("ParameterStrips") == [{"Parameter": "LengthMm", "Unit": "mm", "File": "param_LengthMm.png"}],
              "ParameterStrips manifest", failures)
        check(s.get("Parameters") == {"LengthMm": 60.0, "WallMm": 2.0}, "nominal Parameters", failures)
        check({z["Role"] for z in s.get("BoundaryZones", [])} == {"Inlet", "Outlet", "Mount", "Load"}, "BoundaryZones roles", failures)
        from PIL import Image as _Image
        for v in s.get("Views", []):
            with _Image.open(os.path.join(inspection_dir, v["File"])) as img:
                check(img.size == r.VIEW_SIZE, f"{v['File']} is {r.VIEW_SIZE} px (got {img.size})", failures)
        with _Image.open(os.path.join(inspection_dir, "param_LengthMm.png")) as img:
            check(img.size == r.PARAM_SIZE, f"param_LengthMm.png is {r.PARAM_SIZE} px (got {img.size})", failures)

        from PIL import Image  # pillow ships with matplotlib/pyvista environments

        with Image.open(request["out"]["sheet"]) as img:
            check(img.size == r.SHEET_SIZE, f"sheet is {r.SHEET_SIZE} px (got {img.size})", failures)
            corner = img.convert("RGB").getpixel((3, 3))
            check(corner != (255, 255, 255), f"dark background, not white (corner {corner})", failures)

        thumb = os.path.join(tmp, "thumb.png")
        check(r.main(["--stl", stl, "--out", thumb, "--thumbnail"]) == 0 and os.path.isfile(thumb), "thumbnail", failures)

        # Determinism: rendering twice gives the same measured numbers.
        s2 = r.measure(pv, r.load_geometry(pv, r.Geometry(label="x", stl=stl))[0])
        check(s2["MinThicknessMm"] == s["MinThicknessMm"] and s2["VolumeMm3"] == s["VolumeMm3"], "measurements deterministic", failures)

        keep = os.environ.get("FF_RENDER_KEEP")
        if keep:
            os.makedirs(keep, exist_ok=True)
            for key in ("sheet", "strip"):
                dest = os.path.join(keep, os.path.basename(request["out"][key]))
                with open(request["out"][key], "rb") as src, open(dest, "wb") as dst:
                    dst.write(src.read())

    print("PASSED" if not failures else f"FAILED ({len(failures)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
