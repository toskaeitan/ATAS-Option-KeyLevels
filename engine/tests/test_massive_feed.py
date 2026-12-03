"""Synthetic Massive data checks. No market-data account is needed."""
import os
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
import massive_feed as massive
import server

DAY = "2026-12-02"
OPEN = core.ny_ns(DAY, "09:30")
CUT = OPEN + core.MINUTE


class MassiveTests(unittest.TestCase):
    def test_causal_join_uses_only_prior_quotes_and_last_quote_at_cut(self):
        quotes = [(OPEN + 1, 10., 12.), (OPEN + 2, 12., 14.),
                  (CUT, 13., 15.), (CUT + 1, 14., 16.)]
        trades = [(OPEN + 1, 11., 1.), (OPEN + 2, 12., 2.),
                  (OPEN + 3, 13., 3.)]
        q, t = massive.contract_columns(OPEN, 7, quotes, trades)
        np.testing.assert_array_equal(q[0], [CUT, CUT + core.MINUTE])
        np.testing.assert_array_equal(q[2], [13., 14.])
        np.testing.assert_equal(t[4], [np.nan, 10., 12.])
        np.testing.assert_equal(t[5], [np.nan, 12., 14.])

    def test_same_minute_bridge_does_not_read_future_or_drop_cut(self):
        q, t = massive.contract_columns(OPEN, 1,
            [(CUT, 10., 11.), (CUT + 2, 20., 21.)],
            [(CUT, 11., 1.), (CUT + 1, 11., 1.)])
        np.testing.assert_equal(t[4], [np.nan, 10.])
        np.testing.assert_equal(q[3], [11., 21.])

    def test_quote_subscription_shards_are_complete(self):
        tickers = [f"contract-{i}" for i in range(1656)]
        shards = massive.shard_tickers(tickers, 1000)
        self.assertEqual([len(part) for part in shards], [1000, 656])
        self.assertEqual([name for part in shards for name in part], tickers)
        with self.assertRaises(ValueError):
            massive.shard_tickers(tickers, 1001)

    def test_chain_nearest_pm_and_causal_oi(self):
        def contract(ticker, expiry, oi):
            return {"details": {"ticker": ticker, "expiration_date": expiry,
                       "contract_type": "call", "strike_price": 7400},
                    "open_interest": oi}
        call = "O:SPXW261202C07400000"
        candidates = [contract("O:SPX261202C07400000", DAY, 7),
                      contract("O:SPXW261203C07400000", "2026-12-03", 8),
                      contract(call, DAY, 9)]
        table = massive.contract_table(DAY, "SPXW", candidates, {call: 0})
        self.assertEqual(table["raw_symbol"], [call])
        self.assertEqual(table["expiry_ns"], core.ny_ns(DAY, "16:00"))
        self.assertEqual(table["oi"].tolist(), [0])
        self.assertTrue(table["has_oi"])
        self.assertEqual(massive.contract_table(DAY, "SPXW", candidates)["oi"].tolist(), [9])

    def test_subscription_ack_must_cover_the_whole_chain(self):
        self.assertEqual(massive.ack_topics(
            {"ev": "status", "status": "success", "message": "subscribed to: T.O:X,Q.O:X"}),
            {"T.O:X", "Q.O:X"})
        self.assertEqual(massive.ack_topics(
            {"ev": "status", "status": "success", "message": "subscribed to: T.O:X"}),
            {"T.O:X"})

    def test_live_keeps_exactly_one_cut_and_uses_prefix_quote_only_when_prior(self):
        ticker = "O:SPXW261202C07400000"
        c = massive.contract_table(DAY, "SPXW", [{
            "ticker": ticker, "expiration_date": DAY, "contract_type": "call", "strike_price": 7400,
        }])
        source = massive.MassiveHistorical("fixture", "SPXW")
        session = massive.MassiveSession("fixture", DAY, c, source)
        session._join = CUT + 1
        session._previous_cut = CUT
        session._prefix = massive.contract_columns(OPEN, 1, [(CUT, 10., 11.)], [])
        session._prefix_quotes = {1: (CUT, 10., 11.)}
        session.connected = True
        after = (CUT + 2 * core.NS) // 1_000_000
        session._market({"ev": "T", "sym": ticker, "t": after, "p": 11, "s": 1})
        session._market({"ev": "Q", "sym": ticker, "t": after + 1, "bp": 20, "ap": 21})
        session._market({"ev": "T", "sym": ticker, "t": after + 2, "p": 21, "s": 2})
        session._flush_cut(CUT + core.MINUTE)
        _, tables = session.snapshot()
        self.assertEqual(session.complete_cuts(), 2)
        np.testing.assert_equal(tables.q_ts, [CUT, CUT + core.MINUTE])
        np.testing.assert_equal(tables.t_bid, [10, 20])
        np.testing.assert_equal(tables.t_ask, [11, 21])

    def test_delayed_or_silent_stream_cannot_seal_live_cuts(self):
        source = massive.MassiveHistorical("fixture", "SPXW")
        c = {"raw_symbol": [], "instrument_id": []}
        session = massive.MassiveSession("fixture", DAY, c, source)
        now = CUT + 6 * core.NS
        self.assertLess(session._cut_watermark(now, streaming=True), CUT)
        self.assertGreaterEqual(session._cut_watermark(now, streaming=False), CUT)
        session._last_market_ns = CUT + core.NS
        self.assertGreaterEqual(session._cut_watermark(now, streaming=True), CUT)
        with self.assertRaisesRegex(RuntimeError, "未收到"):
            session._cut_watermark(CUT + 100 * core.NS, streaming=True)

    def test_provider_scope_and_original_cache_are_separate(self):
        with tempfile.TemporaryDirectory() as folder, patch("threading.Thread.start"):
            args = SimpleNamespace(data=Path(folder), underlying="NDXP", provider="massive", env="",
                rate=10, max_devices=1, massive_rest=massive.REST, massive_ws=massive.WS,
                massive_quote_limit=1000)
            with patch.dict(os.environ, {"MASSIVE_API_KEY": "fixture-massive", "DATABENTO_OPRA_API_KEY": "other"}):
                engine = server.Engine(args)
                self.assertEqual(engine.key, "fixture-massive")
                self.assertNotIn("MASSIVE_API_KEY", os.environ)
                self.assertEqual(os.environ["DATABENTO_OPRA_API_KEY"], "other")
            self.assertEqual(engine.data, Path(folder) / "NDXP" / "massive")
            self.assertEqual(engine.health()["provider"], "massive")

    def test_subscription_limit_stops_retry_and_redacts_key(self):
        c = {"raw_symbol": [], "instrument_id": []}
        source = massive.MassiveHistorical("fixture-key", "SPXW")
        session = massive.MassiveSession("fixture-key", DAY, c, source)
        with patch.object(session, "_serve", side_effect=massive.SubscriptionLimit("50 channels: fixture-key")) as connect:
            session.run()
        connect.assert_awaited_once()
        self.assertTrue(session.tainted)
        self.assertFalse(session.connected)
        self.assertTrue(session.health()["entitlement_rejected"])
        self.assertIn("50 channels", session.error)
        self.assertNotIn("fixture-key", session.error)


if __name__ == "__main__":
    unittest.main()
