# WorkCtl SC.8 — Interactive System Monitor and Native Process Control

- **Status:** `IMPLEMENTED & QUALIFIED` on feature branch `feat/workctl-r83-sc-8-interactive-system-monitor`
- **Provenance:**
  - `HEADLESS_RENDERER_MEASURED`: 250-process headless frame-time, input-latency, resize, search/sort/tree, and idle-write qualification (`sc8_perf_and_workflows.json`).
  - `LIVE_WINDOWS_TELEMETRY_MEASURED`: Live Windows host fast/medium sampling durations, snapshot publication, disposable-fixture SC.3 two-step termination, and `DisposeAsync()` footprint (`sc8_perf_and_workflows.json`, `sc8_targeted.trx`).
  - `LIVE_CLI_MEASURED`: Redirected-TTY exit code `2` guard for `workctl monitor`/`top`/`htop` and 5x `workctl proc top --json` baseline (`sc8_perf_and_workflows.json`).
  - `ATTENDED_DESKTOP_PENDING_OPERATOR`: Attended human visual smoothness at 60 FPS, terminal emulator scroll/mouse ergonomics (Windows Terminal / ConHost), and subjective Quiet Graphite contrast in an interactive desktop session.

## 1. Product Goal & Production Reuse

SC.8 delivers an integrated, Linux-inspired interactive terminal system monitor (`workctl monitor`, aliases `workctl top` and `workctl htop`) directly inside `WorkCtlNext` without creating a parallel telemetry engine, invoking an LLM/Ollama, spawning child processes per refresh, installing a permanent background daemon, or launching Windows Task Manager.

Reused production components:
- **Telemetry:** `WindowsTelemetryProvider` (SC.1/SC.2/SC.5B/SC.6A) via `LiveWorkCtlMonitorTelemetrySource`.
- **Command & Mutation Dispatch:** `CapabilityRegistry`, `CapabilityDispatcher`, and `SystemMutationService` (SC.3 two-step authorization: preview -> `ApprovalId` + `ApprovalToken` -> confirmed execution).
- **Terminal & Rendering:** `TerminalSession` (`ITerminalBackend`, alternate screen `?1049h`/`?1049l`, Win32 console mode & UTF-8 restoration) and `DiffRenderer` (synchronized output `?2026h`/`?2026l`, line-differential rendering).
- **Intelligence & Guide:** `StructuredCompletionService`, `CommandKnowledgeCatalog`, `CommandOutcomeIntelligence`, and `GuideCatalog`.

Upstream design inspirations (conceptual interaction patterns only; zero GPL code copied):
- `btop` (Apache-2.0): decoupled sampling/rendering, sparklines/bars, mouse wheel/click interaction.
- `htop` (GPL-2.0): tree toggle (`t`/`F5`), sort (`F6`/`P`/`M`/`N`), live search (`/`), and confirmation-gated process signal flow (`F9`).

## 2. Entry Points & Redirected-TTY Safety

| Command | Behavior in Interactive TTY | Behavior when stdin/stdout Redirected |
|---|---|---|
| `workctl monitor` | Launches alternate-screen interactive monitor | Exits cleanly with code `2`, `stdout_len = 0`, actionable stderr guidance |
| `workctl top` | Alias for `workctl monitor` | Exits cleanly with code `2`, `stdout_len = 0`, actionable stderr guidance |
| `workctl htop` | Alias for `workctl monitor` | Exits cleanly with code `2`, `stdout_len = 0`, actionable stderr guidance |

## 3. Architecture: Decoupled 60 FPS Rendering & Bounded Background Sampling

