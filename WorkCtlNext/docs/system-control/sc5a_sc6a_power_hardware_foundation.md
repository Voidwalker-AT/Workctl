# WorkCtl R8.3 ? SC.5A & SC.6A: Read-Only Windows Sudo, Power Management & Dynamic Hardware Capability Discovery

- **Branch**: `feat/workctl-r83-sc-5a-6a-power-hardware-foundation`
- **Base Commit**: `4824a7db5393caa37bc29e78aaa32225288618e3` (Frozen SC.4 baseline)
- **Safety Posture**: **STRICTLY READ-ONLY** ? Zero UAC requests, zero Windows Sudo enablement, zero registry writes, zero service/driver installs, zero power-plan mutations, zero GPU clock/power changes, zero `OmenMon.exe` launches, zero EC/BIOS writes.

---

## 1. Observed Live Workstation Hardware Inventory (`READ_ONLY_OBSERVED`)

| Attribute | Observed Value |
|---|---|
| **OS** | `Microsoft Windows 11 Home Single Language`, Version `10.0.26300`, Build `26300`, 64-bit |
| **Manufacturer / Model** | `HP` ? `Victus by HP Gaming Laptop 15-fa1xxx` |
| **BaseBoard / BIOS** | BaseBoard `8C3F` (`v63.43`), BIOS `AMI F.18` (`2024-08-21`) |
| **CPU** | `12th Gen Intel(R) Core(TM) i5-12450H` (8 physical cores, 12 logical processors, 2000 MHz base) |
| **RAM** | `16,802,910,208` bytes (~`15.65 GiB`) |
| **Integrated GPU** | `Intel(R) UHD Graphics`, Driver `32.0.101.7088`, `PCI\VEN_8086&DEV_46A3&SUBSYS_8C3F103C` |
| **Discrete GPU** | `NVIDIA GeForce RTX 2050`, Driver `32.0.16.2147`, ~`4 GiB` VRAM, `PCI\VEN_10DE&DEV_25AD&SUBSYS_8C3F103C` |
| **Power / Battery** | AC Online (`BatteryStatus=2`), `100%` charge; single enumerated scheme `381b4222-f694-41f0-9685-ff5bb260df2e (Balanced)` |
| **Sleep States** | `Standby (S0 Low Power Idle) Network Connected` + `Hibernate`; `S1`/`S2`/`S3`/`Hybrid Sleep` disabled by firmware |
| **OEM Services & Drivers** | `HPOmenCap` = **RUNNING**; `HpTouchpointAnalyticsService` = `STOPPED`; `PawnIO` = **RUNNING** (`KERNEL_DRIVER`); `WinRing0_1_2_0` = `ABSENT` |

---

## 2. Existing SC.0?SC.4 Architecture Reuse Matrix

WorkCtl reuses `CapabilityRegistry`, `CapabilityDispatcher`, `WindowsTelemetryProvider`, `Win32HardwareObservabilityInterop`, `Win32ElevationAndServiceInterop`, `CommandKnowledgeCatalog`, and `StructuredCompletionService` with **zero parallel engines**:

| Command / Capability | Layer | Status | Notes |
|---|---|---|---|
| `sys summary\|health\|hardware\|security` | SC.1 | `IMPLEMENTED_AND_WIRED` | Reused unchanged |
| `gpu status\|procs\|deep` | SC.2 | `IMPLEMENTED_AND_WIRED` | `gpu status` never invokes `nvidia-smi`; `gpu deep` is explicit opt-in |
| `thermal status` | SC.2 | `IMPLEMENTED_AND_WIRED` | Non-elevated ACPI thermal zone (`\_TZ.TZ01`); explicitly distinguishes from CPU package temp |
| `power status\|plans\|battery` | SC.2 | `IMPLEMENTED_AND_WIRED` | Native `GetSystemPowerStatus` + `PowrProf` |
| `elevate status\|doctor` | SC.4 | `IMPLEMENTED_AND_WIRED` | Reuses `Win32ElevationAndServiceInterop.InspectWindowsSudoReadOnly()` |
| `elevate sudo` / `elevate sudo-doctor` (`sudo.status` / `sudo.doctor`) | **SC.5A (NEW)** | `IMPLEMENTED_AND_WIRED` | Dedicated Windows Sudo binary, version, registry/policy, OS build (`>=26100`), UAC boundary diagnostics |
| `power inspect [plan]` / `power capabilities` | **SC.5A (NEW)** | `IMPLEMENTED_AND_WIRED` | Read-only `powercfg /a` + `powercfg /query` settings, Modern Standby (`S0`) & OEM restriction detection, live `power_plan` completion |
| `gpu capabilities` | **SC.6A (NEW)** | `IMPLEMENTED_AND_WIRED` | DXGI + `nvidia-smi.exe` binary presence only; **never wakes idle discrete GPU** |
| `hardware fan` (`fan.status`) | **SC.6A (NEW)** | `IMPLEMENTED_AND_WIRED` | Honest `PERMISSION_REQUIRED` / `PROVIDER_UNAVAILABLE` reporting; never fabricates `0 RPM` or infers from CPU temp |
| `hardware capabilities\|providers\|doctor` | **SC.6A (NEW)** | `IMPLEMENTED_AND_WIRED` | Unified read-only capability matrix, provider/conflict inventory (`HPOmenCap`, `OmenMon`, `PawnIO`, `WinRing0`, `hpqBIntM`), staleness & safety diagnostics |

