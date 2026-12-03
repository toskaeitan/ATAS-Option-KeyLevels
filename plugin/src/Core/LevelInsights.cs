// Derived explanations only. Does not rank, replace or smooth the author's levels.
using System;
using System.Globalization;

namespace TT.Atas.Core
{
    public sealed class StrengthGap
    {
        public bool Available;
        public double Leader, RunnerUp, GapPercent;
        public string Reason = "";
    }

    public static class LevelInsights
    {
        public static bool NearRank(StrengthGap gap, double threshold)
        { return gap.Available && threshold > 0 && Finite(gap.GapPercent) && gap.GapPercent < threshold; }
        public static bool Finite(double x) { return !double.IsNaN(x) && !double.IsInfinity(x); }
        public static string Number(double x) { return x.ToString("0.##", CultureInfo.InvariantCulture); }

        private static bool Exact(ProfileData p, double strike, out double value)
        {
            value = double.NaN;
            if (!Finite(strike)) return false;
            for (int i = 0; i < p.Strike.Length; i++)
                if (p.Strike[i] == strike && Finite(p.Value[i])) { value = p.Value[i]; return true; }
            return false;
        }

        public static StrengthGap Strength(double[] row, long ts, ProfileData profile, bool call)
        {
            var r = new StrengthGap();
            int col = call ? Col.C1 : Col.P1;
            if (profile == null || profile.Ts != ts) { r.Reason = "该时刻分布未提供"; return r; }
            if (row == null || row.Length < Col.Count || !Exact(profile, row[col], out double a)
                || !Exact(profile, row[col + 1], out double b)) { r.Reason = "两级强度未齐全"; return r; }
            if ((call && (a <= 0 || b <= 0)) || (!call && (a >= 0 || b >= 0))
                || Math.Abs(a) < Math.Abs(b)) { r.Reason = "排名与分布未对齐"; return r; }
            r.Leader = Math.Abs(a); r.RunnerUp = Math.Abs(b);
            r.GapPercent = (r.Leader - r.RunnerUp) / r.RunnerUp * 100;
            if (!Finite(r.GapPercent)) { r.Reason = "强度差距不可计算"; return r; }
            r.Available = true;
            return r;
        }

        public static string Change(double[] before, double oldBasis, double[] after, double basis, int col, string name)
        {
            if (!Finite(before[col]) || !Finite(after[col]) || !Finite(oldBasis) || !Finite(basis))
                return name + "：关键位或基差缺失";
            double oldStrike = before[col], strike = after[col];
            if (oldStrike != strike)
            {
                string promoted = "";
                for (int i = 1; i < 6; i++)
                    if (before[col + i] == strike) { promoted = "（原" + name[0] + (i + 1) + "升为" + name + "）"; break; }
                return name + " 排名换位 " + Number(oldStrike + oldBasis) + " → " + Number(strike + basis)
                    + promoted + "；成交/Gamma归因未提供";
            }
            double d = basis - oldBasis;
            return Math.Abs(d) > 1e-8
                ? name + " 执行价未变；基差 " + (d > 0 ? "+" : "") + Number(d) + " 点"
                : name + " 执行价和映射未变";
        }

        public static string LatestChange(DaySnapshot day, int row, int col, string name)
        {
            if (row <= 0) return name + "：等待相邻分钟";
            for (int i = row; i > 0; i--)
            {
                if (day.Ts[i] - day.Ts[i - 1] != 60) return name + "：相邻分钟缺失";
                if (day.Vals[i][col] != day.Vals[i - 1][col] || day.Basis[i] != day.Basis[i - 1])
                    return NyTime.FormatHm(day.Ts[i]) + " " + Change(day.Vals[i - 1], day.Basis[i - 1], day.Vals[i], day.Basis[i], col, name);
            }
            return Change(day.Vals[row - 1], day.Basis[row - 1], day.Vals[row], day.Basis[row], col, name);
        }

        public static int TenureMinutes(DaySnapshot day, int row, int col)
        {
            int first = row;
            while (first > 0 && day.Vals[first - 1][col] == day.Vals[row][col] && day.Ts[first] - day.Ts[first - 1] == 60) first--;
            return (int)((day.Ts[row] - day.Ts[first]) / 60);
        }

        public static bool SameRow(double[] a, double[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i] && !(double.IsNaN(a[i]) && double.IsNaN(b[i]))) return false;
            return true;
        }

        public static string BasisCaption(double current, double previous, BasisMode mode)
        {
            string method = mode == BasisMode.Trailing5 ? "5分中位数" : mode == BasisMode.RunningMedian ? "当日中位数"
                : mode == BasisMode.Manual ? "手动" : "逐行";
            string value = Finite(current) ? (current >= 0 ? "+" : "") + Number(current) : "—";
            string text = "映射基差(" + method + ") " + value;
            if (Finite(current) && Finite(previous))
            {
                double delta = current - previous;
                text += " · Δ" + (delta >= 0 ? "+" : "") + Number(delta);
            }
            return text;
        }

        public static string CompareProfiles(ProfileData before, ProfileData after, double oldStrike, double newStrike)
        {
            if (before == null || after == null || after.Ts - before.Ts != 60
                || !Exact(before, oldStrike, out double oldBefore) || !Exact(after, oldStrike, out double oldAfter)
                || !Exact(before, newStrike, out double newBefore) || !Exact(after, newStrike, out double newAfter))
                return "相邻加权强度比较未提供";
            string change = Math.Abs(oldAfter) < Math.Abs(oldBefore) ? "下降" : Math.Abs(oldAfter) > Math.Abs(oldBefore) ? "增加" : "未减";
            return "已接收比较：原位|GEX| " + Number(Math.Abs(oldBefore)) + " → " + Number(Math.Abs(oldAfter)) + "（" + change + "）；新位 "
                + Number(Math.Abs(newBefore)) + " → " + Number(Math.Abs(newAfter));
        }
    }
}
