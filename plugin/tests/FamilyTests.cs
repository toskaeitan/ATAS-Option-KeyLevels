using System;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void FamilyTests()
        {
            var bars = new BarSeries();
            AddSession(bars, 0, Fri0930, 3);
            string wrong = Doc("2026-10-02", "ready", true, 1,
                new[] { Row(Fri0930 + 60, 31000, 31100) }, "",
                "{\"ts\":" + (Fri0930 + 60) + ",\"bars\":[[31100,90]]}")
                .Replace("\"version\":1", "\"underlying\":\"NDXP\",\"units\":\"NDX index points\",\"version\":1");
            var engine = new LevelsEngine(bars, new PriceRing(), (d, a) => wrong);
            engine.Step(new DateTime(2026, 10, 5, 13, 31, 0, DateTimeKind.Utc));
            Check(engine.Snapshot.Days.Length == 0, "ES engine rejects explicit NDXP rows and profile before merge");
            Check(engine.Status.Contains("品种"), "wrong-family rejection explains source mismatch");

            string legacy = Doc("2026-10-02", "ready", true, 1, new[] { Row(Fri0930 + 60, 31000, 31100) });
            string ndxp = legacy.Replace("\"version\":1", "\"underlying\":\"NDXP\",\"units\":\"NDX index points\",\"version\":1");
            string spxw = legacy.Replace("\"version\":1", "\"underlying\":\"SPXW\",\"units\":\"SPX index points\",\"version\":1");
            foreach (string body in new[] { legacy, spxw, ndxp.Replace("NDX index points", "SPX index points"),
                "{\"version\":1,\"profile\":{\"ts\":1,\"bars\":[[7800,90]]}}" })
            {
                var nq = new LevelsEngine(bars, new PriceRing(), (d, a) => body, underlying: "NDXP");
                nq.Step(new DateTime(2026, 10, 5, 13, 31, 0, DateTimeKind.Utc));
                Check(nq.Snapshot.Days.Length == 0 && nq.Status.Contains("品种"), "NQ rejects unidentified, SPX or wrong-unit data, even profile-only");
            }
            var good = new LevelsEngine(bars, new PriceRing(), (d, a) => ndxp, underlying: "NDXP");
            good.Step(new DateTime(2026, 10, 5, 13, 31, 0, DateTimeKind.Utc));
            Check(good.Snapshot.Days.Length == 1 && good.Snapshot.Days[0].Ts.Length == 1, "NQ admits explicitly identified NDXP data");
            Eq(good.Snapshot.Days[0].Vals[0][Col.Spot], 31000, "NDX index points are not multiplied or divided");
            Check(OptionFamily.Ndx.AllowsInstrument("#NQZ6") && OptionFamily.Ndx.AllowsInstrument("MNQZ6")
                && OptionFamily.Ndx.AllowsInstrument("NDX"), "NDXP supported instrument family");
            Check(!OptionFamily.Ndx.AllowsInstrument("ESZ6") && !OptionFamily.Ndx.AllowsInstrument("QQQ")
                && !OptionFamily.Spx.AllowsInstrument("NQZ6"), "cross-index and ETF charts cannot use an additive index basis");
            Check(LevelsParser.Parse(legacy, "SPXW").Ts.Length == 1, "legacy hosted ES response stays compatible");
            Eq(OptionFamily.Ndx.ResolveServiceUrl(" \t"), "http://127.0.0.1:47616", "blank NQ service stays NDXP local");
            Eq(OptionFamily.Ndx.ResolveServiceUrl(null), "http://127.0.0.1:47616", "missing NQ setting stays NDXP local");
            Eq(OptionFamily.Spx.ResolveServiceUrl(""), "http://127.0.0.1:47615", "ES standalone default service is local");
            Eq(OptionFamily.Ndx.ResolveServiceUrl(" https://nq.example.test "), "https://nq.example.test", "explicit NQ author endpoint is supported");
            foreach (string symbol in new[] { "#ESZ6", " MESZ6 ", "@SPX" })
                Check(OptionFamily.ForInstrument(symbol) == OptionFamily.Spx, "unified indicator routes ES symbols to SPXW");
            foreach (string symbol in new[] { "#NQZ6", " mnqz6 ", "@NDX" })
                Check(OptionFamily.ForInstrument(symbol) == OptionFamily.Ndx, "unified indicator routes NQ symbols to NDXP");
            foreach (string symbol in new[] { null, "", "QQQM", "GCZ6" })
                Check(OptionFamily.ForInstrument(symbol) == null, "unified indicator skips unsupported charts");
            var family = OptionFamily.ForInstrument("#NQZ6");
            Eq(family.ResolveServiceUrl(OptionFamily.NormalizeLocalDefault("http://127.0.0.1:47615/")),
                OptionFamily.NdxServiceUrl, "saved ES loopback default follows an NQ chart");
            Eq(OptionFamily.NormalizeLocalDefault(" https://nq.example.test "), "https://nq.example.test",
                "explicit custom endpoint stays configured");

        }
    }
}