Five production modules under `src/WorkCtlNext/Terminal/Monitor/`:
1. `MonitorSnapshotModels.cs`: Immutable `MonitorSnapshot`, `ProcessIdentityKey` (`Pid` + `CreationTimeUtcTicks`), `ProcessActionBinding`, `MonitorPerformanceSummary`, and `LiveWorkCtlMonitorTelemetrySource`.
2. `MonitorSamplingCoordinator.cs`: Bounded-concurrency 3-tier background sampler (`250 ms` fast proc/CPU/mem, `1000 ms` medium disk/ports/net/GPU/thermal/fan/power, `4000 ms` / on-demand services) publishing immutable snapshots with deterministic `DisposeAsync()`.
3. `MonitorStateController.cs`: Non-blocking `/` search, 5-field sort + reverse, `ProcessIdentityKey`-tracked selection across reorders, exited-process and PID-reuse detection, expandable/collapsible process trees, `RevalidateProcessAction`, confirmation-gated termination arming, and embedded `:` native command mode with `StructuredCompletionService` ghost suggestions.
4. `SystemMonitorRenderer.cs`: Quiet Graphite / High Contrast ANSI frames, Unicode/ASCII sparklines and bars, 5 views (`1:Processes`, `2:System`, `3:Ports`, `4:Services`, `5:Hardware`), process details drawer, `:` command bar with SGR `2` dim+italic ghost text, and narrow-width degradation.
5. `SystemMonitorApp.cs`: 60 FPS (`16.67 ms`) `PeriodicTimer` render/input loop via `DiffRenderer`, SGR mouse (`?1000h`/`?1006h` with unconditional `?1006l`/`?1000l` cleanup on exit), keyboard/Vim/mouse navigation, and SC.3 two-step process termination dispatch.

## 4. Controls & Interactive Workflows

- **Navigation:** `Up`/`Down`, `j`/`k`, `PageUp`/`PageDown`, `Home`/`End`, mouse click row selection, mouse wheel scroll.
- **Views:** `Tab`/`Shift+Tab` or `1` (`Processes`), `2` (`System`), `3` (`Ports`), `4` (`Services`), `5` (`Hardware`).
- **Search & Sort:** `/` (non-blocking live filter, `Enter` keeps filter, `Esc` clears), `F6`/`s` cycle sort, `P` (CPU), `M` (Memory), `N` (PID), `r`/`I` reverse.
- **Process Tree & Details:** `t`/`F5` toggle tree view, `+`/`=` expand, `-` collapse, `*` toggle all, `d`/`Enter` details drawer.
- **Confirmation-Gated Process Control (`F9` / `K`):** Captures `ProcessActionBinding` (`PID` + `CreationTimeUtcTicks` + `ExpectedName`), prompts `y`/`N`, revalidates live snapshot against exit/PID reuse, dispatches SC.3 preview (`Confirmed: false, DryRun: false`) to validate policy and mint single-use `ApprovalId` + `ApprovalToken`, re-verifies `CreationTimeUtcTicks`, and dispatches SC.3 confirmed execution (`Confirmed: true`). Zero silent mutations.
- **Embedded Native Command Mode (`:`):** Reuses `StructuredCompletionService` with SGR `2` dim+italic ghost text (`Tab` accepts), dispatches read-only WorkCtl capabilities (`proc inspect`, `proc tree`, `port list`, `port who`, `sys health`, `gpu status`, `hardware fan`, `power mode`, `svc list`, `disk list`) through `CapabilityDispatcher`, routes unknown/mistyped commands through `CommandOutcomeIntelligence`, and requires interactive confirmation for any `proc stop`/`proc kill`.

## 5. Measured Qualification Results

Primary receipts: `sc8_perf_and_workflows.json`, `sc8_targeted.trx`, `sc7_reg.trx`, `sc5b_sc6a_reg.trx`, `sc4_reg.trx`.

### Test Suites (`202 / 202 Passed, 0 Failed, 0 Skipped`)
- `sc8_targeted` (`Sc8InteractiveSystemMonitorTests`): **7 / 7 Passed**
- `sc7_reg` (`Sc7|R83NativeIntelligence`): **46 / 46 Passed**
- `sc5b_sc6a_reg` (`Sc5b|Sc6a`, serial): **99 / 99 Passed**
- `sc4_reg` (`Sc4`, serial): **50 / 50 Passed**

### Performance & Lifecycle Measurements
- **Headless Renderer (`HEADLESS_RENDERER_MEASURED`, 250 processes, 120x36 -> 92x36 -> 120x36, nav/search/sort/tree):**
  - Frame time: `p50 = 0.562 ms`, `p95 = 0.775 ms`, `p99 = 2.448 ms`, `max = 7.116 ms`
  - Missed `16.67 ms` deadlines: **0 / 200** (renderer p95 headroom: `1,290.3 FPS`)
  - Input handling latency: `p50 = 0.0015 ms`, `p95 = 0.2203 ms`, `max = 1.2173 ms`
  - Idle forced-render observation: 60 consecutive direct `RenderSingleFrame` calls on an unchanged snapshot wrote `9,216` bytes (~153 B/frame for live footer status/frame counter); in the `PeriodicTimer` loop, idle ticks without snapshot/state dirty flags skip rendering.
