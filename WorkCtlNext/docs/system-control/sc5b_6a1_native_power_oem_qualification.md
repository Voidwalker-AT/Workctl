# WorkCtl R8.3 — SC.5B (Native Reversible Windows Power Management Foundation) & SC.6A.1 (Hardware Provider Honesty and OEM Compatibility Qualification)

## 1. Mission Scope & Preserved Boundaries
- **Branch:** `feat/workctl-r83-sc-5b-6a1-native-power-oem-qualification` (from `3f9a2586fe0863db3f5338a0f86d8e65a7e19a95`).
- **Protected Baselines (Untouched):** `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), installed `WorkCtl 1.0.0-rc.3`, protected active source `E:\Workspace\Active\WorkCtlNext`, and frozen SC.4 (`4824a7db5393caa37bc29e78aaa32225288618e3`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`, `TC-01`..`TC-06`).
- **Safety Invariants:** Zero actual UAC prompts, zero Windows Sudo enablement, zero registry/policy writes, zero live power-plan or AC/DC power-mode mutations, zero `OmenMon.exe` launches, zero driver installs/loads, zero `HPOmenCap` stops, zero EC/fan/GPU-clock/BIOS writes.

## 2. External Audit Defect Closure (`PH-01`..`PH-10`)
| ID | Defect Summary | Resolution in SC.5B / SC.6A.1 |
|---|---|---|
| **PH-01** | Ad-hoc subprocess runner in SC.5A/6A adapters risked orphan processes / unbounded output. | Replaced with shared `ProcessRunner.RunBoundedAsync` (timeout, cancellation, bounded stdout, stderr capture). Qualified with real disposable child-process tests. |
| **PH-02** | Fan telemetry reported `PERMISSION_REQUIRED` when standard-user Win32 backend was unimplemented. | Added `NOT_IMPLEMENTED`, `NOT_PROBED`, `PERMISSION_DENIED`; default standard-user probe reports `NOT_IMPLEMENTED` without fabricating RPM. |
| **PH-03** | Windows Sudo policy read wrong value name / semantics. | Reads documented `HKLM\SOFTWARE\Policies\Microsoft\Windows\Sudo\EnableSudo` (Microsoft Sudo Policy CSP); enforces `Math.Min(localMode, policyMax)`; policy=3 never enables Sudo when local is 0/absent; `policy=0` -> `POLICY_PROHIBITED`. |
| **PH-04** | GPU discovery implied dGPU wake state was measured. | Explicitly reports `GpuWakeState = "GPU_WAKE_STATE_NOT_MEASURED"` and `DeepQueryState = "INTENTIONALLY_SKIPPED"`; checks `nvml.dll` path without loading or waking dGPU. |
| **PH-05** | `power inspect` fell back on invalid/ambiguous queries; single Balanced S0 scheme overclaimed OEM restriction. | Rejects malformed GUIDs (`INVALID_QUERY`), detects ambiguous partial matches (`AMBIGUOUS`), removes `plans[0]` fallback, and sets `OemPowerRestrictionDetected = false` on standard single-Balanced S0 hosts. |
| **PH-06** | Provider discovery conflated ACPI registry hint with verified `root\wmi:hpqBIntM`, and failed SCM queries with `NOT_FOUND`. | Separates `VerificationStage` + 7 verification booleans (`Known`, `Detected`, `Accessible`, `Probed`, `OperationVerified`, `HardwareCompatible`, `ExecutionAuthorized`); HP ACPI hint marked `DETECTED_HINT_ONLY` (`Probed=false`); failed SCM queries report `UNKNOWN`. |
| **PH-07** | Aggregate `hardware.capabilities` / `hardware.doctor` masked child degradation, cancellation, and oldest child timestamp. | Propagates cancellation, child unavailable/degraded states, and computes actual `OldestChildObservationUtc` (including GPU child timestamp propagation). |
| **PH-08** | `powercfg` truncation, non-zero exit codes, and localized/unparseable output not surfaced cleanly. | Surfaces `powercfg_query_output_truncated`, `powercfg_a_exit_<N>`, and `powercfg_query_malformed_output` cleanly without crashing. |
| **PH-09** | `CapabilityDispatcher` instantiated `StructuredCompletionService` without `service`, `gpu`, `net_interface`, `power_plan`, or `power_mode` hint providers. | Wired all 7 live/cached hint providers in `CapabilityDispatcher`; added fast synchronous cold-cache Win32 `PowrProf` population for `GetCachedPowerPlanHints` and `GetCachedPowerModeHints`. |
| **PH-10** | Historical test totals lacked raw `--list-tests` inventories and raw `.trx` logs for exact unique-identity reconciliation. | Captures raw `--list-tests` inventories and raw `.trx` files across all test projects and reconciles exact unique test identities in the Evidence ZIP. |

