[CmdletBinding()]
param(
    [switch]$LaunchInteractive,
    [string]$CandidateExe = "src\WorkCtlTerminal\bin\Release\net10.0-windows\workctl-terminal.exe",
    [string]$ExpectedExeSha256 = "",
    [string]$EvidenceBaseDir = "E:\Workspace\Audits\WorkCtl"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$exePath = if ([System.IO.Path]::IsPathRooted($CandidateExe)) { $CandidateExe } else { Join-Path $repoRoot $CandidateExe }

if (-not (Test-Path $exePath)) {
    throw "Candidate WPF executable not found: $exePath. Run a Release build first."
}
if ((Split-Path $exePath -Leaf) -ine "workctl-terminal.exe") {
    throw "Refusing to launch non-WPF binary '$exePath'. Expected workctl-terminal.exe."
}

$exeHash = (Get-FileHash -Algorithm SHA256 $exePath).Hash.ToUpperInvariant()
if (-not [string]::IsNullOrWhiteSpace($ExpectedExeSha256) -and ($exeHash -ine $ExpectedExeSha256.Trim())) {
    throw "Candidate SHA-256 mismatch! Expected '$($ExpectedExeSha256.Trim().ToUpperInvariant())', got '$exeHash' for '$exePath'."
}

$launchDir = Split-Path $exePath -Parent
$dllTerminal = Join-Path $launchDir "workctl-terminal.dll"
$dllCore = Join-Path $launchDir "workctl-next.dll"

$guidSuffix = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$runId = "WorkCtl_DA_" + (Get-Date -Format "yyyyMMdd_HHmmss") + "_" + $guidSuffix
$evidenceDir = Join-Path $EvidenceBaseDir $runId
$fixtureRoot = Join-Path $env:TEMP ("WorkCtl_DesktopAcceptance_" + $runId)
$isolatedSettingsPath = Join-Path $fixtureRoot "isolated_settings\settings.json"

New-Item -ItemType Directory -Force -Path `
    $evidenceDir, `
    (Join-Path $evidenceDir "screenshots"), `
    (Join-Path $evidenceDir "logs"), `
    (Join-Path $evidenceDir "receipts"), `
    (Join-Path $evidenceDir "preservation"), `
    (Join-Path $fixtureRoot "alpha"), `
    (Join-Path $fixtureRoot "beta"), `
    (Join-Path $fixtureRoot "artifacts"), `
    (Join-Path $fixtureRoot "isolated_settings") | Out-Null

# Disposable fixtures outside production project directories
Set-Content -Path (Join-Path $fixtureRoot "alpha\target.py") -Value "print('workctl_fixture_alpha')" -Encoding UTF8
Set-Content -Path (Join-Path $fixtureRoot "beta\target.py")  -Value "print('workctl_fixture_beta')" -Encoding UTF8
Set-Content -Path (Join-Path $fixtureRoot "alpha\hello.py")  -Value "import os; print('HELLO_FROM_ALPHA:', os.getcwd())" -Encoding UTF8
Set-Content -Path (Join-Path $fixtureRoot "beta\hello.ps1")  -Value "Write-Output ('HELLO_FROM_BETA: ' + (Get-Location).Path)" -Encoding UTF8

# Preview fixtures: labeled 16:9 PNG, tall PNG, corrupted PNG, unsupported binary
Add-Type -AssemblyName System.Drawing
function New-LabeledPng([string]$path, [int]$w, [int]$h, [string]$label) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.Clear([System.Drawing.Color]::FromArgb(16, 16, 16))
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(129, 161, 193), 2)
        $g.DrawRectangle($pen, 4, 4, $w - 9, $h - 9)
        $font = New-Object System.Drawing.Font("Consolas", 11)
        $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(240, 240, 240))
        $g.DrawString($label, $font, $brush, 12, 14)
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $pen.Dispose(); $font.Dispose(); $brush.Dispose()
    } finally {
        $g.Dispose(); $bmp.Dispose()
    }
}
New-LabeledPng (Join-Path $fixtureRoot "artifacts\sample_16x9.png") 320 180 "WORKCTL 16:9 PREVIEW`n320x180"
New-LabeledPng (Join-Path $fixtureRoot "artifacts\sample_tall.png") 160 360 "WORKCTL TALL`n160x360"
[System.IO.File]::WriteAllBytes((Join-Path $fixtureRoot "artifacts\corrupted.png"), [byte[]](0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF, 0xDE, 0xAD))
[System.IO.File]::WriteAllBytes((Join-Path $fixtureRoot "artifacts\unsupported.bin"), [byte[]](0x7F, 0x45, 0x4C, 0x46, 0x02, 0x01, 0x01, 0x00))

$identity = [ordered]@{
    run_id = $runId
    timestamp_utc = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    candidate_exe = $exePath
    launch_directory = $launchDir
    candidate_exe_sha256 = $exeHash
    expected_exe_sha256_verified = (-not [string]::IsNullOrWhiteSpace($ExpectedExeSha256))
    launch_dir_terminal_dll_sha256 = if (Test-Path $dllTerminal) { (Get-FileHash -Algorithm SHA256 $dllTerminal).Hash.ToUpperInvariant() } else { $null }
    launch_dir_core_dll_sha256 = if (Test-Path $dllCore) { (Get-FileHash -Algorithm SHA256 $dllCore).Hash.ToUpperInvariant() } else { $null }
    fixture_root = $fixtureRoot
    settings_isolation_supported = $true
    isolated_settings_path = $isolatedSettingsPath
    launch_mode = if ($LaunchInteractive) { "INTERACTIVE_OPERATOR" } else { "PREPARED_ONLY_NO_GUI_LAUNCH" }
    gui_verdict_default = "PENDING_OPERATOR_VERIFICATION"
}

$identity | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $evidenceDir "RUN_IDENTITY.json") -Encoding UTF8
Copy-Item -Path (Join-Path $PSScriptRoot "Checklists\WorkCtl_Desktop_Acceptance_Checklist.md") -Destination (Join-Path $evidenceDir "UI_CHECKLIST.md") -Force

