using System.Drawing;
using OFT.Rendering;
using OFT.Rendering.Control;
using TT.Atas.Core;

namespace TT.Atas
{
    public partial class TtGexKeyLevels
    {
        private readonly PanelDrag _insightsDrag = new PanelDrag();

        public override StdCursor GetCursor(RenderControlMouseEventArgs e)
        {
            if (_showInsights && (_insightsDrag.TogglePressed || _insightsDrag.ToggleButton.Contains(e.Location))) return StdCursor.Hand;
            return _showInsights && (_insightsDrag.Active || _insightsDrag.Header.Contains(e.Location))
                ? StdCursor.SizeAll : base.GetCursor(e);
        }

        public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
        {
            if (_showInsights && _insightsDrag.Begin(e.Location, e.Button == RenderControlMouseButtons.Left)) return true;
            return base.ProcessMouseDown(e);
        }

        public override bool ProcessMouseMove(RenderControlMouseEventArgs e)
        {
            if (!_showInsights) { _insightsDrag.Cancel(); return base.ProcessMouseMove(e); }
            if (_insightsDrag.TogglePressed) return true;
            if (!_insightsDrag.Move(e.Location)) return base.ProcessMouseMove(e);
            StorePanelPosition(); SafeRedraw(); return true;
        }

        public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
        {
            if (e.Button != RenderControlMouseButtons.Left) return base.ProcessMouseUp(e);
            bool disclosure = _insightsDrag.TogglePressed;
            if (!_insightsDrag.End(e.Location)) return base.ProcessMouseUp(e);
            if (disclosure) { _insightsDrag.InvalidateHit(); SafeRedraw(); return true; }
            StorePanelPosition();
            OnChangeProperty(nameof(InsightsCorner));
            OnChangeProperty(nameof(InsightsOffsetX));
            OnChangeProperty(nameof(InsightsOffsetY));
            SafeRedraw(); return true;
        }

        private void StorePanelPosition()
        {
            if (Container == null) return;
            Rectangle region = Container.Region;
            _insightsCorner = StatusCorner.TopLeft;
            _insightsOffsetX = System.Math.Max(0, _insightsDrag.Bounds.Left - region.Left - 12);
            _insightsOffsetY = System.Math.Max(0, _insightsDrag.Bounds.Top - region.Top - 12);
        }
    }
}
