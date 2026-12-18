using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using WorkCtlNext.Workspaces;

namespace WorkCtlTerminal.Workspaces;

/// <summary>
/// Lightweight, non-hit-testable WPF Adorner rendered during native internal tab drag-and-drop.
/// Shows:
/// 1) A subtle Quiet Graphite / High-Contrast floating tab preview pill following the pointer.
/// 2) The active drop target visual: a crisp vertical insertion marker in a tab strip,
///    a centered highlight overlay, or a half-pane directional edge docking preview.
/// </summary>
internal sealed class TabDockAdorner : Adorner
{
    private readonly string _tabTitle;
    private Point _cursorPos;
    private Rect? _dropHighlightRect;
    private bool _isInsertionBar;

    public TabDockAdorner(UIElement adornedElement, string tabTitle, Point initialCursor)
        : base(adornedElement)
    {
        _tabTitle = string.IsNullOrWhiteSpace(tabTitle) ? "Tab" : tabTitle;
        _cursorPos = initialCursor;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public void UpdateVisual(Point cursorPos, Rect? dropHighlightRect, bool isInsertionBar)
    {
        _cursorPos = cursorPos;
        _dropHighlightRect = dropHighlightRect;
        _isInsertionBar = isInsertionBar;
        InvalidateVisual();
    }

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush b)
            return b;
        var sb = new SolidColorBrush(fallback);
        sb.Freeze();
        return sb;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        Brush accentBrush = ResolveBrush("ActivePaneIndicatorBrush", Color.FromRgb(0x6C, 0x9B, 0xD2));
        Brush panelBrush = ResolveBrush("SurfacePanelBrush", Color.FromRgb(0x23, 0x26, 0x2B));
        Brush borderBrush = ResolveBrush("BorderFocusBrush", Color.FromRgb(0x6C, 0x9B, 0xD2));
        Brush textBrush = ResolveBrush("TextPrimaryBrush", Color.FromRgb(0xE8, 0xEA, 0xED));

        // 1. Drop zone highlight / insertion marker
        if (_dropHighlightRect is { Width: > 0, Height: > 0 } rect)
        {
            if (_isInsertionBar)
            {
                dc.DrawRoundedRectangle(accentBrush, null, rect, 1.5, 1.5);
            }
            else
            {
                Color fillColor = accentBrush is SolidColorBrush scb
                    ? Color.FromArgb(46, scb.Color.R, scb.Color.G, scb.Color.B)
                    : Color.FromArgb(46, 0x6C, 0x9B, 0xD2);
                var fillBrush = new SolidColorBrush(fillColor);
                fillBrush.Freeze();
                var pen = new Pen(accentBrush, 2.0);
                pen.Freeze();
                dc.DrawRoundedRectangle(fillBrush, pen, rect, 4, 4);
            }
        }

        // 2. Floating tab preview pill near cursor (DPI-aware)
        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            _tabTitle.Length > 28 ? _tabTitle[..27] + "\u2026" : _tabTitle,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            11.5,
            textBrush,
            dpiScale);

        double pillW = Math.Clamp(ft.Width + 20, 64, 210);
        double pillH = 24;
        double x = Math.Clamp(_cursorPos.X + 12, 4, Math.Max(4, AdornedElement.RenderSize.Width - pillW - 4));
        double y = Math.Clamp(_cursorPos.Y - pillH - 6, 4, Math.Max(4, AdornedElement.RenderSize.Height - pillH - 4));

        var pillRect = new Rect(x, y, pillW, pillH);
        var pillPen = new Pen(borderBrush, 1.2);
        pillPen.Freeze();

        dc.PushOpacity(0.92);
        dc.DrawRoundedRectangle(panelBrush, pillPen, pillRect, 4, 4);
        dc.DrawText(ft, new Point(x + 10, y + (pillH - ft.Height) / 2.0));
        dc.Pop();
    }
}
