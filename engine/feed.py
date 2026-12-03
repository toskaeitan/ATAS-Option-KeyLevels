"""Databento OPRA access for the key-level engine: historical day tables and the live session stream.

Only the configured nearest-expiry SPXW or NDXP contracts are requested. The key is read from the owner's .env as a
literal and never logged; every historical request is cost-checked against the configured ceiling first.
"""
from __future__ import annotations

from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import shlex
import math
from array import array
import threading
import time

import numpy as np

import core
import families

DATASET = "OPRA.PILLAR"
OI_STAT = 9  # databento StatType.OPEN_INTEREST
UNDEF = 2**63 - 1


def read_key(path: Path, name: str = "DATABENTO_OPRA_API_KEY") -> str:
    for raw in path.read_text().splitlines():
        line = raw.strip().removeprefix("export ")
        if "=" not in line or line.startswith("#"):
            continue
        key, value = line.split("=", 1)
        if key.strip() == name:
            words = shlex.split(value, comments=True)
            if len(words) != 1 or not words[0]:
                raise ValueError(f"{name} must be one nonempty literal")
            return words[0]
    raise ValueError(f"{name} is missing")


def iso(ns: int) -> str:
    return datetime.fromtimestamp(ns / core.NS, timezone.utc).isoformat()


class CostExceeded(RuntimeError):
    pass


def redact(value, key: str, limit=300) -> str:
    text = str(value).replace(key, "[REDACTED]") if key else str(value)
    return "".join(c if c.isprintable() else " " for c in text)[:limit]


