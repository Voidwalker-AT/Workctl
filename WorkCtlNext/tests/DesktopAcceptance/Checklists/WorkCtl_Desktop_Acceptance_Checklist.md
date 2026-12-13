# WorkCtl Desktop Acceptance Checklist (Operator Run Card)

> **Rule**: Never mark an item `PASS` based on process launch, HWND presence, or CLI tests. Pair each GUI check with an actual visible observation and backend/state receipt.

## 1. Terminal & Shell Profiles (Phase 7)
- [ ] **Immediate Input**: Launch `workctl-terminal.exe` → type immediately → visible cursor, active focus, harmless command output appears.
- [ ] **Native PowerShell**: Run `$x = 42`, `$x`, `Get-Location`, `Get-ChildItem | Select-Object -First 3` → persistent variable, persistent cwd, native pipeline output, prompt returns.
- [ ] **Shell Profiles**: Open tabs via Profile Picker (`▾` / `Ctrl+Shift+O`) for PowerShell 7, Windows PowerShell 5.1, and CMD; verify each profile separately.
- [ ] **Tab Management**: Open 2 tabs, set distinct variables/directories, switch (`Ctrl+Tab` / `Alt+1..2`), close one tab, confirm the other remains usable.
- [ ] **Keyboard & AltGr**: Verify `Tab` completion, `Ctrl+C`, `Enter`, `Ctrl+R`, copy/paste (`Ctrl+Shift+C/V`), search (`Ctrl+Shift+F`), font zoom (`Ctrl+=/-/0`), `Escape`, and international AltGr characters (record untested layouts explicitly).

## 2. Management Drawers (Phase 8)
- [ ] **Simplified Toolbar & Tools Menu**: Open `Tools ▾` (`Ctrl+Shift+M`); confirm clean monochrome layout.
- [ ] **Task Manager (`Ctrl+Shift+T`)**: Wait for snapshot (not `Loading`), search disposable process, sort (`Alt+M/C/P/N`), inspect, close (`Escape`), confirm focus returns to terminal.
- [ ] **Files (`Ctrl+Shift+E`)**: Navigate disposable fixture (`alpha/` vs `beta/`), verify breadcrumbs, preview `target.py`, close, confirm focus returns.
- [ ] **Packages (`Ctrl+Shift+G`)**: Verify provider identity, freshness, refresh (`F5`), no installs executed.
- [ ] **Projects (`Ctrl+Shift+P`) & Guide (`Ctrl+Shift+H`)**: Open, verify live content, close, confirm focus returns.

## 3. Settings & Shortcuts (Phase 9)
- [ ] **Preview & Cancel**: Type partial command in terminal → open Settings (`Ctrl+,`) → preview font/accent change → Cancel → verify original appearance, surviving terminal tab, and intact partial command.
- [ ] **Save & Reopen (Opt-In Only)**: *(Blocked by default to protect `%LOCALAPPDATA%\WorkCtl\settings.json` unless operator backs up and explicitly authorizes.)*
- [ ] **Shortcut Reference (`Ctrl+Shift+/`)**: Search `task`, verify live filtering, verify global shortcuts (`Ctrl+Shift+N`) do NOT fire while modal is open, press `Escape` to close.
- [ ] **Shortcut Capture Lifecycle**: In Settings → Shortcuts, start recording → `Alt+Tab` away and back → confirm capture mode cancelled automatically with zero accidental changes.

## 4. Assistant & Shell Safety (Phase 10)
- [ ] **File Advice**: Select disposable file outside active shell cwd (`beta/target.py`), ask "How do I run this file?", verify exact absolute path, shell, cwd, and zero auto-execution.
- [ ] **Stale-Context Guard**: Switch terminal tabs after response → confirm stale insert is blocked.
- [ ] **Active `Read-Host` Guard**: Start `Read-Host "test"` → attempt Files/Projects navigation → confirm zero unwanted input reaches `Read-Host`.

## 5. Responsive Layout, Screenshots & Cleanup (Phases 11–14)
- [ ] **Responsive**: Resize to wide (`>= 960px`) and narrow (`< 960px`); verify adaptive drawer preserves ConPTY session without clipping controls; test 100% and 150% DPI where available.
- [ ] **Screenshots (`screenshots/`)**: Capture and pixel-inspect `01_idle_terminal.png` through `13_high_dpi.png` (reject black, stale, occluded, or wrong-app captures).
- [ ] **Cleanup**: Quit WorkCtl normally → verify owned `workctl-terminal.exe` and child shells exit cleanly without touching unrelated processes; verify 6/6 external preservation hashes unchanged.
