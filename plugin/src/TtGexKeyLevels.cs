// CR option key levels — ATAS X (macOS, Avalonia/.NET 10) custom indicator.
// Draws option key levels fetched from the local key-level engine on the price chart, styled after the
// "ES 关键位季度图册" page (tools/opra_gex/quarter_trails_template.html, drawChart).
// Research annotation only: no order, trading or account API is used anywhere in this assembly.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Threading;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using TT.Atas.Core;

namespace TT.Atas
{
    public enum StatusCorner
    {
        [Display(Name = "左上")] TopLeft = 0,
        [Display(Name = "右上")] TopRight = 1,
        [Display(Name = "左下")] BottomLeft = 2,
        [Display(Name = "右下")] BottomRight = 3,
    }

    public enum ChartTheme
    {
        [Display(Name = "自动（按图表背景）")] Auto = 0,
        [Display(Name = "深色")] Dark = 1,
        [Display(Name = "浅色")] Light = 2,
    }

    public enum TrailStyle
    {
        [Display(Name = "热力痕迹")] Heat = 0,
        [Display(Name = "细线")] Lines = 1,
    }

    [DisplayName("CR option key levels")]
    [Category("TT")]
    [Description(Tagline)]
    [Display(Name = "CR option key levels", Description = Tagline)]
    public partial class TtGexKeyLevels : Indicator
    {
        public const string Tagline = "OPRA 自算关键位 → 图表价格 · 研究注记 · 非 Hermes 数值";

        private const string GroupConn = "1 · 连接";
        private const string GroupBasis = "2 · 基差 (期权指数 → 图表价格)";
        private const string GroupTrails = "3 · 轨迹";
        private const string GroupLabels = "4 · 右侧标签 / EM / 分布";
        private const string GroupStatus = "5 · 状态与字体";
        private const int MaxVisibleBars = 20000;
        private const int MaxSpans = 64;
        private const long EpochTicks = 621355968000000000L;

        // ---- shared state (each object is internally thread-safe) ----
        private readonly BarSeries _bars = new BarSeries();
        private readonly PriceRing _ring = new PriceRing();
        private readonly object _lifeLock = new object();
        private volatile OptionFamily _family;
        private HttpLevelsTransport _transport;
        private volatile LevelsEngine _engine;
        private Timer _timer;
        private int _stepping;
        private volatile bool _disposed;
        private volatile string _renderError;
        private int _settingsVersion;

        // ---- render-thread-only buffers (reused; no per-frame allocation) ----
        private long[] _bStart = new long[512];
        private long[] _bEnd = new long[512];
        private long[] _bLast = new long[512];
        private int[] _bX = new int[512]; // left edge of each visible bar
        private int[] _bRow = new int[512];
        private int[] _bRankRow = new int[512];
        private DaySnapshot[] _bDay = new DaySnapshot[512];
        private readonly DaySnapshot[] _spanDay = new DaySnapshot[MaxSpans];
        private readonly int[] _spanI0 = new int[MaxSpans];
        private readonly int[] _spanI1 = new int[MaxSpans];
        private int _cacheVersion = -1;
        private RenderFont _tagFont, _emFont, _captionFont, _smallFont;
        private int _tagTextHeight, _priceBoxWidth, _emTextHeight;
        private static readonly Color OvernightCall = Color.FromArgb(45, 212, 191);
        private static readonly Color OvernightPut = Color.FromArgb(251, 113, 133);
        private static readonly Color OvernightZeroGamma = Color.FromArgb(250, 204, 88);

        private sealed class TrailPalette
        {
            public readonly Color[] KindColors = new Color[Kinds.Count];
            public readonly RenderPen[] LinePens = new RenderPen[Kinds.Count];
            public readonly RenderPen[] GuidePens = new RenderPen[Kinds.Count];
            public readonly TagOptions Tags = new TagOptions();
            public readonly Color[] HeatColors = new Color[Kinds.Count * (Heat.MaxBucket + 1) * Heat.Layers];
            public readonly RenderPen[] ZeroGammaHeatPens = new RenderPen[Heat.MaxBucket + 1];
        }

        private readonly TrailPalette _regularPalette = new TrailPalette();
        private readonly TrailPalette _overnightPalette = new TrailPalette();
        private TrailPalette Palette(DaySnapshot day) => day.Overnight ? _overnightPalette : _regularPalette;
        private readonly bool[] _kindShown = new bool[Kinds.Count];
        private RenderPen _emHighPen, _emLowPen;
        private readonly Dictionary<int, RenderPen> _borderPens = new Dictionary<int, RenderPen>();
        private readonly double[] _layerAlpha = new double[Heat.Layers];
        private readonly int[] _trailWidths = new int[Kinds.Count];
        private readonly int[] _layerHeight = new int[Kinds.Count * Heat.Layers];
        private int _heatKey = -1;
        // Right-edge tags of the snapshot row (rebuilt only when the row, the settings or SPOT change).
        private List<Tag> _tags = new List<Tag>();
        private readonly List<Tag> _visibleTags = new List<Tag>(24);
        private DaySnapshot _tagDay;
        private int _tagRow = -1, _tagVersion = -1;
        private double _tagSpot = double.NaN;
        private readonly Dictionary<DaySnapshot, List<Tag>> _pastTags = new Dictionary<DaySnapshot, List<Tag>>();

        private static readonly Color TagDark = Color.FromArgb(235, 12, 13, 19);   // rgba(12,13,19,0.92)
        private static readonly Color TagLight = Color.FromArgb(240, 252, 252, 254);
        private static readonly Color TagInk = Color.FromArgb(255, 8, 9, 13);      // #08090d
        private static readonly Color TagPrice = Color.FromArgb(255, 231, 233, 240); // #e7e9f0
        private static readonly Color Muted = Color.FromArgb(255, 102, 109, 130);  // #666d82
        private static readonly Color EmHigh = Color.FromArgb(255, 217, 70, 239);  // #d946ef
        private static readonly Color EmLow = Color.FromArgb(255, 34, 197, 94);    // #22c55e
        private static readonly Color ProfileCall = Color.FromArgb(140, 34, 197, 94);  // rgba(34,197,94,0.55)
        private static readonly Color ProfilePut = Color.FromArgb(140, 239, 68, 68);   // rgba(239,68,68,0.55)

        // ---- settings: backing fields (defaults = the page's look) ----
        // Independent local default; users can configure their own hosted engine.
        public const string DefaultServiceUrl = OptionFamily.SpxServiceUrl;
        private volatile string _serviceUrl = DefaultServiceUrl;
        private string _serviceOverride = "";
        private decimal _candleTimeOffsetHours;
        private BasisMode _basisMode = BasisMode.Trailing5;
        private decimal _manualBasis;
        private TrailStyle _trailStyle = TrailStyle.Heat;
        private bool _candlesOnTop = true;
        private bool _showZeroGamma = true, _showC1 = true, _showP1 = true, _showLongGamma = true, _showShortGamma = true;
        private Color _zeroGammaColor = Color.FromArgb(255, 243, 112, 33);
        private Color _longGammaColor = Color.FromArgb(255, 34, 211, 238);
        private Color _shortGammaColor = Color.FromArgb(255, 232, 121, 249);
        private Color _c1Color = Color.FromArgb(255, 34, 197, 94);
        private Color _p1Color = Color.FromArgb(255, 239, 68, 68);
        private int _zeroGammaWidth = 2, _c1Width = 2, _p1Width = 2, _longGammaWidth = 1, _shortGammaWidth = 1;
        private bool _stepTrails;
        private bool _connectZeroGammaHeatTrail = true;
        private bool _showGuides = true;
        private bool _showLabels = true, _showWalls = true, _showAb = true, _showOi, _showEm = true, _showSpot = true;
        private bool _showProfile = true;
        private int _wallRanks = 3;
        private Color _oiColor = Color.FromArgb(255, 148, 163, 184);
        private decimal _labelFontSize = 10.5m;
        // One DLL for ATAS X (macOS) and ATAS (Windows): only fonts and the data folder differ.
        private static readonly bool IsWindows = OperatingSystem.IsWindows();
        private static readonly string DefaultLabelFont = IsWindows ? "Consolas" : "Menlo";
        private static readonly string DefaultTextFont = IsWindows ? "Microsoft YaHei UI" : "PingFang SC";
        private string _labelFontFamily = DefaultLabelFont;
        private bool _showPastDayCloseLevels;
        private bool _showStatus = true;
        private StatusCorner _statusCorner = StatusCorner.BottomLeft;
        private string _fontFamily = DefaultTextFont;

