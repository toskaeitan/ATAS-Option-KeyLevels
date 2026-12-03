// Pure logic: no ATAS dependency. Polling schedule, incremental merge, basis resolution, snapshots.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TT.Atas.Core
{
    /// <summary>The service answered, but not with a usable levels document (e.g. HTTP 500).</summary>
    public sealed class ServiceResponseException : Exception
    {
        public ServiceResponseException(string message) : base(message) { }
    }

    /// <summary>
    /// Drives the per-day fetch state. Step() is called from ONE background thread only (never the chart
    /// thread); other threads only read the volatile Snapshot/Status and set the volatile settings.
    /// </summary>
    public sealed class LevelsEngine
    {
        public const double LiveSec = 2, PendingSec = 5, ErrorSec = 5, SlowSec = 30;
        public const int MaxDays = 400;
        private const int SlowAfterRepeats = 12;

        private sealed class DayState
        {
            public int Key;
            public bool Overnight;
            public DayRows Rows;
            public DateTime NextPoll;
            public int Repeats;
            public bool Dirty = true;
            public bool Unresolved;
            public DaySnapshot Snap;
        }

        private readonly BarSeries _bars;
        private readonly PriceRing _ring;
        /// <summary>(day "YYYY-MM-DD", after) → response body. Throws when the service is unreachable.</summary>
        private readonly Func<string, long, string> _transport;
        private readonly Func<string, long, string> _overnightTransport;
        private readonly Func<DateTime> _receiveClock;
        private readonly string _underlying;
        private readonly SortedDictionary<int, DayState> _days = new SortedDictionary<int, DayState>();
        private readonly SortedDictionary<int, DayState> _overnight = new SortedDictionary<int, DayState>();
        private IEnumerable<DayState> AllDays => _days.Values.Concat(_overnight.Values);

        private readonly List<DayState> _due = new List<DayState>();

        private int[] _syncedDays;
        private int _barsEpoch = -1;
        private int _syncedOvernightDay;
        private int _resolvedBarsVersion = -1;
        private bool _reachable = true;
        private bool _everAnswered;
        private DateTime _downUntil = DateTime.MinValue;
        private BasisMode _appliedMode = BasisMode.Trailing5;
        private double _appliedManual;
        private volatile bool _resetRequested;

        private volatile StoreSnapshot _snapshot = StoreSnapshot.Empty;
        private volatile string _status = "";
        private volatile int _basisMode = (int)BasisMode.Trailing5;
        private double _manualBasis; // read/written with Volatile

        public LevelsEngine(BarSeries bars, PriceRing ring, Func<string, long, string> transport, Func<DateTime> receiveClock = null, string underlying = "SPXW", Func<string, long, string> overnightTransport = null)
        {
            _bars = bars; _ring = ring; _transport = transport;
            _underlying = OptionFamily.For(underlying).Underlying;
            _overnightTransport = _underlying == "SPXW" ? overnightTransport : null;
            _receiveClock = receiveClock ?? (() => DateTime.UtcNow);
        }

        public StoreSnapshot Snapshot { get { return _snapshot; } }
        public string Status { get { return _status; } }

        public void SetBasis(BasisMode mode, double manual)
        {
            _basisMode = (int)mode;
            System.Threading.Volatile.Write(ref _manualBasis, manual);
        }

        /// <summary>Forget everything and refetch (e.g. the service address changed).</summary>
        public void RequestReset() { _resetRequested = true; }

        /// <summary>One scheduling pass. Returns true when the snapshot or the status text changed.</summary>
        public bool Step(DateTime utcNow, int maxRequests = 8)
        {
            bool changed = false;
            if (_resetRequested)
            {
                _resetRequested = false;
                _days.Clear(); _overnight.Clear(); _syncedOvernightDay = 0; _syncedDays = null; _downUntil = DateTime.MinValue; _reachable = true;
                changed = true;
            }

            changed |= SyncDays(utcNow);
            changed |= SyncOvernight(utcNow);
            changed |= Poll(utcNow, maxRequests);

            BasisMode mode = (BasisMode)_basisMode;
            double manual = System.Threading.Volatile.Read(ref _manualBasis);
            bool basisChanged = mode != _appliedMode || manual != _appliedManual;
            _appliedMode = mode; _appliedManual = manual;

            int barsVersion = _bars.Version;
            bool barsChanged = barsVersion != _resolvedBarsVersion;
            _resolvedBarsVersion = barsVersion;

            bool rebuild = changed || basisChanged;
            foreach (DayState d in AllDays)
            {
                if (d.Dirty || (d.Unresolved && (barsChanged || d.Rows.State == "live")))
                    d.Dirty |= Resolve(d);
                if (basisChanged) d.Dirty = true;
                if (!d.Dirty) continue;
                d.Dirty = false;
                d.Snap = d.Rows.Ts.Count == 0 ? null : new DaySnapshot(d.Rows.Day, d.Key,
                    d.Rows.Ts.ToArray(), d.Rows.Vals.ToArray(), BasisCalc.Compute(mode, d.Rows.Samples, manual),
                    d.Rows.State, d.Rows.Profile, d.Rows.Epoch, d.Rows.ReceivedAt.ToArray(), d.Rows.ObservedLive.ToArray(), d.Overnight);
                rebuild = true;
            }
            if (rebuild)
            {
                var spans = AllDays.Where(d => d.Snap != null).Select(d => d.Snap).OrderBy(d => d.Ts[0]);
                _snapshot = new StoreSnapshot(spans.ToArray());
                changed = true;
            }

            string status = BuildStatus(utcNow);
            if (status != _status) { _status = status; changed = true; }
            return changed;
        }

        private bool SyncDays(DateTime utcNow)
        {
            bool changed = false;
            int epoch = _bars.Epoch;
            if (epoch != _barsEpoch)
            {
                // The chart recalculated (more history, other instrument): samples are recomputed.
                _barsEpoch = epoch;
                foreach (DayState d in AllDays) { d.Rows.ClearSamples(); d.Dirty = true; }
                changed = _days.Count > 0 || _overnight.Count > 0;
            }
            int[] want = _bars.SessionDays();
            if (ReferenceEquals(want, _syncedDays)) return changed;
            _syncedDays = want;
            var keep = new HashSet<int>();
            for (int i = Math.Max(0, want.Length - MaxDays); i < want.Length; i++) keep.Add(want[i]);
            var drop = new List<int>();
            foreach (int key in _days.Keys) if (!keep.Contains(key)) drop.Add(key);
            foreach (int key in drop) { _days.Remove(key); changed = true; }
            foreach (int key in keep)
            {
                if (_days.ContainsKey(key)) continue;
                _days.Add(key, new DayState { Key = key, Rows = new DayRows(NyTime.DayString(key)), NextPoll = utcNow });
                changed = true;
            }
            return changed;
        }

        private bool SyncOvernight(DateTime utcNow)
        {
            if (_overnightTransport == null) return false;
            int key = NyTime.SpxOvernightDay(TimeZoneInfo.ConvertTimeFromUtc(utcNow, NyTime.Zone));
            if (_syncedOvernightDay == key) return false;
            _syncedOvernightDay = key;
            string[] days = PremarketBrief.RecentDays(NyTime.DayString(key));
            foreach (int old in _overnight.Keys.ToArray())
                if (!days.Contains(_overnight[old].Rows.Day)) _overnight.Remove(old);
            foreach (string day in days)
            {
                int session = int.Parse(day.Replace("-", ""), CultureInfo.InvariantCulture);
                if (!_overnight.ContainsKey(session))
                    _overnight.Add(session, new DayState
                    {
                        Key = session, Overnight = true, Rows = new DayRows(day), NextPoll = utcNow
                    });
            }
            return true;
        }

        private bool Poll(DateTime utcNow, int maxRequests)
        {
            if (utcNow < _downUntil) return false;
            _due.Clear();
            foreach (DayState d in AllDays)
                if (!d.Rows.Final && d.NextPoll <= utcNow) _due.Add(d);
            bool changed = false;
            // Newest day first: the live day is never starved by a backlog of history.
            for (int i = _due.Count - 1, done = 0; i >= 0 && done < maxRequests; i--, done++)
            {
                DayState d = _due[i];
                string prevState = d.Rows.State, prevMessage = d.Rows.Message;
                long after = d.Rows.LastTs;
                string body;
                try { body = (d.Overnight ? _overnightTransport : _transport)(d.Rows.Day, after); }
                catch (ServiceResponseException ex)
                {
                    _reachable = true; _everAnswered = true;
                    Fail(d, ex.Message, utcNow, prevState, prevMessage);
                    changed = true;
                    continue;
                }
                catch (Exception)
                {
                    // Unreachable: stop this pass and retry everything in a few seconds.
                    if (_reachable) changed = true;
                    _reachable = false;
                    _downUntil = utcNow.AddSeconds(ErrorSec);
                    return changed;
                }
                if (!_reachable) changed = true;
                _reachable = true; _everAnswered = true;

                try
                {
                    LevelsResponse r = LevelsParser.Parse(body, _underlying);
                    if (r.Version != 1)
                        throw new FormatException("不支持的协议版本 " + r.Version.ToString(CultureInfo.InvariantCulture));
                    if (r.Day.Length > 0 && r.Day != d.Rows.Day)
                        throw new FormatException("返回日期不符 " + r.Day);
                    long receivedAt = new DateTimeOffset(_receiveClock()).ToUnixTimeSeconds();
                    MergeResult mr = d.Rows.Merge(r, after, out int added, receivedAt);
                    if (added > 0 || mr == MergeResult.EpochReset || d.Rows.ProfileChanged) { d.Dirty = true; changed = true; }
                    if (d.Rows.State != prevState || d.Rows.Message != prevMessage) { d.Repeats = 0; d.Dirty = true; changed = true; }
                    else d.Repeats++;
                    if (mr == MergeResult.EpochReset && after != 0)
                        d.NextPoll = utcNow; // refetch the whole day (after=0) on the next pass
                    else
                        d.NextPoll = utcNow.AddSeconds(Interval(d));
                }
                catch (FormatException ex)
                {
                    Fail(d, ex.Message, utcNow, prevState, prevMessage);
                    changed = true;
                }
            }
            return changed;
        }

        private static void Fail(DayState d, string message, DateTime utcNow, string prevState, string prevMessage)
        {
            d.Rows.State = "error";
            d.Dirty = true;
            d.Rows.Message = message ?? "";
            d.Repeats = prevState == "error" && prevMessage == d.Rows.Message ? d.Repeats + 1 : 0;
            d.NextPoll = utcNow.AddSeconds(Interval(d));
        }

        private static double Interval(DayState d)
        {
            switch (d.Rows.State)
            {
                case "live": return LiveSec;
                case "building":
                case "queued":
                case "connecting":
                case "recovering":
                case "catching_up":
                case "waiting": return PendingSec;
                case "ready": return SlowSec; // ready but not final: look again occasionally
                default: return d.Repeats >= SlowAfterRepeats ? SlowSec : ErrorSec; // error / unavailable / unknown
            }
        }

        /// <summary>Fills missing basis samples; a sample is never changed once set. Returns true if any was set.</summary>
        private bool Resolve(DayState d)
        {
            DayRows rows = d.Rows;
            bool any = false, unresolved = false;
            for (int i = 0; i < rows.Samples.Count; i++)
            {
                if (!double.IsNaN(rows.Samples[i])) continue;
                double spot = rows.Vals[i][Col.Spot];
                if (double.IsNaN(spot)) continue;
                long ts = rows.Ts[i];
                if (_bars.TryClosedBarPrice(ts, out double price)
                    || _ring.TryPriceAt(ts, out price)
                    || _bars.TryLastBarPrice(ts, out price))
                {
                    rows.Samples[i] = price - spot;
                    any = true;
                }
                else unresolved = true;
            }
            d.Unresolved = unresolved;
            return any;
        }

        private string BuildStatus(DateTime utcNow)
        {
            if (!_reachable) return "关键位引擎未连接";
            DateTime ny = TimeZoneInfo.ConvertTimeFromUtc(utcNow, NyTime.Zone);
            if (_overnight.TryGetValue(NyTime.SpxOvernightDay(ny), out DayState gth) && NyTime.IsSpxOvernight(ny))
            {
                if (gth.Rows.Message == "隔夜开头行情暂缺") return "SPXW 隔夜开头行情暂缺";
                if (gth.Rows.State == "live") return "SPXW 隔夜 " + NyTime.FormatHm(gth.Rows.LastTs) + " ET";
                if (gth.Rows.State == "catching_up" || gth.Rows.State == "recovering") return "SPXW 隔夜补数中";
            }
            if (_days.Count == 0) return "等待图表加载常规时段K线";
            DayState newest = null, pending = null;
            int withRows = 0;
            foreach (DayState d in _days.Values)
            {
                newest = d;
                if (d.Rows.Ts.Count > 0) withRows++;
                if (d.Rows.State == "building" || d.Rows.State == "queued") pending = d;
            }
            if (!_everAnswered) return "连接关键位引擎…";
            DayRows n = newest.Rows;
            string text;
            switch (n.State)
            {
                case "live":
                    text = n.Ts.Count > 0 ? "实时 " + NyTime.FormatHm(n.LastTs) + " ET" : "实时 等待数据";
                    break;
                case "waiting":
                    text = n.Message == "读取今日已有行情" ? "追赶 " + n.Day + " 行情…"
                        : "等待开盘 " + n.Day;
                    break;
                case "connecting":
                    text = (n.Message.Length > 0 ? Clip(n.Message) : "连接数据源中") + " · " + n.Day;
                    break;
                case "recovering":
                case "catching_up":
                    text = (n.State == "recovering" ? "自动恢复" : "追赶行情")
                        + (n.Ts.Count > 0 ? " · 保留切点 " + NyTime.FormatHm(n.LastTs) + " ET" : " · 等待首个完整切点");
                    break;
                case "error":
                case "unavailable":
                    text = (n.State == "error" ? "错误 " : "无数据 ") + n.Day + (n.Message.Length > 0 ? " · " + Clip(n.Message) : "");
                    break;
                default:
                    text = null;
                    break;
            }
            if (pending != null && (text == null || n.State == "error" || n.State == "unavailable"))
                text = "计算中 " + pending.Rows.Day + "…";
            if (text == null) text = "历史 " + withRows.ToString(CultureInfo.InvariantCulture) + " 天";
            else if (n.State == "live" && withRows > 1)
                text += " · 历史 " + (withRows - 1).ToString(CultureInfo.InvariantCulture) + " 天";
            return text;
        }

        private static string Clip(string s) { return s.Length <= 80 ? s : s.Substring(0, 80) + "…"; }
    }
}
