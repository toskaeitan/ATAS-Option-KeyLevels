// Pure logic: no ATAS dependency. New York time, the chart bar cache, the live price ring.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace TT.Atas.Core
{
    /// <summary>America/New_York conversion (DST-aware via TimeZoneInfo).</summary>
    public static class NyTime
    {
        public const int SessionOpenSec = 9 * 3600 + 30 * 60;
        public const int SessionCloseSec = 16 * 3600;
        private const long EpochTicks = 621355968000000000L;

        public static readonly TimeZoneInfo Zone = Resolve();

        private static TimeZoneInfo Resolve()
        {
            foreach (string id in new[] { "America/New_York", "Eastern Standard Time" })
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch (Exception) { }
            }
            // No tz database: current US rule (2nd Sunday of March → 1st Sunday of November, 02:00 local).
            var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
            var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
            var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2007, 1, 1), DateTime.MaxValue.Date, TimeSpan.FromHours(1), start, end);
            return TimeZoneInfo.CreateCustomTimeZone("TT-US-Eastern", TimeSpan.FromHours(-5), "US Eastern", "EST", "EDT",
                new[] { rule });
        }

        public static DateTime ToNy(long utcSec)
        {
            var utc = new DateTime(EpochTicks + utcSec * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            return new DateTime(utc.Ticks + Zone.GetUtcOffset(utc).Ticks, DateTimeKind.Unspecified);
        }

        /// <summary>NY date as yyyymmdd, seconds since NY midnight and weekday of a UTC epoch second.</summary>
        public static int DayKey(long utcSec, out int secOfDay, out bool weekday)
        {
            DateTime ny = ToNy(utcSec);
            secOfDay = (int)(ny.TimeOfDay.Ticks / TimeSpan.TicksPerSecond);
            weekday = ny.DayOfWeek != DayOfWeek.Saturday && ny.DayOfWeek != DayOfWeek.Sunday;
            return ny.Year * 10000 + ny.Month * 100 + ny.Day;
        }

        public static string DayString(int dayKey)
        {
            return (dayKey / 10000).ToString("0000", CultureInfo.InvariantCulture) + "-"
                + (dayKey / 100 % 100).ToString("00", CultureInfo.InvariantCulture) + "-"
                + (dayKey % 100).ToString("00", CultureInfo.InvariantCulture);
        }

        public static DateTime PreviousWeekday(DateTime day)
        {
            do { day = day.AddDays(-1); }
            while (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday);
            return day;
        }

        public static int SpxOvernightDay(DateTime ny)
        {
            DateTime day = ny.Date;
            bool evening = ny.DayOfWeek != DayOfWeek.Friday && ny.DayOfWeek != DayOfWeek.Saturday
                && ny.TimeOfDay >= new TimeSpan(20, 15, 0);
            if (evening) day = day.AddDays(1);
            while (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday)
                day = day.AddDays(-1);
            return day.Year * 10000 + day.Month * 100 + day.Day;
        }

        public static bool IsSpxOvernight(DateTime ny)
        {
            TimeSpan clock = ny.TimeOfDay;
            return (ny.DayOfWeek != DayOfWeek.Friday && ny.DayOfWeek != DayOfWeek.Saturday
                    && clock >= new TimeSpan(20, 15, 0))
                || (ny.DayOfWeek != DayOfWeek.Saturday && ny.DayOfWeek != DayOfWeek.Sunday
                    && clock < new TimeSpan(9, 25, 0));
        }

        public static string FormatHm(long utcSec)
        {
            return ToNy(utcSec).ToString("HH:mm", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Thread-safe cache of the bars the chart has loaded (UTC epoch seconds). Written from OnCalculate,
    /// read by the render thread and the fetch thread.
    /// </summary>
    public sealed class BarSeries
    {
        /// <summary>A closed bar older than this before a cut is not a valid price for that cut.</summary>
        public const long MaxStaleSec = 300;

        private readonly object _lock = new object();
        private long[] _start = new long[1024];
        private long[] _last = new long[1024];
        private double[] _close = new double[1024];
        private double[] _open = new double[1024], _high = new double[1024], _low = new double[1024];
        private int _count;
        private int _version;
        private int _studyVersion;
        private int _epoch;
        private readonly SortedSet<int> _days = new SortedSet<int>();
        private int[] _daysCache = Array.Empty<int>();
        private bool _daysDirty;

        public int Count { get { lock (_lock) return _count; } }
        /// <summary>Close of the newest bar (the chart's latest price); NaN when there is no bar.</summary>
        public double LastClose { get { lock (_lock) return _count > 0 ? _close[_count - 1] : double.NaN; } }
        /// <summary>Changes when a bar is added or its start time changes (not on ticks of the forming bar).</summary>
        public int Version { get { lock (_lock) return _version; } }
        public int StudyVersion { get { lock (_lock) return _studyVersion; } }
        /// <summary>Changes when the chart recalculates from scratch.</summary>
        public int Epoch { get { lock (_lock) return _epoch; } }

        public void Reset()
        {
            lock (_lock)
            {
                _count = 0; _version++; _studyVersion++; _epoch++;
                _days.Clear(); _daysDirty = true;
            }
        }

        public void Set(int bar, long startSec, long lastSec, double close)
        { Set(bar, startSec, lastSec, close, double.NaN, double.NaN, double.NaN); }

        public void Set(int bar, long startSec, long lastSec, double close, double open, double high, double low)
        {
            if (bar < 0) return;
            lock (_lock)
            {
                if (bar >= _start.Length)
                {
                    int n = Math.Max(bar + 1, _start.Length * 2);
                    Array.Resize(ref _start, n); Array.Resize(ref _last, n); Array.Resize(ref _close, n);
                    Array.Resize(ref _open, n); Array.Resize(ref _high, n); Array.Resize(ref _low, n);
                }
                bool isNew = bar >= _count || _start[bar] != startSec;
                if (isNew || (bar < _count - 1 && (_close[bar] != close || _open[bar] != open || _high[bar] != high || _low[bar] != low))) _studyVersion++;
                for (int i = _count; i < bar; i++) { _start[i] = startSec; _last[i] = startSec; _close[i] = close;
                    _open[i] = double.NaN; _high[i] = double.NaN; _low[i] = double.NaN; }
                _start[bar] = startSec;
                _last[bar] = lastSec >= startSec ? lastSec : startSec;
                _close[bar] = close;
                _open[bar] = open; _high[bar] = high; _low[bar] = low;
                if (bar >= _count) _count = bar + 1;
                if (!isNew) return;
                _version++;
                MarkDays(bar, startSec);
            }
        }

        /// <summary>Immutable actual OHLC snapshot. The forming newest bar is never included.</summary>
        public PriceBar[] ClosedBars()
        {
            lock (_lock)
            {
                var result = new PriceBar[Math.Max(0, _count - 1)];
                for (int i = 0; i < result.Length; i++)
                    result[i] = new PriceBar(_start[i], _start[i + 1], _open[i], _high[i], _low[i], _close[i]);
                return result;
            }
        }

        // Every NY weekday date with a bar inside 09:30–16:00 ET (a bar that starts before the open but
        // ends after it counts as well).
        private void MarkDays(int bar, long startSec)
        {
            int key = NyTime.DayKey(startSec, out int sec, out bool weekday);
            if (weekday && sec >= NyTime.SessionOpenSec && sec < NyTime.SessionCloseSec && _days.Add(key))
                _daysDirty = true;
            if (bar == 0) return;
            int pkey = NyTime.DayKey(_start[bar - 1], out int psec, out bool pweekday);
            if (!pweekday || psec >= NyTime.SessionOpenSec) return;
            bool covers;
            if (key == pkey) covers = sec > NyTime.SessionOpenSec;
            else
            {
                // Followed by another day: decide by the bar's own last update.
                int lkey = NyTime.DayKey(_last[bar - 1], out int lsec, out bool _);
                covers = lkey > pkey || (lkey == pkey && lsec > NyTime.SessionOpenSec);
            }
            if (covers && _days.Add(pkey)) _daysDirty = true;
        }

        /// <summary>Ascending yyyymmdd keys of the session days the chart holds. The array is immutable.</summary>
        public int[] SessionDays()
        {
            lock (_lock)
            {
                if (_daysDirty)
                {
                    _daysCache = new int[_days.Count];
                    _days.CopyTo(_daysCache);
                    _daysDirty = false;
                }
                return _daysCache;
            }
        }

        private long EndOf(int i) { return i + 1 < _count ? _start[i + 1] : _last[i]; }

        /// <summary>Copies start/end times of bars [first, last] into the buffers; returns the number copied.</summary>
        public int CopyRange(int first, int last, long[] start, long[] end, long[] actualLast = null)
        {
            lock (_lock)
            {
                if (first < 0) first = 0;
                if (last >= _count) last = _count - 1;
                int n = last - first + 1;
                if (n <= 0) return 0;
                if (n > start.Length) n = start.Length;
                if (actualLast != null && n > actualLast.Length) n = actualLast.Length;
                for (int i = 0; i < n; i++)
                {
                    start[i] = _start[first + i]; end[i] = EndOf(first + i);
                    if (actualLast != null) actualLast[i] = _last[first + i];
                }
                return n;
            }
        }

        public long LastTimeAt(int bar)
        {
            lock (_lock)
                return bar >= 0 && bar < _count ? _last[bar] : 0;
        }

        /// <summary>Returns the next bar's start and the preceding close. A break never supplies a price.</summary>
        public bool TryClosedCut(int bar, out long cut, out double close)
        {
            lock (_lock)
                return TryClosedCutLocked(bar, out cut, out close);
        }

        /// <summary>Average sequential one-minute closes only, stopping at any missing bar.</summary>
        internal bool TryAverageClosedCut(int bar, int count, out long cut, out double close, out double average)
        {
            lock (_lock)
            {
                average = double.NaN;
                if (!TryClosedCutLocked(bar, out cut, out close)) return false;
                double sum = close;
                int used = 1;
                while (used < count && TryClosedCutLocked(bar - used, out long earlier, out double value)
                    && earlier == cut - used * 60L)
                {
                    sum += value;
                    used++;
                }
                average = sum / used;
                return true;
            }
        }

        private bool TryClosedCutLocked(int bar, out long cut, out double close)
        {
            close = double.NaN;
            cut = 0;
            if (bar < 0 || bar + 1 >= _count) return false;
            cut = _start[bar + 1];
            if (cut <= _start[bar] || cut - _last[bar] > 60 || cut <= _last[bar]) return false;
            close = _close[bar];
            return double.IsFinite(close) && close > 0;
        }

        public int FirstBarAtOrAfter(long ts)
        {
            lock (_lock)
            {
                int lo = 0, hi = _count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (_start[mid] < ts) lo = mid + 1;
                    else hi = mid;
                }
                return lo < _count ? lo : -1;
            }
        }

        /// <summary>
        /// Chart price at a cut from a closed bar: the close of the bar whose end (start of the next bar)
        /// lies within 60 s after ts.
        /// </summary>
        public bool TryClosedBarPrice(long ts, out double price)
        {
            lock (_lock)
            {
                int lo = 0, hi = _count - 1, j = _count;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (_start[mid] >= ts) { j = mid; hi = mid - 1; } else lo = mid + 1;
                }
                if (j >= 1 && j < _count && _start[j] <= ts + RowLookup.MaxLeadSec)
                {
                    int p = j - 1;
                    // Guard against the bar before an overnight/data gap: it must have traded near the cut.
                    if (ts - _last[p] <= MaxStaleSec && _close[p] > 0) { price = _close[p]; return true; }
                }
                price = double.NaN;
                return false;
            }
        }

        /// <summary>Chart price at a cut from the last bar: its close when its last update is within 60 s after ts.</summary>
        public bool TryLastBarPrice(long ts, out double price)
        {
            lock (_lock)
            {
                if (_count > 0)
                {
                    int l = _count - 1;
                    if (_last[l] >= ts && _last[l] <= ts + RowLookup.MaxLeadSec && _close[l] > 0)
                    {
                        price = _close[l];
                        return true;
                    }
                }
                price = double.NaN;
                return false;
            }
        }
    }

    /// <summary>Short ring of (last update time, last price) of the forming bar, fed from OnCalculate.</summary>
    public sealed class PriceRing
    {
        private readonly object _lock = new object();
        private readonly long[] _t;
        private readonly double[] _p;
        private int _head; // next write position
        private int _n;

        public PriceRing(int capacity = 1024) { _t = new long[capacity]; _p = new double[capacity]; }

        public void Clear() { lock (_lock) { _head = 0; _n = 0; } }

        public void Add(long sec, double price)
        {
            if (!(price > 0)) return;
            lock (_lock)
            {
                if (_n > 0)
                {
                    int lastIdx = (_head - 1 + _t.Length) % _t.Length;
                    if (_t[lastIdx] == sec) { _p[lastIdx] = price; return; }
                    if (_t[lastIdx] > sec) return; // keep the ring ascending
                }
                _t[_head] = sec; _p[_head] = price;
                _head = (_head + 1) % _t.Length;
                if (_n < _t.Length) _n++;
            }
        }

        /// <summary>
        /// Price at a cut: the latest entry at or before ts (not older than 60 s), otherwise the first entry
        /// within 60 s after it.
        /// </summary>
        public bool TryPriceAt(long ts, out double price)
        {
            lock (_lock)
            {
                long afterT = long.MaxValue; double afterP = double.NaN;
                for (int k = 1; k <= _n; k++)
                {
                    int i = (_head - k + _t.Length) % _t.Length; // newest → oldest
                    long t = _t[i];
                    if (t <= ts)
                    {
                        if (ts - t <= RowLookup.MaxLeadSec) { price = _p[i]; return true; }
                        break;
                    }
                    afterT = t; afterP = _p[i];
                }
                if (afterT != long.MaxValue && afterT - ts <= RowLookup.MaxLeadSec) { price = afterP; return true; }
                price = double.NaN;
                return false;
            }
        }
    }
}
