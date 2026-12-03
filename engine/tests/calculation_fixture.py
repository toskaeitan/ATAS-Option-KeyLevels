"""Small fabricated European option chain for offline regression; never used as live/historical data."""
import numpy as np
import core


def tables(spot=7740.0, offsets=(-40, -20, 0, 20, 40), cuts=6):
    day = "2026-10-16"
    k = np.repeat(spot + np.array(offsets, dtype=float), 2)
    call = np.tile([True, False], len(offsets))
    ids = np.arange(1, len(k) + 1, dtype=np.int64)
    open_ns = core.ny_ns(day, "09:30")
    expiry = core.ny_ns(day, "16:00")
    q_ts, q_id, bid, ask = [], [], [], []
    t_ts, t_id, px, size, t_bid, t_ask = [], [], [], [], [], []
    for n in range(1, cuts + 1):
        cut = open_ns + n * core.MINUTE
        time_left = (expiry - cut) / core.NS / core.YEAR_SECONDS
        mids = core._price(spot, k, time_left, np.full(len(k), .25), call)
        q_ts.extend([cut] * len(k)); q_id.extend(ids)
        bid.extend(mids - .01); ask.extend(mids + .01)
        t_ts.extend([cut - core.NS] * len(k)); t_id.extend(ids)
        px.extend(mids + np.where(call, .01, -.01))
        # Positive far-strike leaders in the NDX fixture exercise untruncated strength proof.
        volumes = np.array([20, 30, 50, 20, 100, 1000, 20000, 50, 30000, 200], dtype=float)
        size.extend(volumes); t_bid.extend(mids - .01); t_ask.extend(mids + .01)
    return day, core.Tables(ids, k, call, expiry, np.arange(len(k), dtype=float) * 5,
        *[np.array(x, dtype=np.int64 if i < 2 else float) for i, x in enumerate((q_ts, q_id, bid, ask))],
        *[np.array(x, dtype=np.int64 if i < 2 else float) for i, x in enumerate((t_ts, t_id, px, size, t_bid, t_ask))])
