// Optional side analysis and display; the author levels and draw coordinates are unchanged.
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Threading;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private const string GroupInsights = "6 · 关键位洞察（原算法保留）";
        private bool _showInsights = true, _showStrength = true, _showChanges = true;
        private bool _insightsDetail;
        private StatusCorner _insightsCorner = StatusCorner.TopLeft;
        private int _insightsWidth = 420, _insightsOffsetX, _insightsOffsetY = 220, _insightsOpacity = 60;
        private decimal _insightsFontSize = 11.5m;
        private double _nearRankGap = 5;
        private bool _debounceRankSwitches = true;
        private int _rankConfirmCuts = 2;
        private int _historyRankConfirmMinutes = 5;
        private volatile string _insightInstrument = "";
        private volatile bool _minuteStudy;
        private string _profileIdentity;
        private readonly List<ObservationRecord> _recentProfiles = new List<ObservationRecord>();
        private StoreSnapshot _analyzedStore;
        private string _rankIdentity;
        private RankEvidenceLedger _rankEvidence = new RankEvidenceLedger();
        private bool _analyzedDebounce;
        private double _analyzedThreshold = double.NaN;
        private int _analyzedConfirmCuts;
        private int _analyzedHistoryMinutes;
        private volatile InsightData _insightData;
        private long _panelCut = -1;
        private DaySnapshot _panelDay;
        private InsightData _panelData;
        private int _panelRow = -1, _panelSettings = -1, _panelWidth;
        private RenderFont _insightFont;
        private string[] _panelLines = Array.Empty<string>();
        private int _panelLineHeight;

        private sealed class InsightData
        {
            public readonly ObservationRecord[] Records;
            public readonly string Error;
            public readonly FilteredRankDay[] Filtered;
            public readonly bool Debounce;
            public readonly double Threshold;
            public readonly int ConfirmCuts, HistoryMinutes;
            public readonly RankChartFrame Chart;
            public readonly string Service, Instrument;
            public readonly int BarsEpoch;
            public InsightData(ObservationRecord[] records, string error, FilteredRankDay[] filtered, bool debounce, double threshold,
                int confirmCuts, int historyMinutes, StoreSnapshot source, string service, string instrument, int barsEpoch)
            {
                Records = records; Error = error; Filtered = filtered; Debounce = debounce; Threshold = threshold; ConfirmCuts = confirmCuts;
                HistoryMinutes = historyMinutes;
                Chart = debounce ? new RankChartFrame(filtered, source) : null;
                Service = service; Instrument = instrument; BarsEpoch = barsEpoch;
            }
        }

        [Display(Name = "显示盘前简报", GroupName = GroupInsights, Order = 0)]
        public bool ShowInsights { get { return _showInsights; } set { _showInsights = value; Changed(); } }
        [Display(Name = "强度差距", GroupName = GroupInsights, Order = 1, Description = "比较同一分钟C1/C2、P1/P2的Vol GEX绝对值，领先比例以第二名为分母。")]
        public bool ShowStrengthGap { get { return _showStrength; } set { _showStrength = value; Changed(); } }
        [Display(Name = "关键位变化说明", GroupName = GroupInsights, Order = 2, Description = "区分期权执行价换位与图表基差移动；成交/Gamma分项未提供时不猜测原因。")]
        public bool ShowLevelChanges { get { return _showChanges; } set { _showChanges = value; Changed(); } }
        [Display(Name = "显示诊断详情", GroupName = GroupInsights, Order = 5,
            Description = "开启时查看原关键位诊断、强度及换位，关闭时显示盘前简报。")]
        public bool InsightsDetail { get { return _insightsDetail; } set { _insightsDetail = value; Changed(); } }
        [Display(Name = "面板位置", GroupName = GroupInsights, Order = 10)]
        public StatusCorner InsightsCorner { get { return _insightsCorner; } set { _insightsCorner = value; Changed(); } }
        [Range(280, 800)]
        [Display(Name = "面板宽度", GroupName = GroupInsights, Order = 11)]
        public int InsightsWidth { get { return _insightsWidth; } set { _insightsWidth = Clamp(value, 280, 800); Changed(); } }
        [Range(0, 10000)]
        [Display(Name = "面板垂直偏移", GroupName = GroupInsights, Order = 12)]
        public int InsightsOffsetY { get { return _insightsOffsetY; } set { _insightsOffsetY = Clamp(value, 0, 10000); Changed(); } }
        [Range(0, 10000)]
        [Display(Name = "面板水平偏移", GroupName = GroupInsights, Order = 14)]
        public int InsightsOffsetX { get { return _insightsOffsetX; } set { _insightsOffsetX = Clamp(value, 0, 10000); Changed(); } }
        [Range(15, 100)]
        [Display(Name = "面板不透明度（%）", GroupName = GroupInsights, Order = 15, Description = "默认60%；数值越低越透明。按住面板标题可直接拖动。")]
        public int InsightsOpacity { get { return _insightsOpacity; } set { _insightsOpacity = Clamp(value, 15, 100); Changed(); } }
        [Range(0, 50)]
        [Display(Name = "排名差距阈值（%）", GroupName = GroupInsights, Order = 16,
            Description = "差距低于阈值时标黄；防抖确认要求连续切点均严格高于此阈值。只过滤显示，不改变作者排名。")]
        public decimal NearRankGap { get { return (decimal)Volatile.Read(ref _nearRankGap); } set { Volatile.Write(ref _nearRankGap, (double)(value < 0 ? 0 : value > 50 ? 50 : value)); Changed(); } }
        [Display(Name = "换位显示防抖", GroupName = GroupInsights, Order = 17,
            Description = "同步过滤主图C1/P1轨迹、价格标签及换位标记。实时需强度和连续切点确认；历史缺分布只标≈。作者原始计算和排名保持。")]
        public bool DebounceRankSwitches { get { return _debounceRankSwitches; } set { _debounceRankSwitches = value; Changed(); } }
        [Range(1, 10)]
        [Display(Name = "确认连续分钟切点", GroupName = GroupInsights, Order = 18,
            Description = "默认2：第一切点仅候选，下一分钟再次满足才确认。缺口、换回、差距不足均重新计数。")]
        public int RankConfirmCuts { get { return _rankConfirmCuts; } set { _rankConfirmCuts = Clamp(value, 1, 10); Changed(); } }
        [Range(1, 30)]
        [Display(Name = "历史缺强度确认（分钟）", GroupName = GroupInsights, Order = 19,
            Description = "默认5分钟：缺完整强度的历史候选需连续稳定满5分钟（6个切点）；任一切点缺强度均用此规则，只标≈。可调1–30，且不短于正常切点要求。增加此值会延后历史换位显示，作者计算保持。")]
        public int HistoryRankConfirmMinutes { get { return _historyRankConfirmMinutes; } set { _historyRankConfirmMinutes = Clamp(value, 1, 30); Changed(); } }
        [Range(9, 20)]
        [Display(Name = "面板字号", GroupName = GroupInsights, Order = 13,
            Description = "图形模式会在窄面板中自动缩小字号，避免价格和样本数重叠。")]
        public decimal InsightsFontSize { get { return _insightsFontSize; } set { _insightsFontSize = value < 9 ? 9 : value > 20 ? 20 : value; Changed(); } }

        // Called only by the existing serial background worker; never HTTP/disk/analysis on a draw callback.
        private bool UpdateInsights(LevelsEngine engine, string service, string instrument, int barsEpoch)
        {
            if (!ReferenceEquals(engine, _engine) || service != _serviceUrl
                || instrument != _insightInstrument || barsEpoch != _bars.Epoch) return false;
            StoreSnapshot store = engine.Snapshot;
            if (store.Days.Length == 0 || instrument.Length == 0) return false;
            string identity = service + "|" + instrument + "|" + _candleTimeOffsetHours
                + "|" + _basisMode + "|" + _manualBasis;
            if (identity != _profileIdentity)
            {
                _profileIdentity = identity; _recentProfiles.Clear(); _analyzedStore = null;
            }
            double threshold = Volatile.Read(ref _nearRankGap);
            bool debounce = _debounceRankSwitches;
            int confirmCuts = _rankConfirmCuts;
            int historyMinutes = _historyRankConfirmMinutes;
            bool configChanged = threshold != _analyzedThreshold || debounce != _analyzedDebounce || confirmCuts != _analyzedConfirmCuts
                || historyMinutes != _analyzedHistoryMinutes;
            if (ReferenceEquals(store, _analyzedStore) && !configChanged) return false;
            string rankIdentity = service + "|" + instrument;
            if (_rankIdentity != rankIdentity) { _rankIdentity = rankIdentity; _rankEvidence = new RankEvidenceLedger(); }
            _rankEvidence.Observe(store);
            foreach (DaySnapshot day in store.Days)
            {
                ProfileData profile = day.Profile;
                if (profile == null) continue;
                int row = Array.BinarySearch(day.Ts, profile.Ts);
                if (row < 0) continue;
                _recentProfiles.RemoveAll(r => r.Day == day.Day && r.Ts == profile.Ts);
                _recentProfiles.Add(new ObservationRecord { Day = day.Day, Ts = profile.Ts, Epoch = day.Epoch,
                    Row = (double[])day.Vals[row].Clone(), Profile = profile });
            }
            _recentProfiles.Sort((a, b) => a.Ts.CompareTo(b.Ts));
            if (_recentProfiles.Count > 32) _recentProfiles.RemoveRange(0, _recentProfiles.Count - 32);
            var filtered = new FilteredRankDay[debounce ? store.Days.Length : 0];
            for (int i = 0; i < filtered.Length; i++)
            {
                DaySnapshot day = store.Days[i];
                filtered[i] = RankSwitchFilter.Build(day, _rankEvidence.For(day), threshold, confirmCuts, _rankEvidence.LiveStart(day), historyMinutes);
            }
            var next = new InsightData(_recentProfiles.ToArray(), "", filtered, debounce, threshold, confirmCuts, historyMinutes,
                store, service, instrument, barsEpoch);
            if (!ReferenceEquals(engine, _engine) || service != _serviceUrl
                || instrument != _insightInstrument || barsEpoch != _bars.Epoch) return false;
            _analyzedStore = store;
            _analyzedDebounce = debounce; _analyzedThreshold = threshold; _analyzedConfirmCuts = confirmCuts;
            _analyzedHistoryMinutes = historyMinutes;
            _insightData = next;
            return true;
        }

        private void DrawInsights(RenderContext context, Rectangle region, DaySnapshot day, int row, long asOf, InsightData data)
        {
            if (!_showInsights || !_insightsDetail || region.Width < 200 || region.Height < 180) return;
            int width = Math.Min(_insightsWidth, region.Width - 24);
            int settings = _settingsVersion;
            // The forming bar ticks do not change the report: cache at the completed service cut.
            asOf = Math.Min(asOf, day.Ts[row]);
            if (!ReferenceEquals(day, _panelDay) || !ReferenceEquals(data, _panelData)
                || row != _panelRow || asOf != _panelCut || settings != _panelSettings || width != _panelWidth)
            {
                _panelDay = day; _panelData = data; _panelRow = row; _panelCut = asOf; _panelSettings = settings; _panelWidth = width;
                _insightFont = new RenderFont(_fontFamily, (float)_insightsFontSize);
                _panelLineHeight = context.MeasureString("关键位 Ag", _insightFont).Height + 4;
                string[] raw = InsightsText.Build(day, row, asOf, ReactionStudy.Empty,
                    data != null ? data.Records : Array.Empty<ObservationRecord>(), data != null ? data.Error : "分析准备中",
                    _showStrength, _showChanges, false, false, _insightsDetail);
                var lines = new List<string>();
                FilteredRankDay view = FindFiltered(day, data);
                if (_debounceRankSwitches)
                {
                    lines.Add("主图C1/P1防抖 " + Volatile.Read(ref _nearRankGap) + "% / " + _rankConfirmCuts + "切点 · 缺强度" + _historyRankConfirmMinutes + "m");
                    lines.Add(view == null ? "等待防抖同步" : "C1 " + FilterCaption(view.Call[row], day, row) + " · P1 " + FilterCaption(view.Put[row], day, row, Col.P1));
                    lines.Add("以下强度/变化来自作者原始排名；≈仅验证持续，✓同时验证强度。");
                }
                lines.AddRange(raw);
                if (NqQuotePanel)
                {
                    ProfileData profile = VisualProfile(day, row, data);
                    lines.AddRange(QuoteObservation.Lines(profile == null ? null : profile.Quotes));
                    lines.Add("报价记录年龄≠失效；近2m为采样更新，不是丢包率。");
                }
                var wrapped = new List<string>();
                foreach (string text in lines)
                {
                    string rest = text;
                    while (context.MeasureString(rest, _insightFont).Width > width - 24 && rest.Length > 1)
                    {
                        int lo = 1, hi = rest.Length, fit = 1;
                        while (lo <= hi)
                        {
                            int mid = (lo + hi) / 2;
                            if (context.MeasureString(rest.Substring(0, mid), _insightFont).Width <= width - 24) { fit = mid; lo = mid + 1; }
                            else hi = mid - 1;
                        }
                        wrapped.Add(rest.Substring(0, fit)); rest = rest.Substring(fit);
                    }
                    wrapped.Add(rest);
                }
                _panelLines = wrapped.ToArray();
            }
            int headerHeight = _panelLineHeight + 20;
            int height = Math.Min(region.Height - 24, _insightsDrag.Collapsed ? headerHeight
                : _panelLines.Length * _panelLineHeight + headerHeight + 10);
            bool right = _insightsCorner == StatusCorner.TopRight || _insightsCorner == StatusCorner.BottomRight;
            bool bottom = _insightsCorner == StatusCorner.BottomLeft || _insightsCorner == StatusCorner.BottomRight;
            Rectangle box = PanelDrag.Place(region, width, height, right, bottom, _insightsOffsetX, _insightsOffsetY);
            int x = box.X, y = box.Y;
            _insightsDrag.Bind(region, box, headerHeight);
            bool light = DetectLight();
            int alpha = _insightsOpacity * 255 / 100;
            Color background = light ? Color.FromArgb(alpha, 242, 244, 247) : Color.FromArgb(alpha, 25, 30, 39);
            Color foreground = light ? Color.FromArgb(255, 36, 44, 56) : Color.FromArgb(255, 223, 230, 239);
            Color accent = light ? Color.FromArgb(255, 22, 99, 116) : Color.FromArgb(255, 107, 204, 218);
            context.FillRectangle(background, new Rectangle(x, y, width, height));
            context.SetClip(box);
            DrawInsightHeader(context, box, _insightFont, "关键位诊断", SnapshotPresentation.Caption(day, asOf), foreground, accent);
            if (_insightsDrag.Collapsed) { context.SetClip(region); return; }
            int count = Math.Min(_panelLines.Length, Math.Max(0, (height - headerHeight - 10) / _panelLineHeight));
            for (int i = 0; i < count; i++)
                context.DrawString(i == count - 1 && count < _panelLines.Length ? "更多内容：扩大图表或关闭详细展示" : _panelLines[i],
                    _insightFont, i == 0 || _panelLines[i] == "最近变化" || _panelLines[i].StartsWith("历史验证", StringComparison.Ordinal) ? accent : foreground,
                    x + 12, y + headerHeight + i * _panelLineHeight);
            context.SetClip(region);
        }

        private void DrawInsightHeader(RenderContext context, Rectangle box, RenderFont font,
            string title, string caption, Color ink, Color faint)
        {
            int x = box.Left, y = box.Top + 10;
            for (int dot = 0; dot < 3; dot++)
            {
                context.FillRectangle(faint, new Rectangle(x + 12, y + 4 + dot * 4, 2, 2));
                context.FillRectangle(faint, new Rectangle(x + 16, y + 4 + dot * 4, 2, 2));
            }
            context.DrawString(title, font, ink, x + 26, y);
            Rectangle button = _insightsDrag.ToggleButton;
            int captionX = button.Left - 8 - context.MeasureString(caption, font).Width;
            if (captionX >= x + 34 + context.MeasureString(title, font).Width)
                context.DrawString(caption, font, faint, captionX, y);
            context.FillRectangle(Color.FromArgb(35, ink), button);
            int cx = button.Left + button.Width / 2, cy = button.Top + button.Height / 2;
            context.FillRectangle(ink, new Rectangle(cx - 5, cy - 1, 10, 2));
            if (_insightsDrag.Collapsed) context.FillRectangle(ink, new Rectangle(cx - 1, cy - 5, 2, 10));
        }
    }
}
