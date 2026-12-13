# WorkCtl Dynamic Workspaces, Local Observability & AI Learning Foundation

## 1. Local Observability & Telemetry Architecture

WorkCtl provides a lightweight, **strictly local-only** observability and diagnostics subsystem (`src/WorkCtlNext/Observability/`) designed to support troubleshooting, performance verification, and execution receipts without degrading terminal responsiveness or leaking sensitive data.

### Core Components
- **`ObservabilityModels.cs`**: Defines the versioned structured event schema (`WorkCtlDiagnosticEvent`, `SchemaVersion = 1`), `TelemetryCategory`, `DiagnosticSeverity`, `ExecutionReceipt` / `ExecutionReceiptState`, and `TelemetryPrivacyPolicy`.
- **`WorkCtlTelemetryLogger.cs`**: Asynchronous, non-blocking JSON Lines (`.jsonl`) logger backed by a bounded `System.Threading.Channels.Channel<WorkCtlDiagnosticEvent>`.
  - **Storage location**: `%LOCALAPPDATA%\WorkCtl\logs\workctl-YYYYMMDD.jsonl` (strictly outside the Git repository).
  - **Terminal hot-path protection**: `Emit()` never blocks on disk I/O. If the bounded channel saturates, events are dropped cleanly and tracked via `DroppedCount`.
  - **Rotation, retention & storage budget**: Enforces per-file size rotation (`MaxFileBytes`), retained file count (`MaxRetainedFiles`), and total directory storage cap (`MaxTotalStorageBytes`), plus `ExportSanitizedDiagnostics()` and `ClearRetainedLogs()`.
- **Settings & Non-Configurable Privacy Invariant**:
  - `ObservabilitySettings.ExternalTelemetryEnabled` defaults to `false` and is **rejected by `WorkCtlSettingsValidator`** if set to `true`. WorkCtl never uploads telemetry externally.
  - Sensitive metadata keys (`password`, `token`, `secret`, `api_key`, `authorization`, `cookie`, `raw_keystroke`, `clipboard`, `env_value`, etc.) are stripped unconditionally, and secret-shaped string values (e.g., Bearer tokens, `sk-...`, `ghp_...`, `AKIA...`) are redacted before serialization.
  - Keystroke logging, raw shell scrollback scraping, and unredacted secret capture are explicitly prohibited.

### Execution Receipts
Every command insertion, module action, or tool call can emit a correlated `ExecutionReceipt` linked by `CorrelationId`, recording explicit states (`Requested`, `Running`, `Completed`, `Failed`, `Cancelled`, `TimedOut`, `Unknown`) without falsely claiming terminal execution when only insertion occurred.

---

## 2. Dynamic Workspace Engine & Visual Preview

WorkCtl extends its single-terminal foundation with a composable, bounded dynamic workspace layout engine (`src/WorkCtlNext/Workspaces/`) while preserving native ConPTY shell reliability.

### Layout Model (`DynamicWorkspaceModels.cs` & `DynamicWorkspaceEngine.cs`)
- **Top-level workspace tabs** each own a binary split tree (`WorkspaceLayoutNode`) whose leaves are single-level **`PaneTabGroup`** containers (preventing arbitrary nested tab chaos).
- **Strict Resource Bounds (`WorkspaceLayoutLimits`)**:
  - `MaxSplitDepth = 4`
  - `MaxPanesPerWorkspace = 12`
  - `MaxTabsPerGroup = 8`
- **Core Operations**:
  - `CreateWorkspaceTab`, `SplitActiveGroup` (Horizontal/Vertical), `AddInternalTab`, `SwitchInternalTab`, `FocusRelativeGroup`, `ResizeSplit`, `ToggleMaximizeActivePane`, `ClosePane` (preserves unrelated live sessions), and `UpdateAdaptiveMode` (`Wide` / `Compact`, preserving live sessions without tearing down ConPTY).
- **Optional 4-Role Coding Workspace Preset (`CreateCodingWorkspacePreset`)**:
  - Termux-inspired 4-region layout: **Top-Left** (Files), **Top-Right** (Terminal + Output), **Bottom-Left** (Assistant + Guide), **Bottom-Right** (Verification + Visual Preview).
  - **Lazy by design**: Creating the preset does not auto-spawn extra shells, AI models, or build commands until explicitly activated by the user.
- **Layout Persistence & Corruption Recovery**:
  - `ExportMetadata()` persists layout structure and working directories only (never replaying commands or falsely claiming live shell state restoration).
  - `RestoreFromPersistedMetadata()` sanitizes malformed/oversized trees cleanly and falls back safely.

