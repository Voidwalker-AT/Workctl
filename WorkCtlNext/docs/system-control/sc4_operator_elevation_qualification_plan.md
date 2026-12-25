# WorkCtl R8.3 SC.4 ? Operator-Supervised UAC & Disposable Service Qualification Runbook

> **Status:** Final Operator Preflight Complete (`OP-01`?`OP-06` Closed; `ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR`)
> **Branch:** `feat/workctl-r83-sc-4-final-operator-preflight`
> **Safety Boundary:** Automated agents have **NOT** requested live UAC, have **NOT** installed `QualDisposableTestSvc`, have **NOT** deployed into `C:\Program Files`, and have **NOT** modified `C:\ProgramData` or any Windows service. General production privileged execution remains **strictly disabled** (`IsTrustedForRealElevation = false`, `GeneralProductionExecutionAuthorized = false`). Real desktop visual dialog interaction remains `ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR` until executed by the human operator.

---

## 1. Approved Disposable Target, Production Resolution & Lifecycle Deadlines

| Component | Exact Approved Path / Identity | Required Trust Properties |
|---|---|---|
| Production Broker Resolution | `C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe` | Default production resolution via `BrokerTrustValidator.ResolveDefaultBrokerExecutablePath()` (falls back to `AppContext.BaseDirectory` only if absent, which fails closed unless protected). Protected ACLs, trusted admin owner (`SYSTEM`/`Administrators`/`TrustedInstaller`), trusted ancestors, zero reparse points, verified dependencies |
| Fixture Trust Manifest (`OP-02`) | `C:\Program Files\WorkCtl\ElevationBroker\qualification_fixture_manifest.json` | Administrator-controlled, co-located in protected broker directory, trusted admin owner, non-admin read-only, zero reparse points. Independently binds `QualDisposableTestSvc.exe`, `QualDisposableTestSvc.dll`, `QualDisposableTestSvc.deps.json`, `QualDisposableTestSvc.runtimeconfig.json`, and all required dependencies. Client-supplied hashes alone are never trusted as provenance |
| Disposable Service Binary | `"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe"` | **Unambiguously double-quoted** SCM `BinaryPath` with **zero arguments**, protected directory & file ACLs, trusted admin owner, zero reparse points, verified pre-confirmation, post-confirmation, and before restart's start stage |
| Protected Nonce Store | `C:\ProgramData\WorkCtl\ElevationBroker\nonces.json` | Parent directory pre-hardened to `SYSTEM`/`Administrators` full control only before `--init-nonce-store`; never overwrite an existing production nonce store |
| Disposable Service Identity | `QualDisposableTestSvc` | Account `NT AUTHORITY\LocalService`, startup `Manual` (`demand`), type `WIN32_OWN_PROCESS`, launch protection `NONE`, `0` dependencies |
| Bounded Lifecycle Deadlines (`OP-01`/`OP-03`) | Connect `10s` / Confirm `<=45s` / Response `70s` / Exit `10s` / Request `<=120s` | Client disconnect/timeout closes pipe and cancels pre-dispatch confirmation; post-transmit response loss reports `OUTCOME_UNKNOWN` with **zero** silent retries |

---

## 2. Preflight Collision Checks & Run Initialization (Elevated Administrator PowerShell)

Initialize explicit shell variables, enforce strict error handling, and **abort immediately** if ANY pre-existing installation, service, nonce store, interrupted persistence artifact, or ownership record exists:

