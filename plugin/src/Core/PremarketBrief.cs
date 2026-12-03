using System;
using System.Globalization;
using System.Collections.Generic;
using System.Text.Json;

namespace TT.Atas.Core
{
    internal sealed class PremarketBrief
    {
        public const int AnchorMinutes = 5;
        private readonly record struct Level(double Strike, double Strength);
        internal readonly record struct ChartLevel(string Label, double Price, bool Call, double Strength);
        internal readonly record struct Window(long Start, long Open, long Close)
        {
            public static Window ForDay(string day)
            {
                DateTime date = DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return new Window(Epoch(date.AddDays(-1).AddHours(18)), Epoch(date.AddHours(9.5)), Epoch(date.AddHours(16)));
            }

            private static long Epoch(DateTime ny)
            {
                return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(ny, NyTime.Zone)).ToUnixTimeSeconds();
            }
        }

        private readonly Level[] _calls, _puts;
        private readonly double _spot;
        private readonly double _estimateSpot;
        private readonly long _estimateStart;
        private readonly double[][] _estimateRoots;
        public readonly string Expiry;
        public readonly string SourceDay;
        public readonly long Cut;
        public readonly long RefreshAt;
        public readonly ProfileData Profile;

        private PremarketBrief(string expiry, string sourceDay, long cut, double spot, Level[] calls, Level[] puts, ProfileData profile,
            long estimateStart, double[][] estimateRoots, double estimateSpot, long refreshAt)
        {
            Expiry = expiry;
            SourceDay = sourceDay;
            Cut = cut;
            _spot = spot;
            _calls = calls;
            _puts = puts;
            Profile = profile?.Ts == cut ? profile : null;
            _estimateStart = estimateStart;
            _estimateRoots = estimateRoots;
            _estimateSpot = estimateSpot;
            RefreshAt = refreshAt;
        }

        public bool HasEstimatedZeroGamma => _estimateRoots.Length > 0;
        public bool HasCalibratedEstimate => double.IsFinite(_estimateSpot);

        public double EstimatedZeroGamma(long cut, double futuresPrice, double basis,
            double sourceFuturesPrice = double.NaN, double weight = 1)
        {
            var (anchor, crossing) = EstimateComponents(cut, futuresPrice, basis, sourceFuturesPrice);
            if (!HasCalibratedEstimate) return crossing;
            if (double.IsFinite(crossing)) return anchor + weight * (crossing - anchor);
            return anchor;
        }

        public (double Anchor, double Crossing) EstimateComponents(long cut, double futuresPrice, double basis,
            double sourceFuturesPrice)
        {
            const double spotCoverage = 800;
            double origin = HasCalibratedEstimate ? _estimateSpot : _spot;
            double spot = HasCalibratedEstimate && double.IsFinite(sourceFuturesPrice)
                ? origin + futuresPrice - sourceFuturesPrice : futuresPrice - basis;
            if (!PriceFormat.Drawable(spot) || (!HasCalibratedEstimate && Math.Abs(spot - origin) > spotCoverage)
                || cut < _estimateStart)
                return (double.NaN, double.NaN);
            long minute = (cut - _estimateStart) / 60;
            if (minute >= _estimateRoots.Length) return (double.NaN, double.NaN);
            double best = double.NaN, distance = double.PositiveInfinity;
            foreach (double root in _estimateRoots[minute])
            {
                double gap = Math.Abs(root - spot);
                if (gap >= distance) continue;
                best = root;
                distance = gap;
            }
            return (spot + basis, best + basis);
        }

        public static bool TryExactClosedPrice(BarSeries bars, long time, out double price, int averageMinutes = 1)
        {
            int next = bars.FirstBarAtOrAfter(time);
            return bars.TryAverageClosedCut(next - 1, averageMinutes, out long cut, out _, out price) && cut == time;
        }

