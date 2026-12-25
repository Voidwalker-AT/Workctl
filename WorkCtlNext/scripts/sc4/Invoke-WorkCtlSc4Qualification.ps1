<#
.SYNOPSIS
  WorkCtl R8.3 SC.4 Executable Operator Qualification Tooling.
.DESCRIPTION
  Single entry point for read-only preflight, non-privileged deployment rehearsal,
  explicitly human-invoked protected deployment, verification, state inspection,
  receipt collection, cleanup, and interrupted-run recovery.
  Default stage is Help (read-only). No unattended execute-everything mode.
  No automatic UAC elevation or broker confirmation approval.
#>
[CmdletBinding()]
param(
    [ValidateSet('Help','Preflight','Rehearse','PrepareDeployment','VerifyDeployment','InspectQualificationState','CollectReceipt','Cleanup','Recover')]
    [string]$Stage = 'Help',

    [string]$CandidateRoot = '',
    [string]$EvidenceZipPath = '',
    [string]$ExpectedEvidenceZipSha256 = '',
    [string]$RunContextPath = '',
    [string]$RehearsalScratchRoot = '',
    [string]$ReceiptOutputPath = '',
    [switch]$ConfirmPrivilegedAction,

    # Rehearsal-only controlled fault-injection hooks (strictly rejected outside RehearsalScratchRoot)
    [ValidateSet('None','CopyInterrupt','LedgerWriteInterrupt','ModifyDeployedExe','ModifyDeployedDll','ServiceCreateFail','CleanupInterrupt','ServiceDeletePending')]
    [string]$RehearsalFault = 'None'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$modulePath = Join-Path $PSScriptRoot 'Sc4Qualification.Common.psm1'
Import-Module -Name $modulePath -Force -DisableNameChecking

$auth = Get-Sc4AuthoritativeConstants

function Write-Sc4Result {
    param([Parameter(Mandatory)][hashtable]$Payload, [int]$ExitCode = 0)
    $Payload['ExitCode'] = $ExitCode
    $Payload['TimestampUtc'] = (Get-Date).ToUniversalTime().ToString('o')
    $Payload | ConvertTo-Json -Depth 12
    exit $ExitCode
}

function Resolve-Sc4TargetLayout {
    param([string]$ScratchRoot, [string]$RunId)
    if ([string]::IsNullOrWhiteSpace($ScratchRoot)) {
        return [ordered]@{
            Mode                  = 'Production'
            ContainmentRoot       = ''
            BrokerDir             = $auth.BrokerDir
            QualDir               = $auth.QualDir
            NonceDir              = $auth.NonceDir
            NonceFile             = $auth.NonceFile
            OwnershipDir          = $auth.OwnershipDir
            OwnershipLedgerPath   = Join-Path $auth.OwnershipDir "$RunId.ownership.json"
            SimulatedScmStatePath = ''
        }
    }
    $root = [IO.Path]::GetFullPath($ScratchRoot)
    return [ordered]@{
        Mode                  = 'Rehearsal'
        ContainmentRoot       = $root
        BrokerDir             = Join-Path $root 'ProgramFiles\WorkCtl\ElevationBroker'
        QualDir               = Join-Path $root 'ProgramFiles\WorkCtl\Qualification'
        NonceDir              = Join-Path $root 'ProgramData\WorkCtl\ElevationBroker'
        NonceFile             = Join-Path $root 'ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'
        OwnershipDir          = Join-Path $root 'ProgramData\WorkCtl\QualificationRuns'
        OwnershipLedgerPath   = Join-Path $root "ProgramData\WorkCtl\QualificationRuns\$RunId.ownership.json"
        SimulatedScmStatePath = Join-Path $root 'SimulatedScm\QualDisposableTestSvc.scm.json'
    }
}

function Assert-Sc4RehearsalOnlyFault {
    if ($RehearsalFault -ne 'None' -and [string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) {
        Stop-Sc4WithError -Code 'FAULT_INJECTION_PRODUCTION_FORBIDDEN' -Message 'RehearsalFault is strictly forbidden outside -RehearsalScratchRoot.'
    }
}

try {
    Assert-Sc4RehearsalOnlyFault

    if ($Stage -eq 'Help') {
        $helpObj = [ordered]@{
            Stage = 'Help'; Status = 'OK'; ReadOnly = $true
            SupportedStages = @('Help','Preflight','Rehearse','PrepareDeployment','VerifyDeployment','InspectQualificationState','CollectReceipt','Cleanup','Recover')
            AuthoritativeTargets = $auth
            Usage = [ordered]@{
                Preflight = 'pwsh -NoProfile -File Invoke-WorkCtlSc4Qualification.ps1 -Stage Preflight -CandidateRoot <dir> -EvidenceZipPath <zip> -ExpectedEvidenceZipSha256 <64hex>'
                Rehearse  = 'pwsh -NoProfile -File Invoke-WorkCtlSc4Qualification.ps1 -Stage Rehearse -CandidateRoot <dir> -EvidenceZipPath <zip> -ExpectedEvidenceZipSha256 <64hex> -RehearsalScratchRoot <scratch>'
                PrepareDeployment = 'Elevated Admin ONLY: ... -Stage PrepareDeployment -CandidateRoot <dir> -EvidenceZipPath <zip> -ExpectedEvidenceZipSha256 <64hex> -RunContextPath <ctx.json> -ConfirmPrivilegedAction'
            }
            SafetyContract = 'Default invocation is read-only Help. No unattended execute-everything mode. No automatic UAC elevation or confirmation approval.'
        }
        Write-Sc4Result -Payload $helpObj -ExitCode 0
    }

    if ($Stage -eq 'Preflight') {
        $sealed = Read-Sc4SealedManifest -EvidenceZipPath $EvidenceZipPath -ExpectedEvidenceZipSha256 $ExpectedEvidenceZipSha256 -CandidateRoot $CandidateRoot
        $inv = Test-Sc4CandidateInventory -SealedManifest $sealed

        $dotnet10 = @(Get-ChildItem -LiteralPath 'C:\Program Files\dotnet\shared\Microsoft.NETCore.App' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '10.0.*' })
        if ($dotnet10.Count -eq 0) {
            Stop-Sc4WithError -Code 'DOTNET10_RUNTIME_MISSING' -Message 'Machine-wide Microsoft.NETCore.App 10.0.* runtime not found under C:\Program Files\dotnet.'
        }

        $runId = 'sc4-preflight-' + (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + '-' + ([Guid]::NewGuid().ToString('N').Substring(0,8))
        $layout = Resolve-Sc4TargetLayout -ScratchRoot $RehearsalScratchRoot -RunId $runId

        $svcSt = Get-Sc4ServiceState -Mode $layout.Mode -ServiceName $auth.ServiceName -SimulatedScmStatePath $layout.SimulatedScmStatePath
        if ($svcSt.Exists) {
            Stop-Sc4WithError -Code 'TARGET_SERVICE_COLLISION' -Message "Qualification service '$($auth.ServiceName)' already exists."
        }
        foreach ($p in @($layout.BrokerDir, $layout.QualDir, $layout.NonceFile, "$($layout.NonceFile).tmp", "$($layout.NonceFile).bak", "$($layout.NonceFile).lock")) {
            if (Test-Path -LiteralPath $p) {
                Stop-Sc4WithError -Code 'TARGET_PATH_COLLISION' -Message "Pre-existing target collision detected at '$p'. Refusing to overwrite."
            }
        }
        if (Test-Path -LiteralPath $layout.OwnershipDir -PathType Container) {
            $prior = @(Get-ChildItem -LiteralPath $layout.OwnershipDir -Filter '*.ownership.json' -File -ErrorAction SilentlyContinue)
            if ($prior.Count -gt 0) {
                Stop-Sc4WithError -Code 'PRIOR_OWNERSHIP_LEDGER_COLLISION' -Message "Prior qualification ownership ledger(s) found in $($layout.OwnershipDir)."
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($RunContextPath)) {
            Write-Sc4RunContext -ContextPath $RunContextPath -ContextData ([ordered]@{
                RunId = $runId; Mode = $layout.Mode; CurrentStage = 'PreflightPassed'
                CandidateRoot = $sealed.CandidateRoot; EvidenceZipPath = $sealed.EvidenceZipPath
                ExpectedEvidenceZipSha256 = $sealed.EvidenceZipSha256; SealedManifestSha256 = $sealed.SealedManifestSha
                ServiceName = $auth.ServiceName; BrokerDir = $layout.BrokerDir; QualDir = $layout.QualDir
                NonceDir = $layout.NonceDir; NonceFile = $layout.NonceFile
                OwnershipLedgerPath = $layout.OwnershipLedgerPath; SimulatedScmStatePath = $layout.SimulatedScmStatePath
                CreatedUtc = (Get-Date).ToUniversalTime().ToString('o')
            })
        }

        Write-Sc4Result -Payload ([ordered]@{
            Stage = 'Preflight'; Status = 'PASS'; Mode = $layout.Mode; RunId = $runId
            EvidenceZipSha256 = $sealed.EvidenceZipSha256; SealedManifestSha256 = $sealed.SealedManifestSha
            VerifiedFileCount = $inv.VerifiedFileCount; BrokerFileCount = $inv.BrokerFileCount
            QualFileCount = $inv.QualFileCount; TotalBytes = $inv.TotalBytes
            DotNet10Runtimes = @($dotnet10 | ForEach-Object { $_.Name })
            ServiceName = $auth.ServiceName; ServiceAbsentVerified = $true
            NonceFile = $layout.NonceFile; TargetCollisions = 0
            RunContextPath = $RunContextPath
        }) -ExitCode 0
    }

    function Invoke-DeploymentCore {
        param([string]$ModeName, [string]$ScratchRoot)
        if ($ModeName -eq 'Production') {
            if (-not (Test-Sc4IsElevatedAdmin)) {
                Stop-Sc4WithError -Code 'ELEVATION_REQUIRED' -Message 'PrepareDeployment in Production mode requires an explicitly human-elevated Administrator PowerShell session.'
            }
            if (-not $ConfirmPrivilegedAction) {
                Stop-Sc4WithError -Code 'CONFIRM_PRIVILEGED_ACTION_REQUIRED' -Message 'PrepareDeployment requires explicit -ConfirmPrivilegedAction.'
            }
        } elseif ([string]::IsNullOrWhiteSpace($ScratchRoot)) {
            Stop-Sc4WithError -Code 'REHEARSAL_SCRATCH_ROOT_REQUIRED' -Message 'Rehearse requires an explicit disposable -RehearsalScratchRoot.'
        }

        # Independently revalidate sealed manifest & candidate files (never trust unverified context!)
        $sealed = Read-Sc4SealedManifest -EvidenceZipPath $EvidenceZipPath -ExpectedEvidenceZipSha256 $ExpectedEvidenceZipSha256 -CandidateRoot $CandidateRoot
        $inv = Test-Sc4CandidateInventory -SealedManifest $sealed

        $runId = "sc4-$($ModeName.ToLowerInvariant())-" + (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + '-' + ([Guid]::NewGuid().ToString('N').Substring(0,8))
        $layout = Resolve-Sc4TargetLayout -ScratchRoot $ScratchRoot -RunId $runId
        $ctxOutPath = if (-not [string]::IsNullOrWhiteSpace($RunContextPath)) { $RunContextPath } else { Join-Path $layout.OwnershipDir "$runId.run_context.json" }

        # Pre-mutation collision checks (never overwrite existing directories or modify pre-existing ACLs)
        $svcSt = Get-Sc4ServiceState -Mode $ModeName -ServiceName $auth.ServiceName -SimulatedScmStatePath $layout.SimulatedScmStatePath
        if ($svcSt.Exists) { Stop-Sc4WithError -Code 'TARGET_SERVICE_COLLISION' -Message "Service '$($auth.ServiceName)' already exists." }
        foreach ($p in @($layout.BrokerDir, $layout.QualDir, $layout.NonceFile)) {
            if (Test-Path -LiteralPath $p) { Stop-Sc4WithError -Code 'TARGET_PATH_COLLISION' -Message "Pre-existing target collision at '$p'." }
        }
        if (Test-Path -LiteralPath $layout.OwnershipDir -PathType Container) {
            $prior = @(Get-ChildItem -LiteralPath $layout.OwnershipDir -Filter '*.ownership.json' -File -ErrorAction SilentlyContinue)
            if ($prior.Count -gt 0) { Stop-Sc4WithError -Code 'PRIOR_OWNERSHIP_LEDGER_COLLISION' -Message "Prior ownership ledger(s) exist in $($layout.OwnershipDir)." }
        }

        $exeFullPath = [IO.Path]::GetFullPath((Join-Path $layout.QualDir 'QualDisposableTestSvc.exe'))
        $planned = [ordered]@{
            BrokerDir = @{ Kind = 'Directory'; PathOrName = $layout.BrokerDir; PositiveIdentity = 'WorkCtl.ElevationBroker.exe' }
            QualDir   = @{ Kind = 'Directory'; PathOrName = $layout.QualDir;   PositiveIdentity = 'QualDisposableTestSvc.exe' }
            NonceDir  = @{ Kind = 'Directory'; PathOrName = $layout.NonceDir;  PositiveIdentity = '__EMPTY_AFTER_OWNED_CHILDREN__' }
            NonceFile = @{ Kind = 'File';      PathOrName = $layout.NonceFile; PositiveIdentity = 'broker_nonces.json' }
            Service   = @{ Kind = 'Service';   PathOrName = $auth.ServiceName; PositiveIdentity = "`"$exeFullPath`"" }
        }

        # ER-05: Initialize atomic ownership ledger BEFORE consequential resource creation
        [void](Initialize-Sc4OwnershipLedger -LedgerPath $layout.OwnershipLedgerPath -RunId $runId -Mode $ModeName -PlannedResources $planned)

        # Persist initial cross-session run context
        $ctxData = [ordered]@{
            RunId = $runId; Mode = $ModeName; CurrentStage = 'LedgerInitialized'
            CandidateRoot = $sealed.CandidateRoot; EvidenceZipPath = $sealed.EvidenceZipPath
            ExpectedEvidenceZipSha256 = $sealed.EvidenceZipSha256; SealedManifestSha256 = $sealed.SealedManifestSha
            ServiceName = $auth.ServiceName; BrokerDir = $layout.BrokerDir; QualDir = $layout.QualDir
            NonceDir = $layout.NonceDir; NonceFile = $layout.NonceFile
            OwnershipLedgerPath = $layout.OwnershipLedgerPath; SimulatedScmStatePath = $layout.SimulatedScmStatePath
            CreatedUtc = (Get-Date).ToUniversalTime().ToString('o')
        }
        Write-Sc4RunContext -ContextPath $ctxOutPath -ContextData $ctxData

        # 1. BrokerDir creation + copy + destination-vs-sealed verification
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'BrokerDir' -State 'CreationAttempted' -OwnedByRunId $runId -Notes 'Creating broker dir.')
        New-Item -ItemType Directory -Path $layout.BrokerDir -Force | Out-Null
        Set-Sc4HardenedDirectoryAcl -LiteralPath $layout.BrokerDir -Mode $ModeName -AllowUsersReadOnly $true
        [void](Copy-Sc4VerifiedGroup -SealedManifest $sealed -GroupName 'elevation_broker' -DestinationDir $layout.BrokerDir -SimulateInterruptAfterFiles $(if ($RehearsalFault -eq 'CopyInterrupt') { 2 } else { 0 }))
        if ($RehearsalFault -eq 'ModifyDeployedExe') {
            $tp = Join-Path $layout.BrokerDir 'WorkCtl.ElevationBroker.exe'; $tb = [IO.File]::ReadAllBytes($tp); $tb[$tb.Length-1] = $tb[$tb.Length-1] -bxor 0xFF; [IO.File]::WriteAllBytes($tp, $tb)
        }
        [void](Test-Sc4DeployedGroupMatchesSealed -SealedManifest $sealed -GroupName 'elevation_broker' -DestinationDir $layout.BrokerDir)
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'BrokerDir' -State 'CreationVerified' -OwnedByRunId $runId -Notes 'Broker files copied & verified against sealed manifest.' -SimulateInterruptedWrite:($RehearsalFault -eq 'LedgerWriteInterrupt'))

        # 2. QualDir creation + copy + optional fault + destination-vs-sealed verification BEFORE fixture manifest
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'QualDir' -State 'CreationAttempted' -OwnedByRunId $runId -Notes 'Creating qual dir.')
        New-Item -ItemType Directory -Path $layout.QualDir -Force | Out-Null
        Set-Sc4HardenedDirectoryAcl -LiteralPath $layout.QualDir -Mode $ModeName -AllowUsersReadOnly $true
        [void](Copy-Sc4VerifiedGroup -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $layout.QualDir)
        if ($RehearsalFault -eq 'ModifyDeployedDll') {
            $tp = Join-Path $layout.QualDir 'QualDisposableTestSvc.dll'; $tb = [IO.File]::ReadAllBytes($tp); $tb[$tb.Length-1] = $tb[$tb.Length-1] -bxor 0xFF; [IO.File]::WriteAllBytes($tp, $tb)
        }
        # ER-03: Write qualification_fixture_manifest.json ONLY after every destination file matches sealed expected hash
        $fx = Write-Sc4QualificationFixtureManifest -SealedManifest $sealed -QualDir $layout.QualDir -BrokerDir $layout.BrokerDir
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'QualDir' -State 'CreationVerified' -OwnedByRunId $runId -Notes 'Qualification closure copied & verified against sealed manifest.')

        # 3. NonceDir + NonceFile
        if (-not (Test-Path -LiteralPath $layout.NonceDir -PathType Container)) {
            [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'NonceDir' -State 'CreationAttempted' -OwnedByRunId $runId -Notes 'Creating nonce dir.')
            New-Item -ItemType Directory -Path $layout.NonceDir -Force | Out-Null
            Set-Sc4HardenedDirectoryAcl -LiteralPath $layout.NonceDir -Mode $ModeName -AllowUsersReadOnly $false
            [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'NonceDir' -State 'CreationVerified' -OwnedByRunId $runId -Notes 'Nonce dir created.')
        } else {
            [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'NonceDir' -State 'PreExistingUntouched' -Notes 'Nonce dir already existed; ACLs untouched.')
        }
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'NonceFile' -State 'CreationAttempted' -OwnedByRunId $runId -Notes 'Initializing nonce store.')
        if ($ModeName -eq 'Rehearsal') {
            Write-Sc4AtomicJson -LiteralPath $layout.NonceFile -Data ([ordered]@{ SchemaVersion = '1.0'; Nonces = @(); RunId = $runId })
        } else {
            $brokerExe = Join-Path $layout.BrokerDir 'WorkCtl.ElevationBroker.exe'
            & $brokerExe --init-nonce-store | Out-Null
            if ($LASTEXITCODE -ne 0) { Stop-Sc4WithError -Code 'INIT_NONCE_STORE_FAILED' -Message "Broker --init-nonce-store failed (rc=$LASTEXITCODE)." }
        }
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'NonceFile' -State 'CreationVerified' -OwnedByRunId $runId -Notes 'Nonce store initialized.')

        # 4. Service Registration
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'Service' -State 'CreationAttempted' -OwnedByRunId $runId -Notes 'Registering disposable service.')
        try {
            $svcInfo = Invoke-Sc4ServiceRegister -Mode $ModeName -ServiceName $auth.ServiceName -ExecutablePath $exeFullPath -RunId $runId -SimulatedScmStatePath $layout.SimulatedScmStatePath -SimulateFailure:($RehearsalFault -eq 'ServiceCreateFail')
        } catch {
            [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'Service' -State 'CreationFailed' -OwnedByRunId $runId -Notes $_.Exception.Message)
            throw
        }
        [void](Update-Sc4OwnershipResource -LedgerPath $layout.OwnershipLedgerPath -ResourceKey 'Service' -State 'CreationVerified' -OwnedByRunId $runId -Notes 'Disposable service registered & verified.')

        $ctxData['CurrentStage'] = 'DeploymentPrepared'
        Write-Sc4RunContext -ContextPath $ctxOutPath -ContextData $ctxData

        Write-Sc4Result -Payload ([ordered]@{
            Stage = $Stage; Status = 'PASS'; Mode = $ModeName; RunId = $runId
            RunContextPath = $ctxOutPath; OwnershipLedgerPath = $layout.OwnershipLedgerPath
            BrokerDir = $layout.BrokerDir; QualDir = $layout.QualDir
            FixtureManifestPath = $fx.ManifestPath; NonceFile = $layout.NonceFile
            ServiceRegistered = $svcInfo; VerifiedSourceFiles = $inv.VerifiedFileCount
        }) -ExitCode 0
    }

    if ($Stage -eq 'Rehearse') { Invoke-DeploymentCore -ModeName 'Rehearsal' -ScratchRoot $RehearsalScratchRoot }
    if ($Stage -eq 'PrepareDeployment') { Invoke-DeploymentCore -ModeName 'Production' -ScratchRoot '' }

    if ($Stage -eq 'VerifyDeployment') {
        $modeName = if ([string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) { 'Production' } else { 'Rehearsal' }
        $ctx = Read-Sc4RunContext -ContextPath $RunContextPath -ExpectedMode $modeName -RehearsalScratchRoot $RehearsalScratchRoot
        $zipPath = if (-not [string]::IsNullOrWhiteSpace($EvidenceZipPath)) { $EvidenceZipPath } else { $ctx.EvidenceZipPath }
        $zipSha  = if (-not [string]::IsNullOrWhiteSpace($ExpectedEvidenceZipSha256)) { $ExpectedEvidenceZipSha256 } else { $ctx.ExpectedEvidenceZipSha256 }
        $candRoot = if (-not [string]::IsNullOrWhiteSpace($CandidateRoot)) { $CandidateRoot } else { $ctx.CandidateRoot }

        $sealed = Read-Sc4SealedManifest -EvidenceZipPath $zipPath -ExpectedEvidenceZipSha256 $zipSha -CandidateRoot $candRoot
        $bCheck = Test-Sc4DeployedGroupMatchesSealed -SealedManifest $sealed -GroupName 'elevation_broker' -DestinationDir $ctx.BrokerDir -AllowedExtraFileNames @($auth.FixtureManifestName)
        $qCheck = Test-Sc4DeployedGroupMatchesSealed -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $ctx.QualDir

        # Verify qualification_fixture_manifest.json matches sealed hashes
        $fxPath = Join-Path $ctx.BrokerDir $auth.FixtureManifestName
        if (-not (Test-Path -LiteralPath $fxPath -PathType Leaf)) { Stop-Sc4WithError -Code 'FIXTURE_MANIFEST_MISSING' -Message "Missing $fxPath" }
        $fxObj = Get-Content -LiteralPath $fxPath -Raw | ConvertFrom-Json
        $sealedExe = ($sealed.Entries | Where-Object { $_.RelativePath -eq 'qual_disposable_svc/QualDisposableTestSvc.exe' } | Select-Object -First 1).Sha256
        if ($fxObj.ExpectedExecutableSha256 -ne $sealedExe) {
            Stop-Sc4WithError -Code 'FIXTURE_MANIFEST_HASH_MISMATCH' -Message 'qualification_fixture_manifest.json executable hash does not match sealed manifest.'
        }

        # Reuse authoritative read-only broker self-check contract
        $brokerExe = Join-Path $ctx.BrokerDir 'WorkCtl.ElevationBroker.exe'
        $selfCheckOut = (& $brokerExe --self-check 2>&1 | Out-String).Trim()
        $selfCheckRc = $LASTEXITCODE
        if ($selfCheckRc -ne 0) { Stop-Sc4WithError -Code 'BROKER_SELF_CHECK_FAILED' -Message "Broker --self-check failed (rc=$selfCheckRc): $selfCheckOut" }

        $svcSt = Get-Sc4ServiceState -Mode $modeName -ServiceName $ctx.ServiceName -SimulatedScmStatePath $ctx.SimulatedScmStatePath
        if (-not $svcSt.Exists) { Stop-Sc4WithError -Code 'SERVICE_NOT_REGISTERED' -Message "Service '$($ctx.ServiceName)' is not registered." }

        # Trust check (in Production checks full chain; in Rehearsal checks containment within scratch root with current user SID allowed)
        $trustResults = [ordered]@{}
        if ($modeName -eq 'Production') {
            $trustResults['BrokerDir'] = Test-Sc4ProtectedPathTrust -TargetPath $ctx.BrokerDir
            $trustResults['QualDir']   = Test-Sc4ProtectedPathTrust -TargetPath $ctx.QualDir
        } else {
            $curSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $trustResults['BrokerDir'] = Test-Sc4ProtectedPathTrust -TargetPath $ctx.BrokerDir -ContainmentRoot $ctx.BrokerDir -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)
            $trustResults['QualDir']   = Test-Sc4ProtectedPathTrust -TargetPath $ctx.QualDir -ContainmentRoot $ctx.QualDir -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)
        }

        Write-Sc4Result -Payload ([ordered]@{
            Stage = 'VerifyDeployment'; Status = 'PASS'; Mode = $modeName; RunId = $ctx.RunId
            BrokerVerifiedFiles = $bCheck.VerifiedFiles; QualVerifiedFiles = $qCheck.VerifiedFiles
            BrokerSelfCheckExitCode = $selfCheckRc; ServiceState = $svcSt; TrustVerified = $true
        }) -ExitCode 0
    }

    if ($Stage -eq 'InspectQualificationState') {
        $modeName = if ([string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) { 'Production' } else { 'Rehearsal' }
        $ctx = Read-Sc4RunContext -ContextPath $RunContextPath -ExpectedMode $modeName -RehearsalScratchRoot $RehearsalScratchRoot
        $ledger = if (Test-Path -LiteralPath $ctx.OwnershipLedgerPath -PathType Leaf) { Get-Content -LiteralPath $ctx.OwnershipLedgerPath -Raw | ConvertFrom-Json } else { $null }
        $svcSt = Get-Sc4ServiceState -Mode $modeName -ServiceName $ctx.ServiceName -SimulatedScmStatePath $ctx.SimulatedScmStatePath
        Write-Sc4Result -Payload ([ordered]@{
            Stage = 'InspectQualificationState'; Status = 'PASS'; Mode = $modeName; RunId = $ctx.RunId
            CurrentStage = $ctx.CurrentStage; ServiceState = $svcSt; Ledger = $ledger
        }) -ExitCode 0
    }

    if ($Stage -eq 'CollectReceipt') {
        $modeName = if ([string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) { 'Production' } else { 'Rehearsal' }
        $ctx = Read-Sc4RunContext -ContextPath $RunContextPath -ExpectedMode $modeName -RehearsalScratchRoot $RehearsalScratchRoot
        $ledger = if (Test-Path -LiteralPath $ctx.OwnershipLedgerPath -PathType Leaf) { Get-Content -LiteralPath $ctx.OwnershipLedgerPath -Raw | ConvertFrom-Json } else { $null }
        $svcSt = Get-Sc4ServiceState -Mode $modeName -ServiceName $ctx.ServiceName -SimulatedScmStatePath $ctx.SimulatedScmStatePath
        $receipt = [ordered]@{
            SchemaVersion = '1.0'; CollectedUtc = (Get-Date).ToUniversalTime().ToString('o')
            Mode = $modeName; RunContext = $ctx; ServiceState = $svcSt; OwnershipLedger = $ledger
            ActualDialogLifecycleStatus = 'ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR'
        }
        if (-not [string]::IsNullOrWhiteSpace($ReceiptOutputPath)) {
            Write-Sc4AtomicJson -LiteralPath $ReceiptOutputPath -Data $receipt
        }
        Write-Sc4Result -Payload ([ordered]@{
            Stage = 'CollectReceipt'; Status = 'PASS'; Mode = $modeName; RunId = $ctx.RunId
            ReceiptOutputPath = $ReceiptOutputPath; Receipt = $receipt
        }) -ExitCode 0
    }

    if ($Stage -in @('Cleanup','Recover')) {
        $modeName = if ([string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) { 'Production' } else { 'Rehearsal' }
        if ($modeName -eq 'Production') {
            if (-not (Test-Sc4IsElevatedAdmin)) { Stop-Sc4WithError -Code 'ELEVATION_REQUIRED' -Message "$Stage in Production mode requires elevated Administrator PowerShell." }
            if (-not $ConfirmPrivilegedAction) { Stop-Sc4WithError -Code 'CONFIRM_PRIVILEGED_ACTION_REQUIRED' -Message "$Stage in Production mode requires -ConfirmPrivilegedAction." }
        }
        $ctx = Read-Sc4RunContext -ContextPath $RunContextPath -ExpectedMode $modeName -RehearsalScratchRoot $RehearsalScratchRoot
        $res = Invoke-Sc4OwnershipCleanup -LedgerPath $ctx.OwnershipLedgerPath -RunId $ctx.RunId -Mode $modeName -ContainmentRoot $RehearsalScratchRoot -SimulatedScmStatePath $ctx.SimulatedScmStatePath -SimulateInterruptedCleanup:($RehearsalFault -eq 'CleanupInterrupt') -SimulateServiceDeletePending:($RehearsalFault -eq 'ServiceDeletePending')

        $ctxHt = [ordered]@{}
        foreach ($p in $ctx.PSObject.Properties) { $ctxHt[$p.Name] = $p.Value }
        $ctxHt['CurrentStage'] = if ($Stage -eq 'Recover') { 'RecoveredAndCleaned' } else { 'CleanupVerified' }
        Write-Sc4RunContext -ContextPath $RunContextPath -ContextData $ctxHt

        Write-Sc4Result -Payload ([ordered]@{
            Stage = $Stage; Status = 'PASS'; Mode = $modeName; RunId = $ctx.RunId
            Cleaned = $res.Cleaned; Preserved = $res.Preserved; Unresolved = $res.Unresolved; Complete = $res.Complete
        }) -ExitCode 0
    }
} catch {
    $code = if ($_.Exception.Data.Contains('Sc4ErrorCode')) { [string]$_.Exception.Data['Sc4ErrorCode'] } else { 'UNHANDLED_ERROR' }
    Write-Sc4Result -Payload ([ordered]@{
        Stage = $Stage; Status = 'FAIL'; ErrorCode = $code; ErrorMessage = $_.Exception.Message
    }) -ExitCode 1
}
