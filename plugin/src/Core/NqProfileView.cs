using System;
using System.Collections.Generic;

namespace TT.Atas.Core
{
    public sealed class ProfileBand
    {
        public readonly double Strike, Value, HeightPoints;
        public readonly bool Weak;
        public ProfileBand(double strike, double value, double heightPoints, bool weak)
        { Strike = strike; Value = value; HeightPoints = heightPoints; Weak = weak; }
    }

    public sealed class NqProfileView
    {
        public readonly ProfileBand[] Bars;
        private NqProfileView(ProfileBand[] bars) { Bars = bars; }
        public static NqProfileView Build(ProfileData profile, double[] row, double[] held, long cut,
            bool readable, double radius, double weakPercent)
        {
            var ranks = new HashSet<double>();
            if (row != null && row.Length >= Col.Count)
                for (int col = Col.C1; col < Col.Ab1 + 3; col++)
                    if (LevelInsights.Finite(row[col])) ranks.Add(row[col]);
            if (held != null && held.Length >= Col.Count)
                foreach (int col in new[] { Col.C1, Col.P1 })
                    if (LevelInsights.Finite(held[col])) ranks.Add(held[col]);
            double spot = row != null && row.Length > Col.Spot ? row[Col.Spot] : double.NaN;
            return Build(profile, spot, ranks, cut, readable, radius, weakPercent);
        }

        internal static NqProfileView Build(ProfileData profile, double spot, HashSet<double> ranks, long cut,
            bool readable, double radius, double weakPercent)
        {
            if (profile == null || profile.Ts != cut) return new NqProfileView(Array.Empty<ProfileBand>());
            var order = new List<int>();
            for (int i = 0; i < profile.Strike.Length; i++)
                if (LevelInsights.Finite(profile.Strike[i]) && LevelInsights.Finite(profile.Value[i])) order.Add(i);
            order.Sort((a, b) => profile.Strike[a].CompareTo(profile.Strike[b]));
            var gaps = new List<double>();
            for (int i = 1; i < order.Count; i++)
            {
                double gap = profile.Strike[order[i]] - profile.Strike[order[i - 1]];
                if (gap > 0) gaps.Add(gap);
            }
            gaps.Sort();
            double typical = gaps.Count == 0 ? 10 : gaps.Count % 2 == 1 ? gaps[gaps.Count / 2]
                : (gaps[gaps.Count / 2 - 1] + gaps[gaps.Count / 2]) / 2;
            double threshold = LevelInsights.Finite(weakPercent) ? Math.Max(0, Math.Min(100, weakPercent)) : 0;
            var bars = new List<ProfileBand>();
            for (int i = 0; i < order.Count; i++)
            {
                int at = order[i]; double strike = profile.Strike[at], value = profile.Value[at];
                bool rank = ranks.Contains(strike);
                if (readable && !rank && (!LevelInsights.Finite(spot) || Math.Abs(strike - spot) > radius)) continue;
                double gap = typical * 1.5;
                if (i > 0 && strike > profile.Strike[order[i - 1]]) gap = Math.Min(gap, strike - profile.Strike[order[i - 1]]);
                if (i + 1 < order.Count && profile.Strike[order[i + 1]] > strike) gap = Math.Min(gap, profile.Strike[order[i + 1]] - strike);
                bool weak = readable && !rank && Math.Abs(value) < profile.MaxAbs * threshold / 100;
                bars.Add(new ProfileBand(strike, value, readable ? gap * .7 : 2.5, weak));
            }
            return new NqProfileView(bars.ToArray());
        }
    }
}