        public static string TargetDay(DateTime utc)
        {
            DateTime ny = TimeZoneInfo.ConvertTimeFromUtc(utc, NyTime.Zone);
            DateTime day = ny.Hour >= 16 ? ny.Date.AddDays(1) : ny.Date;
            while (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday)
                day = day.AddDays(1);
            return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        public static string[] RecentDays(string latest)
        {
            DateTime date = DateTime.ParseExact(latest, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var sessions = new string[5];
            sessions[0] = latest;
            for (int i = 1; i < sessions.Length; i++)
            {
                date = NyTime.PreviousWeekday(date);
                sessions[i] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            return sessions;
        }

        public int StrengthPercent(ChartLevel level)
        {
            double peak = Profile?.MaxAbs ?? 0;
            return peak > 0 ? (int)Math.Round(Math.Min(1, level.Strength / peak) * 100) : -1;
        }

        public static PremarketBrief TryParse(string json, OptionFamily family, string target)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.GetProperty("version").GetInt32() != 1
                    || root.GetProperty("state").GetString() != "ready"
                    || root.GetProperty("underlying").GetString() != family.Underlying
                    || root.GetProperty("units").GetString() != family.Units
                    || root.GetProperty("day").GetString() != target) return null;
                string expiry = root.GetProperty("expiry").GetString();
                string source = root.GetProperty("source_day").GetString();
                long cut = root.GetProperty("cut").GetInt64();
                double spot = root.GetProperty("spot").GetDouble();
                if (!DateOnly.TryParseExact(expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _)
                    || string.CompareOrdinal(expiry, target) < 0 || string.CompareOrdinal(source, target) >= 0
                    || NyTime.ToNy(cut).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != source
                    || !PriceFormat.Drawable(spot) || spot <= 0) return null;
                Window window = Window.ForDay(target);
                var (estimateStart, roots, estimateSpot) = family == OptionFamily.Ndx ? ReadEstimate(root, window, cut)
                    : (0L, Array.Empty<double[]>(), double.NaN);
                long refreshAt = root.TryGetProperty("refresh_at", out JsonElement refresh)
                    && refresh.ValueKind == JsonValueKind.Number && refresh.TryGetInt64(out long at)
                    && at >= window.Start && at <= window.Open + 60 ? at : 0;
                return new PremarketBrief(expiry, source, cut, spot, ReadLevels(root, "calls"), ReadLevels(root, "puts"),
                    LevelsParser.ReadProfile(root), estimateStart, roots, estimateSpot, refreshAt);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException
                or System.Collections.Generic.KeyNotFoundException or ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        private static (long, double[][], double) ReadEstimate(JsonElement root, Window window, long cut)
        {
            if (!root.TryGetProperty("zero_gamma_estimate", out JsonElement estimate)
                || estimate.ValueKind != JsonValueKind.Object
                || !estimate.TryGetProperty("start", out JsonElement start)
                || start.ValueKind != JsonValueKind.Number
                || !start.TryGetInt64(out long first) || first != window.Start || first <= cut
                || !estimate.TryGetProperty("roots", out JsonElement roots) || roots.ValueKind != JsonValueKind.Array
                || roots.GetArrayLength() > (window.Open - window.Start) / 60 + 1)
                return (0, Array.Empty<double[]>(), double.NaN);

            double anchor = estimate.TryGetProperty("spot", out JsonElement spot) && spot.ValueKind == JsonValueKind.Number
                && spot.TryGetDouble(out double price) && PriceFormat.Drawable(price) && price > 0 ? price : double.NaN;

            var result = new double[roots.GetArrayLength()][];
            int minute = 0;
            foreach (JsonElement row in roots.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() > 801)
                    return (0, Array.Empty<double[]>(), double.NaN);
                var candidates = new double[row.GetArrayLength()];
                int index = 0;
                foreach (JsonElement value in row.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double candidate)
                        || !PriceFormat.Drawable(candidate) || candidate <= 0)
                        return (0, Array.Empty<double[]>(), double.NaN);
                    candidates[index++] = candidate;
                }
                result[minute++] = candidates;
            }
            return (first, result, anchor);
        }

        private static Level[] ReadLevels(JsonElement root, string name)
        {
            JsonElement rows = root.GetProperty(name);
            if (rows.GetArrayLength() is < 1 or > 2) throw new FormatException("Invalid premarket levels");
            var levels = new Level[rows.GetArrayLength()];
            int i = 0;
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (row.GetArrayLength() != 2) throw new FormatException("Invalid premarket level");
                double strike = row[0].GetDouble(), strength = row[1].GetDouble();
                if (!PriceFormat.Drawable(strike) || strike <= 0 || !double.IsFinite(strength) || strength <= 0)
                    throw new FormatException("Invalid premarket values");
                levels[i++] = new Level(strike, strength);
            }
            return levels;
        }

        public string[] Lines(BarSeries bars, BasisMode mode, double manual, double gap, StoreSnapshot store = null)
        {
            return Lines(Map(bars, mode, manual, gap, store));
        }

        public double Basis(BarSeries bars, BasisMode mode, double manual, StoreSnapshot store)
        {
            if (mode == BasisMode.Manual) return manual;
            if (store != null && store.Find(Cut, Cut, out DaySnapshot day, out int row)
                && double.IsFinite(day.Basis[row])) return day.Basis[row];
            return bars.TryClosedBarPrice(Cut, out double close) ? close - _spot : double.NaN;
        }

        public NqProfileView BuildProfile(bool readable, double radius, double weakPercent)
        {
            var ranks = new HashSet<double>();
            foreach (Level level in _calls) ranks.Add(level.Strike);
            foreach (Level level in _puts) ranks.Add(level.Strike);
            return NqProfileView.Build(Profile, _spot, ranks, Cut, readable, radius, weakPercent);
        }

        public ChartLevel[] Map(BarSeries bars, BasisMode mode, double manual, double gap, StoreSnapshot store)
        {
            return Map(Basis(bars, mode, manual, store), gap);
        }

        public ChartLevel[] Map(double basis, double gap)
        {
            if (!double.IsFinite(basis)) return Array.Empty<ChartLevel>();
            var levels = new List<ChartLevel>(4);
            AddSide(levels, _calls, true, basis, gap);
            AddSide(levels, _puts, false, basis, gap);
            return levels.ToArray();
        }

        public static string[] Lines(ChartLevel[] levels)
        {
            if (levels.Length == 0) return new[] { "等待来源时点的期货价格" };
            string call = "", put = "";
            foreach (ChartLevel level in levels)
            {
                string tag = level.Label + " " + PriceFormat.Fixed2(level.Price);
                if (level.Call) call = call.Length == 0 ? tag : call + "  ·  " + tag;
                else put = put.Length == 0 ? tag : put + "  ·  " + tag;
            }
            return new[] { call, put };
        }

        private void AddSide(List<ChartLevel> view, Level[] levels, bool call, double basis, double gap)
        {
            string side = call ? "C" : "P";
            view.Add(new ChartLevel(side + "1", levels[0].Strike + basis, call, levels[0].Strength));
            if (levels.Length < 2) return;
            Level second = levels[1];
            bool closer = Math.Abs(second.Strike - _spot) < Math.Abs(levels[0].Strike - _spot);
            bool similar = (levels[0].Strength - second.Strength) / second.Strength * 100 <= gap;
            if (closer || similar) view.Add(new ChartLevel(side + "2", second.Strike + basis, call, second.Strength));
        }
    }
}
