using System;
using System.Drawing;
using System.Threading;
using ATAS.Indicators;
using OFT.Rendering.Context;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private bool _nqReadable = true, _nqQuotes = true;
        private int _nqRadius = 400;
        private double _nqWeakPercent = 1;
        private ProfileData _nqProfileSource;
        private double[] _nqProfileRow, _nqProfileHeld;
        private int _nqProfileSettings = -1;
        private NqProfileView _nqProfileView;

        protected bool NqReadable { get { return _nqReadable; } set { _nqReadable = value; Changed(); } }
        protected int NqRadius { get { return _nqRadius; } set { _nqRadius = Clamp(value, 100, 2000); Changed(); } }
        protected decimal NqWeakPercent { get { return (decimal)Volatile.Read(ref _nqWeakPercent); }
            set { Volatile.Write(ref _nqWeakPercent, (double)Math.Clamp(value, 0, 10)); Changed(); } }
        protected bool NqQuotes { get { return _nqQuotes; } set { _nqQuotes = value; Changed(); } }
        private bool NqQuotePanel { get { return _family == OptionFamily.Ndx && _nqQuotes; } }

        private void DrawNqProfile(RenderContext context, IChartContainer price, DaySnapshot day, DaySnapshot shown, int row,
            int plotRight, int plotTop, int plotBottom, int pw)
        {
            ProfileData profile = day.Profile;
            if (profile == null || profile.Ts != day.Ts[row] || !(profile.MaxAbs > 0) || !double.IsFinite(day.Basis[row])) return;
            double[] raw = day.Vals[row], held = shown == null ? null : shown.Vals[row];
            if (!ReferenceEquals(profile, _nqProfileSource) || !ReferenceEquals(raw, _nqProfileRow)
                || !ReferenceEquals(held, _nqProfileHeld) || _nqProfileSettings != _settingsVersion)
            {
                _nqProfileSource = profile; _nqProfileRow = raw; _nqProfileHeld = held; _nqProfileSettings = _settingsVersion;
                _nqProfileView = NqProfileView.Build(profile, raw, held, day.Ts[row], true, _nqRadius, Volatile.Read(ref _nqWeakPercent));
            }
            DrawNqProfileBands(context, price, _nqProfileView, profile.MaxAbs, day.Basis[row],
                plotRight, plotTop, plotBottom, pw, "Vol GEX · NQ ±" + _nqRadius, false);
        }

        private void DrawNqProfileBands(RenderContext context, IChartContainer price, NqProfileView view,
            double peak, double basis, int plotRight, int plotTop, int plotBottom, int pw, string label, bool premarket)
        {
            double maxW = Math.Min(110, pw * .16);
            int anchor = plotRight - 104;
            foreach (ProfileBand band in view.Bars)
            {
                double p = band.Strike + basis;
                if (!PriceFormat.Drawable(p) || !PriceFormat.Drawable(p + band.HeightPoints / 2)) continue;
                int y = price.GetYByPrice((decimal)p, false);
                if (y < plotTop || y > plotBottom) continue;
                int height = Math.Clamp(Math.Abs(price.GetYByPrice((decimal)(p + band.HeightPoints / 2), false)
                    - price.GetYByPrice((decimal)(p - band.HeightPoints / 2), false)), 2, 16);
                int width = (int)Math.Round(Math.Abs(band.Value) / peak * maxW);
                if (band.Value == 0) continue;
                width = Math.Max(1, width); // retain faint nonzero buckets and held ranks at this zoom
                Color color = band.Value >= 0 ? ProfileCall : ProfilePut;
                if (band.Weak) color = Color.FromArgb(35, color);
                else if (premarket) color = Color.FromArgb(105, color);
                context.FillRectangle(color,
                    new Rectangle(anchor - width, y - height / 2, width, height));
            }
            Size caption = context.MeasureString(label, _captionFont);
            context.DrawString(label, _captionFont, Muted, anchor - (int)maxW - 6 - caption.Width, plotTop + 9 - caption.Height / 2);
        }
    }
}
