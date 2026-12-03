"""History/stream handoff and invalidation using fixture transport events."""
import asyncio
from contextlib import asynccontextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
from paired_session import contract_columns
from theta_session import ThetaSession

DAY = "2026-12-03"
OPEN = core.ny_ns(DAY, "09:30")
CUT = OPEN + core.MINUTE
CALL = ("SPXW", 20261203, 7000000, "C")


def session_for(stream):
    contracts = {"raw_symbol": [CALL], "instrument_id": np.array([1]), "strike": np.array([7000.]),
                 "is_call": np.array([True]), "expiry_ns": core.ny_ns(DAY, "16:00"), "oi": np.array([10.])}
    historical = SimpleNamespace(family=SimpleNamespace(underlying="SPXW"))
    return ThetaSession(DAY, contracts, historical, stream)


class ThetaSessionTests(unittest.IsolatedAsyncioTestCase):
    def test_cut_keeps_rest_boundary_once_and_uses_prior_quotes(self):
        session = session_for(None)
        self.assertEqual(session._handoff_ns(CUT - 1), CUT)
        self.assertEqual(session._handoff_ns(CUT), CUT)
        self.assertEqual(session._handoff_ns(CUT + 1), CUT + core.MINUTE)
        session._join = session._previous_cut = CUT
        session.connected = True
        session._prefix = contract_columns(OPEN, 1, [(CUT, 10., 11.)], [(CUT, 11., 1.)])
        session._prefix_quotes = {1: (CUT, 10., 11.)}
        timestamp = CUT // 1_000_000
        session._enqueue({"ev": "T", "sym": CALL, "t": timestamp, "p": 11, "s": 1})
        session._enqueue({"ev": "T", "sym": CALL, "t": timestamp + 1, "p": 11, "s": 2})
        session._enqueue({"ev": "Q", "sym": CALL, "t": timestamp + 2, "bp": 12, "ap": 13})
        session._enqueue({"ev": "Q", "sym": CALL, "t": timestamp + 2, "bp": 14, "ap": 15})
        session._enqueue({"ev": "T", "sym": CALL, "t": timestamp + 3, "p": 15, "s": 3})
        session._enqueue({"ev": "T", "sym": CALL, "t": timestamp + 61_000, "p": 15, "s": 4})
        session._drain_events()
        session._flush_cut(CUT + core.MINUTE)
        session._flush_cut(CUT + 2 * core.MINUTE)
        _, tables = session.snapshot()
        self.assertEqual(session.complete_cuts(), 3)
        np.testing.assert_array_equal(tables.q_ts, [CUT, CUT + core.MINUTE])
        np.testing.assert_array_equal(tables.t_size, [1, 2, 3, 4])
        np.testing.assert_equal(tables.t_bid, [np.nan, 10, 14, 14])

    async def test_retry_invalidates_before_republishing_from_new_generation(self):
        ready = asyncio.Queue()
        registered = asyncio.Event()
        released = []
        token = object()

        def register(symbols, message, status):
            self.assertEqual(symbols, [CALL])
            self.status = status
            self.message = message
            registered.set()
            return token

        @asynccontextmanager
        async def unused_client():
            yield None

        stream = SimpleNamespace(register=register, unregister=released.append)
        session = session_for(stream)
        session.close_ns = 2**63 - 1
        session.historical.client = unused_client

        async def cuts(_http, _readiness):
            with session.lock:
                session.connected = True
                session._sealed = 2
            await ready.put(session.generation)
            await asyncio.Future()

        session._cuts = cuts
        task = asyncio.create_task(session._serve())
        try:
            await asyncio.wait_for(registered.wait(), 2)
            self.status("ready", None)
            first = await asyncio.wait_for(ready.get(), 2)
            self.message({"ev": "Q", "sym": CALL})
            self.status("retry", "connection lost")
            self.assertEqual(session.complete_cuts(), 0)
            self.assertTrue(session.tainted)
            self.assertFalse(session._events)
            self.status("ready", None)
            second = await asyncio.wait_for(ready.get(), 2)
            self.assertGreater(second, first)
            self.assertEqual(session.complete_cuts(), 2)
            self.assertEqual(released, [])
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
        self.assertEqual(released, [token])


if __name__ == "__main__":
    unittest.main()
