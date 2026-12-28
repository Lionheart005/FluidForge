#!/usr/bin/env python3
"""SealNose V3 Phase 3/4 plots from the optimisation JSONs (static PNGs, 200 dpi).

Usage (opt-py env):
  /home/leonardo/miniconda/envs/opt-py/bin/python src/projects/SealNoseHeatExchanger/Exploration/plot_v3_optimization.py [repoRoot]

Writes into results/SealNoseHeatExchanger/plots/:
  pareto_round_a.png, pareto_round_b.png   RecoveredHeatW vs Cht_HeatRecovery, families colour + marker coded, Pareto front
  convergence_vs_random.png                best-so-far fitness: optimiser vs equal-size random baseline (one panel per family)
  calibration_parity.png                   macro model vs OpenFOAM CFD (Δp, HR) incl. Spearman ρ and LOO-CV ρ
Missing inputs are skipped with a note.
"""
import json
import sys
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

FAMILIES = ["plates_y", "chevron_lamella", "macro_tpms_hybrid", "hybrid_morph", "free_lattice"]
# fixed categorical order (colour follows the family, never its rank) + marker as secondary encoding
COLORS = {"plates_y": "#257de0", "chevron_lamella": "#f47230", "macro_tpms_hybrid": "#00b894",
          "hybrid_morph": "#f2a600", "free_lattice": "#6a4ce2"}
MARKERS = {"plates_y": "o", "chevron_lamella": "s", "macro_tpms_hybrid": "^", "hybrid_morph": "D", "free_lattice": "v"}
TEXT, TEXT2, GRID = "#191919", "#666666", "#e6e6e6"

plt.rcParams.update({
    "font.size": 10, "axes.edgecolor": TEXT2, "axes.labelcolor": TEXT, "xtick.color": TEXT2, "ytick.color": TEXT2,
    "axes.grid": True, "grid.color": GRID, "grid.linewidth": 0.6, "axes.spines.top": False, "axes.spines.right": False,
    "legend.frameon": False,
})


def load(p: Path):
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except Exception:
        return None


def rows_of(run):
    return [r for r in (run or {}).get("Rows", []) if not r.get("Failed")
            and isinstance(r.get("RecoveredHeatW"), (int, float)) and isinstance(r.get("HeatRecovery"), (int, float))]


def pareto(points):
    pts = sorted(points, key=lambda t: (-t[0], -t[1]))
    front, best_h = [], float("-inf")
    for q, h in pts:
        if h > best_h:
            front.append((q, h))
            best_h = h
    return front


def plot_pareto(runs_by_family, title, out: Path):
    fig, ax = plt.subplots(figsize=(8, 5.5))
    allfeas = []
    for fam in FAMILIES:
        rows = [r for run in runs_by_family.get(fam, []) for r in rows_of(run)]
        if not rows:
            continue
        feas = [r for r in rows if r.get("Feasible")]
        inf = [r for r in rows if not r.get("Feasible")]
        ax.scatter([r["RecoveredHeatW"] for r in inf], [r["HeatRecovery"] for r in inf], s=18, marker=MARKERS[fam],
                   facecolors="none", edgecolors=COLORS[fam], linewidths=0.8, alpha=0.6)
        ax.scatter([r["RecoveredHeatW"] for r in feas], [r["HeatRecovery"] for r in feas], s=34, marker=MARKERS[fam],
                   color=COLORS[fam], edgecolors="white", linewidths=0.8, label=f"{fam} ({len(feas)}/{len(rows)} feasible)")
        allfeas += [(r["RecoveredHeatW"], r["HeatRecovery"]) for r in feas]
    front = pareto(allfeas)
    if front:
        xs, ys = zip(*sorted(front))
        ax.step(xs, ys, where="post", color=TEXT, linewidth=2, label="Pareto front (feasible)")
    ax.axhline(0.5, color=TEXT2, linewidth=1, linestyle="--")
    ax.text(ax.get_xlim()[0], 0.505, " HR ≥ 0.50 gate", color=TEXT2, fontsize=9, va="bottom")
    ax.set_xlabel("RecoveredHeatW [W]")
    ax.set_ylabel("Cht_HeatRecovery [–]")
    ax.set_title(title + "  (filled = feasible, hollow = infeasible)", color=TEXT, loc="left")
    ax.legend(loc="best", fontsize=8)
    fig.tight_layout()
    fig.savefig(out, dpi=200)
    plt.close(fig)
    print("wrote", out)


def best_so_far(rows):
    out, b = [], float("-inf")
    for r in rows:
        if not r.get("Failed"):
            b = max(b, r.get("Fitness", float("-inf")))
        out.append(b if b > float("-inf") else float("nan"))
    return out