        // SPX option levels only make sense on an S&P 500 instrument: the basis of any other chart would be
        // a meaningless number and the lines would look valid.
        private string _instrumentPrefixes = "";

        [Display(Name = "适用品种前缀", GroupName = GroupConn, Order = 5,
            Description = "可填写逗号分隔的附加筛选前缀。留空自动识别 ES、MES、SPX、NQ、MNQ 和 NDX。")]
        public string InstrumentPrefixes
        {
            get { return _instrumentPrefixes; }
            set
            {
                string prefixes = (value ?? "").Trim();
                _instrumentPrefixes = prefixes == OptionFamily.Spx.Prefixes || prefixes == OptionFamily.Ndx.Prefixes
                    ? "" : prefixes;
                EnsureStarted();
                Changed();
            }
        }

        private OptionFamily ChartFamily()
        {
            string instrument = InstrumentInfo?.Instrument;
            OptionFamily family = OptionFamily.ForInstrument(instrument);
            if (family == null || _instrumentPrefixes.Length == 0) return family;
            string name = instrument.Trim().TrimStart('#', '@');
            foreach (string raw in _instrumentPrefixes.Split(','))
            {
                string prefix = raw.Trim();
                if (prefix.Length > 0 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return family;
            }
            return null;
        }

        // ---- licence ----
        // The token comes from the setting, or from the licence file when the setting is empty. It is checked
        // here (signature, expiry, machine) and again by the engine, which is what actually withholds the data.
        private string _licenseText = "";
        private LicenseInfo _license;
        private long _licenseCheckedTicks;
        private static readonly string MachineId = TT.Atas.Core.License.MachineCode();

        public static string LicenseFilePath
        {
            get
            {
                // Windows: %APPDATA%/ATAS. macOS: ~/Library/Application Support/ATAS.
                string root = IsWindows
                    ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                    : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
                return System.IO.Path.Combine(root, "ATAS", "CR-OptionKeyLevels.license");
            }
        }

        [Display(Name = "License（许可）", GroupName = GroupConn, Order = 1,
            Description = "粘贴发给你的许可（CR1.…）。留空则读取 ATAS 数据目录下的 CR-OptionKeyLevels.license。")]
        public string LicenseText
        {
            get { return _licenseText; }
            set { _licenseText = (value ?? "").Trim(); _license = null; Changed(); }
        }

        [Display(Name = "机器码（只读）", GroupName = GroupConn, Order = 2, Description = "申请绑定机器的许可时提供这个代码。")]
        public string MachineCodeText { get { return MachineId; } set { } }

        private LicenseInfo CurrentLicense()
        {
            LicenseInfo info = _license;
            long now = DateTime.UtcNow.Ticks;
            if (info != null && now - Volatile.Read(ref _licenseCheckedTicks) < 30 * TimeSpan.TicksPerSecond) return info;
            string token = _licenseText;
            if (token.Length == 0)
            {
                try { if (System.IO.File.Exists(LicenseFilePath)) token = System.IO.File.ReadAllText(LicenseFilePath).Trim(); }
                catch (Exception) { }
            }
            info = TT.Atas.Core.License.Check(token, MachineId, DateTime.UtcNow);
            _license = info;
            Volatile.Write(ref _licenseCheckedTicks, now);
            HttpLevelsTransport t = _transport;
            if (t != null) { t.LicenseToken = info.Valid ? info.Token : ""; t.MachineCode = MachineId; }
            return info;
        }

        // ---- settings: 1 · 连接 ----
        [Display(Name = "关键位引擎地址", GroupName = GroupConn, Order = 10,
            Description = "留空恢复本指标默认地址：ES 为本机 127.0.0.1:47615，NQ 为本机 127.0.0.1:47616；地址必须返回匹配的期权品种。" + Tagline)]
        public string ServiceUrl
        {
            get { return _serviceOverride; }
            set
            {
                string setting = OptionFamily.NormalizeLocalDefault(value);
                lock (_lifeLock)
                {
                    if (setting == _serviceOverride) return;
                    _serviceOverride = setting;
                    _serviceUrl = (_family ?? OptionFamily.Spx).ResolveServiceUrl(setting);
                    if (_transport != null) _transport.BaseUrl = _serviceUrl;
                    _engine?.RequestReset();
                }
                Changed();
            }
        }

        private const string NqGroup = "7 · NQ 分布与报价";
        [Display(Name = "紧凑分布", GroupName = NqGroup, Order = 0,
            Description = "默认只显示现价附近分布，原始C/P、Ab排名及防抖C1/P1仍保留。关闭可查看原始全分布；不改变算法或颜色方向。")]
        public bool ReadableProfile { get { return NqReadable; } set { NqReadable = value; } }
        [Range(100, 2000)]
        [Display(Name = "分布半径（指数点）", GroupName = NqGroup, Order = 1)]
        public int ProfileRadius { get { return NqRadius; } set { NqRadius = value; } }
        [Range(0, 10)]
        [Display(Name = "弱柱阈值（峰值%）", GroupName = NqGroup, Order = 2,
            Description = "低于原始全分布峰值的此比例时淡化，不删除或合并。排名所在柱不淡化。")]
        public decimal WeakProfilePercent { get { return NqWeakPercent; } set { NqWeakPercent = value; } }
        [Display(Name = "显示报价观测", GroupName = NqGroup, Order = 3,
            Description = "同切点有效BBO合约/窗口内合约、Call/Put配对、近2分钟采样记录、相对价差中位数、记录年龄P90。记录未更新不等于报价失效或丢包；仅提示，不过滤计算。")]
        public bool ShowQuoteObservations { get { return NqQuotes; } set { NqQuotes = value; } }

        [Range(-14, 14)]
        [Display(Name = "K线时间偏移(小时)", GroupName = GroupConn, Order = 20,
            Description = "0 = ATAS K线时间为 UTC（默认，ATAS 约定）。若轨迹整体左右错位 N 小时，在此填入 K线时间 − UTC 的小时数。修改后请刷新图表。")]
        public decimal CandleTimeOffsetHours
        {
            get { return _candleTimeOffsetHours; }
            set { if (value != _candleTimeOffsetHours) { _candleTimeOffsetHours = value; Changed(); } }
        }

        // ---- settings: 2 · 基差 ----
        [Display(Name = "基差模式", GroupName = GroupBasis, Order = 10,
            Description = "图表价格 = 期权指数关键位 + 基差。最近5分钟中位数：图册页面的规则（最近 5 行基差样本的中位数，因果）；当日滚动中位数：当日截至该分钟的全部样本；逐行：每分钟自身的基差；手动：固定值。")]
        public BasisMode BasisMode
        {
            get { return _basisMode; }
            set { if (value != _basisMode) { _basisMode = value; PushBasis(); Changed(); } }
        }

        [Display(Name = "手动基差", GroupName = GroupBasis, Order = 20, Description = "仅在“手动”模式下使用：图表价格 − 期权指数。")]
        public decimal ManualBasis
        {
            get { return _manualBasis; }
            set { if (value != _manualBasis) { _manualBasis = value; PushBasis(); Changed(); } }
        }

        // ---- settings: 3 · 轨迹 ----
        [Display(Name = "轨迹样式", GroupName = GroupTrails, Order = 1,
            Description = "热力痕迹：图册页面的发光带，亮度 = 该位 |Vol GEX| 相对视野内峰值；细线：普通折线。两种样式共用各档线宽。")]
        public TrailStyle TrailStyle { get { return _trailStyle; } set { _trailStyle = value; Changed(); } }

        [Display(Name = "K线盖在痕迹之上", GroupName = GroupTrails, Order = 2,
            Description = "与图册页面一致：先画痕迹，再画K线。若开启后指标不显示，请关闭此项。")]
        public bool CandlesOnTop
        {
            get { return _candlesOnTop; }
            set { _candlesOnTop = value; ApplyDrawOrder(); Changed(); }
        }

        [Display(Name = "右侧虚线引导线", GroupName = GroupTrails, Order = 3)]
        public bool ShowGuides { get { return _showGuides; } set { _showGuides = value; Changed(); } }

        [Display(Name = "0Γ 轨迹", GroupName = GroupTrails, Order = 10)]
        public bool ShowZeroGamma { get { return _showZeroGamma; } set { _showZeroGamma = value; Changed(); } }
        [Display(Name = "0Γ 颜色", GroupName = GroupTrails, Order = 11)]
        public Color ZeroGammaColor { get { return _zeroGammaColor; } set { _zeroGammaColor = value; Changed(); } }
        [Range(1, 6)]
        [Display(Name = "0Γ 线宽", GroupName = GroupTrails, Order = 12)]
        public int ZeroGammaWidth { get { return _zeroGammaWidth; } set { _zeroGammaWidth = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "0Γ 平滑连线", GroupName = GroupTrails, Order = 13,
            Description = "热力痕迹模式下，开启显示连续折线，关闭显示原版短横线。")]
        public bool ConnectZeroGammaHeatTrail
        {
            get { return _connectZeroGammaHeatTrail; }
            set { _connectZeroGammaHeatTrail = value; Changed(); }
        }

        [Display(Name = "+Γ 轨迹", GroupName = GroupTrails, Order = 20)]
        public bool ShowLongGamma { get { return _showLongGamma; } set { _showLongGamma = value; Changed(); } }
        [Display(Name = "+Γ 颜色", GroupName = GroupTrails, Order = 21)]
        public Color LongGammaColor { get { return _longGammaColor; } set { _longGammaColor = value; Changed(); } }
        [Range(1, 6)]
        [Display(Name = "+Γ 线宽", GroupName = GroupTrails, Order = 22)]
        public int LongGammaWidth { get { return _longGammaWidth; } set { _longGammaWidth = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "−Γ 轨迹", GroupName = GroupTrails, Order = 30)]
        public bool ShowShortGamma { get { return _showShortGamma; } set { _showShortGamma = value; Changed(); } }
        [Display(Name = "−Γ 颜色", GroupName = GroupTrails, Order = 31)]
        public Color ShortGammaColor { get { return _shortGammaColor; } set { _shortGammaColor = value; Changed(); } }
        [Range(1, 6)]
        [Display(Name = "−Γ 线宽", GroupName = GroupTrails, Order = 32)]
        public int ShortGammaWidth { get { return _shortGammaWidth; } set { _shortGammaWidth = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "C1 轨迹", GroupName = GroupTrails, Order = 40)]
        public bool ShowC1 { get { return _showC1; } set { _showC1 = value; Changed(); } }
        [Display(Name = "C1 颜色", GroupName = GroupTrails, Order = 41)]
        public Color C1Color { get { return _c1Color; } set { _c1Color = value; Changed(); } }
        [Range(1, 6)]
        [Display(Name = "C1 线宽", GroupName = GroupTrails, Order = 42)]
        public int C1Width { get { return _c1Width; } set { _c1Width = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "P1 轨迹", GroupName = GroupTrails, Order = 50)]
        public bool ShowP1 { get { return _showP1; } set { _showP1 = value; Changed(); } }
        [Display(Name = "P1 颜色", GroupName = GroupTrails, Order = 51)]
        public Color P1Color { get { return _p1Color; } set { _p1Color = value; Changed(); } }
        [Range(1, 6)]
        [Display(Name = "P1 线宽", GroupName = GroupTrails, Order = 52)]
        public int P1Width { get { return _p1Width; } set { _p1Width = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "阶梯线（细线样式；关=直线连接）", GroupName = GroupTrails, Order = 60)]
        public bool StepTrails { get { return _stepTrails; } set { _stepTrails = value; Changed(); } }

        // ---- settings: 4 · 右侧标签 / EM / 分布 ----
        [Display(Name = "显示全部标签", GroupName = GroupLabels, Order = 10,
            Description = "关闭后只保留实心标签：0Γ·HVL / +Γ / −Γ / SPOT（与图册页面的“标签”开关一致）。")]
        public bool ShowLabels { get { return _showLabels; } set { _showLabels = value; Changed(); } }

        [Display(Name = "SPOT 标签", GroupName = GroupLabels, Order = 11)]
        public bool ShowSpot { get { return _showSpot; } set { _showSpot = value; Changed(); } }

        [Display(Name = "次级墙 C2… / P2…", GroupName = GroupLabels, Order = 20)]
        public bool ShowWalls { get { return _showWalls; } set { _showWalls = value; Changed(); } }

        [Range(1, 6)]
        [Display(Name = "C/P 显示到第几级 (1–6)", GroupName = GroupLabels, Order = 21,
            Description = "图册页面显示到第 3 级；调高后才出现 C4–C6 / P4–P6。")]
        public int WallRanks { get { return _wallRanks; } set { _wallRanks = Clamp(value, 1, 6); Changed(); } }

        [Display(Name = "绝对伽玛 Ab1–Ab3", GroupName = GroupLabels, Order = 30)]
        public bool ShowAb { get { return _showAb; } set { _showAb = value; Changed(); } }

        [Display(Name = "持仓墙 COI / POI（图册页面没有）", GroupName = GroupLabels, Order = 40)]
        public bool ShowOi { get { return _showOi; } set { _showOi = value; Changed(); } }
        [Display(Name = "COI / POI 颜色", GroupName = GroupLabels, Order = 41)]
        public Color OiColor { get { return _oiColor; } set { _oiColor = value; Changed(); } }

        [Display(Name = "预期波动 ±EM 虚线", GroupName = GroupLabels, Order = 50)]
        public bool ShowEm { get { return _showEm; } set { _showEm = value; Changed(); } }

        [Display(Name = "Vol GEX 分布", GroupName = GroupLabels, Order = 55,
            Description = "最新一行的成交量 GEX 分布：绿色 = Call 侧，红色 = Put 侧。")]
        public bool ShowProfile { get { return _showProfile; } set { _showProfile = value; Changed(); } }

        [Range(8, 24)]
        [Display(Name = "标签字号", GroupName = GroupLabels, Order = 60)]
        public decimal LabelFontSize
        {
            get { return _labelFontSize; }
            set { _labelFontSize = value < 8 ? 8 : value > 24 ? 24 : value; Changed(); }
        }

        [Display(Name = "标签字体（等宽）", GroupName = GroupLabels, Order = 61)]
        public string LabelFontFamily
        {
            get { return _labelFontFamily; }
            set { _labelFontFamily = string.IsNullOrWhiteSpace(value) ? DefaultLabelFont : value.Trim(); Changed(); }
        }

        [Display(Name = "历史日也显示收盘标签", GroupName = GroupLabels, Order = 70,
            Description = "在视野内每个历史交易日的时段上，用淡色短横线画出该日最后一行的关键位。")]
        public bool ShowPastDayCloseLevels { get { return _showPastDayCloseLevels; } set { _showPastDayCloseLevels = value; Changed(); } }

        // ---- settings: 5 · 状态与字体 ----
        [Display(Name = "显示状态行", GroupName = GroupStatus, Order = 10, Description = Tagline)]
        public bool ShowStatus { get { return _showStatus; } set { _showStatus = value; Changed(); } }

        [Display(Name = "状态行位置", GroupName = GroupStatus, Order = 20)]
        public StatusCorner StatusCorner { get { return _statusCorner; } set { _statusCorner = value; Changed(); } }

        // The page is drawn for a dark ground. On a light chart the same translucent, whitened colours wash
        // out, so trails are darkened and made denser and unfilled tags get a light box with dark text.
        private ChartTheme _theme = ChartTheme.Auto;
        private bool _light;

        [Display(Name = "配色", GroupName = GroupStatus, Order = 25, Description = "自动：按图表背景亮度选择深色或浅色画法。")]
        public ChartTheme Theme { get { return _theme; } set { _theme = value; Changed(); } }

        private bool DetectLight()
        {
            if (_theme != ChartTheme.Auto) return _theme == ChartTheme.Light;
            try
            {
                Color b = ChartInfo.ColorsStore.BaseBackgroundColor;
                return 0.299 * b.R + 0.587 * b.G + 0.114 * b.B > 140;
            }
            catch (Exception) { return false; }
        }

        private static Color Shade(Color c, double k) { return Color.FromArgb(c.A, (int)(c.R * k), (int)(c.G * k), (int)(c.B * k)); }

        [Display(Name = "状态行字体", GroupName = GroupStatus, Order = 30, Description = "需包含中文字形；macOS 默认 PingFang SC，Windows 默认 Microsoft YaHei UI。")]
        public string FontFamily
        {
            get { return _fontFamily; }
            set { _fontFamily = string.IsNullOrWhiteSpace(value) ? DefaultTextFont : value.Trim(); Changed(); }
        }

        // The page paints candles over the trails. DrawAbovePrice is the ATAS switch for that order.
        private void ApplyDrawOrder()
        {
            try { DrawAbovePrice = !_candlesOnTop; }
            catch (Exception) { }
        }

        // ---- lifecycle ----
        public TtGexKeyLevels() : base(true)
        {
            DenyToChangePanel = true;
            ApplyDrawOrder();
            try
            {
                // Everything is custom-drawn: hide the default (empty) value series and keep it off the scale.
                if (DataSeries.Count > 0 && DataSeries[0] is ValueDataSeries series)
                {
                    series.VisualType = VisualMode.Hide;
                    series.ShowCurrentValue = false;
                    series.ShowZeroValue = false;
                    series.ScaleIt = false;
                    series.ShowTooltip = false;
                }
            }
            catch (Exception) { }
        }

        protected override void OnInitialize()
        {
            try
            {
                EnableCustomDrawing = true;
                SubscribeToDrawingEvents(DrawingLayouts.Final);
            }
            catch (Exception ex) { _renderError = Short(ex); }
            EnsureStarted();
        }

        protected override void OnRecalculate()
        {
            try { _bars.Reset(); _ring.Clear(); }
            catch (Exception) { }
            EnsureStarted();
            base.OnRecalculate();
        }

        // Candle time zone. IndicatorCandle.Time is IIntCandle.BeginTime; the built-in ATAS indicators
        // (VWAP, DailyLines, InitialBalance …) obtain exchange-local session time as
        // candle.Time + InstrumentInfo.TimeZoneOffset and compare candle.Time directly with MarketTime,
        // i.e. the candle time itself is UTC. That is ASSUMED here: DateTimeKind.Local is converted, any other
        // kind is read as UTC. Not verifiable without running ATAS X, hence the "K线时间偏移(小时)" setting
        // (candle time − UTC, default 0).
        private long ToUtcSec(DateTime t)
        {
            if (t.Kind == DateTimeKind.Local) t = t.ToUniversalTime();
            return (t.Ticks - EpochTicks) / TimeSpan.TicksPerSecond - (long)(_candleTimeOffsetHours * 3600m);
        }

        protected override void OnCalculate(int bar, decimal value)
        {
            try
            {
                if (bar == 0) EnsureStarted();
                IndicatorCandle candle = GetCandle(bar);
                if (candle == null) return;
                long start = ToUtcSec(candle.Time);
                long last = ToUtcSec(candle.LastTime);
                double close = (double)candle.Close;
                _bars.Set(bar, start, last, close, (double)candle.Open, (double)candle.High, (double)candle.Low);
                _insightInstrument = InstrumentInfo != null ? InstrumentInfo.Instrument ?? "" : "";
                _minuteStudy = ChartInfo != null && ChartAdmission.IsMinute(ChartInfo.ChartType, ChartInfo.TimeFrame);
                // Forming bar: remember (last update time, last price) so a new live row can be priced at its cut.
                if (last >= start && bar == _bars.Count - 1) _ring.Add(last, close);
            }
            catch (Exception ex) { _renderError = Short(ex); }
        }

        protected override void OnDispose()
        {
            _disposed = true;
            Timer timer; HttpLevelsTransport transport;
            lock (_lifeLock)
            {
                timer = _timer; _timer = null;
                transport = _transport; _transport = null;
                _engine = null;
            }
            try { if (timer != null) timer.Dispose(); } catch (Exception) { }
            try { if (transport != null) transport.Dispose(); } catch (Exception) { }
            base.OnDispose();
        }

        private void EnsureStarted()
        {
            if (_disposed) return;
            OptionFamily family = ChartFamily();
            if (family == _family && (_engine != null || family == null)) return;
            try
            {
                lock (_lifeLock)
                {
                    if (_disposed) return;
                    if (family != _family)
                    {
                        _engine = null;
                        _insightData = null;
                        _transport?.Dispose();
                        _transport = null;
                        _family = family;
                        _serviceUrl = (_family ?? OptionFamily.Spx).ResolveServiceUrl(_serviceOverride);
                        if (family == null) _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                    if (family == null || _engine != null) return;
                    LicenseInfo license = CurrentLicense();
                    if (!license.Valid) return;
                    var transport = new HttpLevelsTransport(_serviceUrl, family.Underlying) { LicenseToken = license.Token, MachineCode = MachineId };
                    var engine = new LevelsEngine(_bars, _ring, transport.Get, underlying: family.Underlying,
                        overnightTransport: family == OptionFamily.Spx ? transport.GetOvernight : null);
                    engine.SetBasis(_basisMode, (double)_manualBasis);
                    _transport = transport;
                    _engine = engine;
                    _timer ??= new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
                    _timer.Change(200, Timeout.Infinite);
                }
            }
            catch (Exception ex) { _renderError = Short(ex); }
        }

        // Background (thread pool) tick: all HTTP happens here, one request at a time, never on the chart thread.
        private void OnTimer(object state)
        {
            if (_disposed || Interlocked.Exchange(ref _stepping, 1) == 1) return;
            try
            {
                LevelsEngine engine = _engine;
                if (engine != null)
                {
                    DateTime now = DateTime.UtcNow;
                    string service = _serviceUrl, instrument = _insightInstrument;
                    int barsEpoch = _bars.Epoch;
                    bool changed = engine.Step(now);
                    if (ReferenceEquals(engine, _engine))
                    {
                        changed |= UpdateInsights(engine, service, instrument, barsEpoch);
                        changed |= UpdatePremarket(now, service);
                        if (changed) SafeRedraw();
                    }
                }
            }
            catch (Exception ex) { _renderError = Short(ex); }
            finally
            {
                Interlocked.Exchange(ref _stepping, 0);
                try
                {
                    lock (_lifeLock)
                    {
                        if (!_disposed && _engine != null && _timer != null) _timer.Change(500, Timeout.Infinite);
                    }
                }
                catch (Exception) { }
            }
        }

        private void PushBasis()
        {
            LevelsEngine e = _engine;
            if (e != null) e.SetBasis(_basisMode, (double)_manualBasis);
        }

        private void Changed()
        {
            Interlocked.Increment(ref _settingsVersion);
            SafeRedraw();
        }

        private void SafeRedraw()
        {
            if (_disposed) return;
            try
            {
                IIndicatorContainer container = Container;
                RedrawChart(new RedrawArg(container != null ? container.Region : Rectangle.Empty));
            }
            catch (Exception) { }
        }

        private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }

        private static string Short(Exception ex)
        {
            string m = ex.GetType().Name + ": " + ex.Message;
            return m.Length <= 120 ? m : m.Substring(0, 120);
        }

        // ---- rendering ----
        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            if (layout != DrawingLayouts.Final || context == null || _disposed) return;
            _insightsDrag.InvalidateHit();
            Rectangle region = Rectangle.Empty;
            bool clipped = false;
            try
            {
                if (ChartInfo == null) return;
                IIndicatorContainer container = Container;
                if (container == null) return;
                region = container.Region;
                if (region.Width <= 0 || region.Height <= 0) return;
                EnsureStarted();
                if (_family == null)
                {
                    _renderError = null;
                    if (_showStatus)
                    {
                        if (_smallFont == null) _smallFont = new RenderFont(_fontFamily, 11f);
                        string supported = _instrumentPrefixes.Length > 0 ? _instrumentPrefixes : "ES、MES、SPX、NQ、MNQ、NDX";
                        context.DrawString("CR · 仅适用于 " + supported + "（当前 " + (InstrumentInfo?.Instrument ?? "") + "）",
                            _smallFont, Color.FromArgb(255, 139, 148, 167), region.Left + 8, region.Bottom - 22);
                    }
                    return;
                }
                LicenseInfo license = CurrentLicense();
                if (!license.Valid)
                {
                    // Nothing is fetched or drawn without a valid licence.
                    _renderError = null;
                    if (_smallFont == null) _smallFont = new RenderFont(_fontFamily, 11f);
                    context.DrawString("CR option key levels · 未授权：" + license.Reason + " · 机器码 " + MachineId,
                        _smallFont, Color.FromArgb(255, 220, 80, 80), region.Left + 8, region.Bottom - 22);
                    return;
                }
                RefreshRenderCaches();
                context.SetClip(region);
                clipped = true;
                bool sessionProfile = RenderLevels(context, region);
                DrawPremarket(context, region, sessionProfile);
                _renderError = null;
            }
            catch (Exception ex) { _renderError = Short(ex); }
            finally
            {
                if (clipped) { try { context.ResetClip(); } catch (Exception) { } }
            }
            try { if (_family != null && CurrentLicense().Valid) DrawStatus(context, region); }
            catch (Exception) { }
        }