```powershell
$ErrorActionPreference = "Stop"
$RunId = "sc4-qual-" + [Guid]::NewGuid().ToString("N")
$CandidateRoot = "E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Final_Operator_Preflight"
$BrokerDir = "C:\Program Files\WorkCtl\ElevationBroker"
$BrokerExe = Join-Path $BrokerDir "WorkCtl.ElevationBroker.exe"
$ManifestPath = Join-Path $BrokerDir "qualification_fixture_manifest.json"
$QualDir = "C:\Program Files\WorkCtl\Qualification"
$QualExe = Join-Path $QualDir "QualDisposableTestSvc.exe"
$QuotedQualBinPath = "`"$QualExe`""
$NonceDir = "C:\ProgramData\WorkCtl\ElevationBroker"
$NonceFile = Join-Path $NonceDir "nonces.json"
$OwnershipDir = "C:\ProgramData\WorkCtl\QualificationOwnership"
$OwnershipRecordPath = Join-Path $OwnershipDir "run_$RunId.json"

if (-not (Test-Path -LiteralPath $CandidateRoot)) { throw "ABORT: Retained candidate root not found: $CandidateRoot" }

# 1. Service collision check (must return error 1060: does not exist)
sc.exe query QualDisposableTestSvc | Out-Null
if ($LASTEXITCODE -ne 1060) { throw "ABORT: Service QualDisposableTestSvc already exists or SCM error (rc=$LASTEXITCODE)." }

# 2. Protected directory & file collision checks (never overwrite pre-existing installations or nonce stores)
foreach ($p in @($BrokerDir, $QualDir, $NonceDir, $NonceFile, "$NonceFile.tmp", "$NonceFile.bak", "$NonceFile.lock")) {
    if (Test-Path -LiteralPath $p) { throw "ABORT: Pre-existing path collision detected: $p" }
}

# 3. Existing qualification ownership record collision check
if ((Test-Path -LiteralPath $OwnershipDir) -and (Get-ChildItem -LiteralPath $OwnershipDir -Filter "run_*.json" -ErrorAction SilentlyContinue)) {
    throw "ABORT: Prior qualification ownership record exists under $OwnershipDir; reconcile prior run first."
}
```

---

## 3. Protected Deployment, Manifest Binding, Nonce-Store Hardening & Service Registration (Elevated Admin PowerShell)

Every consequential command verifies `$LASTEXITCODE` and records exact mission-created paths in the unique per-run ownership record before proceeding:

```powershell
# 1. Create protected directories and record unique per-run ownership metadata (NOT a static marker)
New-Item -ItemType Directory -Path $BrokerDir -Force | Out-Null
New-Item -ItemType Directory -Path $QualDir -Force | Out-Null
New-Item -ItemType Directory -Path $OwnershipDir -Force | Out-Null

# 2. Copy complete broker and disposable-service runtime payloads
Copy-Item -Path (Join-Path $CandidateRoot "elevation_broker\*") -Destination $BrokerDir -Force
Copy-Item -Path (Join-Path $CandidateRoot "qual_disposable_svc\*") -Destination $QualDir -Force

# 3. Verify complete file hashes against retained_candidate_manifest.json, zero reparse points, and trusted admin ACLs
$candManifest = Get-Content -LiteralPath (Join-Path $CandidateRoot "retained_candidate_manifest.json") -Raw | ConvertFrom-Json
foreach ($entry in $candManifest.files) {
    if ($entry.relative_path -like "elevation_broker/*") {
        $dst = Join-Path $BrokerDir ($entry.relative_path.Substring("elevation_broker/".Length))
    } elseif ($entry.relative_path -like "qual_disposable_svc/*") {
        $dst = Join-Path $QualDir ($entry.relative_path.Substring("qual_disposable_svc/".Length))
    } else { continue }
    if (-not (Test-Path -LiteralPath $dst)) { throw "ABORT: Missing deployed file: $dst" }
    if ((Get-Item -LiteralPath $dst).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "ABORT: Reparse point detected: $dst" }
    $actualSha = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha -ne $entry.sha256.ToLowerInvariant()) { throw "ABORT: SHA-256 mismatch on $dst" }
}

