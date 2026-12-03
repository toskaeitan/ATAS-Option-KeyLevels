using System;

namespace TT.Atas.Core
{
    /// <summary>Fixed source identity, independent of user-editable URLs and instrument prefixes.</summary>
    public sealed class OptionFamily
    {
        public const string SpxServiceUrl = "http://127.0.0.1:47615";
        public const string NdxServiceUrl = "http://127.0.0.1:47616";
        public static readonly OptionFamily Spx = new OptionFamily("SPXW", "SPX index points", "ES,MES,SPX");
        public static readonly OptionFamily Ndx = new OptionFamily("NDXP", "NDX index points", "NQ,MNQ,NDX");
        public readonly string Underlying, Units, Prefixes;
        private readonly string[] _prefixes;
        private OptionFamily(string underlying, string units, string prefixes)
        {
            Underlying = underlying; Units = units; Prefixes = prefixes;
            _prefixes = prefixes.Split(',');
        }

        public static OptionFamily For(string underlying)
        {
            if (underlying == "SPXW") return Spx;
            if (underlying == "NDXP") return Ndx;
            throw new ArgumentException("unsupported option family");
        }

        public static OptionFamily ForInstrument(string instrument)
        {
            if (Spx.AllowsInstrument(instrument)) return Spx;
            if (Ndx.AllowsInstrument(instrument)) return Ndx;
            return null;
        }

        public static string NormalizeLocalDefault(string value)
        {
            string url = (value ?? "").Trim();
            string candidate = url.TrimEnd('/');
            return candidate == SpxServiceUrl || candidate == NdxServiceUrl ? "" : url;
        }

        public string ResolveServiceUrl(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? (this == Ndx ? NdxServiceUrl : SpxServiceUrl) : value.Trim();
        }

        public void Validate(LevelsResponse response)
        {
            bool legacy = this == Spx && response.Underlying.Length == 0;
            if ((!legacy && response.Underlying != Underlying)
                || (!legacy && response.Units != Units)
                || (legacy && response.Units.Length > 0 && response.Units != Units))
                throw new FormatException("期权数据品种不符：需要 " + Underlying + " / " + Units);
        }

        public bool AllowsInstrument(string name)
        {
            ReadOnlySpan<char> symbol = name.AsSpan().Trim();
            while (!symbol.IsEmpty && (symbol[0] == '#' || symbol[0] == '@')) symbol = symbol[1..];
            foreach (string prefix in _prefixes)
                if (symbol.StartsWith(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
