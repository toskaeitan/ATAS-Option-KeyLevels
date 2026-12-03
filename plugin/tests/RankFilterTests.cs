using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static DaySnapshot FilterDay(double[] strikes, long[] ts = null, string state = "live", long epoch = 1)
        {
            var rows = new double[strikes.Length][];
            var basis = new double[strikes.Length];
            if (ts == null) { ts = new long[strikes.Length]; for (int i = 0; i < ts.Length; i++) ts[i] = Mon0930 + 60 + i * 60; }
            for (int i = 0; i < rows.Length; i++) { rows[i] = InsightRow(strikes[i], strikes[i] == 7800 ? 7810 : 7800, 7790, 7780); basis[i] = 49; }
            return new DaySnapshot("2026-10-05", 20261005, ts, rows, basis, state, epoch: epoch);
        }
        private static RankProof[] Proofs(DaySnapshot day, params double[] gaps)
        {
            var proof = new RankProof[gaps.Length];
            for (int i = 0; i < gaps.Length; i++) proof[i] = new RankProof(day.DayKey, day.Epoch, day.Ts[i], (double[])day.Vals[i].Clone(), gaps[i], 20);
            return proof;
        }
        private static void RankFilterTests()
        {
            var flip = FilterDay(new[] { 7800.0, 7810, 7800 });
            var f = RankSwitchFilter.Build(flip, Proofs(flip, 20, 20, 20), 5, 2, flip.Ts[0]);
            Eq(f.Call[1].Strike, 7800, "one-cut replacement keeps displayed rank");
            Check(f.Call[1].Pending == 1 && !f.Call[1].Switch, "first cut remains a candidate");
            Check(!f.Call[2].Switch && f.Call[2].LastMovement == null, "A-B-A emits no switch pair");

            var sustained = FilterDay(new[] { 7800.0, 7810, 7810 });
            f = RankSwitchFilter.Build(sustained, Proofs(sustained, 20, 6, 7), 5, 2, sustained.Ts[0]);
            Eq(f.Call[2].Strike, 7810, "second strong consecutive cut updates display");
            Check(f.Call[2].Switch && f.Call[2].StrengthVerified, "both conditions produce a verified marker");
            Check(f.Call[2].LastMovement.At == sustained.Ts[2] && !f.Call[1].Switch, "confirmation is not backdated to first candidate");
            Eq(f.Call[2].LastMovement.OldPrice, 7849, "confirmed arrow starts at held strike with previous basis");
            Eq(f.Call[2].LastMovement.NewPrice, 7859, "confirmed arrow ends at new mapped strike");
            Eq(sustained.Vals[1][Col.C1], 7810, "author raw ranks remain untouched");

            var weak = FilterDay(new[] { 7800.0, 7810, 7810, 7810 });
            f = RankSwitchFilter.Build(weak, Proofs(weak, 20, 4, 8, 9), 5, 2, weak.Ts[0]);
            Check(!f.Call[2].Switch && f.Call[3].Switch, "low first margin restarts persistence requirement");
            f = RankSwitchFilter.Build(sustained, Proofs(sustained, 20, 5, 6), 5, 2, sustained.Ts[0]);
            Check(!f.Call[2].Switch, "threshold equality does not meet strictly exceeds rule");
            f = RankSwitchFilter.Build(sustained, Proofs(sustained, 20, double.NaN, 10), 5, 2, sustained.Ts[0]);
            Check(!f.Call[2].Switch, "unknown live strength never becomes confirmation");
            f = RankSwitchFilter.Build(sustained, Array.Empty<RankProof>(), 5, 2, sustained.Ts[2] + 60, 1);
            Check(f.Call[2].Switch && !f.Call[2].StrengthVerified, "history time-only mark is explicitly unverified");

            var missing = FilterDay(new[] { 7800.0, 7810, 7810 }, new[] { Mon0930 + 60, Mon0930 + 120, Mon0930 + 240 });
            f = RankSwitchFilter.Build(missing, Proofs(missing, 20, 20, 20), 5, 2, missing.Ts[0]);
            Check(!f.Call[2].Switch && f.Call[2].Pending == 1, "a missing minute cannot satisfy continuity");
            var duplicate = FilterDay(new[] { 7800.0, 7810, 7810 }, new[] { Mon0930 + 60, Mon0930 + 120, Mon0930 + 120 });
            f = RankSwitchFilter.Build(duplicate, Proofs(duplicate, 20, 20, 20), 5, 2, duplicate.Ts[0]);
            Check(!f.Call[2].Switch, "duplicate timestamp never counts as a second minute");

            var old = Proofs(sustained, 20, 20, 20);
            f = RankSwitchFilter.Build(FilterDay(new[] { 7800.0, 7810, 7810 }, epoch: 2), old, 5, 2, sustained.Ts[0]);
            Check(!f.Call[2].Switch, "different epoch cannot reuse strength proof");
            old[1].Row[Col.C1 + 1] = 7795;
            f = RankSwitchFilter.Build(sustained, old, 5, 2, sustained.Ts[0]);
            Check(!f.Call[2].Switch, "revised row cannot borrow old runner-up proof");
            var boundary = FilterDay(new[] { 7800.0, 7810, 7810, 7810 });
            f = RankSwitchFilter.Build(boundary, Proofs(boundary, double.NaN, double.NaN, 20, 20), 5, 2, boundary.Ts[2]);
            Check(!f.Call[2].Switch && f.Call[3].Switch && f.Call[3].StrengthVerified,
                "history candidate cannot replace the first of two live strong cuts");
            var closed = FilterDay(new[] { 7800.0, 7810, 7810 }, state: "ready");
            f = RankSwitchFilter.Build(closed, Array.Empty<RankProof>(), 5, 2, closed.Ts[0]);
            Check(!f.Call[2].Switch, "session close does not relax earlier live evidence requirements");

            var excursion = FilterDay(new[] { 7800.0, 7810, 7810, 7810, 7810, 7800 }, state: "ready");
            f = RankSwitchFilter.Build(excursion, Array.Empty<RankProof>(), 5, 2, 0);
            Check(Array.TrueForAll(f.Call, p => p.Strike == 7800 && !p.Switch),
                "four-minute unknown-strength excursion cannot create a historical switch pair");

            var history = FilterDay(new[] { 7800.0, 7810, 7810, 7810, 7810, 7810, 7810 }, state: "ready");
            f = RankSwitchFilter.Build(history, Array.Empty<RankProof>(), 5, 2, 0);
            Eq(f.Call[5].Strike, 7800, "unknown history holds through four full candidate minutes");
            Check(f.Call[6].Switch && !f.Call[6].StrengthVerified && f.Call[6].LastMovement.At == history.Ts[6],
                "five full historical minutes confirm only at sixth cut without strength claims");
            Check(f.Call[2].Pending == 2 && f.Call[2].Required == 6,
                "pending historical panel reports actual six-cut requirement");

            f = RankSwitchFilter.Build(history, Proofs(history, 20, double.NaN, 20, 20, 20, 20, 20), 5, 2, 0);
            Eq(f.Call[3].Strike, 7800, "later exact proof cannot shortcut an unknown historical candidate run");
            Check(f.Call[6].Switch && !f.Call[6].StrengthVerified,
                "mixed historical proof uses full persistence-only window");
            f = RankSwitchFilter.Build(history, Proofs(history, 20, 20, double.NaN, 20, 20, 20, 20), 5, 2, 0);
            Check(!f.Call[3].Switch && f.Call[3].Required == 6 && f.Call[6].Switch && !f.Call[6].StrengthVerified,
                "strong-unknown-strong history cannot lower its longer candidate requirement");
            f = RankSwitchFilter.Build(history, Proofs(history, 20, double.NaN, double.NaN, 20, 20, 20, 20), 5, 2, history.Ts[3]);
            Check(!f.Call[3].Switch && f.Call[3].Pending == 1 && f.Call[4].Switch && f.Call[4].StrengthVerified,
                "entering live starts a fresh normal strong run instead of inheriting historical duration");
            f = RankSwitchFilter.Build(history, Proofs(history, 20, double.NaN, double.NaN, double.NaN, 4, double.NaN, double.NaN), 5, 2, 0);
            Check(!f.Call[4].Switch && f.Call[4].Status == RankFilterStatus.Close && f.Call[6].Pending == 2 && !f.Call[6].Switch,
                "known weak historical strength resets duration instead of using unknown fallback");

            f = RankSwitchFilter.Build(history, Proofs(history, 20, 20, 20, 20, 20, 20, 20), 5, 2, 0);
            Check(f.Call[2].Switch && f.Call[2].StrengthVerified && f.Call[1].Required == 2,
                "fully proven historical candidates retain normal strict-strength confirmation");
            f = RankSwitchFilter.Build(history, Array.Empty<RankProof>(), 5, 2, 0, 3);
            Check(!f.Call[3].Switch && f.Call[4].Switch,
                "custom three-full-minute historical setting reaches main display at fourth cut");
            f = RankSwitchFilter.Build(history, Array.Empty<RankProof>(), 5, 8, 0, 1);
            Check(f.Call[6].Required == 8 && !f.Call[6].Switch,
                "historical duration cannot shorten a longer normal confirmation setting");

            var brokenHistory = FilterDay(new[] { 7800.0, 7810, 7810, 7810, 7810, 7810, 7810 },
                new[] { Mon0930, Mon0930 + 60, Mon0930 + 120, Mon0930 + 180, Mon0930 + 300, Mon0930 + 360, Mon0930 + 420 }, "ready");
            f = RankSwitchFilter.Build(brokenHistory, Array.Empty<RankProof>(), 5, 2, 0);
            Check(Array.TrueForAll(f.Call, p => !p.Switch), "historical duration cannot bridge a missing minute");
        }

        private static void RankEvidenceTests()
        {
            var ledger = new RankEvidenceLedger();
            var day = FilterDay(new[] { 7800.0, 7810, 7810 });
            for (int i = 0; i < 3; i++)
            {
                double c = day.Vals[i][Col.C1], second = day.Vals[i][Col.C1 + 1];
                var profile = new ProfileData(day.Ts[i], new[] { c, second, 7790.0, 7780 }, new[] { 12.0, 10, -20, -10 });
                var cut = new DaySnapshot(day.Day, day.DayKey, new[] { day.Ts[i] }, new[] { day.Vals[i] }, new[] { 49.0 }, "live", profile, 1);
                ledger.Observe(new StoreSnapshot(new[] { cut }));
            }
            var f = RankSwitchFilter.Build(day, ledger.For(day), 5, 2, ledger.LiveStart(day));
            Check(f.Call[2].Switch && f.Call[2].StrengthVerified, "captured exact profile cuts drive real filter consumer");
            Check(ledger.LiveStart(day) == day.Ts[0], "live evidence boundary is first seen cut");
            var remap = new DaySnapshot(day.Day, day.DayKey, day.Ts, day.Vals, new[] { 100.0, 100, 100 }, "live", epoch: 1);
            ledger.Observe(new StoreSnapshot(new[] { remap }));
            Check(ledger.For(remap).Length == 3 && ledger.LiveStart(remap) == day.Ts[0], "mapping changes preserve rank evidence and live boundary");
            for (int n = 6; n <= 16; n++)
            {
                var profile = new ProfileData(day.Ts[2], new[] { 7810.0, 7800, 7790, 7780 }, new[] { 12.0, 10, -20, -10 });
                var other = new DaySnapshot("2026-10-" + n.ToString("00"), 20261000 + n, new[] { day.Ts[2] }, new[] { day.Vals[2] }, new[] { 49.0 }, "live", profile, 1);
                ledger.Observe(new StoreSnapshot(new[] { other }));
            }
            Check(ledger.For(day).Length == 0 && ledger.LiveStart(day) == day.Ts[0], "proof eviction retains admission boundary");
            var closed = new DaySnapshot(day.Day, day.DayKey, day.Ts, day.Vals, day.Basis, "ready", epoch: 1);
            f = RankSwitchFilter.Build(closed, ledger.For(closed), 5, 2, ledger.LiveStart(closed));
            Check(!f.Call[2].Switch, "evicted live evidence stays unknown after close rather than becoming a historical confirmation");
            var revised = new DaySnapshot(day.Day, day.DayKey, day.Ts, day.Vals, day.Basis, "live", epoch: 2);
            ledger.Observe(new StoreSnapshot(new[] { revised }));
            Check(ledger.For(revised).Length == 0 && ledger.LiveStart(revised) == day.Ts[2], "new epoch resets evidence and defines new live boundary");
            for (int n = 20; n < 620; n++)
            {
                DateTime date = new DateTime(2026, 10, 5).AddDays(n);
                var later = new DaySnapshot(date.ToString("yyyy-MM-dd"), int.Parse(date.ToString("yyyyMMdd")), new[] { day.Ts[2] + n * 86400L }, new[] { day.Vals[2] }, new[] { 49.0 }, "live", epoch: 1);
                ledger.Observe(new StoreSnapshot(new[] { later }));
            }
            ledger.Observe(new StoreSnapshot(new[] { closed }));
            f = RankSwitchFilter.Build(closed, ledger.For(closed), 5, 2, ledger.LiveStart(closed));
            Check(!f.Call[2].Switch && ledger.LiveStart(closed) > 0, "boundary eviction/revisit cannot reclassify live origin as never-observed history");
        }
    }
}
