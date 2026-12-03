using System.Drawing;
using TT.Atas.Core;

namespace TT.Atas.Tests
{
    internal static partial class Program
    {
        private static void PanelDisclosureTests()
        {
            var surface = new Rectangle(0, 0, 900, 700);
            var full = new Rectangle(12, 12, 420, 300);
            var panel = new PanelDrag();
            panel.Bind(surface, full, 40);
            Check(panel.Bounds.Height == 300, "new indicator shows the full insight body");
            var button = new Point(412, 32);
            Check(panel.Begin(button, true) && !panel.Active, "minimize button consumes press without starting chart or panel drag");
            panel.End(button);
            panel.Bind(surface, full, 40);
            Check(panel.Bounds == new Rectangle(12, 12, 420, 40), "release minimizes to the header at the same location");
            Check(!panel.Begin(new Point(20, 100), true), "hidden body releases its space to the chart");
            panel.Begin(button, true);
            panel.End(new Point(800, 500));
            panel.Bind(surface, full, 40);
            Check(panel.Bounds.Height == 40, "releasing outside cancels restore");
            panel.Begin(button, true);
            panel.End(button);
            panel.Bind(surface, full, 40);
            Check(panel.Bounds.Height == 300, "second completed click restores full content");
            panel.Begin(new Point(100, 32), true);
            panel.End(new Point(150, 62));
            Check(panel.Bounds.Location == new Point(62, 42) && panel.Bounds.Height == 300,
                "ordinary header drag still moves the expanded panel");
            panel.Bind(surface, full, 40);
            panel.Begin(button, true); panel.End(button);
            var other = new PanelDrag(); other.Bind(surface, full, 40);
            Check(other.Bounds.Height == 300, "ES and NQ instances do not share minimized state");
            panel.InvalidateHit();
            Check(!panel.Begin(button, true), "invisible panel leaves no stale minimize target");
        }
    }
}
