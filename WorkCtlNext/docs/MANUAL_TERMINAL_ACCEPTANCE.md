# Manual Desktop Windows Terminal Acceptance Checklist (Phase 2.1)

Automated unit, ConPTY, shell routing, and termination safety tests verify runtime behavior and zero viewport overflow. Perform final human interactive verification in Windows Terminal:

1. Launch `pwsh 7.6.5` inside Windows Terminal at `C:\Users\hp` and execute:
   `E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe`
2. **Startup Command Editor & Crisp Tree Arrows**: Verify the Command Editor is immediately focused with a visible block/reverse-video cursor (`_`), `[1] Console` renders the compact system strip plus live Shell Transcript below it without blank empty void, and category arrows render cleanly as `▾` / `▸` (zero `?` question marks). Re-test with `--ascii` to verify clean `v` / `>` / `+` / `x` 7-bit fallback.
3. **Intuitive Command Completion & Focus**: Type `ta` and press `Tab` / `Shift+Tab` — confirm completion cycles inside the Command Editor without stealing focus away to the sidebar. Test `Ctrl+N` (Navigation Tree), `Up`/`Down` (auto-skips `off` disabled sections), `Enter` (opens section), `Ctrl+Tab` / `F6` (cycle regions cleanly), `Ctrl+L` / `Esc` (return to Command Editor), and `Ctrl+Q` / `exit` (clean quit).
4. **4-Way Shell Command & Interactive Foreground Handoff**:
   - Native WorkCtl: `pwd`, `cd E:\Workspace\Active`, `tasks`
   - Captured PowerShell: `Get-ChildItem | Select-Object -First 5 Name`, `pwsh $PSVersionTable.PSVersion`
   - Captured CMD: `cmd echo hello && ver`
   - Foreground TTY Handoff: `!pwsh` or `fg pwsh` -> confirm clean exit out of alt-screen into interactive PowerShell, then typing `exit` restores WorkCtl Next alt-screen seamlessly with exit status recorded in the Shell Transcript.
5. **Integrated Task Manager & Guarded Termination**: Open `Tasks` (`Machine -> Tasks` or `tasks`), cycle sort with `s`/`F3` (`Cpu`, `Mem`, `Pid`, `Name`, `Tree`), toggle causal tree view with `t`, filter with `/`, press `Enter` or `i` to inspect executable/PPID/owner/service/unavailable metadata, test `k` on a protected process (blocked cleanly), and test canceling/completing the 2-step Impact Preview -> `KILL <PID>` confirmation on a disposable scratch process only.
6. Verify exit (`Ctrl+Q`, `exit`, or `Ctrl+C` outside Files `MainPane`) leaves host `$PWD` unchanged, cursor visible, console code page restored, and zero orphaned processes.

## WorkCtl Native Intelligent Terminal (`workctl-terminal.exe`) — Manual Desktop Verification
**Automated Environment Status**: `DESKTOP ACCEPTANCE: BLOCKED` (headless automation has no interactive desktop GUI operator).

Run manually on Windows desktop:
```powershell
& E:\Workspace\Active\WorkCtlNext\src\WorkCtlTerminal\bin\Release\net10.0-windows\workctl-terminal.exe
```
Verify:
1. **Monochrome Chrome + ANSI Viewport**: Near-black `#0A0A0A` / `#111111` chrome with crisp white/gray borders; child ANSI colors (e.g. `git status`, `pwsh` syntax colors) render accurately inside the terminal canvas.
2. **Immediate Native Shell + OSC 133 State**: Typing works immediately in PowerShell 7; footer displays `[Ready]` when idle and `[Running]` while a command or `Read-Host` is active; global `$PROFILE` remains untouched.
3. **Safe Command Insertion & AI Assistant (`Ctrl+Shift+A`)**:
   - Open `Ctrl+Shift+A` and ask `"How do I run app.py?"` or `"check scoop updates"`.
   - Confirm `COPY COMMAND` copies cleanly and `INSERT COMMAND (NO ENTER)` inserts text into the prompt WITHOUT pressing Enter when idle, and is **disabled** with an explicit block message during `Read-Host` or an active foreground app.
   - Confirm asking to wipe a disk or read `.env` is refused.
4. **Drawers**: Test `Ctrl+Shift+T` (Tasks + RAM/CPU/PID/Name sort + guarded kill), `Ctrl+Shift+E` (Files + `Ask AI: How to Run`), `Ctrl+Shift+G` (Packages cached vs Force Refresh), `Ctrl+Shift+P` (Projects/ULVO/UTAVO), `Ctrl+Shift+H` (Guide), and `Ctrl+Shift+F` (Search wrap).

