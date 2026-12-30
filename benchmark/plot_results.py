#!/usr/bin/env python3
"""Generate publication-grade benchmark figures from benchmark/results/summary.json."""
from __future__ import annotations

import argparse
import json
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np

RESULTS_DIR = Path(__file__).resolve().parent / "results"

# Colorblind-safe Okabe-Ito inspired styling
COL_BLUE = "#0072B2"
COL_SKY = "#38BDF8"
COL_ORANGE = "#E69F00"
COL_VERMILION = "#D55E00"
COL_TEAL = "#009E73"
COL_PURPLE = "#CC79A7"
COL_SLATE = "#475569"
COL_BG = "#0F172A"
COL_PANEL = "#1E293B"
COL_GRID = "#334155"
COL_TEXT = "#F1F5F9"
COL_MUTED = "#94A3B8"


def _apply_dark_style() -> None:
    plt.rcParams.update({
        "figure.facecolor": COL_BG,
        "axes.facecolor": COL_PANEL,
        "axes.edgecolor": COL_GRID,
        "axes.labelcolor": COL_TEXT,
        "text.color": COL_TEXT,
        "xtick.color": COL_MUTED,
        "ytick.color": COL_MUTED,
        "grid.color": COL_GRID,
        "grid.alpha": 0.45,
        "font.size": 10,
        "axes.titlesize": 11.5,
        "axes.titleweight": "bold",
        "legend.facecolor": COL_PANEL,
        "legend.edgecolor": COL_GRID,
    })


