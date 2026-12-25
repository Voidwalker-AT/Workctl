# WorkCtl R8.3 SC.4 ? Operator-Supervised Live Elevation Qualification Runbook

**Authoritative Scope:** Narrowly restricted live operator qualification of `WorkCtl.ElevationBroker.exe` against the single disposable service `QualDisposableTestSvc` (`NT AUTHORITY\LocalService`, `Manual`/`Demand` start).
**Safety Contract:** Do NOT execute Stages B?G unattended. The human operator must execute each stage interactively and retain explicit control over every UAC prompt and elevated confirmation dialog. Ordinary production privileged execution remains blocked until live operator qualification is completed and separately authorized.

## Authoritative Resource Identities (PF-01)
All identities below are derived directly from production contracts (`BrokerProtocolConstants` and `BrokerNonceStore.GetProtectedProductionStorePath()`):
- **Qualification Service Name:** `QualDisposableTestSvc` (never `WorkCtlQualDisposableTestSvc`)
- **Service Account / Start Type:** `NT AUTHORITY\LocalService` / `Manual` (`demand`)
- **Protected Broker Directory:** `C:\Program Files\WorkCtl\ElevationBroker`
- **Protected Broker Executable:** `C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe`
- **Trusted Fixture Manifest:** `C:\Program Files\WorkCtl\ElevationBroker\qualification_fixture_manifest.json`
- **Protected Qualification Directory:** `C:\Program Files\WorkCtl\Qualification`
- **Protected Qualification Executable:** `C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe`
- **Protected Nonce Directory:** `C:\ProgramData\WorkCtl\ElevationBroker`
- **Authoritative Nonce Store File:** `C:\ProgramData\WorkCtl\ElevationBroker\broker_nonces.json` (never `nonces.json`)
- **Per-Run Ownership Ledger Directory:** `C:\ProgramData\WorkCtl\QualificationRuns`

## Runtime Dependency Closure (PF-06)
Inspection of `QualDisposableTestSvc.deps.json` and `QualDisposableTestSvc.runtimeconfig.json` confirms:
- **App-local dependency closure (4 files, zero third-party DLLs):** `QualDisposableTestSvc.exe`, `QualDisposableTestSvc.dll`, `QualDisposableTestSvc.deps.json`, `QualDisposableTestSvc.runtimeconfig.json`.
- **Framework-dependent shared runtime requirement:** `Microsoft.NETCore.App` version `10.0.0` (`net10.0`) must be installed machine-wide under `C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.*` so `NT AUTHORITY\LocalService` can launch the service.

## Deadline & Unknown-Outcome Contract (OP-01 / PF-04 / PF-05)
- **Connect:** `10s` ? **Local Confirmation (monotonic):** `45s` ? **Native Operation Budget:** `20s` ? **Client Response Wait:** `70s` (clamped `<=115s`) ? **Exit Verification:** `10s`.
- Once request transmission begins (`TransmissionStarted`), any transport/flush error, timeout, or client cancellation without an authoritative broker response reports `OUTCOME_UNKNOWN` with **zero silent retries**. Inspect live SCM state before retrying.
- Any unexpected extra bytes sent on the single-request pipe during confirmation trigger immediate pre-dispatch cancellation (`IPC_PROTOCOL_VIOLATION_UNEXPECTED_DATA`).

---

## Stage A ? Read-Only Host & Candidate Preflight (Non-Elevated PowerShell)

Run this read-only preflight first. **STOP immediately** if any check fails or any collision is detected.

