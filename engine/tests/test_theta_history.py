"""Synthetic Terminal v3 responses served over loopback."""
import asyncio
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import csv
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
from pathlib import Path
import sys
import threading
import time
import unittest
from urllib.parse import parse_qs, urlsplit

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
from theta_history import ThetaHistorical, validate_origin

DAY = "2026-07-08"
OPEN = core.ny_ns(DAY, "09:30")
CUT = OPEN + core.MINUTE
CALL = ("NDXP", 20260708, 23752500, "C")
PUT = ("NDXP", 20260708, 23752500, "P")

EXPIRATIONS = [
    ("symbol", "expiration"),
    ("NDXP", "2026-07-10"),
    ("NDX", "2026-07-08"),
    ("NDXP", "2026-07-07"),
    ("NDXP", DAY),
]
STRIKES = [("symbol", "strike"), ("NDXP", "23752.500"), ("NDXP", "23752.50"), ("NDX", "23800.000")]
INTEREST = [
    ("symbol", "expiration", "strike", "right", "timestamp", "open_interest"),
    ("NDXP", DAY, "23752.500", "CALL", DAY + "T09:30:00.001", 99),
    ("NDXP", DAY, "23752.500", "CALL", DAY + "T08:32:00.002", 21),
    ("NDXP", DAY, "23752.500", "call", DAY + "T06:30:00.000", 14),
    ("NDXP", DAY, "23752.500", "PUT", DAY + "T06:30:00.000", 0),
    ("NDXP", "2026-07-10", "23752.500", "put", DAY + "T06:30:00.000", 41),
    ("NDXP", DAY, "23752.500", "put", "2026-07-07T06:30:00.000", 42),
]
QUOTE_HEADER = ("symbol", "expiration", "strike", "right", "timestamp", "bid_size",
                "bid_exchange", "bid", "bid_condition", "ask_size", "ask_exchange", "ask", "ask_condition")
TRADE_HEADER = ("symbol", "expiration", "strike", "right", "trade_timestamp", "quote_timestamp", "sequence",
                "ext_condition1", "ext_condition2", "ext_condition3", "ext_condition4", "condition", "size",
                "exchange", "price", *QUOTE_HEADER[5:])


def quote(symbol, time, bid, ask):
    root, expiry, strike, right = symbol
    return (root, expiry, strike / 1000, right, DAY + "T" + time, 1, 46, bid, 0, 1, 46, ask, 0)


def trade(symbol, time, pair_time, price):
    root, expiry, strike, right = symbol
    return (root, expiry, strike / 1000, right, DAY + "T" + time,
            DAY + "T" + pair_time if pair_time else "", 1234, 0, 0, 0, 0, 18,
            2, 12, price, 1, 46, 10, 0, 1, 46, 12, 0)


@contextmanager
def terminal(handler):
    class Terminal(BaseHTTPRequestHandler):
        def do_GET(self):
            parsed = urlsplit(self.path)
            status, rows = handler(parsed.path, parse_qs(parsed.query))
            buffer = io.StringIO()
            csv.writer(buffer).writerows(rows)
            data = buffer.getvalue().encode()
            self.send_response(status)
            self.send_header("Content-Type", "text/csv")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *_args):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Terminal) as server:
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True)
        thread.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            thread.join()


def market_handler(path, params):
    data = {
        "/v3/option/list/expirations": EXPIRATIONS,
        "/v3/option/list/strikes": STRIKES,
        "/v3/option/history/open_interest": INTEREST,
        "/v3/option/history/quote": [
            QUOTE_HEADER,
            quote(CALL, "09:32:00.000", 30, 32),
            quote(CALL, "09:31:00.000", 10, 12),
            quote(CALL, "09:30:00.000", 8, 9),
            quote(PUT, "09:31:00.000", 21, 23),
            quote(("NDX", 20260708, 23752500, "C"), "09:31:00.000", 99, 99),
        ],
        "/v3/option/history/trade_quote": [
            TRADE_HEADER,
            trade(CALL, "09:31:00.001", "09:30:59.998", 14),
            trade(PUT, "09:31:00.000", "09:31:00.001", 21),
            trade(CALL, "09:30:59.998", "09:30:59.997", 11),
            trade(CALL, "09:30:59.999", "", 12),
            trade(CALL, "09:30:00.000", "09:29:59.999", 8),
        ],
    }
    if params.get("format") != ["csv"] or params.get("symbol") != ["NDXP"]:
        return 473, []
    if path != "/v3/option/list/expirations" and params.get("expiration") != ["20260708"]:
        return 473, []
    if path == "/v3/option/history/open_interest" and params.get("date") != ["20260708"]:
        return 473, []
    return 200, data[path]


