"""Minute key levels of one session from the nearest-expiry SPX option tables.

The same definitions as the final Trading Terminal set (`tools/opra_gex/parity_levels.py` over the
level-quality minute cube): v5 Zero Gamma, C1-C6, P1-P6, Ab1-Ab3, COI/POI, EM and the round-4 EMO
net-taker +Γ/−Γ. Every one of those levels reads only the nearest expiry, so this module keeps that
expiry alone and needs no other contract; `parity_check.py` compares it with the archived level files.

Inputs are plain arrays in receive-time order. A row at a cut uses only records with ts_recv <= cut,
so a live session can call `compute` again each minute with the records received so far.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
from zoneinfo import ZoneInfo

import numpy as np
from scipy.special import ndtr

import families

NS = 10**9
MINUTE = 60 * NS
MINUTES = 389  # cuts 09:31 .. 15:59 ET
YEAR_SECONDS = 365.0 * 24 * 3600
DAY_YEARS = 1.0 / 365.0
SCALE = 1.0e-6
SQRT_2PI = np.sqrt(2.0 * np.pi)
STRIKE_WINDOW = 300.0
NEW_YORK = ZoneInfo("America/New_York")
COLUMNS = ("ts", "spot", "zero_gamma", "long_gamma", "short_gamma", "em", "coi", "poi",
           "c1", "c2", "c3", "c4", "c5", "c6", "p1", "p2", "p3", "p4", "p5", "p6", "ab1", "ab2", "ab3",
           "m_zero_gamma", "m_long_gamma", "m_short_gamma", "m_c1", "m_p1")
PROFILE_WINDOW = 110.0  # strikes around the spot kept as the volume-GEX profile of a row


def ny_ns(day: str, clock: str) -> int:
    """Epoch nanoseconds of a New York wall-clock time on a date."""
    return int(datetime.fromisoformat(f"{day}T{clock}").replace(tzinfo=NEW_YORK).timestamp()) * NS


@dataclass
class Tables:
    """One session's nearest-expiry inputs. Contract arrays are parallel; record arrays are in receive order."""
    instrument_id: np.ndarray  # contracts
    strike: np.ndarray
    is_call: np.ndarray
    expiry_ns: int             # settlement instant of the nearest expiry
    oi: np.ndarray             # start-of-day open interest per contract (0 where unknown)
    q_ts: np.ndarray           # quotes: receive ns, instrument id, bid, ask
    q_id: np.ndarray
    q_bid: np.ndarray
    q_ask: np.ndarray
    t_ts: np.ndarray           # trades with the BBO printed at trade time
    t_id: np.ndarray
    t_px: np.ndarray
    t_size: np.ndarray
    t_bid: np.ndarray
    t_ask: np.ndarray


