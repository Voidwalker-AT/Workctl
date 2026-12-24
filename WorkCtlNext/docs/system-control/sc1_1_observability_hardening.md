# WorkCtl R8.3 SC.1.1 ? Native System Observability Hardening

- **Status**: `SC.1.1 Hardening Complete (Read-Only, Non-Elevated)`
- **Parent Baseline**: SC.1 (`6d10f90f09e7532f1801628b8cee9e54d68c0386`)
- **Feature Branch**: `feat/workctl-r83-sc-1-1-observability-hardening`
- **Hard Guardrails**: Strictly read-only, non-elevated (`standard_user`), zero hardware writes, zero elevation/sudo execution, zero process termination in production commands.

## Summary of Hardening Changes (`SC11-01` ? `SC11-15`)

1. **Process Identity & Monotonic CPU Sampling (`SC11-01`, `SC11-02`)**:
   - `proc.top` keys CPU delta samples by composite `(Pid, CreationTimeUtcTicks)` queried via `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetProcessTimes`, eliminating PID-reuse misattribution.
   - Elapsed intervals use per-process monotonic `Stopwatch.GetTimestamp()` deltas normalized against total machine capacity (`ProcessorCount`).
2. **Fast Native Process Enumeration (`SC11-03`)**:
   - `proc.list` uses native Win32 `CreateToolhelp32Snapshot` + `Process32FirstW`/`Process32NextW` with `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`, `GetProcessTimes`, and `K32GetProcessMemoryInfo` in `Win32SystemObservabilityInterop`, eliminating `Win32Exception` storms on protected/system processes.
   - **Verified Performance (Frozen `workctl-next.dll`, `n=100` warm in-process)**: median **`19.972 ms`**, nearest-rank p95 **`37.302 ms`**, max **`47.632 ms`** (`<= 80 ms` **`PERFORMANCE_TARGET_MET`**; down from SC.1 median `166.5 ms` / p95 `952 ms`). Cold CLI `proc list --json` (`n=15`) improved from median `541.85 ms` / p95 `646.94 ms` to median `403.221 ms` / p95 `528.502 ms`.
3. **Socket Ownership & Bounded `iphlpapi` Retry (`SC11-04`, `SC11-13`)**:
   - `port.list` / `port.who` perform bounded `ERROR_INSUFFICIENT_BUFFER` retries (up to 4 attempts), attach `ProcessCreationTimeUtc`, and classify `OwnershipState` (`OWNED`, `SYSTEM_IDLE_UNOWNED`, `ACCESS_DENIED`, `EXITED_DURING_QUERY`).
   - Live loopback qualification verified all four families (**IPv4 TCP `LISTEN`, IPv6 TCP `LISTEN`, IPv4 UDP `BOUND`, IPv6 UDP `BOUND`**) with matching owning PID, creation timestamp, and post-teardown disappearance.
4. **Storage Volume Mount Resolution & Quota Semantics (`SC11-05`, `SC11-06`)**:
   - `disk.usage` resolves actual mount roots via `GetVolumePathNameW`, rejects UNC / `DRIVE_REMOTE` paths (`rc=2`) before blocking disk I/O, and computes `UsedBytes = TotalBytes - TotalFreeBytes` while reporting `AvailableFreeBytes` separately.
   - Live qualification verified local `C:\`, same-volume junction, cross-volume NTFS junction (`C:\... -> E:\` resolving `volumeMountRoot="E:\"`), missing path (`rc=1`), and UNC rejection (`rc=2`).
5. **Intelligence Contract & Non-Blocking Completion Hints (`SC11-07`, `SC11-08`, `SC11-09`, `SC11-10`)**:
   - `CommandCorrectionEngine.ValidateCorrectionContext` fails closed when both `expectedSubmissionId` and `candidate.SubmissionId` are missing on `InsertCommand`.
   - `SessionIntelligenceContext` and `MainWindow.xaml.cs` track active in-flight submissions (`GetLatestTrackedSubmissionId()`).
   - `StructuredCompletionService` and `AppServices` consume cached PID/port hints with non-blocking background stale-while-revalidate refresh.
   - Unsupported subcommands (`workctl fan `, `workctl sudo `) return `0` suggestions under explicit `unsupported_subcommand_suppression` separate from `strict_abstention`.
6. **Hardware Cache Provenance, Dynamic Privilege & CLI Strictness (`SC11-11`, `SC11-12`, `SC11-15`)**:
   - Hardware cache preserves `degraded` status and `degradedReasons` across TTL hits and marks registry display adapters as `registry_display_class_not_active_gpu`.
   - `ActualExecutionPrivilege` is queried dynamically at runtime separately from `RequiredPrivilege`.
   - `AgentCli` rejects unknown/mismatched flags (`rc=2`), including `proc list --sort cpu`.
7. **Inherited Parallel Suite Audit (`SC11-14` ? `PARTIALLY_CLOSED`)**:
   - All 6 inherited SC.1 parallel failures (`Phase21`, `N04`, `A1_2`, `PI10_PI15`, `E6`, `PI06_PI09`) passed in true sequential full regression (`1068/1069` passed; 1 pre-existing cold-session timing deadline `H1_ColdSessionFirstCompletion_UtavoDog`). Parallel run (`1061/1069`) showed zero SC.1.1/SC.1/NI.1 regressions. Assertions were preserved without weakening.
