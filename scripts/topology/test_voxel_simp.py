#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Unit & Integration Tests for FluidForge Phase 5b.1
3D Voxel-SIMP Topology Optimization Worker (scripts/topology/voxel_simp_langelaar.py).
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import time
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np
import trimesh

SCRIPT_DIR = Path(__file__).resolve().parent
WORKER_PATH = SCRIPT_DIR / "voxel_simp_langelaar.py"
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import voxel_simp_langelaar as vsl  # noqa: E402


class TestVoxelSimpLangelaar(unittest.TestCase):
    """Comprehensive verification suite for voxel_simp_langelaar.py."""

    # ------------------------------------------------------------------
    # Test 1: --check CLI
    # ------------------------------------------------------------------
    def test_1_cli_check(self) -> None:
        proc = subprocess.run(
            [sys.executable, str(WORKER_PATH), "--check"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, f"--check failed: {proc.stderr}")
        data = json.loads(proc.stdout.strip())
        self.assertTrue(data.get("ok"), f"Expected ok=True, got: {data}")
        versions = data.get("versions", {})
        for pkg in ("numpy", "scipy", "pyamg", "skimage", "trimesh"):
            self.assertIn(pkg, versions, f"Missing package version for {pkg}")
            self.assertTrue(bool(versions[pkg]))

    # ------------------------------------------------------------------
    # Test 2: Exact Finite-Difference Gradient Check for Langelaar Filter
    # ------------------------------------------------------------------
    def test_2_langelaar_adjoint_finite_difference(self) -> None:
        rng = np.random.default_rng(12345)
        shape = (6, 5, 6)
        active = np.ones(shape, dtype=bool)
        # Carve an internal inactive hole to test boundary/void handling
        active[2:4, 2:3, 2:4] = False

        # Add a bypass voxel directly above the hole
        bypass = np.zeros(shape, dtype=bool)
        bypass[2, 2, 4] = True

        filt = vsl.LangelaarOverhangFilter(
            shape=shape,
            active_mask=active,
            bypass_mask=bypass,
            max_overhang_deg=45.0,
        )

        rho_tilde = rng.uniform(0.1, 0.95, size=shape)
        rho_tilde[~active] = 0.0
        weights = rng.normal(size=shape)
        weights[~active] = 0.0

        # Analytical gradient via forward + exact top-down adjoint
        xi = filt.forward(rho_tilde)
        _ = float(np.sum(weights * xi))
        grad_analytic = filt.adjoint(weights)

        # Central finite-difference check across all active voxels
        eps = 1e-6
        grad_fd = np.zeros(shape, dtype=np.float64)
        for i in range(shape[0]):
            for j in range(shape[1]):
                for k in range(shape[2]):
                    if not active[i, j, k]:
                        continue
                    rt_plus = rho_tilde.copy()
                    rt_plus[i, j, k] += eps
                    f_plus = float(np.sum(weights * filt.forward(rt_plus)))

                    rt_minus = rho_tilde.copy()
                    rt_minus[i, j, k] -= eps
                    f_minus = float(np.sum(weights * filt.forward(rt_minus)))

                    grad_fd[i, j, k] = (f_plus - f_minus) / (2.0 * eps)

        diff_norm = float(np.linalg.norm(grad_analytic - grad_fd))
        ref_norm = float(np.linalg.norm(grad_fd))
        rel_err = diff_norm / max(ref_norm, 1e-12)
        print(f"\n[Test 2] Langelaar FD relative gradient error = {rel_err:.3e}")
        self.assertLess(
            rel_err,
            1e-4,
            f"Langelaar adjoint relative error {rel_err:.3e} exceeded 1e-4",
        )

    # ------------------------------------------------------------------
    # Test 3: 3D Cantilever / MBB Benchmark (Overhang OFF vs ON)
    # ------------------------------------------------------------------
    def test_3_bridge_benchmark_overhang_off_vs_on(self) -> None:
        t0 = time.perf_counter()
        with tempfile.TemporaryDirectory(prefix="simp_cantilever_") as tmpdir:
            tmp = Path(tmpdir)

            def make_req(enable_oh: bool, out_sub: str) -> dict:
                return {
                    "gridBoxMm": [40.0, 8.0, 16.0],
                    "boundaryZones": [
                        {
                            "Name": "wall_root",
                            "Role": "Mount",
                            "Shape": "Plane",
                            "Origin": [0.0, 4.0, 8.0],
                            "Axis": [1.0, 0.0, 0.0],
                        },
                        {
                            "Name": "tip_load",
                            "Role": "Load",
                            "Shape": "Box",
                            "Origin": [40.0, 4.0, 14.0],
                            "SizeMm": [2.0, 8.0, 4.0],
                        },
                    ],
                    "fem": {
                        "youngsModulusMPa": 2000.0,
                        "poissonsRatio": 0.3,
                        "boundaryConditions": [
                            {"zone": "wall_root", "type": "Fixed"},
                            {
                                "zone": "tip_load",
                                "type": "TotalForce",
                                "forceN": [0.0, 0.0, -100.0],
                            },
                        ],
                    },
                    "config": {
                        "voxelSizeMm": 2.0,
                        "targetVolumeFraction": 0.35,
                        "penaltyExponent": 3.0,
                        "filterRadiusVoxels": 1.5,
                        "enableOverhangFilter": enable_oh,
                        "maxOverhangDeg": 45.0,
                        "buildDirection": [0.0, 0.0, 1.0],
                        "maxIterations": 45,
                        "convergenceTol": 0.01,
                        "outputDir": str(tmp / out_sub),
                    },
                }

            resp_off = vsl.solve_request(make_req(False, "off"))
            resp_on = vsl.solve_request(make_req(True, "on"))

            self.assertTrue(resp_off["ok"], resp_off.get("error"))
            self.assertTrue(resp_on["ok"], resp_on.get("error"))

            m_off = resp_off["metrics"]
            m_on = resp_on["metrics"]
            dt = time.perf_counter() - t0
            print(
                f"\n[Test 3] Cantilever OFF: C={m_off['TopoOpt_FinalCompliance']:.2f}, "
                f"V={m_off['TopoOpt_VolumeFraction']:.4f}, "
                f"OH={m_off['TopoOpt_OverhangViolationPercent']:.2f}%, "
                f"it={m_off['TopoOpt_Iterations']}"
            )
            print(
                f"[Test 3] Cantilever ON : C={m_on['TopoOpt_FinalCompliance']:.2f}, "
                f"V={m_on['TopoOpt_VolumeFraction']:.4f}, "
                f"OH={m_on['TopoOpt_OverhangViolationPercent']:.2f}%, "
                f"it={m_on['TopoOpt_Iterations']} (total {dt:.2f}s)"
            )

            # Volume fraction within +-2% of 0.35
            self.assertAlmostEqual(m_off["TopoOpt_VolumeFraction"], 0.35, delta=0.02)
            self.assertAlmostEqual(m_on["TopoOpt_VolumeFraction"], 0.35, delta=0.02)

            # Overhang violation < 1.0% with filter and strictly much lower than without filter
            self.assertGreater(
                m_off["TopoOpt_OverhangViolationPercent"],
                5.0,
                "Expected substantial overhang violations without overhang filter on cantilever",
            )
            self.assertLess(m_on["TopoOpt_OverhangViolationPercent"], 1.0)
            self.assertLess(
                m_on["TopoOpt_OverhangViolationPercent"],
                m_off["TopoOpt_OverhangViolationPercent"],
            )

            # Finite positive compliance
            self.assertGreater(m_off["TopoOpt_FinalCompliance"], 0.0)
            self.assertGreater(m_on["TopoOpt_FinalCompliance"], 0.0)

            # Validate exported STL (watertight), VTI (valid XML), NPZ
            for label, resp in (("off", resp_off), ("on", resp_on)):
                stl_p = Path(resp["rawIsoSurfaceStlPath"])
                vti_p = Path(resp["densityFieldVtiPath"])
                npz_p = Path(resp["densityFieldNpzPath"])
                self.assertTrue(stl_p.is_file() and stl_p.stat().st_size > 0, f"{label} STL missing")
                self.assertTrue(vti_p.is_file() and vti_p.stat().st_size > 0, f"{label} VTI missing")
                self.assertTrue(npz_p.is_file() and npz_p.stat().st_size > 0, f"{label} NPZ missing")

                mesh = trimesh.load(str(stl_p), force="mesh")
                self.assertGreater(len(mesh.faces), 0)
                self.assertTrue(mesh.is_watertight, f"{label} STL is not watertight!")

                root = ET.parse(str(vti_p)).getroot()
                self.assertEqual(root.tag, "VTKFile")

    # ------------------------------------------------------------------
    # Test 4: NonDesign & FluidVoid Preservation + SupportNonDesignOverhangs
    # ------------------------------------------------------------------
    def test_4_nondesign_fluidvoid_preservation(self) -> None:
        with tempfile.TemporaryDirectory(prefix="simp_nd_fv_") as tmpdir:
            tmp = Path(tmpdir)

            # Design envelope: box [0, 0, 0] to [24, 16, 20]
            design_mesh = trimesh.creation.box(extents=[24.0, 16.0, 20.0])
            design_mesh.apply_translation([12.0, 8.0, 10.0])
            design_stl = tmp / "design.stl"
            design_mesh.export(str(design_stl))

            # Internal horizontal cylindrical FluidVoid along Y at x=12, z=12, r=3.0
            rot_y = trimesh.transformations.rotation_matrix(np.pi / 2.0, [1.0, 0.0, 0.0])
            fv_mesh = trimesh.creation.cylinder(radius=3.0, height=20.0, sections=32)
            fv_mesh.apply_transform(rot_y)
            fv_mesh.apply_translation([12.0, 8.0, 12.0])
            fv_stl = tmp / "fluid_void.stl"
            fv_mesh.export(str(fv_stl))

            # NonDesign cylindrical shell around the FluidVoid (r=5.5)
            nd_mesh = trimesh.creation.cylinder(radius=5.5, height=16.0, sections=32)
            nd_mesh.apply_transform(rot_y)
            nd_mesh.apply_translation([12.0, 8.0, 12.0])
            nd_stl = tmp / "nondesign.stl"
            nd_mesh.export(str(nd_stl))

            req = {
                "designEnvelopeStl": str(design_stl),
                "nonDesignStl": str(nd_stl),
                "fluidVoidStl": str(fv_stl),
                "boundaryZones": [
                    {
                        "Name": "base_mount",
                        "Role": "Mount",
                        "Shape": "Plane",
                        "Origin": [12.0, 8.0, 0.0],
                        "Axis": [0.0, 0.0, 1.0],
                    },
                    {
                        "Name": "top_load",
                        "Role": "Load",
                        "Shape": "Box",
                        "Origin": [12.0, 8.0, 20.0],
                        "SizeMm": [8.0, 16.0, 1.0],
                    },
                ],
                "fem": {
                    "youngsModulusMPa": 2000.0,
                    "poissonsRatio": 0.3,
                    "boundaryConditions": [
                        {"zone": "base_mount", "type": "Fixed"},
                        {"zone": "top_load", "type": "TotalForce", "forceN": [0.0, 0.0, -80.0]},
                    ],
                },
                "config": {
                    "voxelSizeMm": 2.0,
                    "targetVolumeFraction": 0.35,
                    "penaltyExponent": 3.0,
                    "filterRadiusVoxels": 1.5,
                    "enableOverhangFilter": True,
                    "maxOverhangDeg": 45.0,
                    "buildDirection": [0.0, 0.0, 1.0],
                    "supportNonDesignOverhangs": True,
                    "maxIterations": 30,
                    "convergenceTol": 0.01,
                    "outputDir": str(tmp / "out"),
                },
            }

            resp = vsl.solve_request(req)
            self.assertTrue(resp["ok"], resp.get("error"))

            data = np.load(resp["densityFieldNpzPath"])
            xi = data["xi"]
            active_mask = data["active_mask"]
            pinned_mask = data["pinned_solid_mask"]
            free_mask = data["free_mask"]

            # 1. FluidVoid (inactive) voxels must be strictly 0
            inactive = ~active_mask
            self.assertGreater(int(np.count_nonzero(inactive)), 0, "FluidVoid should carve inactive voxels")
            self.assertEqual(float(np.max(np.abs(xi[inactive]))), 0.0)

            # 2. NonDesign voxels must remain preserved (high density)
            self.assertGreater(int(np.count_nonzero(pinned_mask)), 0, "NonDesign mask should be non-empty")
            mean_nd = float(np.mean(xi[pinned_mask]))
            print(
                f"\n[Test 4] NonDesign mean xi={mean_nd:.4f}, "
                f"Free volfrac={resp['metrics']['TopoOpt_VolumeFraction']:.4f}, "
                f"C={resp['metrics']['TopoOpt_FinalCompliance']:.2f}"
            )
            self.assertGreater(mean_nd, 0.85, "NonDesign shell should stay solid")

            # 3. Free voxels below the NonDesign shell should grow supporting material
            nd_k_min = int(np.min(np.nonzero(pinned_mask)[2]))
            below_free = free_mask.copy()
            below_free[:, :, nd_k_min:] = False
            self.assertGreater(int(np.count_nonzero(below_free)), 0)
            self.assertGreater(
                float(np.mean(xi[below_free])),
                0.15,
                "Expected support material to grow underneath overhanging NonDesign shell",
            )

            # 4. Watertight STL
            mesh = trimesh.load(resp["rawIsoSurfaceStlPath"], force="mesh")
            self.assertTrue(mesh.is_watertight)

    # ------------------------------------------------------------------
    # Test 5: FDM Z-Orthotropy (0.7) & Non-Z Build Direction ([1, 0, 0])
    # ------------------------------------------------------------------
    def test_5_fdm_orthotropy_and_rotated_build_direction(self) -> None:
        # Check constitutive matrix orthotropy directly
        D_iso = vsl.build_constitutive_matrix(2000.0, 0.3, 1.0)
        D_fdm = vsl.build_constitutive_matrix(2000.0, 0.3, 0.7)
        self.assertLess(D_fdm[2, 2], D_iso[2, 2])
        self.assertLess(D_fdm[2, 2], D_fdm[0, 0])
        self.assertTrue(np.all(np.linalg.eigvalsh(D_fdm) > 0.0), "Orthotropic D must be SPD")

        # Full CLI end-to-end test via --request / --response with buildDirection = [1, 0, 0]
        with tempfile.TemporaryDirectory(prefix="simp_rot_") as tmpdir:
            tmp = Path(tmpdir)
            req_path = tmp / "req.json"
            resp_path = tmp / "resp.json"

            req = {
                "gridBoxMm": [24.0, 10.0, 12.0],
                "boundaryZones": [
                    {
                        "Name": "root",
                        "Role": "Mount",
                        "Shape": "Plane",
                        "Origin": [0.0, 5.0, 6.0],
                        "Axis": [1.0, 0.0, 0.0],
                    },
                    {
                        "Name": "tip",
                        "Role": "Load",
                        "Shape": "Box",
                        "Origin": [24.0, 5.0, 6.0],
                        "SizeMm": [2.0, 10.0, 4.0],
                    },
                ],
                "fem": {
                    "youngsModulusMPa": 2000.0,
                    "poissonsRatio": 0.3,
                    "boundaryConditions": [
                        {"zone": "root", "type": "Fixed"},
                        {"zone": "tip", "type": "TotalForce", "forceN": [0.0, 0.0, -50.0]},
                    ],
                },
                "config": {
                    "voxelSizeMm": 2.0,
                    "targetVolumeFraction": 0.40,
                    "penaltyExponent": 3.0,
                    "filterRadiusVoxels": 1.5,
                    "enableOverhangFilter": True,
                    "maxOverhangDeg": 45.0,
                    "buildDirection": [1.0, 0.0, 0.0],
                    "fdmZStiffnessRatio": 0.7,
                    "maxIterations": 25,
                    "convergenceTol": 0.01,
                    "outputDir": str(tmp / "out"),
                },
            }
            req_path.write_text(json.dumps(req, indent=2), encoding="utf-8")

            proc = subprocess.run(
                [
                    sys.executable,
                    str(WORKER_PATH),
                    "--request",
                    str(req_path),
                    "--response",
                    str(resp_path),
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"CLI failed: {proc.stderr}\n{proc.stdout}")

            raw_bytes = resp_path.read_bytes()
            self.assertFalse(raw_bytes.startswith(b"\xef\xbb\xbf"), "Response JSON must not have UTF-8 BOM")
            resp = json.loads(raw_bytes.decode("utf-8"))
            self.assertTrue(resp["ok"], resp.get("error"))

            m = resp["metrics"]
            print(
                f"\n[Test 5] Rotated [1,0,0] + FDM 0.7: C={m['TopoOpt_FinalCompliance']:.2f}, "
                f"V={m['TopoOpt_VolumeFraction']:.4f}, OH={m['TopoOpt_OverhangViolationPercent']:.2f}%"
            )
            self.assertAlmostEqual(m["TopoOpt_VolumeFraction"], 0.40, delta=0.02)
            self.assertLess(m["TopoOpt_OverhangViolationPercent"], 1.0)

            # Verify exported STL was rotated back into original world frame [0..24, 0..10, 0..12]
            mesh = trimesh.load(resp["rawIsoSurfaceStlPath"], force="mesh")
            self.assertTrue(mesh.is_watertight)
            bmin, bmax = mesh.bounds
            extents = bmax - bmin
            # Longest dimension must still be along world X (~24 mm), not Z!
            self.assertGreater(extents[0], extents[1] + 5.0)
            self.assertGreater(extents[0], extents[2] + 5.0)
            self.assertGreaterEqual(bmin[0], -1.5)
            self.assertLessEqual(bmax[0], 25.5)


if __name__ == "__main__":
    unittest.main(verbosity=2)