def plot_fig1_multisource(summary: dict, out_path: Path) -> None:
    """Fig 1: Naive Single-Source Broadband Panning vs STFT-DUET + CASA Glimpse 360."""
    exp1 = summary["exp1_multisource"]
    trace = exp1["showcase_trace"]
    scens = exp1["scenarios"]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.5, 4.8), gridspec_kw={"width_ratios": [1.45, 1.0]})

    # Left panel: Real time-series comparison on Front-Left (-45) + Back-Right (+135)
    t_s = np.asarray(trace["t_s"], dtype=float)
    naive_pan = np.asarray(trace["naive_pan"], dtype=float)
    # Map naive pan [-1..+1] to naive azimuth [-90..+90] (cannot resolve rear!)
    naive_deg = np.degrees(np.arcsin(np.clip(naive_pan, -1.0, 1.0)))

    ax1.axhline(trace["az_a"], color=COL_SKY, ls="--", lw=1.4, alpha=0.85, label=f"GT Source A: Front-Left ({trace['az_a']:+.0f}°)")
    ax1.axhline(trace["az_b"], color=COL_ORANGE, ls="--", lw=1.4, alpha=0.85, label=f"GT Source B: Back-Right ({trace['az_b']:+.0f}°)")
    ax1.axhspan(-15, 15, color="#64748B", alpha=0.14)
    ax1.plot(t_s, naive_deg, color="#94A3B8", lw=1.5, alpha=0.85, label="Baseline: Broadband Pan (collapses, 0% F/B)")

    t_f, d_f, t_b, d_b = [], [], [], []
    for ti, rlist in zip(t_s, trace["resolved"]):
        for r in rlist:
            if r["fb"] == 1:
                t_f.append(ti)
                d_f.append(r["deg"])
            elif r["fb"] == 2:
                t_b.append(ti)
                d_b.append(r["deg"])
    ax1.scatter(t_f, d_f, s=42, color=COL_SKY, edgecolor="#FFFFFF", lw=0.6, zorder=5, label="Fairy 360° Front Lock")
    ax1.scatter(t_b, d_b, s=46, marker="^", color=COL_ORANGE, edgecolor="#FFFFFF", lw=0.6, zorder=5, label="Fairy 360° Rear Lock")

    ax1.set_title("Concurrent Dual-Source (-45° Front + +135° Rear, 0° Turn)")
    ax1.set_xlabel("Time (s)")
    ax1.set_ylabel("Azimuth (deg, 0°=Front, ±180°=Back)")
    ax1.set_ylim(-185, 185)
    ax1.set_yticks([-180, -135, -90, -45, 0, 45, 90, 135, 180])
    ax1.grid(True, ls=":")
    ax1.legend(loc="lower right", fontsize=8.5, ncol=2, framealpha=0.92)

    # Right panel: Scenario summary bars (Naive center collapse vs Fairy 360 hemisphere accuracy)
    keys = ["dual_fb_0db", "dual_fb_minus6db", "dual_rear_0db"]
    labels = ["F/B 0 dB\n(-45° & +135°)", "F/B -6 dB\n(Rear Quieter)", "Dual Rear\n(-135° & +135°)"]
    collapse = [scens[k]["naive_pan_center_collapse_pct"] for k in keys]
    hemi_acc = [scens[k]["hemi_acc_pct"] for k in keys]
    x = np.arange(len(keys))
    w = 0.35

    b1 = ax2.bar(x - w / 2, collapse, w, color="#64748B", label="Baseline Center Collapse (%)")
    b2 = ax2.bar(x + w / 2, hemi_acc, w, color=COL_TEAL, label="Fairy 360° Hemisphere Acc (%)")
    for bar in b1:
        h = bar.get_height()
        ax2.text(bar.get_x() + bar.get_width() / 2, h + 1.8, f"{h:.0f}%", ha="center", va="bottom", fontsize=8.5, color=COL_MUTED)
    for bar, k in zip(b2, keys):
        h = bar.get_height()
        n_ok = scens[k]["hemi_ok"]
        n_tot = n_ok + scens[k]["hemi_bad"]
        med = scens[k]["median_err_deg"]
        ax2.text(bar.get_x() + bar.get_width() / 2, h + 1.8, f"{h:.1f}%\n({n_ok}/{n_tot}, {med:.1f}°)", ha="center", va="bottom", fontsize=8.0, color=COL_TEXT, fontweight="bold")

    ax2.set_title("Multi-Source Summary (Pure-Audio)")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels)
    ax2.set_ylim(0, 122)
    ax2.set_ylabel("Percentage (%)")
    ax2.grid(True, axis="y", ls=":")
    ax2.legend(loc="lower right", fontsize=8.5, framealpha=0.92)

    fig.suptitle(f"Fairy.StereoDirection Open Benchmark — {summary['dataset']}", fontsize=12, fontweight="bold", y=0.98)
    fig.tight_layout(rect=[0, 0, 1, 0.94], w_pad=2.2)
    fig.savefig(out_path, dpi=180)
    plt.close(fig)