$monitored = @(
    "E:\Workspace\wsctl.ps1",
    "E:\Workspace\workspace.json",
    "E:\TOOLS\WorkstationControl\config.json",
    "E:\TOOLS\WorkstationControl\README.txt",
    "E:\TOOLS\WorkstationControl\workctl.ps1",
    "C:\Users\hp\Documents\WindowsPowerShell\Microsoft.PowerShell_profile.ps1"
)
$presLines = foreach ($m in $monitored) {
    if (Test-Path $m) {
        $h = (Get-FileHash -Algorithm SHA256 $m).Hash.ToUpperInvariant()
        "$h  $m"
    } else {
        "MISSING  $m"
    }
}
$presLines | Set-Content -Path (Join-Path $evidenceDir "preservation\pre_run_hashes.log") -Encoding UTF8

Write-Output "Run ID:            $runId"
Write-Output "Evidence Dir:      $evidenceDir"
Write-Output "Fixtures Dir:      $fixtureRoot"
Write-Output "Isolated Settings: $isolatedSettingsPath"
Write-Output "Candidate:         $exePath"
Write-Output "EXE SHA-256:       $exeHash"

if ($LaunchInteractive) {
    $argList = @("--cwd", $fixtureRoot, "--settings-path", $isolatedSettingsPath)
    $proc = Start-Process -FilePath $exePath -ArgumentList $argList -WorkingDirectory $fixtureRoot -PassThru
    $startTimeUtc = try { $proc.StartTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ") } catch { (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ") }
    $owned = [ordered]@{
        pid = $proc.Id
        executable = $exePath
        arguments = $argList
        process_start_time_utc = $startTimeUtc
        note = "Process launch alone does NOT pass GUI acceptance. Complete UI_CHECKLIST.md and save window screenshots to screenshots/."
    }
    $owned | ConvertTo-Json | Set-Content -Path (Join-Path $evidenceDir "receipts\owned_process.json") -Encoding UTF8
    Write-Output "Launched workctl-terminal.exe (PID $($proc.Id)) with isolated settings."
    Write-Output "Complete checklist: $(Join-Path $evidenceDir 'UI_CHECKLIST.md')"
} else {
    Write-Output "Dry-run preparation complete (no GUI window launched)."
    Write-Output "To launch interactively, run with -LaunchInteractive."
}
