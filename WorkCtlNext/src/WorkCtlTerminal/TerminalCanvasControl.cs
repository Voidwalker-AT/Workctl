using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

/// <summary>
/// Hardware-accelerated WPF terminal cell-grid renderer bound directly to VtTerminalBuffer
/// and ConPtyTerminalSession. Handles VT keyboard input, dynamic ConPTY resize, scrollback,
/// mouse-drag selection, search highlighting, font zoom, and clipboard copy/paste without
/// routing native shell syntax through any restricted parser.
/// </summary>
public sealed class TerminalCanvasControl : FrameworkElement
{
    private Typeface _regularTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private Typeface _boldTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private double _fontSizeDip = 14.0;
    private double _defaultFontSizeDip = 14.0;
    private double _lineSpacingMultiplier = 1.0;
    private string _cursorShape = "Underline";
    private uint _canvasBgRgb = VtTerminalBuffer.DefaultBg;

    private const int MaxBrushCacheEntries = 512;
    private readonly Dictionary<uint, SolidColorBrush> _brushCache = new();
    private SolidColorBrush _selectionBrush;
    private readonly SolidColorBrush _searchMatchBrush;
    private double _cellWidth = 8.4;
    private double _cellHeight = 18.0;
    private int _scrollOffset;
    private VtTerminalBuffer? _buffer;
    private ConPtyTerminalSession? _session;

    private bool _isSelecting;
    private bool _hasSelection;
    private int _selStartRow;
    private int _selStartCol;
    private int _selEndRow;
    private int _selEndCol;

    private string? _searchHighlightQuery;

    public bool CopyOnSelect { get; set; }
    public bool ConfirmMultilinePaste { get; set; } = true;

    public event Action<string>? StatusNotification;

    public string? SearchHighlightQuery
    {
        get => _searchHighlightQuery;
        set
        {
            _searchHighlightQuery = string.IsNullOrEmpty(value) ? null : value;
            InvalidateVisual();
        }
    }

