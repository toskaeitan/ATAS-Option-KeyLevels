"""Massive OPRA input for the existing key-level calculation."""
from __future__ import annotations

import asyncio
from datetime import date, timedelta
import json
import math
import time
from urllib.parse import parse_qsl, unquote, urlsplit

import numpy as np

import core
import families
import feed
from paired_session import (PairedOptionSession, QUOTE_LAG, Q_TYPES, T_TYPES,
                            SubscriptionLimit, contract_columns, merge_columns)

REST = "https://api.massive.com"
WS = "wss://socket.massive.com"
QUOTE_LIMIT = 1000
REST_CONCURRENCY = 12
ROOT_INDEX = {"SPXW": "SPX", "NDXP": "NDX"}


def shard_tickers(tickers, limit):
    if not 1 <= limit <= QUOTE_LIMIT:
        raise ValueError("Massive 盘口每条连接的合约上限必须在 1 至 1000")
    return [tickers[i:i + limit] for i in range(0, len(tickers), limit)]


def ack_topics(message):
    prefix = "subscribed to: "
    detail = message.get("message", "")
    if message.get("status") != "success" or not detail.lower().startswith(prefix):
        return set()
    return {part.strip() for part in detail[len(prefix):].split(",")}


def contract_table(day, root, rows, oi=None):
    by_ticker = {}
    for row in rows:
        d = row.get("details", row)
        symbol, expiration = d.get("ticker", ""), d.get("expiration_date", "")
        kind, strike = d.get("contract_type"), d.get("strike_price")
        try:
            series = date.fromisoformat(expiration).strftime("%y%m%d")
        except (ValueError, TypeError):
            continue
        if (expiration >= day and symbol.startswith("O:" + root + series)
                and kind in ("call", "put") and isinstance(strike, (float, int))
                and math.isfinite(strike) and strike > 0):
            by_ticker[symbol] = (expiration, float(strike), kind == "call", row.get("open_interest"))
    if not by_ticker:
        raise LookupError(f"{day}: Massive 没有 {root} 合约定义")
    nearest = min(row[0] for row in by_ticker.values())
    tickers = sorted(s for s, row in by_ticker.items() if row[0] == nearest)
    strikes, calls, latest_oi = zip(*(by_ticker[s][1:] for s in tickers))
    interest = [oi.get(s) for s in tickers] if oi is not None else latest_oi
    return {"instrument_id": np.arange(1, 1 + len(tickers), dtype=np.int64), "raw_symbol": tickers,
            "strike": np.array(strikes), "is_call": np.array(calls), "expiry_ns": core.ny_ns(nearest, "16:00"),
            "oi": np.array([v if isinstance(v, (int, float)) and math.isfinite(v) and v >= 0
                            else 0 for v in interest], dtype=float),
            "has_oi": any(isinstance(v, (int, float)) and math.isfinite(v) and v >= 0 for v in interest),
            "cost": 0.0}


def validate_origin(url, scheme):
    p = urlsplit(url)
    if p.scheme != scheme or not p.hostname or p.username or p.password or p.query or p.fragment:
        raise ValueError(f"Massive 地址必须使用 {scheme} 且不含凭证")
    return url.rstrip("/")


