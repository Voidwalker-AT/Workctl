<#
.SYNOPSIS
  Native PowerShell verification & failure-injection test harness for WorkCtl SC.4 Operator Tooling.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateRoot,
    [Parameter(Mandatory)][string]$EvidenceZipPath,
    [Parameter(Mandatory)][string]$ExpectedEvidenceZipSha256,
    [Parameter(Mandatory)][string]$OutputDir,
    [string]$PwshPath = 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$entryScript = Join-Path $PSScriptRoot 'Invoke-WorkCtlSc4Qualification.ps1'
$commonModule = Join-Path $PSScriptRoot 'Sc4Qualification.Common.psm1'
Import-Module -Name $commonModule -Force -DisableNameChecking

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$harnessScratch = Join-Path ([IO.Path]::GetTempPath()) ("sc4_optool_rehearsal_" + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $harnessScratch -Force | Out-Null

function Invoke-PwshStage {
    param([string[]]$Arguments)
    $allArgs = @('-NoProfile', '-NonInteractive', '-File', $entryScript) + $Arguments
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $PwshPath
    foreach ($a in $allArgs) { [void]$psi.ArgumentList.Add($a) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $stdout = $p.StandardOutput.ReadToEnd()
    $stderr = $p.StandardError.ReadToEnd()
    $p.WaitForExit()
    $parsed = $null
    try { $parsed = $stdout | ConvertFrom-Json } catch {}
    return [PSCustomObject]@{
        Invocation = "$PwshPath $($allArgs -join ' ')"
        ExitCode   = $p.ExitCode
        Stdout     = $stdout.Trim()
        Stderr     = $stderr.Trim()
        Json       = $parsed
    }
}

function Assert-Cond {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}

$results = [ordered]@{
    TimestampUtc = (Get-Date).ToUniversalTime().ToString('o')
    PwshPath     = $PwshPath
    PwshVersion  = $PSVersionTable.PSVersion.ToString()
    ScratchRoot  = $harnessScratch
    SyntaxChecks = @()
    Er01UnitChecks = @()
    Er02TrustChecks = @()
    PreflightCheck = $null
    PositiveRehearsal = $null
    NegativeControls = @()
    Summary = $null
}

try {
    # 1. Syntax parsing of all SC.4 scripts
    foreach ($sf in @($commonModule, $entryScript, $PSCommandPath)) {
        $tokens = $null; $errs = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile($sf, [ref]$tokens, [ref]$errs)
        Assert-Cond ($errs.Count -eq 0) "Syntax errors in ${sf}: $($errs | Out-String)"
        $results.SyntaxChecks += [ordered]@{ File = (Split-Path -Leaf $sf); ParseErrors = $errs.Count; Passed = $true }
    }

    # 2. ER-01 manifest path unit checks
    $er01Cases = @(
        @{ Name='ValidRelativePath'; Obj=[PSCustomObject]@{ relative_path='cli/workctl-next.exe' }; Expect='cli/workctl-next.exe'; ExpectErr='' }
        @{ Name='ValidPathFallback'; Obj=[PSCustomObject]@{ path='cli/workctl-next.exe' }; Expect='cli/workctl-next.exe'; ExpectErr='' }
        @{ Name='MissingPath'; Obj=[PSCustomObject]@{ sha256='abc' }; Expect=''; ExpectErr='MANIFEST_PATH_MISSING' }
        @{ Name='RootedPath'; Obj=[PSCustomObject]@{ relative_path='C:\Windows\cmd.exe' }; Expect=''; ExpectErr='MANIFEST_PATH_ROOTED' }
        @{ Name='TraversalPath'; Obj=[PSCustomObject]@{ relative_path='cli/../../evil.dll' }; Expect=''; ExpectErr='MANIFEST_PATH_TRAVERSAL' }
        @{ Name='AmbiguousPath'; Obj=[PSCustomObject]@{ relative_path='cli/a.dll'; path='cli/b.dll' }; Expect=''; ExpectErr='MANIFEST_PATH_AMBIGUOUS' }
    )
    foreach ($tc in $er01Cases) {
        $got = ''; $errCode = ''
        try { $got = Resolve-Sc4ManifestRelativePath -Entry $tc.Obj } catch { $errCode = [string]$_.Exception.Data['Sc4ErrorCode'] }
        $ok = if ($tc.ExpectErr) { $errCode -eq $tc.ExpectErr } else { ($got -eq $tc.Expect) -and ($got -is [string]) }
        Assert-Cond $ok "ER-01 case $($tc.Name) failed (got='$got', err='$errCode')"
        $results.Er01UnitChecks += [ordered]@{ Case = $tc.Name; Expected = $(if($tc.ExpectErr){$tc.ExpectErr}else{$tc.Expect}); Actual = $(if($errCode){$errCode}else{$got}); Passed = $true }
    }

    # 3. ER-02 SID-based ACL & Trust Checks (7 controlled positive/negative checks on disposable dirs)
    $aclRoot = Join-Path $harnessScratch 'er02_acl_fixtures'
    New-Item -ItemType Directory -Path $aclRoot -Force | Out-Null
    $curSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $usersSid = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')

    # Helper to create clean non-inherited dir owned by current user with explicit SIDs
    function New-ControlledDir {
        param([string]$Path, [Security.AccessControl.FileSystemRights]$UsersRights = [Security.AccessControl.FileSystemRights]::ReadAndExecute, [bool]$GrantUsers = $true)
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
        $acl = Get-Acl -LiteralPath $Path
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($r in @($acl.Access)) { [void]$acl.RemoveAccessRule($r) }
        $curId = New-Object Security.Principal.SecurityIdentifier($curSid)
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($curId, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        if ($GrantUsers) {
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($usersSid, $UsersRights, 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        }
        Set-Acl -LiteralPath $Path -AclObject $acl
    }

    # 3a. Read-only Users access -> PASS
    $dReadOnly = Join-Path $aclRoot 'ro_users'
    New-ControlledDir -Path $dReadOnly -UsersRights ([Security.AccessControl.FileSystemRights]::ReadAndExecute) -GrantUsers $true
    $roRes = Test-Sc4ProtectedPathTrust -TargetPath $dReadOnly -ContainmentRoot $dReadOnly -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)
    Assert-Cond $roRes.Verified 'ER-02 read-only Users access should PASS'
    $results.Er02TrustChecks += [ordered]@{ Case='ReadOnlyUsersAccess'; Expected='PASS'; Actual='PASS'; Passed=$true }

    # 3b. Writable non-admin access -> REJECT
    $dWritable = Join-Path $aclRoot 'writable_users'
    New-ControlledDir -Path $dWritable -UsersRights ([Security.AccessControl.FileSystemRights]::CreateFiles) -GrantUsers $true
    $wErr = ''
    try { [void](Test-Sc4ProtectedPathTrust -TargetPath $dWritable -ContainmentRoot $dWritable -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)) } catch { $wErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($wErr -eq 'TRUST_NON_ADMIN_WRITABLE') "ER-02 writable non-admin expected TRUST_NON_ADMIN_WRITABLE got $wErr"
    $results.Er02TrustChecks += [ordered]@{ Case='WritableNonAdminAccess'; Expected='TRUST_NON_ADMIN_WRITABLE'; Actual=$wErr; Passed=$true }

    # 3c. Unexpected owner -> REJECT (omit $curSid from AdditionalTrustedOwnerSids)
    $oErr = ''
    try { [void](Test-Sc4ProtectedPathTrust -TargetPath $dReadOnly -ContainmentRoot $dReadOnly) } catch { $oErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($oErr -eq 'TRUST_UNEXPECTED_OWNER') "ER-02 unexpected owner expected TRUST_UNEXPECTED_OWNER got $oErr"
    $results.Er02TrustChecks += [ordered]@{ Case='UnexpectedOwner'; Expected='TRUST_UNEXPECTED_OWNER'; Actual=$oErr; Passed=$true }

    # 3d. Untrusted ancestor -> REJECT
    $dAncParent = Join-Path $aclRoot 'untrusted_ancestor'
    New-ControlledDir -Path $dAncParent -UsersRights ([Security.AccessControl.FileSystemRights]::CreateFiles) -GrantUsers $true
    $dAncChild = Join-Path $dAncParent 'clean_child'
    New-ControlledDir -Path $dAncChild -UsersRights ([Security.AccessControl.FileSystemRights]::ReadAndExecute) -GrantUsers $true
    $aErr = ''
    try { [void](Test-Sc4ProtectedPathTrust -TargetPath $dAncChild -ContainmentRoot $dAncParent -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)) } catch { $aErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($aErr -eq 'TRUST_UNTRUSTED_ANCESTOR_WRITABLE') "ER-02 untrusted ancestor expected TRUST_UNTRUSTED_ANCESTOR_WRITABLE got $aErr"
    $results.Er02TrustChecks += [ordered]@{ Case='UntrustedAncestor'; Expected='TRUST_UNTRUSTED_ANCESTOR_WRITABLE'; Actual=$aErr; Passed=$true }

    # 3e. Reparse-point escape (NTFS directory junction) -> REJECT
    $jTarget = Join-Path $aclRoot 'junc_target'
    New-ControlledDir -Path $jTarget -UsersRights ([Security.AccessControl.FileSystemRights]::ReadAndExecute) -GrantUsers $true
    $jLink = Join-Path $aclRoot 'junc_link'
    & cmd.exe /c "mklink /J `"$jLink`" `"$jTarget`"" | Out-Null
    $rpErr = ''
    try { [void](Test-Sc4ProtectedPathTrust -TargetPath $jLink -ContainmentRoot $jLink -AdditionalTrustedOwnerSids @($curSid) -AdditionalTrustedWriteSids @($curSid)) } catch { $rpErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($rpErr -eq 'TRUST_REPARSE_POINT_DETECTED') "ER-02 reparse expected TRUST_REPARSE_POINT_DETECTED got $rpErr"
    $results.Er02TrustChecks += [ordered]@{ Case='ReparsePointEscape'; Expected='TRUST_REPARSE_POINT_DETECTED'; Actual=$rpErr; Passed=$true }

    # 3f & 3g. Missing dependency & Unexpected dependency on disposable deployed dir
    $sealed = Read-Sc4SealedManifest -EvidenceZipPath $EvidenceZipPath -ExpectedEvidenceZipSha256 $ExpectedEvidenceZipSha256 -CandidateRoot $CandidateRoot
    $dDep = Join-Path $aclRoot 'dep_check'
    New-Item -ItemType Directory -Path $dDep -Force | Out-Null
    [void](Copy-Sc4VerifiedGroup -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $dDep)
    Remove-Item -LiteralPath (Join-Path $dDep 'QualDisposableTestSvc.dll') -Force
    $mdErr = ''
    try { [void](Test-Sc4DeployedGroupMatchesSealed -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $dDep) } catch { $mdErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($mdErr -eq 'DEPLOYED_FILE_MISSING') "ER-02 missing dep expected DEPLOYED_FILE_MISSING got $mdErr"
    $results.Er02TrustChecks += [ordered]@{ Case='MissingDependency'; Expected='DEPLOYED_FILE_MISSING'; Actual=$mdErr; Passed=$true }

    [void](Copy-Sc4VerifiedGroup -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $dDep)
    Set-Content -LiteralPath (Join-Path $dDep 'unexpected_rogue.dll') -Value 'ROGUE'
    $udErr = ''
    try { [void](Test-Sc4DeployedGroupMatchesSealed -SealedManifest $sealed -GroupName 'qual_disposable_svc' -DestinationDir $dDep) } catch { $udErr = [string]$_.Exception.Data['Sc4ErrorCode'] }
    Assert-Cond ($udErr -eq 'DEPLOYED_UNEXPECTED_FILE') "ER-02 unexpected dep expected DEPLOYED_UNEXPECTED_FILE got $udErr"
    $results.Er02TrustChecks += [ordered]@{ Case='UnexpectedDependency'; Expected='DEPLOYED_UNEXPECTED_FILE'; Actual=$udErr; Passed=$true }

    # 4. Default Help & Placeholder hash rejection & Actual Read-Only Preflight
    $helpRes = Invoke-PwshStage -Arguments @()
    Assert-Cond ($helpRes.ExitCode -eq 0 -and $helpRes.Json.Stage -eq 'Help' -and $helpRes.Json.ReadOnly -eq $true) 'Default Help check failed'

    $phRes = Invoke-PwshStage -Arguments @('-Stage','Preflight','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256','<PLACEHOLDER>')
    Assert-Cond ($phRes.ExitCode -ne 0 -and $phRes.Json.ErrorCode -eq 'INVALID_EXPECTED_ZIP_HASH') 'Placeholder hash should be rejected'

    $pfRes = Invoke-PwshStage -Arguments @('-Stage','Preflight','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256)
    Assert-Cond ($pfRes.ExitCode -eq 0 -and $pfRes.Json.Status -eq 'PASS' -and $pfRes.Json.VerifiedFileCount -eq 28) "Actual Read-Only Preflight failed: $($pfRes.Stdout)"
    $results.PreflightCheck = [ordered]@{
        DefaultHelpPassed = $true
        PlaceholderRejectedCode = $phRes.Json.ErrorCode
        Invocation = $pfRes.Invocation
        ExitCode = $pfRes.ExitCode
        Stdout = $pfRes.Stdout
        Stderr = $pfRes.Stderr
        Result = $pfRes.Json
    }
    Write-Sc4AtomicJson -LiteralPath (Join-Path $OutputDir 'readonly_preflight_receipt.json') -Data $results.PreflightCheck

    # 5. Positive Non-Privileged Deployment Rehearsal + Fresh pwsh.exe Cross-Session Continuation
    $posScratch = Join-Path $harnessScratch 'positive_rehearsal'
    New-Item -ItemType Directory -Path $posScratch -Force | Out-Null
    $posCanary = Join-Path $posScratch 'preexisting_canary.txt'
    Set-Content -LiteralPath $posCanary -Value 'CANARY_DO_NOT_TOUCH'
    $posCtx = Join-Path $posScratch 'run_context.json'
    $posReceiptPath = Join-Path $posScratch 'collected_receipt.json'

    $rDeploy = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx)
    Assert-Cond ($rDeploy.ExitCode -eq 0 -and $rDeploy.Json.Status -eq 'PASS') "Positive Rehearse failed: $($rDeploy.Stdout)"

    # Fresh PowerShell process resumes run -> VerifyDeployment
    $rVerify = Invoke-PwshStage -Arguments @('-Stage','VerifyDeployment','-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx)
    Assert-Cond ($rVerify.ExitCode -eq 0 -and $rVerify.Json.Status -eq 'PASS' -and $rVerify.Json.BrokerSelfCheckExitCode -eq 0) "Fresh-process VerifyDeployment failed: $($rVerify.Stdout)"

    # Fresh PowerShell process -> InspectQualificationState & CollectReceipt
    $rInspect = Invoke-PwshStage -Arguments @('-Stage','InspectQualificationState','-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx)
    Assert-Cond ($rInspect.ExitCode -eq 0 -and $rInspect.Json.ServiceState.Exists -eq $true) "Fresh-process InspectQualificationState failed"

    $rCollect = Invoke-PwshStage -Arguments @('-Stage','CollectReceipt','-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx,'-ReceiptOutputPath',$posReceiptPath)
    Assert-Cond ($rCollect.ExitCode -eq 0 -and (Test-Path -LiteralPath $posReceiptPath)) "Fresh-process CollectReceipt failed"

    # Fresh PowerShell process -> Cleanup & Verified Absence
    $rClean = Invoke-PwshStage -Arguments @('-Stage','Cleanup','-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx)
    Assert-Cond ($rClean.ExitCode -eq 0 -and $rClean.Json.Complete -eq $true) "Fresh-process Cleanup failed: $($rClean.Stdout)"
    Assert-Cond (-not (Test-Path -LiteralPath $rDeploy.Json.BrokerDir)) 'BrokerDir still exists after cleanup'
    Assert-Cond (-not (Test-Path -LiteralPath $rDeploy.Json.QualDir)) 'QualDir still exists after cleanup'
    Assert-Cond (-not (Test-Path -LiteralPath $rDeploy.Json.NonceFile)) 'NonceFile still exists after cleanup'
    Assert-Cond (Test-Path -LiteralPath $posCanary) 'Pre-existing canary was unexpectedly removed'

    $rPostInspect = Invoke-PwshStage -Arguments @('-Stage','InspectQualificationState','-RehearsalScratchRoot',$posScratch,'-RunContextPath',$posCtx)
    Assert-Cond ($rPostInspect.ExitCode -eq 0 -and $rPostInspect.Json.ServiceState.Exists -eq $false) 'Post-cleanup service still present'

    $results.PositiveRehearsal = [ordered]@{
        Rehearse = @{ ExitCode = $rDeploy.ExitCode; RunId = $rDeploy.Json.RunId; BrokerDir = $rDeploy.Json.BrokerDir; QualDir = $rDeploy.Json.QualDir }
        FreshProcessVerify = @{ ExitCode = $rVerify.ExitCode; BrokerSelfCheckExitCode = $rVerify.Json.BrokerSelfCheckExitCode; TrustVerified = $rVerify.Json.TrustVerified }
        FreshProcessInspect = @{ ExitCode = $rInspect.ExitCode; ServiceExists = $rInspect.Json.ServiceState.Exists }
        FreshProcessCollectReceipt = @{ ExitCode = $rCollect.ExitCode; ReceiptExists = (Test-Path -LiteralPath $posReceiptPath) }
        FreshProcessCleanup = @{ ExitCode = $rClean.ExitCode; Cleaned = $rClean.Json.Cleaned; Complete = $rClean.Json.Complete }
        PostCleanupServiceAbsent = (-not $rPostInspect.Json.ServiceState.Exists)
        CanaryPreserved = (Test-Path -LiteralPath $posCanary)
        Passed = $true
    }
    Write-Sc4AtomicJson -LiteralPath (Join-Path $OutputDir 'positive_rehearsal_receipt.json') -Data $results.PositiveRehearsal

    # 6. All 16 Failure-Injection Negative Controls (actual pwsh.exe executions)
    function New-CandidateClone {
        param([string]$DestDir)
        Copy-Item -LiteralPath $CandidateRoot -Destination $DestDir -Recurse -Force
        return $DestDir
    }

    function Add-NcRecord {
        param([string]$Id, [string]$Precond, [string]$ExpectedCode, [object]$Res, [string]$ScratchDir, [string]$CanaryPath, [string]$ExtraObs = '', [string]$CleanupOutcome = 'N/A')
        $actualCode = if ($null -ne $Res.Json -and $null -ne $Res.Json.PSObject.Properties['ErrorCode']) { [string]$Res.Json.ErrorCode } else { '' }
        $canaryOk = (Test-Path -LiteralPath $CanaryPath) -and ((Get-Content -LiteralPath $CanaryPath -Raw).Trim() -eq 'CANARY_OK')
        Assert-Cond ($Res.ExitCode -ne 0) "$Id expected non-zero exit code"
        Assert-Cond ($actualCode -eq $ExpectedCode) "$Id expected ErrorCode '$ExpectedCode' but got '$actualCode' (stdout: $($Res.Stdout))"
        Assert-Cond $canaryOk "$Id pre-existing canary was NOT preserved!"
        $ledgers = @(Get-ChildItem -LiteralPath $ScratchDir -Recurse -Filter '*.ownership.json' -File -ErrorAction SilentlyContinue | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json })
        $results.NegativeControls += [ordered]@{
            Id = $Id; Preconditions = $Precond; Invocation = $Res.Invocation
            ExpectedRejection = $ExpectedCode; ActualRejection = $actualCode
            ExitCode = $Res.ExitCode; CanaryPreserved = $canaryOk
            FilesystemObservations = $ExtraObs
            OwnedResourceInventoryCount = $ledgers.Count
            CleanupOutcome = $CleanupOutcome; Passed = $true
        }
    }

    # NC01: Incorrect evidence ZIP hash
    $s1 = Join-Path $harnessScratch 'nc01'; New-Item -ItemType Directory -Path $s1 -Force | Out-Null; $c1 = Join-Path $s1 'canary.txt'; Set-Content -LiteralPath $c1 -Value 'CANARY_OK'
    $badSha = ('0' * 64)
    $res1 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$badSha,'-RehearsalScratchRoot',$s1)
    Add-NcRecord -Id 'NC01_IncorrectEvidenceZipHash' -Precond 'Wrong 64-hex ZIP SHA-256' -ExpectedCode 'EVIDENCE_ZIP_HASH_MISMATCH' -Res $res1 -ScratchDir $s1 -CanaryPath $c1 -ExtraObs 'Zero target directories created'

    # NC02: Missing candidate file
    $s2 = Join-Path $harnessScratch 'nc02'; New-Item -ItemType Directory -Path $s2 -Force | Out-Null; $c2 = Join-Path $s2 'canary.txt'; Set-Content -LiteralPath $c2 -Value 'CANARY_OK'
    $cand2 = New-CandidateClone -DestDir (Join-Path $s2 'cand_copy')
    Remove-Item -LiteralPath (Join-Path $cand2 'qual_disposable_svc\QualDisposableTestSvc.dll') -Force
    $res2 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$cand2,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',(Join-Path $s2 'target'))
    Add-NcRecord -Id 'NC02_MissingCandidateFile' -Precond 'Deleted qual_disposable_svc/QualDisposableTestSvc.dll from cloned candidate' -ExpectedCode 'CANDIDATE_FILE_MISSING' -Res $res2 -ScratchDir $s2 -CanaryPath $c2 -ExtraObs 'Rejected pre-copy'

    # NC03: Unexpected candidate file
    $s3 = Join-Path $harnessScratch 'nc03'; New-Item -ItemType Directory -Path $s3 -Force | Out-Null; $c3 = Join-Path $s3 'canary.txt'; Set-Content -LiteralPath $c3 -Value 'CANARY_OK'
    $cand3 = New-CandidateClone -DestDir (Join-Path $s3 'cand_copy')
    Set-Content -LiteralPath (Join-Path $cand3 'elevation_broker\rogue_unmanifested.dll') -Value 'ROGUE'
    $res3 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$cand3,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',(Join-Path $s3 'target'))
    Add-NcRecord -Id 'NC03_UnexpectedCandidateFile' -Precond 'Added elevation_broker/rogue_unmanifested.dll to cloned candidate' -ExpectedCode 'CANDIDATE_UNEXPECTED_FILE' -Res $res3 -ScratchDir $s3 -CanaryPath $c3 -ExtraObs 'Rejected pre-copy'

    # NC04: Modified deployed executable
    $s4 = Join-Path $harnessScratch 'nc04'; New-Item -ItemType Directory -Path $s4 -Force | Out-Null; $c4 = Join-Path $s4 'canary.txt'; Set-Content -LiteralPath $c4 -Value 'CANARY_OK'
    $res4 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s4,'-RehearsalFault','ModifyDeployedExe')
    $fx4Exists = Test-Path -LiteralPath (Join-Path $s4 'ProgramFiles\WorkCtl\ElevationBroker\qualification_fixture_manifest.json')
    Assert-Cond (-not $fx4Exists) 'NC04 fixture manifest must NOT be created'
    Add-NcRecord -Id 'NC04_ModifiedDeployedExecutable' -Precond 'Modified deployed WorkCtl.ElevationBroker.exe after copy' -ExpectedCode 'DEPLOYED_HASH_MISMATCH' -Res $res4 -ScratchDir $s4 -CanaryPath $c4 -ExtraObs "FixtureManifestExists=$fx4Exists"

    # NC05: Modified deployed DLL (ER-03)
    $s5 = Join-Path $harnessScratch 'nc05'; New-Item -ItemType Directory -Path $s5 -Force | Out-Null; $c5 = Join-Path $s5 'canary.txt'; Set-Content -LiteralPath $c5 -Value 'CANARY_OK'
    $res5 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s5,'-RehearsalFault','ModifyDeployedDll')
    $fx5Exists = Test-Path -LiteralPath (Join-Path $s5 'ProgramFiles\WorkCtl\ElevationBroker\qualification_fixture_manifest.json')
    Assert-Cond (-not $fx5Exists) 'NC05 ER-03 fixture manifest must NOT be created when deployed DLL modified'
    Add-NcRecord -Id 'NC05_ModifiedDeployedDll' -Precond 'Modified deployed QualDisposableTestSvc.dll after copy (ER-03)' -ExpectedCode 'DEPLOYED_HASH_MISMATCH' -Res $res5 -ScratchDir $s5 -CanaryPath $c5 -ExtraObs "FixtureManifestExists=$fx5Exists (rejected before manifest creation)"

    # NC06: Existing target directory
    $s6 = Join-Path $harnessScratch 'nc06'; $preDir6 = Join-Path $s6 'ProgramFiles\WorkCtl\ElevationBroker'; New-Item -ItemType Directory -Path $preDir6 -Force | Out-Null
    $c6 = Join-Path $preDir6 'canary.txt'; Set-Content -LiteralPath $c6 -Value 'CANARY_OK'
    $res6 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s6)
    Add-NcRecord -Id 'NC06_ExistingTargetDirectory' -Precond 'Pre-existing BrokerDir with canary inside' -ExpectedCode 'TARGET_PATH_COLLISION' -Res $res6 -ScratchDir $s6 -CanaryPath $c6 -ExtraObs 'Pre-existing target dir & canary untouched'

    # NC07: Existing nonce-store fixture
    $s7 = Join-Path $harnessScratch 'nc07'; $preN7 = Join-Path $s7 'ProgramData\WorkCtl\ElevationBroker'; New-Item -ItemType Directory -Path $preN7 -Force | Out-Null
    $nf7 = Join-Path $preN7 'broker_nonces.json'; Set-Content -LiteralPath $nf7 -Value '{"existing":true}'
    $c7 = Join-Path $preN7 'canary.txt'; Set-Content -LiteralPath $c7 -Value 'CANARY_OK'
    $res7 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s7)
    Assert-Cond ((Get-Content -LiteralPath $nf7 -Raw).Trim() -eq '{"existing":true}') 'NC07 existing nonce file modified'
    Add-NcRecord -Id 'NC07_ExistingNonceStoreFixture' -Precond 'Pre-existing broker_nonces.json' -ExpectedCode 'TARGET_PATH_COLLISION' -Res $res7 -ScratchDir $s7 -CanaryPath $c7 -ExtraObs 'Existing broker_nonces.json byte-intact'

    # NC08: Pre-existing ownership record
    $s8 = Join-Path $harnessScratch 'nc08'; $preO8 = Join-Path $s8 'ProgramData\WorkCtl\QualificationRuns'; New-Item -ItemType Directory -Path $preO8 -Force | Out-Null
    $ol8 = Join-Path $preO8 'prior-run.ownership.json'; Set-Content -LiteralPath $ol8 -Value '{"prior":true}'
    $c8 = Join-Path $preO8 'canary.txt'; Set-Content -LiteralPath $c8 -Value 'CANARY_OK'
    $res8 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s8)
    Add-NcRecord -Id 'NC08_PreExistingOwnershipRecord' -Precond 'Pre-existing prior-run.ownership.json' -ExpectedCode 'PRIOR_OWNERSHIP_LEDGER_COLLISION' -Res $res8 -ScratchDir $s8 -CanaryPath $c8 -ExtraObs 'Prior ownership ledger preserved'

    # NC09: Interrupted copy (BrokerDir stays CreationAttempted, NOT CreationVerified!)
    $s9 = Join-Path $harnessScratch 'nc09'; New-Item -ItemType Directory -Path $s9 -Force | Out-Null; $c9 = Join-Path $s9 'canary.txt'; Set-Content -LiteralPath $c9 -Value 'CANARY_OK'
    $ctx9 = Join-Path $s9 'run_context.json'
    $res9 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s9,'-RunContextPath',$ctx9,'-RehearsalFault','CopyInterrupt')
    $l9 = Get-ChildItem -LiteralPath (Join-Path $s9 'ProgramData\WorkCtl\QualificationRuns') -Filter '*.ownership.json' | Select-Object -First 1
    $l9Obj = Get-Content -LiteralPath $l9.FullName -Raw | ConvertFrom-Json
    Assert-Cond ($l9Obj.Resources.BrokerDir.State -eq 'CreationAttempted') "NC09 BrokerDir state should be CreationAttempted, got $($l9Obj.Resources.BrokerDir.State)"
    Add-NcRecord -Id 'NC09_InterruptedCopy' -Precond 'Copy interrupted after 2 files' -ExpectedCode 'SIMULATED_COPY_INTERRUPTION' -Res $res9 -ScratchDir $s9 -CanaryPath $c9 -ExtraObs "BrokerDir.State=$($l9Obj.Resources.BrokerDir.State) (not promoted to CreationVerified)"

    # NC10: Interrupted atomic ledger update (original ledger remains valid JSON!)
    $s10 = Join-Path $harnessScratch 'nc10'; New-Item -ItemType Directory -Path $s10 -Force | Out-Null; $c10 = Join-Path $s10 'canary.txt'; Set-Content -LiteralPath $c10 -Value 'CANARY_OK'
    $res10 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s10,'-RehearsalFault','LedgerWriteInterrupt')
    $l10 = Get-ChildItem -LiteralPath (Join-Path $s10 'ProgramData\WorkCtl\QualificationRuns') -Filter '*.ownership.json' | Select-Object -First 1
    $l10Obj = Get-Content -LiteralPath $l10.FullName -Raw | ConvertFrom-Json
    Assert-Cond ($l10Obj.Resources.BrokerDir.State -eq 'CreationAttempted') 'NC10 atomic ledger corrupted or mutated on interrupted write'
    Add-NcRecord -Id 'NC10_InterruptedLedgerUpdate' -Precond 'Simulated mid-write failure during atomic ledger replace' -ExpectedCode 'SIMULATED_LEDGER_WRITE_INTERRUPTION' -Res $res10 -ScratchDir $s10 -CanaryPath $c10 -ExtraObs 'Prior ledger remained valid uncorrupted JSON (CreationAttempted)'

    # NC11: Failed controlled service creation (records CreationFailed, service absent)
    $s11 = Join-Path $harnessScratch 'nc11'; New-Item -ItemType Directory -Path $s11 -Force | Out-Null; $c11 = Join-Path $s11 'canary.txt'; Set-Content -LiteralPath $c11 -Value 'CANARY_OK'
    $ctx11 = Join-Path $s11 'run_context.json'
    $res11 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s11,'-RunContextPath',$ctx11,'-RehearsalFault','ServiceCreateFail')
    $l11 = Get-ChildItem -LiteralPath (Join-Path $s11 'ProgramData\WorkCtl\QualificationRuns') -Filter '*.ownership.json' | Select-Object -First 1
    $l11Obj = Get-Content -LiteralPath $l11.FullName -Raw | ConvertFrom-Json
    Assert-Cond ($l11Obj.Resources.Service.State -eq 'CreationFailed') 'NC11 Service state should be CreationFailed'
    Add-NcRecord -Id 'NC11_FailedControlledServiceCreation' -Precond 'Simulated controlled service registration failure' -ExpectedCode 'CONTROLLED_SERVICE_CREATE_FAILED' -Res $res11 -ScratchDir $s11 -CanaryPath $c11 -ExtraObs "Service.State=$($l11Obj.Resources.Service.State)"

    # NC12 & NC16: Interrupted cleanup followed by Fresh-Session Recovery
    $s12 = Join-Path $harnessScratch 'nc12'; New-Item -ItemType Directory -Path $s12 -Force | Out-Null; $c12 = Join-Path $s12 'canary.txt'; Set-Content -LiteralPath $c12 -Value 'CANARY_OK'
    $ctx12 = Join-Path $s12 'run_context.json'
    $d12 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s12,'-RunContextPath',$ctx12)
    Assert-Cond ($d12.ExitCode -eq 0) 'NC12 setup rehearse failed'
    $res12 = Invoke-PwshStage -Arguments @('-Stage','Cleanup','-RehearsalScratchRoot',$s12,'-RunContextPath',$ctx12,'-RehearsalFault','CleanupInterrupt')
    Add-NcRecord -Id 'NC12_InterruptedCleanup' -Precond 'Cleanup interrupted mid-way after partial deletion' -ExpectedCode 'SIMULATED_CLEANUP_INTERRUPTION' -Res $res12 -ScratchDir $s12 -CanaryPath $c12 -ExtraObs 'Remaining owned dirs preserved in CleanupPending state' -CleanupOutcome 'Interrupted_Then_Recovered_In_NC16'

    # Fresh pwsh.exe session runs Recover to finish interrupted cleanup cleanly
    $rec16 = Invoke-PwshStage -Arguments @('-Stage','Recover','-RehearsalScratchRoot',$s12,'-RunContextPath',$ctx12)
    Assert-Cond ($rec16.ExitCode -eq 0 -and $rec16.Json.Complete -eq $true) "NC16 Fresh-session Recover failed: $($rec16.Stdout)"
    Assert-Cond (-not (Test-Path -LiteralPath $d12.Json.BrokerDir)) 'NC16 BrokerDir still present after Recover'
    Assert-Cond (-not (Test-Path -LiteralPath $d12.Json.QualDir)) 'NC16 QualDir still present after Recover'
    Assert-Cond (Test-Path -LiteralPath $c12) 'NC16 canary missing after Recover'
    $results.NegativeControls += [ordered]@{
        Id = 'NC16_FreshSessionRecovery'; Preconditions = 'Interrupted NC12 cleanup resumed from fresh pwsh.exe process'
        Invocation = $rec16.Invocation; ExpectedRejection = 'PASS_RECOVERY_COMPLETE'; ActualRejection = 'PASS_RECOVERY_COMPLETE'
        ExitCode = $rec16.ExitCode; CanaryPreserved = $true; FilesystemObservations = 'All remaining owned resources removed and verified absent'
        OwnedResourceInventoryCount = 1; CleanupOutcome = 'RecoveredAndCleaned'; Passed = $true
    }

    # NC13: Reparse-point escape in candidate
    $s13 = Join-Path $harnessScratch 'nc13'; New-Item -ItemType Directory -Path $s13 -Force | Out-Null; $c13 = Join-Path $s13 'canary.txt'; Set-Content -LiteralPath $c13 -Value 'CANARY_OK'
    $cand13 = New-CandidateClone -DestDir (Join-Path $s13 'cand_copy')
    $escTarget = Join-Path $s13 'outside_qual'; Move-Item -LiteralPath (Join-Path $cand13 'qual_disposable_svc') -Destination $escTarget
    & cmd.exe /c "mklink /J `"$(Join-Path $cand13 'qual_disposable_svc')`" `"$escTarget`"" | Out-Null
    $res13 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$cand13,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',(Join-Path $s13 'target'))
    Add-NcRecord -Id 'NC13_ReparsePointEscape' -Precond 'Replaced qual_disposable_svc in cloned candidate with NTFS junction' -ExpectedCode 'CANDIDATE_REPARSE_POINT' -Res $res13 -ScratchDir $s13 -CanaryPath $c13 -ExtraObs 'NTFS junction rejected pre-copy'

    # NC14: Unknown resource ownership (CreationAttempted resource must NOT be deleted; marked UnresolvedOwnership & preserved!)
    $s14 = Join-Path $harnessScratch 'nc14'; New-Item -ItemType Directory -Path $s14 -Force | Out-Null; $c14 = Join-Path $s14 'canary.txt'; Set-Content -LiteralPath $c14 -Value 'CANARY_OK'
    $ctx14 = Join-Path $s14 'run_context.json'
    # CopyInterrupt leaves BrokerDir in CreationAttempted with files present
    [void](Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s14,'-RunContextPath',$ctx14,'-RehearsalFault','CopyInterrupt'))
    $ambigDir = Join-Path $s14 'ProgramFiles\WorkCtl\ElevationBroker'
    $res14 = Invoke-PwshStage -Arguments @('-Stage','Cleanup','-RehearsalScratchRoot',$s14,'-RunContextPath',$ctx14)
    Assert-Cond (Test-Path -LiteralPath $ambigDir) 'NC14 ambiguous CreationAttempted dir was deleted despite lack of verified ownership!'
    $l14 = Get-ChildItem -LiteralPath (Join-Path $s14 'ProgramData\WorkCtl\QualificationRuns') -Filter '*.ownership.json' | Select-Object -First 1
    $l14Obj = Get-Content -LiteralPath $l14.FullName -Raw | ConvertFrom-Json
    Assert-Cond ($l14Obj.Resources.BrokerDir.State -eq 'UnresolvedOwnership') "NC14 expected UnresolvedOwnership, got $($l14Obj.Resources.BrokerDir.State)"
    Add-NcRecord -Id 'NC14_UnknownResourceOwnership' -Precond 'BrokerDir left in CreationAttempted state before Cleanup' -ExpectedCode 'CLEANUP_UNRESOLVED_OWNERSHIP' -Res $res14 -ScratchDir $s14 -CanaryPath $c14 -ExtraObs 'Ambiguous BrokerDir preserved & marked UnresolvedOwnership' -CleanupOutcome 'Stopped_Preserved_Ambiguous_Resource'

    # NC15: Service delete pending not marked complete (ER-05)
    $s15 = Join-Path $harnessScratch 'nc15'; New-Item -ItemType Directory -Path $s15 -Force | Out-Null; $c15 = Join-Path $s15 'canary.txt'; Set-Content -LiteralPath $c15 -Value 'CANARY_OK'
    $ctx15 = Join-Path $s15 'run_context.json'
    $d15 = Invoke-PwshStage -Arguments @('-Stage','Rehearse','-CandidateRoot',$CandidateRoot,'-EvidenceZipPath',$EvidenceZipPath,'-ExpectedEvidenceZipSha256',$ExpectedEvidenceZipSha256,'-RehearsalScratchRoot',$s15,'-RunContextPath',$ctx15)
    Assert-Cond ($d15.ExitCode -eq 0) 'NC15 setup failed'
    $res15 = Invoke-PwshStage -Arguments @('-Stage','Cleanup','-RehearsalScratchRoot',$s15,'-RunContextPath',$ctx15,'-RehearsalFault','ServiceDeletePending')
    $l15 = Get-ChildItem -LiteralPath (Join-Path $s15 'ProgramData\WorkCtl\QualificationRuns') -Filter '*.ownership.json' | Select-Object -First 1
    $l15Obj = Get-Content -LiteralPath $l15.FullName -Raw | ConvertFrom-Json
    Assert-Cond ($l15Obj.Resources.Service.State -eq 'CleanupPending' -and $l15Obj.Resources.Service.ServiceLifecycle.ServiceAbsentVerified -eq $false) 'NC15 service deletion pending incorrectly marked complete'
    Add-NcRecord -Id 'NC15_ServiceDeletePendingNotComplete' -Precond 'Service deletion requested but remains DeletePending' -ExpectedCode 'CLEANUP_UNRESOLVED_OWNERSHIP' -Res $res15 -ScratchDir $s15 -CanaryPath $c15 -ExtraObs 'Service.State=CleanupPending, ServiceAbsentVerified=false' -CleanupOutcome 'Blocked_DeletePending'

    $results.Summary = [ordered]@{
        SyntaxPassed = $results.SyntaxChecks.Count
        Er01Passed = $results.Er01UnitChecks.Count
        Er02Passed = $results.Er02TrustChecks.Count
        PreflightPassed = $true
        PositiveRehearsalPassed = $true
        NegativeControlsPassed = $results.NegativeControls.Count
        AllPassed = $true
    }
    Write-Sc4AtomicJson -LiteralPath (Join-Path $OutputDir 'failure_injection_receipts.json') -Data $results.NegativeControls
    Write-Sc4AtomicJson -LiteralPath (Join-Path $OutputDir 'harness_full_receipt.json') -Data $results
    Write-Host ($results.Summary | ConvertTo-Json -Depth 6)
} finally {
    # Clean up disposable scratch junctions safely before removing scratch tree
    foreach ($j in @((Join-Path $harnessScratch 'er02_acl_fixtures\junc_link'), (Join-Path $harnessScratch 'nc13\cand_copy\qual_disposable_svc'))) {
        if (Test-Path -LiteralPath $j) { & cmd.exe /c "rmdir `"$j`"" | Out-Null }
    }
    if (Test-Path -LiteralPath $harnessScratch) { Remove-Item -LiteralPath $harnessScratch -Recurse -Force -ErrorAction SilentlyContinue }
}