```powershell
$ErrorActionPreference = "Stop"

# 1. Initialize authoritative run variables (update $EvidenceZip and $CandidateRoot to the verified release paths)
$RunId            = "sc4-live-" + (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss") + "-" + ([Guid]::NewGuid().ToString("N").Substring(0,8))
$CandidateRoot    = "E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata"
$EvidenceZip      = "E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip"
$ExpectedZipSha   = "<VERIFY_OUTER_SHA256_FROM_RELEASE_HANDOFF>"
$ServiceName      = "QualDisposableTestSvc"
$BrokerDir        = "C:\Program Files\WorkCtl\ElevationBroker"
$QualDir          = "C:\Program Files\WorkCtl\Qualification"
$NonceDir         = "C:\ProgramData\WorkCtl\ElevationBroker"
$NonceFile        = Join-Path $NonceDir "broker_nonces.json"
$OwnershipDir     = "C:\ProgramData\WorkCtl\QualificationRuns"
$OwnershipLedger  = Join-Path $OwnershipDir "$RunId.ownership.json"
$CliExe           = Join-Path $CandidateRoot "cli\workctl-next.exe"

# 2. Verify machine-wide .NET 10.0 shared runtime for LocalService (PF-06)
$dotnet10 = Get-ChildItem "C:\Program Files\dotnet\shared\Microsoft.NETCore.App" -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "10.0.*" }
if (-not $dotnet10) { throw "STOP: Machine-wide Microsoft.NETCore.App 10.0.* runtime not found under C:\Program Files\dotnet." }

# 3. Verify sealed Evidence ZIP outer SHA-256 and extract trusted retained_candidate_manifest.json from sealed archive (PF-02)
$actualZipSha = (Get-FileHash -Algorithm SHA256 -Path $EvidenceZip).Hash.ToLowerInvariant()
if ($ExpectedZipSha -notlike "<*" -and $actualZipSha -ne $ExpectedZipSha.ToLowerInvariant()) {
    throw "STOP: Evidence ZIP SHA-256 mismatch ($actualZipSha != $ExpectedZipSha)."
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($EvidenceZip)
try {
    $entry = $zip.GetEntry("retained_candidate_manifest.json")
    if (-not $entry) { throw "STOP: retained_candidate_manifest.json missing from sealed Evidence ZIP." }
    $sr = New-Object System.IO.StreamReader($entry.Open())
    $manifestJson = $sr.ReadToEnd()
    $sr.Dispose()
} finally { $zip.Dispose() }
$candManifest = $manifestJson | ConvertFrom-Json

# 4. Verify candidate manifest file in $CandidateRoot matches sealed copy (never trust unverified writable copy)
$localManifestPath = Join-Path $CandidateRoot "retained_candidate_manifest.json"
if (-not (Test-Path $localManifestPath)) { throw "STOP: Missing $localManifestPath." }
$sealedManifestSha = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($manifestJson))).Replace("-","").ToLowerInvariant()
$localManifestSha  = (Get-FileHash -Algorithm SHA256 -Path $localManifestPath).Hash.ToLowerInvariant()
if ($localManifestSha -ne $sealedManifestSha) { throw "STOP: Local retained_candidate_manifest.json diverges from sealed archive." }

# 5. Verify EVERY runtime file hash in $CandidateRoot before any copy (PF-02)
foreach ($f in $candManifest.files) {
    $rel = if ($f.relative_path) { $f.relative_path } else { $f.path }
    $fp  = Join-Path $CandidateRoot ($rel -replace "/", "\")
    if (-not (Test-Path $fp)) { throw "STOP: Missing candidate file $fp" }
    if (((Get-Item $fp).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "STOP: Reparse point in candidate $fp" }
    $h = (Get-FileHash -Algorithm SHA256 -Path $fp).Hash.ToLowerInvariant()
    if ($h -ne $f.sha256.ToLowerInvariant()) { throw "STOP: Hash mismatch for $rel ($h != $($f.sha256))" }
}

# 6. Authoritative collision checks (PF-01)
& sc.exe query $ServiceName | Out-Null
if ($LASTEXITCODE -ne 1060) { throw "STOP: Service '$ServiceName' already exists or query failed (rc=$LASTEXITCODE)." }
foreach ($p in @($BrokerDir, $QualDir, $NonceFile, "$NonceFile.tmp", "$NonceFile.bak", "$NonceFile.lock")) {
    if (Test-Path $p) { throw "STOP: Pre-existing target collision detected at '$p'. Do not overwrite." }
}
if (Test-Path $OwnershipDir) {
    $priorLedgers = Get-ChildItem $OwnershipDir -Filter "*.ownership.json" -ErrorAction SilentlyContinue
    if ($priorLedgers) { throw "STOP: Prior qualification ownership ledger(s) found in $OwnershipDir. Resolve before continuing." }
}
Write-Host "STAGE A PREFLIGHT PASSED (RunId=$RunId, CandidateFiles=$($candManifest.files.Count), ZipSha=$actualZipSha)"
```

---

## Stage B ? Explicitly Authorized Protected Deployment (Elevated Administrator PowerShell)

