# WorkCtl Module Registry & Architecture Decision Records

## 1. Module Inventory

### `WorkCtl.Predictor` (`src/WorkCtl.Predictor/`)
- **Responsibility**: Native PowerShell 7.x `ICommandPredictor` implementation (`WorkCtlNativePredictor`) and bounded warm IPC client for inline shell completions.
- **Dependencies**: None (zero project references; `System.Management.Automation` supplied by host `pwsh.exe`).
- **Failure Isolation**: Must degrade silently (return empty predictions within bounded timeout) when WorkCtl IPC pipe or token is unavailable.

### `WorkCtlNext.Core` (`src/WorkCtlNext/Core/`)
- **Responsibility**: Shared foundational primitives, path normalization, protected path policy, Win32 process/filesystem/system interop, settings schemas, and shared secret/control-character redaction (`SensitiveTextRedactor`).
- **Dependencies**: Lowest layer inside `WorkCtlNext`; MUST NOT depend on `WorkCtlTerminal` or `WorkCtlNext.Assistant`.

### `WorkCtlNext.TerminalEngine` (`src/WorkCtlNext/TerminalEngine/`)
- **Responsibility**: ConPTY lifecycle (`ConPtyTerminalSession`), VT100/OSC133 parsing and screen buffer (`VtTerminalBuffer`), input encoding, and foreground process inspection.
- **Dependencies**: `WorkCtlNext.Core`, `WorkCtlNext.Observability`. Never depends on `WorkCtlNext.Assistant` or LLM backends (`AR02`).

### `WorkCtlNext.Workspaces` (`src/WorkCtlNext/Workspaces/`)
- **Responsibility**: Dynamic split-tree layout engine (`DynamicWorkspaceEngine`), preset workspaces (including Full-Stack), tab/pane lifecycle, and safe static/service preview classification (`VisualPreviewService`).
- **Dependencies**: `WorkCtlNext.Core`, `WorkCtlNext.Observability`. Consumes verified service observations rather than enumerating OS processes/sockets (`AR05`).

### `WorkCtlNext.Providers` (`src/WorkCtlNext/Providers/`)
- **Responsibility**: Read-only and policy-gated adapters for external workstation authorities (`WsctlProvider`, `UlvoProvider`, `UtavoProvider`, `GitProvider`, `WindowsMachineProvider`, `WindowsTelemetryProvider`).
- **Dependencies**: `WorkCtlNext.Core`, `WorkCtlNext.Observability`. Centralizes external executable resolution and trust checks (`AR11`).

### `WorkCtlNext.Intelligence` (`src/WorkCtlNext/Intelligence/`)
- **Responsibility**: Deterministic completion (`StructuredCompletionService`), full-stack component & manifest discovery (`FullStackComponentDiscovery`, `DeclaredDevEndpointScanner`), live development service observation & ownership (`DevelopmentServiceObservationService`, `DevelopmentServiceExperience`, `DevelopmentServiceOwnershipRevalidator`), browser launch policy (`ServiceBrowserLaunchPolicy`), contextual guide catalog (`GuideCatalog`), provider knowledge discovery, and shared context synthesis (`SharedIntelligenceService`).
- **Dependencies**: `WorkCtlNext.Core`, `WorkCtlNext.Providers`, `WorkCtlNext.Observability`. `DevelopmentServiceObservation` and `DevelopmentServiceExperience` MUST NOT depend on `WorkCtlNext.Assistant` (`AR04`).

### `WorkCtlNext.Assistant` (`src/WorkCtlNext/Assistant/`)
- **Responsibility**: Grounded assistant orchestration (`WorkCtlAssistant`), context packet building (`AssistantContextPacketBuilder`), prompt sanitization (delegating to `WorkCtlNext.Core.SensitiveTextRedactor`), local LLM routing/validation, and verified action proposals.
- **Dependencies**: `WorkCtlNext.Core`, `WorkCtlNext.Intelligence`, `WorkCtlNext.Providers`. Advisory only; cannot bypass authorization gates (`AR06`).

### `WorkCtlNext.Ipc` (`src/WorkCtlNext/Ipc/`)
- **Responsibility**: Local-only Windows Named Pipe server/client (`WorkCtlIpcServer`, `WorkCtlIpcClient`) with `CurrentUserOnly` ACL enforcement and bounded request/response framing.

### `WorkCtlTerminal` (`src/WorkCtlTerminal/`)
- **Responsibility**: WPF desktop host (`MainWindow.*`), layout host, and specialized presentation surfaces (`DevelopmentServicesPaneControl`, `VisualPreviewPaneControl`, `VerificationPaneControl`, `Settings`).
- **Rule**: Thin presentation and coordination layer. Domain logic, ownership revalidation, discovery, and policy evaluation belong in `WorkCtlNext`.

---

## 2. Architecture Decision Records (ADRs)

### ADR-001: Modular Monolith over Microservices / Extra Projects
- **Status**: Accepted (R8.2A.2 Phase 4B)
- **Context**: WorkCtl integrates terminal emulation, workspaces, discovery, service observation, preview, verification, and local intelligence in a low-latency desktop workstation.
- **Decision**: Retain the 3-project structure (`WorkCtl.Predictor`, `WorkCtlNext`, `WorkCtlTerminal`) and enforce internal module boundaries via namespaces, explicit contracts, and automated `AR01`–`AR12` tests instead of splitting into speculative projects or network services.
- **Consequences**: Minimal IPC overhead, fast builds, and verifiable compile/source boundaries.

### ADR-002: Shared `SensitiveTextRedactor` in `WorkCtlNext.Core`
- **Status**: Accepted (R8.2A.2 Phase 4B)
- **Context**: `DevelopmentServiceExperience` previously imported `WorkCtlNext.Assistant` solely to call `AssistantPromptSanitizer.RedactAndSanitizeUntrustedText`, creating an upward dependency cycle from `Intelligence` to `Assistant`.
- **Decision**: Extract `SensitiveTextRedactor` into `WorkCtlNext.Core` as the single source of truth; both `DevelopmentServiceExperience` and `AssistantPromptSanitizer` delegate to it.
- **Consequences**: Removes the `Intelligence -> Assistant` edge for service experience (`AR04`) while preserving exact redaction equivalence (`FI11`).

### ADR-003: Extract `DevelopmentServiceOwnershipRevalidator` from `MainWindow.Workspaces`
- **Status**: Accepted (R8.2A.2 Phase 4B)
- **Context**: `MainWindow.Workspaces.cs` performed inline PID/creation-tick ownership revalidation prior to browser launch, duplicating domain policy inside WPF code-behind.
- **Decision**: Move ownership revalidation into `DevelopmentServiceOwnershipRevalidator.IsStillOwned(...)` in `WorkCtlNext.Intelligence` and delegate from `MainWindow.Workspaces.cs`.
- **Consequences**: Domain ownership rules are independently unit-testable (`AR09`) without instantiating WPF windows.

### ADR-004: Zero-WebView2 / Zero-HTTP-Probe Preview Boundary in Phase 4B
- **Status**: Accepted (R8.2A.2 Phase 4B)
- **Context**: Previewing local development services must not introduce browser-engine memory bloat or unsolicited HTTP probes from WorkCtl.
- **Decision**: `VisualPreviewPaneControl` renders safe metadata/static previews and hands off verified loopback URLs to the user's system browser only upon explicit user gesture and passing `ServiceBrowserLaunchPolicy` + `DevelopmentServiceOwnershipRevalidator`.
- **Consequences**: Low memory footprint, strict security boundary (`AR05`, `AR06`).