---

## 3. Windows Sudo Research & Integration Boundary (SC.5A)

- **Authoritative Source**: Microsoft Learn ? *Sudo for Windows* (`https://learn.microsoft.com/en-us/windows/advanced-settings/sudo/`).
- **Live Host Observation**: `C:\Windows\System32\sudo.exe` exists (`sudo 1.0.1`), OS build `26300` (`>= 26100` required). Registry `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo\Enabled` and Group Policy `HKLM\SOFTWARE\Policies\Microsoft\Windows\Sudo\Enabled` are absent (**Disabled by default**).
- **Modes**: `0`/absent = Disabled; `1` = `ForceNewWindow`; `2` = `DisableInput`; `3` = `Normal` (inline).
- **Security & Architecture Boundary**: Windows Sudo elevates strictly through UAC with no Linux `sudoers` policy engine. WorkCtl SC.5A **never** enables Sudo, **never** writes registry keys, and **never** invokes `sudo.exe` for privileged execution. SC.4's scoped `WorkCtl.ElevationBroker` remains WorkCtl's primary structured elevation boundary.

---

## 4. OmenMon, HP WMI, NVIDIA, Thermal & Fan Capability Matrix (SC.6A)

| Domain / Provider | Observed Status on Victus 15-fa1xxx (`8C3F`) | Capability Classification | Safety / License Boundary |
|---|---|---|---|
| **Windows ACPI Thermal Zone** | `\_TZ.TZ01` readable non-elevated (~`38.85?C` / `39.05?C`) | `SUPPORTED_AND_VERIFIED` | Clearly labeled ACPI zone, NOT CPU package temperature |
| **WMI `MSAcpi_ThermalZoneTemperature`** | `Access denied` non-elevated | `PERMISSION_REQUIRED` | Requires elevated token; never silently zeroed |
| **DXGI / WDDM GPU** | Intel UHD + NVIDIA RTX 2050 enumerated | `SUPPORTED_AND_VERIFIED` | Zero discrete GPU wake |
| **NVIDIA `nvidia-smi` / NVML** | `nvidia-smi.exe` present; live query returned `Failed to initialize NVML: Unknown Error` (dGPU idle/unavailable) | `SUPPORTED_BUT_UNAVAILABLE` | `gpu.capabilities` checks binary presence only; `gpu.deep` reports exact NVML error without fabricating `0?C` |
| **Fan Tachometer / Duty** | No standard non-elevated Windows sensor | `PERMISSION_REQUIRED` | Never fabricated as `0 RPM` or inferred from CPU temp |
| **HP WMI BIOS (`root\wmi:hpqBIntM`)** | Classes present (`hpqBIntM`, `hpqBDataIn`, `hpqBDataOut*`) | `PERMISSION_REQUIRED` | Not invoked in SC.6A; concurrent use with `HPOmenCap` unsafe |
| **OmenMon (`0.61.1` local)** | `C:\Users\hp\Downloads\OmenMon-0.61.1-Release\OmenMon.exe` (`492,760` B, `0.61.1.5021`) + `OmenMon.xml` (`12,521` B) | `SUPPORTED_BUT_UNAVAILABLE` (**BLOCKED for auto-launch**) | **GPL-3.0 strict out-of-process CLI boundary only**; `0.61.1` embeds `WinRing0` (CVE-2020-14979), board `8C3F` unverified on `0.61.1`, and `HPOmenCap` is `RUNNING`. Upstream `OmenMon-Reborn` migrates toward `PawnIO` (`RUNNING` on host). |

---

## 5. SC.5B & SC.6B Design Contracts Only (`IMPLEMENTATION_NOT_STARTED`)

Mutating operations are **explicitly excluded** from SC.5A and SC.6A and require future opt-in phases:

1. **SC.5B (Guarded Power Plan & Sudo Execution ? Design Contract Only)**:
   - Requires explicit `--dry-run` preview + `--confirm`/`--execute`, verification of target scheme existence on Modern Standby hosts (refusing when OEM exposes only one scheme), rollback snapshot of prior active scheme GUID, and audit logging.
   - Never auto-enables Windows Sudo; if user explicitly opts into Sudo-backed workflows, verifies `Enabled != 0` and discloses UAC prompt boundary beforehand.
2. **SC.6B (Controlled OEM Thermal/Fan & GPU Adapter ? Design Contract Only)**:
   - Strict out-of-process CLI invocation boundary (GPL-3.0 isolation for OmenMon / OmenMon-Reborn); zero static/dynamic linking.
   - Mandatory preflight gate: refuse execution if `HPOmenCap` is `RUNNING`, if board ID (`8C3F`) is not on a verified compatibility table, or if `WinRing0` would be loaded (prefer signed `PawnIO` backend).
   - Mandatory dead-man timer / automatic restore to OEM Auto fan/thermal profile on crash, timeout, or session exit. Direct EC writes remain **strictly forbidden**.
