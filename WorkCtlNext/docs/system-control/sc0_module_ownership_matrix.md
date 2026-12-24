# WorkCtl SC.0 Module Ownership Matrix

- **Provenance**: `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED`

| Module / Project | Responsibility | Allowed Dependencies | Forbidden Responsibilities |
|---|---|---|---|
| `WorkCtlNext/Providers/SystemControl/` | Read-only native Windows providers (`.NET`, Win32 P/Invoke, WDDM PerfCounters, read-only CIM) | BCL, Win32 P/Invoke, `System.Diagnostics` | No elevation, no UAC prompts, no OEM hardware writes, no kernel drivers |
| `WorkCtlNext/Core/CapabilityDispatcher.cs` | Deterministic routing, timeout enforcement, degradation envelope wrapping | Providers, Policy Engine | No direct UI rendering or raw shell spawning |
| `WorkCtlNext/Cli/AgentCli.cs` | Automation-safe read-only CLI surface | `CapabilityDispatcher` | Strictly forbidden from executing `UserMutation` or `PrivilegedMutation` |
| `WorkCtlNext/Terminal/TuiApp.Commands.cs` | Interactive user commands & confirmation UX | `CapabilityDispatcher`, `IpcClient` | No silent elevation or unconfirmed destructive mutations |
| `WorkCtlNext/Intelligence/` | Contextual failure-to-diagnostic correlation (SC.7) | Read-only `SystemControl` snapshots | Never auto-executes system mutations or elevated commands |
| `WorkCtl.ElevationBroker` (Planned SC.4) | Short-lived, single-action UAC elevated helper with signed contract & audit trail | Explicit allowlisted verbs only | Never runs as a persistent admin daemon; no arbitrary shell pass-through |
| External OEM Adapters (Planned SC.6) | Opt-in external CLI wrappers (e.g., user-installed OmenMon) | Subprocess invocation with timeout & conflict checks | Never bundled/linked (GPL-3.0 isolation); EC register writes forbidden |
