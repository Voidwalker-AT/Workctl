# ADR-SC-03: Native Windows Telemetry Provider Selection

- **Status**: Accepted (Design Only ? `READ_ONLY_HOST_VERIFIED`, `RESEARCH_VERIFIED`, `ARCHITECTURE_DESIGNED`)
- **Context**: Native Windows telemetry offers multiple overlapping APIs with sharply different latency, elevation, security, and battery trade-offs.

## Decision
1. **Processes, Ports, Drives (SC.1)**: Use native `.NET` / Win32 APIs (`Process`, `IPGlobalProperties`, `GetExtendedTcpTable`/`GetExtendedUdpTable`, `DriveInfo`). Host-verified latencies are 21?36 ms non-elevated.
2. **GPU Telemetry (SC.2)**:
   - **Primary**: WDDM Performance Counters (`GPUAdapterMemory`, `GPUProcessMemory`, `GPUEngine`) ? non-elevated, 52?59 ms observed, **zero dGPU D3cold wake**.
   - **Secondary (On-Demand Only)**: NVIDIA NVML (`nvml.dll`) / `nvidia-smi` invoked only on explicit `gpu deep` or when WDDM shows active dGPU load; must degrade gracefully when NVML fails to initialize in Optimus D3cold (observed on host).
3. **Thermal & Power (SC.2)**:
   - **Primary**: `Win32_PerfFormattedData_Counters_ThermalZoneInformation` (73.16 ms non-elevated; avoids `Access Denied` from `root/wmi MSAcpi_ThermalZoneTemperature`) and `powercfg` / Win32 power APIs.
4. **Static Hardware Inventory**: Cache cold CIM/WMI (`Win32_OperatingSystem`, `Win32_VideoController`, `Win32_Processor`) with a 5-minute TTL because cold CIM queries measured 620.7 ms on host.
