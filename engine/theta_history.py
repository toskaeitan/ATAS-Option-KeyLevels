"""Theta Terminal v3 historical OPRA input for the existing key-level calculation."""
from __future__ import annotations

from array import array
import asyncio
from contextlib import aclosing, asynccontextmanager
import csv
from datetime import date, datetime
from decimal import Decimal
from ipaddress import ip_address
import math
import threading
import time
from urllib.parse import urlsplit

import numpy as np

import core
import families
import feed

REST = "http://127.0.0.1:25503"
REST_CONCURRENCY = 4
REST_LAG = 5
_ROOT = "/v3/option/"
_ID = ("symbol", "expiration", "strike", "right")
_QUOTE = (*_ID, "timestamp", "bid", "ask")
_TRADE = (*_ID, "trade_timestamp", "quote_timestamp", "price", "size", "bid", "ask")


def validate_origin(url: str, scheme: str) -> str:
    """Allow plaintext Terminal addresses on loopback and require TLS remotely."""
    parsed = urlsplit(url)
    host = parsed.hostname
    if (parsed.scheme not in (scheme, scheme + "s") or not host or parsed.username is not None
            or "?" in url or "#" in url or "\\" in url or any(ord(ch) <= 32 for ch in url)):
        raise ValueError("ThetaData 地址无效，且不得包含凭证、查询参数或片段")
    _ = parsed.port  # Reject malformed or out-of-range ports before connecting.
    try:
        loopback = ip_address(host).is_loopback
    except ValueError:
        loopback = host == "localhost"
    if parsed.scheme == scheme and not loopback:
        raise ValueError("ThetaData 远程地址必须使用 TLS")
    return url.rstrip("/")


def _epoch_ns(value: str) -> int:
    stamp = datetime.fromisoformat(value)
    if stamp.tzinfo is None:
        stamp = stamp.replace(tzinfo=core.NEW_YORK)
    return int(stamp.timestamp()) * core.NS + stamp.microsecond * 1000


def _clock(ns: int) -> str:
    seconds, fraction = divmod(ns, core.NS)
    return datetime.fromtimestamp(seconds, core.NEW_YORK).strftime("%H:%M:%S") + f".{fraction // 1_000_000:03}"


def _strike(value: str) -> int:
    mills = Decimal(value) * 1000
    if not mills.is_finite() or mills <= 0 or mills != int(mills):
        raise ValueError("ThetaData 行权价格式无效")
    return int(mills)


def _identity(fields) -> tuple[str, int, int, str]:
    root, expiration, strike, right = fields
    side = {"CALL": "C", "PUT": "P", "C": "C", "P": "P"}[right.upper()]
    return root, int(expiration.replace("-", "")), _strike(strike), side


class _RequestTooLarge(RuntimeError):
    pass


