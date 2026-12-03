using System;
using System.Collections.Generic;

namespace TT.Atas.Core
{
    public sealed class RankProof
    {
        public readonly int DayKey;
        public readonly long Epoch, Ts;
        public readonly double[] Row;
        public readonly double CallGap, PutGap;
        public RankProof(int dayKey, long epoch, long ts, double[] row, double callGap, double putGap)
        { DayKey = dayKey; Epoch = epoch; Ts = ts; Row = row; CallGap = callGap; PutGap = putGap; }
    }
    public sealed class FilteredRankPoint
    {
        public double Strike;
        public int Pending, Required;
        public bool Switch, StrengthVerified;
        public bool LastMovementVerified;
        public RankMovement LastMovement;
        public RankFilterStatus Status;
    }
    public enum RankFilterStatus { Stable, Pending, Close, Missing }
    public sealed class FilteredRankDay
    {
        public readonly DaySnapshot Source;
        public readonly FilteredRankPoint[] Call, Put;
        public FilteredRankDay(DaySnapshot source, FilteredRankPoint[] call, FilteredRankPoint[] put)
        { Source = source; Call = call; Put = put; }
    }
    public static class RankSwitchFilter
    {
        public static FilteredRankDay Build(DaySnapshot day, RankProof[] proof, double threshold, int required, long liveStart,
            int historyConfirmMinutes = 5)
        {
            if (!LevelInsights.Finite(threshold) || threshold < 0 || required < 1 || required > 10
                || historyConfirmMinutes < 1 || historyConfirmMinutes > 30) throw new ArgumentOutOfRangeException();
            var exact = new Dictionary<long, RankProof>();
            foreach (RankProof r in proof) if (r.DayKey == day.DayKey && r.Epoch == day.Epoch) exact[r.Ts] = r;
            int historyRequired = Math.Max(required, historyConfirmMinutes + 1);
            return new FilteredRankDay(day, Role(day, exact, threshold, required, historyRequired, liveStart, true),
                Role(day, exact, threshold, required, historyRequired, liveStart, false));
        }

        private static FilteredRankPoint[] Role(DaySnapshot day, Dictionary<long, RankProof> exact,
            double threshold, int required, int historyRequired, long liveStart, bool call)
        {
            var points = new FilteredRankPoint[day.Ts.Length];
            double held = double.NaN, candidate = double.NaN;
            int streak = 0; bool allStrong = true, lastVerified = false; RankMovement last = null;
            int col = call ? Col.C1 : Col.P1;
            long previous = 0;
            for (int i = 0; i < points.Length; i++)
            {
                long ts = day.Ts[i]; double raw = day.Vals[i][col];
                var point = new FilteredRankPoint { Strike = held, Required = allStrong ? required : historyRequired,
                    LastMovement = last, LastMovementVerified = lastVerified };
                points[i] = point;
                if (ts <= previous) { point.Pending = streak; point.Status = RankFilterStatus.Missing; continue; }
                if (previous > 0 && ts - previous != 60) { candidate = double.NaN; streak = 0; allStrong = true; }
                if (liveStart > 0 && previous > 0 && previous < liveStart && ts >= liveStart)
                { candidate = double.NaN; streak = 0; allStrong = true; }
                previous = ts;
                if (!LevelInsights.Finite(raw)) { candidate = double.NaN; streak = 0; point.Status = RankFilterStatus.Missing; continue; }
                if (!LevelInsights.Finite(held)) { held = raw; point.Strike = held; continue; }
                if (raw == held) { candidate = double.NaN; streak = 0; allStrong = true; continue; }

                bool known = exact.TryGetValue(ts, out RankProof r) && LevelInsights.SameRow(r.Row, day.Vals[i]);
                double gap = known ? (call ? r.CallGap : r.PutGap) : double.NaN;
                known = LevelInsights.Finite(gap) && gap >= 0;
                bool strong = known && gap > threshold;
                bool historical = liveStart > 0 ? ts < liveStart : day.State != "live";
                if ((known && !strong) || (!known && !historical))
                {
                    candidate = double.NaN; streak = 0; allStrong = true;
                    point.Status = known ? RankFilterStatus.Close : RankFilterStatus.Missing; continue;
                }
                if (raw != candidate) { candidate = raw; streak = 0; allStrong = true; }
                streak++; allStrong &= strong;
                // Without strength proof, two cuts admit multi-minute historical round trips.
                // One unknown cut selects the full-duration fallback for this entire candidate run.
                point.Required = allStrong ? required : historyRequired;
                point.Pending = streak; point.Status = RankFilterStatus.Pending;
                if (streak < point.Required) continue;
                double old = held + (i > 0 ? day.Basis[i - 1] : double.NaN), next = raw + day.Basis[i];
                last = new RankMovement { At = ts, OldPrice = old, NewPrice = next,
                    Available = LevelInsights.Finite(old) && LevelInsights.Finite(next) };
                if (last.Available) { last.Direction = Math.Sign(next - old); last.Up = last.Direction > 0; }
                held = raw; candidate = double.NaN; streak = 0;
                point.Strike = held; point.Pending = 0; point.Switch = true; point.StrengthVerified = allStrong;
                lastVerified = allStrong; point.LastMovementVerified = lastVerified;
                point.LastMovement = last; point.Status = RankFilterStatus.Stable;
                allStrong = true;
            }
            return points;
        }
    }
}
