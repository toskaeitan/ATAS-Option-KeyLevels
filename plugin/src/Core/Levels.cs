// Pure logic: no ATAS dependency. Level columns, JSON parsing, per-day row store.
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace TT.Atas.Core
{
    /// <summary>Fixed internal layout of one level row. All values are SPX index points; NaN = null.</summary>
    public static class Col
    {
        public const int Spot = 0, ZeroGamma = 1, LongGamma = 2, ShortGamma = 3, Em = 4, Coi = 5, Poi = 6;
        public const int C1 = 7, P1 = 13, Ab1 = 19;
        /// <summary>|Vol GEX| at the level's strike (trail intensity, the page's `iv`); NaN/0 when unknown.</summary>
        public const int MZeroGamma = 22, MLongGamma = 23, MShortGamma = 24, MC1 = 25, MP1 = 26, Count = 27;

        public static readonly string[] Names =
        {
            "spot", "zero_gamma", "long_gamma", "short_gamma", "em", "coi", "poi",
            "c1", "c2", "c3", "c4", "c5", "c6",
            "p1", "p2", "p3", "p4", "p5", "p6",
            "ab1", "ab2", "ab3",
            "m_zero_gamma", "m_long_gamma", "m_short_gamma", "m_c1", "m_p1",
        };

        public static int IndexOf(string name)
        {
            for (int i = 0; i < Names.Length; i++)
                if (string.Equals(Names[i], name, StringComparison.Ordinal)) return i;
            return -1;
        }
    }

    /// <summary>Volume-GEX profile of a day's newest row: SPX strikes and signed values (immutable).</summary>
    public sealed class ProfileData
    {
        public readonly long Ts;
        public readonly double[] Strike;
        public readonly double[] Value;
        public readonly double MaxAbs;
        public readonly QuoteObservation Quotes;

        public ProfileData(long ts, double[] strike, double[] value, QuoteObservation quotes = null)
        {
            if (strike == null || value == null || strike.Length != value.Length) throw new ArgumentException("invalid profile arrays");
            Ts = ts; Strike = strike; Value = value; Quotes = quotes;
            double m = 0;
            for (int i = 0; i < value.Length; i++) if (Math.Abs(value[i]) > m) m = Math.Abs(value[i]);
            MaxAbs = m;
        }

        public bool SameAs(ProfileData o)
        {
            if (o == null || o.Ts != Ts || o.Strike.Length != Strike.Length) return false;
            if (Quotes == null ? o.Quotes != null : !Quotes.SameAs(o.Quotes)) return false;
            for (int i = 0; i < Strike.Length; i++)
                if (o.Strike[i] != Strike[i] || o.Value[i] != Value[i]) return false;
            return true;
        }
    }

    public sealed class LevelsResponse
    {
        /// <summary>Null when the response carries no profile.</summary>
        public ProfileData Profile;
        public int Version;
        public string Underlying = "";
        public string Units = "";
        public string Day = "";
        public string State = "";
        public string Message = "";
        public bool Final;
        public long Epoch;
        public long[] Ts = Array.Empty<long>();
        public double[][] Rows = Array.Empty<double[]>();
    }

    public static class LevelsParser
    {
        /// <summary>Parses a /v1/levels response. Columns are read by name. Throws FormatException when malformed.</summary>
        public static LevelsResponse Parse(string json, string expectedUnderlying = null)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new FormatException("empty response");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json); }
            catch (JsonException ex) { throw new FormatException("invalid JSON: " + ex.Message); }
            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new FormatException("response is not an object");
                var r = new LevelsResponse
                {
                    Version = (int)ReadLong(root, "version", 0),
                    Underlying = ReadString(root, "underlying"),
                    Units = ReadString(root, "units"),
                    Day = ReadString(root, "day"),
                    State = ReadString(root, "state"),
                    Message = ReadString(root, "message"),
                    Epoch = ReadLong(root, "epoch", 0),
                    Final = root.TryGetProperty("final", out JsonElement f) && f.ValueKind == JsonValueKind.True,
                };

                if (expectedUnderlying != null) OptionFamily.For(expectedUnderlying).Validate(r);
                r.Profile = ReadProfile(root);
                if (!root.TryGetProperty("rows", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array
                    || rows.GetArrayLength() == 0)
                    return r;
                if (!root.TryGetProperty("columns", out JsonElement cols) || cols.ValueKind != JsonValueKind.Array)
                    throw new FormatException("rows without columns");

                int ncol = cols.GetArrayLength();
                var map = new int[ncol];
                int tsPos = -1, p = 0;
                foreach (JsonElement c in cols.EnumerateArray())
                {
                    string name = c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    map[p] = name == null ? -1 : Col.IndexOf(name);
                    if (name == "ts") tsPos = p;
                    p++;
                }
                if (tsPos < 0) throw new FormatException("no ts column");

                var tsList = new List<long>(rows.GetArrayLength());
                var valList = new List<double[]>(rows.GetArrayLength());
                foreach (JsonElement row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array) continue;
                    var v = new double[Col.Count];
                    for (int i = 0; i < v.Length; i++) v[i] = double.NaN;
                    long ts = long.MinValue;
                    int k = 0;
                    foreach (JsonElement cell in row.EnumerateArray())
                    {
                        if (k >= ncol) break;
                        if (cell.ValueKind == JsonValueKind.Number)
                        {
                            if (k == tsPos)
                                ts = cell.TryGetInt64(out long l) ? l : (long)Math.Floor(cell.GetDouble());
                            else if (map[k] >= 0 && cell.TryGetDouble(out double d) && !double.IsInfinity(d))
                                v[map[k]] = d;
                        }
                        k++;
                    }
                    if (ts == long.MinValue) continue;
                    tsList.Add(ts);
                    valList.Add(v);
                }
                r.Ts = tsList.ToArray();
                r.Rows = valList.ToArray();
                return r;
            }
        }

        // "profile": {"ts": <cut>, "bars": [[spx_strike, value], ...]}; malformed entries are skipped.
        internal static ProfileData ReadProfile(JsonElement root)
        {
            if (!root.TryGetProperty("profile", out JsonElement p) || p.ValueKind != JsonValueKind.Object) return null;
            if (!p.TryGetProperty("bars", out JsonElement bars) || bars.ValueKind != JsonValueKind.Array) return null;
            var strikes = new List<double>(bars.GetArrayLength());
            var values = new List<double>(bars.GetArrayLength());
            foreach (JsonElement bar in bars.EnumerateArray())
            {
                if (bar.ValueKind != JsonValueKind.Array || bar.GetArrayLength() < 2) continue;
                JsonElement k = bar[0], v = bar[1];
                if (k.ValueKind != JsonValueKind.Number || v.ValueKind != JsonValueKind.Number) continue;
                if (!k.TryGetDouble(out double strike) || !v.TryGetDouble(out double value)) continue;
                if (double.IsInfinity(strike) || double.IsInfinity(value)) continue;
                strikes.Add(strike); values.Add(value);
            }
            long cut = ReadLong(p, "ts", 0);
            return new ProfileData(cut, strikes.ToArray(), values.ToArray(),
                ReadString(root, "underlying") == "NDXP" ? QuoteObservation.Read(p, cut) : null);
        }

        private static string ReadString(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String
                ? (e.GetString() ?? "") : "";
        }

        private static long ReadLong(JsonElement root, string name, long fallback)
        {
            if (root.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number)
                return e.TryGetInt64(out long l) ? l : (long)e.GetDouble();
            return fallback;
        }
    }

    public enum MergeResult { Applied, EpochReset }

    /// <summary>Mutable per-day accumulation. Owned by the fetch thread only; render sees DaySnapshot copies.</summary>
    public sealed class DayRows
    {
        public readonly string Day;
        public readonly List<long> Ts = new List<long>();
        public readonly List<double[]> Vals = new List<double[]>();
        /// <summary>Basis sample per row (chart price at the cut − spot); NaN until resolved.</summary>
        public readonly List<double> Samples = new List<double>();
        public readonly List<long> ReceivedAt = new List<long>();
        public readonly List<bool> ObservedLive = new List<bool>();
        public string State = "";
        public string Message = "";
        public bool Final;
        public long Epoch;
        public bool HasEpoch;
        /// <summary>Volume-GEX profile of the newest row; replaced by every response that carries one.</summary>
        public ProfileData Profile;
        /// <summary>Set by Merge when the stored profile was replaced by a different one.</summary>
        public bool ProfileChanged;

        public DayRows(string day) { Day = day; }

        /// <summary>Last ts received; 0 when the day has no rows (the `after` value for the next request).</summary>
        public long LastTs { get { return Ts.Count == 0 ? 0 : Ts[Ts.Count - 1]; } }

        public void Clear()
        {
            Ts.Clear(); Vals.Clear(); Samples.Clear(); ReceivedAt.Clear(); ObservedLive.Clear(); Profile = null;
        }

        public void ClearSamples()
        {
            for (int i = 0; i < Samples.Count; i++) Samples[i] = double.NaN;
        }

        /// <summary>
        /// Merges a response that was requested with `after = requestedAfter`. Within one epoch rows are
        /// append-only: only rows with ts greater than the last stored ts are appended. When the epoch differs
        /// from the stored one, the day's rows and basis samples are discarded; the response's own rows are
        /// kept only if it was a full (after=0) response, otherwise the caller must refetch with after=0
        /// (EpochReset is returned and LastTs is 0).
        /// </summary>
        public MergeResult Merge(LevelsResponse r, long requestedAfter, out int added, long receivedAt = 0)
        {
            added = 0;
            ProfileChanged = false;
            bool reset = HasEpoch && r.Epoch != Epoch;
            if (reset) Clear();
            Epoch = r.Epoch;
            HasEpoch = true;
            if (reset && requestedAfter != 0)
            {
                // Partial response of a new epoch: earlier rows are unknown. Not final until refetched.
                State = r.State ?? "";
                Message = r.Message ?? "";
                Final = false;
                return MergeResult.EpochReset;
            }
            State = r.State ?? "";
            Message = r.Message ?? "";
            Final = r.Final;
            long last = LastTs;
            for (int i = 0; i < r.Ts.Length; i++)
            {
                if (r.Ts[i] <= last) continue;
                last = r.Ts[i];
                Ts.Add(last);
                Vals.Add(r.Rows[i]);
                Samples.Add(double.NaN);
                ReceivedAt.Add(receivedAt);
                // An initial/full-day refetch is reconstruction, including its recent rows.
                ObservedLive.Add(r.State == "live" && requestedAfter > 0 && receivedAt >= last && receivedAt - last <= 120);
                added++;
            }
            if (r.Profile != null && !r.Profile.SameAs(Profile)) { Profile = r.Profile; ProfileChanged = true; }
            return reset ? MergeResult.EpochReset : MergeResult.Applied;
        }
    }

    /// <summary>Immutable view of one day, published to the render thread.</summary>
    public sealed class DaySnapshot
    {
        public readonly string Day;
        public readonly int DayKey;
        public readonly bool Overnight;
        public int EvidenceKey => DayKey * 2 + (Overnight ? 0 : 1);
        public readonly long[] Ts;
        public readonly double[][] Vals;
        /// <summary>Basis applied to each row (NaN = do not draw).</summary>
        public readonly double[] Basis;
        /// <summary>Service state of the day ("live", "ready", …).</summary>
        public readonly string State;
        /// <summary>Volume-GEX profile of the newest row (SPX strikes), or null.</summary>
        public readonly ProfileData Profile;
        public readonly long Epoch;
        public readonly long[] ReceivedAt;
        public readonly bool[] ObservedLive;

        public DaySnapshot(string day, int dayKey, long[] ts, double[][] vals, double[] basis,
            string state = "", ProfileData profile = null, long epoch = 0, long[] receivedAt = null, bool[] observedLive = null,
            bool overnight = false)
        {
            Day = day; DayKey = dayKey; Overnight = overnight; Ts = ts; Vals = vals; Basis = basis; State = state ?? ""; Profile = profile;
            Epoch = epoch; ReceivedAt = receivedAt ?? new long[ts.Length]; ObservedLive = observedLive ?? new bool[ts.Length];
        }

        /// <summary>Level mapped to chart price for a row, NaN when the level or the basis is missing.</summary>
        public double Mapped(int row, int col) { return Vals[row][col] + Basis[row]; }
    }

    /// <summary>Immutable set of days that have rows, ascending.</summary>
    public sealed class StoreSnapshot
    {
        public static readonly StoreSnapshot Empty = new StoreSnapshot(Array.Empty<DaySnapshot>());
        public readonly DaySnapshot[] Days;
        private readonly long[] _first;

        public StoreSnapshot(DaySnapshot[] daysAscendingWithRows)
        {
            Days = daysAscendingWithRows;
            _first = new long[Days.Length];
            for (int i = 0; i < Days.Length; i++) _first[i] = Days[i].Ts[0];
        }

        /// <summary>Row in effect for a bar [barStart, barEnd]; see RowLookup.FindRow.</summary>
        public bool Find(long barStart, long barEnd, out DaySnapshot day, out int row)
        {
            int lo = 0, hi = _first.Length - 1, k = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_first[mid] <= barEnd) { k = mid; lo = mid + 1; } else hi = mid - 1;
            }
            if (k < 0) { day = null; row = -1; return false; }
            day = Days[k];
            row = RowLookup.FindRow(day.Ts, day.Ts.Length, barStart, barEnd);
            if (row < 0) { day = null; return false; }
            return true;
        }
    }

    public static class RowLookup
    {
        public const long MaxLeadSec = 60;

        /// <summary>
        /// Row in effect for a bar: the last row with ts ≤ barEnd and ts > barStart − 60 s; −1 if none.
        /// A bar therefore only ever uses rows at or before its own end (no look-ahead), and nothing is
        /// returned outside the session or across data gaps.
        /// </summary>
        public static int FindRow(long[] ts, int count, long barStart, long barEnd)
        {
            int lo = 0, hi = count - 1, k = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (ts[mid] <= barEnd) { k = mid; lo = mid + 1; } else hi = mid - 1;
            }
            if (k < 0) return -1;
            return ts[k] > barStart - MaxLeadSec ? k : -1;
        }
    }
}
