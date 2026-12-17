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


def mock_rtree_absent():
    """Context in which 'import rtree' / 'import embreex' fail, as in the shipped worker env."""
    from unittest import mock

    return mock.patch.dict(sys.modules, {"rtree": None, "embreex": None})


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
                        "filterRadiusMm": 3.0,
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
                f"\n[Test 3] Cantilever OFF: C={m_off['TopoOpt_ComplianceNmm']:.2f}, "
                f"V={m_off['TopoOpt_VolumeFraction']:.4f}, "
                f"OH={m_off['TopoOpt_OverhangViolationPercent']:.2f}%, "
                f"it={m_off['TopoOpt_Iterations']}"
            )
            print(
                f"[Test 3] Cantilever ON : C={m_on['TopoOpt_ComplianceNmm']:.2f}, "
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

            # Finite positive compliance, unified units (U = f^T u / 2, N mm -> J)
            self.assertGreater(m_off["TopoOpt_ComplianceNmm"], 0.0)
            self.assertGreater(m_on["TopoOpt_ComplianceNmm"], 0.0)
            self.assertAlmostEqual(m_on["TopoOpt_StrainEnergyJ"], 0.5e-3 * m_on["TopoOpt_ComplianceNmm"], places=12)

            # Load bookkeeping: applied surface force = the prescribed total force, reactions balance it
            for m in (m_off, m_on):
                self.assertAlmostEqual(m["TopoOpt_SurfaceForceZN"], -100.0, places=9)
                self.assertAlmostEqual(m["TopoOpt_SurfaceForceXN"], 0.0, places=9)
                self.assertAlmostEqual(m["TopoOpt_ReactionZN"], 100.0, delta=1e-4)
                self.assertLess(m["TopoOpt_EquilibriumError"], 1e-5)
                self.assertEqual(m["TopoOpt_OverhangStencilSize"], 5)
                self.assertEqual(m["TopoOpt_FinalPenalty"], 3.0)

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
                    "filterRadiusMm": 3.0,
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
                f"C={resp['metrics']['TopoOpt_ComplianceNmm']:.2f}"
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
                    "filterRadiusMm": 3.0,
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
                f"\n[Test 5] Rotated [1,0,0] + FDM 0.7: C={m['TopoOpt_ComplianceNmm']:.2f}, "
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


def _box_domain(n: tuple, h: float = 1.0):
    """Active mask, compact mesh and boundary faces of an n-voxel box at the origin."""
    active = np.ones(n, dtype=bool)
    origin = np.zeros(3)
    _, coords, edof = vsl.build_compact_mesh(active, origin, h)
    faces, normals, cents = vsl.compute_boundary_faces(active, origin, h)
    return active, coords, edof, faces, normals, cents


class TestPhase51LoadsAndPrintability(unittest.TestCase):
    """Phase 5.1 WP4/WP6: loads with CalculiX semantics, stencil, voxelization, continuation, self-weight."""

    def test_boundary_faces_of_a_box(self) -> None:
        _, _, _, faces, normals, _ = _box_domain((3, 4, 5))
        self.assertEqual(len(faces), 2 * (3 * 4 + 4 * 5 + 3 * 5))
        # closed surface: sum of outward area vectors is zero
        np.testing.assert_allclose(normals.sum(axis=0), 0.0, atol=1e-12)

    def test_pressure_on_a_flat_face_gives_p_times_area_along_minus_normal(self) -> None:
        _, coords, _, faces, normals, _ = _box_domain((10, 10, 10))
        zones = {"end": {"Name": "end", "Shape": "Plane", "Origin": [10.0, 5.0, 5.0], "Axis": [1.0, 0.0, 0.0]}}
        bcs = [{"zone": "end", "type": "Pressure", "pressureMPa": 2.0}]
        warn: list = []
        f, _ = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, warn)
        res = np.array([f[d::3].sum() for d in range(3)])
        np.testing.assert_allclose(res, [-2.0 * 100.0, 0.0, 0.0], atol=1e-9)

    def test_closed_pressurized_cavity_has_zero_net_force(self) -> None:
        active = np.ones((14, 14, 14), dtype=bool)
        active[4:10, 4:10, 4:10] = False  # 6 mm cubic fluid cavity
        origin = np.zeros(3)
        _, coords, _ = vsl.build_compact_mesh(active, origin, 1.0)
        faces, normals, _ = vsl.compute_boundary_faces(active, origin, 1.0)
        zones = {"cav": {"Name": "cav", "Shape": "Box", "Origin": [7.0, 7.0, 7.0], "SizeMm": [6.0, 6.0, 6.0]}}
        bcs = [{"zone": "cav", "type": "Pressure", "pressureMPa": 1.5}]
        f, _ = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, [])
        res = np.array([f[d::3].sum() for d in range(3)])
        np.testing.assert_allclose(res, 0.0, atol=1e-9)
        # but every cavity wall is loaded: +x wall of the cavity pushes in +x with p * 36 mm^2
        wall = coords[:, 0] > 9.5
        self.assertAlmostEqual(float(f[0::3][wall & (coords[:, 0] < 10.5)].sum()), 1.5 * 36.0, places=9)
        # the outer surface is not in the zone and carries nothing
        outer = (coords.min(axis=1) < 0.5) | (coords.max(axis=1) > 13.5)
        self.assertEqual(float(np.abs(f.reshape(-1, 3)[outer]).sum()), 0.0)

    def test_pressure_on_a_thin_wetted_wall_loads_only_the_fluid_side(self) -> None:
        # 1-voxel wall between a fluid void (x < 2) and the outside: a coarse distance zone reaches both faces
        active = np.zeros((6, 4, 4), dtype=bool)
        active[2, :, :] = True
        void = np.zeros_like(active)
        void[0:2, :, :] = True
        origin = np.zeros(3)
        _, coords, _ = vsl.build_compact_mesh(active, origin, 1.0)
        faces, normals, cents = vsl.compute_boundary_faces(active, origin, 1.0)
        nb = np.floor(cents + 0.5 * normals).astype(int)
        inside = np.all((nb >= 0) & (nb < np.array(active.shape)), axis=1)
        wetted = np.zeros(len(faces), dtype=bool)
        wetted[inside] = void[nb[inside, 0], nb[inside, 1], nb[inside, 2]]
        zones = {"wet": {"Name": "wet", "Shape": "Box", "Origin": [2.5, 2.0, 2.0], "SizeMm": [3.0, 4.0, 4.0]}}
        bcs = [{"zone": "wet", "type": "Pressure", "pressureMPa": 1.0}]
        f_all, _ = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, [])
        f_wet, _ = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, [], wetted)
        self.assertAlmostEqual(float(f_all[0::3].sum()), 0.0, places=9)        # both faces: cancels (wrong)
        self.assertAlmostEqual(float(f_wet[0::3].sum()), 16.0, places=9)       # fluid side only: p * A along +x

    def test_total_force_is_area_weighted_on_zone_faces_only(self) -> None:
        _, coords, _, faces, normals, _ = _box_domain((10, 6, 6))
        zones = {"tip": {"Name": "tip", "Shape": "Box", "Origin": [9.0, 3.0, 3.0], "SizeMm": [2.0, 6.0, 6.0]}}
        bcs = [{"zone": "tip", "type": "TotalForce", "forceN": [0.0, 0.0, -60.0]}]
        f, _ = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, [])
        np.testing.assert_allclose([f[d::3].sum() for d in range(3)], [0.0, 0.0, -60.0], atol=1e-9)
        loaded = np.flatnonzero(np.abs(f[2::3]) > 0)
        interior = (coords[loaded].min(axis=1) > 0.5) & (coords[loaded, 1] < 5.5) & (coords[loaded, 2] < 5.5) & (coords[loaded, 0] < 9.5)
        self.assertFalse(np.any(interior), "TotalForce must not load interior nodes of a Box zone")

    def test_sliding_rejects_oblique_normals(self) -> None:
        _, coords, _, faces, normals, _ = _box_domain((4, 4, 4))
        zones = {"base": {"Name": "base", "Shape": "Plane", "Origin": [2.0, 2.0, 0.0], "Axis": [0.0, 0.0, 1.0]}}
        ok = [{"zone": "base", "type": "Sliding", "slideNormal": [0.0, 0.0, 1.0]}]
        _, fixed = vsl.assemble_surface_loads(ok, zones, coords, faces, normals, np.eye(3), 1.0, [])
        self.assertTrue(np.all(np.concatenate(fixed) % 3 == 2))
        bad = [{"zone": "base", "type": "Sliding", "slideNormal": [0.0, 0.3, 1.0]}]
        with self.assertRaisesRegex(ValueError, "not aligned"):
            vsl.assemble_surface_loads(bad, zones, coords, faces, normals, np.eye(3), 1.0, [])

    def test_overhang_stencil_and_angle_quantization(self) -> None:
        self.assertEqual(len(vsl.get_overhang_footprint(45.0)), 5)  # Langelaar (2016) Eq. 1: cross
        self.assertEqual(len(vsl.get_overhang_footprint(45.0, "Moore9")), 9)
        ax, diag = vsl.overhang_stencil_angles("Cross5")
        self.assertAlmostEqual(ax, 45.0)
        self.assertAlmostEqual(diag, 35.26, places=2)
        self.assertAlmostEqual(vsl.overhang_stencil_angles("Moore9")[1], 54.74, places=2)
        for bad in (30.0, 42.0, 60.0):
            with self.assertRaisesRegex(ValueError, "cannot be represented exactly"):
                vsl.get_overhang_footprint(bad)

    def test_cross_stencil_flags_a_diagonal_staircase_that_moore_accepts(self) -> None:
        xi = np.zeros((6, 6, 4))
        for k in range(4):
            xi[k, k, k] = 1.0  # one voxel per layer stepping along the diagonal (54.7 deg)
        self.assertGreater(vsl.compute_overhang_violation_percent(xi, 45.0, stencil="Cross5"), 0.0)
        self.assertEqual(vsl.compute_overhang_violation_percent(xi, 45.0, stencil="Moore9"), 0.0)

    def test_voxelization_never_fills_the_bounding_box_on_failure(self) -> None:
        box = trimesh.creation.box(extents=(4.0, 4.0, 4.0))
        open_mesh = trimesh.Trimesh(vertices=box.vertices, faces=box.faces[:-2], process=False)
        self.assertFalse(open_mesh.is_watertight)

        def _boom(*_a, **_k):
            raise RuntimeError("fill failed")

        open_mesh.voxelized = _boom  # type: ignore[assignment]
        with self.assertRaisesRegex(ValueError, "never treats the bounding box as solid"):
            vsl.voxelize_mesh_on_grid(open_mesh, np.array([-2.0, -2.0, -2.0]), 1.0, (4, 4, 4), "Test", {})
        paths: dict = {}
        vsl.voxelize_mesh_on_grid(box, np.array([-2.0, -2.0, -2.0]), 1.0, (4, 4, 4), "Box", paths)
        self.assertIn(paths["Box"], ("box", "contains"))

    @staticmethod
    def _rotation(ax: float, ay: float, az: float) -> np.ndarray:
        cx_, sx_ = np.cos(ax), np.sin(ax)
        cy_, sy_ = np.cos(ay), np.sin(ay)
        cz_, sz_ = np.cos(az), np.sin(az)
        rx = np.array([[1, 0, 0], [0, cx_, -sx_], [0, sx_, cx_]])
        ry = np.array([[cy_, 0, sy_], [0, 1, 0], [-sy_, 0, cy_]])
        rz = np.array([[cz_, -sz_, 0], [sz_, cz_, 0], [0, 0, 1]])
        return rz @ ry @ rx

    def test_parity_voxelization_is_exact_and_needs_no_rtree(self) -> None:
        """Watertight meshes are voxelized by the exact ray-parity test, even without rtree."""
        from unittest import mock

        rot = self._rotation(0.3, -0.5, 0.7)
        box = trimesh.creation.box(extents=(6.0, 4.0, 3.0))
        box.vertices = np.asarray(box.vertices) @ rot.T  # rotated: not the axis-aligned fast path
        ring = trimesh.creation.annulus(r_min=2.0, r_max=5.0, height=4.0, sections=128)
        h, n = 0.37, 32
        origin = np.array([-6.0, -6.0, -6.0])
        c = origin[0] + (np.arange(n) + 0.5) * h
        gx, gy, gz = np.meshgrid(c, c, c, indexing="ij")
        pts = np.column_stack([gx.ravel(), gy.ravel(), gz.ravel()])

        with mock.patch.dict(sys.modules, {"rtree": None, "embreex": None}):
            paths: dict = {}
            m_box = vsl.voxelize_mesh_on_grid(box, origin, h, (n, n, n), "RotBox", paths).ravel()
            m_ring = vsl.voxelize_mesh_on_grid(ring, origin, h, (n, n, n), "Ring", paths).ravel()
        self.assertEqual(paths["RotBox"], "contains")
        self.assertEqual(paths["Ring"], "contains")

        q = pts @ rot  # back into the box frame (rot is orthonormal)
        exact_box = np.all(np.abs(q) <= np.array([3.0, 2.0, 1.5]), axis=1)
        np.testing.assert_array_equal(m_box, exact_box)

        # Annulus: polygonal (128 sections) vs. analytic circle; ignore the chord band.
        r = np.hypot(pts[:, 0], pts[:, 1])
        chord = 5.0 * (1.0 - np.cos(np.pi / 128)) + 1e-9
        exact_ring = (r >= 2.0) & (r <= 5.0) & (np.abs(pts[:, 2]) <= 2.0)
        clear = (np.abs(r - 2.0) > chord) & (np.abs(r - 5.0) > chord)
        np.testing.assert_array_equal(m_ring[clear], exact_ring[clear])
        self.assertGreater(int(np.sum(exact_ring)), 1000)
        self.assertFalse(np.any(m_ring[r < 1.9]))  # the hole stays empty (non-convex shape)

    def test_point_to_mesh_distance_matches_the_analytic_box_distance(self) -> None:
        rot = self._rotation(-0.2, 0.4, 1.1)
        half = np.array([3.0, 2.0, 1.0])
        box = trimesh.creation.box(extents=2.0 * half)
        box.vertices = np.asarray(box.vertices) @ rot.T
        rng = np.random.default_rng(7)
        pts = rng.uniform(-5.0, 5.0, size=(4000, 3))
        q = np.abs(pts @ rot) - half
        outside = np.linalg.norm(np.maximum(q, 0.0), axis=1)
        inside = -np.minimum(np.max(q, axis=1), 0.0)
        exact = outside + inside
        tris = np.asarray(box.vertices)[np.asarray(box.faces)]
        with mock_rtree_absent():
            d = vsl._points_to_mesh_distance(tris, pts, max_dist=0.8)
        near = exact <= 0.8
        self.assertGreater(int(np.sum(near)), 200)
        np.testing.assert_allclose(d[near], exact[near], atol=1e-9)
        self.assertTrue(np.all(d[~near] > 0.8 - 1e-9))

    def test_patch_stl_zone_selects_the_nodes_within_one_voxel_of_the_patch(self) -> None:
        # A 10 x 6 mm patch in the plane z = 2 (two triangles), nodes on a 1 mm lattice.
        verts = np.array([[0.0, 0.0, 2.0], [10.0, 0.0, 2.0], [10.0, 6.0, 2.0], [0.0, 6.0, 2.0]])
        patch = trimesh.Trimesh(vertices=verts, faces=[[0, 1, 2], [0, 2, 3]], process=False)
        g = np.arange(-2.0, 13.0, 1.0)
        gx, gy, gz = np.meshgrid(g, np.arange(-2.0, 9.0, 1.0), np.arange(0.25, 5.0, 1.0), indexing="ij")
        nodes = np.column_stack([gx.ravel(), gy.ravel(), gz.ravel()])
        h = 1.0
        dx = np.maximum(np.maximum(0.0 - nodes[:, 0], nodes[:, 0] - 10.0), 0.0)
        dy = np.maximum(np.maximum(0.0 - nodes[:, 1], nodes[:, 1] - 6.0), 0.0)
        exact = np.sqrt(dx ** 2 + dy ** 2 + (nodes[:, 2] - 2.0) ** 2) <= h
        with tempfile.TemporaryDirectory() as tmpdir:
            stl = Path(tmpdir) / "patch.stl"
            patch.export(stl)
            with mock_rtree_absent():
                got = vsl._match_nodes_in_zone(
                    {"shape": "PatchStl", "patchStlPath": str(stl)}, nodes, np.eye(3), h)
        np.testing.assert_array_equal(got, exact)
        self.assertEqual(int(np.sum(got)), int(np.sum(exact)))

    def test_self_weight_compliance_sensitivity_matches_finite_differences(self) -> None:
        active, coords, edof, faces, normals, _ = _box_domain((6, 2, 3))
        zones = {"root": {"Name": "root", "Shape": "Plane", "Origin": [0.0, 1.0, 1.5], "Axis": [1.0, 0.0, 0.0]},
                 "tip": {"Name": "tip", "Shape": "Plane", "Origin": [6.0, 1.0, 1.5], "Axis": [1.0, 0.0, 0.0]}}
        bcs = [{"zone": "root", "type": "Fixed"}, {"zone": "tip", "type": "TotalForce", "forceN": [0.0, 0.0, -1.0]}]
        f_s, fixed = vsl.assemble_surface_loads(bcs, zones, coords, faces, normals, np.eye(3), 1.0, [])
        K0 = vsl.compute_h8_element_stiffness(1.0, 1000.0, 0.3, 1.0)
        grav_node = (1e-3 * 1.0 / 8.0) * np.array([0.0, 0.0, -9810.0])  # exaggerated density -> self-weight matters

        def f_of(xi):
            fg = np.zeros(3 * coords.shape[0])
            for c in range(8):
                for d in range(3):
                    np.add.at(fg, edof[:, 3 * c + d], xi * grav_node[d])
            return f_s + fg

        fem = vsl.CompactVoxelFEM(active, np.zeros(3), 1.0, K0, np.unique(np.concatenate(fixed)).astype(np.int32),
                                  f_of(np.full(len(edof), 0.5)), coords, edof)

        def compliance(xi):
            E, dE = vsl.simp_interpolation(xi, 3.0, 1e-6, 0.1)
            fem.set_load(f_of(xi))
            u, ce, c = fem.solve(E)
            return c, -dE * ce + 2.0 * np.einsum("enk,k->e", u[edof].reshape(-1, 8, 3), grav_node)

        rng = np.random.default_rng(7)
        xi = rng.uniform(0.3, 0.9, len(edof))
        _, grad = compliance(xi)
        for e in (0, 5, 17, len(edof) - 1):
            d = np.zeros_like(xi)
            d[e] = 1e-6
            fd = (compliance(xi + d)[0] - compliance(xi - d)[0]) / 2e-6
            self.assertAlmostEqual(grad[e], fd, delta=1e-5 * max(1.0, abs(fd)))

    def test_symmetric_load_case_gives_a_symmetric_design(self) -> None:
        with tempfile.TemporaryDirectory(prefix="simp_sym_") as tmpdir:
            req = {
                "gridBoxMm": [24.0, 6.0, 8.0],
                "boundaryZones": [
                    {"Name": "left", "Shape": "Plane", "Origin": [0.0, 3.0, 4.0], "Axis": [1.0, 0.0, 0.0]},
                    {"Name": "right", "Shape": "Plane", "Origin": [24.0, 3.0, 4.0], "Axis": [1.0, 0.0, 0.0]},
                    {"Name": "mid", "Shape": "Box", "Origin": [12.0, 3.0, 8.0], "SizeMm": [4.0, 6.0, 1.0]},
                ],
                "fem": {"youngsModulusMPa": 2000.0, "poissonsRatio": 0.3, "boundaryConditions": [
                    {"zone": "left", "type": "Fixed"}, {"zone": "right", "type": "Fixed"},
                    {"zone": "mid", "type": "TotalForce", "forceN": [0.0, 0.0, -10.0]}]},
                "config": {"voxelSizeMm": 1.0, "targetVolumeFraction": 0.4, "filterRadiusMm": 1.5,
                           "enableOverhangFilter": False, "maxIterations": 20, "outputDir": tmpdir},
            }
            resp = vsl.solve_request(req)
            xi = np.load(resp["densityFieldNpzPath"])["xi"]
            self.assertLess(float(np.max(np.abs(xi - xi[::-1, :, :]))), 1e-4)
            self.assertLess(float(np.max(np.abs(xi - xi[:, ::-1, :]))), 1e-4)


