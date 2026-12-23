"""Draws the README charts from the measured figures below (matplotlib).

Lines are non-empty lines of C#. Growth: the last commit before the start of each month, and 23 December 2026.
Systems: non-empty C# lines per folder of Omnipotent/Services at commit 38516ca3 (23 December 2026).
Run: python Docs/assets/readme/charts/make_charts.py
"""
import datetime as dt
from pathlib import Path
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
from matplotlib.patches import Rectangle

OUT = Path(__file__).parent
THEMES = {
    "light": dict(bg="#ffffff", ink="#191919", mute="#666666", grid="#e4e4e4", a="#008a17", b="#257de0"),
    "dark": dict(bg="#0d1117", ink="#efefef", mute="#9c9c9c", grid="#262c34", a="#0aac23", b="#338ced"),
}
plt.rcParams["font.family"] = ["Segoe UI", "DejaVu Sans"]
plt.rcParams["svg.fonttype"] = "path"

GROWTH = """2024-04-01,1231,0 2024-08-01,1231,0 2024-09-01,3914,0 2024-10-01,5139,0 2024-11-01,5381,0 2024-12-01,6007,0
2025-01-01,6018,0 2025-02-01,6018,0 2025-03-01,6331,0 2025-04-01,6331,0 2025-05-01,6415,0 2025-06-01,6415,0
2025-07-01,7632,0 2025-08-01,9359,0 2025-09-01,10886,0 2025-10-01,11094,15 2025-11-01,11094,15 2025-12-01,11194,15
2026-01-01,11194,15 2026-02-01,11194,15 2026-03-01,13271,15 2026-04-01,18072,1246 2026-05-01,29464,1342
2026-06-01,54272,1743 2026-07-01,73931,3331 2026-08-01,120117,16559 2026-09-01,138780,20238 2026-10-01,164339,29299
2026-11-01,247126,56090 2026-12-01,354753,95675 2026-12-23,385170,144190"""

SYSTEMS = [("Omniscience", "conversation archive & search", 76546), ("Demiurge", "long-running agent teams", 58789),
           ("OmniTrader", "trading & research", 45376), ("KliveAgent", "platform operator", 30890),
           ("OmniBlox", "game studio", 28716), ("KliveLLM", "model router & ledger", 17397),
           ("OmniTumblr", "publishing", 12053), ("KliveAPI", "HTTP & WebSocket", 10390),
           ("CS2 Arbitrage", "market scanner", 10173), ("OmniGram", "publishing", 10144),
           ("OmniDefence", "traffic defence", 9471), ("Stratum", "hardware design", 8721),
           ("KliveTech", "devices", 6926), ("KliveGames", "game servers", 6297), ("MemeScraper", "media collection", 6236)]


def base(t, w, h):
    fig, ax = plt.subplots(figsize=(w, h), facecolor=t["bg"])
    ax.set_facecolor(t["bg"])
    for s in ax.spines.values():
        s.set_visible(False)
    ax.tick_params(length=0, colors=t["mute"], labelsize=11)
    return fig, ax


def growth(name, t):
    rows = [r.split(",") for r in GROWTH.split()]
    x = [dt.date.fromisoformat(r[0]) for r in rows]
    fig, ax = base(t, 11, 4.4)
    ax.yaxis.grid(True, color=t["grid"], lw=1)
    ax.set_axisbelow(True)
    for col, c, label in ((1, t["a"], "Platform"), (2, t["b"], "Tests")):
        y = [int(r[col]) for r in rows]
        ax.plot(x, y, color=c, lw=2, solid_capstyle="round")
        ax.fill_between(x, y, color=c, alpha=.10, lw=0)
        ax.plot(x[-1], y[-1], "o", ms=9, color=c, mec=t["bg"], mew=2, clip_on=False)
        ax.annotate(f"{label}\n{round(y[-1], -3) // 1000}K lines", (x[-1], y[-1]), xytext=(12, 0),
                    textcoords="offset points", va="center", color=t["ink"], fontsize=12, fontweight="bold")
    ax.set_ylim(0, 430000)
    ax.set_yticks(range(0, 400001, 100000), ["0", "100K", "200K", "300K", "400K"])
    ax.set_xlim(dt.date(2024, 4, 1), dt.date(2026, 12, 23))
    ticks = [dt.date(y, m, 1) for y in (2024, 2025, 2026) for m in (1, 7)][1:]
    ax.set_xticks(ticks, [d.strftime("%b %Y") for d in ticks])
    fig.text(.012, .945, "C# in the repository, by month", color=t["ink"], fontsize=15, fontweight="bold")
    fig.subplots_adjust(left=.055, right=.875, top=.87, bottom=.09)
    fig.savefig(OUT / f"growth-{name}.svg", facecolor=t["bg"])
    plt.close(fig)


def systems(name, t):
    fig, ax = base(t, 11, 5.9)
    n = len(SYSTEMS)
    for i, (label, what, v) in enumerate(SYSTEMS):
        y = n - 1 - i
        ax.add_patch(Rectangle((0, y - .29), v, .58, color=t["a"], lw=0))
        ax.text(v + 760, y, f"{v / 1000:.1f}K", va="center", color=t["ink"], fontsize=11)
        ax.text(-760, y + .02, label, va="center", ha="right", color=t["ink"], fontsize=11.5, fontweight="bold")
        ax.text(-15600, y + .02, what, va="center", ha="right", color=t["mute"], fontsize=10.5)
    ax.set_xlim(-39500, 84000)
    ax.set_ylim(-.6, n - .4)
    ax.set_xticks([])
    ax.set_yticks([])
    fig.text(.012, .955, "The 15 largest systems, by lines of C#", color=t["ink"], fontsize=15, fontweight="bold")
    fig.subplots_adjust(left=.0, right=.99, top=.93, bottom=.01)
    fig.savefig(OUT / f"systems-{name}.svg", facecolor=t["bg"])
    plt.close(fig)


for name, theme in THEMES.items():
    growth(name, theme)
    systems(name, theme)
