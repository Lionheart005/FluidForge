#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
FluidForge Phase 5b.1 / 5.1 — Overhang-Free 3D Voxel-SIMP Topology Optimization Worker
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
import re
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


def _parity_inside_on_grid(
    triangles: "np.ndarray",
    cx: "np.ndarray",
    cy: "np.ndarray",
    cz: "np.ndarray",
    chunk_pairs: int = 4_000_000,
) -> "np.ndarray":
    """Inside test of a closed triangle surface at the grid points (cx x cy x cz), ray parity along +z.

    For every grid column (x_i, y_j) the vertical line is intersected with all triangles; a grid
    point is inside when an odd number of crossings lies below it (Jordan curve theorem). This is
    exact for watertight meshes and needs neither rtree nor embree. Columns are shifted by a tiny
    irrational fraction of the spacing for the crossing test only, so a line never runs exactly
    through a shared edge or vertex (which would count a crossing twice or not at all).
    """
    import numpy as np

    ni, nj, nk = len(cx), len(cy), len(cz)
    counts = np.zeros((ni, nj, nk + 1), dtype=np.int32)
    if ni == 0 or nj == 0 or nk == 0 or len(triangles) == 0:
        return np.zeros((ni, nj, nk), dtype=bool)

    hx = float(cx[1] - cx[0]) if ni > 1 else 1.0
    hy = float(cy[1] - cy[0]) if nj > 1 else 1.0
    x0 = float(cx[0]) + hx * 1e-6 * (math.sqrt(2.0) - 1.0)
    y0 = float(cy[0]) + hy * 1e-6 * (math.sqrt(3.0) - 1.0)

    tris = np.asarray(triangles, dtype=np.float64)
    a, b, c = tris[:, 0], tris[:, 1], tris[:, 2]
    area2 = (b[:, 0] - a[:, 0]) * (c[:, 1] - a[:, 1]) - (b[:, 1] - a[:, 1]) * (c[:, 0] - a[:, 0])
    keep = np.abs(area2) > 1e-14 * max(hx, hy) ** 2  # triangles parallel to z are never crossed
    a, b, c, area2 = a[keep], b[keep], c[keep], area2[keep]
    xmin = np.minimum(np.minimum(a[:, 0], b[:, 0]), c[:, 0])
    xmax = np.maximum(np.maximum(a[:, 0], b[:, 0]), c[:, 0])
    ymin = np.minimum(np.minimum(a[:, 1], b[:, 1]), c[:, 1])
    ymax = np.maximum(np.maximum(a[:, 1], b[:, 1]), c[:, 1])
    ilo = np.clip(np.ceil((xmin - x0) / hx).astype(np.int64), 0, ni)
    ihi = np.clip(np.floor((xmax - x0) / hx).astype(np.int64), -1, ni - 1)
    jlo = np.clip(np.ceil((ymin - y0) / hy).astype(np.int64), 0, nj)
    jhi = np.clip(np.floor((ymax - y0) / hy).astype(np.int64), -1, nj - 1)
    ncol_i = np.maximum(ihi - ilo + 1, 0)
    ncol_j = np.maximum(jhi - jlo + 1, 0)
    ncols = ncol_i * ncol_j
    tri_ids = np.nonzero(ncols > 0)[0]
    if len(tri_ids) == 0:
        return np.zeros((ni, nj, nk), dtype=bool)

    # Process triangles in chunks so the (triangle, column) pair arrays stay bounded.
    cum = np.cumsum(ncols[tri_ids])
    start = 0
    while start < len(tri_ids):
        base = cum[start - 1] if start > 0 else 0
        stop = int(np.searchsorted(cum, base + chunk_pairs, side="right"))
        stop = max(stop, start + 1)
        t = tri_ids[start:stop]
        n_per = ncols[t]
        tt = np.repeat(t, n_per)
        offs = np.arange(len(tt)) - np.repeat(np.cumsum(n_per) - n_per, n_per)
        ii = ilo[tt] + offs // ncol_j[tt]
        jj = jlo[tt] + offs % ncol_j[tt]
        px = x0 + ii * hx
        py = y0 + jj * hy
        ax_, ay_ = a[tt, 0], a[tt, 1]
        bx_, by_ = b[tt, 0], b[tt, 1]
        cx_, cy_ = c[tt, 0], c[tt, 1]
        w0 = ((bx_ - px) * (cy_ - py) - (by_ - py) * (cx_ - px)) / area2[tt]
        w1 = ((cx_ - px) * (ay_ - py) - (cy_ - py) * (ax_ - px)) / area2[tt]
        w2 = 1.0 - w0 - w1
        hit = (w0 >= 0.0) & (w1 >= 0.0) & (w2 >= 0.0)
        if np.any(hit):
            z = w0[hit] * a[tt[hit], 2] + w1[hit] * b[tt[hit], 2] + w2[hit] * c[tt[hit], 2]
            k = np.searchsorted(cz, z, side="right")  # first grid point above the crossing
            np.add.at(counts, (ii[hit], jj[hit], k), 1)
        start = stop

    crossings_below = np.cumsum(counts, axis=2)[:, :, :nk]
    return (crossings_below % 2) == 1


def voxelize_mesh_on_grid(
    mesh: "trimesh.Trimesh",
    origin: "np.ndarray",
    h: float,
    shape: Tuple[int, int, int],
    label: str = "mesh",
    paths: Optional[Dict[str, str]] = None,
) -> "np.ndarray":
    """
    Voxelize a mesh onto a shared Cartesian grid (nx, ny, nz) at voxel centers. The path used
    (box / contains / fill) is recorded in ``paths[label]``. A mesh that is not watertight and whose
    fill fallback fails raises: the bounding box is never silently treated as inside.
    """
    import numpy as np

    def _record(path: str) -> None:
        if paths is not None:
            paths[label] = path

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
            _record("box")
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
    contains_error: Optional[str] = None
    if mesh.is_watertight:
        # Exact ray-parity inside test at the voxel centers (no rtree/embree dependency;
        # trimesh's mesh.contains needs rtree and would silently drop to the fill fallback).
        try:
            tris = np.asarray(mesh.vertices, dtype=np.float64)[np.asarray(mesh.faces, dtype=np.int64)]
            inside = _parity_inside_on_grid(tris, cx, cy, cz).ravel()
            _record("contains")
        except Exception as exc:  # pragma: no cover - defensive
            inside = None
            contains_error = f"{type(exc).__name__}: {exc}"

    if inside is None:
        # Fallback for non-watertight meshes: trimesh voxelized().fill() mapped to the shared grid centers
        try:
            vg = mesh.voxelized(pitch=h).fill()
            inside = np.asarray(vg.is_filled(pts), dtype=bool)
            _record("fill (mesh not watertight)" if contains_error is None else "fill (contains failed)")
        except Exception as exc:
            raise ValueError(
                f"Voxelization of '{label}' failed: the mesh is {'not ' if not mesh.is_watertight else ''}watertight "
                f"and the fill fallback raised {type(exc).__name__}: {exc}"
                + (f" (contains: {contains_error})" if contains_error else "")
                + ". Repair the STL; FluidForge never treats the bounding box as solid.") from exc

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

