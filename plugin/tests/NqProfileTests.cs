using System;
using System.Linq;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void NqProfileTests()
        {
            var row = Enumerable.Repeat(double.NaN, Col.Count).ToArray();
            row[Col.Spot] = 30000; row[Col.C1] = 30500; row[Col.P1] = 29900;
            var raw = new ProfileData(1000, new[] { 29200d, 29900, 29910, 29920, 30500, 30900 },
                new[] { -1d, -100, .5, 40, 200, .1 });
            var view = NqProfileView.Build(raw, row, null, 1000, true, 400, 1);
            Check(view.Bars.Select(b => b.Strike).SequenceEqual(new[] { 29900d, 29910, 29920, 30500 }),
                "compact NQ distribution omits remote noise but retains an out-of-window C1");
            Check(view.Bars.Single(b => b.Strike == 29910).Weak, "sub-percent near-price noise fades");
            Check(!view.Bars.Single(b => b.Strike == 30500).Weak, "rank strike remains prominent");
            Check(view.Bars.Single(b => b.Strike == 29900).Value == -100, "negative sign is preserved inside mixed green/red distribution");
            var held = (double[])row.Clone(); held[Col.C1] = 30900;
            var heldView = NqProfileView.Build(raw, row, held, 1000, true, 400, 1);
            Check(heldView.Bars.Any(b => b.Strike == 30900 && !b.Weak), "held display C1 remains present even when weak and far away");
            Check(NqProfileView.Build(raw, row, null, 1000, false, 400, 1).Bars.Length == 6,
                "full mode keeps the complete original distribution");
            Check(NqProfileView.Build(raw, row, null, 1001, true, 400, 1).Bars.Length == 0,
                "a stale profile cannot be drawn as the current cut");
            Check(raw.Strike.Length == 6 && raw.Value[0] == -1 && row[Col.C1] == 30500,
                "projection never rewrites raw distribution or author ranks");
            var spacing = new ProfileData(1000, new[] { 29900d, 29910, 29920, 31000 }, new[] { 1d, 2, 3, 4 });
            var spaced = NqProfileView.Build(spacing, row, null, 1000, true, 2000, 1);
            Eq(spaced.Bars.Single(b => b.Strike == 29910).HeightPoints, 7, "10-point strikes produce a 7-point bar height");
            Check(spaced.Bars.Single(b => b.Strike == 31000).HeightPoints <= 10.5,
                "large absent strike intervals never become giant solid blocks");
        }
    }
}