class Historical:
    def __init__(self, key: str, max_cost: float, raw_dir: Path, underlying: str = "SPXW"):
        import databento as db
        self.db = db
        self.client = db.Historical(key=key)
        self.max_cost = max_cost
        self.raw_dir = raw_dir
        self.family = families.get(underlying)
        self.spent = 0.0
        self.cost_lock = threading.Lock()
        self.refresh = False  # True: download again even when the session's files are kept

    def _retry(self, call, attempts: int = 4):
        """Gateway time-outs and 5xx answers are transient; anything else is raised at once."""
        for attempt in range(attempts):
            try:
                return call()
            except self.db.BentoServerError:
                if attempt == attempts - 1:
                    raise
                time.sleep(3 * (attempt + 1))

    def available_end_ns(self) -> int:
        end = self._retry(lambda: self.client.metadata.get_dataset_range(dataset=DATASET))["schema"]["tcbbo"]["end"]
        return int(np.datetime64(end.rstrip("Z"), "ns").astype(np.int64))

    def _get(self, day: str, schema: str, symbols: list[str], stype: str, start_ns: int, end_ns: int, keep: bool):
        request = dict(dataset=DATASET, schema=schema, symbols=symbols, stype_in=stype, start=iso(start_ns), end=iso(end_ns))
        out = self.raw_dir / day
        target = out / f"{day}-0dte-{schema}.dbn.zst"
        if keep and target.exists() and not self.refresh and self._cache_matches(out / "manifest.json", day):
            return self.db.DBNStore.from_file(target), 0.0
        cost = float(self._retry(lambda: self.client.metadata.get_cost(**request)))
        with self.cost_lock:
            if not math.isfinite(cost) or cost < 0 or self.spent + cost > self.max_cost:
                raise CostExceeded(f"{day} {schema}: 预估费用超过上限 ${self.max_cost:.2f}")
            self.spent += cost
        if not keep:
            return self._retry(lambda: self.client.timeseries.get_range(**request)), cost
        out.mkdir(parents=True, exist_ok=True)
        partial = target.with_suffix(".partial")
        partial.unlink(missing_ok=True)
        self._retry(lambda: (partial.unlink(missing_ok=True), self.client.timeseries.get_range(**request, path=partial)))
        partial.replace(target)
        return self.db.DBNStore.from_file(target), cost

    def _cache_matches(self, manifest: Path, day: str) -> bool:
        try:
            body = json.loads(manifest.read_text())
            return (self.family.accepts(body) and body.get("day") == day and body.get("dataset") == DATASET)
        except (OSError, ValueError, TypeError):
            return False

    def contracts(self, day: str, until_ns: int) -> dict:
        """Configured nearest-expiry contracts and their OI, from records published by `until_ns`."""
        open_ns = core.ny_ns(day, "09:30")
        start = core.ny_ns(day, "00:00")
        until = min(until_ns, open_ns)
        store, c1 = self._get(day, "definition", self.family.parent, "parent", start, until, False)
        d = store.to_df()
        if d.empty:
            raise LookupError(f"{day}: 没有合约定义（休市或数据未发布）")
        d = d.sort_index().drop_duplicates("instrument_id", keep="last")
        d = d[d["underlying"].str.strip() == self.family.underlying]
        if d.empty:
            raise LookupError(f"{day}: 没有 {self.family.underlying} 合约定义")
        expiration = d["expiration"].astype("datetime64[ns, UTC]").astype("int64").to_numpy()
        mask, expiry = core.nearest_expiry(d["underlying"].str.strip().to_numpy(), expiration, day)
        d = d[mask]
        store, c2 = self._get(day, "statistics", self.family.parent, "parent", start, until, False)
        s = store.to_df()
        oi = {}
        if not s.empty:
            s = s[s["stat_type"] == OI_STAT].sort_index().drop_duplicates("instrument_id", keep="last")
            oi = dict(zip(s["instrument_id"].astype("int64"), s["quantity"].astype("float64")))
        ids = d["instrument_id"].astype("int64").to_numpy()
        return {"instrument_id": ids, "raw_symbol": d["raw_symbol"].tolist(),
                "strike": d["strike_price"].astype(float).to_numpy(),
                "is_call": (d["instrument_class"].astype(str) == "C").to_numpy(), "expiry_ns": expiry,
                "oi": np.array([oi.get(int(i), 0.0) for i in ids]), "has_oi": bool(oi), "cost": c1 + c2}

    @staticmethod
    def columns(store, with_trade: bool) -> list:
        """Receive time, instrument id, [price, size,] bid, ask from raw records, in receive order.
        Raw records, not data frames: a session is ~1.5 million prints and the server is small."""
        a = store.to_ndarray()
        a = a[np.argsort(a["ts_recv"], kind="stable")]

        def px(name):
            v = a[name]
            return np.where(v == UNDEF, np.nan, v / 1e9)
        out = [a["ts_recv"].astype(np.int64), a["instrument_id"].astype(np.int64)]
        if with_trade:
            out += [px("price"), a["size"].astype(float)]
        return out + [px("bid_px_00"), px("ask_px_00")]

    def session_until(self, day: str, c: dict, until_ns: int) -> tuple[list, list]:
        """Quote and trade columns of today's session before `until_ns`, for catching up a late start."""
        open_ns = core.ny_ns(day, "09:30")
        trades, _ = self._get(day, "tcbbo", c["raw_symbol"], "raw_symbol", open_ns, until_ns, False)
        quotes, _ = self._get(day, "cbbo-1m", c["raw_symbol"], "raw_symbol", open_ns, until_ns, False)
        return self.columns(quotes, False), self.columns(trades, True)

    def day_tables(self, day: str) -> tuple[core.Tables, dict]:
        """A past session's tables, the raw files kept under raw_dir with a manifest."""
        open_ns, close_ns = core.ny_ns(day, "09:30"), core.ny_ns(day, "16:00")
        c = self.contracts(day, open_ns)
        trades, c3 = self._get(day, "tcbbo", c["raw_symbol"], "raw_symbol", open_ns, close_ns, True)
        quotes, c4 = self._get(day, "cbbo-1m", c["raw_symbol"], "raw_symbol", open_ns, close_ns, True)
        q_cols = self.columns(quotes, False)
        t_cols = self.columns(trades, True)
        del quotes, trades
        tb = core.Tables(c["instrument_id"], c["strike"], c["is_call"], c["expiry_ns"], c["oi"], *q_cols, *t_cols)
        t, q = t_cols[0], q_cols[0]
        info = {"contracts": int(len(c["instrument_id"])), "has_oi": c["has_oi"], "trades": int(len(t)), "quotes": int(len(q)),
                **coverage(tb, day, self.family.underlying),
                "estimated_cost_usd": c["cost"] + c3 + c4}
        if info["missing_minutes"]:
            (self.raw_dir / day / "manifest.json").unlink(missing_ok=True)  # never reuse files with holes
            return tb, info
        (self.raw_dir / day / "manifest.json").write_text(json.dumps({"day": day, "dataset": DATASET, **self.family.identity(), **info}, indent=1))
        return tb, info


