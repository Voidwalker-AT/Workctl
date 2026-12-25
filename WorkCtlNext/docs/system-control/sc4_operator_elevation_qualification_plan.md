# WorkCtl R8.3 SC.4 — Canonical Operator Elevation Qualification Plan

## 1. Authoritative Candidate & Retained Operator Bundle Anchors

- **Frozen Runtime Candidate Directory (28 files, 12,735,222 bytes):**
  `E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata`
- **Frozen `workctl-next.dll` SHA-256:**
  `53e4470f46a8e21650f7a9345afb4fa2ca501ce4fe6cedd34c982a0ddac65269`
- **Authoritative Runtime Candidate Evidence ZIP (1,067,386 bytes):**
  `E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip`
- **Authoritative Runtime Candidate Evidence ZIP SHA-256:**
  `472d5946883f0f2391712a893c9d351859c0b69a0bf51fe2ea393d012558fd40`
- **Durable Retained Operator Bundle (OT-06):**
  `E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4`
- **PowerShell 7 Executable (7.6.5):**
  `C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe`
- **Protected Baseline (Never Mutated by SC.4 Qualification):**
  - `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`)
  - Installed `WorkCtl 1.0.0-rc.3`
  - Protected active source `E:\Workspace\Active\WorkCtlNext`

## 2. Hardened Trust-Boundary Architecture (ER-01..ER-06 & OT-01..OT-06)

1. **OT-01 — Authoritative Administrator-Protected Ownership Ledger & Exclusive Lock:**
   - Authoritative ledger path: `C:\ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json`.
   - Exclusive operation lock: `C:\ProgramData\WorkCtl\QualificationRuns\sc4_qualification.lock` (`FileShare.None`).
   - Cleanup and recovery strictly verify ledger location, ancestor chain trust, SID-based owner/ACL trust, `SchemaVersion = "1.0"`, non-empty `RunId`, **exact 5 resource keys** (`BrokerDir`, `QualDir`, `NonceDir`, `NonceFile`, `Service`), exact path alignment against hardcoded authoritative constants, and leaf-only `CreatedFiles` entries.
   - Standard-user `run_context.json` is strictly non-authoritative (`IsAuthoritative = false`) and is never used to authorize cleanup or recovery.

2. **OT-02 — Strict Protected Deployment Trust Ordering (`NativeAdapterCalls == 0` on Trust Failure):**
   - Step 1: Verify sealed source manifest inside the authoritative Evidence ZIP and verify all 28 candidate files (size, SHA-256, zero unexpected files, zero reparse points).
   - Step 2: Verify existing ancestor chain trust (`C:\Program Files`, `C:\ProgramData` OS-owner + non-reparse, and full ACL+owner on any existing `WorkCtl` descendants).
   - Step 3: Reject collisions on `BrokerDir`, `QualDir`, `NonceFile`, `LedgerPath`, or any non-`ABSENT` service state (`PRESENT` or `UNKNOWN`).
   - Step 4: Acquire exclusive operation lock.
   - Step 5: Create `BrokerDir`, `QualDir`, `NonceDir` exclusively (non-`Force`), harden SID-based ACLs, and verify directory owner/ACL/non-reparse trust.
   - Step 6: Initialize authoritative ownership ledger exclusively (`CreateNewOnly`) and verify ledger trust.
   - Step 7: Copy all `elevation_broker` and `qual_disposable_svc` files and verify EVERY deployed file's size, SHA-256, owner, ACL, and non-reparse status.
   - Step 8: Generate and verify `qualification_fixture_manifest.json` from sealed hashes, record exact `CreatedFiles` inventory, and re-verify `Test-Sc4AuthoritativeLedger`.
   - Step 9: ONLY AFTER Steps 1–8 succeed are native operations permitted (`--init-nonce-store`, `sc.exe create QualDisposableTestSvc`, `--self-check`). Any failure prior to Step 9 terminates with `NativeAdapterCalls == 0`.
   - Production `PrepareDeployment`, `Cleanup`, and `Recover` strictly require BOTH an elevated Administrator session AND `-ConfirmPrivilegedAction`. Rehearsal adapters and fault injection are strictly forbidden when `-RehearsalScratchRoot` is omitted.

3. **OT-03 & OT-04 — Strict Dependency-Ordered, Non-Recursive Ownership Cleanup:**
   - Zero `Remove-Item -Recurse` exists anywhere in `Sc4Qualification.Common.psm1` or `Invoke-WorkCtlSc4Qualification.ps1`.
   - Cleanup order: (a) verify authoritative ledger -> (b) observe tri-state SCM state -> (c) if `PRESENT`, verify complete expected service config -> (d) normal stop & observe `STOPPED` -> (e) delete service -> (f) authoritatively verify `ABSENT` (`sc.exe query` exit code `1060`) -> (g) verify owned broker/qualification processes exited -> (h) ONLY THEN delete individually verified leaf files via `[IO.File]::Delete` and strictly empty directories via `[IO.Directory]::Delete($dir, $false)` -> (i) reconcile ledger.
   - If service state is `UNKNOWN`, `DELETE_PENDING`, config-mismatched, or not `ABSENT`, or if any owned process exit is unverified, cleanup halts immediately with `FilesystemTouched = false` and leaves all runtime files intact.
   - If any owned directory contains an unexpected file, a modified tracked file, an unexpected subdirectory, or a nested reparse point, cleanup marks `UnresolvedOwnership` and preserves the directory and its contents untouched.

