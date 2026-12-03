using System;
using System.Collections.Generic;
using System.Linq;
namespace TT.Atas.Core
{
    public sealed class RankEvidenceLedger
    {
        private const int ProofDays = 10, BoundaryDays = 512, CutsPerDay = 600;
        private int _unknownOriginThrough;
        private sealed class Day
        {
            public long Epoch, Start;
            public readonly Dictionary<long, RankProof> Proof = new Dictionary<long, RankProof>();
        }
        private readonly Dictionary<int, Day> _days = new Dictionary<int, Day>();

        // Background-only, bounded, memory-only. Mapping changes do not affect these SPX facts.
        public void Observe(StoreSnapshot store)
        {
            foreach (DaySnapshot d in store.Days)
            {
                if (d.Ts.Length == 0) continue;
                if (!_days.TryGetValue(d.EvidenceKey, out Day saved) || saved.Epoch != d.Epoch)
                { saved = new Day { Epoch = d.Epoch }; _days[d.EvidenceKey] = saved; }
                if (saved.Start == 0 && d.State == "live") saved.Start = d.Ts[d.Ts.Length - 1];
                ProfileData p = d.Profile;
                if (p == null) continue;
                int row = Array.BinarySearch(d.Ts, p.Ts);
                if (row < 0) continue;
                StrengthGap c = LevelInsights.Strength(d.Vals[row], p.Ts, p, true), put = LevelInsights.Strength(d.Vals[row], p.Ts, p, false);
                saved.Proof[p.Ts] = new RankProof(d.DayKey, d.Epoch, p.Ts, (double[])d.Vals[row].Clone(),
                    c.Available ? c.GapPercent : double.NaN, put.Available ? put.GapPercent : double.NaN);
                if (saved.Proof.Count > CutsPerDay) saved.Proof.Remove(saved.Proof.Keys.Min());
            }
            int[] days = _days.Keys.OrderByDescending(k => k).ToArray();
            for (int i = ProofDays; i < days.Length; i++) _days[days[i]].Proof.Clear();
            // Keep admission boundaries longer than proof, so eviction never relaxes a recent live cut.
            for (int i = BoundaryDays; i < days.Length; i++)
            {
                if (_days[days[i]].Start > 0) _unknownOriginThrough = Math.Max(_unknownOriginThrough, days[i]);
                _days.Remove(days[i]);
            }
        }
        public RankProof[] For(DaySnapshot day)
        { return _days.TryGetValue(day.EvidenceKey, out Day d) && d.Epoch == day.Epoch ? d.Proof.Values.OrderBy(p => p.Ts).ToArray() : Array.Empty<RankProof>(); }
        public long LiveStart(DaySnapshot day)
        {
            if (_days.TryGetValue(day.EvidenceKey, out Day d) && d.Epoch == day.Epoch && d.Start > 0) return d.Start;
            // Origin outside retained boundaries stays unknown/strict rather than becoming historical.
            return day.EvidenceKey <= _unknownOriginThrough ? 1 : 0;
        }
    }
}
