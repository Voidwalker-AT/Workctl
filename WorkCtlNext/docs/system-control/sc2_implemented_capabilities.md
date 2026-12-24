# WorkCtl R8.3 SC.2 ? Native GPU, Thermal, Power, Service & Network Observability

## Scope & Privilege Boundary
- **Phase:** `SC.2` (`feat/workctl-r83-sc-2-hardware-system-observability`), building on published `SC.1.1` (`9d12e8ccc428410d88429a7773e4bb5544f6deba`).
- **Execution Mode:** Strictly read-only, non-elevated (`standard_user`). Zero privileged writes, zero service/power/fan/GPU mutations, zero driver installs, zero OmenMon execution.

## Implemented Capabilities (11 Read-Only Commands)
| Capability | CLI Command | Primary Native Provider | Availability / Degradation Contract |
|---|---|---|---|
| `gpu.status` | `workctl gpu status` | DXGI (`CreateDXGIFactory1` / `IDXGIAdapter1` / `IDXGIAdapter3`) + native PDH (`GPU Adapter Memory`) | Explicit `GlobalGpuAvailabilityStatus = "UNKNOWN"`, separates `CallingProcessDxgiBudget` from WDDM adapter usage |
| `gpu.procs` | `workctl gpu procs` | Native PDH (`GPU Process Memory`) joined with Toolhelp32/Win32 process inventory | Per-PID/LUID dedicated & shared bytes, bounded `--limit` |
| `gpu.deep` | `workctl gpu deep` | Bounded `nvidia-smi.exe` (`ArgumentList`, 5s timeout, `SemaphoreSlim(1,1)`) | Returns `UNAVAILABLE` with exact exit code & diagnostic when NVML fails; never infers dGPU powered-off state from NVML error |
| `thermal.status` | `workctl thermal status` | Native PDH (`Thermal Zone Information`) | Reports ACPI thermal zones in ?C; CPU/GPU package sensors and fan RPM/control honestly `UNAVAILABLE` / `DEFERRED_TO_SC6` |
| `power.status` | `workctl power status` | `GetSystemPowerStatus` + `PowerGetActiveScheme` + `PowerReadFriendlyName` | Live AC/DC state, active power scheme GUID/name, battery percent |
| `power.plans` | `workctl power plans` | `PowerEnumerate` + `PowerReadFriendlyName` + `PowerGetActiveScheme` | Read-only power plan inventory with active marker |
| `power.battery` | `workctl power battery` | `GetSystemPowerStatus` + `CallNtPowerInformation(SystemBatteryState)` | Honest `PARTIAL` when design/full-charge mWh fields are unavailable from firmware |
| `svc.list` | `workctl svc list` | Read-only SCM (`OpenSCManagerW(SC_MANAGER_ENUMERATE_SERVICE)` + `EnumServicesStatusExW`) | Supports `--state`, `--name`, `--limit` |
| `svc.inspect` | `workctl svc inspect <name>` | Read-only SCM (`OpenServiceW(SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG)` + `QueryServiceConfigW`) | Detailed status, start type, binary path, PID, dependencies without elevation |
| `net.interfaces` | `workctl net interfaces` | `NetworkInterface.GetAllNetworkInterfaces()` | Classifies Ethernet, Wi-Fi, Loopback, VPN, Virtual, Disconnected; IPv4/IPv6 addresses, DNS, gateways |
| `net.connections` | `workctl net connections` | Reuses SC.1.1 native `iphlpapi.dll` `EnumeratePortEndpoints()` + verified process identity | Full IPv4/IPv6 TCP/UDP connections with explicit `OwnershipState` (`VERIFIED_OWNED`, `OBSERVED_PID_ONLY`, `UNOWNED_KERNEL_OR_TIME_WAIT`, `UNKNOWN_OR_EXITED`) |

## SC.1.1 Prerequisite Entry-Gate Closure (`ENTRY-01` ? `ENTRY-09`)
- `ENTRY-01`: Corrected `NtQuerySystemInformation` wording in SC.1.1 docs to accurately name Toolhelp32 + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetProcessTimes` + `K32GetProcessMemoryInfo`.
- `ENTRY-02`: `ComputeMatchedTopCpuPercent` enforces three-way creation identity match (`sample1 == sample2 == inventory`).
- `ENTRY-03`: Nullable `WorkingSetBytes` / `PrivateMemoryBytes` with `HasMemoryInfo` distinguish inaccessible memory (`null`) from `0`.
- `ENTRY-04`: Explicit `OwnershipState` and `AttributionLevel` vocabulary distinguishing `VERIFIED_OWNED`, `OBSERVED_PID_ONLY`, `UNOWNED_KERNEL_OR_TIME_WAIT`, and `UNKNOWN_OR_EXITED`.
- `ENTRY-05`: Monotonic `Stopwatch.GetTimestamp()` TTL accounting for cached completion hints with abstain on expiry.
- `ENTRY-06`: Monotonic `LatestSubmissionSequence` in `SessionIntelligenceContext` prevents late outcomes from regressing authority.
- `ENTRY-07` & `ENTRY-08`: Explicit `QuotaAccountingNote` on `disk.usage` and removal of silent `lexicalRoot` fallback (`VOLUME_UNRESOLVED`).
- `ENTRY-09`: Real completion safety/privacy evaluator with negative controls (no hardcoded `unsafeSuggestions = 0`).

## Unified Intelligence & Completion Integration
- Registered all 11 SC.2 capabilities in `CapabilityDispatcher`, `AgentCli` (strict allowlisted flags), `CommandKnowledgeCatalog`, `StructuredCompletionService`, and `AppServices`.
- Non-blocking monotonic-TTL dynamic completion hint providers for services, GPU adapters, network interfaces, and power plans; zero suggestions emitted for unsupported mutation subcommands (`svc stop`, `power set`, `fan`).
