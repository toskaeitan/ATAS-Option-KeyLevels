#!/usr/bin/env python3
"""Write the archived final level series as engine cache files, so a server can serve those days
without the research archive: copy the output directory to the server's `<data>/levels/`."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import core  # noqa: E402
import server  # noqa: E402


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--archive", type=Path, default=server.ARCHIVE)
    p.add_argument("--out", type=Path, required=True)
    a = p.parse_args()
    a.out.mkdir(parents=True, exist_ok=True)
    n = 0
    for path in sorted(a.archive.glob("20*.json")):
        if path.stem.count(".") or (a.out / path.name).exists():
            continue
        rows = json.loads(path.read_text())["snapshots"]
        (a.out / path.name).write_text(json.dumps(
            {"day": path.stem, "source": "archive", "label": server.LABEL, "units": "SPX index points",
             "columns": core.COLUMNS, "rows": [core.flat(r) for r in rows],
             "profile": server.Engine._profile(rows)}, separators=(",", ":")))
        n += 1
    print(json.dumps({"written": n, "out": str(a.out)}))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
