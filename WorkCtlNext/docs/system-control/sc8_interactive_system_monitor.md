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