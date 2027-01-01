#!/usr/bin/env python3
"""WP 7.5.3: deterministic checks of the inspection-summary.json manifest helpers (no pyvista needed).

    python3 scripts/visualization/test_inspection_manifest.py
"""
from __future__ import annotations

import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import render_inspection_sheet as r  # noqa: E402


def main() -> int:
    failures = []

    def check(cond, message):
        print(("ok   " if cond else "FAIL ") + message)
        if not cond:
            failures.append(message)

    check(r.sanitize_name("Wall.Thickness-Mm 2") == "Wall_Thickness_Mm_2", "sanitize_name")
    check(r.param_file_name("../x") == "param____x.png", "param_file_name never leaves the folder")
    views = r.views_manifest()
    check([v["Id"] for v in views] == ["top", "front", "side", "iso", "section"], "view ids and order")
    check(all(v["File"] == f"view_{v['Id']}.png" for v in views), "view file names")
    check(r.parameter_strips_manifest([{"parameter": "LengthMm", "unit": "mm"}, {"parameter": "Angle", "unit": ""}]) == [
        {"Parameter": "LengthMm", "Unit": "mm", "File": "param_LengthMm.png"},
        {"Parameter": "Angle", "Unit": None, "File": "param_Angle.png"}], "parameter strips manifest")
    zones = r.boundary_zones([("Outlet", "outlet_02"), ("Inlet", "inlet"), ("Outlet", "outlet_01"), ("", "wall"),
                              ("Outlet", "outlet_01")])
    check(zones == [
        {"Role": "Inlet", "Label": "Inlet", "Color": "#0072B2", "Names": ["inlet"]},
        {"Role": "Outlet", "Label": "Outlet", "Color": "#009E73", "Names": ["outlet_01", "outlet_02"]}], "boundary zones")
    check(r.boundary_zones([("Custom", "x")])[0]["Color"] == r.ROLE_COLOURS["Patch"], "unknown role falls back to patch colour")
    print("PASSED" if not failures else f"FAILED ({len(failures)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
