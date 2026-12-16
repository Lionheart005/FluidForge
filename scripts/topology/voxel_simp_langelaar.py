#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
FluidForge Phase 5b.1 — Overhang-Free 3D Voxel-SIMP Topology Optimization Worker
with Langelaar (2016) AM Overhang Filter and Exact Vectorized Top-Down Adjoint.

CLI Protocol (mirrors scripts/optimizers/botorch_worker.py):
  --check
  --request <req.json> --response <resp.json>
  (or JSON via STDIN -> STDOUT)
"""

from __future__ import annotations

import os

# Prevent OpenBLAS/OMP thread thrashing on small 3x3/6x6 block ops inside PyAMG.
for _env_var in ("OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS"):
    os.environ.setdefault(_env_var, "1")

import argparse
import json
import math
import sys
import traceback
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple


def _check_environment() -> Tuple[bool, Dict[str, str], Optional[str]]:
    versions: Dict[str, str] = {}
    missing: List[str] = []
    for mod_name in ("numpy", "scipy", "pyamg", "skimage", "trimesh"):
        try:
            mod = __import__(mod_name)
            versions[mod_name] = str(getattr(mod, "__version__", "unknown"))
        except Exception as exc:
            missing.append(f"{mod_name}: {exc}")
    if missing:
        return False, versions, "; ".join(missing)
    return True, versions, None


# ---------------------------------------------------------------------------
# Helpers for JSON parsing & geometry transforms
# ---------------------------------------------------------------------------

def _get(obj: Dict[str, Any], *keys: str, default: Any = None) -> Any:
    for k in keys:
        if k in obj and obj[k] is not None:
            return obj[k]
    return default


def _parse_vec3(val: Any, default: Tuple[float, float, float] = (0.0, 0.0, 0.0)) -> "np.ndarray":
    import numpy as np

    if val is None:
        return np.array(default, dtype=np.float64)
    if isinstance(val, dict):
        x = float(_get(val, "x", "X", default=default[0]))
        y = float(_get(val, "y", "Y", default=default[1]))
        z = float(_get(val, "z", "Z", default=default[2]))
        return np.array([x, y, z], dtype=np.float64)
    if isinstance(val, (list, tuple)) and len(val) >= 3:
        return np.array([float(val[0]), float(val[1]), float(val[2])], dtype=np.float64)
    return np.array(default, dtype=np.float64)


def compute_build_rotation(build_direction: "np.ndarray") -> "np.ndarray":
    """Return 3x3 proper rotation matrix R such that R @ b_hat = [0, 0, 1]."""
    import numpy as np

    b = np.asarray(build_direction, dtype=np.float64).reshape(3)
    norm = float(np.linalg.norm(b))
    if norm < 1e-12:
        return np.eye(3, dtype=np.float64)
    b = b / norm
    target = np.array([0.0, 0.0, 1.0], dtype=np.float64)
    dot = float(np.dot(b, target))
    if dot > 1.0 - 1e-12:
        return np.eye(3, dtype=np.float64)
    if dot < -1.0 + 1e-12:
        # 180-degree rotation around X axis
        return np.diag([1.0, -1.0, -1.0]).astype(np.float64)

    axis = np.cross(b, target)
    sin_a = float(np.linalg.norm(axis))
    k = axis / sin_a
    K = np.array(
        [
            [0.0, -k[2], k[1]],
            [k[2], 0.0, -k[0]],
            [-k[1], k[0], 0.0],
        ],
        dtype=np.float64,
    )
    R = np.eye(3, dtype=np.float64) + sin_a * K + (1.0 - dot) * (K @ K)
    return R


# ---------------------------------------------------------------------------
# Mesh Loading & Voxelization
# ---------------------------------------------------------------------------

def _load_mesh_local(stl_path: str, R: "np.ndarray") -> "trimesh.Trimesh":
    import numpy as np
    import trimesh

    loaded = trimesh.load(stl_path, force="mesh")
    if isinstance(loaded, trimesh.Scene):
        meshes = [g for g in loaded.geometry.values() if isinstance(g, trimesh.Trimesh)]
        if not meshes:
            raise ValueError(f"STL scene at '{stl_path}' contains no meshes.")
        mesh = trimesh.util.concatenate(meshes)
    else:
        mesh = loaded.copy()

    # Rotate vertices into local build frame: p_local = R @ p_world = p_world @ R.T
    mesh.vertices = np.asarray(mesh.vertices, dtype=np.float64) @ R.T
    return mesh


def _make_box_mesh_local(grid_box: Any, R: "np.ndarray") -> "trimesh.Trimesh":
    import numpy as np
    import trimesh

    if isinstance(grid_box, dict):
        bmin = _parse_vec3(_get(grid_box, "min", "Min", default=[0.0, 0.0, 0.0]))
        bmax = _parse_vec3(_get(grid_box, "max", "Max", default=[10.0, 10.0, 10.0]))
    elif isinstance(grid_box, (list, tuple)) and len(grid_box) == 6:
        bmin = np.array([float(grid_box[0]), float(grid_box[1]), float(grid_box[2])], dtype=np.float64)
        bmax = np.array([float(grid_box[3]), float(grid_box[4]), float(grid_box[5])], dtype=np.float64)
    elif isinstance(grid_box, (list, tuple)) and len(grid_box) == 3:
        bmin = np.zeros(3, dtype=np.float64)
        bmax = np.array([float(grid_box[0]), float(grid_box[1]), float(grid_box[2])], dtype=np.float64)
    else:
        raise ValueError(f"Unsupported gridBoxMm format: {grid_box!r}")

    extents = bmax - bmin
    if np.any(extents <= 0.0):
        raise ValueError(f"gridBoxMm must have positive extents, got min={bmin}, max={bmax}")
    center = 0.5 * (bmin + bmax)
    mesh = trimesh.creation.box(extents=extents)
    mesh.apply_translation(center)
    mesh.vertices = np.asarray(mesh.vertices, dtype=np.float64) @ R.T
    return mesh


def voxelize_mesh_on_grid(
    mesh: "trimesh.Trimesh",
    origin: "np.ndarray",
    h: float,
    shape: Tuple[int, int, int],
) -> "np.ndarray":
    """Voxelize a mesh onto a shared Cartesian grid (nx, ny, nz) at voxel centers."""
    import numpy as np

    nx, ny, nz = shape
    mask = np.zeros(shape, dtype=bool)
    if len(mesh.faces) == 0:
        return mask

    bmin, bmax = mesh.bounds
    # Fast path for exact axis-aligned box meshes (6 quads = 12 triangles, 8 vertices)
    if len(mesh.vertices) == 8 and len(mesh.faces) == 12:
        corners = np.asarray(mesh.vertices, dtype=np.float64)
        is_aa_box = True
        for axis in range(3):
            vals = corners[:, axis]
            if not np.all(
                np.isclose(vals, bmin[axis], atol=1e-6) | np.isclose(vals, bmax[axis], atol=1e-6)
            ):
                is_aa_box = False
                break
        if is_aa_box:
            cx = origin[0] + (np.arange(nx) + 0.5) * h
            cy = origin[1] + (np.arange(ny) + 0.5) * h
            cz = origin[2] + (np.arange(nz) + 0.5) * h
            ix = (cx >= bmin[0] - 1e-7) & (cx <= bmax[0] + 1e-7)
            iy = (cy >= bmin[1] - 1e-7) & (cy <= bmax[1] + 1e-7)
            iz = (cz >= bmin[2] - 1e-7) & (cz <= bmax[2] + 1e-7)
            mask[np.ix_(ix, iy, iz)] = True
            return mask

    # Restrict query to grid indices overlapping the mesh AABB
    i0 = max(0, int(math.floor((bmin[0] - origin[0]) / h)))
    i1 = min(nx, int(math.ceil((bmax[0] - origin[0]) / h)))
    j0 = max(0, int(math.floor((bmin[1] - origin[1]) / h)))
    j1 = min(ny, int(math.ceil((bmax[1] - origin[1]) / h)))
    k0 = max(0, int(math.floor((bmin[2] - origin[2]) / h)))
    k1 = min(nz, int(math.ceil((bmax[2] - origin[2]) / h)))
    if i0 >= i1 or j0 >= j1 or k0 >= k1:
        return mask

    cx = origin[0] + (np.arange(i0, i1) + 0.5) * h
    cy = origin[1] + (np.arange(j0, j1) + 0.5) * h
    cz = origin[2] + (np.arange(k0, k1) + 0.5) * h
    gx, gy, gz = np.meshgrid(cx, cy, cz, indexing="ij")
    pts = np.column_stack([gx.ravel(), gy.ravel(), gz.ravel()])

    inside: Optional[np.ndarray] = None
    if mesh.is_watertight:
        try:
            chunk_size = 50000
            inside = np.zeros(len(pts), dtype=bool)
            for start in range(0, len(pts), chunk_size):
                end = min(start + chunk_size, len(pts))
                inside[start:end] = mesh.contains(pts[start:end])
        except Exception:
            inside = None

    if inside is None:
        # Fallback: trimesh voxelized().fill() mapped to nearest shared grid centers
        try:
            vg = mesh.voxelized(pitch=h).fill()
            pts_inside = vg.is_filled(pts)
            inside = np.asarray(pts_inside, dtype=bool)
        except Exception:
            # Final fallback: AABB containment
            inside = np.ones(len(pts), dtype=bool)

    mask[i0:i1, j0:j1, k0:k1] = inside.reshape((i1 - i0, j1 - j0, k1 - k0))
    return mask


# ---------------------------------------------------------------------------
# H8 Element Stiffness Matrix (2x2x2 Gauss Integration, Isotropic / Orthotropic)
# ---------------------------------------------------------------------------

def build_constitutive_matrix(
    youngs_modulus_mpa: float,
    poissons_ratio: float,
    fdm_z_stiffness_ratio: float = 1.0,
) -> "np.ndarray":
    """
    Build 6x6 elasticity matrix D in Voigt order [exx, eyy, ezz, gxy, gyz, gzx].
    When fdm_z_stiffness_ratio < 1.0, builds a thermodynamically stable
    transversely isotropic (orthotropic in Z) matrix with E_z = ratio * E_xy.
    """
    import numpy as np

    E = float(youngs_modulus_mpa)
    nu = float(poissons_ratio)
    r = float(fdm_z_stiffness_ratio)
    if r <= 0.0 or r > 1.0 + 1e-9:
        raise ValueError(f"fdmZStiffnessRatio must be in (0, 1], got {r}")
    r = min(r, 1.0)

    Ez = r * E
    # Compliance matrix S: S_02 = -nu_xz / E_x = -nu_zx / E_z.
    # Choose nu_xz = nu -> nu_zx = r * nu. SPD iff 1 - nu - 2 * r * nu^2 > 0.
    nu_xz = nu
    G_xy = E / (2.0 * (1.0 + nu))
    G_yz = r * G_xy
    G_zx = r * G_xy

    S = np.zeros((6, 6), dtype=np.float64)
    S[0, 0] = 1.0 / E
    S[1, 1] = 1.0 / E
    S[2, 2] = 1.0 / Ez
    S[0, 1] = S[1, 0] = -nu / E
    S[0, 2] = S[2, 0] = -nu_xz / E
    S[1, 2] = S[2, 1] = -nu_xz / E
    S[3, 3] = 1.0 / G_xy
    S[4, 4] = 1.0 / G_yz
    S[5, 5] = 1.0 / G_zx

    D = np.linalg.inv(S)
    D = 0.5 * (D + D.T)
    return D


def compute_h8_element_stiffness(
    h: float,
    youngs_modulus_mpa: float,
    poissons_ratio: float,
    fdm_z_stiffness_ratio: float = 1.0,
) -> "np.ndarray":
    """
    Exact 24x24 H8 hexahedral element stiffness matrix via 2x2x2 Gauss quadrature.
    Node ordering:
      0:(-1,-1,-1), 1:(+1,-1,-1), 2:(+1,+1,-1), 3:(-1,+1,-1),
      4:(-1,-1,+1), 5:(+1,-1,+1), 6:(+1,+1,+1), 7:(-1,+1,+1)
    """
    import numpy as np

    D = build_constitutive_matrix(youngs_modulus_mpa, poissons_ratio, fdm_z_stiffness_ratio)
    node_xi = np.array([-1, 1, 1, -1, -1, 1, 1, -1], dtype=np.float64)
    node_eta = np.array([-1, -1, 1, 1, -1, -1, 1, 1], dtype=np.float64)
    node_zeta = np.array([-1, -1, -1, -1, 1, 1, 1, 1], dtype=np.float64)

    gp = 1.0 / math.sqrt(3.0)
    gauss_pts = (-gp, gp)
    inv_j = 2.0 / h
    det_j = (h * 0.5) ** 3

    K0 = np.zeros((24, 24), dtype=np.float64)
    B = np.zeros((6, 24), dtype=np.float64)

    for xi in gauss_pts:
        for eta in gauss_pts:
            for zeta in gauss_pts:
                dN_dxi = 0.125 * node_xi * (1.0 + node_eta * eta) * (1.0 + node_zeta * zeta)
                dN_deta = 0.125 * node_eta * (1.0 + node_xi * xi) * (1.0 + node_zeta * zeta)
                dN_dzeta = 0.125 * node_zeta * (1.0 + node_xi * xi) * (1.0 + node_eta * eta)

                dN_dx = dN_dxi * inv_j
                dN_dy = dN_deta * inv_j
                dN_dz = dN_dzeta * inv_j

                B.fill(0.0)
                for a in range(8):
                    c = 3 * a
                    B[0, c] = dN_dx[a]
                    B[1, c + 1] = dN_dy[a]
                    B[2, c + 2] = dN_dz[a]
                    B[3, c] = dN_dy[a]
                    B[3, c + 1] = dN_dx[a]
                    B[4, c + 1] = dN_dz[a]
                    B[4, c + 2] = dN_dy[a]
                    B[5, c] = dN_dz[a]
                    B[5, c + 2] = dN_dx[a]

                K0 += (B.T @ D @ B) * det_j

    K0 = 0.5 * (K0 + K0.T)
    return K0


# ---------------------------------------------------------------------------
# Conical Density Filter Matrix H (sparse, row-normalized over active voxels)
# ---------------------------------------------------------------------------

def build_density_filter(
    active_mask: "np.ndarray",
    radius_voxels: float,
) -> "scipy.sparse.csr_matrix":
    """Build sparse row-normalized conical density filter H over active voxels."""
    import numpy as np
    from scipy import sparse

    nx, ny, nz = active_mask.shape
    active_flat = np.flatnonzero(active_mask)
    n_active = len(active_flat)

    if radius_voxels <= 1.0 + 1e-9 or n_active == 0:
        return sparse.eye(n_active, format="csr", dtype=np.float64)

    # Map 3D grid index -> active index (-1 if inactive)
    grid_to_active = np.full(active_mask.shape, -1, dtype=np.int32)
    grid_to_active.ravel()[active_flat] = np.arange(n_active, dtype=np.int32)

    r_int = int(math.ceil(radius_voxels)) - 1
    ai, aj, ak = np.unravel_index(active_flat, active_mask.shape)

    rows_list: List[np.ndarray] = []
    cols_list: List[np.ndarray] = []
    vals_list: List[np.ndarray] = []

    for di in range(-r_int, r_int + 1):
        for dj in range(-r_int, r_int + 1):
            for dk in range(-r_int, r_int + 1):
                dist = math.sqrt(di * di + dj * dj + dk * dk)
                w = radius_voxels - dist
                if w <= 0.0:
                    continue
                ni = ai + di
                nj = aj + dj
                nk = ak + dk
                in_bounds = (
                    (ni >= 0) & (ni < nx)
                    & (nj >= 0) & (nj < ny)
                    & (nk >= 0) & (nk < nz)
                )
                if not np.any(in_bounds):
                    continue
                src_idx = np.nonzero(in_bounds)[0]
                nbr_active = grid_to_active[ni[src_idx], nj[src_idx], nk[src_idx]]
                valid = nbr_active >= 0
                if not np.any(valid):
                    continue
                rows_list.append(src_idx[valid].astype(np.int32))
                cols_list.append(nbr_active[valid].astype(np.int32))
                vals_list.append(np.full(int(np.count_nonzero(valid)), w, dtype=np.float64))

    rows = np.concatenate(rows_list)
    cols = np.concatenate(cols_list)
    vals = np.concatenate(vals_list)
    H = sparse.coo_matrix((vals, (rows, cols)), shape=(n_active, n_active), dtype=np.float64).tocsr()
    row_sums = np.asarray(H.sum(axis=1)).ravel()
    inv_row_sums = np.where(row_sums > 0.0, 1.0 / row_sums, 1.0)
    H = sparse.diags(inv_row_sums) @ H
    return H.tocsr()


# ---------------------------------------------------------------------------
# Langelaar (2016) 3D AM Overhang Filter & Exact Vectorized Top-Down Adjoint
# ---------------------------------------------------------------------------

def get_overhang_footprint(max_overhang_deg: float) -> List[Tuple[int, int]]:
    """
    Compute 2D downward support footprint offsets (di, dj) on layer k-1.
    For 45 deg on cubic voxels -> exact 3x3 Moore neighborhood (9 offsets).
    """
    angle = max(0.0, min(85.0, float(max_overhang_deg)))
    r = int(round(math.tan(math.radians(angle))))
    offsets: List[Tuple[int, int]] = []
    for di in range(-r, r + 1):
        for dj in range(-r, r + 1):
            offsets.append((di, dj))
    return offsets


def _shift_2d(arr: "np.ndarray", di: int, dj: int) -> "np.ndarray":
    """Return out[i, j] = arr[i + di, j + dj] with zero padding outside bounds."""
    import numpy as np

    nx, ny = arr.shape
    out = np.zeros_like(arr)
    src_x0 = max(0, di)
    src_x1 = min(nx, nx + di)
    src_y0 = max(0, dj)
    src_y1 = min(ny, ny + dj)

    dst_x0 = max(0, -di)
    dst_x1 = dst_x0 + (src_x1 - src_x0)
    dst_y0 = max(0, -dj)
    dst_y1 = dst_y0 + (src_y1 - src_y0)

    if src_x1 > src_x0 and src_y1 > src_y0:
        out[dst_x0:dst_x1, dst_y0:dst_y1] = arr[src_x0:src_x1, src_y0:src_y1]
    return out


def _scatter_shift_2d(target: "np.ndarray", contrib: "np.ndarray", di: int, dj: int) -> None:
    """Exact transpose of _shift_2d: target[i + di, j + dj] += contrib[i, j]."""
    nx, ny = target.shape
    src_x0 = max(0, di)
    src_x1 = min(nx, nx + di)
    src_y0 = max(0, dj)
    src_y1 = min(ny, ny + dj)

    dst_x0 = max(0, -di)
    dst_x1 = dst_x0 + (src_x1 - src_x0)
    dst_y0 = max(0, -dj)
    dst_y1 = dst_y0 + (src_y1 - src_y0)

    if src_x1 > src_x0 and src_y1 > src_y0:
        target[src_x0:src_x1, src_y0:src_y1] += contrib[dst_x0:dst_x1, dst_y0:dst_y1]


class LangelaarOverhangFilter:
    """
    Exact 3D Langelaar (2016) AM overhang filter with vectorized top-down adjoint.

    Forward:
      k = 0:      xi[:, :, 0] = rho_tilde[:, :, 0]
      k = 1..nz-1:
        Xi = smax({xi[i+di, j+dj, k-1] for (di, dj) in S})
           = (sum_m s_m^P)^(1/Q),   with P = 40, Q = P + ln(Ns) / ln(xi_0)
        xi = smin(rho_tilde, Xi)
           = 0.5 * (a + b - sqrt((a - b)^2 + eps) + sqrt(eps)),  eps = 1e-4

    Edge-case protection:
      Voxels in `bypass_mask` (e.g. NonDesign voxels whose entire downward
      footprint lies inside FluidVoid/KeepOut) bypass `smin` so they remain
      connected and never produce singular stiffness matrices.
    """

    def __init__(
        self,
        shape: Tuple[int, int, int],
        active_mask: "np.ndarray",
        bypass_mask: Optional["np.ndarray"] = None,
        max_overhang_deg: float = 45.0,
        P: float = 40.0,
        xi_0: float = 0.5,
        eps: float = 1e-4,
    ) -> None:
        import numpy as np

        self.shape = shape
        self.active_mask = np.asarray(active_mask, dtype=bool)
        if bypass_mask is None:
            self.bypass_mask = np.zeros(shape, dtype=bool)
        else:
            self.bypass_mask = np.asarray(bypass_mask, dtype=bool) & self.active_mask

        self.offsets = get_overhang_footprint(max_overhang_deg)
        self.ns = len(self.offsets)
        self.P = float(P)
        self.xi_0 = float(xi_0)
        self.eps = float(eps)
        if self.ns > 1:
            self.Q = self.P + math.log(self.ns) / math.log(self.xi_0)
        else:
            self.Q = self.P

        # Cached arrays from the latest forward pass for exact adjoint
        self._last_rho_tilde: Optional[np.ndarray] = None
        self._last_xi: Optional[np.ndarray] = None
        self._last_Xi: Optional[np.ndarray] = None
        self._last_M: Optional[np.ndarray] = None
        self._last_S_norm: Optional[np.ndarray] = None

    def forward(self, rho_tilde: "np.ndarray") -> "np.ndarray":
        import numpy as np

        nx, ny, nz = self.shape
        rt = np.where(self.active_mask, np.asarray(rho_tilde, dtype=np.float64), 0.0)
        xi = np.zeros(self.shape, dtype=np.float64)
        Xi_all = np.zeros(self.shape, dtype=np.float64)
        M_all = np.zeros(self.shape, dtype=np.float64)
        S_norm_all = np.zeros(self.shape, dtype=np.float64)

        sqrt_eps = math.sqrt(self.eps)
        p_over_q = self.P / self.Q
        inv_q = 1.0 / self.Q

        # Layer k = 0 (build plate)
        xi[:, :, 0] = rt[:, :, 0]

        for k in range(1, nz):
            prev = xi[:, :, k - 1]
            # Gather shifted neighbors
            shifts = [_shift_2d(prev, di, dj) for di, dj in self.offsets]
            stack = np.stack(shifts, axis=0)  # (Ns, nx, ny)
            M = np.max(stack, axis=0)
            pos = M > 0.0
            Xi = np.zeros((nx, ny), dtype=np.float64)
            S_norm = np.zeros((nx, ny), dtype=np.float64)
            if np.any(pos):
                M_pos = M[pos]
                ratios = stack[:, pos] / M_pos[None, :]
                s_norm_pos = np.sum(ratios ** self.P, axis=0)
                S_norm[pos] = s_norm_pos
                Xi[pos] = (M_pos ** p_over_q) * (s_norm_pos ** inv_q)

            a = rt[:, :, k]
            diff = a - Xi
            xi_k = 0.5 * (a + Xi - np.sqrt(diff * diff + self.eps) + sqrt_eps)

            # Apply active and bypass masks
            bp = self.bypass_mask[:, :, k]
            act = self.active_mask[:, :, k]
            xi_k = np.where(bp, a, xi_k)
            xi_k = np.where(act, xi_k, 0.0)

            xi[:, :, k] = xi_k
            Xi_all[:, :, k] = Xi
            M_all[:, :, k] = M
            S_norm_all[:, :, k] = S_norm

        self._last_rho_tilde = rt
        self._last_xi = xi
        self._last_Xi = Xi_all
        self._last_M = M_all
        self._last_S_norm = S_norm_all
        return xi

    def adjoint(self, df_dxi: "np.ndarray") -> "np.ndarray":
        """Exact vectorized top-down adjoint returning df/d(rho_tilde)."""
        import numpy as np

        if self._last_xi is None or self._last_rho_tilde is None:
            raise RuntimeError("LangelaarOverhangFilter.forward() must be called before adjoint().")

        nx, ny, nz = self.shape
        adj_xi = np.where(self.active_mask, np.asarray(df_dxi, dtype=np.float64), 0.0).copy()
        df_drt = np.zeros(self.shape, dtype=np.float64)

        p_over_q = self.P / self.Q
        p_over_q_m1 = p_over_q - 1.0
        inv_q_m1 = 1.0 / self.Q - 1.0
        p_m1 = self.P - 1.0

        for k in range(nz - 1, 0, -1):
            g = adj_xi[:, :, k]
            act = self.active_mask[:, :, k]
            bp = self.bypass_mask[:, :, k]
            normal = act & (~bp)

            # Bypassed voxels: xi = rho_tilde directly
            if np.any(bp):
                df_drt[:, :, k] += np.where(bp, g, 0.0)

            # Normal active voxels: xi = smin(a, Xi)
            a = self._last_rho_tilde[:, :, k]
            Xi = self._last_Xi[:, :, k]
            diff = a - Xi
            denom = np.sqrt(diff * diff + self.eps)
            dsmin_da = 0.5 * (1.0 - diff / denom)
            dsmin_db = 0.5 * (1.0 + diff / denom)

            df_drt[:, :, k] += np.where(normal, g * dsmin_da, 0.0)
            g_Xi = np.where(normal, g * dsmin_db, 0.0)

            # Propagate g_Xi through smax to layer k - 1
            M = self._last_M[:, :, k]
            S_norm = self._last_S_norm[:, :, k]
            pos = (M > 0.0) & (g_Xi != 0.0)
            if not np.any(pos):
                continue

            base = np.zeros((nx, ny), dtype=np.float64)
            M_pos = M[pos]
            base[pos] = (
                g_Xi[pos]
                * p_over_q
                * (M_pos ** p_over_q_m1)
                * (S_norm[pos] ** inv_q_m1)
            )

            prev = self._last_xi[:, :, k - 1]
            target_layer = adj_xi[:, :, k - 1]
            for di, dj in self.offsets:
                s_m = _shift_2d(prev, di, dj)
                contrib = np.zeros((nx, ny), dtype=np.float64)
                contrib[pos] = base[pos] * ((s_m[pos] / M_pos) ** p_m1)
                _scatter_shift_2d(target_layer, contrib, di, dj)

        # Layer k = 0
        df_drt[:, :, 0] += np.where(self.active_mask[:, :, 0], adj_xi[:, :, 0], 0.0)
        return df_drt


def compute_footprint_has_active(
    active_mask: "np.ndarray",
    max_overhang_deg: float,
) -> "np.ndarray":
    """Boolean mask (nx, ny, nz): True if layer k=0 or >=1 active voxel exists in downward footprint."""
    import numpy as np

    nx, ny, nz = active_mask.shape
    has_sup = np.zeros(active_mask.shape, dtype=bool)
    has_sup[:, :, 0] = True
    offsets = get_overhang_footprint(max_overhang_deg)
    for k in range(1, nz):
        prev = active_mask[:, :, k - 1].astype(np.int8)
        sup_k = np.zeros((nx, ny), dtype=bool)
        for di, dj in offsets:
            sup_k |= _shift_2d(prev, di, dj) > 0
        has_sup[:, :, k] = sup_k
    return has_sup


def compute_overhang_violation_percent(
    xi: "np.ndarray",
    max_overhang_deg: float,
    threshold: float = 0.5,
) -> float:
    """
    Percentage of solid voxels (xi >= threshold) on layers k >= 1 that have
    NO solid neighbor (xi >= threshold) in the downward overhang cone on k - 1.
    """
    import numpy as np

    nx, ny, nz = xi.shape
    if nz <= 1:
        return 0.0
    solid = xi >= threshold
    total_upper = int(np.count_nonzero(solid[:, :, 1:]))
    if total_upper == 0:
        return 0.0

    offsets = get_overhang_footprint(max_overhang_deg)
    violations = 0
    for k in range(1, nz):
        cur = solid[:, :, k]
        if not np.any(cur):
            continue
        prev = solid[:, :, k - 1].astype(np.int8)
        supported = np.zeros((nx, ny), dtype=bool)
        for di, dj in offsets:
            supported |= _shift_2d(prev, di, dj) > 0
        violations += int(np.count_nonzero(cur & (~supported)))

    return 100.0 * violations / float(total_upper)


# ---------------------------------------------------------------------------
# Boundary Zone Matching & FEM Load/Constraint Assembly
# ---------------------------------------------------------------------------

def _load_zones(req: Dict[str, Any]) -> List[Dict[str, Any]]:
    zones: List[Dict[str, Any]] = []
    manifest_path = _get(req, "zonesManifestPath", "ZonesManifestPath")
    if manifest_path:
        raw = json.loads(Path(manifest_path).read_text(encoding="utf-8-sig"))
        if isinstance(raw, list):
            zones.extend(raw)
        elif isinstance(raw, dict):
            zlist = _get(raw, "boundaryZones", "BoundaryZones", "zones", "Zones", default=[])
            if isinstance(zlist, list):
                zones.extend(zlist)

    inline_zones = _get(req, "boundaryZones", "BoundaryZones")
    if isinstance(inline_zones, list):
        zones.extend(inline_zones)
    return zones


def _match_nodes_in_zone(
    zone: Dict[str, Any],
    node_coords_local: "np.ndarray",
    R: "np.ndarray",
    h: float,
) -> "np.ndarray":
    """Return boolean mask over active nodes matching the BoundaryZoneSpec."""
    import numpy as np

    shape = str(_get(zone, "shape", "Shape", default="Box")).strip().lower()
    origin_w = _parse_vec3(_get(zone, "origin", "Origin"))
    axis_w = _parse_vec3(_get(zone, "axis", "Axis"))
    sec_w = _parse_vec3(_get(zone, "secondaryAxis", "SecondaryAxis"))
    radius = float(_get(zone, "radiusMm", "RadiusMm", default=0.0))
    inner_radius = float(_get(zone, "innerRadiusMm", "InnerRadiusMm", default=0.0))
    length = float(_get(zone, "lengthMm", "LengthMm", default=0.0))
    size_mm = _parse_vec3(_get(zone, "sizeMm", "SizeMm"))
    patch_stl = _get(zone, "patchStlPath", "PatchStlPath")

    origin = R @ origin_w
    axis = R @ axis_w
    sec = R @ sec_w
    tol = 0.6 * h
    rel = node_coords_local - origin[None, :]

    if shape == "box":
        # Build local orthonormal frame for oriented box
        if np.linalg.norm(axis) > 1e-9:
            e1 = axis / np.linalg.norm(axis)
        else:
            e1 = R @ np.array([1.0, 0.0, 0.0], dtype=np.float64)

        if np.linalg.norm(sec) > 1e-9:
            e2 = sec - np.dot(sec, e1) * e1
            if np.linalg.norm(e2) > 1e-9:
                e2 = e2 / np.linalg.norm(e2)
            else:
                e2 = R @ np.array([0.0, 1.0, 0.0], dtype=np.float64)
        else:
            # Default world Y rotated into local frame (orthogonalized against e1)
            cand = R @ np.array([0.0, 1.0, 0.0], dtype=np.float64)
            cand = cand - np.dot(cand, e1) * e1
            if np.linalg.norm(cand) < 1e-6:
                cand = R @ np.array([0.0, 0.0, 1.0], dtype=np.float64)
                cand = cand - np.dot(cand, e1) * e1
            e2 = cand / np.linalg.norm(cand)
        e3 = np.cross(e1, e2)

        p1 = rel @ e1
        p2 = rel @ e2
        p3 = rel @ e3
        return (
            (np.abs(p1) <= 0.5 * size_mm[0] + tol)
            & (np.abs(p2) <= 0.5 * size_mm[1] + tol)
            & (np.abs(p3) <= 0.5 * size_mm[2] + tol)
        )

    if shape in ("cylinder", "ring"):
        ax_norm = float(np.linalg.norm(axis))
        if ax_norm < 1e-9:
            ax = R @ np.array([0.0, 0.0, 1.0], dtype=np.float64)
        else:
            ax = axis / ax_norm
        t = rel @ ax
        perp = rel - np.outer(t, ax)
        r = np.linalg.norm(perp, axis=1)
        in_len = (t >= -tol) & (t <= length + tol) if length > 0.0 else (np.abs(t) <= tol)
        if shape == "cylinder":
            return in_len & (r <= radius + tol)
        else:
            return in_len & (r >= max(0.0, inner_radius - tol)) & (r <= radius + tol)

    if shape == "halfspace":
        ax_norm = float(np.linalg.norm(axis))
        ax = axis / ax_norm if ax_norm > 1e-9 else (R @ np.array([0.0, 0.0, -1.0], dtype=np.float64))
        return (rel @ ax) <= tol

    if shape == "plane":
        ax_norm = float(np.linalg.norm(axis))
        ax = axis / ax_norm if ax_norm > 1e-9 else (R @ np.array([0.0, 0.0, 1.0], dtype=np.float64))
        return np.abs(rel @ ax) <= tol

    if shape == "patchstl" and patch_stl:
        mesh = _load_mesh_local(str(patch_stl), R)
        bmin, bmax = mesh.bounds
        cand_mask = (
            (node_coords_local[:, 0] >= bmin[0] - h)
            & (node_coords_local[:, 0] <= bmax[0] + h)
            & (node_coords_local[:, 1] >= bmin[1] - h)
            & (node_coords_local[:, 1] <= bmax[1] + h)
            & (node_coords_local[:, 2] >= bmin[2] - h)
            & (node_coords_local[:, 2] <= bmax[2] + h)
        )
        out = np.zeros(len(node_coords_local), dtype=bool)
        if np.any(cand_mask):
            import trimesh

            _, dists, _ = trimesh.proximity.closest_point(mesh, node_coords_local[cand_mask])
            out[cand_mask] = dists <= h
        return out

    raise ValueError(f"Unsupported boundary zone shape: '{shape}'")


# ---------------------------------------------------------------------------
# Active-Element Compaction & Fast Pre-Indexed Sparse FEM Assembly
# ---------------------------------------------------------------------------

class CompactVoxelFEM:
    """Compacted active-element 3D H8 linear elasticity solver with BSR(3x3) PyAMG PCG."""

    def __init__(
        self,
        active_mask: "np.ndarray",
        origin: "np.ndarray",
        h: float,
        K0: "np.ndarray",
        fixed_dofs: "np.ndarray",
        f_global: "np.ndarray",
        node_coords: "np.ndarray",
        edof: "np.ndarray",
    ) -> None:
        import numpy as np
        from scipy import sparse

        self.n_elem = edof.shape[0]
        self.n_nodes = node_coords.shape[0]
        self.n_dof = 3 * self.n_nodes
        self.K0 = K0
        self.edof = edof
        self.f_global = f_global

        fixed_mask = np.zeros(self.n_dof, dtype=bool)
        if len(fixed_dofs) > 0:
            fixed_mask[fixed_dofs] = True
        self._fixed_mask = fixed_mask
        self.free_dofs = np.flatnonzero(~fixed_mask).astype(np.int32)
        self.n_free = len(self.free_dofs)
        if self.n_free == 0:
            raise ValueError("All DOFs are constrained; no free DOFs to solve.")

        self.f_free = f_global[self.free_dofs].copy()
        if float(np.linalg.norm(self.f_free)) < 1e-18:
            raise ValueError("Applied load vector on free DOFs is zero.")

        self._use_amg = self.n_free >= 6000

        rows = np.repeat(edof, 24, axis=1).ravel()
        cols = np.tile(edof, (1, 24)).ravel()
        elem_ids = np.repeat(np.arange(self.n_elem, dtype=np.int32), 576)
        k0_flat = K0.ravel()
        k0_idx = np.tile(np.arange(576, dtype=np.int32), self.n_elem)

        if not self._use_amg:
            # Small system (<6000 free DOFs): compact free-DOF CSR for exact spsolve
            free_map = np.full(self.n_dof, -1, dtype=np.int32)
            free_map[self.free_dofs] = np.arange(self.n_free, dtype=np.int32)
            r_free = free_map[rows]
            c_free = free_map[cols]
            keep = (r_free >= 0) & (c_free >= 0)
            r_kept = r_free[keep]
            c_kept = c_free[keep]
            self._elem_kept = elem_ids[keep]
            self._k0_kept = k0_flat[k0_idx[keep]]

            keys = r_kept.astype(np.int64) * np.int64(self.n_free) + c_kept.astype(np.int64)
            uniq_keys, self._inv_idx = np.unique(keys, return_inverse=True)
            uniq_r = (uniq_keys // np.int64(self.n_free)).astype(np.int32)
            uniq_c = (uniq_keys % np.int64(self.n_free)).astype(np.int32)

            self._nnz = len(uniq_keys)
            row_counts = np.bincount(uniq_r, minlength=self.n_free)
            indptr = np.zeros(self.n_free + 1, dtype=np.int32)
            np.cumsum(row_counts, out=indptr[1:])
            self._K_ff = sparse.csr_matrix(
                (np.zeros(self._nnz, dtype=np.float64), uniq_c, indptr),
                shape=(self.n_free, self.n_free),
            )
            self._B_full: Optional[np.ndarray] = None
            self._u_prev: Optional[np.ndarray] = None
        else:
            # Larger system (>=6000 free DOFs): full 3*n_nodes matrix with Dirichlet
            # diagonalization so PyAMG operates natively on 3x3 BSR nodal blocks!
            keep = (~fixed_mask[rows]) & (~fixed_mask[cols])
            r_kept = rows[keep]
            c_kept = cols[keep]
            self._elem_kept = elem_ids[keep]
            self._k0_kept = k0_flat[k0_idx[keep]]

            # Append fixed-DOF diagonal entries so K is SPD on all 3*n_nodes DOFs
            fixed_ids = np.flatnonzero(fixed_mask).astype(np.int32)
            all_r = np.concatenate([r_kept, fixed_ids])
            all_c = np.concatenate([c_kept, fixed_ids])
            n_kept = len(r_kept)

            keys = all_r.astype(np.int64) * np.int64(self.n_dof) + all_c.astype(np.int64)
            uniq_keys, inv_all = np.unique(keys, return_inverse=True)
            self._inv_idx = inv_all[:n_kept]
            self._fixed_diag_idx = inv_all[n_kept:]
            self._diag_scale = float(K0[0, 0])

            uniq_r = (uniq_keys // np.int64(self.n_dof)).astype(np.int32)
            uniq_c = (uniq_keys % np.int64(self.n_dof)).astype(np.int32)
            self._nnz = len(uniq_keys)
            row_counts = np.bincount(uniq_r, minlength=self.n_dof)
            indptr = np.zeros(self.n_dof + 1, dtype=np.int32)
            np.cumsum(row_counts, out=indptr[1:])

            self._K_full = sparse.csr_matrix(
                (np.zeros(self._nnz, dtype=np.float64), uniq_c, indptr),
                shape=(self.n_dof, self.n_dof),
            )
            self._f_full = f_global.copy()
            self._f_full[fixed_mask] = 0.0

            # 6 rigid-body near-nullspace modes B for 3D elasticity (zeroed on fixed DOFs)
            center = np.mean(node_coords, axis=0)
            rel = node_coords - center[None, :]
            scale = max(float(np.max(np.abs(rel))), h, 1.0)
            x = rel[:, 0] / scale
            y = rel[:, 1] / scale
            z = rel[:, 2] / scale
            B_full = np.zeros((self.n_dof, 6), dtype=np.float64)
            B_full[0::3, 0] = 1.0
            B_full[1::3, 1] = 1.0
            B_full[2::3, 2] = 1.0
            B_full[1::3, 3] = -z
            B_full[2::3, 3] = y
            B_full[0::3, 4] = z
            B_full[2::3, 4] = -x
            B_full[0::3, 5] = -y
            B_full[1::3, 5] = x
            B_full[fixed_mask, :] = 0.0
            self._B_full = B_full
            self._u_prev = None

    def solve(self, E_elem: "np.ndarray") -> Tuple["np.ndarray", "np.ndarray", float]:
        """Assemble K, solve K u = f, return (u_global, elem_strain_energy, compliance)."""
        import numpy as np
        from scipy.sparse.linalg import cg, spsolve

        vals = E_elem[self._elem_kept] * self._k0_kept

        if not self._use_amg:
            self._K_ff.data[:] = np.bincount(self._inv_idx, weights=vals, minlength=self._nnz)
            u_free = spsolve(self._K_ff, self.f_free)
            u_global = np.zeros(self.n_dof, dtype=np.float64)
            u_global[self.free_dofs] = u_free
        else:
            import pyamg

            data = np.bincount(self._inv_idx, weights=vals, minlength=self._nnz)
            data[self._fixed_diag_idx] = self._diag_scale
            self._K_full.data[:] = data
            K_bsr = self._K_full.tobsr(blocksize=(3, 3))

            try:
                ml = pyamg.smoothed_aggregation_solver(
                    K_bsr,
                    B=self._B_full,
                    symmetry="symmetric",
                )
                M = ml.aspreconditioner(cycle="V")
                u_global, info = cg(
                    K_bsr,
                    self._f_full,
                    x0=self._u_prev,
                    rtol=1e-5,
                    maxiter=250,
                    M=M,
                )
                if info != 0 or not np.all(np.isfinite(u_global)):
                    u_global = spsolve(self._K_full, self._f_full)
            except Exception:
                u_global = spsolve(self._K_full, self._f_full)

            u_global[self._fixed_mask] = 0.0
            self._u_prev = u_global.copy()

        ue = u_global[self.edof]  # (n_elem, 24)
        ce = np.einsum("ei,ij,ej->e", ue, self.K0, ue)
        compliance = float(np.dot(E_elem, ce))
        return u_global, ce, compliance


def build_compact_mesh(
    active_mask: "np.ndarray",
    origin: "np.ndarray",
    h: float,
) -> Tuple["np.ndarray", "np.ndarray", "np.ndarray"]:
    """
    Build compacted node coordinates and element DOF connectivity for active voxels.
    Returns (active_flat, node_coords, edof).
    """
    import numpy as np

    nx, ny, nz = active_mask.shape
    active_flat = np.flatnonzero(active_mask)
    ai, aj, ak = np.unravel_index(active_flat, (nx, ny, nz))

    nnx, nny, nnz = nx + 1, ny + 1, nz + 1
    offsets = (
        (0, 0, 0),
        (1, 0, 0),
        (1, 1, 0),
        (0, 1, 0),
        (0, 0, 1),
        (1, 0, 1),
        (1, 1, 1),
        (0, 1, 1),
    )

    # Compute global grid node IDs for each of the 8 corners of each active element
    elem_grid_nodes = np.empty((len(active_flat), 8), dtype=np.int64)
    for c_idx, (di, dj, dk) in enumerate(offsets):
        elem_grid_nodes[:, c_idx] = (
            (ai + di) * (nny * nnz) + (aj + dj) * nnz + (ak + dk)
        )

    uniq_nodes, inv = np.unique(elem_grid_nodes, return_inverse=True)
    elem_compact_nodes = inv.reshape((-1, 8)).astype(np.int32)

    ni = uniq_nodes // (nny * nnz)
    rem = uniq_nodes % (nny * nnz)
    nj = rem // nnz
    nk = rem % nnz
    node_coords = np.column_stack(
        [
            origin[0] + ni.astype(np.float64) * h,
            origin[1] + nj.astype(np.float64) * h,
            origin[2] + nk.astype(np.float64) * h,
        ]
    )

    edof = np.empty((len(active_flat), 24), dtype=np.int32)
    for c_idx in range(8):
        n_id = elem_compact_nodes[:, c_idx]
        edof[:, 3 * c_idx] = 3 * n_id
        edof[:, 3 * c_idx + 1] = 3 * n_id + 1
        edof[:, 3 * c_idx + 2] = 3 * n_id + 2

    return active_flat, node_coords, edof


# ---------------------------------------------------------------------------
# Export Utilities (Watertight STL, VTK XML .vti, NumPy .npz)
# ---------------------------------------------------------------------------

def export_isosurface_stl(
    xi: "np.ndarray",
    active_mask: "np.ndarray",
    pinned_solid_mask: "np.ndarray",
    origin_local: "np.ndarray",
    h: float,
    R: "np.ndarray",
    stl_path: Path,
    smooth_sigma: float = 0.4,
) -> None:
    """Export guaranteed-watertight marching-cubes STL rotated back to world coords."""
    import numpy as np
    from scipy.ndimage import gaussian_filter
    from skimage.measure import marching_cubes
    import trimesh

    field = np.clip(xi, 0.0, 1.0).astype(np.float64)
    if smooth_sigma > 0.0:
        smoothed = gaussian_filter(field, sigma=smooth_sigma)
        # Protect NonDesign (pinned solid) and inactive/FluidVoid regions
        field = np.where(active_mask, smoothed, 0.0)
        field = np.where(pinned_solid_mask, 1.0, field)

    # Ensure at least one voxel crosses level=0.5
    if float(np.max(field)) <= 0.5:
        field = np.where(active_mask, np.clip(xi, 0.0, 1.0), 0.0)

    # Zero-pad on all 6 sides so the isosurface is strictly closed/watertight
    padded = np.pad(field, pad_width=1, mode="constant", constant_values=0.0)
    verts, faces, _, _ = marching_cubes(padded, level=0.5, spacing=(h, h, h))

    # Index 1 in padded corresponds to center of voxel 0 -> origin + 0.5*h
    verts_local = origin_local[None, :] + verts - 0.5 * h
    # Rotate back to world coordinates: p_world = R.T @ p_local = p_local @ R
    verts_world = verts_local @ R

    mesh = trimesh.Trimesh(vertices=verts_world, faces=faces, process=True)
    if mesh.volume < 0.0:
        mesh.invert()
    stl_path.parent.mkdir(parents=True, exist_ok=True)
    mesh.export(str(stl_path), file_type="stl")


def export_density_vti(
    xi: "np.ndarray",
    origin_local: "np.ndarray",
    h: float,
    vti_path: Path,
) -> None:
    """Write VTK XML ImageData (.vti) with CellData density field (ParaView-ready)."""
    import numpy as np

    nx, ny, nz = xi.shape
    # VTK ImageData CellData uses Fortran order (x fastest, y, z slowest)
    flat = np.asarray(xi, dtype=np.float32).ravel(order="F")
    data_str = " ".join(f"{v:.5f}" for v in flat)

    xml = (
        '<?xml version="1.0"?>\n'
        '<VTKFile type="ImageData" version="0.1" byte_order="LittleEndian">\n'
        f'  <ImageData WholeExtent="0 {nx} 0 {ny} 0 {nz}" '
        f'Origin="{origin_local[0]:.6f} {origin_local[1]:.6f} {origin_local[2]:.6f}" '
        f'Spacing="{h:.6f} {h:.6f} {h:.6f}">\n'
        f'    <Piece Extent="0 {nx} 0 {ny} 0 {nz}">\n'
        '      <CellData Scalars="Density">\n'
        '        <DataArray type="Float32" Name="Density" format="ascii">\n'
        f"          {data_str}\n"
        "        </DataArray>\n"
        "      </CellData>\n"
        "    </Piece>\n"
        "  </ImageData>\n"
        "</VTKFile>\n"
    )
    vti_path.parent.mkdir(parents=True, exist_ok=True)
    vti_path.write_text(xml, encoding="utf-8")


# ---------------------------------------------------------------------------
# Main SIMP Optimization Driver
# ---------------------------------------------------------------------------

def solve_request(req: Dict[str, Any]) -> Dict[str, Any]:
    import numpy as np

    cfg = _get(req, "config", "Config", default={}) or {}
    fem_cfg = _get(req, "fem", "Fem", "FEM", default={}) or {}

    h = float(_get(cfg, "voxelSizeMm", "VoxelSizeMm", default=2.0))
    volfrac = float(_get(cfg, "targetVolumeFraction", "TargetVolumeFraction", default=0.35))
    penal = float(_get(cfg, "penaltyExponent", "PenaltyExponent", default=3.0))
    rmin = float(_get(cfg, "filterRadiusVoxels", "FilterRadiusVoxels", default=1.5))
    enable_overhang = bool(_get(cfg, "enableOverhangFilter", "EnableOverhangFilter", default=True))
    max_overhang_deg = float(_get(cfg, "maxOverhangDeg", "MaxOverhangDeg", default=45.0))
    build_dir = _parse_vec3(_get(cfg, "buildDirection", "BuildDirection"), default=(0.0, 0.0, 1.0))
    support_nondesign = bool(
        _get(cfg, "supportNonDesignOverhangs", "SupportNonDesignOverhangs", default=True)
    )
    fdm_z_ratio = float(_get(cfg, "fdmZStiffnessRatio", "FdmZStiffnessRatio", default=1.0))
    max_iter = int(_get(cfg, "maxIterations", "MaxIterations", default=60))
    conv_tol = float(_get(cfg, "convergenceTol", "ConvergenceTol", default=0.01))
    output_dir = Path(str(_get(cfg, "outputDir", "OutputDir", default=".")))
    output_dir.mkdir(parents=True, exist_ok=True)

    if h <= 0.0:
        raise ValueError(f"voxelSizeMm must be positive, got {h}")
    if not (0.0 < volfrac <= 1.0):
        raise ValueError(f"targetVolumeFraction must be in (0, 1], got {volfrac}")

    R = compute_build_rotation(build_dir)

    # 1. Load meshes in local build coordinates
    design_stl = _get(req, "designEnvelopeStl", "DesignEnvelopeStl")
    grid_box = _get(req, "gridBoxMm", "GridBoxMm")
    nondesign_stl = _get(req, "nonDesignStl", "NonDesignStl")
    fluid_void_stl = _get(req, "fluidVoidStl", "FluidVoidStl")
    keep_out_stl = _get(req, "keepOutStl", "KeepOutStl")

    if design_stl:
        design_mesh = _load_mesh_local(str(design_stl), R)
    elif grid_box is not None:
        design_mesh = _make_box_mesh_local(grid_box, R)
    else:
        raise ValueError("Either 'designEnvelopeStl' or 'gridBoxMm' must be provided.")

    nondesign_mesh = _load_mesh_local(str(nondesign_stl), R) if nondesign_stl else None
    fluid_void_mesh = _load_mesh_local(str(fluid_void_stl), R) if fluid_void_stl else None
    keep_out_mesh = _load_mesh_local(str(keep_out_stl), R) if keep_out_stl else None

    # Shared bounding box over DesignEnvelope U NonDesign
    bmin = design_mesh.bounds[0].copy()
    bmax = design_mesh.bounds[1].copy()
    if nondesign_mesh is not None and len(nondesign_mesh.faces) > 0:
        bmin = np.minimum(bmin, nondesign_mesh.bounds[0])
        bmax = np.maximum(bmax, nondesign_mesh.bounds[1])

    spans = bmax - bmin
    nx = max(1, int(math.ceil((spans[0] - 1e-9) / h)))
    ny = max(1, int(math.ceil((spans[1] - 1e-9) / h)))
    nz = max(1, int(math.ceil((spans[2] - 1e-9) / h)))
    shape = (nx, ny, nz)
    origin_local = bmin.copy()

    # 2. Voxelize domains on shared grid
    design_mask = voxelize_mesh_on_grid(design_mesh, origin_local, h, shape)
    nondesign_mask = (
        voxelize_mesh_on_grid(nondesign_mesh, origin_local, h, shape)
        if nondesign_mesh is not None
        else np.zeros(shape, dtype=bool)
    )
    void_mask = np.zeros(shape, dtype=bool)
    if fluid_void_mesh is not None:
        void_mask |= voxelize_mesh_on_grid(fluid_void_mesh, origin_local, h, shape)
    if keep_out_mesh is not None:
        void_mask |= voxelize_mesh_on_grid(keep_out_mesh, origin_local, h, shape)

    active_mask = (design_mask | nondesign_mask) & (~void_mask)
    pinned_solid_mask = nondesign_mask & (~void_mask)
    free_mask = active_mask & (~pinned_solid_mask)

    n_active = int(np.count_nonzero(active_mask))
    n_free_voxels = int(np.count_nonzero(free_mask))
    if n_active == 0:
        raise ValueError("No active voxels found after voxelization and void subtraction.")
    if n_free_voxels == 0:
        raise ValueError("No free design voxels available for optimization.")

    # 3. Compact active mesh & apply boundary conditions
    active_flat, node_coords, edof = build_compact_mesh(active_mask, origin_local, h)
    n_dof = 3 * node_coords.shape[0]

    zones = _load_zones(req)
    zone_map: Dict[str, Dict[str, Any]] = {}
    for z in zones:
        zname = str(_get(z, "name", "Name", default=""))
        if zname:
            zone_map[zname] = z

    fixed_dofs_list: List[np.ndarray] = []
    f_global = np.zeros(n_dof, dtype=np.float64)

    bcs = _get(fem_cfg, "boundaryConditions", "BoundaryConditions", default=[]) or []
    for bc in bcs:
        zname = str(_get(bc, "zone", "Zone", default=""))
        btype = str(_get(bc, "type", "Type", default="")).strip().lower()
        if zname not in zone_map:
            raise ValueError(f"Boundary condition references unknown zone '{zname}'.")
        zspec = zone_map[zname]
        matched = _match_nodes_in_zone(zspec, node_coords, R, h)
        node_ids = np.flatnonzero(matched)
        if len(node_ids) == 0:
            raise ValueError(f"Boundary zone '{zname}' matched 0 active mesh nodes.")

        if btype in ("fixed", "pinned"):
            fixed_dofs_list.append(3 * node_ids)
            fixed_dofs_list.append(3 * node_ids + 1)
            fixed_dofs_list.append(3 * node_ids + 2)
        elif btype == "sliding":
            normal_w = _parse_vec3(_get(bc, "slideNormal", "SlideNormal"), default=(0.0, 0.0, 1.0))
            normal_l = R @ normal_w
            axis_idx = int(np.argmax(np.abs(normal_l)))
            fixed_dofs_list.append(3 * node_ids + axis_idx)
        elif btype == "totalforce":
            force_w = _parse_vec3(_get(bc, "forceN", "ForceN"))
            force_l = R @ force_w
            f_per_node = force_l / float(len(node_ids))
            f_global[3 * node_ids] += f_per_node[0]
            f_global[3 * node_ids + 1] += f_per_node[1]
            f_global[3 * node_ids + 2] += f_per_node[2]
        elif btype == "pressure":
            p_mpa = float(_get(bc, "pressureMPa", "PressureMPa", default=0.0))
            axis_w = _parse_vec3(_get(zspec, "axis", "Axis"), default=(0.0, 0.0, 1.0))
            axis_l = R @ axis_w
            anorm = float(np.linalg.norm(axis_l))
            if anorm > 1e-9:
                axis_l = axis_l / anorm
            # Positive pressure acts opposite to outward normal (or along -axis)
            f_per_node = (-p_mpa * (h * h)) * axis_l
            f_global[3 * node_ids] += f_per_node[0]
            f_global[3 * node_ids + 1] += f_per_node[1]
            f_global[3 * node_ids + 2] += f_per_node[2]
        else:
            raise ValueError(f"Unsupported boundary condition type: '{btype}'")

    # Optional gravity body load (constant nodal approximation scaled by volfrac)
    gravity_w = _parse_vec3(_get(fem_cfg, "gravityMmS2", "GravityMmS2"))
    if float(np.linalg.norm(gravity_w)) > 1e-12:
        # Typical polymer/metal density ~ 1.2e-9 t/mm^3 (1200 kg/m^3) if not specified
        rho_mat = float(_get(fem_cfg, "densityTonMm3", "DensityTonMm3", default=1.2e-9))
        grav_l = R @ gravity_w
        f_elem_node = (rho_mat * (h ** 3) * volfrac / 8.0) * grav_l
        for c_idx in range(8):
            np.add.at(f_global, edof[:, 3 * c_idx], f_elem_node[0])
            np.add.at(f_global, edof[:, 3 * c_idx + 1], f_elem_node[1])
            np.add.at(f_global, edof[:, 3 * c_idx + 2], f_elem_node[2])

    fixed_dofs = (
        np.unique(np.concatenate(fixed_dofs_list)).astype(np.int32)
        if fixed_dofs_list
        else np.array([], dtype=np.int32)
    )

    # 4. Build H8 stiffness matrix & compact FEM solver
    E_mpa = float(_get(fem_cfg, "youngsModulusMPa", "YoungsModulusMPa", default=2000.0))
    nu = float(_get(fem_cfg, "poissonsRatio", "PoissonsRatio", default=0.3))
    K0 = compute_h8_element_stiffness(h, E_mpa, nu, fdm_z_ratio)
    fem_solver = CompactVoxelFEM(
        active_mask=active_mask,
        origin=origin_local,
        h=h,
        K0=K0,
        fixed_dofs=fixed_dofs,
        f_global=f_global,
        node_coords=node_coords,
        edof=edof,
    )

    # 5. Density filter H & Langelaar overhang filter
    H = build_density_filter(active_mask, rmin)
    H_T = H.T.tocsr()

    # Active-vector masks for free vs pinned-solid voxels
    free_in_active = free_mask.ravel()[active_flat]
    pinned_in_active = pinned_solid_mask.ravel()[active_flat]

    overhang_filter: Optional[LangelaarOverhangFilter] = None
    if enable_overhang:
        if support_nondesign:
            # NonDesign passes through Langelaar filter, EXCEPT NonDesign voxels whose
            # entire downward cone lies inside FluidVoid/KeepOut (prevents detached islands).
            has_sup = compute_footprint_has_active(active_mask, max_overhang_deg)
            bypass_mask = pinned_solid_mask & (~has_sup)
        else:
            # NonDesign is pinned directly to xi = 1 after filtering
            bypass_mask = pinned_solid_mask.copy()

        overhang_filter = LangelaarOverhangFilter(
            shape=shape,
            active_mask=active_mask,
            bypass_mask=bypass_mask,
            max_overhang_deg=max_overhang_deg,
        )

    # Helper: forward map rho_active -> (rho_tilde_grid, xi_grid)
    def forward_density(rho_act: np.ndarray) -> Tuple[np.ndarray, np.ndarray]:
        rt_act = H @ rho_act
        if np.any(pinned_in_active):
            rt_act = np.where(pinned_in_active, 1.0, rt_act)
        rt_grid = np.zeros(shape, dtype=np.float64)
        rt_grid.ravel()[active_flat] = rt_act

        if overhang_filter is not None:
            xi_grid = overhang_filter.forward(rt_grid)
            if not support_nondesign and np.any(pinned_solid_mask):
                xi_grid = np.where(pinned_solid_mask, 1.0, xi_grid)
        else:
            xi_grid = rt_grid.copy()
        return rt_grid, xi_grid

    # Helper: adjoint map df_dxi_grid -> df_drho_active
    def adjoint_density(df_dxi_grid: np.ndarray) -> np.ndarray:
        if overhang_filter is not None:
            if not support_nondesign and np.any(pinned_solid_mask):
                df_dxi_in = np.where(pinned_solid_mask, 0.0, df_dxi_grid)
            else:
                df_dxi_in = df_dxi_grid
            df_drt_grid = overhang_filter.adjoint(df_dxi_in)
        else:
            df_drt_grid = df_dxi_grid

        df_drt_act = df_drt_grid.ravel()[active_flat].copy()
        if np.any(pinned_in_active):
            df_drt_act[pinned_in_active] = 0.0
        return H_T @ df_drt_act

    # 6. Initialize design variables
    rho_act = np.where(pinned_in_active, 1.0, volfrac).astype(np.float64)
    E_min = 1e-6
    move = 0.2
    damp = 0.5
    rho_min = 1e-4

    converged = False
    final_compliance = 0.0
    iterations_done = 0
    rt_grid, xi_grid = forward_density(rho_act)

    # 7. SIMP + OC Optimization Loop
    for it in range(1, max_iter + 1):
        iterations_done = it
        xi_act = np.clip(xi_grid.ravel()[active_flat], 0.0, 1.0)
        E_elem = E_min + (xi_act ** penal) * (1.0 - E_min)

        _, ce, compliance = fem_solver.solve(E_elem)
        final_compliance = compliance

        # Compliance sensitivity w.r.t. xi
        dc_dxi_act = -penal * (xi_act ** (penal - 1.0)) * (1.0 - E_min) * ce
        dc_dxi_grid = np.zeros(shape, dtype=np.float64)
        dc_dxi_grid.ravel()[active_flat] = dc_dxi_act
        dc_drho_act = adjoint_density(dc_dxi_grid)

        # Volume sensitivity w.r.t. xi (strictly on FREE design voxels)
        dv_dxi_grid = np.zeros(shape, dtype=np.float64)
        dv_dxi_grid[free_mask] = 1.0 / float(n_free_voxels)
        dv_drho_act = adjoint_density(dv_dxi_grid)

        # Extract free-voxel arrays for OC update
        rho_free = rho_act[free_in_active]
        dc_free = np.minimum(dc_drho_act[free_in_active], -1e-15)
        dv_free = np.maximum(dv_drho_act[free_in_active], 1e-12)
        ratio_free = -dc_free / dv_free

        # OC bisection targeting exact physical volume fraction on free design voxels
        l1 = 0.0
        l2 = float(np.max(ratio_free)) * 1e4 + 1e-6
        rho_new_act = rho_act.copy()

        for _ in range(30):
            if (l2 - l1) / (l1 + l2 + 1e-30) < 1e-4:
                break
            lmid = 0.5 * (l1 + l2)
            cand = rho_free * ((ratio_free / max(lmid, 1e-30)) ** damp)
            cand = np.maximum(
                rho_min,
                np.maximum(rho_free - move, np.minimum(1.0, np.minimum(rho_free + move, cand))),
            )
            rho_new_act[free_in_active] = cand
            if np.any(pinned_in_active):
                rho_new_act[pinned_in_active] = 1.0

            _, xi_cand = forward_density(rho_new_act)
            vol_cur = float(np.mean(xi_cand[free_mask]))
            if vol_cur > volfrac:
                l1 = lmid
            else:
                l2 = lmid

        max_change = float(np.max(np.abs(rho_new_act[free_in_active] - rho_free)))
        rho_act = rho_new_act
        rt_grid, xi_grid = forward_density(rho_act)

        if it >= 5 and max_change <= conv_tol:
            converged = True
            # Evaluate final compliance on converged field
            xi_act = np.clip(xi_grid.ravel()[active_flat], 0.0, 1.0)
            E_elem = E_min + (xi_act ** penal) * (1.0 - E_min)
            _, _, final_compliance = fem_solver.solve(E_elem)
            break

    # 8. Metrics
    xi_free = np.clip(xi_grid[free_mask], 0.0, 1.0)
    final_volfrac = float(np.mean(xi_free))
    grayness_pct = float(100.0 * np.mean(4.0 * xi_free * (1.0 - xi_free)))
    overhang_viol_pct = compute_overhang_violation_percent(xi_grid, max_overhang_deg, threshold=0.5)

    # 9. Export STL, VTI, NPZ
    stl_path = output_dir / "simp_raw.stl"
    vti_path = output_dir / "density_field.vti"
    npz_path = output_dir / "density_field.npz"

    export_isosurface_stl(
        xi=xi_grid,
        active_mask=active_mask,
        pinned_solid_mask=pinned_solid_mask,
        origin_local=origin_local,
        h=h,
        R=R,
        stl_path=stl_path,
    )
    export_density_vti(xi_grid, origin_local, h, vti_path)

    rho_grid = np.zeros(shape, dtype=np.float64)
    rho_grid.ravel()[active_flat] = rho_act
    np.savez_compressed(
        str(npz_path),
        xi=xi_grid.astype(np.float32),
        rho=rho_grid.astype(np.float32),
        rho_tilde=rt_grid.astype(np.float32),
        active_mask=active_mask,
        free_mask=free_mask,
        pinned_solid_mask=pinned_solid_mask,
        origin_local=origin_local,
        voxel_size_mm=np.array([h], dtype=np.float64),
        build_rotation_matrix=R,
    )

    return {
        "ok": True,
        "error": None,
        "rawIsoSurfaceStlPath": str(stl_path),
        "densityFieldVtiPath": str(vti_path),
        "densityFieldNpzPath": str(npz_path),
        "metrics": {
            "TopoOpt_Iterations": int(iterations_done),
            "TopoOpt_FinalCompliance": float(final_compliance),
            "TopoOpt_VolumeFraction": float(final_volfrac),
            "TopoOpt_GraynessPercent": float(grayness_pct),
            "TopoOpt_OverhangViolationPercent": float(overhang_viol_pct),
            "TopoOpt_Converged": bool(converged),
            "TopoOpt_ActiveVoxels": int(n_active),
            "TopoOpt_FreeDesignVoxels": int(n_free_voxels),
        },
    }


def main() -> int:
    parser = argparse.ArgumentParser(
        description="FluidForge 3D Voxel-SIMP Topology Optimization Worker (Langelaar Overhang Filter)"
    )
    parser.add_argument("--check", action="store_true", help="Verify environment & package availability")
    parser.add_argument("--request", type=str, default=None, help="Path to request JSON file")
    parser.add_argument("--response", type=str, default=None, help="Path to response JSON file")
    args = parser.parse_args()

    if args.check:
        ok, versions, err = _check_environment()
        payload: Dict[str, Any] = {"ok": ok, "versions": versions}
        if err:
            payload["error"] = err
        print(json.dumps(payload, separators=(",", ":")))
        return 0 if ok else 1

    try:
        if args.request:
            req = json.loads(Path(args.request).read_text(encoding="utf-8-sig"))
        else:
            req = json.loads(sys.stdin.read())

        resp = solve_request(req)
        out_str = json.dumps(resp, indent=2)
        if args.response:
            out_path = Path(args.response)
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text(out_str, encoding="utf-8")
        else:
            print(out_str)
        return 0 if resp.get("ok") else 1
    except Exception as exc:
        err_resp = {
            "ok": False,
            "error": f"{type(exc).__name__}: {exc}\n{traceback.format_exc()}",
            "rawIsoSurfaceStlPath": None,
            "densityFieldVtiPath": None,
            "densityFieldNpzPath": None,
            "metrics": {},
        }
        out_str = json.dumps(err_resp, indent=2)
        if args.response:
            out_path = Path(args.response)
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text(out_str, encoding="utf-8")
        else:
            print(out_str)
        return 1


if __name__ == "__main__":
    sys.exit(main())