class MassiveHistorical:
    def __init__(self, key, underlying, rest=REST):
        self.key = key
        self.family = families.get(underlying)
        self.rest = validate_origin(rest, "https")
        self.spent = 0.0

    @property
    def http_headers(self):
        return {"Authorization": "Bearer " + self.key}

    def available_end_ns(self):
        # Entitled Massive trades/quotes REST fronts the live feed, with a small publication margin.
        return time.time_ns() - QUOTE_LAG * core.NS

    async def get(self, http, path, params):
        from aiohttp import ClientConnectionError
        for attempt in range(4):
            wait = attempt + 1
            try:
                async with http.get(self.rest + path, params=params, headers=self.http_headers,
                                    allow_redirects=False) as response:
                    if response.status == 200:
                        body = await response.json()
                        if body.get("status") in ("ERROR", "NOT_AUTHORIZED"):
                            raise RuntimeError(f"Massive REST {path}: " + feed.redact(body.get("error") or body.get("message"), self.key))
                        return body
                    if response.status not in (429, 500, 502, 503, 504) or attempt == 3:
                        raise RuntimeError(f"Massive REST {response.status} ({path})")
                    value = response.headers.get("Retry-After", "")
                    if value.isdecimal():
                        wait = min(30, max(wait, int(value)))
            except (ClientConnectionError, TimeoutError):
                if attempt == 3:
                    raise
            await asyncio.sleep(wait)

    async def pages(self, http, path, params):
        cursor_urls = set()
        while True:
            data = await self.get(http, path, params)
            rows = data.get("results", [])
            if not isinstance(rows, list):
                raise RuntimeError("Massive REST 返回的结果不是列表")
            yield rows
            next_url = data.get("next_url")
            if not next_url:
                return
            parsed = urlsplit(next_url)
            if unquote(parsed.path) != path or not parsed.query or next_url in cursor_urls:
                raise RuntimeError("Massive REST 返回了无效分页地址")
            cursor_urls.add(next_url)
            params = {k: v for k, v in parse_qsl(parsed.query) if k.lower() not in ("apikey", "api_key")}

    async def rows(self, http, path, params):
        return [row async for page in self.pages(http, path, params) for row in page]

    async def _contracts(self, http, day):
        root = self.family.underlying
        end = root[:-1] + chr(ord(root[-1]) + 1)
        params = {"ticker.gte": "O:" + root, "ticker.lt": "O:" + end}
        today = feed.today_ny()
        for offset in range(8):
            expiry = (date.fromisoformat(day) + timedelta(days=offset)).isoformat()
            args = {**params, "expiration_date": expiry}
            if day == today:
                chain = await self.rows(http, "/v3/snapshot/options/I:" + ROOT_INDEX[root], {**args, "limit": 250})
                if chain:
                    return contract_table(day, root, chain)
                continue
            chain = await self.rows(http, "/v3/reference/options/contracts", {**args, "as_of": day, "limit": 1000})
            if not chain:
                chain = await self.rows(http, "/v3/reference/options/contracts",
                                        {**args, "as_of": day, "expired": "true", "limit": 1000})
            if chain:
                oi = {}
                for lag in range(1, 8):
                    prior = (date.fromisoformat(day) - timedelta(days=lag))
                    if prior.weekday() >= 5:
                        continue
                    interest = await self.rows(http, "/options/v1/open-interest",
                        {"root": root, "date": prior.isoformat(), "expiration_date": expiry, "limit": 1000})
                    if interest:
                        oi = {r["ticker"]: r["open_interest"] for r in interest}
                        break
                return contract_table(day, root, chain, oi)
        raise LookupError(f"{day}: Massive 没有 {root} 最近到期合约")

    def contracts(self, day, _until_ns):
        async def work():
            async with self.client() as http:
                return await self._contracts(http, day)
        return asyncio.run(work())

    @staticmethod
    def client():
        from aiohttp import ClientSession, ClientTimeout, TCPConnector, TraceConfig

        async def no_redirect(_session, _context, _params):
            raise RuntimeError("Massive API 不接受重定向")

        trace = TraceConfig()
        trace.on_request_redirect.append(no_redirect)
        return ClientSession(timeout=ClientTimeout(total=25), connector=TCPConnector(limit=REST_CONCURRENCY),
                             trust_env=True, trace_configs=[trace])

    async def _quote_rows(self, http, ticker, params):
        q = []
        async for page in self.pages(http, "/v3/quotes/" + ticker, params):
            q.extend((int(r["sip_timestamp"]), float(r["bid_price"]), float(r["ask_price"]))
                     for r in page if r.get("bid_price") is not None and r.get("ask_price") is not None)
        return q

    async def _trade_rows(self, http, ticker, params):
        t = []
        async for page in self.pages(http, "/v3/trades/" + ticker, params):
            t.extend((int(r["sip_timestamp"]), float(r["price"]), float(r["size"])) for r in page)
        return t

    async def session_range(self, http, day, c, start, end):
        if end <= start:
            return merge_columns([], Q_TYPES), merge_columns([], T_TYPES), {}
        open_ns = core.ny_ns(day, "09:30")
        params = {"timestamp.gt": start, "timestamp.lte": end, "sort": "timestamp", "order": "asc", "limit": 50000}
        gate = asyncio.Semaphore(REST_CONCURRENCY)
        async def get_ticker(iid, ticker):
            async with gate:
                q = await self._quote_rows(http, ticker, params)
                t = await self._trade_rows(http, ticker, params)
                qc, tc = contract_columns(open_ns, int(iid), q, t)
                return qc, tc, (q[-1] if q else None)
        tasks = [asyncio.create_task(get_ticker(i, s)) for i, s in zip(c["instrument_id"], c["raw_symbol"])]
        try:
            results = await asyncio.gather(*tasks)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
        last_quotes = {s:r[2] for s, r in zip(c["raw_symbol"], results) if r[2] is not None}
        return merge_columns([r[0] for r in results], Q_TYPES), merge_columns([r[1] for r in results], T_TYPES), last_quotes

    def day_tables(self, day):
        async def work():
            async with self.client() as http:
                c = await self._contracts(http, day)
                q, t, _ = await self.session_range(http, day, c, core.ny_ns(day, "09:30"), core.ny_ns(day, "16:00"))
            tables = core.Tables(c["instrument_id"], c["strike"], c["is_call"], c["expiry_ns"], c["oi"], *q, *t)
            return tables, {"contracts": len(c["instrument_id"]), "has_oi": c["has_oi"],
                            "trades": len(t[0]), "quotes": len(q[0]), "estimated_cost_usd": 0.0,
                            "provider": "massive", **feed.coverage(tables, day, self.family.underlying)}
        return asyncio.run(work())


