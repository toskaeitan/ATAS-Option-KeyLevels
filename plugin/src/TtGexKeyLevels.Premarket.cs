using System;
using System.Drawing;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private sealed record BriefState(HttpLevelsTransport Transport, string Service, string Day,
            PremarketBrief Data, DateTime NextPoll, PremarketBrief.Window Window, double Weight);
        private readonly record struct EstimatePoint(int Bar, long Cut, double Price, bool Distant);
        private sealed record BriefProjection(double Basis, PremarketBrief.ChartLevel[] Levels, string[] Lines,
            EstimatePoint[] Estimate);
        private volatile BriefState[] _briefStates = Array.Empty<BriefState>();
        private BriefState[] _briefProjectionSource;
        private BriefProjection[] _briefProjections = Array.Empty<BriefProjection>();
        private RenderFont _briefFont;
        private int _briefFontSettings = -1, _briefFontWidth = -1;
        private StoreSnapshot _briefBasisStore;
        private int _briefBasisVersion = -1, _briefBasisSettings = -1;
        private NqProfileView _briefProfileView;
        private PremarketBrief _briefProfileSource;
        private int _briefProfileSettings = -1;
        private RenderPen _briefCallPen, _briefPutPen;
        private readonly RenderPen _estimatePen = new RenderPen(Color.FromArgb(210, OvernightZeroGamma), 1f);
        private static readonly Color DistantEstimateInk = Color.FromArgb(140, OvernightZeroGamma);
        private readonly RenderPen _distantEstimatePen = new RenderPen(DistantEstimateInk, 1f);
        private int _briefPenSettings = -1;
        private static readonly string[] WaitingPremarket = { "等待上一交易日完整期权快照" };
        private bool _showPremarketLines = true;
        private bool _showNqEstimatedZeroGamma = true;
        private static readonly Lazy<NqGammaCalibration> GammaCalibration = new(() =>
            new NqGammaCalibration(Path.Combine(Path.GetDirectoryName(LicenseFilePath), "CR-OptionKeyLevels.nq-calibration.json")));

        [Display(Name = "NQ 盘前参考虚线", GroupName = GroupInsights, Order = 7,
            Description = "把近五个交易日的盘前期货价位画到各自收盘，历史标签旁的百分比以该日盘前峰值为基准。")]
        public bool ShowPremarketLines { get { return _showPremarketLines; } set { _showPremarketLines = value; Changed(); } }

        [Display(Name = "NQ 隔夜 0Γ 估算", GroupName = GroupInsights, Order = 8,
            Description = "用昨盘未到期期权和近五根已收盘分钟线估算 0Γ，按近期验证误差滚动选权重。离当前 NQ 超过 800 点时用淡金色。")]
        public bool ShowNqEstimatedZeroGamma
        {
            get => _showNqEstimatedZeroGamma;
            set { _showNqEstimatedZeroGamma = value; Changed(); }
        }

        private bool NqEstimateEnabled => _family == OptionFamily.Ndx && _showNqEstimatedZeroGamma && _showZeroGamma;

        private bool UpdatePremarket(DateTime now, string service)
        {
            HttpLevelsTransport transport = _transport;
            OptionFamily family = _family;
            if (family != OptionFamily.Ndx || transport == null || !CurrentLicense().Live) return false;
            bool profile = _showProfile;
            if (!profile && !NqEstimateEnabled && !_showPremarketLines && (!_showInsights || _insightsDetail))
                return false;

            string day = PremarketBrief.TargetDay(now);
            BriefState[] states = _briefStates;
            bool sameScope = states.Length > 0 && states[0].Transport == transport && states[0].Service == service;
            bool rolled = !sameScope || states[0].Day != day;
            if (rolled)
            {
                BriefState[] previous = sameScope ? states : Array.Empty<BriefState>();
                states = PremarketBrief.RecentDays(day).Select(d => previous.FirstOrDefault(s => s.Day == d)
                    ?? new BriefState(transport, service, d, null, now, PremarketBrief.Window.ForDay(d), 1)).ToArray();
                _briefStates = states;
            }

            NqGammaCalibration calibration = GammaCalibration.Value;
            if (TrainOpeningEstimates(states, calibration, now, _engine?.Snapshot))
            {
                states = states.Select(s => s with { Weight = calibration.Weight(s.Day) }).ToArray();
                _briefStates = states;
                rolled = true;
            }
            for (int i = 0; i < states.Length; i++)
            {
                BriefState pending = states[i];
                if (pending.Data is { RefreshAt: 0 } || now < pending.NextPoll) continue;
                if (i > 0 && !profile && !NqEstimateEnabled && !_showPremarketLines) break;
                PremarketBrief data = null;
                try { data = PremarketBrief.TryParse(transport.GetPremarket(pending.Day), family, pending.Day); }
                catch (Exception) { /* Premarket availability is independent of the live levels. */ }
                if (transport != _transport || service != _serviceUrl) return false;
                var next = (BriefState[])states.Clone();
                DateTime poll = DateTime.UtcNow.AddSeconds(15);
                if (data?.RefreshAt > 0)
                {
                    DateTime refresh = DateTimeOffset.FromUnixTimeSeconds(data.RefreshAt).UtcDateTime;
                    if (refresh > poll) poll = refresh;
                }
                next[i] = pending with { Data = data ?? pending.Data, NextPoll = poll,
                    Weight = calibration.Weight(pending.Day) };
                _briefStates = next;
                return rolled || data != null;
            }
            return rolled;
        }

        private bool TrainOpeningEstimates(BriefState[] states, NqGammaCalibration calibration, DateTime now,
            StoreSnapshot store)
        {
            if (store == null) return false;
            long epoch = new DateTimeOffset(now).ToUnixTimeSeconds();
            bool changed = false;
            foreach (BriefState state in states)
            {
                PremarketBrief brief = state.Data;
                long open = state.Window.Open;
                if (brief is not { HasCalibratedEstimate: true, RefreshAt: 0 } || epoch < open + 900
                    || calibration.HasObservation(state.Day)
                    || !PremarketBrief.TryExactClosedPrice(_bars, brief.Cut, out double prior)
                    || !PremarketBrief.TryExactClosedPrice(_bars, open, out double futures, PremarketBrief.AnchorMinutes)) continue;
                DaySnapshot session = store.Days.FirstOrDefault(d => !d.Overnight && d.Day == state.Day);
                if (session == null) continue;
                double basis = brief.Basis(_bars, _basisMode, (double)_manualBasis, store);
                var (anchor, crossing) = brief.EstimateComponents(open, futures, basis, prior);
                for (int i = 0; i < session.Ts.Length && session.Ts[i] <= open + 900; i++)
                {
                    double gamma = session.Vals[i][Col.ZeroGamma];
                    if (session.Ts[i] <= open || !PriceFormat.Drawable(gamma) || gamma <= 0) continue;
                    changed |= calibration.Observe(state.Day, anchor, crossing, gamma + session.Basis[i]);
                    break;
                }
            }
            return changed;
        }

        private void UpdateBriefProjection(BriefState[] states)
        {
            int basisVersion = _bars.Version;
            int settings = _settingsVersion;
            StoreSnapshot store = _engine?.Snapshot;
            if (states == _briefProjectionSource && store == _briefBasisStore && basisVersion == _briefBasisVersion
                && settings == _briefBasisSettings) return;
            _briefProjectionSource = states;
            _briefBasisStore = store;
            _briefBasisVersion = basisVersion;
            _briefBasisSettings = settings;
            _briefProjections = new BriefProjection[states.Length];
            for (int i = 0; i < states.Length; i++)
            {
                PremarketBrief brief = states[i].Data;
                if (brief == null) continue;
                double basis = brief.Basis(_bars, _basisMode, (double)_manualBasis, store);
                var levels = brief.Map(basis, (double)_nearRankGap);
                EstimatePoint[] estimate = NqEstimateEnabled && double.IsFinite(basis) && brief.HasEstimatedZeroGamma
                    ? BuildEstimate(states[i], basis) : Array.Empty<EstimatePoint>();
                _briefProjections[i] = new BriefProjection(basis, levels, PremarketBrief.Lines(levels), estimate);
            }
        }

        private EstimatePoint[] BuildEstimate(BriefState state, double basis)
        {
            int first = _bars.FirstBarAtOrAfter(state.Window.Start);
            int end = _bars.FirstBarAtOrAfter(state.Window.Open);
            if (first < 0 || first == end) return Array.Empty<EstimatePoint>();
            int stop = end >= 0 ? end : _bars.Count - 1;
            double prior = PremarketBrief.TryExactClosedPrice(_bars, state.Data.Cut, out double closeAtSource)
                ? closeAtSource : double.NaN;
            var points = new System.Collections.Generic.List<EstimatePoint>(Math.Min(931, Math.Max(0, stop - first)));
            for (int bar = Math.Max(0, first - 1); bar < stop; bar++)
            {
                if (!_bars.TryAverageClosedCut(bar, PremarketBrief.AnchorMinutes, out long cut, out double close, out double average)
                    || cut < state.Window.Start || cut > state.Window.Open) continue;
                double price = state.Data.EstimatedZeroGamma(cut, average, basis, prior, state.Weight);
                if (PriceFormat.Drawable(price))
                    points.Add(new EstimatePoint(bar + 1, cut, price, Math.Abs(price - close) > 800));
            }
            return points.ToArray();
        }

        private void DrawPremarket(RenderContext context, Rectangle region, bool sessionProfile)
        {
            if (_family != OptionFamily.Ndx) return;
            bool liveEdge = LastVisibleBarNumber >= _bars.Count - 1;
            bool panel = liveEdge && _showInsights && !_insightsDetail && region.Width >= 200 && region.Height >= 120;
            bool profile = _showProfile && !sessionProfile;
            if (!panel && !profile && !NqEstimateEnabled && !_showPremarketLines) return;
            BriefState[] states = _briefStates;
            if (states.Length > 0 && (states[0].Transport != _transport || states[0].Service != _serviceUrl))
                states = Array.Empty<BriefState>();
            UpdateBriefProjection(states);

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long asOf = liveEdge ? now : _bars.LastTimeAt(LastVisibleBarNumber);
            PremarketBrief brief = null;
            BriefProjection current = null;
            for (int i = states.Length - 1; i >= 0; i--)
            {
                BriefState state = states[i];
                BriefProjection projection = _briefProjections[i];
                if (i == 0 && now < state.Window.Close)
                {
                    brief = state.Data;
                    current = projection;
                }
                if (projection == null || now < state.Window.Start) continue;
                if (profile && state.Data.Profile?.MaxAbs > 0 && double.IsFinite(projection.Basis)
                    && asOf >= state.Window.Start && asOf < (liveEdge && i == 0 ? state.Window.Close : state.Window.Open))
                    DrawNqPremarketProfile(context, region, state.Data, projection.Basis,
                        i > 0 ? state.Day.Substring(5) : "来源 " + state.Data.SourceDay.Substring(5));
                if (_showPremarketLines)
                    DrawPremarketLines(context, region, state, projection, i != 0);
                if (projection.Estimate.Length > 0)
                    DrawEstimatedZeroGamma(context, region, projection.Estimate);
            }
            if (!panel) return;
            const string title = "NQ 盘前简报";
            string caption = brief == null ? "" : "到期 " + brief.Expiry.Substring(5);
            string[] lines = current?.Lines ?? WaitingPremarket;
            string source = brief == null ? "" : "来源 " + brief.SourceDay.Substring(5) + " 美股盘";
            int settings = _settingsVersion;
            int width = Math.Min(_insightsWidth, region.Width - 24);
            if (_briefFont == null || _briefFontSettings != settings || _briefFontWidth != width)
            {
                _briefFontSettings = settings;
                _briefFontWidth = width;
                float size = (float)_insightsFontSize;
                do
                {
                    _briefFont = new RenderFont(_fontFamily, size);
                    if (context.MeasureString("C1 99999.99  ·  C2 99999.99", _briefFont).Width <= width - 24) break;
                    size -= 0.5f;
                } while (size >= 9);
            }
            RenderFont font = _briefFont;
            int line = Math.Max(19, context.MeasureString("盘前 Ag", font).Height + 4);
            int header = line + 20;
            int height = Math.Min(region.Height - 24,
                _insightsDrag.Collapsed ? header : header + line * (lines.Length + (brief == null ? 0 : 1)) + 8);
            bool right = _insightsCorner == StatusCorner.TopRight || _insightsCorner == StatusCorner.BottomRight;
            bool bottom = _insightsCorner == StatusCorner.BottomLeft || _insightsCorner == StatusCorner.BottomRight;
            Rectangle box = PanelDrag.Place(region, width, height, right, bottom, _insightsOffsetX, _insightsOffsetY);
            _insightsDrag.Bind(region, box, header);
            bool light = DetectLight();
            int alpha = _insightsOpacity * 255 / 100;
            Color bg = light ? Color.FromArgb(alpha, 242, 244, 247) : Color.FromArgb(alpha, 25, 30, 39);
            Color ink = light ? Color.FromArgb(255, 36, 44, 56) : Color.FromArgb(255, 223, 230, 239);
            Color faint = light ? Color.FromArgb(255, 83, 95, 108) : Color.FromArgb(255, 160, 173, 189);
            context.FillRectangle(bg, box);
            context.SetClip(box);
            DrawInsightHeader(context, box, font, title, caption, ink, faint);
            if (!_insightsDrag.Collapsed)
            {
                int y = box.Top + header;
                foreach (string text in lines)
                {
                    context.DrawString(text, font, ink, box.Left + 12, y);
                    y += line;
                }
                if (brief != null)
                    context.DrawString(source, font, faint, box.Left + 12, y);
            }
            context.SetClip(region);
        }

        private void DrawEstimatedZeroGamma(RenderContext context, Rectangle region, EstimatePoint[] points)
        {
            var chart = ChartInfo.PriceChartContainer;
            if (chart == null || _smallFont == null) return;
            int firstVisible = FirstVisibleBarNumber, lastVisible = LastVisibleBarNumber;
            int previousX = 0, previousY = 0, labelX = 0, labelY = 0;
            EstimatePoint previous = default, last = default;
            foreach (EstimatePoint point in points)
            {
                if (point.Bar < firstVisible - 1) continue;
                if (point.Bar > lastVisible) break;
                int x = chart.GetXByBar(point.Bar, true);
                int y = chart.GetYByPrice((decimal)point.Price, false);
                if (previous.Cut != 0 && point.Bar == previous.Bar + 1 && x >= previousX)
                {
                    int left = Math.Max(previousX, region.Left), right = Math.Min(x, region.Right);
                    RenderPen pen = previous.Distant || point.Distant ? _distantEstimatePen : _estimatePen;
                    if (x == previousX && left == right && y != previousY)
                        context.DrawLine(pen, x, previousY, x, y);
                    else if (left < right)
                    {
                        double slope = (y - previousY) / (double)(x - previousX);
                        int y0 = previousY + (int)Math.Round(slope * (left - previousX));
                        int y1 = previousY + (int)Math.Round(slope * (right - previousX));
                        context.DrawLine(pen, left, y0, right, y1);
                    }
                }
                if (x >= region.Left && x < region.Right && y >= region.Top && y < region.Bottom)
                {
                    last = point;
                    labelX = x;
                    labelY = y;
                }
                previous = point;
                previousX = x;
                previousY = y;
            }
            if (last.Cut != 0)
            {
                string label = "0Γ 估算 " + PriceFormat.Fixed2(last.Price);
                int width = context.MeasureString(label, _smallFont).Width;
                int x = Math.Clamp(labelX - width - 7, region.Left, Math.Max(region.Left, region.Right - width));
                context.DrawString(label, _smallFont, last.Distant ? DistantEstimateInk : OvernightZeroGamma,
                    x, Math.Max(region.Top, labelY - 16));
            }
        }

        private void DrawNqPremarketProfile(RenderContext context, Rectangle region, PremarketBrief brief, double basis, string session)
        {
            var price = ChartInfo.PriceChartContainer;
            int right = region.Right - Math.Max(48, _priceBoxWidth) - 2;
            int width = right - region.Left;
            if (price == null || width < 210) return;
            if (brief != _briefProfileSource || _briefProfileSettings != _settingsVersion)
            {
                _briefProfileSource = brief;
                _briefProfileSettings = _settingsVersion;
                _briefProfileView = brief.BuildProfile(_nqReadable, _nqRadius, (double)NqWeakPercent);
            }
            DrawNqProfileBands(context, price, _briefProfileView, brief.Profile.MaxAbs, basis,
                right, region.Top, region.Bottom, width, "盘前 Vol GEX · " + session, true);
        }

        private void DrawPremarketLines(RenderContext context, Rectangle region, BriefState state,
            BriefProjection projection, bool historical)
        {
            if (projection.Levels.Length == 0 || _smallFont == null) return;
            var price = ChartInfo.PriceChartContainer;
            int start = _bars.FirstBarAtOrAfter(state.Window.Start);
            int end = _bars.FirstBarAtOrAfter(state.Window.Close);
            if (price == null || start < 0 || start > LastVisibleBarNumber
                || (end >= 0 && (end == start || end <= FirstVisibleBarNumber))) return;
            int left = start <= FirstVisibleBarNumber ? region.Left : Math.Max(region.Left, price.GetXByBar(start, true));
            int right = region.Right - Math.Max(48, _priceBoxWidth) - 2;
            if (end >= 0 && end <= LastVisibleBarNumber)
                right = Math.Min(right, price.GetXByBar(end, true));
            if (right <= left + 4) return;
            if (_briefPenSettings != _settingsVersion)
            {
                _briefPenSettings = _settingsVersion;
                _briefCallPen = DashedPen(Color.FromArgb(175, OvernightCall), 8f, 5f);
                _briefPutPen = DashedPen(Color.FromArgb(175, OvernightPut), 8f, 5f);
            }
            foreach (PremarketBrief.ChartLevel level in projection.Levels)
            {
                if (!PriceFormat.Drawable(level.Price)) continue;
                int y = price.GetYByPrice((decimal)level.Price, false);
                if (y < region.Top || y >= region.Bottom) continue;
                context.DrawLine(level.Call ? _briefCallPen : _briefPutPen, left, y, right, y);
                string label = "盘前 " + level.Label + " " + PriceFormat.Fixed2(level.Price);
                if (historical)
                {
                    int strength = state.Data.StrengthPercent(level);
                    label = state.Day.Substring(5) + " " + label + (strength >= 0 ? " · " + strength + "%" : "");
                }
                int labelWidth = context.MeasureString(label, _smallFont).Width;
                if (labelWidth + 10 <= right - left)
                    context.DrawString(label, _smallFont, level.Call ? OvernightCall : OvernightPut,
                        right - labelWidth - 7, Math.Max(region.Top, y - 17));
            }
        }
    }
}
