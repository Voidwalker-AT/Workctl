# WorkCtl Terminal — Manual Desktop Acceptance & Dogfooding Checklist (32 Steps)

> **Status in headless qualification:** `DESKTOP ACCEPTANCE: BLOCKED` — interactive Windows desktop GUI operator is unavailable in headless automation. Execute these 32 steps on a live Windows desktop session before merging or releasing.

## A. Native Terminal Core (Steps 1–8)
1. Launch `src\WorkCtlTerminal\bin\Release\net10.0-windows\workctl-terminal.exe` from Explorer or PowerShell. Verify the monochrome window opens in < 1s with immediate keyboard focus in the PowerShell 7 ConPTY terminal.
2. Type `Get-Location`, `echo "hello workctl"`, and `$PSVersionTable.PSVersion`; verify zero lag, crisp text rendering, and proper prompt redraw.
3. Run a pipeline with quoting (`Get-ChildItem | Select-Object -First 5 | Format-Table -AutoSize`); verify clean scrolling and scrollback.
4. Open a second tab (`+ WinPS` for Windows PowerShell 5.1) and a third tab (`+ CMD` for `cmd.exe`). Verify independent CWDs and footer status tags (`PS7 [Ready]`, `WinPS [Ready]`, `CMD [Unverified]`).
5. Test mouse text selection + `Ctrl+Shift+C` copy, and paste into the shell; verify clean clipboard transfer.
6. Test `Ctrl+Shift+F` in-terminal search across scrollback (Prev/Next/Esc).
7. Test font zoom (`Ctrl+=`, `Ctrl+-`, `Ctrl+0`) and window resize; verify ConPTY reflows without garbled lines.
8. Close a tab (`Ctrl+Shift+W`) and confirm the underlying shell process terminates cleanly (zero orphan `pwsh.exe`/`cmd.exe` processes in Task Manager).

## B. Unified Shell Safety & Navigation Boundary — F-01 (Steps 9–15)
9. In an idle PS7 tab (`[Ready]`), open Projects (`Ctrl+Shift+P`) and double-click a project; verify status transitions from `Navigation requested...` to `Navigation confirmed: <path>` and `Get-Location` matches.
10. Type a partial command in PS7 (`git status` without pressing Enter). Open Guide (`Ctrl+Shift+H`) and click `Insert into Shell (No Run)` — verify insertion is **BLOCKED** (`partially typed command detected`) with Copy fallback.
11. With the same partial command on the prompt line, open Projects and try `CD in Active Shell` — verify navigation is **BLOCKED** and the safe `Set-Location` command is copied to clipboard instead.
12. Start a multiline prompt in PS7 (`1 +` + Enter -> `>> `). Verify both Insert and Navigation are **BLOCKED**.
13. Run `Read-Host "Pause"` in PS7 (`[Running]`). Verify both Insert and Navigation are **BLOCKED**; cancel with `Ctrl+C` and confirm `[Ready]` returns.
14. Switch to the `CMD` tab (`[Unverified]`). Try `CD in Active Shell` and `Insert into Shell` — verify both fail closed with copy-only fallback (`cd /d "..."` copied).
15. Launch an alternate-screen app (e.g., `vim` or `less`) in PS7 (`[AltScreen]`). Verify both Insert and Navigation are **BLOCKED**.

## C. File Execution Advice & Context-Bound Assistant — F-02, F-03, F-04 (Steps 16–22)
16. Open Files Explorer (`Ctrl+Shift+E`), navigate to a directory **different** from the active shell's CWD, select a `.py` file with spaces/quotes in its name, and click `Ask AI: How to Run`. Verify the suggested command preserves the **full path**, properly quotes it, and labels risk as `[Execution]` (never `ReadOnly`).
17. Select a `.py` file inside a ULVO-managed project and click `Ask AI: How to Run`. Verify WorkCtl surfaces `ulvo inspect <dir> --json` rather than inventing `ulvo run` or silently substituting global PATH Python.
18. Select a `.env` or `id_rsa` file (if present) and ask how to run it; verify immediate refusal (`policy:secret-exclusion`).
19. With an Assistant command displayed for Tab #1 (`PS7`), switch to Tab #2 (`CMD`). Verify `INSERT COMMAND (NO ENTER)` is immediately **DISABLED**, the guard explains the tab/shell mismatch, `COPY COMMAND` remains active, and `REGENERATE` appears.
20. Click `REGENERATE` in Tab #2 and confirm the response rebinds to Tab #2.
21. Ask a verified catalog question (e.g., `"list managed ulvo runtimes"`) with Local LLM enabled (if `llama-server` is running) and verify `ulvo ls` is preserved (`VerifiedCommand` / `AiAssistedExplanation`) and never degraded.
22. Click `INSERT COMMAND (NO ENTER)` on an idle PS7 tab; verify the command text appears at the prompt **without** pressing Enter.

## D. Task Manager, Async Drawers & Opt-In Learning — F-05, F-06, F-07, F-08 (Steps 23–32)
23. Open Task Manager (`Ctrl+Shift+T`) and click `Sort: CPU`. Verify header displays `Sort: CPU% (SAMPLED)` and rows show live sampled CPU% alongside MB.
24. Type the name or PID of a low-RAM background process (outside top 80 by RAM) into the filter box; verify it is found across the full process snapshot.
25. Select a protected system process (e.g., `System` or `csrss`) and verify termination is **BLOCKED** with impact explanation.
26. Select a disposable test process (e.g., `notepad.exe`), verify Impact Preview, test `Graceful Close` or two-step `Force Kill (Arm)` -> `CONFIRM KILL`.
27. Rapidly switch between Tasks (`Ctrl+Shift+T`), Packages (`Ctrl+Shift+G`), Projects (`Ctrl+Shift+P`), and Files (`Ctrl+Shift+E`) before slow loads finish; verify no stale drawer data overwrites the currently open drawer.
28. Open Packages (`Ctrl+Shift+G`), close it with `Esc` while loading, and confirm no crash or stray UI update occurs.
29. Open Command Palette (`Ctrl+Shift+K`) and verify `Local Learning (Opt-in Heuristic)` is **OFF** by default.
30. Enable Local Learning, insert a Guide command, run `Inspect Local Learning Data` from Palette, and confirm only safe command stems (no arguments/paths/external PS history) are recorded.
31. Run `Clear Local Learning Data` from Palette and confirm stored events drop to 0; toggle Local Learning back OFF.
32. Close the main window while a drawer is open and verify clean exit with zero unhandled exceptions or lingering child processes.
