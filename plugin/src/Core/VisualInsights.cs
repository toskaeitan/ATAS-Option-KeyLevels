using System;
using System.Collections.Generic;
namespace TT.Atas.Core
{
    public sealed class RankMovement
    {
        public bool Available, Up;
        public int Direction;
        public long At;
        public double OldPrice, NewPrice;
    }

    public static class VisualInsights
    {
        // A missing publication candle must not shift an event to a later timestamp.
        public static int PublishedBar(long[] starts, int count, long cut)
        {
            int lo = 0, hi = count - 1;
            while (lo <= hi) { int mid = (lo + hi) / 2; if (starts[mid] < cut) lo = mid + 1; else hi = mid - 1; }
            return lo < count && starts[lo] == cut ? lo : -1;
        }

        public static double Fraction(double value, double maximum)
        {
            return LevelInsights.Finite(value) && LevelInsights.Finite(maximum) && value >= 0 && maximum > 0
                ? Math.Max(0, Math.Min(1, value / maximum)) : double.NaN;
        }

        public static IEnumerable<int> ChangedRows(DaySnapshot day, long visibleStart, long visibleEnd)
        {
            for (int r = day.Ts.Length - 1; r > 0; r--)
            {
                if (day.Ts[r] > visibleEnd) continue;
                if (day.Ts[r] < visibleStart) yield break;
                if (day.Ts[r] - day.Ts[r - 1] == 60
                    && (day.Vals[r][Col.C1] != day.Vals[r - 1][Col.C1]
                        || day.Vals[r][Col.P1] != day.Vals[r - 1][Col.P1])) yield return r;
            }
        }

        public static RankMovement Movement(DaySnapshot day, int row, int col)
        {
            var result = new RankMovement();
            for (int i = row; i > 0; i--)
            {
                if (day.Ts[i] - day.Ts[i - 1] != 60) break;
                if (day.Vals[i][col] == day.Vals[i - 1][col]) continue;
                double before = day.Mapped(i - 1, col), after = day.Mapped(i, col);
                if (!LevelInsights.Finite(before) || !LevelInsights.Finite(after)) break;
                result.Available = true; result.At = day.Ts[i]; result.OldPrice = before; result.NewPrice = after;
                result.Direction = Math.Sign(after - before); result.Up = result.Direction > 0;
                break;
            }
            return result;
        }
    }
}