def plot_fig2_cipic_and_snr(summary: dict, out_path: Path) -> None:
    """Fig 2: Cross-Subject Generalization + SNR Sweep + Perturbations & Negative Controls."""
    exp2 = summary["exp2_generalization"]
    exp3 = summary["exp3_snr_perturbations"]
    exp4 = summary["exp4_negatives"]

    fig, (ax1, ax2, ax3) = plt.subplots(1, 3, figsize=(15.0, 4.7), gridspec_kw={"width_ratios": [1.15, 1.15, 0.95]})

    # Panel 1: Cross-subject generalization on 6 strictly unseen CIPIC human subjects
    k_ht = next((k for k in exp2 if k.startswith("headturn_")), "headturn_22deg_unseen_population")
    conds = [
        ("stationary_unseen_population", "Unseen Human\nStationary (0°)"),
        ("stationary_personalized", "Personalized Calib.\nStationary (0°)"),
        (k_ht, "Unseen Human\n+22° Head Glance"),
    ]
    x = np.arange(len(conds))
    w = 0.34
    covs = [exp2[k]["coverage_pct"] for k, _ in conds]
    accs = [exp2[k]["hemi_acc_pct"] for k, _ in conds]
    meds = [exp2[k]["median_err_deg"] for k, _ in conds]

    b1 = ax1.bar(x - w / 2, covs, w, color=COL_SKY, label="360° Coverage (%)")
    b2 = ax1.bar(x + w / 2, accs, w, color=COL_TEAL, label="Hemisphere Acc (%)")
    for bar in b1:
        h = bar.get_height()
        ax1.text(bar.get_x() + bar.get_width() / 2, h + 1.8, f"{h:.1f}%", ha="center", va="bottom", fontsize=8.5, color=COL_SKY)
    for bar, med in zip(b2, meds):
        h = bar.get_height()
        mtxt = f"\n{med:.1f}°" if med is not None else ""
        ax1.text(bar.get_x() + bar.get_width() / 2, h + 1.8, f"{h:.1f}%{mtxt}", ha="center", va="bottom", fontsize=8.2, color=COL_TEXT, fontweight="bold")

    ax1.set_title("6 Strictly Unseen Human Subjects (16 Azimuths)")
    ax1.set_xticks(x)
    ax1.set_xticklabels([lbl for _, lbl in conds], fontsize=8.8)
    ax1.set_ylim(0, 120)
    ax1.set_ylabel("Percentage (%)")
    ax1.grid(True, axis="y", ls=":")
    ax1.legend(loc="lower right", fontsize=8.5, framealpha=0.92)

    # Panel 2: Diffuse Noise SNR Sweep (graceful abstention vs accuracy)
    snrs = ["clean", "+12dB", "+6dB", "+3dB", "0dB"]
    sx = np.arange(len(snrs))
    s_cov = [exp3["snr_sweep"][k]["coverage_pct"] for k in snrs]
    s_acc = [exp3["snr_sweep"][k]["hemi_acc_pct"] for k in snrs]
    ax2.plot(sx, s_acc, "-o", color=COL_TEAL, lw=2.3, ms=7, label="Hemisphere Acc (%)")
    ax2.plot(sx, s_cov, "--s", color=COL_ORANGE, lw=2.0, ms=6.5, label="360° Coverage (%)")
    for i, (a, c) in enumerate(zip(s_acc, s_cov)):
        ax2.text(i, min(106, a + 3.0), f"{a:.0f}%", ha="center", va="bottom", fontsize=8.5, color=COL_TEAL, fontweight="bold")
        if c < 10.0:
            ax2.text(i, c + 5.5, f"{c:.1f}%", ha="center", va="bottom", fontsize=8.2, color=COL_ORANGE, fontweight="bold")
        else:
            ax2.text(i, c - 6.0, f"{c:.1f}%", ha="center", va="top", fontsize=8.2, color=COL_ORANGE)
    ax2.set_title("Diffuse Background Noise Sweep (Stationary)")
    ax2.set_xticks(sx)
    ax2.set_xticklabels(["Clean", "+12 dB", "+6 dB", "+3 dB", "0 dB"])
    ax2.set_xlabel("Signal-to-Noise Ratio (Diffuse Pink Noise)")
    ax2.set_ylim(0, 115)
    ax2.set_ylabel("Percentage (%)")
    ax2.grid(True, ls=":")
    ax2.legend(loc="lower left", fontsize=8.5, framealpha=0.92)

    # Panel 3: Perturbation Matrix (6 conditions) + Strict Negative Controls (4 suites)
    p_keys = ["44.1kHz", "48kHz", "96kHz", "mirror_LR", "gain_R_+1dB", "gain_R_-1dB"]
    p_ok = sum(exp3["perturbations"][k]["hemi_ok"] for k in p_keys)
    p_tot = sum(exp3["perturbations"][k]["hemi_ok"] + exp3["perturbations"][k]["hemi_bad"] for k in p_keys)
    p_acc = 100.0 * p_ok / max(1, p_tot)

    neg_items = [
        ("6-Way Perturb\nHemi Acc", p_acc, COL_TEAL, f"{p_ok}/{p_tot}\n({p_acc:.1f}%)"),
        ("Mono Fold\nFalse 360°", 100.0 * exp4["mono_fold"]["false_360"] / max(1, exp4["mono_fold"]["total_blocks"]), COL_VERMILION, f"{exp4['mono_fold']['false_360']}/{exp4['mono_fold']['total_blocks']}"),
        ("Zero-IPD Pan\nFalse 360°", 100.0 * exp4["zero_ipd_stereo"]["false_360"] / max(1, exp4["zero_ipd_stereo"]["total_blocks"]), COL_VERMILION, f"{exp4['zero_ipd_stereo']['false_360']}/{exp4['zero_ipd_stereo']['total_blocks']}"),
        ("Self-Audio\nFalse 360°", 100.0 * exp4["centered_self_audio"]["false_360"] / max(1, exp4["centered_self_audio"]["total_blocks"]), COL_VERMILION, f"{exp4['centered_self_audio']['false_360']}/{exp4['centered_self_audio']['total_blocks']}"),
        ("Non-Compass\nFalse Lock", 100.0 * exp4["non_minimap_ui_frames"]["false_locks"] / max(1, exp4["non_minimap_ui_frames"]["total_frames"]), COL_VERMILION, f"{exp4['non_minimap_ui_frames']['false_locks']}/{exp4['non_minimap_ui_frames']['total_frames']}"),
    ]
    nx = np.arange(len(neg_items))
    bars = ax3.bar(nx, [v for _, v, _, _ in neg_items], 0.58, color=[c for _, _, c, _ in neg_items])
    for bar, (_, val, _, note) in zip(bars, neg_items):
        ax3.text(bar.get_x() + bar.get_width() / 2, val + 2.5, note, ha="center", va="bottom", fontsize=8.0, color=COL_TEXT, fontweight="bold")
    ax3.set_title("Perturbations & Negative Controls")
    ax3.set_xticks(nx)
    ax3.set_xticklabels([lbl for lbl, _, _, _ in neg_items], fontsize=7.8)
    ax3.set_ylim(0, 118)
    ax3.set_ylabel("Rate (%)")
    ax3.grid(True, axis="y", ls=":")

    fig.suptitle("360° Generalization, Noise Robustness & Zero-False-Trigger Controls", fontsize=12, fontweight="bold", y=0.99)
    fig.tight_layout(rect=[0, 0, 1, 0.95])
    fig.savefig(out_path, dpi=180)
    plt.close(fig)