def plot_convergence(p3: Path, out: Path):
    rand = load(p3 / "random_baseline.json") or {}
    fams = [f for f in FAMILIES if (p3 / f"round_a_{f}.json").exists()]
    if not fams:
        print("skip convergence: no round_a_*.json")
        return
    fig, axes = plt.subplots(1, len(fams), figsize=(3.6 * len(fams), 3.6), sharey=False, squeeze=False)
    for ax, fam in zip(axes[0], fams):
        opt = load(p3 / f"round_a_{fam}.json")
        yo = best_so_far(opt.get("Rows", []))
        yr = best_so_far(rand.get(fam, {}).get("Rows", []))
        ax.plot(range(1, len(yo) + 1), yo, color=COLORS[fam], linewidth=2, label="Bayes (ParEGO)")
        if yr:
            ax.plot(range(1, len(yr) + 1), yr, color=TEXT2, linewidth=2, linestyle="--", label="random")
        ax.set_title(fam, color=TEXT, fontsize=10, loc="left")
        ax.set_xlabel("evaluations")
    axes[0][0].set_ylabel("best-so-far fitness")
    axes[0][0].legend(fontsize=8, loc="lower right")
    fig.suptitle("Round A: optimiser vs equal-size random baseline", color=TEXT, x=0.01, ha="left")
    fig.tight_layout()
    fig.savefig(out, dpi=200)
    plt.close(fig)
    print("wrote", out)


def plot_calibration(p2: Path, out: Path):
    rep = load(p2 / "calibration_report.json")
    if not rep or not rep.get("Rows"):
        print("skip calibration parity: no phase2/calibration_report.json")
        return
    rows = rep["Rows"]
    fig, axes = plt.subplots(1, 2, figsize=(10, 4.6))
    specs = [("CfdDeltaPPa", "FitDeltaPPa", "LooDeltaPPa", "Δp [Pa]", rep.get("SpearmanDeltaP"), rep.get("LooSpearmanDeltaP")),
             ("CfdHeatRecovery", "FitHeatRecovery", "LooHeatRecovery", "HR [–]", rep.get("SpearmanHeatRecovery"), rep.get("LooSpearmanHeatRecovery"))]
    for ax, (c, f, l, lab, rho, loo) in zip(axes, specs):
        xs = [r[c] for r in rows]
        ax.scatter(xs, [r[f] for r in rows], s=36, color="#257de0", edgecolors="white", linewidths=0.8, label="macro fit")
        ax.scatter(xs, [r[l] for r in rows], s=36, marker="s", facecolors="none", edgecolors="#f47230", linewidths=1.2, label="LOO-CV")
        lo, hi = min(xs + [r[f] for r in rows]), max(xs + [r[f] for r in rows])
        ax.plot([lo, hi], [lo, hi], color=TEXT2, linewidth=1, linestyle="--")
        ax.set_xlabel("OpenFOAM CFD " + lab)
        ax.set_ylabel("macro model " + lab)
        ax.set_title(f"{lab}: Spearman ρ {rho:.3f}, LOO ρ {loo:.3f}", color=TEXT, fontsize=10, loc="left")
        ax.legend(fontsize=8, loc="upper left")
    gate = rep.get("TrustGate", {})
    fig.suptitle(f"Calibration parity ({len(rows)} slices) — trust gate {'PASSED' if gate.get('Passed') else 'FAILED'}",
                 color=TEXT, x=0.01, ha="left")
    fig.tight_layout()
    fig.savefig(out, dpi=200)
    plt.close(fig)
    print("wrote", out)


def main():
    root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parents[4]
    res = root / "results" / "SealNoseHeatExchanger"
    p2, p3, p4 = res / "phase2", res / "phase3", res / "phase4"
    out = res / "plots"
    out.mkdir(parents=True, exist_ok=True)

    ra = {f: [load(p3 / f"round_a_{f}.json")] for f in FAMILIES if (p3 / f"round_a_{f}.json").exists()}
    if ra:
        plot_pareto(ra, "Round A (Bayes)", out / "pareto_round_a.png")
    else:
        print("skip pareto_round_a: no round_a_*.json")
    rb = {}
    for f in FAMILIES:
        runs = [load(p) for p in [p4 / f"round_b_{f}.json", p4 / f"round_b_bound_expansion_{f}.json", p4 / f"round_b_post_recal_{f}.json"] if p.exists()]
        if runs:
            rb[f] = runs
    if rb:
        plot_pareto(rb, "Round B (Pymoo NSGA-II)", out / "pareto_round_b.png")
    else:
        print("skip pareto_round_b: no round_b_*.json")
    plot_convergence(p3, out / "convergence_vs_random.png")
    plot_calibration(p2, out / "calibration_parity.png")


if __name__ == "__main__":
    main()
