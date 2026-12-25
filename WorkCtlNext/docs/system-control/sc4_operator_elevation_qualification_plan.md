# WorkCtl R8.3 SC.4 ? Operator-Supervised UAC & Disposable Service Qualification Runbook

> **Status:** Ready for Operator-Supervised Live Qualification (`OG-01`?`OG-08` Corrected; Controlled Pre-Qualification Complete)
> **Branch:** `feat/workctl-r83-sc-4-operator-path-correction`
> **Safety Boundary:** Automated agents have **NOT** requested live UAC, have **NOT** installed `QualDisposableTestSvc`, have **NOT** deployed into `C:\Program Files`, and have **NOT** modified `C:\ProgramData` or any Windows service. General production privileged execution remains **strictly disabled** (`IsTrustedForRealElevation = false`, `GeneralProductionExecutionAuthorized = false`).

---

## 1. Approved Disposable Target & Protected Deployment Contract

| Component | Exact Approved Path / Identity | Required Trust Properties |
|---|---|---|
| Elevation Broker | `C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe` | Protected directory ACL (non-standard-user writable), trusted owner (`SYSTEM`/`Administrators`/`TrustedInstaller`), trusted ancestor dirs, zero reparse points, complete dependency verification, exact SHA-256 match |
| Disposable Service Binary | `C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe` | Protected directory ACL, zero reparse points, zero command-line arguments, exact SHA-256 verified before & after confirmation and before restart's start stage |
| Nonce Store | `C:\ProgramData\WorkCtl\ElevationBroker\nonces.json` | Protected directory & ancestor ACLs, pre-established via `--init-nonce-store` before first qualification run; never overwrite an existing production nonce store |
| Disposable Service Name | `QualDisposableTestSvc` | Account `NT AUTHORITY\LocalService`, startup `Manual` (`demand`), type `WIN32_OWN_PROCESS`, launch protection `NONE`, `0` dependencies |

---

## 2. Collision-Safe Pre-Deployment Checks (Elevated Administrator PowerShell)

Before copying any file or registering any service, verify zero collisions with existing installations, services, or nonce stores. **Abort immediately** if any pre-existing installation, service, or nonce store is found:

```powershell
# 1. Service-name collision check (must return error 1060: does not exist)
sc.exe query QualDisposableTestSvc
if ($LASTEXITCODE -ne 1060) { throw "ABORT: Service QualDisposableTestSvc already exists or SCM error ($LASTEXITCODE)." }

# 2. Directory & installation collision checks (do NOT overwrite existing installations)
if (Test-Path "C:\Program Files\WorkCtl\ElevationBroker") { throw "ABORT: ElevationBroker directory already exists." }
if (Test-Path "C:\Program Files\WorkCtl\Qualification") { throw "ABORT: Qualification directory already exists." }

# 3. Existing nonce-store collision check (do NOT modify or overwrite an existing nonce store)
if (Test-Path "C:\ProgramData\WorkCtl\ElevationBroker\nonces.json") { throw "ABORT: Existing nonce store found; do not overwrite." }
```

---

## 3. Protected Deployment, Dependency Verification & Nonce-Store Initialization (Elevated Admin PowerShell)

Set `$CandidateRoot` to the verified retained candidate path (`E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Path_Correction`):