4. **OT-05 — Authoritative Tri-State SCM Observation & Complete Config Verification:**
   - `Get-Sc4ServiceState` returns tri-state `ObservationState` (`PRESENT`, `ABSENT`, `UNKNOWN`) plus `NativeErrorCode`.
   - ONLY `sc.exe query QualDisposableTestSvc` returning exit code `1060` (`ERROR_SERVICE_DOES_NOT_EXIST`) is treated as `ABSENT`. Access denied (`5`), delete pending (`1072`), failed CIM lookups, or any other non-zero exit code returns `UNKNOWN` (never `ABSENT`).
   - Before stopping or deleting `QualDisposableTestSvc`, full service config is verified: exact service name `QualDisposableTestSvc`, double-quoted `BinaryPathName` matching `"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe"`, account `NT AUTHORITY\LocalService`, start mode `Manual`/`DEMAND_START`, type `WIN32_OWN_PROCESS`, empty dependencies, and `LaunchProtection = None`.

## 3. Executable Operator Runbook (Exact Copy-Paste Commands from Retained Operator Bundle)

### Step 1 — Read-Only Preflight (Standard Non-Elevated Shell)
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File 'E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Mode Preflight `
  -CandidateDir 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -OutputDir 'E:\Workspace\Audits\WorkCtl\Live_Qualification_Run\preflight'
```

### Step 2 — Non-Privileged Disposable Rehearsal & Cleanup Verification (Standard Non-Elevated Shell)
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File 'E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4\Test-WorkCtlSc4Qualification.ps1' `
  -CandidateDir 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -OutputDir 'E:\Workspace\Audits\WorkCtl\Live_Qualification_Run\rehearsal_harness'
```

### Step 3 — Privileged Deployment Preparation (Human-Elevated Administrator Shell ONLY)
Proceed only after Steps 1 and 2 succeed with zero failures:
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File 'E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Mode PrepareDeployment `
  -CandidateDir 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -OutputDir 'E:\Workspace\Audits\WorkCtl\Live_Qualification_Run\deploy' `
  -ConfirmPrivilegedAction
```

### Step 4 — Human-Supervised Live UAC & Elevated Confirmation Qualification (Standard Non-Elevated Shell)
Exact production CLI commands verified against `AgentCli.cs`:

1. Broker status and doctor diagnostics:
```powershell
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' elevate status --json
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' elevate doctor --json
```
2. Positive disposable service start, restart, and stop (observing real UAC prompt, elevated confirmation dialog display, explicit click, and clean close — closing `ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR`):
```powershell
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' svc start --query QualDisposableTestSvc --execute --qualify-disposable-service --json
sc.exe query QualDisposableTestSvc
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' svc restart --query QualDisposableTestSvc --execute --qualify-disposable-service --json
sc.exe query QualDisposableTestSvc
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' svc stop --query QualDisposableTestSvc --execute --qualify-disposable-service --json
sc.exe query QualDisposableTestSvc
```
3. Live negative controls (UAC cancel, confirmation deny, non-disposable service rejection, missing `--qualify-disposable-service` rejection):
```powershell
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' svc start --query Spooler --execute --qualify-disposable-service --json
& 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata\cli\workctl-next.exe' svc start --query QualDisposableTestSvc --execute --json
```

### Step 5 — Authoritative Cleanup or Interrupted-Run Recovery (Human-Elevated Administrator Shell ONLY)
Normal cleanup:
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File 'E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Mode Cleanup `
  -OutputDir 'E:\Workspace\Audits\WorkCtl\Live_Qualification_Run\cleanup' `
  -ConfirmPrivilegedAction
```
Interrupted-run recovery:
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File 'E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Mode Recover `
  -OutputDir 'E:\Workspace\Audits\WorkCtl\Live_Qualification_Run\recover' `
  -ConfirmPrivilegedAction
```

## 4. Canonical Roadmap & Authority Boundary Preservation

- **Read-only research, observation, and controlled non-privileged development** remain distinct from **privileged Windows mutation** (UAC elevation, SCM service creation/deletion, and protected `Program Files`/`ProgramData` ACL changes).
- **SC.5:** Windows Sudo and reversible power management (not started; gated behind human-supervised SC.4 live qualification closure).
- **SC.6:** OmenMon and supported OEM hardware, thermal, fan, and GPU control.
- **SC.7:** Unified contextual system intelligence.
- **R8.2 & F2–F12 Tracks:** Preserved unchanged.