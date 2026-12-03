using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void QuoteObservationTests()
        {
            string metrics = "{\"ts\":1000,\"source\":\"cbbo-1m\",\"contracts\":6,\"quoted\":5,\"pairs\":2,\"recent\":4,\"median_spread_percent\":2,\"p90_age_seconds\":80}";
            string Wire(string q, string family = "NDXP") => "{\"underlying\":\"" + family
                + "\",\"profile\":{\"ts\":1000,\"bars\":[[30000,20]],\"quotes\":" + q + "}}";
            var profile = LevelsParser.Parse(Wire(metrics)).Profile;
            var q = profile.Quotes;
            Check(q != null && q.Contracts == 6 && q.Quoted == 5 && q.Pairs == 2 && q.Recent == 4
                && q.MedianSpreadPercent == 2 && q.P90AgeSeconds == 80, "same-cut NDXP quote observations survive wire parsing");
            Check(QuoteObservation.Lines(q)[0] == "报价 5/6 · 配对2", "coverage label states denominator and paired strikes");
            Check(QuoteObservation.Lines(null)[0].Contains("未提供"), "old cache observations stay unknown");
            Check(LevelsParser.Parse(Wire(metrics, "SPXW")).Profile.Quotes == null, "ES ignores NQ diagnostic metadata");
            foreach (string invalid in new[] { metrics.Replace("1000", "999"), metrics.Replace("1000", "\"invalid\""), metrics.Replace("1000", "null"), metrics.Replace("cbbo-1m", "invented"),
                metrics.Replace("\"quoted\":5", "\"quoted\":7"), metrics.Replace("\"recent\":4", "\"recent\":6"),
                metrics.Replace("\"pairs\":2", "\"pairs\":3"), metrics.Replace("\"contracts\":6", "\"contracts\":6.5"),
                metrics.Replace("\"p90_age_seconds\":80", "\"p90_age_seconds\":-1"), metrics.Replace("\"median_spread_percent\":2", "\"median_spread_percent\":201") })
                Check(LevelsParser.Parse(Wire(invalid)).Profile.Quotes == null, "inconsistent observation rejected without discarding profile");
            var absent = LevelsParser.Parse(Wire(metrics.Replace("\"median_spread_percent\":2", "\"median_spread_percent\":null"))).Profile.Quotes;
            Check(absent != null && !absent.MedianSpreadPercent.HasValue, "missing spread is not invented as zero");
            var fallback = LevelsParser.Parse(Wire(metrics.Replace("cbbo-1m", "trade-bbo"))).Profile.Quotes;
            Check(QuoteObservation.Lines(fallback)[0].StartsWith("成交BBO"), "fallback source labelled");
            var day = new DayRows("2026-10-20");
            day.Merge(new LevelsResponse { Profile = profile }, 0, out _);
            day.Merge(new LevelsResponse { Profile = LevelsParser.Parse(Wire(metrics.Replace("\"recent\":4", "\"recent\":3"))).Profile }, 0, out _);
            Check(day.ProfileChanged && day.Profile.Value[0] == 20, "metadata-only change publishes without modifying profile values");
            var bars = new BarSeries(); AddSession(bars, 0, Mon0930, 12);
            var transport = new FakeService();
            transport.Days["2026-10-05"] = _ => Doc("2026-10-05", "connecting", false, 1, Array.Empty<string>(), "读取 NDXP 合约定义与统计");
            var engine = new LevelsEngine(bars, new PriceRing(), transport.Get);
            engine.Step(new DateTime(2026, 10, 5, 13, 41, 0, DateTimeKind.Utc));
            Check(engine.Status.Contains("读取 NDXP 合约定义与统计") && !engine.Status.Contains("等待开盘"),
                "contract loading state is visible instead of waiting for open");
        }
    }
}