OVERHANG_STENCILS: Dict[str, List[Tuple[int, int]]] = {
    # Langelaar (2016), Additive Manufacturing 12:60-70, Eq. 1 / Fig. 1: "the element directly below the
    # considered element, and the 4 direct neighbors thereof" -> 45 deg along x/y, atan(1/sqrt2)=35.3 deg along
    # the diagonals (conservative).
    "cross5": [(0, 0), (1, 0), (-1, 0), (0, 1), (0, -1)],
    # 3x3 Moore neighbourhood: 45 deg along x/y but atan(sqrt2)=54.7 deg along the diagonals (NOT conservative).
    "moore9": [(di, dj) for di in (-1, 0, 1) for dj in (-1, 0, 1)],
}


def overhang_stencil_angles(stencil: str = "Cross5") -> Tuple[float, float]:
    """Effective maximum overhang angle from the build direction (axial, diagonal) of a stencil on cubic voxels."""
    key = str(stencil).strip().lower()
    if key == "cross5":
        return 45.0, math.degrees(math.atan(1.0 / math.sqrt(2.0)))
    if key == "moore9":
        return 45.0, math.degrees(math.atan(math.sqrt(2.0)))
    raise ValueError(f"Unknown OverhangStencil '{stencil}'. Use 'Cross5' (Langelaar 2016, conservative) or 'Moore9'.")


def get_overhang_footprint(max_overhang_deg: float = 45.0, stencil: str = "Cross5") -> List[Tuple[int, int]]:
    """
    2D downward support footprint offsets (di, dj) on layer k-1 for cubic voxels.
    Only 45 deg is exact on cubic voxels (one voxel step per layer). Other angles would be silently quantized
    (every angle between 26.6 and 56.3 deg maps to the same stencil), so they are rejected.
    """
    angle = float(max_overhang_deg)
    if abs(angle - 45.0) > 0.5:
        raise ValueError(
            f"MaxOverhangDeg = {angle:g} cannot be represented exactly on cubic voxels (only 45 deg is exact; "
            "anisotropic voxels h_z = h_xy / tan(theta) are not implemented yet). Use 45.")
    key = str(stencil).strip().lower()
    if key not in OVERHANG_STENCILS:
        raise ValueError(f"Unknown OverhangStencil '{stencil}'. Use 'Cross5' (Langelaar 2016, conservative) or 'Moore9'.")
    return list(OVERHANG_STENCILS[key])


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
        stencil: str = "Cross5",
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

        self.offsets = get_overhang_footprint(max_overhang_deg, stencil)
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
    stencil: str = "Cross5",
) -> "np.ndarray":
    """Boolean mask (nx, ny, nz): True if layer k=0 or >=1 active voxel exists in downward footprint."""
    import numpy as np

    nx, ny, nz = active_mask.shape
    has_sup = np.zeros(active_mask.shape, dtype=bool)
    has_sup[:, :, 0] = True
    offsets = get_overhang_footprint(max_overhang_deg, stencil)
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
    stencil: str = "Cross5",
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

    offsets = get_overhang_footprint(max_overhang_deg, stencil)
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


def _point_triangle_distance(
    p: "np.ndarray", a: "np.ndarray", b: "np.ndarray", c: "np.ndarray"
) -> "np.ndarray":
    """Exact Euclidean distance from points p[i] to triangles (a[i], b[i], c[i]), row-wise.

    Vectorized closest-point-on-triangle by Voronoi regions (Ericson, Real-Time Collision
    Detection, 2005, Sec. 5.1.5). Degenerate triangles fall back to their vertices/edges.
    """
    import numpy as np

    ab = b - a
    ac = c - a
    ap = p - a
    d1 = np.einsum("ij,ij->i", ab, ap)
    d2 = np.einsum("ij,ij->i", ac, ap)
    bp = p - b
    d3 = np.einsum("ij,ij->i", ab, bp)
    d4 = np.einsum("ij,ij->i", ac, bp)
    cp = p - c
    d5 = np.einsum("ij,ij->i", ab, cp)
    d6 = np.einsum("ij,ij->i", ac, cp)
    va = d3 * d6 - d5 * d4
    vb = d5 * d2 - d1 * d6
    vc = d1 * d4 - d3 * d2

    def _safe_div(num: "np.ndarray", den: "np.ndarray") -> "np.ndarray":
        out = np.zeros_like(num)
        ok = np.abs(den) > 1e-300
        out[ok] = num[ok] / den[ok]
        return np.clip(out, 0.0, 1.0)

    closest = np.empty_like(p)
    done = np.zeros(len(p), dtype=bool)

    m = (d1 <= 0.0) & (d2 <= 0.0)  # vertex A
    closest[m] = a[m]
    done |= m
    m = ~done & (d3 >= 0.0) & (d4 <= d3)  # vertex B
    closest[m] = b[m]
    done |= m
    m = ~done & (vc <= 0.0) & (d1 >= 0.0) & (d3 <= 0.0)  # edge AB
    t = _safe_div(d1, d1 - d3)
    closest[m] = a[m] + t[m, None] * ab[m]
    done |= m
    m = ~done & (d6 >= 0.0) & (d5 <= d6)  # vertex C
    closest[m] = c[m]
    done |= m
    m = ~done & (vb <= 0.0) & (d2 >= 0.0) & (d6 <= 0.0)  # edge AC
    t = _safe_div(d2, d2 - d6)
    closest[m] = a[m] + t[m, None] * ac[m]
    done |= m
    m = ~done & (va <= 0.0) & ((d4 - d3) >= 0.0) & ((d5 - d6) >= 0.0)  # edge BC
    t = _safe_div(d4 - d3, (d4 - d3) + (d5 - d6))
    closest[m] = b[m] + t[m, None] * (c[m] - b[m])
    done |= m
    m = ~done  # face interior
    if np.any(m):
        denom = va[m] + vb[m] + vc[m]
        good = np.abs(denom) > 1e-300
        v = np.where(good, vb[m] / np.where(good, denom, 1.0), 0.0)
        w = np.where(good, vc[m] / np.where(good, denom, 1.0), 0.0)
        closest[m] = a[m] + v[:, None] * ab[m] + w[:, None] * ac[m]
    return np.linalg.norm(p - closest, axis=1)


