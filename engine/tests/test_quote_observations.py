"""Quote observations are diagnostics only; all inputs are fabricated and offline."""
import sys
import threading
import unittest
from unittest.mock import patch
from pathlib import Path
from types import SimpleNamespace
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import core
import families
import server
import quote_observations
from calculation_fixture import tables


class QuoteObservationsTests(unittest.TestCase):
    def fixture(self):
        # Three call/put pairs. Last quote for id 6 is invalid; its future update is excluded.
        return SimpleNamespace(instrument_id=np.array([1, 2, 3, 4, 5, 6]),
            strike=np.array([29990, 29990, 30000, 30000, 30010, 30010]),
            is_call=np.array([True, False, True, False, True, False]),
            q_ts=np.array([100, 150, 190, 190, 195, 199, 201], dtype=np.int64) * core.NS,
            q_id=np.array([1, 2, 3, 4, 5, 6, 6]),
            q_bid=np.array([99, 99, 99, 99, 99, 0, 1], dtype=float),
            q_ask=np.array([101, 101, 101, 101, 101, 1, 999], dtype=float),
            t_ts=np.array([], dtype=np.int64), t_id=np.array([], dtype=np.int64),
            t_bid=np.array([], dtype=float), t_ask=np.array([], dtype=float))

    def test_same_cut_observations_are_causal_and_do_not_filter_standing_quotes(self):
        tb = self.fixture()
        q = quote_observations.measure(tb, 200, 30000, 400)
        self.assertIsNotNone(q, "the cut must expose actual quote observations")
        self.assertEqual((q['contracts'], q['quoted'], q['pairs'], q['recent']), (6, 5, 2, 5))
        self.assertAlmostEqual(q['median_spread_percent'], 2)
        self.assertAlmostEqual(q['p90_age_seconds'], 80)
        self.assertEqual(q['ts'], 200)
        self.assertEqual(q['source'], 'cbbo-1m')
        # No new messages: all five standing quotes remain observations, just older.
        older = quote_observations.measure(tb, 400, 30000, 400)
        self.assertEqual(older['quoted'], 6)  # the formerly future id 6 record is now known
        self.assertEqual(older['recent'], 0)
        self.assertTrue(np.array_equal(tb.q_bid, self.fixture().q_bid), 'diagnostics cannot mutate quote inputs')

    def test_trade_bbo_fallback_and_no_observations_are_explicit(self):
        tb = self.fixture()
        tb.q_ts = np.array([], dtype=np.int64)
        tb.t_ts = np.array([199, 199], dtype=np.int64) * core.NS
        tb.t_id = np.array([1, 2]); tb.t_bid = np.array([9., 9.]); tb.t_ask = np.array([11., 11.])
        q = quote_observations.measure(tb, 200, 30000, 400)
        self.assertIsNotNone(q)
        self.assertEqual((q['quoted'], q['pairs'], q['source']), (2, 1, 'trade-bbo'))
        tb.t_ts = np.array([], dtype=np.int64)
        tb.t_id = np.array([], dtype=np.int64); tb.t_bid = np.array([]); tb.t_ask = np.array([])
        q = quote_observations.measure(tb, 200, 30000, 400)
        self.assertEqual(q['quoted'], 0)
        self.assertIsNone(q['median_spread_percent'])
        self.assertIsNone(q['p90_age_seconds'])

    def test_profile_publishes_same_tables_only_for_ndxp_without_touching_author_rows(self):
        day, tb = tables(30000)
        rows = core.compute(day, tb, 6, underlying='NDXP')
        original = [core.flat(row) for row in rows]
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP')
        p = engine._profile(rows, tb)
        self.assertIn('quotes', p)
        self.assertEqual(p['quotes']['ts'], p['ts'])
        self.assertEqual([core.flat(row) for row in rows], original)
        self.assertNotIn('quotes', engine._profile(rows), 'old input cannot invent observations')
        engine.family = families.get('SPXW')
        self.assertNotIn('quotes', engine._profile(rows, tb), 'ES wire defaults remain unchanged')

    def test_future_first_cbbo_cannot_relabel_earlier_trade_observations(self):
        tb = self.fixture()
        tb.q_ts = np.array([], dtype=np.int64)
        tb.t_ts = np.array([199, 199], dtype=np.int64) * core.NS
        tb.t_id = np.array([1, 2]); tb.t_bid = np.array([9., 9.]); tb.t_ask = np.array([11., 11.])
        before = quote_observations.measure(tb, 200, 30000, 400)
        tb.q_ts = np.array([201], dtype=np.int64) * core.NS
        tb.q_id = np.array([1]); tb.q_bid = np.array([99.]); tb.q_ask = np.array([101.])
        self.assertEqual(quote_observations.measure(tb, 200, 30000, 400), before)

    def test_second_look_refreshes_quote_only_changes_without_changing_rows_or_epoch(self):
        day, tb = tables(30000)
        computed = core.compute(day, tb, 6, underlying='NDXP')
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP'); engine.lock = threading.Lock()
        d = server.Day(day, 'live'); d.rows = [core.flat(r) for r in computed]
        d.profile = engine._profile(computed, tb)
        # Existing rows/ranks stay identical. New metadata at this cut still needs publication.
        d.profile['quotes']['recent'] = -1
        rows = list(d.rows); epoch = d.epoch
        engine._correct_rows(d, computed, tb)
        self.assertGreaterEqual(d.profile['quotes']['recent'], 0)
        self.assertEqual(d.rows, rows)
        self.assertEqual(d.epoch, epoch)
        newest = d.profile
        engine._correct_rows(d, computed[:-1], tb)
        self.assertIs(d.profile, newest, 'rechecking an older cut cannot replace newest profile')

    def test_contract_loading_and_failures_never_remain_waiting_for_open(self):
        day = '2026-10-20'
        engine = server.Engine.__new__(server.Engine)
        engine.family = families.get('NDXP'); engine.lock = threading.Lock(); engine.key = 'fake-test-secret'
        d = server.Day(day, 'waiting', '等待开盘'); engine.days = {day: d}
        observed = []
        class HistoricalBoundary:
            def available_end_ns(self): return core.ny_ns(day, '09:30')
            def contracts(self, *_):
                observed.append(d.state)
                raise ConnectionError('fake-test-secret failed to reach definitions')
        class StopLoop(BaseException): pass
        engine.hist = HistoricalBoundary()
        with patch('server.feed.today_ny', return_value=day), patch('server.time.time', return_value=core.ny_ns(day, '10:00') / core.NS), patch('server.time.sleep', side_effect=StopLoop):
            with self.assertRaises(StopLoop): engine._live_loop()
        self.assertEqual(observed, ['connecting'])
        self.assertEqual(d.state, 'error')
        self.assertIn('ConnectionError', d.message)
        self.assertNotIn(engine.key, d.message)


if __name__ == '__main__':
    unittest.main()