    public TerminalCanvasControl()
    {
        Focusable = true;
        FocusVisualStyle = null;

        _selectionBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xD4, 0xD4, 0xD4));
        _selectionBrush.Freeze();
        _searchMatchBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xB8, 0x9C, 0x48));
        _searchMatchBrush.Freeze();

        MeasureCellMetrics();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        MeasureCellMetrics();
        SyncSizeToConPty();
        InvalidateVisual();
    }

    public void Attach(VtTerminalBuffer buffer, ConPtyTerminalSession session)
    {
        _buffer = buffer;
        _session = session;
        _scrollOffset = 0;
        ClearSelection();
        SyncSizeToConPty();
        InvalidateVisual();
    }

    public void RefreshDisplay()
    {
        InvalidateVisual();
    }

    public bool ScrollToSearchMatch(string query, int skipMatches = 0)
    {
        _searchHighlightQuery = string.IsNullOrEmpty(query) ? null : query;
        if (_buffer is null || string.IsNullOrEmpty(query))
        {
            InvalidateVisual();
            return false;
        }

        int offset = _buffer.FindMatchScrollOffset(query, skipMatches);
        if (offset >= 0)
        {
            _scrollOffset = offset;
            InvalidateVisual();
            return true;
        }

        InvalidateVisual();
        return false;
    }

    public void AdjustFontSize(double deltaDip)
    {
        double next = Math.Clamp(_fontSizeDip + deltaDip, 10.0, 26.0);
        if (Math.Abs(next - _fontSizeDip) < 0.01) return;
        _fontSizeDip = next;
        MeasureCellMetrics();
        SyncSizeToConPty();
        InvalidateVisual();
        StatusNotification?.Invoke($"Terminal font size: {_fontSizeDip:F0}pt");
    }

    public void ApplyAppearance(string fontFamily, double fontSizeDip, double lineSpacingMultiplier, string cursorShape, bool highContrast)
    {
        var family = new FontFamily(string.IsNullOrWhiteSpace(fontFamily) ? "Cascadia Mono, Consolas, Courier New" : fontFamily);
        _regularTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        _boldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        _defaultFontSizeDip = Math.Clamp(fontSizeDip, 10.0, 26.0);
        _fontSizeDip = _defaultFontSizeDip;
        _lineSpacingMultiplier = Math.Clamp(lineSpacingMultiplier, 1.0, 1.6);
        _cursorShape = string.IsNullOrWhiteSpace(cursorShape) ? "Underline" : cursorShape;
        _canvasBgRgb = highContrast ? 0x000000u : VtTerminalBuffer.DefaultBg;

        _selectionBrush = highContrast
            ? new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x55, 0xD4, 0xD4, 0xD4));
        _selectionBrush.Freeze();

        MeasureCellMetrics();
        SyncSizeToConPty();
        InvalidateVisual();
    }

    public void ResetFontSize()
    {
        _fontSizeDip = _defaultFontSizeDip;
        MeasureCellMetrics();
        SyncSizeToConPty();
        InvalidateVisual();
        StatusNotification?.Invoke($"Terminal font size reset to {_defaultFontSizeDip:F0}pt.");
    }

    public void ClearSelection()
    {
        _isSelecting = false;
        _hasSelection = false;
    }

    public void CopySelectionOrVisibleToClipboard()
    {
        if (_buffer is null) return;
        string text = _hasSelection
            ? _buffer.GetSelectionText(_selStartRow, _selStartCol, _selEndRow, _selEndCol, _scrollOffset)
            : _buffer.GetPlainText(_scrollOffset);

        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                Clipboard.SetText(text);
                StatusNotification?.Invoke(_hasSelection
                    ? "Copied selected terminal text to clipboard."
                    : "Copied visible terminal buffer to clipboard.");
                if (_hasSelection)
                {
                    ClearSelection();
                    InvalidateVisual();
                }
            }
            catch
            {
            }
        }
    }

    public void PasteFromClipboard()
    {
        if (_session is null || _session.HasExited) return;
        try
        {
            if (Clipboard.ContainsText())
            {
                string clip = Clipboard.GetText();
                if (!string.IsNullOrEmpty(clip))
                {
                    if (ConfirmMultilinePaste && (clip.Contains('\n') || clip.Contains('\r')))
                    {
                        int lineCount = clip.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
                        MessageBoxResult choice = MessageBox.Show(
                            $"Clipboard contains {lineCount} lines. Multiline paste may immediately execute commands in the active shell.\n\nPaste anyway?",
                            "Confirm Multiline Paste",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning,
                            MessageBoxResult.No);
                        if (choice != MessageBoxResult.Yes)
                        {
                            StatusNotification?.Invoke("Multiline paste cancelled.");
                            return;
                        }
                    }

                    _scrollOffset = 0;
                    ClearSelection();
                    _session.WriteInput(clip.Replace("\r\n", "\r", StringComparison.Ordinal));
                }
            }
        }
        catch
        {
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        SyncSizeToConPty();
        InvalidateVisual();
    }

    private void SyncSizeToConPty()
    {
        if (_buffer is null || _session is null || ActualWidth < 80 || ActualHeight < 40)
            return;

        short cols = (short)Math.Clamp((int)((ActualWidth - 16) / _cellWidth), 30, 300);
        short rows = (short)Math.Clamp((int)((ActualHeight - 12) / _cellHeight), 8, 120);
        if (cols != _buffer.Columns || rows != _buffer.Rows)
        {
            _buffer.Resize(cols, rows);
            _session.Resize(cols, rows);
        }
    }

    private (int Row, int Col) HitTestCell(Point p)
    {
        const double padX = 8.0;
        const double padY = 6.0;
        int maxR = Math.Max(0, (_buffer?.Rows ?? 1) - 1);
        int maxC = Math.Max(0, (_buffer?.Columns ?? 1) - 1);
        int r = Math.Clamp((int)((p.Y - padY) / _cellHeight), 0, maxR);
        int c = Math.Clamp((int)((p.X - padX) / _cellWidth), 0, maxC);
        return (r, c);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.ChangedButton == MouseButton.Right)
        {
            PasteFromClipboard();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _buffer is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            _isSelecting = true;
            _hasSelection = false;
            _selStartRow = r;
            _selStartCol = c;
            _selEndRow = r;
            _selEndCol = c;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isSelecting && _buffer is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            _selEndRow = r;
            _selEndCol = c;
            _hasSelection = _selStartRow != _selEndRow || _selStartCol != _selEndCol;
            InvalidateVisual();
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isSelecting && e.ChangedButton == MouseButton.Left)
        {
            _isSelecting = false;
            ReleaseMouseCapture();
            if (CopyOnSelect && _hasSelection)
                CopySelectionOrVisibleToClipboard();
            else
                InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_buffer is null) return;
        int deltaLines = e.Delta > 0 ? 3 : -3;
        _scrollOffset = Math.Clamp(_scrollOffset + deltaLines, 0, _buffer.ScrollbackCount);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (_session is null || _session.HasExited || string.IsNullOrEmpty(e.Text))
            return;

        // Ignore Ctrl+Shift shortcuts handled in KeyDown
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
            return;

        // Filter control characters (< 0x20 or 0x7f) which are handled deterministically in OnKeyDown
        var filtered = new StringBuilder(e.Text.Length);
        foreach (char ch in e.Text)
        {
            if (ch >= 0x20 && ch != 0x7F)
                filtered.Append(ch);
        }
        if (filtered.Length == 0)
            return;

        _scrollOffset = 0;
        ClearSelection();
        _session.WriteInput(filtered.ToString());
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_session is null || _session.HasExited)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && shift && e.Key == Key.C)
        {
            CopySelectionOrVisibleToClipboard();
            e.Handled = true;
            return;
        }
        if (ctrl && shift && e.Key == Key.V)
        {
            PasteFromClipboard();
            e.Handled = true;
            return;
        }

        if (ctrl && !shift)
        {
            if (e.Key is Key.OemPlus or Key.Add)
            {
                AdjustFontSize(1.0);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                AdjustFontSize(-1.0);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                ResetFontSize();
                e.Handled = true;
                return;
            }
            if (e.Key >= Key.A && e.Key <= Key.Z)
            {
                byte ctrlByte = (byte)(e.Key - Key.A + 1);
                _scrollOffset = 0;
                ClearSelection();
                _session.WriteBytes([ctrlByte]);
                e.Handled = true;
                return;
            }
        }

        if (shift && !ctrl && _buffer is not null)
        {
            if (e.Key == Key.PageUp)
            {
                _scrollOffset = Math.Clamp(_scrollOffset + Math.Max(1, _buffer.Rows - 2), 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.PageDown)
            {
                _scrollOffset = Math.Clamp(_scrollOffset - Math.Max(1, _buffer.Rows - 2), 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        string? seq = e.Key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            _ => null
        };

        if (seq is not null)
        {
            _scrollOffset = 0;
            ClearSelection();
            _session.WriteInput(seq);
            e.Handled = true;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(GetBrush(_canvasBgRgb), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_buffer is null) return;

        var (grid, cursorX, cursorY, cursorVisible, _) = _buffer.Snapshot(_scrollOffset);
        int rows = grid.GetLength(0);
        int cols = grid.GetLength(1);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double padX = 8.0;
        const double padY = 6.0;

        int normStartR = _selStartRow, normStartC = _selStartCol, normEndR = _selEndRow, normEndC = _selEndCol;
        if (_hasSelection && (normStartR > normEndR || (normStartR == normEndR && normStartC > normEndC)))
        {
            (normStartR, normEndR) = (normEndR, normStartR);
            (normStartC, normEndC) = (normEndC, normStartC);
        }

        for (int r = 0; r < rows; r++)
        {
            double y = padY + r * _cellHeight;

            // Search highlight overlay on matching substrings
            if (!string.IsNullOrEmpty(_searchHighlightQuery))
            {
                var rowChars = new char[cols];
                for (int k = 0; k < cols; k++) rowChars[k] = grid[r, k].Char;
                string rowStr = new(rowChars);
                int idx = 0;
                while ((idx = rowStr.IndexOf(_searchHighlightQuery, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    dc.DrawRectangle(
                        _searchMatchBrush,
                        null,
                        new Rect(padX + idx * _cellWidth, y, _searchHighlightQuery.Length * _cellWidth, _cellHeight));
                    idx += Math.Max(1, _searchHighlightQuery.Length);
                }
            }

            // Mouse-drag selection highlight
            if (_hasSelection && r >= normStartR && r <= normEndR)
            {
                int sc = r == normStartR ? normStartC : 0;
                int ec = r == normEndR ? normEndC : cols - 1;
                if (ec >= sc)
                {
                    dc.DrawRectangle(
                        _selectionBrush,
                        null,
                        new Rect(padX + sc * _cellWidth, y, (ec - sc + 1) * _cellWidth, _cellHeight));
                }
            }

            int c = 0;
            while (c < cols)
            {
                TerminalCell first = grid[r, c];
                int runEnd = c + 1;
                while (runEnd < cols &&
                       grid[r, runEnd].ForegroundRgb == first.ForegroundRgb &&
                       grid[r, runEnd].BackgroundRgb == first.BackgroundRgb &&
                       grid[r, runEnd].Bold == first.Bold)
                {
                    runEnd++;
                }

                double x = padX + c * _cellWidth;
                int runLen = runEnd - c;
                if (first.BackgroundRgb != VtTerminalBuffer.DefaultBg)
                {
                    dc.DrawRectangle(GetBrush(first.BackgroundRgb), null, new Rect(x, y, runLen * _cellWidth, _cellHeight));
                }

                var sb = new StringBuilder(runLen);
                bool anyNonSpace = false;
                for (int k = c; k < runEnd; k++)
                {
                    char ch = grid[r, k].Char;
                    if (ch != ' ') anyNonSpace = true;
                    sb.Append(ch);
                }

                if (anyNonSpace)
                {
                    var ft = new FormattedText(
                        sb.ToString(),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        first.Bold ? _boldTypeface : _regularTypeface,
                        _fontSizeDip,
                        GetBrush(first.ForegroundRgb),
                        dpi);
                    dc.DrawText(ft, new Point(x, y));
                }

                c = runEnd;
            }
        }

        if (cursorVisible && cursorY >= 0 && cursorY < rows && cursorX >= 0 && cursorX < cols)
        {
            double cx = padX + cursorX * _cellWidth;
            double cy = padY + cursorY * _cellHeight;
            Rect cursorRect = _cursorShape switch
            {
                "Block" => new Rect(cx, cy, _cellWidth, _cellHeight),
                "Bar" => new Rect(cx, cy, 2.0, _cellHeight),
                _ => new Rect(cx, cy + _cellHeight - 3, _cellWidth, 3)
            };
            Brush cursorBrush = _cursorShape == "Block"
                ? new SolidColorBrush(Color.FromArgb(0x66, 0xE8, 0xE8, 0xE8))
                : GetBrush(0xE8E8E8);
            dc.DrawRectangle(cursorBrush, null, cursorRect);
        }
    }

    private void MeasureCellMetrics()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0.0) dpi = 1.0;

        var ft = new FormattedText(
            "W",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            _regularTypeface,
            _fontSizeDip,
            Brushes.White,
            dpi);
        _cellWidth = Math.Max(6.0, ft.WidthIncludingTrailingWhitespace);
        _cellHeight = Math.Max(14.0, Math.Ceiling(ft.Height * _lineSpacingMultiplier));
    }

    private SolidColorBrush GetBrush(uint rgb)
    {
        if (!_brushCache.TryGetValue(rgb, out SolidColorBrush? brush))
        {
            if (_brushCache.Count >= MaxBrushCacheEntries)
                _brushCache.Clear();

            byte r = (byte)((rgb >> 16) & 0xFF);
            byte g = (byte)((rgb >> 8) & 0xFF);
            byte b = (byte)(rgb & 0xFF);
            brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            _brushCache[rgb] = brush;
        }
        return brush;
    }
}