Execute each sub-step interactively in an **Elevated Administrator PowerShell** session. Do NOT combine into an unattended script.

### B.1 ? Helper Functions & Pre-Mutation Ownership Ledger Initialization (PF-02 / PF-03)
```powershell
$ErrorActionPreference = "Stop"
function Test-ProtectedPathIntegrity([string]$TargetPath) {
    $cur = $TargetPath
    while ($cur -and (Test-Path $cur)) {
        $item = Get-Item -LiteralPath $cur -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "STOP: Reparse point detected on protected path or ancestor: $cur"
        }
        $acl = Get-Acl -LiteralPath $cur
        if ($acl.Owner -notmatch "^(BUILTIN\\Administrators|NT AUTHORITY\\SYSTEM|NT SERVICE\\TrustedInstaller)$") {
            throw "STOP: Unexpected owner '$($acl.Owner)' on '$cur'."
        }
        $badRules = $acl.Access | Where-Object {
            $_.AccessControlType -eq "Allow" -and
            $_.IdentityReference.Value -match "(Users|Everyone|Authenticated Users|INTERACTIVE)$" -and
            ($_.FileSystemRights -band ([Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::Modify -bor [Security.AccessControl.FileSystemRights]::FullControl -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor [Security.AccessControl.FileSystemRights]::ChangePermissions)) -ne 0
        }
        if ($badRules) { throw "STOP: Non-admin write/modify ACL detected on '$cur'." }
        $parent = Split-Path -Path $cur -Parent
        if ($parent -eq $cur) { break }
        $cur = $parent
    }
}

function Save-Ledger($LedgerObj, [string]$Path) {
    $LedgerObj.updatedUtc = (Get-Date).ToUniversalTime().ToString("O")
    $LedgerObj | ConvertTo-Json -Depth 6 | Set-Content -Path $Path -Encoding UTF8
}

# Create ownership ledger directory & harden ACLs BEFORE any other mutation
if (-not (Test-Path $OwnershipDir)) { New-Item -ItemType Directory -Path $OwnershipDir -Force | Out-Null }
& icacls $OwnershipDir /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "STOP: icacls failed on $OwnershipDir (rc=$LASTEXITCODE)." }
Test-ProtectedPathIntegrity $OwnershipDir

$ledger = [ordered]@{
    schemaVersion = "1.0"
    runId         = $RunId
    createdUtc    = (Get-Date).ToUniversalTime().ToString("O")
    updatedUtc    = (Get-Date).ToUniversalTime().ToString("O")
    resources     = [ordered]@{
        brokerDir       = [ordered]@{ path = $BrokerDir;       state = "Planned" }
        qualDir         = [ordered]@{ path = $QualDir;         state = "Planned" }
        nonceDir        = [ordered]@{ path = $NonceDir;        state = if (Test-Path $NonceDir) { "PreExistingUntouched" } else { "Planned" } }
        nonceStore      = [ordered]@{ path = $NonceFile;       state = "Planned" }
        fixtureManifest = [ordered]@{ path = (Join-Path $BrokerDir "qualification_fixture_manifest.json"); state = "Planned" }
        service         = [ordered]@{ name = $ServiceName;     state = "Planned"; expectedBinPath = """$(Join-Path $QualDir 'QualDisposableTestSvc.exe')""" }
    }
}
Save-Ledger $ledger $OwnershipLedger
Write-Host "Ownership ledger initialized BEFORE first mutation: $OwnershipLedger"
```

