"""Fabricated stream faults, no network or user credentials."""
import sys
import threading
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
import feed
import families
import server
from calculation_fixture import tables


class RecoveryTests(unittest.TestCase):
    def session(self):
        return feed.LiveSession('fixture-secret', '2026-10-20', dict(
            raw_symbol=['fixture-call'], instrument_id=np.array([1]), strike=np.array([30000.]),
            is_call=np.array([True]), expiry_ns=core.ny_ns('2026-10-20', '16:00'), oi=np.array([0.])), underlying='NDXP')

    def test_skipped_records_invalidates_generation_and_requests_replay(self):
        s = self.session()
        class Client:
            terminated = 0
            def terminate(self): self.terminated += 1
        client = Client(); s._client = client; s.connected = True
        error = type('ErrorMsg', (), {'err': 'fixture-secret Slow client detected. Skipped records'})()
        s._on_record(error)
        self.assertFalse(s.connected, 'skipped records cannot remain connected/live')
        self.assertTrue(s.tainted)
        self.assertEqual(client.terminated, 1)
        self.assertNotIn('fixture-secret', s.error)

    def test_progress_stall_recovers_but_moving_replay_and_quiet_heartbeats_do_not_fake_cuts(self):
        with patch('feed.time.monotonic', return_value=100): s = self.session()
        s.connected = True
        with patch('feed.time.monotonic', return_value=105):
            s._on_record(type('SystemMsg', (), {})())
        h = s.health()
        self.assertEqual(h['quote_records'], 0)
        self.assertEqual(h['trade_records'], 0)
        self.assertEqual(s.complete_cuts(), 0)
        # Heartbeats prove transport activity, not market events or valid new cuts.
        with patch('feed.time.monotonic', return_value=140):
            self.assertIsNone(s.recovery_reason(0, core.ny_ns('2026-10-20', '10:00')))
        with patch('feed.time.monotonic', return_value=300):
            s.last_message = 299
            self.assertIn('切点', s.recovery_reason(0, core.ny_ns('2026-10-20', '10:00')))
            self.assertIsNone(s.recovery_reason(1, core.ny_ns('2026-10-20', '10:00')))
        with patch('feed.time.monotonic', return_value=301):
            self.assertIsNone(s.recovery_reason(1, core.ny_ns('2026-10-20', '08:00')))
        with patch('feed.time.monotonic', return_value=400):
            self.assertIn('消息', s.recovery_reason(1, core.ny_ns('2026-10-20', '10:00')))

    def test_replay_does_not_replace_newer_profile_and_generation_guards_commit(self):
        day, tb = tables(30000)
        rows = core.compute(day, tb, 6, underlying='NDXP')
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP'); engine.lock = threading.Lock()
        d = server.Day(day, 'live', rows=[core.flat(r) for r in rows])
        d.profile = engine._profile(rows, tb); original = d.profile
        s = self.session()
        now = rows[-1]['ts'] + 30
        self.assertTrue(engine._publish_live(d, rows[:2], tb, s, s.generation, now))
        self.assertIs(d.profile, original)
        self.assertEqual(d.state, 'catching_up')
        self.assertEqual(len(d.rows), 6)
        old_generation = s.generation
        with s.lock: s._reset()
        self.assertFalse(engine._publish_live(d, rows, tb, s, old_generation, now))
        self.assertEqual(engine._correct_rows(d, rows, tb, s, old_generation), (0, 0))
        self.assertTrue(engine._publish_live(d, rows, tb, s, s.generation, now))
        self.assertEqual(d.state, 'live')
        s.tainted = True
        self.assertFalse(engine._publish_live(d, rows, tb, s, s.generation, now))

    def test_resubscribe_closes_old_client_before_replacement_and_uses_lossless_options(self):
        import databento
        from databento_dbn import Compression
        s = self.session(); clients = []; options = []
        class Client:
            def __init__(self, **kw):
                if len(clients) >= 2: raise SystemExit('unexpected extra reconnect in fixture')
                if clients: self_test.assertTrue(clients[-1].closed)
                self.closed = False; self.callback = None
                clients.append(self); options.append(kw)
            def subscribe(self, **kw): pass
            def add_callback(self, cb, **kw): self.callback = cb
            def start(self): pass
            def block_for_close(self):
                if len(clients) == 1:
                    s.live_id[999] = 1
                    self.callback(type('ErrorMsg', (), {'err': 'Skipped records'})())
                else:
                    self_test.assertNotIn(999, s.live_id)
                    s.stop()
                self.closed = True
            def terminate(self): self.closed = True
        self_test = self
        with patch.object(databento, 'Live', Client), patch('feed.time.sleep'):
            s.run()
        self.assertEqual(len(clients), 2)
        self.assertTrue(all(x['slow_reader_behavior'] == 'warn' and x['compression'] == Compression.ZSTD for x in options))
        self.assertFalse(s.connected)

    def test_stop_during_subscribe_cannot_start_new_stream(self):
        import databento
        s = self.session(); started = []
        class Client:
            def __init__(self, **kw): pass
            def subscribe(self, **kw): s.stop()
            def add_callback(self, *args, **kw): pass
            def start(self): started.append(True)
            def terminate(self): pass
            def block_for_close(self): pass
        with patch.object(databento, 'Live', Client): s.run()
        self.assertEqual(started, [])

    def test_replay_revisions_and_interior_gaps_force_client_epoch_refetch(self):
        day, tb = tables(30000)
        rows = core.compute(day, tb, 6, underlying='NDXP')
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP'); engine.lock = threading.Lock()
        d = server.Day(day, 'live', rows=[core.flat(r) for r in rows])
        d.rows[2][1] += 1  # old erroneous value must be replaced atomically with the new profile
        d.rows.pop(3)  # a historical gap is invisible to after=latest polling without an epoch change
        epoch = d.epoch; s = self.session()
        engine._publish_live(d, rows, tb, s, s.generation, rows[-1]['ts'] + 30)
        self.assertEqual(d.rows, [core.flat(r) for r in rows])
        self.assertGreater(d.epoch, epoch)
        self.assertEqual(d.profile['ts'], d.rows[-1][0])
        epoch = d.epoch
        engine._correct_rows(d, rows, tb, s, s.generation)
        self.assertEqual(d.epoch, epoch, 'later second look does not repair a missed epoch change')

    def test_finalization_refuses_tainted_or_superseded_stream(self):
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP'); engine.lock = threading.Lock()
        saved = []; engine._save = lambda d: saved.append(d.final)
        d = server.Day('2026-10-20', 'live', rows=[[1000]])
        s = self.session(); generation = s.generation
        s.tainted = True
        self.assertFalse(engine._finish_live(d, s, generation))
        self.assertFalse(d.final); self.assertEqual(saved, [])
        with s.lock: s._reset()
        self.assertFalse(engine._finish_live(d, s, generation))
        self.assertTrue(engine._finish_live(d, s, s.generation))
        self.assertEqual(saved, [True])


if __name__ == '__main__': unittest.main()
