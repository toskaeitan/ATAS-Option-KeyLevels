using System;
using System.Globalization;

namespace TT.Atas.Core
{
    /// <summary>Presentation only; historical trail rows and author values are untouched.</summary>
    public static class SnapshotPresentation
    {
        public static long DisplayBarEnd(long start, long nextStart, long actualLast)
        {
            // Next-start is useful within one day, but an overnight/weekend gap
            // does not prove that this candle actually extends into the next date.
            return NyTime.DayKey(start, out int _, out bool _) == NyTime.DayKey(nextStart, out int _, out bool _)
                ? nextStart : Math.Min(nextStart, actualLast);
        }

        public static bool IsRightEdgeSession(DaySnapshot day, long rightBarStart, long rightBarEnd, bool liveEdge = false)
        {
            if (day == null) return false;
            if (day.Overnight)
            {
                DateTime ny = NyTime.ToNy(rightBarEnd);
                return NyTime.IsSpxOvernight(ny) && day.DayKey == NyTime.SpxOvernightDay(ny);
            }
            if (liveEdge)
            {
                int key = NyTime.DayKey(rightBarEnd, out int second, out _);
                return key == day.DayKey && second >= NyTime.SessionOpenSec && second <= NyTime.SessionCloseSec;
            }
            if (day.DayKey == NyTime.DayKey(rightBarStart, out int _, out bool _)) return true;
            // A daily/long-period futures bar can start the prior evening. Admit a
            // different NY date only when an actual causal cut is inside that bar.
            int row = RowLookup.FindRow(day.Ts, day.Ts.Length, rightBarStart, rightBarEnd);
            return row >= 0 && day.Ts[row] >= rightBarStart;
        }

        public static string Caption(DaySnapshot day, long cut)
        {
            return (day.State == "live" ? "切点 " : day.State == "recovering" ? "恢复中 "
                : day.State == "catching_up" ? "追赶中 " : "历史 ")
                + NyTime.ToNy(cut).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " ET";
        }

        public static bool TryPastLabelX(int left, int right, int textWidth, out int x)
        {
            x = right - 3 - textWidth;
            return textWidth > 0 && x >= left + 3;
        }
    }
}