def _points_to_mesh_distance(
    triangles: "np.ndarray", points: "np.ndarray", max_dist: float, chunk_pairs: int = 2_000_000
) -> "np.ndarray":
    """Unsigned distance from each point to a triangle soup (T x 3 x 3), exact up to max_dist.

    Points farther than max_dist from every triangle get +inf. Candidate pairs come from a
    k-d tree over the points queried per triangle with radius max_dist + (triangle bounding
    radius about its centroid), so no triangle within max_dist of a point is ever missed.
    """
    import numpy as np
    from scipy.spatial import cKDTree

    points = np.asarray(points, dtype=np.float64)
    result = np.full(len(points), np.inf, dtype=np.float64)
    if len(points) == 0 or len(triangles) == 0:
        return result

    tris = np.asarray(triangles, dtype=np.float64)
    centroids = tris.mean(axis=1)
    r_tri = np.max(np.linalg.norm(tris - centroids[:, None, :], axis=2), axis=1)
    tree = cKDTree(points)
    neighbours = tree.query_ball_point(centroids, r=r_tri + float(max_dist))

    tri_idx_parts: List[Any] = []
    pt_idx_parts: List[Any] = []
    pending = 0

    def _flush() -> None:
        if not tri_idx_parts:
            return
        ti = np.concatenate(tri_idx_parts)
        pi = np.concatenate(pt_idx_parts)
        d = _point_triangle_distance(points[pi], tris[ti, 0], tris[ti, 1], tris[ti, 2])
        np.minimum.at(result, pi, d)
        tri_idx_parts.clear()
        pt_idx_parts.clear()

    for t, idx in enumerate(neighbours):
        if not idx:
            continue
        arr = np.asarray(idx, dtype=np.int64)
        tri_idx_parts.append(np.full(len(arr), t, dtype=np.int64))
        pt_idx_parts.append(arr)
        pending += len(arr)
        if pending >= chunk_pairs:
            _flush()
            pending = 0
    _flush()
    return result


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
            # Exact point-to-surface distance without trimesh.proximity (that needs the optional
            # 'rtree' package, which the worker environment does not ship).
            dists = _points_to_mesh_distance(
                np.asarray(mesh.vertices, dtype=np.float64)[np.asarray(mesh.faces, dtype=np.int64)],
                node_coords_local[cand_mask],
                max_dist=h,
            )
            out[cand_mask] = dists <= h
        return out

    raise ValueError(f"Unsupported boundary zone shape: '{shape}'")


# ---------------------------------------------------------------------------
# Active-Element Compaction & Fast Pre-Indexed Sparse FEM Assembly
# ---------------------------------------------------------------------------

class CompactVoxelFEM:
    """
    Compacted active-element 3D H8 linear elasticity solver with BSR(3x3) PyAMG PCG.

    ``f_global`` is one load vector (n_dof,) or one row per load case (n_cases, n_dof). All load cases share the
    supports and hence the stiffness matrix: it is assembled and factorized (or its AMG hierarchy is built) once per
    solve, see ``solve_cases``.
    """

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

        fixed_mask = np.zeros(self.n_dof, dtype=bool)
        if len(fixed_dofs) > 0:
            fixed_mask[fixed_dofs] = True
        self._fixed_mask = fixed_mask
        self.free_dofs = np.flatnonzero(~fixed_mask).astype(np.int32)
        self.n_free = len(self.free_dofs)
        if self.n_free == 0:
            raise ValueError("All DOFs are constrained; no free DOFs to solve.")

        self._loads = np.atleast_2d(f_global)
        for k, f_case in enumerate(self._loads):
            if float(np.linalg.norm(f_case[self.free_dofs])) < 1e-18:
                where = f" (load case {k + 1} of {len(self._loads)})" if len(self._loads) > 1 else ""
                raise ValueError(f"Applied load vector on free DOFs is zero{where}.")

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

    def set_load(self, f_global: "np.ndarray") -> None:
        """Replace the load vector(s) (design-dependent self-weight changes them every iteration)."""
        import numpy as np

        loads = np.atleast_2d(f_global)
        if loads.shape != self._loads.shape:
            raise ValueError(f"set_load expects {self._loads.shape[0]} load case(s), got {loads.shape[0]}.")
        self._loads = loads

    def reactions(self, E_elem: "np.ndarray", u_global: "np.ndarray", case: int = 0) -> "np.ndarray":
        """Support reaction vector r = K u - f of a load case on all DOFs (non-zero only on fixed DOFs up to solver tolerance)."""
        import numpy as np

        ue = u_global[self.edof]
        fe = (ue @ self.K0.T) * E_elem[:, None]
        internal = np.zeros(self.n_dof, dtype=np.float64)
        np.add.at(internal, self.edof.ravel(), fe.ravel())
        return internal - self._loads[case]

    def solve(self, E_elem: "np.ndarray") -> Tuple["np.ndarray", "np.ndarray", float]:
        """Single load case: assemble K, solve K u = f, return (u_global, elem_strain_energy, compliance)."""
        if len(self._loads) != 1:
            raise ValueError(f"solve() handles one load case, {len(self._loads)} are set; use solve_cases().")
        u, ce, compliance = self.solve_cases(E_elem)
        return u[0], ce[0], float(compliance[0])

    def solve_cases(self, E_elem: "np.ndarray") -> Tuple["np.ndarray", "np.ndarray", "np.ndarray"]:
        """
        Assemble and factorize K (or build its AMG preconditioner) once and solve K u_k = f_k for all load cases.
        Returns (u (n_cases, n_dof), u_e^T k0 u_e per element (n_cases, n_elem), compliance f_k^T u_k (n_cases,)).
        """
        import numpy as np

        vals = E_elem[self._elem_kept] * self._k0_kept

        if not self._use_amg:
            self._K_ff.data[:] = np.bincount(self._inv_idx, weights=vals, minlength=self._nnz)
            u = np.zeros_like(self._loads)
            u[:, self.free_dofs] = self._solve_direct(self._K_ff, self._loads[:, self.free_dofs])
        else:
            data = np.bincount(self._inv_idx, weights=vals, minlength=self._nnz)
            data[self._fixed_diag_idx] = self._diag_scale
            self._K_full.data[:] = data
            rhs = self._loads.copy()
            rhs[:, self._fixed_mask] = 0.0
            u = self._solve_amg(rhs)
            if u is None:
                u = self._solve_direct(self._K_full, rhs)
            u[:, self._fixed_mask] = 0.0
            self._u_prev = u.copy()

        ce = np.empty((len(u), self.n_elem), dtype=np.float64)
        for k, u_case in enumerate(u):
            ue = u_case[self.edof]  # (n_elem, 24)
            ce[k] = np.einsum("ei,ij,ej->e", ue, self.K0, ue)
        return u, ce, np.array([np.dot(E_elem, c) for c in ce])

    @staticmethod
    def _solve_direct(K: "scipy.sparse.csr_matrix", rhs: "np.ndarray") -> "np.ndarray":
        """Sparse LU: one factorization for all right-hand sides (rows of rhs)."""
        import numpy as np
        from scipy.sparse.linalg import spsolve

        return np.asarray(spsolve(K, rhs.T)).reshape(rhs.shape[1], len(rhs)).T

    def _solve_amg(self, rhs: "np.ndarray") -> Optional["np.ndarray"]:
        """PCG with one AMG preconditioner for all right-hand sides; None when a load case does not converge."""
        import numpy as np
        import pyamg
        from scipy.sparse.linalg import cg

        try:
            K_bsr = self._K_full.tobsr(blocksize=(3, 3))
            ml = pyamg.smoothed_aggregation_solver(K_bsr, B=self._B_full, symmetry="symmetric")
            M = ml.aspreconditioner(cycle="V")
            u = np.empty_like(rhs)
            for k, b in enumerate(rhs):
                x0 = None if self._u_prev is None else self._u_prev[k]
                u[k], info = cg(K_bsr, b, x0=x0, rtol=1e-5, maxiter=250, M=M)
                if info != 0 or not np.all(np.isfinite(u[k])):
                    return None
            return u
        except Exception:
            return None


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


