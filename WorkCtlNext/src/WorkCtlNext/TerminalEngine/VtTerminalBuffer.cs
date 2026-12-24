using System.Text;

namespace WorkCtlNext.TerminalEngine;

public readonly record struct TerminalCell(
    char Char,
    uint ForegroundRgb,
    uint BackgroundRgb,
    bool Bold,
    bool Faint = false,
    bool Italic = false);

public readonly record struct TerminalBufferPoint(long LineSeqId, int Column);

public readonly record struct TerminalSelectionAnchor(
    TerminalBufferPoint Point,
    bool IsAlternateScreen,
    long BufferGeneration);

public sealed record TerminalSelectionRange(
    TerminalBufferPoint Start,
    TerminalBufferPoint End,
    bool IsAlternateScreen,
    long BufferGeneration,
    bool IsSelectAll = false);

public enum ShellPromptState
{
    Unknown = 0,
    PromptReady = 1,
    CommandEditing = 2,
    CommandRunning = 3,
    AlternateScreen = 4
}

public enum TerminalMouseTrackingMode
{
    None = 0,
    Click = 1000,
    ButtonMotion = 1002,
    AnyMotion = 1003
}

/// <summary>
/// Structured OSC 133 command-lifecycle signal emitted by the shell integration prompt hook (R7.3B).
/// Contains only bounded execution telemetry (marker, exit code, $? ok flag, error delta, elapsed ms)
/// and never stores raw command lines or raw terminal output.
/// </summary>
public sealed record VtCommandLifecycleSignal(
    char Marker,
    int? ExitCode,
    bool? PowerShellOk,
    int NonTerminatingErrorCount,
    long? ElapsedMs,
    bool IsEmptyPrompt,
    string? SafeCommandHint = null,
    string? TransientOutputSnippet = null,
    bool ObservedInterruption = false);

/// <summary>
public enum CommandBlockOutcome
{
    Unknown,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Interrupted
}

/// <summary>
/// Observed OSC 133 command block tracked in VtTerminalBuffer for command/failure navigation (R8.1F / R8.1F.1).
/// Only created from real observed shell integration markers; never fabricated from heuristics.
/// </summary>
public sealed record ObservedCommandBlock(
    long BlockId,
    long PromptLineSeqId,
    long CommandStartLineSeqId,
    long? CommandEndLineSeqId,
    string? SafeCommandHint,
    int? ExitCode,
    bool? Succeeded,
    bool IsFailure,
    bool IsCompleted,
    bool IsEvicted,
    long BufferGeneration,
    CommandBlockOutcome Outcome = CommandBlockOutcome.Unknown);

public sealed record CommandNavigationResult(
    bool Found,
    bool SuppressedInAlternateScreen,
    bool TargetEvicted,
    int TargetScrollOffsetFromBottom,
    ObservedCommandBlock? Block,
    string StatusMessage,
    bool MovedSelection = false,
    bool MovedViewport = false,
    bool AtBoundary = false);

/// <summary>
/// Thread-safe VT100/ANSI screen buffer with scrollback ring, SGR 16/256/TrueColor support,
/// cursor movement, erase sequences, OSC title/CWD/133 shell-integration parsing, and clean resize.
/// </summary>
public sealed class VtTerminalBuffer
{
    public const uint DefaultFg = 0xE8E8E8;
    public const uint DefaultBg = 0x101112;
    public const int DefaultMaxScrollbackLines = 2000;
    private readonly int _maxScrollbackLines;

    private static readonly uint[] Ansi16Palette =
    [
        0x161B22, 0xF85149, 0x3FB950, 0xD29922, 0x58A6FF, 0xBC8CFF, 0x39C5CF, 0xD0D7DE,
        0x6E7681, 0xFF7B72, 0x56D364, 0xE3B341, 0x79C0FF, 0xD2A8FF, 0x56D4DD, 0xFFFFFF
    ];

    private readonly object _lock = new();
    private readonly TerminalCell[]?[] _scrollbackRing;
    private readonly bool[] _scrollbackSoftWrappedRing;
    private int _scrollbackHead;
    private int _scrollbackCount;
    private const int MaxObservedCommandBlocks = 256;
    private readonly List<ObservedCommandBlock> _observedCommandBlocks = [];
    private long? _selectedCommandBlockId;
    private long _nextCommandBlockId = 1;
    private long? _pendingPromptLineSeqId;
    private int _activeCommandBlockIndex = -1;
    private TerminalCell[,] _grid;
    private bool[] _gridSoftWrapped;
    private TerminalCell[,]? _savedMainGrid;
    private bool[]? _savedMainGridSoftWrapped;
    private long _baseSeqId;
    private long _bufferGeneration;
    private int _cols;
    private int _rows;
    private int _scrollTop;
    private int _scrollBottom;
    private int _cursorX;
    private int _cursorY;
    private int _savedCursorX;
    private int _savedCursorY;
    private int _savedMainCursorX;
    private int _savedMainCursorY;
    private uint _currentFg = DefaultFg;
    private uint _currentBg = DefaultBg;
    private bool _currentBold;
    private bool _currentFaint;
    private bool _currentItalic;
    private bool _currentReverse;
    private bool _cursorVisible = true;
    private bool _isAlternateScreen;
    private bool _applicationCursorKeys;
    private bool _bracketedPasteMode;
    private TerminalMouseTrackingMode _mouseTrackingMode = TerminalMouseTrackingMode.None;
    private bool _sgrMouseMode;
    private string _windowTitle = "WorkCtl Terminal";
    private string? _currentWorkingDirectory;
    private ShellPromptState _promptState = ShellPromptState.Unknown;
    private int? _lastCommandExitCode;
    private bool _osc133Seen;
    private int _promptSequenceCount;
    private bool _hasCommandInputStart;
    private int _commandInputStartRow;
    private int _commandInputStartCol;

    private enum ParseState { Normal, Escape, Charset, Csi, Osc, OscEsc }
    private ParseState _state = ParseState.Normal;
    private readonly StringBuilder _paramBuf = new();
    private readonly StringBuilder _oscBuf = new();

    public VtTerminalBuffer(int cols = 120, int rows = 32, int maxScrollbackLines = DefaultMaxScrollbackLines)
    {
        _cols = Math.Max(1, cols);
        _rows = Math.Max(1, rows);
        _maxScrollbackLines = Math.Clamp(maxScrollbackLines, 200, 20000);
        _scrollbackRing = new TerminalCell[]?[_maxScrollbackLines];
        _scrollbackSoftWrappedRing = new bool[_maxScrollbackLines];
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _grid = new TerminalCell[_rows, _cols];
        _gridSoftWrapped = new bool[_rows];
        ClearGrid();
    }

    private TerminalCell[] GetScrollbackRowUnlocked(int logicalIndex)
        => _scrollbackRing[(_scrollbackHead + logicalIndex) % _maxScrollbackLines]!;

    private bool GetScrollbackSoftWrappedUnlocked(int logicalIndex)
        => _scrollbackSoftWrappedRing[(_scrollbackHead + logicalIndex) % _maxScrollbackLines];

    private void ClearScrollbackUnlocked()
    {
        Array.Clear(_scrollbackRing);
        Array.Clear(_scrollbackSoftWrappedRing);
        _scrollbackHead = 0;
        _scrollbackCount = 0;
    }

    public int Columns { get { lock (_lock) return _cols; } }
    public int Rows { get { lock (_lock) return _rows; } }
    public int MaxScrollbackLines => _maxScrollbackLines;
    public int ScrollbackCount { get { lock (_lock) return _isAlternateScreen ? 0 : _scrollbackCount; } }
    public long OldestRetainedLineSeqId { get { lock (_lock) return _isAlternateScreen ? 0 : _baseSeqId; } }
    public long NewestLineSeqId { get { lock (_lock) return _isAlternateScreen ? Math.Max(0, _rows - 1) : _baseSeqId + _scrollbackCount + _rows - 1; } }
    public long BufferGeneration { get { lock (_lock) return _bufferGeneration; } }
    public string WindowTitle { get { lock (_lock) return _windowTitle; } }
    public string? CurrentWorkingDirectory { get { lock (_lock) return _currentWorkingDirectory; } }

    /// <summary>
    /// Raised outside the internal buffer lock whenever OSC 9;9 or OSC 7 reports a new working directory.
    /// </summary>
    public event Action<string>? WorkingDirectoryChanged;

    /// <summary>
    /// Raised outside the internal buffer lock whenever OSC 133;C or OSC 133;D reports a command lifecycle transition.
    /// </summary>
    public event Action<VtCommandLifecycleSignal>? CommandLifecycleSignaled;

    private readonly List<(bool IsCwd, string? Cwd, VtCommandLifecycleSignal? Signal)> _pendingOrderedEvents = [];
    private readonly StringBuilder _commandOutputBuffer = new();
    private bool _capturingCommandOutput;
    private int _capturedCommandOutputLines;
    public const int MaxCapturedCommandOutputChars = 4096;
    public const int MaxCapturedCommandOutputLines = 32;