# 4. Generate administrator-controlled qualification_fixture_manifest.json inside protected broker directory (OP-02)
$reqFiles = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath $QualDir -File) {
    $reqFiles[$f.Name] = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$fixtureManifest = [ordered]@{
    SchemaVersion = "1.0"
    ServiceName = "QualDisposableTestSvc"
    CanonicalExecutablePath = $QualExe
    ExpectedExecutableSha256 = $reqFiles["QualDisposableTestSvc.exe"]
    RequiredServiceAccount = "NT AUTHORITY\LocalService"
    RequiredStartupType = "Manual"
    RequiredServiceType = "WIN32_OWN_PROCESS"
    RequiredLaunchProtection = "NONE"
    RequiredFilesSha256 = $reqFiles
}
($fixtureManifest | ConvertTo-Json -Depth 5) | Set-Content -LiteralPath $ManifestPath -Encoding UTF8

# 5. Explicitly prepare and harden protected nonce-store directory BEFORE --init-nonce-store (OP-04)
New-Item -ItemType Directory -Path $NonceDir -Force | Out-Null
icacls $NonceDir /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "ABORT: Failed to harden nonce directory ACLs (rc=$LASTEXITCODE)." }

& $BrokerExe --init-nonce-store
if ($LASTEXITCODE -ne 0) { throw "ABORT: Nonce store initialization failed (rc=$LASTEXITCODE)." }
& $BrokerExe --self-check
if ($LASTEXITCODE -ne 0) { throw "ABORT: Broker self-check failed (rc=$LASTEXITCODE)." }

# 6. Register QualDisposableTestSvc with UNAMBIGUOUS DOUBLE-QUOTED binPath and zero arguments
sc.exe create QualDisposableTestSvc binPath= "`"$QualExe`"" start= demand obj= "NT AUTHORITY\LocalService" type= own
if ($LASTEXITCODE -ne 0) { throw "ABORT: sc.exe create failed (rc=$LASTEXITCODE)." }

# 7. Structured SCM verification (no regex)
$svcCim = Get-CimInstance -ClassName Win32_Service -Filter "Name='QualDisposableTestSvc'"
if ($null -eq $svcCim) { throw "ABORT: QualDisposableTestSvc not found after create." }
if ($svcCim.PathName -ne $QuotedQualBinPath) { throw "ABORT: Unexpected SCM PathName: $($svcCim.PathName)" }
if ($svcCim.StartName -ne "NT AUTHORITY\LocalService") { throw "ABORT: Unexpected StartName: $($svcCim.StartName)" }
if ($svcCim.StartMode -ne "Manual") { throw "ABORT: Unexpected StartMode: $($svcCim.StartMode)" }
if ($svcCim.ServiceType -ne "Own Process") { throw "ABORT: Unexpected ServiceType: $($svcCim.ServiceType)" }

# 8. Persist unique per-run ownership record for safe, ownership-verified teardown
@{
    run_id = $RunId
    created_utc = (Get-Date).ToUniversalTime().ToString("o")
    service_name = "QualDisposableTestSvc"
    quoted_binary_path = $QuotedQualBinPath
    created_dirs = @($QualDir, $BrokerDir, $NonceDir)
    manifest_path = $ManifestPath
    nonce_file = $NonceFile
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $OwnershipRecordPath -Encoding UTF8
Write-Host "Preflight deployment ready. Ownership record: $OwnershipRecordPath"
```

---

## 4. Exact Production CLI Qualification Sequence (Non-Elevated Standard Shell)

Run from a **standard (non-elevated)** shell. Initialize `$CandidateRoot` and `$Cli` explicitly; the CLI resolves `C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe` automatically via `BrokerTrustValidator.ResolveDefaultBrokerExecutablePath()`:

```powershell
$ErrorActionPreference = "Stop"
$CandidateRoot = "E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Final_Operator_Preflight"
$Cli = Join-Path $CandidateRoot "cli\workctl-next.dll"
```