def compute_boundary_faces(
    active_mask: "np.ndarray",
    origin: "np.ndarray",
    h: float,
) -> Tuple["np.ndarray", "np.ndarray", "np.ndarray"]:
    """
    Boundary faces of the active voxel domain (faces between an active voxel and an inactive voxel or the grid
    border). Returns (face_nodes (nf, 4) compact node ids consistent with build_compact_mesh, outward unit
    normals (nf, 3) in the local build frame, face centroids (nf, 3)). Every face has the area h^2.
    """
    import numpy as np

    nx, ny, nz = active_mask.shape
    nny, nnz = ny + 1, nz + 1
    # Same compact numbering as build_compact_mesh: sorted unique grid node ids of all active voxels
    active_flat = np.flatnonzero(active_mask)
    ai, aj, ak = np.unravel_index(active_flat, (nx, ny, nz))
    corner_ids = []
    for di in (0, 1):
        for dj in (0, 1):
            for dk in (0, 1):
                corner_ids.append((ai + di) * (nny * nnz) + (aj + dj) * nnz + (ak + dk))
    uniq_nodes = np.unique(np.concatenate(corner_ids))

    padded = np.pad(active_mask, 1, constant_values=False)
    faces_list, normals_list, cent_list = [], [], []
    for axis in range(3):
        b_ax, c_ax = [a for a in range(3) if a != axis]
        for sign in (-1, 1):
            sl = [slice(1, -1)] * 3
            sl[axis] = slice(1 + sign, padded.shape[axis] - 1 + sign)
            neighbour = padded[tuple(sl)]
            boundary = active_mask & (~neighbour)
            ii, jj, kk = np.nonzero(boundary)
            if len(ii) == 0:
                continue
            base = np.stack([ii, jj, kk], axis=1)
            base[:, axis] += 1 if sign > 0 else 0
            quad = []
            for db, dc in ((0, 0), (1, 0), (1, 1), (0, 1)):
                c = base.copy()
                c[:, b_ax] += db
                c[:, c_ax] += dc
                quad.append(c[:, 0] * (nny * nnz) + c[:, 1] * nnz + c[:, 2])
            grid_ids = np.stack(quad, axis=1)
            faces_list.append(np.searchsorted(uniq_nodes, grid_ids).astype(np.int64))
            n = np.zeros((len(ii), 3), dtype=np.float64)
            n[:, axis] = float(sign)
            normals_list.append(n)
            cent = np.stack([ii, jj, kk], axis=1).astype(np.float64) + 0.5
            cent[:, axis] += 0.5 * sign
            cent_list.append(origin[None, :] + cent * h)

    if not faces_list:
        return np.zeros((0, 4), dtype=np.int64), np.zeros((0, 3)), np.zeros((0, 3))
    return np.concatenate(faces_list), np.concatenate(normals_list), np.concatenate(cent_list)


