using System;
using System.Drawing;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static double[] InsightRow(double c1, double c2, double p1, double p2)
        {
            var v = new double[Col.Count];
            Array.Fill(v, double.NaN);
            v[Col.C1] = c1; v[Col.C1 + 1] = c2;
            v[Col.P1] = p1; v[Col.P1 + 1] = p2; v[Col.Ab1] = p1;
            v[Col.Spot] = 7800;
            return v;
        }

        private static void InsightsTests()
        {
            long t = Mon0930 + 60;
            double[] row = InsightRow(7800, 7810, 7790, 7780);
            var p = new ProfileData(t, new double[] { 7780, 7790, 7800, 7810 }, new double[] { -8, -16, 12, 10 });
            StrengthGap c = LevelInsights.Strength(row, t, p, true);
            Check(c.Available, "matching C1/C2 profile available");
            Eq(c.Leader, 12, "C1 uses exact signed profile strength");
            Eq(c.GapPercent, 20, "gap divided by runner-up, not leader");
            Eq(LevelInsights.Strength(row, t, p, false).GapPercent, 100, "P gap compares magnitudes");
            Check(!LevelInsights.Strength(row, t + 60, p, true).Available, "stale profile cannot supply historic strength");
            var missing = new ProfileData(t, new double[] { 7800 }, new double[] { 12 });
            Check(!LevelInsights.Strength(row, t, missing, true).Available, "missing C2 never treated as zero");
            var bad = new ProfileData(t, p.Strike, new double[] { -8, -16, 8, 10 });
            Check(!LevelInsights.Strength(row, t, bad, true).Available, "inconsistent profile rank is unavailable");
            var near = new ProfileData(t, new double[] { 7799.9, 7810 }, new double[] { 12, 10 });
            Check(!LevelInsights.Strength(row, t, near, true).Available, "nearest-strike substitution forbidden");
            string basis = LevelInsights.Change(row, 68.75, row, 68.85, Col.C1, "C1");
            Check(basis.Contains("基差") && !basis.Contains("换位"), "same SPX strike identifies basis movement");
            string swap = LevelInsights.Change(row, 68.75, InsightRow(7810, 7800, 7790, 7780), 68.85, Col.C1, "C1");
            Check(swap.Contains("排名换位") && swap.Contains("归因未提供"), "rank replacement never claims volume/Gamma cause");
            Check(LevelInsights.Change(row, double.NaN, row, 68, Col.C1, "C1").Contains("缺失"), "unknown mapping remains unknown");
            Check(LevelInsights.BasisCaption(49, 49, BasisMode.Trailing5).Contains("+49")
                && LevelInsights.BasisCaption(49, 49, BasisMode.Trailing5).Contains("Δ+0"), "basis level is not confused with zero minute change");
            Check(LevelInsights.BasisCaption(-49, -48, BasisMode.PerRow).Contains("-49")
                && !LevelInsights.BasisCaption(-49, -48, BasisMode.PerRow).Contains("+-"), "negative basis never has a double sign");
            Check(LevelInsights.BasisCaption(49, 48, BasisMode.Trailing5).Contains("5分中位数"), "default five-minute mapping method is explicit");
            Check(LevelInsights.NearRank(new StrengthGap { Available = true, GapPercent = 4.9 }, 5), "small leader margin is visibly close");
            Check(!LevelInsights.NearRank(c, 5), "20 percent leader is not a near tie");
            Check(!LevelInsights.NearRank(new StrengthGap(), 5), "missing profile is not labeled a near tie");
        }

        private static void PanelTests()
        {
            long t = Mon0930 + 60;
            StoreSnapshot store = ReactionLevels(t);
            var study = ReactionStudy.Build(store, ReactionBars(t, 20), Array.Empty<ObservationRecord>());
            string text = string.Join("\n", InsightsText.Build(store.Days[0], 0, t + 359, study,
                Array.Empty<ObservationRecord>(), "", true, true, true, false, false));
            Check(text.Contains("未提供") && text.Contains("历史重算"), "unavailable profile and reconstruction provenance visible");
            Check(text.Contains("C1 5分 — (n=0)"), "panel cannot show a not-yet-completed result");
            string complete = string.Join("\n", InsightsText.Build(store.Days[0], 6, t + 360, study,
                Array.Empty<ObservationRecord>(), "", false, false, true, false, true));
            Check(complete.Contains("C1 5分 100% (n=1)"), "completed real reaction shown with denominator");
            Check(complete.Contains("上行2") && complete.Contains("下行2"), "detail contains measured excursions");
        }

        private static void VisualTests()
        {
            Eq(VisualInsights.Fraction(12, 24), 0.5, "paired bars share a magnitude scale");
            Check(double.IsNaN(VisualInsights.Fraction(double.NaN, 24)), "missing strength is not an empty zero bar");
            long t = Mon0930 + 60;
            var a = InsightRow(7800, 7810, 7790, 7780); var b = InsightRow(7810, 7800, 7790, 7780);
            var day = new DaySnapshot("2026-10-05", 20261005, new[] { t, t + 60, t + 120 }, new[] { a, b, b }, new[] { 68.0, 68.1, 68.2 });
            RankMovement m = VisualInsights.Movement(day, 2, Col.C1);
            Check(m.Available && m.At == t + 60 && m.Up, "rank arrow anchored at actual replacement, not later basis movement");
            Eq(m.OldPrice, 7868, "arrow starts at old frozen mapped price");
            Eq(m.NewPrice, 7878.1, "arrow ends at new frozen mapped price");
            Check(!VisualInsights.Movement(day, 0, Col.C1).Available, "no previous row means no fabricated arrow");
            Check(VisualInsights.PublishedBar(new[] { t, t + 60, t + 120 }, 3, t + 60) == 1,
                "chart arrow starts at publication cut, not preceding touch candle");
            Check(VisualInsights.PublishedBar(new[] { t, t + 60 }, 2, t + 120) == -1,
                "unloaded publication bar does not create a marker at an earlier time");
            Check(VisualInsights.PublishedBar(new[] { t, t + 120 }, 2, t + 60) == -1,
                "missing publication minute does not shift event to a later candle");
            var events = VisualInsights.ChangedRows(day, t + 60, t + 60).GetEnumerator();
            Check(events.MoveNext() && events.Current == 1 && !events.MoveNext(), "leftmost and single-bar views retain their publication event");
            var neutral = new DaySnapshot(day.Day, day.DayKey, new[] { t, t + 60 }, new[] { a, b }, new[] { 68.0, 58.0 });
            Check(VisualInsights.Movement(neutral, 1, Col.C1).Direction == 0, "basis-offset rank replacement has neutral mapped direction");
        }

        private static void PanelInteractionTests()
        {
            var surface = new Rectangle(100, 50, 800, 600);
            var panel = new Rectangle(112, 282, 420, 220);
            var drag = new PanelDrag();
            drag.Bind(surface, panel, 30);
            Check(!drag.Begin(new Point(130, 330), true), "panel body does not intercept chart drag");
            Check(!drag.Begin(new Point(130, 290), false), "right button does not move panel");
            Check(drag.Begin(new Point(130, 290), true), "left header press starts drag");
            Check(drag.Move(new Point(230, 190)), "drag handles movement");
            Check(drag.Bounds.Location == new Point(212, 182), "panel follows pointer without changing size");
            drag.Move(new Point(-500, -500));
            Check(drag.Bounds.Location == new Point(112, 62), "panel stays inside chart at top left");
            drag.End(new Point(2000, 2000));
            Check(!drag.Active && drag.Bounds.Location == new Point(468, 418), "release clamps right bottom and ends drag");
            var saved = PanelDrag.Place(surface, 420, 220, false, false, 356, 356);
            Check(saved == drag.Bounds, "persisted top-left offsets restore dragged position");
            drag.InvalidateHit();
            Check(!drag.Begin(new Point(480, 430), true), "undrawn panel cannot capture a press");
        }
    }
}