- **Live Windows Telemetry Sampling (`LIVE_WINDOWS_TELEMETRY_MEASURED`, 300 processes, 166 ports, 2 disks, 3 GPUs):**
  - Fast tier (`proc` + CPU + mem): **33.28 ms** (async background on 250 ms cadence)
  - Medium tier (`disk` + `ports` + `net` + `gpu` + `thermal` + `fan` + `power`): **87.82 ms** (async background on 1000 ms cadence)
  - Coordinator (`1,200 ms` run): **7** immutable snapshot generations published; clean `DisposeAsync()` (`PrivateMemorySize64`: `30.91 MB` -> `31.07 MB` -> `31.18 MB`; `Handles`: `391` -> `401` -> `408`; `Threads`: `17` -> `19` -> `19`).
- **Live CLI Baseline & Guards (`LIVE_CLI_MEASURED`):**
  - `workctl monitor`, `workctl top`, `workctl htop` (redirected TTY): all exit code **`2`**, `stdout_len = 0`, `204.84–265.29 ms`.
  - `workctl proc top --json` (5 consecutive live runs): **`p50 = 805.07 ms`** (`min 780.44 ms`, `max 908.85 ms`, all exit `0`).

## 6. Honest Limitations & Preserved Gates

- `ATTENDED_DESKTOP_PENDING_OPERATOR`: Interactive Windows Terminal / ConHost 60 FPS visual smoothness, mouse wheel/click ergonomics, and live keyboard feel require an attended operator session.
- `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`), and SC.7 honest `40.91%` Top-1 completion accuracy remain preserved unmodified.
- Installed `WorkCtl 1.0.0-rc.3`, `E:\Workspace\Active\WorkCtlNext`, and `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`) remain untouched.

## SC.8.1 — Interactive System Monitor Reliability, Responsiveness, Native Command Integration & Desktop Qualification

Branch: `feat/workctl-r83-sc-8-1-monitor-reliability` (from SC.8 commit `99eaa0cf18d4322ff5e91d1093f02cfb691a827f`).

### External Audit Remediation Matrix (`MON-01`..`MON-14`)
- **MON-01 (Strict Typed Command Parser):** Added `MonitorCommandParser` distinguishing `OmittedFallbackAllowed` from `InvalidArgument`, `AmbiguousArgument`, `UnknownFlag`, `MalformedQuotes`, and `UnexpectedTrailingArgument`. Invalid or malformed arguments never fall back to the selected PID/port.
- **MON-02 (Active-View & Invalidated Selection Ownership):** Destructive process actions (`F9`/`K`) are rejected outside `Processes` view and blocked whenever `SelectedIdentityInvalidated` is set after process exit or PID reuse until explicit re-selection.
- **MON-03 (Atomic Monotonic Snapshot Coordinator):** `MonitorSamplingCoordinator` commits all snapshot updates atomically under lock (`BuildAndCommitSnapshotLocked`) and publishes strictly monotonic generations (`NotifyMonotonic`).
- **MON-04 (UI-Loop-Drained Cancellable Inspection):** `SystemMonitorApp` cancels superseded inspections and drains completions on the UI loop, applying details only when `TryApplyInspectedProcess` matches active identity, open drawer, `Processes` view, and request generation.
- **MON-05 (Non-Blocking Bounded Native Command Runner):** `StartNativeCommandBackground` executes `:` commands off the render thread with bounded timeout (`commandTimeoutMs`) and `Ctrl+C` cancellation while keeping navigation and rendering responsive.
- **MON-06 (Safe Bounded Shutdown & Unconditional Mouse Restore):** `SystemMonitorApp` unconditionally emits `[?1006l[?1000l` before alt-screen restore; `MonitorSamplingCoordinator.DisposeAsync` reports `MonitorShutdownReport` and never disposes synchronization primitives while workers remain active.
- **MON-07 (Isolated Per-Group Freshness & Stale-Kill Gate):** Tracks 11 independent `TelemetryGroupFreshness` states (`Processes`, `Cpu`, `Memory`, `Storage`, `Network`, `Ports`, `Services`, `Gpu`, `Thermal`, `Fans`, `Power`) and blocks destructive termination (`PROCESS_TELEMETRY_ERROR` / `PROCESS_TELEMETRY_STALE`) when process telemetry is failed or stale.
- **MON-08 (Exact Geometry, ANSI/Rune Clipping & Sanitization):** `SystemMonitorRenderer` enforces exact terminal dimensions, provides a `<32x8` minimal fallback, clips ANSI/wide-char lines via `ClipAnsiLineToWidth`, and strips escape/control bytes via `SanitizeUntrusted`.
- **MON-09 (Stateful Fragmented SGR Mouse Parser & Hit-Region Map):** `SgrMouseInputParser` handles fragmented escape sequences cleanly; `BuildFrameWithLayout` returns exact 1-based `MonitorHitRegion` coordinates for tabs, sort columns, and rows.
- **MON-10 (Navigable Secondary Views):** `System`, `Ports`, `Services`, and `Hardware` views support selection navigation, search filtering, sorting, and detail inspection.
- **MON-11 (Cursor-Aware Command Editor & Insert-Only Corrections):** Full cursor editing (`Left`/`Right`/`Home`/`End`/`Delete`/`Backspace`), span-aware completion replacement, insert-only `F2` correction handoff (never auto-executes), and zero view switching on failed command dispatch.
- **MON-12 (Authoritative System & Per-Core CPU):** Uses Win32 `GetSystemTimes` + `ntdll.dll` `NtQuerySystemInformation(SystemProcessorPerformanceInformation = 8)` via `Win32SystemInterop.TryGetPerCoreCpuTimes`.
- **MON-13 (Zero Null-to-Zero Conversion):** Memory and process byte metrics preserve nullability and render `n/a` / `-` rather than `0`.
- **MON-14 (View-Aware Hardware Polling & Honest Provenance):** Skips hardware probes when on `Processes` view, removes unsubstantiated `"Zero dGPU Wake"` text, and displays `GPU_WAKE_STATE_NOT_MEASURED` and `LIVE_OEM_PROVIDER_NOT_CONNECTED`.

