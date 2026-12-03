// Descriptive price reactions, not strategy returns. Inputs and completed windows are causal.
using System;
using System.Collections.Generic;
using System.Linq;

namespace TT.Atas.Core
{
    public sealed class PriceBar
    {
        public readonly long Start, End;
        public readonly double Open, High, Low, Close;
        public PriceBar(long start, long end, double open, double high, double low, double close)
        { Start = start; End = end; Open = open; High = high; Low = low; Close = close; }
        public bool ValidMinute { get { return End - Start == 60 && Low > 0 && High >= Low
            && LevelInsights.Finite(High) && Open >= Low && Open <= High && Close >= Low && Close <= High; } }
    }

    public sealed class ReactionSummary
    {
        public int Count;
        public double AbovePercent = double.NaN, MeanUp = double.NaN, MeanDown = double.NaN;
    }

    public sealed class ReactionSample
    {
        public string Role;
        public bool Observed;
        public int Minutes;
        public long CompleteAt;
        public bool Above;
        public double Up, Down;
    }

    public sealed class ReactionStudy
    {
        public static readonly ReactionStudy Empty = new ReactionStudy(Array.Empty<ReactionSample>(), 0, "等待1分钟历史行情");
        public readonly ReactionSample[] Samples;
        public readonly int ValidBars;
        public readonly string Note;
        private sealed class Prefix
        {
            public long[] Ts;
            public double[] Up, Down;
            public int[] Above;
        }
        private readonly Dictionary<string, Prefix> _prefix = new Dictionary<string, Prefix>();
        private ReactionStudy(ReactionSample[] samples, int validBars, string note)
        {
            Samples = samples; ValidBars = validBars; Note = note;
            foreach (var group in samples.GroupBy(s => GroupKey(s.Role, s.Observed, s.Minutes)))
            {
                ReactionSample[] rows = group.ToArray(); int n = rows.Length;
                var p = new Prefix { Ts = new long[n], Up = new double[n + 1], Down = new double[n + 1], Above = new int[n + 1] };
                for (int i = 0; i < n; i++) { p.Ts[i] = rows[i].CompleteAt; p.Up[i + 1] = p.Up[i] + rows[i].Up;
                    p.Down[i + 1] = p.Down[i] + rows[i].Down; p.Above[i + 1] = p.Above[i] + (rows[i].Above ? 1 : 0); }
                _prefix.Add(group.Key, p);
            }
        }
        private static string GroupKey(string role, bool observed, int minutes) { return role + ":" + observed + ":" + minutes; }

        public ReactionSummary Summary(string role, bool observed, int minutes, long asOf)
        {
            var s = new ReactionSummary();
            if (!_prefix.TryGetValue(GroupKey(role, observed, minutes), out Prefix p)) return s;
            int lo = 0, hi = p.Ts.Length - 1;
            while (lo <= hi) { int mid = (lo + hi) / 2; if (p.Ts[mid] <= asOf) lo = mid + 1; else hi = mid - 1; }
            s.Count = lo;
            if (lo > 0) { s.AbovePercent = 100.0 * p.Above[lo] / lo; s.MeanUp = p.Up[lo] / lo; s.MeanDown = p.Down[lo] / lo; }
            return s;
        }

        public static double ControlStrike(double[] row)
        {
            if (!LevelInsights.Finite(row[Col.Spot])) return double.NaN;
            double near = Math.Round(row[Col.Spot] / 5) * 5;
            for (int n = 0; n <= 40; n++)
            {
                double k = near + (n % 2 == 0 ? n / 2 * 5 : -(n + 1) / 2 * 5);
                bool ranked = false;
                for (int col = Col.C1; col < Col.MZeroGamma; col++) if (row[col] == k) { ranked = true; break; }
                if (!ranked) return k;
            }
            return double.NaN;
        }

        private sealed class Signal
        {
            public long Ts, Available;
            public double Basis;
            public double[] Row;
        }