        private static int Rgb(Color c) { return (c.R << 16) | (c.G << 8) | c.B; }

        private static Color FromRgb(int rgb, int alpha = 255)
        {
            return Color.FromArgb(alpha, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        }

        private static RenderPen DashedPen(Color color, float dash, float gap)
        {
            var pen = new RenderPen(color, 1f);
            try { pen.DashPattern = new[] { dash, gap }; }
            catch (Exception) { } // solid translucent line if the renderer rejects the pattern
            return pen;
        }

        private RenderPen BorderPen(int rgb)
        {
            if (!_borderPens.TryGetValue(rgb, out RenderPen pen))
            {
                pen = new RenderPen(FromRgb(rgb), 1f);
                _borderPens[rgb] = pen;
            }
            return pen;
        }

        private void RefreshRenderCaches()
        {
            int version = Volatile.Read(ref _settingsVersion);
            if (version == _cacheVersion && _tagFont != null) return;
            _cacheVersion = version;
            // FontStyle is only an enum in the bundle's System.Drawing.Common (a constant in the RenderFont
            // signature, as used by the built-in ATAS X indicators); no GDI+ code runs.
#pragma warning disable CA1416
            _tagFont = new RenderFont(_labelFontFamily, (float)_labelFontSize, FontStyle.Bold);
            _emFont = new RenderFont(_labelFontFamily, 10f, FontStyle.Bold);
#pragma warning restore CA1416
            _captionFont = new RenderFont(_labelFontFamily, 10f);
            _smallFont = new RenderFont(_fontFamily, 11f);
            _priceBoxWidth = 0; // measured on the next frame
            _kindShown[Kinds.ZeroGamma] = _showZeroGamma;
            _kindShown[Kinds.LongGamma] = _showLongGamma;
            _kindShown[Kinds.ShortGamma] = _showShortGamma;
            _kindShown[Kinds.C1] = _showC1;
            _kindShown[Kinds.P1] = _showP1;
            _regularPalette.KindColors[Kinds.ZeroGamma] = _zeroGammaColor;
            _regularPalette.KindColors[Kinds.LongGamma] = _longGammaColor;
            _regularPalette.KindColors[Kinds.ShortGamma] = _shortGammaColor;
            _regularPalette.KindColors[Kinds.C1] = _c1Color;
            _regularPalette.KindColors[Kinds.P1] = _p1Color;
            _regularPalette.KindColors.CopyTo(_overnightPalette.KindColors, 0);
            _overnightPalette.KindColors[Kinds.ZeroGamma] = OvernightZeroGamma;
            _overnightPalette.KindColors[Kinds.C1] = OvernightCall;
            _overnightPalette.KindColors[Kinds.P1] = OvernightPut;
            _trailWidths[Kinds.ZeroGamma] = _zeroGammaWidth;
            _trailWidths[Kinds.LongGamma] = _longGammaWidth;
            _trailWidths[Kinds.ShortGamma] = _shortGammaWidth;
            _trailWidths[Kinds.C1] = _c1Width;
            _trailWidths[Kinds.P1] = _p1Width;
            ConfigurePalette(_regularPalette);
            ConfigurePalette(_overnightPalette);
            _emHighPen = DashedPen(Color.FromArgb(204, EmHigh), 3f, 3f);
            _emLowPen = DashedPen(Color.FromArgb(204, EmLow), 3f, 3f);
            _heatKey = -1;
            _tagVersion = -1;
            _pastTags.Clear();
            _borderPens.Clear();
        }

        private void ConfigurePalette(TrailPalette palette)
        {
            for (int kind = 0; kind < Kinds.Count; kind++)
            {
                Color color = palette.KindColors[kind];
                bool main = Kinds.IsMain(kind);
                palette.LinePens[kind] = new RenderPen(color, _trailWidths[kind]);
                palette.GuidePens[kind] = DashedPen(Color.FromArgb(main ? 140 : 102, color), main ? 6f : 5f, main ? 4f : 3f);
                palette.Tags.ShowKind[kind] = _kindShown[kind];
                palette.Tags.KindRgb[kind] = Rgb(color);
            }
            palette.Tags.Labels = _showLabels;
            palette.Tags.Ab = _showAb;
            palette.Tags.Walls = _showWalls;
            palette.Tags.Ranks = _wallRanks;
            palette.Tags.Oi = _showOi;
            palette.Tags.OiRgb = Rgb(_oiColor);
            palette.Tags.Spot = _showSpot;
        }

        private void EnsureBuffers(int n)
        {
            if (_bStart.Length >= n) return;
            int size = Math.Max(n, _bStart.Length * 2);
            _bStart = new long[size]; _bEnd = new long[size]; _bLast = new long[size]; _bX = new int[size]; _bRow = new int[size];
            _bDay = new DaySnapshot[size];
            _bRankRow = new int[size];
        }

        // Port of drawChart(): heat trails → profile → guide lines → ±EM → right-edge tags.
        // Page coordinates: PW = plot width (left of the price boxes), PH = plot height.
        private bool RenderLevels(RenderContext context, Rectangle region)
        {
            LevelsEngine engine = _engine;
            if (engine == null) return false;
            InsightData insight = _insightData;
            RankChartFrame frame = _debounceRankSwitches && insight != null && insight.Debounce ? insight.Chart : null;
            // Source and projection must be one publication and one chart/source context.
            // Waiting/reset never falls through to a briefly unfiltered or cross-source leader.
            if (_debounceRankSwitches && (frame == null || !frame.Matches(engine.Snapshot)
                || insight.Service != _serviceUrl || insight.Instrument != _insightInstrument || insight.BarsEpoch != _bars.Epoch
                || insight.Threshold != Volatile.Read(ref _nearRankGap) || insight.ConfirmCuts != _rankConfirmCuts
                || insight.HistoryMinutes != _historyRankConfirmMinutes)) return false;
            StoreSnapshot snap = frame != null ? frame.Source : engine.Snapshot;
            if (snap.Days.Length == 0) return false;

            if (_priceBoxWidth == 0)
            {
                Size sample = context.MeasureString("00000.00", _tagFont);
                _priceBoxWidth = sample.Width + 10;
                _tagTextHeight = sample.Height;
                _emTextHeight = context.MeasureString("+EM 0", _emFont).Height;
            }
            int plotLeft = region.Left, plotTop = region.Top, plotBottom = region.Bottom;
            int plotRight = region.Right - _priceBoxWidth - 2;
            int pw = plotRight - plotLeft, ph = region.Height;
            if (pw < 40 || ph < 40) return false;

            int first = Math.Max(0, FirstVisibleBarNumber);
            int last = LastVisibleBarNumber;
            if (last - first + 1 > MaxVisibleBars) first = last - MaxVisibleBars + 1;
            if (last < first) return false;
            EnsureBuffers(last - first + 1);
            int n = _bars.CopyRange(first, last, _bStart, _bEnd, _bLast);
            if (n <= 0) return false;

            IChartContainer price = ChartInfo.PriceChartContainer;
            if (price == null) return false;

            // GetXByBar(bar, true) is taken as the left edge of the bar (ATAS: isStartOfBar).
            DaySnapshot snapDay = null;
            DaySnapshot snapDisplayDay = null;
            int snapIndex = -1, spans = 0;
            for (int i = 0; i < n; i++)
            {
                _bEnd[i] = SnapshotPresentation.DisplayBarEnd(_bStart[i], _bEnd[i], _bLast[i]);
                _bX[i] = price.GetXByBar(first + i, true);
                DaySnapshot day, shown;
                int row;
                bool found;
                if (frame != null) found = frame.Find(_bStart[i], _bEnd[i], out shown, out day, out row);
                else { found = snap.Find(_bStart[i], _bEnd[i], out day, out row); shown = day; }
                if (found)
                {
                    _bDay[i] = shown; _bRow[i] = row;
                    _bRankRow[i] = frame != null ? frame.TrailRow(shown, _bStart[i]) : row;
                    snapDay = day; snapDisplayDay = shown; snapIndex = i;
                    if (spans > 0 && ReferenceEquals(_spanDay[spans - 1], shown)) _spanI1[spans - 1] = i;
                    else if (spans < MaxSpans) { _spanDay[spans] = shown; _spanI0[spans] = i; _spanI1[spans] = i; spans++; }
                }
                else { _bDay[i] = null; _bRow[i] = _bRankRow[i] = -1; }
            }
            // f = pixel width of one bar (the page's X(next) − X(t)).
            int f = n >= 2 ? Math.Max(1, (_bX[n - 1] - _bX[0]) / (n - 1)) : 8;
            bool strictSession = last >= _bars.Count - 1 || _family == OptionFamily.Ndx;
            long rightAsOf = strictSession ? _bLast[n - 1] : _bEnd[n - 1];
            bool rightEdgeSession = SnapshotPresentation.IsRightEdgeSession(snapDay, _bStart[n - 1], rightAsOf, strictSession);

            // strikePx = |Y(0) − Y(5)|: pixel height of 5 points (measured over 50 points for precision).
            double reference = _bars.LastClose;
            double strikePx = 0;
            if (PriceFormat.Drawable(reference) && reference > 0)
                strikePx = Math.Abs(price.GetYByPrice((decimal)reference, false) - price.GetYByPrice((decimal)(reference + 50), false)) / 10.0;

            if (_trailStyle == TrailStyle.Heat) DrawHeatTrails(context, price, n, f, ph, strikePx, frame);
            else
                for (int k = 0; k < Kinds.Count; k++)
                    if (_kindShown[k]) DrawLineTrail(context, price, n, k, f / 2, frame != null);

            if (_showPastDayCloseLevels)
                for (int s = 0; s < spans; s++)
                    if (!rightEdgeSession || !ReferenceEquals(_spanDay[s], snapDisplayDay))
                        DrawPastDay(context, price, region, _spanDay[s], _bX[_spanI0[s]], _bX[_spanI1[s]] + f);

            DrawRankArrows(context, price, snap, n, f / 2, insight);

            bool sessionProfile = false;
            if (rightEdgeSession)
            {
                // Snapshot = the row in effect at the last visible bar of the last day in view: the newest
                // row whenever the day's end (or the live edge) is on screen. Never a row later than that bar.
                int snapRow = _bRow[snapIndex];
                bool newest = snapRow == snapDay.Ts.Length - 1;
                EnsureTags(context, snapDisplayDay, snapRow, newest);
                if (_showProfile && newest)
                {
                    DrawProfile(context, price, snapDay, snapDisplayDay, snapRow, plotRight, plotTop, plotBottom, pw, strikePx);
                    sessionProfile = snapDay.Profile != null && snapDay.Profile.MaxAbs > 0
                        && snapDay.Profile.Ts == snapDay.Ts[snapRow] && double.IsFinite(snapDay.Basis[snapRow]);
                }
                int rankGuideX = frame != null ? _bX[snapIndex] + f / 2
                    + (snapDay.Ts[snapRow] > _bStart[snapIndex] ? f : 0) : Math.Max(plotLeft, _bX[snapIndex] - 2);
                if (_showGuides) DrawGuides(context, price, snapDisplayDay, snapRow,
                    Math.Max(plotLeft, _bX[snapIndex] - 2), plotRight, plotTop, plotBottom, rankGuideX);
                if (_showEm && !snapDay.Overnight)
                    DrawExpectedMove(context, price, plotLeft, plotRight, plotTop, plotBottom);
                DrawTags(context, price, plotRight, plotTop, plotBottom);
                DrawInsights(context, region, snapDay, snapRow, _bEnd[snapIndex], insight);
            }

            for (int i = 0; i < n; i++) _bDay[i] = null; // do not keep old snapshots alive
            for (int s = 0; s < spans; s++) _spanDay[s] = null;
            return sessionProfile;
        }

        // ---- heat trails ----
        // Page: one soft radial sprite per row and level (w = max(1.6·thick, 1.6·f)·1.35, h = thick·1.35, drawn
        // twice with globalAlpha 0.28 + 0.64·a, colour lightened with a), on a layer composited at 0.95.
        // RenderContext has no gradient / sprite / layer-alpha call, so each horizontal run of bars with the
        // same level and intensity bucket is drawn as four stacked translucent rectangles whose composite
        // opacity matches what the overlapping sprites reach at four distances from the centre line.
        private void DrawHeatTrails(RenderContext context, IChartContainer price, int n, int f, int ph, double strikePx, RankChartFrame frame)
        {
            // peak = largest magnitude among the visible rows of the shown levels.
            double peak = 0;
            DaySnapshot lastDay = null; int lastRow = -1;
            for (int i = 0; i < n; i++)
            {
                DaySnapshot day = _bDay[i];
                if (day == null || (ReferenceEquals(day, lastDay) && _bRow[i] == lastRow)) continue;
                lastDay = day; lastRow = _bRow[i];
                double[] v = (frame != null ? frame.SourceDay(day) : day).Vals[lastRow];
                for (int k = 0; k < Kinds.Count; k++)
                {
                    double m = v[Kinds.MagnitudeCol[k]];
                    if (_kindShown[k] && m > peak && !double.IsNaN(v[Kinds.LevelCol[k]])) peak = m;
                }
            }

            double thick = Heat.Thickness(ph, strikePx);
            double w = Heat.SpriteWidth(thick, f), h = Heat.SpriteHeight(thick);
            double radius = 0.86 * h / 2; // the sprite is squashed vertically by 0.86
            double spritesPerHalfWidth = (w / 2) / f;
            bool light = DetectLight();
            _light = light;
            int key = ((int)Math.Round(spritesPerHalfWidth * 16) * 8192 + (int)Math.Round(radius * 8)) * 2 + (light ? 1 : 0);
            if (key != _heatKey)
            {
                _heatKey = key;
                for (int k = 0; k < Kinds.Count; k++)
                {
                    double height = Heat.TrailHeight(2 * radius, _trailWidths[k]);
                    for (int l = 0; l < Heat.Layers; l++)
                        _layerHeight[k * Heat.Layers + l] = Math.Max(1, (int)Math.Round(height * Heat.LayerEdge[l]));
                }
                for (int b = 0; b <= Heat.MaxBucket; b++)
                {
                    double a = (double)b / Heat.MaxBucket;
                    Heat.LayerAlphas(a, spritesPerHalfWidth, _layerAlpha);
                    BuildHeatBucket(_regularPalette, b, a, light);
                    BuildHeatBucket(_overnightPalette, b, a, light);
                }
            }
            int overhang = (int)Math.Round(Math.Max(0, (w - f) / 2) * 0.5); // half of the sprite's soft overhang

            for (int k = 0; k < Kinds.Count; k++)
            {
                if (!_kindShown[k]) continue;
                if (k == Kinds.ZeroGamma && _connectZeroGammaHeatTrail)
                {
                    DrawZeroGammaHeatTrail(context, price, n, f, peak);
                    continue;
                }
                bool rankDebounced = frame != null && (k == Kinds.C1 || k == Kinds.P1);
                int shift = rankDebounced ? f / 2 : 0, margin = rankDebounced ? 0 : overhang;
                int levelCol = Kinds.LevelCol[k], magnitudeCol = Kinds.MagnitudeCol[k];
                bool has = false;
                int runStart = 0, runEnd = 0, runY = 0, runBucket = 0, extLeft = margin;
                DaySnapshot runDay = null;
                lastDay = null; lastRow = -1;
                bool lastValid = false; int lastY = 0, lastBucket = 0;
                for (int i = 0; i < n; i++)
                {
                    DaySnapshot day = _bDay[i];
                    int row = rankDebounced ? _bRankRow[i] : _bRow[i];
                    bool valid = false; int y = 0, bucket = 0;
                    if (day != null && row >= 0)
                    {
                        if (ReferenceEquals(day, lastDay) && row == lastRow) { valid = lastValid; y = lastY; bucket = lastBucket; }
                        else
                        {
                            double[] v = day.Vals[row];
                            double p = v[levelCol] + day.Basis[row];
                            valid = PriceFormat.Drawable(p);
                            if (valid)
                            {
                                y = price.GetYByPrice((decimal)p, false);
                                bucket = frame != null ? frame.HeatBucket(day, row, k, peak) : Heat.Bucket(Heat.Intensity(v[magnitudeCol], peak));
                            }
                            lastDay = day; lastRow = row; lastValid = valid; lastY = y; lastBucket = bucket;
                        }
                    }
                    bool sameLevel = has && valid && ReferenceEquals(day, runDay) && y == runY;
                    if (sameLevel && bucket == runBucket) { runEnd = i; continue; }
                    if (has) FillRun(context, Palette(runDay), k, runBucket, runY, _bX[runStart] + shift - extLeft,
                        _bX[runEnd] + shift + f + (sameLevel ? 0 : margin));
                    has = valid;
                    if (!valid) continue;
                    runStart = runEnd = i; runY = y; runBucket = bucket; runDay = day;
                    extLeft = sameLevel ? 0 : margin; // same level, other brightness: butt the runs together
                }
                if (has) FillRun(context, Palette(runDay), k, runBucket, runY, _bX[runStart] + shift - extLeft, _bX[runEnd] + shift + f + margin);
            }
        }

        private void BuildHeatBucket(TrailPalette palette, int bucket, double intensity, bool light)
        {
            for (int kind = 0; kind < Kinds.Count; kind++)
            {
                Color color = palette.KindColors[kind];
                // On a light chart, darken the trace instead of fading it towards white.
                int rgb = light ? Rgb(Shade(color, 0.92 - 0.14 * intensity)) : Heat.LightenRgb(Rgb(color), intensity);
                int start = (kind * (Heat.MaxBucket + 1) + bucket) * Heat.Layers;
                double transmission = 1;
                for (int layer = 0; layer < Heat.Layers; layer++)
                {
                    int alpha = Math.Clamp((int)Math.Round(255 * _layerAlpha[layer] * (light ? 1.9 : 1.0)), 0, 255);
                    palette.HeatColors[start + layer] = FromRgb(rgb, alpha);
                    transmission *= 1.0 - alpha / 255.0;
                }
                if (kind == Kinds.ZeroGamma)
                    palette.ZeroGammaHeatPens[bucket] = new RenderPen(FromRgb(rgb, (int)Math.Round(255 * (1 - transmission))),
                        _layerHeight[Kinds.ZeroGamma * Heat.Layers]);
            }
        }

        private void DrawZeroGammaHeatTrail(RenderContext context, IChartContainer price, int n, int f, double peak)
        {
            DaySnapshot previous = null;
            int previousRow = -1, previousX = 0, previousY = 0;
            RenderPen previousPen = null;
            for (int i = 0; i < n; i++)
            {
                DaySnapshot day = _bDay[i];
                int row = _bRow[i];
                if (day == null || row < 0)
                {
                    previous = null;
                    continue;
                }
                if (ReferenceEquals(day, previous) && row == previousRow) continue;
                double level = day.Mapped(row, Col.ZeroGamma);
                if (!PriceFormat.Drawable(level))
                {
                    previous = null;
                    continue;
                }

                int x = _bX[i];
                long span = _bEnd[i] - _bStart[i];
                long elapsed = day.Ts[row] - _bStart[i];
                if (elapsed > 0 && span > 0)
                {
                    int width = i + 1 < n ? Math.Max(0, _bX[i + 1] - x) : f;
                    x += (int)Math.Round(width * Math.Min(1, elapsed / (double)span));
                }
                int y = price.GetYByPrice((decimal)level, false);
                int bucket = Heat.Bucket(Heat.Intensity(day.Vals[row][Col.MZeroGamma], peak));
                RenderPen pen = Palette(day).ZeroGammaHeatPens[bucket];
                if (Heat.CanJoinZeroGamma(previous, previousRow, day, row))
                    context.DrawLine(previousPen, previousX, previousY, x, y);
                else
                    context.DrawLine(pen, x, y, x + 1, y);

                previous = day; previousRow = row; previousX = x; previousY = y; previousPen = pen;
            }
        }

        private void FillRun(RenderContext context, TrailPalette palette, int kind, int bucket, int y, int x0, int x1)
        {
            if (bucket < 0)
            {
                // A held strike with no same-cut magnitude has a neutral trace, never fabricated heat.
                Color unknown = _light ? Color.FromArgb(180, 83, 95, 108) : Color.FromArgb(180, 160, 173, 189);
                context.FillRectangle(unknown, new Rectangle(x0, y, x1 - x0, 1));
                return;
            }
            int at = (kind * (Heat.MaxBucket + 1) + bucket) * Heat.Layers;
            for (int l = 0; l < Heat.Layers; l++)
            {
                int height = _layerHeight[kind * Heat.Layers + l];
                context.FillRectangle(palette.HeatColors[at + l], new Rectangle(x0, y - height / 2, x1 - x0, height));
            }
        }

        // "细线" style. Each bar uses only the row in effect at its own end, so a new row never changes an
        // earlier bar. Horizontal runs are merged into one DrawLine.
        private void DrawLineTrail(RenderContext context, IChartContainer price, int n, int kind, int half, bool rankDebounced)
        {
            RenderPen pen = null;
            int col = Kinds.LevelCol[kind];
            bool has = false, joined = false;
            int sx = 0, sy = 0, px = 0;
            DaySnapshot curDay = null, lastDay = null;
            int lastRow = -1, lastY = 0;
            bool lastValid = false;
            bool step = _stepTrails || (rankDebounced && (kind == Kinds.C1 || kind == Kinds.P1));
            for (int i = 0; i < n; i++)
            {
                DaySnapshot day = _bDay[i];
                int row = rankDebounced && (kind == Kinds.C1 || kind == Kinds.P1) ? _bRankRow[i] : _bRow[i];
                bool valid = false;
                int y = 0;
                if (day != null && row >= 0)
                {
                    if (ReferenceEquals(day, lastDay) && row == lastRow) { valid = lastValid; y = lastY; }
                    else
                    {
                        double p = day.Vals[row][col] + day.Basis[row];
                        valid = PriceFormat.Drawable(p);
                        if (valid) y = price.GetYByPrice((decimal)p, false);
                        lastDay = day; lastRow = row; lastValid = valid; lastY = y;
                    }
                }
                if (has && (!valid || !ReferenceEquals(day, curDay)))
                {
                    FlushLine(context, pen, sx, sy, px, joined, half);
                    has = false;
                }
                if (!valid) continue;
                int x = _bX[i] + half;
                if (!has)
                {
                    pen = Palette(day).LinePens[kind];
                    sx = px = x; sy = y; has = true; joined = false; curDay = day;
                    continue;
                }
                if (y == sy) { px = x; continue; }
                if (px > sx) context.DrawLine(pen, sx, sy, px, sy);
                if (step)
                {
                    context.DrawLine(pen, px, sy, x, sy);
                    context.DrawLine(pen, x, sy, x, y);
                }
                else context.DrawLine(pen, px, sy, x, y);
                sx = px = x; sy = y; joined = true;
            }
            if (has) FlushLine(context, pen, sx, sy, px, joined, half);
        }

        private static void FlushLine(RenderContext context, RenderPen pen, int sx, int sy, int px, bool joined, int half)
        {
            if (px > sx) context.DrawLine(pen, sx, sy, px, sy);
            else if (!joined) context.DrawLine(pen, sx - Math.Max(1, half), sy, sx + Math.Max(1, half), sy);
        }

        // ---- Vol GEX profile (page: bars growing leftwards from PR = PW − 104) ----
        private void DrawProfile(RenderContext context, IChartContainer price, DaySnapshot day, DaySnapshot shown, int row,
            int plotRight, int plotTop, int plotBottom, int pw, double strikePx)
        {
            if (_family == OptionFamily.Ndx && _nqReadable)
            { DrawNqProfile(context, price, day, shown, row, plotRight, plotTop, plotBottom, pw); return; }
            ProfileData profile = day.Profile;
            double basis = day.Basis[row];
            if (profile == null || !(profile.MaxAbs > 0) || double.IsNaN(basis)) return;
            double maxW = Math.Min(110, pw * 0.16);
            int height = Math.Max(2, (int)Math.Round(Math.Max(1.5, strikePx * 0.5)));
            int anchor = plotRight - 104;
            for (int i = 0; i < profile.Strike.Length; i++)
            {
                double p = profile.Strike[i] + basis;
                if (!PriceFormat.Drawable(p)) continue;
                int y = price.GetYByPrice((decimal)p, false);
                if (y < plotTop || y > plotBottom) continue;
                int width = (int)Math.Round(Math.Abs(profile.Value[i]) / profile.MaxAbs * maxW);
                if (width <= 0) continue;
                context.FillRectangle(profile.Value[i] >= 0 ? ProfileCall : ProfilePut,
                    new Rectangle(anchor - width, y - height / 2, width, height));
            }
            Size caption = context.MeasureString("Vol GEX", _captionFont);
            context.DrawString("Vol GEX", _captionFont, Muted, anchor - (int)maxW - 6 - caption.Width, plotTop + 9 - caption.Height / 2);
        }

        // ---- dashed guide lines from the snapshot's bar to the right edge ----
        private void DrawGuides(RenderContext context, IChartContainer price, DaySnapshot day, int row,
            int x0, int plotRight, int plotTop, int plotBottom, int rankX0)
        {
            for (int k = 0; k < Kinds.Count; k++)
            {
                if (!_kindShown[k]) continue;
                double p = day.Mapped(row, Kinds.LevelCol[k]);
                if (!PriceFormat.Drawable(p)) continue;
                int y = price.GetYByPrice((decimal)p, false);
                if (y < plotTop || y > plotBottom) continue;
                int start = k == Kinds.C1 || k == Kinds.P1 ? rankX0 : x0;
                if (start < plotRight) context.DrawLine(Palette(day).GuidePens[k], start, y, plotRight, y);
            }
        }

        // ---- tags and ±EM of the snapshot row ----
        private string _emHighText, _emLowText;
        private double _emHighPrice = double.NaN, _emLowPrice = double.NaN;

        private void EnsureTags(RenderContext context, DaySnapshot day, int row, bool newest)
        {
            double[] v = day.Vals[row];
            double basis = day.Basis[row];
            // SPOT: the chart's latest price while the day is live, otherwise the mapped close at that row.
            double spot = newest && day.State == "live" ? _bars.LastClose : v[Col.Spot] + basis;
            if (PriceFormat.Drawable(spot)) spot = Math.Round(spot, 2);
            if (ReferenceEquals(day, _tagDay) && row == _tagRow && _tagVersion == _cacheVersion
                && (spot == _tagSpot || (double.IsNaN(spot) && double.IsNaN(_tagSpot))))
                return;
            _tagDay = day; _tagRow = row; _tagVersion = _cacheVersion; _tagSpot = spot;
            _tags = Tags.Merge(Tags.Build(v, basis, spot, Palette(day).Tags), _showLabels);
            Measure(context, _tags);
            double es = v[Col.Spot] + basis, em = v[Col.Em];
            _emHighPrice = es + em; _emLowPrice = es - em;
            _emHighText = PriceFormat.Drawable(_emHighPrice) ? "+EM " + PriceFormat.Fixed2(_emHighPrice) : null;
            _emLowText = PriceFormat.Drawable(_emLowPrice) ? "−EM " + PriceFormat.Fixed2(_emLowPrice) : null;
        }

        private void Measure(RenderContext context, List<Tag> tags)
        {
            for (int i = 0; i < tags.Count; i++)
            {
                Tag t = tags[i];
                t.LabelCache = t.Label;
                t.PriceCache = t.PriceText;
                t.LabelWidth = context.MeasureString(t.LabelCache, _tagFont).Width + 10;
            }
        }

        private void DrawExpectedMove(RenderContext context, IChartContainer price, int plotLeft, int plotRight, int plotTop, int plotBottom)
        {
            for (int side = 0; side < 2; side++)
            {
                string text = side == 0 ? _emHighText : _emLowText;
                if (text == null) continue;
                int y = price.GetYByPrice((decimal)(side == 0 ? _emHighPrice : _emLowPrice), false);
                if (y < plotTop || y > plotBottom) continue;
                context.DrawLine(side == 0 ? _emHighPen : _emLowPen, plotLeft, y, plotRight, y);
                context.DrawString(text, _emFont, side == 0 ? EmHigh : EmLow, plotLeft + 5, y - 6 - _emTextHeight / 2);
            }
        }

        // Page: name box (right-aligned to the plot edge) + price box, 14 px high; filled with the level colour
        // and dark text for 0Γ·HVL / +Γ / −Γ / SPOT, dark fill with coloured border otherwise.
        private void DrawTags(RenderContext context, IChartContainer price, int plotRight, int plotTop, int plotBottom)
        {
            _visibleTags.Clear();
            for (int i = 0; i < _tags.Count; i++)
            {
                Tag t = _tags[i];
                int y = price.GetYByPrice((decimal)t.P, false);
                if (y <= plotTop + 4 || y >= plotBottom - 4) continue;
                t.Y = y;
                _visibleTags.Add(t);
            }
            Tags.Spread(_visibleTags, plotBottom);
            const int boxHeight = (int)Tags.BoxHeight;
            for (int i = 0; i < _visibleTags.Count; i++)
            {
                Tag t = _visibleTags[i];
                int y = (int)Math.Round(t.Y);
                Color color = FromRgb(t.Rgb);
                RenderPen border = BorderPen(t.Rgb);
                bool light = _light = DetectLight();
                bool inverse = light && t.Fill && color.R > 240 && color.G > 240 && color.B > 240; // SPOT: white on white
                if (inverse) { color = TagInk; border = BorderPen(Rgb(TagInk)); }
                Color fill = t.Fill ? color : (light ? TagLight : TagDark);
                Color nameInk = inverse ? TagPrice : t.Fill ? TagInk : (light ? Shade(color, 0.55) : color);
                Color priceInk = inverse ? TagPrice : t.Fill || light ? TagInk : TagPrice;
                int textY = y - _tagTextHeight / 2;
                var nameBox = new Rectangle(plotRight - t.LabelWidth, y - boxHeight / 2, t.LabelWidth, boxHeight);
                context.FillRectangle(fill, nameBox);
                context.DrawRectangle(border, nameBox);
                context.DrawString(t.LabelCache, _tagFont, nameInk, nameBox.Left + 5, textY);
                var priceBox = new Rectangle(plotRight, y - boxHeight / 2, _priceBoxWidth, boxHeight);
                context.FillRectangle(fill, priceBox);
                context.DrawRectangle(border, priceBox);
                context.DrawString(t.PriceCache, _tagFont, priceInk, priceBox.Left + 5, textY);
            }
        }

        // Optional (not on the page): a past day's last-row levels as faint short lines over that day's session.
        private void DrawPastDay(RenderContext context, IChartContainer price, Rectangle region, DaySnapshot day, int x0, int x1)
        {
            int left = Math.Max(region.Left, x0), right = Math.Min(region.Right, x1);
            if (right <= left) return;
            if (!_pastTags.TryGetValue(day, out List<Tag> tags))
            {
                if (_pastTags.Count > 128) _pastTags.Clear();
                int row = day.Ts.Length - 1;
                tags = Tags.Merge(Tags.Build(day.Vals[row], day.Basis[row], double.NaN, Palette(day).Tags), _showLabels);
                Measure(context, tags);
                _pastTags[day] = tags;
            }
            context.SetClip(new Rectangle(left, region.Top, right - left, region.Height));
            try
            {
                for (int i = 0; i < tags.Count; i++)
                {
                    Tag t = tags[i];
                    int y = price.GetYByPrice((decimal)t.P, false);
                    if (y < region.Top || y > region.Bottom) continue;
                    context.FillRectangle(FromRgb(t.Rgb, 90), new Rectangle(left, y, right - left, 1));
                    int width = context.MeasureString(t.LabelCache, _captionFont).Width;
                    if (SnapshotPresentation.TryPastLabelX(left, right, width, out int labelX))
                        context.DrawString(t.LabelCache, _captionFont, FromRgb(t.Rgb, 150), labelX, y - 6);
                }
            }
            finally { context.SetClip(region); }
        }

        private void DrawStatus(RenderContext context, Rectangle region)
        {
            string error = _renderError;
            if ((!_showStatus && error == null) || region.Width <= 0) return;
            if (_smallFont == null) _smallFont = new RenderFont(_fontFamily, 11f);
            LevelsEngine engine = _engine;
            string text = error != null ? "CR · 绘制错误 · " + error
                : "CR · " + (engine != null ? engine.Status : "未启动");
            Size size = context.MeasureString(text, _smallFont);
            bool right = _statusCorner == StatusCorner.TopRight || _statusCorner == StatusCorner.BottomRight;
            bool bottom = _statusCorner == StatusCorner.BottomLeft || _statusCorner == StatusCorner.BottomRight;
            int x = right ? region.Right - size.Width - 8 : region.Left + 8;
            int y = bottom ? region.Bottom - size.Height - 6 : region.Top + 6;
            Color color = error != null ? Color.FromArgb(255, 240, 82, 82) : Color.FromArgb(255, 139, 148, 167);
            context.DrawString(text, _smallFont, color, x, y);
        }
    }
}
