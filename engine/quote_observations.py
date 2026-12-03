"""Same-cut diagnostic observations; never changes calculation inputs."""
import numpy as np
import core


def measure(tb, cut, spot, radius):
    selected = np.flatnonzero(np.abs(tb.strike - spot) <= radius)
    order = selected[np.argsort(tb.instrument_id[selected], kind='stable')]
    ids = tb.instrument_id[order]
    # A first CBBO arriving after this cut cannot relabel an earlier observation.
    has_cbbo = bool((tb.q_ts <= int(cut) * core.NS).any())
    source = 'cbbo-1m' if has_cbbo else 'trade-bbo'
    ts, iid, bid, ask = (tb.q_ts, tb.q_id, tb.q_bid, tb.q_ask) if has_cbbo else (tb.t_ts, tb.t_id, tb.t_bid, tb.t_ask)
    result = dict(ts=int(cut), source=source, contracts=int(len(ids)), quoted=0, pairs=0, recent=0,
                  median_spread_percent=None, p90_age_seconds=None)
    if not len(ids) or not len(ts):
        return result
    pos = np.searchsorted(ids, iid)
    safe = np.minimum(pos, len(ids) - 1)
    known = (pos < len(ids)) & (ids[safe] == iid) & (ts <= int(cut) * core.NS)
    # The author's fallback ignores invalid trade BBOs; CBBO invalidation records
    # remain observations of an unavailable quote rather than reviving an old one.
    if source == 'trade-bbo':
        known &= (bid > 0) & (ask >= bid)
    latest = np.full(len(ids), -1, dtype=np.int64)
    np.maximum.at(latest, safe[known], np.flatnonzero(known))
    has = latest >= 0
    contracts, records = order[has], latest[has]
    valid = np.isfinite(bid[records]) & np.isfinite(ask[records]) & (bid[records] > 0) & (ask[records] >= bid[records])
    contracts, records = contracts[valid], records[valid]
    result['quoted'] = int(len(records))
    if not len(records):
        return result
    age = (int(cut) * core.NS - ts[records]) / core.NS
    spread = (ask[records] - bid[records]) / ((ask[records] + bid[records]) * .5) * 100
    result['pairs'] = int(len(np.intersect1d(tb.strike[contracts][tb.is_call[contracts]],
                                           tb.strike[contracts][~tb.is_call[contracts]])))
    result['recent'] = int((age <= 120).sum())
    result['median_spread_percent'] = round(float(np.median(spread)), 4)
    result['p90_age_seconds'] = round(float(np.percentile(age, 90)), 1)
    return result
