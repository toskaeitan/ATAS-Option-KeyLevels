#!/usr/bin/env python3
"""Compare `core.compute` with the archived final level series, day by day.

Reads the prepared OPRA tables and `research/opra-gex/parity-2026-10-05/levels/<day>.json`; writes
nothing. Exit status 1 when any compared value differs.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))
import core  # noqa: E402

RESEARCH = Path(os.environ.get("ATAS_OPTION_RESEARCH", Path.home() / ".local/share/atas-option-keylevels/research"))
ROOTS = ("opra-gex/opra", "opra-gex/reaction-2026-10-03/opra",
         "gex-trails/comparison-2026-10-03/opra-preparation/opra", "gex-trails/quarter-2026-q3/opra")
LEVELS = Path(os.environ.get("ATAS_OPTION_ARCHIVE", Path.home() / ".local/share/atas-option-keylevels/archive"))


def prepared(day: str) -> Path:
    for root in ROOTS:
        path = RESEARCH / root / day / "prepared"
        if (path / "contracts.parquet").exists():
            return path
    raise FileNotFoundError(f"no prepared OPRA for {day}")


def tables(day: str) -> core.Tables:
    prep = prepared(day)
    c = pd.read_parquet(prep / "contracts.parquet")
    oi = pd.read_parquet(prep / "oi.parquet")[["instrument_id", "oi"]]
    c = c.merge(oi, on="instrument_id", how="left")
    mask, expiry = core.nearest_expiry(c["root"].to_numpy(), c["expiry_ns"].to_numpy(), day)
    c = c[mask]
    ids = set(c["instrument_id"].tolist())
    t = pd.read_parquet(prep / "trades.parquet").sort_values("ts_recv", kind="stable")
    t = t[t["instrument_id"].isin(ids)]
    q = pd.read_parquet(prep / "quotes1m.parquet").sort_values("ts_recv", kind="stable")
    q = q[q["instrument_id"].isin(ids)]
    return core.Tables(
        c["instrument_id"].to_numpy(np.int64), c["strike"].to_numpy(float), (c["cp"] == "C").to_numpy(), expiry,
        c["oi"].fillna(0).to_numpy(float),
        q["ts_recv"].to_numpy(np.int64), q["instrument_id"].to_numpy(np.int64), q["bid"].to_numpy(float), q["ask"].to_numpy(float),
        t["ts_recv"].to_numpy(np.int64), t["instrument_id"].to_numpy(np.int64), t["price"].to_numpy(float),
        t["size"].to_numpy(float), t["bid"].to_numpy(float), t["ask"].to_numpy(float))


def reference(day: str) -> dict[int, list]:
    body = json.loads((LEVELS / f"{day}.json").read_text())
    return {row["ts"]: core.flat(row) for row in body["snapshots"]}


def compare(day: str, cuts: int) -> dict:
    ours = {row["ts"]: core.flat(row) for row in core.compute(day, tables(day), cuts)}
    ref = {ts: row for ts, row in reference(day).items() if ts in ours or cuts == core.MINUTES}
    diffs = {name: 0 for name in core.COLUMNS[1:]}
    worst = 0.0
    for ts in sorted(set(ours) | set(ref)):
        a, b = ours.get(ts), ref.get(ts)
        if a is None or b is None:
            diffs["spot"] += 1
            continue
        for name, x, y in zip(core.COLUMNS[1:], a[1:], b[1:]):
            if (x is None) != (y is None) or (x is not None and abs(x - y) > 0.011):
                diffs[name] += 1
                if x is not None and y is not None:
                    worst = max(worst, abs(x - y))
    return {"day": day, "rows": len(ours), "reference_rows": len(ref), "worst": round(worst, 2),
            "differences": {k: v for k, v in diffs.items() if v}}


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--days", help="comma-separated; default every archived day")
    p.add_argument("--cuts", type=int, default=core.MINUTES, help="compute only the first N cuts (causality check)")
    a = p.parse_args()
    days = a.days.split(",") if a.days else sorted(f.stem for f in LEVELS.glob("20*.json"))
    if not days:
        p.error("No archived sessions found; set ATAS_OPTION_ARCHIVE (and ATAS_OPTION_RESEARCH for prepared tables)")
    bad = 0
    for day in days:
        try:
            result = compare(day, a.cuts)
        except Exception as e:
            result = {"day": day, "error": f"{type(e).__name__}: {e}"}
        bad += bool(result.get("differences") or result.get("error"))
        print(json.dumps(result), flush=True)
    print(json.dumps({"days": len(days), "days_with_differences": bad}))
    return 1 if bad else 0


if __name__ == "__main__":
    raise SystemExit(main())