### B.2 ? Deploy Broker & Disposable Service, Harden ACLs, Reject Unexpected Files, Write Trusted Manifest (PF-02 / PF-03 / PF-06)
```powershell
# 1. Broker directory
$ledger.resources.brokerDir.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
New-Item -ItemType Directory -Path $BrokerDir -Force | Out-Null
& icacls $BrokerDir /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "Users:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE -ne 0) { $ledger.resources.brokerDir.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger; throw "STOP: icacls failed on $BrokerDir" }
Copy-Item -Path (Join-Path $CandidateRoot "elevation_broker\*") -Destination $BrokerDir -Force
$expectedBrokerFiles = @($candManifest.files | Where-Object { ($_.relative_path -or $_.path) -like "elevation_broker/*" } | ForEach-Object { Split-Path ($_.relative_path -or $_.path) -Leaf })
$actualBrokerFiles   = @(Get-ChildItem $BrokerDir -File | Select-Object -ExpandProperty Name)
if (($actualBrokerFiles | Where-Object { $_ -notin $expectedBrokerFiles }).Count -gt 0) { throw "STOP: Unexpected files in $BrokerDir" }
foreach ($f in ($candManifest.files | Where-Object { ($_.relative_path -or $_.path) -like "elevation_broker/*" })) {
    $leaf = Split-Path ($f.relative_path -or $f.path) -Leaf
    $dp = Join-Path $BrokerDir $leaf
    if ((Get-FileHash -Algorithm SHA256 -Path $dp).Hash.ToLowerInvariant() -ne $f.sha256.ToLowerInvariant()) { throw "STOP: Deployed broker hash mismatch: $leaf" }
}
Test-ProtectedPathIntegrity $BrokerDir
$ledger.resources.brokerDir.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger

# 2. Qualification service directory (complete 4-file closure)
$ledger.resources.qualDir.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
New-Item -ItemType Directory -Path $QualDir -Force | Out-Null
& icacls $QualDir /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT AUTHORITY\LocalService:(OI)(CI)RX" "Users:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE -ne 0) { $ledger.resources.qualDir.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger; throw "STOP: icacls failed on $QualDir" }
Copy-Item -Path (Join-Path $CandidateRoot "qual_disposable_svc\*") -Destination $QualDir -Force
$expectedQualFiles = @("QualDisposableTestSvc.exe","QualDisposableTestSvc.dll","QualDisposableTestSvc.deps.json","QualDisposableTestSvc.runtimeconfig.json")
$actualQualFiles   = @(Get-ChildItem $QualDir -File | Select-Object -ExpandProperty Name)
if (($actualQualFiles | Where-Object { $_ -notin $expectedQualFiles }).Count -gt 0) { throw "STOP: Unexpected files in $QualDir" }
$reqHashes = [ordered]@{}
foreach ($leaf in $expectedQualFiles) {
    $dp = Join-Path $QualDir $leaf
    if (-not (Test-Path $dp)) { throw "STOP: Missing deployed fixture file: $dp" }
    $reqHashes[$leaf] = (Get-FileHash -Algorithm SHA256 -Path $dp).Hash.ToLowerInvariant()
}
Test-ProtectedPathIntegrity $QualDir
$ledger.resources.qualDir.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger

# 3. Administrator-controlled qualification_fixture_manifest.json in protected broker directory
$QualExe = Join-Path $QualDir "QualDisposableTestSvc.exe"
$fixtureManifestPath = Join-Path $BrokerDir "qualification_fixture_manifest.json"
$ledger.resources.fixtureManifest.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
$fixtureManifest = [ordered]@{
    SchemaVersion = "1.0"
    CanonicalServiceName = $ServiceName
    CanonicalExecutablePath = $QualExe
    ExpectedExecutableSha256 = $reqHashes["QualDisposableTestSvc.exe"]
    RequiredServiceAccount = "NT AUTHORITY\LocalService"
    RequiredStartupType = "Manual"
    RequiredServiceType = "WIN32_OWN_PROCESS"
    RequiredLaunchProtection = "NONE"
    RequiredFilesSha256 = $reqHashes
}
$fixtureManifest | ConvertTo-Json -Depth 4 | Set-Content -Path $fixtureManifestPath -Encoding UTF8
Test-ProtectedPathIntegrity $fixtureManifestPath
$ledger.resources.fixtureManifest.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger

# 4. Harden C:\ProgramData\WorkCtl\ElevationBroker BEFORE --init-nonce-store (PF-01)
if ($ledger.resources.nonceDir.state -eq "Planned") {
    $ledger.resources.nonceDir.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
    New-Item -ItemType Directory -Path $NonceDir -Force | Out-Null
    & icacls $NonceDir /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" | Out-Null
    if ($LASTEXITCODE -ne 0) { $ledger.resources.nonceDir.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger; throw "STOP: icacls failed on $NonceDir" }
    Test-ProtectedPathIntegrity $NonceDir
    $ledger.resources.nonceDir.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger
}
$ledger.resources.nonceStore.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
$BrokerExe = Join-Path $BrokerDir "WorkCtl.ElevationBroker.exe"
& $BrokerExe --init-nonce-store
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $NonceFile)) { $ledger.resources.nonceStore.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger; throw "STOP: --init-nonce-store failed (rc=$LASTEXITCODE)." }
Test-ProtectedPathIntegrity $NonceFile
$ledger.resources.nonceStore.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger

# 5. Register disposable service with unambiguous double-quoted binPath and verify via structured CIM (zero regex)
$ledger.resources.service.state = "CreationAttempted"; Save-Ledger $ledger $OwnershipLedger
& sc.exe create $ServiceName binPath= "`"$QualExe`"" obj= "NT AUTHORITY\LocalService" start= demand DisplayName= "WorkCtl SC.4 Disposable Qualification Service"
if ($LASTEXITCODE -ne 0) { $ledger.resources.service.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger; throw "STOP: sc.exe create failed (rc=$LASTEXITCODE)." }
$svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'"
if (-not $svc -or $svc.PathName -ne "`"$QualExe`"" -or $svc.StartName -ne "NT AUTHORITY\LocalService" -or $svc.StartMode -ne "Manual") {
    $ledger.resources.service.state = "CreationFailed"; Save-Ledger $ledger $OwnershipLedger
    throw "STOP: Stored Win32_Service metadata mismatch: PathName='$($svc.PathName)', StartName='$($svc.StartName)', StartMode='$($svc.StartMode)'."
}
$ledger.resources.service.state = "CreationVerified"; Save-Ledger $ledger $OwnershipLedger
Write-Host "STAGE B DEPLOYMENT VERIFIED (Service=$ServiceName, PathName=$($svc.PathName), NonceStore=$NonceFile)"
```

---

## Stage C ? Standard-User Pre-Qualification Checks (Non-Elevated PowerShell)
```powershell
& $CliExe elevate doctor --json
if ($LASTEXITCODE -ne 0) { throw "STOP: elevate doctor failed (rc=$LASTEXITCODE)." }
& "C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe" --self-check
if ($LASTEXITCODE -ne 0) { throw "STOP: broker --self-check failed (rc=$LASTEXITCODE)." }
```
Verify JSON output reports `protectedDeploymentMetadataVerified: true`, `restrictedQualificationEligible: true`, `fixtureManifestLoaded: true`, `protectedNonceStorePath: "C:\\ProgramData\\WorkCtl\\ElevationBroker\\broker_nonces.json"`, and `generalProductionExecutionAuthorized: false`.

---

## Stage D ? Operator-Controlled UAC & Trusted Elevated Confirmation (Non-Elevated PowerShell)
Run each command individually. Approve the OS UAC prompt and inspect the broker-owned Win32 confirmation dialog (`Operation`, `Service Name`, `Binary Path`, `Service Account`, `Request ID`, `Expires (UTC)`) before clicking **Yes**:
```powershell
& $CliExe svc start   QualDisposableTestSvc --qualification-mode --execute --json
& $CliExe svc restart QualDisposableTestSvc --qualification-mode --execute --json
& $CliExe svc stop    QualDisposableTestSvc --qualification-mode --execute --json
```
Record whether each UAC prompt, elevated dialog display, approval click, and dialog window close occurred cleanly (closing `ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR`).

---

## Stage E ? Independent SCM State & Broker Exit Verification
After each Stage D command:
```powershell
Get-CimInstance -ClassName Win32_Service -Filter "Name='QualDisposableTestSvc'" | Select-Object Name,State,StartMode,StartName,PathName,ProcessId
& sc.exe queryex QualDisposableTestSvc
Get-Process -Name "WorkCtl.ElevationBroker" -ErrorAction SilentlyContinue
```
Confirm zero lingering `WorkCtl.ElevationBroker` processes after each operation.

---

## Stage F ? Live Negative Controls
1. **Unapproved service rejected before UAC (`rc=2`, `QUALIFICATION_SCOPE_VIOLATION`):**
   `& $CliExe svc start Spooler --qualification-mode --execute --json`
2. **General production mutation remains blocked (`mutated: false`, `elevationRequested: false`):**
   `& $CliExe svc start QualDisposableTestSvc --execute --json`
3. **Cancellation / Denial:** Run `svc start QualDisposableTestSvc --qualification-mode --execute --json`, approve UAC, click **No** (or press `Esc`) in the broker dialog ? confirm `ELEVATED_CONFIRMATION_DENIED` and `QualDisposableTestSvc` remains `Stopped`.
4. **Consumed-Nonce Audit vs. Replay Rejection:** Inspect `C:\ProgramData\WorkCtl\ElevationBroker\broker_nonces.json` (elevated read-only) to observe recorded consumed nonces; note that observing consumed entries is an audit check, whereas actual replay rejection is enforced by `BrokerNonceStore` rejecting any duplicate nonce with `NONCE_REPLAY_DETECTED`.

---

## Stage G ? Ownership-Aware Cleanup & Partial-Deployment Recovery (Elevated Administrator PowerShell)
Run this stage after Stage F **or** to recover from any interrupted Stage B failure. It verifies run ownership, service identity/configuration, process identity/creation time, executable identity, directory identity, and reparse-point containment, and **never** deletes pre-existing resources.

```powershell
$ErrorActionPreference = "Stop"
$ledger = Get-Content -Path $OwnershipLedger -Raw | ConvertFrom-Json

# 1. Service cleanup (only if owned by this run)
if ($ledger.resources.service.state -in @("CreationAttempted","CreationVerified","CreationFailed","CleanupPending")) {
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if ($svc) {
        if ($svc.PathName -ne $ledger.resources.service.expectedBinPath -or $svc.StartName -ne "NT AUTHORITY\LocalService") {
            $ledger.resources.service.state = "UnresolvedOwnership"; Save-Ledger $ledger $OwnershipLedger
            throw "STOP: Service '$ServiceName' config does not match run ownership; refusing to delete."
        }
        $ledger.resources.service.state = "CleanupPending"; Save-Ledger $ledger $OwnershipLedger
        if ($svc.State -ne "Stopped") {
            & sc.exe stop $ServiceName | Out-Null
            Start-Sleep -Seconds 3
            $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
            if ($svc -and $svc.State -ne "Stopped" -and $svc.ProcessId -gt 0) {
                $proc = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$($svc.ProcessId)" -ErrorAction SilentlyContinue
                if ($proc -and $proc.ExecutablePath -eq (Join-Path $QualDir "QualDisposableTestSvc.exe") -and $proc.CreationDate -ge [DateTime]::Parse($ledger.createdUtc)) {
                    Stop-Process -Id $svc.ProcessId -Force
                } else {
                    $ledger.resources.service.state = "UnresolvedOwnership"; Save-Ledger $ledger $OwnershipLedger
                    throw "STOP: Process identity/creation-time mismatch for service PID $($svc.ProcessId)."
                }
            }
        }
        & sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "STOP: sc.exe delete failed (rc=$LASTEXITCODE)." }
    }
    $ledger.resources.service.state = "CleanupVerified"; Save-Ledger $ledger $OwnershipLedger
}

# 2. Safe directory/file cleanup (verify non-reparse & run ownership; never delete PreExistingUntouched)
foreach ($key in @("nonceStore","nonceDir","qualDir","brokerDir")) {
    $res = $ledger.resources.$key
    if ($res.state -in @("CreationAttempted","CreationVerified","CreationFailed","CleanupPending")) {
        $p = $res.path
        if (Test-Path $p) {
            if (((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                $res.state = "UnresolvedOwnership"; Save-Ledger $ledger $OwnershipLedger
                throw "STOP: Refusing to remove reparse point at '$p'."
            }
            $res.state = "CleanupPending"; Save-Ledger $ledger $OwnershipLedger
            Remove-Item -LiteralPath $p -Recurse -Force
        }
        $res.state = "CleanupVerified"; Save-Ledger $ledger $OwnershipLedger
    }
}
Write-Host "STAGE G CLEANUP VERIFIED (Ledger=$OwnershipLedger)"
```

---

## Stage H ? Final Live Qualification Receipt
After Stage G completes, archive `$OwnershipLedger` and record a signed/hashed live qualification receipt JSON containing: `runId`, `candidateZipSha256`, `uacPromptObserved`, `elevatedDialogObserved`, `dialogLifecycleClosed`, `startVerified`, `restartVerified`, `stopVerified`, `negativeControlsVerified`, `cleanupVerified`, and `remainingBrokerProcesses == 0`.
