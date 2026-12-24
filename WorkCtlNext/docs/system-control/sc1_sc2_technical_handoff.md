# WorkCtl SC.2 Technical Handoff (Read-Only GPU, Thermal, Power, Service & Network Observation)

- **Status**: `IMPLEMENTATION_NOT_STARTED` / `PENDING_OPERATOR`
- **Hard Guardrail**: Strictly read-only, non-elevated default, **zero hardware writes**, preserve OmenMon for SC.6 and Windows Sudo for SC.5.

## Planned SC.2 Command Families
- `gpu status`, `gpu procs`, `gpu deep`
- `thermal status`
- `power status`, `power plans`, `power battery`
- `svc list`, `svc inspect <name>`
- `net interfaces`, `net connections`

## Technical Requirements Carried Forward from SC.0 & SC.1
1. **Physical GPU Identity & WDDM Usage vs Capacity**: Map DXGI/LUID adapters to physical GPUs explicitly; never report WDDM `DedicatedUsage` bytes as total VRAM capacity or assume 3 counter instances prove 3 physical GPUs.
2. **Hybrid GPU Power Behavior & NVML**: Measure actual GPU power state before claiming zero dGPU wake; keep `gpu deep` (NVML/`nvidia-smi`) strictly on-demand with graceful degradation when NVML returns initialization errors.
3. **Thermal Zone vs CPU Package Temperature**: Report ACPI thermal zones honestly as ACPI zone readings, never labeling them as measured CPU package temperatures.
4. **Power Telemetry**: Use Win32 `GetSystemPowerStatus` and read-only `powercfg` queries without modifying active power plans.
5. **Service & Network Inspection**: Use read-only SCM (`ServiceController` / Win32 `EnumServicesStatusEx`) and `NetworkInterface` / `iphlpapi.dll` without stopping services or scanning remote hosts.
6. **Privacy & Battery**: Omit credentials, machine serials, and continuous high-frequency polling.

## SC.1.1 Prerequisites Closed Before SC.2
- Composite `(Pid, CreationTimeUtcTicks)` process identity and monotonic `Stopwatch` CPU sampling (`SC11-01`, `SC11-02`).
- Native Win32 `CreateToolhelp32Snapshot` + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `K32GetProcessMemoryInfo` fast process enumeration meeting `<= 80 ms` warm target (`SC11-03`).
- Live IPv4/IPv6 TCP/UDP socket ownership and bounded `iphlpapi` retry (`SC11-04`, `SC11-13`).
- Cross-volume junction `GetVolumePathNameW` resolution, UNC rejection, and `TotalFreeBytes` quota semantics (`SC11-05`, `SC11-06`).
- Fail-closed `CommandCorrectionEngine` context validation, in-flight submission tracking, non-blocking completion hints, degraded hardware cache preservation, dynamic `ActualExecutionPrivilege`, and strict CLI flag validation (`SC11-07`?`SC11-12`, `SC11-15`).
- **Gate**: SC.2 remains `IMPLEMENTATION_NOT_STARTED / PENDING_OPERATOR` until explicit operator authorization.