def assemble_surface_loads(
    bcs: List[Dict[str, Any]],
    zone_map: Dict[str, Dict[str, Any]],
    node_coords: "np.ndarray",
    face_nodes: "np.ndarray",
    face_normals: "np.ndarray",
    R: "np.ndarray",
    h: float,
    warnings: List[str],
    face_wetted: Optional["np.ndarray"] = None,
) -> Tuple["np.ndarray", List["np.ndarray"]]:
    """
    Load vector and fixed DOFs with the same semantics as the CalculiX deck (Phase 5.1 WP4):
      - a boundary face belongs to a zone when all 4 corner nodes match the zone;
      - Pressure p: force p * h^2 on every zone face along -n_out (into the solid), 1/4 per corner node; when the
        zone touches the fluid void (``face_wetted``: the neighbour voxel is FluidVoid/KeepOut), only those wetted
        faces are loaded -- the fluid is only there, and on coarse grids a distance zone can also reach the outer
        face of a thin channel wall;
      - TotalForce F: area-weighted over the zone faces (uniform over matched boundary nodes if no complete face);
      - Fixed/Pinned: all matched nodes on the domain boundary; Sliding: the DOF along the normal, which must be
        aligned with a voxel axis in the build frame (oblique normals are rejected, not rounded).
    """
    import numpy as np

    n_dof = 3 * node_coords.shape[0]
    f = np.zeros(n_dof, dtype=np.float64)
    fixed: List[np.ndarray] = []
    on_boundary = np.zeros(node_coords.shape[0], dtype=bool)
    if len(face_nodes) > 0:
        on_boundary[np.unique(face_nodes)] = True

    for bc in bcs:
        zname = str(_get(bc, "zone", "Zone", default=""))
        btype = str(_get(bc, "type", "Type", default="")).strip().lower()
        if zname not in zone_map:
            raise ValueError(f"Boundary condition references unknown zone '{zname}'.")
        matched = _match_nodes_in_zone(zone_map[zname], node_coords, R, h)
        surf_nodes = np.flatnonzero(matched & on_boundary)
        face_in_zone = matched[face_nodes].all(axis=1) if len(face_nodes) > 0 else np.zeros(0, dtype=bool)
        zone_faces = face_nodes[face_in_zone]
        if len(surf_nodes) == 0:
            raise ValueError(f"Boundary zone '{zname}' matched 0 boundary nodes of the active voxel domain.")

        if btype in ("fixed", "pinned"):
            for d in range(3):
                fixed.append(3 * surf_nodes + d)
        elif btype == "sliding":
            normal_l = R @ _parse_vec3(_get(bc, "slideNormal", "SlideNormal"), default=(0.0, 0.0, 1.0))
            nn = float(np.linalg.norm(normal_l))
            if nn < 1e-12:
                raise ValueError(f"Sliding zone '{zname}' has a zero SlideNormal.")
            normal_l = normal_l / nn
            axis_idx = int(np.argmax(np.abs(normal_l)))
            off_axis = float(np.sqrt(max(0.0, 1.0 - normal_l[axis_idx] ** 2)))
            if off_axis > 1e-6:
                raise ValueError(
                    f"Sliding zone '{zname}': SlideNormal is not aligned with a voxel axis in the build frame "
                    f"(off-axis component {off_axis:.3g}). The voxel SIMP model cannot represent oblique sliding "
                    "supports; use Fixed/Pinned for the topology step or align the build direction.")
            fixed.append(3 * surf_nodes + axis_idx)
        elif btype == "totalforce":
            force_l = R @ _parse_vec3(_get(bc, "forceN", "ForceN"))
            if len(zone_faces) > 0:
                per_corner = force_l / (4.0 * len(zone_faces))
                for c in range(4):
                    for d in range(3):
                        np.add.at(f, 3 * zone_faces[:, c] + d, per_corner[d])
            else:
                warnings.append(
                    f"TotalForce zone '{zname}' matched no complete boundary face: the force is spread uniformly over "
                    f"{len(surf_nodes)} boundary nodes (same fallback as the CalculiX deck). Widen the zone.")
                per_node = force_l / float(len(surf_nodes))
                for d in range(3):
                    f[3 * surf_nodes + d] += per_node[d]
        elif btype == "pressure":
            p_mpa = float(_get(bc, "pressureMPa", "PressureMPa", default=0.0))
            if face_wetted is not None and np.any(face_in_zone & face_wetted):
                face_in_zone = face_in_zone & face_wetted
                zone_faces = face_nodes[face_in_zone]
            if len(zone_faces) == 0:
                raise ValueError(f"Pressure zone '{zname}' matched 0 boundary faces of the active voxel domain.")
            normals = face_normals[face_in_zone]
            per_corner = (-p_mpa * h * h / 4.0) * normals  # (nfz, 3), into the solid
            for c in range(4):
                for d in range(3):
                    np.add.at(f, 3 * zone_faces[:, c] + d, per_corner[:, d])
        else:
            raise ValueError(f"Unsupported boundary condition type: '{btype}'")

    return f, fixed


def simp_interpolation(
    xi: "np.ndarray", penal: float, e_min: float, linear_below: Optional[float]
) -> Tuple["np.ndarray", "np.ndarray"]:
    """
    Stiffness interpolation E(xi)/E0 and its derivative. With self-weight, the modified SIMP law of
    Bruyneel & Duysinx (2005) is used: linear below ``linear_below`` (C0 continuous), which removes the
    parasitic effect (load ~ xi, stiffness ~ xi^p -> unbounded displacement of void elements).
    """
    import numpy as np

    if linear_below is not None and linear_below > 0.0 and penal > 1.0:
        xt = float(linear_below)
        e = np.where(xi >= xt, xi ** penal, xi * xt ** (penal - 1.0))
        de = np.where(xi >= xt, penal * xi ** (penal - 1.0), xt ** (penal - 1.0))
    else:
        e = xi ** penal
        de = penal * xi ** (penal - 1.0)
    return e_min + e * (1.0 - e_min), de * (1.0 - e_min)


def parse_load_cases(fem_cfg: Dict[str, Any], warnings: List[str]) -> List[Dict[str, Any]]:
    """
    Load cases of the ``fem`` block: ``loadCases`` (also ``load_cases``; name, weight, boundaryConditions, gravityMmS2)
    or, without them, the single case given by ``boundaryConditions`` and ``gravityMmS2``.
    Returns dicts with name, safe_name (for metric keys), weight, bcs and gravity (world frame, mm/s^2).
    """
    import numpy as np

    def _loads(cfg: Dict[str, Any]) -> Dict[str, Any]:
        return {
            "bcs": _get(cfg, "boundaryConditions", "BoundaryConditions", "boundary_conditions", default=[]) or [],
            "gravity": _parse_vec3(_get(cfg, "gravityMmS2", "GravityMmS2", "gravity_mm_s2")),
        }

    raw_cases = _get(fem_cfg, "loadCases", "LoadCases", "load_cases", default=[]) or []
    if not raw_cases:
        return [{"name": "Default", "safe_name": "Default", "weight": 1.0, **_loads(fem_cfg)}]

    top_level = _loads(fem_cfg)
    if top_level["bcs"] or np.any(top_level["gravity"] != 0.0):
        warnings.append("LoadCases is set: the top-level BoundaryConditions and GravityMmS2 are ignored.")

    cases: List[Dict[str, Any]] = []
    seen: Dict[str, str] = {}
    for k, raw in enumerate(raw_cases):
        name = str(_get(raw, "name", "Name", default=f"LoadCase{k + 1}")).strip()
        safe_name = re.sub(r"[^A-Za-z0-9_]", "_", name)
        if not name or safe_name.lower() in seen:
            raise ValueError(
                f"LoadCases names must be non-empty and unique (got '{name}'), also case-insensitively and after "
                "replacing special characters by '_' (metric names).")
        seen[safe_name.lower()] = name
        weight = float(_get(raw, "weight", "Weight", default=1.0))
        if not math.isfinite(weight) or weight <= 0.0:
            raise ValueError(f"Load case '{name}': Weight must be finite and > 0, got {weight}.")
        cases.append({"name": name, "safe_name": safe_name, "weight": weight, **_loads(raw)})
    return cases


def gravity_loads(xi: "np.ndarray", edof: "np.ndarray", n_dof: int, grav_nodes: "np.ndarray") -> "np.ndarray":
    """
    Design-dependent self-weight of every load case, (n_cases, n_dof): f_e = rho * g_k * h^3 * xi_e, 1/8 per corner
    node (exact for H8 with a uniform field). ``grav_nodes`` (n_cases, 3) is the nodal force of one solid voxel.
    """
    import numpy as np

    f = np.zeros((len(grav_nodes), n_dof), dtype=np.float64)
    for f_case, g in zip(f, grav_nodes):
        if np.any(g != 0.0):
            for c_idx in range(8):
                for d in range(3):
                    np.add.at(f_case, edof[:, 3 * c_idx + d], xi * g[d])
    return f