    /// <summary>
    /// Opt-in flag (default false) to capture bounded in-memory transient text strictly between
    /// OSC 133;C and OSC 133;D (never persisted; cleared on 133;A/B/C and alternate screen).
    /// </summary>
    public bool CaptureTransientCommandOutput { get; set; }
    public bool CursorVisible { get { lock (_lock) return _cursorVisible; } }
    public bool IsAlternateScreen { get { lock (_lock) return _isAlternateScreen; } }
    public bool ApplicationCursorKeys { get { lock (_lock) return _applicationCursorKeys; } }
    public bool BracketedPasteMode { get { lock (_lock) return _bracketedPasteMode; } }
    public TerminalMouseTrackingMode MouseTrackingMode { get { lock (_lock) return _mouseTrackingMode; } }
    public bool SgrMouseMode { get { lock (_lock) return _sgrMouseMode; } }
    public ShellPromptState PromptState { get { lock (_lock) return _isAlternateScreen ? ShellPromptState.AlternateScreen : _promptState; } }
    public int? LastCommandExitCode { get { lock (_lock) return _lastCommandExitCode; } }
    public bool HasShellIntegration { get { lock (_lock) return _osc133Seen; } }
    public int PromptSequenceCount { get { lock (_lock) return _promptSequenceCount; } }

    /// <summary>
    /// True when OSC 133;B marked the end of the prompt and the user has typed non-whitespace
    /// input or moved past the command input start position (including multiline input).
    /// </summary>
    public bool HasPartiallyTypedInput
    {
        get
        {
            lock (_lock)
            {
                if (_isAlternateScreen || !_hasCommandInputStart)
                    return false;
                if (_promptState is not (ShellPromptState.PromptReady or ShellPromptState.CommandEditing))
                    return false;

                if (_cursorY != _commandInputStartRow || _cursorX > _commandInputStartCol)
                    return true;

                if (_commandInputStartRow >= 0 && _commandInputStartRow < _rows)
                {
                    int startCol = Math.Clamp(_commandInputStartCol, 0, _cols);
                    for (int c = startCol; c < _cols; c++)
                    {
                        if (!char.IsWhiteSpace(_grid[_commandInputStartRow, c].Char))
                            return true;
                    }
                }
                return false;
            }
        }
    }

    /// <summary>
    /// True when the active prompt has entered a multiline continuation (e.g. cursor moved below
    /// the OSC 133;B start row or current line starts with PowerShell's '&gt;&gt;' continuation marker).
    /// </summary>
    public bool IsMultilinePrompt
    {
        get
        {
            lock (_lock)
            {
                if (_isAlternateScreen)
                    return false;

                if (_hasCommandInputStart &&
                    _promptState is (ShellPromptState.PromptReady or ShellPromptState.CommandEditing) &&
                    _cursorY > _commandInputStartRow)
                {
                    return true;
                }

                if (_cursorY >= 0 && _cursorY < _rows && _cols >= 2)
                {
                    if (_grid[_cursorY, 0].Char == '>' && _grid[_cursorY, 1].Char == '>')
                        return true;
                }
                return false;
            }
        }
    }

    public void Resize(int newCols, int newRows)
    {
        lock (_lock)
        {
            newCols = Math.Max(1, newCols);
            newRows = Math.Max(1, newRows);
            if (newCols == _cols && newRows == _rows)
                return;

            _grid = ResizeGrid(_grid, _rows, _cols, newRows, newCols);
            _gridSoftWrapped = ResizeSoftWrapped(_gridSoftWrapped, _rows, newRows);
            if (_savedMainGrid is not null)
            {
                _savedMainGrid = ResizeGrid(_savedMainGrid, _rows, _cols, newRows, newCols);
                _savedMainGridSoftWrapped = ResizeSoftWrapped(_savedMainGridSoftWrapped, _rows, newRows);
            }

            _cols = newCols;
            _rows = newRows;
            _bufferGeneration++;
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _cursorX = Math.Clamp(_cursorX, 0, _cols - 1);
            _cursorY = Math.Clamp(_cursorY, 0, _rows - 1);
            _savedCursorX = Math.Clamp(_savedCursorX, 0, _cols - 1);
            _savedCursorY = Math.Clamp(_savedCursorY, 0, _rows - 1);
        }
    }

    private static bool[] ResizeSoftWrapped(bool[]? oldFlags, int oldRows, int newRows)
    {
        var next = new bool[newRows];
        if (oldFlags is null) return next;
        int copyRows = Math.Min(Math.Min(oldRows, oldFlags.Length), newRows);
        for (int r = 0; r < copyRows; r++)
            next[r] = oldFlags[r];
        return next;
    }

    private static TerminalCell[,] ResizeGrid(TerminalCell[,] oldGrid, int oldRows, int oldCols, int newRows, int newCols)
    {
        var next = new TerminalCell[newRows, newCols];
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int r = 0; r < newRows; r++)
            for (int c = 0; c < newCols; c++)
                next[r, c] = blank;

