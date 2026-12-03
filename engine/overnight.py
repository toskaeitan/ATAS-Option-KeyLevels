"""SPXW GTH is a separate volume session recorded by New York calendar date."""
from __future__ import annotations

import asyncio
from dataclasses import dataclass, field
from datetime import date, datetime, timedelta
import json
import logging
from pathlib import Path
import shutil
import tempfile
import threading
import time
from zipfile import BadZipFile

import numpy as np

import core
from theta_history import _clock

_MS = 1_000_000
_BUCKET = 30 * core.MINUTE
_REST_MARGIN = 20 * core.NS
_GAP_RETRY = 300
_MISSING_PREFIX = "隔夜开头行情暂缺"
_INCOMPLETE = "隔夜行情不完整，正在补数"


def latest_day(now: datetime) -> str:
    ny = now.astimezone(core.NEW_YORK)
    day = ny.date()
    if ny.weekday() in (6, 0, 1, 2, 3) and (ny.hour, ny.minute) >= (20, 15):
        day += timedelta(days=1)
    while day.weekday() >= 5:
        day -= timedelta(days=1)
    return day.isoformat()


def window(day: str) -> tuple[int, int]:
    previous = (date.fromisoformat(day) - timedelta(days=1)).isoformat()
    return core.ny_ns(previous, "20:15"), core.ny_ns(day, "09:25")