def evaluate_weighted_compliance(
    fem_solver: CompactVoxelFEM,
    xi: "np.ndarray",
    penal: float,
    e_min: float,
    linear_below: Optional[float],
    f_surface: "np.ndarray",
    grav_nodes: "np.ndarray",
    weights: "np.ndarray",
) -> Dict[str, Any]:
    """
    Objective C(xi) = sum_k w_k c_k with c_k = f_k^T u_k, K(xi) u_k = f_k and f_k = f_surface_k + f_gravity_k(xi), and its
    exact derivative (self-adjoint problem, no additional solve):

        dC/dxi_e = sum_k w_k ( -dE/dxi_e * u_ke^T k0 u_ke + 2 u_k^T df_gravity_k/dxi_e )
    """
    import numpy as np

    E_elem, dE_elem = simp_interpolation(xi, penal, e_min, linear_below)
    if np.any(grav_nodes != 0.0):
        fem_solver.set_load(f_surface + gravity_loads(xi, fem_solver.edof, fem_solver.n_dof, grav_nodes))
    u, ce, c = fem_solver.solve_cases(E_elem)

    dC = np.zeros_like(E_elem)
    for k, w in enumerate(weights):
        dc = -dE_elem * ce[k]
        if np.any(grav_nodes[k] != 0.0):
            dc = dc + 2.0 * np.einsum("enk,k->e", u[k][fem_solver.edof].reshape(-1, 8, 3), grav_nodes[k])
        dC += w * dc
    return {"objective": float(np.dot(weights, c)), "compliances": c, "dC_dxi": dC, "u": u, "E": E_elem}


