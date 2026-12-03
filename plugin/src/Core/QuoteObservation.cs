using System;
using System.Globalization;
using System.Text.Json;

namespace TT.Atas.Core
{
    /// <summary>Informational sample observations, never an admission filter for author calculations.</summary>
    public sealed class QuoteObservation
    {
        public readonly long Ts;
        public readonly string Source;
        public readonly int Contracts, Quoted, Pairs, Recent;
        public readonly double? MedianSpreadPercent, P90AgeSeconds;

        private QuoteObservation(long ts, string source, int contracts, int quoted, int pairs, int recent,
            double? spread, double? age)
        { Ts = ts; Source = source; Contracts = contracts; Quoted = quoted; Pairs = pairs; Recent = recent; MedianSpreadPercent = spread; P90AgeSeconds = age; }

        public static QuoteObservation Read(JsonElement profile, long cut)
        {
            if (!profile.TryGetProperty("quotes", out JsonElement q) || q.ValueKind != JsonValueKind.Object
                || !q.TryGetProperty("ts", out JsonElement ts) || ts.ValueKind != JsonValueKind.Number
                || !ts.TryGetInt64(out long stamp) || stamp != cut
                || !q.TryGetProperty("source", out JsonElement src) || src.ValueKind != JsonValueKind.String) return null;
            string source = src.GetString();
            if (source != "cbbo-1m" && source != "trade-bbo") return null;
            if (!Count(q, "contracts", out int contracts) || !Count(q, "quoted", out int quoted)
                || !Count(q, "pairs", out int pairs) || !Count(q, "recent", out int recent)
                || quoted > contracts || recent > quoted || pairs > quoted / 2
                || !Metric(q, "median_spread_percent", 200, out double? spread)
                || !Metric(q, "p90_age_seconds", double.MaxValue, out double? age)) return null;
            return new QuoteObservation(stamp, source, contracts, quoted, pairs, recent, spread, age);
        }

        private static bool Count(JsonElement q, string name, out int value)
        {
            value = 0;
            return q.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number
                && e.TryGetInt32(out value) && value >= 0;
        }

        private static bool Metric(JsonElement q, string name, double max, out double? value)
        {
            value = null;
            if (!q.TryGetProperty(name, out JsonElement e) || e.ValueKind == JsonValueKind.Null) return true;
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double d) || !double.IsFinite(d) || d < 0 || d > max) return false;
            value = d; return true;
        }

        public bool SameAs(QuoteObservation other)
        { return other != null && Ts == other.Ts && Source == other.Source && Contracts == other.Contracts
            && Quoted == other.Quoted && Pairs == other.Pairs && Recent == other.Recent
            && MedianSpreadPercent == other.MedianSpreadPercent && P90AgeSeconds == other.P90AgeSeconds; }

        public static string[] Lines(QuoteObservation q)
        {
            if (q == null) return new[] { "报价观测：此切点未提供" };
            return new[] {
                (q.Source == "cbbo-1m" ? "报价 " : "成交BBO ") + q.Quoted + "/" + q.Contracts + " · 配对" + q.Pairs,
                "近2m记录 " + q.Recent + " · 价差" + Number(q.MedianSpreadPercent, "%") + " · P90 " + Number(q.P90AgeSeconds, "s")
            };
        }

        private static string Number(double? value, string unit)
        { return value.HasValue ? value.Value.ToString("0.#", CultureInfo.InvariantCulture) + unit : "—"; }
    }
}
