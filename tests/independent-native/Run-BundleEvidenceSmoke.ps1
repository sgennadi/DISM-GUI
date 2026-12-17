[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$verifier = Join-Path $PSScriptRoot '../../independent-release/Confirm-IndependentBundleEvidence.ps1'
$report = [IO.Path]::GetFullPath($ReportDirectory)
$result = & $verifier -ReportDirectory $report -Commit $env:GITHUB_SHA
if ($result.commit -cne $env:GITHUB_SHA -or $result.result -cne 'PASS' -or $result.timestampedExecutables -ne 6 -or $result.timestampedPackages -ne 3 -or $result.negativeTimestampChecks -ne 6 -or $result.releaseAuthorized) { throw 'Exact bundle evidence gate did not pass.' }
$original = Join-Path $report 'bundle-review.json'
$originalHash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash
$raw = [IO.File]::ReadAllText($original)
$work = Join-Path $env:RUNNER_TEMP ('bundle-evidence-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
$copy = Join-Path $work 'bundle-review.json'
function Assert-Rejected([string]$ExpectedCommit,[string]$Message) {
    $rejected = $false
    try { & $verifier -ReportDirectory $work -Commit $ExpectedCommit | Out-Null }
    catch { if ($_.Exception.Message -notlike "*$Message*") { throw }; $rejected = $true }
    if (-not $rejected) { throw "Bundle evidence verifier accepted invalid evidence: $Message" }
}
function Write-ModifiedReport($Object) {
    [IO.File]::WriteAllText($copy,($Object | ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
}
try {
    Assert-Rejected $env:GITHUB_SHA 'Missing or invalid bundle report'
    [IO.File]::WriteAllText($copy,$raw,[Text.UTF8Encoding]::new($false))
    $null = & $verifier -ReportDirectory $work -Commit $env:GITHUB_SHA
    $wrong = if ($env:GITHUB_SHA -ceq ('0' * 40)) { '1' * 40 } else { '0' * 40 }
    Assert-Rejected $wrong 'identity or result mismatch'
    $data = $raw | ConvertFrom-Json -AsHashtable
    $data.timestampReplayRejected = $false
    Write-ModifiedReport $data
    Assert-Rejected $env:GITHUB_SHA 'Bundle acceptance not established: timestampReplayRejected'
    $data = $raw | ConvertFrom-Json -AsHashtable
    $data.timestampHttpRejected = 'true'
    Write-ModifiedReport $data
    Assert-Rejected $env:GITHUB_SHA 'Bundle acceptance not established: timestampHttpRejected'
    $data = $raw | ConvertFrom-Json -AsHashtable
    $data.timestampedPackages[0].guiSha256 = ('Z' * 64)
    Write-ModifiedReport $data
    Assert-Rejected $env:GITHUB_SHA 'Invalid bundle report fingerprint'
    $data = $raw | ConvertFrom-Json -AsHashtable
    $data.timestampedPackages[1].architecture = $data.timestampedPackages[0].architecture
    Write-ModifiedReport $data
    Assert-Rejected $env:GITHUB_SHA 'Unexpected or duplicate bundle architecture'
    [IO.File]::WriteAllText($copy,('{"RESULT":"PASS",' + $raw.TrimStart().Substring(1)),[Text.UTF8Encoding]::new($false))
    Assert-Rejected $env:GITHUB_SHA 'Duplicate bundle report property'
    if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -cne $originalHash -or $result.reportSha256 -cne $originalHash) { throw 'Original bundle report changed.' }
    Write-Host 'PASS: missing evidence, wrong commit, failed/string flag, invalid hash, duplicate architecture and duplicate property rejected.'
} finally {
    if ([IO.File]::Exists($copy)) { [IO.File]::Delete($copy) }
    [IO.Directory]::Delete($work,$false)
}
$result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $report 'bundle-evidence-verification.json') -Encoding utf8
Write-Host 'PASS: mandatory exact-commit signed bundle evidence verified.'
