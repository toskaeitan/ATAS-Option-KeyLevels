#!/usr/bin/env python3
"""Local key-level engine for the ATAS X indicator "CR option key levels".

Serves the minute key-level series of one New York session per request on 127.0.0.1:
  archived final series  ->  as computed for the Trading Terminal (research/opra-gex/parity-2026-10-05/levels)
  other past sessions    ->  downloaded once from Databento OPRA historical (nearest expiry only), then cached
  today                  ->  Databento OPRA live, replayed from the open, one row per completed minute

Display-only research annotation: SPX or NDX index points computed locally from OPRA; not a Hermes value,
not an order path. The indicator maps the levels to the chart instrument itself.
"""
from __future__ import annotations

import argparse
from collections import deque
from contextlib import nullcontext
from dataclasses import dataclass
from datetime import datetime, timedelta
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import logging
import math
import os
from pathlib import Path
import re
import sys
import threading
import time
from typing import TYPE_CHECKING
from urllib.parse import parse_qs, urlparse

sys.path.insert(0, str(Path(__file__).resolve().parent))
import core  # noqa: E402
import families  # noqa: E402
import feed  # noqa: E402
import quote_observations  # noqa: E402
import license as licensing  # noqa: E402

if TYPE_CHECKING:
    from theta_stream import ThetaStream

DATA = Path(os.environ.get("ATAS_OPTION_DATA", Path.home() / ".local/share/atas-option-keylevels"))
ARCHIVE = Path(os.environ.get("ATAS_OPTION_ARCHIVE", DATA / "archive"))
PROVIDERS = ("databento", "massive", "thetadata")
LABEL = "OPRA 自算关键位 · 研究注记 · 非 Hermes 数值"
log = logging.getLogger("atas-gex")


def missing_regular_cuts(day, rows, expected=core.MINUTES):
    opening = core.ny_ns(day, "09:30") // core.NS
    timestamps = {row[0] for row in rows}
    return sum(opening + minute * 60 not in timestamps for minute in range(1, expected + 1))


class Day:
    def __init__(self, day: str, state: str, message: str = "", rows=None, final: bool = False, source: str = ""):
        self.day, self.state, self.message, self.final, self.source = day, state, message, final, source
        self.rows: list[list] = rows or []
        self.profile: dict | None = None  # volume-GEX profile of the newest row
        self.epoch = 1
        self.recheck = 0.0  # monotonic time before which a failed or provisional day is not downloaded again
        self.quality = {}


class Guard:
    """Per-licence request rate and device count, for an engine other people can reach."""

    WINDOW = 10.0          # seconds of the rate window
    DEVICE_TTL = 12 * 3600  # a device counts for this long after its last request

    def __init__(self, rate: int, max_devices: int):
        self.rate, self.max_devices = rate, max_devices
        self.lock = threading.Lock()
        self.hits: dict[str, deque] = {}
        self.devices: dict[str, dict[str, float]] = {}

    def admit(self, licence_id: str, machine: str, bound: bool) -> tuple[int, str]:
        """(0, "") when the request may proceed, otherwise (HTTP status, reason)."""
        now = time.monotonic()
        with self.lock:
            hits = self.hits.setdefault(licence_id, deque())
            while hits and now - hits[0] > self.WINDOW:
                hits.popleft()
            if len(hits) >= self.rate:
                return 429, "请求过于频繁"
            hits.append(now)
            if bound or self.max_devices <= 0:
                return 0, ""
            seen = self.devices.setdefault(licence_id, {})
            for code in [c for c, t in seen.items() if now - t > self.DEVICE_TTL]:
                del seen[code]
            code = machine.strip().upper() or "UNKNOWN"
            if code not in seen and len(seen) >= self.max_devices:
                return 403, f"该许可已在 {len(seen)} 台设备上使用"
            if code not in seen:
                log.info("licence %s: device %s", licence_id, code)
            seen[code] = now
            return 0, ""


@dataclass(frozen=True)
class ThetaRuntime:
    stream: ThetaStream
    rest_slots: threading.BoundedSemaphore