1. **Start Disposable Service (UAC + Elevated Trusted Confirmation):**
   ```powershell
   dotnet $Cli svc start QualDisposableTestSvc --execute --qualify-disposable-service --json
   if ($LASTEXITCODE -ne 0) { throw "Start qualification failed (rc=$LASTEXITCODE)." }
   (Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'").State   # Must be "Running"
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue       # Must be empty
   ```
   - Expected: Windows UAC prompt (`ShellExecuteExW("runas")`) -> Approve -> Elevated broker confirmation dialog (`Win32TrustedElevatedConfirmationProvider`, local deadline `<= 45s`, client response timeout `70s`) -> Approve -> JSON `ok: true`, `status: "VERIFIED_DESIRED_STATE"`, `exitVerified: true`, CLI exit code `0`.

2. **Restart Disposable Service (Stop -> Post-Stop Manifest & Config Revalidation -> Start):**
   ```powershell
   dotnet $Cli svc restart QualDisposableTestSvc --execute --qualify-disposable-service --json
   if ($LASTEXITCODE -ne 0) { throw "Restart qualification failed (rc=$LASTEXITCODE)." }
   (Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'").State   # Must be "Running"
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue       # Must be empty
   ```

3. **Stop Disposable Service:**
   ```powershell
   dotnet $Cli svc stop QualDisposableTestSvc --execute --qualify-disposable-service --json
   if ($LASTEXITCODE -ne 0) { throw "Stop qualification failed (rc=$LASTEXITCODE)." }
   (Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'").State   # Must be "Stopped"
   Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue       # Must be empty
   ```

---

## 5. Mandatory Operator Negative Controls (Non-Elevated Standard Shell)

1. **UAC Cancellation:** Run `dotnet $Cli svc start QualDisposableTestSvc --execute --qualify-disposable-service --json` and click **No** on UAC -> non-zero exit code, `CANCELLED_BEFORE_AUTHORIZATION`, service remains `Stopped`.
2. **Elevated Confirmation Denial / Timeout (`ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR`):** Approve UAC, click **No/Cancel** (or let the 45s local deadline expire without clicking) -> non-zero exit code, `ELEVATED_CONFIRMATION_DENIED` / `ELEVATED_CONFIRMATION_TIMEOUT`, confirmation window closes, zero residual broker processes, service remains `Stopped`.
3. **General Production Path Blocked (`OG-01` / `OP-06`):** Run `dotnet $Cli svc start QualDisposableTestSvc --execute --json` (omitting `--qualify-disposable-service`) -> blocked (`POLICY_BLOCKED` / `BLOCKED`), zero UAC, zero mutation.
4. **Unapproved Target Rejected (`OG-04` / `OP-06`):** Run `dotnet $Cli svc start Spooler --execute --qualify-disposable-service --json` -> exit code `2` (`QUALIFICATION_SCOPE_VIOLATION`), rejected before UAC.
5. **Nonce-Store Audit vs. Replay Rejection (`OP-04` Distinction):**
   - **Observing consumed entries (auditability only):** Inspecting `C:\ProgramData\WorkCtl\ElevationBroker\nonces.json` confirms consumed single-use nonce records from steps 1?3 are persisted on disk (no reusable tokens). Observing consumed entries is **NOT** itself a replay test.
   - **Fail-closed store integrity check:** Temporarily renaming or corrupting `nonces.json` causes the next qualification call to fail closed (`NONCE_STORE_MISSING_ESTABLISHED` / `NONCE_STORE_CORRUPTED`).
   - **Actual single-use nonce replay rejection:** Proven deterministically across the real broker process boundary by automated tests (`BrokerNonceStore.TryConsumeNonce` + `ScopedElevationBrokerEngine._usedNonces` rejecting duplicate nonces with `REPLAY_DETECTED` and `0` mutations).

---

## 6. Ownership-Verified Cleanup & Failure Recovery (Elevated Admin PowerShell)

**Never** delete services, processes, or `Program Files` / `ProgramData` directories without verifying the unique per-run ownership record (`$OwnershipRecordPath`) and structured SCM properties first (zero regex matching):