def coverage(tb: core.Tables, day: str, underlying: str) -> dict:
    open_ns = core.ny_ns(day, "09:30")
    expected = open_ns + core.MINUTE * np.arange(1, core.MINUTES + 1)
    absent_quotes = int((~np.isin(expected, np.unique(tb.q_ts))).sum())
    traded = np.unique((tb.t_ts - open_ns) // core.MINUTE)
    quiet = int((~np.isin(np.arange(390), traded)).sum())
    if underlying == "SPXW":
        return {"missing_minutes": absent_quotes + quiet}
    # A successful range request is not a continuity proof. Sparse NDXP prints/updates are
    # legitimate; retain their counts as source quality, never synthesize trades or infer loss.
    return {"missing_minutes": 0, "quote_silent_minutes": absent_quotes,
            "quiet_trade_minutes": quiet, "continuity": "not_proven_by_sparse_records"}


class LiveSession:
    """Today's nearest-expiry trades and minute quotes from the live gateway, replayed from the open."""

    def __init__(self, key: str, day: str, contracts: dict, base: tuple[list, list] | None = None, start_ns: int | None = None, underlying: str = "SPXW"):
        """`base`: the session's quote and trade columns before `start_ns`, from the historical files.
        The gateway's replay then starts at `start_ns`; its first quote bars only carry contracts whose
        quote changed after that instant, which the base's last quotes fill in."""
        self.key, self.day, self.c = key, day, contracts
        self.family = families.get(underlying)
        self.base, self.start_ns = base, start_ns
        self.lock = threading.Lock()
        self.open_ns = core.ny_ns(day, "09:30")
        self.close_ns = core.ny_ns(day, "16:00")
        self.error: str | None = None
        self.stopped = False
        # One parent subscription per schema: its replay is a single time-ordered stream, so the newest
        # receive time of any SPXW record is a watermark. (A symbol list is split into several
        # subscriptions that replay independently.) Records of other expiries are dropped here.
        # Live ids are taken from the gateway's own symbol mappings, never assumed equal to the definitions' ids.
        self.by_symbol = {sym: int(i) for sym, i in zip(contracts["raw_symbol"], contracts["instrument_id"])}
        self.live_id: dict[int, int] = {}
        self._client = None
        self._reset()

    QUIET = 2.5

    def _reset(self) -> None:
        # Packed arrays: a session's prints as Python lists would take several hundred megabytes.
        self.q = (array("q"), array("q"), array("d"), array("d"))
        self.t = (array("q"), array("q"), array("d"), array("d"), array("d"), array("d"))
        self.q_max = self.t_max = 0
        self.last_arrival = time.monotonic()
        self.cut_seen: dict[int, float] = {}  # quote bar time -> monotonic time of its first record
        self.q_arrival = 0.0                  # monotonic time of the newest quote-bar record of any contract
        self.connected = False
        self.generation = getattr(self, 'generation', 0) + 1
        self.last_message = self.last_arrival
        self._progress_at = self.last_arrival
        self._completed = 0
        self.tainted = False
        if self.family.underlying == 'NDXP':
            self.live_id.clear()

    @staticmethod
    def _px(value: int) -> float:
        return float("nan") if value == UNDEF else value / 1e9

    def _on_record(self, r) -> None:
        self.last_message = time.monotonic()  # includes heartbeats, without inventing market activity
        name = type(r).__name__
        if name not in ("CBBOMsg", "CMBP1Msg"):
            if name == "SymbolMappingMsg":
                ours = self.by_symbol.get(r.stype_out_symbol)
                if ours is not None:
                    self.live_id[r.instrument_id] = ours
            elif name == "ErrorMsg":
                self.error = redact(getattr(r, "err", "gateway error"), self.key)
                if self.family.underlying == 'NDXP':
                    self.reconnect(self.error)
            return
        if self.tainted:
            return  # this invalidated generation cannot publish; replacement replays its records
        ts = r.ts_recv
        iid = self.live_id.get(r.instrument_id)
        if iid is None:
            # No lock: single writer, and a stale read only delays a cut by one poll.
            self.last_arrival = time.monotonic()
            if name == "CBBOMsg":
                self.q_arrival = self.last_arrival
                if ts > self.q_max:
                    with self.lock:
                        self.q_max = ts
                        self.cut_seen[ts] = self.last_arrival
            elif ts > self.t_max:
                self.t_max = ts
            return
        level = r.levels[0]
        bid, ask = self._px(level.bid_px), self._px(level.ask_px)
        with self.lock:
            self.last_arrival = time.monotonic()
            if name == "CBBOMsg":
                self.q_arrival = self.last_arrival
                for store, value in zip(self.q, (ts, iid, bid, ask)):
                    store.append(value)
                if ts > self.q_max:
                    self.q_max = ts
                    self.cut_seen[ts] = self.last_arrival
            else:
                for store, value in zip(self.t, (ts, iid, self._px(r.price), float(r.size), bid, ask)):
                    store.append(value)
                self.t_max = max(self.t_max, ts)

    def run(self) -> None:
        """Blocks until the session is stopped; reconnects with a full replay from the open."""
        if self.family.underlying == 'NDXP':
            return self._run_ndxp()
        import databento as db
        while not self.stopped:
            try:
                with self.lock:
                    self._reset()
                client = db.Live(key=self.key)
                self._client = client
                begin = self.start_ns or self.open_ns
                start = iso(begin) if time.time() * core.NS > begin else None
                for schema in ("tcbbo", "cbbo-1m"):
                    client.subscribe(dataset=DATASET, schema=schema, symbols=self.family.parent, stype_in="parent", start=start)
                client.add_callback(self._on_record)
                client.start()
                self.connected, self.error = True, None
                client.block_for_close()
            except Exception as e:  # the key must never reach a log or a client
                self.error = redact(f"{type(e).__name__}: {e}", self.key)
            self.connected = False
            if not self.stopped:
                time.sleep(5)

    def _run_ndxp(self) -> None:
        import databento as db
        from databento_dbn import Compression
        while not self.stopped:
            client = None
            try:
                with self.lock:
                    self._reset()
                client = db.Live(key=self.key, heartbeat_interval_s=30,
                                 slow_reader_behavior='warn', compression=Compression.ZSTD)
                self._client = client
                begin = self.start_ns or self.open_ns
                start = iso(begin) if time.time() * core.NS > begin else None
                for schema in ('tcbbo', 'cbbo-1m'):
                    if self.stopped: break
                    client.subscribe(dataset=DATASET, schema=schema, symbols=self.family.parent, stype_in='parent', start=start)
                if self.stopped: break
                client.add_callback(self._on_record)
                self.error = None
                client.start()
                if self.stopped or self.tainted:
                    client.terminate()
                else:
                    self.connected = True
                # Returning guarantees this owned connection has closed before a replacement is made.
                client.block_for_close()
            except Exception as e:
                self.error = redact(f'{type(e).__name__}: {e}', self.key)
            finally:
                self.connected = False
                if client is not None:
                    try: client.terminate()
                    except Exception: pass
                self._client = None
            if not self.stopped:
                time.sleep(5)

    def reconnect(self, reason: str) -> None:
        """Invalidate first, then ask the existing owner to close/replay; never start a second client."""
        with self.lock:
            if self.tainted or self.stopped: return
            self.error = redact(reason, self.key)
            self.tainted = True
            self.connected = False
            client = self._client
        if client is not None:
            try: client.terminate()
            except Exception: pass

    def recovery_reason(self, completed: int, now_ns: int) -> str | None:
        if self.family.underlying != 'NDXP' or not self.connected or self.tainted: return None
        mono = time.monotonic()
        with self.lock:
            if completed > self._completed:
                self._completed, self._progress_at = completed, mono
            if mono - self.last_message > 60:
                return '超过60秒未收到网关消息，重新同步'
            if self.open_ns <= now_ns <= self.close_ns and mono - self._progress_at > 180 \
                    and now_ns - (self.open_ns + completed * core.MINUTE) > 180 * core.NS:
                return '超过3分钟无新完成切点，重新同步核对'
        return None

    def health(self) -> dict:
        with self.lock:
            return dict(connected=self.connected, error=self.error, generation=self.generation,
                        tainted=self.tainted, quote_watermark=self.q_max // core.NS,
                        trade_watermark=self.t_max // core.NS, quote_records=len(self.q[0]), trade_records=len(self.t[0]),
                        message_age_seconds=round(max(0, time.monotonic() - self.last_message), 1))

    def stop(self) -> None:
        self.stopped = True
        try:
            if self._client is not None:
                if self.family.underlying == 'NDXP': self._client.terminate()
                else: self._client.stop()
        except Exception:
            pass

    def complete_cuts(self) -> int:
        """Number of leading cuts whose quotes and trades have all arrived."""
        with self.lock:
            idle = time.monotonic() - self.last_arrival
            n = 0
            for c in range(core.MINUTES):
                cut = self.open_ns + core.MINUTE * (c + 1)
                if self.base is not None and cut < self.start_ns:
                    n = c + 1  # wholly inside the historical base
                    continue
                # A minute's quote bars arrive as a burst of every SPXW contract. Measured on 2026-10-09: one
                # second after the first record the burst was often unfinished and rows were computed from the
                # previous minute's quotes (parity spot up to 5 points off). The bar is complete once a later
                # bar has started or no quote-bar record has arrived for QUIET seconds.
                later_quote = self.q_max > cut
                if self.q_max < cut or not (later_quote or time.monotonic() - self.q_arrival >= self.QUIET):
                    break
                if not (self.t_max >= cut or idle >= 3.0):
                    break
                n = c + 1
            return n

    def tables(self) -> core.Tables:
        return self.snapshot()[1]

    def snapshot(self) -> tuple[int, core.Tables]:
        with self.lock:
            generation = self.generation
            q = [np.array(x, dtype=k) for x, k in zip(self.q, (np.int64, np.int64, float, float))]
            t = [np.array(x, dtype=k) for x, k in zip(self.t, (np.int64, np.int64, float, float, float, float))]
        if self.base is not None:
            # Historical records before the join, live records from it on.
            q = [np.concatenate([b[b0 < self.start_ns], x[q[0] >= self.start_ns]]) for b0, b, x in ((self.base[0][0], b, x) for b, x in zip(self.base[0], q))]
            t = [np.concatenate([b[b0 < self.start_ns], x[t[0] >= self.start_ns]]) for b0, b, x in ((self.base[1][0], b, x) for b, x in zip(self.base[1], t))]
        qo, to = np.argsort(q[0], kind="stable"), np.argsort(t[0], kind="stable")
        c = self.c
        return generation, core.Tables(c["instrument_id"], c["strike"], c["is_call"], c["expiry_ns"], c["oi"],
                           *[x[qo] for x in q], *[x[to] for x in t])


def today_ny() -> str:
    return datetime.now(core.NEW_YORK).strftime("%Y-%m-%d")


def is_weekday(day: str) -> bool:
    return datetime.fromisoformat(day).weekday() < 5


def days_ago(day: str) -> int:
    return (datetime.fromisoformat(today_ny()) - datetime.fromisoformat(day)) // timedelta(days=1)
