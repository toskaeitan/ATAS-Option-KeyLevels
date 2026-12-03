using System;
using System.IO;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static PriceBar[] ReactionBars(long t, int count)
        {
            var bars = new PriceBar[count];
            for (int i = 0; i < count; i++)
                bars[i] = new PriceBar(t + i * 60, t + (i + 1) * 60, 7800, 7802, 7798, 7801);
            return bars;
        }

        private static StoreSnapshot ReactionLevels(long t)
        {
            long[] ts = new long[20]; double[][] rows = new double[20][]; double[] basis = new double[20];
            for (int i = 0; i < ts.Length; i++)
            {
                ts[i] = t + i * 60; rows[i] = InsightRow(7800, 7810, 7790, 7780);
            }
            return new StoreSnapshot(new[] { new DaySnapshot("2026-10-05", 20261005, ts, rows, basis, "ready") });
        }

        private static void ReactionTests()
        {
            long t = Mon0930 + 60;
            PriceBar[] bars = ReactionBars(t, 20);
            var study = ReactionStudy.Build(ReactionLevels(t), bars, Array.Empty<ObservationRecord>());
            ReactionSummary five = study.Summary("C1", false, 5, t + 360);
            Check(five.Count == 1, "repeated touches of same day/strike counted once");
            Eq(five.AbovePercent, 100, "all qualifying outcomes above frozen level");
            Eq(five.MeanUp, 2, "future-window maximum upward excursion");
            Eq(five.MeanDown, 2, "future-window maximum downward excursion");
            Check(study.Summary("C1", false, 5, t + 359).Count == 0, "future outcome unavailable before complete five minutes");
            Check(study.Summary("C1", false, 15, t + 959).Count == 0, "fifteen-minute result not shown early");
            Check(study.Summary("C1", false, 15, t + 960).Count == 1, "fifteen-minute horizon complete");
            var gap = (PriceBar[])bars.Clone();
            gap[3] = new PriceBar(t + 181, t + 241, 7800, 7802, 7798, 7801);
            Check(ReactionStudy.Build(ReactionLevels(t), gap, Array.Empty<ObservationRecord>()).Summary("C1", false, 5, long.MaxValue).Count == 0,
                "missing minute not interpolated or replaced by later touch");
            var coarse = new PriceBar[] { new PriceBar(t, t + 180, 7800, 7802, 7798, 7801) };
            Check(ReactionStudy.Build(ReactionLevels(t), coarse, Array.Empty<ObservationRecord>()).Summary("C1", false, 5, long.MaxValue).Count == 0,
                "coarse OHLC cannot masquerade as one-minute windows");
            var observed = new ObservationRecord { Day = "2026-10-05", Ts = t, SeenAt = t + 61, Basis = 0, Row = InsightRow(7800, 7810, 7790, 7780) };
            var live = ReactionStudy.Build(ReactionLevels(t), bars, new[] { observed });
            Check(live.Summary("C1", true, 5, t + 479).Count == 0, "live touch does not use pre-observation bar or incomplete outcome");
            Check(live.Summary("C1", true, 5, t + 480).Count == 1, "first-observed live horizon starts after availability");
            double control = ReactionStudy.ControlStrike(InsightRow(7800, 7805, 7790, 7780));
            Check(control != 7800 && control != 7805 && control != 7790 && control != 7780, "control excludes known ranked strikes");
            var cache = new BarSeries();
            cache.Set(0, t, t + 59, 7801, 7800, 7802, 7798);
            cache.Set(1, t + 60, t + 119, 7801, 7800, 7802, 7798);
            Check(cache.ClosedBars().Length == 1, "forming newest bar never in study");
            Eq(cache.ClosedBars()[0].High, 7802, "snapshot retains actual high");
        }

        private static void JournalTests()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cr-insights-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                long t = Mon0930 + 60;
                var row = InsightRow(7800, 7810, 7790, 7780);
                var day = new DaySnapshot("2026-10-05", 20261005, new[] { t }, new[] { row }, new[] { 68.75 }, "live",
                    null, 1, new[] { t + 3 }, new[] { true });
                var journal = new ObservationJournal(dir);
                Check(journal.Observe(new StoreSnapshot(new[] { day }), t + 3), "first live cut captured");
                Check(!journal.Observe(new StoreSnapshot(new[] { day }), t + 4), "poll duplicate not rewritten");
                var changed = new DaySnapshot(day.Day, day.DayKey, day.Ts, new[] { InsightRow(7810, 7800, 7790, 7780) }, new[] { 69.0 }, "live",
                    null, 2, new[] { t + 5 }, new[] { true });
                journal.Observe(new StoreSnapshot(new[] { changed }), t + 5);
                var reloaded = new ObservationJournal(dir);
                Check(reloaded.Records.Length == 1 && reloaded.Records[0].SeenAt == t + 3, "restart preserves initial availability");
                Eq(reloaded.Records[0].Row[Col.C1], 7800, "server revision never replaces first-seen rank");
                Eq(reloaded.Records[0].Basis, 68.75, "original mapped basis frozen");
                var backfill = new DaySnapshot("2026-10-05", 20261005, new[] { t - 300 }, new[] { row }, new[] { 68.75 }, "live");
                Check(!journal.Observe(new StoreSnapshot(new[] { backfill }), t + 3), "late start cannot relabel old history as live observation");
                Check(File.ReadAllText(Path.Combine(dir, "observations.json")).IndexOf("CR1", StringComparison.Ordinal) < 0, "journal contains no licence material");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void ReviewTests()
        {
            long t = Mon0930 + 60;
            double[] a = InsightRow(7800, 7810, 7790, 7780), b = InsightRow(7810, 7800, 7790, 7780);
            var day = new DaySnapshot("2026-10-05", 20261005, new[] { t, t + 60, t + 120 },
                new[] { a, b, b }, new[] { 68.0, 68.0, 68.1 });
            Check(LevelInsights.LatestChange(day, 2, Col.C1, "C1").Contains("基差"), "recent basis movement not hidden by old rank swap");
            var hole = new DaySnapshot(day.Day, day.DayKey, new[] { t, t + 120 }, new[] { a, a }, new[] { 0.0, 0.0 });
            Check(LevelInsights.TenureMinutes(hole, 1, Col.C1) == 0, "missing minute breaks claimed rank continuity");
            var bars = new BarSeries();
            bars.Set(0, t, t + 59, 7801, 7800, 7802, 7798); bars.Set(1, t + 60, t + 119, 7801, 7800, 7802, 7798);
            int originalVersion = bars.Version, analysisVersion = bars.StudyVersion;
            bars.Set(0, t, t + 59, 7801, 7801, 7803, 7801);
            Check(bars.Version == originalVersion && bars.StudyVersion > analysisVersion, "closed OHLC corrections invalidate only analysis version");
            var noTime = ReactionStudy.Build(ReactionLevels(t), ReactionBars(t, 20), Array.Empty<ObservationRecord>(), false);
            Check(noTime.Summary("C1", false, 5, long.MaxValue).Count == 0, "non-time chart excluded despite sixty-second starts");
            Check(ChartAdmission.IsMinute("TimeFrame", "M1") && !ChartAdmission.IsMinute("Ticks", "M1")
                && !ChartAdmission.IsMinute("TimeFrame", "M3"), "explicit chart type and period required");
            var receiptBars = new BarSeries();
            receiptBars.Set(0, t - 60, t - 1, 7800); receiptBars.Set(1, t, t + 59, 7800); receiptBars.Set(2, t + 60, t + 119, 7800);
            long clock = t + 3;
            var receiptEngine = new LevelsEngine(receiptBars, new PriceRing(), (d, after) =>
            {
                if (after == 0) return Doc(d, "live", false, 1, new[] { Row(t, 7800, c1: 7800) });
                clock = t + 90; // the HTTP response arrives after the caller's scheduling clock
                return Doc(d, "live", false, 1, new[] { Row(t + 60, 7800, c1: 7800) });
            }, () => DateTimeOffset.FromUnixTimeSeconds(clock).UtcDateTime);
            receiptEngine.SetBasis(BasisMode.Manual, 0);
            receiptEngine.Step(DateTimeOffset.FromUnixTimeSeconds(t + 3).UtcDateTime);
            Check(!receiptEngine.Snapshot.Days[0].ObservedLive[0], "initial recent full response remains reconstruction");
            receiptEngine.Step(DateTimeOffset.FromUnixTimeSeconds(t + 65).UtcDateTime);
            Check(receiptEngine.Snapshot.Days[0].ReceivedAt[1] == t + 90 && receiptEngine.Snapshot.Days[0].ObservedLive[1],
                "incremental live row availability uses receipt clock after delayed transport");
            var p = new ProfileData(t, new[] { 7780.0, 7790.0, 7800.0, 7810.0, 7820.0 }, new[] { -8.0, -16.0, 12.0, 10.0, 5.0 });
            var frozen = new ObservationRecord { Day = day.Day, Ts = t, Epoch = 1, SeenAt = t + 3, Basis = 0, Row = a, Profile = p };
            var revised = new DaySnapshot(day.Day, day.DayKey, new[] { t }, new[] { InsightRow(7800, 7820, 7790, 7780) }, new[] { 0.0 }, "ready", null, 2);
            string text = string.Join("\n", InsightsText.Build(revised, 0, t, ReactionStudy.Empty, new[] { frozen }, "", true, false, false, false, false));
            Check(text.Contains("分布未提供"), "old profile never paired with revised runners-up or epoch");
            var q = new ProfileData(t + 60, p.Strike, new[] { -8.0, -16.0, 9.0, 15.0, 5.0 });
            string comparison = LevelInsights.CompareProfiles(p, q, 7800, 7810);
            Check(comparison.Contains("下降") && comparison.Contains("12") && comparison.Contains("15"), "observed weighted strength explains rank replacement without raw attribution");
            string dir = Path.Combine(Path.GetTempPath(), "cr-review-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            try
            {
                var j1 = new ObservationJournal(dir); var j2 = new ObservationJournal(dir);
                var live1 = new DaySnapshot(day.Day, day.DayKey, new[] { t }, new[] { a }, new[] { 0.0 }, "live", p, 1, new[] { t + 3 }, new[] { true });
                var live2 = new DaySnapshot(day.Day, day.DayKey, new[] { t + 60 }, new[] { b }, new[] { 0.0 }, "live", q, 1, new[] { t + 63 }, new[] { true });
                j1.Observe(new StoreSnapshot(new[] { live1 }), t + 4); j2.Observe(new StoreSnapshot(new[] { live2 }), t + 64);
                var saved = new ObservationJournal(dir);
                Check(saved.Records.Length == 2 && saved.Records[0].Profile != null, "two charts preserve records and stored profiles across restart");
                var recentBootstrap = new DaySnapshot(day.Day, day.DayKey, new[] { t + 120 }, new[] { a }, new[] { 0.0 }, "live", null, 1,
                    new[] { t + 123 }, new[] { false });
                Check(!j1.Observe(new StoreSnapshot(new[] { recentBootstrap }), t + 124), "recent bootstrap never becomes observed-live evidence");
                var lagged = new DaySnapshot(day.Day, day.DayKey, new[] { t + 180 }, new[] { a }, new[] { 0.0 }, "live", null, 1,
                    new[] { t + 190 }, new[] { true });
                j1.Observe(new StoreSnapshot(new[] { lagged }), t + 181);
                Check(new ObservationJournal(dir).Records[2].SeenAt == t + 190, "first availability cannot precede completed network receipt");
                File.WriteAllText(Path.Combine(dir, "observations.json"), "[{\"Day\":null}]");
                Check(new ObservationJournal(dir).Error.Length > 0, "nullable corrupt record preserves file and reports error");
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