def nearest_expiry(root: np.ndarray, expiration_ns: np.ndarray, day: str) -> tuple[np.ndarray, int]:
    """Mask of the contracts in the nearest expiry that settles after the open, and its settlement instant.

    OPRA `expiration` is midnight UTC of the expiry date; SPXW and NDXP settle 16:00 ET; SPX/NDX AM settle at the open.
    """
    open_ns = ny_ns(day, "09:30")
    dates = (expiration_ns // (86_400 * NS)).astype(np.int64)
    settle = np.zeros(len(dates), dtype=np.int64)
    for value in np.unique(dates):
        text = datetime.fromtimestamp(int(value) * 86_400, timezone.utc).strftime("%Y-%m-%d")
        pick = dates == value
        settle[pick] = np.where(np.isin(root[pick], ("SPXW", "NDXP")), ny_ns(text, "16:00"), ny_ns(text, "09:30"))
    later = settle > open_ns
    if not later.any():
        raise ValueError(f"{day}: no expiry after the open")
    nearest = int(settle[later].min())
    return settle == nearest, nearest


def _price(f, k, t, sigma, is_call):
    nu = sigma * np.sqrt(t)
    d1 = np.log(f / k) / nu + 0.5 * nu
    d2 = d1 - nu
    return np.where(is_call, f * ndtr(d1) - k * ndtr(d2), k * ndtr(-d2) - f * ndtr(-d1))


def _implied_vol(px, f, k, t, is_call, lo=1e-4, hi=5.0, iters=60):
    intrinsic = np.where(is_call, np.maximum(f - k, 0.0), np.maximum(k - f, 0.0))
    upper = np.where(is_call, f, k)
    ok = (px > intrinsic) & (px < upper) & (t > 0) & np.isfinite(px)
    a = np.full(px.shape, lo)
    b = np.full(px.shape, hi)
    for _ in range(iters):
        m = 0.5 * (a + b)
        high = _price(f, k, t, m, is_call) > px
        b = np.where(high, m, b)
        a = np.where(high, a, m)
    return np.where(ok, 0.5 * (a + b), np.nan)


def _checked_iv(px, f, k, t, is_call):
    """Bisection IV, kept only where it reprices the input (a clamped bound is not a solution)."""
    iv = _implied_vol(px, f, k, t, is_call)
    residual = np.abs(_price(f, k, t, iv, is_call) - px)
    return np.where(np.isfinite(iv) & (iv > 1.5e-4) & (iv < 4.99) & (residual <= 1e-4), iv, np.nan)


def _ffill(grid: np.ndarray) -> np.ndarray:
    """Forward-fill NaN down each column."""
    idx = np.where(np.isfinite(grid), np.arange(grid.shape[0])[:, None], 0)
    np.maximum.accumulate(idx, axis=0, out=idx)
    return grid[idx, np.arange(grid.shape[1])[None, :]]


def _minute_index(ts: np.ndarray, open_ns: int) -> np.ndarray:
    """A record belongs to the first cut at or after its receive time."""
    return -(-(ts - open_ns) // MINUTE) - 1


def _mids(tb: Tables, cols: np.ndarray, open_ns: int, cuts: int, use_trade_bbo: bool) -> np.ndarray:
    ids = tb.instrument_id[cols]
    order = np.argsort(ids, kind="stable")
    if use_trade_bbo:
        ok = (tb.t_bid > 0) & (tb.t_ask >= tb.t_bid)
        ts, iid, bid, ask = tb.t_ts[ok], tb.t_id[ok], tb.t_bid[ok], tb.t_ask[ok]
    else:
        ts, iid, bid, ask = tb.q_ts, tb.q_id, tb.q_bid, tb.q_ask
    pos = np.searchsorted(ids[order], iid)
    pos = np.minimum(pos, len(ids) - 1)
    m = _minute_index(ts, open_ns)
    keep = (ids[order][pos] == iid) & (m >= 0) & (m < cuts)
    m, i = m[keep], order[pos[keep]]
    b = np.full((cuts, len(ids)), np.nan)
    a = np.full((cuts, len(ids)), np.nan)
    b[m, i] = bid[keep]  # records are time-ordered, so the last write per cell wins
    a[m, i] = ask[keep]
    b, a = _ffill(b), _ffill(a)
    return np.where((b > 0) & (a >= b), 0.5 * (b + a), np.nan)


def _parity_spot(mid: np.ndarray, strike: np.ndarray, is_call: np.ndarray) -> np.ndarray:
    """Median of K + C − P over the three strikes with the smallest |C − P|, per cut."""
    ks = np.unique(strike)
    col = np.searchsorted(ks, strike)
    c = np.full((mid.shape[0], len(ks)), np.nan)
    p = np.full((mid.shape[0], len(ks)), np.nan)
    c[:, col[is_call]] = mid[:, is_call]
    p[:, col[~is_call]] = mid[:, ~is_call]
    diff = c - p
    order = np.argsort(np.where(np.isfinite(diff), np.abs(diff), np.inf), axis=1)[:, :3]
    rows = np.arange(mid.shape[0])[:, None]
    return np.median(ks[order] + diff[rows, order], axis=1)


def _other_leg(values: np.ndarray, strike: np.ndarray) -> np.ndarray:
    """Where a leg has no valid IV, use the other leg of the same strike."""
    ks, k_of = np.unique(strike, return_inverse=True)
    total = np.zeros((values.shape[0], len(ks)))
    count = np.zeros((values.shape[0], len(ks)))
    finite = np.isfinite(values)
    np.add.at(total, (slice(None), k_of), np.where(finite, values, 0.0))
    np.add.at(count, (slice(None), k_of), finite.astype(float))
    with np.errstate(invalid="ignore", divide="ignore"):
        both = (total / count)[:, k_of]
    return np.where(finite, values, both)


def _emo_sign(iid, ts, px, bid, ask) -> np.ndarray:
    """At or through the ask is a buy, at or through the bid a sell; a print inside the spread takes the
    sign of the contract's last price change (zero ticks carry forward)."""
    ok = (bid > 0) & (ask >= bid)
    strict = np.where(ok, np.where(px >= ask, 1.0, np.where(px <= bid, -1.0, 0.0)), 0.0)
    order = np.lexsort((ts, iid))
    sid = iid[order]
    first = np.r_[True, sid[1:] != sid[:-1]] if len(sid) else np.zeros(0, bool)
    diff = np.r_[0.0, np.diff(px[order])] if len(sid) else np.zeros(0)
    diff[first] = 0.0
    sign = np.sign(diff)
    # Carry the last non-zero sign forward within each contract.
    last = np.where(sign != 0, np.arange(len(sign)), -1)
    start = np.maximum.accumulate(np.where(first, np.arange(len(sign)), 0)) if len(sid) else last
    last = np.maximum.accumulate(last) if len(sid) else last
    carried = np.where(last >= start, sign[np.maximum(last, 0)], 0.0)
    tick = np.empty(len(px))
    tick[order] = carried
    return np.where(strict != 0, strict, tick)


def _zero_gamma(spot, strike, sigma, t, weight, radius=200.0) -> float:
    """Zero crossing nearest the spot of the weighted gamma revalued over hypothetical spots (sticky strike)."""
    ok = np.isfinite(sigma) & (sigma > 0) & (t > 0) & (weight != 0)
    if ok.sum() < 2 or not np.isfinite(spot):
        return float("nan")
    k, s, tt, w = strike[ok], sigma[ok], t[ok], weight[ok]
    grid = np.arange(np.floor(spot) - radius, np.floor(spot) + radius, 1.0)
    nu = s * np.sqrt(tt)
    d1 = np.log(grid[:, None] / k[None, :]) / nu[None, :] + 0.5 * nu[None, :]
    gamma = np.exp(-0.5 * d1 * d1) / SQRT_2PI / (grid[:, None] * nu[None, :])
    y = (gamma * w[None, :]).sum(axis=1) * grid * grid
    idx = np.where(np.sign(y[:-1]) != np.sign(y[1:]))[0]
    if len(idx) == 0:
        return float("nan")
    xs = grid[idx] - y[idx] * (grid[idx + 1] - grid[idx]) / (y[idx + 1] - y[idx])
    return float(xs[np.argmin(np.abs(xs - spot))])


def _ranked(strikes: np.ndarray, values: np.ndarray) -> tuple[list, list, list]:
    pos = [float(strikes[i]) for i in np.argsort(-values)[:6] if values[i] > 0]
    neg = [float(strikes[i]) for i in np.argsort(values)[:6] if values[i] < 0]
    ab = [float(strikes[i]) for i in np.argsort(-np.abs(values))[:3] if values[i] != 0]
    return pos, neg, ab


def compute(day: str, tb: Tables, cuts: int = MINUTES, first_cut: int = 0, underlying: str = "SPXW",
            *, start_ns: int | None = None, session_minutes: int = MINUTES) -> list[dict]:
    """Level rows for cuts `first_cut` .. `cuts - 1` (cut c is 09:31 ET + c minutes).

    Rows without a parity spot are omitted, as in the archived series.
    """
    family = families.get(underlying)
    strike_window = STRIKE_WINDOW * family.scale
    cuts = max(0, min(cuts, session_minutes))
    first_cut = max(0, first_cut)
    if cuts <= first_cut or len(tb.instrument_id) == 0:
        return []
    open_ns = ny_ns(day, "09:30") if start_ns is None else start_ns
    cuts_ns = open_ns + MINUTE * np.arange(first_cut + 1, cuts + 1)
    use_trade_bbo = len(tb.q_ts) == 0  # a day with no quote bars: the BBO printed with each trade
    with np.errstate(invalid="ignore", divide="ignore"):
        everything = np.arange(len(tb.instrument_id))
        spot = _parity_spot(_mids(tb, everything, open_ns, cuts, use_trade_bbo), tb.strike, tb.is_call)
        if not np.isfinite(spot).any():
            return []
        cols = np.where((tb.strike >= np.nanmin(spot) - strike_window) & (tb.strike <= np.nanmax(spot) + strike_window))[0]
        cols = cols[np.argsort(tb.instrument_id[cols], kind="stable")]
        ids, strike, is_call = tb.instrument_id[cols], tb.strike[cols].astype(float), tb.is_call[cols]
        oi = tb.oi[cols].astype(float)
        mid = _mids(tb, cols, open_ns, cuts, use_trade_bbo)[first_cut:]
        spot = spot[first_cut:]
        t = (tb.expiry_ns - cuts_ns[:, None]) / NS / YEAR_SECONDS * np.ones((1, len(ids)))
        live = t > 0
        s = np.broadcast_to(spot[:, None], mid.shape)
        k = np.broadcast_to(strike[None, :], mid.shape)
        call = np.broadcast_to(is_call[None, :], mid.shape)
        iv = np.where(live, _checked_iv(mid, s, k, np.where(live, t, np.nan), call), np.nan)
        iv_floor = np.where(live, _checked_iv(mid, s, k, np.where(live, np.maximum(t, DAY_YEARS), np.nan), call), np.nan)
        # The archive stores IV as float32; the same rounding keeps both series identical.
        iv = _other_leg(iv, strike).astype(np.float32).astype(np.float64)
        iv_floor = _other_leg(iv_floor, strike).astype(np.float32).astype(np.float64)

        ok = np.isfinite(iv) & live & np.isfinite(s)
        nu = np.where(ok, iv, 1.0) * np.sqrt(np.where(ok, t, 1.0))
        d1 = np.log(np.where(ok, s, 1.0) / k) / nu + 0.5 * nu
        gamma = np.where(ok, np.exp(-0.5 * d1 * d1) / SQRT_2PI / (np.where(ok, s, 1.0) * nu), 0.0)

    pos = np.minimum(np.searchsorted(ids, tb.t_id), len(ids) - 1)
    m = _minute_index(tb.t_ts, open_ns)
    keep = (ids[pos] == tb.t_id) & (m >= 0) & (m < session_minutes)
    # The tick test reads the whole session's prints of a contract, so later cuts cannot change earlier signs.
    sign = _emo_sign(tb.t_id[keep], tb.t_ts[keep], tb.t_px[keep], tb.t_bid[keep], tb.t_ask[keep])
    m, i, size = m[keep], pos[keep], tb.t_size[keep].astype(float)
    inside = m < cuts
    m, i, size, sign = m[inside], i[inside], size[inside], sign[inside]
    vol = np.zeros((cuts, len(ids)))
    net = np.zeros_like(vol)
    np.add.at(vol, (m, i), size)
    np.add.at(net, (m, i), size * sign)
    vol = np.cumsum(vol, axis=0)[first_cut:].astype(np.float32).astype(np.float64)
    net = np.cumsum(net, axis=0)[first_cut:]

    ks, k_of = np.unique(strike, return_inverse=True)
    cp = np.where(is_call, 1.0, -1.0)
    spot2 = spot ** 2 * SCALE

    def per_strike(per_contract: np.ndarray) -> np.ndarray:
        out = np.zeros((cuts - first_cut, len(ks)))
        np.add.at(out, (slice(None), k_of), per_contract)
        return out

    gex_vol = per_strike(vol * gamma * cp[None, :]) * spot2[:, None]
    gex_oi = per_strike(oi[None, :] * gamma * cp[None, :]) * spot2[:, None]
    state = per_strike(net * gamma * spot2[:, None])
    rows = []
    for c in range(cuts - first_cut):
        sp = float(spot[c])
        if not np.isfinite(sp):
            continue
        # NDXP admission is per cut. A later spot move must not admit a previously
        # excluded strike into an earlier row. Keep the author's ES pool unchanged.
        active = np.abs(ks - sp) <= strike_window if underlying == "NDXP" or start_ns is not None else np.ones(len(ks), bool)
        if not active.any() or (underlying == "NDXP" and sp <= 0):
            continue
        local_ks = ks[active]
        weights = vol[c] * cp
        if underlying == "NDXP" or start_ns is not None:
            weights = np.where(np.abs(strike - sp) <= strike_window, weights, 0.0)
        zg = _zero_gamma(sp, strike, iv_floor[c], t[c], weights, 200.0 * family.scale)
        atm = local_ks[np.argmin(np.abs(local_ks - sp))]
        atm_iv = iv[c][(strike == atm) & np.isfinite(iv[c])]
        em = 0.7979 * sp * float(atm_iv.mean()) * np.sqrt(0.5 / 365.0) if len(atm_iv) else float("nan")
        calls, puts, ab = _ranked(local_ks, gex_vol[c][active])
        row = {"ts": int(cuts_ns[c] // NS), "spot": round(sp, 2),
               "zero_gamma": round(zg, 2) if np.isfinite(zg) else None,
               "em": round(em, 2) if np.isfinite(em) else None, "c": calls, "p": puts, "ab": ab,
               "long_gamma": None, "short_gamma": None, "coi": None, "poi": None}
        local_state, local_oi = state[c][active], gex_oi[c][active]
        if np.abs(local_state).max() > 0:
            row["long_gamma"], row["short_gamma"] = float(local_ks[np.argmax(local_state)]), float(local_ks[np.argmin(local_state)])
        if np.abs(local_oi).max() > 0:
            row["coi"], row["poi"] = float(local_ks[np.argmax(local_oi)]), float(local_ks[np.argmin(local_oi)])
        # NQ keeps all ranked-strike evidence: clipping at ±110 points could omit C1/C2
        # and make the live strength/debounce proof unknowable. ES wire values stay unchanged.
        near = active & (gex_vol[c] != 0)
        if underlying == "SPXW":
            near &= np.abs(ks - sp) <= 150.0
        row["gex_vol"] = [[float(k_), round(float(v), 2)] for k_, v in zip(ks[near], gex_vol[c][near])]
        rows.append(row)
    return rows


def magnitude(profile: list, level) -> float:
    """|volume GEX| at the strike nearest a level (0 when none within 15 points): the trail's intensity."""
    if level is None or not profile:
        return 0.0
    k, v = min(profile, key=lambda item: abs(item[0] - level))
    return round(abs(float(v)), 1) if abs(k - level) <= 15.0 else 0.0


def profile(row: dict, underlying: str = "SPXW") -> list:
    families.get(underlying)
    return [[k, v] for k, v in row.get("gex_vol", [])
            if underlying == "NDXP" or abs(k - row["spot"]) <= PROFILE_WINDOW]


def flat(row: dict) -> list:
    """One row in COLUMNS order."""
    def at(values: list, n: int):
        return values[n] if n < len(values) else None
    return ([row["ts"], row["spot"], row.get("zero_gamma"), row.get("long_gamma"), row.get("short_gamma"),
             row.get("em"), row.get("coi"), row.get("poi")]
            + [at(row.get("c", []), n) for n in range(6)] + [at(row.get("p", []), n) for n in range(6)]
            + [at(row.get("ab", []), n) for n in range(3)]
            + [magnitude(row.get("gex_vol", []), v) for v in (row.get("zero_gamma"), row.get("long_gamma"), row.get("short_gamma"),
                                                               at(row.get("c", []), 0), at(row.get("p", []), 0))])
