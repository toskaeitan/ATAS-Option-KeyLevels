using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void SnapshotPresentationTests()
        {
            var friday = new DaySnapshot("2026-10-02", 20261002, new[] { Fri0930 + 60 },
                new[] { new double[Col.Count] }, new[] { 50.0 }, "ready");
            Check(SnapshotPresentation.IsRightEdgeSession(friday, Fri0930, Fri0930 + 60), "historical viewport keeps its own right-edge levels");
            Check(!SnapshotPresentation.IsRightEdgeSession(friday, Mon0930, Mon0930 + 60), "Friday levels never extend to Monday's right edge while Monday loads");
            Check(SnapshotPresentation.IsRightEdgeSession(friday, Fri0930 + 12 * 3600, Fri0930 + 12 * 3600 + 60), "same NY date keeps completed session snapshot across UTC midnight");
            Check(!SnapshotPresentation.IsRightEdgeSession(friday, Fri0930 + 15 * 3600, Fri0930 + 15 * 3600 + 60), "NY midnight, not UTC midnight, changes the right-edge session");
            Check(!SnapshotPresentation.IsRightEdgeSession(null, Mon0930, Mon0930 + 60), "missing snapshot stays unavailable");
            Check(SnapshotPresentation.Caption(friday, Fri0930 + 60).Contains("10-02 09:31 ET")
                && SnapshotPresentation.Caption(friday, Fri0930 + 60).StartsWith("历史 "), "historical panel explicitly shows date and source state");
            var live = new DaySnapshot("2026-10-05", 20261005, new[] { Mon0930 + 60 },
                new[] { new double[Col.Count] }, new[] { 50.0 }, "live");
            Check(SnapshotPresentation.Caption(live, Mon0930 + 60) == "切点 10-05 09:31 ET", "live source caption reports actual cut instead of undated freshness claim");
            Check(SnapshotPresentation.IsRightEdgeSession(live, Mon0930 - 55800, Mon0930 + 60), "Sunday-evening daily bar retains the Monday cut actually inside it");
            Check(SnapshotPresentation.IsRightEdgeSession(friday, Fri0930 + 60, Mon0930), "Friday viewport stays historical even if next loaded bar is Monday");
            Check(!SnapshotPresentation.IsRightEdgeSession(live, Fri0930 + 60, Mon0930), "next loaded Monday start alone cannot admit Monday's later cut into Friday");
            long mondayEvening = Mon0930 + (20 * 60 + 15 - 9 * 60 - 30) * 60;
            Check(!SnapshotPresentation.IsRightEdgeSession(live, mondayEvening, mondayEvening + 60, true),
                "live edge never carries the last regular labels into the evening");
            var overnight = new DaySnapshot("2026-10-06", 20261006, new[] { mondayEvening + 60 },
                new[] { new double[Col.Count] }, new[] { 50.0 }, "live", overnight: true);
            Check(SnapshotPresentation.IsRightEdgeSession(overnight, mondayEvening + 60, mondayEvening + 90, true)
                && !SnapshotPresentation.IsRightEdgeSession(overnight, Mon0930 + 86400, Mon0930 + 86460, true),
                "overnight trading date is visible in the evening but retires before regular open");
            var barsGth = new BarSeries();
            barsGth.Set(0, mondayEvening, mondayEvening + 59, 7800);
            barsGth.Set(1, mondayEvening + 60, mondayEvening + 85, 7801);
            var engineGth = new LevelsEngine(barsGth, new PriceRing(),
                (day, after) => throw new InvalidOperationException("no regular bars"),
                overnightTransport: (day, after) => day == "2026-10-06"
                    ? Doc(day, "live", false, 1, new[] { "[" + (mondayEvening + 60) + ",7750]" })
                    : Doc(day, "ready", true, 1, Array.Empty<string>()));
            engineGth.Step(DateTimeOffset.FromUnixTimeSeconds(mondayEvening + 90).UtcDateTime);
            Check(engineGth.Snapshot.Find(mondayEvening, mondayEvening + 60, out DaySnapshot found, out int overnightRow)
                && found.Overnight && found.Day == "2026-10-06" && Math.Abs(found.Basis[overnightRow] - 50) < 0.01,
                "poll and map overnight with no regular bars for the trade date");
            var sparse = new BarSeries();
            long fridayClose = Fri0930 + 389 * 60;
            sparse.Set(0, fridayClose, fridayClose + 59, 7800);
            sparse.Set(1, Mon0930 + 5 * 60, Mon0930 + 5 * 60 + 59, 7810);
            var starts = new long[1]; var inferred = new long[1]; var actual = new long[1];
            sparse.CopyRange(0, 0, starts, inferred, actual);
            var fridayLast = new DaySnapshot("2026-10-02", 20261002, new[] { fridayClose },
                new[] { new double[Col.Count] }, new[] { 50.0 }, "ready");
            var sparseStore = new StoreSnapshot(new[] { fridayLast, live });
            long shownEnd = SnapshotPresentation.DisplayBarEnd(starts[0], inferred[0], actual[0]);
            Check(shownEnd == fridayClose + 59, "missing Monday opening bars cannot enlarge Friday's actual display extent");
            Check(sparseStore.Find(starts[0], shownEnd, out DaySnapshot selected, out int selectedRow)
                && selected.DayKey == 20261002 && SnapshotPresentation.IsRightEdgeSession(selected, starts[0], shownEnd),
                "Friday viewport keeps Friday snapshot when next loaded Monday bar is 09:35");
            Check(SnapshotPresentation.DisplayBarEnd(Mon0930 - 55800, Mon0930 + 8 * 3600, Mon0930 + 60) == Mon0930 + 60,
                "overnight daily bar uses its actual LastTime before selecting a cut");
            var bars = new BarSeries();
            AddSession(bars, 0, Mon0930, 5);
            var service = new FakeService();
            service.Days["2026-10-05"] = after => Doc("2026-10-05", "waiting", false, 1,
                new string[0], "读取今日已有行情");
            var engine = new LevelsEngine(bars, new PriceRing(), service.Get);
            engine.Step(new DateTime(2026, 10, 5, 14, 0, 0, DateTimeKind.Utc));
            Check(engine.Status.Contains("追赶") && !engine.Status.Contains("等待开盘"), "chart startup status exposes today's catch-up instead of pretending pre-open");
            Check(SnapshotPresentation.TryPastLabelX(100, 220, 30, out int labelX)
                && labelX >= 100 && labelX + 30 <= 220, "Friday close label stays before Monday starts when only Friday is loaded");
            Check(!SnapshotPresentation.TryPastLabelX(100, 115, 30, out labelX), "a narrow historical span omits text rather than spilling into the next session");
        }
    }
}
