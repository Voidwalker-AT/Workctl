# WorkCtl SC.0 System Control Command Contracts

- **Provenance**: `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED`
- **Design Invariant**: Every system-control command exposes deterministic `--json` output, explicit safety classification (`ReadOnly`, `UserMutation`, `PrivilegedMutation`), and integrates with `CapabilityDispatcher` and `LiveIpcCliRouter` without breaking existing TUI or Agent CLI read-only invariants.

## 1. Command Namespace Matrix

| Namespace | Subcommands | Target Phase | Safety Tier | Default Privilege |
|---|---|---|---|---|
| `sys` | `summary`, `health`, `hardware`, `sensors`, `security` | SC.1 / SC.2 | `ReadOnly` | Standard User |
| `proc` | `list`, `inspect <pid>`, `tree`, `top` | SC.1 | `ReadOnly` | Standard User |
| `proc` | `stop <pid>`, `kill <pid>` | SC.3 | `UserMutation` | Standard User (own procs) / Elevated |
| `port` | `list`, `who <port>` | SC.1 | `ReadOnly` | Standard User |
| `port` | `free <port>` | SC.3 | `UserMutation` | Standard User (explicit PID confirm) |
| `disk` | `list`, `usage [path]`, `io`, `health` | SC.1 / SC.2 | `ReadOnly` | Standard User (SMART optional) |
| `net` | `interfaces`, `connections`, `dns`, `ping`, `trace` | SC.2 | `ReadOnly` | Standard User |
| `svc` | `list`, `inspect <name>` | SC.2 | `ReadOnly` | Standard User |
| `svc` | `start`, `stop`, `restart` | SC.4 | `PrivilegedMutation` | Elevated Broker (UAC) |
| `gpu` | `status`, `procs`, `deep` | SC.2 | `ReadOnly` | Standard User (WDDM default; `deep` opt-in NVML) |
| `power` | `status`, `plans`, `battery` | SC.2 | `ReadOnly` | Standard User |
| `power` | `plan set <guid|name>` | SC.5 | `PrivilegedMutation` | Elevated / `powercfg` with rollback |
| `thermal` | `status` | SC.2 | `ReadOnly` | Standard User (`ThermalZoneInformation`) |
| `thermal` | `oem-status` | SC.6 | `PrivilegedMutation` | External Opt-In Adapter Only |
| `sudo` | `status`, `audit` | SC.5 | `ReadOnly` | Standard User |
| `sudo` | `run -- <cmd>` | SC.5 | `PrivilegedMutation` | Delegates to Windows Sudo / UAC |

## 2. Standard Output & Error Envelope
All SC commands emit the existing WorkCtl structured JSON envelope:
- `schema_version`: `"1.0"`
- `capability`: e.g., `"sys.summary"`, `"proc.list"`, `"gpu.status"`
- `provenance`: `"LIVE_PROVIDER"` | `"CACHED_PROVIDER"` | `"UNAVAILABLE"`
- `privilege_level`: `"standard_user"` | `"elevated_broker"`
- `degraded_reasons`: array of explicit non-fatal degradation strings (e.g., `["NVML_D3COLD_UNAVAILABLE"]`)
- `data`: deterministic payload

## 3. Mutation & Dry-Run Contract
- `AgentCli` remains **strictly read-only** (`POLICY_BLOCKED` on all `UserMutation` and `PrivilegedMutation` commands).
- All mutating commands require `--confirm` (or interactive TUI confirmation prompt) and support `--dry-run` returning the exact target PID/service/plan and rollback path before execution.