```powershell
$CandidateRoot = "E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Path_Correction"

# 1. Create protected directories and stamp explicit mission-ownership markers
New-Item -ItemType Directory -Path "C:\Program Files\WorkCtl\ElevationBroker" -Force | Out-Null
New-Item -ItemType Directory -Path "C:\Program Files\WorkCtl\Qualification" -Force | Out-Null
Set-Content -Path "C:\Program Files\WorkCtl\ElevationBroker\.workctl_sc4_qual_owner" -Value "WORKCTL_R83_SC4_OPERATOR_QUALIFICATION"
Set-Content -Path "C:\Program Files\WorkCtl\Qualification\.workctl_sc4_qual_owner" -Value "WORKCTL_R83_SC4_OPERATOR_QUALIFICATION"

# 2. Copy complete broker and disposable-service runtime dependencies
Copy-Item -Path "$CandidateRoot\elevation_broker\*" -Destination "C:\Program Files\WorkCtl\ElevationBroker\" -Force
Copy-Item -Path "$CandidateRoot\qual_disposable_svc\*" -Destination "C:\Program Files\WorkCtl\Qualification\" -Force

# 3. Verify complete dependency hashes against retained_candidate_manifest.json and confirm zero reparse points
Get-FileHash "C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe" -Algorithm SHA256
Get-FileHash "C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.dll" -Algorithm SHA256
Get-FileHash "C:\Program Files\WorkCtl\ElevationBroker\workctl-next.dll" -Algorithm SHA256
Get-FileHash "C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe" -Algorithm SHA256
Get-Item "C:\Program Files\WorkCtl\ElevationBroker","C:\Program Files\WorkCtl\Qualification" | Select-Object FullName, Attributes
icacls "C:\Program Files\WorkCtl\ElevationBroker"
icacls "C:\Program Files\WorkCtl\Qualification"

# 4. Explicitly initialize the protected nonce store (OG-07)
& "C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe" --init-nonce-store
if ($LASTEXITCODE -ne 0) { throw "ABORT: Nonce store initialization failed ($LASTEXITCODE)." }
icacls "C:\ProgramData\WorkCtl\ElevationBroker\nonces.json"

# 5. Register QualDisposableTestSvc with explicit least-privilege account & zero arguments (OG-03)
sc.exe create QualDisposableTestSvc binPath= "C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe" start= demand obj= "NT AUTHORITY\LocalService" type= own
sc.exe qc QualDisposableTestSvc
```

Confirm `sc.exe qc QualDisposableTestSvc` shows:
- `TYPE : 10 WIN32_OWN_PROCESS`
- `START_TYPE : 3 DEMAND_START`
- `BINARY_PATH_NAME : C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe` (exact path, zero arguments)
- `SERVICE_START_NAME : NT AUTHORITY\LocalService`
- `DEPENDENCIES :` (empty)

---

## 4. Exact Production CLI Qualification Sequence (Non-Elevated Standard Shell)

Run from a **standard (non-elevated)** shell using the frozen CLI (`$Cli = "$CandidateRoot\cli\workctl-next.dll"`):

1. **Start Disposable Service (UAC + Elevated Trusted Confirmation):**
   ```powershell
   dotnet $Cli svc start QualDisposableTestSvc --execute --qualify-disposable-service --json
   sc.exe query QualDisposableTestSvc
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue
   ```
   - Expected: Windows UAC prompt (`ShellExecuteExW("runas")`) -> Approve -> Elevated Win32 confirmation dialog (`Win32TrustedElevatedConfirmationProvider`, bounded <= 45s) -> Approve -> JSON `ok: true`, `status: "VERIFIED_DESIRED_STATE"`, `exitVerified: true`, CLI exit code `0`.
   - Independent SCM verification: `sc.exe query QualDisposableTestSvc` shows `STATE : 4 RUNNING`.
   - Broker exit verification: `Get-Process -Name "WorkCtl.ElevationBroker"` returns empty.

2. **Restart Disposable Service (Stop -> Post-Stop Identity Revalidation -> Start):**
   ```powershell
   dotnet $Cli svc restart QualDisposableTestSvc --execute --qualify-disposable-service --json
   sc.exe query QualDisposableTestSvc
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue
   ```
   - Expected: UAC -> Approve -> Elevated confirmation -> Approve -> Stop verified -> Post-stop revalidation of exact executable SHA-256 & service config -> Start verified -> JSON `ok: true`, `status: "VERIFIED_DESIRED_STATE"`, `exitVerified: true`, CLI exit code `0`, `STATE : 4 RUNNING`, zero residual broker processes.

3. **Stop Disposable Service:**
   ```powershell
   dotnet $Cli svc stop QualDisposableTestSvc --execute --qualify-disposable-service --json
   sc.exe query QualDisposableTestSvc
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue
   ```
   - Expected: UAC -> Approve -> Elevated confirmation -> Approve -> JSON `ok: true`, `status: "VERIFIED_DESIRED_STATE"`, `exitVerified: true`, CLI exit code `0`, `STATE : 1 STOPPED`, zero residual broker processes.

