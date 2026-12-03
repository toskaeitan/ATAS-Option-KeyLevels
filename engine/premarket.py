"""Prior-session volume-GEX reference for the upcoming option expiry."""
from __future__ import annotations

import asyncio
from contextlib import aclosing
import csv
from datetime import date, datetime, timedelta
from functools import partial
import json
import logging
from pathlib import Path
import tempfile
import threading
import time

import numpy as np

import core
from theta_history import _ID, _QUOTE, _epoch_ns, _identity

_EOD = (*_ID, "created", "volume", "last_trade")
_INTEREST = (*_ID, "timestamp", "open_interest")
_RETRY_SECONDS = 60
_OI_RETRY_SECONDS = 300
_LOOKBACK_SESSIONS = 5


def target_day(now: datetime) -> str:
    ny = now.astimezone(core.NEW_YORK)
    day = ny.date() + timedelta(days=ny.hour >= 16)
    while day.weekday() >= 5:
        day += timedelta(days=1)
    return day.isoformat()


def report_pending(ny: datetime) -> bool:
    # Theta generates its national EOD report at 17:15 ET. Leave time for publication.
    return ny.weekday() < 5 and (16, 0) <= (ny.hour, ny.minute) < (17, 30)


def recent_days(latest: str) -> tuple[str, ...]:
    days = []
    day = date.fromisoformat(latest)
    while len(days) < _LOOKBACK_SESSIONS:
        if day.weekday() < 5:
            days.append(day.isoformat())
        day -= timedelta(days=1)
    return tuple(days)


