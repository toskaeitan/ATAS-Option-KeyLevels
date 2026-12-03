"""SPXW trading-date boundaries and overnight replay cuts."""
import asyncio
from datetime import datetime
import unittest
import tempfile
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import numpy as np

from test_theta_history import terminal
import core
from overnight import OvernightLevels, _Session, calendar_ranges, latest_day, window


def option_inputs(start, end, *, complete=True, no_nbbo=()):
    cuts = np.arange(start + core.MINUTE, end + 1, core.MINUTE, dtype=np.int64)
    ts = np.repeat(cuts, 2)
    ids = np.tile([1, 2] if complete else [1, 1], len(cuts))
    bid = np.where(np.isin(ts, no_nbbo), 0., 11.)
    ask = np.full(len(ts), 12.)
    return [ts, ids, bid, ask]


class OvernightTests(unittest.TestCase):
    def test_session_rolls_at_gth_open_through_midnight_and_weekend(self):
        ny = core.NEW_YORK
        self.assertEqual(latest_day(datetime(2026, 12, 2, 20, 14, tzinfo=ny)), "2026-12-02")
        self.assertEqual(latest_day(datetime(2026, 12, 2, 20, 15, tzinfo=ny)), "2026-12-03")
        self.assertEqual(latest_day(datetime(2026, 12, 3, 0, 0, tzinfo=ny)), "2026-12-03")
        self.assertEqual(latest_day(datetime(2026, 12, 4, 22, tzinfo=ny)), "2026-12-04")
        self.assertEqual(latest_day(datetime(2026, 12, 6, 20, 15, tzinfo=ny)), "2026-12-07")

    def test_saved_sessions_are_separate_and_survive_worker_restart(self):
        recent = ("2026-12-03", "2026-12-02", "2026-12-01")
        with tempfile.TemporaryDirectory() as temp:
            replay = OvernightLevels(None, Path(temp))
            for day in recent[1:]:
                cut = window(day)[0] // core.NS + 60
                replay._save(day, replay._body("ready", [[cut, *([None] * (len(core.COLUMNS) - 1))]]))
            restored = OvernightLevels(None, Path(temp))
            for day in reversed(recent[1:]):
                body = restored.get(day, 0, recent)
                self.assertTrue(body["final"])
                self.assertEqual(body["rows"][0][0], window(day)[0] // core.NS + 60)
                self.assertEqual(restored.get(day, body["rows"][0][0], recent)["rows"], [])

    def test_active_session_restart_invalidates_the_charts_previous_rows(self):
        day = "2026-12-03"
        with tempfile.TemporaryDirectory() as temp:
            cache = Path(temp)
            with patch("overnight.time.time_ns", return_value=1_796_279_000_100_000_000):
                first = OvernightLevels(None, cache)
            with patch("overnight.time.time_ns", return_value=1_796_279_001_200_000_000):
                restarted = OvernightLevels(None, cache)
            old_epoch = first._saved(day)["epoch"]
            new_epoch = restarted._saved(day)["epoch"]
            self.assertNotEqual(old_epoch, new_epoch)
            self.assertEqual(restarted._saved(day)["epoch"], new_epoch)

    def test_rest_ranges_split_at_calendar_midnight_with_no_lost_trades_or_future_rows(self):
        middle = core.ny_ns("2026-12-03", "00:00")
        res = list(calendar_ranges(middle - core.MINUTE, middle + core.MINUTE))
        self.assertEqual(res, [
            ("2026-12-02", middle - core.MINUTE, middle - 1_000_000),
            ("2026-12-03", middle - 1_000_000, middle + core.MINUTE),
        ])

    def test_same_session_restart_restores_pre_midnight_market_inputs(self):
        day = "2026-12-03"
        start, _ = window(day)
        first = start + core.MINUTE
        second = first + core.MINUTE
        symbols = {("SPXW", 20261203, 7400000, "C"): 1, ("SPXW", 20261203, 7400000, "P"): 2}
        q = [np.array([first, first]), np.array([1, 2]), np.array([11., 12.]), np.array([12., 13.])]
        t = [np.array([first]), np.array([2]), *[np.array([n]) for n in (12., 2., 11., 12.)]]
        with tempfile.TemporaryDirectory() as temp:
            cache = Path(temp)
            OvernightLevels(None, cache)._checkpoint(day, start, first, symbols, q, t)
            OvernightLevels(None, cache)._checkpoint(day, first, second, symbols,
                                                    [q[0] + core.MINUTE, *q[1:]], [t[0] + core.MINUTE, *t[1:]])
            restored = OvernightLevels(None, cache)
            new_symbols = {symbol: iid + 2 for symbol, iid in symbols.items()}
            new_symbols[("SPXW", 20261203, 7410000, "C")] = 5
            checkpoints = restored._restore_checkpoints(day, start, second, new_symbols)
            self.assertEqual({lower: saved[0] for lower, saved in checkpoints.items()}, {start: first, first: second})
            _, saved_q, saved_t = checkpoints[start]
            np.testing.assert_array_equal(saved_q[0], q[0])
            np.testing.assert_array_equal(saved_q[1], [3, 4])
            np.testing.assert_array_equal(saved_t[1], [4])
            np.testing.assert_array_equal(saved_t[3], t[3])

    def test_restart_refetches_a_partial_legacy_checkpoint_and_reuses_its_complete_suffix(self):
        self.assert_partial_replay(legacy=True)

    def test_partial_live_pair_is_retried_without_refetching_its_complete_suffix(self):
        self.assert_partial_replay(legacy=False)

    def assert_partial_replay(self, legacy):
        day = "2026-12-03"
        start = core.ny_ns(day, "00:00")
        split, end = start + 2 * core.MINUTE, start + 4 * core.MINUTE
        raw_symbols = [("SPXW", 20261203, 7400000, side) for side in ("C", "P")]
        symbols = dict(zip(raw_symbols, (1, 2)))
        late_pair = [np.array([end]), np.array([1]), *[np.array([n]) for n in (12., 2., 11., 12.)]]
        no_trades = [c[:0] for c in late_pair]
        with tempfile.TemporaryDirectory() as temp:
            cache = Path(temp)
            if legacy:
                previous = OvernightLevels(None, cache)
                previous._checkpoint(day, start, split, symbols, option_inputs(start, split, complete=False), no_trades)
                previous._checkpoint(day, split, end, symbols, option_inputs(split, end), late_pair)
            replay = OvernightLevels(MagicMock(), cache)
            record = replay.days[day] = _Session(replay._body("waiting"))
            replay._contracts = AsyncMock(return_value={"raw_symbol": raw_symbols, "instrument_id": np.array([1, 2]),
                "strike": np.array([7400., 7400.]), "is_call": np.array([True, False]),
                "expiry_ns": core.ny_ns(day, "16:00"), "oi": np.array([0., 0.])})
            requested = []
            recovered = False

            async def market(http, query, inventory, lower, upper):
                requested.append((lower, upper))
                if lower == start:
                    # One row per contract per minute after recovery. The second minute has no valid NBBO.
                    return option_inputs(lower, upper, complete=recovered, no_nbbo=(split,)), no_trades
                return option_inputs(lower, upper), late_pair

            replay._market = market
            with patch("overnight.window", return_value=(start, end)), patch("overnight._BUCKET", 2 * core.MINUTE), \
                 patch("overnight.time.time_ns", return_value=end+core.MINUTE):
                asyncio.run(replay._collect(day, record, True))
                self.assertFalse(record.body["final"])
                self.assertTrue(record.body["message"])
                self.assertEqual([r[0] for r in record.body["rows"]], [(split + core.MINUTE) // core.NS, end // core.NS])
                self.assertEqual(requested, [(start, split)] if legacy else [(start, split), (split, end)])
                if not legacy:
                    self.assertEqual(len(list((cache / f".prefix-{day}").glob("*.npz"))), 1)
                previous_epoch = record.body["epoch"]

                requested.clear()
                asyncio.run(replay._collect(day, record, True))
                self.assertEqual(requested, [(start, split)])
                self.assertFalse(record.body["final"])

                recovered = True
                requested.clear()
                asyncio.run(replay._collect(day, record, True))
                self.assertEqual(requested, [(start, split)])
                self.assertTrue(record.body["final"])
                self.assertGreater(record.body["epoch"], previous_epoch)
                self.assertEqual([r[0] for r in record.body["rows"]],
                                 [(start + core.MINUTE) // core.NS, (split + core.MINUTE) // core.NS, end // core.NS])

    def test_reuses_saved_morning_even_when_previous_calendar_date_is_empty(self):
        day = "2026-12-03"
        midnight = core.ny_ns(day, "00:00")
        _, close = window(day)
        symbol = ("SPXW", 20261203, 7400000, "C")
        with tempfile.TemporaryDirectory() as temp:
            history = MagicMock()
            replay = OvernightLevels(history, Path(temp))
            cuts = np.arange(midnight + core.MINUTE, close + 1, core.MINUTE)
            q = [cuts, np.ones(len(cuts), dtype=np.int64), np.full(len(cuts), 11.), np.full(len(cuts), 12.)]
            t = [np.array([close]), np.array([1]), *[np.array([n]) for n in (12., 2., 11., 12.)]]
            replay._checkpoint(day, midnight, close, {symbol: 1}, q, t)
            record = replay.days[day] = _Session(replay._body("waiting"))
            replay._contracts = AsyncMock(return_value={"raw_symbol": [symbol], "instrument_id": np.array([1]),
                "strike": np.array([7400.]), "is_call": np.array([True]), "expiry_ns": core.ny_ns(day, "16:00"),
                "oi": np.array([0.])})

            async def only_evening(http, query, symbols, start, end):
                self.assertLess(start, midnight)
                return [c[:0] for c in q], [c[:0] for c in t]

            replay._market = only_evening
            row = {"ts": close // core.NS, "spot": 7400., "zero_gamma": 7410., "c": [], "p": [], "ab": [], "gex_vol": []}
            with patch("overnight.time.time_ns", return_value=close+core.MINUTE), patch.object(core, "compute", return_value=[row]):
                asyncio.run(replay._collect(day, record, True))
            self.assertEqual(record.body["rows"][0][2], 7410.)
            self.assertEqual(record.body["message"], "隔夜开头行情暂缺")
            self.assertFalse(record.body["final"])

    def test_midnight_cut_checks_the_previous_calendar_date_even_without_trades(self):
        day = "2026-12-03"
        midnight = core.ny_ns(day, "00:00")
        start = midnight - core.MINUTE
        symbols = {("SPXW", 20261203, 7400000, side): iid for iid, side in enumerate(("C", "P"), 1)}
        morning = option_inputs(start, midnight)
        evening = option_inputs(start - core.MINUTE, start)
        history = MagicMock()
        replay = OvernightLevels(history, None)
        previous_calendar_available = False

        async def market(http, path, query, inventory, lower, upper, with_trade, **kwargs):
            if with_trade:
                return [c[:0] for c in (*morning, morning[2], morning[3])]
            if query["date"] == "20261202":
                return evening if previous_calendar_available else [c[:0] for c in evening]
            return morning

        history._range = market
        q, _ = asyncio.run(replay._market(None, {}, symbols, start, midnight))
        self.assertEqual(len(q[0]), 0)

        previous_calendar_available = True
        q, trades = asyncio.run(replay._market(None, {}, symbols, start, midnight))
        np.testing.assert_array_equal(q[0], [midnight, midnight])
        self.assertEqual(len(trades[0]), 0)

    def test_an_inflight_gap_probe_leaves_the_live_suffix_free_to_advance(self):
        day = "2026-12-03"
        start = core.ny_ns(day, "00:00")
        first, second, end = [start + n * core.MINUTE for n in (1, 2, 3)]
        raw_symbols = [("SPXW", 20261203, 7400000, side) for side in ("C", "P")]
        with tempfile.TemporaryDirectory() as temp:
            replay = OvernightLevels(MagicMock(), Path(temp))
            record = replay.days[day] = _Session(replay._body("waiting"))
            replay._contracts = AsyncMock(return_value={"raw_symbol": raw_symbols, "instrument_id": np.array([1, 2]),
                "strike": np.array([7400., 7400.]), "is_call": np.array([True, False]),
                "expiry_ns": core.ny_ns(day, "16:00"), "oi": np.array([0., 0.])})

            async def replay_while_waiting():
                release_probe = asyncio.Event()
                probe_in_flight = asyncio.Event()
                real_sleep = asyncio.sleep
                available = first
                first_attempts = 0

                async def market(http, query, inventory, lower, upper):
                    nonlocal first_attempts
                    quotes = option_inputs(lower, upper)
                    no_trades = [c[:0] for c in (*quotes, quotes[2], quotes[3])]
                    if lower == start:
                        first_attempts += 1
                        if first_attempts == 1:
                            return option_inputs(lower, upper, complete=False), no_trades
                        probe_in_flight.set()
                        await release_probe.wait()
                    return quotes, no_trades

                async def next_iteration(_):
                    nonlocal available
                    await real_sleep(0)
                    if available == first and probe_in_flight.is_set():
                        available = second
                    elif available == second and record.body["rows"] and not release_probe.is_set():
                        self.assertEqual([r[0] for r in record.body["rows"]], [second // core.NS])
                        self.assertEqual(record.body["state"], "recovering")
                        release_probe.set()
                    elif len(record.body["rows"]) == 2:
                        available = end

                replay._market = market
                with patch("overnight.window", return_value=(start, end)), patch("overnight._GAP_RETRY", 0), \
                     patch("overnight.time.time_ns", side_effect=lambda: available + 20 * core.NS), \
                     patch("overnight.asyncio.sleep", side_effect=next_iteration):
                    await asyncio.wait_for(replay._collect(day, record, True), 3)

                self.assertEqual(first_attempts, 2)
                self.assertTrue(record.body["final"])
                self.assertEqual([r[0] for r in record.body["rows"]], [cut // core.NS for cut in (first, second, end)])

            asyncio.run(replay_while_waiting())

    def test_compute_accepts_overnight_prefix_longer_than_regular_session(self):
        trading_day = "2026-12-03"
        start, end = window(trading_day)
        self.assertEqual(start, core.ny_ns("2026-12-02", "20:15"))
        self.assertEqual(end, core.ny_ns(trading_day, "09:25"))
        cut = start + 410 * core.MINUTE
        strike = np.array([7400., 7400., 7410., 7410., 7390., 7390.])
        call = np.array([True, False] * 3)
        ids = np.arange(1, 7)
        expires = core.ny_ns(trading_day, "16:00")
        years = (expires - cut) / core.NS / core.YEAR_SECONDS
        mid = core._price(7400., strike, years, 0.20, call)
        tb = core.Tables(ids, strike, call, expires, np.zeros(6), np.full(6, cut), ids,
                         mid - .05, mid + .05, np.array([cut]), np.array([3]),
                         np.array([mid[2]]), np.array([10.]), np.array([mid[2] - .05]),
                         np.array([mid[2] + .05]))
        rows = core.compute(trading_day, tb, 410, 409, "SPXW", start_ns=start, session_minutes=790)
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["ts"], cut // core.NS)
        self.assertEqual(rows[0]["c"], [7410.])
        self.assertEqual(core.compute(trading_day, tb), [])