class ThetaHistorical:
    def __init__(self, rest: str, underlying: str, limiter: threading.BoundedSemaphore):
        self.rest = validate_origin(rest, "http")
        if urlsplit(self.rest).path:
            raise ValueError("ThetaData REST 地址不得包含路径")
        self.family = families.get(underlying)
        self.limiter = limiter
        self.spent = 0.0

    def available_end_ns(self) -> int:
        # A publication margin for current-day REST; the Terminal has no OPRA range watermark.
        return time.time_ns() - REST_LAG * core.NS

    def regular_cuts(self, day: str) -> int:
        """Only the exchange calendar can establish a shorter regular session."""
        async def work():
            params = {"date": day.replace("-", ""), "format": "csv"}
            async with self.client() as http, self._slot(), http.get(
                    self.rest + "/v3/calendar/on_date", params=params, allow_redirects=False) as response:
                if response.status == 200:
                    rows = list(csv.DictReader((await response.text()).splitlines()))
                    if len(rows) == 1 and rows[0].get("type") == "early_close":
                        start = core.ny_ns(day, "09:30")
                        return (core.ny_ns(day, rows[0]["close"]) - start) // core.MINUTE - 1
            return core.MINUTES

        try:
            return asyncio.run(work())
        except (OSError, ValueError, KeyError, TimeoutError):
            return core.MINUTES

    @staticmethod
    def client():
        from aiohttp import ClientSession, ClientTimeout

        return ClientSession(timeout=ClientTimeout(total=120, sock_connect=10, sock_read=30))

    @asynccontextmanager
    async def _slot(self):
        # Requests also run on independent event loops owned by the two families' backfill workers.
        while not self.limiter.acquire(blocking=False):
            await asyncio.sleep(0.05)
        try:
            yield
        finally:
            self.limiter.release()

    async def _rows(self, http, path, query, required):
        from aiohttp import ClientConnectionError

        params = {"symbol": self.family.underlying, "format": "csv", **query}
        for attempt in range(3):
            reading = False
            try:
                async with self._slot(), http.get(self.rest + _ROOT + path, params=params,
                                                  allow_redirects=False) as response:
                    if response.status == 472:  # Theta Terminal NO_DATA
                        return
                    if response.status == 570:  # Theta Terminal LARGE_REQUEST
                        raise _RequestTooLarge(f"ThetaData REST 570 ({path})")
                    if response.status == 200:
                        reading = True
                        header = next(csv.reader((await response.content.readline()).decode("utf-8-sig").splitlines()), [])
                        if not set(required).issubset(header):
                            raise RuntimeError(f"ThetaData REST CSV 缺少数据列 ({path})")
                        indices = [header.index(name) for name in required]
                        async for line in response.content:
                            if line.strip():
                                record = next(csv.reader((line.decode("utf-8"),)))
                                if len(record) != len(header):
                                    raise RuntimeError(f"ThetaData REST CSV 行长度无效 ({path})")
                                yield tuple(record[i] for i in indices)
                        return
                    if response.status not in (429, 474, 500, 502, 503, 504, 571) or attempt == 2:
                        raise RuntimeError(f"ThetaData REST {response.status} ({path})")
            except (ClientConnectionError, TimeoutError):
                if reading or attempt == 2:
                    raise
            await asyncio.sleep(attempt + 1)

    async def _contracts(self, http, day, until_ns, *, fetch_interest=True):
        root = self.family.underlying
        earliest = date.fromisoformat(day)
        expirations = {date.fromisoformat(expiry) async for symbol, expiry in
                       self._rows(http, "list/expirations", {}, ("symbol", "expiration")) if symbol == root}
        for expiry in sorted(candidate for candidate in expirations if candidate >= earliest):
            expiry_code = int(expiry.strftime("%Y%m%d"))
            params = {"expiration": expiry_code}
            strikes = {_strike(strike) async for symbol, strike in
                       self._rows(http, "list/strikes", params, ("symbol", "strike")) if symbol == root}
            if strikes:
                break
        else:
            raise LookupError(f"{day}: ThetaData 没有 {root} 最近到期合约")

        symbols = [(root, expiry_code, strike, side) for strike in sorted(strikes) for side in ("C", "P")]
        wanted = set(symbols)
        first = core.ny_ns(day, "00:00")
        cutoff = min(until_ns, core.ny_ns(day, "09:30"))
        interest = {}
        query = {**params, "date": day.replace("-", "")}
        if fetch_interest:
            async with aclosing(self._rows(http, "history/open_interest", query, (*_ID, "timestamp", "open_interest"))) as rows:
                async for row in rows:
                    symbol = _identity(row[:4])
                    if symbol not in wanted:
                        continue
                    stamp, count = _epoch_ns(row[4]), int(row[5])
                    if first <= stamp <= cutoff and count >= 0 and stamp >= interest.get(symbol, (0, 0))[0]:
                        interest[symbol] = stamp, count

        return {"instrument_id": np.arange(1, len(symbols) + 1, dtype=np.int64),
                "raw_symbol": symbols, "strike": np.array([s[2] / 1000 for s in symbols]),
                "is_call": np.array([s[3] == "C" for s in symbols]),
                "expiry_ns": core.ny_ns(expiry.isoformat(), "16:00"),
                "oi": np.array([interest.get(s, (0, 0))[1] for s in symbols], dtype=float),
                "has_oi": bool(interest), "cost": 0.0}

    def contracts(self, day: str, until_ns: int) -> dict:
        async def work():
            async with self.client() as http:
                return await self._contracts(http, day, until_ns)

        return asyncio.run(work())

    async def _market(self, http, path, params, by_symbol, start, end, with_trade):
        columns = [array("q"), array("q"), array("d"), array("d")]
        if with_trade:
            columns += [array("d"), array("d")]
        fields = _TRADE if with_trade else _QUOTE
        ids = {}
        async with aclosing(self._rows(http, path, params, fields)) as rows:
            async for row in rows:
                key = row[:4]
                if key not in ids:
                    ids[key] = by_symbol.get(_identity(key))
                iid = ids[key]
                if iid is None:
                    continue
                stamp = _epoch_ns(row[4])
                if with_trade:
                    if not start < stamp <= end:
                        continue
                    pair, price, size, bid, ask = row[5:]
                    if not pair or _epoch_ns(pair) >= stamp:
                        bid = ask = ""
                    values = (stamp, iid, float(price), float(size), float(bid or "nan"), float(ask or "nan"))
                else:
                    # The interval timestamp is the as-of boundary for its last NBBO.
                    # An unaligned quote timestamp belongs to the next boundary.
                    cut = -(-stamp // core.MINUTE) * core.MINUTE
                    if not start <= cut <= end:
                        continue
                    bid, ask = row[5:]
                    values = (cut, iid, float(bid or "nan"), float(ask or "nan"))
                for column, value in zip(columns, values):
                    column.append(value)
        views = [np.asarray(column) for column in columns]
        order = np.argsort(views[0], kind="stable")
        return [view[order] for view in views]

    async def _range(self, http, path, query, by_symbol, start, end, with_trade, *, start_clock=None):
        from aiohttp import SocketTimeoutError

        params = {**query, "start_time": start_clock or _clock(start), "end_time": _clock(end)}
        try:
            return await self._market(http, path, params, by_symbol, start, end, with_trade)
        except (_RequestTooLarge, SocketTimeoutError):
            # Keep partition boundaries on the same absolute minute grid; the HTTP bounds are inclusive.
            split = (start + end) // (2 * core.MINUTE) * core.MINUTE
            if not start < split < end:
                raise
        before = await self._range(http, path, query, by_symbol, start, split, with_trade, start_clock=start_clock)
        after = await self._range(http, path, query, by_symbol, split, end, with_trade)
        offset = np.searchsorted(after[0], split, side="right") if not with_trade else 0
        return [np.concatenate((left, right[offset:])) for left, right in zip(before, after)]

    async def session_range(self, http, day, contracts, start_ns, end_ns):
        """Minute NBBO and paired trades in (start_ns, end_ns], plus the last quotes at the handoff."""
        open_ns, close_ns = core.ny_ns(day, "09:30"), core.ny_ns(day, "16:00")
        start, end = max(start_ns, open_ns), min(end_ns, close_ns)
        symbols = contracts["raw_symbol"]
        if end <= start or not symbols:
            empty = [np.empty(0, dtype=kind) for kind in (np.int64, np.int64, float, float)]
            return empty, [*empty, np.empty(0), np.empty(0)], {}

        by_symbol = {symbol: int(iid) for symbol, iid in zip(symbols, contracts["instrument_id"])}
        query = {"date": day.replace("-", ""), "expiration": symbols[0][1], "strike": "*", "right": "both"}
        # Theta's same-day time-based pairing can stall on the larger SPXW chain.
        # Use feed order for today's consolidated trades and enforce strict timestamp
        # precedence in _market. Older sessions still use the exclusive timestamp join.
        trade_query = {**query, "exclusive": "true", "use_time_based_trade_quote": "false"}
        tasks = (
            asyncio.create_task(self._range(http, "history/quote", {**query, "interval": "1m"}, by_symbol,
                                            start // core.MINUTE * core.MINUTE, end // core.MINUTE * core.MINUTE, False)),
            asyncio.create_task(self._range(http, "history/trade_quote", trade_query, by_symbol,
                                            start, end, True)),
        )
        try:
            q, t = await asyncio.gather(*tasks)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)

        by_id = {iid: symbol for symbol, iid in by_symbol.items()}
        last = {}
        for idx in range(len(q[0]) - 1, -1, -1):
            symbol = by_id[q[1][idx]]
            if symbol not in last:
                last[symbol] = int(q[0][idx]), float(q[2][idx]), float(q[3][idx])
                if len(last) == len(by_id):
                    break
        offset = np.searchsorted(q[0], start, side="right")
        return [col[offset:] for col in q], t, last

    def day_tables(self, day: str) -> tuple[core.Tables, dict]:
        async def work():
            open_ns, close_ns = core.ny_ns(day, "09:30"), core.ny_ns(day, "16:00")
            async with self.client() as http:
                c = await self._contracts(http, day, open_ns)
                q, t, _ = await self.session_range(http, day, c, open_ns, close_ns)
            tables = core.Tables(c["instrument_id"], c["strike"], c["is_call"], c["expiry_ns"], c["oi"], *q, *t)
            return tables, {"contracts": len(c["instrument_id"]), "has_oi": c["has_oi"],
                            "trades": len(t[0]), "quotes": len(q[0]), "estimated_cost_usd": 0.0,
                            "provider": "thetadata", **feed.coverage(tables, day, self.family.underlying)}

        return asyncio.run(work())
