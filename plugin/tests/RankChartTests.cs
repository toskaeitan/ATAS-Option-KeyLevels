using System;
using System.Linq;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void RankChartTests()
        {
            var rows = new[]
            {
                InsightRow(7800, 7810, 7790, 7780), InsightRow(7810, 7800, 7780, 7790),
                InsightRow(7810, 7800, 7780, 7790), InsightRow(7800, 7810, 7790, 7780),
            };
            var ts = new[] { Mon0930 + 60, Mon0930 + 120, Mon0930 + 180, Mon0930 + 240 };
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i][Col.ZeroGamma] = 7795;
                rows[i][Col.Em] = 15;
                rows[i][Col.MZeroGamma] = 80;
                rows[i][Col.MC1] = 120 + i * 10;
                rows[i][Col.MP1] = 100 + i * 20;
            }
            var profile = new ProfileData(ts[3], new[] { 7800.0, 7810, 7790, 7780 }, new[] { 150.0, 100, -160, -90 });
            var day = new DaySnapshot("2026-10-05", 20261005, ts, rows, new[] { 49.0, 49.25, 49.5, 49.75 }, "live", profile, 1);
            var filtered = RankSwitchFilter.Build(day, Proofs(day, 20, 20, 20, 20), 5, 2, ts[0]);
            var source = new StoreSnapshot(new[] { day });
            var frame = new RankChartFrame(new[] { filtered }, source);
            Check(frame.Matches(source), "main chart admits its matching source publication");
            Check(!frame.Matches(new StoreSnapshot(new[] { day })), "a newer source publication cannot reuse an older display frame");
            Check(!frame.Matches(StoreSnapshot.Empty), "source reset cannot keep displaying old live levels");
            Check(frame.Find(ts[1] - 60, ts[1], out DaySnapshot shown, out DaySnapshot raw, out int row), "main chart finds the candidate cut");
            Eq(shown.Mapped(row, Col.C1), 7849.25, "C1 heat/line/guide coordinate holds old strike with current basis");
            Eq(shown.Mapped(row, Col.P1), 7839.25, "P1 heat/line/guide coordinate holds old strike with current basis");
            Check(ReferenceEquals(raw, day), "analysis and profile receive the original source day");
            Eq(raw.Vals[row][Col.C1], 7810, "display projection cannot mutate author C1");
            Eq(raw.Vals[row][Col.P1], 7780, "display projection cannot mutate author P1");
            Eq(shown.Vals[row][Col.MC1], double.NaN, "held C1 with no exact-cut magnitude does not borrow raw leader strength");
            Eq(shown.Vals[row][Col.MP1], double.NaN, "held P1 with no exact-cut magnitude does not borrow raw leader strength");
            Eq(frame.HeatBucket(shown, row, Kinds.C1, 200), -1, "unknown held C1 renders a neutral line rather than a heat floor");
            Eq(frame.HeatBucket(shown, row, Kinds.P1, 0), -1, "unknown held P1 never renders medium heat when no peak is known");
            Eq(frame.SourceDay(shown).Vals[row][Col.MC1], 130, "heat normalization keeps the original raw magnitude");
            Eq(frame.HeatBucket(shown, row, Kinds.ZeroGamma, 200), 7, "unrelated known zero-gamma keeps original heat bucket");
            var tags = Tags.Build(shown.Vals[row], shown.Basis[row], double.NaN, new TagOptions());
            Eq(tags.Single(t => t.Text == "C1").P, 7849.25, "right-edge C1 tag agrees with held main-chart trail");
            Eq(tags.Single(t => t.Text == "P1").P, 7839.25, "right-edge P1 tag agrees with held main-chart trail");
            Eq(shown.Mapped(row, Col.ZeroGamma), 7844.25, "unrelated zero-gamma display retains original mapping");
            Eq(shown.Vals[row][Col.Em], 15, "expected move is unaffected");
            Eq(shown.Vals[row][Col.C1 + 1], 7800, "raw runner-up ranking remains intact");
            Check(ReferenceEquals(shown.Profile, profile), "original strike distribution is preserved");

            shown = frame.Display.Days[0];
            Eq(shown.Mapped(2, Col.C1), 7859.5, "C1 trail switches at the second confirmed cut");
            Eq(shown.Mapped(2, Col.P1), 7829.5, "P1 trail switches at the second confirmed cut");
            Eq(shown.Vals[2][Col.MC1], 140, "confirmed raw C1 keeps its actual magnitude");
            Eq(frame.HeatBucket(shown, 2, Kinds.C1, 200), 10, "confirmed C1 retains the original known-strength heat formula");
            Eq(shown.Mapped(3, Col.C1), 7859.75, "unconfirmed return does not move C1 trail back");
            Eq(shown.Mapped(3, Col.P1), 7829.75, "unconfirmed return does not move P1 trail back");
            Eq(shown.Vals[3][Col.MC1], 100, "held C1 uses its own exact current profile magnitude");
            Eq(shown.Vals[3][Col.MP1], 90, "held P1 uses magnitude of its own negative profile value");
            Eq(frame.HeatBucket(shown, 3, Kinds.C1, 200), 8, "exact current held magnitude remains a known heat value");
            Eq(raw.Vals[3][Col.MC1], 150, "original magnitude remains unchanged");
            Check(frame.Find(ts[1], ts[2], out shown, out raw, out row), "closed candidate bar contains the second cut at its end");
            int trailRow = frame.TrailRow(shown, ts[1]);
            Eq(shown.Mapped(trailRow, Col.C1), 7849.25, "candidate candle cannot paint end-of-bar confirmation at its earlier start");
            Eq(shown.Mapped(frame.TrailRow(shown, ts[2]), Col.C1), 7859.5, "new C1 starts on its confirmation candle, aligned with the arrow");
            Check(frame.TrailRow(shown, ts[0] - 60) == -1, "first option cut cannot paint an earlier candle");

            var flip = FilterDay(new[] { 7800.0, 7810, 7800 });
            frame = new RankChartFrame(new[] { RankSwitchFilter.Build(flip, Proofs(flip, 20, 20, 20), 5, 2, flip.Ts[0]) });
            Eq(frame.Display.Days[0].Mapped(1, Col.C1), 7849, "main-chart A-B-A shows no transient jump");
            Eq(frame.Display.Days[0].Mapped(2, Col.C1), 7849, "main-chart A-B-A ends at unchanged held level");
            Check(!frame.Find(flip.Ts[2] + 120, flip.Ts[2] + 180, out shown, out raw, out row), "display does not extend across an absent minute");
            var unknown = RankSwitchFilter.Build(flip, Array.Empty<RankProof>(), 5, 2, flip.Ts[0]);
            frame = new RankChartFrame(new[] { unknown });
            Eq(frame.Display.Days[0].Mapped(1, Col.C1), 7849, "missing live strength keeps the main-chart held rank");

            var excursionRows = new[] {
                InsightRow(7800, 7810, 7790, 7780), InsightRow(7810, 7800, 7780, 7790),
                InsightRow(7810, 7800, 7780, 7790), InsightRow(7810, 7800, 7780, 7790),
                InsightRow(7810, 7800, 7780, 7790), InsightRow(7800, 7810, 7790, 7780)
            };
            var excursionTs = Enumerable.Range(0, 6).Select(i => Mon0930 + i * 60L).ToArray();
            var past = new DaySnapshot("2026-10-05", 20261005, excursionTs, excursionRows,
                new[] { 49.0, 49.0, 49.0, 49.0, 49.0, 49.0 }, "ready");
            frame = new RankChartFrame(new[] { RankSwitchFilter.Build(past, Array.Empty<RankProof>(), 5, 2, 0) });
            shown = frame.Display.Days[0];
            Eq(shown.Mapped(frame.TrailRow(shown, excursionTs[3]), Col.C1), 7849,
                "historical main C1 trail suppresses multi-minute round trips");
            Eq(shown.Mapped(frame.TrailRow(shown, excursionTs[3]), Col.P1), 7839,
                "historical main P1 trail suppresses multi-minute round trips");
            tags = Tags.Build(shown.Vals[3], shown.Basis[3], double.NaN, new TagOptions());
            Eq(tags.Single(t => t.Text == "P1").P, 7839, "historical price tag shares multi-minute held state");
            Eq(past.Vals[3][Col.P1], 7780, "historical debounce preserves the original author's P1");
        }
    }
}
