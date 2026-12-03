// Console tests for the ATAS-free logic in ../src/Core. No test framework: exit code 0 = all passed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static int _passed, _failed;

        // 2026-10-02 (Friday) 09:30 America/New_York = 13:30 UTC (EDT).
        private const long Fri0930 = 1790947800;
        private const long Mon0930 = Fri0930 + 3 * 86400;

        private static int Main()
        {
            Run("parser: columns by name, nulls, epoch", ParserTests);
            Run("merge: incremental after", MergeTests);
            Run("merge: epoch reset", EpochTests);
            Run("row lookup: boundaries", RowLookupTests);
            Run("basis: running median causality", BasisTests);
            Run("magnitude columns and profile: parsing, store", ProfileTests);
            Run("heat trail formulas", HeatTests);
            Run("tags: build, 0.3 merge, fill adoption, max 3 names", TagTests);
            Run("tags: two-pass spreading", SpreadTests);
            Run("time: New York dates and DST", NyTimeTests);
            Run("bars: session days and cut prices", BarTests);
            Run("ring: live price at cut", RingTests);
            Run("engine: schedule, incremental fetch, snapshots", EngineTests);
            Run("engine: epoch change refetches the day", EngineEpochTests);
            Run("engine: live row priced from the ring; unreachable service", EngineLiveTests);
            Run("http transport: loopback round trip", HttpTests);
            Run("licence: signature, expiry, machine binding", LicenseTests);
            Run("insights: strength gaps and honest rank/basis changes", InsightsTests);
            Run("reaction study: publication causality and complete windows", ReactionTests);
            Run("journal: first-seen evidence survives revisions and restart", JournalTests);
            Run("panel: causal summaries and explicit unavailable state", PanelTests);
            Run("review regressions: correction, continuity, provenance and chart admission", ReviewTests);
            Run("visual insights: shared strength scale and ranked movement", VisualTests);
            Run("panel interaction: header drag, bounds and persisted placement", PanelInteractionTests);
            Run("panel disclosure: click, cancel, drag and instance isolation", PanelDisclosureTests);
            Run("rank debounce: persistence, strength evidence and causality", RankFilterTests);
            Run("rank evidence: capture, mapping isolation and epoch reset", RankEvidenceTests);
            Run("main chart ranks: held trails, tags and source isolation", RankChartTests);
            Run("option family admission before merge", FamilyTests);
            Run("right-edge session and dated cut presentation", SnapshotPresentationTests);
            Run("premarket date, formula and source validation", PremarketTests);
            Run("NQ compact profile keeps rank evidence and scales actual strikes", NqProfileTests);
            Run("NQ quote observations remain causal and optional", QuoteObservationTests);
            Run("NQ recovery keeps stale cuts honest and resumes incrementally", RecoveryPresentationTests);
            Console.WriteLine();
            Console.WriteLine("RESULT: " + _passed + " checks passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }

        // Tokens signed by tools/atas_gex/engine/license.py with a throw-away test key (not the issuer key).
        private const string TestX = "dbca9df686cb7e307b627ea1099a54ee3656736d93f47099c958256015d1ae4e";
        private const string TestY = "d5fac20e98eb34b497b90e1d825f61a4a8ccc36202c6fd55884ad2d2a6b1afaa";
        private const string TestToken = "CR1.eyJpZCI6ImVjMTk4MGYzZDI4YiIsIm5hbWUiOiJ0ZXN0IiwiZXhwIjoiMjAyNy0wMS0wMSIsImxpdmUiOnRydWV9.rHkrwNeFYI6eT_PRbQ3wdn0BVUoa0v56Bq4vyRLEBVLDQXt8s2NfqsXIltSiKcMfu_pjwcAM9AS5ARvLzsIsaw";
        private const string BoundToken = "CR1.eyJpZCI6IjA2MmIwZjdhZjA3ZSIsIm5hbWUiOiJib3VuZCIsImV4cCI6IjIwMjctMDEtMDEiLCJsaXZlIjpmYWxzZSwibWFjaGluZSI6IkFCQ0RFRjEyMzQ1NiJ9.syH0vhTfuNfExnnFvsOROMa_K30veQkB8BDu8dBJflcCnJ2Pq5mFKfsIv1yz7TJH1KcEvuTvfPOUqdKN_kjHoA";

        private static void LicenseTests()
        {
            var now = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);
            LicenseInfo ok = License.Check(TestToken, "ANY", now, TestX, TestY);
            Check(ok.Valid && ok.Live && ok.Name == "test" && ok.Exp == "2027-01-01" && ok.Id == "ec1980f3d28b", "valid licence parsed");
            Check(License.Check(TestToken, "ANY", new DateTime(2027, 1, 1, 23, 59, 0, DateTimeKind.Utc), TestX, TestY).Valid, "valid on the expiry day");
            Check(!License.Check(TestToken, "ANY", new DateTime(2027, 1, 2, 0, 0, 1, DateTimeKind.Utc), TestX, TestY).Valid, "expired the day after");
            Check(!License.Check(TestToken, "ANY", now).Valid, "a test-key licence fails against the issuer key");
            Check(!License.Check(TestToken.Substring(0, TestToken.Length - 2) + "AA", "ANY", now, TestX, TestY).Valid, "tampered signature");
            string[] parts = TestToken.Split('.');
            string forged = parts[0] + "." + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"id\":\"x\",\"name\":\"x\",\"exp\":\"2099-01-01\",\"live\":true}")).TrimEnd('=') + "." + parts[2];
            Check(!License.Check(forged, "ANY", now, TestX, TestY).Valid, "changed payload");
            Check(!License.Check("", "ANY", now, TestX, TestY).Valid && !License.Check("garbage", "ANY", now, TestX, TestY).Valid, "empty and malformed");
            LicenseInfo bound = License.Check(BoundToken, "abcdef123456", now, TestX, TestY);
            Check(bound.Valid && !bound.Live, "machine-bound licence on its machine, history only");
            Check(!License.Check(BoundToken, "000000000000", now, TestX, TestY).Valid, "machine-bound licence elsewhere");
            Check(License.MachineCode().Length == 12, "machine code is 12 hex digits");
        }

        private static void Run(string name, Action test)
        {
            int failedBefore = _failed;
            try { test(); }
            catch (Exception ex) { _failed++; Console.WriteLine("  EXCEPTION " + ex); }
            Console.WriteLine((_failed == failedBefore ? "PASS  " : "FAIL  ") + name);
        }

        private static void Check(bool condition, string what)
        {
            if (condition) { _passed++; return; }
            _failed++;
            Console.WriteLine("  FAILED: " + what);
        }

        private static void Eq(double actual, double expected, string what)
        {
            bool ok = double.IsNaN(expected) ? double.IsNaN(actual) : Math.Abs(actual - expected) < 1e-9;
            Check(ok, what + " (expected " + expected.ToString(CultureInfo.InvariantCulture) + ", got "
                + actual.ToString(CultureInfo.InvariantCulture) + ")");
        }

        private static void Eq(string actual, string expected, string what)
        {
            Check(actual == expected, what + " (expected \"" + expected + "\", got \"" + actual + "\")");
        }

        // ---- helpers ----
        private const string Columns =
            "[\"ts\",\"spot\",\"zero_gamma\",\"long_gamma\",\"short_gamma\",\"em\",\"coi\",\"poi\"," +
            "\"c1\",\"c2\",\"c3\",\"c4\",\"c5\",\"c6\",\"p1\",\"p2\",\"p3\",\"p4\",\"p5\",\"p6\",\"ab1\",\"ab2\",\"ab3\"," +
            "\"m_zero_gamma\",\"m_long_gamma\",\"m_short_gamma\",\"m_c1\",\"m_p1\"]";

        private static string Num(double v) { return double.IsNaN(v) ? "null" : v.ToString("R", CultureInfo.InvariantCulture); }

        /// <summary>A row with spot and a few levels; everything else null.</summary>
        private static string Row(long ts, double spot, double zeroGamma = double.NaN, double c1 = double.NaN, double p1 = double.NaN,
            double mZero = double.NaN, double mC1 = double.NaN)
        {
            var v = new double[Col.Count];
            for (int i = 0; i < v.Length; i++) v[i] = double.NaN;
            v[Col.Spot] = spot; v[Col.ZeroGamma] = zeroGamma; v[Col.C1] = c1; v[Col.P1] = p1;
            v[Col.MZeroGamma] = mZero; v[Col.MC1] = mC1;
            return "[" + ts.ToString(CultureInfo.InvariantCulture) + "," + string.Join(",", v.Select(Num)) + "]";
        }

        private static string Doc(string day, string state, bool final, long epoch, IEnumerable<string> rows, string message = "",
            string profile = null)
        {
            if (profile != null)
                return Doc(day, state, final, epoch, rows, message).TrimEnd('}') + ",\"profile\":" + profile + "}";
            return "{\"version\":1,\"day\":\"" + day + "\",\"state\":\"" + state + "\",\"message\":\"" + message
                + "\",\"final\":" + (final ? "true" : "false") + ",\"epoch\":" + epoch.ToString(CultureInfo.InvariantCulture)
                + ",\"columns\":" + Columns + ",\"rows\":[" + string.Join(",", rows) + "]}";
        }

        // ---- tests ----
        private static void ParserTests()
        {
            // Column order differs from the internal layout and contains an unknown column.
            string json = "{\"version\":1,\"day\":\"2026-10-02\",\"state\":\"ready\",\"message\":\"\",\"final\":true,\"epoch\":7,"
                + "\"columns\":[\"c1\",\"future_column\",\"ts\",\"spot\",\"zero_gamma\",\"em\",\"p1\"],"
                + "\"rows\":[[7750,123,1790947860,7735.96,7741.2,47.2,null],[null,1,1790947920,7736.5,null,47.0,7700]]}";
            LevelsResponse r = LevelsParser.Parse(json);
            Check(r.Version == 1 && r.Day == "2026-10-02" && r.State == "ready" && r.Final && r.Epoch == 7, "header fields");
            Check(r.Ts.Length == 2 && r.Ts[0] == 1790947860 && r.Ts[1] == 1790947920, "ts by name");
            Eq(r.Rows[0][Col.C1], 7750, "c1 read by name");
            Eq(r.Rows[0][Col.Spot], 7735.96, "spot");
            Eq(r.Rows[0][Col.ZeroGamma], 7741.2, "zero_gamma");
            Eq(r.Rows[0][Col.Em], 47.2, "em");
            Eq(r.Rows[0][Col.P1], double.NaN, "null p1 → NaN");
            Eq(r.Rows[1][Col.C1], double.NaN, "null c1 → NaN");
            Eq(r.Rows[1][Col.P1], 7700, "p1 second row");
            Eq(r.Rows[0][Col.LongGamma], double.NaN, "absent column → NaN");

            LevelsResponse empty = LevelsParser.Parse("{\"version\":1,\"day\":\"2026-10-09\",\"state\":\"waiting\",\"final\":false}");
            Check(empty.Ts.Length == 0 && empty.State == "waiting" && !empty.Final && empty.Epoch == 0, "no rows / no epoch");

            bool threw = false;
            try { LevelsParser.Parse("<html>oops</html>"); } catch (FormatException) { threw = true; }
            Check(threw, "invalid JSON → FormatException");
            threw = false;
            try { LevelsParser.Parse("{\"version\":1,\"columns\":[\"spot\"],\"rows\":[[1]]}"); } catch (FormatException) { threw = true; }
            Check(threw, "rows without ts column → FormatException");
        }

        private static void MergeTests()
        {
            var day = new DayRows("2026-10-02");
            Check(day.LastTs == 0, "empty day asks after=0");
            MergeResult mr = day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1,
                new[] { Row(100, 10), Row(160, 11), Row(220, 12) })), 0, out int added);
            Check(mr == MergeResult.Applied && added == 3 && day.LastTs == 220 && day.State == "live", "first merge");
            // Next response overlaps (service ignored `after`) and adds two rows.
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1,
                new[] { Row(160, 99), Row(220, 99), Row(280, 13), Row(340, 14) })), 220, out added);
            Check(added == 2 && day.Ts.Count == 5 && day.LastTs == 340, "incremental merge appends only ts > last");
            Eq(day.Vals[1][Col.Spot], 11, "earlier rows are never altered");
            Check(day.Samples.Count == 5 && day.Samples.All(double.IsNaN), "one basis sample slot per row");
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "ready", true, 1, new string[0])), 340, out added);
            Check(added == 0 && day.Final && day.State == "ready" && day.Ts.Count == 5, "empty final response keeps rows");
        }

        private static void EpochTests()
        {
            var day = new DayRows("2026-10-02");
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1, new[] { Row(100, 10), Row(160, 11) })), 0, out int added);
            day.Samples[0] = 30; day.Samples[1] = 31;
            // Same epoch: append only.
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1, new[] { Row(220, 12) })), 160, out added);
            Check(added == 1 && day.Ts.Count == 3 && day.Samples[0] == 30, "same epoch keeps rows and samples");
            // New epoch on an incremental response: everything is discarded and the caller must refetch with after=0.
            MergeResult mr = day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", true, 2, new[] { Row(280, 13) })), 220, out added);
            Check(mr == MergeResult.EpochReset && added == 0, "partial response of a new epoch is not applied");
            Check(day.Ts.Count == 0 && day.Samples.Count == 0 && day.LastTs == 0, "rows and basis samples discarded");
            Check(day.Epoch == 2 && !day.Final, "new epoch stored; not final until refetched");
            // The refetch (after=0) is applied normally.
            mr = day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 2, new[] { Row(100, 20), Row(160, 21) })), 0, out added);
            Check(mr == MergeResult.Applied && added == 2 && day.Vals[0][Col.Spot] == 20, "full refetch applied");
            // New epoch arriving on a full (after=0) response replaces the rows directly.
            var day2 = new DayRows("2026-10-02");
            day2.Merge(LevelsParser.Parse(Doc("2026-10-02", "building", false, 5, new string[0])), 0, out added);
            mr = day2.Merge(LevelsParser.Parse(Doc("2026-10-02", "ready", true, 6, new[] { Row(100, 1) })), 0, out added);
            Check(mr == MergeResult.EpochReset && added == 1 && day2.Final && day2.Epoch == 6, "new epoch on full response is applied");
        }

        private static void RowLookupTests()
        {
            long[] ts = { 1000, 1060, 1120 };
            // 1-minute bar [1000, 1060): the row exactly at the bar end is the one in effect.
            Check(RowLookup.FindRow(ts, 3, 1000, 1060) == 1, "row exactly at bar end is used");
            Check(RowLookup.FindRow(ts, 3, 1000, 1059) == 0, "row one second after bar end is not used (no look-ahead)");
            // Bars after the last row.
            Check(RowLookup.FindRow(ts, 3, 1179, 1239) == 2, "row 59 s before bar start is used");
            Check(RowLookup.FindRow(ts, 3, 1180, 1240) == -1, "row 60 s before bar start is not used");
            Check(RowLookup.FindRow(ts, 3, 1181, 1241) == -1, "row 61 s before bar start is not used");
            // Before the first row.
            Check(RowLookup.FindRow(ts, 3, 900, 960) == -1, "bar ending before the first row has no row");
            Check(RowLookup.FindRow(ts, 3, 940, 1000) == 0, "first row at bar end");
            Check(RowLookup.FindRow(ts, 0, 0, 5000) == -1, "empty day");
            // 5-minute bar covering all rows uses the last one at or before its end.
            Check(RowLookup.FindRow(ts, 3, 900, 1200) == 2, "wide bar uses the last row before its end");

            var d1 = new DaySnapshot("d1", 1, new long[] { 1000, 1060 }, new[] { new double[Col.Count], new double[Col.Count] }, new double[2]);
            var d2 = new DaySnapshot("d2", 2, new long[] { 90000 }, new[] { new double[Col.Count] }, new double[1]);
            var store = new StoreSnapshot(new[] { d1, d2 });
            Check(store.Find(1000, 1060, out DaySnapshot day, out int row) && ReferenceEquals(day, d1) && row == 1, "store: day 1");
            Check(store.Find(89940, 90000, out day, out row) && ReferenceEquals(day, d2) && row == 0, "store: day 2");
            Check(!store.Find(50000, 50060, out day, out row), "store: gap between days draws nothing");
            Check(!StoreSnapshot.Empty.Find(0, 10, out day, out row), "store: empty");
        }

        private static void BasisTests()
        {
            double nan = double.NaN;
            double[] samples = { nan, 30, nan, 34, 10, 32, nan, 100 };
            double[] median = BasisCalc.RunningMedian(samples);
            double[] expected = { nan, 30, 30, 32, 30, 31, 31, 32 };
            for (int i = 0; i < expected.Length; i++) Eq(median[i], expected[i], "running median[" + i + "]");
            // Causality: the value at row i only depends on samples[0..i].
            for (int n = 1; n <= samples.Length; n++)
            {
                double[] prefix = BasisCalc.RunningMedian(samples.Take(n).ToArray());
                Eq(prefix[n - 1], expected[n - 1], "prefix of " + n + " rows gives the same value");
            }
            var extended = samples.Concat(new double[] { -500, 900 }).ToArray();
            double[] again = BasisCalc.RunningMedian(extended);
            Check(Enumerable.Range(0, samples.Length).All(i => again[i].Equals(median[i])), "later samples never change earlier rows");
            Check(BasisCalc.RunningMedian(new[] { nan, nan }).All(double.IsNaN), "no sample yet → nothing to draw");

            // The page's rule: median of the samples among the last 5 rows (pandas rolling(5, min_periods=1)).
            double[] trailing = BasisCalc.TrailingMedian(samples);
            double[] expectedTrailing = { nan, 30, 30, 32, 30, 31, 32, 33 };
            for (int i = 0; i < expectedTrailing.Length; i++) Eq(trailing[i], expectedTrailing[i], "trailing-5 median[" + i + "]");
            for (int n = 1; n <= samples.Length; n++)
                Eq(BasisCalc.TrailingMedian(samples.Take(n).ToArray())[n - 1], expectedTrailing[n - 1], "trailing-5 is causal at row " + n);
            double[] sparse = BasisCalc.TrailingMedian(new[] { 5, nan, nan, nan, nan, nan, nan, 7 });
            Eq(string.Join(",", sparse), "5,5,5,5,5,5,5,7", "window without any sample carries the last value");
            Check(BasisCalc.Compute(BasisMode.Trailing5, samples, 0).SequenceEqual(trailing), "Trailing5 is what Compute uses");
            Eq(BasisCalc.Compute(BasisMode.RunningMedian, samples, 0)[7], 32, "day running median still available");

            double[] perRow = BasisCalc.PerRow(samples);
            Eq(perRow[0], nan, "per-row: nothing before the first sample");
            Eq(perRow[2], 30, "per-row: carries the previous sample");
            Eq(perRow[4], 10, "per-row: own sample");
            Check(BasisCalc.Compute(BasisMode.Manual, samples, 12.5).All(v => v == 12.5), "manual basis ignores samples");
        }

        private static void ProfileTests()
        {
            string json = "{\"version\":1,\"day\":\"2026-10-02\",\"state\":\"live\",\"message\":\"\",\"final\":false,\"epoch\":1,"
                + "\"columns\":[\"ts\",\"spot\",\"c1\",\"m_c1\",\"zero_gamma\",\"m_zero_gamma\",\"m_long_gamma\",\"m_short_gamma\",\"m_p1\"],"
                + "\"rows\":[[100,7735.5,7750,812.5,7741.2,0,null,3.25,17]],"
                + "\"profile\":{\"ts\":100,\"bars\":[[7700,-120.5],[7705,0],[7750,812.5],[\"bad\",1],[7760]]}}";
            LevelsResponse r = LevelsParser.Parse(json);
            Eq(r.Rows[0][Col.MC1], 812.5, "m_c1 read by name");
            Eq(r.Rows[0][Col.MZeroGamma], 0, "m_zero_gamma = 0 kept as 0");
            Eq(r.Rows[0][Col.MLongGamma], double.NaN, "null magnitude → NaN");
            Eq(r.Rows[0][Col.MShortGamma], 3.25, "m_short_gamma");
            Eq(r.Rows[0][Col.MP1], 17, "m_p1");
            Check(r.Profile != null && r.Profile.Ts == 100 && r.Profile.Strike.Length == 3, "profile bars parsed, malformed entries skipped");
            Eq(r.Profile.Strike[0], 7700, "profile strike");
            Eq(r.Profile.Value[0], -120.5, "profile value keeps its sign (put side)");
            Eq(r.Profile.MaxAbs, 812.5, "profile peak");
            Check(LevelsParser.Parse(Doc("2026-10-02", "waiting", false, 1, new string[0])).Profile == null, "no profile member → null");
            // A profile on a response without rows is still read.
            Check(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1, new string[0], "", "{\"ts\":160,\"bars\":[[7700,1]]}")).Profile.Ts == 160,
                "profile on an incremental response without rows");

            var day = new DayRows("2026-10-02");
            day.Merge(r, 0, out int added);
            Check(day.ProfileChanged && ReferenceEquals(day.Profile, r.Profile), "profile stored with the day");
            day.Merge(LevelsParser.Parse(json), 100, out added);
            Check(!day.ProfileChanged && ReferenceEquals(day.Profile, r.Profile), "identical profile is not a change");
            LevelsResponse next = LevelsParser.Parse(Doc("2026-10-02", "live", false, 1, new string[0], "", "{\"ts\":160,\"bars\":[[7700,-5],[7750,9]]}"));
            day.Merge(next, 100, out added);
            Check(day.ProfileChanged && day.Profile.Ts == 160 && day.Profile.MaxAbs == 9, "incremental response replaces the stored profile");
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 1, new string[0])), 100, out added);
            Check(day.Profile.Ts == 160, "a response without profile keeps the stored one");
            day.Merge(LevelsParser.Parse(Doc("2026-10-02", "live", false, 2, new string[0])), 100, out added);
            Check(day.Profile == null, "epoch change discards the profile too");
        }

        private static void HeatTests()
        {
            // thick = 0.65·min(0.022·PH, max(0.01·PH, 0.55·0.015·PH + 0.3·strikePx))
            Eq(Heat.Thickness(600, 20), 0.65 * 10.95, "thickness: middle branch");
            Eq(Heat.Thickness(600, 0), 0.65 * 6, "thickness: floor 0.01·PH");
            Eq(Heat.Thickness(600, 500), 0.65 * 13.2, "thickness: cap 0.022·PH");
            Eq(Heat.SpriteWidth(7, 20), 1.6 * 20 * 1.35, "sprite width follows the bar width when bars are wide");
            Eq(Heat.SpriteWidth(7, 2), 1.6 * 7 * 1.35, "sprite width follows the thickness when bars are narrow");
            Eq(Heat.SpriteHeight(7), 7 * 1.35, "sprite height");
            Eq(Heat.TrailHeight(18, 1), 2, "width 1 keeps large-chart heat trails at two pixels");
            Eq(Heat.TrailHeight(18, 2), 3, "each level's configured width also controls the heat trail");
            Eq(Heat.TrailHeight(1.5, 1), 1.5, "an already thin trace is never widened");
            Eq(Heat.Intensity(100, 100), 1, "peak magnitude → a = 1");
            Eq(Heat.Intensity(400, 100), 1, "clamped to 1");
            Eq(Heat.Intensity(0, 100), Math.Pow(0.058, 0.62), "floor 0.058·peak");
            Eq(Heat.Intensity(double.NaN, 100), Math.Pow(0.058, 0.62), "null magnitude uses the floor");
            Eq(Heat.Intensity(25, 100), Math.Pow(0.25, 0.62), "a = r^0.62");
            Check(Heat.Intensity(0, 100) > 0.17 && Heat.Intensity(0, 100) < 0.172, "floor intensity ≈ 0.171");
            Eq(Heat.Intensity(5, 0), 0.5, "no magnitudes at all → uniform medium brightness");
            Check(Heat.Bucket(0) == 0 && Heat.Bucket(1) == Heat.MaxBucket && Heat.Bucket(0.5) == 6, "buckets");
            var cuts = new[] { Fri0930 + 60, Fri0930 + 120, Fri0930 + 240, Fri0930 + 300, Fri0930 + 360 };
            var heat = new DaySnapshot("2026-10-02", 20261002, cuts, new[]
            {
                new[] { 7800.0, 7798.0 }, new[] { 7800.0, 7802.0 },
                new[] { 7800.0, 7804.0 }, new[] { 7800.0, double.NaN }, new[] { 7800.0, 7806.0 }
            }, new double[cuts.Length]);
            Check(Heat.CanJoinZeroGamma(heat, 0, heat, 1), "different 0Γ prices at adjacent minute cuts can be joined");
            Check(!Heat.CanJoinZeroGamma(heat, 1, heat, 2), "absent minute breaks the heat trail");
            Check(!Heat.CanJoinZeroGamma(heat, 2, heat, 4), "missing 0Γ breaks a trail even across a larger candle");
            var nextSession = new DaySnapshot("2026-10-02", 20261002, cuts, heat.Vals, heat.Basis, overnight: true);
            Check(!Heat.CanJoinZeroGamma(heat, 0, nextSession, 1), "regular and overnight sessions keep independent paths");
            Check(Heat.LightenRgb(0xF37021, 0) == 0xF37021, "a = 0 keeps the level colour");
            Check(Heat.LightenRgb(0xF37021, 1) == 0xF47E33, "a = 1 lightens by (255−c)·[0.12, 0.10, 0.08]");
            Eq(Heat.SpriteAlpha(0), 0.42, "sprite centre alpha");
            Eq(Heat.SpriteAlpha(0.375), 0.25, "sprite gradient is interpolated between stops");
            Eq(Heat.SpriteAlpha(1.2), 0, "outside the sprite");

            var alphas = new double[Heat.Layers];
            foreach (double density in new[] { 1.08, 3.0, 8.0 })
                foreach (double a in new[] { 0.0, 0.5, 1.0 })
                {
                    Heat.LayerAlphas(a, density, alphas);
                    double through = 1; bool ok = true, rising = true; double before = 0;
                    for (int l = 0; l < Heat.Layers; l++)
                    {
                        ok &= alphas[l] >= 0 && alphas[l] < 1;
                        through *= 1 - alphas[l];
                        double composite = 1 - through;
                        rising &= composite >= before - 1e-12;
                        before = composite;
                    }
                    Check(ok && rising, "stacked layers are valid and brighten towards the core (density " + density + ", a " + a + ")");
                    double core = Math.Min(0.98, Heat.BandAlpha(a, 0.11, density));
                    Check(Math.Abs(before - core) < 1e-9, "core composite equals the sprite accumulation");
                }
            Heat.LayerAlphas(1, 1.08, alphas);
            double bright = 1 - (1 - alphas[0]) * (1 - alphas[1]) * (1 - alphas[2]) * (1 - alphas[3]);
            Heat.LayerAlphas(0, 1.08, alphas);
            double dim = 1 - (1 - alphas[0]) * (1 - alphas[1]) * (1 - alphas[2]) * (1 - alphas[3]);
            Check(bright > dim * 1.8 && dim > 0.1, "brightness follows the magnitude (" + dim.ToString("0.00") + " → " + bright.ToString("0.00") + ")");
        }

        private static double[] TagRow()
        {
            var row = new double[Col.Count];
            for (int i = 0; i < row.Length; i++) row[i] = double.NaN;
            row[Col.Spot] = 7735.96; row[Col.Em] = 47.2;
            row[Col.ZeroGamma] = 7741.2; row[Col.LongGamma] = 7750; row[Col.ShortGamma] = 7700;
            row[Col.C1] = 7750; row[Col.C1 + 1] = 7760; row[Col.C1 + 2] = 7741.55; row[Col.C1 + 3] = 7790;
            row[Col.P1] = 7700; row[Col.P1 + 1] = 7690;
            row[Col.Ab1] = 7750.2; row[Col.Ab1 + 1] = 7750.25; row[Col.Ab1 + 2] = 7760.1;
            row[Col.Coi] = 7800; row[Col.Poi] = 7650;
            return row;
        }

        private static void TagTests()
        {
            double[] row = TagRow();
            const double basis = 35.13;
            var options = new TagOptions();
            List<TagIn> tags = Tags.Build(row, basis, 7760.2 + basis, options);
            Eq(string.Join(",", tags.Select(t => t.Text)), "0Γ·HVL,+Γ,−Γ,C1,P1,Ab1,Ab2,Ab3,C2,C3,P2,SPOT",
                "page order; null P3 skipped; ranks beyond 3 and COI/POI off by default");
            Check(tags.Where(t => t.Fill).Select(t => t.Text).SequenceEqual(new[] { "0Γ·HVL", "+Γ", "−Γ", "SPOT" }), "filled: main three and SPOT");
            Check(tags[0].Rgb == 0xF37021 && tags[1].Rgb == 0x22D3EE && tags[2].Rgb == 0xE879F9 && tags[3].Rgb == 0x22C55E
                && tags[4].Rgb == 0xEF4444, "page colours of the five levels");
            Check(tags.First(t => t.Text == "Ab1").Rgb == 0xC084FC && tags.First(t => t.Text == "C2").Rgb == 0x86EFAC
                && tags.First(t => t.Text == "P2").Rgb == 0xFCA5A5 && tags.Last().Rgb == 0xFFFFFF, "Ab / C2 / P2 / SPOT colours");
            Eq(tags[0].P, 7741.2 + basis, "tag price = SPX level + basis");

            List<Tag> merged = Tags.Merge(tags, true);
            Tag plus = merged.First(m => m.Names[0] == "+Γ");
            Eq(plus.Label, "+Γ·C1·Ab1", "same price merges; Ab1 0.2 away joins; the fourth name (Ab2) is dropped");
            Check(plus.Fill && plus.Rgb == 0x22D3EE, "merged tag keeps the filled member's colour");
            Check(!merged.Any(m => m.Names.Contains("Ab2")), "a dropped name does not start a new tag");
            Eq(plus.PriceText, "7785.13", "price with 2 decimals, no grouping");
            Eq(merged.First(m => m.Names[0] == "−Γ").Label, "−Γ·P1", "−Γ and P1 on one price");
            Tag adopted = merged.First(m => m.Names[0] == "Ab3");
            Eq(adopted.Label, "Ab3·C2·SPOT", "Ab3, C2 and SPOT within 0.3");
            Check(adopted.Fill && adopted.Rgb == 0xFFFFFF, "a filled member (SPOT) makes the merged tag filled with its colour");
            Eq(adopted.P, 7760.1 + basis, "merged tag stays at the first member's price");
            Check(merged.First(m => m.Names[0] == "0Γ·HVL").Names.Count == 1 && merged.Any(m => m.Label == "C3"),
                "0.35 apart → separate tags");
            Check(merged.Count == 6, "0Γ·HVL, +Γ…, −Γ…, Ab3…, C3, P2");

            List<Tag> fillOnly = Tags.Merge(tags, false);
            Eq(string.Join(",", fillOnly.Select(m => m.Label)), "0Γ·HVL,+Γ,−Γ,SPOT", "labels off keeps only the filled tags");

            options.Ranks = 4; options.Oi = true;
            List<TagIn> more = Tags.Build(row, basis, double.NaN, options);
            Check(more.Any(t => t.Text == "C4") && more.Any(t => t.Text == "COI") && more.Any(t => t.Text == "POI"), "ranks raised / COI·POI on");
            Check(!more.Any(t => t.Text == "SPOT"), "no chart price → no SPOT tag");
            options.Walls = false; options.Ab = false; options.Oi = false; options.ShowKind[Kinds.C1] = false;
            Eq(string.Join(",", Tags.Build(row, basis, 1, options).Select(t => t.Text)), "0Γ·HVL,+Γ,−Γ,P1,SPOT", "groups and a trail switched off");
            options.Labels = false;
            Eq(string.Join(",", Tags.Build(row, basis, 1, new TagOptions { Labels = false }).Select(t => t.Text)),
                "0Γ·HVL,+Γ,−Γ,C1,P1,SPOT", "labels off: no secondary groups are built");
            Check(Tags.Build(row, double.NaN, 1, new TagOptions()).Count == 0, "no basis → no tags");
        }

        private static List<Tag> TagsAt(params double[] ys)
        {
            return ys.Select((y, i) => new Tag { P = i, Y = y }).ToList();
        }

        private static void SpreadTests()
        {
            List<Tag> tags = TagsAt(300, 100, 108, 105);
            Tags.Spread(tags, 400);
            Eq(string.Join(",", tags.Select(t => t.Y)), "100,115,130,300", "pushed down to keep 15 px between centres; sorted by position");
            Check(tags[1].P == 3 && tags[2].P == 2, "order follows the true positions");

            tags = TagsAt(380, 385, 390);
            Tags.Spread(tags, 400);
            Eq(string.Join(",", tags.Select(t => t.Y)), "361,376,391", "second pass pulls the stack back above the bottom limit");

            tags = TagsAt(50, 200);
            Tags.Spread(tags, 400);
            Eq(string.Join(",", tags.Select(t => t.Y)), "50,200", "no overlap → untouched");

            tags = TagsAt(396);
            Tags.Spread(tags, 400);
            Eq(tags[0].Y, 391, "a single tag never leaves the plot (limit − half height)");
            Tags.Spread(new List<Tag>(), 400);
        }

        private static void NyTimeTests()
        {
            Check(NyTime.DayKey(1790947860, out int sec, out bool weekday) == 20261002 && sec == 9 * 3600 + 31 * 60 && weekday,
                "contract example ts 1790947860 = 2026-10-02 09:31 ET (EDT)");
            // 2026-12-01 14:31 UTC = 09:31 EST.
            long dec = new DateTimeOffset(2026, 12, 1, 14, 31, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            Check(NyTime.DayKey(dec, out sec, out weekday) == 20261201 && sec == 9 * 3600 + 31 * 60, "winter time (EST) handled");
            // 03:00 UTC is the previous evening in New York.
            long late = new DateTimeOffset(2026, 10, 3, 3, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            Check(NyTime.DayKey(late, out sec, out weekday) == 20261002 && weekday, "UTC date ≠ New York date");
            long sat = new DateTimeOffset(2026, 10, 3, 15, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            NyTime.DayKey(sat, out sec, out weekday);
            Check(!weekday, "Saturday is not a weekday");
            Eq(NyTime.DayString(20261002), "2026-10-02", "day string");
            Eq(NyTime.FormatHm(1790947860), "09:31", "HH:mm ET");
        }

        /// <summary>1-minute bars from 09:25 to `untilMin` minutes after the open; close = 7770 + 0.25·k.</summary>
        private static int AddSession(BarSeries bars, int firstIndex, long open, int untilMin)
        {
            int index = firstIndex;
            for (int m = -5; m < untilMin; m++)
            {
                long start = open + m * 60;
                bars.Set(index++, start, start + 58, CloseAt(open, start + 60));
            }
            return index;
        }

        /// <summary>Close of the 1-minute bar that ends at `cut`.</summary>
        private static double CloseAt(long open, long cut) { return 7770 + 0.25 * ((cut - open) / 60); }

        private static void BarTests()
        {
            var bars = new BarSeries();
            int next = AddSession(bars, 0, Fri0930, 395); // 09:25 … 16:04
            bars.Set(next++, Fri0930 + 86400 + 1800, Fri0930 + 86400 + 1850, 7800); // Saturday 10:00 ET
            bars.Set(next++, Mon0930 - 3 * 3600, Mon0930 - 3 * 3600 + 50, 7801);    // Monday 06:30 ET (overnight)
            int[] days = bars.SessionDays();
            Check(days.Length == 1 && days[0] == 20261002, "Saturday and overnight bars request no day");
            int v = bars.Version;
            next = AddSession(bars, next, Mon0930, 10);
            days = bars.SessionDays();
            Check(days.Length == 2 && days[1] == 20261005, "more loaded history → more days");
            Check(bars.Version != v, "version changes with new bars");
            v = bars.Version;
            bars.Set(next - 1, Mon0930 + 9 * 60, Mon0930 + 9 * 60 + 59, 7811); // tick of the forming bar
            Check(bars.Version == v, "ticks of the forming bar do not change the version");

            long cut = Fri0930 + 60; // 09:31:00
            Check(bars.TryClosedBarPrice(cut, out double price) && price == CloseAt(Fri0930, cut), "closed bar ending at the cut");
            // First bar after the overnight gap (Monday 09:25): the previous bar is hours old → no sample.
            Check(!bars.TryClosedBarPrice(Mon0930 - 5 * 60, out price), "stale bar before a gap is not a price for the cut");
            // Cut far from any bar.
            Check(!bars.TryClosedBarPrice(Fri0930 + 86400 * 2, out price), "no bar near the cut");
            // Last bar: its last update lies within 60 s after the cut.
            Check(!bars.TryClosedBarPrice(Mon0930 + 10 * 60, out price), "no closed bar yet for the newest cut");
            Check(bars.TryLastBarPrice(Mon0930 + 9 * 60 + 30, out price) && price == 7811, "last bar priced by its last update");
            Check(!bars.TryLastBarPrice(Mon0930 + 10 * 60, out price), "last bar updated before the cut is not used");

            var start = new long[4]; var end = new long[4];
            int n = bars.CopyRange(next - 2, next + 5, start, end);
            Check(n == 2 && end[0] == start[1] && end[1] == Mon0930 + 9 * 60 + 59, "bar end = next start; last bar = last update");

            bars.Reset();
            Check(bars.Count == 0 && bars.SessionDays().Length == 0, "reset clears bars and days");

            // 30-minute bar starting 09:00 overlaps the session.
            var wide = new BarSeries();
            wide.Set(0, Fri0930 - 1800, Fri0930 - 10, 1);
            wide.Set(1, Fri0930 + 86400 * 3 - 1800, Fri0930 + 86400 * 3 - 10, 1);
            wide.Set(2, Fri0930 + 86400 * 3, Fri0930 + 86400 * 3 + 10, 1);
            Check(wide.SessionDays().Length == 1 && wide.SessionDays()[0] == 20261005, "09:00 bar only counts with session coverage");
        }

        private static void RingTests()
        {
            var ring = new PriceRing(8);
            Check(!ring.TryPriceAt(1000, out double price), "empty ring");
            ring.Add(990, 5.0); ring.Add(998, 5.5); ring.Add(998, 5.75); ring.Add(1003, 6.0);
            Check(ring.TryPriceAt(1000, out price) && price == 5.75, "latest price at or before the cut (same-second update kept)");
            Check(ring.TryPriceAt(1100, out price) == false, "nothing within 60 s");
            Check(ring.TryPriceAt(940, out price) && price == 5.0, "first price within 60 s after the cut");
            for (int i = 0; i < 20; i++) ring.Add(2000 + i, 7 + i);
            Check(ring.TryPriceAt(2019, out price) && price == 26, "wraps around");
            Check(!ring.TryPriceAt(1000, out price), "old entries overwritten");
        }

        private sealed class FakeService
        {
            public readonly List<string> Calls = new List<string>();
            public readonly Dictionary<string, Func<long, string>> Days = new Dictionary<string, Func<long, string>>();
            public bool Down;

            public string Get(string day, long after)
            {
                Calls.Add(day + "@" + after.ToString(CultureInfo.InvariantCulture));
                if (Down) throw new System.Net.Http.HttpRequestException("connection refused");
                return Days[day](after);
            }
        }

        /// <summary>Rows for cuts open+60·[fromMin..toMin] with ts > after; spot chosen so the basis sample is 30 + (minute % 5).</summary>
        private static IEnumerable<string> SessionRows(long open, int fromMin, int toMin, long after, double shift = 0)
        {
            for (int m = fromMin; m <= toMin; m++)
            {
                long ts = open + m * 60;
                if (ts <= after) continue;
                double spot = CloseAt(open, ts) - (30 + m % 5);
                yield return Row(ts, spot + shift, spot - 10 + shift, spot + 20 + shift, m % 7 == 0 ? double.NaN : spot - 20 + shift);
            }
        }

        private static void EngineTests()
        {
            var bars = new BarSeries();
            int next = AddSession(bars, 0, Fri0930, 395);
            next = AddSession(bars, next, Mon0930, 12); // Monday loaded up to the 09:41 bar
            var service = new FakeService();
            int liveUntil = 10;
            service.Days["2026-10-02"] = after => Doc("2026-10-02", "ready", true, 1, SessionRows(Fri0930, 1, 389, after));
            service.Days["2026-10-05"] = after => Doc("2026-10-05", "live", false, 1, SessionRows(Mon0930, 1, liveUntil, after), "",
                "{\"ts\":" + (Mon0930 + liveUntil * 60) + ",\"bars\":[[7700,-40],[7750,90]]}");
            var engine = new LevelsEngine(bars, new PriceRing(), service.Get);
            DateTime t = new DateTime(2026, 10, 5, 13, 41, 0, DateTimeKind.Utc);

            Check(engine.Step(t), "first step changes the snapshot");
            Eq(string.Join(" ", service.Calls), "2026-10-05@0 2026-10-02@0", "one request per chart day, newest first, after=0");
            StoreSnapshot snap = engine.Snapshot;
            Check(snap.Days.Length == 2 && snap.Days[0].Ts.Length == 389 && snap.Days[1].Ts.Length == 10, "rows of both days");
            Eq(engine.Status, "实时 09:40 ET · 历史 1 天", "live status");
            Check(snap.Days[1].State == "live" && snap.Days[0].State == "ready", "day state travels with the snapshot");
            Check(snap.Days[1].Profile != null && snap.Days[1].Profile.Ts == Mon0930 + 600 && snap.Days[0].Profile == null,
                "profile of the newest row travels with the live day");

            // Bar [09:31, 09:32) of Friday uses the 09:32 row (row exactly at its end), mapped with the running median basis.
            Check(snap.Find(Fri0930 + 60, Fri0930 + 120, out DaySnapshot day, out int row) && row == 1, "bar → row in effect");
            double[] samples = Enumerable.Range(1, 389).Select(m => 30.0 + m % 5).ToArray();
            double[] median = BasisCalc.TrailingMedian(samples); // default basis mode = the page's rule
            Eq(day.Basis[0], 31, "first row uses the only sample so far");
            Eq(day.Basis[row], median[1], "trailing-5 median basis (default)");
            Eq(day.Basis[388], median[388], "trailing-5 median basis at the close");
            Eq(median[388], 32, "…which is the median of the last five samples only");
            engine.SetBasis(BasisMode.RunningMedian, 0);
            engine.Step(t.AddSeconds(0.1));
            Eq(engine.Snapshot.Days[0].Basis[388], BasisCalc.RunningMedian(samples)[388], "day running median mode");
            engine.SetBasis(BasisMode.Trailing5, 0);
            engine.Step(t.AddSeconds(0.2));
            snap = engine.Snapshot;
            snap.Find(Fri0930 + 60, Fri0930 + 120, out day, out row);
            Eq(day.Mapped(row, Col.C1), day.Vals[row][Col.C1] + median[1], "mapped level = SPX level + basis");
            Check(double.IsNaN(day.Mapped(6, Col.P1)), "null level stays undrawable");
            Check(!snap.Find(Fri0930 + 390 * 60, Fri0930 + 391 * 60, out day, out row), "nothing after the session");
            Check(!snap.Find(Fri0930 - 300, Fri0930 - 240, out day, out row), "nothing before the first cut");

            // Polling cadence: live every 2 s, final never again.
            service.Calls.Clear();
            Check(!engine.Step(t.AddSeconds(1)), "no change, no request before the live interval");
            Check(service.Calls.Count == 0, "no request within 2 s");
            liveUntil = 11;
            DaySnapshot fridayBefore = engine.Snapshot.Days[0];
            DaySnapshot mondayBefore = engine.Snapshot.Days[1];
            Check(engine.Step(t.AddSeconds(2.1)), "new live row changes the snapshot");
            Eq(string.Join(" ", service.Calls), "2026-10-05@" + (Mon0930 + 600), "incremental fetch with after = last ts; final day not polled");
            snap = engine.Snapshot;
            Check(snap.Days[1].Ts.Length == 11, "row appended");
            Check(snap.Days[1].Profile.Ts == Mon0930 + 660, "profile replaced by the incremental response");
            Check(ReferenceEquals(snap.Days[0], fridayBefore), "untouched day keeps its snapshot");
            Check(Enumerable.Range(0, 10).All(i => snap.Days[1].Basis[i].Equals(mondayBefore.Basis[i])
                && ReferenceEquals(snap.Days[1].Vals[i], mondayBefore.Vals[i])), "a new row never alters earlier rows (no repaint)");
            Eq(engine.Status, "实时 09:41 ET · 历史 1 天", "status follows the newest row");
            for (int i = 0; i < 20; i++) engine.Step(t.AddSeconds(4.5 + i * 2.1));
            Check(service.Calls.All(c => c.StartsWith("2026-10-05@")), "final day is never re-polled");

            // Basis modes.
            engine.SetBasis(BasisMode.Manual, 12.5);
            Check(engine.Step(t.AddSeconds(100)), "basis mode change rebuilds");
            Check(engine.Snapshot.Days[0].Basis.All(b => b == 12.5), "manual basis");
            engine.SetBasis(BasisMode.PerRow, 0);
            engine.Step(t.AddSeconds(101));
            Eq(engine.Snapshot.Days[0].Basis[3], 30 + 4 % 5, "per-row basis");

            // Chart reloads with only Monday: Friday is dropped.
            bars.Reset();
            AddSession(bars, 0, Mon0930, 12);
            engine.SetBasis(BasisMode.RunningMedian, 0);
            engine.Step(t.AddSeconds(200));
            Check(engine.Snapshot.Days.Length == 1 && engine.Snapshot.Days[0].Day == "2026-10-05", "days follow the loaded bars");
            Eq(engine.Snapshot.Days[0].Basis[0], 31, "samples recomputed after a chart recalculation");
        }

        private static void EngineEpochTests()
        {
            var bars = new BarSeries();
            AddSession(bars, 0, Mon0930, 12);
            var service = new FakeService();
            long epoch = 1; double shift = 0; int until = 5; string state = "waiting";
            service.Days["2026-10-05"] = after => Doc("2026-10-05", state, false, epoch,
                state == "waiting" ? new string[0] : SessionRows(Mon0930, 1, until, after, shift));
            var engine = new LevelsEngine(bars, new PriceRing(), service.Get);
            DateTime t = new DateTime(2026, 10, 5, 13, 29, 0, DateTimeKind.Utc);

            engine.Step(t);
            Eq(engine.Status, "等待开盘 2026-10-05", "waiting state");
            Check(engine.Snapshot.Days.Length == 0, "waiting day has nothing to draw");
            service.Calls.Clear();
            engine.Step(t.AddSeconds(4));
            Check(service.Calls.Count == 0, "waiting is polled every 5 s, not sooner");
            state = "live";
            engine.Step(t.AddSeconds(5.1));
            Check(service.Calls.Count == 1 && engine.Snapshot.Days[0].Ts.Length == 5, "rows arrive after the first cut");
            double c1Before = engine.Snapshot.Days[0].Vals[0][Col.C1];
            Eq(engine.Snapshot.Days[0].Basis[0], 31, "basis before the epoch change");

            // The service recomputed the day: new epoch, all rows shifted by 3 points.
            epoch = 2; shift = 3; until = 6;
            service.Calls.Clear();
            engine.Step(t.AddSeconds(8));
            Eq(string.Join(" ", service.Calls), "2026-10-05@" + (Mon0930 + 300), "incremental request sees the new epoch");
            Check(engine.Snapshot.Days.Length == 0, "old rows are discarded immediately");
            engine.Step(t.AddSeconds(8.6));
            Eq(service.Calls.Last(), "2026-10-05@0", "the day is refetched with after=0 on the next pass");
            DaySnapshot day = engine.Snapshot.Days[0];
            Check(day.Ts.Length == 6, "all rows of the new epoch");
            Eq(day.Vals[0][Col.C1], c1Before + 3, "earlier rows replaced by the recomputed ones");
            Eq(day.Basis[0], 31 - 3, "basis samples recomputed for the new epoch");
            service.Calls.Clear();
            until = 7;
            engine.Step(t.AddSeconds(11));
            Eq(string.Join(" ", service.Calls), "2026-10-05@" + (Mon0930 + 360), "append-only again within the new epoch");
            Check(engine.Snapshot.Days[0].Ts.Length == 7, "appended in the new epoch");
        }

        private static void EngineLiveTests()
        {
            // 5-minute chart: the 09:36 cut has no closed bar; it is priced from the live ring.
            var bars = new BarSeries();
            bars.Set(0, Mon0930, Mon0930 + 299, 7780);
            bars.Set(1, Mon0930 + 300, Mon0930 + 300 + 75, 7791);
            var ring = new PriceRing();
            ring.Add(Mon0930 + 350, 7788.5);
            ring.Add(Mon0930 + 358, 7789.0);
            ring.Add(Mon0930 + 363, 7791.0);
            var service = new FakeService();
            string state = "live"; string message = "";
            service.Days["2026-10-05"] = after => Doc("2026-10-05", state, false, 1,
                state == "live" && after < Mon0930 + 360 ? new[] { Row(Mon0930 + 360, 7750, 7745, 7760, 7740) } : new string[0], message);
            var engine = new LevelsEngine(bars, ring, service.Get);
            DateTime t = new DateTime(2026, 10, 5, 13, 36, 4, DateTimeKind.Utc);
            engine.Step(t);
            DaySnapshot day = engine.Snapshot.Days[0];
            Eq(day.Basis[0], 7789.0 - 7750, "basis from the last tick at or before the cut");
            Check(engine.Snapshot.Find(Mon0930 + 300, Mon0930 + 375, out DaySnapshot found, out int row) && row == 0, "forming bar uses the new row");
            Check(!engine.Snapshot.Find(Mon0930 + 300, Mon0930 + 359, out found, out row), "…but not before the cut");

            // Service goes away: status, 5 s retry, drawing data kept.
            service.Down = true;
            service.Calls.Clear();
            Check(engine.Step(t.AddSeconds(2.1)), "status change is reported");
            Eq(engine.Status, "关键位引擎未连接", "unreachable status");
            Check(engine.Snapshot.Days.Length == 1, "rows already received stay drawable");
            engine.Step(t.AddSeconds(4));
            Check(service.Calls.Count == 1, "no retry before 5 s");
            service.Down = false;
            engine.Step(t.AddSeconds(7.2));
            Check(service.Calls.Count == 2, "retry after 5 s");
            Eq(engine.Status, "实时 09:36 ET", "status recovers");

            // Engine-side states.
            state = "error"; message = "boom";
            engine.Step(t.AddSeconds(10));
            Eq(engine.Status, "错误 2026-10-05 · boom", "error message shown");
            state = "building"; message = "";
            engine.Step(t.AddSeconds(16));
            Eq(engine.Status, "计算中 2026-10-05…", "building status");
            service.Days["2026-10-05"] = after => "not json";
            engine.Step(t.AddSeconds(22));
            Check(engine.Status.StartsWith("错误 2026-10-05"), "malformed response is an error, not a crash");

            var none = new LevelsEngine(new BarSeries(), new PriceRing(), service.Get);
            none.Step(t);
            Eq(none.Status, "等待图表加载常规时段K线", "no session bars → no requests");
        }

        private static void HttpTests()
        {
            HttpListener listener = null;
            int port = 0;
            var random = new Random(47615);
            for (int attempt = 0; attempt < 20 && listener == null; attempt++)
            {
                port = 40000 + random.Next(20000);
                var candidate = new HttpListener();
                candidate.Prefixes.Add("http://127.0.0.1:" + port + "/");
                try { candidate.Start(); listener = candidate; }
                catch (Exception) { candidate.Close(); }
            }
            if (listener == null) { Console.WriteLine("  SKIP: cannot listen on loopback"); return; }
            string seenQuery = null;
            Task server = Task.Run(() =>
            {
                for (int i = 0; i < 3; i++)
                {
                    HttpListenerContext ctx = listener.GetContext();
                    seenQuery = ctx.Request.Url.PathAndQuery;
                    if (i == 1) { ctx.Response.StatusCode = 500; ctx.Response.Close(); continue; }
                    byte[] body = Encoding.UTF8.GetBytes(Doc("2026-10-02", "ready", true, 3, new[] { Row(Fri0930 + 60, 7735.96, 7741.2) }));
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(body, 0, body.Length);
                    ctx.Response.Close();
                }
            });
            using (var transport = new HttpLevelsTransport("http://127.0.0.1:" + port + "/"))
            {
                LevelsResponse r = LevelsParser.Parse(transport.Get("2026-10-02", 0));
                Eq(seenQuery, "/v1/levels?day=2026-10-02&after=0", "request path and query");
                Check(r.Ts.Length == 1 && r.Epoch == 3 && r.Final, "response parsed");
                bool serviceError = false;
                try { transport.Get("2026-10-02", 60); } catch (ServiceResponseException) { serviceError = true; }
                Check(serviceError, "HTTP 500 → ServiceResponseException (reachable, but an error)");
                using (var nq = new HttpLevelsTransport("http://127.0.0.1:" + port, "NDXP"))
                {
                    nq.Get("2026-10-02", 60);
                    Eq(seenQuery, "/v1/levels?day=2026-10-02&after=60&underlying=NDXP", "NQ explicitly requests NDXP on every poll");
                }
                server.Wait(2000);
                listener.Stop(); listener.Close();
                bool unreachable = false;
                try { transport.Get("2026-10-02", 0); }
                catch (ServiceResponseException) { }
                catch (Exception) { unreachable = true; }
                Check(unreachable, "connection refused surfaces as an exception for the engine, not a crash");
                transport.BaseUrl = "ftp://nope";
                bool invalid = false;
                try { transport.Get("2026-10-02", 0); } catch (ServiceResponseException) { invalid = true; }
                Check(invalid, "invalid address rejected");
            }
        }
    }
}
