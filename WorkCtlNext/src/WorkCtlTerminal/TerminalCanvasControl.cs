using System.Diagnostics;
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
    private Typeface _italicTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
    private Typeface _boldItalicTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
    private double _fontSizeDip = 14.0;
    private double _defaultFontSizeDip = 14.0;
    private double _lineSpacingMultiplier = 1.0;
    private string _cursorShape = "Underline";
    private uint _canvasBgRgb = VtTerminalBuffer.DefaultBg;
    private bool _highContrast;

    private const int MaxBrushCacheEntries = 512;
    private readonly Dictionary<uint, SolidColorBrush> _brushCache = new();
    private SolidColorBrush _selectionBrush;
    private readonly SolidColorBrush _searchMatchBrush;
    private readonly SolidColorBrush _blockCursorBrush;
    private readonly SolidColorBrush _commandAnchorMarkerBrush;
    private readonly SolidColorBrush _commandAnchorRowBrush;
    private readonly SolidColorBrush _failedCommandAnchorMarkerBrush;
    private readonly SolidColorBrush _failedCommandAnchorRowBrush;
    private readonly WheelScrollAccumulator _wheelAccumulator = new();
    private double _cellWidth = 8.4;
    private double _cellHeight = 18.0;
    private int _scrollOffset;
    private VtTerminalBuffer? _buffer;
    private ConPtyTerminalSession? _session;

    private bool _isSelecting;
    private TerminalSelectionRange? _selection;
    private TerminalSelectionAnchor? _dragAnchor;
    private TerminalSelectionAnchor? _keyboardSelectionAnchor;
    private Point _lastDragPoint;
    private long _selectionGeneration;
    private long _clipboardCopyGeneration;
    private CancellationTokenSource? _clipboardCopyCts;

    private readonly System.Windows.Threading.DispatcherTimer _autoScrollTimer;
    private Window? _hostWindow;

    public bool HasSelection => _buffer is not null && _selection is { } sel && _buffer.IsSelectionValid(sel);
    public bool IsAlternateScreenActive => _buffer?.IsAlternateScreen ?? false;
    public bool IsApplicationCursorKeysActive => _buffer?.ApplicationCursorKeys ?? false;
    public bool IsMouseTrackingActive => (_buffer?.MouseTrackingMode ?? TerminalMouseTrackingMode.None) != TerminalMouseTrackingMode.None;
    public ShellPromptState PromptState => _buffer?.PromptState ?? ShellPromptState.Unknown;
    public bool HasActiveForegroundProcess =>
        IsAlternateScreenActive ||
        IsApplicationCursorKeysActive ||
        IsMouseTrackingActive ||
        PromptState == ShellPromptState.CommandRunning ||
        (_session?.CachedHasActiveChildProcess ?? false);

    private TerminalMouseButton? _forwardedMouseButton;
    private (int Row, int Col)? _lastMouseMotionCell;

    private string? _searchHighlightQuery;
    private double _lastRenderElapsedMs;
    private long _renderSampleCount;
    private readonly System.Windows.Threading.DispatcherTimer _resizeDebounceTimer;
    private bool _resizePending;

    public bool CopyOnSelect { get; set; }
    public bool ConfirmMultilinePaste { get; set; } = true;
    public Func<string, string, string, bool>? ConfirmPasteHandler { get; set; }
    public Action<string, string, string, Action>? ConfirmPasteAsyncHandler { get; set; }
    public double LastRenderElapsedMs => _lastRenderElapsedMs;
    public long RenderSampleCount => _renderSampleCount;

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

        _selectionBrush = new SolidColorBrush(Color.FromArgb(0x78, 0x6E, 0x9B, 0xD8));
        _selectionBrush.Freeze();
        _searchMatchBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xB8, 0x9C, 0x48));
        _searchMatchBrush.Freeze();
        _blockCursorBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xE8, 0xE8, 0xE8));
        _blockCursorBrush.Freeze();
        _commandAnchorMarkerBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x7A, 0xA2, 0xF7));
        _commandAnchorMarkerBrush.Freeze();
        _commandAnchorRowBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0x7A, 0xA2, 0xF7));
        _commandAnchorRowBrush.Freeze();
        _failedCommandAnchorMarkerBrush = new SolidColorBrush(Color.FromArgb(0xD9, 0xE0, 0x6C, 0x75));
        _failedCommandAnchorMarkerBrush.Freeze();
        _failedCommandAnchorRowBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xE0, 0x6C, 0x75));
        _failedCommandAnchorRowBrush.Freeze();

        _resizeDebounceTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            if (!_resizePending) return;
            _resizePending = false;
            SyncSizeToConPty();
            InvalidateVisual();
        };

        _autoScrollTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _autoScrollTimer.Tick += OnAutoScrollTimerTick;

        MeasureCellMetrics();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        Window? win = Window.GetWindow(this);
        if (!ReferenceEquals(win, _hostWindow))
        {
            if (_hostWindow is not null)
                _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow = win;
            if (_hostWindow is not null)
                _hostWindow.Deactivated += OnHostWindowDeactivated;
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        StopAutoScrollTimer();
        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow = null;
        }
        _isSelecting = false;
        _dragAnchor = null;
        CancelPendingClipboardCopy();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        StopAutoScrollTimer();
        if (_isSelecting)
        {
            _isSelecting = false;
            _dragAnchor = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
        }
    }

    private void StopAutoScrollTimer()
    {
        if (_autoScrollTimer.IsEnabled)
            _autoScrollTimer.Stop();
    }

    private void OnAutoScrollTimerTick(object? sender, EventArgs e)
    {
        if (!_isSelecting || _buffer is null || _session is null || _session.HasExited || _dragAnchor is not { } anchor || !IsMouseCaptured)
        {
            StopAutoScrollTimer();
            if (_session is null || _session.HasExited)
            {
                _isSelecting = false;
                _dragAnchor = null;
                if (IsMouseCaptured)
                    ReleaseMouseCapture();
            }
            return;
        }

        if (_buffer.IsAlternateScreen || ShouldForwardMouseToApp())
        {
            StopAutoScrollTimer();
            return;
        }

        int step = TerminalInputOwnership.ComputeEdgeAutoScrollStep(_lastDragPoint.Y, ActualHeight, _cellHeight);
        if (step == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        int prevScroll = _scrollOffset;
        int nextScroll = Math.Clamp(_scrollOffset + step, 0, _buffer.ScrollbackCount);
        int edgeRow = step > 0 ? 0 : Math.Max(0, _buffer.Rows - 1);
        (_, int col) = HitTestCell(_lastDragPoint);

        TerminalSelectionRange? updated = _buffer.CreateSelectionFromAnchor(anchor, edgeRow, col, nextScroll);
        if (updated is null)
        {
            // Anchor evicted from scrollback or buffer generation changed: fail safely without copying unrelated text.
            StopAutoScrollTimer();
            _isSelecting = false;
            _dragAnchor = null;
            _keyboardSelectionAnchor = null;
            _selection = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            InvalidateVisual();
            return;
        }

        TerminalSelectionRange? prevSelection = _selection;
        _scrollOffset = nextScroll;
        if (updated.Start.LineSeqId == updated.End.LineSeqId && updated.Start.Column == updated.End.Column)
        {
            _selection = null;
        }
        else
        {
            if (updated != prevSelection)
                Interlocked.Increment(ref _selectionGeneration);
            _selection = updated;
        }

        // Avoid redundant redraws when already at scrollback boundary and selection is unchanged.
        if (_scrollOffset != prevScroll || _selection != prevSelection)
        {
            InvalidateVisual();
        }
    }

    public void CancelPendingClipboardCopy()
    {
        Interlocked.Increment(ref _clipboardCopyGeneration);
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _clipboardCopyCts, null);
        try { prevCts?.Cancel(); } catch { }
        try { prevCts?.Dispose(); } catch { }
    }

    public void Detach()
    {
        StopAutoScrollTimer();
        CancelPendingClipboardCopy();
        _resizeDebounceTimer.Stop();
        _resizePending = false;
        _buffer = null;
        _session = null;
        _forwardedMouseButton = null;
        _lastMouseMotionCell = null;
        ClearSelection();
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
        _forwardedMouseButton = null;
        _lastMouseMotionCell = null;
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
        _italicTypeface = new Typeface(family, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
        _boldItalicTypeface = new Typeface(family, FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
        _defaultFontSizeDip = Math.Clamp(fontSizeDip, 10.0, 26.0);
        _fontSizeDip = _defaultFontSizeDip;
        _lineSpacingMultiplier = Math.Clamp(lineSpacingMultiplier, 1.0, 1.6);
        _cursorShape = string.IsNullOrWhiteSpace(cursorShape) ? "Underline" : cursorShape;
        _highContrast = highContrast;
        _canvasBgRgb = highContrast ? 0x000000u : VtTerminalBuffer.DefaultBg;

        _selectionBrush = highContrast
            ? new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x78, 0x6E, 0x9B, 0xD8));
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
        StopAutoScrollTimer();
        Interlocked.Increment(ref _selectionGeneration);
        _isSelecting = false;
        _dragAnchor = null;
        _keyboardSelectionAnchor = null;
        _selection = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    public bool SelectAll()
    {
        if (_buffer is null) return false;
        StopAutoScrollTimer();
        TerminalSelectionRange? all = _buffer.CreateSelectAllSelection();
        if (all is null)
        {
            ClearSelection();
            InvalidateVisual();
            StatusNotification?.Invoke("Terminal buffer is empty; nothing to select.");
            return false;
        }

        Interlocked.Increment(ref _selectionGeneration);
        _isSelecting = false;
        _dragAnchor = null;
        _selection = all;
        _keyboardSelectionAnchor = new TerminalSelectionAnchor(all.Start, all.IsAlternateScreen, all.BufferGeneration);
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        InvalidateVisual();
        StatusNotification?.Invoke(_buffer.IsAlternateScreen
            ? "Selected active alternate-screen terminal buffer."
            : "Selected all terminal output (scrollback + visible viewport).");
        return true;
    }

    public bool CopySelectionToClipboard()
    {
        if (_buffer is null || _selection is not { } sel)
            return false;

        long capturedSelectionGen = Volatile.Read(ref _selectionGeneration);
        (bool valid, string text) = _buffer.TryGetSelectionText(sel);
        if (!valid)
        {
            ClearSelection();
            InvalidateVisual();
            return false;
        }

        if (string.IsNullOrEmpty(text))
            return false;

        _ = CopyTextToClipboardAsync(text, clearSelectionOnSuccess: true, expectedSelectionGeneration: capturedSelectionGen);
        return true;
    }

    public async Task<bool> CopyTextToClipboardAsync(string text, bool clearSelectionOnSuccess = false, long? expectedSelectionGeneration = null)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        long gen = Interlocked.Increment(ref _clipboardCopyGeneration);
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _clipboardCopyCts, new CancellationTokenSource());
        try { prevCts?.Cancel(); } catch { }
        try { prevCts?.Dispose(); } catch { }
        CancellationToken ct = _clipboardCopyCts?.Token ?? CancellationToken.None;

        const int maxAttempts = 5;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _clipboardCopyGeneration) != gen)
                return false;

            try
            {
                Clipboard.SetDataObject(text, copy: true);
                if (clearSelectionOnSuccess &&
                    (!expectedSelectionGeneration.HasValue || Volatile.Read(ref _selectionGeneration) == expectedSelectionGeneration.Value))
                {
                    ClearSelection();
                    InvalidateVisual();
                }
                StatusNotification?.Invoke("Copied selected terminal text to clipboard.");
                return true;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < maxAttempts - 1)
            {
                try
                {
                    // Non-blocking STA-compatible retry: yields WPF message pump instead of Thread.Sleep.
                    await Task.Delay(20 * (attempt + 1), ct);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
            catch
            {
                break;
            }
        }

        if (Volatile.Read(ref _clipboardCopyGeneration) == gen)
            StatusNotification?.Invoke("Clipboard is busy in another app; retry copying selected text.");
        return false;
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
                        string msg = $"Clipboard contains {lineCount} lines. Multiline paste may immediately execute commands in the active shell.\n\nPaste anyway?";
                        if (ConfirmPasteAsyncHandler is not null)
                        {
                            string capturedClip = clip;
                            ConPtyTerminalSession capturedSession = _session;
                            ConfirmPasteAsyncHandler("Confirm Multiline Paste", msg, "Paste", () => WritePastePayload(capturedClip, capturedSession));
                            return;
                        }
                        bool confirmed = ConfirmPasteHandler is not null
                            ? ConfirmPasteHandler("Confirm Multiline Paste", msg, "Paste")
                            : MessageBox.Show(
                                msg,
                                "Confirm Multiline Paste",
                                MessageBoxButton.YesNo,
                                MessageBoxImage.Warning,
                                MessageBoxResult.No) == MessageBoxResult.Yes;
                        if (!confirmed)
                        {
                            StatusNotification?.Invoke("Multiline paste cancelled.");
                            return;
                        }
                    }

                    WritePastePayload(clip, _session);
                }
            }
        }
        catch
        {
        }
    }

    private void WritePastePayload(string clip, ConPtyTerminalSession expectedSession)
    {
        if (_session is null || !ReferenceEquals(_session, expectedSession) || _session.HasExited)
        {
            StatusNotification?.Invoke("Paste aborted — target shell session changed or exited.");
            return;
        }
        _scrollOffset = 0;
        ClearSelection();
        bool bracketed = _buffer?.BracketedPasteMode ?? false;
        string payload = TerminalInputEncoder.FormatPastePayload(clip, bracketed);
        _session.WriteInput(payload);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_buffer is null || _session is null || _session.HasExited)
            return;
        _resizePending = true;
        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
        InvalidateVisual();
    }

    public void FlushPendingResize()
    {
        _resizeDebounceTimer.Stop();
        _resizePending = false;
        SyncSizeToConPty();
    }

    private void SyncSizeToConPty()
    {
        if (_buffer is null || _session is null || _session.HasExited || ActualWidth < 80 || ActualHeight < 40)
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

    private static TerminalKeyModifiers GetCurrentTerminalModifiers()
    {
        TerminalKeyModifiers m = TerminalKeyModifiers.None;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) m |= TerminalKeyModifiers.Shift;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) m |= TerminalKeyModifiers.Alt;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) m |= TerminalKeyModifiers.Control;
        return m;
    }

    private bool ShouldForwardMouseToApp()
        => _buffer is not null &&
           _session is not null &&
           !_session.HasExited &&
           _buffer.MouseTrackingMode != TerminalMouseTrackingMode.None &&
           _buffer.SgrMouseMode &&
           (Keyboard.Modifiers & ModifierKeys.Shift) == 0;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        if (ShouldForwardMouseToApp() && _buffer is not null && _session is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            TerminalMouseButton? btn = e.ChangedButton switch
            {
                MouseButton.Left => TerminalMouseButton.Left,
                MouseButton.Middle => TerminalMouseButton.Middle,
                MouseButton.Right => TerminalMouseButton.Right,
                _ => null
            };
            if (btn.HasValue)
            {
                _forwardedMouseButton = btn.Value;
                _lastMouseMotionCell = (r, c);
                CaptureMouse();
                _session.WriteInput(TerminalInputEncoder.EncodeSgrMouse(btn.Value, c, r, isRelease: false, GetCurrentTerminalModifiers()));
                e.Handled = true;
                return;
            }
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            if (HasSelection)
                CopySelectionToClipboard();
            else
                PasteFromClipboard();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _buffer is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            if (e.ClickCount >= 3)
            {
                // Triple-click selects the entire visible row
                StopAutoScrollTimer();
                _isSelecting = false;
                _selection = _buffer.CreateSelectionFromViewport(r, 0, r, Math.Max(0, _buffer.Columns - 1), _scrollOffset);
                _keyboardSelectionAnchor = _selection is { } tripleSel
                    ? new TerminalSelectionAnchor(tripleSel.Start, tripleSel.IsAlternateScreen, tripleSel.BufferGeneration)
                    : null;
                if (CopyOnSelect && HasSelection) CopySelectionToClipboard();
                else InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (e.ClickCount == 2)
            {
                // Double-click selects word boundaries around clicked cell
                StopAutoScrollTimer();
                SelectWordAt(r, c);
                _keyboardSelectionAnchor = _selection is { } wordSel
                    ? new TerminalSelectionAnchor(wordSel.Start, wordSel.IsAlternateScreen, wordSel.BufferGeneration)
                    : null;
                if (CopyOnSelect && HasSelection) CopySelectionToClipboard();
                else InvalidateVisual();
                e.Handled = true;
                return;
            }

            _isSelecting = true;
            _selection = null;
            _lastDragPoint = e.GetPosition(this);
            _dragAnchor = _buffer.CreateSelectionAnchorFromViewport(r, c, _scrollOffset);
            _keyboardSelectionAnchor = _dragAnchor;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    private void SelectWordAt(int row, int col)
    {
        if (_buffer is null) return;
        var (grid, _, _, _, _) = _buffer.Snapshot(_scrollOffset);
        int rows = grid.GetLength(0);
        int cols = grid.GetLength(1);
        if (row < 0 || row >= rows || col < 0 || col >= cols) return;

        static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or '\\' or ':';
        int start = col;
        int end = col;
        if (IsWordChar(grid[row, col].Char))
        {
            while (start > 0 && IsWordChar(grid[row, start - 1].Char)) start--;
            while (end < cols - 1 && IsWordChar(grid[row, end + 1].Char)) end++;
        }
        Interlocked.Increment(ref _selectionGeneration);
        _isSelecting = false;
        _selection = end >= start
            ? _buffer.CreateSelectionFromViewport(row, start, row, end, _scrollOffset)
            : null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isSelecting && _buffer is not null)
        {
            if (_dragAnchor is not { } anchor)
            {
                StopAutoScrollTimer();
                _isSelecting = false;
                _keyboardSelectionAnchor = null;
                _selection = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
                InvalidateVisual();
                return;
            }

            Point pt = e.GetPosition(this);
            _lastDragPoint = pt;

            int edgeStep = (!_buffer.IsAlternateScreen && _session is not null && !_session.HasExited && !ShouldForwardMouseToApp())
                ? TerminalInputOwnership.ComputeEdgeAutoScrollStep(pt.Y, ActualHeight, _cellHeight)
                : 0;
            if (edgeStep != 0)
            {
                if (!_autoScrollTimer.IsEnabled)
                    _autoScrollTimer.Start();
            }
            else
            {
                StopAutoScrollTimer();
            }

            (int r, int c) = HitTestCell(pt);
            TerminalSelectionRange? prevSelection = _selection;
            TerminalSelectionRange? updated = _buffer.CreateSelectionFromAnchor(anchor, r, c, _scrollOffset);
            if (updated is null)
            {
                // Anchor invalidated by scrollback eviction, resize, alt-screen switch, or CSI 3 J.
                StopAutoScrollTimer();
                _isSelecting = false;
                _dragAnchor = null;
                _keyboardSelectionAnchor = null;
                _selection = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
                InvalidateVisual();
                return;
            }

            if (updated.Start.LineSeqId == updated.End.LineSeqId && updated.Start.Column == updated.End.Column)
            {
                _selection = null;
            }
            else
            {
                if (updated != prevSelection)
                    Interlocked.Increment(ref _selectionGeneration);
                _selection = updated;
            }

            if (_selection != prevSelection)
                InvalidateVisual();
            return;
        }

        if (_buffer is not null && _session is not null && ShouldForwardMouseToApp())
        {
            TerminalMouseTrackingMode mode = _buffer.MouseTrackingMode;
            if (mode is TerminalMouseTrackingMode.ButtonMotion or TerminalMouseTrackingMode.AnyMotion)
            {
                (int r, int c) = HitTestCell(e.GetPosition(this));
                if (_lastMouseMotionCell == (r, c))
                    return;

                string? encoded = TerminalInputEncoder.EncodeSgrMouseMotion(
                    mode,
                    _forwardedMouseButton,
                    c,
                    r,
                    GetCurrentTerminalModifiers());
                if (encoded is not null)
                {
                    _lastMouseMotionCell = (r, c);
                    _session.WriteInput(encoded);
                    e.Handled = true;
                }
            }
        }
        else if (_forwardedMouseButton is null)
        {
            _lastMouseMotionCell = null;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_forwardedMouseButton is null)
            _lastMouseMotionCell = null;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        StopAutoScrollTimer();
        _isSelecting = false;
        _dragAnchor = null;
        _forwardedMouseButton = null;
        _lastMouseMotionCell = null;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        if (!_isSelecting && (_forwardedMouseButton.HasValue || ShouldForwardMouseToApp()) && _buffer is not null && _session is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            TerminalMouseButton? btn = e.ChangedButton switch
            {
                MouseButton.Left => TerminalMouseButton.Left,
                MouseButton.Middle => TerminalMouseButton.Middle,
                MouseButton.Right => TerminalMouseButton.Right,
                _ => null
            };
            if (btn.HasValue && (_forwardedMouseButton == btn.Value || ShouldForwardMouseToApp()))
            {
                if (_forwardedMouseButton == btn.Value)
                {
                    _forwardedMouseButton = null;
                    if (IsMouseCaptured)
                        ReleaseMouseCapture();
                }
                _lastMouseMotionCell = null;
                if (_buffer.MouseTrackingMode != TerminalMouseTrackingMode.None && _buffer.SgrMouseMode && !_session.HasExited)
                    _session.WriteInput(TerminalInputEncoder.EncodeSgrMouse(btn.Value, c, r, isRelease: true, GetCurrentTerminalModifiers()));
                e.Handled = true;
                return;
            }
        }

        if (_isSelecting && e.ChangedButton == MouseButton.Left)
        {
            StopAutoScrollTimer();
            _isSelecting = false;
            _dragAnchor = null;
            if (!HasSelection)
                _keyboardSelectionAnchor = null;
            ReleaseMouseCapture();
            if (CopyOnSelect && HasSelection)
                CopySelectionToClipboard();
            else
                InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_buffer is null) return;

        // Ctrl+Wheel adjusts terminal font size smoothly
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            AdjustFontSize(e.Delta > 0 ? 1.0 : -1.0);
            e.Handled = true;
            return;
        }

        int lines = _wheelAccumulator.ConsumeDelta(e.Delta);
        if (lines == 0)
        {
            e.Handled = true;
            return;
        }

        if (ShouldForwardMouseToApp() && _session is not null)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            TerminalMouseButton btn = lines > 0 ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown;
            int count = Math.Min(Math.Abs(lines), 6);
            TerminalKeyModifiers mods = GetCurrentTerminalModifiers();
            for (int i = 0; i < count; i++)
                _session.WriteInput(TerminalInputEncoder.EncodeSgrMouse(btn, c, r, isRelease: false, mods));
            e.Handled = true;
            return;
        }

        if (_buffer.IsAlternateScreen && _session is not null && !_session.HasExited)
        {
            // Alternate screen without mouse reporting (e.g. less / man): send Up/Down cursor keys
            string keySeq = TerminalInputEncoder.EncodeSpecialKey(
                lines > 0 ? TerminalKeyCode.Up : TerminalKeyCode.Down,
                TerminalKeyModifiers.None,
                _buffer.ApplicationCursorKeys) ?? (lines > 0 ? "\x1b[A" : "\x1b[B");
            int count = Math.Min(Math.Abs(lines), 6);
            for (int i = 0; i < count; i++)
                _session.WriteInput(keySeq);
            e.Handled = true;
            return;
        }

        _scrollOffset = Math.Clamp(_scrollOffset + lines, 0, _buffer.ScrollbackCount);
        if (_isSelecting && _dragAnchor is { } anchor)
        {
            (int r, int c) = HitTestCell(e.GetPosition(this));
            TerminalSelectionRange? updated = _buffer.CreateSelectionFromAnchor(anchor, r, c, _scrollOffset);
            if (updated is null)
            {
                _isSelecting = false;
                _dragAnchor = null;
                _selection = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
            }
            else if (updated.Start.LineSeqId == updated.End.LineSeqId && updated.Start.Column == updated.End.Column)
            {
                _selection = null;
            }
            else
            {
                Interlocked.Increment(ref _selectionGeneration);
                _selection = updated;
            }
        }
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

        // Ignore Alt-prefixed text chords when Alt is pressed without Ctrl (handled in OnKeyDown)
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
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

        Key effectiveKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (effectiveKey is Key.ImeProcessed or Key.DeadCharProcessed)
            return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        TerminalKeyModifiers mods = GetCurrentTerminalModifiers();

        // Cancel an active mouse drag cleanly on Escape without stealing Escape from the shell otherwise.
        if (effectiveKey == Key.Escape && _isSelecting)
        {
            StopAutoScrollTimer();
            _isSelecting = false;
            _dragAnchor = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Ctrl+Letter or Alt+Letter chords
        if (effectiveKey >= Key.A && effectiveKey <= Key.Z && (ctrl || alt))
        {
            char letter = (char)('A' + (effectiveKey - Key.A));
            string? chord = TerminalInputEncoder.EncodeLetterChord(letter, mods);
            if (chord is not null)
            {
                _scrollOffset = 0;
                ClearSelection();
                _session.WriteInput(chord);
                e.Handled = true;
                return;
            }
        }

        TerminalKeyCode code = effectiveKey switch
        {
            Key.Enter => TerminalKeyCode.Enter,
            Key.Back => TerminalKeyCode.Backspace,
            Key.Tab => TerminalKeyCode.Tab,
            Key.Escape => TerminalKeyCode.Escape,
            Key.Space => TerminalKeyCode.Space,
            Key.Up => TerminalKeyCode.Up,
            Key.Down => TerminalKeyCode.Down,
            Key.Right => TerminalKeyCode.Right,
            Key.Left => TerminalKeyCode.Left,
            Key.Home => TerminalKeyCode.Home,
            Key.End => TerminalKeyCode.End,
            Key.Insert => TerminalKeyCode.Insert,
            Key.Delete => TerminalKeyCode.Delete,
            Key.PageUp => TerminalKeyCode.PageUp,
            Key.PageDown => TerminalKeyCode.PageDown,
            Key.F1 => TerminalKeyCode.F1,
            Key.F2 => TerminalKeyCode.F2,
            Key.F3 => TerminalKeyCode.F3,
            Key.F4 => TerminalKeyCode.F4,
            Key.F5 => TerminalKeyCode.F5,
            Key.F6 => TerminalKeyCode.F6,
            Key.F7 => TerminalKeyCode.F7,
            Key.F8 => TerminalKeyCode.F8,
            Key.F9 => TerminalKeyCode.F9,
            Key.F10 => TerminalKeyCode.F10,
            Key.F11 => TerminalKeyCode.F11,
            Key.F12 => TerminalKeyCode.F12,
            _ => TerminalKeyCode.None
        };

        // Route Shift-modified navigation through explicit input-ownership rules so PSReadLine
        // remains authoritative on active command lines, while output selection extension and
        // scrollback navigation behave predictably without destroying selections or jumping to prompt.
        if (code != TerminalKeyCode.None && shift && !ctrl && !alt && _buffer is not null)
        {
            TerminalInputStateSnapshot ownershipSnapshot = CaptureInputOwnershipSnapshot();
            TerminalInputOwner owner = TerminalInputOwnership.ClassifyOwner(ownershipSnapshot);
            TerminalShiftKeyAction shiftAction = TerminalInputOwnership.ResolveShiftNavigation(owner, code, ctrl, shift, alt);

            if (shiftAction != TerminalShiftKeyAction.ForwardToShell)
            {
                if (HandleTerminalShiftNavigation(shiftAction))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        if (code != TerminalKeyCode.None)
        {
            bool appCursor = _buffer?.ApplicationCursorKeys ?? false;
            string? seq = TerminalInputEncoder.EncodeSpecialKey(code, mods, appCursor);
            if (seq is not null)
            {
                _scrollOffset = 0;
                ClearSelection();
                _session.WriteInput(seq);
                e.Handled = true;
            }
        }
    }

    public TerminalInputStateSnapshot CaptureInputOwnershipSnapshot()
    {
        if (_buffer is null || _session is null)
        {
            return new TerminalInputStateSnapshot(
                IsAlternateScreen: false,
                IsApplicationCursorKeys: false,
                IsMouseTrackingActive: false,
                PromptState: ShellPromptState.Unknown,
                HasActiveChildProcess: false,
                HasSelection: false,
                ScrollOffsetFromBottom: 0,
                IsSelectingWithMouse: false);
        }

        return new TerminalInputStateSnapshot(
            IsAlternateScreen: _buffer.IsAlternateScreen,
            IsApplicationCursorKeys: _buffer.ApplicationCursorKeys,
            IsMouseTrackingActive: IsMouseTrackingActive,
            PromptState: _buffer.PromptState,
            HasActiveChildProcess: _session.CachedHasActiveChildProcess,
            HasSelection: HasSelection,
            ScrollOffsetFromBottom: _scrollOffset,
            IsSelectingWithMouse: _isSelecting);
    }

    private bool HandleTerminalShiftNavigation(TerminalShiftKeyAction action)
    {
        if (_buffer is null)
            return false;

        int pageStep = Math.Max(1, _buffer.Rows - 2);
        switch (action)
        {
            case TerminalShiftKeyAction.ScrollPageUp:
                _scrollOffset = Math.Clamp(_scrollOffset + pageStep, 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                return true;

            case TerminalShiftKeyAction.ScrollPageDown:
                _scrollOffset = Math.Clamp(_scrollOffset - pageStep, 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                return true;

            case TerminalShiftKeyAction.ScrollLinesUp:
                _scrollOffset = Math.Clamp(_scrollOffset + 1, 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                return true;

            case TerminalShiftKeyAction.ScrollLinesDown:
                _scrollOffset = Math.Clamp(_scrollOffset - 1, 0, _buffer.ScrollbackCount);
                InvalidateVisual();
                return true;

            case TerminalShiftKeyAction.ExtendSelectionUp:
                return TryExtendSelectionByKeyboard(rowDelta: -1, colDelta: 0, toLineStart: false, toLineEnd: false);

            case TerminalShiftKeyAction.ExtendSelectionDown:
                return TryExtendSelectionByKeyboard(rowDelta: 1, colDelta: 0, toLineStart: false, toLineEnd: false);

            case TerminalShiftKeyAction.ExtendSelectionLeft:
                return TryExtendSelectionByKeyboard(rowDelta: 0, colDelta: -1, toLineStart: false, toLineEnd: false);

            case TerminalShiftKeyAction.ExtendSelectionRight:
                return TryExtendSelectionByKeyboard(rowDelta: 0, colDelta: 1, toLineStart: false, toLineEnd: false);

            case TerminalShiftKeyAction.ExtendSelectionHome:
                return TryExtendSelectionByKeyboard(rowDelta: 0, colDelta: 0, toLineStart: true, toLineEnd: false);

            case TerminalShiftKeyAction.ExtendSelectionEnd:
                return TryExtendSelectionByKeyboard(rowDelta: 0, colDelta: 0, toLineStart: false, toLineEnd: true);

            default:
                return false;
        }
    }

    private bool TryExtendSelectionByKeyboard(int rowDelta, int colDelta, bool toLineStart, bool toLineEnd)
    {
        if (_buffer is null)
            return false;

        if (_selection is not { } current)
            return _isSelecting;

        TerminalSelectionAnchor anchor = _keyboardSelectionAnchor
            ?? new TerminalSelectionAnchor(current.Start, current.IsAlternateScreen, current.BufferGeneration);

        TerminalSelectionRange? extended = _buffer.ExtendSelectionByDelta(
            current,
            anchor,
            rowDelta,
            colDelta,
            toLineStart,
            toLineEnd,
            out long activeLineSeqId);

        if (extended is null)
        {
            // Evicted anchor or generation mismatch: clear safely instead of copying unrelated text.
            ClearSelection();
            InvalidateVisual();
            return true;
        }

        _keyboardSelectionAnchor = anchor;
        _selection = extended;
        Interlocked.Increment(ref _selectionGeneration);
        _scrollOffset = _buffer.ComputeScrollOffsetToRevealLine(activeLineSeqId, _scrollOffset);
        InvalidateVisual();
        return true;
    }

    public CommandNavigationResult TryNavigateCommandBlock(bool previous, bool failuresOnly = false)
    {
        if (_buffer is null)
        {
            return new CommandNavigationResult(false, false, false, _scrollOffset, null, "No active terminal buffer.");
        }

        CommandNavigationResult res = _buffer.TryNavigateCommandBlock(_scrollOffset, previous, failuresOnly);
        if (res.Found)
        {
            _scrollOffset = Math.Clamp(res.TargetScrollOffsetFromBottom, 0, Math.Max(0, _buffer.ScrollbackCount));
            InvalidateVisual();
        }
        else if (res.TargetEvicted)
        {
            InvalidateVisual();
        }
        return res;
    }

    protected override void OnRender(DrawingContext dc)
    {
        // R8.1F: Hidden or zero-sized panes skip all layout/glyph rendering while continuing to drain ConPTY output.
        if (!IsVisible || ActualWidth <= 0.0 || ActualHeight <= 0.0)
            return;

        var sw = Stopwatch.StartNew();
        dc.DrawRectangle(GetBrush(_canvasBgRgb), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_buffer is null) return;

        var (grid, cursorX, cursorY, cursorVisible, _) = _buffer.Snapshot(_scrollOffset);
        int rows = grid.GetLength(0);
        int cols = grid.GetLength(1);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double padX = 8.0;
        const double padY = 6.0;

        bool hasSelectedCommandAnchor = _buffer.TryGetSelectedCommandBlockViewportRow(
            _scrollOffset,
            out int selectedCommandRow,
            out bool selectedCommandIsFailure);

        bool hasVisibleSelection = false;
        int normStartR = 0, normStartC = 0, normEndR = 0, normEndC = 0;
        if (_selection is { } activeSel)
        {
            if (!_buffer.IsSelectionValid(activeSel))
            {
                _selection = null;
            }
            else if (_buffer.TryMapSelectionToViewport(activeSel, _scrollOffset, out normStartR, out normStartC, out normEndR, out normEndC))
            {
                hasVisibleSelection = true;
            }
        }

        for (int r = 0; r < rows; r++)
        {
            double y = padY + r * _cellHeight;

            // R8.1F.1 (S-04): Restrained visual anchor for the currently selected command block.
            // Suppressed in alternate screen, cleared on eviction, drawn beneath text so glyphs are never obscured.
            if (hasSelectedCommandAnchor && r == selectedCommandRow)
            {
                if (SystemParameters.HighContrast)
                {
                    dc.DrawRectangle(SystemColors.HighlightBrush, null, new Rect(2.0, y, 3.0, _cellHeight));
                }
                else
                {
                    Brush rowBrush = selectedCommandIsFailure ? _failedCommandAnchorRowBrush : _commandAnchorRowBrush;
                    Brush markerBrush = selectedCommandIsFailure ? _failedCommandAnchorMarkerBrush : _commandAnchorMarkerBrush;
                    dc.DrawRectangle(rowBrush, null, new Rect(padX, y, Math.Max(0.0, cols * _cellWidth), _cellHeight));
                    dc.DrawRectangle(markerBrush, null, new Rect(2.0, y, 3.0, _cellHeight));
                }
            }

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

            // Mouse-drag / Select All selection highlight
            if (hasVisibleSelection && r >= normStartR && r <= normEndR)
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
                       grid[r, runEnd].Bold == first.Bold &&
                       grid[r, runEnd].Faint == first.Faint &&
                       grid[r, runEnd].Italic == first.Italic)
                {
                    runEnd++;
                }

                double x = padX + c * _cellWidth;
                int runLen = runEnd - c;
                uint effectiveBgRgb = first.BackgroundRgb == VtTerminalBuffer.DefaultBg ? _canvasBgRgb : first.BackgroundRgb;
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
                    Typeface runTypeface = (first.Bold, first.Italic) switch
                    {
                        (true, true) => _boldItalicTypeface,
                        (true, false) => _boldTypeface,
                        (false, true) => _italicTypeface,
                        _ => _regularTypeface
                    };
                    uint effectiveFgRgb = ResolveEffectiveForegroundRgb(first.ForegroundRgb, effectiveBgRgb, first.Faint, _highContrast);
                    var ft = new FormattedText(
                        sb.ToString(),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        runTypeface,
                        _fontSizeDip,
                        GetBrush(effectiveFgRgb),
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
                ? _blockCursorBrush
                : GetBrush(0xE8E8E8);
            dc.DrawRectangle(cursorBrush, null, cursorRect);
        }

        sw.Stop();
        _lastRenderElapsedMs = sw.Elapsed.TotalMilliseconds;
        _renderSampleCount++;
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

    /// <summary>
    /// Computes the rendered RGB color for a terminal cell, applying WCAG-readable dimming
    /// for SGR 2 (Faint/Dim) cells so inline ghost-text predictions remain visually distinct
    /// from typed input in both Quiet Graphite and High Contrast themes.
    /// </summary>
    public static uint ResolveEffectiveForegroundRgb(uint fgRgb, uint bgRgb, bool faint, bool highContrast)
    {
        if (!faint)
            return fgRgb;

        double factor = highContrast ? 0.68 : 0.48;
        int fgR = (int)((fgRgb >> 16) & 0xFF);
        int fgG = (int)((fgRgb >> 8) & 0xFF);
        int fgB = (int)(fgRgb & 0xFF);
        int bgR = (int)((bgRgb >> 16) & 0xFF);
        int bgG = (int)((bgRgb >> 8) & 0xFF);
        int bgB = (int)(bgRgb & 0xFF);

        int r = Math.Clamp((int)Math.Round(bgR + (fgR - bgR) * factor), 0, 255);
        int g = Math.Clamp((int)Math.Round(bgG + (fgG - bgG) * factor), 0, 255);
        int b = Math.Clamp((int)Math.Round(bgB + (fgB - bgB) * factor), 0, 255);
        return ((uint)r << 16) | ((uint)g << 8) | (uint)b;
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
