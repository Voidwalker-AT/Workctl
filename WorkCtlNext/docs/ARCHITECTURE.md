# WorkCtl Architecture (Modular Monolith — R8.2A.2 Phase 4B)

## 1. Architectural Style
WorkCtl is a **modular monolith** built on .NET 10 (`net10.0` / `net10.0-windows`). It avoids premature microservice, multi-process, or unnecessary assembly proliferation while enforcing strict compile-time project boundaries and lightweight automated architecture regression tests (`AR01`–`AR12`) plus module failure isolation tests (`FI01`–`FI12`).

```text
+-------------------------------------------------------------------+
|  WorkCtlTerminal (net10.0-windows, UseWPF=true)                   |
|  WPF Shell, Layout Host, Surfaces (Services, Preview, Verify),    |
|  Settings UI, MainWindow coordination (presentation only)         |
+---------------------------+---------------------------------------+
                            | ProjectReference (one-way)
                            v
+-------------------------------------------------------------------+
|  WorkCtlNext (net10.0, zero WPF / UI dependencies)                |
|  Core | TerminalEngine | Workspaces | Providers |                 |
|  Intelligence | Assistant | Ipc | ShellIntegration |              |
|  Observability | Workspace | Cli | Terminal                       |
+---------------------------+---------------------------------------+
                            | ProjectReference (one-way)
                            v
+-------------------------------------------------------------------+
|  WorkCtl.Predictor (net10.0, zero WPF / zero WorkCtlNext ref)     |
|  Native PowerShell 7.x ICommandPredictor + warm IPC client        |
+-------------------------------------------------------------------+
```

## 2. Project & Dependency Rules
- **Zero project-reference cycles (`AR10`)**: `WorkCtlTerminal -> WorkCtlNext -> WorkCtl.Predictor`.
- **UI isolation (`AR01`)**: `WorkCtlNext` and `WorkCtl.Predictor` MUST NEVER reference `WorkCtlTerminal`, `PresentationFramework`, `PresentationCore`, `WindowsBase`, or `WebView2`.
- **Terminal engine purity (`AR02`)**: `WorkCtlNext.TerminalEngine` MUST NEVER depend on `WorkCtlNext.Assistant` or model inference backends.
- **Deterministic baseline (`AR03`, `AR12`)**: Startup, terminal emulation, workspace management, structured completion, and development service observation MUST remain fully functional when local LLMs, Ollama, Laya, or external providers are disabled or unavailable.
- **Service observation purity (`AR04`)**: `DevelopmentServiceObservation` and `DevelopmentServiceExperience` MUST NOT depend on `WorkCtlNext.Assistant`, WPF presentation panes, `HttpClient`, or `WebView2`. Shared secret/control-character redaction lives in `WorkCtlNext.Core.SensitiveTextRedactor`.
- **Single source of ownership (`AR05`, `AR09`)**: `VisualPreviewService` and `VisualPreviewPaneControl` consume verified `ObservedDevelopmentService` / `SessionDevelopmentServiceSnapshot` records and MUST NOT perform independent Win32 process/TCP enumeration or embed `WebView2`. Ownership revalidation (`DevelopmentServiceOwnershipRevalidator`) requires matching `(PID, CreationTimeUtcTicks)` and revokes ownership upon session closure.
- **Action authorization (`AR06`)**: No reasoning, assistant, or preview output may bypass `ServiceBrowserLaunchPolicy` (explicit user gesture + verified ownership + strict loopback `http`/`https`) or `VerifiedActionAuthorizer` / `UtavoRerunCoordinator`.
- **UI non-blocking discipline (`AR07`)**: UI-facing service presentation (`DevelopmentServicesPaneControl`) MUST NOT invoke synchronous repository discovery or filesystem scanning on the UI thread.
- **Provider trust & authority (`AR08`, `AR11`)**: External provider probing (`wsctl`, `ulvo`, `utavo`, `git`) stays centralized in `WorkCtlNext.Providers` and `WorkCtlNext.Intelligence` behind executable provenance verification (`CommandKnowledgeProvenance`).

## 3. Authority & State Ownership Matrix
| Domain | Authoritative Owner | Non-Authoritative Consumers |
|---|---|---|
| Terminal PTY & VT buffer | `WorkCtlNext.TerminalEngine` (`ConPtyTerminalSession`, `VtTerminalBuffer`) | `MainWindow`, `Surfaces` |
| Workspace layout & tabs | `WorkCtlNext.Workspaces` (`DynamicWorkspaceEngine`) | `MainWindow.Workspaces`, `LayoutHost` |
| Project & component discovery | `WorkCtlNext.Intelligence` (`FullStackComponentDiscovery`, `ProjectManifestDiscovery`) | `WorkCtlTerminal` surfaces, `Assistant` |
| Development service & endpoint ownership | `WorkCtlNext.Intelligence` (`DevelopmentServiceObservationService`, `DevelopmentServiceOwnershipRevalidator`) | `DevelopmentServicesPaneControl`, `VisualPreviewPaneControl`, `SharedIntelligenceService` |
| Preview classification & safety | `WorkCtlNext.Workspaces` (`VisualPreviewService`) + `WorkCtlNext.Intelligence` (`ContextualServicePreviewBuilder`, `ServiceBrowserLaunchPolicy`) | `VisualPreviewPaneControl` |
| Secret & untrusted text redaction | `WorkCtlNext.Core` (`SensitiveTextRedactor`) | `AssistantPromptSanitizer`, `DevelopmentServiceExperience` |
| Verification orchestration | External `utavo.exe` via `WorkCtlNext.Providers.UtavoProvider` + `UtavoRerunCoordinator` | `VerificationPaneControl` |
| Runtime & environment state | External `ulvo.exe` via `WorkCtlNext.Providers.UlvoProvider` | `WorkstationContextBuilder`, `GuideCatalog` |

## 4. Hybrid Intelligence Boundary (Design Preparation)
WorkCtl's intelligence architecture is layered and non-blocking:
1. **Deterministic Intelligence** (always-on): Shell/VT state, process/endpoint ownership, manifest discovery, structured completion, guide catalog, and policy gates.
2. **Dynamic Workstation Intelligence** (always-on, local): Session context, provider capability overlay, command outcome classification, and service-aware context facts.
3. **Future Adaptive / ML / Specialized Reasoning Layers** (Laya, conventional ML, local/specialized models): Strictly advisory consumers of structured context packets; NEVER permitted to bypass verified action authorization, ownership checks, or deterministic safety policies.

## 5. Companion Documents
- `docs/MODULES.md` — Module registry, responsibilities, contracts, and Architecture Decision Records (ADRs).
- `AGENTS.md` — Permanent engineering governance rules for human and AI contributors.