### Preserved Honest Gates & Baselines
- `ATTENDED_DESKTOP_PENDING_OPERATOR` (human visual/flicker/mouse/keyboard sign-off still required; automated headless ConPTY qualified separately)
- `DISPLAY_FRAME_PRESENTATION_NOT_MEASURED` (physical display 60 FPS / WPF presentation not measured from headless/ConPTY output)
- `FULL_HOST_QUALIFICATION_PENDING_OPERATOR` (AppContainer-sandboxed runs see 3–8 processes; realistic ~300-process full-host 600s soak and live TCP/IPC tests packaged for ordinary host execution)
- `LIVE_POWER_MUTATION_PENDING_OPERATOR`
- `LIVE_OEM_PROVIDER_NOT_CONNECTED`
- `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`)
- SC.7 honest baseline preserved: Top-1 `9/22 = 40.91%`, Top-3 `19/22 = 86.36%`, MRR `0.6277`, Abstention `2/2`, `0` destructive ghost violations.
- SC.9 (Explicit Reversible System Profiles), SC.10 (Security, Compatibility, Upgrade and Dogfood), SC.6B, and F2–F12 remain future/preserved phases (not implemented in SC.8.1).

### SC.8.1 Final Monitor Qualification Closure
- **Baseline:** `7eaf7b3766943c1a90a39aed379dc80f1786fcb3` on `feat/workctl-r83-sc-8-1-monitor-reliability` (original Evidence ZIP `WorkCtl_R8_3_SC_8_1_Monitor_Reliability_Evidence.zip`, SHA-256 `9a3620e50f609d534e6ba56c7d079277d50c819d6077e31a1ff0faada19f4575`, preserved untouched).
- **Independent Source Review (Static Source + Receipt Inspection Only):**
  - Wave 1 verdict: `CHANGES_REQUIRED` (4 HIGH, 5 MEDIUM): (1) CTS use-after-dispose race on cancel/shutdown, (2) silent process selection jump when live process hidden by search/collapsed tree, (3) vacuous MON-05 test passing unmapped `"health"`, (4) divergent command grammar (`MonitorCommandParser` vs `AgentCli`, including monitor-only `"port inspect"` alias), (5) background `proc.inspect` bypassing `TryApplyInspectedProcess`, (6) mouse events ignoring modal `InputMode`, (7) `GetHardwareItemCount` vs renderer `.Take(3)` cap mismatch, (8) `SgrMouseInputParser` truncated escape wedge, (9) explicit-PID mutation preflight omitting `>10s` age gate.
  - Wave 2 re-review verdict: `APPROVED` (0 HIGH/MEDIUM remaining; 2 non-blocking LOW notes: `--pid=` inline equals asymmetry and dispatch-time `CreationTimeUtcTicks` capture on `:proc inspect`).
