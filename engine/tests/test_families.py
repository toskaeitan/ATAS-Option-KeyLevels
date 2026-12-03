"""Offline contract tests. Fabricated option tables here are calculation fixtures, not market data."""
import sys
import unittest
import json
import tempfile
import threading
import urllib.request
import urllib.error
from types import SimpleNamespace
from unittest.mock import patch
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
import families
import feed
import server
from calculation_fixture import tables


class ExpiryTests(unittest.TestCase):
    def test_ndxp_third_friday_is_pm_not_am(self):
        day = "2026-10-16"
        midnight = int(datetime.fromisoformat(day).replace(tzinfo=timezone.utc).timestamp()) * core.NS
        mask, expiry = core.nearest_expiry(np.array(["NDXP"]), np.array([midnight]), day)
        self.assertEqual(expiry, core.ny_ns(day, "16:00"))
        self.assertEqual(mask.tolist(), [True])

    def test_spxw_pm_and_spx_am_rules_unchanged(self):
        day = "2026-10-16"
        midnight = int(datetime.fromisoformat(day).replace(tzinfo=timezone.utc).timestamp()) * core.NS
        mask, expiry = core.nearest_expiry(np.array(["SPX", "SPXW"]), np.array([midnight, midnight]), day)
        self.assertEqual(expiry, core.ny_ns(day, "16:00"))
        self.assertEqual(mask.tolist(), [False, True])