## 3. SC.5B Native Windows Power Mode Observation & Controlled Mutation Contract
### 3.1 Documented Win32 `PowrProf.dll` Surface (Read-Only Verified on Live Host)
- `PowerGetUserConfiguredACPowerMode` / `PowerGetUserConfiguredDCPowerMode` (`GUID_POWER_MODE_BEST_EFFICIENCY = 961cc777-2547-4f9d-8174-7d86181b8a7a`, `GUID_POWER_MODE_NONE = 00000000-0000-0000-0000-000000000000` [Balanced], `GUID_POWER_MODE_BEST_PERFORMANCE = ded574b5-45a0-4f42-8737-46345c09c238`).
- `PowerRegisterForEffectivePowerModeNotifications` (V2) / `PowerUnregisterFromEffectivePowerModeNotifications` (`EFFECTIVE_POWER_MODE`).
- `PowerSettingAccessCheck` (`ERROR_ACCESS_DISABLED_BY_POLICY = 1260`).
- New read-only CLI & capability surface: `workctl power mode`, `workctl power mode list`, `workctl power mode inspect [mode]`.
- Live host `READ_ONLY_OBSERVED`: AC=`best-efficiency`, DC=`best-efficiency`, Effective=`EffectivePowerModeBetterBattery` (`1`), Active Scheme=`Balanced` (`381b4222-f694-41f0-9685-ff5bb260df2e`).

### 3.2 Controlled Reversible Mutation Contract (`PowerModeMutationService`)
- `NativeWin32PowerModeMutationProvider` defaults to `productionMutationEnabled: false` (`production_mutation_disabled_pending_operator_qualification`).
- State machine: `PreviewAsync` (validates target, policy, permissions, known original AC/DC mode, no-op check, rollback summary) -> `ExecuteAsync` (requires explicit `operatorAuthorized`, revalidates preconditions against `STATE_CHANGED_AFTER_PREVIEW`, single-shot write, post-write reread verification) -> `RollbackAsync` (detects `CONCURRENT_EXTERNAL_CHANGE_DETECTED` and refuses to clobber newer external changes; verifies restoration).
- Qualified across 17 controlled in-memory unit tests (`Sc5bPowerModeMutationTests.cs`) with zero live host mutations.

## 4. SC.6A.1 OEM & Hardware Provider Compatibility Matrix (HP Victus 15 `8C3F`)
| Provider / Artifact | Provenance & Identity | Live Host State | Compatibility & Safety Verdict |
|---|---|---|---|
| **Win32 PowrProf / DXGI / PDH** | Native OS APIs | Active, non-elevated | **SAFE & VERIFIED** for power plans, power modes, DXGI adapter inventory, ACPI thermal zones. |
| **NVIDIA `nvidia-smi` / NVML** | Vendor CLI / DLL | Present; intentionally skipped on hybrid dGPU (`GPU_WAKE_STATE_NOT_MEASURED`) | **OBSERVATION ONLY**; explicit opt-in (`gpu deep`) required to avoid waking idle dGPU. |
| **`HPOmenCap` (`OmenCap.exe`)** | `HASH_VERIFIED` `863,856` B, SHA-256 `9eeccbdd7beaa9c33930551853a572ab1e56e2e9a72f6453dc53e190284fe0c8`, WHQL `Valid` | `WIN32_OWN_PROCESS`, `AUTO_START`, `RUNNING` | **CONFLICT SOURCE** for concurrent external EC/BIOS fan control; never stopped by WorkCtl. |
| **`PawnIO.sys`** | `HASH_VERIFIED` `136,504` B, SHA-256 `fca6e7d58b0cf38dbb913a2b9e532f48629145d395f454b16a9f58e97b8d3940`, WHQL `Valid` | `KERNEL_DRIVER`, `DEMAND_START` (`WinRing0_1_2_0` `ABSENT`) | Modern signed driver; **NEVER loaded or called directly** by WorkCtl. |
| **Local `OmenMon 0.61.1`** | `HASH_VERIFIED` `492,760` B, SHA-256 `c40d429384eb11ba9fd427c485c7c22f484eaa5fe7b2136204967d717013aa77`, self-signed (`UnknownError`) | Untouched in Downloads; **NEVER launched** | **UNSAFE / BLOCKED** for Victus `8C3F`: unverified board profile and lacks `HasMaxFanFreeze` protection; `HPOmenCap` running. |
| **Upstream `seakyy/OmenMon-Reborn`** | GPL-3.0; `v1.6.1` (`35e38db`) & `v1.6.2` (`435df1c`, zip SHA-256 `84322068f8259b3b27f8822ffe36ae91d029aefba5bd580a938cb9685c111cc9`) | Not installed on host | **UPSTREAM REFERENCE ONLY**: `v1.6.1` added native Victus `8C3F` profile (`0xB0`/`0xB2` 16-bit LE tachometers) and `HasMaxFanFreeze` (prevents 100% fan-duty EC lockups); `v1.5.0` added `\\.\pipe\OmenMon_FanData` named pipe. |

## 5. SC.6B Design Contract Only (Not Implemented)
Any future SC.6B read-only OEM fan telemetry or controlled thermal-profile integration MUST:
1. Prefer out-of-process read-only IPC (e.g., named pipe `\\.\pipe\OmenMon_FanData` or audited OEM daemon) rather than direct WorkCtl EC/kernel driver calls.
2. Require explicit board allowlist verification (`8C3F` + `HasMaxFanFreeze` safeguard) and explicit operator conflict resolution with `HPOmenCap`.
3. Remain strictly gated behind a separate operator-approved mission; **zero SC.6B code is implemented in SC.5B / SC.6A.1**.