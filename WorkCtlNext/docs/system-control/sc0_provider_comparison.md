# WorkCtl SC.0 Native Windows Telemetry & Control Provider Comparison

- **Provenance**: `READ_ONLY_HOST_VERIFIED`, `RESEARCH_VERIFIED`, `ARCHITECTURE_DESIGNED`, `HARDWARE_WRITE_NOT_TESTED`
- **Scope**: Provider evaluation for native Windows system visibility and control (SC.1?SC.7). No production code implemented in SC.0.

## 1. Host-Measured Read-Only Provider Latencies

| Provider / Surface | Elevation | Observed Host Latency | dGPU Wake Risk | Verdict |
|---|---|---|---|---|
| `.NET IPGlobalProperties.GetActiveTcpListeners()` (29 listeners) | None | 21.44 ms | None | **PRIMARY (SC.1)** |
| `.NET Process.GetProcesses()` (308 processes) | None | 25.69 ms | None | **PRIMARY (SC.1)** |
| `.NET DriveInfo` (fixed volumes) | None | 35.71 ms | None | **PRIMARY (SC.1)** |
| WDDM `GPUAdapterMemory` PerfCounter (3 counter instances; usage only, not VRAM capacity) | None | 52.82 ms | Not observed to wake dGPU (power-state proof deferred to SC.2) | **PRIMARY (SC.2)** |
| WDDM `GPUProcessMemory` PerfCounter (36 rows) | None | 59.19 ms | Not observed to wake dGPU (power-state proof deferred to SC.2) | **PRIMARY (SC.2)** |
| `Win32_PerfFormattedData_Counters_ThermalZoneInformation` (`\_TZ.TZ01`) | None | 73.16 ms | None | **PRIMARY (SC.2)** |
| `nvidia-smi.exe` / NVML (`nvml.dll`) | None | 82.40 ms (NVML init error in D3cold) | **High (wakes Optimus dGPU)** | **ON-DEMAND ONLY** |
| CIM `Win32_OperatingSystem` (WMI/CIM cold) | None | 620.70 ms | None | **SLOW / CACHE-ONLY** |
| `root/wmi MSAcpi_ThermalZoneTemperature` | Administrator | Access Denied (unelevated) | None | **AVOID FOR DEFAULT READ** |
| `OmenMon.exe` v0.61.1 (GPL-3.0, `requireAdministrator`) | Administrator | 0 bytes stdout unelevated | N/A | **OPTIONAL EXTERNAL ADAPTER (SC.6)** |
| `LibreHardwareMonitor` / `WinRing0` (`CVE-2020-14979`) | Kernel Driver | Not installed | High | **REJECTED (SECURITY)** |

## 2. Key Architectural Findings
1. **Native .NET + WDDM Performance Counters meet the <100 ms p95 interactive budget** without UAC elevation, kernel drivers, or waking hybrid Optimus discrete GPUs from D3cold.
2. **NVML / `nvidia-smi` failed to initialize on the reference hybrid-GPU laptop** (`Failed to initialize NVML: Unknown Error`) on the reference hybrid-GPU laptop (Optimus D3cold is a plausible explanation requiring independent power-state verification in SC.2). Therefore, WorkCtl must never make NVML a hard startup or background polling dependency.
3. **Vulnerable `WinRing0`-based configurations (`CVE-2020-14979`) are rejected (distinct from asserting every possible future upstream backend is unsafe)**: Microsoft Defender flags `WinRing0` (`CVE-2020-14979`) as `VulnerableDriver:WinNT/Winring0`, and it is incompatible with VBS/HVCI-enabled Windows 11 systems (confirmed active on reference host: `VBS Status=2`, `HVCI=True`).
4. **OmenMon is GPL-3.0 licensed, self-signed, and requires Administrator**: WorkCtl cannot link or bundle OmenMon. It may only be supported in SC.6 as an optional, user-installed external CLI adapter behind explicit opt-in and OEM service conflict detection (`HPOmenCap` observed running automatically on host).