def plot_fig3_overlay_and_latency(summary: dict, out_path: Path) -> None:
    """Fig 3: Overlay-Immune Visual Minimap Tracking & Real-Time Latency Budget."""
    exp5 = summary["exp5_overlay_latency"]
    ov = exp5["overlay_tracking"]
    lat = exp5["latency"]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.5, 4.6), gridspec_kw={"width_ratios": [1.35, 1.0]})

    # Left panel: Minimap Yaw Tracking under Heavy Concentric HUD Ring Distractors
    imm = ov["concentric_overlay_distractor__overlay_immune_tracker"]
    nai = ov["concentric_overlay_distractor__naive_tracker"]
    gt = np.asarray(imm["gt_yaw"], dtype=float)
    t_s = np.arange(len(gt), dtype=float) / 30.0
    y_imm = np.array([np.nan if v is None else float(v) for v in imm["est_yaw"]])
    y_nai = np.array([np.nan if v is None else float(v) for v in nai["est_yaw"]])

    ax1.plot(t_s, gt, color="#FFFFFF", lw=2.2, ls="--", alpha=0.85, label="Ground-Truth Listener Yaw")
    ax1.plot(t_s, y_imm, color=COL_TEAL, lw=2.0, label=f"OverlayImmuneTracker ({imm['lock_rate_pct']:.1f}% lock, med {imm['median_err_deg']:.2f}°)")
    ax1.scatter(t_s, y_nai, s=16, color=COL_VERMILION, alpha=0.85, zorder=4, label=f"Baseline Tracker ({nai['lock_rate_pct']:.1f}% lock, med {nai['median_err_deg']:.1f}°)")
    ax1.set_title("Rotating Visual Compass Under Heavy Concentric Ring Overlay")
    ax1.set_xlabel("Time (s)")
    ax1.set_ylabel("Clockwise Listener Yaw (deg)")
    ax1.grid(True, ls=":")
    ax1.legend(loc="upper right", fontsize=8.5, framealpha=0.92)

    # Right panel: Real-Time Processing Latency vs 33.3 ms (30 Hz) Frame Budget
    stages = [
        ("C# STFT-DUET\n(33ms block)", lat["csharp_stft_duet_33ms_block"]["p50_ms"], lat["csharp_stft_duet_33ms_block"]["p95_ms"]),
        ("Python Fusion\n(AudioOnly)", lat["python_fusion_audio_only"]["p50_ms"], lat["python_fusion_audio_only"]["p95_ms"]),
        ("Python Compass\n(OverlayImmune)", lat["python_overlay_immune_minimap"]["p50_ms"], lat["python_overlay_immune_minimap"]["p95_ms"]),
        ("Total Pure-Audio\nPipeline", lat["csharp_stft_duet_33ms_block"]["p50_ms"] + lat["python_fusion_audio_only"]["p50_ms"], lat["csharp_stft_duet_33ms_block"]["p95_ms"] + lat["python_fusion_audio_only"]["p95_ms"]),
        ("Total Visual+Audio\nPipeline", lat["csharp_stft_duet_33ms_block"]["p50_ms"] + lat["python_fusion_audio_only"]["p50_ms"] + lat["python_overlay_immune_minimap"]["p50_ms"], lat["csharp_stft_duet_33ms_block"]["p95_ms"] + lat["python_fusion_audio_only"]["p95_ms"] + lat["python_overlay_immune_minimap"]["p95_ms"]),
    ]
    y = np.arange(len(stages))
    h = 0.34
    p50s = [s[1] for s in stages]
    p95s = [s[2] for s in stages]

    ax2.barh(y - h / 2, p50s, h, color=COL_SKY, label="p50 Latency (ms)")
    ax2.barh(y + h / 2, p95s, h, color=COL_ORANGE, label="p95 Latency (ms)")
    for i, (m50, m95) in enumerate(zip(p50s, p95s)):
        ax2.text(max(m50, m95) + 0.12, i, f"{m50:.2f} / {m95:.2f} ms", va="center", ha="left", fontsize=8.3, color=COL_TEXT)

    ax2.set_title("Per-Frame Latency (30 Hz Budget = 33.3 ms)")
    ax2.set_yticks(y)
    ax2.set_yticklabels([s[0] for s in stages], fontsize=8.5)
    ax2.invert_yaxis()
    ax2.set_xlabel("Processing Time (ms, lower is better)")
    ax2.set_xlim(0, max(max(p95s) * 1.55, 5.4))
    ax2.grid(True, axis="x", ls=":")
    ax2.legend(loc="upper right", fontsize=8.5, framealpha=0.92)

    fig.suptitle("Visual Overlay Immunity & Real-Time Processing Budget", fontsize=12, fontweight="bold", y=0.99)
    fig.tight_layout(rect=[0, 0, 1, 0.95])
    fig.savefig(out_path, dpi=180)
    plt.close(fig)


def main() -> int:
    ap = argparse.ArgumentParser(description="Plot benchmark figures from summary.json")
    ap.add_argument("--summary", type=Path, default=RESULTS_DIR / "summary.json")
    ap.add_argument("--out-dir", type=Path, default=RESULTS_DIR)
    args = ap.parse_args()

    summary = json.loads(args.summary.read_text(encoding="utf-8"))
    args.out_dir.mkdir(parents=True, exist_ok=True)
    _apply_dark_style()

    f1 = args.out_dir / "fig1_single_vs_multisource.png"
    f2 = args.out_dir / "fig2_cipic_360_and_snr.png"
    f3 = args.out_dir / "fig3_overlay_and_latency.png"
    plot_fig1_multisource(summary, f1)
    plot_fig2_cipic_and_snr(summary, f2)
    plot_fig3_overlay_and_latency(summary, f3)
    print(f"Generated figures:\n  {f1}\n  {f2}\n  {f3}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