        public static ReactionStudy Build(StoreSnapshot store, PriceBar[] bars, ObservationRecord[] observed, bool minuteChart = true)
        {
            if (!minuteChart) return new ReactionStudy(Array.Empty<ReactionSample>(), 0, "历史验证仅支持1分钟时间图；当前周期不计入");
            var results = new List<ReactionSample>();
            var byDay = new Dictionary<int, List<PriceBar>>();
            int valid = 0;
            foreach (PriceBar b in bars)
            {
                int day = NyTime.DayKey(b.Start, out int sec, out bool weekday);
                if (!weekday || !b.ValidMinute || sec < NyTime.SessionOpenSec || sec + 60 > NyTime.SessionCloseSec) continue;
                if (!byDay.TryGetValue(day, out List<PriceBar> list)) { list = new List<PriceBar>(); byDay.Add(day, list); }
                list.Add(b); valid++;
            }
            // Bounded analysis of the newest 30 loaded sessions. Original level storage is untouched.
            foreach (DaySnapshot day in store.Days.Skip(Math.Max(0, store.Days.Length - 30)))
            {
                if (!byDay.TryGetValue(day.DayKey, out List<PriceBar> prices)) continue;
                var signals = new List<Signal>();
                for (int i = 0; i < day.Ts.Length; i++)
                    if (LevelInsights.Finite(day.Basis[i])) signals.Add(new Signal { Ts = day.Ts[i], Available = day.Ts[i], Basis = day.Basis[i], Row = day.Vals[i] });
                Evaluate(prices, signals, false, results);
                signals.Clear();
                foreach (ObservationRecord r in observed)
                    if (r.Day == day.Day && LevelInsights.Finite(r.Basis))
                        signals.Add(new Signal { Ts = r.Ts, Available = r.SeenAt, Basis = r.Basis, Row = r.Row });
                signals.Sort((a, b) => a.Available != b.Available ? a.Available.CompareTo(b.Available) : a.Ts.CompareTo(b.Ts));
                Evaluate(prices, signals, true, results);
            }
            results.Sort((a, b) => a.CompleteAt.CompareTo(b.CompleteAt));
            return new ReactionStudy(results.ToArray(), valid,
                valid == 0 ? "需加载1分钟时间图；粗周期/缺失OHLC不计入" : "近30个已加载交易日；服务历史重算与本机实时分开");
        }

        private static void Evaluate(List<PriceBar> bars, List<Signal> signals, bool observed, List<ReactionSample> output)
        {
            var seen = new HashSet<string>();
            string[] roles = { "C1", "P1", "Ab1", "普通" };
            int[] cols = { Col.C1, Col.P1, Col.Ab1, -1 };
            int si = -1;
            for (int b = 0; b < bars.Count; b++)
            {
                PriceBar touch = bars[b];
                while (si + 1 < signals.Count && signals[si + 1].Available <= touch.Start) si++;
                if (si < 0) continue;
                Signal s = signals[si];
                if (touch.Start - s.Ts > 120) continue;
                for (int role = 0; role < roles.Length; role++)
                {
                    double strike = cols[role] >= 0 ? s.Row[cols[role]] : ControlStrike(s.Row);
                    double level = strike + s.Basis;
                    if (!LevelInsights.Finite(level) || level < touch.Low || level > touch.High) continue;
                    string key = roles[role] + ":" + strike.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    if (!seen.Add(key)) continue;
                    // The touch bar is excluded: OHLC cannot establish the intrabar order of touch/extrema.
                    foreach (int horizon in new[] { 5, 15 })
                    {
                        if (b + horizon >= bars.Count) continue;
                        long end = touch.End; double high = level, low = level; bool complete = true;
                        for (int i = 1; i <= horizon; i++)
                        {
                            PriceBar f = bars[b + i];
                            if (f.Start != end) { complete = false; break; }
                            end = f.End; high = Math.Max(high, f.High); low = Math.Min(low, f.Low);
                        }
                        if (!complete) continue;
                        output.Add(new ReactionSample { Role = roles[role], Observed = observed, Minutes = horizon,
                            CompleteAt = end, Above = bars[b + horizon].Close > level, Up = high - level, Down = level - low });
                    }
                }
            }
        }
    }
}