class MassiveSession(PairedOptionSession):
    """Buffer both Massive channels while REST fills the gap to subscription time."""

    provider_name = "Massive"

    def __init__(self, key, day, contracts, historical, ws=WS, quote_limit=QUOTE_LIMIT):
        self.ws = validate_origin(ws, "wss") + "/options"
        self.shards = shard_tickers(contracts["raw_symbol"], quote_limit)
        super().__init__(key, day, contracts, historical, len(self.shards))

    async def _socket(self, http, tickers, ready):
        from aiohttp import WSMsgType
        async with http.ws_connect(self.ws, heartbeat=15, max_msg_size=16 * 1024 * 1024) as ws:
            await ws.send_json({"action": "auth", "params": self.key})

            async def receive():
                frame = await ws.receive()
                if frame.type != WSMsgType.TEXT:
                    reason = feed.redact(frame.extra, self.key) if frame.type == WSMsgType.CLOSE else ""
                    raise RuntimeError(f"Massive WebSocket 已断开 ({frame.type.name}) {reason}")
                decoded = json.loads(frame.data)
                for event in decoded if isinstance(decoded, list) else [decoded]:
                    if event.get("ev") == "status" and event.get("status") not in (
                            "success", "connected", "auth_success"):
                        status, message = event.get("status", ""), event.get("message", "")
                        detail = feed.redact(f"{status} {message}", self.key)
                        if status in ("max_connections", "auth_failed") or "subscription limit reached" in detail.lower():
                            raise SubscriptionLimit("Massive WebSocket: " + detail)
                        raise RuntimeError("Massive WebSocket: " + detail)
                    self._market(event)
                self.last_message = time.monotonic()
                return decoded if isinstance(decoded, list) else [decoded]

            async with asyncio.timeout(15):
                while not any(m.get("status") == "auth_success" for m in await receive()):
                    pass
            for batch in shard_tickers(tickers, 50):
                remaining = {channel + "." + ticker for ticker in batch for channel in ("T", "Q")}
                await ws.send_json({"action": "subscribe", "params": ",".join(sorted(remaining))})
                async with asyncio.timeout(12):
                    while remaining:
                        for event in await receive():
                            remaining -= ack_topics(event)
            self._acked += 1
            ready.set()
            while True:
                await receive()

    async def _serve(self):
        self.loop, self.task = asyncio.get_running_loop(), asyncio.current_task()
        shards = self.shards if time.time_ns() < self.close_ns + QUOTE_LAG * core.NS else []
        async with self.historical.client() as http:
            readiness = [asyncio.Event() for _ in shards]
            tasks = [asyncio.create_task(self._socket(http, symbols, ready))
                     for symbols, ready in zip(shards, readiness)]
            tasks.append(asyncio.create_task(self._cuts(http, readiness)))
            try:
                await asyncio.gather(*tasks)
            finally:
                for task in tasks:
                    task.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)