def heaviside_projection(x: "np.ndarray", beta: float, eta: float = 0.5) -> Tuple["np.ndarray", "np.ndarray"]:
    """tanh projection (Wang, Lazarov & Sigmund 2011) and its derivative; identity for beta <= 0."""
    import numpy as np

    if beta <= 0.0:
        return x, np.ones_like(x)
    den = math.tanh(beta * eta) + math.tanh(beta * (1.0 - eta))
    t = np.tanh(beta * (x - eta))
    return (math.tanh(beta * eta) + t) / den, beta * (1.0 - t * t) / den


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
    warnings: List[str] = []

    h = float(_get(cfg, "voxelSizeMm", "VoxelSizeMm", default=2.0))
    volfrac = float(_get(cfg, "targetVolumeFraction", "TargetVolumeFraction", default=0.35))
    penal = float(_get(cfg, "penaltyExponent", "PenaltyExponent", default=3.0))
    enable_overhang = bool(_get(cfg, "enableOverhangFilter", "EnableOverhangFilter", default=True))
    max_overhang_deg = float(_get(cfg, "maxOverhangDeg", "MaxOverhangDeg", default=45.0))
    stencil = str(_get(cfg, "overhangStencil", "OverhangStencil", default="Cross5"))
    build_dir = _parse_vec3(_get(cfg, "buildDirection", "BuildDirection"), default=(0.0, 0.0, 1.0))
    support_nondesign = bool(
        _get(cfg, "supportNonDesignOverhangs", "SupportNonDesignOverhangs", default=True)
    )
    fdm_z_ratio = float(_get(cfg, "fdmZStiffnessRatio", "FdmZStiffnessRatio", default=1.0))
    max_iter = int(_get(cfg, "maxIterations", "MaxIterations", default=60))
    conv_tol = float(_get(cfg, "convergenceTol", "ConvergenceTol", default=0.01))
    continuation = bool(_get(cfg, "penaltyContinuation", "PenaltyContinuation", default=True))
    cont_interval = max(1, int(_get(cfg, "continuationInterval", "ContinuationInterval", default=10)))
    projection = str(_get(cfg, "projection", "Projection", default="None")).strip().lower()
    beta_max = float(_get(cfg, "betaMax", "BetaMax", default=16.0))
    output_dir = Path(str(_get(cfg, "outputDir", "OutputDir", default=".")))
    output_dir.mkdir(parents=True, exist_ok=True)

    if h <= 0.0:
        raise ValueError(f"voxelSizeMm must be positive, got {h}")
    if not (0.0 < volfrac <= 1.0):
        raise ValueError(f"targetVolumeFraction must be in (0, 1], got {volfrac}")
    if projection not in ("none", "heaviside"):
        raise ValueError(f"Projection must be 'None' or 'Heaviside', got '{projection}'.")
    axial_deg, diagonal_deg = overhang_stencil_angles(stencil)
    get_overhang_footprint(max_overhang_deg, stencil)  # validates angle + stencil up front

    # Physical filter radius (mm); the voxel-based key is a deprecated alias
    r_mm = _get(cfg, "filterRadiusMm", "FilterRadiusMm")
    r_vox_legacy = _get(cfg, "filterRadiusVoxels", "FilterRadiusVoxels")
    if r_mm is None:
        if r_vox_legacy is not None:
            r_mm = float(r_vox_legacy) * h
            warnings.append(
                f"FilterRadiusVoxels is deprecated (design depends on the voxel size): using FilterRadiusMm = "
                f"{float(r_vox_legacy):g} x {h:g} mm = {r_mm:g} mm. Set FilterRadiusMm explicitly.")
        else:
            r_mm = 1.5 * h
            warnings.append(
                f"FilterRadiusMm not set: using 1.5 x VoxelSizeMm = {r_mm:g} mm. Set it explicitly "
                "(minimum member size ~ 2 x FilterRadiusMm) so the design does not depend on the voxel size.")
    r_mm = float(r_mm)
    if r_mm <= 0.0:
        raise ValueError(f"FilterRadiusMm must be positive, got {r_mm}")
    rmin = r_mm / h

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

    # 2. Voxelize domains on shared grid (path per domain is reported)
    vox_paths: Dict[str, str] = {}
    design_mask = voxelize_mesh_on_grid(design_mesh, origin_local, h, shape, "DesignEnvelope", vox_paths)
    nondesign_mask = (
        voxelize_mesh_on_grid(nondesign_mesh, origin_local, h, shape, "NonDesign", vox_paths)
        if nondesign_mesh is not None
        else np.zeros(shape, dtype=bool)
    )
    void_mask = np.zeros(shape, dtype=bool)
    if fluid_void_mesh is not None:
        void_mask |= voxelize_mesh_on_grid(fluid_void_mesh, origin_local, h, shape, "FluidVoid", vox_paths)
    if keep_out_mesh is not None:
        void_mask |= voxelize_mesh_on_grid(keep_out_mesh, origin_local, h, shape, "KeepOut", vox_paths)
    for name, path in vox_paths.items():
        if path.startswith("fill"):
            warnings.append(f"Voxelization of {name} used the approximate fill path ({path}).")

    active_mask = (design_mask | nondesign_mask) & (~void_mask)
    pinned_solid_mask = nondesign_mask & (~void_mask)
    free_mask = active_mask & (~pinned_solid_mask)

    n_active = int(np.count_nonzero(active_mask))
    n_free_voxels = int(np.count_nonzero(free_mask))
    if n_active == 0:
        raise ValueError("No active voxels found after voxelization and void subtraction.")
    if n_free_voxels == 0:
        raise ValueError("No free design voxels available for optimization.")

    # 3. Compact active mesh, boundary faces, and loads/supports with CalculiX semantics (WP4)
    active_flat, node_coords, edof = build_compact_mesh(active_mask, origin_local, h)
    n_dof = 3 * node_coords.shape[0]
    face_nodes, face_normals, face_centroids = compute_boundary_faces(active_mask, origin_local, h)
    # Wetted faces: the voxel on the other side of the face is FluidVoid/KeepOut (not the outside of the grid)
    nb = np.floor((face_centroids + 0.5 * h * face_normals - origin_local[None, :]) / h).astype(np.int64)
    inside_grid = np.all((nb >= 0) & (nb < np.array(shape)[None, :]), axis=1)
    face_wetted = np.zeros(len(face_nodes), dtype=bool)
    face_wetted[inside_grid] = void_mask[nb[inside_grid, 0], nb[inside_grid, 1], nb[inside_grid, 2]]

    zones = _load_zones(req)
    zone_map: Dict[str, Dict[str, Any]] = {}
    for z in zones:
        zname = str(_get(z, "name", "Name", default=""))
        if zname:
            zone_map[zname] = z

    load_cases = parse_load_cases(fem_cfg, warnings)
    weights = np.array([case["weight"] for case in load_cases], dtype=np.float64)
    f_surface = np.zeros((len(load_cases), n_dof), dtype=np.float64)
    fixed_dofs = np.array([], dtype=np.int32)
    for k, case in enumerate(load_cases):
        case_warnings: List[str] = []
        f_surface[k], fixed_list = assemble_surface_loads(
            case["bcs"], zone_map, node_coords, face_nodes, face_normals, R, h, case_warnings, face_wetted)
        for w in case_warnings:
            if w not in warnings:
                warnings.append(w)
        case_fixed = (
            np.unique(np.concatenate(fixed_list)).astype(np.int32) if fixed_list else np.array([], dtype=np.int32))
        if k == 0:
            fixed_dofs = case_fixed
        elif not np.array_equal(case_fixed, fixed_dofs):
            raise ValueError(
                f"Load case '{case['name']}' has other displacement supports than load case '{load_cases[0]['name']}' "
                f"({len(case_fixed)} vs. {len(fixed_dofs)} fixed DOFs, {len(np.setxor1d(case_fixed, fixed_dofs))} differ). "
                "Multi-load SIMP solves all load cases with one stiffness matrix and needs identical "
                "Fixed/Pinned/Sliding supports in every load case.")

    # Design-dependent self-weight: nodal force of one solid voxel per load case (see gravity_loads)
    gravity_w = np.array([case["gravity"] for case in load_cases])
    has_gravity = float(np.max(np.linalg.norm(gravity_w, axis=1))) > 1e-12
    rho_mat = float(_get(fem_cfg, "densityTonMm3", "DensityTonMm3", default=0.0))
    if has_gravity and rho_mat <= 0.0:
        raise ValueError("GravityMmS2 is set but the material density (DensityTonMm3) is missing or zero.")
    grav_nodes = np.array([(rho_mat * h ** 3 / 8.0) * (R @ g) for g in gravity_w])

    # 4. Build H8 stiffness matrix & compact FEM solver
    E_mpa = float(_get(fem_cfg, "youngsModulusMPa", "YoungsModulusMPa", default=2000.0))
    nu = float(_get(fem_cfg, "poissonsRatio", "PoissonsRatio", default=0.3))
    K0 = compute_h8_element_stiffness(h, E_mpa, nu, fdm_z_ratio)
    free_in_active = free_mask.ravel()[active_flat]
    pinned_in_active = pinned_solid_mask.ravel()[active_flat]
    xi0_act = np.where(pinned_in_active, 1.0, volfrac)
    fem_solver = CompactVoxelFEM(
        active_mask=active_mask,
        origin=origin_local,
        h=h,
        K0=K0,
        fixed_dofs=fixed_dofs,
        f_global=f_surface + gravity_loads(xi0_act, edof, n_dof, grav_nodes),
        node_coords=node_coords,
        edof=edof,
    )

    # 5. Density filter H, optional Heaviside projection & Langelaar overhang filter
    H = build_density_filter(active_mask, rmin)
    H_T = H.T.tocsr()

    overhang_filter: Optional[LangelaarOverhangFilter] = None
    if enable_overhang:
        if support_nondesign:
            # NonDesign passes through Langelaar filter, EXCEPT NonDesign voxels whose
            # entire downward footprint lies inside FluidVoid/KeepOut (prevents detached islands).
            has_sup = compute_footprint_has_active(active_mask, max_overhang_deg, stencil)
            bypass_mask = pinned_solid_mask & (~has_sup)
        else:
            bypass_mask = pinned_solid_mask.copy()

        overhang_filter = LangelaarOverhangFilter(
            shape=shape,
            active_mask=active_mask,
            bypass_mask=bypass_mask,
            max_overhang_deg=max_overhang_deg,
            stencil=stencil,
        )

    state = {"beta": 1.0 if projection == "heaviside" else 0.0, "dproj": None}

    def forward_density(rho_act: np.ndarray) -> Tuple[np.ndarray, np.ndarray]:
        rt_act = H @ rho_act
        rt_act, dproj = heaviside_projection(rt_act, state["beta"])
        state["dproj"] = dproj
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
        df_drt_act *= state["dproj"]
        return H_T @ df_drt_act

    # 6. Initialize design variables and continuation schedule
    rho_act = np.where(pinned_in_active, 1.0, volfrac).astype(np.float64)
    E_min = 1e-6
    move = 0.2
    damp = 0.5
    rho_min = 1e-4
    linear_below = 0.1 if has_gravity else None
    p_cur = 1.0 if continuation and penal > 1.0 else penal

    converged = False
    prev_compliance: Optional[float] = None
    iterations_done = 0
    rt_grid, xi_grid = forward_density(rho_act)

    def schedule_final() -> bool:
        return p_cur >= penal - 1e-12 and (projection != "heaviside" or state["beta"] >= beta_max - 1e-12)

    # 7. SIMP + OC loop (penalty continuation p: 1 -> penal, beta doubling for Heaviside)
    for it in range(1, max_iter + 1):
        iterations_done = it
        xi_act = np.clip(xi_grid.ravel()[active_flat], 0.0, 1.0)
        # Weighted compliance of all load cases and its sensitivity w.r.t. xi (one factorization)
        state_eq = evaluate_weighted_compliance(
            fem_solver, xi_act, p_cur, E_min, linear_below, f_surface, grav_nodes, weights)
        compliance = state_eq["objective"]
        dc_dxi_grid = np.zeros(shape, dtype=np.float64)
        dc_dxi_grid.ravel()[active_flat] = state_eq["dC_dxi"]
        dc_drho_act = adjoint_density(dc_dxi_grid)

        dv_dxi_grid = np.zeros(shape, dtype=np.float64)
        dv_dxi_grid[free_mask] = 1.0 / float(n_free_voxels)
        dv_drho_act = adjoint_density(dv_dxi_grid)

        rho_free = rho_act[free_in_active]
        # OC requires descent directions; positive self-weight sensitivities are clipped (documented approximation)
        dc_free = np.minimum(dc_drho_act[free_in_active], -1e-15)
        dv_free = np.maximum(dv_drho_act[free_in_active], 1e-12)
        ratio_free = -dc_free / dv_free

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
            if float(np.mean(xi_cand[free_mask])) > volfrac:
                l1 = lmid
            else:
                l2 = lmid

        max_change = float(np.max(np.abs(rho_new_act[free_in_active] - rho_free)))
        rel_dc = abs(compliance - prev_compliance) / max(abs(compliance), 1e-300) if prev_compliance is not None else 1.0
        prev_compliance = compliance
        rho_act = rho_new_act

        # Continuation: raise p (and beta) every cont_interval iterations or when the current stage has settled
        stage_settled = max_change <= conv_tol and rel_dc <= conv_tol
        if not schedule_final() and (it % cont_interval == 0 or stage_settled):
            if p_cur < penal:
                p_cur = min(penal, p_cur + 0.5)
            elif projection == "heaviside" and state["beta"] < beta_max:
                state["beta"] = min(beta_max, 2.0 * state["beta"])
            stage_settled = False
            prev_compliance = None
        rt_grid, xi_grid = forward_density(rho_act)

        if it >= 5 and schedule_final() and stage_settled:
            converged = True
            break

    # Final state evaluation on the last physical density field (final penalty)
    xi_act = np.clip(xi_grid.ravel()[active_flat], 0.0, 1.0)
    final = evaluate_weighted_compliance(
        fem_solver, xi_act, p_cur, E_min, linear_below, f_surface, grav_nodes, weights)
    compliance = final["objective"]
    load_case_compliances = {case["name"]: float(c) for case, c in zip(load_cases, final["compliances"])}

    # Force bookkeeping per load case (world frame). One load case: TopoOpt_*, several: TopoOpt_LC_<Name>_*
    force_metrics: Dict[str, Any] = {}
    equilibrium_error = 0.0
    f_total = f_surface + gravity_loads(xi_act, edof, n_dof, grav_nodes)
    for k, case in enumerate(load_cases):
        reaction = fem_solver.reactions(final["E"], final["u"][k], k)
        applied_l = np.array([f_total[k][d::3].sum() for d in range(3)])
        surface_l = np.array([f_surface[k][d::3].sum() for d in range(3)])
        reaction_l = np.array([reaction[fixed_dofs[fixed_dofs % 3 == d]].sum() for d in range(3)]) if len(fixed_dofs) else np.zeros(3)
        scale = max(float(np.abs(f_total[k]).sum()), 1e-300)
        equilibrium_error = max(equilibrium_error, float(np.linalg.norm(applied_l + reaction_l) / scale))

        prefix = "TopoOpt_"
        if len(load_cases) > 1:
            prefix = f"TopoOpt_LC_{case['safe_name']}_"
            force_metrics[prefix + "ComplianceNmm"] = float(final["compliances"][k])
        for label, vec in (("AppliedForce", applied_l), ("SurfaceForce", surface_l), ("Reaction", reaction_l)):
            world = R.T @ vec
            for d, axis_name in enumerate("XYZ"):
                force_metrics[f"{prefix}{label}{axis_name}N"] = float(world[d])
    if len(load_cases) > 1:
        force_metrics["TopoOpt_LoadCaseCount"] = len(load_cases)

    # 8. Metrics
    xi_free = np.clip(xi_grid[free_mask], 0.0, 1.0)
    final_volfrac = float(np.mean(xi_free))
    grayness_pct = float(100.0 * np.mean(4.0 * xi_free * (1.0 - xi_free)))
    overhang_viol_pct = compute_overhang_violation_percent(xi_grid, max_overhang_deg, threshold=0.5, stencil=stencil)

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
        "warnings": warnings,
        "voxelizationPaths": vox_paths,
        "rawIsoSurfaceStlPath": str(stl_path),
        "densityFieldVtiPath": str(vti_path),
        "densityFieldNpzPath": str(npz_path),
        # Objective sum_k w_k c_k and the unweighted c_k = f_k^T u_k per load case, N mm
        "compliance": float(compliance),
        "load_case_compliances": load_case_compliances,
        "metrics": {
            "TopoOpt_Iterations": int(iterations_done),
            # Unified with CalculiX (Phase 5.1 WP6.6): f^T u in N mm and strain energy U = f^T u / 2 in J
            # (several load cases: weighted sum over the load cases)
            "TopoOpt_ComplianceNmm": float(compliance),
            "TopoOpt_StrainEnergyJ": float(0.5 * compliance * 1e-3),
            "TopoOpt_VolumeFraction": float(final_volfrac),
            "TopoOpt_GraynessPercent": float(grayness_pct),
            "TopoOpt_OverhangViolationPercent": float(overhang_viol_pct),
            "TopoOpt_OverhangStencilSize": int(len(OVERHANG_STENCILS[stencil.strip().lower()])),
            "TopoOpt_OverhangAngleAxialDeg": float(axial_deg),
            "TopoOpt_OverhangAngleDiagonalDeg": float(diagonal_deg),
            "TopoOpt_FilterRadiusMm": float(r_mm),
            "TopoOpt_FinalPenalty": float(p_cur),
            "TopoOpt_FinalBeta": float(state["beta"]),
            "TopoOpt_Converged": bool(converged),
            "TopoOpt_ActiveVoxels": int(n_active),
            "TopoOpt_FreeDesignVoxels": int(n_free_voxels),
            **force_metrics,
            "TopoOpt_EquilibriumError": equilibrium_error,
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