class ThetaHistoryTests(unittest.TestCase):
    def test_early_close_is_confirmed_by_the_exchange_calendar(self):
        def handler(path, params):
            self.assertEqual(path, "/v3/calendar/on_date")
            self.assertEqual(params["date"], ["20261127"])
            return 200, [("type", "open", "close"), ("early_close", "09:30:00", "13:00:00")]

        with terminal(handler) as url:
            history = ThetaHistorical(url, "SPXW", threading.BoundedSemaphore(1))
            self.assertEqual(history.regular_cuts("2026-11-27"), 209)

    def test_nearest_expiration_and_latest_causal_same_day_oi(self):
        with terminal(market_handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            full = source.contracts(DAY, CUT)
            earlier = source.contracts(DAY, core.ny_ns(DAY, "08:30"))
        self.assertEqual(full["raw_symbol"], [CALL, PUT])
        self.assertEqual(full["strike"].tolist(), [23752.5, 23752.5])
        self.assertEqual(full["is_call"].tolist(), [True, False])
        self.assertEqual(full["expiry_ns"], core.ny_ns(DAY, "16:00"))
        self.assertEqual(full["oi"].tolist(), [21, 0])
        self.assertEqual(earlier["oi"].tolist(), [14, 0])
        self.assertTrue(full["has_oi"])

    def test_absent_open_interest_is_explicit_without_failing_the_chain(self):
        def no_interest(path, params):
            if path == "/v3/option/history/open_interest":
                return 472, []
            return market_handler(path, params)

        with terminal(no_interest) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            chain = source.contracts(DAY, OPEN)
        self.assertFalse(chain["has_oi"])
        self.assertEqual(chain["oi"].tolist(), [0, 0])

    def test_range_uses_minute_boundaries_and_strict_causal_trade_nbbo(self):
        def handler(path, params):
            if path.endswith(("/quote", "/trade_quote")):
                if (params.get("date"), params.get("start_time"), params.get("end_time")) != (
                    ["20260708"], ["09:30:00.000"], ["09:31:00.000"]
                ):
                    return 473, []
                setting = {"interval": ["1m"]} if path.endswith("/quote") else {
                    "exclusive": ["true"], "use_time_based_trade_quote": ["false"],
                }
                if any(params.get(name) != val for name, val in setting.items()):
                    return 473, []
            return market_handler(path, params)

        async def load(source, chain):
            async with source.client() as http:
                return await source.session_range(http, DAY, chain, OPEN, CUT)

        with terminal(handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            chain = source.contracts(DAY, OPEN)
            q, t, last = asyncio.run(load(source, chain))

        self.assertEqual(q[0].tolist(), [CUT, CUT])
        self.assertEqual(q[2].tolist(), [10, 21])
        self.assertEqual(last, {CALL: (CUT, 10, 12), PUT: (CUT, 21, 23)})
        self.assertEqual(t[0].tolist(), [CUT - 2_000_000, CUT - 1_000_000, CUT])
        self.assertEqual(t[2].tolist(), [11, 12, 21])
        np.testing.assert_equal(t[4], [10, np.nan, np.nan])
        np.testing.assert_equal(t[5], [12, np.nan, np.nan])

    def test_large_range_splits_without_double_counting_boundary_trades(self):
        def handler(path, params):
            if path.endswith("/trade_quote") and (params.get("start_time"), params.get("end_time")) == (
                ["09:30:00.000"], ["09:32:00.000"]
            ):
                return 570, []
            return market_handler(path, params)

        async def load(source, chain):
            async with source.client() as http:
                return await source.session_range(http, DAY, chain, OPEN, CUT + core.MINUTE)

        with terminal(handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            q, t, last = asyncio.run(load(source, source.contracts(DAY, OPEN)))
        self.assertEqual(t[0].tolist(), [CUT - 2_000_000, CUT - 1_000_000, CUT, CUT + 1_000_000])
        self.assertEqual(q[0].tolist(), [CUT, CUT, CUT + core.MINUTE])
        self.assertEqual(last[CALL], (CUT + core.MINUTE, 30, 32))

    def test_full_range_read_timeout_falls_back_to_smaller_windows(self):
        from aiohttp import SocketTimeoutError

        with terminal(market_handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            chain = source.contracts(DAY, OPEN)
            market = source._market
            end = CUT + core.MINUTE

            async def slow_full_day(http, path, params, symbols, start, stop, with_trade):
                if with_trade and (start, stop) == (OPEN, end):
                    raise SocketTimeoutError("fixture full range stalled")
                return await market(http, path, params, symbols, start, stop, with_trade)

            source._market = slow_full_day

            async def load():
                async with source.client() as http:
                    return await source.session_range(http, DAY, chain, OPEN, end)

            _, t, _ = asyncio.run(load())
        self.assertEqual(t[0].tolist(), [CUT - 2_000_000, CUT - 1_000_000, CUT, CUT + 1_000_000])

    def test_day_tables_uses_existing_sparse_ndxp_coverage(self):
        with terminal(market_handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            tables, quality = source.day_tables(DAY)
        self.assertEqual(tables.q_ts.tolist(), [CUT, CUT, CUT + core.MINUTE])
        self.assertEqual(quality["provider"], "thetadata")
        self.assertEqual(quality["estimated_cost_usd"], 0)
        self.assertEqual(quality["missing_minutes"], 0)
        self.assertEqual(quality["quote_silent_minutes"], 387)
        self.assertTrue(quality["has_oi"])

    def test_permission_error_is_not_treated_as_absent_open_interest(self):
        def handler(path, params):
            if path.endswith("/open_interest"):
                return 471, []
            return market_handler(path, params)

        with terminal(handler) as url:
            source = ThetaHistorical(url, "NDXP", threading.BoundedSemaphore(4))
            with self.assertRaisesRegex(RuntimeError, "471"):
                source.contracts(DAY, OPEN)

    def test_rest_concurrency_is_shared_across_families_and_event_loops(self):
        lock = threading.Lock()
        active = peak = 0

        def handler(_path, _params):
            nonlocal active, peak
            with lock:
                active += 1
                peak = max(peak, active)
            time.sleep(0.04)
            with lock:
                active -= 1
            return 472, []

        async def load(source, symbol):
            chain = {"raw_symbol": [symbol], "instrument_id": [1]}
            async with source.client() as http:
                q, t, last = await source.session_range(http, DAY, chain, OPEN, CUT)
            return q[0].size, t[0].size, last

        with terminal(handler) as url, ThreadPoolExecutor(max_workers=2) as threads:
            shared = threading.BoundedSemaphore(1)
            spx = ThetaHistorical(url, "SPXW", shared)
            ndx = ThetaHistorical(url, "NDXP", shared)
            es = threads.submit(asyncio.run, load(spx, ("SPXW", 20260708, 6500000, "C")))
            nq = threads.submit(asyncio.run, load(ndx, CALL))
            self.assertEqual(es.result(timeout=5), (0, 0, {}))
            self.assertEqual(nq.result(timeout=5), (0, 0, {}))
        self.assertEqual(peak, 1)

    def test_origin_policy_refuses_plaintext_remote_and_embedded_credentials(self):
        self.assertEqual(validate_origin("http://127.0.0.1:25503/", "http"), "http://127.0.0.1:25503")
        self.assertEqual(validate_origin("ws://[::1]:25520/v1/events", "ws"), "ws://[::1]:25520/v1/events")
        self.assertEqual(validate_origin("https://data.example.test", "http"), "https://data.example.test")
        for url in ("http://data.example.test", "http://localhost.example.test", "https://user:pass@data.example.test",
                    "https://data.example.test?credentials=x", "https://data.example.test#credentials"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                validate_origin(url, "http")


if __name__ == "__main__":
    unittest.main()
