"""Premarket snapshots use the upcoming expiry and its prior-session observations."""
import asyncio
import asyncio
from datetime import date, datetime
import threading
import tempfile
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

import numpy as np

from test_theta_history import terminal
import core
import premarket
from premarket import PremarketBrief, recent_days, target_day
from theta_history import ThetaHistorical


class PremarketTests(unittest.TestCase):
    def test_identical_nq_inputs_reuse_the_forecast_during_interest_polling(self):
        day, prior = date(2026, 12, 3), date(2026, 12, 2)
        cut = core.ny_ns(prior.isoformat(), "15:59")
        symbol = ("NDXP", 20261203, 27500000, "C")
        history = Mock(family=Mock(underlying="NDXP", scale=4))
        brief = PremarketBrief(history)
        brief._opening_interest = AsyncMock(side_effect=[({}, 10), ({}, 20), ({symbol: (cut, 5)}, 30)])
        inputs = (None, None, None, 27500.0, 0.01, core.ny_ns(day.isoformat(), "16:00"))
        with patch.object(premarket, "_levels", side_effect=lambda *a, **k: {"model_inputs": inputs}), \
                patch.object(premarket, "_gamma_model", side_effect=[{"roots": [[1]]}, {"roots": [[2]]}, {"roots": [[3]]}]) as model:
            async def poll():
                return [await brief._snapshot(None, day, prior, day, cut, {symbol: 2.0}, {symbol: 11}) for _ in range(3)]

            first, unchanged, revised = asyncio.run(poll())
        self.assertEqual(model.call_count, 2)
        self.assertIs(first["zero_gamma_estimate"], unchanged["zero_gamma_estimate"])
        self.assertEqual((first["refresh_at"], unchanged["refresh_at"], revised["refresh_at"]), (10, 20, 30))
        self.assertEqual(revised["zero_gamma_estimate"]["roots"], [[2]])

    def test_new_york_session_rolls_after_evening_and_skips_weekend(self):
        self.assertEqual(target_day(datetime(2026, 12, 3, 15, 59, tzinfo=core.NEW_YORK)), "2026-12-03")
        self.assertEqual(target_day(datetime(2026, 12, 3, 18, 0, tzinfo=core.NEW_YORK)), "2026-12-04")
        self.assertEqual(target_day(datetime(2026, 12, 4, 20, 0, tzinfo=core.NEW_YORK)), "2026-12-07")

    def test_window_covers_today_and_four_preceding_weekdays(self):
        self.assertEqual(recent_days("2026-12-07"), ("2026-12-07", "2026-12-04", "2026-12-03", "2026-12-02", "2026-12-01"))

    def test_post_midnight_restore_waits_for_a_consistent_chain(self):
        day, prior = date(2026, 12, 3), date(2026, 12, 2)
        now = lambda: datetime(2026, 12, 3, 1, 46, tzinfo=core.NEW_YORK)
        brief = PremarketBrief(None, now=now)
        symbol = ("NDXP", 20261203, 27500000, "C")
        self.assertFalse(brief._chain_is_stable(day, prior, {symbol: 1.0}, {symbol: 1}))
        self.assertFalse(brief._chain_is_stable(day, prior, {symbol: 1.0}, {symbol: 8}))
        self.assertTrue(brief._chain_is_stable(day, prior, {symbol: 1.0}, {symbol: 8}))

    def test_upcoming_chain_requires_matching_observations_across_midnight(self):
        for day, prior in ((date(2026, 12, 3), date(2026, 12, 2)), (date(2026, 12, 7), date(2026, 12, 4))):
            with self.subTest(day=day):
                now = datetime(2026, 12, prior.day, 18, 0, tzinfo=core.NEW_YORK)
                brief = PremarketBrief(None, now=lambda: now)
                symbol = ("NDXP", int(day.strftime("%Y%m%d")), 27500000, "C")
                quotes = {symbol: 1.0}
                self.assertFalse(brief._chain_is_stable(day, prior, quotes, {symbol: 1}))
                now = datetime(2026, 12, prior.day + 1, 1, 46, tzinfo=core.NEW_YORK)
                self.assertFalse(brief._chain_is_stable(day, prior, quotes, {symbol: 8}))
                self.assertTrue(brief._chain_is_stable(day, prior, quotes, {symbol: 8}))

    def test_open_interest_retries_partial_publication_until_opening(self):
        day, root, expiry = "2026-12-03", "NDXP", 20261203
        first = (root, expiry, 21975000, "P")
        second = (root, expiry, 22000000, "C")
        header = ("symbol", "expiration", "strike", "right", "timestamp", "open_interest")
        replies = iter([
            (200, [header, (root, day, 21975, "PUT", day + "T06:30:00.000", 100),
                   (root, day, 22000, "CALL", day + "T06:32:00.000", 9999)]),
            (200, [header, (root, day, 21975, "PUT", day + "T06:29:00.000", 25),
                   (root, day, 22000, "CALL", day + "T06:32:00.000", 80)]),
            (472, []),
            (200, [header, (root, day, 22000, "CALL", day + "T09:30:00.000", 85),
                   (root, day, 21975, "PUT", day + "T09:31:00.000", 5555)]),
        ])

        def handler(path, params):
            self.assertTrue(path.endswith("/open_interest"))
            self.assertEqual(params["date"], ["20261203"])
            return next(replies)

        with terminal(handler) as url:
            history = ThetaHistorical(url, root, threading.BoundedSemaphore(4))
            now = datetime(2026, 12, 3, 6, 31, tzinfo=core.NEW_YORK)
            brief = PremarketBrief(history, now=lambda: now)

            async def fetch():
                async with history.client() as http:
                    return await brief._opening_interest(http, {"expiration": day}, day, expiry)

            records, retry = asyncio.run(fetch())
            self.assertEqual(records, {first: (core.ny_ns(day, "06:30"), 100)})
            self.assertEqual(retry, core.ny_ns(day, "06:36") // core.NS)
            now = datetime(2026, 12, 3, 6, 36, tzinfo=core.NEW_YORK)
            records, _ = asyncio.run(fetch())
            merged = {first: (core.ny_ns(day, "06:30"), 100), second: (core.ny_ns(day, "06:32"), 80)}
            self.assertEqual(records, merged)
            now = datetime(2026, 12, 3, 9, 29, tzinfo=core.NEW_YORK)
            records, retry = asyncio.run(fetch())
            self.assertEqual(records, merged)
            self.assertEqual(retry, core.ny_ns(day, "09:30") // core.NS)
            now = datetime(2026, 12, 3, 9, 30, tzinfo=core.NEW_YORK)
            records, retry = asyncio.run(fetch())
            self.assertEqual(records, {**merged, second: (core.ny_ns(day, "09:30"), 85)})
            self.assertEqual(retry, 0)

    def test_missing_open_session_is_not_replaced_by_older_chain(self):
        asked = []

        def handler(path, params):
            if path.endswith("/expirations"):
                return 200, [("symbol", "expiration"), ("NDXP", "2026-12-03")]
            if path.endswith("/on_date"):
                self.assertEqual(params["date"], ["20261202"])
                return 200, [("type", "open", "close"), ("open", "09:30:00", "16:00:00")]
            if path.endswith("/eod"):
                asked.append(params["start_date"][0])
                return 472, []
            self.fail(path)

        with terminal(handler) as url:
            history = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            with self.assertRaisesRegex(LookupError, "2026-12-02"):
                PremarketBrief(history).load("2026-12-03")
        self.assertEqual(asked, ["2026-12-02"])

    def test_previous_session_uses_only_surviving_expiry_for_both_roots(self):
        for root, spot, clock, last_trade in (("NDXP", 22000, "15:59", "16:14:59"),
                                               ("SPXW", 6000, "15:59", "16:14:59"),
                                               ("NDXP", 22000, "12:59", "13:14:59")):
            with self.subTest(root=root, clock=clock):
                seen = []
                prior, expires = "2026-12-02", "2026-12-03"
                cut = prior + "T" + clock + ":00.000"
                strikes = [spot - 25, spot, spot + 25]

                def handler(path, params):
                    seen.append((path, params))
                    self.assertEqual(params["symbol"], [root])
                    if path.endswith("/expirations"):
                        return 200, [("symbol", "expiration"), (root, prior), (root, expires),
                                     (root, "2026-12-04")]
                    self.assertEqual(params["expiration"], [expires])
                    if path.endswith("/eod"):
                        return 200, [("symbol", "expiration", "strike", "right", "created", "volume", "last_trade"),
                                     (root, prior, spot, "CALL", prior + "T17:15:00.000", 999999, prior + "T" + last_trade),
                                     *((root, expires, k, side, prior + "T17:15:00.000",
                                        100 if (k, side) in ((spot + 25, "CALL"), (spot - 25, "PUT")) else 1,
                                        prior + "T" + last_trade)
                                       for k in strikes for side in ("CALL", "PUT"))]
                    self.assertEqual(params["date"], [prior.replace("-", "")])
                    self.assertEqual(params["start_time"], [clock + ":00.000"])
                    t = (core.ny_ns(expires, "16:00") - core.ny_ns(prior, clock)) / core.NS / core.YEAR_SECONDS
                    quotes = []
                    for k in strikes:
                        for side in ("CALL", "PUT"):
                            mid = float(core._price(spot, k, t, 0.20, np.asarray(side == "CALL")))
                            quotes.append((root, expires, k, side, cut, mid - 0.05, mid + 0.05))
                    return 200, [("symbol", "expiration", "strike", "right", "timestamp", "bid", "ask"), *quotes]

                def with_interest(path, params):
                    if path.endswith("/open_interest"):
                        self.assertEqual(params["date"], ["20261203"])
                        return 200, [("symbol", "expiration", "strike", "right", "timestamp", "open_interest"),
                                     (root, expires, strikes[0], "PUT", expires + "T06:30:00.000", 200),
                                     (root, expires, strikes[1], "CALL", expires + "T06:30:00.000", 200),
                                     (root, expires, strikes[2], "CALL", expires + "T09:31:00.000", 100000)]
                    return handler(path, params)

                with tempfile.TemporaryDirectory() as cache, terminal(with_interest) as url:
                    history = ThetaHistorical(url, root, threading.BoundedSemaphore(4))
                    now = lambda: datetime(2026, 12, 4, 9, 30, tzinfo=core.NEW_YORK)
                    brief = PremarketBrief(history, now=now, cache=Path(cache)).load(expires)
                    requests = len(seen)
                    restored = PremarketBrief(history, now=now, cache=Path(cache)).load(expires)
                    self.assertEqual(brief, restored)
                    self.assertEqual(len(seen), requests, "the same surviving chain is available after restart")
                self.assertEqual(brief["expiry"], expires)
                self.assertEqual(brief["source_day"], prior)
                self.assertEqual(brief["cut"], core.ny_ns(prior, clock) // core.NS)
                self.assertAlmostEqual(brief["spot"], spot)
                self.assertEqual(brief["calls"][0][0], spot + 25)
                self.assertEqual(brief["puts"][0][0], spot - 25)
                profile = brief["profile"]
                self.assertEqual(profile["ts"], brief["cut"])
                values = dict(profile["bars"])
                self.assertGreater(values[spot + 25], 0)
                self.assertLess(values[spot - 25], 0)
                self.assertNotIn(spot, values, "expired volume does not enter the signed distribution")
                if root == "NDXP":
                    estimate = brief["zero_gamma_estimate"]
                    self.assertEqual(estimate["start"], core.ny_ns(prior, "18:00") // core.NS)
                    self.assertEqual(len(estimate["roots"]), 931)
                    self.assertEqual(estimate["spot"], spot)
                    self.assertAlmostEqual(estimate["roots"][0][0], spot, delta=2)
                    self.assertNotAlmostEqual(estimate["roots"][-1][0], spot, delta=3)
                    self.assertAlmostEqual(estimate["close_roots"][0], spot, delta=2)
                    self.assertNotEqual(estimate["close_roots"], estimate["roots"][-1])
                else:
                    self.assertNotIn("zero_gamma_estimate", brief)
                self.assertEqual(len(seen), 3)