- **Test Inventory Reconciliation:**
  - Baseline `sc81_targeted.trx`: `22/22` passed (`15` `Sc81MonitorReliabilityTests` + `7` `Sc8InteractiveSystemMonitorTests`).
  - Closure `sc81_closure_targeted.trx`: `28` total (`21` `Sc81MonitorReliabilityTests` = original `15` + `6` new `Sc81Closure_*` tests, `21/21` passed; `7` `Sc8InteractiveSystemMonitorTests`, `6/7` passed, `1` AppContainer-blocked `Sc8_LiveHostWorkflows` on `GetExtendedTcpTable`). Zero tests removed or renamed.
  - SC.7 regression (`sc7_closure_reg.trx`): `32/32` passed.
  - Prior OEM regression failure (`OEM_05_06_07_08_09_TrustedIdentity_PipeValidation_FutureTimestamp_Cancellation_And_Coexistence`, `TaskCanceledException` at `Sc5b3Sc6a4OperatorReadinessTests.cs:307`): `SOURCE_LEVEL_RACE_IDENTIFIED` (`Task.Run(..., srvCts.Token)` scheduling race at lines 288–308) and `BASELINE_FAILURE_NOT_REPRODUCED` (3/3 baseline reruns passed: `544 ms`, `236 ms`, `264 ms`). Unrelated OEM production code untouched.
- **Controlled Lifecycle & ConPTY Qualification (Closure Candidate `cli/workctl-next.dll` SHA-256 `caf4386629f42961d8a39e5240e2f693c0189b335cc1ad9df8c4de742f5cdd68`):**
  - 20-cycle open/close (`cycles20_qualification.json`, scripted headless backend + live/slow/unavailable providers in AppContainer): `20/20` passed, `0` timeouts, `0` pending workers, `modesRestored=true`, `mouseDisabled=true`, handles plateau `331`, threads `16`, private memory `21.7 MB`.
  - Updated candidate ConPTY (`conpty_closure_qualification.json`, `REAL_WINDOWS_CONPTY_HEADLESS_AUTOMATED_IN_APPCONTAINER`): 2/2 clean exits (`exitCode=0`, alt-screen enter/leave verified, all 5 views, search, keyboard nav, `120x32 -> 90x24 -> 120x32` resizes `hr=0`, malformed `:port inspect 443` rejection, valid `:sys health`, `q` and `Ctrl+C` exits).
  - 600-second controlled soak: executed in Windows AppContainer (`APPCONTAINER_CONTROLLED_SOAK_VERIFIED`; NOT `FULL_HOST_MONITOR_SOAK_VERIFIED`); standalone full-host operator package retained at `E:\Workspace\Audits\WorkCtl\Operator_Packages\WorkCtl_R8_3_SC_8_1_Host_Acceptance`.
- **Publication Status:** `LOCAL_REVIEWED_CHANGES_PENDING_COMMIT` (AppContainer blocks `.git` metadata writes; exact normal host publication script packaged in `GIT_PUBLICATION_HANDOFF.ps1` targeting `feat/workctl-r83-sc-8-1-monitor-reliability`, leaving `origin/main` `57fbbf92c30ca706b2cbe7575c87a82567d08124` and installed `WorkCtl 1.0.0-rc.3` untouched).

