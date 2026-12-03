// Pure logic: no ATAS dependency. SPX → chart price basis, heat-trail maths and right-edge tag layout,
// ported from tools/opra_gex/quarter_trails_template.html (drawChart) and quarter_trails_page.py (day_file).
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace TT.Atas.Core
{
    public enum BasisMode
    {
        [Display(Name = "最近5分钟中位数")] Trailing5 = 3,
        [Display(Name = "当日滚动中位数")] RunningMedian = 0,
        [Display(Name = "逐行")] PerRow = 1,
        [Display(Name = "手动")] Manual = 2,
    }

    public static class BasisCalc
    {
        public const int TrailingWindow = 5;

        /// <summary>
        /// The page's rule (pandas rolling(5, min_periods=1).median()): median of the samples among the last
        /// `window` rows up to and including the row. Causal. Where that window holds no sample at all
        /// (charts coarser than 1 minute), the most recent earlier value is carried instead of leaving a hole;
        /// NaN while the day has no sample yet.
        /// </summary>
        public static double[] TrailingMedian(IReadOnlyList<double> samples, int window = TrailingWindow)
        {
            var result = new double[samples.Count];
            var buf = new double[window];
            double carry = double.NaN;
            for (int i = 0; i < result.Length; i++)
            {
                int n = 0;
                for (int j = Math.Max(0, i - window + 1); j <= i; j++)
                    if (!double.IsNaN(samples[j])) buf[n++] = samples[j];
                if (n > 0)
                {
                    Array.Sort(buf, 0, n);
                    carry = (n & 1) == 1 ? buf[n / 2] : (buf[n / 2 - 1] + buf[n / 2]) * 0.5;
                }
                result[i] = carry;
            }
            return result;
        }

        /// <summary>
        /// Causal running median: out[i] is the median of the non-NaN samples[0..i]; NaN while the day has
        /// no sample yet. A later sample never changes an earlier output.
        /// </summary>
        public static double[] RunningMedian(IReadOnlyList<double> samples)
        {
            var result = new double[samples.Count];
            var sorted = new List<double>(samples.Count);
            for (int i = 0; i < result.Length; i++)
            {
                double s = samples[i];
                if (!double.IsNaN(s))
                {
                    int at = sorted.BinarySearch(s);
                    sorted.Insert(at < 0 ? ~at : at, s);
                }
                int n = sorted.Count;
                result[i] = n == 0 ? double.NaN
                    : (n & 1) == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) * 0.5;
            }
            return result;
        }

        /// <summary>Each row uses its own sample; a row without one carries the most recent earlier sample.</summary>
        public static double[] PerRow(IReadOnlyList<double> samples)
        {
            var result = new double[samples.Count];
            double last = double.NaN;
            for (int i = 0; i < result.Length; i++)
            {
                if (!double.IsNaN(samples[i])) last = samples[i];
                result[i] = last;
            }
            return result;
        }

        public static double[] Manual(int count, double basis)
        {
            var result = new double[count];
            for (int i = 0; i < count; i++) result[i] = basis;
            return result;
        }

        public static double[] Compute(BasisMode mode, IReadOnlyList<double> samples, double manual)
        {
            switch (mode)
            {
                case BasisMode.Manual: return Manual(samples.Count, manual);
                case BasisMode.PerRow: return PerRow(samples);
                case BasisMode.RunningMedian: return RunningMedian(samples);
                default: return TrailingMedian(samples);
            }
        }
    }

    public static class PriceFormat
    {
        public static bool Drawable(double price) { return !double.IsNaN(price) && Math.Abs(price) < 1e7; }

        /// <summary>The page's toFixed(2).</summary>
        public static string Fixed2(double price) { return price.ToString("0.00", CultureInfo.InvariantCulture); }
    }

    /// <summary>The five trailed levels, in the page's KINDS order.</summary>
    public static class Kinds
    {
        public const int Count = 5;
        public const int ZeroGamma = 0, LongGamma = 1, ShortGamma = 2, C1 = 3, P1 = 4;
        public static readonly int[] LevelCol = { Col.ZeroGamma, Col.LongGamma, Col.ShortGamma, Col.C1, Col.P1 };
        public static readonly int[] MagnitudeCol = { Col.MZeroGamma, Col.MLongGamma, Col.MShortGamma, Col.MC1, Col.MP1 };
        public static readonly string[] TagName = { "0Γ·HVL", "+Γ", "−Γ", "C1", "P1" };
        /// <summary>Page colours 0xRRGGBB: zg, pos, neg, cw, pw.</summary>
        public static readonly int[] Rgb = { 0xF37021, 0x22D3EE, 0xE879F9, 0x22C55E, 0xEF4444 };
        public static bool IsMain(int kind) { return kind <= ShortGamma; }
    }

    /// <summary>Heat-trail formulas of drawChart.</summary>
    public static class Heat
    {
        /// <summary>Intensity buckets (a = bucket / MaxBucket); the page's sprite colour uses round(a·6).</summary>
        public const int MaxBucket = 12;
        public const int Layers = 4;
        /// <summary>Outer edge of each stacked rectangle as a fraction of the sprite's vertical radius, wide → core.</summary>
        public static readonly double[] LayerEdge = { 0.92, 0.70, 0.45, 0.22 };
        private static readonly double[] LayerMid = { 0.81, 0.575, 0.335, 0.11 };
        // Radial gradient stops of the page's sprite: (radius fraction, alpha).
        private static readonly double[] StopAt = { 0, 0.25, 0.5, 0.75, 0.92, 1 };
        private static readonly double[] StopAlpha = { 0.42, 0.32, 0.18, 0.06, 0.015, 0 };
        private static readonly double[] Lighten = { 0.12, 0.10, 0.08 };

        /// <summary>thick = 0.65·min(0.022·PH, max(0.01·PH, 0.55·0.015·PH + 0.3·strikePx)).</summary>
        public static double Thickness(double plotHeight, double strikePx)
        {
            return 0.65 * Math.Min(0.022 * plotHeight, Math.Max(0.01 * plotHeight, 0.55 * 0.015 * plotHeight + 0.3 * strikePx));
        }

        /// <summary>Sprite size for a bar of pixel width f: w = max(1.6·thick, 1.6·f)·1.35, h = thick·1.35.</summary>
        public static double SpriteWidth(double thick, double f) { return Math.Max(1.6 * thick, 1.6 * f) * 1.35; }
        public static double SpriteHeight(double thick) { return thick * 1.35; }

        /// <summary>Cap the heat band in drawing pixels, including one pixel for the glow.</summary>
        public static double TrailHeight(double spriteHeight, int lineWidth)
        {
            return Math.Min(spriteHeight, lineWidth + 1.0);
        }

        /// <summary>Join real consecutive 0Γ observations within one published session.</summary>
        public static bool CanJoinZeroGamma(DaySnapshot before, int first, DaySnapshot after, int last)
        {
            if (before == null || !ReferenceEquals(before, after) || first >= last) return false;
            if (!PriceFormat.Drawable(after.Mapped(first, Col.ZeroGamma))) return false;
            for (int i = first + 1; i <= last; i++)
                if (after.Ts[i] - after.Ts[i - 1] != 60 || !PriceFormat.Drawable(after.Mapped(i, Col.ZeroGamma)))
                    return false;
            return true;
        }

        /// <summary>a = (min(max(iv, 0.058·peak) / peak, 1))^0.62; 0.5 when no magnitude is known at all.</summary>
        public static double Intensity(double magnitude, double peak)
        {
            if (!(peak > 0)) return 0.5;
            double v = Math.Max(double.IsNaN(magnitude) ? 0 : magnitude, 0.058 * peak);
            return Math.Pow(Math.Min(v / peak, 1), 0.62);
        }

        public static int Bucket(double a) { return (int)Math.Round(a * MaxBucket); }

        /// <summary>Sprite colour: rgb lightened by k·(255−c)·[0.12, 0.10, 0.08] with k = round(a·6)/6.</summary>
        public static int LightenRgb(int rgb, double a)
        {
            double k = Math.Round(a * 6) / 6;
            int result = 0;
            for (int i = 0; i < 3; i++)
            {
                int c = (rgb >> (16 - 8 * i)) & 0xFF;
                int v = (int)Math.Min(255, Math.Round(c + k * (255 - c) * Lighten[i]));
                result |= v << (16 - 8 * i);
            }
            return result;
        }

        public static double SpriteAlpha(double radius)
        {
            if (radius >= 1) return 0;
            for (int i = 1; i < StopAt.Length; i++)
                if (radius <= StopAt[i])
                    return StopAlpha[i - 1] + (StopAlpha[i] - StopAlpha[i - 1]) * (radius - StopAt[i - 1]) / (StopAt[i] - StopAt[i - 1]);
            return 0;
        }

        /// <summary>
        /// Opacity the page reaches along a horizontal run at vertical offset v (fraction of the sprite's
        /// vertical radius): sprites of width w every f pixels, each drawn twice with globalAlpha
        /// 0.28 + 0.64·a, the trail layer composited at 0.95. Averaged over two horizontal phases.
        /// </summary>
        public static double BandAlpha(double a, double v, double spritesPerHalfWidth)
        {
            double ga = 0.28 + 0.64 * a, total = 0;
            for (int phase = 0; phase < 2; phase++)
            {
                double through = 1;
                int reach = (int)Math.Ceiling(spritesPerHalfWidth) + 1;
                for (int j = -reach; j <= reach; j++)
                {
                    double u = (j + phase * 0.5) / spritesPerHalfWidth; // horizontal offset / (w/2)
                    double one = ga * SpriteAlpha(Math.Sqrt(u * u + v * v));
                    through *= (1 - one) * (1 - one);
                }
                total += 1 - through;
            }
            return 0.95 * total / 2;
        }

        /// <summary>
        /// Alpha of each stacked rectangle (wide faint → narrow core) so that the composite inside every
        /// band equals BandAlpha at that band's middle. spritesPerHalfWidth = (w/2) / f.
        /// </summary>
        public static void LayerAlphas(double a, double spritesPerHalfWidth, double[] alphas)
        {
            double below = 0;
            for (int l = 0; l < Layers; l++)
            {
                double target = Math.Max(below, Math.Min(0.98, BandAlpha(a, LayerMid[l], spritesPerHalfWidth)));
                alphas[l] = 1 - (1 - target) / (1 - below);
                below = target;
            }
        }
    }

    public struct TagIn
    {
        /// <summary>Chart price (unrounded).</summary>
        public double P;
        public string Text;
        public int Rgb;
        public bool Fill;

        public TagIn(double p, string text, int rgb, bool fill) { P = p; Text = text; Rgb = rgb; Fill = fill; }
    }

    public sealed class Tag
    {
        public double P;
        public readonly List<string> Names = new List<string>(3);
        public int Rgb;
        public bool Fill;
        /// <summary>Pixel centre after spreading.</summary>
        public double Y;
        public string Label { get { return string.Join("·", Names); } }
        public string PriceText { get { return PriceFormat.Fixed2(P); } }
        // Render-side cache (text and measured widths), filled by the drawing code.
        public string LabelCache, PriceCache;
        public int LabelWidth;
    }

    public sealed class TagOptions
    {
        public readonly bool[] ShowKind = { true, true, true, true, true };
        public readonly int[] KindRgb = (int[])Kinds.Rgb.Clone();
        /// <summary>The page's "labels" switch: off keeps only the filled tags (0Γ·HVL, +Γ, −Γ, SPOT).</summary>
        public bool Labels = true;
        public bool Ab = true;
        public bool Walls = true;
        /// <summary>C/P ranks shown (the page shows up to 3).</summary>
        public int Ranks = 3;
        public bool Oi;
        public bool Spot = true;
        public int OiRgb = 0x94A3B8;
    }

    public static class Tags
    {
        public const int AbRgb = 0xC084FC, CallRgb = 0x86EFAC, PutRgb = 0xFCA5A5, SpotRgb = 0xFFFFFF;
        public const double MergeDistance = 0.3;
        public const int MaxNames = 3;
        public const double BoxHeight = 14;

        /// <summary>
        /// Tags of one row in the page's order: the five trailed levels, then Ab1–3, C2…, P2…, (COI/POI),
        /// then SPOT. `spot` is the chart price for the SPOT tag (NaN = none).
        /// </summary>
        public static List<TagIn> Build(double[] row, double basis, double spot, TagOptions o)
        {
            var tags = new List<TagIn>(20);
            if (double.IsNaN(basis)) return tags;
            for (int k = 0; k < Kinds.Count; k++)
                if (o.ShowKind[k]) Add(tags, row[Kinds.LevelCol[k]] + basis, Kinds.TagName[k], o.KindRgb[k], Kinds.IsMain(k));
            if (o.Labels)
            {
                if (o.Ab)
                    for (int i = 0; i < 3; i++) Add(tags, row[Col.Ab1 + i] + basis, "Ab" + (i + 1), AbRgb, false);
                int ranks = o.Walls ? Math.Max(1, Math.Min(6, o.Ranks)) : 1;
                for (int i = 1; i < ranks; i++) Add(tags, row[Col.C1 + i] + basis, "C" + (i + 1), CallRgb, false);
                for (int i = 1; i < ranks; i++) Add(tags, row[Col.P1 + i] + basis, "P" + (i + 1), PutRgb, false);
                if (o.Oi)
                {
                    Add(tags, row[Col.Coi] + basis, "COI", o.OiRgb, false);
                    Add(tags, row[Col.Poi] + basis, "POI", o.OiRgb, false);
                }
            }
            if (o.Spot) Add(tags, spot, "SPOT", SpotRgb, true);
            return tags;
        }

        private static void Add(List<TagIn> tags, double p, string text, int rgb, bool fill)
        {
            if (PriceFormat.Drawable(p)) tags.Add(new TagIn(p, text, rgb, fill));
        }

        /// <summary>
        /// The page's merge: a tag within 0.3 of an already merged one joins it (at most 3 names; a filled
        /// member makes the merged tag filled with its colour); with labels off only filled tags remain.
        /// </summary>
        public static List<Tag> Merge(IReadOnlyList<TagIn> tags, bool labels)
        {
            var merged = new List<Tag>(tags.Count);
            for (int i = 0; i < tags.Count; i++)
            {
                TagIn t = tags[i];
                if (!labels && !t.Fill) continue;
                Tag m = null;
                for (int j = 0; j < merged.Count; j++)
                    if (Math.Abs(merged[j].P - t.P) < MergeDistance) { m = merged[j]; break; }
                if (m != null)
                {
                    if (m.Names.Count < MaxNames) m.Names.Add(t.Text);
                    if (t.Fill && !m.Fill) { m.Fill = true; m.Rgb = t.Rgb; }
                }
                else
                {
                    m = new Tag { P = t.P, Rgb = t.Rgb, Fill = t.Fill };
                    m.Names.Add(t.Text);
                    merged.Add(m);
                }
            }
            return merged;
        }

        /// <summary>
        /// The page's two-pass spreading. Input: tags with Y set to their true pixel position, inside the
        /// plot. Sorts by Y, pushes each tag at least hh+1 below the previous one, then pulls back up from
        /// the bottom limit (plotBottom − 2).
        /// </summary>
        public static void Spread(List<Tag> visible, double plotBottom, double hh = BoxHeight)
        {
            for (int i = 1; i < visible.Count; i++) // stable insertion sort, no allocation
            {
                Tag t = visible[i];
                int j = i - 1;
                while (j >= 0 && visible[j].Y > t.Y) { visible[j + 1] = visible[j]; j--; }
                visible[j + 1] = t;
            }
            double prev = double.NegativeInfinity;
            for (int i = 0; i < visible.Count; i++)
            {
                visible[i].Y = Math.Max(visible[i].Y, prev + hh + 1);
                prev = visible[i].Y;
            }
            double lim = plotBottom - 2;
            for (int i = visible.Count - 1; i >= 0; i--)
            {
                if (visible[i].Y > lim - hh / 2) visible[i].Y = lim - hh / 2;
                lim = visible[i].Y - hh / 2 - 1;
            }
        }
    }
}
