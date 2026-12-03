using System;
using System.Threading;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private FilteredRankDay FindFiltered(DaySnapshot day, InsightData data)
        {
            if (data == null || !data.Debounce || !_debounceRankSwitches
                || data.Threshold != Volatile.Read(ref _nearRankGap) || data.ConfirmCuts != _rankConfirmCuts
                || data.HistoryMinutes != _historyRankConfirmMinutes) return null;
            foreach (FilteredRankDay view in data.Filtered) if (ReferenceEquals(day, view.Source)) return view;
            return null;
        }

        private string FilterCaption(FilteredRankPoint point, DaySnapshot day, int row, int col = Col.C1)
        {
            double held = point.Strike + day.Basis[row], raw = day.Mapped(row, col);
            string price = PriceFormat.Drawable(held) ? LevelInsights.Number(held) : "—";
            if (point.Pending > 0) return "持" + price + " · 候" + (PriceFormat.Drawable(raw) ? LevelInsights.Number(raw) : "—") + " " + point.Pending + "/" + point.Required;
            if (point.Status == RankFilterStatus.Close) return "保持 " + price + " · 优势不足";
            if (point.Status == RankFilterStatus.Missing) return "保持 " + price + " · 缺强度";
            return "保持 " + price;
        }
    }
}
