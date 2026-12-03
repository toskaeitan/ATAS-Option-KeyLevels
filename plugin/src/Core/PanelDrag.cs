using System;
using System.Drawing;

namespace TT.Atas.Core
{
    // Header-only chart overlay interaction. No market data or calculations are changed.
    public sealed class PanelDrag
    {
        public bool Active { get; private set; }
        public bool Collapsed { get; private set; }
        public bool TogglePressed { get; private set; }
        public Rectangle Bounds { get; private set; }
        public Rectangle Header { get; private set; }
        public Rectangle ToggleButton { get; private set; }
        private Rectangle _surface, _origin;
        private Point _press;

        public static Rectangle Place(Rectangle surface, int width, int height, bool right, bool bottom, int offsetX, int offsetY)
        {
            int x = right ? surface.Right - width - 12 - offsetX : surface.Left + 12 + offsetX;
            int y = bottom ? surface.Bottom - height - 12 - offsetY : surface.Top + 12 + offsetY;
            return Fit(surface, new Rectangle(x, y, width, height));
        }

        private static Rectangle Fit(Rectangle surface, Rectangle bounds)
        {
            int w = Math.Min(bounds.Width, Math.Max(1, surface.Width - 24));
            int h = Math.Min(bounds.Height, Math.Max(1, surface.Height - 24));
            int x = Math.Max(surface.Left + 12, Math.Min(bounds.Left, surface.Right - w - 12));
            int y = Math.Max(surface.Top + 12, Math.Min(bounds.Top, surface.Bottom - h - 12));
            return new Rectangle(x, y, w, h);
        }

        public void Bind(Rectangle surface, Rectangle bounds, int headerHeight)
        {
            _surface = surface;
            if (Collapsed) bounds.Height = Math.Min(headerHeight, bounds.Height);
            Bounds = Fit(surface, bounds);
            Header = new Rectangle(Bounds.Left, Bounds.Top, Bounds.Width, Math.Min(headerHeight, Bounds.Height));
            int size = Math.Min(24, Header.Height);
            ToggleButton = new Rectangle(Header.Right - size - 8, Header.Top + (Header.Height - size) / 2, size, size);
        }

        public void InvalidateHit() { Header = ToggleButton = Rectangle.Empty; }
        public bool Begin(Point point, bool left)
        {
            if (!left || !Header.Contains(point)) return false;
            if (ToggleButton.Contains(point)) { TogglePressed = true; return true; }
            _origin = Bounds; _press = point; Active = true; return true;
        }

        public bool Move(Point point)
        {
            if (!Active) return false;
            Bounds = Fit(_surface, new Rectangle(_origin.X + point.X - _press.X,
                _origin.Y + point.Y - _press.Y, Bounds.Width, Bounds.Height));
            return true;
        }

        public bool End(Point point)
        {
            if (TogglePressed)
            {
                TogglePressed = false;
                if (ToggleButton.Contains(point)) Collapsed = !Collapsed;
                return true;
            }
            if (!Move(point)) return false;
            Active = false; return true;
        }

        public void Cancel() { Active = TogglePressed = false; InvalidateHit(); }
    }
}
