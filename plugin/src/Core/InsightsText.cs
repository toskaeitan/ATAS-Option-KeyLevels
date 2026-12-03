using System;
using System.Collections.Generic;

namespace TT.Atas.Core
{
    public static class InsightsText
    {
        public static string[] Build(DaySnapshot day, int row, long asOf, ReactionStudy study,
            ObservationRecord[] records, string error, bool strength, bool changes, bool validation, bool observed, bool detail)
        {
            var lines = new List<string> { "CR 关键位洞察", SnapshotPresentation.Caption(day, asOf) + " · 作者原算法" };
            ProfileData profile = day.Profile;
            if (profile == null || profile.Ts != day.Ts[row])
            {
                profile = null;
                foreach (ObservationRecord r in records)
                    if (r.Ts == day.Ts[row] && r.Epoch == day.Epoch && r.Profile != null
                        && LevelInsights.SameRow(r.Row, day.Vals[row])) { profile = r.Profile; break; }
            }
            if (strength)
            {
                foreach (bool call in new[] { true, false })
                {
                    string name = call ? "C1" : "P1";
                    int col = call ? Col.C1 : Col.P1;
                    StrengthGap g = LevelInsights.Strength(day.Vals[row], day.Ts[row], profile, call);
                    string p = LevelInsights.Finite(day.Mapped(row, col)) ? LevelInsights.Number(day.Mapped(row, col)) : "—";
                    lines.Add(name + " " + p + (g.Available
                        ? " · 领先" + name[0] + "2 " + LevelInsights.Number(g.GapPercent) + "% · 已维持" + LevelInsights.TenureMinutes(day, row, col) + "分"
                        : " · " + g.Reason));
                    if (g.Available && detail) lines.Add("  |Vol GEX| " + LevelInsights.Number(g.Leader) + " / " + LevelInsights.Number(g.RunnerUp) + "（作者缩放单位）");
                }
            }
            if (changes)
            {
                lines.Add("最近变化");
                lines.Add(LevelInsights.LatestChange(day, row, Col.C1, "C1"));
                lines.Add(LevelInsights.LatestChange(day, row, Col.P1, "P1"));
                foreach (int col in new[] { Col.C1, Col.P1 })
                    for (int i = row; i > 0; i--)
                    {
                        if (day.Ts[i] - day.Ts[i - 1] != 60) break;
                        if (day.Vals[i][col] == day.Vals[i - 1][col]) continue;
                        string name = col == Col.C1 ? "C1" : "P1";
                        if (i < row && day.Basis[row] != day.Basis[row - 1])
                            lines.Add("最近排名 " + NyTime.FormatHm(day.Ts[i]) + " " + LevelInsights.Change(day.Vals[i - 1], day.Basis[i - 1], day.Vals[i], day.Basis[i], col, name));
                        ProfileData oldProfile = null, newProfile = null;
                        foreach (ObservationRecord r in records)
                        {
                            if (r.Epoch != day.Epoch) continue;
                            if (r.Ts == day.Ts[i - 1] && LevelInsights.SameRow(r.Row, day.Vals[i - 1])) oldProfile = r.Profile;
                            if (r.Ts == day.Ts[i] && LevelInsights.SameRow(r.Row, day.Vals[i])) newProfile = r.Profile;
                        }
                        lines.Add(LevelInsights.CompareProfiles(oldProfile, newProfile, day.Vals[i - 1][col], day.Vals[i][col]));
                        break;
                    }
            }
            if (validation)
            {
                lines.Add(observed ? "历史验证 · 本机首次观察实时样本" : "历史验证 · 服务历史重算样本");
                lines.Add("5分 / 15分：结束在该位上方比例（非胜率）");
                foreach (string role in new[] { "C1", "P1", "Ab1", "普通" })
                {
                    ReactionSummary five = study.Summary(role, observed, 5, asOf), fifteen = study.Summary(role, observed, 15, asOf);
                    lines.Add(role + " 5分 " + Result(five) + " · 15分 " + Result(fifteen));
                    if (detail && five.Count > 0) lines.Add("  后续5分 上行" + LevelInsights.Number(five.MeanUp) + " / 下行" + LevelInsights.Number(five.MeanDown) + "点（均值）");
                    if (detail && fifteen.Count > 0) lines.Add("  后续15分 上行" + LevelInsights.Number(fifteen.MeanUp) + " / 下行" + LevelInsights.Number(fifteen.MeanDown) + "点（均值）");
                }
                int observedCount = 0;
                foreach (ObservationRecord r in records) if (r.SeenAt <= asOf) observedCount++;
                lines.Add(study.ValidBars == 0 ? study.Note : "近30个图表交易日；每位每日首次触及");
                lines.Add("本机已观察 " + observedCount + " 个分钟切点；缺口/未完成窗口不计");
                if (!observed) lines.Add("历史重算不等于当时实时发布结果");
                lines.Add("普通：邻近非排名执行价，仅描述性对照");
            }
            if (!string.IsNullOrEmpty(error)) lines.Add(error);
            return lines.ToArray();
        }

        private static string Result(ReactionSummary s)
        { return (s.Count == 0 ? "—" : LevelInsights.Number(s.AbovePercent) + "%") + " (n=" + s.Count + ")"; }
    }
}
