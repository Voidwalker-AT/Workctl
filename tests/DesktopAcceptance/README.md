# WorkCtl Operator Desktop Acceptance Workflow

This directory provides a minimal, reusable, ULVO/UTAVO-inspired operator acceptance runner for the native **WorkCtl WPF + ConPTY** desktop application (`workctl-terminal.exe`).

## Design Principles (Transferred from ULVO & UTAVO)
1. **Exact Binary Provenance**: Always resolves and hashes the exact Release WPF candidate (`src\WorkCtlTerminal\bin\Release\net10.0-windows\workctl-terminal.exe`) and refuses to launch `workctl-next.exe` (CLI/TUI) or legacy PowerShell WorkCtl.
2. **Honest Verdicts — Never Mistake Process Launch for GUI Acceptance**: Launching `workctl-terminal.exe` or obtaining an `HWND` does **not** mark any GUI interaction as `PASS`. Only verified human-operator (or authorized interactive desktop) observations with paired backend receipts count as `PASS`.
3. **No WebView2 / CDP**: WorkCtl is native WPF + ConPTY; do not inject browser/CDP automation.
4. **Real Settings Protection**: WorkCtl currently loads `%LOCALAPPDATA%\WorkCtl\settings.json` with no CLI/env override flag. By default, run **Preview & Cancel** checks only. Do **not** overwrite `%LOCALAPPDATA%\WorkCtl\settings.json` unless you explicitly opt in to reversible Save/Reopen testing and restore your original file afterward.
5. **Owned Process Hygiene**: Record PID, executable path, and start timestamp for any process launched by the run. Never kill unrelated `pwsh`, `powershell`, `dotnet`, `python`, or `llama-server` processes by name.

## Usage (Interactive Windows Desktop Session)
```powershell
# 1. Prepare disposable fixtures, record binary & preservation hashes, and print exact launch command (safe dry-run):
powershell -NoProfile -ExecutionPolicy Bypass -File tests\DesktopAcceptance\Run-DesktopAcceptance.ps1

# 2. Launch the pinned Release candidate interactively for operator walkthrough:
powershell -NoProfile -ExecutionPolicy Bypass -File tests\DesktopAcceptance\Run-DesktopAcceptance.ps1 -LaunchInteractive
```