class Engine:
    def __init__(self, a, theta=None):
        self.a = a
        self.family = families.get(a.underlying)
        self.provider = getattr(a, "provider", "databento")
        # Keep the existing ES layout; NQ never reads or overwrites its archive/raw cache.
        self.data = a.data if a.underlying == "SPXW" else a.data / a.underlying
        if self.provider != "databento":
            self.data = self.data / self.provider
        self.lock = threading.Lock()
        self.days: dict[str, Day] = {}
        self.queue: deque[str] = deque()
        self.wake = threading.Event()
        self.key = ""
        if self.provider != "thetadata":
            key_name = "MASSIVE_API_KEY" if self.provider == "massive" else "DATABENTO_OPRA_API_KEY"
            self.key = os.environ.pop(key_name, "")
            if not self.key and a.env:
                self.key = feed.read_key(Path(a.env), key_name)
            if not self.key:
                raise ValueError(f"未提供 {key_name}")
        self.guard = Guard(a.rate, a.max_devices)
        self.premarket = None
        self.overnight = None
        if self.provider == "massive":
            import massive_feed
            self.hist = massive_feed.MassiveHistorical(self.key, self.family.underlying, a.massive_rest)
        elif self.provider == "thetadata":
            from theta_history import ThetaHistorical
            self.hist = ThetaHistorical(a.theta_rest, self.family.underlying, theta.rest_slots)
            self.theta_stream = theta.stream
            if self.family.underlying == "SPXW":
                from overnight import OvernightLevels
                self.overnight = OvernightLevels(self.hist, self.data / "overnight")
            else:
                from premarket import PremarketBrief
                self.premarket = PremarketBrief(self.hist, reference_spot=self._premarket_reference,
                                                cache=self.data / "premarket")

        else:
            self.hist = feed.Historical(self.key, a.max_cost, self.data / "opra", self.family.underlying)
        self.live: feed.LiveSession | None = None
        self.access = {"state": "not_checked" if self.provider == "databento" else "configured"}
        (self.data / "levels").mkdir(parents=True, exist_ok=True)
        threading.Thread(target=self._backfill_loop, daemon=True).start()
        threading.Thread(target=self._live_loop, daemon=True).start()
        if self.premarket is not None or self.overnight is not None:
            threading.Thread(target=self._theta_capture_loop, daemon=True).start()
        if self.provider == "databento" and self.family.underlying == "NDXP":
            threading.Thread(target=self._warmup, daemon=True).start()

    @property
    def _guards_live(self):
        return self.family.underlying == "NDXP" or getattr(self, "provider", "databento") != "databento"

    def _warmup(self):
        """Validate metadata access and queue the latest completed weekday; all downloads keep the cost cap."""
        self.access = {"state": "checking"}
        try:
            available = self.hist.available_end_ns()
            day = datetime.fromtimestamp(available / core.NS, core.NEW_YORK).strftime("%Y-%m-%d")
            while core.ny_ns(day, "16:00") > available or not feed.is_weekday(day):
                day = (datetime.fromisoformat(day) - timedelta(days=1)).strftime("%Y-%m-%d")
            self.access = {"state": "metadata_ready", "historical_end": feed.iso(available), "probe_day": day}
            self.get(day)
        except Exception as e:
            self.access = {"state": "error", "error_type": type(e).__name__}

    def _theta_capture_loop(self):
        """Save the prior chain and live GTH inputs even when no chart is connected."""
        while True:
            try:
                self._theta_capture(datetime.now(core.NEW_YORK))
            except Exception as exc:
                log.warning("ThetaData %s background capture: %s", self.family.underlying, type(exc).__name__)
            time.sleep(15)

    def _theta_capture(self, now):
        from premarket import recent_days, report_pending, target_day

        ny = now.astimezone(core.NEW_YORK)
        clock = ny.hour, ny.minute
        # Theta temporarily hides the previous calendar date when moving its records to history.
        if self.premarket is not None and (
                (ny.weekday() < 5 and clock >= (1, 45) and not report_pending(ny))
                or (ny.weekday() == 6 and clock >= (17, 30))):
            recent = recent_days(target_day(ny))
            self.premarket.get(recent[0], recent)
        if self.overnight is not None:
            from overnight import latest_day, window

            day = latest_day(ny)
            start, end = window(day)
            epoch = int(ny.timestamp())
            if start <= epoch * core.NS < end:
                self.overnight.get(day, epoch, recent_days(day))

    # --- lookup ---
    def get(self, day: str) -> Day:
        with self.lock:
            known = self.days.get(day)
            if known is not None:
                return known
            d = self._resolve(day)
            self.days[day] = d
            return d

    def _resolve(self, day: str) -> Day:
        today = feed.today_ny()
        if day > today or not feed.is_weekday(day):
            return Day(day, "unavailable", "非交易日", final=True)
        cached = self.data / "levels" / f"{day}.json"
        if cached.exists():
            try:
                body = json.loads(cached.read_text())
            except (OSError, ValueError):
                body = None
            if (self.family.accepts(body) and body.get("day") == day
                    and body.get("columns") == list(core.COLUMNS)):
                d = Day(day, "ready", "", body["rows"], True, body.get("source", "cache"))
                d.profile = body.get("profile")
                d.quality = body.get("quality", {})
                if self.provider == "thetadata":
                    expected = d.quality.get("expected_regular_cuts", core.MINUTES)
                    missing = missing_regular_cuts(day, d.rows, expected)
                    if missing or body.get("final") is False:
                        d.final = False
                        d.message = f"常规盘待复核（缺 {missing} 分钟）"
                        if day != today and day not in self.queue:
                            self.queue.append(day)
                            self.wake.set()
                elif d.source == "live" and day != today:
                    # A finished live session is rebuilt once from the historical files, the same inputs as
                    # every other past day (the live stream can lack the first minute's quote bar).
                    d.final, d.source = False, "historical"
                    self.queue.append(day)
                    self.wake.set()
                return d
            # Unknown or foreign caches are preserved but never admitted or relabelled.
        archived = ARCHIVE / f"{day}.json"
        if getattr(self, "provider", "databento") == "databento" and self.family.underlying == "SPXW" and archived.exists():
            snapshots = json.loads(archived.read_text())["snapshots"]
            d = Day(day, "ready", "", [core.flat(r) for r in snapshots], True, "archive")
            d.profile = self._profile(snapshots)
            return d
        if day == today:
            return Day(day, "waiting", "等待开盘", source="live")
        if feed.days_ago(day) > self.a.max_age_days:
            return Day(day, "unavailable", f"超出补算范围（{self.a.max_age_days} 天）", final=True)
        self.queue.append(day)
        self.wake.set()
        return Day(day, "queued", "排队补算", source="historical")

    def _profile(self, rows: list[dict], tb=None) -> dict | None:
        if not rows:
            return None
        profile = {"ts": rows[-1]["ts"], "bars": core.profile(rows[-1], self.family.underlying)}
        if self.family.underlying == 'NDXP' and tb is not None:
            profile['quotes'] = quote_observations.measure(tb, profile['ts'], rows[-1]['spot'], core.STRIKE_WINDOW * self.family.scale)
        return profile

    def _correct_rows(self, d, computed, tables, session=None, generation=None):
        """Publish a second look atomically; NDXP diagnostics follow the same revised cut."""
        again = {r['ts']: core.flat(r) for r in computed}
        profile = self._profile(computed, tables) if self.family.underlying == 'NDXP' else None
        with session.lock if session is not None else nullcontext():
            if session is not None and (session.tainted or generation != session.generation): return 0, 0
            return self._apply_corrections(d, again, profile)

    def _apply_corrections(self, d, again, profile):
        with self.lock:
            changed = [i for i, r in enumerate(d.rows) if r[0] in again and again[r[0]] != r]
            known = {r[0] for r in d.rows}
            late = [again[ts] for ts in sorted(again) if ts not in known]
            for i in changed:
                d.rows[i] = again[d.rows[i][0]]
            if late:
                d.rows = sorted(d.rows + late)
            if profile is not None and d.rows and profile['ts'] == d.rows[-1][0]:
                d.profile = profile
            if changed or late:
                d.epoch += 1
            return len(changed), len(late)

    def _publish_live(self, d, computed, tables, session=None, generation=None, now=None):
        rows = [core.flat(r) for r in computed]
        profile = self._profile(computed, tables)
        with session.lock if session is not None else nullcontext():
            if session is not None and (session.tainted or generation != session.generation): return False
            with self.lock:
                old_last = d.rows[-1][0] if d.rows else 0
                known = {r[0] for r in d.rows}
                if self._guards_live:
                    prior = {r[0]: r for r in d.rows}
                    revision = any((r[0] in prior and prior[r[0]] != r) or (r[0] not in prior and r[0] <= old_last) for r in rows)
                    prior.update({r[0]: r for r in rows})
                    d.rows = [prior[ts] for ts in sorted(prior)]
                    if revision: d.epoch += 1
                else:
                    d.rows = sorted(d.rows + [r for r in rows if r[0] not in known])
                last = d.rows[-1][0] if d.rows else 0
                if profile is not None and profile['ts'] == last:
                    d.profile = profile
                current = time.time() if now is None else now
                caught_up = bool(rows and rows[-1][0] >= last and current - last <= 180)
                d.state = 'live' if not self._guards_live or caught_up else 'catching_up'
                d.message = '' if d.state == 'live' else '正在重放补齐，旧切点仅供参考'
        return True

    def _finish_live(self, d, session, generation):
        theta = getattr(self, "provider", "databento") == "thetadata"
        expected = self._theta_regular_cuts(d, d.rows) if theta and d.rows else core.MINUTES
        with session.lock if self._guards_live else nullcontext():
            if self._guards_live and (session.tainted or generation != session.generation): return False
            with self.lock:
                if d.rows:
                    d.state, d.final, d.source = 'ready', True, 'live'
                    if theta:
                        missing = missing_regular_cuts(d.day, d.rows, expected)
                        d.quality = {**d.quality, "expected_regular_cuts": expected, "missing_regular_cuts": missing}
                        if missing:
                            d.final = False
                            d.message = f"常规盘待补齐（缺 {missing} 分钟）"
                            if d.day not in self.queue:
                                self.queue.append(d.day)
                                self.wake.set()
                    self._save(d)
                else:
                    d.state, d.message = 'unavailable', '今日无期权行情（休市？）'
        return True

    def _theta_regular_cuts(self, d, rows):
        expected = d.quality.get("expected_regular_cuts", core.MINUTES)
        if expected == core.MINUTES and missing_regular_cuts(d.day, rows, expected):
            scheduled = self.hist.regular_cuts(d.day)
            if 0 < scheduled <= core.MINUTES:
                return scheduled
        return expected

    def _save(self, d: Day) -> None:
        path = self.data / "levels" / f"{d.day}.json"
        staging = path.with_suffix(".tmp")
        staging.write_text(json.dumps({"day": d.day, "source": d.source, "label": LABEL, **self.family.identity(),
                                       "columns": core.COLUMNS, "rows": d.rows, "profile": d.profile, "final": d.final,
                                       "quality": d.quality}, separators=(",", ":")))
        staging.replace(path)

    def _premarket_reference(self, day, cut):
        # Only use the already-computed regular-session spot, never its expired option levels.
        with self.lock:
            current = self.days.get(day)
            rows = current.rows if current else None
        if not rows:
            try:
                body = json.loads((self.data / "levels" / f"{day}.json").read_text())
            except (OSError, ValueError):
                return None
            if (not self.family.accepts(body) or body.get("day") != day
                    or body.get("columns") != list(core.COLUMNS)):
                return None
            rows = body.get("rows", ())
        return next((r[1] for r in reversed(rows) if cut // core.NS - 60 <= r[0] <= cut // core.NS
                     and r[1] is not None), None)

    # --- past sessions ---
    def _backfill_loop(self) -> None:
        while True:
            self.wake.wait()
            with self.lock:
                # Newest first: the chart's right edge matters most.
                day = max(self.queue) if self.queue else None
                if day is None:
                    self.wake.clear()
                    continue
                self.queue.remove(day)
                d = self.days[day]
                if self.provider == "thetadata" and d.final and d.rows:
                    # Overnight recovery must not replace a published regular session.
                    continue
                if d.state != "ready":  # a provisional day keeps its rows on screen while it is fetched again
                    d.state, d.message = "building", "下载并计算中"
            try:
                tb, info = self.hist.day_tables(day)
                if info["missing_minutes"] and tb.q_ts.size:
                    tb, info = self.hist.day_tables(day)  # a just-published session can be served with holes
                computed = core.compute(day, tb, underlying=self.family.underlying)
                rows = [core.flat(r) for r in computed]
                profile = self._profile(computed, tb)
                if self.provider == "thetadata" and rows:
                    expected = self._theta_regular_cuts(d, rows)
                    missing = missing_regular_cuts(day, rows, expected)
                    info.update(expected_regular_cuts=expected, missing_regular_cuts=missing)
                    source_gaps = info["missing_minutes"] if expected == core.MINUTES else 0
                    if missing or source_gaps:
                        with self.lock:
                            first_snapshot = not d.rows
                            if first_snapshot:
                                d.rows, d.profile, d.source = rows, profile, "historical"
                            d.quality = {**d.quality, "expected_regular_cuts": expected,
                                         "missing_regular_cuts": missing_regular_cuts(day, d.rows, expected)}
                            d.state, d.final = "ready", False
                            d.message = f"回补仍缺 {max(missing, source_gaps)} 分钟，保留常规盘缓存"
                            d.recheck = time.monotonic() + 900
                            if first_snapshot:
                                self._save(d)
                        log.info("backfill %s: partial regular replay (%s missing cuts, %s source gaps)",
                                 day, missing, source_gaps)
                        continue
                    # A verified shortened day has no expected cuts after its scheduled close.
                    if expected < core.MINUTES:
                        info["missing_minutes"] = 0
                with self.lock:
                    if rows or not d.rows or self.provider != "thetadata":
                        d.quality = info
                        d.profile = profile
                    if rows:
                        d.source = "historical"
                    if rows and info["missing_minutes"] and feed.days_ago(day) <= 3:
                        # Shown, but not kept: asked for again later, and a changed series restarts the day.
                        if rows != d.rows:
                            d.epoch += bool(d.rows)
                            d.rows = rows
                        d.state, d.final = "ready", False
                        d.message = f"数据源暂缺 {info['missing_minutes']} 分钟，稍后重取"
                        d.recheck = time.monotonic() + 900
                    elif rows:
                        d.epoch += bool(d.rows and rows != d.rows)
                        d.rows, d.state, d.final = rows, "ready", True
                        d.message = f"数据源缺 {info['missing_minutes']} 分钟" if info["missing_minutes"] else ""
                        self._save(d)
                    elif d.rows and self.provider == "thetadata":
                        d.state, d.final = "ready", False
                        d.message = "显示常规盘缓存，历史数据源暂未返回"
                        d.recheck = time.monotonic() + 900
                    else:
                        d.state, d.message, d.final = "unavailable", "该日无期权行情（休市？）", feed.days_ago(day) > 1
                log.info("backfill %s: %s rows %s", day, len(rows), info)
            except Exception as e:
                text = feed.redact(f"{type(e).__name__}: {e}", self.key, 240)
                with self.lock:
                    d.state, d.message = "error", text
                    d.recheck = time.monotonic() + 30
                    d.final = isinstance(e, (feed.CostExceeded, LookupError)) and feed.days_ago(day) > 1
                log.warning("backfill %s failed: %s", day, text)

    def retry(self, day: str) -> None:
        with self.lock:
            d = self.days.get(day)
            if d is None or d.final or day == feed.today_ny() or day in self.queue or time.monotonic() < d.recheck:
                return
            if d.state == "error":
                d.state, d.message = "queued", "重试"
            elif not (d.state == "ready" and (d.source == "historical" or self.provider == "thetadata")):
                return
            d.recheck = time.monotonic() + 900
            self.queue.append(day)
            self.wake.set()

    RECHECK = 20  # seconds after a cut at which its row is computed a second time

    # --- today ---
    def _live_loop(self) -> None:
        while True:
            try:
                self._live_day()
            except Exception as e:
                text = feed.redact(f"{type(e).__name__}: {e}", self.key, 240)
                if self._guards_live:
                    with self.lock:
                        d = self.days.get(feed.today_ny())
                        if d is not None:
                            d.state, d.message = 'error', text
                log.warning("live loop: %s", text)
            time.sleep(20)

    def _live_day(self) -> None:
        day = feed.today_ny()
        if not feed.is_weekday(day):
            return
        d = self.get(day)
        if d.final:
            return
        now = time.time() * core.NS
        open_ns, close_ns = core.ny_ns(day, "09:30"), core.ny_ns(day, "16:00")
        if now < open_ns - 5 * core.MINUTE:
            return
        if self._guards_live:
            with self.lock:
                d.state, d.message = "connecting", f"读取 {self.family.underlying} 合约定义与统计"
        try:
            contracts = self.hist.contracts(day, min(self.hist.available_end_ns(), open_ns))
        except LookupError as e:
            with self.lock:
                d.state, d.message = "waiting", str(e)
            return
        if self.provider != "databento":
            if self.provider == "thetadata":
                from theta_session import ThetaSession
                session = ThetaSession(day, contracts, self.hist, self.theta_stream)
            else:
                import massive_feed
                session = massive_feed.MassiveSession(self.key, day, contracts, self.hist,
                                                      self.a.massive_ws, self.a.massive_quote_limit)
            self.access = {"state": "metadata_ready", "contracts": len(contracts["instrument_id"]),
                           "has_oi": contracts["has_oi"]}
        else:
            base = join = None
            if now > open_ns + 3 * core.MINUTE:
                # Late start: the session so far from the historical files (complete, a few minutes behind),
                # the gateway only from there on.
                try:
                    available = self.hist.available_end_ns()
                    # After the close everything comes from the files; before it, up to a whole minute behind them.
                    join = close_ns if available >= close_ns else (available // core.MINUTE - 1) * core.MINUTE
                    if join > open_ns + core.MINUTE:
                        with self.lock:
                            d.message = "读取今日已有行情"
                        base = self.hist.session_until(day, contracts, join)
                except Exception as e:
                    base = None
                    log.warning("catch-up from historical failed, replaying from the open: %s", feed.redact(e, self.key, 200))
            session = feed.LiveSession(self.key, day, contracts, base, join if base is not None else None, self.family.underlying)
        self.live = session
        threading.Thread(target=session.run, daemon=True).start()
        log.info("live %s: %s contracts, OI %s", day, len(contracts["instrument_id"]), contracts["has_oi"])
        done = checked = 0
        generation = session.generation
        try:
            while feed.today_ny() == day:
                time.sleep(0.5)
                source_generation = session.generation
                n = session.complete_cuts()
                if source_generation != session.generation: continue
                if self._guards_live:
                    if generation != source_generation:
                        generation = source_generation
                        done = checked = 0  # a replacement stream must rebuild its own causal prefix
                    reason = session.recovery_reason(n, int(time.time() * core.NS))
                    if reason:
                        session.reconnect(reason)
                with self.lock:
                    if getattr(session, "entitlement_rejected", False):
                        d.state, d.message = "error", f"实时订阅被拒：{session.error}"
                    elif session.error and not session.connected:
                        if self._guards_live: d.state = 'recovering'
                        d.message = f"实时连接中断，重连中：{session.error}"
                    elif self._guards_live and (not session.connected or session.tainted):
                        d.state, d.message = 'recovering', '重新连接并补齐期权数据'
                    elif self._guards_live and (not d.rows or time.time() - d.rows[-1][0] > 180):
                        d.state, d.message = 'catching_up', '正在重放补齐，旧切点仅供参考'
                    elif d.state == "live":
                        d.message = ""
                    elif session.q_max:
                        d.message = "回放追赶中 " + datetime.fromtimestamp(session.q_max / core.NS, core.NEW_YORK).strftime("%H:%M")
                if self._guards_live and (not session.connected or session.tainted):
                    continue
                # Second look, RECHECK seconds after a cut: a row computed before all of its records had
                # arrived is replaced, and the day's epoch tells the indicator to read the day again.
                due = checked
                while due < done and time.time() * core.NS >= open_ns + core.MINUTE * (due + 1) + self.RECHECK * core.NS:
                    due += 1
                if due > checked:
                    source_generation, tables = session.snapshot()
                    if self._guards_live and source_generation != generation: continue
                    revised = core.compute(day, tables, due, checked, self.family.underlying)
                    changed, late = self._correct_rows(d, revised, tables,
                        session if self._guards_live else None, generation)
                    if self._guards_live and (generation != session.generation or session.tainted): continue
                    if changed or late:
                        log.warning("live %s: %s rows corrected, %s added on the second look (cuts %s..%s)",
                                    day, changed, late, checked, due - 1)
                    checked = due
                if n > done:
                    source_generation, tables = session.snapshot()
                    if self._guards_live and source_generation != generation: continue
                    computed = core.compute(day, tables, n, done, self.family.underlying)
                    if not self._publish_live(d, computed, tables,
                        session if self._guards_live else None, generation): continue
                    done = n
                if (done >= core.MINUTES and checked >= done) or (time.time() * core.NS > close_ns + 3 * core.MINUTE and n == done and session.connected
                                            and time.monotonic() - session.last_arrival > 20):
                    if not self._finish_live(d, session, generation): continue
                    log.info("live %s closed with %s rows", day, len(d.rows))
                    break
        finally:
            session.stop()
            self.live = None
        while feed.today_ny() == day:
            time.sleep(30)

    def licensed(self, token: str, machine: str) -> tuple[dict | None, str]:
        """The licence's payload when the request may be served. The key and the revocation list are read
        again when their files change, so a revocation needs no restart."""
        if self.a.no_license:
            return {"live": True, "id": "local"}, ""
        try:
            public = licensing.load_public(self.a.license_dir / "public.json")
            revoked = licensing.load_revoked(self.a.license_dir / "revoked.txt")
        except Exception:
            return None, "引擎未配置许可公钥"
        payload, reason = licensing.check(token, public, revoked)
        if payload is None:
            return None, reason
        bound = str(payload.get("machine", "")).upper()
        if bound and bound != machine.strip().upper():
            return None, "许可绑定了另一台机器"
        return payload, ""

    def health(self) -> dict:
        live = self.live
        live_health = None if live is None else live.health()
        with self.lock:
            days = [{"day": d.day, "state": d.state, "rows": len(d.rows), "quality": d.quality,
                     "last_cut": d.rows[-1][0] if d.rows else 0, "message": d.message} for d in self.days.values()]
        return {"ok": True, "version": 1, "pid": os.getpid(), "label": LABEL, "today": feed.today_ny(),
                "live": live_health,
                "estimated_cost_usd": self.hist.spent, "provider": self.provider, "queue": list(self.queue), "access": self.access,
                "days": days, **self.family.identity()}


class Handler(BaseHTTPRequestHandler):
    engine: Engine
    timeout = 15  # a client that stops talking does not hold a thread

    def log_message(self, *args) -> None:  # quiet: the indicator polls every few seconds
        pass

    def _send(self, code: int, body: dict) -> None:
        raw = json.dumps(body, separators=(",", ":")).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self) -> None:
        url = urlparse(self.path)
        query = parse_qs(url.query)
        try:
            if url.path == "/v1/health":
                # Details only for the machine itself; through a proxy or from outside, a bare liveness answer.
                local = self.client_address[0] in ("127.0.0.1", "::1") and "X-Forwarded-For" not in self.headers
                return self._send(200, self.engine.health() if local else {"ok": True, "version": 1})
            if url.path in ("/v1/levels", "/v1/premarket", "/v1/overnight"):
                grant, reason = self.engine.licensed(self.headers.get("X-CR-License", ""), self.headers.get("X-CR-Machine", ""))
                if grant is None:
                    return self._send(401, {"error": "license", "message": reason})
                status, reason = self.engine.guard.admit(str(grant.get("id", "")), self.headers.get("X-CR-Machine", ""),
                                                         bool(grant.get("machine")))
                if status:
                    return self._send(status, {"error": "limit", "message": reason})
                expected = query.get("underlying", ["SPXW"])[0]
                if expected != self.engine.family.underlying:
                    return self._send(409, {"error": "underlying", **self.engine.family.identity()})
                day = query.get("day", [""])[0]
                if not re.fullmatch(r"20\d\d-\d\d-\d\d", day):
                    return self._send(400, {"error": "day=YYYY-MM-DD required"})
                datetime.fromisoformat(day)
                if url.path == "/v1/premarket":
                    from premarket import recent_days, report_pending, target_day
                    brief = getattr(self.engine, "premarket", None)
                    result = {"state": "unavailable"}
                    now = datetime.now(core.NEW_YORK)
                    recent = recent_days(target_day(now))
                    if grant.get("live") and brief is not None and day in recent:
                        result = {"state": "waiting"} if day == recent[0] and report_pending(now) else brief.get(day, recent)
                    return self._send(200, {"version": 1, "day": day, **self.engine.family.identity(), **result})
                after = int(query.get("after", ["0"])[0])
                if url.path == "/v1/overnight":
                    from overnight import latest_day
                    from premarket import recent_days
                    overnight = getattr(self.engine, "overnight", None)
                    result = {"state": "unavailable", "rows": [], "final": True}
                    recent = recent_days(latest_day(datetime.now(core.NEW_YORK)))
                    if grant.get("live") and overnight is not None and day in recent:
                        result = overnight.get(day, after, recent)
                    return self._send(200, {"version": 1, "day": day, **self.engine.family.identity(),
                                            "columns": core.COLUMNS, **result})

                if day == feed.today_ny() and not grant.get("live"):
                    return self._send(200, {"version": 1, "day": day, "state": "unavailable", "message": "许可不含实时行情",
                                            "final": False, "epoch": 1, **self.engine.family.identity(), "columns": core.COLUMNS, "rows": [], "profile": None})
                self.engine.retry(day)
                d = self.engine.get(day)
                with self.engine.lock:
                    rows = [r for r in d.rows if r[0] > after]
                    body = {"version": 1, "day": day, "state": d.state, "message": d.message, "final": d.final,
                            "epoch": d.epoch, "source": d.source, "label": LABEL, **self.engine.family.identity(), "columns": core.COLUMNS, "rows": rows, "profile": d.profile}
                return self._send(200, body)
            self._send(404, {"error": "not found"})
        except (ValueError, BrokenPipeError) as e:
            if isinstance(e, ValueError):
                self._send(400, {"error": "bad request"})