        int copyRows = Math.Min(oldRows, newRows);
        int copyCols = Math.Min(oldCols, newCols);
        for (int r = 0; r < copyRows; r++)
            for (int c = 0; c < copyCols; c++)
                next[r, c] = oldGrid[r, c];
        return next;
    }

    public void Feed(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        List<(bool IsCwd, string? Cwd, VtCommandLifecycleSignal? Signal)>? orderedEvents = null;
        lock (_lock)
        {
            _pendingOrderedEvents.Clear();
            foreach (char ch in text)
            {
                ProcessChar(ch);
            }
            if (_pendingOrderedEvents.Count > 0)
            {
                orderedEvents = [.. _pendingOrderedEvents];
                _pendingOrderedEvents.Clear();
            }
        }

        if (orderedEvents is not null)
        {
            foreach (var ev in orderedEvents)
            {
                if (ev.IsCwd && !string.IsNullOrWhiteSpace(ev.Cwd))
                {
                    WorkingDirectoryChanged?.Invoke(ev.Cwd);
                }
                else if (ev.Signal is not null)
                {
                    CommandLifecycleSignaled?.Invoke(ev.Signal);
                }
            }
        }
    }

    /// <summary>
    /// Returns all observed OSC 133 command blocks with honest scrollback-eviction status (R8.1F).
    /// Suppressed (returns empty) while in alternate screen mode so full-screen TUI apps remain untouched.
    /// </summary>
    public IReadOnlyList<ObservedCommandBlock> GetObservedCommandBlocks()
    {
        lock (_lock)
        {
            if (_isAlternateScreen || _observedCommandBlocks.Count == 0)
                return [];

            var list = new List<ObservedCommandBlock>(_observedCommandBlocks.Count);
            for (int i = 0; i < _observedCommandBlocks.Count; i++)
            {
                ObservedCommandBlock b = _observedCommandBlocks[i];
                bool evicted = b.BufferGeneration != _bufferGeneration || b.CommandStartLineSeqId < _baseSeqId;
                list.Add(evicted != b.IsEvicted ? b with { IsEvicted = evicted } : b);
            }
            return list;
        }
    }

    /// <summary>
    /// Navigates to the previous or next observed OSC 133 command (or failed command) relative to the current
    /// viewport top line. Suppressed in alternate screen; honestly reports evicted scrollback targets.
    /// </summary>
    public CommandNavigationResult TryNavigateCommandBlock(
        int currentScrollOffsetFromBottom,
        bool previous,
        bool failuresOnly = false)
    {
        lock (_lock)
        {
            if (_isAlternateScreen)
            {
                return new CommandNavigationResult(
                    Found: false,
                    SuppressedInAlternateScreen: true,
                    TargetEvicted: false,
                    TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                    Block: null,
                    StatusMessage: "Command navigation suppressed in alternate-screen TUI mode.");
            }

            if (_observedCommandBlocks.Count == 0)
            {
                return new CommandNavigationResult(
                    Found: false,
                    SuppressedInAlternateScreen: false,
                    TargetEvicted: false,
                    TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                    Block: null,
                    StatusMessage: failuresOnly ? "No observed failed commands yet." : "No observed command blocks yet.");
            }

            int offset = Math.Clamp(currentScrollOffsetFromBottom, 0, _scrollbackCount);
            int totalLines = _scrollbackCount + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);
            long viewportTopSeq = _baseSeqId + viewportTopIdx;

            var eligibleLive = new List<ObservedCommandBlock>();
            ObservedCommandBlock? bestEvicted = null;
            for (int i = 0; i < _observedCommandBlocks.Count; i++)
            {
                ObservedCommandBlock raw = _observedCommandBlocks[i];
                if (failuresOnly && raw.Outcome != CommandBlockOutcome.Failed)
                    continue;

                bool evicted = raw.BufferGeneration != _bufferGeneration || raw.CommandStartLineSeqId < _baseSeqId;
                ObservedCommandBlock b = evicted != raw.IsEvicted ? raw with { IsEvicted = evicted } : raw;
                if (evicted)
                {
                    bestEvicted = b;
                }
                else
                {
                    eligibleLive.Add(b);
                }
            }

            if (eligibleLive.Count == 0)
            {
                if (bestEvicted is not null)
                {
                    return new CommandNavigationResult(
                        Found: false,
                        SuppressedInAlternateScreen: false,
                        TargetEvicted: true,
                        TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                        Block: bestEvicted,
                        StatusMessage: failuresOnly
                            ? "Earlier failed command was evicted from scrollback."
                            : "Earlier command block was evicted from scrollback.");
                }

                return new CommandNavigationResult(
                    Found: false,
                    SuppressedInAlternateScreen: false,
                    TargetEvicted: false,
                    TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                    Block: null,
                    StatusMessage: previous
                        ? (failuresOnly ? "No earlier observed failed command." : "No earlier observed command block.")
                        : (failuresOnly ? "No later observed failed command." : "No later observed command block."),
                    AtBoundary: true);
            }

            long? prevSelectedId = _selectedCommandBlockId;
            int selectedIdx = -1;
            if (prevSelectedId.HasValue)
            {
                for (int i = 0; i < eligibleLive.Count; i++)
                {
                    if (eligibleLive[i].BlockId == prevSelectedId.Value)
                    {
                        selectedIdx = i;
                        break;
                    }
                }
            }

            ObservedCommandBlock? bestLive = null;
            bool hitBoundary = false;

            if (selectedIdx >= 0)
            {
                if (previous)
                {
                    if (selectedIdx > 0)
                    {
                        bestLive = eligibleLive[selectedIdx - 1];
                    }
                    else if (bestEvicted is not null)
                    {
                        return new CommandNavigationResult(
                            Found: false,
                            SuppressedInAlternateScreen: false,
                            TargetEvicted: true,
                            TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                            Block: bestEvicted,
                            StatusMessage: failuresOnly
                                ? "Earlier failed command was evicted from scrollback."
                                : "Earlier command block was evicted from scrollback.",
                            AtBoundary: true);
                    }
                    else
                    {
                        hitBoundary = true;
                    }
                }
                else
                {
                    if (selectedIdx + 1 < eligibleLive.Count)
                    {
                        bestLive = eligibleLive[selectedIdx + 1];
                    }
                    else
                    {
                        hitBoundary = true;
                    }
                }
            }
            else if (previous)
            {
                for (int i = eligibleLive.Count - 1; i >= 0; i--)
                {
                    long targetSeq = Math.Max(_baseSeqId, eligibleLive[i].PromptLineSeqId);
                    if (targetSeq < viewportTopSeq)
                    {
                        bestLive = eligibleLive[i];
                        break;
                    }
                }
                // If all live blocks are already in the current viewport, select the most recent eligible block.
                bestLive ??= eligibleLive[^1];
            }
            else
            {
                for (int i = 0; i < eligibleLive.Count; i++)
                {
                    long targetSeq = Math.Max(_baseSeqId, eligibleLive[i].PromptLineSeqId);
                    if (targetSeq >= viewportTopSeq)
                    {
                        bestLive = eligibleLive[i];
                        break;
                    }
                }
                bestLive ??= eligibleLive[0];
            }

            if (bestLive is not null)
            {
                long targetSeq = Math.Max(_baseSeqId, bestLive.PromptLineSeqId);
                int targetLineIdx = (int)(targetSeq - _baseSeqId);
                int desiredOffset = Math.Clamp(totalLines - _rows - targetLineIdx, 0, _scrollbackCount);
                bool movedSelection = prevSelectedId != bestLive.BlockId;
                bool movedViewport = desiredOffset != offset;
                _selectedCommandBlockId = bestLive.BlockId;

                if (!movedSelection && !movedViewport)
                {
                    return new CommandNavigationResult(
                        Found: false,
                        SuppressedInAlternateScreen: false,
                        TargetEvicted: false,
                        TargetScrollOffsetFromBottom: offset,
                        Block: bestLive,
                        StatusMessage: previous
                            ? "Already at earliest observed command block."
                            : "Already at latest observed command block.",
                        MovedSelection: false,
                        MovedViewport: false,
                        AtBoundary: true);
                }

                string label = !string.IsNullOrWhiteSpace(bestLive.SafeCommandHint) ? bestLive.SafeCommandHint : $"Command #{bestLive.BlockId}";
                string status = bestLive.Outcome == CommandBlockOutcome.Failed
                    ? $"Jumped to failed command: {label} (exit {bestLive.ExitCode?.ToString() ?? "error"})."
                    : $"Jumped to command: {label}.";
                return new CommandNavigationResult(
                    Found: true,
                    SuppressedInAlternateScreen: false,
                    TargetEvicted: false,
                    TargetScrollOffsetFromBottom: desiredOffset,
                    Block: bestLive,
                    StatusMessage: status,
                    MovedSelection: movedSelection,
                    MovedViewport: movedViewport,
                    AtBoundary: false);
            }

            return new CommandNavigationResult(
                Found: false,
                SuppressedInAlternateScreen: false,
                TargetEvicted: false,
                TargetScrollOffsetFromBottom: currentScrollOffsetFromBottom,
                Block: selectedIdx >= 0 ? eligibleLive[selectedIdx] : null,
                StatusMessage: previous
                    ? (failuresOnly ? "No earlier observed failed command." : "No earlier observed command block.")
                    : (failuresOnly ? "No later observed failed command." : "No later observed command block."),
                MovedSelection: false,
                MovedViewport: false,
                AtBoundary: hitBoundary || true);
        }
    }

    /// <summary>
    /// Maps the currently selected command block (set by command navigation) to its visible
    /// viewport row for a restrained visual anchor. Returns false in alternate screen, when no
    /// block is selected, when the selected block has been evicted from scrollback (clearing the
    /// stale selection), or when the block is currently scrolled outside the visible viewport.
    /// </summary>
    public bool TryGetSelectedCommandBlockViewportRow(int scrollOffsetFromBottom, out int viewportRow, out bool isFailure)
    {
        viewportRow = -1;
        isFailure = false;
        lock (_lock)
        {
            if (_isAlternateScreen || !_selectedCommandBlockId.HasValue || _rows <= 0)
                return false;

            long selectedId = _selectedCommandBlockId.Value;
            ObservedCommandBlock? selected = null;
            for (int i = _observedCommandBlocks.Count - 1; i >= 0; i--)
            {
                if (_observedCommandBlocks[i].BlockId == selectedId)
                {
                    selected = _observedCommandBlocks[i];
                    break;
                }
            }

            if (selected is null)
            {
                _selectedCommandBlockId = null;
                return false;
            }

            bool evicted = selected.BufferGeneration != _bufferGeneration || selected.CommandStartLineSeqId < _baseSeqId;
            if (evicted)
            {
                _selectedCommandBlockId = null;
                return false;
            }

            int offset = Math.Clamp(scrollOffsetFromBottom, 0, _scrollbackCount);
            int totalLines = _scrollbackCount + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);
            long vpStartSeq = _baseSeqId + viewportTopIdx;
            long vpEndSeq = vpStartSeq + _rows - 1;

            long anchorSeq = Math.Max(_baseSeqId, selected.PromptLineSeqId);
            if (anchorSeq < vpStartSeq || anchorSeq > vpEndSeq)
                return false;

            viewportRow = (int)(anchorSeq - vpStartSeq);
            isFailure = selected.Outcome == CommandBlockOutcome.Failed;
            return true;
        }
    }

    public (TerminalCell[,] Visible, int CursorX, int CursorY, bool CursorVisible, int ScrollbackCount) Snapshot(int scrollOffsetFromBottom = 0)
    {
        lock (_lock)
        {
            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            int offset = Math.Clamp(scrollOffsetFromBottom, 0, effectiveScrollback);
            var outGrid = new TerminalCell[_rows, _cols];
            var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);

            int totalLines = effectiveScrollback + _rows;
            int startLine = Math.Max(0, totalLines - _rows - offset);

            for (int r = 0; r < _rows; r++)
            {
                int lineIdx = startLine + r;
                if (!_isAlternateScreen && lineIdx < _scrollbackCount)
                {
                    TerminalCell[] sbLine = GetScrollbackRowUnlocked(lineIdx);
                    for (int c = 0; c < _cols; c++)
                        outGrid[r, c] = c < sbLine.Length ? sbLine[c] : blank;
                }
                else
                {
                    int gridRow = lineIdx - effectiveScrollback;
                    if (gridRow >= 0 && gridRow < _rows)
                    {
                        for (int c = 0; c < _cols; c++)
                            outGrid[r, c] = _grid[gridRow, c];
                    }
                    else
                    {
                        for (int c = 0; c < _cols; c++)
                            outGrid[r, c] = blank;
                    }
                }
            }

            return (outGrid, _cursorX, offset == 0 ? _cursorY : -1, _cursorVisible && offset == 0, effectiveScrollback);
        }
    }

    public TerminalSelectionRange? CreateSelectAllSelection()
    {
        lock (_lock)
        {
            if (_rows <= 0 || _cols <= 0)
                return null;

            long baseSeq = _isAlternateScreen ? 0 : _baseSeqId;
            int totalLines = (_isAlternateScreen ? 0 : _scrollbackCount) + _rows;
            if (totalLines <= 0)
                return null;

            // Scan from the bottom up to find the last non-empty line so Select All does not
            // include trailing blank screen rows below the prompt.
            int lastNonEmptyIdx = -1;
            int lastNonEmptyCol = -1;
            for (int idx = totalLines - 1; idx >= 0; idx--)
            {
                int col = FindLastNonWhitespaceColumnUnlocked(idx);
                if (col >= 0)
                {
                    lastNonEmptyIdx = idx;
                    lastNonEmptyCol = col;
                    break;
                }
            }

            if (lastNonEmptyIdx < 0)
                return null;

            return new TerminalSelectionRange(
                Start: new TerminalBufferPoint(baseSeq, 0),
                End: new TerminalBufferPoint(baseSeq + lastNonEmptyIdx, lastNonEmptyCol),
                IsAlternateScreen: _isAlternateScreen,
                BufferGeneration: _bufferGeneration,
                IsSelectAll: true);
        }
    }

    public TerminalSelectionAnchor? CreateSelectionAnchorFromViewport(
        int row,
        int col,
        int scrollOffsetFromBottom = 0)
    {
        lock (_lock)
        {
            if (_rows <= 0 || _cols <= 0)
                return null;

            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            int offset = Math.Clamp(scrollOffsetFromBottom, 0, effectiveScrollback);
            int totalLines = effectiveScrollback + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);
            long baseSeq = _isAlternateScreen ? 0 : _baseSeqId;

            int r = Math.Clamp(row, 0, _rows - 1);
            int c = Math.Clamp(col, 0, _cols - 1);

            return new TerminalSelectionAnchor(
                Point: new TerminalBufferPoint(baseSeq + viewportTopIdx + r, c),
                IsAlternateScreen: _isAlternateScreen,
                BufferGeneration: _bufferGeneration);
        }
    }

    public TerminalSelectionRange? CreateSelectionFromAnchor(
        TerminalSelectionAnchor anchor,
        int endRow,
        int endCol,
        int scrollOffsetFromBottom = 0)
    {
        lock (_lock)
        {
            if (_rows <= 0 || _cols <= 0)
                return null;
            if (anchor.IsAlternateScreen != _isAlternateScreen || anchor.BufferGeneration != _bufferGeneration)
                return null;

            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            long oldest = _isAlternateScreen ? 0 : _baseSeqId;
            long newest = oldest + effectiveScrollback + _rows - 1;
            if (anchor.Point.LineSeqId < oldest || anchor.Point.LineSeqId > newest)
                return null;

            int offset = Math.Clamp(scrollOffsetFromBottom, 0, effectiveScrollback);
            int totalLines = effectiveScrollback + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);

            int er = Math.Clamp(endRow, 0, _rows - 1);
            int ec = Math.Clamp(endCol, 0, _cols - 1);
            int sc = Math.Clamp(anchor.Point.Column, 0, _cols - 1);

            long startSeq = anchor.Point.LineSeqId;
            long endSeq = oldest + viewportTopIdx + er;

            if (startSeq > endSeq || (startSeq == endSeq && sc > ec))
            {
                (startSeq, endSeq) = (endSeq, startSeq);
                (sc, ec) = (ec, sc);
            }

            return new TerminalSelectionRange(
                Start: new TerminalBufferPoint(startSeq, sc),
                End: new TerminalBufferPoint(endSeq, ec),
                IsAlternateScreen: _isAlternateScreen,
                BufferGeneration: _bufferGeneration,
                IsSelectAll: false);
        }
    }

    public TerminalSelectionRange? CreateSelectionFromViewport(
        int startRow,
        int startCol,
        int endRow,
        int endCol,
        int scrollOffsetFromBottom = 0)
    {
        lock (_lock)
        {
            if (_rows <= 0 || _cols <= 0)
                return null;

            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            int offset = Math.Clamp(scrollOffsetFromBottom, 0, effectiveScrollback);
            int totalLines = effectiveScrollback + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);
            long baseSeq = _isAlternateScreen ? 0 : _baseSeqId;

            int sr = Math.Clamp(startRow, 0, _rows - 1);
            int er = Math.Clamp(endRow, 0, _rows - 1);
            int sc = Math.Clamp(startCol, 0, _cols - 1);
            int ec = Math.Clamp(endCol, 0, _cols - 1);

            long startSeq = baseSeq + viewportTopIdx + sr;
            long endSeq = baseSeq + viewportTopIdx + er;

            if (startSeq > endSeq || (startSeq == endSeq && sc > ec))
            {
                (startSeq, endSeq) = (endSeq, startSeq);
                (sc, ec) = (ec, sc);
            }

            return new TerminalSelectionRange(
                Start: new TerminalBufferPoint(startSeq, sc),
                End: new TerminalBufferPoint(endSeq, ec),
                IsAlternateScreen: _isAlternateScreen,
                BufferGeneration: _bufferGeneration,
                IsSelectAll: false);
        }
    }

    /// <summary>
    /// Extends or adjusts an existing terminal output selection by a keyboard row/column delta
    /// while preserving the fixed anchor endpoint. Returns null if the anchor or selection was
    /// evicted from scrollback, resized, or invalidated by an alternate-screen switch (never
    /// extending onto unrelated text).
    /// </summary>
    public TerminalSelectionRange? ExtendSelectionByDelta(
        TerminalSelectionRange current,
        TerminalSelectionAnchor anchor,
        int rowDelta,
        int colDelta,
        bool toLineStart,
        bool toLineEnd,
        out long activeLineSeqId)
    {
        activeLineSeqId = anchor.Point.LineSeqId;
        lock (_lock)
        {
            if (_rows <= 0 || _cols <= 0)
                return null;
            if (!IsSelectionValidUnlocked(current))
                return null;
            if (anchor.IsAlternateScreen != _isAlternateScreen || anchor.BufferGeneration != _bufferGeneration)
                return null;

            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            long oldest = _isAlternateScreen ? 0 : _baseSeqId;
            long newest = oldest + effectiveScrollback + _rows - 1;
            if (anchor.Point.LineSeqId < oldest || anchor.Point.LineSeqId > newest)
                return null;

            // Identify which endpoint of the normalized range is the movable active endpoint.
            TerminalBufferPoint active = current.Start == anchor.Point
                ? current.End
                : (current.End == anchor.Point ? current.Start : current.End);

            long nextSeq = Math.Clamp(active.LineSeqId + rowDelta, oldest, newest);
            int nextCol;
            if (toLineStart)
            {
                nextCol = 0;
            }
            else if (toLineEnd)
            {
                nextCol = Math.Max(0, _cols - 1);
            }
            else
            {
                nextCol = active.Column + colDelta;
                if (nextCol < 0)
                {
                    if (nextSeq > oldest)
                    {
                        nextSeq--;
                        nextCol = Math.Max(0, _cols - 1);
                    }
                    else
                    {
                        nextCol = 0;
                    }
                }
                else if (nextCol >= _cols)
                {
                    if (nextSeq < newest)
                    {
                        nextSeq++;
                        nextCol = 0;
                    }
                    else
                    {
                        nextCol = Math.Max(0, _cols - 1);
                    }
                }
            }

            activeLineSeqId = nextSeq;
            long startSeq = anchor.Point.LineSeqId;
            int sc = Math.Clamp(anchor.Point.Column, 0, _cols - 1);
            long endSeq = nextSeq;
            int ec = Math.Clamp(nextCol, 0, _cols - 1);

            if (startSeq > endSeq || (startSeq == endSeq && sc > ec))
            {
                (startSeq, endSeq) = (endSeq, startSeq);
                (sc, ec) = (ec, sc);
            }

            return new TerminalSelectionRange(
                Start: new TerminalBufferPoint(startSeq, sc),
                End: new TerminalBufferPoint(endSeq, ec),
                IsAlternateScreen: _isAlternateScreen,
                BufferGeneration: _bufferGeneration,
                IsSelectAll: false);
        }
    }

    /// <summary>
    /// Computes the minimum scroll offset adjustment needed to keep <paramref name="lineSeqId"/>
    /// visible inside the current viewport. Returns the unchanged offset if already visible or invalid.
    /// </summary>
    public int ComputeScrollOffsetToRevealLine(long lineSeqId, int currentScrollOffset)
    {
        lock (_lock)
        {
            if (_isAlternateScreen || _rows <= 0)
                return 0;

            int effectiveScrollback = _scrollbackCount;
            long oldest = _baseSeqId;
            long newest = oldest + effectiveScrollback + _rows - 1;
            if (lineSeqId < oldest || lineSeqId > newest)
                return Math.Clamp(currentScrollOffset, 0, effectiveScrollback);

            int offset = Math.Clamp(currentScrollOffset, 0, effectiveScrollback);
            int totalLines = effectiveScrollback + _rows;
            long viewportTopSeq = oldest + Math.Max(0, totalLines - _rows - offset);
            long viewportBottomSeq = viewportTopSeq + _rows - 1;

            if (lineSeqId < viewportTopSeq)
            {
                long delta = viewportTopSeq - lineSeqId;
                return (int)Math.Clamp(offset + delta, 0, effectiveScrollback);
            }
            if (lineSeqId > viewportBottomSeq)
            {
                long delta = lineSeqId - viewportBottomSeq;
                return (int)Math.Clamp(offset - delta, 0, effectiveScrollback);
            }

            return offset;
        }
    }

    public bool IsSelectionValid(TerminalSelectionRange? selection)
    {
        lock (_lock)
        {
            return IsSelectionValidUnlocked(selection);
        }
    }

    private bool IsSelectionValidUnlocked(TerminalSelectionRange? selection)
    {
        if (selection is null)
            return false;
        if (selection.IsAlternateScreen != _isAlternateScreen)
            return false;
        if (selection.BufferGeneration != _bufferGeneration)
            return false;
        if (selection.Start.LineSeqId > selection.End.LineSeqId)
            return false;
        if (selection.Start.LineSeqId == selection.End.LineSeqId && selection.Start.Column > selection.End.Column)
            return false;

        long oldest = _isAlternateScreen ? 0 : _baseSeqId;
        long newest = oldest + (_isAlternateScreen ? 0 : _scrollbackCount) + _rows - 1;
        return selection.Start.LineSeqId >= oldest && selection.End.LineSeqId <= newest;
    }

    public (bool Valid, string Text) TryGetSelectionText(TerminalSelectionRange? selection)
    {
        lock (_lock)
        {
            if (!IsSelectionValidUnlocked(selection) || selection is null)
                return (false, string.Empty);

            long baseSeq = _isAlternateScreen ? 0 : _baseSeqId;
            var sb = new StringBuilder();

            for (long seq = selection.Start.LineSeqId; seq <= selection.End.LineSeqId; seq++)
            {
                int lineIdx = (int)(seq - baseSeq);
                GetLineUnlocked(lineIdx, out char[] chars, out bool softWrapped);
                if (chars.Length == 0)
                {
                    if (seq < selection.End.LineSeqId && !softWrapped)
                        sb.AppendLine();
                    continue;
                }

                int c0 = seq == selection.Start.LineSeqId ? Math.Clamp(selection.Start.Column, 0, chars.Length - 1) : 0;
                int c1 = seq == selection.End.LineSeqId ? Math.Clamp(selection.End.Column, 0, chars.Length - 1) : chars.Length - 1;
                if (c1 < c0)
                {
                    if (seq < selection.End.LineSeqId && !softWrapped)
                        sb.AppendLine();
                    continue;
                }

                string segment = new string(chars, c0, c1 - c0 + 1);
                bool isLastSelectedLine = seq == selection.End.LineSeqId;
                if (isLastSelectedLine)
                {
                    sb.Append(segment.TrimEnd());
                }
                else if (softWrapped)
                {
                    // Soft-wrapped logical line continues onto the next physical row without an inserted newline.
                    sb.Append(segment);
                }
                else
                {
                    sb.AppendLine(segment.TrimEnd());
                }
            }

            return (true, sb.ToString());
        }
    }

    public bool TryMapSelectionToViewport(
        TerminalSelectionRange? selection,
        int scrollOffsetFromBottom,
        out int startRow,
        out int startCol,
        out int endRow,
        out int endCol)
    {
        startRow = startCol = endRow = endCol = 0;
        lock (_lock)
        {
            if (!IsSelectionValidUnlocked(selection) || selection is null || _rows <= 0 || _cols <= 0)
                return false;

            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            int offset = Math.Clamp(scrollOffsetFromBottom, 0, effectiveScrollback);
            int totalLines = effectiveScrollback + _rows;
            int viewportTopIdx = Math.Max(0, totalLines - _rows - offset);
            long baseSeq = _isAlternateScreen ? 0 : _baseSeqId;

            long vpStartSeq = baseSeq + viewportTopIdx;
            long vpEndSeq = vpStartSeq + _rows - 1;

            if (selection.End.LineSeqId < vpStartSeq || selection.Start.LineSeqId > vpEndSeq)
                return false;

            if (selection.Start.LineSeqId < vpStartSeq)
            {
                startRow = 0;
                startCol = 0;
            }
            else
            {
                startRow = (int)(selection.Start.LineSeqId - vpStartSeq);
                startCol = Math.Clamp(selection.Start.Column, 0, _cols - 1);
            }

            if (selection.End.LineSeqId > vpEndSeq)
            {
                endRow = _rows - 1;
                endCol = _cols - 1;
            }
            else
            {
                endRow = (int)(selection.End.LineSeqId - vpStartSeq);
                endCol = Math.Clamp(selection.End.Column, 0, _cols - 1);
            }

            return true;
        }
    }

    private int FindLastNonWhitespaceColumnUnlocked(int lineIdx)
    {
        GetLineUnlocked(lineIdx, out char[] chars, out _);
        for (int c = chars.Length - 1; c >= 0; c--)
        {
            if (chars[c] != ' ' && chars[c] != '\0')
                return c;
        }
        return -1;
    }

    private void GetLineUnlocked(int lineIdx, out char[] chars, out bool softWrapped)
    {
        if (!_isAlternateScreen && lineIdx >= 0 && lineIdx < _scrollbackCount)
        {
            TerminalCell[] sbLine = GetScrollbackRowUnlocked(lineIdx);
            chars = new char[sbLine.Length];
            for (int c = 0; c < sbLine.Length; c++)
                chars[c] = sbLine[c].Char;
            softWrapped = GetScrollbackSoftWrappedUnlocked(lineIdx);
            return;
        }

        int gridRow = lineIdx - (_isAlternateScreen ? 0 : _scrollbackCount);
        if (gridRow >= 0 && gridRow < _rows)
        {
            chars = new char[_cols];
            for (int c = 0; c < _cols; c++)
                chars[c] = _grid[gridRow, c].Char;
            softWrapped = gridRow < _gridSoftWrapped.Length && _gridSoftWrapped[gridRow];
            return;
        }

        chars = [];
        softWrapped = false;
    }

    public string GetSelectionText(int startRow, int startCol, int endRow, int endCol, int scrollOffsetFromBottom = 0)
    {
        TerminalSelectionRange? range = CreateSelectionFromViewport(startRow, startCol, endRow, endCol, scrollOffsetFromBottom);
        (bool valid, string text) = TryGetSelectionText(range);
        return valid ? text : string.Empty;
    }

    /// <summary>
    /// Searches scrollback and visible buffer (bottom-up) for query, returning matching scroll offset or -1.
    /// </summary>
    public int FindMatchScrollOffset(string query, int skipMatches = 0)
    {
        if (string.IsNullOrEmpty(query)) return -1;
        lock (_lock)
        {
            int effectiveScrollback = _isAlternateScreen ? 0 : _scrollbackCount;
            int totalLines = effectiveScrollback + _rows;
            int found = 0;

            for (int lineIdx = totalLines - 1; lineIdx >= 0; lineIdx--)
            {
                string lineText;
                if (!_isAlternateScreen && lineIdx < _scrollbackCount)
                {
                    TerminalCell[] row = GetScrollbackRowUnlocked(lineIdx);
                    var arr = new char[row.Length];
                    for (int i = 0; i < row.Length; i++) arr[i] = row[i].Char;
                    lineText = new string(arr);
                }
                else
                {
                    int gr = lineIdx - effectiveScrollback;
                    var arr = new char[_cols];
                    for (int c = 0; c < _cols; c++) arr[c] = _grid[gr, c].Char;
                    lineText = new string(arr);
                }

                if (lineText.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    if (found == skipMatches)
                    {
                        int distFromBottom = (totalLines - 1) - lineIdx;
                        return Math.Clamp(distFromBottom - (_rows / 2), 0, effectiveScrollback);
                    }
                    found++;
                }
            }
            return -1;
        }
    }

    public string GetPlainText(int scrollOffsetFromBottom = 0)
    {
        var (visible, _, _, _, _) = Snapshot(scrollOffsetFromBottom);
        int rows = visible.GetLength(0);
        int cols = visible.GetLength(1);
        var sb = new StringBuilder();
        for (int r = 0; r < rows; r++)
        {
            var rowChars = new char[cols];
            for (int c = 0; c < cols; c++)
                rowChars[c] = visible[r, c].Char;
            sb.AppendLine(new string(rowChars).TrimEnd());
        }
        return sb.ToString();
    }

    public string GetAllTextWithScrollback()
    {
        lock (_lock)
        {
            var sb = new StringBuilder();
            if (!_isAlternateScreen)
            {
                for (int idx = 0; idx < _scrollbackCount; idx++)
                {
                    TerminalCell[] line = GetScrollbackRowUnlocked(idx);
                    var arr = new char[line.Length];
                    for (int i = 0; i < line.Length; i++) arr[i] = line[i].Char;
                    sb.AppendLine(new string(arr).TrimEnd());
                }
            }
            for (int r = 0; r < _rows; r++)
            {
                var arr = new char[_cols];
                for (int c = 0; c < _cols; c++) arr[c] = _grid[r, c].Char;
                sb.AppendLine(new string(arr).TrimEnd());
            }
            return sb.ToString();
        }
    }

    private void ProcessChar(char ch)
    {
        switch (_state)
        {
            case ParseState.Normal:
                if (ch == '\u001b') { _state = ParseState.Escape; return; }
                if (ch == '\r') { _cursorX = 0; return; }
                if (ch == '\n')
                {
                    if (_capturingCommandOutput && !_isAlternateScreen &&
                        _commandOutputBuffer.Length < MaxCapturedCommandOutputChars &&
                        _capturedCommandOutputLines < MaxCapturedCommandOutputLines)
                    {
                        _commandOutputBuffer.Append('\n');
                        _capturedCommandOutputLines++;
                    }
                    NewLine();
                    return;
                }
                if (ch == '\b') { if (_cursorX > 0) _cursorX--; return; }
                if (ch == '\t')
                {
                    int nextTab = ((_cursorX / 8) + 1) * 8;
                    _cursorX = Math.Min(_cols - 1, nextTab);
                    return;
                }
                if (ch == '\a') return;
                if (ch >= ' ')
                {
                    if (_capturingCommandOutput && !_isAlternateScreen &&
                        _commandOutputBuffer.Length < MaxCapturedCommandOutputChars &&
                        _capturedCommandOutputLines < MaxCapturedCommandOutputLines)
                    {
                        _commandOutputBuffer.Append(ch);
                    }
                    PutChar(ch);
                }
                return;

            case ParseState.Escape:
                if (ch == '[') { _paramBuf.Clear(); _state = ParseState.Csi; }
                else if (ch == ']') { _oscBuf.Clear(); _state = ParseState.Osc; }
                else if (ch is '(' or ')' or '*' or '+') { _state = ParseState.Charset; }
                else if (ch == '7') { _savedCursorX = _cursorX; _savedCursorY = _cursorY; _state = ParseState.Normal; }
                else if (ch == '8') { _cursorX = Math.Clamp(_savedCursorX, 0, _cols - 1); _cursorY = Math.Clamp(_savedCursorY, 0, _rows - 1); _state = ParseState.Normal; }
                else if (ch == 'D') { NewLine(); _state = ParseState.Normal; }
                else if (ch == 'E') { _cursorX = 0; NewLine(); _state = ParseState.Normal; }
                else if (ch == 'M') { ReverseIndex(); _state = ParseState.Normal; }
                else if (ch == 'c') { ResetTerminal(); _state = ParseState.Normal; }
                else { _state = ParseState.Normal; }
                return;

            case ParseState.Charset:
                // Consume charset designator byte (e.g., 'B', '0') cleanly without printing it.
                _state = ParseState.Normal;
                return;

            case ParseState.Csi:
                if (ch >= 0x40 && ch <= 0x7E)
                {
                    HandleCsi(ch, _paramBuf.ToString());
                    _state = ParseState.Normal;
                }
                else
                {
                    if (_paramBuf.Length < 64)
                        _paramBuf.Append(ch);
                }
                return;

            case ParseState.Osc:
                if (ch == '\a')
                {
                    HandleOsc(_oscBuf.ToString());
                    _state = ParseState.Normal;
                }
                else if (ch == '\u001b')
                {
                    _state = ParseState.OscEsc;
                }
                else if (_oscBuf.Length < 256)
                {
                    _oscBuf.Append(ch);
                }
                return;

            case ParseState.OscEsc:
                if (ch == '\\')
                    HandleOsc(_oscBuf.ToString());
                _state = ParseState.Normal;
                return;
        }
    }

    private void PutChar(char ch)
    {
        if (_cursorX >= _cols)
        {
            if (_cursorY >= 0 && _cursorY < _gridSoftWrapped.Length)
                _gridSoftWrapped[_cursorY] = true;
            _cursorX = 0;
            NewLine();
        }
        uint fg = _currentReverse ? _currentBg : _currentFg;
        uint bg = _currentReverse ? _currentFg : _currentBg;
        _grid[_cursorY, _cursorX] = new TerminalCell(ch, fg, bg, _currentBold, _currentFaint, _currentItalic);
        _cursorX++;
    }

    private void NewLine()
    {
        if (_cursorY == _scrollBottom)
        {
            ScrollRegionUp(_scrollTop, _scrollBottom, 1);
        }
        else if (_cursorY + 1 < _rows)
        {
            _cursorY++;
        }
    }

    private void ReverseIndex()
    {
        if (_cursorY == _scrollTop)
        {
            ScrollRegionDown(_scrollTop, _scrollBottom, 1);
        }
        else if (_cursorY > 0)
        {
            _cursorY--;
        }
    }

    private void ScrollRegionUp(int top, int bottom, int count)
    {
        top = Math.Clamp(top, 0, _rows - 1);
        bottom = Math.Clamp(bottom, top, _rows - 1);
        count = Math.Clamp(count, 1, bottom - top + 1);

        bool pushScrollback = !_isAlternateScreen && top == 0 && bottom == _rows - 1;
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int n = 0; n < count; n++)
        {
            if (pushScrollback)
            {
                TerminalCell[] topRow;
                if (_scrollbackCount >= _maxScrollbackLines)
                {
                    // O(1) circular ring eviction + row-array reuse to eliminate O(N) List.RemoveAt(0) shifts and GC churn.
                    TerminalCell[]? evicted = _scrollbackRing[_scrollbackHead];
                    topRow = evicted is not null && evicted.Length == _cols ? evicted : new TerminalCell[_cols];
                    for (int c = 0; c < _cols; c++)
                        topRow[c] = _grid[0, c];
                    _scrollbackRing[_scrollbackHead] = topRow;
                    _scrollbackSoftWrappedRing[_scrollbackHead] = _gridSoftWrapped.Length > 0 && _gridSoftWrapped[0];
                    _scrollbackHead = (_scrollbackHead + 1) % _maxScrollbackLines;
                    _baseSeqId++;
                }
                else
                {
                    topRow = new TerminalCell[_cols];
                    for (int c = 0; c < _cols; c++)
                        topRow[c] = _grid[0, c];
                    int tail = (_scrollbackHead + _scrollbackCount) % _maxScrollbackLines;
                    _scrollbackRing[tail] = topRow;
                    _scrollbackSoftWrappedRing[tail] = _gridSoftWrapped.Length > 0 && _gridSoftWrapped[0];
                    _scrollbackCount++;
                }
                if (_hasCommandInputStart)
                    _commandInputStartRow = Math.Max(-1, _commandInputStartRow - 1);
            }

            if (bottom > top)
            {
                Array.Copy(_grid, (top + 1) * _cols, _grid, top * _cols, (bottom - top) * _cols);
                Array.Copy(_gridSoftWrapped, top + 1, _gridSoftWrapped, top, bottom - top);
            }

            for (int c = 0; c < _cols; c++)
                _grid[bottom, c] = blank;
            _gridSoftWrapped[bottom] = false;
        }
    }

    private void ScrollRegionDown(int top, int bottom, int count)
    {
        top = Math.Clamp(top, 0, _rows - 1);
        bottom = Math.Clamp(bottom, top, _rows - 1);
        count = Math.Clamp(count, 1, bottom - top + 1);

        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int n = 0; n < count; n++)
        {
            for (int r = bottom; r > top; r--)
            {
                for (int c = 0; c < _cols; c++)
                    _grid[r, c] = _grid[r - 1, c];
                _gridSoftWrapped[r] = _gridSoftWrapped[r - 1];
            }

            for (int c = 0; c < _cols; c++)
                _grid[top, c] = blank;
            _gridSoftWrapped[top] = false;
        }
    }

    private void EnterAlternateScreen()
    {
        if (_isAlternateScreen) return;
        _savedMainGrid = _grid;
        _savedMainGridSoftWrapped = _gridSoftWrapped;
        _savedMainCursorX = _cursorX;
        _savedMainCursorY = _cursorY;
        _grid = new TerminalCell[_rows, _cols];
        _gridSoftWrapped = new bool[_rows];
        _isAlternateScreen = true;
        _capturingCommandOutput = false;
        _commandOutputBuffer.Clear();
        _capturedCommandOutputLines = 0;
        _bufferGeneration++;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _cursorX = 0;
        _cursorY = 0;
        ClearGrid();
    }

    private void ExitAlternateScreen()
    {
        if (!_isAlternateScreen) return;
        if (_savedMainGrid is not null &&
            _savedMainGrid.GetLength(0) == _rows &&
            _savedMainGrid.GetLength(1) == _cols)
        {
            _grid = _savedMainGrid;
            _gridSoftWrapped = _savedMainGridSoftWrapped is not null && _savedMainGridSoftWrapped.Length == _rows
                ? _savedMainGridSoftWrapped
                : new bool[_rows];
        }
        else
        {
            _grid = new TerminalCell[_rows, _cols];
            _gridSoftWrapped = new bool[_rows];
            ClearGrid();
        }
        _savedMainGrid = null;
        _savedMainGridSoftWrapped = null;
        _isAlternateScreen = false;
        _bufferGeneration++;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _cursorX = Math.Clamp(_savedMainCursorX, 0, _cols - 1);
        _cursorY = Math.Clamp(_savedMainCursorY, 0, _rows - 1);
    }

    private void ResetTerminal()
    {
        _isAlternateScreen = false;
        _savedMainGrid = null;
        _savedMainGridSoftWrapped = null;
        _bufferGeneration++;
        _hasCommandInputStart = false;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _cursorX = 0;
        _cursorY = 0;
        _cursorVisible = true;
        _applicationCursorKeys = false;
        _bracketedPasteMode = false;
        _mouseTrackingMode = TerminalMouseTrackingMode.None;
        _sgrMouseMode = false;
        ResetAttributes();
        ClearGrid();
    }

    private void HandleOsc(string payload)
    {
        int semi = payload.IndexOf(';');
        if (semi <= 0) return;

        if (payload.StartsWith("0;", StringComparison.Ordinal) || payload.StartsWith("2;", StringComparison.Ordinal))
        {
            string title = payload[(semi + 1)..].Trim();
            if (!string.IsNullOrEmpty(title))
                _windowTitle = title;
        }
        else if (payload.StartsWith("9;9;", StringComparison.Ordinal))
        {
            // ConPTY / Windows Terminal OSC 9;9;<cwd> working directory notification
            string cwd = payload[4..].Trim().Trim('"');
            if (!string.IsNullOrEmpty(cwd) && !string.Equals(_currentWorkingDirectory, cwd, StringComparison.OrdinalIgnoreCase))
            {
                _currentWorkingDirectory = cwd;
                _pendingOrderedEvents.Add((true, cwd, null));
            }
        }
        else if (payload.StartsWith("7;", StringComparison.Ordinal))
        {
            string uriText = payload[2..].Trim();
            if (Uri.TryCreate(uriText, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                string localPath = uri.LocalPath;
                if (!string.IsNullOrEmpty(localPath) && !string.Equals(_currentWorkingDirectory, localPath, StringComparison.OrdinalIgnoreCase))
                {
                    _currentWorkingDirectory = localPath;
                    _pendingOrderedEvents.Add((true, localPath, null));
                }
            }
        }
        else if (payload.StartsWith("133;", StringComparison.Ordinal))
        {
            // FinalTerm / Windows Terminal OSC 133 shell integration markers:
            // A = Prompt start, B = Command input start, C = Command execution start, D[;exit] = Command finished.
            string body = payload[4..].Trim();
            if (body.Length > 0)
            {
                _osc133Seen = true;
                char marker = body[0];
                switch (marker)
                {
                    case 'A':
                        _promptState = ShellPromptState.PromptReady;
                        _hasCommandInputStart = false;
                        _capturingCommandOutput = false;
                        _commandOutputBuffer.Clear();
                        _capturedCommandOutputLines = 0;
                        _promptSequenceCount++;
                        if (!_isAlternateScreen)
                            _pendingPromptLineSeqId = _baseSeqId + _scrollbackCount + _cursorY;
                        break;
                    case 'B':
                        _promptState = ShellPromptState.CommandEditing;
                        _hasCommandInputStart = true;
                        _capturingCommandOutput = false;
                        _commandOutputBuffer.Clear();
                        _capturedCommandOutputLines = 0;
                        _commandInputStartRow = _cursorY;
                        _commandInputStartCol = _cursorX;
                        break;
                    case 'C':
                        _promptState = ShellPromptState.CommandRunning;
                        _hasCommandInputStart = false;
                        _commandOutputBuffer.Clear();
                        _capturedCommandOutputLines = 0;
                        _capturingCommandOutput = CaptureTransientCommandOutput && !_isAlternateScreen;
                        string? safeCmdHint = null;
                        string[] cParts = body.Split(';', StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 1; i < cParts.Length; i++)
                        {
                            string tok = cParts[i].Trim();
                            if (tok.StartsWith("cmd=", StringComparison.OrdinalIgnoreCase))
                            {
                                safeCmdHint = SanitizeSafeCommandHint(tok[4..]);
                            }
                        }
                        if (!_isAlternateScreen)
                        {
                            long cmdStartSeq = _baseSeqId + _scrollbackCount + _cursorY;
                            long promptSeq = _pendingPromptLineSeqId ?? cmdStartSeq;
                            var block = new ObservedCommandBlock(
                                BlockId: _nextCommandBlockId++,
                                PromptLineSeqId: promptSeq,
                                CommandStartLineSeqId: cmdStartSeq,
                                CommandEndLineSeqId: null,
                                SafeCommandHint: safeCmdHint,
                                ExitCode: null,
                                Succeeded: null,
                                IsFailure: false,
                                IsCompleted: false,
                                IsEvicted: false,
                                BufferGeneration: _bufferGeneration,
                                Outcome: CommandBlockOutcome.Running);
                            _observedCommandBlocks.Add(block);
                            if (_observedCommandBlocks.Count > MaxObservedCommandBlocks)
                                _observedCommandBlocks.RemoveAt(0);
                            _activeCommandBlockIndex = _observedCommandBlocks.Count - 1;
                        }
                        _pendingOrderedEvents.Add((false, null, new VtCommandLifecycleSignal('C', null, null, 0, null, false, safeCmdHint)));
                        break;
                    case 'D':
                        _promptState = ShellPromptState.PromptReady;
                        _hasCommandInputStart = false;
                        string? capturedSnippet = null;
                        if (_capturingCommandOutput && _commandOutputBuffer.Length > 0)
                        {
                            capturedSnippet = _commandOutputBuffer.ToString().Trim();
                            if (string.IsNullOrWhiteSpace(capturedSnippet))
                                capturedSnippet = null;
                        }
                        _capturingCommandOutput = false;
                        _commandOutputBuffer.Clear();
                        _capturedCommandOutputLines = 0;

                        int? parsedEc = null;
                        bool? parsedOk = null;
                        int parsedErrDelta = 0;
                        long? parsedMs = null;
                        bool isEmpty = false;
                        bool observedInt = false;
                        string[] dParts = body.Split(';', StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 1; i < dParts.Length; i++)
                        {
                            string tok = dParts[i].Trim();
                            if (tok.Equals("empty", StringComparison.OrdinalIgnoreCase))
                            {
                                isEmpty = true;
                            }
                            else if (i == 1 && int.TryParse(tok, out int exitCode))
                            {
                                parsedEc = exitCode;
                                _lastCommandExitCode = exitCode;
                            }
                            else if (tok.StartsWith("ok=", StringComparison.OrdinalIgnoreCase))
                            {
                                string v = tok[3..];
                                if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) parsedOk = true;
                                else if (v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase)) parsedOk = false;
                            }
                            else if (tok.StartsWith("err=", StringComparison.OrdinalIgnoreCase) && int.TryParse(tok[4..], out int errVal))
                            {
                                parsedErrDelta = Math.Max(0, errVal);
                            }
                            else if (tok.StartsWith("ms=", StringComparison.OrdinalIgnoreCase) && long.TryParse(tok[3..], out long msVal))
                            {
                                parsedMs = Math.Max(0, msVal);
                            }
                            else if (tok.StartsWith("int=", StringComparison.OrdinalIgnoreCase))
                            {
                                string v = tok[4..];
                                observedInt = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                            }
                        }
                        if (!_isAlternateScreen && !isEmpty && _activeCommandBlockIndex >= 0 && _activeCommandBlockIndex < _observedCommandBlocks.Count)
                        {
                            ObservedCommandBlock activeBlock = _observedCommandBlocks[_activeCommandBlockIndex];
                            bool failed = !observedInt && ((parsedEc.HasValue && parsedEc.Value != 0)
                                || (parsedOk.HasValue && !parsedOk.Value)
                                || parsedErrDelta > 0);
                            bool explicitSuccess = !observedInt && !failed && ((parsedEc.HasValue && parsedEc.Value == 0) || (parsedOk.HasValue && parsedOk.Value));
                            CommandBlockOutcome outcome = observedInt
                                ? CommandBlockOutcome.Interrupted
                                : failed
                                    ? CommandBlockOutcome.Failed
                                    : explicitSuccess
                                        ? CommandBlockOutcome.Succeeded
                                        : CommandBlockOutcome.Unknown;
                            bool? succeededTriState = outcome switch
                            {
                                CommandBlockOutcome.Succeeded => true,
                                CommandBlockOutcome.Failed => false,
                                _ => null
                            };
                            long endSeq = _baseSeqId + _scrollbackCount + _cursorY;
                            _observedCommandBlocks[_activeCommandBlockIndex] = activeBlock with
                            {
                                CommandEndLineSeqId = endSeq,
                                ExitCode = parsedEc,
                                Succeeded = succeededTriState,
                                IsFailure = outcome == CommandBlockOutcome.Failed,
                                IsCompleted = true,
                                Outcome = outcome
                            };
                        }
                        _activeCommandBlockIndex = -1;
                        _pendingPromptLineSeqId = null;

                        _pendingOrderedEvents.Add((false, null, new VtCommandLifecycleSignal(
                            'D',
                            parsedEc,
                            parsedOk,
                            parsedErrDelta,
                            parsedMs,
                            isEmpty,
                            SafeCommandHint: null,
                            TransientOutputSnippet: isEmpty ? null : capturedSnippet,
                            ObservedInterruption: observedInt)));
                        break;
                }
            }
        }
    }

    private static string? SanitizeSafeCommandHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var sb = new StringBuilder(Math.Min(raw.Length, 48));
        foreach (char c in raw.Trim())
        {
            if (sb.Length >= 48) break;
            if (char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ')
                sb.Append(c);
        }
        string cleaned = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private void HandleCsi(char finalChar, string rawParams)
    {
        bool isPrivate = rawParams.StartsWith('?');
        string clean = isPrivate ? rawParams[1..] : rawParams;
        bool hasIntermediate = false;
        foreach (char ch in clean)
        {
            if (ch >= 0x20 && ch <= 0x2F)
            {
                hasIntermediate = true;
                break;
            }
        }

        // Ignore unsupported intermediate CSI queries/sequences (e.g., DECRQM CSI ? Ps $ p, DECSCUSR CSI Ps SP q)
        // without mutating alternate-screen, cursor visibility, or grid state.
        if (hasIntermediate)
            return;

        int[] nums = ParseParams(clean);
        int p0 = nums.Length > 0 ? nums[0] : 0;
        int p1 = nums.Length > 1 ? nums[1] : 0;

        if (isPrivate)
        {
            if (finalChar is 'h' or 'l')
            {
                bool enable = finalChar == 'h';
                foreach (int mode in nums)
                {
                    if (mode == 1)
                        _applicationCursorKeys = enable;
                    else if (mode == 25)
                        _cursorVisible = enable;
                    else if (mode == 2004)
                        _bracketedPasteMode = enable;
                    else if (mode == 1006)
                        _sgrMouseMode = enable;
                    else if (mode is 1000 or 1002 or 1003)
                    {
                        if (enable)
                            _mouseTrackingMode = (TerminalMouseTrackingMode)mode;
                        else if ((int)_mouseTrackingMode == mode)
                            _mouseTrackingMode = TerminalMouseTrackingMode.None;
                    }
                    else if (mode is 1049 or 1047 or 47)
                    {
                        if (enable) EnterAlternateScreen();
                        else ExitAlternateScreen();
                    }
                }
            }
            return;
        }

        switch (finalChar)
        {
            case 'A': _cursorY = Math.Max(_scrollTop, _cursorY - Math.Max(1, p0)); break;
            case 'B': _cursorY = Math.Min(_scrollBottom, _cursorY + Math.Max(1, p0)); break;
            case 'C': _cursorX = Math.Min(_cols - 1, _cursorX + Math.Max(1, p0)); break;
            case 'D': _cursorX = Math.Max(0, _cursorX - Math.Max(1, p0)); break;
            case 'E': _cursorY = Math.Min(_rows - 1, _cursorY + Math.Max(1, p0)); _cursorX = 0; break;
            case 'F': _cursorY = Math.Max(0, _cursorY - Math.Max(1, p0)); _cursorX = 0; break;
            case 'G': _cursorX = Math.Clamp(Math.Max(1, p0) - 1, 0, _cols - 1); break;
            case 'd': _cursorY = Math.Clamp(Math.Max(1, p0) - 1, 0, _rows - 1); break;
            case 'H':
            case 'f':
                _cursorY = Math.Clamp(Math.Max(1, p0) - 1, 0, _rows - 1);
                _cursorX = Math.Clamp(Math.Max(1, p1) - 1, 0, _cols - 1);
                break;
            case 'J':
                if (p0 == 2) ClearGrid();
                else if (p0 == 3)
                {
                    ClearGrid();
                    if (!_isAlternateScreen)
                    {
                        ClearScrollbackUnlocked();
                        _bufferGeneration++;
                    }
                }
                else if (p0 == 0) ClearFromCursorToEnd();
                else if (p0 == 1) ClearFromStartToCursor();
                break;
            case 'K':
                if (p0 == 0) ClearLineRange(_cursorY, _cursorX, _cols);
                else if (p0 == 1) ClearLineRange(_cursorY, 0, _cursorX + 1);
                else if (p0 == 2) ClearLineRange(_cursorY, 0, _cols);
                break;
            case 'L': // Insert Lines (IL)
                if (_cursorY >= _scrollTop && _cursorY <= _scrollBottom)
                    ScrollRegionDown(_cursorY, _scrollBottom, Math.Max(1, p0));
                break;
            case 'M': // Delete Lines (DL)
                if (_cursorY >= _scrollTop && _cursorY <= _scrollBottom)
                    ScrollRegionUp(_cursorY, _scrollBottom, Math.Max(1, p0));
                break;
            case '@': // Insert Blank Characters (ICH)
                InsertChars(Math.Max(1, p0));
                break;
            case 'P': // Delete Characters (DCH)
                DeleteChars(Math.Max(1, p0));
                break;
            case 'X': // Erase Characters (ECH)
                ClearLineRange(_cursorY, _cursorX, _cursorX + Math.Max(1, p0));
                break;
            case 'S': // Scroll Up (SU)
                ScrollRegionUp(_scrollTop, _scrollBottom, Math.Max(1, p0));
                break;
            case 'T': // Scroll Down (SD)
                ScrollRegionDown(_scrollTop, _scrollBottom, Math.Max(1, p0));
                break;
            case 'r': // DECSTBM Set Scrolling Region
                int top = Math.Clamp((p0 > 0 ? p0 : 1) - 1, 0, _rows - 1);
                int bottom = Math.Clamp((p1 > 0 ? p1 : _rows) - 1, 0, _rows - 1);
                if (top < bottom)
                {
                    _scrollTop = top;
                    _scrollBottom = bottom;
                    _cursorX = 0;
                    _cursorY = 0;
                }
                break;
            case 's':
                _savedCursorX = _cursorX;
                _savedCursorY = _cursorY;
                break;
            case 'u':
                _cursorX = Math.Clamp(_savedCursorX, 0, _cols - 1);
                _cursorY = Math.Clamp(_savedCursorY, 0, _rows - 1);
                break;
            case 'm':
                ApplySgr(nums);
                break;
        }
    }

    private void InsertChars(int count)
    {
        if (_cursorX >= _cols || _cursorY < 0 || _cursorY >= _rows) return;
        int col = Math.Max(0, _cursorX);
        int n = Math.Clamp(count, 1, _cols - col);
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int c = _cols - 1; c >= col + n; c--)
            _grid[_cursorY, c] = _grid[_cursorY, c - n];
        for (int c = col; c < col + n && c < _cols; c++)
            _grid[_cursorY, c] = blank;
    }

    private void DeleteChars(int count)
    {
        if (_cursorX >= _cols || _cursorY < 0 || _cursorY >= _rows) return;
        int col = Math.Max(0, _cursorX);
        int n = Math.Clamp(count, 1, _cols - col);
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int c = col; c < _cols - n; c++)
            _grid[_cursorY, c] = _grid[_cursorY, c + n];
        for (int c = _cols - n; c < _cols; c++)
            _grid[_cursorY, c] = blank;
    }

    private void ClearFromStartToCursor()
    {
        for (int r = 0; r < _cursorY; r++)
            ClearLineRange(r, 0, _cols);
        ClearLineRange(_cursorY, 0, _cursorX + 1);
    }

    private void ApplySgr(int[] nums)
    {
        if (nums.Length == 0)
        {
            ResetAttributes();
            return;
        }

        for (int i = 0; i < nums.Length; i++)
        {
            int code = nums[i];
            if (code == 0) ResetAttributes();
            else if (code == 1) _currentBold = true;
            else if (code == 2) _currentFaint = true;
            else if (code == 3) _currentItalic = true;
            else if (code == 7) _currentReverse = true;
            else if (code == 22) { _currentBold = false; _currentFaint = false; }
            else if (code == 23) _currentItalic = false;
            else if (code == 27) _currentReverse = false;
            else if (code >= 30 && code <= 37) _currentFg = Ansi16Palette[code - 30];
            else if (code == 39) _currentFg = DefaultFg;
            else if (code >= 40 && code <= 47) _currentBg = Ansi16Palette[code - 40];
            else if (code == 49) _currentBg = DefaultBg;
            else if (code >= 90 && code <= 97) _currentFg = Ansi16Palette[code - 90 + 8];
            else if (code >= 100 && code <= 107) _currentBg = Ansi16Palette[code - 100 + 8];
            else if ((code == 38 || code == 48) && i + 2 < nums.Length && nums[i + 1] == 5)
            {
                uint rgb = Ansi256ToRgb(nums[i + 2]);
                if (code == 38) _currentFg = rgb; else _currentBg = rgb;
                i += 2;
            }
            else if ((code == 38 || code == 48) && i + 4 < nums.Length && nums[i + 1] == 2)
            {
                uint rgb = ((uint)Math.Clamp(nums[i + 2], 0, 255) << 16)
                         | ((uint)Math.Clamp(nums[i + 3], 0, 255) << 8)
                         | (uint)Math.Clamp(nums[i + 4], 0, 255);
                if (code == 38) _currentFg = rgb; else _currentBg = rgb;
                i += 4;
            }
        }
    }

    private void ResetAttributes()
    {
        _currentFg = DefaultFg;
        _currentBg = DefaultBg;
        _currentBold = false;
        _currentFaint = false;
        _currentItalic = false;
        _currentReverse = false;
    }

    private static uint Ansi256ToRgb(int n)
    {
        if (n < 0) return DefaultFg;
        if (n < 16) return Ansi16Palette[n];
        if (n < 232)
        {
            int idx = n - 16;
            int r = (idx / 36) * 51;
            int g = ((idx / 6) % 6) * 51;
            int b = (idx % 6) * 51;
            return ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        }
        int gray = Math.Clamp((n - 232) * 10 + 8, 0, 255);
        return ((uint)gray << 16) | ((uint)gray << 8) | (uint)gray;
    }

    private static int[] ParseParams(string s)
    {
        if (string.IsNullOrEmpty(s)) return [];
        string[] parts = s.Split(';');
        var res = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            int.TryParse(parts[i], out res[i]);
        return res;
    }

    private void ClearGrid()
    {
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        for (int r = 0; r < _rows; r++)
        {
            for (int c = 0; c < _cols; c++)
                _grid[r, c] = blank;
            if (r < _gridSoftWrapped.Length)
                _gridSoftWrapped[r] = false;
        }
    }

    private void ClearFromCursorToEnd()
    {
        ClearLineRange(_cursorY, _cursorX, _cols);
        for (int r = _cursorY + 1; r < _rows; r++)
            ClearLineRange(r, 0, _cols);
    }

    private void ClearLineRange(int row, int startCol, int endCol)
    {
        if (row < 0 || row >= _rows) return;
        var blank = new TerminalCell(' ', DefaultFg, DefaultBg, false);
        int s = Math.Clamp(startCol, 0, _cols);
        int e = Math.Clamp(endCol, 0, _cols);
        for (int c = s; c < e; c++)
            _grid[row, c] = blank;
        if (e >= _cols && row < _gridSoftWrapped.Length)
            _gridSoftWrapped[row] = false;
    }
}
