using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void RecoveryPresentationTests()
        {
            var day = new DaySnapshot("2026-10-05", 20261005, new[] { Mon0930 + 60 },
                new[] { new double[Col.Count] }, new[] { 180.0 }, "recovering");
            Check(SnapshotPresentation.Caption(day, Mon0930 + 60).StartsWith("恢复中 "), "panel warns that displayed cut is recovering");
            var catching = new DaySnapshot(day.Day, day.DayKey, day.Ts, day.Vals, day.Basis, "catching_up");
            Check(SnapshotPresentation.Caption(catching, Mon0930 + 60).StartsWith("追赶中 "), "replay cuts are labelled catch-up rather than history or live");
            var bars = new BarSeries(); AddSession(bars, 0, Mon0930, 12);
            var service = new FakeService(); string state = "recovering";
            service.Days["2026-10-05"] = after => Doc("2026-10-05", state, false, 1,
                SessionRows(Mon0930, 1, state == "live" ? 11 : 1, after), "重新同步中");
            var engine = new LevelsEngine(bars, new PriceRing(), service.Get);
            var now = new DateTime(2026, 10, 5, 13, 41, 30, DateTimeKind.Utc);
            engine.Step(now);
            Check(engine.Status.Contains("自动恢复") && engine.Status.Contains("09:31") && !engine.Status.Contains("实时"), "retained stale cut cannot be presented as current live");
            state = "catching_up"; engine.Step(now.AddSeconds(35));
            Check(engine.Status.Contains("追赶") && engine.Snapshot.Days[0].Ts.Length == 1, "catch-up keeps old chart rows visible");
            state = "live"; engine.Step(now.AddSeconds(70));
            Check(engine.Status.Contains("实时 09:41") && engine.Snapshot.Days[0].Ts.Length == 11, "new minutes resume without recreating the indicator");
        }
    }
}
