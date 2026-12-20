# WorkCtl Architectural Debt & Known Boundaries

This document records verified architectural debt, structural trade-offs, and residual platform boundaries in WorkCtl (`1.0.0-rc.2`). No speculative rewrite is performed before stability and release qualification; each item below is tracked explicitly for future engineering milestones.

## 1. Large Coordinator & Surface Classes
- **`src/WorkCtlTerminal/MainWindow.Workspaces.cs`** (~2,640 LOC) and **`src/WorkCtlNext/Intelligence/SessionIntelligenceContext.cs`** (~2,480 LOC) remain larger than ideal for single-file maintainability.
- **Current Mitigation**: Domain logic for endpoint authorization (`DevelopmentServiceActionAuthority.cs`), process/socket state transitions (`DevelopmentServiceObservation.cs`), and presentation mapping (`DevelopmentServiceExperience.cs`) is isolated in `WorkCtlNext` (zero WPF references). Further decomposition is deferred to post-1.0 maintenance so stabilization diffs remain surgical and auditable.

## 2. Residual OS-Level TOCTOU Window on External Browser Launch
- **Boundary**: WorkCtl performs bounded fresh `(PID, CreationTimeUtcTicks, LocalAddress, LocalPort, AddressFamily, Transport)` ownership revalidation and cancellation/context checks immediately before invoking `ShellExecute` (`UseShellExecute = true`).
- **Known Limitation**: OS TCP socket table observation (`GetExtendedTcpTable`) and external browser TCP connection are distinct OS operations. Fresh revalidation narrows—but cannot mathematically eliminate—the OS-level TOCTOU race window between final observation and browser connection. This disclosure is preserved verbatim in `DevelopmentServiceActionAuthority.ResidualToctouDisclosure`.

## 3. Wildcard Listener Loopback Mapping (`0.0.0.0` / `[::]`)
- **Boundary**: WorkCtl never sends active HTTP probes to observed ports. Wildcard listeners (`0.0.0.0:<port>` or `[::]:<port>`) are eligible for loopback mapping (`127.0.0.1:<port>` / `[::1]:<port>`) only when the OS-wide listening TCP table confirms no other PID holds a shadowing specific-loopback or wildcard listener on the same port and address family.
- **Known Limitation**: If a non-TCP proxy, firewall rule, or post-observation socket rebind alters routing after observation, WorkCtl cannot detect it without active probing (which remains explicitly out of scope).

## 4. Platform & Packaging Scope
- **Windows-Only Desktop & ConPTY**: `WorkCtlTerminal` targets `net10.0-windows` (WPF + Win32 ConPTY + IP Helper API). Cross-platform desktop support is not a current goal.
- **Framework-Dependent Portable Distribution**: The current portable ZIP and Scoop package require the .NET 10 Windows Desktop Runtime (`net10.0-windows`) installed on the host.
- **Legacy Tool Coexistence**: The repository preserves legacy `workctl/` and `wsctl/` directories alongside `WorkCtlNext/`, and the Scoop package installs as `workctl-next` (exposing `wctl` and `workctl-terminal`) so legacy `workctl.cmd` shims remain untouched.

## 5. Deferred Capabilities (Out of Scope for R8.2A.2)
- Embedded browser / WebView2 rendering (intentionally excluded; system browser launch only).
- Phase 4C features (Loopback API Inspector, local LLM / Ollama orchestration, LoRA/QLoRA fine-tuning, Laya integration).
