"""Loopback checks for the dual-family ThetaData engine entrypoint."""
import json
import sys
import tempfile
import threading
import unittest
from argparse import Namespace
from datetime import datetime
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch
from urllib.request import ProxyHandler, build_opener

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class ThetaEngineTests(unittest.TestCase):
    def test_es_background_capture_needs_only_its_actual_overnight_feed(self):
        engine = server.Engine.__new__(server.Engine)
        engine.premarket = None
        engine.overnight = Mock()
        engine._theta_capture(datetime.fromisoformat("2026-12-03T15:00:00+08:00"))
        engine.overnight.get.assert_called_once()
        self.assertEqual(engine.overnight.get.call_args.args[0], "2026-12-03")

    def test_finished_theta_regular_session_is_not_replaced_by_background_backfill(self):
        engine = server.Engine.__new__(server.Engine)
        engine.family = server.families.get("NDXP")
        engine.provider = "thetadata"
        engine.queue = server.deque()
        engine.wake = threading.Event()
        start = server.core.ny_ns("2026-12-02", "09:30") // server.core.NS
        rows = [[start + step * 60, 27599, 27505] for step in range(1, server.core.MINUTES + 1)]
        with tempfile.TemporaryDirectory() as temp:
            engine.data = Path(temp)
            base = engine.data / "levels"
            base.mkdir()
            (base / "2026-12-02.json").write_text(json.dumps({
                "day": "2026-12-02", "source": "live", **engine.family.identity(),
                "rows": rows, "columns": list(server.core.COLUMNS),
            }))
            with patch.object(server.feed, "today_ny", return_value="2026-12-03"):
                cached = engine._resolve("2026-12-02")
            self.assertEqual((cached.state, cached.source, cached.rows, cached.final), ("ready", "live", rows, True))
            self.assertFalse(engine.queue)
            self.assertFalse(engine.wake.is_set())

    def test_incomplete_regular_close_survives_restart_as_pending_backfill(self):
        day = "2026-12-02"
        start = server.core.ny_ns(day, "09:30") // server.core.NS
        rows = [[start + 60, 7400, 7410], [start + 180, 7410, 7420]]
        engine = server.Engine.__new__(server.Engine)
        engine.family, engine.provider = server.families.get("SPXW"), "thetadata"
        engine.lock, engine.wake, engine.queue = threading.Lock(), threading.Event(), server.deque()
        engine.hist = Mock()
        engine.hist.regular_cuts.return_value = server.core.MINUTES
        session = SimpleNamespace(lock=threading.Lock(), tainted=False, generation=1)
        with tempfile.TemporaryDirectory() as temp:
            engine.data = Path(temp)
            (engine.data / "levels").mkdir()
            active = server.Day(day, "live", rows=rows)
            self.assertTrue(engine._finish_live(active, session, 1))
            self.assertFalse(active.final)
            with patch.object(server.feed, "today_ny", return_value="2026-12-03"):
                cached = engine._resolve(day)
            self.assertEqual((cached.state, cached.source, cached.rows, cached.final), ("ready", "live", rows, False))
            self.assertEqual(list(engine.queue), [day])

    def test_partial_history_does_not_overwrite_published_theta_regular_rows(self):
        engine = server.Engine.__new__(server.Engine)
        engine.family, engine.provider = server.families.get("NDXP"), "thetadata"
        engine.lock = threading.Lock()
        day = "2026-12-02"
        start = server.core.ny_ns(day, "09:30") // server.core.NS
        rows = [[start + 60, 27599, 27505], [start + 180, 27600, 27506]]
        cached = server.Day(day, "ready", "", rows, False, "live")
        engine.days, engine.queue = {day: cached}, server.deque([day])
        engine.wake, engine.hist, engine._save = Mock(), Mock(), Mock()
        engine.wake.wait.side_effect = [None, StopIteration]
        engine.hist.day_tables.return_value = (None, {"missing_minutes": 0, "trades": 10})
        engine.hist.regular_cuts.return_value = server.core.MINUTES
        computed = [{"ts": start + 60, "spot": 27500, "zero_gamma": 27400, "c": [], "p": [], "ab": []}]
        with patch.object(server.core, "compute", return_value=computed), patch.object(engine, "_profile", return_value=None):
            with self.assertRaises(StopIteration):
                engine._backfill_loop()
        self.assertEqual((cached.rows, cached.source, cached.final), (rows, "live", False))
        engine._save.assert_not_called()

    def test_background_capture_uses_new_york_session_without_chart_requests(self):
        engine = server.Engine.__new__(server.Engine)
        engine.premarket = Mock()
        engine.overnight = Mock()
        scenarios = (
            ("2026-12-03T06:29:00+08:00", None, None),
            ("2026-12-03T06:30:00+08:00", "2026-12-03", None),
            ("2026-12-03T09:14:00+08:00", "2026-12-03", None),
            ("2026-12-03T09:15:00+08:00", "2026-12-03", "2026-12-03"),
            ("2026-12-03T13:30:00+08:00", None, "2026-12-03"),
            ("2026-12-03T14:45:00+08:00", "2026-12-03", "2026-12-03"),
            ("2026-07-15T05:30:00+08:00", "2026-07-15", None),
            ("2026-07-15T08:15:00+08:00", "2026-07-15", "2026-07-15"),
            ("2026-12-05T06:30:00+08:00", "2026-12-07", None),
        )
        for instant, brief, overnight in scenarios:
            with self.subTest(instant=instant):
                engine.premarket.reset_mock()
                engine.overnight.reset_mock()
                engine._theta_capture(datetime.fromisoformat(instant))
                for capture, expect in ((engine.premarket, brief), (engine.overnight, overnight)):
                    if expect is None:
                        capture.get.assert_not_called()
                    else:
                        capture.get.assert_called_once()
                        self.assertEqual(capture.get.call_args.args[0], expect)

    def test_empty_rest_backfill_keeps_published_regular_session(self):
        engine = server.Engine.__new__(server.Engine)
        engine.family = server.families.get("NDXP")
        engine.provider = "thetadata"
        engine.lock = threading.Lock()
        day = "2026-12-02"
        rows = [[1796245140, 27599, 27505]]
        profile = {"ts": rows[0][0], "bars": [[27600, 100]]}
        cached = server.Day(day, "ready", "", rows, False, "live")
        cached.profile = profile
        cached.quality = {"provider": "thetadata", "trades": 100}
        engine.days = {day: cached}
        engine.queue = server.deque([day])
        engine.wake = unittest.mock.Mock()
        engine.wake.wait.side_effect = [None, StopIteration]
        engine.hist = unittest.mock.Mock()
        engine.hist.day_tables.return_value = (None, {"missing_minutes": 0, "trades": 0})
        with patch.object(server.core, "compute", return_value=[]):
            with self.assertRaises(StopIteration):
                engine._backfill_loop()
        self.assertEqual((cached.state, cached.source, cached.rows, cached.profile, cached.quality["trades"]),
                         ("ready", "live", rows, profile, 100))
        self.assertFalse(cached.final)

    def test_theta_starts_both_families_by_default_with_distinct_ports(self):
        defaults = Namespace(provider="thetadata", underlying=None, port=None)
        self.assertEqual(server.engine_bindings(defaults), [("SPXW", 47615), ("NDXP", 47616)])
        explicit = Namespace(provider="thetadata", underlying="NDXP", port=8590)
        self.assertEqual(server.engine_bindings(explicit), [("NDXP", 8590)])
        other = Namespace(provider="databento", underlying=None, port=None)
        self.assertEqual(server.engine_bindings(other), [("SPXW", 47615)])

    def test_bound_handlers_do_not_share_global_engine(self):
        class FakeEngine:
            def __init__(self, args, theta=None):
                self.underlying = args.underlying
                self.theta = theta

            def health(self):
                return {"underlying": self.underlying, "shared": self.theta is context}

        context = object()
        args = Namespace(host="127.0.0.1", provider="thetadata", underlying=None, port=None)
        with patch.object(server, "Engine", FakeEngine):
            listeners = server.bind_engines(args, [("SPXW", 0), ("NDXP", 0)], theta=context)
        opener = build_opener(ProxyHandler({}))
        for http, family in zip(listeners, ("SPXW", "NDXP")):
            thread = threading.Thread(target=http.serve_forever, daemon=True)
            thread.start()
            try:
                with opener.open(f"http://127.0.0.1:{http.server_port}/v1/health", timeout=2) as response:
                    self.assertEqual(json.load(response), {"underlying": family, "shared": True})
            finally:
                http.shutdown()
                http.server_close()
                thread.join()


if __name__ == "__main__":
    unittest.main()