def engine_bindings(a):
    if a.underlying is None and a.provider == "thetadata":
        if a.port is not None:
            raise ValueError("--port requires --underlying with ThetaData")
        return [("SPXW", 47615), ("NDXP", 47616)]
    root = a.underlying or "SPXW"
    default_port = 47616 if root == "NDXP" else 47615
    return [(root, default_port if a.port is None else a.port)]


def bind_engines(a, bindings, theta=None):
    listeners = []
    try:
        for root, port in bindings:
            handler = type(f"{root}Handler", (Handler,), {})
            listeners.append(ThreadingHTTPServer((a.host, port), handler))
        for listener, (root, port) in zip(listeners, bindings):
            args = argparse.Namespace(**(vars(a) | {"underlying": root, "port": port}))
            listener.RequestHandlerClass.engine = Engine(args, theta=theta)
        return listeners
    except Exception:
        for listener in listeners:
            listener.server_close()
        raise


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--host", default="127.0.0.1", help="bind address; 0.0.0.0 only behind a TLS proxy")
    p.add_argument("--port", type=int, default=None, help="SPXW default 47615; NDXP default 47616")
    p.add_argument("--rate", type=int, default=300, help="requests one licence may make per 10 seconds")
    p.add_argument("--max-devices", type=int, default=2, help="devices one unbound licence may use within 12 hours; 0 = no limit")
    p.add_argument("--underlying", choices=tuple(families.FAMILIES), help="ThetaData defaults to both families")
    p.add_argument("--provider", choices=PROVIDERS,
                   default=os.environ.get("ATAS_OPTION_PROVIDER", "databento"))
    p.add_argument("--massive-rest", default=os.environ.get("MASSIVE_REST_URL", "https://api.massive.com"))
    p.add_argument("--massive-ws", default=os.environ.get("MASSIVE_WS_URL", "wss://socket.massive.com"))
    p.add_argument("--massive-quote-limit", type=int, default=1000)
    p.add_argument("--theta-rest", default=os.environ.get("THETA_REST_URL", "http://127.0.0.1:25503"))
    p.add_argument("--theta-ws", default=os.environ.get("THETA_WS_URL", "ws://127.0.0.1:25520/v1/events"))
    p.add_argument("--env", default="", help="literal env file; empty string disables fallback")
    p.add_argument("--data", type=Path, default=DATA)
    p.add_argument("--max-cost", type=float, default=0.0, help="total estimated USD the historical requests of this run may cost")
    p.add_argument("--license-dir", type=Path, default=Path(__file__).resolve().parent / "public-license", help="holds public.json and revoked.txt")
    p.add_argument("--no-license", action="store_true", help="serve without a licence (local development only)")
    p.add_argument("--max-age-days", type=int, default=120, help="oldest past session that is downloaded on request")
    a = p.parse_args()
    if a.provider not in PROVIDERS or not 1 <= a.massive_quote_limit <= 1000:
        p.error("invalid provider or Massive quotes per connection")
    try:
        bindings = engine_bindings(a)
    except ValueError as e:
        p.error(str(e))
    if not math.isfinite(a.max_cost) or a.max_cost < 0:
        p.error("--max-cost must be a finite nonnegative USD amount")
    if a.no_license and a.host not in ("127.0.0.1", "localhost", "::1"):
        p.error("--no-license is only allowed on a loopback address")
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    logging.getLogger("databento").setLevel(logging.ERROR)
    theta = None
    try:
        if a.provider == "thetadata":
            from theta_history import REST_CONCURRENCY
            from theta_stream import ThetaStream
            theta = ThetaRuntime(ThetaStream(a.theta_ws), threading.BoundedSemaphore(REST_CONCURRENCY))
        listeners = bind_engines(a, bindings, theta)
    except Exception as e:
        if theta is not None:
            theta.stream.close()
        log.error("引擎启动失败 (%s)：请检查行情源配置、监听端口与 Python 运行环境", type(e).__name__)
        return 2

    for listener, (root, _) in zip(listeners, bindings):
        log.info("%s %s engine on http://%s:%s (data %s, cost ceiling $%.2f, licence %s)",
                 a.provider, root, a.host, listener.server_port, a.data, a.max_cost,
                 "off" if a.no_license else "required")
    background = []
    try:
        for listener in listeners[:-1]:
            thread = threading.Thread(target=listener.serve_forever, daemon=True)
            thread.start()
            background.append((listener, thread))
        listeners[-1].serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        for listener, thread in background:
            listener.shutdown()
            thread.join()
        for listener in listeners:
            listener.server_close()
        if theta is not None:
            theta.stream.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