### SC.8.1 Operator Package Correction V2 & Final Qualification Closure
- **Production Defect Closures:**
  - **`QC-01` (`SystemMonitorApp.cs`):** `:proc inspect` completions are strictly bound to dispatch-time `ProcessIdentityKey` + exact `InspectRequestGeneration` (`==`), rejecting `MISSING_DISPATCH_IDENTITY`, `PID_MISMATCH`, `UNVERIFIED_CREATION_IDENTITY`, `PID_REUSED`, `_exitRequested`, stale generations, and selection changes with zero current-selection fallback. Details drawer toggles open only after `TryApplyInspectedProcess` succeeds.
  - **`QC-02` (`SystemMonitorApp.cs`, `MonitorStateController.cs`):** Confirmed SC.3 process termination runs off the UI/render loop under strict single-slot `_mutationSlotActive` ownership (`BackgroundMutationLifecycleState`), worker-owned CTS disposal in `finally`, mandatory non-empty/positive preview `CreationTimeUtcTicks` verification (`UNVERIFIED_CREATION_IDENTITY` / `PID_REUSED` rejected before confirmed dispatch), honest `OutcomeUnknown` reporting on post-dispatch cancellation OR provider/transport exception, and zero automatic retries or elevation.
  - **Test Injection Boundary:** `DispatchOverrideForTest`, `HandleKeyAsync(..., bool runCommandInBackground)`, and `DrainBackgroundCompletionsForTest()` are `internal` only (`InternalsVisibleTo("WorkCtlNext.Tests")`), default `null`, and unreachable from production CLI, IPC, environment, settings, or provider configuration.
- **Operator Package V2 (`WorkCtl_R8_3_SC_8_1_Host_Acceptance_V2`) & Controls (`OP-01`..`OP-07`):**
  - `OP-01` & `OP-07`: `Launch-WorkCtlDesktopIsolated.ps1` resolves `terminal/workctl-terminal.exe` from `SHA256_MANIFEST.json`, verifies SHA-256 pre-launch, isolates command-local `PATH`/`APPDATA`/`LOCALAPPDATA`/`WORKCTL_*` with AI/feedback/telemetry disabled, verifies retained `workctl-next.exe` resolution (never RC.3), and records PID + creation ticks.
  - `OP-02`: `GIT_PUBLICATION_HANDOFF.ps1` eliminates all forced worktree removal, preserves dirty worktrees with unexpected files, supports `RESUMABLE_DIRTY_MATCHING_SCOPE`, enforces forward-slash patch headers and explicit file staging, and verifies `origin/main` unchanged.
  - `OP-03`, `OP-04`, `OP-06` & Sec. 8/16: `Run-FullHostQualification.ps1`, `SoakHarnessV2`, and `run_conpty_v2.py` enforce `GetTokenInformation(TokenIsAppContainer)` admission gating (`ORDINARY_HOST` + `>= 600s` + no synthetic backend override), per-event ConPTY delta assertions, explicit `ACTUAL_CONPTY_EXECUTION` vs `CONTROLLED_BACKEND_TEST` provenance, normalized process CPU % overhead (`Process.TotalProcessorTime / (wall * logical_cores)`), and strict exit-code + JSON receipt validation.
  - `OP-05`: `Cleanup-QualificationOutputs.ps1` requires sealed/SHA-256-verified Evidence ZIP, canonical containment in `results\`, zero reparse points, `.workctl_qual_owned.json`, and zero active isolated desktop processes verified by PID + creation ticks.
- **Verification Summary:** Release builds (`WorkCtl.Predictor`, `WorkCtlNext`, `WorkCtlNext.Tests`, `WorkCtlTerminal`) `0 Warning(s), 0 Error(s)`; targeted V2 tests `28/28 passed, 0 failed, 0 skipped`; Wave 3 operator controls `5/5 positive + 11/11 negative` passed deterministically; archived regression accounting `193/209 passed, 16/209 AppContainer-restricted failures` itemized in `trx_16_failures_raw.json`.
- **Preserved Gates:** `FULL_HOST_QUALIFICATION_PENDING_OPERATOR`, `ATTENDED_DESKTOP_PENDING_OPERATOR`, `DISPLAY_FRAME_PRESENTATION_NOT_MEASURED`, `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`), `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), `WorkCtl 1.0.0-rc.3`, and SC.9/SC.10/SC.6B/F2–F12 remain preserved.

