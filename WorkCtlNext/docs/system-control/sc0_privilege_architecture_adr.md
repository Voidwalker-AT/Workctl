# ADR-SC-01: Privilege Boundary & Elevation Broker Architecture

- **Status**: Accepted (Design Only ? `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED`, `PRIVILEGED_OPERATION_NOT_TESTED`)
- **Context**: WorkCtl must provide practical Windows system control without turning the terminal or workstation UI into an always-elevated process or introducing an insecure persistent admin service.

## Decision
1. **Standard-User Default**: WorkCtl UI, TUI, `AgentCli`, `WorkCtlIpcServer`, and all SC.1?SC.2 telemetry providers run strictly non-elevated.
2. **Short-Lived Elevated Broker (SC.4+)**: Privileged mutations (`svc start/stop/restart`, `power plan set`, opt-in OEM actions) execute via a separate, short-lived, single-action UAC-elevated broker (`WorkCtl.ElevationBroker`) accepting only an allowlisted structured verb and signed request payload ? never arbitrary command strings.
3. **Windows Sudo Posture (SC.5)**: WorkCtl inspects `sudo.exe` availability and mode (`forceNewWindow` / `disableInput` / `normal`). WorkCtl **never enables Windows Sudo automatically** and **never bypasses UAC**. When Sudo is disabled (as observed on the reference Windows 11 Build 26300 host), WorkCtl reports `SUDO_DISABLED` and offers explicit operator guidance or UAC fallback.
4. **No Persistent Admin Daemon**: WorkCtl will not install a persistent `LocalSystem` background service for routine terminal control.
5. **Auditability**: Every `UserMutation` and `PrivilegedMutation` writes a local structured audit record (timestamp, verb, target, dry-run/confirm status, exit code) before and after execution.
