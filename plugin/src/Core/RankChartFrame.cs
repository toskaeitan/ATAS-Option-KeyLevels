using System;
using System.Collections.Generic;

namespace TT.Atas.Core
{
    public sealed class RankChartFrame
    {
        public readonly StoreSnapshot Source, Display;
        private readonly Dictionary<DaySnapshot, DaySnapshot> _rawByDisplay;
        public RankChartFrame(FilteredRankDay[] days, StoreSnapshot sourceSnapshot = null)
        {
            var source = new DaySnapshot[days.Length];
            var display = new DaySnapshot[days.Length];
            _rawByDisplay = new Dictionary<DaySnapshot, DaySnapshot>(days.Length);
            for (int i = 0; i < days.Length; i++)
            {
                source[i] = days[i].Source;
                display[i] = Project(days[i]);
                _rawByDisplay.Add(display[i], source[i]);
            }
            Source = sourceSnapshot ?? new StoreSnapshot(source); Display = new StoreSnapshot(display);
        }
        public bool Matches(StoreSnapshot source) { return ReferenceEquals(Source, source); }
        public DaySnapshot SourceDay(DaySnapshot shown) { return _rawByDisplay[shown]; }
        public int TrailRow(DaySnapshot shown, long barStart)
        { return RowLookup.FindRow(shown.Ts, shown.Ts.Length, barStart, barStart); }
        public int HeatBucket(DaySnapshot shown, int row, int kind, double peak)
        {
            double magnitude = shown.Vals[row][Kinds.MagnitudeCol[kind]];
            if ((kind == Kinds.C1 || kind == Kinds.P1)
                && !Same(shown.Vals[row][Kinds.LevelCol[kind]], SourceDay(shown).Vals[row][Kinds.LevelCol[kind]])
                && !LevelInsights.Finite(magnitude)) return -1;
            return Heat.Bucket(Heat.Intensity(magnitude, peak));
        }
        public bool Find(long start, long end, out DaySnapshot shown, out DaySnapshot raw, out int row)
        {
            bool found = Display.Find(start, end, out shown, out row);
            raw = found ? _rawByDisplay[shown] : null; return found;
        }

        // Background-only display projection. Never edit a source row or use a later cut's rank/magnitude.
        private static DaySnapshot Project(FilteredRankDay filtered)
        {
            DaySnapshot day = filtered.Source;
            var rows = new double[day.Ts.Length][];
            bool changed = false;
            for (int i = 0; i < rows.Length; i++)
            {
                double c = filtered.Call[i].Strike, p = filtered.Put[i].Strike;
                double[] raw = day.Vals[i];
                if (Same(c, raw[Col.C1]) && Same(p, raw[Col.P1])) { rows[i] = raw; continue; }
                changed = true;
                double[] shown = (double[])raw.Clone();
                shown[Col.C1] = c; shown[Col.P1] = p;
                shown[Col.MC1] = Magnitude(day, i, c, Col.C1, Col.MC1);
                shown[Col.MP1] = Magnitude(day, i, p, Col.P1, Col.MP1);
                rows[i] = shown;
            }
            return changed ? new DaySnapshot(day.Day, day.DayKey, day.Ts, rows, day.Basis,
                day.State, day.Profile, day.Epoch, day.ReceivedAt, day.ObservedLive, day.Overnight) : day;
        }

        private static bool Same(double a, double b)
        { return a == b || (double.IsNaN(a) && double.IsNaN(b)); }

        private static double Magnitude(DaySnapshot day, int row, double strike, int col, int magnitude)
        {
            if (Same(strike, day.Vals[row][col])) return day.Vals[row][magnitude];
            ProfileData profile = day.Profile;
            if (profile != null && profile.Ts == day.Ts[row] && LevelInsights.Finite(strike))
                for (int i = 0; i < profile.Strike.Length; i++)
                    if (profile.Strike[i] == strike && LevelInsights.Finite(profile.Value[i])) return Math.Abs(profile.Value[i]);
            return double.NaN;
        }
    }
}
