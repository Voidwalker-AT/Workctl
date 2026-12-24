# WorkCtl SC.1 Implemented Native System Observability Capabilities

- **Classification**: `EXPERIMENTAL_FEATURE_BRANCH` (Strictly Read-Only, Non-Elevated)
- **Prerequisite Fix Included**: Section 2C (`ValidateCorrectionContext` now requires independently obtained current `expectedSubmissionId` and identity dimensions for actionable `InsertCommand` insertions; `MainWindow.xaml.cs` supplies live session submission identity).

## Implemented Commands (12 Read-Only Capabilities)

| Command | Capability ID | Provider | Key Semantics |
|---|---|---|---|
| `workctl sys summary --json` | `sys.summary` | `WindowsMachineProvider` | OS edition/build, CPU physical/logical topology, distinct physical vs committed RAM, uptime, storage & security summary |
| `workctl sys health --json` | `sys.health` | `WindowsMachineProvider` | Memory load, highest volume used %, process count, unready volumes, degraded probe signals |
| `workctl sys hardware --json` | `sys.hardware` | `WindowsMachineProvider` | Cached static OS/CPU/RAM/display adapters (zero serial numbers or product keys) |
| `workctl sys security --json` | `sys.security` | `WindowsMachineProvider` | Read-only UAC, VBS/HVCI registry configuration, current elevation token state |
| `workctl proc list --json` | `proc.list` | `WindowsTelemetryProvider` | Safe process list omitting command lines and environment variables |
| `workctl proc inspect <pid> --json` | `proc.inspect` | `WindowsTelemetryProvider` | Single PID identity, parent/child counts, memory, protection flags (no command line) |
| `workctl proc tree --json` | `proc.tree` | `WindowsTelemetryProvider` | Causal process tree accounting for parent exit and PID reuse |
| `workctl proc top --json` | `proc.top` | `WindowsTelemetryProvider` | One-shot bounded interval CPU delta (`100..2000 ms`, default `250 ms`), normalized as `percent_of_total_machine_cpu` |
| `workctl port list --json` | `port.list` | `WindowsTelemetryProvider` | Native `iphlpapi.dll` IPv4/IPv6 TCP & UDP endpoints with owning PID and binding scope (`Loopback`, `Wildcard`, `SpecificInterface`) |
| `workctl port who <port> --json` | `port.who` | `WindowsTelemetryProvider` | Returns ALL matching IPv4/IPv6 TCP & UDP endpoints (`BOUND` for UDP, never `LISTEN`) |
| `workctl disk list --json` | `disk.list` | `WindowsTelemetryProvider` | Volume list with drive type, filesystem, readiness, and capacities |
| `workctl disk usage [path] --json` | `disk.usage` | `WindowsTelemetryProvider` | Volume-scoped usage (`accountingScope: "volume_usage"`), guarding UNC/network paths and missing paths |

## Planned But Unimplemented Commands
- **SC.2** (`gpu`, `thermal`, `power`, `svc`, `net`), **SC.3** (`proc stop/kill`, `port free`), **SC.4** (`svc start/stop/restart` broker), **SC.5** (`sudo`, `power plan set`), **SC.6** (optional OEM adapters), **SC.7**?**SC.9** are NOT implemented and are NOT suggested by completion.

## Operator Acceptance Checklist (`PENDING_OPERATOR` for Attended Desktop)
1. Run `workctl sys summary --json`, `workctl port list --protocol tcp --state LISTEN --json`, `workctl proc top --json`, and `workctl disk usage . --json` in a standard-user PowerShell 7 session.
2. Verify zero UAC prompts and valid JSON without ANSI escape codes.
3. Verify visual ghost-text rendering and interactive correction insertion inside attended WPF `WorkCtlTerminal`.
