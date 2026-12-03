using System.ComponentModel.DataAnnotations;
using System.Drawing;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using ATAS.Indicators;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private bool _showRankArrows = true;
        private readonly RenderPen[,] _rankArrowPens = new RenderPen[2, 2];
        private readonly RenderPen[,] _rankHistoryPens = new RenderPen[2, 2];
        private RenderPen _verifiedInkPen;
        private Color _verifiedInkColor;
        private int _arrowSettings = -1;

        [Display(Name = "在图表标记排名换位箭头", GroupName = GroupInsights, Order = 6,
            Description = "箭头表示C1/P1排名执行价变化，不是买卖信号。基差移动不画换位箭头。")]
        public bool ShowRankArrows { get { return _showRankArrows; } set { _showRankArrows = value; Changed(); } }

        private ProfileData VisualProfile(DaySnapshot day, int row, InsightData data)
        {
            if (day.Profile != null && day.Profile.Ts == day.Ts[row]) return day.Profile;
            if (data != null)
                foreach (ObservationRecord r in data.Records)
                    if (r.Ts == day.Ts[row] && r.Epoch == day.Epoch && LevelInsights.SameRow(r.Row, day.Vals[row])) return r.Profile;
            return null;
        }

        private void EnsureArrowPens()
        {
            if (_arrowSettings == _settingsVersion) return;
            _arrowSettings = _settingsVersion;
            SetRankArrowPens(0, 0, _c1Color);
            SetRankArrowPens(0, 1, _p1Color);
            SetRankArrowPens(1, 0, OvernightCall);
            SetRankArrowPens(1, 1, OvernightPut);
        }

        private void SetRankArrowPens(int session, int side, Color color)
        {
            _rankArrowPens[session, side] = new RenderPen(color, 1.5f);
            _rankHistoryPens[session, side] = new RenderPen(Color.FromArgb(100, color), 1f);
        }

        private int DrawRankLabel(RenderContext c, RenderFont font, Color ink, string role,
            bool qualified, bool verified, int x, int y)
        {
            string text = role + (qualified && !verified ? "≈" : "");
            c.DrawString(text, font, ink, x, y);
            int width = c.MeasureString(text, font).Width;
            if (qualified && verified)
            {
                DrawVerified(c, VerificationPen(ink), x + width + 3, y + c.MeasureString("Ag", font).Height / 2);
                width += 17;
            }
            return width;
        }

        private RenderPen VerificationPen(Color ink)
        {
            if (_verifiedInkPen == null || _verifiedInkColor != ink)
            { _verifiedInkColor = ink; _verifiedInkPen = new RenderPen(ink, 1.5f); }
            return _verifiedInkPen;
        }

        private static void DrawVerified(RenderContext c, RenderPen pen, int x, int y)
        {
            // ATAS's configured font may lack U+2713; draw the qualifier independently of glyph support.
            c.DrawLine(pen, x, y, x + 4, y + 4);
            c.DrawLine(pen, x + 4, y + 4, x + 11, y - 5);
        }

        private void DrawRankArrows(RenderContext context, IChartContainer price, StoreSnapshot snapshot, int n, int offset, InsightData data)
        {
            if (!_showRankArrows || !_minuteStudy) return;
            EnsureArrowPens(); int marks = 0;
            Color label = DetectLight() ? Color.FromArgb(36, 44, 56) : Color.FromArgb(223, 230, 239);
            for (int i = snapshot.Days.Length - 1; i >= 0 && marks < 64; i--)
            {
                DaySnapshot d = snapshot.Days[i];
                int session = d.Overnight ? 1 : 0;
                FilteredRankDay filtered = FindFiltered(d, data);
                if (_debounceRankSwitches && filtered == null) continue;
                for (int r = d.Ts.Length - 1; r > 0; r--)
                {
                    if (d.Ts[r] > _bStart[n - 1]) continue;
                    if (d.Ts[r] < _bStart[0]) break;
                    if (!_debounceRankSwitches && d.Ts[r] - d.Ts[r - 1] != 60) continue;
                    if (marks >= 64) break;
                    for (int k = 0; k < 2 && marks < 64; k++)
                    {
                        int col = k == 0 ? Col.C1 : Col.P1;
                        FilteredRankPoint point = filtered == null ? null : k == 0 ? filtered.Call[r] : filtered.Put[r];
                        if (_debounceRankSwitches ? !point.Switch : d.Vals[r][col] == d.Vals[r - 1][col]) continue;
                        double old = _debounceRankSwitches ? point.LastMovement.OldPrice : d.Mapped(r - 1, col);
                        double current = _debounceRankSwitches ? point.LastMovement.NewPrice : d.Mapped(r, col);
                        if (!PriceFormat.Drawable(old) || !PriceFormat.Drawable(current)) continue;
                        int published = VisualInsights.PublishedBar(_bStart, n, d.Ts[r]);
                        if (published < 0) continue;
                        int x = _bX[published] + offset, y0 = price.GetYByPrice((decimal)old, false), y1 = price.GetYByPrice((decimal)current, false);
                        RenderPen pen = _debounceRankSwitches && !point.StrengthVerified
                            ? _rankHistoryPens[session, k]
                            : _rankArrowPens[session, k];
                        context.DrawLine(pen, x, y0, x, y1);
                        if (y1 == y0) context.DrawLine(pen, x - 4, y1, x + 4, y1);
                        else
                        {
                            int side = y1 < y0 ? 5 : -5;
                            context.DrawLine(pen, x - 4, y1 + side, x, y1); context.DrawLine(pen, x + 4, y1 + side, x, y1);
                        }
                        if (_smallFont != null) DrawRankLabel(context, _smallFont, label, k == 0 ? "C1" : "P1",
                            _debounceRankSwitches, _debounceRankSwitches && point.StrengthVerified, x + 5, y1);
                        marks++;
                    }
                }
            }
        }
    }
}