class PremarketBrief:
    """One snapshot per target session. Multiple charts share a single REST job."""

    def __init__(self, history, reference_spot=None, now=partial(datetime.now, core.NEW_YORK), cache=None):
        self.history = history
        self.reference_spot = reference_spot
        self.now = now
        self.cache = cache
        self.lock = threading.Lock()
        self.bodies = {}
        self.retry_at = {}
        self.running = False
        self._chain_probe = {}
        self._interest = {}
        self._last_model = None

    def get(self, day, recent):
        recent = set(recent)
        with self.lock:
            for old in (self.bodies.keys() | self.retry_at.keys()) - recent:
                self.bodies.pop(old, None)
                self.retry_at.pop(old, None)
            for old in self._chain_probe.keys() - recent:
                self._chain_probe.pop(old)
            for key in tuple(self._interest):
                if key[0] not in recent:
                    self._interest.pop(key)
            body = self.bodies.get(day)
            needs_refresh = body is None or 0 < body.get("refresh_at", 0) <= self.now().timestamp()
            if needs_refresh and not self.running and time.monotonic() >= self.retry_at.get(day, 0):
                self.running = True
                threading.Thread(target=self._load, args=(day,), daemon=True).start()
            return body or {"state": "waiting"}

    def _load(self, day):
        try:
            body = self.load(day)
            with self.lock:
                self.bodies[day] = body
                self.retry_at.pop(day, None)
        except Exception as exc:
            logging.getLogger("atas-gex").info("premarket %s %s: %s", self.history.family.underlying, day, exc)
            with self.lock:
                self.retry_at[day] = time.monotonic() + _RETRY_SECONDS
        finally:
            with self.lock:
                self.running = False

    def load(self, day: str) -> dict:
        return asyncio.run(self._fetch(date.fromisoformat(day)))

    async def _confirmed_closed(self, http, day: date) -> bool:
        hist = self.history
        params = {"date": day.strftime("%Y%m%d"), "format": "csv"}
        async with hist._slot(), http.get(hist.rest + "/v3/calendar/on_date", params=params,
                                          allow_redirects=False) as response:
            if response.status != 200:
                return False
            records = list(csv.DictReader((await response.text()).splitlines()))
            return len(records) == 1 and records[0].get("type") == "full_close"

    async def _opening_interest(self, http, params, day, expiry):
        start = core.ny_ns(day, "00:00")
        publication = core.ny_ns(day, "06:30")
        opening = core.ny_ns(day, "09:30")
        now = int(self.now().timestamp()) * core.NS
        if now < publication:
            return {}, publication // core.NS
        cutoff = min(opening, now)
        records = {}
        hist = self.history
        query = {**params, "date": day.replace("-", "")}
        try:
            async with aclosing(hist._rows(http, "history/open_interest", query, _INTEREST)) as rows:
                async for row in rows:
                    symbol = _identity(row[:4])
                    stamp, count = _epoch_ns(row[4]), int(row[5])
                    if (symbol[:2] == (hist.family.underlying, expiry) and start <= stamp <= cutoff
                            and count >= 0 and stamp >= records.get(symbol, (0, 0))[0]):
                        records[symbol] = stamp, count
        except (TimeoutError, RuntimeError, OSError) as exc:
            records.clear()
            logging.getLogger("atas-gex").info("premarket open interest %s: %s", day, exc)
        # Each response can omit contracts already published in an earlier poll.
        with self.lock:
            known = self._interest.setdefault((day, expiry), {})
            for symbol, record in records.items():
                if record[0] >= known.get(symbol, (0, 0))[0]:
                    known[symbol] = record
            records = {symbol: record for symbol, record in known.items() if record[0] <= cutoff}
        retry = min(now // core.NS + _OI_RETRY_SECONDS, opening // core.NS) if now < opening else 0
        return records, retry

    def _saved_chain(self, day):
        if self.cache is None:
            return None
        root = self.history.family.underlying
        try:
            body = json.loads((self.cache / f"{day}.json").read_text())
            source, expiry = date.fromisoformat(body["source"]), date.fromisoformat(body["expiry"])
            cut = int(body["cut"])
            if (body["root"] != root or body["day"] != day.isoformat() or not source < day <= expiry
                    or source != datetime.fromtimestamp(cut // core.NS, core.NEW_YORK).date()):
                return None
            expiry_code = int(expiry.strftime("%Y%m%d"))
            quotes, volume = {}, {}
            for strike, side, mid, count in body["contracts"]:
                key = root, expiry_code, int(strike), side
                if strike <= 0 or side not in ("C", "P") or count < 0:
                    return None
                quotes[key] = np.nan if mid is None else float(mid)
                volume[key] = int(count)
            return source, expiry, cut, quotes, volume
        except (OSError, ValueError, TypeError, KeyError, OverflowError):
            return None

    def _save_chain(self, day, source, expiry, cut, quotes, volume):
        if self.cache is None:
            return
        payload = {"root": self.history.family.underlying, "day": day.isoformat(), "source": source.isoformat(),
                   "expiry": expiry.isoformat(), "cut": cut, "contracts": [
                       [s[2], s[3], mid if np.isfinite(mid) else None, volume.get(s, 0)] for s, mid in quotes.items()]}
        try:
            self.cache.mkdir(mode=0o700, parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(mode="w", dir=self.cache, delete=False) as staged:
                temporary = Path(staged.name)
                try:
                    json.dump(payload, staged, separators=(",", ":"), allow_nan=False)
                    staged.flush()
                    temporary.replace(self.cache / f"{day}.json")
                finally:
                    temporary.unlink(missing_ok=True)
            for old in sorted(self.cache.glob("20??-??-??.json"))[:-10]:
                old.unlink(missing_ok=True)
        except OSError as exc:
            logging.getLogger("atas-gex").warning("premarket checkpoint %s: %s", day, exc)

    def _chain_is_stable(self, day, source, quotes, volume, cut=None):
        ny = self.now().astimezone(core.NEW_YORK)
        target = day.isoformat()
        if day != ny.date() and target != target_day(ny):
            return True
        # The report may contain only some rows after publication and during the midnight handoff.
        # The retry interval separates observations before the chain is saved.
        signature = (
            source, cut,
            tuple(sorted((key, mid if np.isfinite(mid) else None) for key, mid in quotes.items())),
            tuple(sorted(volume.items())),
        )
        with self.lock:
            if self._chain_probe.get(target) == signature:
                self._chain_probe.pop(target)
                return True
            self._chain_probe[target] = signature
            return False

    async def _snapshot(self, http, day, source, expiry, cut, quotes, volume, *, save=False):
        root = self.history.family.underlying
        scale = self.history.family.scale
        expiry_text = expiry.isoformat()
        result = _levels(quotes, volume, cut, core.ny_ns(expiry_text, "16:00"), scale,
                         include_model_inputs=root == "NDXP")
        if result is None:
            return None
        if save:
            if not self._chain_is_stable(day, source, quotes, volume, cut):
                raise LookupError(f"{source.isoformat()} 的期权链正在补齐")
            self._save_chain(day, source, expiry, cut, quotes, volume)
        source_day = source.isoformat()
        if root == "NDXP":
            strike, calls, mid, spot, years, expiry_ns = result.pop("model_inputs")
            params = {"expiration": expiry_text, "strike": "*", "right": "both"}
            interest, refresh = await self._opening_interest(http, params, day.isoformat(), int(expiry.strftime("%Y%m%d")))
            reference = self.reference_spot(source_day, cut) if self.reference_spot else None
            inputs = (day, expiry, cut, reference, tuple(
                (key, value if np.isfinite(value) else None, volume.get(key, 0)) for key, value in quotes.items()),
                tuple(sorted(interest.items())))
            cached_model = self._last_model
            if cached_model is None or cached_model[0] != inputs:
                estimate = _gamma_model(day, expiry_ns, cut, spot, strike, calls, mid, years, list(quotes), volume,
                                        interest, reference, scale)
                cached_model = self._last_model = inputs, estimate
            result["zero_gamma_estimate"] = cached_model[1]
            if refresh:
                result["refresh_at"] = refresh
        return {"state": "ready", "expiry": expiry_text, "source_day": source_day, "cut": cut // core.NS, **result}

    async def _fetch(self, day):
        hist = self.history
        root = hist.family.underlying
        async with hist.client() as http:
            cached = self._saved_chain(day)
            if cached is not None:
                result = await self._snapshot(http, day, *cached)
                if result is not None:
                    return result
            candidates = [date.fromisoformat(expiry) async for symbol, expiry in
                          hist._rows(http, "list/expirations", {}, ("symbol", "expiration")) if symbol == root]
            expiry = min((d for d in candidates if d >= day), default=None)
            if expiry is None:
                raise LookupError("未找到仍有效的期权合约")
            expiry_text = expiry.isoformat()
            expiry_code = int(expiry.strftime("%Y%m%d"))
            params = {"expiration": expiry_text, "strike": "*", "right": "both"}
            for offset in range(1, 8):
                prior = day - timedelta(days=offset)
                if prior.weekday() >= 5:
                    continue
                source = prior.isoformat()
                volume = {}
                last_trade = 0
                query = {**params, "start_date": source, "end_date": source}
                async with aclosing(hist._rows(http, "history/eod", query, _EOD)) as rows:
                    async for row in rows:
                        symbol = _identity(row[:4])
                        if symbol[:2] == (root, expiry_code) and row[4].startswith(source + "T"):
                            contracts = int(row[5])
                            volume[symbol] = contracts
                            if contracts > 0 and row[6].startswith(source + "T"):
                                last_trade = max(last_trade, _epoch_ns(row[6]))
                if any(n > 0 for n in volume.values()):
                    break
                # Empty option data is only sufficient to skip a confirmed regular-session holiday.
                if not await self._confirmed_closed(http, prior):
                    raise LookupError(f"{source} 期权收盘成交暂未返回")
            else:
                raise LookupError("未找到上一交易日成交")

            # The interval endpoint can carry a quote forward after a shortened session.
            # The exchange's 13:00 cash close has an options tail through 13:15.
            early_close = core.ny_ns(source, "12:59") <= last_trade < core.ny_ns(source, "13:16")
            for clock in (("12:59:00",) if early_close else ("15:59:00", "12:59:00")):
                cut = core.ny_ns(source, clock)
                quotes = {}
                query = {**params, "date": prior.strftime("%Y%m%d"), "interval": "1m",
                         "start_time": clock + ".000", "end_time": clock + ".000"}
                async with aclosing(hist._rows(http, "history/quote", query, _QUOTE)) as rows:
                    async for row in rows:
                        symbol = _identity(row[:4])
                        if symbol[:2] == (root, expiry_code) and _epoch_ns(row[4]) == cut:
                            bid, ask = float(row[5]), float(row[6])
                            quotes[symbol] = (bid + ask) / 2 if 0 < bid <= ask else np.nan
                result = await self._snapshot(http, day, prior, expiry, cut, quotes, volume, save=True)
                if result is not None:
                    return result
            raise LookupError("未取得有效的收盘报价和成交分布")


def _levels(quotes, volume, cut, expiry, scale, *, include_model_inputs=False):
    if not quotes:
        return None
    symbols = list(quotes)
    strike = np.array([s[2] / 1000 for s in symbols])
    calls = np.array([s[3] == "C" for s in symbols])
    mid = np.array([quotes[s] for s in symbols])
    spot = float(core._parity_spot(mid[None, :], strike, calls)[0])
    if not np.isfinite(spot) or spot <= 0:
        return None
    years = (expiry - cut) / core.NS / core.YEAR_SECONDS
    iv = core._other_leg(core._checked_iv(mid, spot, strike, years, calls)[None, :], strike)[0]
    iv = iv.astype(np.float32).astype(float)
    valid = np.isfinite(iv)
    nu = np.where(valid, iv, 1.0) * np.sqrt(years)
    d1 = np.log(spot / strike) / nu + nu * 0.5
    gamma = np.where(valid, np.exp(-0.5 * d1 * d1) / (core.SQRT_2PI * spot * nu), 0.0)
    weights = np.array([volume.get(s, 0) for s in symbols]) * np.where(calls, 1, -1)
    weighted = weights * gamma
    strikes, index = np.unique(strike, return_inverse=True)
    values = np.bincount(index, weights=weighted) * spot * spot * core.SCALE
    active = np.abs(strikes - spot) <= core.STRIKE_WINDOW * scale
    strikes, values = strikes[active], values[active]
    positive, negative, _ = core._ranked(strikes, values)
    if not positive or not negative:
        return None

    def pairs(ranks):
        return [[strike, float(abs(values[np.searchsorted(strikes, strike)]))] for strike in ranks[:2]]

    bars = [[float(strike), float(value)] for strike, value in zip(strikes, values) if value != 0]
    result = {"spot": round(spot, 2), "calls": pairs(positive), "puts": pairs(negative),
              "profile": {"ts": cut // core.NS, "bars": bars}}
    if include_model_inputs:
        result["model_inputs"] = strike, calls, mid, spot, years, expiry
    return result


def _gamma_model(day, expiry, cut, spot, strike, calls, mid, years, symbols, volume, interest, reference, scale):
    if reference is not None and np.isfinite(reference) and reference > 0:
        nearby = np.abs(strike - reference) <= 200 * scale
        verified = float(core._parity_spot(mid[None, nearby], strike[nearby], calls[nearby])[0]) if nearby.any() else np.nan
        spot = verified if np.isfinite(verified) and abs(verified - reference) <= 25 * scale else reference
    iv = core._other_leg(
        core._checked_iv(mid, spot, strike, max(years, core.DAY_YEARS), calls)[None, :], strike)[0]
    iv = iv.astype(np.float32).astype(float)
    traded = np.array([volume.get(s, 0) for s in symbols], dtype=float)
    open_interest = np.array([interest.get(s, (0, 0))[1] for s in symbols], dtype=float)
    return _zero_gamma_estimate(day, expiry, cut, spot, strike, iv, np.where(calls, 1, -1), traded, open_interest,
                                max((stamp for stamp, _ in interest.values()), default=0), scale)


def _zero_gamma_estimate(day, expiry, cut, spot, strike, iv, sign, volume, interest, interest_at, scale):
    """Reprice the prior chain at each forecast cut, only using published OI."""
    start = core.ny_ns((day - timedelta(days=1)).isoformat(), "18:00")
    end = core.ny_ns(day.isoformat(), "09:30")
    active = (np.isfinite(iv) & (iv > 0) & ((volume > 0) | (interest > 0))
              & (np.abs(strike - spot) <= core.STRIKE_WINDOW * scale))
    strike, iv, sign, volume, interest = (a[active] for a in (strike, iv, sign, volume, interest))
    # The chart accepts futures-implied spot within 800 NDX points of the frozen spot.
    # Search twice that far so distant crossings can remain visible as references.
    radius = 400.0 * scale
    grid = np.arange(np.floor(spot) - radius, np.floor(spot) + radius + 4, 4.0)

    def normalize(weights):
        total = weights.sum()
        return weights / total if total > 0 else weights

    def prepare(weights):
        if not (np.any(weights > 0) and np.any(weights < 0)):
            return None
        selected = weights != 0
        sigma = iv[selected]
        # The common positive gamma factor does not affect the crossing.
        return np.log(grid[:, None] / strike[None, selected]), sigma, weights[selected] / sigma

    volume = normalize(volume)
    volume_only = prepare(volume * sign)
    blended = prepare((volume + normalize(interest)) * sign) if interest_at else None

    def roots(ts):
        remaining = (expiry - ts) / core.NS / core.YEAR_SECONDS
        model = blended if interest_at and ts >= interest_at else volume_only
        if remaining <= 0 or model is None:
            return []
        log_moneyness, sigma, weights = model
        nu = sigma * np.sqrt(remaining)
        exponent = -0.5 * (log_moneyness / nu + 0.5 * nu) ** 2
        # Rescale each candidate spot by a positive factor so deep out-of-money tails cannot underflow to false zeros.
        np.exp(exponent - exponent.max(axis=1, keepdims=True), out=exponent)
        values = np.sum(exponent * weights, axis=1)
        nonzero = np.flatnonzero(values)
        changes = np.signbit(values[nonzero[:-1]]) != np.signbit(values[nonzero[1:]])
        left, right = nonzero[:-1][changes], nonzero[1:][changes]
        crosses = np.where(right - left == 1,
                           grid[left] - values[left] * (grid[right] - grid[left]) / (values[right] - values[left]),
                           (grid[left] + grid[right]) / 2)
        return np.unique(np.round(crosses, 2)).tolist()

    return {"start": start // core.NS, "spot": round(spot, 2), "close_roots": roots(cut),
            "roots": [roots(ts) for ts in range(start, end + 1, core.MINUTE)]}
