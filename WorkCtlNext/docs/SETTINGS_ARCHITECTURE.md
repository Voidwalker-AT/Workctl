# WorkCtl Settings & Configuration Architecture

## Storage Location & Persistence Model

- **Authoritative per-user path**: `%LOCALAPPDATA%\WorkCtl\settings.json`
- **Previous valid backup**: `%LOCALAPPDATA%\WorkCtl\settings.json.bak` (maintained atomically via Windows `File.Replace`)
- **Corruption quarantine**: `%LOCALAPPDATA%\WorkCtl\settings.corrupt.<yyyyMMdd-HHmmss>.json` (malformed or invalid files are never silently overwritten)
- **Multi-instance concurrency**: Cross-process named mutex (`Local\WorkCtlSettings_<sha256>`) plus monotonic optimistic `revision` conflict detection
- **Schema versioning**: `schemaVersion: 1` with automatic `v0 -> v1` migration and `JsonExtensionData` unknown-field preservation
- **Strict isolation**: Never modifies global PowerShell profiles, Windows Terminal settings, WSCTL/ULVO/UTAVO registries, WinGet/Scoop configs, or global `PATH`

## Settings Coverage Matrix (Every Exposed Control Has a Real Runtime Consumer)

| Setting | Stored Property | Default | Validation | Runtime Consumer | Application Timing |
| --- | --- | --- | --- | --- | --- |
| Default Shell | `startup.defaultShell` | `PowerShell7` | Enum (`PowerShell7`, `WindowsPowerShell`, `Cmd`) | `MainWindow` launch & `terminal.new_tab` | New terminal tabs |
| Starting Directory | `startup.startingDirectoryMode` / `customStartingDirectory` | `WorkspaceRoot` | Enum + existing full path (no control chars) | `MainWindow.ResolveDefaultStartingDirectory()` | New terminal tabs |
| Close Running Tab Guard | `startup.confirmCloseRunningTab` | `true` | Bool | `MainWindow.CloseTab()` | Immediate |
| App Theme | `appearance.theme` | `Graphite` | Enum (`Graphite`, `HighContrast`) | `MainWindow.ApplyThemeAndAppearancePreview()` | Immediate (live preview, reverts on Cancel) |
| Category Accents | `appearance.categoryAccentsEnabled` | `true` | Bool | `MainWindow.ApplyThemeAndAppearancePreview()` | Immediate (live preview, reverts on Cancel) |
| Font Family / Size / Line Spacing | `appearance.fontFamily` / `fontSize` / `lineSpacingMultiplier` | `Cascadia Mono...`, `14`, `1.0` | Non-empty, `10..26`, `1.0..1.6` | `TerminalCanvasControl.ApplyAppearance()` | Immediate (live preview, reverts on Cancel) |
| Cursor Shape | `appearance.cursorShape` | `Underline` | Enum (`Underline`, `Block`, `Bar`) | `TerminalCanvasControl.OnRender()` | Immediate (live preview, reverts on Cancel) |
| Reduced Motion | `appearance.reducedMotion` | `false` | Bool | `WorkCtlSettings` / UI chrome | Immediate |
| Scrollback Capacity | `terminal.scrollbackCapacity` | `2000` | `200..20000` | `VtTerminalBuffer(120, 32, maxScrollbackLines)` | New terminal tabs |
| Copy on Select | `terminal.copyOnSelect` | `false` | Bool | `TerminalCanvasControl.OnMouseUp()` | Immediate |
| Multiline Paste Confirm | `terminal.confirmMultilinePaste` | `true` | Bool | `TerminalCanvasControl.PasteFromClipboard()` | Immediate |
| Keyboard Shortcuts | `shortcuts.<actionId>` | 16 bindings | Conflict + shell-owned chord protection | `ShortcutRegistry` → `MainWindow`, Palette, Tooltips | Immediate |
| Visible Modules | `modules.visibleCategories` | All 6 | Known categories | `MainWindow.ApplyModuleVisibilitySettings()` | Immediate |
| Task Manager Defaults | `modules.taskManagerDefaultSort` / `ResultLimit` | `mem`, `80` | Enum + `20..500` | `MainWindow.ApplyDrawerFilter()` | Next module open / Immediate |
| Files Explorer Defaults | `modules.filesShowHidden` / `filesDirectoriesFirst` | `false`, `true` | Bool | `MainWindow.LoadFilesDirectory()` | Next module open |
| Packages Defaults | `modules.packagesDefaultProviderFilter` / `CacheTtlSeconds` / `ResultLimit` | `All`, `45`, `200` | Enum, `5..600`, `20..1000` | `MainWindow.LoadPackages()` | Next open / Future refreshes |
| Assistant Mode | `assistant.mode` | `DeterministicOnly` | Enum (4 modes) | `MainWindow.ExecuteAssistantQueryAsync()` | Future requests |
| Local AI Endpoint & Budget | `assistant.localEndpointUrl` / `modelName` / `requestTimeoutSeconds` / `contextBudgetChars` | Loopback `127.0.0.1:8080`, `18s`, `2000` | Loopback-only `http://`, bounded ranges | `WorkCtlSettingsValidator` & `MainWindow` | Future requests |
| Opt-In Learning | `learning.enabled` | `false` | Bool | `LocalLearningStore.Enabled` → `ToggleGuideOverlay()` | Immediate |
| Reduced Background Activity | `performance.reducedBackgroundActivity` | `false` | Bool | `MainWindow._renderTimer.Interval` (16ms vs 33ms) | Immediate |
| Agent Defaults | `agent.defaultOutputMode` / `defaultResultLimit` | `Compact`, `25` | Enum, `5..500` | Agent Interface settings & CLI defaults | Future CLI calls |

## Non-Configurable Security Invariants

The Settings schema intentionally omits toggles for:
- Protected-process checks & PID+CreationTime identity verification
- `ProtectedPathPolicy` filesystem protection
- Shell prompt-readiness & OSC 133 fail-closed insertion guards
- Assistant automatic-execution prohibition & stale-context revalidation
- Loopback-only local AI endpoint enforcement
- Read-only structured Agent CLI authorization