class IdentityTests(unittest.TestCase):
    def test_identity_no_numeric_guessing(self):
        nq, es = families.get("NDXP"), families.get("SPXW")
        self.assertFalse(nq.accepts({}))
        self.assertFalse(nq.accepts(es.identity()))
        self.assertFalse(nq.accepts({"underlying": "NDXP", "units": "SPX index points"}))
        self.assertTrue(nq.accepts(nq.identity()))
        self.assertTrue(es.accepts({}))
        self.assertFalse(es.accepts(nq.identity()))

    def test_gateway_error_never_returns_key_or_control_characters(self):
        session = feed.LiveSession("fixture-secret-key", "2026-10-16",
            {"raw_symbol": [], "instrument_id": []}, underlying="NDXP")
        event = type("ErrorMsg", (), {"err": "denied fixture-secret-key\nfor account\x1b[1m"})()
        session._on_record(event)
        self.assertNotIn("fixture-secret-key", session.error)
        self.assertNotIn("\n", session.error)
        self.assertNotIn("\x1b", session.error)

    def test_raw_cache_requires_matching_manifest(self):
        hist = feed.Historical.__new__(feed.Historical)
        hist.family = families.get("NDXP")
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "manifest.json"
            for identity in ({}, families.get("SPXW").identity(), hist.family.identity()):
                path.write_text(json.dumps({"dataset": feed.DATASET, "day": "2026-10-16", **identity}))
                self.assertEqual(hist._cache_matches(path, "2026-10-16"), identity == hist.family.identity())
            self.assertFalse(hist._cache_matches(path, "2026-10-15"))

    def test_ndxp_does_not_admit_spx_archive_or_cache(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            archive = root / "archive"
            archive.mkdir()
            (archive / "2026-10-16.json").write_text('{"snapshots":[]}')
            args = SimpleNamespace(underlying="NDXP", data=root, env="", rate=300, max_devices=2,
                                   max_cost=0, max_age_days=120)
            with patch.dict(server.os.environ, {"DATABENTO_OPRA_API_KEY": "fixture-not-a-key"}), \
                 patch.object(server.feed, "Historical"), patch.object(server.threading.Thread, "start"), \
                 patch.object(server.feed, "today_ny", return_value="2026-10-19"), \
                 patch.object(server, "ARCHIVE", archive):
                engine = server.Engine(args)
                path = engine.data / "levels" / "2026-10-16.json"
                self.assertEqual(engine.data, root / "NDXP")
                path.write_text(json.dumps({"day": "2026-10-16", "columns": core.COLUMNS, "rows": [[1]],
                                            **families.get("SPXW").identity()}))
                self.assertEqual(engine._resolve("2026-10-16").state, "queued")
                self.assertTrue(path.exists(), "foreign evidence is preserved but not admitted")
                path.write_text(json.dumps({"day": "2026-10-16", "columns": core.COLUMNS, "rows": [[2]],
                                            **families.get("NDXP").identity()}))
                self.assertEqual(engine._resolve("2026-10-16").rows, [[2]])

    def test_ndxp_quiet_minutes_are_not_loss_or_invented_trades(self):
        # Record-range success does not prove packet continuity; the quality counts say that explicitly.
        tb = SimpleNamespace(q_ts=np.array([core.ny_ns("2026-10-16", "09:31")]),
                             t_ts=np.array([], dtype=np.int64))
        quality = feed.coverage(tb, "2026-10-16", "NDXP")
        self.assertEqual(quality["quiet_trade_minutes"], 390)
        self.assertEqual(quality["quote_silent_minutes"], 388)
        self.assertEqual(quality["missing_minutes"], 0)
        self.assertEqual(quality["continuity"], "not_proven_by_sparse_records")
        self.assertEqual(len(tb.t_ts), 0)
        self.assertEqual(feed.coverage(tb, "2026-10-16", "SPXW")["missing_minutes"], 778)

    def test_cost_ceiling_and_cache_admission_precede_download(self):
        with tempfile.TemporaryDirectory() as tmp:
            hist = feed.Historical.__new__(feed.Historical)
            hist.family = families.get("NDXP")
            hist.raw_dir, hist.spent, hist.max_cost, hist.refresh = Path(tmp), 0.0, 0.0, False
            hist.cost_lock = threading.Lock()
            calls = []
            hist.db = SimpleNamespace(DBNStore=SimpleNamespace(from_file=lambda path: "cached"), BentoServerError=RuntimeError)
            hist.client = SimpleNamespace(metadata=SimpleNamespace(get_cost=lambda **kw: .01),
                                          timeseries=SimpleNamespace(get_range=lambda **kw: calls.append(kw)))
            out = hist.raw_dir / "2026-10-16"
            out.mkdir()
            (out / "2026-10-16-0dte-tcbbo.dbn.zst").write_bytes(b"fixture")
            manifest = out / "manifest.json"
            manifest.write_text(json.dumps({"day": "2026-10-16", "dataset": feed.DATASET,
                                            **hist.family.identity()}))
            self.assertEqual(hist._get("2026-10-16", "tcbbo", ["fixture"], "raw_symbol", 1, 2, True), ("cached", 0.0))
            manifest.write_text(json.dumps({"day": "2026-10-16", "dataset": feed.DATASET,
                                            **families.get("SPXW").identity()}))
            with self.assertRaises(feed.CostExceeded):
                hist._get("2026-10-16", "tcbbo", ["fixture"], "raw_symbol", 1, 2, True)
            self.assertEqual(calls, [])
            for invalid in [float("nan"), float("inf"), -1, 1e-12]:
                hist.client.metadata.get_cost = lambda **kw: invalid
                with self.assertRaises(feed.CostExceeded):
                    hist._get("2026-10-16", "tcbbo", ["fixture"], "raw_symbol", 1, 2, False)
            self.assertEqual(calls, [])

    def test_http_family_metadata_and_cross_family_refusal(self):
        fake = SimpleNamespace(family=families.get("NDXP"), lock=threading.Lock(),
            licensed=lambda token, machine: ({"id": "fixture", "live": True}, ""),
            guard=SimpleNamespace(admit=lambda *args: (0, "")), retry=lambda day: None,
            get=lambda day: server.Day(day, "ready", rows=[[1]], final=True))
        class TestHandler(server.Handler):
            engine = fake
        http = server.ThreadingHTTPServer(("127.0.0.1", 0), TestHandler)
        worker = threading.Thread(target=http.serve_forever, daemon=True)
        worker.start()
        try:
            root = "http://127.0.0.1:" + str(http.server_port)
            for suffix in ("", "&underlying=SPXW"):
                with self.assertRaises(urllib.error.HTTPError) as error:
                    urllib.request.urlopen(root + "/v1/levels?day=2026-10-16" + suffix)
                self.assertEqual(error.exception.code, 409)
            body = json.load(urllib.request.urlopen(root + "/v1/levels?day=2026-10-16&underlying=NDXP"))
            self.assertEqual(body["underlying"], "NDXP")
            self.assertEqual(body["units"], "NDX index points")
            self.assertEqual(body["rows"], [[1]])
        finally:
            http.shutdown(); http.server_close(); worker.join()


class CalculationTests(unittest.TestCase):
    def test_es_matches_frozen_author_calculation(self):
        day, tb = tables()
        expected = json.loads((Path(__file__).parent / "es_author_fixture.json").read_text())
        actual = core.compute(day, tb, cuts=6)
        self.assertEqual([core.flat(r) for r in actual], expected["rows"])
        self.assertEqual(core.profile(actual[-1]), expected["profile"])

    def test_ndxp_top_two_strengths_survive_outside_old_profile_window(self):
        day, tb = tables(31000, (-200, -100, 0, 200, 300))
        rows = core.compute(day, tb, cuts=6, underlying="NDXP")
        self.assertEqual(len(rows), 6)
        last = rows[-1]
        proof = dict(core.profile(last, "NDXP"))
        for k in last["c"][:2] + last["p"][:2]:
            self.assertIn(k, proof)
            self.assertNotEqual(proof[k], 0)
        self.assertTrue(any(abs(k - last["spot"]) > 150 for k in last["c"][:2]))
        for cuts in range(1, 7):
            prefix = core.compute(day, tb, cuts=cuts, underlying="NDXP")
            self.assertEqual([core.flat(r) for r in prefix], [core.flat(r) for r in rows[:cuts]])
        self.assertEqual(rows[0]["spot"], 31000)

    def test_future_spot_move_cannot_admit_far_strike_into_earlier_cut(self):
        day, tb = tables(31000, (-200, 0, 200, 1500, 1700), cuts=2)
        n = len(tb.instrument_id)
        for minute, spot in enumerate((31000, 31800)):
            segment = slice(minute * n, (minute + 1) * n)
            t = (tb.expiry_ns - tb.q_ts[segment]) / core.NS / core.YEAR_SECONDS
            mid = core._price(spot, tb.strike, t, np.full(n, .8), tb.is_call)
            tb.q_bid[segment], tb.q_ask[segment] = mid - .001, mid + .001
        tb.t_size[6] = 1e20  # large fabricated out-of-window call, not market data
        early = core.compute(day, tb, cuts=1, underlying="NDXP")
        later = core.compute(day, tb, cuts=2, underlying="NDXP")
        self.assertEqual(core.flat(early[0]), core.flat(later[0]))
        self.assertEqual(early[0]["gex_vol"], later[0]["gex_vol"])


if __name__ == "__main__":
    unittest.main()