---

## 5. Mandatory Operator Negative Controls (Non-Elevated Standard Shell)

1. **UAC Cancellation:** Run `dotnet $Cli svc start QualDisposableTestSvc --execute --qualify-disposable-service --json` and click **No** on UAC -> non-zero exit code, `CANCELLED_BEFORE_AUTHORIZATION`, `sc.exe query QualDisposableTestSvc` remains `STOPPED`.
2. **Elevated Confirmation Denial/Cancellation:** Approve UAC, click **No/Cancel** on the elevated broker dialog -> non-zero exit code, `ELEVATED_CONFIRMATION_DENIED` / `CANCELLED`, `sc.exe query QualDisposableTestSvc` remains `STOPPED`, zero residual broker processes.
3. **General Production Path Blocked (`OG-01`):** Run `dotnet $Cli svc start QualDisposableTestSvc --execute --json` (omitting `--qualify-disposable-service`) -> blocked (`POLICY_BLOCKED` / `BLOCKED`), zero UAC, zero service mutation.
4. **Unapproved Target Rejected (`OG-04`):** Run `dotnet $Cli svc start Spooler --execute --qualify-disposable-service --json` -> non-zero exit code (`2`), rejected before UAC.
5. **Replay Rejection (`OG-07`):** Verified by the persistent protected nonce store (`C:\ProgramData\WorkCtl\ElevationBroker\nonces.json`): confirm nonces from steps 1?3 are recorded on disk (`Get-Content` shows consumed entries, no reusable authorization material) and that removing or tampering with `nonces.json` causes subsequent runs to fail closed (`NONCE_STORE_MISSING_ESTABLISHED` / `NONCE_STORE_CORRUPTED`).

---

## 6. Ownership-Aware Post-Qualification Cleanup & Failure Recovery (Elevated Admin PowerShell)

**Never** recursively delete fixed `Program Files` paths without verifying the explicit mission-ownership marker first:

```powershell
# 1. Stop and delete ONLY QualDisposableTestSvc after verifying its binary path
$qc = sc.exe qc QualDisposableTestSvc | Out-String
if ($qc -match "C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc\.exe") {
    sc.exe stop QualDisposableTestSvc | Out-Null
    Start-Sleep -Seconds 2
    sc.exe delete QualDisposableTestSvc
}
sc.exe query QualDisposableTestSvc   # Must return error 1060

# 2. Ownership-aware removal of qualification directories (only if marker matches verbatim)
foreach ($dir in @("C:\Program Files\WorkCtl\Qualification", "C:\Program Files\WorkCtl\ElevationBroker")) {
    $marker = Join-Path $dir ".workctl_sc4_qual_owner"
    if ((Test-Path $marker) -and ((Get-Content $marker -Raw).Trim() -eq "WORKCTL_R83_SC4_OPERATOR_QUALIFICATION")) {
        Remove-Item -LiteralPath $dir -Recurse -Force
    } else {
        Write-Warning "SKIPPED cleanup of $dir (missing or mismatched mission ownership marker)."
    }
}

# 3. Verify zero residual broker or disposable-service processes
Get-Process -Name "WorkCtl.ElevationBroker","QualDisposableTestSvc" -ErrorAction SilentlyContinue
```

### Failure Recovery
- **Broker process fails to exit (`BROKER_EXIT_UNVERIFIED`):** Inspect `Get-Process WorkCtl.ElevationBroker`, record PID and command line, terminate only the verified mission-owned PID (`Stop-Process -Id <pid>`), and record the failure before re-attempting.
- **Partial restart failure (`PARTIAL_RESTART_FAILED`):** Inspect `sc.exe query QualDisposableTestSvc` and `sc.exe qc QualDisposableTestSvc`; do not force-start if config drift occurred?teardown via Section 6 instead.
- **Corrupted or locked nonce store:** Do not delete an existing production nonce store; inspect permissions (`icacls`) and audit logs before re-initializing a clean qualification store.
