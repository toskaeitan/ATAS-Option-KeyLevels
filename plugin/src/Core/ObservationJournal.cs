// Small local first-observed evidence. No licence, key, raw feed, account or order data.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TT.Atas.Core
{
    public sealed class ObservationRecord
    {
        public string Day { get; set; } = "";
        public long Ts { get; set; }
        public long SeenAt { get; set; }
        public long Epoch { get; set; }
        public double Basis { get; set; }
        public double[] Row { get; set; } = Array.Empty<double>();
        public ProfileData Profile { get; set; }
    }

    public sealed class ObservationJournal
    {
        public const int MaxRecords = 12000;
        public const long MaxFileBytes = 32 * 1024 * 1024;
        private readonly string _file;
        private static readonly object GatesLock = new object();
        private static readonly Dictionary<string, object> Gates = new Dictionary<string, object>();
        private readonly object _gate;
        private readonly Dictionary<string, ObservationRecord> _records = new Dictionary<string, ObservationRecord>();
        private readonly JsonSerializerOptions _options = new JsonSerializerOptions
        {
            IncludeFields = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        private bool _writable = true;
        private volatile ObservationRecord[] _snapshot = Array.Empty<ObservationRecord>();
        public ObservationRecord[] Records { get { return _snapshot; } }
        public string Error { get; private set; } = "";

        public ObservationJournal(string directory)
        {
            _file = Path.Combine(directory, "observations.json");
            lock (GatesLock)
            {
                if (!Gates.TryGetValue(_file, out _gate)) { _gate = new object(); Gates.Add(_file, _gate); }
            }
            try
            {
                lock (_gate) { Directory.CreateDirectory(directory); MergeDisk(); Refresh(); }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException)
            {
                _records.Clear(); _writable = false; Error = "本机记录不可读，保留原文件";
            }
        }

        private static string Key(string day, long ts) { return day + ":" + ts; }
        private void Refresh() { _snapshot = _records.Values.OrderBy(r => r.Ts).ToArray(); }

        private void MergeDisk()
        {
            if (!File.Exists(_file)) return;
            if (new FileInfo(_file).Length > MaxFileBytes) throw new IOException("观察记录超过大小上限");
            ObservationRecord[] saved = JsonSerializer.Deserialize<ObservationRecord[]>(File.ReadAllText(_file), _options);
            if (saved == null || saved.Length > MaxRecords) throw new IOException("观察记录格式或数量异常");
            foreach (ObservationRecord r in saved)
            {
                if (r == null || r.Day == null || r.Day.Length != 10 || r.Row == null || r.Row.Length != Col.Count
                    || r.Ts <= 0 || r.SeenAt < r.Ts || r.SeenAt - r.Ts > 120 || !LevelInsights.Finite(r.Basis)
                    || (r.Profile != null && (r.Profile.Ts != r.Ts || r.Profile.Strike == null || r.Profile.Value == null
                        || r.Profile.Strike.Length != r.Profile.Value.Length || r.Profile.Strike.Length > 2048)))
                    throw new IOException("观察记录校验失败");
                string key = Key(r.Day, r.Ts);
                if (!_records.TryGetValue(key, out ObservationRecord current) || r.SeenAt < current.SeenAt) _records[key] = r;
            }
        }

        // Background writer only. A late-start historical bootstrap is never a live observation.
        public bool Observe(StoreSnapshot store, long now)
        { lock (_gate) return ObserveLocked(store, now); }

        private bool ObserveLocked(StoreSnapshot store, long now)
        {
            bool candidate = false;
            foreach (DaySnapshot d in store.Days)
                for (int i = Math.Max(0, d.Ts.Length - 3); i < d.Ts.Length; i++)
                    if (d.State == "live" && d.ObservedLive[i] && now >= d.Ts[i] && now - d.Ts[i] <= 120
                        && LevelInsights.Finite(d.Basis[i]) && !_records.ContainsKey(Key(d.Day, d.Ts[i]))) candidate = true;
            if (!candidate) return false;
            // Read/merge/write is serialized for every chart sharing this namespace.
            if (_writable)
            {
                try { MergeDisk(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException)
                { _writable = false; Error = "本机记录不可读，保留原文件"; }
            }
            bool changed = false;
            foreach (DaySnapshot day in store.Days)
            {
                if (day.State != "live") continue;
                for (int i = Math.Max(0, day.Ts.Length - 3); i < day.Ts.Length; i++)
                {
                    long ts = day.Ts[i];
                    string key = Key(day.Day, ts);
                    if (!day.ObservedLive[i] || now < ts || now - ts > 120 || !LevelInsights.Finite(day.Basis[i]) || _records.ContainsKey(key)) continue;
                    var r = new ObservationRecord
                    {
                        Day = day.Day, Ts = ts, SeenAt = Math.Max(now, day.ReceivedAt[i]), Epoch = day.Epoch,
                        Basis = day.Basis[i], Row = (double[])day.Vals[i].Clone(),
                        Profile = day.Profile != null && day.Profile.Ts == ts ? day.Profile : null,
                    };
                    _records.Add(key, r); changed = true;
                }
            }
            Refresh();
            if (!changed) return true; // another chart's first-seen evidence was merged
            if (_snapshot.Length > MaxRecords)
            {
                for (int i = 0; i < _snapshot.Length - MaxRecords; i++) _records.Remove(Key(_snapshot[i].Day, _snapshot[i].Ts));
                Refresh();
            }
            if (_writable)
            {
                try
                {
                    string json = JsonSerializer.Serialize(_snapshot, _options);
                    if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxFileBytes) throw new IOException("观察记录超过大小上限");
                    File.WriteAllText(_file + ".tmp", json);
                    File.Move(_file + ".tmp", _file, true);
                    Error = "";
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { Error = "本机记录保存失败；当前仅内存样本"; }
            }
            return true;
        }
    }
}