def calendar_ranges(start, end):
    """Split (start, end] at midnight; ThetaData rows have millisecond stamps."""
    while start < end:
        day = datetime.fromtimestamp((start + _MS) // core.NS, core.NEW_YORK).date()
        midnight = core.ny_ns((day + timedelta(days=1)).isoformat(), "00:00")
        upper = min(end, midnight - _MS)
        yield day.isoformat(), start, upper
        start = upper


def _combine(blocks, types):
    return [np.concatenate(col) for col in zip(*blocks)] if blocks else [np.empty(0, dtype=t) for t in types]


def _complete_quotes(quotes, start, end, contract_count):
    """Theta's minute chain includes records even when neither side has a price."""
    cuts = np.arange(start + core.MINUTE, end + 1, core.MINUTE, dtype=np.int64)
    if not len(cuts) or len(quotes[0]) < len(cuts) * contract_count:
        return False
    pairs = np.unique(np.column_stack(quotes[:2]), axis=0)
    stamps, counts = np.unique(pairs[:, 0], return_counts=True)
    return np.array_equal(stamps, cuts) and np.all(counts == contract_count)


@dataclass
class _Session:
    body: dict
    retry_at: float = 0.0
    running: bool = False
    missing: dict[int, int] = field(default_factory=dict)


class OvernightLevels:
    """Keep one live replay and one serial historical replay; cache completed levels."""

    def __init__(self, history, cache):
        self.hist = history
        self.cache = cache
        self.lock = threading.Lock()
        self.days = {}
        self.running = set()
        # The chart may still hold rows from a previous worker after a restart.
        # Give active replays a distinct generation while keeping cached finals intact.
        self._active_epoch = 1 + (time.time_ns() & 0x3fffffff)

    @staticmethod
    def _body(state, rows=(), profile=None, message="", epoch=1):
        return {"state": state, "rows": rows, "profile": profile, "message": message,
                "epoch": epoch, "final": state == "ready"}

    def _saved(self, day):
        try:
            data = json.loads((self.cache / f"{day}.json").read_text())
            if data["day"] == day and data["columns"] == list(core.COLUMNS) and data["body"]["final"]:
                return data["body"]
        except (OSError, ValueError, KeyError, TypeError):
            pass
        return self._body("waiting", epoch=self._active_epoch)

    def _save(self, day, body):
        self.cache.mkdir(parents=True, exist_ok=True)
        file = self.cache / f"{day}.json"
        staged = file.with_suffix(".tmp")
        staged.write_text(json.dumps({"day": day, "columns": core.COLUMNS, "body": body},
                                     separators=(",", ":")))
        staged.replace(file)

    def _checkpoint(self, day, start, end, symbols, quotes, trades):
        """Persist verified GTH inputs so a replay can skip work already done."""
        directory = self.cache / f".prefix-{day}"
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        file = directory / f"{start // core.NS}-{end // core.NS}.npz"
        with tempfile.NamedTemporaryFile(dir=directory, delete=False) as staged:
            temporary = Path(staged.name)
            try:
                np.savez_compressed(staged, symbols=np.asarray(list(symbols)), ids=list(symbols.values()),
                                    verified=True,
                                    **{f"q{i}": col for i, col in enumerate(quotes)},
                                    **{f"t{i}": col for i, col in enumerate(trades)})
                staged.flush()
                temporary.replace(file)
            finally:
                temporary.unlink(missing_ok=True)

    def _restore_checkpoints(self, day, start, limit, symbols):
        checkpoints = {}
        midnight = core.ny_ns(day, "00:00")
        for file in sorted((self.cache / f".prefix-{day}").glob("*.npz")):
            try:
                lower, upper = (int(part) * core.NS for part in file.stem.split("-"))
                if not start <= lower < upper <= limit:
                    continue
                with np.load(file, allow_pickle=False) as data:
                    if upper == midnight and upper - lower == core.MINUTE and not data.get("verified", False):
                        continue
                    ids = {int(iid): symbols.get((root, int(expiry), int(strike), call))
                           for iid, (root, expiry, strike, call) in zip(data["ids"], data["symbols"], strict=True)}
                    quotes = [data[f"q{i}"] for i in range(4)]
                    trades = [data[f"t{i}"] for i in range(6)]
                # Compare with the inventory captured with the block. The current chain can have new strikes.
                if not _complete_quotes(quotes, lower, upper, len(ids)):
                    continue
                mapped = []
                for block in (quotes, trades):
                    remapped = np.asarray([ids[iid] or 0 for iid in block[1]], dtype=np.int64)
                    keep = remapped != 0
                    mapped.append([block[0][keep], remapped[keep], *(col[keep] for col in block[2:])])
                if len(mapped[0][0]):
                    checkpoints[lower] = upper, *mapped
            except (OSError, ValueError, KeyError, TypeError, BadZipFile):
                continue
        return checkpoints

    def get(self, day, after, recent):
        with self.lock:
            for old in tuple(self.days):
                if old not in recent:
                    self.days.pop(old)
            record = self.days.get(day)
            if record is None:
                record = self.days[day] = _Session(self._saved(day))
            active = day == recent[0]
            if (not record.body["final"] and not record.running and active not in self.running
                    and time.monotonic() >= record.retry_at):
                record.running = True
                self.running.add(active)
                threading.Thread(target=self._run, args=(day, record, active), daemon=True).start()
            return {**record.body, "rows": [r for r in record.body["rows"] if r[0] > after]}

    def _run(self, day, record, active):
        missing_before = len(record.missing)
        try:
            asyncio.run(self._collect(day, record, active))
            if record.body["final"]:
                self._save(day, record.body)
                shutil.rmtree(self.cache / f".prefix-{day}", ignore_errors=True)
        except Exception as exc:
            logging.getLogger("atas-gex").warning("SPXW GTH %s: %s", day, exc)
            with self.lock:
                if not record.body["final"]:
                    record.body = {**record.body, "state": "recovering", "message": "隔夜行情重试中"}
        finally:
            with self.lock:
                self.running.discard(active)
                record.running = False
                unresolved = record.body["state"] == "ready" and not record.body["final"]
                wait = _GAP_RETRY if unresolved and len(record.missing) >= missing_before else 20
                record.retry_at = time.monotonic() + wait

    async def _collect(self, day, record, active):
        start, end = window(day)
        midnight = core.ny_ns(day, "00:00")
        contracts = await self._contracts(day, start)
        symbols = dict(zip(contracts["raw_symbol"], map(int, contracts["instrument_id"])))
        query = {"expiration": contracts["raw_symbol"][0][1], "strike": "*", "right": "both"}
        missing = record.missing
        next_probe = time.monotonic() + _GAP_RETRY
        blocks = {}
        rows = []
        profile = None
        epoch = record.body["epoch"] + int(bool(record.body["rows"]))

        def available_cut():
            return min(end, (time.time_ns() - _REST_MARGIN) // core.MINUTE * core.MINUTE)

        def publish(lower, cut, available):
            nonlocal profile
            gaps = [(gap_start, gap_end) for gap_start, gap_end in missing.items() if gap_start < cut]
            if lower < cut and blocks:
                q_blocks, t_blocks = zip(*(block for _, block in sorted(blocks.items())))
                tb = core.Tables(contracts["instrument_id"], contracts["strike"], contracts["is_call"],
                                 contracts["expiry_ns"], contracts["oi"], *_combine(q_blocks, ()), *_combine(t_blocks, ()))
                computed = core.compute(day, tb, (cut - start) // core.MINUTE, (lower - start) // core.MINUTE,
                                        start_ns=start, session_minutes=(end - start) // core.MINUTE)
                admitted = [row for row in computed if not any(a < row["ts"] * core.NS <= b for a, b in gaps)]
                rows.extend(core.flat(row) for row in admitted)
                if admitted:
                    last = admitted[-1]
                    profile = {"ts": last["ts"], "bars": core.profile(last)}
            fresh = rows and abs(available // core.NS - rows[-1][0]) <= 180
            state = "ready" if cut == end else "recovering" if gaps else (
                "live" if cut == available and fresh else "catching_up")
            message = ""
            if gaps:
                message = _MISSING_PREFIX if cut >= midnight and any(a < midnight for a, _ in gaps) else _INCOMPLETE
            current_profile = profile if profile and rows and profile["ts"] == rows[-1][0] else None
            body = self._body(state, tuple(rows), current_profile, message, epoch)
            body["final"] = state == "ready" and not gaps
            with self.lock:
                if self.days.get(day) is not record:
                    return
                old_last = record.body["rows"][-1][0] if record.body["rows"] else 0
                if state == "ready" or (rows and rows[-1][0] >= old_last) or not old_last:
                    record.body = body

        async with self.hist.client() as http:
            async def fetch(lower, upper):
                quotes, trades = await self._market(http, query, symbols, lower, upper)
                if not _complete_quotes(quotes, lower, upper, len(symbols)):
                    return None
                try:
                    self._checkpoint(day, lower, upper, symbols, quotes, trades)
                except OSError as exc:
                    logging.getLogger("atas-gex").warning("SPXW GTH checkpoint %s: %s", day, exc)
                return quotes, trades

            async def probe_missing():
                lower = next(iter(missing))
                upper = missing.pop(lower)
                missing[lower] = upper  # Let other gaps get a turn even if this one remains unavailable.
                try:
                    return lower, upper, await fetch(lower, upper)
                except Exception as exc:
                    logging.getLogger("atas-gex").warning("SPXW GTH gap %s: %s", day, exc)
                    return lower, upper, None

            repaired = None
            if missing and record.body["state"] == "ready":
                lower, upper, repaired = await probe_missing()
                if repaired is None:
                    return
                del missing[lower]

            restored = self._restore_checkpoints(day, start, available_cut(), symbols)
            if repaired is not None:
                restored[lower] = upper, *repaired
            cursor = start
            probe = None
            try:
                while self.days.get(day) is record:
                    available = available_cut()
                    if probe is not None and probe.done():
                        lower, _, repaired = probe.result()
                        if repaired is not None:
                            del missing[lower]
                            blocks[lower] = repaired
                            rows[:] = [row for row in rows if row[0] <= lower // core.NS]
                            epoch += 1
                            publish(lower, cursor, available)
                        probe = None
                        next_probe = time.monotonic() + (_GAP_RETRY if repaired is None else 0)

                    if cursor == end:
                        break
                    if cursor in restored:
                        lower = cursor
                        while cursor in restored:
                            upper, quotes, trades = restored.pop(cursor)
                            blocks[cursor] = quotes, trades
                            missing.pop(cursor, None)
                            cursor = upper
                        publish(lower, cursor, available)
                        continue

                    cut = min(available, cursor + _BUCKET, midnight if cursor < midnight else end,
                              min((saved for saved in restored if saved > cursor), default=end))
                    if cut <= cursor:
                        if active and missing and probe is None and time.monotonic() >= next_probe:
                            probe = asyncio.create_task(probe_missing())
                        await asyncio.sleep(3)
                        continue

                    if cursor in missing:
                        cut = missing[cursor]
                        publish(cut, cut, available)
                    else:
                        block = await fetch(cursor, cut)
                        if block is None:
                            missing[cursor] = cut
                            publish(cut, cut, available)
                        else:
                            blocks[cursor] = block
                            publish(cursor, cut, available)
                    cursor = cut
            finally:
                if probe is not None:
                    probe.cancel()
                    await asyncio.gather(probe, return_exceptions=True)

    async def _contracts(self, day, start):
        async with self.hist.client() as http:
            return await self.hist._contracts(http, day, start, fetch_interest=False)

    async def _market(self, http, query, symbols, start, end):
        q, t = [], []
        for day, lower, upper in calendar_ranges(start, end):
            params = {**query, "date": day.replace("-", "")}
            lower_clock = "00:00:00.000" if _clock(lower) == "23:59:59.999" else None
            # The midnight cut gets its quote from the new calendar date. For a
            # standalone last minute, also check whether the previous date was available.
            midnight_cut = lower == start and upper == end - _MS and end - start == core.MINUTE
            quote_start = lower - core.MINUTE if midnight_cut else lower
            tasks = (
                asyncio.create_task(self.hist._range(http, "history/quote", {**params, "interval": "1m"},
                                                    symbols, quote_start, upper, False, start_clock=lower_clock)),
                asyncio.create_task(self.hist._range(http, "history/trade_quote", {**params, "exclusive": "true",
                    "use_time_based_trade_quote": "false"}, symbols, lower, upper, True, start_clock=lower_clock)),
            )
            try:
                a, b = await asyncio.gather(*tasks)
            finally:
                for task in tasks:
                    task.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)
            if midnight_cut:
                anchor = a[0] == start
                if not _complete_quotes([col[anchor] for col in a], quote_start, start, len(symbols)):
                    break
            unique = a[0] > start
            q.append([col[unique] for col in a])
            t.append(b)
        return _combine(q, (np.int64, np.int64, float, float)), _combine(t, (np.int64, np.int64, float, float, float, float))