### Visual Preview (`VisualPreviewService.cs`)
- Bounded, read-only preview loader for raster images (`PNG`, `JPEG`, `BMP`, `GIF`) and safe text formats (`TXT`, `MD`, `JSON`, `CSV`).
- **Active content explicitly blocked**: `HTML`, `HTM`, `SVG`, `SVGZ`, `XHTML`, `JS`, `MJS`, `PS1`, `BAT`, `CMD`, `EXE`, `DLL` are rejected (`PreviewKind.BlockedActiveContent`) to prevent embedded script execution or remote resource loading.
- **Resource & Stale-Request Protection**: Enforces `MaxImageBytes = 5 MB`, `MaxTextBytes = 512 KB`, `MaxImageDimensionPx = 8192`, `CancellationToken`, and monotonic sequence rejection of stale preview loads.

### Neovim Compatibility Status & Prerequisite Assessment
- Environment verification on this workstation (`where nvim`, `where vim`) returned **`NVIM_NOT_FOUND`** and **`VIM_NOT_FOUND`**.
- Read-only package inspection (`scoop info neovim`) verified the best portable, user-scoped installation route:
  - **Package / Provider**: `neovim` via **Scoop (`main` bucket)**
  - **Exact Version**: `0.13.0` (Apache-2.0 / Vim license)
  - **Expected Location**: `C:\Users\hp\scoop\apps\neovim\current\bin\nvim.exe` (shimmed via Scoop user shims; does **not** modify global system PATH or existing editor configs)
  - **Dependencies / Suggestions**: `extras/vcredist2022` (if not already present)
  - **Proposed Command (awaiting Anmol's approval)**: `scoop install neovim`
- Per policy, WorkCtl does **not** auto-install Neovim, install a plugin distribution, or claim Neovim compatibility before actual testing. Interactive ConPTY Neovim verification remains **`BLOCKED` (Neovim not installed)**.

### Known Limitations & Caveats
- **Regex-based redaction is defense-in-depth, not an absolute guarantee**: WorkCtl relies primarily on structured allowlisted metadata fields and unconditional key exclusion (`[EXCLUDED_SENSITIVE]`). Regex value redaction (`[REDACTED_SECRET]`) catches common secret formats (Bearer, JWT, AWS, GitHub PAT, OpenAI/Google keys, credential URLs, PEM blocks, password assignments) *before* truncation, but arbitrary novel secret formats embedded in free text can never be 100% guaranteed caught by regex alone.
- **Windows `Alt+Shift` IME shortcut caveat**: On multi-keyboard-layout Windows systems, tapping and releasing `Alt+Shift` alone triggers the OS input-language switcher. Workspace `Alt+Shift+<Key>` chords should be verified during live Desktop Acceptance.
- **Desktop Acceptance**: Remains **`BLOCKED`** pending an interactive Windows GUI operator session.

---

## 3. Evidence-Backed AI Learning & Phase 21 Training Readiness Assessment

### Strict Separation of Stores
1. **Behavioral Heuristic Store (`LocalLearningStore`)**: Opt-in frequency/recency ranking for Guide suggestions only (`Learning.Enabled = false` by default). Never used for model weight training.
2. **Reviewed Training Data Store (`TrainingDataStore`)**: Opt-in (`Observability.TrainingDataCaptureEnabled = false` by default) supervised example store at `%LOCALAPPDATA%\WorkCtl\training\reviewed_examples.json`.
   - Every candidate starts in `TrainingExampleStatus.PendingReview` — never auto-approved.
   - Deduplicates identical intent+response pairs, supports explicit `Approve`, `Reject`, `Correct` (which resets status to `PendingReview`), `Delete`, and `ClearAll`.
   - Blocks approval and export of any example containing detected secret patterns (`TelemetryPrivacyPolicy.ContainsSecret`).
   - `ExportReviewedDataset()` exports **only `Approved`** non-sensitive examples in JSONL format and never imports raw PowerShell history or unreviewed model outputs.

### Phase 21 AI Training Readiness Assessment
- **Current Status**: **NOT READY — DO NOT train or fine-tune a local model (LoRA/QLoRA).** (`Approved = 0`, `ReadyForTraining = false`.)
- **Explicit Entry Criteria Before Any Future QLoRA Experiment**:
  1. Accumulate at least **200+ human-reviewed, explicitly `Approved` examples** exported via `TrainingDataStore.ExportReviewedDataset()` across recurring real dogfooding failure modes.
  2. Document measurable failure cases where deterministic routing + Workspace Knowledge RAG plateau on the frozen offline evaluation suite (`docs/eval/test_eval_scorer.py`, currently `25/25`).
  3. Maintain a held-out evaluation split to prove any candidate adapter improves accuracy without regressing command safety or refusal calibration.
