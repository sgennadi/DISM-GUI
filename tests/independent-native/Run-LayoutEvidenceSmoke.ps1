[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$verifier = Join-Path $PSScriptRoot '../../independent-release/Confirm-IndependentLayoutEvidence.ps1'
$report = [IO.Path]::GetFullPath($ReportDirectory)
$result = & $verifier -ReportDirectory $report -Commit $env:GITHUB_SHA
if ($result.result -cne 'PASS' -or $result.snapshotsVerified -ne 16 -or $result.requiredDpi -ne 192 -or $result.commit -cne $env:GITHUB_SHA -or $result.architecture -cne $env:TARGET_ARCH -or $result.interactiveEditActions -ne 5 -or $result.independentReadbacks -ne 3) { throw 'Exact measured 192-DPI gate did not pass.' }
# Test failures with a disposable copy only; never change original evidence.
$work = Join-Path $env:RUNNER_TEMP ('layout-verifier-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
Copy-Item -LiteralPath (Join-Path $report 'layout-evidence.json') -Destination $work
$source = @(foreach ($name in @('required-192','required-192-after-settings')) {
    $folder = Join-Path $report $name
    if (Test-Path -LiteralPath (Join-Path $folder 'layout-evidence.json') -PathType Leaf) { $folder }
})
function Assert-Rejected([string]$ExpectedCommit,[string]$Message) {
    $rejected = $false
    try { & $verifier -ReportDirectory $work -Commit $ExpectedCommit | Out-Null }
    catch { if ($_.Exception.Message -notlike "*$Message*") { throw }; $rejected = $true }
    if (-not $rejected) { throw "Layout verifier accepted invalid evidence: $Message" }
}
try {
    Assert-Rejected $env:GITHUB_SHA 'Exactly one completed measured 192-DPI report'
    if ($source.Count -ne 1) { throw 'Unexpected measured report selection.' }
    Copy-Item -LiteralPath $source[0] -Destination (Join-Path $work 'required-192') -Recurse
    Assert-Rejected $env:GITHUB_SHA 'Missing interactive WIM edit evidence'
    $interactivePath = Join-Path $work 'wim-edit-interactive.json'
    Copy-Item -LiteralPath (Join-Path $report 'wim-edit-interactive.json') -Destination $interactivePath
    & $verifier -ReportDirectory $work -Commit $env:GITHUB_SHA | Out-Null
    $originalInteractive = [IO.File]::ReadAllText($interactivePath)
    $badInteractive = $originalInteractive | ConvertFrom-Json
    $badInteractive.completed = @('confirmation-cancel','add','replace','delete')
    $badInteractive | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $interactivePath -Encoding utf8
    Assert-Rejected $env:GITHUB_SHA 'Incomplete interactive WIM edit actions'
    [IO.File]::WriteAllText($interactivePath,$originalInteractive)
    $wrongCommit = if ($env:GITHUB_SHA -ceq ('0' * 40)) { '1' * 40 } else { '0' * 40 }
    Assert-Rejected $wrongCommit 'Baseline layout commit or mode mismatch'
    $logPath = Join-Path $work 'required-192/layout.txt'
    $originalLog = [IO.File]::ReadAllText($logPath)
    [IO.File]::WriteAllText($logPath,[regex]::Replace($originalLog,'(?m)^WIM-EDIT-UI\|[^\r\n]*\r?\n?',''))
    Assert-Rejected $env:GITHUB_SHA 'Missing measured WIM edit UI selection evidence'
    [IO.File]::WriteAllText($logPath,$originalLog)
    $path = Join-Path $work 'required-192/main-default.png'
    $stream = [IO.FileStream]::new($path,[IO.FileMode]::Append,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.WriteByte(42) } finally { $stream.Dispose() }
    Assert-Rejected $env:GITHUB_SHA 'Layout PNG digest mismatch'
    Write-Host 'PASS: missing 192-DPI, interactive or WIM edit UI evidence, skipped active cancellation, foreign commit and modified image rejected.'
} finally {
    # Only the new GUID fixture under the disposable runner's temp is removed.
    Remove-Item -LiteralPath $work -Recurse -Force
}
$result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $report 'required-192-verification.json') -Encoding utf8
Write-Host 'PASS: mandatory exact-commit 192-DPI, interactive edits, independent WIMGAPI readback and all 16 screenshot hashes verified.'
