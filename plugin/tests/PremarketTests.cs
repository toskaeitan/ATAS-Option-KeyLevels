using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void PremarketTests()
        {
            var utc = new DateTime(2026, 12, 3, 3, 0, 0, DateTimeKind.Utc);
            Check(PremarketBrief.TargetDay(utc) == "2026-12-03", "evening ET projects next trading day");
            Check(PremarketBrief.TargetDay(utc.AddDays(2)) == "2026-12-07", "weekend rolls forward");
            Check(string.Join(",", PremarketBrief.RecentDays("2026-12-07"))
                == "2026-12-07,2026-12-04,2026-12-03,2026-12-02,2026-12-01", "lookback walks four preceding weekdays");
            var window = PremarketBrief.Window.ForDay("2026-12-02");
            Check(NyTime.FormatHm(window.Start) == "18:00" && NyTime.FormatHm(window.Open) == "09:30"
                && NyTime.FormatHm(window.Close) == "16:00" && window.Start < window.Open && window.Open < window.Close,
                "reference window spans the corresponding futures evening through cash close");
            string body = """
                {"version":1,"state":"ready","day":"2026-12-03","source_day":"2026-12-02",
                 "expiry":"2026-12-03","underlying":"NDXP","units":"NDX index points",
                 "cut":1796245140,"spot":27381.80,"calls":[[27720,136.68],[27525,79.30]],
                 "puts":[[27100,49.36],[27000,28.10]],
                 "profile":{"ts":1796245140,"bars":[[27000,-28.10],[27100,-49.36],[27525,79.30],[27720,136.68]]}}
                """;
            var brief = PremarketBrief.TryParse(body, OptionFamily.Ndx, "2026-12-03");
            Check(brief.SourceDay == "2026-12-02", "premarket quote origin is exposed separately from target expiry");
            var bars = new BarSeries();
            var estimated = PremarketBrief.TryParse(body.Replace("\"profile\"", "\"zero_gamma_estimate\":{"
                + "\"start\":" + PremarketBrief.Window.ForDay("2026-12-03").Start
                + ",\"roots\":[[27350,27400],[],[27360]]},\"profile\""), OptionFamily.Ndx, "2026-12-03");
            long start = PremarketBrief.Window.ForDay("2026-12-03").Start;
            Check(estimated.EstimatedZeroGamma(start, 27460, 43) == 27443
                && estimated.EstimatedZeroGamma(start, 27390, 43) == 27393,
                "futures price selects nearest modeled root after basis mapping");
            Check(estimated.EstimatedZeroGamma(start + 120, 28205, 43) == 27403,
                "outer crossing is available for a faint reference line when the futures price is covered");
            Check(double.IsNaN(estimated.EstimatedZeroGamma(start + 60, 27460, 43))
                && double.IsNaN(estimated.EstimatedZeroGamma(start + 180, 27460, 43))
                && double.IsNaN(estimated.EstimatedZeroGamma(start, 29000, 43)),
                "no estimate on empty minutes, outside the supplied session, or beyond the prior-spot coverage");
            var calibrated = PremarketBrief.TryParse(body.Replace("\"profile\"", "\"zero_gamma_estimate\":{"
                + "\"start\":" + start + ",\"spot\":27400,\"roots\":[[27410],[]]},\"profile\""), OptionFamily.Ndx, "2026-12-03");
            Check(calibrated.EstimatedZeroGamma(start, 27460, 43, 27440, 0.25) == 27460.50,
                "blend the nearest modeled root and the premarket futures drift using the chosen weight");
            Check(calibrated.EstimatedZeroGamma(start + 60, 27460, 43, 27440, 0.25) == 27463,
                "use the price-based estimate when a calibrated chain has no crossing");
            var scores = new System.Collections.Generic.SortedDictionary<string, double[]>();
            for (int i = 0; i < 31; i++)
                scores[new DateOnly(2026, 10, 1).AddDays(i).ToString("yyyy-MM-dd")] =
                    i == 0 ? new[] { 0d, 0d, 0d, 0d, 10000d } : new[] { 50d, 20d, 10d, 30d, 40d };
            scores["2026-11-01"] = new[] { 0d, 0d, 10000d, 0d, 0d };
            Check(NqGammaCalibration.SelectWeight(scores, "2026-11-01") == 0.5,
                "calibration uses only the latest 30 prior observations");
            Check(NqGammaCalibration.SelectWeight(scores, "2026-11-02") == 0.25,
                "an opening observation can affect later sessions");
            var overnight = new BarSeries();
            overnight.Set(0, start, start + 58, 27460);
            overnight.Set(1, start + 60, start + 61, 28000);
            overnight.Set(2, start + 240, start + 250, 28500);
            Check(overnight.TryClosedCut(0, out long cut, out double price)
                && cut == start + 60 && price == 27460
                && !overnight.TryClosedCut(1, out _, out _) && !overnight.TryClosedCut(2, out _, out _),
                "model uses the preceding close and ignores gaps and forming bars");
            var smooth = new BarSeries();
            for (int i = 0; i < 7; i++)
                smooth.Set(i, start + 60 * i, start + 60 * i + 58, 27000 + 10 * i);
            Check(smooth.TryAverageClosedCut(5, 5, out cut, out price, out double mean)
                && cut == start + 360 && price == 27050 && mean == 27030,
                "NQ anchor averages only the last five closed minute bars");
            smooth.Set(7, start + 600, start + 658, 28000);
            smooth.Set(8, start + 660, start + 718, 28010);
            Check(smooth.TryAverageClosedCut(7, 5, out cut, out price, out mean)
                && cut == start + 660 && mean == 28000,
                "NQ anchor restarts after a market data gap");
            Check(brief.Lines(bars, BasisMode.RunningMedian, 0, 5)[0] == "等待来源时点的期货价格", "no invented basis");
            bars.Set(0, brief.Cut - 60, brief.Cut - 1, 27424.80);
            bars.Set(1, brief.Cut, brief.Cut + 30, 28001);
            string[] lines = brief.Lines(bars, BasisMode.RunningMedian, 0, 5);
            Check(lines[0].Contains("27763.00") && lines[0].Contains("27568.00")
                && lines[1].Contains("27143.00"), "map both sides with matched price difference");
            Check(brief.Lines(bars, BasisMode.Manual, 50, 5)[0].Contains("27770.00"), "manual chart basis respected");
            var previous = new DaySnapshot("2026-12-02", 20261202, new[] { brief.Cut },
                new[] { new double[Col.Count] }, new[] { 43.05 });
            var store = new StoreSnapshot(new[] { previous });
            Check(brief.Lines(bars, BasisMode.RunningMedian, 0, 5, store)[0].Contains("27763.05"),
                "use existing prior-session chart basis when available");
            var levels = brief.Map(43.05, 5);
            Check(brief.StrengthPercent(levels[0]) == 100 && brief.StrengthPercent(levels[1]) == 58,
                "review strength remains relative to the original premarket profile peak");
            var view = brief.BuildProfile(true, 100, 1);
            Check(brief.Profile.MaxAbs == 136.68 && view.Bars.Length == 4 && view.Bars[0].Value < 0
                && view.Bars[^1].Value > 0, "premarket profile keeps signed strengths and leaders outside the display radius");
            Check(Math.Abs(brief.Basis(bars, BasisMode.RunningMedian, 0, store) - 43.05) < 1e-9,
                "premarket bars and lines use the same chart basis");
            var old = PremarketBrief.TryParse(body.Replace("\"ts\":1796245140", "\"ts\":1796245080"),
                OptionFamily.Ndx, "2026-12-03");
            Check(old != null && old.Profile == null, "profile from a different cut is excluded while the brief still works");

            Check(PremarketBrief.TryParse(body.Replace("\"expiry\":\"2026-12-03", "\"expiry\":\"2026-12-02"),
                OptionFamily.Ndx, "2026-12-03") == null, "expired anchor rejected");
            Check(PremarketBrief.TryParse(body, OptionFamily.Spx, "2026-12-03") == null, "wrong product rejected");
        }
    }
}