### SC.8.1 Final Tooling Integrity & Publication Safety (Operator Package V3)
- **Audit Closures (`PUB-01`, `PUB-02`, `PUB-03`, `CLEAN-01`, `HOST-01`, `HOST-02`):**
  - **`PUB-03` (Complete Cumulative 8-File Source Reconstruction):** Confirmed `WorkCtlNext/src/WorkCtlNext/Cli/AgentCli.cs` (`TryResolveSystemControlCapabilityId`) was absent from baseline `7eaf7b3766943c1a90a39aed379dc80f1786fcb3`, present in `src_wt`, compiled into Candidate V2 (`cfb383f4ee4924f6253c3f93a72c6a34d78df07d502b180b176041d9b9e5ce6a`), and omitted from the 7-file V2 patch. Reconstructed the authoritative 8-file cumulative patch (`remediation_v3_cumulative_normalized.patch`) directly from Git's staged representation with `-c diff.algorithm=myers` pinned, reproducing the exact expected Git tree SHA and 8/8 staged blob OIDs + LF canonical hashes under both `core.autocrlf=false` and `core.autocrlf=true`. Preserved the earlier failed `git archive` CRLF patch separately as diagnostic evidence (`failed_attempts/remediation_v3_archive_eol_failed.patch`).
  - **`PUB-01` & `PUB-02` (`GIT_PUBLICATION_HANDOFF.ps1`):** Fail-closed worktree/index verification (never uses `git checkout --` or `git reset --hard`, preserves unreviewed edits even inside expected files), verifies exact `baseline_commit` parent, 8-file inventory, per-file LF hashes, staged/committed `expected_tree_sha`, and `-c diff.algorithm=myers` patch match across fresh apply, commit, and resume-push paths; distinguishes cached vs. live `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`).
  - **`CLEAN-01` (`Cleanup-QualificationOutputs.ps1`):** Binds cleanup to explicit run-ID receipts, verifies sealed Evidence ZIP SHA-256, checks every directory/file for reparse points (including live Windows junction rejection on `C:\ProgramData\Application Data`; AppContainer blocks `mklink /J`), requires per-file ownership allowlist (`.workctl_qual_owned.json`), and refuses deletion if any tracked PID + creation-tick process is active or unverifiable.
  - **`HOST-01` (`SoakHarnessV2` & `Run-FullHostQualification.ps1`):** Rejects `cycles <= 0` and `durationSeconds <= 0` (exit code `5`), removes the `0.99` soak duration tolerance (`totalWallSec >= durationSeconds` required), and enforces `ORDINARY_HOST` (`TokenIsAppContainer == 0`), `>= 20` cycles, `>= 600s` soak, ConPTY pass, and non-synthetic backend admission gates.
  - **`HOST-02` (`Launch-WorkCtlDesktopIsolated.ps1`):** Verifies all 17 Candidate V2 runtime files against `SHA256_MANIFEST.json`, writes exact production camelCase `WorkCtlSettings` JSON (`assistant.mode = "Disabled"`, `learning.enabled = false`, `intelligence.enableSuggestionFeedbackCapture = false`, `observability.externalTelemetryEnabled = false`, `liveControl.allowMutations = false`) verified directly against production `WorkCtlSettingsStore.Load()` (`loaded_from_disk=true`, `unknown_fields_count=0`, `warnings_count=0`), isolates child-shell resolution, and records `ATTENDED_DESKTOP_PENDING_OPERATOR`.
- **Verification & Independent Review:** Wave 2 qualified `31/31` controls (`6/6` positive + `25/25` negative, `0` failed), including real loopback Smart HTTP Git push/resume and production `WorkCtlSettingsStore.Load()` verification. Fresh-context independent review returned `CONDITIONAL_PASS` (`0` BLOCKER, `2` expected operator-side MAJORs for unexecuted ordinary-host `HOST-01` and live attended desktop `HOST-02`, `7` MINORs; `-c diff.algorithm=myers` pinned in Wave 4). Retained Candidate V2 runtime was not rebuilt (provenance verified directly against `src_wt`). Prior non-blocking review notes `MINOR-3` (unprotected setup window before `Task.Run` in `StartConfirmedTerminationBackground`) and `MINOR-4` (external `_mutationCts?.Cancel()` race window with worker `mutCts.Dispose()`) remain explicitly recorded.
- **Preserved Gates & Boundaries:** `LOCAL_REVIEWED_CHANGES_PENDING_COMMIT`, `FULL_HOST_QUALIFICATION_PENDING_OPERATOR`, `ATTENDED_DESKTOP_PENDING_OPERATOR`, `DISPLAY_FRAME_PRESENTATION_NOT_MEASURED`, `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`), `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), `E:\Workspace\Active\WorkCtlNext`, `WorkCtl 1.0.0-rc.3`, historical Evidence ZIPs, Operator Packages V1/V2, and future phases SC.9/SC.10/SC.6B/F2–F12 remain untouched and preserved.