class TestPhase52MultiLoad(unittest.TestCase):
    """Phase 5.2 WP5.2.4: several load cases with one stiffness matrix, objective sum_k w_k c_k."""

    WEIGHTS = np.array([1.0, 0.7, 2.0])

    def _problem(self, n=(6, 2, 3)):
        """Cantilever with three load cases: tip force, pressure + gravity, gravity along another axis only."""
        active, coords, edof, faces, normals, _ = _box_domain(n)
        mid = [0.5 * v for v in n]
        zones = {
            "root": {"Name": "root", "Shape": "Plane", "Origin": [0.0, mid[1], mid[2]], "Axis": [1.0, 0.0, 0.0]},
            "tip": {"Name": "tip", "Shape": "Plane", "Origin": [float(n[0]), mid[1], mid[2]], "Axis": [1.0, 0.0, 0.0]},
            "top": {"Name": "top", "Shape": "Plane", "Origin": [mid[0], mid[1], float(n[2])], "Axis": [0.0, 0.0, 1.0]},
        }
        loads = [
            [{"zone": "tip", "type": "TotalForce", "forceN": [0.0, 60.0, -120.0]}],
            [{"zone": "top", "type": "Pressure", "pressureMPa": 5.0}],
            [],
        ]
        f_s, fixed = [], None
        for bcs in loads:
            f, fx = vsl.assemble_surface_loads(
                [{"zone": "root", "type": "Fixed"}] + bcs, zones, coords, faces, normals, np.eye(3), 1.0, [])
            f_s.append(f)
            fixed = np.unique(np.concatenate(fx)).astype(np.int32)
        f_s = np.array(f_s)
        # nodal force of one solid voxel, exaggerated density so that self-weight matters
        grav = (1e-3 / 8.0) * np.array([[0.0, 0.0, 0.0], [0.0, 0.0, -9810.0], [0.0, 4000.0, -3000.0]])
        K0 = vsl.compute_h8_element_stiffness(1.0, 1000.0, 0.3, 1.0)
        f0 = f_s + vsl.gravity_loads(np.full(len(edof), 0.5), edof, f_s.shape[1], grav)
        fem = vsl.CompactVoxelFEM(active, np.zeros(3), 1.0, K0, fixed, f0, coords, edof)
        return active, fem, f_s, grav

    @staticmethod
    def _fd_gradient(objective, x: np.ndarray, eps: float) -> np.ndarray:
        """4th-order central differences."""
        grad = np.zeros_like(x)
        for e in range(len(x)):
            d = np.zeros_like(x)
            d[e] = eps
            grad[e] = (8.0 * (objective(x + d) - objective(x - d))
                       - (objective(x + 2 * d) - objective(x - 2 * d))) / (12.0 * eps)
        return grad

    def test_multi_load_adjoint_matches_finite_differences(self) -> None:
        _, fem, f_s, grav = self._problem()

        def evaluate(xi):
            return vsl.evaluate_weighted_compliance(fem, xi, 3.0, 1e-6, 0.1, f_s, grav, self.WEIGHTS)

        xi = np.random.default_rng(11).uniform(0.3, 0.9, fem.n_elem)
        res = evaluate(xi)
        fd = self._fd_gradient(lambda x: evaluate(x)["objective"], xi, 1e-3)
        err = float(np.linalg.norm(res["dC_dxi"] - fd) / np.linalg.norm(fd))
        # every load case must contribute noticeably to the checked gradient
        shares = self.WEIGHTS * res["compliances"] / res["objective"]
        print(f"\n[Multi-load] FD relative gradient error dC/dxi = {err:.3e} (shares {np.round(shares, 3)})")
        self.assertLess(err, 1e-6)
        self.assertGreater(float(shares.min()), 0.05)

    def test_multi_load_adjoint_through_the_filters_matches_finite_differences(self) -> None:
        active, fem, f_s, grav = self._problem()
        H = vsl.build_density_filter(active, 1.5)
        overhang = vsl.LangelaarOverhangFilter(active.shape, active)

        def physical(rho):
            return overhang.forward((H @ rho).reshape(active.shape)).ravel()

        def evaluate(rho):
            return vsl.evaluate_weighted_compliance(fem, physical(rho), 3.0, 1e-6, 0.1, f_s, grav, self.WEIGHTS)

        rho = np.random.default_rng(5).uniform(0.4, 0.9, fem.n_elem)
        dC_dxi = evaluate(rho)["dC_dxi"]
        grad = H.T @ overhang.adjoint(dC_dxi.reshape(active.shape)).ravel()
        fd = self._fd_gradient(lambda r: evaluate(r)["objective"], rho, 1e-4)
        err = float(np.linalg.norm(grad - fd) / np.linalg.norm(fd))
        print(f"\n[Multi-load] FD relative gradient error dC/drho (density + overhang filter) = {err:.3e}")
        self.assertLess(err, 1e-6)

    def test_all_load_cases_are_solved_with_one_factorization(self) -> None:
        from unittest import mock

        import pyamg
        import scipy.sparse.linalg as sla

        for n, target, name in (((6, 2, 3), sla, "spsolve"),
                                ((20, 10, 10), pyamg, "smoothed_aggregation_solver")):
            _, fem, f_s, grav = self._problem(n)
            self.assertEqual(fem._use_amg, name != "spsolve")
            E = np.random.default_rng(3).uniform(0.3, 1.0, fem.n_elem)
            loads = fem._loads.copy()
            with mock.patch.object(target, name, wraps=getattr(target, name)) as factorize:
                u, ce, c = fem.solve_cases(E)
            self.assertEqual(factorize.call_count, 1)
            for k, f in enumerate(loads):
                single = vsl.CompactVoxelFEM(np.ones(n, dtype=bool), np.zeros(3), 1.0, fem.K0,
                                             np.flatnonzero(fem._fixed_mask).astype(np.int32), f,
                                             *_box_domain(n)[1:3])
                u1, _, c1 = single.solve(E)
                np.testing.assert_allclose(u[k], u1, atol=2e-4 * np.abs(u1).max())
                self.assertAlmostEqual(c[k] / c1, 1.0, delta=1e-6)
                self.assertAlmostEqual(c[k] / float(f @ u[k]), 1.0, delta=1e-4)

    @staticmethod
    def _portal_request(fem: dict, out: str, **config) -> dict:
        """Block fixed at its base, loaded on the top face."""
        return {
            "gridBoxMm": [16.0, 4.0, 12.0],
            "boundaryZones": [
                {"Name": "base", "Shape": "Plane", "Origin": [8.0, 2.0, 0.0], "Axis": [0.0, 0.0, 1.0]},
                {"Name": "top", "Shape": "Box", "Origin": [8.0, 2.0, 12.0], "SizeMm": [2.0, 4.0, 1.0]},
                {"Name": "side", "Shape": "Plane", "Origin": [0.0, 2.0, 6.0], "Axis": [1.0, 0.0, 0.0]},
            ],
            "fem": {"youngsModulusMPa": 2000.0, "poissonsRatio": 0.3, "densityTonMm3": 1.2e-9, **fem},
            "config": {"voxelSizeMm": 1.0, "targetVolumeFraction": 0.35, "filterRadiusMm": 1.5,
                       "enableOverhangFilter": True, "maxIterations": 25, "outputDir": out, **config},
        }

    @staticmethod
    def _bcs(fx: float, fz: float = -10.0, support: str = "base") -> list:
        return [{"zone": support, "type": "Fixed"}, {"zone": "top", "type": "TotalForce", "forceN": [fx, 0.0, fz]}]

    def test_mirrored_load_cases_give_a_symmetric_design(self) -> None:
        def asymmetry(fem: dict) -> tuple:
            with tempfile.TemporaryDirectory(prefix="simp_multi_") as tmpdir:
                resp = vsl.solve_request(self._portal_request(fem, tmpdir))
                xi = np.load(resp["densityFieldNpzPath"])["xi"]
                return float(np.max(np.abs(xi - xi[::-1, :, :]))), resp

        asym, resp = asymmetry({"loadCases": [
            {"name": "Push right", "weight": 1.5, "boundaryConditions": self._bcs(10.0)},
            {"name": "Push left", "weight": 1.5, "boundaryConditions": self._bcs(-10.0)}]})
        self.assertLess(asym, 1e-4)
        # one of the two load cases alone gives a clearly one-sided design
        self.assertGreater(asymmetry({"boundaryConditions": self._bcs(10.0)})[0], 0.5)

        c = resp["load_case_compliances"]
        self.assertEqual(list(c), ["Push right", "Push left"])
        self.assertAlmostEqual(c["Push right"] / c["Push left"], 1.0, delta=1e-5)
        self.assertAlmostEqual(resp["compliance"], 1.5 * sum(c.values()), delta=1e-9 * resp["compliance"])
        m = resp["metrics"]
        self.assertEqual(m["TopoOpt_LoadCaseCount"], 2)
        self.assertEqual(m["TopoOpt_ComplianceNmm"], resp["compliance"])
        self.assertEqual(m["TopoOpt_LC_Push_right_ComplianceNmm"], c["Push right"])
        self.assertAlmostEqual(m["TopoOpt_LC_Push_right_SurfaceForceXN"], 10.0, places=9)
        self.assertAlmostEqual(m["TopoOpt_LC_Push_left_ReactionXN"], 10.0, delta=1e-6)
        self.assertNotIn("TopoOpt_ReactionXN", m)  # ambiguous with several load cases
        self.assertLess(m["TopoOpt_EquilibriumError"], 1e-6)

    def test_one_load_case_is_identical_to_the_single_load_request(self) -> None:
        single = {"boundaryConditions": self._bcs(4.0), "gravityMmS2": [0.0, 0.0, -9810.0]}
        variants = [
            single,
            {"loadCases": [{"name": "Only", "weight": 1.0, **single}]},
            # snake_case keys of the WP5.2.4 specification
            {"load_cases": [{"name": "Only", "boundary_conditions": self._bcs(4.0), "gravity_mm_s2": [0.0, 0.0, -9810.0]}]},
            {"loadCases": [], **single},
        ]
        results = []
        for fem in variants:
            with tempfile.TemporaryDirectory(prefix="simp_single_") as tmpdir:
                resp = vsl.solve_request(self._portal_request(fem, tmpdir, maxIterations=8))
                results.append((np.load(resp["densityFieldNpzPath"])["xi"], resp["metrics"]))
        for xi, metrics in results[1:]:
            np.testing.assert_array_equal(xi, results[0][0])
            self.assertEqual(metrics, results[0][1])

    def test_invalid_load_case_lists_are_rejected(self) -> None:
        a = {"name": "A", "boundaryConditions": self._bcs(1.0)}
        bad = [
            ([a, {"name": "B", "boundaryConditions": self._bcs(1.0, support="side")}], "'B' has other displacement supports than load case 'A'"),
            ([a, {"name": "B", "boundaryConditions": self._bcs(1.0)[1:]}], "other displacement supports"),
            ([a, {"name": "a", "boundaryConditions": self._bcs(2.0)}], "unique"),
            ([a, {"name": "B", "weight": 0.0, "boundaryConditions": self._bcs(2.0)}], "Weight"),
            ([a, {"name": "B", "boundaryConditions": self._bcs(0.0, 0.0)}], r"zero \(load case 2 of 2\)"),
        ]
        for cases, message in bad:
            with tempfile.TemporaryDirectory(prefix="simp_bad_") as tmpdir:
                with self.assertRaisesRegex(ValueError, message):
                    vsl.solve_request(self._portal_request({"loadCases": cases}, tmpdir))


if __name__ == "__main__":
    unittest.main(verbosity=2)