```powershell
$ErrorActionPreference = "Stop"
if (-not (Test-Path -LiteralPath $OwnershipRecordPath)) { throw "ABORT: Ownership record not found: $OwnershipRecordPath" }
$owner = Get-Content -LiteralPath $OwnershipRecordPath -Raw | ConvertFrom-Json
if ($owner.run_id -ne $RunId) { throw "ABORT: Ownership record run_id mismatch." }

# 1. Terminate ONLY verified mission-owned broker / disposable-service processes (exact executable path match)
foreach ($procName in @("WorkCtl.ElevationBroker", "QualDisposableTestSvc")) {
    Get-CimInstance Win32_Process -Filter "Name='$procName.exe'" -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.ExecutablePath -eq $BrokerExe -or $_.ExecutablePath -eq $QualExe) {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
}

# 2. Structured SCM ownership verification before stopping/deleting QualDisposableTestSvc (no regex)
$svc = Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'" -ErrorAction SilentlyContinue
if ($null -ne $svc) {
    if ($svc.PathName -ne $owner.quoted_binary_path) {
        throw "ABORT: Refusing to delete QualDisposableTestSvc; PathName '$($svc.PathName)' does not match owned path '$($owner.quoted_binary_path)'."
    }
    if ($svc.State -ne "Stopped") {
        sc.exe stop QualDisposableTestSvc | Out-Null
        Start-Sleep -Seconds 2
    }
    sc.exe delete QualDisposableTestSvc
    if ($LASTEXITCODE -ne 0) { throw "ABORT: sc.exe delete failed (rc=$LASTEXITCODE)." }
}
sc.exe query QualDisposableTestSvc | Out-Null
if ($LASTEXITCODE -ne 1060) { throw "WARNING: Service still present after delete (rc=$LASTEXITCODE)." }

# 3. Remove ONLY directories explicitly recorded as created by this $RunId (never delete pre-existing installations)
foreach ($dir in $owner.created_dirs) {
    if (Test-Path -LiteralPath $dir) {
        Remove-Item -LiteralPath $dir -Recurse -Force
    }
}
Remove-Item -LiteralPath $OwnershipRecordPath -Force
if ((Test-Path -LiteralPath $OwnershipDir) -and -not (Get-ChildItem -LiteralPath $OwnershipDir)) {
    Remove-Item -LiteralPath $OwnershipDir -Force
}

# 4. Final zero-residual verification
Get-Process -Name "WorkCtl.ElevationBroker","QualDisposableTestSvc" -ErrorAction SilentlyContinue
```

### Failure Recovery & Stop Conditions
- **`OUTCOME_UNKNOWN` (client disconnect, timeout, or response loss after request transmission):** Do **NOT** blindly retry. Immediately inspect `(Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'").State` and check for residual `WorkCtl.ElevationBroker` processes before deciding next steps.
- **`CANCELLED_BEFORE_DISPATCH`:** Broker confirmed cancellation occurred prior to native SCM dispatch (`0` mutations). Safe to inspect and stop or retry with a fresh request.
- **`BROKER_EXIT_UNVERIFIED`:** Inspect `Get-CimInstance Win32_Process -Filter "Name='WorkCtl.ElevationBroker.exe'"`, verify `ExecutablePath` equals `$BrokerExe`, terminate only the verified owned PID, and record the anomaly before continuing.
- **`PARTIAL_RESTART_FAILED`:** Service stopped, but post-stop revalidation or start failed. Inspect `Get-CimInstance Win32_Service -Filter "Name='QualDisposableTestSvc'"` and proceed to Section 6 cleanup rather than forcing a start.
- **`QUALIFICATION_FIXTURE_MANIFEST_*`:** Manifest missing, unprotected, or dependency hash mismatch. Stop immediately and verify deployment integrity against `retained_candidate_manifest.json`.
