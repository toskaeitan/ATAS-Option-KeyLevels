"""Causal REST/WebSocket handoff for options feeds delivering trades and NBBO separately."""
from __future__ import annotations

import asyncio
import threading
import time

import numpy as np

import core
import feed

QUOTE_LAG = 5  # seconds allowed for separately delivered trades and NBBO
Q_TYPES = (np.int64, np.int64, float, float)
T_TYPES = (np.int64, np.int64, float, float, float, float)


class SubscriptionLimit(RuntimeError):
    """The upstream rejects the requested coverage for the given account."""


def merge_columns(blocks, types):
    if not blocks:
        return [np.array([], dtype=t) for t in types]
    cols = [np.concatenate(parts, dtype=t) for parts, t in zip(zip(*blocks), types)]
    order = np.argsort(cols[0], kind="stable")
    return [x[order] for x in cols]



def contract_columns(open_ns, iid, quotes, trades):
    """A strict as-of join. Equal timestamps cannot prove that a quote preceded a trade."""
    quotes.sort(key=lambda row: row[0])
    trades.sort(key=lambda row: row[0])
    qt = np.fromiter((r[0] for r in quotes), dtype=np.int64)
    qb = np.fromiter((r[1] for r in quotes), dtype=float)
    qa = np.fromiter((r[2] for r in quotes), dtype=float)
    tt = np.fromiter((r[0] for r in trades), dtype=np.int64)
    tp = np.fromiter((r[1] for r in trades), dtype=float)
    ts = np.fromiter((r[2] for r in trades), dtype=float)
    last_quote = np.searchsorted(qt, tt, side="left") - 1
    valid = last_quote >= 0
    tbid, task = np.full(len(tt), np.nan), np.full(len(tt), np.nan)
    tbid[valid], task[valid] = qb[last_quote[valid]], qa[last_quote[valid]]
    cut = open_ns + (-(-(qt - open_ns) // core.MINUTE)) * core.MINUTE
    keep = (cut > open_ns) & (np.r_[cut[1:] != cut[:-1], True] if len(cut) else np.zeros(0, dtype=bool))
    return ([cut[keep], np.full(keep.sum(), iid, dtype=np.int64), qb[keep], qa[keep]],
            [tt, np.full(len(tt), iid, dtype=np.int64), tp, ts, tbid, task])


class PairedOptionSession(feed.LiveSession):
    provider_name = "OPRA"

    def __init__(self, key, day, contracts, historical, subscription_count):
        super().__init__(key, day, contracts, underlying=historical.family.underlying)
        self.historical = historical
        self.subscription_count = subscription_count
        self.stop_event = threading.Event()
        self.entitlement_rejected = False
        self.task = None
        self.loop = None
        self._sealed = 0
        self._prefix = None
        self._prefix_quotes = {}
        self._quote_blocks = []
        self._trade_blocks = []
        self._acked = 0
        self._pending = {}
        self._last_quotes = {}
        self._previous_cut = self.open_ns
        self._join = self.open_ns
        self._last_market_ns = self.open_ns

    def _new_generation(self):
        with self.lock:
            self._reset()
            self._sealed = self._acked = 0
            self._prefix = None
            self._prefix_quotes = {}
            self._quote_blocks = []
            self._trade_blocks = []
        self._pending = {}
        self._last_quotes = {}
        self._previous_cut = self.open_ns
        self._join = self.open_ns
        self._last_market_ns = self.open_ns

    def _market(self, event):
        tick = event.get("ev")
        symbol = event.get("sym")
        if tick not in ("Q", "T") or symbol not in self.by_symbol or "t" not in event:
            return
        ts = int(event["t"]) * 1_000_000  # WebSocket is milliseconds, REST nanoseconds
        if not self.open_ns < ts <= self.close_ns or ts <= self._join:
            return
        if ts <= self._previous_cut:
            raise RuntimeError(f"{self.provider_name} 行情在切点封存后到达，重新补齐该会话")
        q, t = self._pending.setdefault(symbol, ([], []))
        if tick == "Q":
            q.append((ts, float(event["bp"]), float(event["ap"])))
        else:
            t.append((ts, float(event["p"]), float(event["s"])))
        self._last_market_ns = max(self._last_market_ns, ts)
        self.last_arrival = time.monotonic()

    def _flush_cut(self, cut):
        qs, ts = [], []
        for ticker, (quotes, trades) in list(self._pending.items()):
            q, t = [r for r in quotes if self._join < r[0] <= cut], [r for r in trades if self._join < r[0] <= cut]
            older = self._last_quotes.get(ticker)
            if q:
                self._last_quotes[ticker] = max(reversed(q), key=lambda row: row[0])
            self._pending[ticker] = ([r for r in quotes if r[0] > cut], [r for r in trades if r[0] > cut])
            if self._pending[ticker] == ([], []):
                del self._pending[ticker]
            if not q and not t:
                continue
            qc, tc = contract_columns(self.open_ns, self.by_symbol[ticker], ([older] if older else []) + q, t)
            fresh = qc[0] > self._previous_cut
            if fresh.any():
                qs.append([x[fresh] for x in qc])
            if len(tc[0]):
                ts.append(tc)
        with self.lock:
            self._quote_blocks.append(merge_columns(qs, Q_TYPES))
            self._trade_blocks.append(merge_columns(ts, T_TYPES))
            self._previous_cut = cut
            self.q_max = cut if qs else self.q_max
            self.t_max = cut if ts else self.t_max
            if self._prefix is not None:
                self._sealed = (cut - self.open_ns) // core.MINUTE

    def _handoff_ns(self, now):
        # Match the end of a REST nanosecond interval to a complete WebSocket millisecond.
        return (now // 1_000_000) * 1_000_000 + 999_999

    async def _backfill(self, http):
        self._join = min(self.close_ns, max(self.open_ns, self._handoff_ns(time.time_ns())))
        self._previous_cut = (self._join // core.MINUTE) * core.MINUTE
        await asyncio.sleep(max(0, (self._join - time.time_ns()) / core.NS + QUOTE_LAG)
                            if self._join > self.open_ns else 0)
        q, t, last = await self.historical.session_range(http, self.day, self.c, self.open_ns, self._join)
        with self.lock:
            self._prefix = (q, t)
            self._prefix_quotes = {self.by_symbol[s]: quote for s, quote in last.items()}
            self._sealed = (self._previous_cut - self.open_ns) // core.MINUTE
            self.last_message = time.monotonic()
            self.connected, self.error = True, None

    def _cut_watermark(self, now, streaming):
        due = min(self.close_ns, now - QUOTE_LAG * core.NS)
        if not streaming:
            return due
        last_market = max(self._join, self._last_market_ns)
        if self.open_ns < now <= self.close_ns and now - last_market > 90 * core.NS:
            raise RuntimeError(f"{self.provider_name} 超过 90 秒未收到新行情，重新同步")
        return min(due, self._last_market_ns + QUOTE_LAG * core.NS)

    def _drain_events(self):
        pass  # Providers sharing a socket can drain their thread-safe inbox here.

    async def _cuts(self, http, readiness):
        if readiness:
            async with asyncio.timeout(90):
                await asyncio.gather(*(ready.wait() for ready in readiness))
        # The backfill coroutine sets the handoff before it first yields. Consume quotes and
        # trades concurrently so a late launch never has to skip the minutes spent fetching REST.
        backfill = asyncio.create_task(self._backfill(http))
        await asyncio.sleep(0)
        try:
            while True:
                if backfill.done():
                    await backfill
                self._drain_events()
                ready_until = self._cut_watermark(time.time_ns(), streaming=bool(readiness))
                while self._previous_cut + core.MINUTE <= ready_until:
                    self._flush_cut(self._previous_cut + core.MINUTE)
                await asyncio.sleep(0.25)
        finally:
            backfill.cancel()
            await asyncio.gather(backfill, return_exceptions=True)

    def run(self):
        while not self.stop_event.is_set():
            self._new_generation()
            try:
                asyncio.run(self._serve())
            except asyncio.CancelledError:
                pass
            except SubscriptionLimit as e:
                with self.lock:
                    self.error = feed.redact(e, self.key)
                    self.entitlement_rejected = True
                return
            except Exception as e:
                self.error = feed.redact(f"{type(e).__name__}: {e}", self.key)
            finally:
                with self.lock:
                    self.connected, self.tainted = False, True
                self.loop = self.task = None
            self.stop_event.wait(15)

    def _cancel(self):
        loop, task = self.loop, self.task
        if loop is not None and task is not None:
            try:
                loop.call_soon_threadsafe(task.cancel)
            except RuntimeError:
                pass  # the event loop just finished its shutdown

    def reconnect(self, reason):
        with self.lock:
            if self.tainted or self.stopped:
                return
            self.error = feed.redact(reason, self.key)
            self.connected, self.tainted = False, True
        self._cancel()

    def stop(self):
        self.stopped = True
        self.stop_event.set()
        self._cancel()

    def complete_cuts(self):
        with self.lock:
            return self._sealed if self.connected and not self.tainted else 0

    def health(self):
        with self.lock:
            return {"connected": self.connected, "error": self.error, "generation": self.generation,
                    "tainted": self.tainted, "entitlement_rejected": self.entitlement_rejected,
                    "quote_watermark": self.q_max // core.NS,
                    "trade_watermark": self.t_max // core.NS, "completed_cuts": self._sealed,
                    "subscription_shards": self.subscription_count, "acknowledged_shards": self._acked,
                    "quote_records": sum(len(q[0]) for q in self._quote_blocks) +
                                     (len(self._prefix[0][0]) if self._prefix else 0),
                    "trade_records": sum(len(t[0]) for t in self._trade_blocks) +
                                     (len(self._prefix[1][0]) if self._prefix else 0),
                    "message_age_seconds": round(max(0, time.monotonic() - self.last_message), 1)}

    def snapshot(self):
        with self.lock:
            generation = self.generation
            prefix = self._prefix
            q_blocks, t_blocks = self._quote_blocks[:], self._trade_blocks[:]
            last_quotes = self._prefix_quotes
        q = merge_columns(([prefix[0]] if prefix else []) + q_blocks, Q_TYPES)
        tail = merge_columns(t_blocks, T_TYPES)
        missing = np.isnan(tail[4]) & np.isnan(tail[5])
        for iid in np.unique(tail[1][missing]):
            quote = last_quotes.get(int(iid))
            if quote is not None:
                use = missing & (tail[1] == iid) & (tail[0] > quote[0])
                tail[4][use], tail[5][use] = quote[1:]
        t = merge_columns(([prefix[1]] if prefix else []) + [tail], T_TYPES)
        c = self.c
        return generation, core.Tables(c["instrument_id"], c["strike"], c["is_call"], c["expiry_ns"],
                                       c["oi"], *q, *t)
